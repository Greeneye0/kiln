// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Kiln's reservation. Only the tick-thread host can create it, before loading the
/// provider or admitting a peer. No mod API can lift the requirement by retiring its owner.
/// The sole activation path here requires a controlled transport and gate. Live admission
/// stays unavailable until its own host and dedicated qualification.</summary>
internal sealed partial class NetLibrarySession : ILibraryPeerAdmission
{
    private const string Holder = "kiln.libraries";
    internal static NetLibrarySession? Reserved { get; private set; }
    private readonly NetChannel _channel;
    private readonly NetRawHandler _raw;
    private readonly IDisposable _decider;
    private readonly Dictionary<NetPeer, Join> _joins = [];
    private readonly bool _hosting;
    private LibraryProtocol _protocol;
    private LibraryProtocol? _pending;
    internal string AppliedOutput => _protocol.Output;
    private LibraryPeerEvidence? _server, _local;
    private bool _lost;
    private string Revision => _protocol.Agreement.Revision;
    private string Remedy => _protocol.Agreement.Remedy;
    internal ushort ChannelId => _channel.ServerId;

    private static bool CanEnforce => NetEngine.TestServerRole is true && NetNative.TestTransport is not null &&
        NetAdmission.TestGate is not null && NetAdmission.CanHoldKilnPeers &&
        NetEngine.Config is { ModSyncStated: true, ModSync: ModSyncPolicy.Refuse, MaxMessageBytes: >= LibraryProtocol.MaxFrameBody } &&
        NetNative.MaxFrame >= LibraryProtocol.MaxFrameBody + Wire.HeaderSize + 4;

    private NetLibrarySession(LibraryProtocol protocol, NetChannel channel)
    {
        _protocol = protocol;
        _hosting = NetEngine.HostingHere;
        _raw = Receive;
        _channel = channel.OnRaw(_raw);
        _decider = NetAdmission.OnJoin(Holder, Begin);
    }

    internal static NetLibrarySession? Reserve(LibraryProtocol protocol)
    {
        if (Reserved is not null || NetModCalls.Caller is not null || !CanEnforce ||
            NetEngine.ServerPeers().Count != 0 || NetEngine.AllChannels().Any(c => c.Name == LibraryProtocol.Channel) ||
            NetAdmission.HasProtocol(LibraryProtocol.Channel, LibraryProtocol.Version)) return null;
        Services.RequireTickThread("Kiln library reservation");
        var channel = NetEngine.Open(LibraryProtocol.Channel, LibraryProtocol.Version, false, LibraryProtocol.MaxFrameBody,
            typeof(NetEngine).Assembly);  // Kiln's own
        var mandatory = false;
        try
        {
            mandatory = NetAdmission.SetMandatoryProtocol(LibraryProtocol.Channel, LibraryProtocol.Version, true,
                protocol.Agreement.Remedy).Ok;
            if (!mandatory || NetAdmission.ReadGate().Mode != NetAdmission.GateHoldAll) return null;
            return Reserved = new(protocol, channel);
        }
        finally
        {
            if (Reserved is null)
            {
                if (mandatory) NetAdmission.SetMandatoryProtocol(LibraryProtocol.Channel, LibraryProtocol.Version, false, "");
                channel.Dispose();
            }
        }
    }

    public bool Protects(string revision)
    {
        if (_lost || Reserved != this || revision != Revision) return false;
        if (CanEnforce && NetEngine.HostingHere == _hosting && !_channel.Closed && ReferenceEquals(_channel.Raw, _raw) &&
            NetAdmission.ReadGate().Mode == NetAdmission.GateHoldAll &&
            NetAdmission.HasProtocol(LibraryProtocol.Channel, LibraryProtocol.Version)) return true;
        // A restored capability cannot resurrect an acknowledged generation.
        _lost = true;
        return false;
    }

    public bool Active(string revision, ulong world) => _pending is null && Verified(revision, world);

    private bool Verified(string revision, ulong world) => Protects(revision) &&
        _server is { Current: true } proof && proof.World == world && (!_hosting || _local is { Current: true });

    private bool Ready => _server is { } s && Verified(Revision, s.World);

    internal bool Activate(LibraryPeerEvidence server, LibraryPeerEvidence? local = null)
    {
        if (_server is not null || !Protects(server.Selection) || server.Role != LibraryEndpoint.Authority ||
            server.World == 0 || !server.Current || _hosting != (local is not null)) return false;
        if (local is not null && (local.Role != LibraryEndpoint.HostedClient || !local.Current ||
            local.World != server.World || local.Selection != _protocol.Agreement.ClientDigest)) return false;
        _server = server;
        _local = local;
        return Ready;
    }

    // A reference to a NetPeer denotes one connection. A numeric machine slot is reusable.
    private sealed class Join(DateTime expires)
    {
        internal readonly DateTime Expires = expires;
        internal AdmissionHold? Hold;
        internal byte[]? Challenge;
        internal byte[]? Grant;
        internal LibraryTraffic? Traffic;
        internal bool Complete;
        internal void Invalidate()
        {
            Traffic?.Close();
            Traffic = null;
            Complete = false;
            Challenge = Grant = null;
        }
    }

    internal bool Announced(NetPeer peer, ReadOnlySpan<byte> frame, out Wire.Hello hello, bool whole = false)
    {
        var now = DateTime.UtcNow;
        var local = NetAdmission.IsLocalMachine(peer);
        var inWorld = local || NetAdmission.InWorld(peer);
        if (!_joins.TryGetValue(peer, out var join) || join.Complete && inWorld && _pending is null)
        {
            join?.Invalidate();
            _joins[peer] = join = new((inWorld ? now : peer.HeldSince ?? peer.ConnectedAt) + NetAdmission.MaxDeadline);
        }
        // This happens before decoding, even on the Ready re-announcement fast path.
        // Keep the original hold and expiry across repeated hellos while still joining.
        join.Invalidate();
        hello = null!;
        var expected = _pending ?? _protocol;
        if (!Ready || local && !_hosting || join.Expires <= now || !expected.Check(frame, out var nonce, out hello, whole))
        {
            Refuse(peer, Ready ? Remedy : "The server's library provider is unavailable. Try again after a server restart.");
            return false;
        }
        join.Challenge = expected.Begin(nonce, _server!);
        return true;
    }

    internal AdmissionHold? Begin(NetPeer peer)
    {
        if (!_joins.TryGetValue(peer, out var join) || join.Challenge is not { } challenge ||
            !Ready || !peer.HasChannel(LibraryProtocol.Channel))
        {
            Refuse(peer, Remedy);
            return null;
        }
        var remaining = join.Expires - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero) { Refuse(peer, Remedy); return null; }
        if (!NetAdmission.InWorld(peer) && !NetAdmission.IsLocalMachine(peer))
        {
            join.Hold ??= NetAdmission.HoldPeer(peer, Holder, "waiting for the selected client library and shared output",
                remaining > NetAdmission.MaxDeadline ? NetAdmission.MaxDeadline : remaining, Remedy);
            if (join.Hold.Ended) { Refuse(peer, Remedy); return null; }
        }
        // An in-world peer is never held again. Its affected traffic stays fenced.
        if (!_channel.SendRaw(peer, LibraryProtocol.Challenge, challenge)) Refuse(peer, Remedy);
        return join.Hold;
    }

    private void Receive(NetContext context, ushort id, ReadOnlySpan<byte> body)
    {
        if (context.Direction == NetDirection.ToClient) { ReceiveClient(context.Sender, id, body); return; }
        if (context.Direction != NetDirection.ToServer) return;
        var peer = context.Sender;
        if (!_joins.TryGetValue(peer, out var join) || peer.State != NetPeerState.Ready || peer.KickAt is not null) return;
        if (!Ready || !join.Complete && DateTime.UtcNow >= join.Expires)
        {
            Refuse(peer, Remedy);
            return;
        }
        if (id == LibraryProtocol.Request)
            join.Traffic?.Accept(id, body);
        else if (id == LibraryProtocol.Response && join.Grant is null && join.Challenge is { } challenge &&
            body.SequenceEqual(challenge))
        {
            join.Grant = LibraryProtocol.Authorize(challenge);
            if (!_channel.SendRaw(peer, LibraryProtocol.Grant, join.Grant)) Refuse(peer, Remedy);
        }
        else if (id == LibraryProtocol.Receipt && !join.Complete && join.Grant is { } grant && body.SequenceEqual(grant))
        {
            if (join.Hold is { Ended: true }) { Refuse(peer, Remedy); return; }
            join.Complete = true;
            if (_pending is null) OpenTraffic(peer, join);
        }
    }

    private void OpenTraffic(NetPeer peer, Join join)
    {
        if (!join.Complete || join.Grant is null || !_channel.SendRaw(peer, LibraryProtocol.Start, join.Grant))
        {
            Refuse(peer, Remedy);
            return;
        }
        join.Traffic = new(join.Grant, true, () => Ready && _pending is null &&
            peer.State == NetPeerState.Ready && peer.KickAt is null && join.Complete);
        join.Hold?.End();
        join.Hold = null;
    }

    internal bool Admitted(NetPeer peer) => _joins.TryGetValue(peer, out var join) && join.Traffic is { Current: true };
    internal LibraryTraffic.Delivery? Take(NetPeer peer) => _joins.GetValueOrDefault(peer)?.Traffic?.Take();
    internal bool Reply(NetPeer peer, ReadOnlySpan<byte> message) =>
        _joins.GetValueOrDefault(peer)?.Traffic?.Send(message, (id, frame) => _channel.SendRaw(peer, id, frame)) == true;

    internal enum OutputUse { Query, ExternalReplication }

    // Only the controlled query owns every delivery and can suppress all work in both
    // directions. A change which also affects normal replication needs a safe restart.
    internal bool StageOutput(string digest, OutputUse use)
    {
        if (use != OutputUse.Query || _pending is not null || !Ready || digest == _protocol.Output) return false;
        var peers = NetEngine.ServerPeers();
        if (peers.Count != _joins.Count || _hosting && !peers.Any(NetAdmission.IsLocalMachine) ||
            peers.Any(p => !Admitted(p) || !NetAdmission.IsLocalMachine(p) && !NetAdmission.InWorld(p))) return false;
        var next = new LibraryProtocol(_protocol.Agreement, digest);
        var deadline = DateTime.UtcNow + NetAdmission.MaxDeadline;
        _pending = next; // closes all local authority operations before the first outgoing frame
        foreach (var peer in peers)
        {
            var previous = _joins[peer];
            var grant = previous.Grant!;
            previous.Invalidate();
            _joins[peer] = new(deadline);
            if (!_channel.SendRaw(peer, LibraryProtocol.Revoke, grant)) Refuse(peer, Remedy);
        }
        return true;
    }

    internal bool PublishOutput()
    {
        if (_pending is null || !Ready) return false;
        var peers = NetEngine.ServerPeers();
        if (peers.Count != _joins.Count || _hosting && !peers.Any(NetAdmission.IsLocalMachine)) return false;
        var now = DateTime.UtcNow;
        foreach (var peer in peers)
            if (!_joins.TryGetValue(peer, out var join) || !join.Complete || join.Expires <= now ||
                join.Hold is { Ended: true } || peer.State != NetPeerState.Ready || peer.KickAt is not null) return false;
        _protocol = _pending;
        _pending = null;
        foreach (var peer in peers) OpenTraffic(peer, _joins[peer]);
        return true;
    }

    private void Refuse(NetPeer peer, string reason)
    {
        Forget(peer);
        NetAdmission.RefusePeer(peer, reason, Holder);
    }

    internal void Forget(NetPeer peer)
    {
        if (_joins.Remove(peer, out var join)) join.Invalidate();
    }

    internal void Step(DateTime now)
    {
        if (_joins.Count == 0) return;
        foreach (var (peer, join) in _joins.ToArray())
        {
            if (peer.State is NetPeerState.Closed or NetPeerState.Rejected || peer.KickAt is not null) Forget(peer);
            else if (!Ready || join.Traffic is null && now >= join.Expires) Refuse(peer, Remedy);
        }
    }

    // Controlled teardown only. A lost provider is never a teardown signal.
    internal void ResetForTests()
    {
        CloseClient();
        _lost = true;
        foreach (var join in _joins.Values) join.Invalidate();
        _joins.Clear();
        Reserved = null;
        _decider.Dispose();
        _channel.Dispose();
    }
}
