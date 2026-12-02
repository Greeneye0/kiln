# Mortal rider recovery

The native attachment safety provider owns rider recovery independently of the mod that requested the relation. Boarding requires a trusted destination provider and working fall protection for that exact player generation, server world and player session. No provider in this build supplies the required clearance and terminal outcome. The attachment API reports `GuardUnavailable` for mortal riders, including direct calls from mods.

A voluntary exit first checks whether a suitable destination is available. A forced exit invalidates carry authority immediately and keeps protection on the captured rider. The recovery operation waits for the attachment service to confirm removal. It then rechecks the proposed near destination or the engine-supported alternate and applies a move only through a provider that carries the identity, realm and clearance proof to the actual write. Confirmed ordinary standing or the end of the exact player life completes the handoff. A failed or delayed notification from an earlier ride has no effect on a replacement.

The deadline is 120 ticks on the game's 60 Hz simulation clock, starting at the first exit request. At the deadline the provider must confirm its qualified terminal transition. This transition must support a delayed detach without displacing a body still attached. Permission to release fall protection requires a confirmed terminal outcome or the end of the exact player session, world or life. A provider that violates its deadline seals new admissions and leaves existing protection in place while that rider is still live. No world save marker is written while the real-client restart outcome is unresolved.

## Examined engine paths

The older and current dedicated server builds examined were Steam 26430253 and 27054986. The stock `Teleport.ToSpawnPoint` branch composes one of five fixed offsets, indexed by `(riderId - 1) % 5`, on the spawn pad transform. The selector itself makes no occupancy query. On 27054986 the teleport update at RVA `0x92880` calls the offset selector at `0x1662b0`. The optional ground branch calls `0x178a60`, which delegates to a separate grid search with fixed parameters. At `0x92c34` the caller can continue using the original pad after an unsuccessful search. The TeleportCount receipt proves displacement. Full body clearance and destination realm remain unestablished.

The native collider query used by path checks accepts a segment and exits empty below its minimum length. The shape-overlap branch used for combat has a different contract and filter. It needs a dedicated clearance qualification before recovery or boarding can use it.

## Guarding the stock teleport

The internal `kiln.internal.rider_recovery.teleport` service can queue an exact 32.32 destination on the verified
27054986 dedicated server. It installs its stock `teleport` program wrapper on a trusted provider's first readiness
request. The existing public teleport path remains available.

The private component is created with `applied=1`. The engine's stock update queues removal for this value without
moving the body. On the simulation step that would consume it, server Pre checks the live player session and body
generation and asks the provider to revalidate support, volume and realm at the exact target. One worker may use that
proof, only for the exact component bytes and address on a one-row slice. Before enabling the native update, it
rechecks the generation, world and archetype and calls the provider's lock-free continuity check for the target's
support, clearance and realm. Missing proof, an unrecognized slice or a retired wrapper leaves the removal branch in
effect. Ordinary rows run the original update. A confirmed TeleportCount change records displacement. The recovery
provider still needs a separate standing or terminal confirmation before it releases fall protection.

The same private service resolves the engine-supported alternate's exact spawn pad coordinates from a live
`PlayerSpawnPoint`. It checks the body and pad generations in one server frame. The resolved coordinates
still require a separate realm, grounding and whole-volume check.

## Stock emergency return

On verified dedicated server build 27054986, `player_control_not_predicted` at RVA `0xd1730` calls the stock
emergency routine at `0xbcbc0` with the current player row. The routine picks the player's spawn entity
using `ServerPlayers` and the live `SelectedTargets` override, then starts action sequence `0x7bb17afe`.
The movement classifier and outside-zone countdown are separate callers of that routine.

A disposable server test invoked the routine on an in-bounds lab bot through a Before stage of the stock
player-control program. It moved the bot to the default spawn after about one second. With a stock table
intersecting the spawn body volume, the same native routine moved its feet to the obstructed destination. The
ordinary movement resolver later raised the body onto the table. This fails the required clearance at the
application boundary, so the emergency command cannot qualify mortal boarding. The teleport wrapper remains
available for an independently qualified destination.

## Checked landing routes

The internal landing service looks for nearby voxel support at the rider's feet and at four bounded lateral
offsets. The alternate resolves a caller-supplied, generation-checked stock spawn pad. It reads the rider's
live movement collider template and transform scale for both routes. A candidate requires support under the
center and corners, plus full voxel and entity-collider clearance for its body volume. Five positions use at
most 30 voxel rays and five whole-volume calls under the shared query budgets.

For a move, the same private service requires the exact retained fall lease, the rider's official realm
proof, and a geometry continuity provider. It runs support and full clearance again on the native consumption
step. The worker checks the exact continuity proof immediately before stock applies the transform. A later
standing confirmation checks the stock grounded, movement-ready and walkable-contact flags and the current
destination envelope. An asynchronous refusal can advance recovery to the other route within the original
deadline.

Current native clearance, realm proof and fall protection are independent prerequisites. This build needs
a qualified continuity provider for actual moves and a qualified terminal path for mortal boarding. The
native emergency command's obstructed landing does not supply that terminal path.
