# Villager walk and travel (dev.33)

The server can walk a villager to a point or change the world's preferred Flame Altar. Both APIs work on the
server step of a hosted world. The game's own player teleport cast remains held. See the
[mod examples](../modding/villager-walk-and-travel.md) for usage and cleanup.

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

The existing `RespawnPointOf` reads only the record's scene. A base-only record with scene 0 can appear as the
start location. The game's final spawn-position resolver remains unverified.

### Contract

Both calls require the server tick thread. A missing capability throws `KilnUnavailableException`. Calling off the
tick thread throws `InvalidOperationException`. A client tick in the same process has no server authority.

`Players.PreferredRespawnAltar()` returns a `RespawnAltar` or null without a live server step, a preference or a
readable progress entity. An unloaded or absent altar has `Altar` equal to `EntityId.None` and `Position` null.
The base ID identifies the preference independently of the loaded entity.

`Players.SetRespawnAltar(player, altar)` returns a task with a `RespawnChoiceResult`.

1. Require an in-game player with a known character and the ExtendBase right. Verify a loaded altar with a Base spawn
   point, a finite position for the protection check and exactly one server progress entity.
2. Run the gameplay veto even when the altar is already preferred. The gameplay module must be connected and able
   to check protections at the altar. It checks the protected object and applicable zones by host kind. An injected
   `AltarActionEvent` with action `SetAsSpawn` follows. As with a menu action, a handler subscribed with
   `receiveCanceled` can change the cancellation decision.
3. Refuse recursive changes during that event. Recheck the server session, player connection, character, rights,
   altar and prior preference. The player, altar and progress entity must retain their original generations.
4. Submit the 16-byte base ID to the game's tracked writer, including a choice that still matches the field.
   This preserves the order of requests when a previous writer's mod has unloaded. A matching value at execution
   gives `Unchanged`. Kiln does not edit save files.
   The server step verifies the original progress and altar generations and the preferred ID before returning success.
   Loss of confirmation, a changed world or a conflicting readback yields `Uncertain`. A refused write has a reason.
   On success, `Current` identifies the checked altar. A later getter resolves the shared base ID to a loaded altar.

The return value confirms the server field only. There is no rollback on mod unload. Replication and persistence
through the game's tracking still need live observation.

### Capability rows

| Row | Kind | Class | On when |
|---|---|---|---|
| `players.preferred_altar` | sigdb feature | 1 | `@players/PreferredSpawnAltarWrite` resolves with both fixed constants (16, 16); kiln.world and the reflected `BaseIdComponent.baseId` (16 bytes) and `PlayerSpawnPoint.target` (one byte at 0) are there. Lowered by Kiln.Players otherwise. |
| `players.respawn_choice` | managed row | 4 | `players.preferred_altar`, `players.records`, `characters.id`, `gameplay.altar_actions`, the gameplay protection table, `world.tracked_writes`, `world.ecs_read`, `world.entity_incarnation` and kiln.players’ tracked write of `DynamicServerProgress` is Ready (at least 16 bytes). Session row while no server world runs. |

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

### Contract

`Villager.WalkTo(WorldPosition point, double arriveRadius = 1)` returns a `VillagerWalk`. Call on a server step.
A nonfinite point or a nonpositive or nonfinite radius throws `ArgumentOutOfRangeException`. Calling off the tick
thread throws `InvalidOperationException`. Other outcomes arrive through `Completion`, sometimes immediately.
`VillagerWalkResult.Ok` means `Arrived` and requires actual 3D distance within the requested radius.

A villager has one walk. It belongs to the initiating mod, server session, entity incarnation, roster identity
and current order generation. Another mod cannot take over a walk or pause a different owner's order. Reissuing
an order, even the same record, invalidates the old walk. During a replacement the incoming mod reserves the slot
before the old completion runs. A newer command accepted from a synchronous completion wins. A different mod's
walk gets `Busy`. Events inside an order change also get `Busy` until the command finishes. The displaced walk's
completion runs after that command. A callback for a retired world or entity cannot command its replacement.

Follow, Stay and HoldAt suspend their steering. Timers, target lifetime, health, downing and combat continue.
A timed order can expire. The surviving order becomes eligible to steer again before completion. The walk never
uses a teleport or edits the saved home, bed or order options. On unload, Kiln releases all the mod's walks before
running their completion handlers. It also retires walks on the first idle client tick after losing a hosted
world, even without a stop event. A new server session cannot use an old path answer.

### Movement drivers

- Both drivers require any existing Follow, Stay or HoldAt to belong to the caller, with a live target where
  applicable and no corrective move in flight. WalkTo refuses an occupied worker or competing order with `Busy`.
- A civilian or calm Watch needs an active worker and a hold with NoRoam and KeepHome. Kiln queues an owner-scoped
  GoTo with the worker's entity identity and can retry after 4 seconds. A private range layer extends reach only
  when needed, including when a timed HoldAt expires. A worker may stop short of a small acceptance radius.
- A Hold or an alarmed Watch needs an active enemy brain, a skipped worker, no target or competing guard, and
  the Move and ReturnHome features. Only Idle, WaitAtHome and ReturnHome can take the request. The effective
  home must match the order's post within 5 cm before the first request. An unrelated zone or another activity
  gives `Busy`. The walk suspends returns to the original post for this order generation.
  A private home layer protects the post while the game uses the walk destination as its temporary home zone.
  A separate AI layer limits the requested stopping distance to the smaller of 1.5 m and 75% of the arrival radius.
- The native return call only queues the latest request for that villager. The fighter can give up immediately
  when stuck or unreachable. Kiln checks progress before retrying every 3 seconds. On exit it releases the private
  owner, including pending work. A null destination can cancel any game return, so Kiln only clears an active return
  toward the temporary point while the same order is current and the destination differs from its real post.
  The next Hold or Watch check can then walk back as needed.

### Routes and outcomes

The navigation query checks one walk-profile route within 200 m. The game's worker or enemy path walker does the
steering. Kiln does not replay waypoints. A missing start node gives `NoGrid`. Ambiguous or malformed results give
`Unavailable`. No route, a partial route, unsupported traversal, a missing target node or over 200 m gives
`Unreachable`. A generic refusal (including an unsupported realm) gives `Unavailable`. On a full queue,
a timeout or an exhausted search budget, including the 15-second wait, the driver can try walking and
measure headway. An owner without a legacy SpawnTime marker still needs the server incarnation ledger.

| State | Meaning |
|---|---|
| `Busy` | Another owner, task, target, downing, Escort or Attack prevents starting. |
| `Stalled` | Three progress checks without 1 m of movement for the worker or 1 m closer for a fighter. |
| `Canceled` | Cancel, Dispose or mod unload. Off-thread cancellation takes effect at the next server step. |
| `Superseded` | A new walk, a manual command or an order change took over. |
| `Interrupted` | A fight, alarm transition, downing, worker task, loss of a Follow target, teleport or world change ended the walk. |
| `Gone` | The villager left or the entity ID was reused. |
| `Unavailable` | A required service, hold, range, driver or reliable path check was unavailable. |

A changed teleport counter or a jump over 12 m within 2.5 seconds interrupts before arrival. Ending a walk cancels
its outstanding path in the original mod context, drops its own hold and range and releases its fighter layers.
Kiln withdraws any pending worker destination. If the game already received the command, a stop at the current
position is best effort. A new task takes priority. A replacement GoTo or Teleport supplies its own destination.
A missing worker queue or withdrawal entry disables the walk row. A queue refusal gives `Unavailable`.

### Capability rows

| Row | Inputs |
|---|---|
| `villagers.walk` | `kiln.creatures`, `creatures.commands`, `villagers.hold`, `queries.path`, `world.ecs_read`, `world.entity_incarnation` |
| `villagers.walk.fighting` | `villagers.walk`, `villagers.combat`, the native return-to-post entry |

### Evidence and limits

The controller tests cover path outcomes, lifetime, order replacement, recovery after callbacks, owner cleanup,
stall detection and arrival. The table fixture checks home and radius arguments, queue refusal and release.
TestKit runs the controller over its combat roster with scripted positions and assumed route availability.

Live observation is still needed for terrain, grid coverage, short-radius stops, home and range restoration,
post resumption after combat and appearance to a joined observer. Escort and Attack overrides, longer routes and
pulling workers out of their current tasks remain outside the supported cases.
