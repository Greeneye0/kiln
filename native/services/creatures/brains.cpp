// SPDX-License-Identifier: MIT
// gate: binder creatureState (villager brains, from 31.33: owners' layers of a villager's enemy-brain switch, written in kiln.world's stage on enemy01 like layers.cpp's owner layers)
// kiln.creatures: villager brains (since 0.2.0-dev.31.33; Kiln.Creatures' VillagerCombat; contract in kiln_creatures.h,
// "villager brains"; evidence docs/re/villager-combat.md §1.2, §4.3).
//
// A villager with a combat body (kiln.content's villagerCombat blocks) carries two brains: the game's villager worker
// (npc_active_behavior) and the enemy brain of his body (enemy01). Both write Actor, ActorInput, the path walker and the
// locomotion, so one may act on a step. His worker is kiln.routines' to skip (a hold with KILN_ROUTINES_HOLD_SKIP_WORKER);
// his enemy brain is gated here, off unless an owner turned it on:
//  - a Before stage on the game's enemy01 program in the server world (kiln.world's program wraps). In a slice of an
//    archetype with DynamicActiveNpcState (villagers) it writes DynamicEnemy01BehaviorState.enabled of each entity to his
//    brain's value before enemy01's update reads it (the per-entity function skips the rest at 0: npc-internals.md 3.5),
//    marking the write. So a villager who appears (created, loaded) has his brain off from his first enemy01 update.
//    Slices of other archetypes are left alone; a slice whose archetype kiln.world cannot tell gates the villagers Kiln
//    found by the scan below.
//  - until the stage is active (the first world: kiln.world knows the world's programs from its first Pre on, so the
//    stage is asked for in that Pre and applied in a later one), every Pre writes the switch of every villager with a
//    body the scan found (kiln.world's index of DynamicActiveNpcState, at each Pre while the stage is waiting or pending,
//    every 25 steps once kiln.world refused it, every 250 once it runs).
// A brain is on while any owner wants it on and no AI switch layer (ai_switch off, rules.cpp) holds the creature off. An
// owner's "on" counts from the next Pre: an order comes from managed code, after every native Pre of its step, so
// kiln.routines has published that step's holds and the worker skip asked with the order starts at the next Pre too (both
// brains would move him for the rest of the step otherwise). An "off" is written at once (a step with neither is safe).
// Nothing runs in a start without villager combat bodies (kiln.content's row villagers.combat.body).
// A stage that cannot reach the switch fails closed (Pre writes again): since 0.2.0-dev.32.3 (LL #52) at once when kiln.world
// says enemy01 has no slot view (game_wrap_info's detail of an ACTIVE stage), with kiln.world's reason, else at the first
// villager slice that misses.
// kiln.log (since 0.2.0-dev.32.3, LL #52): "villagers.combat: brain gate <state> (<world side>): <why>" whenever the state
// or its reason changes, and "brain gate not armed" once when a world starts without bodies.
//
// Threads: villager_brain and brains_pre on the tick thread (no slice runs: the published list can be swapped); the stage
// on the slice's thread, reading the list through one atomic load. Lists a slice may still hold are freed two
// publications later (a slice of the step before a Pre has returned by the next Pre's end).
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <limits>

#include "internal.h"
#include "../owner_retire.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kcr {

namespace {

constexpr char kBodyRow[] = "villagers.combat.body";  // kiln.content's: this start made villager combat bodies
constexpr char kProgram[] = "enemy01";
constexpr char kBrain[] = "DynamicEnemy01BehaviorState";
constexpr char kPathWalker[] = "DynamicPathWalker";
constexpr char kSettings[] = "EnemySettings";
constexpr uint64_t kScanStepsFailed = 25, kScanStepsActive = 250;  // waiting or pending: every Pre
constexpr int32_t kPriority = 1000000;  // first among the Befores: the switch is set before any other stage reads it
constexpr char kNoView[] = "no slot view";  // kiln.world's ACTIVE-stage detail when the program has none (since 0.2.0-dev.32.3)

// keen::enemy01::State and keen::ecs::PathWalkerState values (server 41bef0566 / client 598f0973)
constexpr uint8_t kStateIdle = 2;
constexpr uint8_t kStateInvestigate = 5;
constexpr uint8_t kStateCombat = 6;
constexpr uint8_t kStateReturnHome = 7;
constexpr uint8_t kStateWaitAtHome = 9;
constexpr uint8_t kWalkerStateUnknown = 15;
constexpr float kSamePostSq = 0.05f * 0.05f;  // kiln-game-value: not a game value: Kiln allows 5 cm of post drift
constexpr uint8_t kInvestigateUrgentBit = 1u << 2;  // kiln-game-value: kept: InvestigateData.flags bit 2 (not reflected as an enum)
constexpr int64_t kInvestigateSuppressNs = 4000000000LL;  // kiln-game-value: not a game value: out-of-leash Investigate quiet window (4 s)

const KilnWorldApi* W = nullptr;
const KilnCapsApi* g_caps = nullptr;
uint32_t h_npc = 0;  // DynamicActiveNpcState

struct ReturnItem {
    KilnEntity entity = 0;
    float post[3] = {};
    uint64_t gen = 0;
    bool operator==(const ReturnItem& o) const {
        return entity == o.entity && gen == o.gen && post[0] == o.post[0] && post[1] == o.post[1] && post[2] == o.post[2];
    }
};
struct List {
    std::vector<KilnEntity> on;           // sorted: brain on
    std::vector<KilnEntity> bodies;       // sorted: the villagers with a body the scan found
    std::vector<ReturnItem> returns;      // sorted by entity: pending ReturnHome triggers (entities in `on` only)
    std::unique_ptr<std::atomic<uint8_t>[]> return_done;  // parallel to returns; slice sets 1 once handled
};
std::atomic<const List*> g_live{nullptr};
const List* g_retired[2] = {nullptr, nullptr};

struct Want {
    std::vector<KilnOwner> owners;
    uint64_t since = 0;  // the step of the latest "on": it counts once a later Pre ran (g_step > since)
};
struct ReturnReq {
    KilnOwner owner = 0;
    float post[3] = {};
    uint64_t gen = 0;
};
std::unordered_map<KilnEntity, Want> g_on;           // tick
std::unordered_map<KilnEntity, ReturnReq> g_returns; // tick
uint64_t g_return_gen = 0;                           // tick
std::vector<KilnEntity> g_bodies;                    // tick, sorted
bool g_dirty = true;

uint32_t g_state = KILN_VILLAGER_BRAINS_OFF;
int g_armed = -1;  // this world: -1 not decided yet, 0 no bodies, 1 bodies
uint64_t g_last_scan = 0;
bool g_scanned = false;
KilnHandle g_wrap = 0;
int32_t g_list = -1, g_slot = -1;               // DynamicEnemy01BehaviorState in enemy01's descriptor
int32_t g_walker_list = -1, g_walker_slot = -1; // DynamicPathWalker in enemy01's descriptor (optional)
int32_t g_settings_list = -1, g_settings_slot = -1; // EnemySettings in enemy01's descriptor (optional, read)
bool g_walker_tried = false;
int64_t g_off_walker_state = -1;                // DynamicPathWalker.state (1 byte)
int64_t g_off_walking = -1;                     // DynamicPathWalker.isWalkingActive (1 byte)
int64_t g_off_target = -1;                      // DynamicPathWalker.targetPosition (float3, 12 bytes)
int64_t g_off_look = -1;                        // DynamicPathWalker.lookAtTarget (float3, 12 bytes)
// DynamicPathWalker's walk request as every enemy01 state change leaves it (walker_as_state_change): the field, its size,
// the value of its first byte (every other byte 0) and its offset (-1: missing, so the walk is unavailable).
// Resolved once with the walker's layout, on the tick before the stage is wrapped; read-only afterwards (slices read it).
struct WalkerReset {
    const char* name;
    uint32_t size;
    uint8_t first;
    int64_t off;
};
WalkerReset g_walker_reset[] = {
    {"targetPosition", 12, 0, -1}, {"lookAtMovementTarget", 1, 1, -1}, {"keepDistance", 4, 0, -1},
    {"pathQueryCheck", 1, 0, -1},  {"maxIterations", 4, 0, -1},       {"checkFreePathToTarget", 1, 0, -1},
    {"queryScoreType", 1, 0, -1},  {"queryPriority", 1, 1, -1},       {"queryOptions", 2, 0, -1},
    {"leashCenter", 24, 0, -1},    {"leashLength", 4, 0, -1},
};
bool g_return_tried = false;
int64_t g_off_state = -1;                       // DynamicEnemy01BehaviorState.state (1 byte)
int64_t g_off_home = -1;                        // DynamicEnemy01BehaviorState.homeZonePosition (float3, 12 bytes)
int64_t g_off_target_valid = -1;                // DynamicEnemy01BehaviorState.movementTargetIsValid (1 byte)
int64_t g_off_move_target = -1;                 // DynamicEnemy01BehaviorState.movementTarget (float3, 12 bytes)
int64_t g_off_return_start = -1;                // DynamicEnemy01BehaviorState.returnHomeStartTime (keen::Time, 8 bytes)
bool g_investigate_tried = false;
int64_t g_off_susp_pos = -1;                    // DynamicEnemy01BehaviorState.awarenessData.lastSuspiciousPosition (WorldPosition, 24 bytes)
int64_t g_off_inv_state = -1;                   // DynamicEnemy01BehaviorState.investigateData.state (1 byte)
int64_t g_off_inv_next = -1;                    // DynamicEnemy01BehaviorState.investigateData.nextAllowedInvestigateTime (keen::Time, 8 bytes)
int64_t g_off_inv_flags = -1;                   // DynamicEnemy01BehaviorState.investigateData.flags (1 byte)
int64_t g_off_leash = -1;                       // EnemySettings.maxTargetDistanceToHomeZone (float, 4 bytes)
// The world's ECS time at this step's Pre (the core's tick_info: clock period x clock, docs/re/time.md), what enemy01's
// states read as "now" (server 41bef0566 0x6649b0: the same period and clock). A walk to a post starts with
// returnHomeStartTime = this (since 0.2.0-dev.33.2): ReturnHome's update gives the path walker 0.5 s from that time before
// a Stuck or TargetNotReachable answer ends the walk (0x13b96a); a 0 there ended it at the walker's first such answer.
// Written by brains_pre (tick), read by the stage (the slice's thread).
std::atomic<int64_t> g_now_ns{0};
std::string g_detail = "no villager combat bodies in this start";
std::mutex g_detail_mu;  // status() reads the detail on any thread

std::atomic<uint64_t> s_slices{0}, s_villager_slices{0}, s_unknown{0}, s_stage_writes{0}, s_pre_writes{0};
std::atomic<uint64_t> s_slot_misses{0};  // villagers the stage could not reach (no slot in kiln.world's view)
std::atomic<uint32_t> s_villagers{0}, s_on{0}, s_state{KILN_VILLAGER_BRAINS_OFF};

void detail(std::string text) {
    std::lock_guard lock(g_detail_mu);
    g_detail = std::move(text);
}

const char* state_name(uint32_t st) {
    switch (st) {
        case KILN_VILLAGER_BRAINS_OFF: return "off";
        case KILN_VILLAGER_BRAINS_WAITING: return "waiting";
        case KILN_VILLAGER_BRAINS_PENDING: return "pending";
        case KILN_VILLAGER_BRAINS_ACTIVE: return "active";
        case KILN_VILLAGER_BRAINS_FAILED: return "failed";
        default: return "unknown";
    }
}

// The world side the gate runs on: always the server world, of a dedicated server or of a client hosting it.
const char* side_name() {
    const bool has_side = g_api && g_api->size >= offsetof(KilnApi, side) + sizeof(g_api->side) && g_api->side;
    return !has_side ? "server world" : g_api->side() == KILN_SIDE_CLIENT ? "server world of a self-hosted client" : "server world of a dedicated server";
}

// Since 0.2.0-dev.32.3 (LL #52): kiln.log says why the gate is as it is, one line whenever its state or its reason changes
// (tick: the only writer of g_state and g_detail), never at a Pre that changes neither. Greppable "villagers.combat:".
void tell(uint32_t st, const char* what, const std::string& text) {
    if (st == KILN_VILLAGER_BRAINS_FAILED) KC_W("villagers.combat: brain gate %s (%s): %s", what, side_name(), text.c_str());
    else KC_I("villagers.combat: brain gate %s (%s): %s", what, side_name(), text.c_str());
}

void set_state(uint32_t st, std::string text) {
    if (st != g_state || text != g_detail) tell(st, state_name(st), text);
    g_state = st;
    s_state.store(st, std::memory_order_relaxed);
    detail(std::move(text));
}

bool has(const std::vector<KilnEntity>& v, KilnEntity e) { return std::binary_search(v.begin(), v.end(), e); }

// The world's ECS time now (tick): clock period x clock, as kiln.time's ecs_now; 0 without the core's tick_info or
// before the world's first step (then a walk starts as before 0.2.0-dev.33.2, with no grace).
int64_t ecs_now() {
    if (!g_api || g_api->size < offsetof(KilnApi, tick_info) + sizeof(g_api->tick_info) || !g_api->tick_info) return 0;
    KilnTickInfo t{};
    t.size = sizeof t;
    if (g_api->tick_info(&t) != KILN_OK || t.clock == 0) return 0;
    return t.clock_period * static_cast<int64_t>(t.clock);
}

// He has a combat body: a villager (DynamicActiveNpcState) with the enemy brain's per-entity state.
bool is_body(KilnEntity e) { return h_npc && component(e, h_npc) && component(e, H::Dyn); }

bool wanted(const Want& w) { return !w.owners.empty() && w.since < g_step; }

bool brain_on(KilnEntity e) {
    auto it = g_on.find(e);
    return it != g_on.end() && wanted(it->second) && !rules_ai_off(e);
}

bool is_nonzero(const uint8_t* p, size_t n) {
    for (size_t i = 0; i < n; ++i)
        if (p[i] != 0) return true;
    return false;
}

void resolve_walker_layout() {
    if (g_walker_tried) return;
    g_walker_tried = true;
    TypeInfo t;
    std::string err;
    if (!type_info("keen::ecs::DynamicPathWalker", &t, &err)) return;
    uint32_t off = 0, sz = 0;
    if (field_layout(t, "state", &off, &sz) && sz == 1) g_off_walker_state = static_cast<int64_t>(off);
    if (field_layout(t, "isWalkingActive", &off, &sz) && sz == 1) g_off_walking = static_cast<int64_t>(off);
    if (field_layout(t, "targetPosition", &off, &sz) && sz == 12) g_off_target = static_cast<int64_t>(off);
    if (field_layout(t, "lookAtTarget", &off, &sz) && sz == 12) g_off_look = static_cast<int64_t>(off);
    for (auto& r : g_walker_reset)
        if (field_layout(t, r.name, &off, &sz) && sz == r.size) r.off = static_cast<int64_t>(off);
}

// Once per process. A build whose layout lacks a field the walk to a post needs says so once in kiln.log: else
// villager_return_to_post answers UNAVAILABLE, VillagerCombat goes on without it, and a Hold quietly stays where he stands.
void resolve_return_layout() {
    resolve_walker_layout();
    if (g_return_tried) return;
    g_return_tried = true;
    TypeInfo t;
    std::string err;
    if (type_info("keen::ecs::DynamicEnemy01BehaviorState", &t, &err)) {
        uint32_t off = 0, sz = 0;
        if (field_layout(t, "state", &off, &sz) && sz == 1) g_off_state = static_cast<int64_t>(off);
        if (field_layout(t, "homeZonePosition", &off, &sz) && sz == 12) g_off_home = static_cast<int64_t>(off);
        if (field_layout(t, "movementTargetIsValid", &off, &sz) && sz == 1) g_off_target_valid = static_cast<int64_t>(off);
        if (field_layout(t, "movementTarget", &off, &sz) && sz == 12) g_off_move_target = static_cast<int64_t>(off);
        if (field_layout(t, "returnHomeStartTime", &off, &sz) && sz == 8) g_off_return_start = static_cast<int64_t>(off);
    }
    std::string missing;
    for (const auto& [off, name] : {std::pair{g_off_state, "state"}, std::pair{g_off_home, "homeZonePosition"},
                                    std::pair{g_off_target_valid, "movementTargetIsValid"},
                                    std::pair{g_off_move_target, "movementTarget"},
                                    std::pair{g_off_return_start, "returnHomeStartTime"}})
        if (off < 0) missing += (missing.empty() ? "DynamicEnemy01BehaviorState." : ", DynamicEnemy01BehaviorState.") + std::string(name);
    auto walker_field = [&](int64_t off, const char* name) {
        if (off < 0) missing += (missing.empty() ? "DynamicPathWalker." : ", DynamicPathWalker.") + std::string(name);
    };
    walker_field(g_off_walker_state, "state");
    walker_field(g_off_walking, "isWalkingActive");
    for (const auto& r : g_walker_reset) walker_field(r.off, r.name);
    if (!missing.empty())
        KC_W("villagers.combat: no walk to a post on this build (a Hold or an alarmed Watch stays where he stands): the "
             "game's layout has no %s",
             missing.c_str());
}

bool return_layout_ok() {
    for (const auto& r : g_walker_reset)
        if (r.off < 0) return false;
    return g_off_state >= 0 && g_off_home >= 0 && g_off_target_valid >= 0 && g_off_move_target >= 0 &&
           g_off_return_start >= 0 && g_off_walker_state >= 0 && g_off_walking >= 0;
}

// Resolved independently of return_layout_ok so a build without one of the Investigate fields never breaks ReturnToPost.
void resolve_investigate_layout() {
    resolve_return_layout();
    if (g_investigate_tried) return;
    g_investigate_tried = true;
    TypeInfo t;
    std::string err;
    uint32_t off = 0, sz = 0;
    if (type_info("keen::ecs::DynamicEnemy01BehaviorState", &t, &err)) {
        if (field_layout(t, "awarenessData.lastSuspiciousPosition", &off, &sz) && sz == 24)
            g_off_susp_pos = static_cast<int64_t>(off);
        if (field_layout(t, "investigateData.state", &off, &sz) && sz == 1)
            g_off_inv_state = static_cast<int64_t>(off);
        if (field_layout(t, "investigateData.nextAllowedInvestigateTime", &off, &sz) && sz == 8)
            g_off_inv_next = static_cast<int64_t>(off);
        if (field_layout(t, "investigateData.flags", &off, &sz) && sz == 1)
            g_off_inv_flags = static_cast<int64_t>(off);
    }
    if (type_info("keen::ecs::EnemySettings", &t, &err) &&
        field_layout(t, "maxTargetDistanceToHomeZone", &off, &sz) && sz == 4)
        g_off_leash = static_cast<int64_t>(off);
}

bool investigate_leash_layout_ok() {
    return g_off_state >= 0 && g_off_home >= 0 && g_off_target_valid >= 0 && g_off_susp_pos >= 0 &&
           g_off_inv_state >= 0 && g_off_inv_next >= 0 && g_off_inv_flags >= 0 && g_off_leash >= 0;
}

int64_t suppress_investigate_until(int64_t now, int64_t current) {
    const int64_t until = now > std::numeric_limits<int64_t>::max() - kInvestigateSuppressNs
                              ? std::numeric_limits<int64_t>::max()
                              : now + kInvestigateSuppressNs;
    return current > until ? current : until;
}

bool susp_beyond_leash(const int64_t susp[3], const float home[3], float leash) {
    if (!std::isfinite(leash) || leash <= 0.0f) return false;
    if (susp[0] == 0 && susp[1] == 0 && susp[2] == 0) return false;
    const double dx = fixed_to_m(susp[0]) - static_cast<double>(home[0]);
    const double dy = fixed_to_m(susp[1]) - static_cast<double>(home[1]);
    const double dz = fixed_to_m(susp[2]) - static_cast<double>(home[2]);
    const double limit = static_cast<double>(leash);
    return dx * dx + dy * dy + dz * dz > limit * limit;
}

bool fits(int64_t off, uint32_t len, uint32_t cap) {
    return off >= 0 && (!cap || static_cast<uint64_t>(off) + len <= cap);
}

// enemy01's Investigate state never reads EnemySettings.maxTargetDistanceToHomeZone, so a hit from beyond a guard's
// leash would otherwise send him running out past the leash to lastSuspiciousPosition. Clearing an out-of-leash
// suspicious position and setting nextAllowedInvestigateTime before enemy01's update prevents Investigate from starting
// (or finishes an active one cleanly via Investigate's own IsFinished -> ReturnHome path), while any later hit from
// inside the leash still zeroes nextAllowedInvestigateTime in enemy01's HitEvent handler immediately.
void apply_investigate_leash_pre(KilnEntity e) {
    resolve_investigate_layout();
    if (!investigate_leash_layout_ok()) return;
    uint32_t dn = 0, esn = 0;
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &dn));
    const auto* es = static_cast<const uint8_t*>(component(e, H::Settings, &esn));
    const int64_t off_en = rules_ai_switch_offset();
    if (!d || !dn || !es || !esn || !fits(off_en, 1, dn) || !fits(g_off_leash, 4, esn) || !fits(g_off_state, 1, dn) ||
        !fits(g_off_home, 12, dn) || !fits(g_off_target_valid, 1, dn) || !fits(g_off_susp_pos, 24, dn) ||
        !fits(g_off_inv_state, 1, dn) || !fits(g_off_inv_next, 8, dn) || !fits(g_off_inv_flags, 1, dn))
        return;
    uint8_t enabled = 0;
    float leash = 0.0f;
    int64_t susp[3] = {};
    float home[3] = {};
    if (!seh_read(d + off_en, &enabled, 1) || enabled != 1 || !seh_read(es + g_off_leash, &leash, 4) ||
        !seh_read(d + g_off_susp_pos, susp, 24) || !seh_read(d + g_off_home, home, 12) ||
        !susp_beyond_leash(susp, home, leash))
        return;
    uint8_t st = 0, flags = 0;
    int64_t cur_next = 0;
    if (!seh_read(d + g_off_state, &st, 1) || !seh_read(d + g_off_inv_flags, &flags, 1) ||
        !seh_read(d + g_off_inv_next, &cur_next, 8))
        return;
    static constexpr uint8_t kZero24[24] = {};
    const uint8_t cleared = static_cast<uint8_t>(flags & ~kInvestigateUrgentBit);
    const int64_t next = suppress_investigate_until(g_now_ns.load(std::memory_order_relaxed), cur_next);
    const uint8_t zero = 0;
    seh_write(d + g_off_susp_pos, kZero24, 24);
    seh_write(d + g_off_inv_flags, &cleared, 1);
    seh_write(d + g_off_inv_next, &next, 8);
    if (st == kStateInvestigate) {
        seh_write(d + g_off_inv_state, &zero, 1);
        seh_write(d + g_off_target_valid, &zero, 1);
    }
}

bool same_post(const float a[3], const float b[3]) {
    const float dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
    return dx * dx + dy * dy + dz * dz <= kSamePostSq;
}

void reset_value(const WalkerReset& r, uint8_t out[24]) {
    std::memset(out, 0, 24);
    out[0] = r.first;
}

// A partial reset can leave a civilian's old path query in force. Defer before touching the request or the brain.
bool walker_fits(uint32_t wn) {
    for (const auto& r : g_walker_reset)
        if (!fits(r.off, r.size, wn)) return false;
    return fits(g_off_walker_state, 1, wn) && fits(g_off_walking, 1, wn);
}

// enemy01's state change (SetState, server 41bef0566 0x12ce80 / client 598f0973 twin) does two things to the path walker
// on every change, whatever the states: its state = Unknown (0x16b230 / client 0x3c2720) and a reset of the walk request
// (0x16b1c0 / client 0x3c26b0) to g_walker_reset's values: no target, lookAtMovementTarget 1, queryPriority 1, the rest 0
// (keepDistance, pathQueryCheck, maxIterations, checkFreePathToTarget, queryScoreType, queryOptions, leashCenter and
// leashLength). A state written directly skips both, so the walk would ask path_walking's query with what the walker's
// last user left there. The villager side's own requests set other values (server 0x1ef3a0: queryScoreType 7; 0x1eeb89:
// maxIterations 2000 to 10000 and queryOptions bits), and his enemy brain sits in Idle, with no state change, while he
// lives his own life (between a Watch's alarms, or a Stand and a later order). True (stage) when a byte differs.
bool walker_differs(const uint8_t* pw) {
    if (pw[g_off_walker_state] != kWalkerStateUnknown) return true;
    for (const auto& r : g_walker_reset) {
        uint8_t v[24];
        reset_value(r, v);
        if (std::memcmp(pw + r.off, v, r.size) != 0) return true;
    }
    return false;
}

// Writes the walker as enemy01's state change leaves it (above): through seh_write on the tick (Pre), straight into the
// slice's slot in the stage (marked by the caller).
bool walker_as_state_change(uint8_t* pw, bool seh) {
    auto put = [&](int64_t off, const uint8_t* v, uint32_t len) {
        if (seh) return seh_write(pw + off, v, len);
        std::memcpy(pw + off, v, len);
        return true;
    };
    const uint8_t unknown = kWalkerStateUnknown;
    for (const auto& r : g_walker_reset) {
        uint8_t v[24];
        reset_value(r, v);
        if (!put(r.off, v, r.size)) return false;
    }
    return put(g_off_walker_state, &unknown, 1);
}

// Pre-write fallback (tick, no slice running) when the enemy01 stage is not yet active. Returns true once handled
// (entered ReturnHome, updated target, already walking to this post, or in Combat). Returns false while deferred
// (e.g., Invalid/Start on the brain's first step so Start initializes the brain cleanly before ReturnHome runs).
bool apply_return_pre(KilnEntity e, const float post[3]) {
    resolve_return_layout();
    if (!return_layout_ok()) return false;
    uint32_t dn = 0;
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &dn));
    if (!d || !dn || !fits(g_off_state, 1, dn) || !fits(g_off_home, 12, dn) || !fits(g_off_target_valid, 1, dn) ||
        !fits(g_off_move_target, 12, dn) || !fits(g_off_return_start, 8, dn))
        return false;
    // The switch write can fail while the civilian's walker is still active. A request waits
    // for the actual enemy brain, even if its owner already wants it on.
    const int64_t off = rules_ai_switch_offset();
    uint8_t enabled = 0, st = 0;
    if (!fits(off, 1, dn) || !seh_read(d + off, &enabled, 1) || enabled != 1 ||
        !seh_read(d + g_off_state, &st, 1))
        return false;
    if (st == kStateCombat) return true;
    if (st == kStateReturnHome) {
        uint8_t valid = 0;
        float cur_target[3] = {}, cur_home[3] = {};
        if (seh_read(d + g_off_target_valid, &valid, 1) && valid &&
            seh_read(d + g_off_move_target, cur_target, 12) && seh_read(d + g_off_home, cur_home, 12) &&
            same_post(cur_target, post) && same_post(cur_home, post))
            return true;
    } else if (st != kStateIdle && st != kStateWaitAtHome) {
        return false;
    }
    uint32_t wn = 0;
    auto* pw = static_cast<uint8_t*>(component(e, H::PathWalker, &wn));
    // Pre has live component sizes, unlike a slice whose reflected size may be unknown. The switch's
    // attempt to wake a dormant walker may have failed. Leave the request pending until it is active.
    uint8_t walking = 0;
    if (!pw || !wn || !walker_fits(wn) || !seh_read(pw + g_off_walking, &walking, 1) || !walking ||
        !walker_as_state_change(pw, /*seh=*/true))
        return false;
    const uint8_t ret = kStateReturnHome, one = 1;
    const int64_t start = ecs_now();  // no start delay, and the walk's 0.5 s give-up counts from now (g_now_ns)
    // A retarget is already in ReturnHome. Publish the new destination only after the start time has
    // landed, or a retry can mistake a partial update for a walk already under way.
    if (!seh_write(d + g_off_return_start, &start, 8) || !seh_write(d + g_off_home, post, 12) ||
        !seh_write(d + g_off_move_target, post, 12) || !seh_write(d + g_off_target_valid, &one, 1) ||
        !seh_write(d + g_off_state, &ret, 1))
        return false;
    return true;
}

// Tick, no slice running: an order that no longer holds the post ends his walk there. enemy01 goes on in ReturnHome
// toward movementTarget whatever his home zone or guard target becomes (ReturnHome's update reads only movementTarget,
// and HandleCondition has no way out of it but Combat, a finished walk or a death), so a Hold changed to an Escort, or a
// Stand and a later order, would first finish the old walk. As ReturnHome's own exit (server 0x13b83e / client
// 0x37e20e) leaves it: movementTargetIsValid 0 and a zero DynamicPathWalker.targetPosition (path_walking's zero-target
// branch then stops the walker); and Idle, whose exit does nothing and whose enter only draws its idle timers. Only a
// walk to his home zone (movementTarget == homeZonePosition): it is read before the order's home goes.
void end_return_walk(KilnEntity e) {
    resolve_return_layout();
    if (!return_layout_ok()) return;
    uint32_t dn = 0;
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &dn));
    if (!d || !dn || !fits(g_off_state, 1, dn) || !fits(g_off_home, 12, dn) || !fits(g_off_target_valid, 1, dn) ||
        !fits(g_off_move_target, 12, dn))
        return;
    uint8_t st = 0;
    float target[3] = {}, home[3] = {};
    if (!seh_read(d + g_off_state, &st, 1) || st != kStateReturnHome) return;
    if (!seh_read(d + g_off_move_target, target, 12) || !seh_read(d + g_off_home, home, 12) || !same_post(target, home))
        return;
    const uint8_t idle = kStateIdle, zero = 0;
    if (!seh_write(d + g_off_target_valid, &zero, 1) || !seh_write(d + g_off_state, &idle, 1)) return;
    uint32_t wn = 0;
    auto* pw = static_cast<uint8_t*>(component(e, H::PathWalker, &wn));
    static constexpr uint8_t kZero[12] = {};
    if (pw && wn && g_off_target >= 0 && fits(g_off_target, 12, wn)) seh_write(pw + g_off_target, kZero, 12);
}

// When enemy01 switches from on to off (downed, standing down, AI switch off), enemy01 skips its update and never
// runs its per-tick target reset (BehaviorUpdate / Guard Exit). Zeroing DynamicPathWalker.targetPosition and
// lookAtTarget lets path_walking's zero-target branch cleanly clear SteeringAgent.active, desiredVelocity,
// DynamicPathFinder.targetPosition, ActorInput.locomotionSpeed and DynamicPathWalker.state to Idle on the same step,
// without clearing isWalkingActive (which enemy01 never writes back to 1).
void stop_walker(KilnEntity e) {
    resolve_walker_layout();
    if (g_off_target < 0 && g_off_look < 0) return;
    uint32_t n = 0;
    auto* pw = static_cast<uint8_t*>(component(e, H::PathWalker, &n));
    if (!pw) return;
    static constexpr uint8_t kZero[12] = {};
    auto zero_vec = [&](int64_t off) {
        if (off < 0 || static_cast<uint64_t>(off) + 12 > n) return;
        uint8_t cur[12] = {};
        if (seh_read(pw + off, cur, 12) && is_nonzero(cur, 12)) seh_write(pw + off, kZero, 12);
    };
    zero_vec(g_off_target);
    zero_vec(g_off_look);
}

// enemy01 never writes DynamicPathWalker.isWalkingActive (it relies on the component default of 1), whereas
// npc_active_behavior clears it to 0 when a civilian villager goes dormant (>= 150 m away). Ensure it is 1 whenever
// enemy01 is enabled so path_walking does not bail out to Idle and freeze MoveTo / Guard.
void enable_walker(KilnEntity e) {
    resolve_walker_layout();
    if (g_off_walking < 0) return;
    uint32_t n = 0;
    auto* pw = static_cast<uint8_t*>(component(e, H::PathWalker, &n));
    uint8_t active = 0;
    const uint8_t one = 1;
    if (pw && static_cast<uint64_t>(g_off_walking) < n && seh_read(pw + g_off_walking, &active, 1) && active == 0)
        seh_write(pw + g_off_walking, &one, 1);
}

// The switch now, written when it differs (tick: no slice runs). True when it wrote.
bool write_switch(KilnEntity e, bool on) {
    const int64_t off = rules_ai_switch_offset();
    if (off < 0) return false;
    uint32_t n = 0;
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &n));
    if (!d || static_cast<uint64_t>(off) >= n) return false;
    uint8_t v = 0;
    const uint8_t want = on ? 1 : 0;
    if (!seh_read(d + off, &v, 1)) return false;
    if (v == want) {
        if (on) enable_walker(e);
        return false;
    }
    if (!seh_write(d + off, &want, 1)) return false;
    if (on) enable_walker(e);
    else stop_walker(e);
    return true;
}

// Tick, no slice running: drop return requests that a previous step's slice already applied or dismissed.
void prune_done_returns() {
    const List* cur = g_live.load(std::memory_order_acquire);
    if (!cur || !cur->return_done) return;
    for (size_t i = 0; i < cur->returns.size(); ++i) {
        if (cur->return_done[i].load(std::memory_order_acquire) == 0) continue;
        auto it = g_returns.find(cur->returns[i].entity);
        if (it != g_returns.end() && it->second.gen == cur->returns[i].gen) g_returns.erase(it);
    }
}

// Tick, no slice running: the stage's list from g_on, g_bodies and g_returns (swapped only when it changed).
void publish() {
    prune_done_returns();
    auto next = std::make_unique<List>();
    for (const auto& [e, w] : g_on)
        if (wanted(w) && !rules_ai_off(e)) next->on.push_back(e);
    std::sort(next->on.begin(), next->on.end());
    next->bodies = g_bodies;
    for (const auto& [e, r] : g_returns)
        if (has(next->on, e)) next->returns.push_back(ReturnItem{e, {r.post[0], r.post[1], r.post[2]}, r.gen});
    std::sort(next->returns.begin(), next->returns.end(),
              [](const ReturnItem& a, const ReturnItem& b) { return a.entity < b.entity; });
    const List* cur = g_live.load(std::memory_order_acquire);
    s_on.store(static_cast<uint32_t>(next->on.size()), std::memory_order_relaxed);
    if (cur && cur->on == next->on && cur->bodies == next->bodies && cur->returns == next->returns) return;
    if (!next->returns.empty()) {
        next->return_done = std::make_unique<std::atomic<uint8_t>[]>(next->returns.size());
        for (size_t i = 0; i < next->returns.size(); ++i) next->return_done[i].store(0, std::memory_order_relaxed);
    }
    const List* old = g_live.exchange(next.release(), std::memory_order_acq_rel);
    delete g_retired[1];
    g_retired[1] = g_retired[0];
    g_retired[0] = old;
}

void forget_all() {
    g_on.clear();
    g_returns.clear();
    g_bodies.clear();
    g_scanned = false;
    g_last_scan = 0;
    s_villagers.store(0, std::memory_order_relaxed);
    publish();
}

// ---- the stage (the slice's thread) ----

struct SliceCtx {
    KilnGameSlice* slice;
    const List* list;
    bool villagers;  // the slice's archetype has DynamicActiveNpcState
    int64_t off;
    int64_t off_walking;
    int64_t off_target;
    int64_t off_look;
    int64_t off_state;
    int64_t off_home;
    int64_t off_target_valid;
    int64_t off_move_target;
    int64_t off_return_start;
    bool return_ok;
    int64_t off_susp_pos;
    int64_t off_inv_state;
    int64_t off_inv_next;
    int64_t off_inv_flags;
    int64_t off_leash;
    bool investigate_ok;
};

int find_return(const List* list, KilnEntity e) {
    if (!list || list->returns.empty()) return -1;
    auto it = std::lower_bound(list->returns.begin(), list->returns.end(), e,
                               [](const ReturnItem& item, KilnEntity id) { return item.entity < id; });
    if (it == list->returns.end() || it->entity != e) return -1;
    return static_cast<int>(it - list->returns.begin());
}

uint32_t KILN_CALL each(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto& c = *static_cast<SliceCtx*>(user);
    if (!c.villagers && !(c.list && has(c.list->bodies, e))) return 0;
    const uint8_t want = c.list && has(c.list->on, e) ? 1 : 0;
    uint32_t n = 0;
    uint8_t writable = 0;
    auto* d = static_cast<uint8_t*>(W->game_slice_slot(c.slice, iter, g_list, g_slot, &n, &writable));
    if (!d || !writable || (n && static_cast<uint64_t>(c.off) >= n)) {
        s_slot_misses.fetch_add(1, std::memory_order_relaxed);  // Pre takes it as a failed stage
        return 1;
    }
    const bool flipped = d[c.off] != want;
    bool marked_dyn = false;
    if (flipped) {
        W->game_slice_mark(c.slice, iter, g_list, g_slot);
        marked_dyn = true;
        d[c.off] = want;
        s_stage_writes.fetch_add(1, std::memory_order_relaxed);
    }
    if (want == 1) {
        uint8_t* pw = nullptr;
        uint32_t wn = 0;
        uint8_t ww = 0;
        bool marked_walker = false;
        if (g_walker_list >= 0) {
            pw = static_cast<uint8_t*>(W->game_slice_slot(c.slice, iter, g_walker_list, g_walker_slot, &wn, &ww));
            if (pw && ww && c.off_walking >= 0 && (!wn || static_cast<uint64_t>(c.off_walking) < wn) && pw[c.off_walking] == 0) {
                W->game_slice_mark(c.slice, iter, g_walker_list, g_walker_slot);
                marked_walker = true;
                pw[c.off_walking] = 1;
            }
        }
        if (c.investigate_ok && g_settings_list >= 0 && fits(c.off_state, 1, n) && fits(c.off_home, 12, n) &&
            fits(c.off_target_valid, 1, n) && fits(c.off_susp_pos, 24, n) && fits(c.off_inv_state, 1, n) &&
            fits(c.off_inv_next, 8, n) && fits(c.off_inv_flags, 1, n)) {
            uint32_t esn = 0;
            uint8_t esw = 0;
            const auto* es =
                static_cast<const uint8_t*>(W->game_slice_slot(c.slice, iter, g_settings_list, g_settings_slot, &esn, &esw));
            if (es && fits(c.off_leash, 4, esn)) {
                float leash = 0.0f;
                int64_t susp[3] = {};
                float home[3] = {};
                std::memcpy(&leash, es + c.off_leash, 4);
                std::memcpy(susp, d + c.off_susp_pos, 24);
                std::memcpy(home, d + c.off_home, 12);
                if (susp_beyond_leash(susp, home, leash)) {
                    if (!marked_dyn) {
                        W->game_slice_mark(c.slice, iter, g_list, g_slot);
                        marked_dyn = true;
                    }
                    std::memset(d + c.off_susp_pos, 0, 24);
                    d[c.off_inv_flags] = static_cast<uint8_t>(d[c.off_inv_flags] & ~kInvestigateUrgentBit);
                    int64_t cur_next = 0;
                    std::memcpy(&cur_next, d + c.off_inv_next, 8);
                    const int64_t next = suppress_investigate_until(g_now_ns.load(std::memory_order_relaxed), cur_next);
                    std::memcpy(d + c.off_inv_next, &next, 8);
                    if (d[c.off_state] == kStateInvestigate) {
                        d[c.off_inv_state] = 0;
                        d[c.off_target_valid] = 0;
                    }
                }
            }
        }
        const int ridx = find_return(c.list, e);
        if (ridx >= 0 && c.return_ok && c.list->return_done &&
            c.list->return_done[ridx].load(std::memory_order_acquire) == 0 &&
            fits(c.off_state, 1, n) && fits(c.off_home, 12, n) && fits(c.off_target_valid, 1, n) &&
            fits(c.off_move_target, 12, n) && fits(c.off_return_start, 8, n)) {
            const float* post = c.list->returns[ridx].post;
            const uint8_t st = d[c.off_state];
            bool write_return = false;
            bool consumed = false;
            if (st == kStateCombat) {
                consumed = true;  // never pull a villager out of Combat; TargetLost returns him to homeZonePosition
            } else if (st == kStateReturnHome) {
                float cur_target[3] = {}, cur_home[3] = {};
                std::memcpy(cur_target, d + c.off_move_target, 12);
                std::memcpy(cur_home, d + c.off_home, 12);
                if (d[c.off_target_valid] != 0 && same_post(cur_target, post) && same_post(cur_home, post)) {
                    consumed = true;  // already walking to this post: do not disturb DynamicPathWalker
                } else {
                    write_return = true;
                    consumed = true;
                }
            } else if (st == kStateIdle || st == kStateWaitAtHome) {
                write_return = true;
                consumed = true;
            }
            if (write_return) {
                if (!pw || !ww || !walker_fits(wn)) return 0;
                if (!marked_dyn) W->game_slice_mark(c.slice, iter, g_list, g_slot);
                if (walker_differs(pw)) {
                    if (!marked_walker) W->game_slice_mark(c.slice, iter, g_walker_list, g_walker_slot);
                    walker_as_state_change(pw, /*seh=*/false);
                }
                std::memcpy(d + c.off_home, post, 12);
                std::memcpy(d + c.off_move_target, post, 12);
                d[c.off_target_valid] = 1;
                const int64_t start = g_now_ns.load(std::memory_order_relaxed);  // this step's Pre: see g_now_ns
                std::memcpy(d + c.off_return_start, &start, 8);
                d[c.off_state] = kStateReturnHome;
            }
            if (consumed) c.list->return_done[ridx].store(1, std::memory_order_release);
        }
        return 0;
    }
    if (g_walker_list < 0) return 0;
    if (!flipped || (c.off_target < 0 && c.off_look < 0)) return 0;
    uint32_t wn = 0;
    uint8_t ww = 0;
    auto* pw = static_cast<uint8_t*>(W->game_slice_slot(c.slice, iter, g_walker_list, g_walker_slot, &wn, &ww));
    if (!pw || !ww) return 0;
    const bool clear_target =
        c.off_target >= 0 && (!wn || static_cast<uint64_t>(c.off_target) + 12 <= wn) && is_nonzero(pw + c.off_target, 12);
    const bool clear_look =
        c.off_look >= 0 && (!wn || static_cast<uint64_t>(c.off_look) + 12 <= wn) && is_nonzero(pw + c.off_look, 12);
    if (clear_target || clear_look) {
        W->game_slice_mark(c.slice, iter, g_walker_list, g_walker_slot);
        if (clear_target) std::memset(pw + c.off_target, 0, 12);
        if (clear_look) std::memset(pw + c.off_look, 0, 12);
    }
    return 0;
}

void KILN_CALL stage(KilnGameSlice* slice, void*) {
    if (!slice || slice->world_kind != KILN_WORLD_SERVER || !slice->count) return;
    s_slices.fetch_add(1, std::memory_order_relaxed);
    SliceCtx c{slice, g_live.load(std::memory_order_acquire), false, rules_ai_switch_offset(), g_off_walking, g_off_target,
               g_off_look, g_off_state, g_off_home, g_off_target_valid, g_off_move_target, g_off_return_start,
               return_layout_ok(), g_off_susp_pos, g_off_inv_state, g_off_inv_next, g_off_inv_flags, g_off_leash,
               investigate_leash_layout_ok()};
    if (c.off < 0) return;
    uintptr_t layout = 0;
    if (W->game_slice_archetype(slice, &layout) == KILN_OK) {
        c.villagers = W->game_archetype_has(KILN_WORLD_SERVER, layout, h_npc) == 1;
        if (!c.villagers) return;  // enemies: never touched
        s_villager_slices.fetch_add(1, std::memory_order_relaxed);
    } else {
        s_unknown.fetch_add(1, std::memory_order_relaxed);
        if (!c.list || c.list->bodies.empty()) return;
    }
    W->game_slice_iterate(slice, &each, &c);
}

// ---- tick ----

bool wraps_api() {
    return W && W->header.size >= offsetof(KilnWorldApi, game_slice_archetype) + sizeof(void*) && W->game_program_find &&
           W->game_program_list && W->game_program_wrap && W->game_wrap_info && W->game_slice_iterate && W->game_slice_slot &&
           W->game_slice_mark && W->game_slice_archetype && W->game_archetype_has;
}

bool find_slot(int32_t index) {
    bool found_brain = false;
    g_walker_list = -1;
    g_walker_slot = -1;
    g_settings_list = -1;
    g_settings_slot = -1;
    for (int32_t l : {int32_t(KILN_GAME_LIST_WRITE), int32_t(KILN_GAME_LIST_WRITE_OPT)}) {
        KilnStr names[64]{};
        const int32_t n = W->game_program_list(KILN_WORLD_SERVER, index, l, names, 64);
        for (int32_t i = 0; i < n && i < 64; ++i) {
            if (!found_brain && (sv(names[i]) == kBrain || sv(names[i]) == "keen::ecs::DynamicEnemy01BehaviorState")) {
                g_list = l;
                g_slot = i;
                found_brain = true;
            } else if (g_walker_list < 0 && (sv(names[i]) == kPathWalker || sv(names[i]) == "keen::ecs::DynamicPathWalker")) {
                g_walker_list = l;
                g_walker_slot = i;
            }
        }
    }
    for (int32_t l : {int32_t(KILN_GAME_LIST_READ), int32_t(KILN_GAME_LIST_READ_OPT)}) {
        KilnStr names[64]{};
        const int32_t n = W->game_program_list(KILN_WORLD_SERVER, index, l, names, 64);
        for (int32_t i = 0; i < n && i < 64; ++i) {
            if (g_settings_list < 0 && (sv(names[i]) == kSettings || sv(names[i]) == "keen::ecs::EnemySettings")) {
                g_settings_list = l;
                g_settings_slot = i;
            }
        }
    }
    return found_brain;
}

void ask_for_stage() {
    if (!wraps_api()) {
        set_state(KILN_VILLAGER_BRAINS_FAILED, "kiln.world has no program wraps here (an older kiln.world): Pre writes only");
        return;
    }
    const int32_t index = W->game_program_find(KILN_WORLD_SERVER, kstr(kProgram));
    if (index < 0) {
        set_state(KILN_VILLAGER_BRAINS_WAITING, "waiting for the server world's program directory: Pre writes meanwhile");
        return;
    }
    if (!find_slot(index)) {
        set_state(KILN_VILLAGER_BRAINS_FAILED, "enemy01 does not write DynamicEnemy01BehaviorState on this build: Pre writes only");
        return;
    }
    resolve_return_layout();
    resolve_investigate_layout();
    const KilnResult rc = W->game_program_wrap(g_owner, KILN_WORLD_SERVER, index, KILN_WRAP_BEFORE, kPriority, &stage, nullptr, &g_wrap);
    if (rc != KILN_OK || !g_wrap) {
        g_wrap = 0;
        set_state(KILN_VILLAGER_BRAINS_FAILED, "kiln.world refused the Before stage on enemy01 (" + std::to_string(rc) + "): Pre writes only");
        return;
    }
    set_state(KILN_VILLAGER_BRAINS_PENDING, "the Before stage on enemy01 is asked for (applied in a coming Pre): Pre writes meanwhile");
}

void follow_stage() {
    if (!g_wrap) return;
    KilnGameWrapInfo info{};
    info.size = sizeof info;
    const bool known = W->game_wrap_info(g_wrap, &info) == KILN_OK;
    info.detail[sizeof info.detail - 1] = 0;
    // Since 0.2.0-dev.32.3 (LL #52): an ACTIVE stage's detail is kiln.world's word on why enemy01 has no slot view; then the
    // stage can reach no villager's switch, and the gate says so at once, in kiln.world's words, before a villager slice misses
    const bool no_view = known && info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK &&
                         std::strncmp(info.detail, kNoView, sizeof kNoView - 1) == 0;
    if (no_view || s_slot_misses.load(std::memory_order_relaxed)) {
        // the stage cannot reach a villager's switch: fail closed (Pre writes again, villagers.combat goes off)
        set_state(KILN_VILLAGER_BRAINS_FAILED,
                  no_view ? std::string("enemy01's Before stage: ") + info.detail + ": Pre writes only"
                          : "the Before stage on enemy01 cannot reach DynamicEnemy01BehaviorState (kiln.world's view of the program "
                            "differs): Pre writes only");
        return;
    }
    if (!known) return;
    if (info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK) {
        set_state(KILN_VILLAGER_BRAINS_ACTIVE, "the Before stage on enemy01 gates every villager's enemy brain");
    } else if (info.state == KILN_WRAP_PENDING) {
        set_state(KILN_VILLAGER_BRAINS_PENDING, "the Before stage on enemy01 waits for the world's next Pre: Pre writes meanwhile");
    } else {
        info.detail[sizeof info.detail - 1] = 0;
        set_state(KILN_VILLAGER_BRAINS_FAILED, std::string("kiln.world stopped the Before stage on enemy01 (") + info.detail + "): Pre writes only");
        g_wrap = 0;
    }
}

// Empty when kiln.content made villager combat bodies in this start, else why not (its row, in words).
std::string no_bodies_why() {
    if (!g_caps || !g_caps->find) return "kiln.caps is not here to read kiln.content's row villagers.combat.body";
    KilnCapRow row{};
    row.size = sizeof row;
    if (g_caps->find(kstr(kBodyRow), &row) != KILN_OK) return "kiln.content's row villagers.combat.body is not reported";
    if (row.state == KILN_CAP_AVAILABLE) return std::string();
    std::string why = "kiln.content's row villagers.combat.body is off";
    if (row.text.ptr && row.text.len) why += ": " + std::string(row.text.ptr, row.text.len);
    return why;
}

void scan() {
    g_last_scan = g_step;
    g_scanned = true;
    std::vector<KilnEntity> found;
    if (W && W->find && h_npc) {
        uint32_t count = 0;
        std::vector<KilnEntity> all(256);
        KilnResult rc = W->find(h_npc, all.data(), static_cast<uint32_t>(all.size()), &count);
        if (rc == KILN_ERR_BUFFER_TOO_SMALL && count > all.size()) {
            all.resize(count + 64);
            rc = W->find(h_npc, all.data(), static_cast<uint32_t>(all.size()), &count);
        }
        if (rc == KILN_OK)
            for (uint32_t i = 0; i < count && i < all.size(); ++i)
                if (component(all[i], H::Dyn)) found.push_back(all[i]);
    }
    std::sort(found.begin(), found.end());
    if (found != g_bodies) g_dirty = true;
    g_bodies = std::move(found);
    s_villagers.store(static_cast<uint32_t>(g_bodies.size()), std::memory_order_relaxed);
    // owners of brains and return requests whose villager is gone
    for (auto it = g_on.begin(); it != g_on.end();) {
        if (!entity_exists(it->first)) {
            it = g_on.erase(it);
            g_dirty = true;
        } else {
            ++it;
        }
    }
    for (auto it = g_returns.begin(); it != g_returns.end();) {
        if (!entity_exists(it->first)) {
            it = g_returns.erase(it);
            g_dirty = true;
        } else {
            ++it;
        }
    }
}

}  // namespace

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) { brains_world_event(ev); }

void brains_init(const KilnApi* api) {
    W = static_cast<const KilnWorldApi*>(api->service(kstr(KILN_WORLD_SERVICE), 1));
    g_caps = static_cast<const KilnCapsApi*>(api->service(kstr(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (W && W->component_hash) h_npc = W->component_hash(kstr("DynamicActiveNpcState"));
    KilnHandle h = 0;
    if (api->size >= offsetof(KilnApi, subscribe_world) + sizeof(api->subscribe_world) && api->subscribe_world)
        api->subscribe_world(g_owner, &on_world, nullptr, &h);
}

void brains_pre() {
    if (!world()) return;
    g_now_ns.store(ecs_now(), std::memory_order_relaxed);
    if (g_armed < 0) {
        const std::string no_bodies = no_bodies_why();
        g_armed = no_bodies.empty() ? 1 : 0;
        if (!g_armed) {
            // not armed in this world (the state is left as it is): said once while the reason stays
            std::string text = "no villager combat bodies in this start (" + no_bodies + ")";
            if (text != g_detail) {
                tell(KILN_VILLAGER_BRAINS_OFF, "not armed", text);  // Info: a start without bodies is no fault
                detail(std::move(text));
            }
        } else if (rules_ai_switch_offset() < 0) {
            g_armed = 0;
            set_state(KILN_VILLAGER_BRAINS_OFF, "the AI switch's field (DynamicEnemy01BehaviorState.enabled) is not known: no gate");
        } else if (g_armed && !h_npc) {
            g_armed = 0;
            set_state(KILN_VILLAGER_BRAINS_OFF, "kiln.world does not name DynamicActiveNpcState: no gate");
        } else if (g_armed && g_state == KILN_VILLAGER_BRAINS_OFF) {
            set_state(KILN_VILLAGER_BRAINS_WAITING, "villager combat bodies in this start: every villager's enemy brain is off until an order");
        }
    }
    if (g_armed != 1) return;
    // the stage once (kiln.world keeps it for the next server world of this process); a refusal is final
    if (!g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) ask_for_stage();
    if (g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) follow_stage();
    const bool active = g_state == KILN_VILLAGER_BRAINS_ACTIVE;
    // Pre looks for villagers at each Pre while the stage waits or is pending (a world's first steps: Pre writes alone, and
    // a villager loaded or made then must not start a step with his brain on), every 25 steps once kiln.world refused the
    // stage (a villager made later may run his brain for those steps: villagers.combat is off then), every 250 once it runs
    const uint64_t every = active ? kScanStepsActive : g_state == KILN_VILLAGER_BRAINS_FAILED ? kScanStepsFailed : 1;
    if (!g_scanned || g_step - g_last_scan >= every) scan();
    // the stage writes the switch before every enemy01 update; until it runs, Pre does (no slice runs now)
    if (!active) {
        // The last active slice may already have handled a post before the wrap stopped.
        // Retire those generations before the fallback sees the queue.
        prune_done_returns();
        for (KilnEntity e : g_bodies) {
            const bool on = brain_on(e);
            if (write_switch(e, on)) s_pre_writes.fetch_add(1, std::memory_order_relaxed);
            if (on) apply_investigate_leash_pre(e);
        }
        for (auto it = g_returns.begin(); it != g_returns.end();) {
            if (brain_on(it->first) && apply_return_pre(it->first, it->second.post)) it = g_returns.erase(it);
            else ++it;
        }
    }
    publish();  // swapped only when it changed (an owner, a body, an AI switch layer, a pending return)
    g_dirty = false;
}

bool brains_switch_for(KilnEntity e) { return g_armed != 1 || !is_body(e) || brain_on(e); }

void brains_stop_walker(KilnEntity e) { stop_walker(e); }

void brains_release_owner(KilnOwner owner) {
    bool any = false;
    for (auto it = g_on.begin(); it != g_on.end();) {
        auto& o = it->second.owners;
        const size_t before = o.size();
        std::erase(o, owner);
        any |= o.size() != before;
        if (o.empty()) {
            if (before) {
                // Match villager_brain(off). A post may have been queued by a different caller.
                g_returns.erase(it->first);
                write_switch(it->first, false);
            }
            it = g_on.erase(it);
        } else {
            ++it;
        }
    }
    for (auto it = g_returns.begin(); it != g_returns.end();) {
        if (it->second.owner == owner) {
            it = g_returns.erase(it);
            any = true;
        } else {
            ++it;
        }
    }
    if (any && on_tick()) publish();
}

void brains_world_event(const KilnWorldEvent* ev) {
    if (!ev || ev->kind != KILN_WORLD_SERVER) return;
    if (ev->event == KILN_WORLD_STOPPING) {
        forget_all();
        g_armed = -1;
        if (g_state != KILN_VILLAGER_BRAINS_OFF && g_state != KILN_VILLAGER_BRAINS_FAILED)
            // kiln.world keeps the stage and applies it again, by name, in the next server world
            set_state(g_wrap ? KILN_VILLAGER_BRAINS_PENDING : KILN_VILLAGER_BRAINS_WAITING, "the server world stops: no villager is known");
    }
}

KilnResult KILN_CALL villager_brain_api(KilnOwner owner, KilnEntity e, uint32_t on) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    if (!owner || !e) return KILN_ERR_INVALID_ARGUMENT;
    if (on && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retiring)
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    if (g_armed < 0) brains_pre();  // a call before the world's first Pre (nothing runs yet): decide now
    if (g_armed != 1 || !is_body(e)) return KILN_ERR_UNAVAILABLE;
    auto& w = g_on[e];
    std::erase(w.owners, owner);
    if (on) {
        // counts from the next Pre (see the top): a brain on already stays on
        if (!wanted(w)) w.since = g_step;
        w.owners.push_back(owner);
    }
    if (w.owners.empty()) {
        g_on.erase(e);
        g_returns.erase(e);
    }
    if (!has(g_bodies, e)) {
        g_bodies.insert(std::lower_bound(g_bodies.begin(), g_bodies.end(), e), e);
        s_villagers.store(static_cast<uint32_t>(g_bodies.size()), std::memory_order_relaxed);
    }
    write_switch(e, brain_on(e));  // an off now (the stage writes the same); an on is the next Pre's
    publish();
    return KILN_OK;
}

KilnResult KILN_CALL villager_return_to_post_api(KilnOwner owner, KilnEntity e, const KilnVec3* post) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    if (!owner || !e) return KILN_ERR_INVALID_ARGUMENT;
    if (!post) {
        auto it = g_returns.find(e);
        if (it != g_returns.end() && it->second.owner == owner) {
            g_returns.erase(it);
            publish();
        }
        if (g_armed == 1 && is_body(e)) end_return_walk(e);
        return KILN_OK;
    }
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    // The ABI accepts doubles, but both homeZonePosition and movementTarget are float3.
    for (double v : {post->x, post->y, post->z})
        if (!std::isfinite(v) || std::abs(v) > std::numeric_limits<float>::max()) return KILN_ERR_INVALID_ARGUMENT;
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    if (g_armed < 0) brains_pre();
    if (g_armed != 1 || !is_body(e)) return KILN_ERR_UNAVAILABLE;
    resolve_return_layout();
    if (!return_layout_ok()) return KILN_ERR_UNAVAILABLE;
    g_returns[e] = ReturnReq{owner, {static_cast<float>(post->x), static_cast<float>(post->y), static_cast<float>(post->z)}, ++g_return_gen};
    publish();
    return KILN_OK;
}

KilnResult KILN_CALL villager_brains_status_api(KilnVillagerBrainsStatus* out) {
    if (!out || out->size < 8) return KILN_ERR_INVALID_ARGUMENT;
    KilnVillagerBrainsStatus s{};
    s.size = sizeof s;
    s.state = s_state.load(std::memory_order_relaxed);
    s.villagers = s_villagers.load(std::memory_order_relaxed);
    s.on = s_on.load(std::memory_order_relaxed);
    s.slices = s_slices.load(std::memory_order_relaxed);
    s.villager_slices = s_villager_slices.load(std::memory_order_relaxed);
    s.unknown_slices = s_unknown.load(std::memory_order_relaxed);
    s.stage_writes = s_stage_writes.load(std::memory_order_relaxed);
    s.pre_writes = s_pre_writes.load(std::memory_order_relaxed);
    {
        std::lock_guard lock(g_detail_mu);
        std::snprintf(s.detail, sizeof s.detail, "%s", g_detail.c_str());
    }
    const uint32_t keep = out->size;
    std::memcpy(out, &s, std::min<size_t>(keep, sizeof s));
    out->size = keep;
    return KILN_OK;
}

}  // namespace kcr
