# Mortal rider recovery

The native attachment safety provider owns rider recovery independently of the mod that requested the relation. Boarding requires the trusted destination provider (`kiln.internal.rider_recovery.destinations` v2, registered by kiln.world) and working fall protection for that exact player generation, server world and player session. The production provider refuses every mortal admission while the Beta 1 owner decision is pending: no switch on a player's server opens it, and the attachment API reports `GuardUnavailable` for mortal riders, including direct calls from mods.

A forced exit invalidates carry authority immediately and keeps fall protection on the captured rider (L06: the fall state and velocity reset each Pre; ordinary damage still applies). The recovery waits for the attachment service to confirm removal and then works through a bounded ladder of destinations, at most one guarded stock move per rung:

1. Nearby: thirteen candidates on voxel ground around the rider in concentric rings (its own column, then 1.6 m, 2.8 m, and 4.0 m to each side, stepping clear of large mounts' conservative collider reach). Each off-column Nearby candidate also requires a clear horizontal voxel line-of-sight ray from inside the rider's current body to the centre of the destination body so multi-metre rings cannot hop through solid walls (`PathBlocked`, which does not seed `Escape`'s blocker). If `start()`'s ground rays hit the per-step ray budget, probing resumes incrementally from the pending offset on the next step instead of recasting earlier offsets.
2. Escape: straight above whatever blocked the last destination (or the rider's own position), on a 0.125 m grid from 0.25 to 2.5 m. A candidate without voxel support needs a positive collider or voxel contact in the support slab under its feet (0.005 to 0.18 m below them); the slab is deeper than one grid step, so the first heights above a table or crate find its top.
3. Engine destination: the nearest stock spawn pad (`PlayerSpawnPoint`) at the stock landing offset, within 2 km, with the same checks. A pad stands on a platform, so like an escape it may rest on prop support. On the lab world the pad resolves but its stock target has no support within 0.18 m under it (the stock respawn drops the player onto the platform), so this rung refuses there.
4. Nearby again: a fresh search around wherever the rider is now (for example on top of the prop the resolver lifted it onto).

The deadline is 300 clocks of the game's 60 Hz simulation clock (5 s) from the first exit request; a repeated exit cannot extend it. A move accepted before the deadline may still settle or fail within a 60-clock grace. A voluntary exit starts only when the provider's look ahead finds ground beside the rider now (the rays the Nearby search starts from; nothing is submitted or kept); otherwise the rider keeps its seat and may ask again. From there it is placed exactly like a forced exit, with the full checks and the same ladder. A voluntary exit is never taken to an engine destination or an escape. The recovery's move count is the number of accepted rungs, at most four: each submitted one guarded move, and a move refused at its final revalidation still counts but displaced nothing, so displacements never exceed it. Same-destination resubmissions after a budget refusal stay inside their rung (at most three each).

## Checks, the move and verification

A candidate check spends at most six voxel rays (five support rays plus one horizontal voxel line-of-sight ray for Nearby), one origin scan and one placement volume query, and runs on the server tick in Pre:

- the route invariant (Euclidean nearby horizontal radius `4.25 m`, escape column and height, the pad's current stock target);
- the rider's current body must not overlap the candidate's, and the candidate's origin box must not hold the rider's own origins (within 0.0625 m of its feet, lab-measured): the integrated origin check (`placement_origins_by`, the reviewed kiln.world scanner) and the placement volume take no exclusions on this build, so they cannot tell the rider from a blocker;
- voxel-ray support under the centre and four corners;
- for Nearby (both `can_place` and `full_check`), a horizontal voxel line-of-sight ray from `(at.x, at.y + 0.5, at.z)` to `(feet.x, feet.y + 1.0, feet.z)` whenever horizontal distance exceeds `0.01 m` (refusing solid walls with `PathBlocked` while remaining transparent to dynamic creature/mount colliders);
- no entity origin in the body box extended 0.25 m below the feet: a prop standing on the same ground has its origin at the surface, under the candidate's feet (lab: the body box alone missed a table there);
- one placement volume from the first whole 0.5 m voxel cell above the surface: any positive collider contact blocks; a resident negative is accepted as "no known contact" (shape registration is not qualified on this build); the surface cell itself is always partly filled (the query reports it only as uncertain) and a collider box that starts at the feet reports the terrain (lab), so the lowest part of the body is covered by the origin check and the native verification instead.

The kiln.queries origin scan and placement volume each allow one call per authoritative step for the whole process, so the provider checks one candidate per step and retries on a budget refusal. The origin scan also refuses while the server world holds more than 65,536 entities (`kMaxRecords` in `placement_origins_scan.h`; it was 16,384 until a lab reached 22k entities right after a bot spawned). The provider waits on that refusal instead of rejecting the candidate; the deadline bounds the wait, and a rider still unplaced then is Stranded with fall protection until it stands (LateStanding). A world that stays above the 65,536-entity limit leaves every forced recovery Stranded: that limit belongs to the scanner. Kiln's own rider-recovery safety queries (voxel rays, placement origin scans and placement volume checks in `rider_landing.cpp`) call `kiln.queries` with owner 0, exempting them from the Gate's per-owner frame-read budget (including the operator opt-in strict mode, kiln.json `"gate": {"frameBudget": {"hard": true}}`, 20,000 reads per owner per step) so forced recovery and LateStanding never strand on worlds above 20k entities or under a lowered strict limit. Mod-initiated `kiln.queries` calls (`ray_voxels_by`, `placement_origins_by`, `placement_volume_by`) still pass the calling mod's owner and remain strictly charged and refused with `FrameBudget` when over budget. Every other bound still applies to rider recovery (the 65,536 entity cap, the 3 ms scan deadline, the one-per-step origin scan and placement volume quotas, the shared ray budget, and all phase/thread/world-safe checks), and `rider_landing` retains its defensive `Pending` wait if `FrameBudget` is ever returned.

Lab facts on 27054986 (`out/recovery-terminal/run*-probe.jsonl`): a table spawned next to a standing body is reported by both the origin check and the collider check on the very next step (registration within one step); a body a table is spawned into is lifted onto it by the stock resolver over about 47 steps (0.83 m), and the resolver reports ground above the feet (-0.83 m) from the first step.

A candidate resting on a prop (an escape onto a table, a pad) checks colliders from 0.05 m above its feet, so the supporting top itself is not a contact; the support slab proves the contact below and the native verification reports any ground more than 0.05 m above the feet.

A passing candidate is submitted to the guarded stock teleport (`kiln.internal.rider_recovery.teleport`). In the Pre of the step that consumes it, the same complete check runs again against the exact body, realm, protection and destination; the worker then accepts only that step's proof immediately before the stock write. A move refused because a query had no budget in that step (the origin scan's time budget or entity limit, a per-step quota) did not find the destination blocked: the same destination is checked and resubmitted, up to three times, without spending a rung. Any other refusal takes the next rung. A move is submitted only with a complete check of that step or the step before; a candidate whose prop-support slab answer came later (the placement volume is one call per step for the whole process) is checked again in full instead of being resubmitted with the stale check.

### Same-phase evaluation

The brief asked first for the final revalidation and the relocation in the same world-safe phase. The stock teleport applies the transform inside the simulation step (the worker slice of the stock Teleport update), and a player's transform cannot be written in Pre without reimplementing the engine's teleport (TeleportCount, LastTransform and the client's acceptance of the snap). Kiln does not hard-code that engine behaviour. The final revalidation therefore runs in the Pre of the consuming step, and the remaining window (later Pre subscribers, programs that run before the stock Teleport update in the same step) is closed by native verification after the move with bounded retries. The exclusive-parcel design of the earlier study stays the fallback only if that verification cannot detect an overlap.

### Native verification after a move

After the stock receipt, the provider verifies the body every step until it has five consecutive clean steps with the body still (within 1 cm), or a failure:

- the stock movement resolver's own results: result present, ground contact, walkable ground, no spheroid collision, no emergency-ground collision, no ground above the feet;
- actor Grounded and not Dead;
- within 0.2 m horizontally and 0.25 m below / 0.15 m above the target (the resolver lifting a body out of a prop fails it);
- no entity origin in the body above the feet, and no solid voxel cell above the surface cell.

A positive overlap, displacement or a lift fails the move and takes the next rung, rising above the failed destination. Not settling within 120 steps also fails it; steps a query budget held the verification back (below) do not count, and the core's settle grace bounds them.

## Terminal outcomes

- **Standing**: native verified standing at a Kiln-checked destination. Protection released.
- **Ended**: the exact player died, left, was replaced, or the world stopped. Protection released; the next life or session never inherits anything. A death ends the recovery even before the attachment confirms the removal: a respawn keeps the entity, generation and session, so a recovery kept open would carry its protection and moves into the next life.
- **LateStanding**: placement was exhausted (or the deadline passed) but the rider later verified standing where it was, without a move. Protection released; reported as a recovery failure.
- **Stranded**: placement exhausted or the deadline passed while the exact rider lives and is not standing. The provider is told at once: it drops its search and any same-destination resubmission, and a move still in flight is refused at its final revalidation (or, in that step, by the worker). Kiln never moves it again, keeps only fall protection (ordinary damage applies) until LateStanding or Ended, and seals new mortal admissions for the rest of the server session.

## Order of the step

kiln.world's server Pre opens the rider realm proofs for the step before the teleport guard runs, so the final revalidation in the consuming step can use them (the dedicated fixture found the opposite order refusing every guarded move with `RealmUnavailable`). Earlier Pre subscribers (such as chat commands, net messages, or tick hops asking for a voluntary exit before kiln.world's own Pre runs) open the same Pre frame on first `resolve()` once `kiln.window_clock` is in `KILN_WINDOW_PRE` and the server step is live, and kiln.world's Pre preserves proofs already published for that step. The stock teleport guard installs its program wrap on first use and is ready one step later; the first admission after a server start would therefore be refused once (safe). It is not installed when the service starts: the wrap needs the stock program's index in the world's program directory, which exists only once a server world runs, and it activates at the next Pre. Installing it at world start today would take the one REPLACE slot of the stock teleport program on every server and route every stock teleport through the guard while no rider can be admitted. When mortal admission opens, install it in the first server Pre.

## Identity on this build

The realm proof takes the rider's identity from `kiln.attachments.open`. While the entity lifetime hold keeps kiln.attachments closed (open answers UNAVAILABLE on 27054986), no proof can be published and every guarded move is refused: on a player's server the recovery would end Stranded without moving anyone. That cannot happen today, because mortal admission is refused. The lab drill installs a direct player-record check that stands in only for that refusal.

## Lab-only mortal admission

The M1 bot-ride qualification needs admitted mortal riders on a dedicated lab. The production provider opens admission
only when `kiln/data/kiln.world/rider-mortal-admission-lab` existed when kiln.world started **and** kiln.labbot is
available at the admission (kiln.json policy `any` and kiln.net's lab port; `deploy-server.sh` installs kiln-labbot only
on such a lab). The marker is read once; kiln.labbot is checked on every request, so a lab that loses its lab port
refuses again. A player's server has no kiln.labbot and refuses every mortal rider, as before. With the marker present
the stock teleport guard is installed in the first server Pre, so the first admission after a start is not refused;
without it nothing touches the stock teleport program. Admission uses the production identity path: the request's
keys come from `kiln.attachments.open` under the qualified lifetime ledger, and when the marker is present the lab
drill does not install its player-record stand-in, so every realm proof takes its identity from the same service.

## Lab drill

`kiln.internal.rider_recovery.drill` exists only on a lab server (kiln.labbot available: policy `any` and a lab port) when `kiln/data/kiln.world/rider-recovery-drill` is present at start. It starts a core-owned recovery as an admitted ride followed by a forced end would (protection acquired, carry authority revoked, optionally removal confirmed), bypassing only the production admission refusal, and exposes repeated exits, the removal confirmation, outcomes, a seam for fixtures, a probe and (at its tail) the recovery token a real ride's rider holds, so a fixture can follow a real exit's outcome. `native/services/world/tests/rider_recovery_lab.cpp` drives it; it is never built by default or staged.

## Examined engine paths

The older and current dedicated server builds examined were Steam 26430253 and 27054986. The stock `Teleport.ToSpawnPoint` branch composes one of five fixed offsets, indexed by `(riderId - 1) % 5`, on the spawn pad transform. The selector itself makes no occupancy query. On 27054986 the teleport update at RVA `0x92880` calls the offset selector at `0x1662b0`. The optional ground branch calls `0x178a60`, which delegates to a separate grid search with fixed parameters. At `0x92c34` the caller can continue using the original pad after an unsuccessful search. The TeleportCount receipt proves displacement. Full body clearance and destination realm remain unestablished.

The native collider query used by path checks accepts a segment and exits empty below its minimum length. The shape-overlap branch used for combat has a different contract and filter. It needs a dedicated clearance qualification before recovery or boarding can use it.

## Guarding the stock teleport

The internal `kiln.internal.rider_recovery.teleport` service can queue an exact 32.32 destination on the verified
27054986 dedicated server. It installs its stock `teleport` program wrapper on a trusted provider's first readiness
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
