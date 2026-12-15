// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryFrameTests : LibraryHarness
{
    private sealed class PublicFact : KilnEvent;

    [Theory]
    [InlineData("none")]
    [InlineData("b")]
    [InlineData("c")]
    [InlineData("posted")]
    [InlineData("d")]
    public void NestedCallsAndDeferredWorkChargeOnlyTheDirectOwnerAndRestoreTheOuterFrame(string fail)
    {
        Plan(Package("a", uses: "b:quote"), Package("b", "quote", "c:total"),
            Package("c", "total", "d:read"), Package("d", "read"));
        var quote = Key("b:api.quote");
        var total = Key("c:api.total");
        var read = Key("d:api.read");
        LibraryBinding<int, int> ab = default, bc = default, cd = default;
        LibraryResult<int> deferred = default;
        var seen = new List<string>();
        void Record(ModLibraries api, string where)
        {
            var current = ModContext.CurrentMod;
            seen.Add($"{where}:{api.Origin}:{api.Caller}:{current?.Info.Id}:{ModAttribution.FlowedMod?.Info.Id}:" +
                $"{ReferenceEquals(current?.Scheduler.SynchronizationContext, SynchronizationContext.Current)}:{Events.DecidedBy}");
        }
        Stage("d", api => api.Provide(read, value =>
        {
            Record(api, "d");
            Events.DecidedBy = 100;
            if (fail == "d") throw new InvalidOperationException("secret");
            return LibraryAnswer<int>.Accept(value + 2);
        }));
        Stage("c", api =>
        {
            cd = api.Bind(read);
            api.Provide(total, value =>
            {
                Record(api, "c");
                Events.DecidedBy = 88;
                if (fail == "c") throw new InvalidOperationException("secret");
                api.Post(api.World, world =>
                {
                    Record(api, "later");
                    if (fail == "posted") throw new InvalidOperationException("secret");
                    Events.DecidedBy = 99;
                    deferred = cd.TryCall(world, value);
                    Record(api, "returned");
                });
                return LibraryAnswer<int>.Accept(value + 1);
            });
        });
        Stage("b", api =>
        {
            bc = api.Bind(total);
            api.Provide(quote, value =>
            {
                Record(api, "b");
                Events.DecidedBy = 77;
                var reply = bc.TryCall(api.World, value);
                Record(api, "back");
                if (fail == "b") throw new InvalidOperationException("secret");
                return reply.Succeeded ? LibraryAnswer<int>.Accept(reply.Value + 1) : LibraryAnswer<int>.Reject();
            });
        });
        Stage("a", api => ab = api.Bind(quote));
        Publish();
        Events.DecidedBy = 12;
        var old = SynchronizationContext.Current;
        try
        {
            Step("a", api =>
            {
                var answer = ab.TryCall(api.World, 9);
                Record(api, "a");
                if (fail == "b") Assert.Equal(LibraryStatus.ProviderFault, answer.Status);
                else if (fail == "c") Assert.Equal(LibraryStatus.Rejected, answer.Status);
                else Assert.Equal(11, answer.Value);
            });
            var b = Assert.Single(Owner("b").Members.Values);
            var c = Assert.Single(Owner("c").Members.Values);
            var d = Assert.Single(Owner("d").Members.Values);
            Assert.True(b.Elapsed > 0 && c.Elapsed > 0 && b.Elapsed >= c.Elapsed);
            var earlier = (b.Elapsed, c.Elapsed);
            Assert.Equal(0, d.Elapsed);
            Step("c", api => Record(api, "fresh"));
            Assert.Equal(earlier, (b.Elapsed, c.Elapsed));
            Assert.Equal(12UL, Events.DecidedBy);
            Assert.Same(old, SynchronizationContext.Current);
            Assert.Null(ModContext.CurrentMod);
            Assert.Null(ModAttribution.FlowedMod);
            Assert.Equal(["b:a:a:b:b:True:12", "c:a:b:c:c:True:77", "back:a:a:b:b:True:77", "a:a::a:a:True:12"], seen.Take(4));
            if (fail != "c") Assert.Equal("later:a::c:c:True:12", seen[4]);
            if (fail is "posted" or "c")
            {
                Assert.Equal(0, d.Calls);
                Assert.Equal(0, d.Elapsed);
            }
            else
            {
                Assert.Equal(["d:a:c:d:d:True:99", "returned:a::c:c:True:99"], seen.Skip(5).Take(2));
                Assert.Equal(1, d.Calls);
                Assert.True(d.Elapsed > 0);
                Assert.Equal("c", d.LastCaller);
                Assert.Equal(fail == "d" ? LibraryStatus.ProviderFault : LibraryStatus.Success, deferred.Status);
                if (fail != "d") Assert.Equal(11, deferred.Value);
            }
            Assert.Equal("fresh:c::c:c:True:12", seen[^1]);
            if (fail == "none") Assert.Empty(Faults);
            else Assert.Equal(fail == "posted" ? "c" : fail, Assert.Single(Faults).Owner);
        }
        finally { Events.DecidedBy = 0; }
    }

    [Fact]
    public void AQueryCannotDebitDirectlyViaEventOrViaScopedPosting()
    {
        Plan(Package("bank", "debit/call/mutation"), Package("market", "quote", "bank:debit/call/mutation"),
            Package("buyer", uses: "market:quote"));
        var debit = Key("bank:api.debit");
        var quote = Key("market:api.quote");
        LibraryBinding<int, int> payment = default, price = default;
        var attempts = new List<LibraryStatus>();
        var debits = 0;
        Stage("bank", a => a.Provide(debit, value => { debits++; return LibraryAnswer<int>.Accept(value); }));
        Stage("market", api =>
        {
            payment = api.Bind(debit);
            Events.On<PublicFact>(_ => attempts.Add(payment.TryCall(api.World, 1).Status));
            api.Provide(quote, value =>
            {
                attempts.Add(payment.TryCall(api.World, 1).Status);
                Events.Post(new PublicFact());
                api.Post(api.World, world => attempts.Add(payment.TryCall(world, 1).Status));
                return LibraryAnswer<int>.Accept(value);
            });
        });
        Stage("buyer", a => price = a.Bind(quote));
        Publish();
        Step("buyer", a => Assert.Equal(5, price.TryCall(a.World, 5).Value));
        Step("market", api =>
        {
            Assert.Equal(0, debits);
            Assert.Equal(3, attempts.Count);
            Assert.All(attempts, s => Assert.Equal(LibraryStatus.EffectViolation, s));
            Assert.True(payment.TryCall(api.World, 1).Succeeded);
        });
        Assert.Equal(1, debits);
        Assert.Empty(Faults);
    }

    [Fact]
    public void ReplayedLifecycleEventCannotGiveEvenItsOwnProviderAuthority()
    {
        Plan(Package("travel", "board/decision"), Package("tickets", uses: "travel:board/decision"));
        var board = Decision("travel:api.board");
        LibraryDecisionSource<int> source = default;
        var attempts = new List<LibraryStatus>();
        var votes = 0;
        Stage("travel", a =>
        {
            source = a.Define(board);
            Events.On<ServerStartedEvent>(_ =>
            {
                attempts.Add(source.Decide(a.World, 1).Status);
                attempts.Add(a.Post(a.World, w => source.Decide(w, 1)));
                Events.Post(new PublicFact());
            });
            Events.On<PublicFact>(_ => attempts.Add(source.Decide(a.World, 1).Status));
        });
        Stage("tickets", a => a.Subscribe(board, _ => { votes++; return LibraryVote.Allow; }));
        Publish();
        var replay = new ServerStartedEvent(1, "world-started");
        Step("travel", a =>
        {
            Events.Post(replay);
            Events.Enqueue(replay);
        });
        Runtime.WorldChanged(LibraryRole.Authority, 0, null);
        Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
        Step("travel", a =>
        {
            Events.DrainQueued();
            Assert.Equal(0, votes);
            Assert.True(source.Decide(a.World, 1).Value);
        });
        Assert.Equal(6, attempts.Count);
        Assert.All(attempts, s => Assert.Equal(LibraryStatus.UnauthorizedOrigin, s));
        Assert.Equal(1, votes);
        Assert.Empty(Faults);
    }

    [Fact]
    public void NoInheritedWorkerPrivilegeAndNoStaleFactoryOrQueuedWork()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"));
        var key = Key("market:api.quote");
        var calls = 0;
        Stage("market", a => a.Provide(key, value => { calls++; return LibraryAnswer<int>.Accept(value); }));
        LibraryBinding<int, int> binding = default;
        var shop = Stage("shop", a => binding = a.Bind(key));
        Publish();
        var posted = 0;
        LibraryWorld old = default;
        LibraryStatus worker = default;
        Step("shop", api =>
        {
            old = api.World;
            Assert.Equal(LibraryStatus.Success, api.Post(old, _ => posted++));
            var thread = new Thread(() => worker = binding.TryCall(old, 1).Status);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(2)));
        });
        Assert.Equal(LibraryStatus.WrongThread, worker);
        Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, shop.Capture().Status);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, shop.Post(old, _ => posted++));
        Step("shop", api =>
        {
            Assert.Equal(LibraryStatus.StaleGeneration, binding.TryCall(old, 1).Status);
            Assert.Equal(LibraryStatus.Success, binding.TryCall(api.World, 2).Status);
        });
        Assert.Equal(0, posted);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void LosingAWorldIdentityRequiresAFreshProofAndNeverReusesAnOldToken()
    {
        Plan(Package("market", "quote"));
        Stage("market", api => api.Provide(Key("market:api.quote"), value => LibraryAnswer<int>.Accept(value)));
        Publish();
        Step("market", api => Assert.Equal(LibraryStatus.Success, api.World.Status));
        Runtime.WorldChanged(LibraryRole.Authority, 1, null);
        Runtime.WorldChanged(LibraryRole.Authority, 1, "world-b");
        Step("market", api => Assert.Equal(LibraryStatus.Pending, api.World.Status));
        Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
        Step("market", api => Assert.Equal(LibraryStatus.Success, api.World.Status));
        Runtime.WorldChanged(LibraryRole.Authority, 1, "world-a");
        Step("market", api => Assert.Equal(LibraryStatus.Pending, api.World.Status));
    }
}
