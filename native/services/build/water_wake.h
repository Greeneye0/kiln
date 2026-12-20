// SPDX-License-Identifier: MIT
// gate: binder worldState (the water simulation's sleeping chunks: lab-only counts for kiln.build's debug channel)
// The game's water simulation lets a chunk flow ("active") or sleep ("stored"). A sleeping chunk that must flow again gets
// a wake request; the maintenance step (build/WaterMaintenance, once a step) wakes at most 6 of them. A chunk whose wake
// fails goes into a set of failed wakes, which the step copies into a fixed 100-entry array to retry. With more than 100 in
// the set the copy is refused: none is retried again before the world closes (docs/re/world.md "Waking a sleeping chunk, and
// the 100-chunk ceiling"). This header reads the counts behind that for the lab debug channel (waterstore, waterwatch).
// Header-only and free of Windows and game dependencies: the host tests run it.
#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>

namespace kb::water_wake {

// kiln-game-value: kept: the retry array's size in build/WaterMaintenance (S:0x9145f2 / C:0x11ab642 on 27410843 /
// 27410447: capacity 0x64, no allocator to grow it with). The same on the 9 pinned builds that have the set.
inline constexpr int32_t kRetryLimit = 100;

// Offsets in the simulation's world ([sim + sim_world]) and, for the mode, in the simulation. -1: not on this build.
struct Offsets {
    int64_t sim_world = -1;
    int64_t requests = -1;  // u32: sleeping chunks asked to flow again
    int64_t failed = -1;    // u32: those whose wake failed (over kRetryLimit: never retried)
    int64_t active = -1;    // u64, low half: flowing chunks
    int64_t stored = -1;    // u64, low half: sleeping chunks
    int64_t reload = -1;    // u64, low half: SceneChunks reloading after a reset (a wake in one fails)
    int64_t mode = -1;      // u8 at sim + mode: 2 where this process runs the world
};

struct Counts {  // -1: unknown
    int32_t mode = -1, active = -1, stored = -1, requests = -1, failed = -1, reload = -1;
    bool operator==(const Counts&) const = default;
};

// copy(dst, src, bytes) -> false where the memory cannot be read.
template <class Copy>
Counts read_counts(const void* sim, const Offsets& o, Copy&& copy) noexcept {
    Counts c{};
    if (!sim) return c;
    const auto* s = static_cast<const uint8_t*>(sim);
    uint8_t mode = 0;
    if (o.mode >= 0 && copy(&mode, s + o.mode, sizeof mode)) c.mode = mode;
    uintptr_t world = 0;
    if (o.sim_world < 0 || !copy(&world, s + o.sim_world, sizeof world) || !world) return c;
    auto u32 = [&](int64_t at, int32_t& out) noexcept {
        uint32_t v = 0;
        if (at >= 0 && copy(&v, reinterpret_cast<const void*>(world + static_cast<uintptr_t>(at)), sizeof v))
            out = static_cast<int32_t>(std::min<uint32_t>(v, INT32_MAX));
    };
    u32(o.active, c.active);
    u32(o.stored, c.stored);
    u32(o.requests, c.requests);
    u32(o.failed, c.failed);
    u32(o.reload, c.reload);
    return c;
}

// What a waterwatch saw, one sample a server step.
struct Watch {
    Counts last{};
    bool any = false;
    int32_t max_failed = 0, max_requests = 0, max_reload = 0;
    uint64_t samples = 0;
    uint64_t over = 0;         // samples with more than kRetryLimit failed wakes
    uint64_t reloading = 0;    // samples with a SceneChunk reloading
    uint64_t over_run = 0;     // the current unbroken run of those over the limit
    uint64_t over_longest = 0;

    // true: a wake count, the failed set or the reload list moved since the last sample (worth a line).
    bool add(const Counts& c) noexcept {
        const bool moved = !any || c.requests != last.requests || c.failed != last.failed || c.reload != last.reload;
        any = true;
        last = c;
        ++samples;
        max_failed = std::max(max_failed, c.failed);
        max_requests = std::max(max_requests, c.requests);
        max_reload = std::max(max_reload, c.reload);
        if (c.reload > 0) ++reloading;
        if (c.failed > kRetryLimit) {
            ++over;
            over_longest = std::max(over_longest, ++over_run);
        } else {
            over_run = 0;
        }
        return moved;
    }
};

}  // namespace kb::water_wake
