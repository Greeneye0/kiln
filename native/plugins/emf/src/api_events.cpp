// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: EMF packages as Gate sub-owners emf:<mod>; their writes through the services' owned members and binders, in-place component writes by diff, write_memory as raw entries; reads through Kiln's services)
// The EmfApi table, part 3: engine events (on_event, v4) and mod ECS programs (register_program / _def, v2-v16),
// both through kiln.world's program registration.
//  - on_event: one SYSTEM program per world kind ("emf_ev", a second one "emf_ev_2" past 24 event types) reads every
//    event type asked for and copies its queued events during the step; after the step (Post, tick thread) every
//    registration gets each copy. One program and not one per type (kiln#364): kiln.world holds 64 programs for all of
//    Kiln, and EMF's own mods took ten of them for their events. A name that is not in the game's
//    own list of event types keeps a program of its own ("emf_ev_<Event>"): the world refuses a whole program over one
//    unknown name, so a mod's wrong name costs nobody else their events (relay_plan). The programs are laid out by each
//    world's own type order (kiln.world's Kiln-internal KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X, kiln#376, where kiln.world
//    has KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X), so a game build that orders its event types differently from their
//    names loses no event: a relay asks for its slots in its first update of every world. The
//    record stride is the event type's reflected size (TypeByHash), checked against the mod's expected_size; the queue
//    walk is the one kiln.combat uses (constants combat/evq.*; EMF docs/engine_parts/re_events.md).
//  - programs: the mod's fn(program_context, user) runs inside kiln.world's SYSTEM program on a game worker thread;
//    program_singleton / program_read_other use kiln.world's iterator slots, asked for at each call (a mod's names need
//    not follow the world's type order either, as in EMF); emit_event uses the game's own emitter
//    on the job in the events-out slot (as kiln.gameplay does). kiln.world v2 resolves every events-in slot and
//    exposes tracked other-entity writes using the original program descriptor and its job tracker.
// Everything is registered in on_ready, after every emf_mod_load, before the server world sets up its programs.
//  - EMF_WORLD_CLIENT (since 0.2.0-dev.29, chapter 14): a game client's client world, through kiln.world's
//    register_program_world: the programs and that world's relay ("emf_evc", an unknown name's "emf_evc_<Event>"),
//    registered into every client world (host or joined); a relay's copies go to the mods after the client world's step,
//    on the main thread. Refused at the call, as before, where there is no client world (a dedicated server) or
//    world.programs.client is not available.
#include <intrin.h>

#include <map>
#include <set>

#include "emf_internal.h"
#include "game_functions/gameplay.g.h"
#include "services/kiln_caps.h"
#include "services/kiln_types.h"

namespace gf = kiln::gate::functions;

namespace kemf {

namespace {

// After on_ready nothing more can be registered (the world will finalize). Set under both registration locks and checked
// again under the lock each registration takes, so a registration racing the ready transition is either in the lists
// on_ready reads or refused, never lost between them.
std::atomic<bool> g_ready_done{false};

// ============================================================================================= on_event ======
struct EventReg {
    Mod* mod;
    uint32_t expected;
    EmfWorldEventCallback cb;
    void* user;
    std::atomic<bool> dead{false};
    bool size_ok = true;
    // kiln-emf's own gated listeners (on_hit, api_hits.cpp): false = nobody needs this step's copies; when every live
    // registration of a type says so, the relay skips the game's queue (no copy, no delivery)
    bool (*wanted)() = nullptr;
};
struct EventType {
    std::string name;
    bool relayed = false;    // a registered relay reads it
    int32_t slot = -1;       // its queue in its relay's iterator, in the world the relay runs in (Relay::slots_known)
    uint32_t stride = 0;     // 0 until the first update read the reflected size
    bool broken = false;     // size unknown / out of bounds / queue walk faulted
    std::vector<std::unique_ptr<EventReg>> regs;
    std::mutex mu;
    std::vector<uint8_t> buffer;  // copies of this step's events, stride bytes each
    uint64_t seen = 0;
};
std::mutex g_ev_mutex;
std::map<std::string, std::unique_ptr<EventType>> g_events;         // the server world's
std::map<std::string, std::unique_ptr<EventType>> g_client_events;  // the client world's (since 0.2.0-dev.29)
std::map<std::string, std::unique_ptr<EventType>>& events_of(uint8_t kind) {  // g_ev_mutex held
    return kind == EMF_WORLD_CLIENT ? g_client_events : g_events;
}

// Whether Kiln can run an EMF program in the client world here: a game client whose kiln.world has the client-world
// members and reports world.programs.client available (its inputs resolved). Else *why says what is missing.
bool client_world_programs(std::string* why) {
    if (g_side != KILN_SIDE_CLIENT) return *why = "a dedicated server has no client world", false;
    if (!S.world || S.world->header.size < offsetof(KilnWorldApi, unbind_program_world) + sizeof(void*) ||
        !S.world->register_program_world || !S.world->unbind_program_world)
        return *why = "this kiln.world registers programs in the server world only (an older Kiln core)", false;
    const auto* caps = g_api->service ? static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1)) : nullptr;
    KilnCapRow row{};
    row.size = sizeof row;
    if (!caps || caps->find(kstr("world.programs.client"), &row) != KILN_OK || row.state != KILN_CAP_AVAILABLE)
        return *why = "capability world.programs.client is not available (kiln.log says why)", false;
    return true;
}

struct Queue {
    int64_t first = -1, blocks = -1, count = -1, next = -1, shift = -1;
    bool ok = false;
} Q;

int64_t cst(const char* n) {
    int64_t v = -1;
    return g_api->constant(kstr(n), &v) == KILN_OK ? v : -1;
}

// Copies the queue's records (stride bytes each) into out. False when the walk faulted or looked wrong.
bool walk_queue(uintptr_t q, uint32_t stride, std::vector<uint8_t>* out) {
    uint32_t n = 0;
    if (!seh_read_u32(q + static_cast<uintptr_t>(Q.count), &n)) return false;
    if (n == 0) return true;
    if (n > 100000) return false;
    const uint64_t block_size = 1ull << Q.shift;
    uint64_t base = 0;
    uint16_t idx = 0;
    if (!seh_read_u64(q + static_cast<uintptr_t>(Q.blocks), &base) || !seh_read_u16(q + static_cast<uintptr_t>(Q.first), &idx))
        return false;
    uintptr_t block = idx ? static_cast<uintptr_t>(base + (idx - 1) * block_size) : 0;
    uint64_t off = 0;
    const size_t at = out->size();
    out->resize(at + static_cast<size_t>(n) * stride);
    for (uint32_t i = 0; i < n; ++i) {
        if (off + stride > block_size - 8) {
            uint16_t nx = 0;
            if (!block || !seh_read_u16(block + static_cast<uintptr_t>(Q.next), &nx)) return false;
            block = nx ? static_cast<uintptr_t>(base + (nx - 1) * block_size) : 0;
            off = 0;
        }
        if (!block) return false;
        if (!seh_copy(out->data() + at + static_cast<size_t>(i) * stride, reinterpret_cast<const void*>(block + 8 + off), stride))
            return false;
        off += stride;
    }
    return true;
}

// Whether any live registration wants this step's copies (a mod's always does). The list is fixed once on_ready ran.
bool event_wanted(const EventType* t) {
    for (const auto& r : t->regs)
        if (!r->dead.load(std::memory_order_relaxed) && (!r->wanted || r->wanted())) return true;
    return false;
}

// One event type's queue of this step, copied. What goes wrong with one type (its size, its queue) switches off that
// type only: the others of the same relay go on.
void copy_events(EventType* t, const uint64_t* iter) {
    if (t->broken || t->slot < 0 || !event_wanted(t)) return;
    if (!t->stride) {
        const uint32_t real = type_size(fnv1a("keen::ecs::" + t->name));
        uint32_t expected = 0;
        for (const auto& r : t->regs)
            if (r->expected) expected = r->expected;
        if (!real && !expected) {
            logf(KILN_LOG_WARN, "event %s: its size is unknown (no reflection) and no mod gave one: not delivered", t->name.c_str());
            t->broken = true;
            return;
        }
        const uint32_t size = real ? real : expected;
        if (size == 0 || size >= 0x800) {
            logf(KILN_LOG_WARN, "event %s: %u bytes exceeds the supported event size, not delivered",
                 t->name.c_str(), size);
            t->broken = true;
            return;
        }
        for (auto& r : t->regs)
            if (r->expected && r->expected != size) {
                r->size_ok = false;
                mod_logf(r->mod, KILN_LOG_WARN,
                         "on_event(%s): the mod's struct has %u bytes, the game's event %u: not delivered to it (a game "
                         "update changed the layout?)",
                         t->name.c_str(), r->expected, size);
            }
        t->stride = size;
        logf(KILN_LOG_INFO, "event %s: %u bytes (%s), %zu registration(s)", t->name.c_str(), size,
             real ? "the game's reflection" : "the mod's struct size", t->regs.size());
    }
    const uintptr_t q = static_cast<uintptr_t>(iter[t->slot]);
    if (!q) return;
    std::lock_guard lock(t->mu);
    const size_t before = t->buffer.size();
    if (!walk_queue(q, t->stride, &t->buffer)) {
        t->buffer.resize(before);
        logf(KILN_LOG_ERROR, "event %s: reading its queue failed; delivery is switched off", t->name.c_str());
        t->broken = true;
    }
}

// A relay: one kiln.world program and the event types it reads (their EventType objects live as long as the plugin).
constexpr size_t kRelayEvents = 24;  // the engine's limit of events in and out for one program (kiln.world checks it)
struct Relay {
    std::string name;
    uint8_t kind = EMF_WORLD_SERVER;
    KilnHandle program = 0;
    std::vector<EventType*> types;
    std::atomic<bool> slots_known{false};  // its types' slots are the running world's; false again when that world stops
};
std::vector<std::unique_ptr<Relay>> g_relays;  // written once, in on_ready (g_ev_mutex)

void KILN_CALL relay_each(KilnProgramCtx*, uint64_t* iter, KilnEntity, void* user) {
    auto* relay = static_cast<Relay*>(user);
    if (!relay->slots_known.load(std::memory_order_acquire)) {
        bool known = true;
        for (EventType* t : relay->types) {
            t->slot = S.world->program_slot(relay->program, KILN_SLOT_EVENT_IN, kstr(t->name));
            known = known && t->slot >= 0;
        }
        relay->slots_known.store(known, std::memory_order_release);
    }
    for (EventType* t : relay->types) copy_events(t, iter);
}

// The world-slots bit (kiln_world_slots_internal.h; 1.0's KILN_PROGRAM_WORLD_SLOTS) where kiln.world says it knows it
// (KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X). An older kiln.world refuses the bit as an unsupported flag, which would cost
// every relay and every mod's program; without it they are in name order there, as before, and the slots asked for in
// the update are the same ones.
uint32_t world_slots_flag() {
    return S.world->capabilities && (S.world->capabilities() & KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X)
               ? uint32_t{KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X}
               : 0u;
}

// The short names of the game's own event types (keen::ecs::<name>), without the two base types every world leaves out
// of its event map. Empty without kiln.types.
std::set<std::string, std::less<>> game_event_names() {
    std::set<std::string, std::less<>> out;
    const auto* T = g_api->service ? static_cast<const KilnTypesApi*>(g_api->service(kstr(KILN_TYPES_SERVICE), 1)) : nullptr;
    if (!T || T->header.size < offsetof(KilnTypesApi, event_type_at) + sizeof(void*) || !T->event_type_count ||
        !T->event_type_at || !T->type_info)
        return out;
    constexpr std::string_view kNs = "keen::ecs::";
    for (uint32_t i = 0, n = T->event_type_count(); i < n; ++i) {
        KilnTypeInfo info{};
        info.size = sizeof info;
        const KilnType* type = T->event_type_at(i);
        if (!type || T->type_info(type, &info) != KILN_OK || !info.qualified_name.ptr) continue;
        std::string_view q(info.qualified_name.ptr, info.qualified_name.len);
        if (q.substr(0, kNs.size()) != kNs) continue;
        q.remove_prefix(kNs.size());
        if (q != "Event" && q != "GameEvent") out.emplace(q);
    }
    return out;
}

// Which programs read which types: the game's own event types together, 24 to a program, and every other name alone.
std::vector<std::unique_ptr<Relay>> relay_plan(uint8_t kind, const std::set<std::string, std::less<>>& known) {
    const std::string base = kind == EMF_WORLD_CLIENT ? "emf_evc" : "emf_ev";
    std::vector<std::unique_ptr<Relay>> out;
    auto add = [&](std::string name) {
        out.push_back(std::make_unique<Relay>());
        out.back()->name = std::move(name);
        out.back()->kind = kind;
        return out.back().get();
    };
    Relay* shared = nullptr;
    size_t shared_relays = 0;
    for (auto& [name, t] : events_of(kind)) {
        if (!known.contains(name)) {
            add(base + "_" + name)->types.push_back(t.get());
            continue;
        }
        if (!shared || shared->types.size() == kRelayEvents)
            shared = add(++shared_relays == 1 ? base : base + "_" + std::to_string(shared_relays));
        shared->types.push_back(t.get());
    }
    return out;
}

bool api_on_event(uint8_t kind, const char* name, uint32_t expected_size, EmfWorldEventCallback cb, void* user) {
    Mod* m = mod_of_address(reinterpret_cast<const void*>(cb));
    if (!m) m = caller_mod(_ReturnAddress());
    if (!name || !*name || !cb) return refuse(m, "on_event", "no event name or callback"), false;
    if (kind != EMF_WORLD_SERVER) {
        std::string why = "Kiln runs EMF programs in the server and client worlds";
        if (kind != EMF_WORLD_CLIENT || !client_world_programs(&why)) {
            unsupported(m, kind == EMF_WORLD_CLIENT ? "on_event (client world)" : "on_event (prediction world)", why.c_str());
            return false;
        }
    }
    if (g_ready_done) return refuse(m, "on_event", "the worlds are set up: call it from emf_mod_load"), false;
    if (!S.world) return unsupported(m, "on_event", "kiln.world is not available"), false;
    std::lock_guard lock(g_ev_mutex);
    if (g_ready_done) return refuse(m, "on_event", "the worlds are set up: call it from emf_mod_load"), false;
    auto& events = events_of(kind);
    auto& t = events[name];
    if (!t) {
        if (events.size() > 24) {
            events.erase(name);
            return refuse(m, "on_event", "24 event types are already registered"), false;
        }
        t = std::make_unique<EventType>();
        t->name = name;
    }
    auto r = std::make_unique<EventReg>();
    r->mod = m;
    r->expected = expected_size;
    r->cb = cb;
    r->user = user;
    t->regs.push_back(std::move(r));
    return true;
}

// kiln-emf's own listeners (E prompts, v25; on_hit, v31): a registration without a mod, registered before
// events_on_ready. `wanted` (may be null: always) gates the queue walk, see EventReg.
bool add_internal_event(const char* name, uint32_t expected_size, EmfWorldEventCallback cb, void* user,
                        bool (*wanted)() = nullptr) {
    if (g_ready_done || !S.world || !name || !cb) return false;
    std::lock_guard lock(g_ev_mutex);
    if (g_ready_done) return false;
    auto& t = g_events[name];
    if (!t) {
        t = std::make_unique<EventType>();
        t->name = name;
    }
    auto r = std::make_unique<EventReg>();
    r->mod = nullptr;
    r->expected = expected_size;
    r->cb = cb;
    r->user = user;
    r->wanted = wanted;
    t->regs.push_back(std::move(r));
    return true;
}

// ============================================================================================= programs ======
struct Prog {
    Mod* mod;
    std::string name;
    uint8_t kind;
    EmfProgramCallback fn;
    void* user;
    std::vector<std::string> events_in, events_out, singletons, other_read, other_write;
    KilnHandle handle = 0;
    std::atomic<bool> dead{false};
};
std::mutex g_prog_mutex;
std::vector<std::unique_ptr<Prog>> g_progs;

struct CurrentProg {
    Prog* prog;
    KilnProgramCtx* ctx;
    uint64_t* iter;
};
thread_local CurrentProg t_prog{nullptr, nullptr, nullptr};

struct ProgCall {
    EmfProgramCallback fn;
    void* ctx;
    void* user;
};
void prog_thunk(void* p) {
    auto* c = static_cast<ProgCall*>(p);
    c->fn(c->ctx, c->user);
}

void KILN_CALL prog_each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void* user) {
    auto* p = static_cast<Prog*>(user);
    if (p->dead.load(std::memory_order_relaxed)) return;
    const CurrentProg saved = t_prog;
    t_prog = {p, ctx, iter};
    ProgCall c{p->fn, ctx, p->user};
    {
        ContextScope scope(p->mod, nullptr, false);
        const uint64_t t0 = qpc_ns();
        if (!guarded(p->mod, ("its program " + p->name).c_str(), &prog_thunk, &c)) p->dead = true;
        account(p->mod, qpc_ns() - t0);
    }
    t_prog = saved;
}

std::vector<std::string> list(const char* const* l, size_t max = 64) {
    std::vector<std::string> out;
    for (size_t i = 0; l && l[i] && i < max; ++i) out.emplace_back(l[i]);
    return out;
}

bool add_program(Mod* m, const char* name, uint8_t kind, EmfProgramCallback fn, void* user, const EmfProgramDef* def) {
    const char* fnname = def ? "register_program_def" : "register_program";
    if (!name || !*name || !fn) return refuse(m, fnname, "no name or callback"), false;
    if (kind != EMF_WORLD_SERVER) {
        std::string why = "Kiln runs EMF programs in the server and client worlds";
        if (kind != EMF_WORLD_CLIENT || !client_world_programs(&why)) {
            unsupported(m, (std::string(fnname) + (kind == EMF_WORLD_CLIENT ? " (client world)" : " (prediction world)")).c_str(),
                        why.c_str());
            return false;
        }
    }
    if (g_ready_done) return refuse(m, fnname, "the worlds are set up: call it from emf_mod_load"), false;
    if (!S.world) return unsupported(m, fnname, "kiln.world is not available"), false;
    std::lock_guard lock(g_prog_mutex);
    if (g_ready_done) return refuse(m, fnname, "the worlds are set up: call it from emf_mod_load"), false;
    if (g_progs.size() >= 16) return refuse(m, fnname, "16 mod programs exist"), false;
    for (const auto& p : g_progs)
        if (p->name == name) return refuse(m, fnname, "the name is taken"), false;
    auto p = std::make_unique<Prog>();
    p->mod = m;
    p->name = name;
    p->kind = kind;
    p->fn = fn;
    p->user = user;
    if (def) {
        p->events_in = list(def->events_in);
        p->events_out = list(def->events_out);
        if (def->size >= offsetof(EmfProgramDef, other_read) + sizeof(def->other_read)) {
            p->singletons = list(def->singletons, 16);
            p->other_read = list(def->other_read, 16);
        }
        if (def->size >= offsetof(EmfProgramDef, other_write) + sizeof(def->other_write)) p->other_write = list(def->other_write, 16);
        if (p->events_in.size() + p->events_out.size() > 24) return refuse(m, fnname, "more than 24 events"), false;
        if (!p->other_write.empty() && (S.world->header.size < offsetof(KilnWorldApi, write_other) + sizeof(S.world->write_other) || !S.world->write_other))
            return unsupported(m, "program_write_other", "kiln.world tracked writes are unavailable"), false;
    }
    g_progs.push_back(std::move(p));
    return true;
}

bool api_register_program(const char* name, uint8_t kind, EmfProgramCallback fn, void* user) {
    Mod* m = mod_of_address(reinterpret_cast<const void*>(fn));
    if (!m) m = caller_mod(_ReturnAddress());
    return add_program(m, name, kind, fn, user, nullptr);
}

bool api_register_program_def(const EmfProgramDef* def) {
    Mod* m = def ? mod_of_address(reinterpret_cast<const void*>(def->fn)) : nullptr;
    if (!m) m = caller_mod(_ReturnAddress());
    if (!def || def->size < offsetof(EmfProgramDef, events_out) + sizeof(def->events_out))
        return refuse(m, "register_program_def", "bad definition"), false;
    return add_program(m, def->name, def->world_kind, def->fn, def->user, def);
}

bool in_program(void* ctx, const char* fn, Mod** m) {
    *m = t_prog.prog ? t_prog.prog->mod : caller_mod(_ReturnAddress());
    if (!t_prog.prog || reinterpret_cast<void*>(t_prog.ctx) != ctx) {
        refuse(*m, fn, "called outside the program's own callback", true);
        return false;
    }
    return true;
}

void* api_program_singleton(void* ctx, const char* name) {
    Mod* m;
    if (!name || !in_program(ctx, "program_singleton", &m)) return nullptr;
    const int32_t slot = S.world->program_slot(t_prog.prog->handle, KILN_SLOT_SINGLETON, kstr(name));
    if (slot < 0) return refuse(m, "program_singleton", "not declared in EmfProgramDef.singletons", true), nullptr;
    return reinterpret_cast<void*>(t_prog.iter[slot]);
}

void* api_program_read_other(void* ctx, const char* component, uint32_t entity, uint32_t expected) {
    Mod* m;
    if (!component || !in_program(ctx, "program_read_other", &m)) return nullptr;
    const int32_t slot = S.world->program_slot(t_prog.prog->handle, KILN_SLOT_OTHER_READ, kstr(component));
    if (slot < 0) return refuse(m, "program_read_other", "not declared in EmfProgramDef.other_read", true), nullptr;
    uint32_t size = 0;
    const void* p = S.world->read_other(t_prog.ctx, t_prog.iter[slot], entity, &size);
    if (p && expected && size != expected) {
        refuse(m, "program_read_other", format("%s: the mod expects %u bytes, the game has %u", component, expected, size).c_str(), true);
        return nullptr;
    }
    return const_cast<void*>(p);
}

uint32_t api_read_events(void* ctx, const char* name, uint32_t expected, EmfEventCallback cb, void* user) {
    Mod* m;
    if (!name || !cb || !in_program(ctx, "read_events", &m)) return 0;
    const int32_t slot = S.world->program_slot(t_prog.prog->handle, KILN_SLOT_EVENT_IN, kstr(name));
    if (slot < 0) {
        refuse(m, "read_events", "not declared in events_in", true);
        return 0;
    }
    const uint32_t size = type_size(fnv1a("keen::ecs::" + std::string(name)));
    const uint32_t stride = size ? size : expected;
    if (!stride || stride >= 0x800 || (expected && size && expected != size)) {
        refuse(m, "read_events", "size mismatch or an event size outside 1..2047", true);
        return 0;
    }
    std::vector<uint8_t> buf;
    if (!Q.ok || !walk_queue(static_cast<uintptr_t>(t_prog.iter[slot]), stride, &buf)) return 0;
    const uint32_t n = static_cast<uint32_t>(buf.size() / stride);
    for (uint32_t i = 0; i < n; ++i) cb(buf.data() + static_cast<size_t>(i) * stride, user);
    return n;
}

// The game's own emitter, as kiln.gameplay uses it (gameplay.emitEvent, jobEventBuffer, jobProgramId, programTime):
// every events-out slot of the iterator holds the program's job; emitEvent(job buffer, hash, size, program id) appends
// a zeroed record and returns it; the caller stamps GameEvent-derived events with the program time.
struct Emitter {
    bool has_time = false;
    bool ok = false;
} EM;

// events that derive from keen::ecs::Event, not GameEvent: no timeStamp (EMF docs/engine_parts/re_events.md)
bool has_timestamp(std::string_view name) {
    static const char* kNo[] = {"CollisionEvent", "LoginEvent", "RevivedPlayerEvent", "AllItemsRepairedEvent",
                                "DeclinedInteraction", "TestEvent1", "TestEvent2"};
    for (const char* n : kNo)
        if (name == n) return false;
    return true;
}

void* api_emit_event(void* ctx, const char* name, uint32_t expected) {
    Mod* m;
    if (!name || !in_program(ctx, "emit_event", &m)) return nullptr;
    if (!EM.ok) return unsupported(m, "emit_event", "the game's event emitter is not resolved on this build"), nullptr;
    const int32_t slot = S.world->program_slot(t_prog.prog->handle, KILN_SLOT_EVENT_OUT, kstr(name));
    if (slot < 0) return refuse(m, "emit_event", (std::string(name) + " is not declared in events_out").c_str(), true), nullptr;
    const std::string q = "keen::ecs::" + std::string(name);
    const uint32_t hash = fnv1a(q);
    const uint32_t size = type_size(hash);
    if (!size) return refuse(m, "emit_event", (std::string(name) + ": the game's size is unknown").c_str(), true), nullptr;
    if (expected && expected != size)
        return refuse(m, "emit_event", format("%s: the mod's struct has %u bytes, the game's event %u", name, expected, size).c_str(), true),
               nullptr;
    if (size >= 0x100) return refuse(m, "emit_event", (std::string(name) + ": events of 256 bytes or more cannot be sent").c_str(), true), nullptr;
    void* const job = reinterpret_cast<void*>(t_prog.iter[slot]);
    if (!job) return nullptr;
    // A fault anywhere in the emit switches emit_event off, as the one guarded call did before gameFunctions. The core
    // caught it and logged its exception code and address in kiln.log; the status is not an exception code.
    auto fault_out = [&](const char* where) -> void* {
        refuse(m, "emit_event",
               format("the game's emitter faulted in %s (kiln.log has the fault): emit_event is switched off", where).c_str());
        EM.ok = false;
        return nullptr;
    };
    const auto buf = gf::gameplay::jobEventBuffer::call(g_owner, job);
    if (buf.status == KILN_GF_ERR_FAULTED) return fault_out("gameplay.jobEventBuffer");
    const auto pid = gf::gameplay::jobProgramId::call(g_owner, job);
    if (pid.status == KILN_GF_ERR_FAULTED) return fault_out("gameplay.jobProgramId");
    if (!buf.ok() || !buf.value || !pid.ok()) {
        refuse(m, "emit_event", "the game's event buffer is full", true);
        return nullptr;
    }
    const auto emitted = gf::gameplay::emitEvent::call(g_owner, buf.value, hash, size, pid.value);
    if (emitted.status == KILN_GF_ERR_FAULTED) return fault_out("gameplay.emitEvent");
    void* const out = emitted.ok() ? emitted.value : nullptr;
    if (!out) {
        refuse(m, "emit_event", "the game's event buffer is full", true);
        return nullptr;
    }
    if (has_timestamp(name) && EM.has_time) {
        int64_t now = 0;
        const auto tr = gf::gameplay::programTime::call(g_owner, ctx, &now);
        if (tr.status == KILN_GF_ERR_FAULTED) return fault_out("gameplay.programTime");
        if (tr.ok() && !seh_copy(out, &now, 8)) return fault_out("the event's timestamp write");
    }
    return out;
}

void* api_program_write_other(void* ctx, const char* component, uint32_t entity, uint32_t expected) {
    Mod* m;
    if (!component || !in_program(ctx, "program_write_other", &m)) return nullptr;
    if (S.world->header.size < offsetof(KilnWorldApi, write_other) + sizeof(S.world->write_other) || !S.world->write_other)
        return unsupported(m, "program_write_other", "kiln.world tracked writes are unavailable"), nullptr;
    const int32_t slot = S.world->program_slot(t_prog.prog->handle, KILN_SLOT_OTHER_WRITE, kstr(component));
    if (slot < 0) return refuse(m, "program_write_other", "not declared in EmfProgramDef.other_write", true), nullptr;
    uint32_t size = 0;
    void* data = S.world->write_other(t_prog.ctx, t_prog.iter[slot], entity, &size);
    if (data && expected && size != expected)
        return refuse(m, "program_write_other", "component size mismatch", true), nullptr;
    return data;
}

std::vector<KilnStr> kstrs(const std::vector<std::string>& v) {
    std::vector<KilnStr> o;
    for (const auto& s : v) o.push_back(kstr(s));
    return o;
}

}  // namespace

bool events_add_internal(const char* name, uint32_t expected_size, EmfWorldEventCallback cb, void* user) {
    return add_internal_event(name, expected_size, cb, user);
}

bool events_add_internal_gated(const char* name, uint32_t expected_size, EmfWorldEventCallback cb, void* user,
                               bool (*wanted)()) {
    return add_internal_event(name, expected_size, cb, user, wanted);
}

bool events_relay_registered(const char* name) {
    std::lock_guard lock(g_ev_mutex);
    const auto it = g_events.find(name);
    return it != g_events.end() && it->second->relayed;
}

void events_on_ready() {
    {
        std::scoped_lock both(g_ev_mutex, g_prog_mutex);
        g_ready_done = true;
    }
    EM.ok = gf::gameplay::emitEvent::is_resolved() && gf::gameplay::jobProgramId::is_resolved() &&
            gf::gameplay::jobEventBuffer::is_resolved();
    EM.has_time = gf::gameplay::programTime::is_resolved();
    if (!EM.has_time) logf(KILN_LOG_WARN, "gameplay/ProgramTime is not resolved: emitted events get no timeStamp");
    Q.first = cst("combat/evq.first");
    Q.blocks = cst("combat/evq.blocks");
    Q.count = cst("combat/evq.count");
    Q.next = cst("combat/evq.next");
    Q.shift = cst("combat/evq.block_shift");
    Q.ok = Q.first >= 0 && Q.blocks >= 0 && Q.count >= 0 && Q.next >= 0 && Q.shift > 4 && Q.shift < 20;
    if (!S.world) return;
    std::lock_guard lock(g_ev_mutex);
    // the relays: a client-world one is registered into every client world and is never HOST_ONLY
    const auto known = Q.ok ? game_event_names() : std::set<std::string, std::less<>>{};
    const uint32_t world_slots = world_slots_flag();  // the relays' and the mods' programs alike
    for (const uint8_t kind : {uint8_t{EMF_WORLD_SERVER}, uint8_t{EMF_WORLD_CLIENT}}) {
        if (!Q.ok) {
            for (auto& [name, t] : events_of(kind))
                for (auto& r : t->regs) unsupported(r->mod, "on_event", "the event queue layout is not resolved on this build");
            continue;
        }
        const bool client = kind == EMF_WORLD_CLIENT;
        for (auto& relay : relay_plan(kind, known)) {
            std::vector<KilnStr> in;
            for (const EventType* t : relay->types) in.push_back(kstr(t->name));
            KilnProgramDesc d{};
            d.size = sizeof d;
            d.flags = KILN_PROGRAM_SYSTEM | world_slots | (client ? 0 : KILN_PROGRAM_HOST_ONLY);
            d.name = kstr(relay->name);
            d.each = &relay_each;
            d.user = relay.get();
            d.events_in = KilnNames{in.data(), static_cast<uint32_t>(in.size()), 0};
            const KilnResult rc = client ? S.world->register_program_world(g_owner, KILN_WORLD_CLIENT, &d, &relay->program)
                                         : S.world->register_program(g_owner, &d, &relay->program);
            if (rc != KILN_OK) {
                // named by its program: a shared relay's refusal is in kiln.log under that name, not the event's
                for (const EventType* t : relay->types)
                    for (auto& r : t->regs)
                        refuse(r->mod, "on_event",
                               ("kiln.world refused program " + relay->name + " for " + t->name + " (kiln.log says why)").c_str());
                continue;
            }
            for (EventType* t : relay->types) {
                t->relayed = true;
                logf(KILN_LOG_INFO, "on_event %s: program %s registered%s (%zu registration(s))", t->name.c_str(),
                     relay->name.c_str(), client ? " for the client world" : "", t->regs.size());
            }
            g_relays.push_back(std::move(relay));
        }
    }
    std::lock_guard plock(g_prog_mutex);
    for (auto& p : g_progs) {
        const auto ein = kstrs(p->events_in), eout = kstrs(p->events_out), sg = kstrs(p->singletons),
                   orr = kstrs(p->other_read), owr = kstrs(p->other_write);
        const bool client = p->kind == EMF_WORLD_CLIENT;
        KilnProgramDesc d{};
        d.size = sizeof d;
        // EMF's kFlagClient / kFlagNotPredicted; its slots are asked for at each program_* call, in the running world
        d.flags = KILN_PROGRAM_SYSTEM | world_slots | (client ? 0 : KILN_PROGRAM_HOST_ONLY);
        d.name = kstr(p->name);
        d.each = &prog_each;
        d.user = p.get();
        d.events_in = KilnNames{ein.data(), static_cast<uint32_t>(ein.size()), 0};
        d.events_out = KilnNames{eout.data(), static_cast<uint32_t>(eout.size()), 0};
        d.singletons_read = KilnNames{sg.data(), static_cast<uint32_t>(sg.size()), 0};
        d.other_read = KilnNames{orr.data(), static_cast<uint32_t>(orr.size()), 0};
        d.other_write = KilnNames{owr.data(), static_cast<uint32_t>(owr.size()), 0};
        const KilnOwner owner = p->mod ? p->mod->owner : g_owner;
        const KilnResult rc = client ? S.world->register_program_world(owner, KILN_WORLD_CLIENT, &d, &p->handle)
                                     : S.world->register_program(owner, &d, &p->handle);
        if (rc != KILN_OK) {
            refuse(p->mod, "register_program", ("kiln.world refused program " + p->name).c_str());
            p->dead = true;
            continue;
        }
        mod_logf(p->mod, KILN_LOG_INFO, "program %s registered through kiln.world%s (%zu event(s) in, %zu singleton(s), %zu other-read)",
                 p->name.c_str(), client ? " for the client world" : "", p->events_in.size(), p->singletons.size(), p->other_read.size());
    }
}

// After a world's step, on its thread (the server world: the tick thread; the client world: the main thread): every
// copy its relays made during the step goes to each registration of that world kind.
void events_after_step(EmfWorld* w, uint8_t kind) {
    if (kind != EMF_WORLD_SERVER && kind != EMF_WORLD_CLIENT) return;
    std::vector<EventType*> types;
    {
        std::lock_guard lock(g_ev_mutex);
        for (auto& [n, t] : events_of(kind)) types.push_back(t.get());
    }
    for (EventType* t : types) {
        std::vector<uint8_t> buf;
        {
            std::lock_guard lock(t->mu);
            if (t->buffer.empty()) continue;
            buf.swap(t->buffer);
        }
        const uint32_t stride = t->stride;
        if (!stride) continue;
        const size_t n = buf.size() / stride;
        t->seen += n;
        for (size_t i = 0; i < n; ++i)
            for (auto& r : t->regs) {
                if (r->dead || !r->size_ok) continue;
                struct Call {
                    EmfWorldEventCallback cb;
                    EmfWorld* w;
                    const void* e;
                    uint32_t size;
                    void* user;
                } c{r->cb, w, buf.data() + i * stride, stride, r->user};
                ContextScope scope(r->mod, w, true);
                const uint64_t t0 = qpc_ns();
                if (!guarded(r->mod, ("an on_event(" + t->name + ") callback").c_str(),
                             [](void* p) {
                                 auto* k = static_cast<Call*>(p);
                                 k->cb(k->w, k->e, k->size, k->user);
                             },
                             &c))
                    r->dead = true;
                account(r->mod, qpc_ns() - t0);
            }
    }
}

void events_world_stopping() { events_world_stopping(EMF_WORLD_SERVER); }

// Copies of the stopping world's events are never delivered to the next one, and its slots never used there.
void events_world_stopping(uint8_t kind) {
    std::lock_guard lock(g_ev_mutex);
    for (auto& relay : g_relays)
        if (relay->kind == kind) relay->slots_known.store(false, std::memory_order_release);
    for (auto& [name, t] : events_of(kind)) {
        std::lock_guard queue_lock(t->mu);
        t->buffer.clear();
    }
}

void events_shutdown() {
    const bool can_remove = S.world && S.world->header.size >= offsetof(KilnWorldApi,unregister_program)+sizeof(S.world->unregister_program)
        && S.world->unregister_program;
    bool drained = can_remove;
    // a client-world program's handle goes to unbind_program_world (unregister_program is the server world's)
    const bool can_unbind = S.world && S.world->header.size >= offsetof(KilnWorldApi, unbind_program_world) + sizeof(void*) &&
                            S.world->unbind_program_world;
    auto remove = [&](KilnHandle h, bool client) {
        if (!h) return true;
        if (client) return can_unbind && S.world->unbind_program_world(h) == KILN_OK;
        return can_remove && S.world->unregister_program(h) == KILN_OK;
    };
    { std::lock_guard lock(g_prog_mutex);
      for (auto& program : g_progs) {
          program->dead = true;
          if (!remove(program->handle, program->kind == EMF_WORLD_CLIENT)) drained=false;
      } }
    { std::lock_guard lock(g_ev_mutex);
      for (const uint8_t kind : {uint8_t{EMF_WORLD_SERVER}, uint8_t{EMF_WORLD_CLIENT}})
          for (auto& [name,event] : events_of(kind))
              for (auto& registration : event->regs) registration->dead=true;
      for (auto& relay : g_relays)
          if (!remove(relay->program, relay->kind == EMF_WORLD_CLIENT)) drained=false; }
    if (!drained) keep_adapter_mapped();
}

void fill_events(EmfApi* t) {
    t->register_program = &api_register_program;
    t->register_program_def = &api_register_program_def;
    t->emit_event = &api_emit_event;
    t->read_events = &api_read_events;
    t->on_event = &api_on_event;
    t->program_singleton = &api_program_singleton;
    t->program_read_other = &api_program_read_other;
    t->program_write_other = &api_program_write_other;
}

}  // namespace kemf
