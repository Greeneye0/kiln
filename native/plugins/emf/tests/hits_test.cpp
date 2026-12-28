// SPDX-License-Identifier: MIT
// Host test of kiln-emf's v31 on_hit (api_hits.cpp, hits_model.cpp) through the production event relay
// (api_events.cpp) with fake kiln.world, kiln.combat and components: no game, no Wine.
//   hits_test            the relay: registration before and after on_ready, the conversion, health_after, weapon_item,
//                        faults, the gate (no queue read while nobody listens), world stop, the 16-callback limit
//   hits_test no-mods    no EMF mod loaded: no relay is registered and on_hit says why
//   hits_test no-relay   kiln.world refuses the relay: a registration made before on_ready is told, later ones refused
//   hits_test mod-event  a mod's own on_event("HitEvent") keeps the relay reading while no on_hit callback listens
//   hits_test bad-layout a game build whose HitEvent fields moved (sigdb combat/hit.flags) or whose reflected size
//                        differs: no relay, a registration made before on_ready is told, later ones refused
//   hits_test item-layout weapon_item read where kiln.types puts keen::ecs::ItemState.itemId: a build that moved it, one
//                        without it or with another size, no kiln.types (0, and kiln.log says why once)
#include <cstdarg>
#include <cstdio>
#include <map>
#include <set>
#include <string>
#include <vector>

#include "emf_internal.h"
#include "fake_game_types.h"
#include "hits_model.h"
#include "hit_rules_model.h"
#include <limits>
#include <thread>

static int failures = 0, checks = 0;
#define CHECK(x)                                                \
    do {                                                        \
        ++checks;                                               \
        if (!(x)) {                                             \
            ++failures;                                         \
            std::printf("FAIL %d: %s\n", __LINE__, #x);         \
        }                                                       \
    } while (0)

namespace kemf {
const KilnApi* g_api;
KilnOwner g_owner = 1;
uint32_t g_side = KILN_SIDE_SERVER;
Services S;
Paths P;
thread_local Context t_ctx;
static Mod mod_a, mod_b;
static Mod* active_mod = &mod_a;
static Mod* fault_mod = nullptr;  // guarded() reports a fault for this mod's callbacks (without calling them)
Mod* caller_mod(const void*) { return active_mod; }
Mod* mod_of_address(const void*) { return active_mod; }
std::vector<std::string> kiln_lines;
void logf(int, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    kiln_lines.emplace_back(buf);
}
std::map<const Mod*, std::vector<std::string>> mod_lines;
void mod_logf(const Mod* m, int, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    mod_lines[m].emplace_back(buf);
    if (std::getenv("KEMF_TEST_VERBOSE")) std::printf("  log %s\n", buf);
}
int unsupported_calls = 0, refusals = 0;
std::set<std::string> unsupported_fns;
void unsupported(const Mod*, const char* fn, const char*) {
    ++unsupported_calls;
    if (fn) unsupported_fns.insert(fn);
}
void refuse(const Mod*, const char*, const char*, bool) { ++refusals; }
void note_call(const char*) {}
void account(Mod*, uint64_t) {}
uint64_t qpc_ns() { return 0; }
bool guarded(Mod* m, const char*, ThunkFn f, void* p) {
    if (m && m == fault_mod) return false;
    f(p);
    return true;
}
bool seh_copy(void* d, const void* s, size_t n) {
    if (!s || !d) return false;
    std::memcpy(d, s, n);
    return true;
}
bool seh_read_u32(uintptr_t p, uint32_t* v) { return seh_copy(v, reinterpret_cast<void*>(p), 4); }
bool seh_read_u64(uintptr_t p, uint64_t* v) { return seh_copy(v, reinterpret_cast<void*>(p), 8); }
bool seh_read_u16(uintptr_t p, uint16_t* v) { return seh_copy(v, reinterpret_cast<void*>(p), 2); }
bool seh_call(ThunkFn f, void* p, unsigned long*, uintptr_t*) {
    f(p);
    return true;
}
void keep_adapter_mapped() {}
uint32_t fnv1a(std::string_view s) {
    uint32_t h = 2166136261u;
    for (auto c : s) h = (h ^ static_cast<uint8_t>(c)) * 16777619u;
    return h;
}
static uint32_t hit_event_size = 248;
uint32_t type_size(uint32_t hash) { return hash == fnv1a("keen::ecs::HitEvent") ? hit_event_size : 0; }
std::string format(const char*, ...) { return {}; }
// ItemState of weapon entities, as the game lays it out (kiln.types on every build Kiln has a record of:
// containedInSlotId {entityId +0, slotIndex +4} +0, itemId +8, 20 bytes): 900 holds item 0xABCD in slot 3 of inventory
// 0x1111; 901's component is too small to hold an itemId; 902 is a 24-byte ItemState of a build that moved itemId to +12
static uint8_t item_state[20], short_state[8], moved_state[24];
const void* component_of(EmfWorld*, uint32_t hash, uint32_t entity, uint64_t* size) {
    if (hash != fnv1a("keen::ecs::ItemState")) return nullptr;
    if (entity == 900) return *size = sizeof item_state, item_state;
    if (entity == 901) return *size = sizeof short_state, short_state;
    if (entity == 902) return *size = sizeof moved_state, moved_state;
    return nullptr;
}
// keen::ecs::ItemState in kiln.types: its fields (offset, size) as the 7 builds have them, itemId moved by `shift`
static fake_game_types::Catalog game_types;
static KilnTypesApi game_types_api{};
static bool types_loaded = true;
static void item_state_type(fake_game_types::Catalog& c, uint64_t shift = 0, uint32_t item_bytes = 4) {
    c.add_struct("keen::ecs::ItemState", static_cast<uint32_t>(20 + shift),
                 {{"containedInSlotId", 0}, {"itemId", 8 + shift}, {"baseDamageUi", 12 + shift}, {"itemState", 14 + shift},
                  {"itemRarityUi", 16 + shift}, {"itemLevelUi", 17 + shift}},
                 {8, item_bytes, 2, 2, 1, 1});
}
}  // namespace kemf
using namespace kemf;

// ---- fakes ----
static uintptr_t worlds[3] = {0x1000, 0, 0x2000};
static std::map<std::string, KilnProgramDesc> programs;
static bool refuse_programs = false;
static int64_t hit_flags_at = -1;  // sigdb combat/hit.flags on this "build" (-1: not resolved)
static KilnCombatApi combat{};
static int health_calls = 0;

// One event queue as the game keeps it (combat/evq.*: first block index +0, blocks +8, count +16, next block +0 of a
// block, 256-byte blocks): one HitEvent per block, the blocks chained.
struct Queue {
    uint16_t first = 1;
    uint8_t pad[6]{};
    uintptr_t blocks = 0;
    uint32_t count = 0;
};
alignas(8) static uint8_t blocks[4][256];
static Queue queue;
static uint64_t iter[1];

struct Ev {
    uint32_t attacker = 1, source = 1, target = 7, root_target = 0, flags = 0, pide = 900, impact = 0x1234, program = 0x55,
             weapon_category = 0x77;
    int32_t health_change = -30, stamina_change = 0;
    uint16_t damage_types = 1u << 3, reaction = 2;
    uint8_t attacks = 1, faction = 4;
    float pos[3] = {1.5f, 2.5f, -3.5f};
};
static void put(int i, const Ev& e) {
    using L = hits::HitEventLayout;
    uint8_t* r = blocks[i] + 8;
    std::memset(r, 0xEE, 248);  // fields EMF does not read stay garbage
    auto w32 = [&](size_t off, uint32_t v) { std::memcpy(r + off, &v, 4); };
    w32(L::root_source, e.attacker);
    w32(L::source, e.source);
    w32(L::target, e.target);
    w32(L::root_target, e.root_target);
    w32(L::flags, e.flags);
    w32(L::weapon_pide, e.pide);
    w32(L::impact, e.impact);
    w32(L::program, e.program);
    w32(L::weapon_category, e.weapon_category);
    w32(L::health_change, static_cast<uint32_t>(e.health_change));
    w32(L::stamina_change, static_cast<uint32_t>(e.stamina_change));
    std::memcpy(r + L::damage_types, &e.damage_types, 2);
    std::memcpy(r + L::reaction, &e.reaction, 2);
    r[L::attack_category] = e.attacks;
    r[L::target_faction] = e.faction;
    std::memcpy(r + L::position, e.pos, 12);
}
static void fill(const std::vector<Ev>& evs) {
    for (size_t i = 0; i < evs.size(); ++i) {
        put(static_cast<int>(i), evs[i]);
        const uint16_t next = static_cast<uint16_t>(i + 2 <= evs.size() ? i + 2 : 0);
        std::memcpy(blocks[i], &next, 2);
    }
    queue.blocks = reinterpret_cast<uintptr_t>(blocks);
    queue.count = static_cast<uint32_t>(evs.size());
    iter[0] = reinterpret_cast<uintptr_t>(&queue);
}
static EmfWorld* server() { return reinterpret_cast<EmfWorld*>(worlds[0]); }
static void relay_step() {  // the relay program runs in the step; the copies go out after it
    auto& p = programs.at("emf_ev");
    p.each(nullptr, iter, 0, p.user);
}

struct Seen {
    std::vector<EmfHit> hits;
    std::vector<const Mod*> mods;
    std::vector<bool> world_cb;
};
static Seen seen_a, seen_b, seen_more;
static void cb_a(EmfWorld* w, const EmfHit* h, void*) {
    seen_a.hits.push_back(*h);
    seen_a.mods.push_back(t_ctx.mod);
    seen_a.world_cb.push_back(t_ctx.world_cb && t_ctx.world == w && w == server());
}
static void cb_b(EmfWorld*, const EmfHit* h, void*) {
    seen_b.hits.push_back(*h);
    seen_b.mods.push_back(t_ctx.mod);
}
static void cb_more(EmfWorld*, const EmfHit* h, void*) { seen_more.hits.push_back(*h); }
static int mod_events = 0;
static void mod_event_cb(EmfWorld*, const void*, uint32_t size, void*) { mod_events += size == 248; }

static int gap_lines(const Mod* m) {
    int n = 0;
    for (const auto& l : mod_lines[m]) n += l.find("entity hits only") != std::string::npos;
    return n;
}

static void setup(KilnApi& api, KilnWorldApi& world) {
    api.world = [](uint32_t k) { return worlds[k]; };
    api.constant = [](KilnStr n, int64_t* v) -> KilnResult {
        const std::string s(n.ptr, n.len);
        *v = s == "combat/evq.first" ? 0 : s == "combat/evq.blocks" ? 8 : s == "combat/evq.count" ? 16 : s == "combat/evq.next" ? 0
             : s == "combat/evq.block_shift" ? 8 : s == "combat/hit.flags" ? hit_flags_at
             : s == "combat/hit.health_change" ? 188 : -1;
        return *v < 0 ? KILN_ERR_NOT_FOUND : KILN_OK;
    };
    api.symbol = [](KilnStr, uintptr_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    api.service = [](KilnStr n, uint32_t) -> const void* {
        return types_loaded && std::string(n.ptr, n.len) == KILN_TYPES_SERVICE ? &game_types_api : nullptr;
    };
    g_api = &api;
    item_state_type(game_types);
    game_types.add_struct("keen::ecs::HitEvent", 248, {});  // in the game's event list: the shared relay reads it
    game_types.events = {"keen::ecs::HitEvent"};
    game_types_api = fake_game_types::api(&game_types);
    world.header.size = sizeof world;
    world.register_program = [](KilnOwner, const KilnProgramDesc* d, KilnHandle* h) -> KilnResult {
        if (refuse_programs) return KILN_ERR_UNAVAILABLE;
        programs[std::string(d->name.ptr, d->name.len)] = *d;
        *h = programs.size();
        return KILN_OK;
    };
    world.program_slot = [](KilnHandle, int32_t kind, KilnStr) -> int32_t { return kind == KILN_SLOT_EVENT_IN ? 0 : -1; };
    // 33.24's kiln.world: the Kiln-internal world-slots bit is known (kiln_world_slots_internal.h)
    world.capabilities = []() -> uint32_t { return KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X; };
    world.unregister_program = [](KilnHandle) -> KilnResult { return KILN_OK; };
    S.world = &world;
    combat.header.size = sizeof combat;
    combat.header.version = KILN_COMBAT_VERSION;
    combat.health = [](KilnEntity e, KilnHealth* out) -> KilnResult {
        ++health_calls;
        if (!out || out->size != sizeof(KilnHealth)) return KILN_ERR_INVALID_ARGUMENT;
        if (e == 7) return out->current = 42, out->max = 100, KILN_OK;
        if (e == 9) return out->current = 55, out->max = 60, KILN_OK;
        return KILN_ERR_NOT_FOUND;  // 8: a part without Health
    };
    S.combat = &combat;
    const uint32_t inventory = 0x1111, slot = 3, item = 0xABCD;  // slotIndex +4 must never be taken for the item
    std::memcpy(item_state + 0, &inventory, 4);
    std::memcpy(item_state + 4, &slot, 4);
    std::memcpy(item_state + 8, &item, 4);
    const uint32_t moved_item = 0xBEEF;
    std::memcpy(moved_state + 8, &item, 4);  // what +8 holds on that build is not its itemId
    std::memcpy(moved_state + 12, &moved_item, 4);
}

static int test_relay(EmfApi& t) {
    // ---- before on_ready: kept (EMF: any time; the Lua host asks at a script's first emf.on_hit) ----
    CHECK(!t.on_hit(nullptr, nullptr) && refusals == 1);
    CHECK(t.on_hit(&cb_a, nullptr));
    CHECK(gap_lines(&mod_a) == 1);
    hits_on_ready(true);
    events_on_ready();
    hits_after_ready();
    CHECK(programs.count("emf_ev") == 1);
    CHECK(programs.at("emf_ev").flags == (KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY | KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X));
    CHECK(programs.at("emf_ev").events_in.count == 1);

    // ---- one step, two HitEvents: a building hit (never passed, as EMF) and a melee hit on entity 7 ----
    Ev building;
    building.flags = EMF_HIT_BUILDING;
    Ev melee;
    melee.flags = EMF_HIT_CRIT | EMF_HIT_KILLED;
    fill({building, melee});
    relay_step();
    CHECK(seen_a.hits.empty());  // nothing before the step's end
    events_after_step(server(), EMF_WORLD_SERVER);
    CHECK(seen_a.hits.size() == 1);
    if (seen_a.hits.size() == 1) {
        const EmfHit& h = seen_a.hits[0];
        CHECK(h.size == sizeof(EmfHit) && h.kind == EMF_HIT_KIND_HIT);
        CHECK(h.attacker == 1 && h.source == 1 && h.target == 7 && h.part == 7);  // no root target: target = part
        CHECK(h.amount == 30 && h.stamina == 0);
        CHECK(h.flags == (EMF_HIT_CRIT | EMF_HIT_KILLED) && h.damage_types == (1u << 3) && h.attacks == 1);
        CHECK(h.weapon_category == 0x77 && h.weapon_item == 0xABCD && h.program == 0x55 && h.impact == 0x1234);
        CHECK(h.reaction == 2 && h.target_faction == 4 && h.from_mod == 0);
        CHECK(h.health_before == -1 && h.health_after == 42);
        CHECK(h.position[0] == 1.5f && h.position[1] == 2.5f && h.position[2] == -3.5f && h.cancel == 0);
        CHECK(seen_a.mods[0] == &mod_a && seen_a.world_cb[0]);  // inside a world callback of its mod
    }

    // ---- a part without Health (a weak spot): the actor's health; a damage() hit; healing; no weapon ----
    Ev part;
    part.target = 8;
    part.root_target = 9;
    part.impact = hits::kKilnImpactTag | 0x42;
    part.health_change = 12;  // healing: the game's change is positive
    part.pide = 0;
    Ev unknown;
    unknown.target = 10;  // no Health anywhere: -1
    unknown.pide = 901;   // a component too small for an ItemState: 0
    unknown.flags = EMF_HIT_TERRAIN;  // and a terrain hit: not passed
    Ev blocked;
    blocked.target = 10;
    blocked.pide = 901;
    blocked.flags = EMF_HIT_BLOCKED;
    blocked.health_change = 0;
    blocked.stamina_change = -9;
    fill({part, unknown, blocked});
    relay_step();
    events_after_step(server(), EMF_WORLD_SERVER);
    CHECK(seen_a.hits.size() == 3);
    if (seen_a.hits.size() == 3) {
        const EmfHit& p = seen_a.hits[1];
        CHECK(p.part == 8 && p.target == 9 && p.health_after == 55 && p.from_mod == 1 && p.amount == -12 && p.weapon_item == 0);
        const EmfHit& b = seen_a.hits[2];
        CHECK(b.target == 10 && b.health_after == -1 && b.weapon_item == 0 && b.amount == 0 && b.stamina == 9 &&
              b.flags == EMF_HIT_BLOCKED);
    }

    // ---- a world that stops: copies of its step never reach the next world ----
    fill({melee});
    relay_step();
    events_world_stopping();
    events_after_step(server(), EMF_WORLD_SERVER);
    CHECK(seen_a.hits.size() == 3);

    // ---- a callback that faults is switched off (guarded() logs it under the mod); nobody listens any more ----
    fault_mod = &mod_a;
    fill({melee});
    relay_step();
    events_after_step(server(), EMF_WORLD_SERVER);
    fault_mod = nullptr;
    fill({melee});
    relay_step();
    events_after_step(server(), EMF_WORLD_SERVER);
    CHECK(seen_a.hits.size() == 3);

    // ---- the gate: with no callback on, the relay leaves the game's queue alone (no copy to deliver later) ----
    const int health_before = health_calls;
    fill({melee});
    relay_step();
    active_mod = &mod_b;
    CHECK(t.on_hit(&cb_b, nullptr));  // after on_ready: joins the running relay
    CHECK(gap_lines(&mod_b) == 1);
    events_after_step(server(), EMF_WORLD_SERVER);
    CHECK(seen_b.hits.empty() && health_calls == health_before);
    relay_step();
    events_after_step(server(), EMF_WORLD_SERVER);
    CHECK(seen_b.hits.size() == 1 && seen_a.hits.size() == 3);
    if (!seen_b.mods.empty()) CHECK(seen_b.mods[0] == &mod_b);
    CHECK(t.on_hit(&cb_b, nullptr) && gap_lines(&mod_b) == 1);  // a second registration: the note is logged once

    // ---- at most 16 callbacks, as EMF (the faulted one still counts) ----
    for (int i = 3; i < 16; ++i) CHECK(t.on_hit(&cb_more, nullptr));
    const int refused = refusals;
    CHECK(!t.on_hit(&cb_more, nullptr) && refusals == refused + 1);
    relay_step();
    events_after_step(server(), EMF_WORLD_SERVER);
    CHECK(seen_b.hits.size() == 3 && seen_more.hits.size() == 13);
    CHECK(unsupported_calls == 0);
    return 0;
}

static void test_no_mods(EmfApi& t) {
    hits_on_ready(false);
    events_on_ready();
    hits_after_ready();
    CHECK(programs.count("emf_ev") == 0);  // nothing registered for a game without EMF mods
    CHECK(!t.on_hit(&cb_a, nullptr) && unsupported_fns.count("on_hit") == 1);
}

static void test_no_relay(EmfApi& t) {
    CHECK(t.on_hit(&cb_a, nullptr));  // before on_ready: EMF's answer for a feature that may still come
    refuse_programs = true;
    hits_on_ready(true);
    events_on_ready();
    hits_after_ready();
    int told = 0;
    for (const auto& l : mod_lines[&mod_a]) told += l.find("no hits will arrive") != std::string::npos;
    CHECK(told == 1);
    CHECK(!t.on_hit(&cb_a, nullptr) && unsupported_fns.count("on_hit") == 1);
}

static void test_bad_layout(EmfApi& t) {
    CHECK(t.on_hit(&cb_a, nullptr));
    hit_flags_at = 0x9C;  // the flags moved on this build
    hits_on_ready(true);
    events_on_ready();
    hits_after_ready();
    CHECK(programs.count("emf_ev") == 0);
    int told = 0;
    for (const auto& l : mod_lines[&mod_a]) told += l.find("no hits will arrive (the HitEvent layout differs") != std::string::npos;
    CHECK(told == 1);
    CHECK(!t.on_hit(&cb_a, nullptr) && unsupported_fns.count("on_hit") == 1);
    // the reflected size alone, with the sigdb captures agreeing
    CHECK(hits::HitEventLayout::flags == 152 && hits::HitEventLayout::health_change == 188);
}

// weapon_item where kiln.types puts ItemState.itemId (EMF reads offsetof(ecs::ItemState, itemId), 8): never a compiled-in
// offset; 0 (EMF's "none or not known") where the build has no such field, and kiln.log says why once
static void test_item_layout(EmfApi& t) {
    hit_flags_at = 152;
    CHECK(t.on_hit(&cb_a, nullptr));
    hits_on_ready(true);
    events_on_ready();
    hits_after_ready();
    auto weapon_of = [&](uint32_t pide) -> uint32_t {
        Ev melee;
        melee.pide = pide;
        const size_t before = seen_a.hits.size();
        fill({melee});
        relay_step();
        events_after_step(server(), EMF_WORLD_SERVER);
        CHECK(seen_a.hits.size() == before + 1);
        return seen_a.hits.size() == before + 1 ? seen_a.hits.back().weapon_item : 0xFFFFFFFFu;
    };
    auto said = [](const char* what) {
        int n = 0;
        for (const auto& l : kiln_lines) n += l.find(what) != std::string::npos;
        return n;
    };
    CHECK(weapon_of(900) == 0xABCD);  // the 7 builds: itemId +8
    CHECK(weapon_of(901) == 0);       // a component too small to hold it
    // a build that moved itemId to +12 (a 24-byte ItemState)
    fake_game_types::Catalog moved;
    item_state_type(moved, 4);
    game_types_api = fake_game_types::api(&moved);
    CHECK(weapon_of(902) == 0xBEEF);
    std::memset(item_state + 12, 0x5A, 4);  // a 20-byte component on a build whose ItemState has 24 bytes: not read
    CHECK(weapon_of(900) == 0);
    std::memset(item_state + 12, 0, 4);
    // a build without the field, or with an itemId of another size: 0, the hit itself still arrives
    fake_game_types::Catalog none;
    none.add_struct("keen::ecs::ItemState", 20, {{"containedInSlotId", 0}}, {8});
    game_types_api = fake_game_types::api(&none);
    CHECK(weapon_of(900) == 0);
    CHECK(weapon_of(900) == 0);
    CHECK(said("keen::ecs::ItemState.itemId") == 1);  // once
    fake_game_types::Catalog wide;
    item_state_type(wide, 0, 8);
    game_types_api = fake_game_types::api(&wide);
    CHECK(weapon_of(900) == 0);
    // no kiln.types at all
    game_types_api = fake_game_types::api(&game_types);
    types_loaded = false;
    CHECK(weapon_of(900) == 0);
    types_loaded = true;
    CHECK(weapon_of(900) == 0xABCD);
    CHECK(seen_a.hits.size() == 9);
}

static void test_mod_event(EmfApi& t) {
    // a mod's own HitEvent listener wants every copy; the on_hit gate cannot starve it
    CHECK(t.on_event(EMF_WORLD_SERVER, "HitEvent", 248, &mod_event_cb, nullptr));
    hits_on_ready(true);
    events_on_ready();
    hits_after_ready();
    Ev melee;
    fill({melee});
    relay_step();
    events_after_step(server(), EMF_WORLD_SERVER);
    CHECK(mod_events == 1 && health_calls == 0);  // no on_hit callback: no conversion, no health read
}

static KilnInlineHitFn inline_fn = nullptr;
static void* inline_user = nullptr;
static int inline_subscribes = 0, inline_unsubscribes = 0, before_calls = 0;
static EmfHit before_seen{};
static void before_cb(EmfWorld* w, EmfHit* h, void*) {
    ++before_calls;
    CHECK(w == server() && t_ctx.mod == &mod_a && !t_ctx.world_cb);
    before_seen = *h;
    h->amount += 3;
    h->stamina = 8;
    h->reaction = 7;
}
static void test_before(EmfApi& t) {
    CHECK(!t.on_hit_before(nullptr, nullptr));
    CHECK(!t.on_hit_before(&before_cb, nullptr)); // old native tables still refuse, never steal set_listener
    combat.hit_subscribe = [](KilnOwner owner, KilnInlineHitFn fn, void* user, KilnHandle* out) -> KilnResult {
        CHECK(owner == g_owner); ++inline_subscribes; inline_fn = fn; inline_user = user; *out = 99; return KILN_OK;
    };
    combat.hit_unsubscribe = [](KilnOwner owner, KilnHandle h) -> KilnResult {
        CHECK(owner == g_owner && h == 99); ++inline_unsubscribes; inline_fn = nullptr; return KILN_OK;
    };
    EmfHitRule r{}; r.size = sizeof r; r.scale = 2; r.target = EMF_HIT_CREATURES;
    r.flags_all = EMF_HIT_CRIT; r.damage_types_any = 4; r.attacks = 2;
    const auto id = t.hit_rule_add(&r);
    CHECK(id != 0 && inline_subscribes == 1);
    CHECK(t.on_hit_before(&before_cb, nullptr) && inline_subscribes == 1);
    KilnInlineHit f{}; f.size = sizeof f; f.attacker = 22; f.target = 2000; f.part = 2001;
    f.target_class = 2; f.health_before = 100; f.flags = EMF_HIT_CRIT; f.damage_types = 4; f.attacks = 2;
    f.weapon_item = 456; f.from_mod = 1; f.position = {1,2,3};
    KilnInlineHitChange c{};
    auto fire = [&] { c = {}; c.size = sizeof c; c.amount = 10; c.stamina = 2; c.reaction = 1; inline_fn(&f, &c, inline_user); };
    fire();
    CHECK(before_calls == 1 && before_seen.amount == 20 && before_seen.health_after == 80);
    CHECK(before_seen.weapon_item == 456 && before_seen.from_mod && before_seen.part == 2001 && before_seen.position[2] == 3);
    CHECK(c.amount == 23 && c.stamina == 8 && c.reaction == 7);
    f.target_class = 3; fire(); CHECK(before_seen.amount == 10); f.target_class = 2;
    f.flags = 0; fire(); CHECK(before_seen.amount == 10); f.flags = EMF_HIT_CRIT;
    f.damage_types = 8; fire(); CHECK(before_seen.amount == 10); f.damage_types = 4;
    f.attacks = 1; fire(); CHECK(before_seen.amount == 10); f.attacks = 2;
    CHECK(t.hit_rule_remove(id) && !t.hit_rule_remove(id));
    r = {}; r.size = sizeof r; r.scale = 1; r.min_health = 95; r.target = f.part;
    const auto floor = t.hit_rule_add(&r); CHECK(floor != 0);
    fire(); CHECK(before_seen.amount == 5 && before_seen.health_after == 95);
    CHECK(t.hit_rule_remove(floor));
    r.min_health = 0; r.cancel = 1; const auto cancel_id = t.hit_rule_add(&r);
    fire(); CHECK(c.cancel == 1); CHECK(t.hit_rule_remove(cancel_id));
    r.cancel = 0; r.healing = 1; r.scale = 2; const auto heal_id = t.hit_rule_add(&r);
    c = {}; c.size = sizeof c; c.amount = -10; c.stamina = 0; inline_fn(&f,&c,inline_user);
    CHECK(before_seen.amount == -20 && before_seen.health_after == 120 && c.amount == -17);
    CHECK(t.hit_rule_remove(heal_id));
    r.healing = 0; r.kinds = EMF_HIT_KINDS_ALL;
    CHECK(t.hit_rule_add(&r) == 0); // do not silently install an entity-only subset
    r.kinds = 0; r.scale = std::numeric_limits<float>::quiet_NaN(); CHECK(t.hit_rule_add(&r) == 0);
    r.scale = 2; r.size = 4; CHECK(t.hit_rule_add(&r) == 0);
    fault_mod = &mod_a; const auto calls = before_calls; fire(); fire(); CHECK(before_calls == calls);
    fault_mod = nullptr; fire(); CHECK(before_calls == calls); // only this EMF callback is disabled
    // Rule arithmetic is independent of callbacks, including integer overflow, healing and ordered application.
    hits::Rules model; std::string why; r = {}; r.size = sizeof r; r.scale = 2;
    CHECK(model.add(r,&why) != 0); r.scale = 1; r.add = 5; CHECK(model.add(r,&why) != 0);
    EmfHit h{}; h.amount = 10; h.health_before = 100; model.apply(h,0,0); CHECK(h.amount == 25 && h.health_after == 75);
    h.amount = INT32_MAX; model.apply(h,0,0); CHECK(h.amount == INT32_MAX && h.health_after == 0);
    hits::Rules order_rules;r={};r.size=sizeof r;r.attacker=2000;r.target=3000;r.scale=1;r.add=25;
    const auto order_rule=order_rules.add(r,&why);CHECK(order_rule!=0);
    h={};h.attacker=2000;h.target=3000;h.amount=10;h.health_before=100;order_rules.apply(h,2,2);CHECK(h.amount==35);
    h.target=3001;h.amount=10;order_rules.apply(h,2,2);CHECK(h.amount==10 && order_rules.remove(order_rule));
    // A worker callback remains registered through world switches; no callback is permitted after plugin unload.
    hit_rules_shutdown();
    CHECK(inline_unsubscribes == 1 && inline_fn == nullptr);
}

static KilnEnvironmentDamageFn environment_fn=nullptr;
static void test_environment(EmfApi&t){
    const_cast<KilnApi*>(g_api)->session=[](KilnSessionInfo*out)->KilnResult{out->sessions[0]=1;return KILN_OK;};
    combat.environment_subscribe=[](KilnOwner o,KilnEnvironmentDamageFn fn,void*,KilnHandle*out)->KilnResult{CHECK(o==g_owner);environment_fn=fn;*out=123;return KILN_OK;};
    combat.environment_unsubscribe=[](KilnOwner,KilnHandle)->KilnResult{environment_fn=nullptr;return KILN_ERR_NOT_FOUND;};  // as at the end of the process: gone already
    combat.environment_status=[](uint32_t*out)->KilnResult{*out=30;return KILN_OK;};
    const_cast<KilnWorldApi*>(S.world)->position=[](KilnEntity e,KilnVec3*out)->KilnResult{
        if(e!=2000)return KILN_ERR_NOT_FOUND;
        *out={10,20,30};return KILN_OK;
    };
    CHECK(t.on_hit(&cb_a,nullptr));hits_on_ready(true);events_on_ready();hits_after_ready();
    CHECK(environment_fn!=nullptr);if(!environment_fn)return;
    KilnEnvironmentDamage e{};e.size=sizeof e;e.kind=2;e.entity=2000;e.session=1;e.amount=10;e.health_before=10;e.health_after=-5;
    e.flags=KILN_ENV_DAMAGE_KILLED|KILN_ENV_DAMAGE_INSTANT|KILN_ENV_DAMAGE_INSTANT_KNOWN;e.position={1,2,3};
    environment_fn(&e,nullptr);CHECK(seen_a.hits.empty());
    events_after_step(server(),EMF_WORLD_SERVER);
    environment_hits_after_step(server(),EMF_WORLD_SERVER);
    CHECK(seen_a.hits.size()==1);
    if(!seen_a.hits.empty()){
        const auto&h=seen_a.hits.back();CHECK(h.kind==EMF_HIT_KIND_SHROUD && h.target==2000 && h.part==2000 && !h.attacker);
        CHECK(h.amount==10 && h.health_before==10 && h.health_after==0 && (h.flags&EMF_HIT_KILLED) && (h.flags&EMF_HIT_INSTANT));
        CHECK(seen_a.world_cb.back() && health_calls==0);
        CHECK(h.position[0]==10 && h.position[1]==20 && h.position[2]==30);
    }
    environment_fn(&e,nullptr);environment_hits_world_stopping();environment_hits_after_step(server(),0);CHECK(seen_a.hits.size()==1);
    e.session=2;environment_fn(&e,nullptr);environment_hits_after_step(server(),0);CHECK(seen_a.hits.size()==1);
    kiln_lines.clear();environment_hits_shutdown();CHECK(environment_fn==nullptr && kiln_lines.empty());
}

int main(int argc, char** argv) {
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    static KilnApi api{};
    static KilnWorldApi world{};
    setup(api, world);
    static EmfApi t{};
    fill_events(&t);
    fill_hits(&t);
    CHECK(t.on_hit != nullptr);
    const std::string mode = argc > 1 ? argv[1] : "";
    if(mode=="environment")test_environment(t);
    else if (mode == "before") {
        test_before(t);
    }
    else if (mode == "no-mods") test_no_mods(t);
    else if (mode == "no-relay") test_no_relay(t);
    else if (mode == "mod-event") test_mod_event(t);
    else if (mode == "bad-layout") test_bad_layout(t);
    else if (mode == "item-layout") test_item_layout(t);
    else if (mode == "bad-size") {
        hit_event_size = 256;
        CHECK(t.on_hit(&cb_a, nullptr));
        hits_on_ready(true);
        events_on_ready();
        hits_after_ready();
        CHECK(programs.count("emf_ev") == 0 && !t.on_hit(&cb_a, nullptr));
    }
    else {
        hit_flags_at = 152;  // the sigdb captures of this build agree with EMF's layout
        test_relay(t);
    }
    std::printf("hits_test%s%s: %d checks, %d failures\n", mode.empty() ? "" : " ", mode.c_str(), checks, failures);
    return failures ? 1 : 0;
}
