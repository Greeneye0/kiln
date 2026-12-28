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
- `Description { get; init; } -> string?` — What the item says about the beard, as players read it.
- `Look { get; init; } -> PartRef<WornLook>` — The look worn on the jaw: a `WornLook` written in place, by handle or by block name.
- `Name { get; init; } -> string` — The beard's name, as players read it on its item.
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## BlockIdentity `0.2.14` — A fixed identity for an item or recipe block, in place of the one Kiln derives from the mod and the block's name: `Identity = BlockIdentity.Legacy(new Guid("..."))`.
- `Guid { get; } -> Guid` — The GUID the block is defined under.
- `Id { get; } -> uint` — The game's id of it: FNV-1a over the GUID's 16 bytes, as for every item and recipe.
- `static Legacy(Guid guid) -> BlockIdentity` — The GUID another loader gave the item or recipe.
- `static Legacy(uint id) -> BlockIdentity` — Only the game id another loader gave it, when its GUID is not known: the block gets a GUID whose FNV-1a is `id` (the...

## BodyPart — A body part or a worn piece a look hides while it is worn.
enum: Head, Hair, EyeBrow, Beard, Neck, Collar, Chest, Waist, Crotch, UpperArms, LowerArms, Hands, UpperLegs, LowerLegs, Feet, ArmorHead, ArmorUpperBody, ArmorArms, ArmorLowerBody, ArmorFeet, RingLeft, RingRight, Shield, MainHand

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
- `Description { get; init; } -> string?` — What the item says about the style, as players read it.
- `Look { get; init; } -> PartRef<WornLook>` — The look worn on the head: a `WornLook` written in place, by handle or by block name.
- `Name { get; init; } -> string` — The hair style's name, as players read it on its item.
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes.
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

## LootBlock — Where it can be found, besides being made.
- `Like { get; init; } -> ItemRef?` — It is rolled in chests and world pickups where this item is, with its chances.
- `Rolled { get; init; } -> bool` — Gear only: a roll gives it a level and rarity of its own, rather than the one fixed level and rarity.
- `StackMax { get; init; } -> int?` — The most in the stack a roll gives.
- `StackMin { get; init; } -> int?` — The fewest in the stack a roll gives.
- `Tables { get; init; } -> IReadOnlyList<DropPlace>?` — The game's own drop tables it goes into: what enemies and fixed chests hold.
