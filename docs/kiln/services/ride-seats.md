# Ride seats

**Player carry is off by default.** A server may support ground drive, flight and attachments while refusing a player
seat. Handle `RideReason.ProtectionUnavailable` by leaving the player on foot. Direct attachment checks the
same protection and recovery requirements.

`RideSeats` coordinates one driver on a creature. Capture the body with
`Attachments.Capture` for the current world and pass the resulting key to `RideSeat` with a local offset and
boarding distance. Root carry requires explicit scale inheritance. Call `RideSeats.Board` on the server tick,
usually from the owning mod's verified offer callback.

The four-argument `RideSeat` constructor selects a ground root seat (`Flight = null`). A named point can be made explicit with
`Target = AttachmentTarget.Point(serverSlot)` and `InheritScale = false`. [Resolve the server slot by name](../modding/controlled-creatures.md#attach-a-cosmetic-prop-to-a-joint)
from the cooked point that matches the live body and use `point.OffsetMetres(parentScale)` for the offset. A joined or hosted player receives
`ProtectionUnavailable` before taking the seat or creature lease. A marked disposable server can
exercise the point path with a matching synthetic connection, an initialized slot and the same
protection and recovery checks used for root seats. Losing that connection, slot or protection ends
the ride. Live rider prediction, rendering and recovery at an animated point remain unverified.
Use the attachment service directly for a cosmetic prop or creature on a qualified server point.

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

**Ridden flight is lab-only until S4 real-character restart recovery is verified.** Hosted, joined and real players
receive `RideReason.ProtectionUnavailable` before reserving the seat or acquiring a creature lease. A positive flying
seat requires a matching synthetic lab session pinned to its exact bot identity (connection, peer, slot, bot ID, and
join/in-game steps) and player session stamp, qualified rider protection and recovery, `creature_control`,
`creature_control.flight`, `creature_control.flight.landing` (see [controlled landing](creature-control.md#controlled-landing);
builds without verified collider registration, including server build `27235125`, keep this unavailable),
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
the rider still seated, protected and back in flight control. If voluntary attachment release is vetoed or refused by
recovery lookahead (`RideReason.ProtectionUnavailable`) after touchdown, the rider stays safely seated on the grounded
flyer and may retry `RideSeats.End` or hold `Jump` to take off again in the same locked flight mode. Forced exits
(`rides end`, preemption, disconnect, owner unload, hold loss, target loss, or a fatal controller timeout/outage)
cancel any pending landing, revoke the flight lease immediately without emitting `StopFlyingEvent` at altitude, and
force-end the attachment into core bounded mandatory recovery.

## Seat lifecycle and operator control

An accepted board first returns `Boarding` with a session ID. Keep the ID and read `RideSeats.Inspect` on later
steps. The seat and player are reserved while Kiln waits for the creature broker's winning lease. It checks the
connection, body generation, range and current peer eligibility again before attaching and driving. A joined
peer's Kiln handshake must show the owning mod and version. A hosted player uses its locally loaded mod. The
dedicated bot fixture uses its synthetic producer and exact lab connection.

The player action hold covers movement and glider deployment. Boarding awaits confirmed installation of the hold
for the exact rider. An unconfirmed hold and lease are released if boarding times out or the rider disconnects.
Losing a confirmed hold during attachment or driving forces exit. Native attachment acquires the core's mortal
protection and recovery before it installs carry. A failed or vetoed board unwinds the acquired resources. A
build with no qualified terminal recovery destination refuses mortal attachment. `Active` begins only after the
attachment is verified and the ground or flight controller accepts the first step. Stale input stops ground movement
or lets native flight input expire. The broker checks the winning transition again when the native drive program
consumes a command.

`RideSeats.End` asks for voluntary exit. A veto, aborted controlled landing or unavailable checked destination can leave
that session active. Preemption, disconnect, owner unload and forced operator exit seal drive authority and turn over
to the native recovery path. Kiln keeps the action hold while it can still observe a pending native attachment. Core
recovery owns fall protection beyond removal of the attachment.

Operators with the existing `kiln.command.rides` Admin permission can use `rides list`, then
`rides end <world/body/generation/sequence>`. A new server process chooses a fresh starting sequence.
Ending the old ID again leaves any replacement alone.
