// SPDX-License-Identifier: MIT
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <limits>

namespace offer_reach {
// Server geometry in metres. A joint is a box with no extent. Matches OfferReach.Shape.
struct Shape {
    uint32_t entity, range;
    double reach;
    float root[3], center[3], half[3], rotation[4];
};
static_assert(sizeof(Shape) == 72);  // kiln-game-value: not a game value: Kiln internal ABI

inline bool valid(const Shape& s) {
    if (!s.entity || !s.range || !(s.reach > 0) || !std::isfinite(s.reach)) return false;
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(s.root[i]) || !std::isfinite(s.center[i]) ||
            !std::isfinite(s.half[i]) || s.half[i] < 0) return false;
    float norm = 0;
    for (float v : s.rotation) norm += v * v;
    return std::abs(norm - 1) < .001f;
}

// Return a fraction of ordinary reach, squared, for the game's comparison and ranking.
// Outside either limit return a miss even in build mode. Leave angle, sight and the
// choice among candidates to the game. See docs/re/gameplay.md, OfferDistance.
inline float score(const Shape& s, const float* feet) {
    constexpr auto miss = (std::numeric_limits<float>::max)();
    float pos[3], range2 = 0;
    for (int i = 0; i < 3; ++i) {
        const float d = feet[i] - s.root[i];
        range2 += d * d;
        pos[i] = feet[i] - s.center[i];
    }
    if (!(range2 <= float(s.range) * s.range)) return miss;
    // Rotate into box space by the conjugate of the unit quaternion.
    const auto* q = s.rotation;
    float twice[3];
    for (int i = 0; i < 3; ++i) {
        const int j = (i + 1) % 3, k = (i + 2) % 3;
        twice[i] = 2 * (q[j] * pos[k] - q[k] * pos[j]);
    }
    float distance2 = 0;
    for (int i = 0; i < 3; ++i) {
        const int j = (i + 1) % 3, k = (i + 2) % 3;
        const float local = pos[i] - q[3] * twice[i] + q[j] * twice[k] - q[k] * twice[j];
        const float excess = (std::max)(std::abs(local) - s.half[i], 0.f);
        distance2 += excess * excess;
    }
    const double fraction = std::sqrt(distance2) / s.reach;
    if (!(fraction <= 1)) return miss;
    // Scale accepted distances to the ordinary picker as documented in docs/re/gameplay.md.
    return static_cast<float>(fraction * fraction * 1.25 * 1.25);
}
}  // namespace offer_reach
