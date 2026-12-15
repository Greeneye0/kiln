// SPDX-License-Identifier: MIT
#if KILN_PRODUCT_FIXTURE
#pragma warning disable KILNX036
using Kiln.TestKit;
using Xunit;

namespace Kiln.BlockTests;

[Collection("block kinds")]
public sealed class LibraryLanterns
{
    // The registration sink is thread-local. Install it on the same tick
    // thread used by the loader, compiler and service ticks.
    private sealed class ApplicationWorld(KilnHarness kiln) : IDisposable
    {
        internal readonly KindWorld World = kiln.Run(() => new KindWorld { Generation = null });
        public void Dispose() => kiln.Run(World.Dispose);
    }

    private static void Load(KilnHarness kiln)
    {
        var root = Environment.GetEnvironmentVariable("KILN_PRODUCT_PACKAGES")!;
        kiln.LoadLibraryPackage(Path.Combine(root, "wick-1.0.0.kiln"));
        kiln.LoadLibraryPackage(Path.Combine(root, "camp-lights-1.0.0.kiln"));
    }

    [Fact]
    public void HavingBlocksInTheHostDoesNotAdmitAProductConsumer()
    {
        using var kiln = new KilnHarness(new() { CommunityLibraries = true, FixtureLibraries = true });
        using var application = new ApplicationWorld(kiln);
        var world = application.World;
        Load(kiln);
        var error = Assert.Throws<ModLoadException>(() => kiln.Step());
        Assert.Contains("camp-lights", error.Message);
        Assert.Contains("Kiln.Blocks", error.Message);
        Assert.Equal(ModState.Failed, kiln.Mod("camp-lights").State);
        Assert.Contains("Kiln.Blocks", kiln.Mod("camp-lights").Error);
        Assert.Empty(world.Sink.Writes);
        Assert.False(kiln.HasLog("Wick received"));
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void QueryAndContinuationRequireTheSameAppliedLantern(HarnessSide side)
    {
        using var kiln = new KilnHarness(new() { CommunityLibraries = true, FixtureLibraries = true, CommunityBlockQueries = true, Side = side });
        using var application = new ApplicationWorld(kiln);
        var world = application.World;
        Load(kiln);
        kiln.Step(3);
        Assert.True(kiln.HasLog("Camp Lights Pending", "camp-lights"));
        Assert.False(kiln.HasLog("Wick received"));
        Assert.Empty(world.Sink.Writes);
        kiln.Run(() => { world.Generation = 1; KindApply.PumpAll(); });
        kiln.Step();
        Assert.True(world.Sink.Writes.Count != 0, kiln.DumpLogs());
        Assert.Single(kiln.FindLogs("Camp Lights estimated 30 seconds for camp-lights.kind-camp.light", "camp-lights"));
        Assert.Single(kiln.FindLogs("Wick received 6 from camp-lights", "wick"));
        Assert.False(kiln.HasLog("Wick confirmed"));
        var refusal = Assert.Throws<ModLoadException>(() => kiln.Reload(kiln.Mod("wick")));
        Assert.Contains("RestartRequired", refusal.Message);
        kiln.Run(() => { world.Generation = 2; KindApply.PumpAll(); });
        kiln.Step();
        Assert.False(kiln.HasLog("Wick confirmed"));
        Assert.Single(kiln.FindLogs("Wick received", "wick"));
        kiln.Run(world.Ready.Tick);
        kiln.Step();
        Assert.Equal(2, kiln.FindLogs("Wick received 6 from camp-lights", "wick").Count);
        kiln.Step();
        Assert.Single(kiln.FindLogs("Wick confirmed 30 seconds", "wick"));
        kiln.Run(() =>
        {
            KindRegistry.Retire(KindRegistry.FindId("camp-lights:lantern")!);
            world.Generation = 3;
            KindApply.PumpAll();
            world.Ready.Tick();
        });
        kiln.Step(2);
        Assert.True(kiln.HasLog("Camp Lights StaleGeneration", "camp-lights"));
        Assert.Equal(2, kiln.FindLogs("Wick received", "wick").Count);
    }
}
#endif
