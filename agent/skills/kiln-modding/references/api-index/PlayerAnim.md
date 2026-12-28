# PlayerAnim (Kiln.PlayerAnim)

## ActorAnimations `0.2.58` — Animation-only requests on the authoritative server world.
- `static DefineSequence(BootContext boot, string name, Guid state, TimeSpan duration) -> bool` — Declares a one-shot animation of an actor during the mod's `Mod.OnBoot`.
- `static DefineSequencePart(BootContext boot, string name, Guid state, TimeSpan duration, AnimationClipPart part) -> bool` `0.2.80` — Like `ActorAnimations.DefineTimedSequence`, playing only part of the state's clip.
- `static DefineTimedSequence(BootContext boot, string name, Guid state, TimeSpan duration) -> bool` `0.2.74` — Declares a one-shot animation as `ActorAnimations.DefineSequence` does, on the server's clock: every screen shows...
- `static FindSequence(string mod, string name) -> ActorSequenceInfo?` `0.2.80` — Mod `mod`'s actor sequence `name` as `ActorAnimations.DefineSequence` or `ActorAnimations.DefineTimedSequence`...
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
- `static ScreenTimeOf(EntityId actor) -> ActorAnimationTime` `0.2.80` — Where in its clip a creature is, from 0 to 1, as this screen's graph played it in the last step of the player's own...
- `static SetGraphInput(AnimationLease lease, float value) -> bool` `0.2.74` — A new value for a held number, from the next server step on.
- `static SetLocomotion(AnimationLease lease, Guid? idle, Guid? moving) -> bool` — Updates an owned locomotion request in place.
- `static SetLocomotionStates(AnimationLease lease, uint? idle, uint? moving) -> bool` — Updates an owned locomotion request using state IDs from a body's animation registry.
- `static SetStart(AnimationLease lease, AnimationStart start) -> bool` `0.2.74` — Moves a requested animation to another start while it plays: on, back, or once more from its first picture...
- `static ShowGraphInput(EntityId actor, uint input, float value) -> bool` `0.2.74` — Gives a number to a creature's animation graph on this screen only: nothing is sent, and the other players see what...
- `static StartOf(AnimationLease lease) -> AnimationStart?` `0.2.74` — When a requested animation begins or began.
- `static TimeOf(EntityId actor) -> ActorAnimationTime` `0.2.80` — Where in its clip a creature is, from 0 to 1, as its graph played it in the last server step: the number the game's...

## ActorAnimationTime `0.2.80` — Where in its clip a creature is (`ActorAnimations.TimeOf`, `ActorAnimations.ScreenTimeOf`).
- `Equals(ActorAnimationTime other) -> bool`
- `Fading { get; init; } -> bool` — The creature is on the way from one state to another.
- `Known { get; } -> bool` — `ActorAnimationTime.Status` is `ActorAnimationTimeStatus.Known`.
- `Length { get; init; } -> float?` — The seconds it takes from start to end at speed 1; for a blend, the lengths of the two clips it mixes, mixed as the...
- `Loops { get; init; } -> bool` — At its end it begins again.
- `Node { get; init; } -> uint` — The graph's own id of the clip or blend the number is about.
- `static operator !=(ActorAnimationTime left, ActorAnimationTime right) -> bool`
- `static operator ==(ActorAnimationTime left, ActorAnimationTime right) -> bool`
- `Seconds { get; } -> float?` — `ActorAnimationTime.Share` of `ActorAnimationTime.Length`: the seconds into the clip at speed 1.
- `Share { get; init; } -> float` — How far into the clip, from 0 to 1; in a blend by a number, how far into the blend as a whole.
- `State { get; init; } -> uint` — The id of the state the creature's graph is asked for (`PlayerAnimStates.IdOf` of a state's GUID), as...
- `Status { get; init; } -> ActorAnimationTimeStatus` — Whether there is a number, and if not why.

## ActorAnimationTimeStatus `0.2.80` — What an `ActorAnimationTime` has to say: a number, or why there is none.
enum: Unknown, Known, NoCreature, NoGraph, NotRunYet, NoClip, InsideStep, Unreadable, Unavailable

## ActorScreenGraph `0.2.74` — A creature's animation graph as this screen plays it (`ActorAnimations.ScreenGraphOf`).
- `Equals(ActorScreenGraph other) -> bool`
- `static operator !=(ActorScreenGraph left, ActorScreenGraph right) -> bool`
- `static operator ==(ActorScreenGraph left, ActorScreenGraph right) -> bool`
- `Seconds { get; init; } -> double?` — Seconds since that state was asked for here, or began again (`ActorAnimations.Restart`): how far a clip that plays...
- `ShownByMod { get; init; } -> bool` — `ActorScreenGraph.Value` is a mod's, shown on this screen (`ActorAnimations.ShowGraphInput`); else it is the game's...
- `State { get; init; } -> uint` — The id of the state the graph is asked for here: the server's choice, sent to this screen (a state's id...
- `Value { get; init; } -> float?` — What the graph is given here for the number asked about.
- `Waiting { get; init; } -> bool` — This screen has the creature, but Kiln has watched its graph only since this call, or the graph has not run since...

## ActorSequenceInfo `0.2.80` — An actor sequence a mod declared with `ActorAnimations.DefineSequence` or `ActorAnimations.DefineTimedSequence`, as `ActorAnimations.FindSequence` reads it back: the...
- `DisplayName { get; } -> string` — A readable name made from `ActorSequenceInfo.Name` (`DisplayNames.FromDebugName`), or the name as it stands; never...
- `Duration { get; init; } -> TimeSpan` — How long it plays, as declared.
- `Mod { get; init; } -> string` — The declaring mod's id (the `BootContext`'s mod).
- `Name { get; init; } -> string` — The sequence's name, as declared: what `ActorAnimations.Play` takes.
- `Part { get; init; } -> AnimationClipPart?` — The part as declared with `ActorAnimations.DefineSequencePart`, before fitting it to the clip.
- `Reason { get; init; } -> string?` — Null when served; otherwise why it is not served, or why Kiln cannot ask here.
- `Served { get; init; } -> bool?` — True: the game serves the sequence in the running server world, so `ActorAnimations.Play` can request it.
- `State { get; init; } -> Guid` — The actor's animation state it plays, as declared.
- `Timed { get; init; } -> bool` — Declared with `ActorAnimations.DefineTimedSequence`: it runs on the server's clock and can begin at a moment of it...

## AnimatedBodies `1.0.0` — Room for the bodies the game animates, and what is in it (since 1.0).
- `static Available { get; } -> bool` — True when the native service `kiln.bodies` is here.
- `static Kinds(WorldKind world) -> IReadOnlyList<AnimatedBodyKind>` — Estimated use by animation graph, largest share first.
- `static OffReason { get; } -> string` — Why `AnimatedBodies.Room` is `AnimatedBodyRoom.Off`, in plain words; empty otherwise.
- `static Read(WorldKind world) -> AnimatedBodyStore?` — The watched store of `world`.
- `static Room { get; } -> AnimatedBodyRoom` — What Kiln does with the stores here: `AnimatedBodyRoom.Off` without the service.
- `static Sources() -> IReadOnlyList<AnimatedBodySource>` — Current requests from player states, villager states and animation graphs.

## AnimatedBodyKind `1.0.0` — The bodies of one world on one animation graph.
- `AnimatedBodyKind(Guid Graph, int Count, long Bytes, long LargestBytes)`
- `Bytes { get; init; } -> long` — What they take together, beside their places.
- `BytesEach { get; } -> long` — What one of them takes on average.
- `Count { get; init; } -> int` — How many bodies are on it.
- `Graph { get; init; } -> Guid` — The animation graph's GUID; `PlayerAnimStates.AnimationGraph` says whose it is.
- `LargestBytes { get; init; } -> long` — What the largest of them takes.

## AnimatedBodyRoom `1.0.0` — What Kiln does with the stores of animated bodies in this process.
enum: Game, Grows, Off

## AnimatedBodySource `1.0.0` — A mod whose player states, villager states or animation graph made Kiln watch the stores.
- `AnimatedBodySource(string Mod, string What, Guid Graph)`
- `Graph { get; init; } -> Guid` — The animation graph they are in.
- `Mod { get; init; } -> string` — The mod's id.
- `What { get; init; } -> string` — What it brings, in plain words, such as `12 player states`.

## AnimatedBodyStore `1.0.0` — One world's store of animated bodies, at the moment it was read.
- `AnimatedBodyStore(int Bodies, int Places, long GameBytes, long RoomBytes, long UsedBytes, long PeakBytes, long AskedBytes, long SpareBytes, int AddedPieces, int Refused)`
- `AddedPieces { get; init; } -> int` — How many pieces of memory Kiln added.
- `AskedBytes { get; init; } -> long` — The `limits.animatedBodyMemory` target when the store opened, or zero.
- `Bodies { get; init; } -> int` — The bodies in it: players, creatures and villagers near enough to a player to be animated.
- `GameBytes { get; init; } -> long` — The game's own size of it: 44 MiB in `WorldKind.Server`, 25 MiB in `WorldKind.Client`, 16 MiB in `WorldKind.Prediction`.
- `PeakBytes { get; init; } -> long` — Peak use including the space check for additional places at creation.
- `Places { get; init; } -> int` — How many bodies it has places for: 2,048 (8 in `WorldKind.Prediction`), or more with `limits.animatedBodies`.
- `Refused { get; init; } -> int` — Failed allocation requests since creation.
- `RoomBytes { get; init; } -> long` — Its size now, with what Kiln added.
- `SpareBytes { get; init; } -> long` — Estimated memory available for growth, cached for up to two seconds.
- `UsedBytes { get; init; } -> long` — What is in use, with the places' own records (4,048 bytes a place).

## AnimationClipPart `0.2.80` — A part of an existing timed creature clip.
- `AnimationClipPart()`
- `AnimationClipPart(Guid Clip, float From = 0, float? To = null, float Speed = 1, bool Loop = false)`
- `Clip { get; init; } -> Guid` — The joint animation GUID used by this state.
- `Deconstruct(out Guid Clip, out float From, out float? To, out float Speed, out bool Loop) -> void`
- `Equals(AnimationClipPart other) -> bool`
- `From { get; init; } -> float` — First second in the clip, by default its beginning.
- `Loop { get; init; } -> bool` — Repeat the part until the sequence ends.
- `static operator !=(AnimationClipPart left, AnimationClipPart right) -> bool`
- `static operator ==(AnimationClipPart left, AnimationClipPart right) -> bool`
- `Speed { get; init; } -> float` — Clip seconds per second, finite and positive.
- `To { get; init; } -> float?` — Last second, or null, the default, for the end of the clip.

## AnimationGraphInfo `0.2.78` — An animation graph as this side serves it: which one, whose, its hash, and what it can be asked to play.
- `AnimationGraphInfo(Guid Graph, AnimationGraphSource Source, string Mod, string Hash)`
- `DisplayName { get; } -> string` — The graph in words, for a log line or a message; never empty.
- `Enters(uint stateId) -> bool` — Whether the graph, as served now, enters a state on `stateId` (`PlayerAnimStates.IdOf` of the state GUID a...
- `Graph { get; init; } -> Guid` — The graph resource's GUID.
- `Hash { get; init; } -> string` — 16 hex digits of the served graph, as `PlayerAnimStates.GraphHash`; all zero when it is the game's own.
- `Mod { get; init; } -> string` — For `AnimationGraphSource.Mod`, the mod whose graph it is; for `AnimationGraphSource.Kiln`, the mod whose graph Kiln...
- `Source { get; init; } -> AnimationGraphSource` — Whose it is.

## AnimationGraphSource `0.2.78` — Whose animation graph a graph resource is, as this side serves it (`AnimationGraphInfo.Source`).
enum: Game, Kiln, Mod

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
- `From { get; init; } -> float` `0.2.80` — Start at this second of the original clip.
- `Loop { get; init; } -> bool` — Repeats the clip, as every pose did before.
- `Name { get; init; } -> string` — The pose's name, 1 to 64 characters without `/`, unique among the mod's player states.
- `Speed { get; init; } -> float` `0.2.80` — Clip seconds per second, finite and greater than zero.
- `Sync { get; init; } -> bool` `0.2.77` — Takes over the place in the stride: the pose begins as far through its clip as the pose before it was through its own.
- `Timed { get; init; } -> bool` — The server's clock says where in its clip the pose is, so every screen shows the same place.
- `To { get; init; } -> float?` `0.2.80` — Hold this picture or loop back to `PlayerAnimPose.From`.
- `Villagers { get; init; } -> bool` `0.2.78` — The pose is for the villagers too (`PlayerAnimState.Villagers`): Kiln adds it to the villagers' graph beside...

## PlayerAnimState `0.2.1` — A state a mod adds to the player's animation graph: the C# form of one entry of `assets/player-states.json`.
- `PlayerAnimState(string Name, string Clip, string Like)`
- `BlendIn { get; init; } -> float?` — Blend-in time in seconds, 0 or more (known to work up to 5); null: the neighbour's.
- `Clip { get; init; } -> string` — A clip of this mod's cook by name, or a GUID written out (a clip the game or another mod serves).
- `Like { get; init; } -> string` — A state of the player's graph by its debug name (`State`, or `Machine/State` when several machines have the name).
- `Loop { get; init; } -> bool?` — Whether the clip loops; null: the clip's own flag.
- `Name { get; init; } -> string` — The state's name: 1 to 64 characters, no `/`, case-sensitive, unique in the mod.
- `Speed { get; init; } -> float?` — Play speed, above 0; null: 1.
- `Villagers { get; init; } -> bool` `0.2.78` — The state is for the villagers too: Kiln adds it to the villagers' animation graph (the game's villagers on the...

## PlayerAnimStateInfo `0.2.1` — A state a mod defines, in its `assets/player-states.json` or from code.
- `PlayerAnimStateInfo(string Mod, string Name, Guid Guid, uint Id, PlayerAnimStateKind Kind, PlayerAnimStateStatus Status, string Like, string Machine, string Reason)`
- `From { get; init; } -> float` `0.2.80` — First second in the original clip.
- `Guid { get; init; } -> Guid` — `PlayerAnimStates.GuidOf`(Mod, Name): what a sequence event names.
- `Id { get; init; } -> uint` — `PlayerAnimStates.IdOf`(Guid): what the graph compares.
- `Kind { get; init; } -> PlayerAnimStateKind` — How a sequence enters it (follows from the neighbour's machine).
- `Like { get; init; } -> string` — The game state it is like, as written.
- `Loop { get; init; } -> bool?` `0.2.80` — Whether the pose repeats.
- `Machine { get; init; } -> string` — The debug name of the machine it is in; empty when it was not placed.
- `Mod { get; init; } -> string` — The defining mod's id.
- `Name { get; init; } -> string` — The state's name.
- `Reason { get; init; } -> string` — Why it is not live; empty when it is.
- `Speed { get; init; } -> float` `0.2.80` — Clip seconds per second of playback.
- `Status { get; init; } -> PlayerAnimStateStatus` — Live, Refused or Unavailable.
- `Sync { get; init; } -> bool` `0.2.77` — A pose that begins as far through its clip as the pose before it (`PlayerAnimPose.Sync`, or `"sync"` in the file).
- `Timed { get; init; } -> bool` `0.2.80` — This pose uses the server clock.
- `To { get; init; } -> float?` `0.2.80` — Last second of the selected part, after fitting it to the served clip.
- `VillagerReason { get; init; } -> string` `0.2.78` — Why it is not in the villagers' graph; empty when it is, or when it was not asked for.
- `Villagers { get; init; } -> bool` `0.2.78` — The mod asked for the state in the villagers' graph too (`PlayerAnimState.Villagers`, `PlayerAnimPose.Villagers`, or...
- `VillagerStatus { get; init; } -> PlayerAnimStateStatus?` `0.2.78` — What became of it in the villagers' graph, beside `PlayerAnimStateInfo.Status` for the player's; null when the mod...

## PlayerAnimStateKind `0.2.1` — How a sequence enters a state.
enum: State, Overlay, Pose `0.2.58`

## PlayerAnimStates `0.2.1` — Mods' states in the player's animation graph (`kiln.playeranim`).
- `static All { get; } -> IReadOnlyList<PlayerAnimStateInfo>` — Every state mods define, by mod id, then name.
- `static AnimationGraph(Guid graph) -> AnimationGraphInfo?` `0.2.78` — The animation graph resource `graph` as this side serves it: whose it is, its hash, and whether it enters a state.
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
- `static VillagerEnters(uint stateId) -> bool` `0.2.78` — Whether Kiln's merged villager graph enters a state on `stateId` (`PlayerAnimStates.IdOf` of the state GUID a...
- `static VillagerGraph { get; } -> PlayerAnimGraphState` `0.2.78` — What Kiln did to the villagers' graph (the one the game's villagers on the player's skeleton use) on this side...
- `static VillagerGraphHash { get; } -> string` `0.2.78` — Which villager graph Kiln serves on this side (as `PlayerAnimStates.GraphHash`): all zero when it is not Kiln's merge.

## PlayerAnimStateStatus `0.2.1` — Where a mod's state stands.
enum: Live, Refused, Pending, Unavailable
