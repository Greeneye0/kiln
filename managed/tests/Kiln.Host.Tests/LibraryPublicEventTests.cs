// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    private sealed class DeliveryProbe : KilnEvent;

    private static EventSubscription ListenForProbe(LoadedMod owner, Action handler)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = owner.ModContext;
        try { return Events.On<DeliveryProbe>(_ => handler()); }
        finally { HostAccess.Current = previous; }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(Events.MaxFaults + 1, false)]
    [InlineData(Events.MaxFaults + 1, true)]
    public void PublicHandlerFailuresUnwindBeforeRevocationAndAreChargedToTheCorrectPackage(int limit, bool failedLog)
    {
        Sample("Ledger", true);
        Sample("Travel", true);
        var host = new FakeHost();
        using var manager = NewManager(host, new()
        {
            Libraries = LibraryTarget.Fixture, Faults = new FaultPolicy { Limit = limit },
        });
        manager.LoadAll();
        var ledger = manager.Find("ledger")!;
        var travel = manager.Find("travel")!;
        int failures = 0, later = 0, others = 0, errors = 0;
        var disabled = new List<ModDisabledEvent>();
        using var observer = Events.On<ModDisabledEvent>(disabled.Add);
        ListenForProbe(ledger, () => { failures++; throw new InvalidOperationException("handler refused"); });
        ListenForProbe(ledger, () => later++);
        ListenForProbe(travel, () => others++);
        host.OnLine = text =>
        {
            if (failedLog && text.Contains("event DeliveryProbe: handler"))
            {
                errors++;
                throw new IOException("cannot log event");
            }
        };
        int deliveries = Math.Max(3, limit);
        try
        {
            for (int i = 0; i < deliveries; i++) manager.PostEvent(new DeliveryProbe());
        }
        finally { host.OnLine = null; }
        bool disabledOwner = limit <= Events.MaxFaults;
        int charge = Math.Min(Events.MaxFaults, limit);
        // The event bus also reports removing the failing handler at its own limit.
        Assert.Equal(failedLog ? charge + (charge == Events.MaxFaults ? 1 : 0) : 0, errors);
        Assert.Equal((charge, disabledOwner ? limit - 1 : deliveries, deliveries), (failures, later, others));
        Assert.Equal(disabledOwner, ledger.Disabled);
        Assert.Equal(charge, ledger.Faults);
        Assert.Equal(0, ledger.Library!.Inside);
        Assert.DoesNotContain(ledger.Owner, host.Revoked);
        manager.Pre(Tick(1), []);
        Assert.Equal(disabledOwner ? 1 : 0, host.Revoked.Count(id => id == ledger.Owner));
        if (disabledOwner) Assert.Equal("ledger", Assert.Single(disabled).Id);
        else Assert.Empty(disabled);
        Assert.Equal(0, travel.Faults);
        Assert.True(travel.Library!.Ready);
    }

    [Theory]
    [InlineData("pre", false)]
    [InlineData("pre", true)]
    [InlineData("post", false)]
    [InlineData("post", true)]
    [InlineData("event", false)]
    [InlineData("event", true)]
    [InlineData("nested", false)]
    [InlineData("nested", true)]
    [InlineData("log", false)]
    [InlineData("log", true)]
    [InlineData("messages", false)]
    [InlineData("messages", true)]
    [InlineData("scheduled", false)]
    [InlineData("scheduled", true)]
    public void ClosingAPackageInsideAHandlerStopsItsNextHandlerButKeepsOtherOwners(string channel, bool close)
    {
        Sample("Ledger", true);
        Sample("Travel", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        var ledger = manager.Find("ledger")!;
        var travel = manager.Find("travel")!;
        var seen = new List<string>();
        bool accepted = false, held = false;
        void Listen(LoadedMod mod, Action handler)
        {
            if (channel == "pre") mod.ModContext.Tick.Pre += (in TickInfo _) => handler();
            else if (channel == "post") mod.ModContext.Tick.Post += (in TickInfo _) => handler();
            else if (channel == "log") mod.ModContext.GameLog.Line += (_, _) => handler();
            else if (channel == "messages") mod.ModContext.Messages.On("probe", _ => handler());
            else if (channel == "scheduled") mod.ModContext.Scheduler.Post(handler);
            else ListenForProbe(mod, handler);
        }
        Listen(ledger, () =>
        {
            seen.Add("begin");
            if (close)
            {
                accepted = manager.Execute(ModOperation.Unload, "ledger").Ok;
                held = ReferenceEquals(ledger, manager.Find("ledger")) && !host.Revoked.Contains(ledger.Owner);
            }
            seen.Add("return");
        });
        Listen(ledger, () => seen.Add("second"));
        Listen(travel, () => seen.Add("other"));
        if (channel == "nested")
            ledger.ModContext.Tick.Pre += (in TickInfo _) => manager.PostEvent(new DeliveryProbe());

        if (channel == "messages")
        {
            Assert.True(manager.Send(null, "ledger", "probe", null));
            Assert.True(manager.Send(null, "travel", "probe", null));
        }
        if (channel == "event") manager.PostEvent(new DeliveryProbe());
        else if (channel == "post") manager.Post(Tick(1));
        else if (channel == "log") manager.Pre(Tick(1), [(LogLevel.Info, "probe")]);
        else manager.Pre(Tick(1), []);
        Assert.Equal(close ? new[] { "begin", "return", "other" } : ["begin", "return", "second", "other"], seen);
        Assert.Equal(close, accepted);
        Assert.Equal(close, held);
        Assert.Equal(0, ledger.Faults);
        Assert.Equal(0, travel.Faults);
        if (!close) return;

        seen.Clear();
        if (channel == "messages") Assert.True(manager.Send(null, "travel", "probe", null));
        if (channel == "scheduled") Listen(travel, () => seen.Add("other"));
        manager.Pre(Tick(2), channel == "log" ? [(LogLevel.Info, "again")] : []);
        manager.Post(Tick(2));
        manager.PostEvent(new DeliveryProbe());
        Assert.Equal(["other"], seen);
        Assert.Equal(1, host.Revoked.Count(id => id == ledger.Owner));
        Assert.Same(travel, Assert.Single(manager.Mods));
        Assert.True(travel.Library!.Ready);
    }
}

public sealed class LibraryPublicEventTests : LibraryHarness
{
    private sealed class StatusChanged : KilnEvent;

    private LibraryRuntime.Participant StageBoard(Action listen)
    {
        Plan(Package("board", "changed/notice"));
        var changed = Notice("board:api.changed");
        return Stage("board", api =>
        {
            api.Define(changed);
            listen();
        });
    }

    private sealed class SearchNotice(Action inspect) : KilnEvent, IEntityEvent
    {
        public bool Involves(EntityId entity)
        {
            inspect();
            return true;
        }
    }

    [Theory]
    [InlineData("pending", false)]
    [InlineData("live", false)]
    [InlineData("closed", false)]
    [InlineData("filter", false)]
    [InlineData("disposed", false)]
    [InlineData("pending", true)]
    [InlineData("live", true)]
    [InlineData("closed", true)]
    [InlineData("filter", true)]
    [InlineData("disposed", true)]
    public void PublicFiltersSkipUnavailableParticipantsAndRecheckAfterSelection(string phase, bool queued)
    {
        int inspected = 0, handled = 0, independent = 0;
        EventSubscription? sub = null;
        var board = StageBoard(() =>
            sub = Events.On<SearchNotice>(_ => handled++, EventFilter.ForEntity(new EntityId(17))));
        using var observer = Events.On<SearchNotice>(_ => independent++);
        var notice = new SearchNotice(() =>
        {
            inspected++;
            if (phase == "filter") board.Close();
        });
        if (queued) Events.Enqueue(notice);
        if (phase != "pending") Publish();
        if (phase == "closed") Assert.Null(board.Close());
        if (phase == "disposed") sub!.Dispose();
        if (queued) Events.DrainQueued();
        else Events.Post(notice);
        Assert.Equal(1, independent);
        Assert.Equal(phase == "live" ? 1 : 0, handled);
        Assert.Equal(phase is "live" or "filter" ? 1 : 0, inspected);
        Assert.Equal(0, board.Inside);
        Assert.Empty(Faults);
    }

    private sealed class ChoiceNotice : KilnEvent, IResultEvent
    {
        internal int Reads;
        private EventResult _value;
        public EventResult Result
        {
            get { Reads++; return _value; }
            set => _value = value;
        }
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("live")]
    [InlineData("closed")]
    public void UnavailableListenersDoNotAskTheEventToReadTheCurrentDecision(string phase)
    {
        int handled = 0;
        var board = StageBoard(() => Events.On<ChoiceNotice>(ev =>
        {
            handled++;
            ev.Result = EventResult.Allow;
        }));
        if (phase != "pending") Publish();
        if (phase == "closed") Assert.Null(board.Close());
        var notice = Events.Post(new ChoiceNotice());
        Assert.Equal(phase == "live" ? 1 : 0, handled);
        Assert.Equal(phase == "live" ? 2 : 0, notice.Reads);
        Assert.Equal(0, board.Inside);
    }

    [Fact]
    public void PublicEventsReachOnlyThePublishedInstanceAndDoNotGiveItCallRights()
    {
        Plan(Package("meter", "read"), Package("board", uses: "meter:read"));
        var read = Key("meter:api.read");
        var seen = new List<LibraryStatus>();
        int ordinary = 0, calls = 0;
        using var observer = Events.On<StatusChanged>(_ => ordinary++);
        Stage("meter", api => api.Provide(read, value => { calls++; return LibraryAnswer<int>.Accept(value); }));
        var board = Stage("board", api =>
        {
            var get = api.Bind(read);
            Events.On<StatusChanged>(_ => seen.Add(get.TryCall(api.World, 1).Status));
            Events.Post(new StatusChanged());
        });
        Events.Post(new StatusChanged());
        Publish();
        Events.Post(new StatusChanged());
        Assert.Null(board.Close());
        Events.Post(new StatusChanged());
        Assert.Equal(4, ordinary);
        Assert.Equal([LibraryStatus.UnauthorizedOrigin], seen);
        Assert.Equal(0, calls);
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicEventInspectionDoesNotRestoreThePostersLibraryPermission(bool queued)
    {
        Plan(Package("meter", "read"), Package("board", uses: "meter:read"));
        var read = Key("meter:api.read");
        int calls = 0;
        var seen = new List<LibraryStatus>();
        LibraryBinding<int, int> get = default;
        Stage("meter", api =>
        {
            api.Provide(read, n => { calls++; return LibraryAnswer<int>.Accept(n); });
            Events.On<SearchNotice>(_ => { });
        });
        Stage("board", api =>
        {
            get = api.Bind(read);
            Events.On<SearchNotice>(_ => seen.Add(get.TryCall(api.World, 2).Status),
                EventFilter.ForEntity(new EntityId(17)));
        });
        Publish();
        Step("board", api =>
        {
            var world = api.World;
            var notice = new SearchNotice(() => seen.Add(get.TryCall(world, 1).Status));
            if (queued)
            {
                Events.Enqueue(notice);
                Assert.Empty(seen);
                Events.DrainQueued();
            }
            else Events.Post(notice);
            seen.Add(get.TryCall(world, 3).Status);
        });
        Assert.Equal([LibraryStatus.UnauthorizedOrigin, LibraryStatus.UnauthorizedOrigin, LibraryStatus.Success], seen);
        Assert.Equal(1, calls);
        Assert.Empty(Faults);
    }
}
