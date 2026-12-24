// SPDX-License-Identifier: MIT
// kiln.content registry stage: lock-free decode progress counter (share done) for 1.0's start view.
//
// Packs (done:24, total:24, active:1, generation:15) into a single std::atomic<uint64_t> so any reader thread
// (launcher / start-view polling) gets a tear-free, wait-free snapshot with done <= total always guaranteed.
// Plain data only: no texts, no UI, no game memory.
#pragma once
#include <algorithm>
#include <atomic>
#include <cstdint>

namespace kc::registry::base_progress {

inline constexpr uint32_t kMaxUnits = 16777215u;  // 2^24 - 1
inline constexpr uint16_t kMaxGen = 32767u;       // 2^15 - 1

struct Snapshot {
    uint32_t done = 0;
    uint32_t total = 0;
    uint16_t generation = 0;
    bool active = false;

    // Share of the current or last decode done, in [0.0, 1.0].
    double share() const noexcept {
        if (generation == 0 && !active) return 0.0;
        if (total == 0) return active ? 0.0 : 1.0;
        const uint32_t clamped = done > total ? total : done;
        return static_cast<double>(clamped) / static_cast<double>(total);
    }

    // Whole percent done, in [0, 100].
    uint32_t percent() const noexcept {
        const double p = share() * 100.0 + 0.5;
        return p >= 100.0 ? 100u : (p <= 0.0 ? 0u : static_cast<uint32_t>(p));
    }
};

class Counter {
   public:
    static_assert(std::atomic<uint64_t>::is_always_lock_free, "64-bit atomic progress counter must be lock-free");

    void begin(uint32_t total) noexcept {
        const uint32_t t = std::min(total, kMaxUnits);
        uint64_t cur = state_.load(std::memory_order_relaxed);
        for (;;) {
            const uint16_t prev_gen = unpack_gen(cur);
            const uint16_t next_gen = prev_gen >= kMaxGen ? 1u : static_cast<uint16_t>(prev_gen + 1u);
            const uint64_t next = pack(0u, t, true, next_gen);
            if (state_.compare_exchange_weak(cur, next, std::memory_order_release, std::memory_order_relaxed)) return;
        }
    }

    // Monotonically advance `done` to at least `done` (never moves backward within a decode, never exceeds `total`).
    void set_done(uint32_t done) noexcept {
        uint64_t cur = state_.load(std::memory_order_relaxed);
        for (;;) {
            if (!unpack_active(cur)) return;
            const uint32_t total = unpack_total(cur);
            const uint32_t prev = unpack_done(cur);
            const uint32_t clamped = std::min(done, total);
            if (clamped <= prev) return;
            const uint64_t next = pack(clamped, total, true, unpack_gen(cur));
            if (state_.compare_exchange_weak(cur, next, std::memory_order_release, std::memory_order_relaxed)) return;
        }
    }

    void advance(uint32_t delta = 1) noexcept {
        if (delta == 0) return;
        uint64_t cur = state_.load(std::memory_order_relaxed);
        for (;;) {
            if (!unpack_active(cur)) return;
            const uint32_t total = unpack_total(cur);
            const uint32_t prev = unpack_done(cur);
            const uint32_t want = (delta >= total - prev) ? total : prev + delta;
            if (want == prev) return;
            const uint64_t next = pack(want, total, true, unpack_gen(cur));
            if (state_.compare_exchange_weak(cur, next, std::memory_order_release, std::memory_order_relaxed)) return;
        }
    }

    void finish(bool completed = true) noexcept {
        uint64_t cur = state_.load(std::memory_order_relaxed);
        for (;;) {
            const uint32_t total = unpack_total(cur);
            const uint32_t done = completed ? total : std::min(unpack_done(cur), total);
            const uint64_t next = pack(done, total, false, unpack_gen(cur));
            if (state_.compare_exchange_weak(cur, next, std::memory_order_release, std::memory_order_relaxed)) return;
        }
    }

    Snapshot snapshot() const noexcept {
        const uint64_t v = state_.load(std::memory_order_acquire);
        return Snapshot{unpack_done(v), unpack_total(v), unpack_gen(v), unpack_active(v)};
    }

    void reset() noexcept { state_.store(0u, std::memory_order_release); }

   private:
    static constexpr uint64_t pack(uint32_t done, uint32_t total, bool active, uint16_t gen) noexcept {
        return static_cast<uint64_t>(done & kMaxUnits) | (static_cast<uint64_t>(total & kMaxUnits) << 24) |
               (static_cast<uint64_t>(active ? 1u : 0u) << 48) | (static_cast<uint64_t>(gen & kMaxGen) << 49);
    }
    static constexpr uint32_t unpack_done(uint64_t v) noexcept { return static_cast<uint32_t>(v & kMaxUnits); }
    static constexpr uint32_t unpack_total(uint64_t v) noexcept { return static_cast<uint32_t>((v >> 24) & kMaxUnits); }
    static constexpr bool unpack_active(uint64_t v) noexcept { return ((v >> 48) & 1u) != 0; }
    static constexpr uint16_t unpack_gen(uint64_t v) noexcept { return static_cast<uint16_t>((v >> 49) & kMaxGen); }

    std::atomic<uint64_t> state_{0};
};

// RAII guard: guarantees active returns to false even on early return or exception.
class Scope {
   public:
    Scope(Counter& counter, uint32_t total) noexcept : counter_(counter) { counter_.begin(total); }
    ~Scope() { counter_.finish(completed_); }
    Scope(const Scope&) = delete;
    Scope& operator=(const Scope&) = delete;

    void set_done(uint32_t done) noexcept { counter_.set_done(done); }
    void advance(uint32_t delta = 1) noexcept { counter_.advance(delta); }
    void mark_complete() noexcept { completed_ = true; }

   private:
    Counter& counter_;
    bool completed_ = false;
};

// Process-wide registry base decode progress counter (readable lock-free from any thread).
inline Counter& decode_progress() noexcept {
    static Counter c;
    return c;
}

}  // namespace kc::registry::base_progress
