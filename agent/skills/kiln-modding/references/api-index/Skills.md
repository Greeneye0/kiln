# Skills (Kiln.Skills)

## ClientSkillAction `0.2.37` — What one client skill request asks the server for (kiln_client_skill_input.h's `KILN_SKILL_INPUT_*` ops).
enum: Unlock, Unlearn, ResetAll

## ClientSkillLink `0.2.22` — One link of the client's skill tree (`ClientSkills.Links`).
- `ClientSkillLink()`
- `ClientSkillLink(uint Id, uint From, uint To, bool Bidirectional)`
- `Bidirectional { get; init; } -> bool` — It works both ways.
- `From { get; init; } -> uint` — The node it leads from.
- `Id { get; init; } -> uint` — The link's id.
- `To { get; init; } -> uint` — The node it leads to.

## ClientSkillNode `0.2.22` — One node of the client's skill tree and the local player's level of it (`ClientSkills.Nodes`).
- `ClientSkillNode()`
- `ClientSkillNode(uint Id, int Index, SkillNodeType Type, int ClassAlignment, int Cost, int MaxLevel, int Level, bool Unlocked, bool Shadow, float UiX, float UiY, int Incoming, int Outgoing)`
- `ClassAlignment { get; init; } -> int` — 0 Warrior, 1 Mage, 2 Ranger, 3 Neutral.
- `Cost { get; init; } -> int` — Skill points (per level for a node with levels).
- `DisplayName { get; } -> string` `0.2.32` — The name players see for the node, as `SkillNode.DisplayName`: the game's text in the game's text language, else the...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `ClientSkillNode.DisplayName` comes from.
- `Id { get; init; } -> uint` — The node's id (the game's SkillNodeId, as `SkillNode.Id`).
- `Incoming { get; init; } -> int` — Links into it.
- `Index { get; init; } -> int` — Its tree index.
- `Level { get; init; } -> int` — The local player's level: 0 locked, 1 for a plain node, up to `MaxLevel`.
- `MaxLevel { get; init; } -> int` — 0: one unlock; else levels 1..MaxLevel.
- `Outgoing { get; init; } -> int` — Links out of it.
- `Shadow { get; init; } -> bool` — A shadow node past the game's caps (its state is Kiln's table, as the server sent it).
- `Spent { get; } -> int` — What its levels cost now: `ClientSkillNode.Cost` times `ClientSkillNode.Level`.
- `Type { get; init; } -> SkillNodeType` — What kind of node it is.
- `UiX { get; init; } -> float` — Its x position on the game's skill screen.
- `UiY { get; init; } -> float` — Its y position on the game's skill screen.
- `Unlocked { get; init; } -> bool` — The player has it (`Level` above 0).

## ClientSkillPoints `0.2.22` — The local player's skill points as the client's skill screen has them (`ClientSkills.Points`).
- `ClientSkillPoints()`
- `ClientSkillPoints(EntityId Player, int Total, int Spent, int Available, int UnlockedNodes, int TreeNodes, ulong Step, TimeSpan Age)`
- `Age { get; init; } -> TimeSpan` — Since the copy was taken.
- `Available { get; init; } -> int` — Left to spend: `Total` minus `Spent`, at least 0 (the screen's "available").
- `Player { get; init; } -> EntityId` — The local player.
- `Spent { get; init; } -> int` — Spent on unlocked nodes, shadow nodes included.
- `Step { get; init; } -> ulong` — The client world's step of the copy.
- `Total { get; init; } -> int` — Skill points in all (from the level and the skill-point knowledge, as the server counts them).
- `TreeNodes { get; init; } -> int` — Nodes in the client's tree.
- `UnlockedNodes { get; init; } -> int` — Nodes with a level above 0.

## ClientSkillRefusal `0.2.37` — Why a client skill request was refused (`ClientSkillRequestResult.Refusal`).
enum: None, Busy, Stale, ModUnloaded, Rejected

## ClientSkillRequest `0.2.37` — One queued client skill request (`ClientSkills.Unlock`).
- `Action { get; } -> ClientSkillAction` — What it asks for.
- `Cancel() -> bool` — Cancels the request while it is still queued (the mod's latest).
- `ConfirmedByHost { get; } -> bool` — True only when the hosted server confirmed this request's version and its state is `ClientSkillRequestState.Consumed`.
- `Id { get; } -> uint` — kiln.client.skill_input's id of the request; never 0.
- `IsFinal { get; } -> bool` — True once `ClientSkillRequest.State` is final (`ClientSkillRequestState.Consumed` or later), or...
- `Messages { get; } -> int` — Distinct input observation steps since writing, not a count of delivered network messages.
- `Node { get; } -> uint` — The node (0 for `ClientSkillAction.ResetAll`).
- `State { get; } -> ClientSkillRequestState` — Where the request is now, read from kiln.client.skill_input.
- `Version { get; } -> uint` — The input version Kiln wrote (0 before `ClientSkillRequestState.Sent`): what the server compares with the last one...

## ClientSkillRequestResult `0.2.37` — The answer of `ClientSkills.Unlock`, `ClientSkills.Unlearn` or `ClientSkills.ResetAll`.
- `ClientSkillRequestResult(bool Ok, string? Reason, ClientSkillRefusal Refusal, ClientSkillRequest? Request)`
- `Ok { get; init; } -> bool` — True when the request was queued.
- `Reason { get; init; } -> string?` — Why not; null when queued.
- `Refusal { get; init; } -> ClientSkillRefusal` — Why not, as a value; `ClientSkillRefusal.None` when queued.
- `Request { get; init; } -> ClientSkillRequest?` — The queued request; null when refused.

## ClientSkillRequestState `0.2.37` — Where a client skill request is (`ClientSkillRequest.State`).
enum: Unknown, Queued, Sent, Consumed, Applied, Delivered, Superseded, TimedOut, Cancelled

## ClientSkills `0.2.22` — The local player's skill tree as the game client itself holds it: the tree's layout (every node, its position on the skill screen, its links), the player's unlocked...
- `static Available { get; } -> bool` — The view works here now (a game client whose build qualifies the screen data, nothing faulted).
- `static CanRequest { get; } -> bool` `0.2.37` — True when `ClientSkills.Unlock`, `ClientSkills.Unlearn` and `ClientSkills.ResetAll` work here: a game client...
- `const Capability = "skills.client_view" -> string` — The capability row: the client's skill tree can be read here (sigdb feature, since 0.2.0-dev.31.13, mod API 0.2.22).
- `static Find(uint id) -> ClientSkillNode?` — The node with this id in the client's tree, or null.
- `static Links { get; } -> IReadOnlyList<ClientSkillLink>` — Every link of the client's tree (node ids; bidirectional links work both ways).
- `static Nodes { get; } -> IReadOnlyList<ClientSkillNode>` — Every node of the client's tree by tree index, with the local player's level of it: the tree's layout and the...
- `static Points { get; } -> ClientSkillPoints?` — The local player's skill points and counts; null before the first copy (no local player, the tree not loaded, or the...
- `const RequestCapability = "client.skill_input" -> string` `0.2.37` — The capability row of `ClientSkills.Unlock`, `ClientSkills.Unlearn` and `ClientSkills.ResetAll`: a game client whose...
- `const RequestHoldMessages = 60 -> int` `0.2.37` — Base observation grace in steps: a host waits ten times this before a request ends unconfirmed...
- `const RequestQueueMilliseconds = 10000 -> int` `0.2.37` — A request still queued after this many milliseconds ends `ClientSkillRequestState.TimedOut`.
- `static ResetAll() -> ClientSkillRequestResult` `0.2.37` — Asks the server to reset the local player's whole tree, as the Flame Altar's reskill does: Runes for the points...
- `static Unlearn(uint node) -> ClientSkillRequestResult` `0.2.37` — Asks the server to unlearn `node` for the local player, as the respec tree does: the server pays the node's Runes...
- `static Unlock(uint node) -> ClientSkillRequestResult` `0.2.37` — Asks the server to unlock `node` for the local player, exactly as the game's skill screen does: through the player's...
- `static Unlocked { get; } -> IReadOnlyList<ClientSkillNode>` — The nodes the local player has (level above 0), by tree index.

## GameNodeDefinition — A node for the game's own skill tree (drawn by the game's skill-tree screen, unlocked with the game's skill points, effects run by the game).
- `Amount { get; init; } -> double?` `0.2.56` — The amount of the node's effect (its `0x0a0c87e7` config: +n of `GameNodeDefinition.Attribute`, a passive's share).
- `Attribute { get; init; } -> Guid?` `0.2.56` — The attribute the node raises, by the attribute's GUID (kiln#236).
- `Class { get; init; } -> string?` — "Warrior", "Mage", "Ranger" or "Neutral" (default: the like node's).
- `Color { get; init; } -> Color?` `0.2.62` — The node's colour on the SKILLS page (kiln#283, row `SkillTreeCanvas.NodeColorsCapability`): its glow, idle and lit...
- `Configs { get; init; } -> IReadOnlyDictionary<uint, double>?` — Number configs of the like node to change: config id (0x...) -> value.
- `Cost { get; init; } -> int` — Skill points (per level for nodes with levels).
- `Entry { get; init; } -> bool` `0.2.56` — A mod section's start (kiln#236): it needs no link, and a player can take it as one next to a root of the game's tree.
- `From { get; init; } -> IReadOnlyList<string>` — Nodes that lead to this one ("0x\<id>" of a game node, a node GUID, or a Kiln node's `GameNodeDefinition.Name`).
- `Guid { get; init; } -> Guid` — The node's fixed GUID.
- `Icon { get; init; } -> Guid?` — A UiTexture GUID (e.g. an icon kiln.assets serves, from assets/assets.json) or null.
- `IconFile { get; init; } -> string?` — A PNG for the icon (absolute, or relative to the kiln folder); kiln.assets serves it on clients.
- `IconInactive { get; init; } -> Guid?` `1.0.0` — UiTexture GUID before learning this node.
- `IconInactiveFile { get; init; } -> string?` `1.0.0` — PNG before learning this node, with the same path rules as `GameNodeDefinition.IconFile`.
- `Id { get; } -> uint` — This node's id in the game (FNV-1a of the GUID's bytes).
- `Like { get; init; } -> string?` — A node whose effect (program, config values, tooltip values), icon and texts to copy.
- `LinkColor { get; init; } -> Color?` `0.2.63` — Tint the SKILLS page links leading to this node (`GameNodeDefinition.From`).
- `MaxLevel { get; init; } -> int?` — 0 = one unlock; 1..7 = levels (default: the like node's).
- `Name { get; init; } -> string` — A debug name (also how other Kiln nodes refer to this one).
- `Near { get; init; } -> string?` — A node to place this one near, written like the entries of `GameNodeDefinition.From`; used when...
- `Offset { get; init; } -> (float X, float Y)?` — Where to put the node relative to `GameNodeDefinition.Near`, in the game's tree units, when...
- `Pool { get; init; } -> string?` `1.0.0` — Named point pool (`GameTree.DefinePool`) that pays for this node instead of vanilla skill points, or null for the...
- `Position { get; init; } -> (float X, float Y)?` — Absolute position in the game's tree units (the game's tree spans about 1700..6500); null = near...
- `Program { get; init; } -> Guid?` — An ImpactProgram to run instead of the like node's (tools/impact, a Kiln program).
- `References { get; init; } -> IReadOnlyDictionary<uint, Guid>?` `0.2.56` — GUID configs of the effect to change (kiln#236): config id -> GUID, e.g. the AttributeReference `0x36f0ee47` of an...
- `Scales { get; init; } -> IReadOnlyDictionary<uint, double>?` — Scale factors of the like node's scaled configs.
- `Texts { get; init; } -> IReadOnlyDictionary<string, (string Name, string Description, string? PerLevel)>?` — language ("en", "de", "*") -> (name, description, perLevel).
- `To { get; init; } -> IReadOnlyList<string>` — Nodes this one leads to, written like the entries of `GameNodeDefinition.From`.
- `TooltipValues { get; init; } -> IReadOnlyList<(double PerLevel, GameNodeTooltipFormat Format)>?` `0.2.63` — One entry per `%k`, in order, in each translated description or per-level line that uses them.
- `Type { get; init; } -> string?` — "PassiveSkill" (default: the like node's), "Attribute", "ActiveSkill", or "Root" (kiln#355, since 0.2.0-dev.33.19)...
- `UnlocksAbility { get; init; } -> Guid?` — The Ability_* item the node unlocks (its activeSkillUnlockRef).

## GameNodeEdit `0.2.56` — An edit of one node of the game's own skill tree, in place (kiln#236).
- `GameNodeEdit()` — An edit of no node yet: set `GameNodeEdit.Node`.
- `GameNodeEdit(uint node)` — An edit of the game node `node`.
- `AddLinks { get; set; } -> IReadOnlyList<GameNodeRef>?` — Links to add (each one to this node; a pair linked already either way stays as it is).
- `Amount { get; set; } -> double?` — The amount of the node's effect (its `0x0a0c87e7` config: an attribute node's +n, a passive's share).
- `Attribute { get; set; } -> Guid?` — The attribute the node raises, by the attribute's GUID (its AttributeReference; e.g. Intelligence...
- `Class { get; set; } -> string?` — "Warrior", "Mage", "Ranger" or "Neutral": the node's colour on the SKILLS page.
- `Color { get; set; } -> Color?` `0.2.62` — The node's colour on the SKILLS page (kiln#283, row `SkillTreeCanvas.NodeColorsCapability`): its glow, idle and lit...
- `Configs { get; set; } -> IReadOnlyDictionary<uint, double>?` — Number configs of the node's effect (or of `GameNodeEdit.Like`'s) to change: config id (0x...) -> value.
- `Cost { get; set; } -> int?` — Skill points (per level for a node with levels), 0..65535.
- `Hidden { get; set; } -> bool?` — True: the node leaves the tree (the SKILLS page no longer draws it, its links go, the nodes after it move up one index).
- `Icon { get; set; } -> Guid?` — A UiTexture GUID for its icon.
- `IconFile { get; set; } -> string?` — A PNG for its icon (absolute, or relative to the kiln folder; a data file's: to the mod folder).
- `IconInactive { get; set; } -> Guid?` `1.0.0` — UiTexture GUID before learning this node.
- `IconInactiveFile { get; set; } -> string?` `1.0.0` — PNG before learning this node, with the same path rules as `GameNodeEdit.IconFile`.
- `Like { get; set; } -> GameNodeRef?` — Another node whose effect to take: its program, config values, tooltip values, icon and (without...
- `LinkColor { get; set; } -> Color?` `0.2.63` — Tint the links leading to this node on the SKILLS page.
- `Links { get; set; } -> IReadOnlyList<GameNodeRef>?` — The node's links in the game's tree become exactly these (each one linked to this node); an empty list cuts them all.
- `MaxLevel { get; set; } -> int?` — 0 = one unlock, 1..7 = levels.
- `Move { get; set; } -> (float X, float Y)?` — Moves it by this much (after `GameNodeEdit.Position`, and after other mods' moves).
- `Node { get; set; } -> uint` — The game node's id (`0x...`).
- `Pool { get; set; } -> string?` `1.0.0` — Named point pool (`GameTree.DefinePool`) that pays for this game node instead of vanilla skill points.
- `Position { get; set; } -> (float X, float Y)?` — Its new place, in the game's tree units (the game's tree spans about 1700..6500).
- `Program { get; set; } -> Guid?` — An ImpactProgram to run instead of the node's (tools/impact, a Kiln program).
- `References { get; set; } -> IReadOnlyDictionary<uint, Guid>?` — GUID configs of the effect to change: config id -> GUID, e.g. the AttributeReference `0x36f0ee47` of an attribute...
- `RemoveLinks { get; set; } -> IReadOnlyList<GameNodeRef>?` — Links to take away (either way).
- `Scales { get; set; } -> IReadOnlyDictionary<uint, double>?` — Scale factors of the effect's scaled configs (how much more each level gives).
- `SetAttribute(AttributeId attribute, double amount) -> GameNodeEdit` — The node raises `attribute` by `amount`: its `AttributeId.Guid` (the game's GUID, or a stand-in with the same id)...
- `SetAttribute(Guid attribute, double amount) -> GameNodeEdit` — The node raises `attribute` (its GUID, the attribute's AttributeReference) by `amount`.
- `Texts { get; set; } -> IReadOnlyDictionary<string, (string Name, string Description, string? PerLevel)>?` — language ("en", "de", "*") -> (name, description, perLevel): the node's own texts on the SKILLS page.
- `Type { get; set; } -> string?` — "PassiveSkill", "Attribute" or "ActiveSkill" (never "Root": the game never stores a root in a character's list, and...
- `UnlocksAbility { get; set; } -> Guid?` — The Ability_* item the node unlocks; `Guid.Empty`: none.

## GameNodeEditInfo `0.2.56` — An edit of a game node as kiln.skills holds it.
- `GameNodeEditInfo(uint Node, string Owner, string Source, string State, string? Error, IReadOnlyList<string> Notes, bool Hidden)`
- `DisplayName { get; } -> string` — The name players see for the node, never null or empty: the game's text of its name, else the text a mod gave it (an...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `GameNodeEditInfo.DisplayName` comes from.
- `Error { get; init; } -> string?` — Why the edit is refused; null when it is not.
- `Hidden { get; init; } -> bool` — The edit hides the node.
- `Node { get; init; } -> uint` — The game node's id.
- `Notes { get; init; } -> IReadOnlyList<string>` — Parts of it that did not apply (a link with an unknown node, a level slot short) and fields another mod's later edit...
- `Owner { get; init; } -> string` — The id of the mod that made it; empty when no mod did.
- `Source { get; init; } -> string` — `"code"`, the path of a skills file, a `"boot:..."` entry, or `"cache:<mod>"` (a code edit read back from...
- `State { get; init; } -> string` — `"defined"`, `"redefined"` (in an `GameTree.Edit` report), `"pending"` (waits for the next world), `"in-tree"`...

## GameNodeInfo — A definition as kiln.skills holds it.
- `GameNodeInfo(Guid Guid, uint Id, string Name, string Owner, string Source, string State, int Index, int LevelIndex, string? Error)`
- `DisplayName { get; } -> string` `0.2.32` — The name players see for the node, never null or empty (since 0.2.0-dev.31.35): the game's text of its name in the...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `GameNodeInfo.DisplayName` comes from.
- `Error { get; init; } -> string?` — Why the definition is refused; null when it is not.
- `Guid { get; init; } -> Guid` — The node's GUID.
- `Id { get; init; } -> uint` — The node's id in the game (FNV-1a of the GUID's bytes).
- `Index { get; init; } -> int` — The node's index in the game's tree, which is its bit in the game's unlock masks (256 and up are shadow nodes); -1...
- `LevelIndex { get; init; } -> int` — The slot of the node's level byte among the game's 100; -1 for a node without levels, one that is not in a tree, and...
- `Name { get; init; } -> string` — The node's debug name.
- `Owner { get; init; } -> string` — The id of the mod that defined it; empty when no mod did.
- `Source { get; init; } -> string` — Where the definition came from: `"code"` for `GameTree.Define` and `GameTree.DefineJson`; otherwise how kiln.skills...
- `State { get; init; } -> string` — `"defined"`, `"redefined"` (in a `GameTree.Define` report), `"pending"` (waits for the next world), `"in-tree"`...

## GameNodeRef `0.2.56` — A node of the game's skill tree as an edit or a definition names it: a game node's id (`0x81d8b64f`), the same written `"0x81d8b64f"`, a node's GUID, or a Kiln node's...
- `GameNodeRef()`
- `GameNodeRef(string Value)`
- `DisplayName { get; } -> string` — The name players see for the node, never null or empty: the game's text of its name, else the text a mod gave it...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `GameNodeRef.DisplayName` comes from.
- `Id { get; } -> uint?` — The node's id when the reference names one directly ("0x..." or a GUID); null for a Kiln node's name.
- `static implicit operator GameNodeRef(Guid guid) -> GameNodeRef` — A node by its GUID (its id is FNV-1a of the GUID's bytes).
- `static implicit operator GameNodeRef(string value) -> GameNodeRef` — "0x\<id>", a GUID's text or a Kiln node's name.
- `static implicit operator GameNodeRef(uint id) -> GameNodeRef` — A game node by its 32-bit id.
- `Value { get; init; } -> string` — The reference as kiln.skills reads it.

## GameNodeRefusedMessage `1.0.0` — Server to client on `kiln:skills` v1: a game-tree unlock was refused (pre-unlock event or insufficient named pool points).
- `GameNodeRefusedMessage(uint Node, string Reason)`
- `Node { get; init; } -> uint` — The game-tree node id that was refused.
- `Reason { get; init; } -> string` — The player-facing refusal message.

## GameNodesRefundedEvent — A player joined with a skill tree the game would have reset whole, and Kiln took out only what the game's own check would refuse: nodes the tree does not know (a mod...
- `Nodes { get; } -> IReadOnlyList<(uint Id, int Level)>` — The node ids, each with the levels taken back: all of them when the node left the tree, 1 or more of them when it is...
- `Player { get; } -> EntityId` — The player (None when Kiln could not tell which player it was).
- `Step { get; } -> ulong` — The server world's step the removal happened in; 0 when unknown.

## GameNodeTooltipFormat `0.2.63` — How a `%k` on a game-tree node is displayed.
enum: Integer, Percent

## GameNodeUnlockingEvent `1.0.0` — A player is about to unlock a node of the game's own skill tree (or a shadow node), after reachability and point checks passed and before the unlock is applied.
- `Cost { get; } -> int` — The node's point cost for this unlock.
- `CurrentLevel { get; } -> int` — The node's level before this unlock (0 for the first unlock).
- `DisplayName { get; } -> string` — The name players see for the node, never null or empty.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `GameNodeUnlockingEvent.DisplayName` comes from.
- `IsShadow { get; } -> bool` — True when this node is stored in Kiln's shadow table rather than the game's native list.
- `MaxLevel { get; } -> int` — Maximum levels of the node (0 for a single-unlock node, 1..7 for leveled nodes).
- `NextLevel { get; } -> int` — The level the node would reach if allowed (`GameNodeUnlockingEvent.CurrentLevel` + 1).
- `NodeId { get; } -> uint` — The game-tree node id (FNV-1a of the node GUID).
- `Player { get; } -> EntityId` — The player unlocking the node.
- `Pool { get; } -> string?` — The named point pool paying for this node, or null when it uses the game's skill points.
- `Reason { get; set; } -> string` — Reason shown to the player when canceled.

## GamePoolClientEntry `1.0.0` — One pool entry sent from server to Kiln 1.0 clients on `kiln:skills` v1.
- `GamePoolClientEntry(string PoolId, string DisplayName, int Total, int Spent, string? ColorHex)`
- `ColorHex { get; init; } -> string?` — The pool's colour as text (`#RRGGBB` or `#RRGGBBAA`), or null: the pool has none.
- `DisplayName { get; init; } -> string` — The player-facing pool name (never null; falls back to `GamePoolClientEntry.PoolId`).
- `PoolId { get; init; } -> string` — The pool's identifier (never null).
- `Spent { get; init; } -> int` — The points of this pool the player has spent.
- `Total { get; init; } -> int` — The points the player has in this pool, spent ones included.

## GamePoolPoints `1.0.0` — A player's budget and spent points in one named game-tree point pool.
- `GamePoolPoints()`
- `GamePoolPoints(string PoolId, string DisplayName, int Total, int Spent, Color? Color)`
- `Available { get; } -> int` — Points still free to spend in this pool (`Math.Max(0, Total - Spent)`).
- `Color { get; init; } -> Color?` — Optional accent colour for UI display.
- `DisplayName { get; init; } -> string` — The player-facing pool name (never null; falls back to `GamePoolPoints.PoolId`).
- `OverBudget { get; } -> bool` — True when `GamePoolPoints.Spent` exceeds `GamePoolPoints.Total` (for example after a mod reduced the budget).
- `PoolId { get; init; } -> string` — The pool's identifier (never null).
- `Spent { get; init; } -> int` — Points currently spent on unlocked levels paid from this pool.
- `Total { get; init; } -> int` — Total points granted to this player in this pool.

## GamePoolsStateMessage `1.0.0` — Server to client on `kiln:skills` v1: active named point pools, their per-player budgets/spent counts, node-to-pool assignments, and the total game-point discount of...
- `GamePoolsStateMessage(List<GamePoolClientEntry> Pools, Dictionary<string, string> NodePools, int TotalDiscount)`
- `NodePools { get; init; } -> Dictionary<string, string>` — Which pool pays for a skill node: the node's key to the pool's identifier.
- `Pools { get; init; } -> List<GamePoolClientEntry>` — Every active pool with this player's points.
- `TotalDiscount { get; init; } -> int` — How many of the game's points this player saves because pools paid for levels.

## GameShadowMessage — Server to client: the local player's shadow levels.
- `GameShadowMessage(Dictionary<string, int> Levels, long Revision)`
- `Levels { get; init; } -> Dictionary<string, int>` — The player's shadow levels: `"0x<node id>"` to level.
- `Revision { get; init; } -> long` — Bridge-state marker since 0.2.0-dev.33.9 (kiln#323): 1 = server shadow-to-native bridges on, 2 = server bridges off...

## GameShadowState — A character's levels of shadow nodes (carried character data "gameShadow" of Kiln.Skills' data owner).
- `Levels { get; set; } -> Dictionary<string, int>` — "0x\<node id>" -> level.
- `Revision { get; set; } -> long` — Plus 1 for every change to `GameShadowState.Levels`.

## GameSkillPool `1.0.0` — Definition of a named point pool for game-tree nodes (`GameTree.DefinePool`).
- `Color { get; init; } -> Color?` — Optional accent colour used for this pool on the SKILLS page and hovered node badge.
- `DisplayName { get; init; } -> string` — Player-facing name shown on the SKILLS page and in refusal notices.
- `Id { get; init; } -> string` — Unique pool identifier (1..63 ASCII bytes: letters, digits, `.`, `_`, `-`, `:`), referenced by `"pool"` in...
- `TotalFor { get; init; } -> Func<EntityId, int>` — Computes a player's total point budget in this pool (for example, based on character level or mod progression).

## GameTree — Nodes in the game's own skill tree.
- `static AllPoolPoints(EntityId player) -> IReadOnlyList<GamePoolPoints>` `1.0.0` — Returns `player`'s current budget and spent points across every defined named pool.
- `static Available { get; } -> bool` — True when kiln.skills is loaded on this game build (capability `kiln.skills`), or while Kiln.Sdk's build bakes a...
- `static Define(params GameNodeDefinition[] nodes) -> IReadOnlyList<GameNodeInfo>` — Defines (or redefines) nodes as the calling mod's.
- `static DefineJson(string json) -> IReadOnlyList<GameNodeInfo>` — Defines nodes from JSON (one node object, an array, or {"nodes": [...]}), as in skills/*.json.
- `static DefinePool(GameSkillPool pool) -> void` `1.0.0` — Defines or updates a named point pool for game-tree nodes (e.g. a second skill-point currency whose per-player total...
- `static Definitions { get; } -> IReadOnlyList<GameNodeInfo>` — Every definition (all mods, files and code) with its state and tree index.
- `static Dump(bool addedOnly = false) -> string` — The server world's tree as the game holds it (JSON: nodes by index through the game's own lookup, map counts).
- `static Edit(params GameNodeEdit[] edits) -> IReadOnlyList<GameNodeEditInfo>` `0.2.56` — Edits game nodes in place as the calling mod's (kiln#236): moved, re-linked, re-costed, given levels or another...
- `static Edit(uint node, Action<GameNodeEdit> change) -> GameNodeEditInfo` `0.2.56` — Edits one game node...
- `static Edits { get; } -> IReadOnlyList<GameNodeEditInfo>` `0.2.56` — Every edit of a game node (all mods, files and code) with its state.
- `static For(GameTreeContext context) -> GameTreeLayout` `1.0.0` — Returns the pre-world layout reader and writer bound to `context` inside `Mod.OnGameTree`.
- `static GameRequest(EntityId player, int op, uint node = 0) -> bool` — Asks the game's input handler to unlock (0) / unlearn (1) a node or reset the tree (2) for a clientless server-world...
- `static GetPool(string poolId) -> GameSkillPool?` `1.0.0` — Looks up a defined named point pool by `poolId`, or null if absent.
- `static Hide(params uint[] nodes) -> IReadOnlyList<GameNodeEditInfo>` `0.2.56` — Hides game nodes: they leave the tree the next world loads (the SKILLS page draws them no more, their links go).
- `static PointsSpent(EntityId player) -> int?` — The game's own PointsSpent for a player's real components (the shadow table answers inside it).
- `static PoolOf(uint nodeId) -> string?` `1.0.0` — Returns the named point pool id assigned to `nodeId`, or null when it uses vanilla game skill points.
- `static PoolPoints(EntityId player, string poolId) -> GamePoolPoints?` `1.0.0` — Returns `player`'s current budget and spent points in `poolId`, or null when that pool is not defined.
- `static Pools { get; } -> IReadOnlyList<GameSkillPool>` `1.0.0` — All currently defined named game-tree point pools.
- `static Query(EntityId player, uint node) -> (bool Unlocked, bool Reachable)?` — The game's own IsUnlocked and Reachable for a node of a player (the shadow table answers inside them).
- `static ReadBase() -> GameTreeSnapshot` `1.0.0` — Typed snapshot of the game's base skill tree (nodes with positions, links, roots, and on a client the SKILLS page...
- `static RefreshPools(EntityId player = default(EntityId)) -> void` `1.0.0` — Recomputes named pool totals for `player` (or every in-game player when `EntityId.None`) and pushes updated totals...
- `static RemovePool(string poolId) -> bool` `1.0.0` — Removes a named point pool definition.
- `static Resource(int which, out string check) -> byte[]` — The resource kiln.skills serves (or would serve now): `which` 0 = expanded, 1 = the game's own, 2 = the copy path...
- `static SetLabels(params GameTreeLabelEdit[] labels) -> int` `1.0.0` — Sets SKILLS page spec label edits and additions from code for the calling mod (replaces earlier code labels of the...
- `static SetNodePool(uint nodeId, string? poolId) -> void` `1.0.0` — Assigns a game-tree node (game's own or Kiln/shadow) to a named point pool from code, overriding any file-level...
- `static SetShadowLevels(EntityId player, IReadOnlyDictionary<uint, int> levels) -> void` — Replaces a player's shadow levels (tick thread).
- `static ShadowEffects(EntityId player) -> IReadOnlyList<(uint Node, int Level, EntityId Impact)>` — The effect entities Kiln runs for a player's shadow nodes.
- `static ShadowLevel { get; } -> int` — The shadow table is on (nodes past the game's 256-node / 100-level caps work): 1 server side, 2 with the client's...
- `static ShadowLevels(EntityId player, int world = 0) -> IReadOnlyDictionary<uint, int>` — A player's shadow levels (server world: world 0; a joined client's local player: world 2).
- `static ShadowNodes { get; } -> IReadOnlySet<uint>` — Ids of nodes using shadow storage, including entries that may have indices below 256.
- `static Status { get; } -> GameTreeStatus?` — What kiln.skills does with the game's tree right now; null when kiln.skills is not on this build or does not answer.

## GameTreeLabelEdit `1.0.0` — An edit of one of the game's SKILLS page spec labels, or a new label for a mod section (kiln#283, kiln#389).
- `GameTreeLabelEdit()` — An empty label edit; set `GameTreeLabelEdit.Label` (to edit a game label) or `GameTreeLabelEdit.Text` and...
- `Class { get; set; } -> string?` — `"Warrior"`, `"Mage"`, `"Ranger"`, or `"Neutral"` (copies that class's label colour).
- `Color { get; set; } -> Color?` — Label colour override (`#rrggbb` or `#rrggbbaa`).
- `Direction { get; set; } -> int?` — Whole degrees around the tree's centre (`0..359`).
- `Distance { get; set; } -> float?` — Distance from the tree's centre ring (canvas units).
- `static ForGameLabel(Guid labelGuid) -> GameTreeLabelEdit` — Creates an edit targeting one of the game's own spec labels by its LocaTagReference GUID.
- `static ForGameLabel(uint tagId) -> GameTreeLabelEdit` — Creates an edit targeting one of the game's own spec labels by its 32-bit loca tag id.
- `Hidden { get; set; } -> bool?` — True to hide a game label; false to show it again.
- `Intensity { get; set; } -> float?` — Label colour intensity (the game's labels use 0.7 and 1).
- `Label { get; set; } -> string?` — The game label to edit (`"0x<tag id>"` or its GUID); null for a new label.
- `LocalizedText { get; set; } -> IReadOnlyDictionary<string, string>?` — Per-language texts (`"*"`, `"en"`, `"de"`, ...).
- `Name { get; set; } -> string?` — Key of a new label in its mod (1..96 characters; default: `GameTreeLabelEdit.Text`).
- `static NewLabel(string name, string text, (float X, float Y) position) -> GameTreeLabelEdit` — Creates a new spec label for a mod section at `position` (canvas units).
- `Position { get; set; } -> (float X, float Y)?` — Canvas position `(x, y)` in the game's tree units (mutually exclusive with...
- `Primary { get; set; } -> bool?` — Whether the label uses the page's primary fade timer.
- `Text { get; set; } -> string?` — Text shown for all languages (mutually exclusive with `GameTreeLabelEdit.LocalizedText`).

## GameTreeLayout `1.0.0` — Pre-world layout reader and writer for `Mod.OnGameTree`, obtained via `GameTree.For`.
- `AppliedEdits { get; } -> IReadOnlyList<GameNodeEditInfo>` — Edits submitted through this layout context so far.
- `AppliedLabels { get; } -> IReadOnlyList<GameTreeLabelEdit>` — Label edits submitted through this layout context so far.
- `Base { get; } -> GameTreeSnapshot` — The base skill tree as ShroudForge, EML, and other loaders left it before Kiln's edits.
- `Edit(params GameNodeEdit[] edits) -> IReadOnlyList<GameNodeEditInfo>` — Submits in-place edits of existing game nodes (not cached across starts: computed fresh each start from the live...
- `Move(uint nodeId, float dx, float dy) -> GameNodeEditInfo` — Offsets the canvas position of an existing game node by `(dx, dy)`.
- `SetLabels(params GameTreeLabelEdit[] labels) -> int` — Sets SKILLS page spec label edits and additions for this mod (replaces earlier code labels of this mod).
- `SetPosition(uint nodeId, float x, float y) -> GameNodeEditInfo` — Sets the canvas position of an existing game node (refused if this mod's own `skills/*.json` edits that node).

## GameTreeLinkSnapshot `1.0.0` — One link between two nodes in the base skill tree.
- `GameTreeLinkSnapshot()`
- `GameTreeLinkSnapshot(uint Id, uint From, uint To, bool Bidirectional)`
- `Bidirectional { get; init; } -> bool` — Whether the link is marked bidirectional in the resource.
- `From { get; init; } -> uint` — Source node id.
- `Id { get; init; } -> uint` — The 32-bit link id.
- `To { get; init; } -> uint` — Target node id.

## GameTreeNodeSnapshot `1.0.0` — One node of the game's base skill tree (as ShroudForge, EML, and other loaders left it before Kiln's own additions and edits), returned by `GameTree.ReadBase` and...
- `GameTreeNodeSnapshot(int Index, uint Id, string Type, string Class, int Cost, int MaxLevel, int LevelIndex, (float X, float Y) Position, uint NameTag, uint DescriptionTag, bool IsRoot, IReadOnlyList<uint> Incoming, IReadOnlyList<uint> Outgoing)`
- `Class { get; init; } -> string` — `"Warrior"`, `"Mage"`, `"Ranger"`, or `"Neutral"`.
- `Cost { get; init; } -> int` — Skill point cost per level.
- `DescriptionTag { get; init; } -> uint` — LocaTagId of the node's description.
- `DisplayName { get; } -> string` — Display name of the node; never null or empty.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `GameTreeNodeSnapshot.DisplayName` came from.
- `Icon { get; init; } -> Guid?` — The base node's learned picture, or null if absent.
- `IconInactive { get; init; } -> Guid?` — The base node's unlearned picture, or null if absent.
- `Id { get; init; } -> uint` — The 32-bit node id (`SkillNodeId`).
- `Incoming { get; init; } -> IReadOnlyList<uint>` — Node ids linked into this node.
- `Index { get; init; } -> int` — Zero-based index in the base resource.
- `IsRoot { get; init; } -> bool` — True when `Type` is `"Root"` (a starting point of the tree).
- `LevelIndex { get; init; } -> int` — Level slot index (0..99) when `MaxLevel` > 0, else -1.
- `MaxLevel { get; init; } -> int` — 0 for a single-unlock node, or 1..7 for leveled nodes.
- `NameTag { get; init; } -> uint` — LocaTagId of the node's display name.
- `Outgoing { get; init; } -> IReadOnlyList<uint>` — Node ids linked out of this node.
- `Position { get; init; } -> (float X, float Y)` — Canvas coordinates `(X, Y)` in the game's tree units.
- `Type { get; init; } -> string` — `"Root"`, `"Attribute"`, `"ActiveSkill"`, or `"PassiveSkill"`.

## GameTreeSnapshot `1.0.0` — Typed snapshot of the game's base skill tree (nodes with positions, links, roots/start points, and on a client the SKILLS page class labels) as ShroudForge and other...
- `FindNode(uint id) -> GameTreeNodeSnapshot?` — Looks up a node by its 32-bit id; null when absent.
- `Labels { get; } -> IReadOnlyList<SkillTreeCanvasLabel>` — SKILLS page class/spec labels currently loaded on a client (empty on a dedicated server or before the UI bundle loads).
- `Links { get; } -> IReadOnlyList<GameTreeLinkSnapshot>` — All links in the base resource.
- `Nodes { get; } -> IReadOnlyList<GameTreeNodeSnapshot>` — All nodes in index order.
- `Roots { get; } -> IReadOnlyList<uint>` — Node ids of all root (start-point) nodes in the base tree.

## GameTreeStatus — What kiln.skills does with the game's own tree right now.
- `GameTreeStatus(bool TreeExpansion, bool LoginGuard, bool GameFunctions, bool NodeTexts, int GameNodes, int GameLinks, int GameLevelMax, int Nodes, int Links, int AddedNodes, int AddedLinks, int FreeNodes, int FreeLevelSlots, int Defined, int Refused, int Pending, int WorldsServed, int Builds, ulong Refunded, string Reason, int ShadowNodes = 0, int ShadowLevel = 0)`
- `AddedLinks { get; init; } -> int` — Links Kiln added to the game's.
- `AddedNodes { get; init; } -> int` — Nodes Kiln added to the game's.
- `Builds { get; init; } -> int` — Resources Kiln has built.
- `Defined { get; init; } -> int` — Definitions known, of all mods.
- `FreeLevelSlots { get; init; } -> int` — Level slots still free of the game's 100 (a node with levels needs one).
- `FreeNodes { get; init; } -> int` — Unused native unlock slots, excluding shadow nodes from the count of used slots.
- `GameFunctions { get; init; } -> bool` — The game's own skill functions were found on this build; `GameTree.Dump` and the simulation need them.
- `GameLevelMax { get; init; } -> int` — The highest level slot (`levelIndex`) the game's own nodes use (90 on svn 1287369).
- `GameLinks { get; init; } -> int` — Links in the game's own resource.
- `GameNodes { get; init; } -> int` — Nodes in the game's own resource; 0 until the first world has read it.
- `Links { get; init; } -> int` — Links in the resource Kiln serves now.
- `LoginGuard { get; init; } -> bool` — The login guard is on: at a join, node ids the tree does not know are removed from the player's save instead of...
- `Nodes { get; init; } -> int` — Nodes in the resource Kiln serves now: the game's plus the added ones.
- `NodeTexts { get; init; } -> bool` — Node texts reach the game's text tables (needs kiln.content); without it the like node's texts show.
- `Pending { get; init; } -> int` — Definitions made after every live world read its tree; they go in at the next world.
- `Reason { get; init; } -> string` — Why something is off; empty when everything works.
- `Refunded { get; init; } -> ulong` — Node ids the login guard has removed at joins since the game started (see `GameNodesRefundedEvent`).
- `Refused { get; init; } -> int` — Definitions that are not in the tree: errors, and nodes over the game's caps while the shadow table is off.
- `ShadowLevel { get; init; } -> int` — 0 = the shadow hooks are off, 1 = on (server side), 2 = on, with the client's skill-tree screen hook as well.
- `ShadowNodes { get; init; } -> int` — Nodes using Kiln's shadow storage, including every node of a mod section even when native slots are free.
- `TreeExpansion { get; init; } -> bool` — The tree-loading hook is on, so nodes Kiln defines can enter the game's tree (sigdb feature `skills.tree_load` and...
- `WorldsServed { get; init; } -> int` — Tree loads Kiln has served.

## Skills — Kiln talent trees (and, in `GameTree`, nodes in the game's own skill tree).
- `static ActiveEffects(EntityId player) -> IReadOnlyList<(string Tree, string Node, int Level, IReadOnlyList<EntityId> Entities)>` — The effects running for a player now (diagnostics): tree/node -> level and effect entities.
- `static Available { get; } -> bool` — Always true: Kiln talent trees run in managed code and need no native service.
- `static EnsureStarted() -> void` — Starts Kiln.Skills' channel, /talents and its tick (Kiln does this at its first service tick).
- `static Find(string id) -> TalentTree?` — The registered tree with this id; null when there is none.
- `static Grant(string tree, EntityId player, int points) -> TalentPointsInfo` — Gives a player in game points of the tree's own: `Skills.Grant` with `Skills.HolderOf`.
- `static Grant(string tree, TalentHolder holder, int points) -> TalentPointsInfo` — Gives points of the tree's own (any points source; negative takes back).
- `static Has(EntityId player, string tree, string node) -> bool` — True when the player has the node (level 1 or more).
- `static HolderOf(CharacterKey character, ulong legacySteamId = 0) -> TalentHolder` — The holder of a character, online or not.
- `static HolderOf(EntityId player) -> TalentHolder` — The holder of a player entity in game: the game's character, the Steam id from kiln.players.
- `static LevelOf(string tree, string node, TalentHolder holder) -> int` — The level of a node for a character (0 = locked).
- `static LoadTrees(string? modDirectory = null) -> IReadOnlyList<TalentTree>` — Loads the "trees" of every skills/*.json in `modDirectory` (default: the calling mod's folder) and registers them as...
- `static Lock(string tree, string node, TalentHolder holder, bool force = false) -> TalentResult` — Gives one level back (the points return).
- `static Points(string tree, TalentHolder holder) -> TalentPointsInfo` — A character's points in a tree: total, spent and available.
- `static Refresh(string tree, TalentHolder holder) -> void` — Applies the player's state now (instead of at the next maintenance pass).
- `static Register(TalentTree tree) -> TalentTree` — Registers a tree as the calling mod's (it goes away when the mod unloads; players' states stay in that mod's player...
- `static Respec(string tree, TalentHolder holder, bool force = false) -> TalentResult` — Gives every point of the tree back (free).
- `static State(string tree, EntityId player) -> TalentTreeState` — A character's state in a tree, for a player in game: `Skills.State` with `Skills.HolderOf`.
- `static State(string tree, TalentHolder holder) -> TalentTreeState` — A character's state in a tree as it is now (the player need not be online).
- `static Trees { get; } -> IReadOnlyList<TalentTree>` — Every registered tree.
- `static Unlock(EntityId player, string tree, string node) -> TalentResult` — Takes a node for a player in game: `Skills.Unlock` with `Skills.HolderOf` and no force.
- `static Unlock(string tree, string node, TalentHolder holder, bool force = false) -> TalentResult` — Takes a node (one more level).

## SkillTreeCanvas `0.2.42` — The game's own skill-tree page on this client: the nodes it shows and where, highlights on them, and the game's own glide of its view.
- `static Available { get; } -> bool` — The page can be read and its view moved here now (a game client whose build Kiln measured the page on...
- `const Capability = "skills.canvas" -> string` — The capability row: the game's skill-tree page can be read and its view moved here (sigdb feature).
- `static CenterOn(Vector2 canvasPoint) -> SkillTreeCanvasResult` — Glides the open page's view to a canvas point (canvas units, the space of `SkillTreeCanvasNode.Position`).
- `static CenterOn(string displayName) -> SkillTreeCanvasResult` — Glides the open page's view to the node named `displayName` (case ignored), or to the middle of every node of that name.
- `static CenterOn(uint nodeId) -> SkillTreeCanvasResult` — Glides the open page's view to a node (the game's own glide, at the page's next draw).
- `static ClearHighlights() -> int` — Removes every highlight of the calling mod; returns how many.
- `static FindNodes(string text) -> IReadOnlyList<SkillTreeCanvasNode>` — The nodes of the open page whose `SkillTreeCanvasNode.DisplayName` contains `text` (case ignored, surrounding spaces...
- `static Highlight(IEnumerable<uint> nodeIds, SkillTreeHighlightStyle? style = null) -> SkillTreeCanvasResult` — Highlights nodes of the open page for the calling mod, all in one highlight.
- `static Highlight(string displayName, SkillTreeHighlightStyle? style = null) -> SkillTreeCanvasResult` — Highlights every node of the open page whose `SkillTreeCanvasNode.DisplayName` is `displayName` (case ignored...
- `static Highlight(uint nodeId, SkillTreeHighlightStyle? style = null) -> SkillTreeCanvasResult` — Highlights one node of the open page for the calling mod.
- `static Highlights { get; } -> IReadOnlyList<SkillTreeHighlight>` — The calling mod's active highlights.
- `static IsOpen { get; } -> bool` — The game's skill-tree page is open now (it drew in the last quarter second).
- `static Labels { get; } -> IReadOnlyList<SkillTreeCanvasLabel>` `0.2.62` — The page's spec labels as it draws them (Survivor, Beastmaster, ..., Athlete and the mods' own): the game's labels...
- `const LabelsCapability = "skills.labels" -> string` `0.2.62` — The capability row of `SkillTreeCanvas.Labels` and of the labels mods define (`"gameTree": {"labels"}`): the page's...
- `const LinkColorsCapability = "skills.link_colors" -> string` `0.2.63` — The client can tint incoming links with `GameNodeDefinition.LinkColor` or `GameNodeEdit.LinkColor`.
- `const NodeColorsCapability = "skills.node_colors" -> string` `0.2.62` — The capability row of a node's `"color"` (`GameNodeDefinition.Color`, `GameNodeEdit.Color`): the page draws a node's...
- `static Nodes { get; } -> IReadOnlyList<SkillTreeCanvasNode>` — The nodes the open page shows, with their places on the screen; empty when the page is not open.
- `static PanBy(Vector2 pixels) -> SkillTreeCanvasResult` — Moves the open page's view by client pixels (positive X shows more of the right, positive Y more of the bottom)...
- `const TooltipValuesCapability = "skills.tooltip_values" -> string` `0.2.63` — The SKILLS page can show `GameNodeDefinition.TooltipValues` at the node's current level.
- `static Unhighlight(SkillTreeHighlight highlight) -> void` — Removes a highlight (the same as `SkillTreeHighlight.Remove`).
- `static View { get; } -> SkillTreeView?` — The page's view of its last draw, or null when the page is not open (or not drawn since the first read).

## SkillTreeCanvasLabel `0.2.62` — A spec label of the game's skill-tree page (Survivor, Ranger, Wizard, ...: the class names around the tree) as the page draws it (`SkillTreeCanvas.Labels`).
- `SkillTreeCanvasLabel()`
- `SkillTreeCanvasLabel(uint TagId, uint GameTagId, Guid Label, Vector2 Position, int Direction, float Distance, Color Color, float Intensity, bool Primary, SkillTreeLabelSource Source, string? Mod)`
- `Color { get; init; } -> Color` — The colour it is drawn in (the alpha as the game's data has it).
- `Direction { get; init; } -> int` — The game's direction: whole degrees around the tree's centre.
- `DisplayName { get; } -> string` — The text players see: the game's text in the game's text language, a mod's text, else one made from its tag id.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `SkillTreeCanvasLabel.DisplayName` comes from.
- `Distance { get; init; } -> float` — The game's distance from the tree's centre ring (canvas units).
- `GameTagId { get; init; } -> uint` — A game label's own tag id (how a mod names it in `"label": "0x..."`, also after a mod gave it other text); 0 for a...
- `Intensity { get; init; } -> float` — The colour's intensity (the game's labels use 0.7 and 1).
- `Label { get; init; } -> Guid` — The LocaTagReference GUID the page draws.
- `Mod { get; init; } -> string?` — The mod that added it or changed it last; null for the game's own.
- `Position { get; init; } -> Vector2` — Its place on the page's canvas (canvas units, the space of `SkillTreeCanvasNode.Position`).
- `Primary { get; init; } -> bool` — The game's primary flag: which of the page's two opening fades it follows.
- `Source { get; init; } -> SkillTreeLabelSource` — The game's, changed by a mod, or a mod's.
- `TagId { get; init; } -> uint` — The text's loca tag id (FNV-1a-32 of `SkillTreeCanvasLabel.Label`): `Texts.Of(TagId)` is its text.

## SkillTreeCanvasNode `0.2.42` — One node of the game's skill-tree page as the page shows it (`SkillTreeCanvas.Nodes`).
- `SkillTreeCanvasNode()`
- `SkillTreeCanvasNode(uint Id, SkillNodeType Type, Vector2 Position, Vector2 Screen, bool Visible)`
- `DisplayName { get; } -> string` — The name players see for the node: the game's text in the game's text language, else the text a mod gave it (a node...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `SkillTreeCanvasNode.DisplayName` comes from.
- `Id { get; init; } -> uint` — The node's id (the game's SkillNodeId, as `ClientSkillNode.Id`).
- `Position { get; init; } -> Vector2` — Its place on the page's canvas (the node's uiPosition: canvas units, the space of `SkillTreeView.Center` and...
- `Screen { get; init; } -> Vector2` — Where it shows, client pixels (the space of Kiln's overlay); NaN where the game's UI scale is not known yet.
- `Type { get; init; } -> SkillNodeType` — What kind of node it is.
- `Visible { get; init; } -> bool` — Its centre is inside the page's view.

## SkillTreeCanvasRefusal `0.2.42` — Why a `SkillTreeCanvas` call did nothing.
enum: None, Unavailable, NotOpen, UnknownNode, NotOnClient, InvalidArgument, ModUnloaded `1.0.0`

## SkillTreeCanvasResult `0.2.42` — What a `SkillTreeCanvas` call did.
- `SkillTreeCanvasResult(SkillTreeCanvasRefusal Refusal, string? Reason, SkillTreeHighlight? Highlight = null)`
- `Highlight { get; init; } -> SkillTreeHighlight?` — The highlight a `Highlight` call made; null otherwise and on a refusal.
- `Ok { get; } -> bool` — It was done.
- `Reason { get; init; } -> string?` — Why it did nothing, in words for logs and players; null when it was done.
- `Refusal { get; init; } -> SkillTreeCanvasRefusal` — Why it did nothing; `SkillTreeCanvasRefusal.None` when it was done.

## SkillTreeHighlight `0.2.42` — A highlight on nodes of the game's skill-tree page, made by `SkillTreeCanvas.Highlight`.
- `Dispose() -> void` — The same as `SkillTreeHighlight.Remove`.
- `IsActive { get; } -> bool` — It still shows whenever the page is open (not removed, not ended).
- `Nodes { get; } -> IReadOnlyList<uint>` — The node ids it is on.
- `Remove() -> void` — Takes it off the page.
- `Style { get; set; } -> SkillTreeHighlightStyle` — Its look; set it to change the look in place.

## SkillTreeHighlightShape `0.2.42` — How a highlight looks.
enum: Ring, Disc, Square

## SkillTreeHighlightStyle `0.2.42` — A highlight's look and life.
- `SkillTreeHighlightStyle(Color Color, SkillTreeHighlightShape Shape = SkillTreeHighlightShape.Ring, float Size = 1, bool Pulse = true, float Thickness = 3, TimeSpan? Duration = null)`
- `Color { get; init; } -> Color` — Its colour (the alpha is its strongest opacity).
- `static Default { get; } -> SkillTreeHighlightStyle` — A gold pulsing ring (the colour of the game's own highlights).
- `Duration { get; init; } -> TimeSpan?` — It ends by itself after this long (fading out in its last 0.6 seconds); null: it stays until removed, its mod...
- `Pulse { get; init; } -> bool` — It pulses (1.2 seconds a beat) instead of staying even.
- `Shape { get; init; } -> SkillTreeHighlightShape` — Its shape.
- `Size { get; init; } -> float` — Its size as a factor of Kiln's node size (1: a little larger than a node at the page's zoom).
- `Thickness { get; init; } -> float` — The line's width of a ring or square, in client pixels at the game's UI scale 1.

## SkillTreeLabelSource `0.2.62` — Where a `SkillTreeCanvasLabel` comes from.
enum: Game, ChangedByMod, Mod

## SkillTreeView `0.2.42` — The game's skill-tree page's view as one frame showed it (`SkillTreeCanvas.View`).
- `SkillTreeView(float Zoom, Vector2 Center, UiRect Visible, float PixelsPerCanvasUnit, long AgeMilliseconds)`
- `AgeMilliseconds { get; init; } -> long` — How old the copy was when it was read.
- `CanvasToScreen(Vector2 canvas) -> Vector2` — The client pixel where a canvas point shows (it may be outside `SkillTreeView.Visible`); NaN where the game's UI...
- `Center { get; init; } -> Vector2` — The canvas point at the view's middle, canvas units.
- `PixelsPerCanvasUnit { get; init; } -> float` — Client pixels per canvas unit at this zoom (0 where the scale is not known).
- `ScreenToCanvas(Vector2 pixel) -> Vector2` — The canvas point under a client pixel; NaN where the game's UI scale is not known yet.
- `Visible { get; init; } -> UiRect` — Where the view shows, client pixels (empty where the game's UI scale is not known yet).
- `Zoom { get; init; } -> float` — The page's zoom: game UI units per canvas unit (larger is closer).

## TalentAttributes — The AttributeReference GUIDs the game's attribute nodes use (from its SkillTreeResource, svn 1287369; the names were matched in the lab through each attribute...
- `static readonly Constitution -> Guid` — The game's AttributeReference GUID for Constitution.
- `static readonly Dexterity -> Guid` — The game's AttributeReference GUID for Dexterity.
- `static readonly Endurance -> Guid` — The game's AttributeReference GUID for Endurance.
- `static readonly Intelligence -> Guid` — The game's AttributeReference GUID for Intelligence.
- `static NameOf(Guid g) -> string` — The attribute's name ("Strength", "Constitution", "Intelligence", "Spirit", "Dexterity" or "Endurance") for one of...
- `static readonly Spirit -> Guid` — The game's AttributeReference GUID for Spirit.
- `static readonly Strength -> Guid` — The game's AttributeReference GUID for Strength.

## TalentChange — One change of a player's tree, as `TalentTree.OnChanged` and `TalentChangedEvent` report it.
- `TalentChange(TalentTree Tree, TalentHolder Holder, TalentChangeKind Kind, string? Node, int OldLevel, int NewLevel, int Points)`
- `Holder { get; init; } -> TalentHolder` — The character whose tree changed.
- `Kind { get; init; } -> TalentChangeKind` — What happened.
- `NewLevel { get; init; } -> int` — The node's level after; 0 for a respec and for a grant.
- `Node { get; init; } -> string?` — The id of the node that changed; null for `TalentChangeKind.Respec` and `TalentChangeKind.Grant`.
- `OldLevel { get; init; } -> int` — The node's level before; for a respec, the sum of all levels given back; 0 for a grant.
- `Points { get; init; } -> int` — The character's points still available in the tree after the change.
- `Tree { get; init; } -> TalentTree` — The tree that changed.

## TalentChangedEvent — A player's tree changed (after the effects were applied).
- `Change { get; } -> TalentChange` — What changed.

## TalentChangeKind — What changed in a player's tree.
enum: Unlock, Lock, Respec, Grant, Reset

## TalentContext — Passed to callbacks and effects (server, tick thread).
- `Holder { get; } -> TalentHolder` — The character the effect applies to.
- `Level { get; } -> int` — The level being applied (or the one being removed).
- `Node { get; } -> TalentNode` — The node whose effect runs.
- `Player { get; } -> EntityId` — The player's entity (the holder's `TalentHolder.Entity`).
- `State { get; set; } -> object?` — Anything the effect wants to keep until its remove (per player and node).
- `Tree { get; } -> TalentTree` — The tree the node belongs to.

## TalentEffect — What a node does while it is unlocked.
- `static Ability(string abilityId) -> TalentEffect` — A Kiln.Abilities ability (id) that only players with this node can cast.
- `static Attribute(Guid attribute, int amountPerLevel = 1) -> TalentEffect` — The game's own attribute-node program (the "+1 Strength" kind of node) with `amountPerLevel` x level of `attribute`...
- `static Buff(Guid buff, double refreshSeconds = 30) -> TalentEffect` — A buff (a game buff's or a kiln.gamedata buff clone's GUID) kept on the player: applied for `refreshSeconds` + 5 s...
- `static Buff(string buff, double refreshSeconds = 30) -> TalentEffect` — A buff by name: a buff clone's name ("MyMod_Frost") or "0x\<buff id>", resolved through kiln.gamedata when it is...
- `static Callback(Action<TalentContext> apply, Action<TalentContext>? remove = null) -> TalentEffect` — Code (server, tick thread): `apply` at unlock / join / level change, `remove` before a level change, at lock...
- `static GameNode(uint nodeId) -> TalentEffect` — What a node of the game's own tree does, run for this player (its program with that node's config values, as the...
- `static LevelledProgram(Guid program, string levelConfig, IReadOnlyDictionary<string, object>? configs = null) -> TalentEffect` — `TalentEffect.Program`, with the node's level in a float config: `levelConfig` (a config id "0x...", or a variable's...
- `static Program(Guid program, IReadOnlyDictionary<string, object>? configs = null) -> TalentEffect` — Any Impact program kept running on the player (root = the player) with config values.

## TalentHolder — A character as a tree sees it: the game's character (the save key: `TalentHolder.Character`), the Steam id, and the player entity while in game.
- `TalentHolder()`
- `TalentHolder(ulong SteamId, EntityId Entity)`
- `Character { get; init; } -> CharacterKey` — The character whose unlocks these are; none when only the Steam id is known.
- `Entity { get; init; } -> EntityId` — The player entity while the player is in game; none for an offline holder.
- `static explicit operator PlayerRef(TalentHolder holder) -> PlayerRef` — This holder as a `PlayerRef`.
- `SteamId { get; init; } -> ulong` — The player's Steam id; 0 when it is not known.

## TalentNode — A node of a `TalentTree`.
- `Column { get; init; } -> int` — Grid position (column, row from the top-left).
- `Cost { get; init; } -> int` — Points per level.
- `Description { get; init; } -> UiText?` — A text for the node's tooltip and detail panel.
- `Effects { get; init; } -> IReadOnlyList<TalentEffect>` — What the node does while it is unlocked.
- `Icon { get; init; } -> string?` — A PNG, relative to the tree's mod folder (client).
- `Id { get; init; } -> string` — Unique in the tree; the save key.
- `LevelRequired { get; init; } -> int` — The character level needed (0 = none).
- `ListEffects { get; init; } -> bool` — The tooltip lists what `TalentNode.Effects` do under the description.
- `MaxLevel { get; init; } -> int` — Levels (1 = a single unlock).
- `Name { get; init; } -> UiText` — The node's name: on its button, in its tooltip and in the detail panel of the tree's screen.
- `PointsSpentRequired { get; init; } -> int` — Points spent in this tree before this node can be taken (tiers).
- `RequireAll { get; init; } -> bool` — True: every node in `TalentNode.Requires` must be unlocked.
- `Requires { get; init; } -> IReadOnlyList<string>` — Nodes of the same tree that lead here: any one of them unlocked (all, with `TalentNode.RequireAll`).
- `Row { get; init; } -> int` — Grid row, counted from the top (0 to 31).

## TalentPoints — Where a tree's points come from.
- `static Custom(Func<TalentHolder, int> total) -> TalentPoints` — Code decides the total (server, tick thread); spent points are subtracted.
- `static Own(int start = 0, int perLevel = 1) -> TalentPoints` — The tree's own currency: `start` + `perLevel` x (character level - 1) + what code granted (`Skills.Grant`).
- `static ShareOfGame(double share) -> TalentPoints` — A share of the game's skill points: floor(`share` x the game's skill-point total) + granted.

## TalentPointsInfo — A character's points in one tree.
- `TalentPointsInfo()`
- `TalentPointsInfo(int Total, int Spent, int Available)`
- `Available { get; init; } -> int` — `Total` minus `Spent`.
- `Spent { get; init; } -> int` — Points in unlocked levels: each node's cost times its level.
- `Total { get; init; } -> int` — All the points the tree gives the character: its points source plus what code granted.

## TalentRequest — Client to server: `TalentRequest.Op` 0 = state, 1 = unlock, 2 = lock, 3 = respec.
- `TalentRequest(int Op, string Tree, string Node)`
- `Node { get; init; } -> string` — The id of the node for an unlock or lock; not read for the other operations.
- `Op { get; init; } -> int` — 0 = state, 1 = unlock, 2 = lock, 3 = respec.
- `Tree { get; init; } -> string` — The id of the tree.

## TalentResult — The answer of an unlock / lock / respec / grant.
- `TalentResult(bool Ok, string Reason, int Level, TalentPointsInfo Points)`
- `Level { get; init; } -> int` — The node's level after the call (a refusal: the level it stayed at); 0 for a respec and for an unknown node.
- `Ok { get; init; } -> bool` — True when the action happened.
- `Points { get; init; } -> TalentPointsInfo` — The character's points in the tree after the call.
- `Reason { get; init; } -> string` — Why it was refused; empty when `Ok`.

## TalentStateMessage — Server to client: a player's state in one tree.
- `TalentStateMessage(string Tree, int Total, int Spent, int Available, Dictionary<string, int> Levels, bool Ok, string Message, long Revision, int CharacterLevel)`
- `Available { get; init; } -> int` — Points still free (`TalentPointsInfo.Available`).
- `CharacterLevel { get; init; } -> int` — The character level the server saw last (`TalentTreeState.LastLevel`).
- `Levels { get; init; } -> Dictionary<string, int>` — Node id to level; a locked node is absent.
- `Message { get; init; } -> string` — A text for the player: the refusal or error; empty when there is none.
- `Ok { get; init; } -> bool` — False when the request was refused or failed; `Message` says why, and a Kiln client shows it as a toast.
- `Revision { get; init; } -> long` — The count of changes to the character's state in this tree (`TalentTreeState.Revision`: plus 1 per change).
- `Spent { get; init; } -> int` — Points in unlocked levels (`TalentPointsInfo.Spent`).
- `Total { get; init; } -> int` — All the points the tree gives the character (`TalentPointsInfo.Total`).
- `Tree { get; init; } -> string` — The id of the tree.

## TalentTree — A Kiln talent tree: nodes on a grid, their links (requirements), costs, levels, icons, texts and effects.
- `AllowRespec { get; init; } -> bool` — The respec rule: free (default) or refused.
- `Description { get; init; } -> UiText?` — A text under the title on the tree's screen.
- `Directory { get; set; } -> string?` — The mod folder icons are read from (set by `Skills.Register` to the calling mod's folder; icon paths are relative to...
- `Id { get; init; } -> string` — Unique id, "\<mod>:\<name>" (letters, digits, '.', '_', '-', ':').
- `Key { get; init; } -> string?` — A key that opens the tree ("K", "Shift+T"); null = none.
- `MenuEntry { get; init; } -> UiText?` — An entry in the game's pause menu that opens the tree (client).
- `MenuOrder { get; init; } -> int` — Where `TalentTree.MenuEntry` sits among the pause menu's entries: lower comes first (the `order` of `Ui.Menus.Add`).
- `Name { get; init; } -> UiText` — The tree's name: the title of its screen, and the tree's name in its key's description on the Keys page.
- `Nodes { get; init; } -> IReadOnlyList<TalentNode>` — The tree's nodes.
- `OnChanged { get; init; } -> Action<TalentChange>?` — Called on the server (tick thread) after a player's tree changed (unlock, lock, respec, grant).
- `Points { get; init; } -> TalentPoints` — Where the points come from (default: 1 at level 1, plus 1 per level).

## TalentTreeState — A character's state in one tree, as stored in carried character data ("talents:\<tree id>").
- `Granted { get; set; } -> int` — Points given by code (`Skills.Grant`).
- `LastGameTotal { get; set; } -> int` — The game's skill-point total seen last (the base of a `TalentPoints.ShareOfGame` tree, for offline reads).
- `LastLevel { get; set; } -> int` — The character level / game skill-point total seen last (for offline reads).
- `Levels { get; set; } -> Dictionary<string, int>` — node id -> level (1..MaxLevel); absent = locked.
- `Revision { get; set; } -> long` — +1 per change.

## TalentUnlockingEvent — A player is about to take a node (all checks passed, nothing changed yet).
- `Cost { get; } -> int` — The points the unlock costs (the node's `TalentNode.Cost`).
- `Holder { get; } -> TalentHolder` — The character taking it.
- `Level { get; } -> int` — The level the node gets.
- `Node { get; } -> TalentNode` — The node being taken.
- `Reason { get; set; } -> string` — The text the refusal carries when a handler cancels the event.
- `Tree { get; } -> TalentTree` — The tree.
