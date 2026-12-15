# Items (Kiln.Items): part 1 of 2

## AmmoKinds `0.2.16` — Kinds of ammunition, for `StorageFilter.Ammunition`.
enum: Arrow, Spell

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

## CostDisposition `0.2.33` — How a committed cost compares with what was asked.
enum: None, Exact, WearWaivedByWorld, ModifiedByOtherMod, Partial

## CostKind `0.2.33` — What a cost does.
enum: StackTake, GearWear, StackRefund, GearRestore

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
- `Unlocked { get; init; } -> int?` — Upgrades (perks) unlocked at creation, as the workbench's upgrade does it: each raises the level by 1.

## GearChangedEvent `0.2.12` — An item's enhancement slots, unlocked enhancements, perk choices, level or repaired durability changed.
- `Changed { get; } -> GearChanges` — What changed between `GearEvent.Before` and `GearEvent.After`.

## GearChanges `0.2.12` — What a gear write changed (`GearResult.Changed`).
enum: None, Enhancements, Level, Durability, DurabilityRefresh, DurabilityMax, Perks `0.2.57`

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

## GearLayoutSlot `0.2.34` — One gear slot of an `GearLayout`: what it holds now and what it holds afterwards.
- `GearLayoutSlot(EquipmentSlot Slot, ItemInstanceRef Worn, SlotId ReturnTo, ItemInstanceRef Incoming, SlotId Source)`
- `static Clear(EquipmentSlot slot, ItemInstanceRef worn, SlotId returnTo) -> GearLayoutSlot` — The slot holds `worn`, which goes to `returnTo`; the slot is left empty.
- `static Empty(EquipmentSlot slot) -> GearLayoutSlot` — The slot must be empty now and stays empty (an expectation only).
- `static Fill(EquipmentSlot slot, ItemInstanceRef incoming, SlotId source) -> GearLayoutSlot` — The slot is empty now and gets `incoming` from `source`.
- `Incoming { get; init; } -> ItemInstanceRef` — The item the slot holds afterwards (with its kiln.items stamp), or none.
- `static Replace(EquipmentSlot slot, ItemInstanceRef worn, SlotId returnTo, ItemInstanceRef incoming, SlotId source) -> GearLayoutSlot` — The slot holds `worn`, which goes to `returnTo`; it gets `incoming` from `source`.
- `ReturnTo { get; init; } -> SlotId` — Where `Worn` goes: empty now, or the `Source` of an item this layout equips (its replacement's own cell, say).
- `Slot { get; init; } -> EquipmentSlot` — A gear slot: vanity, armour, the rings, the shield, the hook or the glider (not the ranged weapon, arrow, spell and...
- `Source { get; init; } -> SlotId` — Where `Incoming` is now.
- `Worn { get; init; } -> ItemInstanceRef` — The item the slot holds now (with its kiln.items stamp), or none.

## GearLayoutStatus `0.2.34` — How an `Items.EquipLayout` ended.
enum: Done, NoChange, Simulated, Canceled, Stale, Refused, CommitRolledBack, Dropped, Indeterminate, Unavailable, Unsupported `0.2.35`

## GearRarityChangedEvent `0.2.12` — An item's rarity changed (its enhancement slots): see `GearEvent`.
- `From { get; } -> ItemRarity` — The rarity before.
- `To { get; } -> ItemRarity` — The rarity now.

## GearResult `0.2.12` — The result of a gear write.
- `GearResult(GearStatus Status, ItemInstanceRef Item, GearState? Before, GearState? After, GearChanges Changed, string Message, int Steps, bool DryRun)`
- `After { get; init; } -> GearState?` — The item after the write, or the expected result of a dry run.
- `Before { get; init; } -> GearState?` — The item before the write; null when it never ran or the item was not found.
- `Changed { get; init; } -> GearChanges` — What changed (a dry run: would change).
- `DryRun { get; init; } -> bool` — Run with `GearWriteOptions.DryRun`: nothing changed.
- `Item { get; init; } -> ItemInstanceRef` — The item.
- `Kept { get; init; } -> bool` — Kiln keeps a value with this item and reapplies it after a load.
- `Message { get; init; } -> string` — Why, for anything but `GearStatus.Done`.
- `Ok { get; } -> bool` — True when the write was made (a dry run: would be).
- `Reason { get; } -> string?` — Why it did not happen; null when `GearResult.Ok`.
- `Status { get; init; } -> GearStatus` — The outcome.
- `Steps { get; init; } -> int` — Sim steps between the call and the write.

## GearState `0.2.12` — One item's rarity, enhancements, level and durability as the server's world has them now (`Items.GearOf`).
- `GearState(ItemInstanceRef Item, ItemId Type, ItemRarity Rarity, ItemRarity TypeRarity, ItemRarity MaxRarity, int Level, int BaseLevel, int Enhancements, int Unlocked, int MaxLevel, bool HasSocket, int? Durability, int? DurabilityMax, IReadOnlyList<PerkSlot> Perks)`
- `BaseLevel { get; init; } -> int` — `GearState.Level` without the unlocked enhancements: the level it was made at, inside the type's level range.
- `Durability { get; init; } -> int?` — Its durability now; null when it has none.
- `DurabilityMax { get; init; } -> int?` — Its max durability; null when it has none.
- `Enhancements { get; init; } -> int` — How many enhancement slots it has (rarity + 1; 0 when it has none).
- `HasEnhancementSlots { get; init; } -> bool` — The item has enhancement slots at all (the game's PerkContainerNew): only then can its rarity change.
- `HasSocket { get; init; } -> bool` — It has a gem socket (the game's HasWeaponGemSlot item state).
- `IsEquipped { get; init; } -> bool` — A player wears or holds it in an equipment slot.
- `Item { get; init; } -> ItemInstanceRef` — The item.
- `Level { get; init; } -> int` — Its level, the unlocked enhancements included (the game's Level attribute; the shown level when it has none).
- `MaxLevel { get; init; } -> int` — The level it reaches with every slot unlocked (the game's "LEVEL x/max").
- `MaxRarity { get; init; } -> ItemRarity` — The highest rarity its type has a perk slot for: the most `Items.SetRarity` gives without...
- `Perks { get; init; } -> IReadOnlyList<PerkSlot>` — The five enhancement slots.
- `Rarity { get; init; } -> ItemRarity` — Its rarity: its enhancement slots - 1 (the game's itemRarityOf), or the type's rarity when the item has no...
- `ShownLevel { get; init; } -> int` — The level the game derived and sends to players (`ItemState.itemLevelUi`): it follows a change in the next step.
- `ShownRarity { get; init; } -> ItemRarity` — The rarity the game derived and sends to players (`ItemState.itemRarityUi`): it follows a change in the next step.
- `Type { get; init; } -> ItemId` — Its item type.
- `TypeLevelMax { get; init; } -> int` — The highest level of the type's level range (0: none).
- `TypeLevelMin { get; init; } -> int` — The lowest level of the type's level range (0: none).
- `TypeRarity { get; init; } -> ItemRarity` — The rarity its type names (`ItemInfo.rarity`).
- `Unlocked { get; init; } -> int` — How many of them are unlocked.

## GearStatus `0.2.12` — What a gear write did (`GearResult.Status`); the values are kiln.items' own.
enum: Done, Stale, NotGear, NoSlot, OutOfRange, Equipped, Unavailable, Dropped, Refused

## GearUpgradedEvent `0.2.12` — An upgrade happened: it succeeded (`UpgradeStatus.Done`) or its roll failed (`UpgradeStatus.Failed`).
- `Item { get; } -> ItemInstanceRef` — The item (after a won socket, the re-created one).
- `Origin { get; } -> string` — Id of the mod that asked ("kiln" outside mod code).
- `Player { get; } -> EntityId` — The player it ran for.
- `Result { get; } -> UpgradeResult` — What happened.
- `Succeeded { get; } -> bool` — It succeeded.

## GearUpgradingEvent `0.2.12` — An upgrade is about to run (`Items.UpgradeRarity`, from code or a station's interaction), after its checks and before anything is paid or rolled.
- `Chance { get; set; } -> double` — 0 to 1: the chance of success (a value outside is clamped; not a number counts as 0).
- `Cost { get; set; } -> IReadOnlyDictionary<ItemId, int>` — What it costs, by item (already scaled by the item's level; empty: free).
- `From { get; } -> ItemRarity` — Its rarity now.
- `Gear { get; } -> GearState` — The item now.
- `Item { get; } -> ItemInstanceRef` — The item.
- `Origin { get; } -> string` — Id of the mod that asked ("kiln" outside mod code).
- `Player { get; } -> EntityId` — The player it runs for.
- `Rule { get; } -> string?` — The rule's id when it is a block (`"mod:name"`); null for a rule made in code.
- `To { get; } -> ItemRarity` — The rarity the upgrade reaches.

## GearValues `0.2.12` — One item's values beyond its game components (`Items.ValuesOf`).
- `GearValues(ItemInstanceRef Item, double Power, double Armor, int? KeptBaseLevel, int? KeptDurabilityMax, bool Kept)`
- `Armor { get; init; } -> double` — The multiplier of the armour it adds to its wearer (1: its own).
- `Item { get; init; } -> ItemInstanceRef` — The item.
- `Kept { get; init; } -> bool` — The values above are kept with the item through saves and restarts (Kiln's item data is on).
- `KeptBaseLevel { get; init; } -> int?` — A base level outside its type's range that Kiln keeps and writes again after each load...
- `KeptDurabilityMax { get; init; } -> int?` — A max durability Kiln keeps and writes again after each load (`Items.SetDurabilityMax`); null: none.
- `Power { get; init; } -> double` — The multiplier of its power (1: its own).

## GearValuesResult `0.2.12` — What `Items.SetPower` or `Items.SetArmor` did.
- `GearValuesResult(GearValuesStatus Status, ItemInstanceRef Item, double Power, double Armor, bool Kept, string Message)`
- `Armor { get; init; } -> double` — Its armour multiplier now.
- `Item { get; init; } -> ItemInstanceRef` — The item.
- `Kept { get; init; } -> bool` — Kiln keeps the multipliers with the item through saves and restarts (item data).
- `Message { get; init; } -> string` — Why, for anything but `GearValuesStatus.Done`.
- `Ok { get; } -> bool` — True when the value is set.
- `Power { get; init; } -> double` — Its power multiplier now.
- `Reason { get; } -> string?` — Why it did not happen; null when `GearValuesResult.Ok`.
- `Status { get; init; } -> GearValuesStatus` — The outcome.

## GearValuesStatus `0.2.12` — What `Items.SetPower` and `Items.SetArmor` did.
enum: Done, Stale, Full

## GearWriteOptions `0.2.12` — Options of `Items.SetRarity`, `Items.SetEnhancements` and `Items.SetLevel`.
- `AllowEmptySlot { get; init; } -> bool` — Give a rarity whose enhancement slot the item's type has no perk for: the slot exists and can be unlocked (a level)...
- `AnyLevel { get; init; } -> bool` — `Items.SetLevel` only: allow a level whose base (the level without the unlocked enhancements) is outside the item...
- `static Default { get; } -> GearWriteOptions` — The defaults: durability `DurabilityRule.KeepRatio`, no empty slot, equipped items allowed.
- `DryRun { get; init; } -> bool` — Say what would change, change nothing.
- `Durability { get; init; } -> DurabilityRule` — What happens to durability (default `DurabilityRule.KeepRatio`).
- `RefuseEquipped { get; init; } -> bool` — Refuse (`GearStatus.Equipped`) when a player wears or holds the item.

## GiveEquipOptions `0.2.15` — Options of Items.GiveEquip.
- `DryRun { get; init; } -> bool` — Run the transaction and roll it back, creating no item entity and changing nothing.
- `Replaced { get; init; } -> Replaced` — Where the old stack goes; defaults to Backpack.

## GiveOptions — Options of `Items.Give` and the calls like it.
enum: None, Notify, AllOrNothing, NoMerge, DryRun

## GiveOrDropResult `0.2.56` — What `Items.GiveOrDrop` did.
- `GiveOrDropResult(ItemsResult Given, int Dropped, EntityId Drop, string? Reason)`
- `DisplayName { get; } -> string` — The item's name, never null or empty (the game's name, or Kiln's name for an item it does not know).
- `Drop { get; init; } -> EntityId` — The pickup that dropped; none when nothing dropped.
- `Dropped { get; init; } -> int` — How many dropped at the holder's feet because they did not fit.
- `Given { get; init; } -> ItemsResult` — The give into the inventory.
- `Ok { get; } -> bool` — Every one requested arrived: given, or dropped.
- `Reason { get; init; } -> string?` — Why some were neither given nor dropped; null when all arrived.

## InstanceEquipment `0.2.4` — One item instance.
- `InstanceEquipment(ItemInstanceRef Item)`
- `Item { get; init; } -> ItemInstanceRef` — The item.

## InventoryCategory — What a linked inventory is for (InventorySetup link category).
enum: None, Customization, Equipment, Currency, Generic, Virtual

## InventoryContents — An entity's inventory: every slot of every linked 8-slot inventory, in link order.
- `InventoryContents(EntityId Entity, bool Initialized, byte SetupFlags, int GenericSlots, int AvailableSlots, IReadOnlyList<(EntityId Inventory, InventoryCategory Category)> Inventories, IReadOnlyList<InventorySlot> Slots)`
- `AvailableSlots { get; init; } -> int` — The setup's `availableSlotCount`.
- `Count(ItemId item) -> int` — How many of `item` the inventory holds.
- `Entity { get; init; } -> EntityId` — The inventory owner that was read.
- `FreeSlots(InventoryCategory category = InventoryCategory.Generic) -> int` — How many empty slots there are in inventories of `category`.
- `GenericSlots { get; init; } -> int` — The setup's `genericSlotCount`.
- `Initialized { get; init; } -> bool` — True when the game has set up the owner's inventories; false means the other values are not meaningful yet.
- `Inventories { get; init; } -> IReadOnlyList<(EntityId Inventory, InventoryCategory Category)>` — The inventory entities of the setup, in link order, each with its category.
- `IsNpc { get; } -> bool` — True when the setup is flagged as an NPC's.
- `IsPlayer { get; } -> bool` — True when the setup is flagged as a player's.
- `SetupFlags { get; init; } -> byte` — The game's InventorySetup flag byte.
- `Slots { get; init; } -> IReadOnlyList<InventorySlot>` — Every slot of every linked inventory, in link order (empty ones included).
- `UsedSlots { get; } -> int` — How many slots hold an item.

## InventoryKinds — Which kinds of inventory owner `Items.FindInventories` looks for.
enum: Containers, Players, Npcs, NonEmpty, PlayerStorage `0.2.16`, All

## InventoryOwnerInfo `0.2.17` — An inventory owner and its kind (`Items.FindInventoryOwners`).
- `InventoryOwnerInfo()`
- `InventoryOwnerInfo(EntityId Entity, InventoryOwnerKind Kind)`
- `Entity { get; init; } -> EntityId` — The entity that owns the inventory.
- `Kind { get; init; } -> InventoryOwnerKind` — What it is, as far as Kiln can prove it.

## InventoryOwnerKind `0.2.17` — What an inventory owner is, as far as Kiln can prove it (`Items.FindInventoryOwners`).
enum: Unknown, Player, Npc, PlayerStorage, ProductionStation, BaseStorage

## InventorySlot — One slot of an inventory.
- `InventorySlot(SlotId Slot, ItemId Item, int Count, EntityId ItemEntity, int Level, ItemRarity? Rarity, InventoryCategory Category, int Link, bool IsGear, bool IsEquipped, bool IsBroken, ushort ItemState)`
- `Category { get; init; } -> InventoryCategory` — The category of the inventory link the slot sits in.
- `Count { get; init; } -> int` — How many of it are in the slot.
- `DisplayName { get; } -> string` `0.2.32` — The name players see in the slot: the `ItemInfo.DisplayName` chain's name of `InventorySlot.ShownItem` (since...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `InventorySlot.DisplayName` comes from (`DisplayNameSource.Derived` for an empty slot too).
- `IsBroken { get; init; } -> bool` — True when the item is broken (no durability left).
- `IsEmpty { get; } -> bool` — True when the slot holds no item or a count of 0.
- `IsEquipped { get; init; } -> bool` — True when the item is equipped.
- `IsGear { get; init; } -> bool` — True for gear: the slot holds an item entity with a level and a rarity.
- `Item { get; init; } -> ItemId` — The item in the slot; `ItemId.None` when it is empty.
- `ItemEntity { get; init; } -> EntityId` — The item entity of a piece of gear, tool or can; none for a plain stack.
- `ItemState { get; init; } -> ushort` — The game's raw ItemState bits of the item (`itemState`; for example 0x100 is HasWeaponGemSlot).
- `Level { get; init; } -> int` — The item's level; meaningful for gear.
- `Link { get; init; } -> int` — The index of that link in the owner's inventory setup.
- `MoveMark { get; init; } -> ulong` `0.2.40` — The item's move mark at this read (since 0.2.0-dev.32.12): kiln.items gives the item a new one whenever it moves, by...
- `Rarity { get; init; } -> ItemRarity?` — The item's rarity; null when the game reports none for the slot.
- `Ref { get; init; } -> ItemInstanceRef` — The item in this slot as one particular item, with the stamp kiln.items gave it at this read: equal to the `Ref` of...
- `ShownItem { get; } -> ItemId` `0.2.34` — The item the game shows in this slot (since 0.2.0-dev.32.1): `InventorySlot.Item`, except in a building tool's slot...
- `Slot { get; init; } -> SlotId` — The slot (inventory entity and index).

## InventorySnapshotToken `0.2.4` — An opaque snapshot of a player's inventory that a set change is checked against (kiln.items keeps the snapshot; this is its name).
- `InventorySnapshotToken()`
- `InventorySnapshotToken(ulong Value, ulong WorldEpoch, EntityId Player)`
- `Player { get; init; } -> EntityId` — The player.
- `Value { get; init; } -> ulong` — The token, never 0 for a real snapshot.
- `WorldEpoch { get; init; } -> ulong` — The server world it was taken in.

## InventoryTransferEvent — The game's quick stack or move all ran and kiln.items saw it: posted on the tick thread in the Pre after the step it ran in, while a handler subscribes (otherwise...
- `ByMod { get; } -> bool` — A `Items.QuickStack` or `Items.MoveAll` of a mod, not the game's own caller.
- `Canceled { get; } -> bool` — A rule canceled the game's transfer.
- `From { get; } -> EntityId` — The inventory owner the items left.
- `Kept { get; } -> int` — Stacks hidden from the game's transfer by rules.
- `Kind { get; } -> TransferKind` — Which transfer it was: quick stack or move all.
- `Moved { get; } -> int` — Items the game's transfer moved.
- `Player { get; } -> EntityId` — Whichever of `InventoryTransferEvent.From` and `InventoryTransferEvent.To` is a player's inventory; none if neither.
- `Step { get; } -> ulong` — The sim step it ran in.
- `To { get; } -> EntityId` — The inventory owner they entered.

## ItemCategory — The game's ItemCategory (ItemInfo +0xCC).
enum: Customization, Equipment, Weapons, Tools, Instrument, FishingRod, BuildTools, Consumables, Ammunition, Materials, Blueprints, Currency, Collectibles, AnimalFood, WeaponGem, ColorPalette

## ItemChange — One slot a transaction changed.
- `ItemChange()`
- `ItemChange(SlotId Slot, ItemId Item, int Amount, EntityId ItemEntity)`
- `Amount { get; init; } -> int` — How many were put in (a give) or taken out (a take).
- `Item { get; init; } -> ItemId` — The item put into or taken out of it.
- `ItemEntity { get; init; } -> EntityId` — The item entity of a piece of gear: a give, the one the game created (none in a dry run); a take, the one it destroyed.
- `Ref { get; init; } -> ItemInstanceRef` — The item entity as one particular item, with the stamp kiln.items gave it at the commit (a give: the item the game...
- `Slot { get; init; } -> SlotId` — The slot that changed.

## ItemCosts `0.2.33` — Exact costs from a selected slot, with receipts (kiln.item_costs).
- `static Check(ItemSelection selection, int amount, bool allowBreak = false) -> string?` — Whether `selection` could pay `amount` now (items for a stack, durability units for gear): null when it could; else...
- `static Choose(EntityRef owner, ItemId item, int count = 1) -> ItemSelection?` — The first slot of `owner`'s inventories (in their link order) holding a plain stack of at least `count` of `item`...
- `const MaxCount = 100000 -> int` — The most items one stack cost moves.
- `const MaxWear = 32767 -> int` — The most durability units one gear cost moves.
- `static Refund(CostReceipt receipt, Guid requestId) -> Task<CostReceipt>` — Gives back what a committed receipt took: its items to the same owner (its slot preferred; stacks are fungible, so...
- `static Refund(CostReceipt receipt, Guid requestId, EntityRef holder) -> Task<CostReceipt>` — As `ItemCosts.Refund`, into `holder`'s inventories: the same person in a later session (a player who left after...
- `static StacksAvailable { get; } -> bool` — True when stack costs can be submitted (capability `items.costs.exact`).
- `const StacksCapability = "items.costs.exact" -> string` — The capability of stack takes and stack refunds.
- `static Take(ItemSelection selection, int count, Guid requestId) -> Task<CostReceipt>` — Takes `count` items from the selected plain stack, from that slot only, all or nothing.
- `static Wear(ItemSelection selection, int units, Guid requestId, bool allowBreak = false) -> Task<CostReceipt>` — Takes `units` durability off the selected gear item through the game's own durability debit (other loaders' hooks on...
- `static WearAvailable { get; } -> bool` — True when gear costs can be submitted (capability `items.costs.wear`).
- `const WearCapability = "items.costs.wear" -> string` — The capability of gear wear and gear restores.

## ItemCostSettledEvent `0.2.33` — A cost was paid, or may have been (its receipt is `CostState.Committed` or `CostState.Uncertain`): posted on the tick thread when the receipt arrives, before the...
- `Origin { get; } -> string` — The mod that asked ("kiln" outside mod code).
- `Receipt { get; } -> CostReceipt` — The receipt.

## ItemInfo — An item definition from the server world's item registry.
- `ItemInfo(ItemId Id, string Name, string? DisplayName, int MaxStack, ItemCategory Category, ItemRarity Rarity, bool IsGear, int LevelMin, int LevelMax, byte EquipSlot, uint Flags, Guid Guid)`
- `Category { get; init; } -> ItemCategory` — The game's category of the item.
- `DisplayName { get; init; } -> string?` — The name players see, never null or empty (since 0.2.0-dev.31.35; before, the shipped catalog's English name or...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `ItemInfo.DisplayName` comes from: `DisplayNameSource.Derived` when no source has a name for the item.
- `EquipSlot { get; init; } -> byte` — The game's equipment slot type of the item.
- `Flags { get; init; } -> uint` — The game's raw ItemFlag bits.
- `Guid { get; init; } -> Guid` — The item's GUID in the game's registry.
- `Id { get; init; } -> ItemId` — The item's id, the hash of its `Guid` (see `ItemId.FromGuidBytes`).
- `IsBlueprint { get; } -> bool` — Blueprints and other unlock items (ItemFlag IsBlueprint).
- `IsGear { get; init; } -> bool` — True for gear: an item with a level, a rarity and perks.
- `Label { get; } -> string` — The same as `ItemInfo.DisplayName`, never null (kept for mods built before 0.2.0-dev.31.35, when it was the catalog...
- `LevelMax { get; init; } -> int` — The highest level the item rolls at.
- `LevelMin { get; init; } -> int` — The lowest level the item rolls at.
- `MaxStack { get; init; } -> int` — How many fit in one stack.
- `Name { get; init; } -> string` — The game's debug name, e.g. `Material_T1_Wood_Logs`.
- `Rarity { get; init; } -> ItemRarity` — The item definition's rarity.
- `ShownAs { get; } -> ItemId` `0.2.34` — The item the game shows for this one in an inventory, a tooltip and the hotbar (since 0.2.0-dev.32.1): `ItemInfo.Id`...

## ItemInstanceExtensions — Where an `ItemInstanceRef` is (capability `items.instances`).
- `static Location(this ItemInstanceRef item) -> ItemLocation?` — Where the item is now; null when it is gone or the ref is stale (the id now names another item entity).
