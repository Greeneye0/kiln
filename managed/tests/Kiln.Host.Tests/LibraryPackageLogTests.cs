// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("optional library:")]
    [InlineData("not loaded:")]
    public void MissingOptionalPackageWarningDoesNotControlLedgerAvailability(string? failAt)
    {
        Sample("Ledger", true);
        Sample("Shop", true);
        Sample("Travel", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        int warnings = 0, errors = 0;
        host.OnLine = text =>
        {
            if (text.Contains("optional library:")) warnings++;
            if (failAt != null && text.Contains(failAt))
            {
                errors++;
                throw new IOException("status sink unavailable");
            }
        };
        try { manager.LoadAll(); }
        finally { host.OnLine = null; }
        Assert.True(warnings > 0, host.Dump());
        Assert.Equal(failAt == null ? 0 : 1, errors);
        var rejected = Assert.Single(manager.Records, r => r.Key == "shop");
        Assert.Equal(ModState.Failed, rejected.State);
        Assert.Contains("market", rejected.Error);
        Assert.Null(manager.Find("shop"));
        Assert.Equal(2, manager.Mods.Count);
        Assert.All(manager.Mods, m => Assert.True(m.Library!.Ready && m.Faults == 0));
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Ledger tick active"), host.Dump());
        Assert.True(host.Has("Ledger works without prices. MissingDependency"), host.Dump());
        Assert.False(host.Has("Ledger saw"), host.Dump());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReloadSuccessLogCannotSuppressTheEventOrRebindTwice(bool fail)
    {
        var market = Sample("Market", true);
        Sample("Shop", true);
        Sample("Ledger", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var before = manager.Mods.Select(m => m.Owner).ToArray();
        var events = new List<ModReloadedEvent>();
        using var observer = Events.On<ModReloadedEvent>(events.Add);
        int outcomes = 0;
        host.OnLine = text =>
        {
            if (!text.Contains("reloaded market 2.3.2 with one library activation")) return;
            outcomes++;
            if (fail) throw new IOException("status sink unavailable");
        };
        Change(market, m => m["version"] = "2.3.2");
        try { Assert.True(manager.Reload("market", out var why), why); }
        finally { host.OnLine = null; }
        Assert.Equal(1, outcomes);
        Assert.Equal(3, manager.Mods.Count);
        Assert.All(manager.Mods, m => Assert.DoesNotContain(m.Owner, before));
        Assert.All(before, owner => Assert.Equal(1, host.Revoked.Count(id => id == owner)));
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        var result = Assert.Single(events);
        Assert.Equal(("market", "2.3.2", true), (result.Id, result.Version, result.Ok));
        Assert.Single(host.Lines, line => line.Contains("Ledger saw 100 gold"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mod market 2.3.1 loaded in")]
    [InlineData("mod firstquote: its unload waits")]
    [InlineData("mod firstquote: what its unload waited for is over")]
    [InlineData("mod firstquote unloaded")]
    public void PackageLifecycleLogsCannotStrandSetupOrAnInFlightListenerUnload(string? failAt)
    {
        foreach (var name in new[] { "Market", "Guild", "Shop", "Ledger" }) Sample(name, true);
        Install("FirstQuote", "firstquote");
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        int errors = 0, requests = 0;
        bool accepted = false, deferred = false;
        host.OnLine = text =>
        {
            if (text.Contains("First quote = 95 gold"))
            {
                requests++;
                var listener = manager.Find("firstquote")!;
                accepted = manager.Execute(ModOperation.Unload, "firstquote").Ok;
                deferred = ReferenceEquals(listener, manager.Find("firstquote")) && !host.Revoked.Contains(listener.Owner);
            }
            if (failAt != null && errors == 0 && text.Contains(failAt))
            {
                errors++;
                throw new IOException("status sink unavailable");
            }
        };
        try
        {
            manager.LoadAll();
            Assert.Equal(5, manager.Mods.Count);
            Assert.All(manager.Mods, m => Assert.True(m.Library!.Ready));
            var oneShot = manager.Find("firstquote")!;
            manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
            manager.Pre(Tick(1), []);
            Assert.True(accepted && deferred, host.Dump());
            Assert.True(oneShot.Library!.Closing);
            Assert.Empty(oneShot.Library.Rights);
            Assert.Equal(0, oneShot.Faults);
            manager.Pre(Tick(2), []);
            Assert.Null(manager.Find("firstquote"));
            Assert.Equal(1, host.Revoked.Count(id => id == oneShot.Owner));
        }
        finally { host.OnLine = null; }

        Assert.Equal(failAt == null ? 0 : 1, errors);
        Assert.Equal(1, requests);
        var notices = manager.Find("market")!.Library!.Members["market:api.quoted"];
        Assert.Equal([("guild", 2L), ("ledger", 2L)], notices.Chain.Select(l => (l.User.Id, l.Calls)));
        Assert.True(host.Has("Shop quote = 95 gold"), host.Dump());
        Assert.All(manager.Mods, m => Assert.True(m.Library!.Ready && m.Faults == 0));
    }
}
