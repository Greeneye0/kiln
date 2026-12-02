// SPDX-License-Identifier: MIT
#pragma once

#include "kiln_api.h"

#include <cmath>

namespace kq {

struct Clock {
    uint32_t session = 0;
    uint64_t step = 0;
    bool world = false;
};

namespace residency {

inline constexpr uint32_t kSceneAxis = 40, kTerrainAxis = 80;
inline constexpr double kSceneMetres = 256, kTerrainMetres = 128;
inline constexpr double kWorldWidth = kSceneAxis * kSceneMetres;
inline constexpr double kWorldHeight = 2560;
// Enclose the float coordinates the engine passes to the streaming grid and the shape query.
inline constexpr double kPositionMargin = 0.01;
inline constexpr double kMaxHalfExtent = 8.0;

struct Cells {
    uint32_t x0, x1, z0, z1;
    uint32_t stride;
};

struct Coverage {
    Cells scene;
    Cells terrain;
};

inline bool matches(const Clock& expected, const Clock& current) {
    return expected.world && current.world && expected.session && expected.step &&
           expected.session == current.session && expected.step == current.step;
}

inline bool interval(double center, double half, double limit, double* min, double* max) {
    if (!std::isfinite(center) || !std::isfinite(half) || half <= 0 || half > kMaxHalfExtent) return false;
    *min = center - half - kPositionMargin;
    *max = center + half + kPositionMargin;
    return *min >= 0 && *max < limit;
}

inline Cells indices(double min_x, double max_x, double min_z, double max_z, double tile, uint32_t stride) {
    return {static_cast<uint32_t>(min_x / tile), static_cast<uint32_t>(max_x / tile),
            static_cast<uint32_t>(min_z / tile), static_cast<uint32_t>(max_z / tile), stride};
}

inline bool coverage(const KilnVec3& center, const KilnVec3& half, Coverage* out) {
    double min_x, max_x, min_y, max_y, min_z, max_z;
    if (!interval(center.x, half.x, kWorldWidth, &min_x, &max_x) ||
        !interval(center.y, half.y, kWorldHeight, &min_y, &max_y) ||
        !interval(center.z, half.z, kWorldWidth, &min_z, &max_z)) return false;
    out->scene = indices(min_x, max_x, min_z, max_z, kSceneMetres, kSceneAxis);
    out->terrain = indices(min_x, max_x, min_z, max_z, kTerrainMetres, kTerrainAxis);
    return true;
}

template<class Read>
bool every(const Cells& cells, Read&& loaded) {
    // The admitted envelope is smaller than a tile in both horizontal axes. At most four cells per grid.
    for (uint32_t z = cells.z0; z <= cells.z1; ++z)
        for (uint32_t x = cells.x0; x <= cells.x1; ++x)
            if (!loaded(z * cells.stride + x)) return false;
    return true;
}

}  // namespace residency
}  // namespace kq
