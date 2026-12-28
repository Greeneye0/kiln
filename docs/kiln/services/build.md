# kiln.build: world edits the game saves and replicates

Mods change the world (terrain, building blocks, props) the way the game itself does, so **vanilla clients see the
result** and the game's save keeps it. Plus WorldEdit-style schematics (`.kschem`), a per-session undo journal,
`Build.PlaceOnce` (a structure placed once per world), structures in data packs and `/build` admin commands.

| Layer | File |
|---|---|
| C table | `native/core/abi/services/kiln_build.h` (`kiln.build` v1) |
| Native | `native/services/build/` → `kiln/services/kiln-build.dll` |
| Symbols | `sigdb/symbols/server.d/build.json` (features `build.read`, `build.write`, `build.items`, `build.zones`, `build.persist`, `build.voxel_save`, `build.voxel_store_dynamic`) |
| Managed | `managed/services/Kiln.Build/` → `kiln/host/Kiln.Build.dll` (`Build`, `Schematic`, `BuildCommands`, events) |
| Sample | `mods/samples/Schematics` (the `/build` commands, a built-in outpost, outposts placed once per world) |
| Test | `mods/tests/build-test` (four boots: SIGINT, kill -9, cleanup) |
| Evidence | `docs/re/build.md` |

## How it works (and the game's rules it follows)
- **Voxels.** Terrain and building blocks are the same grid: 0.5 m cells (level 6 of the engine's pyramid), origin
  (0, 0, 0), 20480 x 20480 cells. A cell is the engine's own u16: material (1..127 terrain, 128..255 building-block
  materials such as Rough Wood Block 143) and fill 0..255 (255 solid). Kiln reads cells through the `ecs::VoxelGrid`
  interface the game publishes and writes them through the engine's block writer and store commit, the sink every
  building and terraforming kernel of the game ends in. The store tracks changes per connected peer: every client gets
  the new cells like after a player's own edit.
- **Streaming.** A dedicated server keeps voxel tiles (128 m) resident only around bases and players. Kiln asks for
  the tiles an edit needs (reading a tile makes the game load it in 1-3 s) and the async API waits for them
  (`BuildOptions.LoadTimeout`, default 20 s). Sync calls on a tile that is not loaded throw `BuildException` (and ask
  for it).
- **Saving.** The game saves terrain **only inside player-base build zones**; everything else regrows at the next
  restart. Kiln remembers the 16 m chunks its own writes touch (`kiln/data/kiln.build/regions/<world GUID>.json`).
  When the game saves the world, Kiln adds boxes to the list of regions that save writes, for the kept chunks the
  bases do not save whole already, so Kiln's edits are saved like a base. Inside a Kiln region the players' own
  digging is kept too. `Build.Release(box)` forgets regions (the terrain there reverts at the next restart).
  `Build.ReleaseWith(box, options)` (since 1.0) can ask protected zones first: with `RespectZones`, a zone that denies
  `Actor` terraforming anywhere in the 16 m chunks the box touches (or zones that cannot be checked) refuses the whole
  release, and the `BuildReleaseResult` says which (`Refusal`, `Zone`, `Reason`; `Chunks` released otherwise). The question
  is about whole chunks because a release forgets whole chunks: terrain beside the box reverts too.
  **Kiln leaves out boxes beyond the world's limits.** The save rounds each box's 0.05 m inset to exact chunk faces in
  0.5 m cells: `min = 32 * firstChunk`, `max = 32 * (lastChunk + 1)`. The loader requires `min < max` on every axis,
  every min and max strictly above -1000 cells (-500 m), both Y bounds strictly below 9192 cells (4596 m), and both
  X/Z bounds strictly below 21480 cells (10740 m). Thus a kept chunk can get a box only when X/Z are in **[-31, 670]**
  and Y in **[-31, 286]**, inclusive. Kiln leaves other chunks out **before merging boxes**, so neighbouring and coarse
  boxes stay inside these bounds too. The kept-chunk JSON and `Keep`/`Release` records are unchanged: this is not a
  limit on edits. Kiln also counts the game's bases and leaves room for the rest of the save. If there is not enough
  room, Kiln groups edits into larger boxes before leaving any out (see [Limits](#limits)). Each affected save gets
  one `save regions:` warning in `kiln.log`, with separate counts for chunks beyond the map and chunks that did not
  fit. A skipped chunk's coordinates stay on file for the next save, **not** its terrain: edits missing from the save
  may be gone after a restart. Kiln does not change the game's own base entries or repair an already broken save.
- **Kiln's boxes, bases and Flame Altars** (kiln#136, thanks bisdat). The save writes one record per region, and the
  world list counts the records as Flame Altars. A base's own record keeps the terrain of the 4 m blocks its zone
  touches, so a kept 16 m chunk wholly inside a base adds no box, unless the base's zone touches more than 4,096 chunks
  (below, Limits). A kept chunk outside every base needs a box
  (neighbouring chunks can share one), and so does a kept chunk on a base's edge that reaches outside it, since the base's
  record drops the part outside its zone and Kiln knows only which 16 m chunks its edits touched, not where in them.
  The world list shows each box as one more altar: the save has no other place for terrain
  ([RE notes](../../re/build.md) §12). The box is only in the save: the base areas the game groups stations, storage
  and beds by, and sends to every client, are the real bases alone. (While a world loads, the game briefly treats
  every saved record, a box too, as a build zone, until the altars' own zones replace them.) Kiln decides at each save
  from the regions of that same save, even right after a load when an altar's zone is still its first size.
  When a base shrinks, moves, is abandoned or goes, Kiln plans boxes for its uncovered chunks at the next save; the
  JSON keeps every chunk either way. A world saved by 30.8 or earlier shows its extra altars until its next save.
  Up to 0.2.0-dev.30.8 every kept chunk had a box in every save, and the boxes were also base zones for the game's systems.
- **Transient edits** (`BuildFlags.Transient`) add no region and are gone after the next restart, also where the game's
  save writes them anyway (inside a player base, or in a 32-cell chunk another edit keeps): every transient write
  journals the cells it changed, their value before and after, on disk before it commits them: appended to
  `kiln/data/kiln.build/transient/<world GUID>.log`, which is compacted into `<world GUID>.bin` at each save, every
  second and when it grows. If the journal cannot be written (a full disk), the transient write is refused and nothing
  is committed, so no save ever holds a transient cell without its record. At the next start,
  once the world runs, each journaled cell that still holds what the transient write left gets its earlier value back,
  block by block as its tiles load, through the same store commit as any edit (players see it; no `BuildEditingEvent`
  is raised for it). A cell changed since (a player dug it) is left as it is; a block whose put-back commit fails stays
  journaled for the next start. A later edit without the flag takes its
  cells out of the journal (they are meant to stay), on disk before it commits; if that cannot be written, an edit
  that sets journaled transient cells is refused (`BuildException`, "unavailable") rather than risk the next start
  putting it back (edits elsewhere are not affected); a transient write again in the new session makes them that
  session's. Put-back cells stay on record until two world files were written after it. Limits: the journal holds
  8,192 blocks (about 4 million cells); past that, when the journal cannot be written, and while the world's identity is
  unknown (no kiln.saves, or
  kiln.saves could not read the world's id from the game; it reads it at load, also for a new world before its first
  save), a transient write is refused (`BuildException`, "unavailable"). `Transient` with `Unloaded` is refused
  (`ArgumentException`): the put-back needs the real earlier cells.
- **The game's own save rule** (`BuildFlags.GameSave` since 0.2.0-dev.32.1; native `KILN_BUILD_F_GAME_SAVE`, which kiln.build
  has since 0.2.0-dev.31.18, so a mod built earlier passed `(BuildFlags)64`): the write adds no
  Kiln region, so the game saves its cells inside base build zones (and in a chunk another Kiln edit keeps) and they
  regrow elsewhere at the next restart, as for the game's own tools and ShroudForge. Kiln's host for ShroudForge's `runtime.world.voxel.write` writes this way.
  It needs no save-region hook, takes cells it sets out of the transient journal like a kept write, and is refused with
  `KILN_BUILD_F_TRANSIENT`.
- **Crash behaviour.** The game writes the world when it saves (every 30 s, on a player leaving, on shutdown, on
  `Saves.Request()`). An edit followed by a save survives `kill -9`; an edit after the last save is lost by `kill -9`
  like any player edit. Kiln's region list is written within a second of an edit and is harmless when the edit was lost.
- **Props** are entities: Kiln places them with the components the game's building helper gives a placed prop
  (CurrentTransform, DisableRandomLootOnDestroy, UsedItem = what dismantling gives back). The game keeps props placed
  inside a base across a restart; props placed outside a base are not kept (seen on servers 27054986 and 27094742). Base
  mechanics (comfort, crafting stations in range, beds) count them like player-placed ones because the game recomputes
  those from entities every step. `Build.Props`, `Build.PropsOverlapping`, `Build.PropBounds`, `Build.PropColliderBounds`, `Build.RemoveProp`,
  `Build.PlaceProp`, `Schematic.Capture` and `ClearProps` exclude living entities (creatures, pets, farm animals such as
  `PLACEMENT_HELPER_*`, NPCs and villagers), active projectiles and animal food bait (using the build's reflected
  `TemplateFamily` and ECS components, including real child attachments of players or excluded entities on direct
  removal or bounds requests). Loose pickups and expiring `LifeTime` entities (such as combat spell totems and
  consumable firework shooters) are excluded under every filter except `PropFilter.All`, and `PropFilter.Placed` (the
  default for `Build.Props`, capture and `ClearProps`) also requires `UsedItem` and excludes `DoNotSave` entities.
  Legitimate building props — including props placed by a player in the current session (whose engine record names the
  placing player as parent until reload, without an attachment or despawn link), animal feeders
  (`Animal_Feeding_Feeder_*`, `TemplateFamily.Container`), storage chests, Flame Altars, workstations, wall dart traps,
  windmills/watermills, plants, signs and water props — are preserved.
- **Ownership.** Voxels have no owner in the engine. A Kiln edit names an actor (the player it is for, or none) and its
  mod; neither is written into the world. Kiln's edits never pass the game's building programs, so
  `Gameplay.Protect` zones do not stop them unless the edit says `BuildFlags.RespectZones` (then the actor is checked
  like a player building there; player edits with the build hammer stay governed by the zones as before). To protect
  player bases, an edit touching a base's build zone (the game's own BuildZoneSystem list) is refused unless
  `BuildFlags.InBases`, and props that would found a base (flame altars) need `BuildFlags.AllowAltars`.
  Since 0.2.0-dev.30.6, requested protection fails closed: without `InBases`, missing/unreadable base mappings refuse
  the edit; with `RespectZones`, an unavailable zone checker refuses it. Build status diagnostics distinguish those
  cases. Explicit `InBases` and leaving `RespectZones` unset preserve their existing opt-out behaviour.
- **What `RespectZones` checks.** A voxel or prop edit, `write_blocks`, water and `PlanSite`/`ApplySite` are refused
  when some part of what they edit lies inside a zone that denies the actor, whatever the sizes. Since 1.0 also
  `RemoveProp`/`TryRemoveProp` (they ignored the flag before; a removal asks whether the actor may break there, as a
  player's own dismantling does), `ReleaseWith(box, options)`, and undo and redo with `BuildHistoryOptions`
  ([below](#asking-zones-and-bases-before-an-undo-since-10)). Touching a face, edge
  or corner is not inside: the box asked about is 1 cm smaller on every face (the zone is never shrunk). A voxel edit's
  box is the one round the cells it changes (bases still take the whole box; a shape's margin of untouched cells doesn't
  count), a prop's the 1 m box round its position, water's the box checked, fringe included, a site's its footprint.
  "Smallest wins" zones decide position by position, as `zone_denies` does: a plot can be filled to its faces, and plots
  side by side lift the deny around them together, also where rounding leaves up to 1 mm between them. A shape `ADD`
  whose surface lies on a zone's face is still refused, as before, when the zone's cells there are air: `ADD` gives the
  air cells next to its surface its material, so it does write into the zone. Keep it a cell (0.5 m) away.
  kiln.gameplay answers for the whole box at once ([gameplay.md](gameplay.md), `kiln.internal.zone_box`): one pass over
  the zones, and box zones are exact. So are one or two sphere or cylinder zones that hold a part of the box between them;
  where three or more meet, the box is split, down to 1 cm, and a part still open then is refused. One check does a
  bounded amount of work (normally far under a millisecond) and refuses what is left ("too intricate to check"): only
  three or more round zones, one of them a sphere, that meet with a few millimetres to spare have come to that. Where
  kiln.gameplay's table is missing, block edits and water are refused, and `PlanSite` and `ApplySite` report the
  conflict `Unavailable`; nothing is written.
- **A refusal and what is already written (since 1.0).** A single edit is checked whole before it writes. A paste asks
  about every one of its props before anything is written, so one refused prop (or one that cannot be checked) refuses
  the whole paste. A paced edit (a job, a water fill or clear) can be refused after part of it is written: its result
  says how much (`BuildJobResult.CellsChanged` with `RollbackComplete`; `WaterResult.CellsAdded` and `CellsRemoved`).

## Surface previews (since 0.2.0-dev.32.16)

`Build.Surface(box, mask, faceBudget: 50_000)` reads exposed cell faces on the **server tick**, without editing,
recording history or keeping save regions. `Build.SurfaceAsync(box, mask, faceBudget, timeout)` uses `Build.Load`
to wait for the selection **and its six one-cell neighbour slabs**, sharing one timeout (default 20 seconds; it reads
as `Build.Load`'s, so `TimeSpan.MaxValue` and `Timeout.InfiniteTimeSpan` wait without an end since 0.2.0-dev.32.18:
before, the first threw `ArgumentOutOfRangeException` and the second had already run out).
The synchronous call asks for missing tiles and throws `BuildException`; unreadable neighbours are never guessed to
be air. Boxes use the normal Build limits (4,194,304 cells, 4,096 per axis). Their immediate neighbours must also be
valid, readable grid cells; an out-of-grid neighbour refuses the query rather than inventing an exposed edge.

- `BuildSurfaceMask.Classes` selects `Air`, `Terrain`, `Building`, or their flag combinations. The default is
  `Occupied` (terrain + buildings). Occupancy is the same as `Build.BlockAt`: **zero-paint building blocks are still
  occupied**, zero-fill terrain is air, and partial terrain fill is occupied. These are cell-cube previews, not the
  game's interpolated terrain mesh.
- `Materials` optionally intersects that class selection with raw material ids. Empty means all. Supply the ids for
  category shortcuts such as ores from your own material picker/catalogue; Kiln does not hard-code an ore list.
- `SurfaceOnly` intersects the mask with cells next to air. Occupied cells without an air neighbour have no exposed
  faces anyway; when explicitly selecting air, an enclosed air cavity is excluded but air next to other air is allowed.
- A selected occupied cell emits a face only against actual air, **not** against a different, unselected material.
  Selected air emits only faces toward occupied neighbours (useful for fill previews). Faces always belong to a cell
  **inside** the box; outside cells may occlude them but never produce extra faces.

`BuildSurface.Faces` contains `BuildSurfaceFace(Cell, Direction, Material, Kind)`, in z/y/x order, then
`NegativeX`, `PositiveX`, `NegativeY`, `PositiveY`, `NegativeZ`, `PositiveZ`. `TotalFaces` counts before thinning.
If the caller's nonnegative budget is smaller, `Thinned` is true and exactly the budget is retained, evenly and
reproducibly across that order (budget zero returns counts only). The budget is mod policy; Kiln does not enforce
Shaper's selection or permission limits.

### Sending a preview

`surface.Pages(maxPageBytes: 60_000)` produces independently decodable compact byte arrays. Each has a 48-byte
little-endian `KFS1` header (box, total faces, retained faces, page offset/count, reserved zero) and six bytes per face:
a u32 box-relative linear cell index, a byte packing direction and material class, and the material byte.
`BuildSurfacePage.Decode(bytes)` validates the header, bounds, record count and face codes and returns the page's
faces plus `Box`, `TotalFaces`, `RetainedFaces`, `Offset` and `Thinned`. An empty result still sends one header-only
page. Keep pages grouped by a mod-owned request id; offsets refer to the retained face list, not world cells.
Send the server's `Build.Grid` origin and cell size alongside the request when drawing cells on a joined client;
do not hard-code grid geometry or query the client's nonexistent server world.

Pass a byte budget **below your NetChannel's `MaxMessageBytes`**, leaving room for the request id and your message
codec's envelope. For a 1 KiB channel, for example, 1,000 bytes leaves 24 bytes. The default channel limit is 256 KiB
(configurable 1 KiB–16 MiB); its automatic 8,000-byte framing does not bypass that message limit. Pace pages to the
channel/client's byte budget (default 512 KiB/s); page generation itself does not send or rate-limit messages.
See [networking](../network.md). Page decoding is pure managed code and works on joined clients without world access.

| Capability | Kind | Says |
|---|---|---|
| `build.surface` | managed (Kiln.Build), static, first use | the managed face extractor and `kiln.build` reader are present and `build.read` is available; otherwise inherits the missing dependency's reason |

### Faces off the tick (since 0.2.0-dev.32.18)

`BuildSurface.FromCells(box, cellsWithShell, mask, faceBudget: 50_000)` makes the same `BuildSurface` that
`Build.Surface` returns, from cells you already read, with no world access. It runs on any thread, so the face work
(about 26 ms per million cells) can go in a Kiln task. Read the box grown by one cell on every side on the tick
(`Build.Read(new CellBox(box.X - 1, box.Y - 1, box.Z - 1, box.SizeX + 2, box.SizeY + 2, box.SizeZ + 2))`, about 1.5 ms
per million cells), then call `FromCells` in the task. For the same cells the result equals `Build.Surface`'s face for
face: same order, same thinning, same pages. That is because `Build.Surface` itself now lays its reads out this way and
runs the same face pass. Only the box and its six one-cell face slabs are looked at, so the shell's 12 edges and 8
corners may hold anything (a shell too big for one read can be assembled from several). The box rules are those of
`Build.Surface` (at most 4,096 cells per axis and 4,194,304 cells, the bound `BuildSurfacePage.Decode` accepts), and a
`cellsWithShell` that is not exactly the shell box's cell count is refused with `ArgumentException`. `FromCells` needs no
capability: nothing in the game can turn it off.

```csharp
var shell = new CellBox(box.X - 1, box.Y - 1, box.Z - 1, box.SizeX + 2, box.SizeY + 2, box.SizeZ + 2);
var cells = Build.Read(shell);  // on the tick
var surface = await Context.Tasks.Run("preview faces", ctx => Task.FromResult(BuildSurface.FromCells(box, cells, mask)));
```

Check `Build.SurfaceAvailable` before querying. An unavailable reader throws `KilnUnavailableException` naming
`build.surface`. No new native symbols, writes, or hooks are required; existing feature states are unchanged.
Host tests: `managed/tests/Kiln.Terrain.Tests/SurfaceTests.cs` (fixed cells, exact faces, halo occlusion, masks,
thinning, compact paging, invalid data and tile waits) and `SurfaceFromCellsTests.cs` (`FromCells` against
`Build.Surface` on a worker thread, edges and corners ignored, refusals). Actual tile streaming and rendered previews remain unverified
in a running game.

## Water (since 0.2.0-dev.32.17)

`Water.Available` guards `build.water`. `Water.Pour(at, cells, radius, options)` and
`Water.Draw(at, cells, radius, options)` call the game's water add/remove operations; amounts are full voxel cells
(`Water.UnitsPerCell` = 256, one cell is 0.125 cubic metres on the current grid). `Water.Fill(box, options)` counts
empty voxel cells per column, subtracts sampled water already there, and pours at the lowest empty cell.
Unpainted building cells are occupied, not air. `Water.Clear(box, options)` uses the altar's water-clear operation.
All world operations run on the server tick between updates, never in game hooks or world programs.

Water is **not a voxel material**. It flows and boils on some materials. Stone and building blocks hold it, Kiln-written
walls included; on some ground it may soak away slowly (in a lab, a dirt basin and a pit dug in natural ground held
their water unchanged for 40 minutes). Nothing makes water stay inside the selection. Lakes outside real bases can refill after
a clear; Kiln save boxes do not disable the game's keep-lake-level rule. `Water.BehaviourOf(material)` reads the
current resource by enum name. Unknown data returns `Unknown`. See [water boot settings](../modding/resource-patches.md#water-settings).
`Water.Column(x, z, yMin, yMax)` samples cells in the half-open height interval in exact 1/256-cell units (the game's
own storage precision; `Queries.WaterDepth` resolves each cell to ~1 mm, half a unit, without crossing cell tops, so
reading back poured water does not drift). On a large pool, `Water.Clear` sweeps column by column over multiple ticks
while live water flows back into already-cleared columns (draining a wide pool can take several passes). Because the
game's clear returns no removed volume, Kiln records each column from its pre-clear sample, and the game's own water
simulation still loses volume while water moves and spreads; across a multi-pass drain of a large pool (30 m wide over
4 passes), undo can restore several percent less water than the pool started with.

`WaterOptions` carries `Actor`, `Flags`, `Transaction`, `Journal`, `Label`, `LoadTimeout`, `ColumnsPerStep` and
`BasePermission`. Pours never use the game's sphere fill: in a lab it added 2 or 3 of 10 cells.
The default is one column per step (`ColumnsPerStep`: 1 or more, no upper limit). Missing voxel/water chunks, and water
reads the server's strict frame-read budget refuses, wait for later ticks, up to the timeout (default 20 seconds);
wrong-thread, outside-area, memory and fault refusals have plain reasons.
Right after a cut, `Fill` and `Pour` take longer (see "Water after a cut" below).
The game answers "not loaded" both for an inactive water chunk and when its water is not running at all, so a pour
that keeps getting that answer ends at the timeout with "that water isn't loaded yet, or the game's water isn't running".
`Draw` cannot distinguish an inactive water chunk from a dry one: the game's Remove returns zero for both, while
requesting an inactive chunk. A zero-volume draw therefore does not prove the water chunk was loaded.
`Clear` does not wait for voxel tiles; the game's clear supports inactive water chunks too.
Kiln puts no cap on the radius, the amount or a column's height, and no per-step budget on water reads or writes: a
large request is the game's work (its fill grows with the radius cubed; when it runs out of room, the edit ends with
"the game ran out of room for water"). Only safety checks stay: finite numbers, a radius above zero that fits a float,
an amount that fits a 32-bit count, and Kiln.Build's own box rule, the same as for voxel edits (at most 4096 cells an
axis and 4,194,304 cells a box; a pour's or draw's box spans its radius and volume).
A radius under half a cell (0.25 m) acts as half a cell, the target column alone: the game's Add and Remove reach no
column with less (they change nothing and answer OK).
A partial operation returns its actual added/removed amounts and retains its successful patches for undo.

Direct water calls bypass the game's player permission checks, so Kiln checks touched bases and requested protection
zones itself, including a conservative one-cell horizontal fringe around each Fill pour. Without `InBases`, touching
a base is refused; with `RespectZones`, the actor must pass building and terraforming zone checks. Missing rule data refuses rather than assuming permission. `BasePermission`, when supplied,
must allow every touched base even with `InBases`; use it for an own-bases-only policy. The predicate can call
`Bases.MayBuild` from Kiln.Blocks without making Kiln.Build depend on the higher-level blocks assembly.

By default, water edits keep the touched save region with `Build.Keep`, using the existing region limits and extra
Flame Altar trade-off. `GameSave` and `Transient` add no region. Unlike transient **voxel** edits, transient water is
not restored by the disk voxel journal: water inside a base or an already kept box may still save. Water that flows
outside the kept area is not guaranteed to survive a restart. Release regions with `Build.Release` as for voxels.
The game saves each box's water with its terrain; kiln.build hands the game's water save of a Kiln box the box's chunk
bounds (sigdb `build/WaterSaveRecord`, on all 7 builds), as the load reads them back. On a build where that name does
not resolve (a kiln.log warning at start) the load drops that water as corrupt and only the terrain comes back.

**Base water (`fixBaseWaterSave`, on by default, since 0.2.0-dev.32.17).** The game keeps a record's bounds in whole
half metres, rounded, but saves its water from the unrounded bounds. So without a fix the water of a base whose edge
lies on a half cell (a Flame Altar's zone centre sits a quarter metre off the grid) comes back half a metre further
along each such axis (+X, +Z) at every load, and water next to a wall on that side runs into the wall and is lost: a
lab basin of 6 x 6 columns kept about 70% at each restart, the same basin in a base whose edges lie on whole cells all
of it (docs/re/build.md §12). With the fix the same hook hands the water save of every other record (every base) the
record's bounds as the save file keeps them, the ones its load reads back, so the water comes back in the columns it
was saved from, from the first save after the update on: a save written before it shifts once more at its load, and
the half-cell column a base edge cuts on its low side is outside the saved bounds (as it is outside the loaded ones),
so water there may still be lost. The saved file is the game's own format: the load is always the game's own code, Kiln changes only
the bounds the save is handed. A server admin turns the fix off with `{"fixBaseWaterSave": false}` in
`kiln/config/build.json` (the config folder: `kiln/config`, or the active profile's configDir), read at start: restart
the server after a change. kiln.log says at start `save regions: base water save fix on` (or `off by
kiln/config/build.json`), and once, at the first save that changes a base's bounds, `save regions: a base's water is
saved with its bounds as the load reads them back`. Kiln's own boxes keep their chunk bounds either way. The fix runs
with Kiln's save regions on (`build.persist`; when they are off, or `build/SaveRegions` does not resolve, kiln.log says
at start that the water save fixes are off) wherever the world is saved: on a dedicated server (checked in a lab), and
in the game of a player who hosts (the same hook on the 4 client builds; not checked in a lab).

Water patches join `BuildTransaction` through `WaterOptions.Transaction` (retain its actor). Await water edits
before committing: `Commit` refuses while one is pending, and a job waits for water calls joined through its transaction.
They record sampled before/after column arrays and count against the owner's history cell budget. A write whose
after-sample is unavailable retains explicitly missing volume, rather than guessing a distribution to undo.
Undo and redo apply the edit's own rules again before every water write: the same flags and actor, and only the
bases its `BasePermission` allowed during the edit (history keeps that list, not the mod's predicate). The check
covers the write's one-cell horizontal fringe. Water a new base or zone now protects is left alone and counted as
missing, with the reason. Volume an undo has already reversed is used up: if the undo stops part way (a timeout or an
unload), or a job's rollback stops part way and keeps its history, a later undo never reverses that volume again.
The game's Remove lowers a column's surface and its Add stacks on it, whatever cell they aim at, so a reversal takes
removals from the top of each column down and additions from the bottom up. Undo, redo and a job's rollback all run in
the same order: recorded water is drawn out first, then voxels, then props, and recorded water is poured back last
(since 1.0; before, an undo or rollback moved all its water first and a redo moved all of it last). Reversal changes only
the available recorded volume and preserves conflicts;
`UndoResult.WaterRestored` and `WaterMissing` are in full-cell volumes. Missing water of at least 1% of what the edit
recorded, or of a cell, makes `Complete` false with “some water had flowed or drained away since”, and so does nothing
restored of recorded water (a small pour that flowed away). Smaller shortfalls still count as complete (allowing for
leveling remainders and older undo records), `WaterMissing` saying how much. On large multi-tick fills or drains, live
simulation flow loss can still exceed the 1-cell threshold and mark `Complete` false; inspect `Refusal`,
`WaterRestored`, `WaterMissing` and `Reason` rather than treating `Complete == false` on a water edit as a failed
undo. Recorded reversal credit is capped to the operation's actual reported
volume: water flowing into an after-sample must not make undo remove more than the edit poured. Redo contains only the part undo actually restored. History is
session-only and water undo is best effort, not an exact rewind of a flowing simulation.

**What the level kept from its cell (since 1.0).** A pool levels out while it is drained, and water poured into one
column runs on into columns whose turn has not come. A reversal that goes cell by cell and never past a cell's recorded
level then leaves part of the recorded water out (measured before 1.0: the undo of a drain 30 m wide brought back 68 %).
What is left after the last cell is now moved over the entry's own columns: poured into the lowest surface first, up to
the surface that stood there before the edit, or, where the reversal takes water away, drawn from the highest first, down
to the level the water stood at before. A column recorded late goes by its neighbours: water side by side stood at one
level, down to the floor or ridge between them. So a pool behind a ridge, or a puddle on a ledge over a pool, keeps a level
of its own, and water that was falling into a pool does not raise it. Nothing is poured into what has been
built there since, or above a roof over the water; a dry column built up from its floor takes the water on top of that, up
to the old surface. Where water is falling into a pool, only what stands above the old level is drawn. Only recorded volume is moved and never more of it, also when an undo or a job's rollback stops partway
and a later one goes on; what a rule, zone or base refused is not moved elsewhere. Water that has come in since already
stands toward the old surface, so pouring never goes above it; drawing may take such water, above the old level and up to
the missing volume, in place of the water that left. The columns are looked at first and then written, at the water pace
(128 steps a tick), in up to 8 passes while one still moves water; each write is checked and recorded like every other, so
a redo takes it out again and a stopped run goes on where it was. What is left within the 1% / 1-cell threshold (above) is
tried on up to 128 columns only.

**Water after a cut (since 1.0).** For some ticks after a cell is cut, the game's add takes nothing, or lets the water
run off. Kiln waits those ticks out itself.

`Water.Fill` and `Water.Pour`:

- They wait when one of Kiln's own edits opened cells where the water goes less than 8 ticks ago: a write, a shape, a
  patch, a broken block, a paste, a job, an undo, a redo or a job's rollback. For a fill that is each column and its
  neighbours, for a pour the box round its radius and volume. Elsewhere they don't wait.
- After a cut Kiln did not see (a player's pickaxe, the game) the add takes nothing although there is room. They then
  ask again, a tick later each time: up to 8 times for a column or a pour, and 32 times in all for one fill.
- When the game still takes nothing, `Ok` is false and `Reason` says so. What was added stays counted, and a fill goes
  on with its other columns. A column with no room, or already full, is `Ok`.
- After each wait, zones, bases, the transaction, the loaded tiles, the server and the mod are checked again, and the
  volume is planned from what is there then. The waits end at `LoadTimeout`.
- Await `Fill` and `Pour` before committing a `BuildTransaction`; because they may now wait after a cut, calling
  `Commit` or `Dispose` while one is still waiting throws `InvalidOperationException`.
- After a cut Kiln did not see, the game may also put the water a cell higher and report it as taken. Kiln can't tell
  that apart, and counts it as added.

`Water.Draw` and `Water.Clear` don't wait.

A reversal (undo, redo or a job's rollback) that has cut cells waits 8 ticks before pouring water, and asks again, a
tick later each time, when an add into an open cell still takes nothing (up to 8 times a cell and 32 in all) before that
water counts as missing. A reversal that cut nothing, or pours no water, waits for nothing. What others pour or build
there in those ticks stays: the pool is filled up to its old surface, and what no longer fits is in `WaterMissing`. In a
job's rollback the wait does not count toward its `LoadTimeout`.

Host coverage is in `managed/tests/Kiln.Terrain.Tests/WaterTests.cs` and `WaterAfterCutTests.cs`, using fake water
writes and sampled columns.
A lab on dedicated server 27054986 with a signed-in bot read back pours, draws, fills, clears, undo and redo, basins
of stone, dirt and Kiln blocks, a Kiln-written wall (water levels out within seconds once part of it is removed),
one-column clears and restarts. **Not observed:** what players see (the bot has no water of its own, so replication to
clients is unknown), and the wait for an inactive water chunk: the dedicated server kept every chunk the lab reached
(up to 8 km from the player) active, so `NotLoaded` retries and their timeout are covered by host tests only.

### Lake levels

On the server tick, check `Water.LakesAvailable` and call `Water.Lakes()`. This requires
[`queries.water_lakes`](queries.md#runtime-lakes), independently of pour and draw.
Check `Ok` and `Reason` before using the returned `Lakes`. An empty successful list means the
server is tracking no lakes right now. Loading chunks, merging lakes and restarting the world can
all change the list.

Each `WaterLake` has a runtime `Id`, `ColumnCount`, `AverageSurfaceY`, nullable `KeepHeightY`
and world-metre bounds from `Min` inclusive to `Max` exclusive. The box can include dry columns or
overlap another lake. Select a lake explicitly and pass that snapshot back in the same tick.
An id can be reused. Fetch a fresh snapshot after any wait. If another edit changed the target
or bounds in the same tick, read it again before retrying a `StaleLake` refusal.

- `Water.SetLakeLevel(lake, surfaceY)` sets an absolute target in world metres, rounded to 1/256 of
  a simulation cell, and updates enabled keep-level dispensers linked to that lake without re-enabling
  disabled ones. The target must be above the lake floor with room for the game's probe above
  the surface. The simulation decides when to refill.
- `Water.ReleaseLakeLevel(lake)` clears the keep flag and pauses and unlinks linked keep-level dispensers
  so a later lake removal never leaves a dangling link. Calling `SetLakeLevel` again maintains the target
  directly on the lake without re-enabling those dispensers. A newly registered source can establish another target.
- Both return a `WaterLakeChange`. On success, `Lake` contains the updated target. On refusal,
  inspect `Reason`. Retry `WaterBusy`, `WorldNotReady` or `FrameBudget` with a fresh list on a later tick.
  A changed target alone does not establish a physical change in the water.

Both edits check the lake box including a rise, post the normal water editing event, and refuse
touching a base unless `flags` includes `BuildFlags.InBases`. For a player action, pass
`BuildFlags.RespectZones` and the player's `actor` id. Only these two flags apply. Lake edits
create no journal entry or save region. The simulation may save moved water inside an existing
region. Re-evaluate the target when a lake is recreated.

## Block facts, wall searches and controlled breaking

Since 0.2.0-dev.30.6: `Build.BlockAt`, `Build.FindWall` and `Build.BreakBox` expose loaded cell facts, typed
shipped-world provenance, cell-stepped wall hits and guarded, selective breaking. See [the block API](build-blocks.md)
for capabilities, refusal reasons, damage/drop availability and partial-commit semantics. Since 0.2.0-dev.32.23,
`Drops` works through reflected material yields and owned item pickups, with fractional volume per caller/server
session. `BlockRefusal.DropFailed` preserves verified removals and actual delivered items; do not retry that edit.

## Using it from a mod
Reference `Kiln.Build` (`Private="false" ExcludeAssets="runtime"`). Everything runs on the tick thread (handlers,
`OnLoad`, continuations after `await`).

```csharp
using System.Numerics;
using Kiln;

// cells
var box = Build.BoxAround(new WorldPosition(3024, 903, 1552), 2, 2, 2);       // CellBox, ±2 m
await Build.Load(box);                                                      // stream the tiles in
Voxel[] cells = Build.Read(box);                                            // x fastest, then y, then z
BuildResult r = Build.Write(box, cells.Select(c => c.IsAir ? c : Voxel.Of(155)).ToArray());   // repaint as Rough Stone
// r.CellsChanged, r.Verified (read back equal), r.Kept (in the game's save), r.Refusal (Zone, Base, NotLoaded, ...)

// shapes (async: they load the tiles first)
await Build.Dig(BuildShape.Sphere(pos, 3));
await Build.Add(BuildShape.Box(pos, 2, 0.5, 2), Build.MaterialOf(Items.Lookup("Block_T1_Wood_Rough_CRAFTING")!.Id.Value));
await Build.Flatten(BuildShape.Cylinder(pos, 6, 4), levelY: pos.Y);
await Build.Smooth(BuildShape.Sphere(pos, 4), strength: 0.7f, passes: 2);
await Build.Paint(BuildShape.Sphere(pos, 4), material: 2);
await Build.Replace(BuildShape.Box(pos, 8, 4, 8), from: 1, to: 2);

// props
EntityId chest = Build.PlaceProp("Prop_Decoration_T1_Storage_24", pos, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
if (Build.PropScaleAvailable)                                               // build.prop_scale (since 0.2.0-dev.32.17)
    Build.PlaceProp("Prop_Decoration_T1_Storage_24", pos, options: new BuildOptions { Scale = 2f });   // twice the size
IReadOnlyList<PlacedProp> mine = Build.Props(box);                          // building props (UsedItem) in the box
Build.RemoveProp(chest);

// schematics
Schematic s = await Schematic.CaptureAsync(Build.BoxBetween(cornerA, cornerB), new() { Name = "hut" });
s.Save(Path.Combine(Context.DataDirectory, "hut.kschem"));
PasteResult p = await Schematic.Load(file).Paste(target, new PasteOptions { Rotation = 1 });   // 90° about +Y
await Build.Undo();                                                         // this mod's newest edit

// once per world (recorded in WorldData: a restart or reload does not place it again)
PlaceOnceResult once = await Build.PlaceOnce("my-outpost", s, new WorldPosition(3024, 902.6, 1552));
```

### `Build` (static)
| Member | Notes |
|---|---|
| `Available`, `Status` | `BuildStatus`: read/write/props/persist, counters, kept chunks, `Detail` (why something is off) |
| `Grid` | `VoxelGrid` (cell size, origin, size, tile size, level) |
| `CellOf(pos)`, `CornerOf(cell)`, `CenterOf(cell)`, `BoxBetween(a, b)`, `BoxAround(c, hx, hy, hz)` | world metres ↔ cells |
| `IsLoaded(box)` (asks for missing tiles), `await Load(box, timeout)` | streaming; false after the timeout (default 20 s). Since 0.2.0-dev.32.18 a timeout longer than the clock's dates reach (`TimeSpan.MaxValue`; it threw `ArgumentOutOfRangeException` before) and `Timeout.InfiniteTimeSpan` (it had already run out before) wait without an end, as in .NET's own waits; any other negative timeout has already run out |
| `Read(box)` / `TryRead` / `await ReadAsync` / `ReadCell(cell)` | |
| `Write(box, cells, options, mask)` / `await WriteAsync` | exact cells; mask: false = keep the world's cell |
| `WriteIfUnchanged(box, cells, expected, options, mask)` | compare-and-write (since dev.28): writes only if the cells it sets still hold `expected` when it commits, else `BuildRefusal.Changed` and nothing is written ([below](#compare-and-write-since-dev28)) |
| `await Dig / Add / Flatten / Smooth / Paint / Replace(shape, …)`, `ShapeBox(op, shape)` | `BuildShape.Box/Sphere/Cylinder` in metres; a one-cell smooth edge like the game's brushes |
| `PlaceProp(template|guid, pos, rotation, itemId)`, `RemoveProp(e)`, `Prop(e)`, `Props(min, max | box, filter)` | `PropFilter.Placed` (default: placed building props with `UsedItem`, excluding living animals/pets/NPCs, projectiles, bait, pickups and `DoNotSave`/`LifeTime` entities), `Saved`, `Static` (also exclude pickups and `LifeTime` entities), `All`. Living entities, active projectiles, animal bait and player attachments are never returned by `Props` or accepted by `PlaceProp`/`RemoveProp`; legitimate props — including props placed by a player in the current session and animal feeders (`TemplateFamily.Container`) — stay included. A template is a game template, a clone (kiln.gamedata), or the item that places one. `BuildOptions.Scale` places it at a size ([below](#prop-scale-since-020-dev3217)); `BuildOptions.Loot` says what a container gives, `LootOf(e)` reads it ([below](#a-containers-loot-since-10)) |
| `PropScaleAvailable` | whether props can be placed at a scale (`build.prop_scale`, since 0.2.0-dev.32.17) |
| `PropBounds(e)`, `PropColliderBounds(e)`, `PropsOverlapping(min, max, extent, filter)` | world model or authored collider boxes across loaded parts, matching by overlapping bounds rather than origin ([below](#find-props-by-their-bounds), [prop geometry](prop-geometry-and-attachments.md)) |
| `TryRemoveProp(e, options)` | `RemoveProp` with the reason when it does not remove: a `PropRemoveResult` (`Ok`, `Refusal`, `Reason`, `Prop`, `FilledSlots`, `DisplayName`); since 0.2.0-dev.32.18 ([below](#keeping-items-since-020-dev3218)) |
| `Bases` | `PlayerBase` (altar, build-zone centre and half size). Requires a local server world (dedicated server or hosted world); throws `InvalidOperationException` on a joined client or in the main menu (a mod that players have too: `if (Mods.Side != ModSide.Server && !Game.IsHost) return;` first, [why both](../client.md#managed-kilnclient-assembly-managedserviceskilnclient)) |
| `BaseLimits` | `BaseLimits`: the Flame Altar count and build-zone sizes, the game's own and this start's, and the base rules in them (since 0.2.0-dev.31, [below](#base-rules-and-base-limits-since-020-dev31)) |
| `MaterialOf(itemId)`, `TemplateOf(itemId)` | the voxel material a block item places; the template a prop item places |
| `Keep(box)`, `Release(box)`, `ReleaseWith(box, options)` | Kiln's save regions; the options form (since 1.0) can ask protected zones first |
| `KeptChunks()` | since 0.2.0-dev.33.2: a read-only snapshot of the 16 m chunks Kiln keeps in its save regions (`KeptChunk`: `X`, `Y`, `Z`, `Bounds`, `SavedByBase`), tick thread ([below](#the-kept-chunks-since-020-dev332)) |
| `PlanSite(schematic, target, options)`, `ApplySite(plan)` | [Selective clearance, bounded supports and one reversible placement](#plan-a-schematic-site) |
| `History(owner)`, `JournalOwner(options)`, `await Undo(owner)`, `await UndoEntry(id)`, `CheckUndo(id, options)` | the session journal; since 1.0 `UndoWith`, `UndoEntryWith` and `RedoWith` take `BuildHistoryOptions` ([below](#asking-zones-and-bases-before-an-undo-since-10)) |
| `await PlaceOnce(key, schematic, at, options)`, `PlaceOnce(key, Func<Task<bool>>)`, `WasPlaced`, `PlacedOnce`, `ForgetPlaced` | per mod, per world |
| `StructuresAvailable`, `Structures`, `await PlaceStructure(id, options)`, `await RaiseStructureEvent(name, options)`, `ForgetStructure(id)` | data-pack structures (since 0.2.0-dev.32.16, [below](#structures-in-data-packs-since-020-dev3216)) |

### The kept chunks (since 0.2.0-dev.33.2)
`Build.Status.KeptChunks` says how many 16 m chunks are in Kiln's save regions; `Build.KeptChunks()` says which. It is a
read-only copy of Kiln's own store (the one `Keep`, `Release` and Kiln's own edits write, `kiln/data/kiln.build/regions/<world
GUID>.json`), in ascending `(X, Y, Z)` order. Nothing is kept or released by asking, and changing the copy (it is read-only) or
the store afterwards changes the other not at all.

```csharp
// tick thread, server side: where do my kept edits sit, and how many of them does a base save already?
IReadOnlyList<KeptChunk> kept = Build.KeptChunks();
int extra = kept.Count(c => c.SavedByBase == false);          // chunks only one of Kiln's boxes saves: they add Flame Altars
foreach (KeptChunk c in kept.Where(c => c.SavedByBase != true))
    Log.Info($"chunk {c.X},{c.Y},{c.Z}: cells {c.Bounds}");   // Bounds is a CellBox: 32 cells a side from 32 * the coordinates
```

- **Per chunk:** its coordinates (`X`, `Y`, `Z`; a chunk's cells are `32 * coordinate` to `32 * coordinate + 31`, 16 m at the 0.5 m
  cell size), `Bounds` as a `CellBox`, and `SavedByBase`: `true` when the game's own region list saves the chunk whole (a
  base's zone covers it, so Kiln adds no box and no Flame Altar for it), `false` when only one of Kiln's boxes saves it, `null`
  when no world save has read that list since the world loaded. The base facts are those of the last save, the same test that
  plans Kiln's boxes; a base that moved, shrank or went changes them at the next save. The count of boxes is not the count of
  chunks: neighbouring chunks share a box (see "Kiln's boxes" above).
- **What Kiln does not store:** an owner (which mod or player edited a chunk) and a "temporary" mark. A `Transient` edit keeps no
  chunk at all, so every chunk in the list is a kept one. A mod that needs the editor per chunk keeps its own record.
- **Errors:** `InvalidOperationException` off the tick thread; `BuildException` (code 3) when Kiln's save regions are not
  hooked on this build or no server world runs (`Build.Status.Persist`); `KilnUnavailableException` naming `kiln.build` when the
  build is older than 0.2.0-dev.33.2. A world's first call after a start reads the world's file; another world has its own list.
- Native: `KilnBuildApi.kept_chunks` (appended at offset 240; check `header.size`), `KilnBuildKeptChunk`, `KILN_BUILD_KEPT_*`. Host
  tests: `native/services/build/tests/regions_test.cpp` (the store's list), `managed/tests/Kiln.Terrain.Tests/BuildKeptChunksTests.cs`.

`BuildOptions`: `Flags` (`RespectZones`, `InBases`, `AllowAltars`, `Unloaded`, `DryRun`, `Transient`, `GameSave`), `Actor`,
`Journal` (default true), `LoadTimeout`, `Label`, `Transaction` (since 0.2.0-dev.32.16), `Scale` (props only, null by default: the template's own
scale; since 0.2.0-dev.32.17), `KeepFilledContainers` (props only, default false: never destroy items with a prop; since
0.2.0-dev.32.18, [below](#keeping-items-since-020-dev3218)).

### Keeping items (since 0.2.0-dev.32.18)
Removing a prop destroys what its inventory holds: a chest's items, a station's input, fuel and output, a world loot
chest's loot. A journaled removal keeps them for undo (see [Journal and undo](#journal-and-undo)), but a removal that is
never undone loses them. `BuildOptions.KeepFilledContainers = true` makes a removal leave such a prop where it is:
- `RemoveProp` answers false and `TryRemoveProp` answers `Refusal = PropRemoveRefusal.HoldsItems`, with `FilledSlots`
  (how many slots held items) and a `Reason` in words. Nothing is removed or journaled, and no `BuildEditEvent` is
  posted (the `BuildEditingEvent` was, as for any refused edit).
- **It fails closed.** A prop whose inventory cannot be read is kept too, as `PropRemoveRefusal.ItemsUnreadable`: the
  capability `kiln.items` is off, or the game has not set the inventory up yet (a prop placed this tick; try again on a
  later tick). A prop with no inventory, or an empty one, is removed as usual. If the read fails, both the template
  and the live entity must be known to have no inventory for removal to proceed. This protects storage a mod added to
  an ordinary cabinet. An inventory the game has not set up yet always stays (`ItemsUnreadable`), even
  though the journal records nothing for one: the switch exists to never destroy items.
- **No race.** The check reads the inventory on the tick right before the game destroys the prop, after the
  `BuildEditingEvent` handlers, so nothing can fill it in between. A mod that reads `Items.Read(e).UsedSlots` first and
  removes later cannot promise that once other code runs in between, and has no way in at all inside a paste.
- **Pastes.** `PasteOptions.KeepFilledContainers` does the same for `ClearProps`: a building prop in the box that holds
  items (or cannot be read) stays, the rest of the paste goes ahead, and `PasteResult.PropsKept` counts them (they do not
  make the paste fail).
- Undo, redo and a job's rollback do not read the switch: they put back or take away only what their entry recorded.

`TryRemoveProp` answers every removal with a defined result, the switch or not: `PropRemoveRefusal.None` (removed),
`NotFound` (no entity has the id: gone already), `Canceled` (a `BuildEditingEvent` handler canceled it), `HoldsItems`,
`ItemsUnreadable`, `Zone` (since 1.0: `RespectZones` is set and a zone denies the actor breaking there, or the zones
cannot be checked; `PropRemoveResult.Zone` is its id, `uint.MaxValue` when unchecked). `RemoveProp(e, o)` is
`TryRemoveProp(e, o).Ok`. What `RemoveProp` throws, it throws too: a living
creature, pet, farm animal, villager, projectile or animal bait id (`ArgumentException`: kiln.build never removes those), a
transaction the options cannot join, and kiln.build's own refusals (`BuildException`). Not yet tried in a running game.

### Find props by their bounds

To copy a landmark that reaches into a selection, call `Build.PropsOverlapping` once on the server tick. The
prop's origin can be outside the selection. Touching a face counts. For example, given two world positions
`min` and `max`, collect placed props whose authored collider boxes reach the selection on a host or dedicated server.

```csharp
var found = Build.PropsOverlapping(min, max, PropExtent.Collider);
if (!found.Complete) throw new InvalidOperationException(found.Reason);
foreach (var hit in found.Matches)
    Console.WriteLine($"{hit.Prop.Entity} reaches the selection with {hit.Collider!.DisplayName}");
```

`Build.PropColliderBounds(entity)` measures one prop and its loaded children. A true `ColliderKnown` with a null
`Collider` means there were no shapes. A false value means the extent is unknown. For model bounds and
`HasVisibleModel`, call `Build.PropBounds(entity)` or omit the extent in the overlap call on a host. A dedicated
server has no model data. Each query measures only the requested extent, and even a complete result covers only
loaded props. The boxes enclose empty space too. See [prop geometry](prop-geometry-and-attachments.md) for coverage,
cost and the difference between an authored shape and live physics.

### Prop scale (since 0.2.0-dev.32.17)
`BuildOptions.Scale` places a prop at an absolute scale: one factor for all three axes, the value `PlacedProp.Scale`
reads back, so a copy or an undo passes what it read. **Null (the default) leaves the template's own scale untouched**;
some templates have their own (1.4, say), so `1f` is not "the template's size", it is scale 1. A value must be finite
and above 0, else `ArgumentOutOfRangeException` and nothing is placed. Kiln sets no upper limit: what a huge scale does
(a collision the size of a base, a prop the game draws badly) is the calling mod's to judge. A value needs
`Build.PropScaleAvailable` (row `build.prop_scale`, else `KilnUnavailableException` naming it). Null needs neither.
- **Why one factor.** The game builds a prop's collision once, when the prop is made, from one factor of its scale, and
  its own sizing sets all three axes from one number. Kiln sets both (the transform and, when the prop has one, its
  `ScaleComponent`), so the prop is drawn at the scale you asked for, and should collide at it (not yet confirmed in a
  running game). `PlacedProp.Scale` reads it back.
- **Undo and redo.** Undoing a removal, or redoing an undone placement, puts a prop back at the scale it had when it
  was removed, read from the game then, with `Complete = true`: one Kiln gave it (`BuildOptions.Scale`,
  `World.SetTransformScale`, or a kept scale set again after a restart) and, since 0.2.0-dev.32.18, also one the game
  gave it, such as a scattered prop's random size (0.2.0-dev.32.17 put those back at their template's own). A prop at
  its template's own scale (game data: the template's `ScaleComponent`, else 1) comes back untouched: that needs no
  `build.prop_scale` and keeps nothing beside the save. Any other scale is put back as `BuildOptions.Scale` puts it,
  kept beside the save as below. Only a scale a placement cannot set is lost, and named in `Reason`: one that is not
  uniform (`World.SetTransformScale` can set one), or one other than the template's own while `build.prop_scale` is off.
  When the template's own cannot be read (`kiln.gamedata` off), the scale is put back as it was, which needs
  `build.prop_scale`.
- **After a restart.** The game's save keeps no scale: a scaled prop loads at its template's own. Kiln keeps every explicit
  placement scale, including `1f` when the template's own is different: the template's original scale was not observed at
  placement, so Kiln does not assume it was 1 or discard the record when a later write returns to 1. This fixes the scale-of-1
  restart issue listed in 0.2.0-dev.32.17. The value is kept beside the save for the mod that placed it
  (with no mod context, as Kiln's own `/build`, for this session only), as `World.SetTransformScale` does ([world.md](world.md#transform-scale):
  same record, same matching by template and position, same limits), and sets it again once the world has loaded,
  while that mod is loaded and lists `CurrentTransform` under `"writes"` in its kiln.mod.json (add it by hand: Kiln.Sdk
  adds it only for `World.SetTransformScale` calls). **After a restart the prop is drawn at its scale, but it collides
  at its template's size**: the game made its collision when it loaded the prop, before Kiln could set the scale. Remove
  and place it again to make its collision match.
- **No move in place.** Kiln has no call that moves, turns or resizes a placed prop in place: the game makes a prop's
  collision once, and nothing moves it later ([RE notes](../../re/build.md) §15). Moving a prop is `RemoveProp` +
  `PlaceProp` (a new entity, without the old one's Kiln state).
- Not yet seen in a running game with a player: how a joined client draws and collides with a scaled prop.

### A container's loot (since 1.0)
A loot chest you place (`PlaceProp`, or a schematic paste) has no place of its own in the world's loot tables, as a
chest of the world has. `BuildOptions.Loot` (and `PasteOptions.Loot`) says what a container prop gives:

| `PropLoot` | What the container gives |
|---|---|
| `Template` (default) | The template's own, untouched. A placed loot chest may give nothing, or only the template's fixed stacks. |
| `None` | Nothing, ever: its random loot counts as rolled and its fixed stacks as handed out. |
| `Fresh` | New random loot at the first open, from `BuildOptions.LootNode`. 0 = the node a creature spawned there would get: that of the nearest loaded spawner, within 256 m. |

```csharp
// A pasted chest stays empty unless the server owner turns fresh loot on.
if (!Capabilities.Is("kiln.build")) return;
var loot = freshLoot ? PropLoot.Fresh : PropLoot.None;
var chest = Build.PlaceProp("LootChest_Random_wood", at, options: new BuildOptions { Loot = loot });
if (freshLoot && Build.LootOf(chest) is { Node: 0 })
    Warn("no loot area near: this chest may give nothing");
```

- A prop that holds no loot container is placed as usual, whatever the value.
- `LootNode` with any other value than `Fresh` is an `ArgumentException`. On a game build whose layout Kiln does not
  have, anything but `Template` is a `BuildException` and nothing is placed; a paste counts its props in `PropsFailed`.
- A transaction's or job's `Options` carry the choice it was opened with; a paste that joins it takes its own
  `PasteOptions.Loot`. A [schematic site](#plan-a-schematic-site) and a structure of a data pack place their containers
  as `Template`.
- `Build.LootOf(entity)` reads it back, for chests of the world too: the node, and whether the loot has rolled.
- A `Fresh` chest is like one of the world: it can roll again when the game renews its node's loot. `None` never does. To
  choose the items yourself, use a [loot chest policy](loot-chests.md).
- **Undo and redo** put a removed container back in the state it was in. One that has rolled comes back with the items it
  still held and gives nothing more, also when the game would have renewed it; one nobody has opened yet still rolls, from
  the same node. Where the game build takes no choice it comes back as its template's own, and `Reason` says so.
- Kiln writes the choice before the game has looked at the new chest. The game skips a container whose rolled mark
  matches its node's loot version, and node 0 never changes ([RE notes](../../re/content.md)).
- Server side only: clients of any Kiln version see what the server's chest holds.
- Not yet seen in a running game: that the game's save keeps the choice over a restart, what the "Loot" prompt does on
  an emptied chest, and a `Fresh` chest rolling.

### Journal and undo
Kiln.Build records the cells before and after an edit and the props placed and removed. Use `Build.JournalOwner(options)`
to get the owner, the calling mod or the actor named in the options. Since 0.2.0-dev.33.38, a player who rejoins the same
world run keeps their own undo and redo history even in a different slot. Kiln uses the game account or, when only the
log is available, the Steam ID. Without either ID, history belongs to the current login. An older `player:<entity>`
filter selects the current occupant when you ask. Keep the value from `Build.JournalOwner` to follow the same person.
`Undo` writes the
old cells back **only where the world still holds what Kiln wrote** (a later change by a player or another edit wins;
`UndoResult.CellsKept` counts those), removes the props it placed and puts removed ones back. Since 0.2.0-dev.32.16
`CellsKept` counts only cells the edit actually changed: a cell the edit left as it was, changed later by someone else,
is no longer counted, so `Complete` can now be true where earlier builds reported false. `UndoResult.Reason` says in
words why `Complete` is false (empty when complete). A paste is one entry.

**What an entry covers (since 1.0).** `JournalInfo.Boxes` is a list of boxes that together cover everything the entry
changes (cells, water and the cell of each prop) and little else: a move shows both places, not the ground between them.
Nearby parts are joined and there are at most 64 boxes, so a widely scattered entry's boxes cover some ground between its
parts. `JournalInfo.Box` is the box round all of them and may cover ground the entry never touched. An entry with no
place in the world (another service's state alone) has `Box` null and an empty list. The redo entry an undo leaves covers
what the undo wrote. To ask whether a reversal would be refused, use `CheckUndo` ([below](#asking-zones-and-bases-before-an-undo-since-10)),
which asks about the exact parts.

**Undo and redo are paced (since 0.2.0-dev.32.18).** `Undo`, `UndoEntry` and `Redo` go at the job pace: at most
`BuildJobSettings.CellsPerTick` cells a tick, in whole engine blocks (as [jobs](#sliced-jobs-since-020-dev3216) do), so
a large entry no longer stalls the server tick in which it is undone. An entry that fits in one tick's cells still
finishes in the call, as before; a larger one finishes over the next ticks, and the returned task completes then (its
`BuildEditEvent` is posted once, after the last step; since 1.0 also when it stops partway, see [Events](#events)). Each undo or redo has this pace of its own, beside the jobs'
shared budget, and the tick-rate pause of jobs does not pause it. Water steps keep their own pace (128 water steps a
tick), as before.

**An undo goes at the pace its edit had (since 1.0; a change).** The entry of a job with its own pace (`CellsPerTick`,
`MillisecondsPerTick`) keeps it, and its undo, the redo of that and so on go at it: a job that wrote a large box in
seconds is undone in about as long, where it took the server's pace before. Every other entry goes at the server's pace,
as before. An entry holds at most one job's pace (a job has its own transaction and takes no other), so a tick of an undo
never does more than a tick of its edit's job could. `BuildHistoryOptions.CellsPerTick` and `MillisecondsPerTick`
replace the pace for one call, with the meaning and the checks they have in `BuildOptions`.

- **One at a time, in call order.** Undos and redos of every owner queue in call order and never interleave, so two
  reversals of overlapping entries go one after the other. The entry is chosen when the call's turn comes, not when it
  is made: two `Undo(owner)` calls in a row take that owner's two newest entries, the newest first. A queued call whose
  entry is gone by its turn returns null. Before, a second undo/redo for the same owner while one ran refused with
  `InvalidOperationException`; it now waits its turn.
- **Edits between steps.** A cell changed after the undo began, before the undo reached it, is kept like any cell
  changed since the edit (`CellsKept`); a cell the undo already restored is not written again, and if another edit
  changes it after that, a redo of that undo leaves it as that edit left it (also where the entry's writes overlapped). An edit by the same
  owner during a paced undo clears its redo stack as any edit does, so that undo leaves no redo record.
- **Tiles.** Each step reloads the tiles it needs; a tile that streams out between steps is waited for up to the call's
  timeout (default 20 s) before the call fails with "a voxel tile unloaded during reversal".
- **Unload and stop.** A mod's undo/redo that is under way still finishes after the mod unloads (it runs no mod code).
  Since 1.0 one that has not started by then answers null and changes nothing; only one the mod asked for in its
  `OnUnload` still runs, on the entries there were at that moment, and finishes, its water too (before, it stopped at the
  first tick its water needed). One under way that is waiting on water through that mod's scheduler, or for the items of a
  container it put back (it is in `RedoHistory` by then, and the gives go on), gives its turn to the next call. A server
  stop fails every queued or unfinished one ("the server world ended"), so none runs in a later session.

#### Asking zones and bases before an undo (since 1.0)
`Undo`, `UndoEntry` and `Redo` write wherever their entry did, inside bases and protected zones too. `UndoWith`,
`UndoEntryWith` and `RedoWith` take a `BuildHistoryOptions` to have them ask first, for example `UndoWith(owner, timeout,
new BuildHistoryOptions { Actor = player, RespectZones = true })`. `Undo`, `UndoEntry` and `Redo` are as they were (the
new forms have names of their own, so `var undo = Build.Undo;` still compiles).

- `RespectZones` asks for `Actor` what the forward edit would: building and terraforming where cells or water are
  written, building where a removed prop is put back, and breaking where a placed prop is taken away. Boxes are 1 cm
  smaller on every face, as everywhere. No actor is never refused by a zone; `Gameplay.Unowned` asks as nobody's.
- `BasePermission` (`Func<PlayerBase, bool>`, the meaning of `WaterOptions.BasePermission`) is asked for every base a
  part touches: false refuses with `BuildRefusal.Base`, and unreadable bases refuse too. Without it a reversal writes
  inside bases, as before. It is the mod's code: an exception from it ends the call like any failure, and it is dropped
  when the mod unloads; no write that needs it is made after that. A cell, prop or water it changes itself while it is
  asked counts as changed since, and is left alone.
- **All of it before the first write.** One refused part refuses the whole reversal: nothing is written and the entry
  stays in history. Many parts are asked as a few joined boxes, and a part on its own only where a joined box is
  refused, so a refusal never comes from ground the entry does not touch. Cells ask where they would change, water one
  column more on each side of its own.
- **And again before each write.** A reversal over several ticks asks each slice right before writing it. If a zone or
  base has appeared, it stops there: the entry keeps what is left, the next undo of it goes on, and one redo then brings
  back both parts.
- **The answer is the result**, not an exception: `UndoResult.Refusal` (`Zone`, `Base` or `Canceled`), `Zone` (the zone,
  or the base's altar; `uint.MaxValue` when it could not be checked), `RefusedAt` (the box of the refused part), with
  `Complete` false, `Reason` in words and the counts so far.
- `CancellationToken` stops a reversal between steps the same way (`BuildRefusal.Canceled`); canceled before its turn,
  nothing is written.
- `Build.CheckUndo(id, options)` gives the same answer without doing anything (`UndoCheckResult`: `Ok`, `Found`, `Redo`,
  `Refusal`, `Zone`, `RefusedAt`, `Reason`), for a menu or a prompt. It does not look for cells changed since.

A reversal that stops for any reason (an exception, out of memory included) keeps the record of what it wrote (since
1.0), so the next run goes on and the result can still be undone.

Since 0.2.0-dev.32.16, **each owner** gets the newest 64 entries and 24 Mi cells, across undo and redo combined.
`Build.ConfigureHistory(new BuildHistoryDepth { Entries = 64, Cells = 24L << 20 }, owner)` changes one owner's limits;
`HistoryDepth(owner)` reads them. Oldest entries of that owner are evicted, never another owner's. `Entries = 0`
disables retention. As before, the cell bound never evicts the owner's newest entry (one big paste stays undoable).
Cells count the retained before/after patch
arrays (overlapping calls can count a cell more than once), not just changed cells. On top of that,
`BuildJobSettings.HistoryCells` (default 96 Mi cells, set with `Build.ConfigureJobs`) bounds the whole server across all
owners: over it, the globally oldest entries go first, but never any owner's newest entry. This history is in memory and
is gone after a restart. The native transient journal on disk is separate.

### Transactions and redo (since 0.2.0-dev.32.16)
`Build.TransactionsAvailable` / capability `build.transactions` say the managed API is present. They do not promise
that the world's underlying read, write or prop feature is currently available; each edit still checks those.
The mod analyzer recognizes `TransactionsAvailable` and `JobsAvailable` as guards for their own capability rows,
not just `kiln.build`.
`Build.BeginTransaction(options)` returns a `BuildTransaction`. Pass its `Options` to each Build call (including shape
calls); for custom options set `Transaction = transaction`, retaining the same actor and `Journal = true`. Pastes
accept `PasteOptions.Transaction` too. Calls without that option stay separate, including calls from editing handlers.
This is explicit grouping, not an ambient scope; nested transactions, another caller/actor and closed handles refuse
before writing. `Commit()` returns the single journal id (0 if empty), and is idempotent. `Dispose()` **commits** a
partial group too; it does not roll back on exceptions ([`Rollback`](#taking-back-an-open-group-since-10) does, when you
ask). On mod unload an open ordinary transaction commits.
Inner call events are unchanged but carry journal id 0 until the group commits. A job-owned transaction
refuses manual `Commit`/`Dispose` while active: the job closes it itself.

`await Build.Undo(owner)` now retains a redo record containing only changes it actually restored.
`RedoHistory(owner)` lists the next redo first; `await Build.Redo(owner)` or `/build redo` reapplies only where the
world still holds the values undo restored. Both use `UndoResult` (`CellsRestored` means cells written by that
reversal). A later change wins in either direction. Overlapping grouped writes compare against the group's final
value, not intermediate values. A new changed edit by that owner clears its redo stack, including unjournaled edits;
other owners do not clear it. Undo/redo calls queue and run one at a time (since 0.2.0-dev.32.18; before, a second
call for the same owner refused with `InvalidOperationException`); see Journal and undo.

Placed props are tracked by entity identity **and** their recorded template/transform/item state: a moved or changed
prop is left alone (a prop whose state could not be read when it was placed goes by identity alone). Restored props get new entity ids, which subsequent undo/redo tracks; a missing old identity is
never replaced by a nearest-position/template guess. Undoing an original placement leaves a container where it is if it
now holds items, or its items cannot be read, and reports the refusal in `Reason` with `Complete = false`. This also
applies when an earlier undo put the container back under a new identity. Props placed then removed within a group
cancel each other.
A removed prop is put back at the scale it had (since 0.2.0-dev.32.18; 0.2.0-dev.32.17: only a scale Kiln gave it, any
other at its template's own; [Prop scale](#prop-scale-since-020-dev3217)). A scale a placement cannot set (not uniform,
or one other than the template's own while `build.prop_scale` is off) is put back at the template's own; the result
then has `Complete = false` and a `Reason` naming the lost scale, rather than dropping the prop or hiding the loss.

**A removed container's items (since 0.2.0-dev.32.18).** Removing a prop that holds items (a chest, a station) destroys
them with it; before 0.2.0-dev.32.18 undo brought the prop back empty. A journaled removal (`RemoveProp`, a paste's
`ClearProps`, an undo or redo that removes a prop) now reads the prop's items right before the game destroys it: every
stack and the slot it was in, and for an item with an item entity (gear, a tool, a can) what a give can make again: its
level, rarity, upgrades, dye, wear, gem slot and water. Undo puts the prop back, waits until the game has set up its
inventory (up to the call's `timeout`, 20 s by default), then gives each stack back into the slot it was in (never
merged into another stack, all of a stack or none of it), as Kiln's own give, not the calling mod's. The undo's task
completes once the gives have run, a tick or two later. Redo removes the container again, with its items, only while it
holds exactly what the undo put back (the same item and count in each slot); items put in or taken out since are a
later change, which wins: the container is left alone and `Reason` says "a container's items changed since and it was
left alone" (or that they could not be checked). The same rule holds for the undo of a redo. What cannot be kept is
named in `Reason` with `Complete = false`, never dropped silently: items that could not be read when the prop was
removed (kiln.items off; the prop comes back, and the reason says its items, if it held any, are not back), a stack the
game would not take back (no room, refused), an inventory not set up in time, a piece of gear whose values could not be
read (it comes back at its level and rarity only), a maximum durability that the recreated gear did not keep (or that
could not be checked), and a gem that sat in a gem slot (it comes back beside its gear, in
the container, not in the slot). Gear comes back as new item entities, but its Kiln.Saves instance data follows it:
removal records the values as JSON, and undo attaches them to the exact new stamped item returned by the give. This
includes session-only keys. Old parked copies are removed after the transfer, without changing the save matcher's
rules. Newer data already on a recreated item is not overwritten; an unsuccessful transfer is named in `Reason` with
`Complete = false`. Other data kept directly on the old entity and the prop's own water (a barrel's) do not follow it.
A prop placed and removed in one entry records neither. Where items cannot be read at all, a prop
with no `InventorySetup` on either the template or the live entity records nothing, so its undo stays
complete and its redo works; any other prop is named as above. The undo is in history (`RedoHistory`) as soon as the
props are back, before the gives end, and the gives run on Kiln's own ticks: a caller that unloads meanwhile does not
stop them, and the container is left alone by redo while what it holds was not read after them. A job's rollback
(`StartJob`) waits for a container's inventory up to the job's `LoadTimeout`.

**State another Kiln service keeps (since 0.2.0-dev.32.17).** An entry can also hold per-entity state that is not cells or
props: today a loot chest's policy ([`LootChests.SetPolicy`/`ClearPolicy`](loot-chests.md#undo-and-redo-since-020-dev3217)).
Undo puts the state from before back only while the entity still has what the edit left (`Reason` says so otherwise), and
redo follows the same rule. State goes back before the entry's props are removed; state on a prop the reversal puts back
follows the prop's new identity. Such an edit with no transaction is an entry of kind `BuildEditKind.State` (15), and every
recorded one posts a `BuildEditEvent` of that kind. Since 0.2.0-dev.32.18 a journaled prop removal (`RemoveProp`, a paste's
`ClearProps`, an undo or redo that removes a prop) also records the state that goes with the prop, read right before the
game destroys it: undo puts it on the prop it brings back, and redo takes it off again before it removes the prop. A loot
chest comes back with its policy ([loot-chests.md](loot-chests.md#undo-and-redo-since-020-dev3217)). If undo or redo
leaves a prop alone because it changed or its items cannot be checked, its state is left alone too: a refused redo
keeps the chest's loot policy, lock and timers.

**A prop that undo or redo put back stands for the old one (since 0.2.0-dev.32.17).** A prop comes back from undo or redo
as a new entity. While history still names the old one, later undos and redos of other entries use the new one: undo of
the entry that placed it removes it (only if it is still the same template at the same place; otherwise `Reason` says it
changed since), and state recorded on the old one goes onto it. Before, undo of the placement left such a prop in the
world.

**A failed setup leaves no entry (since 0.2.0-dev.32.17).** A prop placed in an open transaction and then removed by a
`Build.RemoveProp` that is not recorded in that transaction (`Journal = false`, or no transaction), or by a schematic paste
with `ClearProps` outside it, is dropped from the transaction, with any state change on it. A transaction left with
nothing commits nothing (`Commit()` returns 0). Removing it through the same transaction cancels the placement as before.
History already committed is never changed by this, so an undo never skips a step.

#### Taking back an open group (since 1.0)

A mod that builds something in several writes can take the whole lot back when a part of it cannot be done, also when
it keeps no history (`BuildHistoryDepth.Entries` 0). A write that is refused says so in its result; one that fails throws.

```csharp
if (!Capabilities.Is("kiln.build")) return;
if (!Capabilities.Is("build.transactions")) return;
var group = Build.BeginTransaction(new BuildOptions { Label = "gatehouse" });
try
{
    BuildResult done = Build.Write(walls, wallCells, group.Options);
    if (done.Ok) done = Build.Write(roof, roofCells, group.Options);
    if (done.Ok) { group.Commit(); return; }
    Warn(done.Reason);
}
catch (BuildException e) { Warn(e.Message); }
var taken = await group.Rollback();
if (taken is { Complete: false }) Warn(taken.Reason);
group.Dispose();   // what a refused or canceled rollback left is kept, as one history entry
```

`Rollback` takes back what the group has written so far and closes it. It works as an undo does: cells, props, water and
recorded state, at the job pace, in turn with undos and redos. What someone else changed since is left alone
(`CellsKept`, and `Reason` says so), as it is by an undo. No history entry is made and nothing can be redone, also when
something could not be put back (a removed prop the game refuses, items that do not fit): `Complete` is false and `Reason`
names it, so read them. A write
that failed partway is taken back too, as far as the cells could still be read. The task answers an `UndoResult` with
`Id` 0, and each run posts a `BuildEditEvent` of kind `Undo` with `ReversedId` 0.

Pass `BuildHistoryOptions` to ask protected zones and player bases first, to cancel, or to set the pace. A rollback that
is refused, canceled or fails leaves the group open with what is left: call `Rollback` again to go on, or `Commit` it to
keep the rest as one history entry (an undo of that entry takes back what is left). Once a rollback has begun to write, no
more edits join the group. A `Dispose` or the mod's unload while it runs waits for it; `Commit` refuses until it ends.
A run that ended before it wrote anything leaves the group as it was, open for more edits too. A group whose server world has
ended (a game client that hosts one world after another) is closed and writes nothing: `Rollback` answers not complete.
`CheckUndo` and the history lists are about committed entries only. A group with a water edit still running refuses
until that is awaited, and a job's group is the job's to roll back (`BuildJob.Cancel`).

### Sliced jobs (since 0.2.0-dev.32.16)
`Build.JobsAvailable` / `build.jobs` guard the managed scheduler. `Build.StartJob(box, (position, before) => after,
options)` returns a `BuildJob`. It transforms cells on the tick thread, loading each slice's tiles first.
The callback must only compute a voxel, not change the world.

**Slices are whole engine blocks (since 0.2.0-dev.32.18).** The native writer reads, compares, commits and reads back
whole blocks (8 cells per edge, as the native grid reports it), so a job's slice is a run of whole blocks, rows of
blocks or block layers that grows in z up to `CellsPerTick`. A block is split only when the whole budget is smaller
than one block. Before, a slice was at most one z plane, so each block was committed once per plane and a job did at
most one plane per tick. **The order in which the callback sees cells is unspecified**: each cell of the box is passed
exactly once, but not x fastest across the box (it was before). Do not depend on the order; compute each cell from its
position and its before voxel. Rollback (cancel, failure) goes back in whole blocks too, slice by slice. The compare runs after `BuildEditingEvent` handlers;
a changed expected cell, refusal, unverified write, timeout or kernel exception stops the job and starts rollback.
Each slice writes (and compares) only the cells the callback changed; cells it returns unchanged are not addressed,
so their kept/transient save state stays as it was. A success is one transaction/history entry. `Progress.NotUndoable` / `Result.NotUndoable` (with
`NotUndoableReason`) are set from the start when the box holds more cells than the owner's history keeps (or the owner
keeps none): the job still runs, but its entry stays undoable only while it is that owner's newest edit. Larger than 4 Mi-cell boxes are supported (up to 4096 per axis), without
allocating a whole selection array. Existing synchronous writes and shape calls are not automatically sliced.

Use `job.Options` for explicit additional Build calls (cells, shapes, props, or `PasteOptions.Transaction` with the
same actor) that should belong to the job's single entry. These caller-driven calls remain synchronous; only the
queued transform is automatically budgeted. Cancellation seals those options immediately; further calls refuse.
Cancel rollback includes the additional calls too. Native writes that fail partway through a slice are recorded for
rollback rather than being lost when the native error is thrown.

`job.Progress` is an immutable snapshot for the queued transform (`TotalCells`, `CellsProcessed`, `CellsChanged`, `State`, `Reason`),
`job.Cancel()` requests rollback, and `await job.Completed` returns `BuildJobResult`. Completed does not fault:
`Succeeded`, `Canceled`, `RollbackComplete`, `JournalId`, `Reason` and, since 1.0, `CellsChanged` (how much was written
before it ended) describe the outcome. Cancellation and rollback
are over subsequent ticks, not synchronous. Later changes are left alone during rollback too. Failed/incomplete
rollback retains a history entry for the remaining edit (subject to the configured owner depth). Mod unload cancels
a job and releases its kernel; the service continues rollback without invoking unloaded mod code. A server stop
settles pending handles and drops their queued work, so no old-world writes run in a later hosted session. If the
server stops before rollback finishes, `RollbackComplete` is false; cancel and await while ticks still run when a
complete rollback before shutdown is required. New jobs refuse while stopping or without a server world.

`Build.JobSettings` / `ConfigureJobs(new BuildJobSettings { CellsPerTick = 8192, MinimumTicksPerSecond = 15 })`
configure **one budget per server shared by every mod/job** (except jobs with their own pace, below), including job cancellation rollback. Since
0.2.0-dev.32.18 `Undo`/`Redo` are sliced too, at most `CellsPerTick` cells a tick each, one at a time (Journal and undo);
other synchronous writes are not. An undo or redo that puts back a container waits a few ticks more for its items
(since 0.2.0-dev.32.18). Waiting jobs do not consume cells;
round-robin scheduling prevents one large job from permanently starving another. **A job uses all of the budget left to it
(since 0.2.0-dev.32.18):** when a slice is smaller than that budget, more slices of whole blocks follow in the same tick,
and its rollback does the same. Before, a job did one slice a tick of at most one z plane, so a box whose plane is smaller
than the budget ran far below it (a 16 x 16 column did 256 cells a tick of an 8192 budget). A leftover smaller than the next whole block waits for the next
tick or goes to the next job, and a job that such a leftover could not serve goes first in the next tick, with the whole
budget, so a job that always leaves a small leftover cannot starve the others. A rollback puts its water back at an undo's pace
since 1.0: 128 water steps a tick, shared by every job that is rolling back, and inside the job's own `MillisecondsPerTick`
if it has one (each gets at least one step a tick; before, one step was all, so the rollback of a drained pool of 5,000
cells took over four minutes at 20 ticks a second and now takes about two seconds). Water steps take no cells of the budget. The budget keeps its bounds (1 to 4 Mi cells). Writes and rollback pause below the
configured observed tick rate (`TickInfo.WallDeltaMs`); zero disables that pause. The threshold and budget are
mechanisms chosen by the caller/server, not player permissions or Shaper limits. Streaming waits use the edit's
`LoadTimeout`, starting with the first missing-tile request for each slice, not time spent queued. A tick-rate pause
resets the active tile-wait window rather than expiring the edit while paused. The clock compares elapsed time, so
large nonnegative TimeSpan values do not overflow a DateTime deadline. A zero timeout is an immediate refusal when
tiles are absent. `Timeout.InfiniteTimeSpan` waits for the tiles without an end (since 0.2.0-dev.32.18; before,
`StartJob` refused it); any other negative timeout is refused (`ArgumentException`).

**A job's own pace (since 0.2.0-dev.32.18).** `BuildOptions.CellsPerTick` (`int?`) and `BuildOptions.MillisecondsPerTick`
(`double?`) give one job its own pace instead of a share of the server budget. A job with either runs its pace in full
every tick, rollback included. It takes nothing from the shared budget, and no other job, of this mod or another,
changes pace because of it. Jobs without them share the server budget exactly as before. The mod picks the pace and
Kiln sets no upper limit: `CellsPerTick` is any count from 1 (`int.MaxValue` included) and `MillisecondsPerTick` any
finite time above 0; other values throw `ArgumentOutOfRangeException`. One slice is still one native write of at most
4,194,304 cells (the native call's own bound), so a bigger pace runs several slices a tick. Time is checked between
slices, so a tick's last slice can go over it. To keep that overrun small, a time-paced job's slices are at most the
server's `CellsPerTick` cells each (or one engine block, if that is more). That cap only sets how often the clock is checked: the job keeps taking slices
until its time is used, so with no `CellsPerTick` time is the only bound on what it does in a tick. With both set, it
stops at whichever comes first. The tick-rate pause (`MinimumTicksPerSecond`) still pauses own-paced jobs. Since 1.0
undo and redo of the job's entry go at this pace too (before, at the server's), in the one server-wide queue. They never
pause; while the tick rate is below that minimum, a reversal with a pace of its own (the entry's or the call's) does one
slice a tick of at most the server's `CellsPerTick`, and has its own pace again once the rate is back. Other calls ignore
both options.

```csharp
// a big paste at 1 Mi cells or 3 ms a tick, whichever ends first, beside everyone else's jobs
var job = Build.StartJob(box, Paste, new BuildOptions { Actor = player, CellsPerTick = 1 << 20, MillisecondsPerTick = 3 });
```

**Holding a job open (since 0.2.0-dev.32.18).** `job.Hold()` returns an `IDisposable`. While any hold is undisposed,
the job does not complete after its cells are written: `Progress` reads `Waiting` with the number of holds in its Reason,
and calls you make with `job.Options` on later ticks still join the job's single history entry. A typical use is
removing many props in paced batches, one batch per tick, all in the same undo step as the cells. The job commits that
entry on the tick after the last hold is disposed. Dispose is idempotent and may run on any thread. A hold changes
nothing else: the cells go at the job's pace, and `Cancel` (or the job's mod unloading) still rolls back the cells and
every joined call, holds or not. `Hold` throws `InvalidOperationException` once the job has completed or its cancel or
rollback has begun. A hold that is never disposed keeps the job open only until one of these ends it: `Cancel`; the
job's own mod unloading (which cancels the job, as for any job); the holding mod unloading, when another mod took the
hold (which releases the hold); or the server stopping (which ends every job unfinished, as above).

Kiln gives a hold rather than letting `StartJob` take a caller's open `BuildTransaction` (which it still refuses). A hold
keeps every guarantee the job already makes: the job alone commits its entry, and a cancel or rollback reverts
everything that joined it. A caller-owned transaction would need new answers to several questions: who commits, whether
a rollback also reverts the caller's earlier edits, what a `Commit` during a running job does, and what happens when two
jobs share one transaction and one is canceled.

Focused offline coverage: `managed/tests/Kiln.Terrain.Tests/BuildHistoryTests.cs`, `BuildJobsTests.cs`, `BuildJobGroupingTests.cs`
and `BuildJobPaceTests.cs` (own pace beside the shared budget, no upper bound, time pace, pause, paced rollback, holds),
using a fake kiln.build table. First-tick rows are tested by `managed/tests/Kiln.Contract.Tests/BuildStartupTests.cs`. Missing native table bindings
are retried, so first-tick capability reporting cannot freeze Build off before a late publisher binds it.
No real-client visual/replication test or dedicated-server job timing measurement has been run for
this addition.

### Prepared block writes (since 0.2.0-dev.32.18)
For big edits a mod computes off the tick (a paste, a generated shape): prepare the cells on a worker, then let the game's
writer touch only the blocks they fall in, each once. `Build.PatchesAvailable` / `build.patches` guard it.

- `Build.Snapshot(box)` reads a box on the tick into an immutable `BuildSnapshot` that any thread may read (`Box`, `Grid`,
  `Cells`, `At(cell)`, `CopyTo(span)`, `Expected(subBox)`). `Build.ReadInto(box, span)` reads into the caller's buffer and
  allocates nothing (false when a tile is not loaded; it is asked for).
- `new BuildPatchSet(Build.Grid)` collects cells on any thread (each `Add` takes the set's lock): `Add(cell, after,
  expected?)` or `Add(box, after, expected, mask)`. It bins them into the engine's commit blocks (`VoxelGrid.BlockEdge`,
  8 cells, from the native grid). A cell with an expected value is a compare-and-write: it is written only while the
  world still holds that value when its block commits. A mismatched cell is left alone and counted in `CellsKept`
  if it also differs from the requested value. Adding a cell again replaces it; a cell whose expected value equals its new value is dropped.
  `Blocks`, `Cells`, `Bounds`, `Progress` and `DisplayName` read on any thread. The first apply seals the set.
- `Build.ApplyPatches(set, maxBlocks, options)` (tick) applies the next blocks, at most `maxBlocks`, in **one native call**
  (`write_blocks`): per block read, set, commit once when a cell changed, read back. Call it again until
  `BuildPatchProgress.Done`. `maxBlocks` is the mod's pace; Kiln puts no ceiling on it. Each call is one edit: one
  `BuildEditingEvent`/`BuildEditEvent` (kind `Write`) over the box of its blocks' cells and one history entry. Pass a
  transaction's `Options` to join it, so the whole set undoes as one. Bases and zones are checked on every block's changed
  cells before anything commits: a refusal (`Refusal`, `Reason`) writes nothing of the call and the set stays where it
  was. The call stops at the first block that needs tiles (`Waiting`) and applies the blocks before it. A missing
  first block detected before editing posts no events. The caller retries on a later tick. `Unloaded` bypasses
  streaming for blocks without expected cells. `Transient` and `GameSave` follow `Write`'s save rules.
  A writer fault throws `BuildException` after journaling the finished blocks and any changes that could be read
  from the faulted block. Edit callbacks can prepare or apply other sets. Reapplying the active set throws.
- `Build.StartPatchJob(set, options)` queues a `BuildJob` (same options rules as `StartJob`, so
  `LoadTimeout = Timeout.InfiniteTimeSpan` waits for tiles without an end) that walks only the set's
  blocks on the shared job budget or its own pace (`CellsPerTick`, `MillisecondsPerTick`), whole blocks a slice (one
  block when the budget is below one). `BuildJob.Hold` keeps its edit open for later calls. One history entry on
  success, rollback on cancel/refusal/fault. `Progress.TotalCells` is the set's cells. `NotUndoable` counts the blocks
  the job records, not its bounds. A set goes to calls or to one job, not both.

```csharp
var grid = Build.Grid!;
var snap = Build.Snapshot(box);                       // tick
var set = await Task.Run(() =>                        // worker
{
    var s = new BuildPatchSet(grid);
    s.Add(box, Compute(snap), snap.Expected(box));    // only cells nobody changed since the snapshot
    return s;
});
var tx = Build.BeginTransaction(new BuildOptions { Label = "paste" });
BuildPatchProgress p;
do { p = Build.ApplyPatches(set, 64, tx.Options); await NextTick(); } while (!p.Done && !p.Refused);
tx.Commit();                                          // one undo entry for the whole set
```

| Capability | Kind | Says |
|---|---|---|
| `build.patches` | managed (Kiln.Build), static, first use | kiln.build has `write_blocks` (table of 240 bytes, 0.2.0-dev.32.18); otherwise kiln.build's reason, or `ServiceOlder` for an older kiln.build. `Build.PatchesAvailable` also reads `build.read` and `build.write` when asked (they can be decided after the first service tick) |

Host tests: `managed/tests/Kiln.Terrain.Tests/BuildPatchTests.cs` (a fake `write_blocks` in `FakeBuildTable.cs`: binning,
worker fills, pacing, compare-and-write keeps, transactions, refusals, tile waits, writer faults, jobs, cancel and refusal
rollback, the capability row, `ReadInto` allocating nothing, snapshots on a worker, and the journal's block-patch compose
index against the old full scan). Native: `native/services/build/tests/block_writer_win_test.cpp` (`vox_write_blocks`),
`regions_test.cpp`, `block_policy_test.cpp`. Not yet measured in the game: a 1M-cell paste by `ApplyPatches` against
`StartJob` (milliseconds a tick, ticks to finish), and real-client replication of the blocks.

### Events
| Event | When | Thread | Cancel | Fields |
|---|---|---|---|---|
| `BuildEditingEvent` : cancelable | before a Kiln edit changes anything (cells, shapes, pastes, props) | tick, inside the call | the edit is skipped; the call returns `BuildRefusal.Canceled` (props: `EntityId.None`) | `Kind`, `Box`, `Actor`, `Origin` (mod id), `Label`; read-only |
| `BuildEditEvent` | after a Kiln edit (also when the world refused it: zone, base, not loaded; and when `WriteIfUnchanged` found the cells changed) | tick, inside the call | no | `Kind`, `Box`, `Actor`, `Origin`, `Label`, `Result`, `PropsPlaced`, `PropsRemoved`, `JournalId`, `ReversedId`, `Changed`, `ChangedCells`, `ChangedCellsExact` |

For an undo or a redo (`Kind` `Undo` or `Redo`), `PropsPlaced` lists the props it put back, by their new ids, and
`PropsRemoved` the props it actually removed, by the id each had then: a prop an earlier undo or redo put back is listed
under the id it came back as (since 0.2.0-dev.32.18; before, an undo listed no props put back and the ids its entry had
placed, also those of props it did not remove).

**An undo or redo that stops partway tells what it wrote (since 1.0).** Each run that wrote something posts one
`BuildEditEvent`: one that finished, and one that stopped (a refused zone or base, a cancellation, a timeout or another
failure, its mod unloading, the server stopping). `Box`, `Result` (its `CellsChanged`), `PropsPlaced` and `PropsRemoved` are
what that run wrote, so the events of an entry's runs add up to the whole; the `UndoResult` counts all runs together. A
run that stopped before it wrote anything posts none. To tell the two apart, look for `ReversedId` when the event comes:
after a stop the entry is still where it was (`History()` for an undo, `RedoHistory()` for a redo), after the end it has
left that list. `Result` is set when cells changed and `Changed` is true for every such run that wrote something (before,
`Result` was always null, and an undo of cells alone read as not changed). A canceled or failed job's rollback posts one
too, when it wrote something, with `ReversedId` 0 (before 1.0, none: only the slices it took back had events).

**A write that fails partway (since 1.0).** When the engine faults in a write, the call throws a `BuildException` and some
cells may have changed. The event is posted first: `Result.Verified` false, `Changed` true, `ChangedCells` the whole box.

Since 1.0 such an event names the history entry it reversed in `ReversedId` (0 for every other kind; `JournalId` stays 0,
so "not 0" still means a new entry), and its `Box` is the box round everything the reversal wrote, cells, water and props.
**A change:** before 1.0 it was the box of the entry's first patch of cells only.

**The cells that changed (since 1.0).** `Box` is what an edit covered; `ChangedCells` is what it changed, so a mod that
counts or watches blocks looks only there. It is empty (`CellBox.IsEmpty`) when no cell changed: props, water, another
service's state, a refusal, a dry run, or a write of what was there already. `ChangedCellsExact` true: the smallest box
holding every changed cell. False: the edit kept no history (`BuildOptions.Journal` false), did not read back as asked or
failed partway, and the box is the one the edit was for. For the game's own building see [the cells a building action
changed](gameplay.md#the-cells-a-building-action-changed-since-10).

Player edits with the build hammer are Kiln.Gameplay's `BuildEvent`s, not these.

### Compare-and-write (since dev.28)
A mod that reads cells, decides and then writes cannot know whether something changed them in between: a
`BuildEditingEvent` handler of another mod runs inside the write, before the commit. `Build.WriteIfUnchanged(box,
cells, expected, options, mask)` takes the cells the caller read and compares them with the world **after the editing
handlers and right before the commit**, in the same call: where `mask` is true (every cell without a mask), the world
must still hold `expected`. One cell that differs and the whole write is refused: `BuildRefusal.Changed`, nothing is
written, `BuildEditEvent` carries the refusal. Unmasked cells are not compared; the writer keeps the world's values
there anyway. Kiln.Terrain's overlays write this way.

```csharp
await Build.Load(box);
var before = Build.Read(box);
var r = Build.WriteIfUnchanged(box, Carve(before), before);
if (r.Refusal == BuildRefusal.Changed) { /* someone edited it: read again, or leave it */ }
```

Why the compare and the commit are one step: both run on the tick thread inside one call, in Kiln's Pre or Post,
where no job of the game's world runs (Pre runs before the step, Post after `WaitWorldJobs`). No other mod's code runs
between them, and the game's own voxel writers (the terraforming impact and the brush kernels, which commit through the
same store; `docs/re/build.md` §3) run inside the world's step, so they cannot fall between them either, also when a
dedicated server runs that step's programs on worker threads. Not established: whether any other caller of the store's
commit runs outside the world's jobs (the store commit's other callers and the streaming threads were not traced).
The tiles must be loaded: a missing tile is `NotLoaded`, also with `BuildFlags.Unloaded`.

## Placement checks (since 0.2.0-dev.32.17)

The game's own checks of a spot before its build cursor places an item there, run by the game's code (capability
`build.placement`, a sigdb feature on every build: the game's no-build query and playable-area test; Kiln adds no rule
and names no number of the game's):

```csharp
if (Build.PlacementAvailable)
{
    var check = Build.CheckPlacement("Prop_Building_T0_FlameAltar_Small_Build_Base", spot, Quaternion.Identity);
    if (!check.Ok) Log.Info($"{check.DisplayName}: the game refuses it here ({check.Refused})");
}
```

- `Build.CheckPlacement(item, position, rotation)` → `PlacementCheck`: the item's own data (read by name from
  kiln.gamedata: `equipment.placementAABBmin/max`, `placementNoBuildZones`, `checkInhibitBuild`, `buildZoneRequired`,
  `requiresAltarSlot`, `cursorConfig.allowWaterPlacement`) gives the two boxes the cursor tests: the placement box (the
  item's box turned and moved to the spot) and the no-build box (that box grown by the item's no-build shapes). `Zones`
  is what the game's checks found, `Refused` what the game refuses this item for: `OutsidePlayableArea` always, and the
  no-build zones its `checkInhibitBuild` names (`None`: neither, `Lenient`: the ones around NPCs, `Strict`: both).
  `Ok` when nothing is refused. Places nothing.
- `Build.CheckPlacementZones(noBuildMin, noBuildMax, boundsMin, boundsMax)` → `PlacementZones` (`NoBuild`, the world's
  no-build zones; `NoBuildStrict`, the ones the game keeps around NPCs; `OutsidePlayableArea`, a corner of the bounds
  outside the playable area): the same two game calls for boxes of your own.
- Not part of it: what a player's cursor checks for the player (reach, permission, materials, enemies near, the altar
  limit: `Build.BaseLimits`), what occupies the spot, the slope a client's cursor sees, and the Shroud. For an altar,
  [`CheckAltarPlacement`](#may-an-altar-stand-here-since-10) adds the Shroud, the limit and water.
- Both are tick-thread calls that throw `KilnUnavailableException` where `build.placement` is off (an older kiln.build,
  or a game build where the functions do not resolve: held per build), `ArgumentException` for a coordinate that is NaN
  or infinite or an inverted box, and `BuildException` when no server world runs or the game's code faulted.
- Kiln.Admin's `bases_place_altar` runs them before it places a Flame Altar
  ([admin-protocol.md](../launcher/admin-protocol.md), "Placing an altar"). Evidence: docs/re/build.md section 7,
  "Placement checks"; `tools/sigport/tests/test_build_placement.py` checks the feature on all seven builds.

## May an altar stand here (since 1.0)

`Build.CheckAltarPlacement(position, rotation, item)` places nothing. It says whether a Flame Altar may stand at a spot, with every reason against it. Leave `item` out for the game's Flame Altar.

```csharp
if (!Capabilities.Is("build.placement")) return;
var spot = Build.CheckAltarPlacement(at);
if (spot.Allowed == false) Log.Info($"No altar here: {spot.DisplayName}");
else if (spot.Allowed is null) Log.Info($"Could not check: {AltarRefusals.DisplayName(spot.Unknown)}");
else if (spot.OverlappingBases is { Count: > 0 }) Log.Info("An altar here would join a base that is there already");
```

| `AltarRefusal` | Whose test |
|---|---|
| `OutsidePlayableArea`, `NoBuildZone`, `NpcNoBuildZone` | the game's zone checks, as `CheckPlacement` runs them |
| `Shroud` | the game's shroud sample at the spot, judged as its build cursor judges it |
| `AltarLimit` | the altars the game counts, against the limit its own check gives at the world's Flame level, with every mod's change of it (the check's `AltarLimit`; null when the game could not be asked) |
| `Water` | water in the placement box, for an item that does not allow it (the Flame Altar allows it) |

`Allowed` is false when a reason applies, true when none does and each could be judged, and null when none was found but something could not be judged: `Unknown` says what. The shroud is unknown where its data is not loaded, and in shroud a Flame has cleared (`Shroud.Kind` is `Cleared`): there the game also asks a Flame level Kiln does not read.

The game has no smallest distance between altars. An altar whose build zone would meet another base joins it, and `OverlappingBases` lists those bases with their centres.

Not judged, because only a player's own build cursor does: the slope of the ground (that test runs on the player's computer alone, so a server cannot run it), reach, permission, materials, enemies near and what stands on the spot.

The call is for the server and a hosted world. A joined player's game has no server world, and there is no Kiln read of what its build cursor says. A Kiln client of an older version changes nothing about the answer.

## Base rules and base limits (since 0.2.0-dev.31)

How many Flame Altars a world may have at each Flame level, and how large an altar's build zone is at each altar level,
are numbers the game reads once, when it starts. **Base rules** change them in Kiln's own names: a mod names no game
type, field or GUID, and two mods with base rules never conflict.

| Member | JSON | Range | Means |
|---|---|---|---|
| `MinimumAltars` | `minimumAltars` | 1 to 16, or left out | at least this many Flame Altars at every Flame level |
| `ExtraAltars` | `extraAltars` | 0 to 15 | this many more than the game's number at every Flame level, at most 16 |
| `BuildAreaPercent` | `buildAreaPercent` | 100 to 200, or left out | every altar level's build zone at this share of the game's, at most 256 m an axis |
| `Sizes` | `sizes` | altar levels 1 to 5, one entry each | at least this full size (`AltarSize(level, Vector3)`, `{"altarLevel": 1, "size": [x, y, z]}`): each axis finite, 0.5 to 256 m, a multiple of 0.5 |

A rule never lowers the game's numbers. A value out of range (17 altars, a size of 300 m, altar level 0) throws
`ArgumentException` when it is staged; in a blocks file it refuses the mod before the game starts, naming the rule and
the member. Above 16 Flame Altars is not a base rule: the game's code counts no more than 16. Since dev.32 the registry field
`limits.maxAltars` (with `balance.altarsPerFlameLevel` above 16) raises that through Kiln's own hook of the game's altar check
([registries/limits.md](../modding/registries/limits.md)); the game's bases still count 16.

```csharp
// in Mod.OnBoot (kiln.mod.json: "boot": true)
BootDefinitions.For(boot).Define("roomy", new BaseRulesBlock
{
    MinimumAltars = 6, ExtraAltars = 2, BuildAreaPercent = 150,
    Sizes = [new AltarSize(1, new Vector3(64, 64, 64))],
});
```

```json
{ "format": 1, "baseRules": { "roomy": { "minimumAltars": 6, "extraAltars": 2, "buildAreaPercent": 150,
                                        "sizes": [{ "altarLevel": 1, "size": [64, 64, 64] }] } } }
```

The JSON is a blocks file's `baseRules` section (`blocks/*.json`; a data-only mod needs nothing else, see
`mods/samples/RoomyBases`). A name the blocks file and `OnBoot` both stage stays the file's.

**How Kiln combines them.** kiln.content reads every mod's rules before the game starts and makes one change of the
game's balancing table when the game's resource service comes up, before the game reads it:

- at each Flame level the count is the largest any rule asks for: `max(game, min(16, max(minimumAltars, game + extraAltars)))`
  over every rule;
- at each altar level, on each axis, the size is the largest any rule asks for (`buildAreaPercent` of the game's size,
  held at 256 m, or a `sizes` entry);
- this is written **after every mod's own resource patches** and only raises: each number ends at the larger of what the
  patches left and what the rules ask of the game's own value. A mod that patches the same fields by the game's names
  (More Flame Altars 0.4.0: `altarsPerFlameLevel[*]`, `buildzoneSizesPerAltarLevel[*].x/y/z`) is not refused because of
  base rules, in either load order, and the result is never lower than what it or any rule asked for. Base rules claim
  no field, so the rules of [Two mods on one resource](../modding/resource-patches.md#two-mods-on-one-resource) never
  see them.

If Kiln cannot write the change (a game build whose table has another shape), every mod with a rule gets a fault in
`kiln.log` and `state/boot.json` naming its rule, and the start goes on with the game's table (a mod that says
`"boot": "required"` stops it). The change holds until the process ends: a rule changed in a config applies at the next
start, where it is applied again.

**Reading it back: `Build.BaseLimits`** (`[TickThreadOnly]`, server side as the rest of `Build`; capability
`build.base_limits`; null before the world runs) is a `BaseLimits`:

| Member | |
|---|---|
| `FlameLevel`, `CurrentAltars` | the world's Flame level and its altar count now (its progress entity) |
| `OriginalCount`, `EffectiveCount` | the game's own count and the count the game runs with, at `FlameLevel` |
| `OriginalCounts`, `EffectiveCounts` | the same at every Flame level (index = level, from 0) |
| `OriginalSizes`, `EffectiveSizes` | `AltarSize` per altar level 1 to 5: full sizes in metres; `PlayerBase.Half` of an altar of that level is half of it |
| `AppliedRules` | the rules in this start's table, as `mod:name`, in load order |
| `PatchedBy` | mods whose own resource patches of the table are in it |

"Original" is the game's own table, read before any boot patch of this start; "effective" is the table the game runs
with (as kiln.assets serves it). On a game that joins a server, the server's numbers decide what may be placed; the
player's own game draws zones and counts altars by its own table, which has the rules only when it runs the mod too
(so a mod with base rules says `"side": "both"`, `"clients": "mod"`). `BaseLimits` reads the server's.

| Capability | Kind | Says |
|---|---|---|
| `build.base_rules` | native (kiln.content), static | base rules can be staged and are written in this process: as `mods.boot.resource_patches` (`policy` without a boot phase, `service-missing` without kiln.assets' resources) |
| `build.transactions` | managed (Kiln.Build), static, since 0.2.0-dev.32.16 | grouped journal and redo implementation present with kiln.build; underlying operations still have their own guards; `service-missing` without the table |
| `build.jobs` | managed (Kiln.Build), static, since 0.2.0-dev.32.16 | sliced scheduler present with kiln.build; same per-operation guards; `service-missing` without the table |
| `build.base_limits` | managed (Kiln.Build), static, reported at startup | `Build.BaseLimits` can read: kiln.base_rules is here (kiln.content of 0.2.0-dev.31 or later) and kiln.world runs (`service-missing` otherwise) |

Native: `kiln.base_rules` v1 (`native/core/abi/services/kiln_base_rules.h`, published by kiln-content.dll) answers
the same as JSON (`state`, tick thread). Tests: `native/services/content/tests/baserules_test.sh` (host: More Flame
Altars' exact patch and two mods' rules in every load order, no refusal, the largest result; bounds; the read side),
`managed/tests/Kiln.Blocks.Tests/BaseRulesTests.cs` (staging, JSON, lowering, the reader), lab
`mods/tests/base-rules-test` (dedicated server, two starts). Not covered: changing the rules while the game runs, more
than 16 Flame Altars, per-base sizes, merging bases; a player's build zone on screen is a guided client check.


### Base rules and the registry

Base rules are an earlier writer of the balancing table, as resource patches are: they are written into the table before
the registry stage, and the registry stage composes on their result (ruling D1). A registry edit of
`balance.altarsPerFlameLevel` or `balance.buildzoneSizesPerAltarLevel` therefore wins over a base rule. The registry
report names the rule as the writer below for the counts (`composedOn` or `overridden`, writer `<mod>/baseRules/<name>`);
for the sizes the registry stage still composes on the rules' values, but names no writer below it (it models the members
of the size list only from its own edits). `Build.BaseLimits` reports the values the
game runs with, after the registry, and `BaseLimits.RegistryChanged` lists every value a registry edit changed after a rule
had raised it (`"altarsPerFlameLevel[1]: 8 -> 2 (rules-a:roomy)"`).

### Saving enlarged altar zones

A larger build area can make the game save enough unchanged terrain to distort temples and stairs on reload.
By default the host now skips unchanged terrain outside each altar's original build area. It uses the altar's
level and the original sizes from the balancing table. Blocks touching the original area stay saved. Outside
it, a difference in even one material or fill value keeps the whole block.

In an existing world, the next successful save with this fix enabled can shrink eligible records.
Reload that save to see the result. The host logs the record, altar and before/after chunk counts for
each compacted record. If Kiln cannot verify the format, altar or material mapping, or if validation
fails, it keeps the entire record and warns once per reason. The game's 4,096-chunk collection limit
still applies before compaction.

Since 0.2.0-dev.33.31 each 4 m block is decided on its own: a block whose original terrain isn't loaded
stays as it is and the rest of the record still shrinks. The pass line says how many records and chunks
stayed for that reason. Trying to read such a block asks the game to load its terrain, so a later save
(the next autosave) can shrink it too. The first save after a world loads may still keep far bases at
full size.

The game has one 150 MiB store for loaded terrain, and on a hosted world players share it. So one save asks
for the first missing 128 m tile of each record, as before, and for 32 more, never for a whole big world at
once. A pass that has taken half a second already goes no further than the first missing tile of each
record it hasn't looked at before. The log says how many tiles a save asked for; the next saves go on
from there.

### When a world no longer fits in the game's save (since 0.2.0-dev.33.31)

The game builds a world save in a fixed 64 MiB buffer and refuses to load a bigger file, so Kiln does not
enlarge it. A save that doesn't fit fails, the world file keeps the save before it, and the game retries
five times before it ends the session without saving. `kiln.log` says:

- `saves: this world save takes X of the 64 MiB ...` from 70 % on, once per further 10 % (a warning from
  90 %), with how much of it the bases' terrain and water take and how many enlarged altar areas were saved
  at full size;
- `saves: this world does not fit the 64 MiB ...` when a save fails for this reason, with the last size
  that fit.

What a player can do then: back the world up, and **add or enlarge no more Flame Altars** in it. Each enlarged area is
a record of its own in the save, and its size decides how much terrain and water that record holds. Fewer enlarged
altars or smaller areas (a base rule, or the setting of the mod that enlarges them) do make the save smaller, but
**blocks outside the areas that are left are lost**: the game saves blocks only inside altar areas. So do that only for
buildings nobody needs, never as a quick way to save room.

The game never resets its count of failed saves, so its five retries had to last a whole hosting session.
Kiln now resets the count once a world save has worked again: at the next save request, when the world file
was written and closed. A world whose saves keep failing gets no more tries than before: after the sixth
failure in a row the game ends the session, as it always did.

To turn this off, set `"compactBaseTerrain": false` in the host's `kiln/config/build.json` (or the active
profile's config directory) and restart. The optional gate is `build.voxel_save`. Water saves are independent.

### The Shroud over more than 16 Flame Altar bases (since 0.2.0-dev.33.12)

The host lifts the Shroud over each base with one removal job per altar zone, and the game's fog job queue holds only
16. With more altars (for example with a mod that raises the altar limit) the game dropped the jobs past the 16th, so the
base check said "Flame protected area" while the Shroud over some bases stayed. Kiln now keeps each job the game drops
and queues it again as soon as the queue has room, oldest first, through the game's own function. Nothing changes while
a world has 16 bases or fewer. With many bases the last ones clear a little later than the first; `kiln.log` notes how
many jobs Kiln kept and when the overflow cleared.

To turn it off, set `"fogJobOverflow": false` in the host's `kiln/config/build.json` and restart. The optional gate is
`build.fog_job_overflow`; without it, or when the game's queue does not take a job back, Kiln warns once in `kiln.log`
and leaves the game's behaviour as it was ([RE notes](../../re/build.md) §19).

### The Shroud over many large Flame Altar areas: the fog store (since 0.2.0-dev.33.17)

Clearing the Shroud writes into the fog world's own memory store, which the game makes 20 MiB. A world with many large
altar areas over Shrouded ground fills it (in a lab, a dozen 239 m areas over Shroud roots did). After that the game
drops every further write without a word: the altar's area says "Flame protected" while the Shroud over it stays, for a
new altar too. A world load lifts every area again, so the same areas fill it again. Kiln now grows the fog store the
same way it grows the building store (below): on demand, only past the stock 20 MiB, released when the world closes.
The write that does not fit grows the store and then goes in, so a lift loses nothing while the store can grow. A world
that fits in 20 MiB uses no extra memory; one that needs more uses what the extra Shroud lifting needs (32 MiB for the
first growth, then 64, 128 and 256 MiB at most per step).

`kiln.log` reports the fog store after each Shroud lift, with how many lift jobs it had, for example
`fog store: 41% full after the Shroud lift (23 job(s), used 22000 KiB of 53248 KiB, peak 22010 KiB, ...)` (a world
load lifts every altar area in one go; a change that lifts nothing logs no line), and `fog store: grew (...)` when Kiln
grows it. Where Kiln does not grow it (`"fogStoreDynamic": false`, `"voxelStoreDynamic": false`, or a game build Kiln
cannot grow it on) it warns once past 90% full. Where a growth fails (the `"voxelStoreMaxMiB"` cap, or too little free
memory), `fog store: could not grow (...)` says why, once per store; the writes it refuses stay dropped until the next
world load. The report lines come with the fog queue fix above, so `"fogJobOverflow": false` turns them off too. The
support report shows the last of these as `Fog store:` under "The last start", next to `Voxel store:`.

To keep the stock 20 MiB, set `"fogStoreDynamic": false` in `kiln/config/build.json` and restart (on the host and on
each player's game: each keeps its own fog store). `"voxelStoreDynamic": false` turns both stores' growth off.

### The water store: World Capacity "Water" (since 0.2.0-dev.33.17)

The Water row of the World Capacity menu is how full one memory heap is: `WaterData_Server`, which the game makes
190 MiB, holds the whole water simulation of the world (lakes, flowing water and the water in bases). The server works
the number out and sends it to the players' games, which only show it. Above 90% the game trims: it frees empty water
chunks and cached data, and puts the flowing water farthest from every player to sleep (it stops flowing and is packed
into less memory, but it is kept), until it is back under 90%. That is why a busy world's row sits at 88-89% in orange
(the 90% hold was seen in a lab; what happens to the water is read from the game's code). When even that is not
enough, the game's water allocations come back empty: adding water fails, a base's water can fail to save or load, and
water that the game could not pack away is lost
([RE notes](../../re/world.md#the-water-store-world-capacity-water-since-020-dev3317)).

Kiln now grows this heap the same way it grows the building and fog stores (below): only when it is full, in pools
of 32, 64, 128 and then 256 MiB, and only while the machine keeps free memory in reserve. A world whose water fits in
190 MiB uses no extra memory. The Water row then shows the fill against the room the heap can still grow into, like
the Voxels row since 0.2.0-dev.33.10: a lower number does not mean less water, it means more room. The game's own
trimming then starts near the real limit, not at 90% of the first 190 MiB, so far water keeps flowing (more memory and
some more server work for a big world). When Kiln cannot grow the heap any more (the cap, or too little free memory),
the game answers exactly as it does without Kiln, and its trimming starts again. The pools Kiln adds stay until the
world closes.

`kiln.log` lines (the server's, or the host's in a hosted game):
- `water store: growth on (uncapped; OS headroom guard active)` or `(cap N MiB)` at start, or
  `water store: growth off (...)` with the reason;
- `water store: Kiln grows this world's water heap when it fills (dedicated|hosted, stock 190 MiB)` when a world
  starts;
- `water store: world loaded, water uses X MiB of Y MiB (the game's own meter A%, Kiln's B%; N pool(s) added)` once
  the world runs;
- `water store: grew (...)` each time Kiln adds a pool;
- `water store: this world's water now needs more than the game's own 190 MiB heap (...)` once, when it first does:
  such a world needs a server with this growth (see below);
- `water store: full and Kiln could not grow it (...)` (at most every 10 s) and `water store: the game's Fallback
  heap holds water memory now` when the game answers itself;
- `water store: world closed, released N pool(s) (M MiB)` when the world stops;
- with `"waterStoreCapForVanilla": true` (below): `water store: N player(s) without Kiln in the world: the water heap
  stays at the game's own 190 MiB until none is left ...`, or `water store: N player(s) without Kiln joined after the
  water heap had grown to X MiB ...` (a warning: it stops growing, the water already there is still sent), then
  `water store: no player without Kiln is in the world now: the water heap grows again when it fills`; a warning that
  ends `the water heap grows as usual` when Kiln cannot tell who plays without Kiln.

On a player's game (hosting or not), for its own water display memory (below):
- `water display: growth on (stock 40 MiB; uncapped; OS headroom guard active)` at start, or `water display: growth
  off ...` with the reason (`by kiln/config/build.json (waterStoreDynamic)`, or `on this game build` when Kiln cannot
  grow it there);
- `water display: Kiln grows this game's water display memory when it fills (joined|hosting, stock 40 MiB)` at the
  first connect (later connects at debug level);
- `water display: grew (...)` each time Kiln adds a pool, and `water display: closed, held X MiB of Y MiB at most,
  released N pool(s) (M MiB)` each time the game leaves a world, grown or not (not with the growth off): X is the most
  the water there ever needed;
- `water display: full and Kiln could not grow it (...)` and `water display: the game's Fallback heap holds water
  display memory now (...)` when the game answers itself;
- once until the game restarts, in plain words, only where Kiln's growth could not help: `water display: this game's
  water display memory is full and <why> ...` (growth off, a game build Kiln cannot grow it on, or this PC's free-memory
  reserve reached), and `water display: this game skipped some water updates from the server: the game's own 6 MiB
  buffer for them was full ...` or `... the game's own queue for them was full ...` (Kiln never grows that buffer or
  that queue).

Switches in `kiln/config/build.json` (restart after a change):
- `"waterStoreDynamic"`: default `true`; `false` keeps the game's fixed 190 MiB heap and its meter on the machine that
  runs the world, and the game's fixed 40 MiB water display memory on a player's game. The one switch covers both.
- `"waterStoreMaxMiB"`: default `0` (no cap; only the free-memory reserve limits it). A number caps the world's heap
  at that many MiB in all, for example `1024`. A fraction is cut off; anything up to 190 keeps the game's 190 MiB (no
  growth, the game's own meter and trimming); `0`, a negative number or a value that is not a number means no cap. It
  does not cap a player's display memory. Server operators who want a known memory ceiling, or whose players without
  Kiln have trouble on a very big water world (below), set this.
- `"waterStoreCapForVanilla"`: default `false`. With `true`, while at least one player without Kiln is in the world
  (`kiln.net` tells them apart: a Kiln player's game proves itself while it loads), the world's heap does not grow
  past the game's own 190 MiB, so the world holds, and sends that player, what a server without Kiln would. It grows
  again when the last such player leaves. If the heap had already grown when they join, it only stops growing: the
  memory Kiln added stays until the world closes, the Water row counts against 190 MiB again (the game puts far water
  to sleep, and the row can read full until they leave), and the water already in the world is still sent to that
  player. While it holds, the world has the game's own limit: a base whose water does not fit fails to load that water,
  as on a server without Kiln, and that water may be lost when the base saves. So leave it `false` on a world that
  needs more than 190 MiB (the `needs more than the game's own 190 MiB heap` line below says so). Any Kiln version
  counts as Kiln, including ones before 0.2.0-dev.33.17 whose display memory does not grow. It never caps a player's
  display memory. Off, Kiln does exactly what it did before the switch existed.

The world's heap only exists on the machine that runs the world: a dedicated server, or the host of a hosted game.
Every player's game, the host's own included, has its own 40 MiB `WaterData_Client` display heap (about 33 MiB of it
for water) for the water the server sends it, and shows the server's number. The server sends each player all of its
water, nearest first, not only the water near them (far water in less detail; falling water always in full detail),
so a server whose heap grew far past 190 MiB can send a player more than 40 MiB holds. Without growth, the game first
stops showing the water it has no room for, and puts small pieces in its 512 MiB spare (Fallback) memory, which the
rest of the game shares; it stops with an out-of-memory error only if that runs out too
([RE notes](../../re/world.md#a-players-water-display-memory-since-020-dev3317)). So Kiln grows a player's display
heap the same way: only when it is full, in the same pools, within the same free-memory reserve, with no cap. The pools
go when the game leaves the world. A player without Kiln (or with Kiln before 0.2.0-dev.33.17) on such a server keeps
the game's fixed 40 MiB: on a very big water world their game may not show some water, and in the worst case runs out
of spare memory too. No player report shows either yet. A server owner can keep the world's water at the game's own
size while such a player is in the world with `"waterStoreCapForVanilla": true` (above), or always at a fixed size with
`"waterStoreMaxMiB"`. The display growth and the switch were read from the game's code and tested on their own, not
seen in a game.

Saves hold the water itself, not the heap, so a world saved with grown water is the same save format. A server without
this growth (no Kiln, Kiln before 0.2.0-dev.33.17, or `"waterStoreDynamic": false`) loads such a world into its fixed
190 MiB: the water that does not fit is what the game cannot load, as before.

### Sleeping water that never flows again (since 0.2.0-dev.33.23)

The game puts water to sleep (the chunk keeps its water but stops flowing) and wakes it when something near it changes.
When a wake fails, it tries again later, but only while at most 100 chunks are waiting: above that it tries none of them
again until the world is loaded again, and water poured into them is refused. That can happen when an area everybody left
resets about 30 minutes later and more than 100 of its 8 m water squares lie inside bases
([RE notes](../../re/world.md#the-water-store-world-capacity-water-since-020-dev3317)). Kiln empties that waiting list
when it passes 100, the way the game itself empties it when it loads a world, so the game tries all of them again: at
once the first time, then at most once a second, so wakes that keep failing cannot keep the game busy. No water is moved,
added or removed, and worlds that never pass 100 run exactly as before. Both were seen on a test dedicated server (174
pits of water in 8 bases, the game's own 30 minutes): without the fix 128 chunks stayed still and 124 pits refused water;
with it all of them flowed again within seconds and every pit took water. That run had the fix before it was limited to
once a second; the limit is checked in Kiln's tests, and was not yet run on a server when 0.2.0-dev.33.23 came out. A
hosted game was not tested.

It is always on where the world runs (a dedicated server, or the host of a hosted game), with or without the growth above,
and has no setting. Players who join need nothing. kiln.log says `water: N sleeping water chunks could not start to flow
again ...` the first time it acts (later times at debug level, at most one line a minute), and `water: the retry fix for
sleeping water is off ...` at start on a game build where Kiln does not know the list: the game then acts as without
Kiln.

### Dynamic Solid VoxelStore expansion (since 0.2.0-dev.33.10)

Vanilla Enshrouded gives Solid `VoxelWorld` a fixed 38 MiB `"Terraforming"` TLSF arena and an initial 32,768-chunk
map on both server and client. Large worlds or dense base builds can exhaust that arena and silently drop newly placed
blocks on the server or drop coarse mip chunks (levels 5 through 0) on the client, causing missing building blocks or
"hall-of-mirrors" texture smearing on intact close-range meshes.

With the `build.voxel_store_dynamic` gate active, Kiln replaces only the Solid `VoxelStore` allocator instance's
`alloc` and `free` vtable slots, and since 0.2.0-dev.33.17 the Fog `VoxelStore`'s (above; all other allocators stay
untouched):

- **Zero upfront cost:** Worlds within vanilla's 38 MiB arena allocate zero extra memory and stay 100% vanilla-compatible.
- **Uncapped on-demand growth:** When the 38 MiB primary pool fills, Kiln allocates additional 64 KiB-aligned slabs
  (`32 -> 64 -> 128 -> 256 MiB`, or at least `2 * req + align + 64 KiB` for large hash-table grows) and attaches them
  with `tlsf_add_pool`, leaving an adaptive OS memory reserve (`clamp(totalPhys / 8, 512 MiB, 2 GiB)`) so the engine's
  root allocator never hits OS commit exhaustion.
- **Clean teardown:** On world close or reload, every Kiln-added slab is released with `VirtualFree(MEM_RELEASE)`
  before `TlsfAllocator::destroy` frees the primary 38 MiB pool.
- **OS-relative `Voxels %` meter:** The HUD bar reports `truePhysical / effectiveBudget` (including TLSF headers)
  against OS headroom (or `"voxelStoreMaxMiB"` if set), avoiding false sawtooth yellow/red warnings while still
  warning at 90% / 100% near real memory exhaustion.
- **Configuration (`kiln/config/build.json`):**
  - `"voxelStoreDynamic"`: default `true`; set `false` to disable dynamic expansion and keep vanilla's fixed 38 MiB limit
    (and the Fog store's 20 MiB).
  - `"fogStoreDynamic"`: default `true` (0.2.0-dev.33.17); set `false` to keep the Fog store at its stock 20 MiB.
  - `"voxelStoreMaxMiB"`: default `0` (uncapped, bounded only by OS headroom); set a non-zero MiB cap (clamped `>= 38`)
    on memory-constrained shared hosts or Docker containers. It caps each store on its own.
- **Multiplayer safety:** Once a server world crosses the vanilla envelope (more than one pool, `>= 30,000` chunks,
  `>= 32 MiB` physical usage, or `>= 25,000` chunks while coarse mips are still queued), `Kiln.Network` refuses vanilla
  clients (unless `kiln/config/network.json` sets `"allowVanillaOverVoxelCap": true`), refuses older Kiln `< 0.2.0-dev.33.10`
  clients, and admits Kiln `0.2.0-dev.33.10+` clients automatically when their available memory headroom covers the
  world's voxel usage plus a 16 MiB margin. Worlds that cross the threshold mid-session emit a warning in `kiln.log`
  and server chat for any already-connected incompatible peers.

### Room for animated bodies (`kiln.bodies`, since 1.0)

Each world's animated bodies live in one TLSF heap of a fixed size: 44 MiB in a server's world, 25 MiB for what a player sees,
16 MiB for their prediction. With `build.body_store_dynamic`, `native/services/build/body_store.{h,cpp}` gives those heaps the same
growth as the VoxelStore above, but only when something asks: `kiln.playeranim` for mods' player and villager states,
`kiln.assets` for mods' animation graphs, or the limits registry (`limits.animatedBodyMemory`, `limits.animatedBodies`).

- Before the first request there is no creation hook and Kiln leaves the heaps unread. After the last request goes away
  `state()` returns `KILN_BODIES_GAME` for future worlds. Existing stores keep their policy until they close.
- The before hook verifies the heap name and size, attaches the shared allocator and tests space for any extra places.
  The after hook restores the original count. Prediction keeps eight places. A memory target changes the initial growth
  step, normally 32 MiB. Steps double up to 256 MiB, subject to available memory and the size of the request.
- Under pressure, all body heaps share one emergency allocation of up to 4 MiB. A failed request can leave a body still or
  end the game. `refused` counts requests. One body can issue several.
- Growth stays off if `bodyStoreDynamic` is false in `kiln/config/build.json` at the first request or the build is
  unqualified. Only client 27410447 and server 27410843 have been inspected. `why()` and the log give the reason.

A world tick reports growth and failures together. Once the peak reaches 85% of the original size, it includes a sample
of up to 256 occupied records. Peak use includes the initial space check. Graph sizes are estimates from record pointers.
No running game has been tested.

The table is `native/core/abi/services/kiln_bodies.h`: `state`, `why`, `store` (one world's numbers), `kinds` (its bodies by graph),
`sources_json` (who asked), and for Kiln's own services `want` and `ask`. C#: `AnimatedBodies` in Kiln.PlayerAnim
([guide](../modding/animations.md#room-for-animated-bodies-since-10)). Lab commands of the debug channel: `bodystore` prints every
store, `bodyballast <MiB>` fills the server world's (0 gives it back). Evidence: `docs/re/build.md` section 20.

## The `.kschem` format (version 1)
Little-endian binary:

| Offset | Size | Content |
|---|---|---|
| 0 | 8 | magic `KSCHEM\r\n` (`4B 53 43 48 45 4D 0D 0A`) |
| 8 | 4 | u32 version = 1 |
| 12 | 4 | u32 header length H |
| 16 | H | header, UTF-8 JSON (below) |
| 16+H | 4 | u32 cell data length C |
| 20+H | C | raw DEFLATE (RFC 1951) of `size.x * size.y * size.z` u16 cells, x fastest, then y, then z; each cell `material | fill << 8` (the engine's format) |

```json
{
  "format": "kiln.schematic", "version": 1,
  "name": "hut", "author": "build-test", "description": "",
  "size": [19, 14, 19],                 // cells
  "cellSize": 0.5,                      // metres (the grid it was captured on)
  "anchor": [9, 3, 9],                  // the paste point, in cells from the low corner (default: bottom centre)
  "cellOrder": "x,y,z", "cellEncoding": "u16le material|fill<<8, deflate",
  "props": [ { "template": "65baa890-022a-454b-9cb7-b92cb8c06cd4", "name": "Prop_Decoration_T1_Storage_24",
               "pos": [1.5, 2.6, 5.5],   // metres from the low corner (float)
               "rot": [0, 0.7071, 0, 0.7071],   // quaternion x y z w
               "item": 213939880 } ],    // UsedItem: 0 = the item that places the template, 4294967295 = none
                                         // since 1.0 also "values": what Kiln keeps with the prop, such as the text on a sign
  "source": { "world": "11111111-…", "box": [6003, 1802, 3087, 19, 14, 19], "corner": [3001.5, 901, 1543.5],
              "kiln": "0.2.0-dev", "captured": "2026-11-04T16:35:10Z" }   // optional
}
```
- **Rotation** (`Schematic.Rotated(k)`, `PasteOptions.Rotation`): k quarter turns about +Y (yaw +90° each). A box of
  `sx x sy x sz` becomes `sz x sy x sx`; cell `(x, y, z)` goes to `(z, y, sx - 1 - x)`; the anchor turns with it; a prop
  offset `(px, py, pz)` goes to `(pz, py, sx * cellSize - px)` and its rotation to `q90 * q`. Building blocks are plain
  cells, so their shapes turn exactly.
- **Paste**: the anchor cell lands on the cell of the target position (`TargetBox(at, rotation, offset)`).
  `PasteMode.Replace` (default) writes every cell, air included (rooms carve themselves into terrain);
  `PasteMode.Merge` writes only cells with fill > 0. `ClearProps` removes placed building props (`PropFilter.Placed`) in
  the box first — never Flame Altars, living pets, farm animals, NPCs, projectiles, animal bait or transient/expiring
  entities (`KeepFilledContainers` leaves those that hold items, counted in `PasteResult.PropsKept`; since 0.2.0-dev.32.18).
- Capture keeps placed building props (`PropFilter.Placed`) unless asked for more, never a flame altar, living entity,
  projectile or animal bait.
- **What Kiln keeps with a prop** (`SchematicProp.Values`, since 1.0): the [text on a sign](../modding/placed-texts.md) goes into the
  file and onto the pasted prop. The field is there only for props that have some: other files are byte for byte what they were,
  with the hash they had, and an older Kiln reads past it.
- `Schematic.Hash`: SHA-256 over the size, the cells and the props (what PlaceOnce records).

## Plan a schematic site

Use `Build.PlanSite` on the server tick to preview an anchored schematic, then keep that plan until
confirmation. The site descriptor is separate from the file. Existing `.kschem` v1 bytes, `Schematic.Hash`,
`Paste`, `PasteAt`, `Replace`, `Merge` and `PlaceOnce` keep their existing meanings.

For example, this three-cell threshold leaves the upper left cell alone, clears the doorway and allows
a column at each end. All coordinates are cells except prop positions and bounds, which use metres.

```csharp
var wood = Voxel.Of(154, 0);
var threshold = new Schematic(3, 2, 1, [wood, wood, wood, Voxel.Air, Voxel.Air, wood]);
var site = new SchematicSiteOptions
{
    Clearance = [false, false, false, false, true, false],
    Supports = [true, false, true, false, false, false],
    SupportMaterial = 154, MaxDepth = 3, MaxWrites = 11
};
var preview = Build.PlanSite(threshold, new CellPos(64, 102, 64), site);
if (!preview.Ok) Console.WriteLine(preview.Reason);
else Console.WriteLine($"{preview.Id} changes {preview.Writes.Count} cells in {preview.Bounds}");

// On confirmation, on the same server, with the preview retained by the mod.
SchematicSiteResult Confirm(SchematicSitePlan saved) => Build.ApplySite(saved);
```

### Select and inspect cells

- `Included`, `Clearance` and `Supports` are Boolean arrays in original x-fastest order, one flag per
  source cell. Omitted masks include all cells, clear no air and add no supports. The anchor lands on
  the target plus `Offset`. `Rotation` turns the anchor, masks and furniture together, in 0–3 quarter turns.
- Excluded cells stay untouched. Only included air can be marked for clearance. Terrain with zero fill
  is already air and keeps its material. Buildings count as matter even with zero paint. Changing an
  existing building requires `ReplaceBuildings`. The switch never allows tunneling through a footing.
- Mark a solid bottom-layer floor cell to grow a column. Each column stops on the first building
  or fully filled terrain cell. A partial terrain obstacle, an unloaded cell or an unsupported span
  blocks the plan. `MaxDepth` counts new cells, so a drop of three needs a bearing cell four below
  the floor. A zero drop still checks the cell below. `SupportMaterial` must be nonzero for selected
  columns. Terrain is filled, building supports use zero paint. Invalid or overlapping selections fail.
- `Box` covers the rotated source. `Bounds` covers changes and furniture. `Footprint` also includes the
  probes and the complete source box. `Cells` includes unchanged decisions, `Writes` only differences.
  Inspect `Columns` for the endpoint and depth, `Props` for the final transforms, `Materials` for additions
  by raw material and `Conflicts` for a code, explanation, cell or obstructing entity where known.
  `MaxWrites` counts changed cells including cuts and supports. `MaxProps` counts placements.
- For worker-side previews use `SchematicSitePlan.Create(schematic, target, options, grid, cellsY, read)`.
  Give it the exclusive grid height and an immutable snapshot reader, for example
  `p => snapshot.Box.Contains(p) ? snapshot.At(p) : null`. An unknown cell must return null.
  This checks geometry and voxel costs only. Reconstruct on the server before applying.

### Check the whole site and keep undo

For furniture, supply one trusted `PropBounds` box per source prop in source order, relative to the
schematic low corner. Include its origin, orientation, scale and parts as they will be placed. For a
matching source pose and scale you can subtract the capture corner from both corners of a known
`Build.PropColliderBounds` box and expand it to include the origin. A template GUID alone cannot
establish its future extent. Missing or invalid bounds block placement. Set `Props = false` to omit
furniture explicitly. Prop volumes need clear cells after the proposed voxel changes. A floor, wall or ceiling beside
a prop can touch its outer face while its volume stays in clear cells. Proposed prop boxes must be disjoint.

Server checks cover the grid, loaded tiles, placement zones, bases and gameplay protection across the
footprint. Box and sphere checks are conservative near boundaries. Existing prop origins and
`PropsOverlapping` collider bounds are checked against selected cells and furniture. Incomplete coverage
blocks the edit. No existing prop is removed, even an empty chest. These checks depend on loaded
entities and authored geometry. They cannot establish physics contact or rule out an unloaded object
outside the region.

Set `Actor` from the authenticated player. With no actor, gameplay zone checks use `Gameplay.Unowned`.
For server grants, base access, survival costs or custom protection, supply a read-only `Authorize`
callback returning null to allow or a refusal message. Give the rules a stable, versioned `PolicyId`.
`InBases` requires this callback. The server calls it at preview and again after the cancelable
`BuildEditingEvent`. Keep the preview in the originating mod and session. If reconstructing from a
request, use server-owned masks, bounds and rules and compare the confirmed `Id` before applying.
This SHA-256 digest covers the effective masks, source cells, transform, grid, policies, limits,
furniture and relevant observed cells, including support endpoints. It grants no authority.

`ApplySite` repeats the checks and compares the exact observed values, including already-clear doors.
It uses a single guarded masked write, then places props in order. The footprint must fit a Build box
and the aligned voxel write must fit the native writer. History must have an entry and room for the
whole masked write box under both owner and server budgets. These checks precede mutation.

Inspect the result even on failure. `Applied` gives observed changes, `Props` the placed entity IDs and
`JournalId` the single transaction to reverse with `await Build.UndoEntry(result.JournalId)` if nonzero.
An interruption stops further placements. If readback disappears, `Unverified` lists the attempts
separately and undo compares the attempted values. A disabled native writer can also prevent undo.
As with other edits, later changes win and journal entries last only for the session.

## Structures in data packs (since 0.2.0-dev.32.16)
A mod ships schematics in a `structures/` folder beside its `content/` folder and says in a `"structures"` section of
any of its `content/*.json` files when each is placed: **once per world** at a point, **on a command** (an admin's
`/structure place`, or any mod's `Build.PlaceStructure`), or **on an event** (`/structure event`, or any mod's
`Build.RaiseStructureEvent`). No code is needed: a data-only mod works. Kiln.Build places each structure **as its
mod**, with `Build.PlaceOnce` under the key `structure:<name>` (or `Schematic.Paste` for one that repeats), so the
once-per-world record is that mod's, in that world's WorldData: a restart, a reload or a second request does not place
it again.

```
my-mod/
  kiln.mod.json
  content/structures.json
  structures/watchtower.kschem         a schematic (Schematic.Save, or /build capture <name>)
  structures/camp-small.kschem
```

```json
{
  "format": 1,
  "structures": {
    "comment": "a note (skipped)",
    "watchtower": { "at": [3024, 902.6, 1552], "rotation": 90 },
    "camp":       { "schematic": "camp-small", "place": "command", "mode": "merge" },
    "shrine":     { "place": "event", "event": "first-flame", "at": [3100, 905, 1600], "displayName": "Ancient Shrine" },
    "tent":       { "place": "event", "event": "rain", "repeat": true, "flags": ["inBases"] }
  }
}
```

A structure's id is `<mod>:<name>` (`my-mod:watchtower`); a name has letters, digits, `-`, `_` and `.` (at most 64).

| Key | Default | Meaning |
|---|---|---|
| `schematic` | the structure's name | a file in the mod's `structures/` folder (`.kschem` is added when missing); a plain file name, no path |
| `place` | `"once"` | `"once"`: once per world at `at`, as soon as the world runs. `"command"`: when asked. `"event"`: when `event` is raised |
| `at` | none | `[x, y, z]` in world metres: the schematic's anchor cell lands on its cell (as `Paste`). Needed for `"once"`. A request's own point wins over it; an event's point is only for a structure without one |
| `rotation` | `0` | `0`, `90`, `180` or `270`: degrees about the vertical (`PasteOptions.Rotation` quarter turns); a request may give its own |
| `mode` | `"replace"` | `"replace"` (every cell, air too) or `"merge"` (only the schematic's solid cells): `PasteMode` |
| `clearProps` | `false` | building props in its box are removed first |
| `flags` | none | any of `"inBases"`, `"respectZones"`, `"allowAltars"`, `"transient"`, `"gameSave"`: the paste's `BuildFlags` (above). Without `inBases` a structure is not placed into a player's base |
| `event` | none | the event's name (ignoring case); needed with `"place": "event"` |
| `repeat` | `false` | `"command"` and `"event"` only: placed again at every request, with no once-per-world record |
| `displayName` | the schematic's name, else the structure's name | the name `/structure` and `StructureResult.DisplayName` show |
| `comment` | | skipped |

- **Refused rules.** A rule that cannot work is a pack error naming the structure and why, and the pack's other
  structures still apply: an unknown `place`, `mode` or flag; `"once"` without `at`; `repeat` with `"once"`;
  `"event"` without `event`; `transient` with `gameSave`; `transient` with `"once"` (the record would claim a structure
  a restart took away); a schematic outside the mod's `structures/` folder, missing, or not a schematic. Unknown keys,
  and `event` on a structure not placed on an event, are warnings. The content sync's layer on a client is not read.
- **Several files.** Each pack file adds its structures. A later file of the same mod that declares a name again
  replaces the earlier one (a warning names both files). Editing or removing a pack file, unloading the mod and a
  world reset take its structures off, as with every pack section. The schematic files are read when the pack is
  applied, and read again only when they changed.
- **When "once" runs.** Every 10 ticks, once a server world runs (`Spawn.WorldRunning`, or a voxel grid where
  kiln.spawn is missing) and that world's mod data is read (`Saves.WorldDataReady`), for each loaded mod's `"once"`
  structures, while the row `build.structures` is on. A structure placed in this world already is `AlreadyPlaced` and
  nothing changes. The record is kept under the mod's id and the structure's name as written: renaming the mod or the
  structure (also only its case) places it again. One whose paste is
  refused (a base, a zone, tiles that did not load, a `BuildEditingEvent` handler) logs
  `Kiln.Build: structures: <id> was not placed: <reason>` once and is not tried again until its pack applies again,
  the next world or start, or someone asks (`/structure place`). Several mods' structures that overlap are placed in
  pack order; the later paste writes over the earlier one.
- **A request** (`Build.PlaceStructure`, `RaiseStructureEvent`, `/structure`) works for every placement kind, `"once"`
  structures too. It does not wait for the world: before the world runs it is refused (`WorldNotRunning`).

### The API
```csharp
if (Build.StructuresAvailable)                                               // the row build.structures
{
    foreach (PackStructure s in Build.Structures)                            // every loaded mod's, in pack order
        Log.Info($"{s.Id} ({s.DisplayName}): {s.Placement}, in this world: {s.Placed is not null}, last failure: {s.LastFailure}");

    StructureResult r = await Build.PlaceStructure("my-mod:camp", new PlaceStructureOptions { At = pos, Rotation = 1, Actor = player });
    if (!r.Ok) Log.Warn($"{r.DisplayName}: {r.Refusal} ({r.Reason})");

    IReadOnlyList<StructureResult> raised = await Build.RaiseStructureEvent("first-flame", new() { At = pos });
    Build.ForgetStructure("my-mod:watchtower");                              // placed again at the next start
}
```

| Member | Notes |
|---|---|
| `StructuresAvailable` | any thread; the row `build.structures` |
| `Structures` | `PackStructure`: `Id`, `Mod`, `Name`, `DisplayName` (never empty), `File`, `Source` (the pack file), `Placement`, `Event`, `At`, `Rotation` (quarter turns), `Mode`, `ClearProps`, `Flags`, `Repeat`, `Schematic`, `Placed` (its `PlaceOnceRecord` in this world, a copy), `LastFailure` |
| `await PlaceStructure(id, options)` | one structure, any placement kind, as its mod. `PlaceStructureOptions`: `At` (instead of the rule's), `Rotation` (quarter turns, instead of the rule's), `Actor` (the player it is for: the journal entry and `respectZones` are that player's) |
| `await RaiseStructureEvent(name, options)` | every structure with `"place": "event"` and that `event` (ignoring case), in pack order; `options.At` is for the ones without `at`. No structure waits for it: an empty list |
| `ForgetStructure(id)` | forgets its once-per-world record in this world (its mod's `ForgetPlaced("structure:<name>")`); what it built stays. False: unknown, no record, no world |

`StructureResult` (`IKilnResult`): `Id`, `DisplayName`, `Placed` (now), `AlreadyPlaced` (its mod placed it in this
world before), `Ok` (`Placed || AlreadyPlaced`), `Record`, `Paste` (the `PasteResult`), `Refusal` and `Reason`.
`StructureRefusal`: `None`, `UnknownStructure`, `NoPosition` (no `at` and none given), `WorldNotRunning`, `Busy` (it is
being placed now), `ModNotLoaded` (also when the mod unloaded while it was placed), `PasteFailed` (`Reason` says why:
the paste's refusal, props that could not be placed, an exception), `ModUnloaded` (a call of a mod that already unloaded; since 1.0).

Members other than `StructuresAvailable` run on the tick thread and throw `KilnUnavailableException`
(`build.structures`) when the row is off; a blank id or event name is an `ArgumentException`. The PlaceOnce key
`structure:<name>` is the structure's mod's: that mod's own code sees the record with `Build.WasPlaced` and must not use
the key for something else.

### `/structure` (admin)
Kiln's command, there while a loaded mod has structures (each such mod holds it, as `/build`; node
`kiln.command.structure`, level Admin):
```
/structure [list]                                   every structure: how it is placed, and whether it is in this world
/structure place <mod>:<name> [0|90|180|270] [x y z]   at x y z, else its own point, else where you stand
/structure event <name> [x y z]                     places every structure that waits for it (x y z, else where you stand,
                                                    for the ones without a point of their own)
/structure forget <mod>:<name>                      forgets its record in this world (what it built stays)
```
A player's placement is journaled under that player (`/build undo` takes it back); from the console, under the
structure's mod.

### The row and its limits
- `build.structures` (managed row, reported by Kiln.Build): on when `kiln.build`, `build.write`, `build.persist`,
  `kiln.saves` and `kiln.gamedata` are (the section reaches Kiln.Build through kiln.gamedata's pack sections, the
  records live in WorldData). Pending (`session`) while one of them is pending or not reported yet, decided again
  every 25 steps until each is. Off: `service-missing`, naming them; no `"once"` structure is placed at the start and the
  members throw. It turns nothing else on or off.
- Kiln.Content starts Kiln.Build for a data-only mod that has a `"structures"` section, as it does for `creatures`
  ([gamedata](gamedata.md#pack-sections-of-other-services)).
- Server side, as all of Kiln.Build. A client's data packs place nothing; joined clients see the cells and props as
  the game replicates them.
- What a structure writes is a normal Kiln.Build edit: the base, zone and altar rules of its flags apply, it shows in
  `BuildEditingEvent` / `BuildEditEvent` (label `structure <mod>:<name>`), and the limits [below](#limits) hold
  (one .NET cell array per schematic, Kiln's save regions).
- Not shown on a real server yet (host tests only): placing at the world's first start, the record across a restart,
  and a structure far from every player (its tiles load as for any paste).

## Commands (`/build`, admin only)
`/build` belongs to Kiln. Since 0.2.0-dev.32.16 Kiln adds it itself at its first service tick (`BuildStartup` in
`managed/services/Kiln.Build/BuildCommands.cs`, an entry of `ServiceTick.AutoStart`), so every Kiln world has it for
hosts and admins, with no mod: a dedicated server, and a game that hosts or plays offline. Before, it was there only
while a mod asked for it. A mod may still call `BuildCommands.Register()` (the Schematics sample does): calls share the
one command, and Kiln's own registration is never let go, so a mod's unload or `Dispose` leaves `/build` in place. A mod
that registers a command of its own named `build` before Kiln's first tick keeps it, Kiln does not add its own, and
kiln.log says `kiln.build: /build is not available: command 'build' is already registered by <mod>`; after that tick the
name is Kiln's and such a mod's `Commands.Register` throws as for any taken name. Players' `/build` lines reach it also
on a server where no mod asked for players' lines; until one does, every other line stays the game's ([which lines
Kiln.Chat takes](chat.md)). The handlers run as Kiln: an edit from the console is journaled under `kiln`, a player's
under that player. Schematics live in `kiln/data/kiln.build/schematics/`. Kiln Shaper's commands (`/sh`, and its `//`
aliases) are other names: no clash.

```
/build [status]                       what works here
/build pos1 [x y z] | pos2 [x y z]    selection corners (your position by default); /build sel shows it
/build capture <name>                 selection -> <name>.kschem
/build paste <name> [0|90|180|270] [x y z]
/build list | undo | redo | history          your journal (per player)
/build dig <sphere|box|cylinder> <size> [x y z]
/build add <sphere|box|cylinder> <size> <material id | block item> [x y z]
/build flatten <radius> [level] | smooth <radius> | paint <radius> <material>
/build prop <template> [yaw] [x y z]
/build bases | release                player bases; stop keeping Kiln's terrain in the selection
```
Admin edits by hand may touch bases (`InBases` is set: the admin asked for it by position). Permission node
`kiln.command.build`, level Admin.

## Admin ops (for Kiln.Admin)
| Op | Maps to |
|---|---|
| `build_status` | `Build.Status` + `Grid` |
| `build_bases` | `Build.Bases` |
| `build_read {x,y,z,sx,sy,sz}` | `Build.ReadAsync(new CellBox(...))` → base64 of the u16 cells (≤ 64k cells) |
| `build_shape {edit, shape, x,y,z, hx,hy,hz, material?, level?, flags?}` | `Build.Dig/Add/Flatten/Smooth/Paint/Replace` with `InBases` only when asked |
| `build_props {min, max, filter}` / `build_prop_place {template, x,y,z, yaw, item?, flags?}` / `build_prop_remove {entity}` | `Build.Props` / `PlaceProp` / `RemoveProp`; `build_prop_place` takes `Unloaded` (since 0.2.0-dev.32.17; the other ops refuse it) |
| `world_ground {x, z, load?, timeoutMs?, from?}` (since 0.2.0-dev.32.17) | Kiln.Map's `FindGroundAsync` search (rays down the column, one `Build.Load` when unresolved) at any map spot |
| `build_schematics` | the files in `kiln/data/kiln.build/schematics/` (name, size, props) |
| `build_capture {name, min, max}` / `build_paste {name, x,y,z, rotation, mode}` | `Schematic.CaptureAsync(...).Save`, `Schematic.Load(...).Paste` |
| `build_undo {owner?}` / `build_history {owner?}` | `Build.Undo` / `Build.History` (owner `"admin"` or a player's) |
| `build_regions` / `build_release {box}` | `Status.KeptChunks` / `Build.Release` |
| `build_placeonce_list` / `build_placeonce_forget {mod, key}` | `Build.PlacedOnce` / `ForgetPlaced`; Kiln.Admin can only reach its own records today (other mod ids are refused) until Kiln.Build gets an admin-level `PlacedOnceOf(modId)` / `ForgetPlaced(modId, key)` |

## C table (`kiln_build.h`)
`status`, `grid`, `ready` (asks for missing tiles), `read`, `write` (`KilnBuildWrite`: box, cells, optional mask,
flags, actor), `shape_box`, `shape` (`KilnBuildShape`: op, shape, centre, half, level, strength, passes, material),
`prop_place` (`KilnBuildProp`; since 0.2.0-dev.32.17 its appended `scale`, the absolute uniform scale, 0 =
the template's own, untouched; a value needs the row `build.prop_scale`; `reserved` must be 0; the older 104-byte
record places at the template's own), `prop_remove`, `props_in_box`, `prop_info`, `bases`, `item_material`, `item_template`,
`keep`, `release`, `terrain_budget_reserve`, `terrain_budget_charge`, `zone_query` (since 0.2.0-dev.32.17:
`KilnBuildZoneQuery`, the game's placement-zone checks of a box, [above](#placement-checks-since-020-dev3217)),
`write_blocks` (since 0.2.0-dev.32.18, at offset 232: `KilnBuildBlockWrite`, whole commit blocks a caller prepared, in
one call, each cell `LEAVE`, `WRITE` or `EXPECT`; results in `KilnBuildBlockResult` with `done`, `at`, `cells_kept`;
[above](#prepared-block-writes-since-020-dev3218)), and from
task threads `grid_for_session`
([below](#voxels-from-tasks-since-020-dev303)). Results in `KilnBuildResult` (`R_CHANGED`, `R_VERIFIED`, `R_KEPT`, `R_ZONE`, `R_BASE`,
`R_NOT_LOADED`, `R_DRY_RUN`). Tick thread except `status`. Lab-only debug channel: create `kiln/data/kiln.build/debug`
before boot, then write commands (`info`, `column x z`, `dump`, `surface`, `tiles`, `load`, `bases`, `props`, `item`,
`shape`, `sing`, `vw`; since 0.2.0-dev.33.17 `fogstore`, `foglevels <hex>`, `fogpush x y z side level <hex>` and
`fogsample x y z`: the fog world's store and job queue, its id levels, a Shroud lift job of one's own through the game's
FogJobPush, and the game's FogSample; `waterstore`, `waterballast <MiB> [block KiB]` and
`waterfill x y z units radius [n] [step]`: the water heap's use, both meters and the game's trim radius, heap blocks
taken to fill it (0 gives them back), and real water through the game's Add on an n x n grid; `waterstore` also says how
many water chunks flow, sleep, asked to wake and failed to, and `waterwatch [seconds]` follows those counts once a server
step: `docs/re/world.md` "Waking a sleeping chunk, and the 100-chunk ceiling") to
`kiln/data/kiln.build/cmd` (see `native/services/build/debug.cpp`).

## Voxels from tasks (since 0.2.0-dev.30.3)

Kiln's own task threads (`kiln.tasks`, and the interpreter that runs mods in the ShroudForge format in kiln mode) can
read the voxel grid's geometry without waiting for the server tick: `grid_for_session`, appended to the table at offset
152 (the table is 160 bytes with it; the version stays 1, so check `header.size`). It is **experimental**: its
kiln.caps row is `build.voxel_grid_tasks`.

```c
KilnBuildGridSpec spec = { sizeof spec };
uint64_t session = world->game_world_session(KILN_WORLD_SERVER);
KilnResult rc = build->grid_for_session(owner, session, (KilnStr){ "voxel", 5 }, &spec);  /* owner: your plugin's */
/* KILN_OK: spec.origin (metres of cell (0, 0, 0)), spec.cell_size (0.5), spec.maximum (cells per axis) */
```

- **What it reads.** The server world's voxel grid (a dedicated server, or a game client while it hosts): its id
  (`"voxel"`, the only grid), the origin of cell (0, 0, 0), the cell size per axis and the extent in cells per axis
  (`[0, maximum)`: x and z the streaming grid, 20480 cells on the current builds; y 2^31 - 8, since the engine has no y
  bound). `KilnBuildGrid`'s 8192 cells of height is Kiln's own limit for the tick members, not the engine's.
- **Threads.** Any thread but a world's own. Kiln takes the engine's own write gate without waiting (between frames;
  every frame holds it), copies the grid's fields twice and compares them, releases the gate and checks the session
  again. It calls no game code, allocates nothing and never posts work to a tick. On the server tick it answers
  `KILN_ECS_ERR_BUSY` at once: use `grid` there.
- **The caller.** The first argument is the caller's own `KilnOwner` (the one its plugin got): a busy refusal from
  the engine's gate holds back only that owner for the rest of the server step, never other mods.
- **The session.** The caller names the server world session it expects: kiln.world's
  `game_world_session(KILN_WORLD_SERVER)`. Another session is `KILN_ECS_ERR_STALE`, and so is a session that ends
  during the call.
- **Results.** `KILN_OK`; `KILN_ERR_INVALID_ARGUMENT` (a NULL or short record, owner 0, session 0, an empty id, a NUL
  in it, or over 15 bytes); `KILN_ERR_NOT_FOUND` (another id); `KILN_ERR_UNAVAILABLE` (off on this build, no server world in this
  process, a client joined to another machine's world, or the server world is stopping); `KILN_ECS_ERR_STALE`;
  `KILN_ECS_ERR_BUSY` (a frame holds the gate, another Kiln thread does, this owner's busy refusal earlier in the same
  server step, a call on the server tick, or the grid is not ready yet: the world is starting, or it moved between the
  two copies; try again at a later step); `KILN_ECS_ERR_UNREADABLE` (a copy faulted). The record is written on
  `KILN_OK` only.
- **On this build.** `build.voxel_grid_tasks` is available when kiln.build's voxel reads are (`build.read`), the
  running game matches one of Kiln's exact engine profiles (dedicated server 26430253, client 26430625) with its write
  gate, and kiln.world's `game_world_session` is there; its text names the profile. Otherwise it is unavailable,
  `symbol-missing`, with the check that failed, and the member answers `KILN_ERR_UNAVAILABLE`.
- **Tick-thread cells.** Reading and writing cells from task threads are not supported: use `read` and `write` on the
  tick. Nothing here keeps Kiln save regions.

## Lab results (lab `build`, a copied world, no player)
`build-test: done, 79 PASS, 0 FAIL over all phases` (four boots):
```
PASS read back after write: 64 cells, 1 blocks, verified True, kept True, 0.01 ms
PASS add box (material 2): 1473 cells / dig box (the hut's room): 500 cells / paint the roof (material 66): 144 cells
PASS Rough Wood Block places voxel material 143 / a roof beam of Rough Wood Block cells: 124 cells
PASS place prop: 2542 Prop_Decoration_T1_Storage_24 item 213939880 at (3004.5, 902.6, 1549.5) flags Placed, Saved
PASS a write inside the base without InBases is refused: Base (altar 1025)
PASS dig for player 5 in a Protect zone with RespectZones: Zone (zone 1, ours 1)
PASS capture -> .kschem -> load: 19x14x19 cells (1846 solid), 2 props, 2212 bytes, hash 6d1456e3a74c
PASS schematic round trip: capture -> paste elsewhere turned 90 degrees -> read equal (2312 cells, 2 props, verified True)
PASS undo of the paste: 2312 cells back, 2 props removed, B reads as before
PASS PlaceOnce placed it: 2270 cells, 2 props / PlaceOnce again: already placed
PASS survives SIGINT save + restart: box A reads 77e5e87de5abcd64 (recorded 77e5e87de5abcd64)   (A, B, C)
PASS props after SIGINT restart: 6 of 6 props back / PlaceOnce after the restart: already placed
PASS an edit saved before kill -9 survives it: box E reads a3ebf055f8d47152 (recorded a3ebf055f8d47152)
PASS an edit made after the last save is lost by kill -9 (D reads 86319aa8e71a3860, its original 86319aa8e71a3860)
PASS restore box A: 1424 cells back to the original … / after the cleanup and a restart box A reads its original
```
`reload-test schematics 3`: `3 reloads, 0 failures, avg 16.01 ms, max 22.37 ms, 0 leaked context(s)`. Idle cost: step
p50 1.09 ms, Kiln Pre p50 0.05 ms (other labs 0.82-0.98 ms step); the save-region hook caches its boxes.

Driver: `tools/lab/lab.sh new build 26070 --save <savegame dir>`, deploy with `--policy any`, start;
after `build-test: READY stop` stop with SIGINT and start; after `READY kill` `kill -9` the server and start; after
`READY stop` again SIGINT and start. Delete `kiln/data/build-test/` to start over.

## Client checklist (needs a joined player)
1. A vanilla client sees Kiln's persisted structures (terrain cells, building-material cells, props) after joining.
2. Live edits (shape, paste, prop) appear without relog; undo removes them again.
3. Building-material cells (128..255) look like the block items' materials; Kiln's material-only air cells next to new
   surfaces texture them as the game's own would (no grey/untextured faces).
4. A Kiln-placed prop is interactable (chest opens for a group with inventory access) and dismantles into its item
   (UsedItem) inside a base.
5. Players' own digging inside a Kiln region outside bases is kept across a restart (expected by design).
6. Teleport to an unloaded area right after a Kiln edit there: no stale terrain on the client.

Seen in a vanilla client (build 1285601) joined to a lab as Visitor: 1 yes (huts A/B/C from earlier
boots, the Kiln chest inside A; the game reports "Sheltered" inside a Kiln hut), 2 yes (live outpost paste, pillar,
pit, beam, chest; undo removed beam and chest), 3 yes (outpost shows the game's log walls with posts, thatch roof
with trim, stone foundation; the client collides with the walls), 6 yes (stone cube written while the player was at
the base 780 m away, visible at once after the teleport, gone after undo). 4 and 5 not testable as Visitor
(`canAccessInventories`/`canEditWorld` false: no prompt at the chest); they need a Friend or Admin login.

## Limits
- The container holds **256 records total**, not 256 extra bases. Kiln reserves **32** for the parts this hook cannot
  count (metadata, settings, entities, weather, etc.; 10–11 observed), about three times the observed need. The
  number of boxes Kiln may add is `max(0, 224 − game entries in this list)`: 208 slots with 16 bases, 96 with 128.
  Unreadable base bounds do not free a slot. If the game already uses the allowance, Kiln adds nothing. This is a
  margin, not a measurement of the final container; Kiln cannot fix an excess created by other writers.
- Kiln first joins adjacent chunks into exact boxes. If there are more than 64 boxes or not enough slots, it also
  tries grouping nearby chunks across gaps. Coarse boxes can save terrain between edits. If necessary it tries
  bigger boxes (below). Among these plans it keeps the most uncovered chunks, preferring fewer records for the same
  coverage. As a last resort it keeps boxes with the most kept chunks first, breaking ties by the lowest `(x,y,z)`
  corner. Each added box shows as one extra Flame Altar, regardless of how many chunks share it.
- If the game's region list cannot take all of Kiln's boxes in a save, that save keeps the game's own regions and
  only the boxes that fit (when its growth fails), or none of Kiln's (when appending faults), and Kiln logs it: the edits
  left out are back in the next save that succeeds, but a restart right after such a save loses them. Failing the save
  instead could stop the world from saving at all.
- Kiln tells the save-region builder's three callers apart by their call sites, which sigdb finds on each game build
  (`build/RetSaveRegionsWorldSave`, `build/RetSaveRegionsBaseZones`, `build/RetSaveRegionsBaseQuery`). On a build
  where the world save's call site is not found, Kiln uses the same filtered, budgeted plan for every caller's list,
  including the base-zone publish step and the entity-in-base query. Known non-save calls do not repeat the omission
  warning; an unidentified call may be a save. Each box is then also a base zone the game's systems and clients use,
  and past 16 zones the game's base areas go wrong. Where only the base-zone or base-query call site is not found, the world save alone
  still gets them. Either way kiln.log has a warning when kiln.build starts, naming the missing names and what Kiln
  does instead, and so does the text of the kiln.caps row `build.persist_callers`: unavailable (`symbol-missing`)
  when every caller gets the boxes, available otherwise. Another mod's hook in front of Kiln's changes the return
  address Kiln sees; Kiln then looks at up to 8 return addresses below it for a known call site. A call it still cannot
  place gets the boxes, as it may be the world save, when another module's code is on the stack or the stack cannot be
  walked (kiln.log names the module once); only a call whose frames are all the game's own gets none. Windows' (or
  Wine's) own modules and the C runtime's, where every thread starts, are not another module: the look ends there.
- The game's voxel writer keeps at most 4,096 stored 16 m chunks per save record and skips the rest, scattered over
  the whole record ([RE notes](../../re/build.md) §12: the writer server `0x83d200` with its 4,096-key array set up at
  `0x83d2f8`, client `0x10b89b0` and `0x10b8aa8`). A base whose zone touches more than 4,096 chunk positions (a side
  over 240 m, which only a mod that enlarges zones makes, or exactly 240 m with a face on the 16 m grid) loses some of
  its terrain at every save, players' own building included; Kiln does not change that. Since 0.2.0-dev.30.9 Kiln
  plans boxes of its own for kept chunks inside such a base.
- The loader checks **two separate byte lengths** in each base record: encoded terrain and encoded water, at most
  **10 MiB each** (not the whole record or the whole save). Kiln plans boxes before either is encoded. It has chunk
  coordinates, not stored block counts, water columns or actual byte sizes, so it uses **512 chunk positions per
  box**, or **1,024** if the normal plans exceed the record budget. Even gaps count toward this cap. At the observed
  ~186 KB for ~174 chunks, those volumes would be about 0.55 MB and 1.1 MB respectively. That leaves roughly a
  ninefold margin even at the larger size, **not a guaranteed byte bound** for unusually dense terrain or water.
  Splitting every nine chunks for a theoretical worst case would need at least 913 records for 8,212 uncovered
  chunks; the whole save would be rejected long before that. The hard record budget takes priority.
- Hosted worlds on a game client: the definitions resolve offline on client build 26404966 (one region file per world
  GUID); not run in a hosted world yet.
- Building blocks are written as cells; the game's own blueprint path (item shape + inventory) is not called.
- A prop placed at a scale collides at its template's own size after a restart (the game's save keeps no scale; Kiln sets
  the drawn scale again, [Prop scale](#prop-scale-since-020-dev3217)). Props are not moved in place.
- At most 4096 cells per axis and 4 M cells per Build call. A schematic can hold whatever fits in one .NET cell array (`Array.MaxLength`); KSCHEM v1 keeps its 32-bit dimensions and packed lengths. This does not enlarge an individual Build call.
- Large areas evict other voxel tiles from the server's cache (the game reloads what it needs near players).

## The contract (dev.27)

Kiln.Build follows [the API contract](../modding/contract.md). Server side only (`[ServerOnly]` on `Build`).

- **Capabilities.** `kiln.build` and its sigdb features `build.read`, `build.write`, `build.persist`, `build.items`,
  `build.zones` (lowered by Kiln.Build when the service is not loaded); the managed row `build.structures` (since
  0.2.0-dev.32.16) for data-pack structures. Every member that needs the service carries
  `[RequiresCapability("kiln.build")]` and throws `KilnUnavailableException` naming it (a `NotSupportedException`, as
  before).
- **Results.** `BuildResult`, `PasteResult` and `PlaceOnceResult` implement `IKilnResult`. `BuildResult.Ok` is
  `!Refused` and `Reason` puts `Refusal` in words (the zone or base altar id included; `Changed` since dev.28); `PasteResult.Reason` is the
  cells' refusal or the count of props that could not be placed; `PlaceOnceResult.Ok` is `Placed || AlreadyPlaced`.
  `UndoResult` stays a count (an undo with nothing to undo is null, as before).
- **Threads.** `[TickThreadOnly]` on everything that touches the world; `Build.Status` and `Available` are
  `[AnyThread]`.
- **Events.** Every edit already posts `BuildEditingEvent` (cancelable) and `BuildEditEvent`.
