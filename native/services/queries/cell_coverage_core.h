// SPDX-License-Identifier: MIT
// kiln.queries streaming cell coverage (33.x, api-geometry): the pure part, host-tested
// (tests/cell_coverage_test.cpp via tests/cell_coverage_test.sh). No game memory.
//  - coverage: which streaming cells a closed box touches, as one probe per terrain cell (128 m; every terrain cell
//    lies inside one 256 m scene cell, so the probe at its centre answers both grids: residency_core.h).
#pragma once
#include <cmath>
#include <cstdint>
#include <vector>

#include "residency_core.h"
#include "services/kiln_queries.h"

namespace kq::cell_coverage {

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

}  // namespace kq::cell_coverage
