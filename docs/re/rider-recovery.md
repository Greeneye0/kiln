# Mortal rider recovery

The native attachment safety provider owns rider recovery independently of the mod that requested the relation. Boarding requires the trusted destination provider (`kiln.internal.rider_recovery.destinations` v2, registered by kiln.world) and working fall protection for that exact player generation, server world and player session. Since 0.2.0-dev.33.21 the production provider admits real players (player carry, on by default; a server's `kiln.json` `"riding": {"playerCarry": false}` turns it off) and, on a marked lab, kiln.labbot bots ([Who may ride](#who-may-ride)). A rider that is not admitted gets `GuardUnavailable` from the attachment API, including direct calls from mods, and the `attachments.player` capability row says why no rider can be admitted now.

A forced exit invalidates carry authority immediately and keeps fall protection on the captured rider (L06: the fall state and velocity reset each Pre; ordinary damage still applies). The recovery waits for the attachment service to confirm removal and then works through a bounded ladder of destinations, at most one guarded stock move per rung:

1. Nearby: thirteen candidates on voxel ground around the rider in concentric rings (its own column, then 1.6 m, 2.8 m, and 4.0 m to each side, stepping clear of large mounts' conservative collider reach). Each off-column Nearby candidate also requires a clear horizontal voxel line-of-sight ray from inside the rider's current body to the centre of the destination body so multi-metre rings cannot hop through solid walls (`PathBlocked`, which does not seed `Escape`'s blocker). If `start()`'s ground rays hit the per-step ray budget, probing resumes incrementally from the pending offset on the next step instead of recasting earlier offsets.
2. Escape searches straight above the last confirmed obstruction or the rider's own position, from 0.25 to 2.5 m in 0.125 m steps. A blocked path, missing ground, unsupported destination or changed route cannot seed this search.
3. The engine destination uses a stock spawn pad (`PlayerSpawnPoint`) and its stock landing offset within 2 km. A closer invalid pad does not hide a valid one. A pad above a platform still needs fresh voxel support at the destination. In the earlier lab world the stock target was above its support, so the move was refused.
4. Nearby again: a fresh search around wherever the rider is now (for example on top of the prop the resolver lifted it onto).

The first exit starts a 300-clock deadline (5 seconds at 60 Hz). Repeated requests cannot reset the deadline. A move accepted before the deadline has up to 60 more clocks to settle. A voluntary exit (the player gets off) needs only the exact admitted rider: since 0.2.0-dev.33.21 there is no ground check, no search and no move, so the rider gets off where it is, wherever it is. Fall protection covers the drop from the mount until the rider verifies standing, or until the game itself has had it on the ground (the actor's Grounded flag, no Kiln check of that ground) for 15 clocks (a quarter second), or, when the game never reports ground (deep water, say), until 300 clocks (5 seconds) after the exit once it is off the mount (at the latest the deadline plus those 300 clocks). Protection holds the rider's velocity, so it floats down slowly (about 0.4 m/s in the lab, `out/riding-players/lab-run11`); ending it only on the ground keeps a seat-height drop covered, and the player can move as soon as it ends. A voluntary exit never moves the rider and never holds new rides. The same player can board again at once: the new ride takes over from the landing one. A forced end after the player chose to get off (the mount dies, the owner unloads) does not start placement for it. Only forced exits use the ladder below. A forced exit with no spot by the deadline (or with the ladder used up, or an identity Kiln cannot confirm) is released where it is, like a normal dismount: no further move, the same fall protection for the drop, and nothing holds the rider or anyone's rides. Each rung accepts at most one move, including moves refused at final revalidation. A budget refusal allows up to three retries of the same destination within that rung.

## Checks, the move and verification

A candidate check spends at most six voxel rays (five support rays plus one horizontal voxel line-of-sight ray for Nearby), one origin scan and one placement volume query, and runs on the server tick in Pre:

- the route invariant (Euclidean nearby horizontal radius `4.25 m`, escape column and height, the pad's current stock target);
- the rider's current body must not overlap the candidate's, and the candidate's origin box must not hold the rider's own origins (within 0.0625 m of its feet, lab-measured): the integrated origin check (`placement_origins_by`, the reviewed kiln.world scanner) and the placement volume take no exclusions on this build, so they cannot tell the rider from a blocker;
- voxel-ray support under the centre and four corners;
- for Nearby (both `can_place` and `full_check`), a horizontal voxel line-of-sight ray from `(at.x, at.y + 0.5, at.z)` to `(feet.x, feet.y + 1.0, feet.z)` whenever horizontal distance exceeds `0.01 m` (refusing solid walls with `PathBlocked` while remaining transparent to dynamic creature/mount colliders);
- no entity origin in the body box extended 0.25 m below the feet: a prop standing on the same ground has its origin at the surface, under the candidate's feet (lab: the body box alone missed a table there);
- one placement volume from the first whole 0.5 m voxel cell above the surface: any positive collider contact blocks; a resident negative is accepted as "no known contact" (shape registration is not qualified on this build); the surface cell itself is always partly filled (the query reports it only as uncertain) and a collider box that starts at the feet reports the terrain (lab), so the lowest part of the body is covered by the origin check and the native verification instead.

The kiln.queries origin scan and placement volume each allow one call per authoritative step for the whole process, so the provider checks one candidate per step and retries on a budget refusal. The origin scan also refuses while the server world holds more than 65,536 entities (`kMaxRecords` in `placement_origins_scan.h`; it was 16,384 until a lab reached 22k entities right after a bot spawned). The provider waits on that refusal instead of rejecting the candidate; the deadline bounds the wait, and a rider still unplaced then is released where it is with fall protection for the landing (LateStanding or Released). A world that stays above the 65,536-entity limit releases every forced exit where it is: that limit belongs to the scanner. Kiln's own rider-recovery safety queries (voxel rays, placement origin scans and placement volume checks in `rider_landing.cpp`) call `kiln.queries` with owner 0, exempting them from the Gate's per-owner frame-read budget (including the operator opt-in strict mode, kiln.json `"gate": {"frameBudget": {"hard": true}}`, 20,000 reads per owner per step) so forced recovery and LateStanding never stall on worlds above 20k entities or under a lowered strict limit. Mod-initiated `kiln.queries` calls (`ray_voxels_by`, `placement_origins_by`, `placement_volume_by`) still pass the calling mod's owner and remain strictly charged and refused with `FrameBudget` when over budget. Every other bound still applies to rider recovery (the 65,536 entity cap, the 3 ms scan deadline, the one-per-step origin scan and placement volume quotas, the shared ray budget, and all phase/thread/world-safe checks), and `rider_landing` retains its defensive `Pending` wait if `FrameBudget` is ever returned.

Lab facts on 27054986 (`out/recovery-terminal/run*-probe.jsonl`): a table spawned next to a standing body is reported by both the origin check and the collider check on the very next step (registration within one step); a body a table is spawned into is lifted onto it by the stock resolver over about 47 steps (0.83 m), and the resolver reports ground above the feet (-0.83 m) from the first step.

An escape or pad search can detect a prop top using a support slab 0.005 to 0.18 m beneath the feet and check the body starting 0.05 m above the feet. The consuming step spends the single placement volume on body clearance. It cannot refresh the slab in that step, so **prop contact alone cannot authorize a move**. Execution requires fresh voxel support. Supporting prop-only destinations would require a combined query and proof that the geometry stayed valid through the stock move.

A passing candidate is submitted to the guarded stock teleport (`kiln.internal.rider_recovery.teleport`). In the Pre of the step that consumes it, the same complete check runs again against the exact body, realm, protection and destination; the worker then accepts only that step's proof immediately before the stock write. A move refused because a query had no budget in that step (the origin scan's time budget or entity limit, a per-step quota) did not find the destination blocked: the same destination is checked and resubmitted, up to three times, without spending a rung. Any other refusal takes the next rung. A move is submitted only with a complete check of that step or the step before; a candidate whose prop-support slab answer came later (the placement volume is one call per step for the whole process) is checked again in full instead of being resubmitted with the stale check.

### Same-phase evaluation

The stock teleport program applies the transform during the simulation step. Kiln checks the destination in that step's Pre. At the write the worker requires a matching destination, rider, step and live fall protection reset for that exact step. Geometry can still change between Pre and the stock update. The subsequent standing checks can detect displacement or overlap and trigger bounded recovery. They cannot establish that geometry stayed unchanged throughout the step.

### Native verification after a move

After the stock receipt, the provider verifies the body every step until it has five consecutive clean steps with the body still (within 1 cm), or a failure:

- the stock movement resolver's own results: result present, ground contact, walkable ground, no spheroid collision, no emergency-ground collision, no ground above the feet;
- actor Grounded and not Dead;
- within 0.2 m horizontally and 0.25 m below / 0.15 m above the target (the resolver lifting a body out of a prop fails it);
- no entity origin in the body above the feet, and no solid voxel cell above the surface cell.

A positive overlap, displacement or a lift fails the move and takes the next rung, rising above the failed destination. Not settling within 120 steps also fails it; steps a query budget held the verification back (below) do not count, and the core's settle grace bounds them.

## Terminal outcomes

- **Standing**: native verified standing at a Kiln-checked destination, or where the rider got off after a voluntary exit. Protection released.
- **Ended**: the exact player died, left, was replaced, or the world stopped. Protection released; the next life or session never inherits anything. A death ends the recovery even before the attachment confirms the removal: a respawn keeps the entity, generation and session, so a recovery kept open would carry its protection and moves into the next life.
- **LateStanding**: a forced exit found no spot in time (or used up the ladder), and the rider, released where it was, verified standing there without a move. Protection released; reported as a recovery failure.
- **Released**: the rider is off with no move coming (it got off, or a forced exit was released where it is) and the game had it on the ground for 15 clocks without a verified stand, or it stayed off the ground for 300 clocks after it was off (at the latest the deadline plus 300 clocks after the exit), or its fall protection was lost. When placement stops the provider is told at once: it drops its search and any same-destination resubmission, and a move still in flight is refused at its final revalidation (or, in that step, by the worker). Protection released; the game handles the rest, as after a normal dismount. Nothing holds the rider or new rides. Before 0.2.0-dev.33.21 a forced exit without a spot was **Stranded** instead: it kept fall protection until it stood, and new mortal admissions were sealed for the rest of the server session.

A **recovery fault** (fall protection lost during a recovery, or the recovery provider lost while anyone rides) revokes carry authority and holds new rides until every rider is off. Then riding re-opens by itself, with no restart. kiln.log says both: `new rides are held until every rider is off` when it seals, and `every rider is off; new rides re-open` when it re-opens. Before 0.2.0-dev.33.21 a fault held new rides until the process restarted.

## Order of the step

kiln.world's server Pre opens the rider realm proofs for the step before the teleport guard runs, so the final revalidation in the consuming step can use them (the dedicated fixture found the opposite order refusing every guarded move with `RealmUnavailable`). Earlier Pre subscribers (such as chat commands, net messages, or tick hops asking for a voluntary exit before kiln.world's own Pre runs) open the same Pre frame on first `resolve()` once `kiln.window_clock` is in `KILN_WINDOW_PRE` and the server step is live, and kiln.world's Pre preserves proofs already published for that step. The stock teleport guard installs its program wrap on first use and is ready one step later; the first admission after a server start would therefore be refused once (safe). It is not installed when the service starts: the wrap needs the stock program's index in the world's program directory, which exists only once a server world runs, and it activates at the next Pre. With a rider source open (player carry, or a marked lab) kiln.world installs it in the first server Pre, so the first admission after a start is not refused; `attachments.player` stays pending until it is ready. With player carry off and no marked lab nothing touches the stock teleport program, so such a server keeps the program's one REPLACE slot and its stock teleports unguarded.

## Identity on this build

The realm proof takes the rider's identity from `kiln.attachments.open`, backed by the qualified entity lifetime ledger (`world.entity_incarnation`, qualified on dedicated servers 27054986 and 27235125 and hosted server worlds on 27234833). On any unqualified build or client where the entity lifetime hold keeps `kiln.attachments` closed (`open` answers `UNAVAILABLE`), no proof can be published and every guarded move is refused. No player can be carried there either: the same hold keeps `attachments.root` and `attachments.slot` unavailable, so no ride starts and there is nothing to recover. Without the mortal-admission lab marker, the lab drill installs a direct player-record check that stands in only while `kiln.attachments` is held (lab only; `kiln.labbot` must be available).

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
  moved, protection stays. The worker check (inside the step's write, off the tick thread) reproduces the stamp from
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

Player carry is read once, from `<game>/kiln/kiln.json` when kiln.world starts: top-level `"riding": {"playerCarry":
false}` turns it off, and a `"server"` or `"client"` section's `"riding"` replaces it on that side (the server world
runs in the dedicated server, or in the host's game client for a hosted or local world). A wrong type or an unreadable
file keeps the default (on) and says so in kiln.log. It is a server owner's setting, not a Kiln limit and not the
client gate (`kiln_caps.h`: the gate stays the only "off until the game test" switch).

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
server worlds (dedicated 27054986 or 27235125, hosted 27234833). It installs its stock `teleport` program wrapper on a trusted provider's first readiness
request. The existing public teleport path remains available.

The private component is created with `applied=1`. The engine's stock update queues removal for this value without
moving the body. On the simulation step that would consume it, server Pre checks the live player session and body
generation and asks the landing service to repeat the complete candidate check at the exact target. One worker may
use that proof, only for the exact component bytes and address on a one-row slice. Before enabling the native update,
it rechecks the generation, world and archetype and asks the landing service, lock-free, whether that same step's
revalidation stands and the rider realm is still current. Missing proof, an unrecognized slice or a retired wrapper
leaves the removal branch in effect. Ordinary rows run the original update. A confirmed TeleportCount change records
displacement; the recovery provider still verifies standing natively before it releases fall protection.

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
