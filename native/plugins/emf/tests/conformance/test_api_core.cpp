// SPDX-License-Identifier: MIT
// EMF's main API file, the world and core cases, as conformance checks of kiln-emf (kiln#215).
//
// The cases and their names are EMF's (matenm and the EMF contributors, MIT; EMF 0.6.24 tests/test_api.cpp). That file is
// EMF's biggest (63 cases over most of the API), so it is split over five conformance binaries by area, each its own
// file and its own binary: test_api_core.cpp (this one: worlds, ticks, components, entities, logging, session, template
// components, signatures, write_memory), test_api_core_events.cpp (programs, events, on_event, singletons and other-entity
// reads and writes), test_api_core_items.cpp (items, item definitions, put_items, item names), test_api_core_spawn.cpp
// (spawn, destroy, give_item, saves) and test_api_core_ui.cpp (the wheel, notify, hud_set, commands).
//
// In EMF these cases run through EMF's core state (its WorldTracker, a fake game world, a dispatcher). Here the
// production api_core.cpp (worlds, components, entities, ticks, session, template components, hook_program) and
// api_hooks.cpp (resolve, write_memory) are linked and the calls go through the slots fill_core() and fill_hooks() wire.
// What stands in for EMF's tracked worlds is a fake KilnApi that says which worlds run and which thread is on; what stands
// in for its fake game memory is byte buffers whose offsets come from the layout constants the fake KilnApi gives (the
// sigdb's "world.storage" and the like); what stands in for its dispatcher is core_after_step(), the call kiln-emf makes
// after a world's step. The Win32 calls api_hooks.cpp and api_core.cpp make (the memory query among them) are answered
// by conformance/host_pe/windows.h, as in test_api_patterns.cpp.
//
// Every case runs in a child process (fork_child.h): api_core.cpp reads its layout once per process and api_hooks.cpp
// reads the exe once per process, neither has a reset. A check in a child is CK(); the parent's assertions are that the
// child finished and that none of its checks failed.
//
// A case tagged [differs] asserts what kiln-emf does where that is not what EMF does; the tag's text names the row in
// docs/kiln/emf-parity.md.
// `conformance_test_api_core --test-case="*[differs*" --list-test-cases` lists them.
//
// ---------------------------------------------------------------------------------------------------------------------
// All 63 cases of EMF's tests/test_api.cpp, in file order: where each is re-seated, or why it is left out.
//  1 "WorldTracker returns the latest world of a kind until it goes stale"          left out: EMF's own tracker (its
//    stale-after-2-s rule); kiln-emf asks Kiln which world of a kind runs (KilnApi.world), no tracker of its own
//  2 "WorldTracker: a reader whose clock is a little behind ..."                      left out: the same
//  3 "api_table has version, size and every function filled in"                       core (the 15 slots of v1; the
//    version and size are api_table()'s, which abi_test.cpp checks, and api_table() pulls in every adapter)
//  4 "api: worlds, kind, tick and ECS time come from the tracked worlds"              core
//  5 "api: kind, tick and ECS time follow the start-up's world offsets (...)"         core (the offsets are sigdb
//    constants here)
//  6 "api: local_player reads LocalPlayerData+4 ..."                                  core
//  7 "api: for_each_entity visits the entity map; resolve finds signatures by name"   core
//  8 "api: log prefixes the mod name; run_on_world posts to the dispatcher"           core
//  9 "api functions are safe without a core state"                                    left out: kiln-emf has no core
//    state that can be missing; its table is static and the services it reads are checked per call
// 10 "api v2: hook_program queues a request in the program registry"                  core
// 11 "api v2: register_program queues a system program for future worlds"             events
// 12 "api v2: spawn and destroy refuse without resolved signatures or on a client world"   spawn
// 13 "api v2: on_save / on_load subscribe to the core's save events"                  spawn
// 14 "api v2: spawn and destroy only act on the world passed to the running callback" spawn
// 15 "api v2: destroy never removes a player ..."                                     spawn
// 16 "api v2: register_program is refused and logged once worlds have registered ..." events
// 17 "api v3: version 3 with the event functions filled in"                           events
// 18 "api v3: register_program_def queues a program with its event lists"             events
// 19 "api v3: emit_event and read_events outside a program call are refused ..."      events
// 20 "api v3: inside the program call emit_event sends declared events ..."           events
// 21 "api v3: events without a timestamp are not stamped; odd-sized events ..."       events
// 22 "api v4: version 4 with on_event"                                                events
// 23 "api v4: on_event subscribes through the relay, ..."                             events
// 24 "api v29: item_name and game_language through the game's text; nothing without it"  items
// 25 "api v5: version 5 with the item functions"                                      items
// 26 "api v5: list, find and describe items through the world's item registry"        items
// 27 "api sizes: item_info takes the v5 size ..."                                     items
// 28 "api v5: give_item drops a pickup at the player, ..."                            spawn
// 29 "api v5: spawn_ex passes extra component data inside a callback"                 spawn
// 30 "api v6: register_command adds a command that replies through command_reply"    ui
// 31 "api v7: get_template_component forwards to the game's function; ..."           core
// 32 "api v7: item_data gives the ItemInfo and its size; set_item_max_stack ..."      items
// 33 "api v7: set_item_max_stack writes an ItemInfo shared by both worlds once"       items
// 34 "api v7: write_memory writes game data the game keeps read-only, and refuses code"   core
// 35 "api v7: set_item_max_stack works inside the server world's own callback ..."    items
// 36 "api v7: get_template_component reports the game's own size for the component"   core
// 37 "api v8: version 8 with program_singleton and program_read_other"                events
// 38 "api v8: register_program_def takes singletons and other_read; ..."              events
// 39 "api v8: program_singleton and program_read_other inside the program; ..."        events
// 40 "api v8: an accessor that disagrees with getComponent is refused for good ..."   events
// 41 "api v8: a singleton the iterator gives differently from the world's ..."         events
// 42 "api v8: program_singleton and program_read_other outside a program call ..."     events
// 43 "api v8: put_items is in the table"                                              items
// 44 "api v8: put_items queues a request for the server world; ..."                   items
// 45 "api v8: a read where only one side has the component is inconclusive, ..."       events
// 46 "api v9: server_session counts the hosted sessions the core has seen set up"      core
// 47 "api v10: wheel_open validates, copies the entries and asks the overlay"          ui
// 48 "api v10: the wheel's choice reaches the mod after the next step ..."             ui
// 49 "api v10: notify formats the line and hands it to the overlay (and the log)"      ui
// 50 "api v11: put_items_ex and take_items validate the request ..."                  items
// 51 "api v11: flags: rarity only with EMF_ITEMS_RARITY, ..."                          items
// 52 "api sizes: wheel_open (v10) and put_items_ex / take_items (v11) ..."             ui (wheel) and items (put_items_ex)
// 53 "api: unconfirmed tick fields give 0 and are reported once per core ..."         core
// 54 "api: repeated put_items refusals are logged at most every 10 s"                 items
// 55 "api v12: hud_set keeps a line on screen by id; bad input is refused"             ui
// 56 "api v16: program_write_other gives the component through the game's writeOther ..."  events
// 57 "api v16: a v8-sized program definition has no other_write; ..."                 events
// 58 "api v16: a write with no accessor in its iterator slot is refused and says so"   events
// 59 "api v16: a component in both other_read and other_write is written through ..."  events
// 60 "api v16: the first write is checked through readOther; ..."                     events
// 61 "api v16: a job without a change set is refused before the game's writeOther runs"  events
// 62 "api v16: an inconclusive first check ... writes nothing, checks again"           events
// 63 "api: a refusal logged once is logged again in a later hosted session (a new world)"  events
// The header of each of the other four files says which of these it holds. Case 52 has two halves: its wheel_open part is
// in test_api_core_ui.cpp and its put_items_ex / take_items part in test_api_core_items.cpp (the same name in both).
// Left out, with the reasons in the files that name them: 1, 2, 9 (here), 33 and 35 (items), 61 and 63 (events).
//
// Re-seated here: 3, 4, 5, 6, 7, 8, 10, 31, 34, 36, 46, 53 (12 of the 63), and 4 cases of this file's own (marked in their
// names). Left out here: 1, 2, 9 (reasons above). In all five files: 56 of the 63 re-seated and 7 left out (52 is in two files, so the five hold 57 test cases of EMF's).
// ---------------------------------------------------------------------------------------------------------------------
#include <doctest.h>

#include <cstdarg>
#include <cstring>
#include <map>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

#include "emf/emf.hpp"
#include "emf_internal.h"
#include "game_functions/content.g.h"
#include "game_functions/world.g.h"
#include "services/game_functions_core.h"
#include "fork_child.h"

// what conformance/host_pe/windows.h and safetyhook.hpp read (this binary has no exe image of its own)
std::wstring kemf_test_exe_path;
uintptr_t kemf_test_image_base = 0;
size_t kemf_test_image_size = 0;
bool kemf_test_safetyhook_fails = false;
std::vector<std::pair<void*, void*>> kemf_test_safetyhook_made;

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
static Mod sample_mod;  // a loaded mod called "sample"
static std::vector<std::string> g_lines;
Mod* caller_mod(const void*) { return &mod; }
Mod* mod_of_address(const void*) { return &mod; }
Mod* find_mod(std::string_view id) { return id == "sample" ? &sample_mod : nullptr; }
void unsupported(const Mod*, const char* fn, const char* why) { g_lines.push_back(std::string(fn) + " unsupported: " + (why ? why : "")); }
void refuse(const Mod*, const char* fn, const char* why, bool) { g_lines.push_back(std::string(fn) + " refused: " + (why ? why : "")); }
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
// a line under a mod's own owner: "<mod id>: text"
void mod_log(const Mod* m, int, std::string_view text) { g_lines.push_back((m ? m->id : std::string("?")) + ": " + std::string(text)); }
static const void* change_after_read = nullptr;
bool seh_copy(void* dst, const void* src, size_t n) {
    if (!dst || !src) return false;
    std::memcpy(dst, src, n);
    if (src == change_after_read) {
        change_after_read = nullptr;
        kemf_test_pages[0].protect = PAGE_EXECUTE_READ;
    }
    return true;
}
bool seh_read_u8(uintptr_t a, uint8_t* out) { return seh_copy(out, reinterpret_cast<const void*>(a), 1); }
bool seh_read_u16(uintptr_t a, uint16_t* out) { return seh_copy(out, reinterpret_cast<const void*>(a), 2); }
bool seh_read_u32(uintptr_t a, uint32_t* out) { return seh_copy(out, reinterpret_cast<const void*>(a), 4); }
bool seh_read_u64(uintptr_t a, uint64_t* out) { return seh_copy(out, reinterpret_cast<const void*>(a), 8); }
bool seh_call(ThunkFn fn, void* ctx, unsigned long*, uintptr_t*) { return fn(ctx), true; }
bool guarded(Mod*, const char*, ThunkFn fn, void* ctx) { return fn(ctx), true; }
void account(Mod*, uint64_t) {}
uint64_t qpc_ns() { return 0; }
std::wstring to_wide(std::string_view s) { return std::wstring(s.begin(), s.end()); }
}  // namespace kemf
using namespace kemf;

namespace {

constexpr uint32_t kHashTransform = 0x1234abcdu;  // a component hash the fakes know
constexpr uint32_t kHashTemplate = 0x1a8b5909u;

// ----------------------------------------------------------------------------------------------- the fake game ---
// The layout constants the sigdb gives the adapter, and the fake worlds they describe. Offsets are from the world object;
// "world.storage" is where the storage starts, the others are from the storage.
struct Layout {
    int64_t storage = 0x40, kind = 0x08, clock = 0x10, clock_period = 0x18;
    // the entity map (a keen hash map in the storage) and the singleton map (the same type, in the registry)
    int64_t ent = 0x100, ent_cap = 0x108, ent_values = 0x118;
    int64_t s_cap = 0x208, s_bits = 0x210, s_keys = 0x220, s_val = 0x218;
    int64_t type_size = 0x40;
};
Layout g_layout;
std::map<std::string, uintptr_t> g_symbols;
bool g_has_server = true, g_has_client = false, g_on_thread = true;
uint32_t g_server_sessions = 0;
std::map<std::string, void*> g_singletons;

alignas(16) uint8_t g_server[0x1000];
alignas(16) uint8_t g_client[0x1000];
EmfWorld* ws() { return reinterpret_cast<EmfWorld*>(g_server); }
EmfWorld* wc() { return reinterpret_cast<EmfWorld*>(g_client); }

template <class T>
void put(uint8_t* world, int64_t off, T v) {
    std::memcpy(world + off, &v, sizeof v);
}

KilnResult KILN_CALL k_constant(KilnStr name, int64_t* out) {
    static const char* names[] = {"world.storage", "storage.kind", "storage.clock", "storage.clock_period", "world/storage.entities",
                                  "world/storage.entities.cap", "world/storage.entities.values", "world/registry.singletons.cap",
                                  "world/registry.singletons.bits", "world/registry.singletons.keys", "world/registry.singletons.values",
                                  "settings/type.size"};
    const int64_t vals[] = {g_layout.storage, g_layout.kind, g_layout.clock, g_layout.clock_period, g_layout.ent, g_layout.ent_cap,
                            g_layout.ent_values, g_layout.s_cap, g_layout.s_bits, g_layout.s_keys, g_layout.s_val, g_layout.type_size};
    const std::string n(name.ptr, name.len);
    for (size_t i = 0; i < sizeof vals / sizeof vals[0]; ++i)
        if (n == names[i]) {
            if (vals[i] < 0) return KILN_ERR_NOT_FOUND;  // "unconfirmed": the sigdb has no such constant
            *out = vals[i];
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL k_symbol(KilnStr name, uintptr_t* out) {
    const auto it = g_symbols.find(std::string(name.ptr, name.len));
    if (it == g_symbols.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
uintptr_t KILN_CALL k_world(uint32_t kind) {
    if (kind == KILN_WORLD_SERVER && g_has_server) return reinterpret_cast<uintptr_t>(g_server);
    if (kind == KILN_WORLD_CLIENT && g_has_client) return reinterpret_cast<uintptr_t>(g_client);
    return 0;
}
bool KILN_CALL k_on_world_thread(uint32_t) { return g_on_thread; }
uintptr_t KILN_CALL k_singleton(uintptr_t, KilnStr name) {
    const auto it = g_singletons.find(std::string(name.ptr, name.len));
    return it == g_singletons.end() ? 0 : reinterpret_cast<uintptr_t>(it->second);
}
KilnResult KILN_CALL k_session(KilnSessionInfo* out) {
    const uint32_t size = out->size;
    *out = {};
    out->size = size;
    out->sessions[KILN_WORLD_SERVER] = g_server_sessions;
    return KILN_OK;
}

// the server world's components through kiln.world; the client world's through the game's GetComponent (a symbol)
uint8_t g_transform[56] = {5};
const void* KILN_CALL w_component(KilnEntity e, uint32_t hash, uint32_t* size) {
    if (hash == kHashTransform && e == 42) {
        if (size) *size = 56;
        return g_transform;
    }
    if (size) *size = 0;
    return nullptr;
}
KilnWorldApi g_kworld{};
struct Slice {
    const void* ptr;
    uint64_t size;
};
void fake_get_component(Slice* out, uintptr_t, uint32_t hash, uint32_t entity) {
    *out = {};
    if (hash == kHashTransform && entity == 42) *out = {g_transform, 56};
}
KilnResult KILN_CALL c_state(KilnClientState* out) {
    out->local_player = 42;
    return KILN_OK;
}
KilnClientApi g_kclient{};

// kiln.types: the game's systems by name, and the hooks asked for
std::vector<std::string> g_systems{"player_state", "npc_think"};
struct HookReq {
    KilnOwner owner;
    uint32_t index;
    KilnSystemHookFn before, after;
    void* user;
};
std::vector<HookReq> g_hook_reqs;
int32_t KILN_CALL t_system_find(KilnStr name) {
    for (size_t i = 0; i < g_systems.size(); ++i)
        if (g_systems[i] == std::string(name.ptr, name.len)) return static_cast<int32_t>(i);
    return -1;
}
KilnResult KILN_CALL t_system_hook(KilnOwner owner, uint32_t index, KilnSystemHookFn before, KilnSystemHookFn after, void* user, KilnHandle* out) {
    g_hook_reqs.push_back({owner, index, before, after, user});
    *out = g_hook_reqs.size();
    return KILN_OK;
}
KilnTypesApi g_ktypes{};
bool g_types_on = true;
const void* KILN_CALL k_service(KilnStr name, uint32_t) {
    const std::string n(name.ptr, name.len);
    if (n == KILN_TYPES_SERVICE) return g_types_on ? &g_ktypes : nullptr;
    return nullptr;
}
KilnResult KILN_CALL k_build_info(KilnBuildInfo*) { return KILN_ERR_UNAVAILABLE; }

KilnApi g_kapi{};

// the game's reflection record of a keen type: its size at the "settings/type.size" offset
alignas(16) uint8_t g_type_record[0x100];
uintptr_t type_by_hash(uint32_t hash) { return hash == kHashTemplate ? reinterpret_cast<uintptr_t>(g_type_record) : 0; }
uint8_t g_tpl_data[32] = {9};
void* fake_get_template(uintptr_t, uint32_t hash, uint32_t entity) { return hash == kHashTemplate && entity == 42 ? g_tpl_data : nullptr; }

bool logged(const std::string& needle) {
    for (const auto& l : g_lines)
        if (l.find(needle) != std::string::npos) return true;
    return false;
}

// kiln.gate.functions: api_core.cpp calls world.getComponent, world.getTemplateComponent and content.typeByHash through
// the generated gf:: calls. The real multiplexer core over a fake env that resolves the names g_symbols holds; a case
// that puts a function there calls resolved() (what Kiln does after its sigdb is read: refresh_resolution), and each
// call's fake runs the function the case put under that name. Each case runs in its own child.
template <typename F>
F sym_fn(const char* name) {
    const auto it = g_symbols.find(name);
    return it == g_symbols.end() ? nullptr : reinterpret_cast<F>(it->second);
}
std::unique_ptr<kiln::gate::GameFunctionsCore> g_gf_core;
void bind_game_functions() {
    auto& core = g_gf_core;
    if (!core) {
        kiln::gate::GameFunctionsEnv env{};
        env.side = KILN_SIDE_SERVER;
        env.resolve_symbol = [](void*, std::string_view sym, uintptr_t* out) -> bool {
            const auto it = g_symbols.find(std::string(sym));
            if (it == g_symbols.end()) return false;
            *out = it->second;
            return true;
        };
        env.feature_on = [](void*, std::string_view) -> bool { return true; };
        env.on_thread = [](void*, uint32_t) -> bool { return true; };
        env.owner_alive = [](void*, KilnOwner) -> bool { return true; };
        core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    }
    kiln::gate::functions::bind(core->table());
}
std::vector<kiln::gate::functions::ScopedFake> fake_game_functions() {
    namespace gf = kiln::gate::functions;
    std::vector<gf::ScopedFake> v;
    v.push_back(gf::world::getComponent::set_fake([](void* out, void* w, uint32_t hash, uint32_t entity) -> void* {
        auto* f = sym_fn<void (*)(Slice*, uintptr_t, uint32_t, uint32_t)>("GetComponent");
        if (f) f(static_cast<Slice*>(out), reinterpret_cast<uintptr_t>(w), hash, entity);
        return out;
    }));
    v.push_back(gf::world::getTemplateComponent::set_fake([](void* w, uint32_t hash, uint32_t entity) -> void* {
        auto* f = sym_fn<void* (*)(uintptr_t, uint32_t, uint32_t)>("GetTemplateComponent");
        return f ? f(reinterpret_cast<uintptr_t>(w), hash, entity) : nullptr;
    }));
    v.push_back(gf::content::typeByHash::set_fake([](uint32_t hash) -> void* {
        auto* f = sym_fn<uintptr_t (*)(uint32_t)>("content/TypeByHash");
        return f ? reinterpret_cast<void*>(f(hash)) : nullptr;
    }));
    return v;
}

struct Fixture {
    EmfApi table{};
    std::vector<kiln::gate::functions::ScopedFake> fakes;  // the fake game functions, removed with the fixture
    static void resolved() { g_gf_core->refresh_resolution(); }  // after a case put game functions in g_symbols
    Fixture() {
        g_lines.clear();
        g_layout = {};
        g_symbols.clear();
        bind_game_functions();
        fakes = fake_game_functions();
        for (const auto& fk : fakes) REQUIRE(fk.ok());
        g_singletons.clear();
        g_has_server = true;
        g_has_client = false;
        g_on_thread = true;
        g_server_sessions = 0;
        g_hook_reqs.clear();
        g_types_on = true;
        std::memset(g_server, 0, sizeof g_server);
        std::memset(g_client, 0, sizeof g_client);
        g_kworld = {};
        g_kworld.header = {sizeof g_kworld, KILN_WORLD_VERSION};
        g_kworld.component = &w_component;
        S.world = &g_kworld;
        g_kclient = {};
        g_kclient.header = {sizeof g_kclient, KILN_CLIENT_VERSION};
        g_kclient.state = &c_state;
        S.client = &g_kclient;
        g_ktypes = {};
        g_ktypes.header = {sizeof g_ktypes, KILN_TYPES_VERSION};
        g_ktypes.system_find = &t_system_find;
        g_ktypes.system_hook = &t_system_hook;
        g_kapi = {};
        g_kapi.size = sizeof g_kapi;
        g_kapi.constant = &k_constant;
        g_kapi.symbol = &k_symbol;
        g_kapi.world = &k_world;
        g_kapi.on_world_thread = &k_on_world_thread;
        g_kapi.singleton = &k_singleton;
        g_kapi.session = &k_session;
        g_kapi.service = &k_service;
        g_kapi.build_info = &k_build_info;
        g_api = &g_kapi;
        mod.id = "emf_tests";
        mod.owner = 42;
        sample_mod.id = "sample";
        sample_mod.owner = 43;
        table.size = sizeof table;
        table.version = EMF_API_VERSION;
        fill_core(&table);
        fill_hooks(&table);
    }
    ~Fixture() { g_api = nullptr; }
    // a world's storage as the constants say: kind, tick, tick period
    static void plant_clock(uint8_t* world, uint8_t kind, uint32_t tick, int64_t period) {
        put<uint8_t>(world, g_layout.storage + g_layout.kind, kind);
        put<uint32_t>(world, g_layout.storage + g_layout.clock, tick);
        put<int64_t>(world, g_layout.storage + g_layout.clock_period, period);
    }
};

}  // namespace

TEST_CASE("api_table has version, size and every function filled in") {
    // The version and size are api_table()'s (tests/abi_test.cpp checks them), and api_table() fills every adapter of the
    // plugin; here the v1 slots the two linked adapters wire are checked.
    in_child("api_table", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        CK(kEmfApiVersion == EMF_API_VERSION);
        CK(api->log);
        CK(api->server_world);
        CK(api->client_world);
        CK(api->world_kind);
        CK(api->world_tick);
        CK(api->ecs_time_ns);
        CK(api->singleton);
        CK(api->local_player);
        CK(api->get_component);
        CK(api->for_each_entity);
        CK(api->on_tick);
        CK(api->run_on_world);
        CK(api->resolve);
        CK(api->hook);
    });
}

TEST_CASE("api: worlds, kind, tick and ECS time come from the tracked worlds") {
    in_child("worlds", [](ChildChecks& ck) {
        Fixture f;
        Fixture::plant_clock(g_server, 0, 600, 16666667);
        const EmfApi* api = &f.table;
        CK(api->server_world() == ws());
        CK(api->client_world() == nullptr);
        CK(api->world_kind(ws()) == EMF_WORLD_SERVER);
        CK(api->world_tick(ws()) == 600);
        CK(api->ecs_time_ns(ws()) == 600ll * 16666667ll);
    });
}

TEST_CASE("api: kind, tick and ECS time follow the start-up's world offsets (build 1283531: +0x1C00)") {
    // EMF finds the offsets at start-up and the world's own places hold other things on that build. kiln-emf reads the
    // offsets from the sigdb's layout constants: the same build's constants are shifted here, and the base's old places
    // hold other things.
    in_child("shifted offsets", [](ChildChecks& ck) {
        Fixture f;
        g_layout.storage = 0x40 + 0x1C00;
        std::memset(g_server, 0, sizeof g_server);
        // a bigger world object for the shifted storage
        static uint8_t big[0x2000];
        std::memset(big, 0, sizeof big);
        g_has_server = false;  // use the big world through the table: it is also the server world's "kind" by byte
        const auto world = reinterpret_cast<EmfWorld*>(big);
        put<uint8_t>(big, 0x40 + g_layout.kind, 2);  // the base's places hold other things now
        put<uint32_t>(big, 0x40 + g_layout.clock, 1);
        put<int64_t>(big, 0x40 + g_layout.clock_period, 1);
        Fixture::plant_clock(big, 0, 600, 16666667);
        CK(f.table.world_kind(world) == EMF_WORLD_SERVER);  // not a tracked world: the kind byte decides
        CK(f.table.world_tick(world) == 600);
        CK(f.table.ecs_time_ns(world) == 600ll * 16666667ll);
    });
}

TEST_CASE("api: local_player reads LocalPlayerData+4 from the client world; get_component passes size") {
    // kiln-emf asks kiln.client for the local player (no LocalPlayerData read of its own); the client world's components
    // come from the game's GetComponent on that world's thread.
    in_child("local_player", [](ChildChecks& ck) {
        Fixture f;
        g_has_client = true;
        g_symbols["GetComponent"] = reinterpret_cast<uintptr_t>(&fake_get_component);
        Fixture::resolved();
        Fixture::plant_clock(g_client, 2, 1, 1);
        static uint8_t lpd[8] = {0, 0, 0, 0, 42, 0, 0, 0};
        g_singletons["LocalPlayerData"] = lpd;
        const EmfApi* api = &f.table;
        CK(api->singleton(wc(), "LocalPlayerData") == lpd);
        CK(api->local_player() == 42);
        uint64_t size = 0;
        void* t = api->get_component(wc(), kHashTransform, 42, &size);
        CK(t == g_transform);
        CK(size == 56);
        CK(api->get_component(wc(), kHashTransform, 7, nullptr) == nullptr);
    });
}

TEST_CASE("api: get_component on the server world goes through kiln.world (this file's own case)") {
    in_child("get_component server", [](ChildChecks& ck) {
        Fixture f;
        uint64_t size = 0;
        CK(f.table.get_component(ws(), kHashTransform, 42, &size) == g_transform);
        CK(size == 56);
        CK(f.table.get_component(ws(), kHashTransform, 7, &size) == nullptr);
        CK(size == 0);
        CK(f.table.get_component(nullptr, kHashTransform, 42, &size) == nullptr);
    });
}

TEST_CASE("api: for_each_entity visits the entity map; resolve finds signatures by name") {
    in_child("for_each_entity", [](ChildChecks& ck) {
        Fixture f;
        g_symbols["SimStep"] = 0x140a1e2e0;
        // the entity map: 64 slots, slots 0 and 1 occupied by the entities 2 and 3
        static uint64_t bits[1];
        static uint32_t keys[64];
        bits[0] = 0b11;
        keys[0] = 2;
        keys[1] = 3;
        const int64_t reg = g_layout.s_cap - (g_layout.ent_cap - g_layout.ent);
        const int64_t map = g_layout.storage + g_layout.ent;
        put<uint64_t>(g_server, map + (g_layout.ent_cap - g_layout.ent), 64);
        put<uint64_t>(g_server, map + (g_layout.s_bits - reg), reinterpret_cast<uint64_t>(bits));
        put<uint64_t>(g_server, map + (g_layout.s_keys - reg), reinterpret_cast<uint64_t>(keys));
        const EmfApi* api = &f.table;
        std::vector<uint32_t> ids;
        api->for_each_entity(ws(), [](uint32_t id, void* u) { static_cast<std::vector<uint32_t>*>(u)->push_back(id); }, &ids);
        CK(ids.size() == 2);
        CK(api->resolve("SimStep") == reinterpret_cast<void*>(0x140a1e2e0));
        CK(api->resolve("GetComponent") == nullptr);  // no symbol for it on this fake build
        CK(api->resolve("Nope") == nullptr);
        // off the world's thread: refused and logged, nothing is visited
        g_on_thread = false;
        ids.clear();
        api->for_each_entity(ws(), [](uint32_t id, void* u) { static_cast<std::vector<uint32_t>*>(u)->push_back(id); }, &ids);
        CK(ids.empty());
        CK(logged("for_each_entity refused"));
    });
}

TEST_CASE("api: log prefixes the mod name; run_on_world posts to the dispatcher") {
    in_child("log", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        api->log("other", "hello %d", 7);  // a name that is no loaded mod: the line carries it as a prefix
        CK(g_lines.size() == 1);
        CK(g_lines[0] == "emf_tests: [other] hello 7");
        static int ran = 0;
        api->run_on_world(EMF_WORLD_SERVER, [](EmfWorld*, void*) { ++ran; }, nullptr);
        CK(ran == 0);  // not before the world's step
        core_after_step(ws(), EMF_WORLD_SERVER);
        CK(ran == 1);
        core_after_step(ws(), EMF_WORLD_SERVER);
        CK(ran == 1);  // once
    });
}

TEST_CASE("api: log of a loaded mod's name goes under that mod's own owner, without a prefix [differs] (log (1): kiln.log under [emf:<mod>])") {
    // EMF writes "[sample] hello 7" in its one log. kiln-emf writes the line under the mod's owner "emf:sample", so
    // kiln.log's own prefix names the mod and the text has none.
    in_child("log mod", [](ChildChecks& ck) {
        Fixture f;
        f.table.log("sample", "hello %d", 7);
        CK(g_lines.size() == 1);
        CK(g_lines[0] == "sample: hello 7");
    });
}

TEST_CASE("api: run_on_world with a world kind that does not exist is refused and logged, a callback runs on its kind's step only (this file's own case) [differs] (run_on_world (1): by design)") {
    // EMF queues a callback for any kind number (one for a kind that never steps stays queued); kiln-emf refuses a kind
    // above EMF_WORLD_CLIENT (api_core.cpp, api_run_on_world) and says so. EMF_WORLD_PREDICTION is accepted by both and
    // never runs (no prediction world steps through kiln-emf's table).
    in_child("run_on_world kinds", [](ChildChecks& ck) {
        Fixture f;
        static int server_ran = 0, client_ran = 0;
        f.table.run_on_world(7, [](EmfWorld*, void*) { ++server_ran; }, nullptr);
        CK(logged("run_on_world refused"));
        f.table.run_on_world(EMF_WORLD_CLIENT, [](EmfWorld*, void*) { ++client_ran; }, nullptr);
        core_after_step(ws(), EMF_WORLD_SERVER);
        CK(client_ran == 0);
        core_after_step(wc(), EMF_WORLD_CLIENT);
        CK(client_ran == 1);
        CK(server_ran == 0);
    });
}

TEST_CASE("api v2: hook_program queues a request in the program registry") {
    // EMF queues the request in its registry until the worlds' programs are registered. kiln-emf asks kiln.types for the
    // system by name at once and hooks it there; the registry's "reset" of EMF's case is a kiln.types without hooks.
    in_child("hook_program", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        CK(api->version >= 2);
        if (!api->hook_program) { CK(false); return; }
        static int before_calls = 0, after_calls = 0;
        CK(api->hook_program("player_state", [](void*, void*) { ++before_calls; }, [](void*, void*) { ++after_calls; }, nullptr));
        CK(g_hook_reqs.size() == 1);
        CK(g_hook_reqs[0].index == 0);
        CK(g_hook_reqs[0].owner == 7);  // kiln-emf's own owner: the hook is the plugin's, not the mod's
        g_hook_reqs[0].before(nullptr, g_hook_reqs[0].user);
        g_hook_reqs[0].after(nullptr, g_hook_reqs[0].user);
        CK(before_calls == 1 && after_calls == 1);
        CK(!api->hook_program("", [](void*, void*) {}, nullptr, nullptr));
        CK(!api->hook_program("player_state", nullptr, nullptr, nullptr));
        g_types_on = false;  // kiln.types without system hooks
        g_lines.clear();
        CK(!api->hook_program("player_state", [](void*, void*) {}, nullptr, nullptr));
        CK(logged("hook_program unsupported"));
    });
}

TEST_CASE("api v2: hook_program refuses a system the game does not have (this file's own case)") {
    in_child("hook_program unknown", [](ChildChecks& ck) {
        Fixture f;
        CK(!f.table.hook_program("no_such_system", [](void*, void*) {}, nullptr, nullptr));
        CK(logged("hook_program refused"));
        CK(g_hook_reqs.empty());
    });
}

// ---- v7: template components ----
TEST_CASE("api v7: get_template_component forwards to the game's function; null world or no signature gives null") {
    in_child("get_template_component", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        CK(api->version >= 7);
        CK(EMF_API_VERSION >= 7);
        if (!api->get_template_component) { CK(false); return; }
        // no function resolved on this fake build: null
        CK(api->get_template_component(ws(), kHashTemplate, 42, nullptr) == nullptr);
    });
    in_child("get_template_component resolved", [](ChildChecks& ck) {
        Fixture f;
        g_symbols["GetTemplateComponent"] = reinterpret_cast<uintptr_t>(&fake_get_template);
        Fixture::resolved();
        const EmfApi* api = &f.table;
        CK(api->get_template_component(ws(), kHashTemplate, 42, nullptr) == g_tpl_data);
        CK(api->get_template_component(ws(), kHashTemplate, 43, nullptr) == nullptr);
        CK(api->get_template_component(nullptr, kHashTemplate, 42, nullptr) == nullptr);
    });
}

TEST_CASE("api v7: get_template_component reports the game's own size for the component (0 when unknown)") {
    in_child("template size", [](ChildChecks& ck) {
        Fixture f;
        g_symbols["GetTemplateComponent"] = reinterpret_cast<uintptr_t>(&fake_get_template);
        Fixture::resolved();
        const EmfApi* api = &f.table;
        uint64_t size = 99;
        // no reflection (the type lookup is not resolved): the size is unknown
        CK(api->get_template_component(ws(), kHashTemplate, 42, &size) == g_tpl_data);
        CK(size == 0);
    });
    in_child("template size known", [](ChildChecks& ck) {
        Fixture f;
        g_symbols["GetTemplateComponent"] = reinterpret_cast<uintptr_t>(&fake_get_template);
        static auto tbh = +[](uint32_t hash) { return type_by_hash(hash); };
        g_symbols["content/TypeByHash"] = reinterpret_cast<uintptr_t>(tbh);
        Fixture::resolved();
        const uint32_t reflected = 456;
        std::memcpy(g_type_record + g_layout.type_size, &reflected, 4);
        const EmfApi* api = &f.table;
        uint64_t size = 99;
        CK(api->get_template_component(ws(), kHashTemplate, 42, &size) == g_tpl_data);
        CK(size == 456);
        CK(api->get_template_component(ws(), kHashTemplate, 43, &size) == nullptr);
        CK(size == 0);
        CK(api->get_template_component(ws(), kHashTemplate, 42, nullptr) == g_tpl_data);  // size is optional
    });
}

// ---- v7: write_memory ----
TEST_CASE("api v7: write_memory writes game data the game keeps read-only, and refuses code") {
    in_child("write_memory", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        if (!api->write_memory) { CK(false); return; }
        // a committed private page the game keeps read-only; the host stand-in of VirtualQuery / VirtualProtect knows it
        static uint8_t page[0x1000];
        std::memset(page, 0, sizeof page);
        kemf_test_pages.push_back({reinterpret_cast<uintptr_t>(page), sizeof page, PAGE_READONLY});
        const float v = 6.0f;
        CK(api->write_memory(page + 8, &v, sizeof(v)));
        float back = 0;
        std::memcpy(&back, page + 8, 4);
        CK(back == 6.0f);
        CK(kemf_test_pages[0].protect == PAGE_READONLY);  // put back as it was
        kemf_test_pages[0].protect = PAGE_EXECUTE_READ;
        const float w = 7.0f;
        CK(!api->write_memory(page + 8, &w, sizeof(w)));
        std::memcpy(&back, page + 8, 4);
        CK(back == 6.0f);  // not written
        kemf_test_pages[0].protect = PAGE_READONLY;
        kemf::change_after_read = page + 8;
        CK(!api->write_memory(page + 8, &w, sizeof(w)));
        CK(kemf_test_pages[0].protect == PAGE_EXECUTE_READ && std::memcmp(page + 8, &v, sizeof v) == 0);
        CK(!api->write_memory(nullptr, &v, sizeof(v)));
        CK(!api->write_memory(page + 8, nullptr, sizeof(v)));
        CK(!api->write_memory(page + 8, &v, 0));
        CK(logged("write_memory refused"));
    });
}

// ---- v9: sessions ----
TEST_CASE("api v9: server_session counts the hosted sessions the core has seen set up") {
    in_child("server_session", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        CK(api->version >= 9);
        if (!api->server_session) { CK(false); return; }
        CK(api->server_session() == 0);
        g_server_sessions = 2;  // Kiln counts a server world each time one is set up
        CK(api->server_session() == 2);
    });
}

TEST_CASE("api: unconfirmed tick fields give 0 and are reported once per core (not once per process) [differs] (world_tick, ecs_time_ns (1): by design)") {
    // EMF: when the tick fields are not confirmed on the build, world_tick / ecs_time_ns give 0 and the core says so once
    // ("world_tick / ecs_time_ns give 0"). kiln-emf gives 0 as well (a layout constant of the sigdb is missing), but says
    // nothing about it: its one "layout:" line is written once per process, the first time any call needs the layout,
    // and does not name these two (api_core.cpp, load_layout / api_world_tick).
    in_child("unconfirmed ticks", [](ChildChecks& ck) {
        Fixture f;
        g_layout.clock = -1;  // the sigdb has no storage.clock for this build
        Fixture::plant_clock(g_server, 0, 600, 16666667);
        const EmfApi* api = &f.table;
        CK(api->world_tick(ws()) == 0);
        CK(api->ecs_time_ns(ws()) == 0);
        CK(api->world_tick(ws()) == 0);
        size_t said = 0, layout_lines = 0;
        for (const auto& l : g_lines) {
            said += l.find("world_tick / ecs_time_ns give 0") != std::string::npos;
            layout_lines += l.find("layout:") != std::string::npos;
        }
        CK(said == 0);  // EMF: 1
        CK(layout_lines == 1);
    });
}
