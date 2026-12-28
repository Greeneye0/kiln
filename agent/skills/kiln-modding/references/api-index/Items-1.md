# Items (Kiln.Items): part 1 of 3

## AmmoKinds `0.2.16` — Kinds of ammunition: the game's lists of what a weapon or tool in hand uses (an arrow, a spell, bait, a building material), for `StorageFilter.Ammunition` (Arrow and...
enum: None `0.2.71`, Arrow, Spell, FishingBait `0.2.71`, TerrainMaterial `0.2.71`, BuildingMaterial `0.2.71`, RoofMaterial `0.2.71`, OvergrowthMaterial `0.2.71`

## AreaDepositedEvent `1.0.0` — One completed area deposit, after the game commits, including when nothing fit.
- `Involves(EntityId entity) -> bool`
- `Player { get; } -> EntityId` — The player whose bags were stacked.
- `Result { get; } -> AreaDepositResult` — What moved and what stayed.
- `Target { get; } -> DepositTarget` — The base the deposit went to.

## AreaDepositResult `1.0.0` — The committed amounts, or an empty list for a refusal or a request that did not run.
- `Entries { get; } -> IReadOnlyList<DepositEntry>` — What moved and what stayed.
- `Outcome { get; } -> DepositOutcome` — Whether the deposit was made.

## ChestAccessAnswer `1.0.0` — What `Items.MayAccessChest` found.
enum: Unknown, Allowed, NotStorage, Locked, NoGroupRight

## ChestAccessCheck `1.0.0` — A server tick's answer about one chest.
- `Allowed { get; } -> bool` — True only when all requested checks passed.
- `Answer { get; } -> ChestAccessAnswer` — The answer to test in code.
- `Chest { get; } -> EntityRef` — On success the storage owner for `Items.MoveChestItem`, otherwise `EntityRef.None`.
- `DisplayName { get; } -> string` — The answer in words.
- `Reason { get; } -> string` — The reason in words.

## ClientEquip `0.2.52` — One queued client equip (`ClientItems.Equip`).
- `Cancel() -> bool` — Cancels the equip while it is still queued.
- `From { get; } -> SlotId` — The source slot asked to equip.
- `Id { get; } -> uint` — kiln.items.client's id of the equip; never 0.
- `IsFinal { get; } -> bool` — True once `ClientEquip.State` is not `ClientMoveState.Queued`.
- `Slot { get; } -> EquipmentSlot` — The target equipment slot asked for.
- `State { get; } -> ClientMoveState` — Where the equip is now.
- `Step { get; } -> ulong` — The client world step it was handed to the game in (0 before `ClientMoveState.Sent`).

## ClientEquipResult `0.2.52` — The answer of `ClientItems.Equip`.
- `ClientEquipResult(bool Ok, string? Reason, ClientMoveRefusal Refusal, ClientEquip? Equip)`
- `Equip { get; init; } -> ClientEquip?` — The queued equip; null when refused.
- `Ok { get; init; } -> bool` — True when the equip was queued.
- `Reason { get; init; } -> string?` — Why not; null when queued.
- `Refusal { get; init; } -> ClientMoveRefusal` — Why not, as a value; `ClientMoveRefusal.None` when queued.

## ClientItems `0.2.41` — Inventories as the game client itself has them, and the local player's item moves sent through the game's own request path, for a mod that runs on a player's client...
- `static ContainerName(EntityId entity) -> string?` — The name a player gave `entity` with the Rename button, from the client world's copy of the game's name table; null...
- `static Equip(SlotId from, EquipmentSlot slot) -> ClientEquipResult` `0.2.52` — Equips the item in `from` into `slot` as the local player, through the game client's UI dispatcher...
- `static EquipAvailable { get; } -> bool` `0.2.52` — The equips work here: a game client whose build qualifies the equip path, nothing faulted.
- `const EquipCapability = "items.client_equip" -> string` `0.2.52` — The capability row of the equips (sigdb feature, checked against the build's reflection at the first equip).
- `static FindInventories(InventoryKinds kinds = InventoryKinds.Containers) -> IReadOnlyList<EntityId>` — The entities of the client's world that hold an initialized inventory of these kinds (one pass over its entities)...
- `const MaxQueuedMoves = 256 -> int` — Moves and equips queued at once, all mods together; one more is refused `ClientMoveRefusal.Busy`.
- `static Move(SlotId from, SlotId to, int count = 0) -> ClientMoveResult` — Moves the stack in `from` (or `count` of it) to the slot `to`, as a drag (or a split) in the game's windows does.
- `static MoveAll(EntityId chest) -> ClientMoveResult` — The game's move all from the local player into `chest`: the server moves every stack of the player's storage that fits.
- `const MoveCapability = "items.client_moves" -> string` — The capability row of the moves (sigdb feature, checked against the build's reflection at the first move).
- `const MoveGapMilliseconds = 100 -> int` — At least this many milliseconds (and two client steps) between two moves or equips handed to the game.
- `const MoveQueueMilliseconds = 10000 -> int` — A move or equip still queued after this many milliseconds ends `ClientMoveState.TimedOut`.
- `static MovesAvailable { get; } -> bool` — The moves work here: a game client whose build qualifies the request path, nothing faulted.
- `static Position(EntityId entity) -> WorldPosition?` — Where `entity` is in the client's world (its transform), or null when the client has no such entity or no world.
- `static QuickStack(EntityId chest) -> ClientMoveResult` — The game's quick stack from the local player into `chest` (the R key held; Quick Deposit's deposit): the server...
- `static Read(EntityId entity) -> InventoryContents?` — The inventory of `entity` as the client's world has it, or null when the client has none for it (no such entity...
- `const ReadCapability = "items.client_reads" -> string` — The capability row of the reads (kiln.items.client reports it).
- `static ReadsAvailable { get; } -> bool` — The reads work here: a game client whose kiln.items reads resolved.
- `static Status { get; } -> ClientItemsStatus?` — What works and the moves' and equips' counts; null when kiln.items.client is not here.
- `static Transfer(ClientTransfer transfer) -> ClientMoveResult` — Queues one transfer request of the local player with the game's own fields: the same...

## ClientItemsStatus `0.2.41` — What `ClientItems` works with now.
- `ClientItemsStatus()`
- `ClientItemsStatus(bool Reads, bool Moves, bool World, bool Hooked, int Queued, int TransferCommand, ulong Sent, string Detail)`
- `Detail { get; init; } -> string` — Why the moves (or the reads) are off, or what the last dropped move met; empty otherwise.
- `EquipCommand { get; init; } -> int` `0.2.52` — The game's equip command id on this build (0 while equips are off).
- `EquipDetail { get; init; } -> string` `0.2.52` — Why the equips are off, or what the last dropped equip met; empty otherwise.
- `EquipQueued { get; init; } -> int` `0.2.52` — Equips waiting, all mods together.
- `Equips { get; init; } -> bool` `0.2.52` — The equips work on this client's game build and nothing faulted.
- `EquipsSent { get; init; } -> ulong` `0.2.52` — Equips handed to the game since it started.
- `Hooked { get; init; } -> bool` — The game's UI command loop is hooked (after the first move).
- `Moves { get; init; } -> bool` — The moves work on this client's game build and nothing faulted.
- `Queued { get; init; } -> int` — Moves and equips waiting, all mods together.
- `Reads { get; init; } -> bool` — The reads work on this client.
- `Sent { get; init; } -> ulong` — Moves handed to the game since it started.
- `TransferCommand { get; init; } -> int` — The game's transfer command id on this build (0 while moves are off).
- `World { get; init; } -> bool` — A client world runs now (in game, not in the menu).

## ClientMove `0.2.41` — One queued client move (`ClientItems.Move`).
- `Cancel() -> bool` — Cancels the move while it is still queued.
- `Id { get; } -> uint` — kiln.items.client's id of the move; never 0.
- `IsFinal { get; } -> bool` — True once `ClientMove.State` is not `ClientMoveState.Queued`.
- `Request { get; } -> ClientTransfer` — What was asked.
- `State { get; } -> ClientMoveState` — Where the move is now.
- `Step { get; } -> ulong` — The client world step it was handed to the game in (0 before `ClientMoveState.Sent`).

## ClientMoveRefusal `0.2.41` — Why a client move was refused (`ClientMoveResult.Refusal`).
enum: None, Busy, Stale, ModUnloaded, Rejected

## ClientMoveResult `0.2.41` — The answer of `ClientItems.Move`, `ClientItems.QuickStack`, `ClientItems.MoveAll` or `ClientItems.Transfer`.
- `ClientMoveResult(bool Ok, string? Reason, ClientMoveRefusal Refusal, ClientMove? Move)`
- `Move { get; init; } -> ClientMove?` — The queued move; null when refused.
- `Ok { get; init; } -> bool` — True when the move was queued.
- `Reason { get; init; } -> string?` — Why not; null when queued.
- `Refusal { get; init; } -> ClientMoveRefusal` — Why not, as a value; `ClientMoveRefusal.None` when queued.

## ClientMoveState `0.2.41` — Where a client move is (`ClientMove.State`).
enum: Unknown, Queued, Sent, Cancelled, TimedOut, Dropped

## ClientTransfer — A client's `inventoryTransferAction`.
- `ClientTransfer()`
- `ClientTransfer(EntityId Source, EntityId Target, SlotId SourceSlot, SlotId TargetSlot, ClientTransferAmount Amount, int CustomAmount, bool RefillStacks, bool MoveAllStacks, bool Gifting)`
- `Amount { get; init; } -> ClientTransferAmount` — How much of the stack the client asks for.
- `CustomAmount { get; init; } -> int` — The amount when `ClientTransfer.Amount` is `ClientTransferAmount.CustomAmount`.
- `Gifting { get; init; } -> bool` — True when the player gives the items to another player.
- `MoveAllStacks { get; init; } -> bool` — True for a move all.
- `RefillStacks { get; init; } -> bool` — True for a quick stack (the R key held).
- `Source { get; init; } -> EntityId` — The inventory owner the items leave.
- `SourceSlot { get; init; } -> SlotId` — The slot they leave (a single-stack transfer).
- `Target { get; init; } -> EntityId` — The inventory owner they go to.
- `TargetSlot { get; init; } -> SlotId` — The slot they go to (a single-stack transfer).

## ClientTransferAmount — What a client's `inventoryTransferAction` asks for (`Transfers.ParseAction`).
enum: One, Half, All, CustomAmount, Destroy

## CollectionEquipmentChange `0.2.4` — The game's own collection swap (swapEquipmentSetAction): the player swaps the stacks of `CollectionEquipmentChange.TargetInventory` into its active equipment or its...
- `CollectionEquipmentChange(EventEntityKey TargetInventory, bool Vanity, uint Version, IReadOnlyList<CollectionStack> Contents)`
- `Contents { get; init; } -> IReadOnlyList<CollectionStack>` — The collection's stacks (a copy of the list it was made with).
- `TargetInventory { get; init; } -> EventEntityKey` — The collection's inventory.
- `Vanity { get; init; } -> bool` — True: into the vanity slots; false: the active equipment.
- `Version { get; init; } -> uint` — The input's version.

## CollectionStack `0.2.4` — One stack of a collection as it was read in the Pre of the event.
- `CollectionStack(SlotId Source, ItemId Item, int Count, ItemInstanceRef Instance)`
- `Count { get; init; } -> int` — How many.
- `Instance { get; init; } -> ItemInstanceRef` — The item instance; `ItemInstanceRef.None` for a plain stack.
- `Item { get; init; } -> ItemId` — The item type.
- `Source { get; init; } -> SlotId` — Its inventory slot.

## ContainerContentsEvent `1.0.0` — The contents of a container changed: what came in and what went out, whatever did it.
- `Came { get; } -> IReadOnlyList<ItemCount>` — What came in, one entry per item.
- `Container { get; } -> EntityId` — The container (the chest itself, never one of its inventory pages).
- `Incomplete { get; } -> bool` — Counts may be incomplete when a transaction or container exceeds 512 entries, a discarded stack could not be counted...
- `Involves(EntityId entity) -> bool` — Whether `entity` is the container or the player.
- `Mod { get; } -> string?` — The id of the mod whose Kiln calls alone made the change, "kiln" for Kiln's own work; null when the game had a part...
- `NetOf(ItemId item) -> int` — How many of `item` there are more than before (below 0: fewer).
- `Player { get; } -> EntityId` — The player who did it, where the game says so: the one whose inventory the items came from or went to, or who...
- `SeveralPlayers { get; } -> bool` — More than one player changed it in the same step; `ContainerContentsEvent.Player` is none then.
- `Step { get; } -> ulong` — The sim step it changed in.
- `Template { get; } -> Guid?` — The template of the container (its kind; a container block has its own), read when first asked, on the tick thread...
- `Went { get; } -> IReadOnlyList<ItemCount>` — What went out, one entry per item.

## CostDisposition `0.2.33` — How a committed cost compares with what was asked.
enum: None, Exact, WearWaivedByWorld, ModifiedByOtherMod, Partial

## CostKind `0.2.33` — What a cost does.
enum: StackTake, GearWear, StackRefund, GearRestore, StackGive `0.2.74`

## CostReceipt `0.2.33` — A cost's receipt: what was asked, what moved, and whether it happened.
- `CostReceipt(ItemId Item, int Requested, int Taken, bool Committed)`
- `Committed { get; init; } -> bool` — True when it happened (state `CostState.Committed`).
- `DisplayName { get; } -> string` — The name players see for `CostReceipt.Item`, as `ItemInfo.DisplayName` gives it (the game's text, Kiln's shipped...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `CostReceipt.DisplayName` comes from (`DisplayNameSource.Derived` for no item).
- `Disposition { get; init; } -> CostDisposition` — How what moved compares with what was asked (committed and uncertain receipts).
- `DurabilityAfter { get; init; } -> int?` — Gear: the durability after it.
- `DurabilityBefore { get; init; } -> int?` — Gear: the durability before the change, as read in kiln.items' program.
- `Item { get; init; } -> ItemId` — The item.
- `Kind { get; init; } -> CostKind` — What the cost did.
- `NativeTicket { get; init; } -> ulong` — kiln.item_costs' ticket (0: the cost never reached it).
- `Reason { get; init; } -> string` — Why it was refused or is uncertain, in words; "" otherwise.
- `RefundOf { get; init; } -> Guid?` — A refund: the request id of the cost it gives back for.
- `Refusal { get; init; } -> CostRefusal` — Why nothing changed (refused receipts).
- `Requested { get; init; } -> int` — Items asked for (stacks) or durability units asked for (gear).
- `RequestId { get; init; } -> Guid` — The request id the cost ran under (one debit per id).
- `Selection { get; init; } -> ItemSelection?` — The slot it was paid from (a refund: the slot of the cost it gives back for).
- `State { get; } -> CostState` — Committed, refused or uncertain.
- `Step { get; init; } -> ulong` — The server step the cost ran in (0: it did not run).
- `Taken { get; init; } -> int` — Items taken (a refund: given back) or durability units the game applied (gear; see...
- `Uncertain { get; init; } -> bool` — True when it is not known whether the cost was paid (`CostState.Uncertain`).
- `WorldEpoch { get; init; } -> ulong` — The server world the cost was submitted in (kiln.item_costs' world epoch; 0: it never reached it).

## CostRefusal `0.2.33` — Why a cost changed nothing.
enum: None, StaleSelection, NotAStack, NotGear, WouldBreak, Broken, GameRefused, NoRoom, WorldEnded, NotRun, Full, RequestConflict, RequestClosed, Busy, WrongWorld, StaleSession, NothingToRefund, AlreadyRefunded

## CostState `0.2.33` — Where a cost ended.
enum: Refused, Committed, Uncertain

## DepositEntry `1.0.0` — One item at one destination, or an amount left in the bags with its reason.
- `Chest { get; } -> EntityId` — None means this amount stayed with the player.
- `Count { get; } -> ulong` — How many of the item moved or stayed.
- `DisplayName { get; } -> string` — The item's name for players.
- `Item { get; } -> ItemId` — The item.
- `Reason { get; } -> DepositReason` — Why this amount moved or stayed.

## DepositOptions `1.0.0` — Limit a deposit to the first MaxChests eligible chests.
- `MaxChests { get; init; } -> int` — The most chests to try.

## DepositOutcome `1.0.0` — Committed (possibly zero items), rolled back, or unable to run in the player's own pass.
enum: Done, Refused, NotRun

## DepositReason `1.0.0` — Why this amount moved or stayed.
enum: Moved, Kept, NoMatch, NoRoom, Protected

## DepositTarget `1.0.0` — The base the player stands in, named by its index or by a Quick Stack Station there.
- `BaseIndex { get; } -> int` — The base index, or -1 when the station chooses the base.
- `static ForBase(int index) -> DepositTarget` — The base with this index, zero or higher.
- `static ForStation(EntityId station) -> DepositTarget` — The base this Quick Stack Station stands in.
- `Station { get; } -> EntityId` — The station, or None for a base index.

## DurabilityRule `0.2.12` — What happens to an item's durability when its rarity, enhancements or level change.
enum: KeepRatio, Keep, Repair

## EmptyEquipment `0.2.4` — Nothing in the slot.

## EquipChangedEvent `0.2.2` — Kiln's `Items.Equip` or `Items.Unequip` changed a player's equipment: posted once per committed change, on the tick thread when its result arrives (also when one ring...
- `After { get; } -> ItemInstanceRef` — What it holds now (none after an unequip).
- `AfterItem { get; } -> ItemId` — The item type now.
- `Before { get; } -> ItemInstanceRef` — What the slot held before (an unequip: the item taken off; an equip: what it replaced, none when it was empty).
- `BeforeItem { get; } -> ItemId` — The item type before (see `EquipChangedEvent.Before`).
- `Player { get; } -> EntityId` — The player.
- `Result { get; } -> EquipResult` — The committed change.
- `Slot { get; } -> EquipmentSlot?` — The equipment slot; null when the game's choice could not be read back.

## EquipmentChange `0.2.4` — One equipment change: `SingleEquipmentChange`, `CollectionEquipmentChange` or `SetEquipmentChange`.
- `EquipmentChange(EquipmentChange original)`
- `EquipmentChange(EquipmentChangeKind Kind)`
- `Kind { get; init; } -> EquipmentChangeKind` — Which one.

## EquipmentChangeKind `0.2.4` — Which kind of equipment change a `PlayerEquippingEvent` is about.
enum: Equip, Unequip, Collection, Set

## EquipmentSet `0.2.4` — A set of equipment slots and what each should hold.
- `EquipmentSet(EquipmentSetScope Scope, IReadOnlyList<EquipmentSetEntry> Entries)`
- `Entries { get; init; } -> IReadOnlyList<EquipmentSetEntry>` — One entry per slot (a copy of the list it was made with).
- `Scope { get; init; } -> EquipmentSetScope` — Where the set is valid.

## EquipmentSetCaptureResult `0.2.4` — What `Items.CaptureSet` returned: all 20 equipment slots of a player as one `EquipmentSet` (empty slots as `EmptyEquipment`), scoped to this process, this server...
- `EquipmentSetCaptureResult(bool Ok, string? Reason, EquipmentSet? Set)`
- `Ok { get; init; } -> bool` — True when the set was read.
- `Reason { get; init; } -> string?` — Why not; null when `Ok`.
- `Set { get; init; } -> EquipmentSet?` — The set; null when not `Ok`.

## EquipmentSetChangedEvent `0.2.4` — A set changed a player's equipment: posted once per committed set (Kiln's `Items.EquipSet`), on the tick thread in the Pre its result arrives in, before the asking...
- `EquipmentSetChangedEvent(EntityId player, ulong ticket, EquipmentSetStatus outcome, IEnumerable<EquipmentSlotChange> changes)` — Makes the event (Kiln posts it; a mod has no reason to).
- `Changes { get; } -> IReadOnlyList<EquipmentSlotChange>` — The slots that changed, one each.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`: the player.
- `Outcome { get; } -> EquipmentSetStatus` — Done, or InvariantFailure (see the class).
- `Player { get; } -> EntityId` — The player.
- `Ticket { get; } -> ulong` — kiln.items' ticket of the set (`EquipmentSetResult.Ticket`).

## EquipmentSetEntry `0.2.4` — What one equipment slot of a set holds.
- `EquipmentSetEntry(EquipmentSlot Slot, EquipmentSetSelection Selection)`
- `Selection { get; init; } -> EquipmentSetSelection` — Empty, one item instance, or a plain stack.
- `Slot { get; init; } -> EquipmentSlot` — The slot.

## EquipmentSetFaultedEvent `0.2.4` — A set's transaction left the inventory neither as asked nor as before, or the game faulted in the set's reads or inside its transaction...
- `EquipmentSetFaultedEvent(EquipmentSetResult result)`
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`: the player.
- `Result { get; } -> EquipmentSetResult` — The set's result (Status InvariantFailure, MayHaveMutated).

## EquipmentSetJson `0.2.4` — Writes and reads an `EquipmentSet` as JSON (schema 1) for the current session or for a log.
- `static Deserialize(string json) -> EquipmentSet` — A set from JSON written by `EquipmentSetJson.Serialize` (schema 1).
- `const Schema = 1 -> int` — The schema this Kiln writes and reads.
- `static Serialize(EquipmentSet set, bool indented = false) -> string` — The set as JSON.

## EquipmentSetPlan `0.2.4` — A set checked against a snapshot of the player's inventory (`Items.PlanSet`): the steps the transaction would run and how many free backpack slots it needs on the way.
- `EquipmentSetPlan(EntityId Player, EquipmentSet Set, InventorySnapshotToken Snapshot, ulong ValidThroughStep, IReadOnlyList<EquipmentSetStep> Steps, int RequiredFreeSlots)`
- `Dispose() -> void` — Releases the plan's snapshot when it was not applied; nothing after an apply or a second call.
- `Player { get; init; } -> EntityId` — The player.
- `RequiredFreeSlots { get; init; } -> int` — The most free Generic backpack slots the steps need at one time (an unequip puts the item into a free one).
- `Set { get; init; } -> EquipmentSet` — The set that was planned (a copy).
- `Snapshot { get; init; } -> InventorySnapshotToken` — The snapshot the plan was checked against.
- `Steps { get; init; } -> IReadOnlyList<EquipmentSetStep>` — The calls the transaction would make, in order (a copy of the list it was made with).
- `ValidThroughStep { get; init; } -> ulong` — The last server step the snapshot can be applied in (its capture step + 250).

## EquipmentSetPlanResult `0.2.4` — What `Items.PlanSet` returned.
- `EquipmentSetPlanResult(bool Ok, string? Reason, EquipmentSetPlan? Plan)`
- `Ok { get; init; } -> bool` — True when the set can be applied now as planned.
- `Plan { get; init; } -> EquipmentSetPlan?` — The plan; null when not `Ok`.
- `Reason { get; init; } -> string?` — Why not (a stale scope, the snapshot budget, an item that is not there, no room, a form Kiln refuses); null when `Ok`.

## EquipmentSetResult `0.2.4` — What `Items.EquipSet` did.
- `EquipmentSetResult(EquipmentSetStatus Status, string? Reason, EntityId Player, ulong Ticket, DecisionId? Decision, bool DryRun, bool Committed, bool MayHaveMutated, int? FailedOperation, int GameError, IReadOnlyList<EquipmentSlotChange> Changes)`
- `Changes { get; init; } -> IReadOnlyList<EquipmentSlotChange>` — The slots a commit changed (a copy of the list it was made with).
- `Committed { get; init; } -> bool` — The game's commit ran and changed the inventory.
- `Decision { get; init; } -> DecisionId?` — The `PlayerEquippingEvent` decision of the set; null when none was filed (no change, a refusal before the decision...
- `DryRun { get; init; } -> bool` — Asked with `EquipOptions.DryRun` (kept on every result, refusals included).
- `FailedOperation { get; init; } -> int?` — The index of the step the game refused (see `EquipmentSetPlan.Steps`); null when no step was refused.
- `GameError { get; init; } -> int` — The game's error code of that step (0x11 refused, 0x15 no item, 0x1f no equipment or no room); 0 none.
- `MayHaveMutated { get; init; } -> bool` — The inventory may differ from both the set and the state before (`EquipmentSetStatus.InvariantFailure`).
- `Ok { get; } -> bool` — True for `EquipmentSetStatus.Done`, `EquipmentSetStatus.NoChange` and `EquipmentSetStatus.Simulated`.
- `Player { get; init; } -> EntityId` — The player.
- `Reason { get; init; } -> string?` — Why, for anything but Done, NoChange and Simulated.
- `Status { get; init; } -> EquipmentSetStatus` — The outcome.
- `Ticket { get; init; } -> ulong` — kiln.items' ticket of the request (0 when it was refused before it was queued).

## EquipmentSetScope `0.2.4` — Where an `EquipmentSet` is valid: this process, this server world, this life of the player.
- `EquipmentSetScope(Guid ProcessSession, ulong WorldEpoch, EventEntityKey Player)`
- `Player { get; init; } -> EventEntityKey` — The player's life.
- `ProcessSession { get; init; } -> Guid` — The process's session nonce (kiln.window_clock).
- `WorldEpoch { get; init; } -> ulong` — The server world it was made in.

## EquipmentSetSelection `0.2.4` — What an equipment slot holds or is to hold: `EmptyEquipment`, `InstanceEquipment` (one item with its own entity: gear, a ring) or `StackEquipment` (a plain stack with...
- `EquipmentSetSelection(EquipmentSetSelection original)`

## EquipmentSetStatus `0.2.4` — How an `Items.EquipSet` ended.
enum: Done, NoChange, Simulated, Canceled, StaleSnapshot, Refused, CommitRolledBack, Dropped, InvariantFailure, Unavailable

## EquipmentSetStep `0.2.4` — One step of an `EquipmentSetPlan`: one of the game's equip or unequip calls, in the order the transaction would run them.
- `EquipmentSetStep(int Index, EquipmentSlot Target, EquipmentSetSelection Selection)`
- `Index { get; init; } -> int` — Its place in the order, from 0.
- `Selection { get; init; } -> EquipmentSetSelection` — What goes in (`EmptyEquipment`: what is there comes off).
- `Target { get; init; } -> EquipmentSlot` — The equipment slot the call works on.

## EquipmentSlot — One of a player's equipment slots, named and ordered as the game's `SlotSelection.equipment` fields (the same values as Kiln.Players' `PlayerEquipSlot`).
enum: VanityHead, VanityUpperBody, VanityArms, VanityLowerBody, VanityFeet, ArmourHead, ArmourUpperBody, ArmourArms, ArmourLowerBody, ArmourFeet, Ring0, Ring1, RangedWeapon, Shield, Arrow, Spell, FishingBait, HookShot, Glider, Backpack

## EquipmentSlotChange `0.2.4` — One equipment slot a committed set changed: what it held before and after the transaction.
- `EquipmentSlotChange(EquipmentSlot Slot, EquipmentSlotValue Before, EquipmentSlotValue After)`
- `After { get; init; } -> EquipmentSlotValue` — After its commit.
- `Before { get; init; } -> EquipmentSlotValue` — Before the transaction.
- `Slot { get; init; } -> EquipmentSlot` — The equipment slot.

## EquipmentSlotValue `0.2.4` — What one equipment slot held at one moment: the item type, the item entity (none for a plain stack), the inventory slot it sits in and the count.
- `EquipmentSlotValue(ItemId Item, ItemInstanceRef Instance, SlotId Source, int Count)`
- `Count { get; init; } -> int` — How many; 0 when empty.
- `Instance { get; init; } -> ItemInstanceRef` — The item entity; `ItemInstanceRef.None` for a plain stack or an empty slot.
- `Item { get; init; } -> ItemId` — The item type; none when empty.
- `Source { get; init; } -> SlotId` — The inventory slot that holds it (an equipment page's slot); none when empty.

## EquipOptions `0.2.2` — Options of `Items.Equip` (and `EquipOptions.DryRun` of `Items.Unequip`).
enum: None, DryRun, InPlace `0.2.51`

## EquipResult `0.2.2` — What `Items.Equip` or `Items.Unequip` did.
- `EquipResult(ItemsStatus Status, EntityId Player, EquipmentSlot? Slot, bool Unequipped, ItemId Item, EntityId ItemEntity, SlotId From, SlotId To, ItemId Replaced, EntityId ReplacedEntity, SlotId ReplacedTo, string Message, int GameError, int Steps, bool DryRun)`
- `DryRun { get; init; } -> bool` — Run with `EquipOptions.DryRun`: nothing changed.
- `From { get; init; } -> SlotId` — Where the item was.
- `GameError { get; init; } -> int` — The game's error code (0x11 refused, 0x15 no item, 0x1f no equipment or no room); 0 none.
- `Item { get; init; } -> ItemId` — The item put on or taken off; none when nothing was found.
- `ItemEntity { get; init; } -> EntityId` — Its item entity; none for a plain stack (arrows, bait).
- `Message { get; init; } -> string` — Why, for anything but `ItemsStatus.Done`.
- `Ok { get; } -> bool` — True when the item was put on or taken off (a dry run: would have been).
- `Player { get; init; } -> EntityId` — The player character.
- `Reason { get; } -> string?` — Why it did not happen; null when `EquipResult.Ok`.
- `Ref { get; init; } -> ItemInstanceRef` — The item as one particular item (`ItemInstanceRef.None` for a plain stack, or when the capability `items.instances`...
- `Replaced { get; init; } -> ItemId` — An equip: what the equipment slot held before; none when it was empty.
- `ReplacedCount { get; init; } -> int` `0.2.15` — GiveEquip: the number in the old stack (also on DryRun); 0 for ordinary Equip and Unequip.
- `ReplacedEntity { get; init; } -> EntityId` — The item entity of `Replaced`.
- `ReplacedItem { get; } -> ItemId` `0.2.15` — The stack replaced by GiveEquip; an alias of Replaced.
- `ReplacedRef { get; init; } -> ItemInstanceRef` — `EquipResult.Replaced` as one particular item.
- `ReplacedTo { get; init; } -> SlotId` — Where `Replaced` went; none when not found.
- `Slot { get; init; } -> EquipmentSlot?` — The equipment slot: the one asked for, or after an equip into the item's own slot the one it went to; null when unknown.
- `Status { get; init; } -> ItemsStatus` — The outcome.
- `Steps { get; init; } -> int` — Sim steps between the call and the run.
- `To { get; init; } -> SlotId` — Where it is now (a dry run: would be); none when nothing changed.
- `Unequipped { get; init; } -> bool` — True for `Items.Unequip`.

## ExtraEquipmentChangedEvent `0.2.58` — A character's extra equipment changed on the server.
- `Current { get; } -> InventorySlot?` — The new item, or null if empty.
- `DisplayName { get; } -> string` — The slot's display name.
- `Player { get; } -> EntityId` — The character's player entity in this session.
- `Previous { get; } -> InventorySlot?` — The old item, or null if empty.
- `Slot { get; } -> ExtraEquipmentSlot` — The declaration that changed.

## ExtraEquipmentSlot `0.2.58` — One mod-defined equipment slot.
- `Accepts(ItemId item) -> bool` — Whether this item fits, using the same compiled rules as the storage transaction.
- `DisplayName { get; } -> string` — The name on the character sheet, never null.
- `Equip(EntityId player, InventorySlot from) -> Task<MoveResult>` — Moves one item from the character's backpack into this empty slot.
- `Equipped(EntityId player) -> InventorySlot?` — The actual item in this character's slot, or null for empty or unavailable.
- `EquipWorn(EntityId player, EquipmentSlot worn) -> Task<MoveResult>` `1.0.0` — Takes what the character wears in one of the game's own slots into this empty slot: for a mod whose piece used to go...
- `FullId { get; } -> string` — The mod id and slot id separated by a colon.
- `Group { get; } -> string` — The section on the character sheet.
- `Icon { get; } -> ItemId` — The item icon shown when empty.
- `Id { get; } -> string` — The stable id within the declaring mod.
- `Order { get; } -> int` — Placement within the group, lower first.
- `Status(EntityId player) -> PlayerStorageStatus` — Readiness, save pairing and preserved records for this character.
- `Unequip(EntityId player) -> Task<MoveResult>` — Returns the equipped item to the character's backpack.

## ExtraEquipmentSlotView `0.2.58` — A read-only character-sheet slot from the server, on this player's game.
- `Count { get; } -> int` — The equipped count, zero when empty.
- `DisplayName { get; } -> string` — The name of the slot, never null.
- `FullId { get; } -> string` — Mod id and local id, matching ExtraEquipmentSlot.FullId.
- `Group { get; } -> string` — The section where the slot appears.
- `Icon { get; } -> ItemId` — The item icon shown when empty.
- `Item { get; } -> ItemId` — The equipped item, or ItemId.None.
- `Level { get; } -> int` — The equipped item's level, zero when unknown.

## FishCaughtEvent `1.0.0` — A player's catch is about to be handed out: change `FishCaughtEvent.Count`, or cancel so that nothing is handed out.
- `BaseCount { get; } -> int` — The game's own count: 1.
- `Count { get; set; } -> int` — How many the player gets: the registry value and the rules applied, then yours.
- `DisplayName { get; } -> string` — The item's name for players, as `ItemInfo.DisplayName` gives it.
- `Item { get; } -> ItemId` — The item caught.
- `Kind { get; } -> FishingCatch` — A fish, a boot, or treasure.
- `Player { get; } -> EntityId` — Who caught it.
- `SpawnTable { get; } -> Guid` — The spawn table the catch was rolled from (the `game:table_*` entries of the `fishing` registry are these tables)...

## Fishing `1.0.0` — How many items a catch gives.
- `static Available { get; } -> bool` — True when catch rules and `FishCaughtEvent` work here: kiln.items found the game's catch handout on this build, can...
- `static CatchRules() -> IReadOnlyList<FishingRuleInfo>` — Every catch rule in effect, of every mod.
- `static SetCatchRule(FishingRule rule) -> FishingCatchRule` — Sets a rule for how many items a catch gives.

## FishingCatch `1.0.0` — What a catch is, as the game tells its catch templates apart.
enum: Other, Fish, Boot, Treasure

## FishingCatches `1.0.0` — The catches a `FishingRule` is for.
enum: None, Fish, Boot, Treasure, Other, All

## FishingCatchRule `1.0.0` — A catch rule that is set.
- `Dispose() -> void` — Takes the rule away.
- `Rule { get; } -> FishingRule` — What the rule does.

## FishingRule `1.0.0` — How many items a catch hands out.
- `FishingRule(double Factor = 1, FishingCatches Catches = FishingCatches.Fish, int Add = 0, int? Count = null, EntityId Player = default(EntityId), ItemId Item = default(ItemId))`
- `Add { get; init; } -> int` — Added after the factor; may be negative.
- `Catches { get; init; } -> FishingCatches` — Which catches: fish only unless said otherwise.
- `Count { get; init; } -> int?` — The count itself, whatever the factors say.
- `Factor { get; init; } -> double` — Multiplies the count: 3 is three fish per catch.
- `Item { get; init; } -> ItemId` — Only catches of this item.
- `Player { get; init; } -> EntityId` — Only this player's catches.

## FishingRuleInfo `1.0.0` — One rule in effect, of any mod.
- `FishingRuleInfo(FishingRule Rule, string ModId)`
- `ModId { get; init; } -> string` — Whose it is; "kiln" when no loaded mod's.
- `Rule { get; init; } -> FishingRule` — What it does.

## FuelChange — One container a water write changed.
- `FuelChange()`
- `FuelChange(EntityId Container, ItemId Item, SlotId Slot, int Before, int After, int Max)`
- `After { get; init; } -> int` — Units after it (a dry run: what they would be).
- `Before { get; init; } -> int` — Units before the write.
- `Container { get; init; } -> EntityId` — The item entity, or the placed container.
- `Item { get; init; } -> ItemId` — Its item (none for a placed container).
- `Max { get; init; } -> int` — The container's max, in units.
- `Slot { get; init; } -> SlotId` — Where it sits (none for a placed container).

## FuelKeep — An active refill policy (`Fuel.Refill`).
- `Active { get; } -> bool` — True until the policy is disposed.
- `Dispose() -> void` — Stops the policy.
- `Entity { get; } -> EntityId` — The holder or container the policy is on.
- `Inventories { get; } -> bool` — True when `FuelKeep.Entity` is a holder and the policy covers the containers in its inventories; false when it is...
- `Item { get; } -> ItemId` — The item the policy is limited to; none for every container.
- `Origin { get; } -> string` — Id of the mod that set it ("kiln" outside mod code).
- `Policy { get; } -> FuelRefill` — How the water is given back.
- `Refilled -> Action<IReadOnlyList<FuelChange>>?` — Raised on the tick thread (Pre) with the containers this policy refilled since the last call.
- `UnitsAdded { get; } -> long` — Units given back so far.

## FuelLevel — The water a container holds, in units (64 per stock charge).
- `FuelLevel()`
- `FuelLevel(int Units, int Max)`
- `Charges { get; } -> double` — `FuelLevel.Units` in stock charges (64 units each).
- `IsFull { get; } -> bool` — True when the container holds its maximum.
- `Max { get; init; } -> int` — The most it can hold, in units.
- `MaxCharges { get; } -> double` — `FuelLevel.Max` in stock charges (64 units each).
- `Units { get; init; } -> int` — The water the container holds now, in units.

## FuelRefill — How a refill policy gives water back (`Fuel.Refill`).
- `static ChargesPerSecond(double charges, int limitUnits = 0) -> FuelRefill` — `charges` stock charges per second (64 units each).
- `static Full { get; } -> FuelRefill` — Full every step.
- `IsFull { get; } -> bool` — True when the policy keeps containers full every step (`FuelRefill.UnitsPerSecond` is infinite).
- `Limit { get; init; } -> int` — The level kept or refilled to, in units; 0 = each container's max.
- `UnitsPerSecond { get; init; } -> double` — Units per second of game time; `Double.PositiveInfinity` keeps the containers full.

## FuelResult — What a water write did.
- `FuelResult(ItemsStatus Status, EntityId Entity, ItemId Item, int Matched, int Changed, IReadOnlyList<FuelChange> Changes, string Message, int Steps, bool DryRun)`
- `Changed { get; init; } -> int` — How many of them it changed.
- `Changes { get; init; } -> IReadOnlyList<FuelChange>` — The containers it changed: before, after and maximum (only the first 16).
- `DryRun { get; init; } -> bool` — True when nothing was written: the result says what would change.
- `Entity { get; init; } -> EntityId` — The entity the write was for: a holder or the container itself.
- `Item { get; init; } -> ItemId` — The item it was limited to; none when it was not limited.
- `Matched { get; init; } -> int` — How many containers it found.
- `Message { get; init; } -> string` — Why it failed, in words; empty when there is nothing to add.
- `Ok { get; } -> bool` — True when `FuelResult.Status` is `ItemsStatus.Done`, also when nothing needed a change.
- `Status { get; init; } -> ItemsStatus` — How it ended; see the type's summary.
- `Steps { get; init; } -> int` — How many sim steps passed between the request and the write.

## GameItemCatalog `1.0.0` — The items this game knows, from its own data: the game's items and mods' new items with their names in the player's language, categories and ids, on the host, in the...
- `static All { get; } -> IReadOnlyList<GameItemEntry>` — Every item, sorted by category (the game's order; none last) and then by name in the player's language; empty until...
- `static Get(ItemId id) -> GameItemEntry?` — The item with this id, or null (not an item of this game, or the list is not made yet).
- `static Named { get; } -> IReadOnlyList<GameItemEntry>` — The items with a real name (`GameItemEntry.Named`): what a picker offers.
- `static Ready { get; } -> bool` — The list is made (the game's data was read).
- `static Revision { get; } -> long` — Counts up each time the list is made again (another text language, the texts read): a cached filter of yours is out...
- `static Search(string? search, ItemCategory? category = null) -> IReadOnlyList<GameItemEntry>` — The named items (`GameItemCatalog.Named`) that match `search` (`GameItemEntry.Matches`), in the list's order...

## GameItemEntry `1.0.0` — An item of `GameItemCatalog`: the game's own or a mod's new item, as this game knows it.
- `GameItemEntry(ItemId Id, string DisplayName, string? EnglishName, ItemCategory? Category, string? DebugName, bool Named)`
- `Category { get; init; } -> ItemCategory?` — Its category, or null when neither the world nor the shipped catalog has one (a mod's new item on a joined client).
- `DebugName { get; init; } -> string?` — The game's debug name ("Material_T1_Wood_Logs") where Kiln knows it, or null.
- `DisplayName { get; init; } -> string` — The item's name for players, never null or empty, including when initialized or copied with an empty name: in that...
- `EnglishName { get; init; } -> string?` — The English name Kiln ships for it, or null (a mod's new item; an item the game has no text for).
- `Id { get; init; } -> ItemId` — The item's id.
- `Matches(string? search) -> bool` — Whether every word of `search` (split at spaces; case and accents ignored) is in the item's name, its English name...
- `Named { get; init; } -> bool` — The name is a real one (the game's, Kiln's English, a mod's), not one made from the debug name: the items a player...

## Gathering `1.0.0` — Fresh rewards from gathering: who gets what, and when.
- `static Available { get; } -> bool` — True when `Gathering.OnReward` works here: kiln.items found every place on this build where the game hands a fresh...
- `static OnReward(Action<GatherReward> handler, int priority = 0) -> IDisposable` — Calls `handler` for every fresh reward, once, after the game's own bonuses and before the items go into the bag or...

## GatherLine `1.0.0` — One item of a `GatherReward`.
- `Added { get; } -> bool` — True when a mod added this line.
- `Amount { get; set; } -> int` — How many.
- `DisplayName { get; } -> string` — The item's name for players, as `ItemInfo.DisplayName` gives it; "Nothing" when `GatherLine.Item` is none.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `GatherLine.DisplayName` comes from.
- `GameAmount { get; } -> int` — The game's own amount here, its bonuses included, whatever other handlers did; 0 for an added line.
- `GameItem { get; } -> ItemId` — The game's own item here, whatever other handlers did; none for an added line.
- `Item { get; set; } -> ItemId` — The item.
- `Level { get; } -> int` — The level the game rolled for it (`GatherSource.Breakable`); 0 otherwise.

## GatherReward `1.0.0` — A fresh reward that is about to be delivered (`Gathering.OnReward`): a plant taken, one blow on a tree or a rock, one dig, one broken object.
- `Add(ItemId item, int amount) -> GatherLine` — One more item.
- `Causer { get; } -> EntityId` — The entity that did it: the player, a bomb, a trap, a creature; none when the game does not say.
- `Clear() -> void` — Takes every line out: nothing is given.
- `DisplayName { get; } -> string` — The name of what was gathered from, as `TemplateInfo.DisplayName` gives it; a word for the source when it has no...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `GatherReward.DisplayName` comes from.
- `Entity { get; } -> EntityId` — What was gathered from; none for `GatherSource.Terrain`.
- `Id { get; } -> ulong` — This reward's number, never used twice while the server runs.
- `Last { get; } -> bool` — True when this used it up: the tree falls, the rock is gone, the plant is taken.
- `Lines { get; } -> IReadOnlyList<GatherLine>` — What is delivered: the game's lines as the handlers before yours left them.
- `Planted { get; } -> bool?` — Whether a player planted it (a crop on a farm) or it grew there by itself; null when that is not known and for...
- `Player { get; } -> EntityId` — The player who did it, also through a bomb they threw; none when nobody did, a creature or a trap did, or the game...
- `Position { get; } -> WorldPosition?` — Where it was gathered (metres); null when it could not be read.
- `Remove(GatherLine line) -> bool` — Takes a line out: that part is not given.
- `Source { get; } -> GatherSource` — What gave it.
- `Template { get; } -> Guid` — The template of `GatherReward.Entity`: the kind of plant, tree, rock or barrel (`Spawn.Template` has its name).
- `ToBag { get; } -> bool` — True when it goes into an inventory at once; false when it is laid on the ground.

## GatherSource `1.0.0` — What gave a fresh reward.
enum: None, Plant, Node, Terrain, Breakable, Regrowth, Fishing

## Gear — Gear parameters for `Items.Give`.
- `Gear()`
- `Gear(int? Level = null, ItemRarity? Rarity = null)`
- `Deconstruct(out int? Level, out ItemRarity? Rarity) -> void`
- `Equals(Gear other) -> bool`
- `GemSlot { get; init; } -> bool` — A weapon gets an empty gem slot when the game's own roll at creation gave none.
- `Level { get; init; } -> int?` — The item's level; null for the game's default (a random roll in the item's level range).
- `static operator !=(Gear left, Gear right) -> bool`
- `static operator ==(Gear left, Gear right) -> bool`
- `Rarity { get; init; } -> ItemRarity?` — The item's rarity; null for the game's default (the item's own rarity, or Common for an item with `generateRarity` set).
- `Unlocked { get; init; } -> int?` — Upgrades (perks) unlocked at creation.

## GearChangedEvent `0.2.12` — An item's enhancement slots, unlocked enhancements, perk choices, level or repaired durability changed.
- `Changed { get; } -> GearChanges` — What changed between `GearEvent.Before` and `GearEvent.After`.

## GearChanges `0.2.12` — What a gear write changed (`GearResult.Changed`).
enum: None, Enhancements, Level, Durability, DurabilityRefresh, DurabilityMax, Perks `0.2.57`, Configs `0.2.63`

## GearChangeSource `0.2.12` — What wrote a gear change (`GearEvent.Source`).
enum: Code, Upgrade, Game

## GearEnhancedEvent `0.2.12` — How many of an item's enhancements are unlocked changed: a player unlocked one at the workbench (`GearChangeSource.Game`), `Items.SetEnhancements`, or a lower rarity...
- `From { get; } -> int` — Unlocked before.
- `To { get; } -> int` — Unlocked now.

## GearEvent `0.2.12` — Base of the gear events.
- `After { get; } -> GearState` — The item after it.
- `Before { get; } -> GearState` — The item before the change.
- `Item { get; } -> ItemInstanceRef` — The item.
- `Origin { get; } -> string` — Id of the mod that wrote it ("kiln" outside mod code; "game" for `GearChangeSource.Game`).
- `Source { get; } -> GearChangeSource` — What made the change.

## GearLayout `0.2.34` — A player's gear and the player's own backpack and storage cells, changed together: up to 20 gear slots (`GearLayoutSlot`) and up to 32 cells that must be empty now...
- `GearLayout(EquipmentSetScope Scope, IReadOnlyList<GearLayoutSlot> Slots, IReadOnlyList<SlotId>? ExpectEmpty = null)`
- `ExpectEmpty { get; init; } -> IReadOnlyList<SlotId>` — The cells that must be empty now (a copy; empty when none were given).
- `Ranged { get; init; } -> RangedLayout?` `0.2.35` — Optional staff/bow selection in the same transaction.
- `Scope { get; init; } -> EquipmentSetScope` — This process, this server world and this session of the player.
- `Slots { get; init; } -> IReadOnlyList<GearLayoutSlot>` — The gear slots (a copy of the list it was made with).

## GearLayoutCellChange `0.2.34` — One backpack or storage cell a committed layout changed.
- `GearLayoutCellChange(SlotId Cell, EquipmentSlotValue Before, EquipmentSlotValue After)`
- `After { get; init; } -> EquipmentSlotValue` — What it holds after the commit.
- `Before { get; init; } -> EquipmentSlotValue` — What it held before (none: empty).
- `Cell { get; init; } -> SlotId` — The cell.

## GearLayoutResult `0.2.34` — What `Items.EquipLayout` did.
- `GearLayoutResult(GearLayoutStatus Status, string? Reason, EntityId Player, ulong Ticket, DecisionId? Decision, bool DryRun, bool Committed, int? FailedStep, int GameError, IReadOnlyList<EquipmentSlotChange> Slots, IReadOnlyList<GearLayoutCellChange> Cells)`
- `Cells { get; init; } -> IReadOnlyList<GearLayoutCellChange>` — The backpack and storage cells a commit changed (a copy).
- `Committed { get; init; } -> bool` — The game's commit ran.
- `Decision { get; init; } -> DecisionId?` — The `PlayerEquippingEvent` decision; null when none was filed.
- `DryRun { get; init; } -> bool` — Asked with `EquipOptions.DryRun`.
- `FailedStep { get; init; } -> int?` — The step the game refused, or that found an item not where the plan put it; null for none.
- `GameError { get; init; } -> int` — The game's error code of that step; 0 none.
- `Indeterminate { get; } -> bool` — True for `GearLayoutStatus.Indeterminate`: something may have changed; read the gear and the storages back before...
- `Ok { get; } -> bool` — True for Done, NoChange and Simulated.
- `Player { get; init; } -> EntityId` — The player.
- `RangedCell { get; init; } -> SlotId` `0.2.35` — The selected ranged cell after the layout; guaranteed by the executor's final check on Done.
- `Reason { get; init; } -> string?` — Why, for anything but Done, NoChange and Simulated; it starts with its code (`Stale: ...`, `NoRoom: ...`...
- `Slots { get; init; } -> IReadOnlyList<EquipmentSlotChange>` — The equipment slots a commit changed (a copy).
- `Status { get; init; } -> GearLayoutStatus` — The outcome.
- `Ticket { get; init; } -> ulong` — kiln.items' ticket (0 when refused before it was queued).
