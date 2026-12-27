// SPDX-License-Identifier: MIT
// Portable layered rules store for kiln.rules (kiln_rules_internal.h): one authoritative store per server entity
// combining Managed Kiln.Rules, Native per-owner layers (set / set_by), and Gate per-field layers (playerState.rules.*),
// filtered through server policy (rules.json) and installed native hooks.
#pragma once
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <unordered_map>
#include <vector>

#include "fall_math.h"
#include "flight_math.h"
#include "glide_steer_math.h"
#include "kiln_rules_internal.h"
#include "tool_tuning.h"

namespace kiln_rules_store {

inline constexpr KilnRulesPlayer kDefault{
    sizeof(KilnRulesPlayer), 0, 1.0f, 1.0f, 1.0f, 0, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f,
    0.0f, 0.0f, 0.0f, 1.0f, 0, 1.0f, 1.0f, 1.0f, 1.0f, flight_math::kClimb, flight_math::kFast, 0, 0.0f, 0, 0.0f, 0.0f, 0.0f, 0.0f,
    0.0f, 0, 0.0f};

inline constexpr uint32_t kGateFlagBit[KILN_RULES_FIELD_BOOL_COUNT] = {
    KILN_RULES_FLY_ANYWHERE,            // 0
    KILN_RULES_BUILD_OUTSIDE_BASES,     // 1
    KILN_RULES_IGNORE_NO_BUILD_ZONES,   // 2
    KILN_RULES_IGNORE_ENEMIES,          // 3
    KILN_RULES_IGNORE_SHROUD,           // 4
    KILN_RULES_IGNORE_BASE_PERMISSIONS, // 5
    KILN_RULES_IGNORE_TOO_FAR,          // 6
    KILN_RULES_IGNORE_OCCUPIED,         // 7
    KILN_RULES_IGNORE_SURFACE_ANGLE,    // 8
    KILN_RULES_IGNORE_TERRAIN_MATERIAL, // 9
    KILN_RULES_IGNORE_WATER,            // 10
    KILN_RULES_SHROUD_FREEZE,           // 11
    KILN_RULES_GLIDE_UNLIMITED,         // 12
    KILN_RULES_GLIDE_BOOST,             // 13
    KILN_RULES_GLIDE_STEER,             // 14
    KILN_RULES_NO_GLIDER,               // 15
    KILN_RULES_FREE_CRAFTING,           // 16
    KILN_RULES_KEEP_CONSUMABLES,        // 17
    KILN_RULES_CHARACTER_FLIGHT,        // 18
    KILN_RULES_NOCLIP,                  // 19
};

inline constexpr uint32_t kAllGateBoolFlags =
    KILN_RULES_FLY_ANYWHERE | KILN_RULES_BUILD_OUTSIDE_BASES | KILN_RULES_IGNORE_NO_BUILD_ZONES |
    KILN_RULES_IGNORE_ENEMIES | KILN_RULES_IGNORE_SHROUD | KILN_RULES_IGNORE_BASE_PERMISSIONS |
    KILN_RULES_IGNORE_TOO_FAR | KILN_RULES_IGNORE_OCCUPIED | KILN_RULES_IGNORE_SURFACE_ANGLE |
    KILN_RULES_IGNORE_TERRAIN_MATERIAL | KILN_RULES_IGNORE_WATER | KILN_RULES_SHROUD_FREEZE |
    KILN_RULES_GLIDE_UNLIMITED | KILN_RULES_GLIDE_BOOST | KILN_RULES_GLIDE_STEER | KILN_RULES_NO_GLIDER |
    KILN_RULES_FREE_CRAFTING | KILN_RULES_KEEP_CONSUMABLES | KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_NOCLIP;

// GlideBoostRule.Default (PlayerRules.cs) and GlideSteerRule.Default (PlayerRules.cs)
inline constexpr float kDefaultGlideThrust = 15.0f;
inline constexpr float kDefaultGlideMaxSpeed = 35.0f;
inline constexpr float kDefaultGlideLift = 0.0f;
inline constexpr float kDefaultGlideCoast = 8.0f;
inline constexpr float kDefaultGlideClimb = 15.0f;
inline constexpr float kDefaultGlideSteerLimit = 85.0f;

inline constexpr float kMaxGlideSink = 10.0f;
inline constexpr float kMaxGlideAccel = 100.0f;
inline constexpr float kMaxGlideSpeed = 120.0f;
inline constexpr float kMaxBoostAccel = 50.0f * kMaxGlideAccel;
inline constexpr float kMaxBoostSpeed = kiln_glide::kBoostSpeedLimit;

inline KilnRulesPolicyNative default_policy() {
    KilnRulesPolicyNative p{};
    p.size = sizeof p;
    p.allow_flags = kAllGateBoolFlags & ~(KILN_RULES_IGNORE_BASE_PERMISSIONS | KILN_RULES_NOCLIP);
    p.min_build_cost = 0.0f;
    p.max_dig_damage = 1000.0f;
    p.max_glide_speed = 60.0f;
    p.max_glide_steer = kDefaultGlideSteerLimit;
    p.max_tool_radius = 4.0f;
    p.max_shroud_floor = 1.0f;
    p.allow_extra = KILN_RULES_POLICY_ALTAR_PLACEMENT | KILN_RULES_POLICY_ALTAR_REMOVAL | KILN_RULES_POLICY_MINE_ANY;
    return p;
}

inline KilnRulesPolicyNative clean_policy(const KilnRulesPolicyNative* in) {
    KilnRulesPolicyNative p = default_policy();
    if (!in || in->size < sizeof(KilnRulesPolicyNative)) return p;
    p = *in;
    p.size = sizeof p;
    // NoGlider has no policy toggle in rules.json: always allowed.
    p.allow_flags = (p.allow_flags & kAllGateBoolFlags) | KILN_RULES_NO_GLIDER;
    auto clean_nonneg = [](float v, float def) { return std::isfinite(v) && v >= 0.0f ? v : def; };
    p.min_build_cost = clean_nonneg(p.min_build_cost, 0.0f);
    p.max_dig_damage = clean_nonneg(p.max_dig_damage, 1000.0f);
    p.max_glide_speed = std::isfinite(p.max_glide_speed) ? std::clamp(p.max_glide_speed, 0.0f, kMaxGlideSpeed) : 60.0f;
    p.max_glide_steer = std::isfinite(p.max_glide_steer) ? std::clamp(p.max_glide_steer, 0.0f, kiln_glide::kMaxSteerLimit) : 0.0f;
    p.max_tool_radius = std::isfinite(p.max_tool_radius) ? std::clamp(p.max_tool_radius, 1.0f, 4.0f) : 1.0f;
    p.max_shroud_floor = std::isfinite(p.max_shroud_floor) ? std::clamp(p.max_shroud_floor, 0.0f, 1.0f) : 1.0f;
    return p;
}

inline constexpr uint32_t kGlideTurnOptions =
    KILN_RULES_GLIDE_DIVE_ON_HELD | KILN_RULES_GLIDE_TURN_SET | KILN_RULES_GLIDE_TURN_BACK_SET;

// glide_pull_up, glide_turn and glide_turn_back, each with the bit that says it is set: any finite number but 0 is set
// by itself, 0 only with the bit
inline void no_glide_factor(KilnRulesPlayer& r, float KilnRulesPlayer::*factor, uint32_t set) {
    r.*factor = 0.0f;
    r.glide_options &= ~set;
}
inline void no_glide_pull_up(KilnRulesPlayer& r) { no_glide_factor(r, &KilnRulesPlayer::glide_pull_up, KILN_RULES_GLIDE_PULL_UP_SET); }
inline void no_glide_turn(KilnRulesPlayer& r) { no_glide_factor(r, &KilnRulesPlayer::glide_turn, KILN_RULES_GLIDE_TURN_SET); }
inline void no_glide_turn_back(KilnRulesPlayer& r) { no_glide_factor(r, &KilnRulesPlayer::glide_turn_back, KILN_RULES_GLIDE_TURN_BACK_SET); }
inline void clean_glide_options(KilnRulesPlayer& r) {
    r.glide_options &= kGlideTurnOptions | KILN_RULES_GLIDE_PULL_UP_SET;
    if (!std::isfinite(r.glide_pull_up)) no_glide_pull_up(r);
    if (!std::isfinite(r.glide_turn)) no_glide_turn(r);
    if (!std::isfinite(r.glide_turn_back)) no_glide_turn_back(r);
    if (r.glide_pull_up != 0.0f) r.glide_options |= KILN_RULES_GLIDE_PULL_UP_SET;
    if (r.glide_turn != 0.0f) r.glide_options |= KILN_RULES_GLIDE_TURN_SET;
    if (r.glide_turn_back != 0.0f) r.glide_options |= KILN_RULES_GLIDE_TURN_BACK_SET;
}
// Another layer's pull-up factor (GlideSteer) or glide-turn factors and dive option (GlideTurn, with or without GlideSteer):
// the largest factor that is set wins (a layer that sets none says nothing), an option any layer asks for is on
inline void join_glide_factor(KilnRulesPlayer& r, const KilnRulesPlayer& v, float KilnRulesPlayer::*factor, uint32_t set) {
    if (v.glide_options & set) {
        r.*factor = (r.glide_options & set) ? std::max(r.*factor, v.*factor) : v.*factor;
        r.glide_options |= set;
    }
}
inline void join_glide_pull_up(KilnRulesPlayer& r, const KilnRulesPlayer& v) {
    join_glide_factor(r, v, &KilnRulesPlayer::glide_pull_up, KILN_RULES_GLIDE_PULL_UP_SET);
}
inline void join_glide_turn(KilnRulesPlayer& r, const KilnRulesPlayer& v) {
    join_glide_factor(r, v, &KilnRulesPlayer::glide_turn, KILN_RULES_GLIDE_TURN_SET);
    join_glide_factor(r, v, &KilnRulesPlayer::glide_turn_back, KILN_RULES_GLIDE_TURN_BACK_SET);
    r.glide_options |= v.glide_options & KILN_RULES_GLIDE_DIVE_ON_HELD;
}

inline KilnRulesPlayer sanitize(const KilnRulesPlayer& in) {
    KilnRulesPlayer d = in;
    d.size = sizeof d;
    d.reserved = 0;
    auto clean = [](float v, float fallback) { return std::isfinite(v) && v >= 0.0f ? v : fallback; };
    d.build_cost = clean(d.build_cost, 1.0f);
    d.build_refund = clean(d.build_refund, 1.0f);
    d.dig_damage = clean(d.dig_damage, 1.0f);
    d.shroud_floor = std::min(clean(d.shroud_floor, 0.0f), 1.0f);
    const bool strong = (d.flags & KILN_RULES_GLIDE_STRENGTH) != 0;
    const float max_accel = strong ? kMaxBoostAccel : kMaxGlideAccel;
    const float max_speed = strong ? kMaxBoostSpeed : kMaxGlideSpeed;
    d.glide_sink = std::min(clean(d.glide_sink, 1.0f), kMaxGlideSink);
    d.glide_thrust = std::min(clean(d.glide_thrust, 0.0f), max_accel);
    d.glide_max_speed = std::min(clean(d.glide_max_speed, 0.0f), max_speed);
    d.glide_lift = std::min(clean(d.glide_lift, 0.0f), max_accel);
    d.glide_coast = std::min(clean(d.glide_coast, 0.0f), max_accel);
    d.glide_climb = std::min(clean(d.glide_climb, 0.0f), max_speed);
    d.glide_min_speed = std::min(clean(d.glide_min_speed, 0.0f), max_speed);
    d.glide_dive_thrust = std::min(clean(d.glide_dive_thrust, 0.0f), max_accel);
    d.glide_dive_max = std::min(clean(d.glide_dive_max, 0.0f), max_speed);
    clean_glide_options(d);
    d.glide_steer_limit = std::min(clean(d.glide_steer_limit, 0.0f), kiln_glide::kMaxSteerLimit);
    d.player_compass_distance = clean(d.player_compass_distance, 0.0f);
    d.player_nameplate_distance = clean(d.player_nameplate_distance, 0.0f);
    d.player_near_distance = clean(d.player_near_distance, 0.0f);
    d.fall_speed = kiln_fall::clean(d.fall_speed);
    d.active_altar_placement &= KILN_RULES_ALTAR_PLACEMENT_MASK;
    d.dig_radius = kiln_tool_tuning::clean(d.dig_radius);
    d.rake_radius = kiln_tool_tuning::clean(d.rake_radius);
    d.overgrowth_radius = kiln_tool_tuning::clean(d.overgrowth_radius);
    d.decay_radius = kiln_tool_tuning::clean(d.decay_radius);
    d.flight_vertical_speed = flight_math::vertical(d.flight_vertical_speed, flight_math::kClimb);
    d.flight_vertical_sprint = flight_math::vertical(d.flight_vertical_sprint, flight_math::kFast);
    if (!(d.flags & KILN_RULES_AIR_JUMPS)) d.air_jumps = 0;
    if (!(d.flags & KILN_RULES_UPDRAFTS)) d.updrafts = 0;
    d.air_jump_speed = std::isfinite(d.air_jump_speed) && d.air_jump_speed > 0.0f ? d.air_jump_speed : 0.0f;
    return d;
}

inline bool is_default(const KilnRulesPlayer& r) {
    return r.flags == 0 && r.build_cost == 1.0f && r.build_refund == 1.0f && r.dig_damage == 1.0f && r.shroud_floor == 0.0f &&
           r.glide_sink == 1.0f && (r.player_compass_distance == 0.0f || r.player_compass_distance == 200.0f) &&
           (r.player_nameplate_distance == 0.0f || r.player_nameplate_distance == 70.0f) &&
           (r.player_near_distance == 0.0f || r.player_near_distance == 50.0f) && r.fall_speed == 1.0f &&
           r.active_altar_placement == 0 && !kiln_tool_tuning::any_radius(r) && r.flight_vertical_speed == flight_math::kClimb &&
           r.flight_vertical_sprint == flight_math::kFast && r.air_jump_speed == 0.0f &&
           (r.glide_options & kGlideTurnOptions) == 0 && r.glide_turn == 0.0f && r.glide_turn_back == 0.0f;
}

inline bool hook_supports_field(uint32_t field, uint32_t hooks, bool enforce_hooks) {
    if (!enforce_hooks) return true;
    switch (field) {
        case KILN_RULES_FIELD_FREE_CRAFTING: return (hooks & KILN_RULES_HOOK_CRAFT) != 0;
        case KILN_RULES_FIELD_KEEP_CONSUMABLES: return (hooks & (KILN_RULES_HOOK_CONSUME | KILN_RULES_HOOK_CONSUME_BUFF)) != 0;
        case KILN_RULES_FIELD_FLIGHT: return (hooks & KILN_RULES_HOOK_FLIGHT) != 0;
        case KILN_RULES_FIELD_GLIDE_STEER: return (hooks & KILN_RULES_HOOK_GLIDE_STEER) != 0;
        case KILN_RULES_FIELD_NOCLIP: return (hooks & KILN_RULES_HOOK_NOCLIP) != 0;
        case KILN_RULES_FIELD_NO_GLIDER: return (hooks & KILN_RULES_HOOK_NO_GLIDER) != 0;
        default: return true;
    }
}

inline double field_value_of(const KilnRulesPlayer& r, uint32_t field) {
    if (field < KILN_RULES_FIELD_BOOL_COUNT) return (r.flags & kGateFlagBit[field]) ? 1.0 : 0.0;
    if (field == KILN_RULES_FIELD_BUILD_COST) return static_cast<double>(r.build_cost);
    if (field == KILN_RULES_FIELD_BUILD_REFUND) return static_cast<double>(r.build_refund);
    if (field == KILN_RULES_FIELD_DIG_DAMAGE) return static_cast<double>(r.dig_damage);
    return 0.0;
}

inline bool same_field_value(uint32_t field, double a, double b) {
    if (field < KILN_RULES_FIELD_BOOL_COUNT) return (a != 0.0) == (b != 0.0);
    return static_cast<float>(a) == static_cast<float>(b);
}

// A boost or a steering that a native mod or a Gate write turned on without saying its values gets GlideBoostRule's and
// GlideSteerRule's defaults. `managed_flags` are the managed layer's: a rule set names every value, so its zeros are
// meant (no thrust but a lowest speed; level at most), and its player's game flies them as they are.
inline void fill_glide_defaults(KilnRulesPlayer& r, uint32_t managed_flags) {
    if (r.flags & KILN_RULES_GLIDE_BOOST) {
        if (!(managed_flags & KILN_RULES_GLIDE_BOOST) && r.glide_thrust == 0.0f && r.glide_max_speed == 0.0f &&
            r.glide_lift == 0.0f && r.glide_coast == 0.0f && r.glide_climb == 0.0f) {
            r.glide_thrust = kDefaultGlideThrust;
            r.glide_max_speed = kDefaultGlideMaxSpeed;
            r.glide_lift = kDefaultGlideLift;
            r.glide_coast = kDefaultGlideCoast;
            r.glide_climb = kDefaultGlideClimb;
        }
    } else {
        r.flags &= ~KILN_RULES_GLIDE_STRENGTH;
        r.glide_thrust = r.glide_max_speed = r.glide_lift = r.glide_coast = r.glide_climb = 0.0f;
        r.glide_min_speed = r.glide_dive_thrust = r.glide_dive_max = 0.0f;
    }
    if (r.flags & KILN_RULES_GLIDE_STEER) {
        if (!(managed_flags & KILN_RULES_GLIDE_STEER) && r.glide_steer_limit == 0.0f) r.glide_steer_limit = kDefaultGlideSteerLimit;
    } else {
        r.glide_steer_limit = 0.0f;
        no_glide_pull_up(r);
    }
}

inline void apply_policy_and_hooks(KilnRulesPlayer& r, const KilnRulesPolicyNative& policy, uint32_t hooks, bool enforce_hooks,
                                   uint32_t managed_flags = 0) {
    fill_glide_defaults(r, managed_flags);
    // Allowed bools from policy (only the 20 Gate-controlled bits are gated by policy.allow_flags).
    const uint32_t denied_flags = kAllGateBoolFlags & ~policy.allow_flags;
    r.flags &= ~denied_flags;
    if (enforce_hooks) {
        for (uint32_t i = 0; i < KILN_RULES_FIELD_BOOL_COUNT; ++i)
            if (!hook_supports_field(i, hooks, true)) r.flags &= ~kGateFlagBit[i];
        if (!(hooks & KILN_RULES_HOOK_MINE_ANY)) r.flags &= ~KILN_RULES_MINE_ANY;
        if (!(hooks & KILN_RULES_HOOK_ACTIVE_ALTAR_REMOVAL)) r.flags &= ~KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL;
        if (!(hooks & KILN_RULES_HOOK_ACTIVE_ALTAR_PLACEMENT)) r.active_altar_placement = 0;
        if (!(hooks & KILN_RULES_HOOK_FALL_SPEED)) r.fall_speed = 1.0f;
        if (!(hooks & KILN_RULES_HOOK_TOOL_RADIUS))
            r.dig_radius = r.rake_radius = r.overgrowth_radius = r.decay_radius = 1.0f;
    }
    if (!(policy.allow_extra & KILN_RULES_POLICY_ALTAR_PLACEMENT)) {
        r.active_altar_placement = 0;
    } else if (r.active_altar_placement != 0) {
        if (!(policy.allow_flags & KILN_RULES_IGNORE_NO_BUILD_ZONES))
            r.active_altar_placement &= ~KILN_RULES_ALTAR_IGNORE_NO_BUILD_ZONES;
        if (!(policy.allow_flags & KILN_RULES_IGNORE_SHROUD))
            r.active_altar_placement &= ~KILN_RULES_ALTAR_BUILD_IN_SHROUD;
        if (!(policy.allow_flags & KILN_RULES_IGNORE_ENEMIES))
            r.active_altar_placement &= ~KILN_RULES_ALTAR_IGNORE_ENEMIES;
        if (!(policy.allow_flags & KILN_RULES_IGNORE_TOO_FAR))
            r.active_altar_placement &= ~KILN_RULES_ALTAR_IGNORE_TOO_FAR;
        if (!(policy.allow_flags & KILN_RULES_IGNORE_OCCUPIED))
            r.active_altar_placement &= ~KILN_RULES_ALTAR_IGNORE_OCCUPIED;
        if (!(policy.allow_flags & KILN_RULES_IGNORE_SURFACE_ANGLE))
            r.active_altar_placement &= ~KILN_RULES_ALTAR_IGNORE_SURFACE_ANGLE;
        if (!(policy.allow_flags & KILN_RULES_IGNORE_TERRAIN_MATERIAL))
            r.active_altar_placement &= ~KILN_RULES_ALTAR_IGNORE_TERRAIN_MATERIAL;
        if (!(policy.allow_flags & KILN_RULES_IGNORE_WATER))
            r.active_altar_placement &= ~KILN_RULES_ALTAR_BUILD_IN_WATER;
    }
    if (!(policy.allow_extra & KILN_RULES_POLICY_ALTAR_REMOVAL)) r.flags &= ~KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL;
    if (!(policy.allow_extra & KILN_RULES_POLICY_MINE_ANY)) r.flags &= ~KILN_RULES_MINE_ANY;

    // Clean dependent fields after flag filtering.
    if (!(r.flags & KILN_RULES_GLIDE_BOOST)) {
        r.flags &= ~KILN_RULES_GLIDE_STRENGTH;
        r.glide_thrust = r.glide_max_speed = r.glide_lift = r.glide_coast = r.glide_climb = 0.0f;
        r.glide_min_speed = r.glide_dive_thrust = r.glide_dive_max = 0.0f;
    } else if (!(r.flags & KILN_RULES_GLIDE_STRENGTH) || (policy.allow_extra & KILN_RULES_POLICY_GLIDE_SPEED_EXPLICIT)) {
        r.glide_max_speed = std::min(r.glide_max_speed, policy.max_glide_speed);
        r.glide_climb = std::min(r.glide_climb, policy.max_glide_speed);
        r.glide_min_speed = std::min(r.glide_min_speed, policy.max_glide_speed);
        r.glide_dive_max = std::min(r.glide_dive_max, policy.max_glide_speed);
    }
    if (!(r.flags & KILN_RULES_GLIDE_STEER)) {
        r.glide_steer_limit = 0.0f;
        no_glide_pull_up(r);
    } else {
        r.glide_steer_limit = std::min(r.glide_steer_limit, policy.max_glide_steer);
    }
    if (!(r.flags & KILN_RULES_CHARACTER_FLIGHT)) {
        r.flags &= ~(KILN_RULES_FLIGHT_BASE_ONLY | KILN_RULES_FLIGHT_KEY | KILN_RULES_FLIGHT_ON);
    }
    if (!(r.flags & (KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_NOCLIP))) {
        r.flags &= ~KILN_RULES_FLIGHT_POSE_MASK;
        r.flight_vertical_speed = flight_math::kClimb;
        r.flight_vertical_sprint = flight_math::kFast;
    }

    r.build_cost = std::max(r.build_cost, policy.min_build_cost);
    r.dig_damage = std::min(r.dig_damage, policy.max_dig_damage);
    r.shroud_floor = std::min(r.shroud_floor, policy.max_shroud_floor);
    r.dig_radius = std::min(r.dig_radius, policy.max_tool_radius);
    r.rake_radius = std::min(r.rake_radius, policy.max_tool_radius);
    r.overgrowth_radius = std::min(r.overgrowth_radius, policy.max_tool_radius);
    r.decay_radius = std::min(r.decay_radius, policy.max_tool_radius);
    r = sanitize(r);
}

inline KilnRulesPlayer apply_client_mask(const KilnRulesPlayer& effective, uint32_t client_mask, bool managed_connected) {
    KilnRulesPlayer h = effective;
    if (client_mask & KILN_RULES_CLIENT_NOCLIP_HOLD) h.flags |= KILN_RULES_NOCLIP;
    if (!managed_connected) return h;

    constexpr uint32_t kGlideFlags =
        KILN_RULES_GLIDE_UNLIMITED | KILN_RULES_GLIDE_BOOST | KILN_RULES_GLIDE_STEER | KILN_RULES_GLIDE_STRENGTH;
    constexpr uint32_t kFlightFlags =
        KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_BASE_ONLY | KILN_RULES_FLIGHT_KEY | KILN_RULES_FLIGHT_ON |
        KILN_RULES_FLIGHT_POSE_MASK;
    const auto no_air_jumps = [&h] {
        h.flags &= ~KILN_RULES_AIR_JUMPS;
        h.air_jumps = 0;
        h.air_jump_speed = 0.0f;
    };
    const auto no_updrafts = [&h] {
        h.flags &= ~KILN_RULES_UPDRAFTS;
        h.updrafts = 0;
    };

    if (!(client_mask & KILN_RULES_CLIENT_PREDICT)) {
        h.flags &= ~(kGlideFlags | kFlightFlags | KILN_RULES_NOCLIP);
        h.glide_sink = 1.0f;
        h.glide_thrust = h.glide_max_speed = h.glide_lift = h.glide_coast = h.glide_climb = h.glide_steer_limit = 0.0f;
        h.glide_turn = h.glide_turn_back = 0.0f;
        h.glide_options = 0;
        h.glide_min_speed = h.glide_dive_thrust = h.glide_dive_max = h.glide_pull_up = 0.0f;
        h.fall_speed = 1.0f;
        h.flight_vertical_speed = flight_math::kClimb;
        h.flight_vertical_sprint = flight_math::kFast;
        no_air_jumps();
        no_updrafts();
        h.flags &= ~KILN_RULES_NO_LANDING_ROLL;
    }
    if (!(client_mask & KILN_RULES_CLIENT_AIR_JUMPS)) no_air_jumps();
    if (!(client_mask & KILN_RULES_CLIENT_UPDRAFTS)) no_updrafts();
    if (!(client_mask & KILN_RULES_CLIENT_GLIDE_SHAPE)) {
        h.glide_min_speed = h.glide_dive_thrust = h.glide_dive_max = 0.0f;
        no_glide_pull_up(h);
    }
    if (!(client_mask & KILN_RULES_CLIENT_LANDING_ROLL)) h.flags &= ~KILN_RULES_NO_LANDING_ROLL;
    if (!(client_mask & KILN_RULES_CLIENT_GLIDE_TURN)) {
        no_glide_turn(h);
        no_glide_turn_back(h);
    }
    if (!(client_mask & KILN_RULES_CLIENT_GLIDE_DIVE)) h.glide_options &= ~KILN_RULES_GLIDE_DIVE_ON_HELD;
    if (!(client_mask & KILN_RULES_CLIENT_FLIGHT)) {
        h.flags &= ~kFlightFlags;
        h.flight_vertical_speed = flight_math::kClimb;
        h.flight_vertical_sprint = flight_math::kFast;
    }
    if (!(client_mask & KILN_RULES_CLIENT_NOCLIP)) {
        h.flags &= ~KILN_RULES_NOCLIP;
        if (!(h.flags & KILN_RULES_CHARACTER_FLIGHT)) {
            h.flags &= ~KILN_RULES_FLIGHT_POSE_MASK;
            h.flight_vertical_speed = flight_math::kClimb;
            h.flight_vertical_sprint = flight_math::kFast;
        }
    }
    if (!(client_mask & KILN_RULES_CLIENT_STEER)) {
        h.flags &= ~KILN_RULES_GLIDE_STEER;
        h.glide_steer_limit = 0.0f;
        no_glide_pull_up(h);
    }
    if (!(client_mask & KILN_RULES_CLIENT_FALL)) {
        h.fall_speed = 1.0f;
    }
    if (!(client_mask & KILN_RULES_CLIENT_LEVITATE) &&
        (h.flags & KILN_RULES_FLIGHT_POSE_MASK) == KILN_RULES_FLIGHT_POSE_LEVITATE) {
        h.flags &= ~KILN_RULES_FLIGHT_POSE_MASK;
    }
    if (!(client_mask & KILN_RULES_CLIENT_FLIGHT_SPEEDS)) {
        h.flight_vertical_speed = flight_math::kClimb;
        h.flight_vertical_sprint = flight_math::kFast;
    }
    return h;
}

// Whether a hook that was there at the last look is gone now (one that failed when it was placed). Both status words;
// the first look only takes note, and a hook that is new is no reason to look again.
struct HookWatch {
    uint32_t hooks = 0, hooks2 = 0;
    bool lost(uint32_t now, uint32_t now2) {
        const bool gone = (hooks & ~now) != 0 || (hooks2 & ~now2) != 0;
        hooks = now, hooks2 = now2;
        return gone;
    }
};

class Store {
public:
    struct NativeLayer {
        KilnOwner owner = 0;  // 0 = legacy unowned set()
        uint64_t seq = 0;
        KilnRulesPlayer value = kDefault;
    };

    struct EntityEntry {
        bool has_managed = false;
        KilnRulesPlayer managed = kDefault;
        bool has_client_mask = false;
        uint32_t client_mask = 0;
        std::vector<NativeLayer> native;
        KilnRulesGateLayer gate{sizeof(KilnRulesGateLayer), 0, 0, 0, 0, {1.0f, 1.0f, 1.0f}, {1.0f, 1.0f, 1.0f}, 0};
        KilnRulesPlayer effective = kDefault;
        KilnRulesPlayer hook_snapshot = kDefault;

        bool empty() const {
            return !has_managed && native.empty() && gate.present_mask == 0 && !has_client_mask;
        }
        bool has_external() const { return !native.empty() || gate.present_mask != 0; }
    };

    Store() : policy_(default_policy()) {}

    uint64_t external_revision() const { return ext_rev_.load(std::memory_order_acquire); }

    void set_enforce_hooks(bool on) {
        std::lock_guard lk(mu_);
        enforce_hooks_ = on;
    }

    // Recomputes every live entity with the new policy and returns the list of (entity, hook_snapshot) to publish.
    std::vector<std::pair<KilnEntity, KilnRulesPlayer>> set_policy(const KilnRulesPolicyNative* in, uint32_t hooks) {
        std::lock_guard lk(mu_);
        policy_ = clean_policy(in);
        managed_connected_ = true;
        std::vector<std::pair<KilnEntity, KilnRulesPlayer>> updates;
        bool ext_changed = false;
        for (auto it = entries_.begin(); it != entries_.end();) {
            EntityEntry& ent = it->second;
            const KilnRulesPlayer prev_eff = ent.effective;
            const bool had_ext = ent.has_external();
            // Drop any Gate layer true-bool that policy now denies so an unloaded ONCE never resurrects if policy
            // later re-enables it (active Gate holds re-apply on their own once policy permits again).
            for (uint32_t i = 0; i < KILN_RULES_FIELD_BOOL_COUNT; ++i) {
                const uint32_t fbit = 1u << i;
                if ((ent.gate.present_mask & fbit) && (ent.gate.bool_values & fbit) &&
                    !(policy_.allow_flags & kGateFlagBit[i])) {
                    ent.gate.present_mask &= ~fbit;
                    ent.gate.hold_mask &= ~fbit;
                }
            }
            recompute(ent, hooks);
            if ((had_ext || ent.has_external()) && std::memcmp(&prev_eff, &ent.effective, sizeof prev_eff) != 0)
                ext_changed = true;
            updates.emplace_back(it->first, ent.hook_snapshot);
            if (ent.empty()) it = entries_.erase(it);
            else ++it;
        }
        sync_count_locked();
        if (ext_changed) ext_rev_.fetch_add(1, std::memory_order_release);
        return updates;
    }

    // Hooks that were there are gone (HookWatch): recomputes every live entity without them and returns the list to publish.
    // external_revision moves, so Kiln.Rules puts its players' rules together again at once and tells their games.
    std::vector<std::pair<KilnEntity, KilnRulesPlayer>> hooks_lost(uint32_t hooks) {
        std::lock_guard lk(mu_);
        std::vector<std::pair<KilnEntity, KilnRulesPlayer>> updates;
        for (auto& [entity, ent] : entries_) {
            recompute(ent, hooks);
            updates.emplace_back(entity, ent.hook_snapshot);
        }
        if (!updates.empty()) ext_rev_.fetch_add(1, std::memory_order_release);
        return updates;
    }

    // Managed Kiln.Rules layer update. Returns the updated hook_snapshot.
    KilnRulesPlayer set_managed(KilnEntity entity, const KilnRulesPlayer* managed, uint32_t client_mask, uint32_t hooks) {
        std::lock_guard lk(mu_);
        managed_connected_ = true;
        EntityEntry& ent = entries_[entity];
        if (managed) {
            const KilnRulesPlayer s = sanitize(*managed);
            ent.has_managed = !is_default(s);
            ent.managed = ent.has_managed ? s : kDefault;
        } else {
            ent.has_managed = false;
            ent.managed = kDefault;
        }
        ent.has_client_mask = true;
        ent.client_mask = client_mask;
        const bool invalidated = invalidate_stale_gate_holds(ent, hooks);
        recompute(ent, hooks);
        const KilnRulesPlayer snap = ent.hook_snapshot;
        if (invalidated) ext_rev_.fetch_add(1, std::memory_order_release);
        if (ent.empty()) entries_.erase(entity);
        sync_count_locked();
        return snap;
    }

    // Called by Kiln.Rules Leave(s): clears entity-scoped session state so the next player on this id starts clean.
    // KILN_RULES_CLEAR_KEEP_GATE preserves an incoming character's Gate layer ONLY when incoming_handle != 0 matches
    // ent.gate.owner_handle; a departing player's stale or untagged Gate layer is always wiped.
    KilnRulesPlayer clear_entity_session(KilnEntity entity, uint32_t flags = KILN_RULES_CLEAR_ALL, uint32_t hooks = 0,
                                         uint32_t incoming_handle = 0) {
        std::lock_guard lk(mu_);
        auto it = entries_.find(entity);
        if (it == entries_.end()) return kDefault;
        if (flags & KILN_RULES_CLEAR_KEEP_GATE) {
            EntityEntry& ent = it->second;
            const bool keep_gate = incoming_handle != 0 && ent.gate.present_mask != 0 &&
                                   ent.gate.owner_handle == incoming_handle;
            const bool ext_dropped = !ent.native.empty() || (!keep_gate && ent.gate.present_mask != 0);
            ent.has_managed = false;
            ent.managed = kDefault;
            ent.has_client_mask = false;
            ent.client_mask = 0;
            ent.native.clear();
            if (!keep_gate)
                ent.gate = KilnRulesGateLayer{sizeof(KilnRulesGateLayer), 0, 0, 0, 0, {1.0f, 1.0f, 1.0f}, {1.0f, 1.0f, 1.0f}, 0};
            invalidate_stale_gate_holds(ent, hooks);
            recompute(ent, hooks);
            const KilnRulesPlayer snap = ent.hook_snapshot;
            if (ent.empty()) entries_.erase(it);
            sync_count_locked();
            if (ext_dropped) ext_rev_.fetch_add(1, std::memory_order_release);
            return snap;
        }
        const bool had_ext = it->second.has_external();
        entries_.erase(it);
        sync_count_locked();
        if (had_ext) ext_rev_.fetch_add(1, std::memory_order_release);
        return kDefault;
    }

    // Native public set / set_by for one owner. Returns updated hook_snapshot and before/after effective snapshots.
    KilnRulesPlayer set_native(KilnOwner owner, KilnEntity entity, const KilnRulesPlayer* in, uint32_t hooks,
                               KilnRulesPlayer* out_before, KilnRulesPlayer* out_after) {
        std::lock_guard lk(mu_);
        EntityEntry& ent = entries_[entity];
        if (out_before) *out_before = ent.effective;
        const bool clearing = !in || is_default(sanitize(*in));
        auto it = std::find_if(ent.native.begin(), ent.native.end(), [&](const NativeLayer& l) { return l.owner == owner; });
        if (clearing) {
            if (it != ent.native.end()) ent.native.erase(it);
        } else {
            const KilnRulesPlayer s = sanitize(*in);
            const uint64_t seq = ++seq_;
            if (it != ent.native.end()) {
                it->value = s;
                it->seq = seq;
            } else {
                ent.native.push_back(NativeLayer{owner, seq, s});
            }
            std::stable_sort(ent.native.begin(), ent.native.end(),
                             [](const NativeLayer& a, const NativeLayer& b) { return a.seq < b.seq; });
        }
        invalidate_stale_gate_holds(ent, hooks);
        recompute(ent, hooks);
        if (out_after) *out_after = ent.effective;
        const KilnRulesPlayer snap = ent.hook_snapshot;
        ext_rev_.fetch_add(1, std::memory_order_release);
        if (ent.empty()) entries_.erase(entity);
        sync_count_locked();
        return snap;
    }

    // Removes every native layer of a revoked owner across all entities.
    std::vector<std::pair<KilnEntity, KilnRulesPlayer>> revoke_owner(KilnOwner owner, uint32_t hooks) {
        std::lock_guard lk(mu_);
        std::vector<std::pair<KilnEntity, KilnRulesPlayer>> updates;
        bool any = false;
        for (auto it = entries_.begin(); it != entries_.end();) {
            auto& vec = it->second.native;
            const size_t before = vec.size();
            vec.erase(std::remove_if(vec.begin(), vec.end(), [&](const NativeLayer& l) { return l.owner == owner; }), vec.end());
            if (vec.size() != before) {
                any = true;
                invalidate_stale_gate_holds(it->second, hooks);
                recompute(it->second, hooks);
                updates.emplace_back(it->first, it->second.hook_snapshot);
                if (it->second.empty()) {
                    it = entries_.erase(it);
                    continue;
                }
            }
            ++it;
        }
        sync_count_locked();
        if (any) ext_rev_.fetch_add(1, std::memory_order_release);
        return updates;
    }

    // Clears all native layers (or all entries on world stop).
    std::vector<std::pair<KilnEntity, KilnRulesPlayer>> clear_all(bool world_stop, uint32_t hooks) {
        std::lock_guard lk(mu_);
        std::vector<std::pair<KilnEntity, KilnRulesPlayer>> updates;
        if (world_stop) {
            for (const auto& [e, _] : entries_) updates.emplace_back(e, kDefault);
            if (!entries_.empty()) ext_rev_.fetch_add(1, std::memory_order_release);
            entries_.clear();
            sync_count_locked();
            return updates;
        }
        bool any = false;
        for (auto it = entries_.begin(); it != entries_.end();) {
            if (!it->second.native.empty()) {
                any = true;
                it->second.native.clear();
                invalidate_stale_gate_holds(it->second, hooks);
                recompute(it->second, hooks);
                updates.emplace_back(it->first, it->second.hook_snapshot);
                if (it->second.empty()) {
                    it = entries_.erase(it);
                    continue;
                }
            }
            ++it;
        }
        sync_count_locked();
        if (any) ext_rev_.fetch_add(1, std::memory_order_release);
        return updates;
    }

    // Gate updates one of the 23 playerState.rules.* fields.
    KilnResult set_gate_field(KilnEntity entity, uint32_t field, bool present, bool from_hold, double value,
                              double saved_below, uint32_t hooks, double* out_after, uint32_t* out_status,
                              KilnRulesPlayer* out_hook_snapshot, bool* out_changed, uint32_t owner_handle = 0) {
        if (entity == 0 || field >= KILN_RULES_FIELD_COUNT) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lk(mu_);
        EntityEntry& ent = entries_[entity];
        const uint32_t mask = 1u << field;
        uint32_t status = KILN_RULES_GATE_OK;
        if (present) {
            if (field < KILN_RULES_FIELD_BOOL_COUNT) {
                const bool on = value != 0.0;
                if (on) {
                    if (!hook_supports_field(field, hooks, enforce_hooks_)) {
                        recompute(ent, hooks);
                        if (out_after) *out_after = field_value_of(ent.effective, field);
                        if (out_status) *out_status = KILN_RULES_GATE_HOOK_UNAVAILABLE;
                        if (out_changed) *out_changed = false;
                        if (ent.empty()) entries_.erase(entity);
                        sync_count_locked();
                        return KILN_OK;
                    }
                    if (!(policy_.allow_flags & kGateFlagBit[field])) {
                        recompute(ent, hooks);
                        if (out_after) *out_after = field_value_of(ent.effective, field);
                        if (out_status) *out_status = KILN_RULES_GATE_POLICY_DENIED;
                        if (out_changed) *out_changed = false;
                        if (ent.empty()) entries_.erase(entity);
                        sync_count_locked();
                        return KILN_OK;
                    }
                }
                ent.gate.present_mask |= mask;
                if (from_hold) ent.gate.hold_mask |= mask;
                else ent.gate.hold_mask &= ~mask;
                if (on) ent.gate.bool_values |= mask;
                else ent.gate.bool_values &= ~mask;
                if (saved_below != 0.0) ent.gate.saved_bool_below |= mask;
                else ent.gate.saved_bool_below &= ~mask;
            } else {
                const uint32_t fi = field - KILN_RULES_FIELD_BOOL_COUNT;
                if (!std::isfinite(value) || value < 0.0) {
                    if (ent.empty()) entries_.erase(entity);
                    sync_count_locked();
                    return KILN_ERR_INVALID_ARGUMENT;
                }
                const float asked = static_cast<float>(value);
                if (!std::isfinite(asked)) {
                    if (ent.empty()) entries_.erase(entity);
                    sync_count_locked();
                    return KILN_ERR_INVALID_ARGUMENT;
                }
                float kept = asked;
                if (field == KILN_RULES_FIELD_BUILD_COST && kept < policy_.min_build_cost) {
                    kept = policy_.min_build_cost;
                    status = KILN_RULES_GATE_POLICY_CLAMPED;
                } else if (field == KILN_RULES_FIELD_DIG_DAMAGE && kept > policy_.max_dig_damage) {
                    kept = policy_.max_dig_damage;
                    status = KILN_RULES_GATE_POLICY_CLAMPED;
                }
                ent.gate.present_mask |= mask;
                if (from_hold) ent.gate.hold_mask |= mask;
                else ent.gate.hold_mask &= ~mask;
                ent.gate.floats[fi] = kept;
                ent.gate.saved_float_below[fi] = static_cast<float>(saved_below);
            }
            ent.gate.owner_handle = owner_handle;
        } else {
            ent.gate.present_mask &= ~mask;
            ent.gate.hold_mask &= ~mask;
            if (ent.gate.present_mask == 0) ent.gate.owner_handle = 0;
        }
        recompute(ent, hooks);
        if (out_after) *out_after = field_value_of(ent.effective, field);
        if (out_status) *out_status = status;
        if (out_hook_snapshot) *out_hook_snapshot = ent.hook_snapshot;
        if (out_changed) *out_changed = true;
        ext_rev_.fetch_add(1, std::memory_order_release);
        if (ent.empty()) entries_.erase(entity);
        sync_count_locked();
        return KILN_OK;
    }

    // Projects or clears a character's whole Gate layer on `entity`.
    KilnRulesPlayer set_gate_layer(KilnEntity entity, const KilnRulesGateLayer* layer, uint32_t hooks) {
        std::lock_guard lk(mu_);
        const bool empty_in = !layer || layer->size < sizeof(KilnRulesGateLayer) ||
                              (layer->present_mask & ((1u << KILN_RULES_FIELD_COUNT) - 1u)) == 0;
        auto it = entries_.find(entity);
        if (empty_in) {
            if (it == entries_.end()) return kDefault;
            if (it->second.gate.present_mask == 0) return it->second.hook_snapshot;
        }
        EntityEntry& ent = entries_[entity];
        if (!empty_in) {
            ent.gate = *layer;
            ent.gate.size = sizeof ent.gate;
            ent.gate.present_mask &= (1u << KILN_RULES_FIELD_COUNT) - 1u;
            ent.gate.hold_mask &= ent.gate.present_mask;
            for (uint32_t i = 0; i < KILN_RULES_FIELD_BOOL_COUNT; ++i) {
                const uint32_t fbit = 1u << i;
                if ((ent.gate.present_mask & fbit) && (ent.gate.bool_values & fbit) &&
                    !(policy_.allow_flags & kGateFlagBit[i])) {
                    ent.gate.present_mask &= ~fbit;
                    ent.gate.hold_mask &= ~fbit;
                }
            }
            invalidate_stale_gate_holds(ent, hooks);
            if (ent.gate.present_mask == 0) ent.gate.owner_handle = 0;
        } else {
            ent.gate = KilnRulesGateLayer{sizeof(KilnRulesGateLayer), 0, 0, 0, 0, {1.0f, 1.0f, 1.0f}, {1.0f, 1.0f, 1.0f}, 0};
        }
        recompute(ent, hooks);
        const KilnRulesPlayer snap = ent.hook_snapshot;
        ext_rev_.fetch_add(1, std::memory_order_release);
        if (ent.empty()) entries_.erase(entity);
        sync_count_locked();
        return snap;
    }

    KilnRulesGateLayer get_gate_layer(KilnEntity entity) const {
        if (count_.load(std::memory_order_acquire) == 0)
            return KilnRulesGateLayer{sizeof(KilnRulesGateLayer), 0, 0, 0, 0, {1.0f, 1.0f, 1.0f}, {1.0f, 1.0f, 1.0f}, 0};
        std::lock_guard lk(mu_);
        auto it = entries_.find(entity);
        if (it == entries_.end())
            return KilnRulesGateLayer{sizeof(KilnRulesGateLayer), 0, 0, 0, 0, {1.0f, 1.0f, 1.0f}, {1.0f, 1.0f, 1.0f}, 0};
        return it->second.gate;
    }

    bool try_get_effective(KilnEntity entity, uint32_t hooks, KilnRulesPlayer* out) const {
        if (count_.load(std::memory_order_acquire) == 0) return false;
        std::lock_guard lk(mu_);
        auto it = entries_.find(entity);
        if (it == entries_.end()) return false;
        if (!enforce_hooks_) {
            *out = it->second.effective;
            return true;
        }
        KilnRulesPlayer r = compose_raw_with_gate(it->second);
        apply_policy_and_hooks(r, policy_, hooks, true, managed_flags(it->second));
        *out = r;
        return true;
    }

    KilnRulesPlayer get_effective(KilnEntity entity, uint32_t hooks) const {
        KilnRulesPlayer r = kDefault;
        try_get_effective(entity, hooks, &r);
        return r;
    }

    bool has_entity(KilnEntity entity) const {
        if (count_.load(std::memory_order_acquire) == 0) return false;
        std::lock_guard lk(mu_);
        return entries_.find(entity) != entries_.end();
    }

    KilnRulesPlayer get_below_gate(KilnEntity entity, uint32_t hooks) const {
        if (count_.load(std::memory_order_acquire) == 0) return kDefault;
        std::lock_guard lk(mu_);
        auto it = entries_.find(entity);
        if (it == entries_.end()) return kDefault;
        KilnRulesPlayer r = compose_raw_below_gate(it->second);
        apply_policy_and_hooks(r, policy_, hooks, enforce_hooks_, managed_flags(it->second));
        return r;
    }

    KilnRulesExternal get_external(KilnEntity entity) const {
        KilnRulesExternal out{};
        out.size = sizeof out;
        out.values = kDefault;
        std::lock_guard lk(mu_);
        auto it = entries_.find(entity);
        if (it == entries_.end() || !it->second.has_external()) return out;
        const EntityEntry& ent = it->second;

        // 1. Native per-owner layers
        for (const NativeLayer& nl : ent.native) {
            const KilnRulesPlayer& v = nl.value;
            const uint32_t gflags = v.flags & kAllGateBoolFlags;
            out.present_flags |= gflags;
            out.flag_values |= gflags;
            if (v.build_cost != 1.0f) {
                out.float_mask |= 1u << 0;
                out.values.build_cost = v.build_cost;
            }
            if (v.build_refund != 1.0f) {
                out.float_mask |= 1u << 1;
                out.values.build_refund = v.build_refund;
            }
            if (v.dig_damage != 1.0f) {
                out.float_mask |= 1u << 2;
                out.values.dig_damage = v.dig_damage;
            }
            if (v.shroud_floor > 0.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_SHROUD_FLOOR;
                out.values.shroud_floor = std::max(out.values.shroud_floor, v.shroud_floor);
            }
            if (v.glide_sink != 1.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_GLIDE_SINK;
                out.values.glide_sink = v.glide_sink;
            }
            if ((v.flags & KILN_RULES_GLIDE_BOOST) &&
                (v.glide_thrust > 0.0f || v.glide_max_speed > 0.0f || v.glide_lift > 0.0f || v.glide_coast > 0.0f ||
                 v.glide_climb > 0.0f || v.glide_min_speed > 0.0f || v.glide_dive_thrust > 0.0f || v.glide_dive_max > 0.0f)) {
                out.native_extra_mask |= KILN_RULES_EXT_GLIDE_BOOST_PARAMS;
                out.values.glide_thrust = std::max(out.values.glide_thrust, v.glide_thrust);
                out.values.glide_max_speed = std::max(out.values.glide_max_speed, v.glide_max_speed);
                out.values.glide_lift = std::max(out.values.glide_lift, v.glide_lift);
                out.values.glide_coast = std::max(out.values.glide_coast, v.glide_coast);
                out.values.glide_climb = std::max(out.values.glide_climb, v.glide_climb);
                out.values.glide_min_speed = std::max(out.values.glide_min_speed, v.glide_min_speed);
                out.values.glide_dive_thrust = std::max(out.values.glide_dive_thrust, v.glide_dive_thrust);
                out.values.glide_dive_max = std::max(out.values.glide_dive_max, v.glide_dive_max);
            }
            if ((v.flags & KILN_RULES_GLIDE_STEER) && v.glide_steer_limit > 0.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_GLIDE_STEER_LIMIT;
                out.values.glide_steer_limit = std::max(out.values.glide_steer_limit, v.glide_steer_limit);
            }
            if (v.flags & KILN_RULES_GLIDE_STEER) join_glide_pull_up(out.values, v);
            if (v.glide_options & kGlideTurnOptions) {
                out.native_extra_mask |= KILN_RULES_EXT_GLIDE_TURN;
                join_glide_turn(out.values, v);
            }
            if (v.player_compass_distance > 0.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_COMPASS;
                out.values.player_compass_distance = v.player_compass_distance;
            }
            if (v.player_nameplate_distance > 0.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_NAMEPLATE;
                out.values.player_nameplate_distance = v.player_nameplate_distance;
            }
            if (v.player_near_distance > 0.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_NEAR;
                out.values.player_near_distance = v.player_near_distance;
            }
            if (v.fall_speed != 1.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_FALL_SPEED;
                out.values.fall_speed = v.fall_speed;
            }
            if (v.active_altar_placement != 0) {
                out.native_extra_mask |= KILN_RULES_EXT_ALTAR_PLACEMENT;
                out.values.active_altar_placement |= v.active_altar_placement;
            }
            if (v.flags & KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL) {
                out.native_extra_mask |= KILN_RULES_EXT_ALTAR_REMOVAL;
                out.values.flags |= KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL;
            }
            if (v.dig_radius != 1.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_DIG_RADIUS;
                out.values.dig_radius = v.dig_radius;
            }
            if (v.rake_radius != 1.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_RAKE_RADIUS;
                out.values.rake_radius = v.rake_radius;
            }
            if (v.overgrowth_radius != 1.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_OVERGROWTH_RADIUS;
                out.values.overgrowth_radius = v.overgrowth_radius;
            }
            if (v.decay_radius != 1.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_DECAY_RADIUS;
                out.values.decay_radius = v.decay_radius;
            }
            if (v.flags & KILN_RULES_MINE_ANY) {
                out.native_extra_mask |= KILN_RULES_EXT_MINE_ANY;
                out.values.flags |= KILN_RULES_MINE_ANY;
            }
            if (v.flags & KILN_RULES_FLIGHT_BASE_ONLY) {
                out.native_extra_mask |= KILN_RULES_EXT_FLIGHT_BASE_ONLY;
                out.values.flags |= KILN_RULES_FLIGHT_BASE_ONLY;
            }
            if (v.flags & KILN_RULES_FLIGHT_POSE_MASK) {
                out.native_extra_mask |= KILN_RULES_EXT_FLIGHT_POSE;
                out.values.flags = (out.values.flags & ~KILN_RULES_FLIGHT_POSE_MASK) | (v.flags & KILN_RULES_FLIGHT_POSE_MASK);
            }
            if (v.flight_vertical_speed != flight_math::kClimb || v.flight_vertical_sprint != flight_math::kFast) {
                out.native_extra_mask |= KILN_RULES_EXT_FLIGHT_SPEEDS;
                out.values.flight_vertical_speed = v.flight_vertical_speed;
                out.values.flight_vertical_sprint = v.flight_vertical_sprint;
            }
            if (v.flags & KILN_RULES_AIR_JUMPS) {
                out.native_extra_mask |= KILN_RULES_EXT_AIR_JUMPS;
                out.values.flags |= KILN_RULES_AIR_JUMPS;
                out.values.air_jumps = std::max(out.values.air_jumps, v.air_jumps);
            }
            if (v.air_jump_speed > 0.0f) {
                out.native_extra_mask |= KILN_RULES_EXT_AIR_JUMP_SPEED;
                out.values.air_jump_speed = std::max(out.values.air_jump_speed, v.air_jump_speed);
            }
            if (v.flags & KILN_RULES_UPDRAFTS) {
                out.native_extra_mask |= KILN_RULES_EXT_UPDRAFTS;
                out.values.flags |= KILN_RULES_UPDRAFTS;
                out.values.updrafts = std::max(out.values.updrafts, v.updrafts);
            }
            if (v.flags & KILN_RULES_NO_LANDING_ROLL) {
                out.native_extra_mask |= KILN_RULES_EXT_NO_LANDING_ROLL;
                out.values.flags |= KILN_RULES_NO_LANDING_ROLL;
            }
        }

        // 2. Gate layer sits on top of Native layers.
        for (uint32_t i = 0; i < KILN_RULES_FIELD_BOOL_COUNT; ++i) {
            const uint32_t fbit = 1u << i;
            if (!(ent.gate.present_mask & fbit)) continue;
            const uint32_t rbit = kGateFlagBit[i];
            out.present_flags |= rbit;
            out.gate_bool_mask |= rbit;
            if (ent.gate.bool_values & fbit) out.flag_values |= rbit;
            else out.flag_values &= ~rbit;
        }
        if (ent.gate.present_mask & (1u << KILN_RULES_FIELD_BUILD_COST)) {
            out.float_mask |= 1u << 0;
            out.values.build_cost = ent.gate.floats[0];
        }
        if (ent.gate.present_mask & (1u << KILN_RULES_FIELD_BUILD_REFUND)) {
            out.float_mask |= 1u << 1;
            out.values.build_refund = ent.gate.floats[1];
        }
        if (ent.gate.present_mask & (1u << KILN_RULES_FIELD_DIG_DAMAGE)) {
            out.float_mask |= 1u << 2;
            out.values.dig_damage = ent.gate.floats[2];
        }
        return out;
    }

    uint32_t list_external_entities(KilnEntity* out, uint32_t capacity) const {
        std::lock_guard lk(mu_);
        uint32_t n = 0;
        for (const auto& [e, ent] : entries_) {
            if (!ent.has_external()) continue;
            if (out && n < capacity) out[n] = e;
            ++n;
        }
        return n;
    }

private:
    static uint32_t managed_flags(const EntityEntry& ent) { return ent.has_managed ? ent.managed.flags : 0u; }

    static KilnRulesPlayer compose_raw_below_gate(const EntityEntry& ent) {
        KilnRulesPlayer r = ent.has_managed ? ent.managed : kDefault;
        for (const NativeLayer& nl : ent.native) {
            const KilnRulesPlayer& v = nl.value;
            // the most jumps and the fastest jump of every layer
            if (v.flags & KILN_RULES_AIR_JUMPS)
                r.air_jumps = (r.flags & KILN_RULES_AIR_JUMPS) ? std::max(r.air_jumps, v.air_jumps) : v.air_jumps;
            r.air_jump_speed = std::max(r.air_jump_speed, v.air_jump_speed);
            if (v.flags & KILN_RULES_UPDRAFTS)
                r.updrafts = (r.flags & KILN_RULES_UPDRAFTS) ? std::max(r.updrafts, v.updrafts) : v.updrafts;
            if (v.flags & KILN_RULES_GLIDE_STEER) join_glide_pull_up(r, v);
            if (v.glide_options & kGlideTurnOptions) join_glide_turn(r, v);
            r.flags |= v.flags & ~KILN_RULES_FLIGHT_POSE_MASK;
            if (v.flags & KILN_RULES_FLIGHT_POSE_MASK)
                r.flags = (r.flags & ~KILN_RULES_FLIGHT_POSE_MASK) | (v.flags & KILN_RULES_FLIGHT_POSE_MASK);
            if (v.build_cost != 1.0f) r.build_cost = v.build_cost;
            if (v.build_refund != 1.0f) r.build_refund = v.build_refund;
            if (v.dig_damage != 1.0f) r.dig_damage = v.dig_damage;
            if (v.shroud_floor > 0.0f) r.shroud_floor = std::max(r.shroud_floor, v.shroud_floor);
            if (v.glide_sink != 1.0f) r.glide_sink = v.glide_sink;
            if (v.flags & KILN_RULES_GLIDE_BOOST) {
                r.glide_thrust = std::max(r.glide_thrust, v.glide_thrust);
                r.glide_max_speed = std::max(r.glide_max_speed, v.glide_max_speed);
                r.glide_lift = std::max(r.glide_lift, v.glide_lift);
                r.glide_coast = std::max(r.glide_coast, v.glide_coast);
                r.glide_climb = std::max(r.glide_climb, v.glide_climb);
                r.glide_min_speed = std::max(r.glide_min_speed, v.glide_min_speed);
                r.glide_dive_thrust = std::max(r.glide_dive_thrust, v.glide_dive_thrust);
                r.glide_dive_max = std::max(r.glide_dive_max, v.glide_dive_max);
            }
            if ((v.flags & KILN_RULES_GLIDE_STEER) && v.glide_steer_limit > 0.0f)
                r.glide_steer_limit = std::max(r.glide_steer_limit, v.glide_steer_limit);
            if (v.player_compass_distance > 0.0f) r.player_compass_distance = v.player_compass_distance;
            if (v.player_nameplate_distance > 0.0f) r.player_nameplate_distance = v.player_nameplate_distance;
            if (v.player_near_distance > 0.0f) r.player_near_distance = v.player_near_distance;
            if (v.fall_speed != 1.0f) r.fall_speed = v.fall_speed;
            if (v.active_altar_placement != 0) r.active_altar_placement |= v.active_altar_placement;
            if (v.dig_radius != 1.0f) r.dig_radius = v.dig_radius;
            if (v.rake_radius != 1.0f) r.rake_radius = v.rake_radius;
            if (v.overgrowth_radius != 1.0f) r.overgrowth_radius = v.overgrowth_radius;
            if (v.decay_radius != 1.0f) r.decay_radius = v.decay_radius;
            if (v.flight_vertical_speed != flight_math::kClimb) r.flight_vertical_speed = v.flight_vertical_speed;
            if (v.flight_vertical_sprint != flight_math::kFast) r.flight_vertical_sprint = v.flight_vertical_sprint;
        }
        return r;
    }

    static KilnRulesPlayer compose_raw_with_gate(const EntityEntry& ent) {
        KilnRulesPlayer r = compose_raw_below_gate(ent);
        for (uint32_t i = 0; i < KILN_RULES_FIELD_BOOL_COUNT; ++i) {
            const uint32_t fbit = 1u << i;
            if (!(ent.gate.present_mask & fbit)) continue;
            const uint32_t rbit = kGateFlagBit[i];
            if (ent.gate.bool_values & fbit) {
                r.flags |= rbit;
            } else {
                r.flags &= ~rbit;
                if (i == KILN_RULES_FIELD_GLIDE_BOOST) {
                    r.flags &= ~KILN_RULES_GLIDE_STRENGTH;
                    r.glide_thrust = r.glide_max_speed = r.glide_lift = r.glide_coast = r.glide_climb = 0.0f;
                    r.glide_min_speed = r.glide_dive_thrust = r.glide_dive_max = 0.0f;
                } else if (i == KILN_RULES_FIELD_GLIDE_STEER) {
                    r.glide_steer_limit = 0.0f;
                    no_glide_pull_up(r);
                } else if (i == KILN_RULES_FIELD_FLIGHT) {
                    r.flags &= ~(KILN_RULES_FLIGHT_BASE_ONLY | KILN_RULES_FLIGHT_KEY | KILN_RULES_FLIGHT_ON);
                }
            }
        }
        if (ent.gate.present_mask & (1u << KILN_RULES_FIELD_BUILD_COST)) r.build_cost = ent.gate.floats[0];
        if (ent.gate.present_mask & (1u << KILN_RULES_FIELD_BUILD_REFUND)) r.build_refund = ent.gate.floats[1];
        if (ent.gate.present_mask & (1u << KILN_RULES_FIELD_DIG_DAMAGE)) r.dig_damage = ent.gate.floats[2];
        return r;
    }

    // When Managed or Native layers change the effective value beneath a hold-written Gate entry, drop that temporary
    // hold entry so the Gate's next turn (same step, before sim) re-evaluates its pin/min/max over the new base value.
    bool invalidate_stale_gate_holds(EntityEntry& ent, uint32_t hooks) const {
        if (ent.gate.hold_mask == 0) return false;
        KilnRulesPlayer below = compose_raw_below_gate(ent);
        apply_policy_and_hooks(below, policy_, hooks, enforce_hooks_, managed_flags(ent));
        bool changed = false;
        for (uint32_t i = 0; i < KILN_RULES_FIELD_COUNT; ++i) {
            const uint32_t fbit = 1u << i;
            if (!(ent.gate.hold_mask & fbit)) continue;
            const double now_below = field_value_of(below, i);
            const double saved = i < KILN_RULES_FIELD_BOOL_COUNT
                                     ? ((ent.gate.saved_bool_below & fbit) ? 1.0 : 0.0)
                                     : static_cast<double>(ent.gate.saved_float_below[i - KILN_RULES_FIELD_BOOL_COUNT]);
            if (!same_field_value(i, now_below, saved)) {
                ent.gate.present_mask &= ~fbit;
                ent.gate.hold_mask &= ~fbit;
                changed = true;
            }
        }
        return changed;
    }

    void recompute(EntityEntry& ent, uint32_t hooks) const {
        KilnRulesPlayer eff = compose_raw_with_gate(ent);
        apply_policy_and_hooks(eff, policy_, hooks, enforce_hooks_, managed_flags(ent));
        ent.effective = eff;
        const uint32_t cmask = ent.has_client_mask ? ent.client_mask : 0u;
        ent.hook_snapshot = apply_client_mask(eff, cmask, managed_connected_);
    }

    void sync_count_locked() { count_.store(static_cast<uint32_t>(entries_.size()), std::memory_order_release); }

    mutable std::mutex mu_;
    KilnRulesPolicyNative policy_;
    bool managed_connected_ = false;
    bool enforce_hooks_ = false;
    uint64_t seq_ = 0;
    std::unordered_map<KilnEntity, EntityEntry> entries_;
    std::atomic<uint32_t> count_{0};
    std::atomic<uint64_t> ext_rev_{0};
};

}  // namespace kiln_rules_store
