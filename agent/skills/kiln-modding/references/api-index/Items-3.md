# Items (Kiln.Items): part 3 of 3

## Items.PlayerStorages `0.2.16` — Every mod's player storages: what a player has (registered and parked) and the return of parked items.
- `static Of(EntityId player) -> IReadOnlyList<PlayerStorageInfo>` — Every storage key of `player`: the registered ones (any state) and those whose items wait parked, sorted by key...
- `static ReturnOrphans(EntityId player, string fullKey, OrphanTarget target) -> Task<MoveResult>` — Puts every parked item of storage `fullKey` back into the game: into `player`'s backpack (as far as there is room)...

## Items.Transfers — Rules and events for the game's quick stack and move all: what a player does with the R key or a Quick Stack Station, what `Items.QuickStack` and `Items.MoveAll` do...
- `static Available { get; } -> bool` — True when the rules work here: the hooks can be installed on this game build (capability `items.transfer`) and...
- `static Deny(EntityId container, TransferKinds kinds = TransferKinds.Any) -> TransferRule` — A transfer into or out of `container` does not run (the caller is told it moved nothing).
- `static Keep(SlotId slot, TransferKinds kinds = TransferKinds.Any) -> TransferRule` — The stack in `slot` stays where it is while it lies in the source inventory of a transfer (a locked slot), and in...
- `static KeepAmount(ItemId item, int amount, EntityId owner = default(EntityId), TransferKinds kinds = TransferKinds.Any) -> TransferRule` `1.0.0` — Since 1.0.0.
- `static KeepItem(ItemId item, EntityId owner = default(EntityId), TransferKinds kinds = TransferKinds.Any) -> TransferRule` — Stacks of `item` stay in the source inventory of a transfer, and in their slots when the game sorts that inventory...
- `static KeptAmount(ItemId item, EntityId owner = default(EntityId), TransferKinds kinds = TransferKinds.Any) -> uint` `1.0.0` — Since 1.0.0.
- `static ParseAction(ReadOnlySpan<byte> payload) -> ClientTransfer?` — Reads the payload of a client's `inventoryTransferAction` (32 bytes: the 4-byte version, source and target entity...
- `static SortKeepsAvailable { get; } -> bool` `0.2.34` — True when the game's sort (Sort Inventory) leaves the stacks of `Transfers.Keep` and `Transfers.KeepItem` rules in...
- `static Status() -> ItemsV3Status?` — The hooks' and rules' state, counters included.

## ItemSelection `0.2.33` — One slot of one inventory owner, as it was read, chosen to pay a cost: the slot must still hold exactly this when the cost runs (the same item, the same count, and...
- `ItemSelection(EntityRef InventoryOwner, SlotId Slot, ItemId ExpectedItem, int ExpectedCount, ItemInstanceRef Instance)`
- `ExpectedCount { get; init; } -> int` — How many it holds (1 for gear).
- `ExpectedItem { get; init; } -> ItemId` — The item the slot holds.
- `Instance { get; init; } -> ItemInstanceRef` — Gear: the item as one particular item (its stamped ref, `InventorySlot.Ref`); `ItemInstanceRef.None` for a plain stack.
- `InventoryOwner { get; init; } -> EntityRef` — Whose inventories the slot belongs to (a player's session entity, a chest).
- `IsStack { get; } -> bool` — True for a plain stack (no item entity): what `ItemCosts.Take` pays from.
- `static Of(EntityRef owner, InventorySlot slot) -> ItemSelection` — The selection of `slot` as it was read from `owner`'s inventory (`Items.Read`).
- `Slot { get; init; } -> SlotId` — The slot.

## ItemSelector `1.0.0` — Which items a setting is about, named as a data pack names them: an id (`"game:material_t1_wood_logs"`), a glob (`"game:weapon_*"`), or...
- `static readonly All -> ItemSelector` — Every item.
- `Equals(ItemSelector? other) -> bool` — True when the other names the same items in the same way.
- `static implicit operator ItemSelector(ItemId item) -> ItemSelector` — One item.
- `static implicit operator ItemSelector(string id) -> ItemSelector` — An id or a glob.
- `static implicit operator ItemSelector(string[] ids) -> ItemSelector` — Several ids or globs.
- `static Of(params string[] ids) -> ItemSelector` — The items with these ids, or that these globs name (`*` any run of characters, `?` one).
- `static OfItems(params IEnumerable<ItemId> items) -> ItemSelector` — Exactly these items: for a list worked out in code, such as one from `Items.All`.
- `static operator !=(ItemSelector? a, ItemSelector? b) -> bool` — True when they differ.
- `static operator ==(ItemSelector? a, ItemSelector? b) -> bool` — True when both name the same items in the same way.
- `Or(ItemSelector other) -> ItemSelector` — What this one or the other takes.
- `static Parse(string json) -> ItemSelector` — Reads the JSON a mod's file writes: a text, an object or a list of them.
- `ToJson() -> string` — The JSON `ItemSelector.Parse` reads back.
- `static Where(IReadOnlyDictionary<string, object>? where, string id = "*", IEnumerable<string>? has = null, IEnumerable<string>? hasNot = null) -> ItemSelector` — The items that meet every condition.
- `static Where(string field, object value, string id = "*") -> ItemSelector` — The items whose field has a value: `Where("category", "food")`, `Where("maxStack", ">=100")`.

## ItemsGivenEvent — Kiln.Items gave items (see `ItemsTransactionEvent`).

## ItemsReceivedEvent `0.2.39` — Items entered a player's inventories: a pickup, a container take, crafting output, a trade or a reward, a mod's `Items.Give` or `Items.Move`, whatever put them there.
- `Count { get; } -> int` — How many arrived (for that player in that transaction; a piece of gear: 1).
- `DisplayName { get; } -> string` — The item's name for players, as `ItemInfo.DisplayName` gives it (the game's text, Kiln's shipped name, a mod's name...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `ItemsReceivedEvent.DisplayName` comes from.
- `Fresh { get; } -> bool` `1.0.0` — True when these items are a fresh reward (`ItemsReceivedEvent.RewardId` is not 0): somebody gathered them, and this...
- `Info { get; } -> ItemInfo?` — The item from the catalog (null when unknown).
- `Item { get; } -> ItemId` — The item.
- `ItemEntity { get; } -> EntityId` — The item entity of a piece of gear (the one the commit created, for new gear); none for a plain stack.
- `Kind { get; } -> ReceivedKind` — Where they came from.
- `Level { get; } -> int?` — The gear's level as Kiln read it when posting; null for a plain stack or when it could not be read...
- `Mod { get; } -> string?` — The id of the mod whose Kiln call put them there (`Items.Give`, `Items.Move`, ...), "kiln" for Kiln's own work; null...
- `Pickup { get; } -> bool` — True when the game sent its own pickup notice for them, as for any pickup: its PickupEvent (Kiln.Gameplay's...
- `Player { get; } -> EntityId` — The player who received the items.
- `Rarity { get; } -> ItemRarity?` — The gear's rarity as Kiln read it when posting; null for a plain stack or when it could not be read.
- `Ref { get; } -> ItemInstanceRef` — The piece of gear as one particular item (its entity and stamp); `ItemInstanceRef.None` for a plain stack or while...
- `Replaces { get; } -> ItemInstanceRef` — The one particular item these took the place of (its entity, stamp and item), when a mod gave them with...
- `ReplacesDisplayName { get; } -> string` — The name of the item `ItemsReceivedEvent.Replaces` names, as `ItemInfo.DisplayName` gives it; "Nothing" when it...
- `RewardFromGround { get; } -> bool` `1.0.0` — True when the reward lay on the ground first and was picked up (a tree's logs, a broken barrel's things)...
- `RewardId { get; } -> ulong` `1.0.0` — The number of the fresh reward they came from, the one `GatherReward.Id` had; 0 when there is none.
- `RewardSource { get; } -> GatherSource` `1.0.0` — What gave the fresh reward; `GatherSource.None` when there is none.
- `Slot { get; } -> SlotId` — The slot they arrived in (for items spread over several slots, the first).
- `Source { get; } -> EntityId` — The holder they were taken from (`ReceivedKind.Inventory`), the entity the game named (`ReceivedKind.World`...
- `SourceMod { get; } -> string?` `0.2.40` — The mod whose spawn made the source when `ItemsReceivedEvent.SourceOrigin` is `SourceOrigin.Mod`: the id the spawn...
- `SourceOrigin { get; } -> SourceOrigin` `0.2.40` — Who made the loose entity the items were picked up from (`ReceivedKind.World`): `SourceOrigin.Mod` when a Kiln spawn...
- `Step { get; } -> ulong` — The sim step the transaction committed in.

## ItemsResult — What a give or take did.
- `ItemsResult(ItemsStatus Status, EntityId Entity, ItemId Item, int Requested, int Done, IReadOnlyList<ItemChange> Changes, string Message, int GameError, int Steps, bool DryRun)`
- `Changes { get; init; } -> IReadOnlyList<ItemChange>` — The slots it changed, with the amount in each.
- `Done { get; init; } -> int` — How many were given or taken (a dry run: how many would be).
- `DryRun { get; init; } -> bool` — True when it was a dry run: nothing changed, the result says what would have.
- `Entity { get; init; } -> EntityId` — The inventory owner (player, chest, NPC) it ran on.
- `GameError { get; init; } -> int` — The game's own error code when its transaction returned one (`ItemsStatus.Refused`); 0 otherwise.
- `Item { get; init; } -> ItemId` — The item asked for.
- `Message { get; init; } -> string` — Why it failed or fell short, in words; empty when there is nothing to add.
- `Ok { get; } -> bool` `0.2.33` — Everything requested was given / taken (`ItemsStatus.Done`), as every Kiln result's Ok says (`IKilnResult`); a...
- `Reason { get; } -> string?` `0.2.33` — Why it was not `ItemsResult.Ok`: the status and the message; null when Ok.
- `Requested { get; init; } -> int` — How many were asked for.
- `Status { get; init; } -> ItemsStatus` — How it ended.
- `Steps { get; init; } -> int` — How many sim steps passed between the request and the transaction.
- `Succeeded { get; } -> bool` — Something was given / taken (or would be, in a dry run).

## ItemsServiceStatus — State of the kiln.items service.
- `ItemsServiceStatus(bool Transactions, bool Read, bool Catalog, int Program, int Pending, int Items, ulong Committed, ulong RolledBack, ulong ProgramUpdates, string Detail)`
- `Catalog { get; init; } -> bool` — True when the item catalog is loaded.
- `Committed { get; init; } -> ulong` — Transactions committed so far.
- `Detail { get; init; } -> string` — The reason when `ItemsServiceStatus.Transactions` is false; empty otherwise.
- `Items { get; init; } -> int` — How many items the catalog holds.
- `Pending { get; init; } -> int` — Requests waiting for the program.
- `Program { get; init; } -> int` — The state of the kiln.items program in the server world: 0 not registered, 1 waiting for the world, 2 registered but...
- `ProgramUpdates { get; init; } -> ulong` — How many times the program has run.
- `Read { get; init; } -> bool` — True when `Items.Read` and `Items.FindInventories` work.
- `RolledBack { get; init; } -> ulong` — Transactions rolled back so far.
- `Transactions { get; init; } -> bool` — True when give and take can run.

## ItemsStatus — How a give, take, move or water write ended.
enum: Done, Partial, NoRoom, NotEnough, NoInventory, UnknownItem, SlotChanged, Refused, Unavailable, Dropped, Filtered `0.2.16`, GemSocketed `0.2.39`, Invalid

## ItemsTakenEvent — Kiln.Items took items (see `ItemsTransactionEvent`).

## ItemsTransactionEvent — Base of `ItemsGivenEvent` and `ItemsTakenEvent`: a Kiln.Items transaction finished with something moved (Done or Partial, not a dry run).
- `Count { get; } -> int` — How many were given / taken.
- `Info { get; } -> ItemInfo?` — The item from the catalog (null when unknown).
- `Item { get; } -> ItemId` — The item that was given or taken.
- `Origin { get; } -> string` — Id of the mod that asked ("kiln" outside mod code).
- `Result { get; } -> ItemsResult` — The result of the transaction.
- `Target { get; } -> EntityId` — The inventory owner (player, chest, NPC).

## ItemsV3Status — State of kiln.items' v3 parts.
- `ItemsV3Status(bool Moves, bool Names, bool TransferHooks, bool HooksInstalled, int Rules, int Handlers, int Reporters, ulong TransfersSeen, ulong TransfersCanceled, ulong MovesDone, int NamesFound, string Detail)`
- `Detail { get; init; } -> string` — The reason when a part is off; empty otherwise.
- `Handlers { get; init; } -> int` — Active native transfer handlers.
- `HooksInstalled { get; init; } -> bool` — True when they are installed (a rule or handler was registered once).
- `Moves { get; init; } -> bool` — True when `Items.Move`, `Items.QuickStack` and `Items.MoveAll` work.
- `MovesDone { get; init; } -> ulong` — Move requests that moved something.
- `Names { get; init; } -> bool` — True when `Items.ContainerName` works on this game build.
- `NamesFound { get; init; } -> int` — Container name lookups that found a name.
- `Reporters { get; init; } -> int` — Active listeners of transfer reports.
- `Rules { get; init; } -> int` — Active transfer rules.
- `TransferHooks { get; init; } -> bool` — True when the quick stack and move all hooks can be installed.
- `TransfersCanceled { get; init; } -> ulong` — How many of those a rule or handler canceled.
- `TransfersSeen { get; init; } -> ulong` — Calls of the game's quick stack and move all since the hooks went in.

## ItemTextTags `0.2.22` — The loca tag ids of an item type's texts: FNV-1a-32 of the `keen::ItemInfo` LocaTag GUIDs (the ids `Texts.TagOf` and the game's tables use), 0 where the item has none.
- `ItemTextTags()`
- `ItemTextTags(uint Name, uint Caption, uint Description, uint Lore)`
- `Caption { get; init; } -> uint` — The line under the name (`ItemInfo.caption`).
- `Description { get; init; } -> uint` — The description (`ItemInfo.description`).
- `Lore { get; init; } -> uint` — The lore text (`ItemInfo.lore`).
- `Name { get; init; } -> uint` — The name (`ItemInfo.name`).

## Loot `1.0.0` — What players collect: a filter for what automatic collecting leaves (the game's pickup of loose items and, with `PlayerRules.LootReach`, Kiln's collecting of corpses...
- `static Filters() -> IReadOnlyList<LootFilterInfo>` — Every filter in force, of every mod.
- `static FiltersAvailable { get; } -> bool` — True when filters work here: capability `items.loot.filter` (`Capabilities.Why` says why not).
- `static KnowledgeOf(EntityId entity, EntityId player) -> Task<IReadOnlyList<LootKnowledge>?>` — What the game would note for `player` for taking `entity` (a loose item, a corpse, a chest, a plant): quest steps...
- `static LeftOf(EntityId player) -> IReadOnlyList<LootLeft>` — What filters left of a player's loot lately, newest last, one entry per item, source and reason, at most 32.
- `const MaxFilters = 64 -> int` — The most filters Kiln holds at once, of all mods together.
- `static SetFilter(IReadOnlyList<LootRule> rules, EntityId player = default(EntityId)) -> LootFilter` — Sets a filter for what a player's (or every player's) automatic collecting leaves.

## LootCounted `1.0.0` — Which things a rule looks at by whether a quest, a collection or the map notes their taking.
enum: Any, Only, Never

## LootFilter `1.0.0` — A loot filter that is set.
- `Dispose() -> void` — Takes the filter away.
- `Player { get; } -> EntityId` — Whose loot it filters; `EntityId.None` for every player's.
- `Rules { get; } -> IReadOnlyList<LootRule>` — The rules, as they were when the filter was set.

## LootFilterInfo `1.0.0` — One filter in force, of any mod.
- `LootFilterInfo(EntityId Player, string ModId, IReadOnlyList<LootRule> Rules)`
- `ModId { get; init; } -> string` — Whose it is; "kiln" when no loaded mod's.
- `Player { get; init; } -> EntityId` — Whose loot it filters; `EntityId.None` for every player's.
- `Rules { get; init; } -> IReadOnlyList<LootRule>` — Its rules.

## LootKnowledge `1.0.0` — One thing the game notes for whoever takes something: a quest step, a piece of a collection, a map piece.
- `LootKnowledge(uint Id, byte Type, uint Value)`
- `Id { get; init; } -> uint` — The knowledge id.
- `Type { get; init; } -> byte` — The knowledge's type, as Kiln.Quests' `KnowledgeType` numbers it.
- `Value { get; init; } -> uint` — The value the game would set.

## LootLeft `1.0.0` — Something a filter left for a player.
- `LootLeft(ItemId Item, LootSources Source, LootLeftReason Reason, string? ModId, LootRule? Rule, long Millis)`
- `DisplayName { get; } -> string` — The item's name for players, as `ItemInfo.DisplayName` gives it.
- `Item { get; init; } -> ItemId` — The item left.
- `Millis { get; init; } -> long` — When it was last left, in milliseconds since the computer started (`Environment.TickCount64`).
- `ModId { get; init; } -> string?` — The mod whose filter left it; null when that filter is gone by now.
- `Reason { get; init; } -> LootLeftReason` — Why.
- `Rule { get; init; } -> LootRule?` — The rule that left it; null when its filter is gone by now.
- `Source { get; init; } -> LootSources` — Where it was.

## LootLeftReason `1.0.0` — Why a thing was left.
enum: Filter, Limit, Counted

## LootRule `1.0.0` — One rule of a loot filter: which things it matches, and what happens to them.
- `BelowLevel { get; init; } -> int` — Above 0: gear of a lower level than this only, by the level of the piece offered.
- `Categories { get; init; } -> IReadOnlyList<ItemCategory>` — These categories only.
- `Counted { get; init; } -> LootCounted` — Whether the rule looks at what quests and collections count.
- `ExceptItems { get; init; } -> IReadOnlyList<ItemId>` — Never these items, whatever else the rule says.
- `Items { get; init; } -> IReadOnlyList<ItemId>` — These items only.
- `static Leave(params ItemId[] items) -> LootRule` — A rule that leaves these items; with no item, one that leaves everything its other fields match.
- `static LeaveAllBut(params ItemId[] items) -> LootRule` — A rule that leaves everything except these items.
- `LootNodes { get; init; } -> IReadOnlyList<uint>` — Things of these loot nodes only (the ids of the game's scene loot nodes).
- `Rarities { get; init; } -> IReadOnlyList<ItemRarity>` — These rarities only: the rarity of the piece offered, which may differ from the item's usual one.
- `Sources { get; init; } -> LootSources` — Where the rule applies: `LootSources.All` unless said.
- `TakeUpTo { get; init; } -> int` — 0: leave matching things.
- `static UpTo(int count, params ItemId[] items) -> LootRule` — A rule that takes these items only while the player carries fewer than `count`.

## LootSources `1.0.0` — Where loot is taken from.
enum: Ground, Corpses, Chests, Plants, All

## MoveChange — One piece of a move's ledger: `MoveChange.Amount` of `MoveChange.Item` left `MoveChange.From` and arrived in `MoveChange.To`.
- `MoveChange()`
- `MoveChange(SlotId From, SlotId To, ItemId Item, int Amount, EntityId ItemEntity)`
- `Amount { get; init; } -> int` — How many moved.
- `From { get; init; } -> SlotId` — The slot the items left.
- `Item { get; init; } -> ItemId` — The item that moved.
- `ItemEntity { get; init; } -> EntityId` — The item entity of a piece of gear that moved whole; none for a plain stack.
- `Ref { get; init; } -> ItemInstanceRef` — The item entity that moved, as one particular item: it moves whole, stamp and all, so this equals its `Ref` in a...
- `To { get; init; } -> SlotId` — The slot they arrived in.

## MoveKind — What a mod can move: one stack, the game's quick stack, or its move all.
enum: Stack, QuickStack, All

## MoveOptions — Options of a move (`Items.Move`, `Items.QuickStack`, `Items.MoveAll`).
enum: None, DryRun, Equipped, ActionBar, Silent, AsPickup `0.2.39`

## MoveResult — What a move did.
- `MoveResult(ItemsStatus Status, MoveKind Kind, EntityId From, EntityId To, int Requested, int Done, int Stacks, IReadOnlyList<MoveChange> Changes, string Message, int GameError, bool Canceled, int Steps, bool DryRun)`
- `Canceled { get; init; } -> bool` — True when a transfer rule or handler canceled the game's quick stack or move all.
- `Changes { get; init; } -> IReadOnlyList<MoveChange>` — The moves, slot by slot (the first ones only; `MoveResult.Done` counts them all).
- `Done { get; init; } -> int` — How many items moved (a dry run: how many would).
- `DryRun { get; init; } -> bool` — True when nothing moved: the result says what would.
- `From { get; init; } -> EntityId` — The inventory owner the items left.
- `GameError { get; init; } -> int` — The game's own error code when it refused; 0 otherwise.
- `Kind { get; init; } -> MoveKind` — Which move it was.
- `Message { get; init; } -> string` — Why it failed or fell short, in words; empty when it went through.
- `Requested { get; init; } -> int` — A stack move: the count asked for (the stack's size when none was given).
- `Stacks { get; init; } -> int` — How many source stacks gave something.
- `Status { get; init; } -> ItemsStatus` — How the move ended; see the type's summary.
- `Steps { get; init; } -> int` — How many sim steps passed between the request and the move.
- `Succeeded { get; } -> bool` — Something moved (or would, in a dry run).
- `To { get; init; } -> EntityId` — The inventory owner they went to.

## OrphanTarget `0.2.16` — Where `PlayerStorages.ReturnOrphans` puts parked items.
- `static Backpack { get; } -> OrphanTarget` — The player's backpack (as far as there is room).
- `Container { get; } -> EntityId` — The container; none for the backpack.
- `Equals(OrphanTarget other) -> bool`
- `static Into(EntityId container) -> OrphanTarget` — An inventory owner: a chest, a station.
- `IsBackpack { get; } -> bool` — The player's backpack.
- `static operator !=(OrphanTarget left, OrphanTarget right) -> bool`
- `static operator ==(OrphanTarget left, OrphanTarget right) -> bool`

## PerkSlot `0.2.12` — One of an item's five enhancement slots (the game's perk slots: one per rarity, Common's first).
- `PerkSlot(int Index, bool Available, bool Unlocked, bool TypeHasSlot)`
- `Available { get; init; } -> bool` — The item has this slot now (its rarity reaches it): the player can unlock it at the workbench.
- `Index { get; init; } -> int` — 0 to 4: the slot of the rarity with this value (0 Common ..
- `IsOverridden { get; init; } -> bool` `0.2.57` — True when this copy has its own perk or explicitly suppresses the type's perk in this slot.
- `TypeHasSlot { get; init; } -> bool` — The item's type has a perk up to this slot (the slot is at or below the type's last filled perk slot; a rare gap...
- `Unlocked { get; init; } -> bool` — The slot is unlocked: its perk acts, and it counts one level.

## PlayerEquippingEvent `0.2.4` — A player is about to change equipment: one slot (`SingleEquipmentChange`), the game's collection swap (`CollectionEquipmentChange`), or a Kiln set (`SetEquipmentChange`).
- `PlayerEquippingEvent(DecisionId id, EventEntityKey player, EquipmentChange change, bool priorCanceled, string? priorCanceledBy)` — Makes the event (Kiln posts it; a mod has no reason to).
- `Change { get; } -> EquipmentChange` — What would change.
- `Id { get; } -> DecisionId` — The decision; the same id is on the input's `PlayerClientActionEvent` and on its `DecisionCompletedEvent`.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`: the player, the item instance or the inventory a selection comes from, the...
- `Player { get; } -> EntityId` — The player.
- `PlayerKey { get; } -> EventEntityKey` — Which life of the player.
- `PriorCanceled { get; } -> bool` — True when a `PlayerClientActionEvent` handler of the same input canceled it already.
- `PriorCanceledBy { get; } -> string?` — The mod that canceled it there; null when none did.

## PlayerSelectingAmmoEvent `0.2.71` — A player's game chose ammunition: an arrow, a spell or fishing bait for the item in hand (the player's keys, the spell wheel, the HUD list, or a mod's...
- `CanCancel { get; } -> bool` — True: the game has not run it and a cancel stops it.
- `Carried { get; } -> int?` — How many of `PlayerSelectingAmmoEvent.Item` the player carries, by the server's own read of the player's inventories...
- `Involves(EntityId entity) -> bool` — True when `entity` is the player.
- `Item { get; } -> ItemId` — The item chosen, as the player's game sent it: not checked against what the player has (read...
- `ItemName { get; } -> string` — The item's name for players (`Items.DisplayName`'s chain; never null or empty).
- `Kind { get; } -> AmmoKinds` — Which list: from the item's equipment slot type (one of `AmmoKinds`, as the game's consumer maps it).
- `Player { get; } -> EntityId` — The player whose game chose.
- `Previous { get; } -> ItemId?` — What the player's slot of that kind holds before the choice (`ItemId` 0: empty).

## PlayerStorage `0.2.16` — One storage a mod registered (`Items.RegisterPlayerStorage`): every player of the server world has one.
- `Activate(EntityId player, int index) -> Task<EquipResult>` — Makes the arrows or spell in slot `index` the player's active ammunition through the backpack: the stack moves into...
- `static Available { get; } -> bool` — Whether player storage works on this game build (capability `items.storage`)...
- `const Capability = "items.storage" -> string` — The capability row of player storage: `items.storage`.
- `Death { get; } -> StorageDeath` — What happens to its items when the player dies.
- `EntityOf(EntityId player) -> EntityId` — The storage's inventory owner for `player` (use it with Kiln.Items' calls), or none while it is not ready.
- `Filter { get; } -> StorageFilter` — What it takes.
- `FullKey { get; } -> string` — "\<mod id>:\<key>": the storage's name in saves, logs and `PlayerStorages`.
- `IsReady(EntityId player) -> bool` — The storage is restored for `player` and takes items.
- `Key { get; } -> string` — The key the mod gave.
- `Read(EntityId player) -> InventoryContents?` — What the storage holds for `player` (`Items.Read` of `PlayerStorage.EntityOf`), or null while it is not ready.
- `Retrieve(EntityId player, int index, int count = 0, EntityId to = default(EntityId)) -> Task<MoveResult>` — Moves the stack in slot `index` (or `count` of it) out of the storage into `player`'s backpack, or into `to` (a...
- `Slot(EntityId player, int index) -> SlotId` — Slot `index` (0 to `PlayerStorage.Slots` - 1) of the storage for `player`, or none while it is not ready.
- `Slots { get; } -> int` — How many slots it has (1 to 64).
- `Status(EntityId player) -> PlayerStorageStatus` — Where the storage stands for `player`.
- `Store(EntityId player, SlotId from, int count = 0) -> Task<MoveResult>` — Moves a stack (or `count` of it) from `player`'s inventory into the storage: `Items.Move`, with Kiln's choice of slot.

## PlayerStorage.Client `0.2.16` — The player's own read-only copy of their storages on their game: rows the server sends the storage's owner (never another player) when a storage changes, so a mod's...
- `static Available { get; } -> bool` — Whether the client copy works here (capability `items.storage.client`: Kiln's network channel is open).
- `const Capability = "items.storage.client" -> string` — The capability row of the client copy: `items.storage.client`.
- `static ProvideAmmo(string fullKey, AmmoKinds kinds, PlayerStorageAmmoOptions? options = null) -> PlayerStorageAmmoProvider` — Shows the arrows and spells of your mod's storage `fullKey` in the HUD's ammunition and spell lists (`Ui.AmmoList`...
- `static Rows(string fullKey) -> IReadOnlyList<PlayerStorageRow>` — The local player's rows of storage `fullKey` (`PlayerStorage.FullKey`), by slot: one per slot that holds something.

## PlayerStorageAmmoOptions `0.2.16` — How `Client.ProvideAmmo` shows a storage's ammunition and what a pick does.
- `Activate { get; init; } -> bool` — A pick swaps the chosen stack into the backpack and equips it there, then tries to return the stack this storage...
- `InPlace { get; init; } -> bool` `0.2.51` — A pick selects the chosen storage slot directly with `Items.Equip` using `EquipOptions.InPlace` without moving any...
- `Replace { get; init; } -> bool` — The storage's rows instead of the game's own rows (the HUD list's Replace mode); default false: after the game's...

## PlayerStorageAmmoProvider `0.2.16` — A storage's ammunition in the HUD's lists and the server half that takes its picks (`Client.ProvideAmmo`).
- `Active { get; } -> bool` — False once disposed.
- `Dispose() -> void` — Ends both halves: the rows leave the HUD at the next UI frame, and this server takes no more picks of the storage.
- `FullKey { get; } -> string` — The storage's full key.
- `Kinds { get; } -> AmmoKinds` — The lists it provides for.
- `Options { get; } -> PlayerStorageAmmoOptions` — How it shows and what a pick does.
- `Shown { get; } -> bool` — This game shows the storage's rows in the HUD's lists (a game client where `ui.ammo.list` is on).
- `WhyNotShown { get; } -> string?` — Why the rows are not shown in this process (a dedicated server has no HUD; `ui.ammo.list` is off); null when they are.

## PlayerStorageClientChangedEvent `0.2.16` — The local player's client copy of a storage changed (`Client`): the server sent other rows, the storage went (its rows are then empty), or the game left the world.
- `Key { get; } -> string` — The storage's full key.
- `Rows { get; } -> IReadOnlyList<PlayerStorageRow>` — Its rows now.

## PlayerStorageDeathEvent `0.2.16` — A player died: what Kiln did with a storage's items (`StorageDeath`).
- `Items { get; } -> int` — Their items together.
- `Key { get; } -> string` — The storage's full key.
- `Moved { get; } -> int` — Stacks moved into the tombstone (0: kept).
- `Player { get; } -> EntityId` — The player.
- `Rule { get; } -> StorageDeath` — The storage's death rule.
- `To { get; } -> EntityId` — The tombstone; none when the storage kept everything.

## PlayerStorageInfo `0.2.16` — One key of a player's storages, any mod's (`PlayerStorages.Of`).
- `PlayerStorageInfo(string FullKey, bool Registered, int Slots, EntityId Holder, PlayerStorageStatus Status)`
- `FullKey { get; init; } -> string` — "\<mod id>:\<name>".
- `Holder { get; init; } -> EntityId` — The storage's inventory (none until restored).
- `Registered { get; init; } -> bool` — A loaded mod registered it.
- `Slots { get; init; } -> int` — The registration's slots (0 when unregistered).
- `Status { get; init; } -> PlayerStorageStatus` — Where it stands.

## PlayerStorageParkedEvent `0.2.16` — Items of a player's storage were parked: they wait, unchanged, in Kiln's copies (`PlayerStorageParkedEvent.Reason`).
- `Character { get; } -> Guid` — The game's CharacterId of the character.
- `Key { get; } -> string` — The storage's full key.
- `Player { get; } -> EntityId` — The player.
- `Reason { get; } -> PlayerStorageParkReason` — Why.
- `Stacks { get; } -> int` — Stacks parked.

## PlayerStorageParkReason `0.2.16` — Why a storage's items wait parked.
enum: Unregistered, Overflow, Filter, Requested, Stale, Locked, ReturnedOutsideKiln

## PlayerStorageRestoredEvent `0.2.16` — Kiln restored a player's storage of one key at the join (or when a mod registered it while the player was on): it is ready now.
- `Character { get; } -> Guid` — The game's CharacterId of the character.
- `Key { get; } -> string` — The storage's full key.
- `Live { get; } -> bool` — A registration while the player was on (not the join).
- `Paired { get; } -> bool` — The copy was saved together with exactly this character (see `PlayerStorageStatus.Paired`).
- `Player { get; } -> EntityId` — The player.
- `Revision { get; } -> long` — The copy's revision.
- `Source { get; } -> PlayerStorageSource` — The copy it came from.
- `Stacks { get; } -> int` — Stacks put back.

## PlayerStorageRow `0.2.16` — One slot of a storage in the client copy (`Client.Rows`): a picture of what the server holds, never authority.
- `PlayerStorageRow()`
- `PlayerStorageRow(string Key, int Index, ItemId Item, int Count, int Level, uint Flags)`
- `Count { get; init; } -> int` — How many (at least 1).
- `Flags { get; init; } -> uint` — The item's `AmmoKinds` as the server's item catalog has it: 1 (`AmmoKinds.Arrow`) for arrows, 2 (`AmmoKinds.Spell`)...
- `Index { get; init; } -> int` — The slot (0 to slots - 1), as `PlayerStorage.Slot` counts them.
- `Item { get; init; } -> ItemId` — The item.
- `Key { get; init; } -> string` — The storage's full key.
- `Level { get; init; } -> int` — Gear's level (0 for a plain stack).

## PlayerStorageSource `0.2.16` — Which copy a player's storages were restored from.
enum: None, New, Server, Client

## PlayerStorageState `0.2.16` — Where a player's storage stands.
enum: None, Waiting, Ready, Parked, Locked

## PlayerStorageStatus `0.2.16` — One player's storage of one key (`PlayerStorage.Status`).
- `PlayerStorageStatus(PlayerStorageState State, bool Paired, PlayerStorageSource Source, int Stacks, int Parked, int Quarantined, long Revision)`
- `Paired { get; init; } -> bool` — The restored copy was saved together with exactly the character the player brought (the safe case); false: Kiln took...
- `Parked { get; init; } -> int` — Records of this key waiting parked.
- `Quarantined { get; init; } -> int` — Records of this key Kiln could not use (a bad count, slot or encoding); kept, never deleted.
- `Restored { get; } -> bool` — The storage is restored and takes items.
- `Revision { get; init; } -> long` — The restored copy's revision.
- `Source { get; init; } -> PlayerStorageSource` — The copy it was restored from.
- `Stacks { get; init; } -> int` — Stacks in the storage now.
- `State { get; init; } -> PlayerStorageState` — Where it stands.

## RangedLayout `0.2.35` — A staff/bow selection (slot 12) inside a layout, not a worn-gear slot.
- `RangedLayout(ItemInstanceRef Selected, SlotId SelectedCell, ItemInstanceRef Incoming, SlotId Source, SlotId FinalCell, SlotId ReturnTo)`
- `static Clear(ItemInstanceRef selected, SlotId selectedCell, SlotId returnTo = default(SlotId)) -> RangedLayout` — Clears the selection, optionally returning the old weapon to returnTo.
- `FinalCell { get; init; } -> SlotId` — A linked backpack cell, never PlayerStorage; none clears the selection.
- `Incoming { get; init; } -> ItemInstanceRef` — The desired stamped item, or none to clear.
- `ReturnTo { get; init; } -> SlotId` — Optional return cell for the old weapon; none leaves it in place.
- `static Select(ItemInstanceRef selected, SlotId selectedCell, ItemInstanceRef incoming, SlotId source, SlotId finalCell, SlotId returnTo = default(SlotId)) -> RangedLayout` — Selects the incoming item at finalCell, returning the old item when returnTo is given.
- `Selected { get; init; } -> ItemInstanceRef` — The currently selected stamped item, or none.
- `SelectedCell { get; init; } -> SlotId` — Its raw selection cell, or none when nothing is selected.
- `Source { get; init; } -> SlotId` — The incoming item's cell (or its final cell when already there).

## RarityUpgradeRule `0.2.12` — The rule of a rarity upgrade: which items it takes, up to which rarity, and what each step costs.
- `AllowEmptySlot { get; init; } -> bool` — Give a rarity whose enhancement slot the item's type has no perk for (the slot exists and can be unlocked for a...
- `Durability { get; init; } -> DurabilityRule` — What happens to the item's durability (default `DurabilityRule.KeepRatio`: the game computes max durability again at...
- `Items { get; init; } -> IReadOnlyList<string>?` — The item types it takes: game names, `"other-mod:name"`, an item of the rule's mod by block name, or a pattern with...
- `Max { get; init; } -> ItemRarity` — The highest rarity it upgrades to (default Legendary, the game's highest).
- `Socket { get; init; } -> SocketRule` — What happens about a gem socket (default `SocketRule.Keep`).
- `Steps { get; init; } -> IDictionary<ItemRarity, UpgradeStep>` — The steps, by the rarity each reaches (Uncommon ..

## ReceivedKind `0.2.39` — Where received items came from (`ItemsReceivedEvent.Kind`).
enum: Unknown, Inventory, World, Created

## Replaced `0.2.15` — Where GiveEquip puts the equipment slot's previous stack.
enum: Backpack, Take

## SalvageGot `1.0.0` — One thing a salvage gave.
- `SalvageGot(ItemId Item, int Count)`
- `Count { get; init; } -> int` — How many of it.
- `DisplayName { get; } -> string` — The item's name for players, as `ItemInfo.DisplayName` gives it.
- `Item { get; init; } -> ItemId` — The item.

## SalvageOutcome `1.0.0` — How a salvage ended.
enum: Salvaged, Refused, Gone, NotRun, Worn

## SalvageResult `1.0.0` — The answer to `Items.Salvage`.
- `SalvageResult(SalvageOutcome Outcome, ItemId Item, IReadOnlyList<SalvageGot> Got)`
- `DisplayName { get; } -> string` — The name of the piece for players.
- `Got { get; init; } -> IReadOnlyList<SalvageGot>` — What came into the player's bags; empty unless `SalvageOutcome.Salvaged`.
- `Item { get; init; } -> ItemId` — The piece that was asked for.
- `Outcome { get; init; } -> SalvageOutcome` — How it ended.

## SetEquipmentChange `0.2.4` — A Kiln set request (chapter 10): one decision for the whole set, never one per slot.
- `SetEquipmentChange(ulong ItemsTicket, InventorySnapshotToken Snapshot, EquipmentSet Set, bool DryRun)`
- `DryRun { get; init; } -> bool` — True: only checked, nothing is changed.
- `ItemsTicket { get; init; } -> ulong` — kiln.items' ticket of the request.
- `Set { get; init; } -> EquipmentSet` — The set.
- `Snapshot { get; init; } -> InventorySnapshotToken` — The snapshot the set is checked against.

## SingleEquipmentChange `0.2.4` — One slot: an equip (`SingleEquipmentChange.Selection` is what goes in) or an unequip (`SingleEquipmentChange.Selection` is what is in the slot now; `EmptyEquipment`...
- `SingleEquipmentChange(EquipmentChangeKind Operation, EquipmentSlot Slot, EquipmentSetSelection Selection)`
- `Operation { get; init; } -> EquipmentChangeKind` — `EquipmentChangeKind.Equip` or `EquipmentChangeKind.Unequip`.
- `Selection { get; init; } -> EquipmentSetSelection` — The item, read in the Pre of the event.
- `Slot { get; init; } -> EquipmentSlot` — The equipment slot.

## SlotId — One slot of an 8-slot inventory: the inventory entity and the slot index 0-7 (the game's InventorySlotId).
- `SlotId()`
- `SlotId(ulong Value)`
- `Index { get; } -> int` — The slot's index in its inventory, 0-7.
- `Inventory { get; } -> EntityId` — The inventory entity this slot belongs to.
- `IsNone { get; } -> bool` — True for the default value, which names no slot.
- `static Of(EntityId inventory, int index) -> SlotId` — The slot `index` (0-7) of the inventory entity `inventory`.
- `Value { get; init; } -> ulong` — The packed id: the inventory entity's id in the low 32 bits and the slot index (0-7) from bit 32.

## SocketRule `0.2.12` — What an upgrade does about a gem socket (`RarityUpgradeRule.Socket`).
enum: Keep, GameChance

## SourceOrigin `0.2.40` — Who made the loose entity a `ReceivedKind.World` pickup came from (`ItemsReceivedEvent.SourceOrigin`, since 0.2.0-dev.32.12).
enum: Unknown, Game, Mod

## StackEquipment `0.2.4` — A plain stack (no item entity): the item type, the inventory slot it is in, and how many it held when the decision was made.
- `StackEquipment(ItemId Item, SlotId Source, int ExpectedCount)`
- `ExpectedCount { get; init; } -> int` — The count read in Pre.
- `Item { get; init; } -> ItemId` — The item type.
- `Source { get; init; } -> SlotId` — The inventory slot of the stack.

## StationUsedEvent `1.0.0` — The local player is about to use a Quick Stack Station.
- `DisplayName { get; } -> string` — The station's name for players.
- `Involves(EntityId entity) -> bool`
- `Player { get; } -> EntityId` — The local player.
- `Station { get; } -> EntityId` — The station the player is about to use.

## StorageDeath `0.2.16` — What happens to a storage's items when its player dies.
enum: Keep, Grave, FollowGame

## StorageFilter `0.2.16` — What items a player storage takes.
- `static Ammunition(AmmoKinds kinds) -> StorageFilter` — Ammunition of these kinds (what the game equips into the arrow or spell slot).
- `And(StorageFilter other) -> StorageFilter` — Only items both filters take.
- `static Any { get; } -> StorageFilter` — Any item.
- `static Categories(params ItemCategory[] categories) -> StorageFilter` — Items of these categories.
- `Equals(StorageFilter other) -> bool`
- `static Items(params ItemId[] items) -> StorageFilter` — Exactly these items.
- `NoItemEntities() -> StorageFilter` — The same filter, taking only items without an item entity: plain stackables, no gear.
- `static operator !=(StorageFilter left, StorageFilter right) -> bool`
- `static operator ==(StorageFilter left, StorageFilter right) -> bool`
- `static Where(Func<ItemInfo, bool> pick) -> StorageFilter` — Items `pick` says yes to, asked once per catalog item (see the remarks of `StorageFilter`): keep it a pure function...

## ToolDurabilityChangedEvent `0.2.3` — A tool with a rule lost durability to one of the game's debits.
- `Actor { get; } -> EntityId` — Whose action it was.
- `After { get; } -> int` — The durability after.
- `Before { get; } -> int` — The durability before.
- `Item { get; } -> ItemInstanceRef` — The tool: the item entity as it was when the debit happened.
- `Maximum { get; } -> int` — The tool's full durability.
- `OriginalDelta { get; } -> int` — What the game asked for: -1.
- `RequestedDelta { get; } -> int` — What the rule asked for: minus its cost.
- `Source { get; } -> ToolWearSource` — Which debit.
- `Step { get; } -> ulong` — The server step of the debit.

## ToolWearResult `0.2.3` — What `Items.SetToolWearPerDebit` answers.
- `Ok { get; init; } -> bool` — The rule is set.
- `Reason { get; init; } -> string` — Empty when set; else why not: `UnsupportedTool: ...` (a torch, a build tool, another kind of item)...
- `Rule { get; init; } -> ToolWearRule?` — The rule, to dispose.

## ToolWearRule `0.2.3` — A mod's rule for what one debit of a tool costs.
- `Dispose() -> void` — Takes the rule away.
- `Item { get; } -> ItemId` — The tool the rule is for.

## ToolWearRuleChangedEvent `0.2.3` — The rule in effect for a tool changed: set, replaced, taken away, or another mod's rule revealed.
- `After { get; } -> int?` — What it costs now.
- `AfterModId { get; } -> string?` — The mod whose rule is in effect now.
- `Before { get; } -> int?` — What a debit cost before.
- `BeforeModId { get; } -> string?` — The mod whose rule was in effect.
- `Generation { get; } -> ulong` — `ToolWearState.Generation` after the change: one more than the change before it, unless more than 1024 changes came...
- `Item { get; } -> ItemId` — The tool.

## ToolWearSource `0.2.3` — Which of the game's debits changed a tool's durability.
enum: WeaponHit, ProjectileSpawn

## ToolWearState `0.2.3` — What `Items.ToolWearStatus` answers: a copy that does not change.
- `DroppedEvents { get; init; } -> ulong` — Durability changes that were not reported because too many came at once, since the game started.
- `Generation { get; init; } -> ulong` — Grows by one with every change of any tool's rule in effect.
- `Ok { get; init; } -> bool` — A rule can be set for the tool here.
- `OwnerModId { get; init; } -> string?` — The mod whose rule is in effect.
- `Pending { get; init; } -> bool` — The game's items are not read yet: ask again.
- `PerDebit { get; init; } -> int?` — What one debit costs under the rule in effect.
- `Reason { get; init; } -> string` — Empty when `ToolWearState.Ok`; else why not (as `ToolWearResult.Reason`).

## TransferKind — Which of the game's two inventory-wide transfers.
enum: QuickStack, MoveAll

## TransferKinds — Which of the game's inventory-wide transfers a rule applies to.
enum: QuickStack, MoveAll, Sort `0.2.34`, Any

## TransferRule — A transfer rule (`Transfers`); dispose it to end it.
- `Dispose() -> void` — Ends the rule.
- `IsActive { get; } -> bool` — True until the rule is disposed.
- `What { get; } -> string` — What the rule does, for logs.

## UpgradeFail `0.2.12` — What a failed roll of an upgrade costs (`UpgradeStep.OnFail`).
enum: KeepItemLoseCost, KeepItemKeepCost, Downgrade

## UpgradeOptions `0.2.12` — Options of one `Items.UpgradeRarity`.
- `static Default { get; } -> UpgradeOptions` — The defaults: the player pays, the rule's costs and chances.
- `DryRun { get; init; } -> bool` — Check, count and plan; pay and change nothing, roll nothing (`UpgradeResult.Rolled` null).
- `Free { get; init; } -> bool` — Nothing is paid (a quest reward, a creative tool); the chance still applies.
- `Guaranteed { get; init; } -> bool` — Always succeed, whatever the step's chance (a guaranteed upgrade).
- `PayFrom { get; init; } -> EntityId` — Who pays: a container your mod vouches for (a loaded chest's entity), or none (the default): the player.

## UpgradeResult `0.2.12` — What `Items.UpgradeRarity` did.
- `UpgradeResult(UpgradeStatus Status, EntityId Player, ItemInstanceRef Item, ItemRarity From, ItemRarity To, GearState? Before, GearState? After, IReadOnlyDictionary<ItemId, int> Paid, double Chance, double? Rolled, string Message)`
- `After { get; init; } -> GearState?` — The item after (a dry run: what a success would make; a refusal: as before); null as `UpgradeResult.Before`.
- `Before { get; init; } -> GearState?` — The item before; null when it was not found.
- `Chance { get; init; } -> double` — The chance the roll had (after the `GearUpgradingEvent` handlers).
- `DryRun { get; init; } -> bool` — A dry run: nothing changed.
- `From { get; init; } -> ItemRarity` — Its rarity before.
- `Item { get; init; } -> ItemInstanceRef` — The item asked about.
- `Message { get; init; } -> string` — Why, for anything but `UpgradeStatus.Done`; what the socket roll did, when it ran.
- `Ok { get; } -> bool` — True when the item is one rarity higher (a dry run: would be).
- `Paid { get; init; } -> IReadOnlyDictionary<ItemId, int>` — What the payers paid, by item (a dry run: what a success would cost; empty when nothing was paid).
- `Player { get; init; } -> EntityId` — The player it ran for.
- `Reason { get; } -> string?` — Why it did not happen; null when `UpgradeResult.Ok`.
- `Rolled { get; init; } -> double?` — The server's roll, 0 (inclusive) to 1 (exclusive): below `UpgradeResult.Chance` succeeds.
- `Rule { get; init; } -> string?` — The rule's id when it was a block (`"mod:name"`); null for a rule made in code.
- `SocketAdded { get; init; } -> bool` — With `SocketRule.GameChance`: the item won a socket and was re-created with it.
- `Status { get; init; } -> UpgradeStatus` — The outcome.
- `To { get; init; } -> ItemRarity` — The rarity the step reaches (also when it failed or was refused; `UpgradeResult.From` at the top).

## UpgradeStatus `0.2.12` — What an upgrade did (`UpgradeResult.Status`).
enum: Done, Failed, NoSlot, AtMax, NotAllowed, CantPay, Canceled, Refused, Unavailable, Stale, NotGear, Dropped

## UpgradeStep `0.2.12` — One step of a `RarityUpgradeRule`: what reaching one rarity costs and how likely it is.
- `Chance { get; init; } -> double` — 0 to 1: how likely the step is to succeed (default `UpgradeStep.DefaultChance`).
- `Cost { get; init; } -> IDictionary<string, int>` — The items it costs, by name: game items (`GameItems` constants), `"other-mod:name"`, or an item of the rule's own...
- `const DefaultChance = 1 -> double` — The success chance of a step that names none: 1 (always).
- `const DefaultOnFail = UpgradeFail.KeepItemLoseCost -> UpgradeFail` — What a failed roll costs when a step names nothing: `UpgradeFail.KeepItemLoseCost`.
- `LevelScale { get; init; } -> double` — 0 or more: the cost grows with the item's level, `count x (1 + LevelScale x (level - 1))` rounded up (at most 100000...
- `OnFail { get; init; } -> UpgradeFail` — What a failed roll costs (default `UpgradeStep.DefaultOnFail`).
- `Unlock { get; init; } -> bool` — The upgrade also unlocks one more enhancement slot at once, as the workbench does without its cost (one level, one...

## WaterRefilledEvent — Water a refill policy gave back (`Fuel.Refill`): posted on the tick thread in the Pre after it happened, at most once per step and policy, with every container it...
- `Changes { get; } -> IReadOnlyList<FuelChange>` — The containers it changed since the last event, with their units before and after.
- `Entity { get; } -> EntityId` — The holder (or the container itself) the policy is on.
- `Keep { get; } -> FuelKeep` — The refill policy that gave the water back.
- `Origin { get; } -> string` — Id of the mod that set the policy ("kiln" outside mod code).
- `Units { get; } -> long` — Units given back, over every container.
