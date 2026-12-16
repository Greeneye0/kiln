// SPDX-License-Identifier: MIT
// Off-tick watcher for <game>/kiln/control/impacts so read_impact_pool() never touches the filesystem on a world tick
// thread. Pure C++20 with Windows wide-path support so host tests drive it directly under ASan/UBSan and TSan.
#pragma once
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <mutex>
#include <string_view>
#include <thread>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

namespace kiln::tick {

// Maximum control file size accepted (bytes). Files larger than this are ignored rather than truncated into a false
// match.
inline constexpr size_t kMaxImpactControlBytes = 64;

inline bool parse_impact_control_off(std::string_view text) noexcept {
    if (text.size() > kMaxImpactControlBytes) return false;
    size_t a = 0, e = text.size();
    auto is_space = [](unsigned char c) noexcept {
        return c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\v' || c == '\f';
    };
    while (a < e && is_space(static_cast<unsigned char>(text[a]))) ++a;
    while (e > a && is_space(static_cast<unsigned char>(text[e - 1]))) --e;
    if (e - a != 3) return false;
    auto lower = [](unsigned char c) noexcept {
        return (c >= 'A' && c <= 'Z') ? static_cast<char>(c | 0x20) : static_cast<char>(c);
    };
    return lower(static_cast<unsigned char>(text[a])) == 'o' &&
           lower(static_cast<unsigned char>(text[a + 1])) == 'f' &&
           lower(static_cast<unsigned char>(text[a + 2])) == 'f';
}

inline bool read_impact_control_off(const std::filesystem::path& path) noexcept {
    if (path.empty()) return false;
    char buf[kMaxImpactControlBytes + 1] = {};
#ifdef _WIN32
    const HANDLE h = CreateFileW(path.c_str(), GENERIC_READ,
                                 FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                 FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart < 0 ||
        static_cast<uint64_t>(sz.QuadPart) > kMaxImpactControlBytes) {
        CloseHandle(h);
        return false;
    }
    DWORD got = 0;
    const BOOL ok = ReadFile(h, buf, static_cast<DWORD>(sizeof buf), &got, nullptr);
    CloseHandle(h);
    if (!ok || got > kMaxImpactControlBytes) return false;
    return parse_impact_control_off(std::string_view(buf, got));
#else
    std::FILE* f = std::fopen(path.c_str(), "rb");
    if (!f) return false;
    const size_t got = std::fread(buf, 1, sizeof buf, f);
    const bool err = std::ferror(f) != 0;
    std::fclose(f);
    if (err || got > kMaxImpactControlBytes) return false;
    return parse_impact_control_off(std::string_view(buf, got));
#endif
}

class ImpactControlWatcher {
public:
    ImpactControlWatcher() = default;
    ~ImpactControlWatcher() { stop(); }
    ImpactControlWatcher(const ImpactControlWatcher&) = delete;
    ImpactControlWatcher& operator=(const ImpactControlWatcher&) = delete;

    // Starts the background watcher thread (idempotent if already running). Performs one initial read synchronously
    // on the calling (non-tick) thread so off() is immediately accurate before the first tick runs.
    void start(std::filesystem::path file,
               std::chrono::milliseconds interval = std::chrono::milliseconds(2000)) noexcept {
        if (file.empty()) return;
        std::lock_guard lock(mu_);
        if (running_) return;
        path_ = std::move(file);
        interval_ = interval.count() > 0 ? interval : std::chrono::milliseconds(1);
        stop_ = false;
        poll_locked_path(path_);
        try {
            worker_ = std::thread(&ImpactControlWatcher::loop, this);
            running_ = true;
        } catch (...) {
            running_ = false;
        }
    }

    // Signals and joins the background watcher thread. Safe to call multiple times or if never started.
    void stop() noexcept {
        std::thread th;
        {
            std::lock_guard lock(mu_);
            stop_ = true;
            running_ = false;
            th = std::move(worker_);
        }
        cv_.notify_all();
        if (th.joinable()) th.join();
    }

    bool off() const noexcept { return off_.load(std::memory_order_acquire); }
    uint64_t polls() const noexcept { return polls_.load(std::memory_order_acquire); }
    bool running() const noexcept {
        std::lock_guard lock(mu_);
        return running_;
    }

private:
    void poll_locked_path(const std::filesystem::path& file) noexcept {
        off_.store(read_impact_control_off(file), std::memory_order_release);
        polls_.fetch_add(1, std::memory_order_release);
    }

    void loop() noexcept {
        std::filesystem::path file;
        std::chrono::milliseconds interval;
        {
            std::lock_guard lock(mu_);
            file = path_;
            interval = interval_;
        }
        std::unique_lock lock(mu_);
        for (;;) {
            cv_.wait_for(lock, interval, [this] { return stop_; });
            if (stop_) break;
            lock.unlock();
            poll_locked_path(file);
            lock.lock();
        }
    }

    mutable std::mutex mu_;
    std::condition_variable cv_;
    std::filesystem::path path_;
    std::chrono::milliseconds interval_{2000};
    bool stop_ = false;
    bool running_ = false;
    std::thread worker_;
    std::atomic<bool> off_{false};
    std::atomic<uint64_t> polls_{0};
};

}  // namespace kiln::tick
