// SPDX-License-Identifier: MIT
// Kiln.Network's protocol engine: handshake, mod sync, channel tables, fragmentation, limits (docs/kiln/network.md).
// Server role state is touched on the server tick thread only; client role state on the client's main thread only
// (in a hosted world both run in one process, on their own threads). The registry (channels, properties) takes Lock.
namespace Kiln;

internal static partial class NetEngine
{
    internal static readonly object Lock = new();

    internal readonly record struct Encoded(ushort Message, byte[] Body);

    private static readonly List<NetChannel> Open_ = new();
    private static ushort _nextChannelId = 1;
    private static readonly Dictionary<string, (Func<string> Provider, ModContext? Owner)> Properties = new(StringComparer.Ordinal);
    private static NetworkConfig _config = new();
    private static string? _configError;
    private static int _started;
    private static IDisposable? _serverTick;
    private static bool _clientTickHooked;
    private static long _framesIn, _framesOut, _badFrames;

    // server role (tick thread; snapshots under Lock)
    private static readonly Dictionary<uint, NetPeer> Server = new();
    private static NetPeer[] _serverSnapshot = [];

    // client role (main thread)
    private static volatile NetPeer? _link;
    private static volatile List<Wire.ChannelEntry> _serverTable = [];
    private static NetServerAdvert? _serverAdvert;

    internal static readonly OwnedHandlers<Action<NetPeer>> ServerReadyHandlers = new();
    internal static readonly OwnedHandlers<Action<string, IReadOnlyList<string>>> RejectedHandlers = new();
    internal static readonly OwnedHandlers<Action<NetPeer>> ServerVanillaHandlers = new();
    internal static readonly OwnedHandlers<Action<NetPeer>> DisconnectedHandlers = new();

    static NetEngine()
    {
        ReloadConfig();
        NetModCalls.OnRetire(mod =>
        {
            List<NetChannel> gone;
            lock (Lock)
            {
                gone = [];
                foreach (var c in Open_)
                {
                    if (ReferenceEquals(c.Owner, mod))
                    {
                        // one that other mods share goes on as the next one's (Open)
                        var next = c.Sharers.Find(m => !m.Gone && !ReferenceEquals(m, mod));
                        if (next is null)
                        {
                            gone.Add(c);
                            continue;
                        }
                        c.Owner = next;
                    }
                    c.Forget(mod);
                }
                foreach (var k in Properties.Where(kv => ReferenceEquals(kv.Value.Owner, mod)).Select(kv => kv.Key).ToList()) Properties.Remove(k);
                ReplaySyncRequests.Remove(mod);  // its replay sync request goes with it (review-j3c)
            }
            foreach (var c in gone) Close(c);
        });
    }

    public static NetworkConfig Config => _config;
    /// <summary>Effect replay sync (ReplayGate): network.json's replaySync, or a mod's Network.ReplaySync. Each mod's request is its own
    /// (review-j3c): a mod setting false takes back only its own, and a mod's request goes when it unloads.</summary>
    private static readonly HashSet<object> ReplaySyncRequests = new(ReferenceEqualityComparer.Instance);
    private static readonly object KilnItself = new();  // a request from code that is no mod's
    internal static bool ReplaySyncByMod { get { lock (Lock) return ReplaySyncRequests.Count > 0; } }
    internal static bool ReplaySyncOn => ReplaySyncByMod || _config.ReplaySync;
    internal static void RequestReplaySync(bool on)
    {
        // a late call (code of a mod that already unloaded) neither asks nor takes back: its request went at its unload, and
        // with no mod on the thread it would have been Kiln's own request, which nothing takes back
        if (!NetModCalls.TryCaller("Network.ReplaySync", out var caller)) return;
        var key = (object?)caller ?? KilnItself;
        if (!on)
        {
            lock (Lock) ReplaySyncRequests.Remove(key);
            return;
        }
        NetModCalls.Register(caller, () => { lock (Lock) ReplaySyncRequests.Add(key); }, () => { lock (Lock) ReplaySyncRequests.Remove(key); });
    }
    public static NetPeer? ServerLink => _link;
    public static NetServerAdvert? ServerAdvert => _serverAdvert;
    public static string? ConfigError => _configError;

    /// <summary>What this server advertises (before the per-frame truncation).</summary>
    public static NetServerAdvert Advertised()
    {
        var req = NetAdvertise.Required;
        return new NetServerAdvert(NetAdvertise.ServerId(_config), NetAdvertise.ServerName(_config), Game.KilnVersion,
            _config.Modpack, req, req.Count, false, !NetAdvertise.RequiredReady);
    }

    public static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "net: " + text);
    public static void LogError(string text) => Log(LogLevel.Error, text);
    /// <summary>A line with a peer's own texts in it (its name, version, mods, keys): one line whatever they hold.</summary>
    private static void LogPeer(LogLevel level, string text) => Log(level, Wire.Loggable(text, 8192));

    public static void ReloadConfig()
    {
        _config = NetworkConfig.Load(out _configError);
        if (_configError != null) Log(LogLevel.Warn, $"config: {_configError} (using defaults)");
        NetAdvertise.Reset();
    }

    /// <summary>Subscribes to kiln.net and starts the periodic work. Idempotent; runs at Kiln.Network's autostart or
    /// the first use.</summary>
    public static void EnsureStarted()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
        if (!NetNative.Subscribe())
        {
            Log(LogLevel.Warn, "kiln.net is unavailable on this build: mod channels stay local");
            return;
        }
        try
        {
            _serverTick = ServiceTick.Add("kiln.network", ServerTick);
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"no service tick: {e.Message}");
        }
        TryHookClientTick();
        TryHookUiFrame();  // the HELLO goes out while the client world does not step yet (held at the join)
        NetAdmission.Start();  // the gate holds until the first server tick knows the mod list (VanillaGate.GateMode)
        var s = NetNative.ReadStatus();
        Log(LogLevel.Info, $"Kiln.Network {Wire.Protocol} on kiln.net: roles {(s?.Roles ?? 0)}, channel {s?.Channel}, max frame {s?.MaxFrame}, " +
                           $"policy {_config.ModSync}/{_config.VersionMatch}{(_config.RequireKiln ? ", Kiln required" : "")}");
    }

    private static void TryHookClientTick()
    {
        if (_clientTickHooked) return;
        try
        {
            if (!Kiln.Client.Available || !Kiln.Client.IsClient) return;
            var prev = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's own handler, not a mod's
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                Kiln.Client.Tick += ClientTick;
            }
            finally
            {
                ModContext.CurrentMod = prev;
            }
            _clientTickHooked = true;
        }
        catch (Exception)
        {
            // Kiln.Client absent (old host): the client role then runs its timers on frames only
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Registry

    /// <summary>Tests: runs between Open's caller check and its watch of the mod (the window an unload or a boot's end can
    /// fall into).</summary>
    internal static Action<ModContext?>? OpenRaceForTests;

    // The answer to a late Open. The dead instance (Alive false) keeps the throw it always had, also when it went gone during
    // the call (before 1.0 Open threw then as well). Any other late shape (no mod on the thread under a gone mod's flow, or a
    // boot author's code after its OnBoot returned) gets a channel that is closed already, as the mod's channels were closed
    // at its unload: nothing is opened, sent or announced, nothing the mod registers on it is kept, and nothing throws. Before
    // 1.0 the first opened the channel as Kiln's own, which nothing closes, and the second as the boot author's.
    private static NetChannel LateChannel(ModContext? owner, string name, string version, bool required, int maxMessageBytes, bool log = false)
    {
        if (log) ModContext.LateCall("Network.Channel", owner);
        // the retired instance's own call; never on a thread of the mod's that was still inside the call when it unloaded
        if (owner is { Alive: false } && !ModContext.FiledAsKilns(owner)) throw new ObjectDisposedException(owner.Info.Id);
        var limit = maxMessageBytes > 0 ? Math.Min(maxMessageBytes, _config.MaxMessageBytes) : _config.MaxMessageBytes;
        return new NetChannel(name, version, required, null, limit) { Closed = true };
    }

    /// <param name="name">The channel's name.</param>
    /// <param name="version">Its version.</param>
    /// <param name="required">A client lacking it counts as lacking the mod.</param>
    /// <param name="maxMessageBytes">The most bytes of one message (0: the config's).</param>
    /// <param name="calling">The code that opens it: a Kiln service's own channel is Kiln's whatever mod's thread the service
    /// starts on (<see cref="ModContext.IsKilnsOwn"/>). It names no mod: a channel opened off the tick is the mod's whose
    /// thread it is, as on the tick, also when a library's code opens it.</param>
    public static NetChannel Open(string name, string version, bool required, int maxMessageBytes, System.Reflection.Assembly? calling = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        // In bytes, as the handshake's reader counts them. The channel opens all the same (it works in this process: single player, the
        // hosting player's own game); announced, it would cost every peer the whole handshake, so only it stays out.
        int nameBytes = System.Text.Encoding.UTF8.GetByteCount(name), versionBytes = System.Text.Encoding.UTF8.GetByteCount(version);
        var localOnly = nameBytes > Wire.MaxChannelNameBytes || versionBytes > Wire.MaxChannelVersionBytes;
        // A late call (code of a mod that already unloaded): see LateChannel
        ModContext? owner = null;
        if (!ModContext.IsKilnsOwn(calling) && !NetModCalls.TryCaller("Network.Channel", out owner))
            return LateChannel(owner, name, version, required, maxMessageBytes);
        var filedAsKilns = ModContext.FiledAsKilns(owner);
        OpenRaceForTests?.Invoke(owner);
        EnsureStarted();
        // it went gone since (logged once): as a late call
        if (!NetModCalls.Watch(owner)) return LateChannel(owner, name, version, required, maxMessageBytes, log: true);
        NetChannel ch;
        lock (Lock)
        {
            if (owner is { Gone: true }) return LateChannel(owner, name, version, required, maxMessageBytes, log: true);
            var existing = Open_.FirstOrDefault(c => c.Name == name);
            if (existing != null)
            {
                if (existing.Version == version && ReferenceEquals(existing.Owner, owner)) return existing;
                // Kiln's own calls and the ones 33.x filed as Kiln's (a live mod's, with no mod on the thread) were one owner
                // there and got the same channel: they still do (on the mod's own thread an exception nobody catches ends the
                // game). It closes with the last mod that shares it, never when Kiln opened it too.
                if (existing.Version == version && (owner is null || filedAsKilns) && (existing.Owner is null || existing.FiledAsKilns))
                {
                    var sharer = owner is null ? existing.Owner : owner;
                    if (sharer is not null && !existing.Sharers.Contains(sharer)) existing.Sharers.Add(sharer);
                    if (owner is null) existing.Owner = null;
                    return existing;
                }
                throw new InvalidOperationException($"channel {name} is already open (by {existing.Owner?.Info.Id ?? "kiln"}, v{existing.Version})");
            }
            var limit = maxMessageBytes > 0 ? Math.Min(maxMessageBytes, _config.MaxMessageBytes) : _config.MaxMessageBytes;
            ch = new NetChannel(name, version, required, owner, limit) { ServerId = _nextChannelId++, FiledAsKilns = filedAsKilns, LocalOnly = localOnly };
            Open_.Add(ch);
        }
        Log(LogLevel.Info, $"channel {name} v{version} open (id {ch.ServerId}, {owner?.Info.Id ?? "kiln"})");
        if (localOnly)
            HandshakeFit.Warn("channel " + name + "\n" + version, $"channel \"{Wire.Loggable(name, 64)}\" ({owner?.Info.Id ?? "kiln"}) works only inside this game: its " +
                (nameBytes > Wire.MaxChannelNameBytes ? $"name is {nameBytes} bytes, over the {Wire.MaxChannelNameBytes}" : $"version is {versionBytes} bytes, over the {Wire.MaxChannelVersionBytes}") +
                "-byte limit of the handshake, so no other game or server learns of it. Its mod needs a shorter one");
        OnChannelsChanged();
        return ch;
    }

    public static void Close(NetChannel ch)
    {
        lock (Lock)
        {
            if (ch.Closed) return;
            ch.Closed = true;
            Open_.Remove(ch);
        }
        NetChannelReady.Closed(ch);
        Log(LogLevel.Info, $"channel {ch.Name} closed");
        OnChannelsChanged();
    }

    public static IReadOnlyList<NetChannel> AllChannels()
    {
        lock (Lock) return Open_.ToArray();
    }

    /// <summary>The channels a handshake names (all but <see cref="NetChannel.LocalOnly"/> ones).</summary>
    private static List<NetChannel> Announced()
    {
        lock (Lock) return Open_.Where(c => !c.LocalOnly).ToList();
    }

    internal static NetChannel? ByName(string name)
    {
        lock (Lock) return Open_.FirstOrDefault(c => c.Name == name);
    }

    private static NetChannel? ByServerId(ushort id)
    {
        lock (Lock) return Open_.FirstOrDefault(c => c.ServerId == id);
    }

    public static void SetProperty(string key, Func<string> provider, System.Reflection.Assembly? calling = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(provider);
        // A late call (code of a mod that already unloaded: its thread, a timer, an await) sets nothing: with no mod on the
        // thread it used to be kept as Kiln's own key, its provider (the mod's code) run in every handshake and never removed.
        // A live mod's set from its own thread, a timer or an await is the mod's (its provider, its calling code or its flow;
        // R6, the handshake review's F3): its unload removes the key, as for a set on the tick.
        if (!NetModCalls.TryCaller("Network.SetHandshakeProperty", out var owner, calling, provider)) return;
        NetModCalls.Register(owner,
            () => { lock (Lock) Properties[key] = (provider, owner); },
            () =>
            {
                lock (Lock)
                    if (Properties.TryGetValue(key, out var kept) && ReferenceEquals(kept.Owner, owner) && kept.Provider == provider) Properties.Remove(key);
            });
    }

    /// <summary>The provider <see cref="SetProperty"/> keeps for <paramref name="key"/> and who set it (a null owner: Kiln's own
    /// code), or null when none: the one <see cref="PropertyValues"/> runs for that key (Network.HandshakeProperty, since 1.0).</summary>
    public static (Func<string> Provider, ModContext? Owner)? PropertyOf(string key)
    {
        lock (Lock) return Properties.TryGetValue(key, out var p) ? p : null;
    }

    /// <summary>A mod set this property (<see cref="SetProperty"/>); every other one is Kiln's own, also one a Kiln service sets while a
    /// mod's code runs on the thread.</summary>
    internal static bool IsModProperty(string key)
    {
        if (key.StartsWith("kiln.", StringComparison.Ordinal)) return false;
        lock (Lock) return Properties.TryGetValue(key, out var p) && p.Owner is not null && !ModAttribution.IsKilnService(p.Provider);
    }

    /// <summary>The handshake properties of one frame.</summary>
    private static Dictionary<string, string> PropertyValues(bool hello = false)
    {
        var forms = PropertyForms(hello);
        HandshakeNotes.Run(forms.Notes);
        return forms.Framed;
    }

    /// <summary>The handshake properties in both forms, each provider asked once. What the framed form leaves out is said only if it
    /// goes (<see cref="HandshakeForms.Notes"/>).</summary>
    private static HandshakeForms PropertyForms(bool hello = false)
    {
        KeyValuePair<string, (Func<string> Provider, ModContext? Owner)>[] list;
        lock (Lock) list = Properties.ToArray();
        var forms = new HandshakeForms();
        foreach (var (k, (f, _)) in list)
        {
            try { forms[k] = f() ?? ""; }
            catch (Exception e) { Log(LogLevel.Warn, $"handshake property {k} threw: {e.Message}"); }
        }
        HandshakeNotes.Hold(forms.Notes, () =>
        {
            WorldTablesGate.Add(forms);
            PlayerGraphGate.Add(forms);
            foreach (var (k, v) in VillagerGraphGate.Properties()) forms[k] = v;
            NpcBodyGate.Add(forms);
            NetHandshakeChecks.Add(forms);  // other services' (kiln#236: the skill tree's layout)
            BootGate.Add(forms, hello);  // nothing without a boot generation
            if (hello && PlayerLanguage.Client() is { } language) forms[PlayerLanguage.Key] = language;  // Players.LanguageOf on the server (0.2.0-dev.33.23)
            if (hello && NetLibrarySession.Reserved is { } libraries)
            {
                libraries.DeclareClient(forms.Framed);
                if (forms.Framed.TryGetValue(LibraryProtocol.Property, out var declared)) forms.Whole[LibraryProtocol.Property] = declared;
                else forms.Whole.Remove(LibraryProtocol.Property);
            }
            // no value in the framed form that a reader of one frame refuses: it would lose the whole handshake
            return HandshakeFit.Sendable(forms.Framed);
        });
        return forms;
    }

    private static List<Wire.ChannelEntry> ChannelTable() =>
        Announced().Select(c => new Wire.ChannelEntry(c.ServerId, c.Name, c.Version, c.Required)).ToList();

    /// <summary>Currently loaded server-visible mods (<c>side: both</c>) for one consistent handshake evaluation.</summary>
    private static List<ModEntry> LoadedServerModEntries()
    {
        try
        {
            return Mods.All.Where(m => m.IsLoaded && m.Side == ModSide.Both).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static Wire.ModEntry WireMod(ModEntry m) => new(Wire.WireField(m.Id), Wire.WireField(m.Version), m.Side);

    /// <summary>Mods this side reports: loaded mods with side both (and client mods, from a client).</summary>
    private static List<Wire.ModEntry> LocalMods(bool client)
    {
        try
        {
            return Mods.All.Where(m => m.IsLoaded && (m.Side == ModSide.Both || (client && m.Side == ModSide.Client)))
                .Select(WireMod).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    // A native capability may become ready only after the joined world's first steps. Reuse the existing HELLO update;
    // the server's ready-peer path refreshes Properties without admitting or reconnecting the peer again.
    internal static void RefreshHandshake()
    {
        if (_link is { State: NetPeerState.Ready } link) UpdateHello(link);
    }

    private static void OnChannelsChanged()
    {
        // Server role: tell Ready clients (on the tick thread; from elsewhere the next server tick does it).
        if (Game.IsTickThread) BroadcastChannelTable();
        else lock (Lock) _tableDirty = true;
        // Client role: tell the server which channels we have now. In a world this game hosts, a channel it opened reaches its own
        // server at once (RemapClientChannels), which knows it before any message on it (ServerFrame).
        if (_link is { State: NetPeerState.Ready } link)
        {
            UpdateHello(link);  // first: until the server has it, the new channel is held back (RemapClientChannels)
            var added = RemapClientChannels(link);
            NetChannelReady.Later(link, added);  // at the next client tick: the opener adds its Ready handler first
        }
    }

    private static volatile bool _tableDirty;

    private static void BroadcastChannelTable()
    {
        lock (Lock) _tableDirty = false;
        var (table, frame) = TableFrame();
        foreach (var p in ServerPeers())
        {
            // while a WELCOME or a table is on its way in parts, the newer table follows it
            if (p.Parts.TableOpen) p.Parts.TableQueued = true;
            if (p.State != NetPeerState.Ready) continue;
            if (!p.Parts.TableOpen) SendTable(p, table, frame);
            NetChannelReady.Later(p, RemapServerChannels(p));  // at the next server tick (this may run inside Network.Channel)
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Transport events

    public static void OnPeer(uint peer, bool up)
    {
        if (peer == NetNative.PeerServer)
        {
            OnClientSide();
            NetLibrarySession.Reserved?.CloseClient();
            if (up)
            {
                _link = new NetPeer(peer)
                {
                    State = NetPeerState.Connecting, Name = "server", NextHelloAt = DateTime.UtcNow.AddSeconds(1),
                };
                Log(LogLevel.Info, "connected to a server: Kiln handshake in 1 s");
            }
            else if (_link is { } old)
            {
                old.State = NetPeerState.Closed;
                _link = null;
                _serverTable = [];
                Log(LogLevel.Info, "server connection closed");
                DisconnectedHandlers.Raise(h => h(old), "Network.Disconnected");
            }
            return;
        }
        if (up)
        {
            if (NetLibrarySession.Reserved is not null && ServerPeers().Any(p => p.Id == peer))
                OnPeer(peer, false); // detach the old connection even if its leave notification was lost
            var p = new NetPeer(peer) { State = NetPeerState.Connecting };
            RefreshInfo(p);
            lock (Lock)
            {
                Server[peer] = p;
                _serverSnapshot = Server.Values.ToArray();
            }
        }
        else
        {
            NetPeer? p;
            lock (Lock)
            {
                Server.Remove(peer, out p);
                _serverSnapshot = Server.Values.ToArray();
            }
            if (p is null) return;
            var was = p.State;
            p.State = NetPeerState.Closed;
            if (!p.StandsIn) EndStandIns(p.Player);   // the player's own connection ended: no lab peer speaks for that id any more
            NetAdmission.PeerLeft(p);
            if (p.Kick is not null) PlayerGate.Kicked(p, NetNative.Ok);  // it left on Kiln's refusal before the login failure
            LogPeer(LogLevel.Info, $"peer {p.Name} (0x{peer:x}) left ({was})");
            if (Events.HasSubscribers<NetPeerLeftEvent>()) Events.Post(new NetPeerLeftEvent(p));
        }
    }

    public static void OnFrame(uint peer, ReadOnlySpan<byte> frame)
    {
        Interlocked.Increment(ref _framesIn);
        NetPeer? p = null;
        if (peer == NetNative.PeerServer)
        {
            if (_link is { } link) Interlocked.Increment(ref link.FramesInCount);
        }
        else
        {
            lock (Lock) Server.TryGetValue(peer, out p);
            if (p is not null) Interlocked.Increment(ref p.FramesInCount);  // every channel-12 frame: only Kiln writes them
        }
        if (!Wire.TryHeader(frame, out var type))
        {
            Interlocked.Increment(ref _badFrames);
            return;
        }
        if (peer == NetNative.PeerServer)
        {
            OnClientSide();
            ClientFrame(type, frame);
            return;
        }
        if (p is null) return;
        ServerFrame(p, type, frame);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Server role

    internal static IReadOnlyList<NetPeer> ServerPeers()
    {
        lock (Lock) return _serverSnapshot;
    }

    internal static NetPeer? PeerOfPlayer(EntityId player)
    {
        if (player.IsNone) return null;
        NetPeer? found = null;
        foreach (var p in ServerPeers())
            if (p.Player == player)
            {
                if (p.StandsIn) return p;   // a lab peer standing in for the player's game (LabStandIn) is its peer
                found ??= p;
            }
        return found;
    }

    /// <summary>Network.LabStandIn: a lab peer stands in for a player's game (none: it stops). Tick thread.</summary>
    internal static void StandIn(NetPeer lab, EntityId player)
    {
        if (!lab.IsLab) throw new ArgumentException($"only a lab peer (kiln.net's lab transport) can stand in for a player, not 0x{lab.Id:x} ('{lab.Name}')", nameof(lab));
        if (!player.IsNone && !player.IsPlayer) throw new ArgumentException($"entity {player} is not a player", nameof(player));
        lock (Lock)
        {
            if (!Server.TryGetValue(lab.Id, out var known) || !ReferenceEquals(known, lab) || lab.State != NetPeerState.Ready)
                throw new InvalidOperationException($"lab peer 0x{lab.Id:x} is not connected with its handshake done");
            if (!player.IsNone)
                foreach (var p in Server.Values)
                    if (!ReferenceEquals(p, lab) && p.StandsIn && p.Player == player)
                        throw new InvalidOperationException($"lab peer 0x{p.Id:x} stands in for player {player} already");
            lab.Player = player;
            lab.StandsIn = !player.IsNone;
        }
        Log(LogLevel.Info, player.IsNone ? $"lab peer {lab.Name} (0x{lab.Id:x}) stands in for no player" : $"lab peer {lab.Name} (0x{lab.Id:x}) stands in for player {player}");
    }

    // Network.LabStandIn ends with the stood-in player's own connection: the game gives that entity id to the next player
    // who joins, and a lab peer must never speak for them
    private static void EndStandIns(EntityId player)
    {
        if (player.IsNone) return;
        List<NetPeer> ended = [];
        lock (Lock)
            foreach (var q in Server.Values)
                if (q.StandsIn && q.Player == player)
                {
                    q.Player = EntityId.None;
                    q.StandsIn = false;
                    ended.Add(q);
                }
        foreach (var q in ended) Log(LogLevel.Info, $"lab peer {q.Name} (0x{q.Id:x}) stands in for no player: player {player}'s own connection ended");
    }

    internal static void RefreshInfo(NetPeer p)
    {
        if (NetNative.Info(p.Id) is not { } i) return;
        var name = i.NameString();
        if (name.Length > 0) p.Name = name;
        if ((i.Flags & NetNative.PeerHeld) != 0) p.HeldSince ??= DateTime.UtcNow;
        else p.HeldSince = null;
        if ((i.Flags & NetNative.PeerBlocked) != 0) p.BlockedSince ??= DateTime.UtcNow;
        else p.BlockedSince = null;
        p.Ending = (i.Flags & NetNative.PeerEnding) != 0;
        if ((i.Flags & NetNative.PeerHasPlayer) != 0)
        {
            p.Player = p.HeldSince != null ? EntityId.None : new EntityId(i.Entity);
            p.AccountId = i.Account;
            if (i.RecordState == 3) p.InGameSince ??= DateTime.UtcNow;
        }
    }

    private static bool TakeTokens(NetPeer p, int bytes)
    {
        var now = DateTime.UtcNow;
        var dt = (now - p.TokensAt).TotalSeconds;
        p.TokensAt = now;
        var c = _config;
        p.TokensMsgs = Math.Min(c.MessagesPerSecond * 2, (p.MessagesIn == 0 && p.TokensMsgs == 0 ? c.MessagesPerSecond * 2 : p.TokensMsgs) + dt * c.MessagesPerSecond);
        p.TokensBytes = Math.Min(c.BytesPerSecond * 2, (p.BytesIn == 0 && p.TokensBytes == 0 ? c.BytesPerSecond * 2 : p.TokensBytes) + dt * c.BytesPerSecond);
        if (p.TokensMsgs < 1 || p.TokensBytes < bytes) return false;
        p.TokensMsgs -= 1;
        p.TokensBytes -= bytes;
        return true;
    }

    // A HELLO the server cannot read leaves that player without Kiln: said once per connection, in those words.
    private static void BadHello(NetPeer p, string why)
    {
        CountDrop(p, "bad hello: " + why, log: false);
        if (p.BadHelloLogged) return;
        p.BadHelloLogged = true;
        RefreshInfo(p);  // the player's name
        LogPeer(LogLevel.Warn, $"peer {p.Name} (0x{p.Id:x}): its Kiln handshake cannot be read ({why}): " + (p.State == NetPeerState.Ready
            ? "this update is ignored, and what it announced before stays"
            : "Kiln and its mods stay off for this player (no channel reaches them)"));
    }

    // Once per connection: a property of the peer's that is over the reader's limit, which the rest of the handshake goes without.
    private static void SayLeftOut(NetPeer p, string whose, IReadOnlyList<Wire.LeftOutProperty> leftOut)
    {
        if (leftOut.Count == 0 || p.LeftOutLogged) return;
        p.LeftOutLogged = true;
        LogPeer(LogLevel.Warn, $"{whose} handshake propert{(leftOut.Count == 1 ? "y" : "ies")} over the size limit, left out (read as not sent): " +
            string.Join(", ", leftOut.Take(4).Select(x => $"{Wire.Cut(x.Key, 64)} ({x.Bytes} bytes)")) + (leftOut.Count > 4 ? $" and {leftOut.Count - 4} more" : ""));
    }

    private static void CountDrop(NetPeer p, string why, bool log = true)
    {
        p.Dropped++;
        var now = DateTime.UtcNow;
        p.RecentDrops.Enqueue(now);
        while (p.RecentDrops.Count > 0 && (now - p.RecentDrops.Peek()).TotalSeconds > 10) p.RecentDrops.Dequeue();
        if (log && (p.Dropped == 1 || p.Dropped % 1000 == 0)) LogPeer(LogLevel.Warn, $"peer {p.Name}: dropped frame ({why}); {p.Dropped} dropped so far");
        if (_config.FloodKickDrops > 0 && p.RecentDrops.Count >= _config.FloodKickDrops && p.KickAt is null)
        {
            LogPeer(LogLevel.Warn, $"peer {p.Name}: {p.RecentDrops.Count} drops in 10 s: kicking");
            p.KickAt = now;
        }
    }

    private static void ServerFrame(NetPeer p, Wire.Type type, ReadOnlySpan<byte> frame)
    {
        // A channel another thread opened since the last step: the hosting game may send on it already, and a client gets the table that
        // names it before anything on it.
        if (_tableDirty) BroadcastChannelTable();
        // A HELLO is free; so is the part this server asked for. Every other frame takes a token, an offer and a Pull too.
        if (type != Wire.Type.Hello && !(type == Wire.Type.Part && AskedPart(p, frame)) && !TakeTokens(p, frame.Length))
        {
            CountDrop(p, "rate limit");
            return;
        }
        switch (type)
        {
            case Wire.Type.Hello:
                HandleHello(p, frame);
                break;
            case Wire.Type.Offer:
            case Wire.Type.Pull:
            case Wire.Type.Part:
                try
                {
                    if (type == Wire.Type.Offer) ServerOffer(p, frame);
                    else if (type == Wire.Type.Pull) ServerPull(p, frame);
                    else ServerPart(p, frame);
                }
                catch (NetFormatException e)
                {
                    CountDrop(p, "bad handshake frame: " + e.Message);
                }
                break;
            case Wire.Type.Data:
            case Wire.Type.Fragment:
                if (p.State == NetPeerState.Ready) ReceiveData(p, type, frame, NetDirection.ToServer);
                break;
            case Wire.Type.Ping:
                Pong(p, frame);
                break;
            case Wire.Type.Pong:
                HandlePong(p, frame);
                break;
            case Wire.Type.Bye:
                LogPeer(LogLevel.Info, $"peer {p.Name} said bye");
                break;
        }
    }

    private static bool AskedPart(NetPeer p, ReadOnlySpan<byte> frame)
    {
        try { return p.Parts.Asked(HandshakeParts.DecodePart(frame, out _)); }
        catch (NetFormatException) { return false; }
    }

    private static IReadOnlyList<Wire.ModEntry> RequiredServerMods() =>
        LocalMods(client: false).Where(m => !_config.OptionalMods.Contains(m.Id, StringComparer.Ordinal)).ToList();

    /// <summary><paramref name="whole"/>: the HELLO came in parts.</summary>
    private static void HandleHello(NetPeer p, ReadOnlySpan<byte> frame, bool whole = false)
    {
        if (p.State is NetPeerState.Rejected or NetPeerState.Closed || p.KickAt != null) return;
        var parts = p.Parts;
        if (!whole)
        {
            // the shortened form of the whole it offered: the whole decides
            if (parts.IgnorePlainHello)
            {
                parts.IgnorePlainHello = false;
                return;
            }
            parts.In = null;  // a newer HELLO, whole in its frame, supersedes one on its way
            if (p.State != NetPeerState.Ready && parts.Out.TryGetValue(Wire.Type.Welcome, out var waiting))
            {
                if (!waiting.Pulled) SendOffer(p, waiting);  // a retry while its WELCOME is on its way: it was decided
                return;
            }
        }
        var libraries = NetLibrarySession.Reserved;
        Wire.Hello hello;
        try
        {
            if (libraries is null) hello = Wire.DecodeHello(frame, whole: whole);
            else if (!libraries.Announced(p, frame, out hello, whole)) return;
            if (hello.Channels.DistinctBy(c => c.Name, StringComparer.Ordinal).Count() != hello.Channels.Count)
                throw new NetFormatException("the same channel twice");
        }
        catch (Exception e)
        {
            BadHello(p, e.Message);
            return;
        }
        RefreshInfo(p);
        SayLeftOut(p, $"{p.Name}:", hello.LeftOut);
        p.KilnVersion = hello.KilnVersion;
        p.Mods = hello.Mods.Select(m => new NetRemoteMod(m.Id, m.Version, m.Side)).ToList();
        p.Properties = hello.Properties;
        p.Declared = hello.Channels.ToDictionary(c => c.Name, c => c.Version, StringComparer.Ordinal);
        if (hello.Properties.ContainsKey(HandshakeParts.Mark)) parts.TheyTake = true;
        if (p.State == NetPeerState.Ready)
        {
            // a client re-announcing its channels (a client mod (un)loaded). A mandatory protocol is checked before this
            // fast path: a client that dropped it is refused, whatever modSync says (NetAdmission)
            if (RefusedByRequirement(p)) return;
            // the routes to what it has are set at once; to what only a WELCOME in parts tells it, when it has that
            if (MayAnswer(parts, PartsNow)) Answer(p, hello.Nonce);
            else parts.Unanswered = hello.Nonce;
            Reannounced(p);
            return;
        }
        if (p.State == NetPeerState.Rejected) return;
        if (Decide(p, hello, allowShared: true) is not { } join) return;
        // a WELCOME in parts lets the client in once it has all of it; the world may have outgrown its game meanwhile
        if (SendWelcome(p, hello.Nonce, join.Warnings, join.Properties, join.ServerMods, () => { if (!RefusedByRequirement(p)) Complete(p, join); }))
            Complete(p, join);
    }

    /// <summary>The requirements no policy and no handler waives, checked again after the join's decision: true when
    /// <paramref name="p"/> no longer meets one and was refused.</summary>
    private static bool RefusedByRequirement(NetPeer p)
    {
        if (VoxelStoreGate.PeerRefusal(p) is { } voxelReason) NetAdmission.RefusePeer(p, voxelReason, VoxelStoreGate.AdmissionHolder);
        else if (NetAdmission.MissingProtocol(p) is { } dropped) NetAdmission.RefusePeer(p, dropped, NetAdmission.Me);
        else return false;
        return true;
    }

    /// <summary>The second half of a Ready client's new hello: the routes to it, then what hangs on them.</summary>
    private static void Reannounced(NetPeer p)
    {
        var reannounced = RemapServerChannels(p);
        NetLibrarySession.Reserved?.Begin(p);
        if (p.State != NetPeerState.Ready) return;
        NetChannelReady.Raise(p, reannounced);
    }

    /// <summary>What <see cref="Complete"/> needs of a hello that <see cref="Decide"/> let pass.</summary>
    private sealed record JoinDecision(uint Nonce, string KilnVersion, int ModCount, List<string> Warnings, HandshakeForms? Properties,
        IReadOnlyList<Wire.ModEntry> ServerMods, string BootNote);

    /// <summary>The join's decision on one whole hello: what differs, the handlers, warn or refuse. A refusal goes out here and
    /// gives null; a hello that passes gives what its WELCOME and <see cref="Complete"/> need. Nothing here lets the client in.</summary>
    private static JoinDecision? Decide(NetPeer p, Wire.Hello hello, bool allowShared)
    {
        var serverModEntries = LoadedServerModEntries();
        var serverWireMods = serverModEntries.Select(WireMod).ToList();
        var requiredServerMods = serverWireMods.Where(m => !_config.OptionalMods.Contains(m.Id, StringComparer.Ordinal)).ToList();
        var missing = new List<string>();
        var extra = new List<string>();
        var clientMods = hello.Mods.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        // Boot content (BootGate): a mod both have in the same version whose generations committed other content (settings read in
        // OnBoot, or files) is another mod for this client, so it takes a version difference's path through the policy below. A client
        // that offers its fingerprints without personal resource patches has those compared instead (EMBER #11); otherwise kiln.boot,
        // and a difference while either copy has a personal patch is named for that reason.
        var boot = BootGate.Compare(hello.Properties, allowShared);
        if (boot.Problem is { } offerProblem)
            LogPeer(LogLevel.Warn, $"{p.Name}: boot content: its offer to compare without personal resource patches is not understood ({offerProblem}): " +
                               "kiln.boot is compared, personal resource patches counted");
        p.BootShared = boot.Shared;
        var serverBoot = boot.Server;
        var clientBoot = boot.Client;
        var bootDiffers = new Dictionary<string, (string Id, string Version, string Name, bool Personal)>(StringComparer.Ordinal);
        foreach (var m in requiredServerMods)
        {
            if (!clientMods.TryGetValue(m.Id, out var cm) || cm.Side == ModSide.Client) missing.Add(MissingModDetail(m.Id, m.Version));
            else if (!_config.VersionsMatch(m.Version, cm.Version)) missing.Add($"{m.Id} {m.Version} (client has {cm.Version})");
            else if (string.Equals(m.Version, cm.Version, StringComparison.Ordinal) && BootGate.Differs(m.Id, serverBoot, clientBoot))
            {
                var personal = boot.Personal.Contains(m.Id);
                var detail = personal ? BootGate.PersonalDetail(m.Id, m.Version) : BootGate.Detail(m.Id, m.Version);
                missing.Add(detail);
                bootDiffers[detail] = (m.Id, m.Version, ModName(m.Id, serverModEntries), personal);
            }
        }
        var registryDifference = BootGate.RegistryDifference(hello.Properties, serverWireMods, hello.Mods, out var registryNote);
        // Effect replay (ReplayGate): a package one side replays from its recorded effect and the other does not is named for the
        // player; a registry boot values difference it explains names it too (never a refusal of its own)
        // A peer that takes parts is told of every package, any other of the few a one-frame WELCOME holds.
        var takesParts = p.Parts.TheyTake == true;
        string? ownReplay = null;
        HandshakeNotes.Hold([], () => ReplayGate.Own(out ownReplay));  // every package is compared: nothing to say about a cut
        var replayLines = ReplayGate.Differences(ownReplay, hello.Properties.GetValueOrDefault(ReplayGate.Key), ReplaySyncOn, all: takesParts);
        if (registryDifference is not null && replayLines.Count > 0) registryDifference += " " + replayLines[0];
        if (registryDifference is not null) missing.Add(registryDifference);
        var bootNotes = BootGate.LeftOut(serverBoot, clientBoot);
        if (registryNote is not null) bootNotes.Add(registryNote);  // the log only: same values, nothing to refuse or warn about
        bootNotes.AddRange(replayLines);
        var bootNote = bootNotes.Count > 0 ? " (boot: " + string.Join("; ", bootNotes.Take(4)) + ")" : "";
        var serverIds = serverWireMods.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var cm in hello.Mods)
            if (cm.Side == ModSide.Both && !serverIds.Contains(cm.Id)) extra.Add($"{cm.Id} {cm.Version}");
        foreach (var ch in Announced())  // nobody can have one this server does not announce
        {
            if (!ch.Required) continue;
            if (!p.Declared.TryGetValue(ch.Name, out var v)) missing.Add($"channel {ch.Name} v{ch.Version} (missing)");
            else if (v != ch.Version) missing.Add($"channel {ch.Name} v{ch.Version} (client has v{v})");
        }
        if (hello.Protocol != Wire.Protocol) missing.Add($"Kiln network protocol {Wire.Protocol} (client speaks {hello.Protocol})");

        List<string> WelcomeWarnings()
        {
            var lines = new List<string>();
            if (_config.ModSync != ModSyncPolicy.Off)
            {
                lines.AddRange(missing.Select(m => m == registryDifference ? m : bootDiffers.TryGetValue(m, out var b)
                    ? b.Personal ? BootGate.PersonalWarning(b.Name, b.Id, b.Version) : BootGate.Warning(b.Name, b.Id, b.Version)
                    : "server mod not on this client: " + m));
                lines.AddRange(extra.Select(m => "client mod not on the server: " + m));
                lines.AddRange(replayLines.Where(l => registryDifference is null || !registryDifference.Contains(l, StringComparison.Ordinal)));
            }
            return lines;
        }
        HandshakeForms? welcomeProperties = null;
        if (boot.Shared)
        {
            welcomeProperties = PropertyForms();
            welcomeProperties[BootGate.SharedKey] = BootGate.Selected;
            // as SendWelcome sends it in one frame: what goes for the frame only words things, and this comparison decides a join.
            // A peer that takes parts gets the confirmation whole, whatever its size.
            var confirmation = takesParts ? null : HandshakeNotes.Hold([], () => HandshakeFit.Fit(new Wire.Welcome(Wire.Protocol, Game.KilnVersion,
                hello.Nonce, _config.ModSync.ToString().ToLowerInvariant(), (uint)_config.MaxMessageBytes, serverWireMods, ChannelTable(),
                WelcomeWarnings(), welcomeProperties.Framed), MaxFrameBytes));
            if (confirmation is not null &&
                (welcomeProperties.Framed.Count > Wire.MaxProperties || Wire.EncodeWelcome(confirmation).Length > MaxFrameBytes))
            {
                LogPeer(LogLevel.Warn, $"{p.Name}: boot content: the welcome cannot confirm the comparison without personal resource patches within its " +
                                   $"{MaxFrameBytes}-byte frame or {Wire.MaxProperties}-property limit: kiln.boot is compared, personal resource patches counted");
                // No admission handler or decision has run. Re-evaluate once with the legacy comparison, never a partial confirmation.
                return Decide(p, hello, allowShared: false);
            }
        }

        var refuse = _config.ModSync == ModSyncPolicy.Refuse && missing.Count > 0;
        var refusedFor = missing;
        if (!refuse && !_config.ModSyncStated)
        {
            // The default policy: a currently loaded mod that states clients: "mod" is one this client can't do without.
            // Derived from the same loaded-mod snapshot as requiredServerMods so disable/unload/reload stays consistent
            // with LocalMods with no stale window between NetAdvertise ticks. Only inspect non-optional mods the client
            // actually lacks so matching joins (including immediate host joins before first refresh) do zero tick I/O.
            var clientHas = hello.Mods.Where(m => m.Side != ModSide.Client).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            var missingCandidates = serverModEntries
                .Where(m => !clientHas.Contains(m.Id) && !_config.OptionalMods.Contains(m.Id, StringComparer.Ordinal))
                .ToList();
            if (missingCandidates.Count > 0)
            {
                var statedModClients = NetAdvertise.StatedModClientsFor(missingCandidates);
                var lacking = VanillaGate.MissingStatedMods(_config, statedModClients, clientHas);
                if (lacking.Count > 0)
                {
                    refuse = true;
                    refusedFor = StatedRefusalDetails(lacking, missing, serverModEntries);
                }
            }
        }
        var reason = refuse ? RefusalReason(refusedFor, bootDiffers, registryDifference) : "";
        // Different material ids show the wrong walls whatever the mod lists say. modSync off is the operator's own call.
        if (_config.ModSync != ModSyncPolicy.Off && WorldTablesGate.Difference(hello.Properties, hello.LeftOut) is { } tables)
        {
            reason = refuse ? reason + " " + tables : tables;
            refuse = true;
            refusedFor = [.. refusedFor, tables];
        }
        // A different player graph plays other animations for the same state ids. Same rule: modSync off is the operator's
        // call, and the log says what it let in.
        if (PlayerGraphGate.Difference(hello.Properties) is { } graph)
        {
            if (_config.ModSync != ModSyncPolicy.Off)
            {
                reason = refuse ? reason + " " + graph : graph;
                refuse = true;
                refusedFor = [.. refusedFor, graph];
            }
            else LogPeer(LogLevel.Warn, $"{p.Name} joins with another player animation graph (modSync off): {graph}");
        }
        // A different villager graph (villager combat's moves merged or not, or merged differently) plays other animations for a fighting
        // villager's state ids: the same rule, when this server has the moves (a server without them lets a client with them in).
        if (VillagerGraphGate.Difference(hello.Properties, hello.KilnVersion) is { } villagers)
        {
            if (_config.ModSync != ModSyncPolicy.Off)
            {
                reason = refuse ? reason + " " + villagers : villagers;
                refuse = true;
                refusedFor = [.. refusedFor, villagers];
            }
            else LogPeer(LogLevel.Warn, $"{p.Name} joins with another villager animation graph (modSync off): {villagers}");
        }
        else if (VillagerGraphGate.Note(hello.Properties) is { } villagerNote) LogPeer(LogLevel.Info, $"{p.Name}: {villagerNote}");
        // Other services' comparisons (NetHandshakeChecks; kiln#236: a skill tree built another way shows the server's unlocks on other
        // nodes): the same rule. A locally hosted world's own client (slot 0, same process) is never refused by voxel_store's
        // RAM/cap headroom margin against its own already-loaded server VoxelStore.
        string? voxelRefusal = null;
        foreach (var (name, difference) in NetHandshakeChecks.Differences(hello.Properties))
        {
            if (string.Equals(name, VoxelStoreGate.HandshakeName, StringComparison.Ordinal))
            {
                if (!NetAdmission.IsLocalMachine(p)) voxelRefusal = difference;
                continue;
            }
            if (_config.ModSync != ModSyncPolicy.Off)
            {
                reason = refuse ? reason + " " + difference : difference;
                refuse = true;
                refusedFor = [.. refusedFor, difference];
            }
            else LogPeer(LogLevel.Warn, $"{p.Name} joins with another {name} (modSync off): {difference}");
        }
        // Authored NPC bodies built differently (or one waiting for the client's restart) draw another body: the same rule.
        string? bodyRefusal = null;
        if (NpcBodyGate.Difference(hello.Properties) is { } bodies)
        {
            if (_config.ModSync != ModSyncPolicy.Off)
            {
                reason = refuse ? reason + " " + bodies : bodies;
                refuse = true;
                refusedFor = [.. refusedFor, bodies];
                bodyRefusal = bodies;
            }
            else LogPeer(LogLevel.Warn, $"{p.Name} joins with other NPC bodies (modSync off): {bodies}");
        }
        if (Events.HasSubscribers<NetClientHandshakeEvent>())
        {
            var ev = Events.Post(new NetClientHandshakeEvent(p, missing, extra, refuse) { Reason = reason });
            refuse = ev.Refuse || ev.Canceled;
            if (refuse) reason = !string.IsNullOrWhiteSpace(ev.Reason) ? ev.Reason.Trim() : !string.IsNullOrWhiteSpace(reason) ? reason : DefaultRefusalReason;
        }
        // A client without the server's bodies meets clone templates it does not have: only the operator's modSync off waives that (the
        // ruled waiver), never a mod's handler (review3 S3). A handler may refuse in its own words; the body check's are kept then too.
        if (bodyRefusal != null && !(refuse && reason.Contains(bodyRefusal, StringComparison.Ordinal)))
        {
            reason = refuse && reason.Length > 0 ? reason + " " + bodyRefusal : bodyRefusal;
            refuse = true;
        }
        // This is an engine memory requirement. Neither modSync nor an event handler can waive it.
        voxelRefusal ??= VoxelStoreGate.PeerRefusal(p);
        if (voxelRefusal != null)
        {
            reason = refuse && reason.Length > 0 ? reason + " " + voxelRefusal : voxelRefusal;
            refuse = true;
            refusedFor = [.. refusedFor, voxelRefusal];
        }
        // Mandatory protocols (NetAdmission): checked after everything a policy or a handshake handler can waive, so
        // neither modSync nor a handler lets a client without one in.
        if (NetAdmission.MissingProtocol(p) is { } protocol)
        {
            reason = refuse && reason.Length > 0 ? reason + " " + protocol : protocol;
            refuse = true;
            refusedFor = [.. refusedFor, protocol];
        }
        var warnings = WelcomeWarnings();
        p.Warnings = warnings;
        if (refuse)
        {
            p.State = NetPeerState.Rejected;
            p.KickAt = DateTime.UtcNow.AddSeconds(1.5);
            if (voxelRefusal != null)
            {
                KicksPending = true;
                NetAdmission.Changed(); // arm hold-all immediately if the crossing happened during HELLO
            }
            SendFrame(p.Id, EncodeRejectAdvertised(new Wire.Reject(reason, refusedFor)), p);
            LogPeer(LogLevel.Warn, $"refusing {p.Name} (Kiln {hello.KilnVersion}): {(refusedFor.Count > 0 ? string.Join("; ", refusedFor) : reason)}{bootNote}");
            return null;
        }
        return new JoinDecision(hello.Nonce, hello.KilnVersion, hello.Mods.Count, warnings, welcomeProperties, serverWireMods, bootNote);
    }

    /// <summary>The join itself, once the client has been sent its WELCOME: Ready, routes, the join's deciders, the events.</summary>
    private static void Complete(NetPeer p, JoinDecision join)
    {
        var warnings = join.Warnings;
        p.State = NetPeerState.Ready;
        var reach = RemapServerChannels(p);
        if (NetAdmission.IsLocalMachine(p)) NetLibrarySession.Reserved?.Begin(p);
        NetAdmission.Joined(p);  // OnJoin deciders, before it is let in (under "hold all")
        if (p.State != NetPeerState.Ready) return;
        // A hosted world's own client (machine slot 0) shares this process's templates and gets no content state.
        var localMachine = !p.IsLab && (p.Id & 0x7F) == 0;
        if (!localMachine && VanillaGate.AwaitsDefinitions(NetAdmission.ReadGate().KilnTemplates, p.HasChannel(ContentChannel))) p.DefinitionsSince = DefinitionsClock();
        else Clear(p);
        LogPeer(LogLevel.Info, $"{p.Name} (0x{p.Id:x}) joined with Kiln {join.KilnVersion}: {join.ModCount} mod(s), " +
                           $"{p.Channels.Count} shared channel(s){(warnings.Count > 0 ? $", {warnings.Count} warning(s): " + string.Join("; ", warnings.Take(4)) : "")}{join.BootNote}");
        if (Events.HasSubscribers<NetPeerReadyEvent>()) Events.Post(new NetPeerReadyEvent(p));
        NetChannelReady.Raise(p, reach);
    }

    internal const string MissingModsPrefix = "This server requires mods you do not have: ";
    internal const string DefaultRefusalReason = "Refused by the server.";

    private static string MissingModDetail(string id, string? version) =>
        version?.Trim() is { Length: > 0 } ver && ver != "?" ? $"{id} {ver} (missing)" : $"{id} (missing)";

    private static bool IsModMissingDetail(string entry, string id)
    {
        if (string.Equals(entry, $"{id} (missing)", StringComparison.Ordinal)) return true;
        if (!entry.StartsWith(id + " ", StringComparison.Ordinal)) return false;
        var rest = entry.AsSpan(id.Length + 1);
        var open = rest.IndexOf(" (", StringComparison.Ordinal);
        if (open <= 0) return false;
        var ver = rest[..open];
        return ver.IndexOf(' ') < 0 && !ver.SequenceEqual("?");
    }

    /// <summary>Builds the refusal detail lines for stated <c>clients: "mod"</c> ids that the client lacks. Uses the
    /// matching entries already computed in <paramref name="missing"/> (preserving version and reason details) and
    /// synthesizes <c>&lt;id&gt; [version] (missing)</c> for any lacking id absent from <paramref name="missing"/> so a
    /// refusal never drops mod identities or emits an empty detail list.</summary>
    internal static List<string> StatedRefusalDetails(
        IReadOnlyList<string> lacking,
        IReadOnlyList<string> missing,
        IEnumerable<ModEntry> serverMods)
    {
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in serverMods)
            if (m.Version?.Trim() is { Length: > 0 } ver && ver != "?")
                versions.TryAdd(m.Id, ver);

        var details = new List<string>(lacking.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in lacking)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            var matched = false;
            foreach (var entry in missing)
                if (IsModMissingDetail(entry, id))
                {
                    details.Add(entry);
                    matched = true;
                }
            if (!matched)
                details.Add(MissingModDetail(id, versions.GetValueOrDefault(id)));
        }
        return details;
    }

    /// <summary>A refused hello's reason: the mods it lacks as before, then, for a mod whose boot content differs, what to do about it
    /// (BootGate.Reason, or BootGate.PersonalReason for one whose personal resource patches could not be left out). Without such a mod
    /// the text is the one it always was, falling back to <see cref="DefaultRefusalReason"/> rather than emitting an empty list.</summary>
    internal static string RefusalReason(IReadOnlyList<string> refusedFor, IReadOnlyDictionary<string, (string Id, string Version, string Name, bool Personal)> boot, string? registry = null)
    {
        var items = refusedFor.Where(d => !string.IsNullOrWhiteSpace(d)).ToList();
        if (!string.IsNullOrWhiteSpace(registry) && items.Contains(registry))
        {
            var rest = items.Where(d => d != registry).ToList();
            return (rest.Count > 0 ? RefusalReason(rest, boot) + ". " : "") + registry;
        }
        if (items.Count == 0) return DefaultRefusalReason;
        if (!items.Any(boot.ContainsKey)) return MissingModsPrefix + Listed(items);
        var lacking = items.Where(d => !boot.ContainsKey(d)).ToList();
        var differ = items.Where(boot.ContainsKey).Select(d => boot[d]).ToList();
        var parts = new List<string>();
        if (differ.Where(b => !b.Personal).Select(b => b.Name).ToList() is { Count: > 0 } settings) parts.Add(BootGate.Reason(settings));
        if (differ.Where(b => b.Personal).Select(b => b.Name).ToList() is { Count: > 0 } personal) parts.Add(BootGate.PersonalReason(personal));
        var text = string.Join(" ", parts);
        return lacking.Count > 0 ? MissingModsPrefix + Listed(lacking) + ". " + text : text;
    }

    // The first eight, and how many more there are (the REJECT's details name them).
    private static string Listed(List<string> items) =>
        string.Join(", ", items.Take(8)) + (items.Count > 8 ? $" and {items.Count - 8} more" : "");

    /// <summary>A loaded mod's name for a player from the current handshake snapshot (its id when it has none).</summary>
    private static string ModName(string id, IReadOnlyList<ModEntry> serverMods) =>
        serverMods.FirstOrDefault(m => m.Id == id)?.Name is { Length: > 0 } name ? name : id;

    /// <summary>The channels this server shares with <paramref name="p"/> again; returns the ones it did not share before. The game of
    /// the player hosting this world is this process: it has every channel open here, before its HELLO says so (EMBER #5).</summary>
    private static List<NetChannel> RemapServerChannels(NetPeer p)
    {
        var before = p.Channels;
        var routes = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var hostsOwnGame = IsHostsOwnGame(p);
        // While a table is on its way to another player in parts, only what that player has already: nothing is sent on a channel
        // before the table that names it.
        var known = !hostsOwnGame && p.Parts.TableOpen ? p.Parts.Delivered : null;
        var added = new List<NetChannel>();
        foreach (var ch in AllChannels())
            if ((hostsOwnGame || (p.Declared.TryGetValue(ch.Name, out var v) && v == ch.Version)) && known?.Contains((ch.Name, ch.ServerId)) != false)
            {
                routes[ch.Name] = ch.ServerId;
                // another id is another channel under the same name (closed and opened again since the last table): its own Ready
                if (!before.TryGetValue(ch.Name, out var was) || was != ch.ServerId) added.Add(ch);
            }
        p.Channels = routes;
        return added;
    }

    /// <summary>Tests: whether this process hosts the world its client role is in (null: Kiln.Client says).</summary>
    internal static bool? TestHosting;

    /// <summary>A client game that hosts its world: its server is this process (Kiln.Client), the same channels and ids.</summary>
    internal static bool HostingHere
    {
        get
        {
            if (TestHosting is { } t) return t;
            try
            {
                return Kiln.Client.IsClient && Kiln.Client.IsHosting;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Server role: <paramref name="p"/> is the game of the player hosting this world (its machine slot 0, this process).</summary>
    internal static bool IsHostsOwnGame(NetPeer p) => !p.IsLab && !p.IsServer && (p.Id & 0x7F) == 0 && HostingHere;

    /// <summary>The answer to <paramref name="p"/>'s HELLO. True when it went in one frame (or could go no way at all); false when it was
    /// offered in parts, and <paramref name="delivered"/> runs once the client has all of it.</summary>
    private static bool SendWelcome(NetPeer p, uint nonce, IReadOnlyList<string> warnings, HandshakeForms? properties = null,
        IReadOnlyList<Wire.ModEntry>? serverMods = null, Action? delivered = null)
    {
        var notes = new List<Action>();
        var parts = p.Parts;
        var (frame, whole, table) = HandshakeNotes.Hold(notes, () => WelcomeFrames(p, nonce, warnings, properties ?? PropertyForms(), serverMods));
        var differs = frame.Length > MaxFrameBytes || !frame.AsSpan().SequenceEqual(whole);
        parts.Out.Remove(Wire.Type.Channels);  // this WELCOME carries the table as it is now
        parts.TableQueued = false;
        if (parts.TheyTake == true && differs && whole.Length <= HandshakeParts.MaxWhole)
        {
            var o = Offer(p, Wire.Type.Welcome, whole);
            parts.NextAnswerAt = o.OfferedAt.AddSeconds(HandshakeParts.AnswerSeconds);
            o.Table = table;
            o.Done = delivered;
            HoldForParts(p);
            return false;
        }
        HandshakeNotes.Run(notes);
        if (parts.TheyTake == true && differs)
            HandshakeFit.Warn("welcome over the limit", $"handshake: this server's WELCOME is {whole.Length} bytes, over the {HandshakeParts.MaxWhole}-byte limit " +
                "of one in parts: it goes shortened to one frame");
        if (frame.Length > MaxFrameBytes && !p.TooBigLogged)
        {
            p.TooBigLogged = true;
            LogPeer(LogLevel.Warn, $"{p.Name} (0x{p.Id:x}): this server's answer to the Kiln handshake is {frame.Length} bytes, over the transport's {MaxFrameBytes}-byte frame, " +
                $"and cannot be sent ({(serverMods ?? LocalMods(client: false)).Count} mods and {table.Count} channels are too many for it): Kiln and its mods stay off for this player");
        }
        parts.Out.Remove(Wire.Type.Welcome);
        SendFrame(p.Id, frame, p);
        parts.Delivered = table;
        return true;
    }

    /// <summary>One WELCOME in both forms: fitted to one frame, and whole (the same bytes when nothing had to be cut, or when the
    /// peer takes no parts).</summary>
    private static (byte[] Frame, byte[] Whole, HashSet<(string Name, ushort Id)> Table) WelcomeFrames(NetPeer p, uint nonce,
        IReadOnlyList<string> warnings, HandshakeForms properties, IReadOnlyList<Wire.ModEntry>? serverMods)
    {
        foreach (var say in properties.Notes) HandshakeNotes.Say(say);
        if (p.BootShared) properties[BootGate.SharedKey] = BootGate.Selected;  // its HELLO's offer was compared (EMBER #11)
        var channels = ChannelTable();
        var welcome = new Wire.Welcome(Wire.Protocol, Game.KilnVersion, nonce, _config.ModSync.ToString().ToLowerInvariant(),
            (uint)_config.MaxMessageBytes, serverMods ?? LocalMods(client: false), channels, warnings, properties.Framed);
        var fitted = HandshakeFit.Fit(welcome, MaxFrameBytes);
        var frame = Wire.EncodeWelcome(fitted);
        if (_config.Advertise && Advertise(fitted.Properties, frame.Length, "welcome") is { } props)
        {
            var withProps = Wire.EncodeWelcome(fitted with { Properties = props });
            if (withProps.Length <= MaxFrameBytes) (frame, fitted) = (withProps, fitted with { Properties = props });
            else
            {
                var bytes = withProps.Length;
                HandshakeNotes.Say(() => Log(LogLevel.Warn, $"welcome with server properties is {bytes} bytes: sent without them"));
            }
        }
        // the mark, where it fits: without it the frame differs from the whole, which carries it
        if (fitted.Properties.Count < Wire.MaxProperties)
        {
            var marked = Wire.EncodeWelcome(fitted with { Properties = WithMark(fitted.Properties) });
            if (marked.Length <= MaxFrameBytes) frame = marked;
        }
        var table = channels.Select(c => (c.Name, c.Id)).ToHashSet();
        if (p.Parts.TheyTake != true) return (frame, frame, table);
        IReadOnlyDictionary<string, string> all = properties.Whole;
        if (_config.Advertise && Advertise(all, 0, "welcome", whole: true) is { } advertised) all = advertised;
        return (frame, Wire.EncodeWelcome(welcome with { Warnings = HandshakeFit.Lines(warnings), Properties = WithMark(all) }), table);
    }

    private static int MaxFrameBytes => (int)Math.Max(NetNative.MaxFrame, 1200);

    /// <summary>REJECT plus the kiln.* server properties (when advertise is on and they fit).</summary>
    internal static byte[] EncodeRejectAdvertised(Wire.Reject j)
    {
        j = HandshakeFit.Fit(j, MaxFrameBytes);
        var plain = Wire.EncodeReject(j);
        if (!_config.Advertise) return plain;
        // the plain frame has no properties block; Advertise() counts one for the kiln.* keys
        if (Advertise(new Dictionary<string, string>(), plain.Length + 1, "reject") is not { } props) return plain;
        var withProps = Wire.EncodeReject(j with { Properties = props });
        return withProps.Length <= MaxFrameBytes ? withProps : plain;
    }

    /// <summary><paramref name="existing"/> (mods' handshake properties) merged with the kiln.* server properties,
    /// sized so the frame (now <paramref name="frameBytes"/> bytes) stays within 7 KB. <paramref name="whole"/>: for a WELCOME in
    /// parts, every required mod and every property.</summary>
    private static Dictionary<string, string>? Advertise(IReadOnlyDictionary<string, string> existing, int frameBytes, string what, bool whole = false)
    {
        try
        {
            var kiln = NetAdvertise.Properties(_config, whole ? NetAdvertise.FrameBudget - HandshakeParts.MaxWhole : frameBytes, out var truncated);
            var merged = new Dictionary<string, string>(existing, StringComparer.Ordinal);
            foreach (var (k, v) in kiln) merged[k] = v;
            if (whole) return merged;
            HandshakeFit.Sendable(merged);
            if (truncated)
                HandshakeNotes.Say(() => Log(LogLevel.Info, $"{what}: required mods truncated to fit the frame ({kiln.GetValueOrDefault(NetAdvertise.KeyMore)} left out)"));
            return new Dictionary<string, string>(HandshakeFit.WithinCount(merged), StringComparer.Ordinal);
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"server properties: {e.Message}");
            return null;
        }
    }

    /// <summary>A refusal of PlayerGate waits for its time: the server tick looks every step, not every 25.</summary>
    internal static bool KicksPending;

    /// <summary>Tests: whether this process serves clients (null: kiln.net's roles say).</summary>
    internal static bool? TestServerRole;

    /// <summary>Sends a Kiln client a REJECT with <paramref name="reason"/> (its overlay shows it).</summary>
    internal static void SendReject(NetPeer p, string reason) => SendFrame(p.Id, EncodeRejectAdvertised(new Wire.Reject(reason, [])), p);

    internal static void RunDueKicks(DateTime now)
    {
        var left = false;
        foreach (var p in ServerPeers())
        {
            if (p.KickAt is not { } at) continue;
            if (now >= at) RunKick(p);
            if (p.KickAt != null) left = true;
        }
        KicksPending = left;
    }

    private static void RunKick(NetPeer p)
    {
        p.KickAt = null;
        var rc = NetAdmission.Kick(p, p.Kick is not null ? PlayerGate.KickReasonCode : _config.KickReason);
        if (rc != NetNative.Ok && p.Kick is null)
        {
            RefreshInfo(p);
            if (p.BlockedSince != null)
            {
                // kiln.net refused it for good and neither the login failure nor the game's session kick can end it here:
                // another try changes nothing. It stays connected, blocked, with no world data, until it leaves.
                if (!p.BlockedLogged)
                    LogPeer(LogLevel.Error, $"admission: {p.Name} (0x{p.Id:x}) is refused, but this server cannot end its connection (kick rc {rc}): " +
                                        "it stays blocked, with no world data, until it leaves");
                p.BlockedLogged = true;
                return;
            }
            p.KickAt = DateTime.UtcNow.AddSeconds(0.5);
            KicksPending = true;
        }
        LogPeer(rc == NetNative.Ok ? LogLevel.Info : LogLevel.Warn, $"kick {p.Name} (0x{p.Id:x}): rc {rc}");
        if (p.Kick is not null) PlayerGate.Kicked(p, rc);
    }

    /// <summary>A requirement of NetAdmission came or went: the next tick looks at the gate at once.</summary>
    internal static bool AdmissionChanged;

    /// <summary>Kiln's own consumers (dev.31: Kiln.Blocks' UI command receiver): runs once per server step on the tick thread,
    /// from Kiln.Network's service tick, never from inside a message handler. kiln.net delivers a step's frames in one pass,
    /// so every Request and Cancel delivered before this point has been handled when it runs.</summary>
    internal static event Action? AfterServerDispatch;

    private static void ServerTick(in TickInfo tick)
    {
        if (_tableDirty) BroadcastChannelTable();
        NetChannelReady.RaisePending(server: true);
        if (KicksPending) RunDueKicks(DateTime.UtcNow);
        VoxelStoreGate.ServerTick();
        ServerPartsTick();  // before admission: a handshake's deadline ends this side's hold before the hold's own
        if (NetAdmission.StepNeeded) AdmissionStep();  // every step while a requirement can hold a peer
        PlayerHoldProjection.PumpServer();
        PlayerStepProjection.PumpServer();
        if (AfterServerDispatch is { } after)
        {
            try { after(); }
            catch (Exception e) { Log(LogLevel.Error, $"after dispatch: {e}"); }
        }
        if (tick.Step % 25 != 0 && !AdmissionChanged) return;  // ~1 s on a dedicated server
        AdmissionChanged = false;
        NetAdvertise.Tick();
        // a player's own game has each block's warning; its one line is for whoever runs a server
        if (tick.Step % 25 == 0 && Kiln.Client.IsDedicatedServer) WorldTablesGate.Tick(_config.ModSync != ModSyncPolicy.Off);
        var now = DateTime.UtcNow;
        var requiredExist = RequiredServerMods().Count > 0 || Announced().Any(c => c.Required);
        var gate = NetAdmission.ReadGate();
        var kilnClientMods = NetAdvertise.KilnClientMods.Count;
        var builtInRefuse = VanillaGate.ShouldRefuse(_config, requiredExist, kilnClientMods, gate.KilnTemplates, gate.CanWithhold);
        UpdateGate(gate, builtInRefuse);
        var refuse = NetAdmission.VanillaRefused(builtInRefuse, out var requirementReason);
        NetAdmission.Expire(now);
        foreach (var p in ServerPeers())
        {
            RefreshInfo(p);
            PlayerGate.Check(p);  // the ban list and PlayerLoginEvent, once the connection names its player
            if (!TestFreezeVanillaDecisions && p.Kick is null && !HandshakeArriving(p) &&
                VanillaGate.TimeIsUp(p.State, p.IsLab, p.HeldSince, p.InGameSince, now, _config) && !NetAdmission.IsLocalMachine(p))
            {
                var held = p.HeldSince != null;
                p.State = NetPeerState.Vanilla;
                var kick = refuse;
                if (Events.HasSubscribers<NetVanillaClientEvent>()) kick = Events.Post(new NetVanillaClientEvent(p, kick)).Kick;
                LogPeer(kick ? LogLevel.Warn : LogLevel.Info, $"{p.Name} (0x{p.Id:x}) has no Kiln (vanilla client){(kick ? ": refusing" : held ? ": letting it in" : "")}");
                NetAdmission.DecideVanilla(p, kick, builtInRefuse || requirementReason is null ? VanillaGate.RefusalReason(kilnClientMods) : requirementReason, now);
            }
            if (p.KickAt is { } at && now >= at) RunKick(p);
            if (p.State == NetPeerState.Ready && p.Cleared && p.DefinitionsSince == null && p.ClearedTemplates != gate.KilnTemplates)
            {
                // Kiln-only templates were added since its last clear (a hot load): kiln.net keeps their entities from it. A
                // content state can bring them, and its ack clears it again; a client that can't ack gets them as before.
                if (CanAckContent(p)) p.DefinitionsSince = DefinitionsClock();
                else Clear(p);
            }
            if (p.State == NetPeerState.Ready && VanillaGate.DefinitionsWaitOver(p.DefinitionsSince, DefinitionsClock(), _config, p.DefinitionsDeferred))
            {
                LogPeer(LogLevel.Warn, p.DefinitionsDeferred is null
                    ? $"{p.Name} (0x{p.Id:x}): no content ack in {_config.DefinitionsWaitSeconds:0.#} s: sending its Kiln-only entities anyway"
                    : $"{p.Name} (0x{p.Id:x}): its game said it was still loading and never confirmed the server's content in the " +
                      $"{VanillaGate.DeferredDefinitionsWaitSeconds:0} s since: sending its Kiln-only entities anyway (they can show that game's own template values)");
                Clear(p);
            }
            ExpirePartial(p, now);
            if (p.State == NetPeerState.Ready && (now - p.PingSentAt).TotalSeconds >= 10) Ping(p);
        }
    }

    /// <summary>NetAdmission's per-step pass: the held peers' state from kiln.net, then its decisions.</summary>
    private static void AdmissionStep()
    {
        var now = DateTime.UtcNow;
        foreach (var p in ServerPeers()) RefreshInfo(p);
        NetAdmission.Step(now);
    }

    private const string ContentChannel = "kiln:content";

    private static readonly DateTime SteadyStart = DateTime.UtcNow;
    private static readonly long SteadyTicks = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>A time that only runs forward: a change of the machine's clock moves it nowhere.</summary>
    internal static DateTime SteadyNow() => SteadyStart + System.Diagnostics.Stopwatch.GetElapsedTime(SteadyTicks);

    /// <summary>The time the wait for a peer's content answer is measured with (tests set it): a server whose clock is set back
    /// meanwhile would hold the entities for that much longer.</summary>
    internal static Func<DateTime> DefinitionsClock = SteadyNow;

    /// <summary>The Kiln-only templates the server has now (kiln.assets' count, which only grows). Tick thread.</summary>
    internal static uint KilnTemplateCount => NetAdmission.ReadGate().KilnTemplates;

    /// <summary>Whether this peer acknowledges content states: a Kiln client with the content channel, not the hosting
    /// player's own machine (it shares this process's templates).</summary>
    private static bool CanAckContent(NetPeer p) => p.HasChannel(ContentChannel) && (p.IsLab || (p.Id & 0x7F) != 0);

    /// <summary>A content state is on its way to this Kiln client. Before its first ack kiln.net keeps every Kiln-only entity
    /// from it; after that, only entities of templates added since its last clear. Either way they wait for the ack, or
    /// <c>definitionsWaitSeconds</c>, which starts now. A wait already running (a deferred one too) stays as it is. Tick
    /// thread.</summary>
    internal static void PeerAwaitsDefinitions(NetPeer p)
    {
        if (p.DefinitionsSince != null || (p.Cleared && p.ClearedTemplates == NetAdmission.ReadGate().KilnTemplates)) return;
        p.DefinitionsSince = DefinitionsClock();
    }

    /// <summary>This Kiln client answered the content state the server serves now with "deferred": its game has it and applies
    /// it once its world runs. What it is held from now waits for that final answer, up to
    /// <see cref="VanillaGate.DeferredDefinitionsWaitSeconds"/> from the first such answer: a newer state it defers too starts
    /// nothing again. A client held from nothing, its short wait over already included, is left as it is (what went out cannot
    /// be taken back). Tick thread.</summary>
    internal static void PeerDefersDefinitions(NetPeer p)
    {
        if (p.DefinitionsSince != null) p.DefinitionsDeferred ??= DefinitionsClock();
    }

    /// <summary>This Kiln client failed or refused the content state the server serves now, and stays connected: a deferral is
    /// over, and <c>definitionsWaitSeconds</c> counts again, from where its wait began. Usually that is long past, and the
    /// entities go out at the next check. Tick thread.</summary>
    internal static void PeerDefersNoMore(NetPeer p) => p.DefinitionsDeferred = null;

    /// <summary>This Kiln client applied the content state the server serves now. <paramref name="stateTemplates"/>: the
    /// Kiln-only templates there were when that state was built. If none was added since, it is cleared: Kiln-only entities go
    /// out, including those kept back for templates that state brought; one of a template it still lacks is dropped by its
    /// guard. Else a newer state follows, and its ack clears it. Tick thread.</summary>
    internal static void PeerHasDefinitions(NetPeer p, uint stateTemplates)
    {
        var now = NetAdmission.ReadGate().KilnTemplates;
        var deferred = p.DefinitionsDeferred != null;
        if (!VanillaGate.StateCoversTemplates(stateTemplates, now))
        {
            LogPeer(LogLevel.Info, $"{p.Name} (0x{p.Id:x}): its content state is older than {now - stateTemplates} Kiln-only template(s): their entities wait for the next state");
            // applying it ends a deferral: the next state gets the short wait, counted from here, not from the join
            if (deferred)
            {
                p.DefinitionsSince = DefinitionsClock();
                p.DefinitionsDeferred = null;
            }
            else p.DefinitionsSince ??= DefinitionsClock();
            return;
        }
        var waited = p.DefinitionsSince is { } since ? (DefinitionsClock() - since).TotalMilliseconds : -1;
        Clear(p);
        if (waited < 0) return;
        var note = deferred ? " (it was still loading at first)" : "";
        LogPeer(LogLevel.Info, $"{p.Name} (0x{p.Id:x}): has the server's definitions after {waited:0} ms{note}: its Kiln-only entities go out");
    }

    /// <summary>kiln.net sends this peer every Kiln-only entity of the templates there are now (and what it kept back).
    /// Tick thread.</summary>
    private static void Clear(NetPeer p)
    {
        p.DefinitionsSince = null;
        p.DefinitionsDeferred = null;
        p.Cleared = true;
        p.ClearedTemplates = NetAdmission.ReadGate().KilnTemplates;
        NetNative.WithholdSet(p.Id, false);
    }

    /// <summary>Tests: the policy without a network.json.</summary>
    internal static void UseConfigForTests(NetworkConfig config) => _config = config;

    /// <summary>Tests only (net-test): Kiln.Network stops deciding, as if it had died, so kiln.net's own limit is seen.</summary>
    internal static bool TestFreezeVanillaDecisions;

    private static string _gateNote = "";

    /// <summary>Keeps the native gate in step with the policy and says, once per change, what that means for a client
    /// without Kiln. See docs/kiln/network.md "Clients without Kiln".</summary>
    private static void UpdateGate(in NetNative.GateInfo gate, bool refuse)
    {
        NetAdmission.UpdateGate(NetAdvertise.RequiredReady, refuse, gate.KilnTemplates);
        if (!NetAdvertise.RequiredReady) return;  // the first seconds after boot: the mods that could refuse aren't known
        var note =
            gate.KilnTemplates > 0 && !gate.CanWithhold ? $"vanilla clients are refused: the server has {gate.KilnTemplates} template(s) only Kiln has, and this build can't keep them from a vanilla client" :
            refuse && !gate.CanHold ? "vanilla clients are refused, but this build can't hold them first: they can crash before the refusal arrives" :
            refuse ? "" :
            gate.KilnTemplates > 0 ? $"vanilla clients may join: {gate.KilnTemplates} template(s) only Kiln has are kept from them. Kiln items and other Kiln ids in what they do get can still crash them" :
            "";
        if (note == _gateNote) return;
        _gateNote = note;
        if (note.Length > 0) Log(LogLevel.Warn, note);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Client role

    private static void ClientTick(in TickInfo tick)
    {
        ClientTimers();
        PlayerHoldProjection.PumpClient();
        PlayerStepProjection.PumpClient();
    }

    /// <summary>The game's UI frame on a client (kiln.ui.tick, the game's main thread, as the client world's step and the
    /// frame delivery): the handshake timers while the link is still connecting. A client world does not step while it
    /// loads, nor while a server in "hold all" holds it, and that hold waits for this HELLO (0.2.0-dev.29 sent it from the
    /// world's step only: every join of a Kiln-run world timed out). Only once the mods are loaded: a HELLO lists them.</summary>
    internal static void ClientUiFrame()
    {
        NetLibrarySession.Reserved?.CheckClient();
        // in the game only for a handshake that waits for it: the world may still be loading
        if (_link is not { } link || !Lifecycle.ModsLoaded ||
            link.State != NetPeerState.Connecting && !(link.State == NetPeerState.Ready && (link.Parts.HelloDue || link.Parts.Open))) return;
        var prev = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own work, not a mod's
        try
        {
            ClientTimers();
        }
        finally
        {
            ModContext.CurrentMod = prev;
        }
    }

    private static bool _uiFrameHooked;

    private static void TryHookUiFrame()
    {
        if (_uiFrameHooked) return;
        try
        {
            if (!Kiln.Client.Available || !Kiln.Client.IsClient) return;
            _uiFrameHooked = NetNative.SubscribeUiFrame();
            if (!_uiFrameHooked) Log(LogLevel.Info, "no kiln.ui.tick: the Kiln handshake waits for the client world's step");
        }
        catch (Exception)
        {
            // Kiln.Client absent (old host): the client role runs its timers on frames only
        }
    }

    private static void ClientTimers()
    {
        OnClientSide();
        if (_link is not { } link) return;
        if (link.Parts.Open) ClientPartsTick(link);
        SendDueHello(link);
        NetChannelReady.RaisePending(server: false);
        var now = DateTime.UtcNow;
        if (link.State == NetPeerState.Connecting && now >= link.NextHelloAt && !ClientWaits(link))
        {
            if (link.HelloAttempts < 3)
            {
                SendHello(link, update: false);
                link.HelloAttempts++;
                link.LastHelloAt = now;
                link.NextHelloAt = now.AddSeconds(3);
            }
            else if ((now - link.LastHelloAt).TotalSeconds >= 4)
            {
                if (link.Parts.HeldNotes is { } notes) HandshakeNotes.Run(notes);  // no server took the whole
                link.Parts.Drop();
                DeclareVanilla(link, link.BadWelcomeLogged
                    ? "the server has Kiln, but its handshake could not be read (the warning above): Kiln and its mods stay off here"
                    : link.TooBigLogged
                        ? "this game's Kiln handshake could not be sent (the warning above): Kiln and its mods stay off here"
                        : "the server did not answer the Kiln handshake: no Kiln there (vanilla server)");
            }
        }
        ExpirePartial(link, now);
        if (link.State == NetPeerState.Ready && (now - link.PingSentAt).TotalSeconds >= 10)
        {
            Ping(link);
            // the player changed the game's language: the server learns it from the HELLO's properties (Players.LanguageOf)
            if (PlayerLanguage.Client() != link.HelloLanguage) UpdateHello(link);
        }
    }

    private static void DeclareVanilla(NetPeer link, string line)
    {
        link.State = NetPeerState.Vanilla;
        Log(LogLevel.Info, line);
        _serverAdvert = NetAdvertise.Parse(new Dictionary<string, string>(), null);
        LastServer.Record("vanilla", null, _serverAdvert, null);
        ServerVanillaHandlers.Raise(h => h(link), "Network.ServerVanilla");
    }

    /// <summary>This game's HELLO: in one frame when nothing has to be cut from it, else offered whole in parts. At the join the
    /// server's Kiln is not known, so the shortened frame goes beside the offer: a 33.x server reads it and ignores the offer.</summary>
    private static void SendHello(NetPeer link, bool update)
    {
        var parts = link.Parts;
        // a join's retry: the same offer and the same shortened form again
        if (!update && parts.Out.TryGetValue(Wire.Type.Hello, out var waiting) && !waiting.Pulled)
        {
            waiting.OfferedAt = PartsNow;
            SendOffer(link, waiting);
            if (waiting.Short is { } shortened) SendFrame(NetNative.PeerServer, shortened, link);
            Log(LogLevel.Info, $"handshake: hello #{link.HelloAttempts + 1} to the server again (in parts)");
            return;
        }
        var open = Announced();
        var chans = open.Select(c => new Wire.ChannelEntry(0, c.Name, c.Version, c.Required)).ToList();
        link.HelloChannels = ChannelsKey(open);
        var max = MaxFrameBytes;
        var properties = PropertyForms(hello: true);
        link.HelloLanguage = properties.Framed.GetValueOrDefault(PlayerLanguage.Key);
        link.HelloNonce = (uint)Environment.TickCount;
        var hello = new Wire.Hello(Wire.Protocol, Game.KilnVersion, link.HelloNonce, LocalMods(client: true), chans, properties.Framed);
        var notes = new List<Action>(properties.Notes);
        var offerLeftOut = false;
        var frame = HandshakeNotes.Hold(notes, () =>
        {
            var fit = HelloFrame(hello, max, out offerLeftOut, out var fitted);
            if (fitted.Properties.Count >= Wire.MaxProperties) return fit;
            var marked = Wire.EncodeHello(fitted with { Properties = WithMark(fitted.Properties) });
            return marked.Length <= max ? marked : fit;  // the mark goes where it fits
        });
        var whole = parts.TheyTake == false ? frame : Wire.EncodeHello(hello with { Properties = WithMark(properties.Whole) });
        var differs = parts.TheyTake != false && (frame.Length > max || !frame.AsSpan().SequenceEqual(whole));
        if (frame.Length > max)
            notes.Add(() =>
            {
                if (link.TooBigLogged) return;
                link.TooBigLogged = true;
                Log(LogLevel.Warn, $"this game's Kiln handshake is {frame.Length} bytes, over the transport's {max}-byte frame, and cannot be sent: {hello.Mods.Count} mods and {chans.Count} " +
                    "channels are too many for it. " + (update ? "The server keeps what this game announced before" : "Kiln and its mods stay off on this server; fewer mods bring them back"));
            });
        if (offerLeftOut)
            notes.Add(() =>
            {
                if (link.OfferLeftOutLogged) return;
                link.OfferLeftOutLogged = true;
                Log(LogLevel.Warn, $"boot content: the hello exceeds its {max}-byte frame or {Wire.MaxProperties}-property limit with the offer to compare boot content without personal " +
                                   "resource patches: that offer is not sent, so the server compares boot content with personal resource patches counted");
            });
        var channels = chans.Select(c => c.Name + "\0" + c.Version).ToHashSet(StringComparer.Ordinal);
        var attempt = $"handshake: hello #{link.HelloAttempts + 1} to the server ({hello.Mods.Count} mod(s), {chans.Count} channel(s))";
        if (differs && whole.Length <= HandshakeParts.MaxWhole)
        {
            parts.HeldNotes = notes;  // said only if the server turns out to get the shortened form alone
            var o = Offer(link, Wire.Type.Hello, whole, link.State == NetPeerState.Connecting && frame.Length <= max ? frame : null);
            o.Channels = channels;
            if (o.Short is not null) SendFrame(NetNative.PeerServer, frame, link);
            if (!update) Log(LogLevel.Info, $"{attempt}, in parts: {whole.Length} bytes");
            return;
        }
        parts.Out.Remove(Wire.Type.Hello);
        parts.HeldNotes = null;
        HandshakeNotes.Run(notes);
        if (differs)
            HandshakeFit.Warn("hello over the limit", $"handshake: this game's HELLO is {whole.Length} bytes, over the {HandshakeParts.MaxWhole}-byte limit of one in parts: " +
                "it goes shortened to one frame");
        var rc = SendFrame(NetNative.PeerServer, frame, link);
        if (!update) Log(LogLevel.Info, $"{attempt}, rc {rc}");
        if (rc == NetNative.Ok) parts.Acked = channels;  // else the server knows the channels it knew
    }

    /// <summary>The channels a HELLO names, as one comparable string (name and version, in the registry's order).</summary>
    private static string ChannelsKey(IReadOnlyList<NetChannel> open) => string.Join('\n', open.Select(c => c.Name + "\0" + c.Version));

    private static int _helloCutLogged;

    /// <summary>The HELLO's frame within <paramref name="max"/> bytes. A HELLO is one frame (kiln.net refuses one over its max frame,
    /// and a client whose HELLO never arrives takes the server for a vanilla one). The registry part's fields
    /// (<see cref="BootGate.RegistryFieldsKey"/>, 0.2.0-dev.32) only name the fields of a values difference: a HELLO they would push
    /// past the frame carries as many as fit (the count still says how many there are), or none. The name lists go next, the largest
    /// first (<see cref="HandshakeFit.WithoutNameList"/>): they too only word a refusal. Then the game language
    /// (<see cref="PlayerLanguage.Key"/>, 0.2.0-dev.33.23; it only chooses texts). The offer to compare boot content without personal resource
    /// patches (<see cref="BootGate.PersonalKey"/> and <see cref="BootGate.SharedKey"/>, EMBER #11) decides a join, so it goes after all of
    /// those, and whole or not at all: a HELLO that exceeds its byte or property-count limit with it goes without both keys
    /// (<paramref name="offerLeftOut"/>), and the server compares kiln.boot. Then mods' own properties past the count limit, and last the list
    /// of doors (<see cref="HandshakeFit.DoorList"/>), which can decide a join too. What is left (hashes, mods, channels) is never cut: a HELLO still over the frame cannot be sent, and SendHello says so.</summary>
    internal static byte[] HelloFrame(Wire.Hello hello, int max, out bool offerLeftOut) => HelloFrame(hello, max, out offerLeftOut, out _);

    // fitted: the hello the frame encodes
    private static byte[] HelloFrame(Wire.Hello hello, int max, out bool offerLeftOut, out Wire.Hello fitted)
    {
        offerLeftOut = false;
        var frame = FitRegistryFields(hello, max, out var propertyCount, out fitted);
        while (frame.Length > max && HandshakeFit.WithoutNameList(hello.Properties) is { } shorter)
        {
            hello = hello with { Properties = shorter };
            frame = FitRegistryFields(hello, max, out propertyCount, out fitted);
        }
        if (frame.Length <= max && propertyCount <= Wire.MaxProperties) return frame;
        if (hello.Properties.ContainsKey(PlayerLanguage.Key))
        {
            var lean = new Dictionary<string, string>(hello.Properties, StringComparer.Ordinal);
            lean.Remove(PlayerLanguage.Key);
            hello = hello with { Properties = lean };
            frame = FitRegistryFields(hello, max, out propertyCount, out fitted);
            if (frame.Length <= max && propertyCount <= Wire.MaxProperties) return frame;
        }
        if (hello.Properties.ContainsKey(BootGate.PersonalKey) || hello.Properties.ContainsKey(BootGate.SharedKey))
        {
            var props = new Dictionary<string, string>(hello.Properties, StringComparer.Ordinal);
            props.Remove(BootGate.PersonalKey);
            props.Remove(BootGate.SharedKey);
            offerLeftOut = true;
            hello = hello with { Properties = props };
            frame = FitRegistryFields(hello, max, out propertyCount, out fitted);
        }
        if (propertyCount > Wire.MaxProperties)
        {
            hello = hello with { Properties = HandshakeFit.WithinCount(hello.Properties) };
            frame = FitRegistryFields(hello, max, out _, out fitted);
        }
        return frame.Length > max && HandshakeFit.WithoutDoorList(hello.Properties) is { } without
            ? FitRegistryFields(hello with { Properties = without }, max, out _, out fitted) : frame;
    }

    /// <inheritdoc cref="HelloFrame(Wire.Hello, int, out bool)"/>
    internal static byte[] HelloFrame(Wire.Hello hello, int max) => HelloFrame(hello, max, out _);

    private static byte[] FitRegistryFields(Wire.Hello hello, int max, out int propertyCount, out Wire.Hello fitted)
    {
        propertyCount = hello.Properties.Count;
        fitted = hello;
        var frame = Wire.EncodeHello(hello);
        if (frame.Length <= max || !hello.Properties.TryGetValue(BootGate.RegistryFieldsKey, out var fields)) return frame;
        var props = new Dictionary<string, string>(hello.Properties, StringComparer.Ordinal);
        props.Remove(BootGate.RegistryFieldsKey);
        var without = Wire.EncodeHello(hello with { Properties = props });
        // the property's key, two length prefixes and a property count that may take one more byte
        var room = max - without.Length - BootGate.RegistryFieldsKey.Length - 2 - 3 - 1;
        var result = without;
        fitted = hello with { Properties = new Dictionary<string, string>(props, StringComparer.Ordinal) };
        if (BootGate.CutRegistryFields(fields, room) is { } cut)
        {
            props[BootGate.RegistryFieldsKey] = cut;
            var shorter = Wire.EncodeHello(hello with { Properties = props });
            if (shorter.Length <= max) (result, fitted) = (shorter, hello with { Properties = props });
        }
        if (result == without) propertyCount--;
        var none = result == without;
        HandshakeNotes.Say(() =>
        {
            if (Interlocked.Exchange(ref _helloCutLogged, 1) == 0)
                Log(LogLevel.Info, $"handshake: the hello would be {frame.Length} bytes, over the {max}-byte frame: the registry part's field names " +
                    (none ? "are left out" : "are cut to fit") + " (a values difference is still refused or warned; it may name fewer fields)");
        });
        return result;
    }

    /// <summary><paramref name="whole"/>: the frame came in parts.</summary>
    private static void ClientFrame(Wire.Type type, ReadOnlySpan<byte> frame, bool whole = false)
    {
        if (_link is not { } link) return;
        var parts = link.Parts;
        switch (type)
        {
            case Wire.Type.Offer:
            case Wire.Type.Pull:
            case Wire.Type.Part:
                try
                {
                    if (type == Wire.Type.Offer) ClientOffer(link, frame);
                    else if (type == Wire.Type.Pull) ClientPull(link, frame);
                    else ClientPart(link, frame);
                }
                catch (NetFormatException e)
                {
                    Log(LogLevel.Warn, $"bad handshake frame: {e.Message}");
                }
                break;
            case Wire.Type.Welcome:
            {
                if (!whole) parts.In = null;  // a WELCOME in one frame is newer than whatever is on its way
                Wire.Welcome w;
                try { w = Wire.DecodeWelcome(frame, whole); }
                catch (Exception e)
                {
                    // said once per connection: the three HELLOs get the same answer
                    if (!link.BadWelcomeLogged)
                        Log(LogLevel.Warn, $"the server answered the Kiln handshake, but this Kiln cannot read the answer ({e.Message}): " +
                            (link.State == NetPeerState.Ready ? "this update is ignored" : "Kiln and its mods stay off on this server"));
                    link.BadWelcomeLogged = true;
                    return;
                }
                SayLeftOut(link, "the server's", w.LeftOut);
                var first = link.State != NetPeerState.Ready;
                link.KilnVersion = w.KilnVersion;
                link.Mods = w.Mods.Select(m => new NetRemoteMod(m.Id, m.Version, m.Side)).ToList();
                link.Properties = w.Properties;
                link.Warnings = w.Warnings;
                // effect replay sync (ReplayGate): the server asks this game to opt in what it replays; a restart applies it
                if (w.Properties.GetValueOrDefault(ReplayGate.SyncKey) == "1")
                {
                    if (ReplayGate.Follow(w.Properties.GetValueOrDefault(ReplayGate.Key), out var replayError) is { } followed)
                    {
                        link.Warnings = [.. w.Warnings, followed];
                        Log(LogLevel.Warn, "effect replay sync: " + followed);
                    }
                    else if (replayError is not null) Log(LogLevel.Warn, "effect replay sync: " + replayError);
                }
                var named = link.HelloChannels.Split('\n').ToHashSet(StringComparer.Ordinal);
                if (w.Properties.ContainsKey(HandshakeParts.Mark))
                {
                    parts.TheyTake = true;
                    parts.Acked ??= named;  // it read the shortened HELLO: the offer beside it was lost, and goes again
                    if (parts.Out.TryGetValue(Wire.Type.Hello, out var unpulled)) unpulled.Short = null;  // offered again without one
                }
                else
                {
                    // a 33.x server: it read the shortened HELLO, and takes nothing in parts
                    parts.TheyTake = false;
                    if (parts.HeldNotes is { } notes) HandshakeNotes.Run(notes);
                    parts.Drop();
                    parts.Acked = named;
                }
                if (!parts.Open) parts.Deadline = null;
                _serverTable = w.Channels.ToList();
                link.State = NetPeerState.Ready;
                // A channel opened while connecting, after the last HELLO went out, was announced by nothing: the server would drop
                // its messages although this side's table (and Ready) says it reaches the server. The update goes before any
                // handler can send on it. From here on, a channel opened anywhere sends its own update (OnChannelsChanged).
                // So does one that only a retry of the HELLO named, when the WELCOME in parts answers the HELLO before it, unless that
                // retry is itself on its way in parts.
                if (first && (link.HelloChannels != ChannelsKey(Announced()) ||
                              whole && w.Nonce != link.HelloNonce && !parts.Out.ContainsKey(Wire.Type.Hello))) UpdateHello(link);
                var added = RemapClientChannels(link);
                _serverAdvert = NetAdvertise.Parse(w.Properties, w.KilnVersion);
                if (first)
                {
                    // personal resource patches (EMBER #11): a server that did not compare boot content without them counts them
                    foreach (var line in BootGate.AfterWelcome(w.Properties, w.Mods)) Log(LogLevel.Warn, line);
                    Log(LogLevel.Info, $"server speaks Kiln {w.KilnVersion} (policy {w.Policy}): {link.Channels.Count} shared channel(s)" +
                                       (w.Warnings.Count > 0 ? "; " + string.Join("; ", w.Warnings.Take(4)) : ""));
                    LastServer.Record(_serverAdvert.Present ? "welcome" : "vanilla", null, _serverAdvert, w.KilnVersion);
                    ServerReadyHandlers.Raise(h => h(link), "Network.ServerReady");
                }
                NetChannelReady.Raise(link, added);  // after Network.ServerReady: each channel that reaches the server now
                break;
            }
            case Wire.Type.Channels:
            {
                List<NetChannel> added;
                try
                {
                    if (!whole && parts.In is { What: Wire.Type.Channels }) parts.In = null;  // this table is newer
                    var r = new NetReader(frame[Wire.HeaderSize..]);
                    _serverTable = Wire.ReadChannels(ref r, whole: whole);
                    added = RemapClientChannels(link);
                }
                catch (Exception e)
                {
                    Log(LogLevel.Warn, $"bad channel table: {e.Message}");
                    break;
                }
                NetChannelReady.Raise(link, added);
                break;
            }
            case Wire.Type.Reject:
            {
                Wire.Reject j;
                try { j = Wire.DecodeReject(frame); }
                catch (Exception) { j = new Wire.Reject(DefaultRefusalReason, []); }
                link.State = NetPeerState.Rejected;
                parts.Drop();
                NetLibrarySession.Reserved?.CloseClient();
                link.Properties = j.Properties;
                _serverAdvert = NetAdvertise.Parse(j.Properties, null);
                Log(LogLevel.Warn, $"the server refused this client: {j.Reason}");
                LastServer.Record("rejected", j.Reason, _serverAdvert, null, j.Details);
                RejectedHandlers.Raise(h => h(j.Reason, j.Details), "Network.Rejected");
                break;
            }
            case Wire.Type.Data:
            case Wire.Type.Fragment:
                if (link.State == NetPeerState.Ready) ReceiveData(link, type, frame, NetDirection.ToClient);
                break;
            case Wire.Type.Ping:
                Pong(link, frame);
                break;
            case Wire.Type.Pong:
                HandlePong(link, frame);
                break;
        }
        if (!_clientTickHooked) ClientTimers();
    }

    /// <summary>The channels this game shares with its server again; returns the ones it did not share before. In a world this game
    /// hosts the server is this process: every channel open here is the server's too, under its own id, at once, without
    /// waiting for the server's channel table (before 0.2.0-dev.32.1 a channel opened after the WELCOME reached the hosted server
    /// only once a CHANNELS frame arrived, which the game's own receive loop could free; EMBER #5).</summary>
    private static List<NetChannel> RemapClientChannels(NetPeer link)
    {
        var hosted = HostingHere;
        lock (Lock)
        {
            // A mod can open a channel while the main thread processes WELCOME or CHANNELS.
            // Serialize the writers and publish complete dictionaries to the send and receive paths.
            var before = link.Channels;
            var routes = new Dictionary<string, ushort>(StringComparer.Ordinal);
            var names = new Dictionary<ushort, string>();
            var added = new List<NetChannel>();
            void Include(NetChannel ch, ushort id)
            {
                routes[ch.Name] = id;
                names[id] = ch.Name;
                if (!before.ContainsKey(ch.Name)) added.Add(ch);
            }
            if (hosted)
            {
                foreach (var ch in Open_) Include(ch, ch.ServerId);
            }
            else
            {
                var known = link.Parts.Acked;  // not one opened since the last HELLO the server has: it would drop its messages
                foreach (var e in _serverTable)
                    if (ByName(e.Name) is { } ch && ch.Version == e.Version && known?.Contains(ch.Name + "\0" + ch.Version) != false) Include(ch, e.Id);
            }
            link.ChannelNames = names;
            link.Channels = routes;
            NetLibrarySession.Reserved?.MappedClient(link);
            return added;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Data

    private const int DataHeader = Wire.HeaderSize + 4;              // + u16 channel, u16 message
    private const int FragHeader = Wire.HeaderSize + 2 + 4 + 2 + 2;  // + u16 channel, u32 seq, u16 index, u16 count
    private const int FragFirstExtra = 2 + 4;                        // u16 message, u32 total

    private static int SendFrame(uint peer, ReadOnlySpan<byte> frame, NetPeer? p)
    {
        var rc = NetNative.Send(peer, frame);
        if (rc == NetNative.Ok)
        {
            Interlocked.Increment(ref _framesOut);
            if (p != null)
            {
                p.BytesOut += frame.Length;
                Interlocked.Increment(ref p.FramesOutCount);
            }
        }
        return rc;
    }

    private static bool SendEncoded(uint peer, NetPeer p, ushort channelId, Encoded e)
    {
        var max = (int)NetNative.MaxFrame;
        if (e.Body.Length > _config.MaxMessageBytes) return false;
        if (DataHeader + e.Body.Length <= max)
        {
            var w = Wire.Begin(Wire.Type.Data, DataHeader + e.Body.Length);
            w.UInt16(channelId).UInt16(e.Message).Raw(e.Body);
            if (SendFrame(peer, w.WrittenSpan, p) != NetNative.Ok) return false;
        }
        else
        {
            var chunk0 = max - FragHeader - FragFirstExtra;
            var chunk = max - FragHeader;
            var count = 1 + (e.Body.Length - chunk0 + chunk - 1) / chunk;
            if (count > ushort.MaxValue) return false;
            var seq = ++p.NextSeq;
            var off = 0;
            for (var i = 0; i < count; i++)
            {
                var n = Math.Min(i == 0 ? chunk0 : chunk, e.Body.Length - off);
                var w = Wire.Begin(Wire.Type.Fragment, max);
                w.UInt16(channelId).UInt32(seq).UInt16((ushort)i).UInt16((ushort)count);
                if (i == 0) w.UInt16(e.Message).UInt32((uint)e.Body.Length);
                w.Raw(e.Body.AsSpan(off, n));
                off += n;
                if (SendFrame(peer, w.WrittenSpan, p) != NetNative.Ok) return false;
            }
        }
        p.MessagesOut++;
        return true;
    }

    public static bool SendToPeer(NetChannel ch, NetPeer p, Encoded e)
    {
        if (ch.Closed || p.State != NetPeerState.Ready || p.IsServer) return false;
        if (!p.Channels.TryGetValue(ch.Name, out var id)) return false;
        if (!SendEncoded(p.Id, p, id, e)) return false;
        ch.MessagesOut++;
        ch.BytesOut += e.Body.Length;
        return true;
    }

    public static bool SendToServer(NetChannel ch, Encoded e)
    {
        if (ch.Closed) return false;
        if (NetHiddenFallback.Applies(ch, _link))  // the channel asked, and the server cannot carry it
        {
            if (!NetHiddenFallback.Send(ch, e.Message, e.Body)) return false;
            ch.MessagesOut++;
            ch.BytesOut += e.Body.Length;
            return true;
        }
        if (_link is not { State: NetPeerState.Ready } link) return false;
        if (!link.Channels.TryGetValue(ch.Name, out var id)) return false;
        lock (link)
        {
            if (!SendEncoded(NetNative.PeerServer, link, id, e)) return false;
        }
        ch.MessagesOut++;
        ch.BytesOut += e.Body.Length;
        return true;
    }

    private static NetChannel? ChannelForWire(NetPeer p, ushort id, NetDirection dir)
    {
        if (dir == NetDirection.ToServer)
        {
            var ch = ByServerId(id);
            return ch != null && p.Channels.ContainsKey(ch.Name) ? ch : null;
        }
        return p.ChannelNames.TryGetValue(id, out var name) ? ByName(name) : null;
    }

    private static void ReceiveData(NetPeer p, Wire.Type type, ReadOnlySpan<byte> frame, NetDirection dir)
    {
        ushort chanId, msgId;
        byte[] body;
        try
        {
            var r = new NetReader(frame[Wire.HeaderSize..]);
            chanId = r.UInt16();
            // Every part of a library message carries its own negotiation identity. Generic
            // fragments only carry a sequence number and must never reach this dispatcher.
            if (type == Wire.Type.Fragment && NetLibrarySession.Reserved is { } session &&
                (dir == NetDirection.ToServer ? chanId == session.ChannelId :
                    p.ChannelNames.GetValueOrDefault(chanId) == LibraryProtocol.Channel))
            {
                CountDrop(p, "library fragments require a traffic generation");
                return;
            }
            if (type == Wire.Type.Data)
            {
                msgId = r.UInt16();
                body = r.Rest().ToArray();
            }
            else
            {
                var seq = r.UInt32();
                var index = r.UInt16();
                var count = r.UInt16();
                if (count == 0 || index >= count) throw new NetFormatException("bad fragment index");
                if (!p.Partial.TryGetValue(seq, out var part))
                {
                    if (index != 0)
                    {
                        // first fragment lost or reordered: keep a placeholder only when it can still complete
                        CountDrop(p, "fragment before its first");
                        return;
                    }
                    var m = r.UInt16();
                    var total = (int)r.UInt32();
                    if (total > _config.MaxMessageBytes || total < 0) { CountDrop(p, $"message of {total} bytes over the limit"); return; }
                    if (p.Partial.Count >= 16) { CountDrop(p, "too many partial messages"); return; }
                    part = new NetPeer.Reassembly(chanId, m, total, count);
                    p.Partial[seq] = part;
                }
                else if (index == 0)
                {
                    r.UInt16();
                    r.UInt32();
                }
                if (part.Have.Length != count || part.Have[index]) { CountDrop(p, "duplicate fragment"); return; }
                var chunk = r.Rest();
                if (part.Filled + chunk.Length > part.Buffer.Length)
                {
                    // kiln.net pads every game-transport frame to a multiple of 4 bytes (the game's bit writers flush
                    // 32-bit words): the last fragment may carry up to 3 zero bytes past the message's end. Seen with a
                    // real client; the lab transport does not pad.
                    var excess = part.Filled + chunk.Length - part.Buffer.Length;
                    if (part.Received + 1 == count && TransportPadding.Is(chunk[^excess..])) chunk = chunk[..^excess];
                    else { p.Partial.Remove(seq); CountDrop(p, "fragment overflow"); return; }
                }
                // fragments arrive in order on a reliable channel; place them sequentially
                chunk.CopyTo(part.Buffer.AsSpan(part.Filled));
                part.Filled += chunk.Length;
                part.Have[index] = true;
                part.Received++;
                if (part.Received < count) return;
                p.Partial.Remove(seq);
                if (part.Filled != part.Buffer.Length) { CountDrop(p, "short message"); return; }
                msgId = part.Message;
                body = part.Buffer;
            }
        }
        catch (NetFormatException e)
        {
            CountDrop(p, e.Message);
            return;
        }
        // A message of one frame still has the transport's padding on it (a fragmented one was cut above), so one of
        // exactly a limit arrives up to 3 zero bytes over it.
        var padding = type == Wire.Type.Data ? 3 : 0;
        if (body.Length > _config.MaxMessageBytes + padding) { CountDrop(p, "message over the limit"); return; }
        var ch = ChannelForWire(p, chanId, dir);
        if (ch is null) return;  // a channel closed meanwhile
        p.MessagesIn++;
        p.BytesIn += body.Length;
        ch.MessagesIn++;
        ch.BytesIn += body.Length;
        if (body.Length > ch.MaxMessageBytes)
        {
            if (padding == 0 || !TransportPadding.Is(body.AsSpan(ch.MaxMessageBytes))) { CountDrop(p, $"message over {ch.Name}'s limit"); return; }
            body = body[..ch.MaxMessageBytes];  // the handler never sees more than the channel's limit
        }
        Hand(ch, new NetContext(ch, p, dir), msgId, body, dir, p.Name);
    }

    /// <summary>A message another player's game sent over hidden lines (<see cref="NetHiddenFallback"/>): it is handled as
    /// one to a client, and counted on the channel only (the server sent nothing).</summary>
    internal static void ReceiveHidden(NetChannel ch, NetPeer server, EntityId sender, ushort msgId, byte[] body)
    {
        if (body.Length > _config.MaxMessageBytes || body.Length > ch.MaxMessageBytes) return;
        ch.MessagesIn++;
        ch.BytesIn += body.Length;
        Hand(ch, new NetContext(ch, server, NetDirection.ToClient) { HiddenSender = sender }, msgId, body, NetDirection.ToClient,
            "another player");
    }

    // One whole message of a channel to the code that registered it.
    private static void Hand(NetChannel ch, NetContext ctx, ushort msgId, byte[] body, NetDirection dir, string from)
    {
        NetChannel.MessageType? mt;
        NetRawHandler? raw;
        ModContext? rawOwner;
        lock (Lock)  // together: a mod's unload (NetChannel.Forget) clears the raw handler and its owner at once
        {
            ch.ById.TryGetValue(msgId, out mt);
            raw = ch.Raw;
            rawOwner = ch.RawOwner;
        }
        if (mt is null)
        {
            if (raw is not null) NetModCalls.Invoke(rawOwner, () => raw(ctx, msgId, body), $"{ch.Name} raw handler");
            return;
        }
        if ((mt.Direction & dir) == 0 || mt.Handler is null) return;
        object message;
        try
        {
            message = mt.Decode(body);
        }
        catch (Exception e)
        {
            ch.DecodeErrors++;
            if (ch.DecodeErrors <= 5) LogPeer(LogLevel.Warn, $"{ch.Name}: cannot decode {mt.Type.Name} from {from}: {e.Message}");
            return;
        }
        NetModCalls.Invoke(mt.Owner, () => mt.Handler(message, ctx), $"{ch.Name} {mt.Type.Name} handler");
    }

    private static void ExpirePartial(NetPeer p, DateTime now)
    {
        if (p.Partial.Count == 0) return;
        foreach (var k in p.Partial.Where(kv => (now - kv.Value.Started).TotalSeconds > 15).Select(kv => kv.Key).ToList())
        {
            p.Partial.Remove(k);
            CountDrop(p, "incomplete message timed out");
        }
    }

    private static void Ping(NetPeer p)
    {
        p.PingNonce = (uint)Random.Shared.Next();
        p.PingSentAt = DateTime.UtcNow;
        var w = Wire.Begin(Wire.Type.Ping, 16);
        w.UInt32(p.PingNonce).UInt64((ulong)Environment.TickCount64);
        SendFrame(p.Id, w.WrittenSpan, p);
    }

    private static void Pong(NetPeer p, ReadOnlySpan<byte> frame)
    {
        if (frame.Length < Wire.HeaderSize + 12) return;
        var w = Wire.Begin(Wire.Type.Pong, 16);
        w.Raw(frame.Slice(Wire.HeaderSize, 12));
        SendFrame(p.Id, w.WrittenSpan, p);
    }

    private static void HandlePong(NetPeer p, ReadOnlySpan<byte> frame)
    {
        try
        {
            var r = new NetReader(frame[Wire.HeaderSize..]);
            var nonce = r.UInt32();
            var sent = (long)r.UInt64();
            if (nonce == p.PingNonce) p.RoundTrip = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - sent));
        }
        catch (NetFormatException)
        {
        }
    }

    public static NetworkStatus Status()
    {
        var s = NetNative.ReadStatus();
        var peers = ServerPeers();
        return new NetworkStatus(NetNative.Available, s is { } a && (a.Roles & NetNative.RoleServer) != 0,
            s is { } b && (b.Roles & NetNative.RoleClient) != 0, s is { Lab: 1 }, peers.Count + (_link != null ? 1 : 0),
            peers.Count(p => p.State == NetPeerState.Ready) + (_link is { State: NetPeerState.Ready } ? 1 : 0),
            AllChannels().Count, s?.MaxFrame ?? 0, Interlocked.Read(ref _framesIn), Interlocked.Read(ref _framesOut),
            (long)(s?.RxBytes ?? 0), (long)(s?.TxBytes ?? 0), (long)(s?.Dropped ?? 0), (long)(s?.SendFailures ?? 0), _configError);
    }
}

/// <summary>Started by Kiln's service autostart (or the first use): subscribes to kiln.net so the server answers
/// handshakes even when no mod opened a channel.</summary>
internal static class NetworkStartup
{
    static NetworkStartup()
    {
        NetworkCaps.Rows.Ensure();  // the net.* features lowered when kiln.net is missing (docs/kiln/services/caps.md)
        NetAdmission.Rows.Ensure();  // net.admission, net.gate.hold_all
        NetEngine.EnsureStarted();
        // read off the tick now, not at the first REJECT/WELCOME on the tick (HTR, 2026-12-10: a first read there waits for a
        // slow disk); NetEngine's own network.json read above runs here, at the start, before the world steps
        NetAdvertise.WatchFiles();
        NetAdvertise.PrimeServerId();  // the server id file too (read at the first WELCOME/REJECT otherwise)
        PlayerGate.Start();  // Players.Kick, the ban list, PlayerLoginEvent (docs/kiln/services/players.md)
        PlayerLanguage.Start();  // Players.LanguageOf: the game language a player's Kiln game reported
        ConfigSync.Start();  // docs/kiln/sync.md
        PlayerSettingsSync.Start();  // docs/kiln/config.md "Settings the server reads for each player"
        SteamGuardRelay.Start();  // both sides, before any hello: a client's hello lists its channels
        GateNet.Start();  // kiln:gate (the Gate in multiplayer), both sides, before any hello as well
        PlayerHoldProjection.Start();
        PlayerStepProjection.Start();
        VoxelStoreGate.Start();  // dynamic Solid VoxelStore handshake & vanilla-envelope admission (0.2.0-dev.33.10)
    }
}
