// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.ContractTests;

public sealed unsafe partial class RidePlayerFlightTests
{
    [Fact]
    public void EasingIsVisualOnlyAndExitDoesNotWaitForIt()
    {
        var was = Attachments.BeginArrival;
        AttachmentHandle? started = null;
        var ease = new AttachmentEase(Sec(.35));
        try
        {
            Attachments.BeginArrival = (handle, relation) =>
            {
                Assert.Equal(ease, relation.EaseIn);
                started = handle;
                handle.Report = new(AttachmentArrivalState.Easing, .25f);
            };
            foreach (var wrong in new[] { default, ease with { MaxDistance = -1 }, ease with { MaxDistance = float.NaN },
                ease with { Curve = (AttachmentCurve)42 } })
                Assert.Equal(RideReason.InvalidSeat, RideSeats.Board(Seat() with { EaseIn = wrong }, new(Rider)).Reason);
            Assert.Equal(0, S.Attaches);
            var ride = Ride(Seat() with { EaseIn = ease });
            Assert.NotNull(started);
            Assert.Equal(ease, started.Current.Relation.EaseIn);
            Assert.Equal(ease, Now(ride).EaseIn);
            Assert.Equal(Saddle, S.Request.Offset);
            Assert.Equal(Saddle, Now(ride).Placed);
            Assert.Equal(started.Arrival, Now(ride).Arrival);
            Assert.True(Now(ride).Arrival.Easing);
            Assert.Equal(.25f, Now(ride).Arrival.Progress);
            Assert.Equal(0, S.Updates);
            Assert.False(RideSeats.EndAs(ride, RideExit.LetGo).Arrival.Easing);
        }
        finally { Attachments.BeginArrival = was; }
    }

    [Fact]
    public void OrdinaryRidesDoNotArmOrQueryAnyScreen()
    {
        var was = Attachments.BeginArrival;
        try
        {
            Attachments.BeginArrival = (_, _) => throw new InvalidOperationException("unexpected visual request");
            var ride = Ride();
            Assert.Null(Now(ride).EaseIn);
            Assert.Equal(default, Now(ride).Arrival);
        }
        finally { Attachments.BeginArrival = was; }
    }

    private static RiderViews.Approach _seen;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Begin(uint child, uint parent, ulong id, float seconds, float limit, uint curve)
    {
        _seen = new(id, new(child), new(parent), seconds, limit, curve);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PictureOf(uint child, ulong id, AttachmentArrival* result)
    {
        *result = new(AttachmentArrivalState.TooFar, 1);
        return 0;
    }

    [Fact]
    public void ARequestAndItsReceiptRoundTripAndAnOlderScreenSitsAtOnce()
    {
        var way = new RiderViews.Approach(91, new(Rider), new(Body), .35f, 5, 1);
        var answer = new RiderViews.Picture(91, new(AttachmentArrivalState.Easing, .75f));
        var w = new NetWriter();
        way.Encode(w);
        answer.Encode(w);
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(way, RiderViews.Approach.Decode(ref r));
        Assert.Equal(answer, RiderViews.Picture.Decode(ref r));
        Assert.True(r.End);
        Assert.False((answer with { Arrival = answer.Arrival with { Progress = float.NaN } }).Valid);
        // The game's own word counts, whatever its version is.
        static NetPeer Game(string version, params (string, string)[] says) => new(5)
        {
            KilnVersion = version, Properties = says.ToDictionary(p => p.Item1, p => p.Item2),
        };
        Assert.False(RiderViews.SupportsArrival(Game("0.2.0-dev.33.36")));
        Assert.False(RiderViews.SupportsArrival(Game("1.0.0", (RiderViews.EaseProperty, ""))));
        Assert.True(RiderViews.SupportsArrival(Game("0.2.0-dev.33.40", (RiderViews.EaseProperty, "1"))));
        Assert.Equal("", RiderViews.Eases);
        var table = Alloc<RiderViews.ArrivalTable>();
        table->Prefix.Header = new ServiceHeader { Size = (uint)sizeof(RiderViews.Table), Version = 1 };
        table->Ease = &Begin;
        table->Read = &PictureOf;
        Backend.Tables[RiderViews.ServiceName] = (nint)table;
        Assert.False(RiderViews.Draw(way));
        Assert.Equal(AttachmentArrivalState.Unavailable, RiderViews.ReadArrival(way.Child, 0).State);
        table->Prefix.Header.Size = (uint)sizeof(RiderViews.ArrivalTable);
        Assert.Equal("1", RiderViews.Eases);
        Assert.True(RiderViews.Draw(way));
        Assert.Equal(way, _seen);
        Assert.False(RiderViews.Draw(way with { Seconds = float.PositiveInfinity }));
        Assert.False(RiderViews.Draw(way with { Child = default }));
        Assert.False(RiderViews.Draw(way with { Limit = -1 }));
        Assert.Equal(new AttachmentArrival(AttachmentArrivalState.TooFar, 1), RiderViews.ReadArrival(way.Child, 91));
    }
}
