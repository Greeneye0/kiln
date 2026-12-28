# Blocks (Kiln.Blocks): items, part 1 of 2

## AmmoBlock — What an arrow adds to the bow that shoots it.
- `Damage { get; init; } -> DamageBlock?` — The kinds it deals: the shares count, as for a weapon.
- `Delivery { get; init; } -> IDeliveryBlock?` — A flight of its own.
- `Power { get; init; } -> int?` — The power it adds to the bow's.

## AnimatedModel — A model that moves, for the hand, a glider's wing, a chest or a door: the skinned model and the graph, each a GUID or the name of the `model` or `graph` step of...
- `DisplayName { get; } -> string` `1.0.0` — Its name for people, never null or empty: `AnimatedModel.Model` as written, else "Animated model".
- `Graph { get; init; } -> string?` — The graph that plays its clip: a GUID, or the name of its `graph` step.
- `LeftGraph { get; init; } -> string?` — Daggers only: the left hand's graph.
- `LeftModel { get; init; } -> string?` — Daggers only: the left hand's model.
- `Model { get; init; } -> string?` — The skinned model: a GUID, or the name of its `model` step.

## ArmorBlock — Something worn: its slot, its stats and its look.
- `Description { get; init; } -> string?` — The piece's description in its tooltip.
- `ItemClass { get; init; } -> ItemClass?` `1.0.0` — The class the item is for: Warrior, Mage or Ranger.
- `Look { get; init; } -> PartRef<WornLook>?` — What it looks like on the body: a model of the mod's own, skinned or on one joint, for both bodies...
- `Loot { get; init; } -> LootBlock?` — Where else it can be found.
- `Name { get; init; } -> string` — The piece's name, as players read it in its tooltip.
- `OnHitTaken { get; init; } -> HitsRef?` — What every hit the wearer takes does to whoever dealt it, while it is worn, with no unlock.
- `Perks { get; init; } -> IReadOnlyList<PerkRef>?` — Enhancement slots, from the first.
- `Recipe { get; init; } -> RecipeBlock?` — How it is crafted.
- `Set { get; init; } -> PartRef<ArmorSet>?` — A family of looks: this piece takes the look the set has for its slot.
- `Slot { get; init; } -> PartRef<ArmorSlot>` — Where it is worn: `ArmorSlot.Chest`, or your own slot.
- `Source { get; init; } -> string?` — Where to get it, in the tooltip.
- `Stats { get; init; } -> PartRef<ArmorStats>?` — Its level, rarity, armour and bonuses.
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes: `Tweak = { { GameFields.Items.MaxStackSize, 5 } }`.
- `Visual { get; init; } -> PartRef<VisualBlock>?` — What it looks like as an item.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## ArmorLook — An armor set's look for a slot: a `VisualBlock` (a game item's look) or a `WornLook`, inline, from `Blocks.Define`, or by name.
- `static implicit operator ArmorLook(BlockHandle<VisualBlock> handle) -> ArmorLook` — The visual block that `Blocks.Define` returned.
- `static implicit operator ArmorLook(BlockHandle<WornLook> handle) -> ArmorLook` — The worn look that `Blocks.Define` returned.
- `static implicit operator ArmorLook(VisualBlock block) -> ArmorLook` — A visual block written in place.
- `static implicit operator ArmorLook(WornLook block) -> ArmorLook` — A worn look written in place.
- `static implicit operator ArmorLook(string name) -> ArmorLook` — A look by block name, of either kind.
- `Name { get; } -> string?` — A block's name, of either kind: which one is found when the set is used.
- `Visual { get; } -> PartRef<VisualBlock>?` — The visual block (a game item's look), when the look was made from one.
- `Worn { get; } -> PartRef<WornLook>?` — The worn look, when the look was made from one.

## ArmorResist — Armour against one kind.
- `Blunt { get; init; } -> int` — Armour against blunt damage.
- `Cut { get; init; } -> int` — Armour against cutting damage.
- `Fire { get; init; } -> int` — Armour against fire damage.
- `Ice { get; init; } -> int` — Armour against ice damage.
- `Lightning { get; init; } -> int` — Armour against lightning damage.
- `Pierce { get; init; } -> int` — Armour against piercing damage.
- `Shroud { get; init; } -> int` — Armour against shroud damage.

## ArmorSet — A family of looks, one per slot.
- `Arms { get; init; } -> ArmorLook?` — The look for the arms slot: a `VisualBlock` or a `WornLook`.
- `Chest { get; init; } -> ArmorLook?` — The look for the chest slot: a `VisualBlock` or a `WornLook`.
- `Cloak { get; init; } -> ArmorLook?` `1.0.0` — The look for the cloak slot: a `WornLook`.
- `Feet { get; init; } -> ArmorLook?` — The look for the feet slot: a `VisualBlock` or a `WornLook`.
- `Head { get; init; } -> ArmorLook?` — The look for the head slot: a `VisualBlock` or a `WornLook`.
- `Key { get; init; } -> string` — How JSON names a premade.
- `Legs { get; init; } -> ArmorLook?` — The look for the legs slot: a `VisualBlock` or a `WornLook`.
- `static readonly Mage -> ArmorSet` — The game's mage armour looks, one per slot.
- `static readonly Ranger -> ArmorSet` — The game's ranger armour looks, one per slot.
- `static readonly Warrior -> ArmorSet` — The game's warrior armour looks, one per slot.

## ArmorSlot — Where a piece is worn.
- `static readonly Arms -> ArmorSlot` — The arms slot.
- `static readonly Chest -> ArmorSlot` — The chest slot.
- `static readonly Cloak -> ArmorSlot` `1.0.0` — The cloak slot, on the back beside the chest piece.
- `static readonly Feet -> ArmorSlot` — The feet slot.
- `static readonly Head -> ArmorSlot` — The head slot.
- `Key { get; init; } -> string` — How JSON names a premade.
- `static readonly Legs -> ArmorSlot` — The legs slot.
- `Like { get; init; } -> string?` — In JSON, the premade this one starts from.
- `static readonly Ring -> ArmorSlot` — The ring slot.
- `Stats { get; init; } -> PartRef<ArmorStats>?` — The stats pieces of this slot have unless they say otherwise.
- `Visual { get; init; } -> PartRef<VisualBlock>?` — The look pieces of this slot have unless they say otherwise.

## ArmorStats — What a piece of armor gives.
- `Bonus { get; init; } -> IDictionary<EquipBonus, double>?` — What wearing it adds: `{ [EquipBonus.Health] = 60 }`.
- `Level { get; init; } -> int` — The tooltip's level; a made piece has exactly this.
- `Magical { get; init; } -> int?` — The tooltip's magical armour.
- `Physical { get; init; } -> int?` — The tooltip's physical armour.
- `Rarity { get; init; } -> Rarity` — The rarity: its colour, and how many enhancements it can have (see `ArmorStats.Rarity`).
- `Resist { get; init; } -> ArmorResist?` — Armour against one kind, on top of the two above.

## Barber — Hair and beards on characters, on the server world.
- `static Of(EntityId character) -> (uint Hair, uint Beard)?` — The item ids a character wears as hair and beard (the overlay's, else the game's).
- `static Wear(EntityId character, BlockHandle look) -> bool` — Puts a hair or beard block on a character: a player, or a villager.
- `static Wear(EntityId character, uint item, bool beard) -> bool` — The same with an item id: a game hair or beard (`VC_Hair_*`, `VC_Beard_*`), a mod's, or 0 for none.

## BeardBlock — A beard: a `WornLook` on the jaw.
- `Colors { get; init; } -> IReadOnlyList<LookRef>` `1.0.0` — The colours pickers offer with it: hair `CharacterColorBlock`s (beards: hair or beard ones) or the game's hair...
- `Description { get; init; } -> string?` — What the item says about the beard, as players read it.
- `Look { get; init; } -> PartRef<WornLook>` — The look worn on the jaw: a `WornLook` written in place, by handle or by block name.
- `Name { get; init; } -> string` — The beard's name, as players read it on its item.
- `Preview { get; init; } -> string?` `1.0.0` — Its picture for Kiln's pickers: a PNG in the mod's folder (at most 1024x1024; a missing or broken one is left out...
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes.
- `Unlock { get; init; } -> LookUnlock?` `1.0.0` — Who may pick it at the barber (Kiln clients list it there) and in Kiln's pickers; null: anyone.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## BlockIdentity `0.2.14` — A fixed identity for an item or recipe block, in place of the one Kiln derives from the mod and the block's name: `Identity = BlockIdentity.Legacy(new Guid("..."))`.
- `Guid { get; } -> Guid` — The GUID the block is defined under.
- `Id { get; } -> uint` — The game's id of it: FNV-1a over the GUID's 16 bytes, as for every item and recipe.
- `static Legacy(Guid guid) -> BlockIdentity` — The GUID another loader gave the item or recipe.
- `static Legacy(uint id) -> BlockIdentity` — Only the game id another loader gave it, when its GUID is not known: the block gets a GUID whose FNV-1a is `id` (the...

## BodyPart — A body part or a worn piece a look hides while it is worn.
enum: Head, Hair, EyeBrow, Beard, Neck, Collar, Chest, Waist, Crotch, UpperArms, LowerArms, Hands, UpperLegs, LowerLegs, Feet, ArmorHead, ArmorUpperBody, ArmorArms, ArmorLowerBody, ArmorFeet, RingLeft, RingRight, Shield, MainHand

## BodyPartBlock `1.0.0` — A custom humanoid body part on the existing player rig: a `WornLook` for one of the 15 `BodyPartSlot` slots (for example `BodyPartSlot.Head`, `BodyPartSlot.EyeBrow`...
- `Description { get; init; } -> string?` — What the item says about the body part.
- `Gradient { get; init; } -> PartGradient` — A part in a place: the gradient of the character's hair or beard colour, for a material of the game's that takes...
- `HiddenBy { get; init; } -> IReadOnlyList<BodyPart>?` — A part in a place: not drawn while any of these equipment slots draws something (`armorUpperBody`, `shield`).
- `HiddenFor { get; init; } -> Fit?` — A part in a place: not drawn while any of these fits is raised (`hat`, `hood`).
- `HiddenWith { get; init; } -> IReadOnlyList<BodyPart>?` — A part in a place: not drawn while what the character wears hides any of these body parts (a chest piece that covers...
- `HideInFirstPerson { get; init; } -> bool` — A part in a place: not drawn on the player's own character in first person.
- `Look { get; init; } -> PartRef<WornLook>` — What the body part looks like on the player rig: a `WornLook` written in place, by handle or by block name.
- `Name { get; init; } -> string` — The body part's display name, as players read it in `CharacterCatalog` and on its item.
- `Part { get; init; } -> BodyPartSlot` — Which of the game's 15 humanoid body slots this part occupies, replacing the game's part there.
- `Place { get; init; } -> BodyPlaceRef?` — The place of a mod's this part goes in (`BodyPlaceBlock`): the block's name for a place of this mod, `mod-id:name`...
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## BodyParts `1.0.0` — Assigning custom body parts on characters on the server world through `Appearance`.
- `static Clear(EntityId character, BodyPartSlot slot) -> bool` — Removes any custom body-part override for `slot` on `character` so the character's preset part draws again.
- `static Wear(EntityId character, BlockHandle part) -> bool` — Assigns a `BodyPartBlock`, `HairBlock` or `BeardBlock` to a character (player or villager) through `Appearance.Set`...
- `static Wear(EntityId character, BodyPartSlot slot, LookItemRef item) -> bool` — Assigns a body part item (a game part from `CharacterCatalog`, a mod part, or `LookItemRef.None` to hide the slot)...

## BodyPlaceBlock `1.0.0` — A place on the character that holds one body part: a spot of a mod's own beside the game's 15 slots.
- `Description { get; init; } -> string?` — What the place is for, as pickers show it.
- `Name { get; init; } -> string` — The place's name, as pickers show it (its `DisplayName`).
- `Unlock { get; init; } -> LookUnlock?` — Who may pick a part for it in Kiln's pickers (null: anyone).
- `Was { get; init; } -> string?` — The block's earlier name, after a rename: saved characters keep the parts they have in the place.

## BodyRegionBlock `1.0.0` — A region of one of the game's own body parts that a worn part can hide (`WornLook.HidesRegions`), or code (`BodyRegions.Hide`): the ears of the head, say, without...
- `Bone { get; init; } -> string?` — A joint of the player's skeleton: everything weighted at least half to it belongs to the region.
- `Model { get; init; } -> string?` — A closed mesh of the mod's own (a .glb or .gltf file) that holds the region, in the same space as the volumes.
- `Name { get; init; } -> string` — The region's name, as tools show it (its `DisplayName`).
- `Of { get; init; } -> BodyPartSlot` — Which of the game's body parts the region is on: every model the game has for that slot gets the region.
- `Volumes { get; init; } -> IReadOnlyList<RegionVolume>?` — Ellipsoids that hold the region.
- `Was { get; init; } -> string?` — The block's earlier name, after a rename: saved characters keep the region hidden.

## BoneClipBlock `1.0.0` — A clip for bones: a bone set's own, the player's, or both, laid over what the game plays.
- `Animation { get; init; } -> string?` — The animation's name in the file.
- `Bones { get; init; } -> IReadOnlyDictionary<string, float>?` — The bones the clip moves and how much of it each takes (0 to 1), by bone or group (`Head`, `Legs`).
- `Fade { get; init; } -> float` — Seconds it blends in and out.
- `Gltf { get; init; } -> string` — The glTF or GLB file in the mod's folder that holds the animation.
- `KeepsDirection { get; init; } -> IReadOnlyList<string>` — Bones of the player's (or groups) that keep the direction the game gave them: what turns above them does not turn them.
- `Loop { get; init; } -> bool` — True: it starts over at its end.
- `Name { get; init; } -> string?` — The clip's name as players read it.
- `Order { get; init; } -> int` — Where it applies among the clips a character plays: a higher order lies over a lower one.
- `Set { get; init; } -> string?` — The bone set whose own bones the clip may move, by block name (`mod:name` for another mod's).
- `Speed { get; init; } -> float` — How fast: 1 as the file has it, 0 holds its first frame.
- `Was { get; init; } -> string?` — The name this block had before a rename.
- `Weight { get; init; } -> float` — How much of the pose it takes, 0 to 1.
- `While { get; init; } -> PlayerStateRef?` — When Kiln plays it by itself: `"always"`, or a player state or action as `PlayerStateRef` reads it...

## BoneSetBlock `1.0.0` — Bones of a mod's own on the player's skeleton, read from one glTF file made from `kiln skeleton player`: all 102 of the player's bones, and the mod's own hanging...
- `Model { get; init; } -> string` — The glTF or GLB file in the mod's folder whose armature has the player's bones and the mod's.
- `Name { get; init; } -> string?` — The set's name as players read it.
- `Swing { get; init; } -> IReadOnlyList<ModelChainBlock>` — Lines of own bones the game swings by itself (tail, cloth tassel, braid).
- `Was { get; init; } -> string?` — The name this block had before a rename.

## CarryStyle `0.2.74` — How a thing is carried: the game's weapon families (`keen::PrimaryAnimationSet`), by which a player's poses are picked.
- `static readonly Bow -> CarryStyle` — A bow.
- `DisplayName { get; } -> string` — The name to show for it.
- `static readonly DualWield -> CarryStyle` — A weapon in each hand.
- `static readonly GreatSword -> CarryStyle` — A great sword.
- `Key { get; } -> string` — How JSON names it: the game's own name.
- `static readonly None -> CarryStyle` — With no weapon family's pose.
- `static readonly SingleAndShield -> CarryStyle` — A one-handed weapon beside a shield.
- `static readonly SingleNoShield -> CarryStyle` — A one-handed weapon on its own.
- `static readonly Staff -> CarryStyle` — A staff.
- `static readonly TwoHanded -> CarryStyle` — A two-handed weapon.
- `static readonly Wand -> CarryStyle` — A wand.

## CharacterColorBlock `1.0.0` — A named character colour of a mod: a skin, hair, beard, eye or eyebrow colour pickers offer beside the game's (`CharacterCatalog`) and looks name (`Appearance.Set`, a...
- `Base { get; init; } -> string?` — The game's colour of the same list the game's bytes keep ("Skin 03", "Hair Colour 12", its number or its id); null...
- `Color { get; init; } -> string` — The colour, `"#rrggbb"`: a hair or beard colour's at the root.
- `Kind { get; init; } -> CharacterColorKind` — Which list it is in: `CharacterColorKind.Skin`, `CharacterColorKind.Hair` (hair and beards)...
- `Name { get; init; } -> string` — The colour's name on every picker (its `DisplayName`).
- `Tips { get; init; } -> string?` — Hair and beard: the colour at the tips, `"#rrggbb"`; null: `CharacterColorBlock.Color` all along.
- `Unlock { get; init; } -> LookUnlock?` — Who may pick it in the barber and Kiln's pickers (null: anyone).
- `Was { get; init; } -> string?` — The name this block had before a rename.

## CharacterPresetBlock `1.0.0` — A character preset of a mod: what a character made from it looks like (body type, voice, hairstyle, beard, the five colours, body part items), grouped by the mod's...
- `Base { get; init; } -> string` — The game's preset it starts from ("Preset 07", its number, or its id): every field left out is its, and the game's...
- `Beard { get; init; } -> LookRef?` — The beard: a `BeardBlock`, one of the game's, or `"none"`; null: `CharacterPresetBlock.Base`'s.
- `BeardColor { get; init; } -> LookRef?` — The beard colour: a hair or beard `CharacterColorBlock` or one of the game's hair colours; null...
- `Body { get; init; } -> BodyType?` — The body type; null: `CharacterPresetBlock.Base`'s.
- `Data { get; init; } -> object?` — The mod's own data of the preset (any value JSON can hold: `new { darkvision = 18 }`), handed back as...
- `EyeBrows { get; init; } -> LookRef?` — The eyebrow colour: an eyebrow `CharacterColorBlock` or one of the game's; null: `CharacterPresetBlock.Base`'s.
- `Eyes { get; init; } -> LookRef?` — The eye colour: an eye `CharacterColorBlock` or one of the game's; null: `CharacterPresetBlock.Base`'s.
- `Group { get; init; } -> string?` — The mod's grouping of its presets ("Race", "Class", "Faction"): pickers show presets by group.
- `Hair { get; init; } -> LookRef?` — The hairstyle: a `HairBlock`, one of the game's ("Pony Bun", "VC_Hair_04_01_pixie") or `"none"` (bald); null...
- `HairColor { get; init; } -> LookRef?` — The hair colour: a hair `CharacterColorBlock` or one of the game's hair colours; null: `CharacterPresetBlock.Base`'s.
- `InCreator { get; init; } -> bool` — True: the preset is also a tile in the first tab of the game's own creator and barber, after the game's, and picking...
- `Name { get; init; } -> string` — The preset's name on every picker (its `DisplayName`).
- `Parts { get; init; } -> IReadOnlyDictionary<BodyPart, ItemRef>` — The preset's own body parts, by part: `BodyPart.Head` and `BodyPart.Neck` to `BodyPart.Feet` (the parts a game...
- `Places { get; init; } -> IReadOnlyDictionary<BodyPlaceRef, string>` — Parts in mods' places, by place: the place (a `BodyPlaceBlock` of this mod by its name, or `mod-id:name`) and the...
- `Preview { get; init; } -> string?` — The preset's picture for pickers: a PNG in the mod's folder (at most 1024x1024; a missing or broken one is left out...
- `Skin { get; init; } -> LookRef?` — The skin colour: a skin `CharacterColorBlock` or one of the game's; null: `CharacterPresetBlock.Base`'s.
- `Unlock { get; init; } -> LookUnlock?` — Who may pick it in Kiln's pickers and as a tile (`CharacterPresetBlock.InCreator`; null: anyone).
- `Voice { get; init; } -> string?` — The voice: one of the game's ("Voice 04", its number or id); null: `CharacterPresetBlock.Base`'s.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## CosmeticBlock — A piece for a vanity slot, or a glider that is only looked at: it shows over what the player wears there, with no stats of its own and none taken away.
- `Description { get; init; } -> string?` — The piece's description in its tooltip.
- `Dyes { get; init; } -> bool` — Takes the game's dyes.
- `ItemClass { get; init; } -> ItemClass?` `1.0.0` — The class the piece is for: Warrior, Mage or Ranger.
- `Look { get; init; } -> PartRef<WornLook>` — What it looks like on the body.
- `Loot { get; init; } -> LootBlock?` — Where else it can be found.
- `Name { get; init; } -> string` — The piece's name, as players read it in its tooltip.
- `Recipe { get; init; } -> RecipeBlock?` — How it is crafted.
- `Slot { get; init; } -> CosmeticSlot` — The slot it goes in.
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes: `Tweak = { { GameFields.Items.MaxStackSize, 5 } }`.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## CosmeticSlot — Which slot it goes in.
enum: Head, UpperBody, Arms, LowerBody, Feet, Glider `1.0.0`, Cloak `1.0.0`

## DropPlace — A place in the game's drop tables: where an item goes into a table the game already has.
- `Chance { get; init; } -> double` — 0..1.
- `CountMax { get; init; } -> int` — The most it drops at a time.
- `CountMin { get; init; } -> int` — The fewest it drops at a time.
- `DropsLike { get; init; } -> ItemRef?` — Every table that drops this item, next to it.
- `Table { get; init; } -> string?` — A table's GUID or a glob over GUIDs.
- `Weight { get; init; } -> double` — Weight where the table picks one of several.

## EquipBonus — A stat a piece of gear adds while it is worn or held: one of the item configs the game's equipment program turns into the wearer's attributes (all 117 of them...
- `EquipBonus(string Key, string Config, uint Row, string Format, bool Whole)`
- `static readonly ArrowFireTime -> EquipBonus` `0.2.56` — Bow shot time after the draw (negative: faster), a share: 0.05 is 5%.
- `Attribute { get; init; } -> Guid` `0.2.56` — The mod attribute this bonus grants (`EquipBonus.Of`); `Guid.Empty` for a bonus of the game's equipment program...
- `Attributes { get; init; } -> IReadOnlyList<AttributeId>` `0.2.56` — The game's attributes the value goes to (`GameAttributes`: `GameAttributes.CritChance_Adder_Melee`); three for the...
- `static readonly BackstabDamage -> EquipBonus` `0.2.56` — Backstab damage, a share: 0.05 is 5%.
- `static readonly Block -> EquipBonus` `0.2.56` — Block, points.
- `static readonly BluntDamage -> EquipBonus` `0.2.56` — Blunt damage, in melee, ranged and magic alike, a share: 0.05 is 5%.
- `static readonly BowDamage -> EquipBonus` `0.2.56` — Bow damage, a share: 0.05 is 5%.
- `Config { get; init; } -> string` — The id of the item config the value goes into, as `0x` and eight hex digits.
- `ConfigId { get; } -> uint` `0.2.56` — The config's id as a number; 0 for a bonus that is no item config.
- `static readonly Constitution -> EquipBonus` `0.2.56` — Constitution, points.
- `static readonly CritChance -> EquipBonus` — Critical hit chance, a share: 0.05 is 5%.
- `static readonly CritChanceMagic -> EquipBonus` `0.2.56` — Magical critical hit chance, a share: 0.05 is 5%.
- `static readonly CritChanceMelee -> EquipBonus` `0.2.56` — Melee critical hit chance, a share: 0.05 is 5%.
- `static readonly CritChanceRanged -> EquipBonus` `0.2.56` — Ranged critical hit chance, a share: 0.05 is 5%.
- `static readonly CritChanceVsSoaked -> EquipBonus` `0.2.56` — Critical hit chance against soaked enemies, a share: 0.05 is 5%.
- `static readonly CritDamage -> EquipBonus` — Critical hit damage, a share: 0.05 is 5%.
- `static readonly CritDamageVsSoaked -> EquipBonus` `0.2.56` — Critical hit damage against soaked enemies, a share: 0.05 is 5%.
- `static readonly CutDamage -> EquipBonus` `0.2.56` — Cutting damage, in melee, ranged and magic alike, a share: 0.05 is 5%.
- `static readonly DaggerDamage -> EquipBonus` `0.2.56` — Dagger damage, a share: 0.05 is 5%.
- `static readonly DamageVsAncients -> EquipBonus` `0.2.56` — Damage against the Ancients, a share: 0.05 is 5%.
- `static readonly DamageVsDrak -> EquipBonus` `0.2.56` — Damage against Drak, a share: 0.05 is 5%.
- `static readonly DamageVsFell -> EquipBonus` `0.2.56` — Damage against the Fell, a share: 0.05 is 5%.
- `static readonly DamageVsFlying -> EquipBonus` `0.2.56` — Damage against flying enemies, a share: 0.05 is 5%.
- `static readonly DamageVsMagical -> EquipBonus` `0.2.56` — Damage against magical enemies, a share: 0.05 is 5%.
- `static readonly DamageVsMelee -> EquipBonus` `0.2.56` — Damage against melee enemies, a share: 0.05 is 5%.
- `static readonly DamageVsRanged -> EquipBonus` `0.2.56` — Damage against ranged enemies, a share: 0.05 is 5%.
- `static readonly DamageVsScavenger -> EquipBonus` `0.2.56` — Damage against Scavengers, a share: 0.05 is 5%.
- `static readonly DamageVsVukah -> EquipBonus` `0.2.56` — Damage against Vukah, a share: 0.05 is 5%.
- `static readonly DamageVsWildlife -> EquipBonus` `0.2.56` — Damage against wildlife and wild beasts, a share: 0.05 is 5%.
- `static readonly Dexterity -> EquipBonus` `0.2.56` — Dexterity, points.
- `DisplayName { get; init; } -> string` `0.2.56` — What players call it: the label of its tooltip row where the game has one, else a plain description.
- `static readonly DrawTime -> EquipBonus` `0.2.56` — Bow draw time (negative: faster), a share: 0.05 is 5%.
- `static readonly Endurance -> EquipBonus` `0.2.56` — Endurance, points.
- `static Find(string key) -> EquipBonus?` `0.2.56` — The bonus JSON names `key` (`"crit-chance-melee"`), or null.
- `static readonly FireDamage -> EquipBonus` `0.2.56` — Fire damage, in melee, ranged and magic alike, a share: 0.05 is 5%.
- `Format { get; init; } -> string` — How the tooltip row shows it: `"Normal"` (a number), `"Percentage"` (a share times 100), `"Duration"` (seconds) or...
- `static readonly FrostResist -> EquipBonus` — Frost resistance, points.
- `static readonly GreatswordDamage -> EquipBonus` `0.2.56` — Greatsword damage, a share: 0.05 is 5%.
- `static readonly Healing -> EquipBonus` `0.2.56` — Healing done, a share: 0.05 is 5%.
- `static readonly Health -> EquipBonus` — Health, points.
- `static readonly HealthRegen -> EquipBonus` — Health regeneration, points.
- `static readonly HealthRegenDelay -> EquipBonus` `0.2.56` — Health regeneration delay (negative: sooner), milliseconds.
- `static readonly IceDamage -> EquipBonus` `0.2.56` — Ice damage, in melee, ranged and magic alike, a share: 0.05 is 5%.
- `static readonly Intelligence -> EquipBonus` `0.2.56` — Intelligence, points.
- `Key { get; init; } -> string` — The name JSON gives this bonus (`"health"`, `"melee-damage"`).
- `static readonly LightningDamage -> EquipBonus` `0.2.56` — Lightning (shock) damage, in melee, ranged and magic alike, a share: 0.05 is 5%.
- `static readonly MagicalArmor -> EquipBonus` `0.2.56` — Magical armour points, points.
- `static readonly MagicalArmorMod -> EquipBonus` `0.2.56` — Magical armour, as a share of the armour the wearer has, a share: 0.05 is 5%.
- `static readonly MagicalBlowthrough -> EquipBonus` `0.2.56` — The share of a magical hit that goes through armour, a share: 0.05 is 5%.
- `static readonly MagicBluntDamage -> EquipBonus` `0.2.56` — Blunt damage dealt with magic, a share: 0.05 is 5%.
- `static readonly MagicCutDamage -> EquipBonus` `0.2.56` — Cutting damage dealt with magic, a share: 0.05 is 5%.
- `static readonly MagicDamage -> EquipBonus` — Magic damage, a share: 0.05 is 5%.
- `static readonly MagicFireDamage -> EquipBonus` `0.2.56` — Fire damage dealt with magic, a share: 0.05 is 5%.
- `static readonly MagicIceDamage -> EquipBonus` `0.2.56` — Ice damage dealt with magic, a share: 0.05 is 5%.
- `static readonly MagicLightningDamage -> EquipBonus` `0.2.56` — Lightning (shock) damage dealt with magic, a share: 0.05 is 5%.
- `static readonly MagicPierceDamage -> EquipBonus` `0.2.56` — Piercing damage dealt with magic, a share: 0.05 is 5%.
- `static readonly MagicShroudDamage -> EquipBonus` `0.2.56` — Shroud damage dealt with magic, a share: 0.05 is 5%.
- `static readonly Mana -> EquipBonus` — Mana, points.
- `static readonly ManaRegen -> EquipBonus` — Mana regeneration, points.
- `static readonly ManaRegenDelay -> EquipBonus` `0.2.56` — Mana regeneration delay (negative: sooner), milliseconds.
- `static readonly MaxOxygen -> EquipBonus` `0.2.56` — Maximum oxygen, seconds.
- `static readonly MeleeBluntDamage -> EquipBonus` `0.2.56` — Blunt damage dealt in melee, a share: 0.05 is 5%.
- `static readonly MeleeCutDamage -> EquipBonus` `0.2.56` — Cutting damage dealt in melee, a share: 0.05 is 5%.
- `static readonly MeleeDamage -> EquipBonus` — Melee damage, a share: 0.05 is 5%.
- `static readonly MeleeFireDamage -> EquipBonus` `0.2.56` — Fire damage dealt in melee, a share: 0.05 is 5%.
- `static readonly MeleeIceDamage -> EquipBonus` `0.2.56` — Ice damage dealt in melee, a share: 0.05 is 5%.
- `static readonly MeleeLightningDamage -> EquipBonus` `0.2.56` — Lightning (shock) damage dealt in melee, a share: 0.05 is 5%.
- `static readonly MeleePierceDamage -> EquipBonus` `0.2.56` — Piercing damage dealt in melee, a share: 0.05 is 5%.
- `static readonly MeleeShroudDamage -> EquipBonus` `0.2.56` — Shroud damage dealt in melee, a share: 0.05 is 5%.
- `static readonly MercilessDamage -> EquipBonus` `0.2.56` — Merciless attack damage, a share: 0.05 is 5%.
- `static readonly MetalMining -> EquipBonus` `0.2.56` — Metal mining strength, a share: 0.05 is 5%.
- `static Of(ModAttribute attribute, ModAttributeSlot slot = ModAttributeSlot.Value) -> EquipBonus` `0.2.56` — A mod's own attribute as a gear bonus (`Attributes.Define`): data on the item, as the game's own bonuses are.
- `static readonly OneHandedDamage -> EquipBonus` `0.2.56` — One-handed melee damage, a share: 0.05 is 5%.
- `static readonly ParryBase -> EquipBonus` `0.2.56` — Parry power, the base the parry multiplier scales, a number (the game's weapons: 0.12 to 1.2).
- `static readonly PhysicalArmor -> EquipBonus` `0.2.56` — Physical armour points, points.
- `static readonly PhysicalArmorMod -> EquipBonus` `0.2.56` — Physical armour, as a share of the armour the wearer has, a share: 0.05 is 5%.
- `static readonly PhysicalBlowthrough -> EquipBonus` `0.2.56` — The share of a physical hit that goes through armour, a share: 0.05 is 5%.
- `static readonly PierceDamage -> EquipBonus` `0.2.56` — Piercing damage, in melee, ranged and magic alike, a share: 0.05 is 5%.
- `static readonly RangedBluntDamage -> EquipBonus` `0.2.56` — Blunt damage dealt at range, a share: 0.05 is 5%.
- `static readonly RangedCutDamage -> EquipBonus` `0.2.56` — Cutting damage dealt at range, a share: 0.05 is 5%.
- `static readonly RangedDamage -> EquipBonus` — Ranged damage, a share: 0.05 is 5%.
- `static readonly RangedFireDamage -> EquipBonus` `0.2.56` — Fire damage dealt at range, a share: 0.05 is 5%.
- `static readonly RangedIceDamage -> EquipBonus` `0.2.56` — Ice damage dealt at range, a share: 0.05 is 5%.
- `static readonly RangedLightningDamage -> EquipBonus` `0.2.56` — Lightning (shock) damage dealt at range, a share: 0.05 is 5%.
- `static readonly RangedPierceDamage -> EquipBonus` `0.2.56` — Piercing damage dealt at range, a share: 0.05 is 5%.
- `static readonly RangedShroudDamage -> EquipBonus` `0.2.56` — Shroud damage dealt at range, a share: 0.05 is 5%.
- `static readonly ResistBlunt -> EquipBonus` `0.2.56` — Blunt resistance, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly ResistCut -> EquipBonus` `0.2.56` — Cutting resistance, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly ResistFire -> EquipBonus` `0.2.56` — Fire resistance, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly ResistIce -> EquipBonus` `0.2.56` — Ice resistance, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly ResistLightning -> EquipBonus` `0.2.56` — Lightning (shock) resistance, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly ResistMagical -> EquipBonus` `0.2.56` — Resistance to all magical damage, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly ResistPhysical -> EquipBonus` `0.2.56` — Resistance to all physical damage, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly ResistPierce -> EquipBonus` `0.2.56` — Piercing resistance, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly ResistPoison -> EquipBonus` `0.2.56` — Poison resistance, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly ResistShroud -> EquipBonus` `0.2.56` — Shroud resistance, a share: 0.05 is 5% (a resistance: the game subtracts it from the damage taken).
- `static readonly RestedMinDuration -> EquipBonus` `0.2.56` — The shortest Rested time, seconds.
- `static readonly ReviveHealing -> EquipBonus` `0.2.56` — Health a revived player gets back, a share: 0.05 is 5%.
- `static readonly ReviveTime -> EquipBonus` `0.2.56` — Time to revive another player (negative: faster), seconds.
- `Row { get; init; } -> uint` — The id of the tooltip row that shows the bonus; 0: the game has no row for it, and the tooltip shows nothing.
- `Scale { get; init; } -> double` `0.2.56` — The item holds the value times this: 1 for all but `EquipBonus.SprintSpeed`, whose config holds metres per second...
- `static readonly ShroudDamage -> EquipBonus` `0.2.56` — Shroud damage, in melee, ranged and magic alike, a share: 0.05 is 5%.
- `static readonly ShroudTime -> EquipBonus` `0.2.56` — Time in the Shroud, seconds.
- `Signed { get; init; } -> bool` `0.2.56` — The tooltip row shows a sign (`+5%`), as the game's gear shows it.
- `static readonly SkillshotDamage -> EquipBonus` `0.2.56` — Skillshot (weak spot) damage, a share: 0.05 is 5%.
- `static readonly SneakDamage -> EquipBonus` `0.2.56` — Sneak attack damage, a share: 0.05 is 5%.
- `static readonly SneakSpeed -> EquipBonus` `0.2.56` — Sneaking speed, a share: 0.05 is 5%.
- `static readonly Spirit -> EquipBonus` `0.2.56` — Spirit, points.
- `static readonly SprintSpeed -> EquipBonus` — Sprint speed, a share of the player's base of 8 metres per second: 0.05 is 5% (the item holds metres per second, so...
- `static readonly StaffDamage -> EquipBonus` `0.2.56` — Staff damage, a share: 0.05 is 5%.
- `static readonly StaggerMagic -> EquipBonus` `0.2.56` — Stamina (stun) damage of magic hits, a share: 0.05 is 5%.
- `static readonly StaggerMelee -> EquipBonus` `0.2.56` — Stamina (stun) damage of melee hits, a share: 0.05 is 5%.
- `static readonly StaggerRanged -> EquipBonus` `0.2.56` — Stamina (stun) damage of ranged hits, a share: 0.05 is 5%.
- `static readonly Stamina -> EquipBonus` — Stamina, points.
- `static readonly StaminaRegen -> EquipBonus` — Stamina regeneration, points.
- `static readonly StaminaRegenDelay -> EquipBonus` `0.2.56` — Stamina regeneration delay (negative: sooner), milliseconds.
- `static readonly StaminaUseClimb -> EquipBonus` `0.2.56` — Stamina use while climbing (negative: less), a share: 0.05 is 5%.
- `static readonly StaminaUseGlide -> EquipBonus` `0.2.56` — Stamina use while gliding (negative: less), a share: 0.05 is 5%.
- `static readonly StaminaUseSprint -> EquipBonus` `0.2.56` — Stamina use while sprinting (negative: less), a share: 0.05 is 5%.
- `static readonly StaminaUseSwimSprint -> EquipBonus` `0.2.56` — Stamina use while sprint-swimming (negative: less), a share: 0.05 is 5%.
- `static readonly StoneMining -> EquipBonus` `0.2.56` — Stone mining strength, a share: 0.05 is 5%.
- `static readonly Strength -> EquipBonus` `0.2.56` — Strength, points.
- `static readonly SwimSprintSpeed -> EquipBonus` `0.2.56` — Swimming and diving sprint speed, a share: 0.05 is 5%.
- `static readonly ThrowingDamage -> EquipBonus` `0.2.56` — Throwing damage, a share: 0.05 is 5%.
- `static readonly TwoHandedDamage -> EquipBonus` `0.2.56` — Two-handed melee damage, a share: 0.05 is 5%.
- `static readonly UnarmedDamage -> EquipBonus` `0.2.56` — Unarmed melee damage, a share: 0.05 is 5%.
- `static Values { get; } -> IReadOnlyList<EquipBonus>` `0.2.56` — Every bonus the game's equipment program reads: what a picker offers, in the table's order.
- `static readonly WandDamage -> EquipBonus` `0.2.56` — Wand damage, a share: 0.05 is 5%.
- `static readonly WetTimeReduction -> EquipBonus` `0.2.56` — How much sooner the wearer dries, seconds.
- `Whole { get; init; } -> bool` — True: whole points (or seconds, milliseconds), so the value must be a whole number.
- `static readonly WoodChopping -> EquipBonus` `0.2.56` — Wood chopping strength, a share: 0.05 is 5%.

## EquipBonusRegistry `1.0.0` — Gear bonuses on an entry of the items registry: `stage.Items["game:weapon_t5_2h_greataxe_02"].Bonus(EquipBonus.CritChanceMelee, 0.08)`.
- `static AddBonus(this Registry.ItemEntry item, EquipBonus bonus, double amount) -> void` — Adds `amount` to the item's bonus: a relative edit (a data pack's `{"add": amount}`), so the adds of two mods stack.
- `static Bonus(this Registry.ItemEntry item, EquipBonus bonus) -> double?` — The bonus the item carries, in the bonus's units, or null when it has none.
- `static Bonus(this Registry.ItemEntry item, EquipBonus bonus, double value) -> void` — Sets the bonus on the item: the config `EquipBonus.Config` to `value` times `EquipBonus.Scale`, added where the item...
- `static KeyOf(EquipBonus bonus) -> uint` — The `items.configs` key the bonus is in: the game's config id (`EquipBonus.ConfigId`), or for a mod's own attribute...

## FishingBlock — How a fishing rod fights a fish.
- `Endurance { get; init; } -> double?` — How long it holds out: the tooltip's Endurance (30 and 45).
- `Strength { get; init; } -> double?` — How hard it pulls: the tooltip's Strength (the game's simple rod: 1, the improved one: 2).

## Fit — A fit: the flags the game raises for what a character wears and is.
enum: None, Female, Hat, Hood, Jaw01, Jaw02, Jaw03, Jaw04, Jaw05, Jaw06, Jaw07, Jaw08, Jaw09, Jaw10, Jaw11, Jaw12, Jaw13, Jaw14, Jaw15, Jaw16, NoArmor, Shield, Tight, ArmsTight01, LegsBeltTight, LegsFeetTight, LegsFeetTight01

## HairBlock — A hair style: a `WornLook` on the head.
- `Colors { get; init; } -> IReadOnlyList<LookRef>` `1.0.0` — The colours pickers offer with it: hair `CharacterColorBlock`s (beards: hair or beard ones) or the game's hair...
- `Description { get; init; } -> string?` — What the item says about the style, as players read it.
- `Look { get; init; } -> PartRef<WornLook>` — The look worn on the head: a `WornLook` written in place, by handle or by block name.
- `Name { get; init; } -> string` — The hair style's name, as players read it on its item.
- `Preview { get; init; } -> string?` `1.0.0` — Its picture for Kiln's pickers: a PNG in the mod's folder (at most 1024x1024; a missing or broken one is left out...
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes.
- `Unlock { get; init; } -> LookUnlock?` `1.0.0` — Who may pick it at the barber (Kiln clients list it there) and in Kiln's pickers; null: anyone.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## Harvest — Shorthands for `ToolBlock.Harvests`.
- `static readonly Ground -> ToolClass` — A rake: it flattens the ground.
- `static readonly Stone -> ToolClass` — A pickaxe: stone, metal, and digging.
- `static readonly Wood -> ToolClass` — An axe.

## HitsRef — Effects on a hit: `[burst]`, an `OnHitBlock` inline or from `Blocks.Define`, or a block's name.
- `HitsRef()` — An empty list.
- `Add(EffectRef effect) -> void` — The list form: `OnHit = [burst, other]`.
- `Count { get; } -> int` — The number of effects in the list form.
- `GetEnumerator() -> IEnumerator<EffectRef>` — The effects of the list form, in order.
- `static implicit operator HitsRef(BlockHandle<OnHitBlock> handle) -> HitsRef` — The on-hit block that `Blocks.Define` returned.
- `static implicit operator HitsRef(OnHitBlock block) -> HitsRef` — An on-hit block written in place.
- `static implicit operator HitsRef(string name) -> HitsRef` — An on-hit block by name.
- `Part { get; } -> PartRef<OnHitBlock>?` — The on-hit block this names, when it is not a plain list.
