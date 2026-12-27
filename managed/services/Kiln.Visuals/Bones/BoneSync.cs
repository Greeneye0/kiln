// SPDX-License-Identifier: MIT
// kiln:bones and the live game behind BoneRuntime (the form of BodyShapeSync and CreatureModelSync): the channel, the server's
// step, a joined client's step and disconnect.
using System.Diagnostics;

namespace Kiln;

internal static class BoneSync
{
    private static readonly object Gate = new();
    private static bool _started;
    private static int _startGeneration = -1;
    private static NetChannel? _channel;
    private static bool _clientHooked;
    private static IDisposable? _serverTick, _left;

    internal static void Reset()
    {
        lock (Gate)
        {
            _started = false;
            _startGeneration = -1;
            _serverTick?.Dispose();
            _left?.Dispose();
            _serverTick = _left = null;
            try { _channel?.Dispose(); } catch { /* closing on reset */ }
            _channel = null;
        }
    }

    /// <summary>Opens kiln:bones (once per service generation) and follows the ticks and the connection.</summary>
    internal static void EnsureStarted()
    {
        if (!ReferenceEquals(BoneRuntime.Host, LiveHost.Instance)) return;
        var gen = ServiceTick.Generation;
        lock (Gate)
        {
            if (_started && _startGeneration == gen) return;
            _started = true;
            _startGeneration = gen;
            _serverTick?.Dispose();
            _left?.Dispose();
            _left = null;
            _serverTick = ServiceTick.Add("kiln bones", static (in TickInfo _) =>
            {
                BoneRuntime.ServerTick();   // also after hosting ended: a joined client's server session is 0, which drops the host's lists
                // From here, so that the subscription is Kiln's and not a mod's; only once a clip plays or a bone is turned.
                if (_left is null && (BoneRuntime.Plays || BoneRuntime.Turns) && Players.Available)
                    _left = Events.On<PlayerLeftEvent>(static e => BoneRuntime.Gone(e.Player.Entity), EventPriority.Monitor);
                if (BoneRuntime.Host.IsServer && BoneRuntime.Host.IsClient) BoneRuntime.ClientTick();
            });
        }
        try
        {
            if (Network.Available && _channel is null)
            {
                var ch = Network.Channel(BoneWire.Channel, BoneWire.ChannelVersion, required: false, maxMessageBytes: BoneWire.MaxMessageBytes);
                ch.OnRaw(static (ctx, id, body) => BoneRuntime.OnFrame(ctx.Direction != NetDirection.ToServer && ctx.Sender.IsServer, id, body));
                ch.Ready += static peer =>
                {
                    if (!BoneRuntime.Host.IsServer || peer.IsServer) return;
                    if (VisualsRuntime.IsLocalHostPeer(peer, Client.Available && Client.IsHosting, LiveHost.LocalPlayer)) return;
                    BoneRuntime.SendSnapshot(peer);
                };
                lock (Gate) _channel = ch;
            }
            if (Client.Available && Client.IsClient && !_clientHooked)
            {
                _clientHooked = true;   // once per process (as kiln:bodies' client tick)
                Client.Tick += static (in TickInfo _) =>
                {
                    if (!BoneRuntime.Host.IsServer) BoneRuntime.ClientTick();   // a host's is the service tick's
                };
                if (Network.Available) Network.Disconnected += static _ => BoneRuntime.Disconnected();
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            BoneRuntime.Host.Log(LogLevel.Warn, $"kiln:bones is unavailable ({e.Message}): joined players see the plain character");
        }
    }

    internal sealed class LiveHost : IBoneHost
    {
        public static readonly LiveHost Instance = new();

        internal static EntityId LocalPlayer => Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;

        public bool IsServer => !Client.Available || !Client.IsClient || Client.IsHosting;
        public bool IsClient => Client.Available && Client.IsClient;
        public uint ClientWorldSession => Client.Available && Client.InGame ? Client.ClientWorldSession : 0u;
        public uint ServerWorldSession => !Client.Available ? 1u : Client.IsClient && !Client.IsHosting ? 0u : Client.ServerWorldSession;
        public int MaxMessageBytes => _channel is { } ch ? Math.Min(ch.MaxMessageBytes, BoneWire.MaxMessageBytes) : BoneWire.MaxMessageBytes;
        public long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
        public long TickMs => Environment.TickCount64;

        public bool Exists(EntityId entity) => World.Available && World.Exists(entity);

        public void Broadcast(ushort message, byte[] body)
        {
            if (_channel is not { } ch || !Network.Available) return;
            var hosting = Client.Available && Client.IsHosting;
            var local = hosting ? LocalPlayer : EntityId.None;
            foreach (var p in Network.Peers)
            {
                if (p.State != NetPeerState.Ready || p.IsServer || !p.HasChannel(BoneWire.Channel)) continue;
                if (VisualsRuntime.IsLocalHostPeer(p, hosting, local)) continue;
                ch.SendRaw(p, message, body);
            }
        }

        public void Send(object peer, ushort message, byte[] body)
        {
            if (_channel is { } ch && peer is NetPeer p) ch.SendRaw(p, message, body);
        }

        public void Raise(KilnEvent ev)
        {
            switch (ev)
            {
                case BoneClipStartedEvent s: Events.Post(s); break;
                case BoneClipEndedEvent e: Events.Post(e); break;
            }
        }

        public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "looks: " + text);
    }
}
