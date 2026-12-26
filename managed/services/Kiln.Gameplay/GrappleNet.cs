// SPDX-License-Identifier: MIT
// GrappleTargets' readiness handshake: channel "kiln:grapple" v1 (not required: vanilla peers and peers without it still
// join; they stay unmatched, so every candidate of theirs keeps the game's answer on both sides).
// The client declares first. The server replies with its own rules in load order and echoes the request's
// session and sequence. No packet contains a candidate or a decision. Peer ids and player slots are reusable.
namespace Kiln;

/// <summary>One declared registration. <paramref name="Requires"/> and <paramref name="Supplied"/> are
/// <see cref="GrappleFacts"/> masks.</summary>
internal sealed record GrappleReg(string Key, string Revision, int Requires, int Supplied);

/// <summary>A side's declaration: format 1. <paramref name="Session"/> is random per process (a new server or a restarted
/// client starts its own sequence).</summary>
internal sealed record GrappleHello(int Format, long Session, long Seq, GrappleReg[] Regs, long AckSession = 0, long AckSeq = 0);

/// <summary>A declaration belongs to one assigned player. A loss is final even if the old ID returns.</summary>
internal sealed class GrapplePlayerBinding(EntityId initial)
{
    private int _ended;
    public uint Player { get; } = initial.Value;
    public bool Ended => Volatile.Read(ref _ended) != 0;
    public void End() => Interlocked.Exchange(ref _ended, 1);

    public bool Current(EntityId player)
    {
        if (!player.IsPlayer || Player != player.Value) End();
        return !Ended;
    }
}

/// <summary>Immutable registration lists with revocable connection bindings for worker reads.</summary>
internal sealed class GrapplePeers(IReadOnlyDictionary<uint, GrappleReg[]> byPlayer, int connected, GrappleReg[]? server,
    IReadOnlyDictionary<uint, GrappleHandshake.ClientDeclaration?>? sources = null, NetPeer? link = null, uint serverWorld = 0, uint clientWorld = 0,
    GrappleReg[]? acknowledged = null, long serverUntil = 0, Func<long>? clock = null, GrapplePlayerBinding? local = null,
    NetPeer[]? connections = null)
{
    public static readonly GrapplePeers Empty = new(new Dictionary<uint, GrappleReg[]>(), 0, null);

    /// <summary>Authority: the declarations of the connected clients by player id.</summary>
    public IReadOnlyDictionary<uint, GrappleReg[]> ByPlayer { get; } = byPlayer;

    /// <summary>Authority: connected clients (with or without a declaration).</summary>
    public int Connected => connections?.Count(ConnectedClient) ?? connected;

    internal static bool ConnectedClient(NetPeer peer) =>
        !peer.IsServer && peer.State is NetPeerState.Ready or NetPeerState.Vanilla;

    /// <summary>Joined client: the server's declaration, null before one arrived.</summary>
    public GrappleReg[]? Server => link is null || (local is { Ended: false } && Live(link) && Now < serverUntil) ? server : null;

    internal GrapplePeers ForLocal(EntityId player)
    {
        if (link is null) return this;  // scripted peer or no server
        if (!Live(link)) local?.End();
        return local is not null && local.Current(player) ? this : Empty;
    }

    internal GrapplePeers ForServer(NetPeer? current)
    {
        if (ReferenceEquals(current, link)) return this;
        local?.End();  // Even a transient replacement ends this exchange, including its in-flight reply.
        return Empty;
    }

    private long Now => clock?.Invoke() ?? Environment.TickCount64;

    // A worker may run between the transport retiring a peer and the next publication. Only allow a
    // live connection still owning that player. Never look up a peer by its recycled machine handle.
    internal static bool Live(NetPeer peer) => peer.State == NetPeerState.Ready && peer.HasChannel(GrappleNet.ChannelName);

    private bool Current(uint player)
    {
        if (sources is null) return true;
        if (!sources.TryGetValue(player, out var source) || source is null ||
            !source.Current(Now) || source.Player != player) return false;
        // Player assignment can change between publications. A second connection claiming
        // this slot makes the selector's player identity ambiguous, even without a hello.
        if (connections is { Length: > 1 })
            foreach (var peer in connections)
                if (!source.Owns(peer) && peer.Player.Value == player && ConnectedClient(peer)) return false;
        return true;
    }

    // Acknowledging a slot enables prediction. Use the same unique, live assignment as the selector.
    public GrappleHello? Reply(NetPeer peer, GrappleHello declaration)
    {
        var player = peer.Player.Value;
        if (sources is null || !ByPlayer.ContainsKey(player) || !Current(player) ||
            sources[player] is not { } request || !request.Owns(peer)) return null;
        return declaration with { AckSession = request.Hello.Session, AckSeq = request.Hello.Seq };
    }

    internal bool SameConnections(IReadOnlyList<NetPeer> peers)
    {
        if (connections is null) return peers.Count == 0;
        if (connections.Length != peers.Count) return false;
        for (var i = 0; i < connections.Length; ++i)
            if (!ReferenceEquals(connections[i], peers[i])) return false;
        return true;
    }

    internal GrapplePeers ForWorld(ClientState role, uint authority, uint prediction) =>
        (role == ClientState.Remote ? clientWorld == prediction : serverWorld == authority) ? this : Empty;

    // A host's client link and server connections share a process. Dropping a client acknowledgement
    // must not make the host refuse unrelated, still-matched players until the next service tick.
    internal GrapplePeers WithoutServer() => server is null ? this :
        new GrapplePeers(ByPlayer, connected, null, sources, serverWorld: serverWorld, clock: clock, connections: connections);

    public static bool Matches(GrappleReg r, GrappleTargets.Subscription s) =>
        r.Key == s.Key && r.Revision == s.Revision && r.Requires == (int)s.Requires && (r.Supplied & (int)s.Requires) == (int)s.Requires;

    public bool PeerMatches(uint player, GrappleTargets.Subscription s) =>
        Current(player) && ByPlayer.TryGetValue(player, out var regs) && HasMatch(regs, s);

    private static bool HasMatch(GrappleReg[] regs, GrappleTargets.Subscription s)
    {
        foreach (var r in regs)
            if (Matches(r, s)) return true;
        return false;
    }

    // A reply advertises all the server's rules, including ones this client never sent.
    // Bind prediction to the declaration actually echoed, even across a concurrent Subscribe.
    public bool Acknowledged(GrappleTargets.Subscription s) =>
        link is null || (acknowledged is not null && HasMatch(acknowledged, s));

    public bool ServerMatches(GrappleTargets.Subscription s) => Server is { } regs && HasMatch(regs, s) && Acknowledged(s);

    public GrappleReg? ServerDeclared(GrappleTargets.Subscription s) => Server is { } regs ? Array.Find(regs, r => r.Key == s.Key) : null;

    public (int Matched, int Connected) CountMatches(GrappleTargets.Subscription s) =>
        (ByPlayer.Count(pair => Current(pair.Key) && HasMatch(pair.Value, s)), Connected);
}

/// <summary>The handshake's state (no network: GrappleNet feeds it; the tests drive it). Not thread-safe: the caller locks.</summary>
internal sealed class GrappleHandshake(Func<NetPeer, ulong> assignment, Func<long>? clock = null)
{
    public const int Format = 1;

    internal const int RenewMs = 10000;
    private long Now => clock?.Invoke() ?? Environment.TickCount64;
    // A published snapshot and the handshake share the same revocation. Once either observes
    // a loss, returning to the old slot or channel cannot revive the declaration.
    internal sealed class ClientDeclaration(NetPeer peer, GrappleHello hello, long until, ulong stamp)
    {
        public readonly GrappleHello Hello = hello;
        public readonly ulong Stamp = stamp;
        private readonly GrapplePlayerBinding _binding = new(peer.Player);
        public uint Player => _binding.Player;
        public bool Owns(NetPeer connection) => ReferenceEquals(connection, peer);
        public void End() => _binding.End();

        public bool Current(long now)
        {
            if (now >= until || !GrapplePeers.Live(peer)) End();
            return _binding.Current(peer.Player);
        }
    }

    // Only the server tick may consult the live record. Workers share the revocation, never the record.
    public void ValidateAssignments()
    {
        var now = Now;
        foreach (var (peer, declaration) in _byPeer)
            if (declaration.Current(now) && assignment(peer) != declaration.Stamp) declaration.End();
    }

    public void PlayerLeft(EntityId player)
    {
        if (player.IsPlayer)
            foreach (var declaration in _byPeer.Values)
                if (declaration.Player == player.Value) declaration.End();
    }

    private readonly Dictionary<NetPeer, ClientDeclaration> _byPeer = new();
    private GrapplePlayerBinding? _local;
    private NetPeer? _link;
    private GrappleHello? _request, _server;
    private long _serverSession, _serverSeq, _requestUntil, _serverUntil;
    public long RenewAt => _requestUntil - 2 * RenewMs;
    private uint _serverWorld, _clientWorld;

    public void Worlds(uint authority, uint prediction, EntityId local = default)
    {
        if (_serverWorld != authority)
            foreach (var declaration in _byPeer.Values) declaration.End();  // retain the sequence on a surviving connection
        if (_clientWorld != prediction) ForgetServer();
        else if (_local is not null && !_local.Current(local)) InvalidateRequest();
        (_serverWorld, _clientWorld) = (authority, prediction);
    }

    public void ForgetServer()
    {
        _link = null;
        _serverSession = _serverSeq = 0;
        InvalidateRequest();
    }

    public void InvalidateRequest()
    {
        _local?.End();
        _local = null;
        _request = _server = null;
    }

    public void Request(NetPeer link, GrappleHello request, EntityId local)
    {
        if (!ReferenceEquals(link, _link)) ForgetServer();
        if (!local.IsPlayer)
        {
            InvalidateRequest();
            return;
        }
        if (_local is not null && !_local.Current(local)) InvalidateRequest();
        // A routine renewal of identical criteria keeps the last acknowledged answer while in flight.
        // Otherwise revoke the published binding too. A worker may still have the previous snapshot.
        if (!Acknowledged(link) || _request is null || request.Session != _request.Session ||
            !request.Regs.SequenceEqual(_request.Regs)) InvalidateRequest();
        _local ??= new GrapplePlayerBinding(local);
        _link = link;
        _request = request;
        _requestUntil = Now + 3 * RenewMs;
    }

    public bool HasRequest(NetPeer link) => ReferenceEquals(_link, link) && _request is not null && _local is { Ended: false };

    public bool Acknowledged(NetPeer link) => HasRequest(link) && Now < _serverUntil && _server is { } reply && reply.AckSeq == _request!.Seq;

    public bool FromClient(NetPeer peer, GrappleHello? hello)
    {
        if (peer.IsServer || !GrapplePeers.Live(peer) || hello is null || !Valid(hello)) return false;
        if (_byPeer.TryGetValue(peer, out var had) && (had.Hello.Session != hello.Session || hello.Seq <= had.Hello.Seq)) return false;
        // Keep the sequence watermark on expiry. A delayed duplicate cannot revive an old match.
        had?.End();
        // NetPeer.Player can be an estimate or the last known player of a now-empty slot.
        // A pre-spawn request leaves only a watermark. The client retries with a new sequence.
        var stamp = peer.Player.IsPlayer ? assignment(peer) : 0;
        var next = _byPeer[peer] = new ClientDeclaration(peer, hello, Now + 3 * RenewMs, stamp);
        if (stamp == 0) next.End();
        return stamp != 0;
    }

    public bool FromServer(NetPeer link, GrappleHello? hello)
    {
        if (!link.IsServer || !HasRequest(link) || !GrapplePeers.Live(link) ||
            hello is null || !Valid(hello) || _request is null || Now >= _requestUntil ||
            hello.AckSession != _request.Session || hello.AckSeq != _request.Seq) return false;
        // Dropping a match on retry or local change must not erase the live connection's watermark.
        if (_serverSession != 0 && (_serverSession != hello.Session || hello.Seq <= _serverSeq)) return false;
        (_serverSession, _serverSeq) = (hello.Session, hello.Seq);
        _server = hello;
        _serverUntil = _requestUntil;  // An unsolicited server update is not a client renewal.
        return true;
    }

    public GrapplePeers Snapshot(IReadOnlyList<NetPeer> peers)
    {
        foreach (var gone in _byPeer.Keys.Where(p => !peers.Contains(p) || p.State == NetPeerState.Closed).ToArray())
        {
            _byPeer[gone].End();
            _byPeer.Remove(gone);
        }
        var byPlayer = new Dictionary<uint, GrappleReg[]>();
        var sources = new Dictionary<uint, ClientDeclaration?>();
        foreach (var peer in peers)
        {
            var declared = _byPeer.TryGetValue(peer, out var d) && d.Current(Now);
            if (!GrapplePeers.ConnectedClient(peer)) continue;
            var player = peer.Player;
            if (!player.IsPlayer) continue;
            // During reassignment, two connections claiming the same player are ambiguous.
            if (!sources.TryAdd(player.Value, d)) byPlayer.Remove(player.Value);
            else if (declared && d!.Player == player.Value) byPlayer[player.Value] = d.Hello.Regs;
        }
        return new GrapplePeers(byPlayer, 0, _server?.Regs, sources, _link, _serverWorld, _clientWorld,
            _request?.Regs, _serverUntil, clock, _local, peers.ToArray());
    }

    private static bool Valid(GrappleHello? hello)
    {
        if (hello is not { Format: Format, Session: > 0, Seq: >= 0, Regs: { } regs }) return false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in regs)
            if (r is not { Key.Length: > 0 } || !GrappleTargets.ValidText(r.Revision, allowPunctuation: true) || !keys.Add(r.Key)
                || ((r.Requires | r.Supplied) & ~(int)GrappleTargets.AllFacts) != 0)
                return false;
        return true;
    }
}

/// <summary>The handshake at Kiln.Gameplay startup. Ready and message handlers can race the service tick.
/// Serialize publication, and send only after releasing the state lock.</summary>
internal static class GrappleNet
{
    internal const string ChannelName = "kiln:grapple";
    internal static readonly long Session = Random.Shared.NextInt64(1, long.MaxValue);
    private static readonly object Gate = new();
    private static readonly GrappleHandshake State = new(ReadAssignment);
    private static NetChannel? _channel;
    private static long _seq;
    private static bool _dirty = true;
    private static long _nextRequest;
    private static long _nextRefresh;

    private static ulong ReadAssignment(NetPeer peer)
    {
        if (!ServerWorldLinks.Here || !Players.Available) return 0;
        try
        {
            return Players.Find(peer.Player) is { InGame: true } player
                ? Assignment(peer, player, Players.Diagnostics.RawSlot(player.Slot)) : 0;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) { return 0; }
    }

    // Compare the Pre roster to the live record as in players/action_holds.cpp player_machine. A lab peer that stands in
    // for a bot's game (Network.LabStandIn) has an id of its own, and no player while it stands in for nobody.
    internal static ulong Assignment(NetPeer peer, Player player, PlayerSlotRaw? slot) =>
        player.InGame && player.Entity.IsPlayer && peer.Player == player.Entity && player.Handle != 0 &&
        slot is { State: 3 } live && (live.Peer == peer.Id || peer.IsLab) && live.Entity == player.Entity.Value &&
        live.Handle == player.Handle && live.AccountId == player.AccountId ? PlayerIdentity.SessionValue(player) : 0;

    public static void Start()
    {
        if (_channel is not null || !Network.Available) return;
        try
        {
            _channel = Network.Channel(ChannelName, "1", required: false)
                .RegisterJson<GrappleHello>(OnHello, NetDirection.Both);
            _channel.Ready += OnReady;
            Network.Disconnected += _ => Invalidate(disconnected: true);
            Events.On<PlayerLeftEvent>(static e =>
            {
                lock (Gate) State.PlayerLeft(e.Player.Entity);
            });
            GrappleTargets.Changed += Invalidate;
            ServiceTick.Add("gameplay.grapple.handshake", (in TickInfo _) => Tick());
        }
        catch (Exception ex)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"gameplay: channel {ChannelName}: {ex.Message}; Grounding Hook subscribers keep the game's answer for every peer");
        }
    }

    /// <summary>This side's declaration now (no registrations while the native link is unusable).</summary>
    internal static GrappleHello Declaration(long session, long seq)
    {
        var world = GrappleTargets.World;
        var regs = GrappleTargets.Usable(world, out _)
            ? GrappleTargets.Subscriptions.Where(s => s.Live)
                .Select(s => new GrappleReg(s.Key, s.Revision, (int)s.Requires, (int)GrappleTargets.Supplied)).ToArray()
            : [];
        return new GrappleHello(GrappleHandshake.Format, session, seq, regs);
    }

    private static GrappleHello Current() => Declaration(Session, ++_seq);

    internal static void Invalidate() => Invalidate(disconnected: false);

    private static void Invalidate(bool disconnected)
    {
        lock (Gate)
        {
            if (disconnected) State.ForgetServer();
            else State.InvalidateRequest();
            _dirty = true;
            _nextRequest = 0;
            GrappleTargets.Publish(GrappleTargets.Published.WithoutServer());
        }
    }

    private static void OnReady(NetPeer peer)
    {
        // Client Ready can run on the main thread while a hosted server owns the service tick.
        // Only signal here. The next tick sends any pending authority updates on its own thread.
        if (peer.IsServer) Invalidate();
    }

    private static void OnHello(GrappleHello hello, NetContext ctx)
    {
        var peer = ctx.Sender;
        GrappleHello? reply = null;
        lock (Gate)
        {
            // Snapshot prunes absent peers. A list captured before the lock could erase a newer hello.
            var peers = Network.Peers;
            var link = Network.Server;
            State.Worlds(Client.ServerWorldSession, Client.ClientWorldSession, GrappleTargets.World.LocalPlayer);
            if (peer.IsServer)
            {
                if (!ReferenceEquals(link, peer) || !State.FromServer(peer, hello)) return;
                _nextRequest = State.RenewAt;
            }
            else if (!peers.Contains(peer) || !State.FromClient(peer, hello)) return;
            var snapshot = State.Snapshot(peers);
            GrappleTargets.Publish(snapshot);
            if (!peer.IsServer) reply = snapshot.Reply(peer, Current());
        }
        if (reply is not null) _channel?.SendTo(peer, reply);
    }

    // The hosted server drives ServiceTick while hosting. On a joined client its own world drives it.
    // Retry a lost exchange and periodically renew a match so either side can recover from a lost update.
    private static void Tick()
    {
        try
        {
            NetPeer? link;
            GrappleHello? request = null;
            List<(NetPeer Peer, GrappleHello Reply)>? replies = null;
            lock (Gate)
            {
                var peers = Network.Peers;
                link = Network.Server;
                var now = Environment.TickCount64;
                var local = GrappleTargets.World.LocalPlayer;
                State.Worlds(Client.ServerWorldSession, Client.ClientWorldSession, local);
                if (ServerWorldLinks.Here) State.ValidateAssignments();
                if (link is null || !GrapplePeers.Live(link)) State.ForgetServer();
                else if (local.IsPlayer && (_dirty || !State.HasRequest(link) || now >= _nextRequest))
                {
                    request = Current();
                    State.Request(link, request, local);
                    _nextRequest = now + 1000;
                }
                // A newly connected peer can claim an existing slot before the periodic refresh.
                if (!_dirty && request is null && now < _nextRefresh && GrappleTargets.Published.SameConnections(peers)) return;
                var snapshot = State.Snapshot(peers);
                if (_dirty && peers.Count != 0)
                {
                    var declaration = Current();
                    foreach (var peer in peers)
                        if (snapshot.Reply(peer, declaration) is { } reply) (replies ??= []).Add((peer, reply));
                }
                _dirty = false;
                _nextRefresh = now + 500;
                GrappleTargets.Publish(snapshot);
            }
            if (request is not null && ReferenceEquals(link, Network.Server)) _channel?.SendToServer(request);
            if (replies is not null)
                foreach (var (peer, reply) in replies) _channel?.SendTo(peer, reply);
        }
        catch (Exception ex)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"gameplay: {ChannelName}: {ex.Message}");
        }
    }
}
