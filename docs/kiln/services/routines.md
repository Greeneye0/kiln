# kiln.routines: villager day plans

Since 0.2.0-dev.31. Native service `kiln.routines` v1 (`kiln-routines.dll`, `native/core/abi/services/kiln_routines.h`,
`native/services/routines/`), managed face `Routines` and `RoutineBlock` in `Kiln.Blocks` (namespace `Kiln`).

A mod gives a villager a **day plan**: windows of the game day, each with one of the game's own villager tasks (idle,
roam, sit, inspect, sleep, or "vanilla": the game's own choice), and a fallback. When a villager with a plan reaches a
decision, the window of the game minute says which task it takes; the game's own code then walks, finds the seat or the
bed, sits, sleeps and plays the animations. Nothing is teleported and nothing is placed: a plan only answers the
question the game asks at a decision. A villager without a plan runs the game's code unchanged.

| Layer | Where |
|---|---|
| Symbols | sigdb feature `routines.decisions`: the villager worker, its task chooser, the state setters, the sleep check, the command handler, the write marks and the context offsets, on the server and on the game client (the hosting client's own world) |
| C table | `native/core/abi/services/kiln_routines.h` |
| Native | `native/services/routines/` -> `kiln/services/kiln-routines.dll` |
| Managed | `managed/services/Kiln.Blocks/Npc/Routine*.cs` (`Routines`, `RoutineBlock`, the events, the saved assignments; since 1.0 `RoutineTravel.cs` and `RoutineTravelDriver.cs`: places, stations, jobs) |
| Data | the `routines` section of `blocks/*.json` and an NPC block's `routine` ([schemas/kiln-blocks.md](../modding/schemas/kiln-blocks.md#routine)) |
| Test kit | `KilnHarness.Routines` (`managed/Kiln.TestKit/Fakes/Routines/`) |
| Lab test | `mods/tests/routines-test` (PASS/FAIL lines in kiln.log) |
| Sample | `mods/samples/VillagerRoutine` |
| Guided check | `16g-cc16g` (`mods/tests/client-pass/Dev31Routines.cs`) |

## Capabilities

| Row | Means | Off when |
|---|---|---|
| `kiln.routines` | the native table is there | `kiln-routines.dll` is not loaded |
| `routines.decisions` | plans choose villagers' tasks: on a dedicated server, and in the world of a game that hosts | the game build's symbols did not resolve, a hook did not install, or `kiln.world` / its Pre and Post are missing (the managed row is lowered then) |
| `routines.anchors` | `goTo` tasks walk to a place and stay | `kiln.routines` is missing or too old, or the build lacks a verified movement target, server position, `TeleportCount`, `routines.keep_home` or owner-scoped voxel rays. See the travel message in `kiln.log` |
| `routines.jobs` | since 1.0: `job` tasks (work at a station) | as `routines.anchors` |

Before 1.0 both were off by policy. For "go there and wait" without a routine, `Villager.HoldAt(spot, hold)`
([npcs.md](npcs.md#holding-a-villager-since-020-dev3133)) still works: it is a manual command, so it suspends a routine on
that villager until `Resume`.

`routines.decisions` is not held by the client gate: nothing ships switched off in 0.2.0-dev.31. Its real-game check is
the guided check `16g-cc16g`, "Unconfirmed" until the owner has played it. A joined client never decides for villagers:
the server does, and a game without Kiln that joins sees the villagers as the server moves them.

## A plan

```csharp
var day = Blocks.Define("day", new RoutineBlock
{
    Version = 1,
    Windows =
    [
        new RoutineWindow(6 * 60, 12 * 60, new InspectTask()),
        new RoutineWindow(12 * 60, 14 * 60, new SitTask()),
        new RoutineWindow(14 * 60, 21 * 60, new RoamTask()),
        new RoutineWindow(21 * 60, 6 * 60, new SleepTask(), Priority: 5),  // over midnight
    ],
    Fallback = new IdleTask(),
});
var result = await Routines.Assign(villager, day);
if (!result.Ok) Log.Warn($"no routine: {result.Reason}");
```

The same in `blocks/*.json`:

```json
{
  "format": 1,
  "routines": {
    "day": {
      "version": 1,
      "windows": [
        { "startMinute": 360, "endMinute": 720, "task": { "kind": "inspect" } },
        { "startMinute": 720, "endMinute": 840, "task": { "kind": "sit" } },
        { "startMinute": 840, "endMinute": 1260, "task": { "kind": "roam" } },
        { "startMinute": 1260, "endMinute": 360, "priority": 5, "task": { "kind": "sleep" } }
      ],
      "fallback": { "kind": "idle" }
    }
  }
}
```

A plan from data is found by name: `Blocks.Find("day", "<mod>") as BlockHandle<RoutineBlock>`.

| Type | Members |
|---|---|
| `RoutineBlock` | `Version` (uint, default 1), `Was` (the name it had before a rename), `Windows` (at most 64), `Fallback` (default `VanillaTask`) |
| `RoutineWindow(StartMinute, EndMinute, Task, Priority = 0, AllDay = false)` | minutes of the game day, 0..1439 (0 is midnight); end-exclusive; a start after the end runs over midnight; start = end is refused except `AllDay` with 0 and 0 |
| Tasks | `VanillaTask` (the game's own choice: its sleep check, its social targets, its weighted pick), `IdleTask` (stand, for the game's own idle time), `RoamTask` (walk around home, by the villager's own range), `SleepTask` (the game's own sleep, see below), `SitTask` (find a seat nearby and sit), `InspectTask` (find something nearby to look at or work on): none takes a value. Since 1.0 also `new GoToTask { Place = "market", Radius = 3, Height = 1.5 }` and `new JobTask { Station = "mill", Radius = 2, Height = 1.5, Minutes = 30 }` ([travel and jobs](#travel-and-jobs-since-10)) |

**Which window.** At each decision the villager takes the window with the highest priority among the windows that
cover the game minute; equal priorities go to the window written first. A minute no window covers runs the
`Fallback` as a task. The fallback is `VanillaTask`, `IdleTask` or `RoamTask` only (a task that can always run).

A changed window takes effect at the villager's next decision, not at once: a villager sitting at 13:59 finishes its
sit before it roams. Villagers decide only near a player: the game pauses a villager's state machine when no player is
in range (about 150 m), and a routine changes nothing while it is paused. It picks up again when a player comes back.

What is wrong with a plan throws `BlockError` (an `ArgumentException`) at `Blocks.Define` or when its JSON file is
read: more than 64 windows, a minute outside 0..1439, start = end without `AllDay`, `Version` 0, a `Was` that is not
a local name, a fallback other than vanilla, idle or roam, and in JSON a `duration` or `radius` of an idle or roam.
Since 1.0 a `goTo` takes `place`, `radius` and `height` (metres), a `job` takes `station`, `radius`, `height` and
`minutes`, all of them, once: a place's name that is not a local name, a radius or height not above 0 or above
2147483.647 m, or minutes under 0 are refused. On the wire they are whole millimetres (`radiusMm`, `heightMm`) and
`workMinutes`, and they are part of the plan's hash: another radius is another plan.

## Sleep and staying awake

- **`SleepTask` is the game's own sleep.** At the decision Kiln asks the game's own sleep check for that villager. When
  the game's sleep window for it allows it (its own sleep and wake times), the game takes FindBed and the villager walks
  to its bed and sleeps. When it does not, the sleep is refused with `NativeSleepNotCurrentlyAllowed` (a task event)
  and the fallback runs until the next decision. A plan cannot make a villager sleep by day.
- **Beds.** `SleepTask` uses the villager's bed through the game's own FindBed (its assigned bed, or a free one in
  range). Routines never assign beds: assign a bed with `Survivors.AssignBed` (package 18).
- **Keep-awake.** While the plan's task is Idle, Roam, Sit, Inspect, GoTo or Job, the game's own "go to bed" check
  answers no for that villager: it stays up until its next decision, at night too. Before the first decision after an
  assignment, replacement, resume or restart restore, when the current window wants one of those awake tasks, Kiln
  already keeps the villager awake and wakes a pre-existing Sleep through `FinishTask` (or ends a trip to bed in
  `FindBed` / `GoToTarget`), so the routine starts promptly instead of waiting for the villager's game wake-up hour.
  Vanilla and Sleep tasks (and undecided windows wanting them) leave the game's check alone. The game's sleep check
  runs at most once per decision (a refused Sleep followed by a vanilla fallback does not ask twice).

## Travel and jobs (since 1.0)

A `goTo` window walks the villager to a **place** and keeps him there; a `job` window walks him to a **station's** place
and keeps him at work. Both are the game's own walk: Kiln sends no command, so the routine is not suspended by its own
walk, and a player's or a mod's GoTo, Reset, `HoldAt` or `Follow` still suspends it as before (manual control wins).

| Call | Does |
|---|---|
| `Routines.SetPlace(Villager, name, WorldPosition)` | sets the calling mod's place `name` for that villager: its `goTo` windows that name it as their place, and its `job` windows that name it as their station when the mod defined no station of that name. The same point again changes nothing |
| `Routines.SetPlace(Villager, name, EntityId)` | tracks the captured entity. Distant horizontal changes up to half the smallest applicable radius are batched. Height changes and nearby movements update the point immediately. A missing target or different spawn stamp gives `TargetGone` |
| `Routines.ClearPlace(Villager, name)` | takes it away: a task that needs it is refused `PlaceMissing`, a walk to it or a stay at it ends |
| `Routines.SettleJob(Villager, invocation, RoutineJobOutcome)` | ends the job task at work under that invocation (from its `Working` task event): `Done` completes it, `Failed`, `NoIngredients`, `NoOutputSpace` refuse it with that reason. One result per job; false when he is not at work under it |
| `Routines.DefineStation(name, RoutineStation)` / `RemoveStation(name)` | the calling mod's station for its `job` windows: spots, the stock and room each job reserves, and the job's effect |

```csharp
// once, in OnLoad: the miller works by day and walks to the market in the evening
var day = Blocks.Define("millers-day", new RoutineBlock
{
    Windows =
    [
        new RoutineWindow(6 * 60, 18 * 60, new JobTask { Station = "mill", Radius = 2, Height = 1.5, Minutes = 30 }),
        new RoutineWindow(18 * 60, 21 * 60, new GoToTask { Place = "market", Radius = 3, Height = 1.5 }),
    ],
});

// in every world, on the tick thread
if (!Capabilities.Is("routines.decisions") || !Capabilities.Is("routines.anchors") || !Capabilities.Is("routines.jobs")) return;
Routines.SetPlace(miller, "market", market);
Routines.DefineStation("mill", new RoutineStation
{
    Spots = [millstone],
    Needs = [new RoutineStock(chest, grain, 5)],
    Room = [new RoutineRoom(shelf, 1)],
    Work = Grind,  // Task<RoutineJobOutcome> Grind(RoutineJob job): the one effect of a job, with job.Id as its request id
});
var result = await Routines.Assign(miller, day);
if (!result.Ok) Log.Warn($"no routine for the miller: {result.Reason}");
```

**Arrival.** On the server tick, Kiln resolves one live villager for the roster id and checks the server session,
entity generation, current schedule window, `CurrentTransform` and `TeleportCount`. A missing read suspends
travel and preserves the last counter for the next readable step. The worker must be within `radius` horizontally
and `height` vertically.
The game often stops 2 to 3 m short of its target (docs/re/creatures.md §18), so small radii can produce
`ShortOfPlace`. Ending a walk or waiting longer cannot establish arrival.

Kiln uses `kiln.queries` on the tick thread to check terrain or building support within one voxel (0.5 m) of each
point and the segment half a metre above them. A blocked segment cannot count as arrival. An unavailable read,
including a ray budget refusal, defers the decision. This check cannot identify prop colliders or validate an
entire path. Use a place on loaded terrain or building voxels. Travel also needs `routines.keep_home` so base
adoption cannot silently move the worker’s home.

Entity places and station inventories use `EntityRef` plus the session and generation returned by
`WorldConcurrent.Open` on the server. This also covers entities with a zero spawn serial. Set the place or
define the station again after a failed initial capture or for a replacement entity. A station supplies its own
point while a worker is seated or queued and restores any explicit place when the worker leaves. Switching
between those two owners of the point starts a fresh invocation even at identical coordinates.
Kiln refreshes tracked places after station callbacks and checks the villager roster again before publishing
travel decisions. If a mod destroys the target through `Spawn.Destroy` later in the same Pre, the destruction
event clears its point before mod event handlers run.

Places and stations belong to the running world. Kiln forgets them when that world stops. A mod that stays loaded
while a player hosts another world, or the same one again, must set its places and define its stations again.

| Task reason | Means |
|---|---|
| `PlaceMissing` | no place of that name is set for him (refused: the fallback runs once, then the window is tried again) |
| `TargetGone`, `StationBusy`, `NoIngredients`, `NoOutputSpace` | the place says why it has no point now (as `PlaceMissing`) |
| `ShortOfPlace`, `OtherFloor`, `Unreachable` | the walk ended away from the place: short of it, within the radius on another floor, or the game dropped the walk's point |
| `Teleported` | a teleport interrupted the walk or work. A landing in range remains ineligible on retry until the worker or target moves out of range |
| `HomeReturn` | a teleport toward the saved home ended within the window’s measure of it (refused) |
| `Unloaded` | he left the world (suspended) |
| `LeftPlace` | a job worker is no longer at his station (suspended) |
| `JobFailed` | the job was settled `Failed` |

Each step commits queued orders first. Kiln refreshes followed targets and station reservations before
judging arrival against that step's point. A walk turns to a moved place. A villager who had arrived or
was working walks to it again. While a
`goTo` or `job` window is current and its place lies farther from his home than the game's leash (max(targetRadius,
bedRadius) + 1 m) reaches with the window's radius, Kiln widens the leash on his private `ActiveNpcState` copy (the
layer `Follow` and `HoldAt` use, under an owner of its own) and narrows it after the window; where that copy is refused,
the game's way home ends the walk and the task says `HomeReturn`.

**Jobs.** At a job's place kiln.routines has him `Working` (a task state since 1.0): he stands through the game's idle
cycles under one invocation until the job is settled. A station (`RoutineStation`) settles its jobs itself:

- **Spots.** Loaded workers with a current job window can hold a spot. Kiln can prepare a spot one minute ahead
  unless a `goTo` window is active. Workers waiting for a spot get the next turn in arrival
  order. If the walk is refused or interrupted before arrival, the next worker gets a turn at the spot,
  stock and room. A worker can give up a spot as soon as the effect finishes. Kiln checks the result
  at the original spot before sending that worker to another one. Manual suspension, unloading and
  the end of the window release the worker.
- **Stock and room.** A job reserves its `Needs` and `Room` against earlier claims. Kiln uses `Items.Read` to
  check them before the walk and again before the effect. An unreadable or depleted inventory gives
  `NoIngredients` or `NoOutputSpace`. Players can still move items. Use checked inventory operations in `Work`.
- **Work time.** Each counted step needs the current invocation, schedule window, actor, station, supported
  surface, position and teleport counter. A clock change adds no work time. If the clock becomes unavailable,
  Kiln releases seats and unstarted reservations. An interruption before dispatch cancels the work. An effect in
  flight retains its reservation until it finishes. `Work` runs under the defining mod and its outcome settles the
  invocation if it still exists. Exceptions and cancellation give `Failed`.
- **Recovery.** Before calling `Work`, Kiln records the job id, worker, station and spot in the world’s routine book.
  A save containing unfinished work allows another call with that id, `Replay = true` and invocation zero when
  the owning mod defines the station again, also when the mod was missing for some world starts in between.
  If the book or travel service was unavailable, Kiln retries
  recovery before seating new workers when both return. Kiln checks access again before each replay, even
  when several jobs use the same station. The spot index must still exist. If the station returns
  late, replay waits for any effect already using its worker or spot, or holding stock or slots that
  cannot cover both jobs. A job whose effect has yet to start gives up a conflicting reservation.
  After competing effects finish, replay can recover a receipt even if the original job used the
  last item or slot. A replay has no active walk to settle.
  The mod controls pace, costs, output and compensation.
- **Exactly-once effects.** Use a durable idempotency key. For the same cost and restored save generation,
  `ItemCosts.Take(selection, count, job.Id)` reuses the receipt. Handle `RequestConflict`, `WorldEnded` and
  `Uncertain` as described in [item costs](../modding/item-costs.md). For an item instance change, use
  `PaidChanges` where applicable. Other effects need their own durable receipt. A failed outcome cannot undo a
  payout, a partial change or an external write. A crash before a save can restore an earlier generation.

Without a station of that name a `job` window uses the mod's own place (`SetPlace`) and the mod settles each job
(`SettleJob`) when it likes.

Why this lives in the routine engine and not in the existing walks: `Villager.GoTo`, `WalkTo` and `HoldAt` are manual
commands (an `npc_go_to` with a kiln.routines hold): they suspend the villager's routine as a player's command does, and
that suspension is saved, so a routine cannot use them as its own task. `NpcControl.MoveTo` drives creatures whose game AI
is off, and `Kiln.Build` jobs are terrain work. The routine's own walk reuses the game's GoTo path (Roam with the
walker's target, `common_target` in sigdb), the teleport counter and home read the way `VillagerHolds` reads them,
`GameVillagers`' leash layer, and for job effects the existing `ItemCosts`, `Items` and `Stations` calls.

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 1.0). The reads are `[ServerOnly]`
and `[TickThreadOnly]` like the calls, need mod code, and need no capability (without one nothing was set, so they
answer null or empty):

- `Routines.SetPlace(villager, name, …)` / `ClearPlace` → `Routines.PlaceOf(villager, name)`: a `RoutinePlace` with the
  point (`At`) or the entity it follows (`Target`), as SetPlace took it; null when the mod has no place of that name on
  him. `Routines.Places(villager)` lists them all by name. A null villager or name throws `ArgumentNullException`.
- `Routines.DefineStation(name, station)` / `RemoveStation` → `Routines.Station(name)`: the `RoutineStation` as it was
  defined (a copy); `Routines.Stations` lists them all by name.

They answer what the mod set, not where the villager walks now: a followed entity that is gone is still named (the
task says `TargetGone`), and a station's spot that stands in for the place while he is seated does not change it. A
villager who left the world keeps his places. Each mod reads only its own places and stations. Before a world loads
and after it stops, they answer null and empty (places and stations belong to one world, above).

A call of a mod that already unloaded (its own thread, a timer, or an await that resumes after the unload) sets, takes
away and settles nothing, and its reads answer null and empty: its places and stations went with it, and the same mod
loaded again keeps its own.

## Calls

| Member | Answers |
|---|---|
| `Routines.Assign(Villager, BlockHandle<RoutineBlock>)` | `Task<RoutineResult>`: binds the plan, or replaces the calling mod's plan on that villager |
| `Routines.Remove(Villager)` | `Task<RoutineResult>`: takes the calling mod's plan off; the game chooses again. No routine: `Ok`, revision 0, no event |
| `Routines.Resume(Villager)` | `Task<RoutineResult>`: ends a manual suspension (below); a Follow on the villager ends. Not suspended: `Ok`, nothing changes, no event |
| `Routines.Inspect(Villager)` | `RoutineSnapshot?`: the routine on the villager now (any mod's), or null |
| `NpcBlock.Routine` | an NPC block's plan (a routine of the mod by handle or name, or a plan written inline, which becomes the block `<npc block>.routine`): given to that villager at each world start when the world has no saved routine for it. Its owner is the mod |

All are `[ServerOnly]`; the calls are `[TickThreadOnly]`. A mod assigns only the plans it defined itself.

`RoutineResult(Ok, Reason, NpcId, Revision)` says the **assignment** changed (or already was as asked), not that a task
ran: `Ok` also when the villager is paused, not in the world, or its first task cannot start. The change is made at
the start of the next step and the task completes on that step's Post. What the villager's tasks do comes only as
`RoutineTaskChangedEvent`.

`RoutineSnapshot`: `NpcId`, `Owner` (mod id), `Key` (`<mod>:<name>`, the name being `Was` when given),
`PlanVersion`, `Revision`, `Assignment` (`RoutineAssignmentState`: `Assigned`, `ManualSuspended`, `PendingSpawn`,
`VersionMismatch`, `Removed`), `WindowIndex` (-1: the fallback or no task), `Invocation` (the task's serial),
`Task`, `TaskState` (`RoutineTaskState`: `None`, `Chosen`, `Started`, `Completed`, `Refused`, `Suspended`; since 1.0
`Working`),
`NativeState` (the game's live `VillagerState`, updated on every worker step including before the first decision and while suspended), `LastReason`.

## Rules

- **One owner per villager.** The first mod whose assign is accepted holds the villager; it may replace its plan. Another
  mod's assign, remove or resume answers `Ok = false`, `Reason = "OwnedBy:<mod>"`, and changes nothing. There is no
  priority between mods. A mod's routines come with its own owner, whether its code assigned them or its blocks files
  (`npc.routine`) did, so after a restart its code can change the routines its data files gave. The owner's unload
  removes its routines from the running world at the next step (event reason `OwnerUnloaded`), but not from the world's
  save: a server stop unloads every mod before its last save, and a mod switched off may come back. A mod reloaded while
  the world runs gets its saved routines bound again as soon as it is back with its plans; at the next world start a
  saved routine is bound again when its mod and plan are there. It stays saved when they are not: it waits for a mod that is
  not loaded, and is refused when only its plan is gone ([Restart](#restart)).
- **Queue.** At most 256 changes wait for the next step; one more answers `QueueFull` before anything changed. A world
  that stops completes what is queued with `WorldStopped`. A mod that unloads is never called back: its queued changes
  are dropped (its tasks are canceled).
- **World start.** Until the world's saved routines are bound again (its data is there and no mod's data files wait for
  their pass, normally within the first steps), `Assign`, `Remove` and `Resume` answer `Ok = false`,
  `Reason = "WorldLoading"`: call again at a later step. Once they can, a call first binds the saved routines, so a
  change made early is never undone by them. If travel is unavailable or the native queue is full, Kiln retries
  affected saved travel plans and first-time NPC block travel assignments when service returns. A deferred
  plan holds no station spot. Its owner can remove it while it waits.
- **Revisions** count the changes of all assignments of a world and never go back, also across a restart.
- **Kiln's holds** (since 0.2.0-dev.31.33): while a `Villager.HoldAt(spot, hold)` or a `Follow` holds a villager, the
  hooks decide for it in the routine's place (it stands, it stays awake) and its routine is suspended as by a manual
  command (`ManualSuspended`, `LastReason` `ManualCommand`); after the hold the routine stays suspended until `Resume`,
  which ends a hold (`Villager.Release`) as it ends a Follow.
- **A hold that skips the worker** (since 0.2.0-dev.31.33): while a villager with a combat body fights
  ([villager-combat.md](villager-combat.md#the-two-brains)), his hold carries `KILN_ROUTINES_HOLD_SKIP_WORKER` and the
  game's villager worker does not run for him at all (no command, no interrupt pass, no state machine, no way home); his
  enemy brain moves him. His routine is suspended as by any hold. When the fight ends under a Follow's or a HoldAt's hold,
  that hold goes on without the flag. `hold_flags()` says whether this kiln.routines takes it.
- **A hold that gets him up** (since 0.2.0-dev.32.3, Living Legends #48): a Follow's hold carries
  `KILN_ROUTINES_HOLD_GET_UP` when `hold_flags()` lists it. A held villager in Sleep is then finished with the game's
  FinishState at the SleepCheck of the interrupt pass, so the game's FinishTask gets him off the bed (its sequence, the
  teleport back beside the bed) before the hold stands him. A command he takes meanwhile would cut FinishTask short, so
  the Follow waits while he is in Sleep or FinishTask. The counters line has `got up`.
- **A hold the game's roam never takes** (since 0.2.0-dev.32.3, Living Legends #50): a Follow's hold also carries
  `KILN_ROUTINES_HOLD_NO_ROAM` when `hold_flags()` lists it. A Roam the game enters by itself (after a player's talk, a
  seat, its way home: Roam then walks to a random point around his home) becomes the game's Idle, and so does a Roam
  whose point the walker gave up (a GoTo to a place with no path: the walker clears `currentTargetPosition` and Roam
  would pick a point around home at its next update), at the interrupt pass before that update. A GoTo he can walk is
  unchanged. The counters line has `roams stood`. The layout check reads NpcCommon's `currentTargetPosition` through the
  constant `routines/common.targetPosition`, checked against the game's reflection.
- **A hold that keeps the home** (since 0.2.0-dev.32.3, Living Legends #51): Follow's, HoldAt's and Stay's holds carry
  `KILN_ROUTINES_HOLD_KEEP_HOME` (unless the mod's `KeepHome` option says no) when `hold_flags()` lists it. The game's
  base adoption (more than 150 m from home inside a player base: his position becomes his home, at every update with a
  player near) is undone in the same update: the home the worker's update began with goes back on return from base adoption,
  before the interrupt pass (including paths that skip SleepCheck) and the state machine, through the record's write tracker. A Reset in that update, and a home written between
  updates (`Villager.SetHome`), are kept from then on. `KILN_ROUTINES_HOLD_PASSIVE` (with `KEEP_HOME` only) is a hold
  that decides nothing and suspends no routine: a Stay's. Releasing such a hold leaves a tail that keeps the home while
  the game decides, until an update with a player near leaves the home alone (its way home took him there). Both need
  the sigdb feature `routines.keep_home` (`routines/ctx.saved` 0x1e0 and `ctx.savedTracker` 0x208 on both exes, checked
  against the reflection and, each update, against the ActiveNpcStateSaved kiln.world names); without it they are not
  in `hold_flags()`. The counters line has `homes kept` and `home mismatches`.
- **A hold that rests the worker** (since 1.0): for a villager without a combat body whom a mod's own brain drives
  ([villager-combat.md](villager-combat.md#the-two-brains)). `KILN_ROUTINES_HOLD_REST_WORKER` holds him, and while he
  stands in Idle with no command for him and no talk with a player, the game's worker does not run, so it writes nothing
  beside the brain. A Reset or GoTo sent to him, also the summon a player uses, wakes it in the same update, and so does a
  talk (turning to the player, greeting, a conversation). He rests again after 30 updates in a row (half a second) with
  none of that. `worker_rests(npc_id)` says whether he was at rest in the last step: the brain lets go of him in every
  step it says no. **While the brain drives him, the game does not call his worker at all.** The worker's program needs the
  SteeringAgent, which the movement lease takes away ([creature-control.md](creature-control.md)). Kiln then watches him
  itself in every step: his state, his talk, and the commands sent to him. He stays at rest until one of them wants
  something of him. A command sent to him meanwhile is kept, and his worker takes it as soon as it runs again, a few steps
  later. Up to 16 are kept in their order; with more, the oldest go and kiln.log says so. They go with him and with the
  world. `KILN_ROUTINES_HOLD_SKIP_WORKER` beside it wins (a fight), and a routine that is not suspended wins too:
  this is the one hold that suspends no routine and stands him only while there is none, or it is suspended. While the
  worker rests there is no interrupt pass either (water, a build cursor), no way home and no base adoption. The flag needs
  the sigdb feature `routines.rest_worker` (the command list in the worker's context, `routines/ctx.commands`) and
  kiln.world's programs (`kiln_routines_commands` reads the commands); without them `hold_flags()` leaves it out and nothing
  else changes. The counters line has `rested workers` (updates his worker rested in), `rested without a call` (steps he
  stayed at rest in while a brain drove him), `commands kept` and `handed over`.
- **Manual commands suspend.** `Villager.GoTo`, `Teleport`, `Stay` or `Follow` (or any other source of the game's Reset
  or GoTo command that the villager takes: a native plugin, another loader) suspend its routine: the running task ends
  `Suspended`, the assignment becomes `ManualSuspended` (event reason `ManualSuspended`), and the game decides for the
  villager until the owner calls `Routines.Resume`. `StopFollowing` does not resume. `Resume` ends a Follow at the
  call (a GoTo the Follow sent just before is dropped, not taken as a new manual command) and lets the plan decide again
  at the villager's next decision, without a teleport; the snapshot shows no task until then. A command the game ignores
  (a GoTo while the villager is in state `Start`) suspends nothing. `LastReason` is `ManualCommand` while suspended.
  For travel plans, an accepted GoTo on the resume step suspends the routine again unless the previous step had
  an active hold. Immediately after that hold, the game cannot distinguish a new GoTo from queued steering.
  Send a new order on the following step in that case.
- **A player's summon tool suspends too.** The game's command carries no sender: a player re-homing a villager with the
  summon tool sends the same Reset as `Villager.Teleport`, and the routine is suspended (and saved so) until the
  owner's `Resume`. A mod that wants routines to follow re-homing calls `Resume` on `RoutineAssignmentChangedEvent` with
  reason `ManualSuspended` when no code of its own moved the villager. (The intended rule, re-homing keeps the routine,
  needs a hook on the summon tool's own path: not in this version.)
- **Interruptions stay the game's.** Water, the build cursor, dialogue and the game's other safety states interrupt a
  task as without a plan (task state `Suspended`, reason `SafetyInterrupt` or `Interrupted`); the plan decides again at
  the next decision. A task the game cannot do (no seat, no bed, no path) ends `Refused`, and the next decision tries
  again.

## Events

| Event | When | Notes |
|---|---|---|
| `RoutineAssignmentChangedEvent` | an assignment was made, replaced, suspended, resumed, migrated, refused at a restart or removed | `Before` (null for a new one), `After`, `Reason`, `Teardown`. Never dropped |
| `RoutineTaskChangedEvent` | a task was chosen, started, completed, refused or suspended | `NpcId`, `Key`, `PlanVersion`, `Revision`, `Invocation`, `Task`, `From`, `To`, `Reason`, `Teardown`. Can be dropped under load: when one villager changes its task more than 16 times in one step, the newest change is kept and the ones in between are lost (kiln.log counts them) |

Both are `[ServerOnly, AnyThread]` and observe only. They are posted on the tick thread on Post, after the step the
change was made in. When the world stops, every assignment gets one event with `Teardown` set (`After.Assignment`
`PendingSpawn`) and a running task one with `To = Suspended`, reason `WorldStopped`; these come while the world stops
or at the start of the next step: a handler must not use the world (villagers, entities) when `Teardown` is set.

Assignment reasons: `Assigned`, `Replaced`, `ManualSuspended`, `Resumed`, `Removed`, `OwnerUnloaded`, `WorldStopped`,
and at a restart `Migrated`, `VersionNotBumped`, `Downgrade`, `DefinitionMissing`, `OtherWorld` (before 1.0 also
`OwnerMissing`). Task
reasons: `NativeSleepNotCurrentlyAllowed`, `TaskFailed`, `NoTransition`, `SafetyInterrupt`, `Interrupted`,
`ManualSuspended`, `Replaced`, `Removed`, `WorldStopped`, and since 1.0 the travel reasons above.

## Restart

Assignments are saved with the world (Kiln.Blocks' own world data, written with every world save): per villager its
NpcId, the owner mod, the plan's key, version and content hash, the manual suspension and the revision. Never an entity
id or the task that was running. The mods define their plans in `OnLoad`; when the world is ready, each saved assignment
is decided against the plans as defined now:

| Saved vs defined | Outcome | Event |
|---|---|---|
| same version, same content | bound again at its saved revision (a manual suspension stays) | none |
| a higher `Version` | migrated to the new plan, at a new revision | `Migrated` |
| same version, other content | refused; kept, suspended as `VersionMismatch` | `VersionNotBumped` |
| a lower `Version` | refused; kept, suspended as `VersionMismatch` | `Downgrade` |
| the owner mod is not loaded | kept as it is; waits for the mod (before 1.0: removed, `OwnerMissing`) | none |
| the plan is not defined now | refused; kept, suspended as `VersionMismatch` (before 1.0: removed) | `DefinitionMissing` |
| the saved book is another world's | removed | `OtherWorld` |

**A routine that waits for its mod** (since 1.0) holds the villager for nobody: he does what the game wants, `Inspect`
answers null, and another mod can give him a routine, which then takes the saved one's place. Once the mod is there again,
at a later world start or loaded into the running world, the table above decides as if it had never been away. A mod that
was missing once (an update that failed, a switched-off mod, a Kiln too old for it) so costs no villager his work. kiln.log
says at each world start how many routines wait and for which mods. A Kiln before 1.0 still removes them when it runs the
world without the mod.

**Raise `Version` when you change a plan** (its windows or its fallback). Renaming a plan keeps its saved assignments
when the new block says `Was = "<old name>"`. After the restart the time of day decides: nothing of the time between is
replayed. The routine of an NPC block (`NpcBlock.Routine`) is given at each world start only to a villager the world has
no saved routine for and whose owner did not remove it (`Routines.Remove`: the removal is saved and sticks). A saved
routine whose mod or plan is not there does not count: the block's routine is given and takes its place. A routine
refused at a restart (`VersionMismatch`) is not running; its owner's `Routines.Remove` takes it out of the save.

The hooks' counters (decisions, pauses and resumes, sleep checks kept awake, MarkWritten calls, manual commands) are in
kiln.log as `routines: counters (...)` lines, at a world's stop and about every 10 s while they change.

## Threads and errors

- The calls: tick thread (`InvalidOperationException` otherwise, and from code that is not a mod's). The answers of
  `Assign`, `Remove` and `Resume` complete on the tick thread, on the Post of the next step; their continuations are
  canceled when the calling mod unloads first.
- A refusal (another mod's routine, the queue, a stopped world, a revoked owner, `NotAssigned` for a resume without a
  routine): `Ok = false` with the reason. Never an exception.
- A call of `Assign`, `Remove` or `Resume` of a mod that already unloaded (its own thread, a timer, or an await that
  resumes after the unload) answers `Ok = false` with `Revoked` at once and changes nothing: the routines of the same mod
  loaded again stay its own. The unloading instance's own `Assign` keeps the plan checks and throws it had before 1.0,
  then does the same. Its own `Remove` still drops a saved routine that waits to be bound again (one the restart refused or
  put off), as before 1.0, unless the mod has been loaded again since; the routines on villagers go with the mod.
- A bad argument: `ArgumentException` (`BlockError` at `Define`; at `Assign` a plan of another mod, or a handle that is
  no longer defined because its mod was reloaded: define it again and use the new handle).
- `routines.decisions` off: `KilnUnavailableException` naming `routines.decisions`, decided from what is true at the call.

## Limits (this version)

- No forced daytime sleep, no sleep or wake times of a plan's own.
- No idle duration or roam radius: the villager's own.
- Travel arrives where the server has the villager; it does not plan a path. A place the game's walk cannot reach ends
  in `ShortOfPlace`, `OtherFloor` or `Unreachable` and the window is tried again after the fallback, as the game would.
- A station's reservations are Kiln's bookkeeping, not a lock in the game. A job's work time counts game minutes from
  kiln.routines' task events; a time set backwards or forwards (the clock's re-anchor) is not counted.
- Not modelled by the test kit's fake: travel (its table has no travel members, so a plan with `goTo` or `job` windows
  throws `KilnUnavailableException` there).
- No bed assignment: assign a bed with `Survivors.AssignBed` (package 18).
- 64 windows per plan, 256 queued changes, 16 task events per villager and step.
- Villagers decide only near a player (about 150 m); a routine changes nothing while the game pauses a villager.

## Testing

**Test kit.** `KilnHarness.Routines` is a fake `kiln.routines` on which Kiln.Blocks' own `Routines` code and both
events run offline: one owner per villager, changes queued and committed at the start of the next step, 256 and then
`QueueFull`, revisions, the refusals, teardown at the harness's end. Nothing chooses by itself; the test plays the game:

| Member | Plays |
|---|---|
| `SetClock(hour, minute = 0)` | the game time the decisions read |
| `Decide(npcId)` | the villager reaching a decision; returns the task its routine took (`"idle"`, `"sleep"`, ...) or null when the game chose |
| `Finish(npcId, ok, reason = null)` | the game ending the current task, done or failed |
| `SetSleepAllowed(npcId, allowed)` | the game's own sleep check: a `SleepTask` is refused while it is false |
| `Queued` | how many changes wait for the next step |

Not modelled offline: the game's worker, chooser, walk, seat and bed; manual suspension by `Villager.GoTo` and the
others; restoring assignments after a restart ([../modding/unit-tests.md](../modding/unit-tests.md)).

**Travel tests.** Native coverage lives in `native/services/routines/tests/routines_test.cpp`. Managed coverage
lives in `managed/tests/Kiln.Blocks.Tests/RoutineTravelTests.cs`. The driver’s rejection cases run offline in
`mods/tests/routines-travel-test/test_lab_driver.py`. Real travel and replay still require the dedicated lab.

Use `mods/tests/routines-travel-test` on a new disposable lab with the lab save and bot support. Its bot keeps
the two spawned villagers active without forcing decisions. The mod checks server positions and teleport counters,
a moving and missing target, a manual order and resume, a point in midair within tolerance, a point above the height limit,
and a deliberate teleport onto the destination that must fail even on retry. It checks two workers at distinct
spots simultaneously. The test mod needs `Items`, exact stack costs and world saves. It spawns a disposable
chest, refunds a failed job’s debit, checks a repeat refund is refused and leaves a second job pending after
one debit. The settlement must name the mod. The probe requests a world save after removing the assignment.
The next process must load the same world with an exact or staged sidecar at least as recent as that save.
It must replay that job once, recover the
first process’s exact ticket and step, and leave a fresh three-item stack and the saved mutation count unchanged.
The measured walks, refund, owner, stack counts and receipt identity are checked in the two transcripts.

The coordinator runs the same `lab_driver.py` through `tools/run exec` with `--need lab-local` after each
approved `labstart`, with `--phase 1` or `--phase 2`,
`--lab-dir` set to that lab and `--out` set to the same fresh evidence directory. Before each start create the
corresponding empty marker there, `boot1.request` or `boot2.request`. After the first checkpoint, cleanly stop only
that server. Capture both output streams of the lab stop command in `stop1.log` in the evidence directory.
Confirm a normal exit, then copy `kiln/logs/kiln.log` to `boot1.log` and `kiln/state/exit-code.txt` to
`stop1.txt` there before creating the second marker and restarting on the same save.
Only `PASS both boots` from phase two is a passing verdict.
The driver reads logs and writes evidence. It never controls a server.

**Lab test.** `mods/tests/routines-test` runs on a dedicated test server in two boots of one world: run 1 assigns,
decides, keeps a villager awake at 23:30 without the game's check running, checks the sleep check runs once in a
decision, suspends with `Stay` and resumes; the lab script restarts the server; run 2 finds the assignments again at
their revisions (and the suspension kept) and removes them. The lab has no player, so a lab-only hook in the test mod
asks for each decision (never product code). Lines `routines-test: PASS ...`, `RUN<n> DONE pass=<p> fail=<f>`.

**Guided check.** `16g-cc16g` in the client pass: real villagers in a base, the sample's day plan through the windows
and midnight, keep-awake, manual commands and resume, distance, and a restart, with a game without Kiln joined. Until the
owner has played it, routines in a real game are unconfirmed.
