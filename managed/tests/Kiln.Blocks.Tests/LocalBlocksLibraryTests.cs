// SPDX-License-Identifier: MIT
#if KILN_PRODUCT_FIXTURE
#pragma warning disable KILNX036
using System.IO.Compression;
using System.Text.Json.Nodes;
using Kiln.TestKit;
using Xunit;

namespace Kiln.BlockTests;

[Collection("block kinds")]
public sealed class LocalBlocksLibraryTests
{
    private sealed class ApplicationWorld(KilnHarness kiln) : IDisposable
    {
        internal readonly KindWorld World = kiln.Run(() => new KindWorld { Generation = null });
        public void Dispose() => kiln.Run(World.Dispose);
    }

    private static string PackagesDir => Environment.GetEnvironmentVariable("KILN_LOCAL_BLOCKS_PACKAGES")
        ?? throw new InvalidOperationException("Run managed/tests/LibraryFixtures/local-blocks.sh to pack the local examples.");

    private static void LoadLocal(KilnHarness kiln)
    {
        var root = PackagesDir;
        kiln.LoadLibraryPackage(Path.Combine(root, "wick-1.0.0.kiln"));
        kiln.LoadLibraryPackage(Path.Combine(root, "camp-lights-1.0.0.kiln"));
    }

    [Fact]
    public void LocalProductConsumerIsRefusedWithoutHostBlocksService()
    {
        using var kiln = new KilnHarness(new() { CommunityLibraries = true });
        using var application = new ApplicationWorld(kiln);
        var world = application.World;
        LoadLocal(kiln);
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
    public void LocalAppliedLanternQueryLifecycleOnDedicatedAndHostedServers(HarnessSide side)
    {
        using var kiln = new KilnHarness(new() { CommunityLibraries = true, CommunityBlockQueries = true, Side = side });
        using var application = new ApplicationWorld(kiln);
        var world = application.World;
        LoadLocal(kiln);
        kiln.Step(3);
        Assert.True(kiln.HasLog("Camp Lights Pending", "camp-lights"));
        Assert.False(kiln.HasLog("Wick received"));
        Assert.Empty(world.Sink.Writes);

        // Apply generation 1: query executes with frozen input (6 portions -> 30 seconds).
        kiln.Run(() => { world.Generation = 1; KindApply.PumpAll(); });
        kiln.Step();
        Assert.True(world.Sink.Writes.Count != 0, kiln.DumpLogs());
        Assert.Single(kiln.FindLogs("Camp Lights estimated 30 seconds for camp-lights.kind-camp.light", "camp-lights"));
        Assert.Single(kiln.FindLogs("Wick received 6 from camp-lights", "wick"));
        Assert.False(kiln.HasLog("Wick confirmed"));

        // Reloading the provider with applied content requires restart.
        var refusal = Assert.Throws<ModLoadException>(() => kiln.Reload(kiln.Mod("wick")));
        Assert.Contains("RestartRequired", refusal.Message);

        // Advancing content generation before the next tick cancels Wick's queued confirmation.
        kiln.Run(() => { world.Generation = 2; KindApply.PumpAll(); });
        kiln.Step();
        Assert.False(kiln.HasLog("Wick confirmed"));
        Assert.Single(kiln.FindLogs("Wick received", "wick"));

        // Completing replay admits the new generation and allows Wick's confirmation on the following tick.
        kiln.Run(world.Ready.Tick);
        kiln.Step();
        Assert.Equal(2, kiln.FindLogs("Wick received 6 from camp-lights", "wick").Count);
        kiln.Step();
        Assert.Single(kiln.FindLogs("Wick confirmed 30 seconds", "wick"));

        // Retiring the kind closes queries with StaleGeneration while leaving the applied item safely inert.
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
        var find = typeof(IBlock).Assembly.GetType("Kiln.Blocks", true)!.GetMethod("Find")!
            .CreateDelegate<Func<string, string?, BlockHandle?>>();
        var inert = kiln.Run(() => find("camp", "camp-lights"));
        Assert.NotNull(inert);
        Assert.Equal("camp-lights.kind-camp.light", inert!.GameName);
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void RefusedReplayIsReportedOnceEvenAfterASuccessfulEstimate(HarnessSide side)
    {
        using var kiln = new KilnHarness(new() { CommunityLibraries = true, CommunityBlockQueries = true, Side = side });
        using var application = new ApplicationWorld(kiln);
        var world = application.World;
        LoadLocal(kiln);
        kiln.Step(3);
        Assert.Single(kiln.FindLogs("Camp Lights Pending", "camp-lights"));
        Assert.False(kiln.HasLog("Wick received"));

        kiln.Run(() => { world.Generation = 1; KindApply.PumpAll(); });
        kiln.Step();
        Assert.Single(kiln.FindLogs("Camp Lights estimated 30 seconds", "camp-lights"));
        Assert.Single(kiln.FindLogs("Wick received", "wick"));

        // A failed replay does not get a fresh successful generation. Checking
        // only that generation would silently keep displaying the old result.
        const string lamp = "camp-lights.kind-camp.light";
        kiln.Run(() =>
        {
            world.Ready.Items.Add(new ContentDefinition(ContentKind.Items, Guid.NewGuid(), 1,
                lamp, "failed", [], "owner", "lamp definition unavailable") { Mod = "camp-lights" });
            world.Generation = 2;
            KindApply.PumpAll();
            world.Ready.Tick();
        });
        Assert.Single(world.Revoked);
        kiln.Step(4);
        const string refusal = "Camp Lights Refused: ContentReadyFailed: " + lamp + ": lamp definition unavailable";
        Assert.True(kiln.HasLog(refusal, "camp-lights"), "Missing replay refusal. " + kiln.DumpLogs());
        Assert.Single(kiln.FindLogs(refusal, "camp-lights"));
        Assert.Single(kiln.FindLogs("Camp Lights estimated", "camp-lights"));
        Assert.Single(kiln.FindLogs("Wick received", "wick"));
        Assert.False(kiln.HasLog("Wick confirmed"));
    }

    [Fact]
    public void LocalProductPackagesDoNotActivateOnJoinedClient()
    {
        using var kiln = new KilnHarness(new() { CommunityLibraries = true, CommunityBlockQueries = true, Side = HarnessSide.JoinedClient });
        using var application = new ApplicationWorld(kiln);
        var world = application.World;
        LoadLocal(kiln);
        var error = Assert.Throws<ModLoadException>(() => kiln.Step());
        Assert.Contains("side 'server'", error.Message);
        Assert.Equal(ModState.Skipped, kiln.Mod("wick").State);
        Assert.Equal(ModState.Skipped, kiln.Mod("camp-lights").State);
        Assert.Empty(world.Sink.Writes);
        Assert.False(kiln.HasLog("Wick received"));
    }

    [Fact]
    public void LocalHostRejectsTamperedAndPrereleaseFixturePackages()
    {
        var campSource = Path.Combine(PackagesDir, "camp-lights-1.0.0.kiln");
        using var kiln = new KilnHarness(new() { CommunityLibraries = true, CommunityBlockQueries = true });

        string Rewrite(string label, Action<JsonObject>? editManifest = null, Action<ZipArchive>? addEntries = null)
        {
            var copy = Path.Combine(kiln.KilnDirectory, label + ".kiln");
            using var src = ZipFile.OpenRead(campSource);
            using var dst = ZipFile.Open(copy, ZipArchiveMode.Create);
            foreach (var entry in src.Entries)
            {
                using var input = entry.Open();
                using var output = dst.CreateEntry(entry.FullName).Open();
                if (entry.FullName == "kiln.mod.json" && editManifest is not null)
                {
                    var doc = JsonNode.Parse(input)!.AsObject();
                    editManifest(doc);
                    using var writer = new StreamWriter(output);
                    writer.Write(doc.ToJsonString());
                }
                else input.CopyTo(output);
            }
            addEntries?.Invoke(dst);
            return copy;
        }

        var privateBlocks = Rewrite("private-blocks", addEntries: zip =>
        {
            using var entry = zip.CreateEntry("Kiln.Blocks.dll").Open();
            entry.Write("never opened"u8);
        });
        Assert.Contains("Kiln.Blocks.dll", Assert.Throws<InvalidDataException>(() => kiln.LoadLibraryPackage(privateBlocks)).Message);

        var vanillaClients = Rewrite("vanilla-clients", editManifest: doc => doc["clients"] = "none");
        Assert.Contains("clients kiln or mod", Assert.Throws<InvalidDataException>(() => kiln.LoadLibraryPackage(vanillaClients)).Message);

        var fixtureApi = Rewrite("fixture-api", editManifest: doc => doc["apiVersion"] = "=0.2.63-libraries.1");
        Assert.Contains("Kiln.Library.Binding.v1", Assert.Throws<InvalidDataException>(() => kiln.LoadLibraryPackage(fixtureApi)).Message);
    }
}
#endif
