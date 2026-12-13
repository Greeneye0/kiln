// SPDX-License-Identifier: MIT
// GrappleTargets' readiness handshake: channel "kiln:grapple" v1 (not required: vanilla peers and peers without it still
// join; they stay unmatched, so every candidate of theirs keeps the game's answer on both sides).
//  - Each side declares its live registrations (mod id/id, revision, required facts, the facts it supplies) under its
//    process session and a sequence number that grows with every change; it sends the declaration when the channel starts
//    to reach a peer and again after a change. A side whose native link is unusable declares nothing.
//  - The authority keeps the latest declaration per connection (an older sequence of the same session is stale and
//    dropped) and maps it to the connection's player each refresh (a slot reused by another player maps to the new
//    connection only; a connection that is gone loses its declaration); a joined client keeps the server's, forgotten when
//    the connection goes. State follows connections, not the session role: a loading screen reads as the menu while the
//    channel already reaches the server.
//  - GrappleTargets reads an immutable snapshot (GrapplePeers) on the game's worker threads.
namespace Kiln;

/// <summary>One declared registration. <paramref name="Requires"/> and <paramref name="Supplied"/> are
/// <see cref="GrappleFacts"/> masks.</summary>
internal sealed record GrappleReg(string Key, string Revision, int Requires, int Supplied);

/// <summary>A side's declaration: format 1. <paramref name="Session"/> is random per process (a new server or a restarted
/// client starts its own sequence).</summary>
internal sealed record GrappleHello(int Format, long Session, long Seq, GrappleReg[] Regs);

/// <summary>What the peers declared, as GrappleTargets reads it (immutable).</summary>
internal sealed class GrapplePeers(IReadOnlyDictionary<uint, GrappleReg[]> byPlayer, int connected, GrappleReg[]? server)
{
    public static readonly GrapplePeers Empty = new(new Dictionary<uint, GrappleReg[]>(), 0, null);

    /// <summary>Authority: the declarations of the connected clients by player id.</summary>
    public IReadOnlyDictionary<uint, GrappleReg[]> ByPlayer { get; } = byPlayer;

    /// <summary>Authority: connected clients (with or without a declaration).</summary>
    public int Connected { get; } = connected;

    /// <summary>Joined client: the server's declaration, null before one arrived.</summary>
    public GrappleReg[]? Server { get; } = server;

    public static bool Matches(GrappleReg r, GrappleTargets.Subscription s) =>
        r.Key == s.Key && r.Revision == s.Revision && r.Requires == (int)s.Requires && (r.Supplied & (int)s.Requires) == (int)s.Requires;

    public bool PeerMatches(uint player, GrappleTargets.Subscription s) =>
        ByPlayer.TryGetValue(player, out var regs) && Array.Exists(regs, r => Matches(r, s));

    public bool ServerMatches(GrappleTargets.Subscription s) => Server is { } regs && Array.Exists(regs, r => Matches(r, s));

    public GrappleReg? ServerDeclared(GrappleTargets.Subscription s) => Server is { } regs ? Array.Find(regs, r => r.Key == s.Key) : null;

    public (int Matched, int Connected) CountMatches(GrappleTargets.Subscription s) =>
        (ByPlayer.Values.Count(regs => Array.Exists(regs, r => Matches(r, s))), Connected);
}

/// <summary>The handshake's state (no network: GrappleNet feeds it; the tests drive it). Not thread-safe: the caller locks.</summary>
internal sealed class GrappleHandshake
{
    public const int Format = 1;

    private readonly Dictionary<uint, (long Session, long Seq, GrappleReg[] Regs)> _byPeer = new();
    private (long Session, long Seq, GrappleReg[] Regs)? _server;

    /// <summary>The server connection ended: the server's declaration is gone.</summary>
    public void ForgetServer() => _server = null;

    /// <summary>A session ended: every declaration is gone.</summary>
    public void Reset()
    {
        _byPeer.Clear();
        _server = null;
    }

    /// <summary>A client's declaration. False when it is malformed or stale (not newer than the one kept).</summary>
    public bool FromClient(uint peer, GrappleHello? hello)
    {
        if (!Valid(hello)) return false;
        if (_byPeer.TryGetValue(peer, out var had) && had.Session == hello!.Session && hello.Seq <= had.Seq) return false;
        _byPeer[peer] = (hello!.Session, hello.Seq, hello.Regs);
        return true;
    }

    /// <summary>The server's declaration. False when it is malformed or stale.</summary>
    public bool FromServer(GrappleHello? hello)
    {
        if (!Valid(hello)) return false;
        if (_server is { } had && had.Session == hello!.Session && hello.Seq <= had.Seq) return false;
        _server = (hello!.Session, hello.Seq, hello.Regs);
        return true;
    }

    /// <summary>The snapshot for the connected clients (<paramref name="peers"/>: connection id and player; player 0
    /// while it has none). Drops the declarations of connections that are gone.</summary>
    public GrapplePeers Snapshot(IReadOnlyList<(uint Peer, uint Player)> peers)
    {
        var live = new HashSet<uint>(peers.Select(p => p.Peer));
        foreach (var gone in _byPeer.Keys.Where(k => !live.Contains(k)).ToArray()) _byPeer.Remove(gone);
        var byPlayer = new Dictionary<uint, GrappleReg[]>();
        foreach (var (peer, player) in peers)
            if (player != 0 && _byPeer.TryGetValue(peer, out var d))
                byPlayer[player] = d.Regs;
        return new GrapplePeers(byPlayer, peers.Count, _server?.Regs);
    }

    private static bool Valid(GrappleHello? hello)
    {
        if (hello is not { Format: Format, Session: > 0, Seq: >= 0, Regs: { } regs }) return false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in regs)
            if (r is not { Key.Length: > 0, Revision.Length: > 0 and <= 64 } || !keys.Add(r.Key)
                || ((r.Requires | r.Supplied) & ~(int)GrappleTargets.AllFacts) != 0)
                return false;
        return true;
    }
}

/// <summary>The handshake on the network (Kiln.Gameplay's start). Sends on the service tick (the server's tick thread)
/// and from the channel's Ready; receives on the channel's threads; one lock.</summary>
internal static class GrappleNet
{
    internal const string ChannelName = "kiln:grapple";
    internal static readonly long Session = Random.Shared.NextInt64(1, long.MaxValue);
    private static readonly object Gate = new();
    private static readonly GrappleHandshake State = new();
    private static NetChannel? _channel;
    private static long _seq;
    private static int _dirty;
    private static long _nextRefresh;

    public static void Start()
    {
        if (_channel is not null || !Network.Available) return;
        try
        {
            _channel = Network.Channel(ChannelName, "1", required: false)
                .RegisterJson<GrappleHello>(OnHello, NetDirection.Both);
            _channel.Ready += OnReady;
            Network.Disconnected += _ =>
            {
                lock (Gate) State.ForgetServer();
                Refresh(force: true);
            };
            GrappleTargets.Changed += () => Interlocked.Exchange(ref _dirty, 1);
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
            ? GrappleTargets.Subscriptions.Where(s => Volatile.Read(ref s.Active) != 0)
                .Select(s => new GrappleReg(s.Key, s.Revision, (int)s.Requires, (int)GrappleTargets.Supplied)).ToArray()
            : [];
        return new GrappleHello(GrappleHandshake.Format, session, seq, regs);
    }

    private static GrappleHello Current() => Declaration(Session, Interlocked.Read(ref _seq));

    // A connection's first send. The state is not cleared here: the peer's own declaration may be handled first.
    private static void OnReady(NetPeer peer)
    {
        try
        {
            if (peer.IsServer) _channel?.SendToServer(Current());
            else _channel?.SendTo(peer, Current());
        }
        catch (Exception ex)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"gameplay: {ChannelName} to {peer.Name}: {ex.Message}");
        }
    }

    private static void OnHello(GrappleHello hello, NetContext ctx)
    {
        bool taken;
        lock (Gate) taken = ctx.Sender.IsServer ? State.FromServer(hello) : State.FromClient(ctx.Sender.Id, hello);
        if (taken) Refresh(force: true);
    }

    private static void Tick()
    {
        try
        {
            if (Interlocked.Exchange(ref _dirty, 0) != 0)
            {
                Interlocked.Increment(ref _seq);
                var hello = Current();
                _channel?.SendToAll(hello);  // the connected clients (none on a joined client)
                if (_channel is { ReachesServer: true }) _channel.SendToServer(hello);
            }
            Refresh(force: false);
        }
        catch (Exception ex)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"gameplay: {ChannelName}: {ex.Message}");
        }
    }

    /// <summary>A new snapshot for GrappleTargets: at once after a message, else every half second (players get their
    /// ids after the handshake; connections go).</summary>
    private static void Refresh(bool force)
    {
        var now = Environment.TickCount64;
        if (!force && now < Volatile.Read(ref _nextRefresh)) return;
        Volatile.Write(ref _nextRefresh, now + 500);
        var peers = Network.Peers.Where(p => !p.IsServer && p.State is NetPeerState.Ready or NetPeerState.Vanilla)
            .Select(p => (p.Id, p.Player.Value)).ToList();
        var reaches = _channel is { ReachesServer: true };
        lock (Gate)
        {
            if (!reaches) State.ForgetServer();
            GrappleTargets.Publish(State.Snapshot(peers));  // under the lock: an older snapshot never replaces a newer one
        }
    }
}
