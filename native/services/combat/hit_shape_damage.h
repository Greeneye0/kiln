// SPDX-License-Identifier: MIT
// Pure host-testable damage-factor scaling and hit-shape metadata helpers for kiln.combat.
#pragma once
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <unordered_map>

#include "services/kiln_combat.h"
#include "services/kiln_hit_shapes_internal.h"

namespace kc::hitshape {

// Minimum valid KilnCombatEvent prefix size (original v1 struct before `direction`).
inline constexpr uint32_t kMinCombatEventSize = static_cast<uint32_t>(offsetof(KilnCombatEvent, direction));
// Maximum plausible KilnCombatEvent size (matches managed Kiln.Combat upper bound; rejects uninitialized stack fills).
inline constexpr uint32_t kMaxCombatEventSize = 65536u;
// Legacy 0.2.0-dev.32.37..33.27 KilnCombatEvent size (used when a drop_claim caller before mod API 0.2.80 passes size == 0).
inline constexpr uint32_t kLegacyDropClaimEventSize = static_cast<uint32_t>(offsetof(KilnCombatEvent, material_a));

// Validates a caller-supplied KilnCombatEvent output buffer size (0 = legacy 32.37 drop_claim caller).
inline bool valid_event_out_size(uint32_t caller_size) {
    return caller_size == 0 || (caller_size >= kMinCombatEventSize && caller_size <= kMaxCombatEventSize);
}

// Copies `src` into a caller-supplied buffer of size `caller_size` without overflowing the smaller structs of earlier releases.
// Writes the actual copied byte count to `dst->size`. Returns false if `dst` is null or `caller_size` is invalid.
inline bool copy_event_out(KilnCombatEvent* dst, uint32_t caller_size, const KilnCombatEvent& src) {
    if (!dst || !valid_event_out_size(caller_size)) return false;
    const uint32_t cap = caller_size == 0 ? kLegacyDropClaimEventSize : caller_size;
    const uint32_t n = cap < sizeof(KilnCombatEvent) ? cap : static_cast<uint32_t>(sizeof(KilnCombatEvent));
    std::memcpy(dst, &src, n);
    dst->size = n;
    return true;
}

// Decides whether candidate `cand_hc`/`cand_was_hurt` replaces current group leader `cur_hc`/`cur_was_hurt`.
// Higher |health_change| always wins (strict > keeps the first record on ties, matching impact_hit_conclusion).
// When both are 0, a hit that originated from real damage scaled to 0 (`was_hurt`) beats a non-hurt 0 hit
// (e.g. blocked or zero-damage collider hit) so EntityHurtEvent reports the zeroed hit shape's metadata.
inline bool beats_group_leader(int32_t cur_hc, bool cur_was_hurt, int32_t cand_hc, bool cand_was_hurt) {
    const int64_t cur_mag = cur_hc < 0 ? -static_cast<int64_t>(cur_hc) : static_cast<int64_t>(cur_hc);
    const int64_t cand_mag = cand_hc < 0 ? -static_cast<int64_t>(cand_hc) : static_cast<int64_t>(cand_hc);
    if (cand_mag != cur_mag) return cand_mag > cur_mag;
    return cand_mag == 0 && cand_was_hurt && !cur_was_hurt;
}

struct ActiveShape {
    int64_t abs_hc = -1;
    KilnHitShapeHitInfo info{};
};

using ActiveShapes = std::unordered_map<uint64_t, ActiveShape>;

inline void stage_active(ActiveShapes& active, uint64_t group, int32_t health_change, const KilnHitShapeHitInfo& info) {
    const int64_t mag = health_change < 0 ? -static_cast<int64_t>(health_change) : static_cast<int64_t>(health_change);
    auto it = active.find(group);
    // Strict > keeps the FIRST record on equal-damage ties, matching impact_hit_conclusion (jge keep) and on_pre_impl.
    // Non-hit-shape hits (!info.found) also compete so a higher-damage parent hit clears any losing hit-shape entry.
    if (it == active.end() || mag > it->second.abs_hc) active[group] = ActiveShape{mag, info};
}

inline void attach_active(const ActiveShapes& active, uint64_t group, KilnCombatEvent& ev) {
    if (ev.hit_shape_present != 0) return;
    const auto it = active.find(group);
    if (it == active.end() || !it->second.info.found) return;
    ev.hit_shape_damage_factor = (std::isfinite(it->second.info.damage_factor) && it->second.info.damage_factor >= 0.0f)
                                     ? it->second.info.damage_factor
                                     : 1.0f;
    ev.hit_shape_present = 1;
    std::memcpy(ev.hit_shape_name, it->second.info.name, sizeof ev.hit_shape_name);
    ev.hit_shape_name[sizeof(ev.hit_shape_name) - 1] = '\0';
}

// Applies a custom hit-shape damage factor to a game HitCandidate's health_change.
// Only scales damage (orig_hc < 0); heals (orig_hc > 0) and zero pass through unchanged.
// Non-finite or negative factors are treated as no-op (1.0).
// Sets *out_zeroed_hurt = true when a real damage hit (orig_hc < 0) scales down to 0 so
// EntityHurtEvent still fires with Amount = 0 and a mod handler can override it.
inline int32_t apply_factor(int32_t orig_hc, float factor, bool* out_zeroed_hurt = nullptr) {
    if (out_zeroed_hurt) *out_zeroed_hurt = false;
    if (orig_hc >= 0) return orig_hc;
    if (!std::isfinite(factor) || factor < 0.0f) return orig_hc;
    if (factor == 1.0f) return orig_hc;
    if (factor == 0.0f) {
        if (out_zeroed_hurt) *out_zeroed_hurt = true;
        return 0;
    }
    const double scaled = static_cast<double>(orig_hc) * static_cast<double>(factor);
    if (!std::isfinite(scaled) || scaled <= static_cast<double>(std::numeric_limits<int32_t>::min() + 1)) {
        return std::numeric_limits<int32_t>::min() + 1;
    }
    if (scaled >= 0.0) {
        if (out_zeroed_hurt) *out_zeroed_hurt = true;
        return 0;
    }
    const int64_t rounded = std::llround(scaled);
    if (rounded >= 0) {
        if (out_zeroed_hurt) *out_zeroed_hurt = true;
        return 0;
    }
    if (rounded < static_cast<int64_t>(std::numeric_limits<int32_t>::min() + 1)) {
        return std::numeric_limits<int32_t>::min() + 1;
    }
    return static_cast<int32_t>(rounded);
}

inline void populate_event(KilnCombatEvent& ev, const KilnHitShapeHitInfo* info) {
    if (info && info->found) {
        ev.hit_shape_damage_factor = (std::isfinite(info->damage_factor) && info->damage_factor >= 0.0f)
                                         ? info->damage_factor
                                         : 1.0f;
        ev.hit_shape_present = 1;
        std::memcpy(ev.hit_shape_name, info->name, sizeof ev.hit_shape_name);
        ev.hit_shape_name[sizeof(ev.hit_shape_name) - 1] = '\0';
    } else {
        ev.hit_shape_damage_factor = 1.0f;
        ev.hit_shape_present = 0;
        ev.hit_shape_name[0] = '\0';
    }
}

}  // namespace kc::hitshape
