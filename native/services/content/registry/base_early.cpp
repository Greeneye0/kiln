// SPDX-License-Identifier: MIT
// kiln.content registry stage: early background base-cache reader (base_early.h).
#include "base_early.h"

#include <atomic>
#include <cctype>
#include <condition_variable>
#include <utility>

#if defined(_WIN32)
#include <windows.h>
#endif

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

std::string normalize_side(const std::string& side) {
    if (side == "client" || side == "server") return side;
    return {};
}

std::string hint_filename(const std::string& side) {
    return side.empty() ? std::string("cache-last.txt") : ("cache-last-" + side + ".txt");
}

std::string trim_ascii(std::string s) {
    while (!s.empty() && std::isspace(static_cast<unsigned char>(s.back()))) s.pop_back();
    size_t i = 0;
    while (i < s.size() && std::isspace(static_cast<unsigned char>(s[i]))) ++i;
    return i ? s.substr(i) : s;
}

fs::path resolve_target_file(const fs::path& data_root, const std::string& hint_family, const std::string& side,
                             const std::atomic<bool>* cancel) {
    if (data_root.empty()) return {};
    const fs::path cache_dir = data_root / "cache";

    std::string fam = trim_ascii(hint_family);
    if (fam.empty()) {
        std::string text;
        if (base_parts::read_file_shared(data_root / hint_filename(side), &text, 4096, nullptr, cancel))
            fam = trim_ascii(text);
        else if (!side.empty() && base_parts::read_file_shared(data_root / "cache-last.txt", &text, 4096, nullptr, cancel))
            fam = trim_ascii(text);
    }
    if (is_hex_family(fam)) {
        const fs::path candidate = cache_dir / (fam.substr(0, 32) + ".kbc");
        std::error_code ec;
        if (fs::is_regular_file(candidate, ec) && !ec) return candidate;
    }

    // Fallback: pick the newest regular *.kbc file in <data_root>/cache/ (skipping any *.tmp.* siblings and symlinks).
    std::error_code ec;
    if (!fs::is_directory(cache_dir, ec) || ec) return {};
    fs::path newest;
    fs::file_time_type newest_time{};
    bool found = false;
    for (auto it = fs::directory_iterator(cache_dir, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        if (cancel && cancel->load(std::memory_order_acquire)) return {};
        std::error_code fe;
        if (it->is_symlink(fe) || fe || !it->is_regular_file(fe) || fe) continue;
        const std::u8string u8name = it->path().filename().u8string();
        const std::string name(u8name.begin(), u8name.end());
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
    std::string side;
    Ops ops;
    bool custom_read = false;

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

struct EarlyReader::WorkerHandle {
#if defined(_WIN32)
    void* thread = nullptr;
    bool active() const noexcept { return thread != nullptr; }
#else
    std::thread thread;
    bool active() const noexcept { return thread.joinable(); }
#endif
};

#if defined(_WIN32)
namespace {
struct WinWorkerArgs {
    std::shared_ptr<EarlyReader::State> st;
    HMODULE module = nullptr;
};
}  // namespace

unsigned long __stdcall EarlyReader::win_worker_proc(void* raw) {
    HMODULE mod = nullptr;
    {
        std::unique_ptr<WinWorkerArgs> args(static_cast<WinWorkerArgs*>(raw));
        mod = args->module;
        run_worker(std::move(args->st));
    }  // Destroy args and shared_ptr<State> completely BEFORE releasing our DLL reference!
    if (mod) FreeLibraryAndExitThread(mod, 0);
    return 0;
}
#endif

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
        const fs::path path = resolve_target_file(st->data_root, st->hint_family, st->side, &st->cancelled);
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
        const bool read_ok = st->custom_read
                                 ? st->ops.read(path, &bytes, &why)
                                 : base_parts::read_file_shared(path, &bytes, size_t{256} << 20, &why, &st->cancelled);
        if (!read_ok) {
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
        if (!base_parts::deserialize(bytes, &parsed, &why, &st->cancelled)) {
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

void EarlyReader::finish_worker(std::shared_ptr<State> st, WorkerHandle handle, std::chrono::milliseconds max_wait) {
    if (!st) {
#if defined(_WIN32)
        if (handle.thread) {
            WaitForSingleObject(static_cast<HANDLE>(handle.thread), static_cast<DWORD>(max_wait.count()));
            CloseHandle(static_cast<HANDLE>(handle.thread));
        }
#else
        if (handle.thread.joinable()) handle.thread.join();
#endif
        return;
    }
    st->cancelled.store(true, std::memory_order_release);
#if defined(_WIN32)
    if (handle.thread) CancelSynchronousIo(static_cast<HANDLE>(handle.thread));
#endif
    bool finished = false;
    {
        std::unique_lock lk(st->mu);
        finished = st->cv.wait_for(lk, max_wait, [&] { return st->done; });
        st->data.reset();
    }
#if defined(_WIN32)
    if (handle.thread) {
        if (finished) WaitForSingleObject(static_cast<HANDLE>(handle.thread), 50);
        CloseHandle(static_cast<HANDLE>(handle.thread));
    }
#else
    if (handle.thread.joinable()) {
        if (finished) handle.thread.join();
        else handle.thread.detach();
    }
#endif
}

void EarlyReader::start(const fs::path& data_root, std::string hint_family, Ops ops, std::string side) {
    const std::string clean_side = normalize_side(side);
    for (;;) {
        std::shared_ptr<State> old_st;
        WorkerHandle old_h;
        {
            std::lock_guard lk(mu_);
#if defined(_WIN32)
            const bool busy = state_ != nullptr || win_thread_ != nullptr;
#else
            const bool busy = state_ != nullptr || worker_.joinable();
#endif
            if (!busy) {
                data_root_ = data_root;
                side_ = clean_side;
                if (data_root.empty()) return;

                auto st = std::make_shared<State>();
                st->data_root = data_root;
                st->hint_family = std::move(hint_family);
                st->side = clean_side;
                st->ops.stamp = ops.stamp ? std::move(ops.stamp) : [](const fs::path& p) { return base_parts::file_stamp(p); };
                if (ops.read) {
                    st->custom_read = true;
                    st->ops.read = std::move(ops.read);
                }
                state_ = st;
#if defined(_WIN32)
                HMODULE mod = nullptr;
                GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                                   reinterpret_cast<LPCWSTR>(&EarlyReader::win_worker_proc), &mod);
                auto* args = new (std::nothrow) WinWorkerArgs{st, mod};
                if (!args) {
                    if (mod) FreeLibrary(mod);
                    state_.reset();
                    return;
                }
                HANDLE th = CreateThread(nullptr, 0, &EarlyReader::win_worker_proc, args, 0, nullptr);
                if (!th) {
                    delete args;
                    if (mod) FreeLibrary(mod);
                    state_.reset();
                    return;
                }
                win_thread_ = th;
#else
                try {
                    worker_ = std::thread([st]() { run_worker(std::move(st)); });
                } catch (...) {
                    state_.reset();
                }
#endif
                return;
            }
            old_st = std::move(state_);
#if defined(_WIN32)
            old_h.thread = std::exchange(win_thread_, nullptr);
#else
            old_h.thread = std::move(worker_);
#endif
        }
        finish_worker(std::move(old_st), std::move(old_h), std::chrono::milliseconds(200));
    }
}

void EarlyReader::note_written(const std::string& family) {
    if (!is_hex_family(family)) return;
    fs::path root;
    std::string side;
    {
        std::lock_guard lk(mu_);
        root = data_root_;
        side = side_;
    }
    if (root.empty()) return;
    base_parts::write_file_atomic(root / hint_filename(side), family);
}

TakeOutput EarlyReader::take(const std::string& expected_family, const std::string& expected_fingerprint,
                             std::chrono::milliseconds max_wait) {
    TakeOutput out;
    std::shared_ptr<State> st;
    WorkerHandle handle;
    {
        std::lock_guard lk(mu_);
        st = std::move(state_);
#if defined(_WIN32)
        handle.thread = std::exchange(win_thread_, nullptr);
#else
        handle.thread = std::move(worker_);
#endif
    }
    if (!st) {
        finish_worker(nullptr, std::move(handle), std::chrono::milliseconds(50));
        return out;
    }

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
#if defined(_WIN32)
        if (handle.thread) {
            CancelSynchronousIo(static_cast<HANDLE>(handle.thread));
            WaitForSingleObject(static_cast<HANDLE>(handle.thread), 20);
            CloseHandle(static_cast<HANDLE>(handle.thread));
        }
#else
        if (handle.thread.joinable()) handle.thread.detach();
#endif
        out.result = TakeResult::TimedOut;
        return out;
    }

#if defined(_WIN32)
    if (handle.thread) {
        WaitForSingleObject(static_cast<HANDLE>(handle.thread), 500);
        CloseHandle(static_cast<HANDLE>(handle.thread));
    }
#else
    if (handle.thread.joinable()) handle.thread.join();
#endif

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
    if (st->data->fingerprint != expected_fingerprint) {
        st->data.reset();
        out.fingerprint_mismatch = true;
        out.result = TakeResult::NoMatch;
        return out;
    }
    if (st->data->family != expected_family) {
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

void EarlyReader::discard() { cancel_and_wait(std::chrono::milliseconds(50)); }

void EarlyReader::cancel_and_wait(std::chrono::milliseconds max_wait) {
    std::shared_ptr<State> st;
    WorkerHandle handle;
    {
        std::lock_guard lk(mu_);
        st = std::move(state_);
#if defined(_WIN32)
        handle.thread = std::exchange(win_thread_, nullptr);
#else
        handle.thread = std::move(worker_);
#endif
    }
    finish_worker(std::move(st), std::move(handle), max_wait);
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
