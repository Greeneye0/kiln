// SPDX-License-Identifier: MIT
// kiln.spawn's part of the Gate's worldState kind (spawn.cpp, lane G9) on the host: the real spawn.cpp, catalog.cpp and
// tracker.cpp over a fake engine (game.h's functions below), a fake KilnApi and a fake kiln.internal.worldstate hub.
//  - the Gate turn never reads the engine's template list (review of G9; lab: a spawn of an unknown template made one
//    turn 145 ms): a name the catalog lacks waits (PENDING) for kiln.spawn's Pre, which reads the list once, outside the
//    turn, then spawns or refuses it; a timing check with an engine read that costs 100 ms.
//  - the loot node (loot_node.h, since 0.2.0-dev.33.17; HadToRegister 12-18): a template that rolls random loot is
//    created with RandomLootContainer {0, the nearest loaded node, 0}, as the game's spawners create theirs, over a fake
//    kiln.world (find, component, position); the node comes only from a placed spawner or what a spawner made, never
//    from a chest or a placed creature (review 33.17: their nodes carry the world's special items).
// No game or Wine. Run by tests/run.sh.
#include <algorithm>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <filesystem>
#include <fstream>
#include <map>
#include <mutex>
#include <set>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

#include "nlohmann/json.hpp"
#include "catalog.h"
#include "game.h"
#include "kiln_api.h"
#include "midstep.h"
#include "services/kiln_saves.h"
#include "services/kiln_spawn.h"
#include "tracker.h"
#include "../time/include/kiln_worldstate.h"
#include "host/guid_host.h"

// spawn.cpp's one structured-exception block (a component read of a live entity), as plain code: every standard header
// spawn.cpp takes is parsed above, before libstdc++'s own __try is replaced
#undef __try
#define __try
#define __except(x) if (false)
#define EXCEPTION_EXECUTE_HANDLER 1
#include "../spawn.cpp"

#include <unistd.h>

#include "host/fake_pickup_types.h"
#include "../../../plugins/emf/tests/fake_game_types.h"

// the test's own names (spawn.cpp's anonymous namespace is this file's too)
namespace gst {
int failures = 0, passes = 0;
void check(bool ok, const std::string& what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what.c_str());
    ok ? ++passes : ++failures;
}

// ---- the fake engine ----
std::vector<kspawn::TemplateRow> g_engine;  // the engine's template list
std::atomic<int> g_engine_ms{0};            // what one read of it costs
std::atomic<int> g_engine_reads{0};
uint32_t g_next_entity = 5000;
struct Reloaded {
    uint32_t id;
    double x;
    int64_t spawn_time;
};
std::vector<Reloaded> g_reloaded;
std::vector<uint32_t> g_destroyed;
bool g_stop_on_scan = false;

kspawn::Guid guid_of(uint32_t n) {
    kspawn::Guid g;
    g.b[0] = static_cast<uint8_t>(n), g.b[1] = static_cast<uint8_t>(n >> 8), g.b[2] = static_cast<uint8_t>(n >> 16);
    g.b[3] = 0x6b, g.b[15] = 0xd4;
    return g;
}
}  // namespace gst

using namespace gst;

namespace kspawn::game {
bool init(const KilnApi*, KilnOwner, std::string&) { return true; }
bool can_destroy() { return true; }
bool can_list_templates() { return true; }
bool can_list_entities() { return false; }
bool world_ready() { return true; }
bool world_from_core() { return true; }
int64_t ecs_now() { return 1000000000000ll; }
int64_t tick_period() { return 16666667; }
std::vector<std::pair<uint32_t, std::vector<uint8_t>>> g_created;  // the last create's components (hash, bytes)
uint32_t create(const Guid&, const SpawnComponent* comps, size_t n, unsigned long* fault) {
    *fault = 0;
    g_created.clear();
    for (size_t i = 0; i < n; ++i) {
        const auto* b = static_cast<const uint8_t*>(comps[i].data);
        g_created.push_back({comps[i].hash, std::vector<uint8_t>(b, b + comps[i].size)});
    }
    return ++g_next_entity;
}
bool destroy(uint32_t id, unsigned long* fault) {
    g_destroyed.push_back(id);
    *fault = 0;
    return true;
}
bool transform(uint32_t id, WorldTransform* out) {
    for (const auto& row : g_reloaded) if (row.id == id) {
        *out = {};
        out->pos[0] = m_to_fixed(row.x);
        return true;
    }
    return false;
}
bool component(uint32_t id, uint32_t hash, void** data, uint64_t* size) {
    if (hash != kSpawnTime) return false;
    for (auto& row : g_reloaded) if (row.id == id && row.spawn_time) {
        *data = &row.spawn_time;
        *size = sizeof row.spawn_time;
        return true;
    }
    return false;
}
bool entity_template(uint32_t, Guid*, uint32_t*) { return false; }
bool templates(std::vector<TemplateRow>& out) {
    ++g_engine_reads;
    if (const int ms = g_engine_ms.load()) std::this_thread::sleep_for(std::chrono::milliseconds(ms));
    out = g_engine;
    return true;
}
bool entities(std::vector<EntityRow>& out) {
    out.clear();
    for (const auto& row : g_reloaded) out.push_back({row.id, 0, guid_of(50001), true});
    if (g_stop_on_scan) {
        g_stop_on_scan = false;
        KilnWorldEvent event{};
        event.kind = KILN_WORLD_SERVER;
        event.event = KILN_WORLD_STOPPING;
        event.session = 1;
        on_world(&event, nullptr);
    }
    return !out.empty();
}
bool entities_by_template(const Guid&, std::vector<uint32_t>& out) {
    out.clear();
    return false;
}
std::string entity_map_stats() { return "fake"; }
bool can_track_owner() { return false; }
void attach_owner_registry(kspawn::owner::Registry*) {}
uint64_t server_world_tag() { return 0; }
}  // namespace kspawn::game

namespace gst {
// ---- the fake core and hub ----
std::string g_data_dir;
std::vector<std::string> g_log;
bool g_hub_up = true;  // kiln.internal.worldstate is published (kiln-time.dll loaded)

struct Done {
    uint64_t ticket;
    uint32_t field;
    KilnOwner owner;
    uint32_t outcome;
    std::string receipt, reason;
};
std::vector<Done> g_done;
struct Noted {
    KilnOwner owner;
    uint32_t field;
    std::string args, source;
};
std::vector<Noted> g_noted;
int g_attached = 0;

KilnResult KILN_CALL h_attach(KilnOwner, const KilnWorldStatePart*, KilnHandle* out) {
    ++g_attached;
    if (out) *out = static_cast<KilnHandle>(g_attached);
    return KILN_OK;
}
KilnResult KILN_CALL h_detach(KilnOwner, KilnHandle) { return KILN_OK; }
uint32_t KILN_CALL h_field(KilnStr n) {
    const std::string s(n.ptr, n.len);
    return s == "spawn" ? 61 : s == "destroy" ? 62 : 0;
}
KilnResult KILN_CALL h_note(KilnOwner, uint32_t, const KilnContentValue*, const KilnContentValue*, uint32_t, KilnStr) { return KILN_OK; }
KilnResult KILN_CALL h_foreign(uint32_t, const KilnContentValue*, KilnStr) { return KILN_OK; }
KilnResult KILN_CALL h_complete(uint64_t, const KilnGateResult*) { return KILN_OK; }
KilnResult KILN_CALL h_noted(KilnOwner owner, uint32_t field, KilnStr args, KilnStr, KilnStr source) {
    g_noted.push_back({owner, field, std::string(args.ptr, args.len), std::string(source.ptr, source.len)});
    return KILN_OK;
}
KilnResult KILN_CALL h_done(uint64_t ticket, uint32_t field, KilnOwner owner, uint32_t outcome, KilnStr receipt, KilnStr reason) {
    g_done.push_back({ticket, field, owner, outcome, std::string(receipt.ptr ? receipt.ptr : "", receipt.len),
                      std::string(reason.ptr ? reason.ptr : "", reason.len)});
    return KILN_OK;
}
const KilnWorldStateApi kHub = {{sizeof(KilnWorldStateApi), KILN_WORLDSTATE_INTERNAL_VERSION}, sizeof(KilnWorldStatePart), 0,
                                &h_attach, &h_detach, &h_field, &h_note, &h_foreign, &h_complete, &h_noted, &h_done};

KilnResult KILN_CALL g_owner_info(KilnOwner o, KilnGateOwnerInfo* out) {
    std::snprintf(out->mod, sizeof out->mod, "%s", o == 77 ? "raids" : "");
    std::snprintf(out->label, sizeof out->label, "%s", o == 77 ? "raids" : "kiln-spawn.dll");
    return KILN_OK;
}
KilnGateInternalApi make_gate() {
    KilnGateInternalApi g{};
    g.header = {sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION};
    g.kind_desc_size = sizeof(KilnGateKindDesc);
    g.bind_write_size = sizeof(KilnGateBindWrite);
    g.owner_info = &g_owner_info;
    return g;
}
const KilnGateInternalApi kGate = make_gate();

void KILN_CALL a_log(KilnOwner, int32_t, KilnStr t) { g_log.emplace_back(t.ptr, t.len); }
bool KILN_CALL a_feature(KilnStr) { return true; }
KilnResult KILN_CALL a_path(int32_t, char* buf, size_t cap, size_t* n) {
    if (n) *n = g_data_dir.size();
    if (!buf || cap <= g_data_dir.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, g_data_dir.c_str(), g_data_dir.size() + 1);
    return KILN_OK;
}
KilnResult KILN_CALL a_sub_tick(KilnOwner, int32_t, KilnTickFn, void*, KilnHandle* h) { return *h = 1, KILN_OK; }
KilnResult KILN_CALL a_sub_log(KilnOwner, KilnLogLineFn, void*, KilnHandle* h) { return *h = 1, KILN_OK; }
KilnResult KILN_CALL a_sub_world(KilnOwner, KilnWorldEventFn, void*, KilnHandle* h) { return *h = 1, KILN_OK; }
bool KILN_CALL a_on_tick() { return true; }
bool g_types_up = true;  // kiln.types (the fake: fake_pickup_types::g_build picks the build)
const KilnTypesApi* g_family_types = nullptr;

// ---- a fake kiln.world for the loot node: the loaded entities that carry a loot node ----
struct WorldEntity {
    KilnEntity id;
    float x, y, z;
    bool has_scene;     // SceneLootNodeId
    uint32_t scene;
    bool has_container; // RandomLootContainer {spawnedLootVersion, parentNodeId, defaultLabelsId}
    uint32_t container[3];
    uint32_t spawner;   // the spawner component it carries (DynamicRandomSpawner, TriggerSpawner, ...), 0 none
    uint8_t spawner_data[48];
};
std::vector<WorldEntity> g_world_entities;
bool g_world_up = false;                  // kiln.world is published (only the loot-node test)
int g_world_finds = 0;                    // find calls
KilnResult g_world_find_result = KILN_OK; // what find answers (KILN_ERR_WRONG_THREAD: kiln.world refuses now)
KilnResult KILN_CALL w_find(uint32_t hash, KilnEntity* out, uint32_t cap, uint32_t* count) {
    ++g_world_finds;
    if (g_world_find_result != KILN_OK) return g_world_find_result;
    std::vector<KilnEntity> m;
    for (const auto& e : g_world_entities)
        if ((hash == 0x688d481au && e.has_scene) || (hash == 0x061dda01u && e.has_container)) m.push_back(e.id);
    *count = static_cast<uint32_t>(m.size());
    for (uint32_t i = 0; i < cap && i < m.size(); ++i) out[i] = m[i];
    return m.size() > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}
const void* KILN_CALL w_component(KilnEntity id, uint32_t hash, uint32_t* size) {
    for (const auto& e : g_world_entities) {
        if (e.id != id) continue;
        if (hash == 0x688d481au && e.has_scene) return *size = 4, &e.scene;
        if (hash == 0x061dda01u && e.has_container) return *size = 12, e.container;
        if (hash && hash == e.spawner) return *size = sizeof e.spawner_data, e.spawner_data;
    }
    *size = 0;
    return nullptr;
}
KilnResult KILN_CALL w_position(KilnEntity id, KilnVec3* out) {
    for (const auto& e : g_world_entities)
        if (e.id == id) return *out = KilnVec3{e.x, e.y, e.z}, KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
KilnWorldApi make_world() {
    KilnWorldApi w{};
    w.header = {sizeof(KilnWorldApi), KILN_WORLD_VERSION};
    w.find = &w_find;
    w.component = &w_component;
    w.position = &w_position;
    return w;
}
const KilnWorldApi kWorld = make_world();

const void* KILN_CALL a_service(KilnStr n, uint32_t) {
    const std::string s(n.ptr, n.len);
    if (s == KILN_WORLD_SERVICE) return g_world_up ? &kWorld : nullptr;
    if (s == KILN_WORLDSTATE_INTERNAL_SERVICE) return g_hub_up ? &kHub : nullptr;
    if (s == KILN_GATE_INTERNAL_SERVICE) return &kGate;
    if (s == KILN_TYPES_SERVICE && g_types_up) return g_family_types ? g_family_types : fake_pickup_types::types();
    return nullptr;
}
KilnResult KILN_CALL a_register(KilnOwner, KilnStr, const void*) { return KILN_OK; }
uint32_t KILN_CALL a_side() { return KILN_SIDE_SERVER; }

KilnApi make_api() {
    KilnApi a{};
    a.size = sizeof a;
    a.abi_version = KILN_ABI_VERSION;
    a.log = &a_log;
    a.feature = &a_feature;
    a.path = &a_path;
    a.subscribe_tick = &a_sub_tick;
    a.subscribe_log = &a_sub_log;
    a.subscribe_world = &a_sub_world;
    a.on_tick_thread = &a_on_tick;
    a.service = &a_service;
    a.register_service = &a_register;
    a.side = &a_side;
    return a;
}
KilnApi g_fake_api = make_api();

KilnGateBindWrite action_write(const std::string& json, uint64_t ticket, KilnOwner owner = 77) {
    static std::string keep;
    keep = json;
    KilnGateBindWrite w{};
    w.size = sizeof w;
    w.bind = KILN_GATE_BIND_ACTION;
    w.owner = owner;
    w.ticket = ticket;
    w.step = 1;
    w.json = KilnStr{keep.data(), keep.size()};
    return w;
}

struct Answer {
    KilnGateResult r{};
    std::string receipt;
    double ms = 0;
};
Answer turn_spawn(const std::string& json, uint64_t ticket) {
    Answer a;
    a.r.size = sizeof a.r;
    a.r.outcome = KILN_GATE_APPLIED;
    const KilnGateBindWrite w = action_write(json, ticket);
    char receipt[512] = "";
    const auto t0 = std::chrono::steady_clock::now();
    part_action(nullptr, 1, &w, receipt, sizeof receipt, &a.r);
    a.ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    a.receipt = receipt;
    return a;
}

void pre(uint64_t step) {
    KilnTickInfo t{};
    t.size = sizeof t;
    t.step = step;
    g_last_refresh = now_s();  // the tracked records' refresh is not this test's
    on_pre(&t, nullptr);
}

std::string wolf(const char* name) {
    return std::string(R"({"template":")") + name + R"(","position":[10,20,30],"tag":"g9"})";
}

// The Gate turn resolves the template from kiln.spawn's catalog only; the engine's list is read in kiln.spawn's Pre.
void test_turn_never_reads_the_engine() {
    for (uint32_t i = 0; i < 12269; ++i) {
        kspawn::TemplateRow r;
        r.guid = guid_of(i + 1);
        char name[48];
        std::snprintf(name, sizeof name, "Animal_Wildlife_%05u", i);
        r.name = name;
        r.flags_known = true, r.transform = true;
        g_engine.push_back(r);
    }
    catalog::merge_engine(g_engine);
    g_engine_ms = 100;  // reading the engine's list costs 100 ms (lab: 145 ms for 12,269 templates)

    g_engine_reads = 0;
    const Answer known = turn_spawn(wolf("Animal_Wildlife_00042"), 11);
    check(known.r.outcome == KILN_GATE_APPLIED && std::strstr(known.receipt.c_str(), "\"entity\":\"e:") && g_engine_reads == 0,
          "a template the catalog has: spawned in the turn, receipt " + known.receipt);

    g_templates_at = now_s() - 10;  // the engine's list was last read 10 s ago: a read is due
    g_engine_reads = 0;
    const Answer unknown = turn_spawn(wolf("No_Such_Template_G9"), 12);
    std::printf("  the turn's spawn of an unknown template: %.1f ms (%d engine reads)\n", unknown.ms, g_engine_reads.load());
    check(g_engine_reads == 0 && unknown.ms < 20.0,
          "an unknown template: the Gate turn reads no engine list (" + std::to_string(g_engine_reads.load()) + " reads, " +
              std::to_string(unknown.ms) + " ms, the read costs 100 ms)");
    check(unknown.r.outcome == KILN_GATE_PENDING, "it waits (PENDING) for kiln.spawn's Pre");

    // a template the engine registered since the catalog read its list (a kiln.gamedata clone)
    kspawn::TemplateRow clone;
    clone.guid = guid_of(90001);
    clone.name = "Lab_Clone_Wolf_G9";
    clone.flags_known = true, clone.transform = true;
    g_engine.push_back(clone);
    const Answer later = turn_spawn(wolf("Lab_Clone_Wolf_G9"), 13);
    check(later.r.outcome == KILN_GATE_PENDING && g_engine_reads == 0, "a clone the catalog has not read yet waits too");

    g_done.clear();
    pre(64);
    check(g_engine_reads == 1, "kiln.spawn's Pre reads the engine's list once for both (" + std::to_string(g_engine_reads.load()) + ")");
    const auto done = [](uint64_t t) -> const Done* {
        for (const Done& d : g_done)
            if (d.ticket == t) return &d;
        return nullptr;
    };
    const Done* d12 = done(12);
    const Done* d13 = done(13);
    check(d12 && d12->outcome == KILN_GATE_REFUSED && std::strstr(d12->reason.c_str(), "gate:no_key") && d12->field == 61 && d12->owner == 77,
          "then the unknown one is refused (gate:no_key) under its owner: " + (d12 ? d12->reason : std::string("no answer")));
    check(d13 && d13->outcome == KILN_GATE_APPLIED && std::strstr(d13->receipt.c_str(), "\"entity\":\"e:"),
          "and the clone is spawned with its receipt: " + (d13 ? d13->receipt : std::string("no answer")));

    // within 5 s of a read the list cannot know more: refused at once, nothing waits
    g_engine_reads = 0;
    const Answer again = turn_spawn(wolf("No_Such_Template_G9"), 14);
    check(again.r.outcome == KILN_GATE_REFUSED && std::strstr(again.r.reason, "gate:no_key") && g_engine_reads == 0 && again.ms < 20.0,
          "right after a read an unknown template is refused at once (gate:no_key), no read in the turn");
    g_done.clear();
    pre(65);
    check(g_done.empty() && g_engine_reads == 0, "and nothing was left waiting");
}

// KilnTemplateInfo.family (since 0.2.0-dev.32.18): a caller of the 232-byte record gets the game's family value with
// KILN_TEMPLATE_FLAG_FAMILY; a caller built before (KILN_TEMPLATE_INFO_V1_SIZE, 224 bytes, as Kiln.Saves' mirror) is
// still answered, with nothing written past its 224 bytes and no flag for a family it cannot see; smaller is refused.
// Fails on 0.2.0-dev.32.17 code: the record has no family field or V1 size there (and its size check, against
// sizeof(KilnTemplateInfo), would refuse every 224-byte caller once the record grows).
void test_template_family_and_old_sizes() {
    kspawn::TemplateRow chest;
    chest.guid = guid_of(91001), chest.name = "Lab_Family_Chest", chest.family = 4, chest.family_known = true;
    chest.flags_known = true, chest.transform = true;
    g_engine.push_back(chest);
    catalog::merge_engine(g_engine);
    KilnGuid g{};
    std::memcpy(g.b, chest.guid.b, 16);

    KilnTemplateInfo full{};
    full.size = sizeof full;
    full.reserved = 0xabcdu;  // cleared: the whole record is written
    check(t_template_get(&g, &full) == KILN_OK && full.family == 4 && (full.flags & KILN_TEMPLATE_FLAG_FAMILY) &&
              (full.flags & KILN_TEMPLATE_FLAG_KNOWN) && full.reserved == 0 && std::strcmp(full.name, "Lab_Family_Chest") == 0,
          "a 232-byte caller: the game's family (4) with KILN_TEMPLATE_FLAG_FAMILY");

    alignas(KilnTemplateInfo) unsigned char raw[sizeof(KilnTemplateInfo)];
    std::memset(raw, 0x5c, sizeof raw);
    auto* v1 = reinterpret_cast<KilnTemplateInfo*>(raw);
    v1->size = KILN_TEMPLATE_INFO_V1_SIZE;
    bool tail_untouched = true;
    const KilnResult v1rc = t_template_get(&g, v1);
    for (size_t i = KILN_TEMPLATE_INFO_V1_SIZE; i < sizeof raw; ++i) tail_untouched = tail_untouched && raw[i] == 0x5c;
    check(v1rc == KILN_OK && tail_untouched && std::strcmp(v1->name, "Lab_Family_Chest") == 0 &&
              (v1->flags & KILN_TEMPLATE_FLAG_KNOWN) && !(v1->flags & KILN_TEMPLATE_FLAG_FAMILY),
          "a 224-byte caller (before 0.2.0-dev.32.18): answered, nothing written past 224 bytes, no FAMILY flag");
    v1->size = KILN_TEMPLATE_INFO_V1_SIZE;
    const std::string nm = "Lab_Family_Chest";
    check(t_template_find(KilnStr{nm.data(), nm.size()}, v1) == KILN_OK && t_template_at(0, v1) == KILN_OK,
          "template_find and template_at take a 224-byte record too");

    KilnTemplateInfo small{};
    small.size = KILN_TEMPLATE_INFO_V1_SIZE - 4;
    check(t_template_get(&g, &small) == KILN_ERR_INVALID_ARGUMENT, "a record smaller than 224 bytes is refused (INVALID_ARGUMENT)");

    kspawn::TemplateRow plain;
    plain.guid = guid_of(91002), plain.name = "Lab_No_Family", plain.family = 4;  // a build without spawn/template.family
    g_engine.push_back(plain);
    catalog::merge_engine(g_engine);
    std::memcpy(g.b, plain.guid.b, 16);
    KilnTemplateInfo none{};
    none.size = sizeof none;
    check(t_template_get(&g, &none) == KILN_OK && none.family == 0 && !(none.flags & KILN_TEMPLATE_FLAG_FAMILY),
          "a build whose sigdb lacks spawn/template.family: family 0, no flag");
}

// An old member's call without an owner counts under kiln.spawn itself (kiln_spawn.h), not under the hub's kiln-time.
void test_ownerless_old_calls() {
    g_noted.clear();
    KilnSpawnRequest req{};
    req.size = sizeof req;
    const std::string name = "Animal_Wildlife_00007";
    req.template_name = KilnStr{name.data(), name.size()};
    req.position = KilnVec3{1, 2, 3};
    KilnEntity e = 0;
    check(t_spawn(&req, &e) == KILN_OK && e, "the v1 spawn runs at once");
    check(t_destroy(e) == KILN_OK, "and the v1 destroy");
    check(g_noted.size() == 2 && g_noted[0].owner == 42 && g_noted[1].owner == 42 && g_noted[0].field == 61 && g_noted[1].field == 62,
          "both are noted under kiln.spawn's own owner (42), not 0: " + std::to_string(g_noted.empty() ? 0 : g_noted[0].owner));
    g_noted.clear();
    check(t_spawn_by(77, &req, &e) == KILN_OK && g_noted.size() == 1 && g_noted[0].owner == 77 && g_noted[0].source == "Spawn.Spawn",
          "spawn_by names its caller");
}

// Server 27054986 spawns a loose item with keen::ecs::DynamicRuntimePickupItem { PickupItemData data } (8 bytes:
// itemId, level u8, rarity, pickupAmount u16); keen::ecs::PickupItem lost its itemId there and the engine refuses a spawn
// naming it. 26430253 / client 26430625 take PickupItem (28 bytes). kiln.spawn builds the build's own from kiln.types.
const std::vector<uint8_t>* pickup_component(uint32_t hash) {
    for (const auto& [h, b] : kspawn::game::g_created)
        if (h == hash) return &b;
    return nullptr;
}
void test_item_pickup_per_build() {
    KilnEntity e = 0;
    // the generic pickup template the game's spawnPickupItem uses (and kiln.spawn's spawn_item)
    kspawn::TemplateRow generic;
    kspawn::Guid::parse("a56d2777-daf1-4164-90d4-b7b12749c723", &generic.guid);
    generic.name = "Base_LootPickup_Generic_Gravity";
    generic.flags_known = true, generic.transform = true;
    g_engine.push_back(generic);
    g_engine_ms = 0;
    catalog::merge_engine(g_engine);
    fake_pickup_types::g_build = &fake_pickup_types::kNew;
    resolve_pickup();
    g_log.clear();
    const KilnResult rc_new = t_spawn_item(722268629, 5, KilnVec3{1, 2, 3}, 300, 0, KilnStr{"", 0}, KilnStr{"", 0}, &e);
    check(rc_new == KILN_OK && e, "27054986: spawn_item runs (" + std::to_string(rc_new) + (g_log.empty() ? "" : ": " + g_log.back()) + ")");
    const auto* dyn = pickup_component(0xc6bfba33u);
    const uint8_t want_new[8] = {0xd5, 0xf1, 0x0c, 0x2b, 0xff, 0, 5, 0};  // itemId 722268629, level 300 -> 255 (u8), amount 5
    check(dyn && dyn->size() == 8 && std::memcmp(dyn->data(), want_new, 8) == 0 && !pickup_component(0x08775a90u),
          "27054986: the pickup is DynamicRuntimePickupItem { itemId, level clamped to its u8, rarity 0, amount }, never PickupItem");
    fake_pickup_types::g_build = &fake_pickup_types::kOld;
    resolve_pickup();
    check(t_spawn_item(722268629, 5, KilnVec3{1, 2, 3}, 3, 0, KilnStr{"", 0}, KilnStr{"", 0}, &e) == KILN_OK && e,
          "26430253: spawn_item runs");
    const auto* old = pickup_component(0x08775a90u);
    uint8_t want_old[28] = {};
    const uint32_t id = 722268629, lvl = 3;
    const uint16_t amt = 5;
    std::memcpy(want_old, &id, 4), std::memcpy(want_old + 20, &lvl, 4), std::memcpy(want_old + 26, &amt, 2);
    check(old && old->size() == 28 && std::memcmp(old->data(), want_old, 28) == 0,
          "26430253 / client 26430625: the pickup is PickupItem (28 bytes: itemId +0, level u32 +20, amount +26)");
    g_types_up = false;
    resolve_pickup();
    kspawn::game::g_created.clear();
    check(t_spawn_item(722268629, 5, KilnVec3{1, 2, 3}, 3, 0, KilnStr{"", 0}, KilnStr{"", 0}, &e) == KILN_ERR_UNAVAILABLE &&
              kspawn::game::g_created.empty(),
          "without kiln.types no item pickup is spawned (nothing compiled in to guess with)");
    g_types_up = true;
    fake_pickup_types::g_build = &fake_pickup_types::kOld;
    resolve_pickup();
}

void test_item_pickup_ex() {
    using Fn = KilnResult(KILN_CALL*)(KilnOwner, uint32_t, uint32_t, KilnVec3, int32_t, uint32_t, uint32_t, KilnStr, KilnStr, KilnEntity*);
    // Frozen v1 tail: origin is at 152. The new function must append, never move a legacy slot.
    check(kTable.header.size >= 168, "spawn_item_ex appends at byte 160");
    if (kTable.header.size < 168) return;
    Fn ex = nullptr;
    std::memcpy(&ex, reinterpret_cast<const uint8_t*>(&kTable) + 160, sizeof ex);
    check(ex != nullptr, "spawn_item_ex is published");
    if (!ex) return;
    for (const auto* build : {&fake_pickup_types::kNew, &fake_pickup_types::kOld}) {
        fake_pickup_types::g_build = build;
        resolve_pickup();
        g_noted.clear();
        KilnEntity e = 0;
        check(ex(77, 722268629, 5, {1, 2, 3}, 3, 4, KILN_SPAWN_NO_TRACK, {"emf", 3}, {"emf:raids", 9}, &e) == KILN_OK && e,
              "explicit rarity pickup creates an entity on either reflected layout");
        const auto* bytes = pickup_component(g_pickup.hash);
        check(bytes && bytes->at(g_pickup.rarity) == 4, "the pickup keeps its requested rarity");
        check(g_noted.size() == 1 && g_noted[0].owner == 77, "the pickup Gate action belongs to its caller");
        const auto made = g_next_entity;
        check(ex(0, 1, 1, {1, 2, 3}, 0, 0, 0, {}, {}, &e) == KILN_ERR_INVALID_ARGUMENT && e == 0,
              "the owned pickup refuses owner 0 without creating anything");
        check(ex(77, 1, 1, {1, 2, 3}, 0, 256, 0, {}, {}, &e) == KILN_ERR_INVALID_ARGUMENT && e == 0 && made == g_next_entity,
              "rarity wider than the game's byte is refused, not truncated");
    }
}

// A creature spawned through kiln.spawn had no loot node (parentNodeId 0, no SceneLootNodeId): its corpse filled nothing
// and the game switched its "Loot" offer off (HadToRegister 12-18, reward-overhaul's pack adds). The game's spawners
// pass RandomLootContainer {0, their node, 0} (server 0xec290, pushed at 0xec927); kiln.spawn now passes the same with
// the nearest loaded node, for templates that roll random loot, unless the caller passes its own.
size_t count_of(uint32_t hash) {
    size_t n = 0;
    for (const auto& [h, b] : kspawn::game::g_created) n += h == hash;
    return n;
}
void test_loot_node() {
    // the reflection of a build with both loot components (LootContainerId as its 4-byte HashKey32)
    std::vector<fake_pickup_types::Type> loot_build = fake_pickup_types::kOld;
    loot_build.push_back({"keen::ecs::RandomLootContainer", KILN_TYPE_STRUCT, 12, 0x061dda01u,
                          {{"spawnedLootVersion", "keen::uint32", 0}, {"parentNodeId", "keen::LootContainerId", 4},
                           {"defaultLabelsId", "keen::LootContainerId", 8}}});
    loot_build.push_back({"keen::ecs::SceneLootNodeId", KILN_TYPE_STRUCT, 4, 0x688d481au, {{"id", "keen::LootContainerId", 0}}});
    loot_build.push_back({"keen::LootContainerId", KILN_TYPE_U32, 4, 0, {}});
    fake_pickup_types::g_build = &loot_build;
    resolve_loot();
    check(g_loot_state.load() == 1 && g_loot.container_hash == 0x061dda01u && g_loot.container_size == 12 && g_loot.parent == 4,
          "the build's RandomLootContainer (12 bytes, parentNodeId +4) resolves from kiln.types");

    kspawn::TemplateRow hound;
    hound.guid = guid_of(93001), hound.name = "Enemy_Lab_Scavenger_Hound";
    hound.flags_known = true, hound.transform = true, hound.random_loot = true;  // RandomLoot + RandomLootContainer
    kspawn::TemplateRow rock;
    rock.guid = guid_of(93002), rock.name = "Prop_Lab_Rock";
    rock.flags_known = true, rock.transform = true;
    g_engine.push_back(hound);
    g_engine.push_back(rock);
    g_engine_ms = 0;
    catalog::merge_engine(g_engine);

    g_world_entities = {
        {7001, 12, 20, 30, false, 0, true, {1, 0x00026ad4u, 0x80943338u}, 0, {}},  // a natural hound its spawner gave 0x26ad4, 2 m
        {7002, 10, 20, 30, false, 0, true, {0, 0, 0}, 0, {}},                       // a kiln.spawn creature of 33.16: node 0
        {7003, 100, 20, 30, true, 0x11111u, true, {0, 0, 0}, 0, {}},                // a placed chest (SceneLootNodeId): never lent
        {7004, 100, 20, 45, true, 0x55555u, false, {0, 0, 0}, 0xc7555611u, {}},     // a placed random spawner, 15 m from the chest
        {7005, 400, 20, 30, true, 0x22222u, false, {0, 0, 0}, 0x2c8e0433u, {}},     // a placed trigger spawner
        {7006, 700, 20, 30, true, 0x66666u, true, {0, 0x66666u, 0}, 0, {}},         // a placed creature's corpse: its own node
        {7007, 1000, 20, 30, true, 0x77777u, true, {0, 0, 0}, 0, {}},               // a chest with nothing else near
    };
    g_world_up = true;
    g_world_finds = 0;
    g_world_find_result = KILN_OK;
    g_loot_area = {};
    auto spawn = [&](const char* name, KilnVec3 at, const KilnSpawnComponent* comps = nullptr, uint32_t n = 0) {
        KilnSpawnRequest req{};
        req.size = sizeof req;
        req.template_name = KilnStr{name, std::strlen(name)};
        req.position = at;
        req.components = comps;
        req.component_count = n;
        KilnEntity e = 0;
        kspawn::game::g_created.clear();
        g_log.clear();
        return t_spawn(&req, &e) == KILN_OK && e != 0;
    };
    const uint8_t want_26ad4[12] = {0, 0, 0, 0, 0xd4, 0x6a, 0x02, 0, 0, 0, 0, 0};

    check(spawn("Enemy_Lab_Scavenger_Hound", {10, 20, 30}), "a pack add spawns");
    const auto* rlc = pickup_component(0x061dda01u);
    check(rlc && rlc->size() == 12 && std::memcmp(rlc->data(), want_26ad4, 12) == 0 && count_of(0x061dda01u) == 1,
          "it is created with RandomLootContainer {0, 0x00026ad4, 0}: the nearest loaded node, as its spawner gives a natural hound");
    check(!g_log.empty() && g_log.back().find("(loot node 0x00026ad4)") != std::string::npos,
          "kiln.log names the node: " + (g_log.empty() ? std::string() : g_log.back()));
    const int finds = g_world_finds;
    check(finds == 2, "one read of the world (SceneLootNodeId, RandomLootContainer): " + std::to_string(finds) + " finds");

    check(spawn("Enemy_Lab_Scavenger_Hound", {100, 20, 31}), "a second add elsewhere, 1 m from a chest");
    rlc = pickup_component(0x061dda01u);
    check(rlc && rlc->size() == 12 && rlc->at(4) == 0x55 && rlc->at(5) == 0x55 && rlc->at(6) == 0x05 && rlc->at(7) == 0,
          "it gets the spawner's node 0x55555 (14 m), never the nearer chest's 0x11111");
    check(g_world_finds == finds, "within 5 s the world's nodes are not read again (a pack's adds share one read)");
    check(spawn("Enemy_Lab_Scavenger_Hound", {420, 20, 30}), "an add near a trigger spawner");
    rlc = pickup_component(0x061dda01u);
    check(rlc && rlc->size() == 12 && rlc->at(4) == 0x22 && rlc->at(5) == 0x22 && rlc->at(6) == 0x02 && rlc->at(7) == 0,
          "it gets the trigger spawner's node 0x22222");
    auto warned_now = [] {
        bool w = false;
        for (const auto& line : g_log) w = w || line.find("no loot node within 256 m") != std::string::npos;
        return w;
    };
    check(spawn("Enemy_Lab_Scavenger_Hound", {700, 20, 31}) && count_of(0x061dda01u) == 0 && warned_now(),
          "a placed creature's corpse lends none: with nothing else near, no node, and kiln.log says so");
    check(spawn("Enemy_Lab_Scavenger_Hound", {1000, 20, 31}) && count_of(0x061dda01u) == 0 && warned_now(),
          "a chest with no spawner or spawner-made creature near: no node (the spawn goes as before), and kiln.log says so");

    check(spawn("Prop_Lab_Rock", {10, 20, 30}) && count_of(0x061dda01u) == 0,
          "a template that rolls no random loot gets no RandomLootContainer");

    uint32_t own[3] = {0, 0x33333u, 0};
    const KilnSpawnComponent mine{0x061dda01u, 0, own, 12};
    check(spawn("Enemy_Lab_Scavenger_Hound", {10, 20, 30}, &mine, 1) && count_of(0x061dda01u) == 1,
          "a caller's own RandomLootContainer is the only one");
    rlc = pickup_component(0x061dda01u);
    check(rlc && std::memcmp(rlc->data() + 4, &own[1], 4) == 0, "and its node is the caller's (0x33333)");
    const uint32_t scene = 0x44444u;
    const KilnSpawnComponent node{0x688d481au, 0, &scene, 4};
    check(spawn("Enemy_Lab_Scavenger_Hound", {10, 20, 30}, &node, 1) && count_of(0x061dda01u) == 0 &&
              count_of(0x688d481au) == 1,
          "a caller's SceneLootNodeId: Kiln adds no RandomLootContainer of its own");


    g_loot_area = {};
    g_loot_misses = 0;  // the next miss is logged
    g_world_find_result = KILN_ERR_WRONG_THREAD;
    const int before = g_world_finds;
    check(spawn("Enemy_Lab_Scavenger_Hound", {10, 20, 30}) && count_of(0x061dda01u) == 0,
          "kiln.world refuses the read: the spawn still goes, without a node");
    bool refused_said = false, radius_said = false;
    for (const auto& line : g_log) {
        refused_said = refused_said || line.find("kiln.world could not list") != std::string::npos;
        radius_said = radius_said || line.find("no loot node within 256 m") != std::string::npos;
    }
    check(refused_said && !radius_said, "and kiln.log says kiln.world could not list them, not that nothing is near");
    g_world_find_result = KILN_OK;
    check(spawn("Enemy_Lab_Scavenger_Hound", {10, 20, 30}) && count_of(0x061dda01u) == 1 && g_world_finds > before + 1,
          "a refused read is not kept: the next spawn reads the world again and gets the node");

    fake_pickup_types::g_build = &fake_pickup_types::kOld;  // a reflection without the loot components
    resolve_loot();
    check(g_loot_state.load() == -1 && spawn("Enemy_Lab_Scavenger_Hound", {10, 20, 30}) && count_of(0x061dda01u) == 0,
          "a build whose reflection lacks them: spawns as before, nothing guessed");

    g_world_up = false;
    g_world_tbl.store(nullptr);  // the tests after this one run without kiln.world, as before
    g_world_entities.clear();
    g_loot_area = {};
    g_loot_state.store(0);
}

void test_cleanup_after_reload() {
    // The untracked goat can be closer to the recorded position than the tracked one.
    constexpr int64_t original = 14316666958, reset = 12050000241;
    auto cleanup = [&](const char* name, std::vector<Reloaded> rows, uint32_t expected, bool live = false) {
        g_destroyed.clear();
        g_reloaded = std::move(rows);
        tracker::Record r{};
        r.serial = 4;
        r.tmpl = guid_of(50001);
        r.name = name;
        r.spawn_time = original;
        r.live = live;
        if (live) r.entity = g_reloaded.front().id;
        tracker::replace({r}, false);
        KilnSpawnCleanup result{};
        result.size = sizeof result;
        const auto rc = i_cleanup({}, {}, &result);
        const auto wanted = expected ? std::vector<uint32_t>{expected} : std::vector<uint32_t>{};
        check(rc == KILN_OK && result.missing == (expected ? 0u : 1u) &&
              result.destroyed == wanted.size() && g_destroyed == wanted && tracker::count() == 0,
              std::string("cleanup after reload: ") + name + " expected entity " + std::to_string(expected));
    };
    const char* goat = "PLACEMENT_HELPER_T1_Animal_Farm_Goat";
    cleanup(goat, {{1026, 4.25, reset}, {1027, 5.16, reset}}, 0);
    cleanup(goat, {{1026, 0.0, 0}, {1027, 5.16, 0}}, 0);
    cleanup("Z_PLACEMENT_HELPER__Pet_Cat_01_dark", {{1026, 0.1, 0}}, 0);
    cleanup(goat, {{1026, 0.0, 0}, {1027, 5.16, original}}, 1027);
    cleanup("Prop_Deco_Steppeprops_Barrel_01", {{1028, 0.1, 0}}, 1028);
    cleanup("Prop_Deco_Steppeprops_Barrel_01", {{1028, 0.31, 0}}, 0);
    cleanup("NPC_Townsfolk", {{1029, 7.5, 0}, {1030, 4.0, 0}}, 1030);
    cleanup("Animal_Wildlife_T1_Goat_AG2", {{1026, 4.25, 0}}, 0);
    cleanup("Enemy_Vukah_Melee", {{1026, 0, 0}}, 0);
    cleanup(goat, {{1026, 0, original}, {1027, 5.16, original}}, 0);
    cleanup(goat, {{1026, 0, 0}}, 0, true); // id reused without a readable marker
    cleanup(goat, {{1026, 0, 0}, {1027, 5.16, original}}, 1027, true);
    cleanup(goat, {{1026, 0, original}}, 1026, true);
    cleanup("", {{1026, 0, 0}}, 0); // GUID-only spawn with no known template name
    // Sidecar names can be absent or stale. Use current catalog evidence too.
    catalog::merge_engine({{guid_of(50001), goat}});
    cleanup("Old_Template_Name", {{1026, 0, 0}}, 0);
    cleanup("", {{1026, 0, 0}, {1027, 5.16, original}}, 1027);
    fake_game_types::Catalog types;
    types.add_enum("keen::ecs::TemplateFamily", {{"Animal", 83}, {"Container", 84}, {"Prop", 85}});
    const auto api = fake_game_types::api(&types);
    g_family_types = &api;
    catalog::merge_engine({{guid_of(50001), "Modded_Goat", 83, true}});
    cleanup("Modded_Goat", {{1031, 0, 0}}, 0);
    catalog::merge_engine({{guid_of(50001), "Animal_Feeding_Feeder_01", 84, true}});
    cleanup("Animal_Feeding_Feeder_01", {{1032, 0.1, 0}}, 1032);
    cleanup("Animal_Feeding_Feeder_01", {{1032, 4.0, 0}}, 0);
    g_family_types = nullptr;

    // A second world can reuse an id before spawn's first Pre has opened its own tracker.
    tracker::Record previous{};
    previous.serial = 5;
    previous.entity = 1033;
    previous.tmpl = guid_of(50001);
    previous.name = goat;
    previous.spawn_time = original;
    previous.live = true;
    tracker::replace({previous}, false);
    g_reloaded = {{1033, 0, original}};
    g_destroyed.clear();
    g_world_steps = 6000;
    KilnWorldEvent event{};
    event.kind = KILN_WORLD_SERVER;
    event.event = KILN_WORLD_STOPPING;
    event.session = 1;
    on_world(&event, nullptr);
    pre_impl(); // the engine can still report the closing world's address
    check(!g_started && !ensure_tracker(), "a late tick cannot reopen the stopped tracker");
    event.event = KILN_WORLD_STARTED;
    event.session = 2;
    on_world(&event, nullptr);
    check(world_state() == KILN_SPAWN_WORLD_LOADING, "a new session has its own loading grace period");
    check(i_refresh(nullptr) == KILN_ERR_UNAVAILABLE, "no refresh of the previous world's tracker before the first Pre");
    check(i_cleanup({}, {}, nullptr) == KILN_ERR_UNAVAILABLE && g_destroyed.empty(),
          "no cleanup of a reused id from a previous world's tracker before the first Pre");
    previous.live = false;
    tracker::replace({previous}, false);
    g_started = true;
    g_world_running = true;
    g_stop_on_scan = true;
    tracker::Record saved{};
    check(i_cleanup({}, {}, nullptr) == KILN_ERR_UNAVAILABLE && !g_stop_on_scan && g_destroyed.empty() &&
          tracker::at(0, &saved) && !saved.live, "a stop during the scan discards its results and prevents destruction");
    event.session = 3;
    on_world(&event, nullptr);
    g_started = true;
    g_world_running = true;
    g_stop_on_scan = true;
    uint32_t live = 99;
    check(i_refresh(&live) == KILN_ERR_UNAVAILABLE && !g_stop_on_scan && !live &&
          tracker::at(0, &saved) && !saved.live, "a stop during refresh prevents a success response or a stale tracker");
    g_reloaded.clear();
}

void test_restored_world_tracker_mismatch_and_match() {
    // Reproduces why spawn/<world>.json must travel with a world's backup.
    // Case A (left over): at T0 Kiln spawned a prop, removed before T1 so T1's sidecar is empty. Restoring T0 with
    // T1's sidecar leaves the prop unfindable by cleanup; restoring T0's sidecar lets cleanup remove it.
    g_closed = false;
    g_started = true;
    g_world_running = true;
    g_stop_on_scan = false;
    g_world_steps = 6000;
    catalog::merge_engine({{guid_of(50001), "Prop_Deco_Steppeprops_Barrel_01"}});

    tracker::Record t0_spawn{};
    t0_spawn.serial = 11;
    t0_spawn.tmpl = guid_of(50001);
    t0_spawn.name = "Prop_Deco_Steppeprops_Barrel_01";
    t0_spawn.spawn_time = 14316666958;
    t0_spawn.tag = "raid";
    t0_spawn.live = false;

    const KilnStr raid{"raid", 4};
    g_reloaded = {{2001, 0.05, t0_spawn.spawn_time}};
    g_destroyed.clear();
    tracker::replace({}, false);  // T1 empty sidecar
    KilnSpawnCleanup res{};
    res.size = sizeof res;
    check(i_cleanup(raid, {}, &res) == KILN_OK && res.destroyed == 0 && g_destroyed.empty(),
          "spawn case A (mismatch): T0 world with T1 empty sidecar leaves T0 spawned prop behind");

    g_destroyed.clear();
    tracker::replace({t0_spawn}, false);  // restored T0 sidecar
    res = {};
    res.size = sizeof res;
    check(i_cleanup(raid, {}, &res) == KILN_OK && res.destroyed == 1 &&
              g_destroyed == std::vector<uint32_t>{2001},
          "spawn case A (matched): T0 world with restored T0 sidecar cleans up T0 spawned prop");

    // Case C (wrong one): at T0 an unmarked prop stands at (0,0,0) and T0's sidecar is empty. After T0 Kiln spawned
    // the same prop template at that spot, so T1's sidecar lists it. Restoring T0 with T1's sidecar matches the
    // unmarked T0 prop by template + position (< 0.3 m) and removes it; restoring T0's empty sidecar leaves it alone.
    tracker::Record t1_spawn{};
    t1_spawn.serial = 12;
    t1_spawn.tmpl = guid_of(50001);
    t1_spawn.name = "Prop_Deco_Steppeprops_Barrel_01";
    t1_spawn.spawn_time = 15000000123;
    t1_spawn.live = false;

    g_reloaded = {{2002, 0.05, 0}};  // unmarked T0 prop (not Kiln's)
    g_destroyed.clear();
    tracker::replace({t1_spawn}, false);  // T1 sidecar
    res = {};
    res.size = sizeof res;
    check(i_cleanup({}, {}, &res) == KILN_OK && res.destroyed == 1 && g_destroyed == std::vector<uint32_t>{2002},
          "spawn case C (mismatch): T0 world with T1 sidecar removes an unmarked T0 prop at the same spot");

    g_destroyed.clear();
    tracker::replace({}, false);  // restored T0 empty sidecar (T1 set aside)
    res = {};
    res.size = sizeof res;
    check(i_cleanup({}, {}, &res) == KILN_OK && res.destroyed == 0 && g_destroyed.empty(),
          "spawn case C (matched): T0 world with T0 empty sidecar leaves unmarked T0 prop alone");
    g_reloaded.clear();
}

}  // namespace gst

int main() {
    std::setvbuf(stdout, nullptr, _IONBF, 0);  // every line before a sanitizer's abort
    g_data_dir = (std::filesystem::temp_directory_path() / ("kiln-gate-spawn-" + std::to_string(::getpid()))).string();
    std::filesystem::create_directories(g_data_dir);
    KilnPluginInfo info{};
    info.size = sizeof info;
    g_hub_up = false;  // kiln-time.dll loads after kiln-spawn.dll: its hub is not there at kiln.spawn's start
    const KilnResult rc = kiln_plugin_main(&g_fake_api, 42, &info);
    check(rc == KILN_OK && g_ok, "kiln.spawn starts on the fake core");
    check(g_attached == 0 && !g_ws.load(), "no hub at kiln.spawn's start: nothing attached yet");
    g_hub_up = true;
    if (info.on_ready) info.on_ready(info.user);
    check(info.on_ready && g_attached == 2 && g_ws.load(),
          "at ready (every service's main ran) the spawn and destroy parts attach: served from the first step, not the 64th");
    if (rc != KILN_OK || !g_ok) return std::printf("gate_spawn_test: kiln.spawn did not start (%d)\n", rc), 1;
    g_started = true;
    g_world_running = true;
    test_turn_never_reads_the_engine();
    test_template_family_and_old_sizes();
    test_ownerless_old_calls();
    test_item_pickup_per_build();
    test_item_pickup_ex();
    test_loot_node();
    test_cleanup_after_reload();
    test_restored_world_tracker_mismatch_and_match();
    tracker::flush(2000);
    std::error_code ec;
    std::filesystem::remove_all(g_data_dir, ec);
    std::printf("gate_spawn_test: %d passed, %d failed\n", passes, failures);
    return failures ? 1 : 0;
}
