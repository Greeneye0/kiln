# Ride seats

Since **0.2.0-dev.33.21**, players can ride ground mounts on dedicated servers and in hosted or solo worlds.
Since **0.2.0-dev.33.28** they can also [fly on a creature](#flying-on-a-creature-since-020-dev3328). A mod supplies the mount and seat.
Player carry is on by default. To turn it off, add this setting to `kiln/kiln.json` on the machine running the world
and restart the server or game.

```json
{ "riding": { "playerCarry": false } }
```

`{ "riding": { "playerFlight": false } }` turns off only the flying (since 0.2.0-dev.33.28). Riding on the ground goes on. Like
`playerCarry`, a value in the `server` section (dedicated server) or the `client` section (hosted or solo world) of
`kiln.json` wins over the one at the top, and it is read at start. With `playerCarry` off nobody flies either.

Check `Capabilities.Is("attachments.player")` before offering a seat. If the check fails,
`Capabilities.Why("attachments.player")` explains whether the server disabled riding, a required service
is unavailable, the teleport guard is starting or recovery has paused new rides. `RideSeats.Board` returns
`RideReason.ProtectionUnavailable` before reserving the seat. Check `attachments.root` separately and
`attachments.slot` for point seats. Before you offer a flight, check `Capabilities.Is("creature_control.flight.ridden")`;
`Capabilities.Why` names the switch or the missing part.

`RideSeats` coordinates one driver on a creature. Capture the body with
`Attachments.Capture` for the current world and pass the resulting key to `RideSeat` with a local offset and
boarding distance. Root carry requires explicit scale inheritance. Call `RideSeats.Board` on the server tick,
usually from the owning mod's verified offer callback.

The four-argument `RideSeat` constructor selects a ground root seat (`Flight = null`). A named point can be made explicit with
`Target = AttachmentTarget.Point(serverSlot)` and `InheritScale = false`. [Resolve the server slot by name](../modding/controlled-creatures.md#attach-a-cosmetic-prop-to-a-joint)
from the cooked point that matches the live body and use `point.OffsetMetres(parentScale)` for the offset. A point seat
takes the same admitted riders as a root seat and also needs `attachments.slot` and an initialized slot. It runs the
same protection and recovery checks. Losing the rider's record, the slot or protection ends the ride. Live rider
prediction and rendering at an animated point are not yet checked in a game client.
Use the attachment service directly for a cosmetic prop or creature on a qualified server point.

## Who may ride

The host can use the locally loaded mod. A joined player needs a ready Kiln connection with the same
mod ID and version. This applies to root and point seats. Pass the player from the server's accepted
offer to `RideSeats.Board`. Kiln checks the current distance against `BoardingRange` while boarding.

The server binds the ride to the in-game player record, connection, machine and join step. If the
player dies, leaves or is replaced, the ride ends. A respawn or reconnect inherits neither protection
nor a pending move. If the roster is temporarily unavailable, Kiln stops driving and cannot move the rider.

On marked test servers, Kiln can also admit an exact lab bot through the bot roster. Without that marker
the native service uses the normal player record even for a bot.

## Flying on a creature (since 0.2.0-dev.33.28)

This API is new in 0.2.0-dev.33.28 (mod API 0.2.74) and experimental ([KILNX038](../modding/analyzers.md#kilnx038)): a
project that calls it opts in with `<NoWarn>$(NoWarn);KILNX038</NoWarn>`, and it can still change.

A ride keeps one seat, one control lease and one session ID from boarding to getting off. Whether the creature is on the
ground or in the air is the flight phase of that lease, and the seat follows it. The creature needs the engine's flight
data, which the cook adds to a ground creature when its animation has
[flight roles](../modding/npc-blocks.md#flying-creatures).

| Call | What it does |
|---|---|
| `RideSeats.TakeOff(ride)` | takes off in hover flight with the creature's own limits. While a landing runs, it breaks the landing off and flies on |
| `RideSeats.TakeOff(ride, FlightTakeOff)` | the same with a mode (hover or momentum), limits and a style: `Lift` from a stand, or `Running` |
| `RideSeats.ReadFlight(ride)` | phase, velocity, height, whether it can land here or take off here. Also valid on the ground |
| `RideSeats.Land(ride)` / `Land(ride, FlightLanding)` | lands and rides on; the rider stays seated. `FlightLanding` picks a place and `Settle` or `Running` |
| `RideSeats.EndAs(ride, RideExit)` | ends the ride in a chosen way, on the ground or in the air |

All of them run on the server tick, work only on the calling mod's ride, and answer with a refusal when called late.
`TakeOff` needs `creature_control.flight.ridden`; `Land` needs `creature_control.flight.landing`. An empty or refused
answer never says yes.

**Taking off.** `TakeOffStyle.Lift` is the engine's own take-off: it waits for a running action and plays the creature's
take-off clip if it has one. `TakeOffStyle.Running` goes over into flight in the middle of a stride or a jump, with the
speed the creature has: no clip and no waiting, from a gallop, a stand or a jump. A velocity order counts from the step
of `TakeOff` on. `Lift` needs the creature on the ground or in deep water and answers `NotReady` while it falls or jumps;
`Running` doesn't. If it doesn't get into the air, the phase goes back to `Grounded` and the ride goes on.

**Steering.** Kiln's seat steers by default: the rider's `Move` input, turned by their camera, with `Jump` to climb and
`Sneak` to descend. A mod's own order for a step wins over the seat's. Use the lease of the ride
(`CreatureControl.Inspect(snapshot.Lease)`) with `CreatureControl.DriveFlight` (by direction) or
[`DriveFlightVelocity`](creature-control.md#flight-velocities-and-readings). `RideSeats.SetDrive(ride, RideDrive.Mod)`, or
`RideSeat.Drive` at boarding, makes the seat steer nothing: the creature stands on the ground and hovers in the air
(in momentum flight it coasts and doesn't sink) until the mod orders something.

**Speed.** A ridden creature moves exactly as fast as ordered, on the ground and in the air. Before 0.2.0-dev.33.28 the game pushed a
creature away from its own rider, so it could be up to 2 m/s off, sometimes too fast; a mod that changed its speeds to make
up for that has to take the change back. A creature whose `pushBackScale` is 0 never had it.

**Leaning.** `FlightVelocity.Attitude` tilts the creature, nose and roll. The rider turns with it, but doesn't follow a clip
that leans, so put the lean there and not into the clips. The creature turns about its feet, or about the point in
`FlightVelocity.Pivot`: see [tilting the body](creature-control.md#tilting-the-body) and the
[roll below](#a-roll-about-the-middle).

**Looks.** What the creature looks like in the air is picked the same way as on the ground, with
`ActorAnimations.OverrideLocomotionStates` and `SetLocomotionStates`, when its animation says
[`"looks": "mod"`](../modding/npc-blocks.md#flying-creatures).

**Hits.** A hit on the creature doesn't stop the flight, and no stagger shows while a mod flies it. See
[flight velocities and readings](creature-control.md#flight-velocities-and-readings) for a look of your own.

**Landing.** `LandingCheck.Ok` is true when the landing has begun; otherwise `Refusal` says why, and the creature flies on
under control. Water is checked where the server can read it: `WaterChecked` is false where it can't, and the landing can
still be possible then.

- `Settle` comes down wherever the creature can stand: meadows, hills, stairs and roofs up to 45 degrees (less for a
  creature that slides earlier). It is refused over water, on steeper ground, at the edge of a roof or a cliff, on a step
  higher than the creature climbs, and where a wall, a tree or somebody stands in its space.
- `Running` keeps the way and goes over into a run when the feet reach the ground. It asks only for ground without water,
  so it also works where `Settle` is refused for the slope or the space. It needs a creature whose animation leaves the
  `touchdown` role empty. While you order velocities, keep ordering a descent until it stands. The check doesn't see the
  game's own props: on a low bridge of the game over water the landing is refused as `Water`.
- `Drop` stops the flight right where the creature is, in the next step and without any check. After a crash on a hillside:
  `RideSeats.Land(ride, new FlightLanding { Style = LandingStyle.Drop })`. The rider stays seated. The creature stands there, even on
  a slope of 50 degrees, or slides, falls or swims:
  [what it does where](creature-control.md#flight-velocities-and-readings).

**When a landing isn't possible, offer something else:** another place, a landing at a run, or `SafeFall`. Over the sea or
a forest there may be nowhere to set down. `RideSeats.End(ride)` then keeps the rider seated, so a mod that offers only
that leaves its player stuck in the saddle. `RideSeats.EndAs(ride, RideExit.SafeFall)` lets go at once: the rider falls at
the game's speed, the glider works, and there is no fall damage until they stand, swim or hang on something.

**Obstacles.** The game stops the creature at a wall, a hillside or a cave's roof and lets it slide along. It keeps its order
and may stay there. `FlightReading.Contact` says what it hit, how fast, and which way the surface faces. Kiln does nothing
with that: a bounce, a crash or damage is your mod's. See
[what a flying creature collides with](creature-control.md#what-a-flying-creature-collides-with).

**Ceilings.** The game moves only the creature's collider and doesn't check a seated rider against the world, on the ground
neither. A rider who sits higher than that collider goes into ceilings, branches and overhangs. In the air, give the flight a
body that holds the rider: `FlightTakeOff.Body`. It counts only while the creature flies, so on foot it still fits through
its doors. To hold the rider on the ground too, make the collider itself as high as their head:
`MovementColliderConfig.height` of the creature, which is `size.height` of a body in a block. The creature then no longer
fits under a low door on foot.

```csharp
using System.Numerics;

private void TakeOffAtARun(RideSessionId ride, Vector3 way)
{
    var snapshot = RideSeats.Inspect(ride);
    if (snapshot.Status != RideStatus.Active || !Capabilities.Is("kiln.creature_control")) return;
    if (!Capabilities.Is("creature_control.flight") || !Capabilities.Is("creature_control.flight.ridden")) return;
    if (CreatureControl.Inspect(snapshot.Lease) is not { CanDrive: true } lease) return;
    if (RideSeats.ReadFlight(ride).TakeOff != FlightResult.Accepted) return;
    var state = RideSeats.TakeOff(ride, new FlightTakeOff { Mode = FlightMode.Momentum, Style = TakeOffStyle.Running });
    if (state.Result == FlightResult.Accepted)
        _ = CreatureControl.DriveFlightVelocity(lease, new FlightVelocity(way, way));  // counts from this step on
}

private void LandOrOfferToLetGo(RideSessionId ride, EntityId rider)
{
    if (!Capabilities.Is("creature_control.flight.landing")) return;
    var check = RideSeats.Land(ride);
    if (!check.Ok && Capabilities.Is("kiln.chat")) _ = Chat.Tell(rider, $"Can't land here: {check.Reason}. Sneak and jump to let go.");
}

private void LetGo(RideSessionId ride) => _ = RideSeats.EndAs(ride, RideExit.SafeFall);
```

A flight whose body holds the rider, and a hit read from it:

```csharp
using System.Numerics;

private const float HardHit = 12;   // m/s into the surface
private ulong _lastHit;

private static FlightTakeOff WithRoomForTheRider() => new()
{
    Mode = FlightMode.Momentum,
    Style = TakeOffStyle.Running,
    // From 1 to 3 m above the feet, half a metre thick all around, a little ahead of them. It turns with the creature.
    Body = new FlightBody(new Vector3(0, 1.5f, 0.1f), new Vector3(0, 2.5f, 0.1f), 0.5f),
};

// Call it once a server step. What a hit means is up to the mod: this one asks only for hard ones.
private bool HitHard(RideSessionId ride)
{
    if (!Capabilities.Is("creature_control.flight.ridden")) return false;
    if (RideSeats.ReadFlight(ride).Contact is not { } hit || hit.Step == _lastHit) return false;
    _lastHit = hit.Step;
    return hit.ImpactSpeed >= HardHit && hit.Kind != FlightContactKind.Player;
}
```

The `Paperwing` sample (`mods/samples/Paperwing`) puts this together: `/paperwing ride` takes off at a run, steers by
looking and lands, and `/paperwing sky` carries its rider 80 m up.

### Out of deep water

A creature that swims or dives takes off like one that stands: `ReadFlight(ride).TakeOff` is `Accepted` there. Use `Running`
and order the way up in the same step. The creature leaves the water with exactly that velocity, however deep it floats:
from the next step on the game flies it, and the water neither holds, lifts nor slows it any more. It reads `Airborne` while
its body is still under the surface.

A flying creature has no weight, so a leap needs its own arc: up, over, down. Count the way up from where the creature
floats, not from the surface: a horse's feet are almost 2 m down, so a ledge 1 m above the water is 3 m up. Don't use a clip
that moves the creature by itself (root motion): the game then takes the clip's way and not yours.

```csharp
using System.Numerics;

private const float Pull = 14;   // m/s², the weight this leap pretends to have
private Vector3 _leap;

// One beat of the wings, from the rider's jump key: about 4 m up. `ahead` is level and 1 long.
private bool LeapOutOfTheWater(RideSessionId ride, Vector3 ahead)
{
    if (!Capabilities.Is("creature_control.flight") || !Capabilities.Is("creature_control.flight.ridden")) return false;
    if (RideSeats.ReadFlight(ride).TakeOff != FlightResult.Accepted) return false;
    if (RideSeats.TakeOff(ride, new FlightTakeOff { Style = TakeOffStyle.Running }).Result != FlightResult.Accepted) return false;
    _leap = ahead * 5 + Vector3.UnitY * 11;
    return KeepLeaping(ride, 0);  // counts from this step on
}

// Once every server step after that, until it says false or the reading says Grounded.
private bool KeepLeaping(RideSessionId ride, float seconds)
{
    if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control.flight")) return false;
    if (!Capabilities.Is("creature_control.flight.landing")) return false;
    if (CreatureControl.Inspect(RideSeats.Inspect(ride).Lease) is not { CanDrive: true } lease) return false;
    _leap.Y -= Pull * seconds;
    if (_leap.Y < 0 && RideSeats.ReadFlight(ride).Phase == FlightPhase.Airborne)
    {
        // On the way down: over the ledge it lands at a run. Still over the water at the end of the leap, it stops flying,
        // falls back in and swims.
        var check = RideSeats.Land(ride, new FlightLanding { Style = LandingStyle.Running });
        if (check.Refusal == LandingRefusal.Water && _leap.Y < -8)
            return !RideSeats.Land(ride, new FlightLanding { Style = LandingStyle.Drop }).Ok;
    }
    return CreatureControl.DriveFlightVelocity(lease, new FlightVelocity(_leap, _leap)) == FlightResult.Accepted;
}
```

Read in the game's code and tested against Kiln's own model of it; not seen in a running game yet.

### A roll about the middle

Without a `Pivot` the body turns about its feet, and the rider swings all the way round them. With the middle of the creature
named, the middle keeps its way and everything else goes round it, the flight's own `FlightBody` too.

```csharp
using System.Numerics;

private static readonly Vector3 Middle = new(0, 1.4f, 0.1f);   // metres from the creature's feet: right, up, ahead

// One server step of a roll on the way `way`. Call it from 0 to 360 degrees: a body that is left halfway is levelled about
// its feet.
private void RollOn(RideSessionId ride, Vector3 way, float degrees)
{
    if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control.flight")) return;
    if (CreatureControl.Inspect(RideSeats.Inspect(ride).Lease) is not { CanDrive: true } lease) return;
    var attitude = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(way.X, way.Z), 0, degrees * MathF.PI / 180);
    _ = CreatureControl.DriveFlightVelocity(lease, new FlightVelocity(way, way) { Attitude = attitude, Pivot = Middle });
}
```

Tested against Kiln's own model of the game; not seen in a running game yet.

### Moving the rider

`RideSeats.Move(ride, offset)` moves the rider's place on the creature (since 0.2.0-dev.33.28). It answers `Moving`, then `There`
once confirmed; the newest place wins while an earlier one is on its way. `RideSnapshot.Offset` is the confirmed place and
`MovingTo` the one asked for. An `End` while a move is pending is noted and follows by itself.

### What happens to a rider and a creature in the air

`SafeFall` below means: a natural fall, the glider can be used, and no fall damage until they stand, swim or hang on
something, for at most 150 seconds. That is longer than a fall from the top of the world. Landing on another creature that
is itself in the air, or on something attached to one, doesn't end it. A rider who is stuck inside something as they let
go, such as a ceiling, a treetop, or the ground below a creature that is upside down, is placed beside it instead of
falling. `LetGo` does none of this.
The creature's lease is released in every case.

| What happens | The rider | The creature | The mod sees |
|---|---|---|---|
| `End(ride)`, a landing is possible | lands, gets off | on the ground | `Ended`, `Voluntary` |
| `End(ride)`, no landing possible | stays seated, flies on | flies on | `Active` with the reason; `ReadFlight(ride).Landing.Refusal` says why |
| `EndAs(ride, RideExit.SafeFall)` | `SafeFall`; placed if they are stuck in something | stays in the air, without a rider | `Ended`, `Voluntary` |
| `EndAs(ride, RideExit.LetGo)` | falls as the game has it, and can die | the same | `Ended`, `Voluntary` |
| A teleport of the rider (a mod, a command, fast travel) | arrives at the target; no fall damage until they stand | stays in the air | `Ended`, `Voluntary` |
| The creature dies or disappears | `SafeFall`; placed if they are stuck in something | drops, or is gone | `Ended`, `Stale` |
| The mod unloads or reloads | `SafeFall` | stays in the air until the mod takes it again | |
| An admin ends the ride | `SafeFall` | stays in the air | `Ended`, `Forced` |
| Another lease takes over | `SafeFall` | belongs to the winner | `Ended`, `AuthorityLost` |
| The place around the creature isn't loaded for a moment | stays seated; `SafeFall` and `LetGo` work | waits and goes on, for at most 30 seconds | `Active`; `ReadFlight(ride).Result` is `NotReady` |
| Flight stops being available | `SafeFall` | hovers | `Ended`, `Unavailable` |
| The rider's action hold is lost | `SafeFall` | stays in the air | `Ended`, `ActionsUnavailable` |
| The rider dies | the game's death and respawn | stays in the air | `Ended`, `Stale` |
| The rider disconnects | comes back on the ground, see below | stays in the air | `Ended`, `Disconnected` |
| The server stops or crashes | the same | not saved, unless its template or the mod saves it | |

A creature without a rider hovers where it is. Kiln doesn't bring it down, because it can't know where; take a
`PetFollow` lease to fly it or land it. A creature that is knocked out of the air keeps its rider seated, falls and then
recovers (phase `Falling`); a body that got its flight data from Kiln can't be knocked down at all. A player who leaves
or loses the server in the air isn't saved on the creature: on a dedicated server they come back at their respawn point.
What a hosted world does on the next start hasn't been confirmed yet.

The Shroud works on a rider by where they are, as on foot. Kiln sets no limit of speed or height on a velocity order.

**The sides of the world.** The game deletes a creature that leaves the world sideways, so Kiln stops a flying body 1 m
before the edge. It slides along it at full speed, and the ride goes on. The game's own countdown of 2.5 seconds, after
which it takes a player home, starts only past the edge itself, so a rider never sees it there.

**The top is open.** The game deletes nothing above it, and Kiln stops nothing. The countdown runs there, but a seated rider
stays seated when it ends, unhurt. Once they get off up there, the game takes them to their respawn point. A mod that
doesn't want its riders above the top gives the flight a ceiling of its own.

`FlightPhaseChangedEvent` is posted on the server for every change of phase, with why a landing was broken off.

Not yet checked with real game clients: what a rider sees at high speed, and a mod's own animation states on a flying body.

## Seats that take off on boarding

Set `RideSeat.Flight` to a `RideFlight` value for a creature that flies the moment someone boards, with one fixed flight
mode. A held `Jump` on the ground takes off again. A creature that also walks leaves `Flight` null and uses `TakeOff`.
`Land`, `TakeOff`, `ReadFlight`, `Move` and velocity orders work on these rides too.

- `new RideFlight(RideFlightMode.Hover)` or `new RideFlight(RideFlightMode.Hover, profile)` selects hover flight
  (brakes to a stationary hover when input stops).
- `new RideFlight(RideFlightMode.Momentum)` or `new RideFlight(RideFlightMode.Momentum, profile, momentum)` selects
  momentum flight (coasts and turns within the chosen deceleration and turn-rate limits).
- Omitting `Profile` (and `Momentum`) uses the body's spawned defaults and the declared `kiln:movementProfiles`
  registry entry (`kiln:hover` or `kiln:momentum`), requiring `creature_control.flight.profiles`.
- A limit is any finite number above zero, and `CeilingMetres` may be `float.PositiveInfinity` for none (since 0.2.0-dev.33.28).
  An undefined mode (including `default(RideFlight)`), hover with momentum limits, half-specified momentum limits or an
  impossible number returns `RideReason.InvalidSeat`.
- The mode is fixed for the ride's first take-off. Re-boarding the same body with a different flight configuration
  returns `RideReason.SeatBusy`.

A flying seat needs `creature_control.flight.ridden`, `creature_control.flight`,
`creature_control.flight.landing`, and `attachments.slot` for an animated point frame. Without the first it is refused
with `ProtectionUnavailable`. If the take-off doesn't start, the body can't fly, or the flight is lost, Kiln ends the
ride with the rider protected.

## Seat lifecycle and operator control

An accepted board first returns `Boarding` with a session ID. Keep the ID and read `RideSeats.Inspect` on later
steps. The seat and player are reserved while Kiln waits for the creature broker's winning lease. It checks the
connection, body generation and peer eligibility on each step and checks range until boarding finishes.

The player action hold covers movement and glider deployment. Boarding awaits confirmed installation of the hold
for the exact rider. An unconfirmed hold and lease are released if boarding times out or the rider disconnects.
Losing a confirmed hold during attachment or driving forces exit. Native attachment acquires the core's mortal
protection and recovery before it installs carry. A failed or vetoed board unwinds the acquired resources. `Active` begins only after the
attachment is verified and the ground or flight controller accepts the first step. Stale input stops ground movement
or lets the flight brake or coast. The broker checks the winning transition again when the native drive program
consumes a command.

### Getting off

Call `RideSeats.End` once. On the ground Kiln starts detaching the rider in place on the first request, even over
water or a stone floor. It never searches for ground or moves the rider on a voluntary exit. The normal
[attachment watch](attachments.md) can still veto a mod's request. Inspect the returned status.
`Exiting` means removal is in progress. Kiln releases the action hold when removal is confirmed. In the air,
`End(ride)` lands first; see [above](#what-happens-to-a-rider-and-a-creature-in-the-air).

On the ground the drop from the seat is protected: Kiln holds the rider's velocity, so they sink slowly and take no fall
damage. That ends when Kiln sees them standing, when the game has had them on the ground for a quarter second, or after
five seconds. A longer fall can still hurt. Ordinary damage still applies.

`EndAs(ride, RideExit.SafeFall)` (since 0.2.0-dev.33.28) lets go of them at once, on the ground too: they walk or fall as the
game has it, without fall damage until they stand, swim, climb or hang on a hook, for at most 150 seconds.

**A teleport takes the rider off the seat** (since 0.2.0-dev.33.28), on the ground and in the air. It doesn't matter who
asked for it: a mod's `Teleport.To`, a command or the game's own fast travel. The rider arrives at the target and isn't
hurt by the height they came from. The ride is `Ended` with `Voluntary` a step later, and kiln.log names the rider. A
teleport that is cancelled (`TeleportEvent`) or fails leaves them on the seat. Before 0.2.0-dev.33.28 the seat put the
rider back in the same step, and the mod got `Moved` with `OffTarget` for it. Only the game's return home when its
countdown outside the playable area is over still leaves a rider on the seat. During that a fast travel can't be told
from it and does the same; `Teleport.To` works there too.

If the mount dies or disappears, an admin ends the ride, the mod unloads or another lease takes over while the
creature is on the ground, Kiln has up to five seconds to set the rider down nearby. Without a suitable spot it releases
the rider in place, with the same five seconds of protection. A later forced end cannot turn a voluntary dismount into a teleport. When the lease ends
the creature can resume its usual behavior, including attacking. A mod that wants a friendly mount must manage that
behavior.

**A rider whose head is in rock stays in the seat** (since 0.2.0-dev.33.28). The game takes a falling player to their
respawn point as soon as their head is in solid ground, and to the game a seated rider is falling all the time. For riders
Kiln turns that rescue off, on every seat, on the ground and in the air. It stays off after they get off until they stand
or Kiln's own search for a spot has failed, for at most five seconds. Then the game's rescue works again, so nobody stays
in the rock. After `EndAs(ride, RideExit.LetGo)` it works at once. Where `Capabilities.Is("world.rider_rock_check")` is
false, riding works, but the game can still take a rider away like this.

Once the seat closes, the rider can board again immediately. Boarding cancels any pending placement
and keeps the same rider protected. A recovery fault pauses new rides only while someone is still mounted.
Kiln logs the pause and automatically lifts it when the last rider is off. A missing service must still
return before riding works. See [rider recovery](../../re/rider-recovery.md) for the native checks.

When Kiln closes a ride by itself, kiln.log has one line with the reason and where it came from (since 0.2.0-dev.33.28).

Operators with the existing `kiln.command.rides` Admin permission can use `rides list`, then
`rides end <world/body/generation/sequence>`. A new server process chooses a fresh starting sequence.
Ending the old ID again leaves any replacement alone.
