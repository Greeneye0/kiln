# Quests (Kiln.Quests): part 2 of 3

## KnowledgeQuery — A requirement exactly as the game stores it (KnowledgeQueryData): a knowledge object compared to a value, or a named query (`KnowledgeQueryType.Extern`).
- `KnowledgeQuery()`
- `KnowledgeQuery(uint Id, KnowledgeQueryType Type, KnowledgeCompare Compare, uint CompareValue, bool PlayerOnly = false)`
- `Compare { get; init; } -> KnowledgeCompare` — How the object's value is compared with `CompareValue`.
- `CompareValue { get; init; } -> uint` — The value to compare with.
- `Deconstruct(out uint Id, out KnowledgeQueryType Type, out KnowledgeCompare Compare, out uint CompareValue, out bool PlayerOnly) -> void`
- `Equals(KnowledgeQuery other) -> bool`
- `Id { get; init; } -> uint` — The knowledge id to compare, or the named query's id when `Type` is `KnowledgeQueryType.Extern`.
- `IsEmpty { get; } -> bool` — True when `Id` is 0: there is no requirement.
- `static IsSet(uint id) -> KnowledgeQuery` — "this Bool knowledge is set".
- `static operator !=(KnowledgeQuery left, KnowledgeQuery right) -> bool`
- `static operator ==(KnowledgeQuery left, KnowledgeQuery right) -> bool`
- `PlayerOnly { get; init; } -> bool` — Read the player's own object even in shared progression (the game's `isExplicitPlayerKnowledgeQuery`).
- `Type { get; init; } -> KnowledgeQueryType` — The kind of requirement.

## KnowledgeQueryType — The kind of a requirement (the game's KnowledgeQueryDataType).
enum: Extern, SimpleBool, SimpleCount, SimpleFlag

## KnowledgeRequestEvent — A client asked the server for knowledge itself (the player input TriggerKnowledgeAction; the vanilla client does this for some tutorial and UI knowledge).
- `Held { get; } -> bool` — The veto holds it: the decision of the handlers counts.
- `Id { get; } -> uint` — The knowledge id the client asked for.
- `Name { get; } -> string?` — The catalog name of the id (`npc:...`, `quest:0x...`), or null.
- `Player { get; } -> Player?` — The player; null when they left in the meantime.
- `PlayerEntity { get; } -> EntityId` — The entity of the player whose client sent the request.
- `Step { get; } -> ulong` — The server-world step of the request.
- `Type { get; } -> KnowledgeType` — The type of the object the client asked for.
- `Value { get; } -> uint` — The value the client sent.

## KnowledgeResult — What a change did.
- `KnowledgeResult(ulong Request, KnowledgeOp Op, EntityId Target, uint Id, bool Ok, string Status, uint Before, uint After, bool Changed, int Steps, string Reason)`
- `After { get; init; } -> uint` — The target's value after the apply.
- `Before { get; init; } -> uint` — The target's value before the apply.
- `Changed { get; init; } -> bool` — True when the value changed.
- `ExperienceDropped { get; init; } -> bool` `0.2.41` — For a grant made with `KnowledgeGrantOptions.SuppressExperience`: true when its XP entries were taken out again...
- `ExperienceQueued { get; init; } -> int` `0.2.41` — For a grant: the XP entries the game queued for it (one per player whose player object with an experience value...
- `Id { get; init; } -> uint` — The knowledge id.
- `Ok { get; init; } -> bool` — True when the game applied the request.
- `Op { get; init; } -> KnowledgeOp` — The change that was asked for.
- `Reason { get; init; } -> string` — Why a change was refused or did nothing, in words; empty on a plain success.
- `Request { get; init; } -> ulong` — The id of the request this answers; 0 when it was refused at once.
- `Status { get; init; } -> string` — The result code as text.
- `Steps { get; init; } -> int` — The number of server steps from the request to the apply.
- `Target { get; init; } -> EntityId` — The target's entity; `EntityId.None` for the world.

## KnowledgeScope — The knowledge of one target: the world (`Knowledge.World`) or one player (`Knowledge.For`).
- `Get(string name) -> KnowledgeState?` — The name's state, as `KnowledgeScope.Get` (tick thread).
- `Get(uint id) -> KnowledgeState?` — The id's state (tick thread); null when the id is not an object of this kind of target.
- `Grant(string name, uint value = 1) -> Task<KnowledgeResult>` — Grants a name, as `KnowledgeScope.Grant`.
- `Grant(uint id, uint value = 1) -> Task<KnowledgeResult>` — Grants through the game's own knowledge apply (XP, triggers, replication: the game's).
- `GrantWith(uint id, uint value, KnowledgeGrantOptions options) -> Task<KnowledgeResult>` `0.2.41` — A grant through the game's own apply, with options (`KnowledgeScope.Grant` is the same without them): with...
- `Has(string name) -> bool` — True when the name holds, as `KnowledgeScope.Has`; a query is evaluated (tick thread).
- `Has(uint id) -> bool` — True when the id is set; for a name with a requirement (an NPC's unlock, a quest step, a named query) the...
- `IsWorld { get; } -> bool` — True for the world's knowledge.
- `List() -> IReadOnlyList<KnowledgeState>` — Every set id of this target, each with its object's type (`KnowledgeState.Type`; Unknown with...
- `Revoke(string name, int flag = -1) -> Task<KnowledgeResult>` — Revokes a name, as `KnowledgeScope.Revoke` (tick thread).
- `Revoke(uint id, int flag = -1) -> Task<KnowledgeResult>` — Clears the id (Flags: one flag, or all with -1).
- `Set(string name, uint value) -> Task<KnowledgeResult>` — Writes an exact value for a name, as `KnowledgeScope.Set` (tick thread).
- `Set(uint id, uint value) -> Task<KnowledgeResult>` — Writes an exact value (a direct write: no XP, no query-trigger event).
- `Target { get; } -> EntityId` — 0 = the world.
- `TryWithholdExperience(IReadOnlyCollection<uint> ids) -> KnowledgeGuardResult` `0.2.42` — `KnowledgeScope.WithholdExperience` with its refusals as a result instead of exceptions: the ids are held for the...
- `WithheldExperience { get; } -> IReadOnlyCollection<uint>` `1.0.0` — The ids this mod withholds the XP of for this player: what `KnowledgeScope.WithholdExperience` or...
- `WithholdExperience(IReadOnlyCollection<uint> ids) -> void` `0.2.41` — The XP of these ids is withheld for this player during play: when one of them is set for the player (by their own...

## KnowledgeSecurity — The opt-in checks (`Security`).
- `KnowledgeSecurity(bool VetoClientKnowledge = false, bool CheckDialogue = false, double DialogueRange = 12, bool LogClientKnowledge = true, int AllowedIds = 0)`
- `AllowedIds { get; init; } -> int` — The number of ids in the client veto's allow list (read-only information: `Security.Apply` ignores it; use...
- `CheckDialogue { get; init; } -> bool` — Hold a dialogue line's knowledge and run it only if the line's requirement holds for the player and the player is...
- `DialogueRange { get; init; } -> double` — The most metres between player and NPC for `CheckDialogue` (default 12; 0 means no distance check).
- `LogClientKnowledge { get; init; } -> bool` — Log each distinct knowledge id a client sends, once per player and session (default true).
- `VetoClientKnowledge { get; init; } -> bool` — Hold every knowledge operation a client sends (TriggerKnowledgeAction) and drop it unless its id is allowed or a...

## KnowledgeSettings — The file's schema (Kiln's config "knowledge").
- `AllowClientKnowledge { get; set; } -> List<string>` — Knowledge ids or names that pass the client veto, such as `0x1234abcd`, `npc:NPC_Workshop_Bard01.unlock` or...
- `CheckDialogue { get; set; } -> bool` — Hold the knowledge of a dialogue line a client picked and run it only if the line's requirement holds for that...
- `DialogueRange { get; set; } -> double` — Metres between player and NPC for `KnowledgeSettings.CheckDialogue` (0: no distance check; default 12).
- `LogClientKnowledge { get; set; } -> bool` — Log each distinct knowledge id a client sends, once per player and session (default on).
- `VetoClientKnowledge { get; set; } -> bool` — Hold every knowledge operation a client sends (`TriggerKnowledgeAction`) and drop it unless its id is in...

## KnowledgeShareStatus `0.2.41` — What shared progression can do on this build (`Knowledge.ShareStatus`).
- `KnowledgeShareStatus(bool GrantWithoutExperience, bool Objects, bool CatchUps, bool ExperienceGuard, int WorldObjects, int PlayerObjects, int RunningCatchUps, int QueueLimit, int GuardedIds, ulong ExperienceDropped, ulong ExperienceWithheld, ulong CatchUpGrants, string Reason)`
- `CatchUpGrants { get; init; } -> ulong` — Grants catch-ups applied since the start.
- `CatchUps { get; init; } -> bool` — Catch-ups work (`Knowledge.CatchUp`).
- `ExperienceDropped { get; init; } -> ulong` — XP entries taken out by grants and catch-ups without XP since the start.
- `ExperienceGuard { get; init; } -> bool` — The experience guard works (`KnowledgeScope.WithholdExperience`).
- `ExperienceWithheld { get; init; } -> ulong` — XP entries the experience guard took out since the start.
- `GrantWithoutExperience { get; init; } -> bool` — Grants without their XP work (`KnowledgeGrantOptions.SuppressExperience`).
- `GuardedIds { get; init; } -> int` — The ids the experience guard holds, all players and mods together.
- `GuardReady { get; init; } -> bool` `0.2.42` — The experience guard takes ids now: it works (`KnowledgeShareStatus.ExperienceGuard`), and quest rewards are covered...
- `Objects { get; init; } -> bool` — The object lists work on this build (`Knowledge.Objects`; they fill once a world loads).
- `PlayerObjects { get; init; } -> int` — The player objects of the loaded world.
- `QuestExperienceWithheld { get; init; } -> ulong` — The XP the experience guard kept from quest rewards since the start (the amounts the game would have paid).
- `QuestRewardGuard { get; init; } -> bool` — The experience guard also covers quest rewards on this build: the XP the game pays when a journal quest is finished...
- `QueueLimit { get; init; } -> int` — The knowledge operations a step may hold in all (the game's queue less a margin: 2016 of 2048).
- `Reason { get; init; } -> string` — Why a part is off; empty when all is on.
- `RunningCatchUps { get; init; } -> int` — Catch-ups that are not final.
- `WithheldEvents { get; init; } -> bool` `0.2.45` — The experience guard reports what it withholds: each time it keeps XP from a player, `ExperienceWithheldEvent` says...
- `WorldObjects { get; init; } -> int` — The world objects of the loaded world.

## KnowledgeState — One id in one map, read at `KnowledgeState.Step`.
- `KnowledgeState()`
- `KnowledgeState(EntityId Target, uint Id, uint Value, KnowledgeType Type, bool Present, byte NewMask, ulong Step)`
- `HasFlag(int flag) -> bool` — For a Flags object: true when flag number `flag` (0 to 31) is set.
- `Id { get; init; } -> uint` — The knowledge id.
- `IsSet { get; } -> bool` — True when the value is not 0.
- `NewMask { get; init; } -> byte` — The game's "new" markers (bits 32 to 39 of the state); 0xff for an id without an entry.
- `Present { get; init; } -> bool` — The map has an entry (it can hold 0 after a revoke).
- `Step { get; init; } -> ulong` — The server-world step of the read.
- `Target { get; init; } -> EntityId` — 0 = the world map, else the player.
- `Type { get; init; } -> KnowledgeType` — The object's type in this target (Bool, Counter or Flags, from the game build's objects as `Knowledge.Info` and...
- `TypeReason { get; init; } -> string` `0.2.42` — Why `KnowledgeState.Type` is `KnowledgeType.Unknown` (this game build has no object of this target with the id, its...
- `Value { get; init; } -> uint` — Bool 0/1, Counter n, Flags mask; 0 = not set.

## KnowledgeStatus — What kiln.knowledge can do on this build, and its counters.
- `KnowledgeStatus(bool Knowledge, bool Changes, bool Journal, bool Npc, bool Dialogue, bool ClientInput, bool Program, bool World, int WorldObjects, int PlayerObjects, int WorldEntries, int Players, int Npcs, int Quests, int Queries, int Pending, ulong Submitted, ulong Applied, ulong Failed, ulong ChangesSeen, ulong ClientOps, ulong ClientVetoed, ulong DialogueEvents, ulong DialogueHeld, ulong DialogueDropped, int QueueMax, string Reason, bool Applying = false)`
- `Applied { get; init; } -> ulong` — The number of requests the game applied.
- `Applying { get; init; } -> bool` — The game's knowledge update has run in this world (the world runs and the save's knowledge is in the maps).
- `Changes { get; init; } -> bool` — The in-step apply works: revoke, set, ordered grants and change events (feature `quests.changes`).
- `ChangesSeen { get; init; } -> ulong` — The number of change events produced.
- `ClientInput { get; init; } -> bool` — The hold on knowledge that clients send works (feature `quests.client_input`).
- `ClientOps { get; init; } -> ulong` — The number of knowledge operations clients sent.
- `ClientVetoed { get; init; } -> ulong` — The number of those operations that were dropped by the client veto.
- `Dialogue { get; init; } -> bool` — Dialogue events and holds work (feature `quests.dialogue`).
- `DialogueDropped { get; init; } -> ulong` — The number of held dialogue knowledge operations that were dropped.
- `DialogueEvents { get; init; } -> ulong` — The number of dialogue events seen.
- `DialogueHeld { get; init; } -> ulong` — The number of dialogue lines whose knowledge was held for a check.
- `Failed { get; init; } -> ulong` — The number of requests that failed.
- `Journal { get; init; } -> bool` — The journal and the query evaluator work (feature `quests.journal`).
- `Knowledge { get; init; } -> bool` — Reads and grants work (feature `quests.knowledge`).
- `Npc { get; init; } -> bool` — The NPC registry's unlock states can be read (feature `quests.npc`).
- `Npcs { get; init; } -> int` — The number of NPCs in the catalog.
- `Pending { get; init; } -> int` — The number of requests waiting for the next apply.
- `PlayerObjects { get; init; } -> int` — The number of static player objects.
- `Players { get; init; } -> int` — The number of player maps loaded now.
- `Program { get; init; } -> bool` — Kiln's knowledge program runs.
- `Queries { get; init; } -> int` — The number of named queries in the catalog.
- `Quests { get; init; } -> int` — The number of quests in the catalog.
- `QueueMax { get; init; } -> int` — The most entries seen in the game's knowledge trigger queue at an apply.
- `Reason { get; init; } -> string` — Why a part is off; empty when all is on.
- `Submitted { get; init; } -> ulong` — The number of requests submitted.
- `World { get; init; } -> bool` — A server world with a knowledge registry exists.
- `WorldEntries { get; init; } -> int` — The number of entries in the world map now.
- `WorldObjects { get; init; } -> int` — The number of static world objects.

## KnowledgeType — The game's knowledge types.
enum: Bool, Counter, Flags, Unknown `0.2.42`, None

## KnowledgeValue `0.2.41` — One id and the least value a catch-up raises it to (`Knowledge.CatchUp`): Bool 1, a Counter's count, a Flags mask.
- `KnowledgeValue()`
- `KnowledgeValue(uint Id, uint Value)`
- `Id { get; init; } -> uint` — The knowledge id (a player object).
- `Value { get; init; } -> uint` — The least value.

## LocalJournal `1.0.0` — The journal as this client sees it: on a joined client (and a hosting one) the game keeps its own copy of the knowledge its journal shows, and these read it through...
- `static Available { get; } -> bool` — True when kiln.knowledge has these reads (0.2.0-dev.33.17 or later).
- `const MaxQueries = 4096 -> int` — The former limit of 4096 queries per watch.
- `static Watch(IEnumerable<KnowledgeQuery> queries, KnowledgeMode mode = KnowledgeMode.Shared, string? displayName = null) -> LocalJournalWatch` — Starts reading `queries` from the client's journal.

## LocalJournalReading `1.0.0` — One read of a `LocalJournalWatch`: a state per query, in the order the queries were given, all from one pass (never half old, half new).
- `DisplayName { get; } -> string` — The watch's name (`LocalJournalWatch.DisplayName`).
- `IsMet(int index) -> bool` — True when the query at `index` is `LocalJournalState.Met`.
- `KnowledgeVersion { get; } -> uint` — The client knowledge copy's version the states were read at (0 before the first read).
- `MetCount { get; } -> int` — How many states are `LocalJournalState.Met`.
- `Queries { get; } -> IReadOnlyList<KnowledgeQuery>` — The watch's queries, in the same order as `LocalJournalReading.States`.
- `Reason { get; } -> string?` — Why the states are not ready, in plain words; null when `LocalJournalReading.Status` is `LocalJournalStatus.Ready`.
- `Revision { get; } -> ulong` — Moves whenever a state changes (the first read included), and when the states go back to `LocalJournalState.Unknown`...
- `States { get; } -> IReadOnlyList<LocalJournalState>` — One state per query, in the watch's order.
- `Status { get; } -> LocalJournalStatus` — Where the watch stood at this read.
- `this[int index] { get; } -> LocalJournalState` — The state of the query at `index`.

## LocalJournalState `1.0.0` — One query's state in a `LocalJournalWatch`.
enum: Unknown, Unmet, Met

## LocalJournalStatus `1.0.0` — Where a `LocalJournalWatch` stands.
enum: Off, NoWorld, Reading, Ready

## LocalJournalWatch `1.0.0` — A list of requirements the client keeps reading from its own journal (`LocalJournal.Watch`).
- `DisplayName { get; } -> string` — The name the mod gave the watch (or "Journal watch (n queries)"); shown in logs.
- `Dispose() -> void` — Stops the reads.
- `IsDisposed { get; } -> bool` — True once `LocalJournalWatch.Dispose` ran.
- `Mode { get; } -> KnowledgeMode` — How the queries read knowledge that has a world object and a player twin.
- `Queries { get; } -> IReadOnlyList<KnowledgeQuery>` — The queries, in the order the states come back.
- `Read() -> LocalJournalReading` — The states now, with the status and revision they belong to.
- `Revision { get; } -> ulong` — The current `LocalJournalReading.Revision` without copying the states (cheap enough to poll every frame): read again...
- `Status { get; } -> LocalJournalStatus` — The current status without copying the states.

## LocalNpcDialogue `1.0.0` — Client-side read-only snapshot of loaded NPCs' eligible dialogue options and quest conversations (kiln#435).
- `static Available { get; } -> bool` — True when `kiln.knowledge` exposes the 1.0 client NPC dialogue snapshot entry points.
- `const Capability = "quests.local_npc_dialogue" -> string` — Capability name reported when the client symbols for this API are resolved.
- `static Changed -> Action<ulong>?` — Raised on the client tick thread whenever `LocalNpcDialogue.Revision` moves, carrying the new revision.
- `static LoadedNpcs() -> IReadOnlyList<EntityId>` — Client entity ids of every NPC currently held in the game's dialogue record map on this client (bounded by loaded...
- `static Read(EntityId npc) -> LocalNpcDialogueSnapshot` — Reads a complete dialogue snapshot for `npc` (client entity id) in one call.
- `static Revision { get; } -> ulong` — Cheap monotonic revision number (0 before the first snapshot pass).
- `static Status { get; } -> LocalNpcDialogueStatus` — Aggregate readiness of the client NPC dialogue snapshot.

## LocalNpcDialogueHint `1.0.0` — The game's dialogue overhead or option hint kind (`uiHintType`).
enum: None, Hint, Attention, MainQuest

## LocalNpcDialogueOption `1.0.0` — One currently eligible dialogue option on a loaded NPC.
- `DisplayName { get; } -> string` — Short display label for logs (never null).
- `Heard { get; } -> bool?` — Whether the local character has already heard this option (checked in both Shared and Personal scopes, matching the...
- `Hint { get; } -> LocalNpcDialogueHint` — Live hint kind shown by the game right now (`LocalNpcDialogueHint.None` once heard).
- `IsQuestRelated { get; } -> bool` — True when game data ties this option (via its requirement query, its knowledge unlock operations, or its own heard...
- `OptionId { get; } -> uint` — The option's id (`NpcDialogOptionResourceBase.optionId`).
- `QuestIds { get; } -> IReadOnlyList<uint>` — Sorted distinct `JournalQuestResource.entryId` values whose steps reference this option's knowledge or queries...
- `StaticHint { get; } -> LocalNpcDialogueHint?` — Static `uiHintType` authored in the NPC's dialogue template; null if the template data was not indexed.

## LocalNpcDialogueSnapshot `1.0.0` — Read-only dialogue snapshot for one NPC on the client, captured in one call without opening any menu or marking any topic as heard.
- `DataIndexed { get; } -> bool` — True when journal, named-query, and template data were indexed to compute `LocalNpcDialogueOption.QuestIds`.
- `DisplayName { get; } -> string` — Short label for logs (never null).
- `EligibleHintMask { get; } -> byte` — Bitmask of live hint kinds present in `LocalNpcDialogueSnapshot.Options` (`1 << (int)hint`).
- `HasQuestConversation { get; } -> bool` — True when at least one eligible option is tied to a journal quest in game data.
- `HasUnheardQuestConversation { get; } -> bool` — True when at least one quest-related eligible option has not been heard yet.
- `IsFlame { get; } -> bool` — True when the NPC record represents a Flame entity.
- `IsReady { get; } -> bool` — True when `LocalNpcDialogueSnapshot.Status` is `LocalNpcDialogueStatus.Ready`.
- `KnowledgeVersion { get; } -> uint` — Client knowledge copy version at which this snapshot was taken.
- `Npc { get; } -> EntityId` — The client entity id that was read.
- `Options { get; } -> IReadOnlyList<LocalNpcDialogueOption>` — Currently eligible dialogue options on this NPC (empty unless `LocalNpcDialogueSnapshot.IsReady`).
- `OverheadHint { get; } -> LocalNpcDialogueHint` — Strongest overhead hint kind computed by the game across eligible priority greetings and options.
- `Reason { get; } -> string?` — Plain-English reason when `LocalNpcDialogueSnapshot.Status` is not `LocalNpcDialogueStatus.Ready`; null when ready.
- `Revision { get; } -> ulong` — Monotonic snapshot revision; moves only when loaded NPC dialogue state or world/character state changes.
- `Status { get; } -> LocalNpcDialogueStatus` — Whether the snapshot is ready, unknown (loading / out of range / gone), in no world, or off.
- `StrongestOptionHint { get; } -> LocalNpcDialogueHint` — Strongest live `LocalNpcDialogueOption.Hint` among `LocalNpcDialogueSnapshot.Options`.

## LocalNpcDialogueStatus `1.0.0` — Availability of a `LocalNpcDialogueSnapshot`.
enum: Off, NoWorld, Unknown, Ready

## NativeComputed — A knowledge object the engine keeps for what a line's one knowledge check cannot say.
- `NativeComputed(string Mod, uint Id, string Kind, string Target, string Node, int Index, uint Gate, uint Heard)`
- `Gate { get; init; } -> uint` — The knowledge id of the node's gate: the condition is false until it is set.
- `Heard { get; init; } -> uint` — The knowledge id of the line's "heard" object: the condition is false once it is set (a `once` topic).
- `Id { get; init; } -> uint` — The knowledge id of the object.
- `Index { get; init; } -> int` — The option's or greeting's index; -1 when it has none.
- `Kind { get; init; } -> string` — What it stands for: "if" (an option), "greeting", "available" (a quest with requirements) or "ready" (a hand-in).
- `Mod { get; init; } -> string` — The id of the mod that defined it.
- `Node { get; init; } -> string` — The node id, for an option; empty otherwise.
- `Npc { get; init; } -> string` `0.2.30` — The NPC (the mod's npcs key) whose line it is: the condition is asked about him (`QuestContext.NpcTemplate`); empty...
- `Target { get; init; } -> string` — What it belongs to: the dialogue id ("if", "greeting"), the quest id ("available") or `quest.step` ("ready").

## NativeGuideInfo `1.0.0` — A journal guide the boot build made for the game's journal.
- `NativeGuideInfo(string Mod, string Id, string FullId, string Kind, string Scope, uint EntryId, uint CategoryId, string Unlock, uint UnlockId, IReadOnlyList<NativeGuidePageInfo> Pages)`
- `CategoryId { get; init; } -> uint` — The lore category tag id; 0 for tutorials or uncategorized lore.
- `EntryId { get; init; } -> uint` — The guide's deterministic `JournalCollectionResource.entryId`.
- `FullId { get; init; } -> string` — The guide's full id, `<mod>:<id>`.
- `Id { get; init; } -> string` — The guide's id within its mod.
- `Kind { get; init; } -> string` — The guide's kind as text: tutorial or lore.
- `Mod { get; init; } -> string` — The id of the mod that defined it.
- `Pages { get; init; } -> IReadOnlyList<NativeGuidePageInfo>` — The guide's pages, in order.
- `Scope { get; init; } -> string` — The guide's scope as text: player or world.
- `Unlock { get; init; } -> string` — The guide's unlock mode as text: start, code or knowledge.
- `UnlockId { get; init; } -> uint` — The knowledge or query id backing the guide's unlock; 0 when visible from start.

## NativeGuidePageInfo `1.0.0` — One page of a guide the boot build made for the game's journal.
- `NativeGuidePageInfo(string Id, uint EntryId, string Unlock, uint UnlockId)`
- `EntryId { get; init; } -> uint` — The page's deterministic `JournalEntryResource.entryId`.
- `Id { get; init; } -> string` — The page's id within its guide.
- `Unlock { get; init; } -> string` — The page's unlock mode as text: inherit, start, code or knowledge.
- `UnlockId { get; init; } -> uint` — The knowledge or query id backing the page's unlock; 0 when inherited or visible from start.

## NativeIds — Ids of a mod's native quests, dialogue lines and knowledge objects: FNV-1a-32 of a UUIDv5 of `<mod>:<kind>:<name>`.
- `static Derive(string mod, string kind, string name) -> Guid` — The derived GUID (game byte order = `Guid.ToByteArray`).
- `static Fnv(Guid g) -> uint` — FNV-1a-32 over a GUID's bytes: the game's id of an item, recipe, NPC or loca tag with that GUID.
- `static Guide(string mod, string id) -> uint` `1.0.0` — A journal guide's entry id (`JournalCollectionResource.entryId`).
- `static GuideCategory(string mod, string id) -> uint` `1.0.0` — A custom lore category's tag id (`JournalCollectionResource.loreCategory`).
- `static GuidePage(string mod, string guide, string page) -> uint` `1.0.0` — A journal guide page's entry id (`JournalEntryResource.entryId`).
- `static Knowledge(string mod, string name) -> uint` — A knowledge object the mod declared in `knowledge` (or the generated ones: `q.<quest>.active`, ...).
- `static Line(string mod, string dialogue, string node, int option) -> uint` — A native dialogue line: `<dialogue>.<node>.<option>` (its id is its "heard" knowledge).

## NativeLineInfo — A line in the game's menu.
- `NativeLineInfo(string Mod, string Dialogue, string Npc, string Node, int Option, uint Line, string Auto = "")`
- `Auto { get; init; } -> string` — A topic Kiln made for a giver without a dialogue ("start:quest", "advance:quest.step"); empty for a line from a...
- `Dialogue { get; init; } -> string` — The dialogue's id.
- `Line { get; init; } -> uint` — The game's dialogue line id (also its "heard" knowledge id).
- `Mod { get; init; } -> string` — The id of the mod that defined it.
- `Node { get; init; } -> string` — The id of the node the option is in.
- `Npc { get; init; } -> string` — The NPC the line is for.
- `Option { get; init; } -> int` — The option's index in the node.

## NativeMarkerInfo — A map marker the boot build made for a step.
- `NativeMarkerInfo(string Mod, string Quest, string Step, string Template, Guid Guid, WorldPosition? At)`
- `At { get; init; } -> WorldPosition?` — The marker's fixed position; null when it is moved to the step's place at run time.
- `Guid { get; init; } -> Guid` — The marker's GUID.
- `Mod { get; init; } -> string` — The id of the mod that defined it.
- `Quest { get; init; } -> string` — The quest's id.
- `Step { get; init; } -> string` — The step's id.
- `Template { get; init; } -> string` — The marker's template name.

## NativeModInfo — What the boot build made for one mod.
- `NativeModInfo(string Id, bool Ok, IReadOnlyDictionary<string, uint> Knowledge, IReadOnlyList<NativeQuestInfo> Quests, IReadOnlyList<NativeLineInfo> Lines, IReadOnlyList<NativeNpcInfo> Npcs, IReadOnlyList<NativeMarkerInfo> Markers, IReadOnlyList<string> Errors, IReadOnlyList<NativeComputed> Computed)`
- `Computed { get; init; } -> IReadOnlyList<NativeComputed>` — The knowledge objects the engine keeps for conditions one knowledge check cannot say.
- `Errors { get; init; } -> IReadOnlyList<string>` — Why the mod's data was not built, as text lines.
- `Guides { get; init; } -> IReadOnlyList<NativeGuideInfo>` `1.0.0` — The journal guides built for the game's journal.
- `Id { get; init; } -> string` — The mod's id.
- `Knowledge { get; init; } -> IReadOnlyDictionary<string, uint>` — The mod's own knowledge objects: name to knowledge id.
- `Lines { get; init; } -> IReadOnlyList<NativeLineInfo>` — The lines built for the game's menu.
- `Markers { get; init; } -> IReadOnlyList<NativeMarkerInfo>` — The map markers built.
- `Npcs { get; init; } -> IReadOnlyList<NativeNpcInfo>` — The NPCs built or changed.
- `Ok { get; init; } -> bool` — The mod's native data was built.
- `Quests { get; init; } -> IReadOnlyList<NativeQuestInfo>` — The quests built for the game's journal.

## NativeNpcInfo — An NPC the boot build made or changed.
- `NativeNpcInfo(string Mod, string Id, string FullId, string Template, Guid Guid, bool IsClone, uint NpcId, bool Roster, uint Unlock, NativePlacement? Place, string Dialogue, string SummonItem)`
- `Dialogue { get; init; } -> string` — The id of the dialogue it opens; empty when none.
- `FullId { get; init; } -> string` — The NPC's full id, `<mod>:<id>`.
- `Guid { get; init; } -> Guid` — The NPC's GUID (a clone's own).
- `Id { get; init; } -> string` — The NPC's id within its mod.
- `IsClone { get; init; } -> bool` — The NPC is a new one: a copy of its template under its own GUID.
- `Mod { get; init; } -> string` — The id of the mod that defined it.
- `NpcId { get; init; } -> uint` — The game's NPC id; 0 when the NPC has none.
- `Place { get; init; } -> NativePlacement?` — Where the NPC is put in the world; null when the mod does not place it.
- `Roster { get; init; } -> bool` — The NPC is an entry of the game's NPC roster.
- `SummonItem { get; init; } -> string` — The NPC's summon item (a GUID or an item name); empty when none.
- `Template { get; init; } -> string` — The template name of the entity (of a clone: the base).
- `Unlock { get; init; } -> uint` — The knowledge id of the NPC's unlock; 0 when none.

## NativePlacement — Where an NPC is put in the world.
- `NativePlacement(QuestPlace Spec, float Yaw, bool Once, bool? Unlock)`
- `Once { get; init; } -> bool` — Place the NPC only once (JSON `once`).
- `Spec { get; init; } -> QuestPlace` — Where to look for the spot (the same keys as a step's site).
- `Unlock { get; init; } -> bool?` — True: grant the game NPC's unlock first.
- `Yaw { get; init; } -> float` — The facing to place the NPC with.

## NativeQuestInfo — A quest the boot build made for the game's journal.
- `NativeQuestInfo(string Mod, string Id, string FullId, string Scope, uint EntryId, uint Started, uint Active, uint Done, IReadOnlyList<NativeStepInfo> Steps)`
- `Active { get; init; } -> uint` — The knowledge id of the quest's "active" object.
- `Done { get; init; } -> uint` — The knowledge id of the quest's "done" object.
- `EntryId { get; init; } -> uint` — The quest's journal entry id (also its "rewarded" knowledge).
- `FullId { get; init; } -> string` — The quest's full id, `<mod>:<id>`.
- `Id { get; init; } -> string` — The quest's id within its mod.
- `Mod { get; init; } -> string` — The id of the mod that defined it.
- `Scope { get; init; } -> string` — The quest's scope as text: player, party or world.
- `Started { get; init; } -> uint` — The knowledge id of the quest's "started" object.
- `Steps { get; init; } -> IReadOnlyList<NativeStepInfo>` — The quest's steps, in order.

## NativeQuests — What was built at boot from the mods' quests/*.json, and the run-time glue.
- `static Counters { get; } -> (ulong Mirrored, ulong Lines, ulong Placed)` — Mirrored knowledge changes, dialogue options run, NPCs and markers placed.
- `static GetClientRosterWorld() -> RosterWorldResult` `0.2.4` — This process's client world as a token for `NativeQuests.GetClientUnlock` and `NativeQuests.GetRosterBudget`; as...
- `static GetClientUnlock(uint npcId, CapacityWorldToken clientWorld) -> NpcUnlockResult` `0.2.4` — The unlock state of `npcId` in the client world `clientWorld` names; as `NativeQuests.GetUnlock`.
- `static GetRosterBudget(CapacityWorldToken world) -> CapacityQueryResult` `0.2.4` — The roster entries of the world `world` names: `CapacityInfo.Capacity` 64, or 128 where Kiln's second page is...
- `static GetServerRosterWorld() -> RosterWorldResult` `0.2.4` — This process's server world (a dedicated server's, or a hosting client's) as a token for `NativeQuests.GetUnlock`...
- `static GetUnlock(uint npcId, CapacityWorldToken serverWorld) -> NpcUnlockResult` `0.2.4` — The unlock state of the roster entry `npcId` in the server world `serverWorld` names, from the snapshot of that...
- `static Guide(string fullId) -> NativeGuideInfo?` `1.0.0` — A journal guide the boot build made, by full id (`<mod>:<id>`); null when there is none.
- `static Holds(NativeComputed c, QuestHolder holder) -> bool` — What the engine says now of a line's computed knowledge, for a holder (`NativeModInfo.Computed`).
- `static KnowledgeId(string mod, string name) -> uint?` — A mod's native object by name ("met_ilse", "q.lost_letter.active"); null when the build does not have it.
- `static ManifestJson { get; } -> string` — The manifest as the service wrote it (JSON).
- `static Mod(string id) -> NativeModInfo?` — A mod's native data by mod id; null when the mod has none.
- `static Mods { get; } -> IReadOnlyList<NativeModInfo>` — Every mod with native data (a mod with errors is listed with Ok = false and built nothing).
- `static Npc(string fullId) -> NativeNpcInfo?` — An NPC the boot build made or changed, by full id; null when there is none.
- `static Quest(string fullId) -> NativeQuestInfo?` — A quest the boot build made, by full id (`<mod>:<id>`); null when there is none.
- `static Resync(QuestHolder holder, bool quiet = false) -> void` — Writes a holder's knowledge again from the engine's records: every quest, what differs.
- `const RosterPage = 64 -> int` `0.2.4` — The roster's maximum the game's own value allows: 64 entries, the game's included.
- `static ShownByGame(QuestDefinition q) -> bool` — The game's journal shows this quest: it says native and the boot build made it.
- `static Start() -> void` — Starts the mirror, the dialogue options and the placement (the engine calls this; idempotent).
- `static Wanted(string fullQuestId, QuestHolder holder) -> IReadOnlyList<NativeWanted>` — What the game's knowledge should hold for a holder in a quest, as the engine sees it now.

## NativeStepInfo — A step's knowledge objects (the engine mirrors the step's state into them).
- `NativeStepInfo(string Id, uint Visible, uint Active, uint Done, uint Count = 0, int Total = 0, uint Ready = 0)`
- `Active { get; init; } -> uint` — The knowledge id of the step's "active" object: the step is the current one.
- `Count { get; init; } -> uint` — The knowledge id of the counter its journal line shows; 0 when the step has no counter.
- `Done { get; init; } -> uint` — The knowledge id of the step's "done" object.
- `Id { get; init; } -> string` — The step's id.
- `Ready { get; init; } -> uint` — The knowledge id of a hand-in step's "ready" object (the player holds the items); 0 when the step is not a hand-in.
- `Total { get; init; } -> int` — What the counter counts up to (0: none).
- `Visible { get; init; } -> uint` — The knowledge id of the step's "visible" object: the journal shows the step.

## NativeWanted — A knowledge value the engine's state asks for.
- `NativeWanted()`
- `NativeWanted(string Name, uint Id, uint Value)`
- `Id { get; init; } -> uint` — The knowledge id.
- `Name { get; init; } -> string` — The knowledge object's name.
- `Value { get; init; } -> uint` — The value wanted.

## NpcCopies `0.2.63` — Independent slots created by `Quests.DefineNpcCopies`.
- `Capacity { get; } -> int` — Number of distinct copies declared at boot.
- `DisplayName { get; } -> string` — The source template's readable name.
- `Id { get; } -> string` — Mod and group ID, separated by a colon.
- `List() -> IReadOnlyList<NpcCopy>` — List this group's live copies in stable slot order.
- `Remove(int slot) -> bool` — Remove the current copy in a zero-based slot.
- `Spawn(int count, WorldPosition at, float wanderRadius, float yawDegrees = 0) -> NpcCopyResult` — Place copies at a ground point in the first free slots.

## NpcCopy `0.2.63` — A snapshot of a villager in a group.
- `DisplayName { get; } -> string` — A label for this copy.
- `Entity { get; } -> EntityId` — Current server entity.
- `Position { get; } -> WorldPosition` — Spawn position on placement, current position on a subsequent list.
- `Slot { get; } -> int` — Zero-based slot in the group.
- `Template { get; } -> Guid` — The unique clone, distinct from the source and every other slot.
- `WanderRadius { get; } -> float?` — Requested roaming radius on placement, saved override on a list.

## NpcCopyResult `0.2.63` — A placement may succeed for only part of a group.
- `Copies { get; } -> IReadOnlyList<NpcCopy>` — Only the copies created by this call, including a partial success.
- `Ok { get; } -> bool` — The game accepted the entire request.
- `Reason { get; } -> string?` — First refusal, or null on success.

## NpcUnlockResult `0.2.4` — One roster entry's unlock state in one world's snapshot.
- `NpcUnlockResult(bool Ok, string? Reason, uint NpcId, bool? Unlocked, ushort? KnowledgeVersion, CapacityWorldToken World, ulong SnapshotRevision)`
- `KnowledgeVersion { get; init; } -> ushort?` — The engine's knowledge version the snapshot was computed at; null when not `Ok`.
- `NpcId { get; init; } -> uint` — The NpcId asked for (FNV-1a-32 of the NPC template's GUID).
- `Ok { get; init; } -> bool` — True when the snapshot answered: `Unlocked` and `KnowledgeVersion` are set.
- `Reason { get; init; } -> string?` — Null when `Ok`; else `WorldEnded` (the token's world stopped, or another world of that kind runs now), `NotReady`...
- `SnapshotRevision { get; init; } -> ulong` — kiln.knowledge's revision of that snapshot (it rises whenever a published roster answer changes).
- `Unlocked { get; init; } -> bool?` — The game's unlock state of the entry; null when not `Ok`.
- `World { get; init; } -> CapacityWorldToken` — The world the request named, also when it failed.

## Obelisk — An Ancient Obelisk (reading one reveals its region's shrines).
- `Obelisk(string Id, string Region, WorldPosition? Position, ProgressFact Reading)`
- `Id { get; init; } -> string` — Lower-case, from the game's achievement name (`wetlands_obelisk_above_fog_read`).
- `Position { get; init; } -> WorldPosition?` — Where it is; null when it is not known.
- `ReadBy(Player player) -> bool?` — Whether this character read it (tick thread; null when it cannot be read).
- `Reading { get; init; } -> ProgressFact` — The fact that a character read it.
- `Region { get; init; } -> string` — The region, from the game's achievement name.

## ProgressFact — A fact as the game stores it: a requirement (a knowledge id compared to a value, or a named query) and where it lives.
- `ProgressFact(KnowledgeQuery Query, ProgressScope Scope)`
- `Holds(EntityId target) -> bool?` — For the world (`target` None) or a player in game.
- `Holds(Player player) -> bool?` — For a player in game, as `ProgressFact.Holds`.
- `Id { get; } -> uint` — The knowledge id (or the named query's id).
- `Query { get; init; } -> KnowledgeQuery` — The requirement as the game stores it: a knowledge object compared to a value, or a named query.
- `Scope { get; init; } -> ProgressScope` — Where the game keeps the fact: the world, each character, or both.

## ProgressScope — Where the game keeps a fact.
enum: World, Character, Both

## QuestAction — A reward or side effect (a quest's rewards and hooks, a conversation option's `do`).
- `At { get; set; } -> WorldPosition?` — Spawn, teleport, waypoint: the place.
- `BindNpc { get; set; } -> string?` — Spawn: the entity becomes this NPC of `npcs` (see `Quests.BindNpc`).
- `Clear { get; set; } -> bool` — Waypoint: true clears it.
- `static Code(Func<QuestActionContext, Task> run) -> QuestAction` — A call action: runs `run` as the owning mod.
- `Count { get; set; } -> int` — Items, spawned entities, or a signal's amount.
- `Exact { get; set; } -> bool` — Spawn: exactly at the place given.
- `static Experience(uint amount) -> QuestAction` — An experience action: `amount` experience.
- `Force { get; set; } -> bool` — Force an advance past unfinished objectives.
- `static GrantKnowledge(string name, string? target = null) -> QuestAction` — A knowledge action: sets the game knowledge `name`.
- `static Item(string item, int count = 1) -> QuestAction` — A give action: `count` of `item` to the holder.
- `Kind { get; init; } -> QuestActionKind` — What this action does.
- `Name { get; set; } -> string?` — Item, knowledge name, quest id, "quest.step", template, dialogue, signal or action name.
- `Node { get; set; } -> string?` — Talk: the node to open at.
- `Offset { get; set; } -> WorldPosition?` — Spawn, teleport, waypoint: an offset in metres from the player, instead of `QuestAction.At`.
- `Run { get; set; } -> Func<QuestActionContext, Task>?` — Call, C#: the code to run.
- `Tag { get; set; } -> string?` — Spawn: the Kiln.Spawn tag.
- `Target { get; set; } -> string?` — Knowledge, revoke: "world" or "player"; default: the player's object if the id has one, else the world's.
- `Text { get; set; } -> UiText?` — Chat, toast: the line to send.
- `ToastKind { get; set; } -> string?` — Toast: info, success, warning, error.
- `Transient { get; set; } -> bool` — Spawn: never written to the save.
- `Value { get; set; } -> uint` — Xp: the amount.
- `Yaw { get; set; } -> double` — Spawn: the entity's facing in degrees about the up axis.

## QuestActionContext — What an action runs for.
- `QuestActionContext(QuestHolder Holder, QuestDefinition? Quest, EntityId Npc, string ModId)`
- `Holder { get; init; } -> QuestHolder` — Whom the action runs for (a player, a character, or the world).
- `ModId { get; init; } -> string` — The id of the mod that defined the action.
- `Npc { get; init; } -> EntityId` — The NPC entity involved; `EntityId.None` when there is none.
- `NpcId { get; } -> uint` `0.2.30` — The game's NpcId of `QuestActionContext.NpcTemplate` (FNV-1a-32 of its GUID: `Villager.NpcId`, `SurvivorId`); 0 when...
- `NpcTemplate { get; init; } -> Guid` `0.2.30` — The template of the NPC involved (the one talked to, for a dialogue option; a clone's own GUID); `Guid.Empty` when...
- `Player { get; } -> Player?` — The holder's player in game; null when the holder has no entity or kiln.players is unavailable.
- `Quest { get; init; } -> QuestDefinition?` — The quest the action belongs to; null outside a quest (for example a dialogue option).

## QuestActionKind — What a `QuestAction` does.
enum: Give, Take, Xp, Knowledge, Revoke, Start, Complete, Fail, Advance, Reset, Spawn, Despawn, Teleport, Chat, Toast, Waypoint, Talk, Signal, Call

## QuestBook — Everything one holder has done: one per character (per world) and one for the world.
- `Quests { get; set; } -> Dictionary<string, QuestRecord>` — Quest full id -> its record.
- `Revision { get; set; } -> long` — +1 per change.
- `Tracked { get; set; } -> string?` — Old saves' tracked quest.

## QuestCancelableEvent — Base of the quest events that fire before a change.
- `Holder { get; } -> QuestHolder` — Whose state changes.
- `Player { get; } -> Player?` — The player in game (null for the world, offline and synthetic holders).
- `Quest { get; } -> QuestDefinition` — The quest the change is for.

## QuestCompletedEvent — A quest is about to complete (its last step's objectives are done; before that step's `onDone` actions and the rewards).

## QuestCondition — A condition on a holder, checked on the server: a quest's `requires`, an option's `if`.
- `Children { get; set; } -> List<QuestCondition>` — All, Any, Not: the conditions it combines.
- `Count { get; set; } -> int` — Level: at least this level.
- `static HasItem(string item, int count = 1) -> QuestCondition` — Holds when the holder's inventory has at least `count` of `item`.
- `static HasKnowledge(string name) -> QuestCondition` — Holds while the game's knowledge `name` holds.
- `Is { get; set; } -> string?` — Quest: locked, available, active, done, failed.
- `Kind { get; init; } -> QuestConditionKind` — What this condition tests.
- `static Level(int level) -> QuestCondition` — Holds when the holder is at least `level`.
- `Name { get; set; } -> string?` — Knowledge name, quest id, "quest.step", item, or predicate name.
- `Predicate { get; set; } -> Func<QuestContext, bool>?` — Predicate, C#: the function that decides.
- `static Quest(string quest, string state) -> QuestCondition` — Holds when quest `quest` is in `state` (locked, available, active, done, failed or started).
- `static QuestStep(string questDotStep, string state) -> QuestCondition` — Holds when step `questDotStep` (written `quest.step`) is in `state` (pending, active or done).
- `static When(Func<QuestContext, bool> predicate) -> QuestCondition` — Holds when `predicate` returns true.

## QuestConditionKind — What a `QuestCondition` tests.
enum: Knowledge, Level, Quest, Step, Item, All, Any, Not, Predicate

## QuestContext — What a condition or a custom objective is asked about.
- `QuestContext(QuestHolder Holder, QuestDefinition? Quest, EntityId Npc, string ModId)`
- `Holder { get; init; } -> QuestHolder` — Whose state is asked about (a player, a character, or the world).
- `ModId { get; init; } -> string` — The id of the mod whose definition is asked.
- `Npc { get; init; } -> EntityId` — The NPC entity being talked to; `EntityId.None` when there is none.
- `NpcId { get; } -> uint` `0.2.30` — The game's NpcId of `QuestContext.NpcTemplate`: FNV-1a-32 of its GUID, the id of `Villager.NpcId` and `SurvivorId`...
- `NpcTemplate { get; init; } -> Guid` `0.2.30` — The template of the NPC being talked to (a clone's own GUID), so one condition can serve every NPC that shares a...
- `Player { get; } -> Player?` — The holder's player in game; null when the holder has no entity or kiln.players is unavailable.
- `Quest { get; init; } -> QuestDefinition?` — The quest being checked; null outside a quest (for example a dialogue option).

## QuestDefinition — A quest chain: steps that run in order, each with one or more objectives.
- `Abandonable { get; set; } -> bool` — Players may give it up (never a world quest; default true).
- `Auto { get; set; } -> bool` — Starts by itself as soon as it is available (a world quest when the world runs, a player quest while the player is...
- `Description { get; set; } -> UiText?` — A longer description of the quest.
- `FullId { get; } -> string` — `<modId>:<id>`.
- `Giver { get; set; } -> string?` — The NPC who offers it (an id of the same mod's `npcs`, or `mod:npc`).
- `Hidden { get; set; } -> bool` — Not listed until it is active.
- `Id { get; init; } -> string` — Letters, digits, '_' and '-'.
- `Journal { get; set; } -> QuestJournalMode` — Where the quest is shown: the game's own journal (the default) or chat lines.
- `Main { get; set; } -> bool` — Marks it as a main quest (JSON `main`): the game's journal entry gets its main-quest flag.
- `ModId { get; } -> string` — The mod that defined it.
- `Name { get; set; } -> UiText` — The quest's name in the journal.
- `OnFail { get; set; } -> List<QuestAction>` — Actions that run when the quest fails.
- `OnStart { get; set; } -> List<QuestAction>` — Actions that run when the quest starts.
- `PartyRadius { get; set; } -> double` — For a `QuestScope.Party` quest: the radius in metres within which players share credit (default 60).
- `Priority { get; set; } -> int?` — The game's journal: its place in the list (the game uses 40..100; default 50).
- `Repeatable { get; set; } -> bool` — Can be started again after it is done.
- `Requires { get; set; } -> List<QuestCondition>` — Conditions that must all hold before the quest can start.
- `Retryable { get; set; } -> bool` — Can be started again after it failed or was abandoned (default true).
- `Rewards { get; set; } -> List<QuestAction>` — Actions that run when the quest is completed (items, experience, knowledge...).
- `Scope { get; set; } -> QuestScope` — Who owns the quest's progress (default `QuestScope.Player`).
- `Source { get; set; } -> string?` — The game's journal: the portrait (keen::QuestSourceType: None, Flame, Blacksmith, Alchemist, ...).
- `Step(string id) -> QuestStep?` — The step with this id (case-sensitive); null when there is none.
- `Steps { get; set; } -> List<QuestStep>` — The steps, in order.

## QuestEngineStatus — What the engine holds and has done.
- `QuestEngineStatus(bool Started, bool ServerSide, int Quests, int Dialogues, int Npcs, int Conversations, int Errors, ulong Transitions, ulong Actions, ulong ActionFailures, bool Waypoints, IReadOnlyList<string> LoadErrors)`
- `ActionFailures { get; init; } -> ulong` — The number of those actions that failed.
- `Actions { get; init; } -> ulong` — The number of actions run since the engine started.
- `Channel { get; } -> bool` — Always false: the channel kiln.quests is gone with Kiln's journal and windows.
- `Conversations { get; init; } -> int` — The number of chat conversations open now.
- `Dialogues { get; init; } -> int` — The number of dialogue definitions held.
- `Errors { get; init; } -> int` — The number of load errors (see `LoadErrors`).
- `LoadErrors { get; init; } -> IReadOnlyList<string>` — The load errors as text lines.
- `Npcs { get; init; } -> int` — The number of NPC definitions held.
- `Quests { get; init; } -> int` — The number of quest definitions held.
- `ServerSide { get; init; } -> bool` — This process runs the quests: a dedicated server, or a client hosting a world while it runs.
- `Started { get; init; } -> bool` — The engine has started (`Quests.EnsureStarted` ran).
- `Transitions { get; init; } -> ulong` — The number of quest state changes since the engine started.
- `Waypoints { get; init; } -> bool` — The player-waypoint writer (kiln.questmark) is loaded and its program runs in this world, so waypoints can be set.

## QuestEntry — One quest as a character stands in it.
- `QuestEntry(string Id, string? Name, QuestKind Kind, QuestStatus Status, int Step, int Steps, string? StepId, uint NameTag, JournalQuest? Journal, QuestDefinition? Definition)`
- `Active { get; } -> bool` — True when the quest is `QuestStatus.Active`.
- `Definition { get; init; } -> QuestDefinition?` — The definition of a Kiln quest; null for a vanilla quest.
- `DisplayName { get; } -> string` `0.2.32` — The quest's name for players, never null or empty (since 0.2.0-dev.31.35).
- `DisplayNameIn(string? language) -> string` `0.2.32` — The quest's name in `language` ("de-de"; null or "" for the game's text language), as `QuestEntry.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `QuestEntry.DisplayName` comes from (`DisplayNameSource.Mod` for a Kiln quest).
- `Done { get; } -> bool` — True when the quest is `QuestStatus.Done`.
- `Id { get; init; } -> string` — Vanilla: `quest:0x<entryId>`; Kiln: the quest's full id `<mod>:<id>`.
- `Journal { get; init; } -> JournalQuest?` — The game's journal data for a vanilla quest; null for a Kiln quest.
- `Kind { get; init; } -> QuestKind` — Whether this is a quest of the game's journal or one a mod defined.
- `Name { get; init; } -> string?` — A readable name: vanilla quests the game's named query behind them (`NPC_Alchemist_Hint01_HAS_Shelter_Journal`; null...
- `NameTag { get; init; } -> uint` — Vanilla: the loca tag of the quest's title (the catalog's text).
- `Status { get; init; } -> QuestStatus` — Vanilla quests are Locked (not started), Active or Done; the game has no failed state.
- `Step { get; init; } -> int` — The current step (0-based; the last step when done); -1 when not started.
- `StepId { get; init; } -> string?` — The current step's id: a Kiln quest's step id, or `step<n>` (1-based) for a vanilla quest; null when it has none.
- `Steps { get; init; } -> int` — The number of steps the quest has.

## QuestFailedEvent — A quest is about to fail.
- `Reason { get; } -> string` — Why it fails (may be empty).

## QuestHolder — Who owns a quest's state: a character on this world (the game's own key: account + CharacterId), or the world.
- `QuestHolder()`
- `QuestHolder(string Key, ulong Account, EntityId Entity)`
- `Account { get; init; } -> ulong` — The Steam or account id (where the data was filed before characters); 0 for the world and for a session holder.
- `Character { get; init; } -> CharacterKey` — The character whose book this is; none for the world, synthetic holders and builds without character ids.
- `Entity { get; init; } -> EntityId` — The player's entity while in game; none when offline, for the world, and for synthetic holders.
- `static explicit operator PlayerRef(QuestHolder holder) -> PlayerRef` — This holder as a `PlayerRef`.
- `IsNone { get; } -> bool` — True for the default value (no key): no holder at all.
- `IsWorld { get; } -> bool` — True for `QuestHolder.World`.
- `Key { get; init; } -> string` — "world", "character:\<account>.\<id>", "player:\<account>" (a synthetic holder, an offline account, or a build...
- `static Of(EntityId player) -> QuestHolder` — The holder of a player in game.
- `static Of(Player p) -> QuestHolder` — The holder of a player in game: keyed by their character when the game gives one, else by their account, else by...
- `static OfAccount(ulong account) -> QuestHolder` — A player known only by their account (offline): the character they last played in this world, or the account's book...
- `static OfCharacter(CharacterKey character, ulong legacyAccount = 0) -> QuestHolder` — A character, online or not.
- `static Parse(string who) -> QuestHolder` — "world", "synthetic:\<name>", or the name or entity number of a player in game.
- `static Synthetic(string name) -> QuestHolder` — A holder without an entity for tests and tools: its state is saved like a player's, it has no position or inventory...
- `static World { get; } -> QuestHolder` — The holder of the world's own state: what world-scope quests use.

## QuestJournalMode — Where a quest is shown (JSON `journal`).
enum: Chat, Native

## QuestKind — Whose engine a quest belongs to.
enum: Vanilla, Kiln
