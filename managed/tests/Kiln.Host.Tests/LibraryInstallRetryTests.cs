// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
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
