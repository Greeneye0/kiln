// SPDX-License-Identifier: MIT
#pragma once
#include <algorithm>
#include <cmath>
#include <compare>

namespace kpa {

// The progression pin takes seconds in the original clip. Leave the node's duration, GUID and loop bit alone.
// A negative end means no section in the running table, and "to the end" while reading a declaration.
struct ClipPart {
    float from = 0, to = -1, speed = 1;
    bool loop = false;
    auto operator<=>(const ClipPart&) const = default;

    bool bound(float length) {
        const bool outside = from > length || to > length;
        from = std::min(from, length);
        to = to < 0 ? length : std::min(to, length);
        return outside;
    }

    float second(double elapsed) const {
        if (to < 0) return static_cast<float>(elapsed);
        const double width = std::abs(double(to) - from);
        if (!width) return to;
        const double distance = elapsed * speed;
        if (!loop && distance >= width) return to;
        const double step = loop ? std::fmod(distance, width) : distance;
        return static_cast<float>(from + (from > to ? -step : step));
    }
};

}  // namespace kpa
