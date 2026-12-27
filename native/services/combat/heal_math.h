// SPDX-License-Identifier: MIT
// kiln.combat: the HEAL correction for heals the game applies by changing the Health attribute directly
// (KILN_HEAL_ATTRIBUTE): the game gave `given` (after - before), the handlers want `want` (their Amount, 0 when
// canceled); the health it should end at, never below 1 for a target that had health, never above max. Host test
// tests/heal_math_test.cpp.
#pragma once
#include <algorithm>
#include <cstdint>

namespace kc {

// The game stores signed health values. The difference and the magnitude of INT32_MIN need one extra bit.
inline int32_t health_delta(int32_t after, int32_t before) {
    return static_cast<int32_t>(std::clamp<int64_t>(int64_t{after} - before, INT32_MIN, INT32_MAX));
}
inline int32_t hit_amount(int32_t change) {
    return change < 0 ? health_delta(0, change) : change;
}

inline int32_t corrected_health(int32_t cur, int32_t max, int32_t want, int64_t given) {
    // in 64 bits: want may be int.MaxValue ("heal to full"), and cur + (want - given) would wrap in 32
    const int64_t sum = int64_t{cur} + (int64_t{want} - given);
    const int32_t floor = cur >= 1 ? 1 : 0;
    return static_cast<int32_t>(std::clamp<int64_t>(sum, floor, std::max(max, floor)));
}

// damage(): the request's amount, negative heals (KILN_DAMAGE_KILL ignores it). The record's health change is -amount,
// so INT32_MIN (which cannot be negated) is refused, as 0 is.
inline bool damage_amount_ok(bool kill, int32_t amount) {
    return kill || (amount != 0 && amount != INT32_MIN);
}

}  // namespace kc
