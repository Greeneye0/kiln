# Build (Kiln.Build)

## AltarPlacementCheck `1.0.0` — Whether a Flame Altar may stand at a spot, and every reason against it (`Build.CheckAltarPlacement`).
- `Allowed { get; } -> bool?` — False when a reason applies; true when none does and each was judged; null when none was found but some could not be...
- `AltarLimit { get; init; } -> int?` — How many altars the game allows now: its own answer at the world's Flame level, with every mod's change of it.
- `DisplayName { get; } -> string` — The answer as players read it; never null or empty.
- `Limits { get; init; } -> BaseLimits?` — The altar count and limit read (`Build.BaseLimits`); null when they could not be.
- `OverlappingBases { get; init; } -> IReadOnlyList<PlayerBase>?` — The bases whose build zone the new altar's first zone would meet.
- `Placement { get; init; } -> PlacementCheck` — The item, its boxes and the game's zone checks (`Build.CheckPlacement`).
- `Refused { get; init; } -> AltarRefusal` — Every reason that applies; `AltarRefusal.None` when none was found.
- `Shroud { get; init; } -> ShroudReading?` — The shroud reading at the spot (`Queries.ShroudAt`); null when the item is not refused in the shroud or the shroud...
- `Unknown { get; init; } -> AltarRefusal` — The reasons that could not be judged here (the shroud there is not loaded, a count cannot be read ...).

## AltarRefusal `1.0.0` — A reason a Flame Altar may not stand at a spot (`Build.CheckAltarPlacement`).
enum: None, OutsidePlayableArea, NoBuildZone, NpcNoBuildZone, Shroud, Water, AltarLimit

## AltarRefusals `1.0.0` — Names for `AltarRefusal`.
- `static DisplayName(AltarRefusal refusal) -> string` — What players call `refusal`, every reason in it, separated by commas; never null or empty.

## AltarSize `0.2.17` — The build zone of one altar level: the full size of the box an altar of that level lets players build in.
- `AltarSize(int AltarLevel, Vector3 Size)`
- `AltarLevel { get; init; } -> int` — The altar level, 1 to 5 (an altar's upgrades; the game's table has a 0 for "no altar").
- `Size { get; init; } -> Vector3` — The full size in metres on each axis (x, y, z).

## BaseLimits `0.2.17` — How many Flame Altars the world may have and how large their build zones are in this start: the game's own table and the one the game runs with (after every mod's...
- `BaseLimits(int FlameLevel, int CurrentAltars, int OriginalCount, int EffectiveCount, IReadOnlyList<AltarSize> OriginalSizes, IReadOnlyList<AltarSize> EffectiveSizes)`
- `AppliedRules { get; init; } -> IReadOnlyList<string>` — The base rules in this start's table, as `mod:name`, in load order (empty without any, and when Kiln could not write...
- `CurrentAltars { get; init; } -> int` — Flame Altars the world has now (the game's progress count).
- `EffectiveCount { get; init; } -> int` — The count at `FlameLevel` in the table the game runs with.
- `EffectiveCounts { get; init; } -> IReadOnlyList<int>` — The count the game runs with at every Flame level (index = Flame level, from 0).
- `EffectiveSizes { get; init; } -> IReadOnlyList<AltarSize>` — The build-zone sizes the game runs with, altar levels 1 to 5.
- `FlameLevel { get; init; } -> int` — The world's Flame level now.
- `OriginalCount { get; init; } -> int` — The game's own count at `FlameLevel`.
- `OriginalCounts { get; init; } -> IReadOnlyList<int>` — The game's own count at every Flame level (index = Flame level, from 0).
- `OriginalSizes { get; init; } -> IReadOnlyList<AltarSize>` — The game's own build-zone sizes, altar levels 1 to 5.
- `PatchedBy { get; init; } -> IReadOnlyList<string>` — Mods whose own resource patches of the game's balancing table are in this start's table (a mod that changes the...
- `RegistryChanged { get; init; } -> IReadOnlyList<string>` — Values a registry edit changed after the base rules (the registry stage composes on the rules' result and wins), one...

## BlockBreakFlags `0.2.15` — Controlled breaking options.
enum: None, Instant, Drops, WorldBuildings, PlayerTerrain

## BlockBreakOptions `0.2.15` — One exact, loaded cell box, optionally selected by a cell mask.
- `Build { get; init; } -> BuildOptions` — The existing build permissions, actor, journal and label.
- `Damage { get; init; } -> int[]` — Five nonnegative damage values, by hardness (up to 100000).
- `Flags { get; init; } -> BlockBreakFlags` — The break mode and protection choices.
- `Materials { get; init; } -> byte[]` — Raw voxel material ids to include.
- `ProtectedSphere { get; init; } -> BlockBreakSphere?` — Optional sphere.
- `Selection { get; init; } -> bool[]?` — Optional mask in x,y,z order, with exactly the box's cell count.
- `TerrainHealAfter { get; init; } -> TimeSpan` — Forget terrain damage after this inactivity.
- `TerrainHealthScale { get; init; } -> double` — Terrain damage threshold as a multiple of material health.

## BlockBreakResult `0.2.15` — Counts and refusal of a controlled break.
- `BlockBreakResult(BlockRefusal Refusal, ulong Considered, ulong Damaged, ulong Removed, ulong Dropped, ulong ProtectedCells, ulong UnknownCells, ulong UnbreakableCells, ulong ExcludedCells, bool MayHaveChanged, bool Verified, uint BlocksWritten, bool Kept)`
- `BlocksWritten { get; init; } -> uint` — 8x8x8 blocks the writer committed; can be partial after a fault.
- `Considered { get; init; } -> ulong` — Selected cells that were not air.
- `Damaged { get; init; } -> ulong` — Cells whose damage rose.
- `Dropped { get; init; } -> ulong` — How many drops were granted.
- `ExcludedCells { get; init; } -> ulong` — Considered cells left alone by the selection rules: outside the `BlockBreakOptions.ProtectedSphere`, terrain without...
- `Kept { get; init; } -> bool` — The writer reported the touched chunks in Kiln's save regions.
- `MayHaveChanged { get; init; } -> bool` — The writer or damage mutator was entered, so changes may have happened (also after a fault).
- `Ok { get; } -> bool` — True when the break was not refused (`BlockBreakResult.Refusal` is `BlockRefusal.None`).
- `ProtectedCells { get; init; } -> ulong` — Considered cells spared because their provenance is Natural: natural buildings (unless...
- `Reason { get; } -> string?` — Why the break was refused or failed, in words; null when `BlockBreakResult.Ok`.
- `Refusal { get; init; } -> BlockRefusal` — `BlockRefusal.None` when the call went ahead; otherwise why it was refused or failed.
- `Removed { get; init; } -> ulong` — Selected cells read back as air.
- `UnbreakableCells { get; init; } -> ulong` — Considered cells spared because their material is `BlockHardness.Unbreakable`.
- `UnknownCells { get; init; } -> ulong` — Considered cells spared because their material facts are unknown or their provenance is Unknown (buildings only when...
- `Verified { get; init; } -> bool` — The readback behind `Removed` completed (also set when nothing was selected).

## BlockBreakSphere `0.2.15` — Sphere selection with a caller-controlled protection margin and minimum radius.
- `BlockBreakSphere(WorldPosition Center, double Radius, double Margin = 0, double MinimumRadius = 0)`
- `Center { get; init; } -> WorldPosition` — The sphere's centre in world metres.
- `Margin { get; init; } -> double` — The protection margin in metres, zero or more; default 0.
- `MinimumRadius { get; init; } -> double` — Metres, zero or more; default 0.
- `Radius { get; init; } -> double` — The sphere's radius in metres; finite and greater than zero, or the call is refused as `BlockRefusal.InvalidArgument`.

## BlockHardness `0.2.15` — The material's mining hardness class.
enum: Soft, SlightlyHard, ModeratelyHard, Hard, VeryHard, Unbreakable

## BlockInfo `0.2.15` — Loaded cell facts.
- `BlockInfo(BuildBlockKind Kind, byte Material, byte Fill, BlockProvenance Provenance, BlockHardness? Hardness, int? Health, int? Damage, WorldPosition Center)`
- `Center { get; init; } -> WorldPosition` — The centre of the cell in world metres.
- `Damage { get; init; } -> int?` — The cell's current damage, 0-255.
- `Fill { get; init; } -> byte` — The raw fill byte.
- `Hardness { get; init; } -> BlockHardness?` — The material's mining hardness class; null when unknown (never guessed) or for an air cell.
- `Health { get; init; } -> int?` — The material's raw health points from its config, not scaled by damage; null when unknown or for an air cell.
- `Kind { get; init; } -> BuildBlockKind` — What occupies the cell: air, terrain or a building block.
- `Material { get; init; } -> byte` — The raw voxel material id.
- `Provenance { get; init; } -> BlockProvenance` — Comparison with the shipped world: `BlockProvenance.Natural`, `BlockProvenance.PlayerPlaced` or...

## BlockProvenance `0.2.15` — Comparison with the shipped world, not ownership or execution side.
enum: Unknown, PlayerPlaced, Natural

## BlockQueryResult `0.2.15` — A successful query may have no hit.
- `BlockQueryResult(BlockInfo? Info, BlockRefusal Refusal)`
- `Found { get; } -> bool` — True when the query hit a cell: `BlockQueryResult.Info` is not null.
- `Info { get; init; } -> BlockInfo?` — The facts of the cell that was read or hit; null when a query that ran found nothing (a clear line), or when it was...
- `Ok { get; } -> bool` — True when the query ran (`BlockQueryResult.Refusal` is `BlockRefusal.None`), whether or not it found a cell.
- `Reason { get; } -> string?` — Why the query was refused, in words; null when `BlockQueryResult.Ok`.
- `Refusal { get; init; } -> BlockRefusal` — `BlockRefusal.None` when the query ran, even with no hit; otherwise why it did not.

## BlockRefusal `0.2.15` — A block operation's explicit refusal.
enum: None, SymbolMissing, ServiceMissing, ServiceOlder, WrongSide, Offline, NoSession, InvalidArgument, WrongThread, NotLoaded, Zone, Base, Faulted, Unverified, Canceled, DamageMapFull, DropFailed `0.2.47`

## Build — Changes the world the way the game saves and replicates it, so vanilla clients see the result: voxel cells (terrain and building blocks), shape edits (dig, add...
- `static Add(BuildShape shape, byte material, BuildOptions? options = null) -> Task<BuildResult>` — Fills the shape with `material` (a voxel material id, e.g. from `Build.MaterialOf`).
- `static ApplyPatches(BuildPatchSet set, int maxBlocks, BuildOptions? options = null) -> BuildPatchProgress` `0.2.46` — Applies the next blocks of a `BuildPatchSet`, at most `maxBlocks`, in one native call.
- `static ApplySite(SchematicSitePlan plan) -> SchematicSiteResult` `0.2.63` — Apply the confirmed server preview as one reversible edit.
- `static Available { get; } -> bool` — True when kiln.build runs on this game build (capability `kiln.build`).
- `static BaseLimits { get; } -> BaseLimits?` `0.2.17` — How many Flame Altars the world may have now and how large their build zones are: the game's own numbers and the...
- `static Bases { get; } -> IReadOnlyList<PlayerBase>` — Player bases (the game's base build zones, rebuilt every step).
- `static BeginTransaction(BuildOptions? options = null) -> BuildTransaction` `0.2.44` — Opens an explicit transaction.
- `static BlockAt(WorldPosition position) -> BlockQueryResult` `0.2.15` — Reads a loaded cell on the server tick.
- `static BoxAround(WorldPosition center, double halfX, double halfY, double halfZ) -> CellBox` — The cells covering `center` +/- half extents (metres).
- `static BoxBetween(WorldPosition a, WorldPosition b) -> CellBox` — The cells covering the box between two world positions.
- `static BreakBox(CellBox box, BlockBreakOptions? options = null) -> BlockBreakResult` `0.2.15` — Breaks selected cells in an exact box of at most 4096 loaded cells.
- `static CellOf(WorldPosition p) -> CellPos` — The cell that contains a world position.
- `static CenterOf(CellPos c) -> WorldPosition` — World position of a cell's centre.
- `static CheckAltarPlacement(WorldPosition position, Quaternion rotation = default(Quaternion), string? item = null) -> AltarPlacementCheck` `1.0.0` — Places nothing: says whether a Flame Altar may stand at `position` turned by `rotation`, with every reason against it.
- `static CheckPlacement(string item, WorldPosition position, Quaternion rotation) -> PlacementCheck` `0.2.45` — Places nothing: checks `item` at `position` turned by `rotation` the way the game's build cursor checks it, with the...
- `static CheckPlacementZones(WorldPosition noBuildMin, WorldPosition noBuildMax, WorldPosition boundsMin, WorldPosition boundsMax) -> PlacementZones` `0.2.45` — The game's own placement-zone checks for a box, the two its build cursor runs before it places an item: the world's...
- `static CheckUndo(long id, BuildHistoryOptions options) -> UndoCheckResult` `1.0.0` — Whether the undo of the entry `id` (or its redo, when it is on the redo list) would be refused now, asked as the run...
- `static ConfigureHistory(BuildHistoryDepth depth, string? owner = null) -> void` `0.2.44` — Sets one owner's combined retention bounds, evicting oldest entries immediately.
- `static ConfigureJobs(BuildJobSettings settings) -> void` `0.2.44` — Changes the server-wide slice budget and tick-rate pause threshold.
- `static CornerOf(CellPos c) -> WorldPosition` — World position of a cell's low corner.
- `static Dig(BuildShape shape, BuildOptions? options = null) -> Task<BuildResult>` — Removes terrain and blocks inside the shape (a smooth one-cell edge).
- `static FindWall(WorldPosition from, WorldPosition to, FindWallFlags flags = FindWallFlags.None) -> BlockQueryResult` `0.2.15` — Finds the first crossed building cell within 64 metres, optionally terrain.
- `static Flatten(BuildShape shape, double levelY, byte material = 0, BuildOptions? options = null) -> Task<BuildResult>` — Levels the shape's footprint to `levelY` metres: solid below (each column's own material, or `material`), air above...
- `static ForgetPlaced(string key) -> bool` — Forgets a PlaceOnce record (the next PlaceOnce with that key places again).
- `static ForgetStructure(string id) -> bool` `0.2.44` — Forgets the once-per-world record of the data-pack structure `id` in this world (its mod's `Build.ForgetPlaced`): it...
- `static Grid { get; } -> VoxelGrid?` — The voxel grid's geometry (tick thread; null before the world runs).
- `static History(string? owner = null) -> IReadOnlyList<JournalInfo>` — The session journal, newest first (all owners, or one owner from `Build.JournalOwner`).
- `static HistoryDepth(string? owner = null) -> BuildHistoryDepth` `0.2.44` — Gets an owner's combined undo/redo retention limits.
- `static IsLoaded(CellBox box) -> bool` — Whether every voxel tile under the box is loaded.
- `static JobsAvailable { get; } -> bool` `0.2.44` — Whether sliced managed jobs can run.
- `static JobSettings { get; } -> BuildJobSettings` `0.2.44` — The shared server job budget.
- `static JournalOwner(BuildOptions? options = null) -> string` — The owner of edits with these options.
- `static Keep(CellBox box) -> void` — Adds a box to Kiln's save regions: the game then saves every terrain change there, players' digging included (as...
- `static KeptChunks() -> IReadOnlyList<KeptChunk>` `0.2.60` — A snapshot of the 16 m chunks Kiln keeps in its save regions: the chunks its own edits touched (unless...
- `static Load(CellBox box, TimeSpan? timeout = null) -> Task<bool>` — Waits (on the tick thread) until the tiles under the box are loaded.
- `static LootOf(EntityId entity) -> PropLootState?` `1.0.0` — The random loot of a container (a loot chest, a barrel, a creature's remains): the node it rolls from and whether it...
- `static MaterialOf(uint itemId) -> byte` — The voxel material a building-material item places ("Stone Block" ...), 0 when none.
- `static Paint(BuildShape shape, byte material, BuildOptions? options = null) -> Task<BuildResult>` — Gives every non-air cell inside `material`, keeping its fill.
- `static PatchesAvailable { get; } -> bool` `0.2.46` — Whether `Build.ApplyPatches` and `Build.StartPatchJob` can run: capability `build.patches` (kiln.build's block...
- `static PlacedOnce { get; } -> IReadOnlyList<PlaceOnceRecord>` — The calling mod's PlaceOnce records in this world.
- `static PlacementAvailable { get; } -> bool` `0.2.45` — True when `Build.CheckPlacementZones` and `Build.CheckPlacement` work here (`Build.PlacementCapability`).
- `const PlacementCapability = "build.placement" -> string` `0.2.45` — The capability of `Build.CheckPlacementZones` and `Build.CheckPlacement`: the game's no-build query and...
- `static PlaceOnce(string key, Schematic schematic, WorldPosition at, PasteOptions? options = null) -> Task<PlaceOnceResult>` — Pastes `schematic` at `at` unless the calling mod already placed `key` in this world.
- `static PlaceOnce(string key, Func<Task<bool>> edit) -> Task<PlaceOnceResult>` — Runs `edit` (any Kiln.Build edits; return true when it worked) unless the calling mod already placed `key` in this...
- `static PlaceProp(Guid template, WorldPosition position, Quaternion? rotation = null, uint itemId = 0, BuildOptions? options = null) -> EntityId` — Places a prop by the GUID of its template; see `Build.PlaceProp`.
- `static PlaceProp(string template, WorldPosition position, Quaternion? rotation = null, uint itemId = 0, BuildOptions? options = null) -> EntityId` — Places a prop the way the game's building helper does (CurrentTransform, DisableRandomLootOnDestroy, UsedItem).
- `static PlaceStructure(string id, PlaceStructureOptions? options = null) -> Task<StructureResult>` `0.2.44` — Places the data-pack structure `id` (`<mod>:<name>`, any placement kind) as its mod: once per world (its mod's...
- `static PlanSite(Schematic schematic, CellPos target, SchematicSiteOptions options) -> SchematicSitePlan` `0.2.63` — Preview an anchored site against the current server world.
- `static Prop(EntityId entity) -> PlacedProp?` — The prop's template, transform and UsedItem; null when it does not exist.
- `static PropBounds(EntityId entity) -> PropGeometry?` `0.2.61` — A prop's model extent and whether it draws anything, read on the server world's step (a host's too).
- `static PropColliderBounds(EntityId entity) -> PropGeometry?` `0.2.63` — Measure the authored collision shapes of a prop and its loaded children in world metres, including on dedicated servers.
- `static Props(CellBox box, PropFilter filter = PropFilter.Placed) -> IReadOnlyList<PlacedProp>` — Props inside a cell box (positions within its world-space bounds).
- `static Props(WorldPosition min, WorldPosition max, PropFilter filter = PropFilter.Placed) -> IReadOnlyList<PlacedProp>` — Props whose position lies in the box between `min` and `max`, nearest to its centre first.
- `static PropScaleAvailable { get; } -> bool` `0.2.45` — Whether props can be placed at a scale (`BuildOptions.Scale`; capability `build.prop_scale`): kiln.build checked its...
- `static PropsOverlapping(WorldPosition min, WorldPosition max, PropExtent extent = PropExtent.Model, PropFilter filter = PropFilter.Placed) -> PropOverlap` `0.2.61` — The props of `filter` whose `extent` meets the closed box between `min` and `max` (corners in any order), read on...
- `static RaiseStructureEvent(string name, PlaceStructureOptions? options = null) -> Task<IReadOnlyList<StructureResult>>` `0.2.44` — Raises the structure event `name` (ignoring case): places every data-pack structure whose rule says...
- `static RaycastProps(WorldPosition from, WorldPosition to, PropExtent extent = PropExtent.Collider, PropFilter filter = PropFilter.Static) -> PropRayResult` `1.0.0` — The props of `filter` that the straight line from `from` to `to` meets, nearest first, read on the server world's...
- `static Read(CellBox box) -> Voxel[]` — Reads the cells of a box (x fastest).
- `static ReadAsync(CellBox box, TimeSpan? timeout = null) -> Task<Voxel[]>` — Loads the tiles, then reads.
- `static ReadCell(CellPos c) -> Voxel` — One cell.
- `static ReadInto(CellBox box, Span<Voxel> cells) -> bool` `0.2.46` — Reads the cells of a box (x fastest) into the caller's buffer, which needs room for `CellBox.Count` cells (more is...
- `static Redo(string? owner = null, TimeSpan? timeout = null) -> Task<UndoResult?>` `0.2.44` — Reapplies only changes an undo actually restored, and only where those values/prop identities still match.
- `static RedoHistory(string? owner = null) -> IReadOnlyList<JournalInfo>` `0.2.44` — Redo history in application order, next first.
- `static RedoWith(string? owner, TimeSpan? timeout, BuildHistoryOptions options) -> Task<UndoResult?>` `1.0.0` — `Build.Redo` as `options` say; see `Build.UndoWith`.
- `static Release(CellBox box) -> long` — Forgets the save regions inside a box: their terrain reverts at the next restart unless a base covers it.
- `static ReleaseWith(CellBox box, BuildOptions options) -> BuildReleaseResult` `1.0.0` — `Build.Release` that can ask protected zones first: with `BuildFlags.RespectZones` set, a zone that denies...
- `static RemoveProp(EntityId entity, BuildOptions? options = null) -> bool` — Removes a prop (any static entity; never creatures, villagers or players).
- `static Replace(BuildShape shape, byte from, byte to, BuildOptions? options = null) -> Task<BuildResult>` — Cells of material `from` inside become `to`.
- `static ShapeBox(ShapeOp op, BuildShape shape, double levelY = NaN) -> CellBox` — The cells a shape edit touches.
- `static Smooth(BuildShape shape, float strength = 0.5, int passes = 2, BuildOptions? options = null) -> Task<BuildResult>` — Blurs the surface inside the shape (`strength` 0..1 per pass, 1..8 passes).
- `static Snapshot(CellBox box) -> BuildSnapshot` `0.2.46` — Reads a box on the tick into an immutable `BuildSnapshot` that any thread may read.
- `static StartJob(CellBox box, Func<CellPos, Voxel, Voxel> edit, BuildOptions? options = null) -> BuildJob` `0.2.44` — Queues a cell transform.
- `static StartPatchJob(BuildPatchSet set, BuildOptions? options = null) -> BuildJob` `0.2.46` — Queues a job that applies a `BuildPatchSet`: like `Build.StartJob`, on the jobs' shared budget (`Build.JobSettings`...
- `static Status { get; } -> BuildStatus?` — kiln.build's state (any thread).
- `static Structures { get; } -> IReadOnlyList<PackStructure>` `0.2.44` — Every structure of the loaded mods' data packs (the `"structures"` sections of their content/*.json), in pack order...
- `static StructuresAvailable { get; } -> bool` `0.2.44` — Data-pack structures can be placed here (capability `build.structures`: kiln.build with its writes and save regions...
- `static Surface(CellBox box, BuildSurfaceMask mask, int faceBudget = 50000) -> BuildSurface` `0.2.44` — Reads faces of masked cells plus their immediate neighbours, on the server tick.
- `static SurfaceAsync(CellBox box, BuildSurfaceMask mask, int faceBudget = 50000, TimeSpan? timeout = null) -> Task<BuildSurface>` `0.2.44` — Waits for the box and its immediate neighbour slabs with one shared timeout, then calls Surface.
- `static SurfaceAvailable { get; } -> bool` `0.2.44` — The read-only surface extractor and build.read are available.
- `static TemplateOf(uint itemId) -> Guid?` — The template a prop item places, or null.
- `static TransactionsAvailable { get; } -> bool` `0.2.44` — Whether the managed transaction/redo API is present (kiln.build must also support the underlying edits).
- `static TryRead(CellBox box, out Voxel[] cells) -> bool` — Reads the cells of a box; false (cells still filled from what is loaded) when a tile is missing.
- `static TryRemoveProp(EntityId entity, BuildOptions? options = null) -> PropRemoveResult` `0.2.46` — Removes a prop as `Build.RemoveProp` does, and says why when it does not: no such prop, a `BuildEditingEvent`...
- `static Undo(string? owner = null, TimeSpan? timeout = null) -> Task<UndoResult?>` — Reverts the newest entry of the calling mod, the supplied owner, or anyone ("*").
- `static UndoEntry(long id, TimeSpan? timeout = null) -> Task<UndoResult?>` — Reverts a journal entry by id.
- `static UndoEntryWith(long id, TimeSpan? timeout, BuildHistoryOptions options) -> Task<UndoResult?>` `1.0.0` — `Build.UndoEntry` as `options` say; see `Build.UndoWith`.
- `static UndoWith(string? owner, TimeSpan? timeout, BuildHistoryOptions options) -> Task<UndoResult?>` `1.0.0` — `Build.Undo` as `options` say: asking protected zones and player bases first, and stopped by their token.
- `static WasPlaced(string key) -> bool` — Whether the calling mod placed `key` in this world.
- `static Write(CellBox box, ReadOnlySpan<Voxel> cells, BuildOptions? options = null, ReadOnlySpan<bool> mask = default(ReadOnlySpan<bool>)) -> BuildResult` — Writes exact cells (x fastest) through the game's block writer.
- `static WriteAsync(CellBox box, Voxel[] cells, BuildOptions? options = null, bool[]? mask = null) -> Task<BuildResult>` — Loads the tiles, then `Build.Write`s.
- `static WriteIfUnchanged(CellBox box, ReadOnlySpan<Voxel> cells, ReadOnlySpan<Voxel> expected, BuildOptions? options = null, ReadOnlySpan<bool> mask = default(ReadOnlySpan<bool>)) -> BuildResult` `0.2.3` — A compare-and-write: `Build.Write`s `cells` only if the world still holds `expected` when the edit commits, which is...

## BuildBlockKind `0.2.15` — What occupies a voxel cell.
enum: Air, Terrain, Building

## BuildCommands — The `/build` command tree (admins only; permission node `kiln.command.build`).
- `static Register() -> CommandRegistration` — Asks for `/build` on behalf of the calling mod.
- `static SchematicDirectory { get; } -> string` — Where `/build capture` and `/build paste` keep schematics.
- `static SchematicPath(string name) -> string` — The path of a schematic by name (letters, digits, `- _ .`).

## BuildEditEvent — Posted after a Kiln edit changed the world (or was refused by the world: zone, base, not loaded; or `Build.WriteIfUnchanged` found the cells changed).
- `Actor { get; } -> EntityId` — The player the edit was for, or none (Kiln itself).
- `Box { get; } -> CellBox` — The cells the edit covered (props: the cell of the prop's position).
- `Changed { get; } -> bool` — True when cells changed (`BuildResult.Changed`), the edit placed or removed props, or (kind `BuildEditKind.State`...
- `ChangedCells { get; } -> CellBox` `1.0.0` — The cells the edit changed, so a mod that counts or watches blocks looks only there.
- `ChangedCellsExact { get; } -> bool` `1.0.0` — True when `BuildEditEvent.ChangedCells` is the smallest box; false when it may hold cells that did not change.
- `JournalId { get; } -> long` — The journal entry (0 = not journaled).
- `Kind { get; } -> BuildEditKind` — What kind of edit it was.
- `Label { get; } -> string?` — The label of the edit (`BuildOptions.Label`); null when it has none.
- `Origin { get; } -> string` — The mod that asked for it.
- `PropsPlaced { get; } -> IReadOnlyList<EntityId>` — The props the edit placed.
- `PropsRemoved { get; } -> IReadOnlyList<EntityId>` — The props the edit removed.
- `Result { get; } -> BuildResult?` — The voxel part (null for prop-only edits).
- `ReversedId { get; } -> long` `1.0.0` — For `BuildEditKind.Undo` and `BuildEditKind.Redo`, the history entry that was undone or redone (`JournalInfo.Id`...

## BuildEditingEvent — Posted before a Kiln edit (managed API, schematics, commands) changes the world.
- `Actor { get; } -> EntityId` — The player the edit is for, or none (Kiln itself).
- `Box { get; } -> CellBox` — The cells the edit may change (props: the cell of the prop's position).
- `Kind { get; } -> BuildEditKind` — What kind of edit is about to run.
- `Label { get; } -> string?` — The label of the edit (`BuildOptions.Label`); null when it has none.
- `Origin { get; } -> string` — The mod that asked for it.

## BuildEditKind — What a Kiln edit is.
enum: Write, Dig, Add, Flatten, Smooth, Paint, Replace, Paste, PlaceProp, RemoveProp, Undo, Transaction `0.2.44`, Redo `0.2.44`, Water `0.2.45`, State `0.2.45`

## BuildEventCells `1.0.0` — The cells of a building action of the game.
- `static ChangedCells(this BuildEvent e) -> CellBox?` — `BuildEvent.ChangedBox` in cells: the box a mod that counts or watches blocks has to look at.
- `static ChangedCellsReason(this BuildEvent e) -> string` — Why `BuildEventCells.ChangedCells` is null: `BuildEvent.ChangedBoxReason`, or that the server world's grid could not...

## BuildException — An edit Kiln could not run at all (service unavailable, bad box, engine fault).
- `BuildException(string message, int code = 0)`
- `Code { get; } -> int` — The kiln.build result code behind the failure; 0 when the exception did not come from one.

## BuildFaceDirection `0.2.44` — Outward direction from a selected cell.
enum: NegativeX, PositiveX, NegativeY, PositiveY, NegativeZ, PositiveZ

## BuildFlags — How a Kiln edit may act.
enum: None, RespectZones, InBases, AllowAltars, Unloaded, DryRun, Transient, GameSave `0.2.34`

## BuildHistoryDepth `0.2.44` — Per-owner bounds across undo and redo combined.
- `Cells { get; init; } -> long` — Maximum recorded cells (default 24 Mi cells).
- `DisplayName { get; } -> string` — Never-null human-readable name.
- `Entries { get; init; } -> int` — Maximum entries (default 64).

## BuildHistoryOptions `1.0.0` — How one undo or redo goes: `Build.UndoWith`, `Build.RedoWith`, `Build.UndoEntryWith` and `Build.CheckUndo`.
- `Actor { get; init; } -> EntityId` — The player it is for: whom `BuildHistoryOptions.RespectZones` asks the zones about.
- `BasePermission { get; init; } -> Func<PlayerBase, bool>?` — Asked for every player base a part of the reversal touches, as `WaterOptions.BasePermission`: false refuses with...
- `CancellationToken { get; init; } -> CancellationToken` — Stops the reversal between two steps, on the tick.
- `CellsPerTick { get; init; } -> int?` — This call's own pace in cells a tick, with the meaning and the check of `BuildOptions.CellsPerTick`.
- `DisplayName { get; } -> string` — What the options ask for, never null or empty.
- `MillisecondsPerTick { get; init; } -> double?` — This call's own time a tick in milliseconds, checked between slices, with the meaning and the check of...
- `RespectZones { get; init; } -> bool` — Ask protected zones (`Gameplay.Protect`) about everything the reversal would write, as an edit with...

## BuildJob `0.2.44` — A sliced cell edit.
- `Cancel() -> void` — Requests compare-and-write rollback on subsequent ticks; idempotent.
- `Completed { get; } -> Task<BuildJobResult>` — Terminal outcome; failures are returned with a Reason, not thrown.
- `DisplayName { get; } -> string` — Never-null label of the edit.
- `Hold() -> IDisposable` `0.2.46` — Keeps the job open after its cells are written, so calls the caller makes with `BuildJob.Options` on later ticks...
- `Options { get; } -> BuildOptions` — Explicit options for additional Build calls (including props and pastes) to join this job.
- `Progress { get; } -> BuildJobProgress` — Latest immutable progress snapshot.

## BuildJobProgress `0.2.44` — A job progress snapshot.
- `BuildJobProgress(long TotalCells, long CellsProcessed, long CellsChanged, BuildJobState State, string Reason)`
- `CellsChanged { get; init; } -> long` — Cells changed by slices that returned a result; a throwing partial native write is not counted.
- `CellsProcessed { get; init; } -> long` — Cells in completed slices before rollback.
- `DisplayName { get; } -> string` — Never-null UI name.
- `NotUndoable { get; init; } -> bool` — Known when the job starts: it can record more cells than its owner's history keeps (or the owner keeps no history)...
- `NotUndoableReason { get; init; } -> string` — Why `BuildJobProgress.NotUndoable` is set; empty otherwise.
- `Reason { get; init; } -> string` — Why waiting/paused/rolling back; empty otherwise.
- `State { get; init; } -> BuildJobState` — Current state.
- `TotalCells { get; init; } -> long` — Selection size.

## BuildJobResult `0.2.44` — The terminal outcome, also for a failed kernel or tile timeout (Completed never faults).
- `BuildJobResult(bool Succeeded, bool Canceled, bool RollbackComplete, long JournalId, string Reason)`
- `Canceled { get; init; } -> bool` — Cancel was requested (also on mod unload).
- `CellsChanged { get; init; } -> long` `1.0.0` — How much the job wrote before it ended: `BuildJobProgress.CellsChanged` at that point (a throwing partial native...
- `DisplayName { get; } -> string` — Never-null outcome name.
- `JournalId { get; init; } -> long` — Successful edit id, or the partial edit retained after an incomplete rollback.
- `NotUndoable { get; init; } -> bool` — Same as `BuildJobProgress.NotUndoable`, decided when the job started.
- `NotUndoableReason { get; init; } -> string` — Why `BuildJobResult.NotUndoable` is set; empty otherwise.
- `Reason { get; init; } -> string` — Empty on success, otherwise a refusal/failure reason.
- `RollbackComplete { get; init; } -> bool` — No conflict or failure prevented rollback; true for success too.
- `Succeeded { get; init; } -> bool` — Every slice was verified.

## BuildJobSettings `0.2.44` — One server-wide job budget, shared by every mod and job.
- `CellsPerTick { get; init; } -> int` — Maximum cells processed (including rollback) each tick.
- `DisplayName { get; } -> string` — Never-null UI name.
- `HistoryCells { get; init; } -> long` — Server-wide bound on recorded history cells across every owner (undo and redo), on top of each owner's...
- `MinimumTicksPerSecond { get; init; } -> double` — Pause writes/rollback when the observed tick rate is below this.

## BuildJobState `0.2.44` — A job's current state.
enum: Waiting, Running, Paused, RollingBack, Completed

## BuildOptions — Optional settings of an edit.
- `Actor { get; init; } -> EntityId` — The player the edit is for (zones with `BuildFlags.RespectZones`, journal owner, events); none = Kiln itself.
- `CellsPerTick { get; init; } -> int?` `0.2.46` — Jobs only (`Build.StartJob`, `Build.StartPatchJob`): this job's own pace, in cells a tick.
- `static Default { get; } -> BuildOptions` — The options a call uses when it is given none: no flags, no actor, journaled, the default load timeout and no label.
- `Flags { get; init; } -> BuildFlags` — How the edit may act (`BuildFlags`).
- `Journal { get; init; } -> bool` — Record the edit in the session journal so `Build.Undo` can revert it.
- `KeepFilledContainers { get; init; } -> bool` `0.2.46` — Props only: never destroy items with a prop.
- `Label { get; init; } -> string?` — Shown in the journal and events ("paste outpost", "/build dig").
- `LoadTimeout { get; init; } -> TimeSpan` — How long an async edit waits for the voxel tiles to stream in.
- `Loot { get; init; } -> PropLoot` `1.0.0` — Props only: the loot a container prop gives (`PropLoot`).
- `LootNode { get; init; } -> uint` `1.0.0` — With `PropLoot.Fresh`: the loot node the container rolls from (0, the default: that of the nearest loaded spawner).
- `MillisecondsPerTick { get; init; } -> double?` `0.2.46` — Jobs only (`Build.StartJob`, `Build.StartPatchJob`): this job's own time a tick, in milliseconds, kernel calls included.
- `Scale { get; init; } -> float?` `0.2.45` — Props only (`Build.PlaceProp`): the prop's absolute scale, one uniform factor, the value `PlacedProp.Scale` reads...
- `Transaction { get; init; } -> BuildTransaction?` `0.2.44` — Explicit journal group; null keeps one entry per call.

## BuildPatchProgress `0.2.46` — Where a `BuildPatchSet` stands: what `Build.ApplyPatches` returns after each call, and `BuildPatchSet.Progress`.
- `BlocksApplied { get; } -> int` — Blocks applied so far (read, set, committed when a cell changed, read back).
- `BlocksLeft { get; } -> int` — Blocks still to apply.
- `CellsChanged { get; } -> long` — Cells changed in applied blocks so far, using the intended changes if read-back failed.
- `CellsKept { get; } -> long` — Cells added with an expected value that the world no longer held when their block committed, so they were left as...
- `DisplayName { get; } -> string` — Never-null UI name.
- `Done { get; } -> bool` — The set is applied: no block is left.
- `Reason { get; } -> string` — Why the last call stopped short, in words: its refusal, or the tiles it waits for; empty otherwise.
- `Refusal { get; } -> BuildRefusal` — Why the last call wrote nothing: `BuildRefusal.Zone` or `BuildRefusal.Base` (a block's changed cells; nothing of the...
- `Refused { get; } -> bool` — True when the last call was refused (`BuildPatchProgress.Refusal` is not `BuildRefusal.None`).
- `Verified { get; } -> bool` — Every block applied so far read back as it was written.
- `Waiting { get; } -> bool` — The last call stopped at a block whose voxel tiles are not loaded; they are asked for (they arrive within a few...

## BuildPatchSet `0.2.46` — Cell changes prepared ahead (on any thread), binned into the engine's commit blocks, for `Build.ApplyPatches` or `Build.StartPatchJob`.
- `BuildPatchSet(VoxelGrid grid)` — An empty set for the blocks of `grid` (`Build.Grid`; its `VoxelGrid.BlockEdge` bins the cells).
- `Add(CellBox box, ReadOnlySpan<Voxel> after, ReadOnlySpan<Voxel> expected = default(ReadOnlySpan<Voxel>), ReadOnlySpan<bool> mask = default(ReadOnlySpan<bool>)) -> void` — The cells of a box, in the box's order (x fastest): `after`, each only while the world still holds its `expected`...
- `Add(CellPos cell, Voxel after, Voxel? expected = null) -> void` — One cell: `after`, or, with `expected`, `after` only while the world still holds `expected` when its block commits.
- `BlockEdge { get; } -> int` — The commit block's edge in cells that the set bins into (the grid's `VoxelGrid.BlockEdge`).
- `Blocks { get; } -> int` — The blocks that hold a cell of the set.
- `Bounds { get; } -> CellBox` — The smallest box holding every cell of the set; empty (all zero) for an empty set.
- `Cells { get; } -> long` — The cells the set holds.
- `DisplayName { get; } -> string` — Never-null UI name.
- `Progress { get; } -> BuildPatchProgress` — The totals of the applies so far (every `Build.ApplyPatches` call, or the patch job's slices).

## BuildRefusal — Why an edit changed nothing.
enum: None, Zone, Base, NotLoaded, DryRun, Canceled, Changed `0.2.3`

## BuildReleaseResult `1.0.0` — What `Build.ReleaseWith` did.
- `BuildReleaseResult(CellBox Box, long Chunks, BuildRefusal Refusal, uint Zone)`
- `Box { get; init; } -> CellBox` — The cells the call named.
- `Chunks { get; init; } -> long` — The 16 m chunks released.
- `DisplayName { get; } -> string` — The kept terrain that was asked about; never null or empty.
- `Ok { get; } -> bool` — It was not refused: the chunks were released, or it was a dry run.
- `Reason { get; } -> string?` — Why nothing was released, in words; null when `BuildReleaseResult.Ok`.
- `Refusal { get; init; } -> BuildRefusal` — Why nothing was released; `BuildRefusal.None` when it was not refused.
- `Zone { get; init; } -> uint` — The denying zone (`BuildRefusal.Zone`); `UInt32.MaxValue` when the zones could not be checked.

## BuildResult — What an edit did.
- `BuildResult(long CellsChanged, int BlocksWritten, bool Verified, bool Kept, CellBox Box, double Milliseconds, BuildRefusal Refusal = BuildRefusal.None, uint Zone = 0)`
- `BlocksWritten { get; init; } -> int` — 8x8x8 blocks the engine committed.
- `Box { get; init; } -> CellBox` — The cells the edit covered.
- `CellsChanged { get; init; } -> long` — Cells whose value changed.
- `Changed { get; } -> bool` — True when cells changed and the edit was not refused or a dry run (`BuildResult.CellsChanged` is above zero and...
- `Kept { get; init; } -> bool` — The touched chunks are in Kiln's save regions (the game saves them).
- `Milliseconds { get; init; } -> double` — The time the engine's writer took, in milliseconds.
- `Ok { get; } -> bool` `0.2.2` — The edit was not refused (`BuildResult.Refused` is false): it ran, or was a dry run.
- `Reason { get; } -> string?` `0.2.2` — Why the edit was refused, in words (`BuildResult.Refusal` is the code); null when `BuildResult.Ok`.
- `Refusal { get; init; } -> BuildRefusal` — Why the edit changed nothing; `BuildRefusal.None` when it was not refused.
- `Refused { get; } -> bool` — True when the edit was refused: `BuildResult.Refusal` is anything but `BuildRefusal.None` or `BuildRefusal.DryRun`.
- `Verified { get; init; } -> bool` — The cells read back equal to what was written.
- `Zone { get; init; } -> uint` — The denying zone (`BuildRefusal.Zone`) or base altar (`BuildRefusal.Base`).

## BuildShape — A region for shape edits, in world metres.
- `BuildShape()`
- `BuildShape(ShapeKind Kind, WorldPosition Center, Vector3 Half)`
- `static Box(WorldPosition center, double halfX, double halfY, double halfZ) -> BuildShape` — A box around `center` with these half extents (metres).
- `Center { get; init; } -> WorldPosition` — The centre of the shape in world metres.
- `static Cylinder(WorldPosition center, double radius, double halfHeight) -> BuildShape` — A vertical cylinder around `center` with this radius and half height (metres).
- `Half { get; init; } -> Vector3` — Box: half extents.
- `Kind { get; init; } -> ShapeKind` — The geometry of the shape.
- `static Sphere(WorldPosition center, double radius) -> BuildShape` — A sphere around `center` with this radius (metres).

## BuildSnapshot `0.2.46` — The cells of a box as they were when `Build.Snapshot` read them on the tick.
- `At(CellPos cell) -> Voxel` — The cell at `cell` (cell coordinates, inside `BuildSnapshot.Box`).
- `Box { get; } -> CellBox` — The box read.
- `Cells { get; } -> ReadOnlySpan<Voxel>` — The cells, in the box's order (x fastest).
- `CopyTo(Span<Voxel> destination) -> void` — Copies the cells (the box's order) to the start of `destination`, which needs room for all of them.
- `DisplayName { get; } -> string` — Never-null UI name.
- `Expected(CellBox box) -> Voxel[]` — A new array of the cells of `box` (inside `BuildSnapshot.Box`), in its order: the expected values of a...
- `Grid { get; } -> VoxelGrid` — The grid the cells belong to (its `VoxelGrid.BlockEdge` is what a `BuildPatchSet` made from it bins into).

## BuildStatus — kiln.build's state (any thread).
- `BuildStatus(bool Read, bool Write, bool Props, bool World, bool Persist, ulong Reads, ulong Writes, ulong CellsRead, ulong CellsWritten, ulong BlocksWritten, ulong PropsPlaced, ulong PropsRemoved, ulong Refused, ulong KeptChunks, ulong SavesSeen, string Detail)`
- `BlocksWritten { get; init; } -> ulong` — 8x8x8 blocks committed since kiln.build started.
- `CellsRead { get; init; } -> ulong` — Cells read since kiln.build started.
- `CellsWritten { get; init; } -> ulong` — Cells whose value a write changed since kiln.build started.
- `Detail { get; init; } -> string` — A note on why something is off, in words (for example that the voxel world is not initialized yet).
- `KeptChunks { get; init; } -> ulong` — The 16 m chunks in Kiln's save regions.
- `Persist { get; init; } -> bool` — Kiln's save regions are hooked into the game's save, so Kiln's edits are saved.
- `Props { get; init; } -> bool` — Prop placement works on this build.
- `PropsPlaced { get; init; } -> ulong` — Props placed since kiln.build started.
- `PropsRemoved { get; init; } -> ulong` — Props removed since kiln.build started.
- `Read { get; init; } -> bool` — Voxel reads work on this build.
- `Reads { get; init; } -> ulong` — Voxel reads served since kiln.build started.
- `Refused { get; init; } -> ulong` — Edits and prop placements that were refused or failed since kiln.build started.
- `SavesSeen { get; init; } -> ulong` — World saves whose region list Kiln extended.
- `World { get; init; } -> bool` — The server world runs and the voxel world was found.
- `Write { get; init; } -> bool` — Voxel writes work on this build.
- `Writes { get; init; } -> ulong` — Voxel writes done since kiln.build started.

## BuildSurface `0.2.44` — Bounded surface snapshot with compact, independently decodable pages.
- `Box { get; } -> CellBox` — The selection, excluding neighbour cells read for occlusion.
- `DisplayName { get; } -> string` — A non-null label for the snapshot.
- `Faces { get; } -> IReadOnlyList<BuildSurfaceFace>` — Faces retained in z/y/x order, then negative/positive x, y, z.
- `static FromCells(CellBox box, ReadOnlySpan<Voxel> cellsWithShell, BuildSurfaceMask mask, int faceBudget = 50000) -> BuildSurface` `0.2.46` — The surface `Build.Surface` returns, made from cells the caller already read: no world access, so it runs on any...
- `Pages(int maxPageBytes = 60000) -> IEnumerable<byte[]>` — Compact binary pages of at most this many bytes, minimum 54.
- `Thinned { get; } -> bool` — True when the face budget omitted faces; even, deterministic sampling, not a truncated prefix.
- `TotalFaces { get; } -> int` — Exact number of faces before applying the caller's budget.

## BuildSurfaceClasses `0.2.44` — Cell classes a surface mask selects.
enum: None, Air, Terrain, Building, All, Occupied

## BuildSurfaceFace `0.2.44` — A face of a selected cell, not an interpolated terrain polygon.
- `BuildSurfaceFace()`
- `BuildSurfaceFace(CellPos Cell, BuildFaceDirection Direction, byte Material, BuildBlockKind Kind)`
- `Cell { get; init; } -> CellPos` — The selected cell, always inside the requested box.
- `Direction { get; init; } -> BuildFaceDirection` — Direction toward the opposite occupancy (air for occupied cells, occupied for air).
- `DisplayName { get; } -> string` — A non-null label for this face.
- `Kind { get; init; } -> BuildBlockKind` — The selected cell's material class.
- `Material { get; init; } -> byte` — The selected cell's raw material id.

## BuildSurfaceMask `0.2.44` — Intersection of class, material and surface filters.
- `Classes { get; init; } -> BuildSurfaceClasses` — Cell classes to select; default occupied terrain and buildings.
- `DisplayName { get; } -> string` — A non-null label for this filter.
- `Materials { get; init; } -> IReadOnlyList<byte>` — Raw material ids to select.
- `SurfaceOnly { get; init; } -> bool` — Select only cells next to air, intersected with the other filters.

## BuildSurfacePage `0.2.44` — One compact surface page, decoded without game access.
- `Box { get; } -> CellBox` — The original selection.
- `static Decode(ReadOnlySpan<byte> bytes) -> BuildSurfacePage` — Validates and decodes KFS1 bytes.
- `DisplayName { get; } -> string` — A non-null label for the page.
- `Faces { get; } -> IReadOnlyList<BuildSurfaceFace>` — Decoded world-cell faces in this page.
- `Offset { get; } -> int` — Index of this page's first face in the retained list.
- `RetainedFaces { get; } -> int` — Number of faces across all pages after thinning.
- `Thinned { get; } -> bool` — Whether the original query omitted faces for its budget.
- `TotalFaces { get; } -> int` — Exact number of faces before thinning.

## BuildTransaction `0.2.44` — An explicit group of Build calls (cells, shapes, props and pastes) recorded as one edit.
- `Commit() -> long` — Closes the group and records one history entry; idempotent.
- `DisplayName { get; } -> string` — Never-null label for a UI.
- `Dispose() -> void` — Commits the group.
- `JournalId { get; } -> long` — The journal id after commit (0 for an empty/uncommitted transaction).
- `Options { get; } -> BuildOptions` — Options carrying this transaction and the original actor, flags, label, timeout, `BuildOptions.KeepFilledContainers`...
- `Owner { get; } -> string` — The journal owner.
- `Rollback(BuildHistoryOptions? options = null, TimeSpan? timeout = null) -> Task<UndoResult?>` `1.0.0` — Takes back what the group has written so far and closes it: no history entry is made, so it also works with no...

## CaptureOptions — Capture settings.
- `Anchor { get; init; } -> CellPos?` — The paste point, in cells from the low corner.
- `Author { get; init; } -> string?` — The schematic's author.
- `Description { get; init; } -> string?` — The schematic's description.
- `LoadTimeout { get; init; } -> TimeSpan` — How long `Schematic.CaptureAsync` waits for the voxel tiles to stream in.
- `Name { get; init; } -> string?` — The schematic's name.
- `Props { get; init; } -> PropFilter` — Which props to keep.

## CellBox — A box of cells: low corner `(X, Y, Z)` and size.
- `CellBox()`
- `CellBox(int X, int Y, int Z, int SizeX, int SizeY, int SizeZ)`
- `Contains(CellPos p) -> bool` — Whether the cell `p` (cell coordinates) lies inside the box.
- `Count { get; } -> long` — The number of cells in the box: `SizeX * SizeY * SizeZ`.
- `End { get; } -> CellPos` — The cell just outside the high corner.
- `static FromCorners(CellPos a, CellPos b) -> CellBox` — The box spanning two corner cells (both included, any order).
- `Index(int x, int y, int z) -> int` — Where the cell at `x`, `y`, `z` sits in an array of the box's cells (x fastest, then y, then z).
- `IsEmpty { get; } -> bool` — True when a size is zero or negative, so the box holds no cells.
- `Min { get; } -> CellPos` — The low corner cell, `(X, Y, Z)`.
- `Offset(CellPos d) -> CellBox` — The same box moved by `d` cells; the size stays.
- `SizeX { get; init; } -> int` — The number of cells along x.
- `SizeY { get; init; } -> int` — The number of cells along y.
- `SizeZ { get; init; } -> int` — The number of cells along z.
- `X { get; init; } -> int` — The x index of the low corner cell.
- `Y { get; init; } -> int` — The y index of the low corner cell.
- `Z { get; init; } -> int` — The z index of the low corner cell.

## CellPos — Cell coordinates (integer index into the voxel grid; see `Build.CellOf`).
- `CellPos()`
- `CellPos(int X, int Y, int Z)`
- `static operator +(CellPos a, CellPos b) -> CellPos` — Adds two cell positions component by component.
- `static operator -(CellPos a, CellPos b) -> CellPos` — Subtracts `b` from `a` component by component.
- `X { get; init; } -> int` — The cell index along x.
- `Y { get; init; } -> int` — The cell index along y, the vertical axis.
- `Z { get; init; } -> int` — The cell index along z.

## FindWallFlags `0.2.15` — Additional terrain hits for a wall search.
enum: None, PlayerTerrain, Terrain

## JournalInfo — One recorded edit.
- `JournalInfo(long Id, string Owner, string Label, BuildEditKind Kind, DateTimeOffset At, long Cells, int PropsPlaced, int PropsRemoved)`
- `At { get; init; } -> DateTimeOffset` — When the edit started.
- `Box { get; init; } -> CellBox?` `1.0.0` — The box round everything in `JournalInfo.Boxes`, so it may cover ground the entry never touched; null when the entry...
- `Boxes { get; init; } -> IReadOnlyList<CellBox>` `1.0.0` — Boxes that together cover everything the entry changes: the cells, the water and the cell of each prop, and little else.
- `Cells { get; init; } -> long` — Recorded cells.
- `Id { get; init; } -> long` — The entry's id.
- `Kind { get; init; } -> BuildEditKind` — The edit kind.
- `Label { get; init; } -> string` — The edit's label.
- `Owner { get; init; } -> string` — The mod id or the actor key returned by `Build.JournalOwner`.
- `PropsPlaced { get; init; } -> int` — Placed props.
- `PropsRemoved { get; init; } -> int` — Removed props.

## KeptChunk `0.2.60` — One 16 m chunk of the terrain Kiln keeps in its save regions (`Build.KeptChunks`): the chunk's place, and whether the game's own bases save it.
- `KeptChunk()`
- `KeptChunk(int X, int Y, int Z, bool? SavedByBase)`
- `Bounds { get; } -> CellBox` — The chunk's cells: low corner `(X, Y, Z) *`, `KeptChunk.Cells` on each side.
- `const Cells = 32 -> int` — The cells along a chunk's edge: 32, that is 16 m at the 0.5 m cell size (`VoxelGrid.CellSize`).
- `SavedByBase { get; init; } -> bool?` — Whether the game's own region list saves the chunk whole, as of the last world save since the world loaded: true, a...
- `X { get; init; } -> int` — The chunk's x coordinate: its cells start at `X *`.
- `Y { get; init; } -> int` — The chunk's y coordinate.
- `Z { get; init; } -> int` — The chunk's z coordinate.

## PackStructure `0.2.44` — One structure of a loaded mod's data pack: its rule, its record in this world and its last failure (`Build.Structures`).
- `At { get; } -> WorldPosition?` — Its point in world metres (`"at"`); null when the rule has none (then a request gives one).
- `ClearProps { get; } -> bool` — Building props in its box are removed first.
- `DisplayName { get; } -> string` — The name players read: the rule's `"displayName"`, else the schematic's name, else `PackStructure.Name`.
- `Event { get; } -> string?` — The event it waits for (`StructurePlacement.Event`); null otherwise.
- `File { get; } -> string` — The schematic, relative to the mod's folder: `structures/<file>.kschem`.
- `Flags { get; } -> BuildFlags` — The build flags its paste uses (`"flags"`).
- `Id { get; } -> string` — `<mod>:<name>`: what `Build.PlaceStructure` and `/structure` take.
- `LastFailure { get; } -> string?` — Why its last placement in this world failed; null when the last one worked or none was tried.
- `Mod { get; } -> string` — The mod whose data pack declares it.
- `Mode { get; } -> PasteMode` — `PasteMode.Replace` (every cell, air too) or `PasteMode.Merge` (solid cells only).
- `Name { get; } -> string` — Its name in the pack's `"structures"` section.
- `Placed { get; } -> PlaceOnceRecord?` — Its once-per-world record in this world (a copy); null when it is not placed here, it repeats, or no world runs.
- `Placement { get; } -> StructurePlacement` — When it is placed.
- `Repeat { get; } -> bool` — Placed again at every request or event (no once-per-world record).
- `Rotation { get; } -> int` — Quarter turns about +Y (the rule's `"rotation"` in degrees / 90).
- `Schematic { get; } -> Schematic` — The schematic, as read from `PackStructure.File`.
- `Source { get; } -> string` — The pack file that declares it (`<mod>/content/<file>.json`), or the source of a `Content.Apply` call.

## PasteMode — How a paste writes cells.
enum: Replace, Merge

## PasteOptions — Paste settings.
- `Actor { get; init; } -> EntityId` — The player the paste is for (zones with `BuildFlags.RespectZones`, journal owner, events); none = Kiln itself.
- `ClearProps { get; init; } -> bool` — Remove building props (UsedItem) already inside the target box first.
- `Flags { get; init; } -> BuildFlags` — How the paste may act (`BuildFlags`), as for `BuildOptions.Flags`.
- `Journal { get; init; } -> bool` — Record the paste as one journal entry so `Build.Undo` can revert it.
- `KeepFilledContainers { get; init; } -> bool` `0.2.46` — With `PasteOptions.ClearProps`: never destroy items.
- `Label { get; init; } -> string?` — Shown in the journal and events.
- `LoadTimeout { get; init; } -> TimeSpan` — How long the paste waits for the voxel tiles to stream in.
- `Loot { get; init; } -> PropLoot` `1.0.0` — The loot every container the paste places gives (`PropLoot`; Fresh: each from the nearest loaded spawner's node).
- `Mode { get; init; } -> PasteMode` — Whether the schematic's air overwrites the world: `PasteMode.Replace` (the default) or `PasteMode.Merge`.
- `Offset { get; init; } -> CellPos` — Extra offset in cells after rotation.
- `Props { get; init; } -> bool` — Place the schematic's props.
- `Rotation { get; init; } -> int` — Quarter turns about +Y (yaw +90 degrees each): 0..3.
- `Transaction { get; init; } -> BuildTransaction?` `0.2.44` — Explicit journal group for this paste.

## PasteResult — What a paste did.
- `PasteResult(CellBox Box, BuildResult Cells, int PropsPlaced, int PropsFailed, int PropsCleared, long JournalId, IReadOnlyList<EntityId> Props)`
- `Box { get; init; } -> CellBox` — The cells the paste covered.
- `Cells { get; init; } -> BuildResult` — The result of the cell write, with its refusal if there was one.
- `JournalId { get; init; } -> long` — The id of the journal entry (`Build.UndoEntry`); 0 when the paste was not journaled or recorded nothing.
- `Ok { get; } -> bool` — The paste was not refused and every prop was placed: `PasteResult.Cells` is not refused and...
- `Props { get; init; } -> IReadOnlyList<EntityId>` — The entities of the props that were placed.
- `PropsCleared { get; init; } -> int` — How many building props `PasteOptions.ClearProps` removed first.
- `PropsFailed { get; init; } -> int` — How many props could not be placed.
- `PropsKept { get; init; } -> int` `0.2.46` — How many building props `PasteOptions.ClearProps` left in the box because `PasteOptions.KeepFilledContainers` was...
- `PropsPlaced { get; init; } -> int` — How many props were placed.
- `Reason { get; } -> string?` `0.2.2` — Why the paste is not ok: the cells' refusal (`BuildResult.Reason`), else how many props could not be placed; null...

## PlacedProp — A prop in the world.
- `PlacedProp(EntityId Entity, Guid Template, string TemplateName, WorldPosition Position, Quaternion Rotation, Vector3 Scale, uint ItemId, TemplateKind Kind, PropFlags Flags)`
- `DisplayName { get; } -> string` `0.2.32` — What players call the prop, never null or empty (since 0.2.0-dev.31.35): the name of the item it gives back...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `PlacedProp.DisplayName` comes from.
- `Entity { get; init; } -> EntityId` — The prop's entity.
- `Flags { get; init; } -> PropFlags` — What the prop is: placed, a flame altar, saved by the game.
- `ItemId { get; init; } -> uint` — The item its UsedItem names, which dismantling gives back; 0 when it has none.
- `Kind { get; init; } -> TemplateKind` — The template's kind (kiln.spawn's).
- `Position { get; init; } -> WorldPosition` — The prop's position in world metres.
- `Rotation { get; init; } -> Quaternion` — The prop's orientation.
- `Scale { get; init; } -> Vector3` — The prop's scale along x, y and z.
- `Template { get; init; } -> Guid` — The GUID of the prop's template.
- `TemplateName { get; init; } -> string` — The name of the prop's template.

## PlacementCheck `0.2.45` — An item placed at a spot, checked the way the game's build cursor checks it before it places the item: the boxes it tests and what the game's zone checks found...
- `BoundsMax { get; init; } -> WorldPosition` — The placement box's high corner.
- `BoundsMin { get; init; } -> WorldPosition` — The placement box's low corner: the item's `equipment.placementAABBmin/max` turned by the rotation, at the position...
- `BuildZoneRequired { get; init; } -> bool` — The item's `equipment.buildZoneRequired`: the game places it only inside a player base's build zone (not checked...
- `DisplayName { get; } -> string` — What players call the item, never null or empty: the game's text for it, else a name made from `PlacementCheck.Item`.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `PlacementCheck.DisplayName` comes from.
- `InhibitCheck { get; init; } -> string` — The item's `equipment.checkInhibitBuild` (`None`, `Lenient` or `Strict` on the builds so far).
- `Item { get; init; } -> string` — The item's name.
- `ItemId { get; init; } -> uint` — The item's id.
- `NoBuildMax { get; init; } -> WorldPosition` — The high corner of the box tested against the no-build zones.
- `NoBuildMin { get; init; } -> WorldPosition` — The low corner of the box tested against the no-build zones: the placement box grown by the item's...
- `Ok { get; } -> bool` — True when the game refuses none of it (`PlacementCheck.Refused` is `PlacementZones.None`).
- `Refused { get; init; } -> PlacementZones` — The findings the game refuses this item for: `PlacementZones.OutsidePlayableArea`, and the no-build zones its...
- `RequiresAltarSlot { get; init; } -> bool` — The item's `equipment.requiresAltarSlot`: it founds a base (a Flame Altar) and counts against the world's altar...
- `WaterAllowed { get; init; } -> bool` — The item's `equipment.cursorConfig.allowWaterPlacement`: the game places it in water.
- `Zones { get; init; } -> PlacementZones` — Everything the game's zone checks found.

## PlacementZones `0.2.45` — What the game's placement-zone checks found for a box (`Build.CheckPlacementZones`).
enum: None, NoBuild, NoBuildStrict, OutsidePlayableArea

## PlaceOnceRecord — A PlaceOnce record (one per key, per mod, per world).
- `At { get; set; } -> double[]` — The position it was pasted at: `[x, y, z]` in world metres.
- `Box { get; set; } -> int[]` — The cells the paste covered: `[x, y, z, sizeX, sizeY, sizeZ]` in cells.
- `Cells { get; set; } -> long` — How many cells the paste changed.
- `Hash { get; set; } -> string` — The hash of the schematic (`Schematic.Hash`).
- `Key { get; set; } -> string` — The key the mod gave to `PlaceOnce`.
- `KilnVersion { get; set; } -> string` — The Kiln version that placed it.
- `PlacedAt { get; set; } -> DateTimeOffset` — When it was placed (UTC).
- `Props { get; set; } -> int` — How many props the paste placed.
- `Rotation { get; set; } -> int` — The quarter turns the paste used (`PasteOptions.Rotation`).
- `Schematic { get; set; } -> string` — The name of the schematic (`Schematic.Name`).

## PlaceOnceResult — What `Build.PlaceOnce` did.
- `PlaceOnceResult(bool Placed, bool AlreadyPlaced, PlaceOnceRecord? Record, PasteResult? Paste, string? Error = null)`
- `AlreadyPlaced { get; init; } -> bool` — True when the calling mod had already placed this key in this world, so nothing was placed now.
- `Error { get; init; } -> string?` — Why it failed, in words; null when it did not fail.
- `Ok { get; } -> bool` `0.2.2` — The structure is in the world: placed now, or by an earlier call.
- `Paste { get; init; } -> PasteResult?` — The paste's result; null when it did not paste (already placed, the world never started, or the edit overload was used).
- `Placed { get; init; } -> bool` — True when it placed now; false when the world already had it (`PlaceOnceResult.Record`) or the edit failed...
- `Reason { get; } -> string?` `0.2.2` — Why it is not (`PlaceOnceResult.Error`, else the paste's reason); null when `PlaceOnceResult.Ok`.
- `Record { get; init; } -> PlaceOnceRecord?` — The record: the new one when `Placed`, the earlier one when `AlreadyPlaced`, otherwise null.

## PlaceStructureOptions `0.2.44` — Where and how to place a data-pack structure (`Build.PlaceStructure`, `Build.RaiseStructureEvent`).
- `Actor { get; init; } -> EntityId` — The player the placement is for: its journal entry is that player's (`Build.JournalOwner`) and a rule with...
- `At { get; init; } -> WorldPosition?` — The point to place at, in world metres (the schematic's anchor cell lands on its cell).
- `Rotation { get; init; } -> int?` — Quarter turns about +Y (as `PasteOptions.Rotation`) instead of the rule's `"rotation"`; null = the rule's.

## PlayerBase — A player base: the game's own build zone around a flame altar (BuildZoneSystem).
- `PlayerBase(EntityId Altar, WorldPosition Center, Vector3 Half, bool Abandoned)`
- `Abandoned { get; init; } -> bool` — True when the game marks the base as abandoned.
- `Altar { get; init; } -> EntityId` — The flame altar entity that owns the zone.
- `Center { get; init; } -> WorldPosition` — The centre of the build zone in world metres.
- `Contains(WorldPosition p) -> bool` — Whether a world position lies inside the zone: within `PlayerBase.Half` of `PlayerBase.Center` on all three axes...
- `Half { get; init; } -> Vector3` — Half the zone's size along x, y and z, in metres.

## PropExtent `0.2.61` — Which extent of a prop a query compares.
enum: Model, Collider `0.2.63`

## PropExtents `0.2.61` — Names for `PropExtent`.
- `static DisplayName(PropExtent extent) -> string` — What players call `extent`; never null or empty.

## PropFilter — Which entities `Build.Props` returns.
enum: Static, Placed, Saved, All

## PropFlags — What a prop is (`PlacedProp.Flags`).
enum: None, Placed, Altar, Saved

## PropGeometry `0.2.61` — A prop's extents.
- `PropGeometry(PlacedProp Prop, WorldAabb? Model, bool? HasVisibleModel, string Reason)`
- `Collider { get; init; } -> WorldAabb?` `0.2.63` — The authored collider box when queried with `PropExtent.Collider`.
- `ColliderKnown { get; init; } -> bool` `0.2.63` — True if every loaded part's authored shapes were measured or known absent.
- `DisplayName { get; } -> string` — The prop's name as players read it (`PlacedProp.DisplayName`); never null or empty.
- `HasVisibleModel { get; init; } -> bool?` — True: some part draws known geometry and is not hidden (the game's Hide flag); false: known to draw nothing (no...
- `MatchedBy { get; init; } -> PropExtent?` — Which extent matched the query box (`Build.PropsOverlapping` only; null from `Build.PropBounds` and...
- `Model { get; init; } -> WorldAabb?` — The world box enclosing every part's model box (each part's eight corners moved by its own transform); null when...
- `ModelKnown { get; init; } -> bool` — The model extent is known: `PropGeometry.Model` is the box, or null because the prop has no model.
- `Parts { get; init; } -> int` — The entities measured: the prop and its loaded parts (children).
- `Prop { get; init; } -> PlacedProp` — The prop (its template, transform and item).
- `Reason { get; init; } -> string` — Why the requested extent is unknown.

## PropLoot `1.0.0` — The loot a container prop gives when it is placed (`BuildOptions.Loot`, `PasteOptions.Loot`): a loot chest, a barrel, anything that rolls loot when a player first...
enum: Template, None, Fresh

## PropLootState `1.0.0` — What a container holds in the way of random loot (`Build.LootOf`).
- `PropLootState()`
- `PropLootState(EntityId Container, uint Node, bool Rolled)`
- `Container { get; init; } -> EntityId` — The entity.
- `DisplayName { get; } -> string` — One short line for logs and menus.
- `Node { get; init; } -> uint` — The loot node it rolls from, the place in the world's loot tables: 0 when it has none.
- `Rolled { get; init; } -> bool` — Its random loot has been rolled, or it was placed with `PropLoot.None`.

## PropOverlap `0.2.61` — The props whose extent meets a box (`Build.PropsOverlapping`).
- `PropOverlap(IReadOnlyList<PropGeometry> Matches, bool Complete, string Reason)`
- `Complete { get; init; } -> bool` — True when every loaded candidate was decided and the query cells were resident.
- `DisplayName { get; } -> string` — The answer as players read it; never null or empty.
- `Matches { get; init; } -> IReadOnlyList<PropGeometry>` — Every prop known to match, ascending entity id.
- `Reason { get; init; } -> string` — Why the answer is incomplete, as players read it; empty when `Complete`.
- `Scanned { get; init; } -> int` — Candidates examined (top-level props of the filter that are loaded).
- `Undecided { get; init; } -> int` — Candidates whose requested extent could neither match nor be ruled out.

## PropRayHit `1.0.0` — A prop a line meets (`Build.RaycastProps`).
- `PropRayHit(PropGeometry Prop, WorldPosition Point, double Distance)`
- `DisplayName { get; } -> string` — The prop's name as players read it; never null or empty.
- `Distance { get; init; } -> double` — Metres from the start of the line to `Point`.
- `Point { get; init; } -> WorldPosition` — Where the line enters that box, in world metres; the start of the line when it starts inside.
- `Prop { get; init; } -> PropGeometry` — The prop and the box the line met: `PropGeometry.Collider`, or `PropGeometry.Model` when the model extent was asked for.

## PropRayResult `1.0.0` — The props a line meets, nearest first (`Build.RaycastProps`).
- `PropRayResult(IReadOnlyList<PropRayHit> Hits, bool Complete, string Reason)`
- `Complete { get; init; } -> bool` — True when every loaded candidate was decided and the cells of the box around the line were resident.
- `DisplayName { get; } -> string` — The answer as players read it; never null or empty.
- `First { get; } -> PropRayHit?` — The nearest hit, or null when the line meets no known prop.
- `Hits { get; init; } -> IReadOnlyList<PropRayHit>` — Every prop whose box the line is known to meet, nearest first (the same distance: by entity id).
- `Reason { get; init; } -> string` — Why the answer is incomplete, as players read it; empty when `Complete`.
- `Scanned { get; init; } -> int` — Candidates examined (top-level props of the filter that are loaded).
- `Undecided { get; init; } -> int` — Candidates whose box could neither be met nor ruled out.

## PropRemoveRefusal `0.2.46` — Why `Build.TryRemoveProp` did not remove a prop.
enum: None, NotFound, Canceled, HoldsItems, ItemsUnreadable, Zone `1.0.0`

## PropRemoveResult `0.2.46` — What `Build.TryRemoveProp` did.
- `PropRemoveResult(EntityId Entity, PropRemoveRefusal Refusal, PlacedProp? Prop, int FilledSlots)`
- `DisplayName { get; } -> string` — What players call the prop, never null or empty: `PlacedProp.DisplayName` of `PropRemoveResult.Prop`, else a name...
- `Entity { get; init; } -> EntityId` — The entity that was asked for.
- `FilledSlots { get; init; } -> int` — With `PropRemoveRefusal.HoldsItems`: how many of the prop's inventory slots held items; otherwise 0.
- `Ok { get; } -> bool` — The prop was removed (`PropRemoveResult.Refusal` is `PropRemoveRefusal.None`).
- `Prop { get; init; } -> PlacedProp?` — The prop as it was read right before the removal (removed or left); null with `PropRemoveRefusal.NotFound` when no...
- `Reason { get; } -> string?` — Why the prop was not removed, in words (`PropRemoveResult.Refusal` is the code); null when `PropRemoveResult.Ok`.
- `Refusal { get; init; } -> PropRemoveRefusal` — Why the prop is still there; `PropRemoveRefusal.None` when it was removed.
- `Zone { get; init; } -> uint` `1.0.0` — With `PropRemoveRefusal.Zone`: the denying zone, `UInt32.MaxValue` when the zones could not be checked; otherwise 0.

## Schematic — A captured region: cells (x fastest, then y, then z) and props.
- `Schematic(int sizeX, int sizeY, int sizeZ, Voxel[] cells, IReadOnlyList<SchematicProp>? props = null, CellPos? anchor = null, double cellSize = 0.5)` — Builds a schematic from cells (x fastest, then y, then z).
- `Anchor { get; } -> CellPos` — The paste point in cells from the low corner (a paste puts this cell at the target position).
- `Author { get; init; } -> string` — The schematic's author, saved in the file.
- `static Capture(CellBox box, CaptureOptions? options = null) -> Schematic` — Captures the cells of `box` and the props in it (tiles must be loaded; see `Schematic.CaptureAsync`).
- `static CaptureAsync(CellBox box, CaptureOptions? options = null) -> Task<Schematic>` — Loads the tiles under the box, then `Schematic.Capture`s.
- `Cells { get; } -> ReadOnlySpan<Voxel>` — The cells, x fastest, then y, then z: `index = (z * SizeY + y) * SizeX + x`.
- `CellsEqual(Schematic other) -> bool` — True when both hold the same cells (and sizes).
- `CellSize { get; } -> double` — The cell edge in metres (the grid it was captured on; 0.5 by default).
- `Count { get; } -> long` — The number of cells: `SizeX * SizeY * SizeZ`.
- `Description { get; init; } -> string` — A description, saved in the file.
- `const FormatVersion = 1 -> int` — The version of the .kschem format that Kiln writes and reads.
- `static FromBytes(byte[] data) -> Schematic` — Reads a .kschem from bytes.
- `Hash { get; } -> string` — SHA-256 of the cells and props (hex): what `Build.PlaceOnce` records.
- `static Load(string path) -> Schematic` — Reads a .kschem file.
- `Name { get; init; } -> string` — The schematic's name, saved in the file.
- `Paste(WorldPosition at, PasteOptions? options = null) -> Task<PasteResult>` — Pastes at `at` (the anchor cell lands on its cell), turned and offset as asked.
- `PasteAt(CellPos corner, PasteOptions? options = null) -> Task<PasteResult>` — Pastes with the low corner at a cell (no rotation is applied here: rotate first with `Schematic.Rotated`).
- `Props { get; } -> IReadOnlyList<SchematicProp>` — The props, each with its position relative to the low corner.
- `static Read(Stream input) -> Schematic` — Reads a .kschem from a stream, from its current position.
- `Rotated(int quarterTurns) -> Schematic` — The schematic turned `quarterTurns` times 90 degrees about +Y (yaw +90 each): cell (x, z) of a box sizeX x sizeZ...
- `Save(string path) -> void` — Writes the schematic as .kschem (atomically: temp file, then rename).
- `SizeX { get; } -> int` — The number of cells along x.
- `SizeY { get; } -> int` — The number of cells along y.
- `SizeZ { get; } -> int` — The number of cells along z.
- `SolidCount { get; } -> long` — Cells that hold matter (fill > 0).
- `Source { get; init; } -> Json.Nodes.JsonObject?` — Where it was captured (null for built or loaded ones without it).
- `TargetBox(WorldPosition at, int rotation = 0, CellPos offset = default(CellPos)) -> CellBox` — The cell box a paste at `at` covers (the anchor cell lands on the cell of `at`).
- `this[int x, int y, int z] { get; } -> Voxel` — The cell at `x`, `y`, `z`, counted from the low corner.
- `ToBytes() -> byte[]` — The schematic as .kschem bytes (what `Schematic.Save` writes to a file).
- `Write(Stream output) -> void` — Writes the schematic as .kschem to a stream.

## SchematicProp — A prop in a schematic: template, position relative to the schematic's low corner (metres), rotation and the item dismantling gives back (0 = the item that places the...
- `SchematicProp(Guid Template, string Name, Vector3 Offset, Quaternion Rotation, uint ItemId)`
- `DisplayName { get; } -> string` `0.2.32` — What players call the prop, never null or empty (since 0.2.0-dev.31.35): the name of the item it gives back (when...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `SchematicProp.DisplayName` comes from.
- `ItemId { get; init; } -> uint` — The item dismantling gives back: 0 is the item that places the template, `UInt32.MaxValue` is none.
- `Name { get; init; } -> string` — The name of the template when the prop was captured (a label: a paste uses `Template`).
- `Offset { get; init; } -> Vector3` — The prop's position in metres from the schematic's low corner.
- `Rotation { get; init; } -> Quaternion` — The prop's orientation as a quaternion.
- `Template { get; init; } -> Guid` — The GUID of the prop's template; a paste places the prop by it.
- `Values { get; init; } -> string?` `1.0.0` — What Kiln kept about the thing for its mod, as a JSON object with a member per kind: "kiln:texts", the texts written...

## SchematicSiteOptions `0.2.63` — Source masks use the unrotated schematic's x-fastest order.
- `Actor { get; init; } -> EntityId` — The player for protection checks and undo.
- `Authorize { get; init; } -> Func<SchematicSitePlan, string?>?` — Additional server-only check of grants, prices, protected cells and other rules.
- `Clearance { get; init; } -> bool[]?` — Clear exactly these included air cells.
- `DisplayName { get; } -> string` — Never-null label for a UI.
- `InBases { get; init; } -> bool` — Allow a base only with a current authorization decision from the server mod.
- `Included { get; init; } -> bool[]?` — Include these source cells.
- `MaxDepth { get; init; } -> int` — Maximum new cells per column.
- `MaxProps { get; init; } -> int` — Maximum placed props.
- `MaxWrites { get; init; } -> int` — Maximum changed voxels, including clearances and supports.
- `Offset { get; init; } -> CellPos` — Added in world cells after rotation.
- `PolicyId { get; init; } -> string` — Stable, versioned name for the mod's rules.
- `PropBounds { get; init; } -> IReadOnlyList<WorldAabb>?` — Conservative boxes in metres relative to the source low corner, already including each prop's original orientation...
- `Props { get; init; } -> bool` — Include furniture.
- `ReplaceBuildings { get; init; } -> bool` — Allow changes to existing building cells at structure and clearance positions only.
- `Rotation { get; init; } -> int` — Quarter turns about +Y, 0 through 3.
- `SupportMaterial { get; init; } -> byte` — Raw nonzero material for new columns.
- `Supports { get; init; } -> bool[]?` — Look down from these included, solid bottom-layer cells.

## SchematicSitePlan `0.2.63` — An immutable preview.
- `Actor { get; } -> EntityId` — Player the server checks.
- `Bounds { get; } -> CellBox` — Smallest box covering changed cells and furniture.
- `Box { get; } -> CellBox` — Rotated source box.
- `Cells { get; } -> IReadOnlyList<SiteCell>` — Source decisions in source order, with each support run following its floor point.
- `ClearanceWrites { get; } -> int` — Actual cuts required.
- `Columns { get; } -> IReadOnlyList<SiteColumn>` — Support endpoints, including failed probes.
- `Conflicts { get; } -> IReadOnlyList<SiteConflict>` — Every reported refusal.
- `static Create(Schematic schematic, CellPos target, SchematicSiteOptions options, VoxelGrid grid, int cellsY, Func<CellPos, Voxel?> read) -> SchematicSitePlan` — Plan against a stable snapshot.
- `DisplayName { get; } -> string` — Never-null label for a UI.
- `Footprint { get; } -> CellBox` — Complete validation region including the source box, prop bounds and support probes.
- `Id { get; } -> string` — Hash of normalized instructions, transform, policy, grid and relevant observations.
- `Materials { get; } -> IReadOnlyDictionary<byte, int>` — Voxels to add per raw material, excluding no-ops and clearance.
- `Ok { get; } -> bool` — No conflicts were found in the inputs examined.
- `Props { get; } -> IReadOnlyList<SiteProp>` — Planned placements in source order.
- `Reason { get; } -> string?` — First refusal, if any.
- `StructuralWrites { get; } -> int` — Changed structural cells.
- `SupportWrites { get; } -> int` — New column cells.
- `UntouchedAir { get; } -> int` — Unselected included air.
- `Writes { get; } -> IReadOnlyList<SiteCell>` — Exact changed cells, in plan order.

## SchematicSiteResult `0.2.63` — One site attempt.
- `SchematicSiteResult(IReadOnlyList<SiteCell> Applied, IReadOnlyList<EntityId> Props, long JournalId, SiteConflict? Conflict, IReadOnlyList<SiteCell> Unverified)`
- `Applied { get; init; } -> IReadOnlyList<SiteCell>` — Read-back changes in plan order, including any unexpected values.
- `Conflict { get; init; } -> SiteConflict?` — Why the operation stopped, null on success.
- `DisplayName { get; } -> string` — Never-null label for a UI.
- `JournalId { get; init; } -> long` — Single undo handle, zero when nothing was recorded.
- `Ok { get; } -> bool` — Every planned change succeeded.
- `Props { get; init; } -> IReadOnlyList<EntityId>` — Placed entities in order.
- `Reason { get; } -> string?` — Why the attempt stopped.
- `Unverified { get; init; } -> IReadOnlyList<SiteCell>` — Attempted writes without readable results.

## ShapeKind — The geometry of a `BuildShape`.
enum: Box, Sphere, Cylinder

## ShapeOp — The shape operations of `Build`.
enum: Dig, Add, Flatten, Smooth, Paint, Replace

## SiteCell `0.2.63` — One decision in world cells.
- `SiteCell()`
- `SiteCell(CellPos Cell, SiteCellKind Kind, Voxel? Before, Voxel? After)`
- `After { get; init; } -> Voxel?` — Intended value, null if ignored.
- `Before { get; init; } -> Voxel?` — Observed raw value, null if ignored or unavailable.
- `Cell { get; init; } -> CellPos` — Destination on the world grid.
- `Changes { get; } -> bool` — Whether the site proposes a change.
- `DisplayName { get; } -> string` — Never-null label for a UI.
- `Kind { get; init; } -> SiteCellKind` — How the site treats this cell.

## SiteCellKind `0.2.63` — How a site treats a destination cell.
enum: UntouchedAir, Excluded, Clearance, Structure, Support

## SiteCellKinds `0.2.63` — UI labels for site decisions.
- `static DisplayName(SiteCellKind kind) -> string` — Never-null label, including unrecognized values.

## SiteColumn `0.2.63` — A floor point and the first bearing cell or obstruction below.
- `SiteColumn(CellPos Floor, CellPos End, int Depth, Voxel? Ground)`
- `Depth { get; init; } -> int` — Number of air cells between Floor and End.
- `DisplayName { get; } -> string` — Never-null label for a UI.
- `End { get; init; } -> CellPos` — Bearing cell or failed probe.
- `Floor { get; init; } -> CellPos` — Selected floor in destination cells.
- `Ground { get; init; } -> Voxel?` — Raw bearing value, null on failure.
- `Supported { get; } -> bool` — Whether the column found suitable support.

## SiteConflict `0.2.63` — A stable category, explanation, and (where known) location or obstructing prop.
- `SiteConflict(string Code, string Reason, CellPos? Cell = null, EntityId Prop = default(EntityId))`
- `Cell { get; init; } -> CellPos?` — Relevant destination cell, when known.
- `Code { get; init; } -> string` — Machine-readable refusal category.
- `DisplayName { get; } -> string` — Never-null explanation for a UI.
- `Prop { get; init; } -> EntityId` — Obstructing entity or none.
- `Reason { get; init; } -> string` — Human-readable explanation.

## SiteProp `0.2.63` — The exact template, item, pose and enclosing world box of a proposed placement, in source order.
- `SiteProp(Guid Template, uint ItemId, WorldPosition Position, Quaternion Rotation, WorldAabb Bounds)`
- `Bounds { get; init; } -> WorldAabb` — Transformed conservative box in world metres.
- `DisplayName { get; } -> string` — Never-null label for a UI.
- `ItemId { get; init; } -> uint` — Dismantling item, as in SchematicProp.
- `Position { get; init; } -> WorldPosition` — Transformed origin in world metres.
- `Rotation { get; init; } -> Quaternion` — Final unit quaternion.
- `Template { get; init; } -> Guid` — Template GUID.

## StructurePlacement `0.2.44` — When a data-pack structure is placed (its rule's `"place"`).
enum: Once, Command, Event

## StructureRefusal `0.2.44` — Why a data-pack structure was not placed (`StructureResult.Refusal`).
enum: None, UnknownStructure, NoPosition, WorldNotRunning, Busy, ModNotLoaded, PasteFailed, ModUnloaded `1.0.0`

## StructureResult `0.2.44` — What placing a data-pack structure did (`Build.PlaceStructure`, `Build.RaiseStructureEvent`).
- `AlreadyPlaced { get; } -> bool` — Its mod had placed it in this world already (once per world), so nothing was placed now.
- `DisplayName { get; } -> string` — The structure's name for players (`PackStructure.DisplayName`); the id for an unknown one.
- `Id { get; } -> string` — The structure's id (`<mod>:<name>`), as asked for.
- `Ok { get; } -> bool` — The structure is in the world: placed now, or before.
- `Paste { get; } -> PasteResult?` — The paste's result; null when nothing was pasted.
- `Placed { get; } -> bool` — Placed now.
- `Reason { get; } -> string?` — Why it is not, in words; null when `StructureResult.Ok`.
- `Record { get; } -> PlaceOnceRecord?` — The once-per-world record: the new one when `StructureResult.Placed`, the earlier one when...
- `Refusal { get; } -> StructureRefusal` — Why it was not placed; `StructureRefusal.None` when `StructureResult.Ok`.

## UndoCheckResult `1.0.0` — What `Build.CheckUndo` answered.
- `UndoCheckResult(long Id, bool Found, bool Redo, BuildRefusal Refusal, uint Zone, CellBox? RefusedAt)`
- `DisplayName { get; } -> string` — The entry's label, else its number; never null or empty.
- `Found { get; init; } -> bool` — History has the entry, on the undo or the redo list.
- `Id { get; init; } -> long` — The entry that was asked about.
- `Ok { get; } -> bool` — The entry is there and nothing refuses it now.
- `Reason { get; } -> string?` — Why not, in words; null when `UndoCheckResult.Ok`.
- `Redo { get; init; } -> bool` — It is on the redo list: the question was about a redo.
- `Refusal { get; init; } -> BuildRefusal` — Why it would be refused now; `BuildRefusal.None` when it would not.
- `RefusedAt { get; init; } -> CellBox?` — The box of the part that was refused; null when nothing was.
- `Zone { get; init; } -> uint` — The denying zone (`BuildRefusal.Zone`) or the base's altar (`BuildRefusal.Base`); `UInt32.MaxValue` when the zones...

## UndoResult — What an undo (or redo) restored.
- `UndoResult(long Id, string Label, long CellsRestored, long CellsKept, int PropsRemoved, int PropsRestored, bool Complete)`
- `CellsKept { get; init; } -> long` — Conflicting cells left alone.
- `CellsRestored { get; init; } -> long` — Cells written back.
- `Complete { get; init; } -> bool` — All changes succeeded without conflicts.
- `Id { get; init; } -> long` — The history entry id.
- `Label { get; init; } -> string` — The original edit label.
- `PropsRemoved { get; init; } -> int` — Props removed by this reversal.
- `PropsRestored { get; init; } -> int` — Props restored by this reversal.
- `Reason { get; init; } -> string` `0.2.44` — Why `UndoResult.Complete` is false, in words (cells left alone, a prop that changed since, a prop put back without...
- `Refusal { get; init; } -> BuildRefusal` `1.0.0` — Why the reversal was refused or stopped (`BuildHistoryOptions`): `BuildRefusal.Zone`, `BuildRefusal.Base` or...
- `RefusedAt { get; init; } -> CellBox?` `1.0.0` — The box of the part that was refused; null when nothing was.
- `WaterMissing { get; init; } -> double` `0.2.45` — Recorded full-cell volume that could not be restored after flow, drainage or a refusal.
- `WaterRestored { get; init; } -> double` `0.2.45` — Full-cell volume restored (added or removed) by this reversal.
- `Zone { get; init; } -> uint` `1.0.0` — The denying zone (`BuildRefusal.Zone`) or the base's altar (`BuildRefusal.Base`); `UInt32.MaxValue` when the zones...

## Voxel — One voxel cell as the game stores it (a 0.5 m cube on svn 1285601): `Voxel.Material` and `Voxel.Fill` 0..255 (255 = solid; values between place the surface inside the...
- `Voxel()`
- `Voxel(ushort Raw)`
- `static Air { get; } -> Voxel` — The empty cell: material 0 and fill 0 (`Voxel.Raw` 0).
- `Fill { get; } -> byte` — How much matter the cell holds (the high byte of `Voxel.Raw`): 255 is solid, 0 is none, and values between place the...
- `IsAir { get; } -> bool` — True when `Voxel.Fill` is 0, whatever the material (the game leaves a surface's material on the air cells next to it).
- `IsBuilding { get; } -> bool` — A building-block material (128..255).
- `IsSolid { get; } -> bool` — True when `Voxel.Fill` is 255, a fully solid cell.
- `Material { get; } -> byte` — The material id (the low byte of `Voxel.Raw`): 1..127 terrain, 128..255 a building-block material; 0 is no material.
- `static Of(byte material, byte fill = 255) -> Voxel` — A cell of `material` filled to `fill` (255 solid).
- `Raw { get; init; } -> ushort` — The engine's own 16-bit cell value: the material in the low byte and the fill in the high byte (`material | fill << 8`).

## VoxelGrid — The voxel grid's geometry: world metres of cell (0,0,0)'s low corner and the cell size.
- `VoxelGrid(double CellSize, WorldPosition Origin, int CellsX, int CellsZ, int TileCells, int Level)`
- `BlockEdge { get; init; } -> int` `0.2.46` — The engine's commit block in cells per edge, as the native grid reports it: the game's voxel writer reads, changes...
- `CellSize { get; init; } -> double` — The edge length of a cell in metres (0.5 on the current build).
- `CellsX { get; init; } -> int` — The grid's extent in cells along x: valid cells are below it (20480 on the current builds).
- `CellsZ { get; init; } -> int` — The grid's extent in cells along z: valid cells are below it (20480 on the current builds).
- `Level { get; init; } -> int` — The engine's edit level of the voxel pyramid that the cells belong to (6 on the current build, which makes them 0.5 m).
- `Origin { get; init; } -> WorldPosition` — The world position of cell (0, 0, 0)'s low corner, in metres.
- `SizeX { get; } -> double` — The grid's extent along x in metres: `VoxelGrid.CellsX` times `VoxelGrid.CellSize`.
- `SizeZ { get; } -> double` — The grid's extent along z in metres: `VoxelGrid.CellsZ` times `VoxelGrid.CellSize`.
- `TileCells { get; init; } -> int` — The size of a streaming tile in cells along x (the game streams 128 m tiles around players and bases).

## Water `0.2.45` — Simulated water, not voxel materials.
- `static Available { get; } -> bool` — Whether the Build water API and its voxel/water readers and native writes are present.
- `static BehaviourOf(byte material) -> WaterBehaviour` — Reads the current WaterWorldResource and its reflected enum by name; Unknown if unavailable or unfamiliar.
- `static Clear(CellBox box, WaterOptions? options = null) -> Task<WaterResult>` — Clears water inside the box with the game's altar operation, sliced by column.
- `static Column(int x, int z, int yMin, int yMax) -> WaterColumn` — Samples one XZ column over [yMin, yMax).
- `static Draw(WorldPosition at, double cells, double radius = 0.5, WaterOptions? options = null) -> Task<WaterResult>` — Calls the game's Remove with a full-cell volume and radius in metres.
- `static Fill(CellBox box, WaterOptions? options = null) -> Task<WaterResult>` — Pours the box's empty-cell volume minus existing sampled water, column by column at the lowest empty cell.
- `static Lakes() -> WaterLakeList` `0.2.63` — Read the server's current lake records.
- `static LakesAvailable { get; } -> bool` `0.2.63` — Whether this build has the runtime lake capability and both native slots.
- `static Pour(WorldPosition at, double cells, double radius = 0.5, WaterOptions? options = null) -> Task<WaterResult>` — Calls the game's Add with a full-cell volume and radius in metres.
- `static ReleaseLakeLevel(WaterLake lake, BuildFlags flags = BuildFlags.None, EntityId actor = default(EntityId)) -> WaterLakeChange` `0.2.63` — Stop keeping this lake at a target and pause and unlink its keep-level dispensers.
- `static SetLakeLevel(WaterLake lake, double surfaceY, BuildFlags flags = BuildFlags.None, EntityId actor = default(EntityId)) -> WaterLakeChange` `0.2.63` — Set a tracked lake's target surface in world metres.
- `const UnitsPerCell = 256 -> int` — Internal water units in one full voxel cell.

## WaterBehaviour `0.2.45` — How a voxel material treats simulated water.
enum: Unknown, Waterproof, SlowDrain, FastDrain, Boil

## WaterColumn `0.2.45` — A sampled water column; array entries cover consecutive cells from Box.Y, quantized to 1/256 cell.
- `WaterColumn(bool Ok, string Reason, CellBox Box, IReadOnlyList<ushort> Units)`
- `Box { get; init; } -> CellBox` — One XZ column and its half-open height range.
- `Cells { get; } -> double` — Sampled full-cell volume.
- `DisplayName { get; } -> string` — Never-null UI name.
- `Ok { get; init; } -> bool` — Every cell was sampled.
- `Reason { get; init; } -> string` — Plain refusal reason; empty on success, never null.
- `Units { get; init; } -> IReadOnlyList<ushort>` — Read-only sampled units, 0 to UnitsPerCell per cell; empty on refusal.

## WaterLake `0.2.63` — A lake currently tracked by the server.
- `AverageSurfaceY { get; } -> double` — Average surface in world metres at the last simulation measurement.
- `ColumnCount { get; } -> uint` — Number of columns in the lake.
- `DisplayName { get; } -> string` — Never-null name for a UI.
- `Id { get; } -> uint` — Runtime id.
- `KeepHeightY { get; } -> double?` — Target in world metres, or null if the simulation is not maintaining a level.
- `Max { get; } -> WorldPosition` — Exclusive high corner of the simulation bounds in world metres.
- `Min { get; } -> WorldPosition` — Inclusive low corner of the simulation bounds in world metres.

## WaterLakeChange `0.2.63` — Readback of the lake target, or a refusal.
- `DisplayName { get; } -> string` — The updated lake's label or a message that the change was refused.
- `Lake { get; } -> WaterLake?` — The lake as read back after the target change, or `null` on refusal.
- `Ok { get; } -> bool`
- `Reason { get; } -> string?`

## WaterLakeList `0.2.63` — All tracked lakes, or a refusal.
- `DisplayName { get; } -> string` — A label with the lake count on success or an availability message on refusal.
- `Lakes { get; } -> IReadOnlyList<WaterLake>` — The read-only snapshot of tracked lakes.
- `Ok { get; } -> bool`
- `Reason { get; } -> string?`

## WaterOptions `0.2.45` — Settings for a simulated-water edit.
- `Actor { get; init; } -> EntityId` — Player for protection checks and history ownership; none means the calling mod.
- `BasePermission { get; init; } -> Func<PlayerBase, bool>?` — Optional additional check on every touched base (including with InBases).
- `ColumnsPerStep { get; init; } -> int` — Maximum columns processed before yielding to the next update (1 or more, no upper limit).
- `DisplayName { get; } -> string` — Never-null label for a UI.
- `Flags { get; init; } -> BuildFlags` — InBases, RespectZones, DryRun, Transient or GameSave.
- `Journal { get; init; } -> bool` — Record sampled before/after columns for best-effort undo.
- `Label { get; init; } -> string` — History label; null is treated as an empty label.
- `LoadTimeout { get; init; } -> TimeSpan` — Maximum wait for each missing chunk or refused water read, and since 1.0 for ground that was just cut.
- `Transaction { get; init; } -> BuildTransaction?` — Optional explicit journal group, with the same actor/caller.

## WaterResult `0.2.45` — Outcome of a water edit; counts include successful work before a partial refusal.
- `WaterResult(bool Ok, string Reason, double CellsAdded, double CellsRemoved, int Columns, int ColumnsRefused, long JournalId)`
- `CellsAdded { get; init; } -> double` — Full-cell volume added.
- `CellsRemoved { get; init; } -> double` — Full-cell volume removed.
- `Columns { get; init; } -> int` — Columns processed.
- `ColumnsRefused { get; init; } -> int` — Columns refused or left incomplete by a refusal; can include an attempted column counted in Columns.
- `DisplayName { get; } -> string` — Never-null outcome name.
- `JournalId { get; init; } -> long` — Committed edit id; zero for an uncommitted group or unjournaled edit.
- `Ok { get; init; } -> bool` — Every requested column or game call succeeded.
- `Reason { get; init; } -> string` — Plain refusal reason; empty on success, never null.

## WorldAabb `0.2.61` — A closed axis-aligned box in world metres (+Y up).
- `WorldAabb(WorldPosition Min, WorldPosition Max)`
- `Center { get; } -> WorldPosition` — The box's centre.
- `Contains(WorldPosition position) -> bool` — Whether `position` is inside or on a finite, ordered box.
- `DisplayName { get; } -> string` — The box as players read it; never null or empty.
- `Intersects(WorldAabb other) -> bool` — Whether the two finite, ordered boxes share any point.
- `Max { get; init; } -> WorldPosition` — The high corner (not below `Min` on any axis).
- `Min { get; init; } -> WorldPosition` — The low corner.
