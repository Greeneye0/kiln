# Registry (Kiln.Registry): part 1 of 3

## Registry.AbilityEntry `1.0.0` — An entry of the abilities registry.
- `Buffs { get; } -> Registry.RegistryEntryList<Registry.RegistryAbilityBuff>` — The ability's buff applications (a food's, a potion's, an ability's buff on its user) in the game's order: index i...
- `Costs { get; } -> Registry.RegistryEntryList<Registry.RegistryAbilityCost>` — The ability's payments of its cost in the game's order: index i in a field path (costs[1].time) is the i-th payment...
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): a name made from the ability's id...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `AbilityEntry.DisplayName` comes from.
- `Effects { get; } -> Registry.RegistryEntryList<Registry.RegistryAbilityEffect>` — The ability's visual effects (only clients show them) in the game's order: index i in a field path (effects[1].time)...
- `Hits { get; } -> Registry.RegistryEntryList<Registry.RegistryAbilityHit>` — The ability's hits and area effects in the game's order: index i in a field path (hits[1].time) is the i-th hit, and...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Impulses { get; } -> Registry.RegistryEntryList<Registry.RegistryAbilityImpulse>` — The ability's impulses (pushes that move the character itself: a lunge, a jump attack's leap, the glider's updraft)...
- `Length { get; set; } -> TimeSpan` — How long the ability plays, in seconds from its start: when it ends, the character can act again (as far as the...
- `Noises { get; } -> Registry.RegistryEntryList<Registry.RegistryAbilityNoise>` — The ability's noises creatures can hear in the game's order: index i in a field path (noises[1].time) is the i-th...
- `Registry { get; } -> string` — The registry's name.
- `Releases { get; } -> Registry.RegistryEntryList<Registry.RegistryAbilityRelease>` — The ability's releases (what it spawns: a projectile, a thrown item, a summon) in the game's order: index i in a...
- `Shakes { get; } -> Registry.RegistryEntryList<Registry.RegistryAbilityShake>` — The ability's camera shakes in the game's order: index i in a field path (shakes[1].time) is the i-th camera shake...
- `Sounds { get; } -> Registry.RegistryEntryList<Registry.RegistryAbilitySound>` — The ability's sounds in the game's order: index i in a field path (sounds[1].time) is the i-th sound, and sounds[0]...
- `Timing { get; } -> Registry.AbilityTiming` — When the ability does things, in seconds from its start.

## Registry.AbilityTiming `1.0.0` — When the ability does things, in seconds from its start.
- `Buff { get; set; } -> TimeSpan` — When the ability applies its first buff.
- `Cost { get; set; } -> TimeSpan` — When the ability pays its cost (mana, stamina, a charge of the item).
- `Effect { get; set; } -> TimeSpan` — When the ability's first visual effect plays (a cast's flash at the hand).
- `Hit { get; set; } -> TimeSpan` — When the ability's first hit or area effect starts (a weapon swing's hit, a slam's area).
- `Noise { get; set; } -> TimeSpan` — When the ability first makes a noise creatures can hear (a cast's or a swing's noise that draws enemies).
- `Release { get; set; } -> TimeSpan` — When the ability releases what it spawns: a spell's projectile, a thrown item, a summon.
- `Shake { get; set; } -> TimeSpan` — When the ability first shakes the camera.
- `Sound { get; set; } -> TimeSpan` — When the ability's first sound plays (a cast's whoosh, a swing's sound).

## Registry.ArsenalEntry `1.0.0` — An entry of the arsenals registry.
- `Attacks { get; } -> Registry.RegistryEntryList<Registry.RegistryArsenalAttack>` — The arsenal's attacks in the game's order.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the name of the creature the arsenal...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `ArsenalEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Registry { get; } -> string` — The registry's name.

## Registry.BalanceDurability `1.0.0` — An item's maximum durability: (start + growth * (level - 1)) * rarityDurability[rarity].
- `Growth { get; set; } -> double` — The maximum durability each item level above 1 adds, before the rarity factor.
- `Start { get; set; } -> double` — The maximum durability of a level 1 item, before the rarity factor.

## Registry.BalanceEntry `1.0.0` — An entry of the balance registry.
- `AltarsPerFlameLevel { get; } -> Registry.RegistryFixedList<int>` — Flame altars allowed at each flame level, one value per level from 0 to flameLevelMax.
- `BuildzoneSizesPerAltarLevel { get; } -> Registry.RegistryEntryList<Registry.BalanceZoneSize>` — The size of an altar's build zone at each altar level, in metres.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the registry's name as words...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `BalanceEntry.DisplayName` comes from.
- `Durability { get; } -> Registry.BalanceDurability` — An item's maximum durability: (start + growth * (level - 1)) * rarityDurability[rarity].
- `Fishing { get; } -> Registry.BalanceFishing` — The fishing fight per fishing difficulty: one set for each, very easy to very hard.
- `FlameLevelMax { get; } -> int` — The highest flame level.
- `FogResistance { get; } -> Registry.BalanceFogResistance` — A player's shroud time (also named shroudTime, the word the items registry uses: armor.shroud, damage.shroud).
- `Gear { get; } -> Registry.BalanceGear` — The constants of the power and armour formulas (items.power, items.armor).
- `GemSalvage { get; set; } -> double` — What recycling a gem at the Gem Forge gives back, as a share of what its upgrades cost (0.5: half, the game's own).
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `LevelCap { get; set; } -> int` — The highest player level.
- `PlayerLevelMax { get; set; } -> int` — The level the game's balance formulas count to, by a name that says so: xpCurve.levelMax is not the experience...
- `RarityDurability { get; } -> Registry.BalanceRarityDurability` — The durability factor of each rarity.
- `Registry { get; } -> string` — The registry's name.
- `Salvage { get; } -> Registry.BalanceSalvage` — What the game's salvage (an item's Trash) gives back for each unlocked upgrade, as a multiple of the upgrade's cost...
- `ShroudTime { get; } -> Registry.BalanceFogResistance` — The Shroud timer by the word the items registry uses (armor.shroud, damage.shroud): shroudTime.base and...
- `SkillPoints { get; } -> Registry.BalanceSkillPoints` — Startup skill-point rewards for roots and wells.
- `SkillPointsPerLevel { get; set; } -> int` — Skill points a level gives.
- `SocketChance { get; } -> Registry.BalanceSocketChance` — The chance a new weapon of each rarity gets a gem socket (0 to 1).
- `UnlockCost { get; } -> Registry.BalanceUnlockCost` — What unlocking a perk costs.
- `WaterSourcesPerFlameLevel { get; } -> Registry.RegistryFixedList<int>` — Water sources allowed at each flame level, one value per level from 0 to flameLevelMax.
- `XpCurve { get; } -> Registry.BalanceXpCurve` — The experience a level from 6 needs: base = min(start, end) + |end - start| * level / levelMax; need = round(base *...
- `XpPerLevel { get; } -> Registry.RegistryFixedList<int>` — The experience levels 1 to 5 need (later levels follow xpCurve).

## Registry.BalanceFishing `1.0.0` — The fishing fight per fishing difficulty: one set for each, very easy to very hard.
- `Easy { get; } -> Registry.BalanceFishingEasy` — The fishing fight at the difficulty easy.
- `Hard { get; } -> Registry.BalanceFishingHard` — The fishing fight at the difficulty hard.
- `Normal { get; } -> Registry.BalanceFishingNormal` — The fishing fight at the difficulty normal.
- `VeryEasy { get; } -> Registry.BalanceFishingVeryEasy` — The fishing fight at the difficulty very easy.
- `VeryHard { get; } -> Registry.BalanceFishingVeryHard` — The fishing fight at the difficulty very hard.

## Registry.BalanceFishingEasy `1.0.0` — The fishing fight at the difficulty easy.
- `AdvancedMinigame { get; set; } -> bool` — Whether a bite can start the harder fight (the game's own: off at very easy, on at the others).
- `FewerRounds { get; set; } -> int` — How many rounds fewer a fight has (the game's own: 6 at easy, 0 at the others).
- `QuickTimeEvents { get; set; } -> double` — A factor on the fight's quick-time prompts: higher is easier (the game's own: 1.5 at very easy, 1.25, 1.25, 1, 0.8...
- `RodEndurance { get; set; } -> double` — A factor on the rod's endurance in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 1, 0.8 at...
- `RodStrength { get; set; } -> double` — A factor on the rod's strength in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 0.9, 0.9...

## Registry.BalanceFishingHard `1.0.0` — The fishing fight at the difficulty hard.
- `AdvancedMinigame { get; set; } -> bool` — Whether a bite can start the harder fight (the game's own: off at very easy, on at the others).
- `FewerRounds { get; set; } -> int` — How many rounds fewer a fight has (the game's own: 6 at easy, 0 at the others).
- `QuickTimeEvents { get; set; } -> double` — A factor on the fight's quick-time prompts: higher is easier (the game's own: 1.5 at very easy, 1.25, 1.25, 1, 0.8...
- `RodEndurance { get; set; } -> double` — A factor on the rod's endurance in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 1, 0.8 at...
- `RodStrength { get; set; } -> double` — A factor on the rod's strength in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 0.9, 0.9...

## Registry.BalanceFishingNormal `1.0.0` — The fishing fight at the difficulty normal.
- `AdvancedMinigame { get; set; } -> bool` — Whether a bite can start the harder fight (the game's own: off at very easy, on at the others).
- `FewerRounds { get; set; } -> int` — How many rounds fewer a fight has (the game's own: 6 at easy, 0 at the others).
- `QuickTimeEvents { get; set; } -> double` — A factor on the fight's quick-time prompts: higher is easier (the game's own: 1.5 at very easy, 1.25, 1.25, 1, 0.8...
- `RodEndurance { get; set; } -> double` — A factor on the rod's endurance in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 1, 0.8 at...
- `RodStrength { get; set; } -> double` — A factor on the rod's strength in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 0.9, 0.9...

## Registry.BalanceFishingVeryEasy `1.0.0` — The fishing fight at the difficulty very easy.
- `AdvancedMinigame { get; set; } -> bool` — Whether a bite can start the harder fight (the game's own: off at very easy, on at the others).
- `FewerRounds { get; set; } -> int` — How many rounds fewer a fight has (the game's own: 6 at easy, 0 at the others).
- `QuickTimeEvents { get; set; } -> double` — A factor on the fight's quick-time prompts: higher is easier (the game's own: 1.5 at very easy, 1.25, 1.25, 1, 0.8...
- `RodEndurance { get; set; } -> double` — A factor on the rod's endurance in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 1, 0.8 at...
- `RodStrength { get; set; } -> double` — A factor on the rod's strength in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 0.9, 0.9...

## Registry.BalanceFishingVeryHard `1.0.0` — The fishing fight at the difficulty very hard.
- `AdvancedMinigame { get; set; } -> bool` — Whether a bite can start the harder fight (the game's own: off at very easy, on at the others).
- `FewerRounds { get; set; } -> int` — How many rounds fewer a fight has (the game's own: 6 at easy, 0 at the others).
- `QuickTimeEvents { get; set; } -> double` — A factor on the fight's quick-time prompts: higher is easier (the game's own: 1.5 at very easy, 1.25, 1.25, 1, 0.8...
- `RodEndurance { get; set; } -> double` — A factor on the rod's endurance in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 1, 0.8 at...
- `RodStrength { get; set; } -> double` — A factor on the rod's strength in the fight: higher is easier (the game's own: 1.5 at very easy, 1.25, 1, 0.9, 0.9...

## Registry.BalanceFogResistance `1.0.0` — A player's shroud time (also named shroudTime, the word the items registry uses: armor.shroud, damage.shroud).
- `Base { get; set; } -> int` — A player's shroud time before any flame level.
- `PerFlameLevel { get; set; } -> int` — The shroud time each flame level adds.

## Registry.BalanceGear `1.0.0` — The constants of the power and armour formulas (items.power, items.armor).
- `ArmorGradient { get; } -> double` — The armour each level adds in the armour formula, before the item's share.
- `ArmorOffset { get; } -> double` — The armour formula's offset: armour = round((armorGradient * level + armorOffset) * share).
- `Creep { get; } -> double` — The share of seed the base power grows by with each level.
- `Seed { get; } -> double` — The base of the damage power formula: base power = int(seed * creep * level + seed).

## Registry.BalanceRarityDurability `1.0.0` — The durability factor of each rarity.
- `Common { get; set; } -> double` — The durability factor of common items.
- `Epic { get; set; } -> double` — The durability factor of epic items.
- `Legendary { get; set; } -> double` — The durability factor of legendary items.
- `Rare { get; set; } -> double` — The durability factor of rare items.
- `Uncommon { get; set; } -> double` — The durability factor of uncommon items.

## Registry.BalanceSalvage `1.0.0` — What the game's salvage (an item's Trash) gives back for each unlocked upgrade, as a multiple of the upgrade's cost: start at level 0, end at level 100, in proportion...
- `End { get; set; } -> int` — The multiple of an unlocked upgrade's cost the salvage gives back at level 100.
- `Start { get; set; } -> int` — The multiple of an unlocked upgrade's cost the salvage gives back at level 0.

## Registry.BalanceSkillPoints `1.0.0` — Startup skill-point rewards for roots and wells.
- `ElixirWell { get; set; } -> int` — Skill points from every Elixir Well.
- `ShroudRoot { get; set; } -> int` — Skill points from every Shroud Root.

## Registry.BalanceSocketChance `1.0.0` — The chance a new weapon of each rarity gets a gem socket (0 to 1).
- `Common { get; set; } -> double` — The chance a new common weapon gets a gem socket.
- `Epic { get; set; } -> double` — The chance a new epic weapon gets a gem socket.
- `Legendary { get; set; } -> double` — The chance a new legendary weapon gets a gem socket.
- `Rare { get; set; } -> double` — The chance a new rare weapon gets a gem socket.
- `Uncommon { get; set; } -> double` — The chance a new uncommon weapon gets a gem socket.

## Registry.BalanceUnlockCost `1.0.0` — What unlocking a perk costs.
- `Advanced { get; set; } -> double` — The numerator of an advanced perk's cost.
- `AdvancedFrom { get; set; } -> int` — The perk level (0 to 5) from which the advanced cost applies.
- `Armor { get; set; } -> double` — The cost factor of armour perks.
- `Creep { get; set; } -> double` — How much the cost grows with each unlock step, as a factor of the base.
- `Item { get; } -> Registry.RegistryId?` — The item an upgrade costs and a salvage gives back (the runes).
- `Rings { get; set; } -> double` — The cost factor of ring perks.
- `Seed { get; set; } -> int` — The base cost of a perk unlock, before the creep and the kind's factor.
- `Weapons { get; set; } -> double` — The cost factor of weapon and shield perks.

## Registry.BalanceXpCurve `1.0.0` — The experience a level from 6 needs: base = min(start, end) + |end - start| * level / levelMax; need = round(base * seed * 1.5 + fromKnowledge).
- `End { get; set; } -> int` — The other end of the curve's base range.
- `FromKnowledge { get; set; } -> int` — Experience added to every level's need after the factor.
- `LevelMax { get; set; } -> int` — The level at which the base has moved the whole way from one end of the range to the other (also named playerLevelMax).
- `Seed { get; set; } -> int` — The factor the base is multiplied by (with 1.5) to give the experience a level needs.
- `Start { get; set; } -> int` — One end of the curve's base range (base = min(start, end) + |end - start| * level / levelMax).

## Registry.BalanceZoneSize `1.0.0` — The size of an altar's build zone at each altar level, in metres.
- `Index { get; } -> int` — The element's index in its list.
- `X { get; set; } -> double` — The build zone's size along x, in metres.
- `Y { get; set; } -> double` — The build zone's size along y (height), in metres.
- `Z { get; set; } -> double` — The build zone's size along z, in metres.

## Registry.BuffEntry `1.0.0` — An entry of the buffs registry.
- `Configs { get; } -> Registry.RegistryRawMap` — Raw: every config the buff's record carries, by the game's config id (an edit names one: configs.0x and its 8 hex...
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the game's text of the buff's name...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `BuffEntry.DisplayName` comes from.
- `Duration { get; set; } -> TimeSpan` — How long the buff lasts when it is applied without a time of its own (an item, an ability or a program that gives...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Kind { get; } -> Registry.BuffKind` — Where the buff sits on a character: a food slot, the buffs, the debuffs, the rested slot or the terrain debuff slot.
- `Magnitude { get; set; } -> double` — How strong the buff is: its one amount, whatever it changes (a slow's share of movement speed, below 0; a burn's...
- `Registry { get; } -> string` — The registry's name.
- `Saved { get; } -> bool` — The buff stays on a character through a save and a load.
- `Stacking { get; set; } -> Registry.BuffStacking` — What applying the buff again does while it runs: keep (the running one stays and the new one is refused), refresh...
- `Tick { get; } -> Registry.BuffTick` — How often a buff that acts again and again (a burn, a shock, a poison that spawns its damage) acts while it runs.

## Registry.BuffKind `1.0.0` — Where the buff sits on a character: a food slot, the buffs, the debuffs, the rested slot or the terrain debuff slot.
enum: Food, Buff, Debuff, Rested, Terrain

## Registry.BuffStacking `1.0.0` — What applying the buff again does while it runs: keep (the running one stays and the new one is refused), refresh (the running one starts its time again), replace...
enum: Keep, Refresh, Replace, ReplaceAtEnd

## Registry.BuffTick `1.0.0` — How often a buff that acts again and again (a burn, a shock, a poison that spawns its damage) acts while it runs.
- `Interval { get; set; } -> TimeSpan` — The time from one of the buff's ticks to the next, in seconds (0: every game step).

## Registry.BuildingMaterialEntry `1.0.0` — An entry of the materials registry.
- `BlocksPerLoot { get; set; } -> int` — How many blocks a player digs for one loot item.
- `Breaks { get; set; } -> Registry.RegistryMaterialClass` — The material's class for a tool's class modifiers (an axe against wood, a pickaxe against stone and metal); none...
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the material's name as...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `BuildingMaterialEntry.DisplayName` comes from.
- `Hardness { get; set; } -> Registry.RegistryHardness` — How hard the material is to dig: a tool's damage per hardness decides how fast it goes; unbreakable cannot be dug by...
- `Health { get; set; } -> int` — The material's health points: what a dig has to deal to remove one block (cost = health / the tool's damage for its...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Loot { get; } -> Registry.RegistryId?` — The item digging gives back (the block's main raw material, not the block itself); absent for the few old building...
- `Registry { get; } -> string` — The registry's name.

## Registry.CreatureDamage `1.0.0` — How hard the creature hits.
- `Multiplier { get; set; } -> double` — The factor on all the damage the creature deals (1 = as made).
- `PerPlayer { get; set; } -> double` — The damage added per player nearby beyond the first, as a share (0.05 = 5 %).

## Registry.CreatureEntry `1.0.0` — An entry of the creatures registry.
- `Arsenal { get; } -> Registry.RegistryId?` — The enemy's arsenal: the attacks it chooses from (arsenals registry).
- `Damage { get; } -> Registry.CreatureDamage` — How hard the creature hits.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the name of the creature's template...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `CreatureEntry.DisplayName` comes from.
- `Faction { get; set; } -> Registry.CreatureFaction` — The side the creature fights for (playerAlly: on the players' side).
- `FavoriteBait { get; set; } -> Registry.RegistryId?` — The bait a tameable wild animal eats (the template its bait item places, game:foodbait_t2_dog for a dog); none for...
- `Health { get; } -> Registry.CreatureHealth` — How the creature's health grows.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Kind { get; } -> Registry.RegistryCreatureKind` — What the creature is, by the behaviour it has: an enemy, a wild animal, a farm animal or pet, a villager.
- `Level { get; set; } -> int` — The level a creature spawns at when its spawner sets none (most spawners set their own).
- `LevelMax { get; set; } -> int` — The highest level the creature can have; a level above it is cut to it.
- `Loot { get; } -> Registry.CreatureLoot` — The random loot a killed creature leaves.
- `Registry { get; } -> string` — The registry's name.
- `Resist { get; } -> Registry.CreatureResistances` — How much of each kind of damage the creature takes: 1 = normal, 0 = immune, 2 = double.
- `Scale { get; set; } -> double` — The creature's size (1 = as made).
- `Sight { get; } -> Registry.CreatureSight` — What an enemy sees.
- `Speed { get; } -> Registry.CreatureSpeeds` — How fast the creature moves, in metres per second.
- `Tameable { get; set; } -> bool` — Whether the game lets the creature be tamed its own way: a wild animal whose template allows taming (a dog, a cat, a...
- `TamingSteps { get; set; } -> int` — How many of the game's taming steps (a petting while the animal eats its favourite bait) tame a tameable wild animal...
- `Template { get; } -> Registry.RegistryViewEntry` — This entry's template in the registry views (`RegistryViews.EntryOf`): every component of it, read-only, through its...
- `VisibilityRange { get; set; } -> double` — How far horizontally (X and Z, in metres) the server sends creatures of this entry to players.
- `Xp { get; set; } -> double` — The factor on the experience a kill gives (1 = as the game gives).

## Registry.CreatureFaction `1.0.0` — The side the creature fights for (playerAlly: on the players' side).
enum: Environment, HitAll, Fogger, Vukah, Scavenger, Wildlife, WildBeast, Player, AutomatedPlayer, HitOthers, Skeleton, PlayerAlly, FarmAnimal, Cyclops, Drak, Ancients

## Registry.CreatureHealth `1.0.0` — How the creature's health grows.
- `LevelFactor { get; set; } -> double` — The factor of the health a level adds (the game's level scaling).
- `PerPlayer { get; set; } -> double` — The health added per player nearby beyond the first, as a share (0.48 = 48 %).

## Registry.CreatureLoot `1.0.0` — The random loot a killed creature leaves.
- `Disabled { get; set; } -> bool` — The creature leaves no random loot.
- `Slots { get; } -> Registry.CreatureLootSlots` — How many random loot rolls a kill gives: a number from min to max.
- `SlotsCap { get; } -> int` — The slot count of the creature's own inventory, when its template has one, which is nearly never: the container a...

## Registry.CreatureLootSlots `1.0.0` — How many random loot rolls a kill gives: a number from min to max.
- `Max { get; set; } -> int` — The most random loot rolls.
- `Min { get; set; } -> int` — The fewest random loot rolls.

## Registry.CreatureResistances `1.0.0` — How much of each kind of damage the creature takes: 1 = normal, 0 = immune, 2 = double.
- `Blunt { get; set; } -> double` — The share of blunt damage the creature takes.
- `Cut { get; set; } -> double` — The share of cutting damage the creature takes.
- `Explosion { get; set; } -> double` — The share of explosion damage the creature takes.
- `Fire { get; set; } -> double` — The share of fire damage the creature takes.
- `Ice { get; set; } -> double` — The share of ice damage the creature takes.
- `Lightning { get; set; } -> double` — The share of lightning damage the creature takes.
- `Metal { get; set; } -> double` — The share of metal damage (tools) the creature takes.
- `Physical { get; set; } -> double` — The share of physical damage as a whole the creature takes.
- `Pierce { get; set; } -> double` — The share of piercing damage the creature takes.
- `Poison { get; set; } -> double` — The share of poison damage the creature takes.
- `Shroud { get; set; } -> double` — The share of shroud damage the creature takes.
- `SkillShot { get; set; } -> double` — The share of skill-shot hits (weak spots) the creature takes.
- `Stone { get; set; } -> double` — The share of stone damage (tools) the creature takes.
- `Wood { get; set; } -> double` — The share of wood damage (tools) the creature takes.

## Registry.CreatureSight `1.0.0` — What an enemy sees.
- `ConeAngle { get; set; } -> double` — Half the angle of the enemy's view cone, in degrees, to either side of where it looks (the game's own enemies go up...
- `EngageRange { get; set; } -> double` — Within this distance, in metres, the enemy engages a target it sees at once.
- `EngageRangeMoving { get; set; } -> double` — Within this distance, in metres, the enemy engages a moving target it sees at once (0: its combat distances and half...
- `KnownTargetFactor { get; set; } -> double` — How far the enemy keeps seeing a target it already knows, as a factor of its range.
- `NightFactor { get; set; } -> double` — How far the enemy sees at night, as a factor of its range.
- `Range { get; set; } -> double` — How far the enemy sees a target by day, in metres (night shortens it by the game's night factor).
- `WaterFactor { get; set; } -> double` — How far the enemy sees a target in water, as a factor of its range.

## Registry.CreatureSpeeds `1.0.0` — How fast the creature moves, in metres per second.
- `Combat { get; set; } -> double` — Its speed when moving in combat.
- `Flee { get; set; } -> double` — Its speed when fleeing.
- `Patrol { get; set; } -> double` — Its speed when patrolling.
- `Run { get; set; } -> double` — Its speed when running.
- `Sneak { get; set; } -> double` — Its speed when sneaking.
- `Sprint { get; set; } -> double` — Its speed when sprinting.
- `Walk { get; set; } -> double` — Its speed when walking.

## Registry.DeclaredChange `1.0.0` — A live change of declared registries (`Registries.ChangeDeclared`): its handle (0 when nothing of it was taken), how many edits were taken, and why the others were...
- `Accepted { get; } -> int` — The edits taken.
- `Handle { get; } -> ulong` — What `Registries.RevertDeclared` takes back; 0 when nothing of it was taken.
- `Refused { get; } -> IReadOnlyList<string>` — Why each refused edit was refused, in Kiln words.

## Registry.DeclaredNumberField `1.0.0` — Exact input for a named integer edit.
- `DeclaredNumberField()`
- `DeclaredNumberField(string Registry, string Entry, string Field, string Version, int Minimum, int Maximum, int Default, bool AllowRelativeChanges, RegistryApplies Applies)`
- `AllowRelativeChanges { get; init; } -> bool` — Whether the schema permits relative number operations.
- `Applies { get; init; } -> RegistryApplies` — Point at which the registry applies this field's edits.
- `Default { get; init; } -> int` — Default value declared by the schema, independent of the current edit.
- `Entry { get; init; } -> string` — Qualified name of the entry to edit.
- `Field { get; init; } -> string` — Name of the integer field within the entry.
- `Maximum { get; init; } -> int` — Declared inclusive upper bound.
- `Minimum { get; init; } -> int` — Declared inclusive lower bound.
- `Registry { get; init; } -> string` — Qualified name of the registry that declares the field.
- `Version { get; init; } -> string` — Minimum compatible schema version.

## Registry.DeclaredRegistryValues `1.0.0` — A copied snapshot of a declared registry's resolved values: its entries by Kiln id, each field by its Kiln path (`"speed"`, `"cost.fuel"`, a list whole).
- `Contains(string id) -> bool` — Whether the registry has the entry.
- `Entry(string id) -> Json.Nodes.JsonObject?` — One entry's fields as a copied JSON object; null when there is no such entry.
- `Generation { get; } -> ulong` — Grows whenever the resolved values change.
- `Get<T>(string id, string field, T fallback = default(T)) -> T` — A field's value converted to `T` (`Int32`, `Int64`, `Double`, `Single`, `Boolean`, `String`, `String`[]...
- `Ids { get; } -> IReadOnlyList<string>` — The entries' Kiln ids, in the registry's order.
- `Registry { get; } -> string` — The registry's name (`"busy-hands:workshops"`).
- `Staged { get; } -> bool` — False before the stage ran: the values are the declaration's and its binder's, no mod's edits yet.
- `Value(string id, string field) -> Json.Nodes.JsonNode?` — A field's value as JSON (a number, true/false, a name, an id, a list); null when the entry has none.

## Registry.DifficultyBossDamageFactor `1.0.0` — The setting for bosses' damage (bossDamageFactor).
- `Max { get; set; } -> double` — The highest value of the setting for bosses' damage.
- `Min { get; set; } -> double` — The lowest value of the setting for bosses' damage.

## Registry.DifficultyBossHealthFactor `1.0.0` — The setting for bosses' health (bossHealthFactor).
- `Max { get; set; } -> double` — The highest value of the setting for bosses' health.
- `Min { get; set; } -> double` — The lowest value of the setting for bosses' health.

## Registry.DifficultyDayTimeDuration `1.0.0` — The setting for how long a day lasts (dayTimeDuration).
- `Max { get; set; } -> TimeSpan` — The highest value of the setting for how long a day lasts.
- `Min { get; set; } -> TimeSpan` — The lowest value of the setting for how long a day lasts.

## Registry.DifficultyEnemyDamageFactor `1.0.0` — The setting for enemies' damage (enemyDamageFactor).
- `Max { get; set; } -> double` — The highest value of the setting for enemies' damage.
- `Min { get; set; } -> double` — The lowest value of the setting for enemies' damage.

## Registry.DifficultyEnemyHealthFactor `1.0.0` — The setting for enemies' health (enemyHealthFactor).
- `Max { get; set; } -> double` — The highest value of the setting for enemies' health.
- `Min { get; set; } -> double` — The lowest value of the setting for enemies' health.

## Registry.DifficultyEnemyPerceptionRangeFactor `1.0.0` — The setting for how far enemies see and hear (enemyPerceptionRangeFactor).
- `Max { get; set; } -> double` — The highest value of the setting for how far enemies see and hear.
- `Min { get; set; } -> double` — The lowest value of the setting for how far enemies see and hear.

## Registry.DifficultyEnemyStaminaFactor `1.0.0` — The setting for enemies' stamina (enemyStaminaFactor).
- `Max { get; set; } -> double` — The highest value of the setting for enemies' stamina.
- `Min { get; set; } -> double` — The lowest value of the setting for enemies' stamina.

## Registry.DifficultyEntry `1.0.0` — An entry of the difficulty registry.
- `BossDamageFactor { get; } -> Registry.DifficultyBossDamageFactor` — The setting for bosses' damage (bossDamageFactor).
- `BossHealthFactor { get; } -> Registry.DifficultyBossHealthFactor` — The setting for bosses' health (bossHealthFactor).
- `DayTimeDuration { get; } -> Registry.DifficultyDayTimeDuration` — The setting for how long a day lasts (dayTimeDuration).
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the registry's name as words...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `DifficultyEntry.DisplayName` comes from.
- `EnemyDamageFactor { get; } -> Registry.DifficultyEnemyDamageFactor` — The setting for enemies' damage (enemyDamageFactor).
- `EnemyHealthFactor { get; } -> Registry.DifficultyEnemyHealthFactor` — The setting for enemies' health (enemyHealthFactor).
- `EnemyPerceptionRangeFactor { get; } -> Registry.DifficultyEnemyPerceptionRangeFactor` — The setting for how far enemies see and hear (enemyPerceptionRangeFactor).
- `EnemyStaminaFactor { get; } -> Registry.DifficultyEnemyStaminaFactor` — The setting for enemies' stamina (enemyStaminaFactor).
- `ExperienceCombatFactor { get; } -> Registry.DifficultyExperienceCombatFactor` — The setting for experience from combat (experienceCombatFactor).
- `ExperienceExplorationQuestsFactor { get; } -> Registry.DifficultyExperienceExplorationQuestsFactor` — The setting for experience from exploring and quests (experienceExplorationQuestsFactor).
- `ExperienceMiningFactor { get; } -> Registry.DifficultyExperienceMiningFactor` — The setting for experience from mining (experienceMiningFactor).
- `FactoryProductionSpeedFactor { get; } -> Registry.DifficultyFactoryProductionSpeedFactor` — The setting for how fast workshops make things (factoryProductionSpeedFactor).
- `FlameLevelFogRemoval { get; } -> Registry.DifficultyFlameLevelFogRemoval` — The setting for the Flame level from which the Shroud lifts where players build (flameLevelFogRemoval).
- `FoodBuffDurationFactor { get; } -> Registry.DifficultyFoodBuffDurationFactor` — The setting for how long food buffs last (foodBuffDurationFactor).
- `FromHungerToStarving { get; } -> Registry.DifficultyFromHungerToStarving` — The setting for the time from hungry to starving (fromHungerToStarving).
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `MiningDamageFactor { get; } -> Registry.DifficultyMiningDamageFactor` — The setting for mining damage (miningDamageFactor).
- `NightTimeDuration { get; } -> Registry.DifficultyNightTimeDuration` — The setting for how long a night lasts (nightTimeDuration).
- `PerkCostFactor { get; } -> Registry.DifficultyPerkCostFactor` — The setting for what upgrading a weapon costs (perkCostFactor).
- `PerkUpgradeRecyclingFactor { get; } -> Registry.DifficultyPerkUpgradeRecyclingFactor` — The setting for what salvaging an upgraded perk gives back (perkUpgradeRecyclingFactor).
- `PlantGrowthSpeedFactor { get; } -> Registry.DifficultyPlantGrowthSpeedFactor` — The setting for how fast plants grow (plantGrowthSpeedFactor).
- `PlayerBodyHeatFactor { get; } -> Registry.DifficultyPlayerBodyHeatFactor` — The setting for players' body heat (playerBodyHeatFactor).
- `PlayerDivingTimeFactor { get; } -> Registry.DifficultyPlayerDivingTimeFactor` — The setting for players' diving time (playerDivingTimeFactor).
- `PlayerHealthFactor { get; } -> Registry.DifficultyPlayerHealthFactor` — The setting for players' health (playerHealthFactor).
- `PlayerManaFactor { get; } -> Registry.DifficultyPlayerManaFactor` — The setting for players' mana (playerManaFactor).
- `PlayerStaminaFactor { get; } -> Registry.DifficultyPlayerStaminaFactor` — The setting for players' stamina (playerStaminaFactor).
- `Registry { get; } -> string` — The registry's name.
- `ResourceDropStackAmountFactor { get; } -> Registry.DifficultyResourceDropStackAmountFactor` — The setting for how much resources drop (resourceDropStackAmountFactor).
- `ShroudTimeFactor { get; } -> Registry.DifficultyShroudTimeFactor` — The setting for players' time in the Shroud (shroudTimeFactor).
- `ThreatBonus { get; } -> Registry.DifficultyThreatBonus` — The setting for how often enemies attack (threatBonus).

## Registry.DifficultyExperienceCombatFactor `1.0.0` — The setting for experience from combat (experienceCombatFactor).
- `Max { get; set; } -> double` — The highest value of the setting for experience from combat.
- `Min { get; set; } -> double` — The lowest value of the setting for experience from combat.

## Registry.DifficultyExperienceExplorationQuestsFactor `1.0.0` — The setting for experience from exploring and quests (experienceExplorationQuestsFactor).
- `Max { get; set; } -> double` — The highest value of the setting for experience from exploring and quests.
- `Min { get; set; } -> double` — The lowest value of the setting for experience from exploring and quests.

## Registry.DifficultyExperienceMiningFactor `1.0.0` — The setting for experience from mining (experienceMiningFactor).
- `Max { get; set; } -> double` — The highest value of the setting for experience from mining.
- `Min { get; set; } -> double` — The lowest value of the setting for experience from mining.

## Registry.DifficultyFactoryProductionSpeedFactor `1.0.0` — The setting for how fast workshops make things (factoryProductionSpeedFactor).
- `Max { get; set; } -> double` — The highest value of the setting for how fast workshops make things.
- `Min { get; set; } -> double` — The lowest value of the setting for how fast workshops make things.

## Registry.DifficultyFlameLevelFogRemoval `1.0.0` — The setting for the Flame level from which the Shroud lifts where players build (flameLevelFogRemoval).
- `Max { get; set; } -> int` — The highest value of the setting for the Flame level from which the Shroud lifts where players build.
- `Min { get; set; } -> int` — The lowest value of the setting for the Flame level from which the Shroud lifts where players build.

## Registry.DifficultyFoodBuffDurationFactor `1.0.0` — The setting for how long food buffs last (foodBuffDurationFactor).
- `Max { get; set; } -> double` — The highest value of the setting for how long food buffs last.
- `Min { get; set; } -> double` — The lowest value of the setting for how long food buffs last.

## Registry.DifficultyFromHungerToStarving `1.0.0` — The setting for the time from hungry to starving (fromHungerToStarving).
- `Max { get; set; } -> TimeSpan` — The highest value of the setting for the time from hungry to starving.
- `Min { get; set; } -> TimeSpan` — The lowest value of the setting for the time from hungry to starving.

## Registry.DifficultyMiningDamageFactor `1.0.0` — The setting for mining damage (miningDamageFactor).
- `Max { get; set; } -> double` — The highest value of the setting for mining damage.
- `Min { get; set; } -> double` — The lowest value of the setting for mining damage.

## Registry.DifficultyNightTimeDuration `1.0.0` — The setting for how long a night lasts (nightTimeDuration).
- `Max { get; set; } -> TimeSpan` — The highest value of the setting for how long a night lasts.
- `Min { get; set; } -> TimeSpan` — The lowest value of the setting for how long a night lasts.

## Registry.DifficultyPerkCostFactor `1.0.0` — The setting for what upgrading a weapon costs (perkCostFactor).
- `Max { get; set; } -> double` — The highest value of the setting for what upgrading a weapon costs.
- `Min { get; set; } -> double` — The lowest value of the setting for what upgrading a weapon costs.

## Registry.DifficultyPerkUpgradeRecyclingFactor `1.0.0` — The setting for what salvaging an upgraded perk gives back (perkUpgradeRecyclingFactor).
- `Max { get; set; } -> double` — The highest value of the setting for what salvaging an upgraded perk gives back.
- `Min { get; set; } -> double` — The lowest value of the setting for what salvaging an upgraded perk gives back.

## Registry.DifficultyPlantGrowthSpeedFactor `1.0.0` — The setting for how fast plants grow (plantGrowthSpeedFactor).
- `Max { get; set; } -> double` — The highest value of the setting for how fast plants grow.
- `Min { get; set; } -> double` — The lowest value of the setting for how fast plants grow.

## Registry.DifficultyPlayerBodyHeatFactor `1.0.0` — The setting for players' body heat (playerBodyHeatFactor).
- `Max { get; set; } -> double` — The highest value of the setting for players' body heat.
- `Min { get; set; } -> double` — The lowest value of the setting for players' body heat.

## Registry.DifficultyPlayerDivingTimeFactor `1.0.0` — The setting for players' diving time (playerDivingTimeFactor).
- `Max { get; set; } -> double` — The highest value of the setting for players' diving time.
- `Min { get; set; } -> double` — The lowest value of the setting for players' diving time.

## Registry.DifficultyPlayerHealthFactor `1.0.0` — The setting for players' health (playerHealthFactor).
- `Max { get; set; } -> double` — The highest value of the setting for players' health.
- `Min { get; set; } -> double` — The lowest value of the setting for players' health.

## Registry.DifficultyPlayerManaFactor `1.0.0` — The setting for players' mana (playerManaFactor).
- `Max { get; set; } -> double` — The highest value of the setting for players' mana.
- `Min { get; set; } -> double` — The lowest value of the setting for players' mana.

## Registry.DifficultyPlayerStaminaFactor `1.0.0` — The setting for players' stamina (playerStaminaFactor).
- `Max { get; set; } -> double` — The highest value of the setting for players' stamina.
- `Min { get; set; } -> double` — The lowest value of the setting for players' stamina.

## Registry.DifficultyPresetAggroPoolAmount `1.0.0` — The amount of enemies that may aggro together.
enum: Few, Normal, Many, Extreme

## Registry.DifficultyPresetCurseModifier `1.0.0` — The curse difficulty.
enum: Easy, Normal, Hard

## Registry.DifficultyPresetEntry `1.0.0` — An entry of the difficultyPresets registry.
- `AggroPoolAmount { get; set; } -> Registry.DifficultyPresetAggroPoolAmount` — The amount of enemies that may aggro together.
- `BossDamageFactor { get; set; } -> double` — The preset value for bosses' damage (bossDamageFactor).
- `BossHealthFactor { get; set; } -> double` — The preset value for bosses' health (bossHealthFactor).
- `CurseModifier { get; set; } -> Registry.DifficultyPresetCurseModifier` — The curse difficulty.
- `DayTimeDuration { get; set; } -> TimeSpan` — The preset value for how long a day lasts (dayTimeDuration).
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32.2): default, Relaxed, Hard and...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `DifficultyPresetEntry.DisplayName` comes from.
- `EnableDurability { get; set; } -> bool` — Whether equipment loses durability.
- `EnableGliderTurbulences { get; set; } -> bool` — Whether gliders experience turbulence.
- `EnableStarvingDebuff { get; set; } -> bool` — Whether hungry players can acquire the starving debuff.
- `EnemyDamageFactor { get; set; } -> double` — The preset value for enemies' damage (enemyDamageFactor).
- `EnemyHealthFactor { get; set; } -> double` — The preset value for enemies' health (enemyHealthFactor).
- `EnemyPerceptionRangeFactor { get; set; } -> double` — The preset value for how far enemies see and hear (enemyPerceptionRangeFactor).
- `EnemyStaminaFactor { get; set; } -> double` — The preset value for enemies' stamina (enemyStaminaFactor).
- `ExperienceCombatFactor { get; set; } -> double` — The preset value for experience from combat (experienceCombatFactor).
- `ExperienceExplorationQuestsFactor { get; set; } -> double` — The preset value for experience from exploring and quests (experienceExplorationQuestsFactor).
- `ExperienceMiningFactor { get; set; } -> double` — The preset value for experience from mining (experienceMiningFactor).
- `FactoryProductionSpeedFactor { get; set; } -> double` — The preset value for how fast workshops make things (factoryProductionSpeedFactor).
- `FishingDifficulty { get; set; } -> Registry.DifficultyPresetFishingDifficulty` — The fishing difficulty, on game builds before 1313305 only.
- `FlameLevelFogRemoval { get; set; } -> int` — The preset value for the Flame level from which the Shroud lifts where players build (flameLevelFogRemoval).
- `FoodBuffDurationFactor { get; set; } -> double` — The preset value for how long food buffs last (foodBuffDurationFactor).
- `FromHungerToStarving { get; set; } -> TimeSpan` — The preset value for the time from hungry to starving (fromHungerToStarving).
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `MiningDamageFactor { get; set; } -> double` — The preset value for mining damage (miningDamageFactor).
- `NightTimeDuration { get; set; } -> TimeSpan` — The preset value for how long a night lasts (nightTimeDuration).
- `PacifyAllEnemies { get; set; } -> bool` — Whether enemies are pacified.
- `PerkCostFactor { get; set; } -> double` — The preset value for what upgrading a weapon costs (perkCostFactor).
- `PerkUpgradeRecyclingFactor { get; set; } -> double` — The preset value for what salvaging an upgraded perk gives back (perkUpgradeRecyclingFactor).
- `PlantGrowthSpeedFactor { get; set; } -> double` — The preset value for how fast plants grow (plantGrowthSpeedFactor).
- `PlayerBodyHeatFactor { get; set; } -> double` — The preset value for players' body heat (playerBodyHeatFactor).
- `PlayerDivingTimeFactor { get; set; } -> double` — The preset value for players' diving time (playerDivingTimeFactor).
- `PlayerHealthFactor { get; set; } -> double` — The preset value for players' health (playerHealthFactor).
- `PlayerManaFactor { get; set; } -> double` — The preset value for players' mana (playerManaFactor).
- `PlayerStaminaFactor { get; set; } -> double` — The preset value for players' stamina (playerStaminaFactor).
- `PresetId { get; } -> Registry.DifficultyPresetIdentity` — The preset identity: default, relaxed, hard or survival on this build; custom is a settings mode, not a fifth preset...
- `RandomSpawnerAmount { get; set; } -> Registry.DifficultyPresetRandomSpawnerAmount` — The amount of randomly spawned enemies.
- `Registry { get; } -> string` — The registry's name.
- `ResourceDropStackAmountFactor { get; set; } -> double` — The preset value for how much resources drop (resourceDropStackAmountFactor).
- `ShroudTimeFactor { get; set; } -> double` — The preset value for players' time in the Shroud (shroudTimeFactor).
- `TamingStartleRepercussion { get; set; } -> Registry.DifficultyPresetTamingStartleRepercussion` — What startling an animal does to taming progress.
- `ThreatBonus { get; set; } -> double` — The preset value for how often enemies attack (threatBonus).
- `TombstoneMode { get; set; } -> Registry.DifficultyPresetTombstoneMode` — What a player leaves in a tombstone on death.
- `WeatherFrequency { get; set; } -> Registry.DifficultyPresetWeatherFrequency` — How frequently weather occurs.

## Registry.DifficultyPresetFishingDifficulty `1.0.0` — The fishing difficulty, on game builds before 1313305 only.
enum: VeryEasy, Easy, Normal, Hard, VeryHard

## Registry.DifficultyPresetIdentity `1.0.0` — The preset identity: default, relaxed, hard or survival on this build; custom is a settings mode, not a fifth preset entry.
enum: Default, Relaxed, Hard, Survival, Custom

## Registry.DifficultyPresetRandomSpawnerAmount `1.0.0` — The amount of randomly spawned enemies.
enum: Few, Normal, Many, Extreme, Automatic

## Registry.DifficultyPresetTamingStartleRepercussion `1.0.0` — What startling an animal does to taming progress.
enum: KeepProgress, LoseSomeProgress, LoseAllProgress

## Registry.DifficultyPresetTombstoneMode `1.0.0` — What a player leaves in a tombstone on death.
enum: AddBackpackMaterials, Everything, NoTombstone

## Registry.DifficultyPresetWeatherFrequency `1.0.0` — How frequently weather occurs.
enum: Disabled, Rare, Normal, Often

## Registry.DifficultyResourceDropStackAmountFactor `1.0.0` — The setting for how much resources drop (resourceDropStackAmountFactor).
- `Max { get; set; } -> double` — The highest value of the setting for how much resources drop.
- `Min { get; set; } -> double` — The lowest value of the setting for how much resources drop.

## Registry.DifficultyShroudTimeFactor `1.0.0` — The setting for players' time in the Shroud (shroudTimeFactor).
- `Max { get; set; } -> double` — The highest value of the setting for players' time in the Shroud.
- `Min { get; set; } -> double` — The lowest value of the setting for players' time in the Shroud.

## Registry.DifficultyThreatBonus `1.0.0` — The setting for how often enemies attack (threatBonus).
- `Max { get; set; } -> double` — The highest value of the setting for how often enemies attack.
- `Min { get; set; } -> double` — The lowest value of the setting for how often enemies attack.

## Registry.DifficultyUiEntry `1.0.0` — An entry of the difficultyUi registry.
- `BodyHeat { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for body heat offers, in the menu's order (2 down to .5 on this build).
- `BossDamage { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for boss damage offers, in the menu's order (.2 to 5 on this build).
- `BossHealth { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for boss health offers, in the menu's order (.2 to 4 on this build).
- `CombatXp { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for experience from combat offers, in the menu's order (2 down to .25 on...
- `DayTime { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for the length of a day, in minutes offers, in the menu's order (2 to 60...
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32.2): the name "Difficulty Sliders" (the...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `DifficultyUiEntry.DisplayName` comes from.
- `DropAmount { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for how much a resource drops offers, in the menu's order (2 down to .25...
- `Durability { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for item durability offers, in the menu's order (2 down to .5 on this build).
- `EnemyAttackFrequency { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for how often enemies attack offers, in the menu's order (.25 to 4 on...
- `EnemyDamage { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for enemy damage offers, in the menu's order (.25 to 2.5 on this build).
- `EnemyHealth { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for enemy health offers, in the menu's order (.25 to 4 on this build).
- `EnemyPerceptionRange { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for how far enemies notice players offers, in the menu's order (.5 to 2...
- `EnemyStamina { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for enemy stamina offers, in the menu's order (.5 to 2 on this build).
- `FlameLevelFogRemoval { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for the Flame level that removes the Shroud's fog offers, in the menu's...
- `FoodDuration { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for how long food lasts offers, in the menu's order (2 down to .5 on this...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `MiningDamage { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for mining damage offers, in the menu's order (2 down to .5 on this build).
- `MiningXp { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for experience from mining offers, in the menu's order (2 down to 0 on...
- `NightTime { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for the length of a night, in minutes offers, in the menu's order (2 to...
- `PerkUpgradeRecyclingFactor { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for what salvaging an upgraded perk gives back offers, in the menu's...
- `PlantGrowTime { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for plant growth time offers, in the menu's order (2 down to .25 on this...
- `PlayerDivingTime { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for how long a player can stay under water offers, in the menu's order (2...
- `PlayerHealth { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for player health offers, in the menu's order (4 down to .25 on this build).
- `PlayerMana { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for player mana offers, in the menu's order (4 down to .25 on this build).
- `PlayerStamina { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for player stamina offers, in the menu's order (4 down to .25 on this build).
- `ProductionTime { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for workshop production time offers, in the menu's order (2 down to .25...
- `QuestXp { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for experience from exploration and quests offers, in the menu's order (2...
- `Registry { get; } -> string` — The registry's name.
- `ShroudTime { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for time a player can spend in the Shroud offers, in the menu's order (2...
- `StarvingTime { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for the time from hungry to starving, in minutes offers, in the menu's...
- `WeaponUpgradeCost { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for the cost of upgrading weapons offers, in the menu's order (.25 to 2...
- `WorldRefreshTime { get; } -> Registry.RegistryValueList<double>` — The steps the world settings menu's slider for how soon the world refreshes offers, in the menu's order (.5 to 5 on...

## Registry.DropEntry `1.0.0` — The table's stacks in walk order (root group first, then its groups), then the stacks mods append, in the order they were appended.
- `Chance { get; set; } -> double` — The chance the entry drops.
- `Count { get; } -> Registry.DropEntryCount` — How many of the item the entry gives: a number from min to max.
- `Index { get; } -> int` — The element's index in its list.
- `Item { get; set; } -> Registry.RegistryId` — The item.
- `Weight { get; set; } -> double` — The weight of the entry in a group that picks one.

## Registry.DropEntryCount `1.0.0` — How many of the item the entry gives: a number from min to max.
- `Max { get; set; } -> int` — The most the entry gives.
- `Min { get; set; } -> int` — The fewest the entry gives.

## Registry.DropTableEntry `1.0.0` — An entry of the drops registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the name of the template the table is...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `DropTableEntry.DisplayName` comes from.
- `Entries { get; } -> Registry.RegistryEntryList<Registry.DropEntry>` — The table's stacks in walk order (root group first, then its groups), then the stacks mods append, in the order they...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Registry { get; } -> string` — The registry's name.

## Registry.FishingBiteAttempts `1.0.0` — How many nibbles occur before the fish commits to biting.
- `Max { get; set; } -> int` — Maximum bite attempts before a hook.
- `Min { get; set; } -> int` — Minimum bite attempts before a hook.

## Registry.FishingEntry `1.0.0` — An entry of the fishing registry.
- `AdvancedMinigame { get; set; } -> bool` — Whether this catch template uses the advanced fishing minigame (read on every cast).
- `BiteAttempts { get; } -> Registry.FishingBiteAttempts` — How many nibbles occur before the fish commits to biting.
- `CanSpawnTrash { get; set; } -> bool` — Whether this spawn table can roll trash/treasure catches (restart; null on catch and spot templates).
- `CatchCountFactor { get; set; } -> double` — Multiplier on how many items the server hands out when a player catches this catch template (1 = game default, 3 =...
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): a readable display name derived from...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `FishingEntry.DisplayName` comes from.
- `Endurance { get; set; } -> double` — Fish endurance in the minigame for this catch template (read on every cast).
- `Fights { get; set; } -> int` — Number of fight rounds in the fishing minigame for this catch template (read on every cast).
- `Fish { get; } -> Registry.RegistryEntryList<Registry.FishingSpawnEntry>` — Fish entries rolled by a spawn table (restart; supports adding, removing and replacing entries).
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `IsFish { get; } -> bool` — True for fish catch templates, false for boot and treasure catch templates, and null on spots and spawn tables.
- `Kind { get; } -> Registry.FishingEntryKind` — What kind of fishing entry this is: a catch template (catch), a fishing spot template (spot), or a spawn table (table).
- `Outbreak { get; } -> Registry.FishingOutbreak` — Duration range of each fish struggle outbreak during the minigame, in seconds.
- `Power { get; set; } -> double` — Fish pulling power in the minigame for this catch template (read on every cast).
- `QteWindow { get; set; } -> TimeSpan` — Reaction window for the minigame quick-time prompt, in seconds (read on every cast).
- `Registry { get; } -> string` — The registry's name.
- `Shoes { get; } -> Registry.RegistryEntryList<Registry.FishingShoeEntry>` — Boot/shoe entries rolled by a spawn table (restart; supports adding, removing and replacing entries).
- `SpawnTable { get; set; } -> Registry.RegistryId?` — The fishing spawn table entry used by a fishing spot (read when the float lands; null on catch templates and spawn...
- `Speed { get; set; } -> double` — Fish movement speed in the minigame for this catch template (read on every cast).
- `SpotRadius { get; set; } -> double` — Horizontal radius of a fishing spot in metres (read when the float lands; null on catch templates and spawn tables).
- `TrashChance { get; set; } -> double` — Base percentage for rolling a trash/treasure catch on this spawn table (restart; null on catch and spot templates).
- `Wait { get; } -> Registry.FishingWait` — How long a catch waits before appearing and biting on each cast, in seconds.
