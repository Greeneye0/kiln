// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: the Gate's frame back-end and frame kind; component reads, tracked writes, CAS, programs and wraps are its engine side: gate_frame.h)
// kiln.world internals shared by the service's translation units. Engine facts (offsets, signatures) are resolved
// from sigdb/symbols/server.d/world.json; docs/re/world.md has the evidence for each.
#pragma once
#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>
#include <functional>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"
#include "services/kiln_world_travel.h"
#include "wait_core.h"

namespace kw {

extern const KilnApi* g_api;
extern KilnOwner g_owner;

void logf(int level, const char* fmt, ...);
#define KW_E(...) ::kw::logf(KILN_LOG_ERROR, __VA_ARGS__)
#define KW_W(...) ::kw::logf(KILN_LOG_WARN, __VA_ARGS__)
#define KW_I(...) ::kw::logf(KILN_LOG_INFO, __VA_ARGS__)
#define KW_D(...) ::kw::logf(KILN_LOG_DEBUG, __VA_ARGS__)

inline KilnStr kstr(std::string_view s) { return KilnStr{s.data(), s.size()}; }
inline std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }

uint32_t fnv1a(std::string_view s, uint32_t h = 0x811c9dc5u);
uint32_t component_hash(std::string_view name);  // "keen::ecs::" + name unless it contains "::"

// ---- engine types (layouts verified on svn 1285601, see docs/re/world.md) ----
struct NameRef {
    const char* s;
    uint64_t n;
};
struct NameListE {
    const NameRef* p;
    uint64_t n;
};
// keen ECS program descriptor (0x188 bytes); field offsets are checked against sigdb captures at boot.
struct EngineDesc {
    NameRef name;                                                      // 0x000
    void (*update)(void* ctx);                                         // 0x010
    NameListE tpl, tpl_opt, read, read_opt, write, write_opt, add, rem; // 0x018..0x097
    NameListE sys_read;                                                // 0x098
    uint64_t sys_read_opt;                                             // 0x0A8
    NameListE sys_write;                                               // 0x0B0
    uint64_t sys_write_opt, sys_write_parallel;                        // 0x0C0, 0x0C8
    NameListE other_tpl, other_read, other_write, other_write_unser;   // 0x0D0..0x10F
    NameListE with, without, any_of, all_write, all_read;              // 0x110..0x15F
    NameListE events_in, events_out;                                   // 0x160, 0x170
    uint32_t flags;                                                    // 0x180
    uint32_t interval;                                                 // 0x184
};
static_assert(sizeof(EngineDesc) == 0x188);
static_assert(offsetof(EngineDesc, sys_read) == 0x98 && offsetof(EngineDesc, sys_write) == 0xB0);
static_assert(offsetof(EngineDesc, other_tpl) == 0xD0 && offsetof(EngineDesc, with) == 0x110);
static_assert(offsetof(EngineDesc, events_in) == 0x160 && offsetof(EngineDesc, flags) == 0x180);

struct ProgramCtx {  // the engine's ProgramContext
    uint8_t* job;
    uint32_t index;   // entities iterated so far in this slice (iter_next count)
    uint32_t pad;
};
struct Slice {
    const void* ptr;
    uint64_t size;
};

// Generic keen hash map field offsets (relative to the map) and a few map bases.
struct MapFields {
    int64_t bits = -1, cap = -1, keys = -1, values = -1, count = -1;
    bool ok() const { return bits >= 0 && cap >= 0 && keys >= 0 && values >= 0 && count >= 0; }
};

struct Layout {
    int64_t world_storage = -1, storage_kind = -1;
    int64_t programs_count = -1, programs_max = -1, programs_table = -1, programs_stride = -1;
    int64_t entry_flags = 0x20, entry_id = 8, may_finalize = -1;
    int64_t job_entity_list = -1, job_entity_count = -1, ctx_index = 8;
    int64_t job_tpl_count = -1, job_read_count = -1, job_write_count = -1, job_singletons = -1,
            singletons_count = -1, job_other_tpl_count = -1, job_other_count = -1, job_events_in_count = -1,
            job_events_out_count = -1;
    int64_t job_cmdbuf = -1, cmdbuf_queue = -1, job_storage = -1;
    int64_t rec_hashes = -1, rec_sizes = -1, rec_data = -1;
    int64_t reg_components = -1, reg_templates = -1, reg_singletons = -1, reg_events = -1;  // map bases in the registry
    MapFields map;
    int64_t storage_entities = -1, entity_layout = -1;
    int64_t entity_id = -1;  // u32 entity id in an entity record (spawn/record.id): a record names the entity it is of
    // the template of an entity record (spawn/record.template), and in it the values it gives an entity: {entries,
    // count}, an entry 1 << shift bytes {u16 component number, .., the value's address at +8}
    int64_t entity_template = -1, template_values = -1, template_value_shift = -1;
    int64_t tp_applied = -1, tp_find_ground = -1, tp_target_entity = -1, tp_add_size = -1, tp_remove_size = -1;
    int64_t actor_state = -1;
    // the engine's slice record that types/ProgramRunner runs (world.slice_record): its program-table entry, archetype
    // layout and first/end rows
    int64_t slice_entry = -1, slice_layout = -1, slice_first = -1, slice_end = -1;
};
extern Layout L;

struct Features {
    bool programs = false, names = false, singletons = false, events = false, queue = false, write = false,
         read_other = false, write_other = false, entities = false, find = false, teleport = false, dead = false;
};
extern Features F;

// ---- world state ----
extern std::atomic<uintptr_t> g_world;         // server world (set by the program-registration hook)
extern std::atomic<uint64_t> g_internal_runs;  // updates of kiln.world's own program
extern std::atomic<bool> g_world_live;         // our program ran during the previous step
extern thread_local bool t_in_program;         // inside a Kiln program update on this thread

// The one question every KILN_WORLD_STOPPING handler of kiln.world asks (the wrap drain, the client-world programs' stop):
// were this world kind's jobs drained by the engine before STOPPING, or is there only the handler's own bounded wait?
// The core answers it with its capability rows world.stop_drain.server / .client / .prediction (since 0.2.0-dev.29,
// native/core/src/tick_drain.h): available = the core ran the game's WaitWorldJobs on the world (the prediction world:
// on the client world it stops with) before dispatching STOPPING. engine is false for an unavailable row and for a core
// without the rows. text: a few words for a log line or a capability text ("the engine drains the world's jobs first
// (world.stop_drain.client)" / "a bounded wait (2000 ms) only (...)"); wait_ms is the handler's own bound, for the
// words only. Any thread. Call it without kiln.world's own locks held: kiln.caps may call its subscribers on this
// thread.
struct StopDrain {
    bool engine = false;
    std::string text;
};
StopDrain world_stop_drain(uint32_t kind, uint32_t wait_ms);

inline uintptr_t registry_of(uintptr_t world) {
    return *reinterpret_cast<const uintptr_t*>(world + L.world_storage);
}
inline uintptr_t storage_of(uintptr_t world) { return world + static_cast<uintptr_t>(L.world_storage); }

// Keen hash map lookups (u32 keys used as-is: components, singletons, events). Bounded; return false when absent.
bool map_find_u16(uintptr_t map, uint32_t key, uint16_t* value);
// Every key of such a map with its value, in slot order (the server thread, inside a world's setup).
void map_each_u16(uintptr_t map, const std::function<void(uint32_t key, uint16_t value)>& fn);

// ---- guarded calls (seh.cpp; no C++ objects with destructors in those frames) ----
struct SehFault {
    unsigned long code = 0;
    uintptr_t rip = 0;
    uintptr_t access_addr = 0;
    uint32_t access_kind = 0;  // 0 = read, 1 = write, 8 = exec (valid when has_access)
    bool has_access = false;
};
bool seh_each(KilnProgramEachFn fn, KilnProgramCtx* ctx, uint64_t* iter, KilnEntity e, void* user, unsigned long* code);
bool seh_update(KilnProgramUpdateFn fn, KilnProgramCtx* ctx, void* user, unsigned long* code);
bool seh_teleport_cb(KilnTeleportFn fn, const KilnTeleportResult* r, void* user, unsigned long* code);
bool seh_call(void (*fn)(void*), void* ctx, unsigned long* code);  // fn(ctx) under the structured-exception guard
bool seh_call_detail(void (*fn)(void*), void* ctx, SehFault* fault);  // fn(ctx) capturing code, RIP and fault address
bool seh_read_u64(uintptr_t address, uint64_t* out);
extern std::atomic<bool> g_queue_broken;  // QueuePush faulted once: no more pushes (a half-written record may exist)

// ---- lifetime.cpp: the entity lifetime ledger (world.entity_incarnation; lifetime_ledger.h) ----
void lifetime_init(bool world_events);  // paired observers on a qualified build with world-stop coverage
void lifetime_publish();         // kiln_plugin_main, after the table: kiln.internal.world.lifetime
void lifetime_ready();           // on_ready: the capability row world.entity_incarnation
void lifetime_pre();             // revoke the row if a lifetime observer stopped
void lifetime_world_stopping(const KilnWorldEvent& event);  // release only the stopping world's storage
// nullptr when the ledger covers the server world's entities now; else why not (a static string)
const char* lifetime_refusal();
// A qualified ledger lost coverage permanently. Distinct from never starting on an unqualified lab build.
bool lifetime_suspended();
// Any thread, no lock, bounded: the entity's incarnation in the server world now. KILN_OK: *incarnation is it;
// KILN_ECS_ERR_BUSY: no answer now (a ledger writer mid-section on another thread; neither it nor another entity); any
// other: none.
KilnResult lifetime_current(KilnEntity entity, uint32_t* incarnation);
uint32_t KILN_CALL t_client_incarnation(KilnOwner owner, KilnEntity entity);
void client_lifetime_retire(KilnOwner owner);

// ---- programs.cpp ----
bool programs_init();                      // install the RegisterAllPrograms hook
bool programs_step_ran(uint64_t runs);
void programs_after_first_step(uintptr_t world);
KilnResult register_program(KilnOwner owner, const KilnProgramDesc* desc, KilnHandle* out, bool internal);
int32_t program_slot(KilnHandle h, int32_t kind, KilnStr name);
KilnResult program_info(KilnHandle h, KilnProgramInfo* out);
uint32_t programs_registered();
uint32_t program_quota();  // kiln.world's own quota of programs (64 since 0.2.0-dev.29)
struct ProgramLedger {
    uint32_t taken = 0, active = 0;  // slots held; of them, in active use
    uint32_t kept = 0;               // free slots kept for Kiln's late programs not made yet (the write program, kiln#364)
    std::vector<uintptr_t> descs;    // the descriptors of Kiln's programs (sorted): its entries in a world's table
};
ProgramLedger program_ledger();
bool program_budget_register();  // kiln.world.budget (program_budget.cpp), after kiln.world's own table
uint32_t engine_program_count(uintptr_t world);
KilnResult iter_begin(KilnProgramCtx* ctx, uint64_t* iter, uint32_t size);
bool iter_next(KilnProgramCtx* ctx, uint64_t* iter, uint32_t size);
KilnEntity current_entity(KilnProgramCtx* ctx);
void* command_buffer(KilnProgramCtx* ctx);
void* queue_push(KilnProgramCtx* ctx, uint8_t kind, uint32_t size, KilnEntity entity);
KilnResult queue_add(KilnProgramCtx* ctx, KilnEntity entity, uint32_t hash, const void* data, uint32_t size);
KilnResult queue_remove(KilnProgramCtx* ctx, KilnEntity entity, uint32_t hash);
void mark_written(KilnProgramCtx* ctx, const uint64_t* write_record);
const void* read_other(KilnProgramCtx* ctx, uint64_t accessor, KilnEntity entity, uint32_t* out_size);

void* write_other(KilnProgramCtx* ctx, uint64_t accessor, KilnEntity entity, uint32_t* out_size);
KilnResult unregister_program(KilnHandle program);
void programs_reap_owners();
void boot_programs_init();
KilnResult KILN_CALL program_reservation(KilnStr mod, KilnStr key, char* text, uint32_t capacity, uint32_t* out_size);
KilnResult reserve_program(const std::string& mod, const std::string& key, const KilnProgramDesc* desc);
KilnResult KILN_CALL bind_program(KilnOwner owner, KilnStr mod, KilnStr key, KilnProgramEachFn each, void* user, KilnHandle* out);
uint32_t KILN_CALL program_capabilities();
KilnResult KILN_CALL program_events(KilnProgramCtx* ctx, KilnStr name, KilnProgramEventFn callback, void* user);
KilnResult KILN_CALL program_emit(KilnProgramCtx* ctx, KilnStr name, const void* data, uint32_t size);
bool seh_copy(void* out, const void* source, size_t size);
const KilnTypesApi* program_types();  // kiln.types, or null
// A program that asked for it is registered without the other-write names the world does not know (each reported to
// `removed`), instead of being refused whole. Before the first server world registers.
using ProgramPrunedFn = void (*)(std::string_view name);
void program_set_prune(KilnHandle program, ProgramPrunedFn removed);

// ---- programs.cpp: Kiln programs in a client's client world and prediction storage (since 0.2.0-dev.29) ----
// Which worlds a program is for (a boot reservation's "world"): bit (1 << KILN_WORLD_*).
constexpr uint32_t kWorldBitServer = 1u << KILN_WORLD_SERVER, kWorldBitPrediction = 1u << KILN_WORLD_PREDICTION,
                   kWorldBitClient = 1u << KILN_WORLD_CLIENT;
// boot: world.programs.client's inputs (a client, the RegisterAllPrograms hook, the maps, world.lifecycle, the client
// world's tick and world events); reports the row. Before boot_programs_init (its reservations need to know).
void programs_client_init(bool client_tick, bool world_events);
bool programs_client_on();                                // world.programs.client is available
bool in_client_program();  // a Kiln client or prediction program's call runs on this thread (0.2.0-dev.29)
void programs_client_pre(const KilnTickInfo* tick);       // the client world's Pre (main thread)
void programs_world_event(const KilnWorldEvent* event);   // a world starts or stops
KilnResult reserve_program_world(const std::string& mod, const std::string& key, const KilnProgramDesc* desc, uint32_t worlds, uint32_t declared_worlds = 0);
// kiln.world.budget's program_refusal: boot_programs.cpp reserves through reserve_boot_program, which keeps why it was
// refused, and notes what it drops or cannot read itself (key "": the mod's whole kiln.programs.json). `worlds`:
// kWorldBit*, the worlds it is refused for.
KilnResult reserve_boot_program(const std::string& mod, const std::string& key, const KilnProgramDesc* desc, uint32_t worlds, uint32_t declared_worlds);
void note_refusal(const std::string& mod, const std::string& key, uint32_t worlds, const std::string& why);
KilnResult KILN_CALL program_refusal(KilnStr mod, KilnStr key, uint32_t kind, char* text, uint32_t capacity, uint32_t* out_size);
KilnResult KILN_CALL register_program_world(KilnOwner owner, uint32_t kind, const KilnProgramDesc* desc, KilnHandle* out);
KilnResult KILN_CALL program_world_state(KilnHandle program, uint32_t kind, int32_t* state, KilnStr* reason);
KilnResult KILN_CALL bind_program_world(KilnOwner owner, KilnStr mod, KilnStr key, uint32_t kind, KilnProgramEachFn each,
                                        KilnProgramUpdateFn update, void* user, KilnHandle* out);
KilnResult KILN_CALL unbind_program_world(KilnHandle binding);

// ---- writes.cpp: tracked writes (kiln.world v3) ----
bool writes_available();
void writes_resolve();
void writes_owner_retire(KilnOwner owner);
std::vector<std::string> writes_declare(const std::string& who, const std::vector<std::string>& names);  // refused names
void writes_world_changing();               // a new server world, before g_world names it
void writes_refuse_list(const std::string& mod, const std::string& why);  // boot: the mod's "writes" was not read
inline constexpr const char* kWriteProgramName = "kiln_world_writes";  // programs.cpp keeps a slot for it
void writes_before_world(uintptr_t world);  // server thread, before Kiln's programs register into a new server world
void writes_after_world();                  // after they registered
void writes_pre(const KilnTickInfo* tick);  // tick thread, Pre
uint32_t writes_capability();
KilnResult KILN_CALL write_submit(KilnOwner owner, const KilnWorldWriteRequest* request, uint64_t* out_ticket);
KilnResult KILN_CALL write_cancel(uint64_t ticket);
KilnResult KILN_CALL write_info(KilnStr mod_id, uint32_t component, KilnWorldWriteInfo* out);
KilnResult KILN_CALL write_status(KilnWorldWriteStatus* out);
KilnResult KILN_CALL write_declare(KilnOwner owner, KilnStr who, const KilnStr* names, uint32_t count);
bool seh_write_change(KilnWorldChangeFn fn, uint32_t entity, void* data, uint32_t size, void* user, bool* accepted,
                      unsigned long* code);
bool seh_write_cb(KilnWorldWriteFn fn, const KilnWorldWriteResult* result, void* user, unsigned long* code);

// ---- writes.cpp + gate_frame.cpp: the Gate's per-frame binder (lane G10, gate_frame.h) ----
// Inside this thread's write-program update: one read-modify-write of `component` now (the Gate's frame holds at the
// after-programs point). False: not inside an update.
bool writes_now(uint32_t entity, uint32_t component, KilnWorldChangeFn change, void* user, uint32_t* status);
using WritePairChangeFn = bool (*)(uint8_t* a, uint32_t a_size, uint8_t* b, uint32_t b_size, void* user);
bool writes_now_pair(uint32_t entity, uint32_t component_a, uint32_t component_b, WritePairChangeFn change,
                     void* user, uint32_t* status);
// The Gate's frame writes into their own tracked-write queue, run after the old paths' requests (writes.cpp)
KilnResult gate_write_submit(const KilnWorldWriteRequest* r, uint64_t* out);
KilnResult gate_write_submit_pair(uint32_t entity, uint32_t component_a, uint32_t component_b, WritePairChangeFn change,
                                  KilnWorldWriteFn done, void* user, uint64_t* ticket);
void gate_frame_declare_ai_target();       // boot, immediately after programs_init: before first-world access freezes
KilnResult gate_frame_ai_target_declaration(std::string* why);  // retained result for the later target backend
void gate_frame_init();                    // on_ready: the frame kind, the frame back-end, the teleport action
void gate_frame_pre(uint64_t step);        // server Pre: the frame writes waiting for room; holds when the write program runs off the world's thread
void gate_frame_world_changing();          // a new server world: the frame writes still waiting are DROPPED
void gate_frame_after_programs(uint64_t step);  // the write program's update: the frame holds
void gate_frame_note_write(KilnOwner owner, uint32_t entity, uint32_t offset, const uint8_t* before, const uint8_t* after,
                           uint32_t length, const std::string& mod);  // an old path's CurrentTransform write ran
void gate_frame_note_teleport(KilnOwner owner, const KilnTeleportRequest& r);  // an old path's teleport was asked
void gate_frame_count_write(KilnOwner owner, uint32_t component);  // an old path's tracked write ran (Pre): counted
// kiln.internal.world.aitarget (kiln_world_aitarget_internal.h): Kiln's own writers of a creature's target through the
// frame ai.target binder; published at boot, live once gate_frame_init attached the binder
KilnResult gate_frame_register_ai_target(const KilnApi* api, KilnOwner owner);
// an internal operation's applied change of frame[e:<entity>].ai.target, told to the Gate under `owner` (KEEP)
void gate_frame_note_ai_target(KilnOwner owner, uint32_t entity, uint32_t before, uint32_t after, const std::string& source);
std::string gate_frame_owner_mod(KilnOwner owner);  // an owner's mod id (else its label) for the effect journal
// ecs_prod.cpp: a committed compare-exchange's Gate record under `who` (the CAS's owner, or ecs_compare_exchange_by's
// on_behalf; G5b): CurrentTransform's frame fields noted, other components nothing
void cas_noted(KilnOwner who, const KilnObjectRef* ref, uint32_t component, const void* expected, const void* mask, const void* desired,
               uint32_t bytes);
// programs.cpp: the declared programs' write slots (Q6)
struct ProgramSlotRow {
    std::string program, mod;  // its name; the mod its boot reservation names ("" for one registered at run time)
    KilnOwner owner = 0;
    uint64_t writes = 0, updates = 0;
    int state = 0;             // KILN_PROGRAM_*
};
std::vector<ProgramSlotRow> programs_slots();
void program_slot_write();  // one write inside the running program's update (declared slot, write_other, command buffer)  // one write inside the running program's update (declared slot, write_other, command buffer)

// ---- ecs_prod.cpp: verified-copy ECS reads (ecs_reads.cpp over the engine backend, ecs_engine.cpp) ----
void ecs_prod_init();       // boot: the context answers; entity reads wait for ecs_prod_ready
void ecs_prod_ready();      // on_ready: kiln.engine's exact profile, the availability decision, the world.ecs_read row
bool ecs_prod_available();  // entity reads are on for this build (exact profile, agreeing entity-table layout)
uint32_t ecs_capability();  // KILN_WORLD_CAP_ECS_READ and KILN_WORLD_CAP_ECS_WRITE, each when on
bool ecs_writes_available();  // compare-exchange writes are on for this build
void ecs_writes_drain();      // deliver the committed-write events (server Pre, server STOPPING)
const char* ecs_prod_last_refusal();  // the last reason a read was refused (diagnostics)
// ecs_check.cpp: the opt-in in-game check of the reads from a task (<kiln>/data/kiln.world/ecs-read-check)
void ecs_check_init();                          // on_ready
void ecs_check_pre(const KilnTickInfo* tick);   // server Pre
KilnResult KILN_CALL t_entity_open(KilnOwner owner, uint64_t reload_epoch, uint32_t world_kind,
                                   uint64_t expected_session, KilnEntity entity, KilnObjectRef* out);
KilnResult KILN_CALL t_entity_validate(KilnOwner owner, const KilnObjectRef* ref, KilnObjectInfo* out);
KilnResult core_entity_open(uint64_t world, KilnEntity entity, KilnObjectRef* out);
bool core_entity_live(const KilnObjectRef& ref);
// entity_open can return STALE solely because the archetype changed between its
// two reads. Only absence or a confirmed generation change ends the old identity.
inline bool entity_replaced(KilnResult opened, const KilnObjectRef& ref, uint32_t expected) {
    return opened == KILN_ERR_NOT_FOUND || (opened == KILN_OK && ref.generation != expected);
}
KilnResult KILN_CALL t_ecs_context_snapshot(KilnEcsContextInfo* out);
KilnResult KILN_CALL t_ecs_query(KilnOwner owner, const KilnEcsQueryRequest* request, KilnObjectRef* out,
                                 uint32_t capacity, uint32_t* required, uint32_t* state);
KilnResult KILN_CALL t_ecs_snapshot(KilnOwner owner, const KilnObjectRef* ref, uint32_t component, void* out,
                                    uint32_t capacity, uint32_t* required);
KilnResult KILN_CALL t_ecs_snapshot_many(KilnOwner owner, const KilnObjectRef* ref,
                                         const KilnEcsSnapshotSpec* specs, uint32_t count, void* out,
                                         uint32_t capacity, uint32_t* required, uint32_t* presence);
KilnResult KILN_CALL t_ecs_template_uuid(KilnOwner owner, const KilnObjectRef* ref, uint8_t guid[16]);
KilnResult KILN_CALL t_ecs_write_policy(uint32_t world_kind, uint32_t component, KilnEcsWritePolicy* out);
KilnResult KILN_CALL t_ecs_compare_exchange(KilnOwner owner, const KilnObjectRef* ref, uint32_t component,
                                            const void* expected, const void* mask, const void* desired, uint32_t bytes,
                                            void* confirmed, KilnMutationReply* reply);
KilnResult KILN_CALL t_ecs_write_subscribe(KilnOwner owner, KilnEcsWriteEventFn fn, void* user, KilnHandle* out);
KilnResult KILN_CALL t_ecs_write_unsubscribe(KilnHandle subscription);
// since 0.2.0-dev.30.3: one registration of a world's component catalog (ecs_engine.h registration_detail)
KilnResult KILN_CALL t_ecs_registration(uint32_t world_kind, uint32_t component, KilnEcsRegistrationDetail* out);
KilnResult KILN_CALL t_ecs_compare_exchange_by(KilnOwner owner, KilnOwner on_behalf, const KilnObjectRef* ref, uint32_t component,
                                               const void* expected, const void* mask, const void* desired, uint32_t bytes,
                                               void* confirmed, KilnMutationReply* reply);  // G5b
// ecs_write_check.cpp: the opt-in in-game check of the writes on a named test world
// (<kiln>/data/kiln.world/ecs-write-check)
void ecs_write_check_init();                         // on_ready
void ecs_write_check_pre(const KilnTickInfo* tick);  // server Pre
// ---- named_prod.cpp: named services from task threads (named_services.cpp; since 0.2.0-dev.30.3) ----
void named_services_init();   // kiln_plugin_main: the owner-retiring observer
void named_services_ready();  // on_ready: the exact profile's serviceLayout, the gate, the world.named_* rows
uint32_t named_capability();  // KILN_WORLD_CAP_NAMED_READ and KILN_WORLD_CAP_NAMED_WRITE, each when on
bool region_writable(uintptr_t address, size_t bytes);  // region_win.cpp: committed private read-write memory (VirtualQuery)
KilnResult KILN_CALL t_named_service_open(KilnOwner owner, KilnStr name, uint64_t expected_session, KilnHandle* view,
                                          const KilnType** type);
KilnResult KILN_CALL t_named_service_snapshot(KilnOwner owner, KilnHandle view, void* out, uint32_t capacity,
                                              uint32_t* required);
KilnResult KILN_CALL t_named_service_close(KilnOwner owner, KilnHandle view);
KilnResult KILN_CALL t_named_service_compare_exchange(KilnOwner owner, KilnHandle view, const void* expected,
                                                      const void* mask, const void* desired, uint32_t bytes,
                                                      void* confirmed, KilnMutationReply* reply);

// ---- area.cpp: kiln.world.area, a far area kept loaded (World.KeepAreaLoaded; since 0.2.0-dev.32.14) ----
void area_resolve();                                // boot, after resolve(): the sigdb features and their layouts
void area_ready();                                  // on_ready: kiln.types' WorldTransform, the rows
void area_pre();                                    // server Pre (tick thread): expiry, publish
void area_world_event(const KilnWorldEvent* event);  // a server world stops: every lease ends
KilnResult area_register(const KilnApi* api, KilnOwner owner);  // after kiln.world's own table

// ---- travel.cpp: kiln.world.travel, when a player may travel (PlayerRules' travel rules; since 1.0) ----
// wait.cpp: the landing wait. Tick thread unless said.
void wait_resolve();                             // boot: the sigdb constants
void wait_ready();                               // on_ready: whether it works here, the row
uint32_t wait_parts();                           // KILN_WORLD_TRAVEL_WAIT, or 0
void wait_want();                                // any thread: a travel will ask to wait; the hook goes in next tick
bool wait_place();                               // the hook, put in if it is not; false: it is not in
// The entity's next teleport waits. The hook (wait_place) has to be in by the time that teleport comes.
bool wait_arm(KilnEntity entity, wait::Source source, uint32_t wait_ms, bool land_anyway, double arm_ms);
void wait_disarm(KilnEntity entity, wait::Source source);  // an arm nothing used
void wait_forget(KilnEntity entity, wait::Source source);  // the request is over
bool wait_holding(KilnEntity entity);            // asked for or held: the caller's own time limit does not run
bool wait_stayed(KilnEntity entity, bool* broken = nullptr);  // it stays where it was: the wait ran out, or was broken
                                                              // off by a death or a mount (*broken)
void wait_travel_started(KilnEntity player);     // any thread: the player does the game's travel action
void wait_pre();                                 // server Pre
void wait_world_stopping();

void travel_resolve();                                // boot: the sigdb constants, the owner-retiring observer
void travel_ready();                                  // on_ready: the state names, which parts work, the rows
void travel_pre();                                    // server and client Pre: a hook the game would not take yet
void travel_world_event(const KilnWorldEvent* event);  // a server world stops: its players' grants end
KilnResult travel_register(const KilnApi* api, KilnOwner owner);  // after kiln.world's own table
// a row of kiln.world.travel in kiln.caps: available, or why not
void travel_report_row(const char* row, bool on, bool faulted, const char* what, const char* why);
int travel_world_kind(void* program_ctx);  // the world a player system step is in: 0 the server world, -1 unreadable
uint64_t travel_dead_bit();                // keen::actor::StateFlag.Dead by name (after travel_ready); 0: unknown
uint64_t travel_actor_state(uint32_t entity);  // its keen::actor::StateFlag bits, 0: not readable. Tick thread.
uint32_t travel_busy_refusal(uint64_t state);  // KILN_TRAVEL_REFUSED_* for a travel that did not start: a glide, a fall
uint32_t travel_grants_of(uint32_t entity);   // every owner's grants of that player entity. Any thread, no lock.
bool travel_grants_have(uint32_t mask);       // whether anybody holds one of these grants. Any thread, no lock.
bool travel_gate_place();                  // the hook on the player system's travel gate, put in if it is not

// ---- cast.cpp: kiln.world.travel's casts (since 1.0) ----
void cast_ready(bool gate);                    // on_ready, from travel_ready: whether casts work here
uint32_t cast_parts();                         // KILN_WORLD_TRAVEL_CAST, or 0
void cast_follow();                            // tick thread: a travel rule needs to know who starts a travel
void cast_pre();                               // server Pre
void cast_world_stopping();                    // the server world stops: its casts end
void cast_owner_retiring(KilnOwner owner);     // its casts are cancelled, its watcher is gone
bool cast_in_pass();                           // this thread's pass of the player system carries a cast's request
void cast_at_gate(uint8_t* answer);            // the travel gate's answer byte, for that request
KilnResult KILN_CALL cast_request(KilnOwner owner, const KilnTravelCastRequest* req, uint64_t* out);
KilnResult KILN_CALL cast_read(uint64_t cast, KilnTravelCast* out);
KilnResult KILN_CALL cast_of(KilnEntity player, KilnTravelCast* out);
KilnResult KILN_CALL cast_set_target(uint64_t cast, const KilnVec3* target);
KilnResult KILN_CALL cast_cancel(uint64_t cast);
KilnResult KILN_CALL cast_watch(KilnOwner owner, KilnTravelCastFn fn, void* user);

// ---- relevance_range.cpp: kiln.world.relevance, per-template horizontal visibility range (since 0.2.0-dev.33.37) ----
void relevance_range_resolve();
void relevance_range_ready();
void relevance_range_pre();
void relevance_range_world_event(const KilnWorldEvent* event);
void relevance_range_shutdown();
KilnResult relevance_range_register(const KilnApi* api, KilnOwner owner);

// ---- entities.cpp ----
bool may_touch_world();  // tick thread or inside a program
const void* component(KilnEntity entity, uint32_t hash, uint32_t* out_size);
// As component(), for Kiln's own stage of a wrapped program: the step runs there, on any thread, and component() refuses.
const void* component_in_step(KilnEntity entity, uint32_t hash, uint32_t* out_size);
// The template value of a component, or null when the entity's template gives none: never a pointer that cannot be read.
const void* template_component(KilnEntity entity, uint32_t hash, uint32_t* out_size);
// The same as a guarded copy of its first `capacity` bytes; *out_size: all of its bytes.
KilnResult template_read(KilnEntity entity, uint32_t hash, void* out, uint32_t capacity, uint32_t* out_size);
bool template_values_known();  // the places in Layout both go by resolved on this build
bool exists(KilnEntity entity);
KilnResult transform(KilnEntity entity, KilnTransform* out);
KilnResult position(KilnEntity entity, KilnVec3* out);
KilnResult find(uint32_t hash, KilnEntity* out, uint32_t capacity, uint32_t* out_count, uint32_t max_slots = 0);
bool find_layout_matches(uintptr_t world, uint32_t hash, uint32_t index);
uint32_t entity_count();
inline double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }
int64_t m_to_fixed(double m);

// ---- teleport.cpp ----
bool teleport_init();
void rider_teleport_ready();
void rider_teleport_stop();
void teleport_pre(const KilnTickInfo* tick);       // tick thread, Pre
void teleport_in_program(KilnProgramCtx* ctx);      // kiln.world's own program update (worker thread)
KilnResult teleport(KilnOwner owner, const KilnTeleportRequest* req, uint64_t* out);
KilnResult teleport_cancel(uint64_t id);
void teleport_owner_retiring(KilnOwner owner);  // its teleports go on, its callbacks are gone
uint32_t teleports_pending();
bool teleport_pushed(KilnEntity entity);  // its Teleport component is one asked for here, not the game's or the rider recovery's
KilnResult teleport_force_stuck(KilnEntity entity, KilnTeleportFn cb, void* user);  // self-test only

// ---- selftest.cpp (labs: <kiln>/data/kiln.world/selftest) ----
void selftest_init();
void selftest_pre(const KilnTickInfo* tick);

// ---- game_programs.cpp: the game's own programs per world kind (v4, since 0.2.0-dev.28) ----
void game_programs_resolve();                                  // boot, after resolve()
void game_programs_init();                                     // boot: capability rows
void game_programs_pre(uint32_t kind, const KilnTickInfo* tick);  // that world's thread, Pre
void game_programs_world_event(const KilnWorldEvent* event);   // world started / stopping
uint32_t game_programs_world_tid(uint32_t kind);               // the thread of that world's last Pre
uint64_t game_programs_step(uint32_t kind);                    // that world's step at its last Pre
int32_t KILN_CALL game_program_find(uint32_t kind, KilnStr name);
KilnResult KILN_CALL game_program_info(uint32_t kind, int32_t index, KilnGameProgramInfo* out);
KilnResult KILN_CALL game_programs_status(KilnGameProgramsStatus* out);
KilnResult KILN_CALL lab_parallel(uint32_t on, uint32_t steps);
void game_programs_test_hold_directory_lock(bool hold);  // tests: hold the lock a directory read takes
uint64_t game_programs_test_directory_bypasses();
void game_programs_test_setup(uintptr_t image_lo, uintptr_t image_hi, bool table_ok, int64_t players_mask,
                              bool switch_enabled);  // host tests only

}  // namespace kw
