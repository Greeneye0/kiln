# Camera (Kiln.Camera)

## Camera `0.2.17` — Camera overrides.
- `static Changed -> Action<CameraChange>?` — Every change of every camera lease: applied, updated, ended (with the reason).
- `static CurrentOf(CameraEndpoint endpoint, EntityId player = default(EntityId)) -> CameraLeaseInfo?` `1.0.0` — The lease in force on one camera (Active or Ending), or null: the camera is the game's own, or only a Pending...
- `static End(CameraLease lease) -> Task<CameraResult>` — Ends a lease of the calling mod.
- `static GetCapabilities(CameraEndpoint endpoint, EntityId player = default(EntityId)) -> CameraCapability` — What the camera service can do for `endpoint`.
- `static GetVisual() -> CameraVisualResult` — The camera the newest frame was drawn with.
- `static InfoOf(CameraLease lease) -> CameraLeaseInfo?` `1.0.0` — The lease as kiln.camera holds it now: its state, the request in force and whose it is.
- `static Kick(CameraLease lease, Vector3 metres, TimeSpan rises, TimeSpan falls) -> CameraResult` `1.0.0` — Pushes the view of a visual lease once: a wing beat, a hoof on hard ground, a blow.
- `static LeasesOf(CameraEndpoint endpoint, EntityId player = default(EntityId)) -> IReadOnlyList<CameraLeaseInfo>` `1.0.0` — The live leases of one camera: the one in force (Active or Ending) first, then the one that waits to replace it...
- `static Set(EntityId player, CameraOverride request) -> Task<CameraResult>` — A camera request of the server for `player`: a mode lock (see `Camera.SetMode`), or visual parts for a player whose...
- `static SetLocal(CameraOverride request) -> Task<CameraResult>` — A camera for this client's own player: a path, a follow profile, a lens, a shake.
- `static SetMode(EntityId player, CameraMode mode, TimeSpan duration, CameraTransitionOverride transition = CameraTransitionOverride.None, int priority = 0) -> Task<CameraResult>` — Locks `player`'s camera to one of the game's own modes for `duration`.
- `static Update(CameraLease lease, CameraOverride replacement, CameraUpdateTiming timing = CameraUpdateTiming.Preserve) -> Task<CameraResult>` — Replaces the whole request of a lease (not a merge).

## CameraBlend `0.2.17` — How a visual request fades in and out, in whole milliseconds; both together at most the duration.
- `CameraBlend(TimeSpan In, TimeSpan Out)`
- `In { get; init; } -> TimeSpan` — The fade from what was on screen to the request, from the lease's start.
- `Out { get; init; } -> TimeSpan` — The fade back to the game's own view over the duration's last part (and after `Camera.End`).

## CameraCapability `0.2.17` — What the camera service can do here; one bit per capability row `camera.*`.
enum: None, ServerMode, LocalPose, LocalFov, LocalProfile, LocalShake, RenderedSnapshot, Remote, ResourceProfile, LocalAim `1.0.0`, LocalCloser `1.0.0`, LocalMotion `1.0.0`, LocalKick `1.0.0`, LocalTilt `1.0.0`, LocalCut `1.0.0`, LocalDetail `1.0.0`

## CameraChange `0.2.17` — A lease was applied, updated or ended (`Camera.Changed`).
- `CameraChange(CameraLease Lease, ulong Revision, CameraChangeKind Kind, CameraEndReason EndReason, CameraReason ReasonCode, string? Reason, ulong Frame)`
- `EndReason { get; init; } -> CameraEndReason` — Why it ended; `CameraEndReason.None` unless `Kind` is `CameraChangeKind.Ended`.
- `Frame { get; init; } -> ulong` — The client frame that showed it, when one confirmed it; else 0.
- `Kind { get; init; } -> CameraChangeKind` — Applied, updated or ended.
- `Lease { get; init; } -> CameraLease` — The lease that changed.
- `Reason { get; init; } -> string?` — The same in words for a log; null when there is none.
- `ReasonCode { get; init; } -> CameraReason` — The refusal or fault behind an end, to decide by; `CameraReason.None` when there is none.
- `Revision { get; init; } -> ulong` — The lease's revision in force after the change: 1 after the first apply, higher after each update.

## CameraChangeKind `0.2.17` — What happened to a lease (`CameraChange`).
enum: Applied, Updated, Ended

## CameraCloser `1.0.0` — How a `CameraCollisionPolicy.Closer` camera keeps clear of terrain and buildings.
- `BallMetres { get; init; } -> float` — The ball's radius in metres: how far the camera stays from rock.
- `In { get; init; } -> TimeSpan` — How long coming closer takes, in whole milliseconds: after that long 95 % of the way is done.
- `LeastMetres { get; init; } -> float` — The camera does not come nearer to the point it turns around than this, in metres, unless its place at that distance...
- `Out { get; init; } -> TimeSpan` — How long going back takes once there is room, in whole milliseconds: after that long 95 % of the way is done.

## CameraCollisionPolicy `0.2.17` — What a follow profile's camera does with terrain and buildings in its way.
enum: None, Closer `1.0.0`

## CameraCommitScope `0.2.17` — What an `Ok` result proves.
enum: None, ServerState, ClientFrame

## CameraCutSlope `1.0.0` — How a local camera cut follows a ramp.
- `CameraCutSlope()`
- `CameraCutSlope(double PointX, double PointZ, float RiseX, float RiseZ)`
- `DisplayName { get; } -> string` — Both rises in metres per metre, for a camera settings panel.
- `PointX { get; init; } -> double` — World X in metres where the cut height is given.
- `PointZ { get; init; } -> double` — World Z in metres where the cut height is given.
- `RiseX { get; init; } -> float` — Metres the cut rises for each metre east.
- `RiseZ { get; init; } -> float` — Metres the cut rises for each metre south.

## CameraEndpoint `0.2.17` — Whose camera a request is for, and who carries it out.
enum: ServerMode, Local, Remote

## CameraEndReason `0.2.17` — Why a lease ended.
enum: None, Released, Expired, TargetLost, PlayerLeft, WorldStopped, Superseded, CapabilityLost, OwnerRetired, PeerDisconnected, AuthorityTimeout, SafetyRejected, TransportTimeout, CancelledBeforeApply

## CameraInputPolicy `0.2.17` — What a request may touch besides the picture.
enum: VisualOnly, StockMode, AimToo

## CameraKey `0.2.17` — One key of a `CameraPath`.
- `CameraKey(TimeSpan At, CameraPose Pose, float? FieldOfViewDegrees = null)`
- `At { get; init; } -> TimeSpan` — When, from the lease's start, in whole milliseconds.
- `FieldOfViewDegrees { get; init; } -> float?` — The field of view then.
- `Pose { get; init; } -> CameraPose` — Where the camera is then.

## CameraLead `1.0.0` — The point a follow camera turns around runs ahead of its target along the flight: by the target's velocity times `CameraLead.Seconds`, at most `CameraLead.MostMetres`.
- `Ease { get; init; } -> TimeSpan` — How long a change takes, in whole milliseconds: after about this time it has arrived, softly at both ends.
- `MostMetres { get; init; } -> float` — Never further than this, in metres.
- `Seconds { get; init; } -> float` — How far ahead, in seconds of flight; negative: behind.

## CameraLease `0.2.17` — A camera request that was accepted: what `Camera.Update` and `Camera.End` take.
- `CameraLease()`
- `CameraLease(ulong Value, CameraEndpoint Endpoint, EntityId Player, uint SessionGeneration)`
- `Endpoint { get; init; } -> CameraEndpoint` — Whose camera, and who carries it out.
- `Player { get; init; } -> EntityId` — The player whose camera it is.
- `SessionGeneration { get; init; } -> uint` — The world the lease belongs to: it ends when that world stops.
- `Value { get; init; } -> ulong` — The lease's number; never reused while the game runs.

## CameraLeaseInfo `1.0.0` — One live camera lease as kiln.camera holds it now (`Camera.InfoOf`, `Camera.LeasesOf`, `Camera.CurrentOf`): its state, the request in force and whose it is.
- `DisplayName { get; init; } -> string` — Whose lease and what it does, for a player or an admin: "\<holder>: \<parts>".
- `Elapsed { get; init; } -> TimeSpan` — Time on the lease's clock as this process saw it, in whole milliseconds: from the step its first revision took...
- `FromServer { get; init; } -> bool` — A server's `Camera.Set` as this client shows it (a joined client, or a hosting client's own player): a...
- `Lease { get; init; } -> CameraLease` — The lease, as `CameraResult.Lease` gave it.
- `Mine { get; init; } -> bool` — The mod whose code reads it holds it (the same native owner: on a hosting client a mod's client and server instances...
- `Mod { get; init; } -> string?` — The id of the loaded mod that holds it; null when none does (Kiln's own, a native plugin, or a server's request...
- `Request { get; init; } -> CameraOverride` — The whole request in force (an `Camera.Update` replaces it whole); while `CameraLeaseState.Pending`, the one asked.
- `Revision { get; init; } -> ulong` — The revision in force: 1 after the first apply, higher after each update (as `CameraResult.Revision`); 0 while...
- `State { get; init; } -> CameraLeaseState` — Pending, Active or Ending.
- `UpdatePending { get; init; } -> bool` — An `Camera.Update` of it waits for its answer; `CameraLeaseInfo.Request` and `CameraLeaseInfo.Revision` are still...

## CameraLeaseState `1.0.0` — Where a live camera lease stands (`CameraLeaseInfo.State`).
enum: Pending, Active, Ending

## CameraLens `0.2.17` — A field of view, alone or next to a path, profile or shake.
- `CameraLens(float FieldOfViewDegrees)`
- `FieldOfViewDegrees { get; init; } -> float` — The vertical field of view, 1 to 179 degrees.

## CameraMode `0.2.17` — A stock camera mode of the game, for `Camera.SetMode`.
enum: EntityCamera, PlayerCameraSpawning, PlayerCameraSpawningDolly, PlayerCameraRespawning, PlayerCameraDefault, PlayerCameraDefaultTarget, PlayerCameraSprintingTarget, PlayerCameraSprinting, PlayerCameraRangedBowDefault, PlayerCameraRangedBowSneaking, PlayerCameraRangedStaffDefault, PlayerCameraRangedStaffSneaking, PlayerCameraHipfire, PlayerCameraHipfireStaffChanneling, PlayerCameraHipfireStaffChannelingTarget, PlayerCameraExecute, PlayerCameraIdle, PlayerCameraSneaking, PlayerCameraSitting, PlayerCameraCooking, PlayerCameraClimbing, PlayerCameraHookShot, PlayerCameraGlider, PlayerCameraSwimming, PlayerCameraDiving, PlayerCameraHeadDivingStart, PlayerCameraHeadDivingDefault, PlayerCameraDialogue, PlayerCameraAltar, PlayerCameraMotherFlame, PlayerCameraObelisk, PlayerCameraShroudForge, PlayerCameraBuildingAltar, PlayerCameraBuildingAreaDepositProp, PlayerCameraBuildingFirstPerson, PlayerCameraBuildingFirstPersonSneak, PlayerCameraBuildingThirdPerson, PlayerCameraBuildingFlySparkMode, PlayerCameraBuildingFlySparkModeSprinting, PlayerCameraFishing, PlayerCameraFishingHardFocusFloat, PlayerCameraFishingSoftFocusFloat, PlayerCameraFishingVictory, PlayerCameraFreeAimWandDefault, PlayerCameraFreeAimWandSprinting, PlayerCameraFreeAimWandSneaking

## CameraModeRequest `0.2.17` — A stock camera mode lock.
- `CameraModeRequest(CameraMode Mode, CameraTransitionOverride Transition = CameraTransitionOverride.None)`
- `Mode { get; init; } -> CameraMode` — The game's camera mode the player is held in.
- `Transition { get; init; } -> CameraTransitionOverride` — How the game moves into it; `CameraTransitionOverride.None`: the mode's own transition.

## CameraOverride `0.2.17` — One camera request.
- `CameraOverride(CameraModeRequest? Mode = null, CameraProfile? Profile = null, CameraPath? Path = null, CameraLens? Lens = null, CameraShake? Shake = null, TimeSpan Duration = default(TimeSpan), int Priority = 0, CameraBlend? Blend = null, CameraInputPolicy InputPolicy = CameraInputPolicy.VisualOnly)`
- `Blend { get; init; } -> CameraBlend?` — Fade in and out; null: none.
- `CutAbove { get; init; } -> float?` `1.0.0` — Hide the scene above this world Y in metres in the local view.
- `CutSlope { get; init; } -> CameraCutSlope?` `1.0.0` — Lean the cut through the given point.
- `DetailCentre { get; init; } -> WorldPosition?` `1.0.0` — Build fine terrain around this world point for the local view.
- `DetailRadius { get; init; } -> float?` `1.0.0` — Minimum full-detail radius in metres around `CameraOverride.DetailCentre`.
- `Duration { get; init; } -> TimeSpan` — How long the lease lasts, 1 ms to 120 s in whole milliseconds; zero means 10 s.
- `FarPlane { get; init; } -> float?` `1.0.0` — Local far clip distance in metres.
- `static FromJson(Json.JsonElement json) -> CameraOverride` — Reads one request object in a larger authoring document, with the rules of `CameraOverride.FromJson`.
- `static FromJson(string json) -> CameraOverride` — Reads an authored request: camelCase fields, exact enum names, position/vector/quaternion arrays, and integer...
- `InputPolicy { get; init; } -> CameraInputPolicy` — What the request may touch besides the picture.
- `Lens { get; init; } -> CameraLens?` — A field of view.
- `Mode { get; init; } -> CameraModeRequest?` — A stock camera mode lock.
- `NearPlane { get; init; } -> float?` `1.0.0` — Local near clip distance in metres.
- `Path { get; init; } -> CameraPath?` — A keyed camera.
- `Priority { get; init; } -> int` — -1000 to 1000.
- `Profile { get; init; } -> CameraProfile?` — A follow camera.
- `Shake { get; init; } -> CameraShake?` — A shake on top of whatever the view is.
- `ToJson() -> string` — Writes this request in the format `CameraOverride.FromJson` reads, after validating it.

## CameraPath `0.2.17` — A camera that moves through keys (a cutscene): positions go in straight lines, orientations the short way round; before the first key and after the last the camera...
- `CameraPath(IReadOnlyList<CameraKey> Keys)`
- `Keys { get; init; } -> IReadOnlyList<CameraKey>` — 1 to 256 keys with rising times, anywhere within +/-1,000,000 metres on each axis (no distance from the player).

## CameraPickRay `0.2.63` — A ray from a perspective camera through a pixel of the rendered frame.
- `CameraPickRay(WorldPosition Origin, WorldPosition Direction, double NearMetres, double FarMetres, ulong Frame, uint SessionGeneration)`
- `At(double metres) -> WorldPosition` — The world point `metres` along the ray from the camera, without clipping.
- `Direction { get; init; } -> WorldPosition` — Unit offset in world axes per metre along the ray, kept in double precision.
- `FarMetres { get; init; } -> double` — Distance from the origin along the ray to the far plane, inclusive.
- `Frame { get; init; } -> ulong` — The visual snapshot's frame number.
- `NearMetres { get; init; } -> double` — Distance from the origin along the ray to the near plane, exclusive.
- `Origin { get; init; } -> WorldPosition` — The camera's position in world metres.
- `SessionGeneration { get; init; } -> uint` — The snapshot's client world session.

## CameraPose `0.2.17` — Where a camera is and where it looks: +Z of `Rotation` is forward, +Y up.
- `CameraPose(WorldPosition Position, Quaternion Rotation)`
- `static LookAt(WorldPosition position, WorldPosition target, Vector3 up) -> CameraPose` — A camera at `position` looking at `target`, with `up` as the direction that is up on the screen (corrected to be...
- `Position { get; init; } -> WorldPosition` — World metres.
- `Rotation { get; init; } -> Quaternion` — A unit quaternion.

## CameraProfile `0.2.17` — A camera that follows an entity at a fixed distance.
- `CameraProfile(EntityId Follow, float Distance, Vector3 OffsetLocal, float OffsetWorldY = 0, CameraRotationMode RotationMode = CameraRotationMode.FreeOrbit, Quaternion? Rotation = null, CameraCollisionPolicy Collision = CameraCollisionPolicy.None)`
- `BySpeed { get; init; } -> IReadOnlyList<CameraSpeedRow>?` `1.0.0` — What the camera adds at which speed of its target: up to 16 rows with rising speeds and straight lines between them...
- `Closer { get; init; } -> CameraCloser?` `1.0.0` — The numbers of `CameraCollisionPolicy.Closer`; null: its defaults.
- `Collision { get; init; } -> CameraCollisionPolicy` — `CameraCollisionPolicy.None`: through terrain and buildings; `CameraCollisionPolicy.Closer`: it comes closer instead.
- `Distance { get; init; } -> float` — Metres from the pivot to the camera, 0 or more.
- `Follow { get; init; } -> EntityId` — The entity to follow; `EntityId.None`: the local player.
- `Lead { get; init; } -> CameraLead?` `1.0.0` — The point the camera turns around runs ahead of the target; null: it stays with it.
- `LockRotation { get; } -> bool` — Whether the profile fixes the orientation (any mode but `CameraRotationMode.FreeOrbit`).
- `OffsetLocal { get; init; } -> Vector3` — The pivot's offset from the target in the target's own axes, metres.
- `OffsetWorldY { get; init; } -> float` — The pivot's offset straight up, metres.
- `Rotation { get; init; } -> Quaternion?` — See `CameraRotationMode`; null is identity.
- `RotationMode { get; init; } -> CameraRotationMode` — Where the orientation comes from.
- `SpeedEase { get; init; } -> TimeSpan` `1.0.0` — How long the camera takes to follow a change of speed in `CameraProfile.BySpeed`, in whole milliseconds: after about...
- `Tilt { get; init; } -> CameraTilt?` `1.0.0` — The picture leans into the target's turns; null: it stays upright.
- `TrembleHz { get; init; } -> float` `1.0.0` — How many times a second the camera trembles where a row of `CameraProfile.BySpeed` says so...

## CameraProjection `0.2.17` — A world point on the screen.
- `CameraProjection(bool WithinDepth, bool OnScreen, Vector2? Pixel, float DepthMetres, ulong Frame)`
- `DepthMetres { get; init; } -> float` — Metres in front of the camera (negative: behind it).
- `Frame { get; init; } -> ulong` — The snapshot's frame.
- `OnScreen { get; init; } -> bool` — Inside the viewport including all four edges, before pixel rounding.
- `Pixel { get; init; } -> Vector2?` — Where; null when it is not within depth or the number does not fit a pixel.
- `WithinDepth { get; init; } -> bool` — Past the near plane and at or before the far plane.

## CameraReason `0.2.17` — Why a request was refused.
enum: None, Busy, AlreadyOwned, UnknownLease, ForeignOwner, WrongEndpoint, InputPolicyUnsupported, RequiresKilnClient, PeerUnavailable, Negotiation, TargetUnavailable, NoCameraFrame, StaleWorld, ExpiredUpdate, Collision, TransportTimeout, MalformedRemote, ResourceBusy, FrameFault, SnapshotBusy, SnapshotStale, Bounds, RateLimit, LeaseKind, Cancelled, ClientCapability, InsufficientLifetime, BodyTooLarge

## CameraResult `0.2.17` — The answer to a camera request.
- `CameraResult(bool Ok, string? Reason, CameraReason ReasonCode, CameraLease Lease, ulong Revision, CameraCommitScope CommitScope, bool MayHaveApplied = false, bool AlreadyEnded = false)`
- `AlreadyEnded { get; init; } -> bool` — `Camera.End` of a lease that had ended already; no second change event follows.
- `CommitScope { get; init; } -> CameraCommitScope` — What an Ok result proves.
- `Lease { get; init; } -> CameraLease` — The lease.
- `MayHaveApplied { get; init; } -> bool` — Not confirmed, but a frame may have shown it: end the lease.
- `Ok { get; init; } -> bool` — True when it happened: see `CommitScope` for what that proves.
- `Reason { get; init; } -> string?` — Why not, in words for a log; null when `Ok`.
- `ReasonCode { get; init; } -> CameraReason` — Why not, to decide by.
- `Revision { get; init; } -> ulong` — The lease's revision in force: 1 after the first apply, higher after each update.

## CameraRotationMode `0.2.17` — Where a follow profile takes its orientation from.
enum: FreeOrbit, FollowHeading, FixedWorld

## CameraShake `0.2.17` — A shake that moves the camera without turning it.
- `CameraShake(float AmplitudeMetres, float FrequencyHz, TimeSpan Falloff, uint Seed = 0)`
- `AmplitudeMetres { get; init; } -> float` — The largest displacement, 0 metres or more.
- `Falloff { get; init; } -> TimeSpan` — The shake fades over this last part of the duration; zero: full strength until the end.
- `FrequencyHz { get; init; } -> float` — 0 or more.
- `Seed { get; init; } -> uint` — Picks the shake's phases.

## CameraSpeedRow `1.0.0` — What a follow camera adds at one speed of its target (`CameraProfile.BySpeed`).
- `CameraSpeedRow(float MetresPerSecond, float AddMetres = 0, float AddDegrees = 0)`
- `AddDegrees { get; init; } -> float` — Added to the vertical field of view (the request's `CameraLens`, or the game's own); negative: narrower.
- `AddMetres { get; init; } -> float` — Added to the profile's distance; negative: nearer.
- `MetresPerSecond { get; init; } -> float` — The target's speed, all three directions together: 0 or more.
- `TrembleMetres { get; init; } -> float` — How far the camera trembles at that speed, in metres: 0 or more, and never further than this from its place.

## CameraTilt `1.0.0` — The picture leans into the turns of a follow camera's target: by `CameraTilt.DegreesPerTurnRate` for each degree a second its heading turns, at most...
- `DegreesPerTurnRate { get; init; } -> float` — Degrees of lean for each degree a second of turning; negative: to the outside.
- `Ease { get; init; } -> TimeSpan` — How long a change takes, in whole milliseconds: after about this time it has arrived, softly at both ends.
- `MostDegrees { get; init; } -> float` — Never more than this, in degrees.

## CameraTransitionOverride `0.2.17` — How the game moves into a locked stock mode.
enum: None, BlinkLerpSpeed, CameraTransitionLerpSpeed

## CameraUpdateTiming `0.2.17` — What `Camera.Update` does with the lease's clock.
enum: Preserve, Restart

## CameraVisualResult `0.2.17` — The answer of `Camera.GetVisual`.
- `CameraVisualResult(bool Ok, string? Reason, CameraReason ReasonCode, CameraVisualSnapshot? Snapshot)`
- `Ok { get; init; } -> bool` — True when `Snapshot` holds a frame's camera.
- `Reason { get; init; } -> string?` — Why not, in words for a log; null when `Ok`.
- `ReasonCode { get; init; } -> CameraReason` — Why not, to decide by; `CameraReason.None` when `Ok`.
- `Snapshot { get; init; } -> CameraVisualSnapshot?` — The newest frame's camera; null when not `Ok`.

## CameraVisualSnapshot `0.2.17` — The camera a frame was drawn with: after the game's own shake and after any camera override.
- `CameraVisualSnapshot(CameraPose Pose, float FieldOfViewDegrees, float AspectRatio, float NearPlane, float FarPlane, ulong Frame, ulong TargetSampleStep, uint SessionGeneration, TimeSpan Age)`
- `Age { get; init; } -> TimeSpan` — How old the snapshot was when it was read; never above 250 ms.
- `AspectRatio { get; init; } -> float` — The frame's width divided by its height.
- `FarPlane { get; init; } -> float` — The distance of the far clipping plane in front of the camera, in metres.
- `FieldOfViewDegrees { get; init; } -> float` — The frame's vertical field of view, in degrees.
- `Frame { get; init; } -> ulong` — Counts the frames this was taken from.
- `HeldCloserMetres { get; init; } -> float` `1.0.0` — How many metres nearer than its profile asks terrain or a building held a `CameraCollisionPolicy.Closer` camera in...
- `KickMetres { get; init; } -> Vector3` `1.0.0` — What `Camera.Kick` adds to the camera's place in this frame, in metres in the camera's own axes (+X, +Y up, +Z forward).
- `NearPlane { get; init; } -> float` — The distance of the near clipping plane in front of the camera, in metres.
- `PickRay(Vector2 pixel, Vector2 viewportOrigin, Vector2 viewportSize) -> CameraPickRay?` `0.2.63` — The world ray through a pixel of this frame's logical perspective view, the inverse of `CameraVisualSnapshot.Project`.
- `Pose { get; init; } -> CameraPose` — Where the drawn camera was and where it looked.
- `Project(WorldPosition point, Vector2 viewportOrigin, Vector2 viewportSize) -> CameraProjection` — Where `point` appears in this frame's logical view, without jitter or lens distortion.
- `SessionGeneration { get; init; } -> uint` — The client world it belongs to.
- `TargetSampleStep { get; init; } -> ulong` — The client step whose positions the frame's camera was built from.
- `TargetSpeed { get; init; } -> float` `1.0.0` — How fast the target of its follow profile moves in this frame, as the camera sees it: metres a second, all three...
- `TargetTurnRate { get; init; } -> float` `1.0.0` — How fast the heading of that target turns in this frame, as the camera sees it: degrees a second, smoothed over...
- `TiltDegrees { get; init; } -> float` `1.0.0` — How far `CameraProfile.Tilt` leans the picture in this frame, in degrees, with the sign of...
