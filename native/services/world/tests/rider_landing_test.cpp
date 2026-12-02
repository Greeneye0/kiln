// SPDX-License-Identifier: MIT
#include "../rider_landing_checks.h"

#include <cassert>
#include <cstdio>

using namespace kw::landing;

int main() {
    const KilnVec3 feet{3704.2, 905.07, 1171};
    RiderLandingProofRequest proof{};
    assert(envelope(feet, 0.55, 1.82, &proof));
    assert(proof.center.y - proof.half_extents.y == feet.y);
    assert(!envelope(feet, 0.0, 1.82, &proof));
    assert(!envelope(feet, 0.55, 5.0, &proof));
    const auto standing = [&](const KilnVec3&, double, double* y) { *y = feet.y - 0.07; return true; };
    assert(support(feet, 0.4, standing));
    unsigned row = 0;
    assert(!support(feet, 0.4, [&](const KilnVec3& p, double bottom, double* y) {
        return ++row != 5 && standing(p, bottom, y);
    }));
    assert(!support(feet, 0.4, [&](const KilnVec3&, double, double* y) { *y = feet.y; return true; }));
    row = 0;
    assert(!support(feet, 0.4, [&](const KilnVec3&, double, double* y) {
        *y = feet.y - (++row == 4 ? 0.23 : 0.07);
        return true;
    }));
    std::puts("PASS recovery footprint, missing corners, same-surface contact and slope");
}
