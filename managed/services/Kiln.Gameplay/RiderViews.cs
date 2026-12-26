// SPDX-License-Identifier: MIT
// How a rider's move with a duration reaches the screens (since 0.2.0-dev.33.28): the Kiln channel "kiln:riders" v1
// (required: false, so it never blocks a join). The server tells everybody near where the rider goes and how long that takes;
// their game draws each frame between (kiln-world's rider_view.h). Without the message a rider is drawn in the server's steps
// as ever: on a client without Kiln, with an older Kiln, or for a move without a duration.
// A rider who goes with a slot of the mount (RideSlots.cs) is told the same way, and again every two seconds.
// Messages: Way (1), OnSlot (2), to the rider alone Lead (3, FlightLead.cs), and since 0.2.0-dev.33.31 Seated (4,
// RiderSeated.cs): who sits at all. Since mod API 0.2.80 (0.2.0-dev.33.37) Approach (5) and the rider's Picture (6) in RiderArrivals.cs.
// A Kiln that doesn't know a number drops it.
namespace Kiln;

/// <summary>The server to everybody near: this rider goes from where they are drawn to <paramref name="To"/> on
/// <paramref name="Body"/> in <paramref name="Seconds"/> (0: they are there now).</summary>
internal readonly record struct RiderWay(EntityId Rider, EntityId Body, AttachmentOffset To, float Seconds)
{
    internal void Encode(NetWriter w)
    {
        var (p, q) = (To.Position, To.Orientation);
        w.Entity(Rider).Entity(Body).Single(Seconds).Single(p.X).Single(p.Y).Single(p.Z).Single(q.X).Single(q.Y).Single(q.Z).Single(q.W);
    }

    internal static RiderWay Decode(ref NetReader r)
    {
        var (rider, body, seconds) = (r.Entity(), r.Entity(), r.Single());
        System.Numerics.Vector3 at = new(r.Single(), r.Single(), r.Single());
        return new(rider, body, new(at, new(r.Single(), r.Single(), r.Single(), r.Single())), seconds);
    }

    internal bool Sound => !Rider.IsNone && !Body.IsNone && float.IsFinite(Seconds) && Seconds >= 0 && RideSeats.ValidateOffset(To);
}

/// <summary>The server to everybody near: this rider goes with <paramref name="Slot"/> of <paramref name="Body"/>
/// (<see cref="BodySlots.None"/>: with its root again; <see cref="BodySlots.Over"/>: the ride is over). <paramref name="Rest"/> is
/// where that slot is on a mount at rest, <paramref name="Place"/> where the rider is then. The change takes
/// <paramref name="Seconds"/>.</summary>
internal readonly record struct RiderOnSlot(EntityId Rider, EntityId Body, byte Slot, AttachmentOffset Rest, AttachmentOffset Place, float Seconds)
{
    internal void Encode(NetWriter w)
    {
        w.Entity(Rider).Entity(Body).Byte(Slot).Single(Seconds);
        foreach (var (p, q) in (ReadOnlySpan<AttachmentOffset>)[Rest, Place])
            w.Single(p.X).Single(p.Y).Single(p.Z).Single(q.X).Single(q.Y).Single(q.Z).Single(q.W);
    }

    internal static RiderOnSlot Decode(ref NetReader r)
    {
        var (rider, body, slot, seconds) = (r.Entity(), r.Entity(), r.Byte(), r.Single());
        var rest = Offset(ref r);
        return new(rider, body, slot, rest, Offset(ref r), seconds);

        static AttachmentOffset Offset(ref NetReader r)
        {
            System.Numerics.Vector3 at = new(r.Single(), r.Single(), r.Single());
            return new(at, new(r.Single(), r.Single(), r.Single(), r.Single()));
        }
    }

    internal bool Sound => !Rider.IsNone && !Body.IsNone && float.IsFinite(Seconds) && Seconds >= 0 &&
        RideSeats.ValidateOffset(Rest) && RideSeats.ValidateOffset(Place);
}

internal static unsafe partial class RiderViews
{
    internal const string ChannelName = "kiln:riders", ServiceName = "kiln.internal.rider_view";
    private const ushort MsgWay = 1, MsgOnSlot = 2, MsgSeated = 4;
    // Metres from which nobody sees a rider move on their mount.
    internal const double Near = 250;

    private static NetChannel? _channel;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct Pose
    {
        public System.Numerics.Vector3 At;
        public System.Numerics.Quaternion Turn;
    }

    // native/services/world/rider_view.h Table
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, uint, Pose*, float, int> Glide;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, Pose*, Pose*, float, int> Seat;
    }

    /// <summary>Opens the channel on both sides (Kiln's own, from Kiln.Gameplay's startup). Without kiln.net riders are drawn in steps.</summary>
    public static void Start()
    {
        Attachments.BeginArrival = BeginArrival;
        Attachments.ReadArrival = static child => ReadArrival(child, 0);
        if (_channel is not null || !Network.Available) return;
        try
        {
            _channel = Network.Channel(ChannelName, "1", required: false)
                .Register<RiderWay>(MsgWay, static (m, w) => m.Encode(w), static (ref NetReader r) => RiderWay.Decode(ref r),
                    static (m, _) => Draw(m), NetDirection.ToClient)
                .Register<RiderOnSlot>(MsgOnSlot, static (m, w) => m.Encode(w), static (ref NetReader r) => RiderOnSlot.Decode(ref r),
                    static (m, _) => Draw(m), NetDirection.ToClient)
                .Register<RiderLead>(MsgLead, static (m, w) => m.Encode(w), static (ref NetReader r) => RiderLead.Decode(ref r),
                    static (m, _) => Draw(m, Network.Server?.RoundTrip), NetDirection.ToClient)
                .Register<RiderSeated>(MsgSeated, static (m, w) => m.Encode(w), static (ref NetReader r) => RiderSeated.Decode(ref r),
                    static (m, _) => { SeatedRiders.Heard(m); RiderBlows.Heard(m); }, NetDirection.ToClient)
                .Register<Approach>(5, static (m, w) => m.Encode(w), Approach.Decode, Receive, NetDirection.ToClient)
                .Register<Picture>(6, static (m, w) => m.Encode(w), Picture.Decode, Report, NetDirection.ToServer);
            // This game strikes as on the ground from a seat that asks for it (RiderBlows.cs): a server asks before it does.
            Network.SetHandshakeProperty(RiderBlows.Property, static () => RiderBlows.Able);
            Network.SetHandshakeProperty(EaseProperty, static () => Eases);
            SeatedRiders.Somebody += RiderSplash.Want;
            Network.Disconnected += static _ => { SeatedRiders.Clear(); ForgetArrivals(); };
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln rides: channel {ChannelName}: {e.Message}; riders are drawn in the server's steps");
        }
    }

    /// <summary>Server, tick thread: what the ride seats tell. Never throws: the ride goes on whatever the network does.</summary>
    internal static void Tell(RiderWay way)
    {
        Listening?.Invoke(way);
        Send(way.Body, way);
    }

    /// <inheritdoc cref="Tell(RiderWay)"/>
    internal static void Tell(RiderOnSlot seat)
    {
        SlotListening?.Invoke(seat);
        Send(seat.Body, seat);
    }

    /// <inheritdoc cref="Tell(RiderWay)"/>
    internal static void Tell(RiderSeated seated)
    {
        SeatedListening?.Invoke(seated);
        try { RiderBlows.Serve(seated); }
        catch (Exception e)  // as Send: the ride goes on
        {
            Backend.Current.Log(0, LogLevel.Debug, $"kiln rides: a rider's blows: {e.Message}");
        }
        Send(seated.Body, seated);
    }

    private static void Send<T>(EntityId body, T message) where T : notnull
    {
        if (_channel is not { } channel) return;
        try
        {
            if (World.Available && World.Position(body) is { } at) channel.SendNear(at, Near, message);
            else channel.SendToAll(message);
        }
        catch (Exception e)  // whatever it is: thrown on, it would close the ride
        {
            Backend.Current.Log(0, LogLevel.Debug, $"kiln rides: a rider's place was not sent: {e.Message}");
        }
    }

    internal static Action<RiderWay>? Listening;  // tests
    internal static Action<RiderOnSlot>? SlotListening;
    internal static Action<RiderSeated>? SeatedListening;

    /// <summary>A player's own game. False: it draws this rider as the server sends them.</summary>
    internal static bool Draw(RiderWay way)
    {
        if (!way.Sound || Native is not { } table) return false;
        var to = PoseOf(way.To);
        return ((Table*)table)->Glide(way.Rider.Value, way.Body.Value, &to, way.Seconds) == 0;
    }

    /// <inheritdoc cref="Draw(RiderWay)"/>
    internal static bool Draw(RiderOnSlot seat)
    {
        if (!seat.Sound || Native is not { } table) return false;
        var (rest, place) = (PoseOf(seat.Rest), PoseOf(seat.Place));
        return ((Table*)table)->Seat(seat.Rider.Value, seat.Body.Value, seat.Slot, &rest, &place, seat.Seconds) == 0;
    }

    private static Pose PoseOf(AttachmentOffset offset) => new() { At = offset.Position, Turn = offset.Orientation };

    private static nint? Native
    {
        get
        {
            var table = (Table*)Backend.Current.Service(ServiceName, 1);
            return table is null || table->Header.Size < sizeof(Table) || table->Glide is null || table->Seat is null ? null : (nint)table;
        }
    }
}
