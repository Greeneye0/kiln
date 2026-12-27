# kiln.creature_control: who drives a creature body

Since 0.2.0-dev.28. Native service `kiln.creature_control` v1 (`kiln-creature-control.dll`,
`native/core/abi/services/kiln_creature_control.h`), managed face `Kiln.CreatureControl`.

A creature's body moves by its `ActorInput`. Two things of the game write that input every step: the creature's AI
(while it is on), and the game's steering program, which copies the body's `SteeringAgent` velocity into the input of
every entity that has one, after any other writer (a mod's write is overwritten and the body does not move; a lab
measured 0.00 m for every writer, and 11.24 m in 40 steps once the `SteeringAgent` was gone; docs/re of riding).
So code that wants to drive a body (a pet that follows, a mount, a vehicle, a `Kiln.Blocks` NPC brain) needs the AI
off and the `SteeringAgent` removed first, and both back when it is done.

The broker is the one code that does this. A driver asks it for a **lease**; the broker turns the body's AI off with a
layer of its own, waits until the body's current action has ended, saves the `SteeringAgent` (80 bytes) at a world-job
barrier, removes it through its own world program, checks that it is gone, and only then grants the lease. When the
last lease ends it zeroes the body's movement input for 3 steps, puts the saved `SteeringAgent` back with its range
query id and both velocity vectors zeroed (the game makes a new query within 20 steps), and releases its AI layer.
Pets, mounts and vehicles share the broker's AI and steering transitions.

## A lease's life

| State | Means | Drive? |
|---|---|---|
| Pending | admitted; the body is changing hands | no |
| Active | granted: the transition is verified; `transition_sequence` is new | yes, while `can_drive` says so |
| Preempted | kept while a higher lease holds the body; resumed through verification with a new sequence | no |
| Released | released by its holder, after the body was restored or handed over (terminal) | no |
| Failed | a failure, the body's or the world's end (terminal; `result` and `reason` say which) | no |

- **Admission is not permission.** `acquire_control` / `CreatureControl.Acquire` answer Pending at best.
- **`can_drive(lease, key, transition_sequence)` is the only authority**, checked right before every write; a cached
  answer grants nothing, a notice is history. In C#: `CreatureControl.Inspect(lease)?.CanDrive`.
- **Release revokes at once**: from the call on nothing may drive; the lease reports Released after the restore
  (about 4 steps), Canceled when it was never Active.
- **Bounds** (simulation time): the body's current action must end within 5 s (else Failed, TimedOut, `Quiescence` or
  `BodyNotReady`); a component change must verify within 0.5 s (else Failed, TimedOut, `Transition`; a failed restore is
  `RestoreFailed`). An ended lease stays readable for 10 minutes, or less when a new lease needs its place (see the
  ceilings below); after that its handle answers `ExpiredHandle`, never another lease's state.
- A refused release of the broker's AI layer is retried within the restore bound; it never counts as a successful
  restore. An irreversible Vehicle change followed by cancellation retires the body.
- A body that is not ready for gameplay (no player near it, a dead body) never becomes Active: `BodyNotReady` after 5 s.
  Only Kiln.Pets' base leases wait on while nobody is near, Pending, with the body held ([pets.md](pets.md)).
- **Moving and turning come back** (since 0.2.0-dev.33.36; not yet seen in a real game). The creature's AI writes what
  the body may do (`Actor.currentAbilityMask`) every step, and a strike takes turning away while it lasts. Switching
  the AI off in the middle of a fight left that value standing: the creature took input and did not turn until the AI
  had it again. Once an input lease is Active and no action runs, Kiln gives back `CanMove` and `CanRotate`, each only
  for a creature whose features (`Move`, `Rotate`) allow it. The game's wildlife has another brain, which takes turning
  away while the animal stands: it gets `CanRotate`. A body the broker took no brain from keeps its mask as it is.
  While an action runs (a stun too) the game goes by the action's own mask, and that is left alone.
  An AI that the game itself switches on in the middle of a lease (an animal that turns into an enemy when it is hit)
  writes the mask again; once it is off, the two come back again.

## Bodies and keys
A body is bound before it is leased: `bind_body(owner, entity, baseline_kind, retire_on_fatal = 1)` gives the key
`(world_epoch, body_generation, entity)`. `world_epoch` is the core's server-world session number (a hosting client's
own worlds never change it); `body_generation` is issued at the first binding and never reused. One binding reference
per owner; other owners share the key. Only non-player entities of the engine's counter range `[1024, 0x7fffffff]` of
the running server world bind; a body without `Actor`/`ActorInput` does not; a game creature (`baseline_kind` Enemy 0)
whose `SteeringAgent` is already gone is refused as **ExternalController** (another mod or loader moves it, and Kiln
does not claim a removal it did not make). `ExplicitNoAi` (1) is for bodies defined without AI (vehicles). The managed
face binds Enemy bodies itself and gives the binding back after its last lease on the body ended.

## Roles
`None 0, PetFollow 1, PetCombat 2, Ridden 3, Quarantine 4, Vehicle 5, PetStay 6, EngineGuard 7`. Priority:
Quarantine > Ridden > Vehicle > PetCombat > PetFollow = PetStay = EngineGuard; on a tie the earlier lease wins.

| Role | The body | Rules |
|---|---|---|
| PetFollow, PetStay | input: SteeringAgent removed, the broker's AI-off layer held | the **base group** with EngineGuard: one base lease per body. The same owner's next base role replaces its old one at once (old: Released, result Canceled, reason `Replaced`; no restore in between); another owner's is `Busy` |
| EngineGuard | AI on: the game's own guard drives | base group; AI-on (below) |
| PetCombat | AI on: the game's AI fights | AI-on (below); preempts the base group |
| Ridden | input | one per body; preempts every role below it and keeps them Preempted; they resume after the ride through verification, with a new `transition_sequence` and no second snapshot |
| Vehicle | input, and the body's `DynamicEnemy01BehaviorState` removed for good | a permanent no-AI base: a Vehicle lease that was Active is not released on a live body (`release_control` answers `KILN_ERR_INVALID_ARGUMENT`, RetireRequired); the owner destroys the body and calls `body_retired` |
| Quarantine | the broker's own policy, never requested | see below |

A lease admitted under a higher one starts Preempted. An **AI-on** lease takes the body by zeroing its input for 3
steps and putting the `SteeringAgent` back (when the broker had removed it; the round's one snapshot is kept for a later
input lease), then releasing the broker's AI-off layer; it is Active only when the AI then runs. When another owner
still holds the AI off, it fails `AiInhibited`: the broker never overrides another owner's layer. A body without
enemy AI cannot take an AI-on role (`AiInhibited`).

## Quarantine and retirement
- `quarantine(key, cause)` (any thread, no game call): every lease of the body loses authority at once (`can_drive`
  checks the latch), and the body's root is denied from then on (`root_policy` answers 1, and kiln.combat drops every hit
  of that root, of every kind, before any other policy: no health change, HitEvent, reaction or aggro). A query shows the
  leases Preempted with effective role Quarantine and no winner. Causes 1-4 (a semantic down) win over 5-9 (a voluntary
  teardown); every cause stays in the record. A quarantined body is never restored and never unbound early
  (`release_body` answers `KILN_ERR_INVALID_ARGUMENT`); its leases end `Retired` once it is gone.
- `body_retired(owner, key)`: the owner destroyed the body; it must be gone (`KILN_ERR_INVALID_ARGUMENT` while it
  lives). Its leases end `Retired`, its root stays denied for the world epoch, its rows go.
- A restore that does not verify within 0.5 s is irrecoverable: the body is quarantined and retired at once through
  kiln.spawn (the `retire_on_fatal` consent of `bind_body`); the releasing lease ends `RestoreFailed`, the others
  `Retired`.
- Every binding reserves its deny entry (65,536 per world epoch); a retired or quarantined body keeps it until the world
  ends, an unbound live body gives it back. When the table is full, `bind_body` refuses (`Capacity`).
- The engine's entity counter going down within a world (an identity fault) quarantines every bound body (never
  destroying one: its id may name another entity now) and refuses new bindings until the world ends. The counter is
  read through sigdb's `items/storage.next_id`; without it the check is off.
- **Two-phase withdrawal:** when the broker's world program stops running in a server world, `creature_control` goes off
  (new admissions are refused), every bound body is quarantined at once and retired at the next Pre.
- In plain words: a body under a lease is removed from the world when the broker cannot give it back as it was, and
  when the broker itself has to stop, every body it holds is removed at the next step. A creature with a Kiln.Blocks
  brain is leased ([npc-ai.md](../modding/npc-ai.md#how-a-brain-moves-its-body-since-020-dev28)), so this includes
  brain creatures.

## Native table (v1)
`bind_body`, `acquire_control`, `query_control` (any thread), `can_drive` (any thread), `release_control`, `notices`,
`quarantine` (any thread), `body_retired`, `root_policy` (any thread), `next_request`, `release_body`. The rest run on
the server tick thread (`KILN_ERR_WRONG_THREAD` otherwise). Records: body key 24 bytes, request 48, state 248 (pack 8);
the header documents every field and error code. A request id is unique and increasing per owner: take it from
`next_request` right before `acquire_control`; the same id and request returns the same lease (also a terminal one), the
same id with another request is `RequestConflict`, an id at or below one already admitted is `ExpiredRequest`.
`notices` gives the owner's lease changes in order (1024 per owner; a full queue drops and sets `needs_resync`: query
every lease you hold). Ceilings: 256 bodies, 1024 open leases and a request queue of 1024 per step, refused before
anything is allocated. When 256 bodies are bound or 1024 leases are open, the log says who holds how many (at most once a
minute). When one of Kiln's own services is refused, a second line says for which mods it holds its leases.

The table has 2048 places for open and ended leases together. An ended one is no reason to refuse a new one: when every
place is taken, the oldest ended lease of the owner that has the most of them makes room. So a mod that starts and ends
leases in a loop loses its own old answers, not another mod's, and an open lease is never touched.

The native `drive_ground` table member and managed `CreatureControl.DriveGround` feed a current input lease. Kiln checks
that its ground program has a greater engine registration ID than the broker program and declares a conflicting
write of `ActorInput`. The program validates the owner, winning lease, world, body generation and transition
sequence immediately before the write. Native callers check that the table covers `drive_ground` first; its byte offset
is 96. The ABI command is 80 bytes since 0.2.0-dev.33.28 (`pivot` at 72); the 72 bytes from before are still accepted.

## Drive on the ground

Check `creature_control.ground` for drive and owned mover admission, and
`creature_control.ground.jump` for jump. Ground control requires an ordered server program
and the world lifetime ledger. The ledger distinguishes a replacement body that reuses an ID.
The engine's allocation counter and parent field alone cannot establish that identity.

The [scripted stroll example](../modding/controlled-creatures.md#drive-an-unseated-actor)
shows the unseated actor and lease lifecycle exercised on the research build.

A script or player adapter can drive without attaching anyone. Acquire an input lease and wait for it to be active.
On each server tick while that source has fresh input, inspect the lease and submit a command.

```csharp
var command = new GroundDriveCommand(new Vector2(1, 0), new Vector2(1, 0), GroundGait.Run);
if (CreatureControl.Inspect(lease) is { CanDrive: true } authority)
    CreatureControl.DriveGround(authority, command);
```

Move and Look are on the world's X/Z plane. Move is clamped to unit length. Walk, Run and Sprint use the body's
spawned `creatures.speed.walk`, `speed.run` and `speed.sprint` in metres per second. Since 0.2.0-dev.33.28 a creature with a rider runs
exactly as fast as ordered too; before, the game's push away from its own rider could make it up to 2 m/s slower or faster.
To change one creature's speed while it is in the world, set its
[`TopSpeed`](creatures.md#a-creatures-top-speed-and-its-feet-since-mod-api-0280) (since mod API 0.2.80). Packs edit these defaults
through the [creatures registry](../modding/registries/creatures.md). After a successful pack reload or unload,
new spawns take the resolved values. A body already in the world keeps the speed it spawned with, including
when it takes a new input lease. Zero Look preserves facing input. The most recent accepted command is used once; without a refresh the
next drive update writes neutral movement while the same lease transition still owns input. On preemption, use
a freshly inspected snapshot only after the broker verifies a new transition. Releasing the final temporary
lease restores AI. Walking bodies need normal ground locomotion components. Ground drive declines flying,
dead or inactive actors. Jump is a one-shot request for a grounded body whose components match the game's jump program. The checked
game jump program checks current lease authority again immediately before the jump input write. Any pulse left
unconsumed when the program returns is cleared in the same slice.
`JumpUnavailable` reports a jump request with no qualified path. A rejected command
is never queued. `Queued` acknowledges the submission. The game consumes a drive write on the following step;
measured displacement can take longer as the body accelerates.

When accepting a driver, check `PlayerStates.InputSessionOf(driverEntityId) is { } driverSession`.
Decline if there is no session. Retain that `PlayerInputSession` for later ticks. The adapter below uses
world-facing look to rotate local input and emits a jump edge once per sample. Keep `lastJumpSample` with the
driver session. When input is stale, letting the drive command expire supplies the stop.

```csharp
var input = PlayerStates.InputOf(driverSession);
if (input.Status != PlayerInputStatus.Fresh ||
    CreatureControl.Inspect(lease) is not { CanDrive: true } authority)
    return;
var facing = (input.Fields & PlayerInputFields.Look) != 0
    ? new Vector2(input.Look.X, input.Look.Z) : Vector2.Zero;
if (facing.LengthSquared() > 0.0001f) facing = Vector2.Normalize(facing);
else facing = Vector2.Zero;
var local = (input.Fields & PlayerInputFields.Move) != 0 ? input.Move : Vector2.Zero;
var world = facing * local.Y + new Vector2(facing.Y, -facing.X) * local.X;
var gait = (input.Held & PlayerInputButtons.Sprint) != 0 ? GroundGait.Sprint : GroundGait.Run;
var jump = (input.Pressed & PlayerInputButtons.Jump) != 0 && input.SampleStep > lastJumpSample;
if (jump) lastJumpSample = input.SampleStep;
var command = new GroundDriveCommand(world, facing, gait, jump);
if (CreatureControl.DriveGround(authority, command) == GroundDriveResult.JumpUnavailable)
    CreatureControl.DriveGround(authority, command with { Jump = false });
```

### Turn about the hind legs (since 0.2.0-dev.33.28)

The game turns every body about its feet, the point `CurrentTransform` names. `Pivot` names another point: metres ahead of
them, negative behind (tested within ±16 m; further finite offsets warn once, [limits](../modding/limits.md#known-to-work-and-above-it)). That is the Z of `FlightVelocity.Pivot`. A horse that turns on the spot stands on its hind legs and brings the front around:

```csharp
using System.Numerics;

static GroundDriveResult TurnOnTheSpot(ControlLeaseSnapshot authority, Vector2 facing)
{
    if (!Capabilities.Is("creature_control.ground")) return GroundDriveResult.Unavailable;
    var turn = new GroundDriveCommand(Vector2.Zero, facing, GroundGait.Walk) { Pivot = -0.8f };
    var answer = CreatureControl.DriveGround(authority, turn);
    return answer == GroundDriveResult.PivotUnavailable
        ? CreatureControl.DriveGround(authority, turn with { Pivot = 0 })
        : answer;
}
```

Send it with every command of the turn; a command without a pivot turns the body about its feet again. Kiln moves the
body right after the game turned it, before the game looks for walls, so a wall stops this move like any other. The move
isn't walking: the creature's animations and the other players see a body that stands. How fast the body turns stays the
game's (`Look` says where to). It works while the body walks, too.

The body's place does change: the feet go around the pivot. A mod that works out a speed from two places of the body
sees that move. `PivotUnavailable` means that nothing was queued, because this build or this world has no such stage; the
example then turns about the feet.

## Own a no-AI ground mover

`CreatureControl.SpawnGroundMover(template, displayName, position)` creates a transient body from a mod's template
GUID. Check the result's `Ok` and take the exclusive handle from `Mover`. The caller supplies a loaded, suitable position. A compatible
body has the usual actor, movement input, movement collider and ground locomotion. Wait for
`CreatureControl.WaitActive(mover.Lease)` before submitting commands. Kiln verifies removal of AI behaviour and
steering before that lease becomes active. A driver provides a fresh command each step. When commands stop, the body
receives neutral movement.

Call `mover.Retire()` to revoke the lease and schedule destruction at the next safe step. The world, body generation
and mod owner all have to match. A successful call acknowledges the request. The broker checks the incarnation again
before destruction and retries failed retirement with the mover parked. Failed admission after identity is established,
returning AI or steering, loss of ground components and owner unload also trigger retirement. If the broker cannot prove
which incarnation spawned, cleanup stays with the world. The game does not save the transient body. Temporary leases
from `Acquire` continue to restore the creature's steering and AI when released.

Native callers check the table size before `spawn_mover` (offset 104) and `retire_mover` (112). The spawn command
is 56 bytes. Existing `bind_body` cannot claim a mover created through this path.

## Scripted flight

Since 0.2.0-dev.33.20, scripted flight and default movement profiles no longer require a flight lab.
Check `creature_control.flight` on the dedicated server or the host, including in solo play. Kiln checks
that it can track each creature's lifetime before every server step. Since 0.2.0-dev.33.21,
[ground seats](ride-seats.md) carry players by default, and since 0.2.0-dev.33.28 they can fly:
[players on creatures](ride-seats.md#flying-on-a-creature-since-020-dev3328) use `RideSeats`, which drives the lease of the ride.
Since 0.2.0-dev.33.28 [controlled landing](#controlled-landing) is available too.

`TakeOff`, `DriveFlightVelocity`, `ReadFlight`, `CheckLanding`, `Land`, `CancelLanding`, their types and
`FlightPhaseChangedEvent` are new in 0.2.0-dev.33.28 (mod API 0.2.74) and experimental
([KILNX038](../modding/analyzers.md#kilnx038)): they can still change.

Scripted flight requires an active `PetFollow` lease, or the lease of a ride, on a body with the native `Flying` template
and runtime flight state. A creature of a mod gets that data from its animation's
[flight roles](../modding/npc-blocks.md#flying-creatures), a ground creature too (since 0.2.0-dev.33.28). Start the controller with `CreatureControl.StartFlight(authority, profile)`. Use the same current
snapshot with `DriveFlight(authority, move, look)` and `InspectFlight(authority)` while the transition stays active.

```csharp
var profile = new FlightProfile(6, 4, 20, 14); // m/s horizontal, m/s vertical, m/s² and metres of clearance
var start = CreatureControl.StartFlight(authority, profile);
if (start.Result != FlightResult.Accepted) return;

// On later ticks, after the controller has confirmed neutral input and velocity
if (CreatureControl.InspectFlight(authority) is { Result: FlightResult.Accepted, Phase: FlightPhase.Airborne })
    CreatureControl.DriveFlight(authority, Vector3.UnitX, Vector3.UnitX);
```

Since 0.2.0-dev.33.28 `TakeOff(authority, FlightTakeOff)` picks how to go up. `TakeOffStyle.Lift` is the takeoff described next.
`TakeOffStyle.Running` puts a body that is walking, running or in a jump straight into flight with the speed it has, with
no engine clip and no waiting for an action; velocity orders count from that step on. If it doesn't get into the air within
ten steps, it is `Grounded` again. Both also start [out of deep water](ride-seats.md#out-of-deep-water), which `StartFlight` doesn't. `TakeOff(authority)` without options is a lift into hover flight with the creature's own
limits. A second flight from the ground may use another mode.

**The creature's own limits**, for a `TakeOff` or `StartFlight` without a profile, are its run speed (the climb that speed,
4 m/s at most) and its flying acceleration times the movement profile's multiplier. The run speed is the creature's own:
since 0.2.0-dev.33.35 a change made with `SpeedFactor` ([creatures](creatures.md)) does not count, so a creature a mod
holds, slows or speeds up takes off with its usual limits and keeps them when the change ends in the air. For a faster or
slower flight pass `FlightTakeOff.Profile`, or the profile argument of `StartFlight`. The same helps a creature whose run
speed reads below 0.5 m/s all the same (its own is that low, or something else holds it), which answers `UnsupportedBody`.

**A lease of yours that is still Pending**, because nobody is near the creature for example, gets one answer from every
flight call of 0.2.0-dev.33.28: `NotReady` (`Pending` from `CheckLanding` and `Land`), and from `ReadFlight` with `Step` 0. Ask again
with its Active snapshot. `StartFlight`, `DriveFlight`, `InspectFlight` and `LandFlight` say `NoAuthority` there, as before.

A grounded body can request native takeoff after its current action finishes. Kiln leaves root motion in charge
and refuses steering until the engine reaches the airborne phase and writes through the checked neutral store.
The engine can use a takeoff accepted during the lease even if the lease ends after emission. A takeoff that
does not reach the airborne phase times out after ten simulation seconds. When authority changes, the old
transition can no longer write its input or velocity. A resumed lease has a new transition sequence.
Inspect the lease again and start a fresh flight. An active transition keeps its chosen profile.

Drive input is world space. The X/Z length is clamped to one, Y is clamped to −1 through +1, and zero look
preserves facing. Input expires after the next server step. The hover controller then brakes toward zero.
A loaded terrain or building surface below the flyer determines the ceiling for commanded ascent. If the
surface cannot be read, the controller holds a neutral target. With `CeilingMetres` at `float.PositiveInfinity` it needs no
surface and flies on (since 0.2.0-dev.33.28). Kiln keeps a flyer away from neither ground nor walls, in any mode. The first flight step and any interruption
must confirm a velocity-store write under neutral input before nonzero drive input resumes. Actual motion remains in the
engine, and the creature's own animation uses `ActorInput`. If lifetime tracking, the ordered input program or the terrain
query becomes unavailable, Kiln discards the flight state. Start a new flight after recovery. Release the lease
when finished. If Kiln cannot verify the body during release, it waits until it can confirm the same creature
before restoring steering and AI. Missing or invalid measured velocity and loss of the body's flight state end
control; a creature that is knocked out of the air is `Falling` (see below) until it gets up again. A disabled velocity
subscription takes both flight modes offline.

Availability is reported by `creature_control.flight`. A verified server world, ordered flight input program,
matching layout and both native velocity stores are required. The native table appends `start_flight`,
`drive_flight` and `inspect_flight` at byte offsets 120, 128 and 136, and since 0.2.0-dev.33.28 `take_off`, `drive_flight_velocity`,
`read_flight`, `check_landing`, `land` and `cancel_landing` at 152, 160, 168, 176, 184 and 192. Check the table size
before using them.

### Flight velocities and readings

Since 0.2.0-dev.33.28, `DriveFlightVelocity(authority, new FlightVelocity(metresPerSecond, look))` moves a flying body at a velocity in
metres per second in the world, for one server step. Kiln passes it on as it is: no smoothing, no gravity, and no limit
of speed, sink or height, so a mod can write its own flight model. It takes the place of the velocity the engine has worked
out, after the engine's own acceleration, so the creature has the whole new speed at once. An order given in one server step
acts in the next. For a soft start or stop, change your orders little by little.
[`ai.flight.acceleration`](../modding/npc-blocks.md#flying-creatures) (40 m/s² by default) counts for Kiln's hover and
momentum, not for these orders. They work in every flight mode, and need no known ground below. Zero `look` keeps the
facing. The last order of a step wins, whether it came through this call or `DriveFlight`.
Without a new order the flight mode takes over from the velocity the body has: hover brakes, momentum coasts.
It is `Accepted` while the creature takes off, and `NotReady` while a `Settle` landing owns the body (`CancelLanding`
gives it back). A body that hits something keeps its order and slides along it or stays there: see
[`FlightReading.Contact`](#what-a-flying-creature-collides-with). `CommandedVelocity` is what Kiln gave the engine: your order as it came, but for the
part that is cut at the side of the world. The game deletes a creature that leaves the world sideways, so Kiln stops a flying body
1 m before the side of the world, in every flight mode; at the top it stops nothing.

**Don't steer to a place from where the creature is now.** An order given as (place − position) / step acts in the next
step, when the order before it has already moved the creature: the same distance is made up twice, and the creature swings
around the place for good. Name the place instead (since 0.2.0-dev.33.31):
`new FlightVelocity(default, look) { Place = spot, MaxMetresPerSecond = 6 }`. Kiln works the velocity out in the step that
moves the body, from where the body is then; order the same place step after step and the creature stands on it, however
long the steps are.

- The place is for the creature's feet, or for `Pivot` when the order has one, so a creature can roll over a spot.
  `MetresPerSecond` must be zero with a place.
- **Always give `MaxMetresPerSecond`,** the greatest speed on the way. Without it the creature is at the place after the one
  step, however far that is: a place 50 m away is 3,000 m/s. Your place can be old without your doing, after a pause of the
  server or while the creature wasn't loaded, and a flight that ends in that very step (the creature dies, its lease ends,
  a landing with `LandingStyle.Drop`) leaves the body that speed.
- Kiln flies straight at the place and stops there. Smoothing, braking and a curved way are yours: move the place.
  What stands in the way stops the creature as with any velocity, however fast it is.
- An order with a place holds for one step, as every flight order does. `FlightReading.Place` and `MaxMetresPerSecond`
  say what the newest order named, `CommandedVelocity` the velocity Kiln worked out from it. Without a next order the
  flight mode goes on from the velocity the creature had before that step, or from the step's own if that was slower: a
  leap to a place isn't a speed it keeps.
- An order given while the creature takes off waits, and is worked out in the first step in the air from where it is then.
- At its place the creature is shown hovering, and it goes over to its flight clip once it moves at 0.2 m/s or more.

**A place that moves,** next to a player or another creature. You read where the target was at the end of the last step, and
your order acts in the next one, so a creature sent to that place is two steps behind: 27 cm at 8 m/s and 60 steps a second.
Name where the target will be then: its position + its velocity × two steps. For a target that Kiln flies as well it is
exact: its `PositionAhead` + the velocity you order it next × `SecondsAhead`.

**Very slow velocities.** The game leaves a body where it is in a step that would move it by 0.5 mm or less on every axis.
So a velocity under 3 cm/s at 60 steps a second (1 cm/s at 20) moves nothing, however long you order it. For a slow drift
move a `Place`: what is missing adds up until the game takes it.

**Where it will be.** For a flight model of your own, `FlightReading.PositionAhead` says where the creature's feet will be
once this step has moved them (since 0.2.0-dev.33.31), `AttitudeAhead` which rotation it gets and `SecondsAhead` how many
seconds were counted. Start from those, not from the position now: an order you give in this step starts there. They are
what Kiln knows, the last order and this step's length (the next step's may differ). The ground, a wall and a clip that
moves the body by its root aren't counted, nor the game's own turning towards `look`. `SecondsAhead` is 0 where the server
doesn't move the body, or has moved it already in this step: the creature will be where it is. They are null where Kiln
isn't steering the creature in the air: on the ground, in the engine's take-off, in a fall and once a landing hands the
body back to the game.

`ReadFlight(authority)` answers with everything about the flight and costs no query, because Kiln refreshes the readings
itself: the phase, the measured and the commanded velocity, the height over the ground and what is below (`Unknown`,
`Ground`, or `None` within 250 m), the mode and limits in force, whether it could land right below and why not, and
whether it could take off here. An empty or refused answer never says yes. A creature that flies again after its flight is
over reads `Airborne` with `NotStarted`; the next `TakeOff` takes it over.

**Is the server still moving it?** Read the phase: since 1.0 it is `FlightPhase.Suspended`, with both velocities zero,
while the server holds the creature in place because the ground around it isn't loaded. The flight is still yours and
goes on by itself ([when that happens](#what-a-flying-creature-collides-with)).

`Height` is measured to terrain and to what players have built. The game's own props aren't seen: over a wooden bridge of the
game it is the height above the ground below the bridge. It is straight down from the body's feet, as they are at the start of
the step you read it in. `Below` is `Unknown` and `Height` null in a step whose shared
[ray budget](queries.md#the-budget) is used up.

**Pulling out of a dive.** An order acts in the step after yours, so the body first goes one more step at
`CommandedVelocity`, to `PositionAhead`. Plan with that: at 45 m/s straight down it is 0.75 m at 60 steps a second, and up to
2.25 m in a slow step, because the game moves a body by at most 0.05 seconds in one. `Height` doesn't see a slope ahead of the body: cast a ray
along the way for that ([`Queries`](queries.md)).

**A hit doesn't stop the flight.** While a mod flies a creature its AI is off, and the AI plays the hit, stun and parry
looks, so the creature shows none. For a look of your own, listen to `EntityHurtEvent` and swap the states for a moment with
`ActorAnimations.SetLocomotionStates`. A flying creature of the game whose data lets a hit take it down still falls; one that
got its flight from Kiln doesn't, unless its block sets `fallsWhenHit`. A clip that moves the body by its root can take over
while it moves it, and the orders count again after it.

#### Walking: an order that stays on the ground

Since mod API 0.2.80, `new FlightVelocity(metresPerSecond, look) { StayOnGround = true }` walks a flying creature: a big flyer
can cross a meadow without ever rising or landing. It goes over the ground at the order's X and Z (with a `Place`, to
that place over X and Z), and Kiln takes the height from the ground, so that the feet ride 10 cm above the terrain and
what players have built. The Y of either counts for nothing.

- **To the game it flies.** The flight's clips play unless your mod plays its own, `Creatures.FootingOf` says `InAir`,
  and `Look`, `Attitude` and `Pivot` work as in any flight order. It holds for one step, like every flight order.
- **Get it into flight first;** `TakeOffStyle.Running` does that on the run. Ordered from higher up, it comes down on
  its way, no faster than its climb speed or the ordered speed, whichever is more.
- **It stops where walking would end.** It looks ahead at the front of its body and about a metre further:

| `FlightReading.Walk` | What it means |
|---|---|
| `OnGround` | it follows the ground, going or standing |
| `ComingDown` | still above the ground, on its way down. Over water too deep to walk in it goes on at its height |
| `Ledge` | stopped: the ground falls away by more than the body steps down, or than a slope it can stand on |
| `TooSteep` | stopped: a wall, or a slope too steep to stand on (45 degrees at most) |
| `Water` | stopped: water deeper than a third of its height, at least half a metre. Already in water that deep, it may walk out |
| `Unknown` | stands: the ground can't be read (not loaded, or the server's [ray budget](queries.md#the-budget) is used up) |
| `None` | no such order was carried out in this step |

```csharp
using System.Numerics;

private float _heading;   // radians

// Once every server step, for a creature in flight: it walks on, and turns where it can't go.
private void Walk(ControlLeaseSnapshot now)
{
    if (!Capabilities.Is("creature_control.flight")) return;
    var walk = CreatureControl.ReadFlight(now).Walk;   // what became of the order of the step before
    if (walk is FlightWalk.Ledge or FlightWalk.TooSteep or FlightWalk.Water) _heading += 0.1f;
    var ahead = new Vector3(MathF.Sin(_heading), 0, MathF.Cos(_heading));
    _ = CreatureControl.DriveFlightVelocity(now, new FlightVelocity(ahead * 5, ahead) { StayOnGround = true });
}
```

- A step it takes is what the game lets the body step up, at least half a metre. On a slope a wide body rides as high as
  the ground under its front needs, and stands at that height too.
- Only terrain and buildings are looked for. A prop, a door or a creature in the way is met by the body's collision, as
  in flight. A ceiling less than about a metre and a half above the ground reads as a wall.
- A flight uses one voxel ray a step, and up to three more while it walks. All mods share the server's budget (64 a step
  by default), so with many walking at once some stand and read `Unknown` until there are rays for them again.
- During a landing at a run the order gives only the way over the ground; the landing sinks it.
- A server from before mod API 0.2.80 answers `FlightResult.Unavailable` and carries nothing out.

Not yet seen in a running game: how the flight clips look on a walking creature, and how the body takes a step in the
ground.

#### Tilting the body

`FlightVelocity.Attitude` is the body's whole rotation in the world. It counts as long as the order it came with. Null flies
upright, facing `Look`. `FlightReading.Attitude` is the rotation the body has, or null when it wasn't read.

- With a rider it was measured as safe up to **80 degrees**, for a roll to the side and for the nose down: speed, height, the
  seat and a touchdown at a run all hold. Kiln sets no limit; more than that hasn't been measured yet.
- **The body turns about its feet,** the point `CurrentTransform` names, unless the order names another one in
  `FlightVelocity.Pivot`: metres from the feet, X to the creature's right, Y up, Z ahead. That point then flies at
  `MetresPerSecond`, and the feet swing round it. Name the middle of the body for a roll or a loop on the spot; about the feet,
  all of an upside-down body is below them, and the rider by the height of the seat and their own.
  - Kiln adds the feet's way to the velocity of the same step in which the body turns, so nothing comes a step late. Don't
    add a way of your own to the velocity as well.
  - `FlightReading.Velocity`, `CommandedVelocity` and the velocities of a `Contact` are the point's: the swing isn't in them.
    `FlightReading.Pivot` is the point of the newest order. `Height` still counts from the feet.
  - A point counts only together with an attitude. A body that Kiln levels by itself turns about its feet again, so give the
    attitudes back to level too.
- **The collider a creature has on foot doesn't turn.** Wing tips, and a rider who hangs out to the side, can dip into the
  ground or a wall. A [body of the flight's own](#what-a-flying-creature-collides-with) turns with the creature.
- **The rider swings out** by the height of the seat: 2.6 m up and 80 degrees of roll puts them about 2.6 m to the side. With a
  `Pivot` it is their distance from that point.
- **Kiln levels the body again by itself,** by at most 90 degrees a second, in the air and on the ground: when an order comes
  without an attitude, from the touchdown on, and also after the lease, the ride or the mod has ended. For another speed, give
  your own `Attitude` in each step until the body is level; from the touchdown on Kiln's speed always counts. It starts 0.1 s
  (at least one whole step) after the last order that counted, so a step whose order is lost, such as the one in which a
  ride hands the body back to your own lease, doesn't move the body (since 0.2.0-dev.33.36; before, it levelled at once and
  took a rider seated away from the feet with it, into the ground at worst). It goes back the
  shorter way: a roll whose orders stop before half of it is over is taken back, not finished. Order it to the end.
- A tilt needs a body in the air. On a game version where Kiln can't write it the order still counts and the body flies
  level.
- **With a rider, put the lean into `Attitude`, not into the clips.** The rider's place is fixed to the body and doesn't
  follow a clip that leans. Keep the joint `root` still in every flight clip: one that moves it can take the body over.

What a player sees of it in a real game client hasn't been checked yet.

#### What a flying creature collides with

Without anything else it is the shape the creature has on foot: small, upright, over the feet, from the step height up to
`MovementColliderConfig.height`. Everything outside of it goes through rock and walls, a rider too.

`FlightTakeOff.Body` gives the flight a body of its own: one capsule between two points in metres from the creature's feet (X
to its right, Y up, Z ahead). It turns with the creature, pitch and roll included, about the same point (the feet, or the
`Pivot` of the order), counts only while the engine flies it, and at the touch-down the usual shape is back.

For a rider, half a metre thick all around and from 1 to 3 m up, that is
`Body = new FlightBody(new Vector3(0, 1.5f, 0.1f), new Vector3(0, 2.5f, 0.1f), 0.5f)`; the
[example with a ride](ride-seats.md#flying-on-a-creature-since-020-dev3328) also reads the hits.

- The game sweeps the whole way of a step and stops the body at the surface, however fast it is. It cuts off the part of the
  speed that goes into the surface and leaves the rest, so a body slides along a wall, and over a meadow at its full
  speed over the ground.
- A creature that takes off under a roof lower than its body starts inside it. The game pushes it out over the next steps.
- Kiln's landing checks look at the size the creature has on foot.
- `FlightReading.Body` says which body counts. It is null when the take-off named none, or when this game version can't take one
  (`creature_control.flight.body`); then the creature flies with its usual shape.

`FlightReading.Contact` is the last thing the creature hit since the take-off: the step, the kind (`Terrain`, `Building`,
`Prop`, `Creature`, `Player` or `Unknown`), which way the surface faces, the velocity before and after, and `ImpactSpeed`, how
fast it went into the surface. The ground under the feet counts too, so a dive into a meadow is a contact. Kiln only tells: no
damage, no stop, no bounce. A few things to know:

- It is a step old: you read in one step what happened in the one before.
- While the creature keeps pushing against a wall there is a new contact in every step. A graze along a wall that costs less
  than a tenth of the step's way is none, because the game doesn't report it.
- A prop or creature **under the feet** mostly reads `Unknown`: the game names it only sometimes.
- Kiln watches from the first `ReadFlight` of a flight on. A ride is read from its start.

Neither has been seen in a running game yet.

`FlightPhaseChangedEvent` is posted on the server at the start of the step in which Kiln saw a phase change, for every
lease taken through `CreatureControl` or a ride: the lease, the body, the phase before and after, and why a landing was
broken off. It is watch-only. `Falling` is a new phase: the creature is off the ground without flying (knocked out of
the air, or a touchdown over an edge) and ends up `Grounded` or `Airborne`. Only `ReadFlight`, rides and the event report
it; `InspectFlight` keeps saying `LostAuthority` there.
A creature that swims or dives is `Grounded` too, also when it slides into the water after a landing at a run: it doesn't
have to stand there first, and your ground orders count again at once.

**A creature that isn't ready for gameplay keeps its flight.** The game takes that word back (and marks its movement
collider not ready for the world) while the terrain or the scene around the creature isn't loaded horizontally around any
player — the server loads and unloads 256 m world cells based on their four corners (a cell unloads once all four
corners are over 258 m from every player, so suspension starts between about 258 m and about 620 m horizontally depending
on where the creature stands in its cell; height alone does not unload it). The server holds
the creature in place then. The flight stays in force: `ReadFlight` reports `FlightPhase.Suspended`,
`FlightResult.NotReady` and zero `Velocity` / `CommandedVelocity` (and `FlightPhaseChangedEvent` fires
`Airborne` → `Suspended`), while `DriveFlightVelocity` still returns `FlightResult.Accepted` (accepting each step's
order so 0.2.0-dev.33.28–33.31 callers do not drop their flight and resume at their commanded velocity on the first ready
step) and `InspectFlight` keeps reporting the underlying phase. A mod made for mod API 0.2.79 or earlier can't know
`Suspended`: `ReadFlight` and its rides go on telling it `Airborne` or `Landing` there, with `NotReady`; only the event says
`Suspended` to every mod. It goes on by itself once the server moves the body again. After
30 seconds it is over (`LostAuthority`). A dead or removed creature ends its flight at once.

**kiln.log says why a flight ended by itself.** One line when it turns to `LostAuthority`, `TimedOut` or `Falling`, or waits and
goes on, with the reason, the speed, the height and the place.

#### Flying without a rider

Every flight call takes a lease of the mod's own, so a creature without a rider flies, turns, hits and lands with the same
calls as a ridden one. Only `RideSeats` needs a ride. Which lease to ask for depends on whose creature it is:

- **A creature of the game or of your mod**, a wild one too: `ControlRole.PetFollow`. Its AI is off while you hold it and comes
  back when you release it.
- **A pet of `Kiln.Pets`**: `ControlRole.Ridden`. The pet's own `PetFollow` lease belongs to `Kiln.Pets`, and a second one is
  refused as `Busy`; `Ridden` stands above it, with a rider or without. The pet's lease waits meanwhile: `Kiln.Pets` neither
  walks the pet nor puts it next to its owner, however far it flies. After your release it goes on following. It needs
  `creature_control.flight.ridden` as well.

What to know before the first flight:

- **The lease may be refused.** Somebody rides the pet, or another mod holds the creature: `Acquire` answers `Ok = false` with a
  reason that starts with `Busy`. There is nothing to give back then. Ask again a little later.
- **Land first, wait until it stands, then release.** Neither Kiln nor `Kiln.Pets` lands a creature that is given back in the air.
  The landing is over when `ReadFlight` says `Grounded`, not when `Land` says Ok.
- **Somebody wants to get on.** A pet you hold can't be mounted: a seat needs the same `Ridden` lease, so `RideSeats.Board` is
  refused with `RideReason.AuthorityLost`. Bring the pet down, release, then board; that may be the same step. A creature you
  hold with `PetFollow` can be mounted, and the ride takes it from you: your lease can't drive any more (`CanDrive` is false).
- The game runs a creature only while a player is near it. A lease on one that sleeps stays `Pending`, and a creature you fly
  away from everybody can stop where it is until somebody comes.

This is the whole way of a winged pet that flies beside its owner and comes down when they do. Kiln has no mode of its own for
it: when it takes off, how fast it is and how high it flies are yours to choose. `FlyTo` alone, with `stay` false, brings a
creature to a place, for one that comes when it is called.

```csharp
using System.Numerics;

private const float Above = 8, Fastest = 14;   // metres over the place, m/s
private Task<ControlLeaseId?>? _held;          // asked for or held
private int _pause;                            // steps until it asks again

// Once every server step. wantsOn: the owner asked for the saddle. Board them when this says true.
private bool Accompany(PetSnapshot pet, WorldPosition owner, bool ownerFlies, bool wantsOn)
{
    if (_pause > 0) _pause--;
    if (_held is null)
    {
        if (!ownerFlies || wantsOn || _pause > 0) return wantsOn;
        _held = Take(pet.Body, pet: true);
    }
    if (!_held.IsCompleted) return false;
    if (_held.Result is not { } lease) _pause = 60;      // refused: somebody rides it. Again in a while
    else if (FlyTo(lease, pet.Body, new WorldPosition(owner.X + 4, owner.Y, owner.Z), stay: ownerFlies && !wantsOn)) return false;
    _held = null;                                        // down and given back: Kiln.Pets walks it again
    return wantsOn;
}

// Asks for the creature. Null: somebody rides it, or it isn't yours to take.
private static async Task<ControlLeaseId?> Take(EntityRef creature, bool pet)
{
    if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control")) return null;
    if (!Capabilities.Is("creature_control.flight") || !Capabilities.Is("creature_control.flight.landing")) return null;
    if (pet && !Capabilities.Is("creature_control.flight.ridden")) return null;
    var asked = CreatureControl.Acquire(creature, pet ? ControlRole.Ridden : ControlRole.PetFollow, CreatureControl.NewRequestId());
    if (!asked.Ok) return null;
    if ((await CreatureControl.WaitActive(asked.Lease, 5)).Ok) return asked.Lease;
    _ = CreatureControl.Release(asked.Lease);
    return null;
}

// Once every server step until it says false: up, over to the place, down on it, and given back.
private static bool FlyTo(ControlLeaseId lease, EntityRef creature, WorldPosition place, bool stay)
{
    if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control.flight")) return false;
    if (!Capabilities.Is("creature_control.flight.landing")) return false;
    if (CreatureControl.Inspect(lease) is not { CanDrive: true } now || World.Position(creature.Id) is not { } at)
    {
        _ = CreatureControl.Release(lease);   // it is gone, or somebody got on a creature of your own
        return false;
    }
    var way = new Vector3((float)(place.X - at.X), 0, (float)(place.Z - at.Z));
    var there = way.Length() < 3;
    var flight = CreatureControl.ReadFlight(now);
    if (flight.Phase == FlightPhase.LostAuthority || (flight.Phase == FlightPhase.Grounded && there && !stay))
    {
        _ = CreatureControl.Release(lease);   // it stands: now it may go. Or its flight is lost for good
        return false;
    }
    if (flight.Phase == FlightPhase.Grounded || flight.Result == FlightResult.NotStarted)
    {
        if (flight.TakeOff != FlightResult.Accepted) return true;   // not yet
        _ = CreatureControl.TakeOff(now, new FlightTakeOff { Style = TakeOffStyle.Running });
    }
    if (flight.Phase == FlightPhase.Landing) return true;           // it comes down by itself
    if (there && !stay && CreatureControl.Land(now).Ok) return true;
    // Straight there, slower the nearer it is. Where it can't land it waits above: give it another place.
    var up = Math.Clamp((float)(place.Y + Above - at.Y), -4, 6);
    var level = there ? Vector3.Zero : Vector3.Normalize(way) * MathF.Min(Fastest, way.Length());
    _ = CreatureControl.DriveFlightVelocity(now, new FlightVelocity(level + Vector3.UnitY * up, level));
    return true;
}
```

The way isn't checked for you: `FlightReading.Contact` says when the creature hit something, and a ray along the way sees it
earlier. The calls and both leases are tested against Kiln's own model of the game; the example compiles, and nobody has
seen it in a running game yet.

### Movement profiles

`StartFlight(authority)` selects `kiln:hover` and `StartMomentumFlight(authority)` selects `kiln:momentum` in the
[declared registry](../modding/registries/declared.md) `kiln:movementProfiles`. Both use a compatible creature's own run
speed and native flight acceleration. They sample the registry when a new flight transition starts. Since 1.0 the run
speed is the creature's template's: a slowed or hurried body, by a `TopSpeed`, a `SpeedFactor` or a mod's own write,
takes off with the same limits as any other of its kind.

```json
{
  "registry": {
    "alter": [
      { "registry": "kiln:movementProfiles", "select": { "id": "kiln:hover" },
        "field": "accelerationMultiplier", "op": 0.5 },
      { "registry": "kiln:movementProfiles", "select": { "id": "kiln:momentum" },
        "field": "turnRate", "op": 45 }
    ]
  }
}
```

| Field | Tested range and default | Mode |
|---|---|---|
| `accelerationMultiplier` | 0.1–4, default 1. Scales acceleration within 0.5–60 m/s². | Hover and momentum |
| `deceleration` | 0.1–60 m/s², default 4 | Momentum |
| `turnRate` | 5–720 degrees/s, default 90 | Momentum |

Any positive finite number is accepted in `kiln:movementProfiles`; values outside the tested ranges warn once, as do
`WaitActive` outside 0.01–10 s, `FlightBody` outside ±16 m or radius 0.05–8 m, and `Pivot` beyond ±16 m
([limits](../modding/limits.md#known-to-work-and-above-it)). A flight that takes its limits from the registry is held to 60 m/s horizontal speed, 4 m/s vertical speed and 24 m of
ascent clearance (warning once when a creature's speed or scaled acceleration hits the fallback clamp). A caller's own `FlightProfile` and `FlightMomentum` take any finite value above zero, and
`CeilingMetres` also `float.PositiveInfinity` for none (since 0.2.0-dev.33.28). Normal pack precedence applies.
A later absolute edit wins and an invalid field edit is refused with its entry and field. If the edited pack cannot be
parsed, the pack loader keeps its last readable version. Removing an override exposes the next valid layer for future
starts. An active flight keeps its profile. A caller's explicit limits take precedence.

### Momentum

Use `StartMomentumFlight(authority, profile, momentum)` to supply limits directly for a new momentum transition. Both controllers use
the same movement command and speed ceilings. Momentum starts from the body's measured velocity, accelerates
toward the requested speed, and limits horizontal turning in degrees per second. Releasing the input coasts at the
specified deceleration in m/s². A creature in the air keeps its controller: starting the other mode then returns
`NotReady`, while a start from the ground may name it (since 0.2.0-dev.33.28). During a landing a take-off breaks it off, whatever mode it
names, and the flight goes on in its own mode. A controlled landing uses its own
slower approach in either flight mode.

### Controlled landing

Check `creature_control.flight.landing`. Since 0.2.0-dev.33.28 it is available on the builds Kiln supports: known shapes, terrain
and buildings are checked for clearance, but a shape the game hasn't registered yet isn't seen.

`CheckLanding(authority)` and `CheckLanding(authority, landing)` say whether a landing right below, or at a given place
(at most 3 m aside and 32 m down), would be accepted, and why not. `Land(authority)` and `Land(authority, landing)` start
one. Both answer a
`LandingCheck`: `Ok` only when `Refusal` is `None`, a `Reason` in words for a log, the surface found, `WaterChecked` and
the step of the answer, at most half a second old. A place that was never looked at answers `Pending`; ask again a few
steps later. For a flight started with `StartFlight` the first answer is always `Pending`, because Kiln looks from the first
`CheckLanding`, `Land` or `ReadFlight` on. `CancelLanding(authority)` breaks a landing off, and the creature flies on.

| Refusal | Meaning |
|---|---|
| `Pending` | not looked yet, or the lease still waits |
| `NotFlying` | on the ground, taking off, falling or landing already |
| `NoGround` | no ground within reach below |
| `NotLoaded` | the place isn't loaded, or what stands there isn't known |
| `TooFar` | the site is more than 3 m aside or 32 m down |
| `Uneven` | the creature couldn't stand there: steeper than 45 degrees (less for one that slides earlier), or an edge or a step higher than it climbs under its feet. `Settle` only |
| `Blocked` | a wall, a tree, a rock, a creature or a player is in the space the body needs. The flyer, its rider and what is attached to it don't count, and neither do the hit shapes and other parts the game keeps as entities under them (since 0.2.0-dev.33.37; before, the chest and wings of a vulture blocked its own landing about 1.3 m above the ground). `Settle` only |
| `Water` | water. Where the server can't read water this check is skipped and `WaterChecked` is false |
| `Unavailable` | landing is off here, or this creature can't land this way |
| `NoAuthority` | no such lease, or not yours |

`LandingStyle.Settle` slows the creature over the site, lowers it and sets it down, on meadows, hills, stairs and roofs up to
45 degrees. It rechecks the ground under the middle and the four corners, and the space above it, on the way. It sends the
native stop at or below 0.35 m/s when the clearance is within the body's release limit (0.35 to 1.0 m) or its collider
touches something, and the engine owns the touchdown. Kiln reports `Grounded` once the engine has the body standing with no
action and no flight. `LandFlight(authority, site)` is this landing.

`LandingStyle.Running` has no approach: the creature keeps its way and goes over into a run when its feet reach the
ground. Under velocity orders the landing goes on until the feet touch the ground, or until the creature, ordered down, is
held within 0.3 m of it for ten steps, as on uneven ground. So keep ordering a descent: an order that stays level never
lands, and after five seconds the creature flies on. Without an order Kiln keeps the horizontal speed, sinks at 3 m/s, and
also gives up after five seconds without contact. It asks only for ground without water: Kiln looks for those one step ahead, and the
engine moves the body with collision and decides what happens on contact. The check doesn't see the game's own props, so a
landing at a run on a low bridge of the game over water is refused as `Water`: offer another place or `SafeFall`.
On ground too steep to stand on it slides or
falls after the touch. It needs a creature whose
animation leaves the `touchdown` [flight role](../modding/npc-blocks.md#flying-creatures) empty: with a touchdown
sequence the body would stand still while it plays, so `Running` is refused as `Unavailable`.

`LandingStyle.Drop` is no landing but the end of the flight, right where the creature is. Nothing is checked: not the ground,
the slope, the space or the water. The stop goes to the engine in the next step, and one step later the creature is out of flight. It
also takes over a landing that runs. It is refused only when there is nothing to stop (`NotFlying`) or while the creature isn't
ready (`Pending`). Use it for a creature that lies on a hillside after a crash, or for a flight that ends in the water. What the
creature does then is the game's:

| What is there | The creature | `ReadFlight` says |
|---|---|---|
| ground less steep than its `slidingAngle` | stands. All the game's own flyers and the vukah have 80 degrees, so they stand on a slope of 50. A player's is 55 | `Grounded` |
| steeper ground, or from `slidingMaterialMinAngle` (30) on where the ground itself is slippery | slides until it gets flatter | `Grounded` |
| ground steeper than its `fallDamageAngle` (85), or nothing under its feet | falls | `Falling`, then `Grounded` or, if it takes off again, `Airborne` |
| deep water | swims | `Grounded` |

The angles are the creature's `SlopeConfig`. A creature with a touchdown clip plays it first. A lean you gave it is taken
back smoothly. All of this is read in the game's code, not seen in a running game yet.

An unresolved or blocked site pauses commanded movement. Two simulation seconds without a verified site, or 30 seconds
total approach time, aborts the request. If the body remains airborne, it returns to hover and `InspectFlight` reports
`LandingAborted`; `FlightPhaseChangedEvent.Refusal` says why. The script can resume driving or choose a new site. When the
place stays impossible, try a landing at a run or another place, and offer a rider
[`SafeFall`](ride-seats.md#flying-on-a-creature-since-020-dev3328).
Releasing the lease or being preempted stops all controller writes for that transition. An unconsumed stop with no active
action aborts after two seconds of continued flight. An unfinished touchdown times out after five seconds. Losing flight
before a stop was sent is loss of authority. The PetFollow lease remains active for ground drive or another takeoff.

Native callers check the table size before `land_flight` (offset 144) and the entries of 0.2.0-dev.33.28 above.

## Managed face
```csharp
[ServerOnly] public static class CreatureControl {
    [AnyThread] public static bool Available { get; }
    [TickThreadOnly, RequiresCapability("kiln.creature_control")] public static ControlRequestId NewRequestId();
    [TickThreadOnly, RequiresCapability("creature_control")] public static ControlRequestResult Acquire(EntityRef body, ControlRole role, ControlRequestId requestId);
    [TickThreadOnly, RequiresCapability("creature_control.ground")] public static GroundDriveResult DriveGround(ControlLeaseSnapshot authority, GroundDriveCommand command);
    [TickThreadOnly, RequiresCapability("creature_control.ground")] public static GroundMoverResult SpawnGroundMover(Guid template, string displayName, WorldPosition position, float yawDegrees = 0);
    [TickThreadOnly, RequiresCapability("creature_control.flight")] public static FlightState StartFlight(ControlLeaseSnapshot authority, FlightProfile profile);
    [TickThreadOnly, RequiresCapability("creature_control.flight.profiles")] public static FlightState StartFlight(ControlLeaseSnapshot authority);
    [TickThreadOnly, RequiresCapability("creature_control.flight")] public static FlightState StartMomentumFlight(ControlLeaseSnapshot authority, FlightProfile profile, FlightMomentum momentum);
    [TickThreadOnly, RequiresCapability("creature_control.flight.profiles")] public static FlightState StartMomentumFlight(ControlLeaseSnapshot authority);
    [TickThreadOnly, RequiresCapability("creature_control.flight")] public static FlightResult DriveFlight(ControlLeaseSnapshot authority, Vector3 move, Vector3 look);
    [TickThreadOnly, RequiresCapability("creature_control.flight")] public static FlightState InspectFlight(ControlLeaseSnapshot authority);
    [TickThreadOnly, RequiresCapability("creature_control.flight.landing")] public static FlightState LandFlight(ControlLeaseSnapshot authority, WorldPosition site);
    [TickThreadOnly, RequiresCapability("creature_control.flight")] public static FlightState TakeOff(ControlLeaseSnapshot authority);
    [TickThreadOnly, RequiresCapability("creature_control.flight")] public static FlightState TakeOff(ControlLeaseSnapshot authority, FlightTakeOff takeOff);
    [TickThreadOnly, RequiresCapability("creature_control.flight")] public static FlightResult DriveFlightVelocity(ControlLeaseSnapshot authority, FlightVelocity velocity);
    [TickThreadOnly, RequiresCapability("creature_control.flight")] public static FlightReading ReadFlight(ControlLeaseSnapshot authority);
    [TickThreadOnly, RequiresCapability("creature_control.flight.landing")] public static LandingCheck CheckLanding(ControlLeaseSnapshot authority);
    [TickThreadOnly, RequiresCapability("creature_control.flight.landing")] public static LandingCheck CheckLanding(ControlLeaseSnapshot authority, FlightLanding landing);
    [TickThreadOnly, RequiresCapability("creature_control.flight.landing")] public static LandingCheck Land(ControlLeaseSnapshot authority);
    [TickThreadOnly, RequiresCapability("creature_control.flight.landing")] public static LandingCheck Land(ControlLeaseSnapshot authority, FlightLanding landing);
    [TickThreadOnly, RequiresCapability("creature_control.flight.landing")] public static FlightState CancelLanding(ControlLeaseSnapshot authority);
    [TickThreadOnly, RequiresCapability("kiln.creature_control")] public static Task<ControlLeaseResult> WaitActive(ControlLeaseId lease, double timeoutSimSeconds = 0.5);
    [AnyThread, RequiresCapability("kiln.creature_control")] public static ControlLeaseSnapshot? Inspect(ControlLeaseId lease);
    [TickThreadOnly, RequiresCapability("kiln.creature_control")] public static Task<ControlLeaseResult> Release(ControlLeaseId lease);
}
```
- The calling mod owns its leases; they are released when it unloads (the broker restores the bodies).
- `WaitActive` (0.01 to 10 s of simulation time) answers Ok when the lease is Active; a timeout answers Ok false and
  **keeps the lease** (release it yourself if you give up); an ended lease answers Ok false with its reason.
- `Release` is Ok when the lease ends Released, also again for a lease that already did (its reason kept); a lease that
  ended by a failure answers Ok false with that reason.
- `Inspect` reads any lease (also a native client's); null when the broker has none of that handle.
- For the lease calls, a bad argument (no body, a player id, role None, Quarantine or Vehicle, request id 0, a request
  id reused for another request, a wait outside 0.01..10 s) throws `ArgumentException`; the broker's refusal is
  `Ok = false` with its reason; `creature_control` off throws `KilnUnavailableException("creature_control")` from
  `Acquire`. If the table is missing, `NewRequestId`, `Acquire`, `Inspect`, `WaitActive` and `Release` throw
  `KilnUnavailableException` naming `kiln.creature_control`.
- Check the result of the newer calls even when the base table is available. With a missing table or missing
  operation, `DriveGround` returns `GroundDriveResult.Unavailable`, `SpawnGroundMover` returns a failed result
  with a reason, and `GroundMover.Retire()` returns false. `DriveFlight` and `DriveFlightVelocity` return
  `FlightResult.Unavailable`.
  For flight starts, inspection and landing, check `FlightState.Result` for that value before reading `Phase`.
  An unavailable result also carries `Grounded`, which by itself does not confirm a landing. `TakeOff` and
  `CancelLanding` answer the same way, `ReadFlight` says `Result` and `TakeOff` `Unavailable`, and `CheckLanding` and
  `Land` refuse with `Unavailable`.
- `ControlChangedEvent` (tick thread, the start of the step after the broker moved) carries the lease's snapshot before
  and after, for every lease acquired through this face or named to `WaitActive`. Observe only.
- Sample: `mods/samples/CreatureControlSample`. `/hold` is a standalone lease on a spawned Vukah (Acquire, WaitActive,
  Release: it stands while held and is itself again after); `/pacer` is a creature block whose brain walks its body
  under the lease Kiln.Blocks takes for it ([npc-ai.md](../modding/npc-ai.md#how-a-brain-moves-its-body-since-020-dev28)).
  The guided check `19d-brain-walks` uses the pacer.

## Capabilities
| Row | Says |
|---|---|
| `kiln.creature_control` | the table is here (the core's row): queries, waits and releases work |
| `creature_control.ground.jump` | the checked ground jump input layout, `world.entity_incarnation`, `systems.wraps`, and the native `actor_jump` program's write contract are available |
| `creature_control.ground` | `creature_control`, the world entity lifetime ledger (`world.entity_incarnation`), checked ground input layout, and the server world ground program registered after the broker |
| `creature_flight.velocity_stores` | static sigdb resolution of both active and neutral velocity store sites in `creature-flight/FlyingStep` |
| `creature_control.flight` | Scripted hover and momentum flight requires a ready lifetime ledger, `creature_control`, `world.entity_incarnation`, `queries.voxel_ray`, `creature_flight.velocity_stores`, ordered flight input program, and both checked velocity subscriptions |
| `creature_control.flight.profiles` | declared default hover and momentum flight profiles (`kiln:movementProfiles`): requires `creature_control.flight`, `kiln.registry.declared`, and `world.entity_incarnation` |
| `creature_control.flight.landing` | controlled landing (`LandFlight`, `Land`, `CheckLanding`): requires `creature_control.flight`, `queries.placement_exclusions`, `queries.collider_volume` and `queries.collider_residency`. Since 0.2.0-dev.33.28 an unproven collider registration no longer turns it off: a shape the game hasn't registered yet isn't seen |
| `creature_control.flight.ridden` | since 0.2.0-dev.33.28, players can fly on a creature: requires `creature_control.flight`, `attachments.player` and `"riding": { "playerFlight": true }` in `kiln.json` (the default) |
| `creature_control.flight.body` | since 0.2.0-dev.33.28, a flight can have a collision body of its own (`FlightTakeOff.Body`): requires `creature_control.flight` and `creature_flight.body_sweep`. Without it creatures fly with the shape they have on foot |
| `creature_flight.contact_hits` | since 0.2.0-dev.33.28, static sigdb resolution of the hit list in the movement step's sweep. Without it `FlightReading.Contact` still comes, with the kind `Unknown` at walls and roofs |
| `creature_control` | the broker takes new leases: kiln.types matched every field path it reads or writes (below), kiln.world registered its world program and has `write_other`, kiln.creatures has the AI switch, kiln.spawn can retire bodies and kiln.hooks reports owner retirement; lowered (`faulted`) when the program does not run in a server world |

The layout guard resolves every path through the game's own reflection (`kiln.types`, base classes walked) and compares
it with the layout the contract was written for: `SteeringAgent` (80 bytes; `queryId` +0, `desiredVelocity` +8,
`velocity` +0x1c), `ActorInput` (456; `triggerContext.sequenceRuntimeId.sequenceId` +8, the move vectors +0x18c and
+0x198, the look direction +0x1b8, `locomotionSpeed` +0x1c4), `Actor` (`currentAction.playbackContext.state` +0x1b1,
`currentState` +0xbf8), the flags `ActionSequenceFlags.IsActive` 0, `StateFlag.IsReadyForGameplay` 50 and `Dead` 7. A
game update that moves one of them turns `creature_control` off (the log line `guard:` lists every path); the
footprint paths of `MovementColliderConfig` and `PathWalker` are reported and do not. Offline:
`native/services/creature_control/tests/guard_dump_test.py` checks the table against the type dumps in `sigdb/types/`.

## Threads and safety
- The broker's state changes on the server tick thread only (the table's tick functions and its Pre). `query_control`
  and `can_drive` read published copies under a per-lease lock held for the copy alone, never across a game call.
  A short per-body lock serializes quarantine key validation with retirement and slot reuse, so an old key cannot
  quarantine a new body in the same slot. The native owner-retiring observer revokes an unloaded owner's authority
  immediately; its leases and bindings are cleaned up at the next safe Pre, restoring temporary leases and retiring
  permanent Vehicle bodies. Program health is checked at every Pre; admission requires kiln.spawn's retirement path.
- Its world program runs inside the step and does only what the Pre decided: zero a body's input, queue the removal or
  the return of its `SteeringAgent`. The engine applies those at the end of the step; the next Pre checks them.
- A server world that stops ends every lease (WorldEnded) and drops every binding: nothing is restored into another
  world. The service DLL stays loaded for the life of the process.

## Failure injection (labs only)
`kiln-creature-control.dll` exports `KilnResult kiln_creature_control_inject(uint32_t what, uint64_t value)`, which
answers only when the file `kiln/data/kiln.creature_control/inject` existed when the service started (else
`KILN_ERR_UNAVAILABLE`); tick thread. `what`: 1 request queue capacity, 2 notice queue capacity, 3 the component
transition bound in nanoseconds (0: 0.5 s), 4 restores that never verify (0/1), 5 two-phase withdrawal now. It is not
part of the table and no mod API reaches it.

## Tests
- Host, no game: `native/services/creature_control/tests/run.sh` (records, registry, a lease's life, timeouts, body
  loss, the roles, preemption and resume, replacement, Vehicle, AI-on roles, quarantine, retirement, the deny table and
  its ceiling, the identity fault, injection, withdrawal, world end, notices, capacities; the guard table against the
  type dumps).
- Offline: `managed/tests/Kiln.CreatureControl.Tests` on the kit's fake (`KilnHarness.CreatureControl`).
- Lab: `mods/tests/creature-control-test` (`creature-control-test: PASS` lines in kiln.log; needs
  `kiln/data/kiln.creatures/force-ready`, as the creatures tests do; with `kiln/control/systems.parallel` it also
  counts the AnyThread reads made from worker threads, while the broker's own SYSTEM program stays on the world's
  thread). `mods/tests/blocks-npc-test`, section "brain moves": a brain's body walks under its lease, and a lease that
  fails before it drives leaves the game's AI off.
- Guided client check: `19d-brain-walks` (the sample's pacer walks to the player and stops).
