// SPDX-License-Identifier: MIT
// Action speed from a server to its clients: the Kiln channel "kiln:speed" v1 (required: false, so it never blocks a join;
// a vanilla client or an older Kiln has no channel and sees server-timed results). Kiln sends it itself: mods need no
// [Synced] config. Messages:
//  - Rates (1): the whole effective view (the defaults and every player with values of their own), whenever it changes and
//    to each client when it becomes ready. A client applies it to its own player's prediction and presentation.
//  - Items (2): the server's classified items (kiln.items' catalog: which item is a melee weapon, a tool or a ranged
//    weapon), once to each client: a client has no catalog of its own.
//  - Classes (3, since 0.2.0-dev.32.9): the game's weapon classes the server read (id, category, name) and each classified
//    item's class, with Items. A client of an older Kiln has no handler for 3 and drops it (kiln.net ignores unknown ids).
//  - ClassRates (4, since 0.2.0-dev.32.9): the class layers of the effective view (by class name), with every Rates.
//  - KindRates (5, since 0.2.0-dev.32.37): the kinds after Rates' three (Staff 3, Wand 4: first kind, count, defaults,
//    players), with every Rates. Rates keeps its v1 layout, so an older Kiln client still reads it; it drops 5 and predicts
//    staffs and wands at the game's timing (the server's result counts).
//  - ItemRates (6, since 0.2.0-dev.32.37): the effective item factors (every mod's SetItem and the items registry's
//    attackSpeed, multiplied), with every Rates and again when the registry's factors change. A client of an older Kiln
//    drops it and predicts without item factors; the server stays in charge.
//  - ComboHandover (7, since 0.2.0-dev.33.42): the effective combo hand-over factors (defaults, per-player, per weapon category
//    and per item, per trigger bucket). A pre-33.42 client drops message 7 and predicts the game's hand-over timing while the
//    server stays authoritative.
//  - CreatureAttacks (8, since Kiln 1.0): the named starts of creature attacks and their rate (CreatureAttackSpeedRelay).
//    A client of an older Kiln drops it and plays the game's timing.
// The server sends both when a client's Kiln handshake is done, and again once that client has a player (in game): a
// joining client does the handshake on its loading screen, and a client whose kiln:speed came after its handshake is
// only served then. A client keeps what arrives before it is in game and applies it once it is (since
// 0.2.0-dev.31.32; before, both were dropped as a host's copy and the server never sent them again).
// A hosting client is a peer of its own server; it already applies the rates and drops the copies it receives.
namespace Kiln;

internal static unsafe class ActionSpeedRelay
{
    public const string ChannelName = "kiln:speed";
    public const string ChannelVersion = "1";
    public const byte WireVersion = 1;
    private const ushort MsgRates = 1, MsgItems = 2, MsgClasses = 3, MsgClassRates = 4, MsgKindRates = 5, MsgItemRates = 6, MsgComboHandover = 7;
    private const int MaxPlayers = 64, MaxItems = 8192, MaxKinds = 32;

    internal sealed record RatesMsg(byte Version, float[] Defaults, (uint Entity, float[] Rates)[] Players);
    internal sealed record ItemsMsg((uint Item, byte Kind)[] Items);
    internal sealed record ClassesMsg((byte Id, uint Category, string Name)[] Classes, (uint Item, byte Class)[] Items);
    internal sealed record ClassRatesMsg((string Name, float Rate)[] Defaults, (uint Entity, (string Name, float Rate)[] Rates)[] Players);
    internal sealed record KindRatesMsg(byte Version, byte First, float[] Defaults, (uint Entity, float[] Rates)[] Players);
    internal sealed record ItemRatesMsg(byte Version, (uint Item, float Rate)[] Items);
    internal sealed record ComboHandoverMsg(
        byte Version,
        float[] Defaults,
        (uint Entity, float[] Factors)[] Players,
        (string Name, float[] Factors)[] ClassDefaults,
        (uint Entity, (string Name, float[] Factors)[] Factors)[] ClassPlayers,
        (uint Item, float[] Factors)[] Items);

    private static readonly object Lock = new();
    private static readonly Dictionary<uint, uint> Served = new();  // server: peer id -> the player it was served with
    private static NetChannel? _channel;
    private static EventSubscription? _ready;
    private static bool _itemsSent;
    private static IDisposable? _tick;
    private static long _sent, _received;
    private static string? _lastRates;  // client: the last rates line logged (the server sends the view on every change)
    private static (uint Item, byte Kind)[] _lastItems = [];            // client: the server's item kinds
    private static IReadOnlyDictionary<uint, byte> _lastItemClasses = new Dictionary<uint, byte>();  // client: their classes

    public static bool Open => _channel is not null;
    internal static NetChannel? Channel => _channel;
    public static long Sent => Interlocked.Read(ref _sent);
    public static long Received => Interlocked.Read(ref _received);

    /// <summary>Opens the channel (Kiln's own, not the calling mod's). Idempotent; fails soft without kiln.net.</summary>
    public static void Start()
    {
        lock (Lock)
        {
            if (_channel is not null) return;
            bool net;
            try
            {
                net = Network.Available;
            }
            catch (Exception)
            {
                return;
            }
            if (!net) return;
            var outer = ModContext.CurrentMod;
            using var noModFlow = ModAttribution.WithoutModFlow();
            ModContext.CurrentMod = null;
            try
            {
                _channel = Network.Channel(ChannelName, ChannelVersion, required: false)
                    .Register<RatesMsg>(MsgRates, static (m, w) => EncodeRates(w, m), static (ref NetReader r) => DecodeRates(ref r),
                        static (m, ctx) => OnRates(m), NetDirection.ToClient)
                    .Register<ItemsMsg>(MsgItems, static (m, w) => EncodeItems(w, m), static (ref NetReader r) => DecodeItems(ref r),
                        static (m, ctx) => OnItems(m), NetDirection.ToClient)
                    .Register<ClassesMsg>(MsgClasses, static (m, w) => EncodeClasses(w, m), static (ref NetReader r) => DecodeClasses(ref r),
                        static (m, ctx) => OnClasses(m), NetDirection.ToClient)
                    .Register<ClassRatesMsg>(MsgClassRates, static (m, w) => EncodeClassRates(w, m),
                        static (ref NetReader r) => DecodeClassRates(ref r), static (m, ctx) => OnClassRates(m), NetDirection.ToClient)
                    .Register<KindRatesMsg>(MsgKindRates, static (m, w) => EncodeKindRates(w, m),
                        static (ref NetReader r) => DecodeKindRates(ref r), static (m, ctx) => OnKindRates(m), NetDirection.ToClient)
                    .Register<ItemRatesMsg>(MsgItemRates, static (m, w) => EncodeItemRates(w, m),
                        static (ref NetReader r) => DecodeItemRates(ref r), static (m, ctx) => OnItemRates(m), NetDirection.ToClient)
                    .Register<ComboHandoverMsg>(MsgComboHandover, static (m, w) => EncodeComboHandover(w, m),
                        static (ref NetReader r) => DecodeComboHandover(ref r), static (m, ctx) => OnComboHandover(m), NetDirection.ToClient)
                    .Register<CreatureAttackSpeedRelay.AttacksMsg>(CreatureAttackSpeedRelay.MsgAttacks,
                        static (m, w) => CreatureAttackSpeedRelay.Encode(w, m), static (ref NetReader r) => CreatureAttackSpeedRelay.Decode(ref r),
                        static (m, ctx) => CreatureAttackSpeedRelay.OnMessage(m), NetDirection.ToClient);
                _ready = Events.On<NetPeerReadyEvent>(static e => SendInitial(e.Peer));
                Network.Disconnected += static _ =>
                {
                    ActionSpeedState.ClearRemote();
                    ComboHandoverState.ClearRemote();
                    CreatureAttackSpeedRelay.ClearRemote();
                };
                _tick ??= ServiceTick.Add("kiln action speed relay", static (in TickInfo t) => Sweep(t.Step));
            }
            catch (Exception e)
            {
                SpeedLog.Warn($"relay channel {ChannelName} unavailable: {e.Message}");
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    // ---- the wire ----

    // the first three kinds (Rates' v1 layout); KindRates carries the rest
    internal static RatesMsg ToMsg(ActionSpeedState.View v) =>
        new(WireVersion, Row(k => v.Default(k), 0, SpeedNative.Kinds),
            v.Players.OrderBy(kv => kv.Key).Take(MaxPlayers).Select(kv => (kv.Key, Row(k => v.Rate(kv.Key, k), 0, SpeedNative.Kinds))).ToArray());

    private static float[] Row(Func<int, double> rate, int first, int count)
    {
        var r = new float[count];
        for (var i = 0; i < count; i++) r[i] = (float)rate(first + i);
        return r;
    }

    /// <summary>The kinds after the first three (staffs and wands) of a view (since 0.2.0-dev.32.37).</summary>
    internal static KindRatesMsg ToKindMsg(ActionSpeedState.View v)
    {
        const int first = SpeedNative.Kinds, count = ActionSpeedState.Kinds - SpeedNative.Kinds;
        return new(WireVersion, first, Row(k => v.Default(k), first, count),
            v.Players.OrderBy(kv => kv.Key).Take(MaxPlayers).Select(kv => (kv.Key, Row(k => v.Rate(kv.Key, k), first, count))).ToArray());
    }

    /// <summary>A KindRates message as a view (its kinds at their numbers, the others 1): what SetRemoteKinds merges.</summary>
    internal static ActionSpeedState.View FromKindMsg(KindRatesMsg m)
    {
        static double Clean(float f) => float.IsFinite(f) ? Math.Clamp(f, ActionSpeed.Min, ActionSpeed.Max) : 1.0;
        double[] Spread(float[] rates)
        {
            var row = new double[ActionSpeedState.Kinds];
            Array.Fill(row, 1.0);
            for (var i = 0; i < rates.Length && m.First + i < row.Length; i++) row[m.First + i] = Clean(rates[i]);
            return row;
        }
        var players = new Dictionary<uint, double[]>();
        foreach (var (e, r) in m.Players)
            if (e is >= 1 and <= 1023) players[e] = Spread(r);
        return new ActionSpeedState.View(Spread(m.Defaults), players);
    }

    internal static ActionSpeedState.View FromMsg(RatesMsg m)
    {
        static double Clean(float f) => float.IsFinite(f) ? Math.Clamp(f, ActionSpeed.Min, ActionSpeed.Max) : 1.0;
        var players = new Dictionary<uint, double[]>();
        foreach (var (e, r) in m.Players)
            if (e is >= 1 and <= 1023) players[e] = r.Select(Clean).ToArray();
        return new ActionSpeedState.View(m.Defaults.Select(Clean).ToArray(), players);
    }

    internal static void EncodeRates(NetWriter w, RatesMsg m)
    {
        w.Byte(m.Version);
        for (var k = 0; k < SpeedNative.Kinds; k++) w.Single(m.Defaults[k]);
        w.UInt16((ushort)m.Players.Length);
        foreach (var (e, r) in m.Players)
        {
            w.UInt32(e);
            for (var k = 0; k < SpeedNative.Kinds; k++) w.Single(r[k]);
        }
    }

    internal static RatesMsg DecodeRates(ref NetReader r)
    {
        var version = r.Byte();
        if (version != WireVersion) throw new NetFormatException($"{ChannelName}: rates version {version}, this Kiln reads {WireVersion}");
        var d = new float[SpeedNative.Kinds];
        for (var k = 0; k < d.Length; k++) d[k] = r.Single();
        int n = r.UInt16();
        if (n > MaxPlayers) throw new NetFormatException($"{ChannelName}: {n} players (at most {MaxPlayers})");
        var players = new (uint, float[])[n];
        for (var i = 0; i < n; i++)
        {
            var e = r.UInt32();
            var rates = new float[SpeedNative.Kinds];
            for (var k = 0; k < rates.Length; k++) rates[k] = r.Single();
            players[i] = (e, rates);
        }
        return new RatesMsg(version, d, players);
    }

    // KindRates (since 0.2.0-dev.32.37): version, first kind, kind count, the defaults, players (entity + count rates)
    internal static void EncodeKindRates(NetWriter w, KindRatesMsg m)
    {
        w.Byte(m.Version).Byte(m.First).Byte((byte)m.Defaults.Length);
        foreach (var d in m.Defaults) w.Single(d);
        w.UInt16((ushort)m.Players.Length);
        foreach (var (e, r) in m.Players)
        {
            w.UInt32(e);
            for (var k = 0; k < m.Defaults.Length; k++) w.Single(r[k]);
        }
    }

    internal static KindRatesMsg DecodeKindRates(ref NetReader r)
    {
        var version = r.Byte();
        if (version != WireVersion) throw new NetFormatException($"{ChannelName}: kind rates version {version}, this Kiln reads {WireVersion}");
        var first = r.Byte();
        int count = r.Byte();
        if (first < SpeedNative.Kinds || count > MaxKinds)
            throw new NetFormatException($"{ChannelName}: kind rates from kind {first} x{count} (kinds 0 to 2 travel in Rates; at most {MaxKinds})");
        var d = new float[count];
        for (var k = 0; k < count; k++) d[k] = r.Single();
        int n = r.UInt16();
        if (n > MaxPlayers) throw new NetFormatException($"{ChannelName}: {n} players (at most {MaxPlayers})");
        var players = new (uint, float[])[n];
        for (var i = 0; i < n; i++)
        {
            var e = r.UInt32();
            var rates = new float[count];
            for (var k = 0; k < count; k++) rates[k] = r.Single();
            players[i] = (e, rates);
        }
        return new KindRatesMsg(version, first, d, players);
    }

    internal static void EncodeItems(NetWriter w, ItemsMsg m)
    {
        w.UInt32((uint)m.Items.Length);
        foreach (var (item, kind) in m.Items) w.UInt32(item).Byte(kind);
    }

    internal static ItemsMsg DecodeItems(ref NetReader r)
    {
        var n = r.UInt32();
        if (n > MaxItems) throw new NetFormatException($"{ChannelName}: {n} items (at most {MaxItems})");
        var items = new (uint, byte)[n];
        for (var i = 0; i < n; i++) items[i] = (r.UInt32(), r.Byte());
        return new ItemsMsg(items);
    }

    internal const int MaxClassName = 64;

    internal static void EncodeClasses(NetWriter w, ClassesMsg m)
    {
        w.Byte((byte)m.Classes.Length);
        foreach (var (id, category, name) in m.Classes) w.Byte(id).UInt32(category).String(name);
        w.UInt32((uint)m.Items.Length);
        foreach (var (item, klass) in m.Items) w.UInt32(item).Byte(klass);
    }

    internal static ClassesMsg DecodeClasses(ref NetReader r)
    {
        int n = r.Byte();
        if (n > SpeedNative.MaxClasses) throw new NetFormatException($"{ChannelName}: {n} weapon classes (at most {SpeedNative.MaxClasses})");
        var classes = new (byte, uint, string)[n];
        for (var i = 0; i < n; i++) classes[i] = (r.Byte(), r.UInt32(), r.String(MaxClassName));
        var m = r.UInt32();
        if (m > MaxItems) throw new NetFormatException($"{ChannelName}: {m} item classes (at most {MaxItems})");
        var items = new (uint, byte)[m];
        for (var i = 0; i < m; i++) items[i] = (r.UInt32(), r.Byte());
        return new ClassesMsg(classes, items);
    }

    internal static ClassRatesMsg ToClassMsg(ActionSpeedState.View v)
    {
        // Mods may keep any number of names before the game is known, including names this game does not have. Only
        // actual categories belong on the wire: otherwise legal writes can exceed the decoder's count/name limits.
        var known = ActionSpeedClasses.All.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        (string Name, float Rate)[] Rates(IReadOnlyDictionary<string, double> rates) =>
            rates.Where(kv => known.Contains(kv.Key)).OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (kv.Key, (float)kv.Value)).ToArray();
        return new(Rates(v.ClassDefaults), v.ClassPlayers.OrderBy(kv => kv.Key).Take(MaxPlayers)
            .Select(kv => (kv.Key, Rates(kv.Value))).ToArray());
    }

    internal static ActionSpeedState.View FromClassMsg(ClassRatesMsg m)
    {
        static double Clean(float f) => float.IsFinite(f) ? Math.Clamp(f, ActionSpeed.Min, ActionSpeed.Max) : 1.0;
        var defaults = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, rate) in m.Defaults)
            if (name.Length > 0) defaults[name] = Clean(rate);
        var players = new Dictionary<uint, IReadOnlyDictionary<string, double>>();
        foreach (var (e, rates) in m.Players)
        {
            if (e is < 1 or > 1023) continue;
            var own = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, rate) in rates)
                if (name.Length > 0) own[name] = Clean(rate);
            players[e] = own;
        }
        return ActionSpeedState.View.Empty with { ClassDefaults = defaults, ClassPlayers = players };
    }

    internal static void EncodeClassRates(NetWriter w, ClassRatesMsg m)
    {
        w.Byte(WireVersion);
        w.UInt16((ushort)m.Defaults.Length);
        foreach (var (name, rate) in m.Defaults) w.String(name).Single(rate);
        w.UInt16((ushort)m.Players.Length);
        foreach (var (e, rates) in m.Players)
        {
            w.UInt32(e).UInt16((ushort)rates.Length);
            foreach (var (name, rate) in rates) w.String(name).Single(rate);
        }
    }

    internal static ClassRatesMsg DecodeClassRates(ref NetReader r)
    {
        var version = r.Byte();
        if (version != WireVersion) throw new NetFormatException($"{ChannelName}: class rates version {version}, this Kiln reads {WireVersion}");
        int n = r.UInt16();
        if (n > SpeedNative.MaxClasses) throw new NetFormatException($"{ChannelName}: {n} class defaults (at most {SpeedNative.MaxClasses})");
        var defaults = new (string, float)[n];
        for (var i = 0; i < n; i++) defaults[i] = (r.String(MaxClassName), r.Single());
        int p = r.UInt16();
        if (p > MaxPlayers) throw new NetFormatException($"{ChannelName}: {p} players (at most {MaxPlayers})");
        var players = new (uint, (string, float)[])[p];
        for (var i = 0; i < p; i++)
        {
            var e = r.UInt32();
            int k = r.UInt16();
            if (k > SpeedNative.MaxClasses) throw new NetFormatException($"{ChannelName}: {k} classes of a player (at most {SpeedNative.MaxClasses})");
            var rates = new (string, float)[k];
            for (var j = 0; j < k; j++) rates[j] = (r.String(MaxClassName), r.Single());
            players[i] = (e, rates);
        }
        return new ClassRatesMsg(defaults, players);
    }

    // ---- item factors (since 0.2.0-dev.32.37) ----

    internal static ItemRatesMsg ToItemMsg(ActionSpeedState.View v) =>
        new(WireVersion, v.ItemRates.Where(kv => kv.Key != 0 && kv.Value != 1.0).OrderBy(kv => kv.Key).Take(MaxItems)
            .Select(kv => (kv.Key, (float)kv.Value)).ToArray());

    internal static ActionSpeedState.View FromItemMsg(ItemRatesMsg m)
    {
        static double Clean(float f) => float.IsFinite(f) ? Math.Clamp(f, ActionSpeed.Min, ActionSpeed.Max) : 1.0;
        var items = new Dictionary<uint, double>();
        foreach (var (item, rate) in m.Items)
            if (item != 0 && Clean(rate) is var c && c != 1.0) items[item] = c;
        return ActionSpeedState.View.Empty with { ItemRates = items, NativeItemRates = items };
    }

    internal static void EncodeItemRates(NetWriter w, ItemRatesMsg m)
    {
        w.Byte(m.Version);
        w.UInt32((uint)m.Items.Length);
        foreach (var (item, rate) in m.Items) w.UInt32(item).Single(rate);
    }

    internal static ItemRatesMsg DecodeItemRates(ref NetReader r)
    {
        var version = r.Byte();
        if (version != WireVersion) throw new NetFormatException($"{ChannelName}: item rates version {version}, this Kiln reads {WireVersion}");
        var n = r.UInt32();
        if (n > MaxItems) throw new NetFormatException($"{ChannelName}: {n} item factors (at most {MaxItems})");
        var items = new (uint, float)[n];
        for (var i = 0; i < n; i++) items[i] = (r.UInt32(), r.Single());
        return new ItemRatesMsg(version, items);
    }

    // ---- combo hand-over (since 0.2.0-dev.33.42) ----

    private static float[] ToFloatRow(double[] src)
    {
        var r = new float[ComboHandoverState.Triggers];
        for (var k = 0; k < r.Length; k++)
            r[k] = src[k] <= 0.0 ? 0f : !double.IsFinite(src[k]) || src[k] >= float.MaxValue ? float.MaxValue : (float)src[k];
        return r;
    }

    internal static ComboHandoverMsg ToComboMsg(ComboHandoverState.View v)
    {
        var known = ActionSpeedClasses.All.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        (string Name, float[] Factors)[] Classes(IReadOnlyDictionary<string, double[]> map) =>
            map.Where(kv => known.Contains(kv.Key)).OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (kv.Key, ToFloatRow(kv.Value))).ToArray();
        return new ComboHandoverMsg(
            WireVersion,
            ToFloatRow(v.Defaults),
            v.Players.OrderBy(kv => kv.Key).Take(MaxPlayers).Select(kv => (kv.Key, ToFloatRow(kv.Value))).ToArray(),
            Classes(v.ClassDefaults),
            v.ClassPlayers.OrderBy(kv => kv.Key).Take(MaxPlayers).Select(kv => (kv.Key, Classes(kv.Value))).ToArray(),
            v.ItemFactors.Where(kv => kv.Key != 0).OrderBy(kv => kv.Key).Take(MaxItems).Select(kv => (kv.Key, ToFloatRow(kv.Value))).ToArray());
    }

    internal static ComboHandoverState.View FromComboMsg(ComboHandoverMsg m)
    {
        static double[] CleanRow(float[] f)
        {
            var r = new double[ComboHandoverState.Triggers];
            for (var k = 0; k < r.Length; k++)
                r[k] = k < f.Length && float.IsFinite(f[k]) && f[k] >= 0f ? f[k] : 1.0;
            return r;
        }
        var players = new Dictionary<uint, double[]>();
        foreach (var (e, f) in m.Players)
            if (e is >= 1 and <= 1023) players[e] = CleanRow(f);
        var cdef = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, f) in m.ClassDefaults)
            if (name.Length > 0) cdef[name] = CleanRow(f);
        var cpl = new Dictionary<uint, IReadOnlyDictionary<string, double[]>>();
        foreach (var (e, list) in m.ClassPlayers)
        {
            if (e is < 1 or > 1023) continue;
            var own = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, f) in list)
                if (name.Length > 0) own[name] = CleanRow(f);
            if (own.Count > 0) cpl[e] = own;
        }
        var items = new Dictionary<uint, double[]>();
        foreach (var (item, f) in m.Items)
            if (item != 0) items[item] = CleanRow(f);
        return new ComboHandoverState.View(CleanRow(m.Defaults), players)
        {
            ClassDefaults = cdef,
            ClassPlayers = cpl,
            ItemFactors = items,
        };
    }

    internal static void EncodeComboHandover(NetWriter w, ComboHandoverMsg m)
    {
        w.Byte(m.Version);
        for (var k = 0; k < ComboHandoverState.Triggers; k++) w.Single(m.Defaults[k]);
        w.UInt16((ushort)m.Players.Length);
        foreach (var (e, f) in m.Players)
        {
            w.UInt32(e);
            for (var k = 0; k < ComboHandoverState.Triggers; k++) w.Single(f[k]);
        }
        w.UInt16((ushort)m.ClassDefaults.Length);
        foreach (var (name, f) in m.ClassDefaults)
        {
            w.String(name);
            for (var k = 0; k < ComboHandoverState.Triggers; k++) w.Single(f[k]);
        }
        w.UInt16((ushort)m.ClassPlayers.Length);
        foreach (var (e, list) in m.ClassPlayers)
        {
            w.UInt32(e).UInt16((ushort)list.Length);
            foreach (var (name, f) in list)
            {
                w.String(name);
                for (var k = 0; k < ComboHandoverState.Triggers; k++) w.Single(f[k]);
            }
        }
        w.UInt32((uint)m.Items.Length);
        foreach (var (item, f) in m.Items)
        {
            w.UInt32(item);
            for (var k = 0; k < ComboHandoverState.Triggers; k++) w.Single(f[k]);
        }
    }

    internal static ComboHandoverMsg DecodeComboHandover(ref NetReader r)
    {
        var version = r.Byte();
        if (version != WireVersion) throw new NetFormatException($"{ChannelName}: combo hand-over version {version}, this Kiln reads {WireVersion}");
        static float[] ReadRow(ref NetReader rd)
        {
            var row = new float[ComboHandoverState.Triggers];
            for (var k = 0; k < row.Length; k++) row[k] = rd.Single();
            return row;
        }
        var defaults = ReadRow(ref r);
        int np = r.UInt16();
        if (np > MaxPlayers) throw new NetFormatException($"{ChannelName}: {np} combo players (at most {MaxPlayers})");
        var players = new (uint, float[])[np];
        for (var i = 0; i < np; i++) players[i] = (r.UInt32(), ReadRow(ref r));
        int nc = r.UInt16();
        if (nc > SpeedNative.MaxClasses) throw new NetFormatException($"{ChannelName}: {nc} combo class defaults (at most {SpeedNative.MaxClasses})");
        var cdef = new (string, float[])[nc];
        for (var i = 0; i < nc; i++) cdef[i] = (r.String(MaxClassName), ReadRow(ref r));
        int ncp = r.UInt16();
        if (ncp > MaxPlayers) throw new NetFormatException($"{ChannelName}: {ncp} combo class players (at most {MaxPlayers})");
        var cpl = new (uint, (string, float[])[])[ncp];
        for (var i = 0; i < ncp; i++)
        {
            var e = r.UInt32();
            int k = r.UInt16();
            if (k > SpeedNative.MaxClasses) throw new NetFormatException($"{ChannelName}: {k} combo classes of a player (at most {SpeedNative.MaxClasses})");
            var list = new (string, float[])[k];
            for (var j = 0; j < k; j++) list[j] = (r.String(MaxClassName), ReadRow(ref r));
            cpl[i] = (e, list);
        }
        var ni = r.UInt32();
        if (ni > MaxItems) throw new NetFormatException($"{ChannelName}: {ni} combo item factors (at most {MaxItems})");
        var items = new (uint, float[])[ni];
        for (var i = 0; i < ni; i++) items[i] = (r.UInt32(), ReadRow(ref r));
        return new ComboHandoverMsg(version, defaults, players, cdef, cpl, items);
    }

    // ---- server side (tick thread) ----

    /// <summary>The view changed on a server or host: every Kiln client gets it.</summary>
    public static void Broadcast(ActionSpeedState.View view)
    {
        Start();
        if (_channel is not { } ch || !IsServerSide()) return;
        try
        {
            Interlocked.Add(ref _sent, ch.SendToAll(ToMsg(view)));
            Interlocked.Add(ref _sent, ch.SendToAll(ToKindMsg(view)));
            Interlocked.Add(ref _sent, ch.SendToAll(ToClassMsg(view)));
            Interlocked.Add(ref _sent, ch.SendToAll(ToItemMsg(view)));
        }
        catch (Exception e)
        {
            SpeedLog.Warn($"sending the rates failed: {e.Message}");
        }
    }

    public static void BroadcastCombo(ComboHandoverState.View view)
    {
        Start();
        if (_channel is not { } ch || !IsServerSide()) return;
        try
        {
            Interlocked.Add(ref _sent, ch.SendToAll(ToComboMsg(view)));
        }
        catch (Exception e)
        {
            SpeedLog.Warn($"sending the combo hand-over factors failed: {e.Message}");
        }
    }

    // a dedicated server, a host, or a client in the menu: the side whose own mods decide (a joined client applies the
    // server's)
    private static bool IsServerSide()
    {
        try
        {
            return !ActionSpeedState.IsJoinedClient();
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void SendInitial(NetPeer peer)
    {
        if (_channel is not { } ch || !IsServerSide()) return;
        var items = Items();
        var sentItems = items is { Length: > 0 } && ch.SendTo(peer, new ItemsMsg(items));
        if (sentItems && ClassesMessage() is { } classes) ch.SendTo(peer, classes);
        var view = ActionSpeedState.Compute();
        var sentRates = !view.IsIdentity && ch.SendTo(peer, ToMsg(view));
        if (sentRates) Interlocked.Increment(ref _sent);
        if (sentRates && ch.SendTo(peer, ToKindMsg(view))) Interlocked.Increment(ref _sent);
        if (sentRates && view.HasClasses && ch.SendTo(peer, ToClassMsg(view))) Interlocked.Increment(ref _sent);
        if (sentRates && view.ItemRates.Count > 0 && ch.SendTo(peer, ToItemMsg(view))) Interlocked.Increment(ref _sent);
        var combo = ComboHandoverState.Compute();
        var sentCombo = !combo.IsIdentity && ch.SendTo(peer, ToComboMsg(combo));
        if (sentCombo) Interlocked.Increment(ref _sent);
        if (sentItems || sentRates || sentCombo)
            SpeedLog.Info($"sent {peer.Name} (0x{peer.Id:x}{(peer.Player.IsNone ? ", loading" : $", player {peer.Player.Value}")}) " +
                          $"{(sentRates ? Describe(view) : "no rates (every value is 1)")}{(sentItems ? $" and {items!.Length} classified items" : "")}");
    }

    /// <summary>The peers to serve now: those that share kiln:speed (Ready, with the channel) and have a player, and were
    /// not served with that player yet (the same peer id with another player is a new join). Peers that are gone are
    /// forgotten. Server side, tick thread.</summary>
    internal static List<uint> Due(IEnumerable<(uint Peer, uint Player, bool Shares)> peers, Dictionary<uint, uint> served)
    {
        var due = new List<uint>();
        var present = new HashSet<uint>();
        foreach (var (peer, player, shares) in peers)
        {
            present.Add(peer);
            if (!shares || player == 0 || (served.TryGetValue(peer, out var was) && was == player)) continue;
            served[peer] = player;
            due.Add(peer);
        }
        foreach (var gone in served.Keys.Where(k => !present.Contains(k)).ToList()) served.Remove(gone);
        return due;
    }

    internal static string Describe(ActionSpeedState.View v) =>
        $"the rates: melee {v.Default(0):0.##}, bow {v.Default(1):0.##}, tool {v.Default(2):0.##}, staff {v.Default(3):0.##}, " +
        $"wand {v.Default(4):0.##} for every player" +
        (v.Players.Count > 0 ? $", {v.Players.Count} player(s) with their own" : "") +
        (v.ItemRates.Count > 0 ? $", {v.ItemRates.Count} item factor(s)" : "");

    /// <summary>The game's classes and the items' classes, when kiln.combat.speed has them (a server or host).</summary>
    private static ClassesMsg? ClassesMessage()
    {
        var (classes, items) = ActionSpeedClasses.Snapshot();
        return classes.Count == 0 ? null
            : new ClassesMsg(classes.Select(c => (c.Id, c.Category, c.Name)).ToArray(), items.Take(MaxItems).ToArray());
    }

    private static (uint, byte)[]? Items()
    {
        var t = SpeedNative.T;
        if (t == null || t->ItemKinds == null) return null;
        uint n = 0;
        if (t->ItemKinds(null, 0, &n) != SpeedNative.Ok || n == 0) return null;
        var buf = new SpeedNative.ItemKind[Math.Min(n, MaxItems)];
        fixed (SpeedNative.ItemKind* p = buf)
            if (t->ItemKinds(p, (uint)buf.Length, &n) != SpeedNative.Ok) return null;
        return buf.Select(i => (i.Item, i.Kind)).ToArray();
    }

    // About every two seconds on the server: the item list once it can be read (the catalog is read once a world loads,
    // maybe after clients joined), and each client again once it has a player (Due).
    private static void Sweep(ulong step)
    {
        // the items registry's attackSpeed factors (kiln.combat.speed holds them): a change goes to the view and the clients
        if (_channel is not null && IsServerSide()) ActionSpeedState.CheckRegistry();
        if (_channel is not null) CreatureAttackSpeedRelay.Tick();  // creature attack speeds to joined clients, every step
        if (step % 50 != 11 || _channel is not { } ch || !IsServerSide()) return;
        if (!_itemsSent && Items() is { Length: > 0 } items)
        {
            _itemsSent = true;
            ch.SendToAll(new ItemsMsg(items));
            if (ClassesMessage() is { } classes) ch.SendToAll(classes);
            // Categories may have become readable after the first rates message. Send the kept layers now too.
            ch.SendToAll(ToClassMsg(ActionSpeedState.Compute()));
            var combo = ComboHandoverState.Compute();
            if (!combo.IsIdentity) ch.SendToAll(ToComboMsg(combo));
        }
        IReadOnlyList<NetPeer> peers;
        try
        {
            peers = Network.Peers;
        }
        catch (Exception)
        {
            return;  // not a server
        }
        if (peers.Count == 0 && Served.Count == 0) return;
        foreach (var id in Due(peers.Select(p => (p.Id, p.Player.Value, p.State == NetPeerState.Ready && p.HasChannel(ChannelName))), Served))
            if (peers.FirstOrDefault(p => p.Id == id) is { } peer) SendInitial(peer);
    }

    // ---- client side (main thread) ----

    // a host's own copies (its client is a peer of its own server): it applies its rates and its catalog already. A
    // client still on its loading screen is not a host: what arrives then is kept (ActionSpeedState applies the rates
    // once the client is in game; kiln.combat.speed keeps the item list).
    internal static bool IsOwnCopy()
    {
        try
        {
            return ActionSpeedState.IsHosting();
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void OnRates(RatesMsg m)
    {
        Interlocked.Increment(ref _received);
        if (IsOwnCopy()) return;
        var view = FromMsg(m);
        // a mod that sets its values every tick makes the server send a view every tick: kiln.log gets the changes
        var line = $"the server sent {Describe(view)}";
        if (Interlocked.Exchange(ref _lastRates, line) != line) SpeedLog.Info(line);
        ActionSpeedState.SetRemote(view);
    }

    private static void OnKindRates(KindRatesMsg m)
    {
        Interlocked.Increment(ref _received);
        if (IsOwnCopy()) return;
        ActionSpeedState.SetRemoteKinds(FromKindMsg(m), m.First, m.Defaults.Length);
    }

    private static void OnItems(ItemsMsg m)
    {
        Interlocked.Increment(ref _received);
        if (IsOwnCopy()) return;
        _lastItems = m.Items;
        var rc = PushItems();
        var buf = m.Items;
        SpeedLog.Info($"the server sent {buf.Length} classified items ({buf.Count(i => i.Kind == 0)} melee weapons, " +
                      $"{buf.Count(i => i.Kind == 2)} tools, {buf.Count(i => i.Kind == 1)} ranged weapons){(rc == SpeedNative.Ok ? "" : $": refused ({rc})")}");
    }

    // a client: the server's item kinds with their classes (the two messages may come in either order) to the native table
    private static int PushItems()
    {
        var t = SpeedNative.T;
        if (t == null || t->SetItemKinds == null) return SpeedNative.Ok;
        var classes = _lastItemClasses;
        var withClasses = SpeedNative.HasClasses(t);
        var buf = _lastItems.Where(i => i.Kind < SpeedNative.Kinds && i.Item != 0)
            .Select(i => new SpeedNative.ItemKind
            {
                Item = i.Item, Kind = i.Kind,
                WeaponClass = withClasses && classes.TryGetValue(i.Item, out var c) && c <= SpeedNative.MaxClasses ? c : (byte)0,
            }).ToArray();
        fixed (SpeedNative.ItemKind* p = buf) return t->SetItemKinds(p, (uint)buf.Length);
    }

    private static void OnClasses(ClassesMsg m)
    {
        Interlocked.Increment(ref _received);
        if (IsOwnCopy()) return;
        var classes = m.Classes.Where(c => c.Id is >= 1 and <= SpeedNative.MaxClasses && c.Name.Length > 0)
            .GroupBy(c => c.Id).Select(g => g.First())
            .Select(c => new ActionSpeedClasses.Info(c.Id, c.Name, c.Category, (uint)m.Items.Count(i => i.Class == c.Id))).OrderBy(c => c.Id).ToList();
        var items = new Dictionary<uint, byte>();
        foreach (var (item, klass) in m.Items)
            if (item != 0 && klass is >= 1 and <= SpeedNative.MaxClasses) items[item] = klass;
        _lastItemClasses = items;
        ActionSpeedClasses.SetRemote(classes, items);
        PushItems();
        ComboHandoverState.RepushClasses();
        SpeedLog.Info($"the server sent {classes.Count} weapon classes ({string.Join(", ", classes.Select(c => c.Name))}) for {items.Count} items");
    }

    private static void OnClassRates(ClassRatesMsg m)
    {
        Interlocked.Increment(ref _received);
        if (IsOwnCopy()) return;
        ActionSpeedState.SetRemoteClasses(FromClassMsg(m));
    }

    private static void OnItemRates(ItemRatesMsg m)
    {
        Interlocked.Increment(ref _received);
        if (IsOwnCopy()) return;
        ActionSpeedState.SetRemoteItems(FromItemMsg(m));
    }

    private static void OnComboHandover(ComboHandoverMsg m)
    {
        Interlocked.Increment(ref _received);
        if (IsOwnCopy()) return;
        ComboHandoverState.SetRemote(FromComboMsg(m));
    }

    /// <summary>A disconnect: no catalog or item-class mapping from this server may survive the next join.</summary>
    internal static void ForgetRemote()
    {
        _lastRates = null;
        _lastItems = [];
        _lastItemClasses = new Dictionary<uint, byte>();
        ActionSpeedClasses.SetRemote([], new Dictionary<uint, byte>());
        PushItems();
    }

    /// <summary>Tests: the client's handling of a received message.</summary>
    internal static void Receive(RatesMsg m) => OnRates(m);

    internal static void Receive(ItemsMsg m) => OnItems(m);

    internal static void Receive(ClassesMsg m) => OnClasses(m);

    internal static void Receive(ClassRatesMsg m) => OnClassRates(m);

    internal static void Receive(KindRatesMsg m) => OnKindRates(m);
    internal static void Receive(ItemRatesMsg m) => OnItemRates(m);
    internal static void Receive(ComboHandoverMsg m) => OnComboHandover(m);
}
