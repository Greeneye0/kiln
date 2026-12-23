// SPDX-License-Identifier: MIT
// The game's answers about a player's skill points, kept while nothing they depend on changed (KR-HV2G, 0.2.0-dev.33.28).
// Pure logic: no game pointers, calls or public ABI (host-tested by tests/progression_kept_test.cpp).
//
// kiln.progression samples every player every 8 steps. Asking the game's sums each time runs every hook other mods have on
// them 7 times a second per player, whether or not anything changed: one such mod writes a log line per call, and a slow
// disk then holds the server's step. So a sample first takes a fingerprint of the bytes the answer depends on and asks the
// game only when it differs, or when the slow re-read is due.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>

namespace kiln::progression::kept {

// A 64-bit fingerprint. Not for untrusted input: a collision would keep an old answer until the slow re-read.
class Print {
public:
    void add(uint64_t v) { h_ = mix(h_ ^ v); }
    // Four lanes, so a tree of 40 KB costs a few microseconds.
    void bytes(const void* p, size_t n) {
        const auto* b = static_cast<const uint8_t*>(p);
        uint64_t lane[4] = {h_, h_ ^ kA, h_ ^ kB, h_ ^ (kA + kB)};
        size_t i = 0;
        for (; i + 32 <= n; i += 32)
            for (size_t k = 0; k < 4; ++k) lane[k] = turn((lane[k] ^ load(b + i + k * 8, 8)) * kA) * kB;
        for (size_t k = 0; k < 4; ++k) add(lane[k]);
        for (; i < n; i += 8) add(load(b + i, n - i < 8 ? n - i : 8));
        add(n);
    }
    uint64_t value() const { return h_; }

private:
    static constexpr uint64_t kA = 0x9e3779b97f4a7c15ull, kB = 0xc2b2ae3d27d4eb4full;
    static uint64_t turn(uint64_t v) { return v << 29 | v >> 35; }
    static uint64_t load(const uint8_t* p, size_t n) {
        uint64_t v = 0;
        std::memcpy(&v, p, n);
        return v;
    }
    static uint64_t mix(uint64_t v) {
        v = (v ^ v >> 32) * kA;
        v = (v ^ v >> 29) * kB;
        return v ^ v >> 32;
    }
    uint64_t h_ = kB;
};

// The slow re-read, for what no fingerprint shows (a mod that adds points from a store of its own through a hook on the
// game's sums): every player at least once in this many steps, 5.3 s at 60 a second. Short enough for a number a mod or an
// admin page shows; long enough that a hook which costs something there runs 1/40 as often as with every sample.
constexpr uint64_t kSampleSteps = 8, kReaskSteps = 320;

// The step a player's next slow re-read is due, after an answer at `step`: on the player's own beat, so players take turns
// (40 samples to share) even after a change that made all of them ask in the same step.
constexpr uint64_t next_ask(uint64_t step, uint32_t entity) {
    return step + kReaskSteps - (step + uint64_t{entity} * kSampleSteps) % kReaskSteps;
}

// One kept answer. `print` 0: the inputs could not be read, so nothing is kept and the next read asks again.
template <class Answer>
class Kept {
public:
    const Answer* find(uint64_t print, uint64_t step) const {
        return print && print == print_ && step >= asked_ && step < next_ ? &answer_ : nullptr;
    }
    void keep(uint64_t print, uint64_t step, uint32_t entity, const Answer& a) {
        print_ = print, asked_ = step, next_ = next_ask(step, entity), answer_ = a;
    }
    void forget() { print_ = 0; }

private:
    uint64_t print_ = 0, asked_ = 0, next_ = 0;
    Answer answer_{};
};

}  // namespace kiln::progression::kept
