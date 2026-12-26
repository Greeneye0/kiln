// SPDX-License-Identifier: MIT
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public class AirCurrentTests(ITestOutputHelper output)
{
    private static readonly AirColumn Fire = new(new(0, 0, 0), 60, 5, 18, 10);
    private static readonly WorldPosition Center = new(0, 1, 0);

    // The tests with a harness run in fresh Kiln assemblies (CreativePauseTests.InIsolation says why).
    [Theory]
    [InlineData(nameof(NoColumnNoWrapAndNoPilotRead))]
    [InlineData(nameof(NamedPilotLeavesAndAReplacementGlidesNormally))]
    [InlineData(nameof(UnloadWithdrawsOnlyItsOwnColumnAndKeepsTheReplay))]
    [InlineData(nameof(WithdrawnBeforeStartAndWorldCloseBothClearFutureLift))]
    [InlineData(nameof(FireExampleExpiresAndInvalidNumbersFailAtTheCall))]
    [InlineData(nameof(DelayCountsFromTheCallAndTheClockIsReadable))]
    [InlineData(nameof(CalledOffBeforeItsStartACurrentNeverBlows))]
    [InlineData(nameof(CalledOffWhileItBlowsACurrentKeepsTheNotice))]
    [InlineData(nameof(APlayerIsToldOnlyWhatIsMeantForThem))]
    [InlineData(nameof(APlayerWhoArrivesInRunningAirGetsTheNotice))]
    [InlineData(nameof(AStepSaysHowLongItWas))]
    [InlineData(nameof(WithoutTheServersStageNobodyIsToldOfAir))]
    public void WithAHarness(string scenario) => CreativePauseTests.InIsolation(typeof(AirCurrentTests), scenario);

    public static void Run(string scenario) =>
        typeof(AirCurrentTests).GetMethod(scenario, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(new AirCurrentTests(null!), null);

    internal void NoColumnNoWrapAndNoPilotRead()
    {
        using var kit = new KilnHarness();
        kit.Boot();
        var player = kit.Players.Join("Ada").Entity;
        kit.Step();
        Assert.True(Capabilities.Is(AirCurrents.Capability));
        Assert.False(AirRuntime.Running);
        Assert.Empty(kit.Run(() => AirCurrents.All));
        Assert.Equal(0, kit.AirStep(player, 100, Center).Lift);
        Assert.False(AirRuntime.Running);
    }

    [Fact]
    public void RoundBoxEdgeRampCeilingAndNoPullBack()
    {
        var plan = new AirTimeline();
        plan.Put(new(1, 20, Fire with { SoftEdge = 2, RampIn = 1, RampOut = 1 }));
        Assert.Equal(0, plan.At(19, 1, Center).Lift);
        Assert.Equal(0, plan.At(20, 1, Center).Lift);
        Assert.Equal(9, plan.At(50, 1, Center).Speed);
        Assert.Equal(9, plan.At(590, 1, Center).Speed);
        Assert.Equal(0, plan.At(620, 1, Center).Lift);
        Assert.Equal(9, plan.At(90, 1, new(4, 1, 0)).Speed);
        Assert.Equal(0, plan.At(90, 1, new(4, 1, 4)).Speed);
        Assert.Equal(0, plan.At(90, 1, new(0, -1, 0)).Speed);
        Assert.Equal(0, plan.At(90, 1, new(0, 60, 0)).Lift);
        Assert.Equal(0.125, plan.At(90, 1, new(0, 59.875, 0)).Lift);
        Assert.Equal(0, plan.At(90, 1, new(0, 61, 0)).Lift);
        plan.Put(new(2, 20, Fire with { HalfDepth = 6, Speed = -24 }));
        Assert.Equal(-24, plan.At(90, 1, new(4, 1, 5)).Speed);
        Assert.Equal(-0.125, plan.At(90, 1, new(0, 0.125, 0)).Lift);
        Assert.Equal(2ul, plan.At(90, 1, Center).Id);
        Assert.Equal(0, plan.At(90, 1, new(5, 1, 0)).Lift);
        Assert.Equal(0, plan.At(90, 1, new(0, 1, 7)).Lift);
    }

    [Fact]
    public void SameStepIncludesOldVersionEvenAfterEndAndClockWrap()
    {
        var plan = new AirTimeline();
        plan.Put(new(1, 100, Fire));
        var first = plan.At(110, 1, Center);
        Assert.Equal(18, first.Speed);
        plan.Put(new(1, 120, Fire with { Speed = -6 }));
        plan.Put(new(1, 140, null));
        Assert.Equal(-6, plan.At(120, 1, Center).Speed);
        Assert.Equal(0, plan.At(140, 1, Center).Lift);
        Assert.Equal(first, plan.At(110, 1, Center));
        Assert.Equal(0, plan.At(99, 1, Center).Lift);
        Assert.Equal(4294967301L, AirTimeline.Near(5, uint.MaxValue));
        Assert.Equal(4294967295L, AirTimeline.Near(uint.MaxValue, 4294967301L));
        plan.Trim(141);
        Assert.True(plan.Empty);
    }

    [Fact]
    public void PilotRequiresConfirmationAndMatchingSession()
    {
        var pilot = new AirPilot(1);
        pilot.Plan.Put(new(1, 30, Fire));
        Assert.Equal(0, pilot.Move(false, 100, 1, Center, true).Lift);
        Assert.False(pilot.Confirm(2));
        Assert.True(pilot.Confirm(1));
        Assert.True(pilot.Move(false, 100, 1, Center, true).Lift > 0);
        Assert.Equal(0, pilot.Move(false, 101, 1, Center, false).Lift);
        var server = pilot.Move(false, 102, 1, Center, true);
        pilot.Move(true, 102, 1, Center, true);
        Assert.Equal(0, pilot.Mismatches);
        pilot.Move(false, 103, 1, Center, true);
        pilot.Move(true, 103, 1, new(20, 1, 0), true);
        pilot.Move(true, 103, 1, Center, true);
        Assert.Equal(1, pilot.Mismatches);
        Assert.Equal(server, pilot.Move(true, 102, 1, Center, true));
    }

    [Fact]
    public void AdvanceNoticeOver150msEachWayWithLoss()
    {
        var server = new AirPilot(42);
        var client = new AirPilot(42);
        var wire = new Queue<(int Tick, byte[] Body)>();
        var replies = new Queue<(int Tick, AirReport Report)>();
        var y = 1d;
        var predicted = y;
        var max = 0d;
        var high = 0d;
        var compared = 0;
        // At 60 Hz every hop takes 9 clocks. Drop the first send of every edit and
        // every fifth reply, retransmitting in order after another 6 clocks.
        for (var tick = 0; tick < 400; tick++)
        {
            if (tick is 0 or 80 or 180)
            {
                var change = new AirChange(1, tick + AirRuntime.Lead, tick == 180 ? null :
                    Fire with { Speed = tick == 0 ? 18 : 12, RampIn = 0.5, SoftEdge = 2 });
                server.Plan.Put(change);
                var w = new NetWriter();
                AirWire.Write(new AirMessage(42, change), w);
                wire.Enqueue((tick + 15, w.ToArray()));
            }
            while (wire.TryPeek(out var next) && next.Tick <= tick)
            {
                var r = new NetReader(wire.Dequeue().Body);
                var m = AirWire.Read(ref r);
                client.Plan.Put(m.Change);
                client.Confirm(m.Session);
                replies.Enqueue((tick + 15, new(m.Session, true, [])));
            }
            while (replies.TryPeek(out var back) && back.Tick <= tick)
            {
                var report = replies.Dequeue().Report;
                Assert.True(server.Confirm(report.Session));
                foreach (var sample in report.Samples) { server.Compare(true, sample); compared++; }
            }
            var x = tick < 100 ? (100 - tick) / 15d : 0;
            var wing = tick is < 150 or > 158;
            var a = server.Move(false, tick, 1, new(x, y, 0), wing);
            var b = client.Move(true, tick, 1, new(x, predicted, 0), wing, report: true);
            y += a.Lift; predicted += b.Lift;
            max = Math.Max(max, Math.Abs(y - predicted));
            high = Math.Max(high, y);
            if (tick % 6 == 0 && client.TakeSamples() is { Length: > 0 } samples)
            {
                var w = new NetWriter();
                AirWire.WriteReport(new(42, true, samples), w);
                var r = new NetReader(w.ToArray());
                replies.Enqueue((tick + (tick % 30 == 0 ? 15 : 9), AirWire.ReadReport(ref r)));
            }
        }
        output.WriteLine($"150 ms each way, loss + retry: largest distance {max:R} m, high {high:R} m, compared {compared}");
        Assert.True(high > 20 && compared > 120);
        Assert.Equal(0, max);
        Assert.Equal(0, server.Mismatches);
    }

    // A game that plays 150 ms away from its server. Its clock runs ahead by the way there and a few clocks of
    // buffer, so its input is never late. Every step it gets the server's position from one hop ago. Where that
    // differs from what it had predicted, it goes back and plays its own steps again.
    private const int Hop = 9, Ahead = Hop + 3;

    private readonly record struct Flight(double WorstLift, int Shown, double High, double[] Truth, long Disagreements);

    private static Flight Fly(int ticks, double sink, Func<int, WorldPosition> path, params (int Sent, AirChange Change)[] edits)
    {
        var server = new AirPilot(7);
        var client = new AirPilot(7);
        server.Confirm(7);
        client.Confirm(7);
        var truth = new double[ticks + Ahead + 1];
        var mine = new double[ticks + Ahead + 1];
        var shown = new double[ticks + Ahead + 1];
        truth[0] = mine[0] = path(0).Y;
        double Step(AirPilot who, bool prediction, int clock, double y)
        {
            var at = path(clock);
            return y - sink / 60 + who.Move(prediction, clock, 1, new(at.X, y, at.Z), true, report: prediction).Lift;
        }
        var ours = 0;
        for (var tick = 1; tick < ticks; tick++)
        {
            foreach (var (sent, change) in edits)
            {
                if (sent == tick) server.Plan.Put(change);
                if (sent + Hop != tick) continue;
                var w = new NetWriter();
                AirWire.Write(new(7, change), w);
                var r = new NetReader(w.ToArray());
                client.Plan.Put(AirWire.Read(ref r).Change);
            }
            truth[tick] = Step(server, false, tick, truth[tick - 1]);
            if (tick > Hop && mine[tick - Hop] != truth[tick - Hop])
            {
                mine[tick - Hop] = truth[tick - Hop];
                for (var c = tick - Hop + 1; c <= ours; c++) mine[c] = Step(client, true, c, mine[c - 1]);
            }
            while (ours < tick + Ahead) mine[++ours] = Step(client, true, ours, mine[ours - 1]);
            shown[tick + Ahead] = mine[tick + Ahead];
            foreach (var sample in client.TakeSamples()) server.Compare(true, sample);
        }
        double worst = 0, high = 0;
        var wrong = 0;
        for (var c = Ahead + 1; c < ticks; c++)
        {
            worst = Math.Max(worst, Math.Abs(shown[c] - truth[c]));
            high = Math.Max(high, truth[c]);
            if (Math.Abs(shown[c] - truth[c]) > 1e-6) wrong++;
        }
        return new(worst, wrong, high, truth, server.Mismatches);
    }

    [Theory]
    [InlineData(45, 0.0)]
    [InlineData(21, 0.0)]
    [InlineData(6, 0.0)]
    [InlineData(1, 0.0)]
    [InlineData(6, 0.5)]
    [InlineData(1, 0.5)]
    public void CalledOffLateAPlayerFarAwayIsPutBackAfterOneRoundTrip(int before, double ramp)
    {
        const int start = 200;
        var air = Fire with { RampIn = ramp };
        var flight = Fly(400, 3, _ => new(0, 30, 0),
            (start - AirRuntime.Lead - 30, new(1, start, air)), (start - before, new(1, start, null)));
        output.WriteLine($"called off {before} clocks before the start, ramp {ramp} s: at most {flight.WorstLift:F2} m too high, " +
            $"wrong for {flight.Shown} clocks, server's high {flight.High:F2} m");
        Assert.True(flight.High < 30); // the server never lifts
        // The news needs one hop, and the pilot is Ahead of the server when it arrives.
        var clocks = Math.Max(0, Hop + Ahead - before);
        Assert.True(flight.WorstLift <= clocks * 18 / 60d + 1e-9);
        Assert.Equal(clocks == 0, flight.WorstLift < 1e-9);
        Assert.True(flight.Shown <= Hop + Ahead);
    }

    [Theory]
    [InlineData(14, 0, 45, 18, 20, 10, 7, 2, 0.6, 3, 1.6)] // a wide fire with a soft side
    [InlineData(15, 0, 60, 24, 60, 10, 10, 10, 3, 3, 10)]  // the largest numbers of the guide's table, round
    [InlineData(15, 15, 60, -24, 60, 10, 10, 10, 3, 3, 10)] // and as a box that pushes down
    public void BothSidesAgreeAtTheLargestNumbers(double radius, double depth, double height, double speed, double duration,
        double edge, double top, double bottom, double rampIn, double rampOut, double delay)
    {
        var air = new AirColumn(new(0, 0, 0), height, radius, speed, duration)
        {
            HalfDepth = depth == 0 ? null : depth, SoftEdge = edge, SoftTop = top, SoftBottom = bottom,
            RampIn = rampIn, RampOut = rampOut, Delay = delay
        };
        AirRuntime.Warned = 0;
        air.Check();
        Assert.Equal(0, AirRuntime.Warned); // these are inside the tested range
        var start = 10 + Math.Max(AirRuntime.Lead, (int)Math.Ceiling(delay * 60));
        var length = start + (int)(duration * 60) + 120;
        // In from one side, around in the air, and out near the end.
        WorldPosition Path(int clock) => new(clock < start + 60 ? (start + 60 - clock) / 4d : 3 * Math.Sin(clock / 90d), 20 + start * 3 / 60d, 2);
        var flight = Fly(length, 3, Path, (10, new(1, start, air)));
        output.WriteLine($"{radius} m wide, {speed} m/s, {duration} s: high {flight.High:F2} m, apart {flight.WorstLift:R} m");
        Assert.Equal(0, flight.WorstLift);
        Assert.Equal(0, flight.Disagreements);
        // Up, it hangs in the soft top where the air is as strong as its own sink.
        if (speed > 0) Assert.InRange(flight.Truth[start + (int)((duration - rampOut) * 60) - 1] - (height - top * 3 / speed), -0.01, 0.01);
    }

    [Fact]
    public void AGliderSettlesInTheSoftTopAndTheAirGrowsFromTheSoftFoot()
    {
        var plan = new AirTimeline();
        var air = new AirColumn(new(0, 0, 0), 45, 14, 18, 60) { SoftTop = 7, SoftBottom = 2 };
        plan.Put(new(1, 0, air));
        Assert.Equal(18, plan.At(10, 1, new(0, 38, 0)).Speed);
        Assert.Equal(9, plan.At(10, 1, new(0, 41.5, 0)).Speed);
        Assert.Equal(0, plan.At(10, 1, new(0, 45, 0)).Lift);
        Assert.Equal(0, plan.At(10, 1, new(0, 0, 0)).Lift);
        Assert.Equal(9, plan.At(10, 1, new(0, 1, 0)).Speed);
        Assert.Equal(18, plan.At(10, 1, new(0, 2, 0)).Speed);
        // Down as well, together with the soft side and a ramp.
        var down = new AirTimeline();
        down.Put(new(2, 0, air with { Speed = -24, SoftEdge = 4, RampIn = 1 }));
        Assert.Equal(-6, down.At(30, 1, new(12, 3, 0)).Speed);
        Assert.Equal(-3, down.At(30, 1, new(12, 1, 0)).Speed);
        var soft = new AirTimeline();
        soft.Put(new(1, 0, air));
        var y = 20d;
        var last = 0d;
        for (var clock = 0; clock < 1800; clock++)
        {
            last = y;
            y += soft.At(clock, 1, new(0, y, 0)).Lift - 3 / 60d;
        }
        // Where 18 m/s of air is down to the glider's 3 m/s: 45 - 7 * 3 / 18.
        Assert.Equal(45 - 7 * 3 / 18d, y, 2);
        Assert.Equal(last, y, 6); // and there it rests, without the bouncing of a hard top
    }

    [Fact]
    public void ThePlansRowsSayWhatWasAnnounced()
    {
        var ada = new EntityId(5);
        var plan = new AirTimeline();
        plan.Put(new(1, 100, Fire, "fires"));
        plan.Put(new(2, 90, Fire with { Speed = 4 }, "winds", true));
        var rows = plan.Announced(50, ada);
        Assert.Equal([2ul, 1ul], rows.Select(r => r.Id));
        Assert.Equal((90L, 690L, false, "winds"), (rows[0].StartClock, rows[0].EndClock, rows[0].Withdrawn, rows[0].Owner));
        Assert.Equal([ada], rows[0].Players!);
        Assert.Null(rows[1].Players);
        // An update shows both versions, the first one ending where the next starts.
        plan.Put(new(1, 160, Fire with { Speed = 9 }, "fires"));
        Assert.Equal([(100L, 160L, 18d), (160L, 760L, 9d)],
            plan.Announced(120, ada).Where(r => r.Id == 1).Select(r => (r.StartClock, r.EndClock, r.Column.Speed)));
        // Called off: the one that hasn't started is gone, the one that blows says when it stops.
        plan.Put(new(1, 150, null));
        var left = Assert.Single(plan.Announced(120, ada), r => r.Id == 1);
        Assert.Equal((100L, 150L, true), (left.StartClock, left.EndClock, left.Withdrawn));
        Assert.DoesNotContain(plan.Announced(150, ada), r => r.Id == 1);
    }

    [Fact]
    public void TheWireKeepsEveryFieldOfAnOrder()
    {
        var air = Fire with { HalfDepth = 7, SoftEdge = 1, SoftTop = 2, SoftBottom = 3, RampIn = 0.25, RampOut = 0.5, Delay = 4 };
        foreach (var sent in new AirMessage[]
            { new(9, new(3, 200, air, "fires", true), 155), new(9, new(3, 200, Fire, "fires"), 0), new(9, new(3, 230, null), 155) })
        {
            var w = new NetWriter();
            AirWire.Write(sent, w);
            var r = new NetReader(w.ToArray());
            Assert.Equal(sent, AirWire.Read(ref r));
        }
        foreach (var bad in new[] { air with { SoftTop = double.NaN }, air with { SoftBottom = -1 } })
            Assert.Throws<ArgumentException>(bad.Check);
    }

    [Fact]
    public void StepsOutsideTheAirTravelTogether()
    {
        var pilot = new AirPilot(1);
        pilot.Confirm(1);
        pilot.Plan.Put(new(1, 100, Fire));
        for (var clock = 0; clock < 7; clock++) pilot.Move(true, clock, 1, Center, true, report: true);
        Assert.False(pilot.Urgent); // outside: they wait for company
        pilot.Move(true, 7, 1, Center, true, report: true);
        Assert.True(pilot.Urgent);
        Assert.Equal(8, pilot.TakeSamples().Length);
        pilot.Move(true, 100, 1, Center, true, report: true);
        Assert.True(pilot.Urgent); // in the air: the server compares it right when it takes the step
    }

    [Fact]
    public void GroupedStepAndIndividualPredictionsCompareTheSameClocks()
    {
        var pilot = new AirPilot(23);
        pilot.Confirm(23);
        pilot.Plan.Put(new(1, 50, Fire));
        pilot.Plan.Put(new(1, 51, null));
        var a = pilot.Move(false, 51, 3, Center, true);
        Assert.Equal(0.3, a.Lift, 8);
        foreach (var i in new[] { 49, 50, 51 }) pilot.Move(true, i, 1, Center, true);
        Assert.Equal(a.Lift, pilot.Matching()?.Lift);
        Assert.Equal(0, pilot.Mismatches);
        pilot.Move(false, 54, 3, Center, true);
        pilot.Compare(true, new(53, 1, 0, 0, 42));
        Assert.Equal(1, pilot.Mismatches);
    }

    [Fact]
    public void OnlyAnAdvertisedClientWithTheRulesChannelCanReceiveASchedule()
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var p = (NetPeer)Activator.CreateInstance(typeof(NetPeer), flags, null, [77u], null)!;
        void State(NetPeerState state) => typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(p, state);
        State(NetPeerState.Connecting);
        Assert.Equal(AirSupport.Pending, RulesNet.AirSupportOf(p));
        State(NetPeerState.Vanilla);
        Assert.Equal(AirSupport.Unavailable, RulesNet.AirSupportOf(p));
        State(NetPeerState.Ready);
        Assert.Equal(AirSupport.Unavailable, RulesNet.AirSupportOf(p));
        typeof(NetPeer).GetField("Channels", flags)!.SetValue(p, new Dictionary<string, ushort> { ["kiln:rules"] = 1 });
        Assert.Equal(AirSupport.Pending, RulesNet.AirSupportOf(p));
        RulesNet.ClientHooksOf(p, 0, RulesNet.FeatureFlightSpeeds);
        Assert.Equal(AirSupport.Unavailable, RulesNet.AirSupportOf(p));
        RulesNet.ClientHooksOf(p, 0, RulesNet.FeatureAirCurrents);
        Assert.Equal(AirSupport.Ready, RulesNet.AirSupportOf(p));
        State(NetPeerState.Vanilla);
        RulesNet.ClientHooksOf(p, 0);
        Assert.Equal(AirSupport.Unavailable, RulesNet.AirSupportOf(p));
    }

    internal void NamedPilotLeavesAndAReplacementGlidesNormally()
    {
        using var kit = new KilnHarness();
        var a = kit.Players.Join("Ada");
        var b = kit.Players.Join("Ben");
        kit.Boot();
        using var h = kit.Run(() => AirCurrents.Create(Fire, [a.Entity]));
        var t = (uint)h.Info.StartClock;
        Assert.Equal(0, kit.AirStep(a.Entity, t - 1, Center, confirmed: false).Lift);
        var pending = kit.AirStep(a.Entity, t, Center, confirmed: false);
        Assert.Equal(AirSupport.Pending, pending.Support);
        Assert.Equal(0, pending.Lift);
        Assert.Equal(h.Info.Id, kit.AirStep(a.Entity, t, Center).CurrentId);
        Assert.Equal(0, kit.AirStep(b.Entity, t, Center).Lift);
        Assert.Equal(0, kit.AirStep(a.Entity, t + 1, Center, gliding: false).Lift);
        Assert.Equal(0, kit.AirStep(a.Entity, t + 2, Center, seated: true).Lift);
        Assert.Equal(0, kit.AirStep(a.Entity, t + 3, Center, dead: true).Lift);
        Assert.Equal(0, kit.AirStep(a.Entity, t + 4, new(9, 3, 0)).Lift);
        Assert.True(kit.AirStep(a.Entity, t + 5, Center).Lift > 0);
        kit.AirStep(a.Entity, t + 5, Center, gliding: false, prediction: true);
        Assert.Equal(0, kit.Run(() => AirCurrents.For(a.Entity)).Disagreements); // a closed wing compares nothing
        kit.AirStep(a.Entity, t + 5, new(9, 3, 0), prediction: true);
        Assert.Equal(1, kit.Run(() => AirCurrents.For(a.Entity)).Disagreements);
        a.Leave();
        kit.Step();
        var next = kit.Players.Join("Cal");
        kit.Step();
        Assert.Equal(a.Entity, next.Entity);
        Assert.Equal(0, kit.AirStep(next.Entity, t + 6, Center).Lift);
        Assert.Equal(0, kit.Run(() => AirCurrents.For(next.Entity)).Disagreements);
    }

    internal void UnloadWithdrawsOnlyItsOwnColumnAndKeepsTheReplay()
    {
        using var kit = new KilnHarness();
        var mod = kit.Load<AirProbeMod>(new ModManifest("air-probe"));
        var id = kit.Players.Join("Ada").Entity;
        kit.Boot();
        using var baseAir = kit.Run(() => AirCurrents.Create(Fire with { Speed = 2 }));
        var h = kit.As(mod, () => AirCurrents.Create(Fire));
        var start = (uint)h.Info.StartClock;
        Assert.Single(kit.As(mod, () => AirCurrents.Own));
        Assert.Equal(2, kit.Run(() => AirCurrents.All).Count);
        var first = kit.AirStep(id, start, Center);
        Assert.Equal(18, first.Speed);
        kit.Step(50);
        Assert.True(kit.As(mod, () => h.Update(Fire with { Speed = 10 })));
        var edit = (uint)h.Info.StartClock;
        Assert.Equal(10, kit.AirStep(id, edit, Center).Speed);
        kit.Step(50);
        kit.Unload(mod, checkCollected: false);
        Assert.False(h.Active);
        Assert.False(kit.Run(() => h.Update(Fire)));
        Assert.Single(kit.Run(() => AirCurrents.All));
        var stop = (uint)h.Info.EndClock;
        Assert.Equal(10, kit.AirStep(id, stop - 1, Center).Speed);
        Assert.Equal(2, kit.AirStep(id, stop, Center).Speed);
        Assert.Equal(first.Lift, kit.AirStep(id, start, Center, prediction: true).Lift);
        Assert.Equal(10, kit.AirStep(id, edit, Center, prediction: true).Speed);
        baseAir.Dispose();
        kit.Step(150);
        Assert.False(AirRuntime.Running);
    }

    internal void WithdrawnBeforeStartAndWorldCloseBothClearFutureLift()
    {
        using var kit = new KilnHarness();
        var p = kit.Players.Join("Ada").Entity;
        kit.Boot();
        var delayed = kit.Run(() => AirCurrents.Create(Fire with { Delay = 1 }));
        var start = (uint)delayed.Info.StartClock;
        Assert.Equal(AirSupport.Pending, kit.Run(() => AirCurrents.For(p)).Support);
        Assert.Equal(0, kit.AirStep(p, start - 1, Center).Lift);
        delayed.Dispose();
        Assert.Equal(0, kit.AirStep(p, start, Center).Lift);
        var replacement = kit.Run(() => AirCurrents.Create(Fire));
        Assert.Equal(18, kit.AirStep(p, start, Center).Speed);
        kit.Run(AirRuntime.Close);
        Assert.False(replacement.Active);
        Assert.False(AirRuntime.Running);
        Assert.Equal(0, kit.AirStep(p, start, Center, prediction: true).Lift);
    }

    // Three clocks a step, so a test can count in clocks.
    private static KilnHarness Kit() => new(new KilnHarnessOptions { WallDeltaMs = 50 });
    private static void Clocks(KilnHarness kit, int clocks) => kit.Step(clocks / 3);

    internal void DelayCountsFromTheCallAndTheClockIsReadable()
    {
        using var kit = Kit();
        kit.Boot();
        kit.Players.Join("Ada");
        kit.Step();
        kit.Run(() =>
        {
            Assert.Equal(0.75, AirCurrents.Notice);
            var now = AirCurrents.Clock;
            Assert.True(now > 0);
            using var soon = AirCurrents.Create(Fire);
            using var sooner = AirCurrents.Create(Fire with { Delay = 0.5 });
            using var later = AirCurrents.Create(Fire with { Delay = 1.6 });
            Assert.Equal(now + 45, soon.Info.StartClock);
            Assert.Equal(now + 45, sooner.Info.StartClock);
            Assert.Equal(now + 96, later.Info.StartClock);
            Assert.True(later.Update(Fire with { Delay = 2 }));
            Assert.Equal(now + 120, later.Info.StartClock);
        });
        var before = kit.Run(() => AirCurrents.Clock);
        Clocks(kit, 21);
        Assert.Equal(before + 21, kit.Run(() => AirCurrents.Clock));
    }

    internal void CalledOffBeforeItsStartACurrentNeverBlows()
    {
        using var kit = Kit();
        kit.Boot();
        var p = kit.Players.Join("Ada").Entity;
        kit.Step();
        var h = kit.Run(() => AirCurrents.Create(Fire with { Delay = 2 }));
        var start = h.Info.StartClock;
        Clocks(kit, 117); // one step before it starts, long after everybody was told
        Assert.Equal(start - 3, kit.Run(() => AirCurrents.Clock));
        Assert.Single(kit.Run(() => AirCurrents.AnnouncedTo(p)));
        kit.Run(h.Dispose);
        Assert.True(h.Info.Withdrawn);
        Assert.True(h.Info.EndClock <= h.Info.StartClock);
        kit.Step();
        Assert.Empty(kit.Run(() => AirCurrents.AnnouncedTo(p)));
        for (var clock = start; clock < start + 60; clock += 7)
            Assert.Equal(0, kit.AirStep(p, (uint)clock, Center).Lift);

        // An update that is called off before its turn: what blows gets its notice, the new version never comes.
        var u = kit.Run(() => AirCurrents.Create(Fire));
        Clocks(kit, 60);
        Assert.True(kit.Run(() => u.Update(Fire with { Speed = 7, Delay = 0.8 })));
        var next = u.Info.StartClock;
        Clocks(kit, 9);
        kit.Run(u.Dispose);
        kit.Step();
        Assert.Equal(18, kit.AirStep(p, (uint)next - 1, Center).Speed);
        Assert.Equal(0, kit.AirStep(p, (uint)next, Center).Lift);
        Assert.Equal(next, u.Info.EndClock);
    }

    internal void CalledOffWhileItBlowsACurrentKeepsTheNotice()
    {
        using var kit = Kit();
        kit.Boot();
        var p = kit.Players.Join("Ada").Entity;
        kit.Step();
        var h = kit.Run(() => AirCurrents.Create(Fire));
        Clocks(kit, 99);
        kit.Run(h.Dispose);
        var now = kit.Run(() => AirCurrents.Clock);
        Assert.Equal(now + 45, h.Info.EndClock);
        Assert.Empty(kit.Run(() => AirCurrents.All));
        kit.Step();
        var row = Assert.Single(kit.Run(() => AirCurrents.AnnouncedTo(p)));
        Assert.Equal((h.Info.Id, h.Info.StartClock, now + 45, true), (row.Id, row.StartClock, row.EndClock, row.Withdrawn));
        Assert.Equal(18, kit.AirStep(p, (uint)(now + 44), Center).Speed);
        Assert.Equal(0, kit.AirStep(p, (uint)(now + 45), Center).Lift);
        Clocks(kit, 45);
        Assert.Empty(kit.Run(() => AirCurrents.AnnouncedTo(p)));
        // Its own end comes first: nothing is stretched.
        var brief = kit.Run(() => AirCurrents.Create(Fire with { Duration = 1 }));
        var end = brief.Info.EndClock;
        Clocks(kit, 81);
        kit.Run(brief.Dispose);
        Assert.Equal(end, brief.Info.EndClock);
    }

    internal void APlayerIsToldOnlyWhatIsMeantForThem()
    {
        using var kit = Kit();
        var mod = kit.Load<AirProbeMod>(new ModManifest("air-probe"));
        kit.Boot();
        var a = kit.Players.Join("Ada").Entity;
        var b = kit.Players.Join("Ben").Entity;
        var c = kit.Players.Join("Cal").Entity;
        kit.Step();
        var air = Fire with { SoftTop = 7 };
        using var all = kit.As(mod, () => AirCurrents.Create(air));
        using var some = kit.Run(() => AirCurrents.Create(Fire with { Delay = 3 }, [a, b]));
        kit.Step();
        var ada = kit.Run(() => AirCurrents.AnnouncedTo(a));
        Assert.Equal([all.Info.Id, some.Info.Id], ada.Select(r => r.Id));
        Assert.Equal((air, "air-probe", all.Info.StartClock, all.Info.EndClock),
            (ada[0].Column, ada[0].Owner, ada[0].StartClock, ada[0].EndClock));
        Assert.Null(ada[0].Players);
        Assert.Equal([a], ada[1].Players!); // not Ben's name
        Assert.Equal([a, b], some.Info.Players!);
        Assert.Equal(all.Info.Id, Assert.Single(kit.Run(() => AirCurrents.AnnouncedTo(c))).Id);
        Assert.Empty(kit.Run(() => AirCurrents.AnnouncedTo(EntityId.None)));
        Assert.Single(Task.Run(() => AirCurrents.AnnouncedTo(c)).Result); // a drawing thread may ask
    }

    internal void APlayerWhoArrivesInRunningAirGetsTheNotice()
    {
        using var kit = Kit();
        kit.Boot();
        kit.Players.Join("Ada");
        kit.Step();
        using var later = kit.Run(() => AirCurrents.Create(Fire with { Delay = 5, Speed = 20 }));
        using var now = kit.Run(() => AirCurrents.Create(Fire));
        Clocks(kit, 99);
        var ben = kit.Players.Join("Ben").Entity;
        kit.Step();
        var clock = (uint)kit.Run(() => AirCurrents.Clock);
        Assert.Equal(0, kit.AirStep(ben, clock + 20, Center).Lift);
        Assert.Equal(18, kit.AirStep(ben, clock + 46, Center).Speed);
    }

    internal void AStepSaysHowLongItWas()
    {
        using var kit = Kit();
        kit.Boot();
        var p = kit.Players.Join("Ada").Entity;
        kit.Step();
        Assert.Equal((0, 0d), (kit.Run(() => AirCurrents.For(p)).Ticks, kit.Run(() => AirCurrents.For(p)).LiftRate));
        using var h = kit.Run(() => AirCurrents.Create(Fire with { Speed = 6, Duration = 1 }));
        var last = (uint)h.Info.EndClock - 1;
        // The last clock with air as a step of its own, and as the first of three. The same metres and the same
        // Speed, but at a sink of 3 m/s the first glider climbs and the second goes down.
        var one = kit.AirStep(p, last, Center);
        var three = kit.AirStep(p, last + 2, Center, ticks: 3);
        Assert.Equal((1, 3), (one.Ticks, three.Ticks));
        Assert.Equal(one.Lift, three.Lift);
        Assert.Equal(0.1, one.Lift, 6);
        Assert.Equal(one.Speed, three.Speed);
        Assert.Equal(6, one.LiftRate, 6);
        Assert.Equal(2, three.LiftRate, 6);
        Assert.Equal(three.Lift * 60 / three.Ticks, three.LiftRate);
        var shut = kit.AirStep(p, last + 5, Center, gliding: false, ticks: 3);
        Assert.Equal((0, 0L, 0d), (shut.Ticks, shut.Clock, shut.LiftRate));
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.AirStep(p, last, Center, ticks: 4));
    }

    // The server's own movement stage can fail while air is up. A game that goes on predicting would then fight it.
    internal void WithoutTheServersStageNobodyIsToldOfAir()
    {
        using var kit = Kit();
        kit.Boot();
        var p = kit.Players.Join("Ada").Entity;
        kit.Step();
        using var h = kit.Run(() => AirCurrents.Create(Fire));
        Clocks(kit, 60);
        Assert.Equal(18, kit.AirStep(p, (uint)h.Info.StartClock, Center).Speed);
        var failed = typeof(AirRuntime).GetField("_serverFailed", BindingFlags.NonPublic | BindingFlags.Static)!;
        failed.SetValue(null, true);
        try
        {
            kit.Step();
            Assert.Empty(kit.Run(() => AirCurrents.AnnouncedTo(p)));
            Assert.Equal(AirSupport.Unavailable, kit.Run(() => AirCurrents.For(p)).Support);
            using var more = kit.Run(() => AirCurrents.Create(Fire));
            kit.Step(3);
            Assert.Empty(kit.Run(() => AirCurrents.AnnouncedTo(p)));
        }
        finally { failed.SetValue(null, false); }
    }

    [Fact]
    public void WireRejectsInvalidColumnsAndOversizedDiagnostics()
    {
        static void Decode(byte[] body)
        {
            var reader = new NetReader(body);
            AirWire.Read(ref reader);
        }
        static void Report(byte[] body)
        {
            var reader = new NetReader(body);
            AirWire.ReadReport(ref reader);
        }
        var w = new NetWriter();
        AirWire.Write(new(1, new(1, 200, Fire with { Speed = double.NaN })), w);
        Assert.Throws<NetFormatException>(() => Decode(w.ToArray()));
        w.Clear();
        w.UInt64(1).Bool(true).Byte(AirWire.Batch + 1);
        Assert.Throws<NetFormatException>(() => Report(w.ToArray()));
    }

    private static AirCurrent? AboveFire(WorldPosition fire)
    {
        if (!Capabilities.Is(AirCurrents.Capability)) return null;
        var air = new AirColumn(fire, fire.Y + 60, 5, 18, 10)
        {
            SoftEdge = 2, RampIn = 0.5, RampOut = 1
        };
        return AirCurrents.Create(air);
    }

    internal void FireExampleExpiresAndInvalidNumbersFailAtTheCall()
    {
        using var kit = new KilnHarness();
        kit.Boot();
        var h = kit.Run(() => AboveFire(new(0, 0, 0)));
        Assert.NotNull(h);
        Assert.Equal(600, h.Info.EndClock - h.Info.StartClock);
        kit.Run(() =>
        {
            Assert.Throws<ArgumentException>(() => AirCurrents.Create(Fire with { Speed = double.NaN }));
            Assert.Throws<ArgumentException>(() => h.Update(Fire with { HalfDepth = double.PositiveInfinity }));
            Assert.Throws<ArgumentException>(() => h.Update(Fire with { Delay = double.NegativeInfinity }));
            using var strong = AirCurrents.Create(Fire with { Speed = 200 });
            Assert.True(strong.Active);
            Assert.True(kit.HasLog("larger, faster or longer than the ones Kiln was tested with"));
        });
        kit.Step(280);
        Assert.False(h.Active);
        Assert.Empty(kit.Run(() => AirCurrents.All));
    }
}

public sealed class AirProbeMod : Mod { }
