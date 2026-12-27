// SPDX-License-Identifier: MIT
// Bounded server-world entity change ring buffer (kiln.internal.world.changes): fed by lifetime.cpp's existing
// EntityMapEmplace / EntityRetire observers and programs.cpp's server-storage queue_push(kind=3) calls. Portable,
// zero-allocation, spinlock-serialized (never called inside the engine's write-gate hold).
#pragma once
#include <atomic>
#include <cstdint>
#include <thread>

#include "kiln_world_changes_internal.h"

namespace kw::entity_changes {

class Log {
public:
    static constexpr uint64_t kCap = 8192;  // power of two; ~64 KB static storage

    void start() noexcept {
        lock();
        active_ = true;
        if (++epoch_ == 0) ++epoch_;
        base_seq_ = seq_;
        active_fast_.store(true, std::memory_order_release);
        unlock();
    }

    void stop() noexcept {
        lock();
        active_ = false;
        active_fast_.store(false, std::memory_order_release);
        if (++epoch_ == 0) ++epoch_;
        base_seq_ = seq_;
        unlock();
    }

    void invalidate() noexcept {
        lock();
        if (active_) {
            if (++epoch_ == 0) ++epoch_;
            base_seq_ = seq_;
        }
        unlock();
    }

    void record(uint32_t entity, uint32_t kind) noexcept {
        if (!entity || !active_fast_.load(std::memory_order_acquire)) return;
        lock();
        if (active_) {
            ring_[seq_ & (kCap - 1)] = {entity, kind};
            ++seq_;
        }
        unlock();
    }

    int32_t read(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t capacity,
                 uint32_t* out_count) const noexcept {
        if (!epoch || !cursor || !out_count || (capacity && !out)) return KILN_WORLD_CHANGES_INACTIVE;
        *out_count = 0;
        if (!active_fast_.load(std::memory_order_acquire)) {
            *epoch = 0;
            *cursor = 0;
            return KILN_WORLD_CHANGES_INACTIVE;
        }
        lock();
        if (!active_) {
            *epoch = 0;
            *cursor = 0;
            unlock();
            return KILN_WORLD_CHANGES_INACTIVE;
        }
        if (*epoch != epoch_ || *cursor < base_seq_ || *cursor > seq_ || (seq_ - *cursor) > kCap) {
            *epoch = epoch_;
            *cursor = seq_;
            unlock();
            return KILN_WORLD_CHANGES_RESYNC;
        }
        const uint64_t avail = seq_ - *cursor;
        const uint32_t n = static_cast<uint32_t>(avail < capacity ? avail : capacity);
        for (uint32_t i = 0; i < n; ++i) out[i] = ring_[(*cursor + i) & (kCap - 1)];
        *cursor += n;
        *out_count = n;
        unlock();
        return KILN_WORLD_CHANGES_OK;
    }

private:
    void lock() const noexcept {
        for (unsigned spins = 0; lock_.test_and_set(std::memory_order_acquire); ++spins)
            if (spins > 64) std::this_thread::yield();
    }
    void unlock() const noexcept { lock_.clear(std::memory_order_release); }

    mutable std::atomic_flag lock_ = ATOMIC_FLAG_INIT;
    std::atomic<bool> active_fast_{false};
    bool active_ = false;
    uint64_t epoch_ = 0;
    uint64_t seq_ = 0;
    uint64_t base_seq_ = 0;
    KilnWorldEntityChange ring_[kCap]{};
};

inline Log& log() {
    static auto* g = new Log();  // process-wide, never destroyed (no exit-order hazard)
    return *g;
}

}  // namespace kw::entity_changes
