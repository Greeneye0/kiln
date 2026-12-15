// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Collections.Frozen;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryContinuationTests : LibraryHarness
{
    [Theory]
    [InlineData(LibraryRole.None, true)]
    [InlineData(LibraryRole.None, false)]
    [InlineData(LibraryRole.Authority, true)]
    [InlineData(LibraryRole.Authority, false)]
    [InlineData(LibraryRole.Client, true)]
    [InlineData(LibraryRole.Client, false)]
    public void EachRoleDrainsItsOwnPostsInOrderAcrossTheOtherWorldsReplacement(LibraryRole replace, bool clientFirst)
    {
        Plan(Package("board", "changed/notice", both: true));
        var changed = Notice("board:api.changed");
        var owner = Stage("board", api => api.Define(changed));
        Publish();
        Runtime.WorldChanged(LibraryRole.Client, 1, "joined");
        var seen = new List<int>();
        void Send(LibraryRole role, int first)
        {
            Step("board", api =>
            {
                foreach (int n in new[] { first, first + 1 })
                    Assert.Equal(LibraryStatus.Success, api.Post(api.World, world =>
                        seen.Add(world.Role == role && api.World.Role == role ? n : -1)));
            }, role);
        }
        Send(LibraryRole.Authority, 1);
        Send(LibraryRole.Client, 3);
        Assert.Empty(seen);
        Assert.Equal(4, owner.Pending.Count);
        if (replace != LibraryRole.None) Runtime.WorldChanged(replace, 2, "other");
        Assert.Equal(replace == LibraryRole.None ? 4 : 2, owner.Pending.Count);

        var expected = new List<int>();
        void Drain(LibraryRole role, int first)
        {
            Step("board", _ => { }, role);
            if (role != replace) expected.AddRange([first, first + 1]);
            Assert.Equal(expected, seen);
        }
        if (clientFirst) Drain(LibraryRole.Client, 3);
        Drain(LibraryRole.Authority, 1);
        if (!clientFirst) Drain(LibraryRole.Client, 3);
        Assert.Empty(owner.Pending);
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData("keep", 2)]
    [InlineData("dispose", 1)]
    [InlineData("dispose", 2)]
    [InlineData("dispose", 63)]
    [InlineData("unload", 2)]
    [InlineData("unload", 63)]
    public void CancelingTheTailOfADrainKeepsFreshIndependentPostsInOrder(string mode, int pending)
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var arrived = Notice("station:api.arrived");
        LibraryNoticeSource<int> source = default;
        LibrarySubscription? listener = null;
        var seen = new List<int>();
        var accepted = new List<LibraryStatus>();
        var station = Stage("station", api => source = api.Define(arrived));
        Stage("board", api =>
        {
            listener = api.Subscribe(arrived, count =>
            {
                for (int i = 0; i < count; i++)
                    accepted.Add(api.Post(api.World, _ => seen.Add(-1)));
            });
        });
        Publish();

        // Independent work is first in Board's queue. As it runs it may
        // cancel the remaining entries and reuse those slots immediately.
        Step("board", api => accepted.Add(api.Post(api.World, world =>
        {
            seen.Add(0);
            if (mode == "dispose") listener!.Dispose();
            if (mode == "unload") station.Close();
            foreach (int value in new[] { 1, 2, 3, 4 })
                accepted.Add(api.Post(world, _ => seen.Add(value)));
        })));
        Step("station", api => Assert.Equal(LibraryStatus.Success, source.Publish(api.World, pending)));
        Assert.Equal(pending + 1, Owner("board").Pending.Count);
        Step("board", _ => { });
        var expected = new List<int> { 0 };
        if (mode == "keep") expected.AddRange(Enumerable.Repeat(-1, pending));
        Assert.Equal(expected, seen);
        Assert.Equal(pending + 5, accepted.Count);
        Assert.All(accepted, status => Assert.Equal(LibraryStatus.Success, status));
        Assert.Equal(4, Owner("board").Pending.Count);
        Step("board", _ => { });
        Assert.Equal(expected.Concat([1, 2, 3, 4]), seen);
        Assert.Empty(Owner("board").Pending);
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WithdrawingAnAncestorInterruptsOnlyItsDependentNotifications(bool deferred, bool withdraw)
    {
        Plan(Package("station", "arrived/notice"), Package("board", "displayed/notice", "station:arrived/notice"),
            Package("journal", uses: "station:arrived/notice"), Package("screen", uses: "board:displayed/notice"));
        var arrived = Notice("station:api.arrived");
        var displayed = Notice("board:api.displayed");
        LibraryNoticeSource<int> announce = default, display = default;
        LibrarySubscription? board = null;
        var notifications = new List<string>();
        var outcomes = new List<LibraryStatus>();
        Stage("station", api => announce = api.Define(arrived));
        Stage("board", api =>
        {
            display = api.Define(displayed);
            board = api.Subscribe(arrived, n =>
            {
                void Send(LibraryWorld world) => outcomes.Add(display.Publish(world, n));
                if (deferred) Assert.Equal(LibraryStatus.Success, api.Post(api.World, Send));
                else Send(api.World);
            });
        });
        Stage("journal", api => api.Subscribe(arrived, n => notifications.Add("journal " + n)));
        Stage("screen", api =>
        {
            api.Subscribe(displayed, n =>
            {
                if (withdraw && n == 1) board!.Dispose();
                notifications.Add("first finished " + n);
            });
            api.Subscribe(displayed, n => notifications.Add("next " + n));
        });
        Publish();
        Step("station", api => Assert.Equal(LibraryStatus.Success, announce.Publish(api.World, 1)));
        Step("board", api => Assert.Equal(LibraryStatus.Success, display.Publish(api.World, 2)));
        Assert.Equal([withdraw ? LibraryStatus.StaleGeneration : LibraryStatus.Success], outcomes);
        var expected = new List<string> { "first finished 1" };
        if (!withdraw) expected.Add("next 1");
        expected.Insert(deferred ? 0 : expected.Count, "journal 1");
        expected.AddRange(["first finished 2", "next 2"]);
        Assert.Equal(expected, notifications);
        Assert.Empty(Faults);
    }

    [Fact]
    public void WithdrawingALinkReleasesItsEntireQueueBudgetImmediately()
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var arrived = Notice("station:api.arrived");
        LibraryNoticeSource<int> source = default;
        LibrarySubscription? listener = null;
        var statuses = new List<LibraryStatus>();
        int first = 0, other = 0;
        Stage("station", api => source = api.Define(arrived));
        Stage("board", api =>
        {
            listener = api.Subscribe(arrived, _ =>
            {
                for (var i = 0; i < 65; ++i) statuses.Add(api.Post(api.World, _ => first++));
            });
            api.Subscribe(arrived, _ =>
            {
                listener!.Dispose();
                statuses.Add(api.Post(api.World, _ => other++));
            });
        });
        Publish();
        Step("station", api => source.Publish(api.World, 1));
        Assert.Equal(66, statuses.Count);
        Assert.All(statuses.Take(64), s => Assert.Equal(LibraryStatus.Success, s));
        Assert.Equal([LibraryStatus.QueueFull, LibraryStatus.Success], statuses.Skip(64));
        Assert.Single(Owner("board").Pending);
        Step("board", _ => { });
        Assert.Equal((0, 1), (first, other));
        Assert.Empty(Faults);
    }

    [Fact]
    public void AChainOfPostsCannotCaptureUnboundedSubscriptionsAcrossTurns()
    {
        const int count = 97;
        var names = Enumerable.Range(0, count).Select(i => $"n{i}/notice").ToArray();
        Plan(Package("station", "emit " + string.Join(' ', names)),
            Package("board", uses: "station:emit " + string.Join(' ', names.Select(s => "station:" + s))));
        var emit = Key("station:api.emit");
        var keys = Enumerable.Range(0, count).Select(i => Notice($"station:api.n{i}")).ToArray();
        var signals = new List<LibraryNoticeSource<int>>();
        var statuses = new List<LibraryStatus>();
        Stage("station", api =>
        {
            foreach (var key in keys) signals.Add(api.Define(key));
            api.Provide(emit, n =>
            {
                signals[n].Publish(api.World, n);
                return LibraryAnswer<int>.Accept(n);
            });
        });
        Stage("board", api =>
        {
            var relay = api.Bind(emit);
            foreach (var key in keys)
                api.Subscribe(key, n => statuses.Add(api.Post(api.World, world => relay.TryCall(world, n + 1))));
        });
        Publish();
        Step("station", api => signals[0].Publish(api.World, 0));
        for (var i = 1; i < count; ++i) Step("board", _ => { });
        Assert.Equal(count, statuses.Count);
        Assert.All(statuses.Take(count - 1), s => Assert.Equal(LibraryStatus.Success, s));
        Assert.Equal(LibraryStatus.DepthExceeded, statuses[^1]);
        Assert.Empty(Owner("board").Pending);
        Assert.Empty(Faults);
    }

    [Fact]
    public void APeerQueryAndItsHelperCannotCreateUnscopedWorkForALaterConnection()
    {
        var stall = LibraryManifestTests.Candidate(LibraryVectorTests.Fixture("peers/stall"));
        var signs = LibraryManifestTests.Candidate(LibraryVectorTests.Fixture("peers/signs"));
        Plan(stall, signs);
        var amount = new LibraryCall<uint, string>("signs:api.amount", Shape("signs:api.amount"));
        var display = new LibraryCall<uint, string>("stall:api.display", Shape("stall:api.display"));
        var clients = new Dictionary<string, LibraryPeerPackage>
        {
            ["stall"] = new("1.1.2", ModSide.Client, new string('a', 64)),
            ["signs"] = new("1.0.0", ModSide.Client, new string('b', 64)),
        }.ToFrozenDictionary();
        var digest = LibraryPeerPlan.Digest([], clients.Select(p => KeyValuePair.Create(p.Key, p.Value.Hash)));
        var channels = new Dictionary<string, int> { ["orchard:stall.prices"] = 1 }.ToFrozenDictionary();
        var posted = new List<LibraryStatus>();
        var results = new List<string>();
        Stage("signs", api => api.Provide(amount, n =>
        {
            posted.Add(api.Post(api.World, _ => results.Add("unscoped helper")));
            return LibraryAnswer<string>.Accept(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }), clients["signs"].Hash);
        Stage("stall", api =>
        {
            var number = api.Bind(amount);
            api.Provide(display, n =>
            {
                posted.Add(api.Post(api.World, _ => results.Add("unscoped query")));
                return LibraryAnswer<string>.Accept(number.TryCall(api.World, n).Value + " gold");
            });
        }, clients["stall"].Hash);
        Publish();
        Runtime.WorldChanged(LibraryRole.Client, 7, "joined");
        var proof = Runtime.CapturePeer(LibraryEndpoint.JoinedClient, new("server", digest, clients, channels, "test"));
        Assert.NotNull(proof);
        var member = stall.Manifest!.Libraries!.Provides["stall:api.display"];
        var port = new LibraryPeerPort("orchard:stall.prices", 1, member.Id, member.Major, member.Fingerprint);
        Assert.True(Runtime.AttachPeerQuery<uint, string>(proof, port, query =>
        {
            if (results.Count == 0) results.Add(query(12).Value);
        }));
        Step("stall", api => posted.Add(api.Post(api.World, _ => results.Add("local"))), LibraryRole.Client);
        Step("signs", _ => { }, LibraryRole.Client);
        Step("stall", _ => { }, LibraryRole.Client);
        Assert.Equal([LibraryStatus.UnauthorizedOrigin, LibraryStatus.UnauthorizedOrigin, LibraryStatus.Success], posted);
        Assert.Equal(["12 gold", "local"], results);
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData("retained")]
    [InlineData("unsubscribed")]
    [InlineData("failed")]
    [InlineData("unsubscribedLater")]
    public void DeferredWorkKeepsTheActualListenerEvenAcrossASecondPost(string mode)
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var arrived = Notice("station:api.arrived");
        LibraryNoticeSource<int> source = default;
        LibrarySubscription? first = null;
        var trace = new List<string>();
        var posted = new List<LibraryStatus>();
        Stage("station", api => source = api.Define(arrived));
        Stage("board", api =>
        {
            first = api.Subscribe(arrived, _ =>
            {
                posted.Add(api.Post(api.World, world =>
                {
                    trace.Add("one");
                    posted.Add(api.Post(world, _ => trace.Add("two")));
                }));
                if (mode == "failed") throw new InvalidOperationException("after scheduling");
            });
            api.Subscribe(arrived, _ => posted.Add(api.Post(api.World, _ => trace.Add("other"))));
        });
        Publish();
        LibraryStatus delivered = default;
        Step("station", api => delivered = source.Publish(api.World, 1));
        Assert.Equal(LibraryStatus.Success, delivered);
        Assert.Equal([LibraryStatus.Success, LibraryStatus.Success], posted);
        if (mode == "unsubscribed") first!.Dispose();
        Step("board", _ => { });
        if (mode == "unsubscribedLater") first!.Dispose();
        Step("board", _ => { });
        string[] expected = mode switch
        {
            "retained" => ["one", "other", "two"],
            "unsubscribedLater" => ["one", "other"],
            _ => ["other"],
        };
        Assert.Equal(expected, trace);
        Assert.Equal(mode == "failed" ? 1 : 0, Faults.Count);
        Assert.True(Owner("board").Ready);
        Assert.Empty(Owner("board").Pending);
    }

    [Fact]
    public void ADisposedListenerCannotQueueMoreWorkOrLeaveWorkInAnotherParticipant()
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice archive:copy"),
            Package("archive", "copy"));
        var arrived = Notice("station:api.arrived");
        var copy = Key("archive:api.copy");
        LibraryNoticeSource<int> source = default;
        LibrarySubscription? ticket = null;
        LibraryStatus before = default, after = default, reply = default;
        var runs = 0;
        Stage("station", api => source = api.Define(arrived));
        Stage("archive", api => api.Provide(copy, n =>
        {
            before = api.Post(api.World, _ => runs++);
            return LibraryAnswer<int>.Accept(n);
        }));
        Stage("board", api =>
        {
            var log = api.Bind(copy);
            ticket = api.Subscribe(arrived, n =>
            {
                reply = log.TryCall(api.World, n).Status;
                ticket!.Dispose();
                after = api.Post(api.World, _ => runs++);
            });
        });
        Publish();
        Step("station", api => source.Publish(api.World, 1));
        Assert.Equal(LibraryStatus.Success, reply);
        Assert.Equal(LibraryStatus.Success, before);
        Assert.Equal(LibraryStatus.StaleGeneration, after);
        Assert.Empty(Owner("archive").Pending);
        Step("board", _ => { });
        Step("archive", _ => { });
        Assert.Equal(0, runs);
        Assert.Empty(Faults);
    }

    [Fact]
    public void ARejectedProposalDoesNotPoisonAnUnrelatedQueueButAProviderFaultClosesItsOwn()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"));
        var key = Key("market:api.quote");
        LibraryBinding<int, int> purchase = default;
        var seen = new List<int>();
        var posted = new List<LibraryStatus>();
        Stage("market", api => api.Provide(key, n =>
        {
            posted.Add(api.Post(api.World, _ => seen.Add(n)));
            if (n == 2) throw new InvalidOperationException("after scheduling");
            return LibraryAnswer<int>.Reject();
        }));
        Stage("shop", api => purchase = api.Bind(key));
        Publish();
        var outcomes = new List<LibraryStatus>();
        Step("shop", api => outcomes.Add(purchase.TryCall(api.World, 1).Status));
        Step("market", api => posted.Add(api.Post(api.World, _ => seen.Add(3))));
        Step("shop", api => outcomes.Add(purchase.TryCall(api.World, 2).Status));
        Step("market", _ => { });
        Assert.Equal([LibraryStatus.Rejected, LibraryStatus.ProviderFault], outcomes);
        Assert.Equal([LibraryStatus.Success, LibraryStatus.Success, LibraryStatus.Success], posted);
        Assert.Equal([1, 3], seen);
        Assert.Equal("market", Assert.Single(Faults).Owner);
    }
}
