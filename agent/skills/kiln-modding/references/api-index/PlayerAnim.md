# PlayerAnim (Kiln.PlayerAnim)

## ActorAnimations `0.2.58` — Animation-only requests on the authoritative server world.
- `static DefineSequence(BootContext boot, string name, Guid state, TimeSpan duration) -> bool` — Declares a one-shot animation of an actor during the mod's `Mod.OnBoot`.
- `static FindSequence(string mod, string name) -> ActorSequenceInfo?` `upcoming` — Mod `mod`'s actor sequence `name` as `ActorAnimations.DefineSequence` declared it in this process, and whether the...
- `static GraphInputId(string name) -> uint` `upcoming` — The id of a number in an animation graph, for `ActorAnimations.HoldGraphInput` and `ActorAnimations.GraphInputOf`...
- `static GraphInputOf(EntityId actor, uint input) -> float?` `upcoming` — What the creature's graph was given as `input` in the last server step, whoever wrote it: the game or a mod's hold.
- `static GraphStateOf(EntityId actor) -> uint?` `upcoming` — The id of the state the creature's graph was asked for in the last server step: the game's choice, or what a hold...
- `static HoldGraphInput(EntityId actor, uint input, float value, int priority = 0) -> AnimationRequest` `upcoming` — Holds a number of a creature's animation graph from the next server step on, until it is released, the mod unloads...
- `static OverrideLocomotion(EntityId actor, Guid? idle, Guid? moving, int priority = 0) -> AnimationRequest` — Supplies the actor's declared idle and moving states.
- `static OverrideLocomotionStates(EntityId actor, uint? idle, uint? moving, int priority = 0) -> AnimationRequest` — Supplies idle and moving state IDs from a body's animation registry.
- `static Play(EntityId actor, string sequence, int priority = 0) -> AnimationRequest` — Requests this mod's declared animation on the actor.
- `static Release(AnimationLease lease) -> bool` — Releases an owned request.
- `static SetGraphInput(AnimationLease lease, float value) -> bool` `upcoming` — A new value for a held number, from the next server step on.
- `static SetLocomotion(AnimationLease lease, Guid? idle, Guid? moving) -> bool` — Updates an owned locomotion request in place.
- `static SetLocomotionStates(AnimationLease lease, uint? idle, uint? moving) -> bool` — Updates an owned locomotion request using state IDs from a body's animation registry.

## ActorSequenceInfo `upcoming` — An actor sequence a mod declared with `ActorAnimations.DefineSequence`, as `ActorAnimations.FindSequence` reads it back: the declaration in the terms it took, and...
- `DisplayName { get; } -> string` — A readable name made from `ActorSequenceInfo.Name` (`DisplayNames.FromDebugName`), or the name as it stands; never...
- `Duration { get; init; } -> TimeSpan` — How long it plays, as declared.
- `Mod { get; init; } -> string` — The declaring mod's id (the `BootContext`'s mod).
- `Name { get; init; } -> string` — The sequence's name, as declared: what `ActorAnimations.Play` takes.
- `Reason { get; init; } -> string?` — Null when served; otherwise why it is not served, or why Kiln cannot ask here.
- `Served { get; init; } -> bool?` — True: the game serves the sequence in the running server world, so `ActorAnimations.Play` can request it.
- `State { get; init; } -> Guid` — The actor's animation state it plays, as declared.

## AnimationLease `0.2.58` — A world- and spawn-qualified request owned by the mod that made it.
- `Reason { get; } -> string?` `upcoming` — Why the request isn't playing, in words, when Kiln knows more than `AnimationLease.Status` says; null while it plays...
- `Status { get; } -> AnimationPlaybackStatus` — The status of this request.

## AnimationPlaybackStatus `0.2.58` — The life of an animation request.
enum: Waiting, Playing, Completed, Interrupted, Released, Unavailable

## AnimationRequest `0.2.58` — The result of requesting an animation layer for a server actor.
- `AnimationRequest(AnimationLease? Lease, string? Reason)`
- `Lease { get; init; } -> AnimationLease?` — The mod-owned request handle, or null if the request was refused.
- `Ok { get; } -> bool` — The request belongs to the calling mod and was accepted.
- `Reason { get; init; } -> string?` — The reason for refusal, or null if the request was accepted.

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

## PlayerAnimState `0.2.1` — A state a mod adds to the player's animation graph: the C# form of one entry of `assets/player-states.json`.
- `PlayerAnimState(string Name, string Clip, string Like)`
- `BlendIn { get; init; } -> float?` — Blend-in time in seconds, 0 to 5; null: the neighbour's.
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
- `static DefinePose(BootContext boot, string name, string clip, float blendIn = 0.15) -> PlayerAnimDefineResult` `0.2.58` — Declares a looping full-body player pose in the calling mod's OnBoot.
- `static Find(string mod, string name) -> PlayerAnimStateInfo?` — Mod `mod`'s state `name`, from its `assets/player-states.json` or from code, with its status.
- `static FindGameStates(string name) -> IReadOnlyList<PlayerAnimGameState>` — The game's own states with this name, `State` or `Machine/State`.
- `static Graph { get; } -> PlayerAnimGraphState` — What the player's graph is on this side: `PlayerAnimGraphState.Off` without the service.
- `static GraphHash { get; } -> string` — Which graph this side serves: 16 hex digits (the first 8 bytes of SHA-256 over the served graph), all zero when it...
- `static GuidOf(string mod, string name) -> Guid` — The GUID of mod `mod`'s state `name`, by the rule alone (no lookup): UUIDv5 of `<mod>:state:<name>` in Kiln's id...
- `static IdOf(Guid state) -> uint` — A state's id in the graph: FNV-1a-32 of its GUID's 16 bytes in the game's order (`Guid.ToByteArray`), as `BlockIds.Fnv`.
- `static RequestPose(EntityId player, string name, int priority = 0) -> AnimationRequest` `0.2.58` — Requests a pose from this mod's live player graph.

## PlayerAnimStateStatus `0.2.1` — Where a mod's state stands.
enum: Live, Refused, Pending, Unavailable
