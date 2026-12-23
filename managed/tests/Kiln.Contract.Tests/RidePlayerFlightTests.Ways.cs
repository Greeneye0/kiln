// SPDX-License-Identifier: MIT
// RideSeats.Move with a duration (0.2.0-dev.33.28): the server's line, what it tells the screens near, and the message itself.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.ContractTests;

public sealed unsafe partial class RidePlayerFlightTests
{
    private static readonly AttachmentOffset Far = new(new Vector3(0, 2, 3), Quaternion.Identity);  // 3 m from the saddle
    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>What the seats tell the screens near while the test runs.</summary>
    private sealed class Told : IDisposable
    {
        internal readonly List<RiderWay> Ways = [];
        internal Told() => RiderViews.Listening = Ways.Add;
        public void Dispose() => RiderViews.Listening = null;
    }

    // The engine confirms every place at once: `steps` server steps of the test's length.
    private void Walk(int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            Confirm();
            Step();
        }
    }

    private const double StepSeconds = 1.0 / 30;  // ContractTest.Step

    [Fact]
    public void AMoveWithADurationGoesInEvenStepsAndEndsExactlyThere()
    {
        using var told = new Told();
        var id = Ride();
        Assert.Equal(new RideMove(RideMoveStatus.Moving, RideReason.None, Saddle), RideSeats.Move(id, Far, Sec(1)));
        Assert.Equal((Saddle, (AttachmentOffset?)Far, Sec(1)), (Now(id).Offset, Now(id).MovingTo, Now(id).MoveLeft));
        Assert.Equal(0, S.Updates);

        List<float> seen = [];
        for (var i = 0; i < 29; i++)
        {
            Walk(1);
            seen.Add(S.Pending?.Position.Z ?? S.Offset.Position.Z);
        }
        Assert.Equal(3 * StepSeconds, seen[0], 0.001);
        Assert.All(seen.Zip(seen.Skip(1)), p => Assert.Equal(3 * StepSeconds, p.Second - p.First, 0.001));
        Assert.Equal((AttachmentOffset?)Far, Now(id).MovingTo);
        Assert.InRange(Now(id).MoveLeft.TotalSeconds, 0.001, 0.05);

        Walk(4);
        Assert.Equal((Far, (AttachmentOffset?)null, TimeSpan.Zero), (Now(id).Offset, Now(id).MovingTo, Now(id).MoveLeft));
        Assert.Equal([new RiderWay(new(Rider), new(Body), Far, 1)], told.Ways);
        var updates = S.Updates;
        Walk(5);
        Assert.Equal(updates, S.Updates);
    }

    [Fact]
    public void TheLineTurnsTheRiderTooAndASlowEngineGetsTheNewestPlaceOfIt()
    {
        var id = Ride();
        var turned = new AttachmentOffset(Saddle.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
        RideSeats.Move(id, turned, Sec(0.5));
        Step(7);  // the first update is still pending: nothing else is sent
        Assert.Equal(1, S.Updates);
        Walk(1);
        var half = 2 * MathF.Acos(Math.Clamp(S.Pending!.Value.Orientation.W, -1, 1)) * 180 / MathF.PI;
        Assert.InRange(half, 45, 52);
        Walk(20);
        Assert.Equal(turned, Now(id).Offset);
    }

    [Fact]
    public void ACurveIsOneWayAfterTheOther()
    {
        using var told = new Told();
        var id = Ride();
        RideSeats.Move(id, Far, Sec(1));
        Walk(15);
        var at = S.Pending!.Value.Position.Z;
        Assert.Equal(1.5, at, 0.06);
        RideSeats.Move(id, Front, Sec(1));  // from where they are, not from the saddle and not from Far
        Assert.Equal((AttachmentOffset?)Front, Now(id).MovingTo);
        Walk(1);
        Assert.Equal(at - (1.5 - 1) * StepSeconds, S.Pending!.Value.Position.Z, 0.01);
        Walk(33);
        Assert.Equal(Front, Now(id).Offset);
        Assert.Equal([Far, Front], told.Ways.Select(w => w.To));
    }

    [Fact]
    public void TheArcOfTheDocsArrivesInItsTime()
    {
        using var told = new Told();
        var id = Ride();
        var steps = 0;
        for (var there = false; !there && steps < 60; steps++)
        {
            if (steps % 3 == 0)
            {
                var seconds = steps * StepSeconds;
                var then = Math.Min(seconds + 0.15, 0.8);
                var part = (float)(then / 0.8);
                var place = Vector3.Lerp(Saddle.Position, Far.Position, part) + Vector3.UnitY * (0.3f * MathF.Sin(MathF.PI * part));
                var to = part >= 1 ? Far : new AttachmentOffset(place, Quaternion.Identity);
                there = RideSeats.Move(id, to, Sec(Math.Max(0, then - seconds))).Status == RideMoveStatus.There;
            }
            Walk(1);
        }
        Assert.InRange(steps, 24, 31);
        Assert.Equal(Far, Now(id).Offset);
        Assert.InRange(told.Ways.Count, 8, 10);
        Assert.All(told.Ways.Zip(told.Ways.Skip(1)), p => Assert.True(p.Second.To.Position.Z >= p.First.To.Position.Z));
    }

    [Fact]
    public void ScreensHearOnceAStepAtMostAndTheNewestWins()
    {
        using var told = new Told();
        var id = Ride();
        RideSeats.Move(id, Far, Sec(1));
        RideSeats.Move(id, Back, Sec(1));
        RideSeats.Move(id, Front, Sec(2));
        Assert.Empty(told.Ways);
        Step();
        Assert.Equal([new RiderWay(new(Rider), new(Body), Front, 2)], told.Ways);
    }

    [Fact]
    public void AMoveWithoutADurationTellsNobodyUnlessAWayMayStillBeDrawn()
    {
        using var told = new Told();
        var id = Ride();
        RideSeats.Move(id, Front);
        Walk(3);
        RideSeats.Move(id, Saddle, TimeSpan.Zero);
        Walk(3);
        Assert.Equal(Saddle, Now(id).Offset);
        Assert.Empty(told.Ways);

        RideSeats.Move(id, Far, Sec(1));
        Walk(10);
        RideSeats.Move(id, Front);
        Assert.Equal((Front, TimeSpan.Zero), (Now(id).MovingTo, Now(id).MoveLeft));
        Walk(3);
        Assert.Equal((Front, (AttachmentOffset?)null), (Now(id).Offset, Now(id).MovingTo));
        Assert.Equal([(Far, 1f), (Front, 0f)], told.Ways.Select(w => (w.To, w.Seconds)));
        Assert.Equal(RideMoveStatus.There, RideSeats.Move(id, Front).Status);  // asked again: the screens know it
        Walk(1);
        Assert.Equal(2, told.Ways.Count);

        Walk(70);  // two seconds later no screen draws a way any more
        RideSeats.Move(id, Saddle);
        Walk(3);
        Assert.Equal(2, told.Ways.Count);
    }

    [Fact]
    public void AWayAskedForWhileBoardingStartsOnceTheRideIsActive()
    {
        using var told = new Told();
        var boarding = RideSeats.Board(Seat(), new EntityId(Rider));
        _boarded.Add(boarding.Id);
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(boarding.Id, Far, Sec(1)).Status);
        Step(20);
        Assert.Equal((0, 0), (S.Updates, told.Ways.Count));
        S.Attachment = AttachmentStatus.Active;
        Step(2);
        Assert.Equal((1, 1), (S.Updates, told.Ways.Count));
        Assert.Equal(3 * StepSeconds, S.Pending!.Value.Position.Z, 0.001);
        Walk(33);
        Assert.Equal(Far, Now(boarding.Id).Offset);
    }

    [Fact]
    public void AnEndWaitsForTheWayAndLettingGoDoesNot()
    {
        var id = Ride();
        RideSeats.Move(id, Far, Sec(0.5));
        Walk(5);
        var waiting = RideSeats.End(id);
        Assert.Equal((RideStatus.Active, RideReason.Voluntary), (waiting.Status, waiting.Reason));
        Assert.Equal(RideMoveStatus.Refused, RideSeats.Move(id, Back, Sec(1)).Status);
        Walk(9);
        Assert.Equal((RideStatus.Active, 0), (Now(id).Status, S.Ends));
        Walk(4);
        Assert.Equal((RideStatus.Ended, 1, Far), (Now(id).Status, S.Ends, S.Offset));
    }

    [Theory]
    [InlineData(RideExit.SafeFall, 1u)]
    [InlineData(RideExit.LetGo, 2u)]
    public void LettingGoOnTheWayWaitsOnlyForThePlaceThatIsOnItsWay(RideExit how, uint exit)
    {
        var id = Ride();
        RideSeats.Move(id, Far, Sec(5));
        Walk(5);
        Assert.NotNull(S.Pending);
        RideSeats.EndAs(id, how);
        Walk(1);
        Assert.Equal(RideStatus.Ended, Now(id).Status);
        Assert.Equal([exit], S.EndAs);
        Assert.InRange(S.Offset.Position.Z, 0.05f, 0.4f);
    }

    [Fact]
    public void ARefusedWayLeavesTheRiderWhereTheyAreAndTheScreensHearIt()
    {
        using var told = new Told();
        var id = Ride();
        RideSeats.Move(id, Far, Sec(1));
        Walk(10);
        S.UpdateRefusal = AttachmentReason.Vetoed;
        Walk(3);
        var stays = Now(id);
        Assert.Equal((RideStatus.Active, (AttachmentOffset?)null, TimeSpan.Zero), (stays.Status, stays.MovingTo, stays.MoveLeft));
        Assert.Equal([(Far, 1f), (stays.Offset, 0f)], told.Ways.Select(w => (w.To, w.Seconds)));
        S.UpdateRefusal = 0;
        Walk(5);
        Assert.Equal(stays.Offset, Now(id).Offset);
    }

    [Fact]
    public void WhatIsNoMoveIsRefusedAsBefore()
    {
        using var told = new Told();
        var id = Ride();
        Assert.Throws<ArgumentOutOfRangeException>(() => RideSeats.Move(id, Front, Sec(-0.1)));
        Assert.Equal(new RideMove(RideMoveStatus.There, RideReason.None, Saddle), RideSeats.Move(id, Saddle, Sec(1)));
        var crooked = new AttachmentOffset(new Vector3(float.NaN, 0, 0), Quaternion.Identity);
        Assert.Equal(RideReason.InvalidSeat, RideSeats.Move(id, crooked, Sec(1)).Reason);
        Assert.Equal(RideReason.Stale, RideSeats.Move(default, Front, Sec(1)).Reason);
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(id, Front, TimeSpan.MaxValue).Status);
        Assert.True(Now(id).MoveLeft > TimeSpan.FromDays(1000));
        Walk(2);
        Assert.Equal(RideMoveStatus.Moving, RideSeats.Move(id, Saddle).Status);  // a hair's breadth on their way
        Walk(3);
        Assert.Equal((Saddle, (AttachmentOffset?)null), (Now(id).Offset, Now(id).MovingTo));
        Assert.All(told.Ways, w => Assert.True(w.Sound));
    }

    // ---- the message, and the player's own game ----

    private static readonly List<(uint Rider, uint Body, AttachmentOffset To, float Seconds)> Drawn = [];
    private static int _glideAnswer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Glide(uint rider, uint body, RiderViews.Pose* to, float seconds)
    {
        Drawn.Add((rider, body, new(to->At, to->Turn), seconds));
        return _glideAnswer;
    }

    [Fact]
    public void TheMessageArrivesAsItWasSentAndNonsenseIsDropped()
    {
        var way = new RiderWay(new(Rider), new(Body), new(new Vector3(1, -2, 3.5f), Quaternion.CreateFromYawPitchRoll(1, 0.5f, -0.2f)), 0.15f);
        var w = new NetWriter();
        way.Encode(w);
        Assert.Equal(40, w.Length);
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(way, RiderWay.Decode(ref r));
        Assert.True(r.End);

        Drawn.Clear();
        _glideAnswer = 0;
        Assert.False(RiderViews.Draw(way));  // a Kiln without the native part: in the server's steps
        var table = Alloc<RiderViews.Table>();
        table->Header = new ServiceHeader { Size = (uint)sizeof(RiderViews.Table), Version = 1 };
        table->Glide = &Glide;
        table->Seat = &SeatOn;
        Backend.Tables[RiderViews.ServiceName] = (nint)table;
        Assert.True(RiderViews.Draw(way));
        Assert.Equal([(Rider, Body, way.To, 0.15f)], Drawn);

        foreach (var bad in (RiderWay[])[way with { Rider = default }, way with { Body = default }, way with { Seconds = -1 },
                     way with { Seconds = float.NaN }, way with { To = new(new Vector3(float.PositiveInfinity, 0, 0), Quaternion.Identity) },
                     way with { To = new(Vector3.Zero, default) }])
            Assert.False(RiderViews.Draw(bad));
        Assert.Single(Drawn);
        _glideAnswer = 3;  // Unavailable: the wrap isn't there
        Assert.False(RiderViews.Draw(way));
    }
}
