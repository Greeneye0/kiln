// SPDX-License-Identifier: MIT
// gate: binder worldState (the water simulation's sleeping chunks: its set of failed wakes, and lab-only counts)
// The game's water simulation lets a chunk flow ("active") or sleep ("stored"). A sleeping chunk that must flow again gets
// a wake request; the maintenance step (build/WaterMaintenance, once a step) wakes a few of them a step. A chunk whose wake
// fails goes into a set of failed wakes (at most 128: it cannot grow), which the step copies into a fixed 100-entry array to
// retry. With more than 100 in the set the copy is refused: none is retried again before the world is loaded again
// (docs/re/world.md "Waking a sleeping chunk, and the 100-chunk ceiling"). This header empties that set in time, at most
// once a second (before_step, for water_wake.cpp), and reads the counts behind it for the lab debug channel (waterstore,
// waterwatch).
// Header-only and free of Windows and game dependencies: the host tests run it.
#pragma once

#include <algorithm>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <iterator>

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

// ---- the fix: the set of failed wakes is emptied before it blocks itself ----
// The set is one of the game's hash sets of chunk numbers: a bit per place (bits), the places (capacity, a power of two),
// the numbers, the count. The world's set gets 256 places when its water is made (S:0x8967c0 on 27410843) and then loses
// its allocator, so the game's insert records at most 128 (half the places) and simply drops a further failure. Emptying it
// is what the game itself does there: the bits to 0, then the count to 0; the numbers stay where they are, unread. Every
// chunk in it still has its wake request in the other map, so the step's normal pass tries those wakes again, up to 100 a
// step, and puts the ones that fail again back in the set.
struct FailedSet {
    int64_t sim_world = -1;  // the world: [sim + sim_world]
    int64_t count = -1;      // u32 in the world: how many failed wakes
    int64_t bits = -1;       // u64*: one bit a place
    int64_t capacity = -1;   // u64: places
    int64_t limit = -1;      // the retry array's size: at or under it the game retries every one itself
    bool valid() const noexcept {
        auto field = [](int64_t at, int64_t align) { return at > 0 && at < 0x100000 && at % align == 0; };
        return field(sim_world, 8) && field(count, 4) && field(bits, 8) && field(capacity, 8) && limit > 0 && limit < 0x10000;
    }
};

enum class Release : uint8_t {
    NotNeeded,   // at or under the limit (or no world): nothing written
    Emptied,
    Unexpected,  // the memory does not look like that set: nothing written
    Unreadable,  // a read or write failed
};
struct Released {
    Release what = Release::NotNeeded;
    uint32_t count = 0;  // the failed wakes the set held
};

inline constexpr uint64_t kMaxPlaces = 1ull << 26;  // far above a whole map's chunks: a bound on what is read

// Call it before the maintenance step, on the thread that runs it (nothing else in the game touches the set then).
// copy(dst, src, bytes) -> false where the memory cannot be read or written. Over the limit only: the set is checked
// first (its size, and as many bits set as it counts), so a layout this build does not have is never written. The bits are
// cleared before the count: a write that fails half way leaves the count at or above the bits, never below. (More bits
// than its count, with a count of 100 or fewer, would make the game's retry copy overflow its 100-entry array, a fatal
// error.)
template <class Copy>
Released release_failed(void* sim, const FailedSet& f, Copy&& copy) noexcept {
    if (!sim || !f.valid()) return {};
    uintptr_t world = 0;
    if (!copy(&world, static_cast<const uint8_t*>(sim) + f.sim_world, sizeof world)) return {Release::Unreadable, 0};
    if (!world) return {};
    auto at = [world](int64_t field) noexcept { return reinterpret_cast<void*>(world + static_cast<uintptr_t>(field)); };
    uint32_t count = 0;
    if (!copy(&count, at(f.count), sizeof count)) return {Release::Unreadable, 0};
    if (count <= static_cast<uint64_t>(f.limit)) return {Release::NotNeeded, count};
    uint64_t bits = 0, places = 0;
    if (!copy(&bits, at(f.bits), sizeof bits) || !copy(&places, at(f.capacity), sizeof places)) return {Release::Unreadable, count};
    if (!bits || bits % alignof(uint64_t) || !std::has_single_bit(places) || places < 64 || places > kMaxPlaces || count > places / 2)
        return {Release::Unexpected, count};
    constexpr uint64_t kWords = 64;
    uint64_t buf[kWords];
    const uint64_t words = places / 64;
    uint64_t set = 0;
    for (uint64_t i = 0; i < words; i += kWords) {
        const uint64_t n = std::min(kWords, words - i);
        if (!copy(buf, reinterpret_cast<const void*>(bits + i * 8), n * 8)) return {Release::Unreadable, count};
        for (uint64_t k = 0; k < n; ++k) set += static_cast<uint64_t>(std::popcount(buf[k]));
    }
    if (set != count) return {Release::Unexpected, count};
    std::fill(std::begin(buf), std::end(buf), 0ull);
    for (uint64_t i = 0; i < words; i += kWords)
        if (!copy(reinterpret_cast<void*>(bits + i * 8), buf, std::min(kWords, words - i) * 8)) return {Release::Unreadable, count};
    const uint32_t none = 0;
    if (!copy(at(f.count), &none, sizeof none)) return {Release::Unreadable, count};
    return {Release::Emptied, count};
}

// ---- how often Kiln acts, and how often it says so ----
// Over the limit the game never shrinks the set again, so there is nothing to wait for: the first emptying is at once. But
// wakes that keep failing (a scene that stays on the reload list, a full water heap) refill it within two or three steps
// of every emptying. Between emptyings the game parks those chunks in the set and keeps waking the others (its normal pass
// skips the set); emptying every other step would put them back in its way and add up to 100 tries a step. So Kiln empties
// the set at most once a kGapMs. After the first line, a line at most once a kLineGapMs, with what happened since.
inline constexpr uint64_t kGapMs = 1000;
inline constexpr uint64_t kLineGapMs = 60000;

struct Pace {
    enum class Say : uint8_t { Nothing, First, Again };
    struct Line {
        Say say = Say::Nothing;
        uint64_t times = 0, chunks = 0;  // emptyings, and the failed wakes they held, since the last line (First: this one)
    };
    uint64_t last_ms = 0;              // the clock at the last emptying
    uint64_t times = 0, chunks = 0;    // in all
    uint64_t line_ms = 0, line_times = 0, line_chunks = 0;  // at the last line

    bool due(uint64_t now_ms) const noexcept { return times == 0 || now_ms - last_ms >= kGapMs; }
    Line emptied(uint64_t now_ms, uint32_t count) noexcept {
        last_ms = now_ms;
        ++times;
        chunks += count;
        if (times > 1 && now_ms - line_ms < kLineGapMs) return {};
        const Line l{times == 1 ? Say::First : Say::Again, times - line_times, chunks - line_chunks};
        line_ms = now_ms, line_times = times, line_chunks = chunks;
        return l;
    }
};

struct Acted {
    bool looked = false;  // false: not due, nothing read
    Released r{};
    Pace::Line line{};
};

// The Before-hook's work for one step: when due, release_failed, and the pace's note of an emptying.
template <class Copy>
Acted before_step(void* sim, const FailedSet& f, Copy&& copy, uint64_t now_ms, Pace& pace) noexcept {
    if (!pace.due(now_ms)) return {};
    Acted a{true, release_failed(sim, f, copy), {}};
    if (a.r.what == Release::Emptied) a.line = pace.emptied(now_ms, a.r.count);
    return a;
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
