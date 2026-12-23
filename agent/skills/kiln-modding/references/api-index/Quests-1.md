# Quests (Kiln.Quests): part 1 of 3

## Boss — A boss placed in the world: a creature the game gives a boss health bar, placed directly or by a spawner.
- `Boss(string Id, string Template, string? Spawner, uint NameTag, WorldPosition Position, ProgressFact? Kill)`
- `DisplayName { get; } -> string` `0.2.32` — The name players see, never null or empty (since 0.2.0-dev.31.35): the game's text of `Boss.NameTag` (in the game's...
- `DisplayNameIn(string? language) -> string` `0.2.32` — The name in `language` ("de-de"; null or "" for the game's text language), as `Boss.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `Boss.DisplayName` comes from.
- `Id { get; init; } -> string` — The boss template's name, lower-case, with `_n` when the world has several of it.
- `Kill { get; init; } -> ProgressFact?` — The fact that records its kill; null when the game keeps none (see `Boss.Tracked`).
- `Killed { get; } -> bool?` — Killed in this world (tick thread); null when the game keeps no record or it is a character fact.
- `KilledBy(Player player) -> bool?` — Whether this character killed it, for a boss whose kill is a character fact (tick thread; null when the game keeps...
- `NameTag { get; init; } -> uint` — Loca tag of the health bar's name.
- `Position { get; init; } -> WorldPosition` — Where it is placed.
- `Spawner { get; init; } -> string?` — The placed spawner's template, when a spawner places it.
- `Template { get; init; } -> string` — The boss template's name.
- `Tracked { get; } -> bool` — The game records this boss's kill.

## BossKilledEvent — A boss died: a creature the game gives a boss health bar.
- `Boss { get; } -> Boss?` — The placed boss it was (the nearest placement of its template), when known.
- `Entity { get; } -> EntityId` — The dead entity; None when only the kill record was seen.
- `Killer { get; } -> EntityId` — Who dealt the killing blow (a player or a creature), when Kiln saw it.
- `KillerPlayer { get; } -> Player?` — The killer as a player; null when the killer is not a player, is not known, or left.
- `Position { get; } -> WorldPosition?` — Where the boss died; null when only the kill record was seen.
- `Recorded { get; } -> bool` — The game's kill record (knowledge) changed for this boss with the kill.
- `Step { get; } -> ulong` — The server-world step of the event.
- `Template { get; } -> string?` — The boss's template name.

## CharacterProgress — One character's progress, read with the game's evaluator for that player (personal progression included).
- `BossesKilled { get; } -> IReadOnlyList<Boss>` — The bosses this character killed, among those whose kill the game records for a character.
- `ObelisksRead { get; } -> IReadOnlyList<Obelisk>` — The Ancient Obelisks this character read.
- `Player { get; } -> EntityId` — The player entity this progress is for.
- `Quests { get; } -> QuestLog` — The character's quests, vanilla and Kiln (`Quests.Of`).
- `RootsDestroyed { get; } -> IReadOnlyList<ShroudRoot>` — The Shroud Roots this character destroyed.
- `ShrinesFound { get; } -> IReadOnlyList<FlameShrine>` — The Flame Shrines and Sanctums this character found.
- `SpiresUnlocked { get; } -> IReadOnlyList<Spire>` — The spires unlocked as this character sees it.
- `SpireTopsReached { get; } -> IReadOnlyList<Spire>` — The spires whose top this character reached.

## ChestLootedEvent — A loaded chest was emptied after its loot was generated.
- `Chest { get; } -> ChestStatus` — The chest that was emptied.
- `NearestPlayer { get; } -> EntityId` — The player nearest to the chest at that time.

## ChestStatus — A loot chest placed in the world and its state.
- `ChestStatus(uint LootId, string Template, WorldPosition Position, EntityId Entity, bool? Opened, bool? Looted)`
- `Entity { get; init; } -> EntityId` — The chest's entity while its area is loaded; `EntityId.None` otherwise.
- `Loaded { get; } -> bool` — True when the chest's entity exists (its area is loaded), so the state can be read.
- `Looted { get; init; } -> bool?` — Opened and emptied.
- `LootId { get; init; } -> uint` — The game's loot container id of the placement (stable for a game build).
- `Opened { get; init; } -> bool?` — The chest's loot was generated (it was opened at least once).
- `Position { get; init; } -> WorldPosition` — Where the chest is placed.
- `Template { get; init; } -> string` — The chest's template name.

## ConversationOptionEvent — A player chose an option of a Kiln conversation.
- `Dialogue { get; } -> DialogueDefinition` — The conversation.
- `Holder { get; } -> QuestHolder` — The player (holder) who chose.
- `Node { get; } -> string` — The id of the node the option is in.
- `Npc { get; } -> EntityId` — The NPC being talked to.
- `Option { get; } -> int` — The option's place in the node's list.
- `RefuseMessage { get; set; } -> string?` — The line to tell the player when you cancel the event.

## ConversationResult — The answer to a conversation request.
- `ConversationResult(bool Ok, string Reason)`
- `Ok { get; init; } -> bool` — True when the request was accepted; false when it was refused.
- `Reason { get; init; } -> string` — Why it was refused; empty when `Ok`.

## ConversationView — What a holder is being shown (tick thread; for tools and tests).
- `ConversationView(long Id, string Dialogue, string Node, UiText? Speaker, UiText Text, IReadOnlyList<(int Index, UiText Text)> Options, EntityId Npc)`
- `Dialogue { get; init; } -> string` — The dialogue's full id.
- `Id { get; init; } -> long` — The conversation's id (unique for each opened conversation).
- `Node { get; init; } -> string` — The id of the node being shown.
- `Npc { get; init; } -> EntityId` — The NPC entity being talked to.
- `Options { get; init; } -> IReadOnlyList<(int Index, UiText Text)>` — The options shown: each one's index in the node's option list and its text.
- `Speaker { get; init; } -> UiText?` — The speaker's name for this node: the node's own, else the NPC's.
- `Text { get; init; } -> UiText` — What the NPC says at this node.

## DialogueAction — What a player did with a dialogue line.
enum: Start, Stop

## DialogueDefinition — A conversation: nodes of text and options, per NPC or per quest.
- `Farewell { get; set; } -> List<UiText>` — The game's menu: replaces the NPC's farewell lines.
- `FullId { get; } -> string` — `<modId>:<id>`, or just the id outside a mod.
- `Greet { get; set; } -> bool?` — The game's menu: the start node's text is a greeting.
- `Greetings { get; set; } -> List<DialogueGreeting>` — The game's menu: more greetings, shown before the plain one while their condition holds.
- `Hint { get; set; } -> string?` — The game's menu: the marker over the NPC's head on the greeting (Hint, Attention, MainQuest).
- `Id { get; init; } -> string` — The dialogue's id.
- `ModId { get; } -> string` — The mod that defined it.
- `Native { get; set; } -> bool` — The default: its lines are in the game's own NPC menu, with the game's voice playback.
- `Nodes { get; set; } -> Dictionary<string, DialogueNode>` — The conversation's nodes by id.
- `Start { get; set; } -> string` — The id of the node the conversation opens at (default `start`).
- `Transition { get; set; } -> List<UiText>` — The game's menu: replaces the line between topics.

## DialogueGreeting — A greeting that wins over the plain one while its condition holds.
- `Hint { get; set; } -> string?` — The marker over the NPC's head on this greeting (Hint, Attention, MainQuest).
- `If { get; set; } -> QuestCondition?` — Shown only while this holds.
- `Text { get; set; } -> UiText` — The greeting line.
- `Voice { get; set; } -> string?` — A voice-over line for it: a name in the mod's cooked audio, or a GUID.

## DialogueKnowledgeEvent — The knowledge a dialogue line is about to run for a player (its knowledgeUnlockOperations and its "heard" knowledge), held by Kiln for a decision.
- `CheckError { get; } -> bool` — A check could not run (counted as passed).
- `ChecksOn { get; } -> bool` — The server setting checkDialogue is on.
- `DefaultApplies { get; } -> bool` — True when the knowledge runs if no handler decides: false when the `checkDialogue` setting is on and the line's...
- `Distance { get; } -> double?` — Metres between player and NPC, null when unknown.
- `LineId { get; } -> uint` — The dialogue line's option id.
- `Npc { get; } -> EntityId` — The NPC's entity.
- `Operations { get; } -> IReadOnlyList<KnowledgeOperation>` — What would run: the line's operations, then {line id, Bool, 1} ("heard").
- `Player { get; } -> Player?` — The player; null when they left in the meantime.
- `PlayerEntity { get; } -> EntityId` — The player's entity.
- `RequirementFailed { get; } -> bool` — The line's requirement is false for this player on the server (a vanilla client never offers such a line).
- `Step { get; } -> ulong` — The server-world step of the choice.
- `TooFar { get; } -> bool` — The player stands farther from the NPC than the server's dialogueRange.

## DialogueLineEvent — A player picked (or stopped) a dialogue line of an NPC: the game's ServerSelectDialogOptionEvent, read by Kiln's program kiln_knowledge.
- `Action { get; } -> DialogueAction` — Whether the player picked the line or stopped it.
- `IsFarewell { get; } -> bool` — True when `DialogueLineEvent.LineId` is 0: a farewell (the server picks a random farewell line).
- `IsMissingRequirement { get; } -> bool` — True when `DialogueLineEvent.LineId` is 1: the client found the option's requirement missing, and the NPC plays its...
- `LineId { get; } -> uint` — The line's dialogue option id (also its "heard" knowledge id); 0 for a farewell, 1 for an option whose requirement...
- `Npc { get; } -> EntityId` — The NPC's entity.
- `Player { get; } -> Player?` — The player; null when they left in the meantime.
- `PlayerEntity { get; } -> EntityId` — The player's entity.
- `Step { get; } -> ulong` — The server-world step of the choice.

## DialogueNode — One node of a conversation: some text from the NPC and the options the player can pick.
- `Do { get; set; } -> List<QuestAction>` — Actions when the node opens.
- `Goto { get; set; } -> string?` — A node without options: where "Continue" goes (default: the conversation ends).
- `Hint { get; set; } -> string?` — The game's menu: the marker over the NPC's head on this node's greeting.
- `Options { get; set; } -> List<DialogueOption>` — The choices the player can pick at this node.
- `Speaker { get; set; } -> UiText?` — Overrides the NPC's name for this node.
- `Text { get; set; } -> UiText` — What the NPC says at this node.
- `Voice { get; set; } -> string?` — A voice-over line, played by the game's dialogue: a name in the mod's cooked audio, or a GUID (any line of the game).

## DialogueOption — One choice the player can pick at a node.
- `Close { get; set; } -> bool` — The game's menu: picking the topic ends the talk on the player's screen (as the player's own leave does); the reply...
- `Do { get; set; } -> List<QuestAction>` — Actions that run when the option is chosen.
- `Goto { get; set; } -> string?` — The next node; "end" or null ends the conversation.
- `Hint { get; set; } -> string?` — The game's menu: the topic's marker (Hint, Attention, MainQuest).
- `If { get; set; } -> QuestCondition?` — Shown only while this holds; checked again when chosen.
- `Once { get; set; } -> bool` — The game's menu: the topic goes away once heard.
- `Reply { get; set; } -> UiText?` — The game's menu: what the NPC answers.
- `Text { get; set; } -> UiText` — The option's line.
- `Voice { get; set; } -> string?` — The game's menu: the reply's voice-over.

## Dialogues — Dialogue graphs: lines in the game's own NPC menu, or chat conversations for mods vanilla clients join.
- `static ApplyOption(EntityId player, EntityId npc, string fullDialogueId, string nodeId, int optionIndex) -> Task<ConversationResult>` — The game's own dialogue chose an option that a mod's quest file defines (Kiln.Quests/Native maps the line to the...
- `static Choose(QuestHolder h, long conversation, int option) -> Task<ConversationResult>` — Runs a choice: `option` is the option's place in the node (-1: continue a node without options).
- `static Close(QuestHolder h) -> void` — Ends a holder's conversation.
- `static Define(DialogueDefinition dialogue) -> DialogueDefinition` — Registers a dialogue as the calling mod's (it goes away when the mod unloads).
- `static Definitions { get; } -> IReadOnlyList<DialogueDefinition>` — Every dialogue defined now.
- `static Find(string id) -> DialogueDefinition?` — A dialogue by full id, or by its own id when only one mod has it.
- `static Open(EntityId player, string dialogue, EntityId npc = default(EntityId), string? node = null) -> ConversationResult` — Opens a dialogue for a player in game (at `node`, default its start).
- `static Talk(QuestHolder h, string? npc = null) -> ConversationResult` — A player talks to the NPC near them (or, for a synthetic holder, the one named): a conversation, or the quests that...
- `static View(QuestHolder h) -> ConversationView?` — What a holder is being shown; null when no conversation is open.

## ExperienceWithheldEvent `0.2.45` — The experience guard (`KnowledgeScope.WithholdExperience`) kept XP from a player: for which knowledge id, and how much when Kiln can tell.
- `Amount { get; } -> uint` — The XP kept: a quest reward's amount as the game resolved it; for knowledge XP, the amount the game's balancing...
- `AmountKnown { get; } -> bool` — True when `ExperienceWithheldEvent.Amount` and `ExperienceWithheldEvent.Source` are known: for a quest reward whose...
- `Category { get; } -> KnowledgeCategory` — What the game's data uses `ExperienceWithheldEvent.KnowledgeId` for (`KnowledgeObjectInfo.Category`)...
- `DisplayName { get; } -> string` — A name to show for `ExperienceWithheldEvent.KnowledgeId`: the journal quest's name for a quest reward, else the...
- `Entries { get; } -> int` — All XP entries the guard took out for this player and id in the step (normally 1); 1 for a quest reward's amount.
- `ExperienceId { get; } -> uint` — For knowledge XP: the experience value the id's player object pays (its experienceGainId, the...
- `Kind { get; } -> WithheldExperienceKind` — Knowledge XP or a quest reward.
- `KnowledgeId { get; } -> uint` — The guarded id the XP was for: the knowledge id that was set (`WithheldExperienceKind.Knowledge`), or the quest's...
- `Player { get; } -> Player?` — The player; null when they left in the meantime.
- `PlayerEntity { get; } -> EntityId` — The player's entity.
- `Source { get; } -> ExperienceSource` — What the XP was for, as the game labels it (with `ExperienceWithheldEvent.Amount`); `ExperienceSource.None` when not...
- `Step { get; } -> ulong` — The server-world step it happened in.

## FlameChange — The outcome of `WorldProgress.SetFlameLevel`.
- `FlameChange(ulong Request, bool Ok, string Status, int Requested, int Before, int After, int Max, bool Clamped, bool Marked, bool Mirrored, int Steps, string Reason)`
- `After { get; init; } -> int` — The stored level after the write (once the game's attribute formula ran).
- `Before { get; init; } -> int` — The stored level before and after the write (after: once the game's attribute formula ran).
- `Clamped { get; init; } -> bool` — The game's formula limited the value.
- `Marked { get; init; } -> bool` — The component was marked written (so the game saves and replicates it).
- `Max { get; init; } -> int` — The game's maximum level (0 when unknown).
- `Mirrored { get; init; } -> bool` — `NetworkServerProgress.level` followed (what players see).
- `Ok { get; init; } -> bool` — The requested write completed (see `FlameChange.Mirrored`).
- `Reason { get; init; } -> string` — Why the write failed or was limited; empty on a plain success.
- `Request { get; init; } -> ulong` — The native request id (0 when refused at once).
- `Requested { get; init; } -> int` — What was asked for.
- `Status { get; init; } -> string` — "ok", "unavailable", "internal", ...
- `Steps { get; init; } -> int` — Steps from the write until it was mirrored.

## FlameLevelChangedEvent — The world's flame level changed (the Flame Altar's upgrade, or an admin's set-flame-level).
- `Flame { get; } -> FlameStatus` — The flame as it stands after the change.
- `NewLevel { get; } -> int` — The level after the change.
- `OldLevel { get; } -> int` — The level before the change.

## FlameLimits — What the game derives from a flame level (the balancing table's per-level lists and the fog rule).
- `FlameLimits(int Level, int Altars, int WaterSources, int FogResistance, int? FogRemovalLevel, bool? FogRemoved)`
- `Altars { get; init; } -> int` — How many Flame Altars the world may have (`altarsPerFlameLevel`).
- `FogRemovalLevel { get; init; } -> int?` — The server setting `flameLevelFogRemoval` (null when kiln.settings is not ready).
- `FogRemoved { get; init; } -> bool?` — The level reaches `FlameLimits.FogRemovalLevel`.
- `FogResistance { get; init; } -> int` — The Shroud resistance of a player: `playerBaseFogResistance + playerFogResistancePerFlameLevel * level`.
- `Level { get; init; } -> int` — The flame level asked about.
- `WaterSources { get; init; } -> int` — How many water sources it may have (`waterSourcesPerFlameLevel`).

## FlameShrine — A Flame Shrine or Flame Sanctum.
- `FlameShrine(string Id, ShrineKind Kind, string Region, string? Template, uint NameTag, WorldPosition? Position, ProgressFact Discovery)`
- `Discovery { get; init; } -> ProgressFact` — The fact that a character found it.
- `DisplayName { get; } -> string` `0.2.32` — The name players see, never null or empty (since 0.2.0-dev.31.35): the game's text of `FlameShrine.NameTag` (in the...
- `DisplayNameIn(string? language) -> string` `0.2.32` — The name in `language` ("de-de"; null or "" for the game's text language), as `FlameShrine.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `FlameShrine.DisplayName` comes from.
- `FoundBy(Player player) -> bool?` — Whether this character found it (tick thread; null when it cannot be read).
- `Id { get; init; } -> string` — Lower-case, from the game's achievement query (`grassland_flameshrine_01`).
- `Kind { get; init; } -> ShrineKind` — A Flame Shrine or a Flame Sanctum.
- `NameTag { get; init; } -> uint` — Loca tag of the map marker's name.
- `Position { get; init; } -> WorldPosition?` — Where it is; null when it is not known.
- `Region { get; init; } -> string` — The region, from the game's achievement name (such as `grassland`).
- `Template { get; init; } -> string?` — The marker's template name; null when it is not known.

## FlameStatus — The world's flame: the Mother Flame's level and the flame altars (the game's NetworkServerProgress on the world's progress entity, the level the Flame Altar menu shows).
- `FlameStatus(int Level, int Altars, int HighestAltarLevel, int WaterSources, EntityId Entity)`
- `Altars { get; init; } -> int` — The number of Flame Altars that exist now (not the permitted maximum: see `WorldProgress.LimitsAt`).
- `Entity { get; init; } -> EntityId` — The world's progress entity.
- `HighestAltarLevel { get; init; } -> int` — The highest level among the existing Flame Altars.
- `Level { get; init; } -> int` — The Mother Flame's level as the game replicates it (the level the Flame Altar menu shows).
- `Max { get; init; } -> int?` — The game's maximum flame level (the second value of the `Level` attribute, `flameLevelMax`).
- `Stored { get; init; } -> int?` — The `Level` attribute of the progress entity: the store the game writes when the flame levels up (and its admin...
- `SystemLevel { get; init; } -> int?` — What the game's own altar, water-source and fog rules read (`ServerProgressSystem.progressLevel`).
- `WaterSources { get; init; } -> int` — The number of water sources that exist now (not the permitted maximum).

## Journal — The game's journal of vanilla quests (server side; the client builds its quest log from its own copy and the replicated knowledge, so granting a step's visibility...
- `static Find(string name) -> JournalQuest?` — A quest by "quest:0x...", "0x..." or its entry id; null when there is none.
- `static Find(uint entryId) -> JournalQuest?` — A quest by its entry id; null when there is none.
- `static Quests() -> IReadOnlyList<JournalQuest>` — Every journal quest (tick thread; empty until the catalog exists, a few steps after the world started).
- `static State(EntityId target, JournalQuest quest) -> JournalQuestState` — The quest's state for the world (`target` 0) or a player (tick thread): every step's visibility and completion query...
- `static State(Player player, JournalQuest quest) -> JournalQuestState` — The quest's state for a player, as `Journal.State` (tick thread).
- `static States(EntityId target) -> IReadOnlyList<JournalQuestState>` — Every quest's state for a target (tick thread).

## JournalQuest — A journal quest (JournalQuestResource).
- `JournalQuest(int Index, uint EntryId, uint NameTag, QuestSource Source, QuestType Type, bool IsMain, bool IsTutorial, bool ForAllPlayers, int Priority, IReadOnlyList<JournalStep> Steps, int Rewards, IReadOnlyList<uint> RewardExperience, IReadOnlyList<uint> RewardItems)`
- `DisplayName { get; } -> string` `0.2.32` — The name players see, never null or empty (since 0.2.0-dev.31.35): the game's text of `JournalQuest.NameTag` (in the...
- `DisplayNameIn(string? language) -> string` `0.2.32` — The name in `language` ("de-de"; null or "" for the game's text language), as `JournalQuest.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `JournalQuest.DisplayName` comes from.
- `EntryId { get; init; } -> uint` — The quest's journal entry id.
- `ForAllPlayers { get; init; } -> bool` — The game unlocks it for all players (`unlockForAllPlayers`).
- `Index { get; init; } -> int` — The quest's position in the game's journal registry.
- `IsMain { get; init; } -> bool` — The game marks it as a main quest.
- `IsTutorial { get; init; } -> bool` — The game marks it as a tutorial quest.
- `Name { get; } -> string` — "quest:0x\<entryId>".
- `NameTag { get; init; } -> uint` — The loca tag of the quest's name (the text is client data).
- `Priority { get; init; } -> int` — Its place in the journal's list.
- `RewardExperience { get; init; } -> IReadOnlyList<uint>` — The experience value ids (from the game's balancing data) of the first rewards, at most four; empty slots are left out.
- `RewardItems { get; init; } -> IReadOnlyList<uint>` — The item ids of the first rewards, at most four; empty slots are left out.
- `Rewards { get; init; } -> int` — The number of rewards the quest has.
- `Source { get; init; } -> QuestSource` — Who gives the quest: the portrait the journal shows.
- `Steps { get; init; } -> IReadOnlyList<JournalStep>` — The quest's steps, in order.
- `Type { get; init; } -> QuestType` — The game's quest type.

## JournalQuestState — A quest's state for the world (`JournalQuestState.Target` 0: shared progress, as the world's journal entries are driven) or one player.
- `JournalQuestState(JournalQuest Quest, EntityId Target, IReadOnlyList<JournalStepState> Steps, bool? Rewarded)`
- `Completed { get; } -> bool?` — The last step's completion query holds (the game then pays the reward).
- `Quest { get; init; } -> JournalQuest` — The quest this state is for.
- `Rewarded { get; init; } -> bool?` — The player's "rewarded" knowledge (the game paid the quest's XP); null for the world.
- `Started { get; } -> bool` — At least one step is shown in the journal.
- `Steps { get; init; } -> IReadOnlyList<JournalStepState>` — The state of each step, in order.
- `Target { get; init; } -> EntityId` — The player entity the state is for; `EntityId.None` for the world's shared progress.
- `VisibleSteps { get; } -> int` — How many steps are shown in the journal.

## JournalStep — One step of a journal quest (JournalEntryResource): shown while `JournalStep.Visible` holds, done when `JournalStep.Done` holds (in all but one vanilla quest every...
- `JournalStep(int Index, uint EntryId, uint NameTag, uint TextTag, uint MapMarkerTag, KnowledgeQuery Visible, KnowledgeQuery Done, int ProgressSteps, int RecommendedLevel)`
- `Done { get; init; } -> KnowledgeQuery` — The knowledge requirement that completes the step.
- `EntryId { get; init; } -> uint` — The step's journal entry id.
- `Index { get; init; } -> int` — The step's 0-based position in its quest.
- `MapMarkerTag { get; init; } -> uint` — The marker id tag of the step's map marker; 0 for none.
- `NameOf(JournalQuest quest) -> string` — "quest:0x\<quest>.step\<n>" (add ".visible" / ".done" for the requirement names).
- `NameTag { get; init; } -> uint` — The loca tag of the step's short name (the text is client data).
- `ProgressSteps { get; init; } -> int` — How many progress entries the step's counter requirement has.
- `RecommendedLevel { get; init; } -> int` — The level the journal recommends for the step.
- `TextTag { get; init; } -> uint` — The loca tag of the step's paragraph (the text is client data).
- `Visible { get; init; } -> KnowledgeQuery` — The knowledge requirement that shows the step in the journal.

## JournalStepState — A step's state; null where it could not be evaluated (a player query asked for the world).
- `JournalStepState(JournalStep Step, bool? Visible, bool? Done)`
- `Done { get; init; } -> bool?` — Whether the step is done; null when it could not be evaluated.
- `Step { get; init; } -> JournalStep` — The step this state is for.
- `Visible { get; init; } -> bool?` — Whether the step is shown in the journal; null when it could not be evaluated.

## Knowledge — The game's knowledge: every unlock, quest step, line heard and NPC rescued (kiln.knowledge).
- `static Available { get; } -> bool` — True when kiln.knowledge is loaded (see `Knowledge.Status` for its parts).
- `static Catalog(KnowledgeCatalog catalog) -> IReadOnlyList<KnowledgeName>` — The catalog's names (NPC unlocks, journal quests, named queries).
- `static CatchUp(EntityId player, IReadOnlyList<KnowledgeValue> values, KnowledgeCatchUpOptions? options = null) -> KnowledgeCatchUp` `0.2.41` — Raises a player to at least these values, a bounded number of grants per step through the game's own apply (its...
- `static Categories { get; } -> KnowledgeCategoryReport` `0.2.41` — The categories' coverage: their state, the count per category of the world and the player objects, how many are...
- `static FindNpc(string name) -> KnowledgeNpc?` — The NPC with this debug name ("NPC_Workshop_Bard01") or "npc:" name; null when there is none.
- `static For(EntityId player) -> KnowledgeScope` — One player's knowledge (while they are on the server).
- `static For(Player player) -> KnowledgeScope` — One player's knowledge, as `Knowledge.For`.
- `static Get(EntityId target, uint id) -> KnowledgeState?` — An id in a target's map (tick thread).
- `static Get(Player player, string name) -> KnowledgeState?` — The name's state in the player's map (tick thread), as `KnowledgeScope.Get`.
- `static Grant(EntityId player, string name, uint value = 1) -> Task<KnowledgeResult>` — Grants `name` to a player, as `KnowledgeScope.Grant`.
- `static Grant(Player player, string name, uint value = 1) -> Task<KnowledgeResult>` — Grants `name` to a player, as `KnowledgeScope.Grant`.
- `static GrantUnchecked(EntityId target, uint id) -> Task<KnowledgeResult>` — A grant the game's apply gets even when `id` is in no static map, where the game drops it (`KnowledgeResult.After`...
- `static Has(EntityId target, string name) -> bool` — True when the name's requirement holds for the target (see `KnowledgeScope.Has`).
- `static Has(Player player, string name) -> bool` — True when the name holds for the player (tick thread), as `Knowledge.Has`.
- `static Info(uint id) -> KnowledgeInfo?` — What GameKnowledgeResource says about an id; null when the game does not know it.
- `static List(EntityId target) -> IReadOnlyList<KnowledgeState>` — Every set id of a target (tick thread), each with its object's type (Bool, Counter or Flags, from the same per-build...
- `static NameOf(uint id, bool query = false) -> string?` — The catalog name of a knowledge id ("npc:....unlock", "quest:0x...") or of a query id ("query:..."); null when it...
- `static Npcs { get; } -> IReadOnlyList<KnowledgeNpc>` — The game's NPC roster with the registry's unlock state (tick thread; empty before the catalog exists).
- `static Objects(KnowledgeObjectKind kind) -> IReadOnlyList<KnowledgeObjectInfo>` `0.2.41` — Every static knowledge object of one list, in the game's order, with its type, a display name and what it is for...
- `static ObjectsIn(KnowledgeObjectKind kind, KnowledgeCategory category) -> IReadOnlyList<KnowledgeObjectInfo>` `0.2.41` — The static knowledge objects of one list (as `Knowledge.Objects`) that are in any of these categories...
- `static Query(EntityId target, KnowledgeQuery query, KnowledgeMode mode = KnowledgeMode.Player) -> bool` — Evaluates a requirement with the game's evaluator (named queries, NPC / inventory / flame runtime queries included)...
- `static Resolve(string name) -> KnowledgeName` — Resolves a name: "0x1234abcd" / decimal, "npc:\<debugName>[.unlock]", "quest:0x\<entryId>" (the quest's "rewarded"...
- `static Revoke(EntityId player, string name, int flag = -1) -> Task<KnowledgeResult>` — Revokes `name` for a player, as `KnowledgeScope.Revoke`.
- `static Revoke(Player player, string name, int flag = -1) -> Task<KnowledgeResult>` — Revokes `name` for a player, as `KnowledgeScope.Revoke`.
- `static ShareStatus { get; } -> KnowledgeShareStatus?` `0.2.41` — What shared progression can do on this build; null when kiln.knowledge is not loaded or older than 0.2.0-dev.32.13.
- `static Status { get; } -> KnowledgeStatus?` — What kiln.knowledge can do on this build, and its counters; null when the service is not loaded.
- `static Submit(KnowledgeOp op, EntityId target, uint id, uint value) -> Task<KnowledgeResult>` — Queues a change (any thread).
- `static TryParseId(string s, out uint id) -> bool` — Parses a raw id: "0x1234abcd" or decimal.
- `static TryQuery(EntityId target, KnowledgeQuery query, KnowledgeMode mode = KnowledgeMode.Player) -> bool?` — Evaluates a requirement; null when it cannot be (no player for a player query, unknown query, part off).
- `static TryResolve(string name, out KnowledgeName result) -> bool` — Resolves a name like `Knowledge.Resolve`, without throwing: false for an unknown name or when the catalog is not...
- `static WhenCategorized(TimeSpan? timeout = null) -> Task<KnowledgeCategoryReport>` `0.2.41` — Completes when the categories are read (`KnowledgeCategoryState.Ready` or `KnowledgeCategoryState.Partial`) or...
- `static WhenGuardReady(TimeSpan? timeout = null) -> Task<KnowledgeShareStatus?>` `0.2.42` — Completes when the experience guard takes ids (`KnowledgeShareStatus.GuardReady`), when it cannot...
- `static World { get; } -> KnowledgeScope` — The world's (shared) knowledge.

## Knowledge.Security — The opt-in server checks (kiln/config/knowledge.json; both off by default).
- `static Allow(IEnumerable<uint> ids) -> void` — Ids that pass the client veto at run time (in addition to the file's allowClientKnowledge).
- `static Apply(KnowledgeSecurity settings, bool save = false) -> void` — Applies settings now (until kiln/config/knowledge.json changes).
- `static Current { get; } -> KnowledgeSecurity` — The settings in use.

## KnowledgeCatalog — Catalogs of `Knowledge.Catalog`.
enum: Npcs, Quests, Queries

## KnowledgeCatchUp `0.2.41` — A running catch-up (`Knowledge.CatchUp`).
- `Cancel() -> bool` — Ends it now: no grant after this returns (grants applied before stay).
- `Completion { get; } -> Task<KnowledgeCatchUpProgress>` — Completes on the tick thread when the catch-up is final (done, cancelled, the player left, failed).
- `Id { get; } -> ulong` — kiln.knowledge's id of the catch-up.
- `Player { get; } -> EntityId` — The player it raises.
- `Progress { get; } -> KnowledgeCatchUpProgress` — The progress now (any thread).

## KnowledgeCatchUpOptions `0.2.41` — How a catch-up runs (`Knowledge.CatchUp`).
- `GrantsPerStep { get; init; } -> int` — The most grants a step (0: 256).
- `KeepQueueBelow { get; init; } -> int` — 0, or a lower limit than Kiln's (`KnowledgeShareStatus.QueueLimit`) for the step's knowledge operations in all: this...
- `StartNow { get; init; } -> bool` — Start in the next step instead of waiting for the player's character record.
- `SuppressExperience { get; init; } -> bool` — Every grant without its XP (as `KnowledgeGrantOptions.SuppressExperience`).

## KnowledgeCatchUpProgress `0.2.41` — A catch-up's progress at one moment.
- `KnowledgeCatchUpProgress(KnowledgeCatchUpState State, int Entries, int Reached, int Raised, int Skipped, int Applied, int Failed, int ExperienceDropped, int Steps, string Reason)`
- `Applied { get; init; } -> int` — The grants the game applied.
- `Entries { get; init; } -> int` — The ids asked for.
- `ExperienceDropped { get; init; } -> int` — The XP entries taken out (with `KnowledgeCatchUpOptions.SuppressExperience`).
- `Failed { get; init; } -> int` — The grants that did not raise the value.
- `IsFinal { get; } -> bool` — True for Done, Cancelled, PlayerLeft and Failed.
- `Raised { get; init; } -> int` — Of them, the ids that needed at least one grant.
- `Reached { get; init; } -> int` — The ids whose turn came (all of them when done).
- `Reason { get; init; } -> string` — Why it waits, ended or failed; empty while it runs normally.
- `Skipped { get; init; } -> int` — Of them, ids with no player object (or a Flags mask with none of its flags).
- `State { get; init; } -> KnowledgeCatchUpState` — Where it stands.
- `Steps { get; init; } -> int` — The steps that applied at least one grant.

## KnowledgeCatchUpState `0.2.41` — Where a catch-up stands.
enum: Waiting, Running, Done, Cancelled, PlayerLeft, Failed

## KnowledgeCategory `0.2.41` — What the game's own data uses a knowledge id for (`KnowledgeObjectInfo.Category`, `Knowledge.ObjectsIn`).
enum: Unknown, QuestStep, QuestReward, WorldQuestTwin, DialogueLine, DialogueOutcome, ShroudRoot, ElixirWell, Obelisk, Lore, JournalCollection, Spire, FlameShrine, Achievement, Item, Recipe, Discovery `0.2.45`

## KnowledgeCategoryReport `0.2.41` — The coverage of the categories (`Knowledge.Categories`).
- `KnowledgeCategoryReport(KnowledgeCategoryState State, string Reason, int WorldObjects, int PlayerObjects, IReadOnlyDictionary<KnowledgeCategory, int> World, IReadOnlyDictionary<KnowledgeCategory, int> Player, IReadOnlyList<KnowledgeCategorySource> Sources, double Seconds)`
- `Player { get; init; } -> IReadOnlyDictionary<KnowledgeCategory, int>` — The same for the player objects.
- `PlayerObjects { get; init; } -> int` — The player objects.
- `Reason { get; init; } -> string` — Why it is `KnowledgeCategoryState.Off` or `KnowledgeCategoryState.Partial`, or what it waits for while reading; ""...
- `Seconds { get; init; } -> double` — How long the read took.
- `Sources { get; init; } -> IReadOnlyList<KnowledgeCategorySource>` — Each source and how it read.
- `State { get; init; } -> KnowledgeCategoryState` — Where it stands.
- `World { get; init; } -> IReadOnlyDictionary<KnowledgeCategory, int>` — Per category, how many world objects have it (an object of several counts in each); `KnowledgeCategory.Unknown`: the...
- `WorldObjects { get; init; } -> int` — The world objects of the game's data.

## KnowledgeCategorySource `0.2.41` — One source of the categories and how it read.
- `KnowledgeCategorySource(string Name, bool Read, int Entries, string Detail)`
- `Detail { get; init; } -> string` — What it read, or why it did not.
- `Entries { get; init; } -> int` — How many entries it gave (quests, pages, lines, rewards, ...).
- `Name { get; init; } -> string` — The source: `journal quests`, `journal lore`, `journal collections`, `dialogue`, `journal hints`, `skill points`...
- `Read { get; init; } -> bool` — True when it fully read.

## KnowledgeCategoryState `0.2.41` — Where the categories stand (`KnowledgeCategoryReport.State`).
enum: Reading, Ready, Partial, Off

## KnowledgeChangedEvent — A knowledge value changed in the world map or a player's map: the game (a quest step, a dialogue line, a rescue, loot, a query trigger, ...) or a Kiln change...
- `ByKiln { get; } -> bool` — True when a Kiln request caused the change (`KnowledgeChangedEvent.Request` is not 0).
- `Gained { get; } -> bool` — True when the value went from 0 to a non-zero value.
- `Id { get; } -> uint` — The knowledge id that changed.
- `IsWorld { get; } -> bool` — True when the world's map changed.
- `Lost { get; } -> bool` — True when the value went from non-zero to 0 (a revoke).
- `Name { get; } -> string?` — The catalog name ("npc:....unlock", "quest:0x..."), or null.
- `NewValue { get; } -> uint` — The value after the change.
- `OldValue { get; } -> uint` — The value before the change.
- `Player { get; } -> Player?` — The player (null for the world, or if they left in the meantime).
- `Request { get; } -> ulong` — The Kiln request that caused it (`KnowledgeResult.Request`), 0 = the game.
- `Step { get; } -> ulong` — The server-world step in which the game applied the change.
- `Target { get; } -> EntityId` — 0 = the world map, else the player whose map changed.
- `Type { get; } -> KnowledgeType` — The knowledge object's type.

## KnowledgeCompare — How a requirement compares a knowledge object's value with its compare value.
enum: GreaterThan, LessThan, Equals

## KnowledgeGrantOptions `0.2.41` — How `KnowledgeScope.GrantWith` grants.
- `SuppressExperience { get; init; } -> bool` — The game's own apply runs as for any grant (its triggers, the world twin, replication), and the XP it queued for...

## KnowledgeGuardOutcome `0.2.42` — What `KnowledgeScope.TryWithholdExperience` did.
enum: Held, NotReady, PlayerNotInGame, Unavailable, QuestRewardsUnavailable

## KnowledgeGuardResult `0.2.42` — What `KnowledgeScope.TryWithholdExperience` did: the ids are held (`KnowledgeGuardResult.Ok`), or which refusal it was and why.
- `KnowledgeGuardResult(EntityId Player, KnowledgeGuardOutcome Outcome, string Reason)`
- `Ok { get; } -> bool` — True when the ids are held (`KnowledgeGuardOutcome.Held`).
- `Outcome { get; init; } -> KnowledgeGuardOutcome` — Held, or which refusal.
- `Player { get; init; } -> EntityId` — The player.
- `Reason { get; init; } -> string` — Why it was refused, in words; empty when held.

## KnowledgeInfo — What GameKnowledgeResource says about one id (`Knowledge.Info`).
- `KnowledgeInfo()`
- `KnowledgeInfo(uint Id, KnowledgeObjectFlags Flags, KnowledgeType WorldType, KnowledgeType PlayerType, uint WorldFlags, uint PlayerFlags, uint ExperienceId, int SkillPoints)`
- `ExperienceId { get; init; } -> uint` — For a player object that pays XP: the game's experience value id; 0 for none.
- `Flags { get; init; } -> KnowledgeObjectFlags` — Which kinds of object the id is (world, player, twin, experience, skill points...).
- `Id { get; init; } -> uint` — The knowledge id.
- `IsPlayer { get; } -> bool` — True when the id is a player object.
- `IsWorld { get; } -> bool` — True when the id is a world object.
- `Known { get; } -> bool` — True when the game knows the id (it has at least one flag).
- `PlayerFlags { get; init; } -> uint` — For a Flags player object: the bits that exist.
- `PlayerType { get; init; } -> KnowledgeType` — The type of the id's player object; `KnowledgeType.None` when it has none.
- `SkillPoints { get; init; } -> int` — For a player object that gives skill points: how many.
- `WorldFlags { get; init; } -> uint` — For a Flags world object: the bits that exist.
- `WorldType { get; init; } -> KnowledgeType` — The type of the id's world object; `KnowledgeType.None` when it has none.

## KnowledgeMode — How a player's requirement reads knowledge that has a world object and a player twin.
enum: Shared, Player, Personal

## KnowledgeName — What a name means (`Knowledge.Resolve`).
- `KnowledgeName(string Text, bool IsQuery, uint Id, KnowledgeQuery Requirement)`
- `Id { get; init; } -> uint` — The knowledge id (or the query id when `IsQuery`).
- `IsQuery { get; init; } -> bool` — The name is a named query (evaluate with `Knowledge.Query`; it cannot be granted).
- `Requirement { get; init; } -> KnowledgeQuery` — The full requirement behind the name: an NPC's unlock requirement, a quest step's query; a plain knowledge name: "is...
- `Text { get; init; } -> string` — The name as it was asked for.

## KnowledgeNpc — An NPC of the game's roster (NpcCollection) with the NPC registry's unlock state.
- `KnowledgeNpc(int Index, string DebugName, uint NpcId, uint NameTag, uint Workshop, uint SummonItem, KnowledgeQuery Unlock, bool? Unlocked, bool CraftingAssistant)`
- `CraftingAssistant { get; init; } -> bool` — Whether the NPC is a crafting assistant.
- `DebugName { get; init; } -> string` — The NPC's debug name, such as `NPC_Workshop_Bard01`.
- `DisplayName { get; } -> string` `0.2.32` — The name players see, never null or empty (since 0.2.0-dev.31.35): the game's text of `KnowledgeNpc.NameTag` (in the...
- `DisplayNameIn(string? language) -> string` `0.2.32` — The name in `language` ("de-de"; null or "" for the game's text language), as `KnowledgeNpc.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `KnowledgeNpc.DisplayName` comes from.
- `Index { get; init; } -> int` — The NPC's index in the roster.
- `Name { get; } -> string` — "npc:\<debugName>".
- `NameTag { get; init; } -> uint` — The loca tag of the NPC's name.
- `NpcId { get; init; } -> uint` — The game's NPC id (FNV-1a of the NPC template's GUID).
- `SummonItem { get; init; } -> uint` — The item id of the NPC's summon tool.
- `Unlock { get; init; } -> KnowledgeQuery` — The requirement that unlocks the NPC.
- `Unlocked { get; init; } -> bool?` — Whether the game's NPC registry says the NPC is unlocked; null when it is not known.
- `Workshop { get; init; } -> uint` — The NPC's workshop id; 0 for none.

## KnowledgeObjectFlags — What GameKnowledgeResource says about an id.
enum: None, World, Player, Twin, Analytics, Experience, SkillPoints

## KnowledgeObjectInfo `0.2.41` — One static knowledge object of a list (`Knowledge.Objects`).
- `KnowledgeObjectInfo(uint Id, KnowledgeObjectKind Kind, KnowledgeType Type, KnowledgeObjectFlags Flags, uint ExpectedFlags, uint ExperienceId, int SkillPoints, string? CatalogName)`
- `CatalogName { get; init; } -> string?` — Kiln's catalog name when it has one: `quest:0x..` (a journal quest's "rewarded" knowledge)...
- `Category { get; init; } -> KnowledgeCategory` — What the game's data uses the id for (flags, `Knowledge.Categories`): the categories of every source that names it.
- `CategoryReason { get; init; } -> string` — Where `KnowledgeObjectInfo.Category` comes from (the first source that names the id...
- `CategoryViaQuery { get; init; } -> KnowledgeCategory` — The part of `KnowledgeObjectInfo.Category` the id has only because a named query reads it (a quest step whose...
- `DisplayName { get; } -> string` — A name to show: the journal quest's, step's or NPC's own text when the id is one of theirs, else made from the...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `KnowledgeObjectInfo.DisplayName` came from.
- `ExpectedFlags { get; init; } -> uint` — For a Flags object: the bits that exist.
- `ExperienceId { get; init; } -> uint` — For a player object that pays XP: the game's experience value id; 0 for none.
- `Flags { get; init; } -> KnowledgeObjectFlags` — What GameKnowledgeResource says about the id (world, player, twin, experience, skill points).
- `Id { get; init; } -> uint` — The knowledge id.
- `Is(KnowledgeCategory category) -> bool` — True when the id is in any of these categories; for `KnowledgeCategory.Unknown`: when it is in none.
- `Kind { get; init; } -> KnowledgeObjectKind` — The list it is in.
- `PaysExperience { get; } -> bool` — True when the player object pays XP when it is set.
- `SkillPoints { get; init; } -> int` — For a player object that gives skill points: how many.
- `Type { get; init; } -> KnowledgeType` — Its type in that list: Bool, Counter or Flags.

## KnowledgeObjectKind `0.2.41` — Which static list of the game's knowledge objects (`Knowledge.Objects`).
enum: World, Player

## KnowledgeOp — A change to the game's knowledge.
enum: Grant, Revoke, Set

## KnowledgeOperation — One knowledge operation (the game's KnowledgeUnlockOperation) and the player it is for.
- `KnowledgeOperation()`
- `KnowledgeOperation(uint Id, KnowledgeType Type, uint Value, EntityId Player)`
- `Id { get; init; } -> uint` — The knowledge id.
- `Player { get; init; } -> EntityId` — The player entity the operation is for.
- `Type { get; init; } -> KnowledgeType` — The knowledge object's type.
- `Value { get; init; } -> uint` — The operation's value, as the game stores it; what it means follows `Type`.
