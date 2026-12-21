// SPDX-License-Identifier: MIT
// The contexts of data packs' keys (KeyBindingBlock.Context). A pack has no code to set KeyContext.Active, so Kiln follows the
// value its key names: one KeyContext per value, shared by every key that names it (a game.* value's by every pack's), its
// Active the value now in one written form (Canonical), which is what a key's `is` was compiled to. UiRuntime's tick writes
// Active when the value changes, and only then: what a mod's code set there meanwhile stays until that. A key press looks too:
// an offline world has no ticks while it is paused.
using System.Globalization;

namespace Kiln;

internal static class UiKeyContexts
{
    // A demand the world collector refused (a mod at its budget) is asked again after this long.
    private const long AskAgainMs = 1000;

    private sealed class Followed
    {
        public Followed(string mod, KeyContextPlan plan)
        {
            Mod = mod;
            Plan = plan;
            Context = new() { Follows = plan.Of.Name, Refresh = () => AtPress(this) };
        }

        public readonly string Mod;
        public readonly KeyContext Context;
        public KeyContextPlan Plan;  // the last key's: a reload may bring another config
        public int Keys;
        public object? Raw;       // the value as last read, to tell "nothing changed" without writing it
        public string? Written;   // what it was then
        public UiDemandRegistration? Demand;
        public long AskAt;
        public bool Told;         // that asking failed, once
        public long Reads;        // reads begun (Interlocked): each read's turn
        public long Applied;      // the turn of the read Raw came from (under Gate): an older read is not written over it
    }

    private static readonly object Gate = new();
    // Kept when their last key goes, so a value's context stays the same one over a reload. As many as values packs named.
    private static readonly Dictionary<string, Followed> All = new(StringComparer.Ordinal);
    private static Followed[] _live = [];

    // a game value is the same for everyone; the others are a mod's own config, data or view
    private static string KeyOf(string mod, UiBinding of) => of.Source == UiSource.Game ? of.Name : $"{mod}\n{of.Name}";

    /// <summary>The one text a value is compared by, or null when it cannot be read now. Two values have one text exactly when a
    /// condition's <c>==</c> calls them equal: an option by its own name, a number without zeros that say nothing, and an old
    /// (<c>game.*</c>, <c>config.*</c>) free text in lower case, because those compare without case.</summary>
    public static string? Canonical(UiBinding of, object? value, IReadOnlyList<string>? options) => value switch
    {
        null or UiUnavailable => null,
        bool b => b ? "true" : "false",
        double d => d == 0 ? "0" : d.ToString("R", CultureInfo.InvariantCulture),
        decimal m => UiCanonical.Text(m),
        string s when options != null => Option(options, s) ?? s,
        string s => of.Strict ? s : s.ToLowerInvariant(),
        _ => UiBindings.Text(value, null),
    };

    public static string? Option(IReadOnlyList<string> options, string text)
    {
        for (var i = 0; i < options.Count; i++)
            if (string.Equals(options[i], text, StringComparison.OrdinalIgnoreCase)) return options[i];
        return null;
    }

    /// <summary>One more key follows the value: its shared context, <see cref="KeyContext.Active"/> already what the value is.</summary>
    public static KeyContext Follow(string mod, KeyContextPlan plan)
    {
        Followed f;
        lock (Gate)
        {
            var key = KeyOf(mod, plan.Of);
            if (!All.TryGetValue(key, out f!)) All[key] = f = new Followed(mod, plan);
            f.Plan = plan;
            f.Raw = null;  // written again: its options may be spelled another way now
            if (f.Keys++ == 0) _live = [.. All.Values.Where(x => x.Keys > 0)];
        }
        Look(f);
        return f.Context;
    }

    /// <summary>One key less. With the last one the context goes quiet: it names no old value.</summary>
    public static void Leave(string mod, KeyContextPlan plan)
    {
        UiDemandRegistration? demand;
        lock (Gate)
        {
            if (!All.TryGetValue(KeyOf(mod, plan.Of), out var f) || f.Keys == 0 || --f.Keys > 0) return;
            _live = [.. All.Values.Where(x => x.Keys > 0)];
            f.Raw = f.Written = null;
            f.Context.SetFollowed(null);
            demand = f.Demand;
            f.Demand = null;
        }
        demand?.Dispose();
    }

    /// <summary>The service tick (UiRuntime.Pump): writes the values that changed.</summary>
    internal static void Update()
    {
        foreach (var f in _live) Look(f);
    }

    // The key's thread: the window's for a key or the mouse, the one the game polls the controller from for a pad button
    // (kiln_ui.h). Every game.* value may be read on any thread (kiln.ui's status and screen, kiln.client's state and kiln.map's
    // menu state are copies, the clock is the computer's), and a config's entry is what a window's frame reads on the render
    // thread. The other sources (mod.*, world.*, stats.*) change on a tick only, so the tick's look is enough.
    private static void AtPress(Followed f)
    {
        if (!f.Plan.Of.Strict) Look(f);
    }

    private static void Look(Followed f)
    {
        if (f.Plan.Of.World != UiWorldFields.None) Ask(f);
        // A read that a later one overtook and that read something else may have read after it (it took its turn, then
        // waited before reading while the value changed): one more read, begun after that newer one wrote, reads it again.
        if (!LookOnce(f)) LookOnce(f);
    }

    // False when a read that began later had already written and this one read another value.
    private static bool LookOnce(Followed f)
    {
        var plan = f.Plan;
        var turn = Interlocked.Increment(ref f.Reads);
        var raw = Read(f.Mod, plan.Of);  // outside the lock: a config or a world read takes its own
        lock (Gate)
        {
            if (f.Keys == 0) return true;
            // The tick and a press read at the same time: the read that began later is the newer value, so one that began
            // earlier and ends last (the tick's, overtaken by a press on the key's thread) does not write its older value.
            if (turn < f.Applied) return Equals(raw, f.Raw);
            f.Applied = turn;
            if (raw != null && raw.Equals(f.Raw)) return true;
            f.Raw = raw;
            var now = Canonical(plan.Of, raw, plan.Options);
            if (now == f.Written) return true;
            f.Written = now;
            f.Context.SetFollowed(now);
            return true;
        }
    }

    private static object? Read(string mod, UiBinding of)
    {
        try
        {
            return of.Strict ? new UiRefreshContext(new UiScope { Mod = mod }).Value(of) : UiBindings.Read(of);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }  // as a value that cannot be read now
    }

    // A live value is gathered only while someone asks for it, as for a hidden HUD line's condition.
    private static void Ask(Followed f)
    {
        var now = UiRuntime.Clock();
        lock (Gate)
        {
            if (f.Keys == 0 || f.Demand is { Ok: true } || now < f.AskAt) return;
            f.AskAt = now + AskAgainMs;
        }
        UiDemandRegistration? demand;
        try { demand = UiWorldSource.Demand(f.Mod, f.Plan.Of.World); }
        catch (Exception e) when (e is not OutOfMemoryException)  // the key stays, and does not fire
        {
            if (!f.Told) BlocksBridge.Log(LogLevel.Warn, $"blocks: {f.Mod}: ui: a key's context: live values for {f.Plan.Of.Name}: {e.Message}");
            f.Told = true;
            return;
        }
        lock (Gate)
        {
            if (f.Keys > 0) (f.Demand, demand) = (demand, f.Demand);
        }
        demand?.Dispose();  // the refused one before it, or this one when the last key went meanwhile
    }

    internal static void ResetForTests()
    {
        Followed[] all;
        lock (Gate)
        {
            all = [.. All.Values];
            All.Clear();
            _live = [];
            foreach (var f in all) f.Keys = 0;
        }
        foreach (var f in all) f.Demand?.Dispose();
    }
}
