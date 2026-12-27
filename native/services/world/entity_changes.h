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
        recording_.store(0, std::memory_order_release);
        unlock();
    }

    void stop() noexcept {
        lock();
        active_ = false;
        recording_.store(0, std::memory_order_release);
        if (++epoch_ == 0) ++epoch_;
        base_seq_ = seq_;
        unlock();
    }

    void invalidate() noexcept {
        lock();
        if (active_) {
            recording_.store(0, std::memory_order_release);
            if (++epoch_ == 0) ++epoch_;
            base_seq_ = seq_;
        }
        unlock();
    }

    void record(uint32_t entity, uint32_t kind) noexcept {
        // Every reader starts with a full snapshot. Until the first one in this world, even
        // a busy load needs neither a writer lock nor a ring entry. A writer waiting across
        // an invalidation cannot append an old event to the new epoch.
        const auto epoch = recording_.load(std::memory_order_acquire);
        if (!entity || !epoch) return;
        lock();
        if (active_ && epoch == epoch_) {
            ring_[seq_ & (kCap - 1)] = {entity, kind};
            ++seq_;
        }
        unlock();
    }

    int32_t read(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t capacity,
                 uint32_t* out_count) const noexcept {
        if (!epoch || !cursor || !out_count || (capacity && !out)) return KILN_WORLD_CHANGES_INACTIVE;
        *out_count = 0;
        lock();
        if (!active_) {
            *epoch = 0;
            *cursor = 0;
            unlock();
            return KILN_WORLD_CHANGES_INACTIVE;
        }
        if (recording_.load(std::memory_order_relaxed) == 0)
            recording_.store(epoch_, std::memory_order_release);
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
    mutable std::atomic<uint64_t> recording_{0};
    bool active_ = false;
    uint64_t epoch_ = 0;
    uint64_t seq_ = 0;
    uint64_t base_seq_ = 0;
    KilnWorldEntityChange ring_[kCap]{};
};

inline Log& log() {
    static constinit Log g;  // no allocation or dynamic initializer on a program worker
    return g;
}

}  // namespace kw::entity_changes
