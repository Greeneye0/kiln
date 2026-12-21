# Ride seats

Since **0.2.0-dev.33.21**, players can ride ground mounts on dedicated servers and in hosted or solo worlds.
A mod supplies the mount and seat. Player carry is on by default. To turn it off, add this setting to
`kiln/kiln.json` on the machine running the world and restart the server or game.

```json
{ "riding": { "playerCarry": false } }
```

Check `Capabilities.Is("attachments.player")` before offering a seat. If the check fails,
`Capabilities.Why("attachments.player")` explains whether the server disabled riding, a required service
is unavailable, the teleport guard is starting or recovery has paused new rides. `RideSeats.Board` returns
`RideReason.ProtectionUnavailable` before reserving the seat. Check `attachments.root` separately and
`attachments.slot` for point seats. [Flying seats](#flying-seats) still require a lab bot.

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

## Flying seats

Set `RideSeat.Flight` to a `RideFlight` value to bind a confirmed protected seat to the exact winning
`ControlRole.Ridden` flight lease instead of ground drive:

- `new RideFlight(RideFlightMode.Hover)` or `new RideFlight(RideFlightMode.Hover, profile)` selects hover flight
  (brakes to a stationary hover when input stops).
- `new RideFlight(RideFlightMode.Momentum)` or `new RideFlight(RideFlightMode.Momentum, profile, momentum)` selects
  momentum flight (coasts and turns within the chosen deceleration and turn-rate limits).
- Omitting `Profile` (and `Momentum`) uses the body's spawned defaults and the declared `kiln:movementProfiles`
  registry entry (`kiln:hover` or `kiln:momentum`), requiring `creature_control.flight.profiles`.
- Supplying an undefined mode (including `default(RideFlight)`), mixing hover with momentum limits, half-specifying
  explicit momentum limits, or passing out-of-range values returns `RideReason.InvalidSeat`.
- Flight mode is fixed at boarding. Active rides never switch between hover and momentum; attempting to re-board the
  same body with a different flight configuration returns `RideReason.SeatBusy`.

**Flying seats still require a lab bot.** Until recovery after a restart has been checked with a real character,
players receive `RideReason.ProtectionUnavailable` before reserving the seat or acquiring a
creature lease. A positive flying seat requires a matching synthetic lab session pinned to its exact bot identity
(connection, peer, slot, bot ID, and join/in-game steps) and player session stamp, qualified rider protection and recovery, `creature_control`,
`creature_control.flight`, `creature_control.flight.landing` (see [controlled landing](creature-control.md#controlled-landing);
no current build has verified collider registration, so this stays unavailable),
`creature_control.flight.profiles` for declared defaults, `attachments.slot` for an animated point frame, the native
disposable ridden-flight lab switch, and supported `Move`, `Jump` and `Sneak` input fields. A controller refusal at
start (such as a closed native ridden-flight gate or a non-flying body) unwinds the lease, attachment and action hold
without publishing `Active`.

Once `Active`, native takeoff runs undisturbed until `FlightPhase.Airborne` and the native velocity-store witness is
armed. Fresh player `Move` axes rotate into world space using camera `Look` (falling back to the body's captured
heading when `Look` is absent), held `Jump` climbs, and held `Sneak` descends. Fresh neutral input sends zero
movement (braking hover or coasting momentum); stale or unavailable input submits no flight command so native input
expiry brakes or coasts while authority monitoring continues. Controller refusal, takeoff, touchdown or witness timeout,
capability drop, unexpected grounding, or transition-sequence/authority loss immediately triggers forced teardown.

`RideSeats.End` on an airborne flying seat requests controlled landing (`CreatureControl.LandFlight`) onto the loaded
surface directly below the body before voluntary attachment release. While landing runs, `RideSeats.Inspect` stays
`Active` with reason `Voluntary`, rider steering is suspended, and the lease, attachment and action hold remain in
place. When native landing confirms `FlightPhase.Grounded` (`FlightResult.Accepted`), Kiln requests voluntary attachment
teardown and closes with `RideReason.Voluntary`. If controlled landing cannot start (unloaded floor, altitude above
32 m, takeoff in progress, or unready velocity store) or aborts (`LandingAborted`), the session stays `Active` with
the rider still seated, protected and back in flight control. If voluntary attachment release is vetoed or refused
(`RideReason.ProtectionUnavailable`: the rider is no longer the exact admitted rider) after touchdown, the rider stays
safely seated on the grounded flyer and may retry `RideSeats.End` or hold `Jump` to take off again in the same locked flight mode. Forced exits
(`rides end`, preemption, disconnect, owner unload, hold loss, target loss, or a fatal controller timeout/outage)
cancel any pending landing, revoke the flight lease immediately without emitting `StopFlyingEvent` at altitude, and
force-end the attachment into core bounded mandatory recovery.

## Seat lifecycle and operator control

An accepted board first returns `Boarding` with a session ID. Keep the ID and read `RideSeats.Inspect` on later
steps. The seat and player are reserved while Kiln waits for the creature broker's winning lease. It checks the
connection, body generation and peer eligibility on each step and checks range until boarding finishes.

The player action hold covers movement and glider deployment. Boarding awaits confirmed installation of the hold
for the exact rider. An unconfirmed hold and lease are released if boarding times out or the rider disconnects.
Losing a confirmed hold during attachment or driving forces exit. Native attachment acquires the core's mortal
protection and recovery before it installs carry. A failed or vetoed board unwinds the acquired resources. `Active` begins only after the
attachment is verified and the ground or flight controller accepts the first step. Stale input stops ground movement
or lets native flight input expire. The broker checks the winning transition again when the native drive program
consumes a command.

### Getting off a ground mount

Call `RideSeats.End` once. Kiln starts detaching the rider in place on the first request, even over water or
a stone floor. It never searches for ground or moves the rider on a voluntary exit. The normal
[attachment watch](attachments.md) can still veto a mod's request. Inspect the returned status.
`Exiting` means removal is in progress. Kiln releases the action hold when removal is confirmed.

If the mount dies or disappears, an admin ends the ride, the mod unloads or another lease takes over,
Kiln has up to five seconds to set the rider down nearby. Without a suitable spot it releases the rider
in place. A later forced end cannot turn a voluntary dismount into a teleport.

Fall protection covers the ride and the drop. After dismount or release in place it ends when Kiln sees
the rider standing, when the game reports ground contact for a quarter second, or after five seconds,
whichever comes first. A longer fall can still hurt. Ordinary damage still applies. When the lease ends
the creature can resume its usual behavior, including attacking. A mod that wants a friendly mount
must manage that behavior.

Once the seat closes, the rider can board again immediately. Boarding cancels any pending placement
and keeps the same rider protected. A recovery fault pauses new rides only while someone is still mounted.
Kiln logs the pause and automatically lifts it when the last rider is off. A missing service must still
return before riding works. See [rider recovery](../../re/rider-recovery.md) for the native checks.

Operators with the existing `kiln.command.rides` Admin permission can use `rides list`, then
`rides end <world/body/generation/sequence>`. A new server process chooses a fresh starting sequence.
Ending the old ID again leaves any replacement alone.
