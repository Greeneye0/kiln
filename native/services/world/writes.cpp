// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: the Gate's frame back-end and frame kind; component reads, tracked writes, CAS, programs and wraps are its engine side: gate_frame.h)
// Tracked writes (kiln.world v3): the one Kiln system program "kiln_world_writes" that changes a component of any
// entity through the game's own WriteOther, with the job's tracker, so the save and replication see the change.
// The component types come from the mods' manifests ("writes", read at boot by boot_programs.cpp) and from native
// services (write_declare): the engine fixes a program's access when the world starts. The queue, the write over a
// store and the results are write_queue.h (host-tested); this file is the engine side. Evidence: docs/re/world.md,
// "Tracked writes"; the write path itself was captured and lab-checked for kiln.items (docs/re/items.md section 12).
#include <algorithm>
#include <chrono>

#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "services/kiln_component_changes.h"
#include "services/kiln_types.h"
#include "transform_layout.h"
#include "world_internal.h"
#include "write_queue.h"
#include "writer_slots.h"

namespace kw {
namespace {

namespace gf = kiln::gate::functions;

constexpr const char* kAttributeRegistry = "impact::AttributeRegistry";
constexpr const char* kSpawnTime = "SpawnTime";  // an entity's generation: set when it is spawned, 8 bytes (docs/re/spawn.md)

WriteDeclarations g_types;
WriteQueue g_queue;
// The Gate's frame writes (gate_frame.cpp, lane G10's review): a queue of their own, run after the old paths' requests with
// what is left of an update's share (take_update), so an old mod's World.Write keeps its place and bounds exactly
WriteQueue g_gate_queue;
WriteWatchdog g_gate_watchdog;  // tick thread
WriteCatalog g_catalog;                   // every component type of the last server world, for write_info
std::mutex g_scan_mutex;
std::map<uint32_t, CatalogEntry> g_scan;  // the game's writers of the last server world (its setup's scan)
std::atomic<bool> g_bits_due{false};      // the save and replication bits are read at the world's first live step
WriteWatchdog g_watchdog;                 // tick thread
std::atomic<uint64_t> g_epoch{0};         // server worlds registered so far: a request belongs to the one it was asked in
KilnHandle g_program = 0;
int64_t g_reg_replicated = -1, g_reg_saved = -1;
bool g_made = false;                      // the program was handed to register_program
std::atomic<bool> g_broken{false};        // an engine call faulted: no more writes this session
std::atomic<bool> g_verified{false};      // the accessors of this world were checked
std::atomic<uintptr_t> g_seen_world{0};
std::atomic<uint64_t> g_updates{0};
std::atomic<int64_t> g_last_update_ms{0}; // steady clock of the last update
thread_local bool t_in_writes = false;
// kiln.component_changes (since 0.2.0-dev.29): found at the first write request (tick thread); null without it. A tracked
// write of a watched component tells it the whole component before and after, so a watch can name the mod (07 S7).
std::atomic<const KilnComponentChangesApiV1*> g_changes{nullptr};
std::atomic<bool> g_changes_asked{false};

// The index of a watched component (kiln_component_changes.h), 0 for any other.
uint32_t watched_index(const std::string& name) {
    std::string_view n(name);
    if (n.starts_with("keen::ecs::")) n.remove_prefix(11);
    return kiln_component_index(n.data(), n.size());
}

std::mutex g_slots_mutex;
std::map<uint32_t, int32_t> g_slots;      // component hash -> iterator slot of its accessor
int32_t g_registry_slot = -1;
int32_t g_spawn_slot = -1;                // iterator slot of the SpawnTime read accessor
std::atomic<bool> g_generations{false};   // the program reads SpawnTime: requests carry their entity's generation
uint32_t spawn_time_hash() { return write_hash(kSpawnTime); }

int64_t now_ms() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

void broken(const char* what, unsigned long code) {
    if (g_broken.exchange(true)) return;
    KW_E("tracked writes: %s (0x%08lx); they are off until the server restarts", what, code);
    g_types.set_program(false, true);
}

// kiln.world's lifetime ledger about an entity now (lifetime.cpp): its incarnation, none, or no answer (busy)
Incarnation incarnation_now(uint32_t entity, uint32_t* out) {
    const KilnResult rc = lifetime_current(entity, out);
    return rc == KILN_OK ? Incarnation::Named : rc == KILN_ECS_ERR_BUSY ? Incarnation::Busy : Incarnation::None;
}

// A request the ledger had no answer for at submit: it cannot be bound to the entity it was asked for, so it fails now
// (nothing written) rather than wait unbound while the id could come to name another entity.
KilnResult unanswered(WriteQueue& queue, WriteJob&& job, uint64_t step, uint64_t* ticket) {
    job.status = KILN_WORLD_WRITE_FAULTED;
    job.reason = write_unanswered(job.entity);
    return queue.reject(std::move(job), step, ticket);
}

struct EngineStore final : WriteStore {
    ProgramCtx* ctx = nullptr;
    const uint64_t* iter = nullptr;
    void* storage = nullptr;
    // the whole component right before a write of a watched component (kiln.component_changes); read only when
    // before_size says it holds a copy, so it is not cleared per store
    uint8_t before[KILN_WATCH_MAX_BYTES];
    uint32_t before_size = 0;

    uint64_t accessor(const WriteType& type) const {
        std::lock_guard lock(g_slots_mutex);
        const auto at = g_slots.find(type.hash);
        return at == g_slots.end() || at->second < 0 ? 0 : iter[at->second];
    }
    bool read(uint32_t entity, const WriteType& type, const uint8_t** data, uint32_t* size) override {
        *data = nullptr;
        *size = 0;
        const uint64_t acc = accessor(type);
        if (!acc) return true;
        Slice s{};
        const auto res = gf::world::readOther::call(g_owner, &s, storage, acc, entity);
        if (!res.ok()) {
            broken("the game's component read faulted", static_cast<unsigned long>(res.status));
            return false;
        }
        if (!s.ptr || s.size == 0 || s.size > UINT32_MAX) return true;
        *data = static_cast<const uint8_t*>(s.ptr);
        *size = static_cast<uint32_t>(s.size);
        return true;
    }
    bool mark(uint32_t entity, const WriteType& type, uint8_t** data, uint32_t* size) override {
        *data = nullptr;
        *size = 0;
        const uint64_t acc = accessor(type);
        if (!acc) return true;
        const auto tracker = gf::items::jobTracker::call(g_owner, ctx->job);
        const auto flag = gf::items::jobWriteFlag::call(g_owner, ctx);
        Slice s{};
        if (!tracker.ok() || !flag.ok()) {
            const KilnResult st = !tracker.ok() ? tracker.status : flag.status;
            broken("the game's tracked write (WriteOther) faulted", static_cast<unsigned long>(st));
            return false;
        }
        const auto res = gf::items::writeOther::call(g_owner, &s, storage, tracker.value, acc, entity, flag.value);
        if (!res.ok()) {
            broken("the game's tracked write (WriteOther) faulted", static_cast<unsigned long>(res.status));
            return false;
        }
        if (!s.ptr || s.size > UINT32_MAX) return true;
        *data = const_cast<uint8_t*>(static_cast<const uint8_t*>(s.ptr));
        *size = static_cast<uint32_t>(s.size);
        before_size = 0;
        // a copy only when this entity's component may be watched (the service's filter: an unwatched entity costs
        // two lock-free reads)
        if (const auto* t = g_changes.load(std::memory_order_acquire); kiln_component_watching(t) && s.size <= KILN_WATCH_MAX_BYTES) {
            const uint32_t index = watched_index(type.name);
            if (index && kiln_component_watched(t, entity, index) && seh_copy(before, s.ptr, s.size)) before_size = static_cast<uint32_t>(s.size);
        }
        return true;
    }
    bool formulas(uint8_t* component, const WriteType&) override {
        // The game checks the block's "has values" flag before it uses an attribute (actor_interaction).
        void* registry = g_registry_slot >= 0 ? reinterpret_cast<void*>(iter[g_registry_slot]) : nullptr;
        if (!registry || !(component[6] & 1)) return true;
        const auto res = gf::items::attrChanged::call(g_owner, component, registry);
        // A build without AttrChanged skips the formulas (call() refuses it: no up-front check on the write path); any
        // failure of the function the build has breaks the store, as it always did.
        if (!res.ok() && (res.status == KILN_GF_ERR_FAULTED || gf::items::attrChanged::is_resolved())) {
            broken("the game's attribute formulas (AttrChanged) faulted", static_cast<unsigned long>(res.status));
            return false;
        }
        return true;
    }
    bool change(KilnWorldChangeFn fn, uint32_t entity, uint8_t* data, uint32_t size, void* user, bool* accepted) override {
        unsigned long code = 0;
        return seh_write_change(fn, entity, data, size, user, accepted, &code);
    }
    bool generation(uint32_t entity, uint64_t* out) override {
        int32_t slot = -1;
        {
            std::lock_guard lock(g_slots_mutex);
            slot = g_spawn_slot;
        }
        if (slot < 0 || !iter[slot]) return false;
        Slice s{};
        const auto res = gf::world::readOther::call(g_owner, &s, storage, iter[slot], entity);
        if (!res.ok()) {
            broken("the game's SpawnTime read faulted", static_cast<unsigned long>(res.status));
            return false;
        }
        return s.ptr && s.size == 8 && seh_copy(out, s.ptr, 8);
    }
    Incarnation incarnation(uint32_t entity, uint32_t* out) override { return incarnation_now(entity, out); }
};

// A tracked write that changed a watched component: kiln.component_changes gets the whole component before (from the
// mark, right before the write) and after, the mod's id and the ticket (any thread: this program may run on a worker).
void tell_changes(const WriteJob& job, const WriteType& type, EngineStore& store) {
    if (store.before_size == 0) return;  // nothing copied: this entity's component is not watched
    const auto* t = g_changes.load(std::memory_order_acquire);
    const uint32_t index = watched_index(type.name);
    if (!t || !index) {
        store.before_size = 0;
        return;
    }
    const uint8_t* now = nullptr;
    uint32_t size = 0;
    uint8_t after[KILN_WATCH_MAX_BYTES];
    if (store.read(job.entity, type, &now, &size) && now && size == store.before_size && seh_copy(after, now, size))
        kiln_component_write(t, g_owner, index, job.entity, store.before, after, size, job.ticket, job.mod.empty() ? "kiln.world" : job.mod.c_str());
    store.before_size = 0;
}

// A successful pair's marks share one watcher scratch buffer. Restore the particular changed component's snapshot
// before notifying it; tell_changes uses the supplied type and the job's entity, ticket and mod, not job.component.
void tell_pair_component(const WriteJob& job, const WriteType& type, const std::vector<uint8_t>& before,
                         const std::vector<uint8_t>& after, EngineStore& store) {
    store.before_size = 0;
    const auto* t = g_changes.load(std::memory_order_acquire);
    if (before == after || before.size() > KILN_WATCH_MAX_BYTES || !kiln_component_watched(t, job.entity, watched_index(type.name))) return;
    std::memcpy(store.before, before.data(), before.size());
    store.before_size = static_cast<uint32_t>(before.size());
    tell_changes(job, type, store);
}

// Once per world, before any write: the program's registration into this world laid it out by the world's type indices
// (program_world_slots; since 0.2.0-dev.32.11 it is not held to name order, which the engine's type order need not be);
// every accessor the engine put in the iterator must be the type that layout and the component map say (as kiln.items
// checks its own), and every listed type must have exactly one slot (writer_slots.h). Anything else turns the writes off
// with a reason naming the group, the component, its engine index and the slot.
bool verify(ProgramCtx* ctx, const uint64_t* iter) {
    const uintptr_t storage = *reinterpret_cast<const uintptr_t*>(ctx->job);
    const uintptr_t world = storage - static_cast<uintptr_t>(L.world_storage);
    const uintptr_t registry = registry_of(world);
    std::vector<SlotWant> writes;
    for (const auto& type : g_types.snapshot())
        if (type.state == KILN_WORLD_WRITES_READY) writes.push_back({type.name, type.hash});
    const SlotWant spawn{kSpawnTime, spawn_time_hash()};
    WorldSlots map;
    WriterSlots got;
    std::string why;
    const auto held = [](uint64_t accessor, uint16_t* index) { return seh_copy(index, reinterpret_cast<const void*>(accessor), 2); };
    const auto now = [registry](uint32_t hash, uint16_t* index) { return map_find_u16(registry + L.reg_components, hash, index); };
    if (!program_world_slots(g_program, world, &map))
        why = "no layout of this world's registration (the program was laid out for another world)";
    else
        check_writer_slots(map, writes, g_generations.load() ? &spawn : nullptr,
                           gf::items::attrChanged::is_resolved() ? kAttributeRegistry : "", iter,
                           128, held, now, got, why);
    if (!why.empty()) {
        KW_E("tracked writes: the program's layout in world 0x%llx is not the engine's: %s; they are off until the server restarts",
             static_cast<unsigned long long>(world), why.c_str());
        g_broken.store(true);
        g_types.set_program(false, true);
        return false;
    }
    const size_t verified = got.slots.size();
    {
        std::lock_guard lock(g_slots_mutex);
        g_slots = std::move(got.slots);
        g_registry_slot = got.registry_slot;
        g_spawn_slot = got.spawn_slot;
    }
    g_seen_world.store(world);
    g_verified.store(true);
    KW_I("tracked writes: program %s runs in world 0x%llx, %u accessor(s) verified against the world's type indices and "
         "component map, attribute formulas %s, generations (SpawnTime) %s", kWriteProgramName, static_cast<unsigned long long>(world),
         static_cast<unsigned>(verified), got.registry_slot >= 0 && iter[got.registry_slot] ? "on" : "off",
         got.spawn_slot >= 0 ? "on" : "off");
    return true;
}

// The Gate's frame holds at the after-programs point (gate_frame.cpp, lane G10): this update prepares its store only when a
// hold must be written now (writes_now); an idle step with no hold to write costs the Gate's lookup only.
struct NowStore {
    ProgramCtx* ctx = nullptr;
    KilnProgramCtx* c = nullptr;
    uint64_t* iter = nullptr;
    EngineStore* store = nullptr;
    bool tried = false, ready = false;
};
thread_local NowStore* t_now = nullptr;

bool prepare(NowStore& n) {
    if (n.tried) return n.ready;
    n.tried = true;
    if (iter_begin(n.c, n.iter, 128 * sizeof(uint64_t)) != KILN_OK) return broken("its iterator could not be made", 0), false;
    const uintptr_t storage = *reinterpret_cast<const uintptr_t*>(n.ctx->job);
    const uintptr_t world = storage - static_cast<uintptr_t>(L.world_storage);
    if ((!g_verified.load() || g_seen_world.load() != world) && !verify(n.ctx, n.iter)) return false;
    n.store->ctx = n.ctx;
    n.store->iter = n.iter;
    n.store->storage = *reinterpret_cast<void* const*>(n.ctx->job + L.job_storage);
    return n.ready = true;
}

void KILN_CALL writes_update(KilnProgramCtx* c, void*) {
    auto* ctx = reinterpret_cast<ProgramCtx*>(c);
    g_updates.fetch_add(1, std::memory_order_relaxed);
    g_last_update_ms.store(now_ms(), std::memory_order_relaxed);
    if (g_broken.load(std::memory_order_relaxed)) return;
    alignas(16) uint64_t iter[128] = {};
    EngineStore store;
    NowStore now{ctx, c, iter, &store};
    if (g_queue.waiting() == 0 && g_gate_queue.waiting() == 0 && g_verified.load(std::memory_order_relaxed)) {  // an idle step: two locks
        t_in_writes = true;
        t_now = &now;
        gate_frame_after_programs(g_internal_runs.load(std::memory_order_relaxed));  // the Gate's frame holds
        t_now = nullptr;
        t_in_writes = false;
        return;
    }
    if (!prepare(now)) return;
    const uint64_t step = g_internal_runs.load(std::memory_order_relaxed);
    t_in_writes = true;
    t_now = &now;
    // The checks first: they compare with what the game's programs of this step left.
    for (WriteQueue* q : {&g_queue, &g_gate_queue})
        for (auto& job : q->verify_due()) {
            WriteType type;
            uint32_t state = 0;
            const bool known = g_types.lookup({}, job.component, &type, &state);
            write_check(job, known ? &type : nullptr, store);
            q->complete(std::move(job), step);
        }
    const uint64_t epoch = g_epoch.load();
    // the old paths' requests, then the Gate's frame writes with what is left of the update's share
    UpdateShare share = take_update(g_queue, g_gate_queue, kWritePerUpdate);
    auto run = [&](WriteQueue& q, std::vector<WriteJob>& batch) {
        for (auto& job : batch) {
            WriteType type;
            uint32_t state = 0;
            const bool known = g_types.lookup(job.mod, job.component, &type, &state);
            if (g_broken.load(std::memory_order_relaxed) || job.epoch != epoch) {
                job.status = KILN_WORLD_WRITE_DROPPED;
                job.reason = job.epoch != epoch ? std::string(write_world_changed()) : write_refusal(KILN_WORLD_WRITES_OFF, {}, {});
                q.complete(std::move(job), step);
                continue;
            }
            store.before_size = 0;
            bool hold = false;
            if (job.component_b) {
                WriteType type_b;
                uint32_t state_b = 0;
                const bool known_b = g_types.lookup(job.mod, job.component_b, &type_b, &state_b);
                write_run_pair(job, known ? &type : nullptr, state, known_b ? &type_b : nullptr, state_b, store);
                store.before_size = 0;
                if (job.status == KILN_WORLD_WRITE_DONE) {
                    tell_pair_component(job, type, job.before, job.after, store);
                    tell_pair_component(job, type_b, job.before_b, job.after_b, store);
                }
            } else {
                hold = write_run(job, known ? &type : nullptr, state, store);
                if (job.status == KILN_WORLD_WRITE_DONE && known) tell_changes(job, type, store);  // 07 S7: a watch's Kiln origin
            }
            if (hold) q.hold(std::move(job));
            else q.complete(std::move(job), step);
        }
    };
    run(g_queue, share.old);
    run(g_gate_queue, share.gate);
    // What still waits (more than one update's share): an entity that lacks its component now may be gone, and its id
    // may name another entity by the time the request runs. Such a request never writes.
    for (WriteQueue* q : {&g_queue, &g_gate_queue})
        if (q->not_run() > 0)
            q->watch([&](const WriteJob& job) {
                for (uint32_t hash : {job.component, job.component_b}) {
                    if (!hash) continue;  // single jobs have no second component
                    WriteType type;
                    uint32_t state = 0;
                    if (!g_types.lookup({}, hash, &type, &state) || state != KILN_WORLD_WRITES_READY) continue;  // refused when it runs
                    const uint8_t* data = nullptr;
                    uint32_t size = 0;
                    if (store.read(job.entity, type, &data, &size) && (!data || !size)) return false;  // faults are reported by its run
                }
                return true;
            });
    g_queue.end_update();
    g_gate_queue.end_update();
    gate_frame_after_programs(step);  // the Gate's frame holds, after the game's programs and this step's writes
    t_now = nullptr;
    t_in_writes = false;
}

void KILN_CALL owner_probe(void*) {}

// What the game's own programs do with the components: the world's program table, right after the game registered its
// programs and before Kiln's are added. Descriptors are static data of the exe; every read is guarded. Fills the
// listed types (g_types) and returns every written type's writers for the catalog.
std::map<uint32_t, CatalogEntry> scan_game_writers(uintptr_t world) {
    g_types.clear_writers();
    std::map<uint32_t, CatalogEntry> catalog;
    uint16_t count = 0;
    if (L.programs_count < 0 || L.programs_table < 0 || L.programs_stride <= 0 ||
        !seh_copy(&count, reinterpret_cast<const void*>(world + L.programs_count), 2) || count > L.programs_max) return catalog;
    uint32_t programs = 0;
    for (uint16_t i = 0; i < count; ++i) {
        const uintptr_t entry = world + L.programs_table + static_cast<uintptr_t>(i) * L.programs_stride;
        const EngineDesc* at = nullptr;
        EngineDesc desc;
        if (!seh_copy(&at, reinterpret_cast<const void*>(entry), sizeof at) || !at || !seh_copy(&desc, at, sizeof desc)) continue;
        if (desc.flags & 0x1) continue;  // a client world's program: it never runs in the server world
        char name[100] = "";
        if (!desc.name.s || desc.name.n == 0 || desc.name.n >= sizeof name || !seh_copy(name, desc.name.s, desc.name.n)) continue;
        if (std::string_view(name, desc.name.n).starts_with("kiln_")) continue;  // a Kiln service that registered by itself
        ++programs;
        const bool init = (desc.flags & KILN_PROGRAM_INIT) != 0;
        for (const NameListE* list : {&desc.write, &desc.write_opt, &desc.other_write, &desc.other_write_unser, &desc.all_write}) {
            if (!list->p || list->n == 0 || list->n > 200) continue;
            for (uint64_t k = 0; k < list->n; ++k) {
                NameRef ref{};
                char component[124] = "";
                if (!seh_copy(&ref, list->p + k, sizeof ref) || !ref.s || ref.n == 0 || ref.n >= sizeof component ||
                    !seh_copy(component, ref.s, ref.n)) continue;
                const std::string_view what(component, ref.n), who(name, desc.name.n);
                g_types.add_writer(what, who, init);
                CatalogEntry& entry = catalog[write_hash(what)];
                if (init) {
                    ++entry.init_writers;
                } else {
                    ++entry.writers;
                    entry.flags |= KILN_WORLD_WROTE_GAME_WRITES;
                    if (entry.writer_names.size() + who.size() + 2 < 200)
                        entry.writer_names += (entry.writer_names.empty() ? "" : ", ") + std::string(who);
                }
            }
        }
    }
    KW_D("tracked writes: read %u server program descriptor(s)", programs);
    return catalog;
}

void log_listed() {
    for (const auto& type : g_types.snapshot())
        if (type.state != KILN_WORLD_WRITES_OVER_LIMIT && type.state != KILN_WORLD_WRITES_UNKNOWN)
            KW_I("tracked writes: %s: %u game program(s) write it%s%s%s; %u bytes%s; save %s, replication %s", type.name.c_str(),
                 type.writers, type.writers ? " (" : "", type.writer_names.c_str(), type.writers ? ")" : "", type.size,
                 type.attribute() ? ", an attribute" : "",
                 !(type.flags & KILN_WORLD_WROTE_BITS_KNOWN) ? "not known" : (type.flags & KILN_WORLD_WROTE_SAVED) ? "yes" : "no",
                 !(type.flags & KILN_WORLD_WROTE_BITS_KNOWN) ? "not known" : (type.flags & KILN_WORLD_WROTE_REPLICATED) ? "yes" : "no");
}

// What the build says about one component type: its reflected size, whether it is an attribute, and the engine's
// per-component save and replication bits (docs/re/world.md, "Tracked writes"). Server thread, inside the world setup.
struct Facts {
    uint32_t size = 0;
    bool attribute = false, bits = false, saved = false, replicated = false, in_world = false;
};
uintptr_t components_map(uintptr_t world) {
    if (!world || L.reg_components < 0) return 0;
    uintptr_t registry = 0;
    if (!seh_copy(&registry, reinterpret_cast<const void*>(world + L.world_storage), sizeof registry) || !registry) return 0;
    return registry + L.reg_components;
}
// The reflected size and the attribute flag: kiln.types' table only (its own service, loaded once; no world is read).
Facts type_facts(uint32_t hash) {
    Facts f;
    if (const auto* types = program_types()) {
        KilnTypeInfo info{};
        info.size = sizeof info;
        const KilnType* t = types->type_by_hash ? types->type_by_hash(hash) : nullptr;
        if (t && types->type_info(t, &info) == KILN_OK) {
            f.size = info.type_size;
            for (unsigned depth = 0; depth < 16; ++depth) {
                if (sv(info.name) == "AttributeComponent") { f.attribute = depth > 0; break; }
                if (!info.inner) break;
                const KilnType* inner = info.inner;
                info = KilnTypeInfo{};
                info.size = sizeof info;
                if (types->type_info(inner, &info) != KILN_OK) break;
            }
        }
    }
    return f;
}

// `bits`: read the save and replication bits too. Not at the world's setup: the game sets the replication bits later
// (read there, every type said "no"; at the first live step 91 of 687 say yes), so they are read on the tick thread
// at the world's first live step, as every other world read of kiln.world is.
Facts facts_of(uintptr_t world, uint32_t hash, bool bits) {
    Facts f = type_facts(hash);
    const uintptr_t map = components_map(world);
    if (!map) return f;
    const uintptr_t registry = map - static_cast<uintptr_t>(L.reg_components);
    uint16_t index = 0;
    f.in_world = map_find_u16(map, hash, &index);
    uint64_t saved = 0, replicated = 0;
    f.bits = bits && f.in_world && g_reg_replicated >= 0 && g_reg_saved >= 0 &&
             seh_copy(&saved, reinterpret_cast<const void*>(registry + g_reg_saved + (index >> 6) * 8), 8) &&
             seh_copy(&replicated, reinterpret_cast<const void*>(registry + g_reg_replicated + (index >> 6) * 8), 8);
    f.saved = (saved >> (index & 63)) & 1;
    f.replicated = (replicated >> (index & 63)) & 1;
    return f;
}

uint32_t facts_flags(const Facts& f) {
    return (f.attribute ? KILN_WORLD_WROTE_ATTRIBUTE : 0u) |
           (f.bits ? KILN_WORLD_WROTE_BITS_KNOWN | (f.saved ? KILN_WORLD_WROTE_SAVED : 0u) | (f.replicated ? KILN_WORLD_WROTE_REPLICATED : 0u) : 0u);
}

// The listed types' facts.
void read_facts(uintptr_t world, bool bits) {
    for (const auto& type : g_types.snapshot()) {
        const Facts f = facts_of(world, type.hash, bits);
        g_types.set_facts(type.hash, f.size, f.attribute, f.bits, f.saved, f.replicated);
    }
}

// The catalog of every component type of this world, with the game's writers the scan found: write_info answers from
// it on any thread, never from the world itself.
void publish_catalog(uintptr_t world, std::map<uint32_t, CatalogEntry> catalog, bool bits, uint64_t epoch) {
    std::vector<uint32_t> hashes;
    if (const uintptr_t map = components_map(world)) map_each_u16(map, [&](uint32_t key, uint16_t) { hashes.push_back(key); });
    for (const auto& [hash, entry] : catalog) hashes.push_back(hash);  // a written type the map does not hold: its size still
    std::sort(hashes.begin(), hashes.end());
    hashes.erase(std::unique(hashes.begin(), hashes.end()), hashes.end());
    for (uint32_t hash : hashes) {
        const Facts f = facts_of(world, hash, bits);
        CatalogEntry& entry = catalog[hash];
        entry.size = f.size;
        entry.flags = (entry.flags & KILN_WORLD_WROTE_GAME_WRITES) | facts_flags(f);
    }
    const size_t types = catalog.size();
    g_catalog.publish(std::make_shared<const WriteCatalog::Map>(std::move(catalog)), epoch, bits);
    KW_D("tracked writes: catalog of %zu component type(s) published", types);
}

// At a world's setup: the game's writers, sizes and attributes now (the bits wait for the first live step).
void rescan(uintptr_t world) {
    read_facts(world, false);
    auto scan = scan_game_writers(world);
    {
        std::lock_guard lock(g_scan_mutex);
        g_scan = scan;
    }
    publish_catalog(world, std::move(scan), false, g_epoch.load());
    g_bits_due.store(true);
}

// The world's first live step, tick thread: the save and replication bits, for the listed types and the catalog.
void read_bits(uintptr_t world) {
    const uint64_t epoch = g_epoch.load();
    read_facts(world, true);
    std::map<uint32_t, CatalogEntry> scan;
    {
        std::lock_guard lock(g_scan_mutex);
        scan = g_scan;
    }
    if (g_epoch.load() != epoch || g_world.load() != world) return;  // another world began meanwhile: its setup publishes
    publish_catalog(world, std::move(scan), true, epoch);
    log_listed();
}

void deliver(WriteJob& job) {
    // an old path's tracked write of CurrentTransform (World.Write*, SetTransformScale, a native write_submit): the
    // Gate's frame fields it changed, noted under its owner (gate_frame.cpp; the Gate's own writes are kiln.world's)
    if (job.status == KILN_WORLD_WRITE_DONE) gate_frame_count_write(job.owner, job.component);  // frame[world].trackedWrites
    if (job.status == KILN_WORLD_WRITE_DONE && job.read && job.component == kCurrentTransformHash)
        gate_frame_note_write(job.owner, job.entity, job.change ? 0 : job.offset, job.before.data(), job.after.data(),
                              static_cast<uint32_t>(std::min(job.before.size(), job.after.size())), job.mod);
    if (!job.callback) return;
    KilnWorldWriteResult r{};
    r.size = sizeof r;
    r.status = job.status;
    r.ticket = job.ticket;
    r.entity = job.entity;
    r.component = job.component;
    r.offset = job.offset;
    r.length = job.length;
    r.component_size = job.component_size;
    r.flags = job.out_flags;
    r.steps = job.steps;
    r.writers = job.writers;
    r.before = job.read ? job.before.data() : nullptr;
    r.after = job.read ? job.after.data() : nullptr;
    r.reason = kstr(job.reason);
    unsigned long code = 0;
    if (!seh_write_cb(job.callback, &r, job.user, &code))
        KW_E("tracked writes: a result callback faulted (0x%08lx) for ticket %llu", code, static_cast<unsigned long long>(job.ticket));
}

}  // namespace

bool writes_available() {
    WriteDeps d;
    d.programs = F.programs;
    d.write_other = F.write_other;
    d.read_other = F.read_other && gf::world::readOther::is_resolved();
    d.names = F.names;
    d.job_storage = L.job_storage;
    return write_deps_ok(d);
}

void writes_resolve() {
    if (g_api->feature(kstr("world.component_bits"))) {
        int64_t value = -1;
        if (g_api->constant(kstr("world/registry.replicated"), &value) == KILN_OK) g_reg_replicated = value;
        value = -1;
        if (g_api->constant(kstr("world/registry.saved"), &value) == KILN_OK) g_reg_saved = value;
    }
}

std::vector<std::string> writes_declare(const std::string& who, const std::vector<std::string>& names) {
    return g_types.add(who, names);
}

// A new server world, before g_world names it: the requests and the catalog of the previous one are not its. Requests
// that have not run end; write_info answers "not ready" until this world's catalog is published.
void writes_world_changing() {
    const uint64_t epoch = g_epoch.fetch_add(1) + 1;
    g_queue.drop_stale(epoch, g_internal_runs.load());
    g_gate_queue.drop_stale(epoch, g_internal_runs.load());
    gate_frame_world_changing();  // the Gate's frame writes that wait for room name the old world's entities too
}

void writes_refuse_list(const std::string& mod, const std::string& why) { g_types.refuse_list(mod, why); }

// A server world is about to register its programs: on the first one the names the program takes and the write program
// itself (once), then what the game's own programs write and the catalog. Server thread, inside the world setup, after
// writes_world_changing, before register_into.
void writes_before_world(uintptr_t world) {
    if (!writes_available()) return;
    if (g_types.count() == 0) {
        rescan(world);  // write_info still answers what a mod would get if it listed a type
        return;
    }
    if (!g_made) {
        g_made = true;
        const uintptr_t map = components_map(world);
        g_types.admit(map ? std::function<bool(uint32_t)>([map](uint32_t hash) { return map_find_u16(map, hash, nullptr); })
                          : std::function<bool(uint32_t)>());
        const auto names = g_types.program_names();
        std::vector<KilnStr> other;
        for (const auto& name : names) other.push_back(kstr(name));
        const KilnStr registry = kstr(kAttributeRegistry);
        const KilnStr spawn_time = kstr(kSpawnTime);
        // The generation: without SpawnTime in this world every request is "without a generation" (write_queue.h).
        g_generations.store(map && map_find_u16(map, spawn_time_hash(), nullptr));
        KilnProgramDesc d{};
        d.size = sizeof d;
        // its slots come from each world's type indices, never from name order (verify checks them in that world)
        d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY | KILN_PROGRAM_WORLD_SLOTS;
        d.name = kstr(kWriteProgramName);
        d.update = &writes_update;
        if (gf::items::attrChanged::is_resolved()) {
            d.singletons_read = KilnNames{&registry, 1, 0};
            d.singletons_read_optional = 1;  // without it the program still runs; attributes then get no formulas
        }
        d.other_write = KilnNames{other.data(), static_cast<uint32_t>(other.size()), 0};
        if (g_generations.load()) d.other_read = KilnNames{&spawn_time, 1, 0};
        if (register_program(g_owner, &d, &g_program, false) != KILN_OK) {
            KW_E("tracked writes: program %s could not be made; World.Write is off", kWriteProgramName);
            g_types.set_program(false, true);
            return;
        }
        program_set_prune(g_program, [](std::string_view name) { g_types.set_unknown(name); });
    }
    rescan(world);
}

// After register_into: the names follow the program's state.
void writes_after_world() {
    if (!g_program) return;
    KilnProgramInfo info{};
    info.size = sizeof info;
    const bool active = program_info(g_program, &info) == KILN_OK && info.state == KILN_PROGRAM_ACTIVE;
    g_verified.store(false);
    g_types.set_program(active, !active || g_broken.load());
    uint32_t declared = 0, refused = 0;
    g_types.counts(&declared, &refused);
    if (active) KW_I("tracked writes: %u component type(s) can be written, %u listed name(s) refused", declared, refused);
    else KW_E("tracked writes: program %s was not registered (state %u); World.Write is off", kWriteProgramName, info.state);
}

uint32_t writes_capability() { return writes_available() ? KILN_WORLD_CAP_TRACKED_WRITES : 0; }

// Inside this thread's write-program update (the Gate's frame holds, gate_frame.cpp): one read-modify-write of
// `component` now, through the update's tracked path, as a queued request's run would do it. False: not inside an update.
bool writes_now(uint32_t entity, uint32_t component, KilnWorldChangeFn change, void* user, uint32_t* status) {
    if (!t_in_writes || !t_now || !change || !entity) return false;
    *status = KILN_WORLD_WRITE_DROPPED;
    if (g_broken.load(std::memory_order_relaxed) || !prepare(*t_now)) return true;
    WriteJob job;
    job.owner = g_owner;
    job.entity = entity;
    job.component = component;
    job.change = change;
    job.user = user;
    job.epoch = g_epoch.load();
    WriteType type;
    uint32_t state = 0;
    const bool known = g_types.lookup({}, component, &type, &state);
    t_now->store->before_size = 0;
    write_run(job, known ? &type : nullptr, state, *t_now->store);
    if (job.status == KILN_WORLD_WRITE_DONE && known) tell_changes(job, type, *t_now->store);
    *status = job.status;
    return true;
}

// The synchronous pair counterpart: both components use this update's tracked access.
bool writes_now_pair(uint32_t entity, uint32_t component_a, uint32_t component_b, WritePairChangeFn change,
                     void* user, uint32_t* status) {
    if (!t_in_writes || !t_now || !change || !entity) return false;
    *status = KILN_WORLD_WRITE_DROPPED;
    if (g_broken.load(std::memory_order_relaxed) || !prepare(*t_now)) return true;
    WritePairJob job;
    job.owner = g_owner;
    job.entity = entity;
    job.component_a = component_a;
    job.component_b = component_b;
    job.change = change;
    job.user = user;
    job.epoch = g_epoch.load();
    WriteType a, b;
    uint32_t state_a = 0, state_b = 0;
    const bool known_a = g_types.lookup({}, component_a, &a, &state_a);
    const bool known_b = g_types.lookup({}, component_b, &b, &state_b);
    EngineStore& store = *t_now->store;
    store.before_size = 0;
    write_run_pair(job, known_a ? &a : nullptr, state_a, known_b ? &b : nullptr, state_b, store);
    store.before_size = 0;
    if (job.status == KILN_WORLD_WRITE_DONE) {
        WriteJob changed;
        changed.owner = job.owner;
        changed.entity = job.entity;
        changed.mod = job.mod;
        tell_pair_component(changed, a, job.before_a, job.after_a, store);
        tell_pair_component(changed, b, job.before_b, job.after_b, store);
    }
    *status = job.status;
    return true;
}

namespace {
KilnResult submit_into(WriteQueue& queue, KilnOwner owner, const KilnWorldWriteRequest* r, uint64_t* out);
}

KilnResult KILN_CALL write_submit(KilnOwner owner, const KilnWorldWriteRequest* r, uint64_t* out) {
    return submit_into(g_queue, owner, r, out);
}

// The Gate's frame binder (gate_frame.cpp): the same request into the Gate's own queue (run after the old paths')
KilnResult gate_write_submit(const KilnWorldWriteRequest* r, uint64_t* out) { return submit_into(g_gate_queue, g_owner, r, out); }

// Internal pair jobs share the Gate queue's existing bounds, ordering, lifetime rules and ticket accounting.
KilnResult gate_write_submit_pair(uint32_t entity, uint32_t component_a, uint32_t component_b, WritePairChangeFn change,
                                  KilnWorldWriteFn done, void* user, uint64_t* ticket) {
    if (ticket) *ticket = 0;
    if (!entity || !component_a || !component_b || !change) return KILN_ERR_INVALID_ARGUMENT;
    if (!writes_available()) return KILN_ERR_UNAVAILABLE;
    if (t_in_writes || t_in_program || !g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_changes_asked.exchange(true)) g_changes.store(kiln_component_changes_find(g_api), std::memory_order_release);
    WriteJob job = write_pair_job(g_owner, entity, component_a, component_b, change, done, user);
    const uint64_t step = g_internal_runs.load(std::memory_order_relaxed);
    job.epoch = g_epoch.load();
    if (g_generations.load()) {
        uint32_t size = 0;
        const void* p = component(job.entity, spawn_time_hash(), &size);
        job.has_generation = p && size == 8 && seh_copy(&job.generation, p, 8);
    }
    uint32_t incarnation = 0;
    const Incarnation answer = incarnation_now(job.entity, &incarnation);
    if (answer == Incarnation::Named) job.incarnation = incarnation;
    for (uint32_t hash : {component_a, component_b}) {
        WriteType type;
        uint32_t state = 0;
        const bool known = g_types.lookup(job.mod, hash, &type, &state);
        if (g_broken.load()) state = KILN_WORLD_WRITES_OFF;
        if (state != KILN_WORLD_WRITES_READY) {
            const bool never = state == KILN_WORLD_WRITES_OFF || state == KILN_WORLD_WRITES_PENDING;
            job.status = never ? KILN_WORLD_WRITE_DROPPED : KILN_WORLD_WRITE_NOT_DECLARED;
            job.reason = write_refusal(state, known ? std::string_view(type.name) : std::string_view(), job.mod);
            if (state == KILN_WORLD_WRITES_LIST_REFUSED) job.reason += ": " + g_types.list_refusal(job.mod);
            return g_gate_queue.reject(std::move(job), step, ticket);
        }
    }
    if (answer == Incarnation::Busy) return unanswered(g_gate_queue, std::move(job), step, ticket);
    return g_gate_queue.submit(std::move(job), step, ticket);
}

namespace {
KilnResult submit_into(WriteQueue& queue, KilnOwner owner, const KilnWorldWriteRequest* r, uint64_t* out) {
    if (out) *out = 0;
    if (!r || r->size < sizeof(KilnWorldWriteRequest) || !r->entity || !r->component) return KILN_ERR_INVALID_ARGUMENT;
    if ((r->data == nullptr) == (r->change == nullptr)) return KILN_ERR_INVALID_ARGUMENT;
    if (r->data && (r->length == 0 || r->length > kWriteMaxBytes)) return KILN_ERR_INVALID_ARGUMENT;
    if (r->flags & ~static_cast<uint32_t>(KILN_WORLD_WRITE_WHOLE | KILN_WORLD_WRITE_VERIFY)) return KILN_ERR_INVALID_ARGUMENT;
    if (r->mod_id.len > 64) return KILN_ERR_INVALID_ARGUMENT;
    if (!writes_available()) return KILN_ERR_UNAVAILABLE;
    // Between two steps, on the tick thread: the entity (and its generation) is read as the next update will find it.
    if (t_in_writes || t_in_program || !g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_changes_asked.exchange(true)) g_changes.store(kiln_component_changes_find(g_api), std::memory_order_release);
    WriteJob job;
    job.owner = owner;
    job.entity = r->entity;
    job.component = r->component;
    job.flags = r->flags;
    job.change = r->change;
    job.callback = r->callback;
    job.user = r->user;
    job.mod = std::string(sv(r->mod_id));
    if (r->data) {
        job.offset = r->offset;
        job.length = r->length;
        job.data.resize(r->length);
        if (!seh_copy(job.data.data(), r->data, r->length)) return KILN_ERR_INVALID_ARGUMENT;
    }
    const uint64_t step = g_internal_runs.load(std::memory_order_relaxed);
    job.epoch = g_epoch.load();
    if (g_generations.load()) {
        uint32_t size = 0;
        const void* p = component(job.entity, spawn_time_hash(), &size);
        job.has_generation = p && size == 8 && seh_copy(&job.generation, p, 8);
    }
    uint32_t incarnation = 0;
    const Incarnation answer = incarnation_now(job.entity, &incarnation);
    if (answer == Incarnation::Named) job.incarnation = incarnation;
    WriteType type;
    uint32_t state = 0;
    const bool known = g_types.lookup(job.mod, job.component, &type, &state);
    if (g_broken.load()) state = KILN_WORLD_WRITES_OFF;
    if (state != KILN_WORLD_WRITES_READY) {
        // Known now: it needs no program, only its delivery. PENDING: no server world registered the program yet, so
        // no entity id can be one of its entities.
        const bool never = state == KILN_WORLD_WRITES_OFF || state == KILN_WORLD_WRITES_PENDING;
        job.status = never ? KILN_WORLD_WRITE_DROPPED : KILN_WORLD_WRITE_NOT_DECLARED;
        job.reason = write_refusal(state, known ? std::string_view(type.name) : std::string_view(), job.mod);
        if (state == KILN_WORLD_WRITES_LIST_REFUSED) job.reason += ": " + g_types.list_refusal(job.mod);
        return queue.reject(std::move(job), step, out);
    }
    if (answer == Incarnation::Busy) return unanswered(queue, std::move(job), step, out);
    return queue.submit(std::move(job), step, out);
}
}  // namespace

KilnResult KILN_CALL write_cancel(uint64_t ticket) {
    // Between steps no update of the write program runs, so what is cancelled here is not being run right now.
    if (t_in_writes || !g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    return g_queue.cancel(ticket) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL write_info(KilnStr mod_id, uint32_t component, KilnWorldWriteInfo* out) {
    if (!out || out->size < sizeof(KilnWorldWriteInfo)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    if (!writes_available()) {
        out->state = KILN_WORLD_WRITES_OFF;
        return KILN_OK;
    }
    WriteType type;
    uint32_t state = 0;
    const bool known = g_types.lookup(sv(mod_id), component, &type, &state);
    out->state = g_broken.load() && known ? static_cast<uint32_t>(KILN_WORLD_WRITES_OFF) : state;
    // What the running world knows of the type, listed or not: from the catalog published for that world (tagged with
    // it), never from the world itself. A catalog of another world (a new one is being set up), or none: not ready.
    CatalogEntry entry;
    switch (g_catalog.find(g_epoch.load(), component, &entry)) {
        case WriteCatalog::Answer::NotReady:
            out->flags = KILN_WORLD_INFO_NOT_READY;
            return KILN_OK;
        case WriteCatalog::Answer::Absent: {
            const Facts f = type_facts(component);  // not in the world's map: what kiln.types says of it, nothing more
            out->component_size = f.size;
            out->flags = f.attribute ? static_cast<uint32_t>(KILN_WORLD_WROTE_ATTRIBUTE) : 0u;
            return KILN_OK;
        }
        case WriteCatalog::Answer::Found:
            break;
    }
    out->writers = entry.writers;
    out->init_writers = entry.init_writers;
    out->component_size = entry.size;
    out->flags = entry.flags;
    std::snprintf(out->writer_names, sizeof out->writer_names, "%s", entry.writer_names.c_str());
    return KILN_OK;
}

KilnResult KILN_CALL write_status(KilnWorldWriteStatus* out) {
    if (!out || out->size < sizeof(KilnWorldWriteStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    KilnProgramInfo info{};
    info.size = sizeof info;
    // Not made yet (it is made when the first server world registers its programs): it waits, like a pending program.
    out->program = !g_made ? static_cast<uint32_t>(KILN_PROGRAM_PENDING)
                 : g_program && program_info(g_program, &info) == KILN_OK ? info.state : static_cast<uint32_t>(KILN_PROGRAM_REFUSED);
    if (g_broken.load()) out->program = KILN_PROGRAM_FAULTED;
    out->available = writes_available();
    out->running = out->program == KILN_PROGRAM_ACTIVE && g_verified.load() && now_ms() - g_last_update_ms.load() < 2000;
    out->attributes = gf::items::attrChanged::is_resolved() && program_types() != nullptr;
    out->bits = g_reg_replicated >= 0 && g_reg_saved >= 0;
    g_types.counts(&out->declared, &out->refused);
    out->pending = static_cast<uint32_t>(g_queue.waiting());
    const WriteCounters c = g_queue.counters();
    out->submitted = c.submitted;
    out->written = c.written;
    out->unchanged = c.unchanged;
    out->failed = c.failed;
    out->updates = g_updates.load();
    return KILN_OK;
}

// A native service's own list, before the first server world registers its programs (kiln_plugin_main or on_ready).
KilnResult KILN_CALL write_declare(KilnOwner, KilnStr who, const KilnStr* names, uint32_t count) {
    if (!names || count == 0 || count > kWriteMaxPerMod || who.len == 0 || who.len > 64) return KILN_ERR_INVALID_ARGUMENT;
    if (!writes_available() || g_made) return KILN_ERR_UNAVAILABLE;
    std::vector<std::string> list;
    for (uint32_t i = 0; i < count; ++i) list.emplace_back(sv(names[i]));
    const auto refused = g_types.add(std::string(sv(who)), list);
    for (const auto& name : refused) KW_W("tracked writes: %.*s lists '%s', which is not a component name", static_cast<int>(who.len), who.ptr, name.c_str());
    return refused.empty() ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}

void writes_owner_retire(KilnOwner owner) { g_queue.drop_owner(owner); }

// Tick thread, Pre: owners that went away, requests whose program does not run, then the results.
void writes_pre(const KilnTickInfo*) {
    static std::chrono::steady_clock::time_point next_probe{};
    const auto now = std::chrono::steady_clock::now();
    auto alive = [](KilnOwner owner) { return owner == g_owner || g_api->post(owner, &owner_probe, nullptr) != KILN_ERR_REVOKED; };
    if (g_world_live.load(std::memory_order_relaxed) && g_bits_due.exchange(false)) read_bits(g_world.load());
    if (now >= next_probe) {
        next_probe = now + std::chrono::seconds(1);
        for (KilnOwner owner : g_queue.owners())
            if (!alive(owner)) g_queue.drop_owner(owner);
    }
    // Requests that wait for a run or for their check, with no update of the program for 10 s: the world stopped.
    const int64_t t = now_ms();
    const bool stalled = g_watchdog.stalled(g_queue, t, g_last_update_ms.load());
    const bool gate_stalled = g_gate_watchdog.stalled(g_gate_queue, t, g_last_update_ms.load());
    const std::string why = g_broken.load() ? write_refusal(KILN_WORLD_WRITES_OFF, {}, {})
                                            : std::string("the write program did not run for 10 s (no server world runs)");
    if (g_broken.load() || stalled) g_queue.drop_waiting(why, g_internal_runs.load());
    if (g_broken.load() || gate_stalled) g_gate_queue.drop_waiting(why, g_internal_runs.load());
    // A result is never delivered into an owner that unloaded since it asked, nor after a callback of this batch
    // cancelled it or unloaded its owner: both are asked again right before each callback.
    auto done = g_queue.drain(kWriteDeliverPerPre);
    write_deliver(g_queue, done, alive, [](WriteJob& job) { deliver(job); });
    // the Gate's frame writes (kiln.world's own owner: always alive) after the old paths', in their own share of a Pre
    auto gate_done = g_gate_queue.drain(kWriteDeliverPerPre);
    write_deliver(g_gate_queue, gate_done, alive, [](WriteJob& job) { deliver(job); });
}

}  // namespace kw
