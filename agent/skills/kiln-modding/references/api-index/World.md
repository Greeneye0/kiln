# World (Kiln.World)

## AreaLease `0.2.42` — A kept area (`World.KeepAreaLoaded`): held by the mod that took it until it is disposed, its time runs out (renew it), the mod unloads, the server world stops, or...
- `Center { get; } -> WorldPosition` — The circle's centre, in metres.
- `DisplayName { get; } -> string` — A name for logs and UI: where and how far.
- `Dispose() -> void` — Releases the area.
- `End { get; } -> AreaLeaseEnd` — Live, or why it ended.
- `Id { get; } -> ulong` — The server's id of the lease (this process only).
- `IsActive { get; } -> bool` — True while it is held.
- `Parts { get; } -> KeepAreaParts` — The parts it gets now (a part whose hook faulted drops out); `KeepAreaParts.None` once ended.
- `PlayerSlot { get; } -> int?` — The player slot (`Player.Slot`) whose relevance it holds; null without a player.
- `Radius { get; } -> double` — The circle's radius, in metres.
- `Remaining { get; } -> TimeSpan` — How long until it expires; zero once ended.
- `Renew(TimeSpan? duration = null) -> bool` — Keeps it for `duration` from now (default `World.KeepAreaDefaultDuration`).

## AreaLeaseEnd `0.2.42` — Why a kept area ended (`AreaLease.End`).
enum: Live, Released, Expired, OwnerRetired, WorldStopped, PlayerLeft, Forgotten

## AttachmentArrival `0.2.80` — One screen's answer, never a rule for damage or dismounting.
- `AttachmentArrival()`
- `AttachmentArrival(AttachmentArrivalState State, float Progress)`
- `Easing { get; } -> bool` — Still easing into the seat on this screen.
- `Progress { get; init; } -> float` — Share of the way already drawn, from 0 to 1.
- `State { get; init; } -> AttachmentArrivalState` — What this screen did.

## AttachmentArrivalState `0.2.80` — What a screen did with the start of an attachment.
enum: None, Waiting, Easing, Seated, TooFar, NotDrawn, Unavailable, Interrupted

## AttachmentCurve `0.2.80` — How a child travels to its attachment on each screen.
enum: Even, EaseOut

## AttachmentEase `0.2.80` — Draw the child coming from its last picture.
- `AttachmentEase()`
- `AttachmentEase(TimeSpan Over, float MaxDistance = 16, AttachmentCurve Curve = AttachmentCurve.EaseOut)`
- `Curve { get; init; } -> AttachmentCurve` — How the position and shortest turn approach the seat.
- `Deconstruct(out TimeSpan Over, out float MaxDistance, out AttachmentCurve Curve) -> void`
- `Equals(AttachmentEase other) -> bool`
- `MaxDistance { get; init; } -> float` — Beyond this distance to the seat in metres, sit at once.
- `static operator !=(AttachmentEase left, AttachmentEase right) -> bool`
- `static operator ==(AttachmentEase left, AttachmentEase right) -> bool`
- `Over { get; init; } -> TimeSpan` — How long the way takes on each screen.

## AttachmentEntity `0.2.58` — A server-world entity incarnation captured for an attachment.
- `Id { get; } -> EntityId` — The entity's ID.
- `World { get; } -> ulong` — The world session in which this entity was captured.

## AttachmentHandle `0.2.58` — A mod's authority over one relation.
- `Arrival { get; } -> AttachmentArrival` `0.2.80` — The child player's own screen, as last reported to the server.
- `Current { get; } -> AttachmentSnapshot` — The latest verified state of this relation.
- `End() -> AttachmentSnapshot` — Requests a voluntary end.
- `Id { get; } -> ulong` — The unique, process-local ID of this relation.
- `Update(AttachmentOffset offset) -> AttachmentSnapshot` — Proposes a change to the local offset.

## AttachmentNotice `0.2.58` — An attachment proposal or confirmed result, identified by the relation ID.
- `AttachmentNotice()`
- `AttachmentNotice(AttachmentPhase Phase, AttachmentSnapshot Snapshot)`
- `Phase { get; init; } -> AttachmentPhase` — The stage of the attachment change being reported.
- `Snapshot { get; init; } -> AttachmentSnapshot` — The proposed or confirmed relation at that stage.

## AttachmentOffset `0.2.58` — A position in metres and a unit quaternion in the selected parent frame.
- `AttachmentOffset()`
- `AttachmentOffset(Vector3 Position, Quaternion Orientation)`
- `Orientation { get; init; } -> Quaternion` — Unit quaternion relative to the selected frame.
- `Position { get; init; } -> Vector3` — Position relative to the selected frame, in metres.

## AttachmentPhase `0.2.58` — A stage in the ordered stream of attachment notices.
enum: BeforeEnd, BeforeAttach, Attached, Updated, FinalEnd

## AttachmentReason `0.2.58` — Why an attachment change was refused or ended.
enum: None, Voluntary, Replaced, ParentGone, ChildGone, ParentDied, ChildDied, Disconnected, OwnerUnloaded, WorldEnded, CapabilityLost, EngineConflict, Vetoed, Busy, Stale, Cycle, GuardUnavailable, PointUnavailable, Invalid, NotOwner, WorldMismatch, Forced

## AttachmentRelation `0.2.58` — An attachment's requested endpoints, frame, and local offset.
- `AttachmentRelation()`
- `AttachmentRelation(AttachmentEntity Parent, AttachmentEntity Child, AttachmentTarget Target, AttachmentOffset Offset, bool InheritScale)`
- `Child { get; init; } -> AttachmentEntity` — The captured entity to carry.
- `EaseIn { get; init; } -> AttachmentEase?` `0.2.80` — Optional start on each screen for a root attachment.
- `InheritScale { get; init; } -> bool` — Whether the child follows the parent's scale.
- `Offset { get; init; } -> AttachmentOffset` — The child's position and orientation in that frame.
- `Parent { get; init; } -> AttachmentEntity` — The captured entity that carries the child.
- `Target { get; init; } -> AttachmentTarget` — The root or animated slot on the parent that supplies the frame.

## Attachments `0.2.58` — Server-world attachments with generation checks and mod ownership.
- `static Attach(AttachmentRelation relation) -> AttachmentStart` — Proposes a relation or replaces this mod's current relation for the child.
- `static Capture(EntityRef entity) -> AttachmentEntity?` — Captures this entity's world and generation.
- `static RootAvailable { get; } -> bool` — Whether the root attachment program is available in the current world.
- `static ScreenArrival(EntityId child) -> AttachmentArrival` `0.2.80` — How far this screen has drawn a child into its seat, including other players and plain root attachments.
- `static Watch(Func<AttachmentNotice, bool> callback) -> IDisposable` — Watches attachment changes until disposed or this mod unloads.

## AttachmentSnapshot `0.2.58` — The observed or proposed phase of a particular relation.
- `AttachmentSnapshot()`
- `AttachmentSnapshot(ulong Id, AttachmentStatus Status, AttachmentReason Reason, AttachmentRelation Relation)`
- `Id { get; init; } -> ulong` — The process-local relation identifier, or zero when no relation was issued.
- `Reason { get; init; } -> AttachmentReason` — The reason for refusal, teardown or replacement, when known.
- `Relation { get; init; } -> AttachmentRelation` — The proposed or observed endpoints and transform, when known.
- `Status { get; init; } -> AttachmentStatus` — The proposal's or relation's current phase.

## AttachmentStart `0.2.58` — The result of proposing an attachment.
- `AttachmentStart(AttachmentHandle? Handle, AttachmentSnapshot Snapshot)`
- `Handle { get; init; } -> AttachmentHandle?` — The owned handle for an accepted proposal, or null when the proposal was refused.
- `Ok { get; } -> bool` — Whether the attachment proposal was accepted.
- `Reason { get; } -> string?` — Why Kiln refused this proposal.
- `Snapshot { get; init; } -> AttachmentSnapshot` — The pending proposal or the reason for refusal.

## AttachmentStatus `0.2.58` — The current phase of the attachment.
enum: Refused, Pending, Active, Ending, Ended

## AttachmentTarget `0.2.58` — The parent frame in which an attachment's offset is applied.
- `static Point(byte slot) -> AttachmentTarget` — A numbered server animation slot.
- `static Root { get; } -> AttachmentTarget` — The body's root frame.

## AttributeValueChangedEvent `0.2.4` — The typed face of a `ComponentValueChangedEvent` of Health, Stamina, Mana or Fuel whose current or maximum value changed: the values as the game's attribute code...
- `AttributeValueChangedEvent(ComponentValueChangedEvent change, ObservedAttribute attribute, int before, int after, int maximumBefore, int maximumAfter)`
- `After { get; } -> int` — The current value after.
- `Attribute { get; } -> ObservedAttribute` — Which attribute.
- `Before { get; } -> int` — The current value before (the game's signed integer; Fuel in units).
- `Change { get; } -> ComponentValueChangedEvent` — The raw change it is about.
- `Involves(EntityId entity) -> bool`
- `MaximumAfter { get; } -> int` — The maximum after.
- `MaximumBefore { get; } -> int` — The maximum before.

## ChangeOrigin `0.2.4` — Who changed a component (`ComponentValueChangedEvent.Origin`).
enum: Unknown, Game, Kiln, Mixed

## ClientComponentWrittenEvent `0.2.4` — A mod's client or prediction program (`EcsPrograms.TryBind`) changed a component of an entity of this player's client world (or prediction storage) through...
- `After { get; } -> ReadOnlyMemory<byte>` — The bytes written.
- `Before { get; } -> ReadOnlyMemory<byte>` — The component's bytes before the write.
- `Component { get; } -> string` — The component's short name, as the program wrote it.
- `Entity { get; } -> EntityId` — The entity (an id of that client world: the same number may name another entity in the server world).
- `Involves(EntityId entity) -> bool`
- `World { get; } -> WorldKind` — `WorldKind.Client`, or `WorldKind.Prediction` for a prediction program.
- `Writer { get; } -> string` — Who wrote: `"<modid>/program:<key>"` (the program's key in the mod's kiln.programs.json).

## ComponentChanges `0.2.4` — Named component watches.
- `const Capability = "events.component_net" -> string` — The capability row: `events.component_net`.
- `static Resume(ComponentWatch watch) -> ComponentWatchResult` — Resumes a suspended watch from scratch: its roots must still be the same lives, and it must fit the budgets again.
- `static Watch(ComponentWatchRequest request) -> ComponentWatchResult` — Starts a watch.

## ComponentExchangedEvent `0.2.16` — A task changed a component by compare-exchange (`WorldConcurrent.TryCompareExchange`, or a native service's).
- `ComponentExchangedEvent(EntityId entity, uint generation, uint componentHash, ulong session, ulong step, string? mod)` — Makes the event (Kiln posts it; a mod or a test may make one to test its handler).
- `ComponentHash { get; } -> uint` — The component's hash (compare with `World.ComponentHash`).
- `Entity { get; } -> EntityId` — The entity whose component was written.
- `Generation { get; } -> uint` — Its generation at the write.
- `Involves(EntityId entity) -> bool`
- `Is(string component) -> bool` — The component is `component` (a short or qualified name).
- `Mod { get; } -> string?` — The id of the mod that wrote it, or null when it was not a mod (a native service).
- `Session { get; } -> ulong` — The server world's session.
- `Step { get; } -> ulong` — The server step the write was made after.
- `World { get; } -> WorldKind` — The world: always `WorldKind.Server`.

## ComponentSet `0.2.16` — The components one `WorldConcurrent.ReadMany` reads, in order.
- `ComponentSet(params string[] components)` — The components, by the engine's short names.
- `Count { get; } -> int` — How many components.
- `this[int index] { get; } -> string` — The name at `index`.

## ComponentValueChangedEvent `0.2.4` — A watched component changed (`ComponentChanges.Watch`): its bytes before and after the step's interval (from one compare to the next: the simulation and the Post and...
- `ComponentValueChangedEvent(EventEntityKey key, string component, byte[] before, byte[] after, ulong step, ChangeOrigin origin, string? sourceMod, IEnumerable<ulong> tokens, IEnumerable<EntityId> roots, IEnumerable<ulong> watches)` — Makes the event (Kiln posts it; a mod or a test may make one to test its handler).
- `After { get; } -> ReadOnlyMemory<byte>` — The bytes after (a copy); empty when the component is absent now or larger than 256 bytes.
- `Before { get; } -> ReadOnlyMemory<byte>` — The bytes before (a copy); empty when the component was absent or larger than 256 bytes.
- `Component { get; } -> string` — The component's short name: Health, Stamina, Mana, Fuel, Inventory or SlotSelection.
- `Entity { get; } -> EntityId` — The entity whose component changed.
- `Involves(EntityId entity) -> bool`
- `IsPresent { get; } -> bool` — True when the component is there now.
- `Key { get; } -> EventEntityKey` — Which life of the entity: a root's is kiln.decisions' key (its spawn time or player session); an entity reached...
- `OperationTokens { get; } -> IReadOnlyList<ulong>` — The operation tokens of the writes Kiln's writers reported in the interval (at most 32).
- `Origin { get; } -> ChangeOrigin` — Who changed it, as far as Kiln knows (`ChangeOrigin`).
- `RootEntities { get; } -> IReadOnlyList<EntityId>` — The watched roots this entity belongs to (itself, or the players whose inventory holds it).
- `SourceMod { get; } -> string?` — The reporting sources (a mod's id, or a Kiln service such as `kiln.combat`), several joined by `", "`; the native...
- `Step { get; } -> ulong` — The step whose compare saw it.
- `WasPresent { get; } -> bool` — True when the component was there before.
- `WatchIds { get; } -> IReadOnlyList<ulong>` — The watches that cover the pair.
- `World { get; } -> WorldKind` — The world: always `WorldKind.Server` in this version.

## ComponentWatch `0.2.4` — One watch (`ComponentChanges.Watch`).
- `Dispose() -> void` — Stops the watch: no change of it is reported from the next step on.
- `Id { get; } -> ulong` — The service's id of the watch (on `ComponentValueChangedEvent.WatchIds`).
- `LastCompleteStep { get; } -> ulong` — The last step whose changes it reported completely.
- `Pairs { get; } -> int` — The present (entity, component) pairs it covered at its last refresh.
- `Reason { get; } -> string?` — Why it is suspended or ended; null while ready.
- `Request { get; } -> ComponentWatchRequest` — What it was made for.
- `State { get; } -> ComponentWatchState` — Its state as of this step's Pre (a change raises `ComponentWatchStateChangedEvent`).
- `World { get; } -> WorldKind` — The world it watches: always `WorldKind.Server` in this version.

## ComponentWatchExpansion `0.2.4` — Whether a watch reaches past its roots.
enum: None, PlayerInventoryAndItems

## ComponentWatchRequest `0.2.4` — What to watch (`ComponentChanges.Watch`).
- `ComponentWatchRequest(ComponentWatchScope Scope, IReadOnlyList<EntityId> Entities, ObservedComponents Components, ComponentWatchExpansion Expansion = ComponentWatchExpansion.None)`
- `Components { get; init; } -> ObservedComponents` — A nonempty set of the six.
- `Entities { get; init; } -> IReadOnlyList<EntityId>` — The roots for `ComponentWatchScope.Entities`: 1 to 128 distinct entities; empty for `ComponentWatchScope.Players`.
- `Expansion { get; init; } -> ComponentWatchExpansion` — Whether linked inventories and their item entities are watched too.
- `Scope { get; init; } -> ComponentWatchScope` — The listed entities, or every player in the game.

## ComponentWatchResult `0.2.4` — The answer of `ComponentChanges.Watch` and `ComponentChanges.Resume`.
- `ComponentWatchResult(bool Ok, string? Reason, ComponentWatch? Watch, int Pairs)`
- `Ok { get; init; } -> bool` — True: the watch is ready.
- `Pairs { get; init; } -> int` — The present (entity, component) pairs it covers, or would have needed.
- `Reason { get; init; } -> string?` — Why not (a budget, a root that cannot be followed, no server world); null when `Ok`.
- `Watch { get; init; } -> ComponentWatch?` — The watch (for Watch: null when it was not made, except for a call of a mod that has unloaded, since 1.0: a watch...

## ComponentWatchScope `0.2.4` — What a watch follows.
enum: Entities, Players

## ComponentWatchState `0.2.4` — A watch's state (`ComponentWatch.State`, `ComponentWatchStateChangedEvent`).
enum: Ready, SuspendedBudget, SuspendedMetadata, Disposed

## ComponentWatchStateChangedEvent `0.2.4` — A watch was suspended or ended by Kiln (a budget, a root that cannot be followed, a queue that was not read, the world's end, its mod's unload).
- `ComponentWatchStateChangedEvent(ulong watchId, ComponentWatchState state, string? reason, ulong lastCompleteStep)`
- `LastCompleteStep { get; } -> ulong` — The last step whose changes it reported completely.
- `Reason { get; } -> string?` — Why.
- `State { get; } -> ComponentWatchState` — Its new state.
- `WatchId { get; } -> ulong` — The watch.

## ComponentWritePolicy `0.2.16` — Whether a task may write a component, and why not (`WorldConcurrent.WritePolicy`).
- `Budget { get; } -> int` — The engine's per-component write budget in bytes (0 without a gate).
- `Component { get; } -> string` — The component asked about.
- `IsPlain { get; } -> bool` — Its type holds plain values only.
- `IsTracked { get; } -> bool` — The engine tracks changes to it (either category).
- `IsWritable { get; } -> bool` — A task may write it with `WorldConcurrent.TryCompareExchange`.
- `Reason { get; } -> WriteReason` — The first rule that refused it (`WriteReason.None` when writable).
- `Size { get; } -> int` — The component's registered size: the only size a value may have (0 when unknown).
- `Status { get; } -> ExchangeStatus` — `ExchangeStatus.Ok` (writable), `ExchangeStatus.NotWritable`, `ExchangeStatus.Unavailable` or...
- `Text { get; } -> string` — The same in words ("" when writable).
- `TrackingKnown { get; } -> bool` — The engine's change-tracking bits were read.

## ComponentWrittenEvent `0.2.2` — A mod changed a component: posted on the tick thread when a tracked write's answer arrives, one step after the call (two when the game writes the type too), for every...
- `Component { get; } -> string` — The component's short name.
- `Entity { get; } -> EntityId` — The entity whose component changed.
- `Involves(EntityId entity) -> bool`
- `ModId { get; } -> string?` — The id of the mod that wrote; null for Kiln's own tools.
- `Result { get; } -> WorldWriteResult` — The write's answer: the bytes before and after, who else writes the type, whether the save tracks it.
- `Writer { get; } -> string?` `0.2.4` — Who wrote: the mod's id for a tracked write through `World` (null for Kiln's own tools), or...
- `Writers { get; } -> IReadOnlyList<string>` `0.2.4` — Every writer of the component in that step, `ComponentWrittenEvent.Writer` first, each once (one entry for a tracked...

## ConcurrentCopy `0.2.16` — The outcome of `WorldConcurrent.ReadBytes`.
- `Required { get; } -> int` — The component's size, when it is known (`ReadStatus.Ok` and `ReadStatus.TooSmall`); else 0.
- `Status { get; } -> ReadStatus` — What happened.
- `Written { get; } -> int` — Bytes copied into the buffer: the whole component on `ReadStatus.Ok`, else 0.

## ConcurrentEntity `0.2.16` — An entity as `WorldConcurrent.Open` found it: its id, generation, world and session.
- `Equals(ConcurrentEntity other) -> bool`
- `Generation { get; } -> uint` — The id's generation when it was opened.
- `Id { get; } -> EntityId` — The entity's id.
- `IsNone { get; } -> bool` — True for `default`: no entity.
- `static operator !=(ConcurrentEntity left, ConcurrentEntity right) -> bool` — Not the same ref.
- `static operator ==(ConcurrentEntity left, ConcurrentEntity right) -> bool` — Same entity, generation, world, session, layout and load.
- `Session { get; } -> ulong` — The world's session when it was opened (a new world, a new session).
- `World { get; } -> WorldKind` — The world it belongs to.

## ConcurrentQueryResult `0.2.16` — The outcome of `WorldConcurrent.Query`.
- `Count { get; } -> int` — Refs written to the start of the buffer (`ReadStatus.Ok`), else 0.
- `Required { get; } -> int` — The number of matches (`ReadStatus.Ok` and `ReadStatus.TooSmall`); else 0.
- `Status { get; } -> ReadStatus` — What happened.

## `ConcurrentRead<T>` `0.2.16` — A value read by `WorldConcurrent`, with its status.
- `IsOk { get; } -> bool` — `ConcurrentRead.Status` is `ReadStatus.Ok`.
- `Status { get; } -> ReadStatus` — What happened.
- `Value { get; } -> T` — The value when `ConcurrentRead.Status` is `ReadStatus.Ok`, else `default`.

## ConcurrentSnapshot `0.2.16` — Several components of one entity, from `WorldConcurrent.ReadMany`.
- `Bytes(int index) -> ReadOnlySpan<byte>` — The component's bytes when its status is `ReadStatus.Ok`, else empty.
- `Count { get; } -> int` — How many components were asked for.
- `Status { get; } -> ReadStatus` — The call's outcome: `ReadStatus.Ok` when the entity was read (each component then has its own status...
- `StatusOf(int index) -> ReadStatus` — The status of the component at `index` of the set.
- `TryGet<T>(int index, out T value) -> bool` — The first `sizeof(T)` bytes of the component at `index`; false when its status is not `ReadStatus.Ok` or it is...

## CreatureVisibilityRange `0.2.80` — Live effective visibility range of an entity on the server world (`World.GetEntityVisibilityRange`, `CreatureRef.VisibilityRangeInfo`).
- `CreatureVisibilityRange(float EffectiveMeters, float CustomMeters, VisibilityRangeSource Source, Guid Template, bool HasTemplate, bool Hooked)`
- `CustomMeters { get; init; } -> float` — Configured custom visibility range in metres (> 0), or 0 when the template follows the game's rule.
- `DisplayName { get; } -> string` — A readable description for logs and UI.
- `EffectiveMeters { get; init; } -> float` — Effective horizontal replication distance in metres (100, 200, custom metres, or `Single.PositiveInfinity` for...
- `HasTemplate { get; init; } -> bool` — True when the entity has a live template record.
- `Hooked { get; init; } -> bool` — True when the server's relevance hooks are installed.
- `Source { get; init; } -> VisibilityRangeSource` — Whether the effective range comes from the game's normal rule, `farCulling`, `alwaysRelevant` or a custom setting.
- `Template { get; init; } -> Guid` — The entity's template GUID (`Guid.Empty` when `HasTemplate` is false).

## EntityQuery `0.2.16` — A query for `WorldConcurrent.Query`: the entities of one world that have every listed component, optionally within `EntityQuery.Radius` metres of `EntityQuery.Center`.
- `EntityQuery()` — The entities of `world` that have all of `components` (the engine's short names, as `World.ComponentHash` takes them).
- `EntityQuery(WorldKind world, params string[] components)` — The entities of `world` that have all of `components` (the engine's short names, as `World.ComponentHash` takes them).
- `Center { get; init; } -> WorldPosition?` — With a value, only entities with a position within `EntityQuery.Radius` of it match (an entity with no position...
- `Components { get; } -> IReadOnlyList<string>` — The components every match has.
- `Mode { get; init; } -> ReadMode` — `ReadMode.FrameQuiet` runs the query's walks only while no server frame runs.
- `Radius { get; init; } -> double` — Metres, finite and above 0, when `EntityQuery.Center` is set.
- `World { get; } -> WorldKind` — The world queried.

## EntityScaleChangedEvent `0.2.3` — An entity's transform scale changed through `World.SetTransformScale`: posted for a write that was committed and changed the vector (none for...
- `Before { get; } -> Scale3` — The scale before.
- `Entity { get; } -> EntityId` — The entity.
- `Involves(EntityId entity) -> bool`
- `ModId { get; } -> string?` — The id of the mod that set it; null for Kiln's own tools.
- `Now { get; } -> Scale3` — The scale now.
- `Result { get; } -> EntityScaleResult` — The whole answer.

## EntityScaleResult `0.2.3` — The answer to `World.SetTransformScale`: the tracked write's, with the scale before and after decoded.
- `EntityScaleResult(EntityId Entity, Scale3? Before, Scale3 Requested, Scale3? Now, bool? Kept, WorldWriteStatus WorldWriteStatus, string? Reason, bool? SaveTracked, bool? ReplicationTracked)`
- `Before { get; init; } -> Scale3?` — The scale the entity had right before the write, in the step the write ran; null when nothing was read (refused...
- `Changed { get; } -> bool` — True when the scale changed (`WorldWriteStatus.Written` and another value than before).
- `Entity { get; init; } -> EntityId` — The entity.
- `Kept { get; init; } -> bool?` — For a component the game writes too: whether the scale was still there one step later (as `WorldWriteResult.Kept`)...
- `Now { get; init; } -> Scale3?` — The scale right after the write; null when nothing was read.
- `Ok { get; } -> bool` — True when the entity's transform holds the scale now: written, or it held it already.
- `Persisted { get; init; } -> bool?` — Whether Kiln recorded this scale for replay after a save and restart.
- `Reason { get; init; } -> string?` — Why it did not happen; null when `EntityScaleResult.Ok`.
- `ReplicationTracked { get; init; } -> bool?` — Whether it records it for replication (`WorldWriteResult.ReplicationTracked`); null when this build does not tell.
- `Requested { get; init; } -> Scale3` — The scale asked for.
- `SaveTracked { get; init; } -> bool?` — Whether the game's write tracking records CurrentTransform for the save (the write's own answer...
- `WorldWriteStatus { get; init; } -> WorldWriteStatus` — What became of the tracked write.

## EntitySet `0.2.2` — The entities of the server world that have every component of `EntitySet.With` and none of `EntitySet.Without`, as of the last `EntitySet.Refresh`.
- `const Capability = "world.find" -> string` — The capability entity sets need: `world.find` (kiln.world's pass over the entity map).
- `Contains(EntityId entity) -> bool` — Whether `entity` was in the set at the last `EntitySet.Refresh`.
- `Count { get; } -> int`
- `Entities { get; } -> IReadOnlyList<EntityId>` — The entities, in no particular order.
- `GetEnumerator() -> IEnumerator<EntityId>`
- `Refresh() -> EntitySet` — Reads the set again from the world.
- `With { get; } -> IReadOnlyList<string>` — The components every entity of the set has (short names).
- `Without { get; } -> IReadOnlyList<string>` — The components no entity of the set has.

## EntityTransform — An entity's world transform: position in metres, rotation, scale.
- `EntityTransform()`
- `EntityTransform(WorldPosition Position, Quaternion Rotation, Vector3 Scale)`
- `Position { get; init; } -> WorldPosition` — Where the entity is, in metres.
- `Rotation { get; init; } -> Quaternion` — Its orientation.
- `Scale { get; init; } -> Vector3` — Its scale on each axis.
- `YawDegrees { get; } -> double` — Heading about +Y (up) in degrees, 0..360.

## ExchangeBytesResult `0.2.16` — The outcome of `WorldConcurrent.TryCompareExchangeBytes`.
- `Flags { get; } -> ExchangeFlags` — The details (`ExchangeFlags.Confirmed`: the caller's `current` buffer was filled).
- `HoldTime { get; } -> TimeSpan` — How long Kiln held the engine's Scene word exclusively, from taking it to releasing it, before the rest of the...
- `IsOk { get; } -> bool` — `ExchangeBytesResult.Status` is `ExchangeStatus.Ok`.
- `Reason { get; } -> WriteReason` — Why, when it was refused.
- `Status { get; } -> ExchangeStatus` — What happened.
- `Written { get; } -> bool` — The bytes were written (not a no-op).

## ExchangeFlags `0.2.16` — What else a compare-exchange reports (kiln.world's KILN_MUTATION_* flags).
enum: None, Written, NoOp, Confirmed, RolledBack, TargetLatched, EventQueued

## `ExchangeResult<T>` `0.2.16` — The outcome of `WorldConcurrent.TryCompareExchange`.
- `Current { get; } -> T` — The value the write saw (`ExchangeFlags.Confirmed`): the written one on `ExchangeStatus.Ok`, the current one on...
- `Flags { get; } -> ExchangeFlags` — The details.
- `HoldTime { get; } -> TimeSpan` — How long Kiln held the engine's Scene word exclusively, from taking it to releasing it, before the rest of the...
- `IsOk { get; } -> bool` — `ExchangeResult.Status` is `ExchangeStatus.Ok`.
- `Reason { get; } -> WriteReason` — Why, when it was refused.
- `Status { get; } -> ExchangeStatus` — What happened.
- `Written { get; } -> bool` — The bytes were written (not a no-op).

## ExchangeStatus `0.2.16` — The outcome of a `WorldConcurrent` compare-exchange, and the status of a `ComponentWritePolicy`.
enum: Ok, Absent, Stale, Unreadable, Unavailable, Busy, Conflict, NotWritable, Uncertain

## KeepAreaParts `0.2.42` — What a kept area holds (`World.KeepAreaLoaded`).
enum: None, Cells, Creatures, Relevance

## KeepAreaResult `0.2.42` — The answer of `World.KeepAreaLoaded`.
- `KeepAreaResult(bool Ok, string? Reason, AreaLease? Lease)`
- `Lease { get; init; } -> AreaLease?` — The lease; null when not `KeepAreaResult.Ok`.
- `Ok { get; init; } -> bool` — True when the area is kept: `Lease` holds it.
- `Reason { get; init; } -> string?` — Why nothing is kept; null when `KeepAreaResult.Ok`.

## KeepAreaStatus `0.2.42` — What kiln.world.area did since the server started (diagnostics: `World.KeepAreaStatus`).
- `KeepAreaStatus()`
- `KeepAreaStatus(KeepAreaParts Parts, KeepAreaParts Hooked, int Leases, ulong HotPoints, ulong HotSkipped, ulong CreaturePoints, ulong CreatureSkipped, ulong CellsKept, ulong Faults)`
- `CellsKept { get; init; } -> ulong` — Scene cell unloads refused.
- `CreaturePoints { get; init; } -> ulong` — Points added to the despawn check's player list.
- `CreatureSkipped { get; init; } -> ulong` — Points that found no room in that list (16 places, players first).
- `Faults { get; init; } -> ulong` — Faults in the hooks (each turns its part off for the process).
- `Hooked { get; init; } -> KeepAreaParts` — The parts whose hook is in (a part is hooked when the first lease asks for it).
- `HotPoints { get; init; } -> ulong` — Second streaming points set for players (one per player and step).
- `HotSkipped { get; init; } -> ulong` — Steps a lease's point was left to the game (it set the point itself, or sends that player less).
- `Leases { get; init; } -> int` — Kept areas held now, by every mod.
- `Parts { get; init; } -> KeepAreaParts` — The parts that work on this build and have not faulted.

## Nearby — Entities near a point or another entity.
- `static Entities(EntityId center, double radius, string component) -> IReadOnlyList<EntityId>` — Entities with the per-entity component `component` within `radius` metres of `center`, nearest first; `center`...
- `static Entities(WorldPosition at, double radius, string component) -> IReadOnlyList<EntityId>` — Entities with `component` within `radius` metres of a point, nearest first.
- `static Within(IEnumerable<EntityId> candidates, EntityId center, double radius) -> IReadOnlyList<EntityId>` — The entities of `candidates` within `radius` metres of `center`, nearest first (center left out).
- `static Within(IEnumerable<EntityId> candidates, WorldPosition at, double radius) -> IReadOnlyList<EntityId>` — The entities of `candidates` within `radius` metres of a point, nearest first.

## ObservedAttribute `0.2.4` — An attribute whose typed values `AttributeValueChangedEvent` carries.
enum: Health, Stamina, Mana, Fuel

## ObservedComponents `0.2.4` — The components a `ComponentWatchRequest` can name (a set).
enum: None, Health, Stamina, Mana, Fuel, Inventory, SlotSelection, All

## ProgramAccessLimits `0.2.4` — The engine's limits on one program's access lists, as kiln.world checks them when a program is registered.
- `ProgramAccessLimits(uint Templates, uint ReadWrite, uint SingletonReads, uint SingletonWrites, uint OtherTemplates, uint OtherAccessors, uint EventsInOut, uint IteratorBytes)`
- `EventsInOut { get; init; } -> uint` — Event inputs and outputs together.
- `IteratorBytes { get; init; } -> uint` — The largest iterator.
- `OtherAccessors { get; init; } -> uint` — Other-entity reads and writes together.
- `OtherTemplates { get; init; } -> uint` — Other-entity template lists.
- `ReadWrite { get; init; } -> uint` — Read and write lists, with their optional ones, together.
- `SingletonReads { get; init; } -> uint` — Singletons read.
- `SingletonWrites { get; init; } -> uint` — Singletons written.
- `Templates { get; init; } -> uint` — Template lists (`tpl` and `tplOptional` together).

## ProgramBudgetResult `0.2.4` — The answer of `World.GetProgramBudget`: two budgets for the same world, read together.
- `ProgramBudgetResult(bool Ok, string? Reason, CapacityWorldToken? World, CapacityInfo KilnSlots, CapacityInfo EngineSlots, uint PerFileMax, ProgramAccessLimits AccessLimits)`
- `AccessLimits { get; init; } -> ProgramAccessLimits` — Each program's access limits (always filled).
- `EngineSlots { get; init; } -> CapacityInfo` — The world's own program table (896 entries): `CapacityInfo.GameUsed` the game's programs, `CapacityInfo.KilnUsed`...
- `KilnSlots { get; init; } -> CapacityInfo` — Kiln's own quota, for the process: 64 programs for Kiln's services, compat loaders and mods together.
- `Ok { get; init; } -> bool` — True when both budgets are ready for a live world.
- `PerFileMax { get; init; } -> uint` — Declarations a mod's `kiln.programs.json` may hold (32).
- `Reason { get; init; } -> string?` — Null when `Ok`; else the readiness name (`NoWorld`, `NotReady`, `AccountingMismatch`).
- `World { get; init; } -> CapacityWorldToken?` — The world the answer is for while it lives (also when it is not ready yet); null when there is no world of that kind.

## ReadMode `0.2.16` — How a `WorldConcurrent` read copies component bytes.
enum: Stable, FrameQuiet

## ReadStatus `0.2.16` — The outcome of a `WorldConcurrent` read.
enum: Ok, Absent, Stale, Unreadable, Unavailable, Busy, Unsupported, Changed, TooSmall, SizeMismatch

## RelevanceRangeStatus `0.2.80` — Diagnostics snapshot of `kiln.world.relevance` (`World.RelevanceRangeStatus`).
- `RelevanceRangeStatus()`
- `RelevanceRangeStatus(bool Available, bool Hooked, bool Faulted, int ActiveTemplates, int ActiveEntities, ulong ScalarHits, ulong Avx2Hits, ulong ObserverScans, ulong Faults, string Detail)`
- `ActiveEntities { get; init; } -> int` — Number of live server entities matched in the last observer pass.
- `ActiveTemplates { get; init; } -> int` — Number of templates with an active custom visibility range (> 0 m).
- `Available { get; init; } -> bool` — True when `world.relevance_range` resolved on this build and has not faulted.
- `Avx2Hits { get; init; } -> ulong` — Entities adjusted on the AVX2 relevance path.
- `Detail { get; init; } -> string` — Static diagnostic text (empty when available and healthy).
- `Faulted { get; init; } -> bool` — True when hook installation failed or a hook faulted at run time (turning only this feature off).
- `Faults { get; init; } -> ulong` — SEH faults caught in the relevance hooks.
- `Hooked { get; init; } -> bool` — True when the lazy hooks (`ObserverList`, `RelevanceScalar`, `RelevanceAvx2`) are installed.
- `ObserverScans { get; init; } -> ulong` — Server observer passes that refreshed the entity snapshot.
- `ScalarHits { get; init; } -> ulong` — Entities adjusted on the scalar relevance path.

## Scale3 `0.2.3` — The three scale factors of a transform (`keen::float3`): X, Y, Z, 12 bytes, sequential.
- `Scale3()`
- `Scale3(float X, float Y, float Z)`
- `IsValid { get; } -> bool` — Every factor is finite and above zero (what `World.SetTransformScale` takes).
- `static One { get; } -> Scale3` — 1, 1, 1: the size the game gave.
- `static Uniform(float factor) -> Scale3` — The same factor on every axis.
- `X { get; init; } -> float` — The factor along the entity's X axis.
- `Y { get; init; } -> float` — Along Y (up).
- `Z { get; init; } -> float` — Along Z.

## Teleport — Moves entities the way the game's own fast travel does (the engine's Teleport component): players, villagers, animals and creatures.
- `static Available { get; } -> bool` — True when teleport works on this build and the server world is running.
- `static CanCast { get; } -> bool` `1.0.0` — True when `Teleport.Cast` and `TeleportCastEvent` work on this game build.
- `static CanTravel(EntityId player) -> TravelCheck` `1.0.0` — Whether `player` may fast travel now, and if not why: what the game's check and Kiln's travel rules...
- `static CanWaitForGround { get; } -> bool` `1.0.0` — True when `TeleportOptions.WaitForGround`, `TeleportCastOptions.WaitForGround` and `PlayerRules.TravelWaitForGround`...
- `static Cast(EntityId player, WorldPosition target, TeleportCastOptions? options = null) -> TeleportCast` `1.0.0` — Makes `player` do the game's own travel action toward `target`: the character casts for a few seconds as after...
- `static CurrentCast(EntityId player) -> TeleportCast?` `1.0.0` — The travel action `player` runs now, or null.
- `static To(EntityId entity, WorldPosition target, TeleportOptions? options = null) -> Task<TeleportResult>` — Teleports `entity` to `target` (metres).
- `static ToEntity(EntityId entity, EntityId target, double offset = 1.5, TeleportOptions? options = null) -> Task<TeleportResult>` — Teleports `entity` next to `target` (e.g. a player to another player): `offset` metres beside it along +X, with the...
- `static ToSpawnPoint(EntityId entity, EntityId spawnPoint, TeleportOptions? options = null) -> Task<TeleportResult>` — Teleports `entity` onto a landing pad of a spawn point (an entity with PlayerSpawnPoint: flame altar, spire), as...

## TeleportCast `1.0.0` — One travel action of one player: what the game does when a player travels from the map or an altar.
- `Cancel() -> bool` — Stops the travel: the player is not moved.
- `Completion { get; } -> Task<TeleportCast>` — Completes with this cast when the player arrived or it was canceled.
- `End { get; } -> TeleportCastEnd` — Why it ended without a move.
- `From { get; } -> WorldPosition` — Where the player stood when it started (0 while `TeleportCastState.Waiting`).
- `FromGame { get; } -> bool` — True for the game's own travel (the map, an altar), false for one asked for with `Teleport.Cast`.
- `Player { get; } -> EntityId` — The player who travels.
- `Reason { get; } -> string` — For a cast that never started: why, in words.
- `Refused { get; } -> TravelRefusals` — With `TeleportCastEnd.Refused`: what refused it, a travel rule of the game or the glide or fall the character was in...
- `Running { get; } -> bool` — True until the player arrived or it was canceled.
- `SetTarget(WorldPosition target) -> bool` — Sends the travel somewhere else, the game's own too.
- `State { get; } -> TeleportCastState` — Where it is now.
- `Target { get; } -> WorldPosition?` — Where it goes.

## TeleportCastEnd `1.0.0` — Why a travel action ended without a move.
enum: None, Refused, ByMod, Hit, Moved, Interrupted, Died, Left, Mounted, Stopped, Busy, NotLoaded

## TeleportCastEvent `1.0.0` — A player's travel action changed: it started, reached its landing, arrived or was canceled.
- `Cast { get; } -> TeleportCast` — The travel action.
- `Involves(EntityId entity) -> bool` — True when `entity` is `TeleportCastEvent.Player`.
- `Player { get; } -> EntityId` — The player who travels.
- `State { get; } -> TeleportCastState` — What this event reports (`TeleportCast.State` is where it is now).

## TeleportCastOptions `1.0.0` — Options for `Teleport.Cast`.
- `static readonly Default -> TeleportCastOptions` — The defaults: a running cast is left alone, the game's travel rules don't apply, the player lands at the target and...
- `FindGround { get; init; } -> bool` — The game's ground search near the target.
- `GroundWait { get; init; } -> TimeSpan?` — With `TeleportCastOptions.WaitForGround`: the longest wait, as `TeleportOptions.GroundWait`.
- `OnGroundTimeout { get; init; } -> TeleportGroundTimeout` — With `TeleportCastOptions.WaitForGround`: what happens when the destination has not loaded in time.
- `Replace { get; init; } -> bool` — A travel action the player already has goes to this cast's target instead.
- `RespectTravelRules { get; init; } -> bool` — The game may refuse the cast as it refuses a travel from the map (in the Shroud, falling, under water).
- `WaitForGround { get; init; } -> bool` — After the travel action the player is moved only once the destination is loaded on the server.
- `YawDegrees { get; init; } -> double?` — Face this heading (degrees about +Y) on arrival; null keeps the one the game gives.

## TeleportCastState `1.0.0` — Where a travel action (`TeleportCast`) is.
enum: Waiting, Casting, Landing, Arrived, Canceled

## TeleportFlags — What was different about how a teleport ended; combine with the bitwise or.
enum: None, OffTarget, RawTarget, TimedOut, NotLoaded `1.0.0`

## TeleportGroundTimeout `1.0.0` — What happens to a waiting traveller whose destination has not loaded in time.
enum: Stay, Land

## TeleportOptions — Options for `Teleport`.
- `Checkpoint { get; init; } -> bool` — Players: also set a replication checkpoint, as the game's fast travel does (for long moves).
- `static readonly Default -> TeleportOptions` — The defaults: no ground search, the orientation is kept, no replication checkpoint.
- `Exact { get; init; } -> bool` `1.0.0` — Land exactly on the target: no ground search (`TeleportOptions.FindGround` is ignored), nothing beside the target...
- `FindGround { get; init; } -> bool` — The game's ground search: the nearest walkable spot within about 10 m (up or down) of the target.
- `GroundWait { get; init; } -> TimeSpan?` `1.0.0` — With `TeleportOptions.WaitForGround`: the longest wait, from 1 ms.
- `OnGroundTimeout { get; init; } -> TeleportGroundTimeout` `1.0.0` — With `TeleportOptions.WaitForGround`: what happens when the destination has not loaded in time.
- `WaitForGround { get; init; } -> bool` `1.0.0` — The entity is moved only once the destination is loaded on the server, so that it is never put into unloaded ground.
- `YawDegrees { get; init; } -> double?` — Face this heading (degrees about +Y) on arrival; null keeps the current orientation.

## TeleportResult — Outcome of one teleport.
- `TeleportResult(TeleportStatus Status, EntityId Entity, WorldPosition Position, WorldPosition Target, double Distance, TeleportFlags Flags, int Steps, string Reason)`
- `Distance { get; init; } -> double` — Metres between `Position` and `Target`.
- `Entity { get; init; } -> EntityId` — The entity that was asked to move.
- `Flags { get; init; } -> TeleportFlags` — What was different about how it ended.
- `Moved { get; } -> bool` — True when the entity was moved (`TeleportResult.Status` is `TeleportStatus.Moved`).
- `Ok { get; } -> bool` `0.2.2` — The entity was moved: `TeleportResult.Moved` (the contract's name for it).
- `Position { get; init; } -> WorldPosition` — Where the entity is now (when `TeleportStatus.Failed`: its last known position, or 0).
- `Reason { get; init; } -> string` — When `TeleportStatus.Failed`: why, in words; otherwise "".
- `Status { get; init; } -> TeleportStatus` — Whether the entity was moved.
- `Steps { get; init; } -> int` — Simulation steps from the request to this result.
- `Target { get; init; } -> WorldPosition` — The position that was asked for.

## TeleportStatus — How a teleport ended.
enum: Failed, Moved

## TravelCheck `1.0.0` — What a fast travel of one player would get now (`Teleport.CanTravel`).
- `TravelCheck(bool Known, TravelRefusals Refused, TravelRefusals GameRefused, bool Mounted)`
- `Allowed { get; } -> bool` — A travel may start now.
- `GameRefused { get; init; } -> TravelRefusals` — What the game alone would say.
- `Known { get; init; } -> bool` — True when the player and their state could be read.
- `Mounted { get; init; } -> bool` — True when the player sits on a creature: the travel rules are for a player on foot, so `Refused` is then the game's...
- `Refused { get; init; } -> TravelRefusals` — Why a travel would be refused now, with the travel rules taken into account (`TravelRefusals.None`: it may start).

## TravelRefusals `1.0.0` — Why the game would refuse a player's fast travel; combine with the bitwise or.
enum: None, InShroud, Falling, UnderWater, Gliding, Dead

## VisibilityRangeSource `0.2.80` — What decides a live entity's effective replication visibility range (`CreatureVisibilityRange.Source`).
enum: Normal, FarCulling, AlwaysRelevant, Custom

## WaitingTransformScale `0.2.4` — A kept transform scale currently waiting for positional identity.
- `WaitingTransformScale(string Mod, Guid? Template, WorldPosition Position, Scale3 Scale, string Reason)`
- `Mod { get; init; } -> string` — The mod that last set the scale.
- `Position { get; init; } -> WorldPosition` — The recorded place used for matching.
- `Reason { get; init; } -> string` — Why this record is waiting.
- `Scale { get; init; } -> Scale3` — The scale kept for replay.
- `Template { get; init; } -> Guid?` — The recorded entity template, if known.

## World — The server world's entities (kiln.world).
- `static Available { get; } -> bool` — True when kiln.world is loaded on this server build.
- `static ComponentHash(string name) -> uint` — FNV-1a-32 of `"keen::ecs::" + name` (the name as given when it already contains "::"): the engine's component hash...
- `static ComponentSize(EntityId entity, string component) -> int` — Size in bytes of the entity's component, or 0 when it has none.
- `static EntityCount { get; } -> int` — Entities in the server world.
- `static Exists(EntityId entity) -> bool` — True if the entity exists (has a world transform).
- `static Find(string component) -> IReadOnlyList<EntityId>` — Every entity that has the per-entity component `component` (one pass over the entity map).
- `static GetEntityVisibilityRange(EntityId entity) -> CreatureVisibilityRange?` `0.2.80` — Reads the live effective visibility range of `entity` in the active server world, or `null` when no server world...
- `static GetProgramBudget(CapacityWorldKind kind = CapacityWorldKind.Server) -> ProgramBudgetResult` `0.2.4` — The room for world programs, for the live world of `kind`: Kiln's own 64 program slots (process wide: Kiln's...
- `static GetTemplateVisibilityRange(Guid template) -> float` `0.2.80` — Reads the custom horizontal visibility range currently set for `template` in metres, or `0` when the template...
- `static GetWaitingTransformScales() -> IReadOnlyList<WaitingTransformScale>` `0.2.4` — Kept scales waiting for the calling mod (all mods in service context), on the tick thread.
- `static Has(EntityId entity, string component) -> bool` — True if the entity has the per-entity component `component`.
- `static KeepAreaAvailable { get; } -> bool` `0.2.42` — True when `World.KeepAreaLoaded` works here: kiln.world.area is loaded and at least one part works on this game...
- `const KeepAreaCapability = "world.keep_area" -> string` `0.2.42` — The capability row of `World.KeepAreaLoaded`: on when at least one part works on this build.
- `static readonly KeepAreaDefaultDuration -> TimeSpan` `0.2.42` — How long a kept area lives without a duration (5 minutes).
- `static KeepAreaLoaded(WorldPosition center, double radius, int? playerSlot = null, TimeSpan? duration = null) -> KeepAreaResult` `0.2.42` — Keeps the area within `radius` metres of `center` loaded, its spawned creatures alive and, with `playerSlot`...
- `static readonly KeepAreaMaxDuration -> TimeSpan` `0.2.42` — The longest a kept area lives before it is renewed (30 minutes).
- `const KeepAreaMaxLeases = 32 -> int` `0.2.42` — Kept areas on the server, every mod together.
- `const KeepAreaMaxPerMod = 8 -> int` `0.2.42` — Kept areas one mod may hold.
- `const KeepAreaMaxRadius = 256 -> double` `0.2.42` — The largest radius, in metres (one scene cell).
- `const KeepAreaMinRadius = 1 -> double` `0.2.42` — The smallest radius, in metres.
- `static KeepAreaParts { get; } -> KeepAreaParts` `0.2.42` — The parts a kept area gets on this build (and that have not faulted); `KeepAreaParts.None` without kiln.world.area.
- `static KeepAreaStatus { get; } -> KeepAreaStatus` `0.2.42` — What kiln.world.area did since the server started; default without it.
- `static Position(EntityId entity) -> WorldPosition?` — The entity's position in metres, or null when it does not exist or has no transform.
- `static Query(IEnumerable<string> with, IEnumerable<string>? without) -> EntitySet` `0.2.2` — The entities that have every one of `with` and none of `without`, read now.
- `static Query(params string[] with) -> EntitySet` `0.2.2` — The entities that have every one of `with` (component short names), read now.
- `static Query<T1, T2>() -> EntitySet` `0.2.2` — The entities that have both `T1` and `T2`, read now.
- `static Query<T>() -> EntitySet` `0.2.2` — The entities that have component `T`, read now.
- `static ReadBytes(EntityId entity, string component) -> byte[]?` — A copy of the entity's component bytes, or null.
- `static RelevanceRangeAvailable { get; } -> bool` `0.2.80` — True when per-template visibility range works here (`kiln.world.relevance` is loaded, `world.relevance_range`...
- `const RelevanceRangeCapability = "world.relevance_range" -> string` `0.2.80` — The capability row of per-template creature visibility range (`world.relevance_range`).
- `static RelevanceRangeStatus { get; } -> RelevanceRangeStatus` `0.2.80` — Diagnostics snapshot of `kiln.world.relevance`; default without the table.
- `static SetTransformScale(EntityId entity, Scale3 scale) -> Task<EntityScaleResult>` `0.2.3` — Sets the three scale factors of `entity`'s `CurrentTransform` through the game's write tracking: one tracked write...
- `static Status { get; } -> WorldStatus` — What works now (programs, a live server world, teleport, find).
- `static SupportsTrackedWrites { get; } -> bool` `0.2.2` — True when tracked writes work in this process right now (`Capabilities.Why` of `World.TrackedWritesCapability` says...
- `const TrackedWritesCapability = "world.tracked_writes" -> string` `0.2.2` — The capability of tracked writes: `world.tracked_writes`.
- `static Transform(EntityId entity) -> EntityTransform?` — The entity's CurrentTransform, or null.
- `const TransformScaleCapability = "world.transform_scale" -> string` `0.2.3` — The capability of `World.SetTransformScale`: `world.transform_scale`.
- `static TryGetPosition(EntityId entity, out WorldPosition position) -> bool` — Reads the entity's position like `World.Position`: false (and `position` is `default`) when it does not exist or has...
- `static TryRead<T>(EntityId entity, string component, out T value) -> bool` — Copies the first `sizeof(T)` bytes of the entity's component into `value`.
- `static TryWrite<T>(EntityId entity, string component, int offset, T value) -> bool` — Copies `value` into the entity's component at `offset`, as a raw store: the game is not told.
- `static Update<T>(EntityId entity, WorldChange<T> change) -> Task<WorldWriteResult>` `0.2.2` — Changes component `T` of `entity`: `change` gets the value the entity holds after the game's own programs of the...
- `static Write<T>(EntityId entity, T value) -> Task<WorldWriteResult>` `0.2.2` — Sets component `T` of `entity` to `value` through the game's write tracking, so the game's save and its replication...
- `static WriteAt<T>(EntityId entity, string component, int offset, T value) -> Task<WorldWriteResult>` `0.2.2` — Stores `value` at `offset` of a component through the game's write tracking (see `World.Write`): the tracked form of...
- `static WriteField(EntityId entity, string component, string path, object? value) -> Task<WorldWriteResult>` `0.2.2` — Sets one field of a component by its path in the game's own type (`"dataStorage[0]"`, `"scale"`), checked against...
- `static WriteInfo(string component) -> WorldWriteInfo` `0.2.2` — What kiln.world knows about writing component `component` from the calling mod: whether it is listed, which of the...
- `static WriteInfo<T>() -> WorldWriteInfo` `0.2.2` — `World.WriteInfo` for a generated component type.
- `static WriteRaw<T>(EntityId entity, string component, int offset, T value) -> bool` `0.2.2` — Copies `value` into the entity's component at `offset` at once, as a raw store: the game's write tracking is not...

## `WorldChange<T>` `0.2.2` — A change to a component, made on the value the entity holds at that moment (`World.Update`).
- `Invoke(ref T value) -> void`

## WorldConcurrent `0.2.16` — Entity and component reads from Kiln tasks (kiln.world's verified copies).
- `static CanWrite { get; } -> bool` — True when the writes work on this game build: kiln.world has them and says so.
- `const Capability = "world.ecs_read" -> string` — The capability row kiln.world reports for these reads; its text says why they are off.
- `static IsAvailable { get; } -> bool` — True when the reads work on this game build: kiln.world has them and Kiln has an exact engine profile that checks...
- `static IsPresent(WorldKind world) -> bool` — True when a world of `world` exists right now.
- `static Open(EntityId id, WorldKind world = WorldKind.Server) -> ConcurrentRead<ConcurrentEntity>` — The entity `id` of `world` as a ref for the other reads.
- `static OrOnTick<T>(KilnTaskContext ctx, Func<T> offTick, Func<T> onTick) -> Task<T>` — The fallback in one line: when the reads work here (`WorldConcurrent.IsAvailable`) `offTick` runs at once, in the...
- `static Query(in EntityQuery query, Span<ConcurrentEntity> into) -> ConcurrentQueryResult` — The entities that match `query`, as refs in ascending id, into `into`.
- `static Read<T>(ConcurrentEntity entity, string component, ReadMode mode = ReadMode.Stable) -> ConcurrentRead<T>` — The first `sizeof(T)` bytes of the entity's `component` (the whole component is copied and verified).
- `static ReadBytes(ConcurrentEntity entity, string component, Span<byte> into, ReadMode mode = ReadMode.Stable) -> ConcurrentCopy` — The whole `component` into `into`.
- `static ReadMany(ConcurrentEntity entity, ComponentSet components, ReadMode mode = ReadMode.Stable) -> ConcurrentSnapshot` — Several components of one entity in one call (one frame-quiet window for all of them with `ReadMode.FrameQuiet`).
- `static Template(ConcurrentEntity entity) -> ConcurrentRead<Guid>` — The template the entity was spawned from.
- `static TryCompareExchange<T>(ConcurrentEntity entity, string component, in T expected, in T desired) -> ExchangeResult<T>` — Compares the entity's whole `component` with `expected` and, only when they are equal, writes `desired`, under the...
- `static TryCompareExchangeBytes(ConcurrentEntity entity, string component, ReadOnlySpan<byte> expected, ReadOnlySpan<byte> desired, ReadOnlySpan<byte> mask = default(ReadOnlySpan<byte>), Span<byte> current = default(Span<byte>)) -> ExchangeBytesResult` — The same with bytes: `desired` merged under `mask` (a nonzero mask byte takes the byte from `desired`; an empty mask...
- `static Validate(ConcurrentEntity entity) -> ReadStatus` — Checks `entity` again: `ReadStatus.Ok` while it is the same entity in the same world, session, layout and mod load.
- `const WriteCapability = "world.ecs_write" -> string` — The capability row kiln.world reports for the writes; its text says why they are off.
- `static WritePolicy(string component, WorldKind world = WorldKind.Server) -> ComponentWritePolicy` — Whether a task may write `component` of `world`, and why not.

## WorldStatus — What kiln.world can do on this server build right now.
- `WorldStatus()`
- `WorldStatus(bool Programs, bool WorldLive, bool Teleport, bool Find, int KilnPrograms, int EnginePrograms, int EngineMax, int TeleportsPending, ulong WorldSteps)`
- `EngineMax { get; init; } -> int` — The table's capacity.
- `EnginePrograms { get; init; } -> int` — How many programs are in the server world's table.
- `Find { get; init; } -> bool` — True when entity search and `World.EntityCount` work on this build.
- `KilnPrograms { get; init; } -> int` — How many programs are registered through kiln.world (its own included).
- `Programs { get; init; } -> bool` — True when registering programs works on this build.
- `Teleport { get; init; } -> bool` — True when `Teleport` works on this build.
- `TeleportsPending { get; init; } -> int` — How many teleports are still waiting for their result.
- `WorldLive { get; init; } -> bool` — True when a server world exists and its programs ran in the last step.
- `WorldSteps { get; init; } -> ulong` — How many server-world steps kiln.world's own program ran in.

## WorldWriteInfo `0.2.2` — What kiln.world knows about writing one component type (`World.WriteInfo`).
- `WorldWriteInfo(string Component, WorldWriteState State, string? Reason, int GameWriterCount, IReadOnlyList<string> GameWriters, int InitWriterCount, bool? SaveTracked, bool? ReplicationTracked, bool Attribute, int ComponentSize)`
- `Attribute { get; init; } -> bool` — An attribute (Health, Stamina, Fuel): the game's formulas run after a write.
- `CanWrite { get; } -> bool` — `WorldWriteInfo.State` is `WorldWriteState.Ready`.
- `Component { get; init; } -> string` — The component's short name.
- `ComponentSize { get; init; } -> int` — The type's size in bytes on this build; 0 when not known.
- `FactsKnown { get; init; } -> bool` — False while the running server world has not published what it knows of the type (no world runs yet, or a new one is...
- `GameWriterCount { get; init; } -> int` — The game's own programs that write it on the server, every step they run.
- `GameWriters { get; init; } -> IReadOnlyList<string>` — The names of the first of them.
- `InitWriterCount { get; init; } -> int` — The game's programs that write it only when an entity is created.
- `Reason { get; init; } -> string?` — Why not, as a sentence that says what to do; null when `WorldWriteInfo.CanWrite`.
- `ReplicationTracked { get; init; } -> bool?` — Whether it records them for replication; null when this build does not tell (`WorldWriteResult.ReplicationTracked`).
- `SaveTracked { get; init; } -> bool?` — Whether the game's write tracking records changes of the type for the save; null when this build does not tell...
- `State { get; init; } -> WorldWriteState` — Whether the calling mod can write it right now.

## WorldWriteResult `0.2.2` — The answer to a tracked write (`World.Write`, `World.Update`, `World.WriteField`, `World.WriteAt`).
- `After { get; } -> ReadOnlyMemory<byte>` — The same bytes afterwards.
- `Attribute { get; } -> bool` — True for an attribute (Health, Stamina, Fuel): the game's formulas ran after the write, so `WorldWriteResult.After`...
- `Before { get; } -> ReadOnlyMemory<byte>` — The bytes the write named, as the component held them before; empty when nothing was read.
- `Changed { get; } -> bool` — True when bytes changed (`WorldWriteStatus.Written`).
- `Component { get; } -> string` — The component's short name.
- `ComponentSize { get; } -> int` — The size of the entity's component in bytes; 0 when it was not found.
- `Entity { get; } -> EntityId` — The entity.
- `GameWriterCount { get; } -> int` — How many of the game's own programs write this component type on the server.
- `GameWriters { get; } -> IReadOnlyList<string>` — The names of the first of those programs (`fuel_setup`, `actor_interaction`).
- `Kept { get; } -> bool?` — For a component the game writes too: whether the written bytes were still there one step later, after the game's...
- `Offset { get; } -> int` — The first byte written, within the component.
- `Ok { get; } -> bool` — True when the component holds the value now: written, or it held it already.
- `Reason { get; } -> string?` — Why it did not happen, as a sentence; null when `WorldWriteResult.Ok`.
- `ReplicationTracked { get; } -> bool?` — Whether the game's write tracking records a change of this component type for replication (the game's own per-type...
- `SaveTracked { get; } -> bool?` — Whether the game's write tracking records a change of this component type for the save (the game's own per-type...
- `Status { get; } -> WorldWriteStatus` — What became of the write.
- `Steps { get; } -> int` — Sim steps from the call to this answer.
- `WrittenOverBy { get; } -> string?` — For a write that was not `WorldWriteResult.Kept`: the policy of Kiln's that wrote over it in the step the write was...

## WorldWriteState `0.2.2` — Whether a component type can be written right now (`WorldWriteInfo.State`).
enum: Ready, Pending, NotDeclared, NotListed, UnknownComponent, OverLimit, Off, ListRefused

## WorldWriteStatus `0.2.2` — What became of a tracked write (`WorldWriteResult.Status`).
enum: Written, Unchanged, NoComponent, OutOfRange, NotDeclared, Refused, Faulted, Dropped, LayoutMismatch

## WriteReason `0.2.16` — The first rule that decided a compare-exchange or a policy (kiln.world's KILN_ECS_WRITE_WHY_* codes).
enum: None, NotServerWorld, NoProfile, NoWorld, Unregistered, Tracked, TrackingUnknown, NotPlain, Size, OverBudget, InFrame, Gate, EventsFull, TargetLatched, OwnerRetired, Ref, Compare, Fault, Readback, NotOwnersRef, RetireRace
