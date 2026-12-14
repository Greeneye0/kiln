// SPDX-License-Identifier: MIT
// Ranged and caster fight styles for villager combat (since 0.2.0-dev.33.3, ask S: alicerce): the game's own Ranger and Mage
// behaviour of the enemy brain a fighting villager carries (enemy01), set on his private brain copy. Building blocks only: the
// class and the distance band the game's ranged and caster enemies use, and which distances his attacks may start from. What he
// shoots or casts is the mod's (VillagerAttacks.Choose, Abilities.TryPlaySequence with SequenceOptions.UsedItem).
// Evidence: docs/re/villager-ranged.md (enemy01's class readers and its preferred-distance band, server 27235125 /
// client 27234833); docs: docs/kiln/services/villager-combat.md "Ranged and caster villagers".
using System.Globalization;

namespace Kiln;

/// <summary>The class of a fighting villager's enemy brain: the game's own <c>keen::enemy01::EnemyClass</c>
/// (<c>Enemy01BehaviorState.enemyClass</c>). Every enemy of the game is one of these; the brain is the same for all three.</summary>
// kiln-game-value: kiln.types keen::enemy01::EnemyClass (Melee 0, Ranger 1, Mage 2 in every supported build's reflection dump, sigdb/types;
// the brain's field is written by these names through kiln.gamedata, the read casts the game's own number and refuses one outside 0..2)
public enum VillagerFightClass
{
    /// <summary>The brain closes in on its target when no attack is ready (the game's melee enemies; a villager's own).</summary>
    Melee = 0,
    /// <summary>The game's ranged enemies (crossbows, bows): no closing in when no attack is ready, and its own choice of
    /// where to stand while it keeps its distance.</summary>
    Ranger = 1,
    /// <summary>The game's casters (shamans, mages): as <see cref="Ranger"/> for the brain's movement.</summary>
    Mage = 2,
}

public static partial class Villagers
{
    /// <summary>The class as the game's enemy data names it ("Melee", "Ranger", "Mage"), or "Unknown" for an unrecognized
    /// value. Never null or empty. Since 0.2.0-dev.33.3.</summary>
    public static string DisplayName(this VillagerFightClass fightClass) => fightClass switch
    {
        VillagerFightClass.Melee => "Melee",
        VillagerFightClass.Ranger => "Ranger",
        VillagerFightClass.Mage => "Mage",
        _ => "Unknown",
    };
}

/// <summary>How far from his target a fighting villager stays, and from how far his attacks may start
/// (<see cref="VillagerFightOptions.Range"/>): the class and preferred-distance band of the game's own ranged and caster enemies
/// (<c>Enemy01BehaviorState.enemyClass</c> and <c>combatSetup.preferedDistance*</c>), set on his private brain copy for this
/// fight. The brain keeps a distance it draws between <see cref="Preferred"/> − <see cref="Variation"/> and
/// <see cref="Preferred"/> + <see cref="Variation"/>; once it is engaged it uses <see cref="Engaged"/> ±
/// <see cref="EngagedVariation"/>. In water his body's own water distance stays. Not saved; <see cref="VillagerCombat.Stand"/>
/// gives his brain its own values back.</summary>
/// <example>
/// <code>
/// // an archer who keeps 10 m (± 2) and whose attacks may start from 6 to 14 m (what he shoots: VillagerAttacks.Choose)
/// var archer = VillagerFightRange.Ranger(10, 2) with { AttackFrom = 6, AttackTo = 14 };
/// VillagerCombat.Fight(gunther, new VillagerFightOrder.Escort(player), new VillagerFightOptions { Range = archer });
/// // the band and class of a game enemy, as its template has them
/// var mage = VillagerFightRange.FromTemplate("Enemy_Skeleton_Mage01");
/// </code>
/// </example>
public sealed record VillagerFightRange
{
    private readonly string? _displayName;

    /// <summary>A name for logs and UIs; never null. Default: the class and the band ("Ranger 10 ± 2 m"); a band read with
    /// <see cref="FromTemplate"/> has the template's readable name.</summary>
    public string DisplayName
    {
        get => _displayName ?? string.Create(CultureInfo.InvariantCulture, $"{Class} {Preferred:0.##} ± {Variation:0.##} m");
        init => _displayName = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>The brain's class (<c>enemyClass</c>). Default <see cref="VillagerFightClass.Ranger"/>.</summary>
    public VillagerFightClass Class { get; init; } = VillagerFightClass.Ranger;

    /// <summary>The distance he keeps before he is engaged (<c>combatSetup.preferedDistance</c>; metres, zero or more; the
    /// game's own longest band is 22 ± 13). Default 10.</summary>
    public double Preferred { get; init; } = 10;

    /// <summary>How far the kept distance may vary either way (<c>preferedDistanceVariation</c>; metres, zero or more).
    /// Default 2.</summary>
    public double Variation { get; init; } = 2;

    /// <summary>The distance he keeps once engaged (<c>preferedDistanceEngaged</c>; metres, zero or more). Default 8.</summary>
    public double Engaged { get; init; } = 8;

    /// <summary>How far the engaged distance may vary either way (<c>preferedDistanceEngagedVariation</c>; metres, zero or
    /// more). Default 2.</summary>
    public double EngagedVariation { get; init; } = 2;

    /// <summary>The nearest distance his style's attacks may start from (the arsenal's <c>minRange</c>; metres, 0 to
    /// <see cref="AttackTo"/>). Used only with <see cref="AttackTo"/>; null: 0.</summary>
    public double? AttackFrom { get; init; }

    /// <summary>The furthest distance his style's attacks may start from (the arsenal's <c>maxRange</c>; metres, more than
    /// 0). Null (the default): his style's own reach, so the brain's own attacks start
    /// only in melee reach. Set: his style's moves in a Kiln-owned arsenal with this range, so the brain's attack decisions
    /// come at range (what plays then is <see cref="VillagerAttacks.Choose"/>'s to decide; a melee move swung from
    /// afar does not land). Values are kept to a quarter metre.</summary>
    public double? AttackTo { get; init; }

    /// <summary>A ranged band: <see cref="VillagerFightClass.Ranger"/>, <paramref name="preferred"/> ±
    /// <paramref name="variation"/>, engaged at 80% of <paramref name="preferred"/> with the same variation.</summary>
    public static VillagerFightRange Ranger(double preferred = 10, double variation = 2) =>
        new() { Class = VillagerFightClass.Ranger, Preferred = preferred, Variation = variation, Engaged = preferred * 0.8, EngagedVariation = variation };

    /// <summary>A caster band: <see cref="VillagerFightClass.Mage"/>, <paramref name="preferred"/> ±
    /// <paramref name="variation"/>, engaged at two thirds of <paramref name="preferred"/> with the same variation.</summary>
    public static VillagerFightRange Mage(double preferred = 12, double variation = 3) =>
        new() { Class = VillagerFightClass.Mage, Preferred = preferred, Variation = variation, Engaged = preferred * 2 / 3, EngagedVariation = variation };

    /// <summary>The class and band a game enemy's template has (<c>Enemy01BehaviorState.enemyClass</c> and
    /// <c>combatSetup.preferedDistance*</c>, as kiln.gamedata reads them now), named after the template; null when no
    /// template has that name, it has no enemy brain, or its class is not Melee, Ranger or Mage. Tick thread; needs
    /// kiln.gamedata.</summary>
    /// <param name="template">The template's name, such as <c>Enemy_Scavenger_Ranger_Crossbow02</c>.</param>
    /// <exception cref="ArgumentException">No name.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static VillagerFightRange? FromTemplate(string template)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        return VillagerRanged.Read(template);
    }
}
