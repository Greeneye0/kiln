// SPDX-License-Identifier: MIT
// Combat.OnDamageCalculated (0.2.0-dev.32.9, kiln#174): the parts of the game's damage computation, at the point a hit
// lands. The native side is kiln.combat.damage (native/core/abi/services/kiln_combat_damage.h, native/services/combat/
// damage.cpp): four mid links inside the game's applyDamage read each call's parts; kiln.combat's conclusion hook hands
// the hits that land to the handlers below and writes the amount and crit flag they decide into the pending hits.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>The game's damage types, in the order of its DamageSetup (and of <see cref="DamageVector"/>). Since
/// 0.2.0-dev.32.9.</summary>
public enum DamageType
{
    /// <summary>Cutting damage (swords, axes).</summary>
    Cut = 0,
    /// <summary>Piercing damage (arrows, spears).</summary>
    Pierce = 1,
    /// <summary>Blunt damage (maces, hammers).</summary>
    Blunt = 2,
    /// <summary>Fire damage.</summary>
    Fire = 3,
    /// <summary>Ice damage.</summary>
    Ice = 4,
    /// <summary>Fog damage (the Shroud's).</summary>
    Fog = 5,
    /// <summary>Lightning damage.</summary>
    Lightning = 6,
    /// <summary>Healing: a hit with healing restores health instead.</summary>
    Healing = 7,
    /// <summary>Poison damage.</summary>
    Poison = 8,
    /// <summary>Damage to wood (tools, building).</summary>
    Wood = 9,
    /// <summary>Damage to stone.</summary>
    Stone = 10,
    /// <summary>Damage to metal.</summary>
    Metal = 11,
    /// <summary>Explosion damage.</summary>
    Explosion = 12,
}

/// <summary>The <see cref="DamageType"/> values and their names. Since 0.2.0-dev.32.9.</summary>
public static class DamageTypes
{
    /// <summary>How many damage types the game has (13).</summary>
    public const int Count = 13;

    private static readonly DamageType[] Values = Enum.GetValues<DamageType>();
    private static readonly string[] Names =
        ["Cut", "Pierce", "Blunt", "Fire", "Ice", "Fog", "Lightning", "Healing", "Poison", "Wood", "Stone", "Metal", "Explosion"];

    /// <summary>Every damage type, in the game's order.</summary>
    public static IReadOnlyList<DamageType> All => Values;

    /// <summary>The type's readable name ("Cut", "Fire", "Lightning"); never null: a value outside the enum reads
    /// "Damage type n".</summary>
    public static string DisplayNameOf(DamageType type) =>
        (uint)type < Count ? Names[(int)type] : $"Damage type {(int)type}";
}

/// <summary>One value per <see cref="DamageType"/>: one stage of a hit's computation in
/// <see cref="DamageCalculation"/>. The game adds the types up: health change = |Healing| - <see cref="Damage"/>, rounded
/// half away from zero (<see cref="DamageCalculation.HealthChangeOf"/>). Since 0.2.0-dev.32.9.</summary>
public readonly struct DamageVector
{
    [InlineArray(DamageTypes.Count)]
    private struct Values
    {
        private float _first;
    }

    private readonly Values _v;

    /// <summary>A vector from 13 values in the game's type order (missing values are 0, extra ones are ignored).</summary>
    public DamageVector(ReadOnlySpan<float> values)
    {
        var n = Math.Min(values.Length, DamageTypes.Count);
        for (var i = 0; i < n; i++) _v[i] = values[i];
    }

    internal unsafe DamageVector(float* p)
    {
        for (var i = 0; i < DamageTypes.Count; i++) _v[i] = p[i];
    }

    /// <summary>The value of one type (0 for a value outside the enum).</summary>
    public float this[DamageType type] => (uint)type < DamageTypes.Count ? _v[(int)type] : 0f;

    /// <summary>The value of <see cref="DamageType.Cut"/>.</summary>
    public float Cut => _v[0];
    /// <summary>The value of <see cref="DamageType.Pierce"/>.</summary>
    public float Pierce => _v[1];
    /// <summary>The value of <see cref="DamageType.Blunt"/>.</summary>
    public float Blunt => _v[2];
    /// <summary>The value of <see cref="DamageType.Fire"/>.</summary>
    public float Fire => _v[3];
    /// <summary>The value of <see cref="DamageType.Ice"/>.</summary>
    public float Ice => _v[4];
    /// <summary>The value of <see cref="DamageType.Fog"/>.</summary>
    public float Fog => _v[5];
    /// <summary>The value of <see cref="DamageType.Lightning"/>.</summary>
    public float Lightning => _v[6];
    /// <summary>The value of <see cref="DamageType.Healing"/>.</summary>
    public float Healing => _v[7];
    /// <summary>The value of <see cref="DamageType.Poison"/>.</summary>
    public float Poison => _v[8];
    /// <summary>The value of <see cref="DamageType.Wood"/>.</summary>
    public float Wood => _v[9];
    /// <summary>The value of <see cref="DamageType.Stone"/>.</summary>
    public float Stone => _v[10];
    /// <summary>The value of <see cref="DamageType.Metal"/>.</summary>
    public float Metal => _v[11];
    /// <summary>The value of <see cref="DamageType.Explosion"/>.</summary>
    public float Explosion => _v[12];

    /// <summary>The sum of every type but <see cref="DamageType.Healing"/>: what the game subtracts from health.</summary>
    public float Damage
    {
        get
        {
            var s = 0f;
            for (var i = 0; i < DamageTypes.Count; i++)
                if (i != (int)DamageType.Healing) s += _v[i];
            return s;
        }
    }

    /// <summary>The types with a value, as "Cut 12.5, Ice 30" ("none" when every type is 0).</summary>
    public override string ToString()
    {
        var parts = new List<string>();
        for (var i = 0; i < DamageTypes.Count; i++)
            if (_v[i] != 0f)
                parts.Add($"{DamageTypes.DisplayNameOf((DamageType)i)} {_v[i]:0.###}");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }
}

/// <summary>A handler of <see cref="Combat.OnDamageCalculated"/>: reads the parts of one hit and may change its
/// <see cref="DamageCalculation.Amount"/> and <see cref="DamageCalculation.Crit"/>. Since 0.2.0-dev.32.9.</summary>
public delegate void DamageCalculationHandler(ref DamageCalculation hit);

/// <summary>One hit at the end of the game's damage computation (<see cref="Combat.OnDamageCalculated"/>): every part the
/// game built it from, and the two things a handler may change, <see cref="Amount"/> and <see cref="Crit"/>. Valid only
/// inside the handler. Since 0.2.0-dev.32.9.</summary>
/// <remarks>
/// <para>How the game builds a hit, per damage type (each stage is a <see cref="DamageVector"/>):</para>
/// <list type="number">
/// <item><see cref="Raw"/>: the call's damage config, the weapon's or spell's power times its type distribution;</item>
/// <item><see cref="Base"/> = Raw x <see cref="StatScale"/> x <see cref="WeaponScale"/> x <see cref="AttackMod"/>: the
/// part a critical hit multiplies;</item>
/// <item><see cref="Hit"/> = Base + every percent bonus, each added as (bonus - 1) x Base: the attacker's DamageMod
/// (players only), the Melee, Ranged or Magic DamageMod of the attack's category and their per-type parts (elemental and
/// weapon-type bonuses, buffs that raise them), ToolDamageMod for wood, stone and metal, the skill-shot bonus and
/// DamageModAgainst (against melee, ranged or mage enemies, flying ones, a faction);</item>
/// <item><see cref="PreTarget"/> = Hit + (<see cref="CritFactor"/> - 1) x Base when the crit roll landed (the game crits
/// the base only), plus the backstab, sneak or merciless increment (<see cref="BackstabBonus"/>);</item>
/// <item><see cref="Susceptible"/>: PreTarget times the target's damage susceptibility per type;</item>
/// <item><see cref="Final"/>: after the target's armour (a fraction, then armour points per type, not below 0). The
/// game's amount is its sum, rounded (<see cref="GameAmount"/>).</item>
/// </list>
/// <para>So per type the game's hit is Raw x StatScale x WeaponScale x AttackMod x (crit + <see cref="Bonus"/> +
/// <see cref="BackstabBonus"/>), crit being 1 or <see cref="CritFactor"/>: what multiplies with a crit is the main stat, the
/// weapon category's attribute (Warrior's Path, Barbarian's Path, Titan Edge, Wand Mastery) and AttackMod (a combo's
/// factor); what is added next to it are the attribute groups the code adds (DamageMod, Melee/Ranged/MagicDamageMod and
/// their per-type parts: Slasher, Brute, Iceman, Arsonist, Mage Apprentice; DamageModAgainst; backstab). The split follows
/// the attribute a skill feeds, not its description.</para>
/// <para>A handler that changes nothing leaves the game's result as it was, byte for byte. A target the game makes immune
/// (<see cref="TargetImmune"/>) takes 0 whatever <see cref="Amount"/> says. A hit the target blocked comes with
/// <see cref="IsBlocked"/> and a <see cref="GameAmount"/> of 0 (the vectors still show what it would have done); a
/// handler may give it an amount. <see cref="Crit"/> is the hit's critical flag: what clients show as a critical
/// number.</para>
/// </remarks>
public readonly unsafe ref struct DamageCalculation
{
    private readonly DamageNative.Hit* _h;

    internal DamageCalculation(DamageNative.Hit* h) => _h = h;

    /// <summary>The hit's root attacker: the player behind a swing, a projectile or a spell's zone; the creature for a
    /// creature's attack.</summary>
    public EntityId Attacker => new(_h->Attacker);
    /// <summary>The entity hit.</summary>
    public EntityId Target => new(_h->Target);
    /// <summary>The root attacker is a player.</summary>
    public bool IsPlayerAttacker => (_h->Flags & DamageNative.FlagPlayerAttacker) != 0;
    /// <summary>The game's impact instance: one swing, projectile or zone. The same id as the hit's
    /// <see cref="PendingHitEvent.ImpactId"/> in <see cref="EntityHurtEvent"/>.</summary>
    public uint ImpactId => _h->ImpactId;
    /// <summary>The Impact program that made the hit (FNV-1a-32 of its GUID).</summary>
    public uint ProgramId => _h->ProgramId;

    /// <summary>The hit's direct source: the swing's impact entity, the arrow or spell projectile, the explosion or zone
    /// it spawned; <see cref="EntityId.None"/> when the game's hit record names none. The game's record names the attacker
    /// itself for a player's swing or shot: then the entity the hit's impact runs on (the swing's impact, the projectile),
    /// when Kiln knows the items it was made with. <see cref="Attacker"/> is the root behind it. Since 0.2.0-dev.32.37.</summary>
    public EntityId Source => _h->Size >= DamageNative.SizeV1 + 16 ? new(_h->Source) : EntityId.None;

    /// <summary>The item the hit came from, as the game made <see cref="Source"/>: the held weapon of a melee swing, the
    /// bow of an arrow, the staff of a spell (and of the explosion it spawns), a wand's shot, a thrown item, the gear that
    /// carries a perk whose effect hit. <see cref="ItemId.None"/> (0) when unknown: a creature's or a trap's attack, an
    /// impact started without items (<c>Abilities.RunImpact</c>), a source kiln.spawn has no record of (an entity from
    /// before Kiln loaded, a record already evicted), or an older kiln-combat.dll.</summary>
    /// <remarks>
    /// <para>It is the game's own record of the item (<c>keen::ecs::ImpactItemConfig.usedItem</c> on the impact entity,
    /// captured by kiln.spawn when the game created it), the same item that gave the hit its power: so a bow's arrow names
    /// the bow even if the player swapped weapons while it flew. Compare it with an <see cref="ItemId"/>
    /// (<c>GameItems.*</c>, an item a mod registered): <c>if (h.Weapon == myBow) h.Amount = (int)(h.Amount * 1.2f);</c>.</para>
    /// <para>Allocation-free and valid inside the handler only, like every member here. Since 0.2.0-dev.32.37.</para>
    /// </remarks>
    public ItemId Weapon => _h->Size >= DamageNative.SizeV1 + 16 ? new(_h->Weapon) : ItemId.None;

    /// <summary>The ammunition the hit came from: the arrow of a bow shot, the spell of a staff's cast (the item that says
    /// the element). <see cref="ItemId.None"/> (0) for a swing, a wand (no ammunition), or when <see cref="Weapon"/> is
    /// unknown. Since 0.2.0-dev.32.37.</summary>
    public ItemId Ammunition => _h->Size >= DamageNative.SizeV1 + 16 ? new(_h->Ammunition) : ItemId.None;
    /// <summary>The game's attack category mask after its own adjustments: bit n is the game's AttackCategory n (Melee 0,
    /// Ranged 1, Magic 2 and AoE 5 on servers 26430253 and 27054986).</summary>
    public uint AttackCategoryMask => _h->AttackCategory;
    /// <summary>A healing hit: <see cref="Amount"/> is health restored.</summary>
    public bool IsHealing => (_h->Flags & DamageNative.FlagHealing) != 0;
    /// <summary>The game makes the target immune to this hit: it takes 0 whatever <see cref="Amount"/> says.</summary>
    public bool TargetImmune => (_h->Flags & DamageNative.FlagImmune) != 0;
    /// <summary>The target blocked the hit: the game applies no health change (<see cref="GameAmount"/> 0); the target
    /// pays stamina instead. A handler may still set an <see cref="Amount"/>.</summary>
    public bool IsBlocked => (_h->Flags & DamageNative.FlagBlocked) != 0;
    /// <summary>A hit from behind: the game added its backstab bonus (DamageModBackstab, <see cref="BackstabBonus"/>)
    /// into <see cref="PreTarget"/>.</summary>
    public bool IsBackstab => (_h->Flags & DamageNative.FlagBackstab) != 0;
    /// <summary>A visceral attack: the game added its sneak or merciless bonus (DamageModSneak, DamageModMerciless,
    /// <see cref="BackstabBonus"/>) into <see cref="PreTarget"/>.</summary>
    public bool IsVisceral => (_h->Flags & DamageNative.FlagVisceral) != 0;
    /// <summary><see cref="Raw"/> and <see cref="AttackMod"/> were read (false only when Kiln's links went in during
    /// this very hit: then Raw is all 0 and AttackMod 1).</summary>
    public bool HasRaw => (_h->Flags & DamageNative.FlagRaw) != 0;
    /// <summary><see cref="PreTarget"/> was read (false only when Kiln's links went in during this very hit: then it
    /// equals <see cref="Hit"/>).</summary>
    public bool HasPreTarget => (_h->Flags & DamageNative.FlagTarget) != 0;

    /// <summary>The call's damage config: the weapon's or spell's power times its type distribution.</summary>
    public DamageVector Raw => new(_h->Raw);
    /// <summary>Raw x <see cref="StatScale"/> x <see cref="WeaponScale"/> x <see cref="AttackMod"/>: the part a critical
    /// hit multiplies.</summary>
    public DamageVector Base => new(_h->Base);
    /// <summary>Base plus every percent bonus: the ordinary hit before the crit and the target.</summary>
    public DamageVector Hit => new(_h->HitValue);
    /// <summary>Hit plus the crit increment (when <see cref="GameCrit"/>) and the backstab, sneak or merciless
    /// increment: what the target's susceptibility and armour then reduce.</summary>
    public DamageVector PreTarget => new(_h->PreTarget);
    /// <summary>PreTarget times the target's damage susceptibility per type.</summary>
    public DamageVector Susceptible => new(_h->Susceptible);
    /// <summary>The engine's fractional post-armour values, before handlers and the block/immune/visceral overrides.
    /// Their signed sum is rounded half away from zero for an ordinary hit; use <see cref="DamageByType"/> for whole
    /// points summing to the current amount. These engine values never change after a handler edits Amount.</summary>
    public DamageVector Final => new(_h->Final);

    /// <summary>Whole points per type for the current <see cref="Amount"/>, using <see cref="Final"/>'s post-mitigation
    /// proportions and largest-remainder rounding (<see cref="DamageAmounts"/>). Recomputed after handler edits; the
    /// engine vectors are unchanged. Immune hits read 0; a positive <see cref="HealthChange"/> reads as Healing.</summary>
    public DamageAmounts DamageByType => DamageAmounts.Scale(Final, TargetImmune ? 0 : Amount, HealthChange > 0);

    /// <summary>1 + the hit's damage-scale attribute (Strength, Intelligence, ...) times the balancing table's damage per
    /// point; 1 when the call names none.</summary>
    public float StatScale => _h->StatScale;
    /// <summary>The attacker's attribute the hit's weapon category names; 1 without.</summary>
    public float WeaponScale => _h->WeaponScale;
    /// <summary>The call's AttackMod: a melee combo's factor (a hammer's x1 / x1.3 / x2 over its three hits, a
    /// greatsword's x1 / x1 / x1.5), a spell's or skill's own multiplier; 1 when the program passes none.
    /// <c>Abilities.OnDamage</c> can change it. Part of <see cref="Base"/>: critted.</summary>
    public float AttackMod => _h->AttackMod;
    /// <summary>What the game compared its crit roll with: CritChance plus the attack category's and the soaked
    /// target's adders, unclamped (1 or more always crits).</summary>
    public float CritChance => _h->CritChance;
    /// <summary>The attacker's critical damage factor (CritDamageMod, plus CritDamageMod_Vs_Soaked on a soaked target).
    /// The game's crit adds (CritFactor - 1) x <see cref="Base"/>; it is not a multiplier of the final hit.</summary>
    public float CritFactor => _h->CritFactor;
    /// <summary>The game's crit: its roll landed and changed a type the target does not negate.</summary>
    public bool GameCrit => _h->GameCrit != 0;

    /// <summary>The game's amount of <see cref="Raw"/> (health points, positive).</summary>
    public int RawAmount => Math.Abs(_h->RawAmount);
    /// <summary>The game's amount of <see cref="Hit"/>: the ordinary hit before crit and target (positive).</summary>
    public int HitAmount => Math.Abs(_h->HitAmount);
    /// <summary>What the hit applies when no handler changes it (positive): the sum of <see cref="Final"/>, 0 when the
    /// target blocked it or is immune, the target's whole health for a visceral kill.</summary>
    public int GameAmount => Math.Abs(_h->GameAmount);

    /// <summary>The health points the hit changes, positive: damage, or health restored for a healing hit. Starts at
    /// <see cref="GameAmount"/>; a handler before this one may have changed it. Negative values count as 0.</summary>
    public int Amount
    {
        get => Math.Abs(_h->Amount);
        set
        {
            var v = Math.Max(0, value);
            _h->Amount = Heals ? v : -v;
        }
    }

    /// <summary>The health change itself, as the game counts it: negative for damage, positive for healing. Writing it
    /// sets <see cref="Amount"/> too.</summary>
    public int HealthChange
    {
        get => _h->Amount;
        set => _h->Amount = value;
    }

    /// <summary>The hit's critical flag (what clients show as a critical number). Starts at <see cref="GameCrit"/>.
    /// Setting it changes only the flag: the amount is <see cref="Amount"/>'s.</summary>
    public bool Crit
    {
        get => _h->Crit != 0;
        set => _h->Crit = value ? (byte)1 : (byte)0;
    }

    // a healing hit, or a hit whose game result restores health: the sign Amount keeps
    private bool Heals => _h->GameAmount > 0 || (_h->GameAmount == 0 && IsHealing);

    /// <summary>What the target did to one type: <see cref="Final"/> / <see cref="PreTarget"/> (its susceptibility and
    /// armour together, for this hit). 1 when the type had no damage before the target: the factor is unknown then.
    /// Armour subtracts points, so the factor of a larger hit is a little higher.</summary>
    public float TargetFactor(DamageType type)
    {
        var pre = PreTarget[type];
        return pre != 0f ? Final[type] / pre : 1f;
    }

    /// <summary>The percent bonuses the game added on one type, together: (<see cref="Hit"/> - <see cref="Base"/>) /
    /// Base for that type (0.3 for a +30 % such as Slasher's cut or Iceman's ice; DamageMod, the attack category's mods
    /// and DamageModAgainst all count). 0 when the type has no base. They are added next to a crit, not multiplied by
    /// it: the game's crit adds (<see cref="CritFactor"/> - 1) x Base.</summary>
    public float Bonus(DamageType type)
    {
        var b = Base[type];
        return b != 0f ? (Hit[type] - b) / b : 0f;
    }

    /// <summary>The backstab bonus (DamageModBackstab), or a visceral attack's sneak or merciless bonus, on one type:
    /// (<see cref="PreTarget"/> - <see cref="Hit"/>) / <see cref="Base"/> without the crit's (<see cref="CritFactor"/>
    /// - 1) when <see cref="GameCrit"/>. 0 for an ordinary hit (0.1 for a +10 % backstab). Added next to the crit, like
    /// <see cref="Bonus"/>.</summary>
    public float BackstabBonus(DamageType type)
    {
        var b = Base[type];
        if (b == 0f || !(IsBackstab || IsVisceral)) return 0f;
        return (PreTarget[type] - Hit[type]) / b - (GameCrit ? CritFactor - 1f : 0f);
    }

    /// <summary>The game's sum of a vector: |Healing| - <see cref="DamageVector.Damage"/>, rounded half away from zero
    /// (negative for damage), as it turns each stage into health points.</summary>
    public static int HealthChangeOf(DamageVector values) =>
        (int)MathF.Round(MathF.Abs(values.Healing) - values.Damage, MidpointRounding.AwayFromZero);

    /// <summary>The hit in one line: attacker, target, the game's amounts and crit, and what a handler set.</summary>
    public override string ToString() =>
        $"{Attacker} -> {Target}: raw {RawAmount}, hit {HitAmount}, game {GameAmount}{(GameCrit ? " crit" : "")} (x{CritFactor:0.##}), amount {Amount}{(Crit ? " crit" : "")}";
}

public static unsafe partial class Combat
{
    /// <summary>Runs <paramref name="handler"/> once for every hit that lands, with the parts the game's damage computation
    /// built it from (<see cref="DamageCalculation"/>): the handler may set the final
    /// <see cref="DamageCalculation.Amount"/> and the <see cref="DamageCalculation.Crit"/> flag. Weapon swings,
    /// projectiles, explosions, creature attacks and the ticks of zone spells (Blizzard) alike. Dispose the handle to stop,
    /// or it ends when the mod unloads. Since 0.2.0-dev.32.9.</summary>
    /// <remarks>
    /// <para>Kiln provides the parts and takes the amount back; the formula is the mod's. With no handler, or handlers
    /// that change nothing, every hit is the game's own.</para>
    /// <para>Several handlers chain by <paramref name="priority"/> (highest first, then in the order they were added).
    /// Each sees the <see cref="DamageCalculation.Amount"/> and <see cref="DamageCalculation.Crit"/> the previous one
    /// left; the <c>Game*</c> properties and the vectors stay the game's. A handler that throws is skipped for that hit
    /// (logged three times); the next one runs.</para>
    /// <para>Once per hit that lands: a zone spell computes each target in it several times a step, and the game applies
    /// only its ticks; the handler sees the ticks. Per target and impact the game applies one hit a step (the largest),
    /// and the handler's decision goes to it.</para>
    /// <para>Threads: the handler runs synchronously on the thread that runs the game's hit conclusion (a worker of the
    /// server world's step), before the game applies the step's hits. Keep it short; it must not block or call
    /// tick-thread API (queue that work with <c>Context.Scheduler.Post</c>). A call over 0.2 ms is logged.</para>
    /// <para>Not seen here: <see cref="Damage(EntityId, int, EntityId, DamageOptions)"/> and <see cref="Kill"/> hits (Kiln's own, true damage), falls,
    /// drowning and regeneration (no hit), and calls the game stops before computing (player against player off).
    /// <see cref="EntityHurtEvent"/> comes after, with the amount this handler set; a hurt handler that cancels the hit
    /// then still has the last word.</para>
    /// <para>Server worlds only: a dedicated server, or the host of a local game. On a joined client the handler is kept
    /// but never called. Capability <c>combat.damage_calc</c>: off when the game build's applyDamage does not match
    /// (sigdb), with the reason.</para>
    /// </remarks>
    /// <param name="handler">The handler.</param>
    /// <param name="priority">Higher runs first.</param>
    /// <returns>Dispose to remove the handler. Since 1.0, a call from a mod that has unloaded adds nothing, and the handle
    /// does nothing.</returns>
    /// <exception cref="KilnUnavailableException"><c>combat.damage_calc</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <example><code>
    /// // every percent bonus multiplies with a crit: crit = hit x crit damage (the target's factors kept)
    /// Combat.OnDamageCalculated((ref DamageCalculation hit) =>
    /// {
    ///     if (!hit.GameCrit || hit.IsHealing || hit.IsBlocked || hit.TargetImmune || hit.IsVisceral) return;
    ///     var total = 0f;
    ///     foreach (var t in DamageTypes.All)
    ///         total += (hit.Hit[t] * hit.CritFactor + hit.Base[t] * hit.BackstabBonus(t)) * hit.TargetFactor(t);
    ///     hit.Amount = (int)MathF.Round(total, MidpointRounding.AwayFromZero);
    /// });
    /// </code></example>
    [TickThreadOnly]
    [ServerOnly]
    [RequiresCapability("combat.damage_calc")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnDamageCalculated(DamageCalculationHandler handler, int priority = 0)
    {
        var calling = Assembly.GetCallingAssembly();
        ArgumentNullException.ThrowIfNull(handler);
        if (!ModContext.TryCallerOrRetired("Combat.OnDamageCalculated", calling, out var mod, handler)) return InertHandle.Instance;
        Used();
        Services.RequireTickThread("Combat.OnDamageCalculated");
        return DamageDispatch.Add(handler, priority, mod);
    }
}
