// SPDX-License-Identifier: MIT
namespace Kiln;

// Message 1: a client gets only its own candidate. It never tells the server who
// it hit. Both worlds still need a matching page and the game's own input.
// Message 2: who hangs on a line, to every screen near (GrappleLines.cs).
internal static class AnchorSync
{
    private const string Name = "kiln:grapple-points";
    private static NetChannel? _channel;
    private static ulong _sequence, _last;
    private static uint _world;
    private static NetPeer? _source;
    private static GrappleStages? _screen;
    private static IDisposable? _tick;

    internal static void Start()
    {
        if (_channel != null || !Network.Available) return;
        try
        {
            _channel = Network.Channel(Name, "1", required: false)
                .Register<GrappleFrame>(1, static (f, w) => f.Encode(w), GrappleFrame.Decode, Receive, NetDirection.ToClient)
                .Register<GrappleNews>(2, static (n, w) => n.Encode(w), GrappleNews.Decode, static (n, ctx) =>
                {
                    if (!ServerWorldLinks.Here && ctx.Sender.IsServer && ReferenceEquals(Network.Server, ctx.Sender)) GrappleLines.Heard(n);
                }, NetDirection.ToClient);
            Network.Disconnected += static peer => Left(peer.IsServer);
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Moving grapple points unavailable for joined players. {e.Message}");
        }
    }

    // On a host every guest who leaves comes by here too.
    internal static void Left(bool server)
    {
        if (server) GrappleLines.Clear();
    }

    internal static ulong Next() => ++_sequence;

    internal static NetPeer? Peer(EntityId p) =>
        _channel != null && Network.PeerOf(p) is { State: NetPeerState.Ready, IsServer: false } peer &&
        peer.HasChannel(Name) ? peer : null;

    internal static void Send(GrappleFrame frame)
    {
        if (Peer(frame.Player) is { } peer) _channel?.SendTo(peer, frame);
    }

    /// <summary>To every screen near, a host's own too. A rope never costs the pull.</summary>
    internal static void Tell(GrappleNews news, WorldPosition at)
    {
        try
        {
            if (Game.IsHost) GrappleLines.Heard(news);
            _channel?.SendNear(at, RiderViews.Near, news);
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Debug, $"grapple points: could not tell who is on a line. {e.Message}");
        }
    }

    private static void Receive(GrappleFrame f, NetContext ctx)
    {
        var peer = ctx.Sender;
        if (ServerWorldLinks.Here || !peer.IsServer || !ReferenceEquals(Network.Server, peer) ||
            peer.State != NetPeerState.Ready || !peer.HasChannel(Name) || Client.LocalPlayer != f.Player ||
            LiveAnchorWorld.Layout() is not { } layout) return;

        if (!ReferenceEquals(_source, peer) || _world != Client.ClientWorldSession)
        {
            Stop();
            _source = peer;
            _world = Client.ClientWorldSession;
            _last = 0;
        }
        if (f.Sequence <= _last) return;
        _last = f.Sequence;
        if (f.Id == 0)
        {
            if (_screen != null && _screen.Lines.TryGetValue(f.Player, out var ended)) ended.Current = null;
            return;
        }
        _tick ??= ServiceTick.Add("grapple prediction", Tick);
        _screen ??= new(WorldKind.Prediction, layout);
        if (!_screen.Lines.TryGetValue(f.Player, out var line) || line.Id != f.Id || line.Page != f.Page || line.Current == null)
        {
            _screen.Lines.Clear();
            _screen.Lines[f.Player] = line = new(f, 0);
        }
        line.Received = Environment.TickCount64;
        // The game runs this player's own step a whole round trip before the server does: the point went on that long.
        line.Latency = peer.RoundTrip?.TotalSeconds ?? 0;
        line.Current = f;
    }

    private static void Tick(in TickInfo tick)
    {
        if (_screen == null || ServerWorldLinks.Here || !ReferenceEquals(Network.Server, _source) ||
            _source?.State != NetPeerState.Ready || _world != Client.ClientWorldSession ||
            !_screen.Lines.TryGetValue(Client.LocalPlayer, out var line))
        {
            Stop();
            return;
        }
        if (Environment.TickCount64 - line.Received > 1000) line.Current = null;
        if (line.Current == null && (line.Ended && !line.Shown || ++line.Draining > 2)) Stop();
        else _screen.Ready();
    }

    private static void Stop()
    {
        _screen?.Dispose();
        _screen = null;
        _tick?.Dispose();
        _tick = null;
    }
}
