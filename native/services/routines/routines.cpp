// SPDX-License-Identifier: MIT
// kiln.routines v1 (kiln-routines.dll): the service. It resolves the villager worker, its chooser and the setters
// (sigdb feature routines.decisions), checks the layout the hooks rely on, publishes the table, and drives the
// assignments from the server world's Pre and Post: Pre commits queued changes and gives the hooks this step's list
// of villagers (NpcId and the address of each one's DynamicActiveNpcState, read through kiln.world while no job
// runs); Post completes the changes and sends the events. What runs inside the game's worker is hooks.cpp; the
// queue is state.cpp; the plan's reader is plan.cpp.
// Contract: native/core/abi/services/kiln_routines.h; docs/kiln/services/routines.md.
//
// The links go in with the first assignment (kiln.hooks adds links while the game runs) and stay: without a list of
// villagers each costs one load and one branch. Nothing is installed while routines.decisions is off (or a policy
// holds it); then assign, remove and resume answer KILN_ERR_UNAVAILABLE and the game chooses alone.
// gate: binder creatureState (a villager's routine: assign, remove and resume are creatureState's assignRoutine /
// removeRoutine / resumeRoutine actions of the asking owner, counted in the Gate's action records)
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#include "game_functions/routines.g.h"
#include "game_functions/world.g.h"
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "services/kiln_routines.h"
#include "services/kiln_spawn.h"
#include "services/kiln_time.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"
#include "../combat/gate_note.h"
#include "state.h"

namespace {

namespace gf = kiln::gate::functions;
using namespace kroutines;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
kc::gatenote::Notes g_gate_notes;  // the routine changes as creatureState actions (counted under the asking owner)
const KilnWorldApi* W = nullptr;
const KilnSpawnApi* g_spawn = nullptr;  // an entity's template (its NpcId): ActiveNpcState is template data, not per entity
const KilnCapsApi* g_caps = nullptr;

Engine g_engine;
Book g_book(g_engine);

void logf(int level, const char* fmt, ...) {
    char buf[768];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n >= static_cast<int>(sizeof buf)) n = sizeof buf - 1;
    std::string line = "routines: ";
    line.append(buf, static_cast<size_t>(n));
    g_api->log(g_owner, level, KilnStr{line.data(), line.size()});
}
#define RT_I(...) logf(KILN_LOG_INFO, __VA_ARGS__)
#define RT_W(...) logf(KILN_LOG_WARN, __VA_ARGS__)

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }
bool on_tick() { return g_api->on_tick_thread && g_api->on_tick_thread(); }
bool world_runs() { return g_api->server_world && g_api->server_world() != 0; }

// ------------------------------------------------------------------------------------------ what is resolved ----

enum { kWorker, kDecide, kSetState, kFinishState, kSetDecision, kSleepCheck, kCommands, kSymbols };
const char* const kIds[kSymbols] = {gf::routines::villagerWorker::kId, gf::routines::decideTask::kId,
                                    gf::routines::setState::kId,       gf::routines::finishState::kId,
                                    gf::routines::setDecision::kId,    gf::routines::sleepCheck::kId,
                                    gf::routines::processCommands::kId};
const char* const kSigFeatures[kSymbols] = {"sig/routines/VillagerWorker", "sig/routines/DecideTask",  "sig/routines/SetState",
                                            "sig/routines/FinishState",    "sig/routines/SetDecision", "sig/routines/SleepCheck",
                                            "sig/routines/ProcessCommands"};
bool g_adoption_linked = false;

// Why the service cannot serve, in words; empty: it can. Decided once at start, and again when a link or the layout
// fails later.
std::string g_off = "kiln.routines has not started";
// g_off is empty, for readers on any thread (hold_flags, since 0.2.0-dev.31.33)
std::atomic<bool> g_serving{false};
bool g_linked = false;

void report_off(uint32_t reason) {
    if (!g_caps || !g_caps->report) return;
    g_caps->report(g_owner, ks(KILN_ROUTINES_FEATURE), KILN_CAP_UNAVAILABLE, reason, KilnStr{g_off.data(), g_off.size()});
}

// A fault found while running (a link that did not install, a record of another size): the hooks let go of every
// villager, the row says why, and the game chooses alone from here on.
void fail(const std::string& why) {
    if (!g_off.empty()) return;
    g_off = why;
    g_serving.store(false);
    g_engine.clear();
    RT_W("%s: routines.decisions is off, the game chooses for every villager", why.c_str());
    report_off(KILN_CAP_REASON_FAULTED);
}

// ---- the game's functions as the engine calls them ----
thread_local gf::routines::decideTask::OverrideEvent* t_decide_ev = nullptr;
thread_local gf::routines::sleepCheck::OverrideEvent* t_sleep_ev = nullptr;

void next_worker(void*) {}
void next_decide(void* ctx, uint8_t phase) {
    if (!t_decide_ev) return;
    t_decide_ev->ctx = ctx;
    t_decide_ev->phase = phase;
    t_decide_ev->call_original();
}
void next_set_state(void*, uint8_t) {}
bool next_finish_state(void*, uint8_t) { return false; }
void game_set_decision(void* ctx, uint8_t decision) { gf::routines::setDecision::call(g_owner, ctx, decision); }
void game_set_state(void* ctx, uint8_t state) { gf::routines::setState::call(g_owner, ctx, state); }
bool game_finish_state(void* ctx, uint8_t condition) {
    const auto res = gf::routines::finishState::call(g_owner, ctx, condition);
    return res && res.value;
}
bool game_sleep_check(void* ctx) {
    const auto res = gf::routines::sleepCheck::call(g_owner, ctx);
    return res && res.value;
}
bool next_sleep_check(void* ctx) {
    if (!t_sleep_ev) return false;
    t_sleep_ev->ctx = ctx;
    if (t_sleep_ev->call_original() != KILN_OK) return false;
    return t_sleep_ev->result();
}
void next_commands(void*) {}
void game_mark_written(void* tracker, uint64_t a, uint64_t b, uint64_t c, uint16_t d, uint8_t e) {
    gf::world::markWritten::call(g_owner, tracker, reinterpret_cast<void*>(static_cast<uintptr_t>(a)),
                                 reinterpret_cast<void*>(static_cast<uintptr_t>(b)),
                                 reinterpret_cast<void*>(static_cast<uintptr_t>(c)), d, e);
}
void next_adopt(void*) {}

// ---- the subscriptions ----
constexpr uint32_t kStackMax = 16;

template <typename T>
struct ScopedPtr {
    T*& slot;
    T* prev;
    ScopedPtr(T*& s, T* next) noexcept : slot(s), prev(s) { slot = next; }
    ~ScopedPtr() noexcept { slot = prev; }
    ScopedPtr(const ScopedPtr&) = delete;
    ScopedPtr& operator=(const ScopedPtr&) = delete;
};

struct WorkerFrame {
    void* ctx = nullptr;
    uintptr_t caller = 0;
};
thread_local WorkerFrame t_worker_stack[kStackMax]{};
thread_local uint32_t t_worker_depth = 0;

struct FinishEntry {
    void* ctx = nullptr;
    uintptr_t caller = 0;
    Engine::FinishFrame frame{};
};
thread_local FinishEntry t_finish_stack[kStackMax]{};
thread_local uint32_t t_finish_depth = 0;

void on_worker_before_cb(gf::routines::villagerWorker::BeforeEvent& ev) {
    const auto act = g_engine.on_worker_before(ev.ctx);
    if (act == Engine::WorkerAction::Skip) {
        ev.cancel();
        return;
    }
    if (act == Engine::WorkerAction::Owned && t_worker_depth < kStackMax) {
        t_worker_stack[t_worker_depth++] = WorkerFrame{ev.ctx, ev.caller()};
    }
}

void on_worker_after_cb(gf::routines::villagerWorker::AfterEvent& ev) {
    if (t_worker_depth == 0) return;
    const WorkerFrame& top = t_worker_stack[t_worker_depth - 1];
    if (top.ctx != ev.ctx || top.caller != ev.caller()) return;
    --t_worker_depth;
    if (t_worker_depth == 0) t_finish_depth = 0;
    // Always restore t_auth/keep_home even if a lower-priority before subscriber cancelled the call.
    g_engine.on_worker_after(ev.ctx, true);
}

void on_decide_override_cb(gf::routines::decideTask::OverrideEvent& ev) {
    ScopedPtr guard(t_decide_ev, &ev);
    g_engine.on_decide(ev.ctx, ev.phase);
}

struct SetStateEntry {
    void* ctx = nullptr;
    uintptr_t caller = 0;
    Engine::SetStateFrame frame{};
};
thread_local SetStateEntry t_set_state_stack[kStackMax]{};
thread_local uint32_t t_set_state_depth = 0;

void on_set_state_before_cb(gf::routines::setState::BeforeEvent& ev) {
    const auto frame = g_engine.on_set_state_before(ev.ctx, ev.state);
    if (frame.slot && frame.ctx == ev.ctx && t_set_state_depth < kStackMax) {
        t_set_state_stack[t_set_state_depth++] = SetStateEntry{ev.ctx, ev.caller(), frame};
    }
}

void on_set_state_after_cb(gf::routines::setState::AfterEvent& ev) {
    if (t_set_state_depth == 0) return;
    const SetStateEntry& top = t_set_state_stack[t_set_state_depth - 1];
    if (top.ctx != ev.ctx || top.caller != ev.caller()) return;
    const Engine::SetStateFrame frame = top.frame;
    --t_set_state_depth;
    if (!ev.cancelled()) g_engine.on_set_state_after(ev.ctx, ev.state, frame);
}

void on_finish_before_cb(gf::routines::finishState::BeforeEvent& ev) {
    // Also for a call somebody canceled already: its after runs too, and must find its own entry, not an outer call's.
    if (t_finish_depth >= kStackMax) return;
    const auto frame = g_engine.on_finish_state_before(ev.ctx, ev.condition);
    if (frame.watch) {
        t_finish_stack[t_finish_depth++] = FinishEntry{ev.ctx, ev.caller(), frame};
    }
}

void on_finish_after_cb(gf::routines::finishState::AfterEvent& ev) {
    if (t_finish_depth == 0) return;
    const FinishEntry& top = t_finish_stack[t_finish_depth - 1];
    if (top.ctx != ev.ctx || top.caller != ev.caller()) return;
    const Engine::FinishFrame frame = top.frame;
    --t_finish_depth;
    g_engine.on_finish_state_after(ev.ctx, ev.condition, frame, !ev.cancelled() && !ev.unwinding());
}

void on_sleep_override_cb(gf::routines::sleepCheck::OverrideEvent& ev) {
    ScopedPtr guard(t_sleep_ev, &ev);
    const bool r = g_engine.on_sleep_check(ev.ctx);
    ev.set_result(r);
}

struct CmdEntry {
    void* ctx = nullptr;
    uintptr_t caller = 0;
    bool outer = false;
};
thread_local CmdEntry t_cmd_stack[kStackMax]{};
thread_local uint32_t t_cmd_depth = 0;

void on_commands_before_cb(gf::routines::processCommands::BeforeEvent& ev) {
    const bool outer = g_engine.on_commands_before(ev.ctx);
    if (t_cmd_depth < kStackMax) {
        t_cmd_stack[t_cmd_depth++] = CmdEntry{ev.ctx, ev.caller(), outer};
    }
}

void on_commands_after_cb(gf::routines::processCommands::AfterEvent& ev) {
    if (t_cmd_depth == 0) return;
    const CmdEntry& top = t_cmd_stack[t_cmd_depth - 1];
    if (top.ctx != ev.ctx || top.caller != ev.caller()) return;
    const bool outer = top.outer;
    --t_cmd_depth;
    g_engine.on_commands_after(ev.ctx, outer);
}

void on_adopt_after_cb(gf::routines::baseAdoption::AfterEvent& ev) {
    if (!ev.cancelled()) g_engine.on_adopt_after(ev.ctx);
}

void ensure_keep_link();

// Tick thread. The subscriptions of the six hooked functions, once; a failure is final.
bool ensure_links() {
    if (g_linked) return true;
    ensure_keep_link();  // failure lowers only KEEP_HOME/PASSIVE, never the other holds
    // Subscribe after before before on every paired hook (and keep villagerWorker last so no context is authorized
    // before the inner hooks are in; failure unwinds locals in reverse order, unsubscribing before before after).
    auto sub_decide = gf::routines::decideTask::override_fn(g_owner, &on_decide_override_cb, 0, 0, gf::routines::decideTask::kId);
    auto sub_set_a = gf::routines::setState::after(g_owner, &on_set_state_after_cb, 0, 0, gf::routines::setState::kId);
    auto sub_set_b = gf::routines::setState::before(g_owner, &on_set_state_before_cb, 0, 0, gf::routines::setState::kId);
    auto sub_fin_a = gf::routines::finishState::after(g_owner, &on_finish_after_cb, 0, 0, gf::routines::finishState::kId);
    auto sub_fin_b = gf::routines::finishState::before(g_owner, &on_finish_before_cb, 0, 0, gf::routines::finishState::kId);
    auto sub_sleep = gf::routines::sleepCheck::override_fn(g_owner, &on_sleep_override_cb, 0, 0, gf::routines::sleepCheck::kId);
    auto sub_cmd_a = gf::routines::processCommands::after(g_owner, &on_commands_after_cb, 0, 0, gf::routines::processCommands::kId);
    auto sub_cmd_b = gf::routines::processCommands::before(g_owner, &on_commands_before_cb, 0, 0, gf::routines::processCommands::kId);
    auto sub_wrk_a = gf::routines::villagerWorker::after(g_owner, &on_worker_after_cb, 0, 0, gf::routines::villagerWorker::kId);
    auto sub_wrk_b = gf::routines::villagerWorker::before(g_owner, &on_worker_before_cb, 0, 0, gf::routines::villagerWorker::kId);
    if (!sub_decide || !sub_set_a || !sub_set_b || !sub_fin_a || !sub_fin_b || !sub_sleep || !sub_cmd_a || !sub_cmd_b || !sub_wrk_a || !sub_wrk_b) {
        fail("a routines hook did not install through kiln.gate.functions");
        return false;
    }
    sub_decide.detach();
    sub_set_a.detach();
    sub_set_b.detach();
    sub_fin_a.detach();
    sub_fin_b.detach();
    sub_sleep.detach();
    sub_cmd_a.detach();
    sub_cmd_b.detach();
    sub_wrk_a.detach();
    sub_wrk_b.detach();
    g_linked = true;
    RT_I("the links on the villager worker, its chooser, SetState, FinishState, SleepCheck and ProcessCommands are in");
    return true;
}

// ------------------------------------------------------------------------------------------------ the layout ----

bool constant(const char* name, uint32_t* out) {
    int64_t v = 0;
    if (g_api->constant(ks(name), &v) != KILN_OK || v < 0 || v > 0xffff) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }

// The size of a type and the offset of one of its own fields, from the game's reflection. False: not there.
bool type_field(const KilnTypesApi* t, const char* type_name, const char* field, uint32_t* size, uint64_t* offset) {
    const KilnType* type = t->type_by_name(ks(type_name));
    KilnTypeInfo ti{};
    ti.size = sizeof ti;
    if (!type || t->type_info(type, &ti) != KILN_OK) return false;
    *size = ti.type_size;
    for (uint32_t i = 0; i < ti.field_count; ++i) {
        KilnTypeField f{};
        if (t->type_field(type, i, &f) == KILN_OK && sv(f.name) == field) return *offset = f.offset, true;
    }
    return false;
}

constexpr uint32_t kActiveSize = 456, kDynamicSize = 136, kCommonSize = 1688, kFailures = 0x68e;

// The constants the hooks read through (captured from the game's own SetDecision, or fixed in sigdb for this build),
// checked against each other and against the game's reflection. A word in `why` when something does not fit.
bool check_layout(std::string* why) {
    Layout& l = g_engine.layout;
    uint32_t failures = 0, states = 0, exit_phase = 0, override_bit = 0;
    const struct {
        const char* name;
        uint32_t* out;
    } wanted[] = {{"routines/ctx.dynamic", &l.ctx_dynamic},   {"routines/ctx.common", &l.ctx_common},     {"routines/ctx.template", &l.ctx_template},
                  {"routines/ctx.time", &l.ctx_time},         {"routines/time.now", &l.time_now},         {"routines/dynamic.state", &l.dyn_state},
                  {"routines/dynamic.previous", &l.dyn_previous}, {"routines/dynamic.decision", &l.dyn_decision},
                  {"routines/common.failures", &failures},    {"routines/state.count", &states},          {"routines/phase.exit", &exit_phase},
                  {"routines/ctx.dynamicTracker", &l.ctx_dynamic_tracker}, {"routines/ctx.commonTracker", &l.ctx_common_tracker},
                  {"routines/common.flags", &l.common_flags}, {"routines/common.sleep", &l.common_sleep}, {"routines/common.wake", &l.common_wake},
                  {"routines/common.sleepOverrideBit", &override_bit},
                  {"routines/common.targetPosition", &l.common_target}};  // since 0.2.0-dev.32.3 (the no-roam hold)
    for (const auto& c : wanted)
        if (!constant(c.name, c.out)) return *why = std::string("constant ") + c.name + " is not resolved", false;
    // The keep-awake prefix's marks: each record's tracker object sits 0x28 after the record's pointer, with the
    // bookkeeping words MarkWritten takes between them; the hours are floats inside NpcCommon; the flag is one bit.
    if (l.ctx_dynamic_tracker != l.ctx_dynamic + 0x28 || l.ctx_common_tracker != l.ctx_common + 0x28)
        return *why = "a write record's tracker is not where MarkWritten's bookkeeping words put it", false;
    if (l.common_flags >= kCommonSize || l.common_sleep + 4 > kCommonSize || l.common_wake + 4 > kCommonSize || l.common_sleep == l.common_wake ||
        !l.common_target || l.common_target + 12 > kCommonSize)
        return *why = "NpcCommon's flags, sleep and wake hours and target are not inside a 1688-byte record", false;
    if (!override_bit || override_bit > 0x80 || (override_bit & (override_bit - 1)))
        return *why = "the forced sleep window's flag is not one bit of a byte", false;
    l.sleep_override_bit = static_cast<uint8_t>(override_bit);
    if (!gf::world::markWritten::is_resolved())
        return *why = std::string("function ") + gf::world::markWritten::kId + " is not resolved", false;
    if (l.dyn_state >= kDynamicSize || l.dyn_previous >= kDynamicSize || l.dyn_decision >= kDynamicSize || l.dyn_state == l.dyn_decision ||
        l.dyn_state == l.dyn_previous)
        return *why = "the state, previous state and decision of DynamicActiveNpcState are not where a 136-byte record has them", false;
    if (l.ctx_dynamic == l.ctx_common || l.ctx_dynamic == l.ctx_template || l.ctx_common == l.ctx_template || l.ctx_time == l.ctx_dynamic)
        return *why = "two records of the worker's context resolved to one offset", false;
    if (failures != kFailures) return *why = "NpcCommon.taskFailures was captured at another offset than this version was written for", false;
    if (states != native::StateCount || exit_phase != native::PhaseExit) return *why = "the villager's states or phases are not the ones this version was written for", false;

    const auto* types = static_cast<const KilnTypesApi*>(g_api->service(ks(KILN_TYPES_SERVICE), KILN_TYPES_VERSION));
    if (!types || !types->type_by_name || !types->type_info || !types->type_field) return *why = "kiln.types is not here to check the villager records against", false;
    uint32_t size = 0;
    uint64_t offset = 0;
    if (!type_field(types, "keen::ecs::ActiveNpcState", "npcId", &size, &offset) || size != kActiveSize || offset != 0)
        return *why = "keen::ecs::ActiveNpcState is not 456 bytes with npcId first", false;
    if (!type_field(types, "keen::ecs::NpcCommon", "taskFailures", &size, &offset) || size != kCommonSize || offset != kFailures)
        return *why = "keen::ecs::NpcCommon is not 1688 bytes with taskFailures at 0x68e", false;
    // what the keep-awake prefix reads and writes, by the game's own field names
    const struct {
        const char* field;
        uint32_t at;
    } common_fields[] = {{"interactionStates", l.common_flags}, {"sleepTime", l.common_sleep}, {"wakeUpTime", l.common_wake},
                         {"currentTargetPosition", l.common_target}};
    for (const auto& f : common_fields)
        if (!type_field(types, "keen::ecs::NpcCommon", f.field, &size, &offset) || offset != f.at)
            return *why = std::string("keen::ecs::NpcCommon.") + f.field + " is not where the game's code reads it", false;
    // DynamicActiveNpcState's size is checked on the records themselves, in Pre (kiln.world gives a component's size).
    // The state enum: checked when the game's reflection names it.
    if (const KilnType* state = types->type_by_name(ks("keen::active_npc::State")); state && types->type_enum) {
        KilnTypeInfo ti{};
        ti.size = sizeof ti;
        if (types->type_info(state, &ti) == KILN_OK && ti.field_count != native::StateCount)
            return *why = "keen::active_npc::State does not have 18 values", false;
    }
    return true;
}

// ---------------------------------------------- since 0.2.0-dev.32.3: keeping the home (routines.keep_home) ----

// KILN_ROUTINES_HOLD_KEEP_HOME (Living Legends #51) rests on its own sigdb feature: the worker context's
// ActiveNpcStateSaved record and its tracker (captured at ProcessCommands' Reset and at the base adoption, S 0x1f55f0 /
// C 0x458e90). A build where it does not resolve or fit turns off only this flag (and PASSIVE), with the row's reason.
constexpr uint32_t kSavedSize = 48;
uint32_t h_saved = 0;
std::string g_keep_off = "kiln.routines has not started";
std::string g_rest_off = g_keep_off;  // since 1.0: routines.rest_worker, below
uint64_t g_mismatches_seen = 0;

void report_flag(const char* feature, uint32_t reason, const std::string& why) {
    if (!g_caps || !g_caps->report) return;
    g_caps->report(g_owner, ks(feature), KILN_CAP_UNAVAILABLE, reason, KilnStr{why.data(), why.size()});
}
void report_keep_home(uint32_t reason, const std::string& why) { report_flag(KILN_ROUTINES_KEEP_HOME_FEATURE, reason, why); }

// The flags the book takes: each feature that is off leaves out its own.
void take_hold_flags() {
    g_book.set_hold_flags(kHoldFlags & ~(g_keep_off.empty() ? 0u : kKeepHomeFlags) & ~(g_rest_off.empty() ? 0u : kRestFlags));
}

// Whether the flag can serve on this build; `reason` for the row when it cannot and the core has no row of its own.
bool decide_keep_home(std::string* why, uint32_t* reason) {
    const KilnStr feature = ks(KILN_ROUTINES_KEEP_HOME_FEATURE);
    *reason = 0;  // the core's own row (policy or sigdb) says why
    if (kiln_caps_held(g_caps, feature)) return *why = "held until its game test", false;
    if (!g_api->feature || !g_api->feature(feature)) return *why = "the villager's home is not found in the worker's context on this game build", false;
    *reason = KILN_CAP_REASON_FAULTED;
    if (!gf::routines::baseAdoption::is_resolved() || !g_api->feature(ks("sig/routines/BaseAdoption")))
        return *why = "the base-adoption boundary or its ABI is not resolved", false;
    Layout& l = g_engine.layout;
    uint32_t saved = 0, tracker = 0;
    if (!constant("routines/ctx.saved", &saved) || !constant("routines/ctx.savedTracker", &tracker))
        return *why = "routines/ctx.saved or ctx.savedTracker is not resolved", false;
    if (tracker != saved + 0x28) return *why = "ActiveNpcStateSaved's tracker is not where MarkWritten's bookkeeping words put it", false;
    for (uint32_t other : {l.ctx_dynamic, l.ctx_common, l.ctx_template, l.ctx_time})
        if (saved + 0x30 > other && other + 8 > saved) return *why = "ActiveNpcStateSaved overlaps another record of the worker's context", false;
    const auto* types = static_cast<const KilnTypesApi*>(g_api->service(ks(KILN_TYPES_SERVICE), KILN_TYPES_VERSION));
    uint32_t size = 0;
    uint64_t offset = 0;
    if (!types || !types->type_by_name || !types->type_info || !types->type_field ||
        !type_field(types, "keen::ecs::ActiveNpcStateSaved", "spawnPosition", &size, &offset) || size != kSavedSize || offset != 0)
        return *why = "keen::ecs::ActiveNpcStateSaved is not 48 bytes with spawnPosition first", false;
    h_saved = W->component_hash(ks("ActiveNpcStateSaved"));
    if (!h_saved) return *why = "kiln.world does not name ActiveNpcStateSaved", false;
    l.ctx_saved = saved;
    l.ctx_saved_tracker = tracker;
    return true;
}

// Install independently of routines.decisions: a changed adoption function drops only the home flags.
void ensure_keep_link() {
    if (!g_keep_off.empty() || g_adoption_linked) return;
    auto sub = gf::routines::baseAdoption::after(g_owner, &on_adopt_after_cb, 0, 0, gf::routines::baseAdoption::kId);
    if (sub) {
        sub.detach();
        g_adoption_linked = true;
        return;
    }
    g_keep_off = "the hook on routines.baseAdoption did not install";
    g_engine.layout.ctx_saved = g_engine.layout.ctx_saved_tracker = 0;
    take_hold_flags();
    g_book.set_travel(false);
    RT_W("%s: routines.keep_home is off", g_keep_off.c_str());
    report_keep_home(KILN_CAP_REASON_FAULTED, g_keep_off);
}

// Post (no worker runs): a context record that was not the ActiveNpcStateSaved Pre saw means the offset is wrong on this
// build: keeping goes off, nothing was written.
void watch_keep_home() {
    const uint64_t n = g_engine.stats.home_mismatches.load();
    if (n == g_mismatches_seen || !g_keep_off.empty()) return;
    g_mismatches_seen = n;
    g_keep_off = "the worker's context does not point at the villager's ActiveNpcStateSaved";
    g_engine.layout.ctx_saved = g_engine.layout.ctx_saved_tracker = 0;
    take_hold_flags();
    g_book.set_travel(false);
    RT_W("%s: routines.keep_home is off, the game may move a held villager's home", g_keep_off.c_str());
    report_keep_home(KILN_CAP_REASON_FAULTED, g_keep_off);
}

// ------------------------------------------------------------ since 1.0: resting the worker (routines.rest_worker) ----

// KILN_ROUTINES_HOLD_REST_WORKER rests on its own sigdb feature: the list of NpcCommandEvents in the worker's context, as
// ProcessCommands walks it (S 0x1f6dd0, C 0x45c8a0). A build where it does not resolve or fit turns off only this flag.

// The value of an enum's name in the game's reflection; -1: not there.
int64_t enum_value(const KilnTypesApi* t, const char* type_name, const char* name) {
    const KilnType* type = t->type_by_name(ks(type_name));
    KilnTypeInfo ti{};
    ti.size = sizeof ti;
    if (!type || t->type_info(type, &ti) != KILN_OK) return -1;
    for (uint32_t i = 0; i < ti.field_count; ++i) {
        KilnStr have{};
        int64_t value = 0;
        if (t->type_enum(type, i, &have, &value) == KILN_OK && sv(have) == name) return value;
    }
    return -1;
}

// While a brain drives a villager the game does not call his worker, and nothing else in the game reads the commands sent to
// him: this program does, on one of the game's job threads, and Post takes what it read (Book::hear).
uint32_t h_common = 0, h_steering = 0;
KilnHandle g_commands_program = 0;
const KilnStr kCommandEvent[] = {{"NpcCommandEvent", 15}};
std::atomic<bool> g_listening{false};  // somebody's worker may be away in this step
std::atomic<int32_t> g_unheard{KILN_OK};  // why kiln.world gave no events
std::mutex g_sent_mu;
std::vector<Command> g_sent;  // this step's; g_sent_mu

void KILN_CALL command_read(const void* data, uint32_t size, void*) {
    if (!data || size != commands::kSize) return;
    Command c;
    std::memcpy(c.data(), data, size);
    std::lock_guard lock(g_sent_mu);
    g_sent.push_back(c);
}

void KILN_CALL commands_each(KilnProgramCtx* ctx, uint64_t*, KilnEntity, void*) {
    if (!g_listening.load(std::memory_order_acquire)) return;
    if (const KilnResult rc = W->program_events(ctx, kCommandEvent[0], &command_read, nullptr); rc != KILN_OK) g_unheard.store(rc);
}

std::vector<Command> take_sent() {
    std::lock_guard lock(g_sent_mu);
    return std::exchange(g_sent, {});
}

bool listen_commands(std::string* why) {
    if (W->header.size < offsetof(KilnWorldApi, program_events) + sizeof(W->program_events) || !W->register_program || !W->program_info ||
        !W->program_events)
        return *why = "kiln.world has no program events to read a driven villager's commands from", false;
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    d.name = ks("kiln_routines_commands");
    d.each = &commands_each;
    d.events_in = KilnNames{kCommandEvent, 1, 0};
    if (W->register_program(g_owner, &d, &g_commands_program) == KILN_OK) return true;
    g_commands_program = 0;
    return *why = "kiln.world refused the program that reads a driven villager's commands", false;
}

// Tick thread, while somebody rests: without the program a command to a driven villager would be lost, so then no worker rests.
void watch_commands() {
    if (!g_rest_off.empty()) return;
    KilnWorldProgramInfo info{};
    info.size = sizeof info;
    const bool stopped = W->program_info(g_commands_program, &info) != KILN_OK || info.state == KILN_PROGRAM_REFUSED ||
                         info.state == KILN_PROGRAM_FAULTED || info.state == KILN_PROGRAM_SKIPPED;
    if (!stopped && g_unheard.load() == KILN_OK) return;
    g_rest_off = stopped ? "the program that reads a driven villager's commands does not run in this world"
                         : "kiln.world cannot read a driven villager's commands on this game build";
    take_hold_flags();
    RT_W("%s: routines.rest_worker is off, no brain drives a villager without a combat body", g_rest_off.c_str());
    report_flag(KILN_ROUTINES_REST_WORKER_FEATURE, KILN_CAP_REASON_FAULTED, g_rest_off);
}

bool decide_rest_worker(std::string* why, uint32_t* reason) {
    const KilnStr feature = ks(KILN_ROUTINES_REST_WORKER_FEATURE);
    *reason = 0;  // the core's own row (policy or sigdb) says why
    if (kiln_caps_held(g_caps, feature)) return *why = "held until its game test", false;
    if (!g_api->feature || !g_api->feature(feature)) return *why = "the villager's commands are not found in the worker's context on this game build", false;
    *reason = KILN_CAP_REASON_FAULTED;
    Layout l{};
    if (!constant("routines/ctx.commands", &l.ctx_commands) || !constant("routines/commands.first", &l.commands_first) ||
        !constant("routines/commands.blocks", &l.commands_blocks) || !constant("routines/commands.count", &l.commands_count))
        return *why = "routines/ctx.commands or a commands.* offset is not resolved", false;
    const Layout& have = g_engine.layout;
    if (!l.ctx_commands || l.ctx_commands % 8 || l.commands_blocks % 8 || l.commands_count % 4 || l.commands_first % 2 ||
        l.commands_first > commands::kFieldMost || l.commands_blocks > commands::kFieldMost || l.commands_count > commands::kFieldMost)
        return *why = "the command list's fields are not where a list has them", false;
    for (uint32_t other : {have.ctx_dynamic, have.ctx_common, have.ctx_template, have.ctx_time})
        if (l.ctx_commands == other) return *why = "the command list and another record of the worker's context resolved to one offset", false;
    const auto* types = static_cast<const KilnTypesApi*>(g_api->service(ks(KILN_TYPES_SERVICE), KILN_TYPES_VERSION));
    uint32_t size = 0;
    uint64_t offset = 0;
    if (!types || !types->type_by_name || !types->type_info || !types->type_field || !types->type_enum ||
        !type_field(types, "keen::ecs::NpcCommandEvent", "npcId", &size, &offset) || size != commands::kSize || offset != commands::kNpcId)
        return *why = "keen::ecs::NpcCommandEvent is not 72 bytes with npcId at 12", false;
    for (const char* talk : {"IsTurning", "IsGreeting", "IsPlayingSequence"}) {
        const int64_t bit = enum_value(types, "keen::ecs::NpcInteractionState", talk);
        if (bit < 0 || bit > 7) return *why = std::string("keen::ecs::NpcInteractionState has no ") + talk, false;
        l.talking = static_cast<uint8_t>(l.talking | 1u << bit);
    }
    // a villager his brain drives has no worker call to read these through: the server world's own components
    h_common = W->component_hash(ks("NpcCommon"));
    h_steering = W->component_hash(ks("SteeringAgent"));
    if (!h_common || !h_steering) return *why = "kiln.world does not name NpcCommon or SteeringAgent", false;
    if (!listen_commands(why)) return false;
    Layout& out = g_engine.layout;
    out.commands_first = l.commands_first;
    out.commands_blocks = l.commands_blocks;
    out.commands_count = l.commands_count;
    out.talking = l.talking;
    out.ctx_commands = l.ctx_commands;
    return true;
}

// ------------------------------------------------------------------------------------- the world, read in Pre ----

uint32_t h_dynamic = 0;
constexpr KilnEntity kTwice = 0xffffffffu;
std::unordered_map<uint32_t, KilnEntity> g_entity;  // NpcId -> its entity; kTwice: more than one has it
uint64_t g_scanned = 0;                               // the step of the last scan
bool g_missing = false;                               // an assigned villager had no entity in this step
std::vector<KilnEntity> g_scan;

// A guarded copy of game memory. Nothing with a destructor lives in this frame.
bool seh_read(const void* p, void* out, size_t n) {
    if (!p) return false;
    __try {
        std::memcpy(out, p, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The villager's NpcId: FNV-1a-32 over its template's GUID bytes (the game's roster id, the u32 its ActiveNpcState
// template starts with, and Kiln.Creatures' Villager.NpcId). ActiveNpcState is template data, so kiln.world's
// per-entity reads do not see it; the entity's template comes from kiln.spawn.
uint32_t npc_of(KilnEntity e) {
    KilnEntitySnapshot s{};
    s.size = sizeof s;
    if (!g_spawn || g_spawn->entity_info(e, &s) != KILN_OK || !s.has_template) return 0;
    uint32_t h = 0x811c9dc5u;
    for (uint8_t b : s.template_guid.b) h = (h ^ b) * 0x01000193u;
    return h;
}

// Every villager of the server world, by NpcId. One pass over the entities that have a DynamicActiveNpcState.
void scan(uint64_t step) {
    g_scanned = step;
    g_entity.clear();
    uint32_t count = 0;
    g_scan.resize(256);
    KilnResult rc = W->find(h_dynamic, g_scan.data(), static_cast<uint32_t>(g_scan.size()), &count);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
        g_scan.resize(count + 64);
        rc = W->find(h_dynamic, g_scan.data(), static_cast<uint32_t>(g_scan.size()), &count);
    }
    if (rc != KILN_OK) return;
    for (uint32_t i = 0; i < count && i < g_scan.size(); ++i) {
        const uint32_t npc = npc_of(g_scan[i]);
        if (!npc) continue;
        auto [it, fresh] = g_entity.emplace(npc, g_scan[i]);
        if (!fresh && it->second != g_scan[i]) it->second = kTwice;
    }
}

// Where the villager's DynamicActiveNpcState is now; 0: not in the world, or two entities share the NpcId.
uintptr_t where(uint32_t npc_id) {
    auto it = g_entity.find(npc_id);
    if (it == g_entity.end() || it->second == kTwice || npc_of(it->second) != npc_id) {
        if (it == g_entity.end() || it->second != kTwice) g_missing = true;
        return 0;
    }
    uint32_t size = 0;
    const void* dynamic = W->component(it->second, h_dynamic, &size);
    if (!dynamic) return 0;
    if (size != kDynamicSize) {
        fail("DynamicActiveNpcState is " + std::to_string(size) + " bytes in this world, not 136");
        return 0;
    }
    return reinterpret_cast<uintptr_t>(dynamic);
}

// Since 0.2.0-dev.32.3: where the villager's ActiveNpcStateSaved is now (a bind that keeps his home); 0: not there.
uintptr_t saved_of(uint32_t npc_id) {
    if (!h_saved) return 0;
    auto it = g_entity.find(npc_id);
    if (it == g_entity.end() || it->second == kTwice) return 0;
    uint32_t size = 0;
    const void* saved = W->component(it->second, h_saved, &size);
    return saved && size == kSavedSize ? reinterpret_cast<uintptr_t>(saved) : 0;
}
const Resolver g_saved_of = &saved_of;

// Since 1.0: a villager who rests, from his components (state.h, Stance). The worker's program (npc_active_behavior) writes
// SteeringAgent, so the game calls it only for who has one, and kiln.creature_control takes it from who it drives. The talk
// bits are npc_behavior's, which runs without one.
bool look_at(uint32_t npc_id, Stance& out) {
    const uintptr_t dynamic = where(npc_id);
    if (!dynamic) return false;
    const KilnEntity e = g_entity.find(npc_id)->second;
    const Layout& l = g_engine.layout;
    uint32_t size = 0;
    uint8_t state = 0, flags = 0;
    const auto* common = static_cast<const uint8_t*>(W->component(e, h_common, &size));
    if (!common || size != kCommonSize || !seh_read(common + l.common_flags, &flags, sizeof flags) ||
        !seh_read(reinterpret_cast<const uint8_t*>(dynamic) + l.dyn_state, &state, sizeof state)) return false;
    out.body = e;
    if (W->header.size >= offsetof(KilnWorldApi, entity_open) + sizeof(W->entity_open) && W->entity_open) {
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        if (W->entity_open(g_owner, g_owner, KILN_WORLD_SERVER, 0, e, &ref) == KILN_OK) out.body |= uint64_t{ref.generation} << 32;
    }
    out.called = W->component(e, h_steering, &size) != nullptr;
    out.idle = state == native::Idle;
    out.talking = (flags & l.talking) != 0;
    return true;
}

// ------------------------------------------------------- since 1.0: travel, where the server has a villager ----

// By name from the game's reflection at start: TeleportCount.counter (the engine's teleport program counts each teleport,
// a byte that wraps) and ActiveNpcStateSaved.spawnPosition (his home). Without the counter travel is off: an arrival could
// come from a teleport. Without the home a teleport is never called his way home.
const KilnQueriesApi* g_queries = nullptr;
const KilnTimeApi* g_time = nullptr;
uint32_t h_teleports = 0;
uint64_t g_teleports_at = 0;
uint32_t g_teleports_size = 0;  // the component's size in the game's reflection
std::string g_travel_off = "kiln.routines has not started";
std::atomic<bool> g_travel_ready{false};  // g_travel_off is empty, for travel_flags on any thread

bool decide_travel(std::string* why) {
    if (!g_keep_off.empty()) return *why = g_keep_off, false;
    if (W->header.size < offsetof(KilnWorldApi, entity_open) + sizeof(W->entity_open) || !W->position ||
        !W->entity_open || !W->capabilities)
        return *why = "kiln.world position or entity generation is missing", false;
    g_time = static_cast<const KilnTimeApi*>(g_api->service(ks(KILN_TIME_SERVICE), 1));
    if (!g_time || g_time->header.size < offsetof(KilnTimeApi, get) + sizeof(g_time->get) || !g_time->get)
        return *why = "kiln.time cannot confirm the current window", false;
    g_queries = static_cast<const KilnQueriesApi*>(g_api->service(ks(KILN_QUERIES_SERVICE), KILN_QUERIES_VERSION));
    if (!g_queries || g_queries->header.size < offsetof(KilnQueriesApi, ray_voxels_by) + sizeof(g_queries->ray_voxels_by) ||
        !g_queries->ray_voxels_by || !g_api->feature(ks("queries.voxel_ray")) || kiln_caps_held(g_caps, ks("queries.voxel_ray")))
        return *why = "kiln.queries cannot check the surface at arrival", false;
    const auto* types = static_cast<const KilnTypesApi*>(g_api->service(ks(KILN_TYPES_SERVICE), KILN_TYPES_VERSION));
    if (!types || !types->type_by_name || !types->type_info || !types->type_field) return *why = "kiln.types is not here", false;
    uint32_t size = 0;
    uint64_t offset = 0;
    if (!type_field(types, "keen::ecs::TeleportCount", "counter", &size, &offset) || offset + sizeof(uint8_t) > size)
        return *why = "keen::ecs::TeleportCount.counter is not in the game's reflection", false;
    h_teleports = W->component_hash(ks("TeleportCount"));
    if (!h_teleports) return *why = "kiln.world does not name TeleportCount", false;
    g_teleports_at = offset;
    g_teleports_size = size;
    return true;
}

// entity_info also succeeds when it read only the template. Require a real transform.
bool locate(uint32_t npc_id, Fix& out) {
    if (!g_travel_ready.load() || !g_keep_off.empty() || !where(npc_id)) return false;
    auto it = g_entity.find(npc_id);
    KilnVec3 position{};
    if (it == g_entity.end() || W->position(it->second, &position) != KILN_OK) return false;
    out.entity = it->second;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    if (W->entity_open(g_owner, g_owner, KILN_WORLD_SERVER, 0, out.entity, &ref) != KILN_OK || !ref.session) return false;
    out.generation = ref.generation;
    out.session = ref.session;
    KilnTimeState clock{};
    clock.size = sizeof clock;
    if (g_time->get(&clock) != KILN_OK || !(clock.hours >= 0 && clock.hours <= 24)) return false;
    out.minute = static_cast<int32_t>(clock.hours * 60) % kMinutesPerDay;
    out.pos[0] = static_cast<float>(position.x);
    out.pos[1] = static_cast<float>(position.y);
    out.pos[2] = static_cast<float>(position.z);
    for (float v : out.pos) if (!std::isfinite(v)) return false;
    out.surface = [](KilnOwner owner, const float* from, const float* to) {
        return ray_available(g_caps) ? surface_between(g_queries, owner, from, to) : Surface::Unknown;
    };
    uint32_t size = 0;
    const auto* count = static_cast<const uint8_t*>(W->component(it->second, h_teleports, &size));
    uint8_t counter = 0;
    if (!count || size != g_teleports_size || !seh_read(count + g_teleports_at, &counter, sizeof counter)) return false;
    out.teleports = counter;
    const auto saved = saved_of(npc_id);
    if (!saved || !seh_read(reinterpret_cast<const void*>(saved), out.home, sizeof out.home)) return false;
    out.has_home = out.home[0] != 0 || out.home[1] != 0 || out.home[2] != 0;
    return true;
}
const Locator g_locate = &locate;
// The managed service tick may run before this step's roster scan. Check uniqueness again at dispatch.
const Locator g_dispatch = [](uint32_t npc, Fix& out) {
    scan(g_scanned);
    return locate(npc, out);
};

// ------------------------------------------------------------------------------------------------ the events ----

struct Subscriber {
    KilnHandle handle;
    KilnOwner owner;
    KilnRoutineEventFn fn;
    void* user;
};
std::mutex g_sub_mu;
std::vector<Subscriber> g_subs;
KilnHandle g_next_sub = 1;

// Tick thread: the completions of this step's changes, then the events. Callbacks run with no lock held.
void deliver() {
    for (const Completion& c : g_book.take_completions()) {
        KilnRoutineResult r{};
        r.size = sizeof r;
        r.ok = c.ok ? 1u : 0u;
        r.ticket = c.ticket;
        r.revision = c.revision;
        r.npc_id = c.npc_id;
        r.reason_code = c.code;
        r.reason = KilnStr{c.reason.data(), c.reason.size()};
        c.done(&r, c.user);
    }
    const std::vector<std::string> events = g_book.take_events();
    if (events.empty()) return;
    std::vector<Subscriber> subs;
    {
        std::lock_guard lock(g_sub_mu);
        subs = g_subs;
    }
    for (const std::string& e : events)
        for (const Subscriber& s : subs) s.fn(KilnStr{e.data(), e.size()}, s.user);
}

// ------------------------------------------------------------------------------------------------- the steps ----

// Service subscriptions precede Kiln.Host. As in kiln.gameplay, subscribe from the first Pre
// so that the second callback runs after the host has sampled followed entities and reservations.
// Keep the original queue cutoff. A place from the preceding step cannot prove arrival.
KilnHandle g_late_pre = 0;
bool g_pending_publish = false;
uint32_t KILN_CALL travel_flags();

void KILN_CALL publish_step(const KilnTickInfo* tick, void*) {
    if (!g_pending_publish) return;
    g_pending_publish = false;
    if (!g_off.empty()) return;
    // A host callback can spawn another actor with the same roster id or lose the ray.
    // Neither the early roster nor the previous step's place can certify this arrival.
    const bool travel = g_book.travelling() && travel_flags();
    if (travel) scan(tick->step);
    g_book.publish(tick->step, travel ? &g_locate : nullptr);
    if (!g_off.empty()) g_engine.clear();  // the layout failed while this step's list was made
}

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    if (!g_off.empty() || !W) return;
    const bool late = g_late_pre != 0;
    if (!late && g_travel_ready.load() &&
        g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &publish_step, nullptr, &g_late_pre) != KILN_OK) {
        g_travel_off = "could not subscribe after the server's target updates";
        g_travel_ready.store(false);
        g_book.set_travel(false);
        RT_W("travel (goTo and job tasks) is off: %s", g_travel_off.c_str());
    }
    // nobody uses routines: nothing to do
    if (!g_book.queued() && !g_book.assigned() && !g_book.holding() && !g_book.attending() && g_engine.empty()) return;
    if (g_book.attending()) watch_commands();
    // Look for villagers again when one that has a plan was not found (at most once a second), and now and then anyway:
    // a second entity with the NpcId of an assigned villager shows only in a scan.
    // A second live actor with the same roster id must not get a travel decision or count as a worker.
    if (!g_scanned || g_book.queued() || g_book.travelling() || (g_missing && tick->step - g_scanned >= 25) ||
        tick->step - g_scanned >= 250) scan(tick->step);
    g_missing = false;
    const bool travelling = g_book.commit(&where, &g_saved_of, g_travel_off.empty() ? &g_locate : nullptr);
    if (!g_listening.exchange(g_book.attending(), std::memory_order_acq_rel)) take_sent();  // a job of the last world's end may have left some
    g_pending_publish = true;
    if (!late || !travelling) publish_step(tick, nullptr);
}

// The hooks' counters in kiln.log: at a world's stop, and while the world runs when CounterLog (engine.h) says a line is
// due.
CounterLog g_counter_log;
void log_counters(const char* when) {
    const Stats& s = g_engine.stats;
    RT_I("counters (%s): workers %llu, owned %llu, stale %llu, decisions %llu, paused %llu, resumed %llu, nested %llu, "
         "sleep checks %llu, kept awake %llu, repeated sleep checks %llu, marks %llu, commands %llu, manual %llu, dropped intents %llu, "
         "held decisions %llu, held awake %llu, skipped workers %llu, rested workers %llu, got up %llu, roams stood %llu, homes kept %llu, home mismatches %llu, "
         "walks %llu, walks aimed again %llu, walks given up %llu, rested without a call %llu, commands kept %llu, handed over %llu",
         when, (unsigned long long)s.workers.load(), (unsigned long long)s.owned.load(), (unsigned long long)s.stale.load(),
         (unsigned long long)s.decisions.load(), (unsigned long long)s.paused.load(), (unsigned long long)s.resumes.load(),
         (unsigned long long)s.nested.load(), (unsigned long long)s.sleep_checks.load(), (unsigned long long)s.kept_awake.load(),
         (unsigned long long)s.sleep_repeats.load(), (unsigned long long)s.marks.load(), (unsigned long long)s.commands.load(),
         (unsigned long long)s.manual.load(), (unsigned long long)s.dropped_intents.load(), (unsigned long long)s.held_decisions.load(),
         (unsigned long long)s.held_awake.load(), (unsigned long long)s.skipped_workers.load(), (unsigned long long)s.rested_workers.load(),
         (unsigned long long)s.got_up.load(),
         (unsigned long long)s.roams_stood.load(), (unsigned long long)s.homes_kept.load(), (unsigned long long)s.home_mismatches.load(),
         (unsigned long long)s.walks.load(), (unsigned long long)s.reaims.load(), (unsigned long long)s.walks_dropped.load(),
         (unsigned long long)s.away_steps.load(), (unsigned long long)s.kept_commands.load(), (unsigned long long)s.handed_commands.load());
}
void KILN_CALL on_post(const KilnTickInfo* tick, void*) {
    if (tick && g_counter_log.due(tick->step, g_engine.stats)) log_counters("running");
    watch_keep_home();
    g_book.post(take_sent());
    for (const uint32_t npc : g_book.take_overrun())
        RT_W("villager 0x%08x: more than %u commands were sent to him while a brain drove him: the oldest are dropped", npc, Kept::kMost);
    deliver();
    if (const uint64_t lost = g_book.dropped_task_events()) {
        static uint64_t told = 0;
        if (lost != told) RT_W("%llu task changes were not reported: a villager changed its task more than 16 times in one step",
                               static_cast<unsigned long long>(lost)), told = lost;
    }
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind != KILN_WORLD_SERVER || ev->event != KILN_WORLD_STOPPING) return;
    if (counters_total(g_engine.stats)) log_counters("world stops");
    g_pending_publish = false;
    g_listening.store(false, std::memory_order_release);
    take_sent();
    g_book.stop();
    deliver();
    g_entity.clear();
    g_scanned = 0;
}

void KILN_CALL on_owner_retiring(KilnOwner retiring, void*) {
    g_book.revoke_owner(retiring);
    std::lock_guard lock(g_sub_mu);
    std::erase_if(g_subs, [&](const Subscriber& s) { return s.owner == retiring; });
}

// ------------------------------------------------------------------------------------------------- the table ----

// A routine change asked by an owner, counted as its creatureState action on the villager's entity (when it is in the world)
void gate_noted(KilnOwner owner, const char* action, uint32_t npc_id, KilnResult rc, const char* source) {
    auto it = g_entity.find(npc_id);
    if (it == g_entity.end() || it->second == kTwice) return;
    char receipt[48];
    std::snprintf(receipt, sizeof receipt, "{\"npc\":%u}", npc_id);
    g_gate_notes.noted(owner, action, it->second, action[0] == 'a' ? "{\"plan\":{}}" : "{}", receipt, source,
                       rc == KILN_OK ? KILN_GATE_APPLIED : KILN_GATE_REFUSED, rc == KILN_OK ? "" : "gate:refused: kiln.routines refused it");
}

// kiln.world qualifies its ECS reader at its own ready callback, potentially after ours.
uint32_t KILN_CALL travel_flags() {
    return g_serving.load() && g_travel_ready.load() && (g_book.hold_flags_taken() & KILN_ROUTINES_HOLD_KEEP_HOME) &&
           ray_available(g_caps) && (W->capabilities() & KILN_WORLD_CAP_ECS_READ) ? (KILN_ROUTINES_TRAVEL_GOTO | KILN_ROUTINES_TRAVEL_JOB) : 0u;
}

// What a change needs before it is queued: the tick thread, the capability, a world, and the links.
KilnResult ready() {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!g_off.empty() || !world_runs()) return KILN_ERR_UNAVAILABLE;
    if (!ensure_links()) return KILN_ERR_UNAVAILABLE;
    g_book.set_travel(travel_flags() != 0);
    return KILN_OK;
}

KilnResult KILN_CALL assign(KilnOwner owner, uint32_t npc_id, KilnStr plan_json, KilnRoutineDone done, void* user, uint64_t* ticket) {
    if (ticket) *ticket = 0;
    if (KilnResult rc = ready(); rc != KILN_OK) return rc;
    if (!plan_json.ptr) return KILN_ERR_INVALID_ARGUMENT;
    std::string problem;
    const KilnResult rc = g_book.assign(owner, npc_id, std::string_view(plan_json.ptr, plan_json.len), done, user, ticket, &problem);
    if (rc == KILN_ERR_INVALID_ARGUMENT) RT_W("assign for villager 0x%08x refused: %s", npc_id, problem.c_str());
    gate_noted(owner, "assignRoutine", npc_id, rc, "Routines.Assign");
    return rc;
}

KilnResult KILN_CALL remove(KilnOwner owner, uint32_t npc_id, KilnRoutineDone done, void* user, uint64_t* ticket) {
    if (ticket) *ticket = 0;
    if (KilnResult rc = ready(); rc != KILN_OK) return rc;
    const KilnResult rc = g_book.remove(owner, npc_id, done, user, ticket);
    gate_noted(owner, "removeRoutine", npc_id, rc, "Routines.Remove");
    return rc;
}

KilnResult KILN_CALL resume(KilnOwner owner, uint32_t npc_id, KilnRoutineDone done, void* user, uint64_t* ticket) {
    if (ticket) *ticket = 0;
    if (KilnResult rc = ready(); rc != KILN_OK) return rc;
    const KilnResult rc = g_book.resume(owner, npc_id, done, user, ticket);
    gate_noted(owner, "resumeRoutine", npc_id, rc, "Routines.Resume");
    return rc;
}

KilnResult KILN_CALL inspect(uint32_t npc_id, char* json, size_t cap, size_t* out_len) {
    if (!out_len || (cap && !json)) return KILN_ERR_INVALID_ARGUMENT;
    *out_len = 0;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    std::string text;
    if (!g_book.inspect(npc_id, text, &g_dispatch)) return KILN_ERR_NOT_FOUND;
    *out_len = text.size();
    if (text.size() > cap) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(json, text.data(), text.size());
    return KILN_OK;
}

void KILN_CALL revoke_owner(KilnOwner owner) { on_owner_retiring(owner, nullptr); }

KilnResult KILN_CALL restore(KilnOwner owner, uint32_t npc_id, KilnStr plan_json, uint64_t revision, uint32_t flags, KilnStr reason,
                             KilnRoutineDone done, void* user, uint64_t* ticket) {
    if (ticket) *ticket = 0;
    if (KilnResult rc = ready(); rc != KILN_OK) return rc;
    if (!plan_json.ptr || (flags & ~KILN_ROUTINE_RESTORE_SUSPENDED)) return KILN_ERR_INVALID_ARGUMENT;
    std::string problem;
    const KilnResult rc = g_book.restore(owner, npc_id, std::string_view(plan_json.ptr, plan_json.len), revision,
                                         (flags & KILN_ROUTINE_RESTORE_SUSPENDED) != 0, reason.ptr ? std::string_view(reason.ptr, reason.len) : std::string_view(),
                                         done, user, ticket, &problem);
    if (rc == KILN_ERR_INVALID_ARGUMENT) RT_W("restore for villager 0x%08x refused: %s", npc_id, problem.c_str());
    return rc;
}

KilnResult KILN_CALL claim_mod(KilnOwner owner, KilnStr mod_id) {
    if (!owner || !mod_id.ptr || !mod_id.len || mod_id.len > 128) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    g_book.claim(owner, std::string_view(mod_id.ptr, mod_id.len));
    return KILN_OK;
}

KilnResult KILN_CALL set_revision_floor(uint64_t floor) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!g_off.empty() || !world_runs()) return KILN_ERR_UNAVAILABLE;
    g_book.set_revision_floor(floor);
    return KILN_OK;
}

// since 0.2.0-dev.31.33
KilnResult KILN_CALL hold(KilnOwner owner, uint32_t npc_id, uint32_t flags) {
    if (KilnResult rc = ready(); rc != KILN_OK) return rc;
    const KilnResult rc = g_book.hold(owner, npc_id, flags);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
        static bool told = false;
        if (!told) RT_W("hold for villager 0x%08x refused: %u villagers are held already", npc_id, KILN_ROUTINES_MAX_HOLDS), told = true;
    }
    return rc;
}

KilnResult KILN_CALL release(KilnOwner owner, uint32_t npc_id) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!npc_id) return KILN_ERR_INVALID_ARGUMENT;
    return g_book.release(owner, npc_id);
}

// since 0.2.0-dev.31.33: the flags hold takes, none while the service cannot serve
uint32_t KILN_CALL hold_flags() { return g_serving.load() ? g_book.hold_flags_taken() : 0u; }

KilnResult KILN_CALL subscribe_events(KilnOwner owner, KilnRoutineEventFn fn, void* user, KilnHandle* out) {
    if (!owner || !fn || !out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    std::lock_guard lock(g_sub_mu);
    if (g_subs.size() >= 8) return KILN_ERR_UNAVAILABLE;
    g_subs.push_back(Subscriber{*out = g_next_sub++, owner, fn, user});
    return KILN_OK;
}

KilnResult KILN_CALL unsubscribe_events(KilnHandle handle) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    std::lock_guard lock(g_sub_mu);
    return std::erase_if(g_subs, [&](const Subscriber& s) { return s.handle == handle; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

// since 1.0
KilnResult KILN_CALL worker_rests(uint32_t npc_id) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    return npc_id ? g_book.worker_rests(npc_id) : KILN_ERR_INVALID_ARGUMENT;
}

// since 1.0: travel and jobs
KilnResult travel_ready() {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!travel_flags() || !world_runs()) return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}

KilnResult KILN_CALL set_place(KilnOwner owner, uint32_t npc_id, KilnStr name, const KilnRoutinePlace* place) {
    if (KilnResult rc = travel_ready(); rc != KILN_OK) return rc;
    if (!name.ptr) return KILN_ERR_INVALID_ARGUMENT;
    return g_book.set_place(owner, npc_id, std::string_view(name.ptr, name.len), place);
}

KilnResult KILN_CALL settle_job(KilnOwner owner, uint32_t npc_id, uint64_t invocation, uint32_t why) {
    if (KilnResult rc = travel_ready(); rc != KILN_OK) return rc;
    return g_book.settle_job(owner, npc_id, invocation, why);
}

const KilnRoutinesApi kTable = {{sizeof(KilnRoutinesApi), KILN_ROUTINES_VERSION}, &assign, &remove, &resume, &inspect, &revoke_owner,
                                &subscribe_events, &unsubscribe_events, &restore, &set_revision_floor, &claim_mod, &hold, &release,
                                &hold_flags, &set_place, &settle_job, &travel_flags, &worker_rests};

// --------------------------------------------------------------------------------------------------- start ----

// Everything the service needs on this build and side, or why not (with the row's reason code).
bool decide(std::string* why, uint32_t* reason) {
    const KilnStr feature = ks(KILN_ROUTINES_FEATURE);
    *reason = KILN_CAP_REASON_POLICY;
    if (kiln_caps_held(g_caps, feature)) return *why = "held until its game test", false;  // the gate's own row says which checks
    *reason = KILN_CAP_REASON_SYMBOL_MISSING;
    if (!g_api->feature || !g_api->feature(feature)) return *why = "the villager worker's functions are not found on this game build", false;
    const bool resolved[kSymbols] = {
        gf::routines::villagerWorker::is_resolved(),
        gf::routines::decideTask::is_resolved(),
        gf::routines::setState::is_resolved(),
        gf::routines::finishState::is_resolved(),
        gf::routines::setDecision::is_resolved(),
        gf::routines::sleepCheck::is_resolved(),
        gf::routines::processCommands::is_resolved(),
    };
    for (int i = 0; i < kSymbols; ++i) {
        if (!resolved[i]) return *why = std::string("function ") + kIds[i] + " is not resolved", false;
        // the function's code still takes the arguments the hooks pass (06b: one row per described symbol)
        if (!g_api->feature(ks(kSigFeatures[i]))) return *why = std::string(kSigFeatures[i]) + " is off: the function's code no longer fits its descriptor", false;
    }
    *reason = KILN_CAP_REASON_SERVICE_MISSING;
    if (!gf::bound()) return *why = "kiln.gate.functions is not here", false;
    if (!W || !W->component || !W->find || !W->component_hash) return *why = "kiln.world is not here", false;
    if (!g_spawn || g_spawn->header.size < offsetof(KilnSpawnApi, entity_info) + sizeof(void*) || !g_spawn->entity_info)
        return *why = "kiln.spawn is not here to name a villager's template", false;
    if (!g_api->feature(ks("world.lifecycle"))) return *why = "world stops are not seen on this build, so a routine could outlive its world", false;
    *reason = KILN_CAP_REASON_FAULTED;
    return check_layout(why);
}

void KILN_CALL on_ready(void*) {
    W = static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), 1));
    g_spawn = static_cast<const KilnSpawnApi*>(g_api->service(ks(KILN_SPAWN_SERVICE), KILN_SPAWN_VERSION));
    g_caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    std::string why;
    uint32_t reason = KILN_CAP_REASON_POLICY;
    if (!decide(&why, &reason)) {
        g_off = why;
        // A held or unresolved feature already has its row from the core; the service adds its own only for what the
        // core cannot know.
        if (reason == KILN_CAP_REASON_SERVICE_MISSING || reason == KILN_CAP_REASON_FAULTED) report_off(reason);
        RT_I("off: %s. The game chooses for every villager", why.c_str());
        return;
    }
    h_dynamic = W->component_hash(ks("DynamicActiveNpcState"));
    // since 1.0: resting the worker, or only that off
    uint32_t rest_reason = 0;
    if (decide_rest_worker(&g_rest_off, &rest_reason)) {
        g_rest_off.clear();
        g_book.set_looker(&look_at);
    } else {
        if (rest_reason) report_flag(KILN_ROUTINES_REST_WORKER_FEATURE, rest_reason, g_rest_off);
        RT_I("resting a villager's worker (KILN_ROUTINES_HOLD_REST_WORKER) is off: %s", g_rest_off.c_str());
    }
    // since 0.2.0-dev.32.3: keeping the home, or only that off
    uint32_t keep_reason = 0;
    if (decide_keep_home(&g_keep_off, &keep_reason)) {
        g_keep_off.clear();
    } else {
        if (keep_reason) report_keep_home(keep_reason, g_keep_off);
        RT_I("keeping a held villager's home is off: %s", g_keep_off.c_str());
    }
    take_hold_flags();
    // since 1.0: travel, or only that off
    if (decide_travel(&g_travel_off)) {
        g_travel_off.clear();
        g_travel_ready.store(true);
    } else {
        g_book.set_travel(false);
        RT_I("travel (goTo and job tasks) is off: %s", g_travel_off.c_str());
    }
    g_engine.game = Game{&next_worker,       &next_decide,     &next_set_state,   &next_finish_state, &game_set_decision,
                         &game_set_state,    &game_finish_state, &game_sleep_check, &next_sleep_check,  &game_mark_written, &next_commands, &next_adopt};
    KilnHandle h = 0;
    if (g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &on_pre, nullptr, &h) != KILN_OK ||
        g_api->subscribe_tick(g_owner, KILN_TICK_POST, &on_post, nullptr, &h) != KILN_OK ||
        g_api->subscribe_world(g_owner, &on_world, nullptr, &h) != KILN_OK) {
        g_off = "the tick or the world lifecycle could not be subscribed";
        report_off(KILN_CAP_REASON_FAULTED);
        RT_W("off: %s", g_off.c_str());
        return;
    }
    // a mod that unloads takes its routines with it, also when its managed side never says so
    if (const auto* hooks = static_cast<const KilnHooksApi*>(g_api->service(ks(KILN_HOOKS_SERVICE), KILN_HOOKS_VERSION));
        hooks && hooks->header.size >= offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(void*) && hooks->subscribe_owner_retiring)
        hooks->subscribe_owner_retiring(g_owner, &on_owner_retiring, nullptr, &h);
    g_off.clear();
    g_serving.store(true);
    RT_I("ready: the worker, the chooser and the setters resolved, the layout fits; the links go in with the first assignment");
}

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    gf::bind_from(api);
    g_gate_notes.init(api, owner);
    info->id = ks(KILN_ROUTINES_SERVICE);
    info->version = ks("1");
    info->on_ready = &on_ready;
    // The table is always there: what it cannot do on this build it answers with KILN_ERR_UNAVAILABLE, and the row
    // routines.decisions says why.
    return api->register_service(owner, ks(KILN_ROUTINES_SERVICE), &kTable);
}
