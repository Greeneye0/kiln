// SPDX-License-Identifier: MIT
// kiln.gameplay internals. Engine facts come from sigdb/symbols/server.d/gameplay.json; docs/re/gameplay.md has the
// evidence for each.
#pragma once
#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include "kiln_api.h"
#include "craft_phase.h"
#include "services/kiln_gameplay.h"
#include "event_layout.h"

namespace kiln::gate { class UseCounter; }

namespace kg {
std::recursive_mutex& hooks_publication();
bool hooks_request(uint32_t groups, KilnOwner owner);
bool hooks_installed(uint32_t group);
void hooks_poll();
// A no-world moment (a client's menu frame): groups refused during play for unchecked threads go in now.
void hooks_poll_no_world();
// Asks for hooks_poll_no_world calls at no-world moments (the UI tick of a game client); false where the process has
// none (a dedicated server: the next server start). gameplay.cpp.
bool hooks_watch_no_world(bool on);
void hooks_init_control();
void hooks_world_started(bool world_notification=false);
bool hooks_interest(uint32_t mask, KilnOwner owner);
bool hooks_denies(uint32_t denies, KilnOwner owner);
void hooks_status(KilnGameplayStatus* status);

bool build_request(KilnOwner owner);
bool build_installed();
uint32_t build_state();
uint32_t build_mask();
std::string build_reason();
bool seh_build_target(uintptr_t target);


extern const KilnApi* g_api;
extern KilnOwner g_owner;

void logf(int level, const char* fmt, ...);
#define KG_E(...) ::kg::logf(KILN_LOG_ERROR, __VA_ARGS__)
#define KG_W(...) ::kg::logf(KILN_LOG_WARN, __VA_ARGS__)
#define KG_I(...) ::kg::logf(KILN_LOG_INFO, __VA_ARGS__)
#define KG_D(...) ::kg::logf(KILN_LOG_DEBUG, __VA_ARGS__)

inline KilnStr kstr(std::string_view s) { return KilnStr{s.data(), s.size()}; }
inline std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }

uint32_t fnv1a(std::string_view s, uint32_t h = 0x811c9dc5u);
inline uint32_t ecs_hash(std::string_view name) { return fnv1a(name, fnv1a("keen::ecs::")); }

inline double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }
int64_t m_to_fixed(double m);

// ---- engine layout (resolved at boot) ----
struct Layout {
    int64_t world_storage = -1;
    int64_t pending = -1, pending_count = -1, buffer_used = -1, buffer_stride = 24, record_size = -1;
    int64_t queues = -1, ev_cap = -1, ev_count = -1, ev_bits = -1, ev_keys = -1, ev_values = -1;
    int64_t op_player = -1, job_storage = -1;
    int64_t op_buildings = -1, op_layer = -1, dismantle_key = -1;
    int64_t arg_offset = -1, arg_base = -1, arg_stride = 24;
    // the terraforming call's owner (sigdb gameplay.terraform_owner, since 0.2.0-dev.32.37; terra_owner.h)
    int64_t terra_ctx_iter = -1, terra_iter_hier = -1, terra_hier_root = -1, terra_hier_perm = -1;
    // keen::TerraformingType's Add / Flatten / FlattenHorizontal (kiln.types, at on_ready; -1 not resolved): which range
    // argument a terraforming call's zone check uses (terra_owner.h)
    int64_t terra_kind_add = -1, terra_kind_flatten = -1, terra_kind_flatten_h = -1;
    int64_t tp_applied = 72, tp_find_ground = 73, tp_target_entity = 56;
    // discard actions (PlayerInput / ServerConsumedPlayerInput, captured in inventory_actions)
    int64_t pi_item_version = -1, pi_item_type = -1, pi_item_slot = -1, scpi_item = -1;
    int64_t pi_tr_version = -1, pi_tr_type = -1, pi_tr_slot = -1, scpi_tr = -1;
    // the craft core's phase flag (feature gameplay.craft_phase): an automated station's cycle is reported once
    CraftPhase craft_phase{};
};
extern Layout L;
// Pre publishes the server ECS storage identity for build hooks running on simulation workers.
inline std::atomic<uintptr_t> build_storage{0};

struct Fns {
    // Non-function code anchors inside PlaceProp and RandomSpawner:
    //  - place_prop_false: return-false exit inside PlaceProp (written to rip by tap_body on deny)
    //  - spawner_ret: return address anchor after RandomSpawner's call to QueueSpawn
    uintptr_t place_prop_false = 0;
    uintptr_t spawner_ret = 0, offer_distance_ret = 0;
};
extern Fns fn;

struct Features {
    bool intercept = false, queues = false, emit = false, craft = false, build = false, terraform = false,
         spawn = false, components = false, transforms = false, discard = false;
    bool terraform_owner = false;  // since 0.2.0-dev.32.37: unowned and explosion terraforming is checked too
};
extern Features F;

// Event hashes (FNV-1a-32 of "keen::ecs::<name>") and the sizes the game emits them with (checked per record).
struct EventIds {
    uint32_t craft_request, accept_offer, loot, pickup, accepted, declined, teleport, teleport_count;
};
extern EventIds H;

// ---- world ----
uintptr_t world();               // 0 before the first step
inline uintptr_t storage_of(uintptr_t w) { return w + static_cast<uintptr_t>(L.world_storage); }
extern uint64_t g_step;          // Pre passes with a world
extern std::atomic<bool> g_in_step;
// true while the game's sim step runs: from the last Pre subscriber (a late subscription of kiln.gameplay, after the
// managed host's) to kiln.gameplay's Post, which runs before the host's. Entity creations outside it are Kiln's.
extern std::atomic<bool> g_in_sim;

// ---- dispatch (gameplay.cpp) ----
bool has_subscribers(uint32_t kind);
// Runs subscribers; returns the final canceled state (flags & CANCELED). ev->flags is updated.
bool dispatch(KilnGameplayEvent* ev);
uint32_t subscriber_count();

struct Stats {
    uint64_t steps = 0, events_seen = 0, dispatched = 0, canceled = 0;
    std::atomic<uint64_t> denied{0};
    uint64_t hook_records = 0;
    std::atomic<uint64_t> spawns_replaced{0};  // natural spawns whose template a spawn_replace rule swapped
};
extern Stats S;

// ---- positions / components (tick thread; transform also from workers, guarded) ----
bool entity_position(KilnEntity e, KilnVec3* out);
void* component(KilnEntity e, uint32_t hash, uint32_t* size);  // tick thread

// ---- zones (zones.cpp) ----
// Zone sets are immutable snapshots; workers read the current one lock-free. Changes and the per-step refresh of the
// players allowed in each zone happen on the tick thread.
struct Zone {
    uint32_t id = 0;
    KilnOwner owner = 0;
    uint32_t deny = 0, shape = 0, flags = 0;
    KilnVec3 center{}, min{}, max{};
    double radius = 0;
    std::vector<uint64_t> allowed;
    std::string name;
    uint64_t allowed_mask = 0;  // player entities 1..64 allowed now (bit e-1)
    uint32_t kinds = KILN_GAMEPLAY_KIND_ALL;  // the hosts its INTERACT / LOOT / TRANSFER denies cover (kiln.gameplay.protect)
    double volume = 0;  // m^3, for KILN_GAMEPLAY_ZONE_SMALLEST_WINS (zone_rank.h; since 0.2.0-dev.32.16)
};
// any thread; 0 = allowed. `kind`: the host's KILN_GAMEPLAY_KIND_* for INTERACT / LOOT / TRANSFER (ALL = not known / any)
uint32_t zone_check(KilnEntity player, double x, double y, double z, uint32_t action, uint32_t kind = KILN_GAMEPLAY_KIND_ALL);
// since 0.2.0-dev.32.16: the first zone denying `action` to `player` that overlaps the sphere (touching counts); 0 = none;
// kZoneUndecided when the radius is not a finite positive number. A SMALLEST_WINS zone's deny is lifted only when the
// whole sphere lies inside a flagged zone that ranks before it (zone_rank::before) and does not refuse the action to the
// player; plain zones deny wherever they reach. Same threads as zone_check.
constexpr uint32_t kZoneUndecided = 0xffffffffu;
uint32_t zone_check_box(KilnEntity player, KilnVec3 lo, KilnVec3 hi, uint32_t action);
// since 0.2.0-dev.33.26 (kiln.internal.zone_box, include/kiln_zone_box.h): the zone that denies `player` one of the edit
// `actions` somewhere in the box, edges included; 0 = none; kZoneUndecided = refuse. Exact (but for rounding gaps
// between allowing zones), where zone_check_box above lifts a deny only when one smaller zone holds the whole box. Same
// threads as zone_check.
struct ZoneBoxWork {
    uint32_t zones = 0, pieces = 0;  // zones looked at; pieces of the box examined under SMALLEST_WINS zones
    uint32_t tests = 0;              // zones tested against those pieces: what the bound counts
    bool found = false;              // `at` is a point of the box where zone_check refuses
    KilnVec3 at{};
};
uint32_t zone_box_check(KilnEntity player, KilnVec3 lo, KilnVec3 hi, uint32_t actions, ZoneBoxWork* work = nullptr);
uint32_t zone_check_sphere(KilnEntity player, KilnVec3 center, double radius, uint32_t action);
KilnResult zone_set_kinds(uint32_t id, uint32_t kinds);  // tick thread
KilnOwner zone_owner(uint32_t id);  // any thread (the published snapshot); 0 = no such zone
// ---- the Gate (gameplay.cpp; lane G9, docs/kiln/services/worldstate.md) ----
// A zone's denial inside the game's code (worker threads): counted for the zone's owner, flushed as event:Gameplay zone
// writes at the next Pre. Lock-free.
void gate_zone_denied(uint32_t zone_id);
kiln::gate::UseCounter& zone_uses();  // zones.cpp: the zones' denials per owner, taken by gameplay.cpp's Pre flush
size_t zone_count();
bool zones_any(uint32_t action_mask);
void zones_refresh();     // Pre: resolve allowed players
void zones_retire();      // Post: free snapshots no worker can read any more
KilnResult zone_add(KilnOwner owner, const KilnGameplayZone* z, uint32_t* out);
KilnResult zone_update(uint32_t id, const KilnGameplayZone* z);
KilnResult zone_remove(uint32_t id);
bool zone_denies(KilnEntity player, KilnVec3 pos, uint32_t action, uint32_t* out_zone);
void zones_set_players_service(const void* players_api);

// ---- kiln.gameplay.protect (protect.cpp): kinds, protected objects, the actions that need no interaction ----
uint32_t object_check(KilnEntity player, KilnEntity entity, uint32_t action, uint32_t slot = 0xFFFFFFFFu);  // any thread
bool objects_any(uint32_t action_mask);  // any thread
// tick thread: object_check on an interaction's host, then on its parent (an offer on a sub-entity of the protected one)
uint32_t object_check_host(KilnEntity player, KilnEntity host, uint32_t action);
uint32_t kind_of(KilnEntity entity);     // tick thread
void protect_resolve();
void protect_set_services(const void* players_api, const void* spawn_api);
void protect_refresh();   // Pre, after zones_refresh and before intercept_pre: objects' liveness, owners, snapshot
void protect_pre();       // Pre, before discard_pre (a refused Destroy of another inventory's stack is no discard)
void protect_post();      // free snapshots no worker can read any more
void protect_world_reset();
KilnResult protect_register(KilnOwner owner);
KilnResult hammer_register(KilnOwner owner);  // hammer.cpp: kiln.gameplay.hammer (since 0.2.0-dev.32.16)
KilnResult offer_reach_register(KilnOwner owner);
void offer_reach_stop(bool server);
KilnResult grapple_register(KilnOwner owner);  // grapple.cpp: kiln.gameplay.grapple (33.x)

// ---- held client actions (protect.cpp; kiln_gameplay_protect.h "Held client actions", since 0.2.0-dev.32.18) ----
// held_input / held_decide's indices: the client actions judged from Kiln.Players' held copy.
enum HeldInput : uint32_t { kHeldTransfer, kHeldSort, kHeldDeposit, kHeldUpgrade, kHeldAltar, kHeldItem, kHeldCount };
struct ByteRange {
    int64_t from, to;  // PlayerInput offsets, [from, to)
};
// The Pre scan of player e found version `version` of `input` pending: true when held_decide judged it already (*cancel
// = that verdict: the scan marks a refusal consumed and posts nothing). judge_record keeps a verdict (held: held_decide's).
bool scan_skip_held(KilnEntity e, uint32_t input, uint32_t version, bool* cancel);
void judge_record(KilnEntity e, uint32_t input, uint32_t version, bool cancel, bool held);
// discards (intercept.cpp): the layout resolved (sigdb gameplay.discard); and a DISCARD subscriber listens
bool discard_on();
bool discard_wanted();
ByteRange discard_reads(bool transfer);  // the PlayerInput bytes a transfer's (or an item action's) discard reads
// A held transfer (transfer true) or item action, at its PlayerInput offsets: its DISCARD event when it is a Destroy
// (Trash). True: canceled. Nothing is written to the game.
bool discard_held(KilnEntity player, bool transfer, const uint8_t* pi);

// ---- pending events (intercept.cpp) ----
void intercept_pre();     // walk the pending buffers
void teleport_world_reset();
void teleport_pre();
void discard_pre();
void discard_status(uint64_t* seen, uint64_t* canceled);
void teleport_post();
KilnResult watch(KilnEntity e, bool on);
bool intercept_wanted();
void declined_check(const char* when);  // diagnostics: were Kiln's declines delivered as DeclinedInteraction?
void declined_reset();

// ---- hooks (hooks.cpp) ----
bool hooks_install();
void hooks_post();        // report what the hooks recorded this step
void hooks_set_spawn_service(const void* spawn_api);
KilnResult hooks_spawn_replace(KilnOwner owner, const uint8_t* from, const uint8_t* to, float chance);
uint32_t hooks_spawn_replace_clear(KilnOwner owner);
// since 0.2.0-dev.32.37: Kiln zones do not refuse the terraforming of impact entity `entity` for `steps` steps (0 ends
// it). Tick thread. UNAVAILABLE without gameplay.terraform_owner, BUFFER_TOO_SMALL past 256 at once.
KilnResult hooks_terraform_exempt(KilnOwner owner, KilnEntity entity, uint32_t steps);
uint32_t hooks_terraform_exempt_clear(KilnOwner owner);
void hooks_terraform_exempt_reset();  // the server world goes: its entity ids mean nothing in the next one
void hooks_set_impact_entity_for_test(uint32_t (*fn)(uintptr_t accessor));

// ---- every entity created / destroyed (entities.cpp) ----
bool entities_install();
bool entities_ready();
void entities_set_spawn_service(const void* spawn_api);
void entities_post();
KilnResult entity_filter(uint32_t categories);
void entities_status(uint64_t* joined, uint64_t* left, uint64_t* filtered, uint32_t* categories);

// ---- Kiln's own program (program.cpp) ----
void program_register(const void* world_api);
KilnResult inject(const KilnGameplayInject* r);
KilnResult component_change(KilnOwner owner, KilnEntity e, uint32_t hash, const void* data, uint32_t size, uint32_t op);
void program_world_reset();  // the server world went away: drop queued requests and component ownership
bool program_active();
uint16_t program_pid();  // engine id of kiln_gameplay (0 before its first emit)

// ---- recipes (recipes.cpp) ----
void recipes_init();
KilnResult recipe(uint32_t id, KilnGameplayRecipe* out);
KilnResult workshop_recipes(uint32_t workshop, uint32_t* out, uint32_t capacity, uint32_t* out_count);

// ---- SEH guards (seh.cpp; no C++ objects with destructors in these frames) ----
using WalkFn = void (*)(void* ctx);
bool seh_call(WalkFn f, void* ctx, unsigned long* code);
bool seh_subscriber(KilnGameplayFn f, KilnGameplayEvent* ev, void* user, uint32_t* verdict, unsigned long* code);
bool seh_get_component(uintptr_t world, uint32_t hash, uint32_t entity, void** ptr, uint32_t* size);
bool seh_get_transform(uintptr_t world, uint32_t entity, const int64_t** out);

}  // namespace kg
