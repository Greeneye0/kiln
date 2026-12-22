// SPDX-License-Identifier: MIT
// Kiln.ActionSpeed's state: each mod's values (ModContext), their product (the effective view), the native table
// (kiln.combat.speed, which applies them) and the kiln:speed relay (ActionSpeedRelay). docs/kiln/services/combat.md,
// "Action speed".
//
// Server or host: the view is computed from the mods' values; Kiln pushes it to the native table and sends it to joined
// Kiln clients. Since 0.2.0-dev.32.9 (kiln#172) a view also holds the weapon class layers (by the game's class name;
// ActionSpeedClasses maps names to the ids of the game's data), multiplied the same way. Since 0.2.0-dev.32.37 a view
// also holds the item factors: the mods' (SetItem) multiplied, and, for reads and the relay, times the items registry's
// attackSpeed factor that kiln.combat.speed holds (its registry_item_rates; the native table multiplies the two itself,
// so only the mods' layer is pushed). A joined client: the view is the server's (ActionSpeedRelay), pushed to its own
// native table, which applies it to the local player's prediction and presentation only; its own mods cannot write.
using System.Reflection;
namespace Kiln;

internal static unsafe class ActionSpeedState
{
    /// <summary>Every action kind (Melee, Bow, Tool, and since 0.2.0-dev.32.37 Staff and Wand).</summary>
    public const int Kinds = SpeedNative.AllKinds;

    /// <summary>An effective view: the rates every player without values of their own has, and the players with. A row
    /// shorter than <see cref="Kinds"/> (the server's Rates message carries three) reads 1 for the kinds past it.</summary>
    internal sealed record View(double[] Defaults, IReadOnlyDictionary<uint, double[]> Players)
    {
        public static readonly View Empty = new([1, 1, 1, 1, 1], new Dictionary<uint, double[]>());

        /// <summary>The class layers: each class's rate for every player without one of their own (by the game's name).</summary>
        public IReadOnlyDictionary<string, double> ClassDefaults { get; init; } = NoClasses;

        /// <summary>The class layers of players with values of their own (only the classes they have).</summary>
        public IReadOnlyDictionary<uint, IReadOnlyDictionary<string, double>> ClassPlayers { get; init; } =
            new Dictionary<uint, IReadOnlyDictionary<string, double>>();

        public double Rate(uint player, int kind) =>
            At(Players.TryGetValue(player, out var r) ? r : Defaults, kind);

        /// <summary>The default rate of one kind (1 past the row).</summary>
        public double Default(int kind) => At(Defaults, kind);

        private static double At(double[] row, int kind) => (uint)kind < (uint)row.Length ? row[kind] : 1.0;

        /// <summary>This view with kinds [first, first + count) taken from <paramref name="from"/> (defaults and players; a
        /// player either one lacks reads that one's defaults), the other kinds and the class layers kept. Players whose row
        /// ends up equal to the defaults are left out. A joined client merges the server's messages with it: Rates carries
        /// the first three kinds, KindRates the ones after (since 0.2.0-dev.32.37).</summary>
        public View WithKinds(View from, int first, int count)
        {
            bool Taken(int k) => k >= first && k < first + count;
            var d = new double[Kinds];
            for (var k = 0; k < Kinds; k++) d[k] = Taken(k) ? from.Default(k) : Default(k);
            var players = new Dictionary<uint, double[]>();
            foreach (var e in Players.Keys.Union(from.Players.Keys))
            {
                var r = new double[Kinds];
                var own = false;
                for (var k = 0; k < Kinds; k++)
                {
                    r[k] = Taken(k) ? from.Rate(e, k) : Rate(e, k);
                    own |= r[k] != d[k];
                }
                if (own) players[e] = r;
            }
            return this with { Defaults = d, Players = players };
        }

        public double ClassRate(uint player, string name) =>
            ClassPlayers.TryGetValue(player, out var own) && own.TryGetValue(name, out var v) ? v
            : ClassDefaults.TryGetValue(name, out var d) ? d : 1.0;

        public bool HasClasses => ClassDefaults.Count > 0 || ClassPlayers.Count > 0;

        /// <summary>The effective item factors (since 0.2.0-dev.32.37): every mod's value and the items registry's
        /// multiplied, clamped. Only items whose factor is not 1. On a joined client: the server's.</summary>
        public IReadOnlyDictionary<uint, double> ItemRates { get; init; } = NoItems;

        /// <summary>What goes to the native item layer: on a server or host the mods' factors alone (the native table
        /// multiplies the registry's itself); on a joined client the server's effective ones.</summary>
        public IReadOnlyDictionary<uint, double> NativeItemRates { get; init; } = NoItems;

        public double ItemRate(uint item) => ItemRates.TryGetValue(item, out var v) ? v : 1.0;

        public bool HasItems => ItemRates.Count > 0 || NativeItemRates.Count > 0;

        public bool IsIdentity => Defaults.All(d => d == 1) && Players.Values.All(r => r.All(x => x == 1)) &&
                                  ClassDefaults.Values.All(x => x == 1) && ClassPlayers.Values.All(c => c.Values.All(x => x == 1)) &&
                                  ItemRates.Values.All(x => x == 1);
    }

    internal static readonly IReadOnlyDictionary<uint, double> NoItems = new Dictionary<uint, double>();

    internal static readonly IReadOnlyDictionary<string, double> NoClasses =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

    private sealed class Values
    {
        public readonly double?[] Default = new double?[Kinds];
        public readonly Dictionary<uint, double?[]> Players = new();
        public readonly Dictionary<string, double> ClassDefault = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<uint, Dictionary<string, double>> ClassPlayers = new();
        public readonly Dictionary<uint, double> Items = new();  // since 0.2.0-dev.32.37: SetItem
        public bool Empty => Default.All(d => d is null) && Players.Count == 0 && ClassDefault.Count == 0 && ClassPlayers.Count == 0 &&
                             Items.Count == 0;
    }

    private static readonly object Gate = new();
    private static readonly object NoMod = new();  // values set outside any mod's code
    private static readonly Dictionary<object, Values> ByMod = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static List<(Action<ActionSpeedChanged> Fn, ModContext? Mod)> _handlers = [];
    private static View _computed = View.Empty, _remote = View.Empty, _applied = View.Empty;
    private static bool _joined, _warnedNative;
    private static int _pushedClasses = -1;  // how many game classes were known at the last push (a later read re-pushes)
    private static int _pushedItems;         // rows in the native item layer since the last push (none: no push needed)
    private static bool _warnedItems, _warnedItemLimit;
    // the items registry's factors as kiln.combat.speed last reported them, and that report's generation
    private static IReadOnlyDictionary<uint, double> _registry = NoItems;
    private static uint? _registryGen;
    private static readonly HashSet<string> WarnedNames = new(StringComparer.OrdinalIgnoreCase);
    private static IDisposable? _leftSub, _tick;

    // ---- seams (tests) ----
    internal static Func<bool> IsJoinedClient = static () => Client.Available && Client.IsRemote;
    internal static Func<bool> IsHosting = static () => Client.Available && Client.IsHosting;
    internal static Func<IEnumerable<uint>> Roster = DefaultRoster;

    private static IEnumerable<uint> DefaultRoster()
    {
        var out_ = new List<uint>();
        try
        {
            if (Kiln_Players.Available) out_.AddRange(global::Kiln.Players.All.Select(p => p.Entity.Value));
        }
        catch (Exception)
        {
            // the roster is a convenience for Changed; a missing one only narrows it
        }
        try
        {
            if (Client.Available && Client.HasLocalPlayer) out_.Add(Client.LocalPlayer.Value);
        }
        catch (Exception)
        {
        }
        return out_;
    }

    private static class Kiln_Players
    {
        public static bool Available
        {
            get
            {
                try
                {
                    return global::Kiln.Players.Available;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }
    }

    // ---- reads ----

    public static View Current
    {
        get
        {
            lock (Gate) return _joined ? _remote : _computed;
        }
    }

    public static double Get(EntityId player, ActionKind kind)
    {
        var k = (int)kind;
        if (k is < 0 or >= Kinds || !player.IsPlayer) return 1.0;
        return Current.Rate(player.Value, k);
    }

    /// <summary>Staffs and wands can be scaled here: the native part and a kiln-combat.dll with set_rates_n.</summary>
    internal static bool CastSupported(SpeedNative.Status v) =>
        (v.Parts & SpeedNative.Cast) != 0 && SpeedNative.HasRatesN(SpeedNative.T);

    /// <summary>The effective default of a kind: what every player without values of their own runs at (every mod's
    /// default multiplied, clamped).</summary>
    public static double GetDefault(ActionKind kind)
    {
        var k = (int)kind;
        return k is < 0 or >= Kinds ? 1.0 : Current.Default(k);
    }

    /// <summary>The effective default of a weapon class (every mod's class default multiplied, clamped; 1.0 when none).</summary>
    public static double GetDefault(WeaponCategory category) =>
        category.Name.Length == 0 ? 1.0 : Current.ClassDefaults.TryGetValue(category.Name, out var d) ? d : 1.0;

    /// <summary>The effective class layer of a player (every mod's value multiplied, clamped).</summary>
    public static double Get(EntityId player, WeaponCategory category) =>
        !player.IsPlayer || category.Name.Length == 0 ? 1.0 : Current.ClassRate(player.Value, category.Name);

    /// <summary>The rate a classified action of this kind with an item of this class runs at: kind times class, clamped.</summary>
    public static double Get(EntityId player, ActionKind kind, WeaponCategory category) =>
        Clamp(Get(player, kind) * Get(player, category));

    /// <summary>The effective item factor (every mod's and the items registry's, multiplied, clamped; 1.0 when none).</summary>
    public static double GetItem(ItemId item) => item.IsNone ? 1.0 : Current.ItemRate(item.Value);

    /// <summary>The rate a classified action of this kind with this item runs at: kind times the item's class times the
    /// item factor, clamped.</summary>
    public static double GetForItem(EntityId player, ActionKind kind, ItemId item)
    {
        var k = (int)kind;
        if (k is < 0 or >= Kinds || !player.IsPlayer) return 1.0;
        var view = Current;
        var c = 1.0;
        if (!item.IsNone && ActionSpeedClasses.ClassOf(item.Value) is var id and > 0 && ActionSpeedClasses.ById(id) is { } info)
            c = view.ClassRate(player.Value, info.Name);
        return Clamp(view.Rate(player.Value, k) * c * (item.IsNone ? 1.0 : view.ItemRate(item.Value)));
    }

    public static bool Available
    {
        get
        {
            var s = SpeedNative.Read();
            const uint need = SpeedNative.Sequence | SpeedNative.Graph | SpeedNative.Wraps;
            return s is { } v && (v.Parts & need) == need;
        }
    }

    public static ActionSpeedStatus ReadStatus()
    {
        var s = SpeedNative.Read();
        if (s is not { } v)
            return new ActionSpeedStatus(false, false, false, false, false,
                SpeedNative.T == null && Services.Get<CombatNative.Table>(CombatNative.Name, CombatNative.Version) != null
                    ? "this kiln-combat.dll has no kiln.combat.speed (update Kiln)"
                    : "kiln.combat.speed is not loaded");
        var wraps = (v.Parts & SpeedNative.Wraps) != 0;
        var seq = wraps && (v.Parts & SpeedNative.Sequence) != 0;
        var graph = wraps && (v.Parts & SpeedNative.Graph) != 0;
        var bow = wraps && (v.Parts & SpeedNative.Bow) != 0;
        var cast = wraps && CastSupported(v);
        var client = global::Kiln.Mods.Side == ModSide.Client;
        var prediction = client && seq && (v.Parts & SpeedNative.Prediction) != 0 && (v.Parts & SpeedNative.Presentation) != 0;
        var sampling = seq && (v.Parts & SpeedNative.Sampling) != 0;
        var reasons = new List<string>();
        var detail = SpeedNative.Detail(v);
        if (detail.Length > 0) reasons.Add(detail);
        if (seq && (v.Parts & SpeedNative.Items) == 0)
            reasons.Add("no items are classified yet (kiln.items' catalog is read when a world loads; a joined client gets the " +
                        "server's list): until then every action keeps the game's timing");
        if (!client) reasons.Add("a dedicated server has no prediction: its rates go to joined clients, which apply them there");
        if (bow && !cast)
            reasons.Add(!SpeedNative.HasRatesN(SpeedNative.T)
                ? "this kiln-combat.dll has no staff and wand speeds (update Kiln)"
                : "staff and wand speeds are off on this game build (its reflection does not name WeaponType Staff and Wand)");
        var classes = seq && (v.Parts & SpeedNative.Classes) != 0;
        if (seq && !classes && (v.Parts & SpeedNative.Items) != 0 && !detail.Contains("weapon classes", StringComparison.Ordinal))
            reasons.Add(SpeedNative.HasClasses(SpeedNative.T)
                ? "the game's weapon classes are not known yet: class multipliers apply once they are"
                : "this kiln-combat.dll has no weapon classes (update Kiln)");
        if (!SpeedNative.HasItemRates(SpeedNative.T) && Current.HasItems)
            reasons.Add("this kiln-combat.dll has no item factors (update Kiln): ActionSpeed.SetItem changes nothing here");
        return new ActionSpeedStatus(seq, graph, bow, sampling, prediction, reasons.Count == 0 ? null : string.Join("; ", reasons))
        {
            WeaponCategories = classes,
            CastTiming = cast,
        };
    }

    // ---- writes (server or host, tick thread) ----

    public static void Write(string api, ActionKind kind, EntityId? player, double? multiplier, Assembly? calling = null)
    {
        if (!Caller(api, calling, out var mod)) return;
        Refuse(api);
        var k = (int)kind;
        if (k is < 0 or >= Kinds) throw new ArgumentOutOfRangeException(nameof(kind), kind, $"ActionSpeed.{api}: not an action kind");
        if (multiplier is { } m && (!double.IsFinite(m) || m < ActionSpeed.Min || m > ActionSpeed.Max))
            throw new ArgumentOutOfRangeException(nameof(multiplier), m,
                $"ActionSpeed.{api}: a multiplier is {ActionSpeed.Min} to {ActionSpeed.Max} (1.0 is the game's timing)");
        if (player is { } p && !p.IsPlayer)
            throw new ArgumentException($"ActionSpeed.{api}: {p} is not a player entity (1 to 1023); action speed is for players in this version", nameof(player));
        Services.RequireTickThread($"ActionSpeed.{api}");
        if (ModContext.LateCall($"ActionSpeed.{api}", mod)) return;
        lock (Gate)
        {
            if (mod is not null && !Watch(mod)) return;
            var key = (object?)mod ?? NoMod;
            if (!ByMod.TryGetValue(key, out var v))
            {
                if (multiplier is null) return;  // nothing of this mod to clear
                ByMod[key] = v = new Values();
            }
            if (player is { } pl)
            {
                if (!v.Players.TryGetValue(pl.Value, out var r))
                {
                    if (multiplier is null) return;
                    v.Players[pl.Value] = r = new double?[Kinds];
                }
                r[k] = multiplier;
                if (r.All(x => x is null)) v.Players.Remove(pl.Value);
            }
            else
            {
                v.Default[k] = multiplier;
            }
            if (v.Empty) ByMod.Remove(key);
        }
        Apply();
    }

    /// <summary>A class layer value of the calling mod (multiplier null: clear it).</summary>
    public static void WriteClass(string api, WeaponCategory category, EntityId? player, double? multiplier, Assembly? calling = null)
    {
        if (!Caller(api, calling, out var mod)) return;
        Refuse(api);
        var name = category.Name;
        if (name.Length == 0) throw new ArgumentException($"ActionSpeed.{api}: a weapon class needs the game's name of it", nameof(category));
        if (multiplier is { } m && (!double.IsFinite(m) || m < ActionSpeed.Min || m > ActionSpeed.Max))
            throw new ArgumentOutOfRangeException(nameof(multiplier), m,
                $"ActionSpeed.{api}: a multiplier is {ActionSpeed.Min} to {ActionSpeed.Max} (1.0 is the game's timing)");
        if (player is { } p && !p.IsPlayer)
            throw new ArgumentException($"ActionSpeed.{api}: {p} is not a player entity (1 to 1023); action speed is for players in this version", nameof(player));
        Services.RequireTickThread($"ActionSpeed.{api}");
        if (ModContext.LateCall($"ActionSpeed.{api}", mod)) return;
        lock (Gate)
        {
            if (mod is not null && !Watch(mod)) return;
            var key = (object?)mod ?? NoMod;
            if (!ByMod.TryGetValue(key, out var v))
            {
                if (multiplier is null) return;
                ByMod[key] = v = new Values();
            }
            if (player is { } pl)
            {
                if (!v.ClassPlayers.TryGetValue(pl.Value, out var own))
                {
                    if (multiplier is null) return;
                    v.ClassPlayers[pl.Value] = own = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                }
                if (multiplier is { } x) own[name] = x;
                else own.Remove(name);
                if (own.Count == 0) v.ClassPlayers.Remove(pl.Value);
            }
            else if (multiplier is { } x)
            {
                v.ClassDefault[name] = x;
            }
            else
            {
                v.ClassDefault.Remove(name);
            }
            if (v.Empty) ByMod.Remove(key);
        }
        Apply();
    }

    /// <summary>An item factor of the calling mod (multiplier null: clear it). Since 0.2.0-dev.32.37.</summary>
    public static void WriteItem(string api, ItemId item, double? multiplier, Assembly? calling = null)
    {
        if (!Caller(api, calling, out var mod)) return;
        Refuse(api);
        if (item.IsNone) throw new ArgumentException($"ActionSpeed.{api}: an item factor needs an item (not ItemId.None)", nameof(item));
        if (multiplier is { } m && (!double.IsFinite(m) || m < ActionSpeed.Min || m > ActionSpeed.Max))
            throw new ArgumentOutOfRangeException(nameof(multiplier), m,
                $"ActionSpeed.{api}: a multiplier is {ActionSpeed.Min} to {ActionSpeed.Max} (1.0 is the game's timing)");
        Services.RequireTickThread($"ActionSpeed.{api}");
        if (ModContext.LateCall($"ActionSpeed.{api}", mod)) return;
        lock (Gate)
        {
            if (mod is not null && !Watch(mod)) return;
            var key = (object?)mod ?? NoMod;
            if (!ByMod.TryGetValue(key, out var v))
            {
                if (multiplier is null) return;
                ByMod[key] = v = new Values();
            }
            if (multiplier is { } x) v.Items[item.Value] = x;
            else if (!v.Items.Remove(item.Value)) return;
            if (v.Empty) ByMod.Remove(key);
        }
        Apply();
    }

    public static void ClearPlayer(EntityId player, Assembly? calling = null)
    {
        if (!Caller("Clear", calling, out var mod)) return;
        Refuse("Clear");
        Services.RequireTickThread("ActionSpeed.Clear");
        if (ModContext.LateCall("ActionSpeed.Clear", mod)) return;
        lock (Gate)
        {
            var key = (object?)mod ?? NoMod;
            if (!ByMod.TryGetValue(key, out var v)) return;
            var any = v.Players.Remove(player.Value);
            any |= v.ClassPlayers.Remove(player.Value);
            if (!any) return;
            if (v.Empty) ByMod.Remove(key);
        }
        Apply();
    }

    // Whose value a write is: the mod on the thread, else the mod of the calling code. False for a late call (1.0).
    private static bool Caller(string api, Assembly? calling, out ModContext? mod) =>
        ModContext.TryCallerOrRetired($"ActionSpeed.{api}", calling, out mod);

    private static void Refuse(string api)
    {
        if (IsJoinedClient())
            throw new InvalidOperationException(
                $"ActionSpeed.{api}: a joined client cannot set action speeds; the host or the server sets them, and Kiln sends them to this client");
    }

    // ---- the product ----

    internal static View Compute()
    {
        lock (Gate) return ComputeLocked();
    }

    private static View ComputeLocked()
    {
        var defaults = new double[Kinds];
        for (var k = 0; k < Kinds; k++)
        {
            var p = 1.0;
            foreach (var v in ByMod.Values) p *= v.Default[k] ?? 1.0;
            defaults[k] = Clamp(p);
        }
        var players = new Dictionary<uint, double[]>();
        foreach (var e in ByMod.Values.SelectMany(v => v.Players.Keys).Distinct())
        {
            var r = new double[Kinds];
            for (var k = 0; k < Kinds; k++)
            {
                var p = 1.0;
                foreach (var v in ByMod.Values)
                    p *= v.Players.TryGetValue(e, out var own) && own[k] is { } x ? x : v.Default[k] ?? 1.0;
                r[k] = Clamp(p);
            }
            players[e] = r;
        }
        // the class layers: per class name, every mod's value multiplied (a player's own value overrides that mod's
        // default for that player and class)
        var classDefaults = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ByMod.Values.SelectMany(v => v.ClassDefault.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var p = 1.0;
            foreach (var v in ByMod.Values) p *= v.ClassDefault.TryGetValue(name, out var x) ? x : 1.0;
            classDefaults[name] = Clamp(p);
        }
        var classPlayers = new Dictionary<uint, IReadOnlyDictionary<string, double>>();
        foreach (var e in ByMod.Values.SelectMany(v => v.ClassPlayers.Keys).Distinct())
        {
            var own = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in ByMod.Values.Where(v => v.ClassPlayers.ContainsKey(e)).SelectMany(v => v.ClassPlayers[e].Keys)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var p = 1.0;
                foreach (var v in ByMod.Values)
                    p *= v.ClassPlayers.TryGetValue(e, out var mine) && mine.TryGetValue(name, out var x) ? x
                        : v.ClassDefault.TryGetValue(name, out var d) ? d : 1.0;
                own[name] = Clamp(p);
            }
            classPlayers[e] = own;
        }
        // the item factors: per item, every mod's value multiplied (the native table's mods' layer), then times the items
        // registry's factor for the effective view (reads, the relay)
        var modItems = new Dictionary<uint, double>();
        foreach (var item in ByMod.Values.SelectMany(v => v.Items.Keys).Distinct())
        {
            var p = 1.0;
            foreach (var v in ByMod.Values) p *= v.Items.TryGetValue(item, out var x) ? x : 1.0;
            if (Clamp(p) is var c && c != 1.0) modItems[item] = c;
        }
        RefreshRegistryLocked();
        var items = new Dictionary<uint, double>();
        foreach (var item in modItems.Keys.Union(_registry.Keys))
        {
            var e = Clamp((modItems.TryGetValue(item, out var m) ? m : 1.0) * (_registry.TryGetValue(item, out var r) ? r : 1.0));
            if (e != 1.0) items[item] = e;
        }
        return new View(defaults, players)
        {
            ClassDefaults = classDefaults, ClassPlayers = classPlayers, ItemRates = items, NativeItemRates = modItems,
        };
    }

    /// <summary>The items registry's factors from kiln.combat.speed, read again when its generation moved (under Gate).</summary>
    private static bool RefreshRegistryLocked()
    {
        var t = SpeedNative.T;
        if (!SpeedNative.HasItemRates(t) || t->RegistryItemRates == null) return false;
        uint count = 0, gen = 0;
        if (t->RegistryItemRates(null, 0, &count, &gen) != SpeedNative.Ok || gen == _registryGen) return false;
        var buf = new SpeedNative.ItemRate[Math.Min(count, (uint)SpeedNative.MaxItemRates)];
        var map = new Dictionary<uint, double>();
        fixed (SpeedNative.ItemRate* p = buf)
            if (buf.Length == 0 || t->RegistryItemRates(p, (uint)buf.Length, &count, &gen) == SpeedNative.Ok)
                for (var i = 0; i < Math.Min(count, (uint)buf.Length); i++)
                    if (p[i].Item != 0 && float.IsFinite(p[i].Rate) && p[i].Rate != 1f) map[p[i].Item] = Clamp(p[i].Rate);
        _registry = map;
        _registryGen = gen;
        return true;
    }

    /// <summary>A server or host, each service tick (the relay's): the items registry's factors changed (a registry layer
    /// came or went), so the effective view and the joined clients' copy follow.</summary>
    internal static void CheckRegistry()
    {
        var t = SpeedNative.T;
        if (!SpeedNative.HasItemRates(t) || t->RegistryItemRates == null) return;
        uint count = 0, gen = 0;
        if (t->RegistryItemRates(null, 0, &count, &gen) != SpeedNative.Ok) return;
        lock (Gate)
            if (gen == _registryGen) return;
        Apply();
    }

    internal static double Clamp(double v) => Math.Clamp(v, ActionSpeed.Min, ActionSpeed.Max);

    /// <summary>Recomputes, pushes the view that applies here to the native table, sends a server's or host's to its
    /// clients, and raises Changed for what changed.</summary>
    internal static void Apply()
    {
        View next;
        lock (Gate)
        {
            _computed = ComputeLocked();
            _joined = IsJoinedClient();
            next = _joined ? _remote : _computed;
        }
        Publish(next);
        if (!_joined) ActionSpeedRelay.Broadcast(next);
        EnsureWatchers();
    }

    /// <summary>A client: the server's view of the first three kinds arrived (Rates; or went: <see cref="View.Empty"/>).
    /// It applies once the client is in game: a joining client gets it on its loading screen, so the side is watched from
    /// here on (CheckSide). Staffs, wands and the class layers stay as they were.</summary>
    internal static void SetRemote(View view) => SetRemoteKinds(view, 0, SpeedNative.Kinds);

    /// <summary>A client: the server's rates of kinds [first, first + count) arrived (KindRates, since
    /// 0.2.0-dev.32.37: staffs and wands); the other kinds and the class layers stay as they were.</summary>
    internal static void SetRemoteKinds(View view, int first, int count) => SetRemoteWith(r => r.WithKinds(view, first, count));

    /// <summary>A client: the server's class layers arrived (its kinds stay as they were).</summary>
    internal static void SetRemoteClasses(View view) =>
        SetRemoteWith(r => r with { ClassDefaults = view.ClassDefaults, ClassPlayers = view.ClassPlayers });

    /// <summary>A client: the server's effective item factors arrived (since 0.2.0-dev.32.37; the rest stays).</summary>
    internal static void SetRemoteItems(View view) =>
        SetRemoteWith(r => r with { ItemRates = view.ItemRates, NativeItemRates = view.ItemRates });

    /// <summary>A client left its server: the server's view goes, kinds, classes and items.</summary>
    internal static void ClearRemote()
    {
        ActionSpeedRelay.ForgetRemote();
        SetRemoteWith(_ => View.Empty);
    }

    private static void SetRemoteWith(Func<View, View> change)
    {
        View next;
        lock (Gate)
        {
            _remote = change(_remote);
            _joined = IsJoinedClient();
            next = _joined ? _remote : _computed;
        }
        Publish(next);
        EnsureWatchers();
    }

    private static void Publish(View next)
    {
        View before;
        lock (Gate)
        {
            before = _applied;
            _applied = next;
        }
        PushNative(next);
        RaiseChanged(before, next);
    }

    private static void PushNative(View v)
    {
        var t = SpeedNative.T;
        if (t == null || t->SetRates == null) return;
        int rc;
        var players = v.Players.OrderBy(kv => kv.Key).Take(64).ToArray();
        if (SpeedNative.HasRatesN(t) && t->SetRatesN != null)
        {
            // every kind, staffs and wands included (since 0.2.0-dev.32.37)
            var defaults = stackalloc float[Kinds];
            for (var k = 0; k < Kinds; k++) defaults[k] = (float)v.Default(k);
            var entities = new uint[players.Length];
            var rates = new float[players.Length * Kinds];
            for (var i = 0; i < players.Length; i++)
            {
                entities[i] = players[i].Key;
                for (var k = 0; k < Kinds; k++) rates[i * Kinds + k] = (float)v.Rate(players[i].Key, k);
            }
            fixed (uint* e = entities)
            fixed (float* r = rates)
                rc = t->SetRatesN(Kinds, defaults, e, r, (uint)players.Length);
        }
        else
        {
            // an older kiln-combat.dll: the first three kinds (staffs and wands keep the game's timing; Status says why)
            var defaults = stackalloc float[SpeedNative.Kinds];
            for (var k = 0; k < SpeedNative.Kinds; k++) defaults[k] = (float)v.Default(k);
            var list = players.Select(kv =>
            {
                var r = new SpeedNative.Rate { Entity = kv.Key };
                for (var k = 0; k < SpeedNative.Kinds; k++) r.Rates[k] = (float)v.Rate(kv.Key, k);
                return r;
            }).ToArray();
            fixed (SpeedNative.Rate* p = list) rc = t->SetRates(defaults, p, (uint)list.Length);
        }
        if (rc != SpeedNative.Ok && !_warnedNative)
        {
            _warnedNative = true;
            SpeedLog.Warn(rc == SpeedNative.ErrUnavailable
                ? $"the rates are kept but nothing is scaled in this game: {ReadStatus().Reason}"
                : $"kiln.combat.speed refused the rates (error {rc})");
        }
        PushClasses(t, v);
        PushItems(t, v);
    }

    /// <summary>The item layer to the native table (since 0.2.0-dev.32.37): the mods' factors on a server or host, the
    /// server's effective ones on a joined client. Nothing while no item factor was ever pushed.</summary>
    private static void PushItems(SpeedNative.Table* t, View v)
    {
        var rows = v.NativeItemRates;
        lock (Gate)
            if (rows.Count == 0 && _pushedItems == 0) return;
        if (!SpeedNative.HasItemRates(t) || t->SetItemRates == null)
        {
            lock (Gate)
                if (rows.Count > 0 && !_warnedItems)
                {
                    _warnedItems = true;
                    SpeedLog.Warn("this kiln-combat.dll has no item factors (update Kiln): ActionSpeed.SetItem changes nothing here");
                }
            return;
        }
        var arr = rows.Where(kv => kv.Key != 0).OrderBy(kv => kv.Key).Take(SpeedNative.MaxItemRates)
            .Select(kv => new SpeedNative.ItemRate { Item = kv.Key, Rate = (float)kv.Value }).ToArray();
        if (rows.Count > SpeedNative.MaxItemRates)
            lock (Gate)
                if (!_warnedItemLimit)
                {
                    _warnedItemLimit = true;
                    SpeedLog.Warn($"{rows.Count} items have a factor: the first {SpeedNative.MaxItemRates} by id apply");
                }
        int rc;
        fixed (SpeedNative.ItemRate* p = arr) rc = t->SetItemRates(p, (uint)arr.Length);
        lock (Gate) _pushedItems = arr.Length;
        if (rc != SpeedNative.Ok && rc != SpeedNative.ErrUnavailable) SpeedLog.Warn($"kiln.combat.speed refused the item factors (error {rc})");
    }

    /// <summary>The class layers to the native table, by the ids of the game's classes known here. A name the game does not
    /// have is left out (logged once); before the classes are known nothing is pushed (CheckSide pushes once they are).</summary>
    private static void PushClasses(SpeedNative.Table* t, View v)
    {
        if (!SpeedNative.HasClasses(t) || t->SetClassRates == null) return;
        var known = ActionSpeedClasses.All;
        lock (Gate) _pushedClasses = known.Count;
        byte IdOf(string name)
        {
            foreach (var c in known)
                if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c.Id;
            if (known.Count > 0)
                lock (Gate)
                    if (WarnedNames.Add(name))
                        SpeedLog.Warn($"weapon class \"{name}\" is not one of this game's ({string.Join(", ", known.Select(c => c.Name))}): its multiplier changes nothing");
            return 0;
        }
        var rows = new List<SpeedNative.ClassRate>();
        foreach (var (name, rate) in v.ClassDefaults)
            if (IdOf(name) is var id and > 0) rows.Add(new SpeedNative.ClassRate { Entity = 0, WeaponClass = id, Rate = (float)rate });
        foreach (var (e, own) in v.ClassPlayers.OrderBy(kv => kv.Key).Take(64))
            foreach (var (name, rate) in own)
                if (IdOf(name) is var id and > 0) rows.Add(new SpeedNative.ClassRate { Entity = e, WeaponClass = id, Rate = (float)rate });
        if (rows.Count > SpeedNative.MaxClassRates) rows.RemoveRange(SpeedNative.MaxClassRates, rows.Count - SpeedNative.MaxClassRates);
        var arr = rows.ToArray();
        int rc;
        fixed (SpeedNative.ClassRate* p = arr) rc = t->SetClassRates(p, (uint)arr.Length);
        if (rc != SpeedNative.Ok && rc != SpeedNative.ErrUnavailable) SpeedLog.Warn($"kiln.combat.speed refused the class rates (error {rc})");
    }

    private static void RaiseChanged(View before, View after)
    {
        List<(Action<ActionSpeedChanged> Fn, ModContext? Mod)> handlers;
        lock (Gate) handlers = _handlers;
        if (handlers.Count == 0) return;
        var players = new HashSet<uint>(before.Players.Keys);
        players.UnionWith(after.Players.Keys);
        foreach (var e in Roster()) if (e is >= 1 and <= 1023) players.Add(e);
        foreach (var e in players.Order())
            for (var k = 0; k < Kinds; k++)
            {
                var now = after.Rate(e, k);
                if (now == before.Rate(e, k)) continue;
                var ev = new ActionSpeedChanged(new EntityId(e), (ActionKind)k, now);
                foreach (var (fn, mod) in handlers)
                {
                    if (ModContext.Skips("ActionSpeed.Changed", mod)) continue;  // a gone mod runs none of its code
                    using var admission = ModAttribution.Admit(mod);
                    if (admission.Refused) continue;
                    var outer = ModAttribution.Capture();
                    outer.SwitchTo(mod);
                    try
                    {
                        fn(ev);
                    }
                    catch (Exception ex)
                    {
                        SpeedLog.Warn($"a Changed handler{(mod is null ? "" : $" of {mod.Info.Id}")} threw: {ex.Message}");
                    }
                    finally
                    {
                        outer.Restore();
                    }
                }
            }
    }

    // ---- handlers, unload, departures ----

    public static void AddHandler(Action<ActionSpeedChanged>? fn, Assembly? calling = null)
    {
        if (fn is null) return;
        if (!ModContext.TryCaller("ActionSpeed.Changed", calling, out var mod, fn)) return;
        lock (Gate)
        {
            if (mod is not null && !Watch(mod)) return;
            _handlers = [.. _handlers, (fn, mod)];
        }
        ActionSpeedRelay.Start();
    }

    public static void RemoveHandler(Action<ActionSpeedChanged>? fn)
    {
        if (fn is null) return;
        lock (Gate)
        {
            var i = _handlers.FindLastIndex(h => h.Fn == fn);
            if (i >= 0) _handlers = [.. _handlers.Take(i), .. _handlers.Skip(i + 1)];
        }
    }

    // under Gate. False for a mod that has unloaded: nothing is kept for it (its cleanup would never run)
    private static bool Watch(ModContext mod)
    {
        if (Watched.Contains(mod)) return !mod.Gone;
        if (!mod.TryOnRetiring(() => Retire(mod))) return false;
        Watched.Add(mod);
        return true;
    }

    /// <summary>A mod unloads: its values and handlers go.</summary>
    internal static void Retire(ModContext mod)
    {
        bool had;
        lock (Gate)
        {
            Watched.Remove(mod);
            _handlers = _handlers.Where(h => !ReferenceEquals(h.Mod, mod)).ToList();
            had = ByMod.Remove(mod);
        }
        if (had) Apply();
    }

    /// <summary>A player left: every mod's values for that entity go (a later player may get the same id).</summary>
    internal static void Departed(uint entity)
    {
        var any = false;
        lock (Gate)
            foreach (var key in ByMod.Keys.ToList())
            {
                var v = ByMod[key];
                any |= v.Players.Remove(entity);
                any |= v.ClassPlayers.Remove(entity);
                if (v.Empty) ByMod.Remove(key);
            }
        if (any) Apply();
    }

    private static void EnsureWatchers()
    {
        lock (Gate)
        {
            // Kiln's own, for every mod's values: not the first setting mod's, whose unload would take them away
            using var noModFlow = ModAttribution.WithoutModFlow();
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                _leftSub ??= Events.On<PlayerLeftEvent>(static e => Departed(e.Player.Entity.Value));
                // a client that joins, leaves or hosts: the view that applies here changes with it
                _tick ??= ServiceTick.Add("kiln action speed", static (in TickInfo _) => CheckSide());
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    /// <summary>Kiln's service tick: a client that joined, left or hosts gets the view that applies to it now.</summary>
    internal static void CheckSide()
    {
        bool joined;
        try
        {
            joined = IsJoinedClient();
        }
        catch (Exception)
        {
            return;
        }
        View next;
        lock (Gate)
        {
            if (joined == _joined)
            {
                // the game's classes became known (the item catalog was read, or the server's list arrived): the class
                // layers can go to the native table now
                if (!_applied.HasClasses || _pushedClasses == ActionSpeedClasses.All.Count) return;
                next = _applied;
            }
            else
            {
                _joined = joined;
                if (!joined) _remote = View.Empty;
                next = joined ? _remote : _computed;
            }
        }
        Publish(next);
    }

    /// <summary>Tests: forget everything (values, handlers, views).</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            ByMod.Clear();
            Watched.Clear();
            _handlers = [];
            _computed = _remote = _applied = View.Empty;
            _joined = _warnedNative = false;
            _pushedClasses = -1;
            _pushedItems = 0;
            _warnedItems = _warnedItemLimit = false;
            _registry = NoItems;
            _registryGen = null;
            WarnedNames.Clear();
            _leftSub?.Dispose();
            _tick?.Dispose();
            _leftSub = _tick = null;
        }
    }
}

internal static class SpeedLog
{
    public static void Info(string text) => Backend.Current.Log(0, LogLevel.Info, "action speed: " + text);
    public static void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "action speed: " + text);
    public static void Debug(string text) => Backend.Current.Log(0, LogLevel.Debug, "action speed: " + text);
}
