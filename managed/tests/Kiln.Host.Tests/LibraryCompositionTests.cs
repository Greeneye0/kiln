// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryCompositionTests : LibraryHarness
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABadDiscountCannotResetThePriceDebitTheWalletOrRunAgain(bool reverse)
    {
        ModCandidate[] packages =
        [
            Package("market", "quote discount/modifier quoted/notice"), Package("wallet", "debit/call/mutation"),
            Package("loyalty", uses: "market:discount/modifier"),
            Package("coupon", uses: "market:discount/modifier wallet:debit/call/mutation"),
            Package("guild", uses: "market:discount/modifier market:quoted/notice"),
            Package("ledger", uses: "market:quoted/notice"), Package("shop", uses: "market:quote"),
        ];
        Plan(reverse ? packages.Reverse().ToArray() : packages);
        var quote = Key("market:api.quote");
        var discount = Modifier("market:api.discount");
        var quoted = Notice("market:api.quoted");
        var debit = Key("wallet:api.debit");
        int balance = 200;
        var amounts = new List<(string Owner, int Original, int Current)>();
        var writes = new List<LibraryStatus>();
        var guild = new List<int>();
        var ledger = new List<int>();
        var notifications = new List<LibraryStatus>();
        LibraryBinding<int, int> buy = default;
        LibrarySubscription? loyalty = null, broken = null;
        Stage("wallet", api => api.Provide(debit, n => LibraryAnswer<int>.Accept(balance -= n)));
        Stage("market", api =>
        {
            var apply = api.Define(discount);
            var publish = api.Define(quoted);
            api.Provide(quote, n =>
            {
                var adjusted = apply.Apply(api.World, n, n);
                if (!adjusted.Succeeded) return LibraryAnswer<int>.Reject();
                notifications.Add(publish.Publish(api.World, adjusted.Value));
                return LibraryAnswer<int>.Accept(adjusted.Value);
            });
        });
        void Subscribe(string owner)
        {
            Stage(owner, api =>
            {
                if (owner == "loyalty")
                    loyalty = api.Subscribe(discount, (_, original, current) =>
                    {
                        amounts.Add((owner, original, current));
                        return LibraryChange<int>.Replace(current - 5);
                    }, new PointOrder { Priority = 10 });
                else if (owner == "coupon")
                {
                    var pay = api.Bind(debit);
                    broken = api.Subscribe(discount, (_, original, current) =>
                    {
                        amounts.Add((owner, original, current));
                        writes.Add(pay.TryCall(api.World, current).Status);
                        return LibraryChange<int>.Replace(-1);
                    }, new PointOrder { After = ["loyalty"], Before = ["guild"] });
                }
                else
                {
                    api.Subscribe(discount, (_, original, current) =>
                    {
                        amounts.Add((owner, original, current));
                        return LibraryChange<int>.Replace(current - 5);
                    });
                    api.Subscribe(quoted, value => guild.Add(value));
                }
            });
        }
        string[] order = ["loyalty", "coupon", "guild"];
        foreach (var id in reverse ? order.Reverse() : order) Subscribe(id);
        Stage("ledger", api => api.Subscribe(quoted, value => ledger.Add(value)));
        Stage("shop", api => buy = api.Bind(quote));
        Publish();

        var prices = new List<int>();
        void Ask() => Step("shop", api => prices.Add(buy.TryCall(api.World, 100).Value));
        Ask();
        Assert.Equal(LibrarySubscriptionState.Disabled, broken!.Readiness.State);
        Assert.Equal(LibraryStatus.Success, loyalty!.Status);
        Ask();
        loyalty.Dispose();
        Ask();
        Assert.Equal([90, 90, 95], prices);
        Assert.Equal(prices, guild);
        Assert.Equal(prices, ledger);
        Assert.Equal(3, notifications.Count);
        Assert.All(notifications, status => Assert.Equal(LibraryStatus.Success, status));
        Assert.Equal([("loyalty", 100, 100), ("coupon", 100, 95), ("guild", 100, 95),
            ("loyalty", 100, 100), ("guild", 100, 95), ("guild", 100, 100)], amounts);
        Assert.Equal(LibraryStatus.EffectViolation, Assert.Single(writes));
        Assert.Equal(200, balance);
        Assert.Equal(("coupon", discount.Id, LibraryStatus.InvalidResponse), Assert.Single(Faults));
    }

    private sealed class PublicRequest(int account) : KilnEvent
    {
        internal int Account { get; } = account;
    }

    [Fact]
    public void ADisabledVoterUsesTheFailurePolicyUntilRemovedAndAllowStillNeedsTheAccountCheck()
    {
        Plan(Package("entry", "admit/decision"), Package("a", uses: "entry:admit/decision"),
            Package("b", uses: "entry:admit/decision"), Package("c", uses: "entry:admit/decision"));
        var key = Decision("entry:api.admit");
        LibraryDecisionSource<int> admit = default;
        LibrarySubscription? broken = null;
        var reached = new List<string>();
        var decisions = new List<LibraryResult<bool>>();
        var checkedAccounts = new List<int>();
        var allowed = new List<int>();
        var publicAttempts = new List<LibraryStatus>();
        Stage("entry", api =>
        {
            admit = api.Define(key);
            Events.On<PublicRequest>(request => publicAttempts.Add(admit.Decide(api.World, request.Account).Status));
        });
        Stage("c", api => api.Subscribe(key, _ => { reached.Add("c"); return LibraryVote.Allow; }));
        Stage("b", api => broken = api.Subscribe(key, _ => { reached.Add("b"); throw new Exception("voter"); }));
        Stage("a", api => api.Subscribe(key, _ => { reached.Add("a"); return LibraryVote.Pass; }));
        Publish();

        void TryEntry(int account) => Step("entry", api =>
        {
            var result = admit.Decide(api.World, account);
            decisions.Add(result);
            if (!result.Succeeded || !result.Value) return;
            checkedAccounts.Add(account);
            if (account != 0) allowed.Add(account);
        });

        Step("entry", _ => Events.Post(new PublicRequest(7)));
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, Assert.Single(publicAttempts));
        Assert.Empty(reached);
        TryEntry(7);
        TryEntry(7);
        Assert.Equal(["a", "b", "a"], reached);
        Assert.Empty(checkedAccounts);
        Assert.Empty(allowed);
        Assert.Equal(LibrarySubscriptionState.Disabled, broken!.Readiness.State);
        broken.Dispose();
        TryEntry(0);
        TryEntry(7);
        Assert.Equal([false, false, true, true], decisions.Select(d => d.Value));
        Assert.Equal(["a", "b", "a", "a", "c", "a", "c"], reached);
        Assert.Equal([0, 7], checkedAccounts);
        Assert.Equal([7], allowed);
        Assert.Equal(("b", key.Id, LibraryStatus.ProviderFault), Assert.Single(Faults));
    }
}
