// SPDX-License-Identifier: MIT
// VillagerFightRange over the real game (since 0.2.0-dev.33.3, ask S): the enemy brain's class and preferred-distance band on a
// fighting villager's private Enemy01BehaviorState copy (kiln.creatures' copies: him alone), as layers of villager combat's own
// owner (kiln.villagers:combat), so Stand (GameVillagerCombat.Clear) drops them with the rest; and the reach variants of the style
// arsenals (Kiln-owned, as VillagerMoves' own). Evidence: docs/re/villager-ranged.md.
using System.Globalization;

namespace Kiln;

/// <summary>The checks, paths and arsenals of <see cref="VillagerFightRange"/>.</summary>
internal static class VillagerRanged
{
    // Enemy01BehaviorState (server 27235125: 2512 B): combatSetup at +0x0 (keen::enemy01::CombatSetup), enemyClass at +0x990.
    internal const string ClassPath = "enemyClass", PreferredPath = "combatSetup.preferedDistance",
        VariationPath = "combatSetup.preferedDistanceVariation", EngagedPath = "combatSetup.preferedDistanceEngaged",
        EngagedVariationPath = "combatSetup.preferedDistanceEngagedVariation";

    /// <summary>Every path a range writes, in the order they are written.</summary>
    internal static readonly IReadOnlyList<string> Paths = [ClassPath, PreferredPath, VariationPath, EngagedPath, EngagedVariationPath];

    // Only what the game cannot hold is refused (mods choose their distances, Kiln sets no limits): each value is a float32
    // field of the brain's template copy (an arsenal's minRange/maxRange too), so a distance is finite, zero or more and fits
    // a float.
    private static void Within(double v, double min, double max, string name)
    {
        if (!double.IsFinite(v) || v < min || v > max) throw new ArgumentOutOfRangeException(name, v, $"outside {min} to {max}");
    }

    private const double MaxFloat = float.MaxValue;

    /// <summary>Throws for a range that cannot be set (VillagerFights.Check calls it with the options).</summary>
    internal static void Check(VillagerFightRange? r)
    {
        if (r is null) return;
        if (!Enum.IsDefined(r.Class)) throw new ArgumentOutOfRangeException("Range.Class", r.Class, "not a fight class");
        Within(r.Preferred, 0, MaxFloat, "Range.Preferred");
        Within(r.Variation, 0, MaxFloat, "Range.Variation");
        Within(r.Engaged, 0, MaxFloat, "Range.Engaged");
        Within(r.EngagedVariation, 0, MaxFloat, "Range.EngagedVariation");
        if (r.AttackTo is { } to)
        {
            if (!double.IsFinite(to) || to <= 0 || to > MaxFloat)
                throw new ArgumentOutOfRangeException("Range.AttackTo", to, "more than 0, and finite");
            if (r.AttackFrom is { } from) Within(from, 0, to, "Range.AttackFrom");
        }
        else if (r.AttackFrom is not null)
            throw new ArgumentOutOfRangeException("Range.AttackFrom", r.AttackFrom, "AttackFrom needs AttackTo");
    }

    /// <summary>A distance kept to a quarter metre (the reach variants' key).</summary>
    internal static double Quarter(double v) => Math.Round(v * 4, MidpointRounding.AwayFromZero) / 4;

    /// <summary>The reach band a range asks for, kept to a quarter metre (max at least a quarter metre); null: the style's own.</summary>
    internal static (double From, double To)? Band(VillagerFightRange? r)
    {
        if (r?.AttackTo is not { } to) return null;
        var max = Math.Max(0.25, Quarter(to));
        return (Math.Min(Quarter(r.AttackFrom ?? 0), max), max);
    }

    /// <summary>The source of a reach variant under VillagerMoves' owner: <c>kiln:villager-moves/&lt;key&gt;@&lt;from&gt;-&lt;to&gt;</c>.</summary>
    internal static string SourceOf(VillagerMoves.Style s, double from, double to) =>
        string.Create(CultureInfo.InvariantCulture, $"{VillagerMoves.SourceOf(s)}@{from:0.##}-{to:0.##}");

    /// <summary>The fixed GUID of a reach variant: <c>UUIDv5(kiln:arsenal:villager-&lt;key&gt;@&lt;from&gt;-&lt;to&gt;)</c>.</summary>
    internal static Guid IdOf(VillagerMoves.Style s, double from, double to) =>
        RuleIds.Derive("kiln", "arsenal", string.Create(CultureInfo.InvariantCulture, $"villager-{s.Key}@{from:0.##}-{to:0.##}"));

    /// <summary>The style's arsenal (<see cref="VillagerMoves.Spec"/>) with every attack's range set to the band.</summary>
    internal static ArsenalSpec Spec(VillagerMoves.Style s, double from, double to) => new()
    {
        Attacks = VillagerMoves.Spec(s).Attacks.Select(a => new ArsenalAttack
        {
            Name = a.Name, Sequence = a.Sequence, Style = a.Style, Chance = a.Chance, Threat = a.Threat,
            MinRange = from, MaxRange = to, Flags = a.Flags,
        }).ToList(),
    };

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Guid> Written = new(StringComparer.Ordinal);

    /// <summary>The arsenal a fighting villager of <paramref name="style"/> gets with <paramref name="range"/>:
    /// <paramref name="own"/> (his style's) without a reach band, else the style's reach variant, written on the first ask in
    /// this process (VillagerMoves' owner and writer; no Kiln-side count limit). The writer's own exceptions pass through
    /// (a full arsenal table: the order is refused).</summary>
    [TickThreadOnly]
    internal static Guid Arsenal(VillagerFightStyle style, Guid own, VillagerFightRange? range)
    {
        if (Band(range) is not { } band) return own;
        var s = VillagerMoves.At((int)style) ?? throw new ArgumentOutOfRangeException(nameof(style), style, "not a fight style");
        var source = SourceOf(s, band.From, band.To);
        lock (Gate)
        {
            if (Written.TryGetValue(source, out var id)) return id;
            id = VillagerMoves.Write(IdOf(s, band.From, band.To), Spec(s, band.From, band.To), source);
            Written[source] = id;
            return id;
        }
    }

    /// <summary>True for a reach variant written in this process (ask S2: VillagerAttackChoices asks for villagers on it).</summary>
    internal static bool IsVariant(Guid arsenal)
    {
        lock (Gate) return Written.ContainsValue(arsenal);
    }

    /// <summary>Tests: forget the variants written.</summary>
    internal static void Reset()
    {
        lock (Gate) Written.Clear();
    }

    // Seam for tests: a template's Enemy01BehaviorState field (kiln.gamedata), or null when there is none.
    internal static Func<string, string, ContentValue?> Field = static (template, path) =>
    {
        var t = Content.Templates.Get(template);
        if (t is null) return null;
        try { return t.Get("Enemy01BehaviorState." + path); }
        catch (KeyNotFoundException) { return null; }
    };

    internal static Func<string, string?> TemplateName = static template => Content.Templates.Get(template)?.DisplayName;

    /// <summary><see cref="VillagerFightRange.FromTemplate"/>: null for a template without the brain's fields (kiln.gamedata
    /// refuses the path: no such component or field) or with a class this API does not know.</summary>
    internal static VillagerFightRange? Read(string template)
    {
        try
        {
            return ReadFields(template);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static VillagerFightRange? ReadFields(string template)
    {
        if (Field(template, ClassPath) is not { } cls) return null;
        double N(string path) => Field(template, path)?.AsDouble ?? 0;
        if (cls.Integer is < 0 or > 2) return null;  // not one of keen::enemy01::EnemyClass' three: not his to copy
        var c = (VillagerFightClass)cls.Integer;
        static double Fit(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, MaxFloat) : 0;
        return new VillagerFightRange
        {
            DisplayName = TemplateName(template) ?? DisplayNames.FromDebugName(template),
            Class = c,
            Preferred = Fit(N(PreferredPath)),
            Variation = Fit(N(VariationPath)),
            Engaged = Fit(N(EngagedPath)),
            EngagedVariation = Fit(N(EngagedVariationPath)),
        };
    }
}

internal sealed partial class GameVillagerCombat
{
    // The range's paths on his private brain copy, under villager combat's owner: his body's own values first (a fight
    // without a range, or a new one), then this fight's. Clear (Stand) drops every layer of the owner anyway.
    public void Range(EntityId v, VillagerFightStyle style, Guid arsenal, VillagerFightRange? range)
    {
        var c = Ref(v);
        foreach (var path in VillagerRanged.Paths) c.Ai.Reset(path);
        if (range is null) return;
        c.Ai.Set(VillagerRanged.ClassPath, range.Class.ToString());
        c.Ai.Set(VillagerRanged.PreferredPath, range.Preferred);
        c.Ai.Set(VillagerRanged.VariationPath, range.Variation);
        c.Ai.Set(VillagerRanged.EngagedPath, range.Engaged);
        c.Ai.Set(VillagerRanged.EngagedVariationPath, range.EngagedVariation);
    }

    // His order's arsenal under villager combat's owner: Values set his style's; the reach variant for a band replaces it, and his NPC
    // block's own attacks and rules go on whichever it is (VillagerArsenals). Set every time (VillagerFights.Rearm: he may have had his
    // own before).
    public void Arsenal(EntityId v, VillagerFightStyle style, Guid arsenal, VillagerFightRange? range) =>
        Ref(v).Arsenal = VillagerArsenals.For(v, VillagerRanged.Arsenal(style, arsenal, range));
}
