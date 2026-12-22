// SPDX-License-Identifier: MIT
// Kiln 1.0, late calls: code of a mod that already unloaded tracks no impact program and watches no pool pressure, and
// what a live mod tracks with no mod on the thread goes when it unloads.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class LateCallImpactTests : IDisposable
{
    private static readonly Guid Melee = new("0c3a7176-9336-47a3-ae98-d9433ac5ffbb");

    public LateCallImpactTests() => ImpactTracking.Reset();
    public void Dispose() => ImpactTracking.Reset();

    private static string State(KilnHarness kiln) => $"{kiln.Impacts.Tracks} {ImpactTracking.TrackerCount} {ImpactTracking.WatchCount}";

    private static void Calls()
    {
        Abilities.Impacts.Track(Melee).Dispose();
        Abilities.Impacts.Track(Melee);
        Abilities.Impacts.AutoRelease(Melee);
        Abilities.Impacts.WatchPressure(50);
    }

    [Fact]
    public void Late_tracks_and_watches_are_not_kept()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var old = LateMods.New("late-impact");
        // without the dead-instance-on-a-worker shape: that one gets the tick-thread throw, as in 0.2.0-dev.33.23
        kiln.Run(() =>
        {
            using var backend = new LateTickBackend();
            LateCalls.LateCall(old, Calls, () => State(kiln), LateCallShapes.OnTick | LateCallShapes.NullUnderFlow);
            backend.AssertRetiredSaid(old, "Abilities.Impacts.Track", "Abilities.Impacts.WatchPressure");
        });
        Assert.Equal("0 0 0", State(kiln));
    }

    [Fact]
    public void A_live_mods_tracks_go_when_it_unloads_also_with_no_mod_on_the_thread()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var mod = LateMods.New("live-impact");
        kiln.Run(() => LateMods.OwnCode(mod, typeof(OwnImpacts), nameof(OwnImpacts.Track)));
        Assert.Equal("1 1 1", State(kiln));
        kiln.Run(mod.Retire);
        Assert.Equal("0 0 0", State(kiln));
    }

    [Fact]
    public void A_mods_tracks_go_when_it_unloads()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var mod = LateMods.New("live-impact-on-thread");
        kiln.Run(() => LateMods.As(mod, () =>
        {
            Abilities.Impacts.Track(Melee);
            Abilities.Impacts.WatchPressure(50);
        }));
        Assert.Equal("1 1 1", State(kiln));
        kiln.Run(mod.Retire);
        Assert.Equal("0 0 0", State(kiln));
    }
}

public static class OwnImpacts
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void Track()
    {
        Abilities.Impacts.Track(new Guid("0c3a7176-9336-47a3-ae98-d9433ac5ffbb"));
        Abilities.Impacts.WatchPressure(50);
    }
}
