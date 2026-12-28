# The voxel world, building props and the terrain save (server svn 1285601): evidence for kiln.build

Build: dedicated server Steam 26404334 / svn 1285601, exe sha256 `c5c9fe50…`, image base `0x140000000`; addresses are
RVAs. Old build 1273043 in brackets where checked (every sigdb entry resolves on both).
Sources: EMF 0.3.3 docs (MIT; `engine_parts/world_building_daytime.md` §3-5), ShroudForge's world editor (MIT;
`modules/game-runtime/native/voxels/*`: the VoxelGrid interface roles and the block writer's data-flow contract), the game's reflection
records (`keen::impact_nodes::Terraforming`, `ItemInfo`, `EquipmentSetup`, `BaseIdComponent`), capstone, Ghidra 12.1.2
headless decompiles (no auto-analysis), and the lab `build` (a copied save, no player).
Tags: **[dis]** disassembly, **[dec]** decompile, **[refl]** reflection, **[cap]** sigdb capture
(`sigdb/symbols/server.d/build.json`), **[rt]** runtime (kiln.log quoted).

## 1. Summary

| Question | Answer |
|---|---|
| Cell format | u16 per 0.5 m cell: low byte material, high byte fill 0..255 (255 solid, 0 no matter). Materials 1..127 terrain, 128..255 building-block materials. The game writes a surface's material on the air cells next to it (fill 0). |
| Grid | level 6 of a 7-level baked pyramid; cell = 32 m / 2^6 = 0.5 m; origin (0, 0, 0); 20480 x 20480 cells (10240 m); streaming tiles of 256 x 256 cells (128 m), 80 x 80. Corrected dev.28 [static] [data]: below 0 falls back to `ff01`, but that is not an unbounded usable world; scene reset bounds and packed store coordinates impose separate limits (§9). |
| Read | the `ecs::VoxelGrid` singleton's published interface, slot `read(Request*, wrapper)` |
| Write | the engine's block writer `0x83fa70(VoxelWorld*, Span*, dims, origin)`, which commits 8x8x8 blocks through the store commit `0x83f6e0`, the sink shared by the building and terraforming kernels; it tracks changes per peer (replication). |
| Streaming | a dedicated server keeps only tiles near bases (and players) resident. Reading a cell touches its tile's chunk resource and the resource system loads it within ~1-3 s; an unloaded tile reads only the store's edited blocks (generated terrain reads as air). |
| Saved? | **only inside base build zones**: the save writes one terrain blob per region of a list built from BuildZoneSystem's base zones; everything else regrows at the next restart (the game's rule). Kiln appends its own regions to that list (hook on `0x932a40`). |
| Props | the building helper `0x2248e0` spawns the template with CurrentTransform, DisableRandomLootOnDestroy (1 byte) and UsedItem (4 bytes, when an item is known). Kiln spawns the same components through the core's SpawnWrapper. |
| Bases | `BuildZoneSystem` list 0: `{data, count, capacity, grow}`, entries of 0x48 bytes. |

## 2. The VoxelGrid interface (reads, readiness)

- `ecs::VoxelGrid` is registered as a world singleton by `0x61efd0` from `world+0xe17e38` **[dis]**. The GameServer
  setup (`0x7af7c0`) builds a 0x48-byte interface on its stack and hands it to `SetVoxelInterface` `0x67f4e0`, which
  copies it to `grid+0x28` (`movups [rax+0x28], xmm0` …) **[dis] [cap build/grid.interface]**:

  | qword | value | role (ShroudForge's naming) |
  |---|---|---|
  | 0 | `GameServer+0x1770` | wrapper (`wrapper+8` = the VoxelWorld) **[cap build/wrapper.world]** |
  | 1 | `0xa3f530` | read: `bool (Request*, wrapper)` → `0x836910(Slice<Request>{req, 1}, VoxelWorld)` |
  | 2 | `0xa44870` | origin: copies `VoxelWorld+0x30` (float3) |
  | 3 | `0xa44b60` | ready: `bool (wrapper, float4* point)` → `0x840b70(VoxelWorld, copy, level 6)` |
  | 4 | `0xa45c20` | occupied (byte-identical clone of ready → `0x848290`) |
  | 5 | `0xa45c50` | slot 4 (`0x847fc0(world, ?, 6)`) |
  | 6 | `0xa44970` | region (`0x840280(world, ?, int3, int3)`) |
  | 7, 8 | `GameServer+0x1730 + 0x290`, `0x100` | allocator |

  Kiln checks at run time that slots 1 and 3 equal the sigdb symbols `build/VoxelGridRead` / `build/VoxelGridReady`.
- Request (48 bytes): `{u16* data; u64 count; u32 dims[3]; u32 level; i32 origin[3]; u32 pad}` **[dec 0x836910]**. Per
  8³ block (`0x8369c0`): the store's map (`store+0x120`, or `+0x1f0` first when `store+0x2c0` is set) else the
  generated tile (`0x82f840`, the chunk resource via `0x8450e0`); y < 0 → `0xff01`. Output index `(z*dy + y)*dx + x`.
  Returns false when a tile was not resident (the cells are still filled from what was).
- VoxelWorld layout, from `0x840b70` **[dec] [cap]**: `+0x14` initialized, `+0x30` origin float3, `+0x40 + level*0x28`
  levels `{u32 tile_size_x_cells, tile_size_z_cells, count_x, count_z; …; u32* handles @+0x18}`,
  `+0x160` resources, `+0x174` reader lock (dev.28 correction [static]: the first pair are tile sizes, not coordinates),
  `+0x1220` store, `+0x1a34` global task; store `+0x118` lock, `+0x2c0` layer flag, `+0x2c1` "resync all peers",
  `+0x2c3` unavailable. Cell size = `32.0` (`0xbe8e5c`) / 2^level **[cap build/voxel.base_size]**.
- **[rt]** `voxel world: VoxelWorld 00000000AE4119D0, origin (0.00, 0.00, 0.00), level 6 cell 0.500 m, tiles 80 x 80 of
  256 x 256 cells (10240 x 10240 m)`; store flags in the lab: `+0x2c0 = 0`, `+0x2c1 = 1`, `+0x2c3 = 0`.

### Cells as the lab world stores them [rt]
```
column (3800, 1430) = a player's house:       column (3024, 1552) = an empty plateau:
  841.0.. air 0000                              903.0.. air 0000
  840.5 2801 grass, fill 40 (roof surface)      902.5   0001 grass material, no fill (air above the surface)
  839.5 ff01 grass (roof)                       902.0   8201 grass, fill 130 (the surface)
  837.5 ff42 material 66 x4 (ceiling)           901.5   ff01 grass
  837.0 008f material 143, fill 0 (room air)    ...     ff02 dirt
  833.5 0000 x7 (the room)
  833.0 008f
  ..    ff02 dirt
```
- Item → material: ItemInfo is the reflected resource struct; `EquipmentSetup @ +0x104`, its
  `voxelData: ChangeVoxelData @ +0x33c` → `isBuildingVoxel @ +0x440`, `placeVoxelMaterial @ +0x444` (16-byte ref),
  `placeVoxelMaterialId u8 @ +0x454` **[refl]**; PlaceBlueprint reads exactly these (`or rcx,[rax+0x444]`,
  `movzx eax, byte [r14+0x454]`) **[dis] [cap build/item.material_ref, item.material_id]**. All 74 block items map to
  128..212, e.g. Refined Stone Block 128, Rough Wood Block 143, Rough Stone Block 155, Straw Roof Block 169, Granite
  Block 192, Moonstone Block 212 **[rt]** (`build debug: item 2012474258 material 143 …`).
- `placedEntity @ EquipmentSetup+0x2bc` = ItemInfo `+0x3c0`: the template a prop item places (`or rcx,[rax+0x3c0]` in
  `0x22b260`) **[refl] [dis] [cap build/item.placed_entity]**.
- The store commit's "uniform block" test **[dis 0x83f6e0]**: a block compresses to one value only when every cell is
  `0x0000`, or material 1..127 at fill 255: building materials and partial cells are always stored per cell.

## 3. Writing: the block writer and the store commit

- `0x83fa70` (`build/VoxelWrite`) `void (VoxelWorld*, Span{u16* data; u64 count}*, u32 dims[3], i32 origin[3])`
  **[dis]**: loops z, y, x in steps of 8 (dims must be multiples of 8), copies each 8³ block from the source (index
  `((z)*dy + y)*dx + x`) into a stack block and calls the commit `0x83f6e0(store = world+0x1220, &blockOrigin, level 6,
  &Span{block, 512}, flag = store+0x2c0)`. It is reached from the terraforming impact (`0x18e0b0 → 0x2284a0 →
  0xa3dae0 → 0xa32c00 → 0x83fa70`) and from 11 more brush kernels (`0xa30180 … 0xa35b40`) **[dis]**: ShroudForge's
  contract (one call; `[rcx+0x1220]`; `[store+0x2c0]`; count 512; level 6) matches unchanged.
- `0x83f6e0` (`build/StoreCommit`): takes the store write lock (`lock add [store+0x118], 0x10000` … `0x7fff0000`),
  checks uniformity, compresses (`0x845960`, fallback `0x7f7c40`) and inserts with `0x83ea70` into the 32-cell chunk map
  (`key & 0xffe0`, 64-entry LRU of hot chunks). Its other callers: `0x84aed0`, `0x851820`, `0x852ee0`, `0x8535c0` (the
  game's own edit paths). **[dis] [dec]**
- Replication: `0x83ba40(store, stream, peer, …)` serializes changed blocks per peer (32 peer states of 0x138 bytes at
  `store+0x2c8`; `store+0x2c1` set → every peer resyncs) **[dec]**: any store commit reaches clients through it.
- Kiln widens every write to whole blocks (reading the cells around it), commits **only the blocks whose cells
  changed** (an unchanged block would turn generated terrain into a stored edit) and reads the box back:
  `shape rc 0 flags 0x43 changed 144 blocks 8 …` (CHANGED | VERIFIED | KEPT) **[rt]**.
- Thread: the tick thread (Pre/Post): no world job runs; the functions take their own locks.

## 4. Streaming on a dedicated server

- Right after boot only the 2 x 2 tiles around the base are resident (`tiles` map: `4 of 6400 tiles loaded`) **[rt]**.
- `0x8450e0` (chunk-resource lookup used by the reader) stamps the entry with the resource system's frame counter
  (`resources+0x1f8`) even when it is not loaded, and the resource system then loads it: a tile read once at
  (3000, 1430) was resident 2.5 s later and stayed while touched **[rt]**. Requesting 256 tiles loaded 199 in ~12 s and
  evicted older ones (the base tiles were reloaded by the game shortly after) **[rt]**.
- Without the tile, reads return only the store's blocks: below a player's base the column read air under 772 m
  **[rt]**. Kiln therefore refuses edits whose box is not resident (`KILN_BUILD_R_NOT_LOADED`), asks for the tiles, and
  the managed API waits for them.

## 5. What the game saves: base regions only

- Save state machine `0x7c3aa0` (server thread, serverSaveTick): `0x932a40(&result, Array<Region>* list,
  BuildZoneSystem* = [ctx+0x30])` builds the list: for every BuildZoneSystem base zone with `+0x46 == 0` a 0x30-byte
  region `{BaseId[16] (zone +0x30), float3 min, pad, float3 max, pad}` **[dec] [cap build/SaveRegions,
  save.zones, zone.abandoned]**. For each region it calls `0x83db00 → 0x83d200(stream, store, aabb, world+0x1bc)`,
  which writes the store's level-6 chunks (`store+0x128` map, key top u16 == 6) overlapping the region (touching
  counts), with a 0x1000-byte material table **[dec]**.
- Load (`0x7c0560`, case 6): every per-region blob in the save is applied (`0x831f90 → 0x830e30` into the store),
  without checking for a base **[dec]**.
- **[rt]** a pillar written on the plateau (790 m from the base) was gone after a SIGINT restart; the same write inside
  the base zone's corner (3836, 797, 1470) was back. That is the game's own rule: terrain outside bases resets.
- Kiln keeps the 16 m chunks its writes touch (unless `KILN_BUILD_F_TRANSIENT`) in
  `kiln/data/kiln.build/regions/<world GUID>.json` (world GUID from kiln.saves) and its hook on `0x932a40` appends greedy-merged boxes after the game's own
  entries (`BaseId = "KILNBILD" + index`), growing the array with the game's grow callback. **[rt]**
  `save regions: the game's save now writes 1 Kiln box(es) (4 chunk(s)) after its 1 base region(s)` and the plateau
  pillar survived the restart (`column (3024, 1552)` identical before and after).
- The builder is called twice per tick for some seconds after boot and at each save (245 calls in the first minute)
  **[rt]**. Those are three different callers, and only one of them is the save: §12. Since kiln#136 Kiln's boxes go
  into the world save's list only, and only for kept chunks the base entries of that list do not save whole.

## 6. Props: the building helper

- `Building_spawnProp` `0x2248e0` (PlaceProp `0x2253d0` calls it) builds the spawn components **[dec] [dis]**:
  `CurrentTransform 0x027ac564` (0x38), `DisableRandomLootOnDestroy 0x72462ce1` (1), `UsedItem 0x0b02361d` (4, when
  the item is non-zero), `CollisionFeedbackMaterialComponent 0x38349d86` (0x2c, only when its GUID argument is
  non-zero; PlaceProp passes zeros), then the queued create `0x5fb340`. Component flags from EMF's components list:
  UsedItem `is_dynamic, savegame_relevant, hidden`; DisableRandomLootOnDestroy `server_only, is_dynamic`.
- Kiln spawns the same set with SpawnWrapper (immediate, tick thread). **[rt]** `place prop: 2542
  Prop_Decoration_T1_Storage_24 item 213939880 … flags Placed, Saved`; after SIGINT and kill -9 restarts `6 of 6 props
  back` (so they stood in a base: outside one the game saves no prop, [spawn.md](spawn.md#persistence)).
- Player-placed props carry UsedItem (a player's chests, workbench, torches, doors: `item 4044650321` …); world props
  (scatter loot, stones) do not.
- Child entities (lights, offers) are created inside the parent's create; Kiln lists only root entities (record
  `+0x14` parent = 0).

### Placeholder pieces: the red X (report of 2026-12-08) **[data]**
Read with `tools/kfc` over the game's data 1321983 (2026-12-08; reflection from client 27234833), nothing run:
- *Fake Stair Passage* (`Base_Stairs_Secret_Fake`, ItemInfo `0ca1aee3-11fd-4a11-9abd-e61603aa25ad`, item `1305097602`)
  places template `51d3cb9d-091d-40fd-9901-1196d5da7fb2`. Its `ModelResource` is `7d903b36-3f27-4b6c-9970-b39a7326a82d`
  `dummy_objects_exit`: one 1.85 m X-shaped mesh (88 vertices, 44 triangles) with the material `dummy_red`. Its
  `ColliderResourceComponent` has one collider with no shape (`dataArray` and `joltObjects` empty, no `isA` flags), so
  nothing (the hammer, interaction) can hit it. The item's `placementAABB` is all zero and it has no `placementColliders`
  (`Base_Stairs_Secret`: ±1.875 m and a box). The template is the family's base `Base_Secret_Fakes` (`61d5d0d1`: the
  same 21 components, model and empty collider) with only the fake pieces' tag added: an unfinished piece.
- The other 11 *Fake* pieces (doors, floor passages, shelves) have their own models and a solid collider (e.g.
  `Base_Door_Secret_Stone01_Fake` `c68bcd75`: model `044f0cdf`, `Solid, Walkable, Combat, Sight, BlockCamera…`).
- 249 templates use `dummy_objects_exit`, nearly all `Base_*` family templates that nothing places. Of every ItemInfo
  in the game, only *Fake Stair Passage* places one of them.
- Nothing in the game gives it. Of all 92,960 resources, only its own ItemInfo and the item registry
  (`ItemRegistryResource` `3064d35d`) hold the item's GUID, and only the ItemInfo and the template collection hold the
  template's: no recipe, loot table, trader or knowledge. No recipe in the knowledge data has it either
  (`launcher/src/editor/data/conhecimento.json`, no `r` entry with item `1305097602`). *Secret Stair Passage*
  (`Base_Stairs_Secret`) is in the same position (finished, but nothing gives it).
- So the X is the game's own data, drawn wherever the piece goes, with or without Creative or Kiln's build waivers.
  Kiln's Creative catalogue listed the item (its name has none of the hidden words); since 0.2.0-dev.33.4 it skips it
  (`CreativeCatalog.Unfinished`, `managed/services/Kiln.Rules/CreativeServer.cs`). A placed one is taken away with
  `Build.TryRemoveProp` (it is a placed, saved prop; [rules.md](../kiln/services/rules.md#a-placed-object-that-will-not-go-the-red-x-fake-stair-passage-report-of-2026-12-08)).

## 7. Bases: BuildZoneSystem

- `BuildZoneSystem_addZone` `0x916320(bzs, list, flag, ownerKind, WorldAABB*, entity, abandoned, BaseId*)`: list 0 →
  `bzs+0x10` (bases), 1 → `+0x38` (no-build), 2 → `+0x60` (dynamic, around creatures/NPCs) **[dis] [cap bzs.*]**;
  append `0x952ae0`: entries of 9 qwords (`lea rcx,[rax+rax*8]`): `i64 min[3], i64 max[3]` (32.32 metres),
  `BaseId[16]`, `u32 entity @+0x40`, flag, owner kind, abandoned-derived byte **[dis] [cap zone.entity]**.
- **[rt]** `altar 1025 at (3800.0, 832.5, 1434.0) zone half (60.0, 60.0, 60.0)` (the altar's own BaseIdComponent has
  buildZoneSize 0 on the server; the zone list is the authority). List 1 held 300 no-build boxes, list 2 six NPC boxes.

### Placement checks (kiln.build `zone_query`, sigdb feature `build.placement`, 0.2.0-dev.32.17; all 7 builds)

sigdb `sigdb/symbols/server.d/build.json` (the client composes it), checked by
`tools/sigport/tests/test_build_placement.py` on the seven read-only copies (clients 26430625, 27054636, 27063612,
27093864; servers 26430253, 27054986, 27094742). [dis] unless tagged; addresses are server 27094742's.

- **Who checks a spot.** The build cursor's placement checks in `server_cursor_no_prediction` (`rules/AltarCursorMain`,
  `0x9fca0`, the program the altar limit's cursor check is in, section 14) set the keen::ecs::CursorFlag bits that refuse
  a placement: `0x2` outside the playable area, `0x4` the Shroud, `0x10`/`0x20` no-build zones, `0x40`
  MaxAltarCountReached, `0x100` occupied, `0x200` enemies near, `0x4000` permission, `0x40000` water. It calls the two
  zone functions below and nothing else for zones: the no-build query twice (`0xa0b90`, `0xa0be4`, its only callers),
  the playable-area test on the placement box's two corners (`0xa0311`, `0xa0325`; the second only when the first is
  inside).
- **The no-build query** `build/NoBuildZoneQuery` (`0x95cb40`): `u8* (u8* out, BuildZoneSystem*, const f32 box[8], u8
  kinds, u32 exclude)`; the box is `{min xyz, pad, max xyz, pad}` read with aligned SSE loads; `exclude` 0 skips no zone
  (it is compared with a zone's id only when non-zero). It walks the dynamic list (`build/bzs.dynamic` `+0x60`, the zones
  around NPCs) and ORs `build/nobuild.strict` (2) into `*out` on an overlap, then the no-build list (`build/bzs.nobuild`
  `+0x38`, about 300 world boxes on the lab world, section 7) and ORs `build/nobuild.lenient` (1); a zone is taken when
  `(1 << kind) & kinds`. The cursor tests the bits at the call site `@build/NoBuildZoneQuery.result`.
- **The kinds** `build/cursor.no_build_kinds`: the third byte of the cursor's settings store `build/CursorZoneConfig`
  (`0x9ed91`: `mov qword [rbp+d8], 0x00<kinds>0201`, within 4096 bytes of `rules/ZoneFlag`): 0xff on every build. The fill
  of the per-item settings (`0x9b340`, servers 27054986 and 27094742) then overwrites the first bytes per item:
  `+0x50` = the item's `equipment.buildZoneRequired` (ItemInfo `+0x42a`), `+0x51` = `checkInhibitBuild` (`+0x429`),
  `+0x53` = `requiresAltarSlot` (`+0x42b`); terraforming types 4 to 7 AND the kinds with `0xd3` (`0x9b60f`); a move
  re-sets `0x0201` (`0x9b94d`). So the refusal rule is the item's: `checkInhibitBuild` None tests neither list, Lenient
  only the strict (NPC) bit, Strict the Shroud and both bits (the lenient one waived on a move).
- **The playable area** `build/PlayableAreaContains` (`0x95c660`): `bool (BuildZoneSystem*, const i64 pos[3])` (32.32
  fixed point), over the areas at `+0xb0`/`+0xb8` (stride 0x38, i64 min/max); true inside any, or when there are none.
- **The boxes.** The placement box is the item's `equipment.placementAABBmin/max` turned by the rotation and moved to
  the spot; the no-build box starts as it and takes in each `placementNoBuildZones` shape at the item's transform plus the
  shape's offset (local offset turned, world offset added, orientation composed): `Range` as its centre ± `rangeX`, `Box`
  as the bounds of the turned box of half extents `range / 2`. [data] The Flame Altar
  (`Prop_Building_T0_FlameAltar_Small_Build_Base`, item 3954785428) on the builds read: AABB (-1.75, -1, -1.75) to
  (2.25, 1, 2.25), one `Box` shape of range (2, 1, 2) at local offset (0.25, 2, 0.25), `checkInhibitBuild` Strict,
  `buildZoneRequired` false, `requiresAltarSlot` true, `cursorConfig.allowWaterPlacement` true. No other of the 4,386
  items read has `requiresAltarSlot`.
- **Overlap.** No cursor flag refuses an altar whose zone would reach another base: the zones are merged into one base
  area (section 12), so Kiln.Admin's `bases_place_altar` lists such bases (`touches`) instead of refusing. [dis; not run
  in a game]
- **Kiln.** `zone_query` (native/services/build/placement.cpp) calls both functions as the cursor does, with the kinds
  and bits from sigdb; `Build.CheckPlacement` computes the boxes from the item's data and maps the bits to
  `PlacementZones`, refusing per `checkInhibitBuild`. Not covered: the Shroud bit, the slope (a client's cursor), what the
  cursor checks for a player (reach, permission, materials, enemies, occupancy), and items with a radius placement.

**The Shroud and the altar limit in the cursor's checks** (read on server 27410843, the main checks at `0x9fce0`,
for `Build.CheckAltarPlacement`; [dis], not run in a game):

- The item's `checkInhibitBuild` value picks the tests, as said above: 2 (`Strict`) samples the Shroud and both zone
  lists, 1 (`Lenient`) the zones around NPCs only, 0 neither.
- The Shroud is sampled at the cursor's transform position (the three `i64` at its start) with the function
  `Queries.ShroudAt` uses (`queries/FogSample`, `0xa5a760`). Data not loaded sets no bit.
- "Free" (leaf `0xa5a730`): `w[0] - w[17]` above every one of `w[1]` to `w[16]`. Otherwise bit `0x4`, except where
  `w[17]` is 1 (within 0.001) and `0x95c000(BuildZoneSystem, Flame level)` holds: the level is at least the byte at
  `[[system + 0x90] + 0x89]`. Kiln does not read that byte, so a cleared spot is "not known".
- The altar limit, for an item with `requiresAltarSlot`: `0x40` when the world's altar count (server progress `+0x1c`)
  is at least `0x94f7b0(BuildZoneSystem, Flame level)` (`+0x14`), what `Build.BaseLimits` reads.
- Slope (`InvalidSurfaceNormal`) is set by the client's cursor only (docs/re/client.md, "The cursor's verdict"): a
  server has nothing of the game's to call for it.

### Whole-stroke building-tool guard (since 0.2.0-dev.30.5)

The guard in `native/services/tools/hooks/build_area.cpp` is an additional restriction **inside an existing engine
impact**, not a replacement permission check and not a direct voxel-write authorisation. A sphere must fit inside
**one** current, non-abandoned base box on all three axes. Exact tangency is accepted, crossing is refused; overlapping
boxes are not merged. Unknown shape kinds, missing geometry, unreadable memory or missing mappings refuse. Exact
fixed-point bound residuals preserve tangency, and error-free addition residuals catch crossings smaller than one double ULP.

Independently checked on server 26430253 (`f0d824be…`) and client 26430625 (`5d9ef2f1…`), using read-only disassembly
and the offline resolver, not the third-party mod implementation [dis] [cap `tools.build_area`]:

- `TerraformImpact` S `0x18e0b0` / C `0x3ece10` gets its current program Access from impact context `+0x30`.
- That Access is a program iterator: its **qword 0 is the engine's ProgramContext**, not the world (corrected
  0.2.0-dev.30.8, kiln#133; the binding had compared it with the server world and refused every stroke). The context's
  job (`+0`) names the ECS storage of the world running the program at `job + world/job.storage` (`0x30`;
  `world/JobStorage` S `0x65ba10` / C `0x9bfb80` is `mov rax,[rcx+0x30]`). For the server world that storage is
  `world + world.storage` (`0xe179c0` on both executables), `world` being the address `KilnApi.server_world` returns:
  the server-world test kiln.items' tool wear and power scaling already make (`JobStorage(job) == world + world.storage`).
  TerraformImpact passes the same qword to its component reads (S `0x179e60` loads `[ctx]` and calls `0x65ba10`) and
  to `world/CurrentEntityId` (S `0x65b870`). [dis]
- Its result is the caller's `NativeResult` (`args[0]`): a code at `+0` and, with code 0, a value at `+8` that is the
  success flag it also hands `BuildFinish` (S `0x22a5f0`). A stroke whose building cursor flags are not clear ends at S
  `0x18ea6d` with code 0 **and value 0**; the finished operations write value 1 when their own call returned 0 (S
  `0x18f4e5`). Other codes: 6 cancelled (S `0x18ebb1`), 0x11 (S `0x18eb2b`), 0x18 a missing argument (S `0x18f792`).
  So code 0 alone does not mean the stroke did anything; Kiln's action trace (0.2.0-dev.30.8) reads both. [dis]
- S `0x18e870` / C `0x3ed5d0` loads `BuildZoneSystem*` from that Access `+0x88`, immediately before calling the
  game's base-area intersection helper, S `0x94af20` / C `0xea3cd0`, with the brush's float AABB.
- That helper reads base data `+0x10`, count `+0x18`, skips entry `+0x46` (abandoned), and dispatches shape `+0x44`
  (`0` box, `1` sphere). Owner kind is `+0x45`. The existing build captures qualify stride `0x48` and altar `+0x40`.
- `sigdb/symbols/server.d/tools_area.json` captures those fields from the impact's own call path on both binaries.
  Boot accepts only this exact layout. The guard reads under the caller's live program Access at execution, before
  the impact switch; it never calls the tick-only singleton API or remembers an earlier successful preview.

The original impact must still run unchanged after this guard: it owns the actor's permissions, server cursor/range
and forbidden-area checks. This guard does **not** grant visitor rights. Do not invoke its helper to authorise an
unrelated `Build.Write`. Client input, a stale altar preview or an earlier successful containment result is not authority.
The engine's Access contract must remain held through the guarded impact. Before accepting, the guard re-reads the
containing record byte-for-byte (including altar, identity, bounds and abandonment) and the list's data/count header;
any change or unreadable validation read refuses the whole stroke. All header and record address ranges are checked
for overflow and the production reader guards every copy with SEH. Only a containing record can admit a stroke, so
non-containing records do not need to be retained for validation.

The guard runs at the impact binder's entry, **before** the original impact's own base-intersection read at
S `0x18e870` / C `0x3ed5d0`; it is not a hook at that exact instruction. Both use the same invocation's Access and BZS
source. The vanilla helper also walks this live array without a visible local lock or version check [dis], but this
alone does not prove reader/writer exclusion by the engine scheduler. No qualified BZS version counter or lock has
been established. Re-reads conservatively detect observed changes; full concurrency, ABA and changes after the last
validation read are **not proven safe**. Do not describe the Access pointer itself as a synchronization primitive.
Real player visitor/protected/range behaviour and a live altar change remain owner-guided game checks; unit tests of
geometry and deterministic mid-read changes do not establish those outcomes.

## 8. Not done / open

- Calling the game's blueprint shape builder (`0x22a2a0`) and `VoxelWorld_placeBlueprint` `0xa3cbd0` directly (block
  items with their exact shapes and the player's material) is not implemented: Kiln writes cells. Blocks from a
  schematic captured from player buildings carry the exact cells the game wrote.
- The terraform impact `0x18e0b0` needs a full impact context (program-context pointers, item context, output
  queues; ShroudForge reached the same conclusion): not called. Kiln's shape edits write cells into the same commit.
- Material-only air cells (fill 0) next to surfaces: Kiln's shapes write them where the game would; whether the client
  needs them for texturing is unverified (client checklist).
- The second store layer (`store+0x1f0`, used when `+0x2c0` is set) is unused on the dedicated server.
- Client exe (build 26404966): every `build.*` feature resolves offline from the shared `server.d/build.json` (the
  interface builder exists twice there, the client world's and the hosted GameServer's; the pattern is anchored on the
  GameServer's `cmp [rdi+0x1770], 0` after the call). Not run in a hosted world yet.


## 9. Baked terrain and current call contracts (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`. Source: dev.28 dossier chapter 19f, terrain REPORT/VERIFY (18 confirmed, one
corrected for ready-point alignment/in-out behavior). These named current-build RVAs supersede the older wrappers
and save-region builder above; unrelated older addresses retain their original build scope.

### Baked base, overlays and scale [static] [refl] [data] [lab]

The main terrain is **baked and streamed, not generated from a new-world seed**. Main SceneResource, solid/fog
VoxelWorldResource and BiomeMapResource are byte-identical on server/client. An independently decoded 2,000-cell
column matched a fresh live world byte-for-byte. This does not establish how the editor authored the terrain or
exclude randomness in spawners/decoration; no seed-to-terrain generator was identified on the traced path. [inferred]

Main GUID `509feadb-4c60-425f-9c7c-deeefd9b6920`:
- VoxelWorldResource type `0x75f48072`, reflected header **4360 B** (328648 B including arrays); part 0 Solid,
  part 1 Fog. Material GUIDs[256] `+0x1c`, default material `+0x101c`, CPU-displacement reference `+0x1020`, seven
  inline levels `+0x1040`, voxelHashes reference `+0x10e8`.
- Resource VoxelWorldLevel stride **24 B**: tileSize uint2 `+0`, tileCount uint2 `+8`, BlobArray of 32-byte content
  references `+0x10`. Runtime level stride is **40 B**, not 24.
- Finest level 6: 0.5 m cells, 256² cells / **128 m tile**, 80² = 6400 tiles. Pyramid levels 0..6 use
  32,16,8,4,2,1,0.5 m cells. Solid tile sizes at level 6 are **132098..5306764 B**, median 440227, not 150–360 KB.
  All-level referenced bytes: solid 4401626408, fog 1269065268 (not deduplicated archive sizes).
- Scene entities are a separate **256 m** partition: SceneResource type `0x2bc68ebe`, 208 B header,
  entityChunkCount `+0x6c=40²`; 1600 regular parts plus global part 1600. See [map.md](map.md) for quantization tolerance.
- BiomeMapResource type `0x6287e034`, 28 B header: origin int2 `+0`, size uint2 `+8=1280²`, scale `+0x10=8 m`,
  byte-enum array `+0x14`. Biome bytes alone neither reshape nor repaint terrain voxels.
- Solid size `(10240,2508,10240)`, fog `(10240,2188,10240)`; scene reset bounds `(0,0,0)..(10240,2560,10240)` m,
  horizontal/vertical margins 10/2. These are distinct height limits. Edited-store chunks are **32 cells / 16 m**;
  edit blocks **8 cells / 4 m**. Do not mix any of these scales.

VoxelWorldChunkResource (224 B, seven content references) and SceneScatterResource exist in reflection but have
**zero shipped instances on both sides**; this world references tiles directly. voxelHashes is 6553600 B,
CPU-displacement 98680 B; their generation/consumer contracts remain incomplete. No new LOD/nav/water/relief-map
regeneration is established by the base-tile experiment.

### Tile envelope and decoder [static] [data]

`u8 blocksX; u8 blocksZ; u24le offsets[blocksX*blocksZ]; payload[]`. Offsets are relative to **payload**, starting
at `2+3*blocksX*blocksZ`, not tile start. A finest 32²-column header is **3074 B**, not 3072. Column index is
`bz*blocksX+bx`; end is the next offset or payload end. Levels 1–4 use 16² columns (770 B); level 0's last row/column
has 8×16, 16×8 or 8² (386/194 B), so dimensions are per-tile, not constant for a level.

Column: `{u16 verticalBlockCount,u16 controlByteCount,controls[],data[]}`. LSB-first continuation/value run codes;
uniform material/fill runs or **10-bit compressed-block byte lengths**. The compressed 8³ codec separates material
and fill runs, reading control bits at the front and literal bytes at the tail; it is not zstd/generic RLE. Output
X-fastest, then Y, then Z. The independent verifier's decoder matched all 2000 live column cells.

### Kiln's tile codec, checker and lab pack (dev.32) [static] [data] [lab]

Tools only: nothing here reaches mods, and `terrain.baked` stays off. `tools/kfc/kfc/voxeltile.py` reads and writes
tiles (envelope, column runs, the 8³ block codec; its docstring is the format), `voxelworld.py` the
VoxelWorldResource root (layout hash `0xce3a352f`, refused otherwise; grid, edge dimensions, reference patching),
`terraincook.py` a lab qualification pack; `kfc.py terrain info|check|column|cook` runs them. Tests:
`tools/kfc/tests/test_voxeltile.py` (synthetic) and `test_voxeltile_game.py` (the game's tiles, server or client
folder). Details the bits settle, beyond the outline above:
- A column run is `gamma(count)`, then 0 = uniform: a "new value" bit (0: the column's last uniform value, at first
  air), after a 1 a "fill given" bit; the payload holds the material byte, then the fill byte. Without a fill byte the
  fill is 0 for air and 255 otherwise: the per-request reader (server 0x8369c0) derives 0xff for any nonzero material,
  building materials too [static]; the live column proves it for terrain, no lab a building material's, so Kiln's writer
  always writes a building material's fill byte. 1 = `count` compressed blocks, one 10-bit length each. Payload in run
  order. The reader fills its window to 25 bits per run header and does not refill inside one. The same reader does not
  check the block decoder's result (0x8514b0's 9): a corrupt block is served as far as it decoded, so a bad tile is
  refused offline, never handed to the game.
- A block's material run takes a literal or the material of the run **before the last one** (at first 0); a fill run
  a literal or the default (0 air, 255 terrain, the last literal building fill); a terrain partial fill (1..254) is one
  cell without a run length. A block longer than 1023 bytes cannot be written (10-bit length): Kiln's writer refuses it.
- **The game stores some one-value blocks compressed** (a 5-byte all-air block, mostly at a column's top; in fog a
  7-byte material-16/fill-0 block), next to identical blocks it stores uniform: a choice of its encoder the cells do
  not show. Kiln's writer rebuilds the game's columns byte for byte when it keeps that choice (`Column.compressed`);
  without it 81.5% of all columns come out the same (solid level 6 97.5%, its coarser levels all but 37 columns; fog
  59-80% per level, a tile 0-100%) and the rest differ only in those blocks.
- **Every shipped tile** passes (2026-11-27, the lab2 server's files, game version 1287369 of 2026-11-04;
  `kfc.py terrain check --all --canonical`, 2.5 h with 3 workers): 18,964 distinct tiles behind 20,268 references,
  both parts, all seven levels, 5.59 GB; **0 refused**. Every rule the reader relies on holds, every compressed block
  decodes, every tile's dimension bytes match the root's grid, the structural rebuild is byte-identical, and Kiln's
  writer rebuilds all 16,295,808 columns byte for byte from their cells and the game's block layout. No shipped column
  sets the unused bits of its last control byte, and no uniform run of a building material (128 and up) leaves out its
  fill byte.
- **Every tile reference's hash is the game's ContentHash of its bytes**: the GT review recomputed it
  (`kfc.contenthash`) for all 18,964 tiles, 5.59 GB, and every one equals its reference, the key the game reads the
  tile by (222 s with 3 workers: the pure-Python hash runs at about 7 MB/s, so `--hash` is cheap). The shipped
  7,170-byte all-air tile (`021c0000 89b408f3 7ff5bfd7 deb84d26`, fog level 6) is exactly `empty_tile(32, 32)`. The
  review also read 15 tiles (level-0 edge tiles, levels 2 to 6, both parts, 480 million cells) with the dossier's own
  research decoder (19f `evidence/column_decode.py`): every cell equals `voxeltile`'s.
- Coarser levels are **not** a simple function of level 6: over 894 mixed level-5 cells of tile 983's area, the fill is
  within 1 of the mean of its 8 level-6 cells in 80%, the material is the majority of the filled children in 76%, and
  level 5 keeps materials on empty cells (`0001` over `0000`/`0301`). A cooker's LOD filter has to be derived, not
  assumed.

[lab] `mods/tests/terrain-tile-test` (a fresh dedicated lab world, Kiln 0.2.0-dev.31.21 with this lane, 2026-11-27):
the server reads a tile Kiln's writer made, and a reference moved to another shipped blob, exactly as the pack holds
them. The pack (`kfc.py terrain cook`, the test's `plan.json`): solid level-6 tile 983 with a 64³ box of random cells
(terrain and building materials, partial fills) and a 16×600×16 pillar through the ground, served by kiln.assets as
one blob entry under the game's own ContentHash (an explicit `hash`); tile 1063 pointed at the shipped all-air blob (no
blob entry); the patched root as a boot resource override. Read back through kiln.build: **8 PASS, 0 FAIL**. Both
edited boxes, the re-encoded ground under the pillar, an untouched column (the dev.28 lab's `fde3693b…`), a box across
the 983/984 seam, the reused air tile and a column of untouched tile 984 match the pack's cells (one SHA-256 per box),
and the game's log has no "Could not find content". Server only: the coarser levels, voxelHashes and CPU displacement
stay stale, and no client joined.

kiln.assets reads a blob's `hash` text as `<size in decimal>-<h0>-<h1>-<h2>` (the words in hex). The first lab run
wrote the size in hex: kiln.assets could not parse it, served the tile under the key it derives itself with no error,
and the game logged `Could not find content '368de20f…' in kfc!` (tile 983 did not load).

### Current native anchors (Win64) [static]; Build calls also [lab]

| Role | S / C RVA | Contract / limitation |
|---|---|---|
| `build/VoxelGridRead` | `0xa3f520` / `0xa94c20` | `bool(ReadRequest*, VoxelWrapper*)`; wrapper +8 holds VoxelWorld |
| batch reader | `0x836910` / `0x10b20e0` | `bool(Span<ReadRequest>*, VoxelWorld*)`; ANDs base-column readiness |
| `build/VoxelGridReady` | `0xa44b50` / `0xa9a250` | `bool(VoxelWrapper*, float point4[4])`; **16-byte-aligned input**, fixed level 6 |
| ready implementation | `0x840b70` / `0x10bc130` | `bool(VoxelWorld*, float point4[4], u32 level)`; point is **in/out** |
| `build/VoxelWrite` | `0x83fa70` / `0x10bb030` | `void(VoxelWorld*, Span<const u16>*, const u32 dims[3], const i32 origin[3])`; whole 8³ blocks, level 6 |
| `build/StoreCommit` | `0x83f6e0` / `0x10baca0` | `void(Store*, const Int3*, u32 level, const SpanU16*, u8 layer)`; 512 cells |
| `build/SaveRegions` | `0x932a30` / `0xe8b8f0` | `KeenResult*(out, GameArray<Region>*, BuildZoneSystem*)` |
| `build/RetSaveRegionsWorldSave` | `0x7c3d99` / `0xe67709` | return address of the world save's call (§12); compared, never called |
| `build/RetSaveRegionsBaseZones` | `0x7bc7d5` / `0xe6031d` | return address of the ECS base-zone publish step's call (§12) |
| `build/RetSaveRegionsBaseQuery` | `0x7b4546` / `0xe58696` | return address of the ECS base query callback's call (§12) |
| VoxelWorld factory | `0x834510` / `0x10afdc0` | apparent `VoxelWorld*(opaque Config*)`; lifetime/config ABI not qualified |
| acquire column | `0x82f840` / `0x10ab270` | `ColumnCursor*(out, VoxelWorld*, u32 level, packed{u32 blockX,blockZ})`; borrowed locks/resources |
| touch tile span | `0x8450e0` / `0x10c06a0` | `Span<const u8>*(out, streamingResources*, u32 generationHandle)`; borrowed, locked |
| seek vertical block | `0x84adc0` / `0x10c6170` | low-byte bool `(columnIterator*, u32 blockY)`; mutates cursor |
| decode block | `0x8514b0` / `0x10cc7d0` | `KeenResult*(out, Span<u16>* dst, Span<const u8>* compressed)`; codes 0/9 |
| save/load edited store | `0x83d200` / `0x10b89b0`; `0x830e30` / `0x10ac730` | analysis anchors, raw stream/allocator ABI unqualified |
| replicate edited store | `0x83ba40` / `0x10b7200` | per-peer edited blocks, **not baked asset distribution**; raw ABI unqualified |

Factory/column/touch/seek/codec/save/load/replication are inspection anchors, not newly safe mod calls. Use existing
Build/Assets routes. Ready wrapper uses `movaps` and protects its caller with a stack copy; the inner implementation
writes origin-relative XYZ back. An ordinary unaligned float[4] can fault. Ready also gates initialized/global-task/
store availability, **not game Run state**. Build.Write separately requires Run; an early lab read succeeded while
its write was correctly refused. Raw writer checks neither multiples-of-8 nor span count: preserve caller guards.

ReadRequest 48 B: data pointer `+0`, count u64 `+8`, dims uint3 `+0x10`, level `+0x1c`, origin int3 `+0x20`, pad
`+0x2c`. Cell index `(z*dy+y)*dx+x`. Runtime world: initialized `+0x14`, origin `+0x30`, levels `+0x40` stride 0x28
(tile **sizes in cells**, counts, handles `+0x18`), resources `+0x160`, lock `+0x174`, edited store `+0x1220`, global
task `+0x1a34`; store lock `+0x118`, alternate layer `+0x2c0`, unavailable `+0x2c3`. [static]

Save-region builder **clears** the output list, skips abandoned zones, grows 0x30-byte records; success error 0,
grow failure `0x27`. Region `{BaseId[16],float3 min @0x10,pad,float3 max @0x20,pad}`; game array `{data,count,cap,grow}`
qwords, grow `(array*, negativeRequiredCount, u8 mode=1)`. Save writes version 6 and a **4096 B / 256-GUID** table;
load accepts versions 2..6 and remaps material bytes. [static]

### Read precedence, bounds and retained edits [static] [lab]

Reader acquires the base column, but chooses each block from alternate edited store (when selected), ordinary store,
then baked base. An unavailable in-grid base tile makes the result false **even when store hits filled all cells**.
Outside the tile grid, cursor/Ready can report true with air (or `ff01` below Y=0). **Readiness is not bounds validation.**
TouchTile requires a nonzero, current-generation handle: zero/stale can try to lock address `0x44` and fault; a
successful borrowed span retains its lock until release. Do not invoke this as a generic resource reader.

Store lookup S `0x845310` key is `(level<<48) | ((z&0xffe0)<<32) | ((y&0xffe0)<<16) | (x&0xffe0)`; coordinate
fields are 16-bit, chunk-aligned. Expanding tile bounds alone allows coordinate aliases. Failed decode of a stored
block is **fatal**, not a skipped edit. Store lookup is level-specific: level-6 precedence does not prove that a
commit masks coarser LODs (coarser propagation through `0x83ea70` was not checked).

[lab] Three boots, 16 PASS: one kept and one transient 512-cell block; restart kept the former, dropped the latter,
and untouched terrain matched its original hash. A 7170-byte air-only baked tile override removed the original
ground while the saved edit above it and adjacent tile remained. A stored block shadows all its cells, not only
changed ones; one-cell edits can retain old surrounding terrain across a base patch. This establishes existing-world
base replacement where saves do not mask it, **not** a complete cooker, rendered client result or per-world isolation.
Boot override was process-wide; no custom tile was distributed to a client. [inferred] Matching client data is needed.

The air fixture used **Assets' SHA-256-prefix key**, not native ContentHash. The same bytes already ship in 624 fog
references under native key `021c0000 89b408f3 7ff5bfd7 deb84d26` (the game's AES-round hash). Server acceptance of
the fixture does not prove a universal hash rule or client acceptance. See chapter 19f for native-hash qualification,
all eight unique S/C inspection signatures and remaining derived-data gaps; no production sigdb change is implied.

## 10. Server voxel rays (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`. Dossier chapter 01; queries VERIFY confirmed ABI/layout and corrected the raw
outside-grid behavior. **No client-to-server port is needed:** the server already contains this ray. [static] [lab]

`queries/VoxelRay` S `0x6ac7e0` / C `0xa0f770` (Win64):
`void* f(void* hitOut, VoxelGrid*, const float fromAligned4[4], const float toAligned4[4], const u8 options[4])`.
**Output first, grid second**; returns hitOut, not bool. Absolute float metres/Y-up, both endpoints 16-byte aligned
and 16 readable bytes. Options are a **pointer**, not by-value: `{realm,0,1,1}`; option 1 unestablished/unused,
option 2 stops on unavailable, option 3 skips terrain material indices <0x80 with fill 1..8. Not a prop/water filter.

Grid realms pointer `+0x1bf8`, live u64 count `+0x1c00`, stride 0x3870; each realm's first qword is its ray-grid
pointer. No native realm-index bounds check. Cache `realm+0x3858..0x3868` is **mutated per call** and can queue
missing chunks at `realm+0x2030`. Serialize with engine jobs: Post tick was tested; a mod mutex does not exclude
engine workers. Resolve the current server world, including on a host, and do not retain pointers across sessions.
[static] [lab] Live counts were 10 dedicated / 8 hosted [seen], not fixed maxima.

Hit prefix: float XYZ `+0/+4/+8`, material u32 `+0xc` (lookup through grid `+0x60`, not raw material byte), packed
voxel u16 `+0x10`, available byte `+0x12`, hit byte `+0x13`, **last-cell-outside** byte `+0x14`.
21 meaningful bytes, not a proven C++ sizeof; an aligned zeroed 32-byte allocation is sufficient for this prefix.
No normal, exact cell, entity or distance is stored. Expanded cell boxes can put a forward hit at x=3846.999 for a
boundary at 3847: `floor(hit*2)` does not recover the exact cell. [static] [lab]

**Corrected by verification:** per-cell reader S `0x660de0` / C `0x9c4e30` returns 0 for data/known-empty, 3 for
missing/queued, **0x47 for outside the ray grid**. The ray treats 0x47 as **loaded and empty**; hit+0x14 remembers
only the last cell, not the whole segment. Thus available=1/hit=0 alone does not prove clear. [static]

Before native entry, validate realm<count and a live grid. Let `g=*(realms+realm*0x3870)`; ray-grid origin float3
`g+0x70`, shift u32 `g+0x10`, horizontal count u32 `+0x14` (X/Z), vertical `+0x18`. For **both actual narrowed float
endpoints**, per-axis `d=p-origin` must be finite, `0<=d<2^31`, and `(int32(d)>>shift)<count`; validate shift 0..30,
positive counts and finite origin. This is the lower-inclusive/upper-exclusive convex box from the reader; refuse an
outside endpoint before calling, not a clear ray. Last-cell flag is only an extra post-call guard. [static]

Also reject zero/float-collapsed segments: length<=`1e-20f` exits without testing anything, still available/no hit.
The captured minimum data is S `0xbd8628` / C `0x13d2a78`, bits `0x1e3ce508`. `@queries/ray.minimum`,
`@queries/ray_grid.bounds`, `@queries/realm_count.layout` guard these fields; realm-count anchors S `0x6c982c` /
C `0xa2cf7c`. Validating only the original double endpoints misses float collapse/boundary rounding. These are
safety checks derived from static code; outside-grid refusal wrapper was not itself lab-tested.

[lab] Explicitly loaded, no connected player: 1000/1000 ground hits, clear air misses, and terrain/building-wall
hits. Build.Ready and ray-cache readiness can differ across steps; unavailable is **not air**. [seen] Hosted session 2
confirmed ground/air calls, but wall writes were base-protection refusals (`write=6 flags=8`), so subsequent misses
were invalid obstruction tests. No hosted-wall or reload proof follows. This ray reads **voxels, not colliders**:
server `path_check=0x8ed50` has ColliderSystem/VoxelGrid access, and `0x66d2c0` calls both ray and collider query
`0x6a99d0`, but that collider ABI/filter/lifetime remains unqualified. Entity-origin overlaps are not collider overlap.
Path queries and their result lifetimes are in [creatures.md](creatures.md) §13.

## 11. Altar count and build-zone size (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`; dossier chapter 18, survivors VERIFY claims 1–3/11–13. [static] [refl] [data]
Count is a world Mother-Flame-level rule, not per-player. Size is separately indexed by the altar's own level.

| Function | S / C RVA | Win64 contract |
|---|---|---|
| count limit | `0x93dea0` / `0xe96c80` | **`uint32_t(BalancingRegistry*, uint32_t flameLevel)`**, zero-extended EAX |
| full size | `0x933b90` / `0xe8ca50` | `SizeResult*(out /*16 B*/, BalancingRegistry*, uint8_t altarLevel)` |
| upgrade_building_range | `0x95400` / `0x283710` | `void(ProgramContext*)`; full size ×0.5 → TriggerShape ranges |
| add_buildzones_server | `0xee2f0` / `0x32e600` | real program context; rebuilds zones from transform/TriggerShape |
| add_buildzones_client | — / `0x32e0f0` | presentation program, flags `0x201` |
| base_player_action | `0xc0950` / `0x2d49b0` | real program context; reserve/deactivate altar input |

BalancingRegistry table pointer `+0x20`; table BlobArray<u8> altarsPerFlameLevel `+0x1b8`,
BlobArray<float3> buildzoneSizesPerAltarLevel `+0x1c8` (count `+0x1cc`). Count = min(table[level],16), null table
returns 1, **no level bounds check**; zero self-relative displacement is unsafe. Every caller consumes full EAX,
not AL: uint8_t was a decompiler/probe mistake corrected by verification. Size returns out, XYZ `+0/+4/+8`,
has byte `+0xc`; failure initializes **only has=0**, so do not read XYZ then. Both leaves lack .pdata and contain
initial short conditional branches; detour trampolines must relocate them. [static]

[data] Flame max 20, altar max 5. Flame-level counts 0..20: `[1,2,4,6,8,10,11,12,13,14,15,16,16,16,16,16,16,16,16,16,16]`.
Full cube sizes at altar levels 0..5: `[0,40,80,120,160,160]` m. **12 is level 7's value, not the hard maximum**;
16 is reached at level 11. Placement also adds nonempty entries in the 16 **peer-reservation** slots (24 B stride,
PlayerBasesSystemServer `+0x1bf0`, S helper `0x208df0`) to ServerProgressSystem.currentAltars `+0x1c`; those slots are
not a 16-base storage array. Client cursor helper `0x29ad70` calls its local getter at `0x29aebc` and sets
MaxAltarCountReached `0x40` when current>=limit. A server-only count override does not remove that refusal. [static]

TriggerShape is 56 B: kind `+0`, half-range XYZ `+4/+8/+0xc`, offset `+0x10`. BaseIdComponent is 48 B: BaseId `+0`,
**non-authoritative** buildZoneSize `+0x10`, endOfTimeout `+0x20`, abandoned `+0x28`. ClientBaseIdComponent 56 B has
BaseId `+8`, abandoned `+0x18`, bed count `+0x30`, **no size field**. ServerProgressSystem: progressEntity `+0x10`,
flame level `+0x14`, count `+0x1c`; NetworkServerProgress count is u16 `+4`. Do not set these mirrors to change policy.
[refl] [static]

[lab] Actual size consumers saw 40→80 full size, 20→40 TriggerShape half extents, and matching server zones. Count
hook installation/trampoline/pass-through worked, but **all four count calls were probe-owned**, zero from game
consumers. Direct spawning bypassed that gate; the old preflight log claim was false. Static consumer coverage
supports the seam (server calls `0x9e99c`, `0xc0d36`, `0xc6655`), not observed normal third-altar placement.

Runtime metadata [lab]: TriggerShape and ClientBaseIdComponent replicated/not saved; Level saved attribute/not
directly replicated. UpgradeRange has flags `0x0`, while client zone builder has client bit `0x1`. Larger shape
therefore **has a replication path to vanilla clients [inferred]**, but arrival/presentation (C18.3) was not tested;
metadata is not client evidence. >16 bases, per-base sizes and native UI remain unqualified. Full service/preservation/
synchronization designs stay in dossier chapter 18, not these engine contracts.

## 12. Save regions: three callers, what they feed, and the Flame Altar count (kiln#136; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`, svn 1287369. Ghidra headless decompiles of the read-only copies, capstone, the game's
reflection records. [static] unless tagged. Trigger: kiln#136 (thanks bisdat): a world with one 120 m altar showed 21
Flame Altars after a mod's 39,831 persistent removals inside it (113 kept chunks, 20 Kiln boxes); 41 for 2 on his
original world, with build-zone and storage behaviour changed; 2 with Kiln off.

**The builder.** `build/SaveRegions` (S `0x932a30` / C `0xe8b8f0`) clears the list, then writes one 0x30-byte entry
per BuildZoneSystem list-0 zone with `+0x46 == 0` (not abandoned): BaseId from zone `+0x30`, min/max from the zone's
six fixed-point coordinates (`+0x00..+0x28`) **[dec]**. Its neighbour `0x941d30` writes the same entries for every zone,
abandoned ones included; `0x93ea20` and `0x93fea0` write the no-build and playable-area lists.

**Its three callers** (sigdb names the return addresses, `sigdb/symbols/server.d/build.json`):

| Caller (S / C) | Returns to (S / C) | What the list becomes |
|---|---|---|
| world save `0x7c3aa0` / `0xe67410` | `0x7c3d99` / `0xe67709` | one base record per entry: BaseId, bounds, voxel blob (`0x83d200`), water blob (C `0x11631a0`); both log "Failed to save 'ServerSaveGame', while getting base zones" when it fails |
| step `0x7bbeb0` / `0xe5fa70`, when `0x94a850(bzs)` reports a change | `0x7bc7d5` / `0xe6031d` | the ECS **base-zone list**: `0x68eca0` / `0x9f2b00` ("[ecs] Build zones changed") |
| ECS callback `0x7b44c0` / `0xe58610` (registered with the ECS world by `0x7af7c0` / `0xe53a10`) | `0x7b4546` / `0xe58696` | bounds (0x20 each) for a per-entity "inside a base" answer (`0x729e70`) |

The same step publishes its other lists right before and after (`0x69ca70` no-build `ecs+0x15f5a40`, `0x68fc10`
build zones `ecs+0x15f8a68` from `0x941d30`, `0x69ce20` playable area `ecs+0x15fba88`).

**The ECS base-zone list** (`ecs+0x15fa278`, inline capacity 255, FNV hash of all bounds `+0x15f5a38`, version
`+0x15fd29c`) **[dec]**:
- every changed bound (added or gone) goes to `0x67a2c0`, which walks the ECS spatial grid cells (`ecs+0xe17bd0`,
  `+0xe17cb0`) under it (what it does per cell was not traced);
- `0x61a780` sends the three zone lists to each peer, each count as one byte; `0x6776e0` reads them on the client;
- accessor `0x657e30` / C `0x9bbfa0` feeds the base grouping `0x206510` / C `0x46dda0` (callers `0x20bd70`,
  `0x20be40` / C `0x473470`, `0x473540`): overlapping zones become one base area. Its users: per-area counts of
  entities by kind and flags (`0x20be40`, [inferred] the journal's `basesInfo*` beds and animals) and C `0x3bf7f0`,
  which assigns each factory to the base area containing it ("[factory_info] couldn't find base for factory", "found
  outside base, but list is full"; lookup `0x46fd00`). The grouping has 16 area slots of 0x130 bytes
  (`+0x30`..`+0x1330`, the zone span right after them), merges only zones with index < 16, seeds a new area with
  `0x2072e0` without a bound check, and builds its mask as `(1 << (n & 31)) - 1`. The game never has more than 16
  bases; with more zones the areas are wrong, and a 17th area would be written over the zone span.

**The serializer's rule** (S `0x83d200` via `0x83db00`, C `0x10b89b0` via `0x10b92b0`, the same code) **[dec, dis]**:
for each level-6 key of the store map (x/y/z i16 cells, multiples of 32) the chunk box is `key * 0.5` m to `+ 16` m, and
the chunk goes into the record's blob when `chunkMin <= max && min <= chunkMax` on every axis (touching counts). Not
whole: for its 64 blocks of 8 cells a side (4 m; index x + 4y + 16z, box `key * 0.5 + 4 * i` m to `+ 4` m, the 4.0 at
S `0xbd84b0`) the same test runs again (S `0x83d792..0x83d7e7`, `comiss`/`jb`), and a block whose box does not touch the
record's bounds is written as byte 0, its cells dropped (`0x83d962`). The loader (S `0x830e30`, C `0x10ac730`, called
for each record with no bounds) skips a 0 block (C `0x10acaf1`): those cells stay as the world generates them, and a
block another record saved keeps that record's cells. So a 16 m chunk only partly inside every record is saved only in
part, and blocks two records save between them are saved. There is no other terrain list in the save: a block outside
every record regrows.

**The writer keeps at most 4,096 chunks per record** **[dis, lab]** (lab, 2026-11-23: a counter on the writer's
candidate step, S `0x83d42f`). The voxel writer collects a record's stored chunks into a scratch array of 4,096 keys
on its own stack (S `0x83d2f8` in `0x83d200`, C `0x10b8aa8` in `0x10b89b0`) whose grow callback (S `0x832de0`,
C `0x10ae690`) has no allocator: from the 4,097th chunk on the grow returns 0, the caller skips that chunk
(S `je 0x83d466`) and goes on, with no message. It walks the store map in hash-slot order (S `0x21980` / `0x21b80`),
so the skipped chunks are scattered over the whole record, its centre included. A lab altar of 288 m had 6,498
candidate chunks: 4,096 saved, 2,402 skipped. 16 x 16 x 16 chunks is a 256 m cube: a zone side under
240 m touches at most 16 chunk positions per axis wherever it lies; a side of exactly 240 m touches 17 when a face lies
on the 16 m grid (a lab altar with 4,352 candidates lost 256). The game's own zones stop at 160 m; larger ones come from
mods that enlarge zones. This is a per-record writer limit; the writer is the same for Kiln's boxes.

**Separate loader limits (client, static disassembly).** `0x14106d3b1` accepts a container blob count of at most
`0x100`, including the non-base blobs. In the base-record reader `0x140e1a320`, each of the two spans following the
bounds has a u32 byte length: `0x140e1a721` and `0x140e1a7ae` reject lengths above `0x00a00000` separately. The
load caller passes the first span to `0x1410d5910` (error: “Failed to load terraforming data”), and the second with
the bounds to `0x141168380` (“Failed to load water data”). These are encoded payload lengths, not chunk counts or
an outer compressed file size. The current [box budget and size estimates](../kiln/services/build.md#limits) apply
before either payload exists.

**Load (C `0xe63fb0`).** Case 5 reads the records (BaseId + bounds) into a list and hands their bounds to water
(`0x1165ef0`); case 6 applies each record's voxel and water blobs, and after the last one hands the list to `0x9f3a70`,
the build-zone publisher: until BuildZoneSystem's own step publishes again, every saved record, Kiln's included, is a
build zone. Water per record: a record outside the water simulation area is skipped with a debug line; an allocation
failure fails the whole save ("[server] Serialization of 'Water' failed", result 0x11).

**Water per record** (server 27054986 `d6037fd6…`; capstone, Ghidra; lab 2026-12-04, kw-lab) **[dis, lab]**. The world
save calls the record water save (`0x8f6900`, sigdb `build/WaterSaveRecord`; `0x8e69f0` / `0x8f6e90` on the other
servers, C `0x1160b60` / `0x118e4c0` / `0x118efa0` / `0x118e520`) once per entry, after its voxel blob, with
`(blob, &count, box, sim)`, `box` the entry's float bounds copied to a 16-byte aligned stack slot. It moves the box by the
simulation's origin and saves (`0x8f8f40`) the columns from `floor(2 min)`, `trunc(2 (max - min))` of them a side, under a
12-byte header {width, height, depth}. The record itself keeps its bounds as six i32 half metres: `0x6fccd0` writes
`trunc(2 v ± 0.5)` (rounded half away from zero), `0x6fcec0` reads them back as `i * 0.5`. The load (`0x7ca9a0` ->
`0x8d0540` -> `0x8d0240`, version 4: `0x8d4110` -> `0x8a4050`) counts the columns from those read-back bounds the same
way, and a header whose width x depth differs logs "[Water] Water savegame size does not mach column count." (with
"Savegame size" = the header's, "Column count" = the load's) and fails the record ("Failed to load water from savegame.
( corrupt data )"); the voxel blob, read with no bounds, still loads. So:
- a Kiln box (bounds 0.05 m inside its chunks) saved 31 columns a chunk side and its load wanted 32 (lab: 961/1024,
  1953/2048, 2945/3072, 3969/4096): its water was dropped at every load, its terrain kept. Since kw-lab kiln.build's
  hook on `build/WaterSaveRecord` hands the save of exactly a Kiln box's bounds the box's chunk bounds, which are what
  the load reads back;
- a base whose bounds lie on a half cell (a Flame Altar's zone centre sits 0.25 m off the grid: lab altar placed at
  3640, 1171, centre 3640.25, 1171.25, zone 3620.25..3660.25) saves its columns from `floor(7240.5)` = 7240 and loads them
  from 7241: the same count, so no error, but the water comes back one column (0.5 m) further along each such axis. A
  6 x 6 stone basin in it kept 25 of 36 columns' water (lab 69.3% and 70.0%, then level). That is the game's own save,
  Kiln or not. Since kw-lab (owner 2026-12-04: "fix for all bases") the same hook, with kiln/config/build.json
  `fixBaseWaterSave` on (the default), hands the water save of every record that is no Kiln box its bounds as
  `0x6fccd0` keeps them (in float, `trunc(2 v ± 0.5) * 0.5`; a value the i32 cannot hold, or not finite, goes through
  as handed): the save then starts at the same column as the load and counts the same columns (zone 3620.25..3660.25 is
  saved as 3620.5..3660.5, columns 7241..7320, where the load puts them). A whole-cell base's bounds do not change. The
  column a zone edge cuts on its low side (7240 here) is outside the saved bounds, as it is outside the loaded ones.

**Flame Altars in the world list.** The world-selection / base-sharing loca record has `flameAltars` (`+0x40`) and
`noFlameAltarSavegameHeader`; the count shown follows the save's records (kiln#136: 1 altar + 20 Kiln boxes showed 21;
2 + 39 showed 41) [player]. The code that counts them was not traced; no record kind or flag that saves terrain without
being a record was found (the save writes records only from this list).

**Startup bounds.** An altar's TriggerShape is not saved (§11): after a load its zone starts at the template's size and
grows when `upgrade_building_range` applies the saved Level. kiln#136 measured the 120 m altar's entry at 40 m and 48 ms
later at 120 m [player probe]. Every altar above the first size does this at every load; a world save in those steps
writes the smaller bounds.

**Kiln (since kiln#136).** The hook reads its caller's return address before the original runs. World save: after the
game's entries, boxes for the kept chunks whose 64 blocks the entries of that same list do not all keep (the
serializer's rule above, so the decision is the save's own, whatever the bounds are at that instant: no time window).
Kiln knows only which 16 m chunks its edits touched, so a kept chunk on a base's edge that reaches outside it gets a box
even when the edits in it are all inside the base. An entry whose bounds touch more than 4,096 chunk positions (the
product of the chunks it touches per axis, edges included) counts as keeping none of its chunks, so the kept chunks
inside it get boxes too; and no Kiln box covers more than 4,096 chunks (a box's bounds sit 0.05 m inside its chunks, so
its chunks are its candidates): a larger one is cut into slabs across its longest axis (both since 0.2.0-dev.30.9).
Base zones and base query: the list stays as the builder wrote it. Another mod's detour in front of Kiln's (on the
builder, or on a caller of it) changes the return address the hook sees. So while the world save's site is known, a
return address that is no known site is placed by the stack below it: up to 8 return addresses from it down
(RtlCaptureStackBackTrace, which unwinds through every frame with unwind data), the first known site among them decides
(kiln.log notes the first such call once). The look ends at the first frame in one of the system's modules (`ntdll`,
`kernel32`, `kernelbase`, the C runtime's `ucrtbase`, `msvcrt`, `vcruntime140`, `msvcp140`; the same names under
Wine): that is a thread's start, never a mod's hook, and a worker thread's stack reaches it within a few frames.
Without a known site above it, the call gets the boxes, as it may be the world save, when a frame lies outside the
game exe, Kiln's own modules (`kiln-core.dll`, `kiln-*.dll`) and the system's: another module's code, or a relay in no
module; kiln.log warns once, naming it. It gets them too when the stack cannot be walked past the return
address (warned once). Only when all those frames are the game's own does it get none (warned once when all three
sites resolved). The three return addresses are sigdb names
(`build/RetSaveRegionsWorldSave`, `build/RetSaveRegionsBaseZones`, `build/RetSaveRegionsBaseQuery`). When the world
save's does not resolve (a game update broke its pattern), Kiln cannot tell the save from the others and every caller
gets the boxes, as up to 0.2.0-dev.30.8; when only the base-zone or base-query one does not, the world save alone still
gets them. kiln.build's start then logs a warning naming the missing names, and its kiln.caps row
`build.persist_callers` names them too (unavailable, `symbol-missing`, when every caller gets the boxes). The three
names are on sigport's must-port list (`tools/sigport/must_port.json`): a re-port or check that loses
`build/RetSaveRegionsWorldSave` fails, one that loses the base-zone or base-query name only warns (the build can
still be verified). Entries that cannot be read, bounds that are
not finite or have min > max, or a list with more than 256 entries or count > capacity: boxes for every kept chunk.
The chunk JSON is never filtered. Up to 0.2.0-dev.30.8 every caller got a box for every kept chunk: Kiln's boxes were ECS base zones (stations,
storage and beds grouped by them, clients sent them) and Flame Altars in the world list.

## 13. Limits in the game's code: the altar check and the gifting distance (dev.32 limits registry; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`, svn 1287369. capstone over the read-only copies, sigdb `sigdb/symbols/<side>.d/limits.json`
(`sigdb_check.py` resolves every name on both). [static] unless tagged.

- **The altar check** `limits/AltarLimit` (S `0x93dea0`, C `0xe96c80`, the same 67 bytes on both sides): `mov rax,[rcx+0x20]`
  (the BalancingRegistry's table; none: answer 1; the `0x20` is `limits/altars.registry` since 0.2.0-dev.32.16, the same on all
  seven builds, where kiln.content puts the table in its scratch registry and its hook reads it), `add rax,0x1b8` (`limits/altars.table`: `altarsPerFlameLevel`, a byte list),
  `movsxd rcx,[rax]` (the list's self-relative offset), then in both paths `movzx eax, byte [data + level]; mov ecx,0x10; cmp
  al,cl; cmova eax,ecx; ret`. So the answer is `min(altarsPerFlameLevel[level], 16)`, the 16 an immediate in both paths
  (`limits/altars.cap`). There is no bounds check of the level against the list's count. Its callers (More Flame Altars'
  `AltarLimitHook.cs`, XHL): the build cursor, the hosted world's placement checks, the reclaim check and the UI's counts.
  Kiln's hook (limits.maxAltars, only when the value is not 16) calls the game's code first and answers `min(that, cap)` at or
  below 16, else `min(the level's byte read as the game reads it, cap)`, and the game's own answer when that byte cannot be read.
  The game's base system still counts 16 bases (section 12: the grouping's 16 area slots).
- **The gifting distance** `limits/GiftRange` (S `0x93de70`, C `0xe96c50`): `movss xmm0,[rip+d]; ret`, the literal `2500.0`
  (S `0xbe4394`, C `0x13d528c`): the squared distance, 50 m. The host's gift check (S `0x19e9f9`, C `0x3fd719`, the same bytes):
  `mulss; addss` (the squared distance between the players) `call <getter>; comiss xmm6,xmm0; ...; ja <past the gift>`; the
  client's UI asks it twice more (`setae` sites `0x2bb572`, `0x2bb7b9`). The literal is read by one more instruction besides the
  getter, so Kiln hooks the getter (limits.giftingRange, metres, answered squared), never the literal. sigdb pins the getter by
  a `rel32` capture at the host's check (XHL Unlimited Gifting Range's resolver finds it the same way).

## 14. The altar count every step, and leaving altars out of it (kiln.rules.base_count; all 7 builds)

sigdb `sigdb/symbols/server.d/rules-base-count.json` (feature `rules.base_count`; the client composes the server file),
checked by `native/services/rules/base_count_sigdb_test.py` on the 7 read-only copies. [dis] unless tagged. Server
27094742 addresses unless noted.

- **The count is made again in every server step.** Program `home_base_count_reset` (`rules/BaseCountReset`, `0xfb260`)
  zeroes ServerProgressSystem's count (`+0x1c`, `rules/basecount.count`) and highest altar level (`+0x20`); program
  `home_base_count` (`rules/BaseCount`, `0xfb040`) walks every `BaseIdComponent` and, when its abandoned byte
  (`+0x28`, `rules/basecount.abandoned`, compared with `r12b` after `xor r12d, r12d`) is 0, does `inc dword [SPS+0x1c]`
  (iterator slots `[rbp-0x41]` = BaseIdComponent, `[rbp+7]` = ServerProgressSystem). Nothing of it is saved, so a world's
  load counts again like any step: no fix-up at load is needed, and Kiln's change to it must be made in every step.
- **Who reads it.** Three checks call the altar limit (`limits/AltarLimit`, section 13) with the BalancingRegistry and
  ServerProgressSystem's Flame level (`+0x14`, `rules/basecount.level`) and compare the count: the build cursor
  (`rules/BaseLimitCursor`, `0x9fdd8`: `cmp eax, [rcx+0x1c]; ja`, else `or dword [rdi], 0x40` = MaxAltarCountReached;
  26430253/26430625 write it through `r15`, the second strategy), a reclaim (`@rules/BaseLimit.reclaim`, `0xc27eb`:
  `cmp [rcx+0x1c], eax; jae`), and the placement (`@rules/BaseLimit.place`, `0xc8139`), which compares the limit with
  `rules/BaseCountReserved` (`0x20c960`) = the count + the non-empty entries of the bases system's 16 reservation slots
  (24 bytes each, `rules/basecount.slots` = 16; section 11's peer reservations). A twin getter (`0x20d4a0`) reads `+0x18`
  of a table at `+0x1d80` for another system; `@rules/BaseCountReserved.body` pins the right one by its body.
  `network_server_progress` copies the count into the replicated `NetworkServerProgress` (u16 `+4`), which a joined
  game's build cursor compares with the limit it computes itself (section 11) [dis; the joined game's side not run].
- **Leaving altars out.** kiln.rules.base_count wraps `home_base_count` (kiln.world BEFORE and AFTER stages, made at the
  first named altar; both programs' updates must be the sigdb functions, and the program's lists must name
  BaseIdComponent, BalancingRegistry and ServerProgressSystem; `server_progress` must read `Level` and write
  ServerProgressSystem). BEFORE, at the step's first slice: the count must read 0
  (reset in this step; otherwise the step is left alone) and room = max(0, 16 - AltarLimit(level)). AFTER, per slice: for
  each named altar the game counted (abandoned byte 0), the count goes down by one (compare-exchange, never below 0) while
  room lasts. So with L = the limit, the placement allows a new altar only when (altars - left out) + reservations < L,
  that is altars + reservations < L + left out <= 16: the world never holds more than the game's 16 bases (section 12:
  the base grouping's 16 areas). That holds only while L is the limit the room was taken with: the level the limit reads
  (`+0x14`) is written by program `server_progress` (from the progress entity's `Level`; the only program that reads
  `Level` and writes ServerProgressSystem), whose order against `home_base_count` and the checks is not known, and a
  mod's limit (limits.maxAltars) changes on the tick thread. So a third stage, AFTER on `server_progress`, and the
  tick's Pre and Post put the altars past the new room back on the count at once (only while the count is still the one
  Kiln left; both programs write ServerProgressSystem, so they never run at once). Without that stage active nothing is
  left out. The levels' limits rise by more than one (6 at level 3, 8 at 4, 12 at 7: docs/re/world-status.md), and an
  admin's set-flame-level jumps several. Host test:
  `native/services/rules/base_count_test.cpp` (the stages over a fake world: room, skipped steps, slices, the refusals).
- **The 7 builds** (each with `rules.base_count` on; offsets `0x28`, `0x1c`, `0x20`, `0x14`, 16 on all):

| Build | home_base_count | reset | reservation getter | cursor check | AltarLimit |
|---|---|---|---|---|---|
| server 26430253 | `0xf9110` | `0xf9330` | `0x208df0` | `0x9e98b` | `0x93dea0` |
| server 27054986 | `0xfb040` | `0xfb260` | `0x20c960` | `0x9fdd8` | `0x94f1b0` |
| server 27094742 | `0xfb040` | `0xfb260` | `0x20c960` | `0x9fdd8` | `0x94f740` |
| client 26430625 | `0x339610` | `0x339830` | `0x4705a0` | `0x29aeab` | `0xe96c80` |
| client 27054636 | `0x33d3d0` | `0x33d5f0` | `0x476170` | `0x29d668` | `0xeb6670` |
| client 27063612 | `0x33d3d0` | `0x33d5f0` | `0x476170` | `0x29d668` | `0xeb7150` |
| client 27093864 | `0x33d500` | `0x33d720` | `0x4762a0` | `0x29d798` | `0xeb77e0` |

- **Not seen in a running game yet:** the stage's effect on a placement at the limit, a joined game's cursor and base
  list with an uncounted altar, and the world-selection count (section 12: it follows the save's records, not this count).

## 15. Prop scale, and why a prop is not moved in place (kp-scale, 0.2.0-dev.32.17; all 7 builds)

Static reads only (**[dis]** capstone on server 27094742, **[data]** the program records in `sigdb/programs/*/` and the
descriptors' flags `+0x180` read from all 7 exes, **[refl]** `sigdb/types/*/`). Nothing here was seen in a running game.

- **The collider is made once.** `static_collider` (flags `0x8`, INIT: it runs on newly created entities only, like the
  `*_init` programs; tpl `ColliderResourceComponent`, read `CurrentTransform`, write `StaticCollider`, sys-write
  `ecs::ColliderSystem`, without `Collider`) builds a static prop's collider from its CurrentTransform and stores its
  handle in `StaticCollider+8`. Its pose is the position (32.32 fixed point, each times 2^-32), the **scale's x alone**
  (`movss xmm0, [rcx+0x28]`) as the fourth float, then the rotation (`[rcx+0x18]`), the same pose shape as
  docs/re/action-speed.md row 14. The client's `static_collider_client` (flags `0x9`) does the same for
  `StaticClientCollider`. **[dis] [data]**
- **Nothing moves it later.** `move_colliders` (flags 0, every step) updates the colliders of moving entities and is
  `without MoveColliderWithRay, StaticCollider, StaticTransformDynamic`; `collider` (`0x200`) makes dynamic colliders and
  is `without StaticCollider`. No program writes `StaticCollider` again but `gravity_static_collider` (with `Gravity`).
  **[data]**
- **So a placed prop cannot be moved in place safely.** A tracked write of a prop's CurrentTransform position or
  rotation is saved and replicated (docs/re/world.md "What the save does with it"), but its collision, interaction and aim
  volume stays where the prop was made, on the server and on every client, until the entity is made again (a restart; a
  client also when it streams the prop in again). Whether a client even draws a static prop at a changed transform is
  not known (`StaticTransformDynamic`, a component that exempts an entity from `move_colliders`, suggests static
  transforms are not expected to change). A real in-place move would have to rebuild the collider: remove and add
  `StaticCollider` again (whether that runs the INIT again, and whether the remove frees the old collider in
  `ecs::ColliderSystem`, is not known), or call the ColliderSystem's own create/destroy. Neither is done; Kiln has no
  in-place prop move (0.2.0-dev.32.17 dropped it), and moving a prop stays remove + place (a new entity).
- **The game's own scale is uniform.** `scale_init` (flags `0x8`, read `ScaleComponent`, write `CurrentTransform`) sets
  the transform's scale x, y and z to `ScaleComponent.uniformScale` (`movss xmm6, [rax]`, then
  `[rax+0x28]`, `+0x2c`, `+0x30`) in the creation step. A template with a ScaleComponent therefore overwrites a spawned
  transform's scale with its own uniformScale unless the entity's ScaleComponent says the same. Its order against
  `static_collider` in that step is the scheduler's and was not read. **[dis] [data]**
- **What kiln.build does (props.cpp, prop_scale.h).** A prop placed at a scale (an absolute value; 0 leaves the
  template's own scale untouched: CurrentTransform at 1 and the template's ScaleComponent as it is, as before 32.17)
  gets it in the spawned CurrentTransform (x, y and z: one factor), and, when the new entity has a ScaleComponent, that component's uniformScale set to the same
  factor right after the create (no program has run on it yet). So `scale_init` keeps it and `static_collider` builds the
  collider at it, in whichever order the two run. The layouts come from the build's reflection, by name, checked at kiln.build's start: keen::WorldTransform
  56 bytes, `position` +0 (24), `orientation` +24 (16), `scale` +40 (keen::float3, float32 x, y, z at 0, 4, 8), and
  `keen::ecs::ScaleComponent.uniformScale` (float32 at +0 of 4 bytes) on all 7 builds (`sigdb/types/*`); a build where
  they differ turns off only the kiln.caps row `build.prop_scale`. **[refl]**
- **After a restart.** The save's entity records hold template, position and a packed rotation, no scale (docs/re/world.md
  "Transform scale and the save"), and a loaded prop's ScaleComponent is its template's (not saved). A scaled prop loads at
  its template's size and its INIT programs build the collider at that size. Kiln.World's kept scales (kiln.saves'
  `entity/kiln:world`) set the transform's scale again once kiln.saves matched the prop, after its INIT ran: the prop is
  drawn at its scale (where the client takes the replicated transform) but collides at the template's size. Putting the
  scale in before the INIT would need Kiln to match the save's records inside the creation step (a loader hook, or an
  INIT program of Kiln's ordered before `static_collider`): not done.
- **Addresses** (update functions; flags):

| Build | static_collider | static_collider_client | scale_init | move_colliders |
|---|---|---|---|---|
| server 26430253 | `0x6bb6e0` (0x8) | no update (0x9) | `0x108540` (0x8) | `0x6b9bb0` (0) |
| server 27054986 | `0x6bf720` (0x8) | no update (0x9) | `0x10a400` (0x8) | `0x6bdb90` (0) |
| server 27094742 | `0x6bfad0` (0x8) | no update (0x9) | `0x10a400` (0x8) | `0x6bdf40` (0) |
| client 26430625 | `0xa1ebf0` (0x8) | `0xa1ee20` (0x9) | `0x348ee0` (0x8) | `0xa1d0c0` (0) |
| client 27054636 | `0xa25760` (0x8) | `0xa25990` (0x9) | `0x34cc30` (0x8) | `0xa23bd0` (0) |
| client 27063612 | `0xa256d0` (0x8) | `0xa25900` (0x9) | `0x34cc30` (0x8) | `0xa23b40` (0) |
| client 27093864 | `0xa25c20` (0x8) | `0xa25e50` (0x9) | `0x34cd60` (0x8) | `0xa24090` (0) |

### Prop collider boxes

Static inspection and resource replay on server 27235125 / client 27234833, re-verified on Hotfix 9 server 27410843 /
client 27410447. All pairs below are server / client RVAs.

- `static_collider` at `0x6bf960` / `0xa25e90` (Hotfix 9: `0x6bf9c0` / `0xa25f60`) reads the rotation at CurrentTransform +24 and only the scale at +40.
  Its call at `0x6bfb19` / `0xa26049` (`0x6bfb79` / `0xa26119`) enters `ColliderCreate` at `0x61f280` / `0x986410` (`0x61f2e0` / `0x9864e0`). The bounds walk at
  `0x61d900` / `0x984a90` (`0x61d960` / `0x984b60`) visits the 12-byte variants of `dataArray` before the physics lock. The dispatch at
  `0x61f990` / `0x986b20` (`0x61f9f0` / `0x986bf0`) composes the offset (+8) and orientation (+20) with the part pose via
  `0x65fb10` / `0x9c6ca0` (`0x65fb70` / `0x9c6d70`). The shape starts at +80. Kiln reads these fields by reflected name.
- The box path at `0x61db20` / `0x984cb0` (`0x61db80` / `0x984d80`) uses the corners at ±halfSize (`0x838110` / `0x11bada0`; Hotfix 9: `0x838170` / `0x11baff0`).
  The capsule at `0x8383f0` / `0x11bb080` (`0x838450` / `0x11bb2d0`) extends along the rotated local Y axis from the offset by the signed length.
  Its endpoints each extend by the radius in all directions. The cylinder at `0x838620` / `0x11bb2b0` (`0x838680` / `0x11bb500`) centres the
  segment at half the length. Kiln projects the two end discs onto each world axis. A sphere at
  `0x838aa0` / `0x11bb730` (`0x838b00` / `0x11bb980`) extends by the radius about its offset.
- Each build has 3,888 `Prop_` templates. Nine lack `ColliderResourceComponent`. The other 3,879 have one Root
  entry each, including 21 empty shape lists. The game data reader decoded 6,669 boxes, 621 capsules, 262 spheres
  and two cylinders on each side. Signed half sizes and lengths occur in the data. The reflected JSON walker
  flattens the single scalar in a sphere shape to a number.
- Across all 1,724 unique `ItemInfo.equipment.placedEntity` templates on Hotfix 9 (`27410843` / `27410447`), 170 are
  living/non-prop (excluded by `TemplateFamily` / ECS components), 1,475 decode with shapes, 9 lack
  `ColliderResourceComponent`, 64 have an empty shape list, 4 are multi-mode (`modes=11`) skeleton companions, and 2
  (`Shelf_Secret_01`, `Shelf_Secret_02`) attach a dynamic collider to bone slot `Chest`; their extent stays unknown
  and is bounded (below).
  Zero single-mode Root templates have `enabled=false`, `colliderModeSetup.defaultMode=false`, or an unsupported shape
  subtype across all 12,454 templates on either build.

**Shapes between calls (33.27).** kiln.gamedata publishes no change of a template, so kiln.build keeps each decoded
collider with a copy of the template's whole resource (kiln.assets `resource_data`, only where it is the address
kiln.gamedata reads) and uses it only while the resource still holds those bytes. A collider's values and list
headers lie inside the resource, so an edit, its revert, a clone's fields and a new world's data all change them;
`find` still runs first, which lands a Gate write waiting for the entry. A bounded answer (below) is kept like a known
one; a fully unknown one is not. All 12,454
server `TemplateResource`s total 44.5 MB (median 1.3 KB, largest 49 KB). On Kiln 33.26 a real server took 202 to
268 ms for one collider query with no match over 16,679 to 23,443 objects. On the host, with stub services, 24,000
props over 1,500 real collider components went from 74 ms a call to 12 ms once kept (66 ms for the first call). The
stubs leave out the game's own entity reads and gamedata's reflected walk; no in-game time was measured after the
change.

**Bounded colliders (33.27).** Of the 12,454 server templates on Hotfix 9, 1,477 are living, projectile or bait and
10,977 can be props: 8,189 of those decode to one Root entry, 2,774 have no collider component, and 14 have shapes
that all decode but cannot be placed. Three are the `Shelf_Secret_01/02/03` bookshelf doors (one box on slot `Chest`,
at most 1.04 m from it). The other eleven have 11 modes: ten characters and one trap (at most 2.60 m). Their client
models stay close to the model origin: the furthest bounding-box corner is 3.38 m for the shelves (`Shelf_Secret_03`;
box -1.01 to 1.01 m wide, 0 to 3.20 m high), and no more than 4 m over the ten templates with a `ModelResource`, even
with their `globalScale` (up to 1.3). kiln.build
takes a slot to be at most 10 m from its part's origin at scale 1, adds the furthest point of any shape of any mode from
its slot, and uses the cube of that radius (times the largest scale axis) around the part. A collider query leaves the
prop undecided only when the box around that cube and the prop's other parts meets the query. The animated slot
positions were not read; 10 m is a margin over the model sizes. A mod that gives such a template a far larger model,
with the slot more than 10 m from the origin, would be missed outside that radius; longer shape offsets are counted.

The query encloses the authored shapes at the current part transforms. It includes trigger shapes. A static
collider can retain its initial pose after a transform edit or scale restoration as described above. Neither the
resource replay nor these bounds verify live registration, contact or clearance.

## 16. Compacting the terrain saved for enlarged altar zones (32.38)

The world-save caller of §12 loops over its region list in order. For each entry it copies the bounds,
then passes the terrain array, VoxelWorld and bounds to a wrapper. The wrapper copies the bounds to
aligned storage and passes the store and the material GUID table to the inner writer, the optional
`build/VoxelSaveRecord` gate. Current RVAs from the offline executable copies follow.

| Build | World-save call | Wrapper | Inner v6 writer |
|---|---|---|---|
| Client 27234833 | `0xe88875` | `0x10e1820` | `0x10e0f20` |
| Server 27235125 | `0x7ce8b5` | `0x848430` | `0x847b30` |
| Client 27410447 | `0xe88945` | `0x10e19a0` | `0x10e10a0` |
| Server 27410843 | `0x7ce915` | `0x848540` | `0x847c40` |

The v6 stream begins with a version byte and 256 material GUIDs. The rest is a sequence of level-6
chunk keys (three signed 16-bit cell coordinates and a 16-bit level) and 64 block descriptors each.
Client `0x10d509e` skips 0. Descriptor 1 represents air, and 2 through 128 represent full blocks of
material one less than the descriptor. At `0xc0` and above the low six bits and next byte give the
big-endian length, at most 2,048 bytes (`0x10d51bd`). This includes a two-byte trailing check that
`0x10d94f0` excludes from the input to `build/BaseBrickDecode` (client `0x10f4d30`). Before material
remapping, the loader compares this little-endian word with the low 16 bits of XXH3-64 of the
1,024 decoded bytes (client `0x10d9644` through `0x10d9673`, via `0xfbfc30`).

**Material identity.** Client `0x10f57e4` and server `0x85c884` compare the 4,096 bytes of
`keen::VoxelWorldResource.materialGuids` at resource offset `0x1c` with the VoxelWorld table at
`+0x1bc`. Setup copies the table and builds the nonzero GUID index at VoxelWorld `+0x11c0`
(`0x10f5850` / `0x85c8f0`). The save wrapper passes the table. The load wrapper (`0x10d5e78`
/ `0x83c938`) passes the index. The loader starts with an identity map, skips zero GUIDs and
looks up each other GUID by its low 32 bits with linear probing. Missing GUIDs become material 0
(client `0x10d4de0` through `0x10d4ec5`). Before comparing indices and again before publishing,
Kiln requires the active world's table pointer, the same 256 GUIDs in the record and an identity
lookup for every nonzero GUID. A changed table, duplicate nonzero GUID or remap vetoes the record.

The after-hook snapshots the active base prefix before Kiln appends its boxes. It matches BaseId and bounds,
reads the altar entity's Level and uses `kiln.base_rules`' original size for that level. Every new list
invalidates the previous plan. The writer and publication must match the same server session and step.
Only a block wholly outside this box and equal in all 512 cells to the baked brick (§9) becomes
descriptor 0. Equality uses both
bytes of every cell. The short check cannot establish it. A chunk containing only zeros can then disappear.
Kiln verifies each compressed block's check on decode, including blocks it proposes to omit. It re-parses
both streams and verifies the kept descriptors, bytes and decoded cells before changing the game array.
A block whose baked brick can't be read is kept as it is, and every other block of the record is still decided on its
own (since 0.2.0-dev.33.31; a kept block is always valid). A failed check still leaves the whole record alone. The
session cache remembers, per chunk bytes, what was proven and which blocks weren't read; only those are read again.
This reduces total saved volume after collection. It cannot recover keys skipped by the original writer.

**Terrain that isn't loaded (static, client 27410447 / server 27410843; not run).** The column acquire looks its tile
up through the resource handle lookup (client `0x10e8d90`, server `0x84fb20`), which stamps the entry with the resource
system's frame counter whether or not the tile is loaded: the stamp that makes the game load it (§4, shown for the
reader's lookup on an earlier build). So a missed read asks for the tile, and a later save reads it, with no player
near. The first save of a session, and its retries within a few seconds, can still run before the tiles arrive: Kiln
does not ask for them ahead of the first save, and does not remember proofs across sessions (that would need the baked
data's identity for terrain that isn't loaded, which Kiln doesn't read).

**What asking costs (static, client 27410447; a player's log for the times).** The application has one loader for these
tiles, used by the client's world, the hosted world, terrain and Shroud, at every level: a 150 MiB heap
(`0x9600000`, "VoxelDataContentLoader", constructed at client `0x859075` / server `0x83fdbf`), 1,024 entries. Its update
(client `0x10f83e0`) runs once a frame. An entry stamped in the last two frames and not loaded starts to load when it
fits; when it doesn't, its size is added to what is needed, and loaded entries that nobody stamped in the last two
frames go, oldest first, until that much, 10 MiB and 16 entries are free. A level 6 tile takes 0.44 MB (median) to 5.3 MB,
so about 230 fit. A save pass over 32 zones of 239 m can miss some 200 tiles; asked for in one frame, they would push
out everything the players are not using in that very frame. What a player stands on then is already in the world's
mesh and collision, but anything that has to be read again waits behind them. So a pass (`PassTiles` in `voxel_save.h`)
asks for the first missing tile of each record, which Kiln always did, and for 32 more, about 14 MB; the handle's
data pointer (`+0x20`) tells a tile that isn't loaded from one without the column. A read of a loaded tile stamps it as
well, but that asks for nothing.

After its first missing brick a record is read on only while the pass has taken less than half a second. After that a
record nothing was proven for before is left as it is, as before 33.31, and one with proven blocks keeps to those.
After two unreadable bricks and no good one in a 4 m column of a loaded tile, the rest of the column is not tried.

**Any mix of dropped and kept blocks loads (static).** The loader (client `0x10d4db0`) takes the 64 blocks of a chunk one
by one: a 0 is skipped with nothing inserted (`0x10d515f`), anything else goes into the store (`0x10e2720`), and a chunk
that isn't in the stream isn't missed. The game's own writer (`0x10e10a0`) makes such chunks itself, 0 for blocks outside
the box or not in the store. After the load the zone job (`0x10f5fb9`) waits until the box's tiles are ready, reads every
brick through the ordinary reader (saved blocks first, then baked) and puts it in the store. So a game without Kiln, or
with an older one, builds the same terrain from a partly shrunk record. If a later game version changes the baked terrain
of a tile, a kept block stays the old one and a dropped one becomes the new one: such a seam can now lie inside an
enlarged area, where it lay at the area's border while the whole record was kept.

**Baked columns.** A ready tile and a loaded resource alone do not establish that the requested
column exists. Client `0x10d3820` and server `0x83a1b0` initialize the control and payload spans to
null. An out-of-tile column or bad offset can take the zero-height exit (`0x10d3b67` / `0x83a4f7`)
without populating either. A truncated control stream leaves the payload null. In both cases the
reader reports unknown and releases the resource and lock. A four-byte zero-height header supplies
valid empty spans. Seek (`0x10ee6d0` / `0x8556e0`) advances to the lesser of Y + 1 and column
height. A miss means air only at or above the height at handle `+0x78` in a valid column. A seek
inconsistent with that height, an underflowed control bit count at `+0x48`, or a cursor beyond
the payload rejects the read. The save path also refuses other levels and bricks outside the
grid, including the synthetic floor below Y = 0. Patched tiles are compared as loaded in this world.

## 17. World voxel usage and possible allocation failures on Hotfix 9

Static inspection (**[dis]** capstone) across pre-update (`client 27234833` / `server 27235125`) and Hotfix 9
(`client 27410447` / `server 27410843`). RVAs below are `client 27410447` unless paired or tagged.
These are possible failure paths. A red meter, a region count and a successful save header cannot tell
us whether a given placement reached one, which cells persisted or how many materials the player spent.

- **Exact `Voxels` meter formula (`usedTerraformingBudget`).** `VoxelWorld::getUsedTerraformingBudget`
  (C `0x10e1c10`, S `0x8487c0`; pre-update C `0x10e1a90`, S `0x8486b0`) loads `store = [VoxelWorld + 0x1220]`,
  calls `Allocator::getStats(store + 8, &stats)` (`0x8c7180`), and returns `float(stats.usedBytes) / float(stats.capacityBytes)`
  (`stats+0x00 / stats+0x50`). The allocator is a fixed-size TLSF heap (`"Terraforming"`) carved from the 64 MiB
  (`0x4000000`) `"VoxelData_Server"` / `"VoxelData_Client"` parent heap:
  - Solid `VoxelWorld`: **`0x2600000` (38 MiB = 39,845,888 bytes)** on client (`0x85332d`), hosted server (`0xe70272`),
    and dedicated server (`0x7b5702`), identical across all four builds.
  - Fog `VoxelWorld`: `0x1400000` (20 MiB) on all four builds (dedicated `0x7b575d`). Clearing the Shroud writes here;
    since 0.2.0-dev.33.17 Kiln grows it like the Solid arena (§19, "The fog store fills").
- **Replication and UI display.** The server sends `usedTerraformingBudget` in `GameMessageLoginResponse` (`0xe7b773`)
  and `ServerInfoMessage` (`0xe870b9`, resent only when `|new - old| > max(0.001, 0.001 * max(|old|, |new|))`).
  The client writes `GameClient + 0x6c6d6c` (`0x856f49`, `0x87baeb`), copies it to `+0x469fb0` on tick (`0x8820b0`),
  and the UI (holding `GameClient + 0x1f0`) reads `+0x469dc0`. `worldCapacityTooltip` (`0xd0c880`) shows the row at
  `>= 0.8`, colors it red at `>= 0.9`, adds the overload warning only at `>= 1.0`, and formats `value * 100.0` as `%.1f%%`.
- **Distinct world limits.**
  - **Voxels (`usedTerraformingBudget`).** No voxel-specific refusal flag was found in the inspected cursor path.
  - **Entities (`usedSavegameBudget`):** `[GameServer + 0x20] + 0x4b0` (dedicated `[obj + 0x478]` via `0x709800`),
    replicated beside voxels (`+0x6c6d68 -> +0x469fa8`, UI `+0x469db8`), sets cursor flag `SaveMemoryBudgetExhausted`
    (`0x80000`, `0x29d7ec..0x29d83c`) at `>= 0.999`.
  - **Factories:** `count / 1000.0` (`0x3c4cb0`), sets `FactoriesBudgetExhausted` (`0x100000`, `0x29d857..0x29d869`) at `>= 1000`.
  - **Water:** `[WaterSim + 0xbc4]` replicated from server (`0x11567d9`); separate fluid column cap `[r15+0xc] * [r15+4] * 8` (`0x113cc40`).
  - **Save base array & per-record cap:** `save2` (`0xe4aaa0`, `[rsi + 0x1178]`) starts inline at 16 bases and grows dynamically on the
    heap (`0x873160` / `0x847b20`); `[save2] Savegame exceeds base limit.` (`0xe4b4ef`) fires only on grow/element-init failure.
    Each individual `VoxelSaveRecord` still caps collection at 4,096 chunks (`0x1000` stack array, §12).
- **Three allocation failure paths in `VoxelStore::insert` (`0x10e2720`, returns `void`).**
  1. **Chunk map growth.** `VoxelStore::create` (`0x10d8b6a..0x10d8bed`) sizes `store + 0x120` from hardcoded
     stock constants `0xa0` (160 m) and `0x10` (16 bases): `16 * ((160 + 30) >> 4)^3 = 21,296` rounded up to `32,768`
     (`maxCount = 0x8000`, `capacity = 65,536` slots = `1.008 MiB`). Inserting chunk `#32,769` hits `HashMap::findOrInsert`
     (`0x10ea4ee..0x10ea508`), which sees `capacity < 0x20000` and requests **4× growth = `262,144` slots**. `HashMap::grow`
     (`0x10f4ca8`) -> `0x10f3fb0` allocates the new `262,144`-slot table alongside the old table via non-fatal `0x88d400`
     (`32 KiB + 2 MiB + 2 MiB = 4.03125 MiB` of table storage). This is about 10.6% of the nominal heap.
     The remaining 89.4% is arithmetic for that one growth request. The meter does not indicate whether a grow
     is needed, whether the table already grew, or how much contiguous space remains. If allocation fails,
     `ChunkMap::getOrCreate` (`0x10e3130`) can return `{NULL, 0}` and the insert can return without a log entry.
     `VoxelLoadRecord` (`0x10d4db0`, calls at `0x10d520a` and `0x10d578e`) checks no insert result. A different
     allocation order on reload could affect growth. Neither a permanent failure nor a restart trigger is established.
  2. **320 KiB chunk pool slab (`0x10e3227..0x10e3262`).** With no reusable slot and a full slab, the next slab needs
     `1024 * 0x140 + 8 = 327,688` bytes from `store + 8`. Allocation failure erases the key and returns `{NULL, 0}`.
  3. **Per-chunk compressed brick / block-table allocation (`0x10f660c..0x10f66d3`).** Building blocks (materials `128..255`) are
     never uniform-encoded (`0x10e33b0` allows only air `0x0000` or terrain `1..127` at fill `0xff`). TLSF failure jumps to
     `0x10f694a` and silently drops the brick.
- **Partial placement rollback and material accounting.** `VoxelWrite` (`0x10e36c0`) runs the blueprint edit callback into stack
  brick buffers (recording modified per-material counts in `uint32[256]` and setting `changed = 1` at `[rbp + 0x88]`) **before**
  calling `void StoreCommit` (`0x10e3330`). Different bricks of one edit could therefore have different outcomes.
  `VoxelWorld_placeBlueprint` (`0xaa1fb0`) returns `byte [rbp + 0x88]` (`0xaa218f`). The server caller
  (`0x4988a7 -> 0x4988d1 -> 0x498290`) can see the temporary counts even if a later allocation failed.
  Client prediction uses `store + 0x1f0` (512 chunks) and a 500 ms expiry (`0x10f70e4`, `0x1dcd6500` ns).
  Distinguishing prediction from a partial write needs server-side placement, inventory and reload observations.
- **Terrain snapshots in empty zones.** `BuildZoneSystem` (`0xee04b0`, called at `0xe81197`) enqueues
  new/expanded base boxes via `0x10d79c0` (`0xee0a13`) into `VoxelWorld + 0x1a40`. `VoxelWorld::update` (`0x10f52d0`,
  `0x10f5fb9..0x10f61b1`) drains that queue once tiles are ready (`0x10ebca0`), reading every 4 m brick of baked terrain in
  `floor(lo/4)*8 .. ceil(hi/4)*8` (`0x10da8b0`) and calling `StoreCommit` (`0x10e3330`) into `store + 0x120`.
  A zone can use storage even with no player construction. A half-open 160 m cube intersects at most
  `11^3 = 1,331` 16 m chunks by volume. The save writer also counts touching faces (§12). With both ends
  on the chunk grid, it can consider 12 positions per axis, up to `12^3 = 1,728` candidates for that cube.
  Neither bound gives a count of distinct stored chunks or their byte cost. Alignment, overlap, zone sizes,
  content and compression all matter. The 4,096-chunk writer cap applies to one record. Kiln's
  `compactBaseTerrain` skips stock-size zones. Its synthetic 35-record test checks only that decision.
- **Client meshing pools (rendering vs persistence).** Client `VoxelMeshing` (`0x1e13e0`, `0x1e1584..0x1e1615`) allocates fixed
  TLSF pools (`VoxelMeshing/Nodes` 18 MiB, `VoxelMeshing/Chunks` 2 MiB, `VoxelMeshing/Meshing` 12 MiB), alongside the client
  `VoxelWorld`'s own 38 MiB `"Terraforming"` TLSF heap (`0x85332d`) and 32,768-chunk initial map. Whether world-wide high chunk
  volume drives texture smearing through client pool exhaustion or downstream GPU/shader state is not established statically.
- **Pre-update (`27234833`/`27235125`) vs Hotfix 9 (`27410447`/`27410843`).** `VoxelStore::create`, `ChunkMap::init`,
  `ChunkMap::getOrCreate`, `HashMap::findOrInsert`, `HashMap::grow`, `VoxelStore::insert`, `StoreCommit`, `VoxelWrite`,
  `VoxelSaveRecord`, `getUsedTerraformingBudget`, `PlaceBlueprint`, `VoxelWorld_placeBlueprint`, `BuildZoneSystem` (`0xee04b0`
  vs `0xee03e0`, 193 instructions), `VoxelMeshing_init`, and `worldCapacityTooltip` showed no relevant change in the
  inspected paths. The comparison does not rule out a game or mod regression elsewhere. A matched comparison would
  need separate controls for game version, Kiln version, zone count, zone size and reload.

## 18. Dynamic uncapped Solid VoxelStore expansion and client mip smearing (33.10)

Binary inspection across all 11 cached builds (`client-26430625`..`27410447`, `server-26430253`..`27410843`) plus
`renderer/bricks/brick_renderer.gpc` and `renderer/renderer.gpc` SPIR-V proved that both silent block drops and
client "hall-of-mirrors" texture smearing share the exact same root cause in Solid `VoxelStore` (`38 MiB` `"Terraforming"`
TLSF arena + `32,768`-chunk initial map).

- **Client mip-rebuild overflow and hall-of-mirrors shading failure.**
  - `VoxelStore::buildSyncPacket` (`C:0x10dfb40`, `0x10dfd43: cmp eax, 6`) replicates only level-6 chunks. The client
    generates coarse mip levels `5 -> 4 -> 3 -> 2 -> 1 -> 0` locally in `VoxelStore::updateMips` (`C:0x10f7050`) and
    inserts them into the **same** `store + 0x120` chunk HashMap and `store + 8` 38 MiB TLSF arena.
  - The pending mip-rebuild `HashSet` (`store + 0x5300`, count at `+0x5338`) allocates from the same 38 MiB arena and
    never shrinks after draining (`1.0-4.1 MiB` permanently retained).
  - When total L0..L6 chunks cross `32,768` (`~26k-29k` level-6 chunks plus `~4k-7k` L5..L0 mip chunks), `HashMap::grow`
    attempts a 4x allocation (`4.03125 MiB` alongside the old `1.008 MiB` table) and silently drops remaining L5..L0
    mip chunks on OOM.
  - Close-range `VoxelMeshing` LOD 0 (`<= 32 m`) reads level 6 directly and writes depth + visibility (`vis >> 27 == 3`).
    `BrickTree` traverses top-down from L0..L5: missing L4/L5 mip chunks fall back to baked terrain (air above ground),
    setting `atlasIndex = 0`. `BrickCollectFeedback` requires `atlasIndex != 0` to subdivide to L6, and
    `BrickMaterialCount` skips shading pixels whose `BrickTree` leaf has `atlasIndex == 0`. Without `ClearGBuffer` in
    release, GBuffer targets retain stale previous-frame pixels while depth occludes behind them.
- **Per-instance 5-slot vtable override (Approach A / Variant A1).**
  - Embedded `TlsfAllocator` at `[VoxelStore + 0x08]` (`sizeof == 0x110`) exposes a 5-slot vtable (`C:0x14013e8`:
    `dtor`, `alloc`, `free`, `slot3`, `getFlags`). Every `alloc` and `free` in the Voxel module dispatches virtually
    through this vtable (`0` direct non-virtual calls on client or server).
  - `TlsfAllocator::freeInternal` (`C:0x8c6280` / `S:0x59c8b0`) enforces a single-pool primary range check
    (`ptr in [primary_ptr, primary_ptr + primary_size)`) and triggers `int3` for any pointer from an added pool when
    `flags & 4` is set. `TlsfAllocator::destroy` (`C:0x8c5d10` / `S:0x59c340`) only frees the primary pool.
  - Kiln hooks `build/VoxelStoreCreate` (`After`), `build/TlsfAllocatorDestroy` (`Before` + `Observe`), and `build/VoxelUsedBudget`
    (`After`), verifying all 5 vtable slots lie in the main executable image before overriding only `vtable[1]` (`alloc`)
    and `vtable[2]` (`free`) on Solid `VoxelStore` (`params->terraformingSize == 0x2600000`) instances and, since
    0.2.0-dev.33.17, Fog `VoxelStore` (`0x1400000`) instances (§19, "The fog store fills").
  - On OOM, `VirtualAlloc` runs outside `[self + tlsf.spinlock]` (`0xf8`, lock word `0x80000000`), then attaches the
    slab via `build/TlsfAddPool` under spinlock and updates the sigdb-captured `TlsfHeap` stats offsets (`pool_count`,
    `peak_pools`, `committed`, `peak_committed`, `capacity`). Extra-pool frees validate membership in `extraPools`,
    read exact `tlsf_block_size` (`[ptr - 8] & ~3`, verified at `C:0x4c2040` / `S:0x24dc10`), poison with `0x7f800bad`
    when `flags & 0x10`, call `build/TlsfFree`, and decrement `liveAllocCount` and `usedBytes`.
  - `TlsfAllocator::destroy` `Before` closes and drains active operations, adjusts stats back, and
    `VirtualFree(MEM_RELEASE)`s every extra pool before `destroyFixed`; `Observe` restores the original vtable after
    `destroyFixed`.
- **Verified RVAs (`1.0.2.4` and `1.0.2.5`, 11/11 unique):**

| Build | `VoxelStoreCreate` | `TlsfAllocatorDestroy` | `TlsfAddPool` | `TlsfFree` | `AllocatorGetStats` | `VoxelUsedBudget` |
|---|---:|---:|---:|---:|---:|---:|
| Client `27234833` | `0x10d8960` | `0x8c5c80` | `0x4c1f00` | `0x4c2710` | `0x8c70f0` | `0x10e1a90` |
| Client `27410447` | `0x10d8ae0` | `0x8c5d10` | `0x4c1f70` | `0x4c2780` | `0x8c7180` | `0x10e1c10` |
| Server `27235125` | `0x83f520` | `0x59c2e0` | `0x24daf0` | `0x24e1f0` | `0x59d750` | `0x8486b0` |
| Server `27410843` | `0x83f630` | `0x59c340` | `0x24db40` | `0x24e240` | `0x59d7b0` | `0x8487c0` |

## 19. The fog VoxelWorld's 16-slot job queue and the Shroud over Flame Altar bases past the 16th (33.12)

Reports: more than 16 Flame Altar bases (MFA, XHL, `maxAltars`; KR-J8C6 35 altars, KR-CF53 21): the base check says
"Flame protected area" while the Shroud over some bases stays. Read on all 11 pinned builds (`client-26430625`..
`27410447`, `server-26430253`..`27410843`); RVAs below are 1.0.2.5 (`C:` client 27410447, `S:` server 27410843).

- **The queue.** Each `VoxelWorld` (`0x2150` bytes) holds a job queue at `world + 0x1aa0`, a SmallVector:
  `{T* data +0, u64 count +8, u64 capacity +0x10, grow callback +0x18, tagged allocator +0x20 (bit 0 = growable),
  T inline[16] +0x28}`. The VoxelWorld init (`C:0x10d30b0`, `S:0x8399d0`) sets data = inline, the grow callback
  (`C:0x10d6be0`, `S:0x83d680`, a jump to the SmallVector resize `C:0x10ed5f0`), allocator = count = `r9` (zeroed by
  `xor r9d, r9d`) and capacity = 16. With no allocator the resize fails, so the queue never grows past 16.
- **A job, `0x48` bytes, POD** (the game moves it with `movups`/`memmove`): `+0x00 i32 min[3]`, `+0x0c i32 max[3]`
  (min + size), `+0x18..+0x20 i32 cursor[3]` (`(min - 12) & ~7`, advanced by 8 as the job steps through chunks),
  `+0x24` padding, `+0x28 u64 mask[4]` (256 fog voxel ids to clear: bit `b` is `[job + (b >> 6) * 8 + 0x28] >> (b & 63)`).
- **`build/FogJobPush`** (`C:0x10f3830`, `S:0x85a7d0`):
  `void (VoxelWorld*, const i32 min[3], const i32 size[3], const u64 mask[4])`. It first removes every queued job whose
  box the new box holds (`entry.min >= min` and `entry.max <= min + size` on each axis, signed; memmove; the mask is not
  compared), then appends: when count + 1 > capacity it calls the grow callback (asked for 32 slots, soft-fail flag
  set), whose resize returns false with the queue untouched when the allocator is null, and the job is **dropped**
  silently. It never skips the new job for a queued box that holds it. The earlier pinned builds (`C:0x10f3670` on
  27234833, `S:0x85a680` on 27235125) have other codegen with the same signature, layout and drop, but remove only the
  first queued job with an equal box. Either way the removal comes first, so a push that removed a job always has room,
  and after the call "the new job is the queue's last entry" holds exactly when it was appended: a dropped push removed
  nothing, so no queued entry has its box.
- **Who pushes.** Only the base-zone Shroud lift sync (`C:0xee04b0`, pushes at `0xee06f8`/`0xee0ba3`; `S:0x978d00`,
  `0x978f48`/`0x9793f3`). Its context holds the BuildZoneSystem (`[world + 0x1790]`) and the fog VoxelWorld. Two loops
  push (read on `C:0xee04b0`, KR-TC92 audit `dev33/out/kr-tc92-audit/liftsync-ee04b0.asm`):
  - **Push-all** (`0xee0570..0xee07dd`): one job per zone of BuildZoneSystem list 0 (`[bzs + 0x10]`, count `+0x18`,
    `0x48`-byte entries `i64 min[3], i64 max[3]` in 32.32 metres; the job's box is `trunc(min m * 2)` and
    `trunc((max - min) m * 2)` in 0.5 m fog units), when the lift's on/off state (Flame level at least the setting
    `flameLevelFogRemoval`, settings `+0x89`, read at `0xee051a`) or the Flame level differs from the values the sync
    cached. A world load always starts with new values, and a zone removal resets the cache (`0xee0956`), so both push
    every zone. A zone flag change does not.
  - **Change list** (`0xee07f8..0xee0bb9`): BuildZoneSystem's changes (`[bzs + 0x100]`, `0x68`-byte entries: old box
    `+0x00`, new box `+0x30`, removed flag `+0x65`, terrain snapshot handle `+0x66`). A **new or grown** zone gets one
    push of its new box once its terrain snapshot is queued (`0x10d79c0` at `0xee0a13`, push at `0xee0ba3`). A
    **removed** zone gets the Shroud restored over its old box (`0xee08e1`), and the cache reset above re-pushes every
    zone.

  The mask is
  the same for every job of one call: each fog voxel id whose level (`C:0xaa4cb0`, `S:0xa364b0`: the byte at
  `FogVoxelMapping + 0x60 + id`) is set and at most the
  flame level, so a higher flame level gives a superset. Below the level threshold, and for a removed zone, it instead
  restores the Shroud in the zone's box (`C:0x10eca50`, `S:0x853820`, a chunk invalidation that leaves the job queue
  alone). It is called by the server step (`C:0xe809f0` at `0xe81197`; `S:0x7c6770` at `0x7c6f8f`), which also calls
  **`build/VoxelWorldUpdate`** (`C:0x10f52d0`, `S:0x85c300`) for the solid (`[world + 0x1778]`) and the fog
  (`[world + 0x1780]`) VoxelWorld every 10 ms (`C:0xe80ab2`/`0xe80abe`, `S:0x7c683b`/`0x7c6847`). So push, update and
  lift run on one thread. The update drains the queue near its end (`C:0x10f61c3..0x10f629c`, `S:0x85d1f3`): a 10 ms
  budget, the job step `C:0x10f6970(world, job, deadline)`, a finished job swapped with the last and count - 1. With
  more than 16 zones the lift pushes them all in one step before any update, so jobs 17 and up are dropped, and a later
  level change re-pushes them all and drops them again.
- **`build/VoxelWorldDestroy`** (`C:0x10da020`, `S:0x840ba0`): resizes the queue to 0, clears `+0x18`/`+0x20`, frees the
  world. The server world teardown calls it for both worlds (`C:0xe722e2`/`0xe722fa`, `S:0x7b7902`/`0x7b791a`).
  `C:0x10d2c20` is an unreferenced twin. The client also updates (`C:0x853944`, `0x886c04`/`0x886c15`) and destroys
  (`C:0x854fec`/`0x855004`, `0x8555c3`/`0x8555db`) its own VoxelWorlds; no push reaches them, so Kiln keeps nothing for
  them.
- **Kiln (`build.fog_job_overflow`, `native/services/build/fog_jobs.{h,cpp}`).** Kiln keeps the jobs the game drops and
  does not write game memory (option A). FogJobPush is observed (innermost, read-only): when the new job is not the
  queue's last entry the game dropped it, and Kiln keeps it per VoxelWorld (at most 4096), first dropping the kept jobs
  whose box it holds (the game's dedup). Before each VoxelWorldUpdate the kept jobs go back, oldest first, through the
  game's own FogJobPush (unhooked), only while count < capacity. With a free slot the append always fits and nothing
  makes the game skip the job, so a job that does not end up last switches the fix off for the session. A job the game
  queued is kept too when a kept job's box holds it but its ids do not hold all of the new job's (nested zones): that
  older job's push would otherwise take it out of the queue, so it goes back after it (at worst it runs twice; a job
  only clears fog ids, so jobs commute). The lift sync gives one mask per call and re-pushes every zone when the level
  changes, so a newer job holds an older one of its zone, box and ids; that is also why Kiln's containment dedup is safe
  on the earlier builds. VoxelWorldDestroy (Before) and the world stop drop kept jobs. Known limit: a zone removed while
  its job is still kept gets the Shroud restored (above), and the kept job can then clear it again; the game has the
  same race for a job still queued, Kiln only widens the window while the queue drains. Rejected: giving the queue the
  world's allocator (option B: its lifetime and the tag semantics are unproven) and a bigger inline array (the struct is
  the game's).
- **The fog store fills (0.2.0-dev.33.17, KR-TC92).** A job clears fog by writing into the fog VoxelWorld's store:
  `[fog world + 0x1220]` (`build/world.store`), whose TlsfAllocator at `+8` (`build/vstore.alloc`) is the same 20 MiB
  `"Terraforming"` arena class as the Solid one (§17), made by the same `VoxelStore::create` with `terraformingSize
  0x1400000` (S:`0x7b575d`; the Solid store's `0x2600000` at S:`0x7b5702`, both in `S:0x83ef80`). Measured on a
  dedicated lab (server 27410843, Kiln 33.16 + this lane's diagnostics, `dev33/out/b3317-fog-store/REPORT.md`): a fresh
  world's fog store holds 1,034 KiB; each 239 m lift job (MFA's 187% zone at altar level 4-5) over Shroud-root ground
  added 0.05-3.5 MiB (mean 1.6 MiB over 12 jobs; a job's writes depend on how much of its box is fogged). After 12 such
  jobs the arena stood at 19,023 of 20,480 KiB, and from then on every job ran to the end (queue empty) but wrote
  nothing: the store stayed at 19,023 KiB, the in-mask fog ids (levels 1-4) at every sampled spot stayed, fallback
  0 KiB, and nothing was logged. The arena's 1.4 MiB left did not take the job's next allocation. Which of
  VoxelStore::insert's three failure paths (§17) it hit was not traced (path 1, the chunk map's 4× growth, asks
  4.03 MiB at once); all three are non-fatal and silent, so the write is dropped and counted nowhere. The lift then
  does nothing for every later zone, including a new altar's. A world load pushes every zone again (above), so a
  world past the arena hits it again at each load (whether lifted fog is saved at all was not checked: the lab did not
  reload).
  A new altar on a full arena, measured the same way (12 such jobs, arena at 19,099 KiB, then at each of 4 new
  Shroud spots a 74.8 m push, MFA's tier-1 box, followed by a 239 m push, the tier-4 box): neither push cleared any
  sampled point (a 3×3 grid within 25 m and a 24-point ring at 70-100 m, 4 heights each), and the arena's use
  and allocation count did not move. With Kiln's growth (below) the same test cleared the whole inner grid
  at the 74.8 m push and the whole ring at the 239 m push (2 spots with Shroud; the third had none).
  The lift's mask is the same for those jobs as for the ones that cleared (ids with levels 1..Flame level), so this
  is not the level rule.
- **Kiln (`build.voxel_store_dynamic`, `native/services/build/voxel_store_dynamic.{h,cpp}`, 0.2.0-dev.33.17).** The
  VoxelStoreCreate After hook that takes over the Solid store's TlsfAllocator (§18) now also takes the store made with
  terraformingSize `0x1400000` (primary `0x1400000` checked), with the same 5-slot vtable override, add-pool growth
  (32 → 64 → 128 → 256 MiB slabs, OS headroom guard, `voxelStoreMaxMiB` per store), membership-checked free (a pointer
  outside the store's own primary and pools is never forwarded) and destroy-time release. The allocation that does
  not fit adds the pool and is retried inside the same call, before the insert sees a result, so while the store can
  grow no lift write is dropped and nothing needs pushing again; a refused growth drops the write as before, until the
  next push-all. The HUD Voxels meter, the stats API and the vanilla-client envelope stay Solid-only.
  `kiln/config/build.json` `"fogStoreDynamic": false` keeps the stock 20 MiB. kiln.build also reports the fog store
  (`fog_jobs.cpp`, through `build/AllocatorGetStats`): its use after each lift with the lift's job count and the
  arena's peak, a warning past 90% when the arena cannot grow, and fallback-heap use. A client's own fog VoxelWorld
  (the visible fog) has its own 20 MiB arena; no push reaches it (above) and how it clears was not traced. Kiln
  clients grow that arena too (`side=client`), not checked in a lab.
- **Verified RVAs (11/11 builds unique; `tests/fog_jobs_sigdb_test.py`):**

| Build | `FogJobPush` | `VoxelWorldUpdate` | `VoxelWorldDestroy` | VoxelWorld init |
|---|---:|---:|---:|---:|
| Client `27234833` | `0x10f3670` | `0x10f50a0` | `0x10d9ea0` | `0x10d2fe0` |
| Client `27410447` | `0x10f3830` | `0x10f52d0` | `0x10da020` | `0x10d30b0` |
| Server `27235125` | `0x85a680` | `0x85c140` | `0x840a90` | `0x839970` |
| Server `27410843` | `0x85a7d0` | `0x85c300` | `0x840ba0` | `0x8399d0` |

## 20. The heap of animated bodies (1.0)

Client 27410447 (RVAs without a prefix), server 27410843 (`S:`). Everything here is read from the code **[dis]**; sizes are worked
out, nothing was measured in a running game.

- **One heap a world, of a fixed size.** `AnimationGraph_Server` `0x2c00000` (44 MiB; a dedicated server `S:0x237a80`, a hosting
  player's game `0x4a21b0`), `AnimationGraph_Client` `0x1900000` (25 MiB, `0x84adb5`) and `AnimationGraph_Prediction` `0x1000000`
  (16 MiB, `0x84adea`). The two of a player are made when their game enters a world and destroyed when it leaves. Making a heap
  writes only TLSF's headers, so the part nobody uses takes address space and commit, not RAM.
- **One function makes the store in it** (`build/AnimatedBodiesCreate`, `0x926dd0`; `S:0x75f120`), called from `0x4a220b`,
  `0x853ea8` and `0x853ed3` (`S:0x237adb`). Its parameters: the heap at +0, the number of places at +0x28 (u64: `0x800`, 8 for the
  prediction), the type at +0x31 (0 server, 1 client, 2 editor, 3 prediction). The 0x110-byte system is followed by records of 4,048 bytes a place: 8,290,304
  for 2,048. A record keeps its animation graph's GUID at +0x550. Places are numbered in 16 bits.
- **What a body takes:** `docs/re/models.md`, "What an instance takes of the heap": about 596,000 bytes for a player. That makes
  (46,137,344 - 8,290,304) / 596,000 = 63 in a server's world and (26,214,400 - 8,290,304) / 596,000 = 30 on a player's screen.
  With 480 mod states it is 45 and 21, with 2,000 it is 27 and 12. The prediction's 16 MiB hold 28, and it has 8 places.
- **Full.** The heap's flags are 6: an allocation that may fail answers null, with no other heap behind it. The set-up of a body
  (`0x94be40`) then answers 3, and `0x94de80` takes the body off the active list for good: it stands still. Without a free place
  the body gets id 0 and isn't animated either. Small lists grow through `0x88d1a0`, which ends the game when it gets null.
- **What fills up after it.** The 2,048 places. Then, on a client only, the pool of skin matrices on the graphics card: `0x7fffe0`
  bytes in 8,192 blocks (`0x1742a0`), 48 bytes a joint of each skinned model, so about 1,700 models with 102 joints; a model
  without room is skipped. The scene's poses are kept in chunks that grow.
- **Creation.** The caller's stack holds the parameters. Display and prediction reuse the block with different counts.
  The record initializer at `0x94ab60` (`S:0x783e80`) gets its capacity from the count. The call site ignores failure.
  The 16-bit free list ends at `0xffff`. The last usable index is `0xfffe`. The prediction store passes through
  `0x8540ce` and `0x3ab280` to the serialized list reader. Its count stays eight.
- **Allocation failures.** The pose and node calls at `0x94c6df` and `0x94c74d` check for null. The auxiliary
  allocations at `0x9275f1` and `0x92769b` can fail while setup still returns success. AllowNull alone does not
  establish that a body can live without the block. A fatal wrapper can end the game even with free memory.
- **Kiln (`build.body_store_dynamic`, `native/services/build/body_store.{h,cpp}`, 1.0).** For a matching heap, the
  before hook installs the shared vtable from §18. Before increasing the count it tries a padded array allocation and
  returns the block. The after hook restores the count even during unwind. If creation succeeds, Kiln records the system
  and slot list until the first structural free. The store destructor runs before TLSF destruction. The latter can be
  delayed. The shared destroy hook drains pins and returns extra pools. The game's TLSF destroy helper at `0x4c2770`
  (`S:0x24e230`) returns without traversing them. A live job racing shutdown still needs a lab check.
- **Older builds stay off.** The patterns are found there too, but the heap's contents were only read on these two:
  the features carry a `qualification` for them (`sigdb/symbols/{server,client}.d/body-store.json`,
  `tests/body_store_sigdb_test.py`).
