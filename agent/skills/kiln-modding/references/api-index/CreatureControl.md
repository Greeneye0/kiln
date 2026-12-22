# CreatureControl (Kiln.CreatureControl)

## ControlBodyKey `0.2.3` — A controlled body as the broker names it: the server world's epoch, the body generation the broker gave it at its first binding (never 0, never reused) and its entity.
- `ControlBodyKey()`
- `ControlBodyKey(ulong WorldEpoch, ulong BodyGeneration, EntityId Entity)`
- `BodyGeneration { get; init; } -> ulong` — The broker's generation of the body.
- `Entity { get; init; } -> EntityId` — The body's entity.
- `WorldEpoch { get; init; } -> ulong` — The server world's session number.

## ControlChangedEvent `0.2.3` — A lease Kiln.CreatureControl watches changed: one acquired through `CreatureControl.Acquire`, or named to `CreatureControl.WaitActive`.
- `After { get; } -> ControlLeaseSnapshot` — The lease now.
- `Before { get; } -> ControlLeaseSnapshot?` — What Kiln saw of the lease before (null: the first time it saw it).
- `Cause { get; } -> ControlResultCode` — Why it changed: `ControlLeaseSnapshot.Result` of `ControlChangedEvent.After`.
- `Lease { get; } -> ControlLeaseId` — The lease.

## ControlLeaseId `0.2.3` — A lease on a creature body.
- `ControlLeaseId()`
- `ControlLeaseId(ulong Value)`
- `Value { get; init; } -> ulong` — The broker's handle.

## ControlLeaseResult `0.2.3` — The answer of `CreatureControl.WaitActive` and `CreatureControl.Release`.
- `ControlLeaseResult(bool Ok, string? Reason, ControlLeaseSnapshot? State)`
- `Ok { get; init; } -> bool` — True when the lease became Active (WaitActive) or ended Released (Release).
- `Reason { get; init; } -> string?` — Why not; null when Ok.
- `State { get; init; } -> ControlLeaseSnapshot?` — The lease when the answer was made; null when the broker has no such lease.

## ControlLeaseSnapshot `0.2.3` — A lease as the broker published it.
- `ControlLeaseSnapshot(ControlBodyKey Body, ControlLeaseId Lease, ControlLeaseId WinningLease, ControlRequestId Request, ControlRole RequestedRole, ControlRole EffectiveRole, ControlLeaseState State, ControlResultCode Result, ulong TransitionSequence, ulong NoticeSequence, uint ChangedMask, string Reason)`
- `Body { get; init; } -> ControlBodyKey` — The body.
- `CanDrive { get; } -> bool` — True while this lease is the body's Active winner: the holder may write the body's input now.
- `ChangedMask { get; init; } -> uint` — What the broker changed on the body: 1 SteeringAgent removed, 2 its AI-off layer, 4 a vehicle's behaviour removed.
- `EffectiveRole { get; init; } -> ControlRole` — The role that holds the body now (None while a change is not verified).
- `IsTerminal { get; } -> bool` — True for Released and Failed.
- `Lease { get; init; } -> ControlLeaseId` — This lease.
- `NoticeSequence { get; init; } -> ulong` — The owner's notice counter when this was published.
- `Reason { get; init; } -> string` — The reason in words (starts with a stable word: "Granted", "Busy", "Quiescence", ...).
- `Request { get; init; } -> ControlRequestId` — The request id that admitted it.
- `RequestedRole { get; init; } -> ControlRole` — The role it asked for.
- `Result { get; init; } -> ControlResultCode` — Why.
- `State { get; init; } -> ControlLeaseState` — Where the lease is.
- `TransitionSequence { get; init; } -> ulong` — The body's sequence when this lease last became Active (0 before).
- `WinningLease { get; init; } -> ControlLeaseId` — The body's Active lease now (none while it changes hands).

## ControlLeaseState `0.2.3` — Where a lease is.
enum: Pending, Active, Preempted, Released, Failed

## ControlRequestId `0.2.3` — A request id for `CreatureControl.Acquire`: unique and increasing per owner (take one from `CreatureControl.NewRequestId` right before you acquire).
- `ControlRequestId()`
- `ControlRequestId(ulong Value)`
- `Value { get; init; } -> ulong` — The id; 0 is none.

## ControlRequestResult `0.2.3` — The answer of `CreatureControl.Acquire`: an admission (Pending, never permission) or a refusal with its reason.
- `ControlRequestResult(bool Ok, string? Reason, ControlLeaseId Lease, ControlLeaseSnapshot? Initial)`
- `Initial { get; init; } -> ControlLeaseSnapshot?` — The lease's first state, or the refusal as the broker stated it.
- `Lease { get; init; } -> ControlLeaseId` — The lease (none for a refusal).
- `Ok { get; init; } -> bool` — True when the request was admitted.
- `Reason { get; init; } -> string?` — Why not; null when admitted.

## ControlResultCode `0.2.3` — Why a lease is where it is (`ControlLeaseSnapshot.Reason` says more).
enum: None, Granted, Released, Preempted, Canceled, Busy, TimedOut, BodyGone, WorldEnded, CapabilityOff, OwnerUnloaded, RestoreFailed, Retired, ExpiredHandle, AiInhibited

## ControlRole `0.2.3` — What a lease is for.
enum: None, PetFollow, PetCombat, Ridden, Quarantine, Vehicle, PetStay, EngineGuard

## CreatureControl `0.2.3` — Leases on creature bodies, from the one broker that owns a controlled body's movement (service `kiln.creature_control`).
- `static Acquire(EntityRef body, ControlRole role, ControlRequestId requestId) -> ControlRequestResult` — Asks for a lease on `body` in `role`.
- `static Available { get; } -> bool` — True when kiln.creature_control is loaded (row `kiln.creature_control`).
- `static CancelLanding(ControlLeaseSnapshot authority) -> FlightState` `upcoming` — Breaks a landing off; the creature flies on.
- `static CheckLanding(ControlLeaseSnapshot authority) -> LandingCheck` `upcoming` — Whether a landing right below would be accepted, and why not.
- `static CheckLanding(ControlLeaseSnapshot authority, FlightLanding landing) -> LandingCheck` `upcoming` — Whether a landing at the given place, in the given way, would be accepted, and why not.
- `static DriveFlight(ControlLeaseSnapshot authority, Vector3 move, Vector3 look) -> FlightResult` `0.2.58` — Submits world-space flight input for the caller's exact active transition.
- `static DriveFlightVelocity(ControlLeaseSnapshot authority, FlightVelocity velocity) -> FlightResult` `upcoming` — Flies at a velocity for one server step.
- `static DriveGround(ControlLeaseSnapshot authority, GroundDriveCommand command) -> GroundDriveResult` `0.2.58` — Queues one world update of ground input under the caller's exact winning lease transition.
- `static Inspect(ControlLeaseId lease) -> ControlLeaseSnapshot?` — The lease as the broker has it now; null when it has no such lease (unknown, or ended more than 10 minutes of...
- `static InspectFlight(ControlLeaseSnapshot authority) -> FlightState` `0.2.58` — Reads the flight phase for a transition owned by the caller.
- `static Land(ControlLeaseSnapshot authority) -> LandingCheck` `upcoming` — Starts a landing on the ground right below and says why not when it can't: an empty `FlightLanding`.
- `static Land(ControlLeaseSnapshot authority, FlightLanding landing) -> LandingCheck` `upcoming` — Starts a landing at the given place, in the given way, and says why not when it can't.
- `static LandFlight(ControlLeaseSnapshot authority, WorldPosition site) -> FlightState` `0.2.58` — Starts a controlled approach to the chosen loaded surface under an active scripted flight lease.
- `static NewRequestId() -> ControlRequestId` — A new request id for the calling mod (unique, increasing).
- `static ReadFlight(ControlLeaseSnapshot authority) -> FlightReading` `upcoming` — Everything about the flight that can be read.
- `static Release(ControlLeaseId lease) -> Task<ControlLeaseResult>` — Releases the calling mod's lease.
- `static SpawnGroundMover(Guid template, string displayName, WorldPosition position, float yawDegrees = 0) -> GroundMoverResult` `0.2.58` — Creates a transient mover from a mod body template and requests its permanent ground lease.
- `static StartFlight(ControlLeaseSnapshot authority) -> FlightState` `0.2.58` — Starts scripted hover with the body's spawned run speed and the declared acceleration multiplier.
- `static StartFlight(ControlLeaseSnapshot authority, FlightProfile profile) -> FlightState` `0.2.58` — Requests native takeoff from the ground or takes over an already-airborne compatible body.
- `static StartMomentumFlight(ControlLeaseSnapshot authority) -> FlightState` `0.2.58` — Starts scripted momentum flight using the body's spawned speed and the declared momentum profile.
- `static StartMomentumFlight(ControlLeaseSnapshot authority, FlightProfile profile, FlightMomentum momentum) -> FlightState` `0.2.58` — Starts a scripted flight using bounded turns and release-to-coast momentum.
- `static TakeOff(ControlLeaseSnapshot authority) -> FlightState` `upcoming` — Takes off into hover flight with the creature's own limits, or breaks off a landing and flies on: an empty...
- `static TakeOff(ControlLeaseSnapshot authority, FlightTakeOff takeOff) -> FlightState` `upcoming` — Takes off in a chosen way.
- `static WaitActive(ControlLeaseId lease, double timeoutSimSeconds = 0.5) -> Task<ControlLeaseResult>` — Waits until `lease` is Active (the body is yours), at most `timeoutSimSeconds` of simulation time.

## FlightGround `upcoming` — What is under a flying creature.
enum: Unknown, Ground, None

## FlightLanding `upcoming` — Where and how to land.
- `Equals(FlightLanding other) -> bool`
- `static operator !=(FlightLanding left, FlightLanding right) -> bool`
- `static operator ==(FlightLanding left, FlightLanding right) -> bool`
- `Site { get; init; } -> WorldPosition?` — The surface to land on, or null for the ground right below.
- `Style { get; init; } -> LandingStyle` — Settle on the spot, or touch down at a run.

## FlightMode `upcoming` — How a flight behaves without an order.
enum: Hover, Momentum

## FlightMomentum `0.2.58` — Coasting and turning limits for momentum flight.
- `FlightMomentum()`
- `FlightMomentum(float DecelerationMetresPerSecondSquared, float TurnDegreesPerSecond)`
- `DecelerationMetresPerSecondSquared { get; init; } -> float` — Braking and coasting deceleration in m/s2: any finite value above zero.
- `TurnDegreesPerSecond { get; init; } -> float` — Maximum change of horizontal velocity direction in degrees/s: any finite value above zero.

## FlightPhase `0.2.58` — The server flight controller phase for this lease transition.
enum: Grounded, TakingOff, Airborne, Landing, TimedOut, LostAuthority, Falling `upcoming`

## FlightPhaseChangedEvent `upcoming` — The flight of a creature went into another phase.
- `After { get; } -> FlightPhase` — The phase now.
- `Before { get; } -> FlightPhase` — The phase before.
- `Body { get; } -> EntityId` — The creature.
- `Lease { get; } -> ControlLeaseId` — The lease; compare with `RideSnapshot.Lease`.
- `Refusal { get; } -> LandingRefusal` — Landing to Airborne only: why the landing was broken off.
- `Step { get; } -> ulong` — The server step.

## FlightProfile `0.2.58` — Limits held for one flight lease transition.
- `FlightProfile()`
- `FlightProfile(float HorizontalMetresPerSecond, float ClimbMetresPerSecond, float AccelerationMetresPerSecondSquared, float CeilingMetres)`
- `AccelerationMetresPerSecondSquared { get; init; } -> float` — Maximum acceleration in m/s2: any finite value above zero.
- `CeilingMetres { get; init; } -> float` — Maximum commanded rise above the loaded surface in m: any value above zero, `Single.PositiveInfinity` for none.
- `ClimbMetresPerSecond { get; init; } -> float` — Maximum vertical speed in m/s: any finite value above zero.
- `HorizontalMetresPerSecond { get; init; } -> float` — Maximum horizontal speed in m/s: any finite value above zero.

## FlightReading `upcoming` — One server step of a flight.
- `Attitude { get; init; } -> Quaternion?` — The rotation the body has in the world, or null when it wasn't read.
- `CommandedVelocity { get; init; } -> Vector3` — The velocity Kiln gave the engine in this step: a `FlightVelocity` as it came, but for the part cut at the side of...
- `CommandStep { get; init; } -> ulong` — The server step of the newest order, zero before one.
- `Equals(FlightReading other) -> bool`
- `Ground { get; init; } -> FlightGround` — What is below.
- `Height { get; init; } -> float?` — Metres from the creature's feet to the ground, or null.
- `Landing { get; init; } -> LandingCheck` — Whether it could land right below.
- `Mode { get; init; } -> FlightMode?` — The mode in force, hover or momentum.
- `Momentum { get; init; } -> FlightMomentum?` — The coasting limits in force.
- `static operator !=(FlightReading left, FlightReading right) -> bool`
- `static operator ==(FlightReading left, FlightReading right) -> bool`
- `Phase { get; init; } -> FlightPhase` — Ground, take-off, air, landing or falling.
- `Profile { get; init; } -> FlightProfile?` — The limits in force for hover and momentum.
- `Result { get; init; } -> FlightResult?` — Accepted while a flight of Kiln's can be steered; else why not: `FlightResult.NotStarted` where there is none...
- `Step { get; init; } -> ulong` — The server step of this reading, zero when nothing was read.
- `TakeOff { get; init; } -> FlightResult?` — Accepted when it could take off from here now; else why not.
- `Velocity { get; init; } -> Vector3` — The velocity the creature really has, in m/s in the world.
- `VelocityDriven { get; init; } -> bool` — True when the newest order is a `FlightVelocity`.

## FlightResult `0.2.58` — The outcome of a server flight operation.
enum: Accepted, Unavailable, NoAuthority, UnsupportedBody, NotReady, NotStarted, LandingAborted

## FlightState `0.2.58` — The flight controller's last server-step reading.
- `FlightState()`
- `FlightState(FlightPhase Phase, FlightResult Result, ulong CommandStep, Vector3 CommandedVelocity, float? ClearanceMetres)`
- `ClearanceMetres { get; init; } -> float?` — The last loaded surface reading below the body, or null when unavailable.
- `CommandedVelocity { get; init; } -> Vector3` — World velocity Kiln gave the engine in m/s, cut at the side of the world.
- `CommandStep { get; init; } -> ulong` — The most recent accepted input's server step, or zero before input.
- `Phase { get; init; } -> FlightPhase` — The body's current phase.
- `Result { get; init; } -> FlightResult` — The outcome of the operation.

## FlightTakeOff `upcoming` — How to take off.
- `Equals(FlightTakeOff other) -> bool`
- `Mode { get; init; } -> FlightMode` — What the flight does without an order.
- `Momentum { get; init; } -> FlightMomentum?` — Coasting and turning for `FlightMode.Momentum`, or null for the declared defaults.
- `static operator !=(FlightTakeOff left, FlightTakeOff right) -> bool`
- `static operator ==(FlightTakeOff left, FlightTakeOff right) -> bool`
- `Profile { get; init; } -> FlightProfile?` — Limits for Kiln's own hover and momentum, or null for the creature's own.
- `Style { get; init; } -> TakeOffStyle` — Lift from a stand, or go over from a run or a jump.

## FlightVelocity `upcoming` — A flight order in metres per second, good for one server step.
- `FlightVelocity()`
- `FlightVelocity(Vector3 MetresPerSecond, Vector3 Look)`
- `Attitude { get; init; } -> Quaternion?` — The body's whole rotation in the world, pitch and roll included, or null: upright and facing `FlightVelocity.Look`.
- `Look { get; init; } -> Vector3` — Where the creature faces in the world.
- `MetresPerSecond { get; init; } -> Vector3` — The velocity in the world.

## GroundDriveCommand `0.2.58` — A command for one ground-drive update.
- `GroundDriveCommand()`
- `GroundDriveCommand(Vector2 Move, Vector2 Look, GroundGait Gait, bool Jump = false)`
- `Deconstruct(out Vector2 Move, out Vector2 Look, out GroundGait Gait, out bool Jump) -> void`
- `Equals(GroundDriveCommand other) -> bool`
- `Gait { get; init; } -> GroundGait` — Selects the body's configured gait while moving.
- `Jump { get; init; } -> bool` — Requests one jump on a supported body and build.
- `Look { get; init; } -> Vector2` — Horizontal facing in world X/Z.
- `Move { get; init; } -> Vector2` — Horizontal direction and intensity in world X/Z, clamped to unit length.
- `static operator !=(GroundDriveCommand left, GroundDriveCommand right) -> bool`
- `static operator ==(GroundDriveCommand left, GroundDriveCommand right) -> bool`

## GroundDriveResult `0.2.58` — The result of submitting a ground drive command.
enum: Queued, Unavailable, NoAuthority, UnsupportedBody, JumpUnavailable

## GroundGait `0.2.58` — The creature's configured ground gait.
enum: Walk, Run, Sprint

## GroundMover `0.2.58` — A transient ground body owned by the mod that created it.
- `Body { get; } -> ControlBodyKey` — The body's world, generation and entity.
- `DisplayName { get; } -> string` — The name set by the mod that created this mover, without surrounding white space.
- `Initial { get; } -> ControlLeaseSnapshot` — The admission snapshot.
- `Lease { get; } -> ControlLeaseId` — The owned lease, usable for ground input once it becomes active.
- `Retire() -> bool` — Revokes the mover's lease immediately and requests retirement at the next safe server step.

## GroundMoverResult `0.2.58` — The admission of a permanent no-AI ground mover, or its refusal.
- `GroundMoverResult(GroundMover? Mover, string? Reason)`
- `Mover { get; init; } -> GroundMover?` — The owned mover when admitted.
- `Ok { get; } -> bool` — True when the owned mover was admitted.
- `Reason { get; init; } -> string?` — The reason for a refusal.

## LandingCheck `upcoming` — An answer about a landing.
- `Equals(LandingCheck other) -> bool`
- `Ok { get; } -> bool` — True when a landing is possible (a check, a reading) or has begun (a land call): exactly when `LandingCheck.Refusal`...
- `static operator !=(LandingCheck left, LandingCheck right) -> bool`
- `static operator ==(LandingCheck left, LandingCheck right) -> bool`
- `Reason { get; } -> string?` — Why not, in words for a log.
- `Refusal { get; init; } -> LandingRefusal` — Why not, as a value.
- `Site { get; init; } -> WorldPosition?` — The surface found, or null.
- `Step { get; init; } -> ulong` — The server step the answer is from, zero before the first look.
- `WaterChecked { get; init; } -> bool` — True when Kiln looked for water at the place.

## LandingRefusal `upcoming` — Whether a landing is possible, and if not, why.
enum: Pending, None, NotFlying, NoGround, NotLoaded, TooFar, Uneven, Blocked, Water, Unavailable, NoAuthority

## LandingStyle `upcoming` — How a creature comes down.
enum: Settle, Running

## TakeOffStyle `upcoming` — How a creature goes over into flight.
enum: Lift, Running
