// SPDX-License-Identifier: MIT
// Between server steps only. A position match needs support at both feet and an unobstructed
// segment above them. kiln.queries sees terrain and building voxels, not prop colliders.
#pragma once
#include <cmath>
#include <cstddef>
#include "services/kiln_caps.h"
#include "services/kiln_queries.h"

namespace kroutines {
enum class Surface { Clear, Blocked, Unknown };

// The signatures can still resolve after the query service has faulted its ray.
inline bool ray_available(const KilnCapsApi* caps) {
    constexpr char name[] = "queries.voxel_ray";
    KilnCapRow ray{};
    ray.size = sizeof ray;
    return caps && caps->find && caps->find({name, sizeof name - 1}, &ray) == KILN_OK && ray.state == KILN_CAP_AVAILABLE;
}

inline Surface surface_between(const KilnQueriesApi* q, KilnOwner owner, const float from[3], const float to[3]) {
    if (!q || q->header.size < offsetof(KilnQueriesApi, ray_voxels_by) + sizeof(q->ray_voxels_by) || !q->ray_voxels_by)
        return Surface::Unknown;
    // One cell of the verified terrain/build grid (kiln_build.h, queries/placement_voxels.cpp).
    constexpr double cell = 0.5;
    auto ray = [&](KilnVec3 a, KilnVec3 b, bool support) {
        KilnQueryRayRequest request{sizeof request, 0, a, b};
        KilnQueryRayResult result{};
        result.size = sizeof result;
        if (q->ray_voxels_by(owner, &request, &result) != KILN_OK || !result.ok) return Surface::Unknown;
        if (!support) return result.hit ? Surface::Blocked : Surface::Clear;
        return result.hit && std::isfinite(result.position.y) && result.position.y <= a.y && result.position.y >= b.y
                   ? Surface::Clear : Surface::Blocked;
    };
    const KilnVec3 a{from[0], from[1] + cell, from[2]}, b{to[0], to[1] + cell, to[2]};
    if (auto s = ray(a, {a.x, from[1] - cell, a.z}, true); s != Surface::Clear) return s;
    if (a.x == b.x && a.y == b.y && a.z == b.z) return Surface::Clear;
    if (auto s = ray(b, {b.x, to[1] - cell, b.z}, true); s != Surface::Clear) return s;
    return ray(a, b, false);
}
}  // namespace kroutines
