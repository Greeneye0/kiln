// SPDX-License-Identifier: MIT
#pragma once
#include <cmath>
#include <limits>

namespace kbody {

// A finite factor can still produce a zero or infinite squared length in a float transform or sweep.
// Keep the requested factor in the look and on the wire. Use the game's value when the math cannot
// represent it (including subnormal lengths on workers that flush them to zero).
inline bool spatial_length(float value) {
    const double squared = static_cast<double>(value) * value;
    return squared >= std::numeric_limits<float>::min() && squared <= std::numeric_limits<float>::max();
}

inline float spatial_factor(float factor) { return spatial_length(factor) ? factor : 1.f; }

}  // namespace kbody
