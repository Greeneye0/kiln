// SPDX-License-Identifier: MIT
#pragma once
#include <algorithm>
#include <cmath>
#include <compare>
#include <limits>

namespace kpa {

// The progression pin takes seconds in the original clip. Leave the node's duration, GUID and loop bit alone.
// A negative end means no section in the running table, and "to the end" while reading a declaration.
struct ClipPart {
    float from = 0, to = -1, speed = 1;
    bool loop = false;
    float last = std::numeric_limits<float>::max();  // the latest second to give the game, once the clip is known
    auto operator<=>(const ClipPart&) const = default;

    // The game wraps a repeating clip that stands exactly at its length to its first picture (measured, client 27410447),
    // and a creature's state may repeat where its part does not. So a part's end at the clip's end is a millionth before it:
    // the same picture, also when the graph's length differs from the clip's by a float's last bits. kiln.creatures'
    // anim_time.h (kPinnedEnd) takes it for the end.
    static constexpr double kBeforeEnd = 1e-6;

    bool bound(float length) {
        const bool outside = from > length || to > length;
        from = std::min(from, length);
        to = to < 0 ? length : std::min(to, length);
        last = static_cast<float>(length * (1 - kBeforeEnd));
        return outside;
    }

    float second(double elapsed) const {
        if (to < 0) return static_cast<float>(elapsed);
        const double width = std::abs(double(to) - from);
        if (!width) return std::min(to, last);
        const double distance = elapsed * speed;
        if (!loop && distance >= width) return std::min(to, last);
        const double step = loop ? std::fmod(distance, width) : distance;
        return std::min(static_cast<float>(from + (from > to ? -step : step)), last);
    }
};

}  // namespace kpa
