# worldState: the running world through the Gate

Since 0.2.0-dev.32 round 3 (lane G9). The Gate's instance registry of the running server world: its live values and the
actions that change it, owned by the mod that asks, journaled, reverted when the mod goes (unless it chose keep), and in
Conflicts. Schema: `schema/registry/worldState.json` (fields, holds, actions); generated page:
`docs/kiln/modding/registries/worldState.md`; the Gate itself: `docs/kiln/services/gate.md`.

## For mods (Kiln.Gate, experimental KILNX032)

```csharp
Gate.Write(WorldState.TimeOfDay, GateKey.World, 13.5 * 3600);           // 13:30, once: the clock carries on from it
using var stop = Gate.Hold(WorldState.TimeScale, GateKey.World, GateHoldKind.Pin, 0.0);   // the sun stands still
Gate.Write(WorldState.Weather.Layer0, GateKey.World, rainIndex);         // an index of Time.WeatherPhenomena, -1 = clear
Gate.Write(WorldState.Settings.EnemyDamageFactor, GateKey.World, 2.0);   // a world setting, sent to every player
var t = Gate.Act(WorldState.Spawn(GateKey.World, "Enemy_Wolf", new Vector3(10, 50, -20)));
var r = await t.ResultWithReceipt();                                       // r.Receipt: {"entity": "e:4711"}
```

| Field | What | Holds |
|---|---|---|
| `timeOfDay` | seconds after midnight (a write jumps forward to that time; wraps into one day) | none: pin `timeScale` at 0 to stop the sun |
| `timeScale` | the day/night clock's speed (0 stopped, 1 normal, up to 1000) | pin, inline: the game's own speed changes (sleeping) are refused while held. A write without a hold lasts until the game's sleep program runs next (about a step) and does not come back after a hold |
| `dayLength`, `nightLength`, `isDay` | read-only views of the clock | |
| `weather.layer0` .. `layer15` | the phenomenon a weather layer runs (table index, -1 nothing); layers the build lacks are refused | pin, inline: every time the game rolls the layer it starts the pinned one again |
| `settings.<name>` | the world settings of enshrouded_server.json: 38, and 37 since game build 1313305, where `fishingDifficulty` became each player's own choice (no Kiln limits: owner-calls) | pin/min/max/range (numbers), pin (bools, options), checked every step |
| `flameLevel` | the Mother Flame's level (applied by kiln.knowledge's program in the next step; CLAMPED when the game's formula limits it) | none |

Actions: `spawn` (kiln.spawn: a template at a position; receipt `entity`), `destroy` (any non-player entity), `build` (a prop
the way the building helper places it; receipt `entity`), `terrain` (a voxel shape edit: dig, add, flatten, smooth, paint,
replace; receipt `cellsChanged`, `blocksWritten`). An optional argument sent as `null` is left out. A spawn's template is
looked up in kiln.spawn's catalog inside the Gate turn; a name the catalog lacks may be a template the engine registered
since the catalog last read the engine's list (a kiln.gamedata clone), so when that read is due (5 s after the last) the
spawn answers PENDING and kiln.spawn reads the list in its own Pre, outside the turn (over 100 ms for the game's 12,269
templates), then spawns it or refuses it `gate:no_key`; within those 5 s an unknown name is refused at once.

Noted actions (their Gate forms ship unproven, refused `gate:unproven`; the old calls are counted per (action, mod) in the
Gate's action records and Conflicts): `zone` (kiln.gameplay zones: an owned rule table, gone with its mod), `spawnRule`
(natural-spawn replacement rules: owned; lane G11's spawns registry takes them over), `offer` (interaction offer
components), `inject` (request events), `craft` and `collect` (kiln.stations submit and collect), `craftSource` (crafting
sources added or removed).

**Per-call decisions are event writes** (owner decision 4, lane G10's writers, `native/core/src/gate_events.h`):

| Kind | Fields | Who writes |
|---|---|---|
| `event:Gameplay` | `craft`, `interact`, `loot`, `pickup`, `build`, `teleport`, `spawn`, `entity`, `discard`, `transfer`, `containerOp`, `altar` (bool: a subscriber's cancel or allow; the last three are 31.33's item transfers, container actions and Flame Altar actions), `zone` (int: a zone's denials, counted lock-free on the game's threads and flushed at the next Pre) | the subscriber's owner; the zone's owner |
| `event:Station` | `craftStock`, `fill`, `respecStock`, `buildStock`, `lockStock` (int: an answer Kiln gave the game's own query that changed what it counts) | kiln.items: each row is the server's sum of the bag, the base, the opted-in stations and every mod's linked sources, no one mod's (Kiln.Blocks sends it to the client); the mods' own part is counted as `craftSource` under each mod |

The decisions are applied exactly as before (D5); the Gate counts them per (event field, mod) and who overrode whom.

**The old APIs stay** (owner decision 6) and keep their numbers: `Time.Set`, `Time.SetSpeed`, `Time.SetCycle`,
`Time.SetWeather`/`ReleaseWeather`, `Settings.Set`/`Reset`, `WorldProgress.SetFlameLevel`, `Spawn.*`, `Build.*`, `Terrain.*`
write at once as before, for mods of both generations. The Gate's journal and records name the calling mod (a native
caller of a member without an owner counts under the service itself: kiln.spawn, kiln.build, ...): a value setter
is a journaled one-time write (reverted when the mod is removed if the field still holds its value), an action is counted
per (action, mod) in Conflicts and never reverted (lane G10's rule). Only `Kiln.Gate` writes wait for the Gate's turn.

**Two stacks:** a Gate pin (a mod built for the Gate) sits above the old service holds of older mods: `Time.SetSpeed`'s
hold and `Time.SetWeather`'s held layers lie beneath a pin of `timeScale` or `weather.layer<N>`; when the pin goes, the old
hold comes back (the newest one, where several mods hold: [time.md](time.md)). A write under a hold answers CLAMPED with the
holder named.

**Multiplayer:** worldState is server-owned. The game sends the clock, the weather and the settings to every player
itself; a joined client's write is refused `gate:server_owned` unless a server mod accepts the request (lane G1b's
channel).

**Saves:** holds of `timeScale` and `settings.*` and the journal records of `settings.*` and `flameLevel` are saved with
the world (lane G1b's `gate/worldState` bundle, key `world`). Weather and the time of day are session-only (the game rolls
weather anew after a restart; the time of day moves every step).

## kiln.internal.worldstate (Kiln-internal)

`native/services/time/include/kiln_worldstate.h`, v1. The Gate takes one binder kind per registry name, and worldState's
fields live in five services. kiln-time.dll hosts the one kind (`native/services/time/world_state.cpp`: every field of
the schema from `gate_schema.g.h`, and the actions' `kiln::gate::actions::Table`) and publishes this table; each service
attaches the part it serves:

| Part (prefix or field) | Service | File |
|---|---|---|
| `timeOfDay`, `timeScale`, `dayLength`, `nightLength`, `isDay`, `weather.` | kiln.time | native/services/time/time.cpp |
| `settings.` | kiln.settings | native/services/settings/settings.cpp |
| `flameLevel` | kiln.knowledge | native/services/quests/flame.cpp |
| `spawn`, `destroy` | kiln.spawn | native/services/spawn/spawn.cpp |
| `build`, `terrain` | kiln.build | native/services/build/build.cpp |
| (noted only) `zone`, `spawnRule`, `offer`, `inject` | kiln.gameplay | native/services/gameplay/gameplay.cpp |
| (noted only) `craft`, `collect`, `craftSource` | kiln.stations | native/services/items/stations.cpp |

- `attach(service, part)`: the part serves every field starting with its prefix (`settings.`) or equal to it; `bind` gives
  the part's own id per field (NOT_FOUND leaves a field unserved). One part per field. A field no part serves is unmapped
  on the Gate with the reason `gate:no_binder: worldState.<field> is served by <service>, which is not loaded`, so writes
  are refused at once; attaching gives the field its schema mapping back, `detach` takes it away again.
- `read`/`write`/`action` run where the Gate calls the kind (the server world's thread, at the turn or the hold point),
  with the Gate's `KilnGateBindWrite` (field = the part's id). Actions get their arguments already checked against the
  schema and answer a receipt (JSON object text), or a refusal with a `gate:` token, or PENDING (`action_done` later).
- `note(owner, field, before, after, KILN_GATE_ONCE, source)`: an old API's value write the part made itself; `foreign`:
  the game's own change of a journaled field (who `"game"`); `complete`: a PENDING write's answer; `noted`: an old API's
  action. All any-thread.
- Services load in any order (kiln-time.dll after most of them): a part attaches when the hub is there (kiln.knowledge at
  its ready and world start, kiln.spawn and kiln.build at ready, kiln.settings at its first step; then every 64th step
  until it is).
- `note`/`noted` with owner 0 (an old member's caller that names none) count under the service whose part serves the
  field; a part passes its own service owner for such a caller.

**Seams for other lanes:** G5b (hosted loaders) routes EMF and SET world-setting writes through `settings.` (kiln.settings
notes them under the package's sub-owner; the EMF widened bounds in `settings/bounds.cpp` stay G5b's). G11's spawns
registry owns natural-spawn replacement (`kiln.gameplay spawn_replace`). G14 shows `instance[]` rows of worldState and the
actions' records in Conflicts.

## Tests

- `native/services/time/tests/test-world-state.sh`: the hub over the real Gate core and actions store with fake parts
  (write, read, hold, the game's change journaled, release, revert, drifted, unserved parts, inline pins, actions with
  checked arguments and receipts, noted actions per mod, the saved key, a joined client's write);
- `native/services/time/test-time.sh`: the two stacks of the clock's speed (a Gate pin above `Time.SetSpeed`'s hold) and
  the time-of-day wrap.
