// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryDiamondTests : LibraryHarness
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoIndependentQuoteNamespacesShareOneRequiredBaseWithoutGrantingItToTheShop(bool reverse)
    {
        ModCandidate[] set = [Package("prices", "quote"), Package("west", "quote", "prices:quote"),
            Package("east", "quote", "prices:quote"), Package("shop", uses: "west:quote east:quote")];
        Plan(reverse ? set.Reverse().ToArray() : set);
        var root = Key("prices:api.quote");
        var callers = new List<string>();
        var provider = Stage("prices", api => api.Provide(root, n =>
        {
            callers.Add($"{api.Origin}/{api.Caller}");
            return LibraryAnswer<int>.Accept(n * 10);
        }));
        void Region(string name, int offset)
        {
            Stage(name, api =>
            {
                var shared = api.Bind(root);
                api.Provide(Key(name + ":api.quote"), n => LibraryAnswer<int>.Accept(
                    shared.TryCall(api.World, n).Value + offset));
            });
        }
        Region("east", 2);
        Region("west", 1);
        LibraryBinding<int, int> east = default, west = default, hidden = default;
        var buyer = Stage("shop", api =>
        {
            east = api.Bind(Key("east:api.quote"));
            west = api.Bind(Key("west:api.quote"));
            hidden = api.Bind(root);
        });
        Assert.Same(provider.Set, buyer.Set);
        Assert.Equal(["east", "prices", "shop", "west"], buyer.Set.Ids.Order());
        Assert.False(provider.Ready);
        Publish();
        var replies = new List<int>();
        var refused = new List<LibraryStatus>();
        Step("shop", api =>
        {
            replies.Add(west.TryCall(api.World, 3).Value);
            replies.Add(east.TryCall(api.World, 3).Value);
            refused.Add(hidden.TryCall(api.World, 3).Status);
        });
        Assert.Equal([31, 32], replies);
        Assert.Equal(["shop/west", "shop/east"], callers);
        Assert.Equal([LibraryStatus.UnauthorizedOrigin], refused);
        Assert.Empty(Faults);
    }
}
