// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.creatures' internals: the per-entity values' and private copies' memory access)
// kiln.creatures internals. Engine facts come from sigdb/symbols/server.d/creatures.json (and kiln.gameplay's emitter,
// world/CurrentEntityId); docs/re/creatures.md has the evidence. Every raw read or engine call that depends on a layout
// is wrapped in SEH (seh.cpp): a wrong layout on an unknown build turns into "no value", never a crash.
#pragma once
#include <atomic>
#include <cstdint>
#include <cstring>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_creatures.h"
#include "services/kiln_world.h"

namespace kcr {

extern const KilnApi* g_api;
extern KilnOwner g_owner;
extern uint64_t g_step;

void logf(int level, const char* fmt, ...);
#define KC_E(...) ::kcr::logf(KILN_LOG_ERROR, __VA_ARGS__)
#define KC_W(...) ::kcr::logf(KILN_LOG_WARN, __VA_ARGS__)
#define KC_I(...) ::kcr::logf(KILN_LOG_INFO, __VA_ARGS__)
#define KC_D(...) ::kcr::logf(KILN_LOG_DEBUG, __VA_ARGS__)

inline KilnStr kstr(std::string_view s) { return KilnStr{s.data(), s.size()}; }
inline std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }

constexpr uint32_t fnv1a(std::string_view s, uint32_t h = 0x811c9dc5u) {
    for (unsigned char c : s) h = (h ^ c) * 0x01000193u;
    return h;
}
constexpr uint32_t ecs_hash(std::string_view name) {
    return name.find("::") != std::string_view::npos ? fnv1a(name) : fnv1a(name, fnv1a("keen::ecs::"));
}
static_assert(ecs_hash("CurrentTransform") == 0x027ac564u && ecs_hash("Enemy01BehaviorState") == 0x52487b01u);

inline double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }
int64_t m_to_fixed(double m);

bool on_tick();
uintptr_t world();

// ---------------------------------------------------------------------------------------------- layout ----
struct Layout {
    int64_t world_storage = -1;
    // template slots
    int64_t tpl_map = -1, entity_map = -1, map_cap = -1, map_values = -1;
    int64_t rec_archetype = -1, rec_index = -1, rec_chunk = -1, rec_template = 0x28, tpl_columns = -1;
    // enemy01
    int64_t ctx_dyn = -1, ctx_tpl = -1, ctx_program = 0, conditions = 33, states = 30;
    int64_t dyn_enabled = -1, dyn_disabled = -1, tpl_enabled = -1;
    // actor
    int64_t actor_state = -1, ready_bit = -1, dead_bit = 7;
    // arsenals
    int64_t arsenals_data = 0x78;
    // reflection type records
    int64_t type_hash = -1, type_qname = 32, type_inner = 56, type_size = 64, type_count = 72, type_kind = 76,
            type_fields = 88, type_enums = 96, field_stride = 48, field_type = 16, field_offset = 24, enum_stride = 40,
            enum_value = 16;
};
extern Layout L;

struct Slice {
    void* ptr;
    uint64_t size;
};
struct Fns {
    uintptr_t transition_table = 0;
};
extern Fns fn;

struct Features {
    bool components = false, slots = false, ai = false, table = false, ready = false, arsenals = false,
         reflection = false, commands = false;
};
extern Features F;

// ---------------------------------------------------------------------------------------------- seh.cpp ----
// All return false on a fault (or a missing function).
bool seh_component(uintptr_t w, uint32_t hash, uint32_t entity, void** out, uint32_t* size);
bool seh_template_component(uintptr_t w, uint32_t hash, uint32_t entity, void** out);
bool seh_transform(uintptr_t w, uint32_t entity, int64_t** out);
// The address of the entity's per-entity template slot of template component `hash` (0 if it has none, and for a
// component that exists per entity only: the game gives it no slot).
bool seh_template_slot(uintptr_t w, uint32_t hash, uint32_t entity, void*** out);
// The entity record's TemplateInfo* (identity check for despawn detection).
bool seh_record_template(uintptr_t w, uint32_t entity, uintptr_t* out);
bool seh_component_index(void* map, uint32_t hash, uint16_t* out);  // u16 type index from a component map
bool seh_read(const void* p, void* out, size_t n);
bool seh_write(void* p, const void* in, size_t n);
bool seh_current_entity(void* program_ctx, uint32_t* out);
bool seh_type_by_hash(uint32_t hash, uintptr_t* out);
bool seh_arsenal_find(void* registry, const uint8_t* guid, void** out);
bool seh_listener(KilnCreatureListenerFn f, const KilnCreatureEvent* ev, uint32_t n, void* user, uint32_t* out,
                  unsigned long* code);

// Convenience on the tick thread (world() resolved).
void* component(KilnEntity e, uint32_t hash, uint32_t* size = nullptr);
// The entity's template value through kiln.world's checked template_component: its own template's, never another
// component's slot; null when its template gives none. The pointer is the game's: read it with seh_read.
const void* template_value(KilnEntity e, uint32_t hash);
bool entity_exists(KilnEntity e);
bool template_guid(KilnEntity e, uint8_t out[16]);

// ---------------------------------------------------------------------------------------------- refl.cpp ----
enum class VKind : uint8_t { None, Bool, Int, Float, Enum, Flags, Time, Guid };
struct FieldRef {
    uint32_t offset = 0;
    uint8_t bytes = 0;
    VKind kind = VKind::None;
    bool is_signed = false, f64 = false;
    uintptr_t enum_type = 0;  // reflection record of the enum (Enum, Flags)
    std::string type_name;
};
struct TypeInfo {
    std::string qname;
    uint32_t size = 0;
    uintptr_t record = 0;
};
// Qualified type name of a component short name: "keen::ecs::<name>" (as given when it contains "::").
std::string component_qname(std::string_view component);
bool type_info(std::string_view qname, TypeInfo* out, std::string* err);
// Resolves "a.b[2].c" inside a type; err set on failure.
bool resolve_path(const TypeInfo& t, std::string_view path, FieldRef* out, std::string* err);
// Value text <-> bytes at base + f.offset.
bool parse_value(const FieldRef& f, std::string_view text, uint8_t* dst, std::string* err);
std::string format_value(const FieldRef& f, const uint8_t* src);
// JSON array of the flattened scalar fields of a type.
std::string fields_json(const TypeInfo& t);
// A field of any kind by name, base structs included: its offset and size.
bool field_layout(const TypeInfo& t, std::string_view name, uint32_t* offset, uint32_t* size);
// Private template copies (layers.cpp). A BlobArray or BlobString field is {s32 offset from the field to its data,
// u32 count}: copied to another address as it is, it would read its data from wherever that offset lands next to the
// copy (ActiveNpcState.socializingSetup.sequences: the greetings a villager picks in NpcSocializing).
// The offsets of those fields in a type, through structs, their bases, typedefs and fixed arrays. False (err set) for
// a kind whose layout this does not know: no copy is made of such a type.
bool relative_fields(const TypeInfo& t, std::vector<uint32_t>* out, std::string* err);
// Re-points the self-relative fields of `copy` (a copy of `original`'s bytes) at the original's data. False, with
// `copy` untouched, when one cannot reach it (more than 2 GB apart) or lies outside `size`.
bool rebase_relative(uint8_t* copy, const void* original, uint32_t size, const std::vector<uint32_t>& offsets);
// Empties those fields (offset and count 0: the game reads no data).
void blank_relative(uint8_t* copy, uint32_t size, const std::vector<uint32_t>& offsets);
// `dst` (t.size bytes) becomes a private copy of `original`, its self-relative fields re-pointed (`relative` gets
// their offsets). KILN_ERR_INTERNAL: the original is unreadable; KILN_ERR_UNAVAILABLE (err set): the copy would not
// read the original's arrays, so it must not be used.
KilnResult copy_component(const TypeInfo& t, const void* original, uint8_t* dst, std::vector<uint32_t>* relative,
                          std::string* err);
// Enum helpers used by the catalog and commands.
bool enum_value(uintptr_t enum_type, std::string_view name, int64_t* out);
std::string enum_name(uintptr_t enum_type, int64_t v);

// ---------------------------------------------------------------------------------------------- catalog.cpp ----
void catalog_init(const void* spawn_api);  // spawn_api = KilnSpawnApi* or null
uint32_t catalog_count();
bool catalog_at(uint32_t i, KilnCreatureTemplate* out);
bool catalog_get(const uint8_t guid[16], KilnCreatureTemplate* out);
bool catalog_find(std::string_view name, KilnCreatureTemplate* out);
void catalog_stats(uint32_t* loaded, uint32_t* engine_extra);
void catalog_check_engine();  // tick: counts engine templates with enemy AI / NPC state not in the catalog
bool parse_guid(std::string_view s, uint8_t out[16]);
std::string guid_text(const uint8_t g[16]);

// ---------------------------------------------------------------------------------------------- layers.cpp ----
KilnResult layer_set(KilnOwner owner, KilnEntity e, uint32_t field, uint32_t index, const KilnCreatureValue* v);
KilnResult layer_get(KilnEntity e, uint32_t field, uint32_t index, KilnCreatureValue* out);
KilnResult layer_reset(KilnOwner owner, KilnEntity e, uint32_t field, uint32_t index, uint32_t* out_count);
// The Gate's layer (creatureState, kiln.combat's binder): always above every owner's layer; v NULL drops it
KilnResult layer_gate_set(KilnEntity e, uint32_t field, uint32_t index, const KilnCreatureValue* v);
// The value beneath the Gate's layer (the top owner layer, else the original, else the value now)
KilnResult layer_gate_below(KilnEntity e, uint32_t field, uint32_t index, KilnCreatureValue* out);
KilnResult copy_set(KilnOwner owner, KilnEntity e, std::string_view component, std::string_view path,
                    std::string_view value);
KilnResult copy_get(KilnEntity e, std::string_view component, std::string_view path, std::string* out,
                    uint32_t* is_private);
KilnResult copy_reset(KilnOwner owner, KilnEntity e, std::string_view component, std::string_view path,
                      uint32_t* out_count);
KilnResult copy_refresh(KilnEntity e, uint32_t* out_count);
uint32_t release_owner_now(KilnOwner owner);
void layers_pre();  // tick: despawn checks, deferred frees, deferred owner releases, marks
void layers_info(KilnEntity e, KilnCreatureInfo* io);
// The run speed (m/s) from before the first speed change held on the creature; false: none is held.
bool layers_own_run(KilnEntity e, float* out);
void layers_stats(uint32_t* entities, uint32_t* layers, uint32_t* copies, uint32_t* pending_free);
void request_release(KilnOwner owner);  // any thread
// Components the marks program should mark for an entity this step (bit per MarkComp); consumes the request.
enum MarkComp : uint32_t {
    MK_FACTION = 1u << 0, MK_SCALE = 1u << 1, MK_TRANSFORM = 1u << 2, MK_LEVEL = 1u << 3, MK_XP = 1u << 4,
    MK_LOOT = 1u << 5, MK_LOOT_SLOTS = 1u << 6, MK_RESIST = 1u << 7, MK_DAMAGE = 1u << 8, MK_MOVEMENT = 1u << 9,
    MK_AI = 1u << 10, MK_AGGRO = 1u << 11, MK_TARGETS = 1u << 12,
};
void mark_request(KilnEntity e, uint32_t comps);
// The marks program (worker threads, once per slice): a snapshot of the requests, then the entities it marked.
void mark_snapshot(std::unordered_map<KilnEntity, uint32_t>* out);
void mark_done(const std::vector<KilnEntity>& done, uint32_t bits);  // clears only `bits` (one marks program's)
void marks_expire();
void marks_clear();  // server world starts/stops: entity IDs must not carry to the next world
bool marks_pending();
// Private Enemy01BehaviorState copies (for the diagnostic copy-read counter in the behaviour hook).
bool is_private_copy(const void* p);
// When DynamicEnemy01BehaviorState.enabled is 0, enemy01 skips HandleGuardEvents and never processes StopGuardingEvent.
// Clears guardEntityId directly (matching target, or any when target == 0) and requests MK_AI. False when AI is on.
bool layer_clear_guard_if_ai_off(KilnEntity e, KilnEntity target);

// ---------------------------------------------------------------------------------------------- ai.cpp ----
void ai_install();
void ai_pre();
KilnResult ai_set_listener(KilnCreatureListenerFn f, void* user);
KilnResult ai_set_ready(KilnOwner owner, KilnEntity e, uint32_t mode);
void ai_release_owner(KilnOwner owner);
bool ai_forced(KilnEntity e);
bool lab_ready_switch();
struct AiStats {
    std::atomic<uint64_t> state_changes{0}, delivered{0}, dropped{0}, copy_reads{0};
};
extern AiStats AS;
bool ai_hooks_on();

// ---------------------------------------------------------------------------------------------- program.cpp ----
void program_register(const void* world_api);
KilnResult program_command(const KilnCreatureCommand* c);
void program_drop_pending_guard(KilnEntity e, KilnEntity target);
KilnResult KILN_CALL program_npc_command(const KilnNpcCommand* c);
bool program_commands_active();
bool program_marks_active();
uint64_t program_commands_sent();
uint64_t program_marks_written();
// control_target (since 1.0): the target a creature holds through KILN_CREATURE_CMD_CONTROL, the game's
// ControlCombatTarget.targetId, or a command program_command queued that the game has not read yet (tick).
KilnResult KILN_CALL program_control_target(KilnEntity e, KilnCreatureControlTarget* out);
// make_noise & last_noise (since 1.0, kiln#425): emit keen::ecs::NoiseEvent and read enemy01's last heard noise (tick).
KilnResult KILN_CALL program_make_noise(const KilnCreatureNoiseRequest* req);
KilnResult KILN_CALL program_last_noise(KilnEntity e, KilnCreatureLastNoise* out);
// A flyer's take-off (since 1.0, circle orders): keen::ecs::StartFlyingEvent, as enemy01 sends it when it enters Circling on
// the ground. Tick. Off (active false) where this build has no such event as expected.
bool program_take_off_active();
void program_take_off(KilnEntity e);

// ---------------------------------------------------------------------------------------------- arsenals ----
uint32_t arsenal_count();
KilnResult arsenal_of(KilnEntity e, uint8_t out[16], uint32_t* known);
// The arsenal record the creature's AI reads now (the game's lookup by its EnemyArsenalReference GUID). Tick.
// KILN_ERR_UNAVAILABLE: no EnemyArsenalReference; KILN_ERR_NOT_FOUND: the entity is gone, or its arsenal's GUID is not
// in the registry (yet: a Kiln arsenal is installed in the next Pre).
KilnResult arsenal_record_of(KilnEntity e, const uint8_t** out);

// ---------------------------------------------------------------------------------------------- arsenal.cpp ----
// Offsets inside the arsenal blob, from the game's reflection (arsenal_init); 0 sizes mean the writer is off.
struct ArsenalLayout {
    uint32_t record_size = 0, attacks = 0, rules = 0;
    uint32_t attack_size = 0, attack_sequence = 0, attack_style = 0, attack_threat = 0, attack_selection = 0,
             attack_execution = 0, attack_abort = 0, attack_commands = 0, attack_data = 0;
    uint32_t rule_size = 0, rule_when = 0, rule_abort = 0, rule_actions = 0;
    uint32_t command_size = 0, command_constraints = 0, command_actions = 0;
};
extern ArsenalLayout AL;

// Kiln's own variant types in the arsenal's constraint and action lists. Both payloads start with what the game's
// dispatchers read of any variant: a constraint's first byte is `negated`.
constexpr uint32_t kRuleConstraintHash = fnv1a("kiln::npc::Constraint"), kRuleActionHash = fnv1a("kiln::npc::Action");
struct RuleCond {
    uint8_t negated;
    uint8_t kind;   // KILN_RC_*
    uint16_t reserved;
    uint32_t id;    // CONDITION: slot; BUFF: buff type id; PHASE: phase hash; JOB: handler id
    float a, b;     // TIME: from, to (hours)
    uint32_t index; // CONDITION: rules_condition_index(id); JOB: rules_job_index(id)
    uint32_t arg;   // JOB: the handler's argument
};
struct RuleAct {
    uint8_t kind;   // KILN_RA_*
    uint8_t reserved[3];
    uint32_t id;    // QUEUE: action id; PHASE: phase hash; JOB: handler id
    uint8_t guid[16];  // ATTACK: the attack's GUID
    uint32_t index; // JOB: rules_job_index(id)
    uint32_t arg;   // JOB: the handler's argument
};
// The entry of a condition slot's counters or of a job handler, made at its first use: what a job thread finds it by.
uint32_t rules_condition_index(uint32_t slot);
uint32_t rules_job_index(uint32_t id);

// What Kiln's arsenals use, so that the tick reads only that.
struct RuleUses {
    bool any_kiln = false, buffs = false, time = false, phase = false, attack_action = false;
};
RuleUses arsenal_uses();
void arsenal_init();
void arsenal_pre();
void arsenal_release_owner(KilnOwner owner);
bool arsenal_writer_ready();
// The arsenal record layout (AL) and the rule offsets, read from the reflection once. Everything that reads an arsenal's
// records (attack overrides included) needs it; the registry map is needed only for writing.
bool arsenal_layout_ready();
const char* arsenal_layout_error();
uint32_t arsenal_count_kiln();
void arsenal_map_stats(uint32_t* capacity, uint32_t* count);
KilnResult KILN_CALL arsenal_define_api(KilnOwner owner, KilnStr json, char* error, size_t cap, size_t* len);
KilnResult KILN_CALL arsenal_remove_api(KilnOwner owner, const KilnGuid* guid);
KilnResult KILN_CALL arsenal_info_api(const KilnGuid* guid, char* buffer, size_t cap, size_t* len);
KilnResult KILN_CALL arsenal_refresh_api(uint32_t* out);
KilnResult KILN_CALL arsenal_selftest_api(uint32_t* checked, uint32_t* bad);

// ---------------------------------------------------------------------------------------------- rules.cpp ----
void rules_resolve();
void rules_lifetime_init();
void rules_lifetime_unload(void*);
void rules_read_layout();
bool rules_ensure_hooks();
bool rules_ensure_attack_hooks();
bool rules_dispatcher_resolved();
bool rules_attacks_resolved();
void rules_unhook_if_idle();
void rules_pre_work();
void rules_publish();
bool rules_wants_listener();
void rules_release_owner(KilnOwner owner);
void rules_close_owner(KilnOwner owner);  // any thread, never waits: owner's job handlers go (owner-retiring observer)
void rules_behavior_guard(uint8_t* ctx);
uint32_t KILN_CALL rules_drain_api(KilnRuleWork* out, uint32_t capacity);
KilnResult KILN_CALL rules_condition_set_api(KilnEntity e, uint32_t slot, uint32_t value);
KilnResult KILN_CALL rules_condition_clear_api(uint32_t slot);
KilnResult KILN_CALL rules_condition_stats_api(uint32_t slot, uint64_t* evaluated, uint64_t* truthy);
void KILN_CALL rules_pump_api(uint32_t flags);
KilnResult KILN_CALL rules_phase_set_api(KilnEntity e, uint32_t phase);
KilnResult KILN_CALL rules_phase_get_api(KilnEntity e, uint32_t* out);
KilnResult KILN_CALL rules_status_api(KilnRulesStatus* out);
KilnResult KILN_CALL rules_job_handler_api(KilnOwner owner, uint32_t id, KilnRuleJobFn fn, void* user);
KilnResult KILN_CALL rules_job_handler_get_api(uint32_t id, KilnRuleJobHandlerInfo* out);  // since 1.0, any thread
KilnResult KILN_CALL rules_job_handlers_api(KilnRuleJobHandlerInfo* out, uint32_t capacity, uint32_t* count);  // since 1.0
KilnResult KILN_CALL attack_override_api(KilnOwner owner, KilnEntity e, const KilnAttackOverride* o);
KilnResult KILN_CALL attack_pick_arsenal_api(KilnOwner owner, const KilnGuid* arsenal, uint32_t enabled);
KilnResult KILN_CALL ai_switch_api(KilnOwner owner, KilnEntity e, uint32_t enabled);
KilnResult KILN_CALL ai_switch_get_api(KilnEntity e, uint32_t* out);
KilnResult KILN_CALL target_prefer_api(KilnOwner owner, KilnEntity e, KilnEntity target, float seconds);
KilnResult KILN_CALL target_forget_api(KilnOwner owner, KilnEntity e, KilnEntity target);  // since 0.2.0-dev.33.2
void ai_behavior_guard_arm();  // ai.cpp: the BehaviorUpdate hook, for rules_behavior_guard
// since 0.2.0-dev.31.33: the AI switch's offset in DynamicEnemy01BehaviorState (-1 unknown), and whether an owner's AI
// switch layer holds a creature off (tick)
int64_t rules_ai_switch_offset();
bool rules_ai_off(KilnEntity e);

// ---------------------------------------------------------------------------------------------- brains.cpp ----
// Villager brains (since 0.2.0-dev.31.33; kiln_creatures.h "villager brains"): a villager with a combat body has his
// enemy brain off from his first step unless an owner turned it on.
void brains_init(const KilnApi* api);  // on_ready
void brains_pre();                     // Pre, after the rules' work (an AI switch layer of this Pre is seen)
void brains_release_owner(KilnOwner owner);
void brains_world_event(const KilnWorldEvent* ev);
// The AI switch to write when an owner's AI switch layer goes (rules.cpp): a villager with a body gets his brain's value,
// any other creature "on" (tick)
bool brains_switch_for(KilnEntity e);
// Zeroes DynamicPathWalker.targetPosition and lookAtTarget when enemy01 turns off (rules.cpp ai_switch_write, tick), so
// path_walking's zero-target branch stops an in-progress walk instead of carrying it on while enemy01 is skipped.
void brains_stop_walker(KilnEntity e);
KilnResult KILN_CALL villager_brain_api(KilnOwner owner, KilnEntity e, uint32_t on);
KilnResult KILN_CALL villager_brains_status_api(KilnVillagerBrainsStatus* out);
int64_t world_now_ns();  // the server world's ECS time now (tick); 0: not known
KilnResult KILN_CALL villager_return_to_post_api(KilnOwner owner, KilnEntity e, const KilnVec3* post);

// ---------------------------------------------------------------------------------------------- circling.cpp ----
// Circle orders (since 0.2.0-dev.33.42; kiln_creatures.h "circle orders"): the game's own Circling values, written in Pre.
void circling_pre();  // also without a server world: the orders of a stopped world go
void circling_release_owner(KilnOwner owner);
// A feature mask (`enabled`: enabledFeatures, else disabledFeatures) another writer of the service reads and writes while an
// order holds fire: _own gives it back with the Combat bit the creature has without the order, _put keeps that bit of the new
// mask for the order's end and returns the mask to write. Both give the mask back as it is without an order. Tick.
uint32_t circling_mask_own(KilnEntity e, bool enabled, uint32_t mask);
uint32_t circling_mask_put(KilnEntity e, bool enabled, uint32_t mask);
KilnResult KILN_CALL circle_set_api(KilnOwner owner, KilnEntity e, const KilnCreatureCircleOrder* order, KilnStr* out_reason);
KilnResult KILN_CALL circle_stop_api(KilnOwner owner, KilnEntity e);
KilnResult KILN_CALL circle_get_api(KilnEntity e, KilnCreatureCircleState* out);

// ---------------------------------------------------------------------------------------------- anim_state.cpp ----
// Per-owner animation state holds applied in an After stage on locomotion_animation (ServerAnimationGraphInput).
void anim_state_init(const KilnApi* api);
void anim_state_pre();
void anim_state_release_owner(KilnOwner owner);
void anim_state_world_event(const KilnWorldEvent* ev);
KilnResult KILN_CALL anim_state_set_api(KilnOwner owner, KilnEntity e, uint32_t state_id, uint32_t flags);
KilnResult KILN_CALL anim_state_get_api(KilnEntity e, uint32_t* out_state_id);
KilnResult KILN_CALL anim_state_status_api(KilnAnimStateStatus* out);
// Held graph numbers, written by the same stage (since 1.0)
KilnResult KILN_CALL graph_input_hold_api(KilnOwner owner, KilnEntity e, uint32_t input, float value, int32_t priority,
                                          uint64_t* out_hold, KilnStr* out_reason);
KilnResult KILN_CALL graph_input_set_api(KilnOwner owner, uint64_t hold, float value);
KilnResult KILN_CALL graph_input_release_api(KilnOwner owner, uint64_t hold);
KilnResult KILN_CALL graph_input_hold_state_api(KilnOwner owner, uint64_t hold, uint32_t* out);
KilnResult KILN_CALL graph_input_get_api(KilnEntity e, uint32_t input, float* out_value);
KilnResult KILN_CALL graph_state_get_api(KilnEntity e, uint32_t* out_state_id);
KilnResult KILN_CALL graph_of_api(KilnEntity e, KilnGuid* out);

// ---------------------------------------------------------------------------------------------- anim_time.cpp ----
// Where in its clip a creature is (since 1.0; kiln_creatures.h "where in its clip", anim_time.h): reads only, on the asked
// world's own thread. Nothing is subscribed, hooked or kept: there is no init and no Pre.
KilnResult KILN_CALL graph_time_get_api(KilnEntity e, KilnCreatureClipTime* out);
KilnResult KILN_CALL graph_screen_time_get_api(KilnEntity e, KilnCreatureClipTime* out);
void anim_time_reset_for_test();

// ---------------------------------------------------------------------------------------------- anim_screen.cpp ----
// This screen's own creature graphs: one Before stage on client_update_animation_graph_2 (a game client only).
void anim_screen_init(const KilnApi* api);
void anim_screen_release_owner(KilnOwner owner);
KilnResult KILN_CALL graph_input_show_api(KilnOwner owner, KilnEntity e, uint32_t input, float value, KilnStr* out_reason);
KilnResult KILN_CALL graph_input_hide_api(KilnOwner owner, KilnEntity e, uint32_t input);
KilnResult KILN_CALL graph_screen_get_api(KilnEntity e, uint32_t input, KilnCreatureScreenGraph* out);

// 0.2.47 typed movement facts and owner-scoped GoTo queue (motion.cpp).
KilnResult KILN_CALL npc_motion_api(KilnEntity, KilnNpcMotionSnapshot*);
KilnResult KILN_CALL npc_go_to_api(KilnOwner, KilnEntity, KilnVec3);
KilnResult KILN_CALL npc_go_to_drop_api(KilnOwner, KilnEntity);
KilnResult KILN_CALL calm_api(KilnOwner, KilnEntity, uint32_t, KilnCreatureCalmResult*);
KilnResult KILN_CALL calm_ready_api(KilnStr*);
KilnResult KILN_CALL rouse_api(KilnOwner, KilnEntity, uint32_t, KilnCreatureRouseResult*);
KilnResult KILN_CALL rouse_ready_api(KilnStr*);
KilnResult KILN_CALL aggro_hold_api(KilnOwner, KilnEntity, KilnEntity, uint32_t, KilnCreatureAggroResult*);
KilnResult KILN_CALL aggro_hold_ready_api(KilnStr*);
void motion_pre();
void motion_ready();
void motion_emit(const std::function<bool(const KilnNpcCommand&)>&);

// ---------------------------------------------------------------------------------------------- top_speed.cpp ----
// A body with a top speed (KILN_CF_TOP_SPEED) keeps in a jump the speed over the ground it left it with: the game's jump
// takes most of a run away. Nothing of the game is wrapped until a creature of a server world has a top speed.
struct TopSpeed {
    KilnEntity entity;
    float cap;  // metres a second: the top speed times the speed factor
};
void layers_top_speeds(std::vector<TopSpeed>* out);  // layers.cpp: every creature that has one now
void top_speed_init(const KilnWorldApi* world);
void top_speed_pre();  // after layers_pre
void top_speed_reset_for_test();

// ---------------------------------------------------------------------------------------------- stats.cpp ----
// creatures.stats (since 0.2.0-dev.32.17): the two numbers of the game's creature formulas that are in its code, read from
// the running exe in on_ready (stats_values.h); stats_read gives both, or 0 and 0 when they were not read (any thread).
void stats_init();
void stats_read(float* health_growth_per_level, float* attribute_points_per_level);

// Component hashes used across files.
namespace H {
constexpr uint32_t Faction = ecs_hash("Faction"), Level = ecs_hash("Level"), Scale = ecs_hash("ScaleComponent"),
                   Transform = ecs_hash("CurrentTransform"), Xp = ecs_hash("ExperienceSource"),
                   Loot = ecs_hash("RandomLoot"), LootSlots = ecs_hash("RandomLootSlotCount"),
                   Resist = ecs_hash("DamageSusceptibility"), Damage = ecs_hash("DamageMod"),
                   Movement = ecs_hash("Movement"), Dyn = ecs_hash("DynamicEnemy01BehaviorState"),
                   Tpl = ecs_hash("Enemy01BehaviorState"), NetEnemy = ecs_hash("NetworkEnemy"),
                   Targets = ecs_hash("SelectedTargets"), Actor = ecs_hash("Actor"), Health = ecs_hash("Health"),
                   Arsenal = ecs_hash("EnemyArsenalReference"), EnemyScaling = ecs_hash("EnemyScaling"),
                   Scaling = ecs_hash("DynamicEnemyScaling"), PathWalker = ecs_hash("DynamicPathWalker"),
                   ServerAnimInput = ecs_hash("ServerAnimationGraphInput"), PlayerState = ecs_hash("PlayerState"), Settings = ecs_hash("EnemySettings"),
                   ControlTarget = ecs_hash("ControlCombatTarget"), EntityTagContainer = ecs_hash("EntityTagContainer"),
                   Velocity = ecs_hash("Velocity");
}  // namespace H

}  // namespace kcr
