// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData("both", null)]
    [InlineData("server", "mod")]
    [InlineData("server", "kiln")]
    public void UpdatingAProviderCannotStageAWaitingConsumerThatRequiresClients(string side, string? clients)
    {
        var market = Sample("Market", true);
        var shop = Sample("Shop", true);
        Change(shop, m =>
        {
            m["side"] = side;
            if (clients is not null) m["clients"] = clients;
            m["dependencies"]!["market"] = "=2.3.2";
        });
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var running = Assert.Single(manager.Mods);
        Assert.Equal("market", manager.Records.Single(r => r.Key == "shop").BlockedBy);
        Change(market, m => m["version"] = "2.3.2");
        Assert.False(manager.Reload("market", out var why));
        Assert.Contains("RestartRequired", why);
        Assert.Contains("shop", why);
        Assert.Empty(host.Revoked);
        Assert.Same(running, Assert.Single(manager.Mods));
        Assert.True(running.Library!.Ready);
    }

    [Theory]
    [InlineData("server", "server", false)]
    [InlineData("both", "both", false)]
    [InlineData("server", "both", false)]
    [InlineData("both", "server", false)]
    [InlineData("server", "server", true)]
    [InlineData("both", "both", true)]
    [InlineData("server", "both", true)]
    [InlineData("both", "server", true)]
    public void RetryingAConsumerKeepsTheOriginallySelectedSide(string original, string current, bool update)
    {
        var market = update ? Sample("Market", true) : null;
        var shop = Sample("Shop", true);
        Change(shop, m =>
        {
            m["side"] = original;
            // Both-side packages default to requiring the mod on clients.
            // Keep this case about side selection in a local-only package.
            m["clients"] = "none";
            m["dependencies"]!["market"] = "=2.3.2";
        });
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.Equal("market", manager.Records.Single(r => r.Key == "shop").BlockedBy);
        Change(shop, m => m["side"] = current);
        market ??= Sample("Market", true);
        Change(market, m => m["version"] = "2.3.2");
        string why;
        bool ok = update ? manager.Reload("market", out why) : manager.TryLoad(market, out why);
        Assert.True(ok, why);
        Assert.Equal("2.3.2", manager.Find("market")!.Manifest.Version);
        Assert.Equal(original == current, manager.Find("shop") is not null);
        if (current != original)
        {
            var notice = Assert.Single(host.Lines, line => line.Contains("Skipped automatic retry of shop 1.0.0"));
            Assert.Contains("market 2.3.2", notice);
            Assert.Contains($"side changed from {original} to {current}", notice, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(ModsDir, notice);
            Assert.Contains("explicitly", notice);
            Assert.True(manager.TryLoad(shop, out var requested), requested);
        }
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.Single(host.Lines, line => line.Contains("Shop quote = 100 gold"));
    }

    [Theory]
    [InlineData("market")]
    [InlineData("travel")]
    public void InstallingAProviderRemovesOnlyItsOwnMissingRequirementFromTheReport(string first)
    {
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var shop = Sample("Shop", true);
        Change(shop, m => m["dependencies"]!["travel"] = "^1");
        Assert.False(manager.TryLoad(shop, out var error));
        Assert.Contains("missing dependency market", error);
        Assert.Contains("missing dependency travel", error);
        var second = first == "market" ? "travel" : "market";
        string Add(string id) => Sample(id == "market" ? "Market" : "Travel", true);
        Assert.True(manager.TryLoad(Add(first), out var why), why);
        Assert.Null(manager.Find("shop"));
        var waiting = manager.Records.Single(r => r.Key == "shop");
        Assert.Equal(second, waiting.BlockedBy);
        Assert.Contains($"missing dependency {second}", waiting.Error);
        Assert.DoesNotContain($"missing dependency {first}", waiting.Error);
        Assert.True(manager.TryLoad(Add(second), out var done), done);
        Assert.True(manager.Find("shop")!.Library!.Ready);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.Single(host.Lines, line => line.Contains("Shop quote = 100 gold"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AWaitingConsumerChangingWhetherItRequiresTheProviderNeedsAnExplicitRequest(bool oldOptional, bool newOptional)
    {
        var market = Sample("Market", true);
        var travel = Sample("Travel", true);
        void RequireMarket(bool optional) => Change(travel, m => m["dependencies"] = new JsonObject
        {
            ["market"] = new JsonObject { ["version"] = "=2.3.2", ["optional"] = optional },
        });
        RequireMarket(oldOptional);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.Equal("market", manager.Records.Single(r => r.Key == "travel").BlockedBy);
        RequireMarket(newOptional);
        Change(market, m => m["version"] = "2.3.2");
        Assert.True(manager.Reload("market", out var why), why);
        Assert.Equal(oldOptional == newOptional, manager.Find("travel") is not null);
        if (oldOptional != newOptional) Assert.True(manager.TryLoad(travel, out var requested), requested);
        Assert.True(manager.Find("travel")!.Library!.Ready);
    }

    [Theory]
    [InlineData("folder wins", false)]
    [InlineData("earlier archive", false)]
    [InlineData("later archive", true)]
    [InlineData("earlier incompatible", true)]
    [InlineData("disabled folder", false)]
    [InlineData("enabled folder", true)]
    public void InstallingAProviderHonorsWhichConsumerIsStillSelected(string scenario, bool retry)
    {
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var shop = Sample("Shop", !scenario.EndsWith("folder", StringComparison.Ordinal), "mid");
        Assert.False(manager.TryLoad(shop, out _));
        Assert.Equal("market", manager.Records.Single(r => r.Key == "shop").BlockedBy);
        switch (scenario)
        {
            case "folder wins": Sample("Shop", false, "override"); break;
            case "earlier archive": Sample("Shop", true, "aaa"); break;
            case "later archive": Sample("Shop", true, "zzz"); break;
            case "earlier incompatible":
                Change(Sample("Shop", true, "aaa"), m => m["apiVersion"] = "=99.0.0");
                break;
            case "disabled folder": File.WriteAllText(Path.Combine(shop, ".disabled"), ""); break;
        }
        if (scenario == "disabled folder")
            host.OnLine = text =>
            {
                if (text.Contains("Skipped automatic retry")) throw new InvalidOperationException("logging unavailable");
            };
        Assert.True(manager.TryLoad(Sample("Market", true), out var why, out var loaded), why);
        Assert.Equal(retry ? ["market", "shop"] : ["market"], loaded);
        Assert.Equal(retry ? shop : null, manager.Find("shop")?.Directory);
        var notices = host.Lines.Where(line => line.Contains("Skipped automatic retry of shop 1.0.0")).ToArray();
        if (retry) Assert.Empty(notices);
        else
        {
            var notice = Assert.Single(notices);
            Assert.Contains("market 2.3.1", notice);
            Assert.Contains("explicitly", notice);
            Assert.DoesNotContain(ModsDir, notice);
        }
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.Equal(retry, host.Has("Shop quote = 100 gold"));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("missing parent")]
    [InlineData("optional child")]
    public void InstallingAProviderRetriesAnUnbrokenChainInDependencyOrder(string scenario)
    {
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        // Record the child before its parent, in the opposite order to
        // activation. A rejected parent cannot introduce another retry.
        var travel = Sample("Travel", true);
        Change(travel, m => m["dependencies"] = new JsonObject { ["shop"] = "*" });
        Assert.False(manager.TryLoad(travel, out _));
        var shop = Sample("Shop", true);
        Assert.False(manager.TryLoad(shop, out _));
        Assert.Equal("shop", manager.Records.Single(r => r.Key == "travel").BlockedBy);
        Assert.Equal("market", manager.Records.Single(r => r.Key == "shop").BlockedBy);
        if (scenario == "missing parent") File.Delete(shop);
        if (scenario == "optional child")
            Change(travel, m => m["dependencies"]!["shop"] = new JsonObject { ["version"] = "*", ["optional"] = true });
        Assert.True(manager.TryLoad(Sample("Market", true), out var why, out var loaded), why);
        if (scenario == "same") Assert.Equal(["market", "shop", "travel"], loaded);
        else if (scenario == "missing parent") Assert.Equal(["market"], loaded);
        else
        {
            Assert.Equal(["market", "shop"], loaded);
            Assert.True(manager.TryLoad(travel, out var explicitLoad), explicitLoad);
            Assert.True(manager.Find("travel")!.Library!.Ready);
        }
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.Equal(scenario != "missing parent", host.Has("Shop quote = 100 gold"));
        Assert.All(manager.Mods, m => Assert.Equal(0, m.Faults));
    }

    [Theory]
    [InlineData("same", false)]
    [InlineData("same", true)]
    [InlineData("new id", false)]
    [InlineData("new id", true)]
    [InlineData("other blocker", false)]
    [InlineData("other blocker", true)]
    [InlineData("removed requirement", false)]
    [InlineData("removed requirement", true)]
    [InlineData("missing file", false)]
    [InlineData("missing file", true)]
    public void InstallingAProviderRetriesTheWaitingPackageOnly(string scenario, bool returning)
    {
        var market = returning ? Sample("Market", true) : null;
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        if (returning) Assert.True(manager.Execute(ModOperation.Unload, "market").Ok);
        var travel = Sample("Travel", true);
        Change(travel, m =>
        {
            m["dependencies"] = scenario == "other blocker" ? new JsonObject
            {
                ["market"] = new JsonObject { ["version"] = "*", ["optional"] = true },
                ["absent"] = "*",
            } : new JsonObject { ["market"] = "*" };
        });
        Assert.False(manager.TryLoad(travel, out _));
        var prior = manager.Records.Single(r => r.Key == "travel");
        var blocker = scenario == "other blocker" ? "absent" : "market";
        Assert.Equal(blocker, prior.BlockedBy);
        var reason = prior.Error;
        switch (scenario)
        {
            case "new id": File.Move(Sample("Guild", true), travel, overwrite: true); break;
            case "other blocker": Change(travel, m => m["dependencies"]!.AsObject().Remove("absent")); break;
            case "removed requirement": Change(travel, m => m.Remove("dependencies")); break;
            case "missing file": File.Delete(travel); break;
        }
        if (market is null)
            Assert.True(manager.TryLoad(Sample("Market", true), out var why), why);
        else
            Assert.True(manager.Reload("market", out var reloaded), reloaded);
        Assert.True(manager.Find("market")!.Library!.Ready);
        Assert.Null(manager.Find("guild"));
        if (scenario == "same")
        {
            Assert.True(manager.Find("travel")!.Library!.Ready);
            Assert.Equal(2, manager.Mods.Count);
        }
        else
        {
            Assert.Equal("market", Assert.Single(manager.Mods).Id);
            var waiting = manager.Records.Single(r => r.Key == "travel");
            Assert.Equal(ModState.Failed, waiting.State);
            Assert.Equal(blocker, waiting.BlockedBy);
            Assert.Equal(reason, waiting.Error);
            if (scenario == "missing file") return;
            Assert.True(manager.TryLoad(travel, out var requested), requested);
            Assert.True(manager.Find(scenario == "new id" ? "guild" : "travel")!.Library!.Ready);
        }
    }
}
