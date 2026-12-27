# Queries (Kiln.Queries)

## Blink `0.2.56` — A teleport that checks first (since 0.2.0-dev.32.37): the way from the entity's chest to the destination (`BlinkOptions.Sight`), stopping short of what is in the way...
- `static Check(EntityId entity, WorldPosition to, BlinkOptions? options = null) -> BlinkResult` — Where `entity` would land if it blinked to `to` now, or why it would not: the checks of `Blink.To` without the move.
- `const MaxGroundOffsetLimit = 100 -> double` — The largest `BlinkOptions.MaxGroundOffset`.
- `const MinMoveMetres = 0.5 -> double` — A stopped move shorter than this many metres is refused (`BlinkRefusal.Blocked`).
- `const StopShortMetres = 0.6 -> double` — Metres a stopped move keeps from what is in its way.
- `static To(EntityId entity, WorldPosition to, BlinkOptions? options = null) -> Task<BlinkResult>` — Blinks `entity` to `to`: `Blink.Check`, then the game's teleport (two or three steps later; the task completes on...

## BlinkOptions `0.2.56` — How a `Blink` checks its way and its landing.
- `static readonly Default -> BlinkOptions` — The defaults.
- `const DefaultGroundOffset = 10 -> double` — The default `BlinkOptions.MaxGroundOffset`, in metres.
- `FindGround { get; init; } -> GroundSearch` — How it finds its footing: `GroundSearch.Below` (the default; Kiln's, straight down at most...
- `MaxGroundOffset { get; init; } -> double` — Metres, 0 to 100 (default 10, about the game's own search): how far below the (stopped) destination...
- `Realm { get; init; } -> byte` — The realm the rays are cast in.
- `Sight { get; init; } -> LineOfSight?` — What counts as in the way on the line from the entity's chest (1.5 m above its position) to 1 m above the...
- `StopShort { get; init; } -> bool` — True (the default): when something is in the way the move stops 0.6 m short of it, and is refused only when that...

## BlinkRefusal `0.2.56` — Why a `Blink` did not move its entity.
enum: None, Blocked, NoGround, OutOfBounds, NotKnown, NotMoved

## BlinkResult `0.2.56` — What a `Blink` did, or would do.
- `BlinkResult(BlinkRefusal Refusal, EntityId Entity, WorldPosition Asked, WorldPosition? Landing, string? Reason)`
- `Asked { get; init; } -> WorldPosition` — The destination asked for.
- `Entity { get; init; } -> EntityId` — The entity.
- `Landing { get; init; } -> WorldPosition?` — Where Kiln sends it after the checks (before the game's ground search with `GroundSearch.Game`); null when refused...
- `Ok { get; } -> bool` — Not refused: `Blink.Check` would move it, `Blink.To` moved it.
- `Reason { get; init; } -> string?` — Why it was refused, in words; null when not.
- `Refusal { get; init; } -> BlinkRefusal` — Why it was refused; `BlinkRefusal.None` when it was not.
- `Teleport { get; init; } -> TeleportResult?` — The game's teleport, when `Blink.To` got that far: where the entity ended.

## BodyPlacementCandidate `0.2.58` — A placement observation bound to one server world and tick.
- `Body { get; } -> ConcurrentEntity` — The body generation used in the check, or default for a proposed new body.
- `Coverage { get; } -> BodyPlacementCoverage` — The checks that passed.
- `HalfDepth { get; } -> double` — The tested Z half extent.
- `HalfWidth { get; } -> double` — The tested X half extent.
- `Height { get; } -> double` — The tested body height.
- `Origin { get; } -> WorldPosition` — The tested feet position.
- `Realm { get; } -> byte` — The tested voxel realm.
- `Step { get; } -> ulong` — The server step in which the checks were done.

## BodyPlacementCoverage `0.2.58` — The checks that passed for a body at the requested position.
enum: None, VoxelSupportSamples, VoxelHeadroomSamples, EntityOrigins, VoxelVolume, EntityColliders, FullClearance, Sampled

## BodyPlacementRequest `0.2.58` — The upright, axis-aligned space a body would occupy at one proposed site.
- `BodyPlacementRequest(WorldPosition Origin, double HalfWidth, double HalfDepth, double Height)`
- `Body { get; init; } -> ConcurrentEntity` — Current generation of the body, if it already exists.
- `Exclusions { get; init; } -> ReadOnlyMemory<ConcurrentEntity>` — Up to `Queries.MaxBodyPlacementExclusions` other current server entity generations to exclude from the origin check.
- `HalfDepth { get; init; } -> double` — Extent from the centre in either Z direction, 0.05 to 8 m.
- `HalfWidth { get; init; } -> double` — Extent from the centre in either X direction, 0.05 to 8 m.
- `Height { get; init; } -> double` — Height measured from the feet, 0.05 to 16 m.
- `Origin { get; init; } -> WorldPosition` — Centre of the body's feet, in world metres.
- `Realm { get; init; } -> byte` — Voxel realm of the proposed body.
- `RequiredCoverage { get; init; } -> BodyPlacementCoverage` — Minimum coverage for a candidate.

## BodyPlacementResult `0.2.58` — The status and positive coverage of a bounded placement check.
- `Candidate { get; } -> BodyPlacementCandidate?` — The placement observation, if the requested coverage passed.
- `Coverage { get; } -> BodyPlacementCoverage` — The groups of checks that finished and passed in this call.
- `Reason { get; } -> string?` — The reason for a noncandidate result, or an advisory note on a candidate (such as `RegisteredCollidersOnly`).
- `Status { get; } -> BodyPlacementStatus` — The outcome.

## BodyPlacementStatus `0.2.58` — The answer of a single placement query.
enum: Unresolved, Blocked, PendingBudget, Candidate

## CastShape `0.2.74` — A ball or a box for `Queries.ShapeCast`.
- `static Ball(double radius) -> CastShape` — A ball of this radius.
- `static Box(double halfX, double halfY, double halfZ, double yawDegrees = 0) -> CastShape` — A box of these half sizes, turned `yawDegrees` about the vertical.
- `Equals(CastShape other) -> bool`
- `HalfX { get; } -> double` — A box's half size along its own x; a ball's radius.
- `HalfY { get; } -> double` — A box's half height; 0 for a ball.
- `HalfZ { get; } -> double` — A box's half size along its own z; 0 for a ball.
- `IsBox { get; } -> bool` — A box, else a ball.
- `static operator !=(CastShape left, CastShape right) -> bool`
- `static operator ==(CastShape left, CastShape right) -> bool`
- `YawDegrees { get; } -> double` — A box turned about the vertical: 0 its z side along +Z, 90 along +X (as `YawDegrees` elsewhere).

## CellBoxReading `1.0.0` — The game's own half-metre cells in a box (`Queries.ReadCells`).
- `CellBoxReading()`
- `CellBoxReading(bool Ok, string? Reason, WorldPosition Origin, double CellSize)`
- `Cells { get; init; } -> ReadOnlyMemory<ushort>` — The packed cells, x first, then y, then z: the material in the low byte (1 to 127 terrain, 128 and up a building's...
- `CellSize { get; init; } -> double` — Metres along one side of a cell.
- `Ok { get; init; } -> bool` — True when every cell of the box was read.
- `Origin { get; init; } -> WorldPosition` — The low corner of the first cell, in metres.
- `Reason { get; init; } -> string?` — Why nothing is known; null when `CellBoxReading.Ok`.
- `SizeX { get; init; } -> int` — Cells along x; 0 when not `CellBoxReading.Ok`.
- `SizeY { get; init; } -> int` — Cells along y, the height; 0 when not `CellBoxReading.Ok`.
- `SizeZ { get; init; } -> int` — Cells along z; 0 when not `CellBoxReading.Ok`.
- `this[int x, int y, int z] { get; } -> ushort` — The cell `x`, `y`, `z` counted from `CellBoxReading.Origin`.

## CropPart `0.2.50` — What an entity is to a planted crop (`Crops.Of`).
enum: Unknown, None, Stage, Crop

## CropResult `0.2.50` — An entity and the planted crop it belongs to (`Crops.Of`, `Crops.All`).
- `CropResult(EntityId Entity, CropPart Part, string? Reason)`
- `Crop { get; init; } -> EntityId` — The planted crop (its growth root); `EntityId.None` unless `CropResult.IsPlanted`.
- `CropTemplate { get; init; } -> Guid?` — The crop's template (when `CropResult.IsPlanted`).
- `CropTemplateName { get; init; } -> string?` — The crop's template name, the game's debug name (when `CropResult.IsPlanted`).
- `DisplayName { get; init; } -> string` — The name players see for `CropResult.Entity`, the entity asked about, never null or empty: its template's name (the...
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `CropResult.DisplayName` comes from.
- `Entity { get; init; } -> EntityId` — The entity asked about.
- `IsLastStage { get; } -> bool` — True when `CropResult.Stage` is the crop's last stage (the ripe one for most crops); false also when not known.
- `IsPlanted { get; } -> bool` — True when the entity is a planted crop or its growth stage.
- `Ok { get; } -> bool` — True when Kiln could tell: `CropResult.Part` is not `CropPart.Unknown`.
- `Part { get; init; } -> CropPart` — What it is to a planted crop.
- `Reason { get; init; } -> string?` — Why `CropResult.Part` is unknown; null when `CropResult.Ok`.
- `Stage { get; init; } -> EntityId` — The crop's current growth stage; `EntityId.None` while it has none (just loaded, between two stages) and unless...
- `StageCount { get; init; } -> int` — How many stages the crop has; 0 when Kiln cannot tell.
- `StageIndex { get; init; } -> int` — The stage's place among the crop's stages, 0 for the first; -1 when Kiln cannot tell (no stage, or the game's...
- `StageLevel { get; init; } -> int` — The game's level of `CropResult.Stage` (a cattail's six stages are levels 1 to 6); 0 with no stage.
- `StageTemplate { get; init; } -> Guid?` — The template of `CropResult.Stage` (when it has one).
- `StageTemplateName { get; init; } -> string?` — The template name of `CropResult.Stage`, the game's debug name (when it has one).

## Crops `0.2.50` — Planted crops in the server world (read only, tick thread).
- `static All(WorldPosition? near = null, double radius = 0) -> IReadOnlyList<CropResult>` — Every planted crop in the server world, each as `CropPart.Crop` with its current stage, nearest to `near` first...
- `const Capability = "queries.crops" -> string` — The capability of `Crops.Of`, `Crops.IsPlanted`, `Crops.All` and `CropStageEvent`: kiln.world's entity reads and...
- `static IsPlanted(EntityId entity) -> bool?` — Whether `entity` is a planted crop or its growth stage: true; not part of one: false; Kiln cannot tell (the entity...
- `static Of(EntityId entity) -> CropResult` — What `entity` is to a planted crop, read now: its growth stage, the crop itself, neither (`CropPart.None`), or not...

## CropStageCause `0.2.50` — Why a crop's stage appeared (`CropStageEvent.Cause`).
enum: Appeared, Grew, Respawned

## CropStageEvent `0.2.50` — A planted crop's growth stage appeared: a crop was planted, grew to its next stage, got its stage again (set back), or was there when the world was loaded.
- `CropStageEvent(CropResult stage, CropStageCause cause)` — Makes the event (Kiln posts it; a mod or a test may make one to test its handler).
- `Cause { get; } -> CropStageCause` — Why the stage appeared.
- `Crop { get; } -> EntityId` — The planted crop (its growth root, which keeps its id): key a mod's per-crop data on it.
- `DisplayName { get; } -> string` — The name players see for the stage, never null or empty.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `CropStageEvent.DisplayName` comes from.
- `Info { get; } -> CropResult` — The new stage as `Crops.Of` answers for it: its crop, level, place among the crop's stages, templates and name.
- `Involves(EntityId entity) -> bool`
- `IsLastStage { get; } -> bool` — True when the stage is the crop's last (the ripe one for most crops); false also when not known.
- `Stage { get; } -> EntityId` — The crop's new growth stage entity: the one players see, loot and harvest.
- `StageCount { get; } -> int` — How many stages the crop has; 0 when Kiln cannot tell.
- `StageIndex { get; } -> int` — The stage's place among the crop's stages, 0 for the first; -1 when Kiln cannot tell.
- `StageLevel { get; } -> int` — The game's level of `CropStageEvent.Stage` (a cattail's six stages are levels 1 to 6), as `CropResult.StageLevel`.

## DoorOpenState `0.2.40` — What Kiln knows of a door's state.
enum: Unknown, Closed, Open

## Doors `0.2.40` — The game's doors (server world, tick thread, read only).
- `static State(EntityId door) -> DoorStateResult` — Whether `door` is open, closed or unknown, read now.

## DoorStateResult `0.2.40` — A door and its state (`Doors.State`, and `VoxelSightResult.Door`).
- `DoorStateResult(EntityId Door, DoorOpenState State, string? Reason)`
- `DisplayName { get; init; } -> string` — The name players see for the door, never null or empty: its template's name (the game's text when Kiln has it), else...
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `DoorStateResult.DisplayName` comes from.
- `Door { get; init; } -> EntityId` — The entity asked about.
- `IsOpen { get; } -> bool` — True only when the door was read and is open (or opening).
- `Ok { get; } -> bool` — True when `DoorStateResult.State` was read: open or closed.
- `Reason { get; init; } -> string?` — Why the state is unknown; null when `DoorStateResult.Ok`.
- `State { get; init; } -> DoorOpenState` — Open, closed, or unknown.

## EntityQueryGeometry `0.2.3` — What of an entity an overlap question looks at.
enum: Origin

## EntityQueryResult `0.2.3` — The entities whose origin is inside the shape, nearest first (then by id).
- `EntityQueryResult(bool Ok, string? Reason, IReadOnlyList<EntityId> Entities, int Total, bool Truncated)`
- `Entities { get; init; } -> IReadOnlyList<EntityId>` — The matching entities, nearest first, at most the `max` asked for.
- `Ok { get; init; } -> bool` — True when the service answered.
- `Reason { get; init; } -> string?` — Why nothing is known; null when `EntityQueryResult.Ok`.
- `Total { get; init; } -> int` — How many entities matched in all.
- `Truncated { get; init; } -> bool` — True when more matched than `Entities` holds.

## GroundHeightReading `0.2.74` — How high the ground is under a point (`Queries.GroundHeight`).
- `GroundHeightReading()`
- `GroundHeightReading(bool Ok, string? Reason, bool Found, double Height)`
- `Found { get; init; } -> bool` — True when there is ground within the reach asked for.
- `Height { get; init; } -> double` — The ground's height (a world Y in metres); 0 when not `GroundHeightReading.Found`.
- `Inside { get; init; } -> bool` — The point asked about is itself in the ground: `GroundHeightReading.Height` is its own height.
- `Ok { get; init; } -> bool` — True when the cells were read.
- `OnBuilding { get; } -> bool` — The ground there is a building's block.
- `Reason { get; init; } -> string?` — Why nothing is known; null when `GroundHeightReading.Ok`.
- `Voxel { get; init; } -> ushort` — The packed voxel of the ground's cell: the material in the low byte (1 to 127 terrain, 128 and up a building's...

## GroundSearch `0.2.56` — How a `Blink` finds its footing (`BlinkOptions.FindGround`).
enum: Below, Game, Off

## LineOfSight `0.2.56` — What stands in the way of a line of sight (`Queries.LineOfSightBetween`).
enum: Voxels, Doors

## PathQueryChangedEvent `0.2.3` — A path request of this mod moved on: queued, searching, or ended (`PathQueryChangedEvent.TerminalStatus`).
- `PathQueryChangedEvent(ulong request, uint generation, EntityId anchor, QueryPathState before, QueryPathState after, QueryPathStatus? terminalStatus, string? reason)`
- `After { get; } -> QueryPathState` — The state the request entered.
- `Anchor { get; } -> EntityId` — The entity the request was made for (`QueryPathRequest.Anchor`).
- `Before { get; } -> QueryPathState` — The state the request left.
- `Generation { get; } -> uint` — The server world the request belongs to (worlds since the process started).
- `Reason { get; } -> string?` — Why the request ended without a route; null while it is not over, and when it ended with a route.
- `Request { get; } -> ulong` — The request's id (`QueryPathTicket.Request`).
- `TerminalStatus { get; } -> QueryPathStatus?` — How the request ended; null while it is not over.

## PlayableBoundsReading `0.2.74` — The area players are kept inside (`Queries.PlayableBounds`).
- `PlayableBoundsReading(bool Ok, string? Reason, WorldPosition Min, WorldPosition Max)`
- `MarginHorizontal { get; init; } -> double` — The game's horizontal margin, as it gave it (not applied to the box).
- `MarginVertical { get; init; } -> double` — The game's vertical margin, as it gave it (not applied to the box).
- `Max { get; init; } -> WorldPosition` — The box's high corner; its y is the top of the world for players.
- `Min { get; init; } -> WorldPosition` — The box's low corner.
- `Ok { get; init; } -> bool` — True when the box is known.
- `Reason { get; init; } -> string?` — Why it is not; null when `PlayableBoundsReading.Ok`.

## Queries `0.2.3` — Questions about the server world, answered at once on the tick thread.
- `static CancelPath(ulong request) -> QueryCancelResult` — Cancels a request of the calling mod that has not ended.
- `static CanReach(QueryPathRequest request, CancellationToken cancellationToken = default(CancellationToken)) -> Task<QueryReachabilityResult>` — Whether `To` can be walked to from `From`: the same search as `Queries.FindPath`, its route thrown away.
- `static CellsAvailable { get; } -> bool` `0.2.74` — True when `Queries.GroundHeight` and `Queries.ShapeCast` work here.
- `static CheckBodyPlacement(BodyPlacementRequest request) -> BodyPlacementResult` `0.2.58` — Checks one body destination in the current server world.
- `static CollidersInBox(WorldPosition center, WorldPosition halfExtents, EntityId exclude = default(EntityId), int max = 4096) -> EntityQueryResult` `1.0.0` — The entities with a registered collider overlapping the closed axis-aligned box around `center` reaching...
- `static CollidersInSphere(WorldPosition center, double radius, EntityId exclude = default(EntityId), int max = 4096) -> EntityQueryResult` `1.0.0` — The entities with a registered collider whose origin is at most `radius` metres from `center`, nearest first.
- `static EntitiesInBox(WorldPosition center, WorldPosition halfExtents, EntityId exclude = default(EntityId), int max = 4096) -> EntityQueryResult` — The entities whose origin is inside the box around `center` that reaches `halfExtents` along each world axis...
- `static EntitiesInSphere(WorldPosition center, double radius, EntityId exclude = default(EntityId), int max = 4096) -> EntityQueryResult` — The entities whose origin is at most `radius` metres from `center`, nearest first.
- `static EntitiesInSphereWith(string component, WorldPosition center, double radius, EntityId exclude = default(EntityId), int max = 4096) -> EntityQueryResult` `0.2.80` — As `Queries.EntitiesInSphere`, of the entities that also have the per-entity component `component` (a name as...
- `static FindPath(QueryPathRequest request, CancellationToken cancellationToken = default(CancellationToken)) -> Task<QueryPathResult>` — `Queries.RequestPath` as a task.
- `static GroundBelow(WorldPosition from, double maxDown = 100, byte realm = 0) -> VoxelRayResult` — The first voxel surface below `from`, at most `maxDown` metres down: a roof or a floor above the terrain is that...
- `static GroundHeight(WorldKind world, WorldPosition from, double maxDown = 4) -> GroundHeightReading` `0.2.74` — How high the ground is at or under `from`, at most `maxDown` metres down, in the server's world or in the world the...
- `static IsAreaLoaded(WorldKind world, WorldPosition center, double radius = 16) -> bool?` `1.0.0` — Whether the game has loaded the ground of the square of `radius` metres round `center`, at its height: what a mod...
- `static LineOfSightBetween(WorldPosition from, WorldPosition to, LineOfSight sight = LineOfSight.Voxels, byte realm = 0) -> VoxelSightResult` `0.2.56` — Whether anything of `sight` stands between two points, and how far along (since 0.2.0-dev.32.37).
- `const MaxBodyPlacementExclusions = 8 -> int` `0.2.58` — The maximum number of explicit entity exclusions, in addition to the body.
- `const MaxBodyPlacementRays = 10 -> int` `0.2.58` — The maximum number of voxel rays asked by one placement check.
- `const MaxCastLength = 64 -> double` `0.2.74` — The longest `Queries.ShapeCast`, in metres.
- `const MaxCastSize = 4 -> double` `0.2.74` — The largest ball radius and box half size of `Queries.ShapeCast`, in metres.
- `const MaxCellsPerSide = 128 -> int` `1.0.0` — The most cells along one side of `Queries.ReadCells`: 64 m.
- `const MaxColliderExtent = 256 -> double` `1.0.0` — The largest radius or half-extent, in metres, accepted by `Queries.CollidersInSphere`, `Queries.CollidersInBox`...
- `const MaxEntities = 4096 -> int` — The most entities an overlap returns.
- `const MaxLoadedRadius = 64 -> double` `1.0.0` — The largest radius of `Queries.IsAreaLoaded`, in metres.
- `const MaxPathDistance = 200 -> double` — The farthest apart `From` and `To` of a path request may be, in metres.
- `const MaxRayLength = 256 -> double` — The longest ray, in metres.
- `const MaxWaterPoints = 1024 -> int` `0.2.42` — The former water grid point limit, no longer enforced.
- `const MaxWaterRise = 16 -> double` `0.2.42` — The former water rise limit, no longer enforced.
- `static PlayableBounds() -> PlayableBoundsReading` `0.2.74` — The box the game keeps players inside, as it last set it in the server world.
- `static PropsInBox(WorldPosition center, WorldPosition halfExtents, EntityId exclude = default(EntityId), int max = 4096) -> EntityQueryResult` `1.0.0` — Props with a registered collider overlapping the closed axis-aligned box around `center` reaching `halfExtents`...
- `static PropsInSphere(WorldPosition center, double radius, EntityId exclude = default(EntityId), int max = 4096) -> EntityQueryResult` `1.0.0` — Props with a registered collider whose origin is at most `radius` metres from `center`, nearest first.
- `static RaycastVoxels(WorldPosition from, WorldPosition to, byte realm = 0) -> VoxelRayResult` — The first voxel surface on the segment from `from` to `to`.
- `static RayUsage() -> RayBudgetUsage?` `0.2.80` — What the shared ray budget (64 rays and 500 microseconds of ray time a server step by default, for every mod and...
- `static ReadCells(WorldKind world, WorldPosition from, int sizeX, int sizeY, int sizeZ) -> CellBoxReading` `1.0.0` — The game's own half-metre cells of a box as they are now, in the server's world or in the world the player's own...
- `static RequestPath(QueryPathRequest request) -> QueryPathTicket` — Asks for a walking route.
- `static RevalidateBodyPlacement(BodyPlacementCandidate candidate, BodyPlacementRequest request) -> BodyPlacementResult` `0.2.58` — Repeats the checks with the supplied current request.
- `static ShapeCast(WorldKind world, WorldPosition from, WorldPosition to, CastShape shape) -> ShapeCastReading` `0.2.74` — How far a ball or a box is free on the straight way from `from` to `to` (its middle), in the server's world or in...
- `static ShroudAt(WorldPosition at) -> ShroudReading` `0.2.74` — Whether `at` is in the shroud, and whether a player can live there, by the game's own shroud sample of the server world.
- `static VoxelLineOfSight(EntityId from, EntityId to, VoxelSightOptions? options = null) -> VoxelSightResult` — Whether voxels stand between two entities: a voxel ray from one's position to the other's, each with its offset...
- `static VoxelLineOfSightBetween(WorldPosition from, WorldPosition to, VoxelSightOptions? options = null) -> VoxelSightResult` `0.2.56` — Whether voxels stand between two points (since 0.2.0-dev.32.37): the point-to-point form of...
- `static WaterArea(WorldPosition center, double halfExtent, double spacing, double maxRise = 0) -> WaterAreaReading` `0.2.42` — The server's water over the square of half side `halfExtent` round `center`, every `spacing` metres along X and Z at...
- `static WaterAt(WorldPosition at) -> WaterReading` `0.2.42` — Whether `at` is under the server's water (one in-water test).
- `static WaterAvailable { get; } -> bool` `0.2.42` — True when the water questions work here: kiln.queries has them and `queries.water` is on.
- `static WaterDepth(WorldPosition at, double maxRise = 4) -> WaterReading` `0.2.42` — Whether `at` is under the server's water and how far the water reaches above it, looked up to `maxRise` metres (0.25...

## QueryCancelResult `0.2.3` — The answer of `Queries.CancelPath`.
- `QueryCancelResult(bool Ok, string? Reason, ulong Request)`
- `Ok { get; init; } -> bool` — True when a request of the calling mod that had not ended was ended as `QueryPathStatus.Cancelled`.
- `Reason { get; init; } -> string?` — Why not; `UnknownRequest` when the request is unknown, another mod's or already ended.
- `Request { get; init; } -> ulong` — The request id that was asked about.

## QueryPathMove `0.2.3` — How a point of a route is reached from the one before it (the game's PathMoveType).
enum: Walk, Fly, JumpUp, JumpDown, JumpAcross, OpenDoor, Swim, Dive, WalkUnderWater, FlyThroughWater

## QueryPathPoint `0.2.3` — One point of a route.
- `QueryPathPoint(WorldPosition Position, byte RawMove)`
- `Move { get; } -> QueryPathMove?` — How this point is reached from the one before it; null when `QueryPathPoint.RawMove` is not one of the known...
- `Position { get; init; } -> WorldPosition` — Where the point is in the world.
- `RawMove { get; init; } -> byte` — The game's move byte as it came; `QueryPathPoint.Move` when Kiln knows it.

## QueryPathRequest `0.2.3` — A question to the game's path search: a walking route from `From` to `To`, at most 200 m apart.
- `QueryPathRequest(EntityId Anchor, WorldPosition From, WorldPosition To)`
- `Anchor { get; init; } -> EntityId` — An entity the game's query is made for.
- `ClosestFallback { get; init; } -> bool` — When the target has no node, allow the closest one.
- `From { get; init; } -> WorldPosition` — Where the route starts.
- `HorizontalSpace { get; init; } -> double` — Free space the route needs sideways, in metres, as the game's query takes it (0 to 16; rounded up to half metres).
- `MaxIterations { get; init; } -> uint` — The search's iteration limit, 1 to 65535.
- `To { get; init; } -> WorldPosition` — Where the route should end.
- `VerticalSpace { get; init; } -> double` — Free space the route needs upwards, in metres.

## QueryPathResult `0.2.3` — A route as it was at the step the game answered: a copy, nothing live.
- `QueryPathResult(bool Ok, string? Reason, ulong Request, uint Generation, QueryPathStatus Status, byte? GameResult, bool ReachesTarget, IReadOnlyList<QueryPathPoint> Points, double Length, uint Steps)`
- `GameResult { get; init; } -> byte?` — The game's own result code, when it gave one.
- `Generation { get; init; } -> uint` — The server world the request belongs to (worlds since the process started); 0 when it was refused at once.
- `Length { get; init; } -> double` — Metres along `Points`, for a found or partial route.
- `Ok { get; init; } -> bool` — True when the game gave a walking route: `QueryPathStatus.Found` or `QueryPathStatus.Partial`.
- `Points { get; init; } -> IReadOnlyList<QueryPathPoint>` — The route's points from start to end, a copy.
- `ReachesTarget { get; init; } -> bool` — True when the route's last point is at the target (`QueryPathStatus.Found`); false for a `QueryPathStatus.Partial`...
- `Reason { get; init; } -> string?` — Why there is no route (the game's word, or the refusal); null when `QueryPathResult.Ok`.
- `Request { get; init; } -> ulong` — The request's id (`QueryPathTicket.Request`); 0 when it was refused at once.
- `Status { get; init; } -> QueryPathStatus` — How the request ended.
- `Steps { get; init; } -> uint` — Server steps the request was worked on.

## QueryPathState `0.2.3` — Where a path request is.
enum: Created, Queued, Searching, Completed, Cancelled, TimedOut

## QueryPathStatus `0.2.3` — How a path request ended (or `QueryPathStatus.Pending`).
enum: Pending, Found, Partial, NoPath, NoStartNode, NoTargetNode, IterationLimit, OutOfMemory, NotLoadedOrUnknown, Cancelled, OwnerGone, TimedOut, Truncated, Refused, UnsupportedTraversal, MalformedResult, QueueFull, OwnerIdentityUnavailable, OutOfGrid, WorldClosed, OwnerRetired

## QueryPathTicket `0.2.3` — An admitted request (`QueryPathTicket.Ok`: `QueryPathTicket.Completion` ends some steps later) or a refusal (`QueryPathTicket.Completion` is complete already, with...
- `QueryPathTicket(bool Ok, string? Reason, ulong Request, Task<QueryPathResult> Completion)`
- `Completion { get; init; } -> Task<QueryPathResult>` — The task that ends with the result: some server steps later when admitted, already complete when refused.
- `Ok { get; init; } -> bool` — True when the request was admitted.
- `Reason { get; init; } -> string?` — Why the request was refused; null when `QueryPathTicket.Ok`.
- `Request { get; init; } -> ulong` — The request's id, for `Queries.CancelPath` and to match `PathQueryChangedEvent.Request`; 0 when refused.

## QueryReachabilityResult `0.2.3` — Whether the target can be walked to.
- `QueryReachabilityResult(bool Ok, string? Reason, bool Reachable, QueryPathStatus Status, byte? GameResult)`
- `GameResult { get; init; } -> byte?` — The game's own result code, when it gave one.
- `Ok { get; init; } -> bool` — True when the search gave an answer.
- `Reachable { get; init; } -> bool` — True when a walking route arrives at the target.
- `Reason { get; init; } -> string?` — Why nothing is known; null when `QueryReachabilityResult.Ok`.
- `Status { get; init; } -> QueryPathStatus` — How the search that answered ended.

## RayBudgetUsage `0.2.80` — What the shared ray budget gave in one finished server step (`Queries.RayUsage`).
- `MaxRays { get; } -> int` — The rays a step may use: `maxRaysPerStep`.
- `MaxTime { get; } -> TimeSpan` — The ray time a step may use: `maxRayMicrosecondsPerStep`.
- `Rays { get; } -> int` — Rays the budget gave in it, of `RayBudgetUsage.MaxRays`.
- `Refused { get; } -> int` — Rays it refused with `BudgetExceeded` (not `FrameBudget`, a mod's own frame-read limit).
- `Step { get; } -> ulong` — The server step read: the one before the step that runs now.
- `Time { get; } -> TimeSpan` — The game's ray time in it, of `RayBudgetUsage.MaxTime`.
- `Users { get; } -> IReadOnlyList<RayBudgetUser>` — Who asked in the step, given or refused, in the order each first asked.

## RayBudgetUser `0.2.80` — One user of the shared ray budget in a step (`Queries.RayUsage`).
- `DisplayName { get; } -> string` — Who, never null: the mod's name (also of a mod unloaded since), `Kiln` for Kiln's own rays (its native users, and...
- `Mod { get; } -> string?` — The mod's id (`kiln.mod.json`'s `id`); null for Kiln's own rays and any other owner.
- `Rays { get; } -> int` — Rays the budget gave it: the game was asked.
- `Refused { get; } -> int` — Rays refused with `BudgetExceeded`.
- `Time { get; } -> TimeSpan` — The game's ray time of its rays, as the budget counts it.

## ShapeCastReading `0.2.74` — How far a shape is free on its way (`Queries.ShapeCast`).
- `ShapeCastReading()`
- `ShapeCastReading(bool Ok, string? Reason, bool Hit, double Distance, double Length, WorldPosition Stop)`
- `Distance { get; init; } -> double` — Metres the shape is free from the start: `ShapeCastReading.Length` when nothing is in the way.
- `Free { get; } -> bool` — The whole way is known to be free.
- `Hit { get; init; } -> bool` — Something is in the way.
- `Length { get; init; } -> double` — Metres from the start to the end asked about.
- `Ok { get; init; } -> bool` — True when the way was read.
- `Reason { get; init; } -> string?` — Why it is not known; null when `ShapeCastReading.Ok`.
- `StartedInside { get; init; } -> bool` — The shape is already in something where it starts (`ShapeCastReading.Distance` 0).
- `Stop { get; init; } -> WorldPosition` — Where the shape's middle is after `ShapeCastReading.Distance`.

## ShroudKind `0.2.74` — What the shroud is at a place (`Queries.ShroudAt`), as the game tells it apart for a player.
enum: None, Cleared, Shroud, Deadly

## ShroudReading `0.2.74` — The shroud at one point.
- `ShroudReading(bool Ok, string? Reason, WorldPosition At, bool InShroud, ShroudKind Kind)`
- `At { get; init; } -> WorldPosition` — The point asked about.
- `Deadly { get; } -> bool` — A player cannot live there (`ShroudKind.Deadly`).
- `InShroud { get; init; } -> bool` — The point is in the shroud (`ShroudKind.Shroud` or `ShroudKind.Deadly`).
- `Kind { get; init; } -> ShroudKind` — What is there.
- `Level { get; init; } -> int` — The shroud's level there, 0 to 15; -1 where there is no shroud.
- `Ok { get; init; } -> bool` — True when the shroud there was read.
- `OnEdge { get; init; } -> bool` — The point is on the shroud's very edge, where the game itself keeps what a creature had before: `ShroudReading.Kind`...
- `Reason { get; init; } -> string?` — Why nothing is known; null when `ShroudReading.Ok`.
- `WorldLevel { get; init; } -> int` — The level the world has reached: shroud above it is deadly.

## VoxelRayHit `0.2.3` — Where a voxel ray met the first voxel surface: terrain or building voxels, nothing else.
- `VoxelRayHit(WorldPosition Position, double Distance, uint Material, ushort Voxel)`
- `Distance { get; init; } -> double` — Metres from the ray's start to `Position`.
- `Material { get; init; } -> uint` — The kind of surface there, as the game's hash of its name (dirt is 0x8f8dcf01).
- `Position { get; init; } -> WorldPosition` — Where the segment meets the voxel.
- `Voxel { get; init; } -> ushort` — The raw packed voxel.

## VoxelRayResult `0.2.3` — A voxel ray's answer.
- `VoxelRayResult(bool Ok, string? Reason, VoxelRayHit? Hit)`
- `Hit { get; init; } -> VoxelRayHit?` — The first voxel surface on the segment; null when it is clear, and when not `VoxelRayResult.Ok`.
- `Ok { get; init; } -> bool` — True when the segment was read: `Hit` is the answer.
- `Reason { get; init; } -> string?` — Why nothing is known; null when `VoxelRayResult.Ok`.

## VoxelSightOptions `0.2.3` — From where to where `Queries.VoxelLineOfSight` looks: offsets in metres along the world's axes (Y up) added to each entity's position.
- `FromOffset { get; init; } -> WorldPosition` — Metres added to the first entity's position for the ray's start.
- `Realm { get; init; } -> byte` — The realm both entities are in.
- `SeeDoors { get; init; } -> bool` `0.2.40` — Also see the game's doors, gates and hatches by their state: a closed (or closing) door on the line hides the other...
- `ToOffset { get; init; } -> WorldPosition` — Metres added to the second entity's position for the ray's end.

## VoxelSightResult `0.2.3` — Whether voxels stand between two entities.
- `VoxelSightResult(bool Ok, string? Reason, bool Visible, VoxelRayHit? Obstruction)`
- `BlockedAt { get; init; } -> double?` `0.2.56` — Metres from the line's start to what is in the way: the first voxel surface (`VoxelSightResult.Obstruction`'s...
- `Door { get; init; } -> DoorStateResult?` `0.2.40` — With `VoxelSightOptions.SeeDoors`: the door that decided the answer.
- `Obstruction { get; init; } -> VoxelRayHit?` — The first voxel surface in the way; null when `Visible`, when a closed door decided the answer, and when not...
- `Ok { get; init; } -> bool` — True when the line was read: `Visible` is the answer.
- `Reason { get; init; } -> string?` — Why nothing is known; null when `VoxelSightResult.Ok`.
- `Visible { get; init; } -> bool` — True when no voxel (and, with `VoxelSightOptions.SeeDoors`, no closed door) stands between the two entities.

## WaterAreaReading `0.2.42` — The server's water over a grid of points (`Queries.WaterArea`), row by row along X, then Z.
- `WaterAreaReading(bool Ok, string? Reason, IReadOnlyList<WaterReading> Samples, int Points)`
- `Ok { get; init; } -> bool` — True when every point was read.
- `Points { get; init; } -> int` — How many points the grid has.
- `Reason { get; init; } -> string?` — Why the rest is not known; null when `WaterAreaReading.Ok`.
- `Samples { get; init; } -> IReadOnlyList<WaterReading>` — The points read, each `WaterReading.Ok`.

## WaterReading `0.2.42` — The server's water at one point.
- `WaterReading(bool Ok, string? Reason, WorldPosition At, bool Wet, bool SurfaceFound, double Depth)`
- `At { get; init; } -> WorldPosition` — The point asked about.
- `Depth { get; init; } -> double` — Metres from the point up to the surface (lower bound, ~1 mm steps); 0 when dry or when no rise was asked for.
- `Ok { get; init; } -> bool` — True when the water was read.
- `Reason { get; init; } -> string?` — Why nothing is known; null when `WaterReading.Ok`.
- `SurfaceFound { get; init; } -> bool` — True when the surface is within the rise asked for: `Depth` is its height above the point.
- `Wet { get; init; } -> bool` — True when the point is under the water's surface.
