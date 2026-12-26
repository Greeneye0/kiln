# Blocks (Kiln.Blocks): core, part 2 of 2

## ProjectileBlock — A projectile: it flies, and where it stops `ProjectileBlock.OnImpact` happens.
- `Count { get; init; } -> int` `0.2.56` — How many fly at each shot, fanned out by `ProjectileBlock.Spread` around the aim: a staff spell's, a wand attack's...
- `Gravity { get; init; } -> float` — 0 flies straight, 1 falls like a thrown stone.
- `Homing { get; init; } -> HomingBlock?` — It turns toward what it was aimed at.
- `Look { get; init; } -> ProjectileLook` — What the projectile and its impact look and sound like.
- `OnHit { get; init; } -> IReadOnlyList<EffectRef>?` — What happens to the creature it strikes, if it struck one.
- `OnImpact { get; init; } -> IReadOnlyList<EffectRef>?` — What happens at the place it stops.
- `Pierce { get; init; } -> int` — How many creatures it flies through, each struck once (`ProjectileBlock.OnHit` on each), before the next one stops it.
- `Range { get; init; } -> float` — Metres before it fizzles.
- `Speed { get; init; } -> float` — Metres per second.
- `Spread { get; init; } -> float` `0.2.56` — Degrees between the extra ones (`ProjectileBlock.Count`): the first turns by +Spread, the second by -Spread, the...
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the template it flies as...
- `Vfx { get; init; } -> VfxRef?` — A VFX on the projectile while it flies, in place of the `ProjectileBlock.Look`'s.

## ProjectileLook — What a projectile and its impact look and sound like.
- `ProjectileLook(string Key, string Projectile, string Impact, string HandItem)`
- `static readonly Fireball -> ProjectileLook` — The Fireball staff spell's projectile, impact and hand item.
- `HandItem { get; init; } -> string` — The game's own spell item that shows in the hand, by name.
- `static readonly IceBolt -> ProjectileLook` — The Ice Bolt staff spell's projectile, impact and hand item.
- `Impact { get; init; } -> string` — The game's own template that plays where it stops, by name.
- `Key { get; init; } -> string` — The name JSON gives this look (`"ice-bolt"`, `"fireball"`).
- `Projectile { get; init; } -> string` — The game's own projectile template it flies as, by name.

## PropTargetNames `1.0.0` — Plain-English display names for `PropTargets`.
- `static DisplayName(this PropTargets targets) -> string` — Plain-English label for `targets` (never null or empty).

## PropTargets `1.0.0` — Which destructible props an area effect also hits in addition to creatures (since 1.0).
enum: None, Props, PropsAndPlants

## `ResolvedBlock<T>` `0.2.3` — What a `BlockRef` stands for: the identity of the block, copied.
- `GameName { get; init; } -> string` — The debug name the block has in the game: what `Content.Items.Get`, `Items.Give` and data packs take.
- `Guid { get; init; } -> Guid` — The GUID of what the block became in the game.
- `Id { get; init; } -> uint` — The game's id of it (FNV-1a of the GUID).
- `KindId { get; init; } -> string` — The block's kind: `kiln:item` for a built-in, `provider-mod:kind` for an external one.
- `ModId { get; init; } -> string` — The id of the mod that defined the block.
- `Name { get; init; } -> string` — The block's name in that mod.

## ResourceCopies `1.0.0` — Read-back and identity helpers for boot resource copies (`ResourceCopyBlock` and `"resourceCopies"` in `blocks/*.json`).
- `static All() -> IReadOnlyList<ResourceCopyInfo>` — Every boot resource copy recorded in this process: whose, of what, its GUID, whether it was served, and whether...
- `static Available { get; } -> bool` — True when `kiln.resource_copies` v1 is available in this process.
- `static DeriveGuid(string modId, string name, string type) -> Guid` — The deterministic GUID Kiln assigns to a copy when `ResourceCopyBlock.Guid` is omitted: UUIDv5 under Kiln's block...
- `static Find(Guid guid) -> ResourceCopyInfo?` — Finds one boot resource copy by its served GUID, or null when none matches.
- `static Find(string name, string? mod = null) -> ResourceCopyInfo?` — Finds one boot resource copy by name (`"soft-dragon-fire"` in `mod` or the calling mod, or `"mod:name"`), or null...
- `static VfxIdOf(ModContext mod, string name) -> VfxId` — The `VfxId` of a copied game VFX (`ResourceCopies.VfxType`): uses the copy's configured GUID if recorded in this...
- `static VfxIdOf(string modId, string name) -> VfxId` — The `VfxId` of a copied game VFX (`ResourceCopies.VfxType`): uses the copy's configured GUID if recorded in this...
- `const VfxType = "keen::VfxResource" -> string` — Qualified type name of game VFX resources (`keen::VfxResource`).

## ResourceCopyBlock `1.0.0` — A mod's own changed copy of a game resource, made before the game reads its resources and served under a new GUID while leaving the original untouched.
- `AddComponents { get; init; } -> List<string>?` — Components of the game's types a template copy gets, zeroed.
- `Append { get; init; } -> Dictionary<string, ResourceListAppend>?` — List path to values added at its end.
- `Clear { get; init; } -> List<string>?` — List paths made empty, any element type.
- `CopyComponents { get; init; } -> Dictionary<string, Guid>?` — Component type name to the GUID of another template it is copied from, whole.
- `Guid { get; init; } -> Guid?` — Optional GUID for the copy.
- `OmitVfxLayers { get; init; } -> List<int>?` — Zero-based particle indices to leave out of a VFX copy after other edits.
- `Part { get; init; } -> int` — The part index; 0 for nearly every type.
- `Personal { get; init; } -> bool` — Declares every effect of this copy client-local.
- `Remove { get; init; } -> Dictionary<string, ResourceListRemove>?` — List path to the elements taken out of it, by member values or plain values.
- `RemoveComponents { get; init; } -> List<string>?` — A template's components to take out, by type name.
- `Replace { get; init; } -> Dictionary<string, ResourceListReplace>?` — List path to the values it holds afterwards, exactly.
- `Resource { get; init; } -> Guid` — The base game resource's GUID to copy from (read before any `resourcePatches` of this start run).
- `Set { get; init; } -> Dictionary<string, ResourceValue>` — Member path to value, using the same syntax and operations as `ResourcePatchBlock.Set`.
- `Type { get; init; } -> string` — The resource's qualified type name, such as `keen::VfxResource`.

## ResourceCopyInfo `1.0.0` — Read-back of one boot resource copy in this process (from `kiln.resource_copies` v1).
- `ResourceCopyInfo(string Mod, string Name, Guid Guid, Guid BaseResource, string Type, int Part, bool Personal, bool Served, bool AllFieldsFit, bool UsedFallback, bool ClientOnly, int Changes, int DataBytes, string? Warning = null, string? Error = null)`
- `AllFieldsFit { get; init; } -> bool` — True when every requested edit fit this game build (false when a field moved and the plain unmodified base was...
- `BaseResource { get; init; } -> Guid` — The base game resource GUID the copy was made from.
- `Changes { get; init; } -> int` — How many field writes or structural edits were applied to the copy (0 on plain copy or fallback).
- `ClientOnly { get; init; } -> bool` — True on a dedicated server for a client-only resource type (such as `keen::VfxResource`): recorded for read-back and...
- `DataBytes { get; init; } -> int` — For `keen::VfxResource`, the copy's `gpuResourceData` size in bytes counted in `kiln.vfx`'s effect data store; 0 for...
- `DisplayName { get; } -> string` — What players or logs call this copy, never null or empty.
- `Error { get; init; } -> string?` — Why serving failed (e.g. missing base or existing GUID collision), or null.
- `Guid { get; init; } -> Guid` — The GUID under which the copy is served.
- `Mod { get; init; } -> string` — The mod that defined the copy.
- `Name { get; init; } -> string` — The copy's name inside its mod.
- `Part { get; init; } -> int` — The part index (usually 0).
- `Personal { get; init; } -> bool` — Whether the copy was declared client-local.
- `QualifiedName { get; } -> string` — `mod:name`, as blocks and other mods name it.
- `Served { get; init; } -> bool` — True when the copy was served into `kiln.assets` in this process.
- `Type { get; init; } -> string` — The resource's qualified type name (e.g. `keen::VfxResource`).
- `UsedFallback { get; init; } -> bool` — True when a field moved or did not fit in this game build and Kiln served the plain unmodified base resource under...
- `Warning { get; init; } -> string?` — Why Kiln fell back to the unmodified base, or null.

## ResourceListAppend `0.2.7` — Values a resource patch adds to the end of a list (`ResourcePatchBlock.Append`).
- `AboveLast { get; init; } -> bool` — Only a value greater than the list's last (the last one added counts) is added: a sorted list stays sorted, and...
- `Values { get; init; } -> List<ResourceValue>` — The values, in order: numbers, bools or enum members' names (a change such as `ResourceValue.Times` is refused...

## ResourceListRemove `0.2.34` — Which elements a resource patch takes out of a list (`ResourcePatchBlock.Remove`): by their members' values, or by value.
- `Values { get; init; } -> List<ResourceValue>?` — In a list of numbers, bools or enum members: an element equal to one of these is taken out.
- `Where { get; init; } -> Dictionary<string, ResourceValue>?` — Member name to value: an element whose members all have these values is taken out (a list of structs, or of...

## ResourceListReplace `0.2.9` — The values a list holds after a resource patch (`ResourcePatchBlock.Replace`).
- `Values { get; init; } -> List<ResourceValue>` — The values, in order: numbers, bools or enum members' names (a change such as `ResourceValue.Times` is refused).

## ResourcePatchBlock `0.2.3` — Fields of one game resource, set before the game reads it.
- `AddComponents { get; init; } -> List<string>?` `0.2.7` — Components of the game's types a template gets (by type name, `"PickupItemZone"`), zeroed; one it has already stays...
- `Append { get; init; } -> Dictionary<string, ResourceListAppend>?` `0.2.7` — List path to values added at its end: a list of numbers, bools or enum members...
- `Clear { get; init; } -> List<string>?` `0.2.9` — List paths made empty, any element type (`"noBuildZones"`, `"resetPlayersOutOfBounds.playableAreas"`).
- `CopyComponents { get; init; } -> Dictionary<string, Guid>?` `0.2.9` — Component type name to the GUID of another template it is copied from, whole: its data with its lists, strings and...
- `Part { get; init; } -> int` — The part index; 0 for nearly every type.
- `Personal { get; init; } -> bool` `0.2.35` — Declares every effect of this document client-local.
- `Remove { get; init; } -> Dictionary<string, ResourceListRemove>?` `0.2.34` — List path to the elements taken out of it: those whose members have the values of `ResourceListRemove.Where` (a list...
- `RemoveComponents { get; init; } -> List<string>?` `0.2.7` — A template's components to take out, by type name (`"SpawnTime"`); one the template hasn't got is skipped.
- `Replace { get; init; } -> Dictionary<string, ResourceListReplace>?` `0.2.9` — List path to the values it holds afterwards, exactly: a list of numbers, bools or enum members, as long as the...
- `Resource { get; init; } -> Guid` — The resource's GUID.
- `Set { get; init; } -> Dictionary<string, ResourceValue>` — Member path to value.
- `Type { get; init; } -> string` — The resource's qualified type name, as `keen::BalancingTable`.

## ResourceValue `0.2.3` — What a resource patch writes into one field: a plain value, or a change of the game's own value (times `ResourceValue.Mul`, plus `ResourceValue.Add`, then held...
- `Add { get; init; } -> double?` — Then this is added.
- `static AtLeast(double min) -> ResourceValue` — The game's value, but at least `min`.
- `static AtMost(double max) -> ResourceValue` — The game's value, but at most `max`.
- `Equals(ResourceValue other) -> bool`
- `static implicit operator ResourceValue(bool value) -> ResourceValue` — The member is set to `value`.
- `static implicit operator ResourceValue(double value) -> ResourceValue` — The member is set to `value`.
- `static implicit operator ResourceValue(int value) -> ResourceValue` — The member is set to `value`.
- `static implicit operator ResourceValue(long value) -> ResourceValue` — The member is set to `value`.
- `static implicit operator ResourceValue(string name) -> ResourceValue` — The member is set to `name`: an enum member by its name or, since 0.2.0-dev.33.33, a reference by its GUID, a name...
- `LowerOnly { get; init; } -> bool` — The result is never above the game's value.
- `Max { get; init; } -> double?` — The result is at most this.
- `Min { get; init; } -> double?` — The result is at least this.
- `Mul { get; init; } -> double?` — The game's value is multiplied by this first.
- `static operator !=(ResourceValue left, ResourceValue right) -> bool`
- `static operator ==(ResourceValue left, ResourceValue right) -> bool`
- `static Plus(double amount) -> ResourceValue` — The game's value plus `amount`.
- `RaiseOnly { get; init; } -> bool` — The result is never below the game's value.
- `static Times(double factor) -> ResourceValue` — The game's value times `factor`.
- `Value { get; init; } -> object?` — The plain value: a number, a bool, or a string (an enum member's name, or a reference's GUID, name or `"none"`).

## Restore — Shorthands for `RestoreBlock`.
- `static Health(int n) -> RestoreBlock` — A `RestoreBlock` of `n` health.
- `static Mana(int n) -> RestoreBlock` — A `RestoreBlock` of `n` mana.
- `static Stamina(int n) -> RestoreBlock` — A `RestoreBlock` of `n` stamina.

## RestoreBlock — Mana, stamina and health given back.
- `Health { get; init; } -> int` — Health given back.
- `Mana { get; init; } -> int` — Mana given back.
- `static operator +(RestoreBlock a, RestoreBlock b) -> RestoreBlock` — Adds two restores kind by kind.
- `Stamina { get; init; } -> int` — Stamina given back.

## SoundBlock — A sound of the mod's own: one or more clips (a cue that picks one at random each time), how loud, and how far it carries.
- `Clips { get; init; } -> IReadOnlyList<string>` — Audio files in the mod's folder (WAV, FLAC, Ogg Vorbis, MP3): `["audio/frost_hum.wav"]`.
- `Loop { get; init; } -> bool?` — It plays until stopped, as a station's running sound or an ambience.
- `Normalize { get; init; } -> double?` — Its sources' level, as the cook sets it: the active RMS in dBFS (the game's effects sit near -23).
- `PitchRandomness { get; init; } -> double?` — How much each play's pitch varies (0..1 is known to work; higher values warn and are passed through).
- `Range { get; init; } -> double[]?` — Metres `[min, max]`: full volume within min, silent beyond max.
- `Scene { get; init; } -> string?` — The player's volume slider it follows: `Sfx`, `Music`, `Ui` or `Voice`.
- `Volume { get; init; } -> double?` — The cue's volume (0..1 is known to work; higher values warn and are passed through).

## SoundRef — A sound: a `SoundBlock` or a cue of this mod's cook recipe by name, `"other-mod:name"`, or a cue's GUID (`GameSounds.Guids`).
- `SoundRef()`
- `SoundRef(string Value)`
- `static implicit operator SoundRef(BlockHandle<SoundBlock> sound) -> SoundRef` — A `SoundBlock` of this mod, by its handle.
- `static implicit operator SoundRef(Guid guid) -> SoundRef` — A sound by a cue's GUID.
- `static implicit operator SoundRef(string value) -> SoundRef` — A sound by name: a cue of this mod's cook recipe, `"other-mod:name"`, or a cue's GUID as text.
- `Value { get; init; } -> string` — A cue's name or `"other-mod:name"`, or a cue's GUID as text.

## SpellBlock — A staff spell: an item in the stack per charge.
- `Bonus { get; init; } -> IDictionary<EquipBonus, double>?` `0.2.56` — What having it selected adds, as `WeaponStats.Bonus`: `{ [EquipBonus.MagicDamage] = 0.05 }`, with the game's tooltip...
- `Cast { get; init; } -> CastBlock` — How it is cast: animation, timing, costs.
- `Damage { get; init; } -> DamageBlock?` `0.2.56` — The kinds of damage a `SpellBlock.Like` spell's own hit deals (its power follows from `SpellBlock.Level`), when it...
- `Delivery { get; init; } -> IDeliveryBlock` — How it gets there, and what it does when it does.
- `Description { get; init; } -> string?` — What the spell does, as players read it on its item.
- `Eternal { get; init; } -> EternalSpell?` `0.2.56` — Its eternal twin: `<name>-eternal`, a spell that is never used up, has one item of its own (its rolled attributes...
- `Level { get; init; } -> int` — The spell's item level.
- `Like { get; init; } -> string?` `0.2.56` — The game spell it starts from, by item name (`"Ammo_T5_Spell_Fog_Beam_Channel_lvl30"`, a `GameItems` constant) or...
- `MaxCharges { get; init; } -> int` — Charges in one stack.
- `Name { get; init; } -> string` — The spell's name, as players read it on its item.
- `OnCast { get; init; } -> IReadOnlyList<EffectRef>?` — What happens to the caster the moment it leaves the staff.
- `Perks { get; init; } -> IReadOnlyList<PerkRef>?` `0.2.56` — Its enhancements, as `WeaponBlock.Perks`: a game perk by name or GUID, a `PerkBlock` of this mod, `none`.
- `Rarity { get; init; } -> Rarity?` `0.2.56` — Its rarity: the colour and how many enhancements it has (one more than the rank).
- `Recipe { get; init; } -> RecipeBlock?` — How it is crafted.
- `Texts { get; init; } -> IReadOnlyDictionary<string, ItemTexts>?` `0.2.71` — Texts per language, shown on its item in each player's game language...
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the item it makes: `Tweak = { { GameFields.Items.MaxStackSize, 5 } }`.
- `Was { get; init; } -> string?` — The name this block had before a rename.

## SpellHandle `0.2.56` — What `Spells.Define` (or `Blocks.Define` with a `SpellBlock`) made: the spell's item, as any block handle names it (`BlockHandle.Id` is its item id), and its eternal...
- `DisplayName { get; } -> string` — The spell's name as players read it on its item (`SpellBlock.Name`).
- `Eternal { get; } -> SpellItem?` — The eternal twin's item (`SpellBlock.Eternal`); null for a spell without one.

## SpellItem `0.2.56` — One item a spell made (its eternal twin): its GUID, the game's debug name, its registry id and the name players read.
- `SpellItem(Guid Guid, string GameName, string RegistryId, string DisplayName)`
- `DisplayName { get; init; } -> string` — Its name as players read it (`EternalSpell.Name`, by default "Eternal " and the spell's name).
- `GameName { get; init; } -> string` — The item's debug name in the game (`<mod>.<name>-eternal`): what an `ItemRef` takes.
- `Guid { get; init; } -> Guid` — The item's GUID.
- `Id { get; } -> uint` — The item's 32-bit id, as the game names it.
- `static implicit operator ItemRef(SpellItem item) -> ItemRef` — The item, for a recipe's or a loot table's `ItemRef`.
- `RegistryId { get; init; } -> string` — Its id in the items registry (`<mod>:<name>-eternal`).

## Spells `0.2.56` — Spells as one definition: `Spells.Define("ember", new SpellBlock { ... })` makes the spell's item, its cast, what it launches and what that does, its perks and...
- `static Define(string name, SpellBlock spell) -> SpellHandle` — Defines a spell as the calling mod's (see `SpellBlock`).

## Stat — A stat of a character: one of the game's attributes, and how a modifier of it applies.
- `Stat(string Key, Guid Attribute, bool Whole = false, bool Subtract = false)`
- `Attribute { get; init; } -> Guid` — The GUID of the game's attribute it changes (for an attribute no game data names, a stand-in with the same FNV-1a...
- `static readonly BackstabDamage -> Stat` `0.2.56` — Backstab damage (DamageModBackstab_Adder), as a share: 0.1 is 10 points more.
- `static readonly Block -> Stat` — Block, in whole points.
- `static readonly BowDamage -> Stat` `0.2.56` — Bow damage (WeaponCategoryDamageMod_Bow), as a share: 0.1 is 10% more.
- `static readonly Constitution -> Stat` — The constitution attribute, in whole points.
- `static readonly CritChance -> Stat` — Critical hit chance, as a share: 0.1 is 10% more.
- `static readonly CritChanceMagic -> Stat` `0.2.56` — Magical critical strike chance (CritChance_Adder_Magic), as a share: 0.05 is 5 points more on wand and staff hits.
- `static readonly CritChanceMelee -> Stat` `0.2.56` — Melee critical strike chance (CritChance_Adder_Melee), as a share: 0.05 is 5 points more on melee hits.
- `static readonly CritChanceRanged -> Stat` `0.2.56` — Ranged critical strike chance (CritChance_Adder_Ranged), as a share: 0.05 is 5 points more on bow hits.
- `static readonly CritDamage -> Stat` — Critical hit damage, as a share: 0.1 is 10% more.
- `static readonly CritDamageBonus -> Stat` `0.2.56` — Critical strike damage bonus (CritDamageMod_Adder, where the game's crit damage perks add), as a share: 0.1 is 10...
- `static readonly DaggerDamage -> Stat` `0.2.56` — Dagger damage (WeaponCategoryDamageMod_Dagger), as a share: 0.1 is 10% more.
- `static readonly DamageVsAncients -> Stat` `0.2.56` — Damage against the Ancients (DamageModAgainst_Faction_Ancients; the Attributes screen has no row for it), as a...
- `static readonly DamageVsDrak -> Stat` `0.2.56` — Damage against the Drak (DamageModAgainst_Faction_Drak), as a share: 0.1 is 10% more.
- `static readonly DamageVsFell -> Stat` `0.2.56` — Damage against the Fell (DamageModAgainst_Faction_Fogger), as a share: 0.1 is 10% more.
- `static readonly DamageVsFlying -> Stat` `0.2.56` — Damage against flying enemies (DamageModAgainst_Flying), as a share: 0.1 is 10% more.
- `static readonly DamageVsHollow -> Stat` `0.2.56` — Damage against the Hollow (DamageModAgainst_Faction_Skeleton), as a share: 0.1 is 10% more.
- `static readonly DamageVsMagical -> Stat` `0.2.56` — Damage against magical enemies (DamageModAgainst_Mage), as a share: 0.1 is 10% more.
- `static readonly DamageVsMelee -> Stat` `0.2.56` — Damage against melee enemies (DamageModAgainst_Melee), as a share: 0.1 is 10% more.
- `static readonly DamageVsRanged -> Stat` `0.2.56` — Damage against ranged enemies (DamageModAgainst_Ranged), as a share: 0.1 is 10% more.
- `static readonly DamageVsScavenger -> Stat` `0.2.56` — Damage against Scavengers (DamageModAgainst_Faction_Scavenger), as a share: 0.1 is 10% more.
- `static readonly DamageVsVukah -> Stat` `0.2.56` — Damage against the Vukah (DamageModAgainst_Faction_Vukah), as a share: 0.1 is 10% more.
- `static readonly DamageVsWildlife -> Stat` `0.2.56` — Damage against wildlife (DamageModAgainst_Faction_Wildlife_Wildbeast), as a share: 0.1 is 10% more.
- `static readonly Dexterity -> Stat` — The dexterity attribute, in whole points.
- `DisplayChange(double value) -> string` `0.2.56` — A change of this stat as a tooltip writes it, by its attribute's `AttributeFormat` and the stat's kind: "+5"...
- `DisplayName { get; } -> string` `0.2.56` — The stat's name in a tooltip, never null or empty: its attribute's `AttributeId.DisplayName` ("Melee Critical Strike...
- `static readonly DrawTime -> Stat` `0.2.56` — Bow draw time (RangedCombat_Arrow_ChargeDurationMod), as a share: -0.2 draws 20% faster.
- `static readonly Endurance -> Stat` — The endurance attribute, in whole points.
- `static readonly GreatswordDamage -> Stat` `0.2.56` — Greatsword damage (WeaponCategoryDamageMod_GreatSword), as a share: 0.1 is 10% more.
- `static readonly Healing -> Stat` — Healing, as a share: 0.1 is 10% more.
- `static HealingReceived { get; } -> Stat` `0.2.56` — Healing received, as a share: 0.25 is a quarter more, -0.5 half, -1 none, on the heals its holder receives (healing...
- `static readonly HealthRegen -> Stat` — Health regeneration, in whole points.
- `static readonly HealthRegenDelay -> Stat` `0.2.56` — The delay before health regenerates (Health_RechargeTimeout), in whole milliseconds (the player's is 500).
- `Id { get; } -> AttributeId` `0.2.56` — The game's attribute this stat changes (FNV-1a of `Stat.Attribute`): its catalog record, display name and format are...
- `static readonly Intelligence -> Stat` — The intelligence attribute, in whole points.
- `Key { get; init; } -> string` — The name JSON gives this stat (`"max-health"`).
- `Kind { get; } -> StatKind` `0.2.56` — How a modifier applies: `StatKind.Points` when `Stat.Whole`, `StatKind.Resist` when `Stat.Subtract`, else...
- `static readonly MagicalArmor -> Stat` — Magical armour, in whole points.
- `static readonly MagicDamage -> Stat` — Magic damage, as a share: 0.1 is 10% more.
- `static readonly ManaCost -> Stat` `0.2.56` — Mana cost (ManaCostMod), as a share: -0.1 makes spells 10% cheaper.
- `static readonly ManaRegen -> Stat` — Mana regeneration, in whole points.
- `static readonly ManaRegenDelay -> Stat` `0.2.56` — The delay before mana regenerates (Mana_RechargeTimeout), in whole milliseconds: -200 starts it 0.2 s sooner (the...
- `static readonly MaxHealth -> Stat` — Maximum health, in whole points.
- `static readonly MaxMana -> Stat` — Maximum mana, in whole points.
- `static readonly MaxOxygen -> Stat` — Maximum oxygen (Oxygen_MaxAdder), in whole seconds.
- `static readonly MaxStamina -> Stat` — Maximum stamina, in whole points.
- `static readonly MeleeDamage -> Stat` — Melee damage, as a share: 0.1 is 10% more.
- `static readonly MercilessDamage -> Stat` `0.2.56` — Merciless attack damage (DamageModMerciless_Adder), as a share: 1 is 100 points more on top of the base 600%.
- `static readonly MoveSpeed -> Stat` — Movement speed, as a share: 0.1 is 10% more, -0.5 is half.
- `static Of(AttributeId attribute) -> Stat` `0.2.56` — Any of the game's attributes as a stat, with the kind its value type asks for: `StatKind.Resist` for a...
- `static Of(AttributeId attribute, StatKind kind) -> Stat` `0.2.56` — Any of the game's attributes as a stat of the given kind (a premade of the same attribute and kind when there is one).
- `static Of(ModAttribute attribute, ModAttributeSlot slot = ModAttributeSlot.Value) -> Stat` `0.2.56` — A mod's own attribute as a stat (`Attributes.Define`): a perk, a status, a talent, an affix or a skill node that...
- `static readonly OneHandedDamage -> Stat` `0.2.56` — One-handed melee damage: axes, clubs and swords (WeaponCategoryDamageMod_Single), as a share: 0.1 is 10% more.
- `static readonly Parry -> Stat` — Parry power's base (ParryProficiency_Base), added as a flat amount: 0.1 is 0.1 more power on top of a weapon's 0.7...
- `static readonly ParryBase -> Stat` `0.2.56` — Parry power's base (ParryProficiency_Base, where a weapon's or shield's own parry power goes: 0.7 on two-handed...
- `static readonly ParryPower -> Stat` `0.2.56` — Parry power as a share (ParryProficiency_Multiplier, the Power Parry skill's): 0.1 is 10% more of the weapon's or...
- `static readonly PhysicalArmor -> Stat` — Physical armour, in whole points.
- `static readonly RangedDamage -> Stat` — Ranged damage, as a share: 0.1 is 10% more.
- `static readonly ResistBlunt -> Stat` — Resistance to blunt damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ResistCut -> Stat` — Resistance to cut damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ResistFire -> Stat` — Resistance to fire damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ResistIce -> Stat` — Resistance to ice damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ResistLightning -> Stat` — Resistance to lightning damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ResistMagical -> Stat` — Resistance to magical damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ResistPhysical -> Stat` — Resistance to physical damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ResistPierce -> Stat` — Resistance to pierce damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ResistPoison -> Stat` — Resistance to poison damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ResistShroud -> Stat` — Resistance to shroud damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).
- `static readonly ShroudTime -> Stat` — Time in the Shroud (FogResistance_MaxAdder), in whole seconds.
- `static readonly SkillshotDamage -> Stat` `0.2.56` — Skillshot damage, hits on weak points (DamageModSkillShot_Adder), as a share: 0.1 is 10 points more.
- `static readonly SneakDamage -> Stat` `0.2.56` — Sneak attack damage (DamageModSneak_Adder), as a share: 1 is 100 points more on top of the base 1000%.
- `static readonly SpellChargeTime -> Stat` `0.2.56` — Spell charge time (RangedCombat_Spell_ChargeDurationMod), as a share: -0.2 charges 20% faster.
- `static readonly Spirit -> Stat` — The spirit attribute, in whole points.
- `static readonly SprintSpeed -> Stat` — Sprint speed (Movement_Sprint), in metres per second, added: 0.1 is 0.1 m/s, about 1% of the player's 8 m/s.
- `static readonly SprintSpeedMetersPerSecond -> Stat` `0.2.56` — Sprint speed in metres per second (Movement_Sprint), added: 0.8 is 0.8 m/s faster, about 10% of the player's 8 m/s.
- `static readonly StaffDamage -> Stat` `0.2.56` — Staff damage (WeaponCategoryDamageMod_Staff), as a share: 0.1 is 10% more.
- `static readonly Stagger -> Stat` `0.2.56` — Stagger with every attack (StaminaDamageMod), as a share: 0.1 is 10% more damage to the enemy's stamina.
- `static readonly StaggerMagic -> Stat` `0.2.56` — Stagger with magic attacks (StaminaDamageMod_Magic), as a share: 0.1 is 10% more.
- `static readonly StaggerMelee -> Stat` `0.2.56` — Stagger with melee attacks (StaminaDamageMod_Melee, the Heavy Handed skill's), as a share: 0.1 is 10% more.
- `static readonly StaggerRanged -> Stat` `0.2.56` — Stagger with ranged attacks (StaminaDamageMod_Range), as a share: 0.1 is 10% more.
- `static readonly StaminaRegen -> Stat` — Stamina regeneration, in whole points.
- `static readonly StaminaRegenDelay -> Stat` `0.2.56` — The delay before stamina regenerates (Stamina_RechargeTimeout), in whole milliseconds (the player's is 500).
- `static readonly StaminaUseClimb -> Stat` — Stamina used for climbing, as a share: -0.1 is 10% less.
- `static readonly StaminaUseGlide -> Stat` — Stamina used for gliding, as a share: -0.1 is 10% less.
- `static readonly StaminaUseSprint -> Stat` — Stamina used for sprinting, as a share: -0.1 is 10% less.
- `static readonly Strength -> Stat` — The strength attribute, in whole points.
- `Subtract { get; init; } -> bool` — True: the game applies a modifier as a subtraction, as the resistances do (0.25 takes a quarter of that damage away).
- `static readonly ThrowingDamage -> Stat` `0.2.56` — Damage with thrown explosives (WeaponCategoryDamageMod_Throwable), as a share: 0.1 is 10% more.
- `static readonly TwoHandedDamage -> Stat` `0.2.56` — Two-handed melee damage: axes, clubs and hammers (WeaponCategoryDamageMod_TwoHand), as a share: 0.1 is 10% more.
- `static readonly UnarmedDamage -> Stat` `0.2.56` — Unarmed damage (WeaponCategoryDamageMod_Unarmed), as a share: 0.1 is 10% more.
- `static readonly WandDamage -> Stat` `0.2.56` — Wand damage (WeaponCategoryDamageMod_Wand), as a share: 0.1 is 10% more.
- `Whole { get; init; } -> bool` — True: whole points (strength, maximum health, armour), so a modifier takes whole numbers.

## StatKind `0.2.56` — How a modifier of a `Stat` is applied (`Stat.Of`).
enum: Points, Share, Resist

## StatusApply — A status to apply: the status, and optionally for how long.
- `static implicit operator StatusApply(BlockHandle<StatusBlock> status) -> StatusApply` — The status that `Blocks.Define` returned, for its own `StatusBlock.Seconds`.
- `static implicit operator StatusApply(StatusBlock status) -> StatusApply` — The status, written inline, for its own `StatusBlock.Seconds`.
- `static implicit operator StatusApply(StatusRef status) -> StatusApply` — The status, for its own `StatusBlock.Seconds`.
- `static implicit operator StatusApply(string status) -> StatusApply` — A status by block name, for its own `StatusBlock.Seconds`.
- `Seconds { get; init; } -> double?` — Seconds.
- `Status { get; init; } -> StatusRef` — The status to put on.

## StatusBlock — A buff or debuff: its own block, made of effects.
- `Absorbs { get; init; } -> AbsorbBlock?` `0.2.56` — A shield: damage whoever has it takes is taken from this pool first, until it is used up or the status ends.
- `BreakOnAction { get; init; } -> bool` `0.2.56` — The status ends early when whoever has it acts: a player attacks, casts or uses an item (the game's primary, heavy...
- `Controls { get; init; } -> StatusControl` `0.2.56` — What it stops whoever has it doing: `StatusControl.Root` (no moving) or `StatusControl.Stun` (a creature stands and...
- `Description { get; init; } -> string?` — What the status does, as players read it.
- `Icon { get; init; } -> string?` — The icon, when it is not the look's: a `GameBuffs` constant, whose icon it takes, or a PNG in the mod's folder...
- `Invisible { get; init; } -> bool` `0.2.56` — A player who has it is invisible while it lasts: the game's own invisibility (`Players.SetInvisible`), so every...
- `InvisibleOutline { get; init; } -> string?` `1.0.0` — With `StatusBlock.Invisible`, outline the player on their own screen only.
- `Kind { get; init; } -> StatusKind` — Whether it is a buff or a debuff: the slot it takes in the buff bar, and the look it gets when `StatusBlock.Look`...
- `Look { get; init; } -> StatusLook?` — What it looks like: its icon and body effect.
- `Modifies { get; init; } -> IDictionary<Stat, double>` — Stats changed on whoever has it, for as long as they have it: `Modifies = { [Stat.MoveSpeed] = -0.5 }` is half speed.
- `Name { get; init; } -> string` — The status's name, as players read it in the buff bar.
- `OnApply { get; init; } -> IReadOnlyList<EffectRef>?` — Runs on whoever has it when it starts.
- `OnExpire { get; init; } -> IReadOnlyList<EffectRef>?` — Runs on whoever has it when it ends.
- `OnHitDealt { get; init; } -> HitsDealtBlock?` `0.2.56` — Runs on what whoever has it hits: the next `HitsDealtBlock.Hits` hits they deal (every hit when it says none), of...
- `OnTick { get; init; } -> IReadOnlyList<EffectRef>?` — Runs on whoever has it every `StatusBlock.TickEvery` seconds.
- `Refreshes { get; init; } -> bool` — Applied again while it runs: the timer starts over (true), or the new one replaces the old (false).
- `Screen { get; init; } -> ScreenRef?` — A full-screen effect on the screen of the player who has it, from when it starts until it ends, then by its fade out.
- `Seconds { get; init; } -> double` — Seconds it lasts unless whoever applies it says otherwise.
- `Shelter { get; init; } -> bool` `0.2.56` — A player who has it is no one's target while it lasts: `Combat.Shelter` (enemies lose track of them and pick another...
- `StunDiminish { get; init; } -> StunDiminish?` `0.2.56` — With `StatusBlock.Controls` = stun: each stun a creature gets within `StunDiminish.Window` seconds of its earlier...
- `StunImmune { get; init; } -> StunImmunity` `0.2.56` — With `StatusBlock.Controls` = stun: who shrugs it off.
- `StunPlayers { get; init; } -> bool?` `1.0.0` — With `StatusBlock.Controls` = stun: whether the stun also holds a player's actions.
- `Tags { get; init; } -> IReadOnlyList<BuffTag>?` `0.2.56` — What kind of status it is (`BuffTag`: `"poison"`, `"frost"`, a mod's own): what `BuffTags.Of` answers for it, and...
- `Texts { get; init; } -> IReadOnlyDictionary<string, ItemTexts>?` `0.2.71` — Texts per language, shown in the buff bar in each player's game language...
- `TickEvery { get; init; } -> double` — Seconds between runs of `StatusBlock.OnTick`.
- `Tweak { get; init; } -> FieldValues` — Game fields this block does not cover, set on the buff it makes: `Tweak = { { GameFields.Buffs.HideInUi, true } }`.
- `Vfx { get; init; } -> VfxRef?` — A VFX on whoever has it, for as long as they have it.
- `Was { get; init; } -> string?` — The name this block had before a rename.
- `While { get; init; } -> PlayerStateRef?` — A player has it for as long as they are in this state: any of the game's, `PlayerStateId.Gliding`, in JSON a name...

## StatusControl `0.2.56` — What a status stops its holder doing (`StatusBlock.Controls`).
enum: None, Root, Stun

## StatusKind — Whether a status is a buff or a debuff.
enum: Debuff, Buff

## StatusLook — What a status looks like.
- `StatusLook(string Key, string Starter)`
- `Body { get; init; } -> VfxRef?` — What shows on the body, when the starter's own isn't it: a game VFX on a slot.
- `static readonly Fire -> StatusLook` — The game's Burning on enemies: its flame icon, and the flames the game puts on the chest of what burns.
- `static readonly Frost -> StatusLook` — The frost slow's icon (a snail) and body effect.
- `Key { get; init; } -> string` — The name JSON gives this look.
- `static readonly Poison -> StatusLook` — The poison icon and body effect.
- `Starter { get; init; } -> string` — The game's own status it is made from, by name or `0x` id: it supplies the icon and body effect.

## StatusRef — A status: inline, from `Blocks.Define`, or by name.
- `static implicit operator StatusRef(BlockHandle<StatusBlock> handle) -> StatusRef` — The status that `Blocks.Define` returned: the reference keeps the block and its `mod:name`.
- `static implicit operator StatusRef(StatusBlock block) -> StatusRef` — A status written in place.
- `static implicit operator StatusRef(string name) -> StatusRef` — A status by name: a block of this mod, or `"other-mod:name"` for another mod's.
- `Inline { get; } -> StatusBlock?` — The status itself, when the reference was made from a block or a handle.
- `Name { get; } -> string?` — The status's name: `mod:name` when made from a handle.

## StunDiminish `0.2.56` — Diminishing returns on a stun (`StatusBlock.StunDiminish`): `"stunDiminish": { "window": 15, "factor": 0.5 }`.
- `Factor { get; init; } -> double` — How long each stun lasts against the one before, from 0 (immune after the first, until the window has passed) to...
- `Window { get; init; } -> double` — Seconds a stun counts against the next ones, from when it started.

## StunImmunity `0.2.56` — Who a stun does not hold (`StatusBlock.StunImmune`).
enum: None, Boss, Elite

## TeleportBlock `0.2.56` — A teleport (`EffectBlock.Teleport`): the effect's target, or with `EffectBlock.On` = caster the caster, is moved by the game's own teleport (as fast travel moves a...
- `FindGround { get; init; } -> GroundSearch` — How it finds its footing (since 0.2.0-dev.32.37, teleport-blink): `GroundSearch.Below` (the default; JSON `"below"`...
- `MaxGroundOffset { get; init; } -> float` — Metres, 0 to 100 (default 10): how far below `GroundSearch.Below` looks.
- `Point { get; init; } -> WorldPosition?` — With `TeleportBlock.To` = `TeleportTo.Point`: the world point, in metres (finite numbers).
- `Sight { get; init; } -> LineOfSight?` — What counts as in the way from the target's chest to the destination (`Queries.LineOfSightBetween`)...
- `StopShort { get; init; } -> bool` — True (the default): with something in the way, the move stops 0.6 m short of it (refused only when that leaves less...
- `To { get; init; } -> TeleportTo` — Where to: the caster's aim (the default), the effect's place, where the target respawns, or a fixed...

## TeleportTo `0.2.56` — Where a `TeleportBlock` moves its target to.
enum: Aim, Place, Respawn, Point

## TemplateRef — Something to spawn: a `GameTemplates` constant, or a template's GUID.
- `TemplateRef()`
- `TemplateRef(string Value)`
- `static implicit operator TemplateRef(Guid guid) -> TemplateRef` — A template by its GUID.
- `static implicit operator TemplateRef(string value) -> TemplateRef` — A template by name: a `GameTemplates` constant, or a template's GUID as text.
- `Value { get; init; } -> string` — A `GameTemplates` constant, or a template's GUID as text.

## UiCommandCode `0.2.17` — Why a request to the server ended as it did.
enum: None, PermissionDenied, ParseFailure, CanceledByCommandEvent, QueueFull, RateLimited, ExpiredBeforeStart, CanceledBeforeStart, TooLateToCancel, AssociationChanged, HandlerFailure, RunningTimeout, ReplayExpired, ProtocolConflict, UnknownRequest, CanceledBeforeSend, CanceledAfterStart, TimedOutUnknown

## UiCommandCompletedEvent `0.2.17` — A wait of `BlockUi.ExecuteOnServer` (or of a block's server command) ended: exactly one per request.
- `Result { get; } -> UiCommandResult` — What the wait ended with (the same result its task returned).

## UiCommandOutcome `0.2.17` — Whether a command ran, as far as this game can know.
enum: NotSent, NotStarted, Completed, Unknown

## UiCommandResult `0.2.17` — A request's outcome or state.
- `UiCommandResult(bool Ok, string? Reason, IReadOnlyList<string> Output, ulong RequestId, string Nonce, UiCommandState State, UiCommandOutcome Outcome, UiCommandCode Code, bool Truncated)`
- `Code { get; init; } -> UiCommandCode` — Why it ended as it did.
- `Nonce { get; init; } -> string` — The connection's challenge the request was sent under (for `BlockUi.CommandStatus`).
- `Ok { get; init; } -> bool` — The command ran and succeeded.
- `Outcome { get; init; } -> UiCommandOutcome` — Whether it ran, as far as this game can know.
- `Output { get; init; } -> IReadOnlyList<string>` — What the command answered, at most 16 lines and 4096 bytes.
- `Reason { get; init; } -> string?` — Why not, in plain words (the command's own error text where it gave one); null when `Ok`.
- `RequestId { get; init; } -> ulong` — The request's id on its connection; 0 when nothing was sent.
- `State { get; init; } -> UiCommandState` — Where the request stands.
- `Truncated { get; init; } -> bool` — The server cut `Output` to fit.

## UiCommandState `0.2.17` — Where a request to the server stands.
enum: Queued, Started, RunningOverBudget, Final

## UiCommandStatusChangedEvent `0.2.17` — News of a request from the server: it was queued, started, ran over its budget, or ended (also after its wait ended: a late final answer).
- `Nonce { get; } -> string` — The connection's challenge the request was sent under.
- `RequestId { get; } -> ulong` — The request's id.
- `Result { get; } -> UiCommandResult?` — The final result once `UiCommandStatusChangedEvent.State` is `UiCommandState.Final`; null before.
- `State { get; } -> UiCommandState` — Its state now.

## UiCommandTarget `0.2.17` — Where a command of a button or a key runs (`UiAction.CommandTarget`).
enum: Local, Server

## UiWorldSnapshotChangedEvent `0.2.17` — A new publication of live game values (`BlockUi.ReadWorld`) is there.
- `NewSnapshot { get; } -> UiWorldSnapshot` — The new publication.
- `OldPublication { get; } -> ulong` — The publication this subscriber's feed saw before (0 for the first one).

## VfxRef — A VFX and where it shows: the slot on every field that shows one (`EffectBlock.Vfx`, `CastBlock.Vfx`, `ProjectileBlock.Vfx`, `StatusBlock.Vfx`, `AreaBlock.Vfx`, an...
- `VfxRef(string name)` — A VFX by name: a `VfxBlock` of this mod, `"other-mod:name"` for another mod's, or `"game:name"` for one of the...
- `Attach { get; init; } -> bool` — Follows the slot while it plays (true), or stays where it started (false).
- `static Game(string name) -> VfxRef` — One of the game's VFX, by its catalog name (`GameVfx`).
- `static implicit operator VfxRef(BlockHandle handle) -> VfxRef` — The VFX block that `Blocks.Define` returned, by its `mod:name`.
- `static implicit operator VfxRef(string name) -> VfxRef` — A VFX by name, as `Kiln.VfxRef` takes it.
- `Loop { get; init; } -> bool` `0.2.56` — On a zone (`ZoneBlock.Vfx`): it plays again each time it ends, until the zone does: a ring that fades after 1 s, a...
- `Name { get; init; } -> string` — The block's name, `"mod:name"`, or `"game:name"`.
- `Offset { get; init; } -> Vector3` — Metres from the slot, in the slot's own axes.
- `Parameters { get; init; } -> Dictionary<string, VfxValue>?` — Named parameters.
- `Seconds { get; init; } -> double?` — On an effect, how long it plays.
- `Size { get; init; } -> float?` `0.2.56` — How big it draws: a Kiln VFX's `size` factor, a game VFX's size parameter (`VfxLayout.SizeParameter`...
- `Slot { get; init; } -> VfxSlot?` — Where on the body it shows, where there is a body.
- `Tint { get; init; } -> string?` `0.2.56` — A colour (`"#rrggbb"` or `"#rrggbbaa"`) for the VFX: a Kiln VFX's `color`, a game VFX's colour parameter...

## VfxSlot — A place on a body: the game's attachment slots.
enum: Root, Head, Chest, LeftHand, RightHand, Feet, Weapon

## VillagerCombatBlock `0.2.30` — Which of the game's villagers can fight in this start: their templates get a combat body before the game starts (the enemy brain of a tuning premade, health, hit...
- `Brain { get; init; } -> string` — The tuning premade his enemy brain comes from (`AIs`): `"companion"` (the default: the game's own player-ally...
- `Styles { get; init; } -> IReadOnlyList<VillagerFightStyle>` — The move sets his graph gets (kiln.playeranim's villager merge); a fight order picks one of them.
- `Villagers { get; init; } -> IReadOnlyList<string>` — The villagers, by creatures registry id: `"game:"` and the template's name in lower case...

## WaterPatches `0.2.63` — Shared water settings for `Mod.OnBoot`.
- `static ChargeAmount(Guid table, int units) -> ResourcePatchBlock` — Change the number of container units per charge.
- `static Dispenser(Guid template, uint sourceVolume) -> ResourcePatchBlock` — Set the source volume per simulation update on a dispenser template.
- `static Drain(Guid template, uint drainVolume) -> ResourcePatchBlock` — Set the volume removed per simulation update on a drain template.
- `static Materials(Guid world, IReadOnlyDictionary<byte, WaterBehaviour> changes) -> ResourcePatchBlock` — Change how the selected voxel material ids interact with water.
