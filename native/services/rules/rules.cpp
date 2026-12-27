// SPDX-License-Identifier: MIT
// gate: binder playerState (rules.*: per-player rules; set / set_by tell the Gate)
// gate: raw-function resolves non-function return-address anchor rules/UpgradeStoragePaid
// kiln.rules: per-player rules applied where the game decides them (native/core/abi/services/kiln_rules.h,
// docs/re/rules.md). The managed Kiln.Rules works out each player's rules from every mod's rule sets and pushes them
// here; the hooks below only read snapshots of them.
//
//  - flight gate: a mid hook where player_control_action_sequence has decided whether the building fly mode may run
//    (bl); a player with FLY_ANYWHERE gets "may" unless dead or gliding. Server world and the client's prediction world.
//  - building zone: where server_cursor_no_prediction asks BuildZoneSystem whether the player's cursor is near a
//    building zone (ServerCursor.serverFlags IsNearBuildingZone); a player with BUILD_OUTSIDE_BASES gets "yes". The game
//    copies that flag into the actor state and the replicated NetworkCursor, so the hammer's menu ("Needs a Flame Altar
//    nearby"), the fly-mode gate and the cursor all treat the player as inside a base. Server world only.
//  - cursor: where the function that computes the build cursor's refusal flags (both cursor programs call it) stores
//    them, the flags the player's rules waive are cleared (cursor.cpp: a mid hook below the function's entry, which
//    other mods find by its bytes).
//  - costs: ApplyMaterials (take or give a materials list for a building action); called from the four building
//    programs it is given a scaled copy of the list.
//  - mining: TerraformImpact notes the acting player for its thread; the per-material damage function scales its result.
//  - gliding: locomotion_execution's glide step is wrapped (the boost along the heading while sprint is held, the coast
//    after it, holding altitude at sink 0); the gravity program's strength is scaled for a gliding actor (the sink); the
//    glider's stamina drain is zeroed (unlimited). Server world and the client's prediction world alike: the result
//    depends only on the game's own state, the input and the rules, so the server and the player's game agree.
//    Glider steering (steer.cpp) changes actor_rotation's pitch step; while it steers a glider (input mode 0), the
//    wrap's boost only sets the speed along the nose (glide_steer_math.h) and sink 0 no longer holds the altitude.
//  - Shroud: where fog_resistance_update dispatches on the player's fog type (bl), a player with SHROUD_FREEZE (or a
//    shroud_floor) gets the "no drain" branch while in the Shroud, or the recovery branch while below the floor. Server
//    world and the client's prediction world alike: a joined player's own game runs the same program ahead of the server
//    and would otherwise decide that the Shroud killed them. The HUD shows the server's replicated value.
//
//  - client guards (the game client only; client.d/rules.json): fill_ui_healthbar's line of sight from the camera to
//    each health bar is made zero-length when it is longer than 1 km or not finite (a broken camera 2^31 m off made
//    every ray walk ~1.5e9 voxel cells and the game froze), and a read-only check of the camera ClientPlayerInput
//    gets each frame logs once when it is outside the world or far from the player, with the camera's own fields.
//
// Every hook body runs under a structured-exception guard; a fault counts, and the game's own value stands.
#ifndef KILN_RULES_HOST_TEST
#include <windows.h>
#endif

#include <algorithm>
#include <atomic>
#include <bit>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>

#include "kiln_api.h"
#include "services/kiln_rules.h"
#include "kiln_rules_internal.h"
#include "../players/kiln_players_gate_internal.h"  // the Gate's playerState is told each rule a set changes (G8)
#ifndef KILN_RULES_HOST_TEST
#include "../owner_retire.h"
#include "base_count.h"  // kiln.rules.base_count: altars left out of the game's count (since 0.2.0-dev.32.16)
#include "creative.h"
#include "game_bits.h"
#include "game_functions/client.g.h"
#include "game_functions/combat.g.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/items.g.h"
#include "game_functions/rules.g.h"
#include "game_functions/world.g.h"
#include "kiln_call_site.hpp"
#include "services/kiln_client.h"
#include "services/kiln_hooks.h"
#include "services/kiln_world.h"
#endif

#include "fall_math.h"
#include "flight_math.h"
#include "glide_math.h"
#include "glide_steer_math.h"
#include "material_scaling.h"
#include "rules_store.h"
#include "tool_tuning.h"

static_assert(sizeof(KilnRulesPlayer) == 140 && offsetof(KilnRulesPlayer, player_compass_distance) == 56 &&
              offsetof(KilnRulesPlayer, player_nameplate_distance) == 60 && offsetof(KilnRulesPlayer, player_near_distance) == 64 &&
              offsetof(KilnRulesPlayer, fall_speed) == 68 && offsetof(KilnRulesPlayer, active_altar_placement) == 72 &&
              offsetof(KilnRulesPlayer, dig_radius) == 76 && offsetof(KilnRulesPlayer, decay_radius) == 88 &&
              offsetof(KilnRulesPlayer, flight_vertical_speed) == 92 && offsetof(KilnRulesPlayer, flight_vertical_sprint) == 96 &&
              offsetof(KilnRulesPlayer, air_jumps) == 100 && offsetof(KilnRulesPlayer, air_jump_speed) == 104 &&
              offsetof(KilnRulesPlayer, updrafts) == 108 && offsetof(KilnRulesPlayer, glide_min_speed) == 112 &&
              offsetof(KilnRulesPlayer, glide_dive_thrust) == 116 && offsetof(KilnRulesPlayer, glide_dive_max) == 120 &&
              offsetof(KilnRulesPlayer, glide_pull_up) == 124 && offsetof(KilnRulesPlayer, glide_turn) == 128 &&
              offsetof(KilnRulesPlayer, glide_options) == 132 && offsetof(KilnRulesPlayer, glide_turn_back) == 136);
static_assert(sizeof(KilnRulesStatus) == 288 && offsetof(KilnRulesStatus, hooks2) == 280 && offsetof(KilnRulesStatus, detail) == 64 &&
              offsetof(KilnRulesStatus, zone_forced) == 224 && offsetof(KilnRulesStatus, tools_scaled) == 256);
static_assert(sizeof(KilnRulesLanding) == 32 && offsetof(KilnRulesLanding, fall_speed) == 28);  // since 0.2.0-dev.32.17
static_assert(offsetof(KilnRulesApi, landing) == offsetof(KilnRulesApi, set_by) + sizeof(void*), "landing appends after set_by");

namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
constexpr const char* kName = "kiln.rules";

void logf(int level, const char* fmt, ...) {
    char b[1024];  // the client camera check's lines are long
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    if (g_api && n > 0) g_api->log(g_owner, level, KilnStr{b, static_cast<size_t>(std::min(n, int(sizeof b) - 1))});
}
#define LOGI(...) logf(KILN_LOG_INFO, __VA_ARGS__)
#define LOGW(...) logf(KILN_LOG_WARN, __VA_ARGS__)
#define LOGE(...) logf(KILN_LOG_ERROR, __VA_ARGS__)

// ============================================================================================= rules ===========

constexpr KilnRulesPlayer kDefault{sizeof(KilnRulesPlayer), 0, 1.0f, 1.0f, 1.0f, 0, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f,
                                   0.0f, 0.0f, 0.0f, 1.0f, 0, 1.0f, 1.0f, 1.0f, 1.0f, flight_math::kClimb, flight_math::kFast,
                                   0, 0.0f, 0, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0, 0.0f};

// Copy a whole rule set under the lock, then release it before touching game memory. A tick-thread update must not
// publish a new boost flag alongside the previous speed/sink values to a prediction or program thread.
struct Slot {
    mutable std::mutex mu;
    KilnRulesPlayer value = kDefault;
};
constexpr uint32_t kMaxPlayer = 1023;
Slot g_players[kMaxPlayer + 1];
Slot g_local;
constexpr int kExtra = 16;
uint32_t g_extra_ids[kExtra]{};
Slot g_extra[kExtra];
std::mutex g_extra_mu;  // protects extra identities as well as their snapshots (including slot reuse)
// Lock-free hints for hooks that run for every actor (character flight): the extra ids as last set, and every flag
// any rule set has carried. Character flight also has an exact live count, so its global fast path recovers on revocation.
std::atomic<uint32_t> g_extra_hint[kExtra]{};
std::atomic<uint32_t> g_flags_seen{0};
std::atomic<uint32_t> g_flight_slots{0};
std::atomic<uint32_t> g_noclip_slots{0};  // NoClip's exact live count, as character flight's
std::atomic<uint32_t> g_noglider_slots{0};  // NO_GLIDER's and a fall_speed other than 1: exact live counts (falls.cpp)
std::atomic<uint32_t> g_fall_slots{0};
std::atomic<uint32_t> g_air_slots{0};  // AIR_JUMPS or air_jump_speed: exact live count (air.cpp's hooks come and go with it)
std::atomic<uint32_t> g_updraft_slots{0};  // UPDRAFTS: the same (updraft.cpp)
std::atomic<uint32_t> g_roll_slots{0};     // NO_LANDING_ROLL: the same (roll.cpp)
std::atomic<uint32_t> g_turn_slots{0};     // a glider turn factor (plain or while Back is held) other than 1 (glide_input.cpp)
std::atomic<uint32_t> g_dive_slots{0};     // GLIDE_DIVE_ON_HELD: the same (glide_input.cpp)
std::atomic<uint32_t> g_altar_slots{0};  // any live snapshot requesting scoped placement or removal
std::atomic<uint32_t> g_tune_slots{0};   // live snapshots with a tool radius other than 1 (tool tuning's fast path)
// Exact live counts + lock-free active bitmask for lazy hook subscription and line-1 callback gating.
constexpr uint32_t kRuleFly = 1u << 0;
constexpr uint32_t kRuleZone = 1u << 1;
constexpr uint32_t kRuleGlideSink = 1u << 2;
constexpr uint32_t kRuleGlideStam = 1u << 3;
constexpr uint32_t kRuleGlideStep = 1u << 4;
constexpr uint32_t kRuleShroud = 1u << 5;
constexpr uint32_t kRuleCosts = 1u << 6;
constexpr uint32_t kRuleDig = 1u << 7;
constexpr uint32_t kRuleFallSpeed = 1u << 8;
std::atomic<uint32_t> g_active_rule_kinds{0};
// The glider's gravity tap is subscribed (sync_rule_hooks): FallSpeed's top speed (falls.cpp FallLimit) applies only with
// it, its falling-gravity half (falls.cpp:187); set after the subscription, cleared before it goes.
std::atomic<bool> g_grav_armed{false};
std::atomic<uint32_t> g_fly_slots{0}, g_zone_slots{0}, g_glide_sink_slots{0}, g_glide_stam_slots{0},
    g_glide_step_slots{0}, g_shroud_slots{0}, g_costs_slots{0}, g_dig_slots{0};
std::mutex g_rule_sync_mu;
std::atomic<void (*)()> g_on_local_rules_changed{nullptr};

bool wants_glide_turn(const KilnRulesPlayer& p) {
    return ((p.glide_options & KILN_RULES_GLIDE_TURN_SET) && p.glide_turn != 1.0f) ||
           ((p.glide_options & KILN_RULES_GLIDE_TURN_BACK_SET) && p.glide_turn_back != 1.0f);
}
bool wants_glide_dive(const KilnRulesPlayer& p) {
    return (p.glide_options & KILN_RULES_GLIDE_DIVE_ON_HELD) != 0;
}

uint32_t rule_kinds_of(const KilnRulesPlayer& p) {
    uint32_t k = 0;
    if (p.flags & KILN_RULES_FLY_ANYWHERE) k |= kRuleFly;
    if (p.flags & KILN_RULES_BUILD_OUTSIDE_BASES) k |= kRuleZone;
    if (p.glide_sink != 1.0f) k |= kRuleGlideSink;
    if (p.flags & KILN_RULES_GLIDE_UNLIMITED) k |= kRuleGlideStam;
    if ((p.flags & KILN_RULES_GLIDE_BOOST) || p.glide_sink == 0.0f) k |= kRuleGlideStep;
    if ((p.flags & KILN_RULES_SHROUD_FREEZE) || p.shroud_floor > 0.0f) k |= kRuleShroud;
    if (p.build_cost != 1.0f || p.build_refund != 1.0f) k |= kRuleCosts;
    if ((p.flags & KILN_RULES_MINE_ANY) || p.dig_damage != 1.0f) k |= kRuleDig;
    if (p.fall_speed != 1.0f) k |= kRuleFallSpeed;
    return k;
}

uint32_t recompute_active_rule_kinds() {
    uint32_t k = 0;
    if (g_fly_slots.load(std::memory_order_acquire) != 0) k |= kRuleFly;
    if (g_zone_slots.load(std::memory_order_acquire) != 0) k |= kRuleZone;
    if (g_glide_sink_slots.load(std::memory_order_acquire) != 0) k |= kRuleGlideSink;
    if (g_glide_stam_slots.load(std::memory_order_acquire) != 0) k |= kRuleGlideStam;
    if (g_glide_step_slots.load(std::memory_order_acquire) != 0) k |= kRuleGlideStep;
    if (g_shroud_slots.load(std::memory_order_acquire) != 0) k |= kRuleShroud;
    if (g_costs_slots.load(std::memory_order_acquire) != 0) k |= kRuleCosts;
    if (g_dig_slots.load(std::memory_order_acquire) != 0) k |= kRuleDig;
    if (g_fall_slots.load(std::memory_order_acquire) != 0) k |= kRuleFallSpeed;
    return k;
}

void sync_rule_hooks();

constexpr float kMaxGlideSink = 10.0f;
constexpr float kMaxGlideAccel = 100.0f;
constexpr float kMaxGlideSpeed = 120.0f;
// since 0.2.0-dev.32.17, only with KILN_RULES_GLIDE_STRENGTH (Kiln.Rules: a Creative player's boost strength over x1,
// the values already multiplied): accelerations up to 50 x 100 m/s², speeds up to 1750 m/s (x50 Creative's 35 m/s
// boost). Every other caller keeps the bounds above.
constexpr float kMaxBoostAccel = 50.0f * kMaxGlideAccel;
constexpr float kMaxBoostSpeed = kiln_glide::kBoostSpeedLimit;
static_assert(kMaxGlideSpeed == kiln_glide::kSpeedLimit, "the strength-1 bound is glide_math's path limit");
constexpr float kMaxKilnSpeed = 150.0f;

bool is_default(const KilnRulesPlayer& r) {
    return kiln_rules_store::is_default(r);
}

// A caller's struct, any accepted size, as the current one (the fields an older caller does not know keep defaults).
bool read_in(const KilnRulesPlayer* r, KilnRulesPlayer* out) {
    *out = kDefault;
    if (!r) return true;
    if (r->size < KILN_RULES_PLAYER_V1_SIZE || r->reserved != 0) return false;
    std::memcpy(out, r, std::min<size_t>(r->size, sizeof *out));
    // A tail field exists only when the caller supplied its whole float, never a partial byte representation.
    if (r->size < offsetof(KilnRulesPlayer, player_compass_distance) + sizeof(float)) out->player_compass_distance = 0.0f;
    if (r->size < offsetof(KilnRulesPlayer, player_nameplate_distance) + sizeof(float)) out->player_nameplate_distance = 0.0f;
    if (r->size < offsetof(KilnRulesPlayer, player_near_distance) + sizeof(float)) out->player_near_distance = 0.0f;
    if (r->size < offsetof(KilnRulesPlayer, fall_speed) + sizeof(float)) out->fall_speed = 1.0f;
    if (r->size < offsetof(KilnRulesPlayer, active_altar_placement) + sizeof(uint32_t)) out->active_altar_placement = 0;
    if (r->size < offsetof(KilnRulesPlayer, dig_radius) + sizeof(float)) out->dig_radius = 1.0f;
    if (r->size < offsetof(KilnRulesPlayer, rake_radius) + sizeof(float)) out->rake_radius = 1.0f;
    if (r->size < offsetof(KilnRulesPlayer, overgrowth_radius) + sizeof(float)) out->overgrowth_radius = 1.0f;
    if (r->size < offsetof(KilnRulesPlayer, decay_radius) + sizeof(float)) out->decay_radius = 1.0f;
    if (r->size < offsetof(KilnRulesPlayer, flight_vertical_speed) + sizeof(float)) out->flight_vertical_speed = flight_math::kClimb;
    if (r->size < offsetof(KilnRulesPlayer, flight_vertical_sprint) + sizeof(float)) out->flight_vertical_sprint = flight_math::kFast;
    if (r->size < offsetof(KilnRulesPlayer, air_jumps) + sizeof(uint32_t)) out->air_jumps = 0;
    if (r->size < offsetof(KilnRulesPlayer, air_jump_speed) + sizeof(float)) out->air_jump_speed = 0.0f;
    if (r->size < offsetof(KilnRulesPlayer, updrafts) + sizeof(uint32_t)) out->updrafts = 0;
    if (r->size < offsetof(KilnRulesPlayer, glide_min_speed) + sizeof(float)) out->glide_min_speed = 0.0f;
    if (r->size < offsetof(KilnRulesPlayer, glide_dive_thrust) + sizeof(float)) out->glide_dive_thrust = 0.0f;
    if (r->size < offsetof(KilnRulesPlayer, glide_dive_max) + sizeof(float)) out->glide_dive_max = 0.0f;
    if (r->size < offsetof(KilnRulesPlayer, glide_pull_up) + sizeof(float)) out->glide_pull_up = 0.0f;
    if (r->size < offsetof(KilnRulesPlayer, glide_turn) + sizeof(float)) out->glide_turn = 0.0f;
    if (r->size < offsetof(KilnRulesPlayer, glide_options) + sizeof(uint32_t)) out->glide_options = 0;
    if (r->size < offsetof(KilnRulesPlayer, glide_turn_back) + sizeof(float)) {
        out->glide_turn_back = 0.0f;
        out->glide_options &= ~KILN_RULES_GLIDE_TURN_BACK_SET;
    }
    // Normalize before set_rules decides whether a non-player entity needs one of its limited extra slots.
    out->active_altar_placement &= KILN_RULES_ALTAR_PLACEMENT_MASK;
    out->size = sizeof *out;
    return true;
}

bool store_slot(Slot& s, const KilnRulesPlayer* r) {
    KilnRulesPlayer d = kDefault;
    if (r) d = *r;
    auto clean = [](float v, float fallback) { return std::isfinite(v) && v >= 0.0f ? v : fallback; };
    d.build_cost = clean(d.build_cost, 1.0f);
    d.build_refund = clean(d.build_refund, 1.0f);
    d.dig_damage = clean(d.dig_damage, 1.0f);
    d.shroud_floor = std::min(clean(d.shroud_floor, 0.0f), 1.0f);
    // the glider's values are bounded here too, whoever calls: a hook never makes a speed the game cannot handle. A
    // boost strength's (GLIDE_STRENGTH) bounds are 50 times the earlier ones; without the flag nothing changed.
    const bool strong = (d.flags & KILN_RULES_GLIDE_STRENGTH) != 0;
    const float max_accel = strong ? kMaxBoostAccel : kMaxGlideAccel, max_speed = strong ? kMaxBoostSpeed : kMaxGlideSpeed;
    d.glide_sink = std::min(clean(d.glide_sink, 1.0f), kMaxGlideSink);
    d.glide_thrust = std::min(clean(d.glide_thrust, 0.0f), max_accel);
    d.glide_max_speed = std::min(clean(d.glide_max_speed, 0.0f), max_speed);
    d.glide_lift = std::min(clean(d.glide_lift, 0.0f), max_accel);
    d.glide_coast = std::min(clean(d.glide_coast, 0.0f), max_accel);
    d.glide_climb = std::min(clean(d.glide_climb, 0.0f), max_speed);
    d.glide_min_speed = std::min(clean(d.glide_min_speed, 0.0f), max_speed);
    d.glide_dive_thrust = std::min(clean(d.glide_dive_thrust, 0.0f), max_accel);
    d.glide_dive_max = std::min(clean(d.glide_dive_max, 0.0f), max_speed);
    kiln_rules_store::clean_glide_options(d);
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
    g_flags_seen.fetch_or(d.flags, std::memory_order_relaxed);
    bool need_sync = false;
    bool local_vr_changed = false;
    {
        std::lock_guard lock(s.mu);
        const bool was_flight = (s.value.flags & KILN_RULES_CHARACTER_FLIGHT) != 0;
        const bool now_flight = (d.flags & KILN_RULES_CHARACTER_FLIGHT) != 0;
        const bool was_noclip = (s.value.flags & KILN_RULES_NOCLIP) != 0;
        const bool now_noclip = (d.flags & KILN_RULES_NOCLIP) != 0;
        const bool was_noglider = (s.value.flags & KILN_RULES_NO_GLIDER) != 0;
        const bool now_noglider = (d.flags & KILN_RULES_NO_GLIDER) != 0;
        const auto scoped = [](const KilnRulesPlayer& p) {
            return p.active_altar_placement || (p.flags & KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL);
        };
        const bool was_altar = scoped(s.value), now_altar = scoped(d);
        const auto jumps = [](const KilnRulesPlayer& p) { return (p.flags & KILN_RULES_AIR_JUMPS) || p.air_jump_speed > 0.0f; };
        const bool was_air = jumps(s.value), now_air = jumps(d);
        const bool was_updraft = (s.value.flags & KILN_RULES_UPDRAFTS) != 0, now_updraft = (d.flags & KILN_RULES_UPDRAFTS) != 0;
        const bool was_roll = (s.value.flags & KILN_RULES_NO_LANDING_ROLL) != 0;
        const bool now_roll = (d.flags & KILN_RULES_NO_LANDING_ROLL) != 0;
        const bool was_turn = wants_glide_turn(s.value), now_turn = wants_glide_turn(d);
        const bool was_dive = wants_glide_dive(s.value), now_dive = wants_glide_dive(d);
        const bool was_tune = kiln_tool_tuning::any_radius(s.value), now_tune = kiln_tool_tuning::any_radius(d);
        const uint32_t was_k = rule_kinds_of(s.value);
        const uint32_t now_k = rule_kinds_of(d);
        const uint32_t added_k = now_k & ~was_k;
        const uint32_t removed_k = was_k & ~now_k;
        local_vr_changed = (&s == &g_local) &&
                           (s.value.player_compass_distance != d.player_compass_distance ||
                            s.value.player_nameplate_distance != d.player_nameplate_distance ||
                            s.value.player_near_distance != d.player_near_distance);
        auto inc_kind = [&](uint32_t bit, std::atomic<uint32_t>& ctr) {
            if ((added_k & bit) && ctr.fetch_add(1, std::memory_order_acq_rel) == 0) need_sync = true;
        };
        auto dec_kind = [&](uint32_t bit, std::atomic<uint32_t>& ctr) {
            if ((removed_k & bit) && ctr.fetch_sub(1, std::memory_order_acq_rel) == 1) need_sync = true;
        };
        if (now_flight && !was_flight) g_flight_slots.fetch_add(1, std::memory_order_relaxed);
        if (now_noclip && !was_noclip) g_noclip_slots.fetch_add(1, std::memory_order_relaxed);
        if (now_noglider && !was_noglider) g_noglider_slots.fetch_add(1, std::memory_order_relaxed);
        if (now_altar && !was_altar) g_altar_slots.fetch_add(1, std::memory_order_relaxed);
        if (now_tune && !was_tune) g_tune_slots.fetch_add(1, std::memory_order_relaxed);
        if (now_air && !was_air) g_air_slots.fetch_add(1, std::memory_order_relaxed);
        if (now_updraft && !was_updraft) g_updraft_slots.fetch_add(1, std::memory_order_relaxed);
        if (now_roll && !was_roll) g_roll_slots.fetch_add(1, std::memory_order_relaxed);
        if (now_turn && !was_turn) g_turn_slots.fetch_add(1, std::memory_order_relaxed);
        if (now_dive && !was_dive) g_dive_slots.fetch_add(1, std::memory_order_relaxed);
        inc_kind(kRuleFly, g_fly_slots);
        inc_kind(kRuleZone, g_zone_slots);
        inc_kind(kRuleGlideSink, g_glide_sink_slots);
        inc_kind(kRuleGlideStam, g_glide_stam_slots);
        inc_kind(kRuleGlideStep, g_glide_step_slots);
        inc_kind(kRuleShroud, g_shroud_slots);
        inc_kind(kRuleCosts, g_costs_slots);
        inc_kind(kRuleDig, g_dig_slots);
        inc_kind(kRuleFallSpeed, g_fall_slots);
        if (added_k) g_active_rule_kinds.fetch_or(added_k, std::memory_order_release);
        s.value = d;
        if (was_altar && !now_altar) g_altar_slots.fetch_sub(1, std::memory_order_relaxed);
        if (was_flight && !now_flight) g_flight_slots.fetch_sub(1, std::memory_order_relaxed);
        if (was_noclip && !now_noclip) g_noclip_slots.fetch_sub(1, std::memory_order_relaxed);
        if (was_noglider && !now_noglider) g_noglider_slots.fetch_sub(1, std::memory_order_relaxed);
        if (was_tune && !now_tune) g_tune_slots.fetch_sub(1, std::memory_order_relaxed);
        if (was_air && !now_air) g_air_slots.fetch_sub(1, std::memory_order_relaxed);
        if (was_updraft && !now_updraft) g_updraft_slots.fetch_sub(1, std::memory_order_relaxed);
        if (was_roll && !now_roll) g_roll_slots.fetch_sub(1, std::memory_order_relaxed);
        if (was_turn && !now_turn) g_turn_slots.fetch_sub(1, std::memory_order_relaxed);
        if (was_dive && !now_dive) g_dive_slots.fetch_sub(1, std::memory_order_relaxed);
        dec_kind(kRuleFly, g_fly_slots);
        dec_kind(kRuleZone, g_zone_slots);
        dec_kind(kRuleGlideSink, g_glide_sink_slots);
        dec_kind(kRuleGlideStam, g_glide_stam_slots);
        dec_kind(kRuleGlideStep, g_glide_step_slots);
        dec_kind(kRuleShroud, g_shroud_slots);
        dec_kind(kRuleCosts, g_costs_slots);
        dec_kind(kRuleDig, g_dig_slots);
        dec_kind(kRuleFallSpeed, g_fall_slots);
    }
    if (local_vr_changed) {
        if (auto fn = g_on_local_rules_changed.load(std::memory_order_acquire)) fn();
    }
    return need_sync;
}

void store(Slot& s, const KilnRulesPlayer* r) {
    if (store_slot(s, r)) sync_rule_hooks();
}

bool load(const Slot& s, KilnRulesPlayer* out) {
    std::lock_guard lock(s.mu);
    *out = s.value;
    return !is_default(*out);
}

bool player_rules(uint32_t entity, KilnRulesPlayer* out) {
    if (entity >= 1 && entity <= kMaxPlayer) return load(g_players[entity], out);
    std::lock_guard lock(g_extra_mu);
    if (entity)
        for (int i = 0; i < kExtra; ++i)
            if (g_extra_ids[i] == entity) return load(g_extra[i], out);
    *out = kDefault;
    return false;
}

bool finite3(const float* v) { return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]); }
float length3(const float* v) { return std::hypot(v[0], v[1], v[2]); }
constexpr float kMaxRay = 1000.0f;
constexpr double kWorldSize = 10240.0, kWorldHeight = 2560.0, kWorldMargin = 1000.0;

bool in_world(const double* p) {
    return std::isfinite(p[0]) && std::isfinite(p[1]) && std::isfinite(p[2]) && p[0] >= -kWorldMargin &&
           p[0] <= kWorldSize + kWorldMargin && p[2] >= -kWorldMargin && p[2] <= kWorldSize + kWorldMargin &&
           p[1] >= -kWorldMargin && p[1] <= kWorldHeight + kWorldMargin;
}

// Lock-free seqlock snapshot for the local player's position shared between client health-bar raycasts (fill_ui_healthbar,
// the client main thread), hosted server ticks, and the camera check. Raycasts (source == 1) throttle their own updates to
// once per kPlayerNoteIntervalMs (against the last raycast sample, never the server's) so >99% of raycasts return after
// one relaxed load with zero locks or atomic RMWs; the server world's (source == 2) always write.
constexpr uint64_t kPlayerNoteIntervalMs = 50;
struct PlayerSample {
    std::atomic<uint64_t> seq{0};  // even = stable, odd = writer active
    std::atomic<uint64_t> bits[3]{{0}, {0}, {0}};
    std::atomic<uint64_t> ms{0};
    std::atomic<int> src{0};
    std::atomic<uint64_t> ray_ms{0};  // the last raycast sample's stamp: source 1's throttle (racy by design)

    static void pause() noexcept {
#if defined(_WIN32)
        YieldProcessor();
#elif defined(__x86_64__) || defined(_M_X64)
        __builtin_ia32_pause();
#endif
    }

    void note(const double* p, int source, uint64_t now) {
        if (!in_world(p)) return;
        const uint64_t stamp = now ? now : 1u;
        if (source == 1) {
            const uint64_t prev = ray_ms.load(std::memory_order_relaxed);
            if (prev != 0 && stamp >= prev && stamp - prev < kPlayerNoteIntervalMs) return;
        }
        uint64_t s = seq.load(std::memory_order_relaxed);
        for (;;) {
            if (s & 1u) {
                if (source == 1) return;
                pause();
                s = seq.load(std::memory_order_relaxed);
                continue;
            }
            if (seq.compare_exchange_weak(s, s + 1u, std::memory_order_acquire, std::memory_order_relaxed)) break;
            if (source == 1) return;
        }
        std::atomic_thread_fence(std::memory_order_release);
        for (int i = 0; i < 3; ++i) bits[i].store(std::bit_cast<uint64_t>(p[i]), std::memory_order_relaxed);
        src.store(source, std::memory_order_relaxed);
        ms.store(stamp, std::memory_order_relaxed);
        if (source == 1) ray_ms.store(stamp, std::memory_order_relaxed);
        seq.store(s + 2u, std::memory_order_release);
    }

    // false: no sample, or (`*busy` set) a writer held it for every try: no evidence either way
    bool read(double* p, int* source, uint64_t* age_ms, uint64_t now, bool* busy = nullptr) const {
        if (busy) *busy = false;
        for (int tries = 0; tries < 8; ++tries) {
            const uint64_t s1 = seq.load(std::memory_order_acquire);
            if (s1 & 1u) {
                pause();
                continue;
            }
            const uint64_t at = ms.load(std::memory_order_relaxed);
            if (!at) {
                std::atomic_thread_fence(std::memory_order_acquire);
                if (seq.load(std::memory_order_relaxed) == s1) return false;
                continue;
            }
            double tmp[3];
            for (int i = 0; i < 3; ++i) tmp[i] = std::bit_cast<double>(bits[i].load(std::memory_order_relaxed));
            const int sr = src.load(std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_acquire);
            if (seq.load(std::memory_order_relaxed) == s1) {
                for (int i = 0; i < 3; ++i) p[i] = tmp[i];
                *source = sr;
                *age_ms = now >= at ? now - at : 0;
                return true;
            }
        }
        if (busy) *busy = true;
        return false;
    }

    void reset() {
        uint64_t s = seq.load(std::memory_order_relaxed);
        for (;;) {
            if (s & 1u) {
                pause();
                s = seq.load(std::memory_order_relaxed);
                continue;
            }
            if (seq.compare_exchange_weak(s, s + 1u, std::memory_order_acquire, std::memory_order_relaxed)) break;
        }
        std::atomic_thread_fence(std::memory_order_release);
        ms.store(0, std::memory_order_relaxed);
        ray_ms.store(0, std::memory_order_relaxed);
        seq.store(s + 2u, std::memory_order_release);
    }
};

// Only a non-finite or overlong ray changes. Even if both endpoints and the player are corrupt, the replacement is a
// finite point in the world; copying a NaN player position would leave the original DDA failure intact.
bool guard_ray(float* from, float* to, const double* player) {
    const double dx = double(to[0]) - from[0], dy = double(to[1]) - from[1], dz = double(to[2]) - from[2];
    if (finite3(from) && finite3(to) && dx * dx + dy * dy + dz * dz <= double(kMaxRay) * kMaxRay) return false;
    double at[3] = {to[0], to[1], to[2]};
    if (!in_world(at)) {
        for (int i = 0; i < 3; ++i) at[i] = from[i];
        if (!in_world(at)) {
            for (int i = 0; i < 3; ++i) at[i] = in_world(player) ? player[i] : 0.0;
        }
    }
    for (int i = 0; i < 3; ++i) from[i] = to[i] = static_cast<float>(at[i]);
    return true;
}

// The drain has a fractional accumulator as well as whole seconds. Keep one extra second beyond this step's drain;
// a fixed 12-second margin is insufficient for deadly fog on a step longer than 0.12 s.
uint8_t shroud_branch(uint8_t fog, int32_t cur, int32_t max, float fraction, bool freeze, double dt) {
    if (fog != 2 && fog != 3) return fog;
    const int32_t maximum = std::max(max, 0);
    const double wanted = std::min(double(maximum), std::ceil(double(fraction * static_cast<float>(maximum))));
    const double floor = std::max(freeze || fraction > 0.0f ? 1.0 : 0.0, wanted);
    if (!freeze && floor == 0.0) return fog;
    if (cur < floor) return 1;
    if (freeze) return 4;
    if (!std::isfinite(dt) || dt <= 0.0) return 4;
    const double margin = std::ceil(dt * (fog == 2 ? 1.0 : 100.0)) + 1.0;
    return double(cur) - margin < floor ? 4 : fog;
}

struct Stats {
    std::atomic<uint64_t> fly{0}, zone{0}, costs{0}, refunds{0}, digs{0}, shroud{0}, glide{0}, faults{0};
} S;

// A storage payment belongs to its transaction's acting player, never merely to an inventory owner. Kept outside
// the Windows hook so the admission checks are exercised by the host tests.
bool storage_payment_free(uintptr_t ret, uintptr_t upgrade_ret, uint32_t actor, uint32_t owner) {
    if (!upgrade_ret || ret != upgrade_ret || !actor || actor != owner) return false;
    KilnRulesPlayer s{};
    return player_rules(actor, &s) && s.build_cost == 0.0f;
}

#ifndef KILN_RULES_HOST_TEST

// ============================================================================================= symbols =========

namespace gf = kiln::gate::functions;
using FlyTap = gf::rules::playerControlActionSequence::tap_flyGate;
using ZoneTap = gf::rules::serverCursorNoPrediction::tap_zoneFlag;
using ShroudTap = gf::rules::fogResistanceUpdate::tap_shroudDrain;
using GlideGravTap = gf::rules::gravityApplyVelocityActor::tap_glideGravity;
using GlideStamTap = gf::rules::staminaDepletionGlider::tap_glideStamina;
using RayTap = gf::rules::fillUiHealthbar::tap_healthbarRay;
using CamTap = gf::client::inputWriter::tap_inputObserved;

using ExactHistoryFn = bool(KILN_CALL*)(const void* materials);
std::atomic<ExactHistoryFn> g_exact_history{nullptr};

struct Layout {
    int64_t storage_kind = -1;
    int64_t fly_entity = 0, fly_actor = 0;  // rbp displacements at the gate
    int64_t fog_attr = 0, fog_actor = 0, fog_state = 0;  // fog_resistance_update: rsp slots; the actor's state word
    // locomotion_execution's iterator: ActorInput, CurrentTransform, Velocity, PlayerInput slots; transform rotation;
    // ActorInput's trigger; PlayerInput's digital-input mask (the held bits follow it)
    int64_t glide_input = 0, glide_xform = 0, glide_velocity = 0, glide_player_input = 0, xform_rotation = 0,
            input_trigger = 0, input_mask = 0;
    int64_t grav_actor = 0;  // gravity_apply_velocity_actor: the Actor slot, rbp + (int8)
    int64_t input_camera_rot = -1;  // PlayerInput: the camera's orientation (fromClient.camera), the plane's fallback pitch
    kiln_glide::StickPlaces stick;  // for the plane's pitch
    int64_t tx_operator = 0;                // InventoryTx: the acting entity
    int64_t arg_offset = 0, arg_base = 0, arg_stride = 0;
    int64_t programs_table = 0, programs_stride = 0, programs_count = 0;
    // client guards: fill_ui_healthbar's player z slot (rbp); the client game's camera object (rbp), ClientPlayerInput's
    // camera (r14), the camera object's pivot (its float fields follow)
    int64_t hb_player_z = 0, cam_obj = 0, cpi_camera = 0, cam_pivot = 0;
} L;

struct Subs {
    gf::Subscription fly;
    gf::Subscription zone;
    gf::Subscription shroud;
    gf::Subscription grav;
    gf::Subscription stam;
    gf::Subscription ray;
    gf::Subscription cam;
    gf::Subscription apply_before;
    gf::Subscription apply_after;
    gf::Subscription damage_after;
    gf::Subscription terraform_before;
    gf::Subscription terraform_after;
    gf::Subscription glide_before;
    gf::Subscription glide_after;
    gf::Subscription pay_before;
    gf::Subscription pay_after;
};
Subs& g_subs = *new Subs();
constexpr uint32_t kCapFly = 1u << 0;
constexpr uint32_t kCapZone = 1u << 1;
constexpr uint32_t kCapCosts = 1u << 2;
constexpr uint32_t kCapDig = 1u << 3;
constexpr uint32_t kCapShroud = 1u << 4;
constexpr uint32_t kCapGlide = 1u << 5;
uint32_t g_capable_rules = 0;  // protected by g_rule_sync_mu
std::atomic<uint64_t> g_apply_arm_epoch{0}, g_digger_arm_epoch{0}, g_glide_arm_epoch{0};
const KilnHooksApi* g_hooks_v2 = nullptr;
uintptr_t g_upgrade_ret = 0;
const KilnClientApi* g_client = nullptr;
std::atomic<uint32_t> g_hooks{0};
std::atomic<uint32_t> g_hooks2{0};  // KILN_RULES_HOOK2_*
std::mutex g_detail_mu;
std::string g_detail = "starting";

// Actor state flags (keen::actor::StateFlag).
constexpr uint8_t kDead = 7, kHangGliding = 37;
constexpr uint64_t kInFogBit = 1ull << 13;  // keen::actor::StateFlag InFog, in the actor's state word

// ---- which world a program call belongs to ----
// 0: the server world (also a client's hosted world); anything else: a client's own worlds (prediction, client).
int world_kind_of(void* ctx) {
    void* job = *static_cast<void**>(ctx);
    if (!job || L.storage_kind < 0) return -1;
    const auto res = gf::items::jobStorage::call(g_owner, job);
    if (!res.ok() || !res.value) {
        if (res.status == KILN_GF_ERR_FAULTED) S.faults.fetch_add(1, std::memory_order_relaxed);
        return -1;
    }
    const auto* storage = static_cast<const uint8_t*>(res.value);
    return storage[L.storage_kind];
}

uint32_t current_entity_of(void* ctx) {
    uint32_t entity = 0;
    const auto res = gf::world::currentEntityId::call(g_owner, ctx, &entity);
    if (res.status == KILN_GF_ERR_FAULTED) S.faults.fetch_add(1, std::memory_order_relaxed);
    return res.ok() ? entity : 0u;
}

bool actor_state_of(void* actor, uint8_t flag) {
    const auto res = gf::combat::actorStateTest::call(g_owner, actor, flag);
    if (res.status == KILN_GF_ERR_FAULTED) S.faults.fetch_add(1, std::memory_order_relaxed);
    return res.ok() && res.value;
}

// The rules for one program call: by entity in the server world, the local player's elsewhere (a client's prediction
// world and cursor act only for the local player).
bool rules_for(int kind, uint32_t entity, KilnRulesPlayer* out) {
    if (kind == 0) return player_rules(entity, out);
    if (kind > 0) return load(g_local, out);
    return false;
}

// ============================================================================================= flight gate =====

void fly_body(FlyTap::ModifyEvent& ev) {
    if (ev.allowFly != 0) return;  // the game already allows it
    const int kind = world_kind_of(ev.programCtx);
    const auto rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    const uint32_t entity = *reinterpret_cast<const uint32_t*>(rbp + L.fly_entity);
    KilnRulesPlayer s;
    if (!rules_for(kind, entity, &s) || !(s.flags & KILN_RULES_FLY_ANYWHERE))
        return;
    void* actor = *reinterpret_cast<void**>(rbp + L.fly_actor);
    if (!actor || actor_state_of(actor, kDead) || actor_state_of(actor, kHangGliding)) return;
    ev.allowFly = 1;
    S.fly.fetch_add(1, std::memory_order_relaxed);
}

void fly_guarded(FlyTap::ModifyEvent& ev, unsigned long* code) {
    __try {
        fly_body(ev);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

void hk_fly(FlyTap::ModifyEvent& ev) {
    if ((g_active_rule_kinds.load(std::memory_order_relaxed) & kRuleFly) == 0) return;
    unsigned long code = 0;
    fly_guarded(ev, &code);
}

// ============================================================================================= building zone ===

// Right after `call IsInBuildZone(BuildZoneSystem, cursor position)` in server_cursor_no_prediction: al is the answer,
// r12 the ProgramContext (the program reads the current entity through it right below).
void zone_body(ZoneTap::ModifyEvent& ev) {
    if (ev.inBuildZone != 0) return;  // already near a building zone
    if (!ev.programCtx) return;
    const int kind = world_kind_of(ev.programCtx);
    if (kind != 0) return;  // the server cursor runs in the server world (also a hosting game's)
    const uint32_t entity = current_entity_of(ev.programCtx);
    KilnRulesPlayer s;
    if (!player_rules(entity, &s) || !(s.flags & KILN_RULES_BUILD_OUTSIDE_BASES))
        return;
    ev.inBuildZone = 1;
    S.zone.fetch_add(1, std::memory_order_relaxed);
}

void zone_guarded(ZoneTap::ModifyEvent& ev, unsigned long* code) {
    __try {
        zone_body(ev);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

void hk_zone(ZoneTap::ModifyEvent& ev) {
    if ((g_active_rule_kinds.load(std::memory_order_relaxed) & kRuleZone) == 0) return;
    unsigned long code = 0;
    zone_guarded(ev, &code);
}

// ============================================================================================= gliding =========

// PlayerInputType.Sprint, a held bit of PlayerInput's digital input: this build's number (game_bits.h)
constexpr uint16_t kAbortTrigger = 24;  // ActorInput trigger ExternalAbortAndOverride (the glide was aborted)

uint32_t local_player() {
    if (!g_client) return 0;
    KilnClientState st{};
    st.size = sizeof st;
    return g_client->state(&st) == KILN_OK ? st.local_player : 0;
}

// The rules for a player in one of the parallel each-programs (the glider's, fog_resistance_update). Their context holds
// a per-chunk job copy without the storage pointer, so the world is not told apart (world_kind_of does not work there);
// it need not be: the per-entity rules exist only where a server world runs (a dedicated server, a hosting game: there
// the host's prediction sees the same values as its server world), and a joined client has only the local player's.
bool glide_rules(void* ctx, KilnRulesPlayer* out) {
    const uint32_t entity = current_entity_of(ctx);
    if (entity == 0) return false;
    if (player_rules(entity, out)) return true;
    if (!load(g_local, out)) return false;
    const uint32_t local = local_player();
    if (entity == local) return true;
    static std::atomic<bool> told{false};
    if (local != 0 && !told.exchange(true))
        LOGI("glider or Shroud: entity %u in this game is not the local player %u (its rules are the server's)", entity, local);
    return false;
}

struct GlidePre {
    KilnRulesPlayer rules = kDefault;
    void* ctx = nullptr;
    const uint8_t* input = nullptr;
    // the glider's own pitch is steered (steer.cpp steers): GLIDE_BOOST takes its steering form, and sink 0 does not
    // hold the altitude. Where it is not steered the rules fly as before.
    bool steer = false;
    float v0[3] = {};
    uint16_t trigger = 0;
};

bool glide_pre(uint8_t* it, GlidePre* g) {
    void* ctx = *reinterpret_cast<void**>(it);
    const auto* input = *reinterpret_cast<const uint8_t* const*>(it + L.glide_player_input);
    if (!ctx || !input) return false;  // players only
    if (!glide_rules(ctx, &g->rules)) return false;
    const uint32_t f = g->rules.flags;
    g->steer = kiln_rules_steer::steers(g->rules, input);
    if (!(f & KILN_RULES_GLIDE_BOOST) && (g->rules.glide_sink != 0.0f || g->steer)) return false;
    const auto* v = *reinterpret_cast<const float* const*>(it + L.glide_velocity);
    if (!v) return false;
    std::memcpy(g->v0, v, sizeof g->v0);
    const auto* ai = *reinterpret_cast<const uint8_t* const*>(it + L.glide_input);
    g->trigger = ai ? *reinterpret_cast<const uint16_t*>(ai + L.input_trigger) : 0;
    g->ctx = ctx;
    g->input = input;
    return true;
}

// The guard on every velocity a glider hook writes: finite, and no faster than kMaxKilnSpeed, the boost's own cap
// (`boost`: glide_max_speed with GLIDE_BOOST; above kMaxKilnSpeed only with GLIDE_STRENGTH, since store holds it to
// 120 m/s otherwise) or the game's own speed in this step, whichever is fastest (a dive keeps its speed, Kiln only never
// adds to it). A result that fails is scaled down; one that cannot be (non-finite) is dropped and the game's velocity
// stands.
bool safe_velocity(float* v, const float* game, float boost = 0.0f) {
    if (!finite3(v)) return false;
    const float cap = std::max({kMaxKilnSpeed, std::isfinite(boost) ? std::min(boost, kMaxBoostSpeed) : 0.0f,
                                finite3(game) ? length3(game) : 0.0f});
    const float n = length3(v);
    if (!std::isfinite(n)) return false;
    if (n > cap) {
        const float k = cap / n;
        for (int i = 0; i < 3; ++i) v[i] *= k;
    }
    return finite3(v);
}

void glide_post(uint8_t* it, const GlidePre& g) {
    const auto* ai = *reinterpret_cast<const uint8_t* const*>(it + L.glide_input);
    if (ai && *reinterpret_cast<const uint16_t*>(ai + L.input_trigger) == kAbortTrigger && g.trigger != kAbortTrigger)
        return;  // the game ended the glide in this step
    auto* out = *reinterpret_cast<float* const*>(it + L.glide_velocity);
    const auto* xf = *reinterpret_cast<const uint8_t* const*>(it + L.glide_xform);
    if (!out || !xf) return;
    // work on a copy: the game's velocity is written back only as a finite, bounded result
    float v[3] = {out[0], out[1], out[2]};
    if (!finite3(v) || !finite3(g.v0)) return;  // not ours to repair; never build on it
    int64_t ns_out = 0;
    const auto ns_res = gf::rules::stepDelta::call(g_owner, g.ctx, &ns_out);
    if (ns_res.status == KILN_GF_ERR_FAULTED) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    const int64_t* ns = ns_res.ok() ? static_cast<const int64_t*>(ns_res.value) : nullptr;
    const double dt = ns ? std::min(static_cast<double>(*ns) * 1e-9, 0.25) : 0.0;
    if (!(dt > 0.0)) return;
    const float fwd[3] = {0.0f, 0.0f, 1.0f};
    float F[3] = {};
    const auto rot_res = gf::rules::quatRotate::call(g_owner, F, reinterpret_cast<const float*>(xf + L.xform_rotation), fwd);
    if (!rot_res.ok()) {
        if (rot_res.status == KILN_GF_ERR_FAULTED) S.faults.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    const float len = std::sqrt(F[0] * F[0] + F[1] * F[1] + F[2] * F[2]);
    if (!(len > 0.5f && len < 2.0f)) return;
    for (float& x : F) x /= len;
    if (!finite3(F)) return;

    const KilnRulesPlayer& s = g.rules;
    const uint32_t flags = s.flags;
    const bool steer = g.steer;
    const bool hold = s.glide_sink == 0.0f && !steer;
    float next[3] = {v[0], v[1], v[2]};
    const bool boosted = (flags & KILN_RULES_GLIDE_BOOST) != 0;
    kiln_glide::Step st;
    kiln_glide::Params pr;
    if (boosted) {
        std::memcpy(st.v0, g.v0, sizeof st.v0);
        std::memcpy(st.v, v, sizeof st.v);
        std::memcpy(st.heading, F, sizeof st.heading);
        st.dt = static_cast<float>(dt);
        const uint64_t held = *reinterpret_cast<const uint64_t*>(g.input + L.input_mask + 8);
        st.boost = kiln_rules_bits::held(held, kiln_rules_bits::g_input.sprint);
        pr.thrust = s.glide_thrust;
        pr.max_speed = s.glide_max_speed;
        pr.coast = s.glide_coast;
        pr.climb = s.glide_climb;
        pr.min_speed = s.glide_min_speed;
        pr.dive_thrust = s.glide_dive_thrust;
        pr.dive_max = s.glide_dive_max;
    }
    if (boosted && steer) {
        // steering (glide_steer_math.h): the game's glide follows the real pitch; sprint sets the speed along the nose
        kiln_glide::steer_boost(st, pr, next);
    } else if (boosted) {
        // like a plane (glide_math.h): the path's pitch from the movement stick (S up, W down; PlayerInput's replicated
        // copy of it: the same in the server world and in the player's prediction), ramped from the velocity's pitch;
        // the camera's only where the stick is not known on this build; the energy trade, the thrust while sprint is held
        if (L.input_camera_rot >= 0) {
            const auto view_res = gf::rules::quatRotate::call(g_owner, st.view, reinterpret_cast<const float*>(g.input + L.input_camera_rot), fwd);
            if (view_res.status == KILN_GF_ERR_FAULTED) S.faults.fetch_add(1, std::memory_order_relaxed);
            if (!view_res.ok() || !finite3(st.view))
                st.view[0] = st.view[1] = st.view[2] = 0.0f;
        }
        if (L.stick.stick >= 0) {
            kiln_glide::read_plane_stick(L.stick, it, g.input, ai, st.stick);
            st.has_stick = true;
        }
        pr.lift = s.glide_lift;
        pr.hold_altitude = hold;
        kiln_glide::plane_step(st, pr, next);
    } else if (hold && F[1] > -0.2f && next[1] < 0.0f) {
        // sink 0: hold altitude unless the glider points down (looking down still descends)
        next[1] = 0.0f;
    }
    // the boost's shape over either form: extra speed in a dive, the lowest speed (both 0 unless a rule sets them)
    if (boosted) kiln_glide::shape_step(st, pr, next);
    if (next[0] == v[0] && next[1] == v[1] && next[2] == v[2]) return;
    const float boost_top = boosted ? std::max({s.glide_max_speed, s.glide_min_speed, s.glide_dive_max}) : 0.0f;
    if (!safe_velocity(next, out, boost_top)) return;
    out[0] = next[0];
    out[1] = next[1];
    out[2] = next[2];
    S.glide.fetch_add(1, std::memory_order_relaxed);
}

bool glide_pre_guarded(uint8_t* it, GlidePre* g, unsigned long* code) {
    __try {
        return glide_pre(it, g);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void glide_post_guarded(uint8_t* it, const GlidePre& g, unsigned long* code) {
    __try {
        glide_post(it, g);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
}

struct GlideFrame {
    void* iterator = nullptr;
    uint64_t epoch = 0;
    GlidePre g;
};
constexpr int kGlideDepth = 8;
thread_local GlideFrame t_glide_stack[kGlideDepth];
thread_local int t_glide_depth = 0;

void hk_glide_before(gf::rules::glideStep::BeforeEvent& ev) {
    if ((g_active_rule_kinds.load(std::memory_order_relaxed) & kRuleGlideStep) == 0) return;
    const uint64_t ep = g_glide_arm_epoch.load(std::memory_order_acquire);
    if (t_glide_depth > 0 && t_glide_stack[t_glide_depth - 1].epoch != ep) t_glide_depth = 0;
    if (t_glide_depth >= kGlideDepth) return;
    auto* it = static_cast<uint8_t*>(ev.iterator);
    if (!it) return;
    GlideFrame& f = t_glide_stack[t_glide_depth];
    f = GlideFrame{};
    unsigned long code = 0;
    if (!glide_pre_guarded(it, &f.g, &code)) {
        if (code) S.faults.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    f.iterator = ev.iterator;
    f.epoch = ep;
    ++t_glide_depth;
}

void hk_glide_after(gf::rules::glideStep::AfterEvent& ev) {
    if (t_glide_depth <= 0) return;
    const uint64_t ep = g_glide_arm_epoch.load(std::memory_order_acquire);
    GlideFrame& f = t_glide_stack[t_glide_depth - 1];
    if (f.epoch != ep) {
        t_glide_depth = 0;
        return;
    }
    if (f.iterator != ev.iterator) return;
    --t_glide_depth;
    f.iterator = nullptr;
    if (ev.unwinding()) return;
    unsigned long code = 0;
    glide_post_guarded(static_cast<uint8_t*>(ev.iterator), f.g, &code);
    if (code) S.faults.fetch_add(1, std::memory_order_relaxed);
}

// gravity_apply_velocity_actor, before it reads the step's time: xmm6 = the gravity strength for this actor, rdi the
// ProgramContext, [rbp + (int8)grav.actor] the Actor. Under the game's quadratic drag the steady sink goes with the root
// of gravity, so "x sink" is x sink^2 gravity.
void grav_body(GlideGravTap::ModifyEvent& ev) {
    const uint32_t active = g_active_rule_kinds.load(std::memory_order_relaxed);
    void* actor = *reinterpret_cast<void**>(reinterpret_cast<uintptr_t>(ev.frameBase) + static_cast<int8_t>(L.grav_actor));
    if (!actor) return;
    if (!actor_state_of(actor, kHangGliding)) {  // not gliding: FallSpeed's falling gravity (falls.cpp; off until asked)
        if (active & kRuleFallSpeed) kiln_rules_falls::gravity(ev);
        return;
    }
    if ((active & kRuleGlideSink) == 0) return;
    KilnRulesPlayer s;
    if (!glide_rules(ev.programCtx, &s)) return;
    const float m = s.glide_sink;
    if (!(m >= 0.0f) || m == 1.0f) return;  // NaN and the game's own sink: unchanged
    const float g = ev.gravity * m * m;
    if (!std::isfinite(g) || !std::isfinite(ev.gravity)) return;
    ev.gravity = g;
    S.glide.fetch_add(1, std::memory_order_relaxed);
}

// stamina_depletion_glider, before this step's drain is added: xmm6 = the drain, rdi the ProgramContext.
void stam_body(GlideStamTap::ModifyEvent& ev) {
    if (ev.staminaDrain == 0.0f) return;
    KilnRulesPlayer s;
    if (!glide_rules(ev.programCtx, &s) || !(s.flags & KILN_RULES_GLIDE_UNLIMITED)) return;
    ev.staminaDrain = 0.0f;
    S.glide.fetch_add(1, std::memory_order_relaxed);
}

void hk_grav(GlideGravTap::ModifyEvent& ev) {
    if ((g_active_rule_kinds.load(std::memory_order_relaxed) & (kRuleGlideSink | kRuleFallSpeed)) == 0) return;
    __try {
        grav_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

void hk_stam(GlideStamTap::ModifyEvent& ev) {
    if ((g_active_rule_kinds.load(std::memory_order_relaxed) & kRuleGlideStam) == 0) return;
    __try {
        stam_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

// ============================================================================================= Shroud ==========

// fog_resistance_update, at `movzx ecx, bl` (the fog-type dispatch): bl = EnvironmentSensor.fogType after the safe-zone
// override (0 none, 1 none-temporary, 2 dangerous: -1/s, 3 deadly: -100/s; >= 2 also runs the death check when the
// timer is below 1 after the drain), r15 the ProgramContext, r13w / r12w the value slots of FogResistance's current and
// max (whole seconds), [rsp+fog.attr] the FogResistance component, [rsp+fog.actor] the Actor. Both were marked written
// earlier in the same iteration, so what changes here replicates and saves like the game's own.
//  bl = 1: the recovery branch (+25/s toward max, no death check)   bl = 4: no drain (the death check cannot fire)
void shroud_body(ShroudTap::ModifyEvent& ev) {
    const uint8_t fog = ev.fogType;
    if (fog < 2) return;  // not in the Shroud
    // The player's own game runs this program too, on its predicted copy of the player, and a joined client has only the
    // local player's rules (glide_rules). Without them a timer that is empty on the server (the red ground takes seconds
    // off it directly, a drain this hook does not see) sets the predicted health to 0 in deadly Shroud, while the server
    // keeps the player alive (docs/re/rules.md 5).
    void* ctx = ev.programCtx;
    if (!ctx) return;
    KilnRulesPlayer s;
    if (!glide_rules(ctx, &s)) return;
    const bool freeze = s.flags & KILN_RULES_SHROUD_FREEZE;
    const float floor_frac = s.shroud_floor;
    if (!freeze && !(floor_frac > 0.0f)) return;
    const auto rsp = reinterpret_cast<uintptr_t>(ev.stackPtr);
    const auto* comp = *reinterpret_cast<const uint8_t* const*>(rsp + L.fog_attr);
    if (!comp || !(comp[6] & 1)) return;
    const auto* values = comp + *reinterpret_cast<const uint16_t*>(comp + 4);
    const uint32_t count = comp[7];
    const uint32_t i_cur = ev.curSlot, i_max = ev.maxSlot;
    if (i_cur >= count || i_max >= count) return;
    const int32_t cur = *reinterpret_cast<const int32_t*>(values + i_cur * 4);
    const int32_t max = *reinterpret_cast<const int32_t*>(values + i_max * 4);
    int64_t ns_out = 0;
    const int64_t* ns = nullptr;
    if (!freeze) {
        const auto ns_res = gf::rules::stepDelta::call(g_owner, ctx, &ns_out);
        if (ns_res.status == KILN_GF_ERR_FAULTED) {
            S.faults.fetch_add(1, std::memory_order_relaxed);
            return;
        }
        ns = ns_res.ok() ? static_cast<const int64_t*>(ns_res.value) : nullptr;
    }
    const double dt = ns ? static_cast<double>(*ns) * 1e-9 : 0.0;
    const uint8_t to = shroud_branch(fog, cur, max, floor_frac, freeze, dt);
    if (to == fog) return;
    if (to == 4) {
        // the drain branch would have marked the player "in the Shroud"; keep that (HUD, music, Shroud effects)
        auto* actor = *reinterpret_cast<uint8_t* const*>(rsp + L.fog_actor);
        if (actor) *reinterpret_cast<uint64_t*>(actor + L.fog_state) |= kInFogBit;
    }
    ev.fogType = to;  // publish only after all potentially faulting reads/writes
    S.shroud.fetch_add(1, std::memory_order_relaxed);
}

void shroud_guarded(ShroudTap::ModifyEvent& ev, [[maybe_unused]] unsigned long* code) {
    __try {
        shroud_body(ev);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

void hk_shroud(ShroudTap::ModifyEvent& ev) {
    if ((g_active_rule_kinds.load(std::memory_order_relaxed) & kRuleShroud) == 0) return;
    unsigned long code = 0;
    shroud_guarded(ev, &code);
}

// ============================================================================================= cursor ==========

// The cursor waivers' hook is cursor.cpp's (a mid hook where the game stores the flags, below the function's entry); the
// rules it applies come from here (kiln_rules_bridge::cursor_rules).
bool cursor_rules_of(void* cctx, KilnRulesPlayer* out) {
    void* ctx = *static_cast<void**>(cctx);  // the cursor programs keep their ProgramContext first
    if (!ctx) return false;
    const int kind = world_kind_of(ctx);
    uint32_t entity = 0;
    if (kind == 0) entity = current_entity_of(ctx);
    return rules_for(kind, entity, out);
}

// ============================================================================================= costs ===========

// The update functions of the building programs, by name from the server world's program table (names are the
// programs' identity; their code moves between builds).
std::atomic<uintptr_t> g_build_fns[4];
std::atomic<bool> g_build_fns_ready{false};
constexpr const char* kBuildPrograms[4] = {"player_building_blueprints", "player_building_place_prop",
                                           "player_building_undo", "player_building_dismantle"};

// Return address -> is it one of the building programs (cached: a handful of call sites).
std::mutex g_site_mu;
std::unordered_map<uintptr_t, bool> g_sites;

bool from_building(uintptr_t ret) {
    if (!ret || !g_build_fns_ready.load(std::memory_order_acquire)) return false;
    {
        std::lock_guard lock(g_site_mu);
        if (auto it = g_sites.find(ret); it != g_sites.end()) return it->second;
    }
    const uintptr_t f = kiln::function_start(ret);
    bool hit = false;
    for (auto& b : g_build_fns) hit = hit || (f && f == b.load(std::memory_order_relaxed));
    std::lock_guard lock(g_site_mu);
    g_sites.emplace(ret, hit);
    return hit;
}

// The game's call a payment is for. Building Tools (0.34.0) redirects the building programs' calls of ApplyMaterials to its
// own code (their E8s enter it), which then calls ApplyMaterials, so the caller kiln.hooks recorded is in its DLL and
// from_building said no: BuildCost and BuildRefund did not apply while it ran. Behind such a caller the game's call is
// found on the stack (kiln_call_site.hpp: unwound by unwind data, the exe file's bytes there a direct call of
// ApplyMaterials); 0 when it cannot be (then the payment is not a building program's, as before). One kiln.log line per
// module says which it was.
std::mutex g_foreign_mu;
std::unordered_map<std::string, bool> g_foreign_noted;
void note_foreign_payment(uintptr_t ret, uintptr_t site) {
    char name[128];
    kiln::module_name(ret, name, sizeof name);
    const bool building = site && from_building(site);
    {
        std::lock_guard lock(g_foreign_mu);
        if (g_foreign_noted.size() > 64 || !g_foreign_noted.emplace(std::string(name) + (building ? "|b" : site ? "|g" : "|-"), true).second)
            return;
    }
    const auto base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    if (building)
        LOGI("costs: %s makes the building programs' payments (its code calls ApplyMaterials for the game's call at rva 0x%llx): "
             "BuildCost and BuildRefund apply to them", name, static_cast<unsigned long long>(site - base));
    else if (!site)
        LOGW("costs: a materials payment from %s could not be traced to the game's call behind it: if it is a building action, "
             "Kiln's building cost rules (BuildCost, BuildRefund) do not apply to it", name);
}
std::atomic<const KilnGateFunctionsApi*> g_apply_addr_api{nullptr};
std::atomic<uintptr_t> g_apply_addr{0};
uintptr_t cached_apply_materials_addr() {
    const KilnGateFunctionsApi* api = gf::bound();
    if (!api) return 0;
    if (g_apply_addr_api.load(std::memory_order_acquire) == api)
        return g_apply_addr.load(std::memory_order_relaxed);
    std::lock_guard lock(g_site_mu);
    if (g_apply_addr_api.load(std::memory_order_relaxed) != api) {
        const uintptr_t at = gf::rules::applyMaterials::address(api);
        if (!at) return 0;  // not resolved (yet): asked again next time, never cached as 0
        g_apply_addr.store(at, std::memory_order_relaxed);
        g_apply_addr_api.store(api, std::memory_order_release);
    }
    return g_apply_addr.load(std::memory_order_relaxed);
}
uintptr_t payment_site(uintptr_t ret) {
    const auto* h = g_hooks_v2;
    const bool readable = h && h->header.size >= offsetof(KilnHooksApi, read_original) + sizeof(h->read_original) && h->read_original;
    const uintptr_t site = kiln::game_call_of(ret, cached_apply_materials_addr(), [&](uintptr_t at, void* out, size_t n) {
        return readable && h->read_original(at, out, n) == KILN_OK;
    });
    if (site != ret) note_foreign_payment(ret, site);
    return site;
}

struct Entry {  // one materials-list entry (0x18 bytes); the item at +0x10, the count at +0x14
    uint8_t head[0x10];
    uint32_t item;
    uint32_t count;
};
static_assert(sizeof(Entry) == 0x18);
constexpr uint64_t kMaxEntries = 64;

// Scales the list into `copy`; false when the call is not ours to change.
bool scale(uint8_t* cost, int64_t* list, uint8_t take, uintptr_t ret, Entry* copy, int64_t* out_list, bool* empty) {
    if (!cost || !list || cost[0] != 0) return false;  // mode 0: the server's inventory transaction
    const auto* tx = *reinterpret_cast<uint8_t* const*>(cost + 8);
    if (!tx) return false;
    const uint32_t player = *reinterpret_cast<const uint32_t*>(tx + L.tx_operator);
    KilnRulesPlayer s;
    if (!player_rules(player, &s)) return false;
    const float m = take ? s.build_cost : s.build_refund;
    const bool building = m != 1.0f && from_building(payment_site(ret));
    const auto exact = g_exact_history.load(std::memory_order_acquire);
    if (!kiln::rules::scale_materials(m, building, building && exact && exact(list))) return false;
    const auto* src = reinterpret_cast<const Entry*>(list[0]);
    const uint64_t n = static_cast<uint64_t>(list[1]);
    if (!src || n > kMaxEntries) return false;
    uint64_t k = 0;
    bool any_clamped = false;
    for (uint64_t i = 0; i < n; ++i) {
        bool entry_clamped = false;
        const uint32_t scaled_count = kiln::rules::scale_material_count(src[i].count, m, &entry_clamped);
        any_clamped |= entry_clamped;
        if (scaled_count == 0) continue;
        copy[k] = src[i];
        copy[k].count = scaled_count;
        ++k;
    }
    if (any_clamped) {
        static std::atomic<bool> warned{false};
        if (!warned.exchange(true, std::memory_order_relaxed))
            LOGW("costs: extreme %s multiplier (%g) clamped a material entry to %u so counts stay positive",
                 take ? "buildCost" : "buildRefund", static_cast<double>(m), kiln::rules::kMaxMaterialCount);
    }
    out_list[0] = reinterpret_cast<int64_t>(copy);
    out_list[1] = static_cast<int64_t>(k);
    *empty = k == 0;
    (take ? S.costs : S.refunds).fetch_add(1, std::memory_order_relaxed);
    return true;
}

bool scale_guarded(uint8_t* cost, int64_t* list, uint8_t take, uintptr_t ret, Entry* copy, int64_t* out_list,
                   bool* empty, unsigned long* code) {
    __try {
        return scale(cost, list, take, ret, copy, out_list, empty);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct ApplyFrame {
    Entry copy[kMaxEntries];
    int64_t scaled[2];
    void* ctx = nullptr;
    void* orig_list = nullptr;
    uint64_t epoch = 0;
};
constexpr int kApplyDepth = 8;
thread_local ApplyFrame t_apply_stack[kApplyDepth];
thread_local int t_apply_depth = 0;

void hk_apply_before(gf::rules::applyMaterials::BeforeEvent& ev) {
    if ((g_active_rule_kinds.load(std::memory_order_relaxed) & kRuleCosts) == 0) return;
    const uint64_t ep = g_apply_arm_epoch.load(std::memory_order_acquire);
    if (t_apply_depth > 0 && t_apply_stack[t_apply_depth - 1].epoch != ep) t_apply_depth = 0;
    if (t_apply_depth >= kApplyDepth) return;
    ApplyFrame& f = t_apply_stack[t_apply_depth];
    f.scaled[0] = 0;
    f.scaled[1] = 0;
    bool empty = false;
    unsigned long code = 0;
    if (!scale_guarded(static_cast<uint8_t*>(ev.ctx), static_cast<int64_t*>(ev.list), ev.take, ev.caller(), f.copy, f.scaled,
                       &empty, &code)) {
        if (code) S.faults.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (empty) {
        ev.cancel(true);  // nothing left to take or give
        return;
    }
    f.ctx = ev.ctx;
    f.orig_list = ev.list;
    f.epoch = ep;
    ++t_apply_depth;
    ev.list = f.scaled;
}

void hk_apply_after(gf::rules::applyMaterials::AfterEvent& ev) {
    if (t_apply_depth <= 0) return;
    const uint64_t ep = g_apply_arm_epoch.load(std::memory_order_acquire);
    ApplyFrame& top = t_apply_stack[t_apply_depth - 1];
    if (top.epoch != ep) {
        t_apply_depth = 0;
        return;
    }
    if (ev.list != top.scaled && !(ev.ctx == top.ctx && ev.list != top.orig_list)) return;
    --t_apply_depth;
    top.ctx = nullptr;
    top.orig_list = nullptr;
}

// The chest upgrade: free for an operator whose building is free (BuildCost 0). Returning 0 is the payment's "paid";
// nothing goes into the transaction. Every other payment runs as the game made it.
bool upgrade_free_guarded(void* tx, uint32_t owner, uintptr_t ret, unsigned long* code) {
    __try {
        if (!tx || L.tx_operator <= 0) return false;
        const auto actor = *reinterpret_cast<const uint32_t*>(static_cast<const uint8_t*>(tx) + L.tx_operator);
        return storage_payment_free(ret, g_upgrade_ret, actor, owner);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// kiln-items.dll's craft payment (kiln.stations, GitHub #68): set once at the first world, read by every payment.
using CraftPayFn = int (*)(void*, void*, uint32_t, uint32_t, void*, uintptr_t, uint32_t*);
std::atomic<CraftPayFn> g_craft_pay{nullptr};
using CraftPreviewFn = uint32_t (*)(void*, void*, uint32_t, uint32_t, void*, uintptr_t, uint32_t);
std::atomic<CraftPreviewFn> g_craft_preview{nullptr};

void hk_pay_before(gf::rules::inventoryPay::BeforeEvent& ev) {
    const uintptr_t ret = ev.caller();  // the game's call site, read before the original
    if (ret == g_upgrade_ret && g_upgrade_ret) {
        unsigned long code = 0;
        if (upgrade_free_guarded(ev.tx, ev.owner, ret, &code)) {
            S.costs.fetch_add(1, std::memory_order_relaxed);
            ev.cancel(0);
            return;
        }
        if (code) S.faults.fetch_add(1, std::memory_order_relaxed);
    }
    // creative.cpp: the recipe function's payment for an operator with FREE_CRAFTING (its own return-address test)
    if (kiln_rules_creative::pay_free(ret, ev.tx, ev.owner)) {
        ev.cancel(0);
        return;
    }
    // kiln.stations: opted-in station outputs, last, on the recipe function's payment only (GitHub #68). Absent when
    // kiln-items.dll is not loaded (looked up once, at the first world: arm_payments). A handled call does not run the
    // game's payment again: a detour another loader put on InventoryPay before Kiln's does not run for that call.
    uint32_t crafted = 0;
    if (const CraftPayFn craft_pay = g_craft_pay.load(std::memory_order_acquire);
        craft_pay && craft_pay(ev.tx, ev.costs, ev.owner, ev.multiplier, ev.extra, ret, &crafted)) {
        ev.cancel(crafted);
    }
}

void hk_pay_after(gf::rules::inventoryPay::AfterEvent& ev) {
    if (ev.cancelled()) return;
    if (const auto preview = g_craft_preview.load(std::memory_order_acquire))
        ev.set_result(preview(ev.tx, ev.costs, ev.owner, ev.multiplier, ev.extra, ev.caller(), ev.result()));
}

// Check the resolved return address really follows a direct call to this payment. A stale symbol may only turn
// storage upgrades off, and must never turn a different payment into a free one.
bool upgrade_call_valid(uintptr_t ret, uintptr_t pay) {
    __try {
        if (!ret || !pay) return false;
        const auto* p = reinterpret_cast<const uint8_t*>(ret);
        int32_t rel = 0;
        std::memcpy(&rel, p - 4, 4);
        return p[-5] == 0xe8 && ret + rel == pay && p[0] == 0x85 && p[1] == 0xc0;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

// ============================================================================================= mining ==========

// Priority on gameplay.terraformImpact: inside tuning.cpp (200) so kiln.rules sees the scaled copy, and outside
// kiln.gameplay's zone check (0).
constexpr int32_t kTerraformPriority = 100;
struct DiggerFrame {
    uint32_t prev = 0;
    void* out = nullptr;
    void* args = nullptr;
    uint64_t epoch = 0;
};
constexpr int kDiggerDepth = 8;
// The digger is the native's root argument only: a player's own tool (pickaxe, rake, brushes). A call without one (an
// explosion, a player's thrown TNT whose crater names the thrower in its ImpactHierarchy, an enemy's terrain damage, Kiln's
// Terrain.Damage / Explosions.Explode) has digger 0, so DigDamage and MineAnyMaterial never touch it: an explosion's
// strength is its own (docs/kiln/services/rules.md "Tool tuning"). kiln.gameplay resolves such a call's owner for its
// zones (terra_owner.h), not for the player's rules.
thread_local uint32_t t_digger = 0;  // the player whose terraforming runs on this thread
thread_local DiggerFrame t_digger_stack[kDiggerDepth];
thread_local int t_digger_depth = 0;
thread_local uint64_t t_digger_epoch = 0;

uint32_t terraform_player(void** args, int64_t* ctx) {
    const uint32_t* handles = *reinterpret_cast<uint32_t* const*>(args);
    const auto table = static_cast<uintptr_t>(ctx[0]);
    const auto base = *reinterpret_cast<const uintptr_t*>(reinterpret_cast<const uint8_t*>(ctx) + L.arg_base);
    const uint32_t h = handles[0];
    if (!h) return 0;
    const uint16_t off =
        *reinterpret_cast<const uint16_t*>(table + static_cast<uintptr_t>(L.arg_offset) + (h & 0xFFFFu) * L.arg_stride);
    uint32_t player = 0;
    std::memcpy(&player, reinterpret_cast<const void*>(base + off), 4);
    return player;
}

uint32_t terraform_player_guarded(void** args, int64_t* ctx, unsigned long* code) {
    __try {
        return terraform_player(args, ctx);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

void hk_terraform_before(gf::gameplay::terraformImpact::BeforeEvent& ev) {
    if ((g_active_rule_kinds.load(std::memory_order_relaxed) & kRuleDig) == 0) return;
    const uint64_t ep = g_digger_arm_epoch.load(std::memory_order_acquire);
    if ((t_digger_depth > 0 && t_digger_stack[t_digger_depth - 1].epoch != ep) ||
        (t_digger != 0 && t_digger_epoch != ep)) {
        t_digger_depth = 0;
        t_digger = 0;
        t_digger_epoch = 0;
    }
    unsigned long code = 0;
    const uint32_t p = ev.args && ev.ctx
        ? terraform_player_guarded(static_cast<void**>(ev.args), static_cast<int64_t*>(ev.ctx), &code)
        : 0;
    if (code) S.faults.fetch_add(1, std::memory_order_relaxed);
    if (t_digger_depth >= kDiggerDepth) return;
    t_digger_stack[t_digger_depth++] = DiggerFrame{t_digger, ev.resultOut, ev.args, ep};
    t_digger = p;
    t_digger_epoch = ep;
}

void hk_terraform_after(gf::gameplay::terraformImpact::AfterEvent& ev) {
    if (t_digger_depth <= 0) return;
    const uint64_t ep = g_digger_arm_epoch.load(std::memory_order_acquire);
    const DiggerFrame& top = t_digger_stack[t_digger_depth - 1];
    if (top.epoch != ep) {
        t_digger_depth = 0;
        t_digger = 0;
        t_digger_epoch = 0;
        return;
    }
    if (top.out != ev.resultOut || top.args != ev.args) return;
    --t_digger_depth;
    t_digger = top.prev;
    if (t_digger_depth == 0) t_digger_epoch = 0;
}

struct DamageCall {
    uint8_t* out;
    void* settings;
    void* setup;
    uint8_t cls;
};
thread_local bool t_in_mine_any = false;
uint8_t* ask_damage(void* c, uint8_t hardness) {  // the chain below this link, as RawHook::call: never the entry again
    const auto* a = static_cast<const DamageCall*>(c);
    const auto res = gf::rules::terrainDamage::call_downstream(g_owner, 0, a->out, a->settings, a->setup, hardness, a->cls);
    if (res.status == KILN_GF_ERR_FAULTED) S.faults.fetch_add(1, std::memory_order_relaxed);
    return res.ok() ? static_cast<uint8_t*>(res.value) : nullptr;
}

void hk_damage_after(gf::rules::terrainDamage::AfterEvent& ev) {
    // rules.terrainDamage has no cancel mode; an OVERRIDE's result is scaled as the raw hook's was
    if (t_in_mine_any || ev.unwinding() || (g_active_rule_kinds.load(std::memory_order_relaxed) & kRuleDig) == 0)
        return;
    const uint64_t ep = g_digger_arm_epoch.load(std::memory_order_acquire);
    if (t_digger_epoch != ep) {
        t_digger_depth = 0;
        t_digger = 0;
        t_digger_epoch = 0;
        return;
    }
    auto* r = static_cast<uint8_t*>(ev.result());
    const uint32_t p = t_digger;
    if (!p || !r) return;
    KilnRulesPlayer s;
    if (!player_rules(p, &s)) return;
    // MINE_ANY: a material the game refused for its hardness, or that the tool deals no damage, is asked again with the
    // softer categories (tuning.cpp)
    if (s.flags & KILN_RULES_MINE_ANY) {
        DamageCall call{static_cast<uint8_t*>(ev.resultOut), ev.settings, ev.setup, ev.materialClass};
        struct MineAnyGuard {
            bool prev;
            MineAnyGuard() : prev(t_in_mine_any) { t_in_mine_any = true; }
            ~MineAnyGuard() { t_in_mine_any = prev; }
        } guard;
        r = kiln_rules_tuning::mine_any(r, ev.hardness, &ask_damage, &call);
        ev.set_result(r);
        if (!r) return;
    }
    float d = 0.0f;
    const float m = s.dig_damage;
    // only a computed, non-zero damage changes (zero damage and "unbreakable" stay so)
    if (m != 1.0f && kiln_tool_tuning::dealt(r, &d) && d > 0.0f) {
        bool clamped = false;
        d = kiln::rules::scale_terrain_damage(d, m, &clamped);
#ifndef KILN_RULES_HOST_TEST
        if (clamped) {
            static std::atomic<bool> warned{false};
            if (!warned.exchange(true, std::memory_order_relaxed))
                LOGW("mining: extreme digDamage multiplier (%g) clamped terrain damage to %g to avoid float overflow",
                     static_cast<double>(m), static_cast<double>(d));
        }
#endif
        std::memcpy(r + 8, &d, 4);
        S.digs.fetch_add(1, std::memory_order_relaxed);
    }
}

// ============================================================================================= client guards ===
// The game client only (docs/re/client.md, "The camera, health-bar line of sight, and a frozen client").
//  - rules.healthbar_guard: fill_ui_healthbar casts a voxel line of sight from ClientPlayerInput's camera to every
//    health bar within 150 m of the local player, with no bound on its length. A camera 2^31 m below the world (a
//    float the game turned into fixed point out of range) made each ray walk ~1.5e9 cells: 18 s per step. A ray longer
//    than kMaxRay, or a non-finite one, is made zero-length (the game's test returns at once: "nothing in the way").
//  - rules.camera_check: read only. Where the client writes ClientPlayerInput.camera from its camera object, a camera
//    outside the world (or not finite, or far from the player for a while) is logged once per session with the camera
//    object's fields and the recent frame times, so the next occurrence names the source.

constexpr double kFarFromPlayer = 1000.0;     // m
constexpr int kFarFrames = 120;               // a camera far from the player (inside the world) must stay so this long
constexpr uint64_t kPlayerFreshMs = 3000;      // a player position older than this is not compared
constexpr uint64_t kGuardStatsMs = 30000;      // at most one "more rays" line per this long
constexpr double kFixed = 1.0 / 4294967296.0;  // 32.32 fixed point -> m

const KilnWorldApi* g_world_api = nullptr;

// The local player's position as last seen: fill_ui_healthbar's own copy (client side) or the server world's (a host).
PlayerSample g_player_sample;
constexpr const char* kPlayerSrc[] = {"unknown", "the health-bar program", "the server world"};

// Which client guards are installed (not in KilnRulesStatus.hooks: the rules ABI is unchanged).
constexpr uint32_t kGuardRays = 0x1u, kGuardCamera = 0x2u;
uint32_t g_client_guards = 0;

std::atomic<uint64_t> g_rays_guarded{0}, g_rays_reported{0}, g_rays_report_ms{0};  // a camera outside the world
std::atomic<uint64_t> g_rays_long{0};  // inside the world, over kMaxRay (a flight far from the character)
std::atomic<bool> g_ray_long_told{false};
// once per session each: a camera outside the world (or not finite), and one far from the player (which a slow camera
// after a respawn could also be: kept apart so it never hides the first)
std::atomic<bool> g_ray_told{false}, g_cam_told{false}, g_cam_far_told{false};
std::atomic<uint32_t> g_client_gen{0};  // client sessions: the camera check resets its own state when this changes

void note_player(const double* p, int src) { g_player_sample.note(p, src, GetTickCount64()); }

// The last player position, its source and age; false when there is none (`*busy`: a writer held it, see read).
bool last_player(double* p, int* src, uint64_t* age_ms, bool* busy = nullptr) {
    return g_player_sample.read(p, src, age_ms, GetTickCount64(), busy);
}

double dist3(const double* a, const double* b) {
    const double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
    return std::sqrt(dx * dx + dy * dy + dz * dz);
}

// A new client session starts with the guards' "log once" re-armed.
void client_session_reset() {
    g_rays_guarded.store(0);
    g_rays_reported.store(0);
    g_rays_report_ms.store(0);
    g_rays_long.store(0);
    g_ray_long_told.store(false);
    g_ray_told.store(false);
    g_cam_told.store(false);
    g_cam_far_told.store(false);
    g_player_sample.reset();
    g_client_gen.fetch_add(1);
}

// fill_ui_healthbar, at `call LineOfSight(result, start, end, query)`: rdx = the start (the camera, float3), r8 = the
// end (the entity + 1.5 m); the local player's position in xmm14 (x), xmm15 (y) and [rbp + hb.player_z] (z).
void ray_body(const RayTap::Event& ev) {
    auto* from = static_cast<float*>(ev.rayStart);
    auto* to = static_cast<float*>(ev.rayEnd);
    if (!from || !to) return;
    const double player[3] = {ev.playerX, ev.playerY,
                              *reinterpret_cast<const float*>(reinterpret_cast<uintptr_t>(ev.frameBase) + L.hb_player_z)};
    note_player(player, 1);
    const float before[6] = {from[0], from[1], from[2], to[0], to[1], to[2]};
    if (!guard_ray(from, to, player)) return;
    const double dx = double(before[3]) - before[0], dy = double(before[4]) - before[1], dz = double(before[5]) - before[2];
    const double len2 = dx * dx + dy * dy + dz * dz;
    // A camera inside the world but over 1 km away is a building flight far from the character (FlyAnywhere leaves
    // the character behind): its rays are cut too (nothing to see that far), but that is no broken camera.
    const double cam[3] = {before[0], before[1], before[2]};
    const double end[3] = {before[3], before[4], before[5]};
    if (in_world(cam) && in_world(end)) {
        g_rays_long.fetch_add(1, std::memory_order_relaxed);
        if (!g_ray_long_told.exchange(true))
            LOGI("client guard: a health bar's line of sight from the camera (%.0f, %.0f, %.0f) is %.0f m long (a flight far "
                 "from the character at (%.0f, %.0f, %.0f)?); rays over %.0f m are made zero-length",
                 cam[0], cam[1], cam[2], std::sqrt(static_cast<double>(len2)), player[0], player[1], player[2], kMaxRay);
        return;
    }
    const uint64_t n = g_rays_guarded.fetch_add(1, std::memory_order_relaxed) + 1;
    if (!g_ray_told.exchange(true)) {
        LOGW("client guard: the health bars' line of sight ran from the camera (%.2f, %.2f, %.2f) to (%.2f, %.2f, %.2f), "
             "%.0f m, outside the world or not finite; made it zero-length so the game keeps running. The local player is "
             "at (%.2f, %.2f, %.2f): the game's camera is broken (save and leave the world; docs/re/client.md). Further "
             "rays are counted.",
             before[0], before[1], before[2], before[3], before[4], before[5], std::sqrt(static_cast<double>(len2)),
             player[0], player[1], player[2]);
        g_rays_reported.store(n);
        g_rays_report_ms.store(GetTickCount64());
        return;
    }
    const uint64_t now = GetTickCount64();
    uint64_t last = g_rays_report_ms.load(std::memory_order_relaxed);
    if (now - last >= kGuardStatsMs && g_rays_report_ms.compare_exchange_strong(last, now)) {
        const uint64_t was = g_rays_reported.exchange(n);
        LOGW("client guard: %llu more health-bar ray(s) made zero-length (%llu this session); the camera is at (%.2f, %.2f, %.2f)",
             static_cast<unsigned long long>(n - was), static_cast<unsigned long long>(n), before[0], before[1], before[2]);
    }
}

void hk_ray(const RayTap::Event& ev) {
    __try {
        ray_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

// Frame times between two camera writes (the client's frame), newest last; one thread (the client's main loop).
constexpr int kFrames = 64;
double g_frame_ms[kFrames];
uint64_t g_frames = 0;
LARGE_INTEGER g_qpf{}, g_last_frame{};
double g_session_max_ms = 0;
uint64_t g_session_max_at = 0;  // GetTickCount64
int g_far_frames = 0;
bool g_cam_armed = false;       // the camera was near the player once this session (a loading camera is not compared)
uint32_t g_cam_gen = 0;

void frame_tick() {
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    if (!g_qpf.QuadPart) QueryPerformanceFrequency(&g_qpf);
    if (g_last_frame.QuadPart && g_qpf.QuadPart) {
        const double ms = static_cast<double>(now.QuadPart - g_last_frame.QuadPart) * 1000.0 / static_cast<double>(g_qpf.QuadPart);
        g_frame_ms[g_frames++ % kFrames] = ms;
        if (ms > g_session_max_ms) {
            g_session_max_ms = ms;
            g_session_max_at = GetTickCount64();
        }
    }
    g_last_frame = now;
}

double fixed_m(int64_t v) { return static_cast<double>(v) * kFixed; }

// After the client wrote ClientPlayerInput.camera: r14 = the local player's ClientPlayerInput, rbp = the client game
// (its camera object at [rbp + cam.obj]). Read only.
void camera_body(const CamTap::Event& ev) {
    if (const uint32_t gen = g_client_gen.load(std::memory_order_relaxed); gen != g_cam_gen) {
        g_cam_gen = gen;
        g_frames = 0;
        g_last_frame.QuadPart = 0;
        g_session_max_ms = 0;
        g_session_max_at = 0;
        g_far_frames = 0;
        g_cam_armed = false;
    }
    frame_tick();
    if (g_cam_told.load(std::memory_order_relaxed) && g_cam_far_told.load(std::memory_order_relaxed)) return;
    const auto* cam = *reinterpret_cast<const uint8_t* const*>(reinterpret_cast<uintptr_t>(ev.frameBase) + L.cam_obj);
    const auto* cpi = static_cast<const uint8_t*>(ev.playerInput);
    if (!cam || !cpi) return;  // no camera object: the game wrote nothing this frame
    const auto* camera = cpi + L.cpi_camera;  // keen::ecs::ClientCamera: WorldPosition, Quaternion, distance, fovY, aspect, near, far
    const int64_t* raw = reinterpret_cast<const int64_t*>(camera);
    const double pos[3] = {fixed_m(raw[0]), fixed_m(raw[1]), fixed_m(raw[2])};
    const float* f = reinterpret_cast<const float*>(camera + 24);  // orientation x y z w, distance, fovY, aspect, near, far
    bool floats_ok = true;
    for (int i = 0; i < 9; ++i) floats_ok = floats_ok && std::isfinite(f[i]);
    double player[3] = {};
    int src = 0;
    uint64_t age = 0;
    bool busy = false;  // the sample was being written for every try: this frame says nothing about the distance
    const bool have_player = last_player(player, &src, &age, &busy) && age <= kPlayerFreshMs;
    const double away = have_player ? dist3(pos, player) : 0.0;  // ("far" is a windows.h macro)
    const char* why = nullptr;
    char because[96];
    if (have_player && away < 200.0) g_cam_armed = true;
    if (!in_world(pos) || !floats_ok) {
        if (g_cam_told.exchange(true)) return;
        why = !in_world(pos) ? "outside the world" : "its orientation or lens is not finite";
    } else if (g_cam_armed && have_player && away > kFarFromPlayer) {
        if (++g_far_frames < kFarFrames) return;  // far for a moment (a teleport): only a camera that stays there
        if (g_cam_far_told.exchange(true)) return;
        std::snprintf(because, sizeof because, "%.0f m from the player for %d frames", away, g_far_frames);
        why = because;
    } else {
        if (!busy) g_far_frames = 0;
        return;
    }
    // recent frame times, newest first
    char frames[200];
    int k = 0;
    double max64 = 0;
    const uint64_t have = std::min<uint64_t>(g_frames, kFrames);
    for (uint64_t i = 0; i < have; ++i) max64 = std::max(max64, g_frame_ms[(g_frames - 1 - i) % kFrames]);
    for (uint64_t i = 0; i < std::min<uint64_t>(have, 10) && k < static_cast<int>(sizeof frames) - 12; ++i)
        k += std::snprintf(frames + k, sizeof frames - k, "%s%.1f", i ? " " : "", g_frame_ms[(g_frames - 1 - i) % kFrames]);
    if (k == 0) std::snprintf(frames, sizeof frames, "none yet");
    // outside the world or not finite: the broken camera (W); far from the player inside the world: a building flight
    // explains that too (I), with the same details
    const int level = why == because ? KILN_LOG_INFO : KILN_LOG_WARN;
    logf(level, "client camera check: ClientPlayerInput's camera is at (%.3f, %.3f, %.3f) m [y raw 0x%016llx], %s; player %s "
         "(%.2f, %.2f, %.2f) from %s, %llu ms ago; orientation (%g, %g, %g, %g), distance %g, fovY %g, aspect %g, near %g, "
         "far %g; frame ms newest first: %s; max %.1f over the last %llu frames, session max %.1f (%llu s ago)",
         pos[0], pos[1], pos[2], static_cast<unsigned long long>(raw[1]), why, have_player ? "at" : "last seen at",
         player[0], player[1], player[2], kPlayerSrc[src < 0 || src > 2 ? 0 : src], static_cast<unsigned long long>(age),
         f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], frames, max64, static_cast<unsigned long long>(have),
         g_session_max_ms, static_cast<unsigned long long>(g_session_max_at ? (GetTickCount64() - g_session_max_at) / 1000 : 0));
    // the camera object's fields (offsets of client 26430625; read only)
    const int64_t* target = reinterpret_cast<const int64_t*>(cam + 0x50);
    const float* tf = reinterpret_cast<const float*>(cam + 0x68);
    const int64_t* pivot = reinterpret_cast<const int64_t*>(cam + L.cam_pivot);
    logf(level, "client camera check: camera object %p: +0x50 target (%.3f, %.3f, %.3f) m [raw 0x%016llx 0x%016llx 0x%016llx], "
         "+0x68 %g, +0x6c %g; +0x%llx pivot (%.3f, %.3f, %.3f) m [raw 0x%016llx 0x%016llx 0x%016llx]; +0x217c %g",
         static_cast<const void*>(cam), fixed_m(target[0]), fixed_m(target[1]), fixed_m(target[2]),
         static_cast<unsigned long long>(target[0]), static_cast<unsigned long long>(target[1]),
         static_cast<unsigned long long>(target[2]), tf[0], tf[1], static_cast<unsigned long long>(L.cam_pivot),
         fixed_m(pivot[0]), fixed_m(pivot[1]), fixed_m(pivot[2]), static_cast<unsigned long long>(pivot[0]),
         static_cast<unsigned long long>(pivot[1]), static_cast<unsigned long long>(pivot[2]),
         *reinterpret_cast<const float*>(cam + 0x217c));
    // +pivot+0x18 .. +pivot+0x74 as floats: offset (+0x148c), +0x1498.., distance (+0x14a4), quaternions (+0x14b0/c0/d0)
    char fl[400];
    k = 0;
    for (int i = 0; i < 24 && k < static_cast<int>(sizeof fl) - 16; ++i)
        k += std::snprintf(fl + k, sizeof fl - k, "%s%g", i ? " " : "",
                           *reinterpret_cast<const float*>(cam + L.cam_pivot + 0x18 + 4 * i));
    logf(level, "client camera check: camera object +0x%llx..+0x%llx (floats): %s",
         static_cast<unsigned long long>(L.cam_pivot + 0x18), static_cast<unsigned long long>(L.cam_pivot + 0x74), fl);
}

void hk_cam(const CamTap::Event& ev) {
    __try {
        camera_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

// A host: the server world's position of the local player, from the server tick (kiln.world reads there only).
void refresh_player_from_server() {
    if (!g_client || !g_client_guards) return;
    if (!g_world_api) {
        const auto* w = static_cast<const KilnWorldApi*>(
            g_api->service(KilnStr{KILN_WORLD_SERVICE, sizeof(KILN_WORLD_SERVICE) - 1}, KILN_WORLD_VERSION));
        if (!w || w->header.size < offsetof(KilnWorldApi, position) + sizeof(void*)) return;
        g_world_api = w;
    }
    const uint32_t local = local_player();
    if (!local) return;
    KilnVec3 p{};
    if (g_world_api->position(local, &p) != KILN_OK) return;
    const double v[3] = {p.x, p.y, p.z};
    note_player(v, 2);
}

// ============================================================================================= world ===========

bool read_program_table(uintptr_t world, uintptr_t out[4], unsigned long* code) {
    __try {
        const uint16_t count = *reinterpret_cast<const uint16_t*>(world + L.programs_count);
        for (uint32_t i = 0; i < count && i < 4096; ++i) {
            const uintptr_t e = world + static_cast<uintptr_t>(L.programs_table) + i * static_cast<uintptr_t>(L.programs_stride);
            const char* name = *reinterpret_cast<const char* const*>(e + 0x10);
            const uint64_t len = *reinterpret_cast<const uint64_t*>(e + 0x18);
            if (!name || len == 0 || len > 128) continue;
            for (int k = 0; k < 4; ++k)
                if (len == std::strlen(kBuildPrograms[k]) && std::memcmp(name, kBuildPrograms[k], len) == 0)
                    out[k] = *reinterpret_cast<const uintptr_t*>(e + 0x28);
        }
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void resolve_build_programs() {
    if (g_build_fns_ready.load() || !(g_hooks & KILN_RULES_HOOK_COSTS)) return;
    const uintptr_t world = g_api->server_world();
    if (!world) return;
    uintptr_t f[4] = {};
    unsigned long code = 0;
    if (!read_program_table(world, f, &code)) {
        LOGE("reading the program table faulted (0x%08lx); building costs stay the game's", code);
        g_hooks &= ~KILN_RULES_HOOK_COSTS;
        return;
    }
    int found = 0;
    for (int k = 0; k < 4; ++k) {
        g_build_fns[k].store(f[k]);
        found += f[k] != 0;
    }
    if (found == 0) return;  // the table is not filled yet
    g_build_fns_ready.store(true, std::memory_order_release);
    HMODULE exe = GetModuleHandleW(nullptr);
    const auto base = reinterpret_cast<uintptr_t>(exe);
    LOGI("building programs: blueprints +0x%llx, place_prop +0x%llx, undo +0x%llx, dismantle +0x%llx",
         static_cast<unsigned long long>(f[0] ? f[0] - base : 0), static_cast<unsigned long long>(f[1] ? f[1] - base : 0),
         static_cast<unsigned long long>(f[2] ? f[2] - base : 0), static_cast<unsigned long long>(f[3] ? f[3] - base : 0));
}

// NoGlider's and FallSpeed's late hooks (falls.cpp): placed on the tick after the first world on which a rule set carries
// the rule. Run by the server world's tick, and by a joined game's client world tick (no server world steps there, and its
// prediction needs the hooks for the rules the server sent).
void place_falls() {
    if (const uint32_t failed = kiln_rules_falls::tick()) {
        g_hooks &= ~failed;
        const char* what = failed == KILN_RULES_HOOK_NO_GLIDER ? "no glider (hook failed)"
                           : failed == KILN_RULES_HOOK_FALL_SPEED ? "fall speed (hook failed)"
                                                                  : "no glider, fall speed (hooks failed)";
        std::lock_guard lock(g_detail_mu);
        g_detail = g_detail == "every hook installed" ? std::string("off on this build: ") + what : g_detail + ", " + what;
    }
}

// AirJumps' hooks (air.cpp): in while a rule set has it, on the same ticks as the falls'
void place_air() {
    if (kiln_rules_air::tick() < 0) {
        g_hooks2 &= ~KILN_RULES_HOOK2_AIR_JUMPS;
        std::lock_guard lock(g_detail_mu);
        g_detail = g_detail == "every hook installed" ? "off on this build: jumps in the air (hook failed)"
                                                      : g_detail + ", jumps in the air (hook failed)";
    }
}

// UpdraftsPerFlight's hooks (updraft.cpp), the same way
void place_updraft() {
    if (kiln_rules_updraft::tick() < 0) {
        g_hooks2 &= ~KILN_RULES_HOOK2_UPDRAFTS;
        std::lock_guard lock(g_detail_mu);
        g_detail = g_detail == "every hook installed" ? "off on this build: updrafts per flight (hook failed)"
                                                      : g_detail + ", updrafts per flight (hook failed)";
    }
}

// NoLandingRoll's hooks (roll.cpp), the same way
void place_roll() {
    if (kiln_rules_roll::tick() < 0) {
        g_hooks2 &= ~KILN_RULES_HOOK2_LANDING_ROLL;
        std::lock_guard lock(g_detail_mu);
        g_detail = g_detail == "every hook installed" ? "off on this build: no landing roll (hook failed)"
                                                      : g_detail + ", no landing roll (hook failed)";
    }
}

// GlideTurn's turn factors and held-forward dive (glide_input.cpp), the same way
void place_glide_input() {
    if (kiln_rules_glide_input::tick() < 0) {
        g_hooks2 &= ~kiln_rules_glide_input::lost();
        std::lock_guard lock(g_detail_mu);
        g_detail = g_detail == "every hook installed" ? "off on this build: the glider's turn or held dive (hook failed)"
                                                      : g_detail + ", the glider's turn or held dive (hook failed)";
    }
}

// GlideSteer's hook (steer.cpp), the same way
void place_steer() {
    if (kiln_rules_steer::tick() < 0) {
        g_hooks &= ~KILN_RULES_HOOK_GLIDE_STEER;
        std::lock_guard lock(g_detail_mu);
        g_detail = g_detail == "every hook installed" ? "off on this build: glider steering (hook failed)"
                                                      : g_detail + ", glider steering (hook failed)";
    }
}

// Every hook that waits for a rule set: one list for the server world's tick and a joined game's, whose prediction needs
// each of them as well.
void place_late_hooks() {
    place_steer();
    place_falls();
    place_air();
    place_updraft();
    place_roll();
    place_glide_input();
}

kiln_rules_store::HookWatch g_hook_watch;  // tick thread (and boot)
void drop_lost_hooks();

void KILN_CALL on_pre(const KilnTickInfo* t, void*) {
    place_late_hooks();
    drop_lost_hooks();
    kiln_rules_flight::refresh();
    kiln_rules_noclip::tick();
    resolve_build_programs();
    if (g_client_guards && t && t->step % 30 == 0) refresh_player_from_server();
}

// since 0.2.0-dev.32.16: a joined game's client world tick (a hosting game's server world tick runs on_pre instead)
void KILN_CALL on_client_pre(const KilnTickInfo*, void*) {
    KilnSessionInfo session{};
    session.size = sizeof session;
    if (g_api->session && g_api->session(&session) == KILN_OK && session.state == KILN_SESSION_REMOTE) place_late_hooks();
}

kiln_rules_store::Store g_store;
// Writer-only lock serializing g_store mutations with hook-slot publication (never touched by hot-path hook reads or t_get).
std::mutex g_publish_mu;

bool publish_hook_snapshot_nosync(KilnEntity entity, const KilnRulesPlayer& snap, bool* out_ok = nullptr) {
    if (entity == 0) {
        if (out_ok) *out_ok = false;
        return false;
    }
    const bool clearing = is_default(snap);
    const KilnRulesPlayer* r = clearing ? nullptr : &snap;
    if (entity <= kMaxPlayer) {
        if (out_ok) *out_ok = true;
        return store_slot(g_players[entity], r);
    }
    std::lock_guard lock(g_extra_mu);
    int at = -1, free_at = -1;
    for (int i = 0; i < kExtra; ++i) {
        const uint32_t id = g_extra_ids[i];
        if (id == entity) at = i;
        else if (id == 0 && free_at < 0) free_at = i;
    }
    if (at < 0) {
        if (clearing) {
            if (out_ok) *out_ok = true;
            return false;
        }
        if (free_at < 0) {
            if (out_ok) *out_ok = false;
            return false;
        }
        at = free_at;
    }
    const bool need = store_slot(g_extra[at], clearing ? nullptr : r);
    g_extra_ids[at] = clearing ? 0 : entity;
    g_extra_hint[at].store(clearing ? 0 : entity, std::memory_order_relaxed);
    if (out_ok) *out_ok = true;
    return need;
}

bool can_hold_extra(KilnEntity entity) {
    if (entity <= kMaxPlayer) return true;
    std::lock_guard lock(g_extra_mu);
    for (int i = 0; i < kExtra; ++i)
        if (g_extra_ids[i] == entity || g_extra_ids[i] == 0) return true;
    return false;
}

void sync_hooks_on_tick(KilnOwner) { sync_rule_hooks(); }

// A hook that failed when it was placed is gone for good: every player's rules are put together without it now, and
// Kiln.Rules hears of it (external_revision), so that the player's game leaves the value out as this server does.
void drop_lost_hooks() {
    const uint32_t hooks = g_hooks.load(std::memory_order_relaxed);
    if (!g_hook_watch.lost(hooks, g_hooks2.load(std::memory_order_relaxed))) return;
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        for (const auto& [e, snap] : g_store.hooks_lost(hooks)) need_sync |= publish_hook_snapshot_nosync(e, snap);
    }
    if (need_sync) sync_rule_hooks();
}

void clear_all_world() {
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        g_store.clear_all(true, g_hooks.load(std::memory_order_relaxed));
        for (auto& s : g_players) need_sync |= store_slot(s, nullptr);
        std::lock_guard lock(g_extra_mu);
        for (int i = 0; i < kExtra; ++i) {
            g_extra_ids[i] = 0;
            g_extra_hint[i].store(0, std::memory_order_relaxed);
            need_sync |= store_slot(g_extra[i], nullptr);
        }
    }
    if (need_sync) sync_rule_hooks();
}

void clear_all() {
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        const auto updates = g_store.clear_all(false, g_hooks.load(std::memory_order_relaxed));
        for (const auto& [e, snap] : updates) need_sync |= publish_hook_snapshot_nosync(e, snap);
    }
    if (need_sync) sync_rule_hooks();
}

void KILN_CALL on_owner_retiring(KilnOwner owner, void*) {
    kiln::retire::mark(owner);
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        const auto updates = g_store.revoke_owner(owner, g_hooks.load(std::memory_order_relaxed));
        for (const auto& [e, snap] : updates) need_sync |= publish_hook_snapshot_nosync(e, snap);
    }
    if (need_sync) kiln::retire::on_tick<sync_hooks_on_tick>(g_api, g_owner, 0);
}

void KILN_CALL on_unload(void*) { kiln::retire::shut_down(); }

void arm_payments();

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    // ownership ends with a world that stops, not with one that starts (unless stops are not seen on this build)
    KilnSessionInfo session{};
    session.size = sizeof session;
    const bool stops_seen = g_api && g_api->session && g_api->session(&session) == KILN_OK && session.lifecycle != 0;
    kiln_rules_flight::world(ev->event, ev->kind, ev->session, stops_seen);
    if (ev->event == KILN_WORLD_STOPPING) kiln_rules_noclip::reset();
    if (ev->kind == KILN_WORLD_CLIENT && ev->event == KILN_WORLD_STOPPING) store(g_local, nullptr);
    if (ev->event == KILN_WORLD_STARTED) {
        arm_payments();
        kiln_rules_steer::world_started();
        kiln_rules_falls::world_started();
        kiln_rules_air::world_started();
        kiln_rules_updraft::world_started();
        kiln_rules_roll::world_started();
        kiln_rules_glide_input::world_started();
    }
    if (ev->kind == KILN_WORLD_CLIENT && (ev->event == KILN_WORLD_STARTED || ev->event == KILN_WORLD_STOPPING))
        kiln_rules_creative::reset_map();
    if (ev->kind == KILN_WORLD_CLIENT && ev->event == KILN_WORLD_STARTED) {
        if (g_client_guards && (g_rays_guarded.load() || g_rays_long.load())) {
            LOGI("client guard: last session: %llu health-bar ray(s) from a camera outside the world and %llu over %.0f m "
                 "made zero-length", static_cast<unsigned long long>(g_rays_guarded.load()),
                 static_cast<unsigned long long>(g_rays_long.load()), kMaxRay);
        }
        client_session_reset();
        return;
    }
    if (ev->kind != KILN_WORLD_SERVER || ev->event != KILN_WORLD_STOPPING) return;
    clear_all_world();
    LOGI("server world closing: every player's rules cleared");
}

// ============================================================================================= table ===========

// the Gate's playerState (kiln-players.dll's binder) is told each rule a native set / set_by changed (lane G8)
const KilnPlayersGateInternalApi* players_gate() {
    static std::atomic<const KilnPlayersGateInternalApi*> t{nullptr};  // kiln-players publishes it: looked up until found
    if (const auto* have = t.load(std::memory_order_acquire)) return have;
    if (!g_api) return nullptr;
    const auto* c = static_cast<const KilnPlayersGateInternalApi*>(g_api->service(
        KilnStr{KILN_PLAYERS_GATE_INTERNAL_SERVICE, sizeof(KILN_PLAYERS_GATE_INTERNAL_SERVICE) - 1}, KILN_PLAYERS_GATE_INTERNAL_VERSION));
    if (!c || c->header.version != KILN_PLAYERS_GATE_INTERNAL_VERSION || c->header.size < sizeof(KilnPlayersGateInternalApi)) return nullptr;
    t.store(c, std::memory_order_release);
    return c;
}

KilnResult set_native_told(KilnOwner layer_owner, KilnOwner note_owner, KilnEntity entity, const KilnRulesPlayer* in) {
    if (entity == 0) return KILN_ERR_INVALID_ARGUMENT;
    KilnRulesPlayer v;
    if (!read_in(in, &v)) return KILN_ERR_INVALID_ARGUMENT;
    const bool clearing = !in || is_default(v);
    KilnRulesPlayer before{}, after{};
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        // Re-check under the same lock on_owner_retiring takes (owner_retire.h) so a concurrent revoke never leaves a
        // retired owner's layer published after revoke_owner runs.
        if (layer_owner != 0 && kiln::retire::gone(layer_owner)) return KILN_ERR_REVOKED;
        if (!clearing && entity > kMaxPlayer && !can_hold_extra(entity)) return KILN_ERR_UNAVAILABLE;
        const KilnRulesPlayer snap =
            g_store.set_native(layer_owner, entity, clearing ? nullptr : &v, g_hooks.load(std::memory_order_relaxed), &before, &after);
        need_sync = publish_hook_snapshot_nosync(entity, snap);
    }
    if (need_sync) sync_rule_hooks();
    if (const auto* pg = players_gate(); pg && std::memcmp(&before, &after, sizeof before) != 0)
        pg->rules_set(note_owner, entity, &before, &after);
    return KILN_OK;
}
KilnResult KILN_CALL t_set(KilnEntity entity, const KilnRulesPlayer* in) { return set_native_told(0, g_owner, entity, in); }
KilnResult KILN_CALL t_set_by(KilnOwner owner, KilnEntity entity, const KilnRulesPlayer* in) {
    if (owner == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    return set_native_told(owner, owner, entity, in);
}

void KILN_CALL t_clear() { clear_all(); }

KilnResult KILN_CALL t_get(KilnEntity entity, KilnRulesPlayer* out) {
    if (!out || entity == 0 || out->size < KILN_RULES_PLAYER_V1_SIZE) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t n = std::min<uint32_t>(out->size, sizeof(KilnRulesPlayer));
    KilnRulesPlayer v;
    if (!g_store.try_get_effective(entity, g_hooks.load(std::memory_order_relaxed), &v)) player_rules(entity, &v);
    v.size = n;
    std::memcpy(out, &v, n);
    return KILN_OK;
}

// ---- kiln.internal.rules v1 (managed Kiln.Rules + kiln-players playerState binder) ----
KilnResult KILN_CALL ti_set_managed(KilnEntity entity, const KilnRulesPlayer* managed, uint32_t client_mask) {
    if (entity == 0) return KILN_ERR_INVALID_ARGUMENT;
    KilnRulesPlayer v;
    if (managed && !read_in(managed, &v)) return KILN_ERR_INVALID_ARGUMENT;
    const bool clearing = !managed || is_default(v);
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        if (!clearing && entity > kMaxPlayer && !can_hold_extra(entity)) return KILN_ERR_UNAVAILABLE;
        const KilnRulesPlayer snap =
            g_store.set_managed(entity, clearing ? nullptr : &v, client_mask, g_hooks.load(std::memory_order_relaxed));
        need_sync = publish_hook_snapshot_nosync(entity, snap);
    }
    if (need_sync) sync_rule_hooks();
    return KILN_OK;
}
KilnResult KILN_CALL ti_clear_entity_session(KilnEntity entity, uint32_t flags, uint32_t incoming_handle) {
    if (entity == 0) return KILN_ERR_INVALID_ARGUMENT;
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        const KilnRulesPlayer snap =
            g_store.clear_entity_session(entity, flags, g_hooks.load(std::memory_order_relaxed), incoming_handle);
        need_sync = publish_hook_snapshot_nosync(entity, snap);
    }
    if (need_sync) sync_rule_hooks();
    return KILN_OK;
}
KilnResult KILN_CALL ti_set_policy(const KilnRulesPolicyNative* policy) {
    if (policy && policy->size < sizeof(KilnRulesPolicyNative)) return KILN_ERR_INVALID_ARGUMENT;
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        const auto updates = g_store.set_policy(policy, g_hooks.load(std::memory_order_relaxed));
        for (const auto& [e, snap] : updates) need_sync |= publish_hook_snapshot_nosync(e, snap);
    }
    if (need_sync) sync_rule_hooks();
    return KILN_OK;
}
uint64_t KILN_CALL ti_external_revision() { return g_store.external_revision(); }
KilnResult KILN_CALL ti_get_external(KilnEntity entity, KilnRulesExternal* out) {
    if (!out || entity == 0 || out->size < sizeof(KilnRulesExternal)) return KILN_ERR_INVALID_ARGUMENT;
    *out = g_store.get_external(entity);
    return KILN_OK;
}
KilnResult KILN_CALL ti_list_external_entities(KilnEntity* out, uint32_t capacity, uint32_t* out_count) {
    if (!out_count) return KILN_ERR_INVALID_ARGUMENT;
    *out_count = g_store.list_external_entities(out, capacity);
    return out && *out_count > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}
KilnResult KILN_CALL ti_get_effective(KilnEntity entity, KilnRulesPlayer* out) { return t_get(entity, out); }
KilnResult KILN_CALL ti_get_below_gate(KilnEntity entity, KilnRulesPlayer* out) {
    if (!out || entity == 0 || out->size < KILN_RULES_PLAYER_V1_SIZE) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t n = std::min<uint32_t>(out->size, sizeof(KilnRulesPlayer));
    KilnRulesPlayer v = g_store.get_below_gate(entity, g_hooks.load(std::memory_order_relaxed));
    v.size = n;
    std::memcpy(out, &v, n);
    return KILN_OK;
}
KilnResult KILN_CALL ti_set_gate_field(KilnEntity entity, uint32_t field, uint32_t present, uint32_t from_hold,
                                       double value, double saved_below, uint32_t owner_handle, double* out_after,
                                       uint32_t* out_status) {
    if (entity == 0 || field >= KILN_RULES_FIELD_COUNT) return KILN_ERR_INVALID_ARGUMENT;
    KilnResult rc = KILN_OK;
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        if (present && entity > kMaxPlayer && !can_hold_extra(entity)) return KILN_ERR_UNAVAILABLE;
        KilnRulesPlayer snap{};
        bool changed = false;
        rc = g_store.set_gate_field(entity, field, present != 0, from_hold != 0, value, saved_below,
                                    g_hooks.load(std::memory_order_relaxed), out_after, out_status, &snap, &changed,
                                    owner_handle);
        if (rc == KILN_OK && changed) need_sync = publish_hook_snapshot_nosync(entity, snap);
    }
    if (need_sync) sync_rule_hooks();
    return rc;
}
KilnResult KILN_CALL ti_set_gate_layer(KilnEntity entity, const KilnRulesGateLayer* layer) {
    if (entity == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (layer && layer->size < sizeof(KilnRulesGateLayer)) return KILN_ERR_INVALID_ARGUMENT;
    bool need_sync = false;
    {
        std::lock_guard pub(g_publish_mu);
        if (layer && layer->present_mask && entity > kMaxPlayer && !can_hold_extra(entity)) return KILN_ERR_UNAVAILABLE;
        const KilnRulesPlayer snap = g_store.set_gate_layer(entity, layer, g_hooks.load(std::memory_order_relaxed));
        need_sync = publish_hook_snapshot_nosync(entity, snap);
    }
    if (need_sync) sync_rule_hooks();
    return KILN_OK;
}
KilnResult KILN_CALL ti_get_gate_layer(KilnEntity entity, KilnRulesGateLayer* out) {
    if (!out || entity == 0 || out->size < sizeof(KilnRulesGateLayer)) return KILN_ERR_INVALID_ARGUMENT;
    *out = g_store.get_gate_layer(entity);
    return KILN_OK;
}

int g_sitting = -1;

KilnResult KILN_CALL ti_air_step(void* ctx, void* actor, uint32_t entity, uint32_t connection, uint64_t step,
                                 uint32_t* clock, uint32_t* ticks) {
    if (!ctx) {
        if (g_sitting < 0 || !gf::combat::actorStateTest::is_resolved() || !gf::gameplay::programTime::is_resolved() ||
            !gf::rules::stepDelta::is_resolved() || !players_gate()) return KILN_ERR_UNAVAILABLE;
        if (!clock) return KILN_OK;
        KilnTickInfo t{};
        if (g_api->tick_info(&t) != KILN_OK || t.world_kind != KILN_WORLD_SERVER) return KILN_ERR_WRONG_THREAD;
        *clock = t.clock;
        return KILN_OK;
    }
    if (!actor || !ticks || !clock || g_sitting < 0) return KILN_ERR_INVALID_ARGUMENT;
    if (!actor_state_of(actor, kHangGliding)) return KILN_ERR_NOT_FOUND;
    const auto dead = gf::combat::actorStateTest::call(g_owner, actor, kDead);
    const auto sitting = gf::combat::actorStateTest::call(g_owner, actor, static_cast<uint8_t>(g_sitting));
    if (!dead.ok() || dead.value || !sitting.ok() || sitting.value) return KILN_ERR_NOT_FOUND;
    int64_t now = 0, delta = 0;
    // docs/re/flight-body.md: job time is the 60 Hz clock times the rounded nanoseconds per tick.
    constexpr int64_t period = (1000000000LL + 30) / 60;
    if (!gf::gameplay::programTime::call(g_owner, ctx, &now).ok() ||
        !gf::rules::stepDelta::call(g_owner, ctx, &delta).ok() || now < 0 || delta <= 0 || delta > 3 * period)
        return KILN_ERR_UNAVAILABLE;
    *ticks = static_cast<uint32_t>((delta + period / 2) / period);
    *clock = static_cast<uint32_t>(now / period);
    if (connection) {
        const auto* pg = players_gate();
        if (!pg || !pg->movement_clock) return KILN_ERR_UNAVAILABLE;
        *clock = pg->movement_clock(entity, connection, step, *clock);
    }
    return KILN_OK;
}

const KilnRulesInternalApi kInternalTable = {
    {sizeof(KilnRulesInternalApi), KILN_RULES_INTERNAL_VERSION},
    sizeof(KilnRulesInternalApi),
    0,
    &ti_set_managed,
    &ti_clear_entity_session,
    &ti_set_policy,
    &ti_external_revision,
    &ti_get_external,
    &ti_list_external_entities,
    &ti_get_effective,
    &ti_get_below_gate,
    &ti_set_gate_field,
    &ti_set_gate_layer,
    &ti_get_gate_layer,
    &ti_air_step,
};

KilnResult KILN_CALL t_set_local(const KilnRulesPlayer* in) {
    KilnRulesPlayer v;
    if (!read_in(in, &v)) return KILN_ERR_INVALID_ARGUMENT;
    store(g_local, in ? &v : nullptr);
    return KILN_OK;
}

void fill_status(KilnRulesStatus* out);

KilnResult KILN_CALL t_status(KilnRulesStatus* out) {
    constexpr uint32_t kV1 = offsetof(KilnRulesStatus, zone_forced);
    if (!out || out->size < kV1) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t n = std::min<uint32_t>(out->size, sizeof(KilnRulesStatus));
    KilnRulesStatus full;
    fill_status(&full);
    full.size = n;
    std::memcpy(out, &full, n);
    return KILN_OK;
}

void fill_status(KilnRulesStatus* out) {
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->hooks = g_hooks;
    out->hooks2 = g_hooks2;
    uint32_t n = 0;
    KilnRulesPlayer snapshot;
    for (auto& s : g_players) n += load(s, &snapshot);
    for (auto& s : g_extra) n += load(s, &snapshot);
    out->players = n;
    load(g_local, &snapshot);
    out->local_flags = snapshot.flags;
    out->fly_allowed = S.fly.load();
    out->cursor_cleared = kiln_rules_cursor::cleared();
    out->costs_scaled = S.costs.load();
    out->refunds_scaled = S.refunds.load();
    out->digs_scaled = S.digs.load();
    out->faults = S.faults.load() + kiln_rules_steer::faults() + kiln_rules_cursor::faults() + kiln_rules_falls::faults() +
                  kiln_rules_tuning::faults() + kiln_rules_air::faults() + kiln_rules_updraft::faults() +
                  kiln_rules_roll::faults() + kiln_rules_glide_input::faults();
    out->zone_forced = S.zone.load();
    out->shroud_held = S.shroud.load();
    out->glide_changed = S.glide.load();
    out->glide_steered = kiln_rules_steer::steered();
    out->tools_scaled = kiln_rules_tuning::scaled();
    out->tools_skipped = kiln_rules_tuning::skipped();
    out->mine_any = kiln_rules_tuning::mines();
    std::lock_guard lock(g_detail_mu);
    std::snprintf(out->detail, sizeof out->detail, "%s", g_detail.c_str());
}

const KilnRulesApi kTable = {
    {sizeof(KilnRulesApi), KILN_RULES_VERSION}, &t_set, &t_clear, &t_get, &t_set_local, &t_status,
    &kiln_rules_creative::map_reveal, &kiln_rules_creative::creative_status, &kiln_rules_noclip::state, &t_set_by,
    &kiln_rules_landing::read,
};

// ============================================================================================= boot ============

bool sym(const char* name, uintptr_t* out) {
    *out = 0;
    return g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out;
}
bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

bool pay_installed() { return static_cast<bool>(g_subs.pay_before) && static_cast<bool>(g_subs.pay_after); }

bool install_pay() {
    if (pay_installed()) return true;
    g_subs.pay_after = gf::rules::inventoryPay::after<&hk_pay_after>(g_owner, 0, 0, "rules/InventoryPay");
    if (g_subs.pay_after) g_subs.pay_before = gf::rules::inventoryPay::before<&hk_pay_before>(g_owner, 0, 0, "rules/InventoryPay");
    if (!pay_installed()) {
        g_subs.pay_before.reset();
        g_subs.pay_after.reset();
        LOGE("hooking the inventory payment failed");
        return false;
    }
    return true;
}

// The game client's guards (client.d/rules.json): each needs its pattern pinned to its function and its layout
// constants as found on 26430625, so a game update turns it off instead of hooking the wrong place.
void install_client_guards() {
    if (feat("rules.healthbar_guard") && RayTap::is_resolved() && cst("rules/client.hb.player_z", &L.hb_player_z)) {
        g_subs.ray = RayTap::observe<&hk_ray>(g_owner, 0, 0, "rules/client.HealthbarRay");
        if (g_subs.ray) g_client_guards |= kGuardRays;
        else LOGE("client guard: hooking the health bars' line of sight failed");
    }
    if (feat("rules.camera_check") && CamTap::is_resolved() && cst("rules/client.cam.obj", &L.cam_obj) &&
        cst("rules/client.cpi.camera", &L.cpi_camera) && cst("rules/client.cam.pivot", &L.cam_pivot)) {
        g_subs.cam = CamTap::observe<&hk_cam>(g_owner, 0, 0, "rules/client.CameraInput");
        if (g_subs.cam) g_client_guards |= kGuardCamera;
        else LOGE("client guard: hooking the camera check failed");
    }
    LOGI("client guards: health-bar line of sight %s (rays over %.0f m made zero-length), camera check %s (read only)",
         (g_client_guards & kGuardRays) ? "on" : "OFF (rules.healthbar_guard)", kMaxRay,
         (g_client_guards & kGuardCamera) ? "on" : "OFF (rules.camera_check)");
}

void sync_rule_hooks() {
    std::lock_guard lock(g_rule_sync_mu);
    const uint32_t mask = recompute_active_rule_kinds();
    g_active_rule_kinds.store(mask, std::memory_order_release);
    if (!g_api) return;

    // 1. flight gate
    const bool want_fly = (g_capable_rules & kCapFly) && (mask & kRuleFly);
    if (want_fly && !g_subs.fly) {
        g_subs.fly = FlyTap::modify<&hk_fly>(g_owner, 0, 0, "rules/FlyGate");
        if (!g_subs.fly) {
            LOGE("hooking the fly-mode gate failed");
            g_capable_rules &= ~kCapFly;
            g_hooks.fetch_and(~KILN_RULES_HOOK_FLY, std::memory_order_relaxed);
        }
    } else if (!want_fly && g_subs.fly) {
        g_subs.fly.reset();
    }

    // 2. building zone
    const bool want_zone = (g_capable_rules & kCapZone) && (mask & kRuleZone);
    if (want_zone && !g_subs.zone) {
        g_subs.zone = ZoneTap::modify<&hk_zone>(g_owner, 0, 0, "rules/ZoneFlag");
        if (!g_subs.zone) {
            LOGE("hooking the building-zone test failed");
            g_capable_rules &= ~kCapZone;
            g_hooks.fetch_and(~KILN_RULES_HOOK_ZONE, std::memory_order_relaxed);
        }
    } else if (!want_zone && g_subs.zone) {
        g_subs.zone.reset();
    }

    // 3. costs (ApplyMaterials: after before before when arming, before before after when disarming)
    const bool want_costs = (g_capable_rules & kCapCosts) && (mask & kRuleCosts);
    if (want_costs && !g_subs.apply_before) {
        g_apply_arm_epoch.fetch_add(1, std::memory_order_release);
        g_subs.apply_after = gf::rules::applyMaterials::after<&hk_apply_after>(g_owner, 0, 0, "rules/ApplyMaterials");
        if (g_subs.apply_after)
            g_subs.apply_before = gf::rules::applyMaterials::before<&hk_apply_before>(g_owner, 0, 0, "rules/ApplyMaterials");
        if (!g_subs.apply_before || !g_subs.apply_after) {
            g_subs.apply_before.reset();
            g_subs.apply_after.reset();
            LOGE("hooking ApplyMaterials failed");
            g_capable_rules &= ~kCapCosts;
            g_hooks.fetch_and(~KILN_RULES_HOOK_COSTS, std::memory_order_relaxed);
        }
    } else if (!want_costs && (g_subs.apply_before || g_subs.apply_after)) {
        g_subs.apply_before.reset();
        g_subs.apply_after.reset();
    }

    // 4. mining (TerrainDamage + TerraformImpact)
    const bool want_dig = (g_capable_rules & kCapDig) && (mask & kRuleDig);
    if (want_dig && !g_subs.terraform_before) {
        g_digger_arm_epoch.fetch_add(1, std::memory_order_release);
        g_subs.damage_after = gf::rules::terrainDamage::after<&hk_damage_after>(g_owner, 0, 0, "rules/TerrainDamage");
        if (g_subs.damage_after)
            g_subs.terraform_after = gf::gameplay::terraformImpact::after<&hk_terraform_after>(g_owner, kTerraformPriority, 0,
                                                                          "gameplay/TerraformImpact");
        if (g_subs.terraform_after)
            g_subs.terraform_before = gf::gameplay::terraformImpact::before<&hk_terraform_before>(g_owner, kTerraformPriority, 0,
                                                                            "gameplay/TerraformImpact");
        if (!g_subs.damage_after || !g_subs.terraform_before || !g_subs.terraform_after) {
            g_subs.terraform_before.reset();
            g_subs.damage_after.reset();
            g_subs.terraform_after.reset();
            LOGE("hooking mining (TerrainDamage / TerraformImpact) failed");
            g_capable_rules &= ~kCapDig;
            g_hooks.fetch_and(~(KILN_RULES_HOOK_DIG | KILN_RULES_HOOK_MINE_ANY), std::memory_order_relaxed);
        }
    } else if (!want_dig && (g_subs.terraform_before || g_subs.terraform_after || g_subs.damage_after)) {
        g_subs.terraform_before.reset();
        g_subs.damage_after.reset();
        g_subs.terraform_after.reset();
    }

    // 5. Shroud timer
    const bool want_shroud = (g_capable_rules & kCapShroud) && (mask & kRuleShroud);
    if (want_shroud && !g_subs.shroud) {
        g_subs.shroud = ShroudTap::modify<&hk_shroud>(g_owner, 0, 0, "rules/ShroudDrain");
        if (!g_subs.shroud) {
            LOGE("hooking the Shroud timer failed");
            g_capable_rules &= ~kCapShroud;
            g_hooks.fetch_and(~KILN_RULES_HOOK_SHROUD, std::memory_order_relaxed);
        }
    } else if (!want_shroud && g_subs.shroud) {
        g_subs.shroud.reset();
    }

    // 6. gliding (gravity, stamina, glide step: each armed only while its rule kind is active; gravity also serves FallSpeed)
    auto drop_glide = [&] {
        g_grav_armed.store(false, std::memory_order_release);
        g_subs.glide_before.reset();
        g_subs.glide_after.reset();
        g_subs.stam.reset();
        g_subs.grav.reset();
        g_capable_rules &= ~kCapGlide;
        // FallSpeed's falling gravity rides on the glider's gravity tap (falls.cpp): without it, it is off too
        g_hooks.fetch_and(~(KILN_RULES_HOOK_GLIDE | KILN_RULES_HOOK_FALL_SPEED), std::memory_order_relaxed);
    };
    const bool want_grav = (g_capable_rules & kCapGlide) && (mask & (kRuleGlideSink | kRuleFallSpeed));
    if (want_grav && !g_subs.grav) {
        g_subs.grav = GlideGravTap::modify<&hk_grav>(g_owner, 0, 0, "rules/GlideGravity");
        if (!g_subs.grav) {
            LOGE("hooking the glider gravity failed: gliding and fall speed stay the game's");
            drop_glide();
        } else {
            g_grav_armed.store(true, std::memory_order_release);
        }
    } else if (!want_grav && g_subs.grav) {
        g_grav_armed.store(false, std::memory_order_release);
        g_subs.grav.reset();
    }
    const bool want_stam = (g_capable_rules & kCapGlide) && (mask & kRuleGlideStam);
    if (want_stam && !g_subs.stam) {
        g_subs.stam = GlideStamTap::modify<&hk_stam>(g_owner, 0, 0, "rules/GlideStamina");
        if (!g_subs.stam) {
            LOGE("hooking the glider stamina failed: gliding stays the game's");
            drop_glide();
        }
    } else if (!want_stam && g_subs.stam) {
        g_subs.stam.reset();
    }
    const bool want_glide = (g_capable_rules & kCapGlide) && (mask & kRuleGlideStep);
    if (want_glide && !g_subs.glide_before) {
        g_glide_arm_epoch.fetch_add(1, std::memory_order_release);
        g_subs.glide_after = gf::rules::glideStep::after<&hk_glide_after>(g_owner, 0, 0, "rules/GlideStep");
        if (g_subs.glide_after)
            g_subs.glide_before = gf::rules::glideStep::before<&hk_glide_before>(g_owner, 0, 0, "rules/GlideStep");
        if (!g_subs.glide_before || !g_subs.glide_after) {
            LOGE("hooking the glider step failed: gliding stays the game's");
            drop_glide();
        }
    } else if (!want_glide && (g_subs.glide_before || g_subs.glide_after)) {
        g_subs.glide_before.reset();
        g_subs.glide_after.reset();
    }
}

void install() {
    std::string off;
    auto note = [&off](const char* s) { off += off.empty() ? s : std::string(", ") + s; };
    g_hooks_v2 = static_cast<const KilnHooksApi*>(
        g_api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 2));
    const bool common = gf::world::currentEntityId::is_resolved() && gf::items::jobStorage::is_resolved() &&
                        cst("storage.kind", &L.storage_kind);
    uint32_t capable = 0;
    // flight (lazily subscribed while KILN_RULES_FLY_ANYWHERE is active)
    if (common && feat("rules.fly") && FlyTap::is_resolved() && gf::combat::actorStateTest::is_resolved() &&
        cst("rules/fly.entity", &L.fly_entity) && cst("rules/fly.actor", &L.fly_actor)) {
        capable |= kCapFly;
        g_hooks |= KILN_RULES_HOOK_FLY;
    } else {
        note("flight (rules.fly)");
    }
    // building zone (server cursor; lazily subscribed while KILN_RULES_BUILD_OUTSIDE_BASES is active)
    if (common && feat("rules.zone") && ZoneTap::is_resolved()) {
        capable |= kCapZone;
        g_hooks |= KILN_RULES_HOOK_ZONE;
    } else {
        note("building zone (rules.zone)");
    }
    // cursor: a mid hook where the game stores the flags (cursor.cpp), never at the entry other mods find it by
    if (common && feat("rules.cursor") && kiln_rules_cursor::install(g_api, g_owner)) g_hooks |= KILN_RULES_HOOK_CURSOR;
    else note("placement (rules.cursor)");
    {  // since 0.2.0-dev.32.2: AreaOccupied after the collider query, and the bits a player's game reports (server cursor)
        std::string late_off;
        g_hooks |= kiln_rules_cursor::install_late(g_api, g_owner, common && feat("rules.cursor_occupied"),
                                                   common && feat("rules.cursor_reported"), late_off);
        if (!late_off.empty()) note(late_off.c_str());
    }
    // costs: server worlds only (lazily subscribed while build_cost != 1 or build_refund != 1)
    if (feat("rules.costs") && gf::rules::applyMaterials::is_resolved() && cst("items/tx.operator", &L.tx_operator) &&
        cst("world/programs.table", &L.programs_table) && cst("world/programs.stride", &L.programs_stride) &&
        cst("world/programs.count", &L.programs_count)) {
        capable |= kCapCosts;
        g_hooks |= KILN_RULES_HOOK_COSTS;
    } else {
        note("costs (rules.costs)");
    }
    // creative mode's hooks and the inventory payment (free crafting, kept consumables, the storage upgrade, map reveal,
    // craft buttons) are installed at the first world (arm_payments), after kiln.flame can say whether Creative Mode runs
    // (logged; since 0.2.0-dev.32.37 they go in over its hooks too)
    // mining (lazily subscribed while MINE_ANY or dig_damage != 1)
    if (feat("rules.dig") && gf::rules::terrainDamage::is_resolved() && gf::gameplay::terraformImpact::is_resolved() &&
        cst("gameplay/impact.arg_offset", &L.arg_offset) && cst("gameplay/impact.arg_base", &L.arg_base) &&
        cst("gameplay/impact.arg_stride", &L.arg_stride)) {
        capable |= kCapDig;
        g_hooks |= KILN_RULES_HOOK_DIG;
    } else {
        note("mining (rules.dig)");
    }
    // Shroud timer (lazily subscribed while SHROUD_FREEZE or shroud_floor > 0)
    if (common && feat("rules.shroud") && ShroudTap::is_resolved() && gf::rules::stepDelta::is_resolved() &&
        cst("rules/fog.attr", &L.fog_attr) && cst("rules/fog.actor", &L.fog_actor) && cst("rules/fog.state", &L.fog_state)) {
        capable |= kCapShroud;
        g_hooks |= KILN_RULES_HOOK_SHROUD;
    } else {
        note("Shroud timer (rules.shroud)");
    }
    // gliding (the step, its gravity, its stamina; each lazily subscribed while its rule kind is active)
    g_client = static_cast<const KilnClientApi*>(
        g_api->service(KilnStr{KILN_CLIENT_SERVICE, sizeof(KILN_CLIENT_SERVICE) - 1}, KILN_CLIENT_VERSION));
    if (common && feat("rules.glide") && gf::rules::glideStep::is_resolved() && gf::rules::quatRotate::is_resolved() &&
        gf::rules::stepDelta::is_resolved() && GlideGravTap::is_resolved() && GlideStamTap::is_resolved() &&
        gf::combat::actorStateTest::is_resolved() && cst("rules/glide.actor_input", &L.glide_input) &&
        cst("rules/glide.xform", &L.glide_xform) && cst("rules/glide.velocity", &L.glide_velocity) &&
        cst("rules/loco.player_input", &L.glide_player_input) && cst("rules/xform.rotation", &L.xform_rotation) &&
        cst("rules/input.trigger", &L.input_trigger) && cst("rules/input.mask", &L.input_mask) &&
        cst("rules/grav.actor", &L.grav_actor)) {
        // the camera's orientation for the plane's pitch: optional (without it the glider's own pitch is used)
        if (!(feat("rules.glide_view") && cst("rules/input.camera_rot", &L.input_camera_rot))) {
            L.input_camera_rot = -1;
            LOGW("gliding: the camera's orientation is not found on this build: a boosted glider takes its pitch from the glider");
        }
        // the movement stick for the plane's pitch (S up, W down): optional (without it the camera's pitch, as before)
        if (feat("rules.glide_stick") && cst("rules/input.stick", &L.stick.stick)) {
            if (!(cst("rules/rot.move_z", &L.stick.move_z) && cst("rules/glide.dynloco", &L.stick.motion) &&
                  cst("rules/motion.glide_dive_ready", &L.stick.dive_ready))) {
                L.stick.move_z = L.stick.motion = L.stick.dive_ready = -1;
                LOGI("gliding: on this build S and W still pitch a boosted glider while a mod holds the player's movement");
            }
            LOGI("gliding: a boosted glider pitches with the movement stick (PlayerInput +0x%llx; S climbs, W dives)",
                 static_cast<unsigned long long>(L.stick.stick));
        } else {
            L.stick.stick = -1;
            LOGW("gliding: the movement stick is not found on this build: a boosted glider takes its pitch from the camera");
        }
        capable |= kCapGlide;
        g_hooks |= KILN_RULES_HOOK_GLIDE;
    } else {
        note("gliding (rules.glide)");
    }
    {
        std::lock_guard lock(g_rule_sync_mu);
        g_capable_rules = capable;
    }
    sync_rule_hooks();
    // glider steering (actor_rotation's pitch step): optional, on its own; without it GLIDE_STEER does nothing and
    // Kiln.Rules denies GlideSteer (the boost then flies as before)
    {
        std::string steer_off;
        g_hooks |= kiln_rules_steer::install(g_api, g_owner, steer_off);
        if (!steer_off.empty()) note(steer_off.c_str());
    }
    // since 0.2.0-dev.32.12: NoGlider (player_can_trigger_glider's answer) and FallSpeed (the falling gravity at the glider's
    // gravity hook, the top falling speed), each placed late when a rule set first carries it (falls.cpp)
    {
        std::string falls_off;
        g_hooks |= kiln_rules_falls::install(g_api, g_owner, (g_hooks & KILN_RULES_HOOK_GLIDE) != 0, falls_off);
        if (!falls_off.empty()) note(falls_off.c_str());
    }
    {  // since 1.0: AirJumps and AirJumpSpeed (the game's double jump), placed while a rule set has them (air.cpp)
        std::string air_off;
        g_hooks2 = kiln_rules_air::install(g_api, g_owner, air_off);
        if (!air_off.empty()) note(air_off.c_str());
    }
    {  // since 1.0: UpdraftsPerFlight (the glider's updraft), placed while a rule set has it (updraft.cpp)
        std::string updraft_off;
        g_hooks2 |= kiln_rules_updraft::install(g_api, g_owner, updraft_off);
        if (!updraft_off.empty()) note(updraft_off.c_str());
    }
    {  // since 1.0: NoLandingRoll (the roll of a glide's landing), placed while a rule set has it (roll.cpp)
        std::string roll_off;
        g_hooks2 |= kiln_rules_roll::install(g_api, g_owner, roll_off);
        if (!roll_off.empty()) note(roll_off.c_str());
    }
    {  // since 1.0: GlideTurn's turn factors and dive on a held forward stick, each placed while a rule set asks
        std::string input_off;
        g_hooks2 |= kiln_rules_glide_input::install(g_api, g_owner, input_off);
        if (!input_off.empty()) note(input_off.c_str());
    }
    {
        std::string view_off;
        g_hooks |= kiln_rules_view_ranges::install(g_api, g_owner, view_off);  // rejects dedicated servers itself
        if (!view_off.empty()) note(view_off.c_str());
    }
    {  // since 0.2.0-dev.32.17: the landing read's sigdb half (on_ready adds the reflection's)
        std::string landing_off;
        kiln_rules_landing::install(g_api, landing_off);
        if (!landing_off.empty()) note(landing_off.c_str());
    }
    {
        std::lock_guard lock(g_detail_mu);
        g_detail = off.empty() ? "every hook installed" : "off on this build: " + off;
    }
    if (g_api->side() == KILN_SIDE_CLIENT) install_client_guards();
    auto on = [](uint32_t bit) { return (g_hooks & bit) ? "on" : "OFF"; };
    LOGI("hooks: flight %s, building zone %s, placement %s (collider %s, reported %s), costs %s, mining %s, Shroud timer %s, "
         "gliding %s, glider steering %s, no glider %s, fall speed %s, player compass %s, nameplate %s, near %s/%s (creative "
         "hooks: at the first world)",
         on(KILN_RULES_HOOK_FLY), on(KILN_RULES_HOOK_ZONE), on(KILN_RULES_HOOK_CURSOR), on(KILN_RULES_HOOK_CURSOR_OCCUPIED),
         on(KILN_RULES_HOOK_CURSOR_REPORTED), on(KILN_RULES_HOOK_COSTS), on(KILN_RULES_HOOK_DIG), on(KILN_RULES_HOOK_SHROUD),
         on(KILN_RULES_HOOK_GLIDE), on(KILN_RULES_HOOK_GLIDE_STEER), on(KILN_RULES_HOOK_NO_GLIDER), on(KILN_RULES_HOOK_FALL_SPEED),
         on(KILN_RULES_HOOK_PLAYER_COMPASS),
         on(KILN_RULES_HOOK_PLAYER_NAMEPLATE), on(KILN_RULES_HOOK_PLAYER_NEAR), on(KILN_RULES_HOOK_PLAYER_NEAR_EXTRA));
}

// The creative hooks and the inventory payment, once, at the first world (any kind): kiln-flame fills its mod list in its
// on_ready, after this service's, so kiln.flame answers only from then on (it is logged; since 0.2.0-dev.32.37 the hooks
// go in while Creative Mode runs too).
std::atomic<bool> g_armed{false};

void arm_payments() {
    if (g_armed.exchange(true)) return;
    std::string off;
    auto note = [&off](const char* s) { off += off.empty() ? s : std::string(", ") + s; };
    [&] {
        // creative mode's hooks (creative.cpp): free crafting answers through the payment hooked below
        g_hooks |= kiln_rules_creative::install(g_api, g_owner, off);
        // since 0.2.0-dev.32.37 also while Creative Mode runs: the payment hook answers only for a player whose Kiln rules
        // carry free crafting or BuildCost 0 (their choice); everything else goes on to Creative Mode's hook and the game
        // the storage-chest upgrade's payment (counted with the costs); the same hook serves free crafting
        const uintptr_t pay = gf::rules::inventoryPay::address();
        if ((g_hooks & KILN_RULES_HOOK_CRAFT) && (!pay || !install_pay())) {
            g_hooks &= ~KILN_RULES_HOOK_CRAFT;
            kiln_rules_creative::pay_hook_failed();
            note("free crafting (payment hook failed)");
        }
        if (feat("rules.storage") && cst("items/tx.operator", &L.tx_operator) &&
            pay && sym("rules/UpgradeStoragePaid", &g_upgrade_ret) && upgrade_call_valid(g_upgrade_ret, pay) &&
            install_pay())
            logf(KILN_LOG_INFO, "storage upgrade: free with BuildCost 0 (payment rva 0x%llx, the upgrade's call returns to rva 0x%llx)",
                 static_cast<unsigned long long>(pay - reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr))),
                 static_cast<unsigned long long>(g_upgrade_ret - reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr))));
        else {
            g_upgrade_ret = 0;
            note("storage upgrade (rules.storage)");
        }
        // kiln.stations' craft sources (GitHub #68) answer through the same hook: installed for them alone when neither
        // free crafting nor the storage upgrade needed it. kiln-items.dll reads HOOK_PAYMENT and lowers its row without it.
        const HMODULE items = GetModuleHandleW(L"kiln-items.dll");
        const auto craft_pay = items ? reinterpret_cast<CraftPayFn>(GetProcAddress(items, "kiln_stations_craft_pay")) : nullptr;
        if (craft_pay && (feat("stations.craft_sources") || feat("stations.craft_ui")) && !pay_installed() &&
            !(pay && install_pay()))
            note("station outputs in a craft (stations.craft_sources: payment hook failed)");
        if (pay_installed()) {
            g_craft_pay.store(craft_pay, std::memory_order_release);
            g_craft_preview.store(items ? reinterpret_cast<CraftPreviewFn>(GetProcAddress(items, "kiln_stations_craft_preview")) : nullptr,
                                  std::memory_order_release);
            g_hooks |= KILN_RULES_HOOK_PAYMENT;
        }
    }();
    g_hooks |= kiln_rules_flight::install(g_api, g_owner, off);
    g_hooks |= kiln_rules_noclip::install(g_api, g_owner, (g_hooks & KILN_RULES_HOOK_FLIGHT) != 0, off);
    g_hooks |= kiln_rules_flight_pose::install(g_api, g_owner, (g_hooks & KILN_RULES_HOOK_FLIGHT) != 0, off);
    g_store.set_enforce_hooks(true);
    if (off.empty()) return;
    std::lock_guard lock(g_detail_mu);
    g_detail = g_detail == "every hook installed" ? "off on this build: " + off : g_detail + ", " + off;
}

#else
void sync_rule_hooks() {
    std::lock_guard lock(g_rule_sync_mu);
    const uint32_t mask = recompute_active_rule_kinds();
    g_active_rule_kinds.store(mask, std::memory_order_release);
    g_grav_armed.store((mask & (kRuleGlideSink | kRuleFallSpeed)) != 0, std::memory_order_release);  // as if it hooked
}
#endif  // !KILN_RULES_HOST_TEST

}  // namespace

#ifndef KILN_RULES_HOST_TEST
// Private tools-DLL bridge, installed after every service has loaded. The predicate retains only native history
// descriptor identities, not list data; a stopped world clears them before another session can reuse addresses.
extern "C" KILN_EXPORT void KILN_CALL kiln_rules_exact_history(ExactHistoryFn predicate) {
    g_exact_history.store(predicate, std::memory_order_release);
}

// After every service loaded (kiln.types loads after kiln.rules), before the game runs: the build's PlayerInputType and
// CursorFlag numbers (game_bits.h). Until this ran, and for a name the build lacks, a held bit reads as not held and a
// waiver clears nothing; each missing name is said once.
void KILN_CALL on_ready(void*) {
    if (!gf::bound()) gf::bind_from(g_api);
    std::string missing;
    const KilnTypesApi* types = kiln::game_enum::types(g_api);
    kiln_rules_bits::resolve(types, &missing);
    const auto sitting = kiln::game_enum::value(types, "keen::actor::StateFlag", "Sitting");
    if (sitting >= 0 && sitting < 64) g_sitting = static_cast<int>(sitting);
    const uint32_t hooks = g_hooks.load(std::memory_order_relaxed);
    const bool common = gf::world::currentEntityId::is_resolved() && gf::items::jobStorage::is_resolved() && L.storage_kind >= 0;
    if (common) g_hooks |= kiln_rules_cursor::install_altar(g_api, g_owner, types,
        (hooks & KILN_RULES_HOOK_CURSOR) != 0, (hooks & KILN_RULES_HOOK_CURSOR_REPORTED) != 0);
    LOGI("active altar placement %s, removal %s", g_hooks & KILN_RULES_HOOK_ACTIVE_ALTAR_PLACEMENT ? "on" : "OFF",
         g_hooks & KILN_RULES_HOOK_ACTIVE_ALTAR_REMOVAL ? "on" : "OFF");
    {  // since 0.2.0-dev.32.17: the landing read, where the build's reflection agrees with sigdb
        std::string landing_off;
        g_hooks |= kiln_rules_landing::resolve(types, landing_off);
        if (!landing_off.empty()) {
            std::lock_guard lock(g_detail_mu);
            g_detail = g_detail == "every hook installed" ? "off on this build: " + landing_off : g_detail + ", " + landing_off;
        }
    }
    const auto& i = kiln_rules_bits::g_input;
    if (!types)
        LOGW("kiln.types is not loaded: no glider boost or flight input bits and no build-cursor waivers (the game's own "
             "behaviour stands)");
    else if (!missing.empty())
        LOGW("this game build's reflection has no %s: what needs it stays off (the rest works)", missing.c_str());
    LOGI("game enums from this build: PlayerInputType Jump %d, Sprint %d, Sneak %d; CursorFlag InsideWater 0x%x, no "
         "permission 0x%x", i.jump, i.sprint, i.sneak, kiln_rules_bits::g_cursor.in_water, kiln_rules_bits::g_cursor.no_permission);
    // since 0.2.0-dev.32.16: tool tuning (tuning.cpp), with this build's names
    std::string tune_off;
    g_hooks |= kiln_rules_tuning::install(g_api, types, (hooks & KILN_RULES_HOOK_DIG) != 0, tune_off);
    if (!tune_off.empty()) {
        std::lock_guard lock(g_detail_mu);
        g_detail = g_detail == "every hook installed" ? "off on this build: " + tune_off : g_detail + ", " + tune_off;
    }
    kiln_rules_base_count::ready();
}

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    gf::bind_from(api);
    info->id = KilnStr{kName, std::strlen(kName)};
    info->version = KilnStr{"1", 1};
    info->on_ready = &on_ready;
    info->on_unload = &on_unload;
    install();
    g_hook_watch.lost(g_hooks, g_hooks2);  // what there is to lose
    if (!kiln::retire::attach(api, owner, &on_owner_retiring))
        LOGW("kiln.hooks has no owner cleanup: revoked native rules owners stay until cleared");
    KilnHandle h = 0;
    api->subscribe_world(owner, &on_world, nullptr, &h);
    api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h);
    if (api->side() == KILN_SIDE_CLIENT) api->subscribe_world_tick(owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h);
    kiln_rules_base_count::publish(api, owner);  // its own table; state() says what is off
    api->register_service(owner, KilnStr{KILN_RULES_INTERNAL_SERVICE, sizeof(KILN_RULES_INTERNAL_SERVICE) - 1}, &kInternalTable);
    // Published even with every hook off: set/get work, status() says what is off.
    return api->register_service(owner, KilnStr{KILN_RULES_SERVICE, std::strlen(KILN_RULES_SERVICE)}, &kTable);
}

#endif  // !KILN_RULES_HOST_TEST

// The rule snapshots and the log for creative.cpp (creative.h).
namespace kiln_rules_bridge {
bool rules_of(uint32_t entity, KilnRulesPlayer* out) { return player_rules(entity, out); }
bool local_rules(KilnRulesPlayer* out) { return load(g_local, out); }
void log(int level, const char* text) { logf(level, "%s", text); }
bool may_have_rules(uint32_t entity) {
    if (entity >= 1 && entity <= kMaxPlayer) return true;
    for (const auto& h : g_extra_hint)
        if (entity && h.load(std::memory_order_relaxed) == entity) return true;
    return false;
}
uint32_t flags_seen() {
    const auto flags = g_flags_seen.load(std::memory_order_relaxed) & ~(KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_NOCLIP);
    return flags | (g_flight_slots.load(std::memory_order_relaxed) ? KILN_RULES_CHARACTER_FLIGHT : 0) |
           (g_noclip_slots.load(std::memory_order_relaxed) ? KILN_RULES_NOCLIP : 0);
}
int extra_slot(uint32_t entity) {
    for (int i = 0; entity && i < kExtra; ++i)
        if (g_extra_hint[i].load(std::memory_order_relaxed) == entity) return i;
    return -1;
}
bool any_no_glider() { return g_noglider_slots.load(std::memory_order_relaxed) != 0; }
bool any_fall_speed() { return g_fall_slots.load(std::memory_order_relaxed) != 0; }
bool any_air() { return g_air_slots.load(std::memory_order_relaxed) != 0; }
bool any_updraft() { return g_updraft_slots.load(std::memory_order_relaxed) != 0; }
bool any_landing_roll() { return g_roll_slots.load(std::memory_order_relaxed) != 0; }
bool any_glide_turn() { return g_turn_slots.load(std::memory_order_relaxed) != 0; }
bool any_glide_dive() { return g_dive_slots.load(std::memory_order_relaxed) != 0; }
bool fall_gravity_armed() { return g_grav_armed.load(std::memory_order_acquire); }
bool any_tool_radius() { return g_tune_slots.load(std::memory_order_relaxed) != 0; }
void set_local_rules_hook(void (*fn)()) { g_on_local_rules_changed.store(fn, std::memory_order_release); }
#ifndef KILN_RULES_HOST_TEST
bool any_altar_rules() { return g_altar_slots.load(std::memory_order_relaxed) != 0; }
bool cursor_rules(void* cursor_ctx, KilnRulesPlayer* out) { return cursor_rules_of(cursor_ctx, out); }
bool program_rules(void* program_ctx, KilnRulesPlayer* out) { return glide_rules(program_ctx, out); }
uint32_t program_entity(void* program_ctx) { return current_entity_of(program_ctx); }
bool actor_gliding(void* actor) { return actor_state_of(actor, kHangGliding); }
uint32_t local_entity() { return local_player(); }
#endif
}  // namespace kiln_rules_bridge
