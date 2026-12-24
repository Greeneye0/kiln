// SPDX-License-Identifier: MIT
// kiln.routines: the hooks on the villager worker, its task chooser and the two setters it reports through.
// Evidence and the order of the game's own chooser: docs/re (villager routines), chapter 16g of the engine dossier.
//
//   Worker(ctx)             authorizes: the context's villager has an assignment and its DynamicActiveNpcState is at
//                           the address this step's Pre saw. The authorization is the thread's, for this one call.
//   DecideTask(ctx, phase)  owned and active: phase 2 runs the game's (a no-op there), phase 3 records the pause,
//                           phases 0, 1 and 4 take the plan's task. A call from inside the chooser's own setters
//                           (SetState runs the old state's exit and the new one's enter at once) chooses nothing.
//   SetState, FinishState   observe: where the task stands (started, completed, refused, taken by a safety state).
//   ProcessCommands(ctx)    a Reset or GoTo command the worker takes (seen as the SetState inside it) for an owned,
//                           active villager suspends its routine until the owner resumes it (chapter 16g §4.3); the
//                           game decides for it from that moment. Commands the game ignores change nothing.
//   SleepCheck(ctx)         the game's own check (it puts the villager to bed when it says yes) runs exactly once for
//                           a villager the service does not own, a suspended one, one whose task is the game's own
//                           choice or Sleep, and an undecided one whose current window wants Vanilla or Sleep. For an
//                           awake task of the plan (Idle, Roam, Sit, Inspect, GoTo, Job) — and before the first
//                           decision when the current window wants one — the keep-awake prefix runs instead and the
//                           answer is no: the marks and the one flag write of the game's own "no" path, no setter, no
//                           state, decision or failure count touched (chapter 16g §4.1); before the first decision, a
//                           pre-existing Sleep is finished through FinishState(0) (FinishTask -> bedside teleport ->
//                           DecideTask) and a pre-existing trip to bed (FindBed, or GoToTarget with WantsSleep) is
//                           ended through DecideTask so the plan starts promptly. Inside one decision the check runs
//                           once: a second call (a Sleep the game did not allow, then a vanilla fallback whose chooser
//                           asks again) gets the first call's answer.
//   Holds (since 0.2.0-dev.31.33): a villager Kiln holds (Follow, GoTo with a hold) is owned like an assigned one with
//                           hold_plan(): Idle at every decision, the keep-awake prefix at every SleepCheck outside one (also
//                           before its first decision: it may be walking the GoTo that brought it), and no command it takes
//                           counts as manual (Kiln's own re-sent GoTo is one of them).
//   A hold that gets him up (since 0.2.0-dev.32.3, KILN_ROUTINES_HOLD_GET_UP: Kiln.Creatures' Follow): at the SleepCheck
//                           of the interrupt pass, a held villager in Sleep is finished with the game's FinishState, so
//                           the game's FinishTask gets him off the bed (its sequence, the teleport beside the bed).
//   A hold the game's roam never takes (since 0.2.0-dev.32.3, KILN_ROUTINES_HOLD_NO_ROAM: Kiln.Creatures' Follow): a
//                           SetState(Roam) outside a command becomes SetState(Idle), and a Roam whose target the walker
//                           dropped becomes Idle at the interrupt pass's SleepCheck (before Roam would pick a point
//                           around his home).
//   Keeping the home (since 0.2.0-dev.32.3, KILN_ROUTINES_HOLD_KEEP_HOME: Kiln.Creatures' Follow, HoldAt and Stay; also the
//                           tail after such a hold and a PASSIVE hold): the home at the worker's start is put back at the
//                           return from base adoption (before every interrupt/FSM path) when the game's base adoption moved it
//                           in this update; a Reset taken in the update stays. Whoever decides for him.
//   A hold that skips the worker (since 0.2.0-dev.31.33, KILN_ROUTINES_HOLD_SKIP_WORKER: a fighting villager whose enemy
//                           brain moves him): Worker returns without the game's worker, so nothing of it runs for him
//                           (commands, the interrupt pass, the state machine, the way home); none of the nested hooks
//                           sees him. A stale or foreign copy still runs the game's worker.
//   A hold that rests the worker (since 1.0, KILN_ROUTINES_HOLD_REST_WORKER: a villager a mod's own brain drives): like the
//                           hold above while he stands in Idle and nobody wants anything of his worker. Worker first looks
//                           into the command list ProcessCommands is about to walk (read only): with a command for him, or
//                           while he talks with a player, the game's whole worker runs, as under a plain hold, until he has
//                           been quiet in Idle for kRestAfter updates. Never the command handler alone: the worker seeds
//                           his random numbers before it calls it. While a brain drives him the game does not call his
//                           worker at all (it needs the SteeringAgent the drive took): the book says then whether he is
//                           still at rest (state.h, Stance), and ProcessCommands gets what was sent to him meanwhile once
//                           it runs for him again (Kept).
//   Travel (since 1.0, goTo and job): at a decision the plan's place for the window is walked to the way the game's GoTo
//                           command walks (SetDecision(WantsRoam), SetState(Roam), the point into currentTargetPosition),
//                           without a command, so a command the villager takes meanwhile is still a manual one; or, when
//                           Pre saw him stand there, he stands (Idle). A Roam the game enters by itself while the walk
//                           runs (after a player's talk, after its way home) gets the place's point again; a place that
//                           moved is aimed again at the interrupt pass; a point the walker gave up ends the walk where he
//                           stands (Idle, no roam around home). How the walk ended is noted only: the arrival is the tick
//                           thread's, from the server's own position (state.cpp, Pre). A job at its station keeps its one
//                           invocation through the game's idle cycles in the same window.
#include "engine.h"

#include <cmath>
#include <cstring>
#include <limits>

namespace kroutines {

namespace {

// The worker call this thread is in. Set by on_worker for the time of the game's worker, read by the nested hooks.
struct Auth {
    void* ctx = nullptr;
    const Bind* slot = nullptr;
    bool choosing = false;
    int8_t sleep_answer = -1;  // the game's SleepCheck answer in this decision: -1 not asked yet, 0 no, 1 yes
    // since 0.2.0-dev.32.3 (keep_home): his home at the start of this worker call, to keep; a Reset taken in this call
    bool keep = false, reset = false;
    uint8_t home[12] = {};
    // since 1.0: the update's own command list while ProcessCommands walks one with a kept command instead
    const uint8_t* own_list = nullptr;
    bool swapped = false;
    // since 1.0: invocation serial of a travel walk whose FinishState(1) is running right now (0 = none; a decision inside it is after that walk)
    uint64_t walk_failed = 0;
};
thread_local Auth t_auth;
// Inside the game's ProcessCommands on this thread: a SetState now is a command the worker took (Reset or GoTo).
thread_local bool t_in_command = false;

// The worker call owns the context and the plan decides for it: assigned, the address Pre saw, not suspended, and no
// manual command reached it in this step.
inline bool deciding(const Auth& a, void* ctx) noexcept {
    return a.slot && a.ctx == ctx && a.slot->active && !a.slot->runtime->manual;
}

template <class T>
inline T read(const void* base, uint32_t offset) noexcept {
    T v;
    std::memcpy(&v, static_cast<const char*>(base) + offset, sizeof v);
    return v;
}
template <class T>
inline void put(void* base, uint32_t offset, T v) noexcept {
    std::memcpy(static_cast<char*>(base) + offset, &v, sizeof v);
}

inline uint8_t terminal_of(Kind k) noexcept {
    switch (k) {
        case Kind::Idle: return native::Idle;
        case Kind::Roam: return native::Roam;
        case Kind::Sit: return native::Sitting;
        case Kind::Inspect: return native::Interacting;
        case Kind::Sleep: return native::Sleep;
        default: return 0;
    }
}

// The states a task passes through before its terminal one.
inline bool preparatory(Kind k, uint8_t state) noexcept {
    switch (k) {
        case Kind::Sit:
        case Kind::Inspect: return state == native::FindTarget || state == native::GoToTarget;
        case Kind::Sleep: return state == native::FindBed || state == native::GoToTarget;
        default: return false;
    }
}

inline bool running(const Runtime& rt) noexcept {
    return rt.state == TaskState::Chosen || rt.state == TaskState::Started || rt.state == TaskState::Working;
}

// Hours of the day as the game turns them into its clock's nanoseconds: double(hours) * 3.6e12, cut toward zero
// (cvttsd2si; a value it cannot hold becomes INT64_MIN there, and here, without undefined behaviour).
inline int64_t hours_ns(float hours) noexcept {
    const double ns = static_cast<double>(hours) * 3.6e12;
    if (!(ns > -9.2e18 && ns < 9.2e18)) return INT64_MIN;
    return static_cast<int64_t>(ns);
}

}  // namespace

const std::shared_ptr<const Plan>& hold_plan() {
    static const std::shared_ptr<const Plan> plan = [] {
        auto p = std::make_shared<Plan>();
        p->key = "kiln:hold";
        p->mod = "kiln";
        p->version = 1;
        p->windows.push_back(Window{0, 0, true, 0, Kind::Idle});
        p->fallback = Kind::Idle;
        p->hash = sha256_hex(canonical(p->version, p->windows, p->fallback));
        return std::shared_ptr<const Plan>(std::move(p));
    }();
    return plan;
}

const char* task_state_name(TaskState s) {
    static const char* const names[] = {"None", "Chosen", "Started", "Completed", "Refused", "Suspended", "Working"};
    return names[static_cast<size_t>(s)];
}

const char* reason_text(Reason r) {
    static const char* const names[] = {"",        "NativeSleepNotCurrentlyAllowed", "TaskFailed",      "NoTransition", "SafetyInterrupt",
                                        "Interrupted", "Replaced",                   "ManualSuspended", "Removed",      "WorldStopped",
                                        // since 1.0: travel
                                        "PlaceMissing", "TargetGone", "StationBusy", "NoIngredients", "NoOutputSpace", "ShortOfPlace",
                                        "OtherFloor", "Unreachable", "Teleported", "HomeReturn", "Unloaded", "LeftPlace", "JobFailed"};
    static_assert(sizeof names / sizeof names[0] == static_cast<size_t>(Reason::JobFailed) + 1, "a name for every reason");
    return names[static_cast<size_t>(r)];
}

void Runtime::push(TaskState to, Reason reason) noexcept {
    const TaskEvent e{invocation, window, task, state, to, reason};
    if (n_events < kEvents) events[n_events++] = e;
    else {
        events[kEvents - 1] = e;
        ++dropped;
    }
    state = to;
    if (reason != Reason::None) last_reason = reason;
}

const Bind* Engine::Snapshot::find(uint32_t npc_id) const noexcept {
    if (slots.empty() || !npc_id) return nullptr;
    const size_t mask = slots.size() - 1;
    for (size_t i = (npc_id * 0x9e3779b1u) & mask, n = 0; n < slots.size(); i = (i + 1) & mask, ++n) {
        if (slots[i].npc_id == npc_id) return &slots[i];
        if (!slots[i].npc_id) return nullptr;
    }
    return nullptr;
}

void Engine::publish(std::vector<Bind> binds, uint64_t step) {
    auto* next = new Snapshot;
    next->step = step;
    size_t size = 8;
    while (size < binds.size() * 2) size <<= 1;
    next->slots.resize(size);
    const size_t mask = size - 1;
    for (auto& b : binds) {
        if (!b.npc_id || !b.dynamic || !b.plan || !b.runtime) continue;  // not in the world this step: the game's code runs
        size_t i = (b.npc_id * 0x9e3779b1u) & mask;
        while (next->slots[i].npc_id && next->slots[i].npc_id != b.npc_id) i = (i + 1) & mask;
        next->slots[i] = std::move(b);
    }
    const Snapshot* old = live_.exchange(next, std::memory_order_acq_rel);
    delete retired_[1];
    retired_[1] = retired_[0];
    retired_[0] = old;
}

void Engine::clear() {
    const Snapshot* old = live_.exchange(nullptr, std::memory_order_acq_rel);
    delete retired_[1];
    retired_[1] = retired_[0];
    retired_[0] = old;
}

Engine::~Engine() {
    delete live_.load();
    delete retired_[0];
    delete retired_[1];
}

uint8_t Engine::state_of(void* ctx) const noexcept {
    const void* dyn = read<const void*>(ctx, layout.ctx_dynamic);
    return dyn ? read<uint8_t>(dyn, layout.dyn_state) : 0;
}

uint8_t Engine::decision_of(void* ctx) const noexcept {
    const void* dyn = read<const void*>(ctx, layout.ctx_dynamic);
    return dyn ? read<uint8_t>(dyn, layout.dyn_decision) : 0;
}

// Since 0.2.0-dev.32.3 (Living Legends #51, KILN_ROUTINES_HOLD_KEEP_HOME): his home as this worker call starts, read
// through the context's ActiveNpcStateSaved record, which must be the one this step's Pre saw; a zero home (the game's
// "none", which its Start fills) is not kept. A mod's Villager.SetHome (kiln.world, between updates) and a Reset of an
// earlier update are simply the home of this update.
void Engine::snapshot_home(void* ctx, const Bind& slot) {
    if (!layout.ctx_saved) return;  // routines.keep_home is off on this build
    const uint8_t* rec = read<const uint8_t*>(ctx, layout.ctx_saved);
    if (!rec || !slot.saved) return;
    if (reinterpret_cast<uintptr_t>(rec) != slot.saved) {
        stats.home_mismatches.fetch_add(1, std::memory_order_relaxed);  // not his record: nothing is written
        return;
    }
    std::memcpy(t_auth.home, rec, sizeof t_auth.home);
    static constexpr uint8_t kNone[sizeof t_auth.home] = {};
    t_auth.keep = std::memcmp(t_auth.home, kNone, sizeof kNone) != 0;
}

// The game's base adoption (S 0x1f55f0, C 0x458e90: more than 150 m from home inside a player base, his position becomes
// his home, every update while it holds) moved his home in this update: it goes back, through the record's write tracker
// as the game's own write went (S 0x1ef500), before the state machine and npc_bed read it. A Reset taken in this update
// stays. `pass`: return from adoption (a player is near, the adoption has run): a tail that sees his home left alone there
// is done.
void Engine::keep_home(void* ctx, bool pass) {
    const Bind* slot = t_auth.slot;
    if (!slot) return;
    const bool done_if_same = pass && slot->tail && slot->keep;
    if (!t_auth.keep) {
        if (done_if_same) slot->keep->tail_done = true;  // nothing of his to keep
        return;
    }
    if (t_auth.reset) return;
    uint8_t* rec = read<uint8_t*>(ctx, layout.ctx_saved);
    if (!rec) return;
    if (std::memcmp(rec, t_auth.home, sizeof t_auth.home) == 0) {
        if (done_if_same) slot->keep->tail_done = true;
        return;
    }
    mark(ctx, layout.ctx_saved, layout.ctx_saved_tracker);
    rec = read<uint8_t*>(ctx, layout.ctx_saved);  // the tracker may have moved the record
    if (!rec) return;
    std::memcpy(rec, t_auth.home, sizeof t_auth.home);
    stats.homes_kept.fetch_add(1, std::memory_order_relaxed);
}

// Since 0.2.0-dev.32.3: NpcCommon.currentTargetPosition is (0, 0, 0), the game's "no point" (its walker writes zeros when it
// gives a point up; Roam compares against zero with a small tolerance, S 0x47680). False without the offset.
bool Engine::target_dropped(void* ctx) const noexcept {
    if (!layout.common_target) return false;
    const void* common = read<const void*>(ctx, layout.ctx_common);
    if (!common) return false;
    float t[3];
    std::memcpy(t, static_cast<const char*>(common) + layout.common_target, sizeof t);
    // The game's relative/absolute float comparison (S 0x47680 / C 0x11f2c0) reduces to <= FLT_EPSILON against zero.
    constexpr float epsilon = std::numeric_limits<float>::epsilon();
    return std::fabs(t[0]) <= epsilon && std::fabs(t[1]) <= epsilon && std::fabs(t[2]) <= epsilon;
}

// Since 1.0: the villager's command in this update's list, the first, as ProcessCommands finds it (S 0x1f6dd0, C 0x45c8a0).
// `odd`: no list, no blocks, more events than a list can hold, an end before the count.
const uint8_t* Engine::command_for(void* ctx, uint32_t npc_id, bool* odd) const noexcept {
    *odd = true;
    const auto* list = read<const uint8_t*>(ctx, layout.ctx_commands);
    if (!list) return nullptr;
    const uint32_t count = read<uint32_t>(list, layout.commands_count);
    if (!count) return *odd = false, nullptr;
    if (count > commands::kMost) return nullptr;
    const auto* blocks = read<const uint8_t*>(list, layout.commands_blocks);
    const auto block = [blocks](uint16_t number) { return number && blocks ? blocks + (number - 1u) * size_t{commands::kBlock} : nullptr; };
    const uint8_t* b = block(read<uint16_t>(list, layout.commands_first));
    uint32_t at = 0;
    for (uint32_t i = 0; b && i < count; ++i, at += commands::kSize) {
        if (at + commands::kSize > commands::kBlock - commands::kHead) {
            at = 0;
            if (!(b = block(read<uint16_t>(b, commands::kNext)))) break;
        }
        const uint8_t* event = b + commands::kHead + at;
        if (read<uint32_t>(event, commands::kNpcId) == npc_id) return *odd = false, event;
    }
    *odd = !b;
    return nullptr;
}

// Since 1.0: ProcessCommands is about to run for a villager with kept commands: it gets the oldest of them, through a list
// of one in place of the update's own, so it takes it as it takes any. A command sent to him for this very update came
// after them and waits its turn.
void Engine::hand_over(void* ctx) noexcept {
    const Bind* slot = t_auth.slot;
    if (!slot || t_auth.ctx != ctx || t_auth.swapped || !slot->kept || !slot->kept->count || !layout.ctx_commands) return;
    Kept& kept = *slot->kept;
    bool odd = false;
    if (const uint8_t* now = command_for(ctx, slot->npc_id, &odd)) {
        kept.add(now);
        stats.kept_commands.fetch_add(1, std::memory_order_relaxed);
    }
    std::memcpy(kept.block + commands::kHead, kept.events[0], commands::kSize);
    kept.drop_first();
    put<uint16_t>(kept.list, layout.commands_first, 1);
    put<const uint8_t*>(kept.list, layout.commands_blocks, kept.block);
    put<uint32_t>(kept.list, layout.commands_count, 1);
    t_auth.own_list = read<const uint8_t*>(ctx, layout.ctx_commands);
    t_auth.swapped = true;
    put<const uint8_t*>(ctx, layout.ctx_commands, kept.list);
    stats.handed_commands.fetch_add(1, std::memory_order_relaxed);
}

// Since 1.0: whether the game's worker rests in this update of a villager held with KILN_ROUTINES_HOLD_REST_WORKER. Only in
// Idle: a walk, a seat or the way out of a bed is the worker's to finish.
bool Engine::rests(void* ctx, const Bind& slot) noexcept {
    Runtime& rt = *slot.runtime;
    const void* common = layout.ctx_commands ? read<const void*>(ctx, layout.ctx_common) : nullptr;
    // a command waits: one kept for him, one of this update, or a list that cannot be walked (the worker runs then, so that
    // nothing sent to him is missed)
    bool odd = false;
    if (!common || state_of(ctx) != native::Idle || (read<uint8_t>(common, layout.common_flags) & layout.talking) ||
        (slot.kept && slot.kept->count) || command_for(ctx, slot.npc_id, &odd) || odd) {
        rt.quiet = 0;
        return false;
    }
    if (rt.quiet < kRestAfter) {
        ++rt.quiet;
        return false;
    }
    rt.rested = true;
    return true;
}

Engine::WorkerAction Engine::on_worker_before(void* ctx) {
    stats.workers.fetch_add(1, std::memory_order_relaxed);
    const Snapshot* snap = live_.load(std::memory_order_acquire);
    // a worker inside a worker on one thread is not something the game does: stay out of it
    if (!snap || !ctx || t_auth.ctx) return WorkerAction::Pass;
    const void* tmpl = read<const void*>(ctx, layout.ctx_template);
    const void* dyn = read<const void*>(ctx, layout.ctx_dynamic);
    const Bind* slot = tmpl && dyn ? snap->find(read<uint32_t>(tmpl, 0)) : nullptr;
    if (!slot) return WorkerAction::Pass;
    // Another world's copy of the villager, or a record that moved since Pre: the game's code for this step.
    if (slot->dynamic != reinterpret_cast<uintptr_t>(dyn)) {
        stats.stale.fetch_add(1, std::memory_order_relaxed);
        return WorkerAction::Pass;
    }
    slot->runtime->native_state = read<uint8_t>(dyn, layout.dyn_state);
    if (slot->skip_worker) {
        // another brain moves him this step: the game's worker stays out (the record is left as it was)
        stats.skipped_workers.fetch_add(1, std::memory_order_relaxed);
        return WorkerAction::Skip;
    }
    if (slot->rest_worker) {
        slot->runtime->called = true;
        if (rests(ctx, *slot)) {
            stats.rested_workers.fetch_add(1, std::memory_order_relaxed);
            return WorkerAction::Skip;
        }
    }
    stats.owned.fetch_add(1, std::memory_order_relaxed);
    t_auth = Auth{ctx, slot, false};
    if (slot->keep_home) snapshot_home(ctx, *slot);
    return WorkerAction::Owned;
}

void Engine::on_worker_after(void* ctx, bool owned) {
    if (!owned) return;
    if (t_auth.slot && t_auth.ctx == ctx) t_auth.slot->runtime->native_state = state_of(ctx);
    // The walker can clear its target after SleepCheck. Record that before the next Pre can judge proximity.
    if (deciding(t_auth, ctx)) {
        auto& rt = *t_auth.slot->runtime;
        if (rt.state == TaskState::Started && travels(rt.task) && rt.walking && state_of(ctx) == native::Roam && target_dropped(ctx)) {
            rt.walk = static_cast<uint8_t>(Walk::Dropped);
            rt.walking = false;
            rt.stop_walk = true;
            stats.walks_dropped.fetch_add(1, std::memory_order_relaxed);
        }
    }
    if (t_auth.keep) keep_home(ctx, false);  // defensive: any other home write in the worker
    if (t_auth.swapped && t_auth.ctx == ctx) put<const uint8_t*>(ctx, layout.ctx_commands, t_auth.own_list);  // defensive: as on_commands_after
    t_auth = Auth{};
}

void Engine::on_worker(void* ctx) {
    const WorkerAction act = on_worker_before(ctx);
    if (act == WorkerAction::Skip) return;
    game.worker_next(ctx);
    on_worker_after(ctx, act == WorkerAction::Owned);
}

void Engine::on_decide(void* ctx, uint8_t phase) {
    const Auth a = t_auth;
    if (!deciding(a, ctx) || phase == native::PhaseExit) {
        stats.passed.fetch_add(1, std::memory_order_relaxed);
        return game.decide_next(ctx, phase);
    }
    Runtime& rt = *a.slot->runtime;
    if (a.choosing) {
        // the chooser's own SetState entered DecideTask again: the next update decides, not this call
        stats.nested.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (phase == native::PhasePause) {
        rt.paused = true;
        stats.paused.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (phase == native::PhaseResume) stats.resumes.fetch_add(1, std::memory_order_relaxed);
    rt.paused = false;
    choose(ctx, phase, *a.slot);
}

void Engine::choose(void* ctx, uint8_t phase, const Bind& slot) {
    Runtime& rt = *slot.runtime;
    stats.decisions.fetch_add(1, std::memory_order_relaxed);
    if (slot.hold) stats.held_decisions.fetch_add(1, std::memory_order_relaxed);
    ++rt.decisions;
    const void* time = read<const void*>(ctx, layout.ctx_time);
    const int32_t minute = time ? minute_of(read<int64_t>(time, layout.time_now)) : 0;
    int32_t window = slot.plan->select(minute);

    // Since 1.0: a job at work, or a goTo that arrived. The game's Idle there ran out and asked again; the same window, the
    // same place where he stands: the work goes on under its one invocation (its owner settles it), the arrival stays
    // the arrival, and he stands again. Away from it (or the place moved) the window's task starts again: the walk back.
    if (window == rt.window && ((rt.task == Kind::Job && rt.state == TaskState::Working) ||
                                (rt.task == Kind::GoTo && rt.state == TaskState::Completed))) {
        const Place* p = slot.place(window);
        if (p && p->set && p->at && p->serial == rt.aim_serial) {
            t_auth.choosing = true;
            stand(ctx);
            t_auth.choosing = false;
            rt.native_state = state_of(ctx);
            return;
        }
    }

    // Since 1.0: a travel task whose walk just failed or dropped its point. The game goes from a failed Roam (or an Idle
    // after a dropped target) on to the next decision in the same worker call, also inside its FinishState, so Pre never gets
    // to judge that walk: refused here, with Unreachable for a dropped point or what Pre worked out from where he stands, and
    // the fallback runs once. A place that moved since the walk was aimed is walked to again.
    const bool walk_failed = t_auth.walk_failed != 0 && t_auth.walk_failed == rt.invocation;
    t_auth.walk_failed = 0;
    const bool dropped = rt.walk == static_cast<uint8_t>(Walk::Dropped);
    const bool failed = walk_failed || rt.walk == static_cast<uint8_t>(Walk::Failed) || dropped;
    if (failed && travels(rt.task) && rt.state == TaskState::Started) {
        const Place* p = slot.place(rt.window);
        if (p && p->set && p->serial == rt.aim_serial) {
            rt.push(TaskState::Refused, dropped ? Reason::Unreachable : p->failed);
            rt.skip_window = rt.window;
            rt.walk = static_cast<uint8_t>(Walk::None);
            rt.walking = false;
        }
    }

    // What the last decision started and nothing closed: the game's own choice has no end the hooks can name, so a
    // new decision is its end; a task of the plan that was still running was taken over by something else.
    if (running(rt)) rt.push(rt.task == Kind::Vanilla ? TaskState::Completed : TaskState::Suspended,
                             rt.task == Kind::Vanilla ? Reason::None : Reason::Interrupted);

    if (window >= 0 && window == rt.skip_window) window = -1;  // refused last time: the fallback once, then again
    rt.skip_window = Runtime::kNoSkip;
    t_auth.sleep_answer = -1;  // a new decision asks the game's sleep check afresh
    enter(ctx, phase, slot, window, slot.plan->task_at(window));
}

void Engine::enter(void* ctx, uint8_t phase, const Bind& slot, int32_t window, Kind kind) {
    Runtime& rt = *slot.runtime;
    rt.invocation = invocations_.fetch_add(1, std::memory_order_relaxed) + 1;
    rt.stop_walk = false;
    rt.walk = static_cast<uint8_t>(Walk::None);
    rt.walking = false;
    rt.window = window;
    rt.task = kind;
    rt.state = TaskState::None;
    rt.push(TaskState::Chosen, Reason::None);

    t_auth.choosing = true;
    bool started = true;
    Reason refused = Reason::None;
    switch (kind) {
        case Kind::Idle:
            game.set_decision(ctx, native::WantsIdle);
            game.set_state(ctx, native::Idle);
            break;
        case Kind::Roam:
            game.set_decision(ctx, native::WantsRoam);
            game.set_state(ctx, native::Roam);
            break;
        case Kind::Sit:
        case Kind::Inspect:
            game.set_decision(ctx, kind == Kind::Sit ? native::WantsSit : native::WantsInteract);
            // FinishState takes the game's own way from DecideTask into the target search
            if (!game.finish_state(ctx, 0)) started = false, refused = Reason::NoTransition;
            break;
        case Kind::Sleep:
            // The game's own sleep check, once: when it says yes it has already taken FindBed; when it says no,
            // sleep is not allowed now and nothing forces it.
            if (!game.sleep_check(ctx)) started = false, refused = Reason::SleepNotAllowed;
            break;
        case Kind::GoTo:
        case Kind::Job: {
            // Since 1.0: the window's place as Pre resolved it for him. None: refused with why (the fallback runs once).
            // There already: he stands (Pre makes it the arrival, or the job's work). Else the game's own walk there.
            const Place* p = slot.place(window);
            if (!p || !p->set) {
                started = false, refused = p ? p->refusal : Reason::PlaceMissing;
                break;
            }
            std::memcpy(rt.aim, p->pos, sizeof rt.aim);
            rt.aim_serial = p->serial;
            if (p->at) stand(ctx);
            else if (walk(ctx, p->pos)) rt.walking = true;
            else started = false, refused = Reason::Unreachable;  // no target offset: never reached (travel is off then)
            break;
        }
        default:  // Vanilla: the game's chooser, once
            game.decide_next(ctx, phase);
            break;
    }
    t_auth.choosing = false;
    rt.native_state = state_of(ctx);

    if (started) {
        rt.push(TaskState::Started, Reason::None);
        return;
    }
    rt.push(TaskState::Refused, refused);
    if (kind == Kind::Sleep) {
        // the fallback is a task of its own, below every window; it is never Sleep (the plan's check)
        enter(ctx, phase, slot, -1, slot.plan->fallback);
        return;
    }
    rt.skip_window = window;
}

// Since 1.0: the game's GoTo command without a command (S 0x1f347a, 0x1f353c: SetState(Roam), then the target; Roam's
// enter has already picked a point around home, which the target overwrites, as the command's does). The write goes
// through NpcCommon's write tracker, and the record is read again after the mark (the tracker may move it).
bool Engine::walk(void* ctx, const float pos[3]) {
    if (!layout.common_target) return false;
    game.set_decision(ctx, native::WantsRoam);
    game.set_state(ctx, native::Roam);
    mark(ctx, layout.ctx_common, layout.ctx_common_tracker);
    uint8_t* common = read<uint8_t*>(ctx, layout.ctx_common);
    if (!common) return false;
    std::memcpy(common + layout.common_target, pos, 12);
    stats.walks.fetch_add(1, std::memory_order_relaxed);
    return true;
}

// Since 1.0: he stands where he is, the game's own Idle (as a hold stands him).
void Engine::stand(void* ctx) {
    game.set_decision(ctx, native::WantsIdle);
    game.set_state(ctx, native::Idle);
}

Engine::SetStateFrame Engine::on_set_state_before(void* ctx, uint8_t& state) {
    // since 0.2.0-dev.32.3: a Reset the worker takes (SetState(Start) inside ProcessCommands) writes the command's home
    if (t_in_command && state == native::Start && t_auth.slot && t_auth.ctx == ctx) t_auth.reset = true;
    const Auth a = t_auth;
    if (t_in_command && a.ctx == ctx && a.slot && a.slot->tail && a.slot->keep) a.slot->keep->stop_walk = false;
    // Only GoTo can be the Follow intent still in flight at Resume. A Reset is a new home order.
    if (t_in_command && deciding(a, ctx) && a.slot->resumed && state == native::Roam && !a.slot->hold)
        stats.dropped_intents.fetch_add(1, std::memory_order_relaxed);
    if (t_in_command && deciding(a, ctx) && (!a.slot->resumed || state != native::Roam) && !a.slot->hold) {
        // The worker takes a Reset or GoTo for this villager (the game sets the state of a command it takes, also the
        // state it is in already): the routine is suspended until its owner resumes it, before the game's SetState runs
        // the new state's enter. From here on in this step the game decides; Post makes the suspension the assignment's.
        Runtime& rt = *a.slot->runtime;
        rt.stop_walk = false;
        rt.walking = false;
        rt.manual = true;
        stats.manual.fetch_add(1, std::memory_order_relaxed);
        if (running(rt)) rt.push(TaskState::Suspended, Reason::ManualSuspended);
    }
    // Since 0.2.0-dev.32.3 (Living Legends #50): a Roam the game enters by itself (after WaitingCloseToPlayer, after a seat,
    // after the way home) walks to a random point around his home when no target is set (Roam's enter, S 0x1ec460). A
    // hold with KILN_ROUTINES_HOLD_NO_ROAM takes the game's Idle instead; a command's Roam (a GoTo) is the command's.
    if (state == native::Roam && !t_in_command && !a.choosing && deciding(a, ctx) && a.slot->hold && a.slot->no_roam) {
        stats.roams_stood.fetch_add(1, std::memory_order_relaxed);
        state = native::Idle;
    }
    return SetStateFrame{a.slot, a.ctx, a.choosing, t_in_command};
}

void Engine::on_set_state_after(void* ctx, uint8_t state, const SetStateFrame& frame) {
    if (!frame.slot || frame.ctx != ctx) return;
    Runtime& rt = *frame.slot->runtime;
    rt.native_state = state_of(ctx);
    const Auth a{frame.ctx, frame.slot, frame.choosing};
    if (frame.choosing || !deciding(a, ctx) || !running(rt)) return;
    if (state == native::AvoidBuildingCursor || state == native::AvoidWater || state == native::InsideWater) {
        rt.push(TaskState::Suspended, Reason::Safety);
        return;
    }
    if (travels(rt.task) && (state == native::WaitingCloseToPlayer || state == native::GoToTarget)) {
        rt.push(TaskState::Suspended, Reason::Interrupted);
        rt.walking = false;
        return;
    }
    // Since 1.0: a Roam the game enters by itself while a travel task walks (after a player's talk, WaitingCloseToPlayer's
    // success; after its way home's teleport) has a cleared point, and Roam's enter picked one around his home: the place's
    // point goes back in, as a command's target would. A command's Roam is the command's (it suspends the routine).
    if (state == native::Roam && !frame.command && travels(rt.task) && rt.state == TaskState::Started && rt.walking) {
        const Place* p = frame.slot->place(rt.window);
        if (p && p->set && walk_target(ctx, p->pos)) {
            std::memcpy(rt.aim, p->pos, sizeof rt.aim);
            rt.aim_serial = p->serial;
            stats.reaims.fetch_add(1, std::memory_order_relaxed);
        }
    }
}

void Engine::on_set_state(void* ctx, uint8_t state) {
    const SetStateFrame frame = on_set_state_before(ctx, state);
    game.set_state_next(ctx, state);
    on_set_state_after(ctx, state, frame);
}

Engine::FinishFrame Engine::on_finish_state_before(void* ctx, uint8_t condition) {
    const Auth a = t_auth;
    const bool watch = deciding(a, ctx) && !a.choosing;
    FinishFrame frame{a.slot, a.ctx, watch, false, watch ? state_of(ctx) : uint8_t{0}, watch ? a.slot->runtime->invocation : 0ull};
    if (watch) {
        const Runtime& rt = *a.slot->runtime;
        if (condition == 1 && frame.before == native::Roam && travels(rt.task) && rt.state == TaskState::Started && rt.walking &&
            t_auth.walk_failed != frame.invocation) {
            t_auth.walk_failed = frame.invocation;
            frame.set_walk_failed = true;
        }
    }
    return frame;
}

void Engine::on_finish_state_after(void* ctx, uint8_t condition, const FinishFrame& frame, bool ran) {
    if (!frame.watch) return;
    if (frame.set_walk_failed && t_auth.walk_failed == frame.invocation) t_auth.walk_failed = 0;  // what follows in this call goes by Runtime::walk
    if (!ran) return;
    Runtime& rt = *frame.slot->runtime;
    // The game's FinishState can enter DecideTask at once (its SetState runs the new state's enter): the plan then chose
    // the next task inside this call, and this finish belongs to the task before it, which that decision closed.
    if (rt.invocation != frame.invocation) {
        rt.native_state = state_of(ctx);
        return;
    }
    rt.native_state = state_of(ctx);
    if (rt.state != TaskState::Started || rt.task == Kind::Vanilla || rt.task == Kind::None) return;
    if (travels(rt.task)) {
        // Since 1.0: the game's walk under a travel task ended: Roam's walker reached its point (FinishState(0), Roam to
        // Idle) or failed (FinishState(1)). Only noted: Pre judges it from where the server has him, or the next decision
        // does when the game asks before that (choose()).
        if (frame.before == native::Roam && rt.walking) {
            rt.walk = static_cast<uint8_t>(condition == 0 ? Walk::Arrived : Walk::Failed);
            rt.walking = false;
        }
        return;
    }
    const bool terminal = frame.before == terminal_of(rt.task);
    if (!terminal && !preparatory(rt.task, frame.before)) return;  // a state that is not this task's
    if (condition == 1) {
        rt.push(TaskState::Refused, Reason::TaskFailed);
        rt.skip_window = rt.window;
    } else if (condition == 0 && terminal) {
        rt.push(TaskState::Completed, Reason::None);
    }
}

bool Engine::on_finish_state(void* ctx, uint8_t condition) {
    const FinishFrame frame = on_finish_state_before(ctx, condition);
    const bool moved = game.finish_state_next(ctx, condition);
    on_finish_state_after(ctx, condition, frame);
    return moved;
}


bool Engine::on_sleep_check(void* ctx) {
    stats.sleep_checks.fetch_add(1, std::memory_order_relaxed);
    const Auth a = t_auth;
    // Stop a released routine's outstanding Roam once, before the game can continue walking to the old point.
    // A manual command in this update already cleared the request.
    if (a.ctx == ctx && a.slot && a.slot->tail && a.slot->keep && a.slot->keep->stop_walk && !a.choosing) {
        a.slot->keep->stop_walk = false;
        const auto* common = read<const uint8_t*>(ctx, layout.ctx_common);
        if (state_of(ctx) == native::Roam && common && layout.common_target &&
            std::memcmp(common + layout.common_target, a.slot->keep->aim, sizeof a.slot->keep->aim) == 0) {
            t_auth.choosing = true;
            stand(ctx);
            t_auth.choosing = false;
        }
    }
    if (!deciding(a, ctx)) return game.sleep_check_next(ctx);
    if (a.choosing) {
        // Inside the plan's decision: the Sleep task asks first; a vanilla fallback's chooser asks again. The game's
        // check has exit and enter handlers behind its yes, so it runs once and the second call hears its answer.
        if (a.sleep_answer >= 0) {
            stats.sleep_repeats.fetch_add(1, std::memory_order_relaxed);
            return a.sleep_answer == 1;
        }
        const bool yes = game.sleep_check_next(ctx);
        t_auth.sleep_answer = yes ? 1 : 0;
        return yes;
    }
    // The interrupt pass before the state's update (and any other caller outside a decision). A hold: awake, also before
    // its first decision. Not chosen yet, the game's own choice, or Sleep: the game decides. A task of the plan: it stays
    // awake until its next decision.
    if (a.slot->hold) {
        // Since 0.2.0-dev.32.3 (Living Legends #48): a sleeper held with KILN_ROUTINES_HOLD_GET_UP gets up the game's own
        // way. Sleep's update put him on the bed's sleep slot (S 0x1f7580) after keeping where he stood beside it
        // (ActiveNpcStateSaved.teleportPositionAfterFinishing, S 0x1fe02d); a GoTo would take him out of Sleep there
        // (Sleep's exit only rolls new hours, S 0x1fdcc8) and leave him standing on the bed. The game's FinishState
        // takes Sleep to FinishTask (the transition table, both conditions), whose update ends the sequence, teleports
        // him beside the bed and clears the field (S 0x1fc5ef), then goes on to DecideTask: the hold's Idle.
        if (a.slot->get_up && state_of(ctx) == native::Sleep) {
            stats.got_up.fetch_add(1, std::memory_order_relaxed);
            game.finish_state(ctx, 0);
        }
        // Since 0.2.0-dev.32.3 (Living Legends #50): a GoTo whose point the walker cannot reach has its target cleared by
        // the walker's step (S 0x1ee45c, 0x1ee49c) and stays in Roam, whose next update picks a random point around his
        // home (S 0x1fd64d -> 0x1ec460): a follower walked home from a bridge. This is the pass before that update: a hold
        // with KILN_ROUTINES_HOLD_NO_ROAM stands him in the game's Idle where his walk ended.
        if (a.slot->no_roam && state_of(ctx) == native::Roam && target_dropped(ctx)) {
            stats.roams_stood.fetch_add(1, std::memory_order_relaxed);
            game.set_state(ctx, native::Idle);
        }
        stats.held_awake.fetch_add(1, std::memory_order_relaxed);
        keep_awake(ctx);
        return false;
    }
    switch (a.slot->runtime->task) {
        case Kind::None: {
            // Before the first decision (Assign, Replace, Resume or a restart's Restore): check what the plan wants at
            // this minute. Vanilla or Sleep leaves the game's check alone (a sleeper stays in bed). An awake task keeps
            // him awake so the game cannot send him to bed before DecideTask, and wakes a pre-existing Sleep (through
            // FinishState(0) -> FinishTask, so a bed still teleports him beside it) or ends a trip to bed (FindBed, or
            // GoToTarget with WantsSleep -> DecideTask, avoiding FinishTask's SleepAnimFinish error when no sleep
            // sequence ran) so the routine starts promptly instead of waiting for wakeUpTime.
            const void* time = read<const void*>(ctx, layout.ctx_time);
            const int32_t minute = time ? minute_of(read<int64_t>(time, layout.time_now)) : 0;
            const Kind wanted = a.slot->plan->task_at(a.slot->plan->select(minute));
            if (wanted == Kind::Vanilla || wanted == Kind::Sleep) return game.sleep_check_next(ctx);
            const uint8_t state = state_of(ctx);
            if (state == native::Sleep) {
                stats.got_up.fetch_add(1, std::memory_order_relaxed);
                game.finish_state(ctx, 0);
            } else if (state == native::FindBed || (state == native::GoToTarget && decision_of(ctx) == native::WantsSleep)) {
                stats.got_up.fetch_add(1, std::memory_order_relaxed);
                game.set_state(ctx, native::DecideTask);
            }
            break;
        }
        case Kind::Vanilla:
        case Kind::Sleep: return game.sleep_check_next(ctx);
        case Kind::GoTo:
        case Kind::Job: steer(ctx, *a.slot); break;
        default: break;
    }
    stats.kept_awake.fetch_add(1, std::memory_order_relaxed);
    keep_awake(ctx);
    return false;
}

// Since 1.0, at the interrupt pass's SleepCheck (before the state's update) of a villager whose travel task walks or works:
//  - its place was withdrawn (or its owner says its target is gone): the task is suspended with that why, and a walk to it
//    ends where he stands (Idle);
//  - the walker gave the point up (it wrote (0, 0, 0) into the target and keeps Roam, S 0x1ee45c / 0x1ee49c): Roam's next
//    update would walk him to a random point around his home. The walk ends where he stands (Idle); Pre judges it.
//  - the place moved since the walk was aimed (a new serial): the walk aims at it again, as a new GoTo would.
void Engine::steer(void* ctx, const Bind& slot) {
    Runtime& rt = *slot.runtime;
    const uint8_t state = state_of(ctx);
    if (rt.stop_walk) {
        rt.stop_walk = false;
        if (state == native::Roam) {
            t_auth.choosing = true;
            stand(ctx);
            t_auth.choosing = false;
            rt.native_state = state_of(ctx);
        }
        return;
    }
    if (rt.state != TaskState::Started && rt.state != TaskState::Working) return;
    const Place* place = slot.place(rt.window);
    // the setters below are this service's own, as a decision's are: no hook takes them for the game's
    t_auth.choosing = true;
    if (!place || !place->set) {
        const bool walked = rt.walking;
        rt.walking = false;
        rt.walk = static_cast<uint8_t>(Walk::None);
        rt.push(TaskState::Suspended, place ? place->refusal : Reason::PlaceMissing);
        if (walked && state == native::Roam) stand(ctx);
    } else if (rt.state != TaskState::Started) {
        // at work: Pre watches where he stands
    } else if (state == native::Roam && rt.walking && target_dropped(ctx)) {
        rt.walk = static_cast<uint8_t>(Walk::Dropped);
        rt.walking = false;
        stats.walks_dropped.fetch_add(1, std::memory_order_relaxed);
        stand(ctx);
    } else if (place->serial != rt.aim_serial && (state == native::Roam || state == native::Idle)) {
        rt.aim_serial = place->serial;
        std::memcpy(rt.aim, place->pos, sizeof rt.aim);
        rt.walk = static_cast<uint8_t>(Walk::None);
        if (walk(ctx, place->pos)) {
            rt.walking = true;
            stats.reaims.fetch_add(1, std::memory_order_relaxed);
        }
    }
    t_auth.choosing = false;
    rt.native_state = state_of(ctx);
}

// Since 1.0: the point of a walk already in Roam again (no SetState), through NpcCommon's write tracker.
bool Engine::walk_target(void* ctx, const float pos[3]) {
    if (!layout.common_target) return false;
    mark(ctx, layout.ctx_common, layout.ctx_common_tracker);
    uint8_t* common = read<uint8_t*>(ctx, layout.ctx_common);
    if (!common) return false;
    std::memcpy(common + layout.common_target, pos, 12);
    return true;
}

void Engine::on_adopt_after(void* ctx) {
    // The adoption's remaining calls do not read spawnPosition. Restore before returning to the worker: its interrupt
    // pass may return before SleepCheck (water, a dialogue, the build cursor), but the FSM and its leash still run.
    // This boundary occurs once per player-near update; nested SleepChecks must not finish a tail after we restored it.
    if (t_auth.slot && t_auth.ctx == ctx && t_auth.slot->keep_home) keep_home(ctx, true);
}

void Engine::on_adopt(void* ctx) {
    game.adopt_next(ctx);
    on_adopt_after(ctx);
}

bool Engine::on_commands_before(void* ctx) {
    stats.commands.fetch_add(1, std::memory_order_relaxed);
    const bool outer = t_in_command;
    t_in_command = true;
    if (!outer) hand_over(ctx);
    return outer;
}

void Engine::on_commands_after(void* ctx, bool outer) {
    if (!outer && t_auth.swapped && t_auth.ctx == ctx) {
        put<const uint8_t*>(ctx, layout.ctx_commands, t_auth.own_list);
        t_auth.swapped = false;
    }
    t_in_command = outer;
}

void Engine::on_commands(void* ctx) {
    const bool outer = on_commands_before(ctx);
    game.commands_next(ctx);
    on_commands_after(ctx, outer);
}

void Engine::mark(void* ctx, uint32_t record, uint32_t tracker) {
    void* const t = read<void*>(ctx, tracker);
    if (!t || !game.mark_written) return;  // this job tracks no writes to the record
    const char* const b = static_cast<const char*>(ctx) + record;
    game.mark_written(t, read<uint64_t>(b, 8), read<uint64_t>(b, 16), read<uint64_t>(b, 24), read<uint16_t>(b, 32), read<uint8_t>(b, 34));
    stats.marks.fetch_add(1, std::memory_order_relaxed);
}

// The game's SleepCheck up to its "no", without its yes (chapter 16g §4.1, server 0x1f0490..0x1f0694): the same marks in
// the same order, the forced sleep window's flag cleared when it has run out, nothing else written. A record's pointer
// is read again after every mark: the tracker may have moved the record.
void Engine::keep_awake(void* ctx) {
    const Layout& l = layout;
    mark(ctx, l.ctx_dynamic, l.ctx_dynamic_tracker);
    const uint8_t* dyn = read<const uint8_t*>(ctx, l.ctx_dynamic);
    if (!dyn) return;
    const uint8_t state = dyn[l.dyn_state];
    if (state != native::Idle && state != native::DecideTask && state != native::Roam) {
        if (state != native::GoToTarget) return;
        mark(ctx, l.ctx_dynamic, l.ctx_dynamic_tracker);
        dyn = read<const uint8_t*>(ctx, l.ctx_dynamic);
        if (!dyn || dyn[l.dyn_decision] == native::WantsSleep) return;
    }
    const void* const time = read<const void*>(ctx, l.ctx_time);
    if (!time) return;
    const int64_t now = read<int64_t>(time, l.time_now);
    // The game reads the sleep and wake hours here to ask whether now is in the villager's sleep window; on its "no"
    // path nothing uses the answer, so only the marks around the reads are kept.
    mark(ctx, l.ctx_common, l.ctx_common_tracker);
    mark(ctx, l.ctx_common, l.ctx_common_tracker);
    uint8_t* common = read<uint8_t*>(ctx, l.ctx_common);
    if (!common || !(common[l.common_flags] & l.sleep_override_bit)) return;
    // The forced sleep window: read sleep, read wake, each after a mark; once now is past the wake hour the flag goes.
    mark(ctx, l.ctx_common, l.ctx_common_tracker);
    mark(ctx, l.ctx_common, l.ctx_common_tracker);
    common = read<uint8_t*>(ctx, l.ctx_common);
    if (!common) return;
    if (now > hours_ns(read<float>(common, l.common_wake))) {
        mark(ctx, l.ctx_common, l.ctx_common_tracker);
        common = read<uint8_t*>(ctx, l.ctx_common);
        if (common) common[l.common_flags] = static_cast<uint8_t>(common[l.common_flags] & ~l.sleep_override_bit);
    }
}

}  // namespace kroutines
