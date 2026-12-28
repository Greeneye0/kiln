// SPDX-License-Identifier: MIT
// Kiln.ComboHandover's state (since 0.2.0-dev.33.42): per-mod factors on combo follow-up hand-over time, their product
// (no balance floor or cap), push to kiln.combat.speed's combo hand-over table, and sync over kiln:speed (ActionSpeedRelay).
using System.Reflection;

namespace Kiln;

internal static unsafe class ComboHandoverState
{
    public const int Triggers = 4;  // 0=Primary, 1=Heavy, 2=Special, 3=Other
    internal const double WarnAbove = 10.0;

    internal sealed record View(double[] Defaults, IReadOnlyDictionary<uint, double[]> Players)
    {
        public static readonly View Empty = new([1, 1, 1, 1], new Dictionary<uint, double[]>());

        public IReadOnlyDictionary<string, double[]> ClassDefaults { get; init; } = NoClasses;
        public IReadOnlyDictionary<uint, IReadOnlyDictionary<string, double[]>> ClassPlayers { get; init; } =
            new Dictionary<uint, IReadOnlyDictionary<string, double[]>>();
        public IReadOnlyDictionary<uint, double[]> ItemFactors { get; init; } = NoItems;

        public double Default(int trig) => (uint)trig < Triggers ? Defaults[trig] : 1.0;
        public double PlayerFactor(uint player, int trig) =>
            (uint)trig < Triggers ? (Players.TryGetValue(player, out var r) ? r[trig] : Defaults[trig]) : 1.0;

        public double ClassDefault(string name, int trig) =>
            (uint)trig < Triggers && ClassDefaults.TryGetValue(name, out var r) ? r[trig] : 1.0;

        public double ClassFactor(uint player, string name, int trig) =>
            (uint)trig >= Triggers ? 1.0
            : ClassPlayers.TryGetValue(player, out var own) && own.TryGetValue(name, out var r) ? r[trig]
            : ClassDefault(name, trig);

        public double ItemFactor(uint item, int trig) =>
            (uint)trig < Triggers && ItemFactors.TryGetValue(item, out var r) ? r[trig] : 1.0;

        public bool IsIdentity =>
            Defaults.All(d => d == 1.0) &&
            Players.Values.All(r => r.All(x => x == 1.0)) &&
            ClassDefaults.Values.All(r => r.All(x => x == 1.0)) &&
            ClassPlayers.Values.All(c => c.Values.All(r => r.All(x => x == 1.0))) &&
            ItemFactors.Values.All(r => r.All(x => x == 1.0));
    }

    internal static readonly IReadOnlyDictionary<string, double[]> NoClasses =
        new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
    internal static readonly IReadOnlyDictionary<uint, double[]> NoItems = new Dictionary<uint, double[]>();

    private sealed class Values
    {
        public readonly double?[] Default = new double?[Triggers];
        public readonly Dictionary<uint, double?[]> Players = new();
        public readonly Dictionary<string, double?[]> ClassDefault = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<uint, Dictionary<string, double?[]>> ClassPlayers = new();
        public readonly Dictionary<uint, double?[]> Items = new();

        public bool Empty =>
            Default.All(d => d is null) && Players.Count == 0 && ClassDefault.Count == 0 &&
            ClassPlayers.Count == 0 && Items.Count == 0;
    }

    private static readonly object Gate = new();
    private static readonly object NoMod = new();
    private static readonly Dictionary<object, Values> ByMod = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<string> WarnedNames = new(StringComparer.OrdinalIgnoreCase);
    private static List<(Action<ComboHandoverChanged> Fn, ModContext? Mod)> _handlers = [];
    private static View _computed = View.Empty, _remote = View.Empty, _applied = View.Empty;
    private static bool _joined, _warnedNative, _warnedHigh, _warnedRuleLimit;
    private static int _pushedClasses = -1;
    private static IDisposable? _leftSub, _tick;

    // ---- seams (tests) ----
    internal static Func<bool> IsJoinedClient = static () => ActionSpeedState.IsJoinedClient();
    internal static Func<IEnumerable<uint>> Roster = static () => ActionSpeedState.Roster();

    // ---- validation helpers ----

    internal static int TriggerIndex(ComboHandoverTrigger trigger, string paramName) => trigger switch
    {
        ComboHandoverTrigger.Primary => 0,
        ComboHandoverTrigger.Heavy => 1,
        ComboHandoverTrigger.Special => 2,
        ComboHandoverTrigger.Other => 3,
        _ => throw new ArgumentOutOfRangeException(paramName, trigger,
            "A read expects a single ComboHandoverTrigger flag (Primary, Heavy, Special or Other)."),
    };

    internal static ComboHandoverTrigger TriggerFromIndex(int idx) => (ComboHandoverTrigger)(1 << idx);

    private static void ValidateMask(string api, ComboHandoverTrigger triggers)
    {
        if (triggers == ComboHandoverTrigger.None || (triggers & ~ComboHandoverTrigger.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(triggers), triggers,
                $"ComboHandover.{api}: triggers must be a non-empty subset of ComboHandoverTrigger.All");
    }

    private static void ValidateFactor(string api, double factor)
    {
        if (!double.IsFinite(factor) || factor < 0.0)
            throw new ArgumentOutOfRangeException(nameof(factor), factor,
                $"ComboHandover.{api}: factor must be finite and >= 0.0 (1.0 is the game's timing; 0.0 hands over immediately)");
        if (factor > WarnAbove) WarnHighOnce(factor);
    }

    private static void WarnHighOnce(double factor)
    {
        lock (Gate)
        {
            if (_warnedHigh) return;
            _warnedHigh = true;
        }
        SpeedLog.Warn($"combo hand-over factor {factor:0.###} is above {WarnAbove:0.#} (beyond what was tried; applied without clamping)");
    }

    private static double Multiply(double a, double b)
    {
        var p = a * b;
        if (p == 0.0) return 0.0;
        if (!double.IsFinite(p)) return double.MaxValue;
        if (p > WarnAbove) WarnHighOnce(p);
        return p;
    }

    private static float ToNativeFactor(double v)
    {
        if (v <= 0.0) return 0f;
        if (!double.IsFinite(v) || v >= float.MaxValue) return float.MaxValue;
        return (float)v;
    }

    // ---- reads ----

    public static View Current
    {
        get
        {
            lock (Gate) return _joined ? _remote : _computed;
        }
    }

    public static bool Available
    {
        get
        {
            var s = ComboHandoverNative.Read();
            const uint need = SpeedNative.ComboHandover | SpeedNative.Wraps;
            return s is { } v && (v.Parts & need) == need;
        }
    }

    public static ComboHandoverStatus ReadStatus()
    {
        var s = ComboHandoverNative.Read();
        if (s is not { } v)
            return new ComboHandoverStatus(false, false, false,
                SpeedNative.T != null
                    ? "this kiln-combat.dll has no combo hand-over support (update Kiln)"
                    : "kiln.combat.speed is not loaded");
        var wraps = (v.Parts & SpeedNative.Wraps) != 0;
        var site = wraps && (v.Parts & SpeedNative.ComboHandover) != 0;
        var client = Mods.Side == ModSide.Client;
        var prediction = client && site && (v.Parts & SpeedNative.Prediction) != 0;
        var classes = site && (v.Parts & SpeedNative.Classes) != 0;
        var reasons = new List<string>();
        var detail = ComboHandoverNative.Detail(v);
        if (detail.Length > 0) reasons.Add(detail);
        if (!client) reasons.Add("a dedicated server has no prediction: its factors go to joined clients, which apply them there");
        if (site && !classes && (v.Parts & SpeedNative.Items) != 0 && !detail.Contains("weapon classes", StringComparison.Ordinal))
            reasons.Add("the game's weapon classes are not known yet: category factors apply once they are");
        return new ComboHandoverStatus(site, prediction, classes, reasons.Count == 0 ? null : string.Join("; ", reasons));
    }

    public static double GetDefault(ComboHandoverTrigger trigger)
    {
        var k = TriggerIndex(trigger, nameof(trigger));
        return Current.Default(k);
    }

    public static double Get(EntityId player, ComboHandoverTrigger trigger)
    {
        var k = TriggerIndex(trigger, nameof(trigger));
        return player.IsPlayer ? Current.PlayerFactor(player.Value, k) : 1.0;
    }

    public static double GetCategoryDefault(WeaponCategory category, ComboHandoverTrigger trigger)
    {
        var k = TriggerIndex(trigger, nameof(trigger));
        return category.Name.Length == 0 ? 1.0 : Current.ClassDefault(category.Name, k);
    }

    public static double GetCategory(EntityId player, WeaponCategory category, ComboHandoverTrigger trigger)
    {
        var k = TriggerIndex(trigger, nameof(trigger));
        return !player.IsPlayer || category.Name.Length == 0 ? 1.0 : Current.ClassFactor(player.Value, category.Name, k);
    }

    public static double GetItem(ItemId item, ComboHandoverTrigger trigger)
    {
        var k = TriggerIndex(trigger, nameof(trigger));
        return item.IsNone ? 1.0 : Current.ItemFactor(item.Value, k);
    }

    public static double GetEffective(EntityId player, WeaponCategory category, ComboHandoverTrigger trigger)
    {
        var k = TriggerIndex(trigger, nameof(trigger));
        if (!player.IsPlayer) return 1.0;
        var view = Current;
        var fp = view.PlayerFactor(player.Value, k);
        var fc = category.Name.Length == 0 ? 1.0 : view.ClassFactor(player.Value, category.Name, k);
        return Multiply(fp, fc);
    }

    public static double GetEffectiveForItem(EntityId player, ItemId item, ComboHandoverTrigger trigger)
    {
        var k = TriggerIndex(trigger, nameof(trigger));
        if (!player.IsPlayer) return 1.0;
        var view = Current;
        var fp = view.PlayerFactor(player.Value, k);
        var fc = 1.0;
        if (!item.IsNone && ActionSpeedClasses.ClassOf(item.Value) is var id and > 0 && ActionSpeedClasses.ById(id) is { } info)
            fc = view.ClassFactor(player.Value, info.Name, k);
        var fi = item.IsNone ? 1.0 : view.ItemFactor(item.Value, k);
        return Multiply(Multiply(fp, fc), fi);
    }

    // ---- writes (server or host, tick thread) ----

    public static void Write(string api, EntityId? player, double? factor, ComboHandoverTrigger triggers, Assembly? calling = null)
    {
        var mod = Caller(api, calling);
        if (LateCall(api, mod)) return;
        Refuse(api);
        ValidateMask(api, triggers);
        if (factor is { } f) ValidateFactor(api, f);
        if (player is { } p && !p.IsPlayer)
            throw new ArgumentException($"ComboHandover.{api}: {p} is not a player entity (1 to 1023)", nameof(player));
        Services.RequireTickThread($"ComboHandover.{api}");
        lock (Gate)
        {
            if (mod is not null && !Watch(mod)) return;
            var key = (object?)mod ?? NoMod;
            if (!ByMod.TryGetValue(key, out var v))
            {
                if (factor is null) return;
                ByMod[key] = v = new Values();
            }
            if (player is { } pl)
            {
                if (!v.Players.TryGetValue(pl.Value, out var row))
                {
                    if (factor is null) return;
                    v.Players[pl.Value] = row = new double?[Triggers];
                }
                ApplyRow(row, triggers, factor);
                if (row.All(x => x is null)) v.Players.Remove(pl.Value);
            }
            else
            {
                ApplyRow(v.Default, triggers, factor);
            }
            if (v.Empty) ByMod.Remove(key);
        }
        Apply();
    }

    public static void WriteClass(string api, WeaponCategory category, EntityId? player, double? factor, ComboHandoverTrigger triggers, Assembly? calling = null)
    {
        var mod = Caller(api, calling);
        if (LateCall(api, mod)) return;
        Refuse(api);
        ValidateMask(api, triggers);
        var name = category.Name;
        if (name.Length == 0) throw new ArgumentException($"ComboHandover.{api}: a weapon category needs the game's name of it", nameof(category));
        if (factor is { } f) ValidateFactor(api, f);
        if (player is { } p && !p.IsPlayer)
            throw new ArgumentException($"ComboHandover.{api}: {p} is not a player entity (1 to 1023)", nameof(player));
        Services.RequireTickThread($"ComboHandover.{api}");
        lock (Gate)
        {
            if (mod is not null && !Watch(mod)) return;
            var key = (object?)mod ?? NoMod;
            if (!ByMod.TryGetValue(key, out var v))
            {
                if (factor is null) return;
                ByMod[key] = v = new Values();
            }
            if (player is { } pl)
            {
                if (!v.ClassPlayers.TryGetValue(pl.Value, out var own))
                {
                    if (factor is null) return;
                    v.ClassPlayers[pl.Value] = own = new Dictionary<string, double?[]>(StringComparer.OrdinalIgnoreCase);
                }
                if (!own.TryGetValue(name, out var row))
                {
                    if (factor is null) return;
                    own[name] = row = new double?[Triggers];
                }
                ApplyRow(row, triggers, factor);
                if (row.All(x => x is null)) own.Remove(name);
                if (own.Count == 0) v.ClassPlayers.Remove(pl.Value);
            }
            else
            {
                if (!v.ClassDefault.TryGetValue(name, out var row))
                {
                    if (factor is null) return;
                    v.ClassDefault[name] = row = new double?[Triggers];
                }
                ApplyRow(row, triggers, factor);
                if (row.All(x => x is null)) v.ClassDefault.Remove(name);
            }
            if (v.Empty) ByMod.Remove(key);
        }
        Apply();
    }

    public static void WriteItem(string api, ItemId item, double? factor, ComboHandoverTrigger triggers, Assembly? calling = null)
    {
        var mod = Caller(api, calling);
        if (LateCall(api, mod)) return;
        Refuse(api);
        ValidateMask(api, triggers);
        if (item.IsNone) throw new ArgumentException($"ComboHandover.{api}: an item factor needs an item (not ItemId.None)", nameof(item));
        if (factor is { } f) ValidateFactor(api, f);
        Services.RequireTickThread($"ComboHandover.{api}");
        lock (Gate)
        {
            if (mod is not null && !Watch(mod)) return;
            var key = (object?)mod ?? NoMod;
            if (!ByMod.TryGetValue(key, out var v))
            {
                if (factor is null) return;
                ByMod[key] = v = new Values();
            }
            if (!v.Items.TryGetValue(item.Value, out var row))
            {
                if (factor is null) return;
                v.Items[item.Value] = row = new double?[Triggers];
            }
            ApplyRow(row, triggers, factor);
            if (row.All(x => x is null)) v.Items.Remove(item.Value);
            if (v.Empty) ByMod.Remove(key);
        }
        Apply();
    }

    public static void ClearPlayer(EntityId player, ComboHandoverTrigger triggers, Assembly? calling = null)
    {
        var mod = Caller("Clear", calling);
        if (LateCall("Clear", mod)) return;
        Refuse("Clear");
        ValidateMask("Clear", triggers);
        Services.RequireTickThread("ComboHandover.Clear");
        var changed = false;
        lock (Gate)
        {
            var key = (object?)mod ?? NoMod;
            if (!ByMod.TryGetValue(key, out var v)) return;
            if (v.Players.TryGetValue(player.Value, out var row))
            {
                changed |= ApplyRow(row, triggers, null);
                if (row.All(x => x is null)) v.Players.Remove(player.Value);
            }
            if (v.ClassPlayers.TryGetValue(player.Value, out var own))
            {
                foreach (var name in own.Keys.ToList())
                {
                    changed |= ApplyRow(own[name], triggers, null);
                    if (own[name].All(x => x is null)) own.Remove(name);
                }
                if (own.Count == 0) v.ClassPlayers.Remove(player.Value);
            }
            if (v.Empty) ByMod.Remove(key);
        }
        if (changed) Apply();
    }

    private static bool ApplyRow(double?[] row, ComboHandoverTrigger triggers, double? value)
    {
        var changed = false;
        for (var k = 0; k < Triggers; k++)
        {
            if (((int)triggers & (1 << k)) == 0) continue;
            if (row[k] != value) changed = true;
            row[k] = value;
        }
        return changed;
    }

    /// <summary>The mod whose callback runs here, else the calling code's mod (null: neither names one).</summary>
    private static ModContext? Caller(string api, Assembly? calling, Delegate? handler = null) =>
        ModContext.CurrentMod ?? (handler is null ? null : ModContext.OwnerOf(handler)) ?? ModAttribution.Calling($"ComboHandover.{api}", calling);

    /// <summary>A mod that has already unloaded: its call does nothing, for nothing would take the value back.</summary>
    private static bool LateCall(string api, ModContext? mod)
    {
        if (mod is null || (mod.Alive && !mod.BootEnded)) return false;
        SpeedLog.Warn($"ComboHandover.{api}: {mod.Info.Id} has unloaded: the call did nothing");
        return true;
    }

    private static void Refuse(string api)
    {
        if (IsJoinedClient())
            throw new InvalidOperationException(
                $"ComboHandover.{api}: a joined client cannot set combo hand-over factors; the host or the server sets them, and Kiln sends them to this client");
    }

    // ---- compute, publish & push ----

    internal static View Compute()
    {
        lock (Gate) return ComputeLocked();
    }

    private static View ComputeLocked()
    {
        if (ByMod.Count == 0) return View.Empty;
        var defaults = new double[Triggers];
        for (var k = 0; k < Triggers; k++)
        {
            var p = 1.0;
            foreach (var v in ByMod.Values) p = Multiply(p, v.Default[k] ?? 1.0);
            defaults[k] = p;
        }
        var players = new Dictionary<uint, double[]>();
        foreach (var e in ByMod.Values.SelectMany(v => v.Players.Keys).Distinct())
        {
            var r = new double[Triggers];
            var differs = false;
            for (var k = 0; k < Triggers; k++)
            {
                var p = 1.0;
                foreach (var v in ByMod.Values)
                    p = Multiply(p, v.Players.TryGetValue(e, out var own) && own[k] is { } x ? x : v.Default[k] ?? 1.0);
                r[k] = p;
                differs |= r[k] != defaults[k];
            }
            if (differs) players[e] = r;
        }
        var classDefaults = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ByMod.Values.SelectMany(v => v.ClassDefault.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var r = new double[Triggers];
            var any = false;
            for (var k = 0; k < Triggers; k++)
            {
                var p = 1.0;
                foreach (var v in ByMod.Values)
                    p = Multiply(p, v.ClassDefault.TryGetValue(name, out var own) && own[k] is { } x ? x : 1.0);
                r[k] = p;
                any |= p != 1.0;
            }
            if (any) classDefaults[name] = r;
        }
        var classPlayers = new Dictionary<uint, IReadOnlyDictionary<string, double[]>>();
        foreach (var e in ByMod.Values.SelectMany(v => v.ClassPlayers.Keys).Distinct())
        {
            var own = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in ByMod.Values.Where(v => v.ClassPlayers.ContainsKey(e)).SelectMany(v => v.ClassPlayers[e].Keys)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var r = new double[Triggers];
                var differs = false;
                for (var k = 0; k < Triggers; k++)
                {
                    var p = 1.0;
                    foreach (var v in ByMod.Values)
                    {
                        var f = v.ClassPlayers.TryGetValue(e, out var cp) && cp.TryGetValue(name, out var cr) && cr[k] is { } x ? x
                            : v.ClassDefault.TryGetValue(name, out var cd) && cd[k] is { } d ? d : 1.0;
                        p = Multiply(p, f);
                    }
                    r[k] = p;
                    var def = classDefaults.TryGetValue(name, out var dr) ? dr[k] : 1.0;
                    differs |= p != def;
                }
                if (differs) own[name] = r;
            }
            if (own.Count > 0) classPlayers[e] = own;
        }
        var items = new Dictionary<uint, double[]>();
        foreach (var item in ByMod.Values.SelectMany(v => v.Items.Keys).Distinct())
        {
            var r = new double[Triggers];
            var any = false;
            for (var k = 0; k < Triggers; k++)
            {
                var p = 1.0;
                foreach (var v in ByMod.Values)
                    p = Multiply(p, v.Items.TryGetValue(item, out var ir) && ir[k] is { } x ? x : 1.0);
                r[k] = p;
                any |= p != 1.0;
            }
            if (any) items[item] = r;
        }
        return new View(defaults, players)
        {
            ClassDefaults = classDefaults,
            ClassPlayers = classPlayers,
            ItemFactors = items,
        };
    }

    internal static void Apply()
    {
        View next;
        lock (Gate)
        {
            _computed = ComputeLocked();
            var joined = IsJoinedClient();
            if (_joined && !joined) _remote = View.Empty;
            _joined = joined;
            next = _joined ? _remote : _computed;
        }
        Publish(next);
        EnsureWatchers();
        // A Changed callback can already have pushed and sent a newer table.
        lock (Gate)
            if (_joined || !ReferenceEquals(_computed, next)) return;
        ActionSpeedRelay.BroadcastCombo(next);
    }

    internal static void SetRemote(View view)
    {
        View next;
        lock (Gate)
        {
            _remote = view;
            _joined = IsJoinedClient();
            next = _joined ? _remote : _computed;
        }
        Publish(next);
        EnsureWatchers();
    }

    internal static void ClearRemote()
    {
        lock (Gate)
            if (_tick is null && ReferenceEquals(_remote, View.Empty)) return;  // no factor was ever set or received here: nothing to watch
        SetRemote(View.Empty);
    }

    internal static void RepushClasses()
    {
        lock (Gate)
        {
            var cur = _joined ? _remote : _computed;
            if (cur.ClassDefaults.Count > 0 || cur.ClassPlayers.Count > 0) PushNative(cur);
        }
    }

    private static void Publish(View next)
    {
        View before;
        lock (Gate)
        {
            // The network and service tick can both publish. Keep the native table in the same order.
            if (!ReferenceEquals(next, _joined ? _remote : _computed)) return;
            before = _applied;
            _applied = next;
            PushNative(next);
        }
        RaiseChanged(before, next);
    }

    internal static ComboHandoverNative.Rule[] BuildRules(View v)
    {
        var rules = new List<ComboHandoverNative.Rule>();
        for (var k = 0; k < Triggers; k++)
            if (v.Defaults[k] != 1.0)
                rules.Add(new ComboHandoverNative.Rule
                {
                    Entity = 0, RuleKind = ComboHandoverNative.RulePlayer,
                    TriggerMask = (byte)(1 << k), Factor = ToNativeFactor(v.Defaults[k]),
                });
        foreach (var (e, row) in v.Players.OrderBy(kv => kv.Key))
            for (var k = 0; k < Triggers; k++)
                if (row[k] != v.Defaults[k])
                    rules.Add(new ComboHandoverNative.Rule
                    {
                        Entity = e, RuleKind = ComboHandoverNative.RulePlayer,
                        TriggerMask = (byte)(1 << k), Factor = ToNativeFactor(row[k]),
                    });
        var known = ActionSpeedClasses.All;
        lock (Gate) _pushedClasses = known.Count;
        byte IdOf(string name)
        {
            foreach (var c in known)
                if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c.Id;
            if (known.Count > 0)
                lock (Gate)
                    if (WarnedNames.Add(name))
                        SpeedLog.Warn($"combo hand-over weapon category \"{name}\" is not one of this game's ({string.Join(", ", known.Select(c => c.Name))}): its factor changes nothing");
            return 0;
        }
        foreach (var (name, row) in v.ClassDefaults.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (IdOf(name) is not (var id and > 0)) continue;
            for (var k = 0; k < Triggers; k++)
                if (row[k] != 1.0)
                    rules.Add(new ComboHandoverNative.Rule
                    {
                        Entity = 0, RuleKind = ComboHandoverNative.RuleClass, WeaponClass = id,
                        TriggerMask = (byte)(1 << k), Factor = ToNativeFactor(row[k]),
                    });
        }
        foreach (var (e, own) in v.ClassPlayers.OrderBy(kv => kv.Key))
            foreach (var (name, row) in own.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (IdOf(name) is not (var id and > 0)) continue;
                for (var k = 0; k < Triggers; k++)
                    if (row[k] != v.ClassDefault(name, k))
                        rules.Add(new ComboHandoverNative.Rule
                        {
                            Entity = e, RuleKind = ComboHandoverNative.RuleClass, WeaponClass = id,
                            TriggerMask = (byte)(1 << k), Factor = ToNativeFactor(row[k]),
                        });
            }
        foreach (var (item, row) in v.ItemFactors.OrderBy(kv => kv.Key))
            for (var k = 0; k < Triggers; k++)
                if (row[k] != 1.0)
                    rules.Add(new ComboHandoverNative.Rule
                    {
                        Entity = 0, Item = item, RuleKind = ComboHandoverNative.RuleItem,
                        TriggerMask = (byte)(1 << k), Factor = ToNativeFactor(row[k]),
                    });
        if (rules.Count > ComboHandoverNative.MaxRules)
        {
            lock (Gate)
                if (!_warnedRuleLimit)
                {
                    _warnedRuleLimit = true;
                    SpeedLog.Warn($"combo hand-over has {rules.Count} rules: the first {ComboHandoverNative.MaxRules} apply");
                }
            rules.RemoveRange(ComboHandoverNative.MaxRules, rules.Count - ComboHandoverNative.MaxRules);
        }
        return [.. rules];
    }

    private static void PushNative(View v)
    {
        var m = ComboHandoverNative.M;
        if (m == null || m->SetComboHandover == null)
        {
            if (!v.IsIdentity)
                lock (Gate)
                    if (!_warnedNative)
                    {
                        _warnedNative = true;
                        SpeedLog.Warn("this kiln-combat.dll has no combo hand-over support (update Kiln): ComboHandover changes nothing here");
                    }
            return;
        }
        var arr = BuildRules(v);
        int rc;
        fixed (ComboHandoverNative.Rule* p = arr) rc = m->SetComboHandover(p, (uint)arr.Length);
        if (rc != ComboHandoverNative.Ok && !_warnedNative)
        {
            _warnedNative = true;
            SpeedLog.Warn(rc == ComboHandoverNative.ErrUnavailable
                ? $"combo hand-over factors are kept but nothing is scaled in this game: {ReadStatus().Reason}"
                : $"kiln.combat.speed refused the combo hand-over rules (error {rc})");
        }
    }

    private static void RaiseChanged(View before, View after)
    {
        List<(Action<ComboHandoverChanged> Fn, ModContext? Mod)> handlers;
        lock (Gate) handlers = _handlers;
        if (handlers.Count == 0) return;
        var players = new HashSet<uint>(before.Players.Keys);
        players.UnionWith(after.Players.Keys);
        foreach (var e in Roster()) if (e is >= 1 and <= 1023) players.Add(e);
        foreach (var e in players.Order())
            for (var k = 0; k < Triggers; k++)
            {
                var now = after.PlayerFactor(e, k);
                if (now == before.PlayerFactor(e, k)) continue;
                var ev = new ComboHandoverChanged(new EntityId(e), TriggerFromIndex(k), now);
                foreach (var (fn, mod) in handlers)
                {
                    // An earlier callback can unload a listener already in this snapshot.
                    if (mod is { Alive: false } or { BootEnded: true }) continue;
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
                        SpeedLog.Warn($"a ComboHandover.Changed handler{(mod is null ? "" : $" of {mod.Info.Id}")} threw: {ex.Message}");
                    }
                    finally
                    {
                        outer.Restore();
                    }
                }
            }
    }

    // ---- handlers, unload, departures ----

    public static void AddHandler(Action<ComboHandoverChanged>? fn, Assembly? calling = null)
    {
        if (fn is null) return;
        var mod = Caller("Changed", calling, fn);
        if (LateCall("Changed", mod)) return;
        lock (Gate)
        {
            if (mod is not null && !Watch(mod)) return;
            _handlers = [.. _handlers, (fn, mod)];
        }
        ActionSpeedRelay.Start();
    }

    public static void RemoveHandler(Action<ComboHandoverChanged>? fn, Assembly? calling = null)
    {
        if (fn is null) return;
        var mod = Caller("Changed", calling, fn);
        if (LateCall("Changed", mod)) return;
        lock (Gate)
        {
            var i = _handlers.FindLastIndex(h => ReferenceEquals(h.Mod, mod) && h.Fn == fn);
            if (i >= 0) _handlers = [.. _handlers.Take(i), .. _handlers.Skip(i + 1)];
        }
    }

    private static bool Watch(ModContext mod)
    {
        if (Watched.Contains(mod)) return mod.Alive;
        mod.Retiring += () => Retire(mod);
        if (!mod.Alive) return false;  // it unloaded meanwhile: nothing would take the value back
        Watched.Add(mod);
        return true;
    }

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
            if (ByMod.Count == 0 && _remote.IsIdentity)
            {
                _leftSub?.Dispose();
                _tick?.Dispose();
                _leftSub = _tick = null;
                return;
            }
            if (_leftSub is null)
            {
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = null;
                try
                {
                    _leftSub = Events.On<PlayerLeftEvent>(static e => Departed(e.Player.Entity.Value));
                }
                catch (Exception)
                {
                }
                finally
                {
                    ModContext.CurrentMod = outer;
                }
            }
            if (_tick is null)
            {
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = null;
                try
                {
                    _tick = ServiceTick.Add("kiln combo handover", static (in TickInfo t) => CheckSide(t.Step));
                }
                catch (Exception)
                {
                }
                finally
                {
                    ModContext.CurrentMod = outer;
                }
            }
        }
    }

    internal static void CheckSide(ulong step)
    {
        View? repush = null;
        lock (Gate)
        {
            var joined = IsJoinedClient();
            if (joined != _joined)
            {
                _joined = joined;
                if (!joined) _remote = View.Empty;
                repush = joined ? _remote : _computed;
            }
            else if (step % 25 == 13 && (_applied.ClassDefaults.Count > 0 || _applied.ClassPlayers.Count > 0)
                     && _pushedClasses != ActionSpeedClasses.All.Count)
            {
                repush = _applied;
            }
        }
        if (repush is not null)
        {
            Publish(repush);
            EnsureWatchers();
        }
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            ByMod.Clear();
            Watched.Clear();
            WarnedNames.Clear();
            _handlers = [];
            _computed = View.Empty;
            _remote = View.Empty;
            _applied = View.Empty;
            _joined = false;
            _warnedNative = false;
            _warnedHigh = false;
            _warnedRuleLimit = false;
            _pushedClasses = -1;
            _leftSub?.Dispose();
            _tick?.Dispose();
            _leftSub = _tick = null;
        }
    }
}
