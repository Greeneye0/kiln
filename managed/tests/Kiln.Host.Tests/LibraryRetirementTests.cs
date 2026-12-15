// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryRetirementTests : LibraryHarness
{
    [Fact]
    public void AnActiveCallPinsTheProviderUntilItReturnsButClosingDoesNotBlock()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"));
        var quote = Key("market:api.quote");
        using var entered = new ManualResetEventSlim();
        using var closeReturned = new ManualResetEventSlim();
        var calls = 0;
        var provider = Stage("market", a => a.Provide(quote, value =>
        {
            calls++;
            entered.Set();
            if (!closeReturned.Wait(TimeSpan.FromSeconds(4))) throw new TimeoutException();
            return LibraryAnswer<int>.Accept(value);
        }));
        LibraryBinding<int, int> binding = default;
        Stage("shop", a => binding = a.Bind(quote));
        Publish();
        string? barrier = null;
        LibraryStatus late = default;
        var close = new Thread(() =>
        {
            if (!entered.Wait(TimeSpan.FromSeconds(4))) return;
            barrier = provider.Close();
            late = binding.TryCall(default, 1).Status;
            closeReturned.Set();
        });
        close.Start();
        Step("shop", a => Assert.Equal(2, binding.TryCall(a.World, 2).Value));
        Assert.True(close.Join(TimeSpan.FromSeconds(4)));
        Assert.NotNull(barrier);
        Assert.Null(provider.Close());
        Assert.Equal(1, calls);
        Assert.Equal(LibraryStatus.StaleGeneration, late);
        Assert.Empty(Faults);
    }

    [Fact]
    public void RetiringAnyAncestorDiscardsAQueuedContinuationBeforeDelivery()
    {
        Plan(Package("a", uses: "b:go"), Package("b", "go", "c:go"), Package("c", "go"));
        LibraryBinding<int, int> ab = default, bc = default;
        var calls = 0;
        var c = Stage("c", api => api.Provide(Key("c:api.go"), value =>
        {
            api.Post(api.World, _ => calls++);
            return LibraryAnswer<int>.Accept(value);
        }));
        var b = Stage("b", api =>
        {
            bc = api.Bind(Key("c:api.go"));
            api.Provide(Key("b:api.go"), value => LibraryAnswer<int>.Accept(bc.TryCall(api.World, value).Value));
        });
        Stage("a", api => ab = api.Bind(Key("b:api.go")));
        Publish();
        Step("a", api => Assert.True(ab.TryCall(api.World, 1).Succeeded));
        Assert.Single(c.Pending);
        b.Close();
        Assert.Empty(c.Pending);
        Step("c", _ => { });
        Assert.Equal(0, calls);
        Assert.Empty(Faults);
    }

    [Fact]
    public void SubscriberCannotReenterAnActiveQuoteEvenWhenItHasItsOwnGrant()
    {
        Plan(Package("market", "quote price/modifier"), Package("shop", uses: "market:quote market:price/modifier"));
        var key = Key("market:api.quote");
        var price = Modifier("market:api.price");
        LibraryBinding<int, int> binding = default;
        var nested = new List<LibraryStatus>();
        Stage("market", a =>
        {
            var modifier = a.Define(price);
            a.Provide(key, v => LibraryAnswer<int>.Accept(modifier.Apply(a.World, 0, v).Value));
        });
        Stage("shop", a =>
        {
            binding = a.Bind(key);
            a.Subscribe(price, (_, _, v) =>
            {
                nested.Add(binding.TryCall(a.World, v).Status);
                return LibraryChange<int>.Pass();
            });
        });
        Publish();
        Step("shop", a =>
        {
            Assert.Equal(4, binding.TryCall(a.World, 4).Value);
            Assert.Equal(5, binding.TryCall(a.World, 5).Value);
        });
        Assert.Equal([LibraryStatus.Reentrant, LibraryStatus.Reentrant], nested);
        Assert.Empty(Faults);
    }

    [Fact]
    public void DepthRefusalDoesNotPoisonTheFollowingInvocation()
    {
        var packages = Enumerable.Range(0, 34).Select(i =>
            Package($"p{i}", i == 0 ? "" : "hop", i == 33 ? "" : $"p{i + 1}:hop")).ToArray();
        Plan(packages);
        var chain = new LibraryBinding<int, int>[33];
        var reached = 0;
        LibraryStatus deepest = default;
        for (var index = 33; index >= 0; index--)
        {
            var i = index;
            Stage($"p{i}", a =>
            {
                if (i < 33) chain[i] = a.Bind(Key($"p{i + 1}:api.hop"));
                if (i == 0) return;
                a.Provide(Key($"p{i}:api.hop"), v =>
                {
                    reached = i;
                    if (i < 33)
                    {
                        var reply = chain[i].TryCall(a.World, v);
                        if (!reply.Succeeded) deepest = reply.Status;
                    }
                    return LibraryAnswer<int>.Accept(v);
                });
            });
        }
        Publish();
        Step("p0", a => Assert.Equal(1, chain[0].TryCall(a.World, 1).Value));
        Assert.Equal(32, reached);
        Assert.Equal(LibraryStatus.DepthExceeded, deepest);
        Step("p1", a => Assert.Equal(2, chain[1].TryCall(a.World, 2).Value));
        Assert.Equal(33, reached);
        Assert.Empty(Faults);
    }
}
