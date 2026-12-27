// SPDX-License-Identifier: MIT
// A seated player's focus follows their body: the production unit (rider_focus.cpp), the seat table (rider_pairs.cpp)
// and kiln.world.area's kept areas (area.cpp) over the real dispatcher, with a stand-in for the game's step. The step
// runs the game's order: a teleport, player_focus (the body, or the camera in the free camera), building fly, the seat
// programs, then ObserverList, which reads the focus.
#include <cmath>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <string>
#include <string_view>
#include <vector>

#include <windows.h>  // the rules tests' stand-in: the clock

#include "../../rules/tests/stubs/fake_gf.h"
#include "game_functions/world.g.h"
#include "services/kiln_types.h"
#include "services/kiln_world_area.h"

#include "../rider_focus.h"
#include "../rider_focus_core.h"
#include "../rider_pairs.h"
#include "../world_internal.h"

namespace gf = kiln::gate::functions;

namespace {
int checks = 0, failures = 0;
void check(bool ok, const std::string& what) {
    ++checks;
    if (ok) return;
    ++failures;
    std::fprintf(stderr, "FAIL %s\n", what.c_str());
}

std::vector<std::string> g_lines;  // every log line, with its level first
size_t lines_with(std::string_view text) {
    size_t n = 0;
    for (const auto& line : g_lines) n += line.find(text) != std::string::npos;
    return n;
}

// ---- the running build's reflection ------------------------------------------------------------------------------------
struct Field {
    const char* name;
    const char* type;
    uint64_t offset;
};
struct Type {
    uint8_t kind;
    uint32_t size;
    std::vector<Field> fields;
    std::vector<std::pair<const char*, int64_t>> values;
};
// server 27410843 = client 27410447 (sigdb/types); the offsets the game's own code reads
std::map<std::string, Type> make_types() {
    return {
        {"keen::WorldPosition", {KILN_TYPE_STRUCT, 24, {}, {}}},
        {"keen::WorldTransform", {KILN_TYPE_STRUCT, 56, {{"position", "keen::WorldPosition", 0}}, {}}},
        {"keen::ecs::CurrentTransform", {KILN_TYPE_STRUCT, 56, {{"transform", "keen::WorldTransform", 0}}, {}}},
        {"keen::ecs::PlayerFocus", {KILN_TYPE_STRUCT, 24, {{"position", "keen::WorldPosition", 0}}, {}}},
        {"keen::ecs::EntityId", {KILN_TYPE_U32, 4, {}, {}}},
        {"keen::ecs::PlayerState", {KILN_TYPE_STRUCT, 104, {{"buildingSparkEntityId", "keen::ecs::EntityId", 80}}, {}}},
        {"keen::ecs::ClientPlayerStateMask", {KILN_TYPE_BITMASK16, 2, {}, {}}},
        {"keen::ecs::ClientPlayerInputData", {KILN_TYPE_STRUCT, 960, {{"mask", "keen::ecs::ClientPlayerStateMask", 936}}, {}}},
        {"keen::ecs::PlayerInput", {KILN_TYPE_STRUCT, 1480, {{"fromClient", "keen::ecs::ClientPlayerInputData", 8}}, {}}},
        {"keen::ecs::ClientPlayerFlags",
         {KILN_TYPE_ENUM, 1, {}, {{"IsInMultiToolBuildingMenu", 0}, {"IsInFreeCam", 4}, {"IsInFirstPerson", 5}}}},
    };
}
std::map<std::string, Type> g_types = make_types();
bool g_no_types = false;

const KilnType* KILN_CALL reflect_name(KilnStr name) {
    const auto it = g_types.find(std::string(name.ptr, name.len));
    return it == g_types.end() ? nullptr : reinterpret_cast<const KilnType*>(&*it);
}
const std::pair<const std::string, Type>& entry(const KilnType* t) {
    return *reinterpret_cast<const std::pair<const std::string, Type>*>(t);
}
KilnResult KILN_CALL reflect_info(const KilnType* t, KilnTypeInfo* out) {
    const Type& type = entry(t).second;
    out->kind = type.kind;
    out->type_size = type.size;
    out->inner = nullptr;
    out->field_count = static_cast<uint32_t>(type.kind == KILN_TYPE_STRUCT ? type.fields.size() : type.values.size());
    return KILN_OK;
}
KilnResult KILN_CALL reflect_field(const KilnType* t, uint32_t i, KilnTypeField* out) {
    const Field& f = entry(t).second.fields.at(i);
    out->name = KilnStr{f.name, std::strlen(f.name)};
    out->type = reflect_name(KilnStr{f.type, std::strlen(f.type)});
    out->offset = f.offset;
    return KILN_OK;
}
KilnResult KILN_CALL reflect_enum(const KilnType* t, uint32_t i, KilnStr* name, int64_t* value) {
    const auto& v = entry(t).second.values.at(i);
    *name = KilnStr{v.first, std::strlen(v.first)};
    *value = v.second;
    return KILN_OK;
}
const KilnTypesApi* types_table() {
    static KilnTypesApi api = [] {
        KilnTypesApi a{};
        a.header.size = sizeof a;
        a.header.version = KILN_TYPES_VERSION;
        a.type_by_name = &reflect_name;
        a.type_info = &reflect_info;
        a.type_field = &reflect_field;
        a.type_enum = &reflect_enum;
        return a;
    }();
    return &api;
}

// ---- the core ----------------------------------------------------------------------------------------------------------
std::vector<KilnTickFn> g_pre;  // the server Pre subscriptions, in the order they were made
const void* g_area_table = nullptr;

void KILN_CALL core_log(KilnOwner, int32_t level, KilnStr text) {
    g_lines.push_back(std::to_string(level) + " " + std::string(text.ptr, text.len));
}
bool KILN_CALL core_feature(KilnStr name) {
    const std::string_view n(name.ptr, name.len);
    return n == "world.keep_area.relevance" || n == "world.resend";
}
const std::map<std::string_view, int64_t> kAreaLayout = {
    {"world/storage.hot_x", 0x400},        {"world/storage.hot_z", 0x404},   {"world/storage.hot_set", 0x408},
    {"world/hot.count", 16},               {"world/hot.stride", 12},         {"world/storage.send_states", 0x500},
    {"world/send_states.count", 0},        {"world/send_states.data", 8},    {"world/send_state.player", 1},
    {"world/send_state.stride", 16},       {"world/send_state.factor", 4},
};
KilnResult KILN_CALL core_constant(KilnStr name, int64_t* out) {
    const auto it = kAreaLayout.find(std::string_view(name.ptr, name.len));
    if (it == kAreaLayout.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
KilnResult KILN_CALL core_symbol(KilnStr, uintptr_t*) { return KILN_ERR_NOT_FOUND; }
const void* KILN_CALL core_service(KilnStr name, uint32_t) {
    if (std::string_view(name.ptr, name.len) == KILN_TYPES_SERVICE && !g_no_types) return types_table();
    return nullptr;
}
KilnResult KILN_CALL core_register(KilnOwner, KilnStr, const void* table) {
    g_area_table = table;
    return KILN_OK;
}
KilnResult KILN_CALL core_tick(KilnOwner, int32_t phase, KilnTickFn fn, void*, KilnHandle* out) {
    check(phase == KILN_TICK_PRE, "a Pre subscription");
    g_pre.push_back(fn);
    *out = g_pre.size();
    return KILN_OK;
}
bool KILN_CALL core_on_tick_thread() { return true; }

const KilnApi* core_api() {
    static KilnApi api = [] {
        KilnApi a{};
        a.size = sizeof a;
        a.log = &core_log;
        a.feature = &core_feature;
        a.constant = &core_constant;
        a.symbol = &core_symbol;
        a.service = &core_service;
        a.register_service = &core_register;
        a.subscribe_tick = &core_tick;
        a.on_tick_thread = &core_on_tick_thread;
        return a;
    }();
    return &api;
}

const void* g_fault_with = nullptr;  // the guarded call with this context does its work and reports a fault, once

// ---- the server world ---------------------------------------------------------------------------------------------------
constexpr int64_t kStorage = 0x40;
alignas(16) uint8_t g_world_memory[0x1000]{};
alignas(16) uint8_t g_other_memory[0x1000]{};
uint8_t* storage(uint8_t* world = g_world_memory) { return world + kStorage; }

struct Vec {
    double x = 0, y = 0, z = 0;
    bool near(const Vec& o) const { return std::abs(x - o.x) + std::abs(y - o.y) + std::abs(z - o.z) < 1e-6; }
};
void put(uint8_t* at, const Vec& v) {
    const int64_t fixed[3] = {static_cast<int64_t>(std::llround(v.x * 4294967296.0)),
                              static_cast<int64_t>(std::llround(v.y * 4294967296.0)),
                              static_cast<int64_t>(std::llround(v.z * 4294967296.0))};
    std::memcpy(at, fixed, sizeof fixed);
}
Vec get(const uint8_t* at) {
    int64_t fixed[3];
    std::memcpy(fixed, at, sizeof fixed);
    return {fixed[0] / 4294967296.0, fixed[1] / 4294967296.0, fixed[2] / 4294967296.0};
}

struct Player {
    std::vector<uint8_t> focus = std::vector<uint8_t>(24), body = std::vector<uint8_t>(56),
                         state = std::vector<uint8_t>(104), input = std::vector<uint8_t>(1480),
                         root = std::vector<uint8_t>(44), slot = std::vector<uint8_t>(112);
    int seat = 0;  // 0 on foot, 1 a root seat, 2 an animation slot seat
    Vec mount;     // the seat's place this step
    bool free_cam = false;
    Vec camera;
    Vec spark;  // building fly when set: where the spark is
    bool building = false;
    Vec seen;  // what the game's observer list read this step

    Vec at() const { return get(body.data()); }
    Vec focused() const { return get(focus.data()); }
};
std::map<uint32_t, Player> g_players;
std::map<std::pair<uint32_t, uint32_t>, int> g_reads;  // (player, component hash) -> reads in the step

uint32_t hash(std::string_view name) { return kw::component_hash(name); }

gf::CallResult<void*> get_component(void* out, void* world, uint32_t type, uint32_t entity) {
    auto* slice = static_cast<kw::Slice*>(out);
    *slice = {};
    check(world == g_world_memory, "a component read of the server world");
    ++g_reads[{entity, type}];
    const auto it = g_players.find(entity);
    if (it == g_players.end()) return {KILN_OK, out};
    Player& p = it->second;
    std::vector<uint8_t>* found = type == hash("PlayerFocus")        ? &p.focus
                                  : type == hash("CurrentTransform") ? &p.body
                                  : type == hash("PlayerState")      ? &p.state
                                  : type == hash("PlayerInput")      ? &p.input
                                  : type == hash("EntityAttachment") && p.seat == 1     ? &p.root
                                  : type == hash("ServerSlotAttachment") && p.seat == 2 ? &p.slot
                                                                                        : nullptr;
    if (found) *slice = {found->data(), found->size()};
    return {KILN_OK, out};
}

gf::CallResult<void*> observer_list(void* block, void*, uint8_t) {
    for (auto& [id, p] : g_players) p.seen = p.focused();
    return {KILN_OK, block};
}

kiln_rules_test::GfHost& g_gf = *new kiln_rules_test::GfHost;  // outlives the statics that hold into it
gf::ScopedFake g_fake_get, g_fake_list;
bool g_no_observer_list = false;
bool g_hooks_wanted = false;

void setup_gate() {
    g_fake_get.reset();  // they hold into the table rebuild() replaces
    g_fake_list.reset();
    g_gf.custom_resolve = [](std::string_view name, uintptr_t* out) {
        if (name == "world/ObserverList" && !g_no_observer_list) *out = 0x1000;
        else if (name == "GetComponent") *out = 0x2000;
        else return false;
        return true;
    };
    g_gf.rebuild();
    g_fake_get = gf::world::getComponent::set_fake(&get_component);
    g_fake_list = gf::world::observerList::set_fake(&observer_list);
}

// The tick thread's Pre: kiln.world's attachments publish who sits, then the unit's own Pre runs.
void pre() {
    std::vector<kw::pairs::Pair> pairs;
    for (auto& [id, p] : g_players)
        if (p.seat) pairs.push_back({id, 100 + id, 1.5f});
    kw::pairs::publish(pairs);
    for (const KilnTickFn fn : g_pre) fn(nullptr, nullptr);
}

// The game's step, then its observer list.
void step(uint8_t* world = g_world_memory) {
    for (auto& [id, p] : g_players) {
        put(p.focus.data(), p.free_cam ? p.camera : p.at());  // player_focus
        if (p.building) put(p.focus.data(), p.spark);         // player_control_building_fly_mode
        if (p.seat) put(p.body.data(), p.mount);              // the seat programs
    }
    g_reads.clear();
    gf::world::observerList::invoke_for_test(nullptr, storage(world), 0);
}

// A player with nothing special: standing at `at`, no spark, no free camera.
Player& player(uint32_t id, const Vec& at) {
    Player& p = g_players[id] = Player{};
    put(p.body.data(), at);
    put(p.focus.data(), at);
    p.mount = at;
    return p;
}
void sit(Player& p, int seat = 1) { p.seat = seat; }
void teleport(Player& p, const Vec& to) { put(p.body.data(), to); }  // the teleport program, before player_focus
void spark(Player& p, const Vec& at) {
    p.building = true;
    p.spark = at;
    const uint32_t id = 4000;
    std::memcpy(p.state.data() + 80, &id, sizeof id);
}
void free_camera(Player& p, const Vec& at) {
    p.free_cam = true;
    p.camera = at;
    const uint16_t mask = 1u << 4;
    std::memcpy(p.input.data() + 8 + 936, &mask, sizeof mask);
}

const Vec kHome{5701.75, 846.93, 2218.25}, kCliff{4700.0, 900.0, 1800.0};

int reads(uint32_t id, std::string_view name) {
    const auto it = g_reads.find({id, hash(name)});
    return it == g_reads.end() ? 0 : it->second;
}

// ---- the rule on bytes -----------------------------------------------------------------------------------------------
void the_line() {
    using namespace kw::rider_focus;
    Layout l;
    l.focus = 0, l.body = 0, l.spark = 80, l.mask = 944, l.free_cam = 1u << 4;
    const auto moved = [&](double gap) {
        uint8_t focus[24], body[56]{}, state[104]{}, root[44]{};
        put(focus, {100, 50, 100});
        put(body, {100 + gap, 50, 100});
        return follow(l, [&](uint32_t id, Part part) -> View {
            if (id != 3) return {};
            switch (part) {
                case Part::Attachment: return {root, sizeof root};
                case Part::Focus: return {focus, sizeof focus};
                case Part::Body: return {body, sizeof body};
                case Part::State: return {state, sizeof state};
                default: return {};
            }
        }) == 1 && get(focus).near(get(body));
    };
    check(!moved(0.0), "no gap, no write");
    check(!moved(0.25 * 20 * 0.05 * 4), "a walk's step");
    check(!moved(4.5), "90 m/s over a step of 0.05 s is the game's own lag");
    check(!moved(7.9), "below the line");
    check(moved(8.1), "above it");
    check(moved(22.0), "where the game drops the player from their prediction");
    check(moved(-1139.0), "a teleport, backwards too");

    // a component too small for its field is left alone
    uint8_t small[16]{}, body[56]{}, root[44]{};
    put(body, {1000, 0, 0});
    check(follow(l, [&](uint32_t id, Part part) -> View {
              if (id != 1) return {};
              if (part == Part::Attachment) return {root, sizeof root};
              if (part == Part::Focus) return {small, sizeof small};
              if (part == Part::Body) return {body, sizeof body};
              return {};
          }) == 0,
          "a focus too small to hold a position is not written");
    // a seated player whose state cannot be read is left to the game: it may be building fly
    uint8_t focus[24]{};
    check(follow(l, [&](uint32_t id, Part part) -> View {
              if (id != 1) return {};
              if (part == Part::Attachment) return {root, sizeof root};
              if (part == Part::Focus) return {focus, sizeof focus};
              if (part == Part::Body) return {body, sizeof body};
              return {};
          }) == 0 && get(focus).near({0, 0, 0}),
          "no player state, no write");
}

// ---- the unit -------------------------------------------------------------------------------------------------------
// A build that lacks something: one plain line, no Pre, no hook.
void missing(const std::string& what, const std::function<void()>& take, const std::function<void()>& give) {
    take();
    setup_gate();
    const size_t subscribed = g_pre.size(), warned = lines_with("rider focus: off on this game build");
    kw::rider_focus_ready();
    check(g_pre.size() == subscribed, what + ": nothing subscribes");
    check(lines_with("rider focus: off on this game build") == warned + 1, what + ": one line says so");
    give();
}

void layouts_missing() {
    const auto whole = [] { g_types = make_types(); };
    missing("no kiln.types", [] { g_no_types = true; }, [] { g_no_types = false; });
    missing("no building spark field", [] { g_types["keen::ecs::PlayerState"].fields.clear(); }, whole);
    missing("no client mask", [] { g_types["keen::ecs::ClientPlayerInputData"].fields.clear(); }, whole);
    missing("a mask of another size", [] { g_types["keen::ecs::ClientPlayerStateMask"].size = 4; }, whole);
    missing("no free camera flag", [] { g_types["keen::ecs::ClientPlayerFlags"].values.erase(
                g_types["keen::ecs::ClientPlayerFlags"].values.begin() + 1); }, whole);
    missing("a focus of another size", [] { g_types["keen::WorldPosition"].size = 12; }, whole);
    missing("no observer list", [] { g_no_observer_list = true; }, [] { g_no_observer_list = false; });
}

void nobody_sits() {
    player(1, kHome);
    pre();
    check(gf::world::observerList::is_resolved() && g_gf.installs == 0, "no rider, no hook");
    teleport(g_players[1], kCliff);
    step();
    check(g_reads.empty(), "no rider, nothing read");
    check(g_players[1].seen.near(kCliff), "the game's own focus");
}

// A mod boards riders (rider_recovery.cpp says so once one could be admitted): the hook is in before anyone sits. Its own
// run: the unit hooks once for the process.
void hooked_before_anyone_sits() {
    Player& rider = player(1, kHome);
    pre();
    check(g_gf.installs == 0, "no mod boards riders: no hook");
    g_hooks_wanted = true;
    pre();
    check(g_gf.installs == 1, "a mod boards riders: the observer list is hooked before anyone sits");
    teleport(rider, kCliff);
    step();
    check(g_reads.empty() && rider.seen.near(kCliff), "nothing is read while nobody sits");
    teleport(rider, kHome);
    sit(rider);
    pre();
    step();
    check(g_gf.installs == 1 && !g_reads.empty(), "the first rider puts in nothing more");
}

void seated_and_on_foot() {
    g_players.clear();
    Player& rider = player(1, kHome);
    Player& walker = player(2, {200, 10, 200});
    sit(rider);
    pre();
    check(g_gf.installs == 1, "the first rider hooks the observer list");

    // riding at 90 m/s: the game's own one-step lag stays
    Vec at = kHome;
    for (int i = 0; i < 3; ++i) {
        const Vec before = at;
        at.x += 4.5;
        rider.mount = at;
        step();
        check(rider.seen.near(before) && rider.at().near(at), "a seat in motion keeps the game's lag");
    }
    check(reads(1, "PlayerState") == 0 && reads(1, "PlayerInput") == 0, "nothing more is read of a rider close to focus");

    // the rider is teleported: the game puts them back on the seat after it took the focus
    teleport(rider, kCliff);
    step();
    check(rider.at().near(at), "the seat takes the body back");
    check(rider.seen.near(at), "the observer list sees the body, not the teleport's target");
    check(lines_with("rider focus: a seated player's focus was far") == 1, "and one line says so");
    step();
    check(rider.seen.near(at), "the next step is the game's own");

    // the mount is teleported with its rider (a command, fast travel of the mount, a mod)
    const Vec gone{6800, 700, 3300};
    rider.mount = gone;
    step();
    check(rider.seen.near(gone), "the focus goes with the mount");
    check(lines_with("rider focus: a seated player's focus was far") == 2, "a second time, a second line");

    // the other player walks and is teleported: nothing of theirs but the seat check is touched
    teleport(walker, kCliff);
    step();
    check(walker.seen.near(kCliff), "a player on foot is the game's");
    check(reads(2, "EntityAttachment") == 1 && reads(2, "ServerSlotAttachment") == 1, "only the seat is looked at");
    check(reads(2, "PlayerFocus") == 0 && reads(2, "CurrentTransform") == 0 && reads(2, "PlayerState") == 0 &&
              reads(2, "PlayerInput") == 0,
          "nothing else of a player on foot is read");

    // somebody gets off: the next step leaves them alone
    rider.seat = 0;
    pre();
    teleport(rider, kCliff);
    step();
    check(rider.seen.near(kCliff) && g_reads.empty(), "with nobody seated the hook reads nothing");
}

void both_kinds_of_seat_and_two_riders() {
    g_players.clear();
    Player& a = player(1, kHome);
    Player& b = player(16, {300, 20, 300});
    sit(a, 1);
    sit(b, 2);
    pre();
    teleport(a, kCliff);
    teleport(b, kCliff);
    step();
    check(a.seen.near(a.at()) && a.seen.near(kHome), "a root seat");
    check(b.seen.near(b.at()) && b.seen.near({300, 20, 300}), "an animation slot seat, the last player slot");
}

void building_fly_and_free_camera() {
    g_players.clear();
    Player& builder = player(1, kHome);
    Player& camera = player(2, kHome);
    sit(builder);
    sit(camera);
    spark(builder, kCliff);
    free_camera(camera, {1000, 500, 1000});
    pre();
    step();
    check(builder.seen.near(kCliff), "building fly keeps the spark's place");
    check(camera.seen.near({1000, 500, 1000}), "the free camera keeps the camera's place");
    teleport(builder, {10, 10, 10});
    step();
    check(builder.seen.near(kCliff), "also when teleported in building fly");
}

void another_world() {
    g_players.clear();
    Player& rider = player(1, kHome);
    sit(rider);
    pre();
    teleport(rider, kCliff);
    step(g_other_memory);
    check(rider.seen.near(kCliff) && g_reads.empty(), "another storage is not the server's");
    const uintptr_t world = kw::g_world.exchange(0);
    step();
    check(g_reads.empty(), "no server world, nothing read");
    kw::g_world = world;
}

// A mount that crosses the line every other step does not fill the log.
void the_line_is_said_a_few_times() {
    g_players.clear();
    Player& rider = player(1, kHome);
    sit(rider);
    pre();
    Vec at = kHome;
    for (int i = 0; i < 40; ++i) {
        at.x += i % 2 ? 1.0 : 9.0;
        rider.mount = at;
        step();
    }
    check(lines_with("rider focus: a seated player's focus was far") == 10, "ten lines in a run, then none");
    check(lines_with("until the game restarts") == 1, "and the last one says so");
    check(rider.seen.near({at.x, at.y, at.z}) || rider.seen.near({at.x - 1.0, at.y, at.z}), "the focus still follows");
}

// A mod keeps a far area loaded for one player: both hooks on the observer list, each does its own.
void with_a_kept_area() {
    kw::area_resolve();
    kw::area_ready();
    check(kw::area_register(core_api(), 7) == KILN_OK && g_area_table, "kiln.world.area registers");
    const auto& area = *static_cast<const KilnWorldAreaApi*>(g_area_table);
    KilnWorldAreaRequest request{};
    request.size = sizeof request;
    request.center = {4000, 0, 3000};
    request.radius = 32;
    request.player_slot = 0;
    KilnWorldAreaReply reply{};
    reply.size = sizeof reply;
    check(area.keep(9, &request, &reply) == KILN_OK && reply.ok && (reply.parts & KILN_WORLD_AREA_RELEVANT),
          "a lease takes the relevance part");

    g_players.clear();
    Player& rider = player(1, kHome);
    sit(rider);
    pre();
    std::memset(storage() + 0x400, 0, 16 * 12);
    teleport(rider, kCliff);
    step();
    check(rider.seen.near(kHome), "the focus follows the seat");
    int32_t x = 0, z = 0;
    std::memcpy(&x, storage() + 0x400, sizeof x);
    std::memcpy(&z, storage() + 0x404, sizeof z);
    check(x == 4000 && z == 3000 && storage()[0x408] == 1, "and the kept area's hot point is set");
    check(area.release(9, reply.lease) == KILN_OK, "released");
    rider.mount = kCliff;
    step();
    check(rider.seen.near(kCliff), "the focus still follows without the area");
}

// Players.ResendWorld through the same hook: the send factors in the game's own send states.
void everything_sent_again() {
    const auto& area = *static_cast<const KilnWorldAreaApi*>(g_area_table);
    alignas(16) static uint8_t states[3 * 16]{}, block[16]{};
    const auto set = [](int i, uint8_t slot, float factor) {
        states[16 * i] = 1;
        states[16 * i + 1] = slot;
        std::memcpy(states + 16 * i + 4, &factor, sizeof factor);
    };
    const auto factors = [](float a, float b, float c) {
        const float want[3] = {a, b, c};
        for (int i = 0; i < 3; ++i)
            if (std::memcmp(states + 16 * i + 4, &want[i], sizeof(float)) != 0) return false;
        return true;
    };
    const uint64_t count = 3;
    const uint8_t *data = states, *at = block;
    std::memcpy(block, &count, sizeof count);
    std::memcpy(block + 8, &data, sizeof data);
    std::memcpy(storage() + 0x500, &at, sizeof at);
    set(0, 3, 0.8f), set(1, 4, 1.0f), set(2, 5, 0.9f);

    check(area.resend(9, 6) == KILN_ERR_NOT_FOUND, "nobody in that slot: nothing to send again");
    check(area.resend(9, 3) == KILN_OK && factors(0.8f, 1.0f, 0.9f), "asked for: nothing is written before the game's step");
    fake_tick_count += 1000;  // the server stood still
    step();
    check(factors(0.0f, 1.0f, 0.9f), "the step reads 0 for that player and for nobody else");
    KilnWorldSendRange range{};
    range.size = sizeof range;
    check(area.send_range(3, &range) == KILN_OK && range.factor == 0.8f && (range.flags & KILN_WORLD_SEND_RESENDING),
          "the range read meanwhile is the one from before");
    fake_tick_count += 299;
    step();
    check(factors(0.0f, 1.0f, 0.9f), "held for 300 ms");
    fake_tick_count += 1;
    step();
    check(factors(0.8f, 1.0f, 0.9f), "then the old factor is back");

    check(area.resend(9, 3) == KILN_OK && area.resend(9, 4) == KILN_OK, "two players at once");
    step();
    check(factors(0.0f, 0.0f, 0.9f), "both are held");
    g_fault_with = storage();
    step();
    check(!g_fault_with && factors(0.8f, 1.0f, 0.9f), "the hook faults: both have their old factor back in the same step");
    check(area.resend(9, 3) == KILN_ERR_UNAVAILABLE && lines_with("world.resend: writing a send factor faulted") == 1,
          "and the resend is off, said once");
    std::memset(storage() + 0x500, 0, sizeof at);
}
}  // namespace

// What the unit takes from the rest of kiln.world.
namespace kw {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
Layout L;
Features F;
std::atomic<uintptr_t> g_world{0};
void logf(int level, const char* fmt, ...) {
    char text[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(text, sizeof text, fmt, ap);
    va_end(ap);
    core_log(g_owner, level, KilnStr{text, std::strlen(text)});
}
uint32_t component_hash(std::string_view name) {
    uint32_t h = 0x811c9dc5u;
    for (const std::string_view part : {std::string_view("keen::ecs::"), name})
        for (const unsigned char c : part) h = (h ^ c) * 0x01000193u;
    return h;
}
bool seh_call(void (*fn)(void*), void* context, unsigned long* code) {
    try {
        fn(context);
        if (context && context == g_fault_with) {
            g_fault_with = nullptr;
            *code = 0xc0000005;
            return false;
        }
        return true;
    } catch (...) {
        *code = 0xc0000005;
        return false;
    }
}
bool game_in_slice() { return false; }
bool rider_hooks_wanted() { return g_hooks_wanted; }  // rider_recovery.cpp: a mod boards riders
}  // namespace kw

int main(int argc, char**) {
    kw::g_api = core_api();
    kw::L.world_storage = kStorage;
    kw::g_world = reinterpret_cast<uintptr_t>(g_world_memory);

    if (argc > 1) {  // "boards"
        setup_gate();
        kw::rider_focus_ready();
        hooked_before_anyone_sits();
        std::printf("rider focus, a mod boards riders: %d checks, %d failures\n", checks, failures);
        return failures ? 1 : 0;
    }

    the_line();
    layouts_missing();

    setup_gate();
    kw::rider_focus_ready();
    check(g_pre.size() == 1 && lines_with("rider focus: off") == 7, "with everything there it waits for a rider");
    nobody_sits();
    seated_and_on_foot();
    both_kinds_of_seat_and_two_riders();
    building_fly_and_free_camera();
    another_world();
    with_a_kept_area();
    everything_sent_again();
    the_line_is_said_a_few_times();

    std::printf("rider focus: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
