// SPDX-License-Identifier: MIT
#pragma once

#include "flight_math.h"

namespace kcc {

struct LandApproach {
    FlightVector move;
    bool stop;
};

// Approach a verified support column with limited translation. Start the engine's stop-flight
// transition only within the body clearance window and after slowing down.
inline LandApproach land_approach(float dx, float height, float dz, const FlightVector& current,
                                  float release, float climb_mps) {
    const float offset = std::hypot(dx, dz);
    if (offset > 0.16f) {
        const float scale = std::min(1.0f, offset * 0.2f) / offset;
        return {{dx * scale, 0, dz * scale}, false};
    }
    if (height < -0.05f) return {{}, false};
    if (height <= release) {
        const float speed = std::hypot(current.x, current.y, current.z);
        return {{}, speed <= 0.35f};
    }
    const float descent = std::min({climb_mps * 0.75f, 3.0f, 0.45f + (height - release) * 0.6f});
    return {{0, -descent / climb_mps, 0}, false};
}

}  // namespace kcc
