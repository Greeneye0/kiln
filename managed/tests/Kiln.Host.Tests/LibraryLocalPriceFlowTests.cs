// SPDX-License-Identifier: MIT
#if KILN_LOCAL_RELOAD_FIXTURE
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Fact]
    public void WarmInstalledPricePackagesDeliverAnOrderedQuoteEveryTickWithoutAllocating()
    {
        var packages = Environment.GetEnvironmentVariable("KILN_LOCAL_RELOAD_PACKAGES")!;
        foreach (var id in new[] { "market", "shop", "loyalty", "guild", "ledger" })
            File.Copy(Assert.Single(Directory.GetFiles(packages, id + "-*.kiln")), Path.Combine(ModsDir, id + ".kiln"));

        var previous = ServiceTick.HostDriven;
        ServiceTick.HostDriven = true;
        try
        {
            var host = new FakeHost();
            using var manager = NewManager(host, new ModManagerOptions
            {
                Side = ManifestSide.Server,
                Libraries = LibraryInstallation.Select(HostConfig.Default with { CommunityLibraries = true }),
                Probation = new StagedProbation(Path.Combine(Root, "staged"), ModsDir, host.Log),
            });
            manager.LoadAll();
            Assert.True(manager.Mods.Count == 5, host.Dump());
            manager.LibraryWorldChanged(LibraryRole.Authority, 1, "world");
            var market = manager.Find("market")!.Library!;
            var quote = market.Members["market:api.quote"];
            var discount = market.Members["market:api.discount"];
            var notice = market.Members["market:api.quoted"];
            Assert.Equal(["loyalty", "guild"], discount.Chain.Select(listener => listener.User.Id));
            Assert.Equal(["guild", "ledger"], notice.Chain.Select(listener => listener.User.Id).Order());
            var original = ExecutionContext.Capture();
            long Step(ulong number)
            {
                var tick = Tick(number);
                ServiceTick.Run(in tick);
                long before = GC.GetAllocatedBytesForCurrentThread();
                manager.Pre(tick, []);
                manager.Post(tick);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }

            // Measure real entries and returns between periodic diagnostic writes,
            // including changes of mod ownership and both nested call chains.
            for (ulong i = 1; i <= 1025; i++) Step(i);
            long bytes = 0;
            for (ulong i = 1026; i <= 1041; i++) bytes += Step(i);
            Assert.True(host.Has("Shop quote = 85 gold"), host.Dump());
            Assert.True(host.Has("Ledger saw 85 gold"), host.Dump());
            Assert.True(host.Has("Guild saw 85 gold"), host.Dump());
            foreach (var member in new[] { quote, discount, notice })
            {
                Assert.Equal(1041, member.Calls);
                Assert.Equal(0, member.Refusals);
                Assert.Equal(LibraryStatus.Success, member.LastStatus);
                Assert.All(member.Chain, listener => Assert.Equal(1041, listener.Calls));
            }
            Assert.Equal(0, bytes);
            Assert.Same(original, ExecutionContext.Capture());
        }
        finally { ServiceTick.HostDriven = previous; }
    }
}
#endif
