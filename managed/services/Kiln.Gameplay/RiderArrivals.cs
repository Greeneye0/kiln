// SPDX-License-Identifier: MIT
// The existing riders channel, only for an explicitly eased root. Send while the native proposal is pending,
// before the engine publishes its component. The screen starts its own clock on the first matching frame.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe partial class RiderViews
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct ArrivalTable
    {
        public Table Prefix;
        public delegate* unmanaged[Cdecl]<uint, uint, ulong, float, float, uint, int> Ease;
        public delegate* unmanaged[Cdecl]<uint, ulong, AttachmentArrival*, int> Read;
    }

    internal readonly record struct Approach(ulong Id, EntityId Child, EntityId Parent, float Seconds, float Limit, uint Curve)
    {
        internal bool Valid => Id != 0 && !Child.IsNone && !Parent.IsNone && Child != Parent &&
            float.IsFinite(Seconds) && Seconds >= 0 && float.IsFinite(Limit) && Limit >= 0 && Curve <= 1;

        internal void Encode(NetWriter w) => w.UInt64(Id).Entity(Child).Entity(Parent).Single(Seconds).Single(Limit).UInt32(Curve);
        internal static Approach Decode(ref NetReader r) => new(r.UInt64(), r.Entity(), r.Entity(), r.Single(), r.Single(), r.UInt32());
    }

    internal readonly record struct Picture(ulong Id, AttachmentArrival Arrival)
    {
        internal void Encode(NetWriter w) => w.UInt64(Id).Byte((byte)Arrival.State).Single(Arrival.Progress);
        internal static Picture Decode(ref NetReader r) => new(r.UInt64(), new((AttachmentArrivalState)r.Byte(), r.Single()));
        internal bool Valid => Id != 0 && Arrival.State is >= AttachmentArrivalState.Easing and <= AttachmentArrivalState.Interrupted &&
            Arrival.Progress is >= 0 and <= 1;
    }

    // Tick thread only. The receipt belongs to one exact attachment, the answer to the one connection we sent it to.
    private sealed record SentArrival(AttachmentHandle Handle, Approach Message, NetPeer? Player, NetPeer[] Screens, bool Host, double Until);
    private static readonly Dictionary<ulong, SentArrival> SentArrivals = [];
    private static readonly Dictionary<ulong, (Approach Message, int Reported)> Incoming = [];
    private static IDisposable? _arrivalTick;
    private static int _arrivalGeneration;

    private static ArrivalTable* ArrivalNative
    {
        get
        {
            var t = (ArrivalTable*)Backend.Current.Service(ServiceName, 1);
            return t == null || t->Prefix.Header.Size < sizeof(ArrivalTable) || t->Ease == null || t->Read == null ? null : t;
        }
    }

    internal static bool Draw(Approach m)
    {
        if (!m.Valid) return false;
        var t = ArrivalNative;
        return t != null && t->Ease(m.Child.Value, m.Parent.Value, m.Id, m.Seconds, m.Limit, m.Curve) == 0;
    }

    internal static AttachmentArrival ReadArrival(EntityId child, ulong id)
    {
        var t = ArrivalNative;
        AttachmentArrival result = default;
        return t != null && t->Read(child.Value, id, &result) == 0 ? result : AttachmentArrival.Unavailable;
    }

    // A game says at the handshake that it draws the way into a seat. Not by its version: this came to two lines of Kiln.
    internal const string EaseProperty = "kiln.rides.ease";
    internal static string Eases => ArrivalNative != null ? "1" : "";
    internal static bool SupportsArrival(NetPeer game) => game.Properties.GetValueOrDefault(EaseProperty) == "1";

    private static void StartArrivalTick()
    {
        if (_arrivalTick != null && _arrivalGeneration == ServiceTick.Generation) return;
        SentArrivals.Clear();
        Incoming.Clear();
        _arrivalGeneration = ServiceTick.Generation;
        _arrivalTick = ServiceTick.Add("kiln attachment arrivals", AdvanceArrivals);
    }

    private static void BeginArrival(AttachmentHandle handle, AttachmentRelation relation)
    {
        try
        {
            if (relation.EaseIn is not { } ease) return;
            var m = new Approach(handle.Id, relation.Child.Id, relation.Parent.Id, (float)ease.Over.TotalSeconds,
                ease.MaxDistance, (uint)ease.Curve);
            var host = Game.IsHost && Draw(m);
            var local = host && Game.IsHostPlayer(m.Child);
            var sent = new List<NetPeer>();
            NetPeer? player = null;
            if (_channel is { } channel)
            {
                var at = World.Available ? World.Position(m.Parent) : null;
                foreach (var p in Network.Peers)
                {
                    if (p.IsServer || p.State != NetPeerState.Ready || !p.HasChannel(ChannelName) ||
                        !SupportsArrival(p) || p.Player.IsNone) continue;
                    if (p.Player != m.Child && at is { } body && World.Position(p.Player) is { } there &&
                        there.DistanceTo(body) > Near) continue;
                    if (!channel.SendTo(p, m)) continue;
                    if (p.Player == m.Child) player = p;
                    sent.Add(p);
                }
            }
            if (!host && sent.Count == 0) return;
            if (local || player != null) handle.Report = new(AttachmentArrivalState.Waiting, 0);
            StartArrivalTick();
            SentArrivals[m.Id] = new(handle, m, player, sent.ToArray(), local, Environment.TickCount64 + (ease.Over.TotalSeconds + 5) * 1000);
        }
        catch (Exception e)
        {
            // The native carry was accepted already. Never lose its handle for a visual failure.
            Backend.Current.Log(0, LogLevel.Debug, $"kiln rides: could not send the start of a seat. {e.Message}");
        }
    }

    private static void Receive(Approach message, NetContext ctx)
    {
        if (!ctx.Sender.IsServer || !ReferenceEquals(ctx.Sender, Network.Server) || Game.IsHost || !message.Valid) return;
        var drawn = Draw(message);
        if (message.Seconds == 0)
        {
            Incoming.Remove(message.Id);
            return;
        }
        if (!SeatedRiders.Own(message.Child)) return;
        if (!drawn)
        {
            _channel?.SendToServer(new Picture(message.Id, AttachmentArrival.Unavailable));
            return;
        }
        StartArrivalTick();
        Incoming.TryAdd(message.Id, (message, -1));
    }

    private static void Report(Picture report, NetContext ctx)
    {
        if (!report.Valid || !SentArrivals.TryGetValue(report.Id, out var sent) ||
            !ReferenceEquals(sent.Player, ctx.Sender) || ctx.Sender.Player != sent.Message.Child ||
            sent.Handle.Report.State is not (AttachmentArrivalState.Waiting or AttachmentArrivalState.Easing)) return;
        sent.Handle.Report = report.Arrival;
    }

    private static void ForgetArrivals()
    {
        foreach (var (message, _) in Incoming.Values) Draw(message with { Seconds = 0 });
        Incoming.Clear();
    }

    private static void AdvanceArrivals(in TickInfo tick)
    {
        foreach (var (id, sent) in SentArrivals)
        {
            var handle = sent.Handle;
            // End before reuse even when the handle is a plain attachment, the player travels or the mod unloads.
            var ended = Attachments.ExactReceipt(handle).Status is not (AttachmentStatus.Active or AttachmentStatus.Pending);
            if (ended)
            {
                SentArrivals.Remove(id);
                handle.Report = default;
                var end = sent.Message with { Seconds = 0 };
                if (Game.IsHost) Draw(end);
                foreach (var p in sent.Screens)
                    if (p.State == NetPeerState.Ready) _channel?.SendTo(p, end);
            }
            else if (handle.Report.State is AttachmentArrivalState.Waiting or AttachmentArrivalState.Easing)
            {
                if (sent.Host) handle.Report = ReadArrival(sent.Message.Child, id);
                else if (Environment.TickCount64 >= sent.Until) handle.Report = AttachmentArrival.Unavailable;
            }
        }
        foreach (var (id, (message, reported)) in Incoming)
        {
            var picture = ReadArrival(message.Child, id);
            if (picture.State == AttachmentArrivalState.Waiting) continue;
            if (picture.State == AttachmentArrivalState.None) picture = new(AttachmentArrivalState.Interrupted, 0);
            // The client getter is exact to a picture. Send only changes of tenths and the final answer.
            int part = (int)(picture.Progress * 10);
            if (picture.Easing && part == reported) continue;
            if (picture.Easing) Incoming[id] = (message, part);
            else Incoming.Remove(id);
            _channel?.SendToServer(new Picture(id, picture));
        }
        if (SentArrivals.Count != 0 || Incoming.Count != 0) return;
        _arrivalTick?.Dispose();
        _arrivalTick = null;
    }
}
