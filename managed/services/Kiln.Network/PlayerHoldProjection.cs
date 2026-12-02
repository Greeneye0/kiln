// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

// Every update replaces the previous mask for one connection. The client never sends held actions to the server.
internal static unsafe class PlayerHoldProjection
{
    private const string Channel = "kiln:player-holds";
    private const string Property = "playerHolds";
    private const uint Known = (uint)(PlayerActions.Movement | PlayerActions.Glider | PlayerActions.Dodge | PlayerActions.Building);

    [StructLayout(LayoutKind.Sequential)]
    private struct Link
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> Installed;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<uint, uint, uint>, int> Attach;
        public delegate* unmanaged[Cdecl]<ulong, uint> ServerActive;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, uint, uint> ServerMask;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, void> ServerPeerEnded;
        public delegate* unmanaged[Cdecl]<ulong, ulong, ulong, uint, uint, int> ClientReplace;
        public delegate* unmanaged[Cdecl]<ulong, ulong, void> ClientClear;
    }

    internal readonly record struct Snapshot(uint Entity, uint Actions, ulong Revision)
    {
        internal void Encode(NetWriter w) => w.UInt32(Entity).UInt32(Actions).UInt64(Revision);

        internal static Snapshot Decode(ref NetReader r)
        {
            var s = new Snapshot(r.UInt32(), r.UInt32(), r.UInt64());
            if (!r.Rest().IsEmpty || s.Entity is < 1 or > 64 || s.Revision == 0 || (s.Actions & ~Known) != 0)
                throw new NetFormatException("invalid player action hold snapshot");
            return s;
        }
    }

    private sealed record Sent(EntityId Player, ulong Stamp, uint Actions);

    private static Link* _link;
    private static NetChannel? _channel;
    private static ulong _owner;
    private static uint _installed;

    // Server tick state. A NetPeer object is one transport connection, even when its numeric machine ID is reused.
    private static readonly Dictionary<NetPeer, Sent> SentByPeer = new(ReferenceEqualityComparer.Instance);
    private static ulong _serverRevision;

    // Client main thread state. The native client also clears the applied projection at world stop.
    private static NetPeer? _server;
    private static ulong _clientLink;
    private static ulong _latestRevision;
    private static Snapshot? _pending;

    internal static void Start()
    {
        var link = Services.Get<Link>("kiln.internal.player_action_holds_link", 1);
        if (link == null || link->Installed == null || link->Attach == null || link->ServerActive == null ||
            link->ServerMask == null || link->ServerPeerEnded == null || link->ClientReplace == null || link->ClientClear == null)
            return;
        _installed = link->Installed();
        if (_installed == 0) return;

        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            _owner = Backend.Current.OwnerCreate("kiln.player-holds.transport");
            if (_owner == 0 || link->Attach(_owner, &PeerMask) != 0) return;
            _link = link;
            _channel = Network.Channel(Channel, "1", required: false, maxMessageBytes: 16)
                .Register<Snapshot>(0, static (s, w) => s.Encode(w), Snapshot.Decode, Receive, NetDirection.ToClient);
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
        if (t == null || channel is null || (t->ServerActive(_owner) == 0 && SentByPeer.Count == 0)) return;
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
                t->ServerPeerEnded(_owner, sent.Player.Value, sent.Stamp);
                if (channel.SendTo(peer, new Snapshot(sent.Player.Value, 0, ++_serverRevision)))
                    SentByPeer.Remove(peer);
                continue;
            }
            var stamp = PlayerIdentity.StampOf(player);
            var replaced = sent is not null && sent.Stamp != stamp;
            if (replaced) t->ServerPeerEnded(_owner, sent!.Player.Value, sent.Stamp);
            var actions = t->ServerMask(_owner, player.Entity.Value, stamp, peer.Id);
            if ((actions & ~available) != 0)
            {
                t->ServerPeerEnded(_owner, player.Entity.Value, stamp);
                actions = 0;
            }
            if (!replaced && actions == (sent?.Actions ?? 0)) continue;
            if (!channel.SendTo(peer, new Snapshot(player.Entity.Value, actions, ++_serverRevision))) continue;
            if (actions == 0) SentByPeer.Remove(peer);
            else SentByPeer[peer] = new Sent(player.Entity, stamp, actions);
        }
    }

    private static void EndPeer(NetPeer peer)
    {
        if (SentByPeer.Remove(peer, out var sent)) _link->ServerPeerEnded(_owner, sent.Player.Value, sent.Stamp);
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
        if (snapshot.Revision <= _latestRevision) return;
        _latestRevision = snapshot.Revision;
        _pending = snapshot;
        PumpClient();
    }

    internal static void PumpClient()
    {
        if (_server is null) return;
        if (!ReferenceEquals(_server, NetEngine.ServerLink) || _channel?.ReachesServer != true)
        {
            ClearClient();
            return;
        }
        if (_pending is not { } s) return;
        const int Unavailable = 3;  // the local player is still loading
        if (_link->ClientReplace(_owner, _clientLink, s.Revision, s.Entity, s.Actions) != Unavailable) _pending = null;
    }

    private static void ClearClient()
    {
        if (_server != null) _link->ClientClear(_owner, _clientLink);
        _server = null;
        _latestRevision = 0;
        _pending = null;
    }
}
