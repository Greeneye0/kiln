// SPDX-License-Identifier: MIT
// Single-writer lock-free seqlock snapshot for small trivially-copyable UI structs (KilnUiScreen, KilnUiPopups,
// uiscale). The game's UI thread publishes without locking a mutex; any thread reads a tear-free copy using atomic
// word loads/stores (data-race-free under C++20 and TSan).
#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <thread>
#include <type_traits>

#if defined(__x86_64__) || defined(_M_X64) || defined(__i386__) || defined(_M_IX86)
#include <immintrin.h>
#elif defined(_M_ARM64)
#include <intrin.h>
#endif

namespace kui {

inline void seq_snap_pause(uint32_t& spins) noexcept {
    if (++spins <= 64u) {
#if defined(__x86_64__) || defined(_M_X64) || defined(__i386__) || defined(_M_IX86)
        _mm_pause();
#elif defined(__aarch64__)
        __asm__ __volatile__("yield" ::: "memory");
#elif defined(_M_ARM64)
        __yield();
#else
        std::this_thread::yield();
#endif
    } else {
        std::this_thread::yield();
    }
}

template <typename T>
class SeqSnap {
    static_assert(std::is_trivially_copyable_v<T>, "SeqSnap requires a trivially copyable payload");
    static_assert(std::atomic<uint64_t>::is_always_lock_free, "SeqSnap requires lock-free 64-bit atomics");
    static constexpr size_t kWords = (sizeof(T) + sizeof(uint64_t) - 1) / sizeof(uint64_t);

public:
    // Single writer only (e.g. game UI thread, or init/reset before/after concurrent reads).
    void write(const T& value) noexcept {
        uint64_t buf[kWords]{};
        std::memcpy(buf, &value, sizeof(T));
        const uint64_t s = seq_.load(std::memory_order_relaxed);
        seq_.store(s + 1, std::memory_order_relaxed);
        std::atomic_thread_fence(std::memory_order_release);
        for (size_t i = 0; i < kWords; ++i) words_[i].store(buf[i], std::memory_order_relaxed);
        seq_.store(s + 2, std::memory_order_release);
    }

    // Any thread.
    T read() const noexcept {
        uint64_t buf[kWords]{};
        uint32_t spins = 0;
        for (;;) {
            const uint64_t s1 = seq_.load(std::memory_order_acquire);
            if (s1 & 1u) {
                seq_snap_pause(spins);
                continue;
            }
            for (size_t i = 0; i < kWords; ++i) buf[i] = words_[i].load(std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_acquire);
            const uint64_t s2 = seq_.load(std::memory_order_relaxed);
            if (s1 == s2) break;
            seq_snap_pause(spins);
        }
        T out{};
        std::memcpy(&out, buf, sizeof(T));
        return out;
    }

private:
    alignas(64) std::atomic<uint64_t> seq_{0};
    std::atomic<uint64_t> words_[kWords]{};
};

}  // namespace kui
