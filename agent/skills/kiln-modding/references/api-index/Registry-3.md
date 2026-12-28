# Registry (Kiln.Registry): part 3 of 3

## Registry.RegistryAbilityHit `1.0.0` — The ability's hits and area effects in the game's order: index i in a field path (hits[1].time) is the i-th hit, and hits[0] is the first.
- `Duration { get; set; } -> TimeSpan` — How long the impact this hit spawns lives, in seconds (a swing's hit volume, a slam's area); 0: its impact's own...
- `Index { get; } -> int` — The element's index in its list.
- `Time { get; set; } -> TimeSpan` — When this event happens, in seconds from the ability's start.

## Registry.RegistryAbilityImpulse `1.0.0` — The ability's impulses (pushes that move the character itself: a lunge, a jump attack's leap, the glider's updraft) in the game's order: index i in a field path...
- `Duration { get; set; } -> TimeSpan` — How long the push lasts, in seconds (at least 0.01 s, whatever is set): the game spreads the push over it as a speed.
- `Index { get; } -> int` — The element's index in its list.
- `Oriented { get; } -> Registry.RegistryAbilityPushOriented` — The push turned with the character's whole orientation (or the direction the ability aims at), about how far it...
- `Time { get; set; } -> TimeSpan` — When this impulse starts, in seconds from the ability's start.
- `Upright { get; } -> Registry.RegistryAbilityPushUpright` — The push turned with the character's facing but kept upright (y is always up), about how far it moves the character...

## Registry.RegistryAbilityNoise `1.0.0` — The ability's noises creatures can hear in the game's order: index i in a field path (noises[1].time) is the i-th noise, and noises[0] is the first.
- `Index { get; } -> int` — The element's index in its list.
- `Time { get; set; } -> TimeSpan` — When this event happens, in seconds from the ability's start.

## Registry.RegistryAbilityPushOriented `1.0.0` — The push turned with the character's whole orientation (or the direction the ability aims at), about how far it moves the character, in metres.
- `X { get; set; } -> double` — Its x part, in metres (sideways).
- `Y { get; set; } -> double` — Its y part, in metres (up).
- `Z { get; set; } -> double` — Its z part, in metres (forward).

## Registry.RegistryAbilityPushUpright `1.0.0` — The push turned with the character's facing but kept upright (y is always up), about how far it moves the character, in metres.
- `X { get; set; } -> double` — Its x part, in metres (sideways).
- `Y { get; set; } -> double` — Its y part, in metres (up).
- `Z { get; set; } -> double` — Its z part, in metres (forward).

## Registry.RegistryAbilityRelease `1.0.0` — The ability's releases (what it spawns: a projectile, a thrown item, a summon) in the game's order: index i in a field path (releases[1].time) is the i-th release...
- `Chance { get; set; } -> double` — The chance this release spawns at all, from 0 to 1, rolled once each time its moment comes (0.2: one time in five)...
- `Consume { get; set; } -> bool` — Whether each thing this release spawns uses up one of the item the ability spends (the arrow a bow shot fires, the...
- `Count { get; } -> Registry.RegistryAbilityReleaseCount` — How many things this release spawns when it spawns (its skills and chance passed): a whole number from min to max...
- `ForbiddenSkill { get; set; } -> Registry.RegistryId?` — The skill node (skills registry) that stops this release: a character who has it unlocked never spawns it; null: no...
- `Index { get; } -> int` — The element's index in its list.
- `Skill { get; set; } -> Registry.RegistryId?` — The skill node (skills registry) the character must have unlocked for this release to spawn; null: no such condition.
- `Time { get; set; } -> TimeSpan` — When this event happens, in seconds from the ability's start.

## Registry.RegistryAbilityReleaseCount `1.0.0` — How many things this release spawns when it spawns (its skills and chance passed): a whole number from min to max, picked anew each time; a max at or below min always...
- `Max { get; set; } -> int` — The most things this release spawns, 0 to 255; at or below min the count is always min.
- `Min { get; set; } -> int` — The fewest things this release spawns, 0 to 255.

## Registry.RegistryAbilityShake `1.0.0` — The ability's camera shakes in the game's order: index i in a field path (shakes[1].time) is the i-th camera shake, and shakes[0] is the first.
- `Index { get; } -> int` — The element's index in its list.
- `Time { get; set; } -> TimeSpan` — When this event happens, in seconds from the ability's start.

## Registry.RegistryAbilitySound `1.0.0` — The ability's sounds in the game's order: index i in a field path (sounds[1].time) is the i-th sound, and sounds[0] is the first.
- `Index { get; } -> int` — The element's index in its list.
- `Time { get; set; } -> TimeSpan` — When this event happens, in seconds from the ability's start.

## Registry.RegistryAmmunition `1.0.0` — The kind of ammunition the item is (an arrow, a spell, a bait) or, for a weapon or a rod, the kind it shoots (a bow: arrow, a staff: spell); none for every other item.
enum: None, Arrow, Spell, FishingBait

## Registry.RegistryArsenalAttack `1.0.0` — The arsenal's attacks in the game's order.
- `Chance { get; set; } -> double` — The chance the enemy picks this attack when it may (0 to 1).
- `Index { get; } -> int` — The element's index in its list.
- `MaxHeight { get; set; } -> double` — The most a target may be above or below the enemy for this attack, in metres (0: no limit of its own).
- `MaxRange { get; set; } -> double` — The farthest a target may be for this attack, in metres (0: no limit of its own).
- `MinRange { get; set; } -> double` — The nearest a target may be for this attack, in metres.
- `Threat { get; set; } -> double` — How threatening the attack is to the enemy's choice of target and timing.

## Registry.RegistryChange `1.0.0` — An owner-bound live change.
- `Result { get; } -> Registry.RegistryChangeResult` — The last copied outcome (safe to retain after a callback or unload).
- `Revert() -> Registry.RegistryChangeResult` — Reverts on the active world's thread.

## Registry.RegistryChangeOutcome `1.0.0` — The outcome of an explicit registry change.
enum: Applied, PendingWorld, Refused, RestartRequired, WorldRequired, Reverted, Skipped, Unverified, PendingResource

## Registry.RegistryChangeResult `1.0.0` — A copied outcome.
- `RegistryChangeResult(Registry.RegistryChangeOutcome Outcome, uint Accepted, uint Refused, uint Skipped, ulong World, ulong Generation, string? Reason)`
- `Accepted { get; init; } -> uint` — How many edits were accepted.
- `Generation { get; init; } -> ulong` — The registry generation the outcome belongs to (1 at game start, one more at each application of the live fields).
- `Ok { get; } -> bool` — Applied or reverted without refusals or skipped foreign bytes.
- `Outcome { get; init; } -> Registry.RegistryChangeOutcome` — What happened to the change as a whole.
- `Reason { get; init; } -> string?` — Why it is not Ok, in words for a log; null when it is.
- `Refused { get; init; } -> uint` — How many edits were refused; the registry report says why.
- `Skipped { get; init; } -> uint` — How many fields were skipped to keep another writer's bytes.
- `World { get; init; } -> ulong` — The Kiln-owned token of the world the change applied to (as `RegistryWorld.Token`); 0: none.

## Registry.RegistryCreatureKind `1.0.0` — What the creature is, by the behaviour it has: an enemy, a wild animal, a farm animal or pet, a villager.
enum: Enemy, Wildlife, Animal, Villager

## Registry.RegistryDeclareResult `1.0.0` — What a declaration or a binder's entries came to: `RegistryDeclareResult.Ok`, else every reason Kiln refused it.
- `Errors { get; } -> IReadOnlyList<string>` — Why not (every problem found), in Kiln words.
- `Ok { get; } -> bool` — Taken.

## `Registry.RegistryEntries<T>` `1.0.0` — A registry's typed entries.
- `Alter(string pattern, Action<T> edit) -> void` — Edits the selected entries in the alter pass.
- `Final(string pattern, Action<T> edit) -> void` — Edits the selected entries in the final pass.
- `Select(string pattern = "*") -> IReadOnlyList<T>` — A copied selection, in native registry order.
- `this[Registry.RegistryId id] { get; } -> T` — One entry by its Kiln id.
- `this[string id] { get; } -> T` — One entry by its textual Kiln id.

## Registry.RegistryEntry `1.0.0` — An entry of any registry, its fields by Kiln path (`"maxStack"`, `"inputs[2].count"`, `"perks[1]"`), typed by `RegistrySchema`.
- `Count(string listField) -> int` — How many elements a list field has.
- `DisplayName { get; } -> string` — The name players see for the entry, never null or empty (since 0.2.0-dev.32): the same name as the typed entry's...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `RegistryEntry.DisplayName` comes from.
- `Get(string field) -> object?` — The field's value: a whole number as `Int64`, a number as `Double`, `Boolean`, an enum's Kiln name as `String`...
- `Get<T>(string field) -> T` — The field's value converted to `T` (`Int32`, `Int64`, `Single`, `Double`, `Boolean`, `String`, `String`[]...
- `Id { get; } -> Registry.RegistryId`
- `Registry { get; } -> string`
- `Set(string field, object? value) -> void` — Sets the field (an absolute edit, in the callback's pass), checked against its schema type first: a whole number for...
- `Spec(string field) -> Registry.RegistryFieldSpec` — The schema row of a field of this registry.
- `TryGet<T>(string field, out T value) -> bool` — The field's value converted to `T`, as `RegistryEntry.Get`; false when the entry has no value of it (since...

## `Registry.RegistryEntryList<T>` `1.0.0` — A list field whose elements have fields of their own (a recipe's inputs, a drop table's entries).
- `AppendNew() -> T` — Appends a blank element and returns it, to set its fields.
- `Clear() -> void` — Empties the list.
- `Count { get; } -> int` — How many elements the list has.
- `GetEnumerator() -> IEnumerator<T>`
- `RemoveWhere(Func<T, bool> where) -> int` — Removes every element the condition picks; the edit names them by their values, so it stacks with other mods' edits...
- `this[int index] { get; } -> T` — The element at an index.

## Registry.RegistryEntryOperations `1.0.0` — Entry creation and visibility, available only on the registries that support them.
- `static AddLike(this Registry.RegistryEntries<Registry.AbilityEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.AbilityEntry> configure) -> void` — Adds an ability: a copy of a game ability's timed sequence under the current mod's stable id.
- `static AddLike(this Registry.RegistryEntries<Registry.BuffEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Registry.RegistryTexts texts, Action<Registry.BuffEntry> configure) -> void` — Adds a buff like a game buff with its own name and description (one left null shows the like buff's): Kiln clients...
- `static AddLike(this Registry.RegistryEntries<Registry.BuffEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.BuffEntry> configure) -> void` — Adds a buff: a copy of a game buff's record (its program, configs and look) under the current mod's stable id.
- `static AddLike(this Registry.RegistryEntries<Registry.CreatureEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.CreatureEntry> configure) -> void` — Adds a creature: a copy of a game creature's template under the current mod's stable id, with its components...
- `static AddLike(this Registry.RegistryEntries<Registry.DropTableEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.DropTableEntry> configure) -> void` — Adds a drop table of the current mod's own: a copy of a game drop table (its stacks, with their counts and chances)...
- `static AddLike(this Registry.RegistryEntries<Registry.ImpactEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.ImpactEntry> configure) -> void` — Adds an impact: a copy of a game impact's template (a projectile or an area) under the current mod's stable id; it...
- `static AddLike(this Registry.RegistryEntries<Registry.ItemEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Registry.RegistryTexts texts, Action<Registry.ItemEntry> configure) -> void` — Adds a new item as `RegistryEntryOperations.AddLike` does, with its own name and description (`texts`; one left null...
- `static AddLike(this Registry.RegistryEntries<Registry.ItemEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.ItemEntry> configure) -> void` — Adds a new item under the current mod's stable id, inheriting a stable entry's shape and values.
- `static AddLike(this Registry.RegistryEntries<Registry.ItemLootEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.ItemLootEntry> configure) -> void` — Makes an item the current mod adds drop as random loot like another item (its labels, rarities and where it drops)...
- `static AddLike(this Registry.RegistryEntries<Registry.PerkEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Registry.RegistryTexts texts, Action<Registry.PerkEntry> configure) -> void` — Adds a perk like a game perk with its own name and description (one left null shows the like perk's): Kiln clients...
- `static AddLike(this Registry.RegistryEntries<Registry.PerkEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.PerkEntry> configure) -> void` — Adds a perk: a copy of a game perk under the current mod's stable id; items name it in their perks.
- `static AddLike(this Registry.RegistryEntries<Registry.RecipeEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Registry.RegistryId station, Action<Registry.RecipeEntry> configure) -> void` — Adds a recipe at a station: a game station, or one a mod adds (`RegistryEntryOperations.AddLike`, whose recipes are...
- `static AddLike(this Registry.RegistryEntries<Registry.RecipeEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.RecipeEntry> configure) -> void` — Adds a recipe under the current mod's stable id, inheriting the source recipe's station and requirements.
- `static AddLike(this Registry.RegistryEntries<Registry.SkillNodeEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Action<Registry.SkillNodeEntry> configure) -> void` — Adds a skill-tree node like a game node (its effect, kind, class and levels), linked as its like node is.
- `static AddLike(this Registry.RegistryEntries<Registry.SkillNodeEntry> entries, Registry.RegistryId id, Registry.RegistryId like, IReadOnlyList<Registry.RegistryId> links, Action<Registry.SkillNodeEntry> configure) -> void` — Adds a skill-tree node like a game node, linked with `links` (game nodes or nodes a mod adds): it can be unlocked...
- `static AddLike(this Registry.RegistryEntries<Registry.StationEntry> entries, Registry.RegistryId id, Registry.RegistryId like, Registry.RegistryId item, Action<Registry.StationEntry> configure) -> void` — Adds a crafting station of the mod's own, placed by `item` (an item a mod adds); the recipes that name it as their...
- `static Remove(this Registry.RegistryEntries<Registry.ItemEntry> entries, string pattern) -> void` — Hides matching items from loot, drops and recipes.
- `static Remove(this Registry.RegistryEntries<Registry.ItemLootEntry> entries, string pattern) -> void` — Disables matching random-loot entries without removing their items or existing copies.
- `static Remove(this Registry.RegistryEntries<Registry.RecipeEntry> entries, string pattern) -> void` — Hides matching recipes from station lists and the crafting menu; recipe data is retained.
- `static SetTexts(this Registry.RegistryEntries<Registry.BuffEntry> entries, Registry.RegistryId id, Registry.RegistryTexts texts) -> void` — Sets the name or description of one buff by exact ID during GameStart Alter or Final.
- `static SetTexts(this Registry.RegistryEntries<Registry.BuffEntry> entries, string pattern, Registry.RegistryTexts texts) -> void` — Changes the name and description of the buffs `pattern` selects, as `RegistryEntryOperations.SetTexts` does for items.
- `static SetTexts(this Registry.RegistryEntries<Registry.ItemEntry> entries, Registry.RegistryId id, Registry.RegistryTexts texts) -> void` — Sets the name or description of one item by exact ID during GameStart Alter or Final.
- `static SetTexts(this Registry.RegistryEntries<Registry.ItemEntry> entries, string pattern, Registry.RegistryTexts texts) -> void` — Changes the name and description of the items `pattern` selects (an id or a glob), in the alter or final pass: items...
- `static SetTexts(this Registry.RegistryEntries<Registry.LoreEntry> entries, Registry.RegistryId id, Registry.RegistryTexts texts) -> void` — Replaces the title (`RegistryTexts.Name`) and the text (`RegistryTexts.Description`) of one lore note, wherever the...
- `static SetTexts(this Registry.RegistryEntries<Registry.PerkEntry> entries, Registry.RegistryId id, Registry.RegistryTexts texts) -> void` — Sets the name or description of one perk by exact ID during GameStart Alter or Final.
- `static SetTexts(this Registry.RegistryEntries<Registry.PerkEntry> entries, string pattern, Registry.RegistryTexts texts) -> void` — Changes the name and description of the perks `pattern` selects, as `RegistryEntryOperations.SetTexts` does for items.

## Registry.RegistryEquipSlot `1.0.0` — The equipment slot the item goes in (none: an item no slot takes): a weapon, a tool, an armour piece, a ring, a body part of the character, a building material.
enum: None, MeleeWeapon, Tool, BuildTool, MidRangeWeapon, RangeWeapon, Arrow, Spell, FishingBait, TerrainMaterial, WallMaterial, RoofMaterial, OvergrowthMaterial, Head, Chest, Hands, Legs, Feet, Shield, BodyHead, BodyHair, BodyEyebrows, BodyBeard, BodyNeck, BodyCollar, BodyChest, BodyWaist, BodyCrotch, BodyUpperArms, BodyLowerArms, BodyHands, BodyUpperLegs, BodyLowerLegs, BodyFeet, HookShot, Glider, Consumable, Ring, Backpack

## Registry.RegistryFieldAttribute `1.0.0` — Marks a generated property with its qualified Kiln field and when an edit of it takes effect.
- `RegistryFieldAttribute(string field, RegistryApplies applies)` — The attribute of one generated property.
- `Applies { get; } -> RegistryApplies` — When an edit of the field takes effect.
- `Field { get; } -> string` — The qualified field (`items.maxStack`, `recipes.inputs[].count`).
- `JoinedClient { get; set; } -> string` — Multiplayer visibility: now, worldLoad, rejoin, restart, serverOnly, localOnly, or unknown.
- `Raw { get; set; } -> bool` — The raw tier (since 0.2.0-dev.32): a raw map, whose keys' meaning is not proven.
- `Side { get; set; } -> string` — Which process reads the field: both, server, or client.

## Registry.RegistryFieldOutcome `1.0.0` — What became of one registry field the calling mod edited (`Registries.Outcomes`): who won it, the mod's own value and the value in force; or, for an edit the stage...
- `Applied { get; } -> Json.Nodes.JsonNode?` — The field's value in force (the registry's result over every writer).
- `Applies { get; } -> RegistryApplies?` — When the field takes an edit; null for a refused edit without a field.
- `DisplayName { get; } -> string` — The entry's name as players see it (its `IRegistryEntry.DisplayName`), never empty: show it instead of...
- `Field { get; } -> string?` — The field as registry.json names it (`maxStack`, `drops.entries`'s `entries`); null for a refused edit the stage...
- `Id { get; } -> Registry.RegistryId?` — The entry; null for a refused edit the stage could not place on one entry.
- `Mine { get; } -> Json.Nodes.JsonNode?` — The value the calling mod's last edit of the field gave it (what its op made of the value beneath), as registry.json...
- `Refused { get; } -> string?` — Why the stage refused the calling mod's edit (Kiln words, the reason registry.json and kiln.log give...
- `Registry { get; } -> string` — The registry (`items`, `balance`).
- `SaveNote { get; } -> string?` — What this field's edit can do to existing saves (`registry.json`'s `saves` note, for both mapped and raw fields)...
- `Winner { get; } -> string?` — The mod whose value is in force; null when none of the mods' is (the game's own value, or an older path's, stands).
- `Won { get; } -> bool` — True when the calling mod's value is the one in force.

## Registry.RegistryFieldSpec `1.0.0` — One field of a registry schema (Kiln names only): what `RegistrySchema` lists.
- `AddsKeys { get; } -> bool` — A raw map whose keys an entry lacks take an absolute number, which adds the config to the entry (since...
- `Applies { get; } -> RegistryApplies` — When an edit takes effect.
- `Element { get; } -> Registry.RegistryFieldType?` — A list's element type (null for other fields).
- `Field { get; } -> string` — The qualified field (`items.damage.fire`).
- `FixedLength { get; } -> int` — A list of exactly this many elements (0: not fixed, or see `RegistryFieldSpec.LengthField`).
- `Formula { get; } -> string?` — The Kiln formula between the field and the game's numbers (gear.power), if any.
- `Id { get; } -> int` — The field's permanent id ((registry id \<\< 16) | field id; never reused).
- `JoinedClient { get; } -> string` — When a joined Kiln client consumes a server edit: now, worldLoad, rejoin, restart, serverOnly, localOnly, or unknown.
- `LengthField { get; } -> string?` — A list as long as this field's value plus `RegistryFieldSpec.LengthOffset` (null: none).
- `LengthOffset { get; } -> int` — See `RegistryFieldSpec.LengthField`.
- `Max { get; } -> double?` — The highest value (a list of numbers: of its elements).
- `MaxItems { get; } -> int` — A list: at most this many elements (0: no limit).
- `Min { get; } -> double?` — The lowest value (a list of numbers: of its elements).
- `Ops { get; } -> Registry.RegistryOps` — What edits the field takes.
- `Optional { get; } -> bool` — A ref that may be absent (null clears it).
- `Path { get; } -> string` — The field's path in its registry (`damage.fire`).
- `Raw { get; } -> bool` — The raw tier (since 0.2.0-dev.32, a raw map): Kiln proves on each game build that an edit is read, written and taken...
- `ReadOnly { get; } -> bool` — Read-only: no edit takes it.
- `Reference { get; } -> string?` — A ref: the registry whose ids it holds.
- `Registry { get; } -> string` — The registry (the part before the first dot; a declared registry's "\<mod>:\<name>", whose mod id may hold dots).
- `Side { get; } -> string` — Effective process availability: both, server, or client.
- `Since { get; } -> string` — The schema version that published it.
- `Type { get; } -> Registry.RegistryFieldType` — The field's type.
- `Unit { get; } -> string?` — The unit (s, m), if any.
- `Values { get; } -> IReadOnlyList<string>` — An enum's or flags' Kiln names.

## Registry.RegistryFieldType `1.0.0` — The type of a registry field.
enum: Int, Float, Bool, Enum, Flags, Ref, Time, List, Struct, Map

## `Registry.RegistryFixedList<T>` `1.0.0` — A list field of fixed length (xpPerLevel: exactly 5; a value per flame level): read and set one element at a time; it never grows or shrinks.
- `Count { get; } -> int` — How many elements the list has (its fixed length).
- `GetEnumerator() -> IEnumerator<T>`
- `this[int index] { get; set; } -> T` — The element at an index; setting it records an absolute edit of that element.

## Registry.RegistryHardness `1.0.0` — The values of materials.hardness and terrainMaterials.hardness.
enum: Soft, SlightlyHard, ModeratelyHard, Hard, VeryHard, Unbreakable

## Registry.RegistryId `1.0.0` — A registry entry's Kiln id: `game:<stable name>` for the game's entries, `<mod id>:<name>` for a mod's.
- `RegistryId()` — Makes an id from its text.
- `RegistryId(string value)` — Makes an id from its text.
- `Equals(Registry.RegistryId other) -> bool`
- `static Game(string name) -> Registry.RegistryId` — A game entry's id from its stable name (`Game("material_t1_wood_logs")`).
- `IsGame { get; } -> bool` — Whether the id names a game entry.
- `Mod { get; } -> string` — The part before the colon: "game" or the mod's id.
- `Name { get; } -> string` — The part after the colon.
- `static operator !=(Registry.RegistryId left, Registry.RegistryId right) -> bool`
- `static operator ==(Registry.RegistryId left, Registry.RegistryId right) -> bool`
- `static TryParse(string? text, out Registry.RegistryId id) -> bool` — Parses an id; false when the text is not one.
- `Value { get; } -> string` — The id as text (`game:material_t1_wood_logs`).

## Registry.RegistryItemCategory `1.0.0` — The item's category: where the inventory sorts it and what kind of item the game treats it as.
enum: Customization, Equipment, Weapons, Tools, Instrument, FishingRod, BuildTools, Consumables, Ammunition, Materials, Blueprints, Currency, Collectibles, AnimalFood, PetFood, WeaponGem, ColorPalette

## Registry.RegistryItemClass `1.0.0` — The class the item is for.
enum: None, Warrior, Mage, Ranger

## Registry.RegistryMaterialClass `1.0.0` — The values of materials.breaks and terrainMaterials.breaks.
enum: None, Wood, Stone, Metal

## Registry.RegistryOps `1.0.0` — What edits a field takes.
enum: None, Set, Number, List, Indexed

## Registry.RegistryRarities `1.0.0` — The rarities a drop may roll.
enum: None, Common, Uncommon, Rare, Epic, Legendary

## Registry.RegistryRarity `1.0.0` — The values of items.rarity and loot.fixedRarity.
enum: Common, Uncommon, Rare, Epic, Legendary

## Registry.RegistryRawKind `1.0.0` — The kind of a raw map key's value: the config's own type on that entry (one config id can be another kind on another entry).
enum: Sint32, Uint32, Float, Time, Bool, Enum, Reference, Scaled, Other

## Registry.RegistryRawMap `1.0.0` — A raw map field (`buffs.configs`): every config of an entry by the game's config id.
- `Add(uint key, double amount) -> void` — Adds `amount` to a number config: a relative edit, composed as a data pack's `{"add": amount}`, so two mods' adds stack.
- `AddsKeys { get; } -> bool` — Whether a key the entry lacks takes a number, which adds the config (`RegistryFieldSpec.AddsKeys`).
- `Contains(uint key) -> bool` — Whether the entry carries a config with this id.
- `Count { get; } -> int`
- `GetEnumerator() -> IEnumerator<Registry.RegistryRawValue>`
- `Keys { get; } -> IReadOnlyList<uint>` — The config ids the entry carries, in order.
- `static KeyText(uint key) -> string` — A config id as an edit names it: `0x` and 8 lower-case hex digits.
- `Set(uint key, TimeSpan value) -> void` — Sets a time config.
- `Set(uint key, bool value) -> void` — Sets a bool config.
- `Set(uint key, double value) -> void` — Sets a number config (sint32, uint32: a whole number; float).
- `Set(uint key, string name) -> void` — Sets an enum config to one of its value names (`RegistryRawValue.Values`, the game's names).
- `this[uint key] { get; } -> Registry.RegistryRawValue?` — The config with this id, or null when the entry carries none.
- `static TryParseKey(string? text, out uint key) -> bool` — A config id from its text (`0x765574f2`, any case); false when the text is not one.

## Registry.RegistryRawValue `1.0.0` — One key of a raw map: the config id, its kind on the entry and its value.
- `Equals(Registry.RegistryRawValue other) -> bool`
- `Key { get; } -> uint` — The game's config id.
- `Kind { get; } -> Registry.RegistryRawKind` — The config's kind on this entry.
- `Number { get; } -> double` — The value as a number (sint32, uint32, float, a time in seconds); `InvalidOperationException` otherwise.
- `static operator !=(Registry.RegistryRawValue left, Registry.RegistryRawValue right) -> bool`
- `static operator ==(Registry.RegistryRawValue left, Registry.RegistryRawValue right) -> bool`
- `Value { get; } -> object?` — The value: a `Int64` (sint32, uint32), a `Double` (float), a `TimeSpan` (time), a `Boolean`, a `String` (an enum's...
- `Values { get; } -> IReadOnlyList<string>` — An enum config's value names (the game's); empty for other kinds.
- `Writable { get; } -> bool` — Whether an edit can set it (every kind but a reference, a scaled config and another kind).

## Registry.RegistryReady `1.0.0` — A ready notification.
- `RegistryReady(RegistryReadyPhase Phase, ulong Generation, RegistryWorld? World)`
- `Generation { get; init; } -> ulong` — The registry generation now in force (1 at game start, one more at each application of the live fields).
- `Phase { get; init; } -> RegistryReadyPhase` — Which registry snapshot is ready: the game-start one or a world load's live application.
- `World { get; init; } -> RegistryWorld?` — The world the live fields were applied to; null at game start or when no world is known.

## Registry.RegistryReauthorResult `1.0.0` — The answer of `Registries.Reauthor`: Ok when the WorldLoad pass is queued, else why not (since 0.2.0-dev.32).
- `RegistryReauthorResult(bool Ok, string? Reason)`
- `Ok { get; init; } -> bool` — The pass is queued (it runs on a later host tick).
- `Reason { get; init; } -> string?` — Why it was not queued, in Kiln's words; null when Ok.

## Registry.RegistrySchema `1.0.0` — Every registry field Kiln publishes, from schema/registry/*.json.
- `static EditsPerCall { get; } -> IReadOnlyDictionary<string, int>` — How many edits of each registry one call takes (the schema's editsPerCall, 4096 where it declares none): one...
- `static Fields { get; } -> IReadOnlyList<Registry.RegistryFieldSpec>` — Every field, registry by registry.
- `static Find(string qualifiedField) -> Registry.RegistryFieldSpec?` — A field by its qualified name (`items.maxStack`); an index in a list path counts as [] (`recipes.inputs[2].count`).
- `const Format = 1 -> int` — The registry schema format (registrySchema).
- `static Knows(string registry) -> bool` — Whether `registry` is a registry this Kiln has: one of `RegistrySchema.Versions`, or a declared one...
- `static Versions { get; } -> IReadOnlyDictionary<string, string>` — The registries' names and schema versions.

## Registry.RegistryStage `1.0.0` — A callback's stage: its typed entries, read as the pass sees the registries, and its buffered edits (the docs' word for it; RegistryViews' read-only views are another...
- `Abilities { get; } -> Registry.RegistryEntries<Registry.AbilityEntry>` — Abilities (the game's timed action sequences: casts, attacks, abilities), by Kiln id: their timing and length.
- `Add(Action<Registry.RegistryStage> entries) -> void` — Authors new entries in the add pass.
- `Alter(Action<Registry.RegistryStage> edits) -> void` — Authors ordinary field edits, once in the alter pass.
- `Arsenals { get; } -> Registry.RegistryEntries<Registry.ArsenalEntry>` — The enemies' arsenals (the attacks they choose from), by Kiln id.
- `Balance { get; } -> Registry.BalanceEntry` — The singleton balance table.
- `Buffs { get; } -> Registry.RegistryEntries<Registry.BuffEntry>` — Buffs and debuffs, by Kiln id (game:buff_\<32-bit id in hex>): duration, what applying one again does, how strong...
- `Creatures { get; } -> Registry.RegistryEntries<Registry.CreatureEntry>` — Creatures (enemies, wildlife, farm animals, villagers), by Kiln id: the id of the creature's template.
- `Difficulty { get; } -> Registry.DifficultyEntry` — The bounds of the world's difficulty settings (each setting's lowest and highest value).
- `DifficultyPresets { get; } -> Registry.RegistryEntries<Registry.DifficultyPresetEntry>` — The four named world-setting presets (game:default, game:relaxed, game:hard and game:survival), by Kiln id.
- `DifficultyUi { get; } -> Registry.DifficultyUiEntry` — The world settings menu's slider steps on this player's game (game:difficulty_ui): the ordered numbers each...
- `Drops { get; } -> Registry.RegistryEntries<Registry.DropTableEntry>` — Drop tables, by Kiln id.
- `Entries(string registry) -> Registry.RegistryEntries<Registry.RegistryEntry>` — Any registry of `RegistrySchema` by name (`"items"`, or one a later schema adds), its fields by Kiln path: the same...
- `Final(Action<Registry.RegistryStage> edits) -> void` — Authors final edits, once in the final automatic pass.
- `Fishing { get; } -> Registry.RegistryEntries<Registry.FishingEntry>` — Fishing: the game's catches, fishing spots and spawn tables, by Kiln id.
- `Fog { get; } -> Registry.FogEntry` — Volumetric fog on this client (game:fog).
- `Impacts { get; } -> Registry.RegistryEntries<Registry.ImpactEntry>` — Impacts (projectiles and areas: what an ability or a creature spawns that hits or acts by itself), by Kiln id: the...
- `Intro { get; } -> Registry.IntroEntry` — The timing of the start-up logos and the main menu's fade-in on this player's game (game:intro), in seconds...
- `Items { get; } -> Registry.RegistryEntries<Registry.ItemEntry>` — Items, by Kiln id.
- `Knowledge { get; } -> Registry.RegistryEntries<Registry.KnowledgeRewardEntry>` — Character knowledge rewards, by flag id.
- `Limits { get; } -> Registry.LimitsEntry` — Limits the game's code holds as fixed numbers (the most Flame Altars, the gifting distance): Kiln answers the game's...
- `Loot { get; } -> Registry.RegistryEntries<Registry.ItemLootEntry>` — Item loot rules, by Kiln id.
- `LootRules { get; } -> Registry.LootRulesEntry` — The singleton world-wide loot rules (game:loot): the rarity weights of random rolls whose table sets none.
- `Lore { get; } -> Registry.RegistryEntries<Registry.LoreEntry>` — The game's lore notes, by Kiln id: replace a note's title and text with SetTexts.
- `MapMarkerLooks { get; } -> Registry.RegistryEntries<Registry.MapMarkerLookEntry>` — How the map treats each kind of map marker on this player's game, by Kiln id (game:marker_\<the kind's 32-bit id in...
- `MapZoom { get; } -> Registry.MapZoomEntry` — The map's zoom levels on this player's game (game:map_zoom): each level's scale, written in place; client-authored.
- `Materials { get; } -> Registry.RegistryEntries<Registry.BuildingMaterialEntry>` — The game's building materials, by Kiln id (game:building_\<cell id - 128 in hex>): what digging each one takes...
- `Movement { get; } -> Registry.RegistryEntries<Registry.MovementEntry>` — The player templates' movement values, by Kiln id (the template's id; every player's character is made from...
- `Perks { get; } -> Registry.RegistryEntries<Registry.PerkEntry>` — Perks (what a perk on an item grants), by Kiln id: the ids `ItemEntry.Perks` holds.
- `RandomLoot { get; } -> Registry.RegistryEntries<Registry.RandomLootEntry>` — Random loot tables, by Kiln id: game:labels_* (enemies and generic containers), game:world_* (chests placed in the...
- `Recipes { get; } -> Registry.RegistryEntries<Registry.RecipeEntry>` — Recipes, by Kiln id.
- `Skills { get; } -> Registry.RegistryEntries<Registry.SkillNodeEntry>` — The skill tree's nodes, by Kiln id (game:skill_\<node id>): their cost; levels, kind, class and the ability they...
- `Spawns { get; } -> Registry.RegistryEntries<Registry.SpawnerEntry>` — The game's natural spawners (the spawn points that bring enemies and wildlife near players), by Kiln id (the spawner...
- `Stations { get; } -> Registry.RegistryEntries<Registry.StationEntry>` — The crafting stations, by Kiln id (the id of the item that builds each one).
- `Storage { get; } -> Registry.RegistryEntries<Registry.StorageEntry>` — What a base's containers give its crafting, by Kiln id (the template's id): which count as its crafting stock (at...
- `TerrainMaterials { get; } -> Registry.RegistryEntries<Registry.TerrainMaterialEntry>` — The game's terrain materials (soil, stone, ores, sand), by Kiln id (game:terrain_\<cell id in hex>): what digging...
- `View(string view) -> Registry.RegistryViewEdits` — Edits through a registry view, by its paths (`"components[lifeTime].lifeTime"` of a template): each edit is the...
- `World { get; } -> Registry.WorldEntry` — The world's build rules from its scene (no-build zones, the big dungeons' playable areas).

## Registry.RegistryText `1.0.0` — A text players see, in every language or per language: `new RegistryText("Frost Lance") { ["de"] = "Frostlanze" }`.
- `RegistryText()` — No text yet: give one per language (`new RegistryText { ["en"] = "Frost Lance", ["de"] = "Frostlanze" }`).
- `RegistryText(string text)` — The text in every language (`"*"`).
- `Add(string language, string text) -> void` — Adds a language's text (a collection initializer: `new RegistryText { { "en", "Lance" }, { "de", "Lanze" } }`).
- `GetEnumerator() -> IEnumerator<KeyValuePair<string, string>>`
- `static implicit operator Registry.RegistryText(string text) -> Registry.RegistryText` — The text in every language.
- `IsEmpty { get; } -> bool` — Whether no language has a text.
- `Languages { get; } -> IReadOnlyDictionary<string, string>` — The texts by language key, lower case (`"*"`: every language).
- `const MaxBytes = 4096 -> int` — The longest name or description of an item, a perk or a buff, in UTF-8 bytes (kiln.content's longest name).
- `this[string language] { get; set; } -> string?` — The text of a language key (null: none of its own).

## Registry.RegistryTexts `1.0.0` — Name and description for a registry addition or an exact stock entry that supports text edits.
- `Description { get; init; } -> Registry.RegistryText?` — The description players see (an item's tooltip text, a perk's or a buff's description).
- `DisplayName { get; } -> string` — A nonempty label for this edit, available on either side.
- `Name { get; init; } -> Registry.RegistryText?` — The name players see.

## `Registry.RegistryValueList<T>` `1.0.0` — A list field of plain values (perks, ...).
- `Append(params T[] values) -> void` — Appends values.
- `Clear() -> void` — Empties the list.
- `Count { get; } -> int` — How many values the list has.
- `GetEnumerator() -> IEnumerator<T>`
- `Remove(params T[] values) -> void` — Removes every element equal to one of these values.
- `Replace(IEnumerable<T> values) -> void` — Replaces the whole list with these values.
- `this[int index] { get; set; } -> T` — The value at an index; setting it records an absolute edit of that element (a data pack's `"perks[0]"`, since...

## Registry.RegistryView `1.0.0` — One view: a registry (`RegistryViewTier.Stable`) or another resource type of the game (`RegistryViewTier.Advanced`).
- `DisplayName { get; } -> string` — The view's name as words (`terrainMaterials` is "Terrain Materials", `npcDialog` "Npc Dialog"), never null or empty...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `RegistryView.DisplayName` comes from: always `DisplayNameSource.Derived` (made from the view's Kiln name).
- `Field(string path) -> Registry.RegistryViewField?` — A field by its Kiln path (an index reads as the list's row); null when the view has none.
- `Fields { get; } -> IReadOnlyList<Registry.RegistryViewField>` — Its fields on this game build (asked once, then kept: a build's types do not change while it runs).
- `Kind(string kind) -> Registry.RegistryViewKind?` — One kind of value of a variant field, with its fields: `Kind("components[lifeTime]")`, a kind of a variant inside a...
- `Name { get; } -> string` — The view's Kiln name.
- `Select(string selector = "*") -> IReadOnlyList<Registry.RegistryId>` — The ids a selector names, in the view's order: an id, a case-insensitive glob over ids (`"game:quest_*"`, `"*"`), or...
- `this[Registry.RegistryId id] { get; } -> Registry.RegistryViewEntry` — An entry of this view by its id (nothing is read until a field is).
- `this[string id] { get; } -> Registry.RegistryViewEntry` — An entry of this view by its id's text.
- `Tier { get; } -> Registry.RegistryViewTier` — Its tier.
- `TryRead(Registry.RegistryId id, string field, out Json.Nodes.JsonNode? value, out string? reason) -> bool` — One field of one entry as JSON (numbers, true/false, Kiln names, ids, text, lists). false and the reason in Kiln...

## Registry.RegistryViewCover `1.0.0` — A registry field that maps one element of a view field (`RegistryViewField.Covers`).
- `RegistryViewCover(string At, string By, bool Exact, bool Entry, bool Writable)`
- `At { get; init; } -> string` — The view path it maps, with its index or kind (`"components[level].dataStorage[0]"`).
- `By { get; init; } -> string` — The registry field (`"creatures.level"`).
- `Entry { get; init; } -> bool` — Its registry's entries are this view's (see `RegistryViewField.Entry`).
- `Exact { get; init; } -> bool` — It holds the same number or true/false (see `RegistryViewField.Exact`).
- `Writable { get; init; } -> bool` — An edit through the view takes it (`RegistryStage.View`): exact, over the registry's own entries, and a registry...

## Registry.RegistryViewEdit `1.0.0` — One view entry for edits (`RegistryStage.View`).
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id.
- `Set(string path, object? value) -> void` — Edits the registry field that covers `path` for this entry: the same edit as...
- `Target(string path) -> string` — The registry field an edit of `path` makes for this entry (`"impacts.lifetime"`).
- `View { get; } -> string` — The view's name.

## Registry.RegistryViewEdits `1.0.0` — A view's entries for edits (`RegistryStage.View`): every edit is a registry edit of the field that covers the view's path.
- `this[Registry.RegistryId id] { get; } -> Registry.RegistryViewEdit` — One entry by its Kiln id (a template's id is its id in the impacts, creatures and storage registries too).
- `this[string id] { get; } -> Registry.RegistryViewEdit` — One entry by its textual Kiln id.
- `View { get; } -> string` — The view's name.

## Registry.RegistryViewEntry `1.0.0` — One entry of a view.
- `DisplayName { get; } -> string` — The name players see for the entry, never null or empty (since 0.2.0-dev.32).
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `RegistryViewEntry.DisplayName` comes from.
- `Get<T>(string field) -> T` — One field, typed: `Int32`, `Int64`, `Single`, `Double`, `Boolean`, `String` (text, an enum's Kiln name, an id's...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id.
- `Snapshot() -> Registry.RegistryViewSnapshot` — Every field of the entry at once: the values that read and, per field, why the others did not.
- `TryGet<T>(string field, out T value, out string? reason) -> bool` — One field, typed as `RegistryViewEntry.Get`; false and the reason when it does not read for this entry or does not...
- `View { get; } -> Registry.RegistryView` — The view.

## Registry.RegistryViewField `1.0.0` — One field of a view.
- `RegistryViewField(string Path, Registry.RegistryViewFieldType Type, Registry.RegistryViewFieldType? Element, IReadOnlyList<string> Values, string? Ref, bool ReadOnly, Registry.RegistryViewFieldState State, string? Reason, string? CoveredBy, bool Exact)`
- `CoveredBy { get; init; } -> string?` — The registry field over the same member (`"items.maxStack"`): the stable way to read and write it; of several, the...
- `Covers { get; init; } -> IReadOnlyList<Registry.RegistryViewCover>` — Registry fields that map one element of this field (an index, the k-th of a kind)...
- `Element { get; init; } -> Registry.RegistryViewFieldType?` — A list's element kind (`RegistryViewFieldType.Struct`: its fields are rows `"<list>[].<field>"`); null for other fields.
- `Entry { get; init; } -> bool` — `RegistryViewField.CoveredBy`'s registry has this view's entries as its own (the impacts, creatures and storage...
- `Exact { get; init; } -> bool` — CoveredBy holds the same number or true/false, one to one: not a value computed through a formula, an enum's or...
- `Kinds { get; init; } -> IReadOnlyList<string>` — A `RegistryViewFieldType.Variant` field (or a list of them): the Kiln names of the kinds of value it holds...
- `KindsRefused { get; init; } -> IReadOnlyDictionary<string, string>` — Kind names this field does not give on this build, with the reason (a name two of its types derive: use one of the...
- `Path { get; init; } -> string` — Its Kiln path (`"xpReward"`, `"rewardItems[].count"`); read an element with an index (`"rewardItems[2].count"`).
- `Readable { get; } -> bool` — It reads on this build (`RegistryViewFieldState.Readable` or `RegistryViewFieldState.Mapped`).
- `ReadOnly { get; init; } -> bool` — No edit takes it here: a registry's read-only fields, and every advanced field but one a registry field maps one to...
- `Reason { get; init; } -> string?` — Why it does not, in Kiln words; null when it does.
- `Ref { get; init; } -> string?` — An id field: the view whose entries it names; null when none.
- `State { get; init; } -> Registry.RegistryViewFieldState` — Whether it reads on this build.
- `Type { get; init; } -> Registry.RegistryViewFieldType` — Its value kind.
- `Values { get; init; } -> IReadOnlyList<string>` — An enum's or flags' Kiln names.

## Registry.RegistryViewFieldState `1.0.0` — Whether a field can be read on this game build.
enum: Readable, Unread, Removed, Mapped, Unmapped, Unproven

## Registry.RegistryViewFieldType `1.0.0` — A field's value kind in a view.
enum: Int, Float, Bool, Enum, Flags, Time, Id, Text, List, Struct, Unread, Variant

## Registry.RegistryViewKind `1.0.0` — One kind of value of a variant field (a template's `components[lifeTime]`), with its own fields, their paths from the view's root (`"components[lifeTime].lifeTime"`).
- `Field { get; } -> string` — The variant field's path (`"components"`).
- `Fields { get; } -> IReadOnlyList<Registry.RegistryViewField>` — The kind's fields on this game build, their paths from the view's root.
- `Name { get; } -> string` — The kind's Kiln name (`"lifeTime"`).
- `View { get; } -> string` — The view's name.

## Registry.RegistryViews `1.0.0` — The views of the running game: every registry (stable) and every other resource type (advanced), under Kiln names.
- `static All { get; } -> IReadOnlyList<Registry.RegistryView>` — Every view, stable ones first.
- `static Available { get; } -> bool` — Kiln serves the views here (they open once the game's resources are loaded: before that, calls throw...
- `static EntryOf(string registry, Registry.RegistryId id) -> Registry.RegistryViewEntry` — The view whose entries are a registry's entries (the impacts, creatures and storage registries: `template`), and...
- `static Find(string name) -> Registry.RegistryView?` — A view by its name (`"items"`, `"quest"`); null when this game build has none.
- `const Service = "kiln.registry.view" -> string` — The native service and capability row (`kiln.registry.view`).

## Registry.RegistryViewSnapshot `1.0.0` — Every field of one entry as copied values, and the fields it refused with their reasons.
- `RegistryViewSnapshot(string View, Registry.RegistryId Id, IReadOnlyDictionary<string, Json.Nodes.JsonNode?> Fields, IReadOnlyDictionary<string, string> Refused)`
- `DisplayName { get; } -> string` — The name players see for the entry, never null or empty: the same as `RegistryViewEntry.DisplayName` of...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `RegistryViewSnapshot.DisplayName` comes from.
- `Fields { get; init; } -> IReadOnlyDictionary<string, Json.Nodes.JsonNode?>` — Kiln path to value (a list's element fields inside the list's value).
- `Id { get; init; } -> Registry.RegistryId` — The entry.
- `Refused { get; init; } -> IReadOnlyDictionary<string, string>` — Kiln path to the reason that field did not read for this entry.
- `View { get; init; } -> string` — The view's name.

## Registry.RegistryViewTier `1.0.0` — How far a view's names and fields are promised (the tiers of docs/kiln/modding/tiers.md).
enum: Stable, Advanced

## Registry.SkillNodeClass `1.0.0` — The class the node belongs to (its colour on the skill screen).
enum: Warrior, Mage, Ranger, Neutral

## Registry.SkillNodeEntry `1.0.0` — An entry of the skills registry.
- `Amount { get; set; } -> double` — How much the node gives: the amount its effect adds (an attribute node's +1 to its attribute, a passive's share: 0.2...
- `AmountPerLevel { get; set; } -> double` — How much more a node with levels gives at each level (the game scales it by the node's level, over amount).
- `Class { get; } -> Registry.SkillNodeClass` — The class the node belongs to (its colour on the skill screen).
- `Cost { get; set; } -> int` — The skill points one unlock costs (each level of a node with levels costs it again).
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the game's text of the node's name...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `SkillNodeEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Kind { get; } -> Registry.SkillNodeKind` — The node's kind: a root of the tree, an attribute, an active skill (it unlocks an ability) or a passive skill.
- `Links { get; } -> Registry.RegistryValueList<Registry.RegistryId>` — The nodes linked with this one, in either direction: a node can be unlocked once one of them is unlocked (a root...
- `MaxLevel { get; } -> int` — How many levels the node has: 0 is one unlock, 1 to 7 are levels.
- `Registry { get; } -> string` — The registry's name.
- `Unlocks { get; } -> Registry.RegistryId?` — The ability item the node unlocks; absent for every node that unlocks none.

## Registry.SkillNodeKind `1.0.0` — The node's kind: a root of the tree, an attribute, an active skill (it unlocks an ability) or a passive skill.
enum: Root, Attribute, Active, Passive

## Registry.SpawnerAmount `1.0.0` — How many creatures one spawn brings.
- `Max { get; set; } -> int` — The most a spawn brings.
- `Min { get; set; } -> int` — The fewest a spawn brings.

## Registry.SpawnerEntry `1.0.0` — An entry of the spawns registry.
- `Amount { get; } -> Registry.SpawnerAmount` — How many creatures one spawn brings.
- `DespawnRange { get; set; } -> double` — How far, in metres, players must be before the spawner's creatures may be despawned.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the name of the spawner's template...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `SpawnerEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `MaxAlive { get; set; } -> int` — How many of the spawner's creatures may live at once (0: no limit, the game's own value for most spawners).
- `Range { get; } -> Registry.SpawnerRange` — How far from the spawner, in metres, its creatures appear.
- `Registry { get; } -> string` — The registry's name.
- `Respawn { get; set; } -> bool` — The spawner spawns again after its creatures are gone.
- `Template { get; } -> Registry.RegistryViewEntry` — This entry's template in the registry views (`RegistryViews.EntryOf`): every component of it, read-only, through its...
- `Timeout { get; } -> Registry.SpawnerTimeout` — How long the spawner waits between spawns, in seconds (a random time between min and max), and before its first.

## Registry.SpawnerRange `1.0.0` — How far from the spawner, in metres, its creatures appear.
- `Max { get; set; } -> double` — The farthest, in metres.
- `Min { get; set; } -> double` — The nearest, in metres.

## Registry.SpawnerTimeout `1.0.0` — How long the spawner waits between spawns, in seconds (a random time between min and max), and before its first.
- `Initial { get; set; } -> TimeSpan` — Before its first spawn.
- `Max { get; set; } -> TimeSpan` — The longest wait.
- `Min { get; set; } -> TimeSpan` — The shortest wait.

## Registry.StationEntry `1.0.0` — An entry of the stations registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the name of the item that builds the...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `StationEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Item { get; } -> Registry.RegistryId?` — The item that builds the station (a villager's station: the villager's item); absent for the stations of the flame...
- `Npc { get; } -> bool` — The station is a villager's (a crafter or a trader), not one the player builds.
- `Registry { get; } -> string` — The registry's name.

## Registry.StorageEntry `1.0.0` — An entry of the storage registry.
- `AreaDeposit { get; set; } -> bool` — A crafting stock container takes area deposits (the quick stack station's deposit into the base's storage) unless a...
- `CraftingStock { get; set; } -> bool` — The container counts as its base's crafting stock (its linked storage): a station's fill and crafting from base...
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the name of the container's template...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `StorageEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Loot { get; } -> Registry.StorageLoot` — The random loot a container gives when a player opens it: the game's loot chests (game:lootchest_*) and loot...
- `Registry { get; } -> string` — The registry's name.
- `Template { get; } -> Registry.RegistryViewEntry` — This entry's template in the registry views (`RegistryViews.EntryOf`): every component of it, read-only, through its...
- `Water { get; } -> bool` — The entry is one of its base's water sources while it holds water (the game's wells and water barrels): a seedling...

## Registry.StorageLoot `1.0.0` — The random loot a container gives when a player opens it: the game's loot chests (game:lootchest_*) and loot containers (game:lootcontainer_*, such as the bodies and...
- `Slots { get; } -> Registry.StorageLootSlots` — How many random loot rolls opening the container gives: a number from min to max.
- `SlotsCap { get; } -> int` — The container's slot count (the inventory slots its template gives it): the most random items the game puts in it...

## Registry.StorageLootSlots `1.0.0` — How many random loot rolls opening the container gives: a number from min to max.
- `Max { get; set; } -> int` — The most random loot rolls.
- `Min { get; set; } -> int` — The fewest random loot rolls.

## Registry.TerrainMaterialEntry `1.0.0` — An entry of the terrainMaterials registry.
- `BlocksPerLoot { get; set; } -> int` — How many terrain cells a player digs for one loot item.
- `Breaks { get; set; } -> Registry.RegistryMaterialClass` — The material's class for a tool's class modifiers (an axe against wood, a pickaxe against stone and metal); none...
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the material's name as...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `TerrainMaterialEntry.DisplayName` comes from.
- `Hardness { get; set; } -> Registry.RegistryHardness` — How hard the material is to dig: a tool's damage per hardness decides how fast it goes; unbreakable cannot be dug by...
- `Health { get; set; } -> int` — The material's health points: what a dig has to deal to remove one terrain cell (cost = health / the tool's damage...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Loot { get; } -> Registry.RegistryId?` — The item digging gives back (the ore, soil or stone); absent for the few ids without one.
- `Registry { get; } -> string` — The registry's name.

## Registry.WorldEntry `1.0.0` — An entry of the world registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the registry's name as words...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `WorldEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `NoBuildZones { get; } -> Registry.RegistryEntryList<Registry.WorldNoBuildZone>` — The world's no-build zones: boxes in which nothing may be built.
- `PlayableAreas { get; } -> Registry.RegistryEntryList<Registry.WorldPlayableArea>` — The playable areas of the world's big dungeons: boxes the game keeps players inside while they are in that dungeon...
- `Registry { get; } -> string` — The registry's name.

## Registry.WorldNoBuildZone `1.0.0` — The world's no-build zones: boxes in which nothing may be built.
- `Index { get; } -> int` — The element's index in its list.
- `Max { get; } -> Registry.WorldNoBuildZoneMax` — The zone's highest corner
- `Min { get; } -> Registry.WorldNoBuildZoneMin` — The zone's lowest corner

## Registry.WorldNoBuildZoneMax `1.0.0` — The zone's highest corner
- `X { get; set; } -> double` — The zone's highest corner: the position along x, in metres from the world's origin.
- `Y { get; set; } -> double` — The zone's highest corner: the position up (height), in metres from the world's origin.
- `Z { get; set; } -> double` — The zone's highest corner: the position along z, in metres from the world's origin.

## Registry.WorldNoBuildZoneMin `1.0.0` — The zone's lowest corner
- `X { get; set; } -> double` — The zone's lowest corner: the position along x, in metres from the world's origin.
- `Y { get; set; } -> double` — The zone's lowest corner: the position up (height), in metres from the world's origin.
- `Z { get; set; } -> double` — The zone's lowest corner: the position along z, in metres from the world's origin.

## Registry.WorldPlayableArea `1.0.0` — The playable areas of the world's big dungeons: boxes the game keeps players inside while they are in that dungeon (it puts a player who leaves one back).
- `Index { get; } -> int` — The element's index in its list.
- `Max { get; } -> Registry.WorldPlayableAreaMax` — The area's highest corner
- `Min { get; } -> Registry.WorldPlayableAreaMin` — The area's lowest corner

## Registry.WorldPlayableAreaMax `1.0.0` — The area's highest corner
- `X { get; set; } -> double` — The area's highest corner: the position along x, in metres from the world's origin.
- `Y { get; set; } -> double` — The area's highest corner: the position up (height), in metres from the world's origin.
- `Z { get; set; } -> double` — The area's highest corner: the position along z, in metres from the world's origin.

## Registry.WorldPlayableAreaMin `1.0.0` — The area's lowest corner
- `X { get; set; } -> double` — The area's lowest corner: the position along x, in metres from the world's origin.
- `Y { get; set; } -> double` — The area's lowest corner: the position up (height), in metres from the world's origin.
- `Z { get; set; } -> double` — The area's lowest corner: the position along z, in metres from the world's origin.

## RegistryApplies `1.0.0` — When an edit of a registry field takes effect: every field of every registry carries one (the schema's "applies", the same numbers as the native...
enum: Now, WorldLoad, Restart
