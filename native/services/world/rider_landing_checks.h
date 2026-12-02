// SPDX-License-Identifier: MIT
#pragma once

#include "rider_landing.h"

#include <algorithm>
#include <array>
#include <cmath>

namespace kw::landing {

inline constexpr auto nearby_offsets = std::array<std::array<double, 2>, 5>{{
    {0, 0}, {1.6, 0}, {-1.6, 0}, {0, 1.6}, {0, -1.6},
}};
inline constexpr double kGroundGap = 0.07;
inline constexpr double kGroundDepth = 0.25;
inline constexpr double kSupportHeightSpread = 0.12;

inline bool envelope(const KilnVec3& feet, double width, double height, RiderLandingProofRequest* out) {
    if (!(width >= 0.15 && width <= 2.0 && height >= 0.7 && height <= 4.0)) return false;
    const double radius = width * 0.5 + 0.05;
    const double body = height * 0.5 + 0.025;
    out->center = {feet.x, feet.y + body, feet.z};
    out->half_extents = {radius, body, radius};
    return true;
}

template<class Ray>
bool support(const KilnVec3& feet, double radius, Ray&& down) {
    // Surface support under the center and four corners. A body-sized volume is checked separately.
    const std::array<std::array<double, 2>, 5> offsets{{
        {0, 0}, {-radius, -radius}, {-radius, radius}, {radius, -radius}, {radius, radius},
    }};
    double lowest = feet.y, highest = feet.y - kGroundDepth;
    for (const auto& offset : offsets) {
        const KilnVec3 from{feet.x + offset[0], feet.y, feet.z + offset[1]};
        double hit_y = 0;
        if (!down(from, from.y - kGroundDepth, &hit_y) ||
            !(hit_y < from.y - 0.005 && hit_y >= from.y - kGroundDepth)) return false;
        lowest = std::min(lowest, hit_y);
        highest = std::max(highest, hit_y);
    }
    return highest - lowest <= kSupportHeightSpread;
}

}  // namespace kw::landing
