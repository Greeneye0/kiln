// SPDX-License-Identifier: MIT
// kiln.routines: what runs inside the game's villager worker. The hooks' logic, apart from how the links are installed
// (routines.cpp): it sees the game through Layout (where things are in the worker's context) and Game (the functions
// to call), so tests/ run it on the host against stubs.
//
// Rules of this file (the hooks run on the game's worker threads, one job per villager):
//  - no allocation, no lock, no log line, no managed callback, nothing held across a call into the game;
//  - the worker's context is a stack object of one job: never kept, and pointers read from it are read again after
//    every call into the game (a write tracker may move a record);
//  - a context the service does not own (no assignment, another world's replica, an address that is not the one seen
//    in this step's Pre) and every phase-2 call run the game's code and nothing else;
//  - the task is entered only through the game's own setters (SetDecision, SetState, FinishState): no state write.
#pragma once
#include <atomic>
#include <cstdint>
#include <cstring>
#include <memory>
#include <vector>

#include "plan.h"

namespace kroutines {

// Working since 1.0: a job at its station, from its arrival to its result (Kiln.Blocks settles it).
enum class TaskState : uint8_t { None, Chosen, Started, Completed, Refused, Suspended, Working };
enum class Reason : uint8_t {
    None,
    SleepNotAllowed,  // NativeSleepNotCurrentlyAllowed
    TaskFailed,       // the game finished the task's state with "failed"
    NoTransition,     // the game's FinishState had no state to go to
    Safety,           // the game's interrupt pass took it (water, a build cursor)
    Interrupted,      // another state took over before the task ended (a command, the forced way home)
    Replaced,
    ManualSuspended,
    Removed,
    WorldStopped,
    // since 1.0: travel (goTo, job). Why a place-task did not start, did not arrive, or stopped.
    PlaceMissing,   // no place of that name is set for the villager (the task's place or station)
    TargetGone,     // the place followed an entity that is not in the world
    StationBusy,    // a job's station had no free slot (Kiln.Blocks' reservation)
    NoIngredients,  // a job's inputs are not there to reserve, or were gone at the result
    NoOutputSpace,  // a job's output has no room
    ShortOfPlace,   // the game's walk ended away from the place (outside its radius)
    OtherFloor,     // the walk ended within the radius but above or below the place (beyond its height): another floor
    Unreachable,    // the game's walker gave the point up (no path there)
    Teleported,     // the game moved him by a teleport during the task (its unstuck step, a mod, a player)
    HomeReturn,     // that teleport put him at his home (the game's way home past his leash, or its unstuck step)
    Unloaded,       // he left the world (streamed out, despawned) while the task ran
    LeftPlace,      // a job's worker was moved off the station before its work was done
    JobFailed,      // a job's result failed (the mod's handler said so, or threw)
};
const char* task_state_name(TaskState s);
const char* reason_text(Reason r);

// keen::active_npc::State and Decision, as far as the chooser names them.
namespace native {
enum : uint8_t { Start = 1, FindBed = 2, Idle = 3, DecideTask = 4, FindTarget = 5, GoToTarget = 6, Roam = 7, Sleep = 8, Sitting = 9,
                 Interacting = 10, WaitingCloseToPlayer = 13, AvoidBuildingCursor = 14, AvoidWater = 15, InsideWater = 16, FinishTask = 17, StateCount = 18 };
enum : uint8_t { WantsRoam = 1, WantsSit = 2, WantsInteract = 3, WantsSleep = 5, WantsIdle = 7 };
enum : uint8_t { PhaseEnter = 0, PhaseUpdate = 1, PhaseExit = 2, PhasePause = 3, PhaseResume = 4 };
}  // namespace native

// Since 1.0: the game's walk under a travel task, as the hooks saw it end (Runtime::walk).
enum class Walk : uint8_t { None, Arrived, Failed, Dropped };

// Since 1.0: where a travel window sends the villager this step, as Pre resolved its place for him.
struct Place {
    bool set = false;                       // false: no place now, `refusal` says why
    float pos[3] = {};                      // where his feet are to stand (server world)
    uint32_t serial = 0;                    // changes when the place moves: a walk aimed at another serial aims again
    Reason refusal = Reason::PlaceMissing;  // when not set
    bool at = false;                        // Pre saw him stand there (within the window's radius and height), no teleport since
    Reason failed = Reason::Unreachable;    // why, when the game's walk there fails in this step (from where Pre saw him)
};

struct TaskEvent {
    uint64_t invocation;
    int32_t window;
    Kind task;
    TaskState from, to;
    Reason reason;
};

// One per assignment. Written by the one worker job that runs the villager in a step; read and reset on the tick
// thread between steps (Post waits for the step's jobs), so the fields need no atomics.
struct Runtime {
    static constexpr uint32_t kEvents = 16;
    static constexpr int32_t kNoSkip = INT32_MIN;

    uint64_t invocation = 0;
    int32_t window = -1;
    Kind task = Kind::None;
    TaskState state = TaskState::None;
    Reason last_reason = Reason::None;
    uint8_t native_state = 0;
    bool paused = false;
    // the window whose task the game refused last: the next decision in it takes the fallback once instead
    int32_t skip_window = kNoSkip;
    uint64_t decisions = 0;
    // a manual command (Reset, GoTo) reached the villager in this step: Post suspends the assignment
    bool manual = false;
    // since 0.2.0-dev.32.3: a keep-home tail saw an update with a player near in which the game left his home alone (he
    // is out of the base, or within 150 m of home): Post ends the tail
    bool tail_done = false;

    // Since 1.0, a travel task (goTo, job). Written by the worker job: the point its walk aims at and the serial of the
    // place it was aimed by (a place that moves has a new serial: the walk aims again), whether that walk is the villager's
    // Roam now, and how the game's walk ended (Pre judges the arrival from the server's own position, never from this).
    float aim[3] = {};
    uint32_t aim_serial = 0;
    bool walking = false;
    bool stop_walk = false;  // stop only our own Roam at the next interrupt pass
    uint8_t walk = 0;  // Walk
    // Written by the tick thread (Pre): the villager's TeleportCount at the last look while a travel task ran (-1: none
    // yet); a change is a teleport, which no arrival may come from.
    int32_t teleports = -1;

    // Since 1.0, a hold with KILN_ROUTINES_HOLD_REST_WORKER. Written by the worker job: how many updates in a row nothing
    // asked for his worker, that it rested in this step, and that the game called it for him at all (Post takes those two).
    // The book clears `quiet` in Pre whenever his hold does not rest him.
    uint16_t quiet = 0;
    bool rested = false;
    bool called = false;

    // this step's task changes, in order. When more than kEvents happen in one step the last slot is overwritten, so
    // the newest change is always there; `dropped` counts what was lost in between.
    TaskEvent events[kEvents];
    uint32_t n_events = 0;
    uint32_t dropped = 0;

    void push(TaskState to, Reason reason) noexcept;
};

// Since 1.0: the game's event lists: blocks of 0x800 bytes, 8 of them the block's head (the next block's number, u16 at +2;
// numbers count from 1, 0 is none), then the events. sigdb captures routines/ctx.commands only where ProcessCommands walks
// its list by these numbers, and kiln.routines checks the event's size and npcId against the game's reflection.
namespace commands {
// kiln-game-value: sigdb @routines/CommandList (its fixed bytes are this walk: shl 0xb, +2, 0x48, 0x7f8, +0x14); kSize and kNpcId are
// kiln.types keen::ecs::NpcCommandEvent.npcId too (routines.cpp checks both before routines.rest_worker turns on)
constexpr uint32_t kBlock = 0x800, kHead = 8, kNext = 2, kSize = 72, kNpcId = 12;
// kiln-game-value: not a game value: Kiln's own bound, the offsets of a list's own fields are not beyond it (routines.cpp checks them)
constexpr uint32_t kFieldMost = 0x100;
constexpr uint32_t kMost = 0xffffu * ((kBlock - kHead) / kSize);  // all a list can hold: its block numbers are 16 bits
}
// Since 1.0: the commands sent to a villager in steps in which the game did not call his worker, their one reader
// (kiln.creature_control has his SteeringAgent while a brain drives him, and the worker's program runs only for villagers
// who have it). They are handed to his worker, oldest first and one an update, as soon as it runs for him again. Written by
// the tick thread between steps and by the one worker job that runs him in a step.
struct Kept {
    // One a step can come (the game's worker takes a villager's first command of a step), and his worker is back about six
    // steps after the first: this many never come to one brain. Beyond it the oldest goes.
    static constexpr uint32_t kMost = 16;
    uint8_t events[kMost][commands::kSize] = {};
    uint32_t count = 0;
    uint32_t lost = 0;  // what went for the limit; Post says so
    Runtime runtime;    // for the list entry of a villager nobody holds or plans any more

    void add(const uint8_t* event) noexcept {
        if (count == kMost) drop_first(), ++lost;
        std::memcpy(events[count++], event, commands::kSize);
    }
    void drop_first() noexcept { std::memmove(events, events + 1, --count * sizeof events[0]); }

    // The list ProcessCommands walks instead of the step's own while a kept command is handed over.
    alignas(16) uint8_t block[commands::kBlock] = {};
    alignas(16) uint8_t list[commands::kFieldMost + sizeof(uint64_t)] = {};
};

// One assigned villager as this step's Pre saw it.
struct Bind {
    uint32_t npc_id = 0;
    uintptr_t dynamic = 0;  // the address of its DynamicActiveNpcState in the server world: compared, never read
    std::shared_ptr<const Plan> plan;
    bool active = false;    // false: suspended by a manual command (the game decides; the hooks only watch)
    Runtime* runtime = nullptr;
    // the owner's Resume was made at this step's Pre: a command still in flight from before it (a Follow's GoTo sent
    // before the Resume) does not suspend the routine again (chapter 16g §4.3: Resume drops unconsumed manual intents)
    bool resumed = false;
    // since 0.2.0-dev.31.33: Kiln holds the villager (Kiln.Creatures' Follow, GoTo with a hold). The plan is hold_plan():
    // it stands at every decision and stays awake from the first update on, also before its first decision; commands
    // are the game's to take and suspend nothing (a hold has no routine; the book suspended the villager's routine)
    bool hold = false;
    // since 0.2.0-dev.31.33: a hold with KILN_ROUTINES_HOLD_SKIP_WORKER (a fighting villager): the game's worker does not
    // run for him at all; another brain moves him
    bool skip_worker = false;
    // since 0.2.0-dev.32.3 (Living Legends #48): a hold with KILN_ROUTINES_HOLD_GET_UP: asleep, he gets up through the
    // game's FinishState (hooks.cpp, on_sleep_check)
    bool get_up = false;
    // since 1.0: a hold with KILN_ROUTINES_HOLD_REST_WORKER (and not SKIP_WORKER): the game's worker runs only while
    // something asks for it, a command or a talk (hooks.cpp, rests)
    bool rest_worker = false;
    // since 0.2.0-dev.32.3 (Living Legends #50): a hold with KILN_ROUTINES_HOLD_NO_ROAM: the game's own roam (one it enters
    // by itself, or a GoTo's whose target the walker dropped) becomes Idle (hooks.cpp)
    bool no_roam = false;
    // since 0.2.0-dev.32.3 (Living Legends #51): KILN_ROUTINES_HOLD_KEEP_HOME, or the tail after such a hold, or a passive
    // keeping hold: the game's base adoption does not move his home (hooks.cpp, keep_home). `saved` is the address of his
    // ActiveNpcStateSaved this step's Pre saw (the context's record must be it); `keep` the runtime that hears whether a
    // tail is done (the tail's or passive hold's own when it shares the slot of a routine)
    bool keep_home = false;
    bool tail = false;
    uintptr_t saved = 0;
    Runtime* keep = nullptr;
    // Since 1.0: the place of each travel window of the plan, by window index (empty: the plan has none)
    std::vector<Place> places{};
    // Since 1.0: commands his worker missed and takes from this step on; null: none
    std::shared_ptr<Kept> kept{};
    const Place* place(int32_t window) const noexcept {
        return window >= 0 && static_cast<size_t>(window) < places.size() ? &places[static_cast<size_t>(window)] : nullptr;
    }
};

// The plan of every hold: all day the game's own Idle (stand where it is), the fallback Idle. Made once; the hooks
// read it on the game's workers.
const std::shared_ptr<const Plan>& hold_plan();

// Offsets into the worker's context and its records (sigdb constants routines/*).
struct Layout {
    uint32_t ctx_dynamic, ctx_common, ctx_template, ctx_time, time_now;
    uint32_t dyn_state, dyn_previous, dyn_decision;
    // The keep-awake prefix (S4): each write record's tracker object (the record's pointer + 0x28; the bookkeeping
    // words MarkWritten takes sit between them), and NpcCommon's flags byte, sleep and wake hours and the bit of the
    // game's forced sleep window.
    uint32_t ctx_dynamic_tracker = 0, ctx_common_tracker = 0;
    uint32_t common_flags = 0, common_sleep = 0, common_wake = 0;
    uint8_t sleep_override_bit = 0;
    // since 0.2.0-dev.32.3: NpcCommon.currentTargetPosition (float3), the point a Roam walks to; (0, 0, 0) is "none"
    uint32_t common_target = 0;
    // since 0.2.0-dev.32.3 (KILN_ROUTINES_HOLD_KEEP_HOME, sigdb feature routines.keep_home): the worker context's
    // ActiveNpcStateSaved record (its home, spawnPosition, a float3 at +0) and its write tracker; 0: keeping is off
    uint32_t ctx_saved = 0, ctx_saved_tracker = 0;
    // since 1.0 (KILN_ROUTINES_HOLD_REST_WORKER, sigdb feature routines.rest_worker): the list of this update's
    // NpcCommandEvents in the worker's context, the one ProcessCommands walks, and where that list has its first block, its
    // blocks and its count; ctx_commands 0: resting is off. `talking`: the bits of NpcCommon.interactionStates that a talk
    // with a player sets (turning to them, greeting, playing a conversation).
    uint32_t ctx_commands = 0, commands_first = 0, commands_blocks = 0, commands_count = 0;
    uint8_t talking = 0;
};

// Since 1.0: a resting worker rests again only after this many updates in a row in which nothing asked for it (half a second
// at the server's 60 a second): a command every few updates, or a talk's next line, keeps it running throughout.
constexpr uint16_t kRestAfter = 30;

// The game. *_next: the rest of the hook chain and then the game's function (what a hook calls to go on).
// The others are the functions' own entries: a call goes through every hook on them, this service's included.
struct Game {
    void (*worker_next)(void* ctx);
    void (*decide_next)(void* ctx, uint8_t phase);
    void (*set_state_next)(void* ctx, uint8_t state);
    bool (*finish_state_next)(void* ctx, uint8_t condition);
    void (*set_decision)(void* ctx, uint8_t decision);
    void (*set_state)(void* ctx, uint8_t state);
    bool (*finish_state)(void* ctx, uint8_t condition);
    bool (*sleep_check)(void* ctx);
    // S4: the rest of the chain on SleepCheck, and the game's MarkWritten (a write tracker object and the record's
    // bookkeeping words, copied as they are).
    bool (*sleep_check_next)(void* ctx) = nullptr;
    void (*mark_written)(void* tracker, uint64_t a, uint64_t b, uint64_t c, uint16_t d, uint8_t e) = nullptr;
    void (*commands_next)(void* ctx) = nullptr;  // S5: the rest of the chain on ProcessCommands
    void (*adopt_next)(void* ctx) = nullptr;  // since 0.2.0-dev.32.3: the base adoption, before every interrupt/FSM path
};

struct Stats {
    std::atomic<uint64_t> workers{0}, owned{0}, stale{0}, decisions{0}, passed{0}, nested{0}, paused{0};
    // SleepCheck: calls seen, calls answered by the keep-awake prefix, second calls inside one decision answered from
    // the first, MarkWritten calls the prefix made
    std::atomic<uint64_t> sleep_checks{0}, kept_awake{0}, sleep_repeats{0}, marks{0};
    std::atomic<uint64_t> commands{0}, manual{0};  // ProcessCommands calls; manual commands that suspended a routine
    std::atomic<uint64_t> resumes{0}, dropped_intents{0};  // phase-4 resumes of owned villagers; commands a Resume dropped
    // since 0.2.0-dev.31.33: decisions a hold took (it stood), and sleep checks a hold answered no outside a decision
    std::atomic<uint64_t> held_decisions{0}, held_awake{0};
    // since 0.2.0-dev.31.33: worker updates a hold skipped (KILN_ROUTINES_HOLD_SKIP_WORKER)
    std::atomic<uint64_t> skipped_workers{0};
    // since 0.2.0-dev.32.3: sleepers woken the game's way (FinishState out of Sleep, or DecideTask out of a pre-decision
    // bed trip) by a KILN_ROUTINES_HOLD_GET_UP hold or an awake routine before its first decision
    std::atomic<uint64_t> got_up{0};
    // since 0.2.0-dev.32.3: roams of the game's own a KILN_ROUTINES_HOLD_NO_ROAM hold turned into Idle
    std::atomic<uint64_t> roams_stood{0};
    // since 0.2.0-dev.32.3: homes put back after the game's base adoption moved them; updates whose context record was
    // not the ActiveNpcStateSaved Pre saw (nothing written)
    std::atomic<uint64_t> homes_kept{0}, home_mismatches{0};
    // since 1.0: walks a travel task started or aimed again, and walks whose point the walker gave up
    std::atomic<uint64_t> walks{0}, reaims{0}, walks_dropped{0};
    // since 1.0: worker updates a hold let rest (KILN_ROUTINES_HOLD_REST_WORKER)
    std::atomic<uint64_t> rested_workers{0};
    // since 1.0: steps a villager stayed at rest in while the game did not call his worker at all (a brain drives him);
    // commands kept for him in such steps, and kept ones his worker was handed
    std::atomic<uint64_t> away_steps{0}, kept_commands{0}, handed_commands{0};
};

// The hooks' counters line in kiln.log while the world runs (routines.cpp, Post; tick thread): due at most every
// kCounterLogSteps steps, and only when the counters it watches changed since the last look.
// Since 0.2.0-dev.32 (fix-hold-walk): about every 10 s (600 steps at the server's 60 a second; it was 250, ~4.2 s), and
// it watches only what happens now and then: decisions, the pause and resume phases a player near an owned villager
// brings, nested chooser calls, repeated sleep checks, manual commands, dropped intents, stale copies. The counts of
// every update (workers, owned, commands, sleep checks, kept awake and its marks, held awake, skipped and rested workers, away steps) grow at
// each step of an owned or held villager, so they alone wrote a line every 250 steps for as long as one was held, with
// nothing happening (INT3g's lab: 28 lines in a 2 min soak, about 860 an hour per server). Each line still has them all,
// and so has the world-stop line.
constexpr uint64_t kCounterLogSteps = 600;
// Anything the hooks did (the world-stop line is written when this is not 0).
inline uint64_t counters_total(const Stats& s) noexcept {
    return s.owned.load() + s.decisions.load() + s.paused.load() + s.resumes.load() + s.kept_awake.load() + s.marks.load() +
           s.manual.load() + s.held_awake.load() + s.skipped_workers.load() + s.rested_workers.load() + s.got_up.load() + s.roams_stood.load() +
           s.homes_kept.load() + s.home_mismatches.load();
}
inline uint64_t counters_watched(const Stats& s) noexcept {
    return s.decisions.load() + s.paused.load() + s.resumes.load() + s.nested.load() + s.sleep_repeats.load() + s.manual.load() +
           s.dropped_intents.load() + s.stale.load() + s.got_up.load() + s.roams_stood.load() + s.homes_kept.load() +
           s.home_mismatches.load() + s.kept_commands.load() + s.handed_commands.load();
}
struct CounterLog {
    uint64_t step = 0, sum = 0;
    // True when a "running" line is due at `now`.
    bool due(uint64_t now, const Stats& s) noexcept {
        if (now - step < kCounterLogSteps) return false;
        step = now;
        const uint64_t was = sum;
        sum = counters_watched(s);
        return sum != was;
    }
};

class Engine {
public:
    Layout layout{};
    Game game{};
    Stats stats;

    // Tick thread, in Pre (no worker runs): the villagers the hooks own in this step. Replaces the last list.
    void publish(std::vector<Bind> binds, uint64_t step);
    // Tick thread, no worker running: nothing is owned any more.
    void clear();
    bool empty() const noexcept { return live_.load(std::memory_order_acquire) == nullptr; }

    // The hooks. Any thread.
    void on_worker(void* ctx);
    void on_decide(void* ctx, uint8_t phase);
    void on_set_state(void* ctx, uint8_t state);
    bool on_finish_state(void* ctx, uint8_t condition);
    bool on_sleep_check(void* ctx);
    void on_commands(void* ctx);
    void on_adopt(void* ctx);

    // Split before/after entry points for kiln.gate.functions subscriptions.
    enum class WorkerAction : uint8_t { Pass, Skip, Owned };
    struct SetStateFrame {
        const Bind* slot = nullptr;
        void* ctx = nullptr;
        bool choosing = false;
        bool command = false;  // since 1.0: inside the game's ProcessCommands
    };
    struct FinishFrame {
        const Bind* slot = nullptr;
        void* ctx = nullptr;
        bool watch = false;
        bool set_walk_failed = false;
        uint8_t before = 0;
        uint64_t invocation = 0;
    };
    WorkerAction on_worker_before(void* ctx);
    void on_worker_after(void* ctx, bool owned);
    SetStateFrame on_set_state_before(void* ctx, uint8_t& state);
    void on_set_state_after(void* ctx, uint8_t state, const SetStateFrame& frame);
    FinishFrame on_finish_state_before(void* ctx, uint8_t condition);
    void on_finish_state_after(void* ctx, uint8_t condition, const FinishFrame& frame, bool ran = true);  // ran: not canceled
    bool on_commands_before(void* ctx);
    void on_commands_after(void* ctx, bool outer);
    void on_adopt_after(void* ctx);

    // The invocation serial given last (tick thread reads it for tests).
    uint64_t invocations() const noexcept { return invocations_.load(std::memory_order_relaxed); }

    ~Engine();

private:
    struct Snapshot {
        uint64_t step = 0;
        std::vector<Bind> slots;  // open addressing on npc_id, a power of two; npc_id 0 = free
        const Bind* find(uint32_t npc_id) const noexcept;
    };
    void choose(void* ctx, uint8_t phase, const Bind& slot);
    void enter(void* ctx, uint8_t phase, const Bind& slot, int32_t window, Kind kind);
    // since 1.0: what the game's GoTo command does, without a command (so it is no manual one): SetDecision(WantsRoam),
    // SetState(Roam), then the point into NpcCommon.currentTargetPosition through its write tracker. False: no target
    // offset on this build (travel is off).
    bool walk(void* ctx, const float pos[3]);
    bool walk_target(void* ctx, const float pos[3]);
    void stand(void* ctx);
    void steer(void* ctx, const Bind& slot);
    uint8_t state_of(void* ctx) const noexcept;
    uint8_t decision_of(void* ctx) const noexcept;
    bool target_dropped(void* ctx) const noexcept;
    // since 1.0 (KILN_ROUTINES_HOLD_REST_WORKER)
    // since 1.0: the villager's first command in this update's list, null: none (`odd`: the list cannot be walked)
    const uint8_t* command_for(void* ctx, uint32_t npc_id, bool* odd) const noexcept;
    void hand_over(void* ctx) noexcept;
    bool rests(void* ctx, const Bind& slot) noexcept;
    void snapshot_home(void* ctx, const Bind& slot);
    void keep_home(void* ctx, bool pass);
    void keep_awake(void* ctx);
    void mark(void* ctx, uint32_t record, uint32_t tracker);

    std::atomic<const Snapshot*> live_{nullptr};
    // Lists a worker may still have loaded when the next one is published are never freed at once: the last two wait.
    const Snapshot* retired_[2] = {nullptr, nullptr};
    std::atomic<uint64_t> invocations_{0};
};

}  // namespace kroutines
