// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

// Every update replaces the previous mask for one connection. Clients acknowledge only snapshots they install.
internal static unsafe class PlayerHoldProjection
{
    private const string Channel = "kiln:player-holds";
    private const string Property = "playerHolds";
    private const uint Known = (uint)(PlayerActions.Movement | PlayerActions.Glider | PlayerActions.Dodge | PlayerActions.Building);
    internal const int SnapshotBytes = 40;
    internal const int AcknowledgementBytes = 57;
    // kiln.net pads every game-transport frame with zeros to a 4-byte multiple (native/services/net/session_io.cpp).
    // Data frames have an 8-byte header, so a 57-byte Acknowledgement arrives as 60 bytes (3 trailing zero bytes).
    internal const int ChannelMaxMessageBytes = 60;
    // A successful send queues a frame. Either end can still drop it before dispatch.
    internal const int RetryMs = 500;

    internal static bool IsTransportPadding(int consumed, ReadOnlySpan<byte> rest)
    {
        if (rest.IsEmpty) return true;
        return (consumed + rest.Length) % 4 == 0 && rest.Length <= 3 && rest.IndexOfAnyExcept((byte)0) < 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Link
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> Installed;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<uint, uint, uint>, int> Attach;
        public delegate* unmanaged[Cdecl]<ulong, uint> ServerActive;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, uint, ulong*, ulong*, uint> ServerState;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, uint, ulong, ulong, uint, int> ServerConfirm;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, void> ServerPeerEnded;
        public delegate* unmanaged[Cdecl]<ulong, ulong, ulong, uint, uint, ulong*, int> ClientReplace;
        public delegate* unmanaged[Cdecl]<ulong, ulong, ulong, uint, uint, ulong, uint> ClientInstalled;
        public delegate* unmanaged[Cdecl]<ulong, ulong, void> ClientClear;
    }

    internal readonly record struct Snapshot(uint Entity, uint Actions, ulong Revision, ulong World, ulong Connection, ulong SeenClientSequence)
    {
        internal void Encode(NetWriter w) =>
            w.UInt32(Entity).UInt32(Actions).UInt64(Revision).UInt64(World).UInt64(Connection).UInt64(SeenClientSequence);

        internal bool CanInstallAfter(ulong lossSequence) => Actions == 0 || SeenClientSequence >= lossSequence;

        internal bool IsFor(uint entity, ulong world, ulong connection) =>
            Entity == entity && World == world && Connection == connection;

        internal static Snapshot Read(ref NetReader r)
        {
            var s = new Snapshot(r.UInt32(), r.UInt32(), r.UInt64(), r.UInt64(), r.UInt64(), r.UInt64());
            if (s.Entity is < 1 or > 64 || s.Revision == 0 || s.World == 0 || s.Connection == 0 || (s.Actions & ~Known) != 0)
                throw new NetFormatException("invalid player action hold snapshot");
            return s;
        }

        internal static Snapshot Decode(ref NetReader r)
        {
            var s = Read(ref r);
            if (!IsTransportPadding(SnapshotBytes, r.Rest())) throw new NetFormatException("trailing player action hold snapshot data");
            return s;
        }
    }

    internal readonly record struct Acknowledgement(Snapshot Snapshot, ulong ClientSession, ulong Sequence, bool Installed)
    {
        internal void Encode(NetWriter w)
        {
            Snapshot.Encode(w);
            w.UInt64(ClientSession).UInt64(Sequence).Byte(Installed ? (byte)1 : (byte)0);
        }

        internal static Acknowledgement Decode(ref NetReader r)
        {
            var s = Snapshot.Read(ref r);
            var session = r.UInt64();
            var sequence = r.UInt64();
            var installed = r.Byte();
            if ((s.Actions == 0 && installed == 0) || session == 0 || sequence == 0 || installed > 1 ||
                !IsTransportPadding(AcknowledgementBytes, r.Rest()))
                throw new NetFormatException("invalid player action hold acknowledgement");
            return new(s, session, sequence, installed == 1);
        }
    }

    internal sealed class PeerProjection
    {
        internal Snapshot Sent;
        internal ulong NewestHold;
        internal ulong LastSequence { get; private set; }
        internal bool NeedsRefresh;
        private Snapshot? _confirmed;
        private ulong _clientSession;
        private long _retryAt;

        internal void Published(Snapshot snapshot, ulong newest, long now)
        {
            Sent = snapshot;
            NewestHold = newest;
            NeedsRefresh = false;
            _retryAt = now + RetryMs;
        }

        // Repeat the exact revision so a slow acknowledgement still matches. A loss
        // instead needs a new revision carrying the sequence we just observed.
        internal bool RetryDue(long now) => !NeedsRefresh && _confirmed != Sent && now >= _retryAt;

        internal bool Accepts(Acknowledgement ack)
        {
            if (ack.Sequence <= LastSequence || ack.ClientSession < _clientSession) return false;
            if (ack.Installed) return ack.Snapshot == Sent;
            if (ack.Snapshot.Actions == 0) return false;
            // A client may lose a valid installation before its positive reply reaches us. A late loss may
            // clear that incarnation, but can never confer readiness or address a different player.
            return ack.Snapshot == _confirmed || (ack.Snapshot.IsFor(Sent.Entity, Sent.World, Sent.Connection) &&
                ack.Snapshot.Revision <= Sent.Revision);
        }

        internal void Confirmed(Acknowledgement ack)
        {
            LastSequence = ack.Sequence;
            _clientSession = ack.ClientSession;
            _confirmed = ack.Installed ? ack.Snapshot : null;
            NeedsRefresh = !ack.Installed;
        }
    }

    private static Link* _link;
    private static NetChannel? _channel;
    private static ulong _owner;
    private static uint _installed;

    // Server tick state. A NetPeer object is one transport connection, even when its numeric machine ID is reused.
    private static readonly Dictionary<NetPeer, PeerProjection> SentByPeer = new(ReferenceEqualityComparer.Instance);
    private static ulong _serverRevision;

    // Client main thread state. The native client also clears the applied projection at world stop.
    private static NetPeer? _server;
    private static ulong _clientLink;
    private static ClientProjection _client = new();

    internal sealed class ClientProjection
    {
        private ulong _ackSequence, _lossSequence;
        private Snapshot _latest;
        private Acknowledgement? _outbound;
        private long _retryLossAt;
        internal Snapshot? Pending, Applied;
        internal ulong Session;

        internal void Receive(Snapshot snapshot)
        {
            if (snapshot.Revision < _latest.Revision || (snapshot.Revision == _latest.Revision && snapshot != _latest)) return;
            _latest = snapshot;
            // ClientReplace accepts exact duplicates idempotently. Reply again after a lost
            // acknowledgement, but never reinstall a mask that predates a local loss.
            if (snapshot.CanInstallAfter(_lossSequence)) Pending = snapshot;
            else
            {
                Pending = null;
                _outbound = new(snapshot, Session, _lossSequence, false);
                _retryLossAt = 0;
            }
        }

        internal void Installed(Snapshot snapshot, ulong session)
        {
            Applied = snapshot.Actions == 0 ? null : snapshot;
            Pending = null;
            Session = session;
            _outbound = new(snapshot, session, ++_ackSequence, true);
        }

        internal void Lost(Snapshot current)
        {
            _lossSequence = ++_ackSequence;
            _outbound = new(current, Session, _lossSequence, false);
            _retryLossAt = 0;
            Pending = Applied = null;
        }

        internal Acknowledgement? Due(long now) => _outbound is { Installed: false } && now < _retryLossAt ? null : _outbound;

        internal void Queued(long now)
        {
            // A positive reply is solicited again by the server. A loss may be the
            // only traffic on a confirmed hold until the server observes it.
            if (_outbound is { Installed: true }) _outbound = null;
            else _retryLossAt = now + RetryMs;
        }
    }

    internal static void Start()
    {
        var link = Services.Get<Link>("kiln.internal.player_action_holds_link_v2", 2);
        if (link == null || link->Installed == null || link->Attach == null || link->ServerActive == null ||
            link->ServerState == null || link->ServerConfirm == null || link->ServerPeerEnded == null ||
            link->ClientReplace == null || link->ClientInstalled == null || link->ClientClear == null)
            return;
        _installed = link->Installed();
        if (_installed == 0) return;

        using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a (gone) mod's late call
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            _owner = Backend.Current.OwnerCreate("kiln.player-holds.transport");
            if (_owner == 0 || link->Attach(_owner, &PeerMask) != 0) return;
            _link = link;
            _channel = Network.Channel(Channel, "2", required: false, maxMessageBytes: ChannelMaxMessageBytes)
                .Register<Snapshot>(0, static (s, w) => s.Encode(w), Snapshot.Decode, Receive, NetDirection.ToClient)
                .Register<Acknowledgement>(1, static (a, w) => a.Encode(w), Acknowledgement.Decode, ReceiveAck, NetDirection.ToServer);
            Network.SetHandshakeProperty(Property, () => _installed.ToString(CultureInfo.InvariantCulture));
            Network.Disconnected += peer =>
            {
                if (ReferenceEquals(_server, peer)) ClearClient();
            };
            Events.On<NetPeerLeftEvent>(e => EndPeer(e.Peer));
        }
        catch (Exception e)
        {
            _channel = null;
            Backend.Current.Log(0, LogLevel.Warn, $"player action hold projection is unavailable: {e.Message}");
        }
        finally { ModContext.CurrentMod = previous; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint PeerMask(uint entity, uint machine)
    {
        try
        {
            if (_channel is not { Closed: false } || Network.PeerOf(new EntityId(entity)) is not { } peer || peer.Id != machine)
                return 0;
            return Available(peer);
        }
        catch { return 0; }
    }

    private static uint Available(NetPeer peer) =>
        !peer.IsLab && (peer.Id & 0x7f) != 0 && peer.State == NetPeerState.Ready && peer.HasChannel(Channel) &&
        peer.Properties.TryGetValue(Property, out var advertised) &&
        uint.TryParse(advertised, NumberStyles.None, CultureInfo.InvariantCulture, out var supported)
            ? supported & Known : 0;

    internal static void PumpServer()
    {
        var t = _link;
        var channel = _channel;
        // Every server step: the idle case must not allocate (no LINQ over the dictionary).
        if (t == null || channel is null) return;
        var now = Environment.TickCount64;
        if (t->ServerActive(_owner) == 0 && !AnyProjected(now)) return;
        var peers = NetEngine.ServerPeers();
        foreach (var stale in SentByPeer.Keys.Where(p => !peers.Contains(p)).ToArray()) EndPeer(stale);
        foreach (var peer in peers)
        {
            var available = Available(peer);
            if (available == 0)
            {
                EndPeer(peer);
                continue;
            }
            SentByPeer.TryGetValue(peer, out var sent);
            if (peer.Player.IsNone || Players.Find(peer.Player) is not { InGame: true } player)
            {
                if (sent is null) continue;
                if (sent.Sent.Actions == 0 && !sent.NeedsRefresh)
                {
                    Retry(peer, sent);
                    continue;
                }
                var old = sent.Sent;
                t->ServerPeerEnded(_owner, old.Entity, old.Connection);
                var cleared = old with { Actions = 0, Revision = ++_serverRevision, SeenClientSequence = sent.LastSequence };
                if (channel.SendTo(peer, cleared)) sent.Published(cleared, 0, now);
                continue;
            }
            var stamp = PlayerIdentity.StampOf(player);
            ulong world, newest;
            var actions = t->ServerState(_owner, player.Entity.Value, stamp, peer.Id, &world, &newest);
            if (world == 0) continue;
            var replaced = sent is not null && !sent.Sent.IsFor(player.Entity.Value, world, stamp);
            if (replaced) t->ServerPeerEnded(_owner, sent!.Sent.Entity, sent.Sent.Connection);
            if ((actions & ~available) != 0)
            {
                t->ServerPeerEnded(_owner, player.Entity.Value, stamp);
                actions = 0;
            }
            if (!replaced && sent?.NeedsRefresh != true && actions == (sent?.Sent.Actions ?? 0) &&
                newest <= (sent?.NewestHold ?? 0))
            {
                if (sent != null) Retry(peer, sent);
                continue;
            }
            var snapshot = new Snapshot(player.Entity.Value, actions, ++_serverRevision, world, stamp, sent?.LastSequence ?? 0);
            if (!channel.SendTo(peer, snapshot)) continue;
            if (actions == 0) t->ServerConfirm(_owner, snapshot.Entity, stamp, peer.Id, world, 0, 0);
            var projection = sent ?? new PeerProjection();
            projection.Published(snapshot, newest, now);
            SentByPeer[peer] = projection;
        }

        void Retry(NetPeer peer, PeerProjection sent)
        {
            if (!sent.RetryDue(now)) return;
            channel.SendTo(peer, sent.Sent);
            sent.Published(sent.Sent, sent.NewestHold, now);
        }
    }

    // A peer that still has a hold to clear or a lost installation to refresh.
    private static bool AnyProjected(long now)
    {
        foreach (var p in SentByPeer.Values)
            if (p.Sent.Actions != 0 || p.NeedsRefresh || p.RetryDue(now)) return true;
        return false;
    }

    private static void EndPeer(NetPeer peer)
    {
        if (SentByPeer.Remove(peer, out var sent))
            _link->ServerPeerEnded(_owner, sent.Sent.Entity, sent.Sent.Connection);
    }

    private static void ReceiveAck(Acknowledgement ack, NetContext ctx)
    {
        var peer = ctx.Sender;
        var s = ack.Snapshot;
        if (!SentByPeer.TryGetValue(peer, out var current) || !current.Accepts(ack) || Available(peer) == 0)
            return;
        // A clear only retires this peer's delivery retry. Its character may already
        // have left. It must never modify the native state of a replacement.
        if (s.Actions == 0)
        {
            current.Confirmed(ack);
            return;
        }
        if (ack.Installed && (!ReferenceEquals(Network.PeerOf(new EntityId(s.Entity)), peer) ||
            (s.Actions & ~Available(peer)) != 0))
            return;
        var rc = _link->ServerConfirm(_owner, s.Entity, s.Connection, peer.Id, s.World,
            ack.Installed ? current.NewestHold : 0, ack.Installed ? s.Actions : 0);
        // A lost old incarnation can no longer change native state. Record the loss so the same link can refresh.
        const int NotFound = 2;
        if (rc == 0 || (!ack.Installed && rc == NotFound)) current.Confirmed(ack);
    }

    private static void Receive(Snapshot snapshot, NetContext ctx)
    {
        if (!ctx.Sender.IsServer || !ReferenceEquals(ctx.Sender, NetEngine.ServerLink) ||
            _channel?.ReachesServer != true || (snapshot.Actions & ~_installed) != 0)
            return;
        if (!ReferenceEquals(_server, ctx.Sender))
        {
            ClearClient();
            _server = ctx.Sender;
            ++_clientLink;
        }
        ObserveLostInstallation();
        _client.Receive(snapshot);
        PumpClient();
    }

    internal static void PumpClient()
    {
        if (_server is null) return;
        var channel = _channel;
        if (!ReferenceEquals(_server, NetEngine.ServerLink) || channel?.ReachesServer != true)
        {
            ClearClient();
            return;
        }
        ObserveLostInstallation();
        if (_client.Pending is { } s)
        {
            const int Unavailable = 3; // the intended local player or its world is still loading
            ulong session;
            var rc = _link->ClientReplace(_owner, _clientLink, s.Revision, s.Entity, s.Actions, &session);
            if (rc == 0) _client.Installed(s, session);
            else if (rc != Unavailable) _client.Pending = null;
        }
        var now = Environment.TickCount64;
        if (_client.Due(now) is { } reply && channel.SendToServer(reply)) _client.Queued(now);
    }

    private static void ObserveLostInstallation()
    {
        if (_client.Applied is { } current &&
            _link->ClientInstalled(_owner, _clientLink, current.Revision, current.Entity, current.Actions, _client.Session) == 0)
            _client.Lost(current);
    }

    private static void ClearClient()
    {
        if (_server != null) _link->ClientClear(_owner, _clientLink);
        _server = null;
        _client = new();
    }
}
