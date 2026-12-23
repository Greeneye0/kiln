# Mortal rider recovery in 0.2.0-dev.33.21

The server owns fall protection and recovery, even if the mod that started a ride unloads. A ground
seat can carry a player by default. [Who may ride](#who-may-ride) describes the binding and off switch.
The native attachment service requires the private `kiln.internal.rider_recovery.destinations` v2
table and working fall protection. A failed admission returns `GuardUnavailable`.

## Getting off

A voluntary exit needs the exact rider. It never asks the placement service for a destination.
Once the normal attachment callbacks allow the exit, Kiln revokes drive authority and removes the
relation. A later forced end cannot start placement for that rider. The old `can_place` slot in
the private table is unused by dismounts.

For a forced exit, the first request starts a **five-second deadline** (300 clocks at 60 Hz).
After removal, Kiln tries the following routes in order, with at most one accepted move per route.
A repeated request never extends the deadline.

1. Search for voxel ground under the rider and at 1.6, 2.8 and 4.0 m in four directions.
   The search resumes at the next untested offset if the step runs out of rays.
2. Look straight above a confirmed obstruction or the rider's position, from 0.25 to 2.5 m
   in steps of 0.125 m. A blocked path alone cannot supply an obstruction for this search.
3. Try a nearby stock `PlayerSpawnPoint`. Both the pad and its actual landing offset must be
   within local reach (4.25 m horizontally, from 3.70 m below to 0.75 m above the rider).
   Check the path and recheck the offset before moving.
4. Search again around the rider's current position.

When the routes run out or the deadline arrives, Kiln stops placement, withdraws any outstanding
move and releases the rider in place. It never requires verified ground to let someone off.
A successful remount after detachment also cancels any remaining search, move or retry. Only the
same player, session and body can take over the already armed fall hold. A failed remount leaves it intact.

## Fall protection after release

The hold has two modes. While the rider is carried, Kiln resets their fall record and sets their velocity to zero before
each simulation step; without the second they are flung off. Once they are off with no move coming (they got off, they
were forced off in the air, or a forced exit found no spot in time), what holds them depends on the ride's end. Ordinary
damage applies in both.

**On the ground**, for an ordinary or a forced end, it stays as while they were carried, so they sink slowly. The first of
these ends protection: Kiln confirms they stand, the game reports `Grounded` for 15 consecutive clocks (a quarter second),
300 clocks (five seconds) have passed, even without a removal confirmation, or protection is lost. It covers the drop from
a seat, not a longer fall from a cliff.

**From a creature in the air, and for an exit the mod chose** (since 0.2.0-dev.33.28), only the fall record is reset. The
velocity belongs to the game, zeroed once as they get off, so they can walk in the next step and fall at the game's speed
without fall damage. The first of these ends protection:

- Kiln confirms the rider is standing. The creature just left doesn't count against that, by its generation, so another
  creature that reuses its ID still does.
- For 15 consecutive clocks (a quarter second) the game has them on the ground, in water, climbing or on a hook. Where
  the game's movement results can be read, `Grounded` counts only with ground contact, and contact with any creature that is
  itself in the air doesn't count, the one just left or another, nor with something that hangs on it. Once that creature
  has landed, it counts again.
- 9000 clocks (150 seconds) have passed, even without a removal confirmation. This frees the slot; there are 16. The world
  is 2,560 m high and a player falls at 20 m/s at most, so the longest fall takes 128 seconds.

The forced search and the hold have separate time limits. The hold's timer starts on release in place, or on the first
voluntary request. Death, replacement, disconnect or world stop ends protection immediately. A step in which the second hold
can't protect, because the roster or the fall record can't be read, doesn't end it: the next good step protects the fall
again, and new rides wait until every rider is off.

A forced exit while the creature is in the air is not placed: the rider falls at once, at any height, with the hold above.
A protected fall is harmless, while a placement would hold them still and finds nothing on a steep slope. One look at the
rider's body box comes first, and only a rider with something inside it (a wall, a treetop) is placed. The rider, the
creature just left and its other riders don't count as something inside. A rider who is inside something below the feet of
that creature, because it was upside down just above the ground, is searched a place from the creature's feet: its collider
kept those free, while a search from the rider's own feet would start in the ground. Without an answer within 5 steps the
rider falls.
A step in which no query was free doesn't count towards those 5, for up to 15 more steps. A forced exit on the ground is
placed as described above, with the drop on the ground as its last resort.

`kiln.attachments` `end_as` chooses the exit. A safe fall keeps the falling hold until the rider stands, on the ground too.
A safe fall in the air takes the same look first: a rider who is stuck in something is placed. Letting go never looks and
drops the hold with the detach, so the fall can kill.

## How Kiln checks a destination

Kiln checks each candidate before the simulation step. It spends up to six voxel rays, one
origin scan and one placement volume query.

- Check the route's limits, including the height and column for an escape and the live pad target.
- Exclude the rider's own body and origins. Neither the scanner nor the volume query can distinguish
  the rider from another blocker. Lab measurements put the rider's origins within 0.0625 m of its feet.
- Check support at the center and four corners. For horizontal distances over 0.01 m, also cast a ray
  from 0.5 m above the rider's feet to 1 m above the destination. A solid wall blocks this ray.
  A moving creature does not.
- Check for entity origins in the body box and down to 0.25 m below the feet. A table on the same
  ground escaped the smaller box in the lab.
- Check the volume starting at the first whole 0.5 m voxel cell above the surface. Collider contact
  blocks the move. A clear query in resident terrain means only that Kiln found no contact. The game
  may still be registering shapes. Starting at the feet would also report the terrain, so the origin
  scan and the game's movement checks cover that last part of the body.

The origin scan and placement volume each allow one call per server step across riders. The origin
scanner stops at 65,536 entities or 3 ms. A budget refusal delays the search only until its deadline.
Above that limit a rider may be released in place. Kiln's own recovery queries use owner 0, so they
do not consume the per-mod frame-read budget. A mod calling the same public queries still spends its
own budget and can get `FrameBudget`. The shared ray budget and all phase and world checks still apply.

Lab facts on 27054986 (`out/recovery-terminal/run*-probe.jsonl`): a table spawned next to a standing body is reported by both the origin check and the collider check on the very next step (registration within one step); a body a table is spawned into is lifted onto it by the stock resolver over about 47 steps (0.83 m), and the resolver reports ground above the feet (-0.83 m) from the first step.

An escape or pad search can detect a prop top using a support slab 0.005 to 0.18 m beneath the feet and check the body starting 0.05 m above the feet. The consuming step spends the single placement volume on body clearance. It cannot refresh the slab in that step, so **prop contact alone cannot authorize a move**. Execution requires fresh voxel support. Supporting prop-only destinations would require a combined query and proof that the geometry stayed valid through the stock move.

Kiln submits a candidate to the guarded stock teleport (`kiln.internal.rider_recovery.teleport`)
only if it passed in this step or the previous one. If a delayed support check leaves an older result,
Kiln checks the candidate again. On the step that would move the rider, Kiln repeats the full check
of the body, world, protection and destination. A query budget failure allows up to three retries at
the same destination. All other refusals advance to the next route.

### Same-phase evaluation

The stock teleport program applies the transform during the simulation step. Kiln checks the destination in that step's Pre. At the write the worker requires a matching destination, rider, step and live fall protection reset for that exact step. Geometry can still change between Pre and the stock update. The subsequent standing checks can detect displacement or overlap and trigger bounded recovery. They cannot establish that geometry stayed unchanged throughout the step.

### Native verification after a move

After the stock receipt, the provider verifies the body every step until it has five consecutive clean steps with the body still (within 1 cm), or a failure.
Each step must meet all of these conditions.

- The stock movement resolver reports walkable ground contact, no spheroid or emergency-ground
  collision and no ground above the feet.
- The actor has `Grounded` and is alive.
- The rider is within 0.2 m horizontally, at most 0.25 m below or 0.15 m above the target.
  The resolver lifting the rider out of a prop can fail this check.
- There is no entity origin inside the body above the feet and no solid voxel above the surface cell.

Overlap or displacement fails a move. So does failure to settle within 120 steps, excluding
query-budget waits. The five-second deadline still applies, including to retries and settling.

## Terminal outcomes

- **Standing** means Kiln verified standing at the destination or after a voluntary exit.
- **Ended** means the rider died, left, was replaced or lost the world. Death ends recovery before
  removal confirmation because a respawn can keep the entity, generation and session.
- **LateStanding** means Kiln verified standing after it stopped forced placement.
- **Released** covers ground contact, timeout, loss of protection or a handoff to another ride.
  Only the handoff retains the hold. The old `Stranded` number is reserved and never returned.

If a provider disappears, the recovery service cancels outstanding moves and uses the two static
tables in `kiln.world` to finish existing holds. It cannot admit riders through these saved tables.
A missing service still reports `service-missing` until it returns.

A recovery fault pauses admission only while someone is still on a mount. The server checks again
each Pre. Detached riders no longer count, even while falling or awaiting placement. Look for
`new rides are held until every rider is off` and `every rider is off; new rides re-open` in `kiln.log`.
No restart is required.

## Order of the step

Server Pre opens realm proofs before the teleport guard revalidates a move. Earlier Pre subscribers
can open the same frame on first use. The fall book then arms the rider for that step. Stopping
placement clears the proof before the worker can consume it. With an admission source open, Kiln
requests the guard in the first server Pre and reports `attachments.player` pending until the guard
is ready. With player carry off and no marked lab, recovery leaves the stock program's one REPLACE
slot alone.

## Identity on this build

The realm proof uses `kiln.attachments.open` under `world.entity_incarnation`. An unqualified build
cannot open a key or move a rider. Dedicated builds 27054986, 27235125 and 27410843 and hosted
builds 27234833 and 27410447 have build records for this path. A build record alone does not
establish what a player sees. On an unmarked lab the optional drill can use a direct record check
while attachments are unavailable.

## Who may ride

Admission picks a source once, on the tick thread, and binds the rider's identity to the recovery slot and its fall
hold (`native/services/world/attachment_rider.h`, `rider_identity::AdmittedRider`). Every later check (the recovery's
Pre, the fall hold's validation, the worker's revalidation inside the write) asks only the bound source.

- **Player** (on by default since 0.2.0-dev.33.21). The server's live input session for the slot (kiln.playerstate,
  which reads the game's raw record: InGame, same handle, entity and account as the roster) must match the request's
  world, entity, slot (`connection & 63 == entity - 1`) and player session stamp (`entitystamp::player(connection,
  join step)`), and kiln.players' snapshot must show the same in-game record (`FROM_RECORDS`, same handle and join
  step). The binding keeps the connection, the machine (`peer`; 0 is the local machine of a hosted world) and the join
  step. A disconnect, another join in the slot (a reconnect), or a changed record or machine is `Replaced`: the
  recovery ends, protection is released. A roster or input outage is `Unknown`: carry authority is revoked, nobody is
  moved, and the hold stays bound but cannot arm until the record matches again. The worker check (inside the step's write, off the tick thread) reproduces the stamp from
  the binding and reads only the any-thread roster snapshot.
- **Lab** (the M1 bot-ride qualification). `kiln/data/kiln.world/rider-mortal-admission-lab` existed when kiln.world
  started **and** kiln.labbot is available at admission (kiln.json policy `any` and kiln.net's lab port;
  `deploy-server.sh` installs kiln-labbot only on such a lab). The marker is read once; kiln.labbot is checked on every
  request, so a lab that loses its lab port refuses again. Both root and animated seats require the exact in-game bot.
  The player session, peer, slot, bot ID and join times must keep matching through detachment and recovery. A
  replacement bot cannot inherit another rider's placement or protection.

Order: with the lab source open, a slot kiln.labbot lists with a live bot (connecting through leaving) is admitted
only as that exact bot; a complete bot roster without a live bot in the slot moves on to the player source; a bot
roster or input outage refuses (never falls through). The lab drill opens only the lab source.

Kiln reads `kiln/kiln.json` once when `kiln.world` starts. Set `"riding": {"playerCarry": false}`
to turn off player carry, or since 0.2.0-dev.33.28 `"riding": {"playerFlight": false}` to turn off only flying
seats and take-offs (`creature_control.flight.ridden`); riding on the ground goes on then. Both follow
the same rules: a boolean in the `server` section overrides the one above it for a dedicated server,
the `client` section applies to hosted or solo worlds, and missing settings keep the default.
Invalid JSON or an invalid value produces a warning. A marked lab can still admit its own bots.
An unmarked lab exercises the normal player path.

`attachments.player` (session row): pending until a server world's first Pre decides it, again when the world stops,
and while the stock teleport guard installs; unavailable with `policy` (no source open: player carry off and no
marked lab), `service-missing` (fall protection or destinations provider missing), `symbol-missing` (rider fall
protection unavailable, see `world.rider_fall`) or `faulted` (a recovery fault holds new rides until every rider is
off, then the row turns available again by itself); available otherwise. `RideSeats.Board`
refuses with `ProtectionUnavailable` unless it is available. Admission uses the production identity path: the
request's keys come from `kiln.attachments.open` under the qualified lifetime ledger, and every realm proof takes its
identity from the same service.

## Lab drill

`kiln.internal.rider_recovery.drill` exists only on a lab server (kiln.labbot available: policy `any` and a lab port) when `kiln/data/kiln.world/rider-recovery-drill` is present at start. It starts a core-owned recovery as an admitted ride followed by a forced end would (protection acquired, carry authority revoked, optionally removal confirmed), bypassing only the production admission (its rider is the exact lab bot: the drill's frame opens only the lab source), and exposes repeated exits, the removal confirmation, outcomes, a seam for fixtures, a probe and (at its tail) the recovery token a real ride's rider holds, so a fixture can follow a real exit's outcome. `native/services/world/tests/rider_recovery_lab.cpp` drives it; it is never built by default or staged.

## Examined engine paths

The two dedicated server builds examined were Steam 26430253 and 27054986. The stock `Teleport.ToSpawnPoint` branch composes one of five fixed offsets, indexed by `(riderId - 1) % 5`, on the spawn pad transform. The selector itself makes no occupancy query. On 27054986 the teleport update at RVA `0x92880` calls the offset selector at `0x1662b0`. The optional ground branch calls `0x178a60`, which delegates to a separate grid search with fixed parameters. At `0x92c34` the caller can continue using the original pad after an unsuccessful search. The TeleportCount receipt proves displacement. Full body clearance and destination realm remain unestablished.

The native collider query used by path checks accepts a segment and exits empty below its minimum length. The shape-overlap branch used for combat has a different contract and filter. It needs a dedicated clearance qualification before recovery or boarding can use it.

## Guarding the stock teleport

The internal `kiln.internal.rider_recovery.teleport` service can queue an exact 32.32 destination on qualified
server worlds listed [above](#identity-on-this-build). It installs its stock `teleport` program wrapper on a trusted provider's first readiness
request. The existing public teleport path remains available.

The private component is created with `applied=1`. The engine's stock update queues removal for this value without
moving the body. On the simulation step that would consume it, server Pre checks the live player session and body
generation and asks the landing service to repeat the complete candidate check at the exact target. One worker may
use that proof, only for the exact component bytes and address on a one-row slice. Before enabling the native update,
it rechecks the generation, world and archetype and asks the landing service, lock-free, whether that same step's
revalidation stands and the rider realm is still current. Missing proof, an unrecognized slice or a retired wrapper
leaves the removal branch in effect. Ordinary rows run the original update. A confirmed TeleportCount change records
displacement. Kiln then checks for standing until placement ends.

The same private service resolves the engine-supported alternate's exact spawn pad coordinates from a live
`PlayerSpawnPoint`. It checks the body and pad generations in one server frame. The resolved coordinates
still require a separate realm, grounding and whole-volume check.

## A teleport of a seated rider

In a step of the server the game runs `teleport` first and the seat programs (`server_entity_attachment`,
`server_slot_attachment`, `server_slot_attachment_write`) long after it. A seated rider was teleported and put back on the
creature in the same step, with the teleport used up. Removing the seat's component afterwards comes a step too late.

Kiln lists in Pre the seated riders with a `Teleport` that isn't applied yet (`Lifecycle::leaving`). Its wrap of the
`teleport` program compares `applied` before and after the game's own update. For a rider the game has just moved it
writes a parent that no entity has into the seat's component (`rider_departures.h`). Both seat programs look the parent up
and leave the child where it is if there is none. The next Pre ends the relation as a voluntary exit in the air, whose
recovery never places anybody, and removes the component. A mod that cancels the teleport sets `applied` before the update,
in whatever order the mods' Pre run, so the rider keeps the seat. The game's search for ground at the target also takes
some steps before it applies the teleport.

That parent is id 1023 (`kNobody`). Read on server 27410843 (S) and client 27410447 (C):

- **The lookup** (S `0x6549c0`, C `0x9bbbc0`, one and the same code) hashes the id, tests the slot's bit in a separate bitset
  and compares the id only where that bit is set. No value of an id marks an empty slot, and none is used as an index.
  Behind it are the component lookup (S `0x652750`/`0x6527f0`, C `0x9b9950`/`0x9b99f0`), the record lookup (S `0x6521f0`) and "is
  it there" (S `0x649020`, C `0x9b0220`), which also takes 0 for nobody.
- **Who looks the parent up:** `server_entity_attachment` (S `0x10a950`, C `0x34d360` for the prediction), the compute of all
  `server_slot_attachment` programs (S `0xe5020`, C `0x328440`), `client_entity_attachment` (C `0x309200`) and the compute of all
  `slot_attachment` programs (C `0x3254f0`). Without a parent each goes on to the next child and writes nothing. In the program
  catalog only `player_cooking` lists a seat's component besides these (`ServerSlotAttachment` of another entity), and no code
  of it names that component; its lookups are the ones above. The camera has no program of its own that lists one.
- **0 is no choice for a slot seat:** the slot compute, and `slot_attachment` (C `0x3254f0`), put the child's own record parent in
  its place.
- **Ids that exist:** a player's is `(handle & 0x3f) + 1` (S `0x163f8d`, C `0x3bb43d`). The counter of each storage starts at
  `0x3ff` and is raised first (S `0x5fa839`, `0x628403`; C `0x961d79`, `0x98f603`). An object of a scene cell has the top bit
  ([entity-lifetime.md](entity-lifetime.md)), so `0xffffffff` would be one of cell 2047. Nothing makes 65 to 1023. A client
  keeps the server's ids ([network.md](network.md)).

The game's return home is a teleport too, and must leave a rider on the seat above the top of the world. It is known by
`PlayerState.outsideSafeZoneCountdown`, which has run out when the game starts it, and for 2 seconds after that, because
its action sequence teleports about a second later. A teleport asked for through `kiln.world` counts at any time. Without
the hook on the game's rock check the emergency return below can't be told from fast travel either; then only a teleport
through `kiln.world` takes a rider off the seat.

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

What starts it, read in the code of server 27410843 and client 27410447 (the same code), not measured:
`player_control_not_predicted` (server `0xd1770`, client `0x2e6dd0`) tests every player in every step, without a timer or a
counter. The routine runs in the first step in which the player is ready for gameplay (actor state flag 50), their
`DynamicLocomotion.state` (`+0x59`) is 2, Falling, they have no `Teleport` component, and `world/InsideVoxelCollision` says
yes: one point 1.5 m above the player's `CurrentTransform` (0.9 m when sneaking, sitting, dodging, gliding or under water)
lies in a completely filled voxel cell. About a second later the action sequence adds the `Teleport` component.

A seated rider is neither grounded nor flying, gliding, climbing, on a hook or in water, so they count as falling for the
whole ride. One step with the head in a cliff or under a low ceiling was enough to be taken away. The game's log of the
first real flight shows it twice, right after the creature flew into a cliff.

Since 0.2.0-dev.33.28 `rider_rock_check.cpp` answers no for a player in Kiln's care, and the game's function does not run
(feature `world.rider_rock_check`, function `world.insideVoxelCollision`, hooked when somebody first boards). In care
(`Recovery::in_care`) is everybody with a recovery slot: from boarding, for the whole ride, and once they are off

- until they stand, or for 300 clocks from the request, when Kiln moves nobody (a voluntary exit);
- until they stand on the spot Kiln found, or Kiln stops looking for one, when it does (a forced exit, a safe fall in the
  air). A rider released in the rock then gets the game's rescue, though the fall protection goes on;
- not at all after letting go.

Death, replacement, disconnect and world stop end it at once. The function has one direct caller in each of the eleven
builds checked by `tests/rider_rock_check_sigdb_test.py`. The outside-zone countdown (2.5 seconds) calls the routine from
another place and does not ask it, so it is unchanged for riders.
