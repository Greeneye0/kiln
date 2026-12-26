# Registry (Kiln.Registry): part 2 of 3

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

## Registry.FishingEntryKind `1.0.0` — What kind of fishing entry this is: a catch template (catch), a fishing spot template (spot), or a spawn table (table).
enum: Catch, Spot, Table

## Registry.FishingOutbreak `1.0.0` — Duration range of each fish struggle outbreak during the minigame, in seconds.
- `Max { get; set; } -> TimeSpan` — Maximum struggle outbreak duration, in seconds.
- `Min { get; set; } -> TimeSpan` — Minimum struggle outbreak duration, in seconds.

## Registry.FishingShoeEntry `1.0.0` — Boot/shoe entries rolled by a spawn table (restart; supports adding, removing and replacing entries).
- `Chance { get; set; } -> double` — Base roll percentage for this shoe entry.
- `Index { get; } -> int` — The element's index in its list.
- `Item { get; set; } -> Registry.RegistryId` — The boot/shoe item rolled by this entry.
- `TimeOfDay { get; set; } -> Registry.FishingTimeOfDay` — Time of day when this entry can roll (allDay, day or night).

## Registry.FishingSpawnEntry `1.0.0` — Fish entries rolled by a spawn table (restart; supports adding, removing and replacing entries).
- `Index { get; } -> int` — The element's index in its list.
- `Item { get; set; } -> Registry.RegistryId` — The fish item rolled by this entry.
- `TimeOfDay { get; set; } -> Registry.FishingTimeOfDay` — Time of day when this entry can roll (allDay, day or night).
- `Weight { get; set; } -> double` — Relative roll weight for this fish entry.

## Registry.FishingTimeOfDay `1.0.0` — Time of day when this entry can roll (allDay, day or night).
enum: AllDay, Day, Night

## Registry.FishingWait `1.0.0` — How long a catch waits before appearing and biting on each cast, in seconds.
- `Max { get; set; } -> TimeSpan` — Maximum wait until the fish becomes visible on a cast, in seconds.
- `Min { get; set; } -> TimeSpan` — Minimum wait until the fish becomes visible on a cast, in seconds.

## Registry.FogBarrier `1.0.0` — The walls of fog at the Shroud's borders: how thick each kind looks (its extinction).
- `Dangerous { get; set; } -> double` — The extinction of the wall of dangerous Shroud fog (0.35 on this build).
- `Deadly { get; set; } -> double` — The extinction of the wall of deadly Shroud fog (0.5 on this build).

## Registry.FogCloud `1.0.0` — The fog material of clouds.
- `Density { get; set; } -> double` — How much of it there is: a scale of its density (1 on this build).
- `Extinction { get; set; } -> double` — How much light it takes away per metre: how thick it looks (0.5 on this build).

## Registry.FogDangerous `1.0.0` — The fog material of dangerous Shroud fog.
- `Density { get; set; } -> double` — How much of it there is: a scale of its density (1 on this build).
- `Extinction { get; set; } -> double` — How much light it takes away per metre: how thick it looks (0.35 on this build).

## Registry.FogDeadly `1.0.0` — The fog material of deadly Shroud fog.
- `Density { get; set; } -> double` — How much of it there is: a scale of its density (0.4 on this build).
- `Extinction { get; set; } -> double` — How much light it takes away per metre: how thick it looks (0.5 on this build).

## Registry.FogDecorative `1.0.0` — The fog material of decorative fog.
- `Density { get; set; } -> double` — How much of it there is: a scale of its density (0.3 on this build).
- `Extinction { get; set; } -> double` — How much light it takes away per metre: how thick it looks (0.1 on this build).

## Registry.FogEntry `1.0.0` — An entry of the fog registry.
- `Barrier { get; } -> Registry.FogBarrier` — The walls of fog at the Shroud's borders: how thick each kind looks (its extinction).
- `Cloud { get; } -> Registry.FogCloud` — The fog material of clouds.
- `Dangerous { get; } -> Registry.FogDangerous` — The fog material of dangerous Shroud fog.
- `Deadly { get; } -> Registry.FogDeadly` — The fog material of deadly Shroud fog.
- `Decorative { get; } -> Registry.FogDecorative` — The fog material of decorative fog.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32.2): the registry's name as words...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `FogEntry.DisplayName` comes from.
- `Height { get; } -> Registry.FogHeight` — Controls height fog.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Registry { get; } -> string` — The registry's name.
- `Trees { get; } -> Registry.FogTrees` — The fog material of the fog around trees.
- `Weather { get; } -> Registry.FogWeather` — How much the weather thickens the fog: the extinction each kind of weather adds.

## Registry.FogHeight `1.0.0` — Controls height fog.
- `Density { get; set; } -> double` — Density scale for live height fog (0.0012 on this build).
- `Extinction { get; set; } -> double` — Extinction for live height fog (0.15 on this build).

## Registry.FogTrees `1.0.0` — The fog material of the fog around trees.
- `Density { get; set; } -> double` — How much of it there is: a scale of its density (0.1 on this build).
- `Extinction { get; set; } -> double` — How much light it takes away per metre: how thick it looks (0.015 on this build).

## Registry.FogWeather `1.0.0` — How much the weather thickens the fog: the extinction each kind of weather adds.
- `Blizzard { get; set; } -> double` — The fog's extinction in a blizzard (0.0018 on this build).
- `Rain { get; set; } -> double` — The fog's extinction in rain (0.00095 on this build).
- `Snow { get; set; } -> double` — The fog's extinction in snow (0.0018 on this build).

## Registry.GameFunctionConflictInfo `0.2.64` — Plain-English description of an active override conflict in the `gameFunctions` registry.
- `GameFunctionConflictInfo(string FunctionId, string DisplayName, string Winner, IReadOnlyList<string> Losers, string Summary)`
- `DisplayName { get; init; } -> string` — Human-readable function name, never null or empty.
- `FunctionId { get; init; } -> string` — Canonical Kiln function identifier.
- `Losers { get; init; } -> IReadOnlyList<string>` — Owners of earlier overrides superseded by `Winner`.
- `Summary { get; init; } -> string` — Plain-English summary naming the function, winner, and overridden owners.
- `Winner { get; init; } -> string` — Owner of the effective (latest) override.

## Registry.GameFunctionStatus `0.2.64` — Read-only status of a built-in or community game function visible to mods.
- `GameFunctionStatus(string Id, string DisplayName, string Stability, string Side, string State, string Capability, int SubscriberCount, int OverrideCount, int ConflictCount, bool Available)`
- `Available { get; init; } -> bool` — True when the function is resolved or hooked on this build.
- `Capability { get; init; } -> string` — Capability row gating this function, or empty if ungated.
- `ConflictCount { get; init; } -> int` — Recorded override conflict count.
- `DisplayName { get; init; } -> string` — Human-readable function name, never null or empty.
- `Id { get; init; } -> string` — Canonical function ID.
- `OverrideCount { get; init; } -> int` — Active override subscribers.
- `Side { get; init; } -> string` — Process side (`"server"`, `"client"`, or `"both"`).
- `Stability { get; init; } -> string` — Informational stability tier.
- `State { get; init; } -> string` — Runtime state (`"unresolved"`, `"resolved"`, `"hooked"`, `"faulted"`, or `"unavailable"`).
- `SubscriberCount { get; init; } -> int` — Active hook registrations.

## Registry.GameFunctionsView `0.2.64` — Read-only view of Kiln's `gameFunctions` registry (`Registries.GameFunctions`).
- `All() -> IReadOnlyList<Registry.GameFunctionStatus>` — Returns status snapshots for every `service`, `advanced`, and published community function in the registry.
- `Available { get; } -> bool` — True when `kiln.gate.functions` is available on this build (or faked in tests), or when at least one community...
- `Conflicts() -> IReadOnlyList<Registry.GameFunctionConflictInfo>` — Returns active override conflicts in plain English, omitting internal-tier functions and native details.
- `Find(string id) -> Registry.GameFunctionStatus?` — Looks up a `service`, `advanced`, or published community game function by its canonical Kiln id.
- `const Service = "kiln.gate.functions" -> string` — Native service name (`kiln.gate.functions`).

## Registry.ImpactEntry `1.0.0` — An entry of the impacts registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the name of the impact's template, as...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `ImpactEntry.DisplayName` comes from.
- `Gravity { get; set; } -> double` — How strongly gravity pulls a projectile, as a factor of the world's gravity (0: it flies straight, 1: it falls like...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Kind { get; } -> Registry.ImpactKind` — What the impact is: a projectile, which flies from where it is launched (its speed is the launching item's...
- `Lifetime { get; set; } -> TimeSpan` — How long the impact exists, in seconds, unless it ends itself first (a projectile that hits something, an...
- `PushBack { get; set; } -> Registry.ImpactPushBack` — How hard the impact pushes back what it hits (pullSmall and pullNormal pull it in), for the impacts whose own data...
- `Radius { get; set; } -> double` — How big the impact is: the radius, in metres, of its sphere (the first sphere of its normal shape), the volume an...
- `Registry { get; } -> string` — The registry's name.
- `Template { get; } -> Registry.RegistryViewEntry` — This entry's template in the registry views (`RegistryViews.EntryOf`): every component of it, read-only, through its...

## Registry.ImpactKind `1.0.0` — What the impact is: a projectile, which flies from where it is launched (its speed is the launching item's, items.launch.speed), or an area, which acts where it is...
enum: Projectile, Area

## Registry.ImpactPushBack `1.0.0` — How hard the impact pushes back what it hits (pullSmall and pullNormal pull it in), for the impacts whose own data carries it (others read null and refuse an edit...
enum: None, VerySmall, Small, Normal, Big, VeryBig, PullSmall, PullNormal

## Registry.IntroEntry `1.0.0` — An entry of the intro registry.
- `AfterLogos { get; set; } -> TimeSpan` — The pause after the last logo before the main menu, in seconds (0.6 on this build).
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32.2): the registry's name as words...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `IntroEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `LogoFade { get; set; } -> TimeSpan` — How long each start-up logo takes to fade in and out, in seconds (1.6 on this build).
- `LogoHold { get; set; } -> TimeSpan` — How long each start-up logo stays on screen between its fades, in seconds (1.5 on this build).
- `MenuFade { get; set; } -> TimeSpan` — How long the main menu takes to fade in, in seconds (1.75 on this build).
- `Registry { get; } -> string` — The registry's name.

## Registry.IRegistryEntry `1.0.0` — An entry of a registry (ItemEntry, RecipeEntry, ...).
- `DisplayName { get; } -> string` — The name players see for the entry, never null or empty (since 0.2.0-dev.32): the first of the game's text, Kiln's...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `IRegistryEntry.DisplayName` comes from (`DisplayNameSource.Derived`: nothing names the thing; the name is...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id.
- `Registry { get; } -> string` — The registry's name (items, recipes, ...).

## Registry.ItemArmor `1.0.0` — The armour of each kind the tooltip shows at levels.min.
- `Blunt { get; set; } -> int` — The blunt armour the tooltip shows at levels.min.
- `Cut { get; set; } -> int` — The cut armour the tooltip shows at levels.min.
- `Fire { get; set; } -> int` — The fire armour the tooltip shows at levels.min.
- `Ice { get; set; } -> int` — The ice armour the tooltip shows at levels.min.
- `Lightning { get; set; } -> int` — The lightning armour the tooltip shows at levels.min.
- `Magical { get; set; } -> int` — The magical armour the tooltip shows at levels.min.
- `Physical { get; set; } -> int` — The physical armour the tooltip shows at levels.min.
- `Pierce { get; set; } -> int` — The pierce armour the tooltip shows at levels.min.
- `Shroud { get; set; } -> int` — The shroud armour the tooltip shows at levels.min.

## Registry.ItemBonus `1.0.0` — What an item adds to its user's numbers: a food or a potion with the buff it gives, a ring or a piece of armour while it is worn.
- `Attribute { get; set; } -> double` — What the item adds to the attribute the item names (an attribute flask's amount, some armour's share): the item's...
- `FellDamage { get; set; } -> double` — What the item adds to its user's damage against the Fell (the shroud's fogger enemies), as a share (0.1 is 10%): the...
- `Health { get; set; } -> double` — What the item adds to its user's maximum health, in points: a food's buff while it lasts, a ring or a piece of...
- `HealthRegen { get; set; } -> double` — What the item adds to its user's health regeneration, in points: a food's buff while it lasts, a ring or a piece of...
- `MagicDamage { get; set; } -> double` — What the item adds to its user's magic damage, as a share (0.05 is 5%): a food's buff while it lasts, a ring or a...
- `Mana { get; set; } -> double` — What the item adds to its user's maximum mana, in points: a food's buff while it lasts, a ring or a piece of armour...
- `ManaRegen { get; set; } -> double` — What the item adds to its user's mana regeneration, in points: a food's buff while it lasts, a ring or a piece of...
- `MeleeDamage { get; set; } -> double` — What the item adds to its user's melee damage, as a share (0.05 is 5%): a food's buff while it lasts, a ring or a...
- `Movement { get; set; } -> double` — What the item adds to its user's movement speed, as a share (below 0: a slow; the bad butter's -0.9, a gem's -0.3).
- `RangedDamage { get; set; } -> double` — What the item adds to its user's ranged damage, as a share (0.05 is 5%): a food's buff while it lasts, a ring or a...
- `ShroudTime { get; set; } -> int` — The Time in the Shroud the item gives or takes from its wearer, in seconds (a fog armour piece +30, a ring +60)...
- `Stamina { get; set; } -> double` — What the item adds to its user's maximum stamina, in points: a food's buff while it lasts, a ring or a piece of...
- `StaminaRegen { get; set; } -> double` — What the item adds to its user's stamina regeneration, in points: a food's buff while it lasts, a ring or a piece of...

## Registry.ItemBuff `1.0.0` — The buff an item gives when it is used, such as the status a food gives when it is eaten.
- `Duration { get; set; } -> TimeSpan` — How long the buff the item gives lasts, in seconds (a food's status after it is eaten; the world's food duration...

## Registry.ItemDamage `1.0.0` — The kinds of damage a hit deals.
- `Blunt { get; set; } -> double` — The share of a hit dealt as blunt damage.
- `Cut { get; set; } -> double` — The share of a hit dealt as cut damage.
- `Explosion { get; set; } -> int` — The explosion damage a hit deals, a whole number.
- `Fire { get; set; } -> double` — The share of a hit dealt as fire damage.
- `Healing { get; set; } -> double` — The share of a hit that heals instead of hurting; not counted in the hit shares.
- `Ice { get; set; } -> double` — The share of a hit dealt as ice damage.
- `Lightning { get; set; } -> double` — The share of a hit dealt as lightning damage.
- `Metal { get; set; } -> int` — The damage a hit deals to metal, a whole number.
- `Pierce { get; set; } -> double` — The share of a hit dealt as pierce damage.
- `Poison { get; set; } -> double` — The share of a hit dealt as poison damage.
- `Shroud { get; set; } -> double` — The share of a hit dealt as shroud damage.
- `Stone { get; set; } -> int` — The damage a hit deals to stone, a whole number.
- `Wood { get; set; } -> int` — The damage a hit deals to wood, a whole number.

## Registry.ItemEntry `1.0.0` — An entry of the items registry.
- `Ability { get; set; } -> Registry.RegistryId?` — The ability the item plays when it is used: the timed sequence of its first use entry (a spell's cast, a weapon's...
- `AltarSlot { get; set; } -> bool` — Whether placing the item takes one of the base's altar slots: true on the Flame Altars, so the game's altar limit...
- `Ammunition { get; } -> Registry.RegistryAmmunition` — The kind of ammunition the item is (an arrow, a spell, a bait) or, for a weapon or a rod, the kind it shoots (a bow...
- `Armor { get; } -> Registry.ItemArmor` — The armour of each kind the tooltip shows at levels.min.
- `ArrowSpeed { get; set; } -> double` — A bow's arrow speed, in metres per second (the game's bows: 75 to 100): the same value as launch.speed (one member...
- `AttackSpeed { get; set; } -> double` — How fast every action that uses the item plays, as a factor (1: the game's speed; 1.25: 25 % faster; 0.8: slower)...
- `AttackSpeedShown { get; set; } -> double` — The Attack Speed row of the item's tooltip, in seconds (the game's weapons: 0.4 dual-wield, 0.6 one-handed and a...
- `Block { get; set; } -> double` — How well the item blocks (0 to 1).
- `Bonus { get; } -> Registry.ItemBonus` — What an item adds to its user's numbers: a food or a potion with the buff it gives, a ring or a piece of armour...
- `Buff { get; } -> Registry.ItemBuff` — The buff an item gives when it is used, such as the status a food gives when it is eaten.
- `Category { get; } -> Registry.RegistryItemCategory` — The item's category: where the inventory sorts it and what kind of item the game treats it as.
- `ChargeTime { get; set; } -> double` — How long a staff or a spell charges before it casts, in seconds (Fireball I: 2.5; a staff's own 0 leaves it to its...
- `Comfort { get; set; } -> int` — The comfort the item gives while a player plays it (the game's instruments).
- `Configs { get; } -> Registry.RegistryRawMap` — Raw: every config the item carries, by the game's config id (an edit names one: configs.0x and its 8 hex digits)...
- `Damage { get; } -> Registry.ItemDamage` — The kinds of damage a hit deals.
- `Debuff { get; set; } -> Registry.RegistryId?` — The status (a buffs id) the hits made with the item apply, for the game's hit programs that read it as their...
- `DebuffDuration { get; set; } -> TimeSpan` — How long the status a hit made with the item applies lasts, in seconds, for the programs that read it as their...
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the item's name as...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `ItemEntry.DisplayName` comes from.
- `DrawTime { get; set; } -> double` — How long a bow takes to draw an arrow fully, in seconds (the game's bows: 0.6 to 1.0), before the player's own draw...
- `EquipSlot { get; } -> Registry.RegistryEquipSlot` — The equipment slot the item goes in (none: an item no slot takes): a weapon, a tool, an armour piece, a ring, a body...
- `FireTime { get; set; } -> double` — How long the release of a shot or a cast takes after the draw or the charge, in seconds (bows 0.5, wands 0.416...
- `FishingBait { get; } -> Registry.ItemFishingBait` — Per-fish weight boosts carried by a fishing bait item (restart; Kiln keeps the written list sorted by item id so...
- `FishingRod { get; } -> Registry.ItemFishingRod` — How a fishing rod weights non-fish catches (fishing rods; other items hold defaults the game ignores).
- `Fuel { get; } -> Registry.ItemFuel` — What the item gives as fuel.
- `Gem { get; } -> Registry.ItemGem` — A gem's own numbers (an item of the gem kind, in a weapon's socket): the values its effect starts from at the gem's...
- `Glider { get; } -> Registry.ItemGlider` — How a glider flies (the glider items; other items hold zeros the game never reads).
- `HasArmor { get; } -> bool` — The item gives armour (armor applies).
- `HasDamage { get; } -> bool` — The item deals damage (power, speed and damage apply).
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Launch { get; } -> Registry.ItemLaunch` — What the item launches when it is used: a spell's projectile, an arrow, a thrown bomb or bait.
- `Levels { get; } -> Registry.ItemLevels` — The item's level range.
- `ManaCost { get; set; } -> double` — The mana a use costs, at the next cast.
- `MaxStack { get; set; } -> int` — The largest stack.
- `Overcharge { get; set; } -> double` — A wand's Overcharge: each projectile hit deals up to this share more damage, rolled per hit (0.3: up to 30 % more...
- `ParryPower { get; set; } -> double` — How hard the item parries: the equipment program puts it into the wearer's parry proficiency while the item is in...
- `Perks { get; } -> Registry.RegistryValueList<Registry.RegistryId>` — The perk of each rarity slot, common first.
- `PlacedMaterial { get; } -> Registry.RegistryId?` — The building material a block item places (a wall, floor or roof block); absent for an item that places no building...
- `PlacedTemplate { get; set; } -> Registry.RegistryId?` — What the item places or launches: the template of a placed prop, a station, a projectile or a thrown bomb; absent...
- `PlacedTerrain { get; } -> Registry.RegistryId?` — The terrain material a terrain item places (soil, stone, sand); absent for an item that places no terrain material.
- `Power { get; set; } -> int` — The damage the tooltip shows at levels.min.
- `Rarity { get; set; } -> Registry.RegistryRarity` — The rarity a new copy gets when it does not roll one.
- `Registry { get; } -> string` — The registry's name.
- `Restore { get; } -> Registry.ItemRestore` — What a use of the item gives back: a potion's health or mana, a bandage's share of health, a mana-over-time potion's...
- `Rolled { get; set; } -> bool` — New copies roll their rarity (and perks) instead of taking rarity.
- `Socket { get; set; } -> bool` — New copies get a gem socket.
- `Speed { get; set; } -> double` — The speed factor of the weapon's damage (multiplies power).
- `StaminaCost { get; set; } -> double` — The stamina a use costs, at the next payment.
- `ToolWear { get; set; } -> int` — What one of the game's durability debits costs a tool, in durability points: the game's own is 1, 0 keeps the tool...
- `VisualTemplate { get; } -> Registry.RegistryId?` — The template the item is drawn with while equipped: the one a holster shows on the back or the belt; absent for an...

## Registry.ItemFishingBait `1.0.0` — Per-fish weight boosts carried by a fishing bait item (restart; Kiln keeps the written list sorted by item id so every boost matches during a fishing roll).
- `Boosts { get; } -> Registry.RegistryEntryList<Registry.ItemFishingBaitBoost>` — Fish weight multipliers applied when casting with this bait (supports adding, removing and replacing entries at...

## Registry.ItemFishingBaitBoost `1.0.0` — Fish weight multipliers applied when casting with this bait (supports adding, removing and replacing entries at GameStart).
- `Index { get; } -> int` — The element's index in its list.
- `Item { get; set; } -> Registry.RegistryId` — The fish item boosted by this bait.
- `WeightFactor { get; set; } -> double` — Weight multiplier applied to that fish while using this bait.

## Registry.ItemFishingRod `1.0.0` — How a fishing rod weights non-fish catches (fishing rods; other items hold defaults the game ignores).
- `ShoeWeightFactor { get; set; } -> double` — Multiplier on boot/shoe catch chance when fishing with this rod (0 disables shoe weight scaling; 1 = normal).
- `TrashWeightFactor { get; set; } -> double` — Multiplier on trash/treasure catch chance when fishing with this rod (1 = normal).

## Registry.ItemFuel `1.0.0` — What the item gives as fuel.
- `BurnTime { get; set; } -> TimeSpan` — How long one item burns.

## Registry.ItemGem `1.0.0` — A gem's own numbers (an item of the gem kind, in a weapon's socket): the values its effect starts from at the gem's first level; the game grows each with the gem's level.
- `Damage { get; set; } -> double` — The damage the gem's effect deals (its cut, fire, shock or other damage, per hit or per tick), at the gem's first level.
- `DebuffDamageMod { get; set; } -> double` — The damage modifier the gem's debuff hits with (the bleed's, the burn's: a factor of its damage).
- `DebuffDuration { get; set; } -> TimeSpan` — How long the debuff the gem applies lasts (a bleed, a burn, a slow), in seconds, at the gem's first level.

## Registry.ItemGlider `1.0.0` — How a glider flies (the glider items; other items hold zeros the game never reads).
- `Acceleration { get; set; } -> double` — The speed the glider adds along its nose at each 1/60 s of a glide, in metres per second (negative: a push backwards).
- `DragForward { get; set; } -> double` — The drag along the glider's nose: each step takes the share speed x drag x time of that part of the speed away (0...
- `DragSideways { get; set; } -> double` — The drag sideways (the same rule as dragForward), what keeps a glider from sliding sideways.
- `DragVertical { get; set; } -> double` — The drag up and down (the same rule as dragForward), what slows the sink under gravity: a higher drag sinks more slowly.
- `PitchSpeed { get; set; } -> double` — How fast the glider's nose moves up and down at full input, in degrees per second (the game keeps the nose 5 to 80...
- `RollSpeed { get; set; } -> double` — How fast the glider banks into a turn, in degrees per second.
- `YawSpeed { get; set; } -> double` — How fast the glider turns left and right at full input, in degrees per second.

## Registry.ItemLaunch `1.0.0` — What the item launches when it is used: a spell's projectile, an arrow, a thrown bomb or bait.
- `Lift { get; set; } -> double` — The upward part of the launch: the arc of a throw (0 for spells and arrows, which fly straight).
- `Speed { get; set; } -> double` — The forward speed: how fast a projectile or a throw leaves (0: the item launches nothing at a speed of its own).

## Registry.ItemLevels `1.0.0` — The item's level range.
- `Max { get; set; } -> int` — The highest level.
- `Min { get; set; } -> int` — The lowest level (also the level power and armour are shown at).

## Registry.ItemLootEntry `1.0.0` — An entry of the loot registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): its item's name, as the items...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `ItemLootEntry.DisplayName` comes from.
- `FixedRarity { get; set; } -> Registry.ItemLootRarity` — A rarity every drop gets (`ItemLootRarity.None`: rolled from rarities): loot.fixedRarity as 0.2.0-dev.31 shipped it...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Rarities { get; set; } -> Registry.RegistryRarities` — The rarities a drop may roll.
- `Rarity { get; set; } -> Registry.RegistryRarity?` — A rarity every drop gets (none: rolled from rarities).
- `Registry { get; } -> string` — The registry's name.
- `Stack { get; } -> Registry.ItemLootStack` — The stack size of a drop.

## Registry.ItemLootRarity `1.0.0` — A rarity every drop gets (none: rolled from rarities): the type of `ItemLootEntry.FixedRarity` as 0.2.0-dev.31 shipped it.
enum: None, Common, Uncommon, Rare, Epic, Legendary

## Registry.ItemLootStack `1.0.0` — The stack size of a drop.
- `Max { get; set; } -> int` — The largest stack a drop has.
- `MaxScaled { get; set; } -> int` — The largest stack a drop has with the world's loot amount applied (when scalable).
- `Min { get; set; } -> int` — The smallest stack a drop has.
- `Scalable { get; set; } -> bool` — The stack grows with the world's loot amount, up to maxScaled.

## Registry.ItemRestore `1.0.0` — What a use of the item gives back: a potion's health or mana, a bandage's share of health, a mana-over-time potion's mana per tick.
- `Health { get; set; } -> double` — The health a use of the item gives (a health potion's heal).
- `HealthShare { get; set; } -> double` — The share of its user's maximum health a use of the item heals (a bandage's: 0.04 to 0.08).
- `Mana { get; set; } -> double` — The mana a use of the item gives (a mana potion's).
- `ManaGain { get; set; } -> double` — The mana a use gains as it goes: a mana-over-time potion's at each tick, a mana leech beam spell's at each hit.

## Registry.KnowledgeRewardEntry `1.0.0` — An entry of the knowledge registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): a display name made from the flag id.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `KnowledgeRewardEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Kind { get; } -> Registry.KnowledgeRewardKind` — The reward family from the game-authored knowledge names.
- `Registry { get; } -> string` — The registry's name.
- `SkillPoints { get; set; } -> int` — Points contributed while the character owns this knowledge flag.

## Registry.KnowledgeRewardKind `1.0.0` — The reward family from the game-authored knowledge names.
enum: ShroudRoot, ElixirWell

## Registry.LimitsEntry `1.0.0` — An entry of the limits registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the registry's name as words...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `LimitsEntry.DisplayName` comes from.
- `GiftingRange { get; set; } -> double` — How far apart two players may be for one to give the other an item, in metres.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `MaxAltars { get; set; } -> int` — The most Flame Altars the game allows at any Flame level: its altar check answers the smaller of...
- `Registry { get; } -> string` — The registry's name.

## Registry.LootRulesEntry `1.0.0` — An entry of the lootRules registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the registry's name as words ("Loot...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `LootRulesEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `RarityWeights { get; } -> Registry.LootRulesRarityWeights` — How likely each rarity is in a random roll, as weights: a rarity's chance is its weight divided by the sum of the...
- `Registry { get; } -> string` — The registry's name.

## Registry.LootRulesRarityWeights `1.0.0` — How likely each rarity is in a random roll, as weights: a rarity's chance is its weight divided by the sum of the weights of the rarities the item can have.
- `Common { get; set; } -> double` — The weight of common drops.
- `Epic { get; set; } -> double` — The weight of epic drops.
- `Legendary { get; set; } -> double` — The weight of legendary drops.
- `Rare { get; set; } -> double` — The weight of rare drops.
- `Uncommon { get; set; } -> double` — The weight of uncommon drops.

## Registry.LoreEntry `1.0.0` — An entry of the lore registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the title the note shows now (a mod's...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `LoreEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Registry { get; } -> string` — The registry's name.

## Registry.LoreNote `1.0.0` — One lore note of the game: what it shows now, what the game's own says, and which mod changed it.
- `CategoryId { get; } -> uint` — The journal category the page is listed under, a tile of the Lore tab: what `GuideCategoryDefinition.FromGame`...
- `Collection { get; } -> string` — The title of the journal collection the page is in; empty for a note only an object in the world holds.
- `DisplayName { get; } -> string` — The title without markup, for a list or a log line: what the note shows now, else a name made from its id.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `LoreNote.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The note's id, what `stage.Lore.SetTexts` takes: `game:lore_<8 hex digits>` for a journal page...
- `InJournal { get; } -> bool` — Whether the journal has a page of this note (false: only an object in the world holds it).
- `IsChanged { get; } -> bool` — Whether a mod's title or text shows.
- `Language { get; } -> string` — The language the texts are in (`"en-us"`, `"de-de"`).
- `OriginalText { get; } -> string` — The game's own text; empty as `LoreNote.OriginalTitle` is.
- `OriginalTitle { get; } -> string` — The game's own title, whatever mods did.
- `Text { get; } -> string` — The text the note shows now, with the game's markup; empty as `LoreNote.Title` is.
- `TextChangedBy { get; } -> string?` — The mod whose text shows, or null for the game's own.
- `Title { get; } -> string` — The title the note shows now, with the game's markup.
- `TitleChangedBy { get; } -> string?` — The mod whose title shows, or null for the game's own.

## Registry.LoreNotes `1.0.0` — The game's lore notes: every page of its journal, and the note of every readable object in the world that the journal holds no page for.
- `static All(string? language = null) -> IReadOnlyList<Registry.LoreNote>` — Every lore note, the journal's pages first, in the journal's order; empty where they cannot be read...
- `static Find(string text, string? language = null) -> IReadOnlyList<Registry.LoreNote>` — The notes whose id, title, text or collection holds `text`, shown or original, case aside.
- `static Get(Registry.RegistryId id, string? language = null) -> Registry.LoreNote` — One note by its id.
- `static LoadAsync(string? language = null, CancellationToken cancellationToken = default(CancellationToken)) -> Task` — Completes once the game's texts of a language are read, so that titles and texts are there; at once where there are...
- `static TryGet(Registry.RegistryId id, out Registry.LoreNote note, string? language = null) -> bool` — One note by its id; false when the game has none of that id or the notes cannot be read.
- `static UnavailableReason { get; } -> string?` — Why the notes cannot be read here, or null.

## Registry.MapMarkerLookEntry `1.0.0` — An entry of the mapMarkerLooks registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32.2): the marker kind's name in the...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `MapMarkerLookEntry.DisplayName` comes from.
- `FastTravelAction { get; set; } -> bool` — Whether the map offers its fast-travel action and draws the marker as a fast-travel point on this player's game...
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Registry { get; } -> string` — The registry's name.

## Registry.MapZoomEntry `1.0.0` — An entry of the mapZoom registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32.2): the registry's name as words ("Map...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `MapZoomEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Levels { get; } -> Registry.RegistryEntryList<Registry.MapZoomLevel>` — The map's zoom levels in the game's order (five on this build), each with its scale.
- `Registry { get; } -> string` — The registry's name.

## Registry.MapZoomLevel `1.0.0` — The map's zoom levels in the game's order (five on this build), each with its scale.
- `Index { get; } -> int` — The element's index in its list.
- `Scale { get; set; } -> double` — The level's zoom scale (16, 8, 4, 2 and 0.7 on this build, in order).

## Registry.MovementEntry `1.0.0` — An entry of the movement registry.
- `DiscoveryRange { get; set; } -> double` — How much of the map a player's game reveals around the character as it moves: the diameter of the revealed circle...
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32.1): the name of the player template as...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `MovementEntry.DisplayName` comes from.
- `FallDamage { get; } -> Registry.MovementFallDamage` — How long a fall must be to hurt, in metres.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Registry { get; } -> string` — The registry's name.
- `Slide { get; } -> Registry.MovementSlide` — Values the template carries for sliding.
- `Slope { get; } -> Registry.MovementSlope` — Which ground is too steep to stand on, in degrees.
- `StepHeight { get; } -> Registry.MovementStepHeight` — The character's step heights, in metres: one over the terrain and built blocks, one over placed objects.
- `Template { get; } -> Registry.RegistryViewEntry` — This entry's template in the registry views (`RegistryViews.EntryOf`): every component of it, read-only, through its...

## Registry.MovementFallDamage `1.0.0` — How long a fall must be to hurt, in metres.
- `Lethal { get; set; } -> double` — The shortest fall that kills.
- `Start { get; set; } -> double` — The shortest fall that hurts.

## Registry.MovementSlide `1.0.0` — Values the template carries for sliding.
- `DownhillAcceleration { get; set; } -> double` — A downhill acceleration (the game's data: 0.25).
- `DownhillFactor { get; set; } -> double` — A downhill acceleration factor (the game's data: 0.0625).
- `LateralAcceleration { get; set; } -> double` — A sideways acceleration (the game's data: 0.6).
- `MaxUphillSpeed { get; set; } -> double` — A highest uphill speed (the game's data: 10).
- `UphillAcceleration { get; set; } -> double` — An uphill acceleration (the game's data: 4).

## Registry.MovementSlope `1.0.0` — Which ground is too steep to stand on, in degrees.
- `FallDamage { get; set; } -> double` — Ground at least this steep is no floor at all: the character falls, and the fall counts toward fall damage (ground...
- `Sliding { get; set; } -> double` — Ground at least this steep (and below fallDamage) makes the character slide.
- `SlidingMaterial { get; set; } -> double` — On ground of a material the game makes slippery, the character slides from this angle.
- `SteepFloor { get; set; } -> double` — Steep-floor angle in degrees; the grounded movement step averages this angle with sliding.

## Registry.MovementStepHeight `1.0.0` — The character's step heights, in metres: one over the terrain and built blocks, one over placed objects.
- `Props { get; set; } -> double` — On placed objects (props: furniture, crates, a station): the collision step's check of placed objects takes it.
- `Voxels { get; set; } -> double` — On the terrain and built blocks (the world's voxels): the collision step's check of the terrain takes it, and the...

## Registry.PerkArmor `1.0.0` — The armour the perk adds, as a share of the item's armour per kind.
- `Blunt { get; set; } -> double` — The share of blunt armour the perk adds.
- `Cut { get; set; } -> double` — The share of cut armour the perk adds.
- `Enabled { get; set; } -> bool` — The perk adds armour (only the simple armour perks do in the game).
- `Fire { get; set; } -> double` — The share of fire armour the perk adds.
- `Ice { get; set; } -> double` — The share of ice armour the perk adds.
- `Lightning { get; set; } -> double` — The share of lightning armour the perk adds.
- `Magical { get; set; } -> double` — The share of magical armour the perk adds.
- `Physical { get; set; } -> double` — The share of physical armour the perk adds.
- `Pierce { get; set; } -> double` — The share of pierce armour the perk adds.
- `Shroud { get; set; } -> double` — The share of shroud armour the perk adds.

## Registry.PerkDamage `1.0.0` — The damage bonus the perk adds to its weapon's hits, as a share per kind of damage.
- `Blunt { get; set; } -> double` — The share of blunt damage the perk adds.
- `Cut { get; set; } -> double` — The share of cutting damage the perk adds.
- `Enabled { get; set; } -> bool` — The perk adds damage (only the simple damage perks do in the game).
- `Explosion { get; set; } -> int` — The share of explosion damage the perk carries.
- `Fire { get; set; } -> double` — The share of fire damage the perk adds.
- `Healing { get; set; } -> double` — The share of healing the perk adds (read by the client's perk tooltip; the hit damage writer adds the other eight...
- `Ice { get; set; } -> double` — The share of ice damage the perk adds.
- `Lightning { get; set; } -> double` — The share of lightning damage the perk adds.
- `Metal { get; set; } -> int` — The share of metal damage the perk carries.
- `Pierce { get; set; } -> double` — The share of piercing damage the perk adds.
- `Poison { get; set; } -> double` — The share of poison damage the perk adds.
- `Shroud { get; set; } -> double` — The share of shroud damage the perk adds.
- `Stone { get; set; } -> int` — The share of stone damage the perk carries.
- `Wood { get; set; } -> int` — The share of wood damage the perk carries.

## Registry.PerkEntry `1.0.0` — An entry of the perks registry.
- `Armor { get; } -> Registry.PerkArmor` — The armour the perk adds, as a share of the item's armour per kind.
- `Damage { get; } -> Registry.PerkDamage` — The damage bonus the perk adds to its weapon's hits, as a share per kind of damage.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the game's text of the perk's name...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `PerkEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Registry { get; } -> string` — The registry's name.
- `Value { get; set; } -> double` — The amount the perk grants, the number its tooltip shows (a share as a fraction where the tooltip shows a...

## Registry.RandomLootEntry `1.0.0` — An entry of the randomLoot registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): a name made from its id: the game has...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `RandomLootEntry.DisplayName` comes from.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Level { get; } -> Registry.RandomLootLevel` — The level the table's random loot rolls at.
- `LevelOffset { get; } -> Registry.RandomLootLevelOffset` — Levels applied after level, before the random range.
- `LevelOffsetRange { get; } -> Registry.RandomLootLevelOffsetRange` — A random number of extra levels each roll adds, from min to max (0 and 0: none).
- `Rarity { get; } -> Registry.RandomLootRarity` — The table's own rarity weights.
- `Registry { get; } -> string` — The registry's name.

## Registry.RandomLootLevel `1.0.0` — The level the table's random loot rolls at.
- `Mode { get; set; } -> Registry.RandomLootMode` — How value changes the level: none leaves the area level, set uses value as the level, add adds value to it, multiply...
- `Value { get; set; } -> double` — The level, or what is added to or multiplied with it, as mode says.

## Registry.RandomLootLevelOffset `1.0.0` — Levels applied after level, before the random range.
- `Mode { get; set; } -> Registry.RandomLootMode` — How value changes the level after level: none, set, add or multiply.
- `Value { get; set; } -> double` — The offset, as mode says.

## Registry.RandomLootLevelOffsetRange `1.0.0` — A random number of extra levels each roll adds, from min to max (0 and 0: none).
- `Max { get; set; } -> double` — The most extra levels a roll adds.
- `Min { get; set; } -> double` — The fewest extra levels a roll adds.

## Registry.RandomLootMode `1.0.0` — How value changes the level: none leaves the area level, set uses value as the level, add adds value to it, multiply multiplies it by value.
enum: None, Set, Add, Multiply

## Registry.RandomLootRarity `1.0.0` — The table's own rarity weights.
- `Common { get; } -> Registry.RandomLootRarityCommon` — The table's own weight of common drops.
- `Epic { get; } -> Registry.RandomLootRarityEpic` — The table's own weight of epic drops.
- `Legendary { get; } -> Registry.RandomLootRarityLegendary` — The table's own weight of legendary drops.
- `Rare { get; } -> Registry.RandomLootRarityRare` — The table's own weight of rare drops.
- `Uncommon { get; } -> Registry.RandomLootRarityUncommon` — The table's own weight of uncommon drops.

## Registry.RandomLootRarityCommon `1.0.0` — The table's own weight of common drops.
- `Mode { get; set; } -> Registry.RandomLootMode` — How the table's common weight combines with the world-wide weight (lootRules.rarityWeights.common): none keeps the...
- `Weight { get; set; } -> double` — The table's common weight (used as its mode says).

## Registry.RandomLootRarityEpic `1.0.0` — The table's own weight of epic drops.
- `Mode { get; set; } -> Registry.RandomLootMode` — How the table's epic weight combines with the world-wide weight (lootRules.rarityWeights.epic): none keeps the...
- `Weight { get; set; } -> double` — The table's epic weight (used as its mode says).

## Registry.RandomLootRarityLegendary `1.0.0` — The table's own weight of legendary drops.
- `Mode { get; set; } -> Registry.RandomLootMode` — How the table's legendary weight combines with the world-wide weight (lootRules.rarityWeights.legendary): none keeps...
- `Weight { get; set; } -> double` — The table's legendary weight (used as its mode says).

## Registry.RandomLootRarityRare `1.0.0` — The table's own weight of rare drops.
- `Mode { get; set; } -> Registry.RandomLootMode` — How the table's rare weight combines with the world-wide weight (lootRules.rarityWeights.rare): none keeps the...
- `Weight { get; set; } -> double` — The table's rare weight (used as its mode says).

## Registry.RandomLootRarityUncommon `1.0.0` — The table's own weight of uncommon drops.
- `Mode { get; set; } -> Registry.RandomLootMode` — How the table's uncommon weight combines with the world-wide weight (lootRules.rarityWeights.uncommon): none keeps...
- `Weight { get; set; } -> double` — The table's uncommon weight (used as its mode says).

## Registry.RecipeEntry `1.0.0` — An entry of the recipes registry.
- `DisplayName { get; } -> string` — The name players see for this entry, never null or empty (since 0.2.0-dev.32): the name of the recipe's first result...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `RecipeEntry.DisplayName` comes from.
- `Duration { get; set; } -> TimeSpan` — How long a station takes for one craft.
- `Id { get; } -> Registry.RegistryId` — The entry's Kiln id (game:\<stable name> or \<mod id>:\<name>).
- `Inputs { get; } -> Registry.RegistryEntryList<Registry.RecipeInput>` — What one craft takes: an item or an input category, and a count.
- `Outputs { get; } -> Registry.RegistryEntryList<Registry.RecipeOutput>` — What one craft makes.
- `Registry { get; } -> string` — The registry's name.
- `Station { get; } -> Registry.RegistryId` — The station the recipe belongs to: a stations id, none for a recipe of the player's own crafting.
- `Unlock { get; set; } -> Registry.RecipeUnlockMode` — When players see the recipe: game = the game's own knowledge requirement, always = no knowledge requirement, listed...

## Registry.RecipeInput `1.0.0` — What one craft takes: an item or an input category, and a count.
- `Category { get; set; } -> Registry.RegistryId?` — An input category (any item of it); absent when the input is an item.
- `Count { get; set; } -> int` — How many of the item or category one craft takes.
- `Index { get; } -> int` — The element's index in its list.
- `Item { get; set; } -> Registry.RegistryId?` — The item; absent when the input is a category.

## Registry.RecipeOutput `1.0.0` — What one craft makes.
- `Count { get; set; } -> int` — How many of the item one craft makes.
- `Index { get; } -> int` — The element's index in its list.
- `Item { get; set; } -> Registry.RegistryId` — The item one craft makes.

## Registry.RecipeUnlockMode `1.0.0` — When players see the recipe: game = the game's own knowledge requirement, always = no knowledge requirement, listed once the character has picked up one of its...
enum: Game, Always

## Registry.Registries `0.2.64` — Typed access to Kiln's registries: the game's data (items, recipes, loot, creatures, perks, skills, ...) as typed entries over Kiln-owned ids and field names, never...
- `static Available { get; } -> bool` `1.0.0` — The Host has the stage and live tables (capabilities `kiln.registry` and `kiln.registry.live`: the analyzers'...
- `static Change(Action<Registry.RegistryStage> edits) -> Registry.RegistryChange` `1.0.0` — An explicit, buffered live transaction.
- `static ChangeDeclared(Json.Nodes.JsonArray edits) -> Registry.DeclaredChange` `1.0.0` — A live change of declared registries after the stage, in this mod's name: IR edits (field and list edits; the edit...
- `static Declare(string schemaJson) -> Registry.RegistryDeclareResult` `1.0.0` — Declares a registry of this mod from a schema document (the format of `registries/<name>.json`: registrySchema 1...
- `static Declared(string registry) -> Registry.DeclaredRegistryValues?` `1.0.0` — A declared registry's resolved values (this mod's, another mod's, Kiln's kiln:*): a copied snapshot; null when no...
- `static For(RegistryContext context) -> Registry.RegistryStage` `1.0.0` — The typed adapter of this callback.
- `static GameFunctions { get; } -> Registry.GameFunctionsView` — Read-only status and conflict view of Kiln's `gameFunctions` registry.
- `static Outcomes() -> IReadOnlyList<Registry.RegistryFieldOutcome>` `1.0.0` — What became of the registry fields the calling mod edited at this start and in the live passes since: each field its...
- `static Read(Action<Registry.RegistryStage> read) -> void` `1.0.0` — Reads the resolved mapped view in an expiring, read-only context.
- `static Ready -> Action<Registry.RegistryReady>` `1.0.0` — Raised after a complete stage/live application.
- `static Reauthor() -> Registry.RegistryReauthorResult` `1.0.0` — Authors this mod's declared `RegistryEntryPoint.WorldLoad` point again on the next host tick (the one point Kiln...
- `static RevertDeclared(ulong handle) -> bool` `1.0.0` — Takes back a live change of declared registries this mod made.
- `static SetDeclaredEntries(string registry, Json.Nodes.JsonObject entries) -> Registry.RegistryDeclareResult` `1.0.0` — A binder registry's entries ("backend": "binder"), from the mod that declared it...
- `static SetDeclaredNumber(string key, Registry.DeclaredNumberField target, int value) -> Registry.DeclaredChange` `1.0.0` — Submit one reversible set under a key local to this mod.
- `static WatchDeclared(string registry, Action<Registry.DeclaredRegistryValues> changed) -> IDisposable` `1.0.0` — Calls `changed` on this mod's tick with a declared registry's resolved values at the stage's end and whenever they...

## Registry.Registry `1.0.0` — The name of `Registries` before 0.2.0-dev.32 (it is also its namespace's name): the same members, kept for mods built against it, [Obsolete] (a warning) and removed...
- `static Available { get; } -> bool` — `Registries.Available`.
- `static Change(Action<Registry.RegistryStage> edits) -> Registry.RegistryChange` — `Registries.Change`.
- `static For(RegistryContext context) -> Registry.RegistryStage` — `Registries.For`.
- `static Read(Action<Registry.RegistryStage> read) -> void` — `Registries.Read`.
- `static Ready -> Action<Registry.RegistryReady>` — `Registries.Ready`.

## Registry.RegistryAbilityBuff `1.0.0` — The ability's buff applications (a food's, a potion's, an ability's buff on its user) in the game's order: index i in a field path (buffs[1].time) is the i-th buff...
- `Duration { get; set; } -> TimeSpan` — How long the buff this event applies lasts, in seconds: the event's own time, which replaces the buff's...
- `Index { get; } -> int` — The element's index in its list.
- `Time { get; set; } -> TimeSpan` — When this event happens, in seconds from the ability's start.

## Registry.RegistryAbilityCost `1.0.0` — The ability's payments of its cost in the game's order: index i in a field path (costs[1].time) is the i-th payment, and costs[0] is the first.
- `Fuel { get; set; } -> int` — The fuel (a burner's or a lamp's) this event pays of its own, which replaces its item's fuel (a burner's or a...
- `FuelCharges { get; set; } -> int` — The fuel charges (times the item's charge factor) this event pays of its own, which replaces its item's fuel charges...
- `Ignore { get; set; } -> Registry.RegistryAbilityCostKinds` — The costs this event does not pay, whatever its item's or its own configs say (an ability that skips its mana...
- `Index { get; } -> int` — The element's index in its list.
- `Mana { get; set; } -> int` — The mana this event pays of its own, which replaces its item's mana cost (a negative cost gives it back).
- `SpecialAbility { get; set; } -> int` — The special ability charge this event pays of its own, which replaces its item's special ability charge cost (a...
- `Stamina { get; set; } -> int` — The stamina this event pays of its own, which replaces its item's stamina cost (a negative cost gives it back).
- `Time { get; set; } -> TimeSpan` — When this event happens, in seconds from the ability's start.

## Registry.RegistryAbilityCostKinds `1.0.0` — The costs this event does not pay, whatever its item's or its own configs say (an ability that skips its mana: ["mana"]).
enum: None, Stamina, Mana, Fuel, FuelCharges, SpecialAbility

## Registry.RegistryAbilityEffect `1.0.0` — The ability's visual effects (only clients show them) in the game's order: index i in a field path (effects[1].time) is the i-th visual effect, and effects[0] is the...
- `Index { get; } -> int` — The element's index in its list.
- `Time { get; set; } -> TimeSpan` — When this event happens, in seconds from the ability's start.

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
