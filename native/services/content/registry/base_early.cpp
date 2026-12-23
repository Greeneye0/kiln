// SPDX-License-Identifier: MIT
// kiln.content registry stage: early background base-cache reader (base_early.h).
#include "base_early.h"

#include <atomic>
#include <cctype>
#include <condition_variable>
#include <utility>

namespace kc::registry::base_early {

namespace fs = std::filesystem;

namespace {

bool is_hex_family(const std::string& s) {
    if (s.size() != 64) return false;
    for (char c : s) {
        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
    }
    return true;
}

std::string trim_ascii(std::string s) {
    while (!s.empty() && std::isspace(static_cast<unsigned char>(s.back()))) s.pop_back();
    size_t i = 0;
    while (i < s.size() && std::isspace(static_cast<unsigned char>(s[i]))) ++i;
    return i ? s.substr(i) : s;
}

fs::path resolve_target_file(const fs::path& data_root, const std::string& hint_family) {
    if (data_root.empty()) return {};
    const fs::path cache_dir = data_root / "cache";

    std::string fam = trim_ascii(hint_family);
    if (fam.empty()) {
        std::string text;
        if (base_parts::read_file_shared(data_root / "cache-last.txt", &text, 4096)) fam = trim_ascii(text);
    }
    if (is_hex_family(fam)) {
        const fs::path candidate = cache_dir / (fam.substr(0, 32) + ".kbc");
        std::error_code ec;
        if (fs::is_regular_file(candidate, ec) && !ec) return candidate;
    }

    // Fallback: pick the newest regular *.kbc file in <data_root>/cache/ (skipping any *.tmp.* siblings).
    std::error_code ec;
    if (!fs::is_directory(cache_dir, ec) || ec) return {};
    fs::path newest;
    fs::file_time_type newest_time{};
    bool found = false;
    for (auto it = fs::directory_iterator(cache_dir, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        std::error_code fe;
        if (!it->is_regular_file(fe) || fe || it->is_symlink(fe)) continue;
        const std::string name = it->path().filename().string();
        if (name.size() <= 4 || name.compare(name.size() - 4, 4, ".kbc") != 0) continue;
        if (name.find(".tmp.") != std::string::npos) continue;
        const auto wt = it->last_write_time(fe);
        if (fe) continue;
        if (!found || wt > newest_time) {
            newest = it->path();
            newest_time = wt;
            found = true;
        }
    }
    return newest;
}

double ms_since(std::chrono::steady_clock::time_point t0) {
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
}

}  // namespace

struct EarlyReader::State {
    fs::path data_root;
    std::string hint_family;
    Ops ops;

    std::atomic<bool> cancelled{false};

    std::mutex mu;
    std::condition_variable cv;
    bool done = false;
    bool failed = false;
    bool replaced = false;
    fs::path path;
    base_parts::FileStamp stamp_before;
    size_t file_bytes = 0;
    double read_parse_ms = 0.0;
    std::optional<base_parts::CacheData> data;
};

EarlyReader::~EarlyReader() { cancel_and_wait(std::chrono::milliseconds(500)); }

void EarlyReader::run_worker(std::shared_ptr<State> st) {
    const auto t0 = std::chrono::steady_clock::now();
    auto finish_err = [&](bool was_replaced) {
        std::lock_guard lk(st->mu);
        st->replaced = was_replaced;
        st->failed = !was_replaced;
        st->data.reset();
        st->read_parse_ms = ms_since(t0);
        st->done = true;
        st->cv.notify_all();
    };

    try {
        if (st->cancelled.load(std::memory_order_acquire)) {
            finish_err(false);
            return;
        }
        const fs::path path = resolve_target_file(st->data_root, st->hint_family);
        if (path.empty() || st->cancelled.load(std::memory_order_acquire)) {
            finish_err(false);
            return;
        }

        const base_parts::FileStamp before = st->ops.stamp(path);
        if (!before.exists || st->cancelled.load(std::memory_order_acquire)) {
            finish_err(false);
            return;
        }

        std::string bytes, why;
        if (!st->ops.read(path, &bytes, &why)) {
            finish_err(false);
            return;
        }
        if (st->cancelled.load(std::memory_order_acquire)) {
            finish_err(false);
            return;
        }

        const base_parts::FileStamp after = st->ops.stamp(path);
        if (!after.exists || after != before) {
            finish_err(true);
            return;
        }

        base_parts::CacheData parsed;
        if (!base_parts::deserialize(bytes, &parsed, &why)) {
            finish_err(false);
            return;
        }
        if (st->cancelled.load(std::memory_order_acquire)) {
            finish_err(false);
            return;
        }

        const double elapsed = ms_since(t0);
        std::lock_guard lk(st->mu);
        if (!st->cancelled.load(std::memory_order_acquire)) {
            st->path = path;
            st->stamp_before = before;
            st->file_bytes = bytes.size();
            st->read_parse_ms = elapsed;
            st->data = std::move(parsed);
        } else {
            st->failed = true;
        }
        st->done = true;
        st->cv.notify_all();
    } catch (...) {
        finish_err(false);
    }
}

void EarlyReader::start(const fs::path& data_root, std::string hint_family, Ops ops) {
    cancel_and_wait(std::chrono::milliseconds(200));
    if (data_root.empty()) return;

    auto st = std::make_shared<State>();
    st->data_root = data_root;
    st->hint_family = std::move(hint_family);
    st->ops.stamp = ops.stamp ? std::move(ops.stamp) : [](const fs::path& p) { return base_parts::file_stamp(p); };
    st->ops.read = ops.read ? std::move(ops.read) : [](const fs::path& p, std::string* out, std::string* why) {
        return base_parts::read_file_shared(p, out, size_t{256} << 20, why);
    };

    std::lock_guard lk(mu_);
    data_root_ = data_root;
    state_ = st;
    try {
        worker_ = std::thread([st]() { run_worker(std::move(st)); });
    } catch (...) {
        state_.reset();
    }
}

void EarlyReader::note_written(const std::string& family) {
    if (!is_hex_family(family)) return;
    fs::path root;
    {
        std::lock_guard lk(mu_);
        root = data_root_;
    }
    if (root.empty()) return;
    base_parts::write_file_atomic(root / "cache-last.txt", family);
}

TakeOutput EarlyReader::take(const std::string& expected_family, const std::string& expected_fingerprint,
                             std::chrono::milliseconds max_wait) {
    TakeOutput out;
    std::shared_ptr<State> st;
    std::thread th;
    {
        std::lock_guard lk(mu_);
        st = std::move(state_);
        th = std::move(worker_);
    }
    if (!st) return out;

    const auto t0 = std::chrono::steady_clock::now();
    bool ready = false;
    {
        std::unique_lock lk(st->mu);
        ready = st->cv.wait_for(lk, max_wait, [&] { return st->done; });
        if (!ready) {
            st->cancelled.store(true, std::memory_order_release);
            st->data.reset();
        }
    }
    out.wait_ms = ms_since(t0);

    if (!ready) {
        if (th.joinable()) th.detach();
        out.result = TakeResult::TimedOut;
        return out;
    }

    if (th.joinable()) th.join();

    std::lock_guard lk(st->mu);
    out.file_bytes = st->file_bytes;
    out.read_parse_ms = st->read_parse_ms;
    if (st->replaced) {
        st->data.reset();
        out.result = TakeResult::Replaced;
        return out;
    }
    if (st->failed || !st->data) {
        st->data.reset();
        out.result = TakeResult::Failed;
        return out;
    }
    if (st->data->family != expected_family || st->data->fingerprint != expected_fingerprint) {
        st->data.reset();
        out.result = TakeResult::NoMatch;
        return out;
    }
    const base_parts::FileStamp now = st->ops.stamp(st->path);
    if (!now.exists || now != st->stamp_before) {
        st->data.reset();
        out.result = TakeResult::Replaced;
        return out;
    }
    out.data = std::move(*st->data);
    st->data.reset();
    out.result = TakeResult::Hit;
    return out;
}

void EarlyReader::cancel_and_wait(std::chrono::milliseconds max_wait) {
    std::shared_ptr<State> st;
    std::thread th;
    {
        std::lock_guard lk(mu_);
        st = std::move(state_);
        th = std::move(worker_);
    }
    if (!st) {
        if (th.joinable()) th.join();
        return;
    }
    st->cancelled.store(true, std::memory_order_release);
    bool finished = false;
    {
        std::unique_lock lk(st->mu);
        finished = st->cv.wait_for(lk, max_wait, [&] { return st->done; });
        st->data.reset();
    }
    if (th.joinable()) {
        if (finished) th.join();
        else th.detach();
    }
}

bool EarlyReader::active() const {
    std::shared_ptr<State> st;
    {
        std::lock_guard lk(mu_);
        st = state_;
    }
    if (!st) return false;
    std::lock_guard lk(st->mu);
    return !st->done;
}

EarlyReader& global_early_reader() {
    static EarlyReader& instance = *new EarlyReader();
    return instance;
}

}  // namespace kc::registry::base_early
