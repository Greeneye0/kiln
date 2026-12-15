// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryRuleTests : LibraryHarness
{
    [Fact]
    public void EmptyRulesStillValidateTheCallerInputAndWorldAndRecordTheirDefaults()
    {
        Plan(Package("market", "price/modifier trade/decision sold/notice"), Package("other", "unused"));
        var key = Modifier("market:api.price");
        LibraryModifierSource<int, int> price = default;
        LibraryDecisionSource<int> trade = default;
        LibraryNoticeSource<int> sold = default;
        var provider = Stage("market", api =>
        {
            price = api.Define(key);
            trade = api.Define(Decision("market:api.trade"));
            sold = api.Define(Notice("market:api.sold"));
        });
        Stage("other", api =>
        {
            var unused = Key("other:api.unused");
            // A method on Kiln.Api is not a handler owned by this package.
            Assert.Throws<InvalidOperationException>(() => api.Provide(unused, LibraryAnswer<int>.Accept));
            api.Provide(unused, static value => LibraryAnswer<int>.Accept(value));
        });
        Publish();
        LibraryWorld old = default;
        Step("market", api =>
        {
            old = api.World;
            var context = ExecutionContext.Capture();
            Assert.Equal(42, price.Apply(old, 1, 42).Value);
            Assert.True(trade.Decide(old, 1).Value);
            Assert.Equal(LibraryStatus.Success, sold.Publish(old, 1));
            Assert.Same(context, ExecutionContext.Capture());
            Assert.Equal(LibraryStatus.InvalidRequest, price.Apply(old, 1, -1).Status);
            Assert.Equal(LibraryStatus.InvalidRequest, trade.Decide(old, -1).Status);
            Assert.Equal(LibraryStatus.InvalidRequest, sold.Publish(old, -1));
        });
        Step("other", api => Assert.Equal(LibraryStatus.UnauthorizedOrigin, price.Apply(api.World, 1, 42).Status));
        Runtime.WorldChanged(LibraryRole.Authority, 2, "new");
        Step("market", api =>
        {
            Assert.Equal(LibraryStatus.StaleGeneration, price.Apply(old, 1, 42).Status);
            Assert.Equal(43, price.Apply(api.World, 1, 43).Value);
        });
        var member = provider.Members[key.Id];
        Assert.Equal(2, member.Calls);
        Assert.Equal(3, member.Refusals);
        Assert.Equal(0, member.Inside);
        Assert.Equal(LibraryStatus.Success, member.LastStatus);
        Assert.Equal("market", member.LastCaller);
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData("all", LibraryStatus.Success, "alpha,beta,gamma")]
    [InlineData("skip", LibraryStatus.Success, "alpha,gamma")]
    [InlineData("refuse", LibraryStatus.Rejected, "alpha,beta")]
    [InlineData("fault", LibraryStatus.Success, "alpha,beta,gamma")]
    [InlineData("world", LibraryStatus.StaleGeneration, "alpha")]
    [InlineData("last-fault", LibraryStatus.Success, "alpha,beta,gamma")]
    [InlineData("last-refusal", LibraryStatus.Rejected, "alpha,beta,gamma")]
    [InlineData("last-world", LibraryStatus.StaleGeneration, "alpha,beta,gamma")]
    public void RuleAdmissionIsHeldOnlyForTheActiveListenerAndDrainsOnEveryExit(
        string mode, LibraryStatus status, string expected)
    {
        string[] users = ["alpha", "beta", "gamma"];
        Plan([Package("market", "price/modifier"), .. users.Select(id => Package(id, uses: "market:price/modifier"))]);
        var key = Modifier("market:api.price");
        LibraryModifierSource<int, int> source = default;
        var provider = Stage("market", api => source = api.Define(key));
        var seen = new List<string>();
        LibrarySubscription? second = null;
        foreach (var id in users)
            Stage(id, api =>
            {
                var registration = api.Subscribe(key, (_, _, _) =>
                {
                    seen.Add(string.Join("+", users.Where(user => Owner(user).Inside != 0)));
                    if (id == "alpha" && mode == "skip") second!.Dispose();
                    if (id == "alpha" && mode == "world") Runtime.WorldChanged(LibraryRole.Authority, 2, "next");
                    if (id == "beta" && mode == "refuse") return LibraryChange<int>.Refuse();
                    if (id == "beta" && mode == "fault") throw new InvalidOperationException("retire this link");
                    if (id == "gamma" && mode == "last-fault") throw new InvalidOperationException("last link");
                    if (id == "gamma" && mode == "last-refusal") return LibraryChange<int>.Refuse();
                    if (id == "gamma" && mode == "last-world") Runtime.WorldChanged(LibraryRole.Authority, 2, "next");
                    return LibraryChange<int>.Pass();
                });
                if (id == "beta") second = registration;
            });
        Publish();
        LibraryResult<int> result = default;
        Step("market", api => result = source.Apply(api.World, 1, 10));
        Assert.Equal(status, result.Status);
        Assert.Equal(expected.Split(','), seen);
        Assert.Equal(mode is "fault" or "last-fault" ? 1 : 0, Faults.Count);
        Assert.All(users, id => Assert.Equal(0, Owner(id).Inside));
        Assert.Equal(0, provider.Inside);
        Assert.Equal(0, provider.Members[key.Id].Inside);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EvenADomainRefusalBelongsToTheWorldThatAdmittedIt(bool modifier)
    {
        Plan(Package("market", "quote price/modifier"), Package("shop", uses: "market:quote market:price/modifier"));
        var quote = Key("market:api.quote");
        var price = Modifier("market:api.price");
        LibraryBinding<int, int> binding = default;
        LibraryModifierSource<int, int> source = default;
        void Switch() => Runtime.WorldChanged(LibraryRole.Authority, 2, "new-world");
        Stage("market", api =>
        {
            api.Provide(quote, _ => { Switch(); return LibraryAnswer<int>.Reject(); });
            source = api.Define(price);
        });
        Stage("shop", api =>
        {
            binding = api.Bind(quote);
            api.Subscribe(price, (_, _, _) => { Switch(); return LibraryChange<int>.Refuse(); });
        });
        Publish();
        LibraryResult<int> result = default;
        void Run() => Step(modifier ? "market" : "shop", api =>
            result = modifier ? source.Apply(api.World, 1, 5) : binding.TryCall(api.World, 5));
        Run();
        Assert.Equal(LibraryStatus.StaleGeneration, result.Status);
        Assert.Equal(LibraryOutcome.Uncertain, result.Outcome);
        Run();
        Assert.Equal(LibraryStatus.Rejected, result.Status);
        Assert.Equal(LibraryOutcome.Completed, result.Outcome);
        Assert.Empty(Faults);
    }

    [Fact]
    public void RetiringTheCallerDuringANestedRuleClosesAdmissionToLaterListeners()
    {
        Plan(Package("market", "quote price/modifier"), Package("shop", uses: "market:quote"),
            Package("guild", uses: "market:price/modifier"));
        var key = Modifier("market:api.price");
        var quote = Key("market:api.quote");
        LibraryModifierSource<int, int> price = default;
        LibraryBinding<int, int> purchase = default;
        LibraryResult<int> nested = default;
        Stage("market", api =>
        {
            price = api.Define(key);
            api.Provide(quote, n =>
            {
                nested = price.Apply(api.World, n, n);
                return LibraryAnswer<int>.Reject();
            });
        });
        Stage("shop", api => purchase = api.Bind(quote));
        int first = 0, last = 0;
        Stage("guild", api =>
        {
            api.Subscribe(key, (_, _, value) =>
            {
                if (++first == 1) Owner("shop").Close();
                return LibraryChange<int>.Replace(value + 1);
            });
            api.Subscribe(key, (_, _, value) => { last++; return LibraryChange<int>.Replace(value + 2); });
        });
        Publish();
        Step("shop", api => Assert.Equal(LibraryStatus.Rejected, purchase.TryCall(api.World, 7).Status));
        Assert.Equal((1, 0), (first, last));
        Assert.Equal(LibraryStatus.StaleGeneration, nested.Status);
        Assert.Equal(LibraryOutcome.Uncertain, nested.Outcome);
        Step("market", api => Assert.Equal(10, price.Apply(api.World, 7, 7).Value));
        Assert.Equal((2, 1), (first, last));
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompositionFollowsPointsConstraintsStableTiesAndCycleFallback(bool reverse)
    {
        var packages = new[] { "zeta", "alpha", "beta" }.Select(id => Package(id, uses: "market:price/modifier")).ToArray();
        Plan([Package("market", "price/modifier"), .. packages]);
        var key = Modifier("market:api.price");
        LibraryModifierSource<int, int> source = default;
        var provider = Stage("market", owner => source = owner.Define(key));
        var calls = new List<string>();
        var handles = new Dictionary<string, LibrarySubscription>();
        void Listen(string id, ModLibraries api, PointOrder order)
        {
            handles[id] = api.Subscribe(key, (subject, initial, current) =>
            {
                calls.Add($"{id} {subject} {initial} {current}");
                return LibraryChange<int>.Replace(current + 1);
            }, order);
        }
        foreach (var c in reverse ? packages.Reverse() : packages)
            Stage(c.Id, api => Listen(c.Id, api, c.Id == "zeta" ? new PointOrder { Before = ["alpha"] } : PointOrder.Default));
        Publish();
        Step("market", a => Assert.Equal(13, source.Apply(a.World, 1, 10).Value));
        Assert.Equal(["beta 1 10 10", "zeta 1 10 11", "alpha 1 10 12"], calls);
        handles["alpha"].Dispose();
        Step("alpha", api => Listen("alpha", api, new PointOrder { Before = ["zeta", "/private/name", "alpha"] }));
        Assert.True(provider.Members[key.Id].Cycle);
        calls.Clear();
        Step("market", a => Assert.Equal(13, source.Apply(a.World, 2, 10).Value));
        Assert.Equal(["alpha 2 10 10", "beta 2 10 11", "zeta 2 10 12"], calls);
        var reports = LibraryRuntime.Reports(Runtime,
            [new() { Directory = Root, Key = "market", Manifest = provider.Mod.Manifest, Mod = provider.Mod }],
            LibraryManifest.FixtureApi, "1", ManifestSide.Server);
        var note = Assert.Single(reports[Root].Members);
        Assert.True(note.Cycle);
        Assert.Contains("cycle", note.Remedy);
        Assert.Equal(["alpha", "beta", "zeta"], note.Order.Select(o => o.Owner));
        Assert.Equal(["zeta"], note.Order[0].Before);
        Assert.Equal(2, note.Order[0].UnmatchedBefore);
        Assert.Equal(0, note.Order[0].UnmatchedAfter);
        Assert.DoesNotContain("/private", reports[Root].Json()!.ToJsonString());
        Assert.Empty(Faults);
    }

    [Fact]
    public void SnapshotReportsClippingWithoutLimitingOrReorderingHandlers()
    {
        Plan([Package("market", "price/modifier"), Package("beta", uses: "market:price/modifier")]);
        var key = Modifier("market:api.price");
        LibraryModifierSource<int, int> source = default;
        var p = Stage("market", owner => source = owner.Define(key));
        Stage("beta", api =>
        {
            for (var i = 0; i < 35; i++)
                api.Subscribe(key, (_, _, value) => LibraryChange<int>.Replace(value + 1));
        });
        Publish();
        Step("market", a => Assert.Equal(36, source.Apply(a.World, 1, 1).Value));
        var reports = LibraryRuntime.Reports(Runtime,
            [new() { Directory = Root, Key = "market", Manifest = p.Mod.Manifest, Mod = p.Mod }],
            LibraryManifest.FixtureApi, "1", ManifestSide.Server);
        var fact = Assert.Single(reports[Root].Members);
        Assert.True(fact.Truncated);
        Assert.Equal(32, fact.Order.Length);
        Assert.All(fact.Order, row => Assert.Equal(1, row.Calls));
        Assert.Equal(35, p.Members[key.Id].Chain.Length);
    }

    [Fact]
    public void AWorldTransitionDuringAChainCannotReturnADomainRefusalOrPublishAnOldValue()
    {
        Plan(Package("market", "price/modifier"), Package("member", uses: "market:price/modifier"));
        var key = Modifier("market:api.price");
        LibraryModifierSource<int, int> source = default;
        Stage("market", owner => source = owner.Define(key));
        int first = 0, next = 0;
        Stage("member", api =>
        {
            api.Subscribe(key, (_, _, _) =>
            {
                if (++first == 1) Runtime.WorldChanged(LibraryRole.Authority, 2, "new-world");
                return LibraryChange<int>.Pass();
            });
            api.Subscribe(key, (_, _, value) =>
            {
                if (++next == 1) Runtime.WorldChanged(LibraryRole.Authority, 3, "last-world");
                return LibraryChange<int>.Replace(value + 1);
            });
        });
        Publish();
        for (int call = 1; call <= 2; ++call)
        {
            Step("market", api =>
            {
                var result = source.Apply(api.World, 1, 5);
                Assert.Equal(LibraryStatus.StaleGeneration, result.Status);
                Assert.Equal(LibraryOutcome.Uncertain, result.Outcome);
                Assert.Contains("Do not replay", result.Remedy);
                Assert.Throws<InvalidOperationException>(() => result.Value);
            });
            Assert.Equal((call, call - 1), (first, next));
        }
        Step("market", api => Assert.Equal(6, source.Apply(api.World, 1, 5).Value));
        Assert.Equal((3, 2), (first, next));
        Assert.Empty(Faults);
    }

    [Fact]
    public void BrokenProposalsKeepTheLastValueAndRefusalStopsTheChain()
    {
        Plan(Package("market", "price/modifier"), Package("member", uses: "market:price/modifier"));
        var key = Modifier("market:api.price");
        LibraryModifierSource<int, int> source = default;
        Stage("market", owner => source = owner.Define(key));
        var seen = new List<int>();
        LibrarySubscription? refused = null;
        Stage("member", a =>
        {
            a.Subscribe(key, (_, _, v) => LibraryChange<int>.Replace(v + 1));
            a.Subscribe(key, (_, _, _) => LibraryChange<int>.Replace(-1));
            a.Subscribe(key, (_, _, _) => throw new Exception("bad link"));
            a.Subscribe(key, (_, _, v) => { seen.Add(v); return LibraryChange<int>.Pass(); });
            refused = a.Subscribe(key, (_, _, _) => LibraryChange<int>.Refuse());
            a.Subscribe(key, (_, _, v) => LibraryChange<int>.Replace(v + 2));
        });
        Publish();
        Step("market", a =>
        {
            Assert.Equal(LibraryStatus.InvalidRequest, source.Apply(a.World, 1, -1).Status);
            Assert.Equal(LibraryStatus.Rejected, source.Apply(a.World, 1, 5).Status);
            refused!.Dispose();
            Assert.Equal(8, source.Apply(a.World, 1, 5).Value);
        });
        Assert.Equal([6, 6], seen);
        Assert.Equal([LibraryStatus.InvalidResponse, LibraryStatus.ProviderFault], Faults.Select(x => x.Status));
        Assert.All(Faults, x => Assert.Equal("member", x.Owner));
    }

    [Fact]
    public void VoteDefaultsDecisivenessStickyFailureAndWithdrawal()
    {
        Plan(Package("travel", "board/decision"), Package("tickets", uses: "travel:board/decision"));
        var key = Decision("travel:api.board");
        LibraryDecisionSource<int> board = default;
        Stage("travel", a => board = a.Define(key));
        var attempts = 0;
        var late = 0;
        LibrarySubscription? broken = null;
        Stage("tickets", a =>
        {
            a.Subscribe(key, player => player == 1 ? LibraryVote.Deny : player == 2 ? LibraryVote.Allow : LibraryVote.Pass);
            broken = a.Subscribe(key, player =>
            {
                attempts++;
                return player == 0 ? LibraryVote.Pass : throw new Exception("voter");
            });
            a.Subscribe(key, _ => { late++; return LibraryVote.Pass; });
        });
        Publish();
        Step("travel", a =>
        {
            Assert.True(board.Decide(a.World, 0).Value);
            Assert.False(board.Decide(a.World, 1).Value);
            Assert.True(board.Decide(a.World, 2).Value);
            Assert.False(board.Decide(a.World, 3).Value);
            Assert.False(board.Decide(a.World, 0).Value);
            Assert.True(board.Decide(a.World, 2).Value);
            Assert.Equal(1, late);
            broken!.Dispose();
            broken.Dispose();
            Assert.True(board.Decide(a.World, 0).Value);
        });
        Assert.Equal(2, attempts);
        Assert.Equal(2, late);
        Assert.Equal("tickets", Assert.Single(Faults).Owner);
    }

    [Fact]
    public void ASubscriberCanWithdrawAndAddWithoutChangingTheCapturedDispatch()
    {
        Plan(Package("market", "quoted/notice"), Package("shop", uses: "market:quoted/notice"));
        var key = Notice("market:api.quoted");
        LibraryNoticeSource<int> publish = default;
        Stage("market", a => publish = a.Define(key));
        var seen = new List<string>();
        LibrarySubscription? first = null, second = null;
        LibraryStatus stolen = default;
        Stage("shop", a =>
        {
            first = a.Subscribe(key, v =>
            {
                seen.Add("first " + v);
                stolen = publish.Publish(a.World, 999);
                first!.Dispose();
                second!.Dispose();
                a.Subscribe(key, n => seen.Add("added " + n));
            });
            second = a.Subscribe(key, _ => seen.Add("removed"));
            a.Subscribe(key, _ => throw new Exception("observer"));
            a.Subscribe(key, n => seen.Add("last " + n));
        });
        Publish();
        Step("market", a =>
        {
            Assert.Equal(LibraryStatus.Success, publish.Publish(a.World, 1));
            Assert.Equal(LibraryStatus.Success, publish.Publish(a.World, 2));
        });
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, stolen);
        Assert.Equal(["first 1", "last 1", "last 2", "added 2"], seen);
        Assert.Equal("shop", Assert.Single(Faults).Owner);
    }
}
