// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryMeasurements
{
    private sealed class Scenario : LibraryHarness { }

    private void Providers(int count)
    {
        // Cold synthetic declarations, host resolution, staging and publication.
        // The C# harness supplies the assembly and the host, never a physical site.
        using var fixture = new Scenario();
        var ids = Enumerable.Range(0, count).Select(i => $"market{i}").ToArray();
        Sample("provider-start", 1, _ =>
        {
            fixture.Plan(ids.Select(id => LibraryHarness.Package(id, "quote")).ToArray());
            foreach (var id in ids)
                fixture.Stage(id, api => api.Provide(fixture.Key(id + ":api.quote"),
                    value => LibraryAnswer<int>.Accept(Change(value))));
            fixture.Publish();
        }, providers: count);
        Assert.All(ids, id => Assert.True(fixture.Owner(id).Ready));
        Sample("provider-stop", 1, _ => fixture.Runtime.Stop(), providers: count);
        Assert.All(ids, id => Assert.True(fixture.Owner(id).Closing));
    }

    partial void Contributions()
    {
        int n = int.Parse(Environment.GetEnvironmentVariable("KILN_MEASURE_COUNT")!);
        Providers(n);
        if (n != 1) return;

        using (var fixture = new Scenario())
        {
            fixture.Plan(LibraryHarness.Package("market", "quote"), LibraryHarness.Package("shop", uses: "market:quote"));
            var key = fixture.Key("market:api.quote");
            fixture.Stage("market", api => api.Provide(key, value => LibraryAnswer<int>.Accept(Change(value))));
            LibraryBinding<int, int> quote = default;
            fixture.Stage("shop", api =>
            {
                quote = api.Bind(key);
                Sample("cold-bind", 1024, _ => quote = api.Bind(key), 0, 1, 1);
            });
            fixture.Publish();
            Assert.Equal(LibraryStatus.Success, quote.Status);
            fixture.Step("shop", api =>
            {
                var world = api.World;
                void Call(int i)
                {
                    var result = quote.TryCall(world, i);
                    if (!result.Succeeded || result.Value != i + 1)
                        throw new InvalidOperationException("Bad quote");
                }
                for (var i = 0; i < 1024; ++i) Call(i);
                Sample("bound-quote", 64_000, Call, 0, 1, 1);
                // Calibrate the async attribution switch in that same consumer
                // frame. Never remove it from dispatch for the sake of timings.
                var target = fixture.Owner("market").Mod.ModContext;
                Sample("attribution-flow", 64_000, _ =>
                {
                    var prior = ModAttribution.Enter(target);
                    try
                    {
                        if (!ReferenceEquals(ModAttribution.FlowedMod, target))
                            throw new InvalidOperationException("Lost provider");
                    }
                    finally { ModAttribution.Restore(prior); }
                }, 0, 1, 1);
                Assert.Same(fixture.Owner("shop").Mod.ModContext, ModAttribution.FlowedMod);
            });
            Assert.Empty(fixture.Faults);
        }

        foreach (int count in new[] { 0, 1, 8, 32 })
        {
            using var fixture = new Scenario();
            var users = Enumerable.Range(0, count)
                .Select(i => LibraryHarness.Package("listener" + i, uses: "market:price/modifier")).ToArray();
            fixture.Plan([LibraryHarness.Package("market", "price/modifier"), .. users]);
            var key = fixture.Modifier("market:api.price");
            LibraryModifierSource<int, int> source = default;
            fixture.Stage("market", api => source = api.Define(key));
            foreach (var user in users)
                fixture.Stage(user.Id, api => api.Subscribe(key,
                    (_, _, current) => LibraryChange<int>.Replace(Change(current))));
            fixture.Publish();
            fixture.Step("market", api =>
            {
                var world = api.World;
                Chain(count, input =>
                {
                    var answer = source.Apply(world, input, input);
                    if (!answer.Succeeded) throw new InvalidOperationException("Check failed");
                    return answer.Value;
                });
            });
            Assert.Empty(fixture.Faults);
        }

        using (var fixture = new Scenario())
        {
            fixture.Plan(LibraryHarness.Package("market", "quote"), LibraryHarness.Package("shop", uses: "market:quote"));
            var provider = fixture.Stage("market", api => api.Provide(fixture.Key("market:api.quote"),
                value => LibraryAnswer<int>.Accept(value)));
            string[] failure = [];
            Sample("incomplete-rollback", 1, _ => failure = fixture.Finish(), 0, 1, 1);
            Assert.Contains("shop", failure);
            Assert.True(provider.Closing);
        }

        // Exercise the permanent host reservation, separately from managed-only startup.
        var catalog = new LibrarySiteCatalog(new LibrarySiteCatalogTests.Source(), capacity: 1);
        Sample("compatible-reload", 128, i =>
        {
            var plan = catalog.Reserve([LibrarySiteCatalogTests.Alias("ash", i + 1)]);
            if (plan.Accepted.Count != 1 || !catalog.Publish(plan.Accepted.Values) || catalog.Used != 1)
                throw new InvalidOperationException("Physical slot reuse failed");
            var grant = plan.Accepted.Values.Single();
            if (!grant.TryEnter()) throw new InvalidOperationException("Not active");
            grant.Exit();
            grant.Close();
        }, 1, 1, 0, () => catalog.Used);
    }
}
