// SPDX-License-Identifier: MIT
// kiln.combat: the HEAL correction for heals the game applies by changing the Health attribute directly
// (KILN_HEAL_ATTRIBUTE): the game gave `given` (after - before), the handlers want `want` (their Amount, 0 when
// canceled); the health it should end at, never below 1 for a target that had health, never above max. Host test
// tests/heal_math_test.cpp.
#pragma once
#include <algorithm>
#include <cstdint>

namespace kc {

inline int32_t corrected_health(int32_t cur, int32_t max, int32_t want, int32_t given) {
    // in 64 bits: want may be int.MaxValue ("heal to full"), and cur + (want - given) would wrap in 32
    const int64_t sum = int64_t{cur} + (int64_t{want} - int64_t{given});
    return static_cast<int32_t>(std::clamp<int64_t>(sum, cur >= 1 ? 1 : 0, std::max(max, 0)));
}

}  // namespace kc
