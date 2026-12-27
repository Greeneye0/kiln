// SPDX-License-Identifier: MIT
// The blocks: what a mod author writes, in C# and (the same shape) in blocks/*.json. docs/kiln/modding/blocks.md.
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Something <see cref="Blocks.Define{T}"/> takes: a spell, a weapon, a status, an effect.</summary>
public interface IBlock { }

/// <summary>How a spell, an attack or an ability reaches what it affects: <see cref="ProjectileBlock"/>, <see cref="SelfBlock"/>, <see cref="AroundBlock"/>, <see cref="ConeBlock"/>, <see cref="BeamBlock"/>, <see cref="ZoneBlock"/>, <see cref="ChainBlock"/>, <see cref="SummonBlock"/>.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(ProjectileBlock), "projectile")]
[JsonDerivedType(typeof(SelfBlock), "self")]
[JsonDerivedType(typeof(AroundBlock), "around")]
[JsonDerivedType(typeof(ConeBlock), "cone")]
[JsonDerivedType(typeof(BeamBlock), "beam")]
[JsonDerivedType(typeof(ZoneBlock), "zone")]
[JsonDerivedType(typeof(ChainBlock), "chain")]
[JsonDerivedType(typeof(SummonBlock), "summon")]
[JsonDerivedType(typeof(GameDelivery), "game")]
public interface IDeliveryBlock { }

/// <summary>A spell's delivery that is the game's own: the projectile, beam or meteor of the game spell the spell is <see cref="SpellBlock.Like"/>, with
/// its own hit (its damage kinds from <see cref="SpellBlock.Damage"/>). Only a spell like a game spell takes it. In JSON <c>{ "type": "game" }</c>.</summary>
public sealed record GameDelivery : IDeliveryBlock
{
    /// <summary>The one value: keep the game spell's delivery.</summary>
    public static readonly GameDelivery Keep = new();
}

// ---------------------------------------------------------------------------------------------------- effects -----

/// <summary>
/// What happens. The same effect plugs in everywhere: a spell's delivery, a weapon's <see cref="WeaponBlock.OnHit"/>, a status's
/// <see cref="StatusBlock.OnApply"/>, <see cref="StatusBlock.OnTick"/> and <see cref="StatusBlock.OnExpire"/>.
/// The parts run in this order: <see cref="Chance"/> decides, <see cref="Area"/>, <see cref="Spawns"/>, <see cref="Vfx"/>, <see cref="Sound"/>,
/// <see cref="Damage"/> with <see cref="Knockback"/> and <see cref="Flinch"/>, <see cref="Heal"/> and <see cref="Restores"/>, <see cref="Removes"/>,
/// <see cref="Applies"/>, <see cref="Then"/>. Where there is no target (the place a projectile stopped), only an area, a spawn, a VFX and a
/// sound can happen.
/// </summary>
[BlockClients(ClientsLevel.None)]
public sealed record EffectBlock : IBlock
{
    /// <summary>Damage to the target. On a spell the first one is its main hit: it is the number the spell's tooltip shows
    /// and the staff's power adds to it, unless <see cref="DamageBlock.Flat"/>. Everywhere else it is exactly this number.
    /// The target's armour and the attacker's stats apply after it, as for every hit in the game.</summary>
    public DamageBlock? Damage { get; init; }

    /// <summary>Health given to the target.</summary>
    public int? Heal { get; init; }

    /// <summary>A status put on the target.</summary>
    public StatusApply? Applies { get; init; }

    /// <summary>How far the hit pushes the target. Without <see cref="Damage"/> this is a hit for 0.</summary>
    public Knockback Knockback { get; init; } = Knockback.None;

    /// <summary>How the target flinches.</summary>
    public Flinch Flinch { get; init; } = Flinch.Light;

    /// <summary>0..1: the whole effect happens this often. Null: always.</summary>
    public double? Chance { get; init; }

    /// <summary>Who it is for: what the trigger gives it (what was hit, who has the status), or the caster, whoever wields the weapon or cast the spell.</summary>
    public EffectOn On { get; init; } = EffectOn.Target;

    /// <summary>Everything around the place the effect happens gets <see cref="AreaBlock.Effects"/>.</summary>
    public AreaBlock? Area { get; init; }

    /// <summary>More effects, run after this one on the same target.</summary>
    public IReadOnlyList<EffectRef>? Then { get; init; }

    /// <summary>Statuses taken off the target: blocks of a mod, or <c>GameBuffs</c> constants.</summary>
    public IReadOnlyList<StatusRef>? Removes { get; init; }

    /// <summary>Every debuff of these kinds taken off the target (<see cref="BuffTag"/>: <c>"poison"</c>, <c>"fire"</c>,
    /// <c>"frost"</c>, <c>"slow"</c>, <c>"bleed"</c>, <c>"shroud"</c>, <c>"stun"</c>, <c>"wet"</c>, or a mod's own tag), as
    /// <c>Abilities.RemoveBuffsTagged</c> does: an antidote is <c>Cleanses = [BuffTag.Poison]</c>. The server takes them off a
    /// step after the effect happens, so a status of that kind this same effect applies goes too. Since 0.2.0-dev.32.37.</summary>
    public IReadOnlyList<BuffTag>? Cleanses { get; init; }

    /// <summary>Mana, stamina and health given to the target. <c>Restore.Mana(20)</c>.</summary>
    public RestoreBlock? Restores { get; init; }

    /// <summary>Revives the target when it is a downed player: the game's own revive outcome, as when a friend has finished
    /// holding revive, with no hold (<c>Players.Revive</c>), credited to the caster. <c>Revives = new PlayerReviveBlock { Health =
    /// 0.5 }</c>, JSON <c>"revives": { "health": 0.5 }</c>. In an <see cref="Area"/> or a zone that affects friends it reaches
    /// the downed friends in it too (the area's other parts skip them: they have no health). Anyone not downed is left as
    /// they are. It runs on the server a step after the effect. Since 0.2.0-dev.33.23.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PlayerReviveBlock? Revives { get; init; }

    /// <summary>Spawned at the target, or at the place: a <c>GameTemplates</c> constant or a template's GUID.</summary>
    public TemplateRef? Spawns { get; init; }

    /// <summary>A VFX at the target or the place. It rides on a hidden entity that lives as long as the VFX takes. In a status's <see cref="StatusBlock.OnApply"/> the buff plays it.</summary>
    [ClientsModWhen(VfxRef.OwnName)]
    public VfxRef? Vfx { get; init; }

    /// <summary>A sound at the target or the place, for everyone near it who has Kiln.</summary>
    [ClientsModWhen("^(?![0-9a-fA-F]{8}-)[^:]+$")]
    public SoundRef? Sound { get; init; }

    /// <summary>A full-screen effect for the target, when it is a player, or for the players near the place. It needs <c>Seconds</c>.</summary>
    public ScreenRef? Screen { get; init; }

    /// <summary>An ability the target casts, as if from code: its costs and cooldown apply, and a cast that is refused does nothing. With <see cref="On"/> = caster: whoever wields, wears or cast.</summary>
    public AbilityRef? Casts { get; init; }

    /// <summary>What a cast that is refused gives back, and what one that is not takes besides: an item's use.</summary>
    internal (string Item, int Took, int More)? CastsFrom { get; init; }

    /// <summary>The spell's charges a cast takes besides the one the game takes.</summary>
    internal (string Item, int Count)? TakesCharges { get; init; }

    /// <summary>A mod's <c>[ImpactNative]</c> method, called first, in the effect's own program, the moment the effect happens:
    /// <c>Run = Natives.OnHit</c> (the build's <see cref="NativeRef"/>), JSON <c>"run": "&lt;modid&gt;.&lt;Name&gt;"</c>. Its parameters are bound
    /// by name: <c>self</c> (the effect's own entity), <c>target</c>, <c>attacker</c> or <c>caster</c> (the caster), <c>position</c> (the target's,
    /// <c>Vector3</c>), <c>attackMod</c> (<c>ref float</c>: this effect's hit, which <see cref="Damage"/> deals with it) and <c>damage</c>
    /// (<c>ref DamageSetup</c>: the same hit's); any other name, or a required one with nothing to bind here, is a build error (lint
    /// KL340). When it returns false the rest of this effect, <see cref="Then"/> included, does not happen. Since 0.2.0-dev.29.</summary>
    public NativeRef? Run { get; init; }

    /// <summary>Where the effect's place is: where it happens (<see cref="PlaceAt.Here"/>, the default), or the point the
    /// caster aims at (<see cref="PlaceAt.Aim"/>: the camera's view ray, the first surface within <see cref="AimRange"/>,
    /// else the ground below its end, as <c>Players.AimPoint</c> finds it). It moves what happens at a place: <see cref="Area"/>,
    /// <see cref="Spawns"/>, <see cref="Vfx"/>, <see cref="Sound"/>, <see cref="Dig"/> and <see cref="Teleport"/>'s
    /// <see cref="TeleportTo.Place"/>; what happens to the target (damage, heal, statuses) stays on the target. When the caster
    /// is no player or there is no aim to be had (nothing on the ground within reach), the place is where it happens.
    /// Since 0.2.0-dev.32.37.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public PlaceAt At { get; init; } = PlaceAt.Here;

    /// <summary>With <see cref="At"/> = <see cref="PlaceAt.Aim"/> or <see cref="Teleport"/> to the aim: how far the caster's
    /// view reaches, in metres (more than 0, at most 200). Null: 50. Since 0.2.0-dev.32.37.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public float? AimRange { get; init; }

    /// <summary><see cref="AimRange"/>, or its default.</summary>
    internal float AimReach => AimRange ?? 50;

    /// <summary>The target (with <see cref="On"/> = caster, the caster) is moved: to the caster's aim, or to the effect's
    /// place, by the game's own teleport with its ground search. Since 0.2.0-dev.32.37.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TeleportBlock? Teleport { get; init; }

    /// <summary>The caster gets back shares of the damage the hit that triggered this effect actually dealt (after armour,
    /// what the target lost), as the game's own leech perks do: in a weapon's, armour's, perk's or talent's
    /// <c>OnHit</c> or <c>OnKill</c>. Since 0.2.0-dev.32.37.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LeechBlock? Leech { get; init; }

    /// <summary>The ground at the effect's place is dug out, the way a bomb's crater is (the game's terraforming), owned by the
    /// caster: Kiln's protection zones and, for a player, the game's terraform and base rights apply. Since 0.2.0-dev.32.37.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DigBlock? Dig { get; init; }

    /// <summary>Items given to the target (with <see cref="On"/> = caster, the caster): <c>new GiveBlock { Item = "mana-shard", Count = 2 }</c>.
    /// What does not fit drops at their feet. Since 0.2.0-dev.32.37.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GiveBlock? Gives { get; init; }

    /// <summary>Effects that run when this effect could not happen (since 0.2.0-dev.32.37): its <see cref="Teleport"/> was
    /// refused (in the way, no ground, outside the world, not known now) or did not move the target, its sighted
    /// <see cref="Dig"/> was blocked, or with <see cref="At"/> = <see cref="PlaceAt.Aim"/> (or a teleport to the aim) the caster
    /// had no aim. They run on the server a step or a few later, on the teleport's target (for a dig and a missing aim with no
    /// target, the caster), with the same caster: <c>OnFail = [new EffectBlock { On = EffectOn.Caster, Restores = Restore.Mana(20) }]</c>
    /// gives a blink's mana back. With OnFail set, an effect at the aim that finds none does not happen where it is (without
    /// it, it does, as before, except a <see cref="Dig"/> or a <see cref="Teleport"/> to the place, which never happen at the caster for want of an aim);
    /// <c>[]</c> just refuses. C# sees each failure as an <see cref="EffectFailedEvent"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EffectRef>? OnFail { get; init; }
}

/// <summary>An area: who is in it is found when it happens.</summary>
public sealed record AreaBlock
{
    /// <summary>Metres.</summary>
    public required float Radius { get; init; }
    /// <summary>Whom the area reaches: enemies of the caster (the default) or its friends, as the game's own enemy and friend checks tell.</summary>
    public AreaAffects Affects { get; init; } = AreaAffects.Enemies;
    /// <summary>Whether breakable props in the area also take its damage: <see cref="PropTargets.None"/> (default, creatures only),
    /// <see cref="PropTargets.Props"/> (crates, barrels, pots, furniture; leaves crops and wild plants alone), or
    /// <see cref="PropTargets.PropsAndPlants"/>. Hits run through the game's own damage path credited to the caster, so Flame Altar
    /// base permissions and destructible rules apply as they do for a player's own swing. Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PropTargets HitProps { get; init; } = PropTargets.None;
    /// <summary>What each one in the area gets.</summary>
    public required IReadOnlyList<EffectRef> Effects { get; init; }
    /// <summary>A VFX where the area is, once. A game VFX with a <c>radius</c> parameter draws at <see cref="Radius"/> unless its parameters say otherwise (since 0.2.0-dev.32.37; by name only when
    /// the reference sets something else too);
    /// <see cref="VfxRef.Size"/> and <see cref="VfxRef.Tint"/> change any VFX that has a size or a colour.</summary>
    [ClientsModWhen(VfxRef.OwnName)]
    public VfxRef? Vfx { get; init; }
}

/// <summary>Which destructible props an area effect also hits in addition to creatures (since 1.0). Default:
/// <see cref="None"/> (creatures only, preserving prior behaviour). Hits run through the game's own damage path credited
/// to the caster, so Flame Altar base permissions and destructible rules match a player's own tool or weapon swing.</summary>
public enum PropTargets
{
    /// <summary>Do not hit props (creatures only). The default.</summary>
    None = 0,
    /// <summary>Hit breakable props (crates, barrels, pots, furniture) while leaving crops and wild plants
    /// (templates carrying <c>SpawnTime</c>) untouched.</summary>
    Props = 1,
    /// <summary>Hit breakable props, crops and wild plants alike.</summary>
    PropsAndPlants = 2,
}

/// <summary>Plain-English display names for <see cref="PropTargets"/>. Since 1.0.</summary>
public static class PropTargetNames
{
    /// <summary>Plain-English label for <paramref name="targets"/> (never null or empty).</summary>
    public static string DisplayName(this PropTargets targets) => targets switch
    {
        PropTargets.None => "None",
        PropTargets.Props => "Props",
        PropTargets.PropsAndPlants => "Props and plants",
        _ => targets.ToString(),
    };
}

/// <summary>Who an <see cref="EffectBlock"/> is for.</summary>
public enum EffectOn
{
    /// <summary>What the trigger gives it: what was hit, who has the status.</summary>
    Target,
    /// <summary>The caster: whoever wields the weapon or cast the spell.</summary>
    Caster,
}

/// <summary>Whom an area, a cone, a beam, a zone or a chain reaches, judged from the caster by the game's own enemy and friend checks.</summary>
public enum AreaAffects
{
    /// <summary>Whoever is an enemy of the caster.</summary>
    Enemies,
    /// <summary>Whoever is a friend of the caster.</summary>
    Friends,
}

/// <summary>How hard a hit makes its target flinch: the game's hit reaction, by its number.</summary>
public enum Flinch
{
    /// <summary>No flinch.</summary>
    None = 0,
    /// <summary>The lightest flinch.</summary>
    VeryLight = 1,
    /// <summary>A light flinch. What an effect does when it says nothing.</summary>
    Light = 2,
    /// <summary>A medium flinch.</summary>
    Medium = 3,
    /// <summary>A heavy flinch.</summary>
    Heavy = 4,
    /// <summary>The stagger of a boss's hit. Since 0.2.0-dev.32.37.</summary>
    Boss = 5,
    /// <summary>A long stun: the game's own stun of a creature (its stunned state). With no damage it stuns and hurts nothing. Since 0.2.0-dev.32.37.</summary>
    LongStun = 6,
    /// <summary>The stun of a trap. Since 0.2.0-dev.32.37.</summary>
    TrapStun = 7,
    /// <summary>The target is thrown into the air. Since 0.2.0-dev.32.37.</summary>
    ThrowIntoAir = 9,
}

/// <summary>How far a hit pushes its target: the game's push-back strength, by its number. The two <c>Pull</c> values pull the target instead.</summary>
public enum Knockback
{
    /// <summary>No push. The default.</summary>
    None = 0,
    /// <summary>A small push.</summary>
    Small = 1,
    /// <summary>A normal push.</summary>
    Normal = 2,
    /// <summary>A big push.</summary>
    Big = 3,
    /// <summary>A very big push.</summary>
    VeryBig = 4,
    /// <summary>A very small push, smaller than <see cref="Small"/>.</summary>
    VerySmall = 5,
    /// <summary>A small pull instead of a push.</summary>
    PullSmall = 6,
    /// <summary>A normal pull instead of a push.</summary>
    PullNormal = 7,
}

/// <summary>Damage per kind. <c>Damage.Ice(40)</c>, <c>Damage.Ice(30) + Damage.Fire(10)</c>.</summary>
public sealed record DamageBlock
{
    /// <summary>Cutting damage.</summary>
    public float Cut { get; init; }
    /// <summary>Piercing damage.</summary>
    public float Pierce { get; init; }
    /// <summary>Blunt damage.</summary>
    public float Blunt { get; init; }
    /// <summary>Fire damage.</summary>
    public float Fire { get; init; }
    /// <summary>Ice damage.</summary>
    public float Ice { get; init; }
    /// <summary>Shroud damage.</summary>
    public float Shroud { get; init; }
    /// <summary>Lightning damage.</summary>
    public float Lightning { get; init; }
    /// <summary>Poison damage.</summary>
    public float Poison { get; init; }
    /// <summary>Damage to wood, the game's own <c>woodDamage</c> in the hit's damage distribution. Whole numbers; <see cref="Total"/> leaves it out.</summary>
    public int Wood { get; init; }
    /// <summary>Damage to stone, the game's own <c>stoneDamage</c> in the hit's damage distribution: it hurts terrain, rocks and structures,
    /// not creatures or players (an earth spell that should hurt them deals <see cref="Blunt"/>). Whole numbers; <see cref="Total"/> leaves it out.</summary>
    public int Stone { get; init; }
    /// <summary>Damage to metal, the game's own <c>metalDamage</c> in the hit's damage distribution. Whole numbers; <see cref="Total"/> leaves it out.</summary>
    public int Metal { get; init; }
    /// <summary>Explosion damage, the game's own <c>explosionDamage</c> in the hit's damage distribution. Whole numbers; <see cref="Total"/> leaves it out.</summary>
    public int Explosion { get; init; }

    /// <summary>On a spell: exactly this number, with no share of the staff's power. Elsewhere damage is flat anyway.</summary>
    public bool Flat { get; init; }

    /// <summary>More damage of these kinds as a share of the target's maximum health, found when the hit lands (each tick of
    /// a status anew, so a target whose maximum changed takes the share of its maximum now): <c>{ "poison": 0.02 }</c> is 2%
    /// of it as poison damage. It is part of the same hit as the numbers above, so it goes wherever they go: the caster's
    /// damage bonuses, the target's resistances and armour, and the game's own damage number of the kind. Only an effect's
    /// damage takes it (a spell's, a status's, a weapon's <c>onHit</c>), not a spell's or a weapon's own item damage.
    /// <see cref="MaxHealthCap"/> bounds it; <see cref="Elite"/> and <see cref="Boss"/> give elites and bosses their own share or cap.
    /// Since 0.2.0-dev.33.23.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DamageShares? MaxHealthShare { get; init; }

    /// <summary>The most the <see cref="MaxHealthShare"/> part of one hit deals, all its kinds together (several kinds keep their
    /// proportions under it). Taken before resistances, as the share itself is. Null: no cap. Since 0.2.0-dev.33.23.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? MaxHealthCap { get; init; }

    /// <summary>What an elite takes instead: its own <see cref="MaxHealthPart.MaxHealthShare"/> and/or <see cref="MaxHealthPart.MaxHealthCap"/>
    /// (what it leaves out is the ordinary one). A boss without its own <see cref="Boss"/> values takes these too. Elites and bosses are
    /// told from the game's data: a boss has the game's <c>Boss</c> component, an elite is named so by the game (<c>CreatureRanks.IsElite</c>).
    /// Since 0.2.0-dev.33.23.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MaxHealthPart? Elite { get; init; }

    /// <summary>What a boss takes instead: its own share and/or cap (what it leaves out is <see cref="Elite"/>'s, else the ordinary one).
    /// <c>"boss": { "maxHealthCap": 150 }</c>. Since 0.2.0-dev.33.23.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MaxHealthPart? Boss { get; init; }

    /// <summary>The damage <see cref="MaxHealthShare"/> adds to one hit on a target with <paramref name="maxHealth"/> maximum health that is
    /// <paramref name="rank"/>, per kind: the share of the part that rank takes (<see cref="Elite"/>, <see cref="Boss"/>, else the ordinary
    /// one), within its cap, before the caster's damage bonuses and the target's resistances and armour, as a hit computes it when it lands.
    /// Only the kinds' numbers are set; 0 without a share or a maximum. With <c>Combat.GetHealth(target)?.Max</c> and
    /// <c>CreatureRanks.Of(target)</c> it says what the next hit on that target adds. Since 0.2.0-dev.33.23.</summary>
    /// <param name="maxHealth">The target's maximum health.</param>
    /// <param name="rank">What the target is (<c>CreatureRanks.Of</c>); null when that is not known: kind by kind the smallest of the
    /// ordinary, elite and boss parts, as a hit takes then.</param>
    /// <exception cref="ArgumentException">A share or a cap is negative or not a number (the block would not compile); the message names
    /// its field.</exception>
    /// <remarks>One hit's share is never more than 1,000,000,000 (all its kinds together), whatever the share and the cap say: the game
    /// turns a hit's damage into whole health points.</remarks>
    public DamageBlock MaxHealthShareFor(int maxHealth, CreatureRank? rank) => MaxHealthShares.For(this, maxHealth, rank);

    /// <summary>The damage <see cref="MaxHealthShare"/> adds to the next hit on <paramref name="target"/>, per kind: its maximum health
    /// (the game's <c>Health_Max</c>, which a hit reads when it lands) and its rank (<c>CreatureRanks.Of(target)</c>) now, through
    /// <see cref="MaxHealthShareFor(int, CreatureRank?)"/>. 0 without a share (the target is then not read) or for a target without
    /// health. Server side, on the tick thread (a hit's own read happens in the world's step). Since 0.2.0-dev.33.23.</summary>
    /// <param name="target">The creature or player the hit lands on.</param>
    /// <exception cref="ArgumentException">A share or a cap is negative or not a number; the message names its field.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">The game's health is not readable on this build.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.combat")]
    public DamageBlock MaxHealthShareFor(EntityId target) => MaxHealthShares.For(this, target);

    /// <summary>The kinds that hurt, added up.</summary>
    [JsonIgnore] public float Total => Cut + Pierce + Blunt + Fire + Ice + Shroud + Lightning + Poison;

    /// <summary>Adds two damages kind by kind. The result is <see cref="Flat"/> if either one is. Shares of maximum health add rank by
    /// rank: for an ordinary target, an elite and a boss, each side's part for that rank (its <see cref="Elite"/> or <see cref="Boss"/>
    /// values, else the next one down) adds kind by kind. When both have a share there, their caps add up (each part was bounded by its
    /// own), and one without a cap leaves the sum without one; when only one has a share there, its cap stays. Several kinds under one
    /// summed cap keep their proportions, so the sum can deal a kind a little more or less than the two hits apart would.</summary>
    public static DamageBlock operator +(DamageBlock a, DamageBlock b)
    {
        var (share, cap, elite, boss) = MaxHealthShares.Sum(a, b);
        return new()
        {
            Cut = a.Cut + b.Cut, Pierce = a.Pierce + b.Pierce, Blunt = a.Blunt + b.Blunt, Fire = a.Fire + b.Fire, Ice = a.Ice + b.Ice,
            Shroud = a.Shroud + b.Shroud, Lightning = a.Lightning + b.Lightning, Poison = a.Poison + b.Poison, Wood = a.Wood + b.Wood,
            Stone = a.Stone + b.Stone, Metal = a.Metal + b.Metal, Explosion = a.Explosion + b.Explosion, Flat = a.Flat || b.Flat,
            MaxHealthShare = share, MaxHealthCap = cap, Elite = elite, Boss = boss,
        };
    }
}

/// <summary>A share of the target's maximum health per damage kind (<see cref="DamageBlock.MaxHealthShare"/>): <c>{ "poison": 0.02 }</c> is
/// 2%. Each is 0 or more (1 is the whole maximum). Since 0.2.0-dev.33.23.</summary>
public sealed record DamageShares
{
    /// <summary>Cutting damage.</summary>
    public float Cut { get; init; }
    /// <summary>Piercing damage.</summary>
    public float Pierce { get; init; }
    /// <summary>Blunt damage.</summary>
    public float Blunt { get; init; }
    /// <summary>Fire damage.</summary>
    public float Fire { get; init; }
    /// <summary>Ice damage.</summary>
    public float Ice { get; init; }
    /// <summary>Shroud damage.</summary>
    public float Shroud { get; init; }
    /// <summary>Lightning damage.</summary>
    public float Lightning { get; init; }
    /// <summary>Poison damage.</summary>
    public float Poison { get; init; }

    /// <summary>The shares added up.</summary>
    [JsonIgnore] public float Total => Cut + Pierce + Blunt + Fire + Ice + Shroud + Lightning + Poison;
}

/// <summary>An elite's or a boss's own share of maximum health and cap (<see cref="DamageBlock.Elite"/>, <see cref="DamageBlock.Boss"/>):
/// <c>"boss": { "maxHealthShare": { "poison": 0.01 }, "maxHealthCap": 150 }</c>. What it leaves out (null) is taken from the next one down.
/// Since 0.2.0-dev.33.23.</summary>
public sealed record MaxHealthPart
{
    /// <summary>The share of the target's maximum health per kind, instead of the next one down's.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DamageShares? MaxHealthShare { get; init; }
    /// <summary>The cap, instead of the next one down's.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? MaxHealthCap { get; init; }
}

/// <summary>Shorthands for <see cref="DamageBlock"/>.</summary>
public static class Damage
{
    /// <summary>A <see cref="DamageBlock"/> of <paramref name="n"/> cutting damage.</summary>
    public static DamageBlock Cut(float n) => new() { Cut = n };
    /// <summary>A <see cref="DamageBlock"/> of <paramref name="n"/> piercing damage.</summary>
    public static DamageBlock Pierce(float n) => new() { Pierce = n };
    /// <summary>A <see cref="DamageBlock"/> of <paramref name="n"/> blunt damage.</summary>
    public static DamageBlock Blunt(float n) => new() { Blunt = n };
    /// <summary>A <see cref="DamageBlock"/> of <paramref name="n"/> fire damage.</summary>
    public static DamageBlock Fire(float n) => new() { Fire = n };
    /// <summary>A <see cref="DamageBlock"/> of <paramref name="n"/> ice damage.</summary>
    public static DamageBlock Ice(float n) => new() { Ice = n };
    /// <summary>A <see cref="DamageBlock"/> of <paramref name="n"/> shroud damage.</summary>
    public static DamageBlock Shroud(float n) => new() { Shroud = n };
    /// <summary>A <see cref="DamageBlock"/> of <paramref name="n"/> lightning damage.</summary>
    public static DamageBlock Lightning(float n) => new() { Lightning = n };
    /// <summary>A <see cref="DamageBlock"/> of <paramref name="n"/> poison damage.</summary>
    public static DamageBlock Poison(float n) => new() { Poison = n };
}

// --------------------------------------------------------------------------------------------------- statuses -----

/// <summary>A buff or debuff: its own block, made of effects. Shown in the game's buff bar with its name and time.</summary>
public sealed record StatusBlock : IBlock, ITweakable
{
    /// <summary>The status's name, as players read it in the buff bar. Required.</summary>
    public required string Name { get; init; }
    /// <summary>What the status does, as players read it. Null: none, not the look's.</summary>
    public string? Description { get; init; }
    /// <summary>Texts per language, shown in the buff bar in each player's game language: <c>["fr"] = new ItemTexts { Name = "Engelure", Description = "…" }</c>,
    /// <c>["de"] = …</c>. Only <see cref="ItemTexts.Name"/> and <see cref="ItemTexts.Description"/> are read. A language without its own text, and a text a
    /// language leaves out, show <see cref="Name"/> and <see cref="Description"/> (English). Keys as an item's: <c>"fr"</c>, <c>"pt-BR"</c>, <c>"*"</c>.
    /// Since 0.2.0-dev.33.23.</summary>
    public IReadOnlyDictionary<string, ItemTexts>? Texts { get; init; }
    /// <summary>Seconds it lasts unless whoever applies it says otherwise. Needed unless <see cref="While"/> says when it ends.</summary>
    public double Seconds { get; init; }
    /// <summary>A player has it for as long as they are in this state: any of the game's, <c>PlayerStateId.Gliding</c>, in JSON a name such as <c>"Gliding"</c> or <c>"HangGliding"</c>.</summary>
    public PlayerStateRef? While { get; init; }
    /// <summary>Whether it is a buff or a debuff: the slot it takes in the buff bar, and the look it gets when <see cref="Look"/> names none.</summary>
    public StatusKind Kind { get; init; } = StatusKind.Debuff;
    /// <summary>What it looks like: its icon and body effect. A premade <see cref="StatusLook"/> today; your own with VfxBlock.
    /// Null: a debuff has a timer's icon and a buff a blessing's, and neither has a body effect.</summary>
    public StatusLook? Look { get; init; }
    /// <summary>The icon, when it is not the look's: a <c>GameBuffs</c> constant, whose icon it takes, or a PNG in the mod's folder
    /// (<c>"icons/chill.png"</c>, square, 256x256 as the game's; then <c>clients: mod</c>).</summary>
    [ClientsModWhen("(?i)\\.png$")]
    public string? Icon { get; init; }
    /// <summary>Applied again while it runs: the timer starts over (true), or the new one replaces the old (false).</summary>
    public bool Refreshes { get; init; } = true;

    /// <summary>Stats changed on whoever has it, for as long as they have it: <c>Modifies = { [Stat.MoveSpeed] = -0.5 }</c> is half speed.
    /// Whole-number stats (strength, maximum health, armour) take whole numbers; the rest are shares, 0.1 being 10%.</summary>
    public IDictionary<Stat, double> Modifies { get; init; } = new Dictionary<Stat, double>();

    /// <summary>A VFX on whoever has it, for as long as they have it. It takes the place of the <see cref="Look"/>'s.
    /// A looping <see cref="VfxBlock"/> follows its holder. Each viewer needs the same mod with the status and its VFX.</summary>
    [ClientsModWhen(VfxRef.OwnName)]
    public VfxRef? Vfx { get; init; }

    /// <summary>A full-screen effect on the screen of the player who has it, from when it starts until it ends, then by its fade out.</summary>
    public ScreenRef? Screen { get; init; }

    /// <summary>Runs on whoever has it when it starts.</summary>
    public IReadOnlyList<EffectRef>? OnApply { get; init; }
    /// <summary>Runs on whoever has it every <see cref="TickEvery"/> seconds.</summary>
    public IReadOnlyList<EffectRef>? OnTick { get; init; }
    /// <summary>Seconds between runs of <see cref="OnTick"/>.</summary>
    public double TickEvery { get; init; } = 1;
    /// <summary>Runs on whoever has it when it ends.</summary>
    public IReadOnlyList<EffectRef>? OnExpire { get; init; }

    /// <summary>Runs on what whoever has it hits: the next <see cref="HitsDealtBlock.Hits"/> hits they deal (every hit when it
    /// says none), of the kinds <see cref="HitsDealtBlock.Attacks"/> names, and with <see cref="HitsDealtBlock.Consume"/> the
    /// status ends with the last. The effects' target is what was hit; their caster is whoever has the status. Since
    /// 0.2.0-dev.32.37.</summary>
    public HitsDealtBlock? OnHitDealt { get; init; }

    /// <summary>What kind of status it is (<see cref="BuffTag"/>: <c>"poison"</c>, <c>"frost"</c>, a mod's own): what
    /// <c>BuffTags.Of</c> answers for it, and which <see cref="EffectBlock.Cleanses"/> and <c>Abilities.RemoveBuffsTagged</c>
    /// take it off. Since 0.2.0-dev.32.37.</summary>
    public IReadOnlyList<BuffTag>? Tags { get; init; }

    /// <summary>Game fields this block does not cover, set on the buff it makes: <c>Tweak = { { GameFields.Buffs.HideInUi, true } }</c>. It wins over what the block sets.</summary>
    [JsonConverter(typeof(BuffTweakConverter))]
    public FieldValues Tweak { get; init; } = new();

    /// <summary>The name this block had before a rename. Ids come from the oldest name, so saves keep it.</summary>
    public string? Was { get; init; }

    /// <summary>A shield: damage whoever has it takes is taken from this pool first, until it is used up or the status ends. Since 0.2.0-dev.32.37.</summary>
    public AbsorbBlock? Absorbs { get; init; }

    /// <summary>What it stops whoever has it doing: <see cref="StatusControl.Root"/> (no moving) or <see cref="StatusControl.Stun"/> (a creature stands and does
    /// nothing; a player also has their actions held and cut after the game's player stun stagger unless <see cref="StunPlayers"/> is false). Since 0.2.0-dev.32.37.</summary>
    public StatusControl Controls { get; init; } = StatusControl.None;

    /// <summary>With <see cref="Controls"/> = stun: whether the stun also holds a player's actions. True: full player stun.
    /// As it starts, the player plays the game's trap stagger (<see cref="Flinch.TrapStun"/>, about 1.1 s); for as long as
    /// the status lasts they can't move, glide, dodge, build, attack, cast, block or use items, and whatever of these they
    /// were doing is cut (a glide too, so a player stunned in the air falls). False: roots players only, as before 1.0.
    /// Null: true in a mod made for mod API 1.0.0 or later, false in one made for 0.x (kiln.log says so). Since 1.0.0.</summary>
    public bool? StunPlayers { get; init; }

    /// <summary>A player who has it is invisible while it lasts: the game's own invisibility (<c>Players.SetInvisible</c>), so every client sees
    /// the player disappear, including their own. This hides the body, armour, weapons and attached effects and mutes player sounds.
    /// Add <see cref="Shelter"/> to prevent enemies from targeting the player. Invisibility ends with the status
    /// (its time, a removal, <see cref="BreakOnAction"/>), the player's death or leaving, and the mod's unload. A creature is not touched.
    /// Since 0.2.0-dev.32.37.</summary>
    public bool Invisible { get; init; }

    /// <summary>With <see cref="Invisible"/>, outline the player on their own screen only.
    /// Use #rrggbbaa, where alpha is the strength, for example #92c9ff40. Since 1.0.</summary>
    public string? InvisibleOutline { get; init; }

    /// <summary>A player who has it is no one's target while it lasts: <c>Combat.Shelter</c> (enemies lose track of them and pick another
    /// target, and no creature's hit or debuff lands on them). It ends as <see cref="Invisible"/> does. A creature is not touched.
    /// Since 0.2.0-dev.32.37.</summary>
    public bool Shelter { get; init; }

    /// <summary>The status ends early when whoever has it acts: a player attacks, casts or uses an item (the game's primary, heavy and
    /// secondary actions) or their special ability, or whoever has it deals a hit that takes health. Moving, jumping, dodging, gliding and
    /// interacting don't count, nor does the action that applied it (anything in its first two steps). It is taken off as
    /// <c>Abilities.RemoveBuff</c> does: its <see cref="OnExpire"/> runs. Since 0.2.0-dev.32.37.</summary>
    public bool BreakOnAction { get; init; }

    /// <summary>With <see cref="Controls"/> = stun: who shrugs it off. <see cref="StunImmunity.Boss"/>: bosses; <see cref="StunImmunity.Elite"/>:
    /// elites and bosses. On one of them the status ends as it starts (no stun, no root). Since 0.2.0-dev.32.37.</summary>
    public StunImmunity StunImmune { get; init; } = StunImmunity.None;

    /// <summary>With <see cref="Controls"/> = stun: each stun a creature gets within <see cref="StunDiminish.Window"/> seconds of its earlier ones
    /// lasts less, <see cref="StunDiminish.Factor"/> times the one before (the status's <see cref="Seconds"/>, then half, a quarter...). Null: every
    /// stun lasts its full time. Since 0.2.0-dev.32.37.</summary>
    public StunDiminish? StunDiminish { get; init; }
}

/// <summary>Who a stun does not hold (<see cref="StatusBlock.StunImmune"/>). The game marks a boss with its <c>Boss</c> component (and a boss health bar),
/// and an elite only in its template's name (<c>Enemy_Skeleton_Elite_Melee01_Dungeon</c>): Kiln reads those. Since 0.2.0-dev.32.37.</summary>
public enum StunImmunity
{
    /// <summary>Every creature can be stunned.</summary>
    None = 0,
    /// <summary>Bosses can't.</summary>
    Boss = 1,
    /// <summary>Elites and bosses can't.</summary>
    Elite = 2,
}

/// <summary>Diminishing returns on a stun (<see cref="StatusBlock.StunDiminish"/>): <c>"stunDiminish": { "window": 15, "factor": 0.5 }</c>. A creature's stuns
/// of every status with diminishing returns count together. Since 0.2.0-dev.32.37.</summary>
public sealed record StunDiminish
{
    /// <summary>Seconds a stun counts against the next ones, from when it started. More than 0.</summary>
    public double Window { get; init; } = 15;
    /// <summary>How long each stun lasts against the one before, from 0 (immune after the first, until the window has passed) to less than 1.</summary>
    public double Factor { get; init; } = 0.5;
}

/// <summary>An absorb shield (temporary health) on a status: <c>Absorbs = new AbsorbBlock { Amount = 50, OnAbsorb = [Effects.Burn] }</c>, in JSON
/// <c>"absorbs": { "amount": 50, "types": ["fire"], "onAbsorb": [ { "damage": { "fire": 5 } } ], "color": "#9fd8ff" }</c>. Kiln keeps the pool on the server, per holder and status,
/// and takes each hit's damage from it first (Kiln.Combat's <c>EntityHurtEvent</c>: the damage after armour and resistances). Since 0.2.0-dev.32.37.</summary>
public sealed record AbsorbBlock
{
    /// <summary>The health points it absorbs in all, 1 or more.</summary>
    public required int Amount { get; init; }

    /// <summary>The damage it absorbs: null, every type; else only the share of a hit of these types (the game's own split of the hit). <c>fog</c> is the shroud.</summary>
    public IReadOnlyList<DamageType>? Types { get; init; }

    /// <summary>Runs on whoever dealt a hit the shield absorbed part of: a thorns, a hit back. The holder is its caster.</summary>
    public IReadOnlyList<EffectRef>? OnAbsorb { get; init; }

    /// <summary>The colour of what is left of the pool on its holder's health bars (its own HUD bar and the over-head bars
    /// others see): <c>#rrggbb</c>, <c>#rrggbbaa</c> or a name (white, black, gray, red, green, yellow, orange, cyan). Null:
    /// <see cref="Ui.ShieldBars.DefaultColor"/>, a pale ice blue. Since 0.2.0-dev.32.37.</summary>
    public string? Color { get; init; }
}

/// <summary>What a status stops its holder doing (<see cref="StatusBlock.Controls"/>). Since 0.2.0-dev.32.37.</summary>
public enum StatusControl
{
    /// <summary>Nothing.</summary>
    None = 0,
    /// <summary>No moving: the holder's movement speed goes down by all of it (<c>move-speed: -1</c>). It can still turn, attack and cast.</summary>
    Root = 1,
    /// <summary>A creature stands and does nothing while it lasts: its AI is held off through Kiln.CreatureControl (a hold starts once its current action has
    /// ended), after the game's long stun as it starts. A player (since 1.0.0, when <see cref="StatusBlock.StunPlayers"/> is on) plays the game's trap stagger
    /// instead and has all their <see cref="PlayerActions"/> held, the running ones cut, until the status ends; with
    /// <see cref="StatusBlock.StunPlayers"/> off (the 0.x default) a player is rooted only.</summary>
    Stun = 2,
}

/// <summary>A status's trigger on the hits its holder deals (<see cref="StatusBlock.OnHitDealt"/>): "the next 3 melee hits set
/// the target on fire". It counts each application of the status on its own: applied again, or refreshed with more time, it
/// starts over. Hits count when they take health from another entity and are the game's (a weapon, a spell, a creature's
/// attack, a Kiln spell's or Kiln weapon's delivery), once per creature hit (a weak spot's hit is the creature's); the hits of
/// building-block triggered effects, statuses and abilities, these included, count only with <see cref="CountKilnHits"/>. Since
/// 0.2.0-dev.32.37.</summary>
public sealed record HitsDealtBlock
{
    /// <summary>What happens to what was hit. Their caster is whoever has the status.</summary>
    public required IReadOnlyList<EffectRef> Effects { get; init; }
    /// <summary>How many hits each application gives (at least 1). Null: every hit while it lasts (with <see cref="Consume"/>,
    /// the first).</summary>
    public int? Hits { get; init; }
    /// <summary>Only hits of these kinds count: <c>AttackCategories.Melee</c>, <c>Melee | Magic</c>; in JSON
    /// <c>"melee"</c> or <c>"melee, magic"</c>. None: every kind.</summary>
    public AttackCategories Attacks { get; init; }
    /// <summary>True: the status ends with its last hit (the game's buffs have no stacks: it goes whole).</summary>
    public bool Consume { get; init; }
    /// <summary>True: Kiln's own hits count too (<c>Combat.Damage</c> hits, and the hits of building-block triggered effects,
    /// statuses and abilities, these included): <c>HitDealtOptions.CountKilnHits</c>. Then the trigger's own damage counts as a hit dealt, so bound it with
    /// <see cref="Hits"/> or <see cref="Consume"/>. JSON <c>"countKilnHits": true</c>.</summary>
    public bool CountKilnHits { get; init; }
    /// <summary>Which targets count: everything (<see cref="TriggerTargets.All"/>, the default), creatures and players only
    /// (<see cref="TriggerTargets.Creatures"/>), or objects only (<see cref="TriggerTargets.Objects"/>). Checked via the
    /// game's <c>Movement</c> component. JSON <c>"targets": "creatures"</c>. Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TriggerTargets Targets { get; init; } = TriggerTargets.All;
}

/// <summary>Whether a status is a buff or a debuff.</summary>
public enum StatusKind
{
    /// <summary>A debuff: it takes the buff bar's debuff slot. The default.</summary>
    Debuff,
    /// <summary>A buff: it takes the buff bar's buff slot.</summary>
    Buff,
}

/// <summary>What a status looks like. Premade instances of a block you will also be able to write yourself.</summary>
/// <param name="Key">The name JSON gives this look.</param>
/// <param name="Starter">The game's own status it is made from, by name or <c>0x</c> id: it supplies the icon and body effect.</param>
[JsonConverter(typeof(PremadeConverter<StatusLook>))]
public sealed record StatusLook(string Key, string Starter) : IPremade
{
    /// <summary>The frost slow's icon (a snail) and body effect.</summary>
    public static readonly StatusLook Frost = new("frost", "0x5f5d2f5c");
    /// <summary>The poison icon and body effect.</summary>
    public static readonly StatusLook Poison = new("poison", "0x5f425faf");
    /// <summary>The game's Burning on enemies: its flame icon, and the flames the game puts on the chest of what burns.</summary>
    public static readonly StatusLook Fire = new("fire", "0x25e2886a") { Body = new VfxRef("85e60392-52e2-4488-8653-2d539c18c80c") { Slot = VfxSlot.Chest } };
    internal static readonly StatusLook[] All = [Frost, Poison, Fire];
    /// <summary>A buff's look when it names none: the game's Shroud Resistance buff, a blessing's icon with no body effect, configs or follow-up.</summary>
    internal static readonly StatusLook Blessing = new("blessing", "0xd98a51cb");
    /// <summary>A debuff's look when it names none: the game's Blood Magic Cooldown, a timer's icon with no body effect, configs or follow-up.</summary>
    internal static readonly StatusLook Timer = new("timer", "0xc3c07632");

    /// <summary>What shows on the body, when the starter's own isn't it: a game VFX on a slot. A status's own <see cref="StatusBlock.Vfx"/> takes its place.</summary>
    public VfxRef? Body { get; init; }

    internal static StatusLook Of(StatusBlock s) => s.Look ?? (s.Kind == StatusKind.Buff ? Blessing : Timer);
}

/// <summary>A status to apply: the status, and optionally for how long.</summary>
[JsonConverter(typeof(StatusApplyConverter))]
public sealed record StatusApply
{
    /// <summary>The status to put on.</summary>
    public required StatusRef Status { get; init; }
    /// <summary>Seconds. Null: the status's own <see cref="StatusBlock.Seconds"/>.</summary>
    public double? Seconds { get; init; }

    /// <summary>The status, for its own <see cref="StatusBlock.Seconds"/>.</summary>
    public static implicit operator StatusApply(StatusRef status) => new() { Status = status };
    /// <summary>The status that <see cref="Blocks.Define{T}"/> returned, for its own <see cref="StatusBlock.Seconds"/>.</summary>
    public static implicit operator StatusApply(BlockHandle<StatusBlock> status) => new() { Status = status };
    /// <summary>The status, written inline, for its own <see cref="StatusBlock.Seconds"/>.</summary>
    public static implicit operator StatusApply(StatusBlock status) => new() { Status = status };
    /// <summary>A status by block name, for its own <see cref="StatusBlock.Seconds"/>.</summary>
    public static implicit operator StatusApply(string status) => new() { Status = status };
}

// ----------------------------------------------------------------------------------------------------- spells -----

/// <summary>A staff spell: an item in the stack per charge. A cast takes its <see cref="CastBlock.ManaCost"/> and one charge. The spell is the game's own kind of
/// data (an item that names its cast, what it launches and what that does), so tooltips, perks, rarity, eternal spells and attributes work as on the game's
/// spells; <see cref="Spells.Define"/> is the same block in C#. See docs/kiln/modding/spells.md.</summary>
public sealed record SpellBlock : IBlock, ITweakable
{
    /// <summary>The spell's name, as players read it on its item. Required.</summary>
    public required string Name { get; init; }
    /// <summary>What the spell does, as players read it on its item. Null: none, not the starter's.</summary>
    public string? Description { get; init; }
    /// <summary>Texts per language, shown on its item in each player's game language: <c>["fr"] = new ItemTexts { Name = "Rayon de givre", Description = "…" }</c>,
    /// <c>["de"] = …</c>. Only <see cref="ItemTexts.Name"/> and <see cref="ItemTexts.Description"/> are read. A language without its own text, and a text a
    /// language leaves out, show <see cref="Name"/> and <see cref="Description"/> (English). Keys as an item's: <c>"fr"</c>, <c>"pt-BR"</c>, <c>"*"</c>.
    /// Its <see cref="EternalSpell"/> has texts of its own (<see cref="EternalSpell.Texts"/>). Since 0.2.0-dev.33.23.</summary>
    public IReadOnlyDictionary<string, ItemTexts>? Texts { get; init; }
    /// <summary>How it is cast: animation, timing, costs. On a spell <see cref="Like"/> a game spell, a null <see cref="CastBlock.Animation"/> and
    /// <see cref="CastBlock.ChargeSeconds"/> keep that spell's cast and charge time.</summary>
    public required CastBlock Cast { get; init; }
    /// <summary>How it gets there, and what it does when it does. <see cref="GameDelivery"/> (in JSON <c>{ "type": "game" }</c>) keeps the
    /// <see cref="Like"/> game spell's own projectile, beam or meteor, with its own hit.</summary>
    public required IDeliveryBlock Delivery { get; init; }
    /// <summary>The game spell it starts from, by item name (<c>"Ammo_T5_Spell_Fog_Beam_Channel_lvl30"</c>, a <c>GameItems</c> constant) or GUID: its cast, what
    /// it launches, its look in the hand, its tooltip rows and numbers. What this block says replaces those parts: a <see cref="Delivery"/> of Kiln's launches
    /// Kiln's own projectile from the game spell's cast (<see cref="GameDelivery"/> keeps the game spell's), a <see cref="CastBlock.Animation"/> plays another cast,
    /// <see cref="Damage"/> and <see cref="CastBlock.ManaCost"/> are its numbers. Null: the delivery's look's spell (<see cref="ProjectileLook.HandItem"/>).</summary>
    public string? Like { get; init; }
    /// <summary>The kinds of damage a <see cref="Like"/> spell's own hit deals (its power follows from <see cref="Level"/>), when it keeps the game spell's delivery
    /// (<see cref="GameDelivery"/>). Any other delivery says its damage in its effects. Null: the game spell's.</summary>
    public DamageBlock? Damage { get; init; }
    /// <summary>Its rarity: the colour and how many enhancements it has (one more than the rank). Null: the starter's (a plain spell is common).</summary>
    public Rarity? Rarity { get; init; }
    /// <summary>Its enhancements, as <see cref="WeaponBlock.Perks"/>: a game perk by name or GUID, a <see cref="PerkBlock"/> of this mod, <c>none</c>. The game
    /// spawns the unlocked ones while the spell is the equipped one (its stat perks act then; a perk block's OnHit runs on that player's hits).</summary>
    public IReadOnlyList<PerkRef>? Perks { get; init; }
    /// <summary>What having it selected adds, as <see cref="WeaponStats.Bonus"/>: <c>{ [EquipBonus.MagicDamage] = 0.05 }</c>, with the game's tooltip row. A game spell
    /// item names no equipment impact, so the game runs nothing of its configs on the player; a spell with a bonus names the one staffs and worn gear run
    /// (the game's equipment program), which the game starts for the spell slot while a staff is the weapon in use with this spell selected, and stops when
    /// either goes (lab, server 27235125: a spell's Health 40 raised a player's max health 100 to 140 with a staff in hand and back to 100
    /// when the staff was put away). A mod's own attribute (<see cref="EquipBonus.Of(ModAttribute, ModAttributeSlot)"/>) is the spell item's mod
    /// attribute bonus, applied while the spell is in the player's spell slot (the game's own activation of the slot, as for arrows).</summary>
    public IDictionary<EquipBonus, double>? Bonus { get; init; }
    /// <summary>Its eternal twin: <c>&lt;name&gt;-eternal</c>, a spell that is never used up, has one item of its own (its rolled attributes, upgrades and perks
    /// stay with it), and the numbers given here. Null: none.</summary>
    public EternalSpell? Eternal { get; init; }
    /// <summary>What happens to the caster the moment it leaves the staff.</summary>
    public IReadOnlyList<EffectRef>? OnCast { get; init; }
    /// <summary>The spell's item level. Its power follows from the main damage, so this only shows in the tooltip.</summary>
    public int Level { get; init; } = 1;
    /// <summary>Charges in one stack.</summary>
    public int MaxCharges { get; init; } = 500;
    /// <summary>How it is crafted. <see cref="RecipeBlock.Makes"/> is how many charges one craft gives.</summary>
    public RecipeBlock? Recipe { get; init; }
    /// <summary>Game fields this block does not cover, set on the item it makes: <c>Tweak = { { GameFields.Items.MaxStackSize, 5 } }</c>. It wins over what the block sets.</summary>
    [JsonConverter(typeof(ItemTweakConverter))]
    public FieldValues Tweak { get; init; } = new();

    /// <summary>The name this block had before a rename. Ids come from the oldest name, so saves keep it.</summary>
    public string? Was { get; init; }
}

/// <summary>The eternal twin of a <see cref="SpellBlock"/>: the game's eternal spells are never used up, have an item of their own (rolled attributes, rarity
/// upgrades and perks stay with that item), one level, and stronger numbers. The twin casts as its spell does (the same cast and delivery) with the numbers given
/// here. Its id is <c>&lt;mod&gt;:&lt;name&gt;-eternal</c>.
/// <para>Overrides (since 0.2.0-dev.32.37): <see cref="Damage"/> as a multiplier, <see cref="Cast"/>, <see cref="Delivery"/> and the extra effects
/// <see cref="OnCast"/>, <see cref="OnHit"/>, <see cref="OnImpact"/> and <see cref="OnStart"/> make it stronger and different. A twin that changes its delivery
/// (or whose spell takes more than one charge) gets a delivery of its own (its own templates and programs); one that changes none shares the spell's. The spell
/// itself is never changed, and the twin's main hit is the spell's.</para></summary>
public sealed record EternalSpell
{
    /// <summary>Its name as players read it. Null: "Eternal " and the spell's name.</summary>
    public string? Name { get; init; }
    /// <summary>What it does, as players read it. Null: the spell's description.</summary>
    public string? Description { get; init; }
    /// <summary>Texts per language, as the spell's (<see cref="SpellBlock.Texts"/>): <c>["fr"] = new ItemTexts { Name = "Rayon de givre éternel" }</c>. A language
    /// without its own name shows <see cref="Name"/> (English: "Eternal " and the spell's name when that is null). With no <see cref="Description"/> of its own, a
    /// language without its own description shows the spell's description in that language (<see cref="SpellBlock.Texts"/>), else the English one.
    /// Since 0.2.0-dev.33.23.</summary>
    public IReadOnlyDictionary<string, ItemTexts>? Texts { get; init; }
    /// <summary>The game's eternal spell it starts from, by item name or GUID (it brings the item of its own and the flags of an eternal). Null:
    /// <see cref="DefaultStarter"/>.</summary>
    public string? Like { get; init; }
    /// <summary>Its one item level. Null: the spell's.</summary>
    public int? Level { get; init; }
    /// <summary>Its rarity. The game's eternals are legendary; a lower one leaves rarity upgrades (an anvil, <see cref="RarityUpgradeBlock"/>) for players to make.</summary>
    public Rarity Rarity { get; init; } = Rarity.Legendary;
    /// <summary>Its enhancements (5 at most): a game perk, a <see cref="PerkBlock"/> of this mod, <c>none</c>. The game unlocks them with upgrades, as on its
    /// own eternals. Null: the starter's.</summary>
    public IReadOnlyList<PerkRef>? Perks { get; init; }
    /// <summary>Mana one cast takes. Null: the spell's (or <see cref="EternalCast.ManaCost"/>; give one of the two).</summary>
    public int? ManaCost { get; init; }
    /// <summary>Its damage: its own main damage (a <see cref="DamageBlock"/>, at its own level), the spell's main damage at another amount
    /// (a number: the same kinds in the same shares), or the spell's damage times a factor (<see cref="EternalDamage.Times"/>, in JSON <c>{ "mul": 1.5 }</c>):
    /// every hit of its delivery, the main one included, flat ones too. Null: the spell's damage.</summary>
    public EternalDamage? Damage { get; init; }
    /// <summary>Its cast's numbers: mana, charge time, stamina, each its own or the spell's times a factor. Null: the spell's.
    /// Since 0.2.0-dev.32.37.</summary>
    public EternalCast? Cast { get; init; }
    /// <summary>The numbers of its delivery, by the delivery's field name, each its own or the spell's times a factor: a zone's <c>radius</c> and
    /// <c>seconds</c>, a projectile's <c>speed</c>, <c>range</c>, <c>count</c> and <c>pierce</c>, a beam's <c>range</c>, a chain's <c>jumps</c>, a summon's
    /// <c>count</c>, and every other number of the spell's delivery block; a nested block's by its path (<c>"moves.speed"</c>, <c>"homing.turnSpeed"</c>).
    /// <c>Delivery = new Dictionary&lt;string, EternalValue&gt; { ["radius"] = EternalValue.Times(1.5), ["seconds"] = 8 }</c>. The twin gets a delivery of
    /// its own. Null: the spell's. Since 0.2.0-dev.32.37.</summary>
    public IDictionary<string, EternalValue>? Delivery { get; init; }
    /// <summary>More effects on the caster as it leaves the staff, after the spell's <see cref="SpellBlock.OnCast"/>. Since 0.2.0-dev.32.37.</summary>
    public IReadOnlyList<EffectRef>? OnCast { get; init; }
    /// <summary>More effects on each one its delivery reaches, after the spell's: a projectile's <see cref="ProjectileBlock.OnHit"/>, or the
    /// <c>Effects</c> of a self, around, cone, beam, zone or chain delivery. Since 0.2.0-dev.32.37.</summary>
    public IReadOnlyList<EffectRef>? OnHit { get; init; }
    /// <summary>More effects where its projectile stops, after the spell's <see cref="ProjectileBlock.OnImpact"/>. A projectile only. Since 0.2.0-dev.32.37.</summary>
    public IReadOnlyList<EffectRef>? OnImpact { get; init; }
    /// <summary>More effects at its zone's first hit, after the spell's <see cref="ZoneBlock.OnStart"/>. A zone only. Since 0.2.0-dev.32.37.</summary>
    public IReadOnlyList<EffectRef>? OnStart { get; init; }
    /// <summary>What having it selected adds, as <see cref="SpellBlock.Bonus"/>. Null: the spell's.</summary>
    public IDictionary<EquipBonus, double>? Bonus { get; init; }
    /// <summary>How it is crafted. Null: the game's rule for its eternals, 20 of the spell at the spell's recipe's station (none when the spell has no recipe).
    /// In its <see cref="EternalRecipe.Needs"/> and <see cref="EternalRecipe.Extra"/> the spell's own block name is the spell's item.</summary>
    public EternalRecipe? Recipe { get; init; }

    /// <summary>The eternal a twin starts from when it names none: the Fireball's (a projectile spell with an item of its own).</summary>
    public const string DefaultStarter = "Ammo_T7_Spell_Fire_Ball_lvl45_Eternal";
    /// <summary>How many of the spell the default recipe takes, as the game's eternal recipes do.</summary>
    public const int RecipeCount = 20;
}

/// <summary>A number an eternal twin changes (<see cref="EternalSpell.Cast"/>, <see cref="EternalSpell.Delivery"/>): its own value (a number, in C# and JSON),
/// or the spell's times a factor (<see cref="Times"/>, in JSON <c>{ "mul": 1.5 }</c>). Since 0.2.0-dev.32.37.</summary>
[JsonConverter(typeof(EternalValueConverter))]
public sealed record EternalValue
{
    /// <summary>Its own value. Null: <see cref="Mul"/>.</summary>
    public double? Value { get; init; }
    /// <summary>The spell's value times this factor (more than 0). Null: <see cref="Value"/>.</summary>
    public double? Mul { get; init; }

    /// <summary>The spell's value times <paramref name="factor"/>.</summary>
    public static EternalValue Times(double factor) => new() { Mul = factor };
    /// <summary>A value of its own.</summary>
    public static implicit operator EternalValue(double value) => new() { Value = value };
}

/// <summary>An eternal twin's damage (<see cref="EternalSpell.Damage"/>): one of <see cref="Kinds"/>, <see cref="Amount"/> and <see cref="Mul"/>.
/// Since 0.2.0-dev.32.37.</summary>
[JsonConverter(typeof(EternalDamageConverter))]
public sealed record EternalDamage
{
    /// <summary>Its own main damage, kinds and amounts, at its own level (the staff's power adds to it as to the spell's). In JSON a damage object
    /// (<c>{ "fire": 60 }</c>).</summary>
    public DamageBlock? Kinds { get; init; }
    /// <summary>The spell's main damage at this amount, in the same kinds and shares. In JSON a number.</summary>
    public double? Amount { get; init; }
    /// <summary>The spell's damage times this factor (more than 0): its main damage, and every other hit of its delivery, flat ones included
    /// (statuses it applies keep their own numbers). In JSON <c>{ "mul": 1.5 }</c>.</summary>
    public double? Mul { get; init; }

    /// <summary>The spell's damage times <paramref name="factor"/>: every hit of its delivery.</summary>
    public static EternalDamage Times(double factor) => new() { Mul = factor };
    /// <summary>Its own main damage.</summary>
    public static implicit operator EternalDamage(DamageBlock kinds) => new() { Kinds = kinds };
    /// <summary>The spell's main damage at this amount.</summary>
    public static implicit operator EternalDamage(double amount) => new() { Amount = amount };
}

/// <summary>How an eternal twin is crafted (<see cref="EternalSpell.Recipe"/>): by default the game's rule for its eternals, 20 of the spell at the spell's recipe's
/// station. The spell's own block name (or <c>&lt;mod&gt;:&lt;name&gt;</c>) names the spell's item here, as the default recipe does. Since 0.2.0-dev.32.37.</summary>
public sealed record EternalRecipe
{
    /// <summary>Where it is crafted. Null: the spell's recipe's station, else the player's own menu (<see cref="Stations.Hand"/>).</summary>
    public StationRef? Station { get; init; }
    /// <summary>How many one craft gives.</summary>
    public int Makes { get; init; } = 1;
    /// <summary>Item and count, in place of the default (20 of the spell). Null: the default.</summary>
    public IDictionary<ItemRef, int>? Needs { get; init; }
    /// <summary>More items on top of <see cref="Needs"/> (or of the default 20 of the spell): <c>{ ["Material_T4_Shroud_Liquid"] = 5 }</c>.</summary>
    public IDictionary<ItemRef, int>? Extra { get; init; }
    /// <summary>Seconds at a timed station. Null: the station's own.</summary>
    public double? Seconds { get; init; }
    /// <summary>A player crafts it only under a roof. Null: the station's rule.</summary>
    public bool? Sheltered { get; init; }
    /// <summary>The comfort level it asks of whoever makes it.</summary>
    public int? Comfort { get; init; }
}

/// <summary>An eternal twin's cast numbers (<see cref="EternalSpell.Cast"/>), each its own or the spell's times a factor. Since 0.2.0-dev.32.37.</summary>
public sealed record EternalCast
{
    /// <summary>Mana one cast takes (whole, rounded). Null: the spell's.</summary>
    public EternalValue? ManaCost { get; init; }
    /// <summary>Its charge time in seconds (the tooltip's Charge Time). Null: the spell's.</summary>
    public EternalValue? ChargeSeconds { get; init; }
    /// <summary>Stamina one cast takes (whole, rounded). Null: the spell's.</summary>
    public EternalValue? StaminaCost { get; init; }
}

/// <summary>How a spell is cast.</summary>
public sealed record CastBlock
{
    /// <summary>Mana one cast takes.</summary>
    public int ManaCost { get; init; }
    /// <summary>A spell's charge time in seconds (its tooltip's Charge Time, the time the staff charges before it casts). Null: the animation's, or a
    /// <see cref="SpellBlock.Like"/> spell's own. An ability's cast does not take it.</summary>
    public double? ChargeSeconds { get; init; }
    /// <summary>Stamina one cast takes. 0: none.</summary>
    public int StaminaCost { get; init; }
    /// <summary>How many a cast takes of the spell's stack, or of an ability's item. 0: none, it is used for ever. Null: 1. An ability with no item has none to take.</summary>
    public int? Charges { get; init; }
    /// <summary>The motion. On a spell null is <see cref="CastAnimation.FastBolt"/>; on an ability, none.</summary>
    public CastAnimation? Animation { get; init; }
    /// <summary>Seconds into the animation the spell leaves the staff (cost, sound and effects move with it). Null: the animation's own.</summary>
    public double? ReleaseAt { get; init; }
    /// <summary>A VFX on the caster's hand, when the animation has its own: it takes that one's place and moment. On a held cast
    /// (<see cref="Channel"/>, since 1.0.0) it is the charge-up instead: it replaces what the game shows on the caster while the cast charges, on a
    /// copy of the object the game shows there, so it lasts from the charge's start until the beam has come (give it a VFX that lasts that long),
    /// others see it too, and the game writes the charge's time into its <c>spell_charge_duration</c> parameter when it has one. A tint needs a
    /// VFX with a colour (the Shroud Beam's and the Fireball's own have none).</summary>
    [ClientsModWhen(VfxRef.OwnName)]
    public VfxRef? Vfx { get; init; }
    /// <summary>Hold to cast: the spell plays the game's channel motion (<see cref="CastAnimation.Channel"/>), its delivery lasts for as long as the
    /// player holds the cast, and the game takes mana while it is held. A spell only; its delivery is a <see cref="BeamBlock"/>. Null: one cast, one delivery.
    /// Since 0.2.0-dev.32.37.</summary>
    public ChannelBlock? Channel { get; init; }
    /// <summary>How the player aims it (a spell only). <see cref="CastAim.Ground"/>: the spell's item shows the game's ground ring while the staff aims, the
    /// one its Pillar of Flames shows, <see cref="AimRadius"/> across and reaching <see cref="AimRange"/>; and the spell's aim (<c>at: aim</c>, a teleport to
    /// the aim, <c>Players.AimPoint</c>) is the ring's point while the staff holds it. Null or <see cref="CastAim.View"/>: no ring, the view ray's point.
    /// Since 0.2.0-dev.32.37.</summary>
    public CastAim? Aim { get; init; }
    /// <summary>With <see cref="Aim"/> = ground: the ring's radius in metres (more than 0, at most 50). Null: the radius of what the spell puts at the
    /// aim (a zone's, an area's or a dig's), else the ring's own size. Since 0.2.0-dev.32.37.</summary>
    public float? AimRadius { get; init; }
    /// <summary>With <see cref="Aim"/> = ground: how far the ring reaches, in metres (more than 0, at most 200; the game's cursor reaches 31 m at most).
    /// Null: the longest <c>aimRange</c> of what the spell puts at the aim, else 50 (a spell <see cref="SpellBlock.Like"/> a game spell: that spell's).
    /// Since 0.2.0-dev.32.37.</summary>
    public float? AimRange { get; init; }
}

/// <summary>How a spell is aimed (<see cref="CastBlock.Aim"/>). Since 0.2.0-dev.32.37.</summary>
public enum CastAim
{
    /// <summary>Along the player's view: no ring; an aim point is where the view ray meets the ground.</summary>
    View = 0,
    /// <summary>At the ground, with the game's ring (Pillar of Flames'): the aim point is the ring's.</summary>
    Ground = 1,
}

/// <summary>A held cast (<see cref="CastBlock.Channel"/>): the game's own channel, as its Shroud Beam's. Since 0.2.0-dev.32.37.
/// What shows on the caster while the cast charges is the Shroud Beam's own effect; the cast's <see cref="CastBlock.Vfx"/> replaces it (since 1.0.0).</summary>
public sealed record ChannelBlock
{
    /// <summary>Mana each second the cast is held, 0 or more. The game's channel pays twice a second, half each time (an odd number's larger half first;
    /// the tooltip's Mana Cost is that half, as on the game's own channel spells), and the cast stops when the player can't pay.</summary>
    public int ManaPerSecond { get; init; }
    /// <summary>Whether holding the cast brings Shroud Fatigue (the game takes Time in the Shroud from the caster). True: as the game's Shroud Beam, which
    /// puts it on with its cast, with its item and with the item's Time in the Shroud number. False: none of the three; a
    /// <see cref="SpellBlock.Bonus"/> of the spell's own on <see cref="EquipBonus.ShroudTime"/> still applies. Null: false in a mod made for mod API
    /// 1.0.0 or later, true in one made for 0.x, which so casts as it did before (kiln.log says it once). Since 1.0.0.</summary>
    public bool? ShroudFatigue { get; init; }
}

/// <summary>A cast animation with its timing. Premade instances; <c>CastAnimation.Lob with { Animation = …, HitAt = 1.2 }</c> plays another state or moves the release
/// (in JSON <c>{ "like": "lob", "animation": …, "hitAt": 1.2 }</c>; without <c>like</c>, the quick bolt). A spell takes them; an ability's cast does not.</summary>
/// <param name="Key">The name JSON gives this animation (<c>"fast-bolt"</c>, <c>"lob"</c>).</param>
/// <param name="Sequence">The game's own cast sequence it plays, by name.</param>
/// <param name="ChargeSeconds">The charge time the spell's tooltip shows, in seconds.</param>
[JsonConverter(typeof(MotionConverter<CastAnimation>))]
public sealed record CastAnimation(string Key, string Sequence, double ChargeSeconds) : IPremade
{
    /// <summary>The state the cast plays, as <see cref="MoveBlock.Animation"/> takes it: the full-body cast state when the motion has one, else its overlay. Null: the motion's own.</summary>
    [RequiresCapability("blocks.weapon_moves")]
    public MoveAnimation? Animation { get; init; }
    /// <summary>Seconds into the cast the spell leaves the staff, as <see cref="CastBlock.ReleaseAt"/> (give one of them, or the same number). The rest of the motion is scaled
    /// to fit before it and shifted after it. Null: the motion's own.</summary>
    [RequiresCapability("blocks.weapon_moves")]
    public double? HitAt { get; init; }

    /// <summary>The quick bolt from the staff (Ice Bolt's).</summary>
    public static readonly CastAnimation FastBolt = new("fast-bolt", "Attack_Player_Staff_FixedAnim_IceBolt_fast", 1.0);
    /// <summary>The longer lob (Fireball's).</summary>
    public static readonly CastAnimation Lob = new("lob", "Attack_Player_Staff_FixedAnim_Fireball_fast", 2.5);
    /// <summary>The held channel (Shroud Beam's): what a <see cref="CastBlock.Channel"/> plays, and only it. Its charge before the beam comes is the game's 2 s;
    /// <c>CastAnimation.Channel with { ChargeSeconds = 0.5 }</c> shortens it. Since 0.2.0-dev.32.37.</summary>
    public static readonly CastAnimation Channel = new("channel", "Attack_Player_Staff_Overlay_Channel_ShroudBeam", 2.0);
    internal static readonly CastAnimation[] All = [FastBolt, Lob, Channel];
}

/// <summary>A projectile: it flies, and where it stops <see cref="OnImpact"/> happens.</summary>
public sealed record ProjectileBlock : IDeliveryBlock
{
    /// <summary>Metres per second.</summary>
    public float Speed { get; init; } = 30;
    /// <summary>0 flies straight, 1 falls like a thrown stone.</summary>
    public float Gravity { get; init; } = 0.1f;
    /// <summary>Metres before it fizzles.</summary>
    public float Range { get; init; } = 150;
    /// <summary>What the projectile and its impact look and sound like. Default: <see cref="ProjectileLook.IceBolt"/>.</summary>
    public ProjectileLook Look { get; init; } = ProjectileLook.IceBolt;
    /// <summary>What happens at the place it stops. It has no target of its own there: use <see cref="EffectBlock.Area"/>.</summary>
    public IReadOnlyList<EffectRef>? OnImpact { get; init; }
    /// <summary>What happens to the creature it strikes, if it struck one. A projectile needs this or <see cref="OnImpact"/>. With it the projectile
    /// flies as the game's wand bolts and arrows do: past a creature's outer body shape to the shape it is hit on (since 0.2.0-dev.32.37; before,
    /// one that did not home burst on the outer shape and struck nothing). Without it, it bursts where the look's bolt does.</summary>
    public IReadOnlyList<EffectRef>? OnHit { get; init; }
    /// <summary>It turns toward what it was aimed at. Null: it flies where it was sent.</summary>
    public HomingBlock? Homing { get; init; }
    /// <summary>How many creatures it flies through, each struck once (<see cref="OnHit"/> on each), before the next one stops it. Anything that is not a creature
    /// stops it, once the creatures it reached in the same moment are struck. <see cref="OnImpact"/> runs where it stops. 0..8; 0: the first one stops it.</summary>
    public int Pierce { get; init; }
    /// <summary>How many fly at each shot, fanned out by <see cref="Spread"/> around the aim: a staff spell's, a wand attack's or an arrow's (the game fires them;
    /// Kiln's <c>Combat.OnRelease</c> adds the extra ones). Extra ones take no more charges or ammo, and each deals what one projectile deals (Count
    /// splits no damage). On a wand attack with <see cref="WandAttack.Multishot"/> the two multiply: each of the Multishot projectiles becomes Count,
    /// each dealing Multishot's share (Multishot 3 and Count 4: 12 projectiles of a third each). 1..255 per shot, 255 in all (the game's spawn event
    /// holds 255 at most). Since 0.2.0-dev.32.37.</summary>
    public int Count { get; init; } = 1;
    /// <summary>Degrees between the extra ones (<see cref="Count"/>): the first turns by +Spread, the second by -Spread, the third by +2 x Spread. Since 0.2.0-dev.32.37.</summary>
    public float Spread { get; init; } = 5;
    /// <summary>Game fields this block does not cover, set on the template it flies as: <c>Tweak = { { GameFields.Templates.LifeTime.LifeTime, 5 } }</c>. It wins over what the block sets.</summary>
    [JsonConverter(typeof(TemplateTweakConverter))]
    public FieldValues Tweak { get; init; } = new();

    /// <summary>A VFX on the projectile while it flies, in place of the <see cref="Look"/>'s. An <see cref="OnImpact"/> effect with a VFX likewise takes the place of the look's burst.</summary>
    [ClientsModWhen(VfxRef.OwnName)]
    public VfxRef? Vfx { get; init; }
}

/// <summary>What a projectile and its impact look and sound like. Premade instances of a block you will also be able to write yourself.</summary>
/// <param name="Key">The name JSON gives this look (<c>"ice-bolt"</c>, <c>"fireball"</c>).</param>
/// <param name="Projectile">The game's own projectile template it flies as, by name.</param>
/// <param name="Impact">The game's own template that plays where it stops, by name.</param>
/// <param name="HandItem">The game's own spell item that shows in the hand, by name.</param>
[JsonConverter(typeof(PremadeConverter<ProjectileLook>))]
public sealed record ProjectileLook(string Key, string Projectile, string Impact, string HandItem) : IPremade
{
    /// <summary>The Ice Bolt staff spell's projectile, impact and hand item.</summary>
    public static readonly ProjectileLook IceBolt = new("ice-bolt", "Projectile_Player_Staff_IceBolt_1", "Explosion_Player_Spell_IceBolt_1", "Ammo_T1_Spell_Ice_Bolt_lvl5");
    /// <summary>The Fireball staff spell's projectile, impact and hand item.</summary>
    public static readonly ProjectileLook Fireball = new("fireball", "Projectile_Player_Staff_Fireball_1", "Explosion_Player_Spell_Fireball_1", "Ammo_T1_Spell_Fire_Ball_lvl10");
    internal static readonly ProjectileLook[] All = [IceBolt, Fireball];
}

/// <summary>Premade instances that JSON names by <see cref="Key"/>.</summary>
public interface IPremade
{
    /// <summary>The name JSON uses for this premade.</summary>
    string Key { get; }
}
