// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;
using ReachShape = Kiln.OfferReach.Shape;

namespace Kiln;

// The host's picker reads the server table directly. A joined client gets just the
// nearby envelopes, including the server rotation and scale, never a command to press.
internal static unsafe class OfferReachSync
{
    internal const string Name = "kiln:offer-reach";
    private const int BatchSize = 96;
    private static NetChannel? _channel;
    private static readonly Dictionary<NetPeer, ReachShape[]> Sent = new(ReferenceEqualityComparer.Instance);
    private static readonly Inbox Incoming = new();
    private static uint _sequence, _step;
    internal static bool Installed { get; private set; }
    internal static bool Sending => Sent.Count > 0 || Installed;
    internal static Func<ReachShape[], bool, bool>? ApplyForTests;

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ReachShape*, uint, byte, int> Publish;
    }

    internal static bool Apply(ReachShape[] shapes, bool server)
    {
        bool ok;
        if (ApplyForTests is { } test) ok = test(shapes, server);
        else
        {
            var api = (Table*)Backend.Current.Service("kiln.internal.offer_reach", 1);
            fixed (ReachShape* data = shapes)
                ok = api != null && api->Header.Size >= sizeof(Table) && api->Publish != null &&
                    api->Publish(data, (uint)shapes.Length, server ? (byte)1 : (byte)0) == 0;
        }
        if (server) Installed = ok && shapes.Length != 0;
        return ok;
    }

    internal static void Start()
    {
        if (_channel is not null || !Network.Available) return;
        try
        {
            _channel = Network.Channel(Name, "1", required: false)
                .Register<Batch>(1, static (m, w) => m.Encode(w), Batch.Decode, Receive, NetDirection.ToClient);
            Network.Disconnected += static _ =>
            {
                if (!Incoming.Clear()) return;
                Apply([], false);
            };
        }
        catch (Exception ex)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"offers: {Name} unavailable. Joined clients keep the game's reach. {ex.Message}");
        }
    }

    internal sealed record Batch(uint Sequence, uint Offset, bool Last, ReachShape[] Rows)
    {
        internal void Encode(NetWriter w)
        {
            w.UInt32(Sequence).UInt32(Offset).Byte(Last ? (byte)1 : (byte)0).Byte((byte)Rows.Length);
            foreach (var s in Rows)
            {
                w.UInt32(s.Entity).UInt32(s.Range).Double(s.Reach);
                Write(s.Pose.Root);
                Write(s.Pose.Center);
                Write(s.Pose.Half);
                var q = s.Pose.Rotation;
                w.Single(q.X).Single(q.Y).Single(q.Z).Single(q.W);
            }
            void Write(Vector3 p) => w.Single(p.X).Single(p.Y).Single(p.Z);
        }

        internal static Batch Decode(ref NetReader r)
        {
            var (seq, offset, last, count) = (r.UInt32(), r.UInt32(), r.Byte(), r.Byte());
            if (last > 1 || count > BatchSize || (last == 0 && count != BatchSize))
                throw new NetFormatException("Invalid offer reach batch.");
            var rows = new ReachShape[count];
            for (var i = 0; i < count; i++)
                rows[i] = new(r.UInt32(), r.UInt32(), r.Double(),
                    new(Read(ref r), Read(ref r), Read(ref r), new(r.Single(), r.Single(), r.Single(), r.Single())));
            return new(seq, offset, last == 1, rows);
            static Vector3 Read(ref NetReader r) => new(r.Single(), r.Single(), r.Single());
        }
    }

    // Publish complete snapshots only. A late fragment from a previous connection,
    // or one that follows a missed batch, cannot replace the last complete set.
    internal sealed class Inbox
    {
        private object? _source;
        private uint _sequence;
        private readonly List<ReachShape> _rows = [];
        internal bool Clear()
        {
            if (_source == null) return false;
            _source = null;
            _rows.Clear();
            return true;
        }

        internal ReachShape[]? Accept(object peer, Batch batch)
        {
            if (batch.Offset == 0)
            {
                _rows.Clear();
                _sequence = batch.Sequence;
                _source = peer;
            }
            if (!ReferenceEquals(peer, _source) || batch.Sequence != _sequence || batch.Offset != _rows.Count) return null;
            foreach (var row in batch.Rows)
            {
                if (row.Entity == 0 || row.Range == 0 || !row.Pose.Valid || !double.IsFinite(row.Reach) || row.Reach <= 0)
                {
                    _rows.Clear();
                    return null;
                }
                _rows.Add(row);
            }
            if (!batch.Last) return null;
            var result = _rows.ToArray();
            _rows.Clear();
            return result;
        }
    }

    private static void Receive(Batch batch, NetContext ctx)
    {
        var peer = ctx.Sender;
        if (!peer.IsServer || !ReferenceEquals(peer, Network.Server) || peer.State != NetPeerState.Ready ||
            !peer.HasChannel(Name) || ServerWorldLinks.Here) return;
        if (Incoming.Accept(peer, batch) is { } rows) Apply(rows, false);
    }

    internal static void Stop()
    {
        if (Installed) Apply([], true);
        Sent.Clear();
        _step = 0;
    }

    internal static void Send(Dictionary<uint, ReachShape> active)
    {
        if (_channel is not { } channel || (active.Count == 0 && Sent.Count == 0)) return;
        // Cap moving-body traffic. Always send removals, and replay for a new link
        // or a world change even if every body is stationary.
        if (++_step % 3 != 1 && active.Count != 0) return;
        var peers = Network.Peers;
        foreach (var old in Sent.Keys)
            if (!peers.Contains(old) || old.State != NetPeerState.Ready || !old.HasChannel(Name)) Sent.Remove(old);
        foreach (var peer in peers)
        {
            if (peer.IsServer || peer.State != NetPeerState.Ready || !peer.HasChannel(Name)) continue;
            var here = peer.Player.IsPlayer ? World.Position(peer.Player)?.ToVector3() : null;
            ReachShape[] rows = here is { } at
                ? active.Values.Where(s => Vector3.DistanceSquared(s.Pose.Root, at) <= 64 * 64).ToArray() : [];
            if (!Sent.TryGetValue(peer, out var previous) && rows.Length == 0) continue;
            if (_step % 60 != 1 && rows.AsSpan().SequenceEqual(previous)) continue;
            var seq = ++_sequence;
            for (var i = 0; ; i += BatchSize)
            {
                var end = Math.Min(i + BatchSize, rows.Length);
                if (!channel.SendTo(peer, new Batch(seq, (uint)i, end == rows.Length, rows[i..end]))) break;
                if (end < rows.Length) continue;
                if (rows.Length == 0) Sent.Remove(peer);
                else Sent[peer] = rows;
                break;
            }
        }
    }
}
