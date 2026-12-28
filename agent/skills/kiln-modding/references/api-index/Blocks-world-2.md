# Blocks (Kiln.Blocks): world, part 2 of 3

## FillPlan `0.2.6` — What a fill would do now (`Stations.Plan`).
- `FillPlan(StationActionStatus Status, EntityId Station, uint Recipe, int CraftsLoaded, int CraftsAffordable, int CraftsPlanned, IReadOnlyList<FillInput> Inputs, string Message)`
- `CraftsAffordable { get; init; } -> int` — More crafts the base's stock covers (after the reserves; with the opted-in stations' outputs, since 0.2.0-dev.29.17).
- `CraftsLoaded { get; init; } -> int` — Complete crafts the station holds now.
- `CraftsPlanned { get; init; } -> int` — More crafts a fill with these options would ask the game for.
- `Inputs { get; init; } -> IReadOnlyList<FillInput>` — The resolved inputs (category choices applied).
- `LimitedBy { get; init; } -> FillLimit` — What keeps the fill below what was asked.
- `Message { get; init; } -> string` — Why, when nothing (or less than asked) would go in.
- `Ok { get; } -> bool` — True when something went in: `FillPlan.Status` is Done or Partial.
- `Reason { get; } -> string?` — Why nothing (or less than asked) would go in: the message, else the status; null when `FillPlan.Ok`.
- `Recipe { get; init; } -> uint` — The recipe.
- `ShortItem { get; init; } -> ItemId?` — The item short (`FillLimit.Stock`, `FillLimit.Reserve`); null otherwise.
- `Station { get; init; } -> EntityId` — The station.
- `Status { get; init; } -> StationActionStatus` — Done when `FillPlan.CraftsPlanned` crafts would go in; Partial when fewer than asked; otherwise why none would.
- `UseAllOptions { get; init; } -> bool` — The station has "use all ingredient options" on: its cycles may consume other options of a category than the one a...
- `WaterHave { get; init; } -> int` — Water in the station now (units).
- `WaterPerCraft { get; init; } -> int` — Water one craft needs (Fuel units, 64 per charge by default); 0 when the recipe needs none or the options pour none.
- `WaterStock { get; init; } -> int` — Water in the base's water sources (units).

## FurnitureStorage `1.0.0` — What a piece of furniture holds, for `GameFurnitureBlock.Holds`.
- `Accepts { get; init; } -> ItemSelector?` — The items players may put in, as `ContainerBlock.Accepts`.
- `AreaDeposit { get; init; } -> bool` — The area deposit puts items into it, as into a Magic chest.
- `CraftingStock { get; init; } -> bool` — What is in it counts as its base's crafting stock, as with a Magic chest.
- `Looks { get; init; } -> IReadOnlyList<ContainerLook>?` — What the piece looks like by what is in it, as `ContainerBlock.Looks`.
- `Slots { get; init; } -> int` — Inventory slots: whole rows of 8, up to 128.
- `WindowTitle { get; init; } -> string?` — The window's title until a player renames the piece.

## GameFurniture `1.0.0` — The placed pieces of `GameFurnitureBlock`s: who uses them, which there are, and how each one stands.
- `static Available { get; } -> bool` — True while a server world runs whose placed pieces can get a prompt.
- `const Capability = "blocks.game_furniture" -> string` — The capability this needs: `blocks.game_furniture`.
- `static Of(EntityId entity) -> GameFurnitureInfo?` — What a block makes of this placed piece, or null when no block names it.
- `static OnUse(BlockHandle<GameFurnitureBlock> block, Action<GameFurnitureUse> handler) -> IDisposable` — Calls `handler` (tick thread, as your mod) each time a player uses a piece of `block`, or sits down on it, once the...
- `static Placed(BlockHandle<GameFurnitureBlock> block) -> IReadOnlyList<GameFurnitureInfo>` — The pieces of `block` that stand in the world now.

## GameFurnitureBlock `1.0.0` — Pieces of furniture the game already has, and what they can do from now on: hold items (`GameFurnitureBlock.Holds`), be sat on (`GameFurnitureBlock.Sits`), or show a...
- `Holds { get; init; } -> FurnitureStorage?` — The pieces hold items, as a chest does.
- `OnInteract { get; init; } -> PartRef<InteractBlock>?` — The pieces' prompt and what a use does: its word, the player's movement, what it takes and what follows.
- `Pieces { get; init; } -> IReadOnlyList<ItemRef>` — The pieces, by the item that places them: `GameItems` constants, `"other-mod:name"`, or a pattern with `*` over the...
- `Sits { get; init; } -> SpotBlock?` — The pieces can be sat on: where the player sits, in the piece's own axes, and which way they face.

## GameFurnitureInfo `1.0.0` — A placed piece of furniture and what a `GameFurnitureBlock` makes of it.
- `GameFurnitureInfo(EntityId Entity, string Block, ItemId Item, GameFurnitureBlock Settings, InteractBlock? Interaction, GameFurnitureStatus Status, string? Why)`
- `Block { get; init; } -> string` — The block that counts for it: `"mod:name"`.
- `DisplayName { get; } -> string` — The piece's name as players see it, never null or empty.
- `Entity { get; init; } -> EntityId` — The piece.
- `Interaction { get; init; } -> InteractBlock?` — Its interaction, also when the block names one of another block.
- `Item { get; init; } -> ItemId` — The item that placed it, which taking it down gives back.
- `Settings { get; init; } -> GameFurnitureBlock` — The block as it was defined.
- `Status { get; init; } -> GameFurnitureStatus` — Where the piece stands.
- `Why { get; init; } -> string?` — Why it is refused, in words; null otherwise.

## GameFurnitureStatus `1.0.0` — Where a placed piece stands with its `GameFurnitureBlock`.
enum: Waiting, Ready, Refused

## GameFurnitureUse `1.0.0` — A player used a piece of furniture, or sat down on it.
- `GameFurnitureUse()`
- `GameFurnitureUse(EntityId Player, EntityId Entity, string Block, ItemId Item)`
- `Block { get; init; } -> string` — The block that gave it the prompt: `"mod:name"`.
- `Entity { get; init; } -> EntityId` — The piece.
- `Item { get; init; } -> ItemId` — The item that placed the piece.
- `Player { get; init; } -> EntityId` — The player's entity.

## GameShape `0.2.44` — One of the game's building or terrain shapes, as a `ScaledShapeBlock` names it.
- `GameShape(string Id, string DebugName, Guid Item, uint ItemId, int SizeX, int SizeY, int SizeZ, int Cells, bool Terrain)`
- `Cells { get; init; } -> int` — What a placement of it fills in the open: its cells, or for a terrain shape its fill in whole cells.
- `DebugName { get; init; } -> string` — Its item's debug name.
- `DisplayName { get; } -> string` — The name players read for it (the item's own, else a readable form of its debug name).
- `Id { get; init; } -> string` — Its Kiln id: `game:` and its item's debug name in lower case (with `~` and its GUID's first 8 hex digits when two...
- `Item { get; init; } -> Guid` — Its item's GUID.
- `ItemId { get; init; } -> uint` — Its item's id.
- `PreviewCells { get; } -> int` — The cells of its box: what its ghost under the cursor holds.
- `SizeX { get; init; } -> int` — Cells across (half a metre each).
- `SizeY { get; init; } -> int` — Cells up.
- `SizeZ { get; init; } -> int` — Cells deep.
- `Terrain { get; init; } -> bool` — A terrain shape (fill bytes, the terrain materials), not a building one.
- `WhyNotScale(int scale) -> string?` — Why it can't be made `scale` times bigger, or null when it can: a scale outside 2..4, a side past 32 cells, a box...

## Hardness — How hard a material is: which column of a tool's or an explosion's damage applies to it.
enum: Soft, SlightlyHard, ModeratelyHard, Hard, VeryHard, Unbreakable

## IngredientCategory `0.2.6` — An ingredient category of the game's recipes ("any wood"): its options in the game's order.
- `IngredientCategory(uint Id, IReadOnlyList<IngredientOption> Options)`
- `Id { get; init; } -> uint` — The category's id, as `CategoryChoice.Category` names it.
- `Options { get; init; } -> IReadOnlyList<IngredientOption>` — Its options, in the game's order.

## IngredientOption `0.2.6` — One option of an ingredient category: an item, and how many of it count as one (the game's scaling: a craft needs `ceil(count x Scaling)` of it).
- `IngredientOption()`
- `IngredientOption(ItemId Item, float Scaling)`
- `Item { get; init; } -> ItemId` — The item.
- `Scaling { get; init; } -> float` — How many of it count as one: a craft needs `ceil(count x Scaling)` of it.

## InteractBlock — What happens when a player uses a placed thing.
- `Effects { get; init; } -> IReadOnlyList<EffectRef>?` — What happens to the player once the game has accepted the use.
- `OnRefused { get; init; } -> IReadOnlyList<EffectRef>?` — What happens to the player when `InteractBlock.Requires` refuses them.
- `Plays { get; init; } -> InteractPlay?` — What the player plays when they use it: one of the game's (`InteractPlay.Sit`, `InteractPlay.Sleep`, ...), or a...
- `Prompt { get; init; } -> string?` — A prompt of your own instead: the same text in every language.
- `Requires { get; init; } -> RequiresBlock?` — What it takes to use it.
- `Toggle { get; init; } -> ToggleBlock?` — Two states, and each use flips it: the game's toggle, as a door's.
- `Upgrade { get; init; } -> UpgradeAction?` `0.2.12` — The use raises an item's rarity by one step of a rarity upgrade rule (`RarityUpgradeBlock`), on the server once the...
- `Verb { get; init; } -> InteractVerb?` — The prompt's word: one of the game's (`InteractVerb.Open`, `InteractVerb.Sit`, ...), so every language has it.
- `Write { get; init; } -> string?` `1.0.0` — The use opens the text window for the player, with the text of this place (a name in the block's `PropBlock.Texts`...

## InteractPlay — What a player plays when they use something: one of the game's sequences, or any sequence by GUID (`new InteractPlay("mine", guid)`; in JSON the GUID).
- `InteractPlay(string Key, Guid Sequence)`
- `static readonly Chest -> InteractPlay` — Opens a chest and its inventory screen: `Interaction_InventoryUi_StorageChest`.
- `static readonly Drink -> InteractPlay` — `Interaction_Drink_from_Container`, a well's.
- `Id { get; } -> uint` — The game's id of the sequence: FNV-1a of its GUID.
- `static readonly Inventory -> InteractPlay` — Opens the inventory screen: `Interaction_InventoryUi`.
- `Key { get; init; } -> string` — The name JSON uses for it, such as `"sit"`.
- `static readonly Read -> InteractPlay` — `Interaction_Read_Lore`.
- `Sequence { get; init; } -> Guid` — The GUID of the sequence that plays.
- `static readonly Sit -> InteractPlay` — Sits down on the spot the seat says: `Interaction_Sit`.
- `static readonly Sleep -> InteractPlay` — Lies down and sleeps, the game's rest: `Interaction_Sleep`.
- `static readonly Talk -> InteractPlay` — `Interaction_Talk`.
- `static readonly Toggle -> InteractPlay` — A hand on it: `Interaction_Toggle`, a door's.

## InteractVerb — A prompt's word: the game's own, so every language has it.
- `InteractVerb(string Key, uint Id, string? Reference = null)`
- `static readonly Activate -> InteractVerb` — The game's `activate` prompt.
- `static readonly Close -> InteractVerb` — The game's `close` prompt.
- `static readonly Collect -> InteractVerb` — The game's `collect` prompt.
- `static readonly Craft -> InteractVerb` — The game's `craft` prompt.
- `static readonly Deactivate -> InteractVerb` — The game's `deactivate` prompt.
- `static readonly Drink -> InteractVerb` — The game's `drink` prompt.
- `static readonly Flip -> InteractVerb` — The game's `flip` prompt.
- `static readonly Harvest -> InteractVerb` — The game's `harvest` prompt.
- `Id { get; init; } -> uint` — The game's loca tag.
- `static readonly Inspect -> InteractVerb` — The game's `inspect` prompt.
- `Key { get; init; } -> string` — The name JSON uses for it, such as `"open"`.
- `static readonly Open -> InteractVerb` — The game's `open` prompt.
- `static readonly Read -> InteractVerb` — The game's `read` prompt.
- `Reference { get; init; } -> string?` — The game's GUID of the word, or null where the game keeps none.
- `static readonly Search -> InteractVerb` — The game's `search` prompt.
- `static readonly Sit -> InteractVerb` — The game's `sit` prompt.
- `static readonly Sleep -> InteractVerb` — The game's `sleep` prompt.
- `static readonly Talk -> InteractVerb` — The game's `talk` prompt.
- `static readonly Use -> InteractVerb` — The game's `use` prompt.

## LidBlock — A container's lid: the game's toggle animation, which the container's use flips.
- `Graph { get; init; } -> Guid?` — The animation graph that moves it, by GUID: a game graph (`kiln catalog graphs` lists them, with their states) or...
- `Moves { get; init; } -> bool` — False: nothing moves (a barrel, a pile of sacks, a model of yours with no lid): the toggle animation is taken off.
- `static readonly Open -> Guid` — The state the game's lids and doors play while open.
- `OpenState { get; init; } -> Guid?` — The graph's state while the lid is open, by GUID.
- `static readonly Shut -> Guid` — The state the game's lids and doors play while shut.
- `ShutState { get; init; } -> Guid?` — The graph's state while the lid is shut, by GUID.

## LootChestEntry `0.2.44` — One stack a `LootChestPolicy` can give (the fields of a `LootEntry`, by the game's item id).
- `Chance { get; init; } -> double` — 0..1: how often this entry gives anything when it comes up.
- `CountMax { get; init; } -> int?` — How many, at most.
- `CountMin { get; init; } -> int` — How many, at least.
- `Item { get; init; } -> ItemId` — The item (`Items.Lookup(name).Id`).
- `Weight { get; init; } -> double` — With `LootPick.One`: how likely this entry is to be the one picked.

## LootChestFilledEvent `0.2.44` — A loot chest's fill went in.
- `Chest { get; } -> EntityId` — The chest.
- `Fills { get; } -> int` — The chest's fills so far, this one included.
- `Lost { get; } -> int` — How many items did not fit, saturated at Int32.MaxValue.
- `Stacks { get; } -> IReadOnlyList<LootStack>` — The stacks the fill gave (by the game's item names), as rolled.

## LootChestInfo `0.2.44` — A loot chest as Kiln keeps it: its policy and where it stands.
- `Active { get; } -> bool` — True while the policy applies: the mod that set it is loaded.
- `Chest { get; } -> EntityId` — The chest.
- `DisplayName { get; } -> string` — The chest's name as players see it (never null or empty).
- `EmptySince { get; } -> DateTimeOffset?` — When the chest was seen empty, which started its refill timer; null when it is not counting.
- `Filling { get; } -> bool` — True while a fill is being given into the chest.
- `Fills { get; } -> int` — How many fills went in since the policy was set.
- `LastFill { get; } -> DateTimeOffset?` — When the last fill went in; null when never.
- `Locked { get; } -> bool` — True while its lock is shut (a policy with a lock that is not paid, or locked again).
- `LockItemDisplayName { get; } -> string` — The name of the lock's item as players see it; empty without a lock.
- `Owner { get; } -> string` — The id of the mod that set the policy ("" when no mod did).
- `Policy { get; } -> LootChestPolicy` — Its policy.
- `RefillDue { get; } -> DateTimeOffset?` — When the next fill is due; null when none is (not empty yet, or no refill).
- `UnlockedAt { get; } -> DateTimeOffset?` — When the lock was last opened; null when never.
- `UnlockedBy { get; } -> ulong` — The SteamID64 of the player who paid the lock last (0: nobody, or an admin's unlock).
- `Unlocking { get; } -> bool` — True while a player's payment for the lock is being committed.
- `Unlocks { get; } -> int` — How many times the lock was paid since the policy was set.

## LootChestLock `0.2.44` — A loot chest's lock: the item and amount a player pays to open it.
- `Amount { get; init; } -> int` — How many it takes per unlock, 1..65535: all of them in one take, or none.
- `Hint { get; init; } -> string?` — What a player whose press it refuses is told (without a Kiln-side length limit).
- `Item { get; init; } -> ItemId` — The item the lock takes (a key, a lockpick, any item).
- `Mode { get; init; } -> LootChestLockMode` — Once open, open for good; or locked again whenever the chest is refilled.

## LootChestLockMode `0.2.44` — When a paid lock locks again.
enum: OneShot, Repeating

## LootChestPolicy `0.2.44` — What a loot chest holds, when it fills again, and its lock.
- `Entries { get; init; } -> IReadOnlyList<LootChestEntry>?` — The loot, written here: entries, rolled as a loot table's are (`LootChestPolicy.Rolls`, `LootChestPolicy.Pick`).
- `GearLevel { get; init; } -> int` — The level gear is given at, 1..255; 0: the item's own lowest.
- `Lock { get; init; } -> LootChestLock?` — The lock, or null for none.
- `MaxRarity { get; init; } -> ItemRarity?` — The rarest rarity gear comes out at: each piece of gear in a fill gets a rarity drawn evenly from Common up to this one.
- `Pick { get; init; } -> LootPick` — With `LootChestPolicy.Entries`: what one roll does (every entry its own chance, or one by weight).
- `RefillSeconds { get; init; } -> int` — Seconds from the moment the chest is seen empty to its next fill, nonnegative; 0: it is filled once and never again.
- `Rolls { get; init; } -> int` — With `LootChestPolicy.Entries`: how many times they roll, at least 1.
- `Slots { get; init; } -> int` — At most this many stacks go in per fill, picked at random from what rolled (0: all of them).
- `Table { get; init; } -> string?` — The loot, as a loot table block of a mod: `"mod:name"` (a `LootTableHandle`'s `ToString()`).

## LootChestRefusedEvent `0.2.44` — A loot chest's lock refused a player's press: they hold too few of its item, or the take found too few.
- `Chest { get; } -> EntityId` — The chest.
- `Have { get; } -> int` — How many the player held when Kiln looked.
- `Item { get; } -> ItemId` — The lock's item.
- `Need { get; } -> int` — How many the lock takes.
- `Player { get; } -> EntityId` — The player.

## LootChestResult `0.2.44` — The answer of a `LootChests` call.
- `Chest { get; } -> EntityId` — The chest.
- `Ok { get; } -> bool` — True when it happened.
- `Reason { get; } -> string?` — Why not, in plain words; null when `LootChestResult.Ok`.
- `Status { get; } -> LootChestStatus` — How it went.

## LootChests `0.2.44` — Loot chests: one chest instance filled by Kiln from a policy of its own, refilled on a timer, and optionally locked behind an item the server takes from the player...
- `static All { get; } -> IReadOnlyList<LootChestInfo>` — Every loot chest of the world that is loaded now, whichever mod set it.
- `static Available { get; } -> bool` — True when loot chests work here (`LootChests.Capability`).
- `const Capability = "world.loot_chests" -> string` — The capability: policies, fills and refills (kiln.items gives into a chest and Kiln can see what it committed...
- `static Clear(EntityId chest) -> LootChestResult` — Takes the policy off the chest: it is an ordinary chest again (what it holds stays, a lock is gone).
- `static ClearPolicy(EntityId chest, BuildOptions? options = null) -> LootChestResult` `0.2.45` — `LootChests.Clear`, recorded in Build's history as `LootChests.SetPolicy` records: undo puts the policy back, with...
- `static Get(EntityId chest) -> LootChestInfo?` — The chest's policy and state; null when it has none.
- `static LocksAvailable { get; } -> bool` — True when a policy may have a lock here (`LootChests.LocksCapability`).
- `const LocksCapability = "world.loot_chests.locks" -> string` — The capability of the lock: kiln.gameplay holds a locked chest shut on the server (object protection, the...
- `static RefillNow(EntityId chest) -> LootChestResult` — Fills the chest at the next check (within a second) whatever its timer says, adding to what it holds.
- `static Set(EntityId chest, LootChestPolicy policy) -> LootChestResult` — Makes `chest` a loot chest with `policy`, replacing the policy it had (its fill count, timer and lock state start...
- `static SetLocked(EntityId chest, bool locked) -> LootChestResult` — Locks or unlocks the chest's lock without a payment (an admin's reset).
- `static SetPolicy(EntityId chest, LootChestPolicy policy, BuildOptions? options = null) -> LootChestResult` `0.2.45` — `LootChests.Set`, recorded in Build's history: pass a `BuildTransaction`'s `BuildTransaction.Options` to make the...
- `static Waiting { get; } -> int` — Saved policies not matched to their chest yet: the world loads its props for some seconds after it starts (a chest...

## LootChestStatus `0.2.44` — Why a loot chest call did not happen.
enum: Ok, NotAChest, NotPersistent, NoPolicy, NoLock, Busy

## LootChestUnlockedEvent `0.2.44` — A player paid a loot chest's lock: the item was taken and the chest opens at their next press.
- `Amount { get; } -> int` — How many were taken.
- `Chest { get; } -> EntityId` — The chest.
- `Item { get; } -> ItemId` — The item taken.
- `Player { get; } -> EntityId` — The player who paid.

## MaterialTableChangedEvent `0.2.4` — A committed material-table hash change, or a deferred pool definition.
- `Deferred { get; } -> bool` — A next-start definition changed; no live table capacity was consumed.
- `Groups { get; } -> IReadOnlyList<Guid>` — Affected pool GUIDs, copied at observation.
- `Materials { get; } -> IReadOnlyList<Guid>` — Affected material GUIDs, copied at observation.
- `NewHash { get; } -> string` — The committed table hash; unchanged for a deferred definition.
- `OldHash { get; } -> string` — The previously observed table hash.

## MaterialTweakBlock — Changes a game material in place: `Material = GameMaterials.StoneRough, Strength = new() { Hardness = Hardness.Unbreakable }`.
- `Material { get; init; } -> string` — The game material: a `GameMaterials` name, `Cell<id>`, or the material's GUID.
- `Strength { get; init; } -> PartRef<StrengthBlock>?` — What it takes to dig it.
- `Surface { get; init; } -> PartRef<SurfaceBlock>?` — New pictures for it: a layer written here replaces the game's, the rest stays.

## MenuBlock — The crafting menu a station or villager opens.
- `Like { get; init; } -> StationKind?` — The station whose menu it opens.
- `Tabs { get; init; } -> IReadOnlyList<StationMenuTabBlock>?` `0.2.17` — The menu in tabs of its own: each tab a name, the icon of a tab of the menu it is `MenuBlock.Like` (or...
- `Workshop { get; init; } -> string?` `1.0.0` — A game workshop id (`"0x..."`, such as a `GameWorkshops` constant) whose menu it borrows tabs and icons from...

## MenuDefinitionResult `0.2.17` — What `StationMenus.Define` answered.
- `Generation { get; init; } -> ulong` — The generation of this game's station menus after the call.
- `Ok { get; init; } -> bool` — The layout is stored and shows on the station's menu.
- `Reason { get; init; } -> string` — Why not, a word first: `PendingContent` (a recipe it lists is not in the game yet: try again after the next content...
- `Registration { get; init; } -> StationMenuRegistration?` — The layout, to take it off again.

## PlaceChangedEvent `0.2.32` — A player walked into another place: the most specific place their position is in (`Places.At`) is now `PlaceChangedEvent.To` (null: none), and was...
- `From { get; } -> Place?` — The place they were in (null: none).
- `Player { get; } -> EntityId` — The player's entity.
- `Position { get; } -> WorldPosition` — Where the player stood when Kiln saw it.
- `To { get; } -> Place?` — The place they are in now (null: none).

## PlacedText `1.0.0` — One text on one placed thing.
- `PlacedText(EntityId Entity, string Place, string Text, string Plain)`
- `Entity { get; init; } -> EntityId` — The placed thing.
- `Place { get; init; } -> string` — The name of its `TextPlace`.
- `Plain { get; init; } -> string` — The same without its tags: for a log, chat or a search.
- `Text { get; init; } -> string` — What it says as it was written, tags included (`TextPlace.Formatting`), lines split with `\n`.

## PlacedTextChange `1.0.0` — What became of a change to a placed text (`PlacedTexts`).
- `PlacedTextChange(PlacedTextOutcome Outcome, string? Text, bool Kept, string Message)`
- `Kept { get; init; } -> bool` — The text is kept with the world and there again after a restart.
- `Message { get; init; } -> string` — What happened in words, for a log.
- `Ok { get; } -> bool` — `PlacedTextChange.Outcome` is `PlacedTextOutcome.Done`.
- `Outcome { get; init; } -> PlacedTextOutcome` — What happened.
- `Text { get; init; } -> string?` — What it says now, as far as that is known; empty: nothing.

## PlacedTextChangedEvent `1.0.0` — A text on a placed thing changed.
- `Entity { get; } -> EntityId` — The placed thing.
- `Involves(EntityId entity) -> bool` — True when `entity` is the placed thing or the player.
- `Old { get; } -> string` — What it said before; empty: nothing.
- `Place { get; } -> string` — The name of the `TextPlace`.
- `Plain { get; } -> string` — `PlacedTextChangedEvent.Text` without its tags: what a player reads.
- `Player { get; } -> EntityId` — The player who wrote it; `EntityId.None`: a mod, or undo.
- `Text { get; } -> string` — What it says now, tags included; empty: nothing.

## PlacedTextChangingEvent `1.0.0` — A text on a placed thing is about to change: a player confirmed one, a mod set one, or a blueprint brought one along.
- `Entity { get; } -> EntityId` — The placed thing.
- `Involves(EntityId entity) -> bool` — True when `entity` is the placed thing or the player.
- `Old { get; } -> string` — What it says until now; empty: nothing.
- `Place { get; } -> string` — The name of the `TextPlace`.
- `Plain { get; } -> string` — `PlacedTextChangingEvent.Text` without its tags: what a player reads.
- `Player { get; } -> EntityId` — The player who wrote it, or for whom the blueprint is pasted; `EntityId.None`: a mod.
- `Reason { get; set; } -> string?` — Why you canceled it, for the answer of `PlacedTexts.Set` and logs.
- `Text { get; set; } -> string` — What it will say, tags included; empty: nothing.

## PlacedTextOutcome `1.0.0` — What became of a change to a placed text, or of a player's try to write one.
enum: Done, NoWorld, Gone, NoPlace, Canceled, NotAllowed, TooFar, NoWindow

## PlacedTextOutcomes `1.0.0` — Display names of `PlacedTextOutcome`.
- `static DisplayName(this PlacedTextOutcome outcome) -> string` — A short name of the outcome for logs and tools.

## PlacedTexts `1.0.0` — The text on placed things of blocks with a `TextPlace`: read it, set it, and let a player type it.
- `static All() -> IReadOnlyList<PlacedText>` — Every text on placed things in this world whose mod is loaded.
- `static Ask(EntityId player, EntityId entity, string place = "text", TextWriteOptions? options = null) -> PlacedTextChange` — Opens the text window for a player at a placed thing, with what it says now.
- `static Available { get; } -> bool` — True when texts work in this process (capability `blocks.placed_texts`).
- `static CanWrite(EntityId player, EntityId entity, string place = "text", TextWriteOptions? options = null) -> PlacedTextChange` — Whether a player may write there now: what `PlacedTexts.Ask` checks before it opens the window.
- `const Capability = "blocks.placed_texts" -> string` — The capability: text on placed things.
- `static Clear(EntityId entity, string place = "text", EntityId player = default(EntityId)) -> PlacedTextChange` — Takes the text off a placed thing.
- `static CopyTo(EntityId from, EntityId to, EntityId player = default(EntityId)) -> PlacedTextChange` — Puts every text of one placed thing on another, for places both have: for a mod that moves a thing by placing it anew.
- `const DefaultPlace = "text" -> string` — The name of a `TextPlace` that says none: `"text"`.
- `static Drawn { get; } -> PlacedTextStats` — What this game draws of them now: for a look at what a full market costs.
- `static Get(EntityId entity, string place = "text") -> string?` — What a placed thing says, as it was written: with its tags.
- `static GetPlain(EntityId entity, string place = "text") -> string?` — What a placed thing says without the tags that format it: for a log, chat or a search.
- `static PlacesOf(EntityId entity) -> IReadOnlyList<TextPlace>` — The text places of a placed thing's block.
- `static Set(EntityId entity, string text, string place = "text", EntityId player = default(EntityId)) -> PlacedTextChange` — Sets what a placed thing says.

## PlacedTextStats `1.0.0` — What a client draws of the texts on placed things (`PlacedTexts.Drawn`).
- `PlacedTextStats()`
- `PlacedTextStats(int Known, int Drawn, int Pictures, int Sheets, long Bytes)`
- `Bytes { get; init; } -> long` — Graphics memory of those images.
- `Drawn { get; init; } -> int` — Texts drawn now: near enough, in view and seen from the front.
- `Known { get; init; } -> int` — Texts the server told this game of.
- `Pictures { get; init; } -> int` — Pictures of text kept now.
- `Sheets { get; init; } -> int` — Overlay images those pictures are packed into, of the 960 that every mod shares.

## PlaceKind `0.2.32` — What kind of place a `Place` is.
enum: Region, Dungeon, PointOfInterest

## PlacementBlock — Where and how a player can place something.
- `Consumed { get; init; } -> bool?` — Placing it takes the item from the stack.
- `Fog { get; init; } -> bool?` — It can be placed below the Shroud's line.
- `InBase { get; init; } -> bool?` — Only inside a base, as the game's furniture.
- `On { get; init; } -> Surface?` — The surfaces it can be placed on: floor, wall, ceiling, or several.
- `Size { get; init; } -> Vector3?` — Metres, width, height and depth: the box that has to be free to place it, standing on its floor.
- `Snap { get; init; } -> bool?` — The cursor starts out snapping to the voxel grid.
- `Water { get; init; } -> bool?` — It can stand in water.

## Places `0.2.32` — The game's named places: which one a position is in (`Places.At`), every one around it (`Places.AllAt`), the nearest (`Places.Nearest`), and `PlaceChangedEvent` when...
- `static All { get; } -> IReadOnlyList<Place>` — Every place of the world (about 700 on this build).
- `static AllAt(WorldPosition position) -> IReadOnlyList<Place>` — Every place `position` is in, the most specific first (the smallest space).
- `static At(WorldPosition position) -> Place?` — The place `position` is in, the most specific one when places nest (a district of the capital before the capital...
- `static Available { get; } -> bool` — True when the places are read.
- `const Capability = "world.places" -> string` — The capability: the game's places were read on this build (kiln.assets reads resources, and the data has the shape...
- `static Nearest(WorldPosition position, double maxDistance = 1000) -> Place?` — The place whose marker stands nearest to `position` along the ground (X and Z), within `maxDistance` metres; null...
- `static Ready { get; } -> bool` `0.2.36` — The game's places are read: `Places.At`, `Places.AllAt`, `Places.Nearest` and `Places.All` answer on any thread...
- `static WhenReady { get; } -> Task<bool>` `0.2.36` — Completes when the read is over: true when the places are read (`Places.Ready`), false when this build's data cannot...

## ProcessingBlock — How a station works on its own.
- `GoesOutInRain { get; init; } -> bool?` — Rain puts it out.
- `Running { get; init; } -> RunningBlock?` — What shows while it runs.
- `Slots { get; init; } -> int?` — Inventory slots, inputs and outputs in one.

## PropBlock — Something placed that stands there: furniture, a banner, a lamp.
- `PropBlock(PropBlock original)`
- `Collider { get; init; } -> BoxCollider?` — What a player bumps into and what hits stop at: one box.
- `Colliders { get; init; } -> IReadOnlyList<BoxCollider>?` — Several boxes in place of one: a table's top and its legs, a doorway's two posts.
- `Comfort { get; init; } -> PartRef<ComfortBlock>?` — The comfort it gives to whoever rests within range, as a block or the name of one defined once.
- `Description { get; init; } -> string?` — The description of the item that places it.
- `Light { get; init; } -> VfxRef?` — A client-side effect on the placed object.
- `Loot { get; init; } -> LootBlock?` — Where else the item that places it is found: chests, world pickups and drop tables.
- `Name { get; init; } -> string` — The name of the item that places it, as players read it.
- `OnInteract { get; init; } -> PartRef<InteractBlock>?` — What happens when a player uses it: the prompt, what they play, a toggle, what it takes, effects.
- `Placement { get; init; } -> PartRef<PlacementBlock>?` — Where and how a player can place it, as a block or the name of one defined once.
- `Provides { get; init; } -> bool` — A recipe elsewhere can ask for it nearby: `NeedsProps = ["cold-forge"]` in a `RecipeBlock`.
- `Recipe { get; init; } -> RecipeBlock?` — How the item that places it is made.
- `Texts { get; init; } -> IReadOnlyList<TextPlace>?` `1.0.0` — Places on it where text stands that players or your mod write while the game runs, flat on its surface: a sign's...
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes: `Tweak = { { GameFields.Items.MaxStackSize, 5 } }`.
- `TweakPlaced { get; init; } -> FieldValues` — The same for the template it places: `TweakPlaced = { { GameFields.Templates.Shelter.CheckRange, 20 } }`.
- `Visual { get; init; } -> PartRef<VisualBlock>?` — What it looks like, as a block or the name of one defined once.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## PropRef — A prop that `PropBlock.Provides` a crafting prop, by handle or name: a block of this mod, or `"other-mod:name"`.
- `PropRef()`
- `PropRef(string Value)`
- `static implicit operator PropRef(BlockHandle handle) -> PropRef` — A prop by its handle.
- `static implicit operator PropRef(string value) -> PropRef` — A prop by its name in this mod, or `"other-mod:name"`.
- `Value { get; init; } -> string` — The prop's name: a block of this mod, or `"other-mod:name"`.

## RequiresBlock — When a player may use it.
- `Count { get; init; } -> int` — How many of `RequiresBlock.Item`.
- `If { get; init; } -> Func<Player, bool>?` — From code: your own check, on the tick thread.
- `Item { get; init; } -> ItemRef?` — An item in the player's bag: a `GameItems` constant or an item of this mod.
- `Time { get; init; } -> DayPart?` — Only by day, or only by night.
- `Unless { get; init; } -> IReadOnlyList<PlayerStateRef>?` — Not while the player is in any of these.
- `Uses { get; init; } -> bool` — The use takes `RequiresBlock.Item` from the bag, as a lockpick goes.
- `When { get; init; } -> IReadOnlyList<PlayerStateRef>?` — Only while the player is in one of these states.

## RunningBlock — What a station shows while it runs.
- `Sound { get; init; } -> SoundRef?` — A looping sound in place of its kind's: a cue of this mod (then `clients: mod`), `"other-mod:name"`, or a cue's GUID.
- `Vfx { get; init; } -> VfxRef?` — What shows while a timed station runs, in place of its kind's fire or steam.

## ScaledShapeBlock `0.2.44` — One of the game's building or terrain shapes at 2, 3 or 4 times its size, as a hammer entry of its own...
- `Description { get; init; } -> string?` — The description.
- `const MaxPreviewCells = 4096 -> int` — The most cells a scaled shape's box has (its ghost is one cell per cell of its box): Kiln's bound, past the game's...
- `const MaxScale = 4 -> int` — The largest `ScaledShapeBlock.Scale`.
- `const MinScale = 2 -> int` — The smallest `ScaledShapeBlock.Scale`.
- `Name { get; init; } -> string?` — The name players read in the build menu.
- `Of { get; init; } -> string` — The game shape, by its Kiln id: `game:` and its debug name in lower case (`GameShape.Id`).
- `Recipe { get; init; } -> RecipeBlock?` — How it is made.
- `Scale { get; init; } -> int` — How many times bigger each way: 2, 3 or 4.
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the shape's item: `Tweak = { { GameFields.Items.MaxStackSize, 5 } }`.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## SeatBlock — A seat: the game's sitting, and comfort of the chair category.
- `Sits { get; init; } -> SpotBlock?` — Where the player sits.

## SkillRespec `0.2.39` — The game's skill reset's price data for respec and loadout mods: what the Flame Altar's reset would charge a player and where it would take it from, so a mod charges...
- `static Price(EntityId player) -> SkillRespecPrice` — What the game's skill reset would charge `player` now, and the sources it would take it from in its own order...

## SkillRespecPrice `0.2.39` — What the game's skill reset (the Flame Altar's) would charge `SkillRespecPrice.Player` now and where it would take it from (`SkillRespec.Price`).
- `SkillRespecPrice(EntityId Player, ItemId Item, int Count, int PointsSpent, bool? FreeSkills, IReadOnlyList<SkillRespecSource> Sources, bool BaseChestsPay, bool LinksPay, string Reason)`
- `Affordable { get; } -> bool` — The sources cover `SkillRespecPrice.Count` (always for a count of 0).
- `Available { get; } -> long` — What the sources hold together.
- `BaseChestsPay { get; init; } -> bool` — The player may use the base's storage: the base's Magic chests pay (false: the payer skips them and none are listed).
- `Count { get; init; } -> int` — What the reset charges now: `PointsSpent` narrowed to the game's payer's unsigned 16-bit argument (wraps for a...
- `DisplayName { get; } -> string` — The price's item name, as `SkillRespecPrice.ItemDisplayName`; never null or empty.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `SkillRespecPrice.DisplayName` (and `SkillRespecPrice.ItemDisplayName`) comes from.
- `FreeSkills { get; init; } -> bool?` — The world's free-skills flag, read with the game's own function; null when this build could not read it (then...
- `Item { get; init; } -> ItemId` — The reset's item: the game's own (its payer's constant, Runes on every build Kiln knows).
- `ItemDisplayName { get; } -> string` — The item's name players see ("Runes"); never null or empty.
- `LinksPay { get; init; } -> bool` — The respec pays from Kiln's respec links on this server (capability `Crafting.RespecSourcesCapability`); false: the...
- `Ok { get; } -> bool` — The price was read: `SkillRespecPrice.Reason` is empty.
- `Player { get; init; } -> EntityId` — The player.
- `PointsSpent { get; init; } -> int` — The player's points spent, as the game's reset sums them (Kiln shadow nodes included; a level taken under a...
- `Reason { get; init; } -> string` — Why there is no price (not a player in game, the skill points not readable yet); empty when there is.
- `Sources { get; init; } -> IReadOnlyList<SkillRespecSource>` — The sources holding the item, in the order the game's payer takes from them: the bag, the Magic chests of the base...

## SkillRespecSource `0.2.39` — One place the game's skill reset takes its item from, and what it would take there for this price.
- `SkillRespecSource()`
- `SkillRespecSource(SkillRespecSourceKind Kind, EntityId Entity, long Holds, int Take)`
- `DisplayName { get; } -> string` — The container's name, captured with the price: the game's renamed-container text, else its template's display name...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `SkillRespecSource.DisplayName` comes from.
- `Entity { get; init; } -> EntityId` — Whose inventory: the player (bag), the chest, the linked container.
- `Holds { get; init; } -> long` — How many of the item it holds now.
- `Kind { get; init; } -> SkillRespecSourceKind` — The bag, a base chest or a respec link.
- `Take { get; init; } -> int` — How many the game's payer would take from it for `SkillRespecPrice.Count`: the sources in order until the count is met.

## SkillRespecSourceKind `0.2.39` — Where the game's skill reset takes its item from (`SkillRespecSource.Kind`).
enum: Bag, BaseChest, Link

## SpotBlock — Where on the thing the player sits or lies, in its own axes: metres from its origin, and which way they face, in degrees about the vertical (0: its +z).
- `At { get; init; } -> Vector3` — Metres from the thing's origin, in its own axes.
- `Facing { get; init; } -> double` — Degrees about the vertical, which way the player faces.
