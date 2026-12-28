// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.combat registers the Gate's creatureState kind: gate_binder.cpp, creature_state.h)
// gate: raw-function validates combat/FallEntityId call-target anchor against world.currentEntityId
// kiln.combat: health, hits, invulnerability and combat events on the server world.
//
// Engine path (docs/re/combat.md): impact programs queue HitCandidates (0x150 B) in impact::ImpactSystem's pending
// array; the program impact_hit_conclusion (#511, SYSTEM, the only consumer) dedupes them per (root target, impact),
// then calls applyHitToEntity per target and per ImpactHierarchy parent; that function changes Health through attrAdd,
// flags the killing blow and emits the HitEvent clients see. The program `death` (#38) turns Health < 1 into the
// Actor's dead bit and an EntityDiedEvent on the next step; network_health_attribute copies Health into the
// replicated NetworkHealth every step.
//
// Kiln hooks two functions:
//  - impact_hit_conclusion's update: before the original runs (worker thread, the program owns the ImpactSystem), it
//    takes the step's entity hits out of the list when the listener wants to see them first (held one step), puts
//    back the hits the listener decided on in the previous Pre, and appends damage() requests.
//  - applyHitToEntity: drops damage hits on invulnerable entities, and records health before/after (DAMAGED events,
//    the killing blow's attacker for the death event, damage() results).
// EntityDiedEvents are read by an own SYSTEM program registered through kiln.world (events_in EntityDiedEvent).
// The villager guard (villager_guard.h, kiln.combat.villagers, since 0.2.0-dev.31.33): in a start with villager combat
// bodies, applyHitToEntity's hook also drops hits on civilian, downed or untargetable villagers and hits of villagers on
// the players' side (and every hit of a downed one), and turns a lethal hit on a fighting villager into a downing at 1 health;
// Pre puts every villager with a body below 1 back to 1, set_health never takes one below 1, and kiln.decisions' native
// death guard skips his death. Without that backstop no hit lands on a villager and set_mode refuses FIGHTING.
// The listener (managed Kiln.Combat) is called once per step in Pre, where every decision is applied.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "attr_table.h"
#include "shroud_time.h"
#include "combat_internal.h"
#include "../../core/src/entity_stamp.h"
#include "max_health_core.h"
#include "gate_binder.h"
#include "damage_core.h"
#include "damaged_capture.h"
#include "drops_core.h"
#include "hold_filter.h"
#include "guard_events.h"
#include "guard_readers_internal.h"
#include "hit_shape_damage.h"
#include "reflected_hit.h"
#include "inline_hit.h"
#include "heal_math.h"
#include "god_table.h"
#include "fall_taps.h"
#include "../owner_retire.h"
#include "inline_hit_layout.h"
#include "environment_damage.h"
#include "villager_guard.h"
#include "../world/kiln_world_changes_internal.h"
#include "game_functions/combat.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "kiln_api.h"
#include "services/kiln_assets.h"
#include "services/kiln_attributes.h"
#include "services/kiln_caps.h"
#include "services/kiln_combat.h"
#include "services/kiln_component_changes.h"
#include "services/kiln_creature_control.h"
#include "services/kiln_decisions.h"
#include "services/kiln_hit_shapes_internal.h"
#include "services/kiln_pets.h"
#include "services/kiln_players.h"
#include "services/kiln_spawn.h"
#include "services/kiln_types.h"
#include "services/kiln_villager_guard.h"
#include "services/kiln_world.h"
#include "../world/rider_fall_internal.h"
#include "../play_clock.h"

using namespace kc;
namespace kc::speed {  // action_speed.cpp: kiln.combat.speed, published by this plugin too
void boot(const KilnApi* api, KilnOwner owner);
void on_ready();
}  // namespace kc::speed
namespace kc::hostility {  // hostility.cpp: kiln.combat.hostility (Kiln.PlayerHostility), published by this plugin too
void boot(const KilnApi* api, KilnOwner owner);
void on_ready();
}  // namespace kc::hostility
namespace kc::shelter {  // shelter.cpp: kiln.combat.shelter (Combat.Shelter), published by this plugin too
void boot(const KilnApi* api, KilnOwner owner, bool hits);
void on_ready();
bool any();
bool drops_hit(uintptr_t world, const uint8_t* hit, int32_t change);
void pre(uintptr_t world);
void world_reset();
}  // namespace kc::shelter
namespace kc::modattr {  // modattr.cpp: kiln.combat.modattr (Attributes.Define), mods' own attributes (0.2.0-dev.32.37)
void boot(const KilnApi* api, KilnOwner owner);
void on_ready();
void pre(uintptr_t world);
void world_reset();
void release_owner(KilnOwner owner);  // a revoked owner's item bonuses (lane modattr-equip)
}  // namespace kc::modattr
namespace kc::damage {  // damage.cpp: kiln.combat.damage (Combat.OnDamageCalculated), published by this plugin too
void boot(const KilnApi* api, KilnOwner owner, bool hits, bool (*pending_index)(uintptr_t record, uint32_t* index));
Landings land_step(uint8_t* data, uint64_t count, const HitLayout& layout, bool (*already_hit)(void* user, uint32_t impact, uint32_t target),
               void* user);
}  // namespace kc::damage
namespace kc::release {  // release.cpp: kiln.combat.release (Combat.OnRelease), published by this plugin too
void boot(const KilnApi* api, KilnOwner owner);
}  // namespace kc::release
namespace kc::cast {  // cast.cpp: kiln.combat.cast (Spells' cast start, ready and SpawnImpact releases), published by this plugin too
void boot(const KilnApi* api, KilnOwner owner);
}  // namespace kc::cast
namespace kc::res {  // costregen.cpp: kiln.combat.resources (Combat.OnCost, Combat.OnRegen), published by this plugin too
void boot(const KilnApi* api, KilnOwner owner);
}  // namespace kc::res
static_assert(sizeof(KilnCombatEvent) == 232, "KilnCombatEvent layout (managed mirror: Kiln.Combat/Native.cs)");
static_assert(sizeof(KilnAttributeIds) == 28 && sizeof(KilnAttributeValue) == 40, "attribute layouts (managed mirror: Kiln.Combat/Native.cs)");

namespace {

constexpr const char* kName = "kiln.combat";
constexpr uint32_t kKilnImpactTag = 0xCB000000u;  // impact ids of damage() hits: 0xCBxxxxxx
constexpr uint64_t kKillMemoryMs = 30000;         // a killing blow names the killer of a death this recent
constexpr uint64_t kStatusMs = 60000;             // hit_status keeps finished requests this long
constexpr uint64_t kDyingMs = 2000;               // a candidate not marked dead within this survived; an unapplied fall is forgotten
constexpr uint64_t kCorpseMs = 30000;             // loot containers near a corpse count as its drops
constexpr uint32_t kMaxImpactsPerTarget = 4;      // the conclusion's per-target impact map holds 4 (docs/re/combat.md)
constexpr uint32_t kPlayerSlots = 16;             // dedicated server: player entities are slot + 1
constexpr uint32_t kDestroyOnLootHash = fnv1a("keen::ecs::DestroyOnLoot");
constexpr uint32_t kInventoryHash = fnv1a("keen::ecs::Inventory");
// ExperienceSource {lastHitPlayerId +0, xpMod +4}: combat_experience_source sets lastHitPlayerId from each HitEvent whose
// root source is a player (or a player's summon or guard) and gives a death's XP to it; a hit from no one leaves it.
constexpr uint32_t kExperienceSourceHash = fnv1a("keen::ecs::ExperienceSource");

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;

void logf(int32_t level, const char* fmt, ...) {
    char buf[768];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (static_cast<size_t>(n) >= sizeof buf) n = sizeof buf - 1;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}
#define LOGE(...) logf(KILN_LOG_ERROR, __VA_ARGS__)
#define LOGW(...) logf(KILN_LOG_WARN, __VA_ARGS__)
#define LOGI(...) logf(KILN_LOG_INFO, __VA_ARGS__)

namespace gf = kiln::gate::functions;

// ---- feature state ----
bool g_health_ok = false, g_hits_ok = false, g_deaths_ok = false;
// The HitCandidate's two transforms a damage request writes (reflected_hit.h), by name from the build's reflection at
// on_ready (resolve_reflected). ok false: damage() refuses alone.
DamageLayout DL;
MaterialLayout ML;  // the hit's two materials (reflected_hit.h; 0.2.0-dev.33.28)
std::atomic<bool> g_falls_ok{false}, g_regen_ok{false}, g_attr_ok{false};
std::atomic<const KilnRiderFallApi*> g_rider_fall{nullptr};  // dev.33: kiln.world's scoped rider fall protection
std::atomic<const KilnHitShapesInternalApi*> g_hit_shapes{nullptr};  // since mod API 0.2.80: kiln.creatures joint-attached hit shapes
// High 32 bits = world generation, low 32 bits = pending tl_fall_restore count for that generation.
std::atomic<uint64_t> g_fall_restore_pending{0};
uint32_t fall_restore_count() {
    return static_cast<uint32_t>(g_fall_restore_pending.load(std::memory_order_acquire) & 0xFFFFFFFFull);
}
uint32_t fall_restore_acquire_gen() {
    uint64_t cur = g_fall_restore_pending.load(std::memory_order_acquire);
    for (;;) {
        const uint32_t gen = static_cast<uint32_t>(cur >> 32);
        const uint32_t cnt = static_cast<uint32_t>(cur & 0xFFFFFFFFull);
        const uint64_t next = (static_cast<uint64_t>(gen) << 32) | static_cast<uint32_t>(cnt + 1u);
        if (g_fall_restore_pending.compare_exchange_weak(cur, next, std::memory_order_acq_rel, std::memory_order_acquire))
            return gen;
    }
}
void fall_restore_release_gen(uint32_t expected_gen) {
    uint64_t cur = g_fall_restore_pending.load(std::memory_order_acquire);
    for (;;) {
        const uint32_t gen = static_cast<uint32_t>(cur >> 32);
        const uint32_t cnt = static_cast<uint32_t>(cur & 0xFFFFFFFFull);
        if (gen != expected_gen || cnt == 0) return;
        const uint64_t next = (static_cast<uint64_t>(gen) << 32) | static_cast<uint32_t>(cnt - 1u);
        if (g_fall_restore_pending.compare_exchange_weak(cur, next, std::memory_order_acq_rel, std::memory_order_acquire))
            return;
    }
}
void fall_restore_bump_gen() {
    uint64_t cur = g_fall_restore_pending.load(std::memory_order_acquire);
    for (;;) {
        const uint32_t next_gen = static_cast<uint32_t>((cur >> 32) + 1u);
        const uint64_t next = static_cast<uint64_t>(next_gen) << 32;  // zeros count
        if (g_fall_restore_pending.compare_exchange_weak(cur, next, std::memory_order_acq_rel, std::memory_order_acquire))
            return;
    }
}
struct CombatTapSubs {
    std::mutex mu;
    std::atomic<bool> unloading{false};
    std::atomic<bool> fall_armed{false};
    std::atomic<bool> fall_store_armed{false};
    std::atomic<bool> heal_armed{false};
    gf::Subscription fall_store;
    gf::Subscription fall_check;
    gf::Subscription regen_add;
    gf::Subscription attr_record;
};
CombatTapSubs& g_tap_subs = *new CombatTapSubs();
void sync_mid_hooks(bool force_disarm = false, bool fast_path = false);
// dev.33: kiln.world protects a mortal rider's fall now, so the lazy fall taps stay armed for it
bool rider_fall_armed() {
    const auto* riders = g_rider_fall.load(std::memory_order_acquire);
    return riders && riders->armed();
}
const KilnWorldApi* g_world_api = nullptr;
const KilnSpawnApi* g_spawn_api = nullptr;
KilnHandle g_died_program = 0;
int32_t g_died_slot = -1;
// kiln_combat_revives (since 0.2.0-dev.33.23): the game's RevivedPlayerEvents, a program of its own so that a build
// without them keeps its death events
KilnHandle g_revived_program = 0;
int32_t g_revived_slot = -1;
bool g_revives_ok = false;
// A server or host gives the two guard queues one program, if a place is free at world setup.
constexpr KilnStr kGuardHit{"HitEvent", 8}, kGuardParry{"ParryEvent", 10};
KilnHandle g_guard_program = 0;
bool g_blocks_ok = false, g_parries_ok = false;  // layouts, fixed at ready
bool g_guard_service = false;
std::atomic<bool> g_guard_registered{false};  // publishes the handle at first server world setup
bool g_watch_all = false;  // lab switch (<data>/kiln.combat/watch-all): RESPAWNED for every revived victim

std::atomic<uintptr_t> g_world{0};
std::atomic<void*> g_registry{nullptr};  // impact::AttributeRegistry
std::atomic<void*> g_system{nullptr};    // impact::ImpactSystem
std::atomic<uint64_t> g_step{0};
std::atomic<uint64_t> g_pre_runs{0};

// ---- the villager guard (villager_guard.h) ----
constexpr uint32_t kDynamicNpcHash = fnv1a("keen::ecs::DynamicActiveNpcState");  // a villager (0x9E65507A)
vguard::Table g_vg;
std::atomic<bool> g_vg_on{false};     // hit hook and health functions in: row combat.villager_guard
std::atomic<bool> g_vg_armed{false};  // this start made combat bodies (row villagers.combat.body): the rules run
bool g_vg_arm_checked = false;        // tick: the body row was read (at the first Pre with a server world)
std::atomic<bool> g_vg_backstop{false};  // kiln.decisions' death guard holds (vguard::backstop_live): hits land on him only then
bool g_vg_backstop_set = false;           // tick: set_death_guard took Kiln's guard
bool g_vg_backstop_told = false;          // tick: its loss was logged
uint64_t g_vg_pres = 0;                   // tick: Pre runs since the guard was armed (the scans below)
constexpr uint64_t kVgScanEvery = 25;     // Pre runs between scans for villagers with a body and backstop checks (~1 s)
std::vector<uint32_t> g_vg_bodies;        // tick: the villagers with a body the last scan found (the Pre floor's civilians)
std::mutex g_vg_mu;                         // the backstop's skipped deaths, to put back to 1 in Pre
std::vector<uint32_t> g_vg_skipped;         // g_vg_mu
std::string g_vg_detail;                    // tick: why not armed / no backstop
std::string g_vg_off;                       // why the guard is off (written before the game runs, read-only after)
std::atomic<uint64_t> c_vg_drop_on{0}, c_vg_drop_by{0}, c_vg_clamped{0}, c_vg_floors{0}, c_vg_backstops{0};

// ---- listener ----
std::atomic<KilnCombatListenerFn> g_listener{nullptr};
std::atomic<void*> g_listener_user{nullptr};
std::atomic<uint32_t> g_interest{0};
std::atomic<bool> g_holding{false};
// The listener's return sets the whole mask each step, and it worked that mask out before a handler added on another
// thread existed. What widen_interest added since the listener was called is kept here and put back in when the
// return is taken (both under this lock), or holding went off again right after Events.On had returned.
std::mutex g_interest_mu;
uint32_t g_widened = 0;
HoldFilter g_hold_filter;  // g_mu: the entities the handlers watch (hold_filter, since 0.2.0-dev.27); off: hold every hit
std::atomic<uint64_t> c_unheld{0};  // hits the filter let through without holding (logged with the filter)

// ---- counters ----
std::atomic<uint64_t> c_seen{0}, c_held{0}, c_released{0}, c_canceled{0}, c_modified{0}, c_kiln{0}, c_god{0},
    c_god_restored{0}, c_deaths{0}, c_delivered{0}, c_game_died{0}, c_deferred{0}, c_drops{0}, c_drops_canceled{0}, c_repeats{0};
std::atomic<uint64_t> c_falls{0}, c_falls_canceled{0}, c_falls_modified{0}, c_regen{0}, c_regen_canceled{0}, c_attr{0},
    c_attr_corrected{0}, c_kb{0}, c_kb_modified{0};

struct HitBuf {
    alignas(16) uint8_t b[kMaxHit];
};
struct Held {
    uint64_t id;
    uint64_t step;
    uint64_t request;  // damage() id for AS_GAME_HIT requests, else 0
    HitBuf rec;
    uint32_t program_id = 0;
    bool has_damage_parts = false;
    bool was_hurt = false;  // damage hit scaled down to 0 by a hit shape's damage_factor
    float damage_parts[KILN_DAMAGE_TYPES] = {};
    CountedEntities counted;  // the entities the game will count as hit by it (since 0.2.0-dev.33.31)
    bool outdone = false;     // a stronger hit of the same blow is put back with it: the game applies that one only
};
struct Request {
    uint64_t id;
    KilnOwner owner;
    uint32_t flags;
    bool deferred;  // already counted in c_deferred
    HitBuf rec;
};
struct Kill {
    uint32_t attacker, source;
    uint64_t at_ms;  // kiln::play_clock
    uint8_t origin;
    uint32_t flags;
};
struct ReqState {
    KilnHitStatus st;
    uint64_t step_req, step_done;
    KilnOwner owner;
    uint64_t done_ms = 0;  // kiln::play_clock at the first Pre that found it finished
};

std::mutex g_mu;  // everything below
std::vector<Held> g_held_new;  // taken from the pending list during this step's conclusion
std::vector<Held> g_release;   // decided in Pre; put back in the next conclusion
PendingImpacts g_waiting;      // what those two count for: the "already hit?" answer (since 0.2.0-dev.33.31)
std::atomic<bool> g_any_waiting{false};  // read without g_mu: no held hit, no lock
std::vector<Request> g_requests;
std::unordered_map<uint64_t, ReqState> g_req_state;
std::unordered_map<uint32_t, uint64_t> g_req_by_impact;
std::vector<uint64_t> g_injected;  // damage() requests put into the list by the running conclusion
std::vector<KilnCombatEvent> g_damaged;
kc::damaged::ActiveLandings g_active_landings;
kc::hitshape::ActiveShapes g_active_hit_shapes;
std::vector<kc::damaged::DamagedParts> g_damaged_parts;
std::unordered_map<uint32_t, Kill> g_kills;
std::vector<uint32_t> g_died;                                           // the game's EntityDiedEvents
std::vector<kc::RevivePair> g_revived;                                  // the game's RevivedPlayerEvents (player, reviver)
std::vector<kc::BlockedHit> g_blocked;  // the hits a guard took (since Kiln 1.0)
std::vector<kc::Parry> g_parried;       // the game's ParryEvents (since Kiln 1.0)
std::unordered_map<uint32_t, uint64_t> g_dying;                         // may have died (killing blow, set 0) -> play ms
std::unordered_map<uint32_t, uint64_t> g_reported;                      // DIED sent -> step (until alive again)
std::unordered_map<uint32_t, uint64_t> g_watch;                         // dead players -> step they died
using kc::drops::Corpse;  // drops_core.h
kc::drops::Corpses g_corpses;
kc::drops::LootTracker g_loot_tracker;             // tick thread only (on_pre_impl / scan_corpses)
std::atomic<uint64_t> g_loot_tracker_gen{0};       // bumped on reset_world
const KilnWorldChangesInternalApi* g_world_changes = nullptr;
const KilnWorldOriginRowsApi* g_origin_rows = nullptr;
const KilnPlayersApi* g_god_players = nullptr;
std::unordered_map<uint32_t, std::unordered_map<KilnOwner, GodHold>> g_god;
using Floors = std::unordered_map<uint32_t, int32_t>;
Floors g_god_floor, g_creature_floor;  // last health seen, restored after and before the player scan respectively
bool g_after_roster = false;
std::atomic<uint32_t> g_god_count{0};
// The Gate's state of god mode (creatureState.invulnerable, gate_binder.cpp): forced on is the sentinel holder below in g_god;
// forced off is an entry here (the old holders of Combat.SetInvulnerable are overridden while it lasts). Under g_mu.
constexpr KilnOwner kGateGodHolder = ~KilnOwner{0};
std::unordered_set<uint32_t> g_god_off;
std::atomic<uint32_t> g_god_off_count{0};
// Fall damage held for the listener: seen in fall_damage_infliction (worker) with its pct zeroed, reported in Pre,
// decided, and applied by the same program in the next step (docs/re/combat.md "Fall damage").
struct FallHeld {
    uint32_t entity;
    float pct, dist;
    uint64_t step;
};
struct FallDecision {
    bool canceled;
    float orig_pct;   // the game's fraction (restored, negated, after the infliction: the game's "applied" mark)
    float pct;        // the fraction to apply now (orig_pct, or the decided amount converted)
    uint64_t at_ms;   // kiln::play_clock
};
std::vector<FallHeld> g_fall_held;
std::unordered_map<uint32_t, FallDecision> g_fall_decided;
std::atomic<uint32_t> g_fall_pending{0};  // entries in g_fall_decided + g_fall_held (workers skip their lock at 0)
struct RegenRec {
    uint32_t entity;
    int32_t amount;
};
std::vector<RegenRec> g_regen;  // health_recharge points withheld this step (re-added in Pre)
struct AttrRec {
    uint32_t entity;
    int32_t before, after;
};
std::vector<AttrRec> g_attr;    // changeAttributeValue health gains of this step
uint64_t g_next_id = 1;
uint32_t g_next_impact = 1;

template <typename T>
T& at(uint8_t* p, int64_t off) {
    return *reinterpret_cast<T*>(p + off);
}
template <typename T>
T get(const uint8_t* p, int64_t off) {
    T v;
    std::memcpy(&v, p + off, sizeof v);
    return v;
}

// The pending-hit push's default transform of a fresh record: identity rotation, unit scale, at the origin.
WorldTransform identity_transform() {
    WorldTransform t{};
    t.rot.w = 1.0f;
    t.scale[0] = t.scale[1] = t.scale[2] = 1.0f;
    return t;
}

bool on_tick() { return g_api->on_tick_thread(); }
uintptr_t world() { return g_world.load(std::memory_order_acquire); }
const void* registry() { return g_registry.load(std::memory_order_acquire); }

// kiln.component_changes (since 0.2.0-dev.29, chapter 07 S7): Kiln's own writes of a watched attribute (set_health and
// heal, god mode's restore, the decided regeneration and heal corrections, attribute set/add of Stamina and Mana) tell
// it the whole component before and after, so a watch reports them as Kiln's ("kiln.combat"). Found at on_ready.
const KilnComponentChangesApiV1* g_changes = nullptr;
struct NotedWrite {
    uint32_t index, entity, hash, size = 0;
    uint8_t before[KILN_WATCH_MAX_BYTES];
    // copies only when the service may watch this entity's component (its lock-free filter)
    NotedWrite(uint32_t idx, uint32_t e, uint32_t h) : index(idx && kiln_component_watched(g_changes, e, idx) ? idx : 0), entity(e), hash(h) {
        uint64_t n = 0;
        const void* p = index ? component(world(), hash, entity, &n) : nullptr;
        if (p && n >= 1 && n <= KILN_WATCH_MAX_BYTES && copy_bytes(before, p, n)) size = static_cast<uint32_t>(n);
    }
    void done() const {
        if (!size) return;
        uint64_t n = 0;
        uint8_t after[KILN_WATCH_MAX_BYTES];
        const void* p = component(world(), hash, entity, &n);
        if (p && n == size && copy_bytes(after, p, n)) kiln_component_write(g_changes, g_owner, index, entity, before, after, size, 0, "kiln.combat");
    }
};
// add_health with the note above (every health write of this service goes through it).
bool add_health_noted(uint32_t entity, uint8_t* comp, int32_t delta) {
    const NotedWrite note(KILN_WATCH_HEALTH, entity, kHealthHash);
    const bool ok = add_health(registry(), comp, delta);
    if (ok) note.done();
    return ok;
}
// One add for ordinary health. If the two signed values span more than one delta, the game may clamp
// the first add. As for other attributes, base the remainder on the value it actually wrote.
bool apply_health_target(KilnEntity e, uint8_t* comp, int32_t cur, int32_t want) {
    const int32_t change = kc::health_delta(want, cur);
    if (!add_health_noted(e, comp, change)) return false;
    if (int64_t{cur} + change == want) return true;
    int32_t max = 0;
    if (!read_health(world(), registry(), e, &cur, &max)) return false;
    return cur == want || add_health_noted(e, comp, kc::health_delta(want, cur));
}
bool is_player_id(uint32_t e) { return e >= 1 && e <= 1023; }

bool god_listed(uint32_t e) {  // g_mu held
    return g_god.count(e) != 0 && (g_god_off_count.load(std::memory_order_relaxed) == 0 || !g_god_off.count(e));
}

bool god_has(uint32_t e) {
    if (g_god_count.load(std::memory_order_relaxed) == 0) return false;
    std::lock_guard lock(g_mu);
    return god_listed(e);
}

// A villager with a combat body: the game's villager component and Health (no vanilla villager has Health). Any thread
// that may read components (the hit hook, the death boundary, the tick).
bool villager_body(uint32_t e) {
    return e && world() && component(world(), kDynamicNpcHash, e) != nullptr && component(world(), kHealthHash, e) != nullptr;
}

bool position_of(uint32_t e, KilnVec3* out) {
    WorldTransform t{};
    if (!transform(world(), e, &t)) return false;
    *out = KilnVec3{fixed_to_m(t.pos[0]), fixed_to_m(t.pos[1]), fixed_to_m(t.pos[2])};
    return true;
}

KilnCombatEvent blank(uint32_t kind) {
    KilnCombatEvent ev{};
    ev.size = sizeof ev;
    ev.kind = kind;
    ev.health_before = ev.health_after = ev.health_max = -1;
    ev.step = g_step.load();
    ev.hit_shape_damage_factor = 1.0f;
    ev.hit_shape_present = 0;
    ev.hit_shape_name[0] = '\0';
    return ev;
}

void fill_from_hit(KilnCombatEvent& ev, const uint8_t* r) {
    // the four entities the hold filter tests (hold_filter.h): a held hit's event names the watched entity
    const HitEntities e = hit_entities(r, H);
    ev.target = e.target;
    ev.part = e.part;
    ev.attacker = e.attacker;
    ev.source = e.source;
    ev.hit_flags = get<uint32_t>(r, H.flags);
    ev.damage_types = get<uint16_t>(r, HitOffsets::damage_types);
    ev.reaction = get<uint16_t>(r, HitOffsets::reaction);
    ev.attack_category = get<uint8_t>(r, HitOffsets::attack_category);
    ev.weapon_category = static_cast<uint8_t>(get<uint32_t>(r, HitOffsets::weapon_category));
    ev.impact_id = get<uint32_t>(r, H.impact);
    ev.origin = (ev.impact_id & 0xFF000000u) == kKilnImpactTag ? KILN_ORIGIN_KILN : KILN_ORIGIN_GAME;
    ev.is_player = is_player_id(ev.target);
    const float* p = reinterpret_cast<const float*>(r + HitOffsets::position);
    ev.position = KilnVec3{p[0], p[1], p[2]};
    const float* d = reinterpret_cast<const float*>(r + HitOffsets::direction);
    ev.direction = KilnVec3{d[0], d[1], d[2]};
    ev.push_back = get<uint8_t>(r, HitOffsets::push_back);
    read_materials(r, ML, &ev.material_a, &ev.material_b);
    KilnHitShapeHitInfo hs{};
    hs.size = sizeof hs;
    const auto* hs_api = g_hit_shapes.load(std::memory_order_acquire);
    if (hs_api && hs_api->lookup_part && e.part != 0 && hs_api->lookup_part(e.part, &hs) != 0 && hs.found)
        kc::hitshape::populate_event(ev, &hs);
    else
        kc::hitshape::populate_event(ev, nullptr);
}

// ============================================================================ the conclusion hook (worker thread) ==

void finalize_kill(HitBuf& r) {
    // KILN_DAMAGE_KILL: the amount is the target's health right now (the conclusion owns Health writes).
    int32_t cur = 0, max = 0;
    const uint32_t target = get<uint32_t>(r.b, H.target);
    if (read_health(world(), registry(), target, &cur, &max) && cur > 0) at<int32_t>(r.b, H.health_change) = -cur;
}

bool inject(void* sys, const HitBuf& r) {
    uint8_t* slot = alloc_hit(sys);
    if (!slot) return false;
    return copy_bytes(slot, r.b, static_cast<size_t>(H.size));
}

// Whether a hit on this part of a creature goes on to its parent, and which that is, as the conclusion reads them. Both are
// asked in the conclusion's thread, only for a hit whose root target is another entity. Without the build's layout a hit
// counts for its target and its root target.
constexpr uint32_t kCombatFlagsHash = fnv1a("keen::ecs::CombatFlags"), kImpactHierarchyHash = fnv1a("keen::ecs::ImpactHierarchy");
PartLayout PL;  // reflected_hit.h, read at on_ready
bool passes_hits_on(uint32_t e) {
    if (!PL.ok) return true;
    uint64_t size = 0;
    uint8_t v = 0;
    const auto* c = static_cast<const uint8_t*>(component(world(), kCombatFlagsHash, e, &size));
    return c && size > static_cast<uint64_t>(PL.passes) && read_u8(c + PL.passes, &v) && v;
}
uint32_t parent_of(uint32_t e) {
    if (!PL.ok) return 0;
    uint64_t size = 0;
    uint32_t v = 0;
    const auto* c = static_cast<const uint8_t*>(component(world(), kImpactHierarchyHash, e, &size));
    return c && size >= static_cast<uint64_t>(PL.parent) + sizeof v && read_u32(c + PL.parent, &v) ? v : 0;
}

// What a held hit counts for (g_mu held): fn(entity) for each entity the game will record as hit by it, once it is applied.
// Not one in god mode: damage is dropped there and the game records nothing; what it landed on in god mode passes nothing on
// either (on_apply_hit_before).
template <class Fn>
void each_counted(const Held& h, Fn&& fn) {
    if (h.outdone) return;
    const bool damage = get<int32_t>(h.rec.b, H.health_change) < 0;
    for (uint32_t i = 0; i < h.counted.count; ++i) {
        const bool dropped = damage && god_listed(h.counted.id[i]);
        if (dropped && i == 0) return;
        if (!dropped) fn(h.counted.id[i]);
    }
}
// The repeatable hits this kiln.combat holds or puts back in this conclusion (g_mu held): their impacts count as having hit.
PendingImpacts pending_impacts(bool repeatable_only = true) {
    PendingImpacts p;
    for (const auto* list : {&g_held_new, &g_release})
        for (const Held& h : *list)
            if (!repeatable_only || h.rec.b[HitOffsets::ignore_consecutive])
                each_counted(h, [&](uint32_t e) { p.add(get<uint32_t>(h.rec.b, H.impact), e); });
    return p;
}
void note_waiting() {  // g_mu held; whenever the two lists changed for the programs of the next step
    g_waiting = pending_impacts(false);
    g_any_waiting.store(!g_waiting.empty(), std::memory_order_release);
}
// Pre has decided (g_mu held). Of the hits of one blow (hit_group) the conclusion applies the strongest, the first at a tie.
void settle_release() {
    std::unordered_map<uint64_t, Held*> applied;
    for (Held& h : g_release) {
        auto [it, first] = applied.try_emplace(hit_group(h.rec.b, H), &h);
        if (first) continue;
        const auto strength = [](const Held& x) { return std::abs(static_cast<int64_t>(get<int32_t>(x.rec.b, H.health_change))); };
        const bool stronger = strength(h) > strength(*it->second);
        (stronger ? *it->second : h).outdone = true;
        if (stronger) it->second = &h;
    }
    note_waiting();
}

void before_conclusion(void* sys, const kc::damage::Landings& parts) {
    std::lock_guard lock(g_mu);
    const uint64_t step = g_step.load();
    g_active_landings.clear();
    g_active_hit_shapes.clear();
    std::unordered_set<uint64_t> held_groups;
    // Joint-attached hit shapes (kiln.creatures hit_shapes): scale fresh damage hits by the struck part's damageFactor
    // before holding or deduping so it applies both with and without EntityHurtEvent subscribers, multi-shape hits pick
    // the larger factored hit, and EntityHurtEvent still fires when factor == 0 (zeroed_hurt).
    std::vector<bool> zeroed_hurt;
    struct FreshHitShape {
        uint64_t group = 0;
        int32_t hc = 0;
        KilnHitShapeHitInfo info{};
    };
    std::vector<FreshHitShape> fresh_shapes;
    const auto* hs_api = g_hit_shapes.load(std::memory_order_acquire);
    const bool hs_active = hs_api && hs_api->lookup_part &&
                           (hs_api->header.size < offsetof(KilnHitShapesInternalApi, any_active) + sizeof(hs_api->any_active) ||
                            !hs_api->any_active || hs_api->any_active() != 0);
    if (hs_active) {
        uint8_t* hs_data = nullptr;
        uint64_t hs_count = 0;
        if (read_list(sys, &hs_data, &hs_count) && hs_count) {
            for (uint64_t i = 0; i < hs_count; ++i) {
                uint8_t* rec = hs_data + i * H.size;
                uint8_t kind = 0xFF;
                if (!read_u8(rec + H.kind, &kind)) break;
                if (kind != 0) continue;
                uint32_t target_id = 0, part_id = 0;
                if (!read_u32(rec + H.target, &target_id)) continue;
                if (H.part >= 0) read_u32(rec + H.part, &part_id);
                if (part_id == 0) part_id = target_id;
                if (part_id == 0) continue;
                KilnHitShapeHitInfo hs{};
                hs.size = sizeof hs;
                const bool is_hs = hs_api->lookup_part(part_id, &hs) != 0 && hs.found != 0;
                int32_t orig_hc = 0;
                if (!read_i32(reinterpret_cast<const int32_t*>(rec + H.health_change), &orig_hc)) continue;
                int32_t scaled_hc = orig_hc;
                if (is_hs) {
                    bool zh = false;
                    scaled_hc = kc::hitshape::apply_factor(orig_hc, hs.damage_factor, &zh);
                    if (scaled_hc != orig_hc) copy_bytes(rec + H.health_change, &scaled_hc, sizeof scaled_hc);
                    if (zh) {
                        if (zeroed_hurt.empty()) zeroed_hurt.assign(static_cast<size_t>(hs_count), false);
                        zeroed_hurt[static_cast<size_t>(i)] = true;
                    }
                } else {
                    hs = {};
                }
                uint32_t root_id = 0, imp_id = 0;
                read_u32(rec + H.root_target, &root_id);
                read_u32(rec + H.impact, &imp_id);
                const uint64_t grp = (static_cast<uint64_t>(root_id ? root_id : target_id) << 32) | imp_id;
                fresh_shapes.push_back(FreshHitShape{grp, scaled_hc, hs});
            }
        }
    }
    if (g_holding.load()) {
        const PendingImpacts pending = pending_impacts();
        uint8_t* data = nullptr;
        uint64_t count = 0;
        if (read_list(sys, &data, &count) && count) {
            // the step's entity hits first: the filter holds whole merge groups (hold_filter.h HoldFilter::hold)
            std::vector<uint8_t> kinds;
            std::vector<const uint8_t*> hits;
            kinds.reserve(count);
            for (uint64_t i = 0; i < count; ++i) {
                uint8_t kind = 0xFF;
                if (!read_u8(data + i * H.size + H.kind, &kind)) break;  // unreadable: the rest is dropped, as before
                kinds.push_back(kind);
                if (kind == 0) hits.push_back(data + i * H.size);
            }
            const std::vector<bool> hold = g_hold_filter.hold(hits, H);
            uint64_t kept = 0;
            size_t next_hit = 0;
            for (uint64_t i = 0; i < kinds.size(); ++i) {
                uint8_t* rec = data + i * H.size;
                if (kinds[i] == 0 && !hold[next_hit++]) {
                    c_unheld.fetch_add(1, std::memory_order_relaxed);
                } else if (kinds[i] == 0 && consecutive_repeat(rec, H, HitOffsets::ignore_consecutive, [&](uint32_t imp, uint32_t e) {
                               return already_hit(sys, imp, e) || pending.contains(imp, e);
                           })) {
                    // a repeat of an impact that already hit the target, or whose earlier hit on it is held or put back
                    // now (in the game's own step it would have landed already): dropped, as the conclusion would in
                    // that step. Held, it would be judged a step later, after a zone's timer may have cleared the
                    // impact's hits, and land unreported (kiln#174); kept, the conclusion would keep one of it and the
                    // put-back hit by size.
                    c_repeats.fetch_add(1, std::memory_order_relaxed);
                    continue;
                } else if (kinds[i] == 0) {  // entity hit: hold it for the listener
                    Held h{g_next_id++, step, 0, {}};
                    h.was_hurt = (i < zeroed_hurt.size() && zeroed_hurt[static_cast<size_t>(i)]);
                    if (copy_bytes(h.rec.b, rec, static_cast<size_t>(H.size))) {
                        const uint64_t key = hit_group(rec, H);
                        for (const auto& p : parts)
                            if (p.group == key) {
                                h.program_id = p.program_id;
                                h.has_damage_parts = true;
                                std::memcpy(h.damage_parts, p.final_value, sizeof h.damage_parts);
                                break;
                            }
                        h.counted = counted_entities(h.rec.b, H, passes_hits_on, parent_of);
                        held_groups.insert(key);
                        g_held_new.push_back(h);
                        c_held.fetch_add(1, std::memory_order_relaxed);
                        continue;
                    }
                }
                if (kept != i) move_bytes(data + kept * H.size, rec, static_cast<size_t>(H.size));
                ++kept;
            }
            if (kept != count) write_count(sys, kept);
        }
    }
    kc::damaged::stage_unheld(g_active_landings, parts, held_groups);
    for (const auto& fs : fresh_shapes)
        if (held_groups.empty() || held_groups.count(fs.group) == 0)
            kc::hitshape::stage_active(g_active_hit_shapes, fs.group, fs.hc, fs.info);
    // Hits held earlier that no Pre has looked at for two steps (listener gone, Pre not running) go back unchanged.
    for (auto it = g_held_new.begin(); it != g_held_new.end();) {
        if (step > it->step + 2) {
            g_release.push_back(*it);
            it = g_held_new.erase(it);
        } else {
            ++it;
        }
    }
    for (auto& h : g_release) {
        if (inject(sys, h.rec)) {
            c_released.fetch_add(1, std::memory_order_relaxed);
            const uint64_t grp = hit_group(h.rec.b, H);
            if (!h.request) kc::damaged::stage_released(g_active_landings, grp, h.program_id, h.has_damage_parts, h.damage_parts);
            if (hs_active) {
                const uint32_t part_id = hit_part_id(h.rec.b, H);
                KilnHitShapeHitInfo hs{};
                hs.size = sizeof hs;
                if (part_id == 0 || hs_api->lookup_part(part_id, &hs) == 0 || !hs.found) hs = {};
                kc::hitshape::stage_active(g_active_hit_shapes, grp, get<int32_t>(h.rec.b, H.health_change), hs);
            }
        }
        if (h.request) {
            auto s = g_req_state.find(h.request);
            if (s != g_req_state.end() && s->second.st.state == KILN_HIT_HELD) {
                s->second.st.state = KILN_HIT_QUEUED;
                g_injected.push_back(h.request);
            }
        }
    }
    g_release.clear();
    // Impacts per root target already in the list: the conclusion applies at most kMaxImpactsPerTarget per target.
    std::unordered_map<uint32_t, std::unordered_set<uint32_t>> impacts;
    if (!g_requests.empty()) {
        uint8_t* data = nullptr;
        uint64_t count = 0;
        if (read_list(sys, &data, &count))
            for (uint64_t i = 0; i < count && i < 4096; ++i) {
                uint32_t t = 0, rt = 0, imp = 0;
                uint8_t kind = 0xFF;
                const uint8_t* rec = data + i * H.size;
                if (!read_u8(rec + H.kind, &kind) || kind != 0 || !read_u32(rec + H.target, &t) ||
                    !read_u32(rec + H.root_target, &rt) || !read_u32(rec + H.impact, &imp))
                    continue;
                impacts[rt ? rt : t].insert(imp);
            }
        for (const auto& h : g_held_new) {  // this step's held hits come back next step, together with those below
            if (h.step != step) continue;
            const uint32_t t = get<uint32_t>(h.rec.b, H.target), rt = get<uint32_t>(h.rec.b, H.root_target);
            impacts[rt ? rt : t].insert(get<uint32_t>(h.rec.b, H.impact));
        }
    }
    std::vector<Request> later;
    for (auto& q : g_requests) {
        const uint32_t target = get<uint32_t>(q.rec.b, H.target);
        auto& set = impacts[target];
        if (set.size() >= kMaxImpactsPerTarget) {
            if (!q.deferred) c_deferred.fetch_add(1, std::memory_order_relaxed);
            q.deferred = true;
            later.push_back(q);
            continue;
        }
        set.insert(get<uint32_t>(q.rec.b, H.impact));
        if ((q.flags & KILN_DAMAGE_KILL)) finalize_kill(q.rec);
        const bool as_game = (q.flags & KILN_DAMAGE_AS_GAME_HIT) && g_holding.load();
        if (as_game && !g_hold_filter.wants(q.rec.b, H)) c_unheld.fetch_add(1, std::memory_order_relaxed);
        if (as_game && g_hold_filter.wants(q.rec.b, H)) {
            g_held_new.push_back(Held{g_next_id++, step, q.id, q.rec});
            c_held.fetch_add(1, std::memory_order_relaxed);
            auto s = g_req_state.find(q.id);
            if (s != g_req_state.end()) s->second.st.state = KILN_HIT_HELD;
            continue;
        }
        if (inject(sys, q.rec)) {
            g_injected.push_back(q.id);
        } else {
            auto s = g_req_state.find(q.id);
            if (s != g_req_state.end()) s->second.st.state = KILN_HIT_DROPPED, s->second.step_done = step;
        }
    }
    g_requests.swap(later);
    note_waiting();
}

void after_conclusion() {
    std::lock_guard lock(g_mu);
    const uint64_t step = g_step.load();
    for (uint64_t id : g_injected) {
        auto s = g_req_state.find(id);
        if (s == g_req_state.end() || s->second.st.state != KILN_HIT_QUEUED) continue;
        s->second.st.state = KILN_HIT_DROPPED;  // the conclusion did not apply it (target gone, no handleHits, deduped)
        s->second.step_done = step;
        s->second.st.steps = static_cast<uint32_t>(step - s->second.step_req);
    }
    g_injected.clear();
    g_active_landings.clear();
    g_active_hit_shapes.clear();
}

// kiln.combat.damage: the step's fresh pending list (nothing held, released or injected yet) gets the damage handlers
// first, so the hold, EntityHurtEvent and the conclusion see their decisions (damage.cpp land_step; no lock of ours held
// while a handler runs).
bool damage_pending_index(uintptr_t record, uint32_t* index) {
    uint8_t* data = nullptr;
    uint64_t count = 0;
    KilnDamageHit h{};
    if (!read_list(g_system.load(std::memory_order_acquire), &data, &count) ||
        !kc::damage::bind_pending(h, record, reinterpret_cast<uintptr_t>(data), count, H.size)) return false;
    *index = h.reserved0;
    return true;
}
struct LandCtx {
    void* sys;
    const PendingImpacts* pending;
};
bool damage_already_hit(void* user, uint32_t impact, uint32_t target) {
    const auto* c = static_cast<const LandCtx*>(user);
    return already_hit(c->sys, impact, target) || c->pending->contains(impact, target);
}
kc::damage::Landings damage_land(void* sys) {
    uint8_t* data = nullptr;
    uint64_t count = 0;
    if (!read_list(sys, &data, &count)) return {};
    kc::damage::HitLayout layout;
    layout.size = H.size, layout.kind = H.kind, layout.flags = H.flags, layout.health_change = H.health_change;
    layout.ignore_consecutive = HitOffsets::ignore_consecutive;
    static_cast<HitFields&>(layout) = H;  // the captured entity fields
    PendingImpacts pending;
    {
        std::lock_guard lock(g_mu);
        pending = pending_impacts();
    }
    const LandCtx ctx{sys, &pending};
    return kc::damage::land_step(data, count, layout, &damage_already_hit, const_cast<LandCtx*>(&ctx));
}

kc::inlinehit::Callbacks g_inline_callbacks;
void inline_caps();
kc::inlinehit::Layout g_inline_layout;
std::atomic<bool> g_inline_on{false},g_inline_faulted{false};
thread_local kc::inlinehit::Once t_inline_once;
uint64_t g_env_fog_at=0;uint32_t g_env_fog_size=0;int64_t g_env_death=-1;bool g_env_fog=false;

thread_local void* t_conclusion_sys[8]{};
thread_local size_t t_conclusion_depth = 0;

void on_conclusion_before(gf::combat::hitConclusion::BeforeEvent&) {
    t_inline_once.reset();
    void* sys = g_system.load(std::memory_order_acquire);
    const size_t d = t_conclusion_depth++;
    if (d < 8) t_conclusion_sys[d] = sys;
    const auto parts = sys ? damage_land(sys) : kc::damage::Landings{};
    if (sys) before_conclusion(sys, parts);
}

void on_conclusion_after(gf::combat::hitConclusion::AfterEvent&) {
    if (t_conclusion_depth == 0) return;
    const size_t d = --t_conclusion_depth;
    void* sys = d < 8 ? t_conclusion_sys[d] : nullptr;
    if (d < 8) t_conclusion_sys[d] = nullptr;
    if (sys) after_conclusion();
}

// A held hit and the game's "already hit?" (since 0.2.0-dev.33.31). An attack that hits each target once asks, in each
// step it touches the target, whether its impact already hit it (filterConsecutiveHits, isConsecutiveHit;
// docs/re/combat.md "A held hit and the programs' own filter"). The game records a hit when it applies it, and a hit held
// for its handlers is applied a step late: without this answer the attack makes the same hit again in that step, and
// both land. A canceled hit is in neither list, so it is offered again as before. The answer is the one the game would give
// had it applied the hit in its own step: yes for the entities each_counted names, and only until the hit is put back.
// Not for Kiln's own question in Pre (held_repeat): the hit being judged is still in the list and would count as its own
// repeat, so no held hit with ignoreConsecutive landed at all (0.2.0-dev.33.31).
thread_local bool t_asking_the_game = false;
void on_already_hit_after(gf::combat::alreadyHit::AfterEvent& ev) {
    if (!g_any_waiting.load(std::memory_order_acquire) || t_asking_the_game) return;  // nothing held (no mod listens): no lock
    // Inside the conclusion the game and kiln.combat (g_mu held) ask about the very records being put back: unchanged.
    if (t_conclusion_depth || ev.unwinding() || ev.result() || ev.impactSystem != g_system.load(std::memory_order_acquire)) return;
    std::lock_guard lock(g_mu);
    if (g_waiting.contains(ev.impactId, ev.target)) ev.set_result(true);
}
// Pre: whether a held hit is a repeat of one the game has already written down (its own record alone, see above).
bool held_repeat(void* sys, const uint8_t* rec) {
    t_asking_the_game = true;
    const bool repeat = consecutive_repeat(rec, H, HitOffsets::ignore_consecutive, [sys](uint32_t imp, uint32_t e) { return already_hit(sys, imp, e); });
    t_asking_the_game = false;
    return repeat;
}

// kiln.creature_control's retired-root deny (19d §4.4, §5.2): a hit whose root is a quarantined or retired controlled
// body of this world is denied whole, of every kind (entity, terrain, building), before any other policy and before the
// original: no health change, HitEvent, reaction or aggro. root_policy is a POD call; no lock is held here. Looked up
// in on_ready; absent (no kiln-creature-control.dll), nothing changes.
std::atomic<const KilnCreatureControlApi*> g_control{nullptr};
std::atomic<uint64_t> c_root_denied{0};
bool root_denied(const uint8_t* hit) {
    const KilnCreatureControlApi* cc = g_control.load(std::memory_order_acquire);
    uint32_t root = 0;
    if (!cc || !read_u32(hit + H.root_source, &root) || !root) return false;
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (g_api->session(&s) != KILN_OK || !s.worlds[KILN_WORLD_SERVER]) return false;
    return cc->root_policy(s.sessions[KILN_WORLD_SERVER], root) != 0;
}

// kiln.pets' target rule (dev.32, 19d §4.4/§5.3): every hit a guarded pet body is part of, as root or target, is asked of
// the pets' native safety module before any other policy and before kind != entity passes through: one rule for damage,
// reaction, knockback and aggro, with the final health change and the current health of both ends (an allowed lethal hit on
// a pet is latched and denied there). What the module needs of the game is read here, at this worker-safe seam: the
// players' and enemy AI's components and the faction (keen::ecs::Faction, 1 byte), each guarded; nothing is read for a hit
// no pet is part of. Looked up in on_ready; absent (no kiln-creature-control.dll of dev.32), nothing changes.
std::atomic<const KilnPetsApi*> g_pets{nullptr};
std::atomic<uint64_t> c_pet_denied{0};
constexpr uint32_t kFactionHash = fnv1a("keen::ecs::Faction");                     // 0xA1F30F21, 1 byte: faction +0
constexpr uint32_t kPlayerInputHash = fnv1a("keen::ecs::PlayerInput");             // 0xFB4F945A
constexpr uint32_t kEnemyAiHash = fnv1a("keen::ecs::DynamicEnemy01BehaviorState"); // private; the broker's enemy_ai test
static_assert(kFactionHash == 0xA1F30F21u && kPlayerInputHash == 0xFB4F945Au);

uint8_t pet_class(uintptr_t w, uint32_t e, uint8_t* faction) {
    *faction = KILN_PET_FACTION_UNKNOWN;
    if (!w || !e) return 0;
    uint8_t cls = KILN_PET_CLASS_KNOWN;
    if (component(w, kPlayerInputHash, e)) cls |= KILN_PET_CLASS_PLAYER;
    if (component(w, kEnemyAiHash, e)) cls |= KILN_PET_CLASS_ENEMY_AI;
    uint64_t size = 0;
    const void* f = component(w, kFactionHash, e, &size);
    uint8_t v = 0;
    if (f && size >= 1 && read_u8(f, &v)) *faction = v;
    return cls;
}

bool pets_denied(const uint8_t* hit) {
    const KilnPetsApi* pets = g_pets.load(std::memory_order_acquire);
    if (!pets) return false;
    uint32_t root = 0, target = 0, source = 0;
    if (!read_u32(hit + H.root_source, &root) || !read_u32(hit + H.target, &target)) return false;
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (g_api->session(&s) != KILN_OK || !s.worlds[KILN_WORLD_SERVER]) return false;
    const uint64_t epoch = s.sessions[KILN_WORLD_SERVER];
    if (!pets->involved(epoch, root) && !pets->involved(epoch, target)) return false;
    read_u32(hit + H.source, &source);
    KilnPetHitQuery q{};
    q.size = sizeof q;
    q.world_epoch = epoch;
    q.root_source = root;
    q.source = source;
    q.target = target;
    uint32_t flags = 0, word = 0, aggro = 0;
    uint8_t kind = 0xFF;
    read_u32(hit + H.flags, &flags);
    q.hit_flags = flags;
    if (read_u8(hit + H.kind, &kind)) q.hit_kind = kind;
    else q.hit_kind = 0xFF;
    if (!read_u32(hit + H.health_change, reinterpret_cast<uint32_t*>(&q.health_change))) q.health_change = 0;
    if (read_u32(hit + HitOffsets::reaction, &word)) {
        q.reaction = static_cast<uint16_t>(word & 0xFFFFu);
        q.pushback = static_cast<uint8_t>((word >> 16) & 0xFFu);
    }
    // a forced interrupt reacts; a build whose reflection lacks ForceInterrupt (HB 0) counts every hit as one: the pet's
    // rule then sees the hit as harmful rather than missing an interrupt
    if (!HB.force_interrupt || (flags & HB.force_interrupt)) q.reaction = q.reaction ? q.reaction : 1;
    if (read_u32(hit + HitOffsets::aggro, &aggro)) std::memcpy(&q.aggro, &aggro, sizeof q.aggro);
    int32_t cur = -1, max = -1;
    q.root_health = root && read_health(world(), registry(), root, &cur, &max) ? cur : -1;
    cur = -1;
    q.target_health = target && read_health(world(), registry(), target, &cur, &max) ? cur : -1;
    q.root_class = pet_class(world(), root, &q.root_faction);
    q.target_class = pet_class(world(), target, &q.target_faction);
    return pets->hit_policy(&q) == KILN_PET_HIT_DENY;
}

uint8_t inline_class(uint32_t entity) {
    if(!entity)return 0;
    if(entity<=0x3fe)return 1; // EMF reserved player ids; PlayerInput need not be present
    if(kc::inlinehit::template_component(world(),entity))return 3;
    return component(world(),kHealthHash,entity)?2:0;
}
int32_t inline_health(uint32_t entity) {
    int32_t cur=-1,max=-1;if(read_health(world(),registry(),entity,&cur,&max))return cur;
    const auto* p=static_cast<const uint8_t*>(kc::inlinehit::template_component(world(),entity));
    uint16_t value=0;const auto at=g_inline_layout.destructible_health;const auto size=g_inline_layout.destructible_bytes;
    return p && at<=size && size-at>=2 && copy_bytes(&value,p+at,2)?value:-1;
}
bool environment_read(KilnEntity entity,uint32_t kind,kc::environment::Snapshot*out){
    int32_t current=0,maximum=0;
    if(!read_health(world(),registry(),entity,&current,&maximum))return false;
    *out={};out->health=current;
    if(kind==2){
        uint64_t bytes=0;const auto*p=static_cast<const uint8_t*>(component(world(),fnv1a("keen::ecs::EnvironmentSensor"),entity,&bytes));
        uint8_t fog=0;
        if(g_env_fog && p && bytes==g_env_fog_size && read_u8(p+g_env_fog_at,&fog)){
            out->instant_known=true;out->instant=fog==g_env_death;
        }
    }else{out->instant_known=true;out->instant=kind==4 && entity>0x3fe;}
    return true;
}
bool inline_before(uint8_t* hit) {
    using namespace kc::inlinehit;
    if(!g_inline_on.load() || g_inline_faulted.load() || !g_inline_callbacks.any())return false;
    std::array<uint8_t,kMaxHit> record{};const auto& layout=g_inline_layout;
    if(layout.bytes>record.size() || !copy_bytes(record.data(),hit,layout.bytes)){g_inline_faulted=true;return false;}
    if(record[layout.at[Kind]]!=0){t_inline_once.reset();return false;}
    auto h=facts(layout,record.data());
    bool applies=true;uint64_t size=0;uint8_t handles=1;
    const auto* cf=static_cast<const uint8_t*>(component(world(),fnv1a("keen::ecs::CombatFlags"),h.part,&size));
    if(cf && layout.handles<=size && size-layout.handles>=1 && read_u8(cf+layout.handles,&handles))applies=handles!=0;
    if(!t_inline_once.should_fire(hit,h.impact,h.part,read<uint32_t>(record.data(),layout.at[From]),applies))return false;
    h.health_before=inline_health(h.part);if(h.health_before<0 && h.part!=h.target)h.health_before=inline_health(h.target);
    h.attacker_class=inline_class(h.attacker);h.target_class=inline_class(h.target);
    h.from_mod=(h.impact&0xff000000u)==kKilnImpactTag;
    const uint32_t weapon=read<uint32_t>(record.data(),layout.at[WeaponEntity]);
    const auto* item=static_cast<const uint8_t*>(component(world(),fnv1a("keen::ecs::ItemState"),weapon,&size));
    if(item && layout.item<=size && size-layout.item>=4)read_u32(item+layout.item,&h.weapon_item);
    KilnInlineHitChange change{};change.size=sizeof change;change.amount=h.amount;change.stamina=h.stamina;change.reaction=h.reaction;
    g_inline_callbacks.run(h,change,&kc::inlinehit::guarded);
    if(change.cancel)return true;
    if(change.amount==h.amount && change.stamina==h.stamina && change.reaction==h.reaction)return false;
    changed(layout,change,record.data());
    if(!copy_bytes(hit,record.data(),layout.bytes)){g_inline_faulted=true;return true;}
    return false;
}

struct ApplyHitFrame {
    uint8_t* prop = nullptr;
    uint8_t* hit = nullptr;
    uint32_t target = 0, impact = 0, flags = 0, interest = 0;
    int32_t hc = 0, before = -1, vg_before = 0;
    uint32_t vg_attacker = 0;
    vguard::Verdict verdict = vguard::Verdict::Pass;
    bool kiln = false, track = false;
};
constexpr size_t kMaxApplyDepth = 16;
thread_local ApplyHitFrame t_apply_frames[kMaxApplyDepth];
thread_local size_t t_apply_depth = 0;

void on_apply_hit_before(gf::combat::applyHit::BeforeEvent& ev) {
    auto* prop = static_cast<uint8_t*>(ev.outPropagate);
    auto* hit = static_cast<uint8_t*>(ev.hit);
    if (inline_before(hit)) {
        if (prop) *prop = 0;
        uint32_t impact = 0;
        if (read_u32(hit + H.impact, &impact) && (impact & 0xff000000u) == kKilnImpactTag) {
            std::lock_guard lock(g_mu);
            if (auto r = g_req_by_impact.find(impact); r != g_req_by_impact.end())
                if (auto state = g_req_state.find(r->second); state != g_req_state.end()) {
                    state->second.st.state = KILN_HIT_DROPPED;
                    state->second.step_done = g_step.load();
                }
        }
        ev.cancel();  // no original, health/stamina, event, reaction, aggro or credit
        return;
    }
    const bool retired_root = root_denied(hit);
    const bool pet_denied = !retired_root && pets_denied(hit);
    if (pet_denied && c_pet_denied.fetch_add(1, std::memory_order_relaxed) == 0) LOGI("a hit was denied by a pet's target rule");
    if (retired_root || pet_denied) {
        if (prop) *prop = 0;
        // a Kiln request (Combat.Damage) ends Dropped, as at the god-mode seam: the hit never happened
        uint32_t impact = 0;
        if (read_u32(hit + H.impact, &impact) && (impact & 0xFF000000u) == kKilnImpactTag) {
            std::lock_guard lock(g_mu);  // bookkeeping only: the original is not called on this path
            if (auto r = g_req_by_impact.find(impact); r != g_req_by_impact.end()) {
                auto st = g_req_state.find(r->second);
                if (st != g_req_state.end() && st->second.st.state == KILN_HIT_QUEUED) {
                    st->second.st.state = KILN_HIT_DROPPED;
                    st->second.step_done = g_step.load();
                }
            }
        }
        if (retired_root && c_root_denied.fetch_add(1, std::memory_order_relaxed) == 0) LOGI("a hit of a retired or quarantined root was denied");
        ev.cancel();
        return;
    }
    uint32_t target = 0, impact = 0, flags = 0;
    uint8_t kind = 0xFF;
    int32_t hc = 0;
    const bool readable = read_u32(hit + H.target, &target) && read_u8(hit + H.kind, &kind) &&
                          read_u32(hit + H.health_change, reinterpret_cast<uint32_t*>(&hc)) &&
                          read_u32(hit + H.impact, &impact) && read_u32(hit + H.flags, &flags);
    if (!readable || kind != 0) return;
    c_seen.fetch_add(1, std::memory_order_relaxed);
    const bool kiln = (impact & 0xFF000000u) == kKilnImpactTag;
    // the shelter (shelter.cpp): a hit of a creature not on the players' side on a sheltered player never happens, as on
    // a civilian villager below; a bit test while any player is sheltered, nothing otherwise
    if (hc <= 0 && kc::shelter::any() && kc::shelter::drops_hit(world(), hit, hc)) {
        if (prop) *prop = 0;
        if (kiln) {
            std::lock_guard lock(g_mu);
            if (auto r = g_req_by_impact.find(impact); r != g_req_by_impact.end()) {
                auto st = g_req_state.find(r->second);
                if (st != g_req_state.end() && st->second.st.state == KILN_HIT_QUEUED) {
                    st->second.st.state = KILN_HIT_DROPPED;
                    st->second.step_done = g_step.load();
                }
            }
        }
        ev.cancel();  // no health or stamina change, no HitEvent, no reaction
        return;
    }
    // the villager guard: before god mode and before the original, so a dropped hit never happened
    vguard::Facts vf;
    vguard::Verdict verdict = vguard::Verdict::Pass;
    int32_t vg_before = 0;
    uint32_t vg_attacker = 0;
    if (g_vg_armed.load(std::memory_order_acquire) && hc <= 0) {
        read_u32(hit + H.root_source, &vg_attacker);
        vf.target = target;
        vf.change = hc;
        vf.attacker_villager = vg_attacker && vg_attacker != target && villager_body(vg_attacker);
        if (vf.attacker_villager) {
            if (const void* fc = component(world(), kFactionHash, target)) vf.target_faction_known = read_u8(fc, &vf.target_faction);
            vf.attacker_mode = static_cast<uint8_t>(g_vg.mode(vg_attacker, nullptr));
        }
        vf.backstop = g_vg_backstop.load(std::memory_order_acquire);
        vf.target_villager = villager_body(target);
        int32_t max = 0;
        if (vf.target_villager && read_health(world(), registry(), target, &vg_before, &max)) {
            vf.health = vg_before;
            vf.mode = g_vg.mode(target, &vf.flags);
        } else {
            vf.target_villager = false;
        }
        int32_t clamped = hc;
        verdict = vguard::decide(vf, &clamped);
        if (verdict == vguard::Verdict::DropByVillager || verdict == vguard::Verdict::DropOnVillager) {
            (verdict == vguard::Verdict::DropOnVillager ? c_vg_drop_on : c_vg_drop_by).fetch_add(1, std::memory_order_relaxed);
            if (prop) *prop = 0;
            if (kiln) {
                std::lock_guard lock(g_mu);
                if (auto r = g_req_by_impact.find(impact); r != g_req_by_impact.end()) {
                    auto st = g_req_state.find(r->second);
                    if (st != g_req_state.end() && st->second.st.state == KILN_HIT_QUEUED) {
                        st->second.st.state = KILN_HIT_DROPPED;
                        st->second.step_done = g_step.load();
                    }
                }
            }
            ev.cancel();  // the hit never happened: no health change, no HitEvent, no reaction
            return;
        }
        if (verdict == vguard::Verdict::Clamp) {
            at<int32_t>(hit, H.health_change) = clamped;  // what the original applies: he keeps 1 health
            hc = clamped;
        }
    }
    if (hc < 0 && god_has(target)) {
        c_god.fetch_add(1, std::memory_order_relaxed);
        if (kiln) {
            std::lock_guard lock(g_mu);
            if (auto r = g_req_by_impact.find(impact); r != g_req_by_impact.end()) {
                auto s = g_req_state.find(r->second);
                if (s != g_req_state.end() && s->second.st.state == KILN_HIT_QUEUED) {
                    s->second.st.state = KILN_HIT_DROPPED;
                    s->second.step_done = g_step.load();
                }
            }
        }
        ev.cancel();  // the hit never happened (no health change, no HitEvent, no reaction)
        return;
    }
    const uint32_t interest = g_interest.load(std::memory_order_relaxed);
    const bool track = hc != 0 && (kiln || (interest & (KILN_COMBAT_MASK(KILN_COMBAT_DAMAGED) |
                                                         KILN_COMBAT_MASK(KILN_COMBAT_DIED))));
    int32_t before = -1, max = -1;
    if (track && !read_health(world(), registry(), target, &before, &max)) before = -1;
    if ((verdict == vguard::Verdict::Clamp || track) && t_apply_depth < kMaxApplyDepth) {
        ApplyHitFrame& frame = t_apply_frames[t_apply_depth++];
        frame = ApplyHitFrame{prop, hit, target, impact, flags, interest, hc, before, vg_before, vg_attacker, verdict, kiln, track};
    }
}

void on_apply_hit_after(gf::combat::applyHit::AfterEvent& ev) {
    auto* prop = static_cast<uint8_t*>(ev.outPropagate);
    auto* hit = static_cast<uint8_t*>(ev.hit);
    // unwinding: *prop holds no result, and a propagate left by the previous hit must not carry over either
    t_inline_once.note(!ev.unwinding() && prop && *prop != 0);
    if (t_apply_depth == 0) return;
    const ApplyHitFrame& top = t_apply_frames[t_apply_depth - 1];
    if (top.hit != hit || top.prop != prop) return;
    const ApplyHitFrame frame = t_apply_frames[--t_apply_depth];
    if (ev.cancelled() || ev.unwinding()) return;
    if (frame.verdict == vguard::Verdict::Clamp) {
        int32_t now = -1, m = 0;
        read_health(world(), registry(), frame.target, &now, &m);
        vguard::Downed d;
        d.entity = frame.target, d.attacker = frame.vg_attacker, d.health_before = frame.vg_before, d.damage = kc::health_delta(0, frame.hc),
        d.health_after = now, d.step = g_step.load();
        g_vg.downed(d);
        if (c_vg_clamped.fetch_add(1, std::memory_order_relaxed) == 0)
            LOGI("villager guard: a lethal hit on villager %u (by %u) left him at %d health; he is downed", frame.target, frame.vg_attacker, now);
    }
    if (!frame.track) return;
    int32_t after = -1, max = -1;
    if (frame.before >= 0 && !read_health(world(), registry(), frame.target, &after, &max)) after = -1;
    const bool killing = frame.before > 0 && after >= 0 && after <= 0;
    std::lock_guard lock(g_mu);
    if (killing) {
        uint32_t attacker = 0, source = 0;
        read_u32(hit + H.root_source, &attacker);
        read_u32(hit + H.source, &source);
        g_kills[frame.target] = Kill{attacker, source, kiln::play_clock.ms(),
                                     static_cast<uint8_t>(frame.kiln ? KILN_ORIGIN_KILN : KILN_ORIGIN_GAME), frame.flags};
        g_dying[frame.target] = kiln::play_clock.ms();
    }
    if (frame.kiln) {
        if (auto r = g_req_by_impact.find(frame.impact); r != g_req_by_impact.end()) {
            auto s = g_req_state.find(r->second);
            if (s != g_req_state.end() && s->second.st.state == KILN_HIT_QUEUED) {
                s->second.st.state = KILN_HIT_APPLIED;
                s->second.st.health_before = frame.before;
                s->second.st.health_after = after;
                s->second.st.killing_blow = killing;
                s->second.step_done = g_step.load();
                s->second.st.steps = static_cast<uint32_t>(s->second.step_done - s->second.step_req);
                c_kiln.fetch_add(1, std::memory_order_relaxed);
            }
        }
    }
    if (frame.before >= 0 && (frame.interest & KILN_COMBAT_MASK(KILN_COMBAT_DAMAGED)) && g_damaged.size() < 20000) {
        KilnCombatEvent dev = blank(KILN_COMBAT_DAMAGED);
        HitBuf copy;
        const bool copied = copy_bytes(copy.b, hit, static_cast<size_t>(H.size));
        if (copied) {
            fill_from_hit(dev, copy.b);
            kc::hitshape::attach_active(g_active_hit_shapes, hit_group(copy.b, H), dev);
        }
        kc::damaged::level_identity(dev, frame.target);  // target: the level whose health changed; part: the hit's root target
        dev.amount = after >= 0 ? frame.before - after : kc::health_delta(0, frame.hc);
        dev.health_before = frame.before;
        dev.health_after = after;
        dev.health_max = max;
        dev.lethal = killing;
        if (killing) dev.hit_flags |= HB.killing_blow;  // 0 on a build without WasKillingBlow: `lethal` still says it
        dev.id = g_next_id++;
        if (copied) kc::damaged::attach_damaged(g_active_landings, hit_group(copy.b, H), frame.kiln, dev, g_damaged_parts);
        g_damaged.push_back(dev);
    }
}

// ============================================================================ death program (worker thread) =====

void KILN_CALL died_each(KilnProgramCtx*, uint64_t* iter, KilnEntity, void*) {
    if (g_died_slot < 0) return;
    uint32_t ids[512];
    uint32_t n = 0;
    if (!walk_died_queue(reinterpret_cast<const uint8_t*>(iter[g_died_slot]), ids, 512, &n) || n == 0) return;
    std::lock_guard lock(g_mu);
    for (uint32_t i = 0; i < n; ++i)
        if (g_died.size() < 20000) g_died.push_back(ids[i]);
}

// The game's RevivedPlayerEvents (since 0.2.0-dev.33.23): its revive outcome program (impact_simulation, server tick)
// sends one when a friend finished holding revive, and Kiln's revive program sends the same. Reported in Pre as REVIVED.
void KILN_CALL revived_each(KilnProgramCtx*, uint64_t* iter, KilnEntity, void*) {
    if (g_revived_slot < 0) return;
    kc::RevivePair pairs[256];
    uint32_t n = 0;
    if (!walk_revived_queue(reinterpret_cast<const uint8_t*>(iter[g_revived_slot]), pairs, 256, &n) || n == 0) return;
    std::lock_guard lock(g_mu);
    for (uint32_t i = 0; i < n; ++i)
        if (g_revived.size() < 4096) g_revived.push_back(pairs[i]);
}

// The hits a guard took and the parries (since Kiln 1.0): the game's own HitEvent and ParryEvent, after the step that made
// them. Nothing is held and no hook runs. Ask for the current world's iterator slots only for the
// inputs with a listener. The game's event type indices can be in either order.
template <class T, size_t N>
void queue_guard_events(std::vector<T>& waiting, const T (&records)[N], uint32_t n, bool dropped, const char* what) {
    static bool said = false;  // once per kind, under g_mu
    bool warn = false;
    {
        std::lock_guard lock(g_mu);
        const size_t room = 4096 - waiting.size();
        waiting.insert(waiting.end(), records, records + (n < room ? n : room));
        if ((dropped || n > room) && !said) warn = said = true;
    }
    if (warn) LOGW("%s events dropped (limit %zu per step, 4096 waiting; said once)", what, N);
}

void blocked_each(const uint8_t* queue) {
    kc::BlockedHit hits[kMaxBlockedHits];
    uint32_t n = 0;
    bool dropped = false;
    if (!walk_blocked_queue(queue, hits, kMaxBlockedHits, &n, &dropped) || !n) return;
    queue_guard_events(g_blocked, hits, n, dropped, "block");
}
void parried_each(const uint8_t* queue) {
    kc::Parry parries[128];
    uint32_t n = 0;
    bool dropped = false;
    if (!walk_parry_queue(queue, parries, 128, &n, &dropped) || !n) return;
    queue_guard_events(g_parried, parries, n, dropped, "parry");
}
void KILN_CALL guard_each(KilnProgramCtx*, uint64_t* iter, KilnEntity, void*) {
    const uint32_t interest = g_interest.load(std::memory_order_relaxed);
    if (interest & KILN_COMBAT_MASK(KILN_COMBAT_BLOCKED)) {
        const int32_t slot = g_world_api->program_slot(g_guard_program, KILN_SLOT_EVENT_IN, kGuardHit);
        if (slot >= 0) blocked_each(reinterpret_cast<const uint8_t*>(iter[slot]));
    }
    if (interest & KILN_COMBAT_MASK(KILN_COMBAT_PARRIED)) {
        const int32_t slot = g_world_api->program_slot(g_guard_program, KILN_SLOT_EVENT_IN, kGuardParry);
        if (slot >= 0) parried_each(reinterpret_cast<const uint8_t*>(iter[slot]));
    }
}

// ============================================================================ falls, regeneration, attribute heals (worker threads)

uint32_t current_entity_of(void* program_ctx) {
    if (!program_ctx) return 0;
    uint32_t id = 0;
    const auto r = gf::world::currentEntityId::call(g_owner, program_ctx, &id);
    return (r.ok() && r.value) ? *static_cast<uint32_t*>(r.value) : 0;
}

float* seh_fall_pct(uintptr_t rbp) {
    __try {
        auto* dfd = *reinterpret_cast<uint8_t**>(rbp + E.fall_frame);
        return dfd ? reinterpret_cast<float*>(dfd + E.fall_pct) : nullptr;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
}

struct FallRestore {
    uintptr_t dfd = 0;
    float value = 0;
    uint32_t gen = 0;
};
thread_local FallRestore tl_fall_restore;

// fall_damage_infliction, per FallDamage entity, before `if (DynamicFallDamage.pct <= 0) skip`.
void hk_fall_check(const gf::combat::fallDamageInfliction::tap_fallCheck::Event& ev) {
    const auto* riders = g_rider_fall.load(std::memory_order_acquire);
    const bool protected_riders = riders && riders->armed();
    const bool want = (g_interest.load(std::memory_order_relaxed) & KILN_COMBAT_MASK(KILN_COMBAT_FALL)) != 0 &&
                      g_listener.load(std::memory_order_relaxed);
    if (!protected_riders && !want && g_fall_pending.load(std::memory_order_relaxed) == 0) return;
    float* pct = seh_fall_pct(reinterpret_cast<uintptr_t>(ev.frameBase));
    if (!pct) return;
    const float v = *pct;
    if (v <= 0 && g_fall_pending.load(std::memory_order_relaxed) == 0) return;
    const uint32_t e = current_entity_of(ev.programCtx);
    if (!e) return;
    const bool protected_fall = v > 0 && protected_riders && riders->suppress(e, world(), pct, g_step.load());
    std::lock_guard lock(g_mu);
    if (protected_fall) {
        // Preserve the game's settled fall state and leave unrelated damage paths alone.
        *pct = -v;
        const auto erased = g_fall_decided.erase(e) + std::erase_if(g_fall_held, [e](const FallHeld& h) { return h.entity == e; });
        g_fall_pending.fetch_sub(static_cast<uint32_t>(erased), std::memory_order_relaxed);
        return;
    }
    if (auto d = g_fall_decided.find(e); d != g_fall_decided.end()) {
        const FallDecision f = d->second;
        g_fall_decided.erase(d);
        if (f.canceled) {
            *pct = -f.orig_pct;  // what the game leaves after applying it: the next calculation yields 0
        } else {
            *pct = f.pct;        // applied by the original code below; its sign flip is replaced by -orig_pct
            const uint32_t cur_gen = static_cast<uint32_t>(g_fall_restore_pending.load(std::memory_order_acquire) >> 32);
            uint32_t gen = tl_fall_restore.gen;
            if (!tl_fall_restore.dfd || tl_fall_restore.gen != cur_gen) gen = fall_restore_acquire_gen();
            tl_fall_restore = FallRestore{reinterpret_cast<uintptr_t>(pct) - static_cast<uintptr_t>(E.fall_pct), -f.orig_pct, gen};
        }
        g_fall_pending.fetch_sub(1, std::memory_order_acq_rel);
        return;
    }
    if (v <= 0 || !want) return;
    for (const FallHeld& h : g_fall_held)
        if (h.entity == e) {
            *pct = 0;  // still waiting for the listener
            return;
        }
    if (g_fall_held.size() >= 4096) return;
    g_fall_held.push_back(FallHeld{e, v, pct[-1], g_step.load()});
    g_fall_pending.fetch_add(1, std::memory_order_relaxed);
    *pct = 0;  // skipped this step: no damage, no landing sequence, no sign flip
}

// fall_damage_infliction, the store of the flipped pct (movss [rax+pct], xmm6): keep the game's own "applied" value
// when Kiln applied a different amount.
void hk_fall_store(gf::combat::fallDamageInfliction::tap_fallStore::ModifyEvent& ev) {
    FallRestore& r = tl_fall_restore;
    if (!r.dfd) return;
    const uint32_t expected_gen = r.gen;
    const uint32_t cur_gen = static_cast<uint32_t>(g_fall_restore_pending.load(std::memory_order_acquire) >> 32);
    if (cur_gen == expected_gen && reinterpret_cast<uintptr_t>(ev.dynamicFallDamage) == r.dfd) ev.flippedPct = r.value;
    r.dfd = 0;
    fall_restore_release_gen(expected_gen);
}

// health_recharge, before `Health[current] += points`: the points are withheld and re-added in Pre after the listener.
void hk_regen(gf::combat::regenProgram::tap_regenAdd::ModifyEvent& ev) {
    if (!(g_interest.load(std::memory_order_relaxed) & KILN_COMBAT_MASK(KILN_COMBAT_HEAL)) ||
        !g_listener.load(std::memory_order_relaxed))
        return;
    const int32_t amount = ev.regenPoints;
    if (amount <= 0) return;
    const uint32_t e = current_entity_of(ev.programCtx);
    if (!e) return;
    {
        std::lock_guard lock(g_mu);
        if (g_regen.size() >= 20000) return;
        g_regen.push_back(RegenRec{e, amount});
    }
    ev.regenPoints = 0;  // add 0 (the attribute recalculation still runs)
}

// changeAttributeValue, its record of a Health/Stamina/Mana change (ebx attribute, edi entity, r13d old, r14d new).
void hk_attr(const gf::combat::changeAttributeValue::tap_attrChangeRecord::Event& ev) {
    if (!(g_interest.load(std::memory_order_relaxed) & KILN_COMBAT_MASK(KILN_COMBAT_HEAL))) return;
    if (ev.attributeId != kAttrHealth) return;
    if (ev.afterValue <= ev.beforeValue) return;
    std::lock_guard lock(g_mu);
    if (g_attr.size() < 20000) g_attr.push_back(AttrRec{ev.entity, ev.beforeValue, ev.afterValue});
}

// ============================================================================ Pre (tick thread) ==================

bool seh_call_listener(KilnCombatListenerFn fn, KilnCombatEvent* ev, uint32_t n, void* user, uint32_t* out) {
    __try {
        *out = fn(ev, n, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The world the singletons below belong to (tick thread). A new server world (a client hosting again) re-reads them
// at its first Pre, before its first conclusion: never the previous world's ImpactSystem or AttributeRegistry.
uintptr_t g_bound_world = 0;

// Per-world state ends with its server world (docs/kiln/client.md, "For service authors"): a client can host several
// worlds one after another, and entity ids repeat (the host's player is entity 1 in every world). Held hits and
// damage requests of the old world never reach the next one's ImpactSystem; deaths, kills, corpses, god-mode holds and
// falls are forgotten. Runs on the server world's thread (its destroy, or the next world's first Pre), so no conclusion
// or program of that world runs meanwhile.
void max_health_world_reset();  // max health section below
void max_health_pre();

void reset_world(const char* why) {
    size_t held = 0, requests = 0, gods = 0, tracked = 0;
    {
        std::lock_guard lock(g_mu);
        held = g_held_new.size() + g_release.size();
        requests = g_requests.size();
        gods = g_god.size();
        tracked = g_dying.size() + g_reported.size() + g_watch.size() + g_corpses.size() + g_kills.size();
        const uint64_t step = g_step.load();
        for (auto& [id, s] : g_req_state)
            if (s.st.state != KILN_HIT_APPLIED && s.st.state != KILN_HIT_DROPPED)
                s.st.state = KILN_HIT_DROPPED, s.step_done = step;
        g_held_new.clear();
        g_release.clear();
        note_waiting();
        g_requests.clear();
        g_injected.clear();
        g_damaged.clear();
        g_active_landings.clear();
        g_active_hit_shapes.clear();
        g_damaged_parts.clear();
        g_kills.clear();
        g_died.clear();
        g_revived.clear();
        g_blocked.clear();
        g_parried.clear();
        g_dying.clear();
        g_reported.clear();
        g_watch.clear();
        g_corpses.clear();
        g_loot_tracker_gen.fetch_add(1, std::memory_order_release);
        g_god.clear();
        g_god_floor.clear();
        g_creature_floor.clear();
        g_god_count.store(0);
        g_god_off.clear();
        g_god_off_count.store(0);
        g_fall_held.clear();
        g_fall_decided.clear();
        g_fall_pending.store(0);
        fall_restore_bump_gen();
        g_regen.clear();
        g_attr.clear();
    }
    sync_mid_hooks();
    g_vg.clear();
    g_vg_bodies.clear();
    {
        std::lock_guard l(g_vg_mu);
        g_vg_skipped.clear();
    }
    kc::damage::world_reset();
    kc::shelter::world_reset();  // every shelter hold ends with its world
    kc::modattr::world_reset();  // mod attribute values live as long as their world (rebuilt from gear, buffs and skills)
    g_registry.store(nullptr);
    g_system.store(nullptr);
    g_world.store(0, std::memory_order_release);
    g_bound_world = 0;
    kc::gatebind::world_reset();
    max_health_world_reset();
    LOGI("server world closed (%s): %zu held hit(s) and %zu damage request(s) dropped, %zu god-mode hold(s) and %zu "
         "tracked entit(ies) forgotten; waiting for the next server world", why, held, requests, gods, tracked);
}

void KILN_CALL on_world_event(const KilnWorldEvent* ev, void*) {
    if (ev && ev->kind == KILN_WORLD_SERVER && ev->event == KILN_WORLD_STOPPING) {
        kc::environment::world_closed();
        if (g_bound_world) reset_world("the game is closing it");
    }
}

void refresh_singletons(uintptr_t w) {
    static uint64_t last = 0;
    const uint64_t step = g_step.load();
    if (w == g_bound_world && g_registry.load() && g_system.load() && step < last + 250) return;
    last = step;
    g_bound_world = w;
    auto get_s = [&](const char* n) {
        return reinterpret_cast<void*>(g_api->singleton(w, KilnStr{n, std::strlen(n)}));
    };
    void* reg = get_s("impact::AttributeRegistry");
    void* sys = get_s("impact::ImpactSystem");
    if (reg != g_registry.load() || sys != g_system.load()) {
        LOGI("world singletons: AttributeRegistry %p, ImpactSystem %p", reg, sys);
        g_registry.store(reg);
        g_system.store(sys);
    }
}

Floors& floors_for(uint32_t e) { return is_player_id(e) ? g_god_floor : g_creature_floor; }

void restore_floors(Floors& floors) {
    if (g_god_count.load() == 0) return;
    std::vector<std::pair<uint32_t, int32_t>> fix;
    {
        std::lock_guard lock(g_mu);
        for (auto& [e, floor] : floors) {
            if (g_god_off.count(e)) continue;  // the Gate forced god mode off (creatureState.invulnerable)
            int32_t cur = 0, max = 0;
            if (!read_health(world(), registry(), e, &cur, &max)) continue;
            if (cur < floor)
                fix.emplace_back(e, floor);
            else
                floor = cur;
        }
    }
    for (auto [e, floor] : fix) {
        auto* comp = static_cast<uint8_t*>(component(world(), kHealthHash, e));
        int32_t *pc = nullptr, *pm = nullptr;
        if (!comp || !health_slots(registry(), comp, &pc, &pm)) continue;
        int32_t cur = 0, max = 0;
        read_health(world(), registry(), e, &cur, &max);
        const int32_t want = std::min(floor, max);
        if (want > cur && apply_health_target(e, comp, cur, want)) c_god_restored.fetch_add(1);
    }
}

void god_floors() {
    restore_floors(g_creature_floor);
    if (!g_after_roster) restore_floors(g_god_floor);
}

// Combat's Pre normally precedes kiln.players. A slot may already have a different occupant by then.
// This second Pre subscribes at ready, after the roster scan, and visits only the players' floors.
void KILN_CALL after_roster(const KilnTickInfo*, void*) {
    if (world() && registry()) restore_floors(g_god_floor);
}

// ---- the villager guard in Pre (tick thread) ----
// kiln.decisions' native death guard: a villager with a combat body whose health reached 0 is not marked dead in this step;
// the Pre after puts him back to 1. Runs on the death program's thread: component reads only.
uint32_t KILN_CALL vg_death_guard(uint64_t, uint32_t entity, int32_t) {
    if (!g_vg_armed.load(std::memory_order_acquire) || !villager_body(entity)) return KILN_DEATH_GUARD_PASS;
    {
        std::lock_guard l(g_vg_mu);
        if (g_vg_skipped.size() < 4096) g_vg_skipped.push_back(entity);
    }
    if (c_vg_backstops.fetch_add(1, std::memory_order_relaxed) == 0)
        LOGW("villager guard: villager %u reached 0 health at the death boundary (not through a hit); his death is skipped and he is put back to 1", entity);
    return KILN_DEATH_GUARD_SKIP;
}

// The backstop's state, from set_death_guard's answer and kiln.decisions' rows (a fault or a refused hook lowers them later).
// Tick. `why`: the reason when set_death_guard was not taken (empty otherwise).
void villager_backstop_check(const std::string& why = std::string()) {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, std::strlen(KILN_CAPS_SERVICE)}, 1));
    auto state = [&](const char* name, bool* found) {
        KilnCapRow r{};
        r.size = sizeof r;
        *found = caps && caps->find && caps->find(KilnStr{name, std::strlen(name)}, &r) == KILN_OK;
        return *found ? r.state : 0u;
    };
    bool gf = false, df = false;
    const uint32_t guards = state("decisions.native_guards", &gf), death = state("events.death", &df);
    const bool live = vguard::backstop_live(g_vg_backstop_set, gf, guards, df, death);
    g_vg_backstop.store(live, std::memory_order_release);
    if (live) {
        g_vg_backstop_told = false;
        return;
    }
    g_vg_detail = "no death backstop, so no villager fights (no hit lands on one): " +
                  (!why.empty() ? why
                   : !g_vg_backstop_set ? std::string("kiln.decisions did not take Kiln's native death guard")
                   : !gf || guards != vguard::kCapAvailable ? std::string("decisions.native_guards is off (kiln.decisions faulted, or the death hook was refused)")
                                                            : std::string("events.death is off (the death hook could not go in)"));
    if (!g_vg_backstop_told) LOGW("villager guard: %s", g_vg_detail.c_str());
    g_vg_backstop_told = true;
}

void villager_guard_arm() {
    g_vg_arm_checked = true;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, std::strlen(KILN_CAPS_SERVICE)}, 1));
    KilnCapRow r{};
    r.size = sizeof r;
    static const char kBody[] = "villagers.combat.body";
    const bool bodies = caps && caps->find && caps->find(KilnStr{kBody, sizeof kBody - 1}, &r) == KILN_OK && r.state == KILN_CAP_AVAILABLE;
    if (!bodies) {
        g_vg_detail = "no villager combat bodies in this start";
        return;
    }
    if (!g_vg_on.load()) {
        g_vg_detail = "villager combat bodies are here and the guard is off";  // kiln.content does not make them then: not reached
        LOGE("villager guard: %s", g_vg_detail.c_str());
        return;
    }
    g_vg_armed.store(true, std::memory_order_release);
    // the death boundary's backstop, when kiln.decisions has the native guard seam (Kiln's guard is set beside the others)
    const auto* d = static_cast<const KilnDecisionsApiV1*>(g_api->service(KilnStr{KILN_DECISIONS_SERVICE, std::strlen(KILN_DECISIONS_SERVICE)}, 1));
    // Several owners' guards since dev.32's integration (kiln_decisions.h: each asked in order, any skip wins; dev.32's
    // pets set theirs beside this one). Without it no villager fights: no hit lands on one (vguard::decide) and set_mode
    // refuses FIGHTING.
    std::string no_backstop;
    if (d && d->header.size >= offsetof(KilnDecisionsApiV1, set_death_guard) + sizeof(void*) && d->set_death_guard) {
        const KilnResult rc = d->set_death_guard(g_owner, &vg_death_guard);
        g_vg_backstop_set = rc == KILN_OK;
        if (rc != KILN_OK)
            no_backstop = "kiln.decisions refused Kiln's native death guard (" + std::to_string(rc) +
                          "): decisions.native_guards and kiln.decisions' log say why";
    } else {
        no_backstop = "kiln.decisions is not here, or older than 0.2.0-dev.29";
    }
    villager_backstop_check(no_backstop);
    LOGI("villager guard: armed (villager combat bodies in this start): lethal hits leave 1 health, civilians are not hit, villagers never hit "
         "the players' side; death backstop %s",
         g_vg_backstop.load() ? "on (kiln.decisions' native guard)" : "off: no villager fights in this start");
}

// Each Pre: every villager with a body below 1 health (recorded, skipped by the backstop, or found by the scan) is put back to 1.
void villager_guard_pre() {
    if (!g_vg_arm_checked) villager_guard_arm();
    if (!g_vg_armed.load(std::memory_order_acquire)) return;
    // about once a second: the backstop's rows, and the villagers with a body (a civilian has no record, and a game write
    // of his health that is no hit, a burn's attribute change or an admin's kill, is put back here before the next death)
    if (g_vg_pres++ % kVgScanEvery == 0) {
        if (g_vg_backstop_set || g_vg_backstop.load()) villager_backstop_check();
        if (g_world_api && g_world_api->find) {
            static std::vector<KilnEntity> buf(4096);
            uint32_t n = 0;
            g_vg_bodies.clear();
            if (g_world_api->find(kDynamicNpcHash, buf.data(), static_cast<uint32_t>(buf.size()), &n) == KILN_OK)
                for (uint32_t i = 0; i < n && i < buf.size(); ++i)
                    if (villager_body(buf[i])) g_vg_bodies.push_back(buf[i]);
        }
    }
    std::vector<uint32_t> skipped;
    {
        std::lock_guard l(g_vg_mu);
        skipped.swap(g_vg_skipped);
    }
    for (uint32_t e : vguard::floor_targets(g_vg.entities(), skipped, g_vg_bodies)) {
        int32_t cur = 0, max = 0;
        if (!read_health(world(), registry(), e, &cur, &max)) continue;
        const int32_t want = vguard::floor_of(cur, max);
        if (!want) continue;
        auto* comp = static_cast<uint8_t*>(component(world(), kHealthHash, e));
        int32_t *pc = nullptr, *pm = nullptr;
        if (!comp || !health_slots(registry(), comp, &pc, &pm)) continue;
        if (apply_health_target(e, comp, cur, want)) c_vg_floors.fetch_add(1, std::memory_order_relaxed);
    }
}

// Groups the held hits per (root target, impact) as the conclusion does, one event per group (its strongest hit).
struct Group {
    size_t leader;
    std::vector<size_t> members;
    int32_t ev = -1;
    int32_t kb = -1;      // KNOCKBACK event index
    bool repeat = false;  // the impact already hit the target: the conclusion would skip it; dropped, not reported
    bool was_hurt = false;  // damage hit scaled to 0 by a hit shape's damage_factor
};


// A creature drop: the corpse itself, or an entity of a LootContainer_* template (kiln.spawn's template infos).
bool is_loot_container(uint32_t e) {
    if (!g_spawn_api) return false;
    KilnEntitySnapshot snap{};
    snap.size = sizeof snap;
    if (g_spawn_api->entity_info(e, &snap) != KILN_OK || !snap.has_template) return false;
    KilnTemplateInfo ti{};
    ti.size = sizeof ti;
    if (g_spawn_api->template_get(&snap.template_guid, &ti) != KILN_OK) return false;
    return std::strncmp(ti.name, "LootContainer", 13) == 0;
}

// Watch a non-player's corpse for its drops (under g_mu). Its first scan takes the baseline: what lies near it then is
// never reported (before 0.2.0-dev.32.37 the brace-initialization left `baseline` false, so it never was).
void watch_corpse(uint32_t e, const KilnVec3& at, uint32_t killer) {
    Corpse c;
    c.at = at, c.at_ms = kiln::play_clock.ms(), c.killer = killer;
    g_corpses[e] = std::move(c);
}

bool loot_position_of(uint32_t e, KilnVec3* out) { return position_of(e, out); }

struct LootPorts {
    uintptr_t w;
    int32_t read_changes(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t cap,
                         uint32_t* out_count) const {
        if (!g_world_changes || !g_origin_rows || !E.transform_ok) {
            if (epoch) *epoch = 0;
            if (cursor) *cursor = 0;
            if (out_count) *out_count = 0;
            return KILN_WORLD_CHANGES_INACTIVE;
        }
        return g_world_changes->read(epoch, cursor, out, cap, out_count);
    }
    bool find_all(std::vector<uint32_t>& out) const {
        if (!g_world_api) return false;
        if (out.size() < 16384) out.resize(16384);
        uint32_t n = 0;
        KilnResult rc = g_world_api->find(kDestroyOnLootHash, out.data(), static_cast<uint32_t>(out.size()), &n);
        if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
            out.resize(n + 256);
            rc = g_world_api->find(kDestroyOnLootHash, out.data(), static_cast<uint32_t>(out.size()), &n);
        }
        if (rc == KILN_ERR_NOT_FOUND) {
            out.clear();
            return true;
        }
        if (rc != KILN_OK) return false;
        out.resize(n);
        return true;
    }
    KilnResult positions(KilnWorldOriginRow* rows, uint32_t capacity, uint32_t* n) const {
        return g_origin_rows ? g_origin_rows->positions(kDestroyOnLootHash, rows, capacity, n) : KILN_ERR_UNAVAILABLE;
    }
    bool has_destroy_on_loot(uint32_t e) const { return component(w, kDestroyOnLootHash, e) != nullptr; }
    bool position_of(uint32_t e, KilnVec3* out) const { return loot_position_of(e, out); }
};

// Loot near watched corpses. Containers must be seen in two scans (>= 12 steps old) before they are reported, so
// the game's default_inventory init program has filled them.
void scan_corpses(uintptr_t w, uint32_t interest, std::vector<KilnCombatEvent>& events) {
    std::vector<std::pair<uint32_t, KilnVec3>> watched;
    {
        std::lock_guard lock(g_mu);
        watched.reserve(g_corpses.size());
        for (const auto& [id, c] : g_corpses) watched.emplace_back(id, c.at);
    }
    if (watched.empty()) return;
    LootPorts ports{w};
    std::vector<std::pair<uint32_t, KilnVec3>> loot;
    if (!g_loot_tracker.collect_nearby(watched, ports, loot)) return;
    static bool logged_batch = false, logged_full = false;
    if (g_loot_tracker.is_synced() && !logged_batch) {
        logged_batch = true;
        LOGI("corpse drops: live position batch agrees with the full scan");
    } else if (!g_loot_tracker.is_synced() && !logged_full) {
        logged_full = true;
        LOGI("corpse drops: using the full scan (%s)", !g_origin_rows ? "position service unavailable" :
             !E.transform_ok ? "transform layout unavailable" : g_loot_tracker.reason());
    }
    std::lock_guard lock(g_mu);
    std::vector<uint32_t> nearby, report;
    for (auto it = g_corpses.begin(); it != g_corpses.end();) {
        Corpse& c = it->second;
        nearby.clear(), report.clear();
        for (auto& [e, p] : loot)
            if (kc::drops::within_4m(p, c.at)) nearby.push_back(e);
        if (component(w, kInventoryHash, it->first)) nearby.push_back(it->first);
        kc::drops::scan(it->first, c, nearby, is_loot_container, [&](uint32_t e) {
            for (auto& [le, lp] : loot)
                if (le == e) return kc::drops::owner(g_corpses, e, lp);
            return uint32_t{0};
        }, report);
        for (uint32_t e : report) {
            c_drops.fetch_add(1);
            if (!(interest & KILN_COMBAT_MASK(KILN_COMBAT_DROPS))) continue;
            KilnCombatEvent ev = blank(KILN_COMBAT_DROPS);
            ev.id = g_next_id++;
            ev.target = it->first;
            ev.part = e;
            ev.attacker = c.killer;
            ev.origin = KILN_ORIGIN_GAME;
            position_of(e, &ev.position);
            events.push_back(ev);
        }
        it = kiln::play_clock.ms() > c.at_ms + kCorpseMs ? g_corpses.erase(it) : std::next(it);
    }
}

void resolve_attributes_if_due(uint64_t step);  // attributes (v2) section below

void on_pre_impl(const KilnTickInfo* tick) {
    g_step.store(tick->step);
    kiln::play_clock.tick();  // the limits meant in seconds
    inline_caps();
    if (g_falls_ok && !g_rider_fall.load(std::memory_order_acquire)) {
        constexpr const char name[] = KILN_RIDER_FALL_SERVICE;
        const auto* t = static_cast<const KilnRiderFallApi*>(g_api->service({name, sizeof name - 1}, KILN_RIDER_FALL_VERSION));
        if (t && t->header.version == KILN_RIDER_FALL_VERSION && t->header.size >= sizeof(*t) && t->suppress && t->armed)
            g_rider_fall.store(t, std::memory_order_release);
    }
    // A guard can be acquired and released entirely between two Pre calls.
    if (g_tap_subs.fall_armed.load(std::memory_order_acquire) && !rider_fall_armed())
        sync_mid_hooks(false, true);
    g_pre_runs.fetch_add(1);
    const uintptr_t w = g_api->server_world ? g_api->server_world() : 0;
    if (!w) return;
    if (g_bound_world && w != g_bound_world) reset_world("a new server world started without a stop event");
    g_world.store(w, std::memory_order_release);
    refresh_singletons(w);
    if (!registry()) return;
    kc::environment::tick();
    resolve_attributes_if_due(tick->step);
    god_floors();
    max_health_pre();  // raised creatures follow their natural max (since 0.2.0-dev.32.11)
    kc::gatebind::pre(tick->step);  // the Gate's damage / kill actions and the old API's hits answered
    villager_guard_pre();
    kc::shelter::pre(w);  // sheltered players: the aggro scan, holds of players gone
    kc::modattr::pre(w);  // mod attributes: the natives' attachments, players who left, entities gone

    const KilnCombatListenerFn fn = g_listener.load();
    const uint32_t interest = fn ? g_interest.load() : 0;
    std::vector<Held> held;
    std::vector<KilnCombatEvent> events;
    std::vector<kc::damaged::DamagedParts> damaged_parts;
    std::vector<uint32_t> died;
    std::vector<kc::RevivePair> revived;
    std::vector<kc::BlockedHit> blocked;
    std::vector<kc::Parry> parried;
    {
        std::lock_guard lock(g_mu);
        held.swap(g_held_new);
        events.swap(g_damaged);
        damaged_parts.swap(g_damaged_parts);
        died.swap(g_died);
        revived.swap(g_revived);
        blocked.swap(g_blocked);
        parried.swap(g_parried);
        // Prune memory.
        const uint64_t played = kiln::play_clock.ms();
        for (auto it = g_kills.begin(); it != g_kills.end();)
            it = played > it->second.at_ms + kKillMemoryMs ? g_kills.erase(it) : std::next(it);
        for (auto it = g_req_state.begin(); it != g_req_state.end();) {
            const bool done = it->second.st.state == KILN_HIT_APPLIED || it->second.st.state == KILN_HIT_DROPPED;
            if (done && !it->second.done_ms) it->second.done_ms = played;
            if (done && played > it->second.done_ms + kStatusMs) {
                g_req_by_impact.erase(static_cast<uint32_t>(kKilnImpactTag | (it->first & 0xFFFFFF)));
                it = g_req_state.erase(it);
            } else {
                ++it;
            }
        }
    }
    if (!(interest & KILN_COMBAT_MASK(KILN_COMBAT_DAMAGED))) events.clear();

    kc::damage::clear_events();
    if (interest & KILN_COMBAT_MASK(KILN_COMBAT_DAMAGED))
        for (const auto& dp : damaged_parts) kc::damage::remember_event(dp.id, dp.final_value);
    // HURT / HEAL for held hits.
    std::vector<Group> groups;
    if (!held.empty()) {
        std::unordered_map<uint64_t, size_t> by_key;
        for (size_t i = 0; i < held.size(); ++i) {
            const uint8_t* r = held[i].rec.b;
            const uint32_t t = get<uint32_t>(r, H.target), rt = get<uint32_t>(r, H.root_target);
            const uint64_t key = (static_cast<uint64_t>(rt ? rt : t) << 32) | get<uint32_t>(r, H.impact);
            auto [it, fresh] = by_key.try_emplace(key, groups.size());
            if (fresh) groups.push_back(Group{i, {}, -1, -1, false, false});
            Group& g = groups[it->second];
            g.members.push_back(i);
            g.was_hurt |= held[i].was_hurt;
            const int32_t cur_hc = get<int32_t>(held[g.leader].rec.b, H.health_change);
            const int32_t cand_hc = get<int32_t>(r, H.health_change);
            if (kc::hitshape::beats_group_leader(cur_hc, held[g.leader].was_hurt, cand_hc, held[i].was_hurt))
                g.leader = i;
        }
        for (auto& g : groups) {
            const uint8_t* r = held[g.leader].rec.b;
            const int32_t hc = get<int32_t>(r, H.health_change);
            // A repeat hit of an impact that already hit this target (a swing spanning several steps, a zone spell's
            // calls between its ticks): the game skips it in the step it was made, so it is neither reported nor put back
            // (put back a step late, after a zone's timer cleared the impact's hits, it would land unreported: kiln#174).
            void* sys = g_system.load();
            if (held_repeat(sys, r)) {
                g.repeat = true;
                c_repeats.fetch_add(1, std::memory_order_relaxed);
                continue;
            }
            const uint32_t kind = (hc < 0 || (hc == 0 && g.was_hurt)) ? KILN_COMBAT_HURT : hc > 0 ? KILN_COMBAT_HEAL : 0;
            const bool want_kind = kind && (interest & KILN_COMBAT_MASK(kind));
            const bool want_kb = kind != KILN_COMBAT_HEAL && (interest & KILN_COMBAT_MASK(KILN_COMBAT_KNOCKBACK)) &&
                                 (get<uint8_t>(r, HitOffsets::push_back) != 0 || get<uint16_t>(r, HitOffsets::reaction) != 0);
            if (!want_kind && !want_kb) continue;
            KilnCombatEvent ev = blank(kind);
            fill_from_hit(ev, r);
            ev.id = held[g.leader].id;
            ev.program_id = held[g.leader].program_id;
            if (held[g.leader].has_damage_parts) kc::damage::remember_event(ev.id, held[g.leader].damage_parts);
            ev.step = held[g.leader].step;
            ev.amount = kc::hit_amount(hc);
            ev.cause = KILN_HEAL_HIT;
            if (held[g.leader].request) ev.origin = KILN_ORIGIN_KILN;
            int32_t cur = 0, max = 0;
            if (read_health(w, registry(), ev.target, &cur, &max)) {
                ev.health_before = cur;
                ev.health_max = max;
                ev.lethal = kind == KILN_COMBAT_HURT && ev.amount >= cur && cur > 0;
            }
            const float* dir = reinterpret_cast<const float*>(r + HitOffsets::direction);
            ev.direction = KilnVec3{dir[0], dir[1], dir[2]};
            ev.push_back = get<uint8_t>(r, HitOffsets::push_back);
            if (want_kind) {
                g.ev = static_cast<int32_t>(events.size());
                events.push_back(ev);
            }
            if (want_kb) {  // after its HURT event: the listener skips it when the hit was canceled
                ev.kind = KILN_COMBAT_KNOCKBACK;
                g.kb = static_cast<int32_t>(events.size());
                events.push_back(ev);
                c_kb.fetch_add(1, std::memory_order_relaxed);
            }
        }
    }

    // FALL, regeneration and attribute HEAL events.
    std::vector<FallHeld> falls;
    std::vector<RegenRec> regen;
    std::vector<AttrRec> attr;
    {
        std::lock_guard lock(g_mu);
        falls.swap(g_fall_held);
        regen.swap(g_regen);
        attr.swap(g_attr);
        // decisions the program never applied (the entity went away): forget them after ~2 s
        for (auto it = g_fall_decided.begin(); it != g_fall_decided.end();) {
            if (kiln::play_clock.ms() > it->second.at_ms + kDyingMs) {
                it = g_fall_decided.erase(it);
                g_fall_pending.fetch_sub(1, std::memory_order_relaxed);
            } else {
                ++it;
            }
        }
    }
    const size_t fall_base = events.size();
    for (const FallHeld& f : falls) {
        c_falls.fetch_add(1, std::memory_order_relaxed);
        KilnCombatEvent ev = blank(KILN_COMBAT_FALL);
        ev.id = g_next_id++;
        ev.target = ev.part = f.entity;
        ev.is_player = is_player_id(f.entity);
        ev.origin = KILN_ORIGIN_GAME;
        ev.step = f.step;
        ev.fall_distance = f.dist;
        ev.fall_fraction = f.pct;
        int32_t cur = 0, max = 0;
        if (read_health(w, registry(), f.entity, &cur, &max)) {
            ev.health_before = cur;
            ev.health_max = max;
            const double after = std::max(0.0, std::floor(static_cast<double>(cur) - static_cast<double>(max) * f.pct));
            ev.amount = cur - static_cast<int32_t>(after);
            ev.lethal = cur > 0 && after <= 0;
        }
        if (god_has(f.entity)) ev.canceled = 1;
        position_of(f.entity, &ev.position);
        events.push_back(ev);
    }
    const size_t regen_base = events.size();
    for (const RegenRec& r : regen) {
        c_regen.fetch_add(1, std::memory_order_relaxed);
        KilnCombatEvent ev = blank(KILN_COMBAT_HEAL);
        ev.id = g_next_id++;
        ev.target = ev.part = r.entity;
        ev.is_player = is_player_id(r.entity);
        ev.origin = KILN_ORIGIN_GAME;
        ev.cause = KILN_HEAL_REGENERATION;
        ev.amount = r.amount;
        int32_t cur = 0, max = 0;
        if (read_health(w, registry(), r.entity, &cur, &max)) ev.health_before = cur, ev.health_max = max;
        position_of(r.entity, &ev.position);
        events.push_back(ev);
    }
    const size_t attr_base = events.size();
    for (const AttrRec& a : attr) {
        c_attr.fetch_add(1, std::memory_order_relaxed);
        KilnCombatEvent ev = blank(KILN_COMBAT_HEAL);
        ev.id = g_next_id++;
        ev.target = ev.part = a.entity;
        ev.is_player = is_player_id(a.entity);
        ev.origin = KILN_ORIGIN_GAME;
        ev.cause = KILN_HEAL_ATTRIBUTE;
        ev.amount = kc::health_delta(a.after, a.before);
        ev.health_before = a.before;
        ev.health_after = a.after;
        int32_t cur = 0, max = 0;
        if (read_health(w, registry(), a.entity, &cur, &max)) ev.health_max = max;
        position_of(a.entity, &ev.position);
        events.push_back(ev);
    }

    // DIED. The game's death program marks an actor dead (Actor state bit 7) in the step after its Health fell
    // below 1, but sends its EntityDiedEvent only once the actor is in state 12 (its death sequence; only for
    // simulated actors, i.e. near a player) or alive again. Kiln reports the dead mark: for candidates it saw coming
    // (killing blows, set_health 0, players polled every step) at once, and for anything else when the game's
    // EntityDiedEvent arrives. One report per death; the entity is reported again only after it was alive again.
    {
        if (!died.empty()) {
            c_game_died.fetch_add(died.size());
            static bool logged = false;
            if (!logged) {
                logged = true;
                LOGI("first EntityDiedEvent read: entity %u (%zu this step)", died[0], died.size());
            }
        }
        std::vector<uint32_t> now_dead;
        std::lock_guard lock(g_mu);
        for (uint32_t p = 1; p <= kPlayerSlots; ++p)
            if (!g_reported.count(p) && !g_dying.count(p)) {
                bool has_actor = false;
                if (actor_dead(w, p, &has_actor)) g_dying[p] = kiln::play_clock.ms();
            }
        for (auto it = g_dying.begin(); it != g_dying.end();) {
            bool has_actor = false;
            const bool dead = actor_dead(w, it->first, &has_actor);
            if (dead && !g_reported.count(it->first)) {
                now_dead.push_back(it->first);
                it = g_dying.erase(it);
            } else if (!has_actor || dead || kiln::play_clock.ms() > it->second + kDyingMs) {
                it = g_dying.erase(it);  // no actor (a prop), already reported, or it survived
            } else {
                ++it;
            }
        }
        for (uint32_t e : died)
            if (!g_reported.count(e) && std::find(now_dead.begin(), now_dead.end(), e) == now_dead.end())
                now_dead.push_back(e);
        // Forget reports of entities that are alive again or gone (the respawn watch reports the former itself).
        for (auto it = g_reported.begin(); it != g_reported.end();) {
            bool has_actor = false;
            const bool dead = actor_dead(w, it->first, &has_actor);
            it = (!has_actor || !dead) && it->second != tick->step ? g_reported.erase(it) : std::next(it);
        }
        for (uint32_t e : now_dead) {
            g_reported[e] = tick->step;
            c_deaths.fetch_add(1);
            if (is_player_id(e) || g_watch_all) g_watch[e] = tick->step;
            KilnCombatEvent ev = blank(KILN_COMBAT_DIED);
            ev.id = g_next_id++;
            ev.target = ev.part = e;
            ev.is_player = is_player_id(e);
            ev.origin = KILN_ORIGIN_OTHER;
            if (auto k = g_kills.find(e); k != g_kills.end()) {
                ev.attacker = k->second.attacker;
                ev.source = k->second.source;
                ev.origin = k->second.origin;
                ev.hit_flags = k->second.flags | HB.killing_blow;
                g_kills.erase(k);
            }
            int32_t cur = 0, max = 0;
            if (read_health(w, registry(), e, &cur, &max)) ev.health_after = cur, ev.health_max = max;
            position_of(e, &ev.position);
            if ((interest & KILN_COMBAT_MASK(KILN_COMBAT_DROPS)) && !ev.is_player && g_world_api)
                watch_corpse(e, ev.position, ev.attacker);
            if (interest & KILN_COMBAT_MASK(KILN_COMBAT_DIED)) events.push_back(ev);
        }
    }

    // RESPAWNED: a watched dead entity whose dead bit cleared (the death program clears it once Health >= 1 again).
    {
        std::vector<uint32_t> back, gone;
        {
            std::lock_guard lock(g_mu);
            for (auto& [e, since] : g_watch) {
                if (since == tick->step) continue;
                bool has_actor = false;
                const bool dead = actor_dead(w, e, &has_actor);
                if (!has_actor) gone.push_back(e);
                else if (!dead) back.push_back(e);
            }
            for (uint32_t e : gone) g_watch.erase(e);
            for (uint32_t e : back) g_watch.erase(e);
        }
        if (interest & KILN_COMBAT_MASK(KILN_COMBAT_RESPAWNED))
            for (uint32_t e : back) {
                KilnCombatEvent ev = blank(KILN_COMBAT_RESPAWNED);
                ev.id = g_next_id++;
                ev.target = ev.part = e;
                ev.is_player = is_player_id(e);
                ev.origin = KILN_ORIGIN_OTHER;
                int32_t cur = 0, max = 0;
                if (read_health(w, registry(), e, &cur, &max)) ev.health_after = cur, ev.health_max = max;
                position_of(e, &ev.position);
                events.push_back(ev);
            }
    }

    // REVIVED (since 0.2.0-dev.33.23): the RevivedPlayerEvents of the last step, one event per revived player and step
    // (two friends finishing in the same step: the first reviver). Only players: the event is the players' revive.
    if (!revived.empty() && (interest & KILN_COMBAT_MASK(KILN_COMBAT_REVIVED))) {
        std::vector<uint32_t> seen;
        for (const kc::RevivePair& r : revived) {
            if (!is_player_id(r.target) || std::find(seen.begin(), seen.end(), r.target) != seen.end()) continue;
            seen.push_back(r.target);
            KilnCombatEvent ev = blank(KILN_COMBAT_REVIVED);
            ev.id = g_next_id++;
            ev.target = ev.part = r.target;
            ev.attacker = ev.source = r.source != r.target ? r.source : 0;
            ev.is_player = 1;
            ev.origin = KILN_ORIGIN_OTHER;
            int32_t cur = 0, max = 0;
            if (read_health(w, registry(), r.target, &cur, &max)) ev.health_after = cur, ev.health_max = max;
            position_of(r.target, &ev.position);
            events.push_back(ev);
        }
    }

    // BLOCKED and PARRIED (since Kiln 1.0): what the two programs read in the last step. A hit that broke the guard is one
    // event with cause 1. The game sends no hit for a parry, so a parry is never both.
    if (interest & KILN_COMBAT_MASK(KILN_COMBAT_BLOCKED))
        for (const kc::BlockedHit& h : blocked) {
            KilnCombatEvent ev = kc::guard::blocked(blank(KILN_COMBAT_BLOCKED), h, kKilnImpactTag);
            ev.id = g_next_id++;
            events.push_back(ev);
        }
    if (interest & KILN_COMBAT_MASK(KILN_COMBAT_PARRIED))
        for (const kc::Parry& p : parried) {
            KilnCombatEvent ev = kc::guard::parried(blank(KILN_COMBAT_PARRIED), p);
            ev.id = g_next_id++;
            position_of(p.blocker, &ev.position);
            events.push_back(ev);
        }

    // DROPS: loot containers that appear near a corpse (live membership and positions every
    // 12 steps while a corpse is watched; the corpse itself counts once it has an Inventory: transform_to_loot).
    static uint64_t last_loot_gen = 0;
    const uint64_t loot_gen = g_loot_tracker_gen.load(std::memory_order_acquire);
    if (loot_gen != last_loot_gen) {
        g_loot_tracker.clear();
        last_loot_gen = loot_gen;
    }
    bool scan_now = false;
    bool drain_now = false;
    const bool want_drops = (interest & KILN_COMBAT_MASK(KILN_COMBAT_DROPS)) != 0;
    {
        std::lock_guard lock(g_mu);
        // Interest controls new watches and delivery. Existing watches keep their baseline, sightings and
        // consumed reports across listener gaps, including a hot reload, until the normal 30 s expiry.
        if (!g_corpses.empty()) {
            bool baseline = false;
            for (auto& [e, c] : g_corpses) baseline |= c.baseline;
            scan_now = baseline || tick->step % 12 == 0;
        } else {
            drain_now = tick->step % 12 == 0;
        }
    }
    if (scan_now) {
        scan_corpses(w, interest, events);
    } else if (drain_now && !want_drops) {
        if (g_loot_tracker.is_synced()) g_loot_tracker.clear();
    } else if (drain_now && g_loot_tracker.is_synced()) {
        LootPorts ports{w};
        g_loot_tracker.drain_idle(ports);
    }

    // Deliver. Every step, so the listener can change its interest.
    uint32_t next = interest;
    if (fn) {
        {
            std::lock_guard lock(g_interest_mu);
            g_widened = 0;  // what was added before this call is in the listener's own answer
        }
        if (!seh_call_listener(fn, events.data(), static_cast<uint32_t>(events.size()), g_listener_user.load(), &next)) {
            LOGE("the combat listener faulted; removed (held hits go back unchanged)");
            g_listener.store(nullptr);
            next = 0;
            for (auto& ev : events) ev.canceled = 0;
        } else {
            c_delivered.fetch_add(events.size());
        }
    }

    // A handler that wants drops only now (kiln#244: CreatureRef.Loot.Level set from an EntityDeathEvent handler turns
    // them on): the corpses of this step's deaths are watched too; the baseline scan is the next step's, before any
    // container of theirs appears (the death sequence runs first).
    if ((next & KILN_COMBAT_MASK(KILN_COMBAT_DROPS)) && !(interest & KILN_COMBAT_MASK(KILN_COMBAT_DROPS)) && g_world_api) {
        std::lock_guard lock(g_mu);
        for (const auto& ev : events)
            if (ev.kind == KILN_COMBAT_DIED && !ev.is_player && !g_corpses.count(ev.target))
                watch_corpse(ev.target, ev.position, ev.attacker);
    }

    // Canceled drops: destroy the container (kiln.spawn, tick thread).
    for (auto& ev : events)
        if (ev.kind == KILN_COMBAT_DROPS && ev.canceled && g_spawn_api && g_spawn_api->destroy(ev.part) == KILN_OK)
            c_drops_canceled.fetch_add(1);

    // Falls: the decision is applied by fall_damage_infliction in the next step (hk_fall_check).
    {
        std::lock_guard lock(g_mu);
        for (size_t i = 0; i < falls.size(); ++i) {
            const KilnCombatEvent& ev = events[fall_base + i];
            const FallHeld& f = falls[i];
            FallDecision d{false, f.pct, f.pct, kiln::play_clock.ms()};
            if (ev.canceled) {
                d.canceled = true;
                c_falls_canceled.fetch_add(1, std::memory_order_relaxed);
            } else if (ev.health_before >= 0 && ev.health_max > 0) {
                // the game's amount (its own rounding) unless a handler changed it; then floor(hp - max * pct) = hp - amount
                const double after = std::max(0.0, std::floor(static_cast<double>(ev.health_before) -
                                                              static_cast<double>(ev.health_max) * f.pct));
                const int32_t orig = ev.health_before - static_cast<int32_t>(after);
                if (ev.amount <= 0) {
                    d.canceled = true;
                    c_falls_canceled.fetch_add(1, std::memory_order_relaxed);
                } else if (ev.amount != orig) {
                    d.pct = static_cast<float>((static_cast<double>(ev.amount) - 0.5) / static_cast<double>(ev.health_max));
                    c_falls_modified.fetch_add(1, std::memory_order_relaxed);
                }
                if (!d.canceled && ev.health_before > 0 && ev.amount >= ev.health_before) g_dying[f.entity] = kiln::play_clock.ms() + 80;  // the fall is applied two steps on
            }
            // the decision replaces the held entry in the pending count
            if (!g_fall_decided.insert_or_assign(f.entity, d).second) g_fall_pending.fetch_sub(1, std::memory_order_relaxed);
        }
    }
    // Regeneration: add the (decided) points now; attribute heals: take back what a handler removed.
    for (size_t i = 0; i < regen.size(); ++i) {
        const KilnCombatEvent& ev = events[regen_base + i];
        if (ev.canceled) {
            c_regen_canceled.fetch_add(1, std::memory_order_relaxed);
            continue;
        }
        const int32_t amount = std::max(0, ev.amount);
        if (amount == 0) continue;
        auto* comp = static_cast<uint8_t*>(component(w, kHealthHash, regen[i].entity));
        int32_t cur = 0, max = 0;
        if (!comp || !read_health(w, registry(), regen[i].entity, &cur, &max)) continue;
        const int32_t add = std::min(amount, std::max(0, kc::health_delta(max, cur)));
        if (add > 0) add_health_noted(regen[i].entity, comp, add);
    }
    for (size_t i = 0; i < attr.size(); ++i) {
        const KilnCombatEvent& ev = events[attr_base + i];
        const int64_t given = int64_t{attr[i].after} - attr[i].before;
        const int32_t want = ev.canceled ? 0 : std::max(0, ev.amount);
        if (want == std::min<int64_t>(given, INT32_MAX)) continue;
        auto* comp = static_cast<uint8_t*>(component(w, kHealthHash, attr[i].entity));
        int32_t cur = 0, max = 0;
        if (!comp || !read_health(w, registry(), attr[i].entity, &cur, &max)) continue;
        const int32_t target = corrected_health(cur, max, want, given);
        if (target != cur && apply_health_target(attr[i].entity, comp, cur, target))
            c_attr_corrected.fetch_add(1, std::memory_order_relaxed);
    }

    kc::damage::clear_events();
    kc::damage::capture_events(kc::damaged::wants_damage_capture(next));
    // Apply HURT / HEAL decisions, then queue every held hit for this step's conclusion.
    std::lock_guard lock(g_mu);
    std::vector<bool> drop(held.size(), false);
    for (auto& g : groups) {
        if (g.repeat) {
            for (size_t m : g.members) drop[m] = true;
            continue;
        }
        if (g.ev < 0) continue;
        const KilnCombatEvent& ev = events[g.ev];
        const int32_t hc = get<int32_t>(held[g.leader].rec.b, H.health_change);
        if (ev.canceled) {
            for (size_t m : g.members) drop[m] = true;
            c_canceled.fetch_add(1);
            continue;
        }
        // what the hit's sound and sparks go by: a side the listener changed goes to every hit of the group, the others stay
        uint32_t was_a = 0, was_b = 0;
        read_materials(held[g.leader].rec.b, ML, &was_a, &was_b);
        for (size_t m : g.members) write_materials(held[m].rec.b, ML, was_a, was_b, ev.material_a, ev.material_b);
        const int32_t amount = std::max(0, ev.amount);
        if (amount == kc::hit_amount(hc)) continue;
        // Every hit of the group gets the decided amount, so whichever one the conclusion keeps applies it.
        const bool is_hurt = hc < 0 || (hc == 0 && g.was_hurt);
        for (size_t m : g.members) at<int32_t>(held[m].rec.b, H.health_change) = is_hurt ? -amount : amount;
        c_modified.fetch_add(1);
    }
    // Knockback decisions (after the hit's own): strength, reaction and direction on every hit of the group.
    for (auto& g : groups) {
        if (g.kb < 0 || drop[g.leader]) continue;
        const KilnCombatEvent& kb = events[g.kb];
        const uint8_t* r = held[g.leader].rec.b;
        const uint8_t pb = kb.canceled ? 0 : kb.push_back;
        const uint16_t reaction = kb.canceled ? 0 : kb.reaction;
        float dir[3] = {static_cast<float>(kb.direction.x), static_cast<float>(kb.direction.y), static_cast<float>(kb.direction.z)};
        const double len = std::sqrt(static_cast<double>(dir[0]) * dir[0] + static_cast<double>(dir[1]) * dir[1] +
                                     static_cast<double>(dir[2]) * dir[2]);
        const float* old_dir = reinterpret_cast<const float*>(r + HitOffsets::direction);
        const bool dir_changed = std::isfinite(len) && len > 1e-6 &&
                                 (dir[0] != old_dir[0] || dir[1] != old_dir[1] || dir[2] != old_dir[2]);
        if (dir_changed) for (float& d : dir) d = static_cast<float>(d / len);
        if (pb == get<uint8_t>(r, HitOffsets::push_back) && reaction == get<uint16_t>(r, HitOffsets::reaction) && !dir_changed)
            continue;
        for (size_t m : g.members) {
            at<uint8_t>(held[m].rec.b, HitOffsets::push_back) = pb;
            at<uint16_t>(held[m].rec.b, HitOffsets::reaction) = reaction;
            if (dir_changed) std::memcpy(held[m].rec.b + HitOffsets::direction, dir, sizeof dir);
        }
        c_kb_modified.fetch_add(1, std::memory_order_relaxed);
    }
    // Release each group's leader first so equalized hook overrides keep the leader's hit shape, flags, and reaction
    // in both impact_hit_conclusion (jge keep) and stage_active (>).
    for (const auto& g : groups) {
        auto emit_one = [&](size_t idx) {
            if (drop[idx]) {
                if (held[idx].request) {
                    auto s = g_req_state.find(held[idx].request);
                    if (s != g_req_state.end()) s->second.st.state = KILN_HIT_DROPPED, s->second.step_done = tick->step;
                }
                return;
            }
            g_release.push_back(held[idx]);
        };
        emit_one(g.leader);
        for (size_t m : g.members) {
            if (m != g.leader) emit_one(m);
        }
    }
    settle_release();
    uint32_t old;
    bool hold, hold_changed;
    {
        std::lock_guard lock(g_interest_mu);
        if (g_listener.load()) next |= g_widened;  // a handler added while the listener ran
        old = g_interest.exchange(next);
        hold = (next & (KILN_COMBAT_MASK(KILN_COMBAT_HURT) | KILN_COMBAT_MASK(KILN_COMBAT_HEAL) |
                        KILN_COMBAT_MASK(KILN_COMBAT_KNOCKBACK))) != 0 &&
               g_hits_ok && g_listener.load();
        hold_changed = g_holding.exchange(hold) != hold;
    }
    if (hold_changed)
        LOGI("%s entity hits for the listener (interest 0x%x)", hold ? "holding" : "no longer holding", next);
    else if (old != next)
        LOGI("listener interest 0x%x", next);
    sync_mid_hooks(false, true);
}

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) { on_pre_impl(tick); }

// ============================================================================ attributes (v2) ====================
// Five core pairs and optional Shroud time, by the game's attribute id. The ids, the slot order and the
// clamp are read from the game's attribute resource (AttributeContainerResource) at the first server world, laid out as
// kiln.types reflects the types, and every id is checked against the registry's own lookup (docs/re/combat.md
// "Attributes"). The optional group also requires a known formula and the server window clock.

const KilnTypesApi* g_types_api = nullptr;
const KilnAssetsApi* g_assets_api = nullptr;
KilnResult t_set_health(KilnEntity e, int32_t value, int32_t* applied);  // below

struct AttrPair {
    attr::Pair p;
    uint32_t comp_hash = 0;  // FNV-1a of keen::ecs::<root>
    uint32_t comp_size = 0;
};
std::vector<AttrPair> g_attr_pairs;  // written once on the tick thread (state 1), then read-only
const AttrPair* g_shroud = nullptr;  // optional pair in the published, immutable g_attr_pairs
struct ShroudEnv {
    uint8_t fog_none, fog_temp, fog_dangerous, fog_death;
    unsigned flag_dead, flag_spawning, flag_in_fog, flag_in_safe, flag_underwater;
};
ShroudEnv g_shroud_env;  // reflected keen::FogType and keen::actor::StateFlag values (before state 1)
const KilnPlayerStateApi* g_shroud_players = nullptr;
const KilnWindowClockApiV1* g_shroud_clock = nullptr;
// kiln.attributes (since 0.2.0-dev.32.37): every group of the resource, for reads of any attribute by id. Written with
// g_attr_pairs (before state 1), then read-only.
struct AttrGroupInfo {
    uint32_t root = 0;       // the group's root id (the component's rootId)
    uint32_t comp_hash = 0;  // FNV-1a of keen::ecs::<root name>
    uint8_t type = 0xFF;     // KILN_ATTRIBUTE_*
    uint16_t count = 0;      // attributes in the group
};
std::vector<AttrGroupInfo> g_attr_groups;
// id -> (g_attr_groups index, slot), sorted by id: a read's lookup without a call into the game (written with g_attr_groups,
// then read-only). Only the entries the game's AttrFind agreed with at resolve; an id not in it falls back to AttrFind.
std::vector<attr::IndexEntry> g_attr_index;
std::atomic<uint32_t> g_attr_group_count{0}, g_attr_count{0};
std::atomic<int> g_attr_state{0};     // 0 not resolved yet, 1 ready, 2 failed (logged)
int g_attr_tries = 0;
uint64_t g_attr_next_step = 0;

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }
std::string ss(KilnStr s) { return std::string(s.ptr ? s.ptr : "", s.ptr ? s.len : 0); }

// The reflected layout of the types the parser reads. false (with `why`) when a type is missing or not the shape the
// parser handles; the parser then stays off instead of misreading the resource.
bool reflect_layout(attr::Layout* L, uint32_t* container_type, std::string* why) {
    const KilnTypesApi* T = g_types_api;
    auto info = [&](const KilnType* t, KilnTypeInfo* i) {
        *i = KilnTypeInfo{};
        i->size = sizeof *i;
        return t && T->type_info(t, i) == KILN_OK;
    };
    auto field = [&](const KilnType* t, const char* name, KilnTypeField* f) {
        KilnTypeInfo i;
        if (!info(t, &i)) return false;
        for (uint32_t k = 0; k < i.field_count; ++k)
            if (T->type_field(t, k, f) == KILN_OK && ss(f->name) == name) return true;
        return false;
    };
    // `name` of struct `t` must be a BlobArray (kind) of a type of `elem_size` bytes (0: any); returns its element.
    auto blob_array = [&](const KilnType* t, const char* name, uint32_t* offset, const KilnType** elem, KilnTypeInfo* elem_info) {
        KilnTypeField f;
        KilnTypeInfo fi;
        if (!field(t, name, &f) || !info(f.type, &fi) || fi.kind != KILN_TYPE_BLOB_ARRAY || fi.type_size != 8 || !fi.inner) {
            *why = std::string(name) + " is not a BlobArray";
            return false;
        }
        *offset = static_cast<uint32_t>(f.offset);
        *elem = fi.inner;
        return info(fi.inner, elem_info);
    };
    KilnTypeInfo ci, ei, ii, ni, si, ai;
    const KilnType* container = T->type_by_name(ks("keen::AttributeContainerResource"));
    const KilnType *group = nullptr, *idt = nullptr, *namet = nullptr, *st = nullptr, *cmd = nullptr;
    if (!info(container, &ci)) return *why = "keen::AttributeContainerResource is not in the type table", false;
    *container_type = ci.hash;
    if (!blob_array(container, "attributes", &L->container_attrs, &group, &ei)) return false;
    L->elem_size = ei.type_size;
    KilnTypeField tf;
    if (!field(group, "type", &tf)) return *why = "BaseAttributeResource has no type field", false;
    L->off_type = static_cast<uint32_t>(tf.offset);
    if (!blob_array(group, "ids", &L->off_ids, &idt, &ii) || !blob_array(group, "debugNames", &L->off_names, &namet, &ni) ||
        !blob_array(group, "structure", &L->off_structure, &st, &si))
        return false;
    L->id_size = ii.type_size;
    L->name_size = ni.type_size;
    L->st_size = si.type_size;
    // keen::string is a typedef of keen::BlobString
    KilnTypeInfo bs = ni;
    for (int depth = 0; depth < 4 && bs.kind == KILN_TYPE_TYPEDEF && bs.inner; ++depth)
        if (!info(bs.inner, &bs)) break;
    if (bs.kind != KILN_TYPE_BLOB_STRING || bs.type_size != L->name_size) return *why = "debugNames holds no BlobStrings", false;
    if (L->id_size != 4) return *why = "attribute ids are not 4 bytes", false;
    if (!blob_array(st, "calculation", &L->st_calc, &cmd, &ai) || ai.type_size != 4) return *why = "AttributeStructure.calculation is not a BlobArray of 4-byte commands", false;
    L->cmd_size = ai.type_size;
    const KilnType* ops = T->type_by_name(ks("keen::AttributeOps"));
    KilnTypeInfo oi;
    if (!info(ops, &oi) || oi.kind != KILN_TYPE_ENUM) return *why = "keen::AttributeOps is not in the type table", false;
    bool has_load = false, has_clamp = false, has_loadref = false, has_add = false, has_scale = false;
    bool has_push = false, has_sub = false, has_max = false;
    for (uint32_t k = 0; k < oi.field_count; ++k) {
        KilnStr n{};
        int64_t v = 0;
        if (T->type_enum(ops, k, &n, &v) != KILN_OK || v < 0 || v > 0xFFFF) continue;
        const auto name = ss(n);
        const auto u = static_cast<uint32_t>(v);
        if (name == "Load") L->op_load = u, has_load = true;
        if (name == "Clamp") L->op_clamp = u, has_clamp = true;
        // the maximum's modifier (max health, since 0.2.0-dev.32.11): its formula's ops; missing ones turn only that off
        if (name == "LoadRef") L->op_loadref = u, has_loadref = true;
        if (name == "Add") L->op_add = u, has_add = true;
        if (name == "ScaleToNewMax") L->op_scale = u, has_scale = true;
        // Shroud time: FogResistance_Max formula ops; missing ones turn only Shroud time off
        if (name == "Push") L->op_push = u, has_push = true;
        if (name == "Substract") L->op_sub = u, has_sub = true;
        if (name == "Max") L->op_max = u, has_max = true;
    }
    L->max_ops_known = has_loadref && has_add && has_scale;
    L->shroud_ops_known = has_push && has_add && has_sub && has_max;
    if (!has_load || !has_clamp) return *why = "keen::AttributeOps has no Load / Clamp", false;
    return true;
}

// Checks the component type of a pair in kiln.types: a struct that derives from keen::ecs::AttributeComponent and holds
// the pair's slots.
bool check_component(AttrPair* ap, std::string* why) {
    const KilnTypesApi* T = g_types_api;
    const std::string name = "keen::ecs::" + ap->p.root;
    const KilnType* t = T->type_by_name(ks(name.c_str()));
    KilnTypeInfo i{};
    i.size = sizeof i;
    if (!t || T->type_info(t, &i) != KILN_OK || i.kind != KILN_TYPE_STRUCT || ss(i.qualified_name) != name)
        return *why = name + " is not a component type", false;
    if (i.type_size < static_cast<size_t>(E.attr_min) + sizeof(int32_t) * ap->p.attrs.size())
        return *why = name + " is too small for its attributes", false;
    bool derived = false;
    int depth = 0;
    for (const KilnType* b = i.inner; b && !derived && depth < 16; ++depth) {  // a bounded walk: reflection is data
        KilnTypeInfo bi{};
        bi.size = sizeof bi;
        if (T->type_info(b, &bi) != KILN_OK) break;
        if (depth == 0 && ap->p.kind == shroud::kind && ss(bi.qualified_name) != "keen::ecs::SInt32Attribute")
            return *why = name + " does not store signed attributes", false;
        derived = ss(bi.qualified_name) == "keen::ecs::AttributeComponent";
        b = bi.inner == b ? nullptr : bi.inner;
    }
    if (!derived) return *why = name + " is not an AttributeComponent", false;
    ap->comp_hash = i.hash;
    ap->comp_size = i.type_size;
    return true;
}

void resolve_max_health(const std::vector<AttrPair>& pairs, const attr::Layout& L);  // max health section below
bool mh_in_program();

bool feat(const char* name);
bool cst(const char* name, int64_t* out);
bool shroud_mapping(uint32_t id, uint32_t root, size_t index) {
    uint32_t actual = 0;
    uint16_t slot = 0;
    return attr_lookup(registry(), id, &actual, &slot) && actual == root && slot == index;
}

bool resolve_shroud_pair(const std::vector<attr::Group>& all, const attr::Layout& layout, AttrPair* out) {
    // A regular pair needs a world-safe tick window, independent of the checked helper's fog and player readers.
    const auto* clock = static_cast<const KilnWindowClockApiV1*>(g_api->service(ks(KILN_WINDOW_CLOCK_SERVICE), KILN_WINDOW_CLOCK_VERSION));
    if (!clock || clock->header.size < sizeof(*clock) || !clock->get || !g_api->server_world || E.attr_min <= 0) return false;
    auto component_ok = [&](const attr::Pair& p) {
        std::string why;
        uint64_t offset = 0;
        uint32_t size = 0;
        constexpr auto name = "keen::ecs::FogResistance";
        out->p = p;
        return check_component(out, &why) && out->comp_hash == attr::fnv1a(name) &&
               kiln::game_enum::field(g_types_api, name, "dataStorage", &offset, &size) &&
               offset == static_cast<uint64_t>(E.attr_min) && size == p.attrs.size() * sizeof(int32_t) &&
               out->comp_size == offset + size;
    };
    if (!shroud::qualify(all, layout, &out->p, shroud_mapping, component_ok)) return false;
    g_shroud_clock = clock;
    return true;
}

bool resolve_shroud_restore() {
    // Check that the drain program and our Actor reader address the same state word. A plain tick-thread check
    // would also allow sim jobs and Pre, before the game's own expiry check for this step.
    int64_t fog_state = -1;
    if (!feat("tick.wait_jobs") || !feat("rules.shroud") || !cst("rules/fog.state", &fog_state) ||
        fog_state < 0 || E.actor_state != fog_state || E.actor_flags < 0 || !g_env_fog) return false;
    auto read_u8_enum = [](const char* type, const char* name, uint8_t* out) {
        const int64_t v = kiln::game_enum::value(g_types_api, type, name);
        if (v < 0 || v >= 0xff) return false;
        *out = static_cast<uint8_t>(v);
        return true;
    };
    auto read_bit = [](const char* type, const char* name, unsigned* out) {
        const int64_t v = kiln::game_enum::value(g_types_api, type, name);
        if (v < 0 || v >= 64) return false;
        *out = static_cast<unsigned>(v);
        return true;
    };
    ShroudEnv env{};
    constexpr auto fog = "keen::FogType", state = "keen::actor::StateFlag";
    if (!read_u8_enum(fog, "None", &env.fog_none) || !read_u8_enum(fog, "NoneTemporary", &env.fog_temp) ||
        !read_u8_enum(fog, "Dangerous", &env.fog_dangerous) || !read_u8_enum(fog, "Death", &env.fog_death))
        return false;
    if (!shroud::distinct(std::array{env.fog_none, env.fog_temp, env.fog_dangerous, env.fog_death})) return false;
    if (!read_bit(state, "Dead", &env.flag_dead) || !read_bit(state, "Spawning", &env.flag_spawning) ||
        !read_bit(state, "InFog", &env.flag_in_fog) || !read_bit(state, "InSaveZone", &env.flag_in_safe) ||
        !read_bit(state, "UnderWater", &env.flag_underwater))
        return false;
    if (!shroud::distinct(std::array{env.flag_dead, env.flag_spawning, env.flag_in_fog, env.flag_in_safe, env.flag_underwater}))
        return false;
    const auto* players = static_cast<const KilnPlayerStateApi*>(g_api->service(ks(KILN_PLAYERSTATE_SERVICE), KILN_PLAYERSTATE_VERSION));
    if (!players || players->header.size < offsetof(KilnPlayerStateApi, input_session) + sizeof(void*) ||
        !players->input_fields || !players->input_session) return false;
    g_shroud_env = env;
    g_shroud_players = players;
    return true;
}

bool resolve_attributes(std::string* why) {
    if (!g_types_api || !g_assets_api) return *why = "kiln.types or kiln.assets is not available", false;
    if (!g_health_ok || !registry()) return *why = "no attribute registry (health access is off)", false;
    attr::Layout L;
    uint32_t container_type = 0;
    if (!reflect_layout(&L, &container_type, why)) return false;
    KilnAssetKey keys[8];
    size_t nkeys = 0;
    if (g_assets_api->resource_list(container_type, keys, 8, &nkeys) != KILN_OK || nkeys == 0)
        return *why = "no keen::AttributeContainerResource resource", false;
    std::vector<AttrPair> pairs;
    std::vector<attr::Group> all;  // the resource with the most groups: every attribute (kiln.attributes)
    bool skipped_fog = false;
    std::string last_why = "the resource holds no attribute groups";
    for (size_t k = 0; k < std::min<size_t>(nkeys, 8) && pairs.size() < std::size(attr::kKinds); ++k) {
        size_t need = 0;
        g_assets_api->resource_read(&keys[k], nullptr, 0, &need);
        if (!need || need > (8u << 20)) continue;
        std::vector<uint8_t> bytes(need);
        if (g_assets_api->resource_read(&keys[k], bytes.data(), bytes.size(), &need) != KILN_OK || need != bytes.size()) continue;
        std::vector<attr::Group> groups;
        bool skipped = false;
        if (!attr::parse_container(bytes.data(), bytes.size(), L, &groups, &last_why, &skipped)) continue;
        skipped_fog |= skipped;
        if (groups.size() > all.size()) all = groups;
        for (const attr::KindSpec& spec : attr::kKinds) {
            if (std::any_of(pairs.begin(), pairs.end(), [&](const AttrPair& a) { return a.p.kind == spec.kind; })) continue;
            AttrPair ap;
            if (attr::resolve_pair(groups, spec, L, &ap.p, &last_why)) pairs.push_back(std::move(ap));
        }
    }
    for (const attr::KindSpec& spec : attr::kKinds)
        if (std::none_of(pairs.begin(), pairs.end(), [&](const AttrPair& a) { return a.p.kind == spec.kind; }))
            return *why = last_why + " (" + spec.root + ")", false;
    // The registry's own lookup must agree with the resource for every id (group root and slot), and the component
    // type must exist.
    for (AttrPair& ap : pairs) {
        for (size_t i = 0; i < ap.p.attrs.size(); ++i) {
            uint32_t root = 0;
            uint16_t slot = 0;
            if (!attr_lookup(registry(), ap.p.attrs[i].id, &root, &slot) || root != ap.p.root_id || slot != i)
                return *why = ap.p.attrs[i].name + ": the registry does not map its id to slot " + std::to_string(i) + " of " + ap.p.root, false;
        }
        if (!check_component(&ap, why)) return false;
    }
    std::sort(pairs.begin(), pairs.end(), [](const AttrPair& a, const AttrPair& b) { return a.p.kind < b.p.kind; });
    for (const AttrPair& ap : pairs) {
        char min[16] = "none";
        if (ap.p.min_id) std::snprintf(min, sizeof min, "0x%08X", ap.p.min_id);
        LOGI("attributes: %s: component keen::ecs::%s (0x%08X), current 0x%08X, min %s, max 0x%08X, %zu slots, the game's formula %s",
             ap.p.root.c_str(), ap.p.root.c_str(), ap.comp_hash, ap.p.cur_id, min, ap.p.max_id, ap.p.attrs.size(),
             ap.p.game_clamp ? "clamps current to [min, max]" : "does NOT clamp (Kiln clamps)");
        if (ap.p.kind == KILN_ATTR_HEALTH && (ap.p.cur_id != kAttrHealth || ap.p.max_id != kAttrHealthMax))
            LOGW("attributes: the resolved Health ids differ from the constants Kiln was built with (0x%08X / 0x%08X)", kAttrHealth,
                 kAttrHealthMax);
    }
    resolve_max_health(pairs, L);
    AttrPair shroud_ap;
    if (nkeys == 1 && !skipped_fog && resolve_shroud_pair(all, L, &shroud_ap)) {
        LOGI("attributes: %s: component keen::ecs::%s (0x%08X), current 0x%08X, min 0x%08X, max 0x%08X, %zu slots, effective max formula qualified",
             shroud_ap.p.root.c_str(), shroud_ap.p.root.c_str(), shroud_ap.comp_hash, shroud_ap.p.cur_id,
             shroud_ap.p.min_id, shroud_ap.p.max_id, shroud_ap.p.attrs.size());
        pairs.push_back(std::move(shroud_ap));
        if (!resolve_shroud_restore())
            LOGI("attributes: checked Shroud time restore unavailable (fog, clock or player session prerequisites); regular ShroudTime pair stays on");
        else
            LOGI("attributes: checked Shroud time restore resolved (server Post, live player session)");
    } else {
        LOGI("attributes: Shroud time pair and checked restore unavailable (resource, registry, component or clock did not qualify)");
    }
    g_attr_pairs = std::move(pairs);
    g_shroud = g_attr_pairs.back().p.kind == shroud::kind ? &g_attr_pairs.back() : nullptr;
    // kiln.attributes: every group, by root; the component is keen::ecs::<root> (the game names each after its first attribute)
    std::vector<AttrGroupInfo> infos;
    std::vector<attr::Group> placed;  // the groups of `infos`, in its order (the index's group numbers)
    uint32_t count = 0;
    for (const attr::Group& g : all) {
        if (g.attrs.empty()) continue;
        placed.push_back(g);
        AttrGroupInfo gi;
        gi.root = g.root();
        gi.comp_hash = attr::fnv1a("keen::ecs::" + g.root_name());
        gi.type = attr::value_type(g.type);
        gi.count = static_cast<uint16_t>(g.attrs.size());
        if (gi.type == 0xFF) LOGW("attributes: group %s has a value type Kiln does not know (0x%08X): read as signed integers", g.root_name().c_str(), g.type);
        count += gi.count;
        infos.push_back(gi);
    }
    // the index, checked once against the game's registry (AttrFind): what a read then uses without calling the game
    std::vector<attr::IndexEntry> index;
    uint32_t disagree = 0;
    for (const attr::IndexEntry& e : attr::build_index(placed)) {
        uint32_t root = 0;
        uint16_t slot = 0;
        if (!attr_lookup(registry(), e.id, &root, &slot)) continue;  // AttrFind does not know it: reads answer INVALID_ARGUMENT
        if (root == infos[e.group].root && slot == e.slot) index.push_back(e);
        else ++disagree;  // the registry places it elsewhere: reads ask AttrFind each time (and log nothing per read)
    }
    if (disagree) LOGW("attributes: the game's registry places %u attributes elsewhere than its resource: those read through AttrFind", disagree);
    g_attr_groups = std::move(infos);
    g_attr_index = std::move(index);
    g_attr_group_count.store(static_cast<uint32_t>(g_attr_groups.size()), std::memory_order_relaxed);
    g_attr_count.store(count, std::memory_order_relaxed);
    LOGI("attributes: kiln.attributes reads %u attributes in %zu groups by id (%zu indexed)", count, g_attr_groups.size(), g_attr_index.size());
    return true;
}

// Once the first server world runs (and again, a few times, if it failed); tick thread.
void resolve_attributes_if_due(uint64_t step) {
    if (g_attr_state.load(std::memory_order_acquire) != 0 || g_attr_tries >= 3 || step < g_attr_next_step) return;
    ++g_attr_tries;
    g_attr_next_step = step + 250;
    std::string why;
    if (resolve_attributes(&why)) {
        g_attr_state.store(1, std::memory_order_release);
        LOGI("attributes: on (%zu pairs resolved from the game's attribute resource)", g_attr_pairs.size());
    } else if (g_attr_tries >= 3) {
        g_attr_state.store(2, std::memory_order_release);
        LOGW("attributes: off: %s", why.c_str());
    } else {
        LOGI("attributes: not resolved yet (%s), trying again", why.c_str());
    }
}

// Where an attribute id lives: its pair and its slot.
const AttrPair* attr_pair_of(uint32_t id, int* slot) {
    for (const AttrPair& ap : g_attr_pairs)
        for (size_t i = 0; i < ap.p.attrs.size(); ++i)
            if (ap.p.attrs[i].id == id) return *slot = static_cast<int>(i), &ap;
    return nullptr;
}

struct AttrLoaded {
    uint8_t* comp = nullptr;
    int32_t* values = nullptr;
    uint8_t count = 0;
};
bool attr_load(uint32_t entity, const AttrPair& ap, AttrLoaded* out) {
    uint64_t size = 0;
    auto* comp = static_cast<uint8_t*>(component(world(), ap.comp_hash, entity, &size));
    if (!comp) return false;
    out->comp = comp;
    return attr_values(comp, size, ap.p.root_id, &out->values, &out->count) && out->count > ap.p.cur_slot &&
           out->count > ap.p.max_slot && (ap.p.min_slot < 0 || out->count > ap.p.min_slot);
}
bool attr_slot(const AttrLoaded& l, int slot, int32_t* v) { return slot >= 0 && slot < l.count && read_i32(l.values + slot, v); }

uint8_t shroud_fog(uint8_t raw) {
    if (raw == g_shroud_env.fog_none) return shroud::FogNone;
    if (raw == g_shroud_env.fog_temp) return shroud::FogTemp;
    if (raw == g_shroud_env.fog_dangerous) return shroud::FogDangerous;
    if (raw == g_shroud_env.fog_death) return shroud::FogDeath;
    return shroud::FogUnknown;
}

uint8_t KILN_CALL t_shroud_time_available() {
    return g_attr_state.load(std::memory_order_acquire) == 1 && g_shroud && g_shroud_players && g_shroud_clock &&
           g_shroud_players->input_fields() && world() && registry();
}

bool shroud_load(KilnEntity entity, AttrLoaded* loaded) {
    uint64_t bytes = 0;
    auto* p = static_cast<uint8_t*>(component(world(), g_shroud->comp_hash, entity, &bytes));
    if (!p || E.attr_min < 0 || bytes != g_shroud->comp_size ||
        !attr_values(p, bytes, g_shroud->p.root_id, &loaded->values, &loaded->count) ||
        loaded->count != 6 || reinterpret_cast<uint8_t*>(loaded->values) != p + E.attr_min) return false;
    loaded->comp = p;
    return true;
}

bool shroud_read_slots(const AttrLoaded& l, std::array<int32_t, 6>* slots) {
    for (size_t i = 0; i < slots->size(); ++i)
        if (!shroud_mapping(g_shroud->p.attrs[i].id, g_shroud->p.root_id, i) ||
            !attr_slot(l, static_cast<int>(i), &(*slots)[i]))
            return false;
    return true;
}

KilnResult KILN_CALL t_restore_shroud_time_by(KilnOwner owner, const KilnPlayerInputSession* session, int32_t seconds,
                                              uint32_t areas, KilnShroudTimeGain* out) {
    if (!out || !session || (out->size && out->size < sizeof *out)) return KILN_ERR_INVALID_ARGUMENT;
    const auto expected = *session;
    *out = {};
    out->size = sizeof *out;
    if (!t_shroud_time_available()) return KILN_OK;
    KilnWindowStateV1 state{};
    if (!on_tick() || mh_in_program() || g_shroud_clock->get(&state) != KILN_OK || !shroud::post(state, GetCurrentThreadId()) ||
        g_api->server_world() != world()) {
        out->outcome = KILN_SHROUD_WRONG_PHASE;
        return KILN_OK;
    }
    if (owner && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    const auto e = expected.entity;
    AttrLoaded loaded;
    auto read = [&](shroud::State& s) -> uint32_t {
        KilnPlayerInputSession actual{};
        const auto session_rc = g_shroud_players->input_session(e, &actual);
        if (session_rc != KILN_OK && session_rc != KILN_ERR_NOT_FOUND) return KILN_SHROUD_UNAVAILABLE;
        if (session_rc == KILN_ERR_NOT_FOUND || !shroud::same(expected, actual)) return KILN_SHROUD_SESSION_CHANGED;
        ActorStates actor;
        bool found = false;
        int32_t health = 0, max = 0;
        if (!actor_states(world(), e, &actor, &found) || !found || !actor.layer_known ||
            !read_health(world(), registry(), e, &health, &max))
            return KILN_SHROUD_UNAVAILABLE;
        const auto flag = [&](unsigned bit) { return state_has(actor, actor.state, bit); };
        s.alive = health > 0 && !flag(g_shroud_env.flag_dead) && !flag(g_shroud_env.flag_spawning);
        s.underwater = flag(g_shroud_env.flag_underwater);
        s.safe = flag(g_shroud_env.flag_in_safe);
        s.in_fog = flag(g_shroud_env.flag_in_fog);
        uint64_t bytes = 0;
        const auto* sensor = static_cast<const uint8_t*>(component(world(), fnv1a("keen::ecs::EnvironmentSensor"), e, &bytes));
        uint8_t raw_fog = 0xff;
        if (!sensor || bytes != g_env_fog_size || !read_u8(sensor + g_env_fog_at, &raw_fog)) return KILN_SHROUD_UNKNOWN_FOG;
        s.fog = shroud_fog(raw_fog);
        const auto* original = loaded.comp;
        if (!shroud_load(e, &loaded) || (original && original != loaded.comp) || !shroud_read_slots(loaded, &s.slots))
            return KILN_SHROUD_UNAVAILABLE;
        return KILN_SHROUD_APPLIED;  // the reading succeeded
    };
    *out = shroud::restore(seconds, areas, read, [&](int32_t amount) {
        return attr_add_id(registry(), loaded.comp, amount, g_shroud->p.cur_id);
    });
    kc::gatebind::note_shroud(owner, e, *out);
    return KILN_OK;
}

bool attr_fill(const AttrPair& ap, const AttrLoaded& l, uint32_t id, int slot, KilnAttributeValue* out) {
    KilnAttributeValue tmp{};
    tmp.size = out->size;
    tmp.id = id;
    tmp.kind = ap.p.kind;
    tmp.current_id = ap.p.cur_id;
    tmp.max_id = ap.p.max_id;
    tmp.is_current = id == ap.p.cur_id;
    if (!attr_slot(l, slot, &tmp.value) || !attr_slot(l, ap.p.cur_slot, &tmp.current)) return false;
    if (ap.p.max_slot >= 0) {
        if (!attr_slot(l, ap.p.max_slot, &tmp.max)) return false;
        tmp.has_max = 1;
    }
    if (ap.p.min_slot >= 0) {
        if (!attr_slot(l, ap.p.min_slot, &tmp.min)) return false;
        tmp.has_min = 1;
    }
    *out = tmp;
    return true;
}

// Return the same six-slot observation that passed the formula and registry checks. Never reread a subset.
void shroud_fill(const attr::Pair& p, int slot, const std::array<int32_t, 6>& slots, KilnAttributeValue* out) {
    if (!out) return;
    const uint32_t size = out->size;
    *out = {};
    out->size = size;
    out->id = p.attrs[slot].id;
    out->kind = p.kind;
    out->current_id = p.cur_id;
    out->max_id = p.max_id;
    out->is_current = slot == p.cur_slot;
    out->value = slots[slot];
    out->current = slots[p.cur_slot];
    out->min = slots[p.min_slot];
    out->max = slots[p.max_slot];
    out->has_min = out->has_max = 1;
}

KilnResult shroud_window() {
    KilnWindowStateV1 state{};
    if (!g_shroud || !g_shroud_clock || g_shroud_clock->get(&state) != KILN_OK || state.size < sizeof state ||
        g_api->server_world() != world()) return KILN_ERR_UNAVAILABLE;
    if (mh_in_program() || !kiln_window_world_safe(&state, GetCurrentThreadId()) ||
        (state.phase != KILN_WINDOW_PRE && state.phase != KILN_WINDOW_POST)) return KILN_ERR_WRONG_THREAD;
    return KILN_OK;
}

// Common start of the four functions: availability, thread, the id's pair.
KilnResult attr_enter(uint32_t id, bool write, const AttrPair** ap, int* slot) {
    if (!g_health_ok || !world() || !registry()) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (g_attr_state.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
    *ap = attr_pair_of(id, slot);
    if (!*ap) return KILN_ERR_INVALID_ARGUMENT;
    if (write && id != (*ap)->p.cur_id) return KILN_ERR_INVALID_ARGUMENT;
    return (*ap)->p.kind == shroud::kind ? shroud_window() : KILN_OK;
}

KilnResult t_attribute_ids(uint32_t kind, KilnAttributeIds* out) {
    if (!out || out->size < sizeof(KilnAttributeIds)) return KILN_ERR_INVALID_ARGUMENT;
    if (g_attr_state.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
    for (const AttrPair& ap : g_attr_pairs) {
        if (ap.p.kind != kind) continue;
        const uint32_t size = out->size;
        *out = KilnAttributeIds{};
        out->size = size;
        out->kind = kind;
        out->current_id = ap.p.cur_id;
        out->min_id = ap.p.min_id;
        out->max_id = ap.p.max_id;
        out->component = ap.comp_hash;
        out->game_clamp = ap.p.game_clamp;
        return KILN_OK;
    }
    if (kind == KILN_ATTR_SHROUD_TIME) return KILN_ERR_UNAVAILABLE;
    return KILN_ERR_INVALID_ARGUMENT;
}

KilnResult t_attribute_get(KilnEntity e, uint32_t id, KilnAttributeValue* out) {
    if (!out || out->size < sizeof(KilnAttributeValue)) return KILN_ERR_INVALID_ARGUMENT;
    const AttrPair* ap = nullptr;
    int slot = 0;
    if (KilnResult rc = attr_enter(id, false, &ap, &slot); rc != KILN_OK) return rc;
    AttrLoaded l;
    if (ap->p.kind == KILN_ATTR_SHROUD_TIME) {
        if (!shroud_load(e, &l)) return KILN_ERR_NOT_FOUND;
        std::array<int32_t, 6> slots{};
        if (!shroud_read_slots(l, &slots) || !shroud::slots_valid(slots)) return KILN_ERR_UNAVAILABLE;
        shroud_fill(ap->p, slot, slots, out);
        return KILN_OK;
    }
    if (!attr_load(e, *ap, &l)) return KILN_ERR_NOT_FOUND;
    return attr_fill(*ap, l, id, slot, out) ? KILN_OK : KILN_ERR_INTERNAL;
}

// Sets the pair's current value to `want` (already clamped). Health goes through set_health (god mode, dying list).
KilnResult attr_write(KilnEntity e, const AttrPair& ap, AttrLoaded& l, int64_t want, int32_t cur) {
    int32_t min = 0, max = 0;
    const bool has_max = ap.p.max_slot >= 0;
    if (has_max && !attr_slot(l, ap.p.max_slot, &max)) return KILN_ERR_INTERNAL;
    if (ap.p.min_slot >= 0 && !attr_slot(l, ap.p.min_slot, &min)) return KILN_ERR_INTERNAL;
    if (has_max) want = std::min<int64_t>(std::max<int64_t>(want, min), std::max(max, min));
    else want = std::max<int64_t>(want, min);
    want = std::min<int64_t>(want, INT32_MAX);
    if (ap.p.kind == KILN_ATTR_HEALTH) {
        int32_t applied = 0;
        return t_set_health(e, static_cast<int32_t>(want), &applied);
    }
    // want and cur are both s32, so want - cur can need 33 bits (an extreme current value): then a second add from the
    // value the first one left (the game's formula may have clamped it).
    const NotedWrite note(ap.p.kind == KILN_ATTR_STAMINA || ap.p.kind == KILN_ATTR_MANA ? ap.p.kind : 0u, e, ap.comp_hash);
    for (int pass = 0; pass < 2 && want != cur; ++pass) {
        const int64_t step = std::clamp<int64_t>(want - cur, INT32_MIN, INT32_MAX);
        if (!attr_add_id(registry(), l.comp, static_cast<int32_t>(step), ap.p.cur_id)) return KILN_ERR_INTERNAL;
        if (step == want - cur) break;  // the usual case: one add
        if (!attr_slot(l, ap.p.cur_slot, &cur)) return KILN_ERR_INTERNAL;
    }
    note.done();
    return KILN_OK;
}

// Only INTERNAL can follow an attempted Shroud write. Every other error is a no-write refusal.
KilnResult attr_change_shroud(KilnOwner owner, KilnEntity e, int32_t value, bool relative, KilnAttributeValue* out) {
    AttrLoaded loaded;
    if (!shroud_load(e, &loaded)) return KILN_ERR_NOT_FOUND;
    std::array<int32_t, 6> slots{};
    if (!shroud_read_slots(loaded, &slots)) return KILN_ERR_UNAVAILABLE;
    const auto plan = shroud::plan_write(slots, value, relative);
    if (!plan.valid) return KILN_ERR_UNAVAILABLE;
    const auto& p = g_shroud->p;
    if (plan.write) {
        // Both endpoints are in [0, INT32_MAX]. A single signed delta suffices, including extreme requests.
        const int32_t before = slots[0];
        if (!attr_add_id(registry(), loaded.comp, plan.want - before, p.cur_id)) return KILN_ERR_INTERNAL;
        slots[0] = plan.want;
        AttrLoaded after;
        std::array<int32_t, 6> observed{};
        if (!shroud_load(e, &after) || after.comp != loaded.comp || !shroud_read_slots(after, &observed) || observed != slots)
            return KILN_ERR_INTERNAL;
        if (owner) kc::gatebind::note_shroud_change(owner, e, before, observed[0], relative ? "Attributes.Add" : "Attributes.Set");
    }
    shroud_fill(p, p.cur_slot, slots, out);
    return KILN_OK;
}

KilnResult attr_change(KilnEntity e, uint32_t id, int32_t value, bool relative, KilnAttributeValue* out) {
    if (out && out->size < sizeof(KilnAttributeValue)) return KILN_ERR_INVALID_ARGUMENT;
    const AttrPair* ap = nullptr;
    int slot = 0;
    if (KilnResult rc = attr_enter(id, true, &ap, &slot); rc != KILN_OK) return rc;
    if (ap->p.kind == KILN_ATTR_SHROUD_TIME) return attr_change_shroud(0, e, value, relative, out);
    AttrLoaded l;
    int32_t cur = 0;
    if (!attr_load(e, *ap, &l) || !attr_slot(l, ap->p.cur_slot, &cur)) return KILN_ERR_NOT_FOUND;
    if (KilnResult rc = attr_write(e, *ap, l, relative ? static_cast<int64_t>(cur) + value : value, cur); rc != KILN_OK) return rc;
    if (out) {
        AttrLoaded after;
        if (!attr_load(e, *ap, &after)) return KILN_ERR_NOT_FOUND;
        if (!attr_fill(*ap, after, id, slot, out)) return KILN_ERR_INTERNAL;
    }
    return KILN_OK;
}

KilnResult t_attribute_set(KilnEntity e, uint32_t id, int32_t value, KilnAttributeValue* out) {
    return attr_change(e, id, value, false, out);
}
KilnResult t_attribute_add(KilnEntity e, uint32_t id, int32_t delta, KilnAttributeValue* out) {
    return attr_change(e, id, delta, true, out);
}

// ============================================================================ max health (since 0.2.0-dev.32.11) ===
// Combat.RaiseMaxHealth: Kiln's share of a creature's Health_Max_Adder, the slot the game's own max-health modifiers add
// to (food, rings, armour); the game's formula makes the max Health_Max_Base + Health_Max_Adder and keeps the current
// value's share, and its network_health_attribute copies the max into NetworkHealth for every client. The slots come from
// the attribute resource by name (<Health>_Max_Base, <Health>_Max_Adder) next to the pair's own, the max formula must be
// exactly base + adder. The per-entity book, the identity match, the plan of each Pre and the entry checks:
// max_health_core.h (host-tested). Kiln's share is its own contribution and only its own writes change it; an entity is
// identified by kiln.world's generation of its id (else kiln.spawn's stamp) and never raised without one. Tick thread,
// never inside a world program's step (kiln.world in_program), except release_owner (the book's mutex).
// docs/re/combat.md "Maximum health".

struct MaxHealthSlots {
    int cur = -1, max = -1, base = -1, adder = -1;
    uint32_t adder_id = 0;
    bool keeps_share = false;
};
MaxHealthSlots g_mh;                    // written once with the attribute pairs (tick thread), read after g_mh_on
std::atomic<bool> g_mh_on{false};
std::mutex g_mh_mu;                     // g_mh_book (taken before g_mu, never inside it)
kc::maxhp::Book g_mh_book;
std::atomic<size_t> g_mh_count{0};      // entities in the book (Pre skips the pass at 0)
kiln::entitystamp::Source g_mh_stamps;  // kiln.spawn's identity stamp of an entity (SpawnTime / tracker serial)
std::atomic<const KilnWorldApi*> g_mh_world{nullptr};  // kiln.world v4: in_program, entity_open (looked up until found)
uint64_t c_mh_writes = 0, c_mh_rebased = 0, c_mh_gone = 0, c_mh_waits = 0;  // under g_mh_mu
bool g_mh_first_said = false, g_mh_wait_said = false;
uint32_t g_mh_open_said = 0;  // tick thread: kiln.world's entity_open answers logged (3 at most)
constexpr uint32_t kEnemyScalingHash = fnv1a("keen::ecs::DynamicEnemyScaling");  // the game's enemy_scaling re-bases it

const KilnWorldApi* mh_world() {
    const KilnWorldApi* w = g_mh_world.load(std::memory_order_acquire);
    if (!w && g_api) {
        w = static_cast<const KilnWorldApi*>(g_api->service(KilnStr{KILN_WORLD_SERVICE, std::strlen(KILN_WORLD_SERVICE)}, 4));
        if (w && w->header.size >= offsetof(KilnWorldApi, in_program) + sizeof(void*)) g_mh_world.store(w, std::memory_order_release);
        else w = nullptr;
    }
    return w;
}
// kiln.world: the calling thread is inside a world program's update or wrap stage (mid-step: no Health read or write)
bool mh_in_program() {
    const KilnWorldApi* w = mh_world();
    return w && w->in_program && w->in_program() != 0;
}
bool mh_world_reads() {
    const KilnWorldApi* w = mh_world();
    return w && w->header.size >= offsetof(KilnWorldApi, entity_open) + sizeof(void*) && w->entity_open;
}
bool mh_spawn_stamps() {
    return g_spawn_api && g_spawn_api->header.size >= offsetof(KilnSpawnApi, entity_info) + sizeof(void*) && g_spawn_api->entity_info;
}

void resolve_max_health(const std::vector<AttrPair>& pairs, const attr::Layout& L) {
    g_mh_on.store(false, std::memory_order_release);
    for (const AttrPair& ap : pairs) {
        if (ap.p.kind != KILN_ATTR_HEALTH) continue;
        attr::MaxBonus mb;
        std::string why;
        if (!attr::resolve_max_bonus(ap.p, L, &mb, &why)) {
            LOGW("max health: off: %s", why.c_str());
            return;
        }
        g_mh.cur = ap.p.cur_slot, g_mh.max = ap.p.max_slot, g_mh.base = mb.base_slot, g_mh.adder = mb.adder_slot;
        g_mh.adder_id = mb.adder_id;
        g_mh.keeps_share = mb.keeps_share;
        g_mh_on.store(true, std::memory_order_release);
        LOGI("max health: on (%s_Max = %s_Max_Base 0x%08X + %s_Max_Adder 0x%08X, slots %d + %d; the current value %s); identity: %s%s",
             ap.p.root.c_str(), ap.p.root.c_str(), mb.base_id, ap.p.root.c_str(), mb.adder_id, mb.base_slot, mb.adder_slot,
             mb.keeps_share ? "keeps its share of the max (the game's ScaleToNewMax)" : "stays as it is",
             mh_world_reads() ? "kiln.world's generation" : "", mh_world_reads() ? (mh_spawn_stamps() ? ", kiln.spawn's stamp" : "")
                                                                               : (mh_spawn_stamps() ? "kiln.spawn's stamp" : "NONE (raises refused)"));
        return;
    }
    LOGW("max health: off: no Health pair");
}

const AttrPair* mh_pair() {
    for (const AttrPair& ap : g_attr_pairs)
        if (ap.p.kind == KILN_ATTR_HEALTH) return &ap;
    return nullptr;
}

// What Kiln can prove about the entity under the id now (tick thread): kiln.world's generation and kiln.spawn's stamp.
kc::maxhp::IdentityNow mh_identity_now(uint32_t e) {
    kc::maxhp::IdentityNow n;
    if (mh_world_reads()) {
        const KilnResult rc = kc::maxhp::open_identity(g_owner, e, &n, mh_world()->entity_open);
        if (rc != KILN_OK && rc != KILN_ERR_NOT_FOUND && g_mh_open_said < 3 && ++g_mh_open_said)
            LOGI("max health: kiln.world entity_open(%u) answered %d (no generation this time; the spawn stamp decides)", e, rc);
    }
    uint64_t stamp = 0;
    if (g_mh_stamps.now(e, kiln::entitystamp::kSpawn, &stamp)) n.stamp = stamp;
    return n;
}
kc::maxhp::Identity mh_identity_of(const kc::maxhp::IdentityNow& n) {
    kc::maxhp::Identity id;
    id.has_gen = n.gen_read, id.gen = n.gen, id.stamp = n.stamp;
    return id;
}

// The entity's Health slots now (tick thread). false: no such entity or no Health.
bool mh_read(uint32_t e, kc::maxhp::Reading* r, uint8_t** comp) {
    const AttrPair* hp = mh_pair();
    AttrLoaded l;
    if (!hp || !attr_load(e, *hp, &l)) return false;
    if (!attr_slot(l, g_mh.cur, &r->current) || !attr_slot(l, g_mh.max, &r->max) || !attr_slot(l, g_mh.base, &r->base) ||
        !attr_slot(l, g_mh.adder, &r->adder))
        return false;
    r->rescaled_by_game = component(world(), kEnemyScalingHash, e) != nullptr;
    *comp = l.comp;
    return true;
}

// Carries out a plan (tick thread, g_mh_mu held, the identity matched): Kiln's share through the game's attrAdd on the
// Adder slot (the max's formula re-runs), then the current value when the plan puts it back at its share. Commits.
KilnResult mh_carry(uint32_t e, const kc::maxhp::Plan& p, uint8_t* comp) {
    if (p.adder_delta != 0) {
        const NotedWrite note(KILN_WATCH_HEALTH, e, kHealthHash);
        if (!attr_add_id(registry(), comp, p.adder_delta, g_mh.adder_id)) return KILN_ERR_INTERNAL;
        note.done();
        ++c_mh_writes;
    }
    if (p.set_current) {
        int32_t applied = 0;
        if (t_set_health(e, p.current, &applied) == KILN_OK) ++c_mh_rebased;
    }
    kc::maxhp::Reading after;
    uint8_t* c2 = nullptr;
    if (!mh_read(e, &after, &c2)) return KILN_ERR_NOT_FOUND;
    if (!g_mh_first_said && p.adder_delta != 0) {
        g_mh_first_said = true;
        LOGI("max health: first raise: entity %u natural %d + Kiln %d -> max %d (current %d)", e, p.natural, p.bonus, after.max, after.current);
    }
    if (after.max != p.natural + p.bonus)
        LOGW("max health: entity %u: the max is %d after the write, %d expected (natural %d + Kiln %d)", e, after.max,
             p.natural + p.bonus, p.natural, p.bonus);
    g_mh_book.commit(e, p, after);
    return KILN_OK;
}

// The plan's reading of a raised entity: its slots and its identity against the one raised.
bool mh_reading(uint32_t e, const kc::maxhp::Entry& en, kc::maxhp::Reading* r, uint8_t** comp) {
    if (!mh_read(e, r, comp)) return false;
    r->match = kc::maxhp::match(en.id, mh_identity_now(e));
    return true;
}

// Each Pre: every raised entity follows its plan; entities gone (no Health, another entity under the id) are forgotten
// without a write; one whose identity cannot be checked now waits (nothing written).
void max_health_pre() {
    if (!g_mh_on.load(std::memory_order_acquire) || g_mh_count.load(std::memory_order_relaxed) == 0) return;
    if (g_attr_state.load(std::memory_order_acquire) != 1 || mh_in_program()) return;
    std::lock_guard lock(g_mh_mu);
    for (uint32_t e : g_mh_book.entities()) {
        kc::maxhp::Entry* en = g_mh_book.find(e);
        if (!en) continue;
        kc::maxhp::Reading r;
        uint8_t* comp = nullptr;
        if (!mh_reading(e, *en, &r, &comp)) {
            g_mh_book.erase(e);
            ++c_mh_gone;
            continue;
        }
        const kc::maxhp::Plan p = kc::maxhp::plan(*en, r);
        if (p.gone) {
            LOGI("max health: entity %u is another entity now: its raise ended (nothing written)", e);
            g_mh_book.erase(e);
            ++c_mh_gone;
            continue;
        }
        if (p.wait) {
            if (!g_mh_wait_said) LOGI("max health: entity %u: its identity could not be checked this step; nothing written (said once)", e);
            g_mh_wait_said = true;
            ++c_mh_waits;
            continue;
        }
        if (p.set_current) LOGI("max health: entity %u: the game re-based its health (base %d -> %d): current %d -> %d of %d", e,
                                en->last_base, r.base, r.current, p.current, p.natural + p.bonus);
        if (mh_carry(e, p, comp) != KILN_OK) g_mh_book.erase(e);
    }
    g_mh_count.store(g_mh_book.size(), std::memory_order_relaxed);
}

// The common start of the three functions (kc::maxhp::enter: in_program first, then availability, arguments, thread).
KilnResult mh_enter(KilnOwner owner, KilnEntity e, KilnMaxHealth* out, bool write) {
    kc::maxhp::EnterState s;
    s.out_ok = out && out->size >= sizeof(KilnMaxHealth);
    if (s.out_ok) {
        const uint32_t size = out->size;
        *out = KilnMaxHealth{};
        out->size = size;
    }
    s.in_program = mh_in_program();
    s.attr_state = g_attr_state.load(std::memory_order_acquire);
    s.mh_on = g_mh_on.load(std::memory_order_acquire);
    s.health_ok = g_health_ok;
    s.world_ready = world() && registry();
    s.identity_source = mh_world_reads() || mh_spawn_stamps();
    s.write = write;
    s.owner = owner;
    s.entity = e;
    s.player = is_player_id(e);
    s.on_tick = on_tick();
    const kc::maxhp::EnterResult r = kc::maxhp::enter(s);
    if (s.out_ok) out->refusal = r.refusal;
    return r.rc;
}

void mh_fill(KilnMaxHealth* out, KilnOwner owner, const kc::maxhp::Reading& r, const kc::maxhp::Entry* en) {
    out->current = r.current;
    out->max = r.max;
    out->bonus = en ? en->applied : 0;  // negative when a set lowered it
    out->natural = r.max - out->bonus;
    out->target = en ? en->target() : 0;
    if (en && owner) {
        if (auto it = en->targets.find(owner); it != en->targets.end()) out->own_target = it->second;
        if (auto it = en->exact.find(owner); it != en->exact.end()) out->own_target = it->second;
    }
}

KilnResult t_max_health_raise(KilnOwner owner, KilnEntity e, int32_t at_least, KilnMaxHealth* out) {
    if (KilnResult rc = mh_enter(owner, e, out, true); rc != KILN_OK) return rc;
    const bool exactly = at_least < 0;  // since 0.2.0-dev.33.28: exactly -at_least, higher or lower
    const int64_t value = exactly ? -static_cast<int64_t>(at_least) : at_least;
    if (value < 1 || value > KILN_MAX_HEALTH_TARGET_MAX) return out->refusal = KILN_MAX_HEALTH_REFUSAL_VALUE, KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mh_mu);
    // bugs-1206: under the book's lock, which the owner's posted release takes too: refused, or released after it
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    kc::maxhp::Reading r;
    uint8_t* comp = nullptr;
    if (!mh_read(e, &r, &comp)) return out->refusal = KILN_MAX_HEALTH_REFUSAL_NO_HEALTH, KILN_ERR_NOT_FOUND;
    const kc::maxhp::IdentityNow now = mh_identity_now(e);
    if (now.absent) return out->refusal = KILN_MAX_HEALTH_REFUSAL_NO_HEALTH, KILN_ERR_NOT_FOUND;
    if (kc::maxhp::Entry* old = g_mh_book.find(e)) {
        const kc::maxhp::Match m = kc::maxhp::match(old->id, now);
        if (m == kc::maxhp::Match::Other) {  // another entity under the id: the old raise ends without a write
            g_mh_book.erase(e);
            ++c_mh_gone;
        } else if (m == kc::maxhp::Match::Unknown) {  // cannot tell: no write, no change
            mh_fill(out, owner, r, old);
            return out->refusal = KILN_MAX_HEALTH_REFUSAL_NO_IDENTITY, KILN_ERR_INVALID_ARGUMENT;
        }
    }
    uint32_t refusal = KILN_MAX_HEALTH_REFUSAL_NONE;
    kc::maxhp::Entry* en = g_mh_book.raise(e, owner, static_cast<int32_t>(value), mh_identity_of(now), &refusal, exactly);
    if (!en) {
        mh_fill(out, owner, r, nullptr);
        out->refusal = refusal;
        return refusal == KILN_MAX_HEALTH_REFUSAL_FULL ? KILN_ERR_BUFFER_TOO_SMALL : KILN_ERR_INVALID_ARGUMENT;
    }
    g_mh_count.store(g_mh_book.size(), std::memory_order_relaxed);
    r.match = kc::maxhp::Match::Same;  // just identified
    const kc::maxhp::Plan p = kc::maxhp::plan(*en, r);
    if (KilnResult rc = mh_carry(e, p, comp); rc != KILN_OK) {
        g_mh_book.release(e, owner);  // nothing of this raise is kept when its write failed
        if (rc == KILN_ERR_NOT_FOUND) out->refusal = KILN_MAX_HEALTH_REFUSAL_NO_HEALTH;
        return rc;
    }
    kc::maxhp::Reading after;
    if (!mh_read(e, &after, &comp)) return out->refusal = KILN_MAX_HEALTH_REFUSAL_NO_HEALTH, KILN_ERR_NOT_FOUND;
    mh_fill(out, owner, after, g_mh_book.find(e));
    return KILN_OK;
}

KilnResult t_max_health_release(KilnOwner owner, KilnEntity e, KilnMaxHealth* out) {
    if (KilnResult rc = mh_enter(owner, e, out, true); rc != KILN_OK) return rc;
    std::lock_guard lock(g_mh_mu);
    kc::maxhp::Reading r;
    uint8_t* comp = nullptr;
    kc::maxhp::Entry* en = g_mh_book.find(e);
    if (!mh_read(e, &r, &comp)) {
        if (en) g_mh_book.erase(e), ++c_mh_gone;  // gone: nothing to give back
        g_mh_count.store(g_mh_book.size(), std::memory_order_relaxed);
        return out->refusal = KILN_MAX_HEALTH_REFUSAL_NO_HEALTH, KILN_ERR_NOT_FOUND;
    }
    if (en) {
        r.match = kc::maxhp::match(en->id, mh_identity_now(e));
        if (r.match == kc::maxhp::Match::Other) {  // another entity: its slot is not Kiln's to touch
            g_mh_book.erase(e);
            ++c_mh_gone;
            en = nullptr;
        } else if (g_mh_book.release(e, owner) && r.match == kc::maxhp::Match::Same) {
            const kc::maxhp::Plan p = kc::maxhp::plan(*en, r);
            if (KilnResult rc = mh_carry(e, p, comp); rc != KILN_OK) return rc;
            if (!mh_read(e, &r, &comp)) return out->refusal = KILN_MAX_HEALTH_REFUSAL_NO_HEALTH, KILN_ERR_NOT_FOUND;
        }  // Unknown: the owner's raise is gone from the book; a later Pre gives the share back once the identity checks
    }
    g_mh_count.store(g_mh_book.size(), std::memory_order_relaxed);
    mh_fill(out, owner, r, g_mh_book.find(e));
    return KILN_OK;
}

KilnResult t_max_health_get(KilnOwner owner, KilnEntity e, KilnMaxHealth* out) {
    if (KilnResult rc = mh_enter(owner, e, out, false); rc != KILN_OK) return rc;
    std::lock_guard lock(g_mh_mu);
    kc::maxhp::Reading r;
    uint8_t* comp = nullptr;
    if (!mh_read(e, &r, &comp)) return out->refusal = KILN_MAX_HEALTH_REFUSAL_NO_HEALTH, KILN_ERR_NOT_FOUND;
    const kc::maxhp::Entry* en = g_mh_book.find(e);
    if (en && kc::maxhp::match(en->id, mh_identity_now(e)) == kc::maxhp::Match::Other) en = nullptr;  // not this entity's
    mh_fill(out, owner, r, en);
    return KILN_OK;
}

// kiln#244 (since 0.2.0-dev.32.37): a player is about to open `container` (Kiln.Combat, from kiln.gameplay's interaction
// event, Pre). A drop of a watched corpse that no scan reported yet is claimed: its DROPS event is written to `out` (as a
// scan would report it) and no scan reports it again, so EntityDropsEvent comes before the game fills it on that open.
// NOT_FOUND: not a drop, or reported already. Tick thread.
KilnResult t_drop_claim(KilnEntity container, KilnCombatEvent* out) {
    if (!container || !out) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t caller_size = out->size;
    if (!kc::hitshape::valid_event_out_size(caller_size)) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const uintptr_t w = world();
    if (!w || !g_world_api) return KILN_ERR_UNAVAILABLE;
    KilnVec3 at{};
    const bool placed = position_of(container, &at);
    std::lock_guard lock(g_mu);
    if (g_corpses.empty()) return KILN_ERR_NOT_FOUND;
    const uint32_t corpse = kc::drops::claim(
        g_corpses, container, placed ? &at : nullptr, is_loot_container,
        [w](uint32_t e) { return component(w, kInventoryHash, e) != nullptr; });
    if (!corpse) return KILN_ERR_NOT_FOUND;
    c_drops.fetch_add(1);
    KilnCombatEvent ev = blank(KILN_COMBAT_DROPS);
    ev.id = g_next_id++;
    ev.target = corpse;
    ev.part = container;
    ev.attacker = g_corpses[corpse].killer;
    ev.origin = KILN_ORIGIN_GAME;
    ev.position = at;
    kc::hitshape::copy_event_out(out, caller_size, ev);
    return KILN_OK;
}

// release_owner's part (any thread): the owner's raises end; the next Pre gives back what no other raise needs.
size_t max_health_release_owner(KilnOwner owner) {
    std::lock_guard lock(g_mh_mu);
    return g_mh_book.release_owner(owner);
}

void max_health_world_reset() {
    std::lock_guard lock(g_mh_mu);
    if (g_mh_book.size())
        LOGI("max health: %zu raised entit(ies) forgotten with the world (%llu write(s), %llu re-base(s) corrected, %llu gone, %llu wait(s))",
             g_mh_book.size(), static_cast<unsigned long long>(c_mh_writes), static_cast<unsigned long long>(c_mh_rebased),
             static_cast<unsigned long long>(c_mh_gone), static_cast<unsigned long long>(c_mh_waits));
    g_mh_book.clear();
    g_mh_count.store(0, std::memory_order_relaxed);
}

// ============================================================================ table ==============================

KilnResult t_health(KilnEntity e, KilnHealth* out) {
    if (!out || out->size < sizeof(KilnHealth)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_health_ok || !world() || !registry()) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    int32_t cur = 0, max = 0;
    if (!read_health(world(), registry(), e, &cur, &max)) return KILN_ERR_NOT_FOUND;
    bool has_actor = false;
    out->current = cur;
    out->max = max;
    // Not the raw mark: the game's death program re-derives it from Health once per step, so right after a heal of a
    // dead entity (or SetHealth(0) of a living one) the raw mark is one step behind. `dead` is the mark as that run
    // will leave it (docs/re/combat.md "Death").
    out->dead = actor_dead_after_check(world(), e, cur, &has_actor);
    out->has_actor = has_actor;
    out->invulnerable = god_has(e);
    return KILN_OK;
}

KilnResult t_set_health(KilnEntity e, int32_t value, int32_t* applied) {
    if (!g_health_ok || !world() || !registry()) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    auto* comp = static_cast<uint8_t*>(component(world(), kHealthHash, e));
    int32_t *pc = nullptr, *pm = nullptr;
    if (!comp || !health_slots(registry(), comp, &pc, &pm)) return KILN_ERR_NOT_FOUND;
    int32_t cur = 0, max = 0;
    if (!read_health(world(), registry(), e, &cur, &max)) return KILN_ERR_NOT_FOUND;
    int32_t want = std::clamp(value, 0, std::max(max, 0));
    // God mode: never 0 (the game's death check runs in the step before the next Pre could restore it); a lower value
    // is undone at the next Pre like any other loss.
    if (want < 1 && god_has(e)) want = std::min(1, std::max(max, 0));
    // the villager guard: a villager with a combat body is never written below 1 (a 0 is the game's death of him)
    if (want < 1 && g_vg_armed.load(std::memory_order_acquire) && villager_body(e)) {
        want = vguard::set_floor(want, max);
        if (want >= 1) c_vg_floors.fetch_add(1, std::memory_order_relaxed);
    }
    if (want != cur && !apply_health_target(e, comp, cur, want)) return KILN_ERR_INTERNAL;
    read_health(world(), registry(), e, &cur, &max);
    {
        std::lock_guard lock(g_mu);
        auto& floors = floors_for(e);
        if (auto f = floors.find(e); f != floors.end() && cur > f->second) f->second = cur;
        if (cur <= 0) g_dying[e] = kiln::play_clock.ms();
    }
    if (applied) *applied = cur;
    return KILN_OK;
}

KilnResult t_heal(KilnEntity e, int32_t amount, int32_t* healed) {
    if (amount < 0) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_health_ok || !world() || !registry()) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    int32_t cur = 0, max = 0;
    if (!read_health(world(), registry(), e, &cur, &max)) return KILN_ERR_NOT_FOUND;
    const int64_t want = std::min<int64_t>(static_cast<int64_t>(cur) + amount, max);
    int32_t now = cur;
    if (KilnResult rc = t_set_health(e, static_cast<int32_t>(want), &now); rc != KILN_OK) return rc;
    if (healed) *healed = kc::health_delta(now, cur);
    return KILN_OK;
}

KilnResult damage_impl(KilnOwner owner, const KilnDamageRequest* req, uint64_t* out_id) {
    if (!req || req->size < sizeof(KilnDamageRequest) || !req->target) return KILN_ERR_INVALID_ARGUMENT;
    if (!damage_amount_ok((req->flags & KILN_DAMAGE_KILL) != 0, req->amount)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_hits_ok || !world() || !registry() || !g_system.load()) return KILN_ERR_UNAVAILABLE;
    // the record's transforms and the flag bits this request sets come from the build's reflection (on_ready): a build
    // where one is missing refuses the request (the reason is in kiln.log), never a guessed layout
    const bool heal = !(req->flags & KILN_DAMAGE_KILL) && req->amount < 0;
    if (!damage_writable(DL, HB, heal, (req->flags & KILN_DAMAGE_FORCE_INTERRUPT) != 0)) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    WorldTransform tt{};
    if (!transform(world(), req->target, &tt)) return KILN_ERR_NOT_FOUND;
    if (req->flags & KILN_DAMAGE_NO_CREDIT) {
        // Tick thread, Pre: no job reads it now. The component is server-only (nothing to replicate).
        uint64_t size = 0;
        uint32_t was = 0;
        if (void* xs = component(world(), kExperienceSourceHash, req->target, &size); xs && size >= 4 && read_u32(xs, &was) && was) {
            const uint32_t none = 0;
            if (copy_bytes(xs, &none, 4)) LOGI("damage(): kill credit of %u cleared (was player %u)", req->target, was);
        }
    }
    Request q{};
    q.owner = owner;
    q.flags = req->flags;
    uint8_t* r = q.rec.b;
    std::memcpy(r + DL.target_transform, &tt, sizeof tt);
    const double tx = fixed_to_m(tt.pos[0]), ty = fixed_to_m(tt.pos[1]) + 1.0, tz = fixed_to_m(tt.pos[2]);
    float* pos = reinterpret_cast<float*>(r + HitOffsets::position);
    pos[0] = static_cast<float>(tx), pos[1] = static_cast<float>(ty), pos[2] = static_cast<float>(tz);
    float* nrm = reinterpret_cast<float*>(r + HitOffsets::normal);
    nrm[0] = 0, nrm[1] = 1, nrm[2] = 0;
    // the attacker's transform, else the engine's allocation default (pending-hit push): identity rotation, unit scale
    WorldTransform src = identity_transform(), at_t{};
    if (req->attacker && transform(world(), req->attacker, &at_t)) {
        src = at_t;
        double dx = tx - fixed_to_m(at_t.pos[0]), dz = tz - fixed_to_m(at_t.pos[2]);
        const double len = std::sqrt(dx * dx + dz * dz);
        float* dir = reinterpret_cast<float*>(r + HitOffsets::direction);
        if (len > 1e-3) dir[0] = static_cast<float>(dx / len), dir[2] = static_cast<float>(dz / len);
    }
    std::memcpy(r + DL.source_transform, &src, sizeof src);
    at<uint32_t>(r, H.root_source) = req->attacker;
    at<uint32_t>(r, H.target) = req->target;
    at<uint32_t>(r, H.root_target) = req->target;
    at<uint32_t>(r, H.source) = req->source ? req->source : req->attacker;
    at<uint32_t>(r, HitOffsets::permission_source) = req->attacker;
    uint32_t flags = 0;
    if (req->flags & KILN_DAMAGE_FORCE_INTERRUPT) flags |= HB.force_interrupt;
    if (heal) flags |= HB.healing;
    at<uint32_t>(r, H.flags) = flags;
    at<int32_t>(r, H.health_change) = (req->flags & KILN_DAMAGE_KILL) ? -1 : -req->amount;
    at<float>(r, HitOffsets::aggro) = req->aggro;
    at<uint16_t>(r, HitOffsets::reaction) = req->reaction;
    at<uint8_t>(r, HitOffsets::push_back) = req->push_back;
    uint8_t faction = 0;
    if (const void* f = component(world(), kFactionHash, req->target)) read_u8(f, &faction);
    at<uint8_t>(r, HitOffsets::target_faction) = faction;
    at<uint8_t>(r, H.kind) = 0;
    at<uint8_t>(r, HitOffsets::send_hit_event) = (req->flags & KILN_DAMAGE_SILENT) ? 0 : 1;
    at<uint8_t>(r, HitOffsets::ignore_consecutive) = 0;
    if (req->flags & KILN_DAMAGE_KILL) {
        int32_t cur = 0, max = 0;
        if (read_health(world(), registry(), req->target, &cur, &max) && cur > 0)
            at<int32_t>(r, H.health_change) = -cur;
    }
    std::lock_guard lock(g_mu);
    q.id = g_next_id++;
    const uint32_t impact = kKilnImpactTag | (g_next_impact++ & 0xFFFFFF);
    at<uint32_t>(r, H.impact) = impact;
    ReqState s{};
    s.st.size = sizeof s.st;
    s.st.state = KILN_HIT_QUEUED;
    s.st.health_before = s.st.health_after = -1;
    s.step_req = g_step.load();
    s.owner = owner;
    g_req_state[q.id] = s;
    g_req_by_impact[impact] = q.id;
    g_requests.push_back(q);
    if (out_id) *out_id = q.id;
    static bool logged = false;
    if (!logged) {
        logged = true;
        LOGI("first damage() request: target %u attacker %u amount %d flags 0x%x (impact 0x%08x)", req->target,
             req->attacker, req->amount, req->flags, impact);
    }
    return KILN_OK;
}

// The old API's hit (Combat.Damage / Kill, EMF's, a native mod's): the same request, counted as its owner's creatureState
// damage / kill action when it concludes (never journaled: the health it took is the action's effect).
KilnResult t_damage(KilnOwner owner, const KilnDamageRequest* req, uint64_t* out_id) {
    uint64_t id = 0;
    const KilnResult rc = damage_impl(owner, req, &id);
    if (out_id) *out_id = id;
    if (rc == KILN_OK && req)
        kc::gatebind::note_hit(owner, id, req->target, (req->flags & KILN_DAMAGE_KILL) != 0, req->amount,
                               (req->flags & KILN_DAMAGE_KILL) ? "Combat.Kill" : "Combat.Damage");
    return rc;
}

KilnResult t_hit_status(uint64_t id, KilnHitStatus* out) {
    if (!out || out->size < sizeof(KilnHitStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    auto s = g_req_state.find(id);
    if (s == g_req_state.end()) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size;
    *out = s->second.st;
    out->size = size;
    if (out->state == KILN_HIT_QUEUED || out->state == KILN_HIT_HELD)
        out->steps = static_cast<uint32_t>(g_step.load() - s->second.step_req);
    return KILN_OK;
}

KilnResult t_set_invulnerable(KilnOwner owner, KilnEntity e, bool on) {
    if (!e) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_health_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    int32_t cur = -1, max = 0;
    if (on && !read_health(world(), registry(), e, &cur, &max)) return KILN_ERR_NOT_FOUND;
    const uint64_t seq = on && is_player_id(e) && g_god_players ? g_god_players->last_seq() : 0;
    std::lock_guard lock(g_mu);
    if (on && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206: under g_mu, as the owner's release
    if (on) {
        auto& holders = g_god[e];
        holders[owner] = GodHold{seq, cur};
        floors_for(e).try_emplace(e, cur);
    } else if (auto it = g_god.find(e); it != g_god.end()) {
        it->second.erase(owner);
        if (it->second.empty()) {
            g_god.erase(it);
            floors_for(e).erase(e);
        }
    }
    g_god_count.store(static_cast<uint32_t>(g_god.size()));
    return KILN_OK;
}
KilnResult t_set_invulnerable_gated(KilnOwner owner, KilnEntity e, bool on) {
    const KilnResult rc = t_set_invulnerable(owner, e, on);
    if (rc == KILN_OK) kc::gatebind::god_hold(owner, e, on);  // the holder's Gate pin (session only), outside g_mu
    return rc;
}

bool t_invulnerable(KilnEntity e) { return god_has(e); }

// kiln.players (tick thread, Pre): a player who leaves, or another who joins the slot, ends the mods' god mode on that id
// (god_table.h); as kiln.combat.hostility and .shelter end theirs
void KILN_CALL god_on_player(const KilnPlayerEvent* ev, void*) {
    if (!ev || (ev->kind != KILN_PLAYER_LEFT && ev->kind != KILN_PLAYER_JOINED) || !is_player_id(ev->player.entity)) return;
    const uint32_t e = ev->player.entity;
    std::vector<KilnOwner> gone;
    {
        std::lock_guard lock(g_mu);
        gone = god_player_gone(g_god, g_god_floor, e, kGateGodHolder, ev->seq);
        g_god_count.store(static_cast<uint32_t>(g_god.size()));
    }
    for (const KilnOwner o : gone) kc::gatebind::god_hold(o, e, false);  // their Gate pins, outside g_mu
    if (!gone.empty())
        LOGI("player %u %s: god mode held by %zu mod(s) on it ends", e, ev->kind == KILN_PLAYER_LEFT ? "left" : "joined", gone.size());
}

// release_owner's part after the drain (never waits): god mode, max-health raises, queued hits, the Gate's god pins
void release_held(KilnOwner owner);
KilnResult t_release_owner(KilnOwner owner) {
    if(kc::inlinehit::inside)return KILN_ERR_WRONG_THREAD;
    try {
        const auto inline_rc=g_inline_callbacks.retire(owner);
        if(inline_rc!=KILN_OK)return inline_rc;
        const auto env_rc=kc::environment::release(owner);if(env_rc!=KILN_OK)return env_rc;
    } catch(...) { return KILN_ERR_INTERNAL; }
    release_held(owner);
    return KILN_OK;
}
void release_held(KilnOwner owner) {
    kc::gatebind::owner_released(owner);
    kc::modattr::release_owner(owner);  // its gear blocks' mod attribute bonuses on items go in the next Pre
    max_health_release_owner(owner);  // its max-health raises end (the next Pre gives the share back); before g_mu
    std::lock_guard lock(g_mu);
    for (auto it = g_god.begin(); it != g_god.end();) {
        it->second.erase(owner);
        if (it->second.empty()) {
            floors_for(it->first).erase(it->first);
            it = g_god.erase(it);
        } else {
            ++it;
        }
    }
    g_god_count.store(static_cast<uint32_t>(g_god.size()));
    std::erase_if(g_requests, [&](const Request& q) {
        if (q.owner != owner) return false;
        if (auto s = g_req_state.find(q.id); s != g_req_state.end()) s->second.st.state = KILN_HIT_DROPPED;
        return true;
    });
}

KilnResult t_set_listener(KilnCombatListenerFn fn, void* user) {
    g_listener_user.store(user);
    g_listener.store(fn);
    if (!fn) g_interest.store(0);
    sync_mid_hooks();
    LOGI("listener %s", fn ? "set" : "removed");
    return KILN_OK;
}

void guard_reader_status(KilnCombatStatus* o) {
    if (!g_guard_registered.load(std::memory_order_acquire)) {
        // Before a server world, only layout support is known. In a live world without a
        // registration callback neither reader could have been admitted.
        o->blocks = g_blocks_ok && !world();
        o->parries = g_parries_ok && !world();
        return;
    }
    KilnWorldProgramInfo info{};
    info.size = sizeof info;
    const bool active = g_guard_program && g_world_api->program_info(g_guard_program, &info) == KILN_OK &&
                        info.state == KILN_PROGRAM_ACTIVE;
    o->blocks = active && g_world_api->program_slot(g_guard_program, KILN_SLOT_EVENT_IN, kGuardHit) >= 0;
    o->parries = active && g_world_api->program_slot(g_guard_program, KILN_SLOT_EVENT_IN, kGuardParry) >= 0;
}

KilnResult t_status(KilnCombatStatus* out) {
    // Callers built before the fall/regen fields pass the shorter size and get the fields they know.
    if (!out || out->size < offsetof(KilnCombatStatus, falls)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t want = out->size;
    KilnCombatStatus full{};
    KilnCombatStatus* o = &full;
    o->size = want < sizeof full ? want : static_cast<uint32_t>(sizeof full);
    o->falls = g_falls_ok;
    o->regen = g_regen_ok;
    o->attr_heals = g_attr_ok;
    o->revives = g_revives_ok;
    guard_reader_status(o);
    o->falls_seen = c_falls.load();
    o->falls_canceled = c_falls_canceled.load();
    o->falls_modified = c_falls_modified.load();
    o->regen_seen = c_regen.load();
    o->regen_canceled = c_regen_canceled.load();
    o->attr_heals_seen = c_attr.load();
    o->attr_heals_corrected = c_attr_corrected.load();
    o->knockbacks_seen = c_kb.load();
    o->knockbacks_modified = c_kb_modified.load();
    KilnCombatStatus* const user = out;
    out = o;
    out->health = g_health_ok && registry();
    out->hits = g_hits_ok && g_system.load();
    out->deaths = g_deaths_ok;
    out->holding = g_holding.load();
    out->interest = g_interest.load();
    out->hits_seen = c_seen.load();
    out->hits_held = c_held.load();
    out->hits_released = c_released.load();
    out->hits_canceled = c_canceled.load();
    out->hits_modified = c_modified.load();
    out->kiln_hits = c_kiln.load();
    out->god_blocked = c_god.load();
    out->god_restored = c_god_restored.load();
    out->deaths_seen = c_deaths.load();
    out->events_delivered = c_delivered.load();
    out->invulnerable = g_god_count.load();
    out->game_died_events = c_game_died.load();
    out->hits_deferred = c_deferred.load();
    out->drops_seen = c_drops.load();
    out->drops_canceled = c_drops_canceled.load();
    out->repeat_hits = c_repeats.load();
    std::memcpy(user, o, o->size);
    return KILN_OK;
}

// A handler added between two steps: the kinds it wants count from now, not from the listener's next return (which sets
// the whole mask as before, and is the only place the mask narrows). Without this a hit on a new watcher's entity was
// held by the widened filter and then let go unannounced, because its kind was not in the mask yet.
void widen_interest(uint32_t mask) {
    if (!mask || !g_listener.load()) return;
    uint32_t old, next;
    bool began = false;
    {
        std::lock_guard lock(g_interest_mu);
        g_widened |= mask;
        old = g_interest.fetch_or(mask);
        next = old | mask;
        const bool hold = (next & (KILN_COMBAT_MASK(KILN_COMBAT_HURT) | KILN_COMBAT_MASK(KILN_COMBAT_HEAL) |
                                   KILN_COMBAT_MASK(KILN_COMBAT_KNOCKBACK))) != 0 &&
                          g_hits_ok;
        if (hold) began = !g_holding.exchange(true);
    }
    if (on_tick() && kc::damaged::wants_damage_capture(next)) kc::damage::capture_events(true);
    sync_mid_hooks();
    if (next == old) return;
    if (began) LOGI("holding entity hits for the listener (interest 0x%x, a handler was added)", next);
    else LOGI("listener interest 0x%x (a handler was added)", next);
}

KilnResult KILN_CALL t_hold_filter(const KilnEntity* entities, uint32_t count, uint32_t interest) {
    if (count > HoldFilter::kMax || (count && !entities)) return KILN_ERR_INVALID_ARGUMENT;
    {
        std::lock_guard lock(g_mu);
        // said only when it changes: it is pushed at every added subscription, whatever the event
        if (g_hold_filter.set(entities, count))
            LOGI("hold filter: %s (%llu hit(s) let through unheld so far)",
                 g_hold_filter.all() ? "every hit" : (std::to_string(g_hold_filter.size()) + " watched entit(ies)").c_str(),
                 static_cast<unsigned long long>(c_unheld.load()));
    }
    widen_interest(interest);
    return KILN_OK;
}

// ---- the Gate (creatureState): the writes with their caller's owner, journaled under it ----
KilnResult value_note(KilnOwner owner, KilnEntity e, const char* field, KilnGateKey* key, KilnContentValue* before) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t f = kc::gatebind::field_index(field);
    if (f != UINT32_MAX) kc::gatebind::value(e, f, key, before);
    return KILN_OK;
}
void value_noted(KilnOwner owner, KilnEntity e, const char* field, const KilnGateKey& key, const KilnContentValue& before, const char* source) {
    const uint32_t f = kc::gatebind::field_index(field);
    KilnGateKey k2{};
    KilnContentValue after{};
    if (f == UINT32_MAX || before.type == KILN_CV_NONE || !kc::gatebind::value(e, f, &k2, &after)) return;
    if (after.i == before.i) return;  // nothing changed: nothing to journal
    kc::gatebind::note_value(owner, f, key, before, after, source);
}
const char* attr_field(uint32_t id) {
    int slot = 0;
    const AttrPair* ap = attr_pair_of(id, &slot);
    if (!ap) return nullptr;
    switch (ap->p.kind) {
        case KILN_ATTR_HEALTH: return "health";
        case KILN_ATTR_STAMINA: return "attributes.stamina";
        case KILN_ATTR_MANA: return "attributes.mana";
        case KILN_ATTR_BODY_HEAT: return "attributes.bodyHeat";
        case KILN_ATTR_OXYGEN: return "attributes.oxygen";
        default: return nullptr;
    }
}
KilnResult t_set_health_by(KilnOwner owner, KilnEntity e, int32_t value, int32_t* applied) {
    KilnGateKey key{};
    KilnContentValue before{};
    if (KilnResult rc = value_note(owner, e, "health", &key, &before); rc != KILN_OK) return rc;
    const KilnResult rc = t_set_health(e, value, applied);
    if (rc == KILN_OK) value_noted(owner, e, "health", key, before, "Combat.SetHealth");
    return rc;
}
KilnResult t_heal_by(KilnOwner owner, KilnEntity e, int32_t amount, int32_t* healed) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    int32_t h = 0;
    const KilnResult rc = t_heal(e, amount, &h);
    if (healed) *healed = h;
    if (rc == KILN_OK) {
        int32_t cur = 0, max = 0;
        if (world() && registry()) read_health(world(), registry(), e, &cur, &max);
        kc::gatebind::note_heal(owner, e, amount, h, cur, "Combat.Heal");
    }
    return rc;
}
KilnResult attr_by(KilnOwner owner, KilnEntity e, uint32_t id, int32_t v, bool relative, KilnAttributeValue* out) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (out && out->size < sizeof(KilnAttributeValue)) return KILN_ERR_INVALID_ARGUMENT;
    const AttrPair* ap = nullptr;
    int slot = 0;
    if (KilnResult rc = attr_enter(id, true, &ap, &slot); rc != KILN_OK) return rc;
    if (ap->p.kind == shroud::kind) return attr_change_shroud(owner, e, v, relative, out);
    const char* field = attr_field(id);
    KilnGateKey key{};
    KilnContentValue before{};
    if (field) value_note(owner, e, field, &key, &before);
    const KilnResult rc = relative ? t_attribute_add(e, id, v, out) : t_attribute_set(e, id, v, out);
    if (rc == KILN_OK && field) value_noted(owner, e, field, key, before, relative ? "Attributes.Add" : "Attributes.Set");
    return rc;
}
KilnResult t_attribute_set_by(KilnOwner owner, KilnEntity e, uint32_t id, int32_t v, KilnAttributeValue* out) { return attr_by(owner, e, id, v, false, out); }
KilnResult t_attribute_add_by(KilnOwner owner, KilnEntity e, uint32_t id, int32_t d, KilnAttributeValue* out) { return attr_by(owner, e, id, d, true, out); }

// The binder's Ops over kiln.combat's own code (gate_binder.cpp; its writes are the Gate's, never noted again)
kc::gatebind::CombatSide combat_side() {
    kc::gatebind::CombatSide s;
    s.health = [](uint32_t e, KilnHealth* out) { out->size = sizeof *out; return t_health(e, out); };
    s.set_health = [](uint32_t e, int32_t v) { int32_t a = 0; return t_set_health(e, v, &a); };
    s.attr_get = [](uint32_t e, uint32_t kind, int32_t* out) -> KilnResult {
        KilnAttributeIds ids{};
        ids.size = sizeof ids;
        if (KilnResult rc = t_attribute_ids(kind, &ids); rc != KILN_OK) return rc;
        KilnAttributeValue v{};
        v.size = sizeof v;
        if (KilnResult rc = t_attribute_get(e, ids.current_id, &v); rc != KILN_OK) return rc;
        *out = v.current;
        return KILN_OK;
    };
    s.attr_set = [](uint32_t e, uint32_t kind, int32_t v) -> KilnResult {
        KilnAttributeIds ids{};
        ids.size = sizeof ids;
        if (KilnResult rc = t_attribute_ids(kind, &ids); rc != KILN_OK) return rc;
        return t_attribute_set(e, ids.current_id, v, nullptr);
    };
    s.god_has = [](uint32_t e) { return god_has(e); };
    s.god_holders = [](uint32_t e) {
        std::lock_guard lock(g_mu);
        auto it = g_god.find(e);
        if (it == g_god.end()) return false;
        return it->second.size() > it->second.count(kGateGodHolder);
    };
    s.god_gate = [](uint32_t e, int state) {
        int32_t cur = -1, max = 0;
        const bool readable = state == 1 && world() && registry() && read_health(world(), registry(), e, &cur, &max);
        std::lock_guard lock(g_mu);
        if (state == 1) {
            g_god[e].try_emplace(kGateGodHolder, GodHold{0, cur});
            if (readable) floors_for(e).try_emplace(e, cur);
        } else if (auto it = g_god.find(e); it != g_god.end()) {
            it->second.erase(kGateGodHolder);
            if (it->second.empty()) {
                g_god.erase(it);
                floors_for(e).erase(e);
            }
        }
        if (state == 0) g_god_off.insert(e);
        else g_god_off.erase(e);
        g_god_count.store(static_cast<uint32_t>(g_god.size()));
        g_god_off_count.store(static_cast<uint32_t>(g_god_off.size()));
    };
    s.damage = [](KilnOwner owner, const KilnDamageRequest* req, uint64_t* id) { return damage_impl(owner, req, id); };
    s.hit_status = [](uint64_t id, KilnHitStatus* out) { out->size = sizeof *out; return t_hit_status(id, out); };
    s.heal = [](uint32_t e, int32_t amount, int32_t* healed) { return t_heal(e, amount, healed); };
    return s;
}
// ---- kiln.combat.villagers (kiln_villager_guard.h) ----
KilnResult KILN_CALL vg_set_mode(KilnEntity e, uint32_t mode, uint32_t flags) {
    if (!e || mode > KILN_VILLAGER_DOWNED || (flags & ~KILN_VILLAGER_TARGETABLE)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_vg_on.load() || !g_vg_armed.load()) return KILN_ERR_UNAVAILABLE;
    if (!vguard::may_set(static_cast<uint8_t>(mode), g_vg_backstop.load())) return KILN_ERR_UNAVAILABLE;  // no backstop: no fight
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!villager_body(e)) return KILN_ERR_NOT_FOUND;
    return g_vg.set(e, static_cast<uint8_t>(mode), flags) ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}
uint32_t KILN_CALL vg_mode(KilnEntity e, uint32_t* flags) { return g_vg.mode(e, flags); }
uint32_t KILN_CALL vg_read_downed(KilnVillagerDowned* out, uint32_t capacity) {
    if (!out || !capacity || !on_tick()) return 0;
    std::vector<vguard::Downed> d(std::min<uint32_t>(capacity, 1024));
    const size_t n = g_vg.read(d.data(), d.size());
    for (size_t i = 0; i < n; ++i)
        out[i] = KilnVillagerDowned{d[i].entity, d[i].attacker, d[i].health_before, d[i].damage, d[i].health_after, 0, d[i].step};
    return static_cast<uint32_t>(n);
}
KilnResult KILN_CALL vg_status(KilnVillagerGuardStatus* out) {
    if (!out || out->size < sizeof(KilnVillagerGuardStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    *out = KilnVillagerGuardStatus{};
    out->size = size;
    out->on = g_vg_on.load(), out->armed = g_vg_armed.load(), out->backstop = g_vg_backstop.load();
    out->records = static_cast<uint32_t>(g_vg.size());
    out->dropped_on = c_vg_drop_on.load(), out->dropped_by = c_vg_drop_by.load(), out->clamped = c_vg_clamped.load();
    out->floors = c_vg_floors.load(), out->backstops = c_vg_backstops.load(), out->downed_lost = g_vg.lost();
    const std::string detail = g_vg_on.load() ? (on_tick() ? g_vg_detail : std::string()) : g_vg_off;
    std::snprintf(out->detail, sizeof out->detail, "%s", detail.c_str());
    return KILN_OK;
}
// ---- kiln.attributes (since 0.2.0-dev.32.37): any attribute of any entity by id -----------------------------------
// The index (checked against the game's registry at resolve) maps the id to its group and slot; an id it lacks asks the game's
// registry (AttrFind). The group gives the component and value type. The entity's component is looked up now, by id: a
// despawned entity has none (NOT_FOUND); an id the game has given to a new entity reads that one, as every entity-id read does.
// Cost: a binary search over ~307 ids, then one getComponent call; read_many keeps each group's component for the call.
struct AttrComp {  // one group's component of the entity, kept for one read_many call
    uint32_t root = 0;
    KilnResult rc = KILN_OK;
    int32_t* values = nullptr;
    uint8_t n = 0;
};
constexpr size_t kAttrCompCache = 8;

KilnResult attrs_read_one(KilnEntity e, uint32_t id, KilnAttributeRead* out, AttrComp* cache = nullptr) {
    const uint32_t size = out->size;
    *out = KilnAttributeRead{};
    out->size = size;
    out->id = id;
    uint32_t root = 0;
    uint16_t slot = 0;
    const AttrGroupInfo* g = nullptr;
    if (const attr::IndexEntry* ie = attr::find_in_index(g_attr_index, id)) {
        g = &g_attr_groups[ie->group];
        root = g->root, slot = ie->slot;
    } else {
        if (!attr_lookup(registry(), id, &root, &slot)) return KILN_ERR_INVALID_ARGUMENT;
        for (const AttrGroupInfo& x : g_attr_groups)
            if (x.root == root) {
                g = &x;
                break;
            }
    }
    if (!g || slot >= g->count) return KILN_ERR_INVALID_ARGUMENT;  // a root the resource did not list: not an attribute Kiln can place
    AttrComp c;
    AttrComp* hit = nullptr;
    if (cache)
        for (size_t i = 0; i < kAttrCompCache && !hit; ++i)
            if (cache[i].root == root) hit = &cache[i];
    if (hit) {
        c = *hit;
    } else {
        c.root = root;
        uint64_t csize = 0;
        auto* comp = static_cast<uint8_t*>(component(world(), g->comp_hash, e, &csize));
        c.rc = comp && attr_values(comp, csize, root, &c.values, &c.n) ? KILN_OK : KILN_ERR_NOT_FOUND;
        if (cache) {  // the first free place, else the place root % 8 (an older group's component makes way)
            size_t at = root % kAttrCompCache;
            for (size_t i = 0; i < kAttrCompCache; ++i)
                if (cache[i].root == 0) {
                    at = i;
                    break;
                }
            cache[at] = c;
        }
    }
    if (c.rc != KILN_OK || slot >= c.n) return KILN_ERR_NOT_FOUND;
    int32_t raw = 0;
    if (!read_i32(c.values + slot, &raw)) return KILN_ERR_INTERNAL;
    out->root = root;
    out->slot = slot;
    out->type = g->type;
    out->component = g->comp_hash;
    std::memcpy(&out->bits, &raw, sizeof raw);
    out->value = attr::value_of(out->bits, g->type);
    return KILN_OK;
}

KilnResult attrs_enter() {
    if (!g_health_ok || !world() || !registry()) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (g_attr_state.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}

KilnResult KILN_CALL attrs_status(KilnAttributesStatus* out) {
    if (!out || out->size < sizeof(KilnAttributesStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    *out = KilnAttributesStatus{};
    out->size = size;
    const int state = g_attr_state.load(std::memory_order_acquire);
    out->ready = state == 1 && g_health_ok;
    out->groups = state == 1 ? g_attr_group_count.load(std::memory_order_relaxed) : 0;
    out->attributes = state == 1 ? g_attr_count.load(std::memory_order_relaxed) : 0;
    const char* why = !g_health_ok ? "the game's attribute registry did not resolve on this build (combat.health)"
                      : state == 0 ? "not read yet: the attribute groups are read when the first server world runs (none on a joined client)"
                      : state == 2 ? "the game's attribute resource could not be read on this build (kiln.log: \"attributes: off\")"
                                   : "";
    std::snprintf(out->detail, sizeof out->detail, "%s", why);
    return KILN_OK;
}

KilnResult KILN_CALL attrs_read(KilnEntity e, uint32_t id, KilnAttributeRead* out) {
    if (!out || out->size < sizeof(KilnAttributeRead)) return KILN_ERR_INVALID_ARGUMENT;
    if (KilnResult rc = attrs_enter(); rc != KILN_OK) return rc;
    return attrs_read_one(e, id, out);
}

KilnResult KILN_CALL attrs_read_many(KilnEntity e, const uint32_t* ids, uint32_t count, KilnAttributeRead* out, uint32_t* found) {
    if (found) *found = 0;
    if (count && (!ids || !out)) return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < count; ++i)
        if (out[i].size < sizeof(KilnAttributeRead)) return KILN_ERR_INVALID_ARGUMENT;
    if (KilnResult rc = attrs_enter(); rc != KILN_OK) return rc;
    AttrComp cache[kAttrCompCache];  // each group's component once per call
    uint32_t n = 0;
    for (uint32_t i = 0; i < count; ++i)
        if (attrs_read_one(e, ids[i], &out[i], cache) == KILN_OK) ++n;
    if (found) *found = n;
    return KILN_OK;
}

const KilnAttributesApi kAttributesTable = {{sizeof(KilnAttributesApi), KILN_ATTRIBUTES_VERSION}, &attrs_status, &attrs_read, &attrs_read_many};

const KilnVillagerGuardApi kGuardTable = {{sizeof(KilnVillagerGuardApi), KILN_VILLAGER_GUARD_VERSION}, &vg_set_mode, &vg_mode, &vg_read_downed, &vg_status};

KilnResult KILN_CALL t_hit_subscribe(KilnOwner owner,KilnInlineHitFn fn,void* user,KilnHandle* out) {
    if(out)*out=0;
    if(!owner || !fn || !out)return KILN_ERR_INVALID_ARGUMENT;
    if(kc::inlinehit::inside)return KILN_ERR_WRONG_THREAD;
    if(!g_inline_on.load() || g_inline_faulted.load())return KILN_ERR_UNAVAILABLE;
    try{return g_inline_callbacks.add(owner,fn,user,out);}catch(...){return KILN_ERR_INTERNAL;}
}
KilnResult KILN_CALL t_hit_unsubscribe(KilnOwner owner,KilnHandle handle) {
    if(!owner || !handle)return KILN_ERR_INVALID_ARGUMENT;
    try{return g_inline_callbacks.remove(owner,handle);}catch(...){return KILN_ERR_INTERNAL;}
}

const KilnCombatApi kTable = {
    {sizeof(KilnCombatApi), KILN_COMBAT_VERSION},
    &t_health, &t_set_health, &t_heal, &t_damage, &t_hit_status, &t_set_invulnerable_gated, &t_invulnerable,
    &t_release_owner, &t_set_listener, &t_status,
    &t_attribute_ids, &t_attribute_get, &t_attribute_set, &t_attribute_add,
    &t_hold_filter,  // since 0.2.0-dev.27
    &t_set_health_by, &t_heal_by, &t_attribute_set_by, &t_attribute_add_by,  // since 0.2.0-dev.32 round 3 (the Gate)
    &t_max_health_raise, &t_max_health_release, &t_max_health_get,          // since 0.2.0-dev.32.11
    &t_hit_subscribe, &t_hit_unsubscribe,
    &kc::environment::subscribe, &kc::environment::unsubscribe, &kc::environment::status,
    &t_drop_claim,  // since 0.2.0-dev.32.37
    &t_shroud_time_available, &t_restore_shroud_time_by,
};

// bugs-1206 (services/owner_retire.h, owner-retire-p1): the core revoked `owner`. Admission closes here, on the revoking
// thread (also inside a hit callback), never waiting: its hit and environment callbacks start no more, even in the step
// that is running, and its later hit_subscribe, environment_subscribe, max_health_raise and set_invulnerable answer
// KILN_ERR_REVOKED (their checks run under the locks the release takes). God mode, max-health raises and queued hits end
// at once on the tick thread outside a hit callback (they never wait); the drain (waiting for a callback still running)
// and, from another thread, the rest run as release_owner from a task posted to the tick thread, never here.
void owner_retired(KilnOwner owner) { t_release_owner(owner); }
void KILN_CALL owner_retiring(KilnOwner owner, void*) {
    kiln::retire::mark(owner);
    g_inline_callbacks.close_owner(owner);
    kc::environment::close_owner(owner);
    if (!kc::inlinehit::inside && g_api->on_tick_thread && g_api->on_tick_thread()) release_held(owner);
    if (!kiln::retire::defer<&owner_retired>(g_api, g_owner, owner))
        LOGW("owner %llu revoked: its hit callbacks are closed; the rest waits for release_owner (no task could be posted)",
             static_cast<unsigned long long>(owner));
}

// ============================================================================ boot ===============================

bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

void resolve() {
    cst("combat/actor.state", &E.actor_state);
    // The override layer of the game's state test; without it the raw state bits are read (as before).
    int64_t af = -1, on = -1, off = -1;
    if (feat("combat.actor_states") && gf::combat::actorStateTest::is_resolved() && cst("combat/actor.state_flags", &af) &&
        cst("combat/actor.state_on", &on) && cst("combat/actor.state_off", &off) && af > 0 && on > 0 && off > 0)
        E.actor_flags = af, E.actor_on = on, E.actor_off = off;
    LOGI("actor state: +0x%llx%s", static_cast<unsigned long long>(E.actor_state),
         E.actor_flags >= 0 ? " through the game's state test (override flag, on/off layers resolved)" : " raw bits (state test unresolved)");
    const bool singletons = g_api->size >= offsetof(KilnApi, singleton) + sizeof(void*) && g_api->singleton &&
                            g_api->server_world && feat("singletons");
    // the attribute layout the game's add-to-attribute reads (since 0.2.0-dev.32.16 captured: @combat/AttrAdd.layout,
    // inputs of combat.health): positive disp8 operands of those reads
    int64_t slot = -1, storage = -1, aflags = -1, count = -1;
    const auto disp8_pos = [](int64_t v) { return v >= 0 && v < 0x80; };  // a positive disp8 (x86-64 encoding)
    const bool attr_layout = cst("combat/attr.desc_slot", &slot) && cst("combat/attr.storage", &storage) &&
                             cst("combat/attr.flags", &aflags) && cst("combat/attr.count", &count) && disp8_pos(slot) &&
                             disp8_pos(storage) && disp8_pos(aflags) && disp8_pos(count);
    g_health_ok = feat("combat.health") && gf::items::attrFind::is_resolved() && gf::combat::attrAdd::is_resolved() &&
                  gf::world::getComponent::is_resolved() && singletons && attr_layout;
    if (g_health_ok) {
        E.attr_slot = slot, E.attr_storage = storage, E.attr_flags = aflags, E.attr_count = count;
        E.attr_min = (std::max)({int64_t{sizeof(uint32_t)}, storage + int64_t{sizeof(uint16_t)}, aflags + 1, count + 1});
    }
    int64_t size = 0, kind = 0, flags = 0, hc = 0;
    HitFields ent;  // the entity ids (captured: @combat/HitConclusion.entities, inputs of combat.hits; the struck child is an extra)
    g_hits_ok = g_health_ok && feat("combat.hits") && gf::combat::allocPendingHit::is_resolved() &&
                gf::combat::applyHit::is_resolved() && gf::combat::hitConclusion::is_resolved() &&
                gf::world::getEntityTransform::is_resolved() &&
                cst("combat/hits.pool", &E.hits_pool) && cst("combat/hits.count", &E.hits_count) &&
                cst("combat/hit.size", &size) && cst("combat/hit.kind", &kind) && cst("combat/hit.flags", &flags) &&
                cst("combat/hit.health_change", &hc) && E.hits_count == E.hits_pool + 8 &&
                // the fixed (uncaptured) fields sit between these; a different record means a different layout
                size == 0x150 && kind == 0x144 && flags == 0x98 && hc == 0xBC &&
                read_hit_fields(ent, size, [](const char* name, int64_t* v) { return cst(name, v); });
    if (g_hits_ok) H.size = size, H.kind = kind, H.flags = flags, H.health_change = hc, static_cast<HitFields&>(H) = ent;
    if (g_hits_ok && ent.part < 0) LOGW("the struck part of a hit is not found on this build: hits name their target instead, and hit shapes are off");
    g_deaths_ok = feat("combat.deaths") && cst("combat/evq.first", &E.evq_first) &&
                  cst("combat/evq.blocks", &E.evq_blocks) && cst("combat/evq.count", &E.evq_count) &&
                  cst("combat/evq.next", &E.evq_next) && cst("combat/evq.block_shift", &E.evq_shift) &&
                  E.evq_shift >= 8 && E.evq_shift <= 16 && E.actor_state > 0;
    // Falls, regeneration, attribute heals (mid points; docs/re/combat.md "Fall damage", "Regeneration").
    const uintptr_t ce = gf::world::currentEntityId::address();
    uintptr_t fall_eid = 0;
    const bool fall_eid_ok = g_api->symbol(KilnStr{"combat/FallEntityId", 19}, &fall_eid) == KILN_OK && fall_eid && fall_eid == ce;
    int64_t frame = 0, pct = -1, pct2 = -1;
    g_falls_ok = g_health_ok && feat("combat.falls") && ce != 0 &&
                 gf::combat::fallDamageInfliction::tap_fallCheck::is_resolved() &&
                 gf::combat::fallDamageInfliction::tap_fallStore::is_resolved() && fall_eid_ok &&
                 cst("combat/fall.frame", &frame) && cst("combat/fall.pct", &pct) && cst("combat/fall.pct2", &pct2) &&
                 pct == pct2 && pct == 0xC && frame >= 0x80 && frame <= 0xFF;
    if (g_falls_ok) {
        E.fall_frame = frame - 0x100;  // a negative rbp displacement (disp8)
        E.fall_pct = pct;
    }
    g_regen_ok = g_health_ok && feat("combat.regen") && ce != 0 && gf::combat::regenProgram::tap_regenAdd::is_resolved();
    g_attr_ok = g_health_ok && feat("combat.attr_heals") && gf::combat::changeAttributeValue::tap_attrChangeRecord::is_resolved();
    LOGI("resolved: falls %s, regeneration %s, attribute heals %s", g_falls_ok ? "on" : "OFF", g_regen_ok ? "on" : "OFF",
         g_attr_ok ? "on" : "OFF");
    LOGI("resolved: health %s, hits %s (record 0x%llx), deaths %s", g_health_ok ? "on" : "OFF",
         g_hits_ok ? "on" : "OFF", static_cast<unsigned long long>(size), g_deaths_ok ? "on" : "OFF");
}

bool log_mid(const gf::Subscription& sub, const char* what) {
    if (sub) return true;
    LOGE("mid hook %s failed (status %d)", what, sub.status());
    return false;
}

void sync_mid_hooks(bool force_disarm, bool fast_path) {
    if (force_disarm) g_tap_subs.unloading.store(true, std::memory_order_release);
    auto want_states = [&](bool& want_fall_check, bool& want_fall_store, bool& want_heal) {
        if (force_disarm || g_tap_subs.unloading.load(std::memory_order_acquire)) {
            want_fall_check = want_fall_store = want_heal = false;
            return;
        }
        const bool has_listener = g_listener.load(std::memory_order_acquire) != nullptr;
        const uint32_t interest = has_listener ? g_interest.load(std::memory_order_acquire) : 0u;
        // pending decisions before the restore count (fall_taps.h): never disarm fallStore under a worker's restore
        const kc::FallTapWant w = kc::want_fall_taps(
            g_falls_ok.load(std::memory_order_relaxed),
            (has_listener && (interest & KILN_COMBAT_MASK(KILN_COMBAT_FALL)) != 0) || rider_fall_armed(),
            g_tap_subs.fall_store_armed.load(std::memory_order_acquire),
            [] { return g_fall_pending.load(std::memory_order_acquire) != 0; },
            [] { return fall_restore_count() != 0; });
        want_fall_check = w.check;
        want_fall_store = w.store;
        want_heal = (g_regen_ok.load(std::memory_order_relaxed) || g_attr_ok.load(std::memory_order_relaxed)) &&
                    has_listener && (interest & KILN_COMBAT_MASK(KILN_COMBAT_HEAL)) != 0;
    };
    if (fast_path && !force_disarm) {
        bool want_fc = false, want_fs = false, want_h = false;
        want_states(want_fc, want_fs, want_h);
        if (want_fc == g_tap_subs.fall_armed.load(std::memory_order_acquire) &&
            want_fs == g_tap_subs.fall_store_armed.load(std::memory_order_acquire) &&
            want_h == g_tap_subs.heal_armed.load(std::memory_order_acquire))
            return;
    }
    std::lock_guard lock(g_tap_subs.mu);
    if (force_disarm) g_tap_subs.unloading.store(true, std::memory_order_release);
    bool want_fall_check = false, want_fall_store = false, want_heal = false;
    want_states(want_fall_check, want_fall_store, want_heal);

    // Fall taps: subscribe fallStore before fallCheck, unsubscribe fallCheck before fallStore, and keep fallStore
    // armed while any tl_fall_restore is still pending.
    // The Gate can disable a faulting tap while its handle is still held. Revoke the
    // rider capability immediately, without taking the subscription lock on a worker.
    const auto lost_fall_tap = [](KilnHandle) { g_falls_ok.store(false, std::memory_order_release); };
    if (want_fall_store && g_falls_ok.load(std::memory_order_relaxed) && !g_tap_subs.fall_store) {
        g_tap_subs.fall_store =
            gf::combat::fallDamageInfliction::tap_fallStore::modify<&hk_fall_store>(g_owner, 0, 0, "combat/FallStore", lost_fall_tap);
        if (!log_mid(g_tap_subs.fall_store, "fall store")) g_falls_ok.store(false, std::memory_order_relaxed);
    }
    if (want_fall_check && g_falls_ok.load(std::memory_order_relaxed) && g_tap_subs.fall_store && !g_tap_subs.fall_check) {
        g_tap_subs.fall_check =
            gf::combat::fallDamageInfliction::tap_fallCheck::observe<&hk_fall_check>(g_owner, 0, 0, "combat/FallCheck", lost_fall_tap);
        if (!log_mid(g_tap_subs.fall_check, "fall check")) {
            if (fall_restore_count() == 0) g_tap_subs.fall_store.reset();
            g_falls_ok.store(false, std::memory_order_relaxed);
        }
    }
    if (!want_fall_check && g_tap_subs.fall_check) g_tap_subs.fall_check.reset();
    if (!want_fall_store && g_tap_subs.fall_store) g_tap_subs.fall_store.reset();

    // Heal taps: only armed while KILN_COMBAT_HEAL has subscribers.
    if (want_heal && g_regen_ok.load(std::memory_order_relaxed) && !g_tap_subs.regen_add) {
        g_tap_subs.regen_add = gf::combat::regenProgram::tap_regenAdd::modify<&hk_regen>(g_owner, 0, 0, "combat/RegenAdd");
        if (!log_mid(g_tap_subs.regen_add, "regeneration add")) g_regen_ok.store(false, std::memory_order_relaxed);
    } else if (!want_heal && g_tap_subs.regen_add) {
        g_tap_subs.regen_add.reset();
    }
    if (want_heal && g_attr_ok.load(std::memory_order_relaxed) && !g_tap_subs.attr_record) {
        g_tap_subs.attr_record =
            gf::combat::changeAttributeValue::tap_attrChangeRecord::observe<&hk_attr>(g_owner, 0, 0, "combat/AttrChangeRecord");
        if (!log_mid(g_tap_subs.attr_record, "attribute change record")) g_attr_ok.store(false, std::memory_order_relaxed);
    } else if (!want_heal && g_tap_subs.attr_record) {
        g_tap_subs.attr_record.reset();
    }

    g_tap_subs.fall_armed.store(static_cast<bool>(g_tap_subs.fall_check), std::memory_order_release);
    g_tap_subs.fall_store_armed.store(static_cast<bool>(g_tap_subs.fall_store), std::memory_order_release);
    g_tap_subs.heal_armed.store(static_cast<bool>(g_tap_subs.regen_add) || static_cast<bool>(g_tap_subs.attr_record),
                                std::memory_order_release);
}

void install_mid_hooks() {
    LOGI("mid hooks: lazy (fall_damage_infliction %s, health_recharge %s, changeAttributeValue %s)",
         g_falls_ok.load(std::memory_order_relaxed) ? "ready" : "off",
         g_regen_ok.load(std::memory_order_relaxed) ? "ready" : "off",
         g_attr_ok.load(std::memory_order_relaxed) ? "ready" : "off");
}

bool install_hooks() {
    if (!g_hits_ok) return false;
    auto c_after = gf::combat::hitConclusion::after<&on_conclusion_after>(g_owner, 0, 0, "combat/HitConclusion");
    auto c_before = c_after ? gf::combat::hitConclusion::before<&on_conclusion_before>(g_owner, 0, 0, "combat/HitConclusion")
                            : gf::Subscription{};
    if (!c_before || !c_after) {
        LOGE("hooking impact_hit_conclusion failed (before %d, after %d)", c_before.status(), c_after.status());
        return false;
    }
    auto a_after = gf::combat::applyHit::after<&on_apply_hit_after>(g_owner, 0, 0, "combat/ApplyHit");
    auto a_before = a_after ? gf::combat::applyHit::before<&on_apply_hit_before>(g_owner, 0, 0, "combat/ApplyHit")
                            : gf::Subscription{};
    if (!a_before || !a_after) {
        LOGE("hooking applyHitToEntity failed (before %d, after %d)", a_before.status(), a_after.status());
        return false;  // RAII rolls back impact_hit_conclusion too: both or neither, as before
    }
    c_before.detach();
    c_after.detach();
    a_before.detach();
    a_after.detach();
    auto hit_after = gf::combat::alreadyHit::after<&on_already_hit_after>(g_owner, 0, 0, "combat/AlreadyHit");
    if (hit_after)
        hit_after.detach();
    else
        LOGE("hooking alreadyHit failed (%d): with a hit handler, one blow of an attack that hits once can land twice", hit_after.status());
    return true;
}

// Row combat.villager_guard (kiln.content makes villager combat bodies only while it is on: its boot prepare reads it,
// after every on_ready).
void report_vg_row() {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, std::strlen(KILN_CAPS_SERVICE)}, 1));
    if (!caps || !caps->report) return;
    static const char kRow[] = "combat.villager_guard";
    const bool on = g_vg_on.load();
    const std::string text = on ? "lethal hits on villagers with a combat body leave 1 health" : g_vg_off;
    caps->report(g_owner, KilnStr{kRow, sizeof kRow - 1}, on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 on ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING, KilnStr{text.data(), text.size()});
}

// ============================================================================ reflected layouts (on_ready) =======
// Since 0.2.0-dev.32.16: what kiln.combat writes or tests that the build's reflection (kiln.types) describes is read
// here, once, before the game runs (on_ready precedes the game's entry point): Kiln's WorldTransform view, the two
// transforms of a damage request's HitCandidate and the HitEventFlags bits it sets or reports. A name the build lacks
// turns off only what needs it, with a kiln.log line; nothing falls back to a compiled value.

void resolve_reflected() {
    const KilnTypesApi* T = g_types_api;
    std::string why;
    E.transform_ok = check_transform_layout(T, &why);
    if (!E.transform_ok) LOGW("transforms: off (%s): damage requests refuse and events carry no position", why.c_str());
    HB = hit_bits(T);
    why.clear();
    ML = check_material_layout(T, H.size, &why);
    if (!ML.ok) LOGW("hit materials: off (%s): events carry none and writes do nothing", why.c_str());
    why.clear();
    if (!HB.killing_blow || !HB.healing || !HB.force_interrupt)
        LOGW("hit flags: keen::ecs::HitEventFlags lacks %s%s%s on this build (kiln.types): damage requests that need one refuse; "
             "events report lethal hits without the KillingBlow bit; a pet's rule counts every hit as an interrupt",
             HB.killing_blow ? "" : "WasKillingBlow ", HB.healing ? "" : "WasHealing ", HB.force_interrupt ? "" : "ForceInterrupt");
    // after combat.hits' own check (resolve()): without the feature sigdb's reason stands, and damage() refuses on it
    if (g_hits_ok) {
        why.clear();
        DL = check_damage_layout(T, E.transform_ok, H.size, &why);
        if (!DL.ok) LOGW("damage requests: off (%s)", why.c_str());
    }
    why.clear();
    PL = check_part_layout(T, &why);
    if (!PL.ok) LOGW("hits on parts of a creature: %s: while a mod's handler has a hit on a part, the whole creature counts as hit by it", why.c_str());
    // a joined client's replicated health (the creatureState binder's replica reads): the build's NetworkHealth
    why.clear();
    const bool net_health = check_view(T, "keen::ecs::NetworkHealth", sizeof(cstate::NetworkHealth),
                                       {{"health", offsetof(cstate::NetworkHealth, current), sizeof(uint32_t)},
                                        {"healthMax", offsetof(cstate::NetworkHealth, max), sizeof(uint32_t)}},
                                       &why);
    kc::gatebind::set_network_health(net_health);
    if (!net_health && kc::gatebind::registered())
        LOGW("replicated health: off (%s): a joined client reads no creature's health through creatureState", why.c_str());
    LOGI("reflected: WorldTransform %s; HitEventFlags KillingBlow 0x%x, Healing 0x%x, ForceInterrupt 0x%x; damage record "
         "transforms %s (+0x%llx, +0x%llx)",
         E.transform_ok ? "matches" : "DIFFERS", HB.killing_blow, HB.healing, HB.force_interrupt, DL.ok ? "on" : "OFF",
         static_cast<unsigned long long>(DL.target_transform), static_cast<unsigned long long>(DL.source_transform));
}

void inline_caps() {
    static const KilnCapsApi* reported_caps = nullptr;
    static int reported_state = -1;  // -1 unreported, 0 unavailable, 1 available, 2 faulted
    const bool fault = g_inline_faulted.load(std::memory_order_acquire);
    const bool on = g_inline_on.load(std::memory_order_acquire) && !fault;
    const int state = fault ? 2 : (on ? 1 : 0);
    if (reported_caps && state == reported_state) return;
    const auto* caps = reported_caps ? reported_caps
        : static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(caps->report) || !caps->report) return;
    const char* text = fault ? "candidate copy/write faulted; inline hit changes are off until restart"
        : on ? "worker-safe snapshot and inline changes; entity hits only"
        : !g_inline_layout.why.empty() ? g_inline_layout.why.c_str()
        : "qualified hit hooks are unavailable";
    if (caps->report(g_owner, KilnStr{"combat.before_hit", 17}, on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                     on ? KILN_CAP_REASON_NONE : fault ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SYMBOL_MISSING,
                     KilnStr{text, std::strlen(text)}) == KILN_OK) {
        reported_caps = caps;
        reported_state = state;
    }
}

// The deaths program (kiln_combat_deaths): EntityDiedEvent through kiln.world, read in Pre (died_each).
void register_deaths() {
    if (!g_deaths_ok) return;
    // the event's own layout, by name (since 0.2.0-dev.32.16), and a record that fits the queue's blocks (evq.block_shift
    // is 8..16 here): without it no death is read
    if (std::string why; !died_layout(g_types_api, (int64_t{1} << E.evq_shift) - 8, &E.died_rec, &E.died_entity, &why)) {
        LOGW("%s: no death events", why.c_str());
        g_deaths_ok = false;
        return;
    }
    g_world_api = static_cast<const KilnWorldApi*>(
        g_api->service(KilnStr{KILN_WORLD_SERVICE, std::strlen(KILN_WORLD_SERVICE)}, 1));
    if (!g_world_api || g_world_api->header.size < sizeof(KilnWorldApi)) {
        LOGW("kiln.world is not available: no death events");
        g_deaths_ok = false;
        return;
    }
    static const KilnStr kEvents[] = {{"EntityDiedEvent", 15}};
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    d.name = KilnStr{"kiln_combat_deaths", 18};
    d.each = &died_each;
    d.events_in = KilnNames{kEvents, 1, 0};
    KilnHandle h = 0;
    if (KilnResult rc = g_world_api->register_program(g_owner, &d, &h); rc != KILN_OK) {
        LOGW("kiln.world refused program kiln_combat_deaths (%d): no death events", rc);
        g_deaths_ok = false;
        return;
    }
    g_died_program = h;
    g_died_slot = g_world_api->program_slot(h, KILN_SLOT_EVENT_IN, kEvents[0]);
    if (g_died_slot < 0) {
        LOGW("program kiln_combat_deaths: no events-in slot; no death events");
        g_deaths_ok = false;
        return;
    }
    LOGI("program kiln_combat_deaths registered through kiln.world (EntityDiedEvent in iterator slot %d)", g_died_slot);
}

// The revives program (since 0.2.0-dev.33.23): the same queue constants as deaths (combat.deaths) and the event's own
// layout by name; a program of its own, so that anything missing here leaves the death events on. Off: no REVIVED.
void register_revives() {
    g_revives_ok = false;
    if (!feat("combat.deaths") || E.evq_shift < 8 || E.evq_shift > 16 || E.evq_count < 0) {
        LOGW("revives: the event queue constants (combat.deaths) are not resolved: no revive events");
        return;
    }
    if (std::string why; !revived_layout(g_types_api, (int64_t{1} << E.evq_shift) - 8, &E.revived_rec, &E.revived_target,
                                         &E.revived_source, &why)) {
        LOGW("%s: no revive events", why.c_str());
        return;
    }
    if (!g_world_api) g_world_api = static_cast<const KilnWorldApi*>(
        g_api->service(KilnStr{KILN_WORLD_SERVICE, std::strlen(KILN_WORLD_SERVICE)}, 1));
    if (!g_world_api || g_world_api->header.size < sizeof(KilnWorldApi)) {
        g_world_api = nullptr;
        LOGW("kiln.world is not available: no revive events");
        return;
    }
    static const KilnStr kEvents[] = {{"RevivedPlayerEvent", 18}};
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    d.name = KilnStr{"kiln_combat_revives", 19};
    d.each = &revived_each;
    d.events_in = KilnNames{kEvents, 1, 0};
    KilnHandle h = 0;
    if (KilnResult rc = g_world_api->register_program(g_owner, &d, &h); rc != KILN_OK) {
        LOGW("kiln.world refused program kiln_combat_revives (%d): no revive events", rc);
        return;
    }
    g_revived_program = h;
    g_revived_slot = g_world_api->program_slot(h, KILN_SLOT_EVENT_IN, kEvents[0]);
    if (g_revived_slot < 0) {
        LOGW("program kiln_combat_revives: no events-in slot; no revive events");
        return;
    }
    g_revives_ok = true;
    LOGI("program kiln_combat_revives registered through kiln.world (RevivedPlayerEvent in iterator slot %d)", g_revived_slot);
}

// After the mods' declarations, loaders and World.Write. A dedicated server can load its mods
// only after registration closes, so waiting for the first subscription would lose their events.
void KILN_CALL register_blocks_and_parries(bool hit_event, bool parry_event) {
    KilnStr events[2];
    uint32_t count = 0;
    if (g_blocks_ok && hit_event) events[count++] = kGuardHit;
    if (g_parries_ok && parry_event) events[count++] = kGuardParry;
    if (g_blocks_ok && !hit_event) LOGW("no HitEvent in the server event map: no block events");
    if (g_parries_ok && !parry_event) LOGW("no ParryEvent in the server event map: no parry events");
    if (count) {
        const char* program = g_blocks_ok && hit_event ? "kiln_combat_blocks" : "kiln_combat_parries";
        KilnProgramDesc d{};
        d.size = sizeof d;
        d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY | KILN_PROGRAM_WORLD_SLOTS;
        d.name = KilnStr{program, std::strlen(program)};
        d.each = &guard_each;
        d.events_in = KilnNames{events, count, 0};
        if (KilnResult rc = g_world_api->register_program(g_owner, &d, &g_guard_program); rc != KILN_OK) {
            g_guard_program = 0;
            LOGW("kiln.world refused program %s (%d): no block or parry events", program, rc);
        } else {
            LOGI("program %s registered through kiln.world (%u guard event queues)", program, count);
        }
    }
    g_guard_registered.store(true, std::memory_order_release);
}

void prepare_guard_readers() {
    if (!g_guard_service) return;
    if (!g_world_api) g_world_api = static_cast<const KilnWorldApi*>(
        g_api->service(KilnStr{KILN_WORLD_SERVICE, std::strlen(KILN_WORLD_SERVICE)}, 1));
    if (!g_world_api || g_world_api->header.size < sizeof(KilnWorldApi)) {
        g_world_api = nullptr;
        LOGW("kiln.world is not available: no block or parry events");
        return;
    }
    if (!feat("combat.deaths") || E.evq_shift < 8 || E.evq_shift > 16 || E.evq_count < 0) {
        LOGW("blocks and parries: the event queue constants (combat.deaths) are not resolved: no such events");
        return;
    }
    const int64_t max_rec = (int64_t{1} << E.evq_shift) - 8;
    std::string why;
    if (!blocked_layout(g_types_api, max_rec, &E.blocked, &why)) {
        LOGW("%s: no block events", why.c_str());
    } else {
        if (!E.blocked.broken) LOGW("keen::ecs::HitEventFlags has no WasBlockBroken on this build: no block says its guard broke");
        g_blocks_ok = true;
    }
    why.clear();
    if (!parry_layout(g_types_api, max_rec, &E.parry, &why))
        LOGW("%s: no parry events", why.c_str());
    else
        g_parries_ok = true;
}

void KILN_CALL on_ready(void*) {
    if (!gf::bound()) gf::bind_from(g_api);
    // The hook captures and the reflected fields (including the fields declared on base classes) must agree
    // before subscribers can change a hit. The dump test checks the same pair of calls on each recorded build.
    g_inline_layout = kc::inlinehit::resolve(kiln::game_enum::types(g_api), static_cast<uint32_t>(H.size));
    if (g_inline_layout.ok && g_hits_ok)
        kc::inlinehit::agrees(g_inline_layout, H);
    const bool has_component = gf::world::getComponent::is_resolved();
    const bool has_template = gf::world::getTemplateComponent::is_resolved();
    if (g_inline_layout.ok) {
        if (!g_hits_ok) g_inline_layout.why = "qualified hit hooks are unavailable";
        else if (!has_component) g_inline_layout.why = "GetComponent is unavailable";
        else if (!has_template) g_inline_layout.why = "GetTemplateComponent is unavailable";
    }
    g_inline_on = g_hits_ok && has_component && has_template && g_inline_layout.ok;
    inline_caps();
    const auto*env_types=kiln::game_enum::types(g_api);uint32_t fog_width=0;
    g_env_fog_size=kiln::game_enum::type_size(env_types,"keen::ecs::EnvironmentSensor");
    g_env_death=kiln::game_enum::value(env_types,"keen::FogType","Death");
    g_env_fog=g_env_death>=0 && g_env_death<=255 && kiln::game_enum::field(env_types,"keen::ecs::EnvironmentSensor","fogType",&g_env_fog_at,&fog_width) &&
        fog_width==1 && g_env_fog_at<g_env_fog_size;
    kc::environment::ready(g_api,g_owner,&environment_read,g_health_ok);
    // the factions the shelter's and the villager guard's rules compare (factions.h), by name from the build's reflection,
    // before either reads them (since 0.2.0-dev.32.16); a missing name turns off the shelter (its on_ready) and the guard
    kc::game_factions() = read_factions(kiln::game_enum::types(g_api));
    if (g_vg_on.load() && !kc::game_factions().players_known()) {
        g_vg_on.store(false);
        g_vg_off = "the villager death guard cannot tell the players' side: " + factions_missing(kc::game_factions(), true);
        LOGW("villager guard: off (%s): kiln.content makes no villager combat body", g_vg_off.c_str());
        report_vg_row();
    }
    kc::gatebind::ready();
    kc::speed::on_ready();
    kc::hostility::on_ready();
    kc::shelter::on_ready();
    kc::modattr::on_ready();
    const auto* players = static_cast<const KilnPlayersApi*>(g_api->service(KilnStr{KILN_PLAYERS_SERVICE, std::strlen(KILN_PLAYERS_SERVICE)}, 1));
    KilnHandle players_sub = 0;
    if (players && players->header.size >= offsetof(KilnPlayersApi, subscribe) + sizeof(void*) && players->last_seq &&
        players->subscribe && players->subscribe(g_owner, &god_on_player, nullptr, &players_sub) == KILN_OK) {
        g_god_players = players;
        KilnHandle late = 0;
        g_after_roster = g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &after_roster, nullptr, &late) == KILN_OK;
        if (!g_after_roster) LOGW("could not schedule player health restoration after the roster check");
    } else
        LOGW("kiln.players is not here: god mode on a player id stays when the player leaves (mods end it at Players.Left)");
    char path[1024] = {};
    size_t len = 0;
    if (g_api->path(KILN_PATH_DATA, path, sizeof path - 32, &len) == KILN_OK) {
        std::string p(path, len);
        p += "\\kiln.combat\\watch-all";
        // p is UTF-8: a narrow Win32 call would read it in the ANSI code page
        std::wstring w(static_cast<size_t>(MultiByteToWideChar(CP_UTF8, 0, p.data(), static_cast<int>(p.size()), nullptr, 0)), L'\0');
        MultiByteToWideChar(CP_UTF8, 0, p.data(), static_cast<int>(p.size()), w.data(), static_cast<int>(w.size()));
        g_watch_all = GetFileAttributesW(w.c_str()) != INVALID_FILE_ATTRIBUTES;
        if (g_watch_all) LOGI("lab switch watch-all: RESPAWNED for every revived victim");
    }
    if (const auto* cc = static_cast<const KilnCreatureControlApi*>(
            g_api->service(KilnStr{KILN_CREATURE_CONTROL_SERVICE, std::strlen(KILN_CREATURE_CONTROL_SERVICE)}, 1));
        cc && cc->header.size >= offsetof(KilnCreatureControlApi, root_policy) + sizeof(cc->root_policy) && cc->root_policy)
        g_control.store(cc, std::memory_order_release);
    if (const auto* pets = static_cast<const KilnPetsApi*>(g_api->service(KilnStr{KILN_PETS_SERVICE, std::strlen(KILN_PETS_SERVICE)}, 1));
        pets && pets->header.size >= offsetof(KilnPetsApi, involved) + sizeof(pets->involved) && pets->hit_policy && pets->involved)
        g_pets.store(pets, std::memory_order_release);
    if (const auto* hs = static_cast<const KilnHitShapesInternalApi*>(
            g_api->service(KilnStr{KILN_HIT_SHAPES_INTERNAL_SERVICE, std::strlen(KILN_HIT_SHAPES_INTERNAL_SERVICE)},
                           KILN_HIT_SHAPES_INTERNAL_VERSION));
        hs && hs->header.version == KILN_HIT_SHAPES_INTERNAL_VERSION &&
        hs->header.size >= offsetof(KilnHitShapesInternalApi, lookup_part) + sizeof(hs->lookup_part) && hs->lookup_part)
        g_hit_shapes.store(hs, std::memory_order_release);
    g_spawn_api = static_cast<const KilnSpawnApi*>(
        g_api->service(KilnStr{KILN_SPAWN_SERVICE, std::strlen(KILN_SPAWN_SERVICE)}, 1));
    if (g_spawn_api && g_spawn_api->header.size < sizeof(KilnSpawnApi)) g_spawn_api = nullptr;
    if (const auto* ch = static_cast<const KilnWorldChangesInternalApi*>(
            g_api->service(KilnStr{KILN_WORLD_CHANGES_INTERNAL_SERVICE, sizeof(KILN_WORLD_CHANGES_INTERNAL_SERVICE) - 1},
                           KILN_WORLD_CHANGES_INTERNAL_VERSION));
        ch && ch->header.version == KILN_WORLD_CHANGES_INTERNAL_VERSION &&
        ch->header.size >= sizeof(KilnWorldChangesInternalApi) && ch->read)
        g_world_changes = ch;
    if (const auto* rows = static_cast<const KilnWorldOriginRowsApi*>(
            g_api->service({kWorldOriginScan, sizeof kWorldOriginScan - 1}, kWorldOriginScanVersion));
        rows && rows->base.header.version == kWorldOriginScanVersion &&
        rows->base.header.size >= sizeof(KilnWorldOriginRowsApi) && rows->positions)
        g_origin_rows = rows;
    g_types_api = static_cast<const KilnTypesApi*>(g_api->service(KilnStr{KILN_TYPES_SERVICE, std::strlen(KILN_TYPES_SERVICE)}, 1));
    if (g_types_api && g_types_api->header.size < offsetof(KilnTypesApi, type_enum) + sizeof(void*)) g_types_api = nullptr;
    resolve_reflected();  // before the game runs: transforms, damage record transforms, hit flag bits
    g_assets_api = static_cast<const KilnAssetsApi*>(g_api->service(KilnStr{KILN_ASSETS_SERVICE, std::strlen(KILN_ASSETS_SERVICE)}, 1));
    if (g_assets_api && g_assets_api->header.size < offsetof(KilnAssetsApi, resource_list) + sizeof(void*)) g_assets_api = nullptr;
    LOGI("attributes: kiln.types %s, kiln.assets %s", g_types_api ? "found" : "MISSING", g_assets_api ? "found" : "MISSING");
    g_changes = kiln_component_changes_find(g_api);  // 07 S7: Kiln's own attribute writes are named in component watches
    register_deaths();
    register_revives();
    prepare_guard_readers();
}


}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < offsetof(KilnApi, register_service) + sizeof(void*))
        return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    E.owner = owner;
    gf::bind_from(api);
    info->id = KilnStr{kName, std::strlen(kName)};
    info->version = KilnStr{"1", 1};
    info->on_ready = &on_ready;
    info->on_unload = [](void*) {
        kiln::retire::shut_down();  // bugs-1206: no owner-retiring task runs after this
        sync_mid_hooks(true);
        g_inline_on = false; g_inline_callbacks.close(); kc::environment::shutdown();
    };
    static const KilnGuardReadersApi readers{{sizeof(KilnGuardReadersApi), 1}, &register_blocks_and_parries};
    constexpr char guard_service[] = KILN_GUARD_READERS_SERVICE;
    g_guard_service = api->register_service(owner, {guard_service, sizeof guard_service - 1}, &readers) == KILN_OK;
    if (!g_guard_service) LOGW("cannot publish the guard readers: no block or parry events");
    resolve();
    if (g_hits_ok && !install_hooks()) g_hits_ok = false;
    install_mid_hooks();
    if (g_falls_ok) {
        static const KilnRiderFallCombatApi table{{sizeof(KilnRiderFallCombatApi), KILN_RIDER_FALL_VERSION},
            []() -> bool {
                return g_rider_fall.load(std::memory_order_acquire) && g_falls_ok.load(std::memory_order_acquire) &&
                       !g_tap_subs.unloading.load(std::memory_order_acquire);
            },
            []() -> bool {
                // A listener removal can be between dropping the taps and publishing its flags.
                // Serialize admission with that decision before promising protection to a rider.
                sync_mid_hooks(false, false);
                return table.ready() && g_tap_subs.fall_armed.load(std::memory_order_acquire) &&
                       g_tap_subs.fall_store_armed.load(std::memory_order_acquire);
            }};
        constexpr const char name[] = KILN_RIDER_FALL_COMBAT_SERVICE;
        api->register_service(owner, {name, sizeof name - 1}, &table);
    }
    if (g_hits_ok) LOGI("hooked impact_hit_conclusion %p and applyHitToEntity %p",
                        reinterpret_cast<void*>(gf::combat::hitConclusion::address()),
                        reinterpret_cast<void*>(gf::combat::applyHit::address()));
    KilnHandle h = 0;
    if (KilnResult rc = api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h); rc != KILN_OK) return rc;
    // A hosting client destroys its server world when the player leaves (menu, another server); a core without world
    // events still gets the reset at the next world's first Pre (a new world pointer).
    KilnHandle wh = 0;
    const KilnResult wrc = api->size >= offsetof(KilnApi, subscribe_world) + sizeof(void*) && api->subscribe_world
                               ? api->subscribe_world(owner, &on_world_event, nullptr, &wh)
                               : KILN_ERR_UNAVAILABLE;
    if (wrc != KILN_OK) LOGI("no world events (rc %d): per-world state resets when a new server world starts", wrc);
    kc::speed::boot(api, owner);  // kiln.combat.speed (action speed): its own table, links only once a rate is set
    kc::gatebind::boot(api, owner, combat_side());  // the Gate's creatureState kind (no Gate on this core: nothing)
    g_mh_stamps.init(api);  // max health: kiln.spawn's identity stamps (looked up when first asked)
    kc::hostility::boot(api, owner);  // kiln.combat.hostility (player against player): attaches only once a pair is hostile
    // the villager guard: on with the hit hook and the health functions; kiln.content makes no villager combat body without it
    g_vg_on.store(g_hits_ok && g_health_ok);
    if (!g_vg_on.load())
        g_vg_off = std::string("the villager death guard needs the hit hook and the health functions: ") +
                   (!g_health_ok ? "combat.health" : "combat.hits") + " did not resolve on this build";
    report_vg_row();  // again at on_ready when the build lacks a faction the guard compares (factions.h)
    api->register_service(owner, KilnStr{KILN_VILLAGER_GUARD_SERVICE, std::strlen(KILN_VILLAGER_GUARD_SERVICE)}, &kGuardTable);
    // kiln.attributes (0.2.0-dev.32.37): any attribute by id; answers UNAVAILABLE until the first server world reads the groups
    api->register_service(owner, KilnStr{KILN_ATTRIBUTES_SERVICE, std::strlen(KILN_ATTRIBUTES_SERVICE)}, &kAttributesTable);
    // the shelter (kiln.combat.shelter, row combat.shelter): the villager guard's civilian path for players, on the same hook
    kc::shelter::boot(api, owner, g_hits_ok);
    // kiln.combat.modattr (0.2.0-dev.32.37): mods' own attributes; attaches to the attribute natives once one is defined
    kc::modattr::boot(api, owner);
    // kiln.combat.damage (0.2.0-dev.32.9, kiln#174): the end of the game's damage computation; links only with a handler
    kc::damage::boot(api, owner, g_hits_ok, &damage_pending_index);
    // kiln.combat.release (0.2.0-dev.32.37): a shot's projectile count and spread; links only with a handler
    kc::release::boot(api, owner);
    kc::cast::boot(api, owner);  // kiln.combat.cast: links only once a Spells handler is set
    // kiln.combat.resources (0.2.0-dev.32.37): usage costs and regeneration rates; links only with a handler
    kc::res::boot(api, owner);
    if (!kiln::retire::attach(api, owner, &owner_retiring)) LOGI("kiln.hooks has no owner cleanup: a revoked owner's subscriptions stay");
    // Published even when parts are off on this build: those functions return KILN_ERR_UNAVAILABLE, status() says so.
    return api->register_service(owner, KilnStr{KILN_COMBAT_SERVICE, std::strlen(KILN_COMBAT_SERVICE)}, &kTable);
}
