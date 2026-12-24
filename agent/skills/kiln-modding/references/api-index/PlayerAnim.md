# PlayerAnim (Kiln.PlayerAnim)

## ActorAnimations `0.2.58` — Animation-only requests on the authoritative server world.
- `static DefineSequence(BootContext boot, string name, Guid state, TimeSpan duration) -> bool` — Declares a one-shot animation of an actor during the mod's `Mod.OnBoot`.
- `static DefineTimedSequence(BootContext boot, string name, Guid state, TimeSpan duration) -> bool` `0.2.74` — Declares a one-shot animation as `ActorAnimations.DefineSequence` does, on the server's clock: every screen shows...
- `static FindSequence(string mod, string name) -> ActorSequenceInfo?` `1.0.0` — Mod `mod`'s actor sequence `name` as `ActorAnimations.DefineSequence` or `ActorAnimations.DefineTimedSequence`...
- `static GraphInputId(string name) -> uint` `0.2.74` — The id of a number in an animation graph, for `ActorAnimations.HoldGraphInput` and `ActorAnimations.GraphInputOf`...
- `static GraphInputOf(EntityId actor, uint input) -> float?` `0.2.74` — What the creature's graph was given as `input` in the last server step, whoever wrote it: the game or a mod's hold.
- `static GraphStateOf(EntityId actor) -> uint?` `0.2.74` — The id of the state the creature's graph was asked for in the last server step: the game's choice, or what a hold...
- `static HideGraphInput(EntityId actor, uint input = 0) -> bool` `0.2.74` — Takes back what the calling mod shows on a creature with `ActorAnimations.ShowGraphInput`: from the next frame on...
- `static HoldGraphInput(EntityId actor, uint input, float value, int priority = 0) -> AnimationRequest` `0.2.74` — Holds a number of a creature's animation graph from the next server step on, until it is released, the mod unloads...
- `static OverrideLocomotion(EntityId actor, Guid? idle, Guid? moving, int priority = 0) -> AnimationRequest` — Supplies the actor's declared idle and moving states.
- `static OverrideLocomotionStates(EntityId actor, uint? idle, uint? moving, int priority = 0) -> AnimationRequest` — Supplies idle and moving state IDs from a body's animation registry.
- `static Play(EntityId actor, string sequence, int priority = 0) -> AnimationRequest` — Requests this mod's declared animation on the actor.
- `static PlayFrom(EntityId actor, string sequence, AnimationStart start, int priority = 0) -> AnimationRequest` `0.2.74` — Requests this mod's sequence as `ActorAnimations.Play` does, beginning at a moment of the server's clock: in a...
- `static Release(AnimationLease lease) -> bool` — Releases an owned request.
- `static Restart(EntityId actor) -> bool` `0.2.74` — Shows a creature's look from its first picture again: the state its animation graph is in now, whoever chose it (the...
- `static ScreenGraphOf(EntityId actor, uint input = 0) -> ActorScreenGraph?` `0.2.74` — What this screen's copy of a creature's animation graph is doing: the state it is asked for, for how long, and, for...
- `static SetGraphInput(AnimationLease lease, float value) -> bool` `0.2.74` — A new value for a held number, from the next server step on.
- `static SetLocomotion(AnimationLease lease, Guid? idle, Guid? moving) -> bool` — Updates an owned locomotion request in place.
- `static SetLocomotionStates(AnimationLease lease, uint? idle, uint? moving) -> bool` — Updates an owned locomotion request using state IDs from a body's animation registry.
- `static SetStart(AnimationLease lease, AnimationStart start) -> bool` `0.2.74` — Moves a requested animation to another start while it plays: on, back, or once more from its first picture...
- `static ShowGraphInput(EntityId actor, uint input, float value) -> bool` `0.2.74` — Gives a number to a creature's animation graph on this screen only: nothing is sent, and the other players see what...
- `static StartOf(AnimationLease lease) -> AnimationStart?` `0.2.74` — When a requested animation begins or began.

## ActorScreenGraph `0.2.74` — A creature's animation graph as this screen plays it (`ActorAnimations.ScreenGraphOf`).
- `Equals(ActorScreenGraph other) -> bool`
- `static operator !=(ActorScreenGraph left, ActorScreenGraph right) -> bool`
- `static operator ==(ActorScreenGraph left, ActorScreenGraph right) -> bool`
- `Seconds { get; init; } -> double?` — Seconds since that state was asked for here, or began again (`ActorAnimations.Restart`): how far a clip that plays...
- `ShownByMod { get; init; } -> bool` — `ActorScreenGraph.Value` is a mod's, shown on this screen (`ActorAnimations.ShowGraphInput`); else it is the game's...
- `State { get; init; } -> uint` — The id of the state the graph is asked for here: the server's choice, sent to this screen (a state's id...
- `Value { get; init; } -> float?` — What the graph is given here for the number asked about.
- `Waiting { get; init; } -> bool` — This screen has the creature, but Kiln has watched its graph only since this call, or the graph has not run since...

## ActorSequenceInfo `1.0.0` — An actor sequence a mod declared with `ActorAnimations.DefineSequence` or `ActorAnimations.DefineTimedSequence`, as `ActorAnimations.FindSequence` reads it back: the...
- `DisplayName { get; } -> string` — A readable name made from `ActorSequenceInfo.Name` (`DisplayNames.FromDebugName`), or the name as it stands; never...
- `Duration { get; init; } -> TimeSpan` — How long it plays, as declared.
- `Mod { get; init; } -> string` — The declaring mod's id (the `BootContext`'s mod).
- `Name { get; init; } -> string` — The sequence's name, as declared: what `ActorAnimations.Play` takes.
- `Reason { get; init; } -> string?` — Null when served; otherwise why it is not served, or why Kiln cannot ask here.
- `Served { get; init; } -> bool?` — True: the game serves the sequence in the running server world, so `ActorAnimations.Play` can request it.
- `State { get; init; } -> Guid` — The actor's animation state it plays, as declared.
- `Timed { get; init; } -> bool` — Declared with `ActorAnimations.DefineTimedSequence`: it runs on the server's clock and can begin at a moment of it...

## AnimationLease `0.2.58` — A world- and spawn-qualified request owned by the mod that made it.
- `Reason { get; } -> string?` `0.2.74` — Why the request isn't playing, in words, when Kiln knows more than `AnimationLease.Status` says; null while it plays...
- `Status { get; } -> AnimationPlaybackStatus` — The status of this request.

## AnimationPlaybackStatus `0.2.58` — The life of an animation request.
enum: Waiting, Playing, Completed, Interrupted, Released, Unavailable

## AnimationRequest `0.2.58` — The result of requesting an animation layer for a server actor.
- `AnimationRequest(AnimationLease? Lease, string? Reason)`
- `Lease { get; init; } -> AnimationLease?` — The mod-owned request handle, or null if the request was refused.
- `Ok { get; } -> bool` — The request belongs to the calling mod and was accepted.
- `Reason { get; init; } -> string?` — The reason for refusal, or null if the request was accepted.

## AnimationStart `0.2.74` — When an animation begins, on the server's clock: for a player's pose (`PlayerAnimStates.RequestPoseFrom`) and a creature's sequence (`ActorAnimations.PlayFrom`).
- `static Ago(TimeSpan played) -> AnimationStart` — A while ago: the animation begins that far in.
- `At { get; init; } -> TimeSpan?` — The moment, as the time since the server's world began; null: when the animation is first played.
- `Equals(AnimationStart other) -> bool`
- `static In(TimeSpan delay) -> AnimationStart` — A while from now.
- `static Now { get; } -> AnimationStart` — This server step.
- `static operator !=(AnimationStart left, AnimationStart right) -> bool`
- `static operator ==(AnimationStart left, AnimationStart right) -> bool`

## PlayerAnimBlend `0.2.74` — Clips mixed by an input: at each value of the input its clip, blended in between, as in a creature's graph.
- `Circular { get; init; } -> bool?` — The input wraps around, as a direction does (-180 is 180).
- `Clips { get; init; } -> IDictionary<string, string>` — Value of the input -> the clip that plays there: a clip of this mod's cook by name, or a GUID.
- `Input { get; init; } -> string` — The input's name: one of this mod's own, set with `PlayerAnimStates.SetPoseInput` (a pose has two of them at most)...
- `Nested { get; init; } -> IDictionary<string, PlayerAnimBlend>` — Value of the input -> the blend that plays there, mixed by an input of its own (known to work up to 4 deep; 8 at most).
- `Smoothing { get; init; } -> double?` — The engine's smoothing of the input, 0.2 without it. -1: none, for an input that already changes smoothly.

## PlayerAnimDefineResult `0.2.1` — The answer to `PlayerAnimStates.Define` and `PlayerAnimStates.DefinePose`.
- `PlayerAnimDefineResult(string Mod, string Name, Guid Guid, uint Id, PlayerAnimStateStatus Status, string? Reason)`
- `Guid { get; init; } -> Guid` — The state's GUID (`PlayerAnimStates.GuidOf`).
- `Id { get; init; } -> uint` — The state's id in the graph (`PlayerAnimStates.IdOf`).
- `Mod { get; init; } -> string` — The defining mod's id.
- `Name { get; init; } -> string` — The state's name.
- `Ok { get; } -> bool` — True only for `PlayerAnimStateStatus.Live`.
- `Reason { get; init; } -> string?` — Null when live; "staged for this boot's graph merge" when pending; the reason when refused.
- `Status { get; init; } -> PlayerAnimStateStatus` — Live, Pending or Refused.

## PlayerAnimGameState `0.2.1` — A state of the game's own player graph.
- `PlayerAnimGameState(string Machine, string Name, PlayerAnimStateKind Kind, IReadOnlyList<uint> Ids)`
- `Ids { get; init; } -> IReadOnlyList<uint>` — What enters it: one id for most states, four for a jump-attack state (one per weapon family), none for a state no id...
- `Kind { get; init; } -> PlayerAnimStateKind` — How a sequence enters it.
- `Machine { get; init; } -> string` — The debug name of the machine it is in.
- `Name { get; init; } -> string` — Its debug name.

## PlayerAnimGraphState `0.2.1` — What the player's graph is.
enum: Off, Waiting, Untouched, Merged

## PlayerAnimPose `0.2.74` — A whole-body pose of a player, for `PlayerAnimStates.DefinePlayerPose`: one clip, or a blend of clips by inputs the mod sets while the pose runs; repeated, or played...
- `PlayerAnimPose(string Name)`
- `Blend { get; init; } -> PlayerAnimBlend?` — The clips it mixes, instead of one `PlayerAnimPose.Clip`.
- `BlendIn { get; init; } -> float` — Seconds it blends in over, 0 or more (known to work up to 5).
- `Clip { get; init; } -> string?` — A clip of this mod's cook by name, or a GUID written out.
- `Loop { get; init; } -> bool` — Repeats the clip, as every pose did before.
- `Name { get; init; } -> string` — The pose's name, 1 to 64 characters without `/`, unique among the mod's player states.
- `Timed { get; init; } -> bool` — The server's clock says where in its clip the pose is, so every screen shows the same place.

## PlayerAnimState `0.2.1` — A state a mod adds to the player's animation graph: the C# form of one entry of `assets/player-states.json`.
- `PlayerAnimState(string Name, string Clip, string Like)`
- `BlendIn { get; init; } -> float?` — Blend-in time in seconds, 0 or more (known to work up to 5); null: the neighbour's.
- `Clip { get; init; } -> string` — A clip of this mod's cook by name, or a GUID written out (a clip the game or another mod serves).
- `Like { get; init; } -> string` — A state of the player's graph by its debug name (`State`, or `Machine/State` when several machines have the name).
- `Loop { get; init; } -> bool?` — Whether the clip loops; null: the clip's own flag.
- `Name { get; init; } -> string` — The state's name: 1 to 64 characters, no `/`, case-sensitive, unique in the mod.
- `Speed { get; init; } -> float?` — Play speed, above 0; null: 1.

## PlayerAnimStateInfo `0.2.1` — A state a mod defines, in its `assets/player-states.json` or from code.
- `PlayerAnimStateInfo(string Mod, string Name, Guid Guid, uint Id, PlayerAnimStateKind Kind, PlayerAnimStateStatus Status, string Like, string Machine, string Reason)`
- `Guid { get; init; } -> Guid` — `PlayerAnimStates.GuidOf`(Mod, Name): what a sequence event names.
- `Id { get; init; } -> uint` — `PlayerAnimStates.IdOf`(Guid): what the graph compares.
- `Kind { get; init; } -> PlayerAnimStateKind` — How a sequence enters it (follows from the neighbour's machine).
- `Like { get; init; } -> string` — The game state it is like, as written.
- `Machine { get; init; } -> string` — The debug name of the machine it is in; empty when it was not placed.
- `Mod { get; init; } -> string` — The defining mod's id.
- `Name { get; init; } -> string` — The state's name.
- `Reason { get; init; } -> string` — Why it is not live; empty when it is.
- `Status { get; init; } -> PlayerAnimStateStatus` — Live, Refused or Unavailable.

## PlayerAnimStateKind `0.2.1` — How a sequence enters a state.
enum: State, Overlay, Pose `0.2.58`

## PlayerAnimStates `0.2.1` — Mods' states in the player's animation graph (`kiln.playeranim`).
- `static All { get; } -> IReadOnlyList<PlayerAnimStateInfo>` — Every state mods define, by mod id, then name.
- `static Available { get; } -> bool` — True when the native service `kiln.playeranim` is here.
- `static Define(PlayerAnimState state) -> PlayerAnimDefineResult` — Defines a player state in the calling mod's own `OnBoot`, for this start's boot merge.
- `static DefinePlayerPose(BootContext boot, PlayerAnimPose pose) -> PlayerAnimDefineResult` `0.2.74` — Declares a pose of a player in the calling mod's OnBoot, as `PlayerAnimStates.DefinePose` does, with everything a...
- `static DefinePose(BootContext boot, string name, string clip, float blendIn = 0.15) -> PlayerAnimDefineResult` `0.2.58` — Declares a looping full-body player pose in the calling mod's OnBoot.
- `static Find(string mod, string name) -> PlayerAnimStateInfo?` — Mod `mod`'s state `name`, from its `assets/player-states.json` or from code, with its status.
- `static FindGameStates(string name) -> IReadOnlyList<PlayerAnimGameState>` — The game's own states with this name, `State` or `Machine/State`.
- `static Graph { get; } -> PlayerAnimGraphState` — What the player's graph is on this side: `PlayerAnimGraphState.Off` without the service.
- `static GraphHash { get; } -> string` — Which graph this side serves: 16 hex digits (the first 8 bytes of SHA-256 over the served graph), all zero when it...
- `static GuidOf(string mod, string name) -> Guid` — The GUID of mod `mod`'s state `name`, by the rule alone (no lookup): UUIDv5 of `<mod>:state:<name>` in Kiln's id...
- `static IdOf(Guid state) -> uint` — A state's id in the graph: FNV-1a-32 of its GUID's 16 bytes in the game's order (`Guid.ToByteArray`), as `BlockIds.Fnv`.
- `static PoseInputOf(AnimationLease lease, string input) -> float?` `0.2.74` — What `PlayerAnimStates.SetPoseInput` set last, 0 before that.
- `static RequestPose(EntityId player, string name, int priority = 0) -> AnimationRequest` `0.2.58` — Requests a pose from this mod's live player graph.
- `static RequestPoseFrom(EntityId player, string name, AnimationStart start, int priority = 0) -> AnimationRequest` `0.2.74` — Requests a pose as `PlayerAnimStates.RequestPose` does, beginning at a moment of the server's clock: some seconds in...
- `static SetPoseInput(AnimationLease lease, string input, float value) -> bool` `0.2.74` — Sets an input of a requested pose's blend (`PlayerAnimBlend.Input`), drawn on every client from the next server step on.

## PlayerAnimStateStatus `0.2.1` — Where a mod's state stands.
enum: Live, Refused, Pending, Unavailable
