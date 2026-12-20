// SPDX-License-Identifier: MIT
// A villager's own attacks and rules (NpcBlock.Behaviour on a villager with a combat body, since 1.0): an arsenal of his own on top of the
// one his fight order gives him. A fight order sets his style's arsenal (VillagerMoves), or its reach variant for a band (VillagerRanged),
// under villager combat's owner; when his NPC block adds attacks or rules, that order's arsenal is instead a Kiln arsenal that starts
// from it (ArsenalSpec.From: the style's moves stay at their indexes, his come after) with his additions, one per base arsenal, written
// the first time an order of his asks for it, under his NPC's own owner. Shared styles and every other villager are untouched. The
// writer's refusal (a full arsenal, a field the game's reflection lacks) is logged once and leaves him on the base arsenal: the order
// is not refused for his block's additions. Bind and unbind give his order's arsenal again at once (VillagerFights.Rearm), so the
// arsenal of his own is never removed while he uses it. Server, tick thread.
namespace Kiln;

/// <summary>A villager's own additions to the arsenal his fight order gives him (NpcCompiler lowers them from his behaviour).</summary>
internal sealed class VillagerAdditions
{
    /// <summary>For kiln.log: "&lt;mod&gt;: npc &lt;name&gt;".</summary>
    public required string Name;
    /// <summary>The mod the attack and rule GUIDs derive from.</summary>
    public required string Mod;
    /// <summary>The NPC block's key: his arsenals' GUIDs and sources derive from it.</summary>
    public required string Key;
    /// <summary>The NPC's own owner. No mod: his arsenals go when his mind lets go of him, after his order's arsenal is set again.</summary>
    public required Creatures.OwnerKey Owner;
    /// <summary>The defining mod: the code of his rules is bound as it.</summary>
    public ModContext? Context;
    public required IReadOnlyList<ArsenalAttack> Attacks;
    public required IReadOnlyList<ArsenalRule> Rules;

    internal readonly Dictionary<Guid, ArsenalHandle?> Composed = [];  // base arsenal -> his (null: the writer refused it)
}

internal static class VillagerArsenals
{
    // tick thread
    private static readonly Dictionary<EntityId, (VillagerAdditions A, Func<bool> Current)> By = [];
    private static readonly HashSet<Guid> Own = [];

    // Seams for tests: the writer (Arsenals.DefineFor, as the defining mod), its removal, and his order's arsenal again (VillagerFights.Rearm).
    internal static Func<Guid, ArsenalSpec, VillagerAdditions, string, ArsenalHandle?> Write = static (id, spec, a, source) =>
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(a.Context);
        try { return Arsenals.DefineFor(id, spec, a.Owner, a.Mod, source); }
        finally { outer.Restore(); }
    };
    internal static Action<ArsenalHandle> Remove = static h => h.Dispose();
    internal static Func<EntityId, bool> Rearm = static e => VillagerCombat.Fights.Rearm(e);
    internal static Action<string> Warn = static text => Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: " + text);

    /// <summary>The GUID of his arsenal on <paramref name="base"/>: <c>UUIDv5(&lt;mod&gt;:arsenal:&lt;key&gt;@&lt;base&gt;)</c>.</summary>
    internal static Guid IdOf(VillagerAdditions a, Guid @base) => RuleIds.Derive(a.Mod, "arsenal", $"{a.Key}@{@base}");

    /// <summary>Its source under his NPC's owner: one per base arsenal.</summary>
    internal static string SourceOf(VillagerAdditions a, Guid @base) => $"blocks:{a.Key}:villager@{@base}";

    /// <summary>His mind found him: his order's arsenal (if he has one now) takes his additions from now on, while
    /// <paramref name="current"/> says the entity is still the body the mind found (an id the world gives another body takes none).</summary>
    [TickThreadOnly]
    internal static void Bind(EntityId e, VillagerAdditions a, Func<bool> current)
    {
        var had = By.TryGetValue(e, out var was);
        By[e] = (a, current);
        if (had && ReferenceEquals(was.A, a)) return;
        Rearm(e);
        if (had && !By.Values.Any(b => ReferenceEquals(b.A, was.A))) Drop(was.A);
    }

    /// <summary>His mind lets go of him: in the same world his order's arsenal is set again without the additions, then the arsenals of
    /// his own go. Another mind's binding of a reused entity id stays.</summary>
    [TickThreadOnly]
    internal static void Unbind(EntityId e, VillagerAdditions a, bool sameWorld)
    {
        if (By.TryGetValue(e, out var now) && ReferenceEquals(now.A, a))
        {
            By.Remove(e);
            if (sameWorld) Rearm(e);
        }
        if (!By.Values.Any(b => ReferenceEquals(b.A, a))) Drop(a);
    }

    /// <summary>The arsenal his order sets on <paramref name="base"/> (his style's, or its reach variant): his own on it when his NPC
    /// block adds to it, written on the first ask; else <paramref name="base"/>.</summary>
    [TickThreadOnly]
    internal static Guid For(EntityId e, Guid @base)
    {
        if (!By.TryGetValue(e, out var b) || !b.Current() || b.A is not { } a || a.Attacks.Count == 0 && a.Rules.Count == 0) return @base;
        if (a.Composed.TryGetValue(@base, out var known)) return known?.Id ?? @base;
        var spec = new ArsenalSpec { From = @base, Attacks = [.. a.Attacks], Rules = [.. a.Rules] };
        ArsenalHandle? h = null;
        try
        {
            h = Write(IdOf(a, @base), spec, a, SourceOf(a, @base));
        }
        catch (Exception x) when (VillagerFights.Refusal(x))
        {
            Warn($"villager {e}: {a.Name}: his own attacks and rules could not be added to arsenal {@base} ({x.Message}); he fights with its moves alone");
        }
        a.Composed[@base] = h;
        if (h == null) return @base;
        Own.Add(h.Id);
        return h.Id;
    }

    /// <summary>Whether a mind's additions are bound to <paramref name="e"/> now (tests).</summary>
    internal static bool Bound(EntityId e, VillagerAdditions a) => By.TryGetValue(e, out var b) && ReferenceEquals(b.A, a);

    /// <summary>An arsenal of a villager's own (the attack choices ask for villagers on it).</summary>
    internal static bool IsOwn(Guid arsenal) => Own.Contains(arsenal);

    private static void Drop(VillagerAdditions a)
    {
        foreach (var h in a.Composed.Values)
        {
            if (h == null) continue;
            Own.Remove(h.Id);
            Remove(h);
        }
        a.Composed.Clear();
    }

    /// <summary>Tests: forget every binding (nothing is written or removed).</summary>
    internal static void Reset()
    {
        By.Clear();
        Own.Clear();
    }
}
