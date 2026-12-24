// SPDX-License-Identifier: MIT
// RideSeats.SetFlightLead (0.2.0-dev.33.28): when the rider's own game hears of a lead, when it is held back, and the message itself.
// What that game does with it: native/services/world/tests/flight_lead_test.sh.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.ContractTests;

public sealed unsafe partial class RidePlayerFlightTests
{
    private static readonly FlightLead Leaning = new() { MostBank = 50, Pivot = new(0, 1.5f, 0) };

    /// <summary>What the rider's game hears of leads while the test runs.</summary>
    private sealed class Leads : IDisposable
    {
        internal readonly List<RiderLead> All = [];
        internal Leads() => RiderViews.LeadListening = All.Add;
        internal RiderLeadWord[] Words => [.. All.Select(l => l.Word)];
        public void Dispose() => RiderViews.LeadListening = null;
    }

    [Fact]
    public void ALeadCountsInTheAirAndIsToldAgain()
    {
        using var told = new Leads();
        var id = Ride();
        Walk(5);
        Assert.Equal(FlightLead.Off, RideSeats.FlightLeadOf(id));
        Assert.Empty(told.All);  // nobody set one

        Assert.Equal(RideReason.None, RideSeats.SetFlightLead(id, Leaning).Reason);
        Assert.Equal(Leaning, RideSeats.FlightLeadOf(id));
        Walk(3);
        Assert.Equal([RiderLeadWord.Held], told.Words);  // on the ground
        Fly(id);
        Walk(2);
        Assert.Equal([RiderLeadWord.Held, RiderLeadWord.Leads], told.Words);
        Assert.Equal(new RiderLead(new(Rider), new(Body), RiderLeadWord.Leads, Leaning), told.All[^1]);
        told.All.Clear();
        Walk(60 * 3);
        Assert.InRange(told.All.Count, 2, 3);  // every two seconds: a game that hears nothing for five forgets it
        Assert.All(told.Words, w => Assert.Equal(RiderLeadWord.Leads, w));
    }

    [Fact]
    public void ItIsSwitchedAndChangedInFlight()
    {
        using var told = new Leads();
        var id = Ride();
        Fly(id);
        RideSeats.SetFlightLead(id, Leaning);
        Walk(2);
        RideSeats.SetFlightLead(id, FlightLead.Off);
        Assert.Equal(FlightLead.Off, RideSeats.FlightLeadOf(id));
        Walk(100);
        Assert.Equal([RiderLeadWord.Leads, RiderLeadWord.Over], told.Words);  // said once
        RideSeats.SetFlightLead(id, Leaning with { Bank = 5 });
        RideSeats.SetFlightLead(id, Leaning with { Bank = 6 });
        Walk(1);
        Assert.Equal((3, 6f), (told.All.Count, told.All[^1].Lead.Bank));  // the newest, once a step
        RideSeats.SetFlightLead(id, Leaning with { Bank = 6 });
        Walk(1);
        Assert.Equal(3, told.All.Count);
    }

    [Fact]
    public void AHitALandingAndTheEndHoldItBack()
    {
        using var told = new Leads();
        var id = Ride();
        Fly(id);
        RideSeats.SetFlightLead(id, Leaning);
        Walk(2);
        S.Contact = new() { Step = S.Step + 1, Kind = 2, Normal = new(0, 0, -1), Before = new(0, 0, 30) };
        Walk(2);
        Assert.Equal([RiderLeadWord.Leads, RiderLeadWord.Held], told.Words);
        for (var i = 0; i < 20; i++)
        {
            S.Contact.Step = S.Step + 1;  // held against the wall
            Walk(1);
        }
        Assert.Equal(2, told.All.Count);
        Walk(12);
        Assert.Equal(RiderLeadWord.Leads, told.All[^1].Word);

        foreach (var phase in (FlightPhase[])[FlightPhase.Landing, FlightPhase.TakingOff, FlightPhase.Falling])
        {
            S.Phase = phase;
            Walk(1);
            Assert.Equal(RiderLeadWord.Held, told.All[^1].Word);
            S.Phase = FlightPhase.Airborne;
            Walk(1);
            Assert.Equal(RiderLeadWord.Leads, told.All[^1].Word);
        }
        S.BodyWaits = true;
        Walk(1);
        Assert.Equal(RiderLeadWord.Held, told.All[^1].Word);
        S.BodyWaits = false;
        Walk(1);

        told.All.Clear();
        RideSeats.EndAs(id, RideExit.SafeFall);
        Walk(3);
        Assert.Equal(RideStatus.Ended, Now(id).Status);
        Assert.Equal(RiderLeadWord.Over, told.All[^1].Word);
        Assert.Single(told.Words, RiderLeadWord.Over);
        Assert.Null(RideSeats.FlightLeadOf(id));
        Assert.Equal(RideStatus.Ended, RideSeats.SetFlightLead(id, Leaning).Status);
        told.All.Clear();
        Walk(70);
        Assert.Empty(told.All);
    }

    [Fact]
    public void ALeadThatCannotBeIsRefused()
    {
        var id = Ride();
        foreach (var bad in (FlightLead[])[new() { Bank = -1 }, new() { Bank = float.NaN }, new() { Turn = float.PositiveInfinity },
                     new() { ViewForFullBank = 0 }, new() { ViewForFullBank = -1 }, new() { Answer = Sec(-1) }, new() { Ease = Sec(-1) },
                     new() { Pivot = new(0, float.NaN, 0) }, new() { Pivot = new(2_147_483_648f, 0, 0) }])
            Assert.Throws<ArgumentOutOfRangeException>(() => RideSeats.SetFlightLead(id, bad));
        Assert.Equal(FlightLead.Off, RideSeats.FlightLeadOf(id));
        // Values beyond the tested ranges succeed and warn instead of throwing (U06).
        foreach (var wide in (FlightLead[])[new() { Nose = 91 }, new() { MostBank = 181 }, new() { ViewForFullBank = 0.05f },
                     new() { ViewForFullBank = 200 }, new() { Answer = Sec(6) }, new() { Ease = Sec(0.05) }, new() { Ease = Sec(12) },
                     new() { Pivot = new(0, 200, 0) }])
        {
            Assert.Equal(RideStatus.Active, RideSeats.SetFlightLead(id, wide).Status);
            Assert.Equal(wide, RideSeats.FlightLeadOf(id));
        }
        RideSeats.SetFlightLead(id, FlightLead.Off);
        // The defaults, and that the turn is the mod's own decision
        var plain = new FlightLead();
        Assert.Equal((15f, 8f, 0f, false), (plain.Bank, plain.Nose, plain.Turn, plain.IsOff));
        Assert.True(plain.Sound && FlightLead.Off.IsOff);
    }

    private static readonly List<(uint Rider, uint Body, uint Word, RiderViews.LeadHint Hint, float RoundTrip)> Heard = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HearLead(uint rider, uint body, uint word, RiderViews.LeadHint* hint, float roundTrip)
    {
        Heard.Add((rider, body, word, *hint, roundTrip));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SayLead(RiderViews.LeadReading* reading)
    {
        if (reading->Size != sizeof(RiderViews.LeadReading)) return 1;
        *reading = new() { Size = reading->Size, State = 1, Rider = Rider, Body = Body, Bank = 9, Nose = -3, Turn = 0, Delay = 0.25f };
        return 0;
    }

    [Fact]
    public void TheLeadsMessageArrivesAsItWasSentAndNonsenseIsDropped()
    {
        var lead = new RiderLead(new(Rider), new(Body), RiderLeadWord.Leads, Leaning with { Answer = Sec(0.5), Ease = Sec(0.25) });
        var w = new NetWriter();
        lead.Encode(w);
        Assert.Equal(57, w.Length);
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(lead, RiderLead.Decode(ref r));
        Assert.True(r.End);

        // Twelve floats of anything at all from another machine
        foreach (var v in (float[])[float.NaN, float.PositiveInfinity, float.MaxValue, float.MinValue, -1])
        {
            var bytes = new NetWriter();
            bytes.Entity(new(Rider)).Entity(new(Body)).Byte(2);
            for (var i = 0; i < 12; i++) bytes.Single(v);
            var bad = new NetReader(bytes.WrittenSpan);
            Assert.False(RiderLead.Decode(ref bad).Sound);
        }

        Heard.Clear();
        Assert.False(RiderViews.Draw(lead, null));
        Assert.Equal(new FlightLeadReading { State = FlightLeadState.Unavailable }, FlightLead.Drawn);
        Assert.Equal((48, 32), (sizeof(RiderViews.LeadHint), sizeof(RiderViews.LeadReading)));
        var table = Alloc<RiderViews.LeadTable>();
        table->Header = new ServiceHeader { Size = (uint)sizeof(RiderViews.LeadTable), Version = 1 };
        table->Tell = &HearLead;
        table->Read = &SayLead;
        Backend.Tables[RiderViews.LeadServiceName] = (nint)table;
        Assert.True(RiderViews.Draw(lead, Sec(0.08)));
        Assert.True(RiderViews.Draw(new(new(Rider), new(Body), RiderLeadWord.Over, FlightLead.Off), null));
        var hint = Heard[0].Hint;
        Assert.Equal((Rider, Body, 2u, 0.08f), (Heard[0].Rider, Heard[0].Body, Heard[0].Word, Heard[0].RoundTrip));
        Assert.Equal((15f, 8f, 0f, 50f, 30f, 40f), (hint.Bank, hint.Nose, hint.Turn, hint.MostBank, hint.MostClimb, hint.MostDive));
        Assert.Equal((35f, 0.5f, new Vector3(0, 1.5f, 0), 0.25f), (hint.ViewForFullBank, hint.Answer, hint.Pivot, hint.Ease));
        Assert.Equal((0u, -1f), (Heard[1].Word, Heard[1].RoundTrip));
        foreach (var bad in (RiderLead[])[lead with { Rider = default }, lead with { Body = default }, lead with { Word = (RiderLeadWord)3 },
                     lead with { Lead = new() { Bank = -1 } }, lead with { Lead = new() { ViewForFullBank = 0 } }])
            Assert.False(RiderViews.Draw(bad, null));
        Assert.Equal(2, Heard.Count);
        Assert.True(RiderViews.Draw(lead with { Lead = new() { Bank = 200, Answer = Sec(12) } }, null));
        Assert.Equal(3, Heard.Count);
        Assert.Equal((200f, 12f), (Heard[2].Hint.Bank, Heard[2].Hint.Answer));
        Assert.Equal(new FlightLeadReading { State = FlightLeadState.Leading, Mount = new(Body), Bank = 9, Nose = -3, Delay = Sec(0.25) }, FlightLead.Drawn);
    }
}
