// SPDX-License-Identifier: MIT
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public class AirCurrentTests(ITestOutputHelper output)
{
    private static readonly AirColumn Fire = new(new(0, 0, 0), 60, 5, 18, 10);
    private static readonly WorldPosition Center = new(0, 1, 0);

    // The tests with a harness run in fresh Kiln assemblies (HarnessIsolationTests says why).
    [Theory]
    [InlineData(nameof(NoColumnNoWrapAndNoPilotRead))]
    [InlineData(nameof(NamedPilotLeavesAndAReplacementGlidesNormally))]
    [InlineData(nameof(UnloadWithdrawsOnlyItsOwnColumnAndKeepsTheReplay))]
    [InlineData(nameof(WithdrawnBeforeStartAndWorldCloseBothClearFutureLift))]
    [InlineData(nameof(FireExampleExpiresAndInvalidNumbersFailAtTheCall))]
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
        RulesNet.ClientHooksOf(p, 0, RulesNet.FeatureAirJumps);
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
        kit.Step(5);
        Assert.True(kit.As(mod, () => h.Update(Fire with { Speed = 10 })));
        var edit = (uint)h.Info.StartClock;
        Assert.Equal(10, kit.AirStep(id, edit, Center).Speed);
        kit.Step(5);
        kit.Unload(mod, checkCollected: false);
        Assert.False(h.Active);
        Assert.False(kit.Run(() => h.Update(Fire)));
        Assert.Single(kit.Run(() => AirCurrents.All));
        Assert.Equal(2, kit.AirStep(id, edit + 60, Center).Speed);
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
