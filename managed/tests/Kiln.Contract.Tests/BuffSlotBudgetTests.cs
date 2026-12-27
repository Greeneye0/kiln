// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Contract tests for <see cref="GameDataRegistry.GetSlotBudget(EntityId)"/> and
/// <c>gamedata.buff_slot_budget</c> over fake <c>kiln.playerstate</c> and <c>kiln.internal.buff_room</c> tables.</summary>
public sealed unsafe class BuffSlotBudgetTests : FakeTableTest
{
    private const long Sec = 1_000_000_000;
    private const long FakeNow = 2000 * Sec;

    private static byte s_reflection = 1;
    private static int s_scanRc = BuffRoomNative.Ok;
    private static uint s_scanWorld = 0;  // 0 = server, 1 = prediction, 2 = replicated
    private static int s_buffsRc = BuffRoomNative.Ok;
    private static BuffRoomNative.PsBuff[] s_buffs = [];

    private static int s_budgetRc = BuffRoomNative.Ok;
    private static BuffRoomNative.Budget s_budget;

    public BuffSlotBudgetTests()
    {
        s_reflection = 1;
        s_scanRc = BuffRoomNative.Ok;
        s_scanWorld = 0;
        s_buffsRc = BuffRoomNative.Ok;
        s_buffs = [];
        s_budgetRc = BuffRoomNative.Ok;
        s_budget = default;
        BuffSlotBudgetReader.ResetForTests();
    }

    public override void Dispose()
    {
        BuffSlotBudgetReader.ResetForTests();
        base.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePsStatus(BuffRoomNative.PsStatus* o)
    {
        if (o == null || o->Size < (uint)sizeof(BuffRoomNative.PsStatus)) return BuffRoomNative.InvalidArgument;
        *o = default;
        o->Size = (uint)sizeof(BuffRoomNative.PsStatus);
        o->Reflection = s_reflection;
        o->Sources = 1;
        return BuffRoomNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePsScan(uint* entities, uint count, uint want, BuffRoomNative.PsSnapshot* outSnap)
    {
        if (entities == null || outSnap == null || count == 0) return BuffRoomNative.InvalidArgument;
        if (s_scanRc != BuffRoomNative.Ok) return s_scanRc;
        for (uint i = 0; i < count; i++)
        {
            outSnap[i].Entity = entities[i];
            outSnap[i].World = s_scanWorld;
            outSnap[i].ServerTime = FakeNow;
        }
        return BuffRoomNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePsBuffs(uint entity, BuffRoomNative.PsBuff* outBuf, uint cap, uint* count)
    {
        if (count == null) return BuffRoomNative.InvalidArgument;
        *count = 0;
        if (s_buffsRc != BuffRoomNative.Ok) return s_buffsRc;
        var rows = s_buffs;
        *count = (uint)rows.Length;
        if (outBuf != null)
        {
            var copy = Math.Min((int)cap, rows.Length);
            for (var i = 0; i < copy; i++) outBuf[i] = rows[i];
            if ((uint)rows.Length > cap) return BuffRoomNative.BufferTooSmall;
        }
        return BuffRoomNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRoomBudget(uint player, BuffRoomNative.Budget* o)
    {
        if (o == null || o->Size < (uint)sizeof(BuffRoomNative.Budget)) return BuffRoomNative.InvalidArgument;
        if (s_budgetRc != BuffRoomNative.Ok) return s_budgetRc;
        var sz = o->Size;
        *o = s_budget;
        o->Size = sz;
        return BuffRoomNative.Ok;
    }

    private void ServePlayerState()
    {
        var ps = Alloc<BuffRoomNative.PsTablePrefix>();
        ps->Header = new ServiceHeader { Size = 136, Version = BuffRoomNative.PlayerStateVersion };
        ps->GetStatus = &FakePsStatus;
        ps->Scan = &FakePsScan;
        ps->GetBuffs = &FakePsBuffs;
        Backend.Tables[BuffRoomNative.PlayerStateService] = (nint)ps;
        BuffRoomNative.ResetCaches();
    }

    private void ServeRoom()
    {
        var room = Alloc<BuffRoomNative.RoomTable>();
        room->Header = new ServiceHeader { Size = (uint)sizeof(BuffRoomNative.RoomTable), Version = BuffRoomNative.RoomVersion };
        room->Budget = &FakeRoomBudget;
        Backend.Tables[BuffRoomNative.RoomService] = (nint)room;
        BuffRoomNative.ResetCaches();
    }

    [Fact]
    public void Native_mirrors_match_kiln_buff_room_and_playerstate_v1_layouts()
    {
        Assert.True(BuffRoomNative.LayoutValid);
        Assert.Equal(16, sizeof(BuffRoomNative.Row));
        Assert.Equal(36, sizeof(BuffRoomNative.Budget));
        Assert.Equal(24, sizeof(BuffRoomNative.Refusal));
        Assert.Equal(8 + 4 * sizeof(nint), sizeof(BuffRoomNative.RoomTable));
        Assert.Equal(8, (int)Marshal.OffsetOf<BuffRoomNative.RoomTable>(nameof(BuffRoomNative.RoomTable.Rows)));
        Assert.Equal(200, sizeof(BuffRoomNative.PsStatus));
        Assert.Equal(544, sizeof(BuffRoomNative.PsSnapshot));
        Assert.Equal(40, sizeof(BuffRoomNative.PsBuff));
        Assert.Equal(288, sizeof(BuffRoomNative.PsItemInfo));
    }

    [Fact]
    public void Another_registry_and_off_tick_and_missing_playerstate_are_refused()
    {
        Assert.Throws<ArgumentException>(() => Content.Templates.GetSlotBudget(new EntityId(1)));
        Assert.Throws<ArgumentException>(() => Content.Perks.GetSlotBudget(new EntityId(1)));

        Backend.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => Content.Buffs.GetSlotBudget(new EntityId(1)));
        Backend.TickThread = true;

        // No kiln.playerstate: gamedata.buff_slot_budget throws KilnUnavailableException.
        AssertUnavailable(ContentCaps.BuffSlotBudget, () => Content.Buffs.GetSlotBudget(new EntityId(1)));

        // kiln.playerstate present but reflection == 0: still unavailable.
        ServePlayerState();
        s_reflection = 0;
        AssertUnavailable(ContentCaps.BuffSlotBudget, () => Content.Buffs.GetSlotBudget(new EntityId(1)));
    }

    [Fact]
    public void Active_128_slot_budget_reads_window_bank_partial_row_and_saved_over_16()
    {
        ServePlayerState();
        ServeRoom();
        BuffSlotBudgetReader.MetaOverride = id => new BuffSlotBudgetReader.BuffMeta(
            Key: $"test_buff_{id:x}",
            DisplayName: $"Buff {id:x}",
            HiddenInUi: id % 2 == 0,
            DurationHiddenInUi: id % 3 == 0,
            Saved: id < 0x2016u,  // 22 saved buffs
            ClientDependent: id == 0x2000u ? true : null);

        // 4 food (filtered out) + 16 window + 40 bank (including 1 cleansed and 1 partial row) + 2 debuffs (filtered out).
        var rows = new List<BuffRoomNative.PsBuff>();
        for (uint i = 0; i < 4; i++) rows.Add(new BuffRoomNative.PsBuff { Id = 0x1000 + i, Entity = 100 + i, Slot = 0, Index = i });
        for (uint i = 0; i < 16; i++)
            rows.Add(new BuffRoomNative.PsBuff { Id = 0x2000 + i, Entity = 200 + i, Slot = 1, Index = i, EndNs = FakeNow + (i + 10) * Sec, Level = 2 });
        for (uint i = 0; i < 40; i++)
            rows.Add(new BuffRoomNative.PsBuff
            {
                Id = 0x2010 + i,
                Entity = i == 39 ? 0u : 300 + i,  // last one is a partial row
                Slot = 1,
                Cleansed = i == 5 ? 1u : 0u,
                Index = 16 + i,
                EndNs = i == 39 ? 0 : FakeNow + (i + 100) * Sec,
                Level = 1,
            });
        for (uint i = 0; i < 2; i++) rows.Add(new BuffRoomNative.PsBuff { Id = 0x3000 + i, Entity = 400 + i, Slot = 2, Index = i });
        s_buffs = [.. rows];

        s_budget = new BuffRoomNative.Budget
        {
            Active = 1,
            Reason = BuffRoomNative.ReasonNone,
            Capacity = 128,
            Used = 55,
            WindowUsed = 16,
            BankUsed = 39,
            Saved = 22,
            SavedOver = 6,
        };

        var r = Content.Buffs.GetSlotBudget(new EntityId(7));
        Assert.True(r.Ok);
        Assert.Null(r.Reason);
        Assert.Equal(BuffSlotBudgetStatus.Ready, r.Status);
        Assert.True(r.Authoritative);
        Assert.True(r.Complete);
        Assert.Equal(new EntityId(7), r.Target);
        Assert.True(r.Expanded);
        Assert.Equal(BuffSlotRoomReason.None, r.ExpansionReason);
        Assert.Null(r.ExpansionDetail);
        Assert.Equal(128, r.Capacity);
        Assert.Equal(55, r.Used);
        Assert.Equal(73, r.Free);
        Assert.Equal(16, r.WindowCapacity);
        Assert.Equal(16, r.WindowUsed);
        Assert.Equal(0, r.WindowFree);
        Assert.True(r.WindowSaturated);
        Assert.Equal(112, r.BankCapacity);
        Assert.Equal(39, r.BankUsed);
        Assert.Equal(73, r.BankFree);
        Assert.Equal(22, r.SavedCount);
        Assert.Equal(16, r.SavedCapacity);
        Assert.Equal(6, r.SavedOver);

        // Holders contains only the 56 Buff-group rows (16 window + 40 bank including partial row).
        Assert.Equal(56, r.Holders.Count);
        Assert.False(r.Holders[0].InBank);
        Assert.Equal(0, r.Holders[0].Index);
        Assert.Equal(true, r.Holders[0].ClientDependent);
        Assert.Equal(TimeSpan.FromSeconds(10), r.Holders[0].Remaining);
        Assert.True(r.Holders[16].InBank);
        Assert.Equal(16, r.Holders[16].Index);
        Assert.True(r.Holders[21].PendingCleanse);
        Assert.True(r.Holders[55].PartialRow);
        Assert.Equal(EntityId.None, r.Holders[55].BuffEntity);
        Assert.Null(r.Holders[55].Remaining);
    }

    [Theory]
    [InlineData(BuffRoomNative.ReasonConfig, BuffSlotRoomReason.DisabledByConfig)]
    [InlineData(BuffRoomNative.ReasonBuild, BuffSlotRoomReason.UnsupportedBuild)]
    [InlineData(BuffRoomNative.ReasonHook, BuffSlotRoomReason.HookUnavailable)]
    [InlineData(BuffRoomNative.ReasonData, BuffSlotRoomReason.DefinitionsUnavailable)]
    [InlineData(BuffRoomNative.ReasonMemory, BuffSlotRoomReason.MemoryUnavailable)]
    [InlineData(BuffRoomNative.ReasonNotReady, BuffSlotRoomReason.NotReady)]
    public void Inactive_room_still_returns_authoritative_stock_16_with_reason(uint nativeReason, BuffSlotRoomReason expected)
    {
        ServePlayerState();
        ServeRoom();
        s_buffs = [new BuffRoomNative.PsBuff { Id = 0x2000, Entity = 200, Slot = 1, Index = 0 }];
        s_budget = new BuffRoomNative.Budget { Active = 0, Reason = nativeReason, Capacity = 16, Used = 1, WindowUsed = 1, BankUsed = 0, Saved = 0, SavedOver = 0 };

        var r = Content.Buffs.GetSlotBudget(new EntityId(2));
        Assert.True(r.Ok);
        Assert.False(r.Expanded);
        Assert.Equal(expected, r.ExpansionReason);
        Assert.False(string.IsNullOrEmpty(r.ExpansionDetail));
        Assert.Equal(16, r.Capacity);
        Assert.Equal(1, r.Used);
        Assert.Equal(15, r.Free);
        Assert.Equal(0, r.BankCapacity);
        Assert.False(r.WindowSaturated);
        Assert.Single(r.Holders);
    }

    [Fact]
    public void Stock_16_works_without_buff_room_service_and_for_non_player_creatures()
    {
        ServePlayerState();
        BuffSlotBudgetReader.MetaOverride = id => new BuffSlotBudgetReader.BuffMeta($"b_{id:x}", $"B {id:x}", false, false, true, null);
        s_buffs =
        [
            new BuffRoomNative.PsBuff { Id = 0x2000, Entity = 200, Slot = 1, Index = 0 },
            new BuffRoomNative.PsBuff { Id = 0x2001, Entity = 0, Slot = 1, Index = 1 },  // partial row: in Holders, not counted in Used
        ];

        // No kiln.internal.buff_room service loaded.
        var noService = Content.Buffs.GetSlotBudget(new EntityId(3));
        Assert.True(noService.Ok);
        Assert.False(noService.Expanded);
        Assert.Equal(BuffSlotRoomReason.ServiceMissing, noService.ExpansionReason);
        Assert.Equal(16, noService.Capacity);
        Assert.Equal(1, noService.Used);
        Assert.Equal(1, noService.SavedCount);
        Assert.Equal(2, noService.Holders.Count);
        Assert.True(noService.Holders[1].PartialRow);

        // With room loaded, creature entity returns NOT_FOUND from budget() -> NotPlayer stock 16.
        ServeRoom();
        s_budgetRc = BuffRoomNative.NotFound;
        var creature = Content.Buffs.GetSlotBudget(new EntityId(5000));
        Assert.True(creature.Ok);
        Assert.False(creature.Expanded);
        Assert.Equal(BuffSlotRoomReason.NotPlayer, creature.ExpansionReason);
        Assert.Equal(16, creature.Capacity);
        Assert.Equal(1, creature.Used);
    }

    [Fact]
    public void Joined_client_not_ready_and_missing_target_report_distinct_statuses()
    {
        ServePlayerState();

        // Joined client (replicated world).
        s_scanWorld = 2;
        var remote = Content.Buffs.GetSlotBudget(new EntityId(1));
        Assert.False(remote.Ok);
        Assert.Equal(BuffSlotBudgetStatus.RemoteIncomplete, remote.Status);
        Assert.False(remote.Authoritative);
        Assert.False(remote.Complete);
        Assert.Equal(BuffSlotRoomReason.RemoteWorld, remote.ExpansionReason);

        // No world running yet.
        s_scanRc = BuffRoomNative.Unavailable;
        var notReady = Content.Buffs.GetSlotBudget(new EntityId(1));
        Assert.False(notReady.Ok);
        Assert.Equal(BuffSlotBudgetStatus.NotReady, notReady.Status);
        Assert.False(notReady.Authoritative);

        // Server world running, entity missing.
        s_scanRc = BuffRoomNative.Ok;
        s_scanWorld = 0;
        var none = Content.Buffs.GetSlotBudget(EntityId.None);
        Assert.False(none.Ok);
        Assert.Equal(BuffSlotBudgetStatus.TargetNotFound, none.Status);
        Assert.True(none.Authoritative);

        s_buffsRc = BuffRoomNative.NotFound;
        var missing = Content.Buffs.GetSlotBudget(new EntityId(999));
        Assert.False(missing.Ok);
        Assert.Equal(BuffSlotBudgetStatus.TargetNotFound, missing.Status);
    }

    [Fact]
    public void Capability_decision_is_independent_of_buff_room_expansion()
    {
        var unknown = Capabilities.Get("kiln.playerstate");  // unregistered in offline test -> Reason.Unknown
        var missing = ContentCaps.DecideBuffSlotBudget(null, unknown, null);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceMissing), (missing.State, missing.Reason));

        var noRefl = ContentCaps.DecideBuffSlotBudget(false, null, unknown);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Faulted), (noRefl.State, noRefl.Reason));

        var ok = ContentCaps.DecideBuffSlotBudget(true, null, null);
        Assert.Equal((CapabilityState.Available, CapabilityReason.None), (ok.State, ok.Reason));
    }
}
