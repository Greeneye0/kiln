// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    // Simulate a notification already past the watcher's debounce. Files and
    // manifests still follow the real package reader and tick request path.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_packageChanges")]
    private static extern ref ConcurrentDictionary<string, long> PendingChanges(ModManager manager);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_packages")]
    private static extern ref ModManager.PreparedPackages Packages(ModManager manager);

    private string[] IndexedOwners()
    {
        var file = ModFilesIndex.PathFor(Path.Combine(Root, "state"), Environment.ProcessId);
        return JsonNode.Parse(File.ReadAllText(file))!["mods"]!.AsArray()
            .Select(row => row!["id"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HostedActivationIncludesWaitingDependentsBeforeAnyProviderPublishes(bool fail)
    {
        Sample("Market", true);
        Sample("Shop", true);
        Sample("Ledger", true);
        Sample("Travel", true);
        var path = Sample("LateFailure", true);
        Change(path, m =>
        {
            m["side"] = "both";
            m["clients"] = "none";
            if (fail) m["version"] = "1.0.1";
        });
        var host = new FakeHost { ServerWorldThread = () => true };
        using var manager = NewManager(host, new() { Side = ManifestSide.Client,
            HostedServerMods = true, Libraries = LibraryTarget.Fixture });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        Assert.Empty(IndexedOwners());
        string[] expected = fail ? ["travel"] : ["late-failure", "ledger", "market", "shop", "travel"];
        for (var i = 0; i < 2; ++i)
        {
            Assert.Equal(expected, manager.StartHosting().Order().ToArray());
            Assert.Equal(expected, manager.Mods.Select(m => m.Id).Order().ToArray());
            Assert.Equal(expected, IndexedOwners());
            if (fail) Assert.True(host.Has("OnLoad"), host.Dump());
            Assert.Equal(expected, manager.StopHosting("switch").Order().ToArray());
            Assert.Empty(IndexedOwners());
        }
    }

    [Fact]
    public void ExplicitUnloadDropsTheProcessSourceWhenTheCallbackDrains()
    {
        Sample("Ledger", true);
        Sample("Travel", true);
        using var manager = NewManager(new FakeHost(), Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "world");
        Assert.Equal(["ledger", "travel"], IndexedOwners());
        bool accepted = false;
        manager.Find("ledger")!.ModContext.Tick.Pre += (in TickInfo _) =>
            accepted = manager.Execute(ModOperation.Unload, "ledger").Ok;
        manager.Pre(Tick(1), []);
        Assert.True(accepted);
        manager.Pre(Tick(2), []);
        Assert.Null(manager.Find("ledger"));
        Assert.Equal(["travel"], IndexedOwners());
    }

    [Fact]
    public void FailedHotLoadsReleaseUnpublishedBytesAndLeasesWithoutRetiringSiblings()
    {
        Sample("Market", true);
        Sample("Shop", true);
        Sample("Ledger", true);
        using var manager = NewManager(new FakeHost(), Options);
        manager.PreparePackageFiles();
        manager.LoadAll();
        var prepared = Packages(manager);
        var roots = prepared.Files.Keys.Order().ToArray();
        Assert.Equal(3, roots.Length);
        var path = Sample("LateFailure", true);
        for (var attempt = 0; attempt < 4; ++attempt)
        {
            Change(path, m => { m["version"] = "1.0.1"; m["description"] = $"bad build {attempt}"; });
            Assert.False(manager.TryLoad(path, out var error));
            Assert.Contains("OnLoad", error);
            Assert.Equal(roots, prepared.Sources.Keys.Order().ToArray());
            Assert.Equal(roots, prepared.Files.Keys.Order().ToArray());
            Assert.Equal(roots, prepared.Leases.Keys.Order().ToArray());
            Assert.All(prepared.Leases.Values, stream => Assert.True(stream.CanRead));
            Assert.False(ModFiles.OfDirectory(path).IsPackage);
        }
        Change(path, m => m["version"] = "1.0.0");
        Assert.True(manager.TryLoad(path, out var failure), failure);
        Assert.True(manager.Find("late-failure")!.Library!.Ready);
        Assert.Equal(4, prepared.Leases.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADelayedArchiveNotificationCannotUndoAnExplicitUnload(bool late)
    {
        Sample("Market", true);
        Sample("Shop", true);
        Sample("Loyalty", true);
        var path = Sample("Guild", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Shop quote = 85 gold"), host.Dump());
        void Notify() => PendingChanges(manager)[path] = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        if (!late) Notify();
        Assert.True(manager.Execute(ModOperation.Unload, "guild").Ok);
        if (late) Notify();
        manager.ProcessRequests();
        manager.Pre(Tick(2), []);
        Assert.Null(manager.Find("guild"));
        Assert.Empty(PendingChanges(manager));
        Assert.True(host.Has("Shop quote = 90 gold"), host.Dump());

        // An actual update to this path must still be noticed.
        Change(path, m => m["version"] = "1.0.1");
        Notify();
        Run(manager, () => manager.Find("guild") != null, from: 3);
        Assert.Equal("1.0.1", manager.Find("guild")?.Manifest.Version);
        Assert.True(manager.Execute(ModOperation.Unload, "guild").Ok);
        Assert.True(manager.TryLoad(path, out var why), why);
        Assert.NotNull(manager.Find("guild"));
    }

    [Fact]
    public void InstallingTheSecondProviderRefreshesAnExistingVersionRefusal()
    {
        var market = Sample("Market", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var shop = Sample("Shop", true);
        Change(shop, m =>
        {
            m["dependencies"]!["market"] = "=2.3.2";
            m["dependencies"]!["travel"] = "^1";
        });
        Assert.False(manager.TryLoad(shop, out var error));
        Assert.Contains("missing dependency travel", error);
        Assert.True(manager.TryLoad(Sample("Travel", true), out var why), why);
        Assert.Null(manager.Find("shop"));
        var row = Assert.Single(manager.Records, r => r.Key == "shop");
        Assert.Equal("market", row.BlockedBy);
        Assert.Contains("2.3.2", row.Error);
        Assert.DoesNotContain("missing dependency travel", row.Error);
        Change(market, m => m["version"] = "2.3.2");
        Assert.True(manager.Reload("market", out why), why);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "world");
        manager.Pre(Tick(1), []);
        Assert.Single(host.Lines, line => line.Contains("Shop quote = 100 gold"));
    }

    [Fact]
    public void AReentrantLoadCannotClaimAProviderStagedByAnotherActivation()
    {
        var market = Sample("Market", true);
        Sample("Shop", true);
        Sample("Ledger", true);
        var last = Sample("LateFailure", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Change(market, m => m["version"] = "2.3.2");
        Change(last, m => m["version"] = "1.0.1");
        var attempts = new List<(bool Loaded, string Why)>();
        string? guild = null;
        host.OnLine = text =>
        {
            if (guild is not null || !text.Contains("mod market 2.3.2 loaded in")) return;
            guild = Sample("Guild", true);
            var bridge = WriteManifest("bridge", """{"id":"bridge","version":"1","apiVersion":"0.2","dependencies":{"market":"*"}}""");
            foreach (var path in new[] { guild, bridge })
            {
                var ok = manager.TryLoad(path, out var why);
                attempts.Add((ok, why));
            }
        };
        ModOperationResult result;
        try { result = manager.ReloadCore("market"); }
        finally { host.OnLine = null; }
        Assert.False(result.Ok);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, attempt =>
        {
            Assert.False(attempt.Loaded);
            Assert.Contains("market", attempt.Why);
        });
        Assert.Null(manager.Find("bridge"));
        Assert.Null(manager.Find("guild"));
        Assert.Equal("2.3.1", manager.Find("market")!.Manifest.Version);
        Assert.True(manager.TryLoad(guild!, out var error), error);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Shop quote = 95 gold"), host.Dump());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewFolderCannotHideTheRunningPackageBeforeItIsReplaced(bool refresh)
    {
        var market = Sample("Market", true);
        Sample("Travel", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var running = manager.Find("market");
        Assert.NotNull(running);
        Sample("Market", false);
        if (refresh) Assert.True(manager.Reload("travel", out var why), why);
        else Assert.False(manager.TryLoad(market, out _));
        Assert.Same(running, manager.Find("market"));
        var active = Assert.Single(manager.Records, r => r.Key == "market");
        Assert.Same(running, active.Mod);
        Assert.Equal(ModState.Loaded, active.State);
        Assert.Equal(market, active.Directory);
        Assert.True(Kiln.Mods.Get("market")!.IsLoaded);
    }

    [Fact]
    public void AFailedHotLoadWithdrawsTheUnpublishedContentSource()
    {
        Sample("Market", true);
        Sample("Shop", true);
        Sample("Ledger", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var file = ModFilesIndex.PathFor(Path.Combine(Root, "state"), Environment.ProcessId);
        var before = File.ReadAllText(file);
        Assert.Contains("market", before);
        var last = Sample("LateFailure", true);
        Change(last, m => m["version"] = "1.0.1");
        Assert.False(manager.TryLoad(last, out var error));
        Assert.Contains("OnLoad", error);
        Assert.Null(manager.Find("late-failure"));
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RequiredPublicationEdgesCrossLegacyPackages(bool fail, bool optional)
    {
        Sample("Market", true);
        Sample("Shop", true);
        Sample("Ledger", true);
        var last = Sample("LateFailure", true);
        if (fail) Change(last, m => m["version"] = "1.0.1");
        var bridge = new JsonObject
        {
            ["id"] = "bridge", ["version"] = "1", ["apiVersion"] = "0.2",
            ["dependencies"] = new JsonObject { ["market"] = new JsonObject { ["version"] = "*", ["optional"] = optional } },
        };
        WriteManifest("bridge", bridge.ToJsonString());
        var travel = Sample("Travel", true);
        Change(travel, m => m["dependencies"] = new JsonObject { ["bridge"] = "*" });
        WriteManifest("independent", """{"id":"independent","version":"1","apiVersion":"0.2"}""");
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.NotNull(manager.Find("independent"));
        Assert.Equal(!fail, manager.Find("market") is not null);
        Assert.Equal(!fail || optional, manager.Find("bridge") is not null);
        Assert.Equal(!fail || optional, manager.Find("travel")?.Library?.Ready == true);
        if (fail) Assert.Empty(manager.Dependents("market"));
        else Assert.Contains("market", manager.Find("travel")!.ResolvedDependencies);
        Assert.Equal(manager.Mods.Select(m => m.Id).Order().ToArray(), IndexedOwners());
    }
}
