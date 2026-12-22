// SPDX-License-Identifier: MIT
// lifetime_retired.h: what the engine's retirement of a world object was, and the bounded buffer that hands it from the
// game's threads to readers on the tick (kiln.world's lifetime ledger, lifetime.cpp; kiln.internal.world.lifetime
// retired()). A world object leaves the game both when it is destroyed and when its area unloads, and kiln.spawn cannot
// tell the two apart; the engine's lower retirement routine is told (docs/re/entity-lifetime.md, "Destroyed or only
// unloaded"). Portable; host test tests/lifetime_test.cpp. The producer runs inside an engine teardown: it copies a few
// numbers into one atomic word, without a lock, an allocation or a wait (tests/lint_hold.py).
#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>

namespace kw::lifetime {

// The values of KILN_WORLD_RETIREMENT_* (kiln_world_lifetime_internal.h).
enum class Cause : uint8_t {
    Unknown = 0,    // not placed: the record's owner keeps its own rule
    Destroyed = 1,  // the game destroyed the entity
    Unloaded = 2,   // its area unloaded: it is coming back
};

struct Retirement {
    uint32_t entity = 0;
    Cause cause = Cause::Unknown;
    uint8_t reason = 0;  // the engine's own byte, for the log
};

// A world object's id has bit 31 set. Only those leave the game and come back.
inline constexpr uint32_t kWorldObjectBit = 0x8000'0000u;

// One spawn/DestroyEntity call running on a thread: the storage and id it was called with, the mode it passes on as the
// retirement's reason, and whether the game's per-frame step made the call.
struct DestroyFrame {
    uintptr_t storage = 0;
    uint32_t entity = 0;
    uint8_t mode = 0;
    bool from_sim_step = false;
};

// The DestroyEntity calls running on this thread, paired by the observers' before and after. Bounded: past kDepth a call
// is counted but not remembered, and its retirement is not placed. Zero-initialised (thread_local).
class DestroyFrames {
public:
    static constexpr unsigned kDepth = 8;
    void enter(const DestroyFrame& frame) {
        if (depth_ < kDepth) frames_[depth_] = frame;
        ++depth_;
    }
    void leave() {
        if (depth_) --depth_;
    }
    // The innermost call, when it is the one retiring this entity; null otherwise (no call, another entity's, or one too
    // deep to have been remembered).
    const DestroyFrame* retiring(uintptr_t storage, uint32_t entity) const {
        if (!depth_ || depth_ > kDepth) return nullptr;
        const DestroyFrame& f = frames_[depth_ - 1];
        return f.storage == storage && f.entity == entity ? &f : nullptr;
    }

private:
    DestroyFrame frames_[kDepth]{};
    unsigned depth_ = 0;
};

// What a retirement was. `frame` is DestroyEntity's call retiring this entity, null when there is none (the deserializer,
// the applier and world teardown call the retirement routine themselves). DestroyEntity's mode 2 is the area unload, and
// counts on its reason alone: the answer it leads to (keep waiting) loses nothing. A destroy needs DestroyEntity's call:
// mode 0 (gameplay and commands), or mode 1 from the per-frame step's destroy list. Mode 1 is also how every sweep of the
// world (teardown, a scene data swap, a session reset, a savegame load) clears objects that did not die, so from anywhere
// else it stays unknown. Never "destroyed" without that evidence.
inline Cause classify(uint8_t reason, const DestroyFrame* frame) {
    if (reason == 2) return Cause::Unloaded;
    if (!frame || frame->mode != reason) return Cause::Unknown;
    if (reason == 0 || (reason == 1 && frame->from_sim_step)) return Cause::Destroyed;
    return Cause::Unknown;
}

// Where one reader stands. Zeroed for a new reader; each reader keeps its own.
struct RetiredCursor {
    uint64_t instance = 0;
    uint64_t next = 0;
};

// Many writers (the game's threads), any number of readers. A slot is one atomic word holding the entity, the cause, the
// reason and which lap of the ring wrote it, so a reader never sees half a retirement and knows when one it wanted was
// written over. An overrun loses the oldest and counts them: a reader that missed any is told how many.
class RetiredRing {
public:
    // The cell loader retires at most 128 placements a step, and Kiln.Saves reads about every 25 steps (3200).
    static constexpr uint32_t kCapacity = 8192;

    // Once, before any writer. `instance` tells a reader of an earlier ledger (a reloaded service) that it is another one.
    void start(uint64_t instance) { instance_.store(instance ? instance : 1, std::memory_order_release); }

    // Any thread; no lock, no allocation, bounded.
    void push(uint32_t entity, Cause cause, uint8_t reason) { put(entity, static_cast<uint64_t>(cause), reason); }
    // A retirement that could not be read: readers count it as missed.
    void push_lost() { put(0, kLost, 0); }

    // The retirements since `c`, oldest first, at most `cap`: *count of them into `out`, *missed is how many the reader
    // will never get (written over, unreadable, or another instance). A retirement still being written ends the read
    // there, and comes next time.
    void read(RetiredCursor& c, Retirement* out, uint32_t cap, uint32_t* count, uint32_t* missed) const {
        *count = 0;
        const uint64_t head = head_.load(std::memory_order_acquire);
        const uint64_t instance = instance_.load(std::memory_order_acquire);
        uint64_t lost = 0;
        if (c.instance != instance) {
            if (c.instance) lost = 1;  // what the other one had left is unknown
            c = {instance, 0};
        }
        if (c.next > head) {
            ++lost;
            c.next = head;
        }
        if (head - c.next > kCapacity) {
            lost += head - kCapacity - c.next;
            c.next = head - kCapacity;
        }
        for (uint32_t i = 0; i < kCapacity && c.next < head && *count < cap; ++i) {
            const uint64_t word = slots_[c.next % kCapacity].load(std::memory_order_acquire);
            const uint32_t ahead = (lap_of(word) - lap_at(c.next)) & kLapMask;
            if (ahead >= kLapHalf) break;  // not written yet
            const uint64_t kind = (word >> 40) & 3u;
            if (ahead || kind == kLost) ++lost;
            else out[(*count)++] = {static_cast<uint32_t>(word), static_cast<Cause>(kind), static_cast<uint8_t>(word >> 32)};
            ++c.next;
        }
        *missed = lost > UINT32_MAX ? UINT32_MAX : static_cast<uint32_t>(lost);
    }

private:
    static constexpr uint64_t kLost = 3;
    static constexpr uint32_t kLapMask = 0x3fffffu, kLapHalf = 0x200000u;
    // Lap 0 is what a slot holds before its first write.
    static uint32_t lap_at(uint64_t sequence) { return static_cast<uint32_t>(sequence / kCapacity + 1) & kLapMask; }
    static uint32_t lap_of(uint64_t word) { return static_cast<uint32_t>(word >> 42); }

    void put(uint32_t entity, uint64_t kind, uint8_t reason) {
        const uint64_t sequence = head_.fetch_add(1, std::memory_order_acq_rel);
        const uint64_t word = static_cast<uint64_t>(lap_at(sequence)) << 42 | kind << 40 |
                              static_cast<uint64_t>(reason) << 32 | entity;
        auto& slot = slots_[sequence % kCapacity];
        uint64_t current = slot.load(std::memory_order_relaxed);
        // A writer held up for a whole lap must not put its old retirement over a newer one.
        for (int attempt = 0; attempt < 4; ++attempt) {
            const uint32_t behind = (lap_at(sequence) - lap_of(current)) & kLapMask;
            if (!behind || behind >= kLapHalf) return;
            if (slot.compare_exchange_strong(current, word, std::memory_order_release, std::memory_order_relaxed)) return;
        }
    }

    std::atomic<uint64_t> head_{0};
    std::atomic<uint64_t> instance_{1};
    std::atomic<uint64_t> slots_[kCapacity]{};
};

}  // namespace kw::lifetime
