// SPDX-License-Identifier: MIT
// The map menu's registrations and the menu built for one click (MapMenu's internals). Pure apart from calling the mods'
// providers and callbacks (as their mod, guarded): Kiln.Map.Tests builds menus here without a game.
namespace Kiln;

/// <summary>One built menu row: a group heading or an entry (with its submenu). <paramref name="Offer"/>: the server's offer
/// the row shows (MapActions.Offer, 0.2.0-dev.32.17), its top-level row and every row of its submenu.</summary>
internal sealed record MapMenuItem(string Label, bool Enabled, string? Reason, MapMenuEntry? Entry, ModContext? Owner,
    string ModId, IReadOnlyList<MapMenuItem> Children, bool IsHeading = false, MapOfferKey? Offer = null);

internal static class MapMenuModel
{
    // Kiln puts no limit on a mod's entries (owner 12-04, 0.2.0-dev.32.17: "arbitrary restrictions are out"): not their
    // number, their labels' length nor their submenus' depth. What stays is correctness: an entry with a label, a valid
    // action id, an argument kiln:map v1's request can carry, and no submenu that holds its own entry (a menu with no end).
    // FaultLimit is the exception guard: a callback that throws that many times in a row is removed (logged), the menu
    // carries on.
    internal const int FaultLimit = 5;

    internal sealed class Registration
    {
        public required ModContext? Owner;
        public required string ModId;
        public required string ModName;
        public required MapScope Scope;
        public MapMenuEntry? Entry;
        public Func<MapClick, IEnumerable<MapMenuEntry>?>? Provider;
        /// <summary>A server's offer (0.2.0-dev.32.17): its row, built when it came (no mod code runs for it here), its
        /// heading and its order.</summary>
        public MapMenuItem? Offered;
        public string? OfferGroup;
        public int OfferOrder;
        public long Seq;
        public int Faults;
        public volatile bool Live = true;
    }

    private static readonly object Lock = new();
    private static Registration[] _all = [];
    private static long _seq;
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    /// <summary>Tests: the caller's mod when there is no ModContext (null = ModContext.CurrentMod).</summary>
    internal static (string Id, string Name)? TestCaller;

    internal static IReadOnlyList<Registration> All
    {
        get
        {
            lock (Lock) return _all;
        }
    }

    /// <summary>The mod a member files what it adds under, or null for a late call, which adds nothing (logged once). A live
    /// mod's own thread, timer or await is that mod's (the code that hands over <paramref name="code"/>, its calling code,
    /// <paramref name="calling"/>, or its flow; since 1.0, before it threw). The retired instance's own call keeps the "is
    /// unloading" throw; in a member that is <paramref name="since10"/> it is a late call like the others.</summary>
    internal static (ModContext? Mod, string Id, string Name)? Caller(string api, System.Reflection.Assembly calling,
        string type = "MapMenu", Delegate? code = null, bool since10 = false)
    {
        if (TestCaller is { } t) return (null, t.Id, t.Name);
        var member = $"{type}.{api}";
        if (!since10) return ModContext.TryCallerOrRetired(member, calling, out var mod, code) ? Filed(member, mod) : null;
        return ModContext.TryCaller(member, calling, out var live, code) ? Filed(member, live) : null;
    }

    /// <summary><see cref="Caller"/> once the calling mod is known. Null too for a mod that went since its lookup, on a thread
    /// of its own (no mod on it): a late call by then.</summary>
    internal static (ModContext? Mod, string Id, string Name)? Filed(string member, ModContext? mod)
    {
        if (mod is null) throw new InvalidOperationException($"{member} must be called from a mod's code");
        if (!mod.Alive)
        {
            if (ModContext.RunsHere(mod)) throw new InvalidOperationException($"{member}: the mod {mod.Info.Id} is unloading");
            ModContext.LateCall(member, mod);
            return null;
        }
        return (mod, mod.Info.Id, string.IsNullOrWhiteSpace(mod.Info.Name) ? mod.Info.Id : mod.Info.Name);
    }

    /// <summary>For a read: the calling mod's id as <see cref="Caller"/> gives it, or null where Caller would not (no
    /// mod's code, a late call, or the mod is unloading).</summary>
    internal static string? CallerIdOrNull(System.Reflection.Assembly calling) =>
        TestCaller is { } t ? t.Id
        : ModContext.TryReader("MapActions.Offers", calling, out var mod) && mod is { Alive: true } ? mod.Info.Id : null;

    /// <summary>An entry and its whole submenu, any depth (no recursion over the mod's depth). One entry in several places
    /// is fine; an entry inside its own submenu is not (that menu has no end).</summary>
    internal static void Validate(MapMenuEntry root, string param)
    {
        var stack = new Stack<(MapMenuEntry Entry, bool Leave)>();
        var path = new HashSet<MapMenuEntry>(ReferenceEqualityComparer.Instance);  // the entries above the one at hand
        stack.Push((root, false));
        while (stack.Count > 0)
        {
            var (e, leave) = stack.Pop();
            if (leave)
            {
                path.Remove(e);
                continue;
            }
            ArgumentNullException.ThrowIfNull(e.Label, param + ".Label");
            if (e.Label.Length == 0 && e.LabelKey is null)
                throw new ArgumentException("a map menu entry has neither a label nor a label key", param);
            // kiln:map v1's request carries at most this many bytes of an argument (MapActionWire.Decode)
            if (e.Argument is { } a && System.Text.Encoding.UTF8.GetByteCount(a) > MapActions.MaxArgumentBytes)
                throw new ArgumentException($"a map action's argument is at most {MapActions.MaxArgumentBytes} UTF-8 bytes", param);
            if (e.Action is { } id) MapActions.ValidateId(id, param + ".Action");
            if (path.Contains(e))
                throw new ArgumentException($"the map menu entry '{Quote(e.Label)}' is inside its own submenu: a menu with no end", param);
            if (e.Children is { Count: > 0 } kids)
            {
                path.Add(e);
                stack.Push((e, true));
                for (var k = kids.Count - 1; k >= 0; k--)
                {
                    ArgumentNullException.ThrowIfNull(kids[k], param + ".Children");
                    stack.Push((kids[k], false));
                }
            }
        }
    }

    internal static MapMenuRegistration Add((ModContext? Mod, string Id, string Name) who, MapMenuEntry? entry,
        Func<MapClick, IEnumerable<MapMenuEntry>?>? provider, MapScope scope)
    {
        var r = new Registration
        {
            Owner = who.Mod, ModId = who.Id, ModName = who.Name, Scope = scope, Entry = entry, Provider = provider,
        };
        lock (Lock)
        {
            // watched before it is added: TryOnRetiring refuses a mod that went since Caller (its cleanup would never run)
            if (who.Mod is { } mod)
            {
                if (Watched.Contains(mod) ? mod.Gone : !mod.TryOnRetiring(() => RemoveOwnedBy(mod)))
                {
                    ModContext.LateCall(provider is null ? "MapMenu.Add" : "MapMenu.AddProvider", mod);
                    return Late();
                }
                Watched.Add(mod);
            }
            r.Seq = ++_seq;
            _all = [.. _all, r];
        }
        MapRuntime.EnsureClient();
        return new MapMenuRegistration(true, null) { Entry = r };
    }

    /// <summary>What a late call's add answers: nothing was added, so disposing it does nothing.</summary>
    internal static MapMenuRegistration Late() => new(false, "the calling mod has unloaded (a late call), so nothing was added");

    /// <summary>The server's offers (MapOfferClient): <paramref name="replace"/> go, <paramref name="add"/> come, in one
    /// swap (a menu built meanwhile sees the old set or the new one).</summary>
    internal static void SwapOffered(IReadOnlyList<Registration> replace, IReadOnlyList<Registration> add)
    {
        lock (Lock)
        {
            foreach (var r in replace) r.Live = false;
            foreach (var r in add) r.Seq = ++_seq;
            _all = [.. _all.Where(x => !replace.Any(o => ReferenceEquals(o, x))), .. add];
        }
    }

    internal static void Remove(Registration r)
    {
        r.Live = false;
        lock (Lock) _all = _all.Where(x => !ReferenceEquals(x, r)).ToArray();
    }

    internal static void RemoveOwnedBy(ModContext mod)
    {
        lock (Lock)
        {
            foreach (var r in _all.Where(x => ReferenceEquals(x.Owner, mod))) r.Live = false;
            _all = _all.Where(x => !ReferenceEquals(x.Owner, mod)).ToArray();
            Watched.Remove(mod);
        }
    }

    /// <summary>Whether Kiln's menu would have something for a click there: a live registration whose scope matches. The
    /// window thread asks this at the press (no mod code runs).</summary>
    internal static bool Applies(MapMarkerRef? marker)
    {
        foreach (var r in All)
            if (r.Live && r.Scope.Matches(marker, r.ModId)) return true;
        return false;
    }

    /// <summary>The menu for <paramref name="click"/>: each matching registration's entries (static, or its provider's),
    /// each entry's own scope and state, grouped (by <see cref="MapMenuEntry.Group"/>, else the mod's name) in a stable
    /// order: groups by their first registration, entries by <see cref="MapMenuEntry.Order"/> then registration order.
    /// Main thread. Everything of one registration is read inside one guard as its mod (the provider, its entries, their
    /// submenu lists, states): what throws there leaves out that registration only and counts as one of its faults.</summary>
    internal static IReadOnlyList<MapMenuItem> Build(MapClick click)
    {
        var rows = new List<(string Group, long GroupSeq, int Order, long Seq, MapMenuItem Item)>();
        foreach (var r in All)
        {
            if (!r.Live || !r.Scope.Matches(click.Marker, r.ModId)) continue;
            if (r.Offered is { } offered)
            {
                rows.Add((r.OfferGroup ?? r.ModName, r.Seq, r.OfferOrder, r.Seq, offered));
                continue;
            }
            var pass = new Pass(r, click);
            var ok = MapCalls.Invoke(r.Owner, pass.Collect, r.Entry is null ? "a map menu provider" : "a map menu entry", r.ModId, skipUnavailable: true);
            if (!ok || pass.Faulted)
            {
                Fault(r, r.Entry is null ? "a map menu provider" : "a map menu entry's State");
                if (!ok) continue;
            }
            else r.Faults = 0;
            foreach (var (group, order, item) in pass.Items) rows.Add((group, r.Seq, order, r.Seq, item));
        }
        var groupSeq = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (!groupSeq.TryGetValue(row.Group, out var s) || row.GroupSeq < s) groupSeq[row.Group] = row.GroupSeq;
        var result = new List<MapMenuItem>();
        foreach (var g in rows.GroupBy(x => x.Group).OrderBy(g => groupSeq[g.Key]).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            result.Add(new MapMenuItem(g.Key, false, null, null, null, "", [], IsHeading: true));
            result.AddRange(g.OrderBy(x => x.Order).ThenBy(x => x.Seq).Select(x => x.Item));
        }
        if (MapCustomPinStore.HasKindsOrPins)
            result.AddRange(MapCustomPinUi.BuildMenuItems(click));
        return result;
    }

    /// <summary>One registration's part of a menu, read as its mod (inside <see cref="MapCalls.Invoke"/>).</summary>
    private sealed class Pass(Registration r, MapClick click)
    {
        public readonly List<(string Group, int Order, MapMenuItem Item)> Items = new();
        public bool Faulted;  // a State callback threw (the entry is left out)

        public void Collect()
        {
            IEnumerable<MapMenuEntry>? entries = r.Entry is { } e ? [e] : r.Provider!(click);
            if (entries is null) return;
            foreach (var entry in entries)
            {
                if (entry is null) continue;
                if (r.Entry is null)
                {
                    try { Validate(entry, "entry"); }
                    catch (ArgumentException ex)
                    {
                        Log(r, LogLevel.Warn, $"a map menu provider returned a bad entry: {ex.Message}");
                        continue;
                    }
                    if (!entry.Scope.Matches(click.Marker, r.ModId)) continue;
                }
                if (Item(entry) is { } item) Items.Add((entry.Group ?? r.ModName, entry.Order, item));
            }
        }

        /// <summary>An entry's row with its submenu, any depth, without recursion. Each entry's State is asked before its
        /// children's. An entry the mod's lists put back inside its own submenu after it was added is left out there, with
        /// a line (that menu has no end); the rest of the submenu stays.</summary>
        private MapMenuItem? Item(MapMenuEntry root)
        {
            var stack = new Stack<Frame>();
            var path = new HashSet<MapMenuEntry>(ReferenceEqualityComparer.Instance);
            if (Enter(root) is not { } top) return null;
            stack.Push(top);
            path.Add(root);
            while (true)
            {
                var f = stack.Peek();
                var children = f.Entry.Children;
                if (children is not null && f.Next < children.Count)
                {
                    var c = children[f.Next++];
                    if (c is null) continue;  // a null the mod's list got later: skipped
                    if (path.Contains(c))
                    {
                        if (!_toldLoop)
                        {
                            _toldLoop = true;
                            Log(r, LogLevel.Warn, $"the map menu entry '{Quote(c.Label)}' is inside its own submenu: left out there (a menu with no end)");
                        }
                        continue;
                    }
                    if (Enter(c) is { } cf)
                    {
                        stack.Push(cf);
                        path.Add(c);
                    }
                    continue;
                }
                stack.Pop();
                path.Remove(f.Entry);
                var item = children is { Count: > 0 } && f.Kids.Count == 0
                    ? null  // a submenu with nothing left in it
                    : new MapMenuItem(f.Label, f.State.Enabled, f.State.Enabled ? null : f.State.Reason ?? "not available", f.Entry,
                        r.Owner, r.ModId, f.Kids);
                if (stack.Count == 0) return item;
                if (item is not null) stack.Peek().Kids.Add(item);
            }
        }

        private bool _toldLoop;

        private sealed class Frame(MapMenuEntry entry, string label, MapEntryState state)
        {
            public readonly MapMenuEntry Entry = entry;
            public readonly string Label = label;
            public readonly MapEntryState State = state;
            public readonly List<MapMenuItem> Kids = new();
            public int Next;
        }

        /// <summary>The entry's state and label, or null: hidden, or its State threw.</summary>
        private Frame? Enter(MapMenuEntry e)
        {
            var state = e.State is null ? MapEntryState.Shown : MapEntryState.Hidden;
            if (e.State is { } f && !MapCalls.Invoke(r.Owner, () => state = f(click), "a map menu entry's State", r.ModId, skipUnavailable: true))
            {
                Faulted = true;
                return null;
            }
            if (!state.Visible) return null;
            var label = e.Label;
            if (e.LabelKey is { } key && r.Owner is { } mod)
            {
                try { label = mod.Locale.Get(key); }
                catch (Exception ex) { Log(r, LogLevel.Warn, $"the map menu label {key} could not be read: {ex.Message}"); }
            }
            return new Frame(e, label ?? "", state);
        }
    }

    /// <summary>A mod's text as Kiln's own error and log lines quote it: its first 64 characters. Only Kiln's message is
    /// short; the mod's text itself is never cut.</summary>
    internal static string Quote(string? s) => s is null ? "" : s.Length <= 64 ? s : s[..64] + "…";

    /// <summary>One fault of a registration's code; five in a row remove it.</summary>
    private static void Fault(Registration r, string what)
    {
        if (++r.Faults < FaultLimit) return;
        Log(r, LogLevel.Error, $"{what} failed {FaultLimit} times in a row: its map menu registration was removed");
        Remove(r);
    }

    private static void Log(Registration r, LogLevel level, string text)
    {
        if (r.Owner is { } mod) mod.Log.Write(level, text);
        else MapCalls.Log(level, $"{r.ModId}: {text}");
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _all = [];
            _seq = 0;
            Watched.Clear();
        }
        TestCaller = null;
    }
}

/// <summary>Running a mod's code as that mod (the Kiln.Network pattern): its synchronization context and CurrentMod, a
/// throw logged under it and reported as false.</summary>
internal static class MapCalls
{
    internal static Action<LogLevel, string>? TestLog;

    public static bool Invoke(ModContext? mod, Action action, string what, string? modId = null, bool skipUnavailable = false)
    {
        if (mod is not null && !mod.Alive) return false;
        using var admission = ModAttribution.Admit(mod);
        if (admission.Refused) return skipUnavailable;  // skipped draws are not faults, permission checks still fail closed
        var previousMod = ModAttribution.Capture();
        previousMod.SwitchToScheduled(mod);
        try
        {
            action();
            return true;
        }
        catch (Exception e)
        {
            if (mod is not null) mod.Log.Error(e, $"{what} threw");
            else Log(LogLevel.Error, $"{(modId is null ? "" : modId + ": ")}{what} threw: {e}");
            return false;
        }
        finally
        {
            previousMod.Restore();
        }
    }

    public static void Log(LogLevel level, string text)
    {
        if (TestLog is { } t)
        {
            t(level, text);
            return;
        }
        try { Backend.Current.Log(0, level, "kiln.map: " + text); }
        catch { /* no host (tests without a log) */ }
    }
}
