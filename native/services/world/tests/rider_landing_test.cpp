// SPDX-License-Identifier: MIT
#include "../rider_landing_checks.h"

#include <cassert>
#include <cmath>
#include <cstdio>

using namespace kw::landing;

static bool near(double a, double b) { return std::abs(a - b) < 1e-9; }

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
    double top = 0;
    assert(support(feet, 0.4, standing, &top) && top == feet.y - 0.07);

    // The voxel volume starts on the first whole 0.5 m cell above the surface: the surface cell itself is always
    // partly filled, which the volume query can only report as uncertain.
    assert(voxel_floor(905.0) == 905.0 + kVoxelFloorGap);
    assert(voxel_floor(905.01) == 905.5 + kVoxelFloorGap);
    assert(voxel_floor(904.99) == 905.0 + kVoxelFloorGap);
    RiderLandingProofRequest voxels{}, mid{};
    // A surface on a cell boundary leaves the whole body above it.
    assert(voxel_box(proof, feet.y - 0.07, &voxels) && voxels.center.y == proof.center.y &&
           voxels.half_extents.y == proof.half_extents.y);
    // A surface inside a cell: the voxel box starts on the cell above.
    assert(envelope({feet.x, 905.27, feet.z}, 0.55, 1.82, &mid));
    assert(voxel_box(mid, 905.2, &voxels));
    assert(near(voxels.center.y + voxels.half_extents.y, mid.center.y + mid.half_extents.y));
    assert(near(voxels.center.y - voxels.half_extents.y, 905.5 + kVoxelFloorGap));
    assert(voxels.half_extents.x == mid.half_extents.x && voxels.half_extents.z == mid.half_extents.z);
    // In the air the whole body is checked.
    assert(voxel_box(proof, feet.y - 3.0, &voxels) && voxels.center.y == proof.center.y &&
           voxels.half_extents.y == proof.half_extents.y);
    // A floor too close to the top leaves no meaningful volume.
    assert(!voxel_box(proof, proof.center.y + proof.half_extents.y - 0.1, &voxels));

    // The integrated origin check cannot exclude the rider: a candidate that overlaps its current body is unproven.
    RiderLandingProofRequest here{}, aside{};
    assert(envelope({feet.x + 1.6, feet.y, feet.z}, 0.55, 1.82, &aside));
    assert(envelope({feet.x, feet.y + 1.2, feet.z}, 0.55, 1.82, &here));
    assert(overlaps(proof, here) && overlaps(here, proof));
    assert(!overlaps(proof, aside));
    RiderLandingProofRequest above{};
    assert(envelope({feet.x, feet.y + 1.9, feet.z}, 0.55, 1.82, &above) && !overlaps(proof, above));

    // After a move the rider's own origin sits at its feet: the origin box starts just above them.
    RiderLandingProofRequest upper{};
    assert(upper_box(proof, kOwnOriginGap, &upper));
    assert(near(upper.center.y - upper.half_extents.y, feet.y + kOwnOriginGap));
    assert(near(upper.center.y + upper.half_extents.y, proof.center.y + proof.half_extents.y));
    // Before a move the origin box reaches below the candidate's feet: a prop standing on the same ground has its
    // origin at the surface, under the feet. The rider's own origins (at its feet) must stay outside it.
    RiderLandingProofRequest reach{};
    assert(reach_box(proof, kGroundDepth, &reach));
    assert(near(reach.center.y - reach.half_extents.y, feet.y - kGroundDepth));
    assert(near(reach.center.y + reach.half_extents.y, proof.center.y + proof.half_extents.y));
    assert(near(reach.half_extents.x, proof.half_extents.x) && near(reach.half_extents.z, proof.half_extents.z));
    assert(!reach_box(proof, 0.0, &reach) && !reach_box(proof, -0.1, &reach));
    RiderLandingProofRequest own{};
    // An escape 2 m above the rider: its origins are well below the reach.
    own_origins({feet.x, feet.y - 2.0, feet.z}, proof.half_extents.x, &own);
    assert(near(own.center.y - own.half_extents.y, feet.y - 2.0 - kOwnOriginGap));
    assert(near(own.center.y + own.half_extents.y, feet.y - 2.0 + kOwnOriginGap));
    assert(!overlaps(reach, own));
    // 0.2 m above the rider, or the rider standing inside the candidate's height: unproven.
    own_origins({feet.x, feet.y - 0.2, feet.z}, proof.half_extents.x, &own);
    assert(overlaps(reach, own));
    own_origins({feet.x, feet.y + 1.5, feet.z}, proof.half_extents.x, &own);
    assert(overlaps(reach, own));
    own_origins({feet.x + 1.6, feet.y - 0.1, feet.z}, proof.half_extents.x, &own);
    assert(!overlaps(reach, own));
    // Escape heights: a fine grid. The support slab under the feet is deeper than one grid step, so a blocker top
    // anywhere in the range is in the slab of a grid height at most one step (plus the slab's top gap) above it.
    const auto heights = escape_heights();
    assert(heights.size() == 19 && near(heights.front(), 0.25) && near(heights.back(), 2.5));
    for (size_t i = 1; i < heights.size(); ++i) assert(near(heights[i] - heights[i - 1], kEscapeStep));
    assert(kSlabDepth - kSlabTop > kEscapeStep);
    for (double top = 0.30; top < 2.3; top += 0.01) {
        bool found = false;
        for (const double h : heights) {
            RiderLandingProofRequest slab{};
            support_slab({0, h, 0}, 0.5, &slab);
            assert(near(slab.half_extents.x, 0.5) && near(slab.half_extents.z, 0.5));
            if (slab.center.y - slab.half_extents.y <= top && top <= slab.center.y + slab.half_extents.y) {
                assert(h > top && h - top <= kEscapeStep + kSlabTop + 1e-9);
                found = true;
                break;
            }
        }
        assert(found);
    }
    // A candidate standing on a prop (an escape onto a table, a stock pad on its platform): the collider check starts
    // just above the feet, so the supporting top itself is not a contact; the slab under the feet proves support and
    // the native verification (ground above the feet) covers the gap.
    RiderLandingProofRequest prop{};
    assert(prop_floor_box(proof, &prop));
    assert(near(prop.center.y - prop.half_extents.y, feet.y + kPropFloorGap));
    assert(near(prop.center.y + prop.half_extents.y, proof.center.y + proof.half_extents.y));
    assert(kPropFloorGap < kGroundGap && kPropFloorGap > kSlabTop);
    // A final revalidation refused for lack of budget (a per-step query quota or the scan's time budget) did not find
    // the destination blocked: the same destination may be retried, a bounded number of times.
    for (const char* why : {"OriginBudget", "VolumeBudget", "RayBudget", "OriginScanLimit"}) assert(transient_refusal(why));
    // The origin scan refuses above its world entity limit while streaming briefly loads more of the world (22k right
    // after a bot teleport on the lab, 13k once it settles): that says nothing about the destination, so it waits.
    for (const char* reason : {"BudgetExceeded", "FrameBudget"}) {
        const auto r = origin_refusal(reason);
        assert(r.wait && std::string_view(r.why) == "OriginBudget");
    }
    {
        const auto r = origin_refusal("OriginScanLimit");
        assert(r.wait && std::string_view(r.why) == "OriginScanLimit");
    }
    {
        const auto r = origin_refusal("WorldNotReady");
        assert(!r.wait && std::string_view(r.why) == "OriginWorldNotReady");
    }
    for (const char* reason : {"OriginUnreadable", "", "Anything"}) {
        const auto r = origin_refusal(reason);
        assert(!r.wait && std::string_view(r.why) == "OriginUnresolved");
    }
    for (const char* why : {"EntityOriginInBody", "ColliderInBody", "VoxelInBody", "SelfOverlap", "RealmUnavailable",
                            "RouteChanged", "NoSupport", "", static_cast<const char*>(nullptr)})
        assert(!transient_refusal(why));
    assert(kSameDestinationRetries == 3);
    // A guarded move carries a complete check of its own step or the step before; never an older one or none.
    assert(check_fresh(10, 10) && check_fresh(11, 10));
    assert(!check_fresh(12, 10) && !check_fresh(9, 10) && !check_fresh(10, 0));
    std::puts("PASS recovery footprint, missing corners, same-surface contact and slope");
    std::puts("PASS voxel floor above the surface cell, self overlap, own-origin box and ground-reaching origin box");
}
