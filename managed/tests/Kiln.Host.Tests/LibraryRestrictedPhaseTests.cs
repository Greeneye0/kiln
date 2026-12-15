// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;
namespace Kiln.Host.Tests;

public sealed class LibraryRestrictedPhaseTests : LibraryHarness
{
    private sealed class FactEvent : KilnEvent;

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
}
