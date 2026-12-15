// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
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
