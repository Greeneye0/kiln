// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.QuestTests;

public unsafe class SurvivorSummoningTests
{
    private static delegate* unmanaged[Cdecl]<SurvivorsNative.Staff*, byte, byte> _receive;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetStaff(delegate* unmanaged[Cdecl]<SurvivorsNative.Staff*, byte, byte> fn)
    {
        _receive = fn;
        return SurvivorsNative.Ok;
    }

    [Fact]
    public void Installed_bridge_uses_exact_handlers_and_clears_on_dispose()
    {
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

    private static SurvivorsNative.Staff Request(uint bed = 0) => new()
    {
        Size = (uint)sizeof(SurvivorsNative.Staff),
        Player = 9, NpcId = 0x672da6c9, Bed = bed,
        Position = new() { X = 0.5, Y = -1, Z = 8 }
    };

    [Fact]
    public void Staff_tail_preserves_v1_prefix()
    {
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
        Assert.Equal(2, before.Count);
        first.Dispose();
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(Request(), false, after.Add));
    }

    [Fact]
    public void Bed_is_a_separate_target_and_a_fault_cannot_veto()
    {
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
        using var deny = Events.On<SurvivorSummoningEvent>(e => e.Cancel());
        Assert.Equal(1, SurvivorStaffDispatch.Dispatch(ask, false, after.Add));
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(ask, true, after.Add));
        Assert.Empty(after);
        ask.Size--;
        Assert.Equal(0, SurvivorStaffDispatch.Dispatch(ask, false, after.Add));
    }
}
