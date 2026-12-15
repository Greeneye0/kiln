// SPDX-License-Identifier: MIT
#if KILN_OBSERVATION_FIXTURE
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryNativeAdmissionTests : LibraryHarness
{
    private readonly LibraryNativeFixture _native;
    public LibraryNativeAdmissionTests() : this(new LibraryNativeFixture()) { }
    private LibraryNativeAdmissionTests(LibraryNativeFixture native) : base(native.Host) => _native = native;
    public override void Dispose()
    {
        base.Dispose();
        _native.Dispose();
    }

    private sealed class Observed : KilnEvent;
    private LibraryObservation<uint> Departure => new("voyager:api.depart", Shape("voyager:api.depart"));
    private LibraryObservation<uint> Leave => new("pioneer:api.leave", Shape("pioneer:api.leave"));
    private LibraryCall<bool, uint> Last => new("watcher:api.last", Shape("watcher:api.last"));

    private static ModCandidate Sample(string name) => ModCandidate.Read(Path.Combine(
        Environment.GetEnvironmentVariable("KILN_OBSERVATION_PACKAGES")!, name + "-1.0.0.kiln"));

    private void Providers(params ModCandidate[] extra)
    {
        Plan([Sample("voyager"), Sample("pioneer"), Sample("watcher"), Sample("pulse"), .. extra]);
        Stage("voyager", _ => { });
        Stage("pioneer", _ => { });
    }

    [Fact]
    public void DeferredWorkFromAQueryStillRequiresItsOwnObservation()
    {
        Providers(Sample("guide"));
        LibrarySubscription? primary = null;
        LibraryBinding<bool, uint> request = default;
        var runs = 0;
        var posted = new List<LibraryStatus>();
        Stage("watcher", api =>
        {
            primary = api.Observe(Departure, _ => { });
            api.Provide(Last, _ =>
            {
                posted.Add(api.Post(api.World, _ => runs++));
                return LibraryAnswer<uint>.Accept(41);
            }, primary);
        });
        Stage("pulse", api => api.Observe(Leave, _ => { }));
        Stage("guide", api => request = api.Bind(Last));
        Publish();
        var replies = new List<LibraryStatus>();
        Step("guide", api => replies.Add(request.TryCall(api.World, true).Status));
        Step("watcher", _ => { });
        Assert.Equal(1, runs);
        Step("guide", api => replies.Add(request.TryCall(api.World, true).Status));
        primary!.Dispose();
        Step("watcher", _ => { });
        Step("guide", api => replies.Add(request.TryCall(api.World, true).Status));
        Assert.Equal([LibraryStatus.Success, LibraryStatus.Success], posted);
        Assert.Equal([LibraryStatus.Success, LibraryStatus.Success, LibraryStatus.StaleGeneration], replies);
        Assert.Equal(1, runs);
        Assert.Empty(Faults);
    }

    [Fact]
    public void PhysicalEntryAndNestedEventHaveNoTickPrivilegeAndPostReentersForTheObserverOnly()
    {
        Providers(Package("alpha", uses: "beta:ask"), Package("beta", "ask"), Package("delta", "report"));
        var trace = new List<string>();
        var ask = Key("beta:api.ask");
        LibraryBinding<int, int> call = default;
        LibrarySubscription? watch = null;
        Stage("watcher", api =>
        {
            watch = api.Observe(Departure, value =>
            {
                trace.Add($"{api.Origin}/{api.Caller}/{ModContext.CurrentMod?.Info.Id}/{Game.IsTickThread}/{SynchronizationContext.Current is null}");
                Events.Post(new Observed());
                trace.Add($"{api.Post(api.World, world => trace.Add($"{api.Origin}/{ModContext.CurrentMod?.Info.Id}/{Game.IsTickThread}/{world.Role}"))}");
            });
            api.Provide(Last, _ => LibraryAnswer<uint>.Accept(1), watch);
        });
        Stage("pulse", api => Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.Observe(Departure, _ => { }).Status));
        Stage("delta", api =>
        {
            api.Provide(Key("delta:api.report"), n => LibraryAnswer<int>.Accept(n));
            Events.On<Observed>(_ => trace.Add(
                $"{ModContext.CurrentMod?.Info.Id}/{Game.IsTickThread}/{SynchronizationContext.Current is null}/" +
                $"{Record.Exception(Game.AssertTickThread) is InvalidOperationException}/{api.World.Status}"));
        });
        Stage("beta", api => api.Provide(ask, value =>
        {
            var sync = SynchronizationContext.Current;
            _native.Dispatch((uint)value);
            trace.Add($"{api.Origin}/{ModContext.CurrentMod?.Info.Id}/{Game.IsTickThread}/{ReferenceEquals(sync, SynchronizationContext.Current)}");
            return LibraryAnswer<int>.Accept(value);
        }));
        Stage("alpha", api => call = api.Bind(ask));
        Publish();
        Step("alpha", api =>
        {
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, watch!.Status);
            var sync = SynchronizationContext.Current;
            Assert.Equal(42, call.TryCall(api.World, 42).Value);
            Assert.Equal("alpha", ModContext.CurrentMod?.Info.Id);
            Assert.Same(sync, SynchronizationContext.Current);
            Assert.True(Game.IsTickThread);
        });
        Step("watcher", _ => Assert.Equal(LibrarySubscriptionState.Ready, watch!.Readiness.State));
        Assert.Equal(["alpha/beta/watcher/False/True", "delta/False/True/True/UnauthorizedOrigin", "Success",
            "alpha/beta/True/True", "alpha/watcher/True/Authority"], trace);
        Assert.Empty(Faults);
        Assert.Equal(1u, _native.Originals);
    }

    [Fact]
    public void AThrowingObservationReporterCannotUseTheOuterTickOrFaultTheBridge()
    {
        Providers();
        var others = new List<uint>();
        Stage("watcher", api =>
        {
            var watch = api.Observe(Departure, _ => throw new InvalidOperationException("bad observer"));
            api.Provide(Last, _ => LibraryAnswer<uint>.Accept(1), watch);
        });
        LibrarySubscription? healthy = null;
        Stage("pulse", api =>
        {
            // List<T>.Add itself belongs to the BCL. Only the mod's own
            // callback is eligible for dispatch under the pulse identity.
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.Observe(Leave, others.Add).Status);
            healthy = api.Observe(Leave, value => others.Add(value));
        });
        Publish();
        LibraryStatus posted = default;
        string? origin = null;
        Step("pulse", api =>
        {
            Assert.Equal(LibrarySubscriptionState.Ready, healthy!.Readiness.State);
            ReportingFault = () =>
            {
                origin = api.Origin;
                posted = api.Post(api.World, _ => { });
                throw new IOException("report unavailable");
            };
            _native.Dispatch(5);
            _native.Dispatch(7);
            Assert.Equal(LibrarySubscriptionState.Ready, healthy.Readiness.State);
            Assert.Equal("pulse", api.Origin);
        });
        Assert.Equal([5u, 7u], others);
        Assert.Equal("watcher", Assert.Single(Faults).Owner);
        Assert.Null(origin);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, posted);
        Assert.Equal(0, _native.ReverseFaults);
        Assert.Equal(2u, _native.Originals);
    }

    [Fact]
    public void APhysicalNoticeCannotInheritARetiredCallersAdmission()
    {
        Providers(Package("alpha", uses: "beta:ask"), Package("beta", "ask"));
        var hits = new List<uint>();
        Stage("watcher", api =>
        {
            var watch = api.Observe(Departure, value => hits.Add(value));
            api.Provide(Last, _ => LibraryAnswer<uint>.Accept(1), watch);
        });
        Stage("pulse", _ => { });
        var ask = Key("beta:api.ask");
        LibraryBinding<int, int> binding = default;
        Stage("beta", api => api.Provide(ask, n =>
        {
            _native.Dispatch(1);
            Owner("alpha").Close();
            _native.Dispatch(2);
            return LibraryAnswer<int>.Accept(n);
        }));
        Stage("alpha", api => binding = api.Bind(ask));
        Publish();
        Step("alpha", api => Assert.Equal(3, binding.TryCall(api.World, 3).Value));
        Step("beta", _ => _native.Dispatch(3));
        Assert.Equal([1u, 3u], hits);
        Assert.Equal(3u, _native.Originals);
        Assert.Empty(Faults);
    }

    [Fact]
    public void TheExactOwnedSourceIsRequiredAndDisposalStaysStaleAfterReuse()
    {
        Providers();
        LibrarySubscription? foreign = null;
        Stage("pulse", api => foreign = api.Observe(Leave, _ => { }));
        LibrarySubscription? right = null;
        Stage("watcher", api =>
        {
            var other = api.Observe(Leave, _ => { });
            var gone = api.Observe(Departure, _ => { });
            gone.Dispose();
            Assert.Throws<InvalidOperationException>(() => api.Provide(Last, _ => LibraryAnswer<uint>.Accept(0)));
            foreach (var wrong in new[] { foreign!, other, gone })
                Assert.Throws<InvalidOperationException>(() => api.Provide(Last, _ => LibraryAnswer<uint>.Accept(0), wrong));
            right = api.Observe(Departure, _ => { });
            api.Provide(Last, _ => LibraryAnswer<uint>.Accept(0), right);
        });
        Publish();
        Step("watcher", api =>
        {
            Assert.Equal(LibraryStatus.Success, right!.Status);
            right.Dispose();
            right.Dispose();
            Assert.Equal(LibraryStatus.StaleGeneration, right.Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.Observe(Departure, _ => { }).Status);
        });
        Owner("watcher").Close();
        Plan(Sample("watcher"));
        var hits = 0;
        Stage("watcher", api =>
        {
            var next = api.Observe(Departure, _ => hits++);
            api.Provide(Last, _ => LibraryAnswer<uint>.Accept(0), next);
        });
        Publish();
        Step("watcher", _ =>
        {
            Assert.Equal(LibraryStatus.StaleGeneration, right!.Status);
            right.Dispose();
            _native.Dispatch(44);
        });
        Assert.Equal(1, hits);
    }

    [Fact]
    public void RevokingTheRequiredObservationAtTheEndOfSetupCannotPublishAnInvalidOperation()
    {
        Providers();
        Stage("pulse", _ => { });
        var error = Assert.Throws<InvalidOperationException>(() => Stage("watcher", api =>
        {
            using var source = api.Observe(Departure, _ => { });
            api.Provide(Last, _ => LibraryAnswer<uint>.Accept(0), source);
        }));
        Assert.Contains("watcher:api.last", error.Message);
        Assert.Contains("watcher", Finish());
        Assert.Equal(0, _native.Registered);
    }

    [Fact]
    public void ClosingAfterNativeCaptureWaitsForBothOwnersAndAdmitsNoReplacement()
    {
        Providers();
        var hits = 0;
        LibrarySubscription? prior = null;
        Stage("watcher", api =>
        {
            prior = api.Observe(Departure, _ => hits++);
            api.Provide(Last, _ => LibraryAnswer<uint>.Accept(0), prior);
        });
        Stage("pulse", _ => { });
        Publish();
        Step("watcher", _ => { });
        var oldWatcher = Owner("watcher");
        var oldVoyager = Owner("voyager");
        string? first = null, second = null;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var thread = new Thread(() => _native.Dispatch(46, () =>
        {
            entered.Set();
            resume.Wait(TimeSpan.FromSeconds(10));
        }));
        thread.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            first = oldWatcher.Close();
            second = oldVoyager.Close();
            Assert.Equal(LibrarySubscriptionState.Closing, prior!.Readiness.State);
            Assert.Equal(0, _native.Destroyed);
        }
        finally { resume.Set(); thread.Join(); }
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(oldWatcher.Close());
        Assert.Null(oldVoyager.Close());
        Assert.Equal(1, _native.Destroyed);
        Assert.Equal(LibrarySubscriptionState.Stale, prior!.Readiness.State);
        Assert.Equal(0, hits);
        Assert.Equal(1u, _native.Originals);
    }
}
#endif
