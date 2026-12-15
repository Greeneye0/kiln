// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryListenerReportTests : LibraryHarness
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADisabledListenerChangesItsReadinessAndNamesTheListenerInItsReason(bool throws)
    {
        Plan(Package("market", "price/modifier"), Package("member", uses: "market:price/modifier"));
        var price = Modifier("market:api.price");
        LibraryModifierSource<int, int> source = default;
        LibrarySubscription? ticket = null;
        Stage("market", api => source = api.Define(price));
        Stage("member", api =>
        {
            ticket = api.Subscribe(price, (_, _, _) => throws
                ? throw new InvalidDataException("private failure") : LibraryChange<int>.Replace(-1));
            api.Subscribe(price, (_, _, amount) => LibraryChange<int>.Replace(amount + 1));
        });
        var pending = ticket!.Readiness;
        Assert.Equal(LibrarySubscriptionState.AcceptedPending, pending.State);
        Publish();
        var ready = ticket.Readiness;
        Assert.Equal(LibrarySubscriptionState.Ready, ready.State);
        Assert.True(ready.Revision > pending.Revision);
        LibraryResult<int> result = default;
        Step("market", api => result = source.Apply(api.World, 1, 3));
        Assert.Equal(4, result.Value);
        var failed = ticket.Readiness;
        Assert.Equal(throws ? LibraryStatus.ProviderFault : LibraryStatus.InvalidResponse, failed.Status);
        Assert.Equal(LibrarySubscriptionState.Disabled, failed.State);
        Assert.True(failed.Revision > ready.Revision);
        Assert.Contains("listener", failed.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private failure", failed.Reason);
        Assert.Equal(failed.Reason, ticket.Reason);
        Step("market", api => result = source.Apply(api.World, 1, 4));
        Assert.Equal(5, result.Value);
        Assert.Equal(failed, ticket.Readiness);
        Assert.Equal("member", Assert.Single(Faults).Owner);
        ticket.Dispose();
        Assert.Equal(LibrarySubscriptionState.Stale, ticket.Readiness.State);
        Assert.True(ticket.Readiness.Revision > failed.Revision);
    }

    private LibraryFact Read(string id = "board")
    {
        var rows = new List<ModRecord>();
        foreach (var name in new[] { "station", "board" })
        {
            var mod = Owner(name).Mod;
            rows.Add(new ModRecord { Key = name, Directory = name, Mod = mod, Manifest = mod.Manifest, State = ModState.Loaded });
        }
        var reports = LibraryRuntime.Reports(Runtime, rows, LibraryManifest.FixtureApi, "test", ManifestSide.Server);
        return Assert.Single(reports[id].Members);
    }

    [Fact]
    public void OnlyAnExplicitWithdrawalFromThisProviderSuppressesTheUnboundWarning()
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var key = Notice("station:api.arrived");
        var prior = Stage("station", api => api.Define(key));
        Stage("board", _ => { });
        Publish();
        Assert.True(Read() is { Status: "Unbound", Warn: true, Withdrawn: false });
        LibrarySubscription? ticket = null;
        Step("board", api => ticket = api.Subscribe(key, _ => { }));
        Assert.True(Read() is { Status: "Ready", Warn: false, Withdrawn: false });
        ticket!.Dispose();
        ticket.Dispose();
        var removed = Read();
        Assert.True(removed is { Status: "Unbound", Warn: false, Withdrawn: true, ExecutionOwner: "board" });
        Assert.Contains("removed its listener", removed.Remedy);
        prior.Close();
        Assert.True(Read() is { Status: "Unavailable", Warn: true, Withdrawn: false });
        Stage("station", api => api.Define(key));
        Publish();
        Assert.True(Read() is { Status: "Unbound", Warn: true, Withdrawn: false });
        ticket.Dispose();
        Assert.True(Read().Warn);
        Step("board", api => ticket = api.Subscribe(key, _ => { }));
        Assert.True(Read() is { Status: "Ready", Warn: false, Withdrawn: false });
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OneBrokenNoticeIsReportedAlongsideTheLiveListenerInEitherOrder(bool brokenFirst)
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var key = Notice("station:api.arrived");
        LibraryNoticeSource<int> send = default;
        LibrarySubscription? failed = null, healthy = null;
        int delivered = 0;
        Stage("station", api => send = api.Define(key));
        Stage("board", api =>
        {
            void AddBroken() => failed = api.Subscribe(key, _ => throw new InvalidOperationException());
            void AddHealthy() => healthy = api.Subscribe(key, _ => delivered++);
            if (brokenFirst) { AddBroken(); AddHealthy(); }
            else { AddHealthy(); AddBroken(); }
        });
        Publish();
        Step("station", api => Assert.Equal(LibraryStatus.Success, send.Publish(api.World, 1)));
        Step("station", api => Assert.Equal(LibraryStatus.Success, send.Publish(api.World, 2)));
        Assert.Equal(2, delivered);
        Assert.Equal("board", Assert.Single(Faults).Owner);
        Assert.Equal(LibraryStatus.Success, healthy!.Status);
        Assert.Equal(LibraryStatus.ProviderFault, failed!.Status);
        var use = Read();
        Assert.Equal("Ready", use.Status);
        Assert.True(use.Warn);
        Assert.Contains("disabled", use.Remedy);
        Assert.Contains("still active", use.Summary);
        var rows = Read("station").Order;
        Assert.Equal("ProviderFault", rows[brokenFirst ? 0 : 1].Status);
        Assert.Equal("Success", rows[brokenFirst ? 1 : 0].Status);
        failed.Dispose();
        Assert.True(Read() is { Status: "Ready", Warn: false, Withdrawn: false });
        healthy.Dispose();
        Assert.True(Read() is { Status: "Unbound", Warn: false, Withdrawn: true });
    }

    [Fact]
    public void AMixedListenerAndOrderCycleKeepBothRemediesWithinTheReportLimit()
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var key = Notice("station:api.arrived");
        LibraryNoticeSource<int> send = default;
        Stage("station", api => send = api.Define(key));
        Stage("board", api =>
        {
            var order = new PointOrder { Before = ["board"] };
            api.Subscribe(key, _ => { }, order);
            api.Subscribe(key, _ => throw new InvalidOperationException(), order);
        });
        Publish();
        Step("station", api => send.Publish(api.World, 1));
        var report = Read();
        Assert.True(report.Cycle && report.PartialFailure);
        Assert.Contains("cycle", report.Remedy);
        Assert.Contains("disabled", report.Remedy);
        Assert.InRange(report.Remedy.Length, 1, 192);
        Assert.Equal("board", Assert.Single(Faults).Owner);
    }

    [Fact]
    public void RemovingOneselfAndThenThrowingStillReportsTheFailure()
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var key = Notice("station:api.arrived");
        LibraryNoticeSource<int> send = default;
        LibrarySubscription? ticket = null;
        Stage("station", api => send = api.Define(key));
        Stage("board", api => ticket = api.Subscribe(key, _ =>
        {
            ticket!.Dispose();
            throw new InvalidOperationException("after removal");
        }));
        Publish();
        Step("station", api => Assert.Equal(LibraryStatus.Success, send.Publish(api.World, 1)));
        Step("station", api => Assert.Equal(LibraryStatus.Success, send.Publish(api.World, 2)));
        Assert.Equal("board", Assert.Single(Faults).Owner);
        Assert.Equal(LibraryStatus.StaleGeneration, ticket!.Status);
        Assert.Empty(Read("station").Order);
        var use = Read();
        Assert.True(use.Warn);
        Assert.False(use.Withdrawn);
        Assert.DoesNotContain("No action", use.Remedy);
        Assert.Contains("removed listener failed", use.Remedy);
        Assert.DoesNotContain("after removal", use.Summary);
    }

    [Fact]
    public void AFailureCannotOverwriteANewerRemovalFromTheSameOwner()
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var key = Notice("station:api.arrived");
        LibraryNoticeSource<int> send = default;
        LibrarySubscription? first = null;
        LibraryStatus? replacement = null;
        Stage("station", api => send = api.Define(key));
        Stage("board", api => first = api.Subscribe(key, _ =>
        {
            first!.Dispose();
            using (var next = api.Subscribe(key, _ => { })) replacement = next.Status;
            throw new InvalidOperationException();
        }));
        Publish();
        Step("station", api => send.Publish(api.World, 1));
        Assert.Equal(LibraryStatus.Success, replacement);
        Assert.Equal("board", Assert.Single(Faults).Owner);
        Assert.True(Read() is { Withdrawn: true, Warn: false });
    }

    [Fact]
    public void AnInvalidListenerDoesNotTurnIntoAVoluntaryWithdrawal()
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var key = Notice("station:api.arrived");
        LibraryNoticeSource<int> send = default;
        LibrarySubscription? ticket = null;
        Stage("station", api => send = api.Define(key));
        Stage("board", api => ticket = api.Subscribe(key, _ => throw new InvalidOperationException()));
        Publish();
        Step("station", api => Assert.Equal(LibraryStatus.Success, send.Publish(api.World, 1)));
        Assert.True(Read() is { Status: "Disabled", Warn: true, Withdrawn: false });
        ticket!.Dispose();
        var removed = Read();
        Assert.True(removed is { Status: "Unbound", Warn: true, Withdrawn: false });
        Assert.Contains("removed listener failed", removed.Remedy);
        Assert.Equal("board", Assert.Single(Faults).Owner);
    }
}
