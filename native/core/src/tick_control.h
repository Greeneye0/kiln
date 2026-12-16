// SPDX-License-Identifier: MIT
// Off-tick background watcher for <kiln>/control/impacts (read-only "off" check for tick.cpp's once-per-minute
// impact memory pool telemetry). Never deletes "dump" (kiln.abilities' impact_watch owns dump consumption).
// Pure portable C++20 so host tests drive it under ASan/UBSan and TSan without Windows or the game.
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

// True when `text` (trimmed ASCII) equals "off" case-insensitively.
inline bool parse_impact_control_off(std::string_view text) noexcept {
    size_t a = 0, e = text.size();
    while (a < e && (text[a] == ' ' || text[a] == '\t' || text[a] == '\r' || text[a] == '\n')) ++a;
    while (e > a && (text[e - 1] == ' ' || text[e - 1] == '\t' || text[e - 1] == '\r' || text[e - 1] == '\n')) --e;
    return e - a == 3 &&
           (static_cast<unsigned char>(text[a]) | 0x20u) == 'o' &&
           (static_cast<unsigned char>(text[a + 1]) | 0x20u) == 'f' &&
           (static_cast<unsigned char>(text[a + 2]) | 0x20u) == 'f';
}

// Polls a control file on a low-frequency background thread and publishes the parsed "off" flag via an atomic bool.
// Readers on world tick threads only do a lock-free acquire load (zero filesystem syscalls, zero locks).
// start()/stop() are thread-safe and idempotent; stop() wakes the condition variable immediately and joins cleanly.
class ImpactControlWatcher {
public:
    static constexpr uint32_t kDefaultIntervalMs = 2000;

    ImpactControlWatcher() = default;
    ImpactControlWatcher(const ImpactControlWatcher&) = delete;
    ImpactControlWatcher& operator=(const ImpactControlWatcher&) = delete;
    ~ImpactControlWatcher() { stop(); }

    void start(std::filesystem::path path, uint32_t interval_ms = kDefaultIntervalMs) {
        std::lock_guard lifecycle(lifecycle_mu_);
        if (thread_.joinable() || path.empty()) return;
        path_ = std::move(path);
        interval_ms_ = interval_ms ? interval_ms : 1;
        off_.store(false, std::memory_order_release);
        {
            std::lock_guard lock(mu_);
            stop_ = false;
        }
        try {
            thread_ = std::thread([this] { run(); });
        } catch (...) {
            // If thread creation fails, fall back to leaving off_ false rather than crashing boot.
        }
    }

    void stop() {
        std::lock_guard lifecycle(lifecycle_mu_);
        if (!thread_.joinable()) return;
        {
            std::lock_guard lock(mu_);
            stop_ = true;
        }
        cv_.notify_all();
        thread_.join();
    }

    bool is_off() const noexcept { return off_.load(std::memory_order_acquire); }
    uint64_t poll_count() const noexcept { return polls_.load(std::memory_order_acquire); }

private:
    static bool read_file_off(const std::filesystem::path& path) noexcept {
        char buf[64] = {};
        size_t n = 0;
#ifdef _WIN32
        const HANDLE h = CreateFileW(path.c_str(), GENERIC_READ,
                                     FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                     FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h == INVALID_HANDLE_VALUE) return false;
        DWORD got = 0;
        const BOOL ok = ReadFile(h, buf, static_cast<DWORD>(sizeof buf), &got, nullptr);
        CloseHandle(h);
        if (!ok || got >= sizeof buf) return false;
        n = got;
#else
        std::FILE* f = std::fopen(path.c_str(), "rb");
        if (!f) return false;
        n = std::fread(buf, 1, sizeof buf, f);
        const bool err = std::ferror(f) != 0;
        std::fclose(f);
        if (err || n >= sizeof buf) return false;
#endif
        return parse_impact_control_off(std::string_view(buf, n));
    }

    void poll_once() noexcept {
        off_.store(read_file_off(path_), std::memory_order_release);
        polls_.fetch_add(1, std::memory_order_release);
    }

    void run() {
        poll_once();
        for (;;) {
            {
                std::unique_lock lock(mu_);
                cv_.wait_for(lock, std::chrono::milliseconds(interval_ms_), [this] { return stop_; });
                if (stop_) break;
            }
            poll_once();
        }
    }

    std::mutex lifecycle_mu_;
    std::mutex mu_;
    std::condition_variable cv_;
    bool stop_ = false;
    std::filesystem::path path_;
    uint32_t interval_ms_ = kDefaultIntervalMs;
    std::thread thread_;
    std::atomic<bool> off_{false};
    std::atomic<uint64_t> polls_{0};
};

}  // namespace kiln::tick
