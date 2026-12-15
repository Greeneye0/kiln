// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;
namespace Kiln.Host.Tests;

public sealed class LibraryRestrictedPhaseTests : LibraryHarness
{
    private sealed class FactEvent : KilnEvent;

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
