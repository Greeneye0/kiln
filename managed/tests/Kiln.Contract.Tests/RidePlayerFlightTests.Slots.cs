// SPDX-License-Identifier: MIT
// A rider who goes with a slot of the mount's body (0.2.0-dev.33.28): where the server puts them, what the screens near hear, and
// the sums behind it.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.ContractTests;

public sealed unsafe partial class RidePlayerFlightTests
{
    private const byte Back00 = 16;  // Generic00

    /// <summary>The mount's back in the fake world, and what the seats tell the screens near.</summary>
    private sealed class MountsBack : IDisposable
    {
        internal AttachmentOffset? Now = Rest;
        internal readonly List<RiderOnSlot> Seats = [];

        internal MountsBack()
        {
            BodySlots.ForTests = new(0, 32, 48, 36, 0, 12, 24, 36, new Dictionary<string, byte> { ["Chest"] = 2, ["Generic00"] = Back00 });
            BodySlots.PlaceForTests = (body, slot) => body.Value == Body && slot == Back00 ? Now : null;
            RiderViews.SlotListening = Seats.Add;
        }

        internal void Leans(float degrees) => Now = RidePlaces.Compose(Lean(degrees), Rest);

        public void Dispose()
        {
            BodySlots.ForTests = null;
            BodySlots.PlaceForTests = null;
            RiderViews.SlotListening = null;
        }
    }

    // A joint's axes point anywhere: this one lies on its side.
    private static readonly AttachmentOffset Rest = new(new Vector3(0, 1.6f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2));
    private static readonly RideSlot OnBack = new("Generic00") { Rest = Rest };
    private static AttachmentOffset Lean(float degrees) =>
        new(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, degrees * MathF.PI / 180));

    private static void Close(AttachmentOffset expected, AttachmentOffset? actual, float metres = 0.006f)
    {
        Assert.NotNull(actual);
        Assert.True(Vector3.Distance(expected.Position, actual.Value.Position) <= metres, $"{actual.Value.Position} isn't {expected.Position}");
        Assert.True(MathF.Abs(Quaternion.Dot(expected.Orientation, actual.Value.Orientation)) > 0.9998f, $"{actual.Value.Orientation} isn't {expected.Orientation}");
    }

    [Fact]
    public void ARiderGoesWithTheSlotOfTheirSeat()
    {
        using var back = new MountsBack();
        back.Leans(18);
        var id = Ride(Seat() with { Slot = OnBack });
        var with = RidePlaces.Compose(Lean(18), Saddle);
        Assert.True(Vector3.Distance(with.Position, Saddle.Position) > 0.6f);  // the 60 cm of the request
        Close(with, S.Offset);  // from the first step on: attached there, not moved there
        Assert.Equal(0, S.Updates);
        Assert.Equal((Saddle, (RideSlot?)OnBack, (AttachmentOffset?)null), (Now(id).Offset, Now(id).Slot, Now(id).MovingTo));
        Close(with, Now(id).Placed);

        back.Leans(-10);
        Walk(3);
        Close(RidePlaces.Compose(Lean(-10), Saddle), S.Offset);
        Close(RidePlaces.Compose(Lean(-10), Saddle), Now(id).Placed);
        Assert.Equal(Saddle, Now(id).Offset);

        var updates = S.Updates;
        back.Leans(-10.1f);  // it breathes: nothing to tell the world
        Walk(5);
        Assert.Equal(updates, S.Updates);

        var seat = Assert.Single(back.Seats);
        Assert.Equal((new EntityId(Rider), new EntityId(Body), Back00, Rest, Saddle, 0f), (seat.Rider, seat.Body, seat.Slot, seat.Rest, seat.Place, seat.Seconds));
        Walk(60);
        Assert.InRange(back.Seats.Count, 2, 3);  // again every two seconds, for who came near since
        Assert.All(back.Seats, s => Assert.Equal(seat, s));
        back.Seats.Clear();
        RideSeats.EndAs(id, RideExit.LetGo);
        Walk(3);
        Assert.Equal(RideStatus.Ended, Now(id).Status);
        Assert.Equal(BodySlots.Over, Assert.Single(back.Seats).Slot);
    }

    [Fact]
    public void ASeatInTheSlotsOwnFrameNeedsNoRest()
    {
        using var back = new MountsBack();
        var above = new AttachmentOffset(new Vector3(0, 0, 0.3f), Quaternion.Identity);  // along this joint's z, which points up
        var id = Ride(Seat() with { Offset = above, Slot = new RideSlot("Generic00") });
        Close(new(new Vector3(0, 1.9f, 0), Rest.Orientation), S.Offset);
        Assert.Equal(above, Now(id).Offset);
        Walk(1);
        Assert.Equal(RidePlaces.Root, back.Seats[0].Rest);
    }

    [Fact]
    public void ASlotIsTakenAndLeftSoftlyDuringTheRide()
    {
        using var back = new MountsBack();
        var id = Ride();
        back.Leans(20);
        var with = RidePlaces.Compose(Lean(20), Saddle);
        Walk(3);
        Assert.Equal((0, 0, Saddle), (S.Updates, back.Seats.Count, Now(id).Placed));  // a ride without a slot: nothing at all

        Assert.Equal((RideReason.None, (RideSlot?)OnBack), (RideSeats.SetSlot(id, OnBack, Sec(1)).Reason, Now(id).Slot));
        List<float> x = [];
        for (var i = 0; i < 34; i++)
        {
            Walk(1);
            x.Add(Now(id).Placed.Position.X);
        }
        Close(with, Now(id).Placed);
        Assert.All(x.Zip(x.Skip(1)), p => Assert.InRange(p.First - p.Second, -0.001f, 0.07f));  // two steps' worth of 68 cm at most
        Assert.InRange(x[15], with.Position.X * 0.6f, with.Position.X * 0.35f);
        Assert.Equal((Back00, 1f, Saddle), (back.Seats[0].Slot, back.Seats[0].Seconds, back.Seats[0].Place));
        Assert.Equal(Saddle, Now(id).Offset);

        back.Seats.Clear();
        Assert.Null(RideSeats.SetSlot(id, null, Sec(0.5)).Slot);
        Walk(20);
        Assert.Equal((Saddle, Saddle), (S.Offset, Now(id).Placed));  // to the hair
        Assert.Equal((BodySlots.None, 0.5f), (Assert.Single(back.Seats).Slot, back.Seats[0].Seconds));
        var updates = S.Updates;
        back.Leans(-20);
        Walk(70);
        Assert.Equal((updates, 1), (S.Updates, back.Seats.Count));
    }

    [Fact]
    public void AMoveOnASlotIsOneOnAMountAtRest()
    {
        using var back = new MountsBack();
        using var told = new Told();
        back.Leans(18);
        var id = Ride(Seat() with { Slot = OnBack });
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(id, Far, Sec(0.5)).Status);
        Walk(8);
        Assert.InRange(RidePlaces.Compose(RidePlaces.Inverse(Lean(18)), S.Offset).Position.Z, 1.1f, 1.7f);
        Walk(12);
        Assert.Equal((Far, (AttachmentOffset?)null), (Now(id).Offset, Now(id).MovingTo));
        Close(RidePlaces.Compose(Lean(18), Far), S.Offset);
        Assert.Equal([new RiderWay(new(Rider), new(Body), Far, 0.5f)], told.Ways);
        Assert.Equal(RideMoveStatus.There, RideSeats.Move(id, Far).Status);

        // At once: a screen that works the place out from the slot has to hear of it, long after the last way too.
        Walk(60);
        told.Ways.Clear();
        RideSeats.Move(id, Front);
        Walk(3);
        Close(RidePlaces.Compose(Lean(18), Front), S.Offset);
        Assert.Equal(Front, Now(id).Offset);
        Assert.Equal([new RiderWay(new(Rider), new(Body), Front, 0)], told.Ways);
        RideSeats.Move(id, Front);
        Walk(2);
        Assert.Single(told.Ways);
    }

    [Fact]
    public void AWayAndASlotInOneStepAreToldInTheirOrder()
    {
        using var back = new MountsBack();
        using var told = new Told();
        var id = Ride();
        RideSeats.Move(id, Far, Sec(1));
        RideSeats.SetSlot(id, OnBack);
        Step();
        Assert.Equal((Saddle, Far), (Assert.Single(back.Seats).Place, Assert.Single(told.Ways).To));  // the way begins at the saddle

        // On a way that the screens have heard of, the seat is at its end.
        RideSeats.SetSlot(id, null);
        Walk(3);
        Assert.Equal((BodySlots.None, Far), (back.Seats[^1].Slot, back.Seats[^1].Place));
    }

    [Fact]
    public void ASlotTakenWhileAMoveIsOnItsWayLosesNeither()
    {
        using var back = new MountsBack();
        back.Leans(18);
        var id = Ride();
        RideSeats.Move(id, Front);
        Assert.Equal(1, S.Updates);  // sent as it is
        RideSeats.SetSlot(id, OnBack);
        Walk(1);
        Assert.Equal((Front, (AttachmentOffset?)null), (Now(id).Offset, Now(id).MovingTo));
        Walk(3);
        Assert.Equal(Front, Now(id).Offset);
        Close(RidePlaces.Compose(Lean(18), Front), S.Offset);
    }

    [Fact]
    public void AnEndWaitsForTheSlotsOwnStepOnly()
    {
        using var back = new MountsBack();
        var id = Ride(Seat() with { Slot = OnBack });
        back.Leans(18);
        Step();
        Assert.NotNull(S.Pending);
        var waiting = RideSeats.End(id);
        Assert.Equal((RideStatus.Active, RideReason.Voluntary), (waiting.Status, waiting.Reason));
        back.Leans(5);
        Walk(1);
        Assert.Equal(RideStatus.Ended, Now(id).Status);
        Close(RidePlaces.Compose(Lean(18), Saddle), S.Offset);
    }

    [Fact]
    public void ASlotThatCannotBeUsedIsRefusedAndTheOldOneStays()
    {
        using var back = new MountsBack();
        var player = new EntityId(Rider);
        Assert.Equal(RideReason.InvalidSeat, RideSeats.Board(Seat() with { Slot = new RideSlot("Tail") }, player).Reason);
        Assert.Equal(RideReason.InvalidSeat, RideSeats.Board(Seat() with { Slot = default(RideSlot) }, player).Reason);
        Assert.Equal(RideReason.InvalidSeat, RideSeats.Board(Seat() with { Slot = OnBack with { Rest = default(AttachmentOffset) } }, player).Reason);
        Assert.Equal(RideReason.InvalidSeat, RideSeats.Board(Seat() with { Slot = OnBack, Target = AttachmentTarget.Point(3), InheritScale = false }, player).Reason);

        var id = Ride(Seat() with { Slot = OnBack });
        foreach (var (slot, why) in ((RideSlot, RideReason)[])[(new("Tail"), RideReason.InvalidSeat), (new("Chest"), RideReason.Unavailable),
                     (OnBack with { Rest = new(new Vector3(float.NaN, 0, 0), Quaternion.Identity) }, RideReason.InvalidSeat)])
        {
            var refused = RideSeats.SetSlot(id, slot);
            Assert.Equal((RideStatus.Active, why, (RideSlot?)OnBack), (refused.Status, refused.Reason, refused.Slot));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => RideSeats.SetSlot(id, null, Sec(-1)));
        Assert.Equal((RideStatus.Refused, RideReason.Stale), (RideSeats.SetSlot(default, OnBack).Status, RideSeats.SetSlot(default, OnBack).Reason));
        BodySlots.ForTests = null;  // a build whose slots aren't understood
        Assert.Equal(RideReason.Unavailable, RideSeats.SetSlot(id, new RideSlot("Chest")).Reason);
    }

    [Fact]
    public void BoardingWaitsForTheSlotAndTheRideOutlivesItsLoss()
    {
        using var back = new MountsBack { Now = null };
        var boarding = RideSeats.Board(Seat() with { Slot = OnBack }, new EntityId(Rider));
        _boarded.Add(boarding.Id);
        Step(5);
        Assert.Equal((RideStatus.Boarding, 0), (Now(boarding.Id).Status, S.Attaches));
        back.Leans(18);
        Step();
        S.Attachment = AttachmentStatus.Active;
        Step();
        Assert.Equal(RideStatus.Active, Now(boarding.Id).Status);
        var with = RidePlaces.Compose(Lean(18), Saddle);
        Close(with, S.Offset);

        back.Now = null;  // the body's graph goes for a moment: the rider stays as they were
        Walk(10);
        Assert.Equal(RideStatus.Active, Now(boarding.Id).Status);
        Close(with, S.Offset);
        RideSeats.EndAs(boarding.Id, RideExit.LetGo);
        Walk(3);

        S.Attachment = AttachmentStatus.Pending;
        var never = RideSeats.Board(Seat() with { Slot = OnBack }, new EntityId(Rider));
        _boarded.Add(never.Id);
        Step(70);
        Assert.Equal(RideReason.TimedOut, Now(never.Id).Reason);
    }

    // ---- the sums, and the game's bytes ----

    [Theory]
    [InlineData(0f, 1f)]
    [InlineData(200f, 1f)]
    [InlineData(77f, 1.5f)]
    public void ASlotsPlaceIsOneOnTheBodyHoweverItStands(float degrees, float scale)
    {
        var body = Quaternion.Normalize(new Quaternion(0.1f, MathF.Sin(degrees * MathF.PI / 360), -0.05f, MathF.Cos(degrees * MathF.PI / 360)));
        for (var turn = 0; turn < 360; turn += 30)
            foreach (var axis in (Vector3[])[Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Vector3.Normalize(new(1, -2, 0.5f))])
            {
                var joint = new AttachmentOffset(new Vector3(0.1f, 1.6f, -0.2f), Quaternion.CreateFromAxisAngle(axis, turn * MathF.PI / 180));
                Vector3 Seen(Vector3 v) => Vector3.Transform(v * scale, body);
                Vector3[] columns =
                [
                    Seen(Vector3.Transform(Vector3.UnitX * 1.2f, joint.Orientation)), Seen(Vector3.Transform(Vector3.UnitY * 1.2f, joint.Orientation)),
                    Seen(Vector3.Transform(Vector3.UnitZ * 1.2f, joint.Orientation)), Seen(joint.Position),
                ];
                Close(joint with { Position = joint.Position * scale }, RidePlaces.OfColumns(columns, body), 0.0001f);
                columns[0] = -columns[0];
                Assert.Null(RidePlaces.OfColumns(columns, body));
            }
        Assert.Null(RidePlaces.OfColumns(new Vector3[4], body));
        Assert.Null(RidePlaces.OfColumns([Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, new(float.NaN, 0, 0)], body));
    }

    [Fact]
    public void ThereAndBackIsNowhere()
    {
        var a = new AttachmentOffset(new Vector3(1, 2, 3), Quaternion.CreateFromYawPitchRoll(1, 0.5f, -0.2f));
        var b = new AttachmentOffset(new Vector3(-2, 0, 1), Quaternion.CreateFromYawPitchRoll(-2, 0.1f, 3));
        Close(RidePlaces.Root, RidePlaces.Compose(a, RidePlaces.Inverse(a)), 0.0001f);
        Close(b, RidePlaces.Compose(RidePlaces.Inverse(a), RidePlaces.Compose(a, b)), 0.0001f);
        // As the game puts a child on its target: the target's place, then the offset in its axes.
        Close(new(new Vector3(2, 2, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)),
            RidePlaces.Compose(new(new Vector3(1, 2, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)), new(Vector3.UnitZ, Quaternion.Identity)), 0.0001f);
    }

    private static readonly List<RiderOnSlot> Seated = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SeatOn(uint rider, uint body, uint slot, RiderViews.Pose* rest, RiderViews.Pose* place, float seconds)
    {
        Seated.Add(new(new(rider), new(body), (byte)slot, new(rest->At, rest->Turn), new(place->At, place->Turn), seconds));
        return 0;
    }

    [Fact]
    public void TheSeatsMessageArrivesAsItWasSentAndNonsenseIsDropped()
    {
        var seat = new RiderOnSlot(new(Rider), new(Body), Back00, Rest, Far, 0.3f);
        var w = new NetWriter();
        seat.Encode(w);
        Assert.Equal(69, w.Length);
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(seat, RiderOnSlot.Decode(ref r));
        Assert.True(r.End);

        Seated.Clear();
        Assert.False(RiderViews.Draw(seat));
        var table = Alloc<RiderViews.Table>();
        table->Header = new ServiceHeader { Size = (uint)sizeof(RiderViews.Table), Version = 1 };
        table->Glide = &Glide;
        table->Seat = &SeatOn;
        Backend.Tables[RiderViews.ServiceName] = (nint)table;
        Assert.True(RiderViews.Draw(seat));
        Assert.Equal([seat], Seated);
        foreach (var bad in (RiderOnSlot[])[seat with { Rider = default }, seat with { Body = default }, seat with { Seconds = -1 },
                     seat with { Rest = default }, seat with { Place = new(new Vector3(0, float.NaN, 0), Quaternion.Identity) }])
            Assert.False(RiderViews.Draw(bad));
        Assert.Single(Seated);
    }
}
