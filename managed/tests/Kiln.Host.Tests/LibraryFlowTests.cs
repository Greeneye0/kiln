// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Fact]
    public void LibraryWorldEqualityUsesTheIssuingIdentityEpochRoleAndStatus()
    {
        object stamp = new string('a', 2);
        var world = new LibraryWorld(LibraryStatus.Success, stamp, 7, LibraryRole.Client);
        var same = new LibraryWorld(LibraryStatus.Success, stamp, 7, LibraryRole.Client);
        Assert.True(world.Equals(same));
        Assert.True(world.Equals((object)same));
        Assert.Equal(world.GetHashCode(), same.GetHashCode());
        Assert.False(world.Equals(new LibraryWorld(LibraryStatus.Success, new string('a', 2), 7, LibraryRole.Client)));
        Assert.NotEqual(world, new LibraryWorld(LibraryStatus.Success, stamp, 8, LibraryRole.Client));
        Assert.NotEqual(world, new LibraryWorld(LibraryStatus.Success, stamp, 7, LibraryRole.Authority));
        Assert.NotEqual(world, new LibraryWorld(LibraryStatus.Pending, stamp, 7, LibraryRole.Client));
        Assert.Equal(default, new LibraryWorld(LibraryStatus.Unavailable));
        Assert.False(world.Equals(null));
        _ = world.Equals(same);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var count = 0;
        for (var i = 0; i < 4096; ++i) if (world.Equals(same)) ++count;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(4096, count);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void WarmPackageTickReusesItsOwnFlowAcrossStepsAndRestoresTheHost()
    {
        // Mirror HostRuntime and TestKit. Without HostDriven the fallback
        // installs all of Kiln's unrelated services inside the first mod.
        var old = ServiceTick.HostDriven;
        ServiceTick.HostDriven = true;
        // A busy machine can hold a step for 250 ms, and the warning about a slow one is a text: not what is measured here.
        PreTiming.WarnTicks = PreTiming.NoteTicks = long.MaxValue;
        try { MeasureSteps(); }
        finally
        {
            ServiceTick.HostDriven = old;
            PreTiming.ResetForTests();
        }
    }

    private void MeasureSteps()
    {
        Sample("Ledger", true);
        using var manager = NewManager(new FakeHost(), Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "world");
        var ledger = manager.Find("ledger")!;
        int pre = 0, post = 0;
        ledger.ModContext.Tick.Pre += (in TickInfo _) =>
        {
            if (ModAttribution.FlowedMod == ledger.ModContext && ledger.ModContext.Libraries.World.Status == LibraryStatus.Success) pre++;
        };
        ledger.ModContext.Tick.Post += (in TickInfo _) =>
        {
            if (ModAttribution.FlowedMod == ledger.ModContext && ledger.ModContext.Libraries.World.Status == LibraryStatus.UnauthorizedOrigin) post++;
        };
        var original = ExecutionContext.Capture();
        long Step(ulong n)
        {
            var tick = Tick(n);
            ServiceTick.Run(in tick);
            var before = GC.GetAllocatedBytesForCurrentThread();
            manager.Pre(tick, []);
            manager.Post(tick);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        // Stay between the scheduled diagnostic writes.
        for (ulong i = 1; i <= 1025; ++i) Step(i);
        long bytes = 0;
        for (ulong i = 1026; i <= 1041; ++i) bytes += Step(i);
        Assert.Equal(1041, pre);
        Assert.Equal(pre, post);
        Assert.Equal(0, bytes);
        Assert.Same(original, ExecutionContext.Capture());
    }
}

public sealed class LibraryFlowTests : LibraryHarness
{
    [Fact]
    public void WarmValueCallsAndAllThreeKindsOfListenerAllocateNoManagedBytes()
    {
        Plan(Package("market", "price fee/modifier allowed/decision done/notice"),
            Package("shop", uses: "market:price market:fee/modifier market:allowed/decision market:done/notice"));
        var price = Key("market:api.price");
        var fee = Modifier("market:api.fee");
        var allowed = Decision("market:api.allowed");
        var done = Notice("market:api.done");
        LibraryBinding<int, int> binding = default;
        LibraryModifierSource<int, int> modifier = default;
        LibraryDecisionSource<int> decision = default;
        LibraryNoticeSource<int> notice = default;
        int visits = 0;
        Stage("market", api =>
        {
            api.Provide(price, n => LibraryAnswer<int>.Accept(n + 1));
            modifier = api.Define(fee);
            decision = api.Define(allowed);
            notice = api.Define(done);
        });
        Stage("shop", api =>
        {
            binding = api.Bind(price);
            api.Subscribe(fee, (_, _, n) => LibraryChange<int>.Replace(n + 1));
            api.Subscribe(allowed, n => n == 0 ? LibraryVote.Allow : LibraryVote.Deny);
            api.Subscribe(done, _ => visits++);
        });
        Publish();
        // The count is this thread's alone, and still a busy PC once measured 6192 bytes here: something allocated on the
        // thread once, not each call. A call that allocates, even one call in a thousand, does so in every batch of 4096,
        // so one batch with nothing allocated is the proof. Returns how many times it ran the call.
        static int Measure(Func<int, bool> run)
        {
            bool valid = true;
            var calls = 0;
            for (int i = 0; i < 1024; i++, calls++) valid &= run(i);
            var bytes = 0L;
            for (var batch = 0; batch < 5; batch++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 4096; i++, calls++) valid &= run(i);
                bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                if (bytes == 0) break;
            }
            Assert.True(valid);
            Assert.Equal(0, bytes);
            return calls;
        }
        Step("shop", api =>
        {
            var world = api.World;
            Measure(i => binding.TryCall(world, i).Value == i + 1);
        });
        var notices = 0;
        Step("market", api =>
        {
            var world = api.World;
            Measure(i => modifier.Apply(world, 0, i).Value == i + 1);
            Measure(i => decision.Decide(world, i % 2).Value == (i % 2 == 0));
            notices = Measure(i => notice.Publish(world, i) == LibraryStatus.Success);
        });
        Assert.Equal(notices, visits);
        Assert.True(notices >= 5120);
        Assert.Empty(Faults);
    }

    [Fact]
    public void AttributionUsesTheExactOuterFlowAndRestoresItOnReturnAndFault()
    {
        Plan(Package("market", "price"), Package("shop", uses: "market:price"));
        var price = Key("market:api.price");
        LibraryBinding<int, int> binding = default;
        var seen = new List<(string?, string?, string?, bool)>();
        var restored = new List<LibraryStatus>();
        ModLibraries? caller = null;
        var tag = new AsyncLocal<string?>(change =>
        {
            if (change.ThreadContextChanged && change.PreviousValue == "inside")
                restored.Add(caller!.World.Status);
        });
        Stage("market", api => api.Provide(price, n =>
        {
            seen.Add((tag.Value, ModContext.CurrentMod?.Info.Id, ModAttribution.FlowedMod?.Info.Id, api.World.Status == LibraryStatus.Success));
            tag.Value = "inside";
            if (n == 3) throw new InvalidOperationException();
            return LibraryAnswer<int>.Accept(n + 1);
        }));
        Stage("shop", api => { caller = api; binding = api.Bind(price); });
        Publish();
        Step("shop", api =>
        {
            var world = api.World;
            for (int i = 0; i < 4; ++i)
            {
                var expected = i < 2 ? "first" : "second";
                tag.Value = expected;
                var before = ExecutionContext.Capture();
                var reply = binding.TryCall(world, i);
                Assert.Equal(i == 3 ? LibraryStatus.ProviderFault : LibraryStatus.Success, reply.Status);
                Assert.Equal(expected, tag.Value);
                Assert.Same(before, ExecutionContext.Capture());
                Assert.Equal("shop", ModAttribution.FlowedMod?.Info.Id);
                Assert.Equal(LibraryStatus.Success, api.World.Status);
            }
            tag.Value = null;
        });
        Assert.Equal(4, seen.Count);
        Assert.Equal(["first", "first", "second", "second"], seen.Select(s => s.Item1));
        Assert.All(seen, row => Assert.Equal(("market", "market", true), (row.Item2, row.Item3, row.Item4)));
        Assert.Equal(4, restored.Count);
        Assert.All(restored, status => Assert.Equal(LibraryStatus.UnauthorizedOrigin, status));
        Assert.Single(Faults);
    }

    [Fact]
    public void SuppressedFlowStaysSuppressedAndAWorkerNeverInheritsActionAuthority()
    {
        Plan(Package("market", "price"), Package("shop", uses: "market:price"));
        var price = Key("market:api.price");
        LibraryBinding<int, int> binding = default;
        var visits = new List<(bool, string?, string?, LibraryStatus)>();
        var tag = new AsyncLocal<string?>();
        Stage("market", api => api.Provide(price, n =>
        {
            tag.Value = "changed";
            var worker = Task.Factory.StartNew(() => (ModAttribution.FlowedMod?.Info.Id, api.World.Status),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
            visits.Add((ExecutionContext.IsFlowSuppressed(), ModAttribution.FlowedMod?.Info.Id, worker.Id, worker.Status));
            return LibraryAnswer<int>.Accept(n);
        }));
        Stage("shop", api => binding = api.Bind(price));
        Publish();
        Step("shop", api =>
        {
            tag.Value = "outer";
            Assert.True(binding.TryCall(api.World, 1).Succeeded);
            using (ExecutionContext.SuppressFlow())
            {
                Assert.True(binding.TryCall(api.World, 2).Succeeded);
                Assert.True(ExecutionContext.IsFlowSuppressed());
                Assert.Equal("shop", ModAttribution.FlowedMod?.Info.Id);
                Assert.Equal("outer", tag.Value);
            }
            Assert.True(binding.TryCall(api.World, 3).Succeeded);
            Assert.Equal("outer", tag.Value);
            tag.Value = null;
        });
        Assert.Equal(3, visits.Count);
        Assert.Equal((false, "market", "market", LibraryStatus.WrongThread), visits[0]);
        Assert.Equal((true, "market", (string?)null, LibraryStatus.WrongThread), visits[1]);
        Assert.Equal(visits[0], visits[2]);
    }

    [Fact]
    public void AProviderCacheDoesNotRetainTheCallersExecutionContext()
    {
        Plan(Package("market", "price"), Package("shop", uses: "market:price"));
        var price = Key("market:api.price");
        LibraryBinding<int, int> binding = default;
        var slot = new AsyncLocal<object?>();
        Stage("market", api => api.Provide(price, n => slot.Value is not null ?
            LibraryAnswer<int>.Accept(n) : LibraryAnswer<int>.Reject()));
        Stage("shop", api => binding = api.Bind(price));
        Publish();
        [MethodImpl(MethodImplOptions.NoInlining)]
        WeakReference Set()
        {
            var payload = new object();
            slot.Value = payload;
            Step("shop", api => Assert.True(binding.TryCall(api.World, 4).Succeeded));
            slot.Value = null;
            return new WeakReference(payload);
        }
        var reference = Set();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(reference.IsAlive);
        Assert.True(Owner("market").Ready);
    }
}
