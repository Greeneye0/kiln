# kiln.worldtables: the game's shared building-material tables

Some game resources are a single table for the whole game: the material GUIDs a world saves with its cells, the terraforming registry (hardness, health, what a
tool does to a material), the material pools the build menu cycles through, the blueprint items. Two mods can't each override one of them. kiln.worldtables
reads the game's own bytes once, applies every enabled mod's entries, and serves the result through kiln.assets before the game reads any of it. Evidence:
[docs/re/building.md](../../re/building.md). The modder's guide is [modding/world-blocks.md](../modding/world-blocks.md), "Materials".

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_worldtables.h` (`kiln.worldtables` v1) |
| Native | `native/services/worldtables/` → `kiln/services/kiln-worldtables.dll`. `merge.cpp` and `terrain.cpp` are portable: ids, the handshake hash, and writers over a resource's bytes |
| Managed | `managed/services/Kiln.Blocks/World/` (`MaterialTweakBlock`, `BuildingMaterialBlock`, `BuildingMaterialPoolBlock`, `TerrainMaterialBlock`, `StrengthBlock`, `WorldTables`; `SurfaceBlock` is kiln.surfaces') |
| Handshake | `managed/services/Kiln.Network/WorldTablesGate.cs` |
| Crafting props | `merge.cpp` (`read_crafting_props`, `allocate_crafting_props`, `merge_crafting_props`), `reflect.cpp` (`read_crafting_prop_layout`), `native/services/content/newcontent.cpp` (a recipe's `props`) |
| Lint | KL330 material-budget, KL331 material-count, KL332 material-reference; KL201 for a material in a mod that doesn't say `clients: "mod"` |
| Catalog | section `materials` (`GameMaterials`): name, cell id, GUID, hardness, health, class |
| Test | `mods/tests/worldtables-test/` (`run.py` drives a lab server through 15 scenarios), `mods/tests/terrain-test/` (terrain materials, 6 scenarios) |

## What it changes
- `MaterialTweakBlock` changes a game material's strength in place: hardness, health, the tool class modifier, the loot item and rate. Only the registry
  changes. The dig rate is the server's, so a tweak asks nothing of players' games.
- `BuildingMaterialBlock` adds a material: an id and a GUID in every world's GUID table, a registry config, its block item in the default or roof pool unless explicitly grouped in a custom pool, and
  the item's blueprint entry. Kiln.Blocks makes the block item: a clone of a game block with the material's id and GUID in `equipment.voxelData`.
  Every player needs the mod (`clients: "mod"`), because cells reach players as ids.
- Digging a new material gives back what the game's own blocks give: the registry's loot item and rate are its recipe's first input at the recipe's
  ratio (Rough Stone: 100 blocks from 2 stone, a stone per 50 dug; all 85 of the game's configs name a raw material, none its block item). The input
  is resolved by name at boot; one that isn't a game item leaves the starting config's loot, with a warning. `strength.drops` wins; `"block"` is the
  material's own block item, one per block. A kept material keeps its loot but never its own block item, which doesn't exist without its mod.
- A block's `surface` is checked here with kiln.surfaces' reader, on every side, so a wrong one refuses its block everywhere alike; the registered or
  pending comparison uses its normal form, so a block from code and its data file agree. A surface named by a block comes from the mod's `surfaces`
  sections, and a writer reads it written out in the block's definition. The pictures are kiln.surfaces' ([surfaces.md](surfaces.md)).
- `BlueprintBlock` adds a shape: an entry in the blueprint-items table under its item's id, with its own size and one bit per half-metre cell, after
  the game's and the block items' entries. Kiln.Blocks makes the item (a clone of the game's 4 m straight wall or 4 m flat roof) with its placement
  box, snapping box and one placement collider all the shape's box, and points its `voxelObject` at the item's own GUID, where this service serves a
  `keen::VoxelModelResource` of the shape: one byte per cell, the material it's drawn in until a player picks one, `0x12` (a wall's) or `0x08` (a
  roof's) as in the game's own shapes; the client draws it under the cursor. The game's 4 m door wall and 2 m flat roof written as cells give their
  table entries and models byte for byte (host test; the door wall in the lab too). An item id the table already has is refused by name. Shapes take
  no material ids of their own. Custom pool memberships and blueprint-to-pool bindings enter a versioned hash extension; unpooled profiles retain the old hash. Their mod's `clients: "mod"` also makes every player have the package.
- A placement takes one block of the chosen material per cell it fills; cells already built are skipped and cost nothing
  ([docs/re/building.md](../../re/building.md) 1.2).
- A table with nothing to change is served as the game has it. With no mod, every table is the game's to the byte (the lab compares them).

## When
- `on_ready`: read every enabled mod's `blocks/*.json`, `blocks.tables.json` when there is one, and what code defined in an earlier run (below).
  Each file gives every section this service reads (`materialTweaks`, `buildingMaterials`, `buildingMaterialPools`, `terrainMaterials`, `strengths`,
  `surfaces`, `blueprints`, `scaledShapes`, `toolMaterialPools`, `toolBrushShapes`, `craftingProps`, and props, stations, containers, doors, beds and seats that
  provide a crafting prop); a file needs no other section to be read.
- When the game's resource service comes up (kiln.assets' `when_resources_ready`), on the game's thread and before its first read: resolve names, give
  ids, write the tables, register them as overrides, then run the table writers. Every service's `on_ready` has run by then, on both sides (client log:
  services ready 3 s before the resource service).
- **With a boot generation** (a boot mod on a dedicated server, [../modding/onboot.md](../modding/onboot.md)): the
  reading of `on_ready` moves into kiln.boot's prepare, before the game's entry point: the same files and the kept
  blocks, without the mods the generation left out (a failed boot mod and the mods that require it); if the generation
  is not published, the read is undone and the start stops anyway. The merge at `when_resources_ready` is unchanged.
  No boot kind of this build produces world-table blocks (`buildingMaterials`, `terrainMaterials`, `materialTweaks`,
  `blueprints` and `strengths` answer `NotInBootKinds`), so from `OnBoot` a world-table block still goes through C# and
  the next start. A resource patch of the same table ([../modding/resource-patches.md](../modding/resource-patches.md))
  is written at the same `when_resources_ready`, by kiln.content.
- A block defined from C# arrives after that, when mods load. The game has read its tables by then, so the block is kept in
  `kiln/data/worldtables/pending/<mod>/` and is there from the next start: `TableBlockHandle.Status` says `Pending`, then `Registered`. While a local dedicated server runs with new building or terrain materials waiting there (not yet in this start's `status.json` `materials` or `refused`), the launcher's server page shows a "Restart needed" notice with the count and mod names beside its Restart button. Once the world
  runs, a kept block the code no longer defines is removed, so it's gone from the next start.

## The materials registries (0.2.0-dev.32, the Gate)
The game's materials are also two Kiln registries, `materials` (building materials) and `terrainMaterials` (terrain ones):
hardness, health, breaks and blocksPerLoot per material, and the loot item read-only ([../modding/registries/materials.md](../modding/registries/materials.md),
[../modding/registries/terrainMaterials.md](../modding/registries/terrainMaterials.md)). Their ids are `game:building_<cell − 128 as 8 hex digits>`
(Rough Wood, cell 143, is `game:building_0000000f`) and `game:terrain_<cell as 8 hex digits>`. Read times: [docs/re/building.md](../../re/building.md) 8.
- kiln.content's boot back-end writes a registry edit into the terraforming registry's bytes at resources-ready, before this
  service's merge reads them (kiln-content.dll loads and registers first). A registry edit is a layer above the older writers,
  so a `MaterialTweakBlock` leaves out each field a registry edit wrote for that material, and kiln.log says so:
  `worldtables: tweak harder (mod old): StoneRough hardness is left as the registry has it: materials[game:building_0000001b].hardness (mod rocks) sits above this block`.
  The tweak's other fields apply, and its `surface` always does (a look is no registry field), also when the registry has every
  strength field the tweak sets. With no registry edit of a material nothing here changes. Where every registry row of `health` or
  `blocksPerLoot` is a relative edit (`mul`, `add`) of a mod built for the Gate, the edit stacks on the tweak's value instead
  (decision 5; a result outside the field's range leaves the field out as above): registry.json's result is then the one on the
  game's value, and status.json's tweak row has the value in effect (`"registry": [{"field": "health", "decision": "stacked",
  "value": 1000, "by": "..."}]`; `"decision": "registry"` for a field left out).
- The service reads which fields a registry edit wrote from kiln.registry's report (`report_json`); without kiln.registry (or before
  its stage ends) every tweak applies as written. A replayed package's stand-in (effect replay) is no such edit: like the
  package's own archive value it lies below a tweak.
- A relative registry edit (`mul`, `add`) computes on the game's value (or a resource patch's), not on a tweak's: the tweak lies
  below and is replaced, never stacked on.
- Materials mods add (`BuildingMaterialBlock`, `TerrainMaterialBlock`) are not registry entries: the registries name the game's.
- Gate: the four files of this service are the materials kinds' binder (`// gate: binder materials`, tools/gate).

## Ids
A building material is a byte in a cell, 128..255. The game uses 128..212, so 213..255 are free (43). Six of the game's ids have no item and only deprecated
surfaces (129, 131, 134, 137, 139, 156); they come after the free ones and take their config over, with a warning in kiln.log. 49 in all, for every mod
together. Walls have less: the build menu has room for 3 new wall materials ([below](#the-build-menus-pools-3-new-walls)).
- Live materials (enabled mods) take ids first, in sorted GUID order. A material's GUID is `UUIDv5(<mod>:material:<name>)`, or `<was>` after a rename.
- Kept materials (absent mods, below) come after every live one, also in GUID order.
- Past the room, a material is refused by name: `block buildingMaterial m00 (mod x): refused: the game has room for 49 new building materials across all
  mods`. The others load. Kept materials hold room and are never dropped for a live one.
- A save keeps a GUID per id and remaps on load, so an id may change between sessions. Never store an id; store the GUID, and ask `material_id` / `CellIdOf`.

## The build menu's pools: 3 new walls
The tighter limit is the pools, not the ids. A block item is placed with the game's shapes through its pool, and a player's game copies a pool into an array of
64 items every frame, the game's own items among them. A 65th item stops the game the moment a player is in a world: `SmallDynamicArray is out of elements 64`
in the game's log, then an access violation (client program `player_ui`, [docs/re/building.md](../../re/building.md) 1.2). So no pool may list more than 64:

| Pool | What goes in it | The game's | New ones that fit, across all mods |
|---|---|---|---|
| `BuildingDefaultMaterials` | a wall material's block item | 61 | **3** |
| `BuildingRoofMaterials` | a roof material's (`roof`) | 14 | 50 (so the 49 ids are the limit) |
| `TerrainMaterials` | a `placeable` terrain material's item | 56 | 8 (of the 11 terrain ids) |

- Live materials take pool room in sorted GUID order, the order ids go in, before they take an id, so every game with the same mods agrees. One past its pool's
  room is refused by name, gets no id and no item:
  `block buildingMaterial w03 (mod x): refused: the game's build menu lists at most 64 wall materials and has 61 of its own: 3 new ones fit across all mods`.
- A refused material a world has run with is kept as an absent mod's is (an id, its config, no item), so that world's cells of it stay:
  `... 3 new ones fit across all mods. A world has cells of it: it's kept as an absent mod's material is, so they stay`.
- A material defined from C# is checked against the same room when it's kept for the next start: `code: block buildingMaterial w03: refused: ..., and 3 are taken`.
- The pool writers refuse to serve a pool past 64 (the service turns off rather than stop a player's game), and kiln.log says what each pool holds:
  `worldtables: build menu pools: BuildingDefaultMaterials 61 + 3 of 64, BuildingRoofMaterials 14 + 0 of 64, TerrainMaterials 56 + 2 of 64`. `status.json` has
  `pools`: name, `game`, `served`, `capacity`.
- A material without an item takes no pool room: kept materials, terrain that isn't `placeable`. A `MaterialTweakBlock` adds nothing to a pool.
- The 64 is the client's code, not read from the game (`kPoolCapacity`, `merge.h`). After a game update, check the `cmp ..., 0x40` in front of that error in the
  builder, and the game's pool sizes with `tests/run.sh` and the game's `pools.bin`.
- Raising the 64 is a hook on the client (the builder at client `0x3cca80` and the readers of its 0x610-byte entries), not built: size M to L, and every reader of
  those entries has to be found and moved with it on each game update.

## Terrain materials
A terrain material is a cell's low byte 1..127, as the game's dirt, stone and ores are. The game uses 1..116, so 117..127 are free: 11 for every mod together,
a room of their own (`TerrainMaterialBlock`, section `terrainMaterials`). Evidence: [docs/re/building.md](../../re/building.md) 1.6.
- A new one is a copy of the config of the game terrain material it starts from (`like`, default `TerrainStone`): its sounds, friction, footing for NPCs,
  buffs (tar's stay pointed at, not copied) and strength, then what the block says (strength, `flatten`, `sliding`). Its GUID is
  `UUIDv5(<mod>:terrain:<name>)`; ids go as for building materials (live in GUID order, kept after, refused past the room by name:
  `block terrainMaterial o11 (mod x): refused: the game has room for 11 new terrain materials across all mods`).
- What digging gives: `like`'s loot, unless the strength says. `placeable` gives it an item (a clone of the game's stone, with its id and GUID in
  `equipment.voxelData`) in the pool `TerrainMaterials`, which the game's terrain shapes place from; digging then gives that item back, at `like`'s rate.
- Its look is a game terrain material's (`look`, default `like`): the same layers, by three per-id entries, `WorldMaterialBlending2Resource`'s baking table
  and `SimpleWorldMaterialResource`'s two layer infos (client only), and the particle class in `VoxelMaterialVfxDataResource` (both sides). Layers of its own
  are a cooker's job and not built: [Not proven](#not-proven).
- Code writes its cells with Kiln.Build (`Build.Add`, `Paint`, `Replace` with `(byte)handle.CellId`); worlds keep them as they keep a building material's:
  per world, and while the mod is away.
- `material_at` lists building materials first, then terrain ones (`cell_id` < 128), live first in each; the hash covers both, so a client with other
  terrain ids is refused like one with other building ids. A table writer for building slots skips terrain rows.

## Crafting props
A recipe can ask for props near its station (`RecipeInfo.requiredProps`, and a bit of `requiredPropsMask`). The game's table of them is `WorkshopRegistryResource.craftingProps`:
51 entries, each a GUID, an id (FNV-1a of the GUID), a place 0..63 in a 64-bit mask, a loca tag, and the item that places the prop. A placed thing is one by a
`RequiredCraftingProp {craftingPropId}` component, and a station's `CraftingInteraction.craftingPropsInRange` is the mask of the places of the props near it. 13 places are free for all
mods together.

- A prop block with `provides: true` (`PropBlock.Provides`) is read from `blocks/*.json` at boot (the sections `props`, `stations`, `containers`, `doors`, `beds`, `seats`), or from
  `define_json`'s `"craftingProps": {"<block>": {"key", "item", "name"}}` for a block of code. Its GUID is `UUIDv5(<mod>:craftingprop:<block name or its "was">)` (`BlockIds.Derive`),
  its item the block's item. The mod has to say `"clients": "mod"`: every game merges the table from the mods' files.
- Each live prop takes the next free place, in the order of the GUIDs as text, so every game with the same mods agrees. A 14th is refused by name. The entries are appended to the
  resource (`merge_crafting_props`); the game's own 51 stay as they are. The table's name tag for a prop is the name tag of its item (kiln.content's derivation).
- The status is `registered` when the boot merge has the block as defined, else `pending`, as for shapes: a block of code is in the table from the next start, and Kiln.Blocks makes
  the prop and a recipe that asks for it from then on (until then the log says so).
- `crafting_prop_count/at/index` (appended to the C table) list them and answer a GUID's place; `WorldTables.CraftingProps` and `WorldTables.CraftingPropIndex` are the C# side.
  kiln.content takes a recipe's `"props": [{"id", "index"}]`: each id is added to `requiredProps` and its bit to `requiredPropsMask`.
- The game's normal craft-request path checks that mask. Its automated factory path has no nearby-prop context: factory block recipes reject `NeedsProps` with a field error.
  The dedicated lab checks manual requests with a spawned guest; the menu, tooltip and a real player's request still need a client check.
- The handshake hash covers the props (their GUIDs and places) once there is one; with none it is what it was. A client whose props differ is refused with the materials' text
  ("the lists differ"): join with the same mods.
- A build whose `WorkshopRegistryResource` or `CraftingPropResource` doesn't resolve leaves crafting props out with a line in kiln.log, and keeps the rest of the service.

## Worlds and absent mods
Without Kiln's help, a world opened without a material's mod turns its cells to air: the game's load maps an unknown GUID to 0, and the next save makes that
final. So every world remembers each material it ran with (`kiln/data/worldtables/worlds/<world GUID>.json`: mod, block, strength). At boot, a remembered
material whose mod is absent stays in the GUID table and the registry with its last strength. Its cells stay and dig as before, a client draws the shader's
fallback for them, and a mod enabled again finds its walls.
- At boot it isn't known which world will load, so a material any world remembers is kept.
- `WorldTables.Forget(guid)` (C: `forget`) stops keeping one in every world: from the next start, a world's cells of it are lost when it loads.
- A world opened in a game without Kiln still loses them. Nothing here can prevent that.

## Client and server agree
Cells replicate as raw bytes with no table, so a client with other ids shows the wrong walls. `table_hash()` is 16 hex digits over the live materials' ids and
GUIDs (`0000000000000000` with none, and from a Kiln without this service). HELLO and WELCOME carry `kiln.worldtables` (the hash) and `kiln.worldtables.ids`
(`213=<guid>,...`, at most 4096 bytes: a longer list, about a hundred
materials, carries whole entries and ends in `+`, and then nothing is called missing only for not being listed). When they differ, the server refuses the client with a REJECT naming what differs, whatever `modSync` says except `off`:
`This server's building and terrain materials don't match your game's: brick-a (mod wt-mat-a) is id 214 here and 213 on your game. Join with the same mods, and restart
if you just changed them.` Kept materials aren't in the hash: they come after every live id, past what any client's render tables hold.

A material defined while the server runs waits for its next start (above), and until then a client that has it is refused. Since 0.2.0-dev.33.42 the text
then says who has to act: `This server has new building or terrain materials from Brick Pack that come in when it starts again. The server needs one more restart;
restarting your game doesn't help.` (material pools that wait: `new building material choices`.) The server compares what waits, by GUID and a pool by its name, with the client's lists, so a client of any version reads it.
Ids that differ only because the new materials move them aren't named. What the restart doesn't settle follows after `Apart from that:` in the text above, and
then, or with a list cut by the limit, or for a pool, `restarting your game doesn't help` is left out. When nothing the client has is waiting, the text is the one above.
A dedicated server's log says it once, and again when the number changes: `restart needed: 3 new materials (from Brick Pack) wait for the server's next start;
until then nobody with these mods can join` (without the last part with `modSync: off`). Materials that a native mod gives to `define_json` itself aren't counted in either.

## Table writers (new material slots)
A service that owns a table per material (the client's render tables: `BuildingMaterialBlendingResource`, `GiVoxelBuildingMaterialResource`,
`BuildingMaterialParametersResource`) adds a writer and writes its table from the ids given here:
```c
static const KilnWorldTablesApi* WT;
static void KILN_CALL write_tables(const KilnWorldTablesApi* wt, void* user) {
    for (uint32_t i = 0, n = wt->material_count(); i < n; ++i) {
        KilnWtMaterial m = {sizeof m};
        if (wt->material_at(i, &m) != KILN_OK || m.state != KILN_WT_LIVE) continue;
        const uint32_t slot = m.cell_id - 128;   // the render tables' index
        // m.definition: the block's JSON as written, with its "surface"; m.mod_dir: where its files are
        // ... build the slot, then resource_put the table through kiln.assets
    }
}
static void KILN_CALL on_ready(void* u) {   // in on_ready: the merge runs after every service's on_ready
    WT = api->service((KilnStr){"kiln.worldtables", 16}, 1);
    if (WT && WT->state() != KILN_WT_OFF) WT->add_writer(owner, &write_tables, NULL);
}
```
- Writers run once, on the game's thread, after the ids are known and before the game's reads. A writer that can't do its table logs why and leaves it; the
  service's own tables stay merged.
- Only live materials get a slot. A table's count (`layerCount`, `materialCount`) should end at the last live id, so a kept id is past it and draws the
  shader's fallback.
- A reused id (`m.reused`) replaces a deprecated slot's data in place; others extend the table.
- `first_new_id()`: the first id after the game's own entries (213 on the current builds).

## Fail safe
Every layout comes from the game's reflection in the running exe: field offsets of the registry, its configs, the world resource, the pools and blueprint
items, and the hardness and class enums, checked against the names mods write. A type or field that doesn't resolve, a resource that isn't there or doesn't
read as its layout says, or kiln.assets refusing a table: the service turns off, nothing is served, and kiln.log says why:
`worldtables: this game build doesn't resolve: keen::BuildingTerraformingConfig has no field healthPoints. The game's tables are untouched: material blocks are
off this session`. `kiln/config/worldtables.json` `{"enabled": false}` turns it off too.

## Status
- kiln.log: every tweak (`tweak hard-wood (mod x): WoodRough (143): hardness SlightlyHard -> ModeratelyHard`), every material with its id, what was refused,
  the hash.
- `kiln/data/worldtables/status.json`, `WorldTables.StatusJson()`, C `status_json`: state, hash, ids, tweaks (with the strength fields the materials registries decided), shapes (item, id, size), errors, refusals, and each table's bytes and
  FNV-1a against the game's.

## Tests
```sh
export KILN_OUT=<build dir>
native/build.sh kiln-core kiln-proxy kiln-assets kiln-worldtables
dotnet build mods/tests/worldtables-test/WorldTablesTest.csproj -c Release -o $KILN_OUT/mods/worldtables-test --artifacts-path $KILN_OUT/dotnet
dotnet build mods/tests/worldtables-test/fixture/WtFixture.csproj -c Release -o $KILN_OUT/wt-fixture --artifacts-path $KILN_OUT/dotnet
tools/lab/lab.sh new mylab <port> --save <savegame dir>
tools/deploy-server.sh <labs>/mylab --policy any
mods/tests/worldtables-test/run.py --lab mylab --port <lab transport port> [--low]
```
Terrain materials: `native/services/worldtables/tests/run.sh` with `KILN_TERRAIN_RES=<folder of the game's tables>` merges two into the game's own tables,
then `tests/terrain_roundtrip.py <folder>` decodes the results with tools/kfc and checks each says exactly that and nothing more. `mods/tests/terrain-test/run.py
--lab mylab` (with `mods/samples/TerrainSample` built into `$KILN_OUT/mods/terrain-sample`) runs six starts: ids and refusals, C# against JSON, cells written
and read back, the game's TNT by strength, the served registry decoded, restarts, the mod removed and back, the 12th refused.

Each scenario is one server start; the save carries over: no mods (tables byte-identical to the game's files, the game's own explosion on four
materials), a tweak that changes nothing, tweaks (Unbreakable, a softer and a harder category, health), bad blocks, a layout that doesn't resolve, a new
material (its id, its dig, its item in the pools), a restart, a mod list that moves the id, the mod removed (walls stay) and back, the handshake with fake
clients, a forgotten material, the limits (4 walls and 47 roofs: the 4th wall refused by the pool, 49 ids placed and one refused, every pool at most 64; then a
wall that sorts first pushes out one the world ran with, which is kept), and a tweak from C# across four starts. The host test (`tests/run.sh`) checks the
pools' room and refusals on synthetic tables, and with the game's `pools.bin` that its pools list 61 walls, 14 roofs and 56 terrain items. `kiln/config/worldtables.json`
`{"testMissingField": "<field>"}` is a test hook: the service reads the layouts as if the game lacked that field.

## Not proven
Nothing here has been drawn by a client. A client's own registry only feeds its cursor and movement, as far as the code shows; the render tables come from a
table writer. For terrain: how a new id looks, its far form and particles, its sounds and friction underfoot, the terrain shapes placing a placeable one, and
what an id with no layers draws (a client that lacks the look tables' entries). Terrain layers of a mod's own (textures) aren't built: an entry past the
game's 222 layers (2 free) and texture layers past 499 (269 free), cooked as kiln.surfaces cooks building maps; past 224 layers the buffers have to grow,
which needs the shaders read and a GPU check (M). New terrain in the world's own generation isn't built either: the world is baked tiles, so it takes a
cooker for the tile format or a hook where tiles are read (L, docs/re/building.md 1.6).


## Custom building-material pools (dev.29)

`BuildingMaterialPoolBlock` defines 1..64 distinct resolved building-material item IDs, in selector order. Each entry sets exactly one of `Material` (a named same-mod or `other-mod:key` building-material reference) and `GameMaterial` (a stable building-material catalog name). A `GameMaterial` entry is the block item that places that material, the one the game's own build menu lists for it (`WoodRough` is Rough Wood Block), not the material's loot item (Wood Logs), which several materials share. Cross-mod references need an enabled declared dependency. A missing material/mod/item is refused; duplicate resolved IDs, malformed entries, over 64 entries and roof disagreements are argument errors, and the `ArgumentException` names the entries (`materials[20] (gameMaterial StoneRough) and materials[38] (gameMaterial StoneRough) are the same building item 2175686957`). Terrain materials and deprecated game slots without block items cannot be selectable entries.

`BlueprintBlock.MaterialPool` opts only that new shape into a pool. Its item carries the pool's 16-byte GUID through `Draft.Refs["equipment.voxelBlueprintMaterialPool"]`; the shape-table writer does not create that item. The native item reference validator accepts that GUID only on the item worldtables bound to it: a shape of the pool's own mod or of a declared dependency, roof agreeing (a binding the handshake hash covers), also when copied with `item:`; never a vanilla shape, another mod's item, an unknown or deferred pool, or an edit outside a definition's kitbash. A refused pool refuses dependent blueprints, each with one sentence naming its `materialPool` (no such pool, another mod's without the dependency, the other roof kind, or a refused pool). No fallback changes a vanilla or foreign shape. Only an accepted pool takes materials out of the automatic wall/roof appending, and only its own mod's or a declared dependency's: a refused pool, or a reference without a dependency, removes no material from those lists by itself. A game build whose pool table fails one of the writer's checks refuses every pool by name with the reason and returns materials to ordinary selector fitting; blueprints bound to a refused pool are refused too (both sides decide the same on the same build). Game-name members remain in their original vanilla pools. Sharing one material across groups consumes one material ID and one entry in each group. If cell-ID allocation refuses a member, its pool is refused and ordinary selector fitting runs again for materials no surviving pool groups. A material a world remembers is retained, within the available cell-ID room, if it no longer fits as a live material; dropping a selector pool does not remove that world’s material GUID.

Rows are appended at boot, sorted by pool GUID; members retain declared order. Their ID is FNV-1a over the GUID's 16 game-order bytes. Both relative fields are rebased and the equipment slot is copied from the matching wall/roof row. Reflection is read from the executable actually running; an unsupported field or reference size makes `worldtables.material_pools` unavailable with its reason on that side. There is no UI hook, pagination, widened cell ID or world-local ID allocator.

`WorldTables.GetMaterialBudget(WorldMaterialCategory.Building/Terrain)` and `GetPoolBudget(name)` read immutable process snapshots under `worldtables.budgets`. The game's own usage is read from its tables at start, as they were before Kiln's merge (a game update that adds materials or pool entries is counted as the game's): on server build 26430253 that is 128/79 and 127/116 (the 49 building slots are 43 unused and six deprecated reusable ones), and 61 walls, 14 roofs, 56 terrain and five overgrowth entries. Every pool has capacity 64. A new pool has GameUsed=0 and KilnUsed equal to its served membership count, including entries naming game materials. Retained occupancy is Reserved. A startup metadata check enables owner observation when custom boot rows exist. A replayed receipt is adopted by the exact loaded ModContext without another Define or pool API call. Once observation runs (custom boot rows, or a mod's pool or budget call), it costs one read of the service's state and revision a tick; the status is read and parsed only when they change, or once when the mods have loaded, and a read that fails is read again at the next change. A client polls from kiln.client's Post alone. A profile whose mods never use Kiln.Blocks does not load the observer. A reload cannot automatically take a retired real owner's row: it must define the row again. An unloaded owner cannot unregister an engine boot row: once the core says the owner is revoked, its receipt becomes Retained at Post and its pool entries remain Reserved until restart (a Post without the owner's Pre alone does not). Unknown pools return NotFound with zero counts and Available=null; temporary unreadiness also returns zero counts. Uncertain external material occupancy is not reported as free room. These snapshots are not per-world and Expanded stays false.

```csharp
#pragma warning disable KILNX028 // shared dev.28 capacity/registration types
var result = Blocks.Define("walls", new BuildingMaterialPoolBlock {
    Name = "Cold Walls", Materials = [new(Material: "ice"), new(GameMaterial: "WoodRough")]
}, new DefinitionRegistrationOptions(DefinitionTiming.AllowNextStart));
var receipt = WorldTables.GetMaterialPoolRegistration(result.RegistrationId);
```

The explicit-options overload is synchronous and requires `worldtables.material_pools`. Registered means an identical canonical definition is already in the served boot table, with SlotsConsumed equal to its entry count; it does not mean the menu drew it. A new/changed late definition with RequireRegistered returns RegistryClosed and writes nothing. AllowNextStart may persist AcceptedNextStart with zero live slots. Known missing bases, collisions and capacity refusal do not become successful deferred requests. The definition and stable receipt ID are one checksummed envelope in profile-local `worldtables/pending/<mod>/@pool-<definition-guid>.json`, written through a flushed temporary file and atomic rename. Boot refuses and reports a torn envelope, rechecks admission and exposes the new receipt outcome. An identical repeat does not charge or write again. A stored pool is its mod's standing request only as long as the mod still asks for it: when its mod was loaded at this start and did not define that pool again (a block of another kind with the same key does not count) by the time the world runs, the prune removes the file, as it does other blocks kept from code (the row served now stays until the restart; the next start has no row and the hash it had without the pool). A pool defined again later in the same session is stored again. A mod that is not loaded keeps its stored files, each noted once as kept (`status.json` "kept"), not refused. `WorldTables.RemoveStoredMaterialPool("mod:key")` removes one by name (false: none was stored). A live boot table cannot be unregistered mid-process.

With `<KilnBakeWorldTables>true</KilnBakeWorldTables>`, the SDK bake records every world-table section a mod's C# declares (building and terrain materials, tweaks, blueprints, crafting props, pools, and strength or surface sections) in `blocks.tables.json`, each block reported with its own kind: an opted-in mod has that offline snapshot from its first start, as data files are. World-table baking defaults to off so existing C# definitions can still depend on runtime settings or the world; opt in only for definitions independent of those conditions, since a baked definition wins even when runtime code changes or omits it. Turning the option off cleans an earlier SDK artifact; offline recording reports pending/refused, never a live game registration, and writes no real game profile. Data files are the direct first-start route. Registration and capacity notices are deferred to Post; an accepted next-start definition changes no live counts. `MaterialTableChangedEvent` distinguishes deferred definitions from applied hash changes with `Deferred` and old/new hashes. Events carry copied immutable data and no game pointers.

Stored requests use the shared bounded pending store below the service's trusted `kiln/data/worldtables` folder. Only descendants are walked without following links; player-managed installation ancestors remain supported. Writes flush before rename. Limits are 4,096 files, 65,536 bytes per complete envelope, 268,435,456 bytes total, and bounded directory inspection; oversized requests fail at write time. A missing store is empty and silent. Unsafe/unavailable files are named once and left in place.

The process freezes the boot file set and SHA-256 fingerprints before managed mod code runs. Replay uses the enabled profile, executable side and accepted boot-generation filter before reading any pool definition. Disabled, removed or excluded mods do not replay; changed/new files wait for another process. Authored/OnBoot definitions take precedence over older pending requests, whose receipts become Superseded. Pool rows publish once at boot, before ordinary OnLoad; newer OnLoad definitions are next-start requests and cannot rewrite a served row. Successful pool envelopes remain boot input across restarts while their mod still defines them (unlike a dynamic buff clone's settled request).

Canonical pool GUID/id, ordered item IDs and blueprint-to-pool bindings enter the handshake under `kiln.materialpools.v1`. The existing network gate consumes that hash before custom block/template streams. A join refused over pools names the pool and which side lacks it or differs (HELLO's `kiln.worldtables.pools`: a digest per pool of its GUID, roof, members and bound shapes); a current peer with no pools sends an empty field, while a peer older than dev.29 sends none and reads the old text. No custom pools preserves the existing fixture hash `78445d0c05b1c25e` exactly; package matching still applies independently.

**Verification boundary:** these paths ship enabled when their inputs resolve. Native sanitizer tests use synthetic resources and original resource bytes from both executables; managed tests use a scriptable fake. The lab proof (`mods/tests/material-pools-test`: 18 cases on two dedicated-server labs, server build 26430253) has passed; a real client has not run it. Registry ingestion, exact menu contents/order, preview, cost, surface/loot, restart/rejoin and real peer refusal remain the coordinator's lab and `17-material-pools` guided check. Do not treat a fake or served byte dump as proof of those outcomes.

## Scaled game shapes (0.2.0-dev.32.16)

`ScaledShapeBlock` (section `scaledShapes`) makes one of the game's building or terrain shapes 2, 3 or 4 times bigger each way, as a hammer
entry of its own. A mod names the game shape by its Kiln id (`game:` and its item's debug name in lower case, with `~` and the GUID's first 8
hex digits when two items share a name; `WorldTables.GameShapes` lists them) and never by anything of the game's own: kiln.worldtables reads
the game's shapes' table at the merge (`read_shape_entries`, entry stride, size and cell bytes from the table itself) and the items' model
references from the game's reflection (`ItemInfo.equipment.voxelObject` / `terrainVoxelObject`, `read_item_model_refs`).

- **The table entry**: the game shape's own, each cell `k x k x k` cells (`scale_cells`: a building shape's bits, a terrain shape's fill
  bytes), under the clone's item id, merged like a `BlueprintBlock`'s. A refused one names its block (`block scaledShape <name> (mod <id>)`).
- **The preview model**: the game shape's `keen::VoxelModelResource` with its size and cells `k` times (`scale_model`), served under the
  clone's own GUID; when the game's model doesn't read as one, the cells are drawn as a `BlueprintBlock`'s are (status: `preview: "cells"`).
- **The item**: Kiln.Blocks clones the game shape's item. Its placement and snapping boxes, the snap boxes' offsets, the basement height and
  every placement collider's centre and half size are kiln.gamedata's `{"mul": k}` on the game's own values (whatever they are on a build);
  its `voxelObject` (or `terrainVoxelObject`) is its own GUID; its name is the game shape's and the factor (`Wall ×2`) unless the block names
  it. Nothing here is a number of the game's compiled into Kiln.
- **Bounds**: a scaled shape fits in 32 cells each way, as every shape, and its box (its ghost) is at most 4,096 cells. Both are checked when
  the block is defined, against this start's table, and the refusal says by how much: `x4 makes it 64 x 64 x 8, and a side of 64 cells is
  past the 32 a shape fits in (16 m)`. `GameShape.WhyNotScale(k)` gives the same answer beforehand.
- **Timing**: as every shape, from a data file at the first start; from C# kept and there from the next (`Pending`, then `Registered`).

**Ghosts past the game's own room (client).** The client draws a shape's ghost from a preview object with room for 1,024 cells on the builds
of 2026-12; a fill past that gives up and shows nothing, while the placement itself works. On a client whose start has a shape with a box
of 1,025..4,096 cells (a scaled one, or a mod's own `BlueprintBlock` or terrain shape that big), kiln.worldtables puts two mid hooks in
(`preview.cpp`): at the fill's size check a fresh preview object gets room for 4,096 cells and a bitset of as many, with Kiln's allocator
in the game's allocator interface, so the game's own destructor frees it; the rotation's stack copy gets the same allocator. An object the
game's room holds is left as it is, and a start with no such shape installs nothing. Every offset and slot comes from sigdb
(`sigdb/symbols/client.d/shape-preview.json`, feature `worldtables.preview_layout`, resolved on the four clients), checked against each
other (`preview::check`) before anything goes in. Evidence: [docs/re/building.md](../../re/building.md) 1.7.

| Capability | What it says |
|---|---|
| `worldtables.scaled_shapes` | the game's shapes read on this build (`WorldTables.ScaledShapesAvailable`); pending until the game's resources are ready, off with the service or when the shapes' table doesn't read |
| `worldtables.shape_preview_large` | client: ghosts of up to 4,096 cells (`WorldTables.LargeShapePreviewAvailable`, `WorldTables.ShapePreviewCapacity`); `wrong-side` on a dedicated server; off when `worldtables.preview_layout` or kiln.hooks' `code_state` is missing, when another module changed either site, or (`faulted`) when its hooks could not go in |
| `worldtables.preview_layout` | sigdb feature (client): the preview object's layout and both sites resolved |

Status (`status.json`): `gameShapes` (id, debug name, item, size, filled cells, terrain, model), `gameShapesWhy` when the table doesn't read,
`shapePreview` (`gameCells`, `capacity`, `armed`, `grown`, `why`), and on each scaled shape of `shapes`: `of`, `scale`, `base`, `terrain`,
`previewCells`, `preview`. Host test: `native/services/worldtables/tests/test_merge.cpp` (`scaled_shapes_test`, `shape_preview_test`);
managed: `managed/tests/Kiln.Blocks.Tests/ScaledShapeTests.cs`.

**Not proven in a game.** No client has drawn a scaled shape or a ghost past 1,024 cells, placed or snapped one, or dug one up: how it feels
in hand, and the scaled colliders' fit are unverified. That no other game code reads the preview object past its own room is a static
reading of client 27063612 only (docs/re/building.md 1.7, "Who reads the object"). A ramp or
other part-filled shape scales by repeating each cell, so its slope is stepped `k` times.

## Changelog

- **0.2.0-dev.30.7:** a blocks file holding only `toolBrushShapes` or `toolMaterialPools`, as `KilnBakeWorldTables` writes
  `blocks.tables.json` for a mod whose only world-table block is a building tool, is read at startup. Before, such a file was
  skipped unless it also had another section, so the tool's items and recipe were missing. Thanks bisdat (kiln#129).
