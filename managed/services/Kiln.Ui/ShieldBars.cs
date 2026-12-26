// SPDX-License-Identifier: MIT
// Ui.ShieldBars (Kiln.Ui, both sides; since 0.2.0-dev.32.37): shields (absorbs, temporary health) drawn on health bars as a
// segment of their own colour: the local player's own HUD health bar and the over-head bars of other players and creatures
// (kiln.ui.playerbars: set_own_shield, set_shield; docs/kiln/services/player-bars.md "Shields").
//
// Sources: every status with an "absorbs" pool (Kiln.Blocks' StatusControls, on the server world) and mods' own values
// (Ui.ShieldBars.Set), each kept per source and entity. An entity shows the sum of its sources, in the colour of its largest.
//  - The server (dedicated or host) sends what it has to its Kiln clients on the Kiln channel "kiln:shields" v1 (required:
//    false: a vanilla client or an older Kiln just draws none): the changes at most every 3rd step, everything to a client
//    once it is ready, and only entities with a shield (an amount of 0 takes one off). Only the server sends
//    (NetDirection.ToClient), and a client takes them only while joined: no client can set another's shield.
//  - A joined client shows the server's values plus its own mods' (display only, they go nowhere); a host shows its own
//    (it is its server: its copy from the channel is dropped).
//  - kiln-core draws: the local player's total on its HUD health bar, every entity's on its over-head bar. Kiln.Ui pushes
//    the changes on its tick and everything again every second (kiln-core drops its table when a client world starts).
// Bounds: MaxEntities entities on a server and a joined client, KILN_UI_PLAYERBARS_MAX_SHIELDS (512) drawn at once.
namespace Kiln;

public static partial class Ui
{
    /// <summary>Shields (absorbs, temporary health) drawn on health bars: a segment of the shield's own colour right after
    /// the current health, proportional to the remaining pool. A positive pool gets at least two pixels on a measured
    /// bar (1% until the first HUD measurement). When it does not fit before the bar's end it sits at the end and
    /// covers the last of the health. Drawn on the local player's own HUD health bar and on the over-head bars of other
    /// players and creatures. Every status with an <c>absorbs</c> pool shows its pool here by itself (its
    /// <c>absorbs.color</c>, else <see cref="DefaultColor"/>). Since 0.2.0-dev.32.37.</summary>
    /// <remarks>
    /// <para>A mod with shield logic of its own sets the value to show with <see cref="Set"/>: display only, it changes no
    /// damage. On a server (dedicated or host) the values go to every Kiln client; on a joined client they show on that
    /// client only. Values are kept per mod and entity, an entity shows the sum of every mod's and every status's, in the
    /// colour of the largest. A mod's values go when it clears them, unloads or changes worlds, and a player's when the
    /// player leaves: not when a creature dies or despawns, so clear those. At most <see cref="MaxEntities"/> entities keep
    /// one of your mod's shields at a time; a shield past that shows nothing (said once in the log).</para>
    /// <para>Drawing needs a game client whose bars Kiln measured (<see cref="Available"/>, <see cref="OverheadAvailable"/>;
    /// an unknown game build draws none). The game's values are changed only while the game draws a bar and put back right
    /// after.</para>
    /// </remarks>
    public static class ShieldBars
    {
        /// <summary>The shield colour when none is given: a pale ice blue (#AADCFF).</summary>
        public static readonly Color DefaultColor = new(170, 220, 255);

        /// <summary>Entities with a shield a server sends and a joined client keeps at most.</summary>
        public const int MaxEntities = ShieldBarsRuntime.MaxEntities;

        /// <summary>True on a game client that draws shields on the local player's own HUD health bar (the bar's fields
        /// are measured on this game build; capability <c>ui.shield_bars</c>). Any thread.</summary>
        [ClientOnly, AnyThread, CapabilityGuard("ui.shield_bars")]
        public static bool Available => ShieldBarsRuntime.Draws(PlayerBarsNative.ShieldOwn);

        /// <summary>True on a game client that draws shields on over-head health bars (other players, creatures;
        /// capability <c>ui.shield_overhead</c>). Any thread.</summary>
        [ClientOnly, AnyThread, CapabilityGuard("ui.shield_overhead")]
        public static bool OverheadAvailable => ShieldBarsRuntime.Draws(PlayerBarsNative.ShieldOverhead);

        /// <summary>Plain-word reason why <see cref="Available"/> is false; empty when it is true. Any thread.</summary>
        [ClientOnly, AnyThread]
        public static string UnavailableReason => ShieldBarsRuntime.Why();

        /// <summary>Shows a shield of <paramref name="amount"/> health points on <paramref name="entity"/>'s health bars,
        /// in <paramref name="color"/> (null: <see cref="DefaultColor"/>); 0 or less takes your mod's off. Replaces your
        /// mod's earlier value for the entity. Display only. On a server it goes to every Kiln client. A player's
        /// shield stays through death and is cleared on the server when the player leaves (since 0.2.0-dev.33.38). A late call
        /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) shows nothing (since 1.0). Any
        /// thread.</summary>
        /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>.</exception>
        [AnyThread]
        public static void Set(EntityId entity, int amount, Color? color = null)
        {
            if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
            if (!UiModCalls.TryCaller("Ui.ShieldBars.Set", out var mod)) return;
            UiModCalls.RequireAlive(mod);
            UiModCalls.Watch(mod);
            ShieldBarsRuntime.WatchSession();  // the first mod update may precede the new world's first UI tick
            ShieldBarsRuntime.SetSource(ShieldBarsRuntime.SourceOf(mod), mod, entity.Value, amount, (color ?? DefaultColor).Rgba);
        }

        /// <summary>Takes your mod's shield off <paramref name="entity"/> (others' stay). A late call
        /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) takes nothing off, not even Kiln's own
        /// (since 1.0). Any thread.</summary>
        [AnyThread]
        public static void Clear(EntityId entity)
        {
            if (entity.IsNone || !UiModCalls.TryOwner("Ui.ShieldBars.Clear", out var mod)) return;
            ShieldBarsRuntime.SetSource(ShieldBarsRuntime.SourceOf(mod), mod, entity.Value, 0, 0);
        }

        /// <summary>Takes every shield your mod set off. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
        /// takes nothing off, not even Kiln's own (since 1.0). Any thread.</summary>
        [AnyThread]
        public static void ClearAll()
        {
            if (UiModCalls.TryOwner("Ui.ShieldBars.ClearAll", out var mod)) ShieldBarsRuntime.RemoveSource(ShieldBarsRuntime.SourceOf(mod));
        }

        /// <summary>The shield <paramref name="entity"/> shows on this side, in health points (every mod's and status's,
        /// and on a joined client its server's); 0 for none. Any thread.</summary>
        [AnyThread]
        public static int Get(EntityId entity) => ShieldBarsRuntime.TryShown(entity.Value, out var amount, out _) ? amount : 0;

        /// <summary>The shield <paramref name="entity"/> shows on this side and its colour; false for none. Any thread.</summary>
        [AnyThread]
        public static bool TryGet(EntityId entity, out int amount, out Color color)
        {
            var ok = ShieldBarsRuntime.TryShown(entity.Value, out amount, out var rgba);
            color = ok ? Color.FromRgba(rgba) : default;
            return ok;
        }
    }
}

internal static unsafe class ShieldBarsRuntime
{
    public const string ChannelName = "kiln:shields";
    public const string ChannelVersion = "1";
    public const byte WireVersion = 1;
    private const ushort MsgShields = 1;
    private const byte FlagSnapshot = 1;
    internal const int MaxEntities = 4096;
    internal const int MaxDrawn = 512; // KILN_UI_PLAYERBARS_MAX_SHIELDS in kiln_ui_playerbars.h
    private const int HeaderBytes = 4, EntryBytes = 12;
    /// <summary>Steps between full pushes to kiln-core (it drops its table when a client world starts).</summary>
    internal const int RepushSteps = 60;

    internal sealed record ShieldsMsg(byte Version, byte Flags, (uint Entity, int Amount, uint Rgba)[] Shields);

    private sealed class Entry
    {
        public int Amount;
        public uint Rgba;
    }

    private static readonly object Lock = new();
    // Lock: source -> entity -> value. A mod's source is "mod:<id>:<owner>", a status's "status:<tag>".
    private static readonly Dictionary<string, Dictionary<uint, Entry>> Sources = new(StringComparer.Ordinal);

    // Sources whose MaxEntities a shield did not fit into, told in the log once (until the source is cleared).
    private static readonly HashSet<string> FullTold = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, (int Amount, uint Rgba)> Remote = new();   // a joined client: its server's
    private static readonly Dictionary<uint, (int Amount, uint Rgba)> Sent = new();     // a server: what its clients have
    private static readonly Dictionary<uint, (int Amount, uint Rgba)> Pushed = new();   // a client: what kiln-core draws
    private static readonly HashSet<uint> Served = new();                               // a server: peers sent everything
    private static (int Amount, uint Rgba) _pushedOwn;
    private static uint _pushedOwnEntity;
    private static bool _retryOwn;
    private static uint _clientSession;
    private static Dictionary<uint, (int Amount, uint Rgba)> _shown = new();            // what this side shows (Get): ShownNow
    private static bool _dirtyServer, _dirtyClient, _started, _shownStale;
    private static NetChannel? _channel;
    private static IDisposable? _tick;
    private static EventSubscription? _left;

    // ---- seams (tests) ----
    internal static Func<bool> IsServer = static () => Client.IsDedicatedServer || Client.IsHosting;
    internal static Func<bool> IsJoined = static () => Client.IsRemote;
    internal static Func<bool> IsGameClient = static () => Client.IsClient;
    internal static Func<EntityId> LocalPlayer = static () => Client.LocalPlayer;
    internal static Func<uint> ClientSession = static () => Client.ClientWorldSession;

    internal static string SourceOf(ModContext? mod) => mod is null ? "kiln" : $"mod:{mod.Info.Id}:{mod.Owner}";

    internal static string StatusSource(uint tag) => $"status:{tag:x8}";

    /// <summary>Opens the channel and the tick (both sides, at Kiln.Ui's start, before any hello lists the channels).</summary>
    internal static void Start()
    {
        lock (Lock)
        {
            if (_started) return;
            _started = true;
        }
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // the channel and the tick are Kiln's
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            _tick = ServiceTick.Add("kiln shield bars", static (in TickInfo t) => Tick(t.Step));
            if (!Network.Available) return;
            _channel = Network.Channel(ChannelName, ChannelVersion, required: false)
                .Register<ShieldsMsg>(MsgShields, static (m, w) => Encode(w, m), static (ref NetReader r) => Decode(ref r),
                    static (m, _) => OnShields(m), NetDirection.ToClient);
            Network.Disconnected += static peer =>
            {
                lock (Lock)
                {
                    Served.Remove(peer.Id);
                    if (peer.IsServer && Remote.Count > 0)
                    {
                        Remote.Clear();
                        Changed();
                    }
                }
            };
        }
        catch (Exception e)
        {
            // no kiln.net (an older core) or the channel refused: the bars still draw a host's and its mods' shields
            UiEngine.Log(LogLevel.Warn, $"channel {ChannelName}: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    // ---- sources ----

    internal static void SetSource(string source, ModContext? owner, uint entity, int amount, uint rgba)
    {
        if (entity == 0) return;
        if (SetSourceLocked(source, owner, entity, amount, rgba))
            UiEngine.Log(LogLevel.Warn, $"shields of {source}: {MaxEntities} entities have one, the most kept, so this one and later ones " +
                "show nothing; Ui.ShieldBars.Clear the shields of creatures that died or despawned");
    }

    // True: the shield did not fit, the first time for this source.
    private static bool SetSourceLocked(string source, ModContext? owner, uint entity, int amount, uint rgba)
    {
        lock (Lock)
        {
            if (amount <= 0)
            {
                if (Sources.TryGetValue(source, out var had) && had.Remove(entity))
                {
                    if (had.Count == 0) Sources.Remove(source);
                    Changed();
                }
                return false;
            }
            // Retirement can run between the public call's first alive check and this write.
            if (new EntityId(entity).IsPlayer && _left is not { Active: true })
            {
                // Only start the player event pump when somebody actually sets a player shield.
                // The listener serves every source, even after the first mod unloads.
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = null;
                try
                {
                    using var noModFlow = ModAttribution.WithoutModFlow();
                    _left = Events.OnBeforeMods<PlayerLeftEvent>(static e => RemoveEntity(e.Player.Entity.Value));
                }
                finally { ModContext.CurrentMod = outer; }
            }
            UiModCalls.RequireAlive(owner);
            if (!Sources.TryGetValue(source, out var map)) Sources[source] = map = new Dictionary<uint, Entry>();
            if (map.TryGetValue(entity, out var e))
            {
                if (e.Amount == amount && e.Rgba == rgba) return false;
                e.Amount = amount;
                e.Rgba = rgba;
            }
            else
            {
                if (map.Count >= MaxEntities) return FullTold.Add(source);
                map[entity] = new Entry { Amount = amount, Rgba = rgba };
            }
            Changed();
            return false;
        }
    }

    internal static void RemoveSource(string source)
    {
        lock (Lock)
        {
            FullTold.Remove(source);
            if (Sources.Remove(source)) Changed();
        }
    }

    /// <summary>The player left. Clear all local sources before the slot is used again. Death keeps them.</summary>
    internal static void RemoveEntity(uint entity)
    {
        lock (Lock)
        {
            var any = false;
            foreach (var (key, map) in Sources.ToArray())
            {
                any |= map.Remove(entity);
                if (map.Count == 0) Sources.Remove(key);
            }
            if (any) Changed();
        }
    }

    /// <summary>A mod unloads: its shields go.</summary>
    internal static void RemoveOwnedBy(ModContext mod) => RemoveSource(SourceOf(mod));

    // Lock held.
    // The totals are rebuilt when read (ShownNow), not here: a status shield changes on every hit it takes, and a rebuild walks
    // every shielded entity (0.2.0-dev.32.37, hosted-hitches' 5000-holder bench: 20000 hits took 6 s rebuilding on each).
    private static void Changed()
    {
        _dirtyServer = _dirtyClient = true;
        _shownStale = true;
    }

    // Lock held: what this side shows, rebuilt once after any number of changes.
    private static Dictionary<uint, (int Amount, uint Rgba)> ShownNow()
    {
        if (_shownStale)
        {
            _shown = Shown();
            _shownStale = false;
        }
        return _shown;
    }

    // Lock held: the sum per entity of the local sources (and on a joined client its server's), the colour of the largest.
    private static Dictionary<uint, (int Amount, uint Rgba)> Totals(bool withRemote, int limit = int.MaxValue)
    {
        var sum = new Dictionary<uint, (int Amount, uint Rgba, int Largest)>();
        void Add(uint entity, int amount, uint rgba)
        {
            if (amount <= 0) return;
            if (sum.TryGetValue(entity, out var t))
                sum[entity] = ((int)Math.Min((long)t.Amount + amount, int.MaxValue), amount > t.Largest ? rgba : t.Rgba, Math.Max(t.Largest, amount));
            else if (sum.Count < limit)
                sum[entity] = (amount, rgba, amount);
        }
        foreach (var map in Sources.Values)
            foreach (var (entity, e) in map)
                Add(entity, e.Amount, e.Rgba);
        if (withRemote)
            foreach (var (entity, r) in Remote)
                Add(entity, r.Amount, r.Rgba);
        var result = new Dictionary<uint, (int, uint)>(sum.Count);
        foreach (var (entity, t) in sum) result[entity] = (t.Amount, t.Rgba);
        return result;
    }

    // Lock held: what this side shows (a joined client: its server's too).
    private static Dictionary<uint, (int Amount, uint Rgba)> Shown() => Totals(withRemote: SafeJoined());

    private static bool SafeJoined()
    {
        try
        {
            return IsJoined();
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool TryShown(uint entity, out int amount, out uint rgba)
    {
        Dictionary<uint, (int Amount, uint Rgba)> shown;
        lock (Lock) shown = ShownNow();
        if (shown.TryGetValue(entity, out var v))
        {
            amount = v.Amount;
            rgba = v.Rgba;
            return true;
        }
        amount = 0;
        rgba = 0;
        return false;
    }

    // ---- availability (client) ----

    internal static bool Draws(uint which)
    {
        try
        {
            return IsGameClient() && (PlayerBarsRuntime.Shields() & which) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static string Why()
    {
        if (Draws(PlayerBarsNative.ShieldOwn)) return "";
        if (!PlayerBarsRuntime.Available(out var why)) return why;
        return "the health bar's shield fields are not measured on this game build (sigdb feature ui.shield_bars)";
    }

    // ---- the tick (both sides) ----

    internal static void Tick(ulong step)
    {
        bool server, joined, client;
        try
        {
            server = IsServer();
            joined = IsJoined();
            client = IsGameClient();
        }
        catch (Exception)
        {
            return;
        }
        if (client) WatchSession();
        if (server && _channel is { } ch) ServerTick(ch, step);
        if (client && (server || joined)) PushToCore(step);
    }

    // A new client world: the last one's entities go (its server's values, kiln-core's table).
    internal static void WatchSession()
    {
        uint session;
        try
        {
            session = ClientSession();
        }
        catch (Exception)
        {
            return;
        }
        lock (Lock)
        {
            if (session <= _clientSession) return;
            // A loaded mod's entity IDs belong to the previous client world. Status pools belong to the server
            // world and StatusControls ends them independently, even when a host's client starts late.
            if (_clientSession != 0)
                foreach (var source in Sources.Keys.Where(s => !s.StartsWith("status:", StringComparison.Ordinal)).ToArray())
                    Sources.Remove(source);
            _clientSession = session;
            Remote.Clear();
            Pushed.Clear();
            _pushedOwn = default;
            _pushedOwnEntity = 0;
            _retryOwn = false;
            Changed();
        }
    }

    // ---- the server ----

    // Both receivers have a fixed capacity. Free the departing entities' slots before sending any new ones.
    internal static List<(uint Entity, int Amount, uint Rgba)> Changes(
        Dictionary<uint, (int Amount, uint Rgba)> previous, Dictionary<uint, (int Amount, uint Rgba)> now, bool full)
    {
        List<(uint, int, uint)> changes = [];
        foreach (var entity in previous.Keys)
            if (!now.ContainsKey(entity)) changes.Add((entity, 0, 0));
        foreach (var (entity, v) in now)
            if (full || !previous.TryGetValue(entity, out var had) || had != v) changes.Add((entity, v.Amount, v.Rgba));
        return changes;
    }

    private static void ServerTick(NetChannel ch, ulong step)
    {
        if (step % 25 == 11) ServeNewPeers(ch);
        if (step % 3 != 0) return;
        List<(uint, int, uint)> changes;
        lock (Lock)
        {
            if (!_dirtyServer && step % 300 != 0) return;
            _dirtyServer = false;
            var now = Totals(withRemote: false, limit: MaxEntities);
            changes = Changes(Sent, now, full: false);
            if (changes.Count == 0) return;
            Sent.Clear();
            foreach (var (entity, v) in now) Sent[entity] = v;
        }
        try
        {
            var expected = Network.Peers.Count(p => p.State == NetPeerState.Ready && p.HasChannel(ChannelName));
            if (expected == 0) return;
            foreach (var part in MessagesFor(changes.ToArray(), 0, ch.MaxMessageBytes))
                if (ch.SendToAll(part) < expected)
                {
                    // At least one client missed an update. Send a fresh snapshot at the next peer check.
                    lock (Lock) Served.Clear();
                    break;
                }
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NetFormatException)
        {
            lock (Lock) Served.Clear();
            UiEngine.Log(LogLevel.Warn, $"{ChannelName}: sending shields failed: {e.Message}");
        }
    }

    private static void ServeNewPeers(NetChannel ch)
    {
        IReadOnlyList<NetPeer> peers;
        try
        {
            peers = Network.Peers;
        }
        catch (Exception)
        {
            return;
        }
        (uint, int, uint)[] all;
        List<NetPeer> due = [];
        lock (Lock)
        {
            Served.IntersectWith(peers.Select(p => p.Id));
            foreach (var p in peers)
                if (p.State == NetPeerState.Ready && p.HasChannel(ChannelName) && !Served.Contains(p.Id)) due.Add(p);
            if (due.Count == 0) return;
            all = Sent.Select(x => (x.Key, x.Value.Amount, x.Value.Rgba)).ToArray();
        }
        foreach (var peer in due)
            try
            {
                if (MessagesFor(all, FlagSnapshot, ch.MaxMessageBytes).All(part => ch.SendTo(peer, part)))
                    lock (Lock) Served.Add(peer.Id);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or NetFormatException)
            {
                UiEngine.Log(LogLevel.Warn, $"{ChannelName}: sending shields to {peer.Name} failed: {e.Message}");
            }
    }

    /// <summary><paramref name="shields"/> as messages that each fit <paramref name="maxMessageBytes"/>; a snapshot's first
    /// part carries <paramref name="flags"/> (the client starts over), the others none. An empty snapshot is one message.</summary>
    internal static IEnumerable<ShieldsMsg> MessagesFor((uint, int, uint)[] shields, byte flags, int maxMessageBytes)
    {
        var per = Math.Clamp((maxMessageBytes - HeaderBytes) / EntryBytes, 1, MaxEntities);
        if (shields.Length <= per)
        {
            yield return new ShieldsMsg(WireVersion, flags, shields);
            yield break;
        }
        for (var i = 0; i < shields.Length; i += per)
            yield return new ShieldsMsg(WireVersion, i == 0 ? flags : (byte)0, shields[i..Math.Min(shields.Length, i + per)]);
    }

    // ---- the wire ----

    internal static void Encode(NetWriter w, ShieldsMsg m)
    {
        w.Byte(m.Version).Byte(m.Flags);
        w.UInt16((ushort)m.Shields.Length);
        foreach (var (e, a, c) in m.Shields) w.UInt32(e).Int32(a).UInt32(c);
    }

    internal static ShieldsMsg Decode(ref NetReader r)
    {
        var version = r.Byte();
        if (version != WireVersion) throw new NetFormatException($"{ChannelName}: version {version}, this Kiln reads {WireVersion}");
        var flags = r.Byte();
        int n = r.UInt16();
        if (n > MaxEntities) throw new NetFormatException($"{ChannelName}: {n} shields (at most {MaxEntities})");
        var shields = new (uint, int, uint)[n];
        for (var i = 0; i < n; i++)
        {
            var e = r.UInt32();
            var a = r.Int32();
            var c = r.UInt32();
            shields[i] = (e, a, c);
        }
        return new ShieldsMsg(version, flags, shields);
    }

    // ---- the client ----

    internal static void OnShields(ShieldsMsg m)
    {
        if (!SafeJoined()) return;  // a host's own copy: it shows its own values
        WatchSession(); // the network pump can deliver the first snapshot before the new world's first UI tick
        lock (Lock)
        {
            if ((m.Flags & FlagSnapshot) != 0) Remote.Clear();
            foreach (var (entity, amount, rgba) in m.Shields)
            {
                if (entity == 0) continue;
                if (amount <= 0) Remote.Remove(entity);
                else if (Remote.Count < MaxEntities || Remote.ContainsKey(entity)) Remote[entity] = (amount, rgba);
            }
            Changed();
        }
    }

    // What this client shows to kiln-core: the changes now, everything every RepushSteps steps.
    private static void PushToCore(ulong step)
    {
        lock (Lock)
            if (ShownNow().Count == 0 && Pushed.Count == 0 && _pushedOwn.Amount == 0 && !_retryOwn) return;  // nothing shown: kiln-core's hooks stay out
        var t = PlayerBarsRuntime.ShieldTable(out var ownReady);
        if (t == null) return;
        uint me;
        try
        {
            me = ownReady ? LocalPlayer().Value : 0;
        }
        catch (Exception)
        {
            me = 0;
        }
        Push(step, me, t, ownReady);
    }

    internal static void Push(ulong step, uint me, PlayerBarsNative.Table* t, bool ownReady = true)
    {
        var full = step % RepushSteps == 0;
        List<(uint Entity, int Amount, uint Rgba)> sets;
        (int Amount, uint Rgba) own;
        lock (Lock)
        {
            if (!_dirtyClient && !_retryOwn && !full && me == _pushedOwnEntity) return;
            _dirtyClient = false;
            var shown = ShownNow();
            var overhead = shown.Count <= MaxDrawn ? shown : shown.Take(MaxDrawn).ToDictionary();
            sets = Changes(Pushed, overhead, full);
            own = me != 0 && shown.TryGetValue(me, out var mine) ? mine : default;
            if (!ownReady || (!full && !_retryOwn && own == _pushedOwn && me == _pushedOwnEntity)) own = (-1, 0);
        }
        if (sets.Count != 0)
        {
            // Only acknowledge accepted writes. A failed write must be retried even without another source change.
            var failed = false;
            for (var i = 0; i < sets.Count; i++)
            {
                var (entity, amount, rgba) = sets[i];
                if (t->SetShield(entity, amount, rgba) == PlayerBarsNative.Ok) continue;
                sets[i] = (entity, -1, 0);
                failed = true;
            }
            lock (Lock)
            {
                _dirtyClient |= failed;
                foreach (var (entity, amount, rgba) in sets)
                    if (amount > 0) Pushed[entity] = (amount, rgba);
                    else if (amount == 0) Pushed.Remove(entity);
                    // A failed refresh invalidates the value, but keep the slot so a subsequent clear still reaches it.
                    else if (Pushed.ContainsKey(entity)) Pushed[entity] = default;
            }
        }
        if (own.Amount < 0) return;
        var accepted = t->SetOwnShield(own.Amount, own.Rgba) == PlayerBarsNative.Ok;
        lock (Lock)
        {
            // Retry even a failed clear or refresh. The next tick uses the latest pool and player.
            _retryOwn = !accepted;
            if (!accepted) return;
            _pushedOwn = own;
            _pushedOwnEntity = me;
        }
    }

    /// <summary>Tests only.</summary>
    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Sources.Clear();
            FullTold.Clear();
            Remote.Clear();
            Sent.Clear();
            Pushed.Clear();
            Served.Clear();
            _shown = new Dictionary<uint, (int, uint)>();
            _shownStale = false;
            _pushedOwn = default;
            _pushedOwnEntity = 0;
            _retryOwn = false;
            _clientSession = 0;
            _dirtyServer = _dirtyClient = false;
            _started = false;
            _channel = null;
            _tick?.Dispose();
            _tick = null;
            _left?.Dispose();
            _left = null;
        }
    }
}
