// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;
namespace Kiln.Host.Tests;

public sealed class LibraryRestrictedPhaseTests : LibraryHarness
{
    private sealed class FactEvent : KilnEvent;

    [Fact]
    public void APointWaitsForPublicationAndRunsUnderItsOwnRestrictedContext()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"));
        var registry = new PointRegistry();
        var point = registry.Define<int, int>("market", "cost", PointMode.Override);
        var trace = new List<(string?, string?, bool, LibraryStatus, bool)>();
        var key = Key("market:api.quote");
        var market = Stage("market", api => api.Provide(key, n => LibraryAnswer<int>.Accept(n)));
        var shop = Stage("shop", api =>
        {
            registry.Extend<int, int>("shop", "market:cost", (_, n) =>
            {
                var owner = Owner("shop");
                trace.Add((ModContext.CurrentMod?.Info.Id, ModAttribution.FlowedMod?.Info.Id,
                    ReferenceEquals(SynchronizationContext.Current, owner.Mod.ModContext.Scheduler.SynchronizationContext),
                    api.World.Status, owner.Inside > 0));
                owner.Close();
                return (PointVerdict.Set, n + 1);
            });
            registry.Extend<int, int>("shop", "market:cost", (_, n) => (PointVerdict.Set, n + 10));
        });
        Assert.Equal(PointOutcome.Kept, point.Decide(1, 1).Outcome);
        Assert.Empty(trace);
        Publish();
        Step("market", api =>
        {
            var outer = SynchronizationContext.Current;
            Assert.Equal(PointOutcome.Changed, point.Decide(1, 1).Outcome);
            Assert.Same(market.Mod.ModContext, ModAttribution.FlowedMod);
            Assert.Same(outer, SynchronizationContext.Current);
            Assert.Equal(LibraryStatus.Success, api.World.Status);
        });
        Assert.Equal(("shop", "shop", true, LibraryStatus.UnauthorizedOrigin, true), Assert.Single(trace));
        Assert.Equal(0, shop.Inside);
        Assert.Equal(PointOutcome.Kept, point.Decide(1, 1).Outcome);
    }

    [Fact]
    public void PublicPointCannotBorrowItsOwnLinkedModTickAndRestoresItAfterFaultAndRefusal()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"));
        var price = Key("market:api.quote");
        LibraryBinding<int, int> bound = default;
        var visits = 0;
        Stage("market", api => api.Provide(price, n => { ++visits; return LibraryAnswer<int>.Accept(n); }));
        Stage("shop", api => bound = api.Bind(price));
        Publish();
        var observed = new List<LibraryStatus>();
        Step("shop", api =>
        {
            var registry = new PointRegistry();
            var point = registry.Define<int, int>("shop", "cost", PointMode.Override, true);
            var world = api.World;
            registry.Extend<int, int>("shop", "shop:cost", (n, _) =>
            {
                observed.Add(bound.TryCall(world, n).Status);
                throw new InvalidOperationException("listener unavailable");
            });
            registry.Extend<int, int>("shop", "shop:cost", (n, answer) =>
            {
                observed.Add(bound.TryCall(world, n).Status);
                return (PointVerdict.Refuse, answer);
            });
            for (int i = 0; i < 2; ++i)
            {
                Assert.Equal(PointOutcome.Refused, point.Decide(3, 4).Outcome);
                Assert.Equal(i, visits);
                Assert.Equal(3, bound.TryCall(world, 3).Value);
            }
        });
        Assert.Equal(3, observed.Count);
        Assert.All(observed, result => Assert.Equal(LibraryStatus.UnauthorizedOrigin, result));
        Assert.Equal(2, visits);
        Assert.Empty(Faults);
    }

    [Fact]
    public void OrdinaryNestedEventsInAnObservationCannotRecoverTickAccessOrAScheduler()
    {
        Plan(Package("reader", uses: "quote:price"), Package("quote", "price"), Package("logbook", "total"));
        var price = Key("quote:api.price");
        var notes = new List<string>();
        LibraryBinding<int, int> binding = default;
        Stage("quote", api => api.Provide(price, n => LibraryAnswer<int>.Accept(n)));
        Stage("reader", api => binding = api.Bind(price));
        Stage("logbook", api =>
        {
            api.Provide(Key("logbook:api.total"), n => LibraryAnswer<int>.Accept(n));
            Events.On<FactEvent>(_ =>
            {
                var tick = Record.Exception(Game.AssertTickThread);
                var service = Record.Exception(() => Services.RequireTickThread("test event"));
                notes.Add($"{ModContext.CurrentMod?.Info.Id}/{Game.IsTickThread}/{SynchronizationContext.Current is null}/" +
                    $"{tick is InvalidOperationException}/{service is InvalidOperationException}/{api.World.Status}");
            });
        });
        Publish();
        Step("reader", api =>
        {
            var sync = SynchronizationContext.Current;
            Assert.NotNull(sync);
            using (new LibraryExecution.Observation())
            {
                Assert.False(Game.IsTickThread);
                Assert.Null(SynchronizationContext.Current);
                Assert.Throws<InvalidOperationException>(() => Services.RequireTickThread("test observer"));
                Assert.Equal(LibraryStatus.WrongThread, binding.TryCall(api.World, 1).Status);
                Events.Post(new FactEvent());
                Assert.Null(SynchronizationContext.Current);
                Assert.Equal(LibraryStatus.Success, api.Post(api.World, _ =>
                    notes.Add($"{ModContext.CurrentMod?.Info.Id}/{Game.IsTickThread}/{ReferenceEquals(sync, SynchronizationContext.Current)}")));
            }
            Assert.True(Game.IsTickThread);
            Assert.Same(sync, SynchronizationContext.Current);
            Assert.Equal(7, binding.TryCall(api.World, 7).Value);
            Events.Post(new FactEvent());
        });
        Step("reader", _ => {});
        Assert.Equal(["logbook/False/True/True/True/UnauthorizedOrigin", "logbook/True/False/False/False/UnauthorizedOrigin",
            "reader/True/True"], notes);
        Assert.Empty(Faults);
    }

    [Fact]
    public void ServiceDispatchWaitsForPublicationStripsTickAuthorityAndRestoresIt()
    {
        KilnLanguage.ResetForTests();
        try
        {
            Plan(Package("market", "quote"), Package("shop", uses: "market:quote"));
            var price = Key("market:api.quote");
            LibraryBinding<int, int> bound = default;
            LibraryWorld smuggled = default;
            var visits = 0;
            var trace = new List<(string?, string?, bool, LibraryStatus, LibraryStatus, bool)>();
            var kilnSeen = new List<(ModContext?, ModContext?, SynchronizationContext?)>();
            Stage("market", api => api.Provide(price, n => { ++visits; return LibraryAnswer<int>.Accept(n); }));
            var shop = Stage("shop", api =>
            {
                bound = api.Bind(price);
                KilnLanguage.Changed += () =>
                {
                    var owner = Owner("shop");
                    trace.Add((ModContext.CurrentMod?.Info.Id, ModAttribution.FlowedMod?.Info.Id,
                        ReferenceEquals(SynchronizationContext.Current, owner.Mod.ModContext.Scheduler.SynchronizationContext),
                        api.World.Status, bound.TryCall(smuggled, 3).Status, owner.Inside > 0));
                };
            });
            KilnLanguage.Changed += () => kilnSeen.Add((ModContext.CurrentMod, ModAttribution.FlowedMod, SynchronizationContext.Current));

            KilnLanguage.Raise();
            Assert.Empty(trace);
            Assert.Single(kilnSeen);
            kilnSeen.Clear();

            Publish();
            Step("shop", api =>
            {
                var outerSync = SynchronizationContext.Current;
                var world = api.World;
                smuggled = world;
                Assert.Equal(LibraryStatus.Success, world.Status);
                Assert.Equal(3, bound.TryCall(world, 3).Value);

                var scope = ModAttribution.Capture();
                scope.SwitchTo(shop.Mod.ModContext);
                try
                {
                    Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.World.Status);
                    Assert.Equal(LibraryStatus.UnauthorizedOrigin, bound.TryCall(world, 4).Status);
                }
                finally { scope.Restore(); }

                Assert.Equal(LibraryStatus.Success, api.World.Status);
                Assert.Equal(4, bound.TryCall(world, 4).Value);

                KilnLanguage.Raise();
                Assert.Same(shop.Mod.ModContext, ModContext.CurrentMod);
                Assert.Same(shop.Mod.ModContext, ModAttribution.FlowedMod);
                Assert.Same(outerSync, SynchronizationContext.Current);
                Assert.Equal(LibraryStatus.Success, api.World.Status);
                Assert.Equal(5, bound.TryCall(world, 5).Value);

                using (new LibraryExecution.Observation())
                {
                    KilnLanguage.Raise();
                    Assert.Null(SynchronizationContext.Current);
                }
                Assert.Same(outerSync, SynchronizationContext.Current);
            });

            Assert.Equal(2, trace.Count);
            Assert.Equal(("shop", "shop", true, LibraryStatus.UnauthorizedOrigin, LibraryStatus.UnauthorizedOrigin, true), trace[0]);
            Assert.Equal(("shop", "shop", false, LibraryStatus.UnauthorizedOrigin, LibraryStatus.WrongThread, true), trace[1]);
            Assert.Equal(2, kilnSeen.Count);
            Assert.All(kilnSeen, seen => Assert.Equal((null, null, null), seen));
            Assert.Equal(0, shop.Inside);
            Assert.Equal(3, visits);

            shop.Close();
            Assert.True(shop.Mod.ModContext.Alive);
            KilnLanguage.Raise();
            Assert.Equal(2, trace.Count);
            Assert.Empty(Faults);
        }
        finally
        {
            KilnLanguage.ResetForTests();
        }
    }
}
