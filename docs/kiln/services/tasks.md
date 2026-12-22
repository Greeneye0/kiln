# Tasks: Kiln-owned worker threads for off-tick work

`kiln.tasks` (since 0.2.0-dev.29.18) runs a mod's heavy work on Kiln's own worker threads instead of in a tick handler.
A task's body runs on a pool worker, never on the tick, a world thread, a window or render thread or one of the
game's job workers; then its `done` callback runs, exactly once, also on a pool worker. A body touches game state only
through members documented as callable from any thread; anything phase-bound is posted back with `KilnApi.post` /
`post_world`. The public ABI is `native/core/abi/services/kiln_tasks.h`, version 1, 56 bytes on
Windows x64 (48 before `submit_in` was appended: check `header.size`).

The managed task-thread world reads and compare-exchange writes (`WorldConcurrent`, Kiln.World), and TestKit's
`FakeWorld.BusyReads` / `BusyWrites`, are normal public API. Since 0.2.0-dev.30.7, mod API 0.2.16 (no longer experimental).
They first shipped in 0.2.0-dev.29.18 with the `KILNX003` opt-in; that opt-in is no longer needed.
Threading, bounds, capability checks and refusal behavior are unchanged. See the [managed task guide](../modding/tasks.md).

## Capability

`tasks.pool`: available on a booted runtime on both sides, the dedicated server and the client. Unavailable in safe
idle, or while no pool worker can run the work (a worker or the pool's maintenance thread could not start; the pool
retries a failed start every second), with the reason. It does not depend on the world-read capabilities.

## Members and threads

| Member | Threads | Blocks |
|---|---|---|
| `submit(owner, info, body, done, user, task*, refusal*)` | any thread, the tick and world threads included | never (a short internal lock) |
| `cancel(owner, task, state*)` | any thread | never |
| `status(owner, task, state*)` | any thread | never |
| `release(owner, task)` | any thread, also inside this task's own `done` | never |
| `drain_owner(owner, 0, running*)` | any thread except a pool worker | never: seal, cancel queued, poll |
| `drain_owner(owner, timeout_ms > 0, running*)` | only off the tick, off every world thread and off the pool | up to `timeout_ms` |

A body may call every member except a timed `drain_owner` (`KILN_ERR_WRONG_THREAD`). `run->cancelled(run)` is valid
only during that body's run, on its own thread. Every member is scoped to the calling owner's loaded instance: another
owner's handle, or one from an earlier instance of the same owner id, is `NOT_FOUND`. Owner 0 is refused on every
member (`INVALID_ARGUMENT`). Pass your own owner; Kiln trusts native plugins as everywhere else.

`submit` writes `*refusal` on every non-OK return and leaves it untouched on OK: `QUEUE_FULL`, `OWNER_SEALED`,
`OWNER_QUARANTINED`, `CAPABILITY`, `ARGUMENT`, `SHUTDOWN`, `NO_SERVER_WORLD`, and for `submit_in` `NO_WORLD` (header
for each result code).

## States and outcomes

`QUEUED` (also an `AFTER_STEP` task waiting for its edge) -> `RUNNING` -> one immutable terminal state:

- `COMPLETED`: the body returned. For a native body always, also after a cancel request: a native body returns
  `void` and cannot say why it returned. A body that stops early because `cancelled()` returned 1 records that in its
  own state.
- `FAULTED`: the body faulted. A native structured fault also quarantines the owner (its queued tasks are cancelled,
  new submissions refuse `OWNER_QUARANTINED`) and retires that worker thread; a fresh one replaces it.
- `CANCELLED`: cancelled before it started (cancel, drain, revoke, its session ending); for a managed task also when
  its own token's cancellation ended it.

Every accepted task gets exactly one `done`, a queued-then-cancelled one included, never inline on the cancelling
thread.

## Records, capacity and release

An owner holds at most 1024 task records; a record counts until `release` (terminal records included: they are never
evicted) or the owner's drain or revoke. At the cap `submit` returns `UNAVAILABLE` + `QUEUE_FULL` and changes nothing.
`release` is for terminal tasks only (a queued or running one refuses `UNAVAILABLE` and is not cancelled), is legal
inside `done`, and is idempotent for a handle this owner instance already released.

## Lifetime and quiescence

`user`, and the code of `body` and `done`, must stay valid until `done` has returned, or until `drain_owner` reported
0 for the owner. Kiln holds a module reference (`GetModuleHandleExW` FROM_ADDRESS, not a pin) on both callbacks'
modules from before acceptance until `done` returns; a refused submit holds nothing.

Quiescence (`drain_owner` reporting `*running == 0`) means every body and every `done` of the owner has returned.
Kiln drops its module references just after that point, so a module stays mapped slightly longer than quiescence, never
shorter. Revoking an owner starts its retirement (no new tasks, queued ones cancelled, running ones signalled); it is
not quiescence.

`drain_owner` seals the owner for good, cancels its queued tasks (each still gets its `done`), signals the running
ones, releases its terminal records and then waits up to `timeout_ms`. A timeout returns `KILN_OK` with
`*running > 0`: nothing is freed or forced, and code and `user` stay referenced. Use `timeout_ms = 0` from the tick
(unload) and join off the tick. A body that resubmits itself while its owner drains (an `AFTER_STEP` retry whose
`cancelled()` check came just before the drain) gets `UNAVAILABLE` + `OWNER_SEALED`: that is the drain's answer, not a
fault. Nothing is logged, and the body returns as usual (`COMPLETED`).

## Done deliveries and the running cap

An owner runs at most 2 normal-slot items at once, and its `done` deliveries count toward that cap like its bodies.
An owner whose two normal bodies never return therefore also holds back its queued cancellations' `done`s, and its
`drain_owner` reports `*running > 0` until its timeout. That is bounded and reported (the watchdog names the
long-running bodies), not lost work. Other owners keep running: one owner's stuck bodies hold only its own slots.

## Configuration

`kiln.json` `"tasks"` sets the pool's global knobs; a `"server"` or `"client"` section overrides them key by key. An
absent key keeps the value before it; a wrong type or a value out of its bound gives the default and one `kiln.log`
warning naming the key and the bound.

| Key | Bound | Default |
|---|---|---|
| `workers` | 1..8 | `clamp(cores / 4, 1, 4)` |
| `long_running_global` | 1..16 | 8 |
| `watchdog_running_s` | 5..600 | 30 |
| `watchdog_queued_s` | 5..600 | 30 |

The per-owner limits (2 running, 2 LongRunning, 1024 records) are part of the contract above and are not configurable.

## LongRunning and priority

`KILN_TASK_LONG_RUNNING` gives the task a dedicated below-normal thread: at most 2 per owner and 8 in all, beyond that
it queues. `priority` (Normal, Low, High) orders work inside one owner only; it never raises an owner's share or an OS
priority. Owners are served round-robin.

## Resident tasks

`KILN_TASK_RESIDENT` (since 0.2.0-dev.29.19; the table's version and size are unchanged) marks a body that is meant to
run until it is cancelled, such as a mod's own service loop. It is accepted only together with
`KILN_TASK_LONG_RUNNING`; alone it is refused `INVALID_ARGUMENT` + `ARGUMENT`. It combines with `KILN_TASK_AFTER_STEP`
and `submit_in`, which only decide when it starts and when `cancelled()` turns 1.

- It holds one of its owner's two LongRunning threads, and one of the pool's, for as long as it runs.
- The watchdog does not report it as running too long while it runs normally. From the moment its cancellation is
  asked (`cancel`, `drain_owner`, a revoke, a `submit_in` task's session ending, the process exit) the watchdog counts
  as for any task: still running `watchdog_running_s` (30 s by default) later, it is reported once ("still running ...
  after its cancellation was asked"). A queued resident task is reported like any queued one.
- Its first start writes one info line to `kiln.log`, with the owner, the task and how many of the pool's
  LongRunning threads resident tasks hold now, since the watchdog stays quiet about it while it runs:
  `kiln.tasks: <mod>/<task> (task 0x…) started as a resident task (...); resident tasks now hold 1 of 8 LongRunning threads`.
- `tick-stats.jsonl` counts it as running, but its body's time adds nothing to `cpu_ms` / `wall_ms` and is never the
  window's longest segment: one segment that lasts the whole session would say nothing useful there.
- Priority, caps, `drain_owner`, faults and exit are exactly as for any LongRunning task. At exit the pool waits only
  500 ms for running bodies, so poll `run->cancelled(run)` at least every 50 ms and return soon after it says 1.
- A native fault quarantines the owner (see [States and outcomes](#states-and-outcomes)) but does not ask its running
  bodies to stop. A quarantined owner's resident body keeps running, silently: the watchdog counts for it only from a
  `cancel`, a `drain_owner` or the owner's unload.
- An owner has at most one resident task. A second one, while the first is queued or running (also after its
  `cancel`, until its body returns), is refused `INVALID_ARGUMENT` + `ARGUMENT` and nothing changes. Its next one
  may be submitted from the first one's `done`. The order: a malformed request (`ARGUMENT`), then the checks every
  task gets (`CAPABILITY`, `SHUTDOWN`, `OWNER_SEALED`, `OWNER_QUARANTINED`), then this cap (`ARGUMENT`).

An older Kiln refuses the bit with `INVALID_ARGUMENT` + `ARGUMENT`; retry without it if you can live with one
watchdog line. `ARGUMENT` alone does not tell an older Kiln from another wrong field: `KilnApi.version()` does.

## AFTER_STEP and sessions

`KILN_TASK_AFTER_STEP` captures the live server world's session and that session's last Post edge at acceptance. The
task becomes runnable at the first later Post edge of the same session; an edge seen between acceptance and queueing is
not lost. A wake means "Kiln's Post ran" (a scheduling hint), not that the body may touch game state. When that session ends (its `KILN_WORLD_STOPPING`) every task still
waiting on it is cancelled, with its `done` delivered as `CANCELLED`; it never wakes in the next world. With no live
authoritative server world (the main menu, a client joined to a remote server) `submit` refuses `UNAVAILABLE` +
`NO_SERVER_WORLD`.

**Sessions per world.** The server world and the client world each have their own session line: a session and the
Post edges of one never release or cancel what waits on the other, and a new server session does not end a client one.
The client world's Post edge is the end of its step on the game's main thread (about 60 a second while in game).

**`submit_in`** (appended to the table: 56 bytes, version 1; check `header.size` before calling it) binds a task to the
session `session` of the world `world` (`KILN_WORLD_SERVER` or `KILN_WORLD_CLIENT`; 0 = the one live now, else a
session number from `KilnWorldEvent.session` or `KilnSessionInfo.sessions[]`):
- refused `UNAVAILABLE` + `NO_WORLD` when that world has no live session or it is not `session`; `INVALID_ARGUMENT` +
  `ARGUMENT` for another world kind;
- with `KILN_TASK_AFTER_STEP`, the task waits for that world's next Post edge and is `CANCELLED` when that session
  ends, as `AFTER_STEP` above does for the server world;
- without it, the task is queued at once and its body never starts after that session ended: still queued when the
  session ends (its `KILN_WORLD_STOPPING`, or a new session of that world), it is `CANCELLED` with its `done`
  delivered; a body that is already running sees `cancelled()`.

The body always runs on a pool worker, never on the world's thread: hand phase-bound work to it with `post_world`.

## Managed tasks

The mod author's guide to C# tasks is [../modding/tasks.md](../modding/tasks.md). The managed host runs C# tasks
(`Context.Tasks`) on the same pool, through its Kiln-internal lease table
(`kiln.internal.tasks.host`, `native/core/src/tasks_host.h`; Kiln.Host's side is `managed/Kiln.Host/Tasks.cs`): one
pool, one set of limits and one unload rule for native and managed tasks. A managed task counts once
against its owner's 1024 records; between its awaits it holds no worker, and its continuations are never refused by the
cap or a drain, so a cancelled task can always finish.

**Hops per world.** A managed task belongs to the world it was started in (the guide's "Which world a hop goes to")
and is bound to one session per world kind. Its hops go through the table's session-checked `tick_hop_in`, which
queues a hop only while that session is the live one (one lock for the compare and the push), so a hop of an ended
session is never queued into the next one:
- **server-world hops** run on the server world's tick before its Pre subscribers, in order per mod and mods in turn,
  at most 64 hops and 2 ms per mod and 4 ms in all per server step;
- **client-world hops** (`KILN_LEASE_CLIENT_HOP`) run on the game's main thread at the client world's step, after its
  posted work and before its Pre subscribers, at most 64 hops and 1 ms per mod and 2 ms in all per client step. On a
  joined client Kiln.Host runs them as the mods' tick (its drive lock, `Game.IsTickThread` true); on a hosting client
  as main-thread work that never takes that lock;
- **menu hops** (`KILN_LEASE_MENU_HOP`, #83, since 0.2.0-dev.30) run on the game's UI frame while no world runs:
  Kiln.Host's UI tick (`kiln.ui.tick`, about 30 a second in the main menu) calls the table's `menu_frame`, at most
  64 hops and 1 ms per mod and 2 ms in all per frame. The menu is `KILN_TASKS_WORLD_MENU` (3), a world kind of the
  lease table only: `world_session` and `tick_hop_in` take it, `resume_after_step_world` and the public table's
  `submit_in` do not (the menu has no Post edges). A menu session is one stretch between two worlds: `menu_frame` opens
  one while neither the server nor the client world has a live session, and the next world's start (either kind) ends
  it, dispatching its pending hops cancelled on the starting thread before that world's first Pre. Kiln.Host runs a
  menu hop under its drive lock with no thread marked as the mods' tick (`Game.IsTickThread` false; tick-only APIs
  refuse with a "menu hop" message). A dedicated server never opens a menu session;
- the rest wait for the next step of their world (or the next menu frame), never dropped; no two of them share a budget;
- **a mod's own hop budget** (since 0.2.0-dev.32.18): `Context.Tasks.HopBudget = new KilnHopBudget { ... }` sets the
  mod's hops a step (all worlds) and its milliseconds per server step, client step and menu frame, with no upper limit
  (null: the defaults above again). Kiln.Host passes it to the table's appended `hop_budget` once per world (hops 0
  clears it; all three or none). The core keeps it per owner and world: that owner's turn runs its whole budget whenever
  it comes, and its time is left out of the step budget (4 ms, 2 ms, 2 ms), which stays the budget of the owners on the
  default. A default owner that finds the step budget spent gets no turn that step and goes first in the next, as
  before; with no budget set the rounds are unchanged. The owner's seal (its unload) ends its budgets, and
  `KilnTasks.HopBudget` refuses once the unload began, so none outlives its mod;
- at a world's `KILN_WORLD_STOPPING` its pending hops are dispatched cancelled on the destroying thread (the server
  world's thread, or the main thread for the client world); the other world's are untouched;
- a hop asked for a world kind with no live world and no binding is refused at once (`KilnUnavailableException` in
  C#); one asked for a bound session that ended cancels the task.

Kiln.Host uses the table only when it belongs to the same build: it checks the table's size and version and compares
the core's build stamp with the one Kiln.Api was built with. On a mismatch `tasks.pool` is unavailable to C# mods, and
`kiln.log` says why (`tasks: C# tasks are off: ...`).

The core tells the host once when a managed task is quiescent: after its last segment returned and its last tick hop
was dispatched, also for a task that was cancelled before it ever ran. Until then the host keeps the task's state and
the load context of the mod's code alive, so a mod's assemblies are never unloaded under a running task. The core
releases a managed task's record right after that notification, so ended C# tasks do not count against the owner's
1024 records. A `NextGateWindow` wait belongs to the session it was asked in, of its world (`resume_after_step_world`):
the core arms it only while that session is still the live one, and it never wakes in another world or session.

A C# exception that ends a task faults only that task (`kiln.log` names the mod and the task once). It is not a handler
fault of the mod and does not count toward the fault policy that disables a mod. When a mod unloads or is disabled, its
tasks' cancellation is signalled first; their cancellation and `finally` continuations still run on the pool afterwards.

Unloading or reloading a mod never waits for its tasks on the tick. When the unload begins, before `OnUnload`, the mod
takes no new task, its queued tasks end cancelled and its running and suspended ones are signalled through their token;
a hop or a tick apply of an unloading mod never runs, and a hop its task asks for from then on ends the task cancelled
through its own token, with nothing logged. `OnUnload` then runs on the tick as usual. The mod's load context
is torn down once its tasks are quiescent: at once when they already are, otherwise by a Kiln maintenance thread that
joins them off the tick. A task still running 2 s later is logged once (`tasks: mod <id>: task '<name>' (<state>) did
not stop within 2 s; its load context stays pinned until its tasks finish`): the context stays loaded, other mods keep
ticking, and it unloads when the task ends. A dependency's context is torn down only after its dependents' tasks have
stopped. A reload loads the new instance at once, beside an old context that may still be pinned.

## Exit

Once the process's exit begins, queued tasks may never start and a `done` is not guaranteed: only the exit cleanup
budget (`KilnPluginInfo.on_unload` in `kiln_api.h`) applies, and nothing waits for tasks beyond it. A mod that frees
resources in `done` must not rely on `done` at exit; free them in `on_unload`, or leave them to the process exit.

Kiln's exit steps run at the process's exit call (`ntdll!RtlExitUserProcess`), before the loader lock is taken and
while every other thread still runs:

1. Every exit, a crash's non-zero one too: new submissions are refused (`SHUTDOWN`). One lock-free store, nothing else.
2. A normal exit (code 0): every owner is sealed, queued tasks are cancelled and running bodies are signalled
   (`cancelled()` returns 1).
3. Kiln's own services' exit handlers run: `kiln.engine` closes its write gate for good, so no task can take it any
   more.
4. The pool parks: from here no worker starts another body or `done`. The exiting thread waits up to 500 ms for the
   bodies already running. A body still running after that is named in `kiln.log` (`kiln.tasks: parked at exit; ...`);
   it can no longer take the engine's gate and ends with the process.
5. Then the plugins' `on_unload` handlers, where they are on.

The order is the same on every platform. On native Windows the plugins' handlers run only with `kiln.json`
`"unloadAtExit"`: `"on"`; with `"auto"` (the default) the link runs Kiln's own steps 1 to 4 there. Under Wine and Proton
(Linux servers, the Steam Deck) every handler runs, after the park: tasks no longer run while the plugins' handlers do,
which is new in this version (before, every handler ran last loaded first with the pool sealed but not parked).
`"off"` places no exit link at all, anywhere; the process exit then simply ends the pool's threads.

An exit called from a `DllMain` (the loader lock is held) does steps 1 and 2 only: nothing waits under the loader
lock. A body that ends the process itself is never waited for. Once the pool is parked, `drain_owner` does not wait:
it reports what is left (bodies still running, `done`s that will not be delivered). So don't wait for your own tasks in
`on_unload`.

When the exit call is never reached (a killed process, a crash that does not go through `ExitProcess`,
`"unloadAtExit": "off"`, or a link that could not be placed), the OS ends every thread at once. What still holds:

- the engine's gate is already closed if the server world stopped first (`KILN_WORLD_STOPPING`);
- engine reads are guarded copies, so a read of freed memory fails instead of crashing;
- nothing in Kiln's `DLL_PROCESS_DETACH` takes a pool lock or waits on a thread, so Kiln does not hang the exit;
- no `done` is promised, as above.

Tests: `native/core/tests/test-unload.sh` (where the link is placed), `test-unload-sequence.sh` (the order, over host
stubs), `test-tasks.sh` (the park, under ASan/UBSan and TSan) and `test-exit-wine.sh` (the exit block and the pool on
the Windows code path under headless Wine, ending in a real `ExitProcess` with tasks in flight).

The production pool lives for the whole process: it is never destroyed by a static destructor, and its shutdown comes
from Kiln's own exit path. A worker that will not stop within the exit bound is detached, never terminated.

## Kiln's own work on the pool

Kiln's own components run their background work on the same pool, each under a Kiln-internal owner of its own (never a
mod's), so the watchdog, `tick-stats.jsonl` and crash reports name it like a mod's task:

| Owner/task | What | Since |
|---|---|---|
| `kiln.saves/SaveWriter` | Kiln.Saves' save files (blobs, manifests, confirmations, pruning), [saves.md](saves.md) | 0.2.0-dev.30 |

A component's runner is one LongRunning task at a time, started with its first job and ended when it has nothing to
do; it counts against the pool's global LongRunning limit like any other. It is not a resident task: one that runs
longer than `watchdog_running_s` is really stuck on its work (a disk that does not answer), and the watchdog says so.

## Faults the pool cannot contain

A stack overflow in a native body is not contained, on native Windows (checked on Windows 11 25H2 on 2026-11-20 with
`native/core/tests/tasks_windows_host.cpp`) as under Wine (Linux servers, Proton): the structured-exception boundary does
not end the task, so it never turns Faulted and its owner is not quarantined. The worker stays stuck, the watchdog names
the task, only its owner's slot is held, other owners keep running, and exit detaches that worker within its bound.
Every other native fault (an access violation, a guard page) is contained as described above.

## Diagnostics

A watchdog sweeps once a second and writes one `kiln.log` warning for a task running, or queued, for more than 30 s,
naming the owner, the task, the state and the age. It reports each task once per state (never every sweep), also a
body that outlives its revoked owner; it only reports and never stops a task. A resident task (`KILN_TASK_RESIDENT`)
is reported running too long only after its cancellation was asked, counted from that moment. When a worker kind loses
its last worker (a fault, then its replacement could not start) `kiln.log` says so once, with the number of queued
tasks that wait, and once again when a retried start brings a worker back. While a task runs its worker's thread
description is `<mod>/<task>`.

Since 0.2.0-dev.33.27 a server world that takes no new step for 5 s while a mod's task has been running for about that long
gets one warning, `tick: no server step for 5 s (the last one is step N) while a mod's task runs: <mod>/<task> (task 0x..,
for 47 s)`, with up to four tasks, the oldest first. It is said once per standstill, by a native thread that a garbage
collection never stops. It names what runs, not a proven cause: the game may stand still for a reason of its own.

Since issue #49 the pool is also visible where Kiln already reports performance and crashes:

- **`tick-stats.jsonl`**: on the line of the world that drives the mods (the server world's on a dedicated server and
  a hosting client, the client world's on a joined client), an optional `"tasks"` object appended after the existing
  fields — the window's id, span and age; the pool's workers, LongRunning workers and deepest queue; one row per
  owner *instance* (a reload starts a new row, never mixed with the old one; at most 64 rows, then
  `"owners_truncated":true`) with queued/running current and window max, completed/faulted/cancelled in the
  window, `cpu_ms` and `wall_ms`, the window's longest segment and its name (a resident task's body adds no time and
  is never the longest segment), and the watchdog, queue-full and blocked-unload counts; the tick hops' apply account
  (applied, deferred, cancelled, its time, the budget stops, the owners served and the backlog) of that line's world;
  and that world's refused hops. A hosting client's
  client-world line carries `"tasks": {"apply": ..., "hops": ...}` for the client world's hops alone (the pool-wide
  parts are on its server line, so a window is never split). The object is absent when the pool does not exist, so a
  line without a pool keeps its older shape byte for byte.
- **Crash reports**, native and managed alike: a `-- Tasks --` section with up to 16 running tasks (thread, mod,
  task name, handle, start, elapsed, running / suspended / on-tick / on-tick-client) and the last 16 fault summaries.
  A managed
  report reads the same store through five members appended to the Kiln-internal host table (owner count, owner
  row, running row, fault row, totals); a supplier that throws still leaves a written report.

Both read an immortal, fixed-size, lock-free store (64 owner slots, 64 running entries, 16 faults;
`native/core/src/tasks_stats.{h,cpp}`): every field is atomic, compound updates publish through a per-slot
seqlock, and readers copy with a bounded retry and then write `(task snapshot unavailable)`. Collecting never
blocks the tick, never takes the pool lock and allocates nothing on a crash path. A segment's cost is two clock
reads (wall, and the executing thread's CPU) and a few relaxed atomic updates.

CPU time on Windows comes from `GetThreadTimes` (kernel + user). The units are exact, but the values advance in
steps: at the scheduler quantum (~15.6 ms) on Windows, and at 10 ms under Wine and Proton, which read the Linux
thread's tick count. So a segment's `cpu_ms` is coarse: usually 0 for a short segment, and a whole step for one
that crosses a boundary. Summed over a minute's window it is still a fair measure of a mod's CPU. `QueryThreadCycleTime`
was not used: it has no documented frequency to convert cycles to time, and under Wine it does not advance at all
(the Wine host test prints both clocks). Wall time excludes nothing. CPU time excludes the time a thread spent
awaiting IO, because the thread was not executing then.
