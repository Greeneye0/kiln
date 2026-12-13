# Villager walk and travel (dev.33)

Three asks from the dev.33 API building blocks, owned by the `movement` lane:

| Ask | Surface | State |
|---|---|---|
| Q2: read and change the preferred respawn altar | `Players.PreferredRespawnAltar`, `Players.SetRespawnAltar`, `RespawnAltar`, `RespawnChoiceResult` | shipped (static evidence; see "Not observed yet") |
| Q1: start the game's own teleport cast for a player | none | held: no public surface |
| R: a villager walk to a point with a completion | `Villager.WalkTo`, `VillagerWalk`, `VillagerWalkResult`, `VillagerWalkState` | shipped (unit-tested; see "Not observed yet" under R) |

## Respawn altar (Q2)

### What the game keeps

The Flame Altar menu's "Set as preferred spawn altar" (`FlameAltarActionType.SetAsPreferredSpawnAltar`, 3) is handled by
the server program `base_player_action`. After the version check of the player's input and the user group's
CanExtendBase test (the only eligibility test), it reads the altar's `BaseIdComponent.baseId` (16 bytes) and writes them
at offset 0 of `DynamicServerProgress` on the entity `ServerProgressSystem` names. There is one such entity per world, so
the preferred altar is **one value per world**, shared by every player: whoever picks last wins. `home_base` then marks
the altar whose base id equals the value (`ClientBaseIdComponent.isPreferredSpawnAltar`), which is what the menu shows.

A character's own respawn record is a different thing. `player_update_important_locations` posts
`PlayerSpawnInfoChangeEvent` when a player walks into a spawn point's trigger (a shrine's scene id, or a base id with
scene 0), and the handler copies it into the character's record. `Players.RespawnPointOf` reads that record. Nothing in
Q2 reads or writes it.

Finding for integration: `RespawnPointOf` reads the record's scene only. When the record holds a base (scene 0, base id
set) it reports the start location. The resolver that turns the record into a spawn position was not traced, so its
behaviour is unchanged here (see the lane report).

### Contract

`Players.PreferredRespawnAltar() -> RespawnAltar?`: server, tick thread, `[RequiresCapability("players.preferred_altar")]`.
Null when no altar was ever chosen or the progress entity is missing. `RespawnAltar.Altar` is `EntityId.None` (and
`Position` null) when no loaded altar carries the base id now; `BaseId` stays valid across restarts.

`Players.SetRespawnAltar(EntityId player, EntityId altar) -> Task<RespawnChoiceResult>`: server, tick thread,
`[RequiresCapability("players.respawn_choice")]`. In order:

1. no player or altar given, a player not in game, unknown rights or rights without ExtendBase: refused;
2. an entity without a base id (not a Flame Altar, or destroyed) or whose `PlayerSpawnPoint` is not Base: refused;
3. no single progress entity: refused;
4. the gameplay veto (below): refused, `Current` is the altar preferred now;
5. already the preferred altar: Ok, nothing written;
6. the tracked write of the 16 bytes under kiln.players' declared name (`WorldWrites`): a refused write is a refusal,
   nothing changed;
7. after the write: a different server session, a continuation off the tick thread, a failed read back or a different
   value read back gives `Uncertain` with a reason. Ok only when the value read back is the altar's base id.

Ownership and lifetime: no lease, nothing to undo. The value is the game's own (saved and replicated by the game's write
tracking); Kiln keeps no copy, and unloading the mod leaves the choice in place, as the menu does.

### Gameplay veto

Kiln.Players cannot reference Kiln.Gameplay. `managed/services/Kiln.Gameplay/RespawnChoiceVeto.cs` connects
Kiln.Players' internal `RespawnChoiceVeto` seam from a module initializer: a protected object that denies `GameplayActions.Altar` on the
altar, then the zones (at the altar), cancel; `AltarActionEvent` handlers then see the event (`Action = SetAsSpawn`,
`Injected = true`), and one subscribed with `receiveCanceled` may un-cancel it, as for the game's own altar action. While
kiln.gameplay's native service is loaded but the seam is not connected, the change is refused so protections hold.

### Capability rows

| Row | Kind | Class | On when |
|---|---|---|---|
| `players.preferred_altar` | sigdb feature | 1 | `@players/PreferredSpawnAltarWrite` resolves with both fixed constants (16, 16); kiln.world and the reflected `BaseIdComponent.baseId` (16 bytes) and `PlayerSpawnPoint.target` (one byte at 0) are there. Lowered by Kiln.Players otherwise. |
| `players.respawn_choice` | managed row | 4 | `players.preferred_altar`, `players.records`, `gameplay.altar_actions`, `world.tracked_writes`, and kiln.players' tracked write of `DynamicServerProgress` is Ready (at least 16 bytes). Session row while no server world runs. |

Qualified statically on server 27235125 and client 27234833 (`sigdb/symbols/{server,client}.d/respawn-choice.json`).
The client fragment serves a host's server world; a joined client has no server world, so the row stays off there.

### Not observed yet

Never run in a game: the altar menu's mark after a Kiln change, an actual respawn at the chosen altar, persistence after
a restart and the value replicating to joined clients.

### Tests

- `managed/tests/Kiln.Players.Tests/RespawnChoiceTests.cs`: the decision and confirmation logic over a scripted world
  (default, shrine, two bases, already preferred, another character, rights, destroyed altar, veto, refused and
  uncertain writes, cancellation, world replacement, a change before the read back, off the tick thread), the
  reflection layout check and the capability's off reasons.
- `native/services/players/tests/respawn_choice_test.sh` (driver) and `respawn_choice_sigdb_test.py`: the committed
  type and program dumps of both baseline builds; with the static executables, one match on each, the constants, and
  no resolution when the size, the zero offset, the accessor slot or the entity field changes.

## Native teleport cast (Q1): held

The player program `player_control_action_sequence` consumes `PlayerInput.TeleportAction` (target, type, version) when
its version differs from `ServerConsumedPlayerInput`'s, runs the actor-state gates, starts the teleport sequence chosen
by type and stores the target; `actor_teleport` applies the move. Kiln could only start it by writing the input, and a
real client's next input packet carries its own version: an older version would replay that client's previous action.
A safe start needs the sequence table per type, proof of the `actor_teleport` trigger, the client's prediction behaviour
and a completion observer. Only spawn-point targets fit the game's path. Until then `Teleport.To` with
`Abilities.PlaySequence` / `Vfx.PlayOn` is the way to dress a teleport.

## Villager walk (R)

Built on the `b-villager-hold` bug lane (merged into this branch): kiln.creatures' `villager_return_to_post` and the
Hold walk back to a far post. Code: `managed/services/Kiln.Creatures/VillagerWalks.cs`.

### Contract

`Villager.WalkTo(WorldPosition point, double arriveRadius = 1) -> VillagerWalk`: server, tick thread,
`[RequiresCapability("villagers.walk")]`. A point that is not finite or a radius that is not a positive finite number
throws `ArgumentOutOfRangeException`; off the tick thread it throws `InvalidOperationException`. Everything else is an
outcome on `VillagerWalk.Completion` (`VillagerWalkResult`: `State`, `Position`, `Reason`; `Ok` only for `Arrived`).

The walk is a lease on the villager's locomotion: one per villager, bound to the calling mod, the server session, the
villager's entity and roster id and, for a fighter, the fight order object live when it started. While it runs, Follow's
and HoldAt's pumps and the Hold walk back to the post skip him; health, death, downing, combat bookkeeping and timed
expiry run as before. When it ends, the order he had goes on: a Follow, Stay or HoldAt resumes, a Hold walks him back to
its post, a villager with no order returns to his routine. His home, bed, work range and order options are never changed.

Starting, in order: `villagers.walk` off is `Unavailable`; another mod's live walk is `Busy` (the same mod's is
`Superseded` by the new one); not in the world or a different roster id is `Gone`; downed is `Busy`; a fighter needs
`villagers.walk.fighting` (`Unavailable`), no target (`Busy`) and a Hold or Watch order (an Escort or Attack is `Busy`);
a civilian in a task of his own (asleep, seated, eating, talking, on his way to work or bed, waiting for a player) is
`Busy`; already within the radius is `Arrived` at once; more than `Queries.MaxPathDistance` (200 m) away is
`Unreachable` (walks in legs are not built). Otherwise the walk is registered, a civilian gets the hold, and one path
query goes out.

### Drivers

| Who | How | Arrived |
|---|---|---|
| civilian: no fight order, or a calm Watch | kiln.routines' hold with the walk's own reason (`ForWalk`: no roaming, home kept), the private GoTo dispatch HoldAt uses (not the public `GoTo`, which would end his Follow or HoldAt), resent every 4 s while he is not walking; for a point beyond his leash, the walk's own leash layer (`kiln.villagers:walk`), removed once at the end | within `arriveRadius` (3D) |
| fighter: a Hold, or a Watch while alarmed, no target | the game's own ReturnHome walk toward the point through `villager_return_to_post`, every 3 s | within `max(arriveRadius, 2)`: the game stops that walk 1.5 m short |

The path query (the walk profile) decides only what the grid says: `NoStartNode` and `NotLoadedOrUnknown` are `NoGrid`;
`NoPath`, `NoTargetNode` and a route that ends short are `Unreachable`; `OwnerGone` is `Gone`. A query that cannot
answer (refused, timed out after 15 s, search limits) leaves the judgement to the walk: three resends without 1 m of
headway (civilian) or three fighter walks without 1 m nearer are `Stalled`.

### Ends

A walk ends exactly once: the path query is cancelled, the hold reason dropped, the leash layer removed, a fighter's post
walk started again at once, then `Completion` completes. A walk that ends while he walks (cancel, stall) sends a GoTo to
where he stands, unless a Follow, Stay or HoldAt of his steers him again.

| End | When |
|---|---|
| `Canceled` | `VillagerWalk.Cancel` or `Dispose` (off the tick thread: at the next server step), or the mod unloads |
| `Superseded` | a newer WalkTo of the same mod; a public `GoTo`, `Teleport`, `Stay`, `Follow`, `HoldAt` or `Release` on him; a new or ended fight order |
| `Interrupted` | a fight (a target), downing, his Watch alarmed (civilian) or calmed (fighter), a teleport (the engine's counter, or more than 12 m within 2.5 s), the server world stopping or changing |
| `Gone` | despawn, or the entity names another creature |

### Capability rows

| Row | Kind | Class | On when |
|---|---|---|---|
| `villagers.walk` | managed row | 3 | `kiln.creatures`, `villagers.hold` and `queries.path` |
| `villagers.walk.fighting` | managed row | 3 | `villagers.walk`, `villagers.combat` and kiln.creatures' `villager_return_to_post` |

### Not observed yet

Never run in a game: a villager walking around terrain and buildings to a point near a player, no snap home on the way,
the leash layer on a far point, the order he had resuming afterwards (Follow, HoldAt, a Hold's walk back), the fighter
walk stopping at 1.5 m, and what a joined player sees of all of it.

### Not built

Walks of an Escort or Attack order (`Busy`), routes longer than one path query (`Unreachable`), walking a villager out of
a task of his own (`Busy`), and an entity incarnation check (the roster id stands in for it).

### Tests

`managed/tests/Kiln.Creatures.Tests/VillagerWalkTests.cs`: the controller over scripted seams: path answers, arrival,
already there, bad numbers, off, busy states, stalls, the leash layer, supersede and Busy between mods, a late path
answer, public commands, despawn, id reuse, another world, teleports and jumps, mod unload, cancel off the tick thread,
a new walk from the arrival continuation, fighter walks (Hold, Watch, interrupted, superseded, downed, stalled, resumed),
Escort and Attack, and the capability reasons.
