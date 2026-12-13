# Ground ride seats

**Player carry is off by default.** A server may support ground drive and attachments while refusing a player
seat. Handle `RideReason.ProtectionUnavailable` by leaving the player on foot. Direct attachment checks the
same protection and recovery requirements.

`RideSeats` coordinates one driver on a creature. Capture the body with
`Attachments.Capture` for the current world and pass the resulting key to `RideSeat` with a local offset and
boarding distance. Root carry requires explicit scale inheritance. Call `RideSeats.Board` on the server tick,
usually from the owning mod's verified offer callback.

The four-argument `RideSeat` constructor selects the root. A named point can be made explicit with
`Target = AttachmentTarget.Point((byte)point.Slot)` and `InheritScale = false`, using the cooked point
that matches the live body and its metre conversion for the offset. A joined or hosted player receives
`ProtectionUnavailable` before taking the seat or creature lease. A marked disposable server can
exercise the point path with a matching synthetic connection, an initialized slot and the same
protection and recovery checks used for root seats. Losing that connection, slot or protection ends
the ride. Live rider prediction, rendering and recovery at an animated point remain unverified.
Use the attachment service directly for a cosmetic prop or creature on a qualified server point.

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
attachment is verified and ground drive accepts the first command. Stale input commands stop the body. The broker
checks the winning transition again when the native drive program consumes a command.

`RideSeats.End` asks for voluntary exit. A veto or unavailable checked destination can leave that session active.
Preemption, disconnect, owner unload and forced operator exit seal drive authority and turn over to the native
recovery path. Kiln keeps the action hold while it can still observe a pending native attachment. Core recovery
owns fall protection beyond removal of the attachment.

Operators with the existing `kiln.command.rides` Admin permission can use `rides list`, then
`rides end <world/body/generation/sequence>`. A new server process chooses a fresh starting sequence.
Ending the old ID again leaves any replacement alone.
