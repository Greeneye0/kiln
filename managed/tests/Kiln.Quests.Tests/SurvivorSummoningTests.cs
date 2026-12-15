// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.QuestTests;

[Collection("Flame service")]  // Events, Capabilities and SurvivorStaffDispatch state are process-wide statics
public sealed unsafe class SurvivorSummoningTests : IDisposable
{
    private static delegate* unmanaged[Cdecl]<SurvivorsNative.Staff*, byte, byte> _receive;
    private static int _setStaffRc = SurvivorsNative.Ok;
    private static int _setStaffCalls;

    public SurvivorSummoningTests()
    {
        Capabilities.Reset();
        Events.Reset();
        SurvivorStaffDispatch.ResetForTests();
        _receive = null;
        _setStaffRc = SurvivorsNative.Ok;
        _setStaffCalls = 0;
    }

    public void Dispose()
    {
        Events.Reset();
        Capabilities.Reset();
        SurvivorStaffDispatch.ResetForTests();
        _receive = null;
        _setStaffRc = SurvivorsNative.Ok;
    }

    private static void EnableSummoning() =>
        Capabilities.Report(Survivors.SummoningCapability, CapabilityState.Available);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetStaff(delegate* unmanaged[Cdecl]<SurvivorsNative.Staff*, byte, byte> fn)
    {
        _setStaffCalls++;
        if (_setStaffRc != SurvivorsNative.Ok) return _setStaffRc;
        _receive = fn;
        return SurvivorsNative.Ok;
    }

    private static SurvivorsNative.Staff Request(uint bed = 0) => new()
    {
        Size = (uint)sizeof(SurvivorsNative.Staff),
        Player = 9, NpcId = 0x672da6c9, Bed = bed,
        Position = new() { X = 0.5, Y = -1, Z = 8 }
    };

    [Fact]
    public void Subscribing_without_summoning_capability_throws_KilnUnavailableException()
    {
        var ex1 = Assert.Throws<KilnUnavailableException>(() => Events.On<SurvivorSummoningEvent>(_ => { }));
        Assert.Equal(Survivors.SummoningCapability, ex1.Capability);
        var ex2 = Assert.Throws<KilnUnavailableException>(() => Events.On<SurvivorSummonAcceptedEvent>(_ => { }));
        Assert.Equal(Survivors.SummoningCapability, ex2.Capability);
        Assert.False(Events.HasSubscribers<SurvivorSummoningEvent>());
        Assert.False(Events.HasSubscribers<SurvivorSummonAcceptedEvent>());
    }

    [Fact]
    public void Installed_bridge_uses_exact_handlers_and_clears_on_dispose()
    {
        EnableSummoning();
        var t = new SurvivorsNative.StaffTable { SetStaff = &SetStaff };
        *(uint*)&t = (uint)sizeof(SurvivorsNative.StaffTable);
        using var deny = Events.On<SurvivorSummoningEvent>(e => e.Cancel());
        SurvivorStaffDispatch.Refresh(&t.Prefix);
        Assert.True(_receive != null);
        var ask = Request();
        Assert.Equal(1, _receive(&ask, 0));
        Assert.Equal(0, _receive(null, 0));
        Assert.Equal(0, _receive(&ask, 2));
        deny.Dispose();
        Assert.Equal(0, _receive(&ask, 0));
        SurvivorStaffDispatch.Refresh(&t.Prefix);
        Assert.True(_receive == null);
    }

    [Fact]
    public void Refresh_retries_after_SetStaff_failure_and_handles_table_change()
    {
        EnableSummoning();
        var t1 = new SurvivorsNative.StaffTable { SetStaff = &SetStaff };
        *(uint*)&t1 = (uint)sizeof(SurvivorsNative.StaffTable);
        var t2 = new SurvivorsNative.StaffTable { SetStaff = &SetStaff };
        *(uint*)&t2 = (uint)sizeof(SurvivorsNative.StaffTable);
        using var sub = Events.On<SurvivorSummoningEvent>(_ => { });

        _setStaffRc = SurvivorsNative.Unavailable;
        SurvivorStaffDispatch.Refresh(&t1.Prefix);
        Assert.True(_receive == null);
        Assert.Equal(1, _setStaffCalls);

        _setStaffRc = SurvivorsNative.Ok;
        SurvivorStaffDispatch.Refresh(&t1.Prefix);
        Assert.True(_receive != null);
        Assert.Equal(2, _setStaffCalls);

        // Same table and unchanged version is a no-op; a new table pointer re-installs cleanly.
        SurvivorStaffDispatch.Refresh(&t1.Prefix);
        Assert.Equal(2, _setStaffCalls);
        _receive = null;
        SurvivorStaffDispatch.Refresh(&t2.Prefix);
        Assert.True(_receive != null);
        Assert.Equal(3, _setStaffCalls);
    }

    [Fact]
    public void Staff_tail_preserves_v1_prefix()
    {
        Assert.True(SurvivorsNative.LayoutMatches);
        Assert.Equal(40, sizeof(SurvivorsNative.Staff));
        Assert.Equal(8 + 12 * sizeof(nint), sizeof(SurvivorsNative.StaffTable));
        var t = new SurvivorsNative.Table();
        *(uint*)&t = (uint)sizeof(SurvivorsNative.Table);
        Assert.True(SurvivorsNative.StaffApi(&t) == null);
        Assert.True(SurvivorsNative.StaffApi(null) == null);
    }

    [Fact]
    public void Player_can_refuse_one_villager_before_apply_and_only_get_accepted_placements_after()
    {
        EnableSummoning();
        var before = new List<SurvivorSummoningEvent>();
        var after = new List<KilnEvent>();
        var catchAll = 0;
        var later = 0;
        using var general = Events.On<CancelableEvent>(_ => catchAll++);
        using var first = Events.On<SurvivorSummoningEvent>(e =>
        {
            if (e.Player.Value == 9 && e.Survivor.Value == 0x672da6c9) e.Cancel();
        }, EventPriority.High);
        using var skipped = Events.On<SurvivorSummoningEvent>(_ => later++);
        using var monitor = Events.On<SurvivorSummoningEvent>(before.Add, EventPriority.Monitor, receiveCanceled: true);
        using var observed = Events.On<SurvivorSummonAcceptedEvent>(after.Add);
        var ask = Request();
        Assert.Equal(1, SurvivorStaffDispatch.Dispatch(ask, false, after.Add));
        Assert.Empty(after);
        var e = Assert.Single(before);
        Assert.Equal("kiln", e.CanceledBy);
        Assert.Equal(new WorldPosition(0.5, -1, 8), e.Position);
        Assert.Equal(EntityId.None, e.Bed);
        Assert.Contains("summoning survivor", e.ToString());
        Assert.Equal(0, later);
        Assert.Equal(0, catchAll);
        Assert.Throws<InvalidOperationException>(() => Events.Enqueue(e));
        ask.NpcId++;
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(ask, false, after.Add));
        Assert.Equal(1, later);
        Assert.Empty(after);
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(ask, true, after.Add));
        var accepted = Assert.IsType<SurvivorSummonAcceptedEvent>(Assert.Single(after));
        Assert.Equal(ask.NpcId, accepted.Survivor.Value);
        Assert.Equal(ask.Player, accepted.Player.Value);
        Assert.Equal(e.Position, accepted.Position);
        Assert.Contains("summon accepted", accepted.ToString());
        Assert.Equal(2, before.Count);
        first.Dispose();
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(Request(), false, after.Add));
    }

    [Fact]
    public void Bed_is_a_separate_target_and_a_fault_cannot_veto()
    {
        EnableSummoning();
        SurvivorSummoningEvent? seen = null;
        using var fault = Events.On<SurvivorSummoningEvent>(e => { e.Cancel(); throw new Exception("test"); });
        using var watch = Events.On<SurvivorSummoningEvent>(e => seen = e);
        var ask = Request(75);
        var after = new List<KilnEvent>();
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(ask, false, after.Add));
        Assert.NotNull(seen);
        Assert.Null(seen.Position);
        Assert.Equal(75u, seen.Bed.Value);
        Assert.False(seen.Canceled);
        Assert.Contains("bed", seen.ToString());
        using var deny = Events.On<SurvivorSummoningEvent>(e => e.Cancel());
        Assert.Equal(1, SurvivorStaffDispatch.Dispatch(ask, false, after.Add));
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(ask, true, after.Add));
        Assert.Empty(after);
        ask.Size--;
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(ask, false, after.Add));

        // Non-finite placement coordinates are ignored without vetoing or enqueueing accepted.
        var badPos = Request();
        badPos.Position.X = double.NaN;
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(badPos, false, after.Add));
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(badPos, true, after.Add));
        Assert.Empty(after);
    }

    [Fact]
    public void Entity_filters_match_player_and_bed_and_ignore_none()
    {
        EnableSummoning();
        var byPlayer = 0;
        var byBed = 0;
        var byOther = 0;
        using var pSub = Events.On<SurvivorSummoningEvent>(_ => byPlayer++, EventFilter.ForEntity(new EntityId(9)));
        using var bSub = Events.On<SurvivorSummoningEvent>(_ => byBed++, EventFilter.ForEntity(new EntityId(75)));
        using var oSub = Events.On<SurvivorSummoningEvent>(_ => byOther++, EventFilter.ForEntity(new EntityId(42)));

        var place = Request();
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(place, false, _ => { }));
        Assert.Equal(1, byPlayer);
        Assert.Equal(0, byBed);
        Assert.Equal(0, byOther);

        var bed = Request(75);
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(bed, false, _ => { }));
        Assert.Equal(2, byPlayer);
        Assert.Equal(1, byBed);
        Assert.Equal(0, byOther);

        var ev = new SurvivorSummoningEvent(new EntityId(9), new SurvivorId(1), EntityId.None, new WorldPosition(0, 0, 0));
        Assert.False(ev.Involves(EntityId.None));
        Assert.True(ev.Involves(new EntityId(9)));
        var acc = new SurvivorSummonAcceptedEvent(new EntityId(9), new SurvivorId(1), new WorldPosition(0, 0, 0));
        Assert.True(acc.Involves(new EntityId(9)));
        Assert.False(acc.Involves(new EntityId(75)));
        Assert.False(acc.Involves(EntityId.None));
    }

    [Fact]
    public void Worker_dispatch_enforces_SliceGuard_MaxFaults_and_uncancel()
    {
        EnableSummoning();
        var threwTickGuard = false;
        using var tickCaller = Events.On<SurvivorSummoningEvent>(e =>
        {
            e.Cancel();
            try { Game.AssertTickThread(); }
            catch (InvalidOperationException)
            {
                threwTickGuard = true;
                throw;
            }
        });
        for (var i = 0; i < Events.MaxFaults + 2; i++)
            Assert.Equal(0, SurvivorStaffDispatch.Dispatch(Request(), false, _ => { }));
        Assert.True(threwTickGuard);
        Assert.False(tickCaller.Active);
        Assert.Equal(Events.MaxFaults, tickCaller.Stats.Faults);
        Assert.Equal(0, SliceGuard.Depth);

        // A receiveCanceled handler can uncancel (clearing CanceledBy), and throwing during uncancel preserves the prior cancel.
        SurvivorSummoningEvent? observed = null;
        using var canceler = Events.On<SurvivorSummoningEvent>(e => e.Cancel(), EventPriority.High);
        using var uncanceler = Events.On<SurvivorSummoningEvent>(e => e.Canceled = false, EventPriority.Normal, receiveCanceled: true);
        using var monitor = Events.On<SurvivorSummoningEvent>(e => observed = e, EventPriority.Monitor, receiveCanceled: true);
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(Request(), false, _ => { }));
        Assert.NotNull(observed);
        Assert.False(observed.Canceled);
        Assert.Null(observed.CanceledBy);

        uncanceler.Dispose();
        using var badUncanceler = Events.On<SurvivorSummoningEvent>(e => { e.Canceled = false; throw new Exception("boom"); }, EventPriority.Normal, receiveCanceled: true);
        Assert.Equal(1, SurvivorStaffDispatch.Dispatch(Request(), false, _ => { }));
        Assert.True(observed.Canceled);
        Assert.Equal("kiln", observed.CanceledBy);
    }

    private sealed class FakeLibraryClient(bool allow) : ILibraryClient
    {
        public int Enters, Leaves;
        public bool MayReceiveEvent => allow;
        public bool TryEnterEvent()
        {
            if (!allow) return false;
            Enters++;
            return true;
        }
        public void LeaveEvent() => Leaves++;
        public LibraryWorld Capture() => default;
        public string? Origin => null;
        public string? Caller => null;
        public LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null) => default;
        public LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key) => default;
        public LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order) => new(LibraryStatus.Unavailable);
        public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) => LibraryStatus.Unavailable;
    }

    [Fact]
    public void Worker_dispatch_enforces_library_admission_and_suspends_verified_frame()
    {
        EnableSummoning();
        var closedClient = new FakeLibraryClient(allow: false);
        var activeClient = new FakeLibraryClient(allow: true);
        var closedMod = new ModContext(new ModInfo("closed-mod", "Closed", "1.0.0", ""), new Logger(101), "")
        {
            Libraries = new ModLibraries(closedClient),
        };
        var activeMod = new ModContext(new ModInfo("active-mod", "Active", "1.0.0", ""), new Logger(102), "")
        {
            Libraries = new ModLibraries(activeClient),
        };

        var closedHits = 0;
        var activeHits = 0;
        var verifiedInside = true;
        var prevMod = ModContext.CurrentMod;
        EventSubscription? subClosed = null;
        EventSubscription? subActive = null;
        try
        {
            ModContext.CurrentMod = closedMod;
            subClosed = Events.On<SurvivorSummoningEvent>(e => { closedHits++; e.Cancel(); });
            ModContext.CurrentMod = activeMod;
            subActive = Events.On<SurvivorSummoningEvent>(e =>
            {
                activeHits++;
                verifiedInside = LibraryExecution.Verified;
                e.Cancel();
            });
        }
        finally
        {
            ModContext.CurrentMod = prevMod;
        }

        using var _1 = subClosed;
        using var _2 = subActive;
        var prevVerified = LibraryExecution.Verified;
        LibraryExecution.Verified = true;
        try
        {
            Assert.Equal(1, SurvivorStaffDispatch.Dispatch(Request(), false, _ => { }));
        }
        finally
        {
            LibraryExecution.Verified = prevVerified;
        }
        Assert.Equal(0, closedHits);
        Assert.Equal(0, closedClient.Enters);
        Assert.Equal(1, activeHits);
        Assert.Equal(1, activeClient.Enters);
        Assert.Equal(1, activeClient.Leaves);
        Assert.False(verifiedInside);
    }
}
