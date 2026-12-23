// SPDX-License-Identifier: MIT
// How a rider's move with a duration reaches the screens (since 0.2.0-dev.33.28): the Kiln channel "kiln:riders" v1
// (required: false, so it never blocks a join). The server tells everybody near where the rider goes and how long that takes;
// their game draws each frame between (kiln-world's rider_view.h). Without the message a rider is drawn in the server's steps
// as ever: on a client without Kiln, with an older Kiln, or for a move without a duration.
// Messages: Way (1). A Kiln that doesn't know a number drops it.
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

internal static unsafe class RiderViews
{
    internal const string ChannelName = "kiln:riders", ServiceName = "kiln.internal.rider_view";
    private const ushort MsgWay = 1;
    // Metres from which nobody sees a rider move on their mount.
    private const double Near = 250;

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
    }

    /// <summary>Opens the channel on both sides (Kiln's own, from Kiln.Gameplay's startup). Without kiln.net riders are drawn in steps.</summary>
    public static void Start()
    {
        if (_channel is not null || !Network.Available) return;
        try
        {
            _channel = Network.Channel(ChannelName, "1", required: false)
                .Register<RiderWay>(MsgWay, static (m, w) => m.Encode(w), static (ref NetReader r) => RiderWay.Decode(ref r),
                    static (m, _) => Draw(m), NetDirection.ToClient);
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
        if (_channel is not { } channel) return;
        try
        {
            if (World.Available && World.Position(way.Body) is { } at) channel.SendNear(at, Near, way);
            else channel.SendToAll(way);
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or ArgumentException)
        {
            Backend.Current.Log(0, LogLevel.Debug, $"kiln rides: a rider's way was not sent: {e.Message}");
        }
    }

    internal static Action<RiderWay>? Listening;  // tests

    /// <summary>A player's own game. False: it draws this rider as the server sends them.</summary>
    internal static bool Draw(RiderWay way)
    {
        if (!way.Sound) return false;
        var table = (Table*)Backend.Current.Service(ServiceName, 1);
        if (table is null || table->Header.Size < sizeof(Table) || table->Glide is null) return false;
        Pose to = new() { At = way.To.Position, Turn = way.To.Orientation };
        return table->Glide(way.Rider.Value, way.Body.Value, &to, way.Seconds) == 0;
    }
}
