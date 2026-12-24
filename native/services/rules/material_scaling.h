// SPDX-License-Identifier: MIT
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <limits>

namespace kiln::rules {
// Tool history already owns the exact charged/yielded list. Applying a player's building multipliers a second time
// on undo would duplicate refunds or waive yield takeback. Vanilla history keeps the existing multiplier policy.
inline bool scale_materials(float multiplier, bool building, bool exact_history) {
    return multiplier != 1.0f && building && !exact_history;
}

// Cap scaled material counts below INT32_MAX / 2 so no game path reading or summing Entry::count as signed int32_t can
// wrap negative (turning an extreme buildCost into a free/negative charge or corrupting stack counts).
inline constexpr uint32_t kMaxMaterialCount = 1000000000u;

inline uint32_t scale_material_count(uint32_t count, float multiplier, bool* clamped = nullptr) {
    if (clamped) *clamped = false;
    if (count == 0 || !std::isfinite(multiplier) || multiplier <= 0.0f) return 0u;
    const double v = std::floor(static_cast<double>(count) * static_cast<double>(multiplier) + 0.5);
    if (std::isnan(v) || v < 1.0) return 0u;
    if (!std::isfinite(v) || v > static_cast<double>(kMaxMaterialCount)) {
        if (clamped) *clamped = true;
        return kMaxMaterialCount;
    }
    return static_cast<uint32_t>(v);
}

// Cap scaled terrain damage well below float32 max so `d * m` never overflows to +Inf and downstream voxel kernel math
// (healthPoints / damage, falloff multiplications) stays strictly finite and non-subnormal.
inline constexpr float kMaxTerrainDamage = 1.0e18f;

inline float scale_terrain_damage(float damage, float multiplier, bool* clamped = nullptr) {
    if (clamped) *clamped = false;
    if (!std::isfinite(damage) || damage <= 0.0f || !std::isfinite(multiplier) || multiplier < 0.0f) return damage;
    const double cap = std::max(static_cast<double>(damage), static_cast<double>(kMaxTerrainDamage));
    const double prod = static_cast<double>(damage) * static_cast<double>(multiplier);
    if (!std::isfinite(prod) || prod > cap) {
        if (clamped) *clamped = true;
        return static_cast<float>(std::min(cap, static_cast<double>(std::numeric_limits<float>::max())));
    }
    return static_cast<float>(prod);
}
}
