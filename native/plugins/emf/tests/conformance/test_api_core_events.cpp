// SPDX-License-Identifier: MIT
// EMF's main API file, the program and event cases, as conformance checks of kiln-emf (kiln#215).
//
// The cases and their names are EMF's (matenm and the EMF contributors, MIT; EMF 0.6.24 tests/test_api.cpp; the list of all
// its cases and where each went is in the header of test_api_core.cpp). There they run through EMF's core state, its
// program registry and a fake game world whose iterator the programs read. Here the production api_events.cpp is linked and
// the calls go through the slots fill_events() wires. What stands in for EMF's program registry is a fake kiln.world:
// events_on_ready() (the call that registers everything with the world) hands each program's descriptor to the fake, and a
// case runs a program by calling the `each` function the fake was given with an iterator it fills, as kiln.world does
// for each update. What stands in for EMF's fake game is the game's event emitter and event queue as kiln-emf reads
// them: functions found through KilnApi.symbol, queue offsets from KilnApi.constant, a queue in memory. The reflected size
// of an event type is a table in the file (type_size() is api_core.cpp's, not linked here).
//
// Holds these cases of EMF's test_api.cpp (names as in EMF), by their number in the list in test_api_core.cpp: 11, 16, 17,
// 18, 19, 20, 21, 22, 23, 37, 38, 39, 40, 41, 42, 45, 56, 57, 58, 59, 60, 62 (22 of the 63). Its own cases ("kiln-emf's
// relay: ...") are about which kiln.world programs read the events of on_event (kiln#364).
// Left out (2 of this area):
//  - 61 "api v16: a job without a change set is refused before the game's writeOther runs": the case is about the fields
//    of the game's job record that EMF's own writeOther call reads (storage at +0x30, change set at +0x1C0). kiln-emf
//    passes the program's context to kiln.world's write_other, which owns the change set (its own host tests).
//  - 63 "api: a refusal logged once is logged again in a later hosted session (a new world)": the keep-it-to-once rule
//    is util.cpp's refuse() (Win32, not linked here; the stub of this file records every call). Its key is the mod, the
//    function and the reason for the life of the process, so a later hosted session does not log it again. EMF logs it
//    again in a new world. This is deliberate (process-scoped log deduplication across ticks and rejoins; parity table, put_items
//    row): refuse(once) is never reset by a session.
//
// Every case runs in a child process (fork_child.h): api_events.cpp keeps its programs, events and the "worlds are set up"
// latch in module statics that have no reset. A check in a child is CK().
//
// A case tagged [differs] asserts what kiln-emf does where that is not what EMF does; the tag's text names the row in
// docs/kiln/emf-parity.md.
// `conformance_test_api_core_events --test-case="*[differs*" --list-test-cases` lists them.
// Where only the log wording differs, the case asserts Kiln's wording.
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
#include "game_functions/gameplay.g.h"
#include "services/kiln_types.h"
#include "services/game_functions_core.h"
#include "fork_child.h"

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
static std::map<uint32_t, uint32_t> g_type_sizes;  // fnv1a("keen::ecs::<name>") -> the game's reflected size
Mod* caller_mod(const void*) { return &mod; }
Mod* mod_of_address(const void*) { return &mod; }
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
bool seh_copy(void* dst, const void* src, size_t n) {
    if (!dst || !src) return false;
    std::memcpy(dst, src, n);
    return true;
}
bool seh_read_u16(uintptr_t a, uint16_t* out) { return seh_copy(out, reinterpret_cast<const void*>(a), 2); }
bool seh_read_u32(uintptr_t a, uint32_t* out) { return seh_copy(out, reinterpret_cast<const void*>(a), 4); }
bool seh_read_u64(uintptr_t a, uint64_t* out) { return seh_copy(out, reinterpret_cast<const void*>(a), 8); }
bool seh_call(ThunkFn fn, void* ctx, unsigned long*, uintptr_t*) { return fn(ctx), true; }
bool guarded(Mod*, const char*, ThunkFn fn, void* ctx) { return fn(ctx), true; }
void account(Mod*, uint64_t) {}
uint64_t qpc_ns() { return 0; }
uint32_t type_size(uint32_t h) {
    const auto it = g_type_sizes.find(h);
    return it == g_type_sizes.end() ? 0 : it->second;
}
void keep_adapter_mapped() {}
}  // namespace kemf
using namespace kemf;

namespace {

constexpr uint32_t kQueueShift = 8;  // 256-byte blocks
constexpr uint64_t kAccRead = 0xACC, kAccWrite = 0xACE;

// ------------------------------------------------------------------------------------------------- the fake game ---
struct Registered {
    KilnOwner owner;
    std::string name;
    uint32_t flags;
    KilnProgramEachFn each;
    void* user;
    bool client;
    std::vector<std::string> events_in, events_out, singletons, other_read, other_write;
};
std::vector<Registered> g_registered;
bool g_register_ok = true;

std::vector<std::string> names_of(const KilnNames& n) {
    std::vector<std::string> v;
    for (uint32_t i = 0; i < n.count; ++i) v.emplace_back(n.items[i].ptr, n.items[i].len);
    return v;
}
KilnResult add_registered(KilnOwner owner, bool client, const KilnProgramDesc* d, KilnHandle* out) {
    if (!g_register_ok) return KILN_ERR_UNAVAILABLE;
    g_registered.push_back({owner, std::string(d->name.ptr, d->name.len), d->flags, d->each, d->user, client, names_of(d->events_in),
                            names_of(d->events_out), names_of(d->singletons_read), names_of(d->other_read), names_of(d->other_write)});
    *out = g_registered.size();
    return KILN_OK;
}
KilnResult KILN_CALL w_register_program(KilnOwner owner, const KilnProgramDesc* d, KilnHandle* out) { return add_registered(owner, false, d, out); }
KilnResult KILN_CALL w_register_program_world(KilnOwner owner, uint32_t, const KilnProgramDesc* d, KilnHandle* out) {
    return add_registered(owner, true, d, out);
}
// the iterator: [0] ctx, then the singletons, the other reads, the other writes, the events in, the events out. As
// kiln.world: a program with the world-slots bit (KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X, Kiln-internal on 33.x) has no
// slots while no world has it (g_world_up), and that world's own type order while one does (g_events_reversed: its event
// types are not in name order).
bool g_world_up = false, g_events_reversed = false;
// kiln.world's capability word: KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X as on 33.24; 0 for an older kiln.world, which
// refuses the bit
uint32_t g_world_caps = KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X;
uint32_t KILN_CALL w_capabilities() { return g_world_caps; }
int32_t KILN_CALL w_program_slot(KilnHandle h, int32_t kind, KilnStr name) {
    if (h == 0 || h > g_registered.size()) return -1;
    const Registered& r = g_registered[h - 1];
    if ((r.flags & KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X) && !g_world_up) return -1;
    const std::vector<std::string>* lists[] = {&r.singletons, &r.other_read, &r.other_write, &r.events_in, &r.events_out};
    const int32_t kinds[] = {KILN_SLOT_SINGLETON, KILN_SLOT_OTHER_READ, KILN_SLOT_OTHER_WRITE, KILN_SLOT_EVENT_IN, KILN_SLOT_EVENT_OUT};
    int32_t base = 1;
    for (int i = 0; i < 5; ++i) {
        if (kinds[i] == kind)
            for (size_t k = 0; k < lists[i]->size(); ++k)
                if ((*lists[i])[k] == std::string(name.ptr, name.len))
                    return base + static_cast<int32_t>(kind == KILN_SLOT_EVENT_IN && g_events_reversed ? lists[i]->size() - 1 - k : k);
        base += static_cast<int32_t>(lists[i]->size());
    }
    return -1;
}

uint8_t g_transform[56] = {5};
uint8_t g_elsewhere[56] = {6};
struct {
    bool lie = false, hide = false;
    int reads = 0, writes = 0;
    uint64_t last_accessor = 99;
    uint32_t last_entity = 0;
    const void* last_ctx = nullptr;
} g_other;
const void* KILN_CALL w_read_other(KilnProgramCtx* ctx, uint64_t accessor, KilnEntity entity, uint32_t* size) {
    ++g_other.reads;
    g_other.last_ctx = ctx;
    g_other.last_accessor = accessor;
    g_other.last_entity = entity;
    if (size) *size = 0;
    if (accessor == kAccRead && entity == 42 && !g_other.hide) {
        if (size) *size = 56;
        return g_other.lie ? g_elsewhere : g_transform;
    }
    return nullptr;
}
void* KILN_CALL w_write_other(KilnProgramCtx* ctx, uint64_t accessor, KilnEntity entity, uint32_t* size) {
    ++g_other.writes;
    g_other.last_ctx = ctx;
    g_other.last_accessor = accessor;
    g_other.last_entity = entity;
    if (size) *size = 0;
    if (accessor == kAccWrite && entity == 42) {
        if (size) *size = 56;
        return g_transform;
    }
    return nullptr;
}
KilnWorldApi g_kworld{};

// the game's emitter: the buffer of the job in the events-out slot, a program id, a zeroed record, the program's time
alignas(8) uint8_t g_event[64];
struct {
    void* buffer = nullptr;
    uint32_t hash = 0, size = 0;
    uint16_t id = 0;
    int calls = 0;
} g_emit;
uint8_t g_job_buffer_obj[16];
void* fake_emit(void* buffer, uint32_t hash, uint32_t size, uint16_t id) {
    g_emit = {buffer, hash, size, id, g_emit.calls + 1};
    std::memset(g_event, 0, sizeof g_event);
    return g_event;
}
uint16_t fake_job_program_id(void*) { return 42; }
void* fake_job_buffer(void*) { return g_job_buffer_obj; }
int64_t* fake_program_time(void*, int64_t* out) { return *out = 1000, out; }

// an event queue as kiln.combat's walk reads it: first block index (u16) at +0, blocks base (u64) at +8, count (u32) at
// +0x10; each block starts with the index of the next (u16), the records follow after 8 bytes
struct Queue {
    alignas(8) uint8_t q[0x20]{};
    alignas(8) uint8_t blocks[2 << kQueueShift]{};
    void fill(uint32_t count, uint32_t stride, uint32_t first_value = 0) {
        const uint16_t first = 1;
        const uint64_t base = reinterpret_cast<uint64_t>(blocks);
        std::memcpy(q + 0, &first, 2);
        std::memcpy(q + 8, &base, 8);
        std::memcpy(q + 0x10, &count, 4);
        const uint32_t block_size = 1u << kQueueShift;
        uint32_t block = 0, off = 0;
        for (uint32_t i = 0; i < count; ++i) {
            if (off + stride > block_size - 8) {
                const uint16_t next = 2;
                std::memcpy(blocks + block * block_size, &next, 2);
                block = 1;
                off = 0;
            }
            const uint32_t v = first_value + i;
            if (stride >= 12) std::memcpy(blocks + block * block_size + 8 + off + 8, &v, 4);
            off += stride;
        }
    }
};

std::map<std::string, uintptr_t> g_symbols;
KilnResult KILN_CALL k_symbol(KilnStr name, uintptr_t* out) {
    const auto it = g_symbols.find(std::string(name.ptr, name.len));
    if (it == g_symbols.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
KilnResult KILN_CALL k_constant(KilnStr name, int64_t* out) {
    const std::string n(name.ptr, name.len);
    if (n == "combat/evq.first") *out = 0;
    else if (n == "combat/evq.blocks") *out = 8;
    else if (n == "combat/evq.count") *out = 0x10;
    else if (n == "combat/evq.next") *out = 0;
    else if (n == "combat/evq.block_shift") *out = kQueueShift;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
// kiln.types with the game's list of event types (the two base types in it, as in the game); no kiln.types while empty
std::vector<std::string> g_event_names;  // qualified
KilnTypesApi g_ktypes{};
const void* KILN_CALL k_service(KilnStr name, uint32_t) {
    if (g_event_names.empty() || std::string_view(name.ptr, name.len) != KILN_TYPES_SERVICE) return nullptr;
    g_ktypes = {};
    g_ktypes.header = {sizeof g_ktypes, KILN_TYPES_VERSION};
    g_ktypes.event_type_count = []() -> uint32_t { return static_cast<uint32_t>(g_event_names.size()); };
    g_ktypes.event_type_at = [](uint32_t i) -> const KilnType* { return reinterpret_cast<const KilnType*>(&g_event_names[i]); };
    g_ktypes.type_info = [](const KilnType* t, KilnTypeInfo* out) -> KilnResult {
        const auto& q = *reinterpret_cast<const std::string*>(t);
        out->qualified_name = {q.data(), q.size()};
        return KILN_OK;
    };
    return &g_ktypes;
}
KilnApi g_kapi{};

// kiln.gate.functions: api_events.cpp calls gameplay.emitEvent / jobProgramId / jobEventBuffer / programTime through the
// generated gf:: calls. The real multiplexer core over a fake env that resolves the names g_symbols holds (so
// is_resolved() answers as kiln.gate.functions would), with the fake game functions above installed as the calls' fakes.
void bind_game_functions() {
    static std::unique_ptr<kiln::gate::GameFunctionsCore> core;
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

bool logged(const std::string& needle) {
    for (const auto& l : g_lines)
        if (l.find(needle) != std::string::npos) return true;
    return false;
}

int g_dummy_ctx;  // the program context kiln.world hands each update: opaque to the mod
KilnProgramCtx* ctx_ptr() { return reinterpret_cast<KilnProgramCtx*>(&g_dummy_ctx); }

struct Fixture {
    EmfApi table{};
    std::vector<kiln::gate::functions::ScopedFake> fakes;  // the fake game functions, removed with the fixture
    Fixture() {
        g_lines.clear();
        g_registered.clear();
        g_register_ok = true;
        g_world_up = g_events_reversed = false;
        g_world_caps = KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X;
        g_other = {};
        g_emit = {};
        g_type_sizes.clear();
        g_event_names.clear();
        g_symbols.clear();
        g_symbols["gameplay/EmitEvent"] = reinterpret_cast<uintptr_t>(&fake_emit);
        g_symbols["gameplay/JobProgramId"] = reinterpret_cast<uintptr_t>(&fake_job_program_id);
        g_symbols["gameplay/JobEventBuffer"] = reinterpret_cast<uintptr_t>(&fake_job_buffer);
        g_symbols["gameplay/ProgramTime"] = reinterpret_cast<uintptr_t>(&fake_program_time);
        bind_game_functions();
        namespace gp = kiln::gate::functions::gameplay;
        fakes.push_back(gp::emitEvent::set_fake(
            [](void* b, uint32_t hash, uint32_t size, uint16_t id) -> void* { return fake_emit(b, hash, size, id); }));
        fakes.push_back(gp::jobProgramId::set_fake([](void* job) -> uint16_t { return fake_job_program_id(job); }));
        fakes.push_back(gp::jobEventBuffer::set_fake([](void* job) -> void* { return fake_job_buffer(job); }));
        fakes.push_back(gp::programTime::set_fake([](void* ctx, void* out) -> void* {
            return fake_program_time(ctx, static_cast<int64_t*>(out));
        }));
        for (const auto& f : fakes) REQUIRE(f.ok());
        g_kworld = {};
        g_kworld.header = {sizeof g_kworld, KILN_WORLD_VERSION};
        g_kworld.register_program = &w_register_program;
        g_kworld.register_program_world = &w_register_program_world;
        g_kworld.program_slot = &w_program_slot;
        g_kworld.capabilities = &w_capabilities;
        g_kworld.read_other = &w_read_other;
        g_kworld.write_other = &w_write_other;
        S.world = &g_kworld;
        g_kapi = {};
        g_kapi.size = sizeof g_kapi;
        g_kapi.symbol = &k_symbol;
        g_kapi.constant = &k_constant;
        g_kapi.service = &k_service;
        g_api = &g_kapi;
        g_side = KILN_SIDE_SERVER;
        mod.id = "emf_tests";
        mod.owner = 42;
        table.size = sizeof table;
        table.version = EMF_API_VERSION;
        fill_events(&table);
    }
    ~Fixture() {
        emf::api_ref() = nullptr;
        g_api = nullptr;
    }
    void sized(const char* event, uint32_t size) { g_type_sizes[fnv1a(std::string("keen::ecs::") + event)] = size; }
    // the world sets up its programs: everything asked for so far is handed to kiln.world
    void ready() {
        events_on_ready();
        g_world_up = true;
    }
    const Registered* program(const char* name) const {
        for (const Registered& r : g_registered)
            if (r.name == name) return &r;
        return nullptr;
    }
    // one update of the registered program: kiln.world calls `each` with its iterator
    void run(const char* name, std::vector<uint64_t> iter) const {
        const Registered* r = program(name);
        if (!r) return;
        iter[0] = reinterpret_cast<uint64_t>(ctx_ptr());
        r->each(ctx_ptr(), iter.data(), 0, r->user);
    }
    uint32_t handle(const char* name) const {
        for (size_t i = 0; i < g_registered.size(); ++i)
            if (g_registered[i].name == name) return static_cast<uint32_t>(i + 1);
        return 0;
    }
    int32_t slot(const char* program_name, int32_t kind, const char* component) const {
        return g_kworld.program_slot(handle(program_name), kind, kstr(component));
    }
};

void noop_program(void*, void*) {}

}  // namespace

TEST_CASE("api v2: register_program queues a system program for future worlds") {
    in_child("register_program", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        CK(api->register_program != nullptr);
        CK(api->register_program("mymod_tick", EMF_WORLD_SERVER, noop_program, nullptr));
        CK(!api->register_program("mymod_tick", EMF_WORLD_SERVER, noop_program, nullptr));  // duplicate
        CK(logged("register_program refused: the name is taken"));
        CK(!api->register_program("bad_kind", EMF_WORLD_PREDICTION, noop_program, nullptr));
        CK(!api->register_program("", EMF_WORLD_SERVER, noop_program, nullptr));
        CK(!api->register_program("no_fn", EMF_WORLD_SERVER, nullptr, nullptr));
        f.ready();
        CK(g_registered.size() == 1);  // the world got the one program
        CK(g_registered[0].name == "mymod_tick");
        CK((g_registered[0].flags & KILN_PROGRAM_SYSTEM) != 0);
        CK((g_registered[0].flags & KILN_PROGRAM_HOST_ONLY) != 0);  // EMF's kFlagNotPredicted
        CK(g_registered[0].owner == 42);  // the mod's own owner
    });
}

TEST_CASE("api v2: register_program is refused and logged once worlds have registered their programs") {
    in_child("register_program late", [](ChildChecks& ck) {
        Fixture f;
        f.ready();  // the worlds' programs are registered
        g_lines.clear();
        CK(!f.table.register_program("late_tick", EMF_WORLD_SERVER, noop_program, nullptr));
        CK(logged("register_program refused: the worlds are set up: call it from emf_mod_load"));
        CK(g_registered.empty());
    });
}

// ---- v3: programs with events ----
TEST_CASE("api v3: version 3 with the event functions filled in") {
    in_child("v3 table", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        CK(api->version >= 3);
        CK(api->register_program_def);
        CK(api->emit_event);
        CK(api->read_events);
    });
}

TEST_CASE("api v3: register_program_def queues a program with its event lists [differs] (register_program_def (2/16): by design)") {
    // EMF checks a program's event names when it takes the definition ("not valid" is no name: refused at the call).
    // kiln-emf passes the names to kiln.world and does not look at them at the call; kiln.world checks them when the
    // world registers its programs (kiln_world.h, register_program), so the call answers true here.
    in_child("register_program_def", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        const char* in[] = {"EntityDiedEvent", nullptr};
        const char* out[] = {"StartGuardingEvent", "StopGuardingEvent", nullptr};
        EmfProgramDef def{sizeof(EmfProgramDef), "guard", EMF_WORLD_SERVER, noop_program, nullptr, in, out, nullptr, nullptr, nullptr};
        CK(api->register_program_def(&def));
        EmfProgramDef no_events{sizeof(EmfProgramDef), "plain", EMF_WORLD_SERVER, noop_program, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr};
        CK(api->register_program_def(&no_events));
        const char* bad[] = {"not valid", nullptr};
        EmfProgramDef bad_def{sizeof(EmfProgramDef), "bad", EMF_WORLD_SERVER, noop_program, nullptr, bad, nullptr, nullptr, nullptr, nullptr};
        CK(api->register_program_def(&bad_def));  // EMF: false, "register_program_def('bad') refused"
        EmfProgramDef short_def = def;
        short_def.name = "short";
        short_def.size = 8;
        g_lines.clear();
        CK(!api->register_program_def(&short_def));
        CK(logged("register_program_def refused: bad definition"));
        CK(!api->register_program_def(nullptr));
        f.ready();
        const Registered* guard = f.program("guard");
        CK(guard != nullptr);
        if (guard) {
            CK(guard->events_in == std::vector<std::string>{"EntityDiedEvent"});
            CK(guard->events_out.size() == 2);
            CK(guard->events_out[0] == "StartGuardingEvent");
        }
        CK(f.program("plain") != nullptr && f.program("plain")->events_in.empty());
        CK(f.program("bad") != nullptr);  // kiln.world has the last word on the name
        CK(f.program("short") == nullptr);
    });
}

TEST_CASE("api v3: emit_event and read_events outside a program call are refused and logged") {
    in_child("outside program", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        int dummy = 0;
        CK(api->emit_event(&dummy, "StartGuardingEvent", 16) == nullptr);
        CK(logged("emit_event refused: called outside the program's own callback"));
        CK(api->read_events(&dummy, "HitEvent", 248, [](const void*, void*) {}, nullptr) == 0);
        CK(logged("read_events refused: called outside the program's own callback"));
        CK(api->emit_event(nullptr, nullptr, 0) == nullptr);
    });
}

namespace {
struct V3Results {
    void* sent = nullptr;
    void* wrong_size = nullptr;
    void* not_out = nullptr;
    uint32_t read = 0, read_wrong_size = 0;
    std::vector<uint32_t> values;
} g_v3;
void v3_program(void* ctx, void*) {
    const EmfApi* api = emf::api();
    g_v3.sent = api->emit_event(ctx, "C_Event", 32);
    g_v3.wrong_size = api->emit_event(ctx, "C_Event", 31);
    g_v3.not_out = api->emit_event(ctx, "A_Event", 24);
    g_v3.read = api->read_events(ctx, "A_Event", 24, [](const void* e, void*) {
        uint32_t v;
        std::memcpy(&v, static_cast<const uint8_t*>(e) + 8, 4);
        g_v3.values.push_back(v);
    }, nullptr);
    g_v3.read_wrong_size = api->read_events(ctx, "A_Event", 8, [](const void*, void*) {}, nullptr);
}
}  // namespace

TEST_CASE("api v3: inside the program call emit_event sends declared events and read_events reads them") {
    in_child("emit and read", [](ChildChecks& ck) {
        Fixture f;
        emf::api_ref() = &f.table;
        f.sized("A_Event", 24);
        f.sized("C_Event", 32);
        const EmfApi* api = &f.table;
        const char* in[] = {"A_Event", nullptr};
        const char* out[] = {"C_Event", nullptr};
        EmfProgramDef def{sizeof(EmfProgramDef), "v3prog", EMF_WORLD_SERVER, v3_program, nullptr, in, out, nullptr, nullptr, nullptr};
        CK(api->register_program_def(&def));
        f.ready();
        Queue queue;
        queue.fill(3, 24);
        // iterator: [0] ctx, [1] the event queue of A_Event, [2] the sender (the job) of C_Event
        const int32_t in_slot = f.slot("v3prog", KILN_SLOT_EVENT_IN, "A_Event"), out_slot = f.slot("v3prog", KILN_SLOT_EVENT_OUT, "C_Event");
        CK(in_slot == 1 && out_slot == 2);
        std::vector<uint64_t> iter(8, 0);
        iter[in_slot] = reinterpret_cast<uint64_t>(queue.q);
        iter[out_slot] = reinterpret_cast<uint64_t>(&g_job_buffer_obj);
        g_v3 = {};
        g_lines.clear();
        f.run("v3prog", iter);
        CK(g_v3.sent == g_event);
        CK(g_emit.calls == 1);  // the refused calls never reached the engine
        CK(g_emit.hash == fnv1a("keen::ecs::C_Event"));
        CK(g_emit.size == 32);
        CK(g_emit.id == 42);
        CK(g_emit.buffer == g_job_buffer_obj);
        int64_t stamp = 0;
        std::memcpy(&stamp, g_event, 8);
        CK(stamp == 1000);
        CK(g_v3.wrong_size == nullptr);
        CK(logged("C_Event: the mod's struct has 31 bytes, the game's event 32"));  // EMF: "the game's 'C_Event' is 32 bytes, the mod expects 31"
        CK(g_v3.not_out == nullptr);
        CK(logged("A_Event is not declared in events_out"));
        CK(g_v3.read == 3);
        CK((g_v3.values == std::vector<uint32_t>{0, 1, 2}));
        CK(g_v3.read_wrong_size == 0);
        CK(logged("read_events refused: size mismatch or an event size outside 1..2047"));
    });
}

namespace {
struct V3bResults {
    void* revived = nullptr;
    int64_t revived_first8 = -1;
    void* other = nullptr;
    int64_t other_first8 = -1;
    uint32_t odd_read = 99;
} g_v3b;
void v3b_program(void* ctx, void*) {
    const EmfApi* api = emf::api();
    g_v3b.revived = api->emit_event(ctx, "RevivedPlayerEvent", 8);
    if (g_v3b.revived) std::memcpy(&g_v3b.revived_first8, g_v3b.revived, 8);
    g_v3b.other = api->emit_event(ctx, "Revived_Event", 8);
    if (g_v3b.other) std::memcpy(&g_v3b.other_first8, g_v3b.other, 8);
    g_v3b.odd_read = api->read_events(ctx, "Odd_Event", 12, [](const void*, void*) {}, nullptr);
}
}  // namespace

TEST_CASE("api v3: events without a timestamp are not stamped; odd-sized events are not read [differs] (read_events (3): by design)") {
    // EMF asks the game's reflection whether an event type has a timestamp, and refuses read_events for an event whose
    // size is not a multiple of 8 (two events of 12 bytes are not read: 0). kiln-emf keeps a list of the seven known
    // event types that have no timestamp (api_events.cpp, has_timestamp) and stamps every other type, and it reads an
    // event of any size below 2048 (the queue walk takes the stride as it is). A type EMF would leave unstamped for
    // being no GameEvent but that is not in the list ("Revived_Event" here) gets the program's time in its first 8 bytes.
    in_child("timestamps", [](ChildChecks& ck) {
        Fixture f;
        emf::api_ref() = &f.table;
        f.sized("RevivedPlayerEvent", 8);
        f.sized("Revived_Event", 8);
        f.sized("Odd_Event", 12);
        const char* in[] = {"Odd_Event", nullptr};
        const char* out[] = {"RevivedPlayerEvent", "Revived_Event", nullptr};
        EmfProgramDef def{sizeof(EmfProgramDef), "v3b", EMF_WORLD_SERVER, v3b_program, nullptr, in, out, nullptr, nullptr, nullptr};
        CK(f.table.register_program_def(&def));
        f.ready();
        Queue queue;
        queue.fill(2, 12);
        std::vector<uint64_t> iter(8, 0);
        iter[f.slot("v3b", KILN_SLOT_EVENT_IN, "Odd_Event")] = reinterpret_cast<uint64_t>(queue.q);
        iter[f.slot("v3b", KILN_SLOT_EVENT_OUT, "RevivedPlayerEvent")] = reinterpret_cast<uint64_t>(&g_job_buffer_obj);
        iter[f.slot("v3b", KILN_SLOT_EVENT_OUT, "Revived_Event")] = reinterpret_cast<uint64_t>(&g_job_buffer_obj);
        g_v3b = {};
        f.run("v3b", iter);
        CK(g_v3b.revived == g_event);
        CK(g_v3b.revived_first8 == 0);   // a type in the list: not stamped
        CK(g_v3b.other == g_event);
        CK(g_v3b.other_first8 == 1000);  // EMF: 0 (this type has no timestamp there)
        CK(g_v3b.odd_read == 2);         // EMF: 0, refused
    });
}

namespace {
struct FaultResults {
    void* first = nullptr;
    void* second = nullptr;
} g_fault;
void fault_program(void* ctx, void*) {
    const EmfApi* api = emf::api();
    g_fault.first = api->emit_event(ctx, "C_Event", 32);
    g_fault.second = api->emit_event(ctx, "C_Event", 32);
}
}  // namespace

TEST_CASE("api v3: a fault in the game's event buffer switches emit_event off; the refusal names no fake exception code") {
    in_child("emit fault", [](ChildChecks& ck) {
        Fixture f;
        emf::api_ref() = &f.table;
        f.sized("C_Event", 32);
        const char* in[] = {nullptr};
        const char* out[] = {"C_Event", nullptr};
        EmfProgramDef def{sizeof(EmfProgramDef), "faultprog", EMF_WORLD_SERVER, fault_program, nullptr, in, out, nullptr, nullptr, nullptr};
        CK(f.table.register_program_def(&def));
        f.ready();
        std::vector<uint64_t> iter(8, 0);
        iter[f.slot("faultprog", KILN_SLOT_EVENT_OUT, "C_Event")] = reinterpret_cast<uint64_t>(&g_job_buffer_obj);
        g_fault = {};
        g_lines.clear();
        // The game's JobEventBuffer faults: the core catches it and the call's status is KILN_GF_ERR_FAULTED.
        const auto* gfa = kiln::gate::functions::bound();
        KilnHandle faulting = 0;
        CK(gfa && gfa->set_fake(kiln::gate::functions::gameplay::jobEventBuffer::kStableId,
                                +[](KilnCallFrame*, void*) -> KilnResult { return KILN_GF_ERR_FAULTED; }, nullptr,
                                &faulting) == KILN_OK);
        f.run("faultprog", iter);
        if (faulting) gfa->clear_fake(faulting);
        CK(g_fault.first == nullptr);
        CK(g_fault.second == nullptr);  // switched off: the second call does not reach the game
        CK(g_emit.calls == 0);
        CK(logged("faulted in gameplay.jobEventBuffer"));
        CK(logged("emit_event is switched off"));
        CK(!logged("0x000000c8"));
    });
}

// ---- v4: on_event ----
TEST_CASE("api v4: version 4 with on_event") {
    in_child("v4 table", [](ChildChecks& ck) {
        Fixture f;
        CK(f.table.version >= 4);
        CK(f.table.on_event);
    });
}

TEST_CASE("api v4: on_event subscribes through the relay, and is refused (logged) once the worlds are set up") {
    in_child("on_event", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        auto cb = [](EmfWorld*, const void*, uint32_t, void*) {};
        CK(api->on_event(EMF_WORLD_SERVER, "EntityDiedEvent", 16, cb, nullptr));
        g_lines.clear();
        CK(!api->on_event(EMF_WORLD_PREDICTION, "HitEvent", 248, cb, nullptr));
        CK(logged("on_event (prediction world) unsupported"));  // EMF: "on_event('HitEvent') refused"
        CK(!api->on_event(EMF_WORLD_SERVER, nullptr, 0, cb, nullptr));
        f.ready();
        // the relay without kiln.types (no list of the game's event types): one program per event type, with the type as
        // its one event in (the server world's, host only), as before kiln#364
        const Registered* relay = f.program("emf_ev_EntityDiedEvent");
        CK(relay != nullptr);
        if (relay) {
            CK(relay->events_in == std::vector<std::string>{"EntityDiedEvent"});
            CK(!relay->client);
            CK((relay->flags & KILN_PROGRAM_HOST_ONLY) != 0);
            CK(relay->owner == 7);  // kiln-emf's own owner, not a mod's
        }
        g_lines.clear();
        CK(!api->on_event(EMF_WORLD_SERVER, "PickupEvent", 48, cb, nullptr));
        CK(logged("on_event refused: the worlds are set up: call it from emf_mod_load"));
    });
}

// ---- kiln-emf's relay: which programs read the events (kiln#364) ----
namespace {
struct Got {
    uint32_t value, size;
};
std::map<std::string, std::vector<Got>> g_got;  // by the name given to on_event as the user pointer
void keep(EmfWorld*, const void* e, uint32_t size, void* user) {
    uint32_t v = 0;
    std::memcpy(&v, static_cast<const uint8_t*>(e) + 8, 4);
    g_got[static_cast<const char*>(user)].push_back({v, size});
}
bool ask(const EmfApi* api, uint8_t kind, const char* name, uint32_t size) {
    return api->on_event(kind, name, size, &keep, const_cast<char*>(name));
}
}  // namespace

TEST_CASE("kiln-emf's relay: one program reads every event type of the game's list, each from its own slot") {
    in_child("relay shared", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        g_event_names = {"keen::ecs::EntityDiedEvent", "keen::ecs::Event", "keen::ecs::GameEvent", "keen::ecs::HitEvent",
                         "keen::ecs::PickupEvent"};
        f.sized("EntityDiedEvent", 16);
        f.sized("HitEvent", 24);
        f.sized("PickupEvent", 48);
        CK(ask(api, EMF_WORLD_SERVER, "PickupEvent", 48));
        CK(ask(api, EMF_WORLD_SERVER, "HitEvent", 24));
        CK(ask(api, EMF_WORLD_SERVER, "EntityDiedEvent", 16));
        CK(ask(api, EMF_WORLD_SERVER, "HitEvent", 24));  // a second registration of the type: no second slot
        f.ready();
        CK(g_registered.size() == 1);
        const Registered* relay = f.program("emf_ev");
        CK(relay != nullptr);
        if (!relay) return;
        CK((relay->events_in == std::vector<std::string>{"EntityDiedEvent", "HitEvent", "PickupEvent"}));
        CK(!relay->client && relay->owner == 7);
        CK(relay->flags == (KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY | KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X));
        CK(events_relay_registered("HitEvent") && events_relay_registered("PickupEvent"));
        CK(!events_relay_registered("LoginEvent"));
        Queue died, hit, pickup;
        died.fill(1, 16, 100);
        hit.fill(2, 24, 200);
        pickup.fill(6, 48, 300);  // over two blocks
        f.run("emf_ev", {0, reinterpret_cast<uint64_t>(died.q), reinterpret_cast<uint64_t>(hit.q), reinterpret_cast<uint64_t>(pickup.q)});
        CK(g_got.empty());  // delivered after the step, not in it
        events_after_step(nullptr, EMF_WORLD_SERVER);
        CK(g_got["EntityDiedEvent"].size() == 1 && g_got["EntityDiedEvent"][0].value == 100 && g_got["EntityDiedEvent"][0].size == 16);
        CK(g_got["HitEvent"].size() == 4 && g_got["HitEvent"][3].value == 201 && g_got["HitEvent"][3].size == 24);
        CK(g_got["PickupEvent"].size() == 6 && g_got["PickupEvent"][5].value == 305 && g_got["PickupEvent"][5].size == 48);
    });
}

TEST_CASE("kiln-emf's relay: a name the game has no event for gets a program of its own, so the world refuses it alone") {
    in_child("relay unknown", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        g_event_names = {"keen::ecs::Event", "keen::ecs::GameEvent", "keen::ecs::HitEvent", "keen::ecs::LoginEvent"};
        for (const char* n : {"HitEvent", "LoginEvent", "NoSuchEvent", "GameEvent", "Event"}) CK(ask(api, EMF_WORLD_SERVER, n, 0));
        f.ready();
        CK(g_registered.size() == 4);
        const Registered* shared = f.program("emf_ev");
        CK((shared && shared->events_in == std::vector<std::string>{"HitEvent", "LoginEvent"}));
        // the base types are in the game's list and in no world's event map
        for (const char* n : {"NoSuchEvent", "GameEvent", "Event"}) {
            const Registered* own = f.program((std::string("emf_ev_") + n).c_str());
            CK(own && own->events_in == std::vector<std::string>{n});
        }
    });
}

TEST_CASE("kiln-emf's relay: more event types than one program can read go to a second one") {
    in_child("relay split", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        std::vector<std::string> names;
        for (int i = 0; i < 26; ++i) names.push_back(std::string("Event") + static_cast<char>('A' + i));
        for (const auto& n : names) g_event_names.push_back("keen::ecs::" + n);
        for (int i = 0; i < 24; ++i) CK(ask(api, EMF_WORLD_SERVER, names[i].c_str(), 0));
        // kiln-emf's own listeners are not counted against EMF's 24
        CK(events_add_internal(names[24].c_str(), 0, &keep, nullptr) && events_add_internal(names[25].c_str(), 0, &keep, nullptr));
        f.ready();
        CK(g_registered.size() == 2);
        const Registered *one = f.program("emf_ev"), *two = f.program("emf_ev_2");
        CK(one && one->events_in.size() == 24 && one->events_in.front() == "EventA");
        CK((two && two->events_in == std::vector<std::string>{"EventY", "EventZ"}));
        CK(events_relay_registered("EventZ"));
    });
}

TEST_CASE("kiln-emf's relay: 24 event types to a program, at 24, 25, 48 and 49 types") {
    // kiln-emf's own listeners have no cap of their own, so they can ask for more types than EMF's 24
    struct Want {
        int types;
        std::vector<size_t> sizes;  // emf_ev, emf_ev_2, ...
    };
    for (const Want& w : {Want{24, {24}}, Want{25, {24, 1}}, Want{48, {24, 24}}, Want{49, {24, 24, 1}}}) {
        in_child(("relay boundary " + std::to_string(w.types)).c_str(), [&w](ChildChecks& ck) {
            Fixture f;
            std::vector<std::string> names;
            for (int i = 0; i < w.types; ++i) names.push_back(format("Event%02d", i));
            for (const auto& n : names) g_event_names.push_back("keen::ecs::" + n);
            for (const auto& n : names) CK(events_add_internal(n.c_str(), 0, &keep, nullptr));
            f.ready();
            CK(g_registered.size() == w.sizes.size());
            size_t first = 0;
            for (size_t k = 0; k < w.sizes.size(); ++k) {
                const std::string pname = k == 0 ? "emf_ev" : "emf_ev_" + std::to_string(k + 1);
                const Registered* r = f.program(pname.c_str());
                CK(r != nullptr);
                if (!r) continue;
                // in name order, each type in exactly one program
                const std::vector<std::string> want(names.begin() + first, names.begin() + first + w.sizes[k]);
                CK(r->events_in == want);
                first += w.sizes[k];
            }
            CK(first == names.size());
            CK(!f.program(("emf_ev_" + std::to_string(w.sizes.size() + 1)).c_str()));  // no empty program after the last
            CK(events_relay_registered(names.back().c_str()));
        });
    }
}

TEST_CASE("kiln-emf's relay: its slots are each world's own, so a build that orders its event types differently loses none") {
    in_child("relay world order", [](ChildChecks& ck) {
        Fixture f;
        g_event_names = {"keen::ecs::HitEvent", "keen::ecs::PickupEvent"};
        for (const char* n : {"HitEvent", "PickupEvent"}) {
            f.sized(n, 24);
            CK(ask(&f.table, EMF_WORLD_SERVER, n, 0));
        }
        f.ready();
        CK(events_relay_registered("HitEvent") && events_relay_registered("PickupEvent"));
        Queue hit, pickup;
        hit.fill(1, 24, 200);
        pickup.fill(1, 24, 300);
        const uint64_t h = reinterpret_cast<uint64_t>(hit.q), p = reinterpret_cast<uint64_t>(pickup.q);
        g_events_reversed = true;  // the first world: PickupEvent before HitEvent
        for (int step = 0; step < 2; ++step) {
            f.run("emf_ev", {0, p, h});
            events_after_step(nullptr, EMF_WORLD_SERVER);
        }
        CK(g_got["HitEvent"].size() == 2 && g_got["HitEvent"][1].value == 200);
        CK(g_got["PickupEvent"].size() == 2 && g_got["PickupEvent"][1].value == 300);
        g_world_up = false;
        events_world_stopping();
        g_world_up = true;
        g_events_reversed = false;  // the next world, in name order
        f.run("emf_ev", {0, h, p});
        events_after_step(nullptr, EMF_WORLD_SERVER);
        CK(g_got["HitEvent"].size() == 3 && g_got["HitEvent"][2].value == 200);
        CK(g_got["PickupEvent"].size() == 3 && g_got["PickupEvent"][2].value == 300);
    });
}

TEST_CASE("kiln-emf's relays on a host: a world's stop makes only that world's relay ask for its slots again") {
    in_child("relay hosted stops", [](ChildChecks& ck) {
        Fixture f;
        g_side = KILN_SIDE_CLIENT;  // a host: the server world and a client world in one process
        g_event_names = {"keen::ecs::HitEvent", "keen::ecs::PickupEvent"};
        g_kworld.unbind_program_world = [](KilnHandle) -> KilnResult { return KILN_OK; };
        static KilnCapsApi caps{};
        caps.header.size = sizeof caps;
        caps.find = [](KilnStr, KilnCapRow* row) -> KilnResult { return row->state = KILN_CAP_AVAILABLE, KILN_OK; };
        static const auto with_types = g_kapi.service;
        g_kapi.service = [](KilnStr n, uint32_t v) -> const void* {
            return std::string_view(n.ptr, n.len) == KILN_CAPS_SERVICE ? &caps : with_types(n, v);
        };
        for (const char* n : {"HitEvent", "PickupEvent"}) {
            f.sized(n, 24);
            CK(ask(&f.table, EMF_WORLD_SERVER, n, 0));
        }
        CK(f.table.on_event(EMF_WORLD_CLIENT, "HitEvent", 0, &keep, const_cast<char*>("client HitEvent")));
        CK(f.table.on_event(EMF_WORLD_CLIENT, "PickupEvent", 0, &keep, const_cast<char*>("client PickupEvent")));
        f.ready();
        CK(f.program("emf_ev") && f.program("emf_evc"));
        Queue hit, pickup;
        hit.fill(1, 24, 200);
        pickup.fill(1, 24, 300);
        const uint64_t h = reinterpret_cast<uint64_t>(hit.q), p = reinterpret_cast<uint64_t>(pickup.q);
        auto step = [](const Fixture& fx, const char* relay, uint8_t kind, std::vector<uint64_t> iter) {
            fx.run(relay, std::move(iter));
            events_after_step(nullptr, kind);
        };
        // both worlds order PickupEvent before HitEvent
        g_events_reversed = true;
        step(f, "emf_ev", EMF_WORLD_SERVER, {0, p, h});
        step(f, "emf_evc", EMF_WORLD_CLIENT, {0, p, h});
        // the client world stops and the next one is in name order. kiln.world now answers name order for every program,
        // but the server world goes on in its own: its relay keeps the slots it asked for and must not ask again.
        events_world_stopping(EMF_WORLD_CLIENT);
        g_events_reversed = false;
        step(f, "emf_ev", EMF_WORLD_SERVER, {0, p, h});
        step(f, "emf_evc", EMF_WORLD_CLIENT, {0, h, p});
        // then the server world stops; the next one is in name order too
        events_world_stopping();
        step(f, "emf_ev", EMF_WORLD_SERVER, {0, h, p});
        auto all = [](const std::vector<Got>& got, size_t n, uint32_t value) {
            if (got.size() != n) return false;
            for (const Got& g : got)
                if (g.value != value) return false;
            return true;
        };
        CK(all(g_got["HitEvent"], 3, 200) && all(g_got["PickupEvent"], 3, 300));
        CK(all(g_got["client HitEvent"], 2, 200) && all(g_got["client PickupEvent"], 2, 300));
    });
}

TEST_CASE("kiln-emf's relay: one event type that cannot be read does not stop the others") {
    in_child("relay one bad type", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        g_event_names = {"keen::ecs::AEvent", "keen::ecs::BEvent", "keen::ecs::CEvent"};
        f.sized("BEvent", 24);
        f.sized("CEvent", 24);
        for (const char* n : {"AEvent", "BEvent", "CEvent"}) CK(ask(api, EMF_WORLD_SERVER, n, 0));  // nobody knows AEvent's size
        f.ready();
        Queue a, b, c;
        a.fill(1, 24, 1);
        b.fill(1, 24, 2);
        c.fill(1, 24, 3);
        const uint32_t broken = 200000;  // more records than a queue ever holds: the walk stops
        std::memcpy(b.q + 0x10, &broken, 4);
        for (int step = 0; step < 2; ++step) {
            f.run("emf_ev", {0, reinterpret_cast<uint64_t>(a.q), reinterpret_cast<uint64_t>(b.q), reinterpret_cast<uint64_t>(c.q)});
            events_after_step(nullptr, EMF_WORLD_SERVER);
        }
        CK(logged("event AEvent: its size is unknown"));
        CK(logged("event BEvent: reading its queue failed; delivery is switched off"));
        CK(!g_got.count("AEvent") && !g_got.count("BEvent"));
        CK(g_got["CEvent"].size() == 2 && g_got["CEvent"][1].value == 3);
    });
}

TEST_CASE("kiln-emf's relay: the client world has its own, and a refused relay is told to every mod that asked") {
    in_child("relay client", [](ChildChecks& ck) {
        Fixture f;
        g_side = KILN_SIDE_CLIENT;
        g_event_names = {"keen::ecs::HitEvent", "keen::ecs::PickupEvent"};
        g_kworld.unbind_program_world = [](KilnHandle) -> KilnResult { return KILN_OK; };
        static KilnCapsApi caps{};
        caps.header.size = sizeof caps;
        caps.find = [](KilnStr, KilnCapRow* row) -> KilnResult { return row->state = KILN_CAP_AVAILABLE, KILN_OK; };
        static const auto with_types = g_kapi.service;
        g_kapi.service = [](KilnStr n, uint32_t v) -> const void* {
            return std::string_view(n.ptr, n.len) == KILN_CAPS_SERVICE ? &caps : with_types(n, v);
        };
        const EmfApi* api = &f.table;
        for (const uint8_t kind : {uint8_t{EMF_WORLD_SERVER}, uint8_t{EMF_WORLD_CLIENT}})
            for (const char* n : {"HitEvent", "PickupEvent"}) CK(ask(api, kind, n, 0));
        CK(ask(api, EMF_WORLD_CLIENT, "NoSuchEvent", 0));
        f.ready();
        CK(g_registered.size() == 3);
        const Registered *server = f.program("emf_ev"), *client = f.program("emf_evc"), *own = f.program("emf_evc_NoSuchEvent");
        CK(server && !server->client && server->events_in.size() == 2);
        CK(client && client->client && client->events_in.size() == 2 &&
           client->flags == (KILN_PROGRAM_SYSTEM | KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X));
        CK(own && own->client);
    });
    in_child("relay refused", [](ChildChecks& ck) {
        Fixture f;
        g_event_names = {"keen::ecs::HitEvent", "keen::ecs::PickupEvent"};
        for (const char* n : {"HitEvent", "PickupEvent"}) CK(ask(&f.table, EMF_WORLD_SERVER, n, 0));
        g_register_ok = false;
        f.ready();
        CK(logged("on_event refused: kiln.world refused program emf_ev for HitEvent (kiln.log says why)"));
        CK(logged("on_event refused: kiln.world refused program emf_ev for PickupEvent (kiln.log says why)"));
        CK(!events_relay_registered("HitEvent"));
    });
}

// ---- v8: singletons and other-entity reads in mod programs ----
namespace {
struct V8Results {
    void* singleton = nullptr;
    void* undeclared_singleton = reinterpret_cast<void*>(1);
    void* transform = nullptr;
    void* wrong_size = reinterpret_cast<void*>(1);
    void* lacking = reinterpret_cast<void*>(1);
    void* undeclared = reinterpret_cast<void*>(1);
    void* again = nullptr;
} g_v8;
alignas(8) uint8_t g_v8_registry[0x40];
void v8_program(void* ctx, void*) {
    const EmfApi* api = emf::api();
    g_v8.singleton = api->program_singleton(ctx, "g38_items::ItemRegistry");
    g_v8.undeclared_singleton = api->program_singleton(ctx, "g38_daytime::Daytime");
    g_v8.transform = api->program_read_other(ctx, "CurrentTransform", 42, 56);
    g_v8.wrong_size = api->program_read_other(ctx, "CurrentTransform", 42, 55);
    g_v8.lacking = api->program_read_other(ctx, "CurrentTransform", 7, 56);
    g_v8.undeclared = api->program_read_other(ctx, "Health", 42, 0);
    g_v8.again = api->program_read_other(ctx, "CurrentTransform", 42, 0);
}
EmfProgramDef v8_def(const char* const* singletons, const char* const* other_read) {
    EmfProgramDef d{};
    d.size = sizeof(EmfProgramDef);
    d.name = "v8prog";
    d.world_kind = EMF_WORLD_SERVER;
    d.fn = v8_program;
    d.singletons = singletons;
    d.other_read = other_read;
    return d;
}
// registers v8prog and runs it once; the iterator has the registry, the read accessor and the other write accessor
void run_v8(Fixture& f, void* singleton = g_v8_registry) {
    static const char* singletons[] = {"g38_items::ItemRegistry", nullptr};
    static const char* other[] = {"CurrentTransform", nullptr};
    const EmfProgramDef def = v8_def(singletons, other);
    emf::api_ref() = &f.table;
    f.table.register_program_def(&def);
    f.ready();
    std::vector<uint64_t> iter(8, 0);
    iter[f.slot("v8prog", KILN_SLOT_SINGLETON, "g38_items::ItemRegistry")] = reinterpret_cast<uint64_t>(singleton);
    iter[f.slot("v8prog", KILN_SLOT_OTHER_READ, "CurrentTransform")] = kAccRead;
    g_v8 = {};
    f.run("v8prog", iter);
}
}  // namespace

TEST_CASE("api v8: version 8 with program_singleton and program_read_other") {
    in_child("v8 table", [](ChildChecks& ck) {
        Fixture f;
        CK(f.table.version >= 8);
        CK(f.table.program_singleton);
        CK(f.table.program_read_other);
    });
}

TEST_CASE("api v8: register_program_def takes singletons and other_read; a v3-sized definition still works [differs] (register_program_def (2/16): by design)") {
    // An unknown component name ("NoSuchComponent") is refused by EMF at the call. kiln-emf hands the names to kiln.world,
    // which checks them when the world registers its programs, so the call is accepted here.
    in_child("v8 def", [](ChildChecks& ck) {
        Fixture f;
        const char* singletons[] = {"g38_items::ItemRegistry", nullptr};
        const char* other[] = {"PlayerInput", "CurrentTransform", nullptr};
        const EmfProgramDef def = v8_def(singletons, other);
        CK(f.table.register_program_def(&def));
        // A mod built against v3 passes the smaller size; fields after events_out are not read.
        EmfProgramDef old = v8_def(reinterpret_cast<const char* const*>(1), reinterpret_cast<const char* const*>(1));
        old.name = "old";
        old.size = static_cast<uint32_t>(offsetof(EmfProgramDef, singletons));
        CK(f.table.register_program_def(&old));
        const char* unknown[] = {"NoSuchComponent", nullptr};
        EmfProgramDef bad = v8_def(nullptr, unknown);
        bad.name = "bad";
        CK(f.table.register_program_def(&bad));  // EMF: false, "register_program_def('bad') refused"
        f.ready();
        const Registered* r = f.program("v8prog");
        CK(r != nullptr);
        if (r) {
            CK(r->singletons == std::vector<std::string>{"g38_items::ItemRegistry"});
            CK((r->other_read == std::vector<std::string>{"PlayerInput", "CurrentTransform"}));
            // as in EMF, a mod's names need not follow the game's type order: each call asks for its slot in this world
            CK((r->flags & KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X) != 0);
        }
        CK(f.program("old") != nullptr && f.program("old")->singletons.empty() && f.program("old")->other_read.empty());
    });
}

TEST_CASE("kiln-emf on an older kiln.world (no world-slots capability): its programs keep name order and still run") {
    in_child("older world", [](ChildChecks& ck) {
        Fixture f;
        g_world_caps = 0;  // an older kiln.world (33.23): it would refuse the world-slots bit as an unsupported flag
        g_event_names = {"keen::ecs::HitEvent", "keen::ecs::PickupEvent"};
        for (const char* n : {"HitEvent", "PickupEvent"}) {
            f.sized(n, 24);
            CK(ask(&f.table, EMF_WORLD_SERVER, n, 0));
        }
        const char* singletons[] = {"g38_items::ItemRegistry", nullptr};
        const char* other[] = {"PlayerInput", "CurrentTransform", nullptr};
        const EmfProgramDef def = v8_def(singletons, other);
        CK(f.table.register_program_def(&def));
        f.ready();
        const Registered *relay = f.program("emf_ev"), *mod = f.program("v8prog");
        CK(relay && relay->flags == (KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY));
        CK(mod && mod->flags == (KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY));
        CK(events_relay_registered("HitEvent") && events_relay_registered("PickupEvent"));
        Queue hit, pickup;
        hit.fill(1, 24, 200);
        pickup.fill(1, 24, 300);
        f.run("emf_ev", {0, reinterpret_cast<uint64_t>(hit.q), reinterpret_cast<uint64_t>(pickup.q)});
        events_after_step(nullptr, EMF_WORLD_SERVER);
        CK(g_got["HitEvent"].size() == 1 && g_got["HitEvent"][0].value == 200);
        CK(g_got["PickupEvent"].size() == 1 && g_got["PickupEvent"][0].value == 300);
    });
}

TEST_CASE("api v8: program_singleton and program_read_other inside the program; checked once against getComponent [differs] (program_singleton, program_read_other (8): by design)") {
    // EMF cross-checks the other-read accessor of the iterator against getComponent once per world before it trusts it.
    // kiln-emf has no such check: the accessor kiln.world's iterator slot holds goes to kiln.world's read_other as it is
    // (the slot layout is kiln.world's own, see kiln_world.h), so the first call is answered without a "match" check. The
    // size and declaration checks are the same.
    in_child("v8 inside", [](ChildChecks& ck) {
        Fixture f;
        run_v8(f);
        CK(g_v8.singleton == g_v8_registry);
        CK(g_v8.undeclared_singleton == nullptr);
        CK(logged("program_singleton refused: not declared in EmfProgramDef.singletons"));
        CK(g_v8.transform == g_transform);
        CK(g_other.last_ctx == ctx_ptr());  // kiln.world gets the program's context
        CK(g_v8.wrong_size == nullptr);
        CK(logged("CurrentTransform: the mod expects 55 bytes, the game has 56"));  // EMF: "the game's 'CurrentTransform' is 56 bytes, the mod expects 55"
        CK(g_v8.lacking == nullptr);  // entity 7 has no CurrentTransform
        CK(g_v8.undeclared == nullptr);
        CK(logged("program_read_other refused: not declared in EmfProgramDef.other_read"));
        CK(g_v8.again == g_transform);
    });
}

TEST_CASE("api v8: an accessor that disagrees with getComponent is refused for good in that world [differs] (program_read_other (8): by design)") {
    // There is no getComponent cross-check in kiln-emf (see the case above): an accessor that points somewhere else than
    // getComponent would is read as it is, and the mod gets that pointer (EMF: null, and the accessor is refused for good).
    in_child("v8 lie", [](ChildChecks& ck) {
        Fixture f;
        g_other.lie = true;
        run_v8(f);
        CK(g_v8.transform == g_elsewhere);  // EMF: nullptr
        CK(g_v8.again == g_elsewhere);
        CK(!logged("does not match getComponent"));
    });
}

TEST_CASE("api v8: a singleton the iterator gives differently from the world's singleton map is refused [differs] (program_singleton (8): by design)") {
    // Same: the singleton slot of the iterator is passed on without a look at the world's singleton map.
    in_child("v8 singleton lie", [](ChildChecks& ck) {
        Fixture f;
        run_v8(f, g_elsewhere);
        CK(g_v8.singleton == g_elsewhere);  // EMF: nullptr, "does not match the world's singleton"
        CK(!logged("does not match the world's singleton"));
    });
}

TEST_CASE("api v8: program_singleton and program_read_other outside a program call are refused") {
    in_child("v8 outside", [](ChildChecks& ck) {
        Fixture f;
        int dummy = 0;
        CK(f.table.program_singleton(&dummy, "g38_items::ItemRegistry") == nullptr);
        CK(f.table.program_read_other(&dummy, "CurrentTransform", 42, 56) == nullptr);
        CK(logged("program_read_other refused: called outside the program's own callback"));
        CK(f.table.program_read_other(nullptr, nullptr, 0, 0) == nullptr);
    });
}

TEST_CASE("api v8: a read where only one side has the component is inconclusive, not a mismatch") {
    // There is no mismatch to find here (no cross-check, see above). What a mod sees is what EMF's mod sees: nothing for
    // an entity created this tick, then the component the next tick, and no complaint in between.
    in_child("v8 hide", [](ChildChecks& ck) {
        Fixture f;
        g_other.hide = true;
        run_v8(f);
        CK(g_v8.transform == nullptr);
        CK(!logged("does not match getComponent"));
        g_other.hide = false;  // next tick both agree
        std::vector<uint64_t> iter(8, 0);
        iter[f.slot("v8prog", KILN_SLOT_OTHER_READ, "CurrentTransform")] = kAccRead;
        iter[f.slot("v8prog", KILN_SLOT_SINGLETON, "g38_items::ItemRegistry")] = reinterpret_cast<uint64_t>(g_v8_registry);
        g_v8 = {};
        f.run("v8prog", iter);
        CK(g_v8.transform == g_transform);
    });
}

// ---- v16: other-entity writes that reach the players and the save ----
namespace {
struct {
    void* written = nullptr;
    void* wrong_size = reinterpret_cast<void*>(1);
    void* lacking = reinterpret_cast<void*>(1);
    void* undeclared = reinterpret_cast<void*>(1);
    void* read_only = reinterpret_cast<void*>(1);
} g_v16;
void v16_program(void* ctx, void*) {
    const EmfApi* api = emf::api();
    g_v16.written = api->program_write_other(ctx, "CurrentTransform", 42, 56);
    g_v16.wrong_size = api->program_write_other(ctx, "CurrentTransform", 42, 55);
    g_v16.lacking = api->program_write_other(ctx, "CurrentTransform", 7, 56);
    g_v16.undeclared = api->program_write_other(ctx, "Health", 42, 0);
    g_v16.read_only = api->program_write_other(ctx, "Velocity", 42, 0);  // declared for reading only
}
void* g_both_written = reinterpret_cast<void*>(1);
void v16_both_program(void* ctx, void*) { g_both_written = emf::api()->program_write_other(ctx, "CurrentTransform", 42, 56); }
struct Inc {
    void* no_read = reinterpret_cast<void*>(1);
    void* no_component = reinterpret_cast<void*>(1);
    void* agreed = nullptr;
} g_inc;
void v16_inconclusive_program(void* ctx, void*) {
    const EmfApi* api = emf::api();
    g_inc.no_read = api->program_write_other(ctx, "CurrentTransform", 7, 56);
    g_inc.no_component = api->program_write_other(ctx, "CurrentTransform", 43, 56);
    g_inc.agreed = api->program_write_other(ctx, "CurrentTransform", 42, 56);
}
// registers a v16 program that reads `other_read` and writes `other_write`, and runs it once with the write accessor in
// the slot of "CurrentTransform" (the read accessor in its read slot) unless `write_accessor` says otherwise
void run_v16(Fixture& f, const char* name, EmfProgramCallback fn, const char* const* other_read, const char* const* other_write,
             uint64_t write_accessor = kAccWrite) {
    EmfProgramDef def{};
    def.size = sizeof def;
    def.name = name;
    def.world_kind = EMF_WORLD_SERVER;
    def.fn = fn;
    def.other_read = other_read;
    def.other_write = other_write;
    emf::api_ref() = &f.table;
    f.table.register_program_def(&def);
    f.ready();
    std::vector<uint64_t> iter(8, 0);
    if (other_read) iter[f.slot(name, KILN_SLOT_OTHER_READ, other_read[0])] = kAccRead;
    iter[f.slot(name, KILN_SLOT_OTHER_WRITE, other_write[0])] = write_accessor;
    f.run(name, iter);
}
}  // namespace

TEST_CASE("api v16: program_write_other gives the component through the game's writeOther (marked for players and save)") {
    in_child("v16 write", [](ChildChecks& ck) {
        Fixture f;
        CK(f.table.version >= 16u);
        static const char* other_read[] = {"Velocity", nullptr};
        static const char* other_write[] = {"CurrentTransform", nullptr};
        g_v16 = {};
        run_v16(f, "v16prog", v16_program, other_read, other_write);
        CK(g_v16.written == g_transform);
        CK(g_other.writes >= 1);
        CK(g_other.last_ctx == ctx_ptr());  // kiln.world's write_other gets the program's context and marks the change
        CK(g_v16.wrong_size == nullptr);
        CK(logged("program_write_other refused: component size mismatch"));  // EMF: "the game's 'CurrentTransform' is 56 bytes, the mod expects 55"
        CK(g_v16.lacking == nullptr);
        CK(g_v16.undeclared == nullptr);
        CK(logged("program_write_other refused: not declared in EmfProgramDef.other_write"));
        CK(g_v16.read_only == nullptr);
        // the version check of the SDK header
        emf::api_ref() = &f.table;
        CK(emf::has_v16());
        EmfApi old = f.table;
        old.size = static_cast<uint32_t>(offsetof(EmfApi, program_write_other));
        emf::api_ref() = &old;
        CK(!emf::has_v16());
    });
}

TEST_CASE("api v16: a v8-sized program definition has no other_write; writes outside a program are refused") {
    in_child("v16 v8 size", [](ChildChecks& ck) {
        Fixture f;
        static const char* other[] = {"CurrentTransform", nullptr};
        EmfProgramDef def{};
        def.size = static_cast<uint32_t>(offsetof(EmfProgramDef, other_write));
        def.name = "v8sized";
        def.world_kind = EMF_WORLD_SERVER;
        def.fn = v16_program;
        def.other_read = other;
        def.other_write = reinterpret_cast<const char* const*>(1);  // not read: beyond the definition's size
        CK(f.table.register_program_def(&def));
        f.ready();
        CK(f.program("v8sized") != nullptr && f.program("v8sized")->other_write.empty());
        int dummy = 0;
        CK(f.table.program_write_other(&dummy, "CurrentTransform", 42, 56) == nullptr);
        CK(f.table.program_write_other(nullptr, nullptr, 0, 0) == nullptr);
    });
}

TEST_CASE("api v16: a write with no accessor in its iterator slot is refused and says so [differs] (program_write_other (16): by design)") {
    // EMF looks at the slot and does not call the game's writeOther without an accessor ("has no write accessor in slot 2").
    // kiln-emf passes whatever the slot holds to kiln.world's write_other (here the accessor 0, which the fake answers with
    // nothing), so the mod gets null as well but the call is made and no such line is logged.
    in_child("v16 no accessor", [](ChildChecks& ck) {
        Fixture f;
        static const char* other_read[] = {"Velocity", nullptr};
        static const char* other_write[] = {"CurrentTransform", nullptr};
        g_v16 = {};
        run_v16(f, "v16empty", v16_program, other_read, other_write, 0);
        CK(g_v16.written == nullptr);
        CK(g_other.writes > 0);  // EMF: 0 calls
        CK(!logged("has no write accessor"));
    });
}

TEST_CASE("api v16: a component in both other_read and other_write is written through its write accessor") {
    in_child("v16 both", [](ChildChecks& ck) {
        Fixture f;
        static const char* both[] = {"CurrentTransform", nullptr};
        g_both_written = reinterpret_cast<void*>(1);
        run_v16(f, "v16both", v16_both_program, both, both);
        CK(g_both_written == g_transform);
        CK(g_other.last_accessor == kAccWrite);  // the write slot, not the read slot
        CK(f.slot("v16both", KILN_SLOT_OTHER_READ, "CurrentTransform") != f.slot("v16both", KILN_SLOT_OTHER_WRITE, "CurrentTransform"));
    });
}

TEST_CASE("api v16: the first write is checked through readOther; an accessor that disagrees is never written through [differs] (program_write_other (16): by design)") {
    // No readOther check before the first write: kiln.world's write_other is asked straight away. Where EMF finds the
    // write accessor disagreeing with getComponent (here "lie") it writes nothing; kiln-emf has nothing to disagree with.
    in_child("v16 lie", [](ChildChecks& ck) {
        Fixture f;
        g_other.lie = true;
        static const char* other_read[] = {"Velocity", nullptr};
        static const char* other_write[] = {"CurrentTransform", nullptr};
        g_v16 = {};
        run_v16(f, "v16lie", v16_program, other_read, other_write);
        CK(g_v16.written == g_transform);  // EMF: nullptr
        CK(g_other.reads == 0);            // EMF: at least 1 (the check)
        CK(g_other.writes >= 1);           // EMF: 0
        CK(!logged("does not match getComponent"));
    });
}

TEST_CASE("api v16: an inconclusive first check (readOther or getComponent gives NULL) writes nothing, checks again [differs] (program_write_other (16): by design)") {
    // kiln.world's write_other answers null for an entity it does not have a component for (7 and 43 here); the writes of
    // an entity it has go through at once (42). EMF's "inconclusive check" lines are not written: there is no check.
    in_child("v16 inconclusive", [](ChildChecks& ck) {
        Fixture f;
        static const char* other_read[] = {"Velocity", nullptr};
        static const char* other_write[] = {"CurrentTransform", nullptr};
        g_inc = {};
        run_v16(f, "v16inconclusive", v16_inconclusive_program, other_read, other_write);
        CK(g_inc.no_read == nullptr);
        CK(g_inc.no_component == nullptr);
        CK(g_inc.agreed == g_transform);
        CK(g_other.writes == 3);  // all three went to kiln.world
        CK(!logged("inconclusive check"));
    });
}
