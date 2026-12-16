// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031
#pragma warning disable KILNX035
#pragma warning disable KILNX036
using System.IO.Compression;
using System.Text.Json;
using Kiln.Registry;
using Xunit;

namespace Kiln.TestKit.Tests;

/// <summary>Reusable package-level regression tests for the 0.2.64 Orchard gameFunction example set.
/// Uses production CommunityLibraries admission (no fixture pin), real public contracts, API roles and
/// reflection-free logs. Point KILN_ORCHARD_PACKAGES at archives packed by orchard.sh or selection.py.</summary>
public sealed class OrchardGameFunctionTests
{
    private static readonly (string Id, string EntryAssembly)[] OrchardPackages =
    [
        ("orchard", "Orchard.dll"),
        ("harvester", "Harvester.dll"),
        ("fertilizer", "Fertilizer.dll"),
        ("frostguard", "FrostGuard.dll"),
        ("ciderpress", "CiderPress.dll"),
        ("tally", "Tally.dll"),
    ];

    private static string RequirePackages()
    {
        var dir = Environment.GetEnvironmentVariable("KILN_ORCHARD_PACKAGES");
        if (string.IsNullOrEmpty(dir))
            Assert.Skip("Pack the Orchard packages with mods/samples/Community/Local/orchard.sh or selection.py build orchard and set KILN_ORCHARD_PACKAGES.");
        return Path.GetFullPath(dir);
    }

    private static string Package(string dir, string id) =>
        Assert.Single(Directory.GetFiles(dir, id + "-*.kiln"));

    [Fact]
    public void PackedArchivesContainNoProviderDllInConsumersAndNoFixturePin()
    {
        var dir = RequirePackages();
        foreach (var (id, entryAssembly) in OrchardPackages)
        {
            var path = Package(dir, id);
            using var archive = ZipFile.OpenRead(path);
            var dlls = archive.Entries
                .Select(e => e.FullName)
                .Where(name => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert.Equal([entryAssembly], dlls);

            var manifestEntry = archive.GetEntry("kiln.mod.json");
            Assert.NotNull(manifestEntry);
            using var stream = manifestEntry.Open();
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            Assert.Equal(id, root.GetProperty("id").GetString());
            Assert.Equal("0.2.64", root.GetProperty("apiVersion").GetString());
            Assert.Equal(1, root.GetProperty("gate").GetInt32());
            Assert.Equal(entryAssembly, root.GetProperty("entryAssembly").GetString());
            Assert.False(root.TryGetProperty("advanced", out _));
            Assert.False(root.TryGetProperty("native", out _));
            var libraries = root.GetProperty("libraries");
            Assert.Equal(1, libraries.GetProperty("format").GetInt32());
            Assert.Equal(1, libraries.GetProperty("binding").GetInt32());
        }
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void BothSourceDispatchAndConsumerTryCallFlowThroughHooksAndRestoreExactOutputsAfterUnload(HarnessSide side)
    {
        var dir = RequirePackages();
        using var kiln = new KilnHarness(new KilnHarnessOptions
        {
            CommunityLibraries = true,
            Side = side,
            WaitForWorldRunning = true,
        });

        // Stage consumers and hooks before the provider so the resolver proves dependency ordering.
        var harvester = kiln.LoadLibraryPackage(Package(dir, "harvester"));
        var fertilizer = kiln.LoadLibraryPackage(Package(dir, "fertilizer"));
        var frostguard = kiln.LoadLibraryPackage(Package(dir, "frostguard"));
        var ciderpress = kiln.LoadLibraryPackage(Package(dir, "ciderpress"));
        var tally = kiln.LoadLibraryPackage(Package(dir, "tally"));
        var orchard = kiln.LoadLibraryPackage(Package(dir, "orchard"));

        // Neither source-initiated Dispatch nor consumer-initiated TryCall may execute before the world runs.
        kiln.Step(2);
        Assert.False(kiln.HasLog("Orchard dispatch ="), kiln.DumpLogs());
        Assert.False(kiln.HasLog("Harvester yield ="), kiln.DumpLogs());
        Assert.False(kiln.HasLog("Orchard original"), kiln.DumpLogs());
        Assert.False(kiln.HasLog("Tally observed"), kiln.DumpLogs());
        Assert.True(kiln.HasLog("Orchard cannot dispatch", "orchard"), kiln.DumpLogs());
        Assert.True(kiln.HasLog("Harvester cannot harvest", "harvester"), kiln.DumpLogs());

        kiln.ReportWorldRunning();
        kiln.Step(3);

        // Source-initiated Dispatch(3): Fertilizer (+2 -> 5), FrostGuard Pass, CiderPress Override (5*2=10),
        // Orchard original (10*2=20), After reversed (Tally p=0 then Fertilizer p=10), Observe (Tally p=0).
        Assert.Equal(["Orchard dispatch = 20 fruit"], kiln.Lines("orchard", "Orchard dispatch ="));
        Assert.Equal(["CiderPress override orchard: 5 -> 10 trees"], kiln.Lines("ciderpress", "CiderPress override orchard:"));
        Assert.Equal(["Orchard original orchard: 10 trees -> 20 fruit"], kiln.Lines("orchard", "Orchard original orchard:"));
        Assert.Equal(["Tally after orchard: 5 trees -> 20 fruit"], kiln.Lines("tally", "Tally after orchard:"));
        Assert.Equal(["Fertilizer after orchard: 5 trees -> 20 fruit"], kiln.Lines("fertilizer", "Fertilizer after orchard:"));
        Assert.Equal(["Tally observed orchard: 5 trees -> 20 fruit"], kiln.Lines("tally", "Tally observed orchard:"));

        var ciderOrchard = Assert.Single(kiln.FindLogs("CiderPress override orchard: 5 -> 10 trees", "ciderpress"));
        var origOrchard = Assert.Single(kiln.FindLogs("Orchard original orchard: 10 trees -> 20 fruit", "orchard"));
        var tallyAfterOrchard = Assert.Single(kiln.FindLogs("Tally after orchard: 5 trees -> 20 fruit", "tally"));
        var fertAfterOrchard = Assert.Single(kiln.FindLogs("Fertilizer after orchard: 5 trees -> 20 fruit", "fertilizer"));
        var tallyObsOrchard = Assert.Single(kiln.FindLogs("Tally observed orchard: 5 trees -> 20 fruit", "tally"));
        var orchardDispatch20 = Assert.Single(kiln.FindLogs("Orchard dispatch = 20 fruit", "orchard"));
        Assert.True(ciderOrchard.Sequence < origOrchard.Sequence, kiln.DumpLogs());
        Assert.True(origOrchard.Sequence < tallyAfterOrchard.Sequence, kiln.DumpLogs());
        Assert.True(tallyAfterOrchard.Sequence < fertAfterOrchard.Sequence, kiln.DumpLogs());
        Assert.True(fertAfterOrchard.Sequence < tallyObsOrchard.Sequence, kiln.DumpLogs());
        Assert.True(tallyObsOrchard.Sequence < orchardDispatch20.Sequence, kiln.DumpLogs());

        // Consumer-initiated TryCall(10): Fertilizer (+2 -> 12), FrostGuard Cancel(0).
        // Override, original and After are skipped; Observe still runs with the cancelled reply.
        Assert.Equal(["FrostGuard cancelled harvester: 12 trees -> 0 fruit"], kiln.Lines("frostguard", "FrostGuard cancelled"));
        Assert.Equal(["Harvester yield = 0 fruit"], kiln.Lines("harvester", "Harvester yield ="));
        Assert.Empty(kiln.Lines("ciderpress", "CiderPress override harvester:"));
        Assert.Empty(kiln.Lines("orchard", "Orchard original harvester:"));
        Assert.Empty(kiln.Lines("tally", "Tally after harvester:"));
        Assert.Empty(kiln.Lines("fertilizer", "Fertilizer after harvester:"));
        Assert.Equal(["Tally observed harvester: 12 trees -> 0 fruit"], kiln.Lines("tally", "Tally observed harvester:"));

        var hooked = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(hooked);
        Assert.Equal("orchard:api.harvest", hooked.Id);
        Assert.True(hooked.Available);
        Assert.Equal("hooked", hooked.State);
        Assert.Equal(1, hooked.OverrideCount);
        Assert.Equal(0, hooked.ConflictCount);
        Assert.True(hooked.SubscriberCount >= 5, $"Expected at least 5 hook subscribers, found {hooked.SubscriberCount}.");
        Assert.Contains(Registries.GameFunctions.All(), row => row.Id == "orchard:api.harvest");

        // Unload FrostGuard: Harvester is no longer cancelled and flows through CiderPress + original + After + Observe.
        kiln.Unload(frostguard);
        Assert.False(frostguard.IsLoaded);
        kiln.Step(2);
        Assert.Equal(["Orchard dispatch = 20 fruit"], kiln.Lines("orchard", "Orchard dispatch ="));
        Assert.Equal(["Harvester yield = 0 fruit", "Harvester yield = 48 fruit"], kiln.Lines("harvester", "Harvester yield ="));
        Assert.Equal(["CiderPress override harvester: 12 -> 24 trees"], kiln.Lines("ciderpress", "CiderPress override harvester:"));
        Assert.Equal(["Orchard original harvester: 24 trees -> 48 fruit"], kiln.Lines("orchard", "Orchard original harvester:"));
        Assert.Equal(["Tally after harvester: 12 trees -> 48 fruit"], kiln.Lines("tally", "Tally after harvester:"));
        Assert.Equal(["Fertilizer after harvester: 12 trees -> 48 fruit"], kiln.Lines("fertilizer", "Fertilizer after harvester:"));
        Assert.Equal(
            ["Tally observed harvester: 12 trees -> 0 fruit", "Tally observed harvester: 12 trees -> 48 fruit"],
            kiln.Lines("tally", "Tally observed harvester:"));

        var ciderHarvester = Assert.Single(kiln.FindLogs("CiderPress override harvester: 12 -> 24 trees", "ciderpress"));
        var origHarvester = Assert.Single(kiln.FindLogs("Orchard original harvester: 24 trees -> 48 fruit", "orchard"));
        var tallyAfterHarvester = Assert.Single(kiln.FindLogs("Tally after harvester: 12 trees -> 48 fruit", "tally"));
        var fertAfterHarvester = Assert.Single(kiln.FindLogs("Fertilizer after harvester: 12 trees -> 48 fruit", "fertilizer"));
        var tallyObsHarvester48 = Assert.Single(kiln.FindLogs("Tally observed harvester: 12 trees -> 48 fruit", "tally"));
        var harvesterYield48 = Assert.Single(kiln.FindLogs("Harvester yield = 48 fruit", "harvester"));
        Assert.True(ciderHarvester.Sequence < origHarvester.Sequence, kiln.DumpLogs());
        Assert.True(origHarvester.Sequence < tallyAfterHarvester.Sequence, kiln.DumpLogs());
        Assert.True(tallyAfterHarvester.Sequence < fertAfterHarvester.Sequence, kiln.DumpLogs());
        Assert.True(fertAfterHarvester.Sequence < tallyObsHarvester48.Sequence, kiln.DumpLogs());
        Assert.True(tallyObsHarvester48.Sequence < harvesterYield48.Sequence, kiln.DumpLogs());

        // Unload CiderPress: both paths fall back cleanly to Fertilizer + Orchard original.
        kiln.Unload(ciderpress);
        Assert.False(ciderpress.IsLoaded);
        kiln.Step(2);
        Assert.Equal(
            ["Orchard dispatch = 20 fruit", "Orchard dispatch = 10 fruit"],
            kiln.Lines("orchard", "Orchard dispatch ="));
        Assert.Equal(
            ["Harvester yield = 0 fruit", "Harvester yield = 48 fruit", "Harvester yield = 24 fruit"],
            kiln.Lines("harvester", "Harvester yield ="));
        var withoutOverride = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(withoutOverride);
        Assert.Equal("hooked", withoutOverride.State);
        Assert.Equal(0, withoutOverride.OverrideCount);

        // Unload Fertilizer: both paths return to the unmodified provider original (3 -> 6 and 10 -> 20).
        kiln.Unload(fertilizer);
        Assert.False(fertilizer.IsLoaded);
        kiln.Step(2);
        Assert.Equal(
            ["Orchard dispatch = 20 fruit", "Orchard dispatch = 10 fruit", "Orchard dispatch = 6 fruit"],
            kiln.Lines("orchard", "Orchard dispatch ="));
        Assert.Equal(
            ["Harvester yield = 0 fruit", "Harvester yield = 48 fruit", "Harvester yield = 24 fruit", "Harvester yield = 20 fruit"],
            kiln.Lines("harvester", "Harvester yield ="));
        Assert.Equal(
            ["Tally after orchard: 5 trees -> 20 fruit", "Tally after orchard: 5 trees -> 10 fruit", "Tally after orchard: 3 trees -> 6 fruit"],
            kiln.Lines("tally", "Tally after orchard:"));
        Assert.Equal(
            ["Tally after harvester: 12 trees -> 48 fruit", "Tally after harvester: 12 trees -> 24 fruit", "Tally after harvester: 10 trees -> 20 fruit"],
            kiln.Lines("tally", "Tally after harvester:"));
        Assert.Equal(
            ["Tally observed orchard: 5 trees -> 20 fruit", "Tally observed orchard: 5 trees -> 10 fruit", "Tally observed orchard: 3 trees -> 6 fruit"],
            kiln.Lines("tally", "Tally observed orchard:"));
        Assert.Equal(
            [
                "Tally observed harvester: 12 trees -> 0 fruit",
                "Tally observed harvester: 12 trees -> 48 fruit",
                "Tally observed harvester: 12 trees -> 24 fruit",
                "Tally observed harvester: 10 trees -> 20 fruit",
            ],
            kiln.Lines("tally", "Tally observed harvester:"));

        // Unload Tally: the game function remains resolved with zero subscribers and zero overrides.
        kiln.Unload(tally);
        Assert.False(tally.IsLoaded);
        kiln.Step(2);
        var resolved = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(resolved);
        Assert.True(resolved.Available);
        Assert.Equal("resolved", resolved.State);
        Assert.Equal(0, resolved.SubscriberCount);
        Assert.Equal(0, resolved.OverrideCount);

        Assert.True(orchard.IsLoaded && harvester.IsLoaded);
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void DynamicHookAdditionAndRemovalUpdatesBothPathsWithoutReloadingProvider(HarnessSide side)
    {
        var dir = RequirePackages();
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, Side = side });

        kiln.LoadLibraryPackage(Package(dir, "orchard"));
        kiln.LoadLibraryPackage(Package(dir, "harvester"));
        kiln.LoadLibraryPackage(Package(dir, "tally"));
        kiln.Step(3);

        var fertilizer = kiln.LoadLibraryPackage(Package(dir, "fertilizer"));
        kiln.Step(2);
        var ciderpress = kiln.LoadLibraryPackage(Package(dir, "ciderpress"));
        kiln.Step(2);
        var frostguard = kiln.LoadLibraryPackage(Package(dir, "frostguard"));
        kiln.Step(2);

        kiln.Unload(frostguard);
        kiln.Step(2);
        kiln.Unload(ciderpress);
        kiln.Step(2);
        kiln.Unload(fertilizer);
        kiln.Step(2);

        Assert.Equal(
            new uint[] { 6, 10, 20, 10, 6 }.Select(v => $"Orchard dispatch = {v} fruit"),
            kiln.Lines("orchard", "Orchard dispatch ="));
        Assert.Equal(
            new uint[] { 20, 24, 48, 0, 48, 24, 20 }.Select(v => $"Harvester yield = {v} fruit"),
            kiln.Lines("harvester", "Harvester yield ="));
        Assert.Equal(
            [
                "Tally observed harvester: 10 trees -> 20 fruit",
                "Tally observed harvester: 12 trees -> 24 fruit",
                "Tally observed harvester: 12 trees -> 48 fruit",
                "Tally observed harvester: 12 trees -> 0 fruit",
                "Tally observed harvester: 12 trees -> 48 fruit",
                "Tally observed harvester: 12 trees -> 24 fruit",
                "Tally observed harvester: 10 trees -> 20 fruit",
            ],
            kiln.Lines("tally", "Tally observed harvester:"));
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void RequiredConsumerFailsWithoutOrchardAndBlocksProviderUnloadUntilRemoved(HarnessSide side)
    {
        var dir = RequirePackages();
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, Side = side });

        var harvester = kiln.LoadLibraryPackage(Package(dir, "harvester"));
        Assert.Throws<ModLoadException>(() => kiln.Step());
        Assert.Equal(ModState.Failed, harvester.State);
        Assert.Contains("orchard", harvester.Error);
        Assert.Empty(kiln.Lines("harvester", "Harvester yield ="));

        var orchard = kiln.LoadLibraryPackage(Package(dir, "orchard"));
        Assert.False(harvester.IsLoaded);
        Assert.Same(harvester, kiln.Reload(harvester));
        kiln.Step(3);
        Assert.True(orchard.IsLoaded, orchard.Error);
        Assert.True(harvester.IsLoaded, harvester.Error);
        Assert.Single(kiln.FindLogs("Orchard dispatch = 6 fruit", "orchard"));
        Assert.Single(kiln.FindLogs("Harvester yield = 20 fruit", "harvester"));

        // Unloading the provider while a required consumer is loaded must be refused.
        var refusal = Assert.Throws<InvalidOperationException>(() => kiln.Unload(orchard));
        Assert.Contains("harvester", refusal.Message);
        Assert.True(orchard.IsLoaded && harvester.IsLoaded);

        kiln.Unload(harvester);
        kiln.Unload(orchard);
        Assert.Equal(ModState.Unloaded, harvester.State);
        Assert.Equal(ModState.Unloaded, orchard.State);
        Assert.Null(Registries.GameFunctions.Find("orchard:api.harvest"));

        // Reloading provider + consumer binds fresh generations; provider reload cascades cleanly.
        kiln.Reload(orchard);
        kiln.Reload(harvester);
        kiln.Step(3);
        Assert.Equal(2, kiln.FindLogs("Orchard dispatch = 6 fruit", "orchard").Count);
        Assert.Equal(2, kiln.FindLogs("Harvester yield = 20 fruit", "harvester").Count);

        kiln.Reload(orchard);
        kiln.Step(3);
        Assert.Equal(3, kiln.FindLogs("Orchard dispatch = 6 fruit", "orchard").Count);
        Assert.Equal(3, kiln.FindLogs("Harvester yield = 20 fruit", "harvester").Count);
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void OptionalObserverSurvivesMissingAndUnloadedProvider(HarnessSide side)
    {
        var dir = RequirePackages();
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, Side = side });

        var tally = kiln.LoadLibraryPackage(Package(dir, "tally"));
        kiln.Step(3);
        Assert.True(tally.IsLoaded, tally.Error);
        Assert.Single(kiln.FindLogs("Tally tick active", "tally"));
        Assert.True(kiln.HasLog("Tally works without orchard.", "tally"), kiln.DumpLogs());
        Assert.Empty(kiln.Lines("tally", "Tally observed"));
        Assert.Empty(kiln.Lines("tally", "Tally after"));

        var orchard = kiln.LoadLibraryPackage(Package(dir, "orchard"));
        var harvester = kiln.LoadLibraryPackage(Package(dir, "harvester"));
        kiln.Step(2);
        Assert.Empty(kiln.Lines("tally", "Tally observed"));

        kiln.Reload(tally);
        kiln.Step(2);
        Assert.Single(kiln.FindLogs("Tally observed orchard: 3 trees -> 6 fruit", "tally"));
        Assert.Single(kiln.FindLogs("Tally observed harvester: 10 trees -> 20 fruit", "tally"));

        kiln.Unload(harvester);
        kiln.Unload(orchard);
        Assert.True(tally.IsLoaded);
        Assert.Equal(ModState.Unloaded, orchard.State);
        Assert.Null(Registries.GameFunctions.Find("orchard:api.harvest"));
    }

    [Fact]
    public void JoinedClientDoesNotRunAuthorityGameFunction()
    {
        var dir = RequirePackages();
        using var kiln = new KilnHarness(new KilnHarnessOptions
        {
            CommunityLibraries = true,
            Side = HarnessSide.JoinedClient,
        });

        var orchard = kiln.LoadLibraryPackage(Package(dir, "orchard"));
        var harvester = kiln.LoadLibraryPackage(Package(dir, "harvester"));
        Assert.Throws<ModLoadException>(() => kiln.Step());
        kiln.Step(3);

        Assert.Equal(ModState.Skipped, orchard.State);
        Assert.Equal(ModState.Skipped, harvester.State);
        Assert.Empty(kiln.Lines("orchard", "Orchard dispatch ="));
        Assert.Empty(kiln.Lines("harvester", "Harvester yield ="));
        Assert.Null(Registries.GameFunctions.Find("orchard:api.harvest"));
    }

    [Fact]
    public void DisabledCommunityLibrariesHostRefusesOrchardPackage()
    {
        var dir = RequirePackages();
        using var kiln = new KilnHarness();
        var folder = Path.Combine(kiln.KilnDirectory, "orchard-disabled");
        ZipFile.ExtractToDirectory(Package(dir, "orchard"), folder);
        kiln.LoadFolder(folder);
        Assert.Throws<ModLoadException>(() => kiln.Step());
        Assert.Empty(kiln.Lines("orchard", "Orchard dispatch ="));
    }
}
