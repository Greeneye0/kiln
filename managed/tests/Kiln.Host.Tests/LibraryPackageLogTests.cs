// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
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
