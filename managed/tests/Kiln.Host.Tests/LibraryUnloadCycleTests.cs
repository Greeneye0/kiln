// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    private sealed record RetiredEvidence(WeakReference[] Collectibles, LibraryReport Report,
        LibraryBinding<(string, long), long> Quote, LibrarySubscription Listener);

    [Fact]
    public void ASurvivingOptionalConsumerNeitherPinsNorSilentlyFollowsItsUnloadedProvider()
    {
        var market = Sample("Market", true);
        Sample("Ledger", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        var ledger = manager.Find("ledger")!;
        var (old, retired) = StopOptionalProvider(manager);
        Assert.Same(ledger, Assert.Single(manager.Mods));
        Assert.True(ledger.Library!.Ready);
        Assert.Empty(ledger.Library.Rights);
        Assert.True(manager.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
        Assert.All(retired, reference => Assert.False(reference.IsAlive));

        Assert.True(manager.TryLoad(market, out var why), why);
        Assert.True(manager.TryLoad(Sample("Guild", true), out why), why);
        Assert.True(manager.TryLoad(Sample("Shop", true), out why), why);
        var current = manager.Find("market")!.Library!.Members["market:api.quoted"];
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Ledger tick active"), host.Dump());
        Assert.False(host.Has("Ledger saw"), host.Dump());
        Assert.Equal("guild", Assert.Single(current.Chain).User.Id);
        Assert.Same(ledger, manager.Find("ledger"));

        Assert.True(manager.Reload("ledger", out why), why);
        Assert.NotSame(ledger, manager.Find("ledger"));
        old.Dispose();
        old.Dispose();
        Assert.Equal(LibrarySubscriptionState.Stale, old.Readiness.State);
        manager.Pre(Tick(2), []);
        Assert.Single(host.Lines, line => line.Contains("Ledger saw 95 gold"));
        Assert.Equal([("guild", 2L), ("ledger", 1L)], current.Chain.Select(link => (link.User.Id, link.Calls)));
        Assert.All(manager.Mods, mod => Assert.Equal(0, mod.Faults));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (LibrarySubscription, WeakReference[]) StopOptionalProvider(ModManager manager)
    {
        var provider = manager.Find("market")!;
        var registration = Assert.Single(manager.Find("ledger")!.Library!.Rights.OfType<ILibraryRegistration>());
        var handle = new LibrarySubscription(registration);
        Assert.Equal(LibraryStatus.Success, handle.Status);
        WeakReference[] retired = [new(provider.Context), new(provider.Library), new(provider.Instance), new(registration)];
        var result = manager.Execute(ModOperation.Unload, "market");
        Assert.True(result.Ok, result.Message);
        Assert.Equal(LibraryStatus.StaleGeneration, handle.Status);
        return (handle, retired);
    }

    [Fact]
    public void OneHundredPackedGenerationsReleaseOwnersRightsAndCollectibleCode()
    {
        foreach (var name in new[] { "Market", "Shop", "Guild", "Loyalty", "Ledger" }) Sample(name, true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.PreparePackageFiles();
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "unload-fixture");
        var history = new List<RetiredEvidence>();
        Assert.Equal(5, host.OwnerIds.Count);
        for (var i = 1; i <= 100; ++i)
        {
            history.Add(VisitAndReplace(manager, host, i));
            Assert.Equal((i + 1) * 5, host.OwnerIds.Count);
            Assert.Equal(i * 5, host.Revoked.Count);
            if (i % 10 != 0) continue;
            // Keep every issued diagnostic and handle alive while forcing collection
            // outside the invocation and reload stacks. Include real listener owners.
            Assert.True(manager.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
            Assert.All(history.TakeLast(10), CheckRetired);
        }

        Assert.Equal(100, history.Select(row => row.Report.Generation).Distinct().Count());
        Assert.Equal(100, host.Lines.Count(line => line.Contains("Shop quote = 85 gold")));
        Assert.Equal(100, host.Lines.Count(line => line.Contains("Guild saw 85 gold")));
        Assert.Equal(100, host.Lines.Count(line => line.Contains("Ledger saw 85 gold")));
        manager.UnloadAll("done");
        Assert.Empty(manager.Mods);
        Assert.Equal(host.OwnerIds.Keys.Order(), host.Revoked.Order());
        Assert.True(manager.CollectAndCountLeaks(out var survivors) == 0, string.Join(", ", survivors));
        Assert.All(history, CheckRetired);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static RetiredEvidence VisitAndReplace(ModManager manager, FakeHost host, int step)
    {
        manager.Pre(Tick((ulong)step), []);
        Assert.Equal(5, manager.Mods.Count);
        var market = manager.Find("market")!;
        var shop = manager.Find("shop")!.Library!;
        var ledger = manager.Find("ledger")!.Library!;
        var runtime = market.Library!.Runtime;
        var report = LibraryRuntime.Reports(runtime, manager.Records.ToList(),
            LibraryManifest.FixtureApi, "fixture", ManifestSide.Server)[market.Directory];
        Assert.Equal(market.Library.Generation, report.Generation);
        Assert.Equal(1, report.Members.Single(row => row.Id == "market:api.quote").Calls);
        Assert.Equal(["loyalty", "guild"],
            report.Members.Single(row => row.Id == "market:api.discount").Order.Select(link => link.Owner));
        Assert.Equal(2, report.Members.Single(row => row.Id == "market:api.quoted").Order.Length);
        var invocation = Assert.Single(shop.Rights.OfType<ILibraryInvocation<(string, long), long>>());
        var listener = Assert.Single(ledger.Rights.OfType<ILibraryRegistration>());
        var owners = manager.Mods.ToArray();
        var saved = new RetiredEvidence(owners.SelectMany(m => new[] {
            new WeakReference(m.Context), new WeakReference(m.Instance), new WeakReference(m.Library)
        }).ToArray(), report, new(new LibraryToken<(string, long), long>(invocation)), new(listener));
        Assert.Equal(LibraryStatus.Success, saved.Quote.Status);
        Assert.True(manager.Reload("market", out var why), why);
        foreach (var previous in owners)
        {
            Assert.Contains(previous.Owner, host.Revoked);
            Assert.True(previous.Library!.Closing);
            Assert.Empty(previous.Library.Rights);
            Assert.Empty(previous.Library.Members);
            Assert.NotEqual(previous.Owner, manager.Find(previous.Id)!.Owner);
        }
        Assert.Equal(LibraryStatus.StaleGeneration, saved.Quote.Status);
        return saved;
    }

    private static void CheckRetired(RetiredEvidence retired)
    {
        Assert.All(retired.Collectibles, reference => Assert.False(reference.IsAlive));
        Assert.Equal(LibraryStatus.StaleGeneration, retired.Quote.Status);
        Assert.Equal(LibraryStatus.StaleGeneration, retired.Quote.TryCall(default, ("market:gold", 1)).Status);
        Assert.Equal(LibraryStatus.StaleGeneration, retired.Listener.Status);
        retired.Listener.Dispose();
    }

    [Fact]
    public void LeakDetectorIdentifiesAnEscapedProviderCallbackAndClearsAfterRelease()
    {
        Sample("Market", true);
        Sample("Shop", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        KeepCallbackAcrossReload(manager);
        Assert.True(manager.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Delegate LiveQuote(ModManager manager) =>
        ((LibraryRuntime.Member<(string, long), long>)manager.Find("market")!.Library!.Members["market:api.quote"]).Call!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void KeepCallbackAcrossReload(ModManager manager)
    {
        // Control for false greens. Only this delegate crosses the reload.
        var retained = LiveQuote(manager);
        Assert.True(manager.Reload("market", out var why), why);
        Assert.True(manager.CollectAndCountLeaks(out var leaked) > 0);
        Assert.Contains("market", leaked);
        GC.KeepAlive(retained);
    }
}
