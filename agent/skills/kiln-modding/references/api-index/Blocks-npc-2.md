# Blocks (Kiln.Blocks): npc, part 2 of 2

## NpcBlocksApi — What creature blocks add to `Blocks` and `Act`.
Extension members (C# 14): call them on the receiver (`Act.X`, `Blocks.X`), not on `NpcBlocksApi`.
- `Blocks.Action(string name, Action<NpcView> run) -> void` — A rule action for data files: `{ "custom": "name" }`.
- `Blocks.AttackPicker(string name, Func<NpcView, string?> pick) -> void` — An attack picker for data files: `"pickAttack": "name"`.
- `Blocks.Brain(string name, Func<NpcBrain> make) -> void` — A brain for blocks in data files to name: `"brain": "name"`.
- `Blocks.Condition(string name, Func<NpcView, bool> check, double every = 1) -> void` — A rule condition for data files: `{ "custom": "name" }`.
- `Act.Effect(EffectRef effect, NpcEffectOn on = NpcEffectOn.Target) -> RuleAction` — Runs an effect block: on the creature's combat target (it did it), or on itself.
- `Blocks.Spawn(string creature, WorldPosition at, float yawDegrees = 0, CreatureSpawnOptions? options = null) -> Task<EntityId>` — Spawns a creature block of this mod (or `"other-mod:name"`) with all its parts.
- `Blocks.Target(string name, Func<NpcView, EntityId> pick) -> void` — A target picker for data files: `"pickTarget": "name"`.

## NpcBodies `0.2.17` — The build status of NPC blocks with a body of their own (`body.model`): whether this start's boot build made it, why not, or whether it waits for a restart.
- `static Status(BlockHandle<NpcBlock> npc) -> NpcBodyBuildResult` — The status of the NPC block `npc`.
- `static Status(string qualifiedBlockKey) -> NpcBodyBuildResult` — The status of the NPC block `qualifiedBlockKey`, `mod:block`: also for a block whose definition failed (no handle).

## NpcBodyBuildChangedEvent `0.2.17` — An NPC body's build status changed (`NpcBodies`): one event per change of state or generation, Failed and RemovalPendingRestart included.
- `After { get; } -> NpcBodyBuildResult` — The status now.
- `Before { get; } -> NpcBodyBuildResult` — The status before the change.
- `ClientSide { get; } -> bool` — Raised on a game client's main thread (else on a dedicated server's tick thread).

## NpcBodyBuildResult `0.2.17` — An NPC body's build status.
- `NpcBodyBuildResult(bool Ok, string? Reason, NpcBodyBuildState State, string ModId, string BlockKey, Guid Template, Guid Model, Guid Graph, ulong Generation)`
- `BlockKey { get; init; } -> string` — The NPC block's key, `mod:block`.
- `Generation { get; init; } -> ulong` — The boot build's generation for the body; 0 when none.
- `Graph { get; init; } -> Guid` — The animation graph the build used; empty when it has none.
- `Model { get; init; } -> Guid` — The model the build used; empty when it has none.
- `ModId { get; init; } -> string` — The id of the mod that defines the NPC block.
- `Ok { get; init; } -> bool` — True only when `State` is `NpcBodyBuildState.Ready`.
- `Reason { get; init; } -> string?` — Why the body is not ready (the boot build's refusal, `NoDefinition`, or a restart it waits for); null when Ok.
- `State { get; init; } -> NpcBodyBuildState` — Where the body stands: ready, failed, waiting for a restart, or removed.
- `Template { get; init; } -> Guid` — The clone the build used; empty when it has none.

## NpcBodyBuildState `0.2.17` — Where an NPC block's body of its own stands (`NpcBodies.Status`).
enum: PendingRestart, Ready, Failed, RemovalPendingRestart, Removed

## NpcBrain — Your code in place of the game's AI, for each creature whose behaviour names it: `Behaviour = new BehaviourBlock { Brain = () => new MyBrain() }`.
- `virtual Start(NpcControl npc) -> void` — Once, when it takes the creature over.
- `virtual Stop(NpcControl npc) -> void` — Once, when the creature is gone or the mod unloads.
- `abstract Tick(NpcControl npc) -> void` — Every step while the creature lives.

## NpcControl — One creature as a brain sees and drives it.
- `Alive { get; } -> bool` — True while the creature exists and is not dead.
- `Attack(string name) -> bool` — Starts one of its attacks by name: its sequence plays, and its hit lands where it lands.
- `Creature { get; } -> CreatureRef` — The creature's own changes, as a mod's layers: level, faction, AI values, overrides.
- `Effect(string effect, EntityId? on = null) -> void` — Runs an effect block on what it is after (or on `on`), with this creature as the one who did it.
- `Entity { get; } -> EntityId` — The creature's entity.
- `Face(WorldPosition to) -> void` — Turns toward a place where it stands.
- `MoveTo(WorldPosition to, bool run = false) -> void` — Walks (or runs) toward a place: the body turns and moves as its walk or run state plays.
- `Name { get; } -> string` — The creature block's name.
- `PerceptionPolicy { get; } -> NpcPerceptionPolicy` `0.2.3` — How this creature sees: its behaviour's `BehaviourBlock.Perception` as it was when the creature was spawned.
- `PerceptionStats { get; } -> NpcPerceptionStats` `0.2.3` — What its sight did so far: how many looks, and how each candidate's line of sight ended.
- `Pet { get; } -> PetSnapshot?` `0.2.33` — The pet this creature is, when its body is a pet's of a definition with `PetMovementMode.Brain` (Kiln.Pets): its...
- `PetOwner { get; } -> EntityId` `0.2.33` — The player entity of the pet's owner while they are in game (`NpcControl.Pet`); none otherwise.
- `Pose(AnimState state) -> void` — Holds a state of its animation while no sequence plays (the state input when nothing else sets one)...
- `PoseState { get; } -> AnimState?` `upcoming` — The state the game holds in this creature's animation state input now (`ActorInput.defaultAnimationStateId`, what...
- `Position { get; } -> WorldPosition?` — Where the creature is in metres, or null when it does not exist or has no transform.
- `Seen { get; } -> IReadOnlyList<EntityId>` — Enemies within its sight, nearest first, looked for four times a second.
- `Stop() -> void` — Stands still.
- `Target { get; set; } -> EntityId` — What it is after: the nearest of `NpcControl.Seen` until you set another.
- `TargetDistance { get; } -> double?` — Metres to `NpcControl.Target`, or null.
- `Time { get; } -> double` — Seconds since the brain took over.
- `View { get; } -> NpcView` — The creature as rules see it: health, phase, position.

## NpcEffectOn — Where a rule's effect lands.
enum: Target, Self

## NpcHandle `0.2.58` — The result of defining a roster NPC block.
- `AttachmentPoints { get; } -> IReadOnlyDictionary<string, BodyAttachmentPoint>` — The body's verified named points.
- `DisplayName { get; } -> string` — The NPC's name as players read it, in English (`NpcBlock.Name`).
- `VisualBounds { get; } -> BodyVisualBounds?` — The body's authored visual extents, when supplied.

## NpcLineContext `0.2.33` — What a `SpeechPick.By` callback is asked: which of the lines this player sees next.
- `NpcLineContext(EntityId Npc, EntityId Player, NpcLineKind Kind, int Opens, int Last, int Lines)`
- `Kind { get; init; } -> NpcLineKind` — The greeting, the farewell or the menu's line.
- `Last { get; init; } -> int` — The index this player saw last; -1 when none (or the game's own line).
- `Lines { get; init; } -> int` — How many lines the override has.
- `Npc { get; init; } -> EntityId` — The NPC.
- `Opens { get; init; } -> int` — How many times this player has seen this kind of line of this NPC since the override began.
- `Player { get; init; } -> EntityId` — The player whose game shows the line (the host's own player in a hosted world).

## NpcLineKind `0.2.33` — Which line of an NPC an override is for (since 0.2.0-dev.32).
enum: Greeting, Farewell, MenuLine

## NpcLines `0.2.33` — One mod's override of one NPC's farewell (`Npcs.Farewells`) or menu line (`Npcs.MenuLine`): its lines replace the game's, or `NpcLines.Clear` gives them back.
- `Clear() -> void` — Ends this override: the next mod's shows, else the game's own line.
- `Kind { get; } -> NpcLineKind` — Which line it is for: `NpcLineKind.Farewell` or `NpcLineKind.MenuLine`.
- `Mode { get; } -> SpeechMode` — What this override does now (`SpeechMode.Game` when it is clear).
- `ModId { get; } -> string` — The mod this override belongs to ("kiln" outside a mod).
- `Npc { get; } -> EntityId` — The NPC.
- `Pick { get; set; } -> SpeechPick` — How `NpcLines.Replace` picks among its lines each time (as `NpcSpeech.Pick`).
- `Priority { get; set; } -> int` — Its rank against other mods' overrides of the same NPC and line (higher wins).
- `Refresh() -> void` — Asks a `SpeechPick.By` callback again for every player now.
- `Replace(IEnumerable<UiText> lines) -> SpeechResult` — As `NpcLines.Replace`, with a text per language for each line.
- `Replace(params string[] lines) -> SpeechResult` — The NPC shows one of these lines instead of the game's (1 to 32 lines of up to 200 characters, the same in every...

## NpcMotionBinding `0.2.17` — Binds one chassis motion to an authored graph state.
- `NpcMotionBinding(NpcMotionRole Role, int Variant, AnimState State, Guid? InteractionKey = null)`
- `InteractionKey { get; init; } -> Guid?` — For `NpcMotionRole.Interaction`: the chassis interaction key, null to use the chassis's own (an explicit key must...
- `Role { get; init; } -> NpcMotionRole` — The motion this binding plays.
- `State { get; init; } -> AnimState` — The state of the body's authored animation graph that plays it.
- `Variant { get; init; } -> int` — Which variant of the role: 0, 1 or 2 for Sit, Sleep and Door (see `NpcMotionRole`), 0 for the others.

## NpcMotionRole `0.2.17` — A roster villager's motion.
enum: Sit, Sleep, Inspect, Greet, Talk, Reaction0, Reaction1, Refuse, IdleGesture0, IdleGesture1, Interaction, GreetingExtra, Farewell, DialogOption, AttentionGreeting, TurnLeftSmall, TurnLeftBig, TurnRightSmall, TurnRightBig, Jump, Door

## NpcMotionsBlock `0.2.17` — A complete roster body's motion bindings.
- `Bindings { get; init; } -> IReadOnlyList<NpcMotionBinding>` — One binding per role and variant, never last-wins.
- `OptionalFallback { get; init; } -> AnimState?` — A state to clamp/hold for missing optional motions.

## NpcOcclusionMode `0.2.3` — What stands between a brain and what it sees.
enum: DistanceAndFaction, Voxels

## NpcPerceptionPolicy `0.2.3` — How a creature with a brain sees.
- `FromOffset { get; init; } -> WorldPosition` — Added to the creature's position: where it looks from.
- `Occlusion { get; init; } -> NpcOcclusionMode` — What stands between the brain and what it sees.
- `ToOffset { get; init; } -> WorldPosition` — Added to a candidate's position: what of it must be visible.

## NpcPerceptionStats `0.2.3` — What a brain's sight did since the creature was spawned.
- `NpcPerceptionStats(ulong Updates, ulong Checks, ulong Visible, ulong Occluded, ulong NotLoaded, ulong OutOfGrid, ulong BudgetExceeded, ulong OutOfRange, ulong EntityGone, ulong OtherRefused, ulong CapabilityUnavailableUpdates, string? LastRefusal)`
- `BudgetExceeded { get; init; } -> ulong` — Candidates whose line could not be checked because the step's ray budget was used up.
- `CapabilityUnavailableUpdates { get; init; } -> ulong` — Looks made while `queries.line_of_sight` was off.
- `Checks { get; init; } -> ulong` — How many candidates were put to the line-of-sight question, in `NpcOcclusionMode.Voxels`.
- `EntityGone { get; init; } -> ulong` — Candidates that had left the world when the line was checked.
- `LastRefusal { get; init; } -> string?` — The latest look's last refusal, such as `OutOfGrid`, or null.
- `NotLoaded { get; init; } -> ulong` — Candidates whose line could not be checked because the terrain there was not loaded.
- `Occluded { get; init; } -> ulong` — Candidates the line of sight found blocked by terrain or a building.
- `OtherRefused { get; init; } -> ulong` — Candidates whose line was refused for any other reason, or whose ray was degenerate (no length, or not a number).
- `OutOfGrid { get; init; } -> ulong` — Candidates whose line could not be checked because it left the grid the query covers.
- `OutOfRange { get; init; } -> ulong` — Candidates farther than a ray reaches, counted without asking the query.
- `Updates { get; init; } -> ulong` — How many looks the brain made (four a second).
- `Visible { get; init; } -> ulong` — Candidates the line of sight found clear: they are seen.

## NpcPlace — Where an NPC is put: next to the first player, or at a spot.
- `At { get; init; } -> double[]?` — The spot, as x, y and z.
- `Distance { get; init; } -> double[]?` — Metres from the first player, between these two.
- `Exact { get; init; } -> bool` — Exactly `NpcPlace.At`: no ground, no base check.
- `InBase { get; init; } -> bool` — A base is fine (the default): a friendly NPC may stand in one, so it comes as near as `NpcPlace.Distance` asks while...
- `Once { get; init; } -> bool` — Only the first time in a world.

## Npcs `0.2.23` — Friendly NPCs' speech: a mod's own lines in the game's bubble over a villager, craftsperson or assistant, and, since 0.2.0-dev.32, in the NPC's dialogue menu: a...
- `static Available { get; } -> bool` — This game shows Kiln's speech in its own bubbles (a game client whose kiln.npcspeech found the bubble on this build...
- `static CanSpeak(EntityId npc) -> bool` — The entity is a friendly NPC with dialogue lines, the kind that has a speech bubble (a villager, a craftsperson, an...
- `static Farewells(EntityId npc) -> NpcLines` `0.2.33` — The calling mod's override of the NPC's farewell: the line in the dialogue menu's speech box when a player leaves...
- `static IsSaying(EntityId npc) -> bool` — True when a Say is showing over the NPC now.
- `static readonly MaxSay -> TimeSpan` — The shortest and longest `Npcs.Say`.
- `static MenuLine(EntityId npc) -> NpcLines` `0.2.33` — The calling mod's override of the NPC's own line in its dialogue menu: the speech box's text when a player opens the...
- `static MenuSay(EntityId npc, EntityId player, UiText text) -> SpeechResult` `0.2.33` — As `Npcs.MenuSay`, with a text per language.
- `static MenuSay(EntityId npc, EntityId player, string text) -> SpeechResult` `0.2.33` — Shows `text` in the speech box of `player`'s dialogue menu with the NPC: now if it is open, else when the player...
- `static readonly MinSay -> TimeSpan` — The shortest and longest `Npcs.Say`.
- `static Say(EntityId npc, UiText text, TimeSpan duration, SayOptions? options = null) -> SpeechResult` — As `Npcs.Say`, with a text per language (`UiText.Of(("en", "I'm starving"), ("de", "Ich verhungere"))`).
- `static Say(EntityId npc, string text, TimeSpan duration, SayOptions? options = null) -> SpeechResult` — Shows `text` in the NPC's speech bubble for `duration` (0.5 s to 60 s), with no voice-over, also when the NPC is not...
- `static Speech(EntityId npc) -> NpcSpeech` — The calling mod's override of the NPC's greeting bubble (a new handle each call; they all name the same override).
- `static SpeechOf(EntityId npc) -> SpeechMode` — What the NPC's greeting bubble does now, from every mod's overrides (a Say aside).
- `static StopSaying(EntityId npc) -> void` — Ends the calling mod's Say over the NPC before its time (another mod's Say stays).
- `static Topics(EntityId npc) -> NpcTopics` `0.2.33` — The calling mod's topics on the NPC's talk page in the game's dialogue menu: rows after the NPC's own (never...

## NpcSpeech `0.2.23` — One mod's override of one NPC's greeting bubble (`Npcs.Speech`; a farewell or the menu line is an `NpcLines`).
- `Clear() -> void` — Ends this override: the next mod's shows, else the game's own lines.
- `Kind { get; } -> NpcLineKind` `0.2.33` — Which line it is for: the bubble's greeting, the menu's farewell or the menu's own line.
- `Mode { get; } -> SpeechMode` — What this override does now (`SpeechMode.Game` when it is clear).
- `ModId { get; } -> string` — The mod this override belongs to ("kiln" outside a mod).
- `Npc { get; } -> EntityId` — The NPC.
- `Pick { get; set; } -> SpeechPick` `0.2.33` — How `NpcSpeech.Replace` picks among its lines each time the NPC greets (says farewell, opens its menu)...
- `Priority { get; set; } -> int` — Its rank against other mods' overrides of the same NPC (higher wins).
- `Refresh() -> void` `0.2.33` — Asks a `SpeechPick.By` callback again for every player now (its condition changed), instead of at each player's next...
- `Replace(IEnumerable<UiText> lines) -> SpeechResult` — As `NpcSpeech.Replace`, with a text per language for each line (`UiText.Of(("en", "..."), ("de", "..."))`).
- `Replace(params string[] lines) -> SpeechResult` — The NPC shows one of these lines instead of its own (a new pick each time it greets, as `NpcSpeech.Pick` says), with...
- `Suppress() -> SpeechResult` — No greeting bubble while this override is on, and no greeting voice-over (a player who presses E still gets the...

## NpcTopic `0.2.33` — One topic of a mod on an NPC's talk page: its `NpcTopic.Label` in the list, the NPC's `NpcTopic.Reply` in the speech box when a player picks it, and...
- `NpcTopic(string id, UiText label)` — A topic with a label per language.
- `NpcTopic(string id, string label)` — A topic with the same label in every language.
- `Close { get; init; } -> bool` — Picking the topic ends the talk on the player's screen at once through the game's own leave.
- `Hint { get; init; } -> NpcTopicHint` — The marker in the list.
- `Id { get; } -> string` — The topic's id within its mod: the same id names the same topic (Remove, the pick).
- `Label { get; } -> UiText` — Its text in the topic list.
- `const MaxIdLength = 64 -> int` — The longest topic id, in characters: 64.
- `OnPick { get; init; } -> Action<NpcTopicContext>?` — Runs on the host's tick thread when a player picks the topic (the host's own player too), as the mod that set it.
- `Reply { get; init; } -> UiText?` — What the NPC answers in the speech box when a player picks it (the game's reveal, no voice-over).

## NpcTopicContext `0.2.33` — A pick of a topic: which NPC, which player, which topic.
- `ModId { get; } -> string` — The mod whose topic it is.
- `Npc { get; } -> EntityId` — The NPC.
- `Player { get; } -> EntityId` — The player who picked it (the host's own player, or a joined player).
- `Reply(UiText text) -> SpeechResult` — As `NpcTopicContext.Reply`, with a text per language.
- `Reply(string text) -> SpeechResult` — Answers this player in the speech box of their menu with the NPC (`Npcs.MenuSay`).
- `Topic { get; } -> NpcTopic` — The topic picked.

## NpcTopicHint `0.2.33` — The marker a topic gets in the dialogue menu's list (the game's uiHintType).
enum: None, Hint, Attention, MainQuest

## NpcTopics `0.2.33` — One mod's topics on one NPC's talk page (`Npcs.Topics`).
- `Add(NpcTopic topic) -> SpeechResult` — Adds a topic at the end, or replaces this mod's topic with the same id where it is.
- `Clear() -> void` — Removes all of this mod's topics of the NPC.
- `List { get; } -> IReadOnlyList<NpcTopic>` — This mod's topics of the NPC now, in their order.
- `const MaxTopics = 16 -> int` — The most topics a page shows (every mod's together).
- `ModId { get; } -> string` — The mod these topics belong to ("kiln" outside a mod).
- `Npc { get; } -> EntityId` — The NPC.
- `Remove(string id) -> SpeechResult` — Removes this mod's topic with that id (nothing when there is none).
- `Set(params NpcTopic[] topics) -> SpeechResult` — This mod's topics of the NPC become these (none: `NpcTopics.Clear`).

## Place `0.2.32` — A named place of the game's world (`Places`): its name as players see it, its kind, and the space the game counts as being there (the range in which a player...
- `Category { get; } -> string` — What it is, as the admin map's categories name it: "area" (a region), "village", "camp", "farm", "mine", "cave"...
- `Contains(WorldPosition position) -> bool` — The position is in the space the game counts as this place: within a sphere's radius of its middle, or inside its...
- `DebugName { get; } -> string` — The game's name of the template ("8kMapLabel_deepforest_Town_04_Peasap"; "BigDungeon" for a big dungeon's box)...
- `DisplayName { get; } -> string` — The name players see, never null or empty (as every Kiln type's `DisplayName`, docs/kiln/modding/display-names.md)...
- `DisplayNameIn(string? language) -> string` — The name in `language` ("de-de"; null or "" for the game's text language), as `Place.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `Place.DisplayName` comes from.
- `Kind { get; } -> PlaceKind` — Region, dungeon or point of interest.
- `NameTag { get; } -> uint` — The game's loca tag of its name (FNV-1a of the name's GUID), 0 when it has none.
- `Position { get; } -> WorldPosition` — Where the game places its map marker (the space it covers is around it, see `Place.Contains`).
- `Radius { get; } -> double` — How far the place reaches from its middle, in metres: a sphere's radius, a box's longest half size.

## Price — A price: so many of an item.
- `Price(ItemRef Item, int Count)`
- `Count { get; init; } -> int` — How many of it.
- `Item { get; init; } -> ItemRef` — The item asked for.
- `static Of(ItemRef item, int count = 1) -> Price` — A price of `count` of `item`.

## RetargetBlock — How `AnimationBlock.Clips` authored on another rig play on `AnimationBlock.Skeleton`: joints are paired by name, each paired joint turns as its source turns away from...
- `ByName { get; init; } -> bool?` — Pair joints of the same name that `RetargetBlock.Map` leaves out.
- `Map { get; init; } -> IDictionary<string, string>` — The clip file's joint -> the skeleton's joint.
- `Reference { get; init; } -> RetargetPose?` — A pose of the clip file that shows the skeleton's rest posture, when the file's own rest pose doesn't (an A-pose rig...
- `Scale { get; init; } -> double?` — How far translations go on the skeleton.
- `Translate { get; init; } -> IReadOnlyList<string>?` — The clip file's joints whose movement carries over.

## RetargetPose — A frame of one of the clip file's animations: `new("TPose")`.
- `RetargetPose(string Animation, double At = 0)`
- `Animation { get; init; } -> string` — The name of one of the clip file's animations.
- `At { get; init; } -> double` — Seconds into it, from 0.

## RoamTask `0.2.17` — Walk to a random spot around home, by the villager's own roaming range.

## RosterBlock — A place in the game's roster of NPCs: unlocked, summoned with a tool, given a bed.
- `Description { get; init; } -> string?` — The roster page's text about it.
- `RoamingRange { get; init; } -> double?` — How far it wanders from where it is placed.
- `SummonTool { get; init; } -> string?` — What the tool that summons it is called under its name ("Tobin's Whistle").
- `UnlockedBy { get; init; } -> string?` — A knowledge name of the mod's quests that unlocks it; null: always.

## RoutineAssignmentChangedEvent `0.2.17` — A villager's routine assignment changed: assigned, replaced, suspended by a manual command, resumed, or removed.
- `After { get; } -> RoutineSnapshot` — The assignment after it (state `RoutineAssignmentState.Removed` for a removal).
- `Before { get; } -> RoutineSnapshot?` — The assignment before the change; null when the villager had none.
- `Reason { get; } -> string` — What happened: `Assigned`, `Replaced`, `ManualSuspended` (a Reset or GoTo command reached the villager), `Resumed`...
- `Teardown { get; } -> bool` — The world is stopping: see the remarks.

## RoutineAssignmentState `0.2.17` — Where a villager's routine assignment stands.
enum: Assigned, ManualSuspended, PendingSpawn, VersionMismatch, Removed

## RoutineBlock `0.2.17` — A day plan for a villager: `RoutineBlock.Windows` of the game day, each with a task, and the `RoutineBlock.Fallback` for the minutes no window covers.
- `Fallback { get; init; } -> RoutineTask` — The task for a minute no window covers, and after a `SleepTask` the game does not allow now: `VanillaTask` (the...
- `Version { get; init; } -> uint` — The version of the plan's content, 1 or more.
- `Was { get; init; } -> string?` — The block name this plan had before a rename: its identity stays `<mod>:<Was>`, so saved assignments still find it.
- `Windows { get; init; } -> IReadOnlyList<RoutineWindow>` — The windows of the day, at most 64.

## RoutineJob `upcoming` — One job of a station, as its `RoutineStation.Work` gets it.
- `DisplayName { get; } -> string` — "Job at mill".
- `Id { get; init; } -> Guid` — The job's id: the same for its replay after a restart.
- `Invocation { get; init; } -> ulong` — The job task's invocation (`RoutineTaskChangedEvent.Invocation`); 0 on a replay (that task was the earlier session's).
- `NpcId { get; init; } -> uint` — The villager.
- `Replay { get; init; } -> bool` — The effect began before a restart (or the station's mod's reload) and did not end: it may already be in the world.
- `Spot { get; init; } -> int` — The index in `RoutineStation.Spots` of the spot he worked at.
- `Station { get; init; } -> string` — The station's name.

## RoutineJobOutcome `upcoming` — How a job ends (`RoutineStation.Work`, `Routines.SettleJob`).
enum: Done, Failed, NoIngredients, NoOutputSpace

## RoutinePlace `upcoming` — A place of a villager as `Routines.SetPlace` or `Routines.SetPlace` set it (`Routines.PlaceOf`): a point, or the entity it follows.
- `At { get; init; } -> WorldPosition?` — The point it was set to; null when it follows an entity.
- `DisplayName { get; } -> string` — "Point (10.0, 0.0, 5.0)" or "Follows entity 42".
- `Target { get; init; } -> EntityId` — The entity it follows, as SetPlace took it; `EntityId.None` for a point.

## RoutineResult `0.2.17` — The answer to a change of a villager's routine (assign, remove, resume).
- `RoutineResult(bool Ok, string? Reason, uint NpcId, ulong Revision)`
- `NpcId { get; init; } -> uint` — The villager.
- `Ok { get; init; } -> bool` — True when the change happened or was already in effect.
- `Reason { get; init; } -> string?` — Why not: `OwnedBy:<mod>` (another mod's routine is on this villager), `WorldStopped`, `Revoked`, `QueueFull`.
- `Revision { get; init; } -> ulong` — The assignment's revision after the change: it rises with every change of the assignment and never falls.

## RoutineRoom `upcoming` — Empty slots a station's job reserves (`RoutineStation.Room`).
- `RoutineRoom()`
- `RoutineRoom(EntityId Inventory, int Slots, InventoryCategory Category = InventoryCategory.Generic)`
- `Category { get; init; } -> InventoryCategory` — Which of its inventories (the generic one by default).
- `DisplayName { get; } -> string` — "2 empty slots in entity 42".
- `Inventory { get; init; } -> EntityId` — The inventory's owner.
- `Slots { get; init; } -> int` — How many empty slots, 1 or more.

## Routines `0.2.17` — Villager routines: bind a day plan (`RoutineBlock`, defined with `Blocks.Define` or in the `routines` section of blocks/*.json) to a villager.
- `static Assign(Villager npc, BlockHandle<RoutineBlock> plan) -> Task<RoutineResult>` — Binds `plan` to `npc`, or replaces the calling mod's plan on it.
- `static ClearPlace(Villager npc, string name) -> void` `upcoming` — Takes the place `name` of `npc` away: a task that names it is refused `PlaceMissing` until it is set again, and a...
- `static DefineStation(string name, RoutineStation station) -> void` `upcoming` — Defines the calling mod's station `name` for its routines' `JobTask` windows that name it, or replaces it.
- `static Inspect(Villager npc) -> RoutineSnapshot?` — The routine on `npc` now (any mod's), or null when it has none.
- `static PlaceOf(Villager npc, string name) -> RoutinePlace?` `upcoming` — The place `name` of `npc` as the calling mod set it (`Routines.SetPlace` or `Routines.SetPlace`): its point, or the...
- `static Places(Villager npc) -> IReadOnlyDictionary<string, RoutinePlace>` `upcoming` — Every place the calling mod set on `npc`, by name (as `Routines.PlaceOf` reads each).
- `static Remove(Villager npc) -> Task<RoutineResult>` — Takes the calling mod's routine off `npc`: the game chooses for it again.
- `static RemoveStation(string name) -> bool` `upcoming` — Takes the calling mod's station `name` away: its villagers' jobs end without their effect (a job whose effect has...
- `static Resume(Villager npc) -> Task<RoutineResult>` — Ends the suspension a manual command put on `npc`'s routine: it decides again at the villager's next decision...
- `static SetPlace(Villager npc, string name, EntityId target) -> void` `upcoming` — Sets the place `name` of `npc` to follow an entity: a player, a creature, another villager.
- `static SetPlace(Villager npc, string name, WorldPosition at) -> void` `upcoming` — Sets the place `name` of `npc` for the calling mod's routine: its `GoToTask` windows that name it as their place...
- `static SettleJob(Villager npc, ulong invocation, RoutineJobOutcome outcome) -> bool` `upcoming` — Settles the job a villager of the calling mod's routine works at: the job task `invocation`...
- `static Station(string name) -> RoutineStation?` `upcoming` — The calling mod's station `name` as `Routines.DefineStation` took it (the same spots, needs, room and...
- `static Stations { get; } -> IReadOnlyDictionary<string, RoutineStation>` `upcoming` — Every station of the calling mod, by name (as `Routines.Station` reads each).

## RoutineSnapshot `0.2.17` — A villager's routine at one moment.
- `RoutineSnapshot(uint NpcId, string Owner, string Key, uint PlanVersion, ulong Revision, RoutineAssignmentState Assignment, int WindowIndex, ulong Invocation, RoutineTask? Task, RoutineTaskState TaskState, VillagerState NativeState, string? LastReason)`
- `Assignment { get; init; } -> RoutineAssignmentState` — Where the assignment stands.
- `Invocation { get; init; } -> ulong` — The serial of the current task: each task the routine starts has the next one.
- `Key { get; init; } -> string` — The plan's identity, `<mod>:<name>`.
- `LastReason { get; init; } -> string?` — The last refusal or suspension, or null: a task's refusal (`NativeSleepNotCurrentlyAllowed`, `TaskFailed`, ...) or...
- `NativeState { get; init; } -> VillagerState` — The game's state of the villager.
- `NpcId { get; init; } -> uint` — The villager.
- `Owner { get; init; } -> string` — The mod whose plan it is.
- `PlanVersion { get; init; } -> uint` — The plan's `RoutineBlock.Version`.
- `Revision { get; init; } -> ulong` — The assignment's revision.
- `Task { get; init; } -> RoutineTask?` — The current task, or null.
- `TaskState { get; init; } -> RoutineTaskState` — Where it stands.
- `WindowIndex { get; init; } -> int` — The window of the current task; -1: the fallback, or no task.

## RoutineStation `upcoming` — A station of a mod's routines (`Routines.DefineStation`): where its workers stand, what each job reserves, and the one effect of a job.
- `DisplayName { get; } -> string` — "Station of 2 spots".
- `Needs { get; init; } -> IReadOnlyList<RoutineStock>` — What each job reserves in an inventory before he walks there: a job waits (`NoIngredients`) while an inventory has...
- `Room { get; init; } -> IReadOnlyList<RoutineRoom>` — The empty slots each job reserves in an inventory: a job waits (`NoOutputSpace`) while an inventory has fewer than...
- `Spots { get; init; } -> IReadOnlyList<WorldPosition>` — Where workers stand, one worker per spot: as many workers work at once as there are spots.
- `Work { get; init; } -> Func<RoutineJob, Task<RoutineJobOutcome>>` — The job's effect, called once per job on the tick thread when its work time is over (and once more with...

## RoutineStock `upcoming` — Items a station's job reserves (`RoutineStation.Needs`).
- `RoutineStock()`
- `RoutineStock(EntityId Inventory, ItemId Item, int Count)`
- `Count { get; init; } -> int` — How many, 1 or more.
- `DisplayName { get; } -> string` — "3 of item 1234 in entity 42".
- `Inventory { get; init; } -> EntityId` — The inventory's owner: a chest, a station, a villager.
- `Item { get; init; } -> ItemId` — The item.

## RoutineTask `0.2.17` — What a villager does in a window: one of the game's own villager tasks.
- `RoutineTask(RoutineTask original)`

## RoutineTaskChangedEvent `0.2.17` — A task of a villager's routine changed state: chosen at a decision, started, completed, refused by the game (no seat, no bed, sleep not allowed now), or suspended.
- `From { get; } -> RoutineTaskState` — The task's state before the change.
- `Invocation { get; } -> ulong` — The task's serial: every task a routine starts has its own.
- `Key { get; } -> string` — The plan's identity, `<mod>:<name>`.
- `NpcId { get; } -> uint` — The villager.
- `PlanVersion { get; } -> uint` — The plan's Version (the one its definition declares) of the assignment the task belongs to.
- `Reason { get; } -> string?` — Why it was refused or suspended (`NativeSleepNotCurrentlyAllowed`, `TaskFailed`, `NoTransition`, `SafetyInterrupt`...
- `Revision { get; } -> ulong` — The assignment's revision when the change was reported.
- `Task { get; } -> RoutineTask?` — The task; null when there is none.
- `Teardown { get; } -> bool` — The world is stopping.
- `To { get; } -> RoutineTaskState` — The task's state after the change.

## RoutineTaskState `0.2.17` — Where one task of a routine stands.
enum: None, Chosen, Started, Completed, Refused, Suspended, Working `upcoming`

## RoutineWindow `0.2.17` — One window of a `RoutineBlock`: from `StartMinute` up to, not including, `EndMinute`, in minutes of the game day (0..1439; 0 is midnight).
- `RoutineWindow(int StartMinute, int EndMinute, RoutineTask Task, int Priority = 0, bool AllDay = false)`
- `AllDay { get; init; } -> bool` — The whole day; then both minutes are 0.
- `EndMinute { get; init; } -> int` — The first minute after the window.
- `Priority { get; init; } -> int` — Among the windows that cover a minute the highest wins; equal ones go to the window written first.
- `StartMinute { get; init; } -> int` — The first minute of the window.
- `Task { get; init; } -> RoutineTask` — What the villager does in it.

## RuleBlock — A rule: on a trigger, every so often, when its conditions hold, do something.
- `Chance { get; init; } -> double` — 0..1.
- `Cooldown { get; init; } -> double` — Seconds before it can fire again.
- `Do { get; init; } -> IReadOnlyList<RuleAction>` — What it does when it fires, in order: kiln.creatures' `Act` actions.
- `Every { get; init; } -> double` — Seconds between looks at the conditions, more than 0 and at most 3600.
- `Name { get; init; } -> string?` — What the rule is called.
- `On { get; init; } -> RuleMode` — When it is looked at: every `RuleBlock.Every` seconds by default, or on entering a phase, starting an attack, ...
- `When { get; init; } -> IReadOnlyList<RuleCondition>` — All of these hold.

## SayOptions `0.2.23` — How a `Npcs.Say` goes.
- `SayOptions(bool Interrupt = true)`
- `Interrupt { get; init; } -> bool` — True (the default): it replaces a Say that is still showing over that NPC, also another mod's.

## Shape — Where particles head at spawn: `Shape.Up`, `Shape.Sphere`, `Shape.Outward`, or `Shape.Cone`.
- `static Cone(float degrees) -> Shape` — A cone around up: half angle in degrees, 0 to 180.
- `static readonly Outward -> Shape` — Away from the centre of the `ParticleBlock.Shape`: out of a sphere, along a disc's plane, across a line.
- `static readonly Sphere -> Shape` — In any direction.
- `static readonly Up -> Shape` — Straight up along the effect's up.

## SitTask `0.2.17` — Find a seat nearby, walk to it and sit.

## SleepTask `0.2.17` — Go to the assigned bed and sleep, when the game lets this villager sleep now (its own sleep and wake times).

## SpawnBlock — Where a creature turns up by itself: in place of the game's creatures of a template.
- `Chance { get; init; } -> double` — 0..1 of them.
- `DayOnly { get; init; } -> bool` — Only by day.
- `NightOnly { get; init; } -> bool` — Only at night.
- `Replaces { get; init; } -> string` — A game creature: `GameTemplates` constant or name.

## SpeechMode `0.2.23` — What an NPC's greeting bubble does now.
enum: Game, Suppress, Replace

## SpeechPick `0.2.33` — How a `NpcSpeech.Replace` picks its line each time the NPC greets (says farewell, opens its menu).
- `static By(Func<NpcLineContext, int> choose) -> SpeechPick` — The host decides for each player: `choose` runs on the host's tick thread and returns the index of the line that...
- `static InOrder { get; } -> SpeechPick` — The lines in turn, one per greeting, from the first, picked by each player's own game.
- `static Random { get; } -> SpeechPick` — A new line at random each time (never the same line twice in a row when there are two or more), picked by each...
- `static Seeded(int seed) -> SpeechPick` — The same line for the same greeting everywhere: a mix of `seed`, the NPC and how many times the player has seen it...

## SpeechResult `0.2.23` — The answer to a speech call.
- `SpeechResult(bool Ok, string? Reason)`
- `Ok { get; init; } -> bool` — True when it was accepted.
- `Reason { get; init; } -> string?` — Why not (null when `Ok`), or, when accepted, a note on where it cannot show (null when nothing to say).

## Sphere — A sphere.
- `static Of(double radius) -> ColliderBlock` — A sphere collider of this radius in metres.

## VanillaTask `0.2.17` — The game's own choice: its sleep check, its social targets and its weighted pick run as without a plan.

## VendorBlock — What an NPC sells: item -> its price.
- `Gives { get; init; } -> IDictionary<ItemRef, int>?` — How many one trade gives, per item; 1 when left out.
- `Sells { get; init; } -> IDictionary<ItemRef, Price>` — The wares: each item to its price, which becomes a recipe at the workshop.
- `Workshop { get; init; } -> string?` — The workshop (`0x...`).
