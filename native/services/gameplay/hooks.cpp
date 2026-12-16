// SPDX-License-Identifier: MIT
// gate: binder gameplay (the game's build, terraform and natural-spawn calls: their events dispatch through event:Gameplay; a zone's denial counts for its owner)
// Hooks inside the sim step (game worker threads, in parallel with other programs). They only (a) ask the zone table,
// which is an immutable snapshot, and (b) append a record under a mutex; Post reports the records on the tick thread.
//  - g38_building core: PlaceBlueprint / PlaceProp / DismantleBlock(2) / PickUpProp return the success flag the game
//    passes to BuildFinish (which commits or rolls back the inventory transaction and sends UiBuildingEvent); a zone
//    makes them return false without running, i.e. the game's own "could not build" path. PlaceProp is wrapped from
//    inside since 0.2.0-dev.32.12 (tap_body / tap_done / tap_doneFalse), not at its entry, which Building Tools compares.
//  - TerraformImpact: the impact function of impact_nodes::Terraforming; a zone makes it return the impact error result
//    it returns itself when an argument is missing (code 0x18), before any voxel or inventory work. Subscribed at
//    priority 0 (inside kiln.tools at priority 150 and kiln.rules at priority 100). Since 0.2.0-dev.32.37 the call's
//    owner is resolved as the game resolves it (terra_owner.h: a tool's root, else the impact's ImpactHierarchy) and
//    the zones are asked about the whole sphere it works on; an unowned call (an explosion, an enemy) is refused by
//    every zone that denies terraforming.
//  - CraftRecipe: observed only (result code and recipe); an automated station's cycle once, at its end (craft_phase.h).
//  - QueueSpawn: called by random_spawner (identified by ev.caller()); a zone makes it report "no entity"
//    (*out = 0), which the spawner handles as it does the engine refusing a template.
#ifdef _WIN32
#include <windows.h>
#endif

#include <algorithm>
#include <array>

#include "demand_hooks.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/world.g.h"
#include "internal.h"
#include "terra_owner.h"
#include "kiln_mid_frames.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_spawn.h"

namespace kg {
namespace {
namespace gf = kiln::gate::functions;

const KilnSpawnApi* g_spawn = nullptr;

struct Record {
    uint32_t kind;
    uint32_t op;
    KilnEntity actor, target;
    uint32_t id, id2;
    int32_t result;
    uint32_t zone;
    uint32_t object;  // a protected object refused it (kiln.gameplay.protect; PICK_UP_PROP)
    KilnVec3 pos;
    uint8_t guid[16];
    uint32_t nout;
    KilnGameplayItem out[KILN_GAMEPLAY_MAX_OUTPUTS];
    bool replaced;  // SPAWN: a spawn_replace rule swapped the template
};

std::mutex g_mu;
std::vector<Record> g_recs;
std::atomic<uint32_t> g_dropped{0};

void push(const Record& r) {
    std::lock_guard lock(g_mu);
    if (g_recs.size() >= 8192) {
        g_dropped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    g_recs.push_back(r);
}

Record make(uint32_t kind, uint32_t op, KilnEntity actor) {
    Record r{};
    r.kind = kind;
    r.op = op;
    r.actor = actor;
    return r;
}

inline KilnEntity op_player(const uint8_t* op) {
    KilnEntity e = 0;
    std::memcpy(&e, op + L.op_player, 4);
    return e;
}

inline bool want_build() {
    return build_installed() && has_subscribers(KILN_GAMEPLAY_BUILD);
}

// Fixed-capacity per-thread stack so nested calls never reallocate and pointers into frames stay stable.
template <typename T, size_t Cap = 16>
struct CallStack {
    std::array<T, Cap> frames{};
    size_t depth = 0;
    T* push() noexcept {
        if (depth >= Cap) return nullptr;
        return &frames[depth++];
    }
    T* top() noexcept { return depth ? &frames[depth - 1] : nullptr; }
    void pop() noexcept {
        if (depth) --depth;
    }
};

// ---- building ----
struct BuildPending {
    uint32_t op_kind;
    KilnEntity player;
    uint32_t item;
    KilnEntity target;
    KilnVec3 pos;
    void* op_ptr;
    void* arg_ptr;
};
thread_local CallStack<BuildPending> t_build;

// During hosted play both worlds can run PlaceBlueprint. Compare the operation's
// ProgramContext -> job -> storage with the server world as in kiln.tools. A
// coordinate or timestamp filter would merge distinct edits in the same tick.
struct PlacementWorld {
    const void* op;
    uintptr_t storage = 0;
};
void read_placement_world(void* arg) {
    auto& w = *static_cast<PlacementWorld*>(arg);
    uintptr_t context = 0, job = 0;
    std::memcpy(&context, w.op, sizeof context);
    if (!context) return;
    std::memcpy(&job, reinterpret_cast<const void*>(context), sizeof job);
    if (job) std::memcpy(&w.storage, reinterpret_cast<const void*>(job + L.job_storage), sizeof w.storage);
}

struct BlockBounds {
    const void* op;
    const void* payload;
    KilnVec3 lo{}, hi{};
    bool found = false;
};
void read_block_bounds(void* arg) {
    auto& b = *static_cast<BlockBounds*>(arg);
    const auto* op = static_cast<const uint8_t*>(b.op);
    const auto* payload = static_cast<const uint8_t*>(b.payload);
    void* buildings = nullptr;
    uint64_t key;
    std::memcpy(&buildings, op + L.op_buildings, sizeof buildings);
    std::memcpy(&key, payload + L.dismantle_key, sizeof key);
    const uint8_t layer = op[L.op_layer];
    if (!buildings || !layer) return;
    // LookupBuildingBlock writes through byte 64. The two unsigned half-metre
    // grid endpoints can arrive in either order (see docs/re/gameplay.md).
    struct alignas(16) BlockRecord {
        uint64_t key;
        uint32_t metadata[2], a[3], b[3];
        uint8_t tail[25];
    } out{};
    // kiln-game-value: kept: gameplay.build requires @gameplay/BlockLookup.bounds and .end to verify these stores per build.
    static_assert(offsetof(BlockRecord, a) == 16 && offsetof(BlockRecord, b) == 28);
    const auto r = gf::gameplay::lookupBuildingBlock::call(g_owner, &out, buildings, layer, key);
    if (!r.ok() || r.value != 1 || out.key != key) return;
    const auto lo = [&](int i) { return (std::min)(out.a[i], out.b[i]) * 0.5; };
    const auto hi = [&](int i) { return (std::max)(out.a[i], out.b[i]) * 0.5; };
    b.lo = {lo(0), lo(1), lo(2)};
    b.hi = {hi(0), hi(1), hi(2)};
    b.found = true;
}

template <typename BeforeEv>
void build_before(BeforeEv& ev, uint32_t op_kind, uint32_t action, void* arg, double x, double y, double z,
                  KilnEntity target, const BlockBounds* bounds = nullptr) {
    const auto* op = static_cast<const uint8_t*>(ev.op);
    const KilnEntity player = op_player(op);
    const uint32_t zone = bounds ? zone_check_box(player, bounds->lo, bounds->hi, action)
                                 : zone_check(player, x, y, z, action);
    if (zone) {
        S.denied.fetch_add(1, std::memory_order_relaxed);
        gate_zone_denied(zone);
        Record r = make(KILN_GAMEPLAY_BUILD, op_kind, player);
        r.id = ev.item;
        r.target = target;
        r.result = -1;
        r.zone = zone;
        r.pos = KilnVec3{x, y, z};
        push(r);
        ev.cancel(0);
        return;
    }
    if (BuildPending* p = t_build.push()) {
        *p = BuildPending{op_kind, player, ev.item, target, KilnVec3{x, y, z}, ev.op, arg};
    }
}

void build_after(uint32_t op_kind, void* op_ptr, void* arg_ptr, uint32_t item, bool cancelled, uint8_t ok) {
    BuildPending* p = t_build.top();
    if (!p || p->op_kind != op_kind || p->op_ptr != op_ptr || p->arg_ptr != arg_ptr || p->item != item) return;
    const BuildPending cur = *p;
    t_build.pop();
    if (!cancelled && want_build()) {
        Record r = make(KILN_GAMEPLAY_BUILD, cur.op_kind, cur.player);
        r.id = cur.item;
        r.target = cur.target;
        r.result = ok ? 1 : 0;
        r.pos = cur.pos;
        push(r);
    }
}

void on_place_block_before(gf::gameplay::placeBlueprint::BeforeEvent& ev) {
    if (!build_installed()) return;
    const auto server = build_storage.load(std::memory_order_acquire);
    if (!server) return;
    PlacementWorld w{ev.op};
    unsigned long code = 0;
    if (!ev.op || !seh_call(&read_placement_world, &w, &code) || !w.storage) {
        if (zones_any(KILN_GAMEPLAY_DENY_BUILD)) ev.cancel(0);
        return;
    }
    if (w.storage != server) return;
    const auto* xf = static_cast<const float*>(ev.transform);
    build_before(ev, KILN_GAMEPLAY_BUILD_PLACE_BLOCK, KILN_GAMEPLAY_DENY_BUILD, ev.transform, xf[0], xf[1], xf[2], 0);
}
void on_place_block_after(gf::gameplay::placeBlueprint::AfterEvent& ev) {
    build_after(KILN_GAMEPLAY_BUILD_PLACE_BLOCK, ev.op, ev.transform, ev.item, ev.cancelled(), ev.result());
}

void on_dismantle_before(gf::gameplay::dismantleBlock::BeforeEvent& ev) {
    if (!build_installed()) return;
    const auto* xf = static_cast<const float*>(ev.transform);
    build_before(ev, KILN_GAMEPLAY_BUILD_DISMANTLE, KILN_GAMEPLAY_DENY_BREAK, ev.transform, xf[0], xf[1], xf[2], 0);
}
void on_dismantle_after(gf::gameplay::dismantleBlock::AfterEvent& ev) {
    build_after(KILN_GAMEPLAY_BUILD_DISMANTLE, ev.op, ev.transform, ev.item, ev.cancelled(), ev.result());
}

void on_dismantle2_before(gf::gameplay::dismantleBlock2::BeforeEvent& ev) {
    if (!build_installed()) return;
    BlockBounds b{ev.op, ev.transform};
    unsigned long code = 0;
    if (!ev.op || !ev.transform || !seh_call(&read_block_bounds, &b, &code) || !b.found) {
        // No position is better than an invented event at the origin. A protected
        // world must not accept a break whose target could not be checked.
        if (zones_any(KILN_GAMEPLAY_DENY_BREAK)) ev.cancel(0);
        return;
    }
    build_before(ev, KILN_GAMEPLAY_BUILD_DISMANTLE, KILN_GAMEPLAY_DENY_BREAK, ev.transform,
                 (b.lo.x + b.hi.x) * 0.5, (b.lo.y + b.hi.y) * 0.5, (b.lo.z + b.hi.z) * 0.5, 0, &b);
}
void on_dismantle2_after(gf::gameplay::dismantleBlock2::AfterEvent& ev) {
    build_after(KILN_GAMEPLAY_BUILD_DISMANTLE, ev.op, ev.transform, ev.item, ev.cancelled(), ev.result());
}

void on_pick_up_before(gf::gameplay::pickUpProp::BeforeEvent& ev) {
    if (!build_installed()) return;
    const auto* op = static_cast<const uint8_t*>(ev.op);
    const auto* what = static_cast<const uint32_t*>(ev.what);
    const KilnEntity prop = what[0];
    KilnVec3 p{};
    entity_position(prop, &p);  // a placed prop: static; read-only from a worker (guarded)
    // a protected object refuses its own pick-up first (kiln.gameplay.protect: the object snapshot, lock-free)
    if (const uint32_t obj = object_check(op_player(op), prop, KILN_GAMEPLAY_DENY_BREAK)) {
        S.denied.fetch_add(1, std::memory_order_relaxed);
        Record r = make(KILN_GAMEPLAY_BUILD, KILN_GAMEPLAY_BUILD_PICK_UP_PROP, op_player(op));
        r.id = ev.item;
        r.target = prop;
        r.result = -1;
        r.object = obj;
        r.pos = p;
        push(r);
        ev.cancel(0);
        return;
    }
    build_before(ev, KILN_GAMEPLAY_BUILD_PICK_UP_PROP, KILN_GAMEPLAY_DENY_BREAK, ev.what, p.x, p.y, p.z, prop);
}
void on_pick_up_after(gf::gameplay::pickUpProp::AfterEvent& ev) {
    build_after(KILN_GAMEPLAY_BUILD_PICK_UP_PROP, ev.op, ev.what, ev.item, ev.cancelled(), ev.result());
}

// PlaceProp(op, desc, item), wrapped from inside: Building Tools (0.35.2) redirects the place-prop program's call of it
// only while the function starts with its own 12 bytes (sigdb/foreign/building-tools.json PropPlaceCall), so nothing
// of Kiln's sits on them. gameplay.placeProp.body is the first instruction after the prologue (rcx, rdx, r8d still the
// arguments); a denial resumes at gameplay/PlacePropFalse, the function's own `xor al, al` exit for an empty descriptor,
// with the frame as the prologue left it, so it returns false without running. An allowed call is paired by its rsp
// (kiln_mid_frames.hpp) with gameplay.placeProp.done or gameplay.placeProp.doneFalse, where al is the result.
// Building Tools' own calls of PlaceProp (one per object of a line) pass both sites the same way.
// place_prop_sigdb_test.py checks the sites on every pinned exe.
struct PropCall {
    PropCall(KilnEntity player_, uint32_t item_, KilnVec3 pos_) : player(player_), item(item_), pos(pos_) {}
    KilnEntity player;
    uint32_t item;
    KilnVec3 pos;
};
thread_local kiln::MidFrames<PropCall> t_prop;

void on_prop_body(gf::gameplay::placeProp::tap_body::ModifyEvent& ev) {
    if (!build_installed()) return;
    const auto rsp = reinterpret_cast<uintptr_t>(ev.frameRsp);
    // An earlier call may have unwound without a result checkpoint. Retire it (and abandoned nested calls) even
    // when this call is denied: otherwise its false checkpoint could consume a stale call at the same rsp.
    if (t_prop.leave(rsp)) t_prop.pop();
    const auto* op = static_cast<const uint8_t*>(ev.propArgs);
    const auto* desc = static_cast<const uint8_t*>(ev.worldCtx);
    const auto item = static_cast<uint32_t>(reinterpret_cast<uintptr_t>(ev.extra));
    float p[3];
    std::memcpy(p, desc + 0x10, sizeof p);  // desc: +0 template GUID, +0x10 position (float metres), +0x1c rotation
    const KilnEntity player = op_player(op);
    const KilnVec3 pos{p[0], p[1], p[2]};
    if (const uint32_t zone = zone_check(player, pos.x, pos.y, pos.z, KILN_GAMEPLAY_DENY_BUILD)) {
        S.denied.fetch_add(1, std::memory_order_relaxed);
        gate_zone_denied(zone);
        Record rec = make(KILN_GAMEPLAY_BUILD, KILN_GAMEPLAY_BUILD_PLACE_PROP, player);
        rec.id = item;
        rec.result = -1;
        rec.zone = zone;
        rec.pos = pos;
        push(rec);
        ev.nextIp = reinterpret_cast<void*>(fn.place_prop_false);  // the game's return false: xor al, al and epilogue
        return;
    }
    t_prop.enter(rsp, player, item, pos);
}

void on_prop_done_common(void* frame_rsp, uint8_t result) {
    PropCall* c = t_prop.leave(reinterpret_cast<uintptr_t>(frame_rsp));
    if (!c) return;
    if (want_build()) {
        Record rec = make(KILN_GAMEPLAY_BUILD, KILN_GAMEPLAY_BUILD_PLACE_PROP, c->player);
        rec.id = c->item;
        rec.result = result ? 1 : 0;
        rec.pos = c->pos;
        push(rec);
    }
    t_prop.pop();
}

// ---- terraforming impact ----
// Since 0.2.0-dev.32.37 every call is checked, whoever it acts for (terra_owner.h): a player's tool (argument 0), a
// player's explosion (the impact's ImpactHierarchy names the player: a thrown TNT's crater) or an unowned one (an enemy's
// terrain damage, a barrel, a meteor, Kiln's RunImpact without a root), which no zone allows. The zones are asked about
// the whole sphere the call works on (its position +- its largest range), not its point. Before, a call without
// argument 0 was let through unchecked, and a hit next to a zone dug into it.
struct TerraRead {
    const void* args;
    const void* ctx;
    terra::Layout layout;
    terra::Call call;
};

void read_terra_args(void* p) {
    auto* t = static_cast<TerraRead*>(p);
    terra::read(t->args, t->ctx, t->layout, &t->call);
}

terra::Layout terra_layout() {
    terra::Layout l;
    l.arg_offset = L.arg_offset, l.arg_base = L.arg_base, l.arg_stride = L.arg_stride;
    l.owner = F.terraform_owner;
    l.ctx_iter = L.terra_ctx_iter, l.iter_hier = L.terra_iter_hier, l.hier_root = L.terra_hier_root,
    l.hier_perm = L.terra_hier_perm;
    l.kind_add = L.terra_kind_add, l.kind_flatten = L.terra_kind_flatten, l.kind_flatten_h = L.terra_kind_flatten_h;
    return l;
}

// ---- terraform exemptions (terraform_exempt: an impact entity whose calls Kiln's zones do not refuse) ----
struct Exempt {
    KilnOwner owner;
    KilnEntity entity;
    uint64_t until;  // the last server step it holds
};
std::mutex g_exempt_mu;
std::vector<Exempt> g_exempt;
std::atomic<uint32_t> g_exempt_count{0};
constexpr size_t kMaxExempt = 256;

// The entity the impact program runs on, through the game's own CurrentEntityId on the iterator's accessor.
uint32_t impact_entity_game(uintptr_t accessor) {
    if (!accessor) return 0;
    uint32_t e = 0;
    const auto r = gf::world::currentEntityId::call(g_owner, reinterpret_cast<void*>(accessor), &e);
    return r.ok() && r.value ? *static_cast<const uint32_t*>(r.value) : 0;
}
uint32_t (*g_impact_entity)(uintptr_t accessor) = &impact_entity_game;  // the host test replaces it

// The impact entity of a call can be told (the game's CurrentEntityId, or the host test's stand-in).
bool impact_entity_known() { return g_impact_entity != &impact_entity_game || gf::world::currentEntityId::is_resolved(); }

bool exempt(uintptr_t accessor) {
    if (!g_exempt_count.load(std::memory_order_acquire) || !accessor) return false;
    if (!impact_entity_known()) return false;
    const uint32_t e = g_impact_entity(accessor);
    if (!e) return false;
    std::lock_guard lock(g_exempt_mu);
    for (const Exempt& x : g_exempt)
        if (x.entity == e && x.until >= g_step) return true;
    return false;
}

struct TerraPending {
    void* out;
    void* args;
    void* ctx;
    uint32_t player;
    uint32_t type;
    KilnVec3 pos;
    bool report;  // a player's own tool: its result is reported as a BuildEvent (as before 0.2.0-dev.32.37)
};
thread_local CallStack<TerraPending> t_terra;

void on_terraform_before(gf::gameplay::terraformImpact::BeforeEvent& ev) {
    if (!hooks_installed(KILN_GAMEPLAY_HOOK_TERRAFORM)) return;
    TerraRead t{ev.args, ev.ctx, terra_layout(), {}};
    unsigned long code = 0;
    const bool read = ev.args && ev.ctx && seh_call(&read_terra_args, &t, &code) && t.call.ok;
    if (!read) return;
    const terra::Actor who = terra::actor_of(t.call);
    // Unknown: the owner could not be read on this build (gameplay.terraform_owner off): such a call is let through as
    // before 0.2.0-dev.32.37. A tool's root that is no player (a creature's own tool program) stays unchecked, as before.
    if (who.kind == terra::Owner::Unknown) return;
    // BuildEvents: a zone's refusal is reported for the player it refused (a tool's, or a player's explosion: their thrown
    // TNT's crater); a call that ran only for a player's own tool, as before 0.2.0-dev.32.37 (no zone, no change: a thrown
    // bomb's crater is no BuildEvent, so Kiln.Quests' terraform objectives count what they counted)
    const bool reportable = who.kind == terra::Owner::Tool || who.kind == terra::Owner::Player;
    const KilnEntity actor = who.kind == terra::Owner::Unowned ? KILN_GAMEPLAY_UNOWNED : who.entity;
    const double x = fixed_to_m(t.call.pos[0]), y = fixed_to_m(t.call.pos[1]), z = fixed_to_m(t.call.pos[2]);
    uint32_t zone = 0;
    if (zones_any(KILN_GAMEPLAY_DENY_TERRAFORM) && !exempt(t.call.iter_accessor)) {
        zone = t.call.range > 0 ? zone_check_sphere(actor, KilnVec3{x, y, z}, t.call.range, KILN_GAMEPLAY_DENY_TERRAFORM)
                                : zone_check(actor, x, y, z, KILN_GAMEPLAY_DENY_TERRAFORM);
        if (zone == kZoneUndecided) zone = zone_check(actor, x, y, z, KILN_GAMEPLAY_DENY_TERRAFORM);
    }
    if (zone) {
        S.denied.fetch_add(1, std::memory_order_relaxed);
        gate_zone_denied(zone);
        // An unowned call has no player to report it for: counted for the zone's owner, no BuildEvent.
        if (reportable) {
            Record r = make(KILN_GAMEPLAY_BUILD, KILN_GAMEPLAY_BUILD_TERRAFORM, who.entity);
            r.id2 = t.call.type;
            r.result = -1;
            r.zone = zone;
            r.pos = KilnVec3{x, y, z};
            push(r);
        }
        // The function's own early exit when an argument is missing: {u8 code 0x18; u32 0 at +4; u8 0 at +8}.
        auto* out = static_cast<uint8_t*>(ev.resultOut);
        out[0] = 0x18;
        std::memset(out + 4, 0, 4);
        out[8] = 0;
        ev.cancel(ev.resultOut);
        return;
    }
    if (TerraPending* p = t_terra.push()) {
        *p = TerraPending{ev.resultOut, ev.args, ev.ctx, who.entity, t.call.type, KilnVec3{x, y, z},
                          who.kind == terra::Owner::Tool};
    }
}

void on_terraform_after(gf::gameplay::terraformImpact::AfterEvent& ev) {
    TerraPending* p = t_terra.top();
    if (!p || p->out != ev.resultOut || p->args != ev.args || p->ctx != ev.ctx) return;
    const TerraPending cur = *p;
    t_terra.pop();
    if (cur.report && !ev.cancelled() && has_subscribers(KILN_GAMEPLAY_BUILD)) {
        const auto* res = static_cast<const uint8_t*>(ev.result());
        Record r = make(KILN_GAMEPLAY_BUILD, KILN_GAMEPLAY_BUILD_TERRAFORM, cur.player);
        r.id2 = cur.type;
        r.result = res && res[0] == 0 ? 1 : 0;
        r.pos = cur.pos;
        push(r);
    }
}

// ---- craft core ----
struct RecipeRead {
    const uint8_t* recipe;
    uint32_t id;
    uint32_t n;
    KilnGameplayItem out[KILN_GAMEPLAY_MAX_OUTPUTS];
};

void read_recipe(void* p) {
    auto* r = static_cast<RecipeRead*>(p);
    std::memcpy(&r->id, r->recipe + 0x10, 4);
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, r->recipe + 0x30, 4);  // outputs: BlobArray {i32 self-relative offset; u32 count}, 24-byte items
    std::memcpy(&count, r->recipe + 0x34, 4);
    r->n = 0;
    if (count > 64) return;
    const uint8_t* items = r->recipe + 0x30 + rel;
    for (uint32_t i = 0; i < count && r->n < KILN_GAMEPLAY_MAX_OUTPUTS; ++i) {
        std::memcpy(&r->out[r->n].item, items + i * 24 + 0x10, 4);
        std::memcpy(&r->out[r->n].count, items + i * 24 + 0x14, 4);
        ++r->n;
    }
}

// kiln.stations excludes this station from a craft's output sources. No-op when kiln-items.dll has no such export. Looked
// up once, at the first craft: every service DLL is loaded before a world runs.
void note_craft_station(uint32_t station, int active) {
    using SetFn = void (*)(uint32_t, int);
    static const SetFn set = [] {
#ifdef _WIN32
        const HMODULE m = GetModuleHandleW(L"kiln-items.dll");
        return m ? reinterpret_cast<SetFn>(GetProcAddress(m, "kiln_stations_set_craft_context")) : nullptr;
#else
        return SetFn{};  // the host test has no kiln-items.dll
#endif
    }();
    if (set) set(station, active);
}

// kiln.stations writes one kiln.log line for a player's craft that crafting sources could pay, saying how far its payment got
// (GitHub #132 follow-up). No-op when kiln-items.dll has no such export.
void note_craft_done(const uint32_t* ctx, const uint8_t* recipe, int32_t rc) {
    using DoneFn = void (*)(uint32_t, uint32_t, uint32_t, int32_t);
    static const DoneFn done = [] {
#ifdef _WIN32
        const HMODULE m = GetModuleHandleW(L"kiln-items.dll");
        return m ? reinterpret_cast<DoneFn>(GetProcAddress(m, "kiln_stations_craft_done")) : nullptr;
#else
        return DoneFn{};
#endif
    }();
    if (!done || !ctx || craft_is_factory(ctx) || !(ctx[0] >= 1 && ctx[0] <= 1023)) return;  // players' crafts only
    uint32_t id = 0;
    if (recipe) {
        RecipeRead rr{recipe};
        unsigned long code = 0;
        if (seh_call(&read_recipe, &rr, &code)) id = rr.id;
    }
    done(ctx[0], ctx[1], id, rc);
}

struct CraftPending {
    void* ctx;
    void* recipe;
};
thread_local CallStack<CraftPending> t_craft;

void on_craft_before(gf::gameplay::craftRecipe::BeforeEvent& ev) {
    if (!hooks_installed(KILN_GAMEPLAY_HOOK_CRAFT)) return;
    CraftPending* p = t_craft.push();
    if (!p) return;
    *p = CraftPending{ev.ctx, ev.recipe};
    if (const auto* ctx = static_cast<const uint32_t*>(ev.ctx)) note_craft_station(ctx[1], 1);
}

void on_craft_after(gf::gameplay::craftRecipe::AfterEvent& ev) {
    CraftPending* p = t_craft.top();
    if (!p || p->ctx != ev.ctx || p->recipe != ev.recipe) return;
    t_craft.pop();
    const auto* ctx = static_cast<const uint32_t*>(ev.ctx);
    const auto* recipe = static_cast<const uint8_t*>(ev.recipe);
    if (ctx) note_craft_station(0, 0);
    if (ev.cancelled()) return;
    const int32_t rc = ev.result();
    note_craft_done(ctx, recipe, rc);
    // Automated stations (factory_station: operator == station, not a player) retry every step and call the core twice
    // per cycle (inputs at the start, outputs at the end): report the end of a successful cycle only. Craft requests
    // (handle_crafting_events) and players report every outcome (craft_phase.h).
    if (has_subscribers(KILN_GAMEPLAY_CRAFTED) && ctx && recipe && craft_reported(ctx, rc, L.craft_phase)) {
        Record r = make(KILN_GAMEPLAY_CRAFTED, 0, ctx[0]);
        r.target = ctx[1];
        r.id2 = ctx[2];
        r.result = rc;
        RecipeRead rr{recipe};
        unsigned long code = 0;
        if (seh_call(&read_recipe, &rr, &code)) {
            r.id = rr.id;
            r.nout = rr.n;
            std::memcpy(r.out, rr.out, sizeof r.out);
        }
        push(r);
    }
}

// ---- natural-spawn template replacement (spawn_replace) ----
// Written from any thread under the lock, read by the random spawner's worker under the lock (only while a rule exists).
struct Replace {
    KilnOwner owner;
    uint8_t from[16], to[16];
    float chance;
};
std::mutex g_replace_mu;
std::vector<Replace> g_replace;
std::atomic<bool> g_replace_any{false};
thread_local uint64_t t_rng = 0;

float rnd01() {
    if (!t_rng) t_rng = 0x9E3779B97F4A7C15ull ^ reinterpret_cast<uintptr_t>(&t_rng) ^ static_cast<uint64_t>(g_step);
    t_rng ^= t_rng << 13;
    t_rng ^= t_rng >> 7;
    t_rng ^= t_rng << 17;
    return static_cast<float>(t_rng >> 40) / static_cast<float>(1u << 24);
}

bool replacement(const uint8_t* guid, uint8_t out[16]) {
    if (!guid || !g_replace_any.load(std::memory_order_acquire)) return false;
    std::lock_guard lock(g_replace_mu);
    for (const Replace& r : g_replace)
        if (std::memcmp(r.from, guid, 16) == 0 && rnd01() < r.chance) {
            std::memcpy(out, r.to, 16);
            return true;
        }
    return false;
}

// ---- random spawner's spawn ----
struct SpawnPending {
    void* out;
    void* transform;
    KilnVec3 pos;
    uint8_t swapped[16];
    uint8_t guid[16];
    bool has_guid;
    bool replaced;
};
thread_local CallStack<SpawnPending> t_spawn;

void on_spawn_before(gf::gameplay::queueSpawn::BeforeEvent& ev) {
    if (!hooks_installed(KILN_GAMEPLAY_HOOK_SPAWN)) return;
    if (ev.caller() != fn.spawner_ret || !ev.out || !ev.transform) return;
    const auto* xf = static_cast<const int64_t*>(ev.transform);
    const auto* guid = static_cast<const uint8_t*>(ev.guid);
    const double x = fixed_to_m(xf[0]), y = fixed_to_m(xf[1]), z = fixed_to_m(xf[2]);
    const uint32_t zone = zone_check(0, x, y, z, KILN_GAMEPLAY_DENY_SPAWN);
    if (zone) {
        S.denied.fetch_add(1, std::memory_order_relaxed);
        gate_zone_denied(zone);
        *static_cast<uint32_t*>(ev.out) = 0;
        Record r = make(KILN_GAMEPLAY_SPAWN, 0, 0);
        r.zone = zone;
        r.result = -1;
        r.pos = KilnVec3{x, y, z};
        if (guid) std::memcpy(r.guid, guid, 16);
        push(r);
        ev.cancel(ev.out);
        return;
    }
    SpawnPending* p = t_spawn.push();
    if (!p) return;
    *p = SpawnPending{};
    p->out = ev.out;
    p->transform = ev.transform;
    p->pos = KilnVec3{x, y, z};
    p->has_guid = guid != nullptr;
    p->replaced = replacement(guid, p->swapped);
    if (p->replaced) {
        S.spawns_replaced.fetch_add(1, std::memory_order_relaxed);
        std::memcpy(p->guid, p->swapped, 16);
        ev.guid = p->swapped;
    } else if (guid) {
        std::memcpy(p->guid, guid, 16);
    }
}

void on_spawn_after(gf::gameplay::queueSpawn::AfterEvent& ev) {
    SpawnPending* p = t_spawn.top();
    if (!p || p->out != ev.out || p->transform != ev.transform) return;
    const SpawnPending cur = *p;
    t_spawn.pop();
    if (!ev.cancelled() && has_subscribers(KILN_GAMEPLAY_SPAWN)) {
        const auto* res = static_cast<const uint32_t*>(ev.result());
        Record r = make(KILN_GAMEPLAY_SPAWN, 0, res ? *res : 0);
        r.result = 1;
        r.pos = cur.pos;
        if (cur.has_guid) std::memcpy(r.guid, cur.guid, 16);
        r.replaced = cur.replaced;
        push(r);
    }
}

// ---- on-demand kiln.gate.functions target installers (detached for process lifetime; revoked on owner retirement) ----
template <typename BeforeSub, typename AfterSub>
KilnResult install_pair(bool& before_in, bool& after_in, BeforeSub&& sub_before, AfterSub&& sub_after) {
    // Subscribe after before before so an in-flight call can never push TLS state without an installed after to pop it.
    if (!after_in) {
        auto sub = sub_after();
        if (!sub) return sub.status();
        (void)sub.detach();
        after_in = true;
    }
    if (!before_in) {
        auto sub = sub_before();
        if (!sub) return sub.status();
        (void)sub.detach();
        before_in = true;
    }
    return KILN_OK;
}

#define KG_INSTALL_PAIR(name, ns, before_cb, after_cb, prio, label_str)                                               \
    KilnResult name(bool checked) {                                                                                   \
        static bool before_in = false;                                                                                \
        static bool after_in = false;                                                                                 \
        const uint32_t flags = checked ? KILN_GF_SUB_CHECKED : 0u;                                                    \
        return install_pair(                                                                                          \
            before_in, after_in,                                                                                      \
            [&] { return ns::before(g_owner, before_cb, prio, flags, label_str); },                                   \
            [&] { return ns::after(g_owner, after_cb, prio, flags, label_str); });                                    \
    }

KG_INSTALL_PAIR(install_place_block, gf::gameplay::placeBlueprint, &on_place_block_before, &on_place_block_after, 0, "gameplay/PlaceBlueprint")

KilnResult install_place_prop(bool checked) {
    // Result sites first, body site last (kiln_mid_frames.hpp): never leave an open call across install.
    // NEVER entry-hook gameplay.placeProp (Building Tools matches PlaceProp's first 12 bytes).
    namespace pp = gf::gameplay::placeProp;
    static bool done_false_in = false;
    static bool done_in = false;
    static bool body_in = false;
    const uint32_t flags = checked ? KILN_GF_SUB_CHECKED : 0u;
    if (!done_false_in) {
        auto sub = pp::tap_doneFalse::observe(
            g_owner, [](const pp::tap_doneFalse::Event& ev) { on_prop_done_common(ev.frameRsp, ev.result); }, 0, flags,
            "gameplay/PlacePropDoneFalse");
        if (!sub) return sub.status();
        (void)sub.detach();
        done_false_in = true;
    }
    if (!done_in) {
        const uintptr_t a_done = pp::tap_done::address();
        const uintptr_t a_df = pp::tap_doneFalse::address();
        if (a_done == 0 || a_done != a_df) {
            auto sub = pp::tap_done::observe(
                g_owner, [](const pp::tap_done::Event& ev) { on_prop_done_common(ev.frameRsp, ev.result); }, 0, flags,
                "gameplay/PlacePropDone");
            if (!sub) return sub.status();
            (void)sub.detach();
        }
        done_in = true;
    }
    if (!body_in) {
        auto sub = pp::tap_body::modify(g_owner, &on_prop_body, 0, flags, "gameplay/PlacePropBody");
        if (!sub) return sub.status();
        (void)sub.detach();
        body_in = true;
    }
    return KILN_OK;
}

KG_INSTALL_PAIR(install_dismantle, gf::gameplay::dismantleBlock, &on_dismantle_before, &on_dismantle_after, 0, "gameplay/DismantleBlock")
KG_INSTALL_PAIR(install_dismantle2, gf::gameplay::dismantleBlock2, &on_dismantle2_before, &on_dismantle2_after, 0, "gameplay/DismantleBlock2")
KG_INSTALL_PAIR(install_pick_up, gf::gameplay::pickUpProp, &on_pick_up_before, &on_pick_up_after, 0, "gameplay/PickUpProp")
KG_INSTALL_PAIR(install_craft, gf::gameplay::craftRecipe, &on_craft_before, &on_craft_after, 0, "gameplay/CraftRecipe")
// Priority 0 sits inside kiln.tools (priority 150) and kiln.rules (priority 100) so tool policy runs outermost.
KG_INSTALL_PAIR(install_terraform, gf::gameplay::terraformImpact, &on_terraform_before, &on_terraform_after, 0, "gameplay/TerraformImpact")
KG_INSTALL_PAIR(install_spawn, gf::gameplay::queueSpawn, &on_spawn_before, &on_spawn_after, 0, "gameplay/QueueSpawn")
#undef KG_INSTALL_PAIR

}  // namespace

void hooks_set_spawn_service(const void* p) { g_spawn = static_cast<const KilnSpawnApi*>(p); }

KilnResult hooks_spawn_replace(KilnOwner owner, const uint8_t* from, const uint8_t* to, float chance) {
    if (!F.spawn) return KILN_ERR_UNAVAILABLE;
    if (!from || !to || !(chance >= 0.f && chance <= 1.f)) return KILN_ERR_INVALID_ARGUMENT;
    if (chance>0 && !hooks_request(KILN_GAMEPLAY_HOOK_SPAWN,owner))
        return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_replace_mu);
    std::erase_if(g_replace, [&](const Replace& r) {
        return r.owner == owner && !std::memcmp(r.from, from, 16) && !std::memcmp(r.to, to, 16);
    });
    if (chance > 0.f) {
        Replace r{owner, {}, {}, chance};
        std::memcpy(r.from, from, 16);
        std::memcpy(r.to, to, 16);
        g_replace.push_back(r);
    }
    g_replace_any.store(!g_replace.empty(), std::memory_order_release);
    return KILN_OK;
}

uint32_t hooks_spawn_replace_clear(KilnOwner owner) {
    std::lock_guard lock(g_replace_mu);
    const size_t n = std::erase_if(g_replace, [&](const Replace& r) { return r.owner == owner; });
    g_replace_any.store(!g_replace.empty(), std::memory_order_release);
    return static_cast<uint32_t>(n);
}

KilnResult hooks_terraform_exempt(KilnOwner owner, KilnEntity entity, uint32_t steps) {
    if (!entity) return KILN_ERR_INVALID_ARGUMENT;
    // without the owner, unowned calls pass the zones anyway; without the impact's entity, no exemption could match
    if (!F.terraform || !F.terraform_owner || !impact_entity_known()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_exempt_mu);
    std::erase_if(g_exempt, [&](const Exempt& x) { return x.entity == entity || x.until < g_step; });
    if (steps) {
        if (g_exempt.size() >= kMaxExempt) {
            g_exempt_count.store(static_cast<uint32_t>(g_exempt.size()), std::memory_order_release);
            return KILN_ERR_BUFFER_TOO_SMALL;
        }
        g_exempt.push_back(Exempt{owner, entity, g_step + steps});
    }
    g_exempt_count.store(static_cast<uint32_t>(g_exempt.size()), std::memory_order_release);
    return KILN_OK;
}

uint32_t hooks_terraform_exempt_clear(KilnOwner owner) {
    std::lock_guard lock(g_exempt_mu);
    const size_t n = std::erase_if(g_exempt, [&](const Exempt& x) { return x.owner == owner || x.until < g_step; });
    g_exempt_count.store(static_cast<uint32_t>(g_exempt.size()), std::memory_order_release);
    return static_cast<uint32_t>(n);
}

void hooks_terraform_exempt_reset() {
    std::lock_guard lock(g_exempt_mu);
    g_exempt.clear();
    g_exempt_count.store(0, std::memory_order_release);
}

void hooks_set_impact_entity_for_test(uint32_t (*fn)(uintptr_t)) { g_impact_entity = fn ? fn : &impact_entity_game; }

bool hooks_install() {
    hooks_init_control();
    namespace pp = gf::gameplay::placeProp;
    const bool prop_ok = F.build && fn.place_prop_false != 0 &&
                         pp::tap_body::is_resolved() && pp::tap_done::is_resolved() && pp::tap_doneFalse::is_resolved();
    hook_register(KILN_GAMEPLAY_HOOK_BUILD, F.build && gf::gameplay::placeBlueprint::is_resolved(),
                  "gameplay/PlaceBlueprint", &install_place_block);
    hook_register(KILN_GAMEPLAY_HOOK_BUILD, prop_ok, "gameplay/PlaceProp", &install_place_prop);
    hook_register(KILN_GAMEPLAY_HOOK_BUILD, F.build && gf::gameplay::dismantleBlock::is_resolved(),
                  "gameplay/DismantleBlock", &install_dismantle);
    hook_register(KILN_GAMEPLAY_HOOK_BUILD, F.build && gf::gameplay::dismantleBlock2::is_resolved(),
                  "gameplay/DismantleBlock2", &install_dismantle2);
    hook_register(KILN_GAMEPLAY_HOOK_BUILD, F.build && gf::gameplay::pickUpProp::is_resolved(),
                  "gameplay/PickUpProp", &install_pick_up);
    hook_register(KILN_GAMEPLAY_HOOK_CRAFT, F.craft && gf::gameplay::craftRecipe::is_resolved(),
                  "gameplay/CraftRecipe", &install_craft);
    hook_register(KILN_GAMEPLAY_HOOK_TERRAFORM, F.terraform && gf::gameplay::terraformImpact::is_resolved(),
                  "gameplay/TerraformImpact", &install_terraform);
    hook_register(KILN_GAMEPLAY_HOOK_SPAWN, F.spawn && gf::gameplay::queueSpawn::is_resolved(),
                  "gameplay/QueueSpawn", &install_spawn);
    return F.craft || F.build || F.terraform || F.spawn;
}

void hooks_post() {
    if (g_exempt_count.load(std::memory_order_acquire)) {
        std::lock_guard lock(g_exempt_mu);
        std::erase_if(g_exempt, [](const Exempt& x) { return x.until < g_step; });
        g_exempt_count.store(static_cast<uint32_t>(g_exempt.size()), std::memory_order_release);
    }
    std::vector<Record> recs;
    {
        std::lock_guard lock(g_mu);
        recs.swap(g_recs);
    }
    if (const uint32_t d = g_dropped.exchange(0)) KG_W("%u hook record(s) dropped (more than 8192 in one step)", d);
    if (recs.empty()) return;
    S.hook_records += recs.size();
    for (auto& r : recs) {
        if (r.kind == KILN_GAMEPLAY_BUILD && r.op != KILN_GAMEPLAY_BUILD_TERRAFORM && !build_installed()) continue;
        KilnGameplayEvent ev;
        std::memset(&ev, 0, sizeof ev);
        ev.size = sizeof ev;
        ev.kind = r.kind;
        ev.step = g_step;
        ev.phase = KILN_GAMEPLAY_PHASE_POST;
        ev.actor = r.actor;
        ev.target = r.target;
        ev.id = r.id;
        ev.id2 = r.id2;
        ev.result = r.result;
        ev.op = r.op;
        ev.zone = r.zone;
        ev.object = r.object;
        ev.position = r.pos;
        std::memcpy(ev.guid, r.guid, 16);
        ev.output_count = r.nout;
        std::memcpy(ev.outputs, r.out, sizeof ev.outputs);
        if (r.zone || r.object) ev.flags |= KILN_GAMEPLAY_F_DENIED | KILN_GAMEPLAY_F_CANCELED;
        if (r.kind == KILN_GAMEPLAY_CRAFTED) entity_position(r.target, &ev.position);
        if (r.kind == KILN_GAMEPLAY_SPAWN && !r.zone) ev.flags |= KILN_GAMEPLAY_F_CANCELABLE;
        if (r.replaced) ev.flags |= KILN_GAMEPLAY_F_REPLACED;
        const bool canceled = dispatch(&ev);
        if (r.kind == KILN_GAMEPLAY_SPAWN && !r.zone && canceled && r.actor) {
            const KilnResult rc = g_spawn ? g_spawn->destroy(r.actor) : KILN_ERR_UNAVAILABLE;
            if (rc == KILN_OK) ++S.canceled;
            KG_I("natural spawn %u at (%.1f, %.1f, %.1f) canceled: %s", r.actor, r.pos.x, r.pos.y, r.pos.z,
                 rc == KILN_OK ? "destroyed" : "could not destroy it");
        }
    }
}

}  // namespace kg
