// SPDX-License-Identifier: MIT
#pragma once

#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>

namespace kw::rider_teleport {

using PadBytes = std::array<uint8_t, 204>;
using Target = std::array<int64_t, 3>;

// Stock pad composition at a fixed yaw of zero. The identity rotation makes the exact offset
// the sum of the pad's local and world float offsets. The engine truncates the scaled float.
inline bool spawn_pad_target(uint32_t rider, const Target& origin, const PadBytes& pad, Target* out) {
    if (!rider || rider > 1023 || pad[0] > 2) return false;  // stock StartLocation, SavePoint or Base
    const size_t selected = 4 + 40 * ((rider - 1) % 5);
    float offsets[6]{};
    std::memcpy(offsets, pad.data() + selected, sizeof offsets);
    Target target{};
    for (unsigned axis = 0; axis < 3; ++axis) {
        const float metres = offsets[axis] + offsets[axis + 3];
        if (!std::isfinite(metres) || std::abs(metres) > 128) return false;
        const auto delta = static_cast<int64_t>(metres * 4294967296.0f);
        if ((delta > 0 && origin[axis] > std::numeric_limits<int64_t>::max() - delta) ||
            (delta < 0 && origin[axis] < std::numeric_limits<int64_t>::min() - delta)) return false;
        target[axis] = origin[axis] + delta;
    }
    *out = target;
    return true;
}

}  // namespace kw::rider_teleport
