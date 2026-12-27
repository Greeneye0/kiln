# kiln.spawn

Create and destroy server-world entities from templates (creatures, item drops, props), look templates up by name, and
keep a per-world list of what Kiln spawned so it can be removed again. Engine evidence: [docs/re/spawn.md](../../re/spawn.md).

| Layer | Path |
|---|---|
| C table | `native/core/abi/services/kiln_spawn.h` (`kiln.spawn` v1) |
| Native | `native/services/spawn/` → `kiln/services/kiln-spawn.dll` |
| Symbols | `sigdb/symbols/server.d/spawn.json` (features `spawn.create`, `spawn.destroy`, `spawn.templates`, `spawn.entities`) |
| Managed | `managed/services/Kiln.Spawn/` → `kiln/host/Kiln.Spawn.dll`, static class `Kiln.Spawn` |
| Test | `mods/tests/spawn-test/` (three boots; PASS/FAIL lines) |

## Explicit-rarity pickups (since 0.2.0-dev.32.23, mod API 0.2.47)

The native table appends `spawn_item_ex` at byte 160 (x64); every older slot and struct stays unchanged.
It accepts an owner, item id, count, position, level, rarity, flags, tag and origin, and returns the spawned entity.
Like `spawn_item`, it runs on the server tick thread after the world is running. The amount must fit the game's
16-bit pickup count (1..65535), and rarity must fit its byte (0..255); wider values are refused, never truncated.
Owner 0 is refused. Unlike a new gameplay policy, this is just an explicit field of the game's pickup component.

`capabilities() & KILN_SPAWN_CAP_PICKUP_RARITY` says this build's reflected pickup has a rarity byte. Without it,
the new call returns `KILN_ERR_UNAVAILABLE`, clears the output entity and logs the missing field. The service uses
`DynamicRuntimePickupItem.data` on newer builds and `PickupItem` on older ones, as the existing pickup path does.
No game-layout offset is passed by a mod. The action and spawn-origin record name the supplied owner.
The legacy `spawn_item` slot still leaves rarity at its default.

C#: `Spawn.ItemWithRarity(itemId, amount, position, rarity, level, options)` is a thin wrapper, tick thread and a
mod context, returning the same completed `Task<EntityId>` as `Spawn.Item`. An older native table throws
`KilnUnavailableException`; no existing C# member changed. Tests: `native/services/spawn/tests/gate_spawn_test.cpp`
(two reflected pickup layouts, payload rarity, caller ownership, refusals) through `tests/run.sh`. Host tests and
managed compilation do not establish in-game pickup/loot behavior; the merged Windows/game checks remain pending.

## C# quick start

Reference the assembly like every service: `<ProjectReference Include=".../managed/services/Kiln.Spawn/Kiln.Spawn.csproj"
Private="false" ExcludeAssets="runtime" />`.

```csharp
using Kiln;

// Templates: name, display name or GUID text. Any thread.
TemplateInfo? vukah = Spawn.Lookup("Enemy_Vukah_Melee");      // or Spawn.Lookup("Vukah")
IReadOnlyList<TemplateInfo> creatures = Spawn.Templates.Where(t => t.Kind == TemplateKind.Creature).ToList();

// Everything below: tick thread (handlers, OnLoad, continuations after await).
if (!Spawn.WorldRunning) return;                               // the save is still loading
EntityId e = await Spawn.Entity("Enemy_Vukah_Melee", new WorldPosition(3805.8, 833.0, 1433.8), yawDegrees: 90,
                                new SpawnOptions { Tag = "raids", Level = 12 });
EntityId drop = await Spawn.Item(722268629 /* Material_T1_Wood_Logs */, 5, playerPos with { Y = playerPos.Y + 1 });
IReadOnlyList<EntityId> pack = await Spawn.Group("Vukah", playerPos, count: 5, spread: 4, new SpawnOptions { Tag = "admin" });

EntityInfo? info = Spawn.Inspect(e);          // template, position, yaw, tracked?, parent, the placing item's id; null = gone
bool removed = Spawn.Destroy(e);              // any non-player entity
IReadOnlyList<EntityId> near = Spawn.FindByName("Enemy_", playerPos, radius: 80);

IReadOnlyList<TrackedEntity> mine = Spawn.Tracked;            // what Kiln spawned in this world
CleanupResult r = Spawn.CleanupTracked(tag: "admin");         // destroy them (all, or by tag / origin)
```

- `Spawn.Entity` / `Item` / `Group` return tasks that are already complete: the engine creates the entity at once.
  Failures fault the task: `SpawnException` (unknown template, bad position, engine refused; `Code` = native result)
  or `KilnUnavailableException` (service unavailable, world not running yet; it names the capability and is a
  `NotSupportedException`, so an older `catch` still works). Calling from another thread throws
  `InvalidOperationException` at once. Nothing is kept per mod, so a mod unload leaves no callbacks behind.
- Positions are exact: there is no ground snapping. Use a point on the ground (a player's position, an entity's).
- Yaw rotates about +Y (up): quaternion `(0, sin(yaw/2), 0, cos(yaw/2))`.
- `SpawnOptions.Flags`: `NoTrack` (not in Kiln's list; you clean up), `Transient` (adds the game's DoNotSave: never
  saved), `AllowUnknown` (spawn a GUID when the template list could not be read).
- `SpawnOptions.Components`: extra spawn components the engine copies into the new entity at once:
  `SpawnComponent.Of("Faction", new byte[] { 11 })`, `SpawnComponent.Of("ImpactHierarchy", bytes)`, or
  `new SpawnComponent(hash, bytes)` (hash = FNV-1a-32 of `"keen::ecs::<Name>"`). At most 64, one value per component;
  the size must equal the engine's (else `SpawnException`, the game logs the expected size). A component Kiln sets
  itself (CurrentTransform, OverrideLevel, DoNotSave) takes your value instead; SpawnTime is refused unless `NoTrack`.
  Check `Spawn.SupportsComponents` (older kiln.spawn: `KilnUnavailableException` naming `spawn.components`). Native: `KilnSpawnRequest.components` /
  `component_count` (appended in v1; read when `size` covers them) and `capabilities()` bit
  `KILN_SPAWN_CAP_COMPONENTS`. Lab (abilities-test): `Vukah 2542 spawned with Faction 11 from a spawn component (read
  11)`, `a 2-byte Faction component is refused by the engine (code 7)`. kiln.abilities builds its impacts on it.
- `TemplateInfo.NeverSaved`: the template itself carries DoNotSave (true for most enemies and many pickups); its
  entities vanish at the next restart. `false` alone does not mean an entity is kept: see
  [What a restart keeps](#what-a-restart-keeps). `Expires`: the template has a LifeTime.
- `TemplateInfo.Family` (since 0.2.0-dev.32.18): the family the game itself files the template under, by the name the
  running build gives it: `"Container"`, `"Plant"`, `"LootPickup"`, `"Npc"`, `"None"` and so on. `Kind` is Kiln's
  guess from the template's name; `Family` is the game's own record, read from the template (its place comes from the
  build's sigdb, `spawn/template.family`) and named by kiln.types (the game's family enum), so no value or name is
  built into Kiln. Compare it as text and expect a game update to add names. It is `""` (never null) when it cannot be
  read: the build's sigdb does not place it, kiln.types is not running or does not name the value, or two names share
  the value. `Spawn.Templates.Where(t => t.Family == "Container")` lists every container template the game has.
- `EntityInfo.ItemId` (since 0.2.0-dev.33.7): the item the entity's `UsedItem` component names — for a building prop
  the item that placed it (dismantling gives that item back); other carriers keep theirs as information (the bow an
  arrow was fired from). 0 when absent, when `kiln.world` is unavailable, or when the component holds 0 or the game's
  `uint.MaxValue` sentinel. `EntityInfo.DisplayName` uses it only where the template's record says a saved, non-expiring
  placed prop (known family, `NeverSaved == false`, `Expires == false`, not a living creature/animal/NPC): transient or
  expiring templates (projectiles, bait, timed effects), wild or tamed animals, NPCs/villagers and any record Kiln
  cannot read keep the template chain's name (fail-closed, kiln#303).
- `Spawn.EntityCount`: entities in the server world now.

## The contract (dev.27)

Kiln.Spawn follows [the API contract](../modding/contract.md). Server side only (`[ServerOnly]`: a dedicated server, or
a game client while it hosts a world).

| Capability | Kind | What it says |
|---|---|---|
| `kiln.spawn` | the core's row | the service is here (`Spawn.Available`). It does not load without `spawn.create` |
| `spawn.create`, `spawn.destroy`, `spawn.entities`, `spawn.templates` | sigdb features | creating entities, `Destroy`, the entity scan (`Find`, `FindByName`, `EntityCount`), the game's own template list. Kiln.Spawn lowers them when kiln.spawn is not loaded |
| `spawn.components` | managed, static | this kiln.spawn takes `SpawnOptions.Components` (`Spawn.SupportsComponents`) |
| `spawn.world` | managed, session | the server world runs (`Spawn.WorldRunning`): pending while its save loads and after a hosted world closed; refreshed every 25 steps |

- **Errors.** A capability that is off throws `KilnUnavailableException` naming it (`[RequiresCapability]` on each
  member says which); it derives from `NotSupportedException`, which is what these members threw before. A bad
  argument throws `ArgumentException`. `Spawn.TryEntity` and `Spawn.TryItem` report the engine's refusal as a
  `SpawnResult` (`Ok` false, `Reason`, `Code`) where `Entity` and `Item` throw `SpawnException`; for them an unknown
  template or an invalid request is an `ArgumentException`, by the rule. `Group` has no result shape.
- **Identity.** `SpawnResult.Entity` is an `EntityRef` (the id and its serial; serial 0 when no entity source could
  stamp the new entity at once). `Spawn.DestroyIfAlive(EntityRef)` destroys only the entity the ref was captured from
  and answers false for a stale one (a name of its own, not an overload of `Destroy`, so `var d = Spawn.Destroy;`
  compiles as it did in dev.26); `Spawn.TryItem` takes an `ItemId`.
- **Threads.** The world calls are `[TickThreadOnly]`; `Lookup`, `Template`, `Templates`, `Tracked`, `WorldKey`,
  `WorldRunning`, `SupportsComponents` and `Available` are `[AnyThread]` (the native functions are thread-safe).
  Creating and destroying (`Entity`, `Item`, `TryEntity`, `TryItem`, `Destroy`, `CleanupTracked`) also refuse inside
  a program wrap's stage or a Kiln program, where the world is in the middle of its step and the entity map must not
  change (`InvalidOperationException` naming `Slice.Post`; since 0.2.0-dev.29 also when such code runs on the world's
  own thread). Post the call (`Slice.Post`, `Scheduler.Post`) and it runs before the next step. Inside a
  `GameSystems.Hook` callback they still go through, as in 0.2.0-dev.28, with a warning in kiln.log once per mod and
  call kind: the entity is created or destroyed in the middle of the step, which is unsafe once the game runs its
  programs on worker threads; post it with `Scheduler.Post`.
- **Events.** Every write already posts one: `EntitySpawnedEvent`, `EntityDestroyedEvent`.

Tested offline in `managed/tests/Kiln.Contract.Tests/SpawnContractTests.cs` (rows, exceptions, attributes); not run
on a server in dev.27: `TryEntity`, `TryItem` and `DestroyIfAlive` call the same native functions as `Entity`,
`Item` and `Destroy`.

## Behaviour on a dedicated server (lab-verified, no player connected)

- The server steps its world while it still loads the save (about 11 s); `Spawn.WorldRunning` turns true at the game's
  `Switching state from LoadEcsScene to Run`. Spawns before that fail (`KilnUnavailableException` naming `spawn.world`).
- With no player near, spawned creatures stand still and pickups do not fall: the area is not simulated. They were not
  culled within the test window.
- A creature spawns with child entities (weak spots, VFX links) parented to it; `Destroy` removes those as well.
- DoNotSave templates (Vukah, the generic item pickup) are gone after a restart; a barrel in a base comes back with a
  new entity id. The server autosaves every 30 s and on SIGINT stop.

### What a restart keeps

The game decides this, for its own templates and for a mod's clones alike:

- **Props, containers, plants, animals and most other things: only inside a base** (a Flame Altar's build zone,
  `Build.Bases`, `PlayerBase.Contains`). What stands outside one, or in a world without an altar, is gone after the
  restart. The position at the save counts, not the one it was spawned at.
- **Villagers and other NPCs** (`Family` `Npc`, `Npc_Townsfolk`) **and tombstones: anywhere.**
- **Never:** a template with `NeverSaved`, one of family `None`, and an entity spawned with `SpawnFlags.Transient`.
- **The template has to be there when the world is loaded.** The save names it by GUID. Define a clone in `OnLoad` with
  the same GUID each time; one that is defined later loses its entities at the load, and the next save makes that final.
  The clone's place in the world's template table does not matter, and it may change between starts.

A mod that wants a creature or a prop to stay outside a base keeps its position itself (Kiln.Saves, `WorldData`) and
spawns it again after the load.

## Loot node (since 0.2.0-dev.33.17)

A creature or loot chest rolls its random loot from a **loot node**: the place whose table
(`SceneRandomLootResource.lootContainer`, [content.md 8.4c](../../re/content.md)) picks the area's tier group. The game's
fill takes `SceneLootNodeId.id` when the entity has one, else `RandomLootContainer.parentNodeId`. A node of 0 fills
nothing. The corpse is then an empty container, and `remove_interaction_on_empty_inventory` turns its offer off while
the client still shows "E Loot". The game's own spawners hand their node to what they spawn: `RandomLootContainer
{spawnedLootVersion 0, parentNodeId = the spawner's SceneLootNodeId, defaultLabelsId 0}` (server f0d824be: random_spawner's
executor 0xe7630 -> 0xec290, pushed at 0xec927; trigger, multi-trigger-box and whitebox spawners through 0xe2b80).
Before 33.17 kiln.spawn passed none, so its creatures dropped nothing (HadToRegister 12-18, reward-overhaul's champion
pack adds; Kiln Auto Loot left them too).

Since 0.2.0-dev.33.17 a spawn of a template that carries both `RandomLoot` and `RandomLootContainer` (read from the
template's component bits with the catalog) gets the same component, with the node the game itself hands to creatures
there: that of the **nearest loaded placed spawner** (its `SceneLootNodeId`, on an entity with `DynamicRandomSpawner`,
`TriggerSpawner` or `DynamicWhiteboxRandomSpawner`) **or entity a spawner or creature made** (its
`RandomLootContainer.parentNodeId`, no `SceneLootNodeId`), within 256 m. That is the node a natural spawn at that spot
carries.
- **Never a chest's node** (nor a barrel's, a placed creature's or its corpse's: anything else with a `SceneLootNodeId`).
  A node carries more than the area: the world deals its special items (`SceneRandomLootResource.specialItems`, 660 on
  server 27410843) to random nodes among each item's candidates as the area loads, and every container that carries
  such a node places them when it fills, without clearing them ([content.md 8.4c](../../re/content.md)). A chest's node
  belongs to one container; lent to kiln.spawn creatures, each corpse would get another copy of the chest's special
  items. A spawner's node already goes to every creature that spawner makes, so a kiln.spawn creature that takes it is one
  more of those.
- What the node decides: the world table of that node (`lootContainer[node].lootSettingsIndex`) applies first and its
  loot tags (groups 1 to 3; group 3 is the tier) replace the creature's label tags of the same group, so the area picks
  the tier and region groups. The kind of loot stays the creature's: its own drop table (`DefaultInventory`) and
  `RandomLoot.defaultLabels`. 5 of the 699 world tables also set rarity weights or a level offset.
- One read of the world (kiln.world `find` of `SceneLootNodeId` and of `RandomLootContainer`, then `component` and
  `position`) is kept for 5 s within one server world, so a pack's adds share it. A read kiln.world refuses (for example
  inside a system-hook callback) is not kept, and that spawn goes without a node.
- Nothing lending a node within 256 m (a cleared area, a player base far from spawners): the spawn goes as before
  33.17, without one, and its loot may be empty; `kiln.log` says so (below). The nearest node wins, so the 256 m radius
  only decides between a node from farther away (possibly another area's tier) and none.
- The labels stay the template's: with `RandomLoot` the fill takes them from `RandomLoot.defaultLabels`, so
  `defaultLabelsId` 0 is what the spawners pass too. A template with only one of the two components gets nothing (a tame
  fish, a loot pickup): no component is added to a template that lacks it.
- `SpawnOptions.Components` (or `KilnSpawnRequest.components`) with `RandomLootContainer` or `SceneLootNodeId` sets the
  node yourself; Kiln then adds none.
- The layouts come from kiln.types (`RandomLootContainer` 12 bytes, `parentNodeId` +4; `SceneLootNodeId.id` +0). A build
  whose reflection lacks them spawns as before, with one `kiln.log` warning.
- `kiln.log`: each spawn line names the node (`(loot node 0x00026ad4)`); a spawn with no node near says `no loot node
  within 256 m of (x, y, z) for <template> (no spawner or spawner-made creature with one is loaded there): it spawns
  without one, as before 0.2.0-dev.33.17, and its loot may be empty`, and a spawn whose world read kiln.world refused says
  `no loot node for <template> at (x, y, z): kiln.world could not list the loaded spawners and creatures now` (together
  the 1st, 2nd, 4th, ... time).
- Only the creation changes: entities spawned before 33.17 keep node 0.
- Tested on the host (`tests/loot_node_test.cpp`; `gate_spawn_test.cpp` `test_loot_node`: the component reaching the
  engine's create through the real spawn.cpp); not yet with such a creature killed and looted in a game.

## Tracking (the sidecar)

Every spawn without `NoTrack` is recorded in `kiln/data/spawn/<world GUID>.json` (world GUID from the save header of
`<saveDirectory>/world*.ksd`; `Spawn.WorldKey`). The file is rewritten atomically on every change, and at most every
10 s for position updates. Since 0.2.0-dev.29.17 the writes run on a thread of the tracker's own, so a busy disk never
holds up the server's step; a Pre of kiln.spawn over 100 ms is logged with the part that took it
(`slow tick: kiln.spawn's Pre took ...`, at most once a minute).

```json
{ "format": 1, "world": "11111111-…", "save": "…\\savegame\\world0.ksd", "next_serial": 6,
  "entities": [ { "serial": 3, "template": "0ce28db1-…", "name": "Prop_Deco_Steppeprops_Barrel_01",
                  "spawn_time": 14500000294, "pos": [3799.75, 832.5, 1438.75], "spawn_pos": [...],
                  "spawned": 1793763368, "flags": 0, "tag": "spawn-test", "origin": "spawn-test",
                  "missed_sessions": 0, "last_entity": 2544 } ] }
```

- Entity ids only hold for one server session. After a restart Kiln re-finds records among entities of the same
  template that no other record holds: props, pickups and other static templates at the exact saved position (0.3 m),
  villagers within 8 m of the last known position (nearest). Lab: `re-found tracked #3
  (Prop_Deco_Steppeprops_Barrel_01) as entity 1311 by template + exact position`.
- Creatures, including placed pets and farm animals, can trade places. Kiln reconnects a missing record only
  when one candidate carries its original spawn marker. If the game removes or replaces the marker on load,
  or multiple candidates share it, `CleanupTracked` leaves them alone even at the saved position. If a live
  creature's marker becomes unreadable, its id is forgotten until the marker can be verified again. The same
  precaution applies when neither the tracker nor the catalog can identify a template by name.
- Wait for `Spawn.WorldRunning` before cleanup. The previous world's entity ids cannot be used while the
  new world is loading its tracker.
- A record is dropped when its entity disappears during a session (killed, collected, despawned), when it cannot come
  back after a restart (Transient, or a NeverSaved template; logged as "is not in the world: ..."), or after it was not
  found in 3 sessions. `CleanupTracked` destroys live records and drops missing ones; it re-checks the world first.
- `origin` is the calling mod's id; `tag` is yours. Kiln.Admin should tag its spawns ("admin") and clean up by tag.
- If the world has no save yet at boot, records go to `unknown-world.json` and move to the GUID file once the first
  save exists.

## Who made an entity (since 0.2.0-dev.32.12)

kiln.spawn remembers every entity it creates, tracked or not: `spawn`, `spawn_by`, `spawn_item` (`NO_TRACK` and
`TRANSIENT` included), Kiln.Spawn's calls, EMF's `give_item` and spawns, the Gate's worldState spawn action. Its C member
`origin(entity, &out)` (any thread) answers whether the entity under an id now is one of those, and whose: `KilnSpawnOrigin`
with the owner, the mod id the spawn named (else the owner's mod) and the spawn stamp. kiln.items uses it for
`ItemsReceivedEvent.SourceOrigin` ([items.md](items.md#who-made-a-pickups-source-since-020-dev3212)).

- **The record is made at the create**, in the same call, before the entity can be picked up or destroyed: its entity id,
  the server world it belongs to, the generation kiln.world reads for the id right then, and its SpawnTime.
- **SpawnTime is unchanged from earlier Kiln:** tracked spawns keep their marker (ECS now plus 1 to 997 ns).
  `NO_TRACK` spawns keep exact ECS now; a request's own `SpawnTime` component is kept as given. Origin recording does not
  change the timestamps the game uses for lifetime or decay. `NO_TRACK` needs a generation captured at creation.
- **The check at `origin()`:** `SPAWNED` only when the record is of the running server world and the entity under the id
  now has the recorded generation and the recorded SpawnTime. A despawned entity, an id the engine handed to another
  entity (another generation, or not Kiln's SpawnTime), or another world: `GONE`, and the record is dropped. A record with
  an unmarked SpawnTime (`NO_TRACK`, including a caller's own value) and no generation captured cannot be proved:
  `UNCHECKED`, as when kiln.world's entity reads are off (`KILN_SPAWN_CAP_ORIGIN` is then clear). After the reads, Kiln
  rechecks that the record has not been reset, destroyed, evicted or replaced before publishing its maker.
- **Records are forgotten** when the server world stops or another starts, when Kiln destroys the entity (`destroy`,
  `CleanupTracked`), when the Pre's sweep finds the entity gone (every 5 s, 512 records at a time, records older than 10 s),
  and past 32768 at once (the oldest first). None survives a restart: an entity loaded from the save is `NONE`.
- Entities made outside kiln.spawn (the game's drops, another loader's spawns) have no record: `NONE`. Nothing here says
  the game made an entity.
- Test: `native/services/spawn/tests/origin_test.cpp` (`origin_test.sh`, from `run.sh`): the real `spawn.cpp` over a fake
  engine; every path above, despawn, id and generation reuse, a Kiln respawn under the same id, a world restart, the sweep.

## Game-spawned summons, totems, and owner resolution

When the engine spawns an entity from an actor sequence, thrown item, projectile landing, or Impact `spawnEntity`
(such as `Player Ally Totem Projectile Fire`, necromancy skulls, wisps, or buff/proc entities), it often clears or
omits `OwnerRelationship`, `DespawnLink`, and `ImpactHierarchy` (for example, a thrown totem's shots report the totem
itself as root). When sigdb feature `spawn.owner` (`KILN_SPAWN_CAP_OWNER`) is active, `kiln.spawn` observes
`spawn/ActorSpawnEntity`, `abilities/SpawnFromImpact`, and `items/CommandCreateEntity` to record bounded
parent-to-child chains per world generation and resolve them transitively back to the owning player:

- **`Spawn.OwnerPlayerOf(entity)`** (`[ServerOnly]`, `[AnyThread]`): walks up to 16 hops through the recorded
  spawn-owner graph (falling back to live ECS links `ImpactHierarchy`, `DespawnLink`, `OwnerRelationship`, and
  `WeaponReference`) and returns the transitive root player `EntityId`, or `EntityId.None` if unowned, spawned by a
  non-player actor, or queried on a joined client.
- **`Spawn.SpawnerOf(entity)`** (`[ServerOnly]`, `[AnyThread]`): returns the immediate spawning entity `EntityId`
  (player, thrown projectile, totem, or impact entity), or `EntityId.None`.
- **`EntitySpawnedByOwnerEvent`** (`[ServerOnly]`, tick thread, posted in Pre, observe-only `IEntityEvent`): fires
  when the engine creates a tracked child entity with properties `OwnerPlayer`, `Spawner`, `Spawned`, `Template`,
  `TemplateName`, `Item`, `ImpactId`, `ProgramId`, `SkillId`, `Step`, and `Involves`.

**Server-only vs joined-client availability.** Dedicated servers and hosting game clients run the server simulation and
populate spawn-owner chains for all players in the world. On a joined client there is no server world simulation:
`Spawn.OwnerPlayerOf` and `Spawn.SpawnerOf` return `EntityId.None` cleanly and `EntitySpawnedByOwnerEvent` never
fires. Native proof: `native/services/spawn/tests/spawn_owner_sigdb_test.py` and
`native/services/spawn/tests/spawn_owner_test.cpp`.

## Admin contract

| Admin op | Kiln |
|---|---|
| `spawn {guid, count from 1, x, y, z, spread}` | `Spawn.Group(guid, new WorldPosition(x, y, z), count, spread ?? 4, new SpawnOptions { Tag = "admin" })` → `{spawned = ids.Count}` |
| `despawn_spawned` | `Spawn.CleanupTracked(tag: "admin")` → `{removed = Destroyed, failed = 0}` (also works after a restart) |
| `enemies` catalog | `Spawn.Templates.Where(t => t.Kind == TemplateKind.Creature)` (GUID, name, display name); `near`: `Spawn.FindByName("Enemy_", center, radius)` (kiln.world's `find(NetworkEnemy)` is the exact filter) |
| spawn items near a player | `Spawn.Item(itemId, amount, playerPos with { Y = playerPos.Y + 1 })` (ids from kiln.items / `items.json`) |

## C table (kiln_spawn.h)

`spawn(req, &id)`, `spawn_item(item, amount, pos, level, flags, tag, origin, &id)`, `destroy(id)`,
`entity_info(id, &snapshot)`, `find(guid|name filter, center, radius, ids, cap, &count)`, `template_find`,
`template_get`, `template_count`, `template_at`, `tracked_count`, `tracked_at`, `cleanup(tag, origin, &result)`,
`refresh(&live)`, `world_key`, `world_state`, `capabilities`, `spawn_by`, `destroy_by`, and since 0.2.0-dev.32.12
`origin(entity, &out)` ([Who made an entity](#who-made-an-entity-since-020-dev3212); any thread), and `owner_player_of(entity)`,
`spawner_of(entity)`, `owner_info(entity, &out)`, and `set_owner_listener(fn, user)` when `KILN_SPAWN_CAP_OWNER` is
published (any thread for queries), and since 0.2.0-dev.32.37 (appended; check `header.size`) `owner_items(entity,
&used, &ammo)`: the `keen::ecs::ImpactItemConfig` pair a game-spawned entity was made with (its used item: the weapon,
bow, staff, wand, thrown item or perk carrier; and its ammunition: the arrow or spell), or its nearest recorded
ancestor's, from the hook records only (any thread, no ECS read, no template lookup; `KILN_ERR_NOT_FOUND` with both 0
when there is no record or it has no items). kiln.combat.damage reads it for `DamageCalculation.Weapon` /
`Ammunition`. Game-state functions return `KILN_ERR_WRONG_THREAD` off the tick
thread and `KILN_ERR_UNAVAILABLE` before the world runs; the catalog and tracked-list reads work from any thread.
`spawn`, `spawn_item`, `destroy` and `cleanup` also return `KILN_ERR_WRONG_THREAD` on the tick thread inside a program
wrap's stage or a Kiln program's callback (kiln.world's `in_program` answers 1 and kiln.types' `in_system_callback` 0:
the world is mid-step), and kiln.log says to post the call (since 0.2.0-dev.29; `native/services/spawn/midstep.h`).
Inside a kiln.types system-hook callback they go through as in 0.2.0-dev.28, with one warning per call kind in kiln.log.
EMF's `hook_program` callbacks keep EMF's own rule: EMF's `spawn` and `destroy` refuse outside a world callback.
Native plugins look it up in `on_ready`: `api->service({"kiln.spawn", 10}, 1)`.

`KilnTemplateInfo` (the record of `template_find` / `template_get` / `template_at`) grew from 224 to 232 bytes in
0.2.0-dev.32.18: `family` (the game's family value) and `reserved` (0). `family` is valid only with
`KILN_TEMPLATE_FLAG_FAMILY` in `flags` (independent of `KILN_TEMPLATE_FLAG_KNOWN`); name it through kiln.types
(`type_by_name("keen::ecs::TemplateFamily")`, then `type_enum`). A caller built before passes
`KILN_TEMPLATE_INFO_V1_SIZE` (224) and is answered as before: nothing past its 224 bytes is written and the family flag
is left out. A smaller `size` is `KILN_ERR_INVALID_ARGUMENT`.

## Failure modes

- The world pointer comes from the core (`KilnApi.server_world`); with an older core kiln.spawn hooks SimStep itself
  (capture only). The `kiln.spawn: ready (world from ...)` line says which.
- Unknown build: the sigdb features turn off and the service is not published (or publishes with destroy/templates/
  entity scan off; see the `kiln.spawn: ready (...)` line). The server runs on.
- Every engine call and memory walk is guarded (SEH); map walks check keys against records and give up on the first
  mismatch. A refused spawn logs the game's own reason (e.g. a component size mismatch) and returns
  `KILN_ERR_INTERNAL`.
- `Destroy` works on any non-player entity, including world and base entities: once saved, that is permanent.

## Test

```sh
export KILN_OUT=<build dir>
dotnet build mods/tests/spawn-test/SpawnTest.csproj -c Release -o $KILN_OUT/mods/spawn-test --artifacts-path $KILN_OUT/dotnet
tools/deploy-server.sh ~/srv/enshrouded/labs/<lab> --policy any
tools/lab/lab.sh start <lab>   # boot 1: spawn, inspect, destroy, group, sidecar   (43 PASS)
tools/lab/lab.sh stop <lab>; tools/lab/lab.sh start <lab>   # boot 2: persistence + cleanup (9 PASS)
tools/lab/lab.sh stop <lab>; tools/lab/lab.sh start <lab>   # boot 3: nothing left (5 PASS)
grep -a spawn-test ~/srv/enshrouded/labs/<lab>/kiln/logs/kiln.log
```
Delete `kiln/data/spawn-test/state.json` to start over. Use a fresh lab copy for a clean run (boot 1 leaves a barrel
in the save until boot 2 cleans it up).

## In a game client (hosted worlds)
- The world key comes from kiln.saves (the hosted world's GUID; a client has no server save folder). Until the world
  has loaded the tracker runs under `unknown-world` and re-keys itself (checked every 750 steps).
- When the game closes the server world, the sidecar is saved; the next server world opens its own at its first step and
  re-finds its records from there (records are per world GUID, ids per session).

`Spawn.Group` accepts any positive `int` count; `spread` has no Kiln-side radius cap (the generated positions must still be valid game coordinates). `Spawn.Find` and `FindByName` honor the requested count up to the capacity of one .NET array, rather than stopping at 1,048,576 entities.
