# Items (Kiln.Items): part 2 of 3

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
- `BuffDuration { get; } -> double?` `0.2.71` — The base buff duration in seconds `Items.SetBuffDuration` stamped on this copy; null when it keeps the default (or...
- `ConfigOverrides { get; } -> IReadOnlyDictionary<uint, double>?` `0.2.63` — This copy's numeric impact config overrides in game units, by config ID.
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
enum: Done, Stale, Full, ModUnloaded `1.0.0`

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

## ItemArrival `0.2.74` — Whether what `ItemCosts.Give` gave under a request id is in the player's bag (`ItemCosts.Arrival`).
enum: NotArrived, Arrived, CannotTell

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

## ItemClass `1.0.0` — The class the game names for an item: whose armour, weapon or ammunition it is (`ItemInfo.Class`).
enum: None, Warrior, Mage, Ranger

## ItemClassNames `1.0.0` — Names of `ItemClass` for players, and the way from a skill node's class.
- `static DisplayName(this ItemClass itemClass) -> string` — The class as players read it, in English, never null or empty: "Warrior", "Mage", "Ranger", "None".
- `static FromSkillNode(int classAlignment) -> ItemClass` — The item class of a skill node's class number (`SkillNode.ClassAlignment`, `ClientSkillNode.ClassAlignment`): the...

## ItemCosts `0.2.33` — Exact costs from a selected slot, with receipts (kiln.item_costs).
- `static Arrival(EntityRef player, Guid requestId) -> ItemArrival` `0.2.74` — Whether what `ItemCosts.Give` gave `player` under `requestId` is in their bag: ask after a crash or a restart, once...
- `static Check(ItemSelection selection, int amount, bool allowBreak = false) -> string?` — Whether `selection` could pay `amount` now (items for a stack, durability units for gear): null when it could; else...
- `static Choose(EntityRef owner, ItemId item, int count = 1) -> ItemSelection?` — The first slot of `owner`'s inventories (in their link order) holding a plain stack of at least `count` of `item`...
- `static Give(EntityRef player, ItemId item, int count, Guid requestId) -> Task<CostReceipt>` `0.2.74` — Gives `count` of a plain stack item to `player` under a request id, and keeps the id with the world's save and with...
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

## ItemCount `1.0.0` — An item and how many of it.
- `ItemCount()`
- `ItemCount(ItemId Item, int Count)`
- `Count { get; init; } -> int` — How many.
- `DisplayName { get; } -> string` — The item's name for players, as `ItemInfo.DisplayName` gives it.
- `Item { get; init; } -> ItemId` — The item.

## ItemInfo — An item definition from the server world's item registry.
- `ItemInfo(ItemId Id, string Name, string? DisplayName, int MaxStack, ItemCategory Category, ItemRarity Rarity, bool IsGear, int LevelMin, int LevelMax, byte EquipSlot, uint Flags, Guid Guid)`
- `Category { get; init; } -> ItemCategory` — The game's category of the item.
- `Class { get; init; } -> ItemClass` `1.0.0` — The class the game names for the item: Warrior, Mage, Ranger or None, with what a mod or the server changed...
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

## ItemLocation — Where one item sits: the holder whose inventory holds it (a chest, a player, a villager; a chest's first inventory is the chest itself), the slot, the link of the...
- `ItemLocation()`
- `ItemLocation(EntityId Holder, SlotId Slot, int Link, int FlatSlot)`
- `FlatSlot { get; init; } -> int` — 0-255: the slot number the game's world and character save records use (8 per Generic link, counted over the Generic...
- `Holder { get; init; } -> EntityId` — The entity whose inventory setup links the slot's inventory; `EntityId.None` when the item entity sits in no...
- `IsPlaced { get; } -> bool` — True when the item sits in a slot of a holder's inventory.
- `IsSavedSlot { get; } -> bool` — True when `ItemLocation.FlatSlot` is the slot number of the game's save record.
- `Link { get; init; } -> int` — The inventory setup's link (0-15; an inventory nested in a Virtual link: the outer link); -1 when not placed.
- `Slot { get; init; } -> SlotId` — The slot (inventory entity and index).

## ItemMatches `1.0.0` — Tells whether an item is a certain one, by name or id.
- `static Is(this ItemId item, string nameOrId) -> bool` — Whether this item is the one called `nameOrId`, on a server, a host and a joined client alike.
- `static Is(this PlayerItem item, string nameOrId) -> bool` — Whether the item in a player's hand or slot is the one called `nameOrId`, as `ItemMatches.Is`.

## ItemMoveCause — How Kiln learned that a followed item moved (`ItemMovedEvent.Cause`).
enum: Transaction, Transfer, Observed

## ItemMovedEvent — A followed item moved: another holder or another slot.
- `Cause { get; } -> ItemMoveCause` — How Kiln learned it.
- `From { get; } -> ItemLocation` — Where it was when Kiln saw it last.
- `Item { get; } -> ItemInstanceRef` — The item (the same entity and stamp before and after).
- `Step { get; } -> ulong` — The step it was reported in.
- `To { get; } -> ItemLocation` — Where it is now.

## ItemRarity — The rarity of an item, from Common (the lowest) to Legendary (the highest).
enum: Common, Uncommon, Rare, Epic, Legendary

## Items — Items in inventories: give and take (stacks and gear with a level and rarity), read an entity's inventory, and the game's item catalog.
- `static All { get; } -> IReadOnlyList<ItemInfo>` — Every item of the server world's registry, sorted by debug name; empty until the world has loaded its items (a few...
- `static ArmorAvailable { get; } -> bool` `0.2.12` — True when `Items.SetArmor` can act (capability `items.gear.armor`).
- `static Available { get; } -> bool` — True when the native service is loaded: capability `kiln.items` (`Capabilities.Why` says why not).
- `static CanTransact { get; } -> bool` — True when give/take can run (the service's program runs and its checks passed).
- `static CaptureSet(EntityId player) -> EquipmentSetCaptureResult` `0.2.4` — Reads all 20 equipment slots of `player` as an `EquipmentSet`: the item worn in each (`InstanceEquipment` for an...
- `static CheckedMovesAvailable { get; } -> bool` `0.2.28` — True when `Items.MoveChecked` works right now: moves work (capability `items.move`, and the kiln_items program runs...
- `static CheckedTakesAvailable { get; } -> bool` `0.2.39` — True when `Items.TakeChecked` works here: kiln.items (capability `kiln.items`), and this runtime's kiln.items takes...
- `static ChestMovesAvailable { get; } -> bool` `1.0.0` — Whether kiln.items accepts moves with both owners and a login.
- `static ClassOf(ItemId item) -> ItemClass?` `1.0.0` — The class the game names for an item (`ItemInfo.Class`), on a joined client too, where `Items.Get` has no items.
- `static ConfigWriteAvailable { get; } -> bool` `0.2.63` — True when the server can keep per-copy numeric impact configs.
- `static ContainerName(EntityId entity) -> string?` — The name a player gave an object with the Rename button (a chest, a station), or null when it has none.
- `const ContainerNameMaxBytes = 64 -> int` `0.2.13` — The most bytes of UTF-8 `Items.SetContainerName` takes: what the game's Rename field holds (64).
- `const ContainerNameMaxChars = 48 -> int` `0.2.13` — The most characters (Unicode code points) `Items.SetContainerName` takes: the game's Rename field's limit (48).
- `static ContainerNamesAvailable { get; } -> bool` — True when `Items.ContainerName` can read names on this game build (capability `items.names`).
- `static ContainerRenameAvailable { get; } -> bool` `0.2.13` — True when `Items.SetContainerName` can rename here now: capability `items.rename` (the game build's rename is...
- `static ContentsEventsAvailable { get; } -> bool` `1.0.0` — True when `ContainerContentsEvent` can be posted here: kiln.items reads the game's inventory commit on this build...
- `static DepositArea(EntityId player, DepositTarget target, DepositOptions? options = null) -> Task<AreaDepositResult>` `1.0.0` — Quick-stack the player's bags into matching chests in the same base, in one game transaction.
- `static DepositAreaAvailable { get; } -> bool` `1.0.0` — Whether this runtime supports area deposits.
- `static DepositTargets(EntityId player, DepositTarget target) -> IReadOnlyList<EntityId>` `1.0.0` — The storage chests that accept deposits in this base, in the order tried.
- `static Description(ItemId item) -> string?` `0.2.22` — The item's description in the player's game language: `Items.DescriptionIn` with `null`.
- `static DescriptionIn(ItemId item, string? language) -> string?` `0.2.22` — The item's description in `language` without game markup.
- `static DisplayName(ItemId item) -> string?` `0.2.7` — The item's name for players (since 0.2.0-dev.29.15).
- `static DisplayNameIn(ItemId item, string? language) -> string?` `0.2.22` — The item's name in `language` (a key the game ships, `"de-de"`; null: the player's game language), as...
- `static Equip(EntityId player, SlotId from, EquipmentSlot? slot = null, EquipOptions options = EquipOptions.None, EntityId itemEntity = default(EntityId)) -> Task<EquipResult>` `0.2.2` — Puts an item a player has on: the stack in `from` (a slot of the player's own inventories, or with...
- `static EquipLayout(EntityId player, GearLayout layout, EquipOptions options = EquipOptions.None) -> Task<GearLayoutResult>` `0.2.34` — Changes `player`'s gear and the player's own backpack and storage cells to `layout` in one inventory transaction...
- `static Equipped(EntityId player, EquipmentSlot slot) -> ItemInstanceRef` — The item `player` wears or holds in an equipment slot.
- `static EquipSet(EntityId player, EquipmentSet set, EquipOptions options = EquipOptions.None) -> Task<EquipmentSetResult>` `0.2.4` — Changes `player`'s equipment to `set` in one inventory transaction: every slot the set names changes, or none does...
- `static EquipSet(EquipmentSetPlan plan, EquipOptions options = EquipOptions.None) -> Task<EquipmentSetResult>` `0.2.4` — Applies a plan of `Items.PlanSet`: the set it was made for, checked against the snapshot it holds (anything that...
- `static FindInventories(InventoryKinds kinds = InventoryKinds.Containers) -> IReadOnlyList<EntityId>` — Entities with an initialized inventory of these kinds (one pass over the world's entities).
- `static FindInventoryOwners(InventoryKinds kinds = InventoryKinds.Containers) -> IReadOnlyList<InventoryOwnerInfo>` `0.2.17` — The entities with an initialized inventory of these kinds, as `Items.FindInventories` finds them (the same flags...
- `static FreshRewardsAvailable { get; } -> bool` `1.0.0` — True when `ItemsReceivedEvent.RewardId` can name a fresh reward here: received events are available and...
- `static GearOf(ItemInstanceRef item) -> GearState?` `0.2.12` — One item's rarity, enhancements, level, durability and supported per-copy overrides in the server world.
- `static GearOptionsAvailable { get; } -> bool` — This build supports `Gear.Unlocked` and `Gear.GemSlot` (capability `items.pide_options`; a give with them is...
- `static GearReadAvailable { get; } -> bool` `0.2.12` — True when `Items.GearOf` can read (capability `items.gear.read`).
- `static GearWriteAvailable { get; } -> bool` `0.2.12` — True when `Items.SetRarity`, `Items.SetEnhancements` and `Items.SetLevel` can write (capability `items.gear.write`).
- `static Get(ItemId id) -> ItemInfo?` — The item with this id, or null.
- `static Give(EntityId target, ItemId item, int count = 1, Gear? gear = null, GiveOptions options = GiveOptions.None, SlotId? slot = null) -> Task<ItemsResult>` — Puts `count` x `item` into `target`'s inventory (a player, chest, villager): stacks are topped up first, then empty...
- `static Give(EntityId target, string item, int count = 1, Gear? gear = null, GiveOptions options = GiveOptions.None) -> Task<ItemsResult>` — Give by name or id (see `Items.Lookup`); an unknown name completes with `ItemsStatus.UnknownItem`.
- `static GiveEquip(EntityId player, ItemId item, int count, EquipmentSlot slot, GiveEquipOptions? options = null) -> Task<EquipResult>` `0.2.15` — Creates one stack straight into an empty or occupied equipment slot, atomically.
- `static GiveEquipAvailable { get; } -> bool` `0.2.15` — Whether give-and-equip can run in this server session.
- `static GiveOrDrop(EntityId target, ItemId item, int count = 1, Gear? gear = null, GiveOptions options = GiveOptions.None) -> Task<GiveOrDropResult>` `0.2.56` — Gives `count` x `item` to `target` as `Items.Give` does; what does not fit (a full inventory) drops at the target's...
- `static GiveRecipeResult(EntityId target, uint recipeId, int count = 1, GiveOptions options = GiveOptions.None) -> Task<ItemsResult>` — Creates the outputs of a recipe in `target`'s inventory through the game's own recipe result function, exactly as...
- `static Held(EntityId player) -> ItemInstanceRef` — The item in `player`'s hand: what the running action uses, else the selected action-bar slot (as the game picks it).
- `static IdsOf(string nameOrId) -> IReadOnlyList<ItemId>` `1.0.0` — Every item called `nameOrId`, on a server, a host and a joined client alike (where `Items.Lookup` finds nothing).
- `static InPlaceEquipsAvailable { get; } -> bool` `0.2.51` — True when `Items.Equip` accepts `EquipOptions.InPlace` right now: `items.equip` is running and this runtime resolved...
- `const InventoryKindsCapability = "items.inventory_kinds" -> string` `0.2.17` — The capability row of `Items.FindInventoryOwners`: the kiln.items.inventory_kinds table is here.
- `static LocalExtraEquipment { get; } -> IReadOnlyList<ExtraEquipmentSlotView>` `0.2.58` — This game's own extra equipment slots in sheet order, including empty ones.
- `static Lookup(string nameOrId) -> ItemInfo?` — Finds an item by id ("0x2b0cf1d5", "722268629"), debug name ("Material_T1_Wood_Logs") or display name ("Wood Logs")...
- `const MaxScale = 100 -> double` `0.2.12` — The highest power or armour multiplier.
- `static MayAccessChest(Player player, EntityId chest, bool checkLocks) -> ChestAccessCheck` `1.0.0` — Checks this login's inventory right and the storage owner, for taking or putting.
- `const MinScale = 0.01 -> double` `0.2.12` — The lowest power or armour multiplier.
- `static Move(EntityId from, SlotId slot, EntityId to, int count = 0, MoveOptions options = MoveOptions.None, SlotId? toSlot = null) -> Task<MoveResult>` — Moves a stack, or part of it, from one inventory to another and keeps its state: a piece of gear arrives with its...
- `static MoveAll(EntityId from, EntityId to, MoveOptions options = MoveOptions.None) -> Task<MoveResult>` — Runs the game's own move all from `from` into `to`: every stack that fits.
- `static MoveChecked(EntityId from, InventorySlot expected, EntityId to, int count, InventorySlot? destination = null) -> Task<MoveResult>` `0.2.28` — Moves `count` items of a slot only while it still holds what a read saw, and, with `destination`, only into exactly...
- `static MoveChestItem(Player player, EntityRef from, InventorySlot expected, EntityRef to, InventorySlot destination) -> Task<MoveResult>` `1.0.0` — Moves exactly one item between this player's own inventory and one storage chest, in either direction.
- `static MoveMarksAvailable { get; } -> bool` `0.2.40` — True when reads carry move marks here (`InventorySlot.MoveMark`) and `Items.TakeChecked` refuses an item that moved...
- `static MovesAvailable { get; } -> bool` — True when moves work right now (capability `items.move`, and the kiln_items program runs in the server world)...
- `static MovesWithinAvailable { get; } -> bool` `0.2.39` — True when `Items.MoveWithin` works right now: moves work (capability `items.move`, and the kiln_items program runs...
- `static MoveWithin(EntityId owner, InventorySlot expected, InventorySlot destination, int count, MoveOptions options = MoveOptions.None) -> Task<MoveResult>` `0.2.39` — Moves `count` items from one slot of an owner's inventories to another slot of the same owner, as a player's drag...
- `static NameOf(ItemId item) -> string` `1.0.0` — The item's internal name (`"Material_T1_Wood_Logs"`), on a joined client too: from the world's items, else the list...
- `static OnContentsChanged(Guid template, Action<ContainerContentsEvent> handler) -> IDisposable` `1.0.0` — Calls `handler` when the contents of a container of one kind change: the event of `ContainerContentsEvent`, only for...
- `static PerkWriteAvailable { get; } -> bool` `0.2.57` — True when gear reads, the server world's perk effects, the perk registry and item data are ready.
- `static PickupMovesAvailable { get; } -> bool` `0.2.39` — True when `MoveOptions.AsPickup` works right now: moves work (`Items.MovesAvailable`) and this runtime's kiln.items...
- `static PlanSet(EntityId player, EquipmentSet set) -> EquipmentSetPlanResult` `0.2.4` — Checks `set` against a snapshot of `player`'s inventory taken now and returns the plan: the game's equip and unequip...
- `static PowerAvailable { get; } -> bool` `0.2.12` — True when `Items.SetPower` can act (capability `items.gear.power`).
- `static QuickStack(EntityId from, EntityId to, MoveOptions options = MoveOptions.None) -> Task<MoveResult>` — Runs the game's own quick stack from `from` into `to`: every stack of `from` that `to` already holds a stack of...
- `static RarityOf(ItemInstanceRef item) -> ItemRarity?` `0.2.12` — The item's rarity now (the game's itemRarityOf: its enhancement slots - 1, or its type's rarity when it has none)...
- `static Read(EntityId entity) -> InventoryContents?` — The inventory of `entity`, or null when it has none (or it does not exist).
- `static ReceivedEventsAvailable { get; } -> bool` `0.2.39` — True when `ItemsReceivedEvent` can be posted here: kiln.items reads the game's inventory commit on this build...
- `static RegisterEquipmentSlot(string id, string displayName, ItemId icon, StorageFilter accepts = default(StorageFilter), string group = "Equipment", int order = 0) -> ExtraEquipmentSlot` `0.2.58` — Declares a character-sheet slot owned by the calling mod.
- `static RegisterPlayerStorage(string key, int slots, StorageFilter filter, StorageDeath death = StorageDeath.Keep) -> PlayerStorage` `0.2.16` — Registers a storage every player of the server world gets: a quiver, a spellbook, an extra bag.
- `static Replace(EntityId owner, ItemInstanceRef old, ItemId item, int count = 1, Gear? gear = null, GiveOptions options = GiveOptions.None) -> Task<ItemsResult>` `0.2.39` — Gives `item` in place of one particular item, in one transaction: `old` is taken out of its slot in `owner`'s...
- `static ReplacesAvailable { get; } -> bool` `0.2.39` — True when `Items.Replace` works here: kiln.items (capability `kiln.items`) with item instances (capability...
- `static ReplaceStack(EntityId owner, InventorySlot slot, ItemId item, int count = 1, Gear? gear = null, GiveOptions options = GiveOptions.None) -> Task<ItemsResult>` `1.0.0` — Gives `item` in place of a whole plain stack, in one transaction: the stack in `slot` is taken out and the new item...
- `static ResultPeekAvailable { get; } -> bool` — The runtime can observe inventory commits before their next-step callbacks.
- `static Salvage(EntityId player, SlotId slot) -> Task<SalvageResult>` `1.0.0` — Salvages the piece of gear in `slot` of `player`, as the game's own salvage action does: the game works out what...
- `static SalvageAvailable { get; } -> bool` `1.0.0` — True when `Items.Salvage` works here: capability `items.salvage` (`Capabilities.Why` says why not).
- `static ScopeOf(EntityId player) -> EquipmentSetScope?` `0.2.34` — The scope of `player`'s session now (this process, this server world, this life of the player), for an `GearLayout`...
- `static Search(string text, int max = 25) -> IReadOnlyList<ItemInfo>` — Items whose debug or display name contains `text` (ignoring case).
- `static SelectedCell(EntityId player, EquipmentSlot slot) -> SlotId` `0.2.56` — The inventory slot an equipment slot of `player` selects now: the page and index of what the game uses for it, for a...
- `static SetArmor(ItemInstanceRef item, double scale) -> GearValuesResult` `0.2.12` — Multiplies the armour one worn item adds to its wearer (its type's armour at its level and that of its unlocked...
- `static SetBuffDuration(ItemInstanceRef item, double? seconds) -> Task<GearResult>` `0.2.63` — Set the base buff duration in seconds for subsequent uses of a stamped item: a copy with an item entity (gear, an...
- `static SetContainerName(EntityId entity, string name) -> Task<bool>` `0.2.13` — Renames a container the way a player's Rename button does, through the game's own rename on the server: the name...
- `static SetDurabilityMax(ItemInstanceRef item, int? max, GearWriteOptions? options = null) -> Task<GearResult>` `0.2.12` — Sets one item's max durability in place, keeping its current durability at the same share (a half-worn item stays...
- `static SetEnhancements(ItemInstanceRef item, int unlocked, GearWriteOptions? options = null) -> Task<GearResult>` `0.2.12` — Sets how many of an item's enhancement slots are unlocked, as the workbench does without its cost: each unlocked...
- `static SetItemConfig(ItemInstanceRef item, uint configId, double? value) -> Task<GearResult>` `0.2.63` — Set or remove one numeric game impact config on a stamped copy.
- `static SetItemConfigs(ItemInstanceRef item, IReadOnlyDictionary<uint, double?> changes) -> Task<GearResult>` `0.2.63` — Patch one stamped item's impact configs together.
- `static SetLevel(ItemInstanceRef item, int level, GearWriteOptions? options = null) -> Task<GearResult>` `0.2.12` — Sets an item's level, the unlocked enhancements included (the level the game shows).
- `static SetPower(ItemInstanceRef item, double scale) -> GearValuesResult` `0.2.12` — Multiplies one item's power: the damage of its swings, shots and casts (the game computes an item's power when an...
- `static SetRarity(ItemInstanceRef item, ItemRarity rarity, GearWriteOptions? options = null) -> Task<GearResult>` `0.2.12` — Sets an item's rarity in place: the same item entity, its item data and affixes stay on it.
- `static SetToolWearPerDebit(ItemId tool, int perDebit) -> ToolWearResult` `0.2.3` — Sets what each of the game's debits costs `tool`: a hit that debits the weapon, a projectile spawned with it.
- `static ShownAs(ItemId item) -> ItemId` `0.2.34` — The item the game shows for `item` in an inventory, a tooltip and the hotbar (since 0.2.0-dev.32.1): the item...
- `static SourceOriginsAvailable { get; } -> bool` `0.2.40` — True when `ItemsReceivedEvent.SourceOrigin` can say `SourceOrigin.Mod` here: received events are available...
- `static StackReplacesAvailable { get; } -> bool` `1.0.0` — True when `Items.ReplaceStack` works here: kiln.items (capability `kiln.items`) takes a stack replacement (since...
- `static StationUseListening { get; } -> bool` `1.0.0` — True while the client has a listener for `StationUsedEvent`.
- `static Status() -> ItemsServiceStatus?` — The service's state, or null when it is not loaded.
- `static Status3() -> ItemsV3Status?` — The v3 parts' state (moves, names, transfer hooks, counters), or null on an older runtime.
- `static Take(EntityId target, ItemId item, int count = 1, SlotId? from = null, bool exactSlot = false, EntityId? itemEntity = null, bool dryRun = false) -> Task<ItemsResult>` — Takes `count` x `item` out of `target`'s inventory, all or nothing.
- `static TakeChecked(EntityId target, InventorySlot slot, bool dryRun = false) -> Task<ItemsResult>` `0.2.39` — Takes everything in one slot as read, as `Items.TakeSlot` does, but never destroys a socketed gem: kiln.items reads...
- `static TakeSlot(EntityId target, InventorySlot slot, bool dryRun = false) -> Task<ItemsResult>` — Takes everything in one slot as read (exact slot, the same item entity for gear).
- `static TextTags(ItemId item) -> ItemTextTags?` `0.2.22` — The loca tag ids of a game item type's texts (name, caption, description, lore), read from its `ItemInfo`: look them...
- `static ToolWearStatus(ItemId tool) -> ToolWearState` `0.2.3` — What one debit of `tool` costs now, whose rule that is, and whether a rule can be set here.
- `static TryGetResult(Task<ItemsResult> transaction, out ItemsResult? result) -> bool` — Observes the result of a Give/Take task, including an inventory commit whose normal callback has not yet run.
- `static Unequip(EntityId player, EquipmentSlot slot, EquipOptions options = EquipOptions.None) -> Task<EquipResult>` `0.2.2` — Takes off what `player` wears or holds in `slot`: the game's own unequip moves worn gear into a free slot of the...
- `static UpgradeAvailable { get; } -> bool` `0.2.12` — True when `Items.UpgradeRarity` can run (capability `items.gear.upgrade`).
- `static UpgradeRarity(EntityId player, ItemInstanceRef item, RarityUpgradeRule rule, UpgradeOptions? options = null) -> Task<UpgradeResult>` `0.2.12` — Raises an item's rarity by one step of `rule`, in place: the item gets its next enhancement slot (locked: the player...
- `static UpgradeRarity(EntityId player, ItemInstanceRef item, string rule, UpgradeOptions? options = null) -> Task<UpgradeResult>` `0.2.12` — As `Items.UpgradeRarity`, with a rule a mod defined as a block (`RarityUpgradeBlock`, `rarityUpgrades` in...
- `static ValuesOf(ItemInstanceRef item) -> GearValues?` `0.2.12` — One item's power and armour multipliers and the values Kiln keeps for it through loads; null when the item is gone...

## Items.Fuel — Water in containers: watering cans, water pouches, the water pump, barrels and wells.
- `static Add(EntityId container, int units, bool dryRun = false) -> Task<FuelResult>` — Adds `units` (negative: takes) to `container`'s water.
- `static Available { get; } -> bool` — True when the native service has the water functions and they resolved on this game build (capability `items.fuel`)...
- `static Fill(EntityId container, bool dryRun = false) -> Task<FuelResult>` — Fills `container` to its max.
- `static FillAll(EntityId holder, ItemId item = default(ItemId), bool dryRun = false) -> Task<FuelResult>` — Fills every water container in `holder`'s inventories (a player's backpack, action bars and equipment, a chest)...
- `static FillAll(EntityId holder, IEnumerable<ItemId> items, bool dryRun = false) -> Task<FuelResult>` — Fills every water container of the given items in `holder`'s inventories, one request per item (an empty list: every...
- `static KeepFull(EntityId entity, ItemId item = default(ItemId), bool inventories = true) -> FuelKeep` — Keeps water containers full (`Fuel.Refill` with `FuelRefill.Full`).
- `static Read(EntityId container) -> FuelLevel?` — The water `container` holds (an item entity, a barrel, a well), or null when it holds none.
- `static ReadUnitsPerCharge() -> uint?` `0.2.63` — Read the current balancing table's water units per charge after boot.
- `static Refill(EntityId entity, FuelRefill policy, ItemId item = default(ItemId), bool inventories = true) -> FuelKeep` — A refill policy: every sim step, after the game's own fill and pour, the containers get water back as `policy` says...
- `static Set(EntityId container, int units, bool dryRun = false) -> Task<FuelResult>` — Sets `container`'s water to `units` (clamped to 0..max).
- `static SetAll(EntityId holder, int units, ItemId item = default(ItemId), bool dryRun = false) -> Task<FuelResult>` — Sets every water container in `holder`'s inventories to `units` (each clamped to its max), only those of `item` when...
- `const UnitsPerCharge = 64 -> int` — Stock units per charge.
