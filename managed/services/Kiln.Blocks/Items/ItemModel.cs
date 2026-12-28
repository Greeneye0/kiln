// SPDX-License-Identifier: MIT
// The item blocks: what a mod author writes for things that go in a bag, a hand, or on the body. C# records, and the same shape in
// blocks/*.json. No base to name and no GUIDs: a hidden starter comes from the block's kind, class or slot. A part (a look, stats, a class,
// a slot, an on-hit) is a block of its own: inline, from Blocks.Define, or by name. A premade such as WeaponClass.Sword is a plain instance.
// docs/kiln/modding/item-blocks.md.
using System.Collections;
using System.Text.Json.Serialization;

namespace Kiln;

// ------------------------------------------------------------------------------------------------------ parts -----

/// <summary>A part of a block: inline, from <see cref="Blocks.Define{T}"/>, a premade's key, or a block's name.</summary>
[JsonConverter(typeof(PartRefConverterFactory))]
public sealed class PartRef<T> where T : class, IBlock
{
    internal PartRef(T? inline, string? name) { Inline = inline; Name = name; }
    /// <summary>The part itself, when the reference holds one: written in place, or made from a handle. Null when it is a name only.</summary>
    public T? Inline { get; }
    /// <summary>The part's name: <c>mod:name</c> when made from a handle. Null when it was written in place.</summary>
    public string? Name { get; }
    /// <summary>A part written in place.</summary>
    public static implicit operator PartRef<T>(T block) => new(block, null);
    /// <summary>The part that <see cref="Blocks.Define{T}"/> returned.</summary>
    public static implicit operator PartRef<T>(BlockHandle<T> handle) => new(handle.Block, handle.ToString());
    /// <summary>A part by name: a premade's key, or a block's name.</summary>
    public static implicit operator PartRef<T>(string name) => new(null, name);
}

/// <summary>What an item looks like. Empty: its starter's look.</summary>
public sealed record VisualBlock : IBlock
{
    /// <summary>A game item, or an item of this mod, whose whole look this item takes: held or worn model, dropped model, collection model and icon.
    /// Since 1.0 a glider that is like another glider also has that glider's wing.</summary>
    public ItemRef? Like { get; init; }
    /// <summary>The model alone: <c>item:&lt;name&gt;</c>, or the GUID of a model your <c>assets/assets.json</c> serves (then <c>clients: mod</c>).</summary>
    /// <remarks>A consumable (a potion, food) has no held model: with a GUID here and a <see cref="Carry"/> this model is also what a player holds
    /// in the right hand (since 0.2.0-dev.33.28). Every other item keeps the held model of the game item it starts from, so a model alone shows on
    /// the ground only. So does a glider's: its wing is <see cref="Animated"/>.</remarks>
    [ClientsModWhen(WornLook.OwnModel)]
    public string? Model { get; init; }
    /// <summary>How the item is carried: the pose a player takes with it, as with the game's weapons of that family (<c>"carry": "GreatSword"</c>).
    /// It sets the item's <c>equipment.primaryAnimationSet</c>. Unset: the starter's. On a consumable with a <see cref="Model"/> of the mod's own it
    /// also puts that model into the hand (<c>"None"</c> holds it plainly). Since 0.2.0-dev.33.28.</summary>
    public CarryStyle? Carry { get; init; }
    /// <summary>The icon alone: <c>item:&lt;name&gt;</c>, or a PNG in the mod's folder. A PNG is never sent to players and asks nothing more of them: with
    /// <c>clients: kiln</c>, a player who has the mod sees the PNG, and a player who hasn't gets the item with <see cref="Like"/>'s icon, or its starter's
    /// without one.</summary>
    public string? Icon { get; init; }
    /// <summary>A game item, or an item of this mod, whose model this item shows lying on the ground. Unset: a <see cref="Model"/> of
    /// the mod's own (a GUID) lies on the ground as itself; an <c>item:</c> model or <see cref="Like"/> lies there as that item does.</summary>
    public ItemRef? Dropped { get; init; }
    /// <summary><c>#rrggbb</c>: the colour of the parts the game lets you tint. A client check: nothing here draws it.</summary>
    public string? Tint { get; init; }
    /// <summary>A VFX on the held model or a placed prop or station. Since 1.0 the model follows its starter's hand or arm.
    /// Both daggers carry the effect unless <see cref="VfxRef.Slot"/> selects the left or right hand. Set <see cref="VfxRef.Offset"/>
    /// to zero for the origin, or omit it to keep the template's offset (0.8 m along local Y on a rigid item).
    /// Since 1.0 each lit model takes the effect's tint, size and named parameters. For worn armor use <c>look.vfx</c>.
    /// Armor loads without this held effect and warns once. On timed stations this ignores
    /// the crafting toggle. On a glider it is on the wing, at the model's origin, while the player glides (since 1.0). Choose one of this effect, <see cref="PropBlock.Light"/> or <see cref="RunningBlock.Vfx"/>. A VFX of what happens goes on that: an on-hit, a status, an effect.</summary>
    [ClientsModWhen(VfxRef.OwnName)]
    public VfxRef? Vfx { get; init; }
    /// <summary>A model with moving parts: a skinned model of the mod's own and the graph that moves it. Then <c>clients: mod</c>.
    /// <para>On an item for the hand (capability <c>blocks.animated_held</c>): the item holds it in the hand its class is held in, with <see cref="Vfx"/> on it;
    /// <see cref="Model"/> is set on the item as for any look and stands in where the moving model is not cooked; the icon and the dropped model are
    /// <see cref="Icon"/> and <see cref="Dropped"/>, as for any look.</para>
    /// <para>On a glider (since 1.0, the same capability): its wing. Leave <see cref="AnimatedModel.Graph"/> out and the wing moves as the game's first glider does; the
    /// model is then made on that glider's skeleton. Where the model is not cooked the game's wing shows.</para>
    /// <para>On a <see cref="ContainerBlock"/> or a <see cref="DoorBlock"/> (capability <c>blocks.animated_furniture</c>): its lid opens or it swings, when the game
    /// opens it. The graph is a <c>graph</c> step with <c>furniture</c>; <see cref="Model"/> is only the picture of the item and the ghost while it is placed. Where
    /// the model and the graph do not go together it looks and moves as the game's chest or door it starts from, and the log says why. Other placed things refuse it.</para></summary>
    [RequiresCapability("blocks.animated_held"), RequiresCapability("blocks.animated_furniture")]
    public AnimatedModel? Animated { get; init; }
}

/// <summary>A model that moves, for the hand, a glider's wing, a chest or a door: the skinned model and the graph, each a GUID or the name of the <c>model</c> or <c>graph</c> step of <c>assets/cook.json</c> that makes
/// it (the cook derives the GUID from the mod and that name). Daggers are held in both hands: <see cref="LeftModel"/> and <see cref="LeftGraph"/> are the left one's.</summary>
public sealed record AnimatedModel
{
    /// <summary>The skinned model: a GUID, or the name of its <c>model</c> step.</summary>
    [ClientsModWhen(".")]
    public string? Model { get; init; }
    /// <summary>The graph that plays its clip: a GUID, or the name of its <c>graph</c> step. A glider's wing can leave it out: it then moves as the game's first glider.</summary>
    [ClientsModWhen(".")]
    public string? Graph { get; init; }
    /// <summary>Daggers only: the left hand's model. Null: the left hand holds <see cref="Model"/> too.</summary>
    public string? LeftModel { get; init; }
    /// <summary>Daggers only: the left hand's graph. Null: <see cref="Graph"/>.</summary>
    public string? LeftGraph { get; init; }
    /// <summary>Its name for people, never null or empty: <see cref="Model"/> as written, else "Animated model".</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Model) ? "Animated model" : Model;
}

/// <summary>What an item does to what its wearer hits. A list of effects works wherever this is asked for: <c>OnHit = [burst]</c>.</summary>
public sealed record OnHitBlock : IBlock
{
    /// <summary>What each hit does.</summary>
    public IReadOnlyList<EffectRef> Effects { get; init; } = [];
    /// <summary>A VFX where a hit lands, as an effect with only a <see cref="EffectBlock.Vfx"/> would show it.</summary>
    [ClientsModWhen(VfxRef.OwnName)]
    public VfxRef? Vfx { get; init; }
    /// <summary>Which targets count: everything (<see cref="TriggerTargets.All"/>, the default), creatures and players only
    /// (<see cref="TriggerTargets.Creatures"/>), or objects only (<see cref="TriggerTargets.Objects"/>). Creatures and
    /// players are identified by the game's <c>Movement</c> component. Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TriggerTargets Targets { get; init; } = TriggerTargets.All;
}

/// <summary>Effects on a hit: <c>[burst]</c>, an <see cref="OnHitBlock"/> inline or from <see cref="Blocks.Define{T}"/>, or a block's name.</summary>
[JsonConverter(typeof(HitsRefConverter))]
public sealed class HitsRef : IEnumerable<EffectRef>
{
    private readonly List<EffectRef> _list = new();
    /// <summary>An empty list. Effects are added with <see cref="Add"/>.</summary>
    public HitsRef() { }
    internal HitsRef(PartRef<OnHitBlock> part) => Part = part;
    /// <summary>The on-hit block this names, when it is not a plain list.</summary>
    public PartRef<OnHitBlock>? Part { get; }
    /// <summary>The list form: <c>OnHit = [burst, other]</c>.</summary>
    public void Add(EffectRef effect) => _list.Add(effect);
    /// <summary>The number of effects in the list form.</summary>
    public int Count => _list.Count;
    /// <summary>The effects of the list form, in order.</summary>
    public IEnumerator<EffectRef> GetEnumerator() => _list.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    /// <summary>An on-hit block written in place.</summary>
    public static implicit operator HitsRef(OnHitBlock block) => new(block);
    /// <summary>The on-hit block that <see cref="Blocks.Define{T}"/> returned.</summary>
    public static implicit operator HitsRef(BlockHandle<OnHitBlock> handle) => new(handle);
    /// <summary>An on-hit block by name.</summary>
    public static implicit operator HitsRef(string name) => new((PartRef<OnHitBlock>)name);
}

/// <summary>A perk in an enhancement slot: a game perk's name or GUID (<c>GamePerks</c>), <c>item:&lt;name&gt;</c> (that item's perk in the same slot),
/// or <c>none</c>, or a <see cref="PerkBlock"/> by handle or name. The game's rule applies: it runs once a player has unlocked its slot.</summary>
/// <param name="Value">The perk as written; null or empty: none given.</param>
[JsonConverter(typeof(PerkRefConverter))]
public readonly record struct PerkRef(string? Value)
{
    /// <summary>The perk's display name or a readable label derived from its name. An empty reference displays as None.</summary>
    public string DisplayName => PerkNames.Display(Value);

    /// <summary>A perk by name: a <c>GamePerks</c> constant or GUID, <c>item:&lt;name&gt;</c>, <c>none</c>, or a <see cref="PerkBlock"/>'s block name.</summary>
    public static implicit operator PerkRef(string? value) => new(value);
    /// <summary>The perk that <see cref="Blocks.Define{T}"/> returned.</summary>
    public static implicit operator PerkRef(BlockHandle<PerkBlock> handle) => new(handle.ToString());
    /// <summary>The perk as written; empty when there is none.</summary>
    public override string ToString() => Value ?? "";
}

// ---------------------------------------------------------------------------------------------- what a made item is -----

/// <summary>What a made item is: its colour, and how many enhancements it can have (one more than the rank).</summary>
public enum Rarity
{
    /// <summary>The lowest rarity: one enhancement.</summary>
    Common,
    /// <summary>Two enhancements.</summary>
    Uncommon,
    /// <summary>Three enhancements.</summary>
    Rare,
    /// <summary>Four enhancements.</summary>
    Epic,
    /// <summary>The highest rarity: five enhancements.</summary>
    Legendary,
}

// ---------------------------------------------------------------------------------------------------- weapons -----

/// <summary>A weapon that is exactly what its recipe tooltip shows (the crafted-item rule is built in).</summary>
public sealed record WeaponBlock : IBlock, ITweakable
{
    /// <summary>The weapon's name, as players read it in its tooltip. Required.</summary>
    public required string Name { get; init; }
    /// <summary>The weapon's description in its tooltip. Null: none, not the starter's.</summary>
    public string? Description { get; init; }
    /// <summary>Where to get it, in the tooltip. Null: nothing. The same goes for <see cref="Description"/>: a block does not take the texts of what it is made from.</summary>
    public string? Source { get; init; }
    /// <summary>How it is held and swung: <c>WeaponClass.Sword</c>, or your own.</summary>
    public required PartRef<WeaponClass> Class { get; init; }
    /// <summary>What it looks like. Null: the class's look.</summary>
    public PartRef<VisualBlock>? Visual { get; init; }
    /// <summary>Its level, power, rarity and damage. Null: the class's.</summary>
    public PartRef<WeaponStats>? Stats { get; init; }
    /// <summary>Enhancement slots, from the first. A slot you leave out keeps the class's perk. The game's rule applies: a perk runs once its slot is unlocked.</summary>
    public IReadOnlyList<PerkRef>? Perks { get; init; }
    /// <summary>What every hit its wielder lands does to the target, while it is in hand, with no unlock. Damage dealt by an effect does not count as a hit here.</summary>
    public HitsRef? OnHit { get; init; }
    /// <summary>What a hit that kills does to what it killed, while it is in hand.</summary>
    public HitsRef? OnKill { get; init; }
    /// <summary>How it is crafted. Null: no recipe.</summary>
    public RecipeBlock? Recipe { get; init; }
    /// <summary>Where else it can be found. Null: nowhere.</summary>
    public LootBlock? Loot { get; init; }
    /// <summary>The name this block had before a rename. Ids come from the oldest name, so saves keep it.</summary>
    public string? Was { get; init; }
    /// <summary>The class the item is for: Warrior, Mage or Ranger. The game shows it, and mods read it with <see cref="Items.ClassOf"/>. It changes no number and stops nobody from
    /// using the item. Null: the class of the game item this one is made from. <see cref="Kiln.ItemClass.None"/>: no class. Since 1.0.</summary>
    [JsonConverter(typeof(NamedEnumConverter<ItemClass>))]
    public ItemClass? ItemClass { get; init; }
    /// <summary>What its attack slots play: its own motions, timing and chains, slot by slot. Null: its class's (docs/kiln/modding/item-blocks.md, "Moves").</summary>
    [RequiresCapability("blocks.weapon_moves")]
    public WeaponMoves? Moves { get; init; }

    /// <summary>Game fields this block does not cover, set on the item it makes: <c>Tweak = { { GameFields.Items.MaxStackSize, 5 } }</c>. It wins over what the block sets.</summary>
    [JsonConverter(typeof(ItemTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
}

/// <summary>What a weapon's tooltip says: level, power, rarity, damage kinds, block strength and stamina cost. A part: written in place, defined once with <see cref="Blocks.Define{T}"/>, or named in JSON.</summary>
public sealed record WeaponStats : IBlock
{
    /// <summary>The tooltip's level; a made weapon has exactly this.</summary>
    public int Level { get; init; } = 1;
    /// <summary>The tooltip's damage at that level. Null: what the class has at that level; with <see cref="Damage"/>, its total.</summary>
    public int? Power { get; init; }
    /// <summary>The rarity: its colour, and how many enhancements it can have (see <see cref="Rarity"/>).</summary>
    public Rarity Rarity { get; init; } = Rarity.Common;
    /// <summary>The kinds it deals. The shares of the kinds that hurt are what counts, <c>Wood</c>, <c>Stone</c> and <c>Metal</c> are exact. Null: the class's.</summary>
    public DamageBlock? Damage { get; init; }
    /// <summary>A shield's block strength, 0..1. Null: the class's.</summary>
    public double? Block { get; init; }
    /// <summary>Stamina each use costs; the tooltip follows. Null: the class's.</summary>
    public int? StaminaCost { get; init; }

    /// <summary>What holding it adds, as <see cref="ArmorStats.Bonus"/> does for a worn piece: <c>{ [EquipBonus.CritChanceMelee] = 0.08 }</c>. The game's
    /// equipment program runs for a weapon in hand as for armour, so a bonus applies while the weapon is the one in use (at the next equip or hotbar switch),
    /// and its tooltip row is added. Since 0.2.0-dev.32.37.</summary>
    public IDictionary<EquipBonus, double>? Bonus { get; init; }

    /// <summary>Overcharge, a share (0.3: each hit of an attack deals up to 30% more, a new roll every hit): the game's wands roll it on every
    /// projectile hit. A <see cref="WandBlock"/>'s own attacks roll it too. The game's melee swings never read it, so on a sword it only shows in
    /// the tooltip. Its "Overcharge" row follows. Null: none (a wand block clears the starter wand's 12%). Since 0.2.0-dev.32.37.</summary>
    public double? Overcharge { get; init; }

    /// <summary>A bow's draw time in seconds (the game's bows: 0.6 and 1.0), times the player's draw-time attribute; the "Draw Speed" row follows.
    /// Null: the class's. Since 0.2.0-dev.32.37.</summary>
    public double? DrawTime { get; init; }

    /// <summary>A staff's charge time in seconds: a cast charges for the longer of the staff's and the spell's (the spell's own is its
    /// <see cref="CastAnimation"/>), times the player's charge-time attribute; a "Charge Time" row shows it. Null: the class's (a staff: 0).
    /// Since 0.2.0-dev.32.37.</summary>
    public double? ChargeTime { get; init; }

    /// <summary>Seconds a shot or cast takes after the draw or charge (the game's bows: 0.5): a bow's, a staff's (the longer of the staff's and the
    /// spell's) or a wand's. The game shows no row for it. Null: the class's. Since 0.2.0-dev.32.37.</summary>
    public double? FireTime { get; init; }

    /// <summary>A bow's arrow speed in metres per second (the game's bows: 75 to 100): how fast its arrows leave it. The "Arrow Speed" row follows as
    /// the game writes it, the share above 75 (90 shows +20%). Null: the class's. Since 0.2.0-dev.32.37.</summary>
    public double? ArrowSpeed { get; init; }

    /// <summary>The weapon's parry power as its tooltip shows it (the game's two-handed weapons and daggers: 0.7, shields: 1.0): the item config that
    /// gives the wielder's parry base (<see cref="EquipBonus.ParryBase"/>), which the player's parry multiplier then scales; the stun a parry deals
    /// grows with it and the weapon's level. The "Parry Power" row follows. Null: the class's. Since 0.2.0-dev.32.37.</summary>
    public double? ParryPower { get; init; }

    /// <summary>How much faster its attacks run, as a multiplier of the class's motions (1.25: a quarter faster), through
    /// <see cref="ActionSpeed.SetItem"/> on the server or host; the tooltip's "Attack Speed" row shows the class's seconds divided by it. 0.5..10.
    /// Null: the class's own speed. Since 0.2.0-dev.32.37.</summary>
    public double? AttackSpeed { get; init; }

    /// <summary>A bow's extra arrows per shot, at no arrow cost, fanned out a little: the game's own "Multishot" row shows it. Kiln adds them to
    /// the shot's own arrow through <see cref="Combat.OnRelease"/> where a server world runs (a dedicated server, a host); the arrows are the
    /// server's, so every player sees them. A Multi Shot skill's arrows keep their own count. For the game's bows, raise a release's count on
    /// the shot ability (the abilities registry's <c>releases[].count</c>). Since 0.2.0-dev.32.37.</summary>
    public int? ExtraArrows { get; init; }
}

/// <summary>A class of weapon: how it is held and swung, which a look and stats can start from. The premades are plain instances; write your own with
/// <c>WeaponClass.Sword with { Visual = look }</c>, or in JSON <c>{ "like": "sword", "visual": … }</c>. Your own animations come with animcook.</summary>
public sealed record WeaponClass : IBlock, IPremade
{
    /// <summary>A one-handed sword.</summary>
    public static readonly WeaponClass Sword = new() { Key = "sword", Starter = "Weapon_T1_1H_Sword_Craft", PerksFrom = "Weapon_T1_1H_Sword_01" };
    /// <summary>A one-handed axe.</summary>
    public static readonly WeaponClass Axe = new() { Key = "axe", Starter = "Weapon_T1_1H_Axe_01" };
    /// <summary>A one-handed mace.</summary>
    public static readonly WeaponClass Mace = new() { Key = "mace", Starter = "Weapon_T1_1H_Mace_Craft", PerksFrom = "Weapon_T1_1H_MaceEpic_01" };
    /// <summary>A two-handed greatsword.</summary>
    public static readonly WeaponClass Greatsword = new() { Key = "greatsword", Starter = "Weapon_T1_2H_GreatSword_01" };
    /// <summary>A two-handed greataxe.</summary>
    public static readonly WeaponClass Greataxe = new() { Key = "greataxe", Starter = "Weapon_T1_2H_GreatAxe_01" };
    /// <summary>A two-handed hammer.</summary>
    public static readonly WeaponClass Hammer = new() { Key = "hammer", Starter = "Weapon_T1_2H_Hammer_01" };
    /// <summary>A pair of daggers, held in both hands.</summary>
    public static readonly WeaponClass Daggers = new() { Key = "daggers", Starter = "Weapon_T1_2H_Daggers_01_DPS" };
    /// <summary>A bow.</summary>
    public static readonly WeaponClass Bow = new() { Key = "bow", Starter = "Weapon_T1_2H_Bow_01" };
    /// <summary>A staff, which casts spell items.</summary>
    public static readonly WeaponClass Staff = new() { Key = "staff", Starter = "Weapon_T1_2H_Staff_Craft", PerksFrom = "Weapon_T1_2H_Staff_01" };
    /// <summary>A shield.</summary>
    public static readonly WeaponClass Shield = new() { Key = "shield", Starter = "Shield_T1_DPS" };
    /// <summary>What <see cref="WandBlock"/> starts from. A weapon block of this class would swing the game's own spells: use a wand block.</summary>
    public static readonly WeaponClass Wand = new() { Key = "wand", Starter = "Weapon_T1_1H_Wand_02_Ice" };
    internal static readonly WeaponClass[] All = [Sword, Axe, Mace, Greatsword, Greataxe, Hammer, Daggers, Bow, Staff, Shield, Wand];

    /// <summary>How JSON names a premade.</summary>
    public string Key { get; init; } = "";
    /// <summary>In JSON, the premade this one starts from: <c>{ "like": "sword", … }</c>. In C#: <c>WeaponClass.Sword with { … }</c>.</summary>
    public string? Like { get; init; }
    /// <summary>The look its weapons have unless they say otherwise.</summary>
    public PartRef<VisualBlock>? Visual { get; init; }
    /// <summary>The stats its weapons have unless they say otherwise.</summary>
    public PartRef<WeaponStats>? Stats { get; init; }
    /// <summary>The perks its weapons have unless they say otherwise.</summary>
    public IReadOnlyList<PerkRef>? Perks { get; init; }
    internal string? Starter { get; init; }
    /// <summary>The item the enhancement slots above the starter's come from.</summary>
    internal string? PerksFrom { get; init; }
}

/// <summary>A one-handed caster whose attacks are spells of its own: it needs no spell item, and never runs out of charges.</summary>
public sealed record WandBlock : IBlock, ITweakable
{
    /// <summary>The wand's name, as players read it in its tooltip. Required.</summary>
    public required string Name { get; init; }
    /// <summary>The wand's description in its tooltip. Null: none, not the starter's.</summary>
    public string? Description { get; init; }
    /// <summary>Where to get it, in the tooltip. Null: nothing.</summary>
    public string? Source { get; init; }
    /// <summary>The primary attack. Its main damage is the wand's power: the tooltip's number, and what perks and stats scale.</summary>
    public required WandAttack Primary { get; init; }
    /// <summary>The heavy attack. Null: the primary again. Its damage is exactly what it says.</summary>
    public WandAttack? Heavy { get; init; }
    /// <summary>The special ability attack, once a player has the game's skill for it. Null: the primary again. Its damage is exactly what it says.</summary>
    public WandAttack? Special { get; init; }
    /// <summary>How it is held: a class of weapon. Null: <see cref="WeaponClass.Wand"/>.</summary>
    public PartRef<WeaponClass>? Class { get; init; }
    /// <summary>What it looks like. Null: the class's look.</summary>
    public PartRef<VisualBlock>? Visual { get; init; }
    /// <summary>Its level, rarity and block. Null: the class's. Its power is the primary attack's main damage.</summary>
    public PartRef<WeaponStats>? Stats { get; init; }
    /// <inheritdoc cref="WeaponBlock.Perks"/>
    public IReadOnlyList<PerkRef>? Perks { get; init; }
    /// <inheritdoc cref="WeaponBlock.OnHit"/>
    public HitsRef? OnHit { get; init; }
    /// <inheritdoc cref="WeaponBlock.OnKill"/>
    public HitsRef? OnKill { get; init; }
    /// <summary>How it is crafted. Null: no recipe.</summary>
    public RecipeBlock? Recipe { get; init; }
    /// <summary>Where else it can be found. Null: nowhere.</summary>
    public LootBlock? Loot { get; init; }
    /// <inheritdoc cref="WeaponBlock.Was"/>
    public string? Was { get; init; }
    /// <inheritdoc cref="WeaponBlock.ItemClass"/>
    [JsonConverter(typeof(NamedEnumConverter<ItemClass>))]
    public ItemClass? ItemClass { get; init; }

    /// <summary>Game fields this block does not cover, set on the item it makes: <c>Tweak = { { GameFields.Items.MaxStackSize, 5 } }</c>. It wins over what the block sets.</summary>
    [JsonConverter(typeof(ItemTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
}

/// <summary>One of a wand's attacks: how it is cast and what it sends.</summary>
public sealed record WandAttack
{
    /// <summary>The mana it costs and when it leaves the wand. <see cref="CastBlock.Animation"/> is a staff's: a wand's comes from <see cref="Moves"/>.</summary>
    public required CastBlock Cast { get; init; }
    /// <summary>How the attack gets there, and what it does when it does.</summary>
    public required IDeliveryBlock Delivery { get; init; }
    /// <summary>The motion. Null: the attack slot's own.</summary>
    public WandMoves? Moves { get; init; }
    /// <summary>Projectiles each of the motion's shots sends (2 and more fan out a little), splitting the attack's damage between them as the
    /// game's spread wands do: with <see cref="WandMoves.Spread"/>'s two shots and 2 here, four projectiles of a quarter each. The tooltip's
    /// "Multishot" row shows the extra ones. With a projectile delivery's <see cref="ProjectileBlock.Count"/> the two multiply: each of these
    /// projectiles becomes Count, each dealing this share (Count splits no damage). 1..255 (the game's spawn count is one byte). Null: 1. Since
    /// 0.2.0-dev.32.37.</summary>
    public int? Multishot { get; init; }
}

/// <summary>A wand's attack motion, with its timing. Premade instances; <c>WandMoves.Heavy with { Animation = …, HitAt = 1.1 }</c> plays another state or moves the release
/// (in JSON <c>{ "like": "heavy", "animation": …, "hitAt": 1.1 }</c>; without <c>like</c>, the attack's own motion).</summary>
/// <param name="Key">The name JSON gives this motion (<c>"bolt"</c>, <c>"heavy"</c>, <c>"special"</c>).</param>
/// <param name="Sequence">The game's own attack sequence it plays, by name.</param>
/// <param name="ReleaseSeconds">Seconds into the motion where the attack leaves the wand, as the game's sequence has it.</param>
/// <param name="Fires">The indexes of the sequence's spawn events that send this attack.</param>
/// <param name="Silenced">The indexes of the sequence's other spawn events, which are switched off so that only the attack goes out.</param>
[JsonConverter(typeof(MotionConverter<WandMoves>))]
public sealed record WandMoves(string Key, string Sequence, double ReleaseSeconds, int[] Fires, int[] Silenced) : IPremade
{
    /// <summary>How many projectiles one cast of the motion sends without the game's skills: 1, or <see cref="Spread"/>'s 2. The attack's damage
    /// is split between them, and the tooltip's "Multishot" row shows the extra ones. Since 0.2.0-dev.32.37.</summary>
    public int Shots { get; init; } = 1;
    /// <summary>The state the motion plays, as <see cref="MoveBlock.Animation"/> takes it. Null: the motion's own.</summary>
    [RequiresCapability("blocks.weapon_moves")]
    public MoveAnimation? Animation { get; init; }
    /// <summary>Seconds into the motion the attack leaves the wand: the release, as <see cref="CastBlock.ReleaseAt"/> (give one of them, or the same number). The rest of the
    /// motion is scaled to fit before it and shifted after it. Null: the motion's own.</summary>
    [RequiresCapability("blocks.weapon_moves")]
    public double? HitAt { get; init; }
    /// <summary>JSON's object with no <c>like</c>: the attack's own motion, with what the object changes.</summary>
    internal static readonly WandMoves Unset = new("", "", 0, [], []);

    /// <summary>The quick bolt.</summary>
    public static readonly WandMoves Bolt = new("bolt", "Attack_Player_Wand_IceChain_normal", 0.35, [0, 1], []);
    /// <summary>The long wind-up.</summary>
    public static readonly WandMoves Heavy = new("heavy", "Attack_Player_Wand_AllElements_Heavy", 1.033, [0, 5], [1, 2, 3, 4, 6, 7, 8, 9]);
    /// <summary>The special ability's throw.</summary>
    public static readonly WandMoves Special = new("special", "Attack_Player_Wand_SpecialAbility_Magnetic_Projectile", 0.35, [0], [1, 2, 3, 4]);
    /// <summary>The game's spread shot ("Multishot +1"): two bolts a little apart, each with half the attack's damage, as the game's spread wands
    /// cast; with the game's Arcane Proliferation skill a third shot sometimes follows, as with <see cref="Bolt"/>. Since 0.2.0-dev.32.37.</summary>
    public static readonly WandMoves Spread = new("spread", "Attack_Player_Wand_IceChain_spread_slow", 0.333, [0, 1, 2], []) { Shots = 2 };  // kiln-game-value: kept: the spread sequence's first spawn time (server 27235125's data), the motion's documented release like Bolt's and Heavy's (only shown and used for move timing); reviewed in the attr-gear review 12-11
    internal static readonly WandMoves[] All = [Bolt, Heavy, Special, Spread];
}

// ------------------------------------------------------------------------------------------------------ armor -----

/// <summary>Something worn: its slot, its stats and its look. Made exactly as its recipe tooltip shows.</summary>
public sealed record ArmorBlock : IBlock, ITweakable
{
    /// <summary>The piece's name, as players read it in its tooltip. Required.</summary>
    public required string Name { get; init; }
    /// <summary>The piece's description in its tooltip. Null: none, not the starter's.</summary>
    public string? Description { get; init; }
    /// <summary>Where to get it, in the tooltip. Null: nothing.</summary>
    public string? Source { get; init; }
    /// <summary>Where it is worn: <see cref="ArmorSlot.Chest"/>, or your own slot. Required.</summary>
    public required PartRef<ArmorSlot> Slot { get; init; }
    /// <summary>A family of looks: this piece takes the look the set has for its slot. <see cref="Visual"/> and <see cref="Look"/> win over it.</summary>
    public PartRef<ArmorSet>? Set { get; init; }
    /// <summary>What it looks like as an item. Null: what its slot has, else what its <see cref="Set"/> has for the slot.</summary>
    public PartRef<VisualBlock>? Visual { get; init; }
    /// <summary>What it looks like on the body: a model of the mod's own, skinned or on one joint, for both bodies (docs/kiln/modding/cosmetics.md). It wins over <see cref="Visual"/> for what is
    /// worn; <see cref="Visual"/> still gives the dropped model and the tint.</summary>
    public PartRef<WornLook>? Look { get; init; }
    /// <summary>Its level, rarity, armour and bonuses. Null: the slot's.</summary>
    public PartRef<ArmorStats>? Stats { get; init; }
    /// <inheritdoc cref="WeaponBlock.Perks"/>
    public IReadOnlyList<PerkRef>? Perks { get; init; }
    /// <summary>What every hit the wearer takes does to whoever dealt it, while it is worn, with no unlock.</summary>
    public HitsRef? OnHitTaken { get; init; }
    /// <summary>How it is crafted. Null: no recipe.</summary>
    public RecipeBlock? Recipe { get; init; }
    /// <summary>Where else it can be found. Null: nowhere.</summary>
    public LootBlock? Loot { get; init; }
    /// <inheritdoc cref="WeaponBlock.Was"/>
    public string? Was { get; init; }
    /// <inheritdoc cref="WeaponBlock.ItemClass"/>
    [JsonConverter(typeof(NamedEnumConverter<ItemClass>))]
    public ItemClass? ItemClass { get; init; }

    /// <summary>Game fields this block does not cover, set on the item it makes: <c>Tweak = { { GameFields.Items.MaxStackSize, 5 } }</c>. It wins over what the block sets.</summary>
    [JsonConverter(typeof(ItemTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
}

/// <summary>What a piece of armor gives. A null number: what its slot has at that level.</summary>
public sealed record ArmorStats : IBlock
{
    /// <summary>The tooltip's level; a made piece has exactly this.</summary>
    public int Level { get; init; } = 1;
    /// <summary>The rarity: its colour, and how many enhancements it can have (see <see cref="Rarity"/>).</summary>
    public Rarity Rarity { get; init; } = Rarity.Common;
    /// <summary>The tooltip's physical armour.</summary>
    public int? Physical { get; init; }
    /// <summary>The tooltip's magical armour.</summary>
    public int? Magical { get; init; }
    /// <summary>Armour against one kind, on top of the two above.</summary>
    public ArmorResist? Resist { get; init; }
    /// <summary>What wearing it adds: <c>{ [EquipBonus.Health] = 60 }</c>. A share (<c>EquipBonus.MeleeDamage</c>) is 0.05 for 5%.</summary>
    public IDictionary<EquipBonus, double>? Bonus { get; init; }
}

/// <summary>Armour against one kind.</summary>
public sealed record ArmorResist
{
    /// <summary>Armour against cutting damage.</summary>
    public int Cut { get; init; }
    /// <summary>Armour against piercing damage.</summary>
    public int Pierce { get; init; }
    /// <summary>Armour against blunt damage.</summary>
    public int Blunt { get; init; }
    /// <summary>Armour against fire damage.</summary>
    public int Fire { get; init; }
    /// <summary>Armour against ice damage.</summary>
    public int Ice { get; init; }
    /// <summary>Armour against shroud damage.</summary>
    public int Shroud { get; init; }
    /// <summary>Armour against lightning damage.</summary>
    public int Lightning { get; init; }
}

/// <summary>Where a piece is worn. The premades are plain instances: <c>ArmorSlot.Chest with { Visual = look }</c>, in JSON <c>{ "like": "chest", … }</c>.</summary>
public sealed record ArmorSlot : IBlock, IPremade
{
    /// <summary>The head slot.</summary>
    public static readonly ArmorSlot Head = new() { Key = "head", Starter = "Armor_T0_Fur_Helmet" };
    /// <summary>The chest slot.</summary>
    public static readonly ArmorSlot Chest = new() { Key = "chest", Starter = "Armor_T0_Fur_Chest" };
    /// <summary>The arms slot.</summary>
    public static readonly ArmorSlot Arms = new() { Key = "arms", Starter = "Armor_T0_Fur_Arms" };
    /// <summary>The legs slot.</summary>
    public static readonly ArmorSlot Legs = new() { Key = "legs", Starter = "Armor_T0_Fur_Legs" };
    /// <summary>The feet slot.</summary>
    public static readonly ArmorSlot Feet = new() { Key = "feet", Starter = "Armor_T0_Fur_Boots" };
    /// <summary>The ring slot.</summary>
    public static readonly ArmorSlot Ring = new() { Key = "ring", Starter = "Ring_T1_Ring_of_Health", ClearConfigs = ["0x9d74c0c0", "0xc24ecbbb"] };
    /// <summary>The cloak slot, on the back beside the chest piece. The game has none: Kiln adds one for every player as soon as a
    /// mod has a cloak (<c>Visuals.AddCloakSlot</c>), and Kiln gives the wearer its stats, its <c>OnHitTaken</c> and its unlocked
    /// perks. The piece needs a look: a <see cref="WornLook"/> on <see cref="ArmorBlock.Look"/>. Since 1.0.</summary>
    public static readonly ArmorSlot Cloak = new() { Key = "cloak", Starter = "Ring_T1_Ring_of_Health", ClearConfigs = ["0x9d74c0c0", "0xc24ecbbb"] };
    internal static readonly ArmorSlot[] All = [Head, Chest, Arms, Legs, Feet, Ring, Cloak];

    /// <summary>How JSON names a premade.</summary>
    public string Key { get; init; } = "";
    /// <summary>In JSON, the premade this one starts from.</summary>
    public string? Like { get; init; }
    /// <summary>The look pieces of this slot have unless they say otherwise.</summary>
    public PartRef<VisualBlock>? Visual { get; init; }
    /// <summary>The stats pieces of this slot have unless they say otherwise.</summary>
    public PartRef<ArmorStats>? Stats { get; init; }
    internal string? Starter { get; init; }
    /// <summary>Stat configs of the starter that are not this block's: zeroed unless the block's bonus names them.</summary>
    internal string[] ClearConfigs { get; init; } = [];
}

/// <summary>A family of looks, one per slot. The premades are plain instances; write your own from <see cref="VisualBlock"/>s or <see cref="WornLook"/>s.</summary>
public sealed record ArmorSet : IBlock, IPremade
{
    private static ArmorSet From(string key, string stem) => new()
    {
        Key = key,
        Head = new VisualBlock { Like = stem + "Helmet" }, Chest = new VisualBlock { Like = stem + "Chest" }, Arms = new VisualBlock { Like = stem + "Arms" },
        Legs = new VisualBlock { Like = stem + "Legs" }, Feet = new VisualBlock { Like = stem + "Boots" },
    };
    /// <summary>The game's warrior armour looks, one per slot.</summary>
    public static readonly ArmorSet Warrior = From("warrior", "Armor_T1_Warrior_DPS_");
    /// <summary>The game's mage armour looks, one per slot.</summary>
    public static readonly ArmorSet Mage = From("mage", "Armor_T1_Mage_Wizard_DPS_");
    /// <summary>The game's ranger armour looks, one per slot.</summary>
    public static readonly ArmorSet Ranger = From("ranger", "Armor_T1_Ranger_Archer_DPS_");
    internal static readonly ArmorSet[] All = [Warrior, Mage, Ranger];

    /// <summary>How JSON names a premade.</summary>
    public string Key { get; init; } = "";
    /// <summary>The look for the head slot: a <see cref="VisualBlock"/> or a <see cref="WornLook"/>. Null: none.</summary>
    public ArmorLook? Head { get; init; }
    /// <summary>The look for the chest slot: a <see cref="VisualBlock"/> or a <see cref="WornLook"/>. Null: none.</summary>
    public ArmorLook? Chest { get; init; }
    /// <summary>The look for the arms slot: a <see cref="VisualBlock"/> or a <see cref="WornLook"/>. Null: none.</summary>
    public ArmorLook? Arms { get; init; }
    /// <summary>The look for the legs slot: a <see cref="VisualBlock"/> or a <see cref="WornLook"/>. Null: none.</summary>
    public ArmorLook? Legs { get; init; }
    /// <summary>The look for the feet slot: a <see cref="VisualBlock"/> or a <see cref="WornLook"/>. Null: none.</summary>
    public ArmorLook? Feet { get; init; }
    /// <summary>The look for the cloak slot: a <see cref="WornLook"/>. Null: none. Since 1.0.</summary>
    public ArmorLook? Cloak { get; init; }
}

/// <summary>A stat a piece of gear adds while it is worn or held: one of the item configs the game's equipment program turns into the
/// wearer's attributes (all 117 of them: <see cref="Values"/>). The tooltip row the game shows for it follows the value where the game has
/// one (<see cref="Row"/>); the premades are generated from the game's data (tools/typegen/equip-bonus.json).</summary>
/// <param name="Key">The name JSON gives this bonus (<c>"health"</c>, <c>"melee-damage"</c>).</param>
/// <param name="Config">The id of the item config the value goes into, as <c>0x</c> and eight hex digits.</param>
/// <param name="Row">The id of the tooltip row that shows the bonus; 0: the game has no row for it, and the tooltip shows nothing.</param>
/// <param name="Format">How the tooltip row shows it: <c>"Normal"</c> (a number), <c>"Percentage"</c> (a share times 100),
/// <c>"Duration"</c> (seconds) or <c>"DurationMilliseconds"</c> (milliseconds).</param>
/// <param name="Whole">True: whole points (or seconds, milliseconds), so the value must be a whole number. False: a number, a share being 0.05 for 5%.</param>
[JsonConverter(typeof(EquipBonusConverter))]
public sealed partial record EquipBonus(string Key, string Config, uint Row, string Format, bool Whole) : IPremade
{
    private readonly string? _displayName;

    /// <summary>What players call it: the label of its tooltip row where the game has one, else a plain description. Never null or empty
    /// (the <see cref="Key"/> for a bonus made without one). Since 0.2.0-dev.32.37.</summary>
    public string DisplayName { get => string.IsNullOrEmpty(_displayName) ? Key : _displayName; init => _displayName = value; }

    /// <summary>The game's attributes the value goes to (<see cref="GameAttributes"/>: <c>GameAttributes.CritChance_Adder_Melee</c>); three for the
    /// configs that feed melee, ranged and magic alike. Since 0.2.0-dev.32.37.</summary>
    public IReadOnlyList<AttributeId> Attributes { get; init; } = [];

    /// <summary>The item holds the value times this: 1 for all but <see cref="SprintSpeed"/>, whose config holds metres per second over the
    /// player's base of 8 while the block takes a share. The tooltip row shows the value as written. Since 0.2.0-dev.32.37.</summary>
    public double Scale { get; init; } = 1;

    /// <summary>The tooltip row shows a sign (<c>+5%</c>), as the game's gear shows it. Since 0.2.0-dev.32.37.</summary>
    public bool Signed { get; init; } = true;

    /// <summary>The config's id as a number; 0 for a bonus that is no item config.</summary>
    public uint ConfigId => string.IsNullOrEmpty(Config) ? 0 : Convert.ToUInt32(Config.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Config[2..] : Config, 16);

    /// <summary>Every bonus the game's equipment program reads: what a picker offers, in the table's order. Since 0.2.0-dev.32.37.</summary>
    public static IReadOnlyList<EquipBonus> Values => All;

    /// <summary>The bonus JSON names <paramref name="key"/> (<c>"crit-chance-melee"</c>), or null.</summary>
    public static EquipBonus? Find(string key) => All.FirstOrDefault(x => x.Key == key);

    /// <summary>The same bonus: the same key, config and mod attribute (a bonus is a dictionary key: <c>Bonus = { [EquipBonus.Of(echo)] = 0.1 }</c>
    /// and the same bonus read from JSON are one key, whatever names and lists each copy carries).</summary>
    public bool Equals(EquipBonus? other) => other is not null && Key == other.Key && Config == other.Config && Attribute == other.Attribute;

    /// <summary>A hash of what makes the bonus the same (<see cref="Equals(EquipBonus?)"/>).</summary>
    public override int GetHashCode() => HashCode.Combine(Key, Config, Attribute);

    /// <summary>The mod attribute this bonus grants (<see cref="Of"/>); <see cref="Guid.Empty"/> for a bonus of the game's
    /// equipment program (<see cref="Config"/>). Since 0.2.0-dev.32.37.</summary>
    public Guid Attribute { get; init; }

    /// <summary>A mod's own attribute as a gear bonus (<see cref="Attributes.Define"/>): data on the item, as the game's own
    /// bonuses are. <c>Bonus = { [EquipBonus.Of(echo)] = 0.15 }</c> on a weapon, a wand or armour, or
    /// <c>item.Bonus(EquipBonus.Of(echo), 0.15)</c> on any item of the items registry (the game's own included), gives the
    /// attribute to whoever has the item active (the weapon in hand, the armour worn, the arrows or spell the weapon in hand
    /// takes), exactly while the game's own bonuses of that item count, from the next step (kiln.combat reads the game's
    /// equipment; nothing runs per item). Kiln clients show it as a line in the item's tooltip ("+15% Spell Echo"); a vanilla
    /// client shows nothing, and the bonus still counts on the server. <paramref name="slot"/> as in
    /// <see cref="Stat.Of(ModAttribute, ModAttributeSlot)"/>. Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="attribute"/> is null.</exception>
    public static EquipBonus Of(ModAttribute attribute, ModAttributeSlot slot = ModAttributeSlot.Value)
    {
        var stat = Stat.Of(attribute, slot);
        return new EquipBonus(stat.Key, "", 0, attribute.Whole ? "Normal" : "Percentage", stat.Whole) { Attribute = stat.Attribute, DisplayName = stat.DisplayName };
    }

    /// <summary>The mod attribute of this bonus as a stat; null for a bonus of the game's equipment program.</summary>
    internal Stat? ModStat => Attribute == Guid.Empty ? null : new Stat(Key, Attribute, Whole);
    /// <summary>The bonus's key, the name JSON gives it.</summary>
    public override string ToString() => Key;
}

// ------------------------------------------------------------------------------------------------------ items -----

/// <summary>Anything else that goes in a bag: a material, a potion, food, an arrow, a tool. Its kind follows from what you fill in, or say it.</summary>
public sealed record ItemBlock : IBlock, ITweakable
{
    /// <summary>The item's name, as players read it in its tooltip. Required.</summary>
    public required string Name { get; init; }
    /// <summary>The item's description in its tooltip. Null: none, not the starter's.</summary>
    public string? Description { get; init; }
    /// <summary>Where to get it, in the tooltip. Null: nothing.</summary>
    public string? Source { get; init; }
    /// <summary>The game item players without this mod see in its place (a vanilla client, a Kiln client without this
    /// mod's content): a game item of the same kind, by debug name. Null: they see an empty slot where it is. JSON
    /// <c>"vanillaLook"</c>.</summary>
    public string? VanillaLook { get; init; }
    /// <summary>Null: a <see cref="Tool"/> makes a tool, <see cref="Ammo"/> an arrow, <see cref="Feeds"/> food, <see cref="Heals"/> or <see cref="OnUse"/> a potion, the rest a material.</summary>
    public ItemKind? Kind { get; init; }
    /// <summary>What it looks like. Null: its starter's look.</summary>
    public PartRef<VisualBlock>? Visual { get; init; }
    /// <summary>How many fit in a stack. Null: the kind's own. Something with an item entity (a tool) is always 1.</summary>
    public int? Stack { get; init; }
    /// <summary>Its rarity. Null: the kind's own (<see cref="Kiln.Rarity.Common"/> for a tool with enhancement slots).</summary>
    public Rarity? Rarity { get; init; }
    /// <summary>The tooltip's level, for what has one.</summary>
    public int? Level { get; init; }
    /// <summary>Texts per language: <c>["de"] = new ItemTexts { Name = "…" }</c>. <see cref="Name"/> and <see cref="Description"/> are every other language's.</summary>
    public IReadOnlyDictionary<string, ItemTexts>? Texts { get; init; }

    /// <summary>Health using it gives at once; the tooltip's number.</summary>
    public int? Heals { get; init; }
    /// <summary>What using it does, to whoever uses it.</summary>
    public IReadOnlyList<EffectRef>? OnUse { get; init; }
    /// <summary>The status eating it gives, in the game's food slots. Its tooltip's duration is the status's.</summary>
    public StatusRef? Feeds { get; init; }
    /// <summary>What happens to whoever used it, once the item has really gone. A hit that stops the use before that stops this too.</summary>
    public IReadOnlyList<EffectRef>? OnEat { get; init; }
    /// <summary>When it can be used. Refused, the item stays and it gives nothing.</summary>
    public EatRule? CanEat { get; init; }

    /// <summary>Seconds it burns in a fire.</summary>
    public double? Fuel { get; init; }
    /// <summary>The comfort a placed one gives.</summary>
    public int? Comfort { get; init; }
    /// <summary>What a tool does. It makes the item a tool; any other kind refuses it.</summary>
    public ToolBlock? Tool { get; init; }
    /// <summary>What an arrow adds to the bow. It makes the item an arrow; any other kind refuses it.</summary>
    public AmmoBlock? Ammo { get; init; }
    /// <summary>A <see cref="ItemKind.WateringCan"/>'s or <see cref="ItemKind.WaterPouch"/>'s capacity, in charges as the game counts them: the game's watering can holds 100,
    /// its pouch 20 sips. 1..1023: a player's game is sent the water as charges × 64 in 16 bits. Null: the kind's own.</summary>
    public int? Holds { get; init; }
    /// <summary>Lets <see cref="Holds"/> go past 1,023, up to 65,535 charges. Every player's game shows such a container full until it is down to
    /// 1,023 charges (the game sends a container's water as charges × 64 in 16 bits): send Kiln players the true value with a replicated extension
    /// (<c>Replication.Extension</c>, the BigCan sample) and show other players a fraction with a filter (<c>Replication.Filter</c>). Default false:
    /// <see cref="Holds"/> stays 1..1023. JSON <c>"largeHolds"</c>.</summary>
    public bool LargeHolds { get; init; }
    /// <summary>How fast a water container fills and pours, as a multiple of the game's own: at a lake, at a well or a barrel, and onto crops and soil alike. The game
    /// moves the item's Volume (32 for the can, 16 for the pouch: half a charge, a quarter) about 20 times a second while the button is held, and has no rate for
    /// filling alone. 0.25..8. Null: the game's.</summary>
    public double? Flow { get; init; }

    /// <summary>How it is crafted. Null: no recipe.</summary>
    public RecipeBlock? Recipe { get; init; }
    /// <summary>Where else it can be found. Null: nowhere.</summary>
    public LootBlock? Loot { get; init; }
    /// <inheritdoc cref="WeaponBlock.Was"/>
    public string? Was { get; init; }
    /// <summary>A fixed GUID (and so game id) in place of the one Kiln derives from the mod and the name: <c>BlockIdentity.Legacy(guid)</c>, for an item another loader
    /// made, so the stacks players have are this item. Null: derived. Since 0.2.0-dev.30.5 (mod API 0.2.14).</summary>
    public BlockIdentity? Identity { get; init; }

    /// <summary>Game fields this block does not cover, set on the item it makes: <c>Tweak = { { GameFields.Items.MaxStackSize, 5 } }</c>. It wins over what the block sets.</summary>
    [JsonConverter(typeof(ItemTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
}

/// <summary>What sort of item it is: one of these, each checked for the fields it uses. <see cref="Starter"/> is the game item it starts from. There is no kind of
/// your own: an item that starts from a game item you name is <c>Content.Items.Register</c>'s (docs/kiln/services/content.md).</summary>
[JsonConverter(typeof(PremadeConverter<ItemKind>))]
public sealed record ItemKind : IPremade
{
    private ItemKind(string key, string starter, string? water = null, int volume = 0) => (Key, Starter, Water, Volume) = (key, starter, water, volume);

    /// <summary>Something to craft with or keep: the default when nothing else fits.</summary>
    public static readonly ItemKind Material = new("material", "Material_T1_Bones");
    /// <summary>A potion or other consumable, used by whoever holds it.</summary>
    public static readonly ItemKind Consumable = new("consumable", "Consumable_Potion_Antidote_Poison_T2");
    /// <summary>Food: eating it gives a status (<see cref="ItemBlock.Feeds"/>).</summary>
    public static readonly ItemKind Food = new("food", "Food_T1_raw_sweets_Honey");
    /// <summary>An arrow, which adds to the bow that shoots it.</summary>
    public static readonly ItemKind Ammo = new("ammo", "Ammo_T1_Arrow_Flint_lvl5");
    /// <summary>A tool: what it harvests says what it does.</summary>
    public static readonly ItemKind Tool = new("tool", "Tool_T1_Axe_Scrap_Grassland");
    /// <summary>The game's watering can: filled at a lake or a well, poured on crops and soil. <see cref="ItemBlock.Holds"/> says how much.</summary>
    public static readonly ItemKind WateringCan = new("watering-can", "Tool_T1_WateringCan", "Pide_Fuel_Watering_Can", 32);
    /// <summary>The game's water pouch: filled at a lake or a well, a sip at a time to drink. <see cref="ItemBlock.Holds"/> says how many sips.</summary>
    public static readonly ItemKind WaterPouch = new("water-pouch", "Tool_Water_Pouch_Refillable", "Pide_Fuel_Water_Pouch", 16);
    internal static readonly ItemKind[] All = [Material, Consumable, Food, Ammo, Tool, WateringCan, WaterPouch];

    /// <summary>How JSON names it.</summary>
    public string Key { get; }
    /// <summary>The game item it starts from.</summary>
    public string Starter { get; }
    /// <summary>A water container's: the template its water lives in (the item's own entity, <c>pidEntity</c>), which every item of the kind shares.</summary>
    internal string? Water { get; }
    /// <summary>A water container's: the water one step of filling or pouring moves, in the game's units (64 a charge): its item's Volume config.</summary>
    internal int Volume { get; }
    internal bool HoldsWater => Water != null;
    /// <summary>Its starter can be equipped and has no held model: the game holds it in no hand.</summary>
    internal bool HandLess => this == Consumable || this == Food;
}

/// <summary>How a thing is carried: the game's weapon families (<c>keen::PrimaryAnimationSet</c>), by which a player's poses are picked. A look's
/// <see cref="VisualBlock.Carry"/>. Since 0.2.0-dev.33.28.</summary>
[JsonConverter(typeof(PremadeConverter<CarryStyle>))]
public sealed record CarryStyle : IPremade
{
    private CarryStyle(string key, string displayName) => (Key, DisplayName) = (key, displayName);

    /// <summary>With no weapon family's pose.</summary>
    public static readonly CarryStyle None = new("None", "Plain");
    /// <summary>A one-handed weapon beside a shield.</summary>
    public static readonly CarryStyle SingleAndShield = new("SingleAndShield", "One-handed with a shield");
    /// <summary>A one-handed weapon on its own.</summary>
    public static readonly CarryStyle SingleNoShield = new("SingleNoShield", "One-handed");
    /// <summary>A weapon in each hand.</summary>
    public static readonly CarryStyle DualWield = new("DualWield", "Dual wield");
    /// <summary>A two-handed weapon.</summary>
    public static readonly CarryStyle TwoHanded = new("TwoHanded", "Two-handed");
    /// <summary>A bow.</summary>
    public static readonly CarryStyle Bow = new("Bow", "Bow");
    /// <summary>A staff.</summary>
    public static readonly CarryStyle Staff = new("Staff", "Staff");
    /// <summary>A wand.</summary>
    public static readonly CarryStyle Wand = new("Wand", "Wand");
    /// <summary>A great sword.</summary>
    public static readonly CarryStyle GreatSword = new("GreatSword", "Great sword");
    internal static readonly CarryStyle[] All = [None, SingleAndShield, SingleNoShield, DualWield, TwoHanded, Bow, Staff, Wand, GreatSword];

    /// <summary>How JSON names it: the game's own name.</summary>
    public string Key { get; }
    /// <summary>The name to show for it. Never null.</summary>
    public string DisplayName { get; }
}

/// <summary>What a tool does: what it is for, and how well. Each class takes the fields it has a number for, and refuses the others by name.</summary>
public sealed record ToolBlock
{
    /// <summary>What it is for: an axe takes wood, a pickaxe stone and metal and digs, a rake flattens the ground, a glider flies, a grappling hook pulls, a fishing rod
    /// fishes, a torch burns. The premades are plain instances.</summary>
    public required ToolClass Harvests { get; init; }
    /// <summary>How hard it bites: an axe's wood damage, a pickaxe's or a sieve's stone damage, a rake's flattening strength (the game's rakes: 500 and 1000). Null: the class's.
    /// For an axe or a pickaxe the rest of what it can do scales along.</summary>
    public int? Power { get; init; }
    /// <summary>Stamina each use costs; the tooltip follows. Null: the class's.</summary>
    public int? StaminaCost { get; init; }
    /// <summary>Metres: how far a rake flattens around where it aims (the game's: 3), how far a grappling hook reaches (13.5). Null: the class's.</summary>
    public double? Range { get; init; }
    /// <summary>Seconds a torch burns while it is held, the tooltip's Duration (the game's torch: 600). Then it becomes <see cref="BreaksInto"/>. Null: the class's.</summary>
    public double? Durability { get; init; }
    /// <summary>What it becomes when its durability runs out, as the game's torch becomes a burnt one: a game item or an item of this mod. Null: the class's.</summary>
    public ItemRef? BreaksInto { get; init; }
    /// <summary>What each of the game's wear debits costs this tool's durability: 1 is the game's own, 0 makes it not wear, at most 32767. The game debits
    /// an axe or a pickaxe when a hit debits the weapon and when a projectile is spawned with it; each such debit spends this much, so two debits in one swing
    /// spend twice, and a swing the game does not debit spends nothing. For a tool with a level and enhancement slots (an axe, a pickaxe, a sieve); a torch's
    /// burning is <see cref="Durability"/>. The rule is the server's: it is set where the world runs (<c>Items.SetToolWearPerDebit</c> does the same).
    /// Null: the game's own.</summary>
    [RequiresCapability("items.tool_wear_debit")]
    public int? WearPerDebit { get; init; }
    /// <summary>A fishing rod's pull and stamina. Null: the class's.</summary>
    public FishingBlock? Fishing { get; init; }
}

/// <summary>How a fishing rod fights a fish.</summary>
public sealed record FishingBlock
{
    /// <summary>How hard it pulls: the tooltip's Strength (the game's simple rod: 1, the improved one: 2).</summary>
    public double? Strength { get; init; }
    /// <summary>How long it holds out: the tooltip's Endurance (30 and 45).</summary>
    public double? Endurance { get; init; }
}

/// <summary>What a tool class does, which decides which <see cref="ToolBlock"/> fields it takes.</summary>
public enum ToolUse
{
    /// <summary>Harvests: an axe takes wood, a pickaxe or a sieve stone and metal.</summary>
    Harvest,
    /// <summary>Flattens the ground where it aims: a rake.</summary>
    Flatten,
    /// <summary>Glides: a glider.</summary>
    Glide,
    /// <summary>Pulls: a grappling hook.</summary>
    Hook,
    /// <summary>Fishes: a fishing rod.</summary>
    Fish,
    /// <summary>Lights and burns down: a torch.</summary>
    Light,
}

/// <summary>A class of tool, with its starter and the number <see cref="ToolBlock.Power"/> scales from.</summary>
/// <param name="Key">The name JSON gives this class.</param>
/// <param name="Starter">The game's tool it starts from.</param>
/// <param name="WoodDamage">The wood damage of a hit at <see cref="MainPower"/>; <see cref="ToolBlock.Power"/> scales it, and the other two damages along.</param>
/// <param name="StoneDamage">The stone damage of a hit at <see cref="MainPower"/>.</param>
/// <param name="MetalDamage">The metal damage of a hit at <see cref="MainPower"/>.</param>
/// <param name="MainPower">The number <see cref="ToolBlock.Power"/> scales from: the class's own main damage, or a rake's flattening strength.</param>
/// <param name="Slots">How many enhancement slots it has. 0: it has no item entity with a level and rarity (a glider, a hook, a rod, a torch).</param>
/// <param name="Digs">True: it digs the ground, as a pickaxe does.</param>
[JsonConverter(typeof(PremadeConverter<ToolClass>))]
public sealed record ToolClass(string Key, string Starter, int WoodDamage, int StoneDamage, int MetalDamage, int MainPower, int Slots, bool Digs) : IPremade
{
    /// <summary>The game's axe: it harvests wood.</summary>
    public static readonly ToolClass Axe = new("wood", "Tool_T1_Axe_Scrap_Grassland", 20, 4, 2, 20, 3, false);
    /// <summary>The game's pickaxe: stone and metal, and it digs.</summary>
    public static readonly ToolClass Pickaxe = new("stone", "Tool_T1_Pickaxe_Scrap_Grassland", 8, 12, 8, 12, 3, true);
    /// <summary>The game's rake: it flattens the ground where it aims, in a base.</summary>
    public static readonly ToolClass Rake = new("rake", "Tool_T0_Rake_Wooden", 0, 0, 0, 500, 3, false) { Use = ToolUse.Flatten };
    /// <summary>The game's mining sieve: stone, metal and wood, and it digs as deep as the game's sieve.</summary>
    public static readonly ToolClass Sieve = new("sieve", "Tool_T6_GoldSieve_Prospector_Wetlands", 14, 20, 14, 20, 3, false);
    /// <summary>The game's glider, in its own slot.</summary>
    public static readonly ToolClass Glider = new("glider", "Tool_Glider_T1", 0, 0, 0, 0, 0, false) { Use = ToolUse.Glide };
    /// <summary>The game's grappling hook, in its own slot.</summary>
    public static readonly ToolClass GrapplingHook = new("grappling-hook", "Tool_Grappling_Hook", 0, 0, 0, 0, 0, false) { Use = ToolUse.Hook };
    /// <summary>The game's simple fishing rod.</summary>
    public static readonly ToolClass FishingRod = new("fishing-rod", "Tool_T1_FishingRod_basic", 0, 0, 0, 0, 0, false) { Use = ToolUse.Fish };
    /// <summary>The game's torch: held, it lights and burns down.</summary>
    public static readonly ToolClass Torch = new("torch", "Tool_Torch01", 3, 1, 1, 3, 0, false) { Use = ToolUse.Light };
    internal static readonly ToolClass[] All = [Axe, Pickaxe, Rake, Sieve, Glider, GrapplingHook, FishingRod, Torch];

    /// <summary>What it does.</summary>
    public ToolUse Use { get; init; } = ToolUse.Harvest;
    /// <summary>It has an item entity with enhancement slots, level and rarity, as the axe's.</summary>
    internal bool Gear => Slots > 0;
}

/// <summary>Shorthands for <see cref="ToolBlock.Harvests"/>.</summary>
public static class Harvest
{
    /// <summary>An axe.</summary>
    public static readonly ToolClass Wood = ToolClass.Axe;
    /// <summary>A pickaxe: stone, metal, and digging.</summary>
    public static readonly ToolClass Stone = ToolClass.Pickaxe;
    /// <summary>A rake: it flattens the ground.</summary>
    public static readonly ToolClass Ground = ToolClass.Rake;
}

/// <summary>What an arrow adds to the bow that shoots it.</summary>
public sealed record AmmoBlock
{
    /// <summary>The power it adds to the bow's. Null: <see cref="Damage"/>'s total, or the kind's own.</summary>
    public int? Power { get; init; }
    /// <summary>The kinds it deals: the shares count, as for a weapon. Null: the kind's own (pierce).</summary>
    public DamageBlock? Damage { get; init; }
    /// <summary>A flight of its own. Null: an arrow's.</summary>
    public IDeliveryBlock? Delivery { get; init; }
}

// ----------------------------------------------------------------------------------------------- how it is made -----

/// <summary>How something is crafted. On an item, a prop or a station it says how that block is made. On its own (in <c>blocks/*.json</c> under <c>"recipes"</c>, or
/// <c>Blocks.Define("name", new RecipeBlock { Output = ... })</c>) it is one more recipe at a station, for any item: a game item at the game's workbench, or an item of yours
/// at a game station. Alone it needs <see cref="Output"/>.</summary>
public sealed record RecipeBlock : IBlock
{
    /// <summary><see cref="Stations.Hand"/>, <see cref="Stations.GemForge"/> (since 1.0), a <c>GameWorkshops</c> constant, a <see cref="StationBlock"/>, or a villager <see cref="NpcBlock"/> (since 1.0).</summary>
    public StationRef Station { get; init; } = Stations.Hand;
    /// <summary>How many one craft gives.</summary>
    public int Makes { get; init; } = 1;
    /// <summary>Item and count: <c>GameItems</c> constants, or an item this mod defines.</summary>
    public IDictionary<ItemRef, int> Needs { get; init; } = new Dictionary<ItemRef, int>();
    /// <summary>Seconds at a timed station. Null: the station's own.</summary>
    public double? Seconds { get; init; }
    /// <summary>What it makes: in a station's <see cref="StationBlock.Recipes"/>, and in a recipe block of its own, where it is needed. Elsewhere a recipe makes the block it is on.</summary>
    public ItemRef? Output { get; init; }
    /// <summary>Fuel: what each cycle burns. It is an input, as in the game's data, and a station with none left stops the same way: charcoal in a forge is one.</summary>
    public IDictionary<ItemRef, int> Burns { get; init; } = new Dictionary<ItemRef, int>();
    /// <summary>A player crafts it only under a roof, the game's rule for most bench recipes. A station that works on its own doesn't check it, so its recipes refuse it.</summary>
    public bool? Sheltered { get; init; }
    /// <summary>The comfort level it asks of whoever makes it.</summary>
    public int? Comfort { get; init; }
    /// <summary>Props that have to stand near the station: blocks that <see cref="PropBlock.Provides"/> one, by handle or name (<c>"other-mod:name"</c> for another's). At most 8. A craft at a station
    /// the prop is not near is refused. This is for manual stations: the game's automated factory craft path has no nearby-prop context, so factory recipes refuse this field.
    /// The prop's block has to be in the game's table first: see <see cref="PropBlock.Provides"/>.</summary>
    public IReadOnlyList<PropRef>? NeedsProps { get; init; }
    /// <summary>Its name in the menu of a station with tabs of its own (<see cref="MenuBlock.Tabs"/>, <see cref="StationMenus.Define"/>): letters, digits, '.', '_' and '-',
    /// at most 64, no colon. One recipe of your mod per key at a station. Only for a recipe at a station with a workshop of its own; it changes nothing of the recipe itself.</summary>
    public string? MenuKey { get; init; }
    /// <summary>A fixed GUID (and so recipe id) in place of the one Kiln derives: <c>BlockIdentity.Legacy(guid)</c>, for a recipe another loader made. Null: derived.
    /// Since 0.2.0-dev.30.5 (mod API 0.2.14).</summary>
    public BlockIdentity? Identity { get; init; }
    /// <summary>The tab of the game's crafting menu that lists it, one the game has: <c>CraftingGroups.Carpenter.Essentials</c>. Its workshop is the
    /// <see cref="Station"/>'s (<see cref="Stations.Hand"/>: <c>CraftingGroups.Hand</c>). Null: Kiln picks the place, beside recipes that make the same kind of
    /// thing. A player's menu without that tab lists it there too, and the recipe's definition warns. Since 0.2.0-dev.30.5 (mod API 0.2.14).</summary>
    public CraftingGroupRef? MenuGroup { get; init; }
    /// <summary>Keeps the game's "crafted once" mark of the recipe, as its own recipes have it; a <see cref="KnowledgeBlock"/> with <see cref="KnowledgeTrigger.Craft"/> puts the
    /// recipe in the game's knowledge table, which the mark reads. False: no mark. Since 0.2.0-dev.30.5 (mod API 0.2.14).</summary>
    public bool TrackCrafted { get; init; }
    /// <summary>Who has it in the crafting menu. Null or <c>"always"</c>: every player whose game would list a game recipe with these ingredients (some ingredients
    /// count only once the player has picked one up). <c>"knowledge:&lt;name&gt;"</c>: a player who has that knowledge, one your mod's
    /// <c>quests/*.json</c> declares under <c>"knowledge"</c> (a bool or a counter; another mod's: <c>"knowledge:other-mod:name"</c>). It is the requirement the game's own
    /// recipes have, so the menu follows it as theirs. Grant it with <c>Knowledge.Grant</c> or a quest's action. Since 0.2.0-dev.33.28. Since 1.0 also
    /// <c>"start"</c> (listed from the start, also before anything was picked up) and <c>"pickup:&lt;item&gt;"</c> or <c>"pickup:a,b"</c> (a player who has picked
    /// up one of those items: <c>GameItems</c> constants or your own items).</summary>
    public string? Unlock { get; init; }
}

public static partial class Stations
{
    /// <summary>The player's own crafting menu.</summary>
    public const string Hand = "hand";
    /// <summary>The game's Gem Forges, all of them: those in the world, the ones players place, both sizes. The game has no recipes there; a mod's
    /// are in one crafting menu of their own that the forge's screen offers ("Craft"), for every mod together. The forge's own four actions stay
    /// as they are. Since 1.0.</summary>
    public const string GemForge = "gem-forge";
}

/// <summary>Where a recipe is crafted: <c>"hand"</c>, <c>"gem-forge"</c>, a workshop's <c>"0x…"</c> id, a station block, or a villager block by handle or name.</summary>
/// <param name="Value">The place as written: <c>"hand"</c>, <c>"gem-forge"</c>, a workshop's <c>"0x…"</c> id, or a station or villager block's name.</param>
[JsonConverter(typeof(StationRefConverter))]
public readonly record struct StationRef(string Value)
{
    /// <summary>A place by name: <c>"hand"</c> (<see cref="Stations.Hand"/>), a workshop's <c>"0x…"</c> id or a <c>GameWorkshops</c> constant, or a station or villager block's name.</summary>
    public static implicit operator StationRef(string value) => new(value);
    /// <summary>The station that <see cref="Blocks.Define{T}"/> returned.</summary>
    public static implicit operator StationRef(BlockHandle<StationBlock> handle) => new(handle.ToString());
    /// <summary>The villager that <see cref="Blocks.Define{T}"/> returned. Since 1.0.</summary>
    public static implicit operator StationRef(BlockHandle<NpcBlock> handle) => new(handle.ToString());
    /// <summary>The place as written, the same as <see cref="Value"/>.</summary>
    public override string ToString() => Value;
}

// ---------------------------------------------------------------------------------------------- how it is found -----

/// <summary>Where it can be found, besides being made.</summary>
public sealed record LootBlock
{
    /// <summary>It is rolled in chests and world pickups where this item is, with its chances. Null: it is not rolled.</summary>
    public ItemRef? Like { get; init; }
    /// <summary>The fewest in the stack a roll gives. Needs <see cref="Like"/>. At least 1.</summary>
    public int? StackMin { get; init; }
    /// <summary>The most in the stack a roll gives. Needs <see cref="Like"/>. Not below <see cref="StackMin"/>.</summary>
    public int? StackMax { get; init; }
    /// <summary>The game's own drop tables it goes into: what enemies and fixed chests hold. For a table of your own, see <see cref="LootTableBlock"/>.</summary>
    public IReadOnlyList<DropPlace>? Tables { get; init; }
    /// <summary>Gear only: a roll gives it a level and rarity of its own, rather than the one fixed level and rarity. The opposite of the crafted-item rule, so it refuses a recipe.</summary>
    public bool Rolled { get; init; }
}

/// <summary>A place in the game's drop tables: where an item goes into a table the game already has.</summary>
public sealed record DropPlace
{
    /// <summary>A table's GUID or a glob over GUIDs.</summary>
    public string? Table { get; init; }
    /// <summary>Every table that drops this item, next to it.</summary>
    public ItemRef? DropsLike { get; init; }
    /// <summary>The fewest it drops at a time. At least 1.</summary>
    public int CountMin { get; init; } = 1;
    /// <summary>The most it drops at a time. Not below <see cref="CountMin"/>.</summary>
    public int CountMax { get; init; } = 1;
    /// <summary>0..1.</summary>
    public double Chance { get; init; } = 1;
    /// <summary>Weight where the table picks one of several.</summary>
    public double Weight { get; init; } = 1;
}
