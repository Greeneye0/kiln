// SPDX-License-Identifier: MIT
#pragma once

#include "kiln_api.h"

#include <algorithm>
#include <array>
#include <cstdint>
#include <string_view>
#include <cmath>

// The upright body box a rider occupies when standing with its feet at a point.
struct RiderLandingProofRequest {
    KilnVec3 center;
    KilnVec3 half_extents;
};

namespace kw::landing {

// Concentric cardinal search rings around the rider: own column, 1.6 m (foot/tight spaces), 2.8 m (medium mounts such
// as wolves ~2.0 m collider reach), and 4.0 m (large mounts such as Snow Sabertooth ~3.0 m collider reach under the
// conservative collider mask).
inline constexpr auto nearby_offsets = std::array<std::array<double, 2>, 13>{{
    {0, 0},
    {1.6, 0}, {-1.6, 0}, {0, 1.6}, {0, -1.6},
    {2.8, 0}, {-2.8, 0}, {0, 2.8}, {0, -2.8},
    {4.0, 0}, {-4.0, 0}, {0, 4.0}, {0, -4.0},
}};
inline constexpr double kNearbyReach = 4.25;  // outer nearby ring (4.0 m) plus 0.25 m horizontal drift margin
static_assert([] {
    for (const auto& d : nearby_offsets) {
        if (d[0] * d[0] + d[1] * d[1] > kNearbyReach * kNearbyReach) return false;
    }
    return true;
}(), "every nearby_offsets entry must lie within kNearbyReach");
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

// The volume query reads whole 0.5 m voxel cells and reports a partly filled cell as uncertain, so a box that
// reaches into the surface cell never proves clear. Its voxel part starts on the next cell boundary above the
// surface; the layer below is covered by the support rays, the collider and origin checks and the native
// standing check after the move.
inline constexpr double kVoxelCell = 0.5;
inline constexpr double kVoxelFloorGap = 0.001953125;  // exact in binary
inline constexpr double kVoxelMinimum = 0.25;
// The rider's own origin is at its feet; after a move the origin box starts this far above them.
inline constexpr double kOwnOriginGap = 0.0625;

inline double voxel_floor(double surface) {
    return std::ceil(surface / kVoxelCell) * kVoxelCell + kVoxelFloorGap;
}

inline bool voxel_box(const RiderLandingProofRequest& body, double surface, RiderLandingProofRequest* out) {
    const double low = body.center.y - body.half_extents.y, high = body.center.y + body.half_extents.y;
    const double floor = std::max(low, voxel_floor(surface));
    if (!(high - floor >= kVoxelMinimum)) return false;
    *out = body;
    if (floor == low) return true;
    out->half_extents.y = (high - floor) * 0.5;
    out->center.y = high - out->half_extents.y;
    return true;
}

// Native verification after a move has only the settled feet height (no 5-ray footprint scan). Walkable terrain across
// the footprint may rise up to kSupportHeightSpread above the center feet, and a settled capsule can sit a few
// millimetres below a 0.5 m voxel-cell boundary while the surface cell above it is still partly filled (uncertain).
// Starting the settled voxel box above here_y + kSupportHeightSpread skips that surface cell while keeping the torso
// and head voxel check intact alongside MovementCollider's lower-body contact checks.
inline bool settled_voxel_box(const RiderLandingProofRequest& body, double here_y, RiderLandingProofRequest* out) {
    return voxel_box(body, here_y + kSupportHeightSpread, out);
}

inline bool overlaps(const RiderLandingProofRequest& a, const RiderLandingProofRequest& b) {
    return std::abs(a.center.x - b.center.x) <= a.half_extents.x + b.half_extents.x &&
           std::abs(a.center.y - b.center.y) <= a.half_extents.y + b.half_extents.y &&
           std::abs(a.center.z - b.center.z) <= a.half_extents.z + b.half_extents.z;
}

inline bool upper_box(const RiderLandingProofRequest& body, double gap, RiderLandingProofRequest* out) {
    const double low = body.center.y - body.half_extents.y + gap, high = body.center.y + body.half_extents.y;
    if (!(gap > 0 && high - low >= kVoxelMinimum)) return false;
    *out = body;
    out->half_extents.y = (high - low) * 0.5;
    out->center.y = high - out->half_extents.y;
    return true;
}

// Escape candidates: feet heights above the blocker's base on a fine grid, and the support slab under the feet that
// an escape without voxel support must touch. The slab is deeper than one grid step, so a blocker top anywhere in
// the range lies in the slab of a grid height at most one step above it.
inline constexpr double kEscapeLow = 0.25, kEscapeHigh = 2.5, kEscapeStep = 0.125;
inline constexpr double kSlabTop = 0.005, kSlabDepth = 0.18;

inline std::array<double, 19> escape_heights() {
    std::array<double, 19> out{};
    for (size_t i = 0; i < out.size(); ++i) out[i] = kEscapeLow + kEscapeStep * static_cast<double>(i);
    return out;
}

inline void support_slab(const KilnVec3& feet, double half, RiderLandingProofRequest* out) {
    out->center = {feet.x, feet.y - (kSlabTop + kSlabDepth) * 0.5, feet.z};
    out->half_extents = {half, (kSlabDepth - kSlabTop) * 0.5, half};
}

// A prop-support slab query takes no exclusions: reject a slab that overlaps the rider's own body, or an escape
// directly above where the rider stands reads the rider's own head collider as prop support.
inline bool prop_support_slab(const KilnVec3& feet, double width, const RiderLandingProofRequest& self,
                              RiderLandingProofRequest* out) {
    support_slab(feet, std::max(0.1, width * 0.4), out);
    return !overlaps(*out, self);
}

// A candidate standing on a prop (an escape onto a table, a stock pad on its platform): the collider check starts
// kPropFloorGap above the feet, so the supporting top is not a contact. The support slab proves the contact below and
// the native verification after the move reports any ground more than 0.05 m above the feet.
inline constexpr double kPropFloorGap = 0.05;
inline bool prop_floor_box(const RiderLandingProofRequest& body, RiderLandingProofRequest* out) {
    return upper_box(body, kPropFloorGap, out);
}

// A guarded move is submitted only with the proof of a complete check made on that step or the step before it.
inline bool check_fresh(uint64_t now, uint64_t checked) { return checked && now >= checked && now - checked <= 1; }

// A final revalidation refused for lack of budget (a per-step query quota or the origin scan's time budget) did not
// find the destination blocked: the same destination may be checked and submitted again, a bounded number of times.
inline constexpr uint32_t kSameDestinationRetries = 3;
inline bool transient_refusal(const char* why) {
    if (!why) return false;
    const std::string_view w(why);
    return w == "OriginBudget" || w == "VolumeBudget" || w == "RayBudget" || w == "OriginScanLimit";
}

// A refused placement-origin query. Budget refusals and the scan's world entity limit say nothing about the box: the
// limit is passed while streaming briefly loads more of the world (22k entities right after a teleport on the lab
// world, 13k once it settles), so both wait (bounded by the recovery deadline) instead of rejecting the candidate.
struct OriginRefusal {
    const char* why;
    bool wait;
};
inline OriginRefusal origin_refusal(std::string_view reason) {
    if (reason == "BudgetExceeded" || reason == "FrameBudget") return {"OriginBudget", true};
    if (reason == "OriginScanLimit") return {"OriginScanLimit", true};
    if (reason == "WorldNotReady") return {"OriginWorldNotReady", false};
    return {"OriginUnresolved", false};
}

// Before a move: the body box reaching `depth` below the feet, so a prop standing on the same ground (its origin at
// the surface, under the candidate's feet) is inside the origin check.
inline bool reach_box(const RiderLandingProofRequest& body, double depth, RiderLandingProofRequest* out) {
    if (!(depth > 0)) return false;
    *out = body;
    out->half_extents.y = body.half_extents.y + depth * 0.5;
    out->center.y = body.center.y - depth * 0.5;
    return true;
}

// Where the rider's own entity origins can be: within kOwnOriginGap of its feet (lab-measured on 27054986). The
// integrated origin check takes no exclusions, so a pre-move origin box that overlaps this is unproven.
inline void own_origins(const KilnVec3& feet, double radius, RiderLandingProofRequest* out) {
    out->center = feet;
    out->half_extents = {radius, kOwnOriginGap, radius};
}

template<class Ray>
bool support(const KilnVec3& feet, double radius, Ray&& down, double* top = nullptr) {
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
    if (top) *top = highest;
    return highest - lowest <= kSupportHeightSpread;
}

}  // namespace kw::landing
