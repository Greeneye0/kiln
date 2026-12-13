# Villager walk and travel (dev.33)

Three asks from the dev.33 API building blocks, owned by the `movement` lane:

| Ask | Surface | State |
|---|---|---|
| Q2: read and change the preferred respawn altar | `Players.PreferredRespawnAltar`, `Players.SetRespawnAltar`, `RespawnAltar`, `RespawnChoiceResult` | shipped (static evidence; see "Not observed yet") |
| Q1: start the game's own teleport cast for a player | none | held: no public surface |
| R: a villager walk to a point with a completion (`WalkTo`, planned) | none yet | design only, waits for the villager-hold bug lane |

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

## Villager walk (R): design

Waits for the `b-villager-hold` bug lane (Hold's idle return and leash). The design is in the lane report
(`dev33/out/api-movement/REPORT.md`); the surface it proposes is a villager `WalkTo(point, options)` returning a walk lease with a
`Completion` task and a result.
