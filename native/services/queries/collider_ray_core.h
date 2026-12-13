// SPDX-License-Identifier: MIT
// kiln.queries collider rays and cell coverage (33.x, api-geometry): the pure part, host-tested
// (tests/collider_ray_test.cpp via tests/collider_ray_test.sh). No game memory.
//  - coverage: which streaming cells a closed box touches, as one probe per terrain cell (128 m; every terrain cell
//    lies inside one 256 m scene cell, so the probe at its centre answers both grids: residency_core.h).
//  - rays: request validation (as ray_voxels: finite, longer than 0, at most KILN_QUERY_RAY_MAX_LENGTH, also as
//    floats), the segment's cell box, and the choice among a cast's contacts: the nearest; ties (within kTieMetres)
//    to static world geometry (no owner) first, then the lower entity id; a contact's normal must be finite and not
//    zero, is made unit length and faces the segment's start. A start inside a shape is a contact at distance 0 whose
//    normal faces back along the segment. A contact exactly at the end point counts (the segment is closed).
#pragma once
#include <cmath>
#include <cstdint>
#include <vector>

#include "residency_core.h"
#include "services/kiln_queries.h"

namespace kq::collider_ray {

inline constexpr double kTieMetres = 1e-6;

struct Probe {
    double x, z;
};

enum class Cells { Ok, OutOfGrid, TooLarge };

inline bool finite(const KilnVec3& v) { return std::isfinite(v.x) && std::isfinite(v.y) && std::isfinite(v.z); }

// The terrain cells [min, max] touches (x and z), one probe at each cell's centre, x fastest. y must lie in the grid.
inline Cells probes(const KilnVec3& min, const KilnVec3& max, uint32_t limit, std::vector<Probe>* out) {
    using namespace kq::residency;
    out->clear();
    if (min.x < 0 || min.z < 0 || max.x >= kWorldWidth || max.z >= kWorldWidth || min.y < 0 || max.y >= kWorldHeight)
        return Cells::OutOfGrid;
    const auto x0 = static_cast<uint32_t>(min.x / kTerrainMetres), x1 = static_cast<uint32_t>(max.x / kTerrainMetres);
    const auto z0 = static_cast<uint32_t>(min.z / kTerrainMetres), z1 = static_cast<uint32_t>(max.z / kTerrainMetres);
    const uint64_t n = uint64_t{x1 - x0 + 1} * uint64_t{z1 - z0 + 1};
    if (n > limit) return Cells::TooLarge;
    for (uint32_t z = z0; z <= z1; ++z)
        for (uint32_t x = x0; x <= x1; ++x) out->push_back({(x + 0.5) * kTerrainMetres, (z + 0.5) * kTerrainMetres});
    return Cells::Ok;
}

// The probe's box for check_collider_residency: a small cube at the cell's centre (it stays inside that cell of both
// grids) at height y, clamped into the grid's vertical range.
inline void probe_box(const Probe& p, double y, KilnVec3* center, KilnVec3* half) {
    using namespace kq::residency;
    const double h = 0.5;
    const double cy = std::fmin(std::fmax(y, h + 2 * kPositionMargin), kWorldHeight - h - 2 * kPositionMargin);
    *center = {p.x, cy, p.z};
    *half = {h, h, h};
}

// A ray request as ray_voxels admits it.
inline bool valid_ray(const KilnQueryRayRequest& r, double* length) {
    if (!finite(r.from) || !finite(r.to)) return false;
    const double dx = r.to.x - r.from.x, dy = r.to.y - r.from.y, dz = r.to.z - r.from.z;
    const double len = std::sqrt(dx * dx + dy * dy + dz * dz);
    if (!std::isfinite(len) || !(len > 0) || len > KILN_QUERY_RAY_MAX_LENGTH) return false;
    // as floats too: the engine's cast takes float positions
    const float fx = static_cast<float>(r.from.x), fy = static_cast<float>(r.from.y), fz = static_cast<float>(r.from.z);
    const float tx = static_cast<float>(r.to.x), ty = static_cast<float>(r.to.y), tz = static_cast<float>(r.to.z);
    if (fx == tx && fy == ty && fz == tz) return false;
    *length = len;
    return true;
}

// The segment's closed box.
inline void segment_box(const KilnQueryRayRequest& r, KilnVec3* min, KilnVec3* max) {
    *min = {std::fmin(r.from.x, r.to.x), std::fmin(r.from.y, r.to.y), std::fmin(r.from.z, r.to.z)};
    *max = {std::fmax(r.from.x, r.to.x), std::fmax(r.from.y, r.to.y), std::fmax(r.from.z, r.to.z)};
}

// One contact a cast reported: the fraction of the segment (0..1), the owning entity (0: static world geometry), the
// surface normal as the cast gave it, and whether the start lies inside the shape.
struct Contact {
    double fraction;
    uint32_t entity;
    float normal[3];
    bool start_inside;
};

enum class Pick { Hit, Clear, InvalidContact };

struct Chosen {
    Pick pick = Pick::Clear;
    uint32_t entity = 0;
    KilnVec3 position{};
    float normal[3]{};
    double distance = 0;
};

// The nearest valid contact of a closed segment. A contact outside [0, 1] or with a non-finite fraction is invalid (the
// whole answer is then refused: a cast that reports garbage proves nothing); a normal that is zero or not finite too.
inline Chosen choose(const KilnQueryRayRequest& r, double length, const std::vector<Contact>& contacts) {
    Chosen best{};
    const double d[3] = {(r.to.x - r.from.x) / length, (r.to.y - r.from.y) / length, (r.to.z - r.from.z) / length};
    bool have = false;
    for (const Contact& c : contacts) {
        if (!std::isfinite(c.fraction) || c.fraction < 0 || c.fraction > 1) return {Pick::InvalidContact};
        double n[3];
        if (c.start_inside) {
            n[0] = -d[0], n[1] = -d[1], n[2] = -d[2];
        } else {
            n[0] = c.normal[0], n[1] = c.normal[1], n[2] = c.normal[2];
            const double nl = std::sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
            if (!std::isfinite(nl) || !(nl > 1e-9)) return {Pick::InvalidContact};
            for (double& v : n) v /= nl;
            if (n[0] * d[0] + n[1] * d[1] + n[2] * d[2] > 0) n[0] = -n[0], n[1] = -n[1], n[2] = -n[2];
        }
        const double dist = c.start_inside ? 0.0 : c.fraction * length;
        const bool nearer = !have || dist < best.distance - kTieMetres ||
                            (std::fabs(dist - best.distance) <= kTieMetres && c.entity < best.entity);
        if (!nearer) continue;
        have = true;
        best.pick = Pick::Hit;
        best.entity = c.entity;
        best.distance = dist;
        best.position = {r.from.x + d[0] * dist, r.from.y + d[1] * dist, r.from.z + d[2] * dist};
        for (int i = 0; i < 3; ++i) best.normal[i] = static_cast<float>(n[i]);
    }
    return best;
}

}  // namespace kq::collider_ray
