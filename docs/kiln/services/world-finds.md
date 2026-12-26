# Finding things in the shipped world (`WorldFinds`)

Since 1.0. One lookup over the game data on disk for placed objects, water, and terrain roofs / caves — without loading world areas and without stalling the server's tick thread.

| What | Where it works | Notes |
|---|---|---|
| Placed things (`InBox`, `Near`) | Server and client (positions from shipped data on disk) | Live state (`Loaded`, `Opened`, `Looted`, `Toggled`) is filled automatically when called on the server tick thread for loaded areas; on a client or off the tick thread it is `null`. |
| Shipped water (`WaterAt`, `InWater`, `WaterColumnsAt`, `ReadWaterMask`) | Server and client | 0.5 m grid, up to 6 vertical water layers per column; does not reflect player-placed water dispensers. |
| Shipped caves / terrain roofs (`RoofAt`, `UnderTerrainRoof`, `ReadCaveMask`) | Server and client | Baked solid terrain voxels (0.5 m to 32 m LOD chosen automatically); does not reflect player terraforming or building blocks. |

Evidence: [docs/re/world-status.md §13](../../re/world-status.md#13-shipped-world-finds-pearl-clams-fishing-spots-lore-notes-secret-doors-water-and-caves-server-27410843--client-27410447-kfc-1326332-refl-data-dis).

## Placed things

Reference `Kiln.Quests` (namespace `Kiln`). One lookup (`WorldFinds.InBox` / `WorldFinds.Near`) takes a `WorldFindKind` preset or any component/template selector:

```csharp
using Kiln;

await WorldFinds.WhenReady(); // the index is built in the background, from the first ask on
var area = WorldBox.Around(playerPos, 300);

var clams = WorldFinds.InBox(area, WorldFindKind.PearlClams);
var spots = WorldFinds.InBox(area, WorldFindKind.FishingSpots);
var doors = WorldFinds.InBox(area, WorldFindKind.SecretDoors);
var braziers = WorldFinds.InBox(area, WorldFindKind.ByTemplate("*Brazier*"));

foreach (var found in clams)
    Log.Info($"{found.DisplayName} at {found.Position} (looted: {found.Looted})");
```

### Ready-made kinds and custom selectors

| Kind | Matches | Shipped world count |
|---|---|---:|
| `WorldFindKind.Chests` | Loot chests (`RandomLootContainer` + `InventoryEmptyState` with a scene loot id — same set as `WorldProgress.Chests`) | 3,364 |
| `WorldFindKind.PearlClams` | Pearl clams (`LootChest_Random_shell`, placed without a scene loot id) | 99 |
| `WorldFindKind.FishingSpots` | Placed fishing spots (`FishingSpot`) | 38 |
| `WorldFindKind.LoreNotes` | Placed lore notes and readable monuments (`LoreReading`) | 589 |
| `WorldFindKind.SecretDoors` | Interactive secret doors, shelves and hatches (`InteractionToggle` + `ServerToggleState` with `Secret` in template name; excludes fake shelves) | 257 |
| `WorldFindKind.ByComponent(name)` | Any template carrying the named ECS component (`"FishingSpot"`, `"LoreReading"`, `"keen::ecs::..."`) | Any |
| `WorldFindKind.ByTemplate(pattern)` | Any template matching a name or `*` / `?` wildcard pattern | Any |
| `WorldFindKind.ByTemplate(guid)` | One exact template by GUID | Any |
| `WorldFindKind.Any(...)` / `All(...)` | Combine kinds | Any |

### Threading and performance

The index of placed things starts the first time a mod asks `WorldFinds` for them; a server without such a mod reads and keeps nothing more than before. A background thread of its own reads the world scene, the chunks asked about first, and keeps 20 bytes for each placed thing (some 1.6 million of them), some 50 MB in all. `WorldFinds.InBox` and `WorldFinds.Near` answer from that memory and never read game data on the thread that calls them. When the last mod that asked unloads, that memory is freed, with the water and terrain data `WorldFinds` kept; the next mod that asks starts again.

While the index is being built an answer can be incomplete: a chunk that is not read yet is left out. `WorldFinds.Pending(box)` is true while that is so, and `await WorldFinds.WhenReady()` waits for the whole world. A server that stops first ends the reads before the game closes its data: `WhenReady` is `false` at once, and the next world's asks read the rest. Live state is read once per template for all the results together, so ask for the area you need and pass `includeState: false` when positions are enough.

`WorldProgress.Chest` and `WorldProgress.Chests` behave as in 33.x: in the first seconds after the start, a lookup in an area that is not indexed yet reads it on the calling thread (5 to 115 ms for 250 m). `WorldFinds` with `WorldFindKind.Chests` finds the same chests without that pause.

Every `WorldFind.DisplayName` is non-null and non-empty (localized from `LoreReading.entryName`, `LocaTagComponent`, `MapMarker`, or `BossHealthBar` when present, else derived cleanly from the template name). To refresh live state later on a previously cached `WorldFind`, call `WorldFinds.RefreshState(find)` on the server tick thread.

## Shipped water

Reads `WaterWorldResource`, `WaterChunkResource` and `WaterChunkData` directly from the archive on disk (a chunk is read the first time it is asked about, and the last 64 are kept):

```csharp
if (WorldFinds.InWater(pos))
    Log.Info($"Water surface at {WorldFinds.WaterAt(pos)!.Value.SurfaceY:0.0} m");

// 2D water mask over a 1 km x 1 km box (north-to-south rows, NaN where dry)
var water = WorldFinds.ReadWaterMask(new WorldBox(2000, 2000, 3000, 3000), columns: 256, rows: 256);
if (water is not null && water.HasWater(col, row))
    Log.Info($"Surface {water.SurfaceY[row * water.Columns + col]:0.0} m");
```

## Shipped caves and terrain roofs

Reads baked `VoxelWorldResource` Solid tiles lazily into a bounded LRU cache (64 tiles) and automatically selects the LOD level matching the requested resolution (0.5 m through 32 m):

```csharp
if (WorldFinds.RoofAt(pos) is { UnderRoof: true } roof)
    Log.Info($"Under terrain roof at y={roof.RoofY:0.0} m ({roof.Headroom:0.0} m headroom)");

var caves = WorldFinds.ReadCaveMask(new WorldBox(2000, 2000, 3000, 3000), columns: 256, rows: 256);
if (caves is not null && caves.HasCave(col, row))
    Log.Info($"Cave roof at y={caves.RoofY[row * caves.Columns + col]:0.0} m");
```

Large grids (over 1,048,576 water cells or 262,144 cave cells) log one warning because decoding many tiles takes seconds — run them on a background task, not on the tick thread.

## Multiplayer and version compatibility

All reads use the local machine's shipped game archive (no network protocol changes). A 1.0 server or client works with 33.x peers unchanged; on a player's game `WorldFinds` gives places, water and caves only, never whether something was opened, looted or toggled.

## Known limits

- Not yet tried in a running game: the live state (`Loaded`, `Opened`, `Looted`, `Toggled`) of clams, chests and secret doors, and any lookup on a player's game. The counts and places above were read from the game's files.
- `PearlClams` are all things placed from the game's one pearl clam template. Nobody has gone to them in the game yet to compare.
- Places, water and caves are those of the shipped world. What players build, dig, flood or remove does not change them.
