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
    private static bool _badReply;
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
    private static int Ids(uint kind, CombatNative.AttributeIds* ids) => kind <= 5 ? 0 : 1;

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
        _badReply = false;
        _calls = 0;
        _table = Alloc<CombatNative.TableV7>();
        var t = (CombatNative.Table*)_table;
        t->Header = new ServiceHeader { Size = (uint)sizeof(CombatNative.TableV7), Version = 2 };
        t->GetStatus = &Status;
        ((CombatNative.TableV2*)t)->AttributeIdsFn = &Ids;
        ((CombatNative.TableV3*)t)->HoldFilter = &HoldFilter;
        ((CombatNative.TableV5*)t)->MaxHealthGet = &MaxHealth;
        _table->ShroudTimeAvailable = &Available;
        _table->RestoreShroudTimeBy = &Restore;
        Swap(typeof(Combat), "_listening", 1);
        Serve("kiln.combat", t, typeof(CombatNative), "_t");
    }

    [Fact]
    public void Earlier_tables_and_unsupported_resources_leave_ordinary_pairs_alone()
    {
        Assert.Equal(232, sizeof(CombatNative.TableV6));
        Assert.Equal(248, sizeof(CombatNative.TableV7));
        Assert.Equal(24, sizeof(CombatNative.ShroudGain));
        Assert.Equal(240, (int)Marshal.OffsetOf<CombatNative.TableV7>(nameof(CombatNative.TableV7.RestoreShroudTimeBy)));
        Assert.Equal(5, Enum.GetValues<GameAttribute>().Length);
        Assert.Null(Attributes.Ids((GameAttribute)6));
        var t = (CombatNative.Table*)_table;
        foreach (var size in new uint[] { 232, 240, 248 })
        {
            t->Header.Size = size;
            _available = (byte)(size == 248 ? 0 : 1);
            Assert.True(Attributes.Available);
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
