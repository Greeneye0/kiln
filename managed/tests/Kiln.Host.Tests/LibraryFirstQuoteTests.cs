// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.IO.Compression;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstQuoteWithdrawsOncePerLoadAndLeavesBothOtherListenersInOrder(bool packed)
    {
        foreach (var name in new[] { "FirstQuote", "Shop", "Market", "Ledger", "Guild", "Loyalty" })
        {
            var folder = Install(name, name.ToLowerInvariant());
            if (!packed) continue;
            ZipFile.CreateFromDirectory(folder, folder + ".kiln");
            Directory.Delete(folder, recursive: true);
        }
        var file = Path.Combine(LogsDir, "mods.json");
        var host = new FakeHost();
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        Assert.True(manager.Mods.Count == 6, host.Dump());
        var market = manager.Find("market")!;
        var owner = manager.Find("firstquote")!;
        var notices = market.Library!.Members["market:api.quoted"];
        static string[] Names(LibraryRuntime.Member source) => source.Chain.Select(link => link.User.Id).ToArray();
        Assert.Equal(["firstquote", "guild", "ledger"], Names(notices));
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");

        for (ulong step = 1; step <= 3; step++) manager.Pre(Tick(step), []);
        Assert.Single(host.Lines, line => line.Contains("First quote = 85 gold"));
        Assert.Equal(["guild", "ledger"], Names(notices));
        Assert.All(notices.Chain, link => Assert.Equal(3, link.Calls));
        Assert.Empty(owner.Library!.Rights);
        var withdrawn = Report(file, "firstquote", "market:api.quoted");
        Assert.Equal("Unbound", withdrawn.GetProperty("status").GetString());
        Assert.DoesNotContain("reload", withdrawn.GetProperty("remedy").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(host.Lines, line => line.Contains("Warn: libraries: firstquote"));
        if (packed)
        {
            Assert.True(manager.Reload("firstquote", out var why), why);
            Assert.Same(market, manager.Find("market"));
            Assert.NotSame(owner, manager.Find("firstquote"));
            Assert.Equal(["firstquote", "guild", "ledger"], Names(notices));
            manager.Pre(Tick(4), []);
            manager.Pre(Tick(5), []);
            Assert.Equal(2, host.Lines.Count(line => line.Contains("First quote = 85 gold")));
            Assert.Equal(["guild", "ledger"], Names(notices));
            Assert.All(notices.Chain, link => Assert.Equal(5, link.Calls));
        }
        Assert.True(manager.Execute(ModOperation.Unload, "firstquote").Ok);
        manager.Pre(Tick(6), []);
        Assert.Equal(["guild", "ledger"], Names(notices));
        Assert.All(notices.Chain, link => Assert.Equal(packed ? 6 : 4, link.Calls));
        Assert.All(manager.Mods, mod => Assert.Equal(0, mod.Faults));
        manager.UnloadAll("done");
    }
}
