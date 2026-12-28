// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.combat.speed: hooks for behaviour inside the game's own sequence clock and graph code, D7; the rates are Kiln.ActionSpeed's own values, not game data a mod writes)
// gate: raw-function checked speed/FollowUpTime mid-site scales rax (followUpTime) in actor_basics's SetActionOportunity store
// kiln.combat.speed (native/core/abi/services/kiln_action_speed.h; Kiln.ActionSpeed in Kiln.Combat): per-player speed of
// attacks and actions. Published by kiln-combat.dll next to kiln.combat, kept apart from the hit and fall code.
//
// Mechanism (docs/re/action-speed.md):
//  - four mid links through kiln.hooks, owned by kiln-combat: the sequence clock (CATT site 01 client / 02 server), the
//    graph binding (06), the graph evaluator's entry (09) and the bow parameters (10);
//  - kiln.world wraps (BEFORE and AFTER stages) on the programs those sites run in, in the server world, the client's
//    prediction storage and the client world: they mark the thread with the run (authority, prediction, presentation),
//    the program and the step, so a hook knows where it is. A hook outside a marked run does nothing;
//  - speed_core.h decides, with the effective rates Kiln.ActionSpeed set, the classified items (kiln.items' catalog,
//    or on a guest the server's list) and kiln.client's local player.
// Nothing is hooked while every rate is 1: the first table with another rate installs the links and wraps (once).
//
// The melee contact sampler (sampler_bind.h, sites 11-18; since 0.2.0-dev.31.31): five more mid links (hand slots,
// collider create and move, the cast's contact writer, the impact preparation) and three server-world wraps
// (server_update_animation_graph_slots_2, sequence_event_collider, impact_prepare), installed once, by the first table
// in which some player's melee rate is above 2.0; while none is, every sampler hook returns at once. Off with its
// reason when a site, a layout value or the reflection disagrees, when the backend is not Jolt, when a link or wrap is
// refused, or by kiln/config/combat.json {"meleeSampling": false}. Speed itself keeps working in every case.
//
// Weapon classes (since 0.2.0-dev.32.9, kiln#172): the game's own classes (ItemRegistryResource.weaponCategories, through
// kiln.assets and kiln.types; weapon_class.h) and each item's (ItemInfo.weaponCategoryReference), read once with the item
// catalog on a server or host; a guest gets both from the server. A class layer multiplies the kind's rate at the clock
// and the bow site (speed_core.h). Without kiln.assets or the reflection the classes are off with their reason and the
// kinds work as before.
//
// Item factors (since 0.2.0-dev.32.37): a third layer per item (the action's used item), the mods' (set_item_rates, from
// Kiln.ActionSpeed.SetItem) times the items registry's attackSpeed factor (kiln.internal.actionspeed v1,
// actionspeed_internal.h, published here for kiln-content's live back-end). A guest (kiln.client's session REMOTE) leaves
// its own registry factors out: its mods' layer is the server's effective one, sent by Kiln.ActionSpeed.
//
// Creature attack speed (since 0.2.0-dev.33.3, creature_speed.h; Kiln.CreatureAttackSpeed): the same three links (no other
// detour) also scale a creature's attack sequences in the server world, by a sparse table of creatures (entity, the body's
// incarnation from kiln.world's lifetime ledger, rate) and each creature's arsenal attacks (kiln.creatures' arsenal_of and
// arsenal_info, read here on the tick thread); a game client's client world plays the instances the authority scaled
// (exact sequence runtime id). Players are handed to the players' bodies unchanged.
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <limits>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "game_functions/combat.g.h"
#include "game_functions/world.g.h"
#include "kiln_api.h"
#include "kiln_hook.hpp"
#include "sampler_bind.h"
#include "speed_core.h"
#include "creature_speed.h"
#include "combo_core.h"
#include "reflected_view.h"
#include "weapon_class.h"
#include "actionspeed_internal.h"
#include "services/kiln_action_speed.h"
#include "services/kiln_assets.h"
#include "services/kiln_client.h"
#include "services/kiln_creatures.h"
#include "services/kiln_items.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"
#include "../world/kiln_world_lifetime_internal.h"

namespace kc::speed {
void boot(const KilnApi* api, KilnOwner owner);
void on_ready();
}  // namespace kc::speed

namespace kc::sampler::seh {  // sampler_seh.cpp
bool read(uintptr_t at, void* out, size_t n);
bool write(uintptr_t at, const void* in, size_t n);
}  // namespace kc::sampler::seh

namespace {
using namespace kc::speed;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnWorldApi* g_world = nullptr;
const KilnClientApi* g_client = nullptr;
const KilnItemsApi* g_items_api = nullptr;
const KilnTypesApi* g_types = nullptr;
const KilnAssetsApi* g_assets = nullptr;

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
#define LOGW(...) logf(KILN_LOG_WARN, "speed: " __VA_ARGS__)
#define LOGI(...) logf(KILN_LOG_INFO, "speed: " __VA_ARGS__)

// ---- state ----
RateTable g_rates;
ActionRecords g_records;
RangedTypes g_ranged;
Bindings g_bindings;
ItemKinds g_item_kinds;
WeaponClasses g_classes;
BowClasses g_bow_classes;
Counters g_counters;
Layout g_layout;
bool g_local_catalog = false;  // kiln.items' catalog classifies here (a server or a host): a guest's list is ignored
bool g_local_classes = false;  // the game's weapon classes were read here: a guest's list is ignored
std::string g_classes_why;     // why the weapon classes are off here (empty: on, or not tried yet)

namespace gf = kiln::gate::functions;
uint32_t g_parts = 0;
std::atomic<uint32_t> g_local_player{0};
std::atomic<bool> g_active{false};
// Keep a single idle check on Pre for ordinary speed and combo-only worlds.
std::atomic<bool> g_check_wraps{false};
std::atomic<uint32_t> g_wraps_bits{0};
std::mutex g_mu;  // activation, wraps, detail
std::string g_detail;
bool g_seq_on = false, g_graph_on = false, g_bow_on = false;

// ---- combo hand-over (since 0.2.0-dev.33.42): FollowUp.localExecutionTime scaling in actor_basics ----
ComboHandoverTable g_combo;
ComboCounters g_combo_counters;
kiln::MidHook2 g_follow_up;
uintptr_t g_follow_up_site = 0;
std::atomic<bool> g_follow_up_active{false};
bool g_follow_up_on = false;
std::string g_combo_detail;

thread_local Mark t_mark;

// ---- creature attack speed (creature_speed.h; since 0.2.0-dev.33.3) ----
namespace cs = kc::speed::creature;
cs::CreatureTable g_ctable;                // the authority's rows (tick thread writes, hooks read)
cs::Records g_crec_auth, g_crec_pres;      // per-run records: the server world's, the client world's
cs::RemoteInstances g_cremote;             // a joined client: the attack starts the server named
cs::CreatureBindings g_cbindings;
cs::CCounters g_ccounters;
cs::CLayout g_clayout;                     // set at on_ready, before any hook
std::atomic<uint32_t> g_cwraps{0};         // sim and graph marks both active for this world
std::atomic<uint32_t> g_cparts{0};         // KILN_CREATURE_SPEED_AUTHORITY | _PRESENTATION
const KilnCreaturesApi* g_creatures = nullptr;
const KilnWorldLifetimeInternalApi* g_lifetime = nullptr;
std::mutex g_cmu;                          // the rows as set and the table's last content (tick thread; status reads)
std::vector<KilnCreatureRate> g_crows;
std::vector<cs::RowInput> g_cinputs;
std::string g_cdetail;                     // why a creature part is off
bool g_clayered = false;                   // a Kiln arsenal may have changed under an existing GUID
bool g_cworld = false, g_cserver_pre = false, g_cclient_pre = false;  // registrations, immutable after boot
bool g_cdeps_checked = false;              // live creature service layouts, after every DLL has run on_ready

bool creatures_on() { return g_ctable.any() || g_cremote.any(); }

// kiln.world's ledger, for the clock: 1 this body, 0 another body or none, -1 no answer now
int ledger_alive(uint32_t entity, uint32_t incarnation) {
    const auto* l = g_lifetime;
    if (!l) return -1;
    uint32_t now = 0;
    const KilnResult rc = l->current(entity, &now);
    if (rc == KILN_OK) return now == incarnation ? 1 : 0;
    return rc == KILN_ERR_NOT_FOUND ? 0 : -1;
}

cs::CEnv cenv_now() {
    cs::CEnv e;
    e.bindings = &g_cbindings;
    const auto parts = g_cparts.load(std::memory_order_relaxed) & g_cwraps.load(std::memory_order_acquire);
    e.table = (parts & KILN_CREATURE_SPEED_AUTHORITY) ? &g_ctable : nullptr;
    e.authority = &g_crec_auth, e.presentation = &g_crec_pres;
    e.remote = (parts & KILN_CREATURE_SPEED_PRESENTATION) ? &g_cremote : nullptr;
    e.alive = &ledger_alive;
    e.L = g_clayout;
    e.presentation_on = (parts & KILN_CREATURE_SPEED_PRESENTATION) != 0;
    return e;
}

// ---- the melee sampler's state ----
namespace ks = kc::sampler;
ks::State g_sampler;            // per-player records, pending contacts, counters (fixed storage)
ks::SLayout g_slayout;
bool g_sampler_parts = false;   // resolved, layouts checked, not switched off: KILN_SPEED_SAMPLING can work here
bool g_sampler_on = false;      // its links are installed
std::atomic<bool> g_sampler_tried{false};
thread_local ks::CastScratch t_scratch;
std::atomic<unsigned long> g_cast_fault{0};

uint32_t entity_of(uintptr_t accessor) {
    if (!accessor) return 0;
    uint32_t out = 0;
    const auto r = gf::world::currentEntityId::call(g_owner, reinterpret_cast<void*>(accessor), &out);
    return (r.ok() && r.value) ? *static_cast<uint32_t*>(r.value) : 0;
}
uint32_t sampler_entity(uintptr_t accessor) { return entity_of(accessor); }
bool sampler_slot_to_world(ks::WorldXform* out, const void* slot, const void* origin) {
    const auto r = gf::combat::slotToWorld::call(g_owner, out, slot, origin);
    return r.ok() && r.value != 0;
}
bool sampler_cast(uintptr_t system, uint32_t impact, uint32_t source, uint32_t type, const ks::ShapeRef* shape,
                  const ks::CastPair* poses) {
    const auto r = gf::combat::castShape::call(g_owner, reinterpret_cast<void*>(system), impact, source, type, shape, poses);
    if (r.ok()) return true;
    g_cast_fault.store(1, std::memory_order_relaxed);  // the code itself: kiln.log's "game_functions: a call ... faulted" line
    return false;
}
bool sampler_jolt() {
    const auto r = gf::combat::collisionBackend::call(g_owner);
    return r.ok() && r.value != 0;
}

ks::SEnv sampler_env() {
    ks::SEnv e;
    e.rates = &g_rates;
    e.mark = t_mark;
    e.now_ms = static_cast<uint32_t>(GetTickCount64());
    e.read = &ks::seh::read, e.write = &ks::seh::write, e.entity_of = &sampler_entity;
    e.slot_to_world = &sampler_slot_to_world, e.cast = &sampler_cast, e.jolt = &sampler_jolt;
    return e;
}

Env env_now() {
    Env e;
    e.rates = &g_rates, e.records = &g_records, e.ranged = &g_ranged, e.bindings = &g_bindings, e.items = &g_item_kinds;
    e.bow_classes = &g_bow_classes;
    e.entity_of = &entity_of;
    e.local_player = g_local_player.load(std::memory_order_relaxed);
    e.mark = t_mark;
    e.now_ms = static_cast<uint32_t>(GetTickCount64());
    return e;
}

void hk_seq(const gf::combat::seqAdvance::tap_seqClock::Event& ev) {
    const bool players = g_rates.scaling();
    if (!players && !creatures_on()) return;
    KilnRegisters r{};
    r.rax = reinterpret_cast<uintptr_t>(ev.elapsedNsPtr);
    r.rbx = reinterpret_cast<uintptr_t>(ev.rowAccessor);
    r.rsi = reinterpret_cast<uintptr_t>(ev.actionSequenceServer);
    r.rdi = reinterpret_cast<uintptr_t>(ev.actionSequenceClient);
    // without creature rows seq_clock_all is seq_clock; a player always goes to seq_clock
    if (!players || !g_sampler_on || !g_rates.melee_fast())
        return cs::seq_clock_all(r, g_layout, env_now(), g_counters, cenv_now(), g_ccounters);
    const Env env = env_now();
    SeqSeen seen;
    cs::seq_clock_all(r, g_layout, env, g_counters, cenv_now(), g_ccounters, &seen);
    if (seen.kind == KILN_ACTION_MELEE) ks::record_step(g_sampler, seen, env.mark);
}
// the sampler's links: each returns at once while no melee rate is above 2.0
void hk_hand(const gf::combat::animGraphSlotsUpdate::tap_handSlots::Event& ev) {
    if (!g_rates.melee_fast()) return;
    KilnRegisters r{};
    r.r15 = reinterpret_cast<uintptr_t>(ev.rowAccessor);
    r.rsp = reinterpret_cast<uintptr_t>(ev.stackPtr);
    ks::hand_slots(r, g_slayout, sampler_env(), g_sampler);
}
void hk_create(const gf::combat::sequenceEventCollider::tap_colliderCreate::Event& ev) {
    if (!g_rates.melee_fast()) return;
    KilnRegisters r{};
    r.rcx = reinterpret_cast<uintptr_t>(ev.colliderSystem);
    r.rdx = ev.impact;
    r.r8 = ev.source;
    r.r9 = reinterpret_cast<uintptr_t>(ev.posePair);
    r.r14 = reinterpret_cast<uintptr_t>(ev.eventColliders);
    r.rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    ks::collider(r, g_slayout, sampler_env(), g_sampler, t_scratch, true);
}
void hk_move(const gf::combat::sequenceEventCollider::tap_colliderMove::Event& ev) {
    if (!g_rates.melee_fast()) return;
    KilnRegisters r{};
    r.rcx = reinterpret_cast<uintptr_t>(ev.colliderSystem);
    r.rsi = reinterpret_cast<uintptr_t>(ev.rowAccessor);
    r.r8 = reinterpret_cast<uintptr_t>(ev.currentPose);
    r.r14 = reinterpret_cast<uintptr_t>(ev.eventColliders);
    r.rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    ks::collider(r, g_slayout, sampler_env(), g_sampler, t_scratch, false);
}
void hk_writer(gf::combat::castShapeInner::tap_contactWriter::ModifyEvent& ev) {
    KilnRegisters r{};
    r.r13 = reinterpret_cast<uintptr_t>(ev.contactList);
    ks::contact_writer(r, t_scratch);  // a thread-local test: every stock cast passes it
    ev.contactList = reinterpret_cast<void*>(r.r13);
}
void hk_impact(const gf::combat::impactPrepareHelper::tap_impactContacts::Event& ev) {
    if (t_mark.program != kProgImpact || !g_sampler.pending.impacts()) return;
    KilnRegisters r{};
    r.rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    r.rsi = reinterpret_cast<uintptr_t>(ev.impactObj);
    ks::impact_contacts(r, g_slayout, sampler_env(), g_sampler);
}
void hk_bind(const gf::combat::graphWrap::tap_graphBind::Event& ev) {
    if (!g_rates.scaling() && !creatures_on()) return;
    KilnRegisters r{};
    r.rax = reinterpret_cast<uintptr_t>(ev.graphInstance);
    r.rbp = reinterpret_cast<uintptr_t>(ev.callerFrameBase);
    cs::graph_bind_all(r, g_layout, env_now(), cenv_now());
}
void hk_eval(gf::combat::graphEval::tap_entry::ModifyEvent& ev) {
    if (!g_rates.scaling() && !creatures_on()) return;
    KilnRegisters r{};
    r.rcx = reinterpret_cast<uintptr_t>(ev.instance);
    r.r8 = ev.pass;
    std::memcpy(r.xmm3.bytes, &ev.deltaSeconds, sizeof(float));
    cs::graph_eval_all(r, env_now(), g_counters, cenv_now(), g_ccounters);
    std::memcpy(&ev.deltaSeconds, r.xmm3.bytes, sizeof(float));
}
void hk_bow(const gf::combat::rangedWeaponUpdate::tap_bowTiming::Event& ev) {
    if (!g_rates.scaling()) return;
    KilnRegisters r{};
    r.rax = reinterpret_cast<uintptr_t>(ev.weaponParams);
    r.rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    r.r12 = reinterpret_cast<uintptr_t>(ev.rowAccessor);
    bow_timing(r, g_layout, env_now(), g_counters);
}

ComboEnv combo_env_now() {
    ComboEnv e;
    e.table = &g_combo;
    e.items = &g_item_kinds;
    e.entity_of = &entity_of;
    e.local_player = g_local_player.load(std::memory_order_relaxed);
    e.mark = t_mark;
    return e;
}

void hk_follow_up(KilnRegisters& r) {
    if (!g_combo.scaling()) return;
    follow_up_time(r, g_layout, combo_env_now(), g_combo_counters);
}

// ---- wraps: the runs ----
struct WrapSpec {
    uint32_t world_kind;   // the wrap's kind (PREDICTION wraps take the CLIENT directory's index)
    const char* program;
    uint8_t scope, prog;
    KilnHandle before = 0, after = 0;
    bool refused = false;  // permanently (logged once)
};
WrapSpec g_wraps[] = {
    {KILN_WORLD_SERVER, "actor_simulation_start", kAuthority, kProgSim},
    {KILN_WORLD_SERVER, "server_update_animation_graph_2", kAuthority, kProgGraph},
    {KILN_WORLD_SERVER, "server_player_ranged_weapon", kAuthority, kProgRanged},
    {KILN_WORLD_PREDICTION, "actor_simulation_start", kPrediction, kProgSim},
    {KILN_WORLD_PREDICTION, "server_update_animation_graph_2", kPrediction, kProgGraph},
    {KILN_WORLD_PREDICTION, "server_player_ranged_weapon", kPrediction, kProgRanged},
    {KILN_WORLD_CLIENT, "actor_client_play", kPresentation, kProgSim},
    {KILN_WORLD_CLIENT, "client_update_animation_graph_2", kPresentation, kProgGraph},
    // the melee sampler's (server world only: the authority samples, the guests see its hits)
    {KILN_WORLD_SERVER, "server_update_animation_graph_slots_2", kAuthority, kProgSlots},
    {KILN_WORLD_SERVER, "sequence_event_collider", kAuthority, kProgCollider},
    {KILN_WORLD_SERVER, "impact_prepare", kAuthority, kProgImpact},
    // combo hand-over's (server and prediction worlds: SetActionOportunity in actor_basics; since 0.2.0-dev.33.42)
    {KILN_WORLD_SERVER, "actor_basics", kAuthority, kProgBasics},
    {KILN_WORLD_PREDICTION, "actor_basics", kPrediction, kProgBasics},
};
bool sampler_wrap(const WrapSpec& w) { return w.prog == kProgSlots || w.prog == kProgCollider || w.prog == kProgImpact; }
bool combo_wrap(const WrapSpec& w) { return w.prog == kProgBasics; }

void KILN_CALL stage_before(KilnGameSlice* slice, void* user) {
    const auto* w = static_cast<const WrapSpec*>(user);
    t_mark = Mark{w->scope, w->prog, static_cast<uint32_t>(slice ? slice->step : 0)};
}
void KILN_CALL stage_after(KilnGameSlice*, void*) { t_mark = Mark{}; }

bool wraps_api() {
    return g_world && g_world->header.size >= offsetof(KilnWorldApi, game_wrap_info) + sizeof(void*) &&
           g_world->game_program_find && g_world->game_program_wrap && g_world->game_wrap_info;
}

bool wanted(const WrapSpec& w) {
    const bool client = g_api->side() == KILN_SIDE_CLIENT;
    if (w.world_kind != KILN_WORLD_SERVER && !client) return false;
    if (w.world_kind == KILN_WORLD_CLIENT && !(g_parts & KILN_SPEED_PRESENTATION)) return false;
    if (sampler_wrap(w)) return g_sampler_on;
    if (combo_wrap(w)) return g_follow_up_on && g_combo.scaling();
    if (w.prog == kProgRanged) return g_bow_on;
    return g_seq_on;
}

void sampler_off(const char* why) {
    // the links stay (a thread may be inside one); State.off makes each return at once
    g_sampler.off.store(true, std::memory_order_relaxed);
    g_sampler_parts = false;
    LOGW("melee sampling is off: %s (action speed itself keeps working)", why);
    g_detail += std::string("melee sampling: off, ") + why + "; ";
}

void refuse_creature_wrap(WrapSpec& w);

// Applies what can be applied for the world kinds whose directory is there now (any world thread outside programs).
void try_wraps() {
    if (!g_check_wraps.load() || !wraps_api()) return;
    std::lock_guard lock(g_mu);
    for (WrapSpec& w : g_wraps) {
        if (w.refused || (w.before && w.after) || !wanted(w)) continue;
        const uint32_t dir = w.world_kind == KILN_WORLD_PREDICTION ? KILN_WORLD_CLIENT : w.world_kind;
        const int32_t index = g_world->game_program_find(dir, KilnStr{w.program, std::strlen(w.program)});
        if (index < 0) continue;  // no live directory of that kind yet: the next Pre tries again
        // the BEFORE stage first in its chain, the AFTER stage last: the mark spans every other stage and the update
        KilnResult rc = w.before ? KILN_OK
                                 : g_world->game_program_wrap(g_owner, w.world_kind, index, KILN_WRAP_BEFORE, 1000000, &stage_before, &w, &w.before);
        if (rc == KILN_OK && !w.after)
            rc = g_world->game_program_wrap(g_owner, w.world_kind, index, KILN_WRAP_AFTER, 1000000, &stage_after, &w, &w.after);
        if (rc != KILN_OK && sampler_wrap(w)) {
            w.refused = true;
            LOGW("kiln.world refused the server wrap of %s (%d)", w.program, rc);
            g_sampler.off.store(true, std::memory_order_relaxed);
            g_sampler_parts = false;
            g_detail += std::string("melee sampling: off, the server wrap of ") + w.program + " was refused; ";
            continue;
        }
        if (rc != KILN_OK && combo_wrap(w)) {
            w.refused = true;
            const char* kind = w.world_kind == KILN_WORLD_SERVER ? "server" : "prediction";
            LOGW("kiln.world refused the %s wrap of %s (%d): combo hand-over is not applied in %s runs", kind, w.program, rc, kind);
            g_combo_detail += std::string("the ") + kind + " wrap of " + w.program + " was refused; ";
            continue;
        }
        if (rc != KILN_OK) {
            w.refused = true;
            if ((w.prog == kProgSim || w.prog == kProgGraph) && w.world_kind != KILN_WORLD_PREDICTION) {
                refuse_creature_wrap(w);
            }
            const char* kind = w.world_kind == KILN_WORLD_SERVER ? "server" : w.world_kind == KILN_WORLD_CLIENT ? "client" : "prediction";
            LOGW("kiln.world refused the %s wrap of %s (%d): %s runs of it are not scaled", kind, w.program, rc,
                 w.world_kind == KILN_WORLD_PREDICTION ? "the local player's predicted" : kind);
            g_detail += std::string("the ") + kind + " wrap of " + w.program + " was refused; ";
        }
    }
}

// Which world kinds have every wanted wrap active (game_wrap_info), for status().
uint32_t wrap_bits() {
    if (!wraps_api()) return 0;
    std::lock_guard lock(g_mu);
    uint32_t ok = 0x7, any = 0;
    for (const WrapSpec& w : g_wraps) {
        if (!wanted(w) || sampler_wrap(w) || combo_wrap(w)) continue;  // sampler and combo hand-over report in their own status
        any |= 1u << w.world_kind;
        bool on = w.before && w.after;
        for (KilnHandle h : {w.before, w.after}) {
            if (!on) break;
            KilnGameWrapInfo info{};
            info.size = sizeof info;
            on = g_world->game_wrap_info(h, &info) == KILN_OK && info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK;
        }
        if (!on) ok &= ~(1u << w.world_kind);
    }
    return ok & any;
}

uint32_t combo_wrap_bits() {
    if (!wraps_api()) return 0;
    std::lock_guard lock(g_mu);
    uint32_t ok = 0;
    for (const WrapSpec& w : g_wraps) {
        if (!combo_wrap(w) || !wanted(w)) continue;
        bool on = w.before && w.after;
        for (KilnHandle h : {w.before, w.after}) {
            if (!on) break;
            KilnGameWrapInfo info{};
            info.size = sizeof info;
            on = g_world->game_wrap_info(h, &info) == KILN_OK && info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK;
        }
        if (on) ok |= 1u << w.world_kind;
    }
    return ok;
}

KilnResult activate_combo() {
    {
        std::lock_guard lock(g_mu);
        // Re-read after taking the lock in case another writer replaced the table.
        if (!g_combo.scaling()) {
            g_check_wraps.store(g_active.load());
            return KILN_OK;
        }
        if (g_follow_up_active.load()) {
            if (!g_follow_up_on) return KILN_ERR_UNAVAILABLE;
            g_check_wraps.store(true);
            return KILN_OK;
        }
        if (!(g_parts & KILN_SPEED_COMBO_HANDOVER) || !(g_parts & KILN_SPEED_WRAPS) || !g_follow_up_site)
            return KILN_ERR_UNAVAILABLE;
        g_follow_up_on = g_follow_up.install_checked(g_api, g_owner, g_follow_up_site, &hk_follow_up, "speed/FollowUpTime");
        if (!g_follow_up_on) {
            LOGW("mid link speed/FollowUpTime could not be installed: combo hand-over times stay the game's until the next start");
            g_combo_detail += "the speed/FollowUpTime link could not be installed; ";
        }
        g_follow_up_active.store(true);
        if (g_follow_up_on) g_check_wraps.store(true);
        LOGI("combo hand-over active: speed/FollowUpTime %s (runs marked by actor_basics wraps)", g_follow_up_on ? "on" : "off");
    }
    try_wraps();
    return g_follow_up_on ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

// ---- activation (the first table with a rate other than 1) ----
bool log_tap_result(const gf::Subscription& sub, const char* label) {
    if (sub) return true;
    LOGW("mid link %s failed (status %d)", label, sub.status());
    return false;
}

KilnResult activate() {
    {
        std::lock_guard lock(g_mu);
        if (g_active.load()) return KILN_OK;
        if (!(g_parts & (KILN_SPEED_SEQUENCE | KILN_SPEED_BOW)) || !(g_parts & KILN_SPEED_WRAPS)) return KILN_ERR_UNAVAILABLE;
        if (g_parts & KILN_SPEED_SEQUENCE) {
            auto seq_sub = gf::combat::seqAdvance::tap_seqClock::observe(g_owner, &hk_seq, 0, KILN_GF_SUB_CHECKED, "speed/SeqClock");
            g_seq_on = log_tap_result(seq_sub, "speed/SeqClock");
            if (g_seq_on) {
                seq_sub.detach();
                if (g_parts & KILN_SPEED_GRAPH) {
                    auto bind_sub = gf::combat::graphWrap::tap_graphBind::observe(g_owner, &hk_bind, 0, KILN_GF_SUB_CHECKED, "speed/GraphBind");
                    auto eval_sub = bind_sub
                                        ? gf::combat::graphEval::tap_entry::modify(g_owner, &hk_eval, 0, KILN_GF_SUB_CHECKED, "speed/GraphEval")
                                        : gf::Subscription{};
                    g_graph_on = log_tap_result(bind_sub, "speed/GraphBind") && log_tap_result(eval_sub, "speed/GraphEval");
                    if (g_graph_on) bind_sub.detach(), eval_sub.detach();
                }
            }
        }
        if (g_parts & KILN_SPEED_BOW) {
            auto bow_sub = gf::combat::rangedWeaponUpdate::tap_bowTiming::observe(g_owner, &hk_bow, 0, KILN_GF_SUB_CHECKED, "speed/BowTiming");
            g_bow_on = log_tap_result(bow_sub, "speed/BowTiming");
            if (g_bow_on) bow_sub.detach();
        }
        if (!g_seq_on) g_detail += "the sequence clock link could not be installed; ";
        if ((g_parts & KILN_SPEED_GRAPH) && !g_graph_on) g_detail += "the graph links could not be installed; ";
        if ((g_parts & KILN_SPEED_BOW) && !g_bow_on) g_detail += "the bow link could not be installed; ";
        if (!g_seq_on || !g_graph_on) {
            g_cparts.store(0);
            std::lock_guard creature_lock(g_cmu);
            g_cdetail = "the sequence clock or graph links could not be installed";
        }
        g_active.store(true);
        g_check_wraps.store(true);
        LOGI("active: sequence clock %s, graph %s, bow timing %s (links owned by kiln-combat; runs marked by kiln.world wraps)",
             g_seq_on ? "on" : "off", g_graph_on ? "on" : "off", g_bow_on ? "on" : "off");
    }
    try_wraps();
    return g_seq_on || g_bow_on ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

// ---- the sampler's activation (the first table with a melee rate above 2.0), on the tick thread outside programs ----
void activate_sampler() {
    {
        std::lock_guard lock(g_mu);
        if (g_sampler_tried.exchange(true) || !g_sampler_parts) return;
        if (!(g_parts & KILN_SPEED_SEQUENCE) || !g_seq_on) {
            g_sampler_parts = false;
            g_detail += "melee sampling: off, it needs the sequence clock link; ";
            return;
        }
        if (!sampler_jolt()) {
            g_sampler_parts = false;
            LOGW("melee sampling is off: the game's collision backend is not Jolt here (speed/CollisionBackend)");
            g_detail += "melee sampling: off, the game's collision backend is not Jolt here; ";
            return;
        }
        // the writer and the impact link first (inert alone), then the hand capture, then the casts
        auto writer_sub = gf::combat::castShapeInner::tap_contactWriter::modify(g_owner, &hk_writer, 0, KILN_GF_SUB_CHECKED, "speed/ContactWriter");
        auto impact_sub = writer_sub
                              ? gf::combat::impactPrepareHelper::tap_impactContacts::observe(g_owner, &hk_impact, 0, KILN_GF_SUB_CHECKED, "speed/ImpactContacts")
                              : gf::Subscription{};
        auto hand_sub = impact_sub
                            ? gf::combat::animGraphSlotsUpdate::tap_handSlots::observe(g_owner, &hk_hand, 0, KILN_GF_SUB_CHECKED, "speed/HandSlots")
                            : gf::Subscription{};
        auto create_sub = hand_sub
                              ? gf::combat::sequenceEventCollider::tap_colliderCreate::observe(g_owner, &hk_create, 0, KILN_GF_SUB_CHECKED, "speed/ColliderCreate")
                              : gf::Subscription{};
        auto move_sub = create_sub
                            ? gf::combat::sequenceEventCollider::tap_colliderMove::observe(g_owner, &hk_move, 0, KILN_GF_SUB_CHECKED, "speed/ColliderMove")
                            : gf::Subscription{};
        const bool ok = log_tap_result(writer_sub, "speed/ContactWriter") &&
                        log_tap_result(impact_sub, "speed/ImpactContacts") &&
                        log_tap_result(hand_sub, "speed/HandSlots") &&
                        log_tap_result(create_sub, "speed/ColliderCreate") &&
                        log_tap_result(move_sub, "speed/ColliderMove");
        if (!ok) {
            g_sampler_parts = false;
            g_detail += "melee sampling: off, a sampler link could not be installed (see kiln.log); ";
            return;
        }
        writer_sub.detach();
        impact_sub.detach();
        hand_sub.detach();
        create_sub.detach();
        move_sub.detach();
        g_sampler_on = true;
        LOGI("melee sampling on: up to %u overlap casts per impact and step (%u per step in all), contacts merged into the "
             "impact before damage; links owned by kiln-combat",
             ks::kMaxSamples, ks::kStepBudget);
    }
    try_wraps();
}

void log_sampler(uint32_t step) {
    static uint64_t last_casts = ~0ull;
    if (!g_sampler_on || (step & 1023) != 7) return;
    const auto& c = g_sampler.counters;
    const uint64_t casts = c.casts.load();
    if (casts == last_casts) return;
    last_casts = casts;
    LOGI("melee sampling: %llu hand poses, %llu impact updates sampled, %llu casts, %llu contacts kept, %llu merged; "
         "skipped: %llu out of step, %llu far from the hand, %llu over the step budget, %llu stream full; %llu faults%s",
         (unsigned long long)c.poses.load(), (unsigned long long)c.colliders.load(), (unsigned long long)casts,
         (unsigned long long)c.contacts.load(), (unsigned long long)c.merged.load(), (unsigned long long)c.out_of_step.load(),
         (unsigned long long)c.far_from_hand.load(), (unsigned long long)c.budget.load(), (unsigned long long)c.full.load(),
         (unsigned long long)c.faults.load(), g_sampler.off.load() ? " (switched off)" : "");
    if (g_cast_fault.exchange(0))
        LOGW("melee sampling: the game's shape cast faulted (its code is on kiln.log's game_functions line): the sampler is "
             "off until the game restarts");
}

// What the clock did, about once a minute while it changes (a player's report starts here): the steps scaled per kind,
// and the player actions the routes left at the game's timing while a rate was set (docs/re/actionspeed-audit.md).
// By the clock, not the step: a client world steps once a frame, and a host's two worlds both call.
void log_census(uint64_t step) {
    static CensusClock every;
    if ((step & 63) != 9 || !g_active.load(std::memory_order_relaxed)) return;
    if (!every.due(GetTickCount64(), g_counters.total())) return;
    LOGI("%s", g_counters.summary().c_str());
}

// ---- weapon classes: the game's data (kiln.assets resources, kiln.types layouts and names) ----
namespace wclass = kc::wclass;
namespace combo = kc::combo;
bool field_path(const char* type, const char* path, int64_t* out);  // below: the routes' reflection walk

bool type_of(const char* name, KilnTypeInfo* out) {
    const KilnType* t = g_types && g_types->type_by_name ? g_types->type_by_name(KilnStr{name, std::strlen(name)}) : nullptr;
    if (!t) return false;
    out->size = sizeof *out;
    return g_types->type_info(t, out) == KILN_OK;
}

// The resource keys of a type (the game's and new ones).
std::vector<KilnAssetKey> keys_of(uint32_t type) {
    size_t n = 0;
    g_assets->resource_list(type, nullptr, 0, &n);
    std::vector<KilnAssetKey> keys(n);
    if (n && g_assets->resource_list(type, keys.data(), keys.size(), &n) != KILN_OK) return {};
    keys.resize(std::min(n, keys.size()));
    return keys;
}

// A resource's bytes, copied into `buf` (kiln.assets' resource_read: a resource the game moved or dropped meanwhile is
// not found instead of a fault).
bool bytes_of(const KilnAssetKey& key, std::vector<uint8_t>& buf, const uint8_t** data, size_t* len) {
    size_t need = 0;
    g_assets->resource_read(&key, nullptr, 0, &need);
    if (!need || need > (8u << 20)) return false;
    buf.resize(need);
    if (g_assets->resource_read(&key, buf.data(), buf.size(), &need) != KILN_OK || need != buf.size()) return false;
    *data = buf.data(), *len = buf.size();
    return true;
}

// ---- the game's own combo speed (combo_core.h): item GUIDs, layouts from kiln.types ----
std::mutex g_combo_mu;
std::unordered_map<uint32_t, KilnAssetKey> g_item_keys;  // item id -> its ItemInfo key (filled by the class scan, or lazily)
bool g_item_keys_full = false;

void remember_item(const KilnAssetKey& k) {
    std::lock_guard lock(g_combo_mu);
    g_item_keys[wclass::fnv1a(k.guid, 16)] = k;
}

struct ComboLayouts {
    bool ok = false;
    std::string why;
    combo::ItemLayout item;
    combo::SeqLayout seq;
    uint32_t item_type = 0, seq_type = 0;
    uint16_t primary = 0;
};

bool enum_value(const char* type, const char* name, int64_t* out) {
    const KilnType* t = g_types && g_types->type_by_name ? g_types->type_by_name(KilnStr{type, std::strlen(type)}) : nullptr;
    KilnTypeInfo info{};
    if (!t || !type_of(type, &info) || info.kind != KILN_TYPE_ENUM) return false;
    for (uint32_t i = 0; i < info.field_count; ++i) {
        KilnStr n{};
        int64_t v = 0;
        if (g_types->type_enum(t, i, &n, &v) == KILN_OK && std::string_view(n.ptr, n.len) == name) return *out = v, true;
    }
    return false;
}

void note(const char* what);  // below

// The routes' trigger and weapon type numbers and kiln.log's trigger names, by name from the game's reflection (on_ready,
// g_mu held; since 0.2.0-dev.32.16). A name the build lacks leaves its route at the game's timing, with a note.
void read_routes() {
    static const char kTrigger[] = "keen::actor::ActionSequenceTrigger";
    constexpr int64_t kU16 = std::numeric_limits<uint16_t>::max(), kU8 = std::numeric_limits<uint8_t>::max();
    struct Want {
        const char* type;
        const char* name;
        int32_t* out;
        int64_t max;  // the width the game stores it in: ActionSequence's u16 trigger, WeaponParameters' u8 type
    };
    kc::speed::Routes& r = g_layout.routes;
    const Want want[] = {{kTrigger, "Primary", &r.primary, kU16},
                         {kTrigger, "Primary_Tap", &r.primary_tap, kU16},
                         {kTrigger, "Primary_Hold", &r.primary_hold, kU16},
                         {kTrigger, "Heavy", &r.heavy, kU16},
                         {kTrigger, "Tool", &r.tool, kU16},
                         {kTrigger, "SpecialAbility", &r.special_ability, kU16},
                         {kTrigger, "ExternalAbortAndOverride", &r.external_override, kU16},
                         {"keen::ranged_weapon::WeaponType", "Bow", &r.bow, kU8},
                         {"keen::ranged_weapon::WeaponType", "Staff", &r.staff, kU8},
                         {"keen::ranged_weapon::WeaponType", "Wand", &r.wand, kU8}};
    std::string missing;
    for (const Want& w : want) {
        int64_t v = -1;
        *w.out = enum_value(w.type, w.name, &v) && v >= 0 && v <= w.max ? static_cast<int32_t>(v) : -1;
        if (*w.out < 0) missing += std::string(missing.empty() ? "" : ", ") + w.name;
    }
    if (!g_types || !g_types->type_by_name)
        note("kiln.types is not here: every action keeps the game's timing (the routes' numbers come from it)");
    else if (!missing.empty())
        note(("the game's reflection has no " + missing + " (kiln.types): the actions they name keep the game's timing").c_str());
    // the names for kiln.log's census line
    auto& names = kc::speed::trigger_names();
    names.clear();
    KilnTypeInfo info{};
    const KilnType* t = g_types && g_types->type_by_name ? g_types->type_by_name(KilnStr{kTrigger, sizeof kTrigger - 1}) : nullptr;
    if (!t || !type_of(kTrigger, &info) || info.kind != KILN_TYPE_ENUM) return;
    for (uint32_t i = 0; i < info.field_count; ++i) {
        KilnStr n{};
        int64_t v = 0;
        // the census counts numbers below its last bucket by name (Counters::kTriggers)
        if (g_types->type_enum(t, i, &n, &v) != KILN_OK || !n.ptr || v < 0 || v >= kc::speed::Counters::kTriggers) continue;
        if (names.size() <= static_cast<size_t>(v)) names.resize(static_cast<size_t>(v) + 1);
        names[static_cast<size_t>(v)].assign(n.ptr, n.len);
    }
}

// Every offset, size, hash and number the read needs, by name from the game's reflection (once).
const ComboLayouts& combo_layouts() {
    static ComboLayouts L;
    static bool tried = false;
    std::lock_guard lock(g_combo_mu);
    if (tried) return L;
    tried = true;
    if (!g_types || !g_types->type_enum) return L.why = "kiln.types is not available", L;
    if (!g_assets || !g_assets->resource_read) return L.why = "kiln.assets is not available", L;
    KilnTypeInfo item{}, iseq{}, sres{}, ssub{}, opp{};
    int64_t v[16];
    int64_t primary = -1;
    const char* IS = "keen::ItemSequence";
    const char* SO = "keen::actor::SetActionOportunity";
    const bool found =
        type_of("keen::ItemInfo", &item) && type_of(IS, &iseq) && type_of("keen::actor::ActorSequenceResource", &sres) &&
        type_of("keen::actor::ActorSubSequenceResource", &ssub) && type_of(SO, &opp) &&
        field_path("keen::ItemInfo", "sequences", &v[0]) && field_path(IS, "sequence", &v[1]) && field_path(IS, "triggeredBy", &v[2]) &&
        field_path(IS, "requirements", &v[3]) && field_path(IS, "requiredSkill", &v[4]) && field_path(IS, "forbiddenSkill", &v[5]) &&
        field_path("keen::actor::ActorSequenceResource", "subSequences", &v[6]) &&
        field_path("keen::actor::ActorSubSequenceResource", "events", &v[7]) && field_path(SO, "time", &v[8]) &&
        field_path(SO, "triggeredBy", &v[9]) && field_path(SO, "requiredSkill", &v[10]) && field_path(SO, "forbiddenSkill", &v[11]) &&
        field_path(SO, "followUpTime", &v[12]) && field_path(SO, "override", &v[13]) && field_path(SO, "followUp", &v[14]) &&
        enum_value("keen::actor::ActionSequenceTrigger", "Primary", &primary);
    if (!found) return L.why = "the game's reflection has no item sequences or combo opportunities in this shape", L;
    for (int i = 0; i < 15; ++i)
        if (v[i] < 0 || v[i] > 0x10000) return L.why = "a reflected offset is out of range", L;
    if (primary < 0 || primary > 0xFFFF) return L.why = "ActionSequenceTrigger.Primary is out of range", L;
    auto u = [&](int i) { return static_cast<uint32_t>(v[i]); };
    L.item = combo::ItemLayout{u(0), iseq.type_size, u(1), u(2), u(3), u(4), u(5)};
    L.seq.subs = u(6), L.seq.sub_elem = ssub.type_size, L.seq.events = u(7), L.seq.event_type = opp.hash, L.seq.event_size = opp.type_size;
    L.seq.time = u(8), L.seq.trigger = u(9), L.seq.required = u(10), L.seq.forbidden = u(11), L.seq.follow_time = u(12);
    L.seq.override_ = u(13), L.seq.follow_up = u(14);
    L.item_type = item.hash, L.seq_type = sres.hash, L.primary = static_cast<uint16_t>(primary);
    L.ok = true;
    return L;
}

bool item_key(uint32_t item, KilnAssetKey* out, uint32_t item_type) {
    {
        std::lock_guard lock(g_combo_mu);
        if (auto it = g_item_keys.find(item); it != g_item_keys.end()) return *out = it->second, true;
        if (g_item_keys_full) return false;
    }
    for (const KilnAssetKey& k : keys_of(item_type))
        if (k.part == 0) remember_item(k);
    std::lock_guard lock(g_combo_mu);
    g_item_keys_full = true;
    if (auto it = g_item_keys.find(item); it != g_item_keys.end()) return *out = it->second, true;
    return false;
}

KilnResult KILN_CALL t_combo_speed(uint32_t item, const uint32_t* nodes, uint32_t count, KilnActionComboSpeed* out) {
    if (!out || out->size < sizeof(KilnActionComboSpeed) || (count && !nodes) || count > 1024) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(reinterpret_cast<uint8_t*>(out) + sizeof(uint32_t), 0, sizeof *out - sizeof(uint32_t));
    const ComboLayouts& L = combo_layouts();
    if (!L.ok) return KILN_ERR_UNAVAILABLE;
    KilnAssetKey key{};
    if (!item_key(item, &key, L.item_type)) return KILN_ERR_NOT_FOUND;
    std::vector<uint8_t> buf;
    const uint8_t* d = nullptr;
    size_t n = 0;
    combo::Guid start;
    if (!bytes_of(key, buf, &d, &n) || !combo::opener(d, n, L.item, L.primary, &start)) return KILN_ERR_NOT_FOUND;
    auto events_of = [&](const combo::Guid& g, std::vector<combo::Opportunity>* ops) {
        KilnAssetKey k{};
        std::memcpy(k.guid, g.b, 16);
        k.type = L.seq_type;
        std::vector<uint8_t> sb;
        const uint8_t* sd = nullptr;
        size_t sn = 0;
        return bytes_of(k, sb, &sd, &sn) && combo::opportunities(sd, sn, L.seq, ops);
    };
    const std::vector<uint32_t> given(nodes, nodes + count);
    const combo::Chain def = combo::follow(start, L.primary, [](uint32_t) { return false; }, events_of);
    const combo::Chain with = combo::follow(start, L.primary, [&](uint32_t x) { return std::find(given.begin(), given.end(), x) != given.end(); }, events_of);
    if (!def.links) return KILN_ERR_NOT_FOUND;
    out->links = with.links, out->default_links = def.links, out->default_ns = def.total_ns, out->chain_ns = with.total_ns;
    out->factor = combo::factor(def, with);
    for (uint32_t s : with.skills) {
        bool dup = false;
        for (uint32_t i = 0; i < out->skill_count && !dup; ++i) dup = out->skills[i] == s;
        if (!dup && out->skill_count < KILN_ACTION_COMBO_SKILLS) out->skills[out->skill_count++] = s;
    }
    return KILN_OK;
}

// The game's weapon classes and every item's class. false (with `why`) when a piece is missing: the kinds still work.
bool read_classes(std::unordered_map<uint32_t, uint8_t>* item_class, std::vector<KilnActionWeaponClass>* classes, std::string* why) {
    if (!g_types || !g_types->type_enum) return *why = "kiln.types is not available", false;
    if (!g_assets || !g_assets->resource_list || !g_assets->resource_read) return *why = "kiln.assets is not available", false;
    wclass::RegistryLayout L;
    int64_t cats = -1, guid = -1, type = -1, ref = -1;
    KilnTypeInfo reg{}, elem{}, info{}, en{};
    if (!type_of("keen::ItemRegistryResource", &reg) || !type_of("keen::WeaponCategoryResource", &elem) ||
        !type_of("keen::ItemInfo", &info) || !type_of("keen::WeaponCategoryType", &en) || en.kind != KILN_TYPE_ENUM ||
        !field_path("keen::ItemRegistryResource", "weaponCategories", &cats) || !field_path("keen::WeaponCategoryResource", "guid", &guid) ||
        !field_path("keen::WeaponCategoryResource", "weaponCategory.categoryType", &type) ||
        !field_path("keen::ItemInfo", "weaponCategoryReference", &ref) || cats < 0 || guid < 0 || type < 0 || ref < 0 ||
        cats > 0x10000 || ref > 0x10000)
        return *why = "the game's reflection has no weapon categories in this shape (ItemRegistryResource.weaponCategories, "
                      "WeaponCategoryResource, ItemInfo.weaponCategoryReference)",
               false;
    L.categories = static_cast<uint32_t>(cats), L.elem_size = elem.type_size, L.guid = static_cast<uint32_t>(guid),
    L.type = static_cast<uint32_t>(type);
    std::vector<wclass::Category> found;
    std::vector<uint8_t> buf;
    for (const KilnAssetKey& k : keys_of(reg.hash)) {
        const uint8_t* d = nullptr;
        size_t n = 0;
        if (bytes_of(k, buf, &d, &n) && wclass::parse_categories(d, n, L, &found, why) && !found.empty()) break;
    }
    if (found.empty()) return why->empty() ? (*why = "no keen::ItemRegistryResource with weapon categories", false) : false;
    const char* enum_name = "keen::WeaponCategoryType";
    const KilnType* enum_type = g_types->type_by_name(KilnStr{enum_name, std::strlen(enum_name)});
    for (const wclass::Category& c : found) {
        KilnActionWeaponClass w{};
        w.id = c.klass, w.category = c.id;
        for (uint32_t i = 0; i < en.field_count; ++i) {
            KilnStr name{};
            int64_t v = -1;
            if (g_types->type_enum(enum_type, i, &name, &v) == KILN_OK && v == c.type && name.len) {
                std::snprintf(w.name, sizeof w.name, "%.*s", static_cast<int>(std::min<size_t>(name.len, sizeof w.name - 1)), name.ptr);
                break;
            }
        }
        if (!w.name[0]) std::snprintf(w.name, sizeof w.name, "WeaponClass%u", c.type);
        classes->push_back(w);
    }
    // every item resource: its id (FNV-1a of its GUID, as kiln.items') and its category's class
    size_t read = 0;
    for (const KilnAssetKey& k : keys_of(info.hash)) {
        const uint8_t* d = nullptr;
        size_t n = 0;
        if (k.part != 0) continue;
        remember_item(k);
        if (!bytes_of(k, buf, &d, &n)) continue;
        ++read;
        if (const uint8_t kl = wclass::class_of_item(d, n, static_cast<uint32_t>(ref), found)) (*item_class)[wclass::fnv1a(k.guid, 16)] = kl;
    }
    if (!read) return *why = "no keen::ItemInfo resource could be read", false;
    return true;
}

// ---- items: kiln.items' catalog where it is (a server or a host) ----
void build_items() {
    if (g_local_catalog || !g_items_api || !g_items_api->item_count || !g_items_api->item_at) return;
    const uint32_t n = g_items_api->item_count();
    if (!n) return;  // not read yet
    std::unordered_map<uint32_t, uint8_t> item_class;
    std::vector<KilnActionWeaponClass> classes;
    std::string why;
    const bool with_classes = read_classes(&item_class, &classes, &why);
    std::vector<KilnActionItemKind> list;
    for (uint32_t i = 0; i < n; ++i) {
        KilnItemInfo info{};
        info.size = sizeof info;
        if (g_items_api->item_at(i, &info) != KILN_OK) continue;
        const int kind = item_kind_of(info.equip_slot, info.item_flags);
        if (kind == kNone) continue;
        const auto c = item_class.find(info.id);
        list.push_back(KilnActionItemKind{info.id, static_cast<uint8_t>(kind), c == item_class.end() ? uint8_t{0} : c->second, {}});
    }
    if (list.size() > ItemKinds::kMax) list.resize(ItemKinds::kMax);
    if (g_item_kinds.set(list.data(), static_cast<uint32_t>(list.size()))) {
        g_local_catalog = true;
        uint32_t per[kKinds] = {}, classed = 0;
        for (const auto& it : list) ++per[it.kind], classed += it.weapon_class ? 1 : 0;
        LOGI("%zu of %u items classified from kiln.items' catalog: %u melee weapons, %u tools (pickaxes included), %u ranged "
             "weapons",
             list.size(), n, per[KILN_ACTION_MELEE], per[KILN_ACTION_TOOL], per[KILN_ACTION_BOW]);
        if (with_classes && g_classes.set(classes.data(), static_cast<uint32_t>(classes.size()))) {
            g_local_classes = true;
            std::string names;
            for (const auto& c : classes) names += (names.empty() ? "" : ", ") + std::string(c.name);
            LOGI("weapon classes: %zu from the game's data (%s); %u of the classified items have one", classes.size(), names.c_str(), classed);
        } else {
            std::lock_guard lock(g_mu);
            g_classes_why = with_classes ? "the game's weapon classes were refused" : why;
            LOGW("weapon classes are off: %s (the action kinds work as before)", g_classes_why.c_str());
        }
    }
}

void refresh_local_player() {
    if (!g_client || !g_client->state) return;
    KilnClientState s{};
    s.size = sizeof s;
    if (g_client->state(&s) != KILN_OK) return;
    g_local_player.store(s.local_player, std::memory_order_relaxed);
    // a guest predicts with the server's item factors (sent as the mods' layer): its own registry's stay out
    if (g_rates.set_remote(s.session == KILN_SESSION_REMOTE))
        LOGI("item factors: %s", g_rates.remote() ? "a joined client: the server's (this game's items registry factors are not applied)"
                                                  : "this game's (the mods' and the items registry's)");
}

// ---- creature attack speed: the table, the attack index, the Pre (tick thread) ----

// The attack sequence ids of every row's arsenal, as kiln.creatures reads it now (tick thread). Returns how many rows
// have their attacks known. Missing per-actor data must not overwrite a service failure.
uint32_t creature_inputs(const std::vector<KilnCreatureRate>& rows, std::vector<cs::RowInput>* out, bool reuse_stock) {
    out->clear();
    uint32_t known = 0;
    std::unordered_map<std::string, std::vector<uint32_t>> by_arsenal;  // one arsenal_info per arsenal and call
    // Rate changes and unresolved neighbours do not invalidate known stock records.
    if (reuse_stock)
        for (const auto& row : g_cinputs)
            if (row.attacks_known)
                by_arsenal.try_emplace(std::string(reinterpret_cast<const char*>(row.arsenal.b), sizeof row.arsenal.b), row.attacks);
    std::vector<char> buf;
    for (const KilnCreatureRate& r : rows) {
        cs::RowInput in;
        in.entity = r.entity, in.incarnation = r.incarnation, in.rate = r.rate;
        KilnGuid guid{};
        uint32_t found = 0;
        if (g_creatures && g_creatures->arsenal_of(r.entity, &guid, &found) == KILN_OK && found) {
            in.arsenal = guid;
            const std::string key(reinterpret_cast<const char*>(guid.b), sizeof guid.b);
            auto it = by_arsenal.find(key);
            if (it == by_arsenal.end()) {
                std::vector<uint32_t> ids;
                size_t len = 0;
                if (buf.empty()) buf.resize(16384);
                KilnResult rc = g_creatures->arsenal_info(&guid, buf.data(), buf.size(), &len);
                if (rc == KILN_ERR_BUFFER_TOO_SMALL && len > 0 && len < (16u << 20)) {
                    buf.resize(len + 1);
                    rc = g_creatures->arsenal_info(&guid, buf.data(), buf.size(), &len);
                }
                if (rc != KILN_OK || !cs::attack_sequences(std::string_view(buf.data(), std::min(len, buf.size())), &ids)) {
                    ids.clear();
                    it = by_arsenal.emplace(key, std::vector<uint32_t>{0}).first;  // {0}: not known (0 is never an id)
                } else {
                    it = by_arsenal.emplace(key, std::move(ids)).first;
                }
            }
            if (!(it->second.size() == 1 && it->second[0] == 0)) {
                in.attacks = it->second;
                in.attacks_known = true;
                ++known;
            }
        }
        out->push_back(std::move(in));
    }
    return known;
}

bool same_inputs(const std::vector<cs::RowInput>& a, const std::vector<cs::RowInput>& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i)
        if (a[i].entity != b[i].entity || a[i].incarnation != b[i].incarnation || a[i].rate != b[i].rate ||
            a[i].attacks != b[i].attacks || a[i].attacks_known != b[i].attacks_known ||
            std::memcmp(a[i].arsenal.b, b[i].arsenal.b, sizeof a[i].arsenal.b) != 0)
            return false;
    return true;
}

// The input rows and their published table change together, under g_cmu, outside programs.
void creatures_refresh_locked(bool force) {
    // Stock records are stable, but a creature may switch records at any Pre. A Kiln layer
    // may also replace an existing GUID in place. The service exposes a layer count, no revision,
    // so read each distinct arsenal once per Pre while layered and once after the last removal.
    KilnRulesStatus rules{};
    rules.size = sizeof rules;
    const bool layered = !g_crows.empty() && (g_creatures->rules_status(&rules) != KILN_OK || rules.arsenals != 0);
    const bool was_layered = g_clayered;
    g_clayered = layered;
    if (!force && !layered && !was_layered && std::all_of(g_cinputs.begin(), g_cinputs.end(), [](const auto& row) {
            KilnGuid guid{};
            uint32_t known = 0;
            return row.attacks_known && g_creatures->arsenal_of(row.entity, &guid, &known) == KILN_OK && known &&
                   std::memcmp(guid.b, row.arsenal.b, sizeof guid.b) == 0;
        })) return;
    std::vector<cs::RowInput> next;
    creature_inputs(g_crows, &next, !layered && !was_layered);
    if (!force && same_inputs(next, g_cinputs)) return;
    if (next.empty() && g_ctable.any()) g_crec_auth.clear();
    g_ctable.replace(next.data(), static_cast<uint32_t>(next.size()));
    g_cinputs = std::move(next);
}

// Immediate registration failures and later refusals have the same effect. Do not
// disturb shared player hooks or a working direction in the other world.
void refuse_creature_wrap(WrapSpec& w) {
    // A lone BEFORE would leave the worker marked after its slice. A lone
    // AFTER could clear another mark. Retire only this broken pair under g_mu.
    w.refused = true;
    if (g_world->game_program_unwrap) {
        for (auto* handle : {&w.before, &w.after}) {
            if (*handle) g_world->game_program_unwrap(*handle);
            *handle = 0;
        }
    }
    const auto kind = w.world_kind;
    const uint32_t part = kind == KILN_WORLD_SERVER ? KILN_CREATURE_SPEED_AUTHORITY : KILN_CREATURE_SPEED_PRESENTATION;
    std::lock_guard lock(g_cmu);
    g_cparts.fetch_and(~part);
    g_cwraps.fetch_and(~part);
    if (kind == KILN_WORLD_SERVER) {
        g_crows.clear();
        g_cinputs.clear();
        g_ctable.replace(nullptr, 0);
    } else {
        g_cremote.replace(nullptr, 0);
    }
    if (!g_cdetail.empty()) g_cdetail += "; ";
    g_cdetail += std::string("kiln.world refused or disabled the wrap of ") + w.program;
}

// Wrap registration queues stages. Pending is a valid request, but hooks must stay
// idle until BOTH pairs are active. Check outside the programs, never on a worker.
bool creature_wraps(uint32_t kind) {
    const uint32_t part = kind == KILN_WORLD_SERVER ? KILN_CREATURE_SPEED_AUTHORITY : KILN_CREATURE_SPEED_PRESENTATION;
    std::lock_guard lock(g_mu);
    if (!(g_cparts.load() & part)) return false;
    bool ready = true;
    for (auto& w : g_wraps) {
        if (w.world_kind != kind || (w.prog != kProgSim && w.prog != kProgGraph)) continue;
        for (const auto h : {w.before, w.after}) {
            if (!h && !w.refused) {
                // A missing directory can still appear on a later Pre. A published
                // directory without the required target cannot supply this clock.
                KilnGameProgramInfo first{};
                first.size = sizeof first;
                if (g_world->game_program_info(kind, 0, &first) == KILN_OK &&
                    g_world->game_program_find(kind, KilnStr{w.program, std::strlen(w.program)}) < 0) {
                    refuse_creature_wrap(w);
                    return false;
                }
                ready = false;
                break;
            }
            KilnGameWrapInfo info{};
            info.size = sizeof info;
            if (w.refused || g_world->game_wrap_info(h, &info) != KILN_OK || info.disabled || info.remove_queued || info.gone ||
                (info.state != KILN_WRAP_ACTIVE && info.state != KILN_WRAP_PENDING)) {
                refuse_creature_wrap(w);
                return false;
            }
            ready &= info.state == KILN_WRAP_ACTIVE;
        }
    }
    if (ready) g_cwraps.fetch_or(part);
    else g_cwraps.fetch_and(~part);
    return true;
}

// The first mod callback can precede Combat's first Pre. Never commit a table
// based only on the presence of the ABI when the live layouts are unavailable.
bool creature_dependencies() {
    if (!(g_cparts.load(std::memory_order_relaxed) & KILN_CREATURE_SPEED_AUTHORITY)) return false;
    std::lock_guard lock(g_cmu);
    if (!g_cdeps_checked) {
        KilnCreaturesStatus status{};
        status.size = sizeof status;
        KilnRulesStatus rules{};
        rules.size = sizeof rules;
        // arsenal_info needs the writer's layout even though Combat only reads its JSON.
        if (!g_creatures || g_creatures->status(&status) != KILN_OK || !status.arsenals ||
            g_creatures->rules_status(&rules) != KILN_OK || !rules.writer || !rules.attacks) {
            g_cparts.fetch_and(~KILN_CREATURE_SPEED_AUTHORITY);
            g_cdetail = "kiln.creatures cannot read attacks on this build (arsenals, arsenal_writer or attacks)";
            return false;
        }
        g_cdeps_checked = true;
    }
    return true;
}

// A stopped sequence can have no final clock call. Keep only records touched in the previous step.
void creatures_server_pre(uint64_t) {
    if (!creature_dependencies()) return;
    if (g_ctable.any() && creature_wraps(KILN_WORLD_SERVER)) {
        std::lock_guard lock(g_cmu);
        g_crec_auth.sweep(0, [](uint32_t e) {
            cs::Hit h;
            bool busy = false;
            return !g_ctable.find(e, 0, &h, &busy) && !busy;
        });
        if (!g_api->on_tick_thread || g_api->on_tick_thread()) creatures_refresh_locked(false);
    }
}

// STOPPING can run on the destroying thread, where the managed tick setter is unavailable.
// The server's own boundary is also the fence for the host copy.
void KILN_CALL creature_world_event(const KilnWorldEvent* event, void*) {
    if (!event) return;
    std::lock_guard lock(g_cmu);
    if (event->kind == KILN_WORLD_SERVER) {
        g_cwraps.fetch_and(~KILN_CREATURE_SPEED_AUTHORITY);
        g_crows.clear();
        g_cinputs.clear();
        g_ctable.replace(nullptr, 0);
        g_crec_auth.clear();
        g_cdeps_checked = false;
        g_clayered = false;
    } else if (event->kind == KILN_WORLD_CLIENT && event->event == KILN_WORLD_STOPPING) {
        g_cwraps.fetch_and(~KILN_CREATURE_SPEED_PRESENTATION);
        g_crec_pres.clear();
        g_cremote.replace(nullptr, 0);  // a join can name starts before client STARTED: only its end forgets them
    }
}

// A table that scales now without the links (the registry's factors were set while this was a guest, and now it hosts):
// install them on the tick, outside the programs.
void activate_if_scaling() {
    if ((g_rates.scaling() || creatures_on()) && !g_active.load(std::memory_order_relaxed)) activate();
    if (g_rates.melee_fast() && g_active.load() && !g_sampler_tried.load()) activate_sampler();
}

void KILN_CALL on_server_pre(const KilnTickInfo* tick, void*) {
    refresh_local_player();
    creatures_server_pre(tick->step);
    if ((tick->step & 15) == 7) activate_if_scaling();
    if (!g_local_catalog && (tick->step & 63) == 1) build_items();
    if (g_check_wraps.load(std::memory_order_relaxed) && (tick->step & 15) == 3)
        try_wraps();
    log_sampler(static_cast<uint32_t>(tick->step));
    log_census(tick->step);
}
void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    refresh_local_player();
    // the client world's creature records: freed when no step touched them through 64 Pres, all at once when nothing is
    // playable here any more
    if (g_ctable.any() || g_cremote.any()) {
        creature_wraps(KILN_WORLD_CLIENT);
        g_crec_pres.sweep(64, [](uint32_t) { return false; });
    }
    else if ((tick->step & 63) == 11 && g_crec_pres.used()) g_crec_pres.clear();
    if (g_check_wraps.load(std::memory_order_relaxed) && (tick->step & 15) == 5)
        try_wraps();
    log_census(tick->step);
}

// ---- reflection: the ActionSequence fields the routes read ----
bool field_path(const char* type, const char* path, int64_t* out) {
    if (!g_types || !g_types->type_by_name || !g_types->type_info || !g_types->type_field) return false;
    const KilnType* t = g_types->type_by_name(KilnStr{type, std::strlen(type)});
    int64_t base = 0;
    std::string_view rest(path);
    while (t) {
        const size_t dot = rest.find('.');
        const std::string_view head = rest.substr(0, dot);
        bool found = false;
        for (const KilnType* s = t; s && !found;) {
            KilnTypeInfo info{};
            info.size = sizeof info;
            if (g_types->type_info(s, &info) != KILN_OK) return false;
            for (uint32_t i = 0; i < info.field_count && !found; ++i) {
                KilnTypeField f{};
                if (g_types->type_field(s, i, &f) != KILN_OK) continue;
                if (std::string_view(f.name.ptr, f.name.len) == head) {
                    base += static_cast<int64_t>(f.offset);
                    t = f.type;
                    found = true;
                }
            }
            if (!found) s = info.inner;  // a base class
        }
        if (!found) return false;
        if (dot == std::string_view::npos) {
            *out = base;
            return true;
        }
        rest = rest.substr(dot + 1);
        // through typedefs to the struct
        for (int i = 0; i < 4 && t; ++i) {
            KilnTypeInfo info{};
            info.size = sizeof info;
            if (g_types->type_info(t, &info) != KILN_OK) return false;
            if (info.kind != KILN_TYPE_TYPEDEF) break;
            t = info.inner;
        }
    }
    return false;
}

// ---- the table ----
KilnResult KILN_CALL t_set_rates(const float defaults[KILN_ACTION_KINDS], const KilnActionRate* players, uint32_t count) {
    if (g_world && g_world->header.size >= offsetof(KilnWorldApi, in_program) + sizeof(void*) && g_world->in_program &&
        g_world->in_program())
        return KILN_ERR_WRONG_THREAD;
    bool any = false;
    if (!g_rates.set(defaults, players, count, &any)) return KILN_ERR_INVALID_ARGUMENT;
    KilnResult rc = KILN_OK;
    if (any && !g_active.load()) rc = activate();
    if (g_rates.melee_fast() && g_active.load() && !g_sampler_tried.load()) activate_sampler();
    return rc;
}

// since 0.2.0-dev.32.37: the kinds past the first three (staffs and wands)
KilnResult KILN_CALL t_set_rates_n(uint32_t kinds, const float* defaults, const KilnEntity* entities, const float* rates,
                                   uint32_t count) {
    if (g_world && g_world->header.size >= offsetof(KilnWorldApi, in_program) + sizeof(void*) && g_world->in_program &&
        g_world->in_program())
        return KILN_ERR_WRONG_THREAD;
    bool any = false;
    if (!g_rates.set_n(kinds, defaults, entities, rates, count, &any)) return KILN_ERR_INVALID_ARGUMENT;
    KilnResult rc = KILN_OK;
    if (any && !g_active.load()) rc = activate();
    if (g_rates.melee_fast() && g_active.load() && !g_sampler_tried.load()) activate_sampler();
    return rc;
}

KilnResult KILN_CALL t_status(KilnActionSpeedStatus* out) {
    // the size before 0.2.0-dev.32.37 (up to detail) is still accepted; the appended fields are filled when it covers them
    if (!out || out->size < KILN_ACTION_SPEED_STATUS_V1_SIZE) return KILN_ERR_INVALID_ARGUMENT;
    const size_t size = std::min<size_t>(out->size, sizeof *out);
    std::memset(reinterpret_cast<uint8_t*>(out) + sizeof(uint32_t), 0, size - sizeof(uint32_t));
    out->parts = g_parts | (g_item_kinds.ready() ? KILN_SPEED_ITEMS : 0u) | (g_classes.ready() ? KILN_SPEED_CLASSES : 0u) |
                 (g_sampler_parts && !g_sampler.off.load() ? KILN_SPEED_SAMPLING : 0u);
    out->active = g_active.load() ? 1 : 0;
    out->scaling = g_rates.scaling() ? 1 : 0;
    out->wraps = g_active.load() ? wrap_bits() : 0;
    for (int k = 0; k < KILN_ACTION_KINDS; ++k) out->defaults[k] = g_rates.default_rate(k);
    out->players = g_rates.players();
    out->items = g_item_kinds.size();
    out->sequence_scaled = g_counters.seq.load();
    out->graph_scaled = g_counters.graph.load();
    out->bow_scaled = g_counters.bow.load();
    out->unmarked = g_counters.unmarked.load();
    if (size >= sizeof *out) {
        out->kinds = kKinds;
        out->cast_scaled = g_counters.cast.load();
    }
    std::lock_guard lock(g_mu);
    const std::string classes = g_classes_why.empty() ? std::string() : "weapon classes: off, " + g_classes_why + "; ";
    std::snprintf(out->detail, sizeof out->detail, "%s%s", g_detail.c_str(), classes.c_str());
    return KILN_OK;
}

// ---- creature attack speed (since 0.2.0-dev.33.3) ----
bool in_program_now() {
    return g_world && g_world->header.size >= offsetof(KilnWorldApi, in_program) + sizeof(void*) && g_world->in_program &&
           g_world->in_program();
}

KilnResult KILN_CALL t_set_creature_rates(const KilnCreatureRate* rows, uint32_t count) {
    if (in_program_now() || (g_api->on_tick_thread && !g_api->on_tick_thread())) return KILN_ERR_WRONG_THREAD;
    if ((count && !rows) || count > KILN_CREATURE_SPEED_ROWS_MAX) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<KilnCreatureRate> next;
    next.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
        const KilnCreatureRate& r = rows[i];
        if (!r.entity || is_player(r.entity) || !r.incarnation || !cs::usable_rate(r.rate)) return KILN_ERR_INVALID_ARGUMENT;
        if (r.rate != 1.0f) next.push_back(KilnCreatureRate{r.entity, r.incarnation, cs::saturate(r.rate), 0});
    }
    std::sort(next.begin(), next.end(), [](const KilnCreatureRate& a, const KilnCreatureRate& b) { return a.entity < b.entity; });
    {  // no entity twice (rows at 1 included)
        std::vector<KilnEntity> all(count);
        for (uint32_t i = 0; i < count; ++i) all[i] = rows[i].entity;
        std::sort(all.begin(), all.end());
        if (std::adjacent_find(all.begin(), all.end()) != all.end()) return KILN_ERR_INVALID_ARGUMENT;
    }
    if (!next.empty() && (!g_api->server_world() || !creature_dependencies() ||
                          (!g_active.load() && activate() != KILN_OK) || !g_seq_on || !g_graph_on ||
                          !creature_wraps(KILN_WORLD_SERVER)))
        return KILN_ERR_UNAVAILABLE;
    {
        std::lock_guard lock(g_cmu);
        if (!next.empty() && !(g_cparts.load() & KILN_CREATURE_SPEED_AUTHORITY)) return KILN_ERR_UNAVAILABLE;
        g_crows = std::move(next);
        creatures_refresh_locked(true);
    }
    return KILN_OK;
}

KilnResult KILN_CALL t_creature_incarnation(KilnEntity entity, uint32_t* incarnation) {
    if (!incarnation) return KILN_ERR_INVALID_ARGUMENT;
    *incarnation = 0;
    if (!entity || is_player(entity)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_lifetime) return KILN_ERR_UNAVAILABLE;
    return g_lifetime->current(entity, incarnation);
}

KilnResult KILN_CALL t_creature_instances(KilnCreatureInstance* out, uint32_t capacity, uint32_t* count) {
    if (!count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<cs::Instance> got(std::min<uint32_t>(capacity, cs::Records::kSlots));
    *count = g_crec_auth.instances(got.data(), static_cast<uint32_t>(got.size()),
                                   [env = cenv_now()](const cs::Instance& in) { return cs::playing(env, in); });
    for (uint32_t i = 0; i < capacity && i < *count && i < got.size(); ++i)
        out[i] = KilnCreatureInstance{got[i].entity, got[i].sequence, got[i].trigger, got[i].rate, 0};
    return KILN_OK;
}

KilnResult KILN_CALL t_set_remote_creature_instances(const KilnCreatureInstance* rows, uint32_t count) {
    // A nonempty list can install hooks: only a world thread may. A disconnect empties it from the destroying thread.
    if (in_program_now() || (count && !(g_api->on_tick_thread && g_api->on_tick_thread()) &&
        !(g_api->size >= offsetof(KilnApi, on_world_thread) + sizeof(void*) && g_api->on_world_thread &&
          g_api->on_world_thread(KILN_WORLD_CLIENT)))) return KILN_ERR_WRONG_THREAD;
    if ((count && !rows) || count > KILN_CREATURE_SPEED_INSTANCES_MAX) return KILN_ERR_INVALID_ARGUMENT;
    if (count && (!(g_cparts.load() & KILN_CREATURE_SPEED_PRESENTATION) ||
                  (!g_active.load() && activate() != KILN_OK) || !g_seq_on || !g_graph_on ||
                  !creature_wraps(KILN_WORLD_CLIENT)))
        return KILN_ERR_UNAVAILABLE;
    std::vector<cs::Instance> list(count);
    for (uint32_t i = 0; i < count; ++i) list[i] = cs::Instance{rows[i].entity, rows[i].sequence, rows[i].trigger_time, rows[i].rate};
    std::lock_guard lock(g_cmu);
    if (count && !(g_cparts.load() & KILN_CREATURE_SPEED_PRESENTATION)) return KILN_ERR_UNAVAILABLE;
    g_cremote.replace(list.data(), count);
    return KILN_OK;
}

KilnResult KILN_CALL t_creature_status(KilnCreatureSpeedStatus* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(reinterpret_cast<uint8_t*>(out) + sizeof(uint32_t), 0, sizeof *out - sizeof(uint32_t));
    uint32_t parts = g_cparts.load();
    if (g_api->server_world() && g_lifetime && g_lifetime->ready(nullptr, 0) == KILN_OK) parts |= KILN_CREATURE_SPEED_LEDGER;
    out->parts = parts;
    out->instances = g_crec_auth.instances(nullptr, 0, [env = cenv_now()](const cs::Instance& in) { return cs::playing(env, in); });
    out->remote = g_cremote.size();
    out->authority_scaled = g_ccounters.authority.load();
    out->presentation_scaled = g_ccounters.presentation.load();
    out->kept = g_ccounters.kept.load();
    out->gone = g_ccounters.gone.load();
    out->busy = g_ccounters.busy.load();
    out->full = g_ccounters.full.load();
    out->unmarked = g_ccounters.unmarked.load();
    std::string detail;
    {
        std::lock_guard lock(g_cmu);
        out->rows = g_ctable.size();
        out->dropped = g_ctable.dropped();
        for (const auto& r : g_cinputs) out->attacks += r.attacks_known ? 1u : 0u;
        detail = g_cdetail;
    }
    if (!(parts & KILN_CREATURE_SPEED_LEDGER) && g_lifetime) {
        char why[160] = "";
        g_lifetime->ready(why, sizeof why);
        detail = (detail.empty() ? "" : detail + "; ") + "the lifetime ledger: " + (why[0] ? why : "not covering a server world");
    }
    std::snprintf(out->detail, sizeof out->detail, "%s", detail.c_str());
    return KILN_OK;
}

KilnResult KILN_CALL t_item_kinds(KilnActionItemKind* out, uint32_t capacity, uint32_t* count) {
    if (!count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_local_catalog) return *count = 0, KILN_ERR_UNAVAILABLE;
    *count = g_item_kinds.copy(out, capacity);
    return KILN_OK;
}

KilnResult KILN_CALL t_set_item_kinds(const KilnActionItemKind* items, uint32_t count) {
    if (g_local_catalog) return KILN_OK;  // a host or server classifies by its own catalog
    return g_item_kinds.set(items, count) ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}

KilnResult KILN_CALL t_set_class_rates(const KilnActionClassRate* rows, uint32_t count) {
    if (g_world && g_world->header.size >= offsetof(KilnWorldApi, in_program) + sizeof(void*) && g_world->in_program &&
        g_world->in_program())
        return KILN_ERR_WRONG_THREAD;
    bool any = false;
    if (!g_rates.set_classes(rows, count, &any)) return KILN_ERR_INVALID_ARGUMENT;
    KilnResult rc = KILN_OK;
    if (any && !g_active.load()) rc = activate();
    if (g_rates.melee_fast() && g_active.load() && !g_sampler_tried.load()) activate_sampler();
    return rc;
}

KilnResult KILN_CALL t_weapon_classes(KilnActionWeaponClass* out, uint32_t capacity, uint32_t* count) {
    if (!count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_classes.ready()) return *count = 0, KILN_ERR_UNAVAILABLE;
    *count = g_classes.copy(out, capacity, &g_item_kinds);
    return KILN_OK;
}

KilnResult KILN_CALL t_set_weapon_classes(const KilnActionWeaponClass* classes, uint32_t count) {
    if (g_local_classes) return KILN_OK;  // a host or server reads the game's own
    return g_classes.set(classes, count) ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}

// ---- item factors (since 0.2.0-dev.32.37) ----
KilnResult KILN_CALL t_set_item_rates(const KilnActionItemRate* rows, uint32_t count) {
    if (g_world && g_world->header.size >= offsetof(KilnWorldApi, in_program) + sizeof(void*) && g_world->in_program &&
        g_world->in_program())
        return KILN_ERR_WRONG_THREAD;
    bool any = false;
    if (!g_rates.set_items(rows, count, &any)) return KILN_ERR_INVALID_ARGUMENT;
    KilnResult rc = KILN_OK;
    if (any && !g_active.load()) rc = activate();
    if (g_rates.melee_fast() && g_active.load() && !g_sampler_tried.load()) activate_sampler();
    return rc;
}

KilnResult KILN_CALL t_registry_item_rates(KilnActionItemRate* out, uint32_t capacity, uint32_t* count, uint32_t* generation) {
    if (!count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *count = g_rates.registry_items(out, capacity, generation);
    return KILN_OK;
}

// kiln.internal.actionspeed v1 (actionspeed_internal.h): the items registry's attackSpeed back-end in kiln-content
KilnResult KILN_CALL i_set_registry_item_rate(uint32_t item, double rate, KilnOwner owner) {
    if (g_api && g_api->on_tick_thread && !g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    bool any = false;
    if (const KilnResult rc = set_registry_rate(g_rates, item, rate, owner, &any); rc != KILN_OK) return rc;
    // the links once a factor scales here (a guest keeps its registry's factors without them: they are not applied there);
    // KILN_ERR_UNAVAILABLE from the links is status()'s to tell, the value is kept as set_rates keeps its table
    if (any && !g_active.load()) activate();
    if (g_rates.melee_fast() && g_active.load() && !g_sampler_tried.load()) activate_sampler();
    return KILN_OK;
}
double KILN_CALL i_registry_item_rate(uint32_t item, KilnOwner* owner) { return g_rates.registry_item(item, owner); }

const KilnActionSpeedInternalApi kInternal = {
    {sizeof(KilnActionSpeedInternalApi), KILN_ACTIONSPEED_INTERNAL_VERSION}, &i_set_registry_item_rate, &i_registry_item_rate};

// ---- combo hand-over (since 0.2.0-dev.33.42) ----
KilnResult KILN_CALL t_set_combo_handover(const KilnComboHandoverRule* rules, uint32_t count) {
    if (in_program_now()) return KILN_ERR_WRONG_THREAD;
    if (!g_combo.replace(rules, count, nullptr)) return KILN_ERR_INVALID_ARGUMENT;
    return activate_combo();
}

KilnResult KILN_CALL t_combo_handover_status(KilnComboHandoverStatus* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(reinterpret_cast<uint8_t*>(out) + sizeof(uint32_t), 0, sizeof *out - sizeof(uint32_t));
    constexpr uint32_t kMask = KILN_SPEED_COMBO_HANDOVER | KILN_SPEED_WRAPS | KILN_SPEED_PREDICTION;
    out->parts = (g_parts & kMask) | (g_item_kinds.ready() ? KILN_SPEED_ITEMS : 0u) | (g_classes.ready() ? KILN_SPEED_CLASSES : 0u);
    const bool tried = g_follow_up_active.load();
    out->active = tried && g_follow_up_on ? 1 : 0;
    if (tried && !out->active) out->parts &= ~KILN_SPEED_COMBO_HANDOVER;
    out->scaling = g_combo.scaling() ? 1 : 0;
    out->wraps = out->active ? combo_wrap_bits() : 0;
    out->rules = g_combo.size();
    out->scaled = g_combo_counters.scaled.load();
    out->unmarked = g_combo_counters.unmarked.load();
    std::lock_guard lock(g_mu);
    const std::string classes = g_classes_why.empty() ? std::string() : "weapon classes: off, " + g_classes_why + "; ";
    std::snprintf(out->detail, sizeof out->detail, "%s%s", g_combo_detail.c_str(), classes.c_str());
    return KILN_OK;
}

const KilnActionSpeedApi kTable = {
    {sizeof(KilnActionSpeedApi), KILN_ACTION_SPEED_VERSION}, &t_set_rates, &t_status, &t_item_kinds, &t_set_item_kinds,
    &t_set_class_rates, &t_weapon_classes, &t_set_weapon_classes, &t_combo_speed, &t_set_rates_n, &t_set_item_rates, &t_registry_item_rates,
    &t_set_creature_rates, &t_creature_incarnation, &t_creature_instances, &t_set_remote_creature_instances, &t_creature_status,
    &t_set_combo_handover, &t_combo_handover_status,
};

bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }
int64_t disp8(int64_t v) { return v >= 0x80 ? v - 0x100 : v; }

void note(const char* what) {
    LOGW("%s", what);
    g_detail += what;
    g_detail += "; ";
}

// kiln/config/combat.json {"meleeSampling": false}: the server admin's kill switch (read once, at boot)
std::optional<bool> combat_config_sampling() {
    char b[1024];
    size_t n = 0;
    if (!g_api->path || g_api->path(KILN_PATH_CONFIG, b, sizeof b, &n) != KILN_OK || n >= sizeof b) return std::nullopt;
    try {
        const std::u8string dir(reinterpret_cast<const char8_t*>(b), n);
        std::ifstream f(std::filesystem::path(dir) / "combat.json", std::ios::binary);
        if (!f) return std::nullopt;
        const std::string text((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
        return ks::melee_sampling_setting(text);
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

void boot_sampler() {
    if (!(g_parts & KILN_SPEED_SEQUENCE)) return note("melee sampling: off, it needs the sequence clock (combat.action_speed)");
    if (combat_config_sampling() == false) {
        g_sampler.off.store(true);
        return note("melee sampling: off by kiln/config/combat.json (meleeSampling: false)");
    }
    if (!feat("combat.melee_sampling") || !gf::combat::animGraphSlotsUpdate::tap_handSlots::is_resolved() ||
        !gf::combat::sequenceEventCollider::tap_colliderCreate::is_resolved() ||
        !gf::combat::sequenceEventCollider::tap_colliderMove::is_resolved() ||
        !gf::combat::castShapeInner::tap_contactWriter::is_resolved() ||
        !gf::combat::impactPrepareHelper::tap_impactContacts::is_resolved() ||
        !gf::combat::slotToWorld::is_resolved() || !gf::combat::castShape::is_resolved() ||
        !gf::combat::collisionBackend::is_resolved())
        return note("melee sampling: off, its sites did not resolve on this game build (combat.melee_sampling)");
    ks::SigValues v{};
    const bool all = cst("speed/hand.buffer", &v.hand_buffer) && cst("speed/hand.origin", &v.hand_origin) &&
                     cst("speed/hand.slots", &v.hand_slots) && cst("speed/hand.stride", &v.hand_stride) &&
                     cst("speed/hand.end", &v.hand_end) && cst("speed/col.event", &v.col_event) &&
                     cst("speed/col.collider", &v.col_collider) && cst("speed/event.colliders", &v.event_colliders) &&
                     cst("speed/event.duration_entry", &v.event_duration_entry) && cst("speed/event.slot", &v.event_slot) &&
                     cst("speed/cast.list", &v.cast_list) && cst("speed/cast.physics", &v.cast_physics) &&
                     cst("speed/cast.box", &v.cast_box) && cst("speed/impact.entity", &v.impact_entity) &&
                     cst("speed/impact.flags", &v.impact_flags) && cst("speed/impact.done", &v.impact_done) &&
                     cst("speed/impact.stream", &v.impact_stream);
    const char* bad = "a layout constant is missing";
    const auto L = all ? ks::layout_of(v, &bad) : std::nullopt;
    if (!L) {
        LOGW("melee sampling: %s is not the reviewed value", bad);
        return note("melee sampling: off, the game's layout differs from the reviewed build");
    }
    g_slayout = *L;
    g_sampler_parts = true;
}

// Creature attack speed's parts (on_ready, under g_mu): the authority's (the players' sequence and graph parts and wraps,
// the ActionSequence's runtime id fields, kiln.creatures' arsenals, kiln.world's lifetime ledger) and the presentation's
// (the client sites). The parts that are off say why in the creature status.
void creatures_ready() {
    std::string why;
    // Require reflection to agree with the sequence tap on the qualified builds.
    int64_t sid = -1, ttime = -1, ttype = -1, current = -1;
    bool fields = field_path("keen::actor::ActionSequence", "triggerContext.sequenceRuntimeId.sequenceId", &sid) &&
                        field_path("keen::actor::ActionSequence", "triggerContext.sequenceRuntimeId.triggerTime", &ttime) &&
                        field_path("keen::actor::ActionSequence", "triggerContext.triggerType", &ttype) && sid >= 0 && ttime >= 0 &&
                        ttype >= 0 && field_path("keen::actor::ActionSequence", "playbackContext.currentTime", &current) &&
                        current == 0x180;
    if (fields) g_clayout.seq_id = sid, g_clayout.trigger_time = ttime, g_clayout.trigger_type = ttype;
    int64_t hit = -1, death = -1;
    if (enum_value("keen::actor::ActionSequenceTrigger", "HitReaction", &hit) && hit >= 0 && hit <= 0xffff)
        g_clayout.hit_reaction = static_cast<int32_t>(hit);
    if (enum_value("keen::actor::ActionSequenceTrigger", "Death", &death) && death >= 0 && death <= 0xffff)
        g_clayout.death = static_cast<int32_t>(death);
    for (const char* name : {"Primary", "Primary_Tap", "Primary_Hold", "Heavy", "Secondary", "SpecialAbility",
                             "ExternalTrigger", "ExternalAbortAndOverride"}) {
        int64_t value = -1;
        if (enum_value("keen::actor::ActionSequenceTrigger", name, &value) && value > 0 && value < 64)
            g_clayout.attack_triggers |= uint64_t{1} << value;
        else if (std::strcmp(name, "ExternalTrigger") == 0)
            fields = false;
    }
    fields = fields && g_clayout.ok();
    const bool lifecycle = g_cworld && feat("world.lifecycle");
    if (!lifecycle) why += "creature world cleanup is unavailable (world.lifecycle); ";
    if (!g_cserver_pre) why += "no server Pre for creature attacks; ";
    if (g_api->side() == KILN_SIDE_CLIENT && !g_cclient_pre) why += "no client Pre for creature attacks; ";
    const bool sites = (g_parts & (KILN_SPEED_SEQUENCE | KILN_SPEED_GRAPH | KILN_SPEED_WRAPS)) ==
                       (KILN_SPEED_SEQUENCE | KILN_SPEED_GRAPH | KILN_SPEED_WRAPS) && g_world->game_program_info &&
                       g_world->header.size >= offsetof(KilnWorldApi, in_program) + sizeof(void*) &&
                       g_world->in_program && g_world->game_program_unwrap;
    if (!sites) why += "the sequence and graph sites or kiln.world's wraps are off (see kiln.combat.speed's status); ";
    if (!fields) why += "the game's sequence runtime fields or attack and reaction triggers are unavailable (kiln.types); ";
    g_creatures = static_cast<const KilnCreaturesApi*>(g_api->service(KilnStr{KILN_CREATURES_SERVICE, std::strlen(KILN_CREATURES_SERVICE)},
                                                                      KILN_CREATURES_VERSION));
    if (g_creatures && (g_creatures->header.version != KILN_CREATURES_VERSION ||
                        g_creatures->header.size < offsetof(KilnCreaturesApi, rules_status) + sizeof(void*) ||
                        !g_creatures->status || !g_creatures->arsenal_of || !g_creatures->arsenal_info || !g_creatures->rules_status ||
                        !feat("creatures.arsenals") || !feat("creatures.attacks") || !feat("creatures.arsenal_writer")))
        g_creatures = nullptr;
    const auto* l = static_cast<const KilnWorldLifetimeInternalApi*>(g_api->service(
        KilnStr{KILN_WORLD_LIFETIME_INTERNAL_SERVICE, sizeof(KILN_WORLD_LIFETIME_INTERNAL_SERVICE) - 1},
        KILN_WORLD_LIFETIME_INTERNAL_VERSION));
    if (l && l->header.version == KILN_WORLD_LIFETIME_INTERNAL_VERSION && l->header.size >= sizeof(KilnWorldLifetimeInternalApi) &&
        l->ready && l->current && l->same)
        g_lifetime = l;
    if (!g_creatures) why += "kiln.creatures has no arsenals here (creatures.attacks; update Kiln); ";
    if (!g_lifetime) why += "kiln.world publishes no entity lifetime ledger (world.entity_incarnation); ";
    uint32_t parts = 0;
    if (lifecycle && g_cserver_pre && sites && fields && g_creatures && g_lifetime) parts |= KILN_CREATURE_SPEED_AUTHORITY;
    if (g_api->side() == KILN_SIDE_CLIENT && lifecycle && g_cclient_pre && fields && sites && (g_parts & KILN_SPEED_PRESENTATION))
        parts |= KILN_CREATURE_SPEED_PRESENTATION;
    else if (g_api->side() == KILN_SIDE_CLIENT && fields && sites && !(g_parts & KILN_SPEED_PRESENTATION)) why += "the presentation sites are off on this game client (combat.action_speed.client); ";
    g_cparts.store(parts);
    {
        std::lock_guard lock(g_cmu);
        g_cdetail = why.empty() ? why : why.substr(0, why.size() - 2);
    }
    LOGI("creature attack speed: authority %s, presentation %s (sequence id +0x%llx, trigger time +0x%llx, HitReaction %d, "
         "Death %d)%s%s",
         (parts & KILN_CREATURE_SPEED_AUTHORITY) ? "yes" : "NO", (parts & KILN_CREATURE_SPEED_PRESENTATION) ? "yes" : "NO",
         static_cast<unsigned long long>(sid), static_cast<unsigned long long>(ttime), g_clayout.hit_reaction, g_clayout.death,
         why.empty() ? "" : ": ", why.c_str());
}

}  // namespace

namespace kc::speed {

void boot(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (!gf::bound()) gf::bind_from(api);
    const bool client = api->size >= offsetof(KilnApi, side) + sizeof(void*) && api->side && api->side() == KILN_SIDE_CLIENT;
    const bool has_current_entity = gf::world::currentEntityId::is_resolved();
    int64_t modrm = -1, time = -1, srv = 0, cli = 0, params = -1;
    const bool seq = feat("combat.action_speed") && has_current_entity &&
                     gf::combat::seqAdvance::tap_seqClock::is_resolved() &&
                     gf::combat::graphWrap::tap_graphBind::is_resolved() &&
                     gf::combat::graphEval::tap_entry::is_resolved() &&
                     cst("speed/seq.modrm", &modrm) && cst("speed/seq.time", &time) && cst("speed/graph.server_actor", &srv) &&
                     (modrm >> 6) == 2 && ((modrm & 7) == 6 || (modrm & 7) == 7) && time == 0x180;
    if (seq) {
        g_layout.seq_reg = static_cast<int>(modrm & 7);
        g_layout.server_actor = disp8(srv);
        g_parts |= KILN_SPEED_SEQUENCE | KILN_SPEED_GRAPH;
    } else {
        note("combat.action_speed is off on this game build (its sites did not resolve): action speed scales nothing");
    }
    if (client) {
        if (seq && feat("combat.action_speed.client") && cst("speed/graph.client_actor", &cli)) {
            g_layout.client_actor = disp8(cli);
            g_parts |= KILN_SPEED_PRESENTATION;
        } else if (seq) {
            note("combat.action_speed.client is off on this game client: the local player's swing is shown at the game's speed");
        }
    }
    if (feat("combat.bow_timing") && has_current_entity && gf::combat::rangedWeaponUpdate::tap_bowTiming::is_resolved() &&
        cst("speed/bow.params", &params) && params > 0 && params < 0x1000) {
        g_layout.bow_params = params;
        g_parts |= KILN_SPEED_BOW;
    } else {
        note("combat.bow_timing is off on this game build: bow, staff and wand charge and fire durations keep the game's timing");
    }
    int64_t fu_exec = -1, fu_actor = -1, fu_ctx = -1;
    uintptr_t fu_site = 0;
    if (feat("combat.combo_handover") && has_current_entity &&
        api->symbol(KilnStr{"speed/FollowUpTime", sizeof("speed/FollowUpTime") - 1}, &fu_site) == KILN_OK && fu_site &&
        cst("speed/fu.exec_time", &fu_exec) && fu_exec == 0x188 &&
        cst("speed/fu.actor", &fu_actor) && fu_actor >= 0 && fu_actor <= 0xFF &&
        cst("speed/fu.ctx", &fu_ctx) && fu_ctx >= 0 && fu_ctx < 0x2000) {
        g_follow_up_site = fu_site;
        g_layout.fu_actor = disp8(fu_actor);
        g_layout.fu_ctx = fu_ctx;
        g_layout.fu_ready = true;
        g_parts |= KILN_SPEED_COMBO_HANDOVER;
    } else {
        g_combo_detail += "combat.combo_handover did not resolve on this game build; ";
    }
    boot_sampler();
    LOGI("resolved: sequence clock %s, graph %s, bow timing %s, combo hand-over %s%s", (g_parts & KILN_SPEED_SEQUENCE) ? "yes" : "NO",
         (g_parts & KILN_SPEED_GRAPH) ? "yes" : "NO", (g_parts & KILN_SPEED_BOW) ? "yes" : "NO",
         (g_parts & KILN_SPEED_COMBO_HANDOVER) ? "yes" : "NO",
         client ? ((g_parts & KILN_SPEED_PRESENTATION) ? ", presentation yes" : ", presentation NO") : "");
    KilnHandle h = 0;
    g_cserver_pre = api->subscribe_tick(owner, KILN_TICK_PRE, &on_server_pre, nullptr, &h) == KILN_OK;
    if (api->size >= offsetof(KilnApi, subscribe_world) + sizeof(void*) && api->subscribe_world)
        g_cworld = api->subscribe_world(owner, &creature_world_event, nullptr, &h) == KILN_OK;
    if (client && api->size >= offsetof(KilnApi, subscribe_world_tick) + sizeof(void*) && api->subscribe_world_tick)
        g_cclient_pre = api->subscribe_world_tick(owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h) == KILN_OK;
    api->register_service(owner, KilnStr{KILN_ACTION_SPEED_SERVICE, std::strlen(KILN_ACTION_SPEED_SERVICE)}, &kTable);
    // kiln.internal.actionspeed: the items registry's attackSpeed back-end (Kiln-internal; kiln-content resolves it)
    if (api->register_service(owner, KilnStr{KILN_ACTIONSPEED_INTERNAL_SERVICE, std::strlen(KILN_ACTIONSPEED_INTERNAL_SERVICE)},
                              &kInternal) != KILN_OK)
        LOGW("kiln.internal.actionspeed could not be published: the items registry's attackSpeed leaves action speed alone");
}

void on_ready() {
    g_world = static_cast<const KilnWorldApi*>(g_api->service(KilnStr{KILN_WORLD_SERVICE, std::strlen(KILN_WORLD_SERVICE)}, 4));
    g_client = static_cast<const KilnClientApi*>(g_api->service(KilnStr{KILN_CLIENT_SERVICE, std::strlen(KILN_CLIENT_SERVICE)}, 1));
    if (g_client && g_client->header.size < offsetof(KilnClientApi, state) + sizeof(void*)) g_client = nullptr;
    g_items_api = static_cast<const KilnItemsApi*>(g_api->service(KilnStr{KILN_ITEMS_SERVICE, std::strlen(KILN_ITEMS_SERVICE)}, 1));
    if (g_items_api && g_items_api->header.size < offsetof(KilnItemsApi, item_info) + sizeof(void*)) g_items_api = nullptr;
    g_types = static_cast<const KilnTypesApi*>(g_api->service(KilnStr{KILN_TYPES_SERVICE, std::strlen(KILN_TYPES_SERVICE)}, 1));
    if (g_types && g_types->header.size < offsetof(KilnTypesApi, type_enum) + sizeof(void*)) g_types = nullptr;
    g_assets = static_cast<const KilnAssetsApi*>(g_api->service(KilnStr{KILN_ASSETS_SERVICE, std::strlen(KILN_ASSETS_SERVICE)}, 1));
    if (g_assets && g_assets->header.size < offsetof(KilnAssetsApi, resource_list) + sizeof(void*)) g_assets = nullptr;
    std::lock_guard lock(g_mu);
    if (wraps_api()) {
        g_parts |= KILN_SPEED_WRAPS;
        if (g_api->side() == KILN_SIDE_CLIENT) g_parts |= KILN_SPEED_PREDICTION;
    } else if (g_parts & (KILN_SPEED_SEQUENCE | KILN_SPEED_BOW | KILN_SPEED_COMBO_HANDOVER)) {
        g_parts &= ~(KILN_SPEED_SEQUENCE | KILN_SPEED_GRAPH | KILN_SPEED_BOW | KILN_SPEED_PRESENTATION | KILN_SPEED_COMBO_HANDOVER);
        g_combo_detail += "kiln.world's program wraps are not available; ";
        note("kiln.world's program wraps are not there (update Kiln): action speed cannot tell its runs apart and scales nothing");
    }
    // the routes read the action's trigger and used item; their offsets come from the game's reflection when it is there
    int64_t trig = 0x18, item = 0x38, cur = 0x180, wt = 0, ch = 8, fi = 0x10;
    const bool refl = field_path("keen::actor::ActionSequence", "triggerContext.triggerType", &trig) &&
                      field_path("keen::actor::ActionSequence", "triggerContext.usedItem.itemId", &item) &&
                      field_path("keen::actor::ActionSequence", "playbackContext.currentTime", &cur);
    if (refl && cur != 0x180) {
        g_parts &= ~(KILN_SPEED_SEQUENCE | KILN_SPEED_GRAPH | KILN_SPEED_PRESENTATION);
        note("the game's ActionSequence layout does not match the clock site: action speed is off");
    }
    g_layout.seq_trigger = trig;
    g_layout.seq_item = item;
    read_routes();
    if ((g_parts & KILN_SPEED_COMBO_HANDOVER) &&
        (g_layout.routes.primary < 0 || g_layout.routes.primary_tap < 0 || g_layout.routes.primary_hold < 0 ||
         g_layout.routes.heavy < 0 || g_layout.routes.special_ability < 0)) {
        g_parts &= ~KILN_SPEED_COMBO_HANDOVER;
        g_combo_detail += "the game's reflection lacks ActionSequenceTrigger Primary/Heavy/SpecialAbility; ";
    }
    // staffs and wands ride the bow site (since 0.2.0-dev.32.37): on where it is and the build names both types
    if ((g_parts & KILN_SPEED_BOW) && g_layout.routes.staff >= 0 && g_layout.routes.wand >= 0) g_parts |= KILN_SPEED_CAST;
    // the sampler's layouts against the game's reflection, where it is: any difference switches the sampler off
    if (g_sampler_parts) {
        struct Field { const char* type; const char* path; int64_t want; };
        const Field fields[] = {
            {"keen::ecs::AnimationGraphSlotComponentBase", "origin", g_slayout.hand_origin},
            {"keen::ecs::AnimationGraphSlotComponentBase", "localSlots", g_slayout.hand_slots},
            {"keen::ecs::CollisionEvent", "entityB", 4},
            {"keen::ecs::CollisionEvent", "queryId", 8},
            {"keen::ecs::SequenceEventCollider", "subSequenceId", 4},
            {"keen::actor::ActionSequence", "triggerContext.sequenceRuntimeId.sequenceId", 0},
            {"keen::actor::ActionSequence", "playbackContext.subSequenceId", 0x170},
        };
        for (const Field& f : fields) {
            int64_t got = -1;
            if (field_path(f.type, f.path, &got) && got != f.want) {
                LOGW("melee sampling: %s.%s is at +0x%llx in this game, the sampler reads +0x%llx", f.type, f.path,
                     static_cast<unsigned long long>(got), static_cast<unsigned long long>(f.want));
                sampler_off("the game's reflected layout differs from the reviewed build");
                break;
            }
        }
        // since 0.2.0-dev.32.16 by name, failing closed: the hands the sampler follows (keen::AttachmentSlot HandR,
        // HandL: slots of the captured hand buffer and bits of its 64-bit mask) and Kiln's views of
        // keen::ecs::CollisionEvent and keen::WorldTransform. A name the build lacks or a view that differs turns the
        // sampler off; action speed keeps working.
        if (g_sampler_parts) {
            const int64_t slots = g_slayout.hand_stride > 0 ? g_slayout.hand_end / g_slayout.hand_stride : 0;
            const auto hand_ok = [slots](int64_t v) { return v >= 0 && v < slots && v < 64; };
            int64_t hr = -1, hl = -1;
            std::string why;
            using ks::CollisionEvent;
            using ks::WorldXform;
            const bool hands = enum_value("keen::AttachmentSlot", "HandR", &hr) && enum_value("keen::AttachmentSlot", "HandL", &hl) &&
                               hand_ok(hr) && hand_ok(hl) && hr != hl;
            if (!hands) why = "keen::AttachmentSlot has no HandR and HandL inside the hand slots on this build (kiln.types)";
            const bool views = hands &&
                               kc::check_view(g_types, "keen::ecs::CollisionEvent", sizeof(CollisionEvent),
                                       {{"entityA", offsetof(CollisionEvent, entity_a), sizeof(uint32_t)},
                                        {"entityB", offsetof(CollisionEvent, entity_b), sizeof(uint32_t)},
                                        {"queryId", offsetof(CollisionEvent, query_id), sizeof(uint32_t)},
                                        {"position", offsetof(CollisionEvent, position), sizeof(CollisionEvent::position)},
                                        {"normal", offsetof(CollisionEvent, normal), sizeof(CollisionEvent::normal)},
                                        {"colliderFlagsB", offsetof(CollisionEvent, collider_flags_b), sizeof(uint32_t)}},
                                       &why) &&
                               kc::check_view(g_types, "keen::WorldTransform", sizeof(WorldXform),
                                       {{"position", offsetof(WorldXform, pos), sizeof(WorldXform::pos)},
                                        {"orientation", offsetof(WorldXform, rot), sizeof(WorldXform::rot)},
                                        {"scale", offsetof(WorldXform, scale), sizeof(WorldXform::scale)}},
                                       &why);
            if (views) g_slayout.hand_r = hr, g_slayout.hand_l = hl;
            else sampler_off(why.c_str());
        }
        int64_t sid = 0, sub = 0x170;
        if (field_path("keen::actor::ActionSequence", "triggerContext.sequenceRuntimeId.sequenceId", &sid)) g_layout.seq_id = sid;
        if (field_path("keen::actor::ActionSequence", "playbackContext.subSequenceId", &sub)) g_layout.seq_sub = sub;
    }
    if (field_path("keen::ranged_weapon::WeaponParameters", "weaponType", &wt) &&
        field_path("keen::ranged_weapon::WeaponParameters", "chargeDuration", &ch) &&
        field_path("keen::ranged_weapon::WeaponParameters", "fireDuration", &fi))
        g_layout.bow_type = wt, g_layout.bow_charge = ch, g_layout.bow_fire = fi;
    LOGI("routes: ActionSequence trigger +0x%llx, used item +0x%llx (%s); kiln.items %s, kiln.client %s",
         static_cast<unsigned long long>(trig), static_cast<unsigned long long>(item), refl ? "reflection" : "the reviewed build's offsets",
         g_items_api ? "found" : "MISSING", g_client ? "found" : "MISSING");
    creatures_ready();
}

}  // namespace kc::speed
