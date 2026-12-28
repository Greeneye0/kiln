# Blocks (Kiln.Blocks): items, part 2 of 2

## ItemBlock — Anything else that goes in a bag: a material, a potion, food, an arrow, a tool.
- `Ammo { get; init; } -> AmmoBlock?` — What an arrow adds to the bow.
- `CanEat { get; init; } -> EatRule?` — When it can be used.
- `Comfort { get; init; } -> int?` — The comfort a placed one gives.
- `Description { get; init; } -> string?` — The item's description in its tooltip.
- `Feeds { get; init; } -> StatusRef?` — The status eating it gives, in the game's food slots.
- `Flow { get; init; } -> double?` — How fast a water container fills and pours, as a multiple of the game's own: at a lake, at a well or a barrel, and...
- `Fuel { get; init; } -> double?` — Seconds it burns in a fire.
- `Heals { get; init; } -> int?` — Health using it gives at once; the tooltip's number.
- `Holds { get; init; } -> int?` — A `ItemKind.WateringCan`'s or `ItemKind.WaterPouch`'s capacity, in charges as the game counts them: the game's...
- `Identity { get; init; } -> BlockIdentity?` `0.2.14` — A fixed GUID (and so game id) in place of the one Kiln derives from the mod and the name...
- `Kind { get; init; } -> ItemKind?` — Null: a `ItemBlock.Tool` makes a tool, `ItemBlock.Ammo` an arrow, `ItemBlock.Feeds` food, `ItemBlock.Heals` or...
- `LargeHolds { get; init; } -> bool` `0.2.17` — Lets `ItemBlock.Holds` go past 1,023, up to 65,535 charges.
- `Level { get; init; } -> int?` — The tooltip's level, for what has one.
- `Loot { get; init; } -> LootBlock?` — Where else it can be found.
- `Name { get; init; } -> string` — The item's name, as players read it in its tooltip.
- `OnEat { get; init; } -> IReadOnlyList<EffectRef>?` — What happens to whoever used it, once the item has really gone.
- `OnUse { get; init; } -> IReadOnlyList<EffectRef>?` — What using it does, to whoever uses it.
- `Rarity { get; init; } -> Rarity?` — Its rarity.
- `Recipe { get; init; } -> RecipeBlock?` — How it is crafted.
- `Source { get; init; } -> string?` — Where to get it, in the tooltip.
- `Stack { get; init; } -> int?` — How many fit in a stack.
- `Texts { get; init; } -> IReadOnlyDictionary<string, ItemTexts>?` — Texts per language: `["de"] = new ItemTexts { Name = "..." }`.
- `Tool { get; init; } -> ToolBlock?` — What a tool does.
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes: `Tweak = { { GameFields.Items.MaxStackSize, 5 } }`.
- `VanillaLook { get; init; } -> string?` `0.2.17` — The game item players without this mod see in its place (a vanilla client, a Kiln client without this mod's...
- `Visual { get; init; } -> PartRef<VisualBlock>?` — What it looks like.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## ItemConfigs `0.2.63` — Equipment bonuses in the same units as an item block, on a single stamped copy.
Extension members (C# 14): call them on the receiver (`GearState.X`, `Items.X`), not on `ItemConfigs`.
- `GearState.BonusOverride(EquipBonus bonus) -> double?` — The explicit choice in the bonus's units, or null for an inherited or unread value.
- `Items.SetBonus(ItemInstanceRef item, EquipBonus bonus, double? value) -> Task<GearResult>` — Set an absolute equipment bonus on a single copy.
- `Items.SetBonuses(ItemInstanceRef item, IReadOnlyDictionary<EquipBonus, double?> changes) -> Task<GearResult>` — Patch several game bonuses in one confirmed write.

## ItemKind — What sort of item it is: one of these, each checked for the fields it uses.
- `static readonly Ammo -> ItemKind` — An arrow, which adds to the bow that shoots it.
- `static readonly Consumable -> ItemKind` — A potion or other consumable, used by whoever holds it.
- `static readonly Food -> ItemKind` — Food: eating it gives a status (`ItemBlock.Feeds`).
- `Key { get; } -> string` — How JSON names it.
- `static readonly Material -> ItemKind` — Something to craft with or keep: the default when nothing else fits.
- `Starter { get; } -> string` — The game item it starts from.
- `static readonly Tool -> ItemKind` — A tool: what it harvests says what it does.
- `static readonly WateringCan -> ItemKind` — The game's watering can: filled at a lake or a well, poured on crops and soil.
- `static readonly WaterPouch -> ItemKind` — The game's water pouch: filled at a lake or a well, a sip at a time to drink.

## ItemPerksApi `0.2.57` — Named perk choices on one existing item.
Extension members (C# 14): call them on the receiver (`Items.X`, `PerkSlot.X`), not on `ItemPerksApi`.
- `PerkSlot.Perk { get; } -> PerkRef?`
- `Items.SetPerk(ItemInstanceRef item, int slot, PerkRef? perk) -> Task<GearResult>` — Change one perk of this gear copy and keep it through saves.
- `Items.SetPerks(ItemInstanceRef item, IReadOnlyList<PerkRef?> perks) -> Task<GearResult>` — Change several perks on one gear copy in a single write.
- `Items.SetPerkValue(ItemInstanceRef item, int slot, PerkRef perk, double value) -> Task<GearResult>` `0.2.63` — Give one copy a game perk with its own numeric effect and game tooltip value.
- `PerkSlot.ValueOverride { get; } -> float?` `0.2.63`
- `PerkSlot.ValueSource { get; } -> PerkRef?` `0.2.63`

## ItemSource `0.2.12` — Which creations of an item a `RarityRollBlock` rolls.
enum: None, Craft, Loot, Give

## LookRef `1.0.0` — A look a preset or a hairstyle names: one of the game's ("Preset 07", "Hair Colour 12", "Pony Bun", "VC_Hair_04_01_pixie") or a mod's block (a handle, its block name...
- `LookRef()`
- `LookRef(string Value)`
- `static implicit operator LookRef(BlockHandle handle) -> LookRef` — The block a handle names (`mod:name`).
- `static implicit operator LookRef(string value) -> LookRef` — A look by name.
- `Value { get; init; } -> string` — The name as written.

## LootBlock — Where it can be found, besides being made.
- `Like { get; init; } -> ItemRef?` — It is rolled in chests and world pickups where this item is, with its chances.
- `Rolled { get; init; } -> bool` — Gear only: a roll gives it a level and rarity of its own, rather than the one fixed level and rarity.
- `StackMax { get; init; } -> int?` — The most in the stack a roll gives.
- `StackMin { get; init; } -> int?` — The fewest in the stack a roll gives.
- `Tables { get; init; } -> IReadOnlyList<DropPlace>?` — The game's own drop tables it goes into: what enemies and fixed chests hold.

## LootEntry — One stack a `LootTableBlock` can give.
- `Chance { get; init; } -> double` — 0..1: how often this entry gives anything when it comes up.
- `CountMax { get; init; } -> int?` — How many, at most.
- `CountMin { get; init; } -> int` — How many, at least.
- `Item { get; init; } -> ItemRef` — A `GameItems` constant, or an item of this mod by its block name (or `"other-mod:name"`).
- `Weight { get; init; } -> double` — With `LootPick.One`: how likely this entry is to be the one picked, among the table's.

## LootPick — What one roll of a `LootTableBlock` does.
enum: Each, One

## LootStack — What a roll gave: an item, by the name the game and `Items.Give` know it by, and how many.
- `LootStack()`
- `LootStack(string Item, int Count)`
- `Count { get; init; } -> int` — How many, 1..65535.
- `Item { get; init; } -> string` — The item's name in the game.

## LootTableBlock — A table of what drops.
- `DropsLike { get; init; } -> ItemRef?` — Not a field of a loot table: see `DropPlace.DropsLike`.
- `Entries { get; init; } -> IReadOnlyList<LootEntry>` — What can come up.
- `Pick { get; init; } -> LootPick` — What one roll does: every entry tries its own chance, or one entry is picked by weight.
- `Rolls { get; init; } -> int` — How many times the table rolls, 1..64.
- `Table { get; init; } -> string?` — Not a field of a loot table: see `DropPlace.Table`.

## LootTableHandle — What `Blocks.Define` gives back for a loot table: roll it, drop it, give it.
- `Drop(WorldPosition at, Random? random = null) -> Task<IReadOnlyList<EntityId>>` — Rolls it and drops what comes up as loose pickups around `at` (the game's generic pickup: collected like loot).
- `Give(EntityId inventory, Random? random = null, GiveOptions options = GiveOptions.None) -> Task<IReadOnlyList<ItemsResult>>` — Rolls it and gives what comes up into an inventory (a chest, a player, a villager), as `Items.Give` does.
- `Roll(Random? random = null) -> IReadOnlyList<LootStack>` — One go at the table: what comes up, one stack per item.

## MoveAnimation — The states a move plays: one name (`Animation = "cinder-guard"`) or one per state event of the motion, in order (`Animation = ["start", null, "land"]`, a null keeping...
- `MoveAnimation()` — An empty list of state names.
- `MoveAnimation(IEnumerable<string?> names)` — These state names, one per state event in order; a null keeps that one.
- `Add(string? name) -> void` — Adds a state name at the end (collection initializers use this); null keeps that state.
- `Count { get; } -> int` — The number of names.
- `GetEnumerator() -> IEnumerator<string?>` — The names in order.
- `static implicit operator MoveAnimation(string name) -> MoveAnimation` — One state name for the whole move.
- `static implicit operator MoveAnimation(string?[] names) -> MoveAnimation` — These state names, in order.
- `this[int i] { get; } -> string?` — The name at `i`, from 0; null keeps that state.

## MoveApplicationResult `0.2.3` — What `Blocks.MovesStatus` answers: a snapshot that never changes.
- `AppliedGeneration { get; init; } -> ulong` — The number of the attempt whose slots are playing: the last one that went through.
- `ContentGeneration { get; init; } -> ulong` — The content generation (`Content.Status().Generation`) the last attempt read the game's data in.
- `LiveClones { get; init; } -> IReadOnlyDictionary<string, Guid>` — The sequences the applied generation plays, by `slot/link` (`"primary/1"`, `"block/1"`).
- `Ok { get; init; } -> bool` — True only when `MoveApplicationResult.State` is `MoveApplicationState.Applied`.
- `Reason { get; init; } -> string` — Empty when applied; `"PendingContent"`, `"Removed"`, or why the last attempt was refused (the block's field and what...
- `RequestedGeneration { get; init; } -> ulong` — The number of the last attempt, counted from 1 for this weapon while its mod is loaded.
- `State { get; init; } -> MoveApplicationState` — Where the weapon's moves are.

## MoveApplicationState `0.2.3` — Where a weapon's moves with follow-ups are.
enum: PendingContent, Applied, Refused, Removed

## MoveBlock — One move: the motion an attack slot plays, when its blow lands, and where its follow-up windows lead.
- `Animation { get; init; } -> MoveAnimation?` — The state the move's motion plays: a state of this mod by name, a game state by name (`"State"` or...
- `FollowUps { get; init; } -> IReadOnlyList<MoveFollowUpBlock>?` `0.2.3` — Where the motion's follow-up windows lead, when not where the class has them: each entry points the windows for one...
- `HitAt { get; init; } -> double?` — Seconds into the move its blow lands: the first damage event moves here, and what comes before it is scaled to fit.
- `Length { get; init; } -> double?` — Seconds the whole move lasts: what comes after the blow is scaled to end here.
- `Like { get; init; } -> string?` — The game sequence this move starts from: a sub-sequence name or a sequence GUID.

## MoveChain — One move or a chain of them: `Primary = move`, `Primary = [first, second]`, in JSON an object or a list.
- `MoveChain()` — An empty chain.
- `MoveChain(IEnumerable<MoveBlock> moves)` — A chain of these moves, in order.
- `Add(MoveBlock move) -> void` — Adds a move at the end (collection initializers use this).
- `Count { get; } -> int` — The number of moves.
- `GetEnumerator() -> IEnumerator<MoveBlock>` — The moves in order.
- `static implicit operator MoveChain(MoveBlock move) -> MoveChain` — A chain of one move.
- `static implicit operator MoveChain(MoveBlock[] moves) -> MoveChain` — A chain of these moves, in order.
- `this[int i] { get; } -> MoveBlock` — The move at `i`, from 0.

## MoveFollowUpBlock `0.2.3` — One route: the follow-up windows of this move that wait for `MoveFollowUpBlock.Trigger` lead to another move of the same weapon.
- `Link { get; init; } -> int` — Which link of that slot's chain, from 1.
- `Occurrence { get; init; } -> int?` — Which of the windows for `MoveFollowUpBlock.Trigger` in that sub-sequence, from 0 in the motion's own order (by...
- `SubSequence { get; init; } -> int` — Which sub-sequence of the motion, from 0.
- `To { get; init; } -> WeaponMoveSlot` — The slot of this weapon the windows lead to.
- `Trigger { get; init; } -> MoveFollowUpTrigger` — The input or outcome the windows wait for.

## MoveFollowUpTrigger `0.2.3` — What a follow-up window of a motion waits for.
enum: Primary, Heavy, Block, Parried

## OnHitBlock — What an item does to what its wearer hits.
- `Effects { get; init; } -> IReadOnlyList<EffectRef>` — What each hit does.
- `Targets { get; init; } -> TriggerTargets` `1.0.0` — Which targets count: everything (`TriggerTargets.All`, the default), creatures and players only...
- `Vfx { get; init; } -> VfxRef?` — A VFX where a hit lands, as an effect with only a `EffectBlock.Vfx` would show it.

## PartGradient `1.0.0` — Which of the character's colours a part in a place takes a gradient from, as the game's own hair and beards have one (`BodyPartBlock.Gradient`).
enum: None, Hair, Beard

## `PartRef<T>` — A part of a block: inline, from `Blocks.Define`, a premade's key, or a block's name.
- `static implicit operator PartRef<T>(BlockHandle<T> handle) -> PartRef<T>` — The part that `Blocks.Define` returned.
- `static implicit operator PartRef<T>(T block) -> PartRef<T>` — A part written in place.
- `static implicit operator PartRef<T>(string name) -> PartRef<T>` — A part by name: a premade's key, or a block's name.
- `Inline { get; } -> T?` — The part itself, when the reference holds one: written in place, or made from a handle.
- `Name { get; } -> string?` — The part's name: `mod:name` when made from a handle.

## PerkRef — A perk in an enhancement slot: a game perk's name or GUID (`GamePerks`), `item:<name>` (that item's perk in the same slot), or `none`, or a `PerkBlock` by handle or name.
- `PerkRef()`
- `PerkRef(string? Value)`
- `DisplayName { get; } -> string` `0.2.57` — The perk's display name or a readable label derived from its name.
- `static implicit operator PerkRef(BlockHandle<PerkBlock> handle) -> PerkRef` — The perk that `Blocks.Define` returned.
- `static implicit operator PerkRef(string? value) -> PerkRef` — A perk by name: a `GamePerks` constant or GUID, `item:<name>`, `none`, or a `PerkBlock`'s block name.
- `Value { get; init; } -> string?` — The perk as written; null or empty: none given.

## Rarity — What a made item is: its colour, and how many enhancements it can have (one more than the rank).
enum: Common, Uncommon, Rare, Epic, Legendary

## RarityRollBlock `0.2.12` — A rarity rolled when an item is made: for the item types it names, the server picks Common to Legendary by weight whenever the game crafts one or loot makes one, and...
- `Items { get; init; } -> IReadOnlyList<ItemRef>` — The item types: `GameItems` constants, items of this mod by block name, `"other-mod:name"`, or a pattern with `*`...
- `Sources { get; init; } -> ItemSource` — Which creations roll (default crafts and loot).
- `Weights { get; init; } -> IReadOnlyDictionary<Rarity, double>` — How likely each rarity is, among the five; a rarity left out is 0.

## RarityUpgradeBlock `0.2.12` — A rarity upgrade: the rule a station, a command or a quest runs on an item through `Items.UpgradeRarity(player, item, "name")`.
- `AllowEmptySlot { get; init; } -> bool` — Upgrade into an enhancement slot the item's type has no perk for (default false: refused).
- `Durability { get; init; } -> DurabilityRule` — What happens to durability (default `DurabilityRule.KeepRatio`).
- `Items { get; init; } -> IReadOnlyList<ItemRef>?` — The item types it takes: `GameItems` constants, items of this mod by block name, `"other-mod:name"`, or a pattern...
- `Max { get; init; } -> Rarity` — The highest rarity it upgrades to (default Legendary).
- `Socket { get; init; } -> SocketRule` — What happens about a gem socket (default `SocketRule.Keep`).
- `Steps { get; init; } -> IDictionary<Rarity, UpgradeStep>` — The steps, by the rarity each reaches (Uncommon ..

## RecipeBlock — How something is crafted.
- `Burns { get; init; } -> IDictionary<ItemRef, int>` — Fuel: what each cycle burns.
- `Comfort { get; init; } -> int?` — The comfort level it asks of whoever makes it.
- `Identity { get; init; } -> BlockIdentity?` `0.2.14` — A fixed GUID (and so recipe id) in place of the one Kiln derives: `BlockIdentity.Legacy(guid)`, for a recipe another...
- `Makes { get; init; } -> int` — How many one craft gives.
- `MenuGroup { get; init; } -> CraftingGroupRef?` `0.2.14` — The tab of the game's crafting menu that lists it, one the game has: `CraftingGroups.Carpenter.Essentials`.
- `MenuKey { get; init; } -> string?` `0.2.17` — Its name in the menu of a station with tabs of its own (`MenuBlock.Tabs`, `StationMenus.Define`): letters, digits...
- `Needs { get; init; } -> IDictionary<ItemRef, int>` — Item and count: `GameItems` constants, or an item this mod defines.
- `NeedsProps { get; init; } -> IReadOnlyList<PropRef>?` — Props that have to stand near the station: blocks that `PropBlock.Provides` one, by handle or name...
- `Output { get; init; } -> ItemRef?` — What it makes: in a station's `StationBlock.Recipes`, and in a recipe block of its own, where it is needed.
- `Seconds { get; init; } -> double?` — Seconds at a timed station.
- `Sheltered { get; init; } -> bool?` — A player crafts it only under a roof, the game's rule for most bench recipes.
- `Station { get; init; } -> StationRef` — `Stations.Hand`, `Stations.GemForge` (since 1.0), a `GameWorkshops` constant, a `StationBlock`, or a villager...
- `TrackCrafted { get; init; } -> bool` `0.2.14` — Keeps the game's "crafted once" mark of the recipe, as its own recipes have it; a `KnowledgeBlock` with...
- `Unlock { get; init; } -> string?` `0.2.74` — Who has it in the crafting menu.

## RegionVolume `1.0.0` — One ellipsoid of a `BodyRegionBlock`.
- `Center { get; init; } -> IReadOnlyList<double>` — The middle, in metres: x, y (up), z (forward).
- `Mirror { get; init; } -> bool` — Also the same volume on the other side of the body (x mirrored).
- `Radii { get; init; } -> IReadOnlyList<double>` — The half widths along x, y and z, in metres, each above 0.

## StationRef — Where a recipe is crafted: `"hand"`, `"gem-forge"`, a workshop's `"0x..."` id, a station block, or a villager block by handle or name.
- `StationRef()`
- `StationRef(string Value)`
- `static implicit operator StationRef(BlockHandle<NpcBlock> handle) -> StationRef` `1.0.0` — The villager that `Blocks.Define` returned.
- `static implicit operator StationRef(BlockHandle<StationBlock> handle) -> StationRef` — The station that `Blocks.Define` returned.
- `static implicit operator StationRef(string value) -> StationRef` — A place by name: `"hand"` (`Stations.Hand`), a workshop's `"0x..."` id or a `GameWorkshops` constant, or a station...
- `Value { get; init; } -> string` — The place as written: `"hand"`, `"gem-forge"`, a workshop's `"0x..."` id, or a station or villager block's name.

## Stations — Placed stations that work on their own (kilns, smelters, looms, grinders, seed beds: every entity with the game's `FactoryStation`), on the server, on the tick thread.
- `static All() -> IReadOnlyList<EntityId>` `0.2.6` — Every production station of the world (a scan at most every 32 steps).
- `static Available { get; } -> bool` `0.2.6` — True when kiln.stations reads here (a server world, stations.read on).
- `static Categories { get; } -> IReadOnlyList<IngredientCategory>` `0.2.6` — Every ingredient category of the game's recipes (22 in its data).
- `static Category(uint id) -> IngredientCategory?` `0.2.6` — One ingredient category; null for an unknown id.
- `static Collect(EntityId station, EntityId to, ItemId? item = null, CollectWhat what = CollectWhat.Outputs) -> Task<StationResult>` `0.2.6` — Moves a station's finished items (`StationInfo.Outputs`; `what` can add or choose `StationInfo.Leftovers`), or only...
- `static CollectToBase(EntityId station, ItemId? item = null, CollectWhat what = CollectWhat.Outputs) -> Task<StationResult>` `0.2.6` — As `Stations.Collect`, into the station's base: for each stack a crafting-stock chest that takes deposits and holds...
- `const ControlCapability = "stations.control" -> string` `0.2.6` — `Stations.Stop`, `Stations.Resume`, `Stations.Select` (sigdb feature).
- `const CraftSourcesCapability = "stations.craft_sources" -> string` `0.2.9` — The same opt-in, as the last source of a player's craft (sigdb feature; it also needs kiln.rules' payment hook, and...
- `const CraftUiCapability = "stations.craft_ui" -> string` `0.2.9` — A Kiln client's crafting menu counts the opted-in outputs the server sends (sigdb feature, client; it also needs...
- `const EventsCapability = "stations.events" -> string` `0.2.6` — The station events (sigdb feature).
- `static Fill(EntityId station, FillOptions? options = null) -> Task<StationResult>` `0.2.6` — Fills a station from its base's crafting-stock chests with the game's own "fill from chests": every input topped up...
- `const FillCapability = "stations.fill" -> string` `0.2.6` — `Stations.Fill` (sigdb feature).
- `const GemForge = "gem-forge" -> string` `1.0.0` — The game's Gem Forges, all of them: those in the world, the ones players place, both sizes.
- `const Hand = "hand" -> string` — The player's own crafting menu.
- `static InBase(BaseId id) -> IReadOnlyList<EntityId>` `0.2.6` — The production stations standing in a base; empty when no base has this id now (the game rebuilds its bases every...
- `static IsOutputSource(EntityId station) -> bool` `0.2.9` — Whether the station is opted in as crafting stock now (`Stations.SetOutputSource`).
- `static IsStation(EntityId entity) -> bool` `0.2.6` — Whether the entity is a production station now.
- `static readonly MaxTimeLeft -> TimeSpan` `0.2.56` — The longest time left `Stations.SetTimeLeft` gives a cycle (2^61 ns, about 73 years); a longer one is this.
- `static Nearest(EntityId entity, uint? workshop = null, double radius = 8) -> EntityId?` `0.2.6` — The production station nearest to `entity` (a player) within `radius` metres, optionally of one workshop; null when...
- `static OutputSources(BaseId? base = null) -> IReadOnlyList<EntityId>` `0.2.9` — The stations opted in as crafting stock now, in the order a fill takes from them (entity order); with `base` only...
- `const OutputSourcesCapability = "stations.output_sources" -> string` `0.2.9` — `Stations.SetOutputSource` and the fills that take from opted-in stations (sigdb feature).
- `static Plan(EntityId station, FillOptions? options = null) -> FillPlan` `0.2.6` — What `Stations.Fill` with these options would do now (no game function runs).
- `static Read(EntityId station) -> StationInfo?` `0.2.6` — A station now, with its inventory and what it would collect; null when the entity is no station.
- `const ReadCapability = "stations.read" -> string` `0.2.6` — Reads: bases, stations, recipes, plans (sigdb feature).
- `static Recipe(uint id) -> StationRecipe?` `0.2.6` — A recipe as a station runs it; null for an unknown id.
- `static RecipeName(uint recipe) -> string?` `0.2.7` — A recipe's name for players (since 0.2.0-dev.29.15): its first output's name ("Charcoal"), else the recipe's own...
- `static RecipesOf(EntityId station) -> IReadOnlyList<uint>` `0.2.6` — The recipes a station can run (its workshop's).
- `static ResolveInputs(uint recipe, IReadOnlyList<CategoryChoice>? choices = null) -> IReadOnlyList<StationStack>` `0.2.6` — A recipe's inputs as the game resolves them for a craft: the category choices applied (none: the first option of...
- `static Resume(EntityId station) -> Task<StationResult>` `0.2.6` — Clears a station's stop (its stop button again): it starts a new cycle with its selected recipe.
- `static Scanned { get; } -> bool` `0.2.6` — True once Kiln's first scan of the world's stations is done: `Stations.All` is complete from then on (a watch scans...
- `static Select(EntityId station, uint recipe, IReadOnlyList<CategoryChoice>? choices = null, bool keepStopped = false, bool allowLocked = false) -> Task<StationResult>` `0.2.6` — Selects the recipe a station repeats, with its category choices, as a player's choice in the station's screen does...
- `static SetOutputSource(EntityId station, bool on = true) -> bool` `0.2.9` — Opts a station in (or out) as crafting stock: its finished items (`StationInfo.Outputs`) become the last source of...
- `static SetTimeLeft(EntityId station, TimeSpan left) -> Task<StationResult>` `0.2.56` — Gives the station's cycle in progress a time left (since 0.2.0-dev.32.37, mod API 0.2.56): it ends `left` from now...
- `static Start(EntityId station, uint recipe) -> bool` — Tells the station to make a recipe, as a player's choice in its menu does.
- `static Status(EntityId station) -> StationStatus?` — What the station is doing.
- `static Stop(EntityId station, StopWhen when = StopWhen.Now) -> Task<StationResult>` `0.2.6` — Stops a station as its stop button does.
- `const TimeLeftCapability = "stations.time_left" -> string` `0.2.56` — A cycle's time: `Stations.SetTimeLeft` (sigdb feature: the game's own end of a cycle, its pause and its resume on...
- `static WorkshopName(uint workshop) -> string?` `0.2.7` — A workshop's name for players (since 0.2.0-dev.29.15): the name of the item that places its station ("Charcoal...

## ToolBlock — What a tool does: what it is for, and how well.
- `BreaksInto { get; init; } -> ItemRef?` — What it becomes when its durability runs out, as the game's torch becomes a burnt one: a game item or an item of...
- `Durability { get; init; } -> double?` — Seconds a torch burns while it is held, the tooltip's Duration (the game's torch: 600).
- `Fishing { get; init; } -> FishingBlock?` — A fishing rod's pull and stamina.
- `Harvests { get; init; } -> ToolClass` — What it is for: an axe takes wood, a pickaxe stone and metal and digs, a rake flattens the ground, a glider flies, a...
- `Power { get; init; } -> int?` — How hard it bites: an axe's wood damage, a pickaxe's or a sieve's stone damage, a rake's flattening strength (the...
- `Range { get; init; } -> double?` — Metres: how far a rake flattens around where it aims (the game's: 3), how far a grappling hook reaches (13.5).
- `StaminaCost { get; init; } -> int?` — Stamina each use costs; the tooltip follows.
- `WearPerDebit { get; init; } -> int?` `0.2.3` — What each of the game's wear debits costs this tool's durability: 1 is the game's own, 0 makes it not wear, at most...

## ToolClass — A class of tool, with its starter and the number `ToolBlock.Power` scales from.
- `ToolClass(string Key, string Starter, int WoodDamage, int StoneDamage, int MetalDamage, int MainPower, int Slots, bool Digs)`
- `static readonly Axe -> ToolClass` — The game's axe: it harvests wood.
- `Digs { get; init; } -> bool` — True: it digs the ground, as a pickaxe does.
- `static readonly FishingRod -> ToolClass` — The game's simple fishing rod.
- `static readonly Glider -> ToolClass` — The game's glider, in its own slot.
- `static readonly GrapplingHook -> ToolClass` — The game's grappling hook, in its own slot.
- `Key { get; init; } -> string` — The name JSON gives this class.
- `MainPower { get; init; } -> int` — The number `ToolBlock.Power` scales from: the class's own main damage, or a rake's flattening strength.
- `MetalDamage { get; init; } -> int` — The metal damage of a hit at `ToolClass.MainPower`.
- `static readonly Pickaxe -> ToolClass` — The game's pickaxe: stone and metal, and it digs.
- `static readonly Rake -> ToolClass` — The game's rake: it flattens the ground where it aims, in a base.
- `static readonly Sieve -> ToolClass` — The game's mining sieve: stone, metal and wood, and it digs as deep as the game's sieve.
- `Slots { get; init; } -> int` — How many enhancement slots it has.
- `Starter { get; init; } -> string` — The game's tool it starts from.
- `StoneDamage { get; init; } -> int` — The stone damage of a hit at `ToolClass.MainPower`.
- `static readonly Torch -> ToolClass` — The game's torch: held, it lights and burns down.
- `Use { get; init; } -> ToolUse` — What it does.
- `WoodDamage { get; init; } -> int` — The wood damage of a hit at `ToolClass.MainPower`; `ToolBlock.Power` scales it, and the other two damages along.

## ToolUse — What a tool class does, which decides which `ToolBlock` fields it takes.
enum: Harvest, Flatten, Glide, Hook, Fish, Light

## VisualBlock — What an item looks like.
- `Animated { get; init; } -> AnimatedModel?` — A model with moving parts: a skinned model of the mod's own and the graph that moves it.
- `Carry { get; init; } -> CarryStyle?` `0.2.74` — How the item is carried: the pose a player takes with it, as with the game's weapons of that family (...
- `Dropped { get; init; } -> ItemRef?` — A game item, or an item of this mod, whose model this item shows lying on the ground.
- `Icon { get; init; } -> string?` — The icon alone: `item:<name>`, or a PNG in the mod's folder.
- `Like { get; init; } -> ItemRef?` — A game item, or an item of this mod, whose whole look this item takes: held or worn model, dropped model, collection...
- `Model { get; init; } -> string?` — The model alone: `item:<name>`, or the GUID of a model your `assets/assets.json` serves (then `clients: mod`).
- `Tint { get; init; } -> string?` — `#rrggbb`: the colour of the parts the game lets you tint.
- `Vfx { get; init; } -> VfxRef?` — A VFX on the held model or a placed prop or station.

## WandAttack — One of a wand's attacks: how it is cast and what it sends.
- `Cast { get; init; } -> CastBlock` — The mana it costs and when it leaves the wand.
- `Delivery { get; init; } -> IDeliveryBlock` — How the attack gets there, and what it does when it does.
- `Moves { get; init; } -> WandMoves?` — The motion.
- `Multishot { get; init; } -> int?` `0.2.56` — Projectiles each of the motion's shots sends (2 and more fan out a little), splitting the attack's damage between...

## WandBlock — A one-handed caster whose attacks are spells of its own: it needs no spell item, and never runs out of charges.
- `Class { get; init; } -> PartRef<WeaponClass>?` — How it is held: a class of weapon.
- `Description { get; init; } -> string?` — The wand's description in its tooltip.
- `Heavy { get; init; } -> WandAttack?` — The heavy attack.
- `ItemClass { get; init; } -> ItemClass?` `1.0.0` — The class the item is for: Warrior, Mage or Ranger.
- `Loot { get; init; } -> LootBlock?` — Where else it can be found.
- `Name { get; init; } -> string` — The wand's name, as players read it in its tooltip.
- `OnHit { get; init; } -> HitsRef?` — What every hit its wielder lands does to the target, while it is in hand, with no unlock.
- `OnKill { get; init; } -> HitsRef?` — What a hit that kills does to what it killed, while it is in hand.
- `Perks { get; init; } -> IReadOnlyList<PerkRef>?` — Enhancement slots, from the first.
- `Primary { get; init; } -> WandAttack` — The primary attack.
- `Recipe { get; init; } -> RecipeBlock?` — How it is crafted.
- `Source { get; init; } -> string?` — Where to get it, in the tooltip.
- `Special { get; init; } -> WandAttack?` — The special ability attack, once a player has the game's skill for it.
- `Stats { get; init; } -> PartRef<WeaponStats>?` — Its level, rarity and block.
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes: `Tweak = { { GameFields.Items.MaxStackSize, 5 } }`.
- `Visual { get; init; } -> PartRef<VisualBlock>?` — What it looks like.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## WandMoves — A wand's attack motion, with its timing.
- `WandMoves(string Key, string Sequence, double ReleaseSeconds, int[] Fires, int[] Silenced)`
- `Animation { get; init; } -> MoveAnimation?` — The state the motion plays, as `MoveBlock.Animation` takes it.
- `static readonly Bolt -> WandMoves` — The quick bolt.
- `Fires { get; init; } -> int[]` — The indexes of the sequence's spawn events that send this attack.
- `static readonly Heavy -> WandMoves` — The long wind-up.
- `HitAt { get; init; } -> double?` — Seconds into the motion the attack leaves the wand: the release, as `CastBlock.ReleaseAt` (give one of them, or the...
- `Key { get; init; } -> string` — The name JSON gives this motion (`"bolt"`, `"heavy"`, `"special"`).
- `ReleaseSeconds { get; init; } -> double` — Seconds into the motion where the attack leaves the wand, as the game's sequence has it.
- `Sequence { get; init; } -> string` — The game's own attack sequence it plays, by name.
- `Shots { get; init; } -> int` `0.2.56` — How many projectiles one cast of the motion sends without the game's skills: 1, or `WandMoves.Spread`'s 2.
- `Silenced { get; init; } -> int[]` — The indexes of the sequence's other spawn events, which are switched off so that only the attack goes out.
- `static readonly Special -> WandMoves` — The special ability's throw.
- `static readonly Spread -> WandMoves` `0.2.56` — The game's spread shot ("Multishot +1"): two bolts a little apart, each with half the attack's damage, as the game's...

## WeaponBlock — A weapon that is exactly what its recipe tooltip shows (the crafted-item rule is built in).
- `Class { get; init; } -> PartRef<WeaponClass>` — How it is held and swung: `WeaponClass.Sword`, or your own.
- `Description { get; init; } -> string?` — The weapon's description in its tooltip.
- `ItemClass { get; init; } -> ItemClass?` `1.0.0` — The class the item is for: Warrior, Mage or Ranger.
- `Loot { get; init; } -> LootBlock?` — Where else it can be found.
- `Moves { get; init; } -> WeaponMoves?` — What its attack slots play: its own motions, timing and chains, slot by slot.
- `Name { get; init; } -> string` — The weapon's name, as players read it in its tooltip.
- `OnHit { get; init; } -> HitsRef?` — What every hit its wielder lands does to the target, while it is in hand, with no unlock.
- `OnKill { get; init; } -> HitsRef?` — What a hit that kills does to what it killed, while it is in hand.
- `Perks { get; init; } -> IReadOnlyList<PerkRef>?` — Enhancement slots, from the first.
- `Recipe { get; init; } -> RecipeBlock?` — How it is crafted.
- `Source { get; init; } -> string?` — Where to get it, in the tooltip.
- `Stats { get; init; } -> PartRef<WeaponStats>?` — Its level, power, rarity and damage.
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes: `Tweak = { { GameFields.Items.MaxStackSize, 5 } }`.
- `Visual { get; init; } -> PartRef<VisualBlock>?` — What it looks like.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## WeaponClass — A class of weapon: how it is held and swung, which a look and stats can start from.
- `static readonly Axe -> WeaponClass` — A one-handed axe.
- `static readonly Bow -> WeaponClass` — A bow.
- `static readonly Daggers -> WeaponClass` — A pair of daggers, held in both hands.
- `static readonly Greataxe -> WeaponClass` — A two-handed greataxe.
- `static readonly Greatsword -> WeaponClass` — A two-handed greatsword.
- `static readonly Hammer -> WeaponClass` — A two-handed hammer.
- `Key { get; init; } -> string` — How JSON names a premade.
- `Like { get; init; } -> string?` — In JSON, the premade this one starts from: `{ "like": "sword", ... }`.
- `static readonly Mace -> WeaponClass` — A one-handed mace.
- `Perks { get; init; } -> IReadOnlyList<PerkRef>?` — The perks its weapons have unless they say otherwise.
- `static readonly Shield -> WeaponClass` — A shield.
- `static readonly Staff -> WeaponClass` — A staff, which casts spell items.
- `Stats { get; init; } -> PartRef<WeaponStats>?` — The stats its weapons have unless they say otherwise.
- `static readonly Sword -> WeaponClass` — A one-handed sword.
- `Visual { get; init; } -> PartRef<VisualBlock>?` — The look its weapons have unless they say otherwise.
- `static readonly Wand -> WeaponClass` — What `WandBlock` starts from.

## WeaponMoves — What a weapon's attack slots play, slot by slot.
- `Block { get; init; } -> MoveBlock?` — The block.
- `DodgeAttack { get; init; } -> MoveBlock?` — The attack out of a dodge.
- `Execution { get; init; } -> MoveBlock?` — The finishing blow on a staggered enemy.
- `Heavy { get; init; } -> MoveChain?` — The heavy attack on the ground, one move or a chain.
- `HeavyAir { get; init; } -> MoveBlock?` — The heavy attack in the air.
- `JumpAttack { get; init; } -> MoveBlock?` — The attack in a jump, before the fall.
- `Parry { get; init; } -> MoveBlock?` — The parry.
- `PlungeAttack { get; init; } -> MoveBlock?` — The heavy attack falling onto what is below.
- `Primary { get; init; } -> MoveChain?` — The light attack on the ground, one move or a chain.
- `SneakAttack { get; init; } -> MoveBlock?` — The attack from sneaking.
- `Special { get; init; } -> MoveBlock?` — The special ability, once a player has the game's skill for it.

## WeaponMovesApplicationChangedEvent `0.2.3` — A weapon's moves with follow-ups went somewhere: applied, refused, or removed with its mod.
- `After { get; } -> MoveApplicationResult` — What it answers now.
- `Before { get; } -> MoveApplicationResult` — What `Blocks.MovesStatus` answered before.
- `BlockName { get; } -> string` — The weapon block's name in that mod.
- `ModId { get; } -> string` — The mod whose weapon it is.

## WeaponMoveSlot `0.2.3` — An attack slot of a weapon, as `WeaponMoves` names them: where a `MoveFollowUpBlock` leads.
enum: Primary, Heavy, HeavyAir, DodgeAttack, JumpAttack, PlungeAttack, Block, Parry, Special, Execution, SneakAttack

## WeaponStats — What a weapon's tooltip says: level, power, rarity, damage kinds, block strength and stamina cost.
- `ArrowSpeed { get; init; } -> double?` `0.2.56` — A bow's arrow speed in metres per second (the game's bows: 75 to 100): how fast its arrows leave it.
- `AttackSpeed { get; init; } -> double?` `0.2.56` — How much faster its attacks run, as a multiplier of the class's motions (1.25: a quarter faster), through...
- `Block { get; init; } -> double?` — A shield's block strength, 0..1.
- `Bonus { get; init; } -> IDictionary<EquipBonus, double>?` `0.2.56` — What holding it adds, as `ArmorStats.Bonus` does for a worn piece: `{ [EquipBonus.CritChanceMelee] = 0.08 }`.
- `ChargeTime { get; init; } -> double?` `0.2.56` — A staff's charge time in seconds: a cast charges for the longer of the staff's and the spell's (the spell's own is...
- `Damage { get; init; } -> DamageBlock?` — The kinds it deals.
- `DrawTime { get; init; } -> double?` `0.2.56` — A bow's draw time in seconds (the game's bows: 0.6 and 1.0), times the player's draw-time attribute; the "Draw...
- `ExtraArrows { get; init; } -> int?` `0.2.56` — A bow's extra arrows per shot, at no arrow cost, fanned out a little: the game's own "Multishot" row shows it.
- `FireTime { get; init; } -> double?` `0.2.56` — Seconds a shot or cast takes after the draw or charge (the game's bows: 0.5): a bow's, a staff's (the longer of the...
- `Level { get; init; } -> int` — The tooltip's level; a made weapon has exactly this.
- `Overcharge { get; init; } -> double?` `0.2.56` — Overcharge, a share (0.3: each hit of an attack deals up to 30% more, a new roll every hit): the game's wands roll...
- `ParryPower { get; init; } -> double?` `0.2.56` — The weapon's parry power as its tooltip shows it (the game's two-handed weapons and daggers: 0.7, shields: 1.0): the...
- `Power { get; init; } -> int?` — The tooltip's damage at that level.
- `Rarity { get; init; } -> Rarity` — The rarity: its colour, and how many enhancements it can have (see `WeaponStats.Rarity`).
- `StaminaCost { get; init; } -> int?` — Stamina each use costs; the tooltip follows.

## WornAttach — Where a rigid look sits: the game's slots on the player's skeleton, or `j<index>` for any joint.
- `const ArmLeft = "ArmL" -> string` — The left arm.
- `const Chest = "Chest" -> string` — The chest.
- `const FootLeft = "FootL" -> string` — The left foot.
- `const FootRight = "FootR" -> string` — The right foot.
- `const HandLeft = "HandPalmL" -> string` — The palm of the left hand.
- `const HandRight = "HandPalmR" -> string` — The palm of the right hand.
- `const Head = "Head" -> string` — The head.
- `const KneeLeft = "KneeL" -> string` — The left knee.
- `const KneeRight = "KneeR" -> string` — The right knee.
- `const Pelvis = "Pelvis" -> string` — The pelvis.

## WornLook — What something looks like on the body: a model of your own or a game item's, what it hides and how the rest of the character fits around it.
- `Animated { get; init; } -> AnimatedModel?` `1.0.0` — Only for `CosmeticSlot.Glider`: the wing, a skinned model of the mod's own and the graph that moves it, as...
- `Attach { get; init; } -> string?` — A rigid model: a mesh with no skin, on this slot (`WornAttach`) or `j<index>`.
- `Bones { get; init; } -> string?` `1.0.0` — The bone set of a mod this model is weighted to, by its block name (`boneSets`).
- `Female { get; init; } -> string?` — A second file for a female body, instead of a morph target.
- `Fits { get; init; } -> Fit?` — What it makes the rest of the character do: `Fit.Hood` gives hair its hood cut.
- `Hides { get; init; } -> IReadOnlyList<BodyPart>?` — What is not drawn while this is worn.
- `HidesRegions { get; init; } -> IReadOnlyList<string>?` `1.0.0` — Regions of the game's own body (`BodyRegionBlock`) not drawn while this is worn on a body part, in a place or in one...
- `Icon { get; init; } -> string?` — The icon: a PNG in the mod's folder, or `item:<name>`.
- `Like { get; init; } -> ItemRef?` — A game item, or an item of this mod, whose whole look this takes: its models, what it hides and how it fits.
- `Lods { get; init; } -> IReadOnlyList<string>?` — Coarser files of `WornLook.Model`, from the next level on.
- `Materials { get; init; } -> IDictionary<string, string>` — What draws it: a glTF material's name to a material block's name or a game material's GUID, and `"*"` for every...
- `Model { get; init; } -> string?` — The model: a glTF in the mod's folder.
- `PixelSizes { get; init; } -> IReadOnlyList<double>?` — When each level shows: one per level, 0 first.
- `Variants { get; init; } -> IDictionary<Fit, string>` — Whole models for what the character wears or is: `[Fit.Shield] = "models/coat-shield.glb"`...
- `Vfx { get; init; } -> VfxRef?` `0.2.82` — An effect on the wearer while this armor or vanity piece is visible.
