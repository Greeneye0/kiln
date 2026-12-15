// SPDX-License-Identifier: MIT
// EMF's main API file, the spawn, destroy, give_item and save cases, as conformance checks of kiln-emf (kiln#215).
//
// The cases and their names are EMF's (matenm and the EMF contributors, MIT; EMF 0.6.24 tests/test_api.cpp; the list of all
// its cases and where each went is in the header of test_api_core.cpp). There they run through EMF's core state with the
// game's spawn and destroy functions faked and a dispatcher whose step runs the queued callbacks. Here the production
// api_spawn.cpp (spawn, spawn_ex) and api_game.cpp (destroy, give_item, on_save, on_load) are linked and the calls go
// through the slots fill_spawn() and fill_game() wire. What stands in for EMF's faked game functions is a fake kiln.spawn
// (spawn and destroy, with and without an owner, spawn_item, the capability bits) and a fake kiln.world that gives a
// player's position; what stands in for EMF's "inside a callback on that world" is ContextScope, the context kiln-emf sets
// around a mod's callback, on a fake KilnApi that says which world runs and that the tick thread is on; what stands in
// for EMF's save events is a fake kiln.saves queue that game_server_pre() reads in the server world's Pre.
//
// Holds these cases of EMF's test_api.cpp (names as in EMF), by their number in the list in test_api_core.cpp: 12, 13, 14,
// 15, 25, 28, 29 (7 of the 63), plus Kiln-specific cases (marked in their names). Nothing left out in this area.
//
// The save cases keep the callbacks in a module static of api_game.cpp that has no reset, so the on_save / on_load case
// runs in a child process (fork_child.h; a check in a child is CK()).
//
// A case tagged [differs] asserts what kiln-emf does where that is not what EMF does; the tag's text names the row in
// docs/kiln/emf-parity.md.
// `conformance_test_api_core_spawn --test-case="*[differs*" --list-test-cases` lists them.
// Where only the log wording differs, the case asserts Kiln's wording.
#include <doctest.h>

#include <cstdarg>
#include <cstring>
#include <filesystem>
#include <functional>
#include <map>
#include <string>
#include <vector>

#include "emf/emf.hpp"
#include "emf_internal.h"
#include "fork_child.h"
#include "services/kiln_saves.h"
#include "slow_parts.h"

namespace kemf {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
uint32_t g_side = KILN_SIDE_SERVER;
Services S;
Paths P;
thread_local Context t_ctx;
std::vector<std::unique_ptr<Mod>> g_mods;
std::mutex g_mods_mutex;
static Mod mod;
static std::vector<std::string> g_lines;
Mod* caller_mod(const void*) { return &mod; }
Mod* mod_of_address(const void*) { return &mod; }
Mod* find_mod(std::string_view) { return nullptr; }
const char* mod_name(const Mod*) { return "mod"; }
bool valid_mod_id(std::string_view) { return true; }
void unsupported(const Mod*, const char* fn, const char* why) { g_lines.push_back(std::string(fn) + " unsupported: " + (why ? why : "")); }
void refuse(const Mod*, const char* fn, const char* why, bool) { g_lines.push_back(std::string(fn) + " refused: " + why); }
void note_call(const char*) {}
void logf(int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_lines.push_back(vformat(fmt, ap));
    va_end(ap);
}
void mod_logf(const Mod*, int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_lines.push_back(vformat(fmt, ap));
    va_end(ap);
}
uint64_t now_ms() { return 1000; }
uint64_t qpc_ns() { return 0; }
uint32_t server_session() { return 1; }
bool windows_want_frame() { return false; }
EmfWorld* world_of_kind(uint32_t kind) { return reinterpret_cast<EmfWorld*>(g_api->world(kind)); }
bool on_thread_of(EmfWorld* w) { return g_api->on_tick_thread() && w == world_of_kind(KILN_WORLD_SERVER); }
bool guarded(Mod*, const char*, ThunkFn fn, void* ctx) { return fn(ctx), true; }
uint32_t type_size(uint32_t) { return 0; }
std::wstring to_wide(std::string_view s) { return std::wstring(s.begin(), s.end()); }
std::string path_utf8(const std::filesystem::path& p) { return p.string(); }
void io_post(const char*, std::function<void()>) {}
bool write_file_atomic(const std::filesystem::path&, std::string_view) { return false; }
void players_world_loaded() {}
std::string settings_summary(const Mod*) { return {}; }
bool settings_set_text(const char*, const char*, const char*, std::string*) { return false; }
}  // namespace kemf
using namespace kemf;

namespace {

uint8_t g_server_obj[16], g_other_obj[16];
EmfWorld* ws() { return reinterpret_cast<EmfWorld*>(g_server_obj); }
EmfWorld* other() { return reinterpret_cast<EmfWorld*>(g_other_obj); }
bool g_on_tick = true;
const uint8_t kGuid[16] = {1};

uintptr_t KILN_CALL k_world(uint32_t kind) { return kind == KILN_WORLD_SERVER ? reinterpret_cast<uintptr_t>(g_server_obj) : 0; }
bool KILN_CALL k_on_tick_thread() { return g_on_tick; }
KilnApi g_kapi{};

// ------------------------------------------------------------------------------------------------ kiln.spawn ------
struct SpawnSeen {
    int calls = 0;
    KilnOwner owner = 0;
    uint32_t flags = 0;
    uint8_t guid0 = 0;
    KilnVec3 position{};
    std::string tag, origin;
    std::vector<KilnSpawnComponent> components;
    std::vector<std::vector<uint8_t>> component_bytes;
} g_spawn;
struct ItemSeen {
    int calls = 0;
    uint32_t item = 0, amount = 0, flags = 0;
    KilnVec3 position{};
    std::string tag, origin;
} g_item;
struct DestroySeen {
    int calls = 0;
    KilnOwner owner = 0;
    KilnEntity entity = 0;
} g_destroy;
uint32_t g_caps = KILN_SPAWN_CAP_COMPONENTS;

void note_spawn(KilnOwner owner, const KilnSpawnRequest* req) {
    ++g_spawn.calls;
    g_spawn.owner = owner;
    g_spawn.flags = req->flags;
    g_spawn.guid0 = req->template_guid.b[0];
    g_spawn.position = req->position;
    g_spawn.tag = std::string(req->tag.ptr, req->tag.len);
    g_spawn.origin = std::string(req->origin.ptr, req->origin.len);
    g_spawn.components.clear();
    g_spawn.component_bytes.clear();
    for (uint32_t i = 0; i < req->component_count; ++i) {
        g_spawn.components.push_back(req->components[i]);
        const auto* b = static_cast<const uint8_t*>(req->components[i].data);
        g_spawn.component_bytes.push_back(std::vector<uint8_t>(b, b + req->components[i].size));
    }
}
KilnResult KILN_CALL s_spawn(const KilnSpawnRequest* req, KilnEntity* out) {
    note_spawn(0, req);
    *out = 6808;
    return KILN_OK;
}
KilnResult KILN_CALL s_spawn_by(KilnOwner owner, const KilnSpawnRequest* req, KilnEntity* out) {
    note_spawn(owner, req);
    *out = 6808;
    return KILN_OK;
}
KilnResult KILN_CALL s_destroy(KilnEntity e) {
    ++g_destroy.calls;
    g_destroy.owner = 0;
    g_destroy.entity = e;
    return KILN_OK;
}
KilnResult KILN_CALL s_destroy_by(KilnOwner owner, KilnEntity e) {
    ++g_destroy.calls;
    g_destroy.owner = owner;
    g_destroy.entity = e;
    return KILN_OK;
}
KilnResult KILN_CALL s_template_get(const KilnGuid*, KilnTemplateInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL s_spawn_item(uint32_t item, uint32_t amount, KilnVec3 p, int32_t, uint32_t flags, KilnStr tag, KilnStr origin, KilnEntity* out) {
    ++g_item.calls;
    g_item = {g_item.calls, item, amount, flags, p, std::string(tag.ptr, tag.len), std::string(origin.ptr, origin.len)};
    *out = 7001;
    return KILN_OK;
}
uint32_t KILN_CALL s_capabilities() { return g_caps; }
KilnSpawnApi g_kspawn{};

// the player's place: entity 42 stands at (5, 0, 0); entity 7 has no transform
KilnResult KILN_CALL w_position(KilnEntity e, KilnVec3* out) {
    if (e != 42) return KILN_ERR_NOT_FOUND;
    *out = KilnVec3{5, 0, 0};
    return KILN_OK;
}
KilnWorldApi g_kworld{};

// ------------------------------------------------------------------------------------------------ kiln.saves ------
std::vector<KilnSaveEvent> g_save_events;
uint64_t save_event(uint32_t kind, uint16_t slot = 0, uint64_t request = 0, uint32_t revision = 0) {
    KilnSaveEvent e{};
    e.size = sizeof e;
    e.seq = g_save_events.size() + 1;
    e.kind = kind;
    e.slot = slot;
    e.save_seq = request;
    e.revision = revision;
    g_save_events.push_back(e);
    return e.seq;
}
bool g_late_write = false;
uint16_t g_late_write_slot = 0;
uint32_t g_late_write_rev = 0;
bool g_late_write_zero_seq = false;
uint32_t g_save_features = KILN_SAVES_CAN_LOAD | KILN_SAVES_CAN_WRITE;
KilnResult KILN_CALL sv_status(KilnSavesStatus* out) {
    if (!out || out->size < sizeof(KilnSavesStatus)) return KILN_ERR_INVALID_ARGUMENT;
    out->features = g_save_features;
    out->last_seq = g_save_events.size();
    return KILN_OK;
}
KilnResult KILN_CALL sv_next_event(uint64_t after, KilnSaveEvent* out) {
    for (const KilnSaveEvent& e : g_save_events)
        if (e.seq > after) {
            *out = e;
            return KILN_OK;
        }
    if (g_late_write) {  // the writer finishes just after the first empty read during STOPPING
        g_late_write = false;
        save_event(KILN_SAVE_EVENT_WRITTEN, g_late_write_slot, g_late_write_zero_seq ? 0 : after, g_late_write_rev);
    }
    return KILN_ERR_NOT_FOUND;
}
KilnSavesApi g_ksaves{};
// the item registry: kiln.items knows 0x22 only
KilnItemsApi g_kitems{};
KilnResult KILN_CALL i_info(uint32_t id, KilnItemInfo*) { return id == 0x22 ? KILN_OK : KILN_ERR_NOT_FOUND; }

bool logged(const std::string& needle) {
    for (const auto& l : g_lines)
        if (l.find(needle) != std::string::npos) return true;
    return false;
}

struct Fixture {
    EmfApi table{};
    Fixture() {
        g_lines.clear();
        g_spawn = {};
        g_item = {};
        g_destroy = {};
        g_caps = KILN_SPAWN_CAP_COMPONENTS;
        g_on_tick = true;
        g_save_events.clear();
        g_late_write = false;
        g_late_write_slot = 0;
        g_late_write_rev = 0;
        g_late_write_zero_seq = false;
        g_save_features = KILN_SAVES_CAN_LOAD | KILN_SAVES_CAN_WRITE;
        g_kapi = {};
        g_kapi.size = sizeof g_kapi;
        g_kapi.world = &k_world;
        g_kapi.on_tick_thread = &k_on_tick_thread;
        g_api = &g_kapi;
        g_kspawn = {};
        g_kspawn.header = {sizeof g_kspawn, KILN_SPAWN_VERSION};
        g_kspawn.spawn = &s_spawn;
        g_kspawn.spawn_by = &s_spawn_by;
        g_kspawn.destroy = &s_destroy;
        g_kspawn.destroy_by = &s_destroy_by;
        g_kspawn.template_get = &s_template_get;
        g_kspawn.spawn_item = &s_spawn_item;
        g_kspawn.capabilities = &s_capabilities;
        S.spawn = &g_kspawn;
        g_kworld = {};
        g_kworld.header = {sizeof g_kworld, KILN_WORLD_VERSION};
        g_kworld.position = &w_position;
        S.world = &g_kworld;
        g_ksaves = {};
        g_ksaves.header = {sizeof g_ksaves, KILN_SAVES_VERSION};
        g_ksaves.status = &sv_status;
        g_ksaves.next_event = &sv_next_event;
        S.saves = &g_ksaves;
        g_kitems = {};
        g_kitems.header = {sizeof g_kitems, KILN_ITEMS_VERSION};
        g_kitems.item_info = &i_info;
        S.items = &g_kitems;
        mod.id = "emf_tests";
        mod.owner = 42;
        table.size = sizeof table;
        table.version = EMF_API_VERSION;
        fill_game(&table);
        fill_spawn(&table);
    }
    ~Fixture() {
        S.spawn = nullptr;
        S.world = nullptr;
        S.saves = nullptr;
        S.items = nullptr;
        g_api = nullptr;
    }
    // the server world's next step: what kiln.saves queued is read
    void step() {
        SlowParts parts;
        game_server_pre(&parts);
    }
};

}  // namespace

TEST_CASE("api v2: spawn and destroy refuse without resolved signatures or on a client world") {
    // EMF has no spawn or destroy function resolved in its fixture. Here kiln.spawn is missing, and then the world is not
    // the server world a callback is running on.
    Fixture f;
    const EmfApi* api = &f.table;
    REQUIRE(api->spawn != nullptr);
    REQUIRE(api->destroy != nullptr);
    S.spawn = nullptr;
    {
        ContextScope scope(&mod, ws(), true);
        CHECK_FALSE(api->spawn(ws(), kGuid, 0, 0, 0));
        CHECK(logged("spawn unsupported: kiln.spawn is not available"));
        CHECK_FALSE(api->destroy(ws(), 5));
        CHECK(logged("destroy unsupported: kiln.spawn is not available"));
        CHECK_FALSE(api->spawn(nullptr, kGuid, 0, 0, 0));
    }
    S.spawn = &g_kspawn;
    {
        ContextScope scope(&mod, other(), true);  // a world that is not the server world
        CHECK_FALSE(api->spawn(other(), kGuid, 0, 0, 0));
        CHECK_FALSE(api->destroy(other(), 5000));
        CHECK_FALSE(api->spawn(nullptr, kGuid, 0, 0, 0));
    }
    CHECK(g_spawn.calls == 0);
    CHECK(g_destroy.calls == 0);
}

TEST_CASE("api v2: on_save / on_load subscribe to the core's save events") {
    in_child("on_save on_load", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        if (!api->on_save || !api->on_load) {
            CK(false);
            return;
        }
        static int saves = 0, loads = 0;
        static uint16_t save_slot = 0, load_slot = 0;
        api->on_save([](uint16_t slot, void*) { ++saves, save_slot = slot; }, nullptr);
        api->on_load([](uint16_t slot, void*) { ++loads, load_slot = slot; }, nullptr);
        save_event(KILN_SAVE_EVENT_WRITTEN, 1);
        save_event(KILN_SAVE_EVENT_LOADED, 1);
        save_event(KILN_SAVE_EVENT_LOADED, 1);
        f.step();  // kiln-emf reads kiln.saves' queue in the server world's Pre
        CK(saves == 1);
        CK(loads == 2);
        CK(save_slot == 1 && load_slot == 1);
        f.step();  // nothing new: nothing again
        CK(saves == 1 && loads == 2);
    });
}

TEST_CASE("kiln#287: the last server step, then player-left and shutdown writes, then a different world") {
    in_child("saves across STOPPING", [](ChildChecks& ck) {
        Fixture f;
        std::vector<uint16_t> saves, loads;
        auto record = [](uint16_t slot, void* p) { static_cast<std::vector<uint16_t>*>(p)->push_back(slot); };
        f.table.on_save(record, &saves);
        f.table.on_load(record, &loads);
        saves_world_started(1);
        save_event(KILN_SAVE_EVENT_LOADED, 17);
        save_event(KILN_SAVE_EVENT_WRITTEN);
        f.step();
        CK(loads.size() == 1 && loads[0] == 17);
        CK(saves.size() == 1 && saves[0] == 17);
        save_event(KILN_SAVE_EVENT_SAVING, 17);
        save_event(KILN_SAVE_EVENT_WRITTEN, 17, 3);
        for (int i = 0; i < 20; ++i) save_event(KILN_SAVE_EVENT_FAILED);
        save_event(KILN_SAVE_EVENT_SAVING, 17);
        g_late_write = true;
        saves_world_stopping();
        CK(saves.size() == 3 && saves[1] == 17 && saves[2] == 17);
        CK(!g_late_write);
        saves_world_stopping();
        CK(saves.size() == 3 && loads.size() == 1);

        save_event(KILN_SAVE_EVENT_WRITTEN, 17);  // stale at STARTED
        saves_world_started(2);
        save_event(KILN_SAVE_EVENT_WRITTEN, 17);  // stale before LOADED
        f.step();
        CK(saves.size() == 3 && loads.size() == 1);
        save_event(KILN_SAVE_EVENT_LOADED, 5);
        save_event(KILN_SAVE_EVENT_WRITTEN, 17, 3);  // old request completing after LOADED
        save_event(KILN_SAVE_EVENT_WRITTEN);
        f.step();
        saves_world_stopping();
        CK(loads.size() == 2 && loads[1] == 5);
        CK(saves.size() == 4 && saves[3] == 5);

        save_event(KILN_SAVE_EVENT_WRITTEN, 5);
        save_event(KILN_SAVE_EVENT_LOADED, 0);  // a load observed before the first step
        save_event(KILN_SAVE_EVENT_WRITTEN);
        saves_world_started(3);
        f.step();
        CK(loads.size() == 3 && loads[2] == 0);
        CK(saves.size() == 5 && saves[4] == 0);
        save_event(KILN_SAVE_EVENT_LOADED, 9);  // no settings replay or player joins during teardown
        save_event(KILN_SAVE_EVENT_WRITTEN);
        saves_world_stopping();
        CK(loads.size() == 3 && saves.size() == 6 && saves[5] == 9);
    });
}

TEST_CASE("kiln#287: no completion by teardown, retried write and a build without a load hook") {
    in_child("save boundaries", [](ChildChecks& ck) {
        Fixture f;
        std::vector<uint16_t> saves;
        f.table.on_save([](uint16_t slot, void* p) { static_cast<std::vector<uint16_t>*>(p)->push_back(slot); }, &saves);
        saves_world_started(1);
        save_event(KILN_SAVE_EVENT_LOADED, 4);
        save_event(KILN_SAVE_EVENT_SAVING, 4);
        f.step();
        saves_world_stopping();
        CK(saves.empty() && logged("without a completed write for save #2"));
        save_event(KILN_SAVE_EVENT_WRITTEN, 4, 2);
        save_event(KILN_SAVE_EVENT_LOADED, 4);  // reopen the same slot
        saves_world_started(2);
        save_event(KILN_SAVE_EVENT_WRITTEN, 4);  // drop_world cleared the old request ID
        f.step();
        CK(saves.empty());
        save_event(KILN_SAVE_EVENT_SAVING, 4);
        save_event(KILN_SAVE_EVENT_FAILED, 4, 6);
        f.step();
        CK(saves.empty());
        save_event(KILN_SAVE_EVENT_WRITTEN, 4, 6);
        saves_world_stopping();
        CK(saves.size() == 1 && saves[0] == 4);

        g_save_features = KILN_SAVES_CAN_WRITE;
        save_event(KILN_SAVE_EVENT_WRITTEN, 4);
        saves_world_started(3);
        save_event(KILN_SAVE_EVENT_WRITTEN, 0);
        f.step();
        CK(saves.size() == 2 && saves[1] == 0);
        save_event(KILN_SAVE_EVENT_WRITTEN, 9);
        saves_world_started(4);  // even if the previous world had no destroy event
        save_event(KILN_SAVE_EVENT_WRITTEN, 2);
        f.step();
        CK(saves.size() == 3 && saves[2] == 2);
    });
}

TEST_CASE("kiln#287: overlapping player-left and shutdown writes with drop_world zeroing save_seq") {
    in_child("overlapping shutdown saves", [](ChildChecks& ck) {
        Fixture f;
        g_save_features = KILN_SAVES_CAN_LOAD | KILN_SAVES_CAN_WRITE | KILN_SAVES_CAN_REQUEST;
        std::vector<uint16_t> saves;
        f.table.on_save([](uint16_t slot, void* p) { static_cast<std::vector<uint16_t>*>(p)->push_back(slot); }, &saves);
        saves_world_started(1);
        save_event(KILN_SAVE_EVENT_LOADED, 17, 0, 3665);
        f.step();

        // Save #1 finishes Save2WriteWorld (s2.result = 0) before its on_write_after reads the header;
        // meanwhile Save #2 is accepted and overwrites kiln.saves' g_current_save_seq, and drop_world
        // runs before EMF's STOPPING handler so Save #2's late WRITTEN reports save_seq = 0.
        const uint64_t s1 = save_event(KILN_SAVE_EVENT_SAVING, 17, 0, 3666);
        const uint64_t s2 = save_event(KILN_SAVE_EVENT_SAVING, 17, 0, 3667);
        (void)s1;
        save_event(KILN_SAVE_EVENT_WRITTEN, 17, s2, 3666);  // Save #1 tagged with Save #2's seq
        g_late_write = true;
        g_late_write_slot = 17;
        g_late_write_rev = 3667;
        g_late_write_zero_seq = true;
        saves_world_stopping();
        CK(saves.size() == 2 && saves[0] == 17 && saves[1] == 17);
        CK(!g_late_write);
        CK(!logged("without a completed write"));

        // Same overlap even when revision is unavailable (0), plus an abandoned failed save before a good one.
        saves_world_started(2);
        save_event(KILN_SAVE_EVENT_LOADED, 8);
        f.step();
        const uint64_t failed_save = save_event(KILN_SAVE_EVENT_SAVING, 8);
        for (int i = 0; i < 4; ++i) save_event(KILN_SAVE_EVENT_FAILED, 8, failed_save);
        const uint64_t ok_save = save_event(KILN_SAVE_EVENT_SAVING, 8);
        save_event(KILN_SAVE_EVENT_WRITTEN, 8, ok_save);
        f.step();
        CK(saves.size() == 3 && saves[2] == 8);
        const uint64_t p1 = save_event(KILN_SAVE_EVENT_SAVING, 8);
        const uint64_t p2 = save_event(KILN_SAVE_EVENT_SAVING, 8);
        (void)p1;
        save_event(KILN_SAVE_EVENT_WRITTEN, 8, p2);
        g_late_write = true;
        g_late_write_slot = 0;
        g_late_write_rev = 0;
        g_late_write_zero_seq = true;
        saves_world_stopping();
        CK(saves.size() == 5 && saves[3] == 8 && saves[4] == 8);
        CK(!g_late_write);
        CK(!logged("without a completed write"));
    });
}

TEST_CASE("kiln#287: missed STOPPING after an unread SAVING fences late unattributed writes") {
    in_child("missed stopping unread saving", [](ChildChecks& ck) {
        Fixture f;
        g_save_features = KILN_SAVES_CAN_LOAD | KILN_SAVES_CAN_WRITE | KILN_SAVES_CAN_REQUEST;
        std::vector<uint16_t> saves, loads;
        auto record = [](uint16_t slot, void* p) { static_cast<std::vector<uint16_t>*>(p)->push_back(slot); };
        f.table.on_save(record, &saves);
        f.table.on_load(record, &loads);

        // Session 1 accepts a save after its last Pre and ends without KILN_WORLD_STOPPING.
        saves_world_started(1);
        save_event(KILN_SAVE_EVENT_LOADED, 4);
        f.step();
        save_event(KILN_SAVE_EVENT_SAVING, 4);  // unread by Pre; drop_world runs at Session 2 STARTED
        saves_world_started(2);
        save_event(KILN_SAVE_EVENT_LOADED, 5);
        save_event(KILN_SAVE_EVENT_WRITTEN, 4, 0);  // Session 1's late write after drop_world
        f.step();
        CK(loads.size() == 2 && loads[1] == 5);
        CK(saves.empty());

        // Session 2's own save succeeds normally.
        const uint64_t s2 = save_event(KILN_SAVE_EVENT_SAVING, 5);
        save_event(KILN_SAVE_EVENT_WRITTEN, 5, s2);
        f.step();
        CK(saves.size() == 1 && saves[0] == 5);

        // Same missed-STOPPING scenario on a build without KILN_SAVES_CAN_LOAD.
        g_save_features = KILN_SAVES_CAN_WRITE | KILN_SAVES_CAN_REQUEST;
        save_event(KILN_SAVE_EVENT_SAVING, 5);  // unread before Session 3 starts
        saves_world_started(3);
        save_event(KILN_SAVE_EVENT_WRITTEN, 5, 0);  // stale unattributed write from Session 2
        f.step();
        CK(saves.size() == 1);
        const uint64_t s3 = save_event(KILN_SAVE_EVENT_SAVING, 11);
        save_event(KILN_SAVE_EVENT_WRITTEN, 0, s3);  // slot carried from SAVING when CAN_LOAD is off
        f.step();
        CK(saves.size() == 2 && saves[1] == 11);
    });
}

TEST_CASE("api v2: spawn and destroy only act on the world passed to the running callback") {
    Fixture f;
    const EmfApi* api = &f.table;
    g_lines.clear();
    // outside any callback (e.g. another thread): refused, logged, kiln.spawn is not called
    CHECK(api->spawn(ws(), kGuid, 1, 2, 3) == 0u);
    CHECK_FALSE(api->destroy(ws(), 5000));
    CHECK(g_spawn.calls == 0);
    CHECK(g_destroy.calls == 0);
    CHECK(logged("spawn refused"));
    CHECK(logged("destroy refused"));
    uint32_t same = 0, cross = 1;
    bool destroyed = false;
    {
        ContextScope scope(&mod, ws(), true);
        same = api->spawn(ws(), kGuid, 1, 2, 3);
        cross = api->spawn(other(), kGuid, 1, 2, 3);  // a world other than the one being dispatched
        destroyed = api->destroy(ws(), 5000);
    }
    CHECK(same == 6808u);
    CHECK(cross == 0u);
    CHECK(destroyed);
    CHECK(g_spawn.calls == 1);
    CHECK(g_destroy.calls == 1);
    // what kiln.spawn is asked for: the mod's own owner, an untracked entity labelled as EMF's
    CHECK(g_spawn.owner == 42);
    CHECK(g_spawn.position.x == 1);
    CHECK(g_spawn.position.y == 2);
    CHECK(g_spawn.position.z == 3);
    CHECK((g_spawn.flags & KILN_SPAWN_NO_TRACK) != 0);
    CHECK(g_spawn.tag == "emf");
    CHECK(g_spawn.origin == "emf:mod");
    CHECK(g_destroy.owner == 42);
    CHECK(g_destroy.entity == 5000u);
}

TEST_CASE("api v2: destroy never removes a player (reference.md: \"never a player\"), whatever id a mod passes") {
    // EMF refuses an entity that has a PlayerState. kiln.spawn's rule, which kiln-emf applies before it asks, is the ids
    // 1..1023 (the players' ids): the same for the ids of the players.
    Fixture f;
    bool player = true, other_entity = false;
    {
        ContextScope scope(&mod, ws(), true);
        player = f.table.destroy(ws(), 7);
        other_entity = f.table.destroy(ws(), 5000);
    }
    CHECK_FALSE(player);
    CHECK(other_entity);
    CHECK(g_destroy.calls == 1);  // kiln.spawn was asked once: for 5000
    CHECK(logged("destroy refused: players (1..1023) are never destroyed"));  // EMF: "destroy refused: entity 7 is a player"
}

TEST_CASE("api v2: destroy refuses an id in 1..1023 by its number, and does not look at what the entity has (this file's own case) [differs] (destroy (2): by design)") {
    // EMF looks for a PlayerState on the entity; kiln-emf (like kiln.spawn's destroy) refuses by number: an entity in the
    // players' range that is no player is refused, and the id of a player above it would not be (the game gives players
    // 1..1023, so the difference does not show in a game).
    Fixture f;
    bool low = true, high = false;
    {
        ContextScope scope(&mod, ws(), true);
        low = f.table.destroy(ws(), 1000);
        high = f.table.destroy(ws(), 1024);
    }
    CHECK_FALSE(low);
    CHECK(high);
    CHECK(g_destroy.calls == 1);
    CHECK(g_destroy.entity == 1024u);
}

// ---- v5: items ----
TEST_CASE("api v5: version 5 with the item functions") {
    Fixture f;
    const EmfApi* api = &f.table;
    CHECK(api->version >= 5);
    CHECK(api->give_item);
    CHECK(api->spawn_ex);
    // for_each_item, find_item and item_info are wired by the same fill_game(); test_api_core_items.cpp calls them
    CHECK(api->for_each_item);
    CHECK(api->find_item);
    CHECK(api->item_info);
}

TEST_CASE("api v5: give_item drops a pickup at the player, only inside a callback on that world") {
    // As in EMF, the item is checked against the item registry (kiln.items item_info) before a pickup is spawned: an
    // item id nobody has is refused ("unknown item", 0) and spawns nothing.
    Fixture f;
    const EmfApi* api = &f.table;
    g_lines.clear();
    CHECK(api->give_item(ws(), 42, 0x22, 3) == 0u);  // not inside a callback
    CHECK(logged("give_item refused"));
    CHECK(g_item.calls == 0);
    uint32_t given = 0, unknown = 1, no_player = 1;
    {
        ContextScope scope(&mod, ws(), true);
        given = api->give_item(ws(), 42, 0x22, 3);  // entity 42 stands at (5, 0, 0)
        no_player = api->give_item(ws(), 7, 0x22, 1);
        unknown = api->give_item(ws(), 42, 0x99, 1);
    }
    CHECK(given == 7001u);
    CHECK(no_player == 0u);
    CHECK(unknown == 0u);
    CHECK(logged("give_item refused: unknown item"));
    REQUIRE(g_item.calls == 1);  // the unknown item spawned nothing
    CHECK(g_item.item == 0x22u);
    CHECK(g_item.position.x == 5);
    CHECK(g_item.position.y == 1);  // dropped 1 m above the player
    CHECK(g_item.position.z == 0);
    CHECK((g_item.flags & KILN_SPAWN_NO_TRACK) != 0);
    CHECK(g_item.tag == "emf");
    CHECK(g_item.origin == "emf:mod");
    CHECK(logged("give_item refused: the player has no position"));  // EMF: "give_item: player 7 ..."
}

TEST_CASE("api v5: give_item drops the amount asked for (the amount of the pickup)") {
    Fixture f;
    ContextScope scope(&mod, ws(), true);
    CHECK(f.table.give_item(ws(), 42, 0x22, 3) == 7001u);
    CHECK(g_item.amount == 3u);
    CHECK(f.table.give_item(ws(), 42, 0x22, 0) == 0u);      // a count of 0
    CHECK(f.table.give_item(ws(), 42, 0x22, 70000) == 0u);  // more than a pickup holds
    CHECK(f.table.give_item(ws(), 42, 0, 1) == 0u);         // no item
    CHECK(g_item.calls == 1);
}

TEST_CASE("api v5: spawn_ex passes extra component data inside a callback") {
    Fixture f;
    const EmfApi* api = &f.table;
    static const uint32_t level = 9;
    static const EmfComponentInit inits[1] = {{0x1234u, 4, &level}};
    uint32_t id = 0;
    {
        ContextScope scope(&mod, ws(), true);
        id = api->spawn_ex(ws(), kGuid, 1, 2, 3, inits, 1);
    }
    CHECK(id == 6808u);  // EMF's fake gives 7001: the id kiln.spawn answers is the fake's
    REQUIRE(g_spawn.components.size() == 1);  // EMF: 2 (its own transform comes first); kiln.spawn makes that one itself
    CHECK(g_spawn.components[0].hash == 0x1234u);
    CHECK(g_spawn.components[0].size == 4);
    uint32_t sent = 0;
    std::memcpy(&sent, g_spawn.component_bytes[0].data(), 4);
    CHECK(sent == 9u);
    // the CurrentTransform is the position's and never an extra component; kiln.spawn without spawn-time components refuses
    static const EmfComponentInit transform[1] = {{0x027ac564u, 4, &level}};
    {
        ContextScope scope(&mod, ws(), true);
        CHECK(api->spawn_ex(ws(), kGuid, 1, 2, 3, transform, 1) == 0u);
        CHECK(logged("spawn_ex refused: the CurrentTransform comes from x, y, z"));
        g_caps = 0;
        CHECK(api->spawn_ex(ws(), kGuid, 1, 2, 3, inits, 1) == 0u);
        CHECK(logged("spawn_ex unsupported: kiln.spawn spawn-time components are unavailable"));
    }
}
