// SPDX-License-Identifier: MIT
// The channel kiln:gate v1 (DESIGN 2.6, 2.7): the Gate in multiplayer. Not required: a game without it (an older Kiln, no
// Kiln) is unaffected, and a server without it refuses a client's writes of server-owned fields (gate:server_owned), as
// the client's own Gate does when the channel is not open.
// Messages (bodies; integers little-endian, strings as in docs/kiln/network.md):
//   1 client -> server  request:  str request (JSON, the core's form: ticket, ref, kind, op, value, json, removal, mod)
//   2 server -> client  result:   u64 ticket, u32 outcome (KILN_GATE_APPLIED .. UNCERTAIN), str reason
//   3 server -> client  view:     str update (JSON: v, seq, prev, reset, gone[], set[] with each entry's holds)
//   4 client -> server  resync:   u8 0 (an update was lost: start this game over)
// Started at Kiln.Network's start on both sides (before the first hello lists the channels), when the core has the Gate.
namespace Kiln;

internal static class GateNet
{
    internal const string ChannelName = "kiln:gate";
    internal const string ChannelVersion = "1";
    private const ushort MsgRequest = 1, MsgResult = 2, MsgView = 3, MsgResync = 4;
    private const int MaxRequestBytes = 64 * 1024 + 4096, MaxUpdateBytes = 256 * 1024;

    private sealed record RequestMsg(string Body);
    private sealed record ResultMsg(ulong Ticket, uint Outcome, string Reason);
    private sealed record ViewMsg(string Update);
    private sealed record ResyncMsg;

    /// <summary>Entity positions and characters for interest sets and <see cref="GateRequestEvent.TargetsSender"/>.
    /// Kiln.Saves sets the full one when it starts (it knows every saved entity and every character); this default knows
    /// players' positions only.</summary>
    internal static IGateIdentity Identity { get; set; } = new PlayersOnly();

    // Kiln.Pets supplies this on the server tick. Like Identity, it is read only for a matching request.
    internal static Func<string, string?, GatePetTarget?>? PetOf { get; set; }

    private sealed class PlayersOnly : IGateIdentity
    {
        public WorldPosition? PositionOf(EntityId entity)
        {
            try
            {
                return Players.Available ? Players.PositionOf(entity) : null;
            }
            catch (KilnUnavailableException)
            {
                return null;
            }
        }

        public (ulong A, ulong B)? CharacterWordsOf(EntityId player) => null;
        public string? CharacterTextOf(EntityId player) => null;
        public ulong SteamIdOf(EntityId player) => Players.Available && Players.Find(player) is { } p ? p.SteamId : 0;
    }

    private sealed class Transport(Func<NetChannel?> channel) : IGateNetSend
    {
        public bool Result(NetPeer peer, ulong ticket, uint outcome, string reason)
        {
            // Native reasons have 159 UTF-8 bytes. A server mod may supply Unicode text.
            Span<byte> bytes = stackalloc byte[159];
            System.Text.Encoding.UTF8.GetEncoder().Convert(reason, bytes, true, out var chars, out _, out _);
            return channel()?.SendTo(peer, new ResultMsg(ticket, outcome, reason[..chars])) == true;
        }
        public bool View(NetPeer peer, string update) => System.Text.Encoding.UTF8.GetByteCount(update) <= MaxUpdateBytes &&
            channel()?.SendTo(peer, new ViewMsg(update)) == true;
        public bool Request(string request) => System.Text.Encoding.UTF8.GetByteCount(request) <= MaxRequestBytes &&
            channel()?.SendToServer(new RequestMsg(request)) == true;
        public void Resync() => channel()?.SendToServer(new ResyncMsg());
    }

    private static bool _started;
    private static NetChannel? _channel;
    private static GateNetServer? _server;
    private static GateNetClient? _client;

    internal static GateNetServer? Server => _server;
    internal static GateNetClient? Client => _client;

    internal static void Start()
    {
        if (_started) return;
        _started = true;
        using var noModFlow = ModAttribution.WithoutModFlow();  // a first use inside a mod's call: no late call of Kiln's own
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // the channel and the tick are Kiln's
        try
        {
            if (!Network.Available) return;
            if (GateNetNative.Open(out var why) is not { } native)
            {
                NetEngine.Log(LogLevel.Info, $"channel {ChannelName}: not opened ({why}); clients' writes of server-owned fields stay refused");
                return;
            }
            var transport = new Transport(() => _channel);
            _server = new GateNetServer(native, transport, () => Identity, Events.Post);
            _client = new GateNetClient(native, transport);
            _channel = Network.Channel(ChannelName, ChannelVersion, required: false, maxMessageBytes: MaxUpdateBytes + 1024)
                .Register<RequestMsg>(MsgRequest, static (m, w) => w.String(m.Body), static (ref NetReader r) => new RequestMsg(r.String(MaxRequestBytes)),
                    static (m, ctx) => _server?.OnRequest(ctx.Sender, m.Body, Environment.TickCount64), NetDirection.ToServer)
                .Register<ResultMsg>(MsgResult, static (m, w) => w.UInt64(m.Ticket).UInt32(m.Outcome).String(m.Reason),
                    static (ref NetReader r) => new ResultMsg(r.UInt64(), r.UInt32(), r.String(160)),
                    static (m, _) => _client?.OnResult(m.Ticket, m.Outcome, m.Reason), NetDirection.ToClient)
                .Register<ViewMsg>(MsgView, static (m, w) => w.String(m.Update), static (ref NetReader r) => new ViewMsg(r.String(MaxUpdateBytes)),
                    static (m, _) => _client?.OnView(m.Update, Environment.TickCount64), NetDirection.ToClient)
                .Register<ResyncMsg>(MsgResync, static (_, w) => w.Byte(0), static (ref NetReader r) => { r.Byte(); return new ResyncMsg(); },
                    static (_, ctx) => _server?.OnResync(ctx.Sender, Environment.TickCount64), NetDirection.ToServer);
            Network.Disconnected += OnDisconnected;
            // a client that leaves this server: Network.Disconnected is the client's own link only, never raised for a server's peer
            Events.On<NetPeerLeftEvent>(static e => _server?.Left(e.Peer));
            ServiceTick.Add("kiln gate net", ServerTick);
            try
            {
                if (Kiln.Client.Available && Kiln.Client.IsClient) Kiln.Client.Tick += ClientTick;  // the client world's step
            }
            catch (Exception)
            {
                // Kiln.Client absent: no client role here
            }
            NetEngine.Log(LogLevel.Info, $"channel {ChannelName} v{ChannelVersion} open (not required): clients' requests and views of the server's holds");
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            NetEngine.Log(LogLevel.Warn, $"channel {ChannelName}: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void OnDisconnected(NetPeer peer)
    {
        if (peer.IsServer) _client?.Disconnected();
        else _server?.Left(peer);
    }

    private static readonly List<NetPeer> ReadyPeers = [];

    private static void ServerTick(in TickInfo tick)
    {
        if (_server is not { } server || !Lifecycle.IsServerRunning) return;
        ReadyPeers.Clear();
        var peers = Network.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var p = peers[i];
            if (p.State == NetPeerState.Ready && p.HasChannel(ChannelName)) ReadyPeers.Add(p);
        }
        try
        {
            server.Pass(ReadyPeers, Environment.TickCount64);
        }
        finally
        {
            ReadyPeers.Clear();
        }
    }

    private static void ClientTick(in TickInfo tick) =>
        _client?.Pass(Network.Server is { State: NetPeerState.Ready } s && s.HasChannel(ChannelName), Environment.TickCount64);
}
