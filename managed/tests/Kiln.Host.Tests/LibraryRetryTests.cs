// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WaitingConsumerCannotBeClaimedByTwoOverlappingProviderUpdates(bool rollback)
    {
        var market = Sample("Market", true);
        var travel = Sample("Travel", true);
        var shop = Sample("Shop", true);
        Sample("Ledger", true);
        var last = Sample("LateFailure", true);
        Change(last, m => m["dependencies"]!.AsObject().Remove("shop"));
        Change(shop, m => m["dependencies"] = new JsonObject { ["market"] = "=2.3.2", ["travel"] = "=1.0.1" });
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var original = manager.Find("travel");
        var before = manager.Records.Single(r => r.Key == "shop").Error;
        Change(market, m => m["version"] = "2.3.2");
        Change(travel, m => m["version"] = "1.0.1");
        if (rollback) Change(last, m => m["version"] = "1.0.1");
        var events = new List<ModReloadedEvent>();
        using var listener = Events.On<ModReloadedEvent>(events.Add);
        ModOperationResult? request = null;
        manager.Find("ledger")!.ModContext.Tick.Pre += (in TickInfo _) => request = manager.ReloadCore("market");
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(request?.Ok, request?.Message ?? host.Dump());
        Assert.Empty(events);
        Assert.True(manager.TryLoad(InstallHello(), out var error), error);
        var conflict = manager.ReloadCore("travel");
        Assert.False(conflict.Ok, conflict.Message);
        Assert.Contains("shop", conflict.Message);
        Assert.Contains("market", conflict.Message);
        Assert.Same(original, manager.Find("travel"));
        Assert.Equal(before, manager.Records.Single(r => r.Key == "shop").Error);
        manager.Pre(Tick(2), []);
        Assert.Equal(!rollback, Assert.Single(events).Ok);
        Assert.Null(manager.Find("shop"));
        if (rollback)
        {
            Assert.Equal(before, manager.Records.Single(r => r.Key == "shop").Error);
            Change(last, m => m["version"] = "1.0.0");
            Assert.True(manager.Reload("market", out var why), why);
        }
        Assert.Equal("travel", manager.Records.Single(r => r.Key == "shop").BlockedBy);
        Assert.True(manager.Reload("travel", out var repaired), repaired);
        manager.Pre(Tick(3), []);
        Assert.Single(host.Lines, line => line.Contains("Shop quote = 100 gold"));
    }

    [Theory]
    [InlineData("market", false)]
    [InlineData("travel", false)]
    [InlineData("market", true)]
    [InlineData("travel", true)]
    public void WaitingConsumerTracksBothRunningProvidersUntilItsLastRequirementIsMet(string first, bool stagedTogether)
    {
        var market = Sample("Market", true);
        var travel = Sample("Travel", true);
        var shop = Sample("Shop", true);
        Change(shop, m => m["dependencies"] = new JsonObject { ["market"] = "=2.3.2", ["travel"] = "=1.0.1" });
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var second = first == "market" ? "travel" : "market";
        var other = manager.Find(second);
        Assert.Equal(2, manager.Mods.Count);
        var row = manager.Records.Single(r => r.Key == "shop");
        Assert.Equal("market", row.BlockedBy);
        Assert.Contains("market 2.3.1", row.Error);
        Assert.Contains("travel 1.0.0", row.Error);
        void Stage(string id) => Change(id == "market" ? market : travel,
            m => m["version"] = id == "market" ? "2.3.2" : "1.0.1");
        Stage(first);
        if (stagedTogether) Stage(second);
        var partial = manager.ReloadCore(first);
        Assert.True(partial.Ok, partial.Message);
        Assert.Equal([first], partial.Affected);
        Assert.Same(other, manager.Find(second));
        Assert.Null(manager.Find("shop"));
        row = manager.Records.Single(r => r.Key == "shop");
        Assert.Equal(second, row.BlockedBy);
        Assert.DoesNotContain($"needs {first} ", row.Error);
        Assert.Contains($"needs {second} ", row.Error);
        var updated = manager.Find(first);
        if (!stagedTogether) Stage(second);
        var complete = manager.ReloadCore(second);
        Assert.True(complete.Ok, complete.Message);
        Assert.Equal([second, "shop"], complete.Affected);
        Assert.Same(updated, manager.Find(first));
        Assert.True(manager.Find("shop")!.Library!.Ready);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.Single(host.Lines, line => line.Contains("Shop quote = 100 gold"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingProviderUpdateKeepsTheConsumerThroughSetupAndRecovery(bool rollback)
    {
        var market = Sample("Market", true);
        Sample("Ledger", true);
        Sample("Shop", true);
        var last = Sample("LateFailure", true);
        var travel = Sample("Travel", true);
        Change(travel, m => m["dependencies"] = new JsonObject { ["market"] = "=2.3.2" });
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.Equal("market", manager.Records.Single(r => r.Key == "travel").BlockedBy);
        Change(market, m => m["version"] = "2.3.2");
        if (rollback) Change(last, m => m["version"] = "1.0.1");
        var attempts = new List<(bool Ok, string Reason)>();
        host.OnLine = text =>
        {
            if (!text.Contains("mod market 2.3.") || !text.Contains(" loaded in ")) return;
            var ok = manager.TryLoad(travel, out var error);
            attempts.Add((ok, error));
        };
        ModOperationResult result;
        try { result = manager.ReloadCore("market"); }
        finally { host.OnLine = null; }
        Assert.Equal(!rollback, result.Ok);
        Assert.Equal(rollback ? 2 : 1, attempts.Count);
        Assert.All(attempts, attempt =>
        {
            Assert.False(attempt.Ok);
            Assert.Contains("travel 1.0.0", attempt.Reason);
            Assert.Contains("market 2.3.2", attempt.Reason);
        });
        Assert.Equal(!rollback, manager.Find("travel") is not null);
        Assert.Equal(rollback ? "2.3.1" : "2.3.2", manager.Find("market")!.Manifest.Version);
        Change(travel, m => m.Remove("dependencies"));
        Assert.True(manager.Reload("travel", out var why), why);
        Assert.True(manager.Find("travel")!.Library!.Ready);
    }

    [Theory]
    [InlineData("load")]
    [InlineData("reload")]
    [InlineData("other path")]
    [InlineData("changed id")]
    [InlineData("shutdown")]
    [InlineData("no competing load")]
    public void PendingProviderUpdateKeepsItsWaitingConsumerUntilTheCallbackReturns(string scenario)
    {
        var market = Sample("Market", true);
        Sample("Ledger", true);
        var travel = Sample("Travel", true);
        Change(travel, m => m["dependencies"] = new JsonObject
        {
            ["market"] = "=2.3.2",
            ["hello"] = new JsonObject { ["version"] = "*", ["optional"] = true },
        });
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var row = manager.Records.Single(r => r.Key == "travel");
        Assert.Equal("market", row.BlockedBy);
        var approved = ModCandidate.Read(travel).Package!.Hash;
        var events = new List<ModReloadedEvent>();
        using var listener = Events.On<ModReloadedEvent>(events.Add);
        Change(market, m => m["version"] = "2.3.2");
        ModOperationResult? request = null;
        manager.Find("ledger")!.ModContext.Tick.Pre += (in TickInfo _) => request = manager.ReloadCore("market");
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(request?.Ok, request?.Message ?? host.Dump());
        Assert.Empty(events);
        Assert.Null(manager.Find("travel"));

        if (scenario == "shutdown")
        {
            manager.UnloadAll("shutdown");
            Assert.Empty(manager.Mods);
            Assert.Empty(events);
            return;
        }

        var unload = manager.Execute(ModOperation.Unload, "ledger");
        Assert.False(unload.Ok);
        Assert.Contains("pending update", unload.Message);

        if (scenario != "no competing load")
        {
            // The new file can start independently. It must not occupy the
            // approved id or replace the recorded blocker during the drain.
            var competing = scenario == "other path" ? Sample("Travel", true, "other") : travel;
            Change(competing, m =>
            {
                m.Remove("dependencies");
                m["version"] = "1.0.1";
                if (scenario != "changed id") return;
                m["id"] = "new-travel";
                m.Remove("entryAssembly");
                m.Remove("libraries");
            });
            string reason;
            var started = scenario == "reload" ? manager.Reload("travel", out reason) : manager.TryLoad(competing, out reason);
            Assert.False(started, reason);
            Assert.Contains("Unavailable", reason);
            Assert.Contains("travel 1.0.0", reason);
            Assert.Contains("market 2.3.2", reason);
            Assert.Empty(events);
            Assert.Null(manager.Find("travel"));
            Assert.Null(manager.Find("new-travel"));
            Assert.Equal("market", manager.Records.Single(r => r.Key == "travel").BlockedBy);
        }
        // Hello would usually retry its failed dependents. Travel is already
        // in the Market update, so this load must leave its row intact.
        Assert.True(manager.TryLoad(InstallHello(), out var error, out var loaded), error);
        Assert.Equal(["hello"], loaded);
        var hello = manager.Find("hello");
        Assert.Null(manager.Find("travel"));
        Assert.Null(manager.Find("new-travel"));
        Assert.Equal("market", manager.Records.Single(r => r.Key == "travel").BlockedBy);
        manager.Pre(Tick(2), []);
        Assert.True(Assert.Single(events).Ok, host.Dump());
        Assert.Same(hello, manager.Find("hello"));
        Assert.Equal(approved, manager.Find("travel")!.PackageHash);
        Assert.Equal("2.3.2", manager.Find("market")!.Manifest.Version);
        Assert.True(manager.Execute(ModOperation.Unload, "ledger").Ok);
        Assert.Null(manager.Find("ledger"));
        if (scenario is "load" or "reload")
        {
            Assert.True(manager.Reload("travel", out var why), why);
            Assert.Equal("1.0.1", manager.Find("travel")!.Manifest.Version);
        }
    }

    [Fact]
    public void UpdatingAProviderCannotStageAWaitingConsumerFromAFolder()
    {
        var market = Sample("Market", true);
        var manifest = Path.Combine(Sample("Shop", false), Manifest.FileName);
        var shop = JsonNode.Parse(File.ReadAllText(manifest))!;
        shop["dependencies"]!["market"] = "=2.3.2";
        File.WriteAllText(manifest, shop.ToJsonString());
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var original = Assert.Single(manager.Mods);
        Assert.Equal("market", manager.Records.Single(r => r.Key == "shop").BlockedBy);
        Change(market, m => m["version"] = "2.3.2");
        Assert.False(manager.Reload("market", out var why));
        Assert.Contains("RestartRequired", why);
        Assert.Contains("shop", why);
        Assert.Empty(host.Revoked);
        Assert.Same(original, Assert.Single(manager.Mods));
    }

    [Fact]
    public void UpdatingAProviderAfterACallbackUsesTheApprovedConsumerBytes()
    {
        var market = Sample("Market", true);
        Sample("Ledger", true);
        var shop = Sample("Shop", true);
        Change(shop, m => m["dependencies"]!["market"] = "=2.3.2");
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var old = manager.Find("market");
        var events = new List<ModReloadedEvent>();
        using var listener = Events.On<ModReloadedEvent>(events.Add);
        var approved = ModCandidate.Read(shop);
        ModOperationResult? request = null;
        Change(market, m => m["version"] = "2.3.2");
        manager.Find("ledger")!.ModContext.Tick.Pre += (in TickInfo _) => request = manager.ReloadCore("market");
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(request?.Ok, request?.Message ?? host.Dump());
        Assert.Empty(events);
        Assert.Same(old, manager.Find("market"));
        Assert.Null(manager.Find("shop"));
        Change(shop, m => m["version"] = "9.0.0");
        manager.Pre(Tick(2), []);
        Assert.Equal("2.3.2", manager.Find("market")!.Manifest.Version);
        Assert.Equal(approved.Manifest!.Version, manager.Find("shop")!.Manifest.Version);
        Assert.Equal(approved.Package!.Hash, manager.Find("shop")!.PackageHash);
        Assert.Equal(["ledger", "shop"], Assert.Single(events).Cascade.Order());
        Assert.Single(host.Lines, line => line.Contains("Shop quote = 100 gold"));
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("different reason")]
    [InlineData("unloaded")]
    public void UpdatingAProviderDoesNotStartAnUnrelatedCopyOrAChangedRefusal(string scenario)
    {
        var market = Sample("Market", true);
        var shop = Sample("Shop", true);
        if (scenario == "different reason") Change(shop, m => m["dependencies"]!["absent"] = "*");
        if (scenario == "moved") Change(shop, m => m["dependencies"]!["market"] = "=2.3.2");
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        if (scenario == "unloaded") Assert.True(manager.Execute(ModOperation.Unload, "shop").Ok);
        Assert.Null(manager.Find("shop"));

        if (scenario == "moved") File.Move(shop, Path.Combine(ModsDir, "replacement.kiln"));
        else Change(shop, m => m["dependencies"] = new JsonObject { ["market"] = "=2.3.2" });
        Change(market, m => m["version"] = "2.3.2");
        var result = manager.ReloadCore("market");
        Assert.True(result.Ok, result.Message);
        Assert.Equal(["market"], result.Affected);
        Assert.Equal("market", Assert.Single(manager.Mods).Id);
        Assert.Null(manager.Find("shop"));
    }

    [Theory]
    [InlineData("eligible")]
    [InlineData("blocked")]
    [InlineData("late-failure")]
    public void UpdatingAProviderRetriesOnlyConsumersFreedByTheActualUpdate(string scenario)
    {
        var market = Sample("Market", true);
        Sample("Ledger", true);
        var shop = Sample("Shop", true);
        var travel = Sample("Travel", true);
        Change(shop, m => m["dependencies"]!["market"] = scenario == "blocked" ? "=2.3.3" : "=2.3.2");
        Change(travel, m => m["dependencies"] = new JsonObject { ["shop"] = "^1" });
        var last = scenario == "late-failure" ? Sample("LateFailure", true) : null;
        if (last != null) Change(last, m => m["version"] = "1.0.1");

        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.Equal(["market", "ledger"], manager.Mods.Select(m => m.Id));
        Assert.Equal("market", manager.Records.Single(r => r.Key == "shop").BlockedBy);
        Assert.Equal("shop", manager.Records.Single(r => r.Key == "travel").BlockedBy);
        var before = manager.Mods.ToDictionary(m => m.Id, m => (m.Owner, m.PackageHash));
        // A new file is part of compatibility preview but never requested a retry.
        Sample("Guild", true);
        Change(market, m => m["version"] = "2.3.2");
        var events = new List<ModReloadedEvent>();
        using var listener = Events.On<ModReloadedEvent>(events.Add);
        var result = manager.ReloadCore("market");
        Assert.Equal(scenario != "late-failure", result.Ok);
        Assert.Null(manager.Find("guild"));
        Assert.All(manager.Mods, m => Assert.True(m.Library!.Ready && m.Faults == 0));
        Assert.Equal(scenario == "late-failure" ? "2.3.1" : "2.3.2", manager.Find("market")!.Manifest.Version);
        var outcome = Assert.Single(events);
        Assert.Equal(result.Ok, outcome.Ok);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        if (scenario == "eligible")
        {
            Assert.Equal(["ledger", "market", "shop", "travel"], manager.Mods.Select(m => m.Id).Order());
            Assert.Equal(["ledger", "market", "shop", "travel"], result.Affected.Order());
            Assert.Equal(["ledger", "shop", "travel"], outcome.Cascade.Order());
            Assert.Single(host.Lines, line => line.Contains("Shop quote = 100 gold"));
            Assert.Single(host.Lines, line => line.Contains("Ledger saw 100 gold"));
        }
        else
        {
            Assert.Equal(["market", "ledger"], manager.Mods.Select(m => m.Id));
            Assert.False(host.Has("Shop quote ="), host.Dump());
            if (scenario == "late-failure")
            {
                Assert.Contains("restored", result.Message);
                Assert.Contains("late-failure 1.0.1", result.Message);
                Assert.DoesNotContain("fixture-private-user-data", result.Message);
                Assert.DoesNotContain("fixture-private-user-data", host.Dump());
                foreach (var mod in manager.Mods)
                {
                    Assert.NotEqual(before[mod.Id].Owner, mod.Owner);
                    Assert.Equal(before[mod.Id].PackageHash, mod.PackageHash);
                }
                Assert.Equal("market", manager.Records.Single(r => r.Key == "shop").BlockedBy);
                Assert.Equal("shop", manager.Records.Single(r => r.Key == "travel").BlockedBy);
                Change(last!, m => m["version"] = "1.0.0");
                Assert.True(manager.Reload("market", out var why), why);
                manager.Pre(Tick(2), []);
                Assert.Single(host.Lines, line => line.Contains("Shop quote = 100 gold"));
                Assert.Single(host.Lines, line => line.Contains("Final participant observed 100"));
                Assert.Equal(5, manager.Mods.Count);
                Assert.Null(manager.Find("guild"));
            }
        }
    }
}
