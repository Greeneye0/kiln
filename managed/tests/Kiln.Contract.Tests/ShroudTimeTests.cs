// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ShroudTimeTests : FakeTableTest
{
    private static int _calls;
    private static ulong _owner;
    private static PlayerStates.Native.InputSessionData _token;
    private static uint _areas;
    private static byte _available;
    private static bool _badReply, _pending, _pair;
    private static int _rc, _seconds;
    private static ShroudTimeOutcome _refusal;
    private readonly CombatNative.TableV7* _table;
    private static PlayerInputSession Session(uint entity) => new(new()
    {
        Entity = entity, WorldSession = 3, JoinedStep = 22, Connection = 64 + entity - 1, Peer = 77
    });

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Available() => _available;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Restore(ulong owner, PlayerStates.Native.InputSessionData* token, int seconds, uint areas,
        CombatNative.ShroudGain* gain)
    {
        ++_calls;
        _owner = owner;
        if (_rc != CombatNative.Ok) return _rc;
        _token = *token;
        _areas = areas;
        gain->Size = (uint)sizeof(CombatNative.ShroudGain);
        gain->Before = gain->After = token->Entity == 1 ? 300 : token->Entity == 2 ? 296 : 45;
        gain->Maximum = 300;
        if (_refusal != 0) gain->Outcome = _refusal;
        else if (gain->Before == gain->Maximum) gain->Outcome = ShroudTimeOutcome.Full;
        else
        {
            gain->Outcome = ShroudTimeOutcome.Applied;
            gain->AppliedSeconds = Math.Min(seconds, gain->Maximum - gain->Before);
            gain->After += gain->AppliedSeconds;
            if (_badReply) ++gain->AppliedSeconds;
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Ids(uint kind, CombatNative.AttributeIds* ids)
    {
        if (_pending) return CombatNative.ErrUnavailable;
        if (kind <= 5) return 0;
        if (kind != 6 || !_pair) return CombatNative.ErrInvalidArgument;
        ids->Kind = kind;
        ids->CurrentId = 101;
        ids->MaxId = 102;
        ids->MinId = 103;
        ids->GameClamp = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Get(uint entity, uint id, CombatNative.AttributeValue* v) => Read(id, v);

    private static int Read(uint id, CombatNative.AttributeValue* v)
    {
        if (id != 101 && id != 102) return CombatNative.ErrInvalidArgument;
        v->Id = id;
        v->CurrentId = 101;
        v->MaxId = 102;
        v->IsCurrent = (byte)(id == 101 ? 1 : 0);
        v->Kind = 6;
        v->HasMin = v->HasMax = 1;
        v->Max = 300;
        v->Current = _seconds;
        v->Value = id == 101 ? _seconds : v->Max;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Add(ulong owner, uint entity, uint id, int delta, CombatNative.AttributeValue* v)
    {
        ++_calls;
        _owner = owner;
        if (_rc != 0) return _rc;
        if (id != 101) return CombatNative.ErrInvalidArgument;
        if (_seconds < 300) _seconds = Math.Min(300, _seconds + delta);
        return Read(id, v);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(CombatNative.Status* s) { s->Health = 1; return 0; }

    // Subscribing after the first restore refreshes the hit filter on the already-discovered v3 prefix.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HoldFilter(uint* ids, uint count, uint interest) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MaxHealth(ulong owner, uint entity, CombatNative.MaxHealth* data) => CombatNative.ErrInvalidArgument;

    public ShroudTimeTests()
    {
        _available = 1;
        _refusal = default;
        _badReply = _pending = _pair = false;
        _calls = _rc = 0;
        _seconds = 45;
        _table = Alloc<CombatNative.TableV7>();
        var t = (CombatNative.Table*)_table;
        t->Header = new ServiceHeader { Size = (uint)sizeof(CombatNative.TableV7), Version = 2 };
        t->GetStatus = &Status;
        ((CombatNative.TableV2*)t)->AttributeIdsFn = &Ids;
        ((CombatNative.TableV2*)t)->AttributeGet = &Get;
        ((CombatNative.TableV4*)t)->AttributeAddBy = &Add;
        ((CombatNative.TableV3*)t)->HoldFilter = &HoldFilter;
        ((CombatNative.TableV5*)t)->MaxHealthGet = &MaxHealth;
        _table->ShroudTimeAvailable = &Available;
        _table->RestoreShroudTimeBy = &Restore;
        Swap(typeof(Combat), "_listening", 1);
        Serve("kiln.combat", t, typeof(CombatNative), "_t");
    }

    [Fact]
    public void Pair_and_checked_restore_stay_pending_until_the_attribute_resource_is_ready()
    {
        _pending = true;
        _available = 0;
        StartRows(typeof(Combat).Assembly);
        Assert.Equal(CapabilityState.Pending, Capabilities.Get("combat.shroud_restore").State);
        _pending = false;
        CombatCaps.Rows.Refresh();
        Assert.Equal(CapabilityReason.SymbolMissing, Capabilities.Get("combat.shroud_restore").Reason);
    }

    [Theory]
    [InlineData(CombatNative.ErrUnavailable)]
    [InlineData(CombatNative.ErrWrongThread)]
    [InlineData(CombatNative.ErrRevoked)]
    [InlineData(CombatNative.ErrInvalidArgument)]
    [InlineData(CombatNative.ErrNotFound)]
    public void Preflight_refusal_is_not_an_indeterminate_gain(int rc)
    {
        _rc = rc;
        Assert.Equal(ShroudTimeOutcome.Unavailable, Attributes.RestoreShroudTime(Session(3), 10).Outcome);
    }

    [Fact]
    public void TryAdd_distinguishes_an_uncertain_write_from_an_unchanged_refusal()
    {
        _pair = true;
        _rc = CombatNative.ErrUnavailable;
        Assert.False(Attributes.TryAdd(Session(3).Entity, GameAttribute.ShroudTime, 10, out var result));
        Assert.Equal(default, result);
        _rc = 7; // KILN_ERR_INTERNAL after an attempted Shroud write
        var ex = Assert.Throws<InvalidOperationException>(() => Attributes.TryAdd(Session(3).Entity, GameAttribute.ShroudTime, 10, out _));
        Assert.Contains("indeterminate", ex.Message);
        Assert.Equal(2, _calls);
    }

    [Theory]
    [InlineData(45, 55)]
    [InlineData(296, 300)]
    [InlineData(300, 300)]
    [InlineData(310, 310)]
    public void Ordinary_pair_is_synchronous_with_or_without_listeners(int before, int after)
    {
        _pair = true;
        _available = 0; // no checked restore
        var entity = Session(3).Entity;
        var ids = Attributes.Ids(GameAttribute.ShroudTime)!.Value;
        Assert.False(Attributes.ShroudTimeRestoreAvailable);
        Assert.Equal((101u, 102u), (ids.CurrentId, ids.MaxId));
        _seconds = before;
        var initial = Attributes.Get(entity, GameAttribute.ShroudTime)!.Value;
        Assert.Equal((before, (int?)300), (initial.Current, initial.Max));
        Assert.True(Attributes.TryAdd(entity, GameAttribute.ShroudTime, 10, out var result));
        Assert.Equal((after, (int?)300, GameAttribute.ShroudTime), (result.Current, result.Max, result.Kind));
        Assert.Equal(after - before, result.Current - initial.Current);
        Assert.Equal(77ul, _owner);
        Assert.Equal(300, Attributes.Get(entity, ids.MaxId)!.Value.Value);
        var seen = new List<CombatChangedEvent>();
        using var listener = Events.On<CombatChangedEvent>(seen.Add);
        _seconds = before;
        Assert.True(Attributes.TryAdd(entity, GameAttribute.ShroudTime, 10, out var again));
        Assert.Equal(result, again);
        if (after == before) Assert.Empty(seen);
        else
        {
            var change = Assert.Single(seen);
            Assert.Equal(("Attribute.ShroudTime", before, after, "writer"), (change.What, change.Before, change.After, change.Origin));
        }
        _seconds = before;
        Assert.Equal(after, Attributes.Add(entity, ids.CurrentId, 10));
        Assert.Equal(77ul, _owner);
        Assert.Equal(3, _calls);
    }

    [Fact]
    public void Ordinary_pair_claim_reserves_before_notifications_and_reopens_only_on_a_clean_refusal()
    {
        _pair = true;
        bool open = true;
        int CollectSeconds(EntityId collector)
        {
            const GameAttribute timer = GameAttribute.ShroudTime;
            if (!open || Attributes.Get(collector, timer) is not { Current: > 0, Max: int cap } before ||
                before.Current >= cap) return 0;

            open = false;
            if (Attributes.TryAdd(collector, timer, 10, out var after) && after.Current > before.Current)
                return after.Current - before.Current;
            open = true;
            return 0;
        }

        var first = Session(1).Entity;
        var second = Session(2).Entity;
        int reentry = -1;
        using var listener = Events.On<CombatChangedEvent>(_ => reentry = CollectSeconds(first));
        foreach (int value in new[] { 0, 300, 310 })
        {
            _seconds = value;
            Assert.Equal(0, CollectSeconds(first));
        }
        Assert.Equal(0, _calls);
        _seconds = 296;
        _rc = CombatNative.ErrUnavailable;
        Assert.Equal(0, CollectSeconds(first));
        Assert.True(open);
        _rc = 0;
        Assert.Equal(4, CollectSeconds(second));
        Assert.Equal(0, reentry);
        Assert.Equal(0, CollectSeconds(first));
        Assert.Equal(2, _calls);
        open = true;
        _seconds = 45;
        _rc = 7;
        Assert.Throws<InvalidOperationException>(() => CollectSeconds(first));
        Assert.False(open);
        Assert.Equal(0, CollectSeconds(second));
        Assert.Equal(3, _calls);
    }

    [Fact]
    public void Missing_pair_entry_points_never_fall_back_to_an_unattributed_write()
    {
        _pair = true;
        var t = (CombatNative.TableV4*)_table;
        t->AttributeAddBy = null;
        Assert.False(Attributes.TryAdd(Session(1).Entity, GameAttribute.ShroudTime, 10, out _));
        t->V3.V2.AttributeGet = null;
        Assert.Null(Attributes.Ids(GameAttribute.ShroudTime));
        Assert.Equal(0, _calls);
    }

    [Fact]
    public void Earlier_tables_and_unsupported_resources_leave_ordinary_pairs_alone()
    {
        Assert.Equal(232, sizeof(CombatNative.TableV6));
        Assert.Equal(248, sizeof(CombatNative.TableV7));
        Assert.Equal(24, sizeof(CombatNative.ShroudGain));
        Assert.Equal(240, (int)Marshal.OffsetOf<CombatNative.TableV7>(nameof(CombatNative.TableV7.RestoreShroudTimeBy)));
        Assert.Equal(6, (int)GameAttribute.ShroudTime);
        Assert.Null(Attributes.Ids(GameAttribute.ShroudTime));
        var t = (CombatNative.Table*)_table;
        foreach (var size in new uint[] { 232, 240, 248 })
        {
            t->Header.Size = size;
            _available = (byte)(size == 248 ? 0 : 1);
            Assert.True(Attributes.Available);
            Assert.False(Attributes.TryAdd(Session(3).Entity, GameAttribute.ShroudTime, 10, out _));
            Assert.False(Attributes.ShroudTimeRestoreAvailable);
            Assert.Equal(ShroudTimeOutcome.Unavailable, Attributes.RestoreShroudTime(Session(3), 10).Outcome);
        }
        StartRows(typeof(Combat).Assembly);
        Assert.True(Capabilities.Is("combat.attributes"));
        Assert.False(Capabilities.Is("combat.shroud_restore"));
        _available = 1;
        CombatCaps.Rows.Refresh();
        Assert.True(Capabilities.Is("combat.shroud_restore"));
        _table->RestoreShroudTimeBy = null;
        Assert.False(Attributes.ShroudTimeRestoreAvailable);
        Assert.Equal(0, _calls);
    }

    [Fact]
    public void Confirmed_delta_is_independent_of_listeners_and_carries_the_connection_and_caller()
    {
        var collector = Session(3);
        var first = Attributes.RestoreShroudTime(collector, 10);
        Assert.Equal(new ShroudTimeGain(ShroudTimeOutcome.Applied, 45, 55, 300, 10), first);
        Assert.Equal(77ul, _owner);
        Assert.Equal(collector.Native, _token);
        Assert.Equal(1u, _areas);
        var seen = new List<CombatChangedEvent>();
        using var listener = Events.On<CombatChangedEvent>(seen.Add);
        Assert.Equal(first, Attributes.RestoreShroudTime(collector, 10, ShroudTimeAreas.Dangerous | ShroudTimeAreas.Outside));
        Assert.Equal(3u, _areas);
        _badReply = true;
        Assert.Equal(ShroudTimeOutcome.Indeterminate, Attributes.RestoreShroudTime(collector, 10).Outcome);
        _badReply = false;
        foreach (var reason in Enum.GetValues<ShroudTimeOutcome>().Where(r => r > ShroudTimeOutcome.Applied))
        {
            _refusal = reason;
            var result = Attributes.RestoreShroudTime(collector, 10);
            Assert.Equal((reason, 0), (result.Outcome, result.AppliedSeconds));
        }
        var ev = Assert.Single(seen);
        Assert.Equal(("Attribute.ShroudTime", 45, 55, "writer"), (ev.What, ev.Before, ev.After, ev.Origin));
        Assert.True(ev.Involves(collector.Entity));
    }

    [Fact]
    public void Mod_claim_blocks_two_collectors_reentry_and_replay_but_a_full_player_leaves_it_open()
    {
        bool open = true;
        int awards = 0;
        void TryCollect(PlayerInputSession collector)
        {
            if (!open) return;
            open = false;
            var r = Attributes.RestoreShroudTime(collector, 10);
            if (r.AppliedSeconds > 0) { Assert.Equal(4, r.AppliedSeconds); ++awards; }
            else if (r.Outcome != ShroudTimeOutcome.Indeterminate) open = true;
        }
        using var listener = Events.On<CombatChangedEvent>(_ => TryCollect(Session(3)));
        TryCollect(Session(1));
        Assert.True(open);
        TryCollect(Session(2));
        TryCollect(Session(3));
        TryCollect(Session(2));
        Assert.Equal((false, 1, 2), (open, awards, _calls));
        open = true;
        _refusal = ShroudTimeOutcome.Indeterminate;
        TryCollect(Session(2));
        TryCollect(Session(3));
        Assert.Equal((false, 1, 3), (open, awards, _calls));
    }

    [Fact]
    public void Invalid_amount_mask_or_thread_never_reaches_native()
    {
        foreach (var seconds in new[] { 0, -1, int.MinValue })
            Assert.Equal(ShroudTimeOutcome.InvalidAmount, Attributes.RestoreShroudTime(Session(3), seconds).Outcome);
        foreach (var mask in new[] { ShroudTimeAreas.None, (ShroudTimeAreas)5 })
            Assert.Equal(ShroudTimeOutcome.AreaDenied, Attributes.RestoreShroudTime(Session(3), 1, mask).Outcome);
        Backend.TickThread = false;
        try { Assert.Throws<InvalidOperationException>(() => Attributes.RestoreShroudTime(Session(3), 10)); }
        finally { Backend.TickThread = true; }
        Assert.Equal(0, _calls);
    }
}
