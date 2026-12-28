# Quests (Kiln.Quests): part 3 of 3

## QuestLog — A character's quests (`Quests.Of`), read when it is made.
- `Active { get; } -> IEnumerable<QuestEntry>` — The quests that are active.
- `All { get; } -> IReadOnlyList<QuestEntry>` — Every quest: the game's journal quests, then Kiln quests.
- `Completed { get; } -> IEnumerable<QuestEntry>` — The quests that are done.
- `Find(string idOrName) -> QuestEntry?` — By id (`quest:0x8755c335`, `0x8755c335`, `mymod:tobin`, or a Kiln quest's id within its mod) or name...
- `Kiln { get; } -> IEnumerable<QuestEntry>` — The quests mods defined.
- `Player { get; } -> EntityId` — The player entity this list was made for.
- `StatusOf(string idOrName) -> QuestStatus` — The status of the quest `idOrName` (as for `QuestLog.Find`); `QuestStatus.Locked` when there is no such quest.
- `Vanilla { get; } -> IEnumerable<QuestEntry>` — The game's own journal quests.

## QuestMarker — A step's map marker.
- `QuestMarker(WorldPosition? At = null, double Radius = 0, bool Waypoint = true, UiText? Name = null, string? Base = null)`
- `At { get; init; } -> WorldPosition?` — A fixed place (null: the step's other place decides).
- `Base { get; init; } -> string?` — The marker template to copy.
- `Name { get; init; } -> UiText?` — The marker's name on the map (default the step's text).
- `Radius { get; init; } -> double` — The marker's radius in metres; 0 when none is given.
- `Waypoint { get; init; } -> bool` — Also write the player's waypoint, the game's own map and compass pin (default true).

## QuestNpcDefinition — An NPC a quest or conversation refers to: a game NPC, or a new one (`QuestNpcDefinition.Clone`), found by its template or placed in the world...
- `At { get; set; } -> WorldPosition?` — Where it stands (the JSON's `place.at`): with no entity found, this spot still counts as the NPC.
- `Clone { get; set; } -> bool` — A new NPC: a copy of `QuestNpcDefinition.Template` under its own GUID, one per world.
- `CloneGuid { get; set; } -> Guid?` — The clone's GUID.
- `CloneName { get; set; } -> string?` — The clone's template name; null derives it.
- `Dialogue { get; set; } -> string?` — The conversation it opens.
- `FullId { get; } -> string` — `<modId>:<id>`, or just the id outside a mod.
- `Id { get; init; } -> string` — The NPC's id.
- `ModId { get; } -> string` — The mod that defined it.
- `Name { get; set; } -> UiText?` — The NPC's display name.
- `Place { get; set; } -> QuestPlace?` — Where Kiln puts it in the world, once it can: on real ground, outside every base unless `QuestPlace.InBase`.
- `TalkRange { get; set; } -> double` — How close a player must be to talk (metres).
- `Template { get; set; } -> string?` — Template name of the entity (of a clone: the base).

## QuestObjective — One thing to do in a step.
- `At { get; set; } -> WorldPosition?` — Reach: the place.
- `static Collect(string item, int count = 1) -> QuestObjective` — A collect objective: hold `count` of `item` (name or id).
- `Count { get; set; } -> int` — How many (kills, items, crafts, signals).
- `CountDestroyed { get; set; } -> bool` — Kill: Kiln.Spawn destroying a matching entity counts too (off: only deaths count).
- `static Custom(string signal, int count = 1) -> QuestObjective` — A custom objective: a counter that `Quests.Signal` calls with `signal` raise to `count`.
- `static Deliver(string item, int count, string to) -> QuestObjective` — A deliver objective: hand `count` of `item` to the NPC `to`.
- `Family { get; set; } -> string?` — Kill: part of the template name ("Scavenger", "Vukah").
- `static HasKnowledge(string name) -> QuestObjective` — A knowledge objective: done while the game's knowledge `name` holds.
- `Item { get; set; } -> string?` — Collect, deliver, craft, build: item name or id.
- `static Kill(string? template = null, string? family = null, string? tag = null, int count = 1) -> QuestObjective` — A kill objective: `count` kills, matched by exact `template`, part of the template name (`family`) or a...
- `Kind { get; init; } -> QuestObjectiveKind` — What this objective asks for.
- `Knowledge { get; set; } -> string?` — Knowledge: the name that must hold ("npc:...", "quest:...", "query:...", "0x...").
- `Line { get; set; } -> string?` — Talk: a game dialogue line ("line:...", "0x..."), or a line of Kiln.Quests/Native.
- `Marker { get; set; } -> string?` — Reach: a template name; the nearest entity of that template is the place.
- `Near { get; set; } -> WorldPosition?` — Kill: only near this place (with `QuestObjective.Radius`).
- `Node { get; set; } -> string?` — Talk: a node of a Kiln conversation that must be reached.
- `Npc { get; set; } -> string?` — Talk: the NPC (an id of `npcs`, a template name, or "npc:\<debugName>").
- `Offset { get; set; } -> WorldPosition?` — Reach: an offset in metres from where the player stood when the step started, instead of `QuestObjective.At`.
- `Progress { get; set; } -> Func<QuestContext, int>?` — Custom, C#: polled about once a second, returns the current count.
- `Radius { get; set; } -> double` — Reach, kill: metres.
- `static Reach(WorldPosition at, double radius = 10) -> QuestObjective` — A reach objective: come within `radius` metres of `at`.
- `Recipe { get; set; } -> string?` — Craft: recipe id ("0x...").
- `Signal { get; set; } -> string?` — Custom: `Quests.Signal` with this name adds to the counter.
- `Site { get; set; } -> bool` — Reach: the step's `QuestStep.Site` is the place.
- `Tag { get; set; } -> string?` — Kill: the Kiln.Spawn tag of the victim.
- `static Talk(string npc, string? node = null, string? line = null) -> QuestObjective` — A talk objective: talk to `npc`, optionally reaching a conversation `node` or saying a dialogue `line`.
- `Template { get; set; } -> string?` — Kill: exact template name.
- `Text { get; set; } -> UiText?` — Shown instead of the step's text when a step has several objectives.
- `To { get; set; } -> string?` — Deliver: the NPC who receives the items.

## QuestObjectiveKind — What an objective asks for.
enum: Kill, Collect, Deliver, Reach, Talk, Craft, Build, Knowledge, Custom

## QuestObjectiveProgressEvent — An objective's counter changed.
- `Holder { get; } -> QuestHolder` — Whose counter changed.
- `Index { get; } -> int` — The objective's place in the step.
- `Objective { get; } -> QuestObjective` — The objective whose counter changed.
- `OldValue { get; } -> int` — The counter before the change.
- `Quest { get; } -> QuestDefinition` — The quest the objective belongs to.
- `Step { get; } -> QuestStep` — The step the objective belongs to.
- `Target { get; } -> int` — The count the objective needs (`QuestObjective.Count`).
- `Value { get; } -> int` — The counter after the change.

## QuestPlace — A place found at run time: on real ground (the voxel surface), outside every player base, not too steep.
- `At { get; set; } -> WorldPosition?` — Search around this place.
- `BaseMargin { get; set; } -> double` — Metres to keep from a base's build zone (default 20).
- `Exact { get; set; } -> bool` — Exactly `QuestPlace.At`: no ground, no base check.
- `InBase { get; set; } -> bool` — A base is fine (a friendly NPC that belongs in one).
- `MaxDistance { get; set; } -> double` — Metres from the centre of the search, at most.
- `MinDistance { get; set; } -> double` — Metres from the centre of the search.
- `NearNpc { get; set; } -> string?` — Search around this NPC of the mod's `npcs`.
- `NearPlayer { get; set; } -> bool` — Search around the player who gets there first (the default when nothing else is given).

## QuestProgress — One holder's standing in one quest.
- `QuestProgress(QuestDefinition Quest, QuestHolder Holder, QuestStatus Status, string? StepId, int StepIndex, IReadOnlyDictionary<string, int> Counters, int Completions)`
- `Completions { get; init; } -> int` — How many times the holder has completed the quest.
- `Counter(int objective = 0) -> int` — The counter of an objective of the current step.
- `Counters { get; init; } -> IReadOnlyDictionary<string, int>` — A copy of the objective counters, keyed `<step>#<objective>` (see `QuestRecord.CounterKey`).
- `Holder { get; init; } -> QuestHolder` — Whose standing this is.
- `Quest { get; init; } -> QuestDefinition` — The quest's definition.
- `Status { get; init; } -> QuestStatus` — Where the quest stands for the holder.
- `StepId { get; init; } -> string?` — The id of the current step; null when the quest is not active.
- `StepIndex { get; init; } -> int` — The current step's 0-based index in `QuestDefinition.Steps`; meaningful while the quest is active.

## QuestRecord — A holder's state in one quest, as stored.
- `Completions { get; set; } -> int` — How many times it has been completed.
- `static CounterKey(string step, int objective) -> string` — The key of an objective's counter in `QuestRecord.Counters`: `<step>#<objective>` (the objective's index in the step).
- `Counters { get; set; } -> Dictionary<string, int>` — "\<step>#\<objective>" -> count.
- `EnteredAt { get; set; } -> long` — When the step started (not saved): a step the player already fulfils stays on screen a moment before it passes.
- `FinishedAt { get; set; } -> long` — When it was completed or failed, in Unix seconds (UTC); 0 while it runs.
- `RewardsPending { get; set; } -> bool` — Rewards still to pay (the player was offline when an admin completed it).
- `StartedAt { get; set; } -> long` — When it started, in Unix seconds (UTC).
- `Status { get; set; } -> QuestStatus` — Where the quest stands for this holder (it starts as `QuestStatus.Active`).
- `StepId { get; set; } -> string?` — The current step (an id, so a changed definition keeps its place); null when not active.
- `StepIndex { get; set; } -> int` — The 0-based index of the current step in the quest's steps.
- `StepOrigin { get; set; } -> double[]?` — Where the player stood when the step started (for reach offsets).

## QuestResult — The answer to a quest change.
- `QuestResult(bool Ok, string Reason, QuestStatus Status)`
- `Ok { get; init; } -> bool` — True when the change happened; false when it was refused.
- `Reason { get; init; } -> string` — Why it was refused; empty when `Ok`.
- `Status { get; init; } -> QuestStatus` — The quest's status after the call (when it was refused: the status it kept).

## Quests — Kiln quests: chains defined by mods (quests/*.json or `Quests.Define`), run by the server for players, parties and the world.
- `static Abandon(string quest, QuestHolder holder) -> QuestResult` — A player gives up a quest: back to available (when it may be retried), else failed.
- `static Actions { get; } -> IReadOnlyList<NamedCodeInfo>` `1.0.0` — Every code action registered now (`Quests.RegisterAction`), by name (ordinal): every mod's and Kiln's...
- `static Advance(string quest, QuestHolder holder, string? step = null, bool force = false) -> Task<QuestResult>` — Finishes a holder's current step: objectives that are still open are refused unless they are talk or custom (a...
- `static Available { get; } -> bool` — Always true: the quest engine is part of Kiln.Quests (see `Quests.Status` for what it holds).
- `static BindNpc(string fullNpcId, EntityId entity) -> void` — Says that this entity is that NPC (it wins over the search by template).
- `static BoundNpc(string fullNpcId) -> EntityId` `0.2.71` — The entity `Quests.BindNpc` (or a quest's spawn action, or an NPC copy) bound to the NPC `fullNpcId`, by the same...
- `static CanStart(string quest, QuestHolder holder) -> bool` — A quest can be started now: never started, or done and repeatable, or failed and retryable, and its requirements hold.
- `static ChatLanguage { get; set; } -> string` — Text language of chat lines (vanilla clients do not tell the server theirs).
- `static Complete(string quest, QuestHolder holder) -> QuestResult` — Completes a quest for a holder now (rewards paid; past the remaining steps).
- `static Define(QuestDefinition quest) -> QuestDefinition` — Registers a quest as the calling mod's (it goes away when the mod unloads; states stay).
- `static DefineNpc(QuestNpcDefinition npc) -> QuestNpcDefinition` — Registers an NPC a quest or conversation can refer to, as the calling mod's.
- `static DefineNpcCopies(string id, string template, int count) -> NpcCopies` `0.2.63` — Reserve independent, persistent villager copies of one active NPC template.
- `static Definitions { get; } -> IReadOnlyList<QuestDefinition>` — Every quest defined now.
- `static EnsureStarted() -> void` — Starts the engine (Kiln does this at its first service tick; a mod may call it earlier).
- `static Evaluate(QuestCondition condition, QuestContext context) -> bool` — Evaluates a condition the way the engine does.
- `static Fail(string quest, QuestHolder holder, string reason = "") -> QuestResult` — Fails an active quest for a holder.
- `static Find(string id, string? modId = null) -> QuestDefinition?` — A quest by full id, or by its own id when only one mod has it (or in `modId`).
- `static FindAction(string name) -> NamedCodeInfo?` `1.0.0` — The code action `Quests.RegisterAction` registered under `name`, as JSON's `{"call": name}` names it: whose it is...
- `static FindPredicate(string name) -> NamedCodeInfo?` `1.0.0` — The code condition `Quests.RegisterPredicate` registered under `name`, as JSON's `{"predicate": name}` names it...
- `static LineResolver { get; set; } -> Func<string, string, uint?>?` — Maps a talk objective's `line` to a line id when the knowledge names do not know it (modId, text)...
- `static NpcDefinitions { get; } -> IReadOnlyList<QuestNpcDefinition>` — Every NPC defined now.
- `static Of(EntityId player) -> QuestLog` — A player's quests, vanilla and Kiln (tick thread).
- `static Of(Player player) -> QuestLog` — A player's quests, vanilla and Kiln, as `Quests.Of` (tick thread).
- `static PlaceOf(string quest, string step) -> WorldPosition?` — The place a step found: on the ground, outside every base.
- `static Predicates { get; } -> IReadOnlyList<NamedCodeInfo>` `1.0.0` — Every code condition registered now (`Quests.RegisterPredicate`), by name (ordinal): every mod's and Kiln's...
- `static Progress(string quest, QuestHolder holder) -> QuestProgress?` — A holder's standing in a quest (null when never started).
- `static ProgressOf(EntityId player) -> IReadOnlyList<QuestProgress>` — Every quest a player in game has a record of (`Quests.ProgressOf`).
- `static ProgressOf(QuestHolder holder) -> IReadOnlyList<QuestProgress>` — Every quest a holder has a record of, world quests included.
- `static RecentActions { get; } -> IReadOnlyList<string>` — The last action outcomes: rewards paid, items taken, what failed and why (newest last).
- `static RegisterAction(string name, Func<QuestActionContext, Task> action) -> void` — A code action for JSON's `{"call": "name"}`, as the calling mod's.
- `static RegisterPredicate(string name, Func<QuestContext, bool> predicate) -> void` — A code condition for JSON's `{"predicate": "name"}`, as the calling mod's.
- `static Reload() -> int` — Reads quests/*.json of every loaded mod again and keeps what code defined.
- `static Reset(string quest, QuestHolder holder) -> QuestResult` — Forgets a holder's record of a quest (as if never started).
- `static SetStep(string quest, QuestHolder holder, string step) -> QuestResult` — Puts a holder at a step: active there with the step's counters at 0 (an admin's tool: no rewards, no hooks of...
- `static Signal(string name, QuestHolder? holder = null, int amount = 1) -> void` — Adds to every open custom objective with this signal: the holder's quests (and party's, and world quests); with no...
- `static SpawnedBy(string quest, string step, QuestHolder holder) -> IReadOnlyList<EntityId>` — The creatures a step's `spawn` holds in the world for a holder now.
- `static SpawnGaveUp(string quest, string step, QuestHolder holder) -> bool` — A step's `spawn` used up its retries: the game kept removing them (kiln.log has the error).
- `static Start(string quest, QuestHolder holder, bool force = false) -> QuestResult` — Starts a quest for a holder (a party quest also for players near them who can start it).
- `static Status { get; } -> QuestEngineStatus` — What the engine holds and has done.
- `static StatusOf(string quest, QuestHolder holder) -> QuestStatus` — A holder's status in a quest.
- `static TrackedBy(QuestHolder holder) -> string?` — The tracked quest an old save holds.
- `static WaypointCounters { get; } -> (ulong Requests, ulong Written)` — Waypoint requests and writes of kiln.questmark so far.

## QuestScope — Who owns a quest's progress.
enum: Player, Party, World

## QuestSource — Who gives a quest (the game's QuestSourceType: an NPC portrait or a biome).
enum: None, Flame, Blacksmith, Alchemist, Huntress, Farmer, Carpenter, CryptKeeper, Bard, ChineseNewYearTrader, Barber, Fisher, AncientResearcher, Grassland, Deepforest, Steppes, Desert, ColdHeights, Wetlands, AncientLands

## QuestSpawn — Creatures a step brings into the world.
- `Count { get; set; } -> int` — How many to spawn (default 1).
- `Level { get; set; } -> int` — The game's level to spawn at (0: the template's).
- `Place { get; set; } -> QuestPlace?` — Default the step's `QuestStep.Site`; without one, near the player at 30..60 m.
- `Retries { get; set; } -> int` — How many times Kiln spawns them again when the game removes them before they die (default 5).
- `Spread { get; set; } -> double` — Metres between them.
- `Tag { get; set; } -> string?` — The Kiln.Spawn tag: a kill objective can name it.
- `Template { get; init; } -> string` — The template name of the creature to spawn.

## QuestStartedEvent — A quest is about to start for a holder.

## QuestStateChangedEvent — A holder's standing in a quest changed: status or step.
- `Holder { get; } -> QuestHolder` — Whose standing changed.
- `OldStatus { get; } -> QuestStatus` — The status before the change.
- `Quest { get; } -> QuestDefinition` — The quest that changed.
- `Status { get; } -> QuestStatus` — The status after the change.
- `StepId { get; } -> string?` — The current step; null when not at a step (done, failed, reset).
- `StepIndex { get; } -> int` — The 0-based index of the current step in `QuestDefinition.Steps`.

## QuestStatus — Where a quest stands for one holder.
enum: Locked, Available, Active, Done, Failed

## QuestStatusChangedEvent — A player's standing in a quest changed: its status or its current step.
- `NewStatus { get; } -> QuestStatus` — The status after the change.
- `NewStep { get; } -> int` — The 0-based step after the change; -1 when the quest has not started.
- `OldStatus { get; } -> QuestStatus` — The status before the change.
- `OldStep { get; } -> int` — The 0-based step before the change; -1 when the quest had not started.
- `Player { get; } -> Player?` — The player; null for a world quest, or when they left.
- `PlayerEntity { get; } -> EntityId` — The player (None for a Kiln world quest).
- `Quest { get; } -> QuestEntry` — The quest as it stands after the change.

## QuestStep — One step of a quest.
- `Id { get; init; } -> string` — The step's id.
- `Marker { get; set; } -> QuestMarker?` — The map marker and waypoint of the step.
- `NoMarker { get; set; } -> bool` — This step shows no marker, even though it has a place (JSON `"marker": false`).
- `Objectives { get; set; } -> List<QuestObjective>` — What to do in this step.
- `OnDone { get; set; } -> List<QuestAction>` — Actions that run when the step is done.
- `OnEnter { get; set; } -> List<QuestAction>` — Actions that run when the step becomes the current one.
- `RecommendedLevel { get; set; } -> int` — The game's journal: the recommended level shown with the step.
- `Site { get; set; } -> QuestPlace?` — Where the step happens, found at run time on real ground outside every base, once per world.
- `Spawns { get; set; } -> List<QuestSpawn>` — Creatures the step brings into the world.
- `Text { get; set; } -> UiText` — The step's text: the paragraph in the journal.
- `Title { get; set; } -> UiText?` — The game's journal: the step's short name (default its text).
- `Voice { get; set; } -> string?` — The game's journal: the step's voice-over line (a name in the mod's cooked audio, or a GUID).

## QuestStepEvent — A step is about to finish.
- `Next { get; } -> QuestStep?` — The step that follows; null when this is the last.
- `Step { get; } -> QuestStep` — The step that is about to finish.
- `StepId { get; } -> string` — The finishing step's id.

## QuestType — The game's QuestType.
enum: Auto, WorldQuest, PlayerQuest

## RosterUnlockChangedEvent `0.2.4` — A roster entry's unlock state changed between two snapshots of one world (a knowledge version change alone, and a world's first snapshot, are not one).
- `After { get; } -> bool` — Unlocked now.
- `Before { get; } -> bool` — Unlocked in the previous snapshot.
- `KnowledgeVersion { get; } -> ushort` — The engine's knowledge version of the new snapshot.
- `NpcId { get; } -> uint` — The entry's NpcId.
- `SnapshotRevision { get; } -> ulong` — The new snapshot's revision.
- `World { get; } -> CapacityWorldToken` — The world whose roster changed.

## RosterWorldResult `0.2.4` — Which world's roster a later read names: the answer of `NativeQuests.GetServerRosterWorld` and `NativeQuests.GetClientRosterWorld`.
- `RosterWorldResult(bool Ok, string? Reason, CapacityWorldToken? World)`
- `Ok { get; init; } -> bool` — True when the world has a complete snapshot: `World` names it.
- `Reason { get; init; } -> string?` — Null when `Ok`; `NoWorld` (no such world in this process now) or `NotReady` (the world has no complete snapshot yet...
- `World { get; init; } -> CapacityWorldToken?` — The world's token while it lives; null when not `Ok`.

## ShippedCaveMask `1.0.0` — A 2D cave / overhang mask over a world rectangle at a chosen resolution (`WorldFinds.ReadCaveMask`), row-major from the north-west.
- `ShippedCaveMask(WorldBox Area, int Columns, int Rows, double CellMetres, byte[] CaveFlags, float[] RoofY)`
- `Area { get; init; } -> WorldBox` — World rectangle sampled.
- `CaveFlags { get; init; } -> byte[]` — One byte per cell: 1 when the column contains an open-air cavity underneath a solid terrain roof meeting the...
- `CellMetres { get; init; } -> double` — Voxel LOD cell size used to build this mask (0.5, 1, 2, 4, 8, 16, or 32 m).
- `Columns { get; init; } -> int` — Cells west to east.
- `HasCave(int column, int row) -> bool` — True when cell (`column`, `row`) has a shipped cave or terrain overhang.
- `RoofY { get; init; } -> float[]` — Lowest cave roof elevation (metres) for each cave cell, or `Single.NaN` where no cave was found.
- `Rows { get; init; } -> int` — Cells north to south.

## ShippedWaterHit `1.0.0` — One vertical water layer in the shipped world at a horizontal position (`WorldFinds.WaterAt`, `WorldFinds.WaterColumnsAt`).
- `ShippedWaterHit()`
- `ShippedWaterHit(double BottomY, double SurfaceY, double Depth)`
- `BottomY { get; init; } -> double` — Bottom elevation of the water layer, in metres.
- `ContainsY(double y) -> bool` — True when `y` lies within this water layer (inclusive).
- `Depth { get; init; } -> double` — Thickness of the water layer (`SurfaceY - BottomY`), in metres.
- `SurfaceY { get; init; } -> double` — Water surface elevation, in metres.

## ShippedWaterMask `1.0.0` — A 2D water mask over a world rectangle at a chosen resolution (`WorldFinds.ReadWaterMask`), row-major from the north-west (matching `MapTerrain.ReadHeights`).
- `ShippedWaterMask(WorldBox Area, int Columns, int Rows, float[] SurfaceY)`
- `Area { get; init; } -> WorldBox` — World rectangle sampled.
- `Columns { get; init; } -> int` — Cells west to east.
- `HasWater(int column, int row) -> bool` — True when cell (`column`, `row`) has shipped water.
- `Rows { get; init; } -> int` — Cells north to south.
- `SurfaceY { get; init; } -> float[]` — Highest shipped water surface height (metres) at each cell centre, or `Single.NaN` where the shipped world has no water.

## ShrineFoundEvent — A character found a Flame Shrine or Flame Sanctum (the game's record of it; exploration XP is paid with it).
- `Shrine { get; } -> FlameShrine` — The shrine or sanctum that was found.

## ShrineKind — What kind of flame structure a `FlameShrine` is.
enum: Shrine, Sanctum

## ShroudPatch `1.0.0` — One Shroud Root's patch in the running world.
- `Cleared { get; } -> bool` — True while this patch is clear after applying mods' choices.
- `GameCleared { get; } -> bool` — Whether the game itself currently clears this patch in this world.
- `ModId { get; } -> string?` — The mod whose choice applies, or null when the game decides.
- `MyChoice { get; } -> bool?` — The caller's own choice, even if another wins.
- `Root { get; } -> ShroudRoot` — The root whose destruction clears this patch.

## ShroudPatchChangedEvent `1.0.0` — A root's patch cleared or returned in this world, or the game changed its own state under a hold.
- `After { get; } -> ShroudPatch` — The new state, with the deciding mod if any.
- `Before { get; } -> ShroudPatch` — The previous state of this patch.

## ShroudPatches `1.0.0` — Read and hold the Shroud patches of `WorldProgress.ShroudRoots` by root id.
- `static Read(string rootId) -> ShroudPatch?` — Read a root's patch by `ShroudRoot.Id`.
- `static Set(string rootId, bool? cleared) -> bool` — Keep a root's patch clear (true), bring back its Shroud (false), or withdraw this mod's choice (null).

## ShroudRoot — A Shroud Root.
- `ShroudRoot(string Id, string Region, bool ElixirWell, int SkillPoints, WorldPosition? Position, ProgressFact Destruction)`
- `DestroyedBy(Player player) -> bool?` — Whether this character destroyed it (tick thread; null when it cannot be read).
- `Destruction { get; init; } -> ProgressFact` — The fact that a character destroyed it.
- `ElixirWell { get; init; } -> bool` — This root is the one at an Elixir Well (the well counts as cleared when it is destroyed).
- `Id { get; init; } -> string` — Lower-case, from the game's achievement name (`desert_well_09`).
- `Position { get; init; } -> WorldPosition?` — Where it is; null until the bosses and roots are read (see `WorldProgress.BossesReady`).
- `Region { get; init; } -> string` — The region, from the game's achievement name.
- `SkillPoints { get; init; } -> int` — The skill points destroying it gives.

## ShroudRootDestroyedEvent — A character destroyed a Shroud Root (an Elixir Well's when `ShroudRoot.ElixirWell`).
- `Root { get; } -> ShroudRoot` — The root that was destroyed.

## Spire — An Ancient Spire: its fast-travel point, the knowledge the game sets when it is unlocked, the per-character "top reached" knowledge and the beacon on top.
- `Spire(string Id, string Template, uint NameTag, WorldPosition Position, ProgressFact Unlock, ProgressFact? TopReached, ProgressFact? Beacon)`
- `Beacon { get; init; } -> ProgressFact?` — The fact that the beacon on top is lit; null when the game keeps none for this spire.
- `BeaconLit { get; } -> bool?` — The beacon on top is lit in this world.
- `DisplayName { get; } -> string` `0.2.32` — The name players see, never null or empty (since 0.2.0-dev.31.35): the game's text of `Spire.NameTag` (in the game's...
- `DisplayNameIn(string? language) -> string` `0.2.32` — The name in `language` ("de-de"; null or "" for the game's text language), as `Spire.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `Spire.DisplayName` comes from.
- `Id { get; init; } -> string` — Lower-case, from the fast-travel marker's template name (`grassland`, `capital`, ...).
- `NameTag { get; init; } -> uint` — Loca tag of the map marker's name (the catalog's displayName).
- `Position { get; init; } -> WorldPosition` — Where the spire's fast-travel point is.
- `Template { get; init; } -> string` — The fast-travel marker's template name.
- `TopReached { get; init; } -> ProgressFact?` — The fact that a character reached the top; null when the game keeps none for this spire.
- `TopReachedBy(Player player) -> bool?` — The character reached the top (its own knowledge; the game's spire achievement reads it).
- `Unlock { get; init; } -> ProgressFact` — The fact that the spire's fast travel is unlocked.
- `Unlocked { get; } -> bool?` — The spire's fast travel is unlocked in this world (tick thread; null when unreadable).
- `UnlockedFor(Player player) -> bool?` — Unlocked as this character sees it (the world's value, or its own twin in personal progression).

## SpireUnlockedEvent — An Ancient Spire's knowledge was set: the world's unlock (`WorldProgressEvent.IsWorld`), a character's twin of it (personal progression), or a character's "top...
- `Spire { get; } -> Spire` — The spire.
- `TopReached { get; } -> bool` — The character's own "top reached" knowledge, not the unlock.

## Survivor — A survivor (an NPC of the game's roster with a rescue requirement).
- `Survivor(string Id, uint NameTag, ProgressFact Rescue)`
- `DisplayName { get; } -> string` `0.2.32` — The name players see, never null or empty (since 0.2.0-dev.31.35): the game's text of `Survivor.NameTag` (in the...
- `DisplayNameIn(string? language) -> string` `0.2.32` — The name in `language` ("de-de"; null or "" for the game's text language), as `Survivor.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `Survivor.DisplayName` comes from.
- `Id { get; init; } -> string` — The NPC's debug name.
- `NameTag { get; init; } -> uint` — Loca tag of the NPC's name.
- `Rescue { get; init; } -> ProgressFact` — The fact that the survivor is rescued.
- `Rescued { get; } -> bool?` — Whether the survivor is rescued in this world (tick thread; null when it cannot be read).
- `RescuedFor(Player player) -> bool?` — Whether the survivor is rescued as this character sees it (the world's value, or its own twin in personal...

## SurvivorAssignmentChangedEvent `0.2.17` — A survivor's bed changed: by `Survivors.AssignBed`/`Survivors.UnassignBed` (`SurvivorEvent.ByKiln`), or by the game (a player's summon tool, a destroyed bed, the...
- `NewBed { get; } -> EntityId` — The bed after; None when it has none now.
- `OldBed { get; } -> EntityId` — The bed before; None when it had none.

## SurvivorAssignmentOptions `0.2.17` — How a bed assignment is authorized.
- `SurvivorAssignmentOptions(EntityId Actor, SurvivorAuthorization Authorization = SurvivorAuthorization.PlayerPermissions)`
- `Actor { get; init; } -> EntityId` — The player acting (PlayerPermissions); `EntityId.None` with TrustedServer.
- `Authorization { get; init; } -> SurvivorAuthorization` — PlayerPermissions (the default) or TrustedServer.
- `static Trusted { get; } -> SurvivorAssignmentOptions` — TrustedServer with no actor: for server code that is its own authority.

## SurvivorAuthorization `0.2.17` — Who answers for a bed assignment (`SurvivorAssignmentOptions`).
enum: PlayerPermissions, TrustedServer

## SurvivorCompletion `0.2.17` — How a survivor request ended.
enum: Done, NoChange, Refused, TimedOut, Partial, WorldEnded, Indeterminate

## SurvivorEffects `0.2.17` — What a survivor request really wrote (`SurvivorResult.Effects`).
enum: None, KnowledgeWritten, RegistryConfirmed, ToolGiven, EntityCreated, HomeMoved, BedChanged

## SurvivorEvent `0.2.17` — The base of the survivor events: the survivor, its state before and after, the request (0: the game).
- `After { get; } -> SurvivorInfo` — Its state after the change.
- `Before { get; } -> SurvivorInfo` — Its state before the change.
- `ByKiln { get; } -> bool` — True when a Kiln request made the change.
- `Request { get; } -> ulong` — The kiln.survivors request that made it; 0 when the game made it (a player, the game's upkeep).
- `Step { get; } -> ulong` — The server-world step.
- `Survivor { get; } -> SurvivorId` — The survivor.

## SurvivorId `0.2.17` — A survivor: the game's roster id of an NPC (its NpcId, FNV-1a-32 of the NPC template's GUID; the same value as `Villager.NpcId`).
- `SurvivorId()`
- `SurvivorId(uint Value)`
- `Value { get; init; } -> uint` — The NpcId.

## SurvivorInfo `0.2.17` — A roster survivor as the world has it now.
- `SurvivorInfo(SurvivorId Id, string DebugName, bool Unlocked, ItemId SummonTool, EntityId Entity, EntityId Bed, Guid? BaseId, WorldPosition? Home)`
- `BaseId { get; init; } -> Guid?` — The base whose build zone holds its home; null when none.
- `Bed { get; init; } -> EntityId` — Its bed (the NPC's side of the relation); None when it has none or is not in the world.
- `DebugName { get; init; } -> string` — The roster's debug name (the NPC template's name), e.g. "NPC_Workshop_Blacksmith_Assistant_01".
- `DisplayName { get; } -> string` `0.2.32` — A name for players, never null or empty (since 0.2.0-dev.31.35): made from `SurvivorInfo.DebugName`...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `SurvivorInfo.DisplayName` comes from: always `DisplayNameSource.Derived` (the roster read behind this type...
- `Entity { get; init; } -> EntityId` — The live NPC; `EntityId.None` when it is not in the world.
- `Home { get; init; } -> WorldPosition?` — The point it lives around (set by Summon and by the game's summon tool); null when not in the world.
- `Id { get; init; } -> SurvivorId` — Its NpcId.
- `SummonTool { get; init; } -> ItemId` — The item that summons it; `ItemId` 0 when it has none.
- `Unlocked { get; init; } -> bool` — Recruited for the world (the game's NPC registry).

## SurvivorRecruitedEvent `0.2.17` — A survivor was recruited for the world by `Survivors.RecruitWorld` or `Survivors.Summon` (the NPC registry confirmed the unlock).

## SurvivorRecruitOptions `0.2.17` — Options of `Survivors.RecruitWorld`.
- `SurvivorRecruitOptions(Player? GiveToolTo = null)`
- `GiveToolTo { get; init; } -> Player?` — A player in game who gets one summon tool after the unlock; null for none.

## SurvivorResult `0.2.17` — The end of a survivor request.
- `SurvivorResult(bool Ok, string? Reason, SurvivorInfo Before, SurvivorInfo After, bool AfterKnown, SurvivorEffects Effects, SurvivorCompletion Completion, EntityId DisplacedNpc, int Steps)`
- `After { get; init; } -> SurvivorInfo` — A readback at the end (`AfterKnown`), else the last confirmed state.
- `AfterKnown { get; init; } -> bool` — After is a readback.
- `Before { get; init; } -> SurvivorInfo` — The survivor when the request was taken.
- `Completion { get; init; } -> SurvivorCompletion` — How it ended.
- `DisplacedNpc { get; init; } -> EntityId` — AssignBed: the NPC that lost the bed; None when none.
- `Effects { get; init; } -> SurvivorEffects` — What was really written.
- `Ok { get; init; } -> bool` — Done or NoChange.
- `Reason { get; init; } -> string?` — "Code: words" when not Ok (codes in docs/kiln/services/survivors.md).
- `Steps { get; init; } -> int` — World updates from acceptance to the end.

## Survivors `0.2.17` — The game's roster survivors: read, recruit, summon, beds.
- `static AssignBed(SurvivorId id, EntityId bed, SurvivorAssignmentOptions options) -> Task<SurvivorResult>` — Assigns a bed to a survivor: both ends of the game's relation are written in one step (saved and sent to players...
- `static AssignBedIfFree(SurvivorId id, EntityId bed, SurvivorAssignmentOptions options) -> Task<SurvivorResult>` `0.2.32` — As `Survivors.AssignBed`, but it never displaces: a bed another survivor holds (on either end of the relation) is...
- `const AssignCapability = "survivors.assign" -> string` — The capability of `Survivors.AssignBed` and `Survivors.UnassignBed`.
- `static BaseAt(WorldPosition position) -> Guid?` — The base whose build zone holds `position` (the id `Survivors.Summon` takes); null when no loaded base zone holds it.
- `static BedOccupant(EntityId bed) -> SurvivorId?` — The survivor a bed is assigned to (the bed's side of the relation); null when it is free.
- `static Find(SurvivorId id) -> SurvivorInfo?` — The survivor with this id, live; null when no roster entry has it.
- `static FindBedAt(WorldPosition position, double radius = 0.5) -> EntityId?` `0.2.30` — The bed standing at `position`: of the entities whose origin is at most `radius` metres from it, nearest first, the...
- `static List() -> IReadOnlyList<SurvivorInfo>` — Every roster entry with its live state, in roster order.
- `const MaxBedSearch = 16 -> double` `0.2.30` — How far `Survivors.FindBedAt` looks at most, in metres.
- `static Of(EntityId npc) -> SurvivorInfo?` — The survivor a live NPC entity is; null when it is none (not a roster NPC, or no such entity).
- `const ReadCapability = "survivors.read" -> string` — The capability of the reads.
- `const RecruitCapability = "survivors.recruit" -> string` — The capability of `Survivors.RecruitWorld`.
- `static RecruitWorld(SurvivorId id, SurvivorRecruitOptions? options = null) -> Task<SurvivorResult>` — Recruits a survivor for the world, as its rescue does: its unlock is written, the game's NPC registry must confirm...
- `static Summon(SurvivorId id, Guid baseId, WorldPosition position, float yawDegrees = 0) -> Task<SurvivorResult>` — Brings a survivor to a point in a base: a survivor already in the world is moved there and that becomes its home...
- `const SummonCapability = "survivors.summon" -> string` — The capability of `Survivors.Summon`.
- `const SummoningCapability = "survivors.summoning" -> string` `0.2.63` — The game's server-side Summoning Staff decisions.
- `static UnassignBed(SurvivorId id, SurvivorAssignmentOptions options) -> Task<SurvivorResult>` — Takes a survivor's bed away: both ends are cleared (and any stale bed that still names it).

## SurvivorSummonAcceptedEvent `0.2.63` — The server accepted a player's placement or move.
- `Involves(EntityId entity) -> bool` — True when `entity` is `SurvivorSummonAcceptedEvent.Player`.
- `Player { get; } -> EntityId` — The player who used the staff.
- `Position { get; } -> WorldPosition` — The requested placement point in metres.
- `Survivor { get; } -> SurvivorId` — The survivor the server accepted.

## SurvivorSummonedEvent `0.2.17` — A survivor was brought into a base (`Survivors.Summon`).

## SurvivorSummoningEvent `0.2.63` — A player's Summoning Staff is about to place, move or assign a roster survivor.
- `Bed { get; } -> EntityId` — The target bed, or `EntityId.None` when placing or moving.
- `Involves(EntityId entity) -> bool` — True when `entity` is `SurvivorSummoningEvent.Player` or the target `SurvivorSummoningEvent.Bed`.
- `Player { get; } -> EntityId` — The player using the tool on the server.
- `Position { get; } -> WorldPosition?` — The placement point in metres, or null when assigning a bed.
- `Survivor { get; } -> SurvivorId` — The roster id, including modded survivors.

## SurvivorToolGivenEvent `0.2.17` — A survivor's summon tool went into a player's inventory (`Survivors.RecruitWorld`).

## TerrainRoofHit `1.0.0` — Result of a terrain-roof check at a point in the shipped world (`WorldFinds.RoofAt`).
- `TerrainRoofHit()`
- `TerrainRoofHit(bool UnderRoof, bool InSolid, double? FloorY, double? RoofY, double? Headroom)`
- `FloorY { get; init; } -> double?` — Elevation of the highest solid terrain cell at or below the point, in metres (null when open to world bottom).
- `Headroom { get; init; } -> double?` — Clear air distance between `TerrainRoofHit.FloorY` (or the point if no floor found) and `TerrainRoofHit.RoofY`, in...
- `InSolid { get; init; } -> bool` — True when the point itself lies inside solid shipped terrain.
- `RoofY { get; init; } -> double?` — Elevation of the lowest solid terrain ceiling above the point, in metres (null when open to the sky).
- `UnderRoof { get; init; } -> bool` — True when the point is in open air with solid shipped terrain directly above it (within search range).

## WithheldExperienceKind `0.2.45` — What kind of XP the experience guard kept from a player (`ExperienceWithheldEvent.Kind`).
enum: Knowledge, QuestReward

## WorldBox `1.0.0` — An axis-aligned horizontal (or 3D) box in world coordinates, in metres.
- `WorldBox()`
- `WorldBox(double MinX, double MinZ, double MaxX, double MaxZ, double? MinY = null, double? MaxY = null)`
- `static Around(WorldPosition center, double radius, double? halfHeight = null) -> WorldBox` — Creates a square box centred on `center` extending `radius` metres in X and Z (and optionally `halfHeight` metres...
- `Contains(WorldPosition position) -> bool` — True when `position` lies inside this box (inclusive).
- `Contains(double x, double y, double z) -> bool` — True when (`x`, `y`, `z`) lies inside this box (inclusive).
- `Deconstruct(out double MinX, out double MinZ, out double MaxX, out double MaxZ, out double? MinY, out double? MaxY) -> void`
- `Depth { get; } -> double` — Horizontal depth along Z, in metres.
- `Equals(WorldBox other) -> bool`
- `IsValid { get; } -> bool` — True when all coordinates are finite and min bounds do not exceed max bounds.
- `MaxX { get; init; } -> double` — East bound (metres east).
- `MaxY { get; init; } -> double?` — Optional upper height bound (metres); null means any height.
- `MaxZ { get; init; } -> double` — North bound (metres north).
- `MinX { get; init; } -> double` — West bound (metres east).
- `MinY { get; init; } -> double?` — Optional lower height bound (metres); null means any height.
- `MinZ { get; init; } -> double` — South bound (metres north).
- `static operator !=(WorldBox left, WorldBox right) -> bool`
- `static operator ==(WorldBox left, WorldBox right) -> bool`
- `static WholeWorld { get; } -> WorldBox` — The whole shipped world (0 to 10,240 m in X and Z, any height).
- `Width { get; } -> double` — Horizontal width along X, in metres.

## WorldDifficulty — The world's difficulty: the server's preset and the game settings in effect (kiln.settings).
- `WorldDifficulty(string? Preset, IReadOnlyDictionary<string, object> Settings)`
- `IsCustom { get; } -> bool` — True when `WorldDifficulty.Preset` is Custom: the settings were changed by hand.
- `Number(string name) -> double?` — A setting as a number (factors, durations in ns, option values); null when absent or not numeric.
- `Preset { get; init; } -> string?` — Default, Relaxed, Hard, Survival or Custom (the game's GameSettingsPreset); null when unknown.
- `Settings { get; init; } -> IReadOnlyDictionary<string, object>` — Every game setting's current value by name, as `enshrouded_server.json` spells it.

## WorldFind `1.0.0` — One placed thing found in the shipped world (`WorldFinds.InBox`, `WorldFinds.Near`).
- `WorldFind(WorldPosition Position, string Template, Guid TemplateGuid, uint NameTag, uint LootId, EntityId Entity, bool? Opened, bool? Looted, bool? Toggled)`
- `DisplayName { get; } -> string` — Readable display name, never null or empty: localized game text of `WorldFind.NameTag` when available, otherwise a...
- `DisplayNameIn(string? language) -> string` — The display name in `language` (e.g. `"de-de"`; null or empty for the current language), never null or empty.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `WorldFind.DisplayName` comes from.
- `Entity { get; init; } -> EntityId` — The live entity while its area is loaded on the server; `EntityId.None` otherwise.
- `Loaded { get; } -> bool` — True when a live entity exists for this placement (area loaded on the server), so state fields can be read.
- `Looted { get; init; } -> bool?` — For chests and pearl clams: opened and emptied.
- `LootId { get; init; } -> uint` — The placement's scene loot container id, or 0 when it has none (for example pearl clams).
- `NameTag { get; init; } -> uint` — LocaTag hash from the template's lore, loca, map marker, or boss bar component; 0 when none.
- `Opened { get; init; } -> bool?` — For chests and pearl clams: whether loot was generated.
- `Position { get; init; } -> WorldPosition` — Where the thing is placed in the shipped world.
- `Template { get; init; } -> string` — The placement's template name.
- `TemplateGuid { get; init; } -> Guid` — The placement's template GUID.
- `Toggled { get; init; } -> bool?` — For toggleable objects (such as secret doors): current toggle state.

## WorldFindKind `1.0.0` — Selects which placed things `WorldFinds.InBox` and `WorldFinds.Near` return: a ready-made preset (`WorldFindKind.Chests`, `WorldFindKind.PearlClams`...
- `static All(params WorldFindKind[] kinds) -> WorldFindKind` — Matches only placements accepted by every one of `kinds`.
- `static Any(params WorldFindKind[] kinds) -> WorldFindKind` — Matches any placement accepted by at least one of `kinds`.
- `static ByComponent(string componentName) -> WorldFindKind` — Every placed entity whose template carries the named ECS component (case-insensitive; accepts either short names...
- `static ByTemplate(Guid templateGuid) -> WorldFindKind` — Every placed entity of the template with `templateGuid`.
- `static ByTemplate(string nameOrPattern) -> WorldFindKind` — Every placed entity whose template name matches `nameOrPattern` (case-insensitive; supports `*` and `?` wildcards...
- `static Chests { get; } -> WorldFindKind` — Loot chests placed in the world (same 3,364 chests as `WorldProgress.Chests`: loot container with inventory and a...
- `DisplayName { get; } -> string` — A short readable description of what this kind selects.
- `static FishingSpots { get; } -> WorldFindKind` — Placed fishing spots (templates carrying the `FishingSpot` component; 38 in the shipped world).
- `static LoreNotes { get; } -> WorldFindKind` — Placed lore notes and readable monuments (templates carrying `LoreReading`; 589 in the shipped world).
- `static PearlClams { get; } -> WorldFindKind` — Pearl clams placed in the world (template `LootChest_Random_shell`; 99 in the shipped world).
- `static SecretDoors { get; } -> WorldFindKind` — Interactive secret doors, shelves and hatches (templates carrying `InteractionToggle` and `ServerToggleState` with...

## WorldFinds `1.0.0` — Unified lookups over the shipped world: placed things (chests, pearl clams, fishing spots, lore notes, secret doors, or any game template / component), shipped water...
- `static InBox(WorldBox box, WorldFindKind kind, bool includeState = true) -> IReadOnlyList<WorldFind>` — Every placed thing matching `kind` inside `box`.
- `static InWater(WorldPosition at) -> bool` — True when `at` is inside water in the shipped world (without loading the area).
- `const MaxMaskCells = 16777216 -> int` — Maximum number of cells returned by one mask read (`WorldFinds.ReadWaterMask`, `WorldFinds.ReadCaveMask`).
- `static Near(WorldPosition at, double radius, WorldFindKind kind, bool includeState = true) -> IReadOnlyList<WorldFind>` — Every placed thing matching `kind` within `radius` metres (horizontally) of `at`, ordered nearest first.
- `static Pending(WorldBox box) -> bool` — True while a lookup of `box` would still miss placements: the index has not read one of its chunks yet (it reads...
- `static ReadCaveMask(WorldBox area, int columns, int rows, double minHeadroom = 2.5, double minRoofThickness = 2) -> ShippedCaveMask?` — Reads a 2D cave / terrain-overhang mask over `area` at `columns` x `rows` resolution (row by row from the north-west).
- `static ReadWaterMask(WorldBox area, int columns, int rows) -> ShippedWaterMask?` — Reads a 2D shipped water mask over `area` at `columns` x `rows` resolution (row by row from the north-west, cell...
- `static Ready { get; } -> bool` — True once every chunk of the shipped world is indexed.
- `static RefreshState(WorldFind find) -> WorldFind` — Reads current server-side live state (`WorldFind.Entity`, `WorldFind.Opened`, `WorldFind.Looted`...
- `static RoofAt(WorldPosition at, double minHeadroom = 2, double maxSearchHeight = 256) -> TerrainRoofHit?` — Checks whether `at` is in open air underneath a roof of terrain in the shipped world (without loading the area; uses...
- `static State { get; } -> WorldIndexState` — The state of the index of placed things.
- `static TerrainAvailable { get; } -> bool` — True when shipped baked terrain data (`VoxelWorldResource` Solid) can be read on this machine (server or client).
- `static TerrainUnavailableReason { get; } -> string` — Why `WorldFinds.TerrainAvailable` is false, in plain words; empty when available.
- `static UnderTerrainRoof(WorldPosition at) -> bool` — True when `at` is in open air under a roof of solid terrain in the shipped world (without loading the area).
- `static WaterAt(WorldPosition at) -> ShippedWaterHit?` — Checks whether `at` lies inside shipped water (without loading the area).
- `static WaterAvailable { get; } -> bool` — True when shipped water data (`WaterWorldResource` and `WaterChunkResource`) can be read on this machine (server or...
- `static WaterColumnsAt(double x, double z) -> IReadOnlyList<ShippedWaterHit>` — Every vertical water layer at horizontal position (`x`, `z`) in the shipped world (0 to 6 layers, lowest first)...
- `static WaterUnavailableReason { get; } -> string` — Why `WorldFinds.WaterAvailable` is false, in plain words; empty when available.
- `static WhenReady(TimeSpan? timeout = null) -> Task<bool>` — Waits off the tick thread until every chunk is indexed (or the index failed).

## WorldIndexState — How far the index of the game's data is.
enum: NotStarted, Building, Ready, Failed

## WorldProgress — What the game stores about this world's progress.
- `static Available { get; } -> bool` — The knowledge service is loaded (most facts are knowledge).
- `static Boss(string id) -> Boss?` — A boss by id (`enemy_boss_fog_dragon`), or the first of a template's placements by template name; null when there is...
- `static Bosses { get; } -> IReadOnlyList<Boss>` — Every boss placed in the world (empty until `WorldProgress.BossesReady`).
- `static BossesNear(WorldPosition at, double radius) -> IReadOnlyList<Boss>` — The bosses within `radius` metres of a point, nearest first.
- `static BossesReady { get; } -> bool` — True once the bosses are listed and every chest is in memory (some seconds after the first call).
- `static Chest(WorldPosition at, double radius = 3) -> ChestStatus?` — The loot chest placed nearest to `at` within `radius` metres (horizontally), with its state when its entity is loaded.
- `static Chest(uint lootId, WorldPosition near) -> ChestStatus?` — A chest by its loot container id, searched around `near` (its chunk and the ones next to it).
- `static ChestOf(EntityId entity) -> ChestStatus?` — The chest state of a loaded entity (a chest's live entity, e.g. from `World.Find`); null when it is not a chest.
- `static Chests(WorldPosition at, double radius) -> IReadOnlyList<ChestStatus>` — Every loot chest placed within `radius` metres of a point, nearest first.
- `static Difficulty { get; } -> WorldDifficulty?` — The server's preset and the game settings in effect (tick thread).
- `static ElixirWells { get; } -> IReadOnlyList<ShroudRoot>` — The roots at Elixir Wells.
- `static Flame { get; } -> FlameStatus?` — The world's flame (tick thread).
- `static FlameLevel { get; } -> int?` — The Mother Flame's level (tick thread); null when unknown.
- `static For(EntityId player) -> CharacterProgress` — One character's progress, as `WorldProgress.For`.
- `static For(Player player) -> CharacterProgress` — One character's progress (a player in game).
- `static LimitsAt(int level) -> FlameLimits?` — What the game derives from a flame level: how many Flame Altars and water sources the world may have, the Shroud...
- `static Obelisk(string id) -> Obelisk?` — An Ancient Obelisk by id; null when there is none.
- `static Obelisks { get; } -> IReadOnlyList<Obelisk>` — Every Ancient Obelisk (empty until `WorldProgress.PlacesReady`).
- `static PlacesReady { get; } -> bool` — True once the spires, shrines, roots and obelisks are listed.
- `static SetFlameLevel(int level) -> Task<FlameChange>` — Sets the Mother Flame's level, as the game's own admin command does (the `Level` attribute of the world's progress...
- `static Shrine(string id) -> FlameShrine?` — A Flame Shrine or Sanctum by id (`grassland_flameshrine_01`) or by its marker template name; null when there is none.
- `static Shrines { get; } -> IReadOnlyList<FlameShrine>` — Every Flame Shrine and Flame Sanctum the game's achievements count, by region.
- `static ShroudRoot(string id) -> ShroudRoot?` — A Shroud Root by id; null when there is none.
- `static ShroudRoots { get; } -> IReadOnlyList<ShroudRoot>` — Every Shroud Root the game's achievements count (with positions once `WorldProgress.BossesReady`).
- `static Spire(string id) -> Spire?` — A spire by id (`grassland`) or by its marker template name; null when there is none.
- `static Spires { get; } -> IReadOnlyList<Spire>` — Every Ancient Spire (empty until `WorldProgress.PlacesReady`).
- `static Status { get; } -> WorldProgressStatus` — What world progress can read on this server and how far its index of the game's data is.
- `static Survivors { get; } -> IReadOnlyList<Survivor>` — The survivors (NPCs of the game's roster with a rescue requirement) and whether they are rescued (tick thread).
- `static WhenReady(bool bosses = false, TimeSpan? timeout = null) -> Task<bool>` — Waits off the tick thread until the lists are ready (or failed).

## WorldProgressEvent — Base of the progress events whose fact is knowledge: the world's or one character's.
- `IsWorld { get; } -> bool` — True when the world's knowledge changed (`WorldProgressEvent.Target` is None).
- `Player { get; } -> Player?` — The player whose knowledge changed; null for the world, or when they left in the meantime.
- `Step { get; } -> ulong` — The server-world step of the change.
- `Target { get; } -> EntityId` — None: the world's knowledge changed; else the player whose knowledge changed.

## WorldProgressStatus — What world progress can read on this server, and how far its index of the game's data is.
- `WorldProgressStatus(bool Knowledge, bool World, bool Settings, bool Assets, WorldIndexState Places, WorldIndexState Bosses, int Spires, int Shrines, int Roots, int Obelisks, int BossCount, int TrackedBosses, double PlacesSeconds, double BossesSeconds, IReadOnlyList<string> Problems)`
- `Assets { get; init; } -> bool` — kiln.assets is loaded.
- `BossCount { get; init; } -> int` — The number of bosses found.
- `Bosses { get; init; } -> WorldIndexState` — Bosses and root positions (every chunk of the scene and every template).
- `BossesSeconds { get; init; } -> double` — How long reading the bosses took, in seconds.
- `Knowledge { get; init; } -> bool` — kiln.knowledge is loaded.
- `Obelisks { get; init; } -> int` — The number of obelisks found.
- `Places { get; init; } -> WorldIndexState` — Spires, shrines, roots, obelisks (the query db and the scene's global chunk).
- `PlacesSeconds { get; init; } -> double` — How long reading the places took, in seconds.
- `Problems { get; init; } -> IReadOnlyList<string>` — Problems found while reading the game's data, as text lines.
- `Roots { get; init; } -> int` — The number of Shroud Roots found.
- `Settings { get; init; } -> bool` — kiln.settings is loaded.
- `Shrines { get; init; } -> int` — The number of Flame Shrines and Sanctums found.
- `Spires { get; init; } -> int` — The number of spires found.
- `TrackedBosses { get; init; } -> int` — The number of bosses whose kill the game records.
- `World { get; init; } -> bool` — kiln.world is loaded.
