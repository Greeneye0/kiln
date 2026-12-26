// SPDX-License-Identifier: MIT
// The slow parts a thread noted of late (kiln.internal.tickstats.host v4 slow_within, since 0.2.0-dev.33.35): this thread's
// last kKeep note_slow calls, each with the time it ended. kiln.net asks for the longest one of a wait it saw on the game's
// main thread (the store for received messages). Per thread, so no lock; only a part of 50 ms or more is ever noted, so
// a step without one costs nothing.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>

namespace kiln::tick::recent {

inline constexpr size_t kKeep = 32, kName = 63;

struct Ring {
    struct Slow {
        char name[kName] = {};
        uint8_t len = 0;
        float ms = 0;
        double end_ms = 0;
    };
    Slow at[kKeep];
    uint32_t next = 0;

    void note(const char* name, size_t len, float ms, double now_ms) noexcept {
        if (!name || !len) return;
        Slow& s = at[next++ % kKeep];
        s.len = static_cast<uint8_t>(std::min(len, kName));
        std::memcpy(s.name, name, s.len);
        s.ms = ms;
        s.end_ms = now_ms;
    }
    // The longest part that ended at or after since_ms: its name into out (cut at cap, no terminator), its time in ms_out.
    // Returns the name's length; 0: none.
    size_t longest(double since_ms, char* out, size_t cap, float* ms_out) const noexcept {
        const Slow* best = nullptr;
        for (const Slow& s : at)
            if (s.len && s.end_ms >= since_ms && (!best || s.ms > best->ms)) best = &s;
        if (ms_out) *ms_out = best ? best->ms : 0;
        if (!best || !out) return 0;
        const size_t n = std::min<size_t>(best->len, cap);
        std::memcpy(out, best->name, n);
        return n;
    }
};

}  // namespace kiln::tick::recent
