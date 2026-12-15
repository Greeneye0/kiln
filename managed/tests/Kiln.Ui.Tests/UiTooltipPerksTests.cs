// SPDX-License-Identifier: MIT
// The Kiln-internal perks bridge (ui.tooltip.perks; kiln_ui_values.h tooltip_perks, tooltip_perks_shown) against the fake
// kiln.ui.values table: Kiln.Blocks' provider is told the shown item's server entity, its slots reach the native record
// (on top of the slots before it), a refusal keeps them, a bit past the fifth slot or a throw is a fault, and an older
// core or a row that is off refuses the registration (the lines stay). The steering itself is
// native/core/tests/ui_values_perks_test.inc's.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace UiValuesTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class UiTooltipPerksTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private static readonly string[] Rows =
        ["ui.values.detail", "ui.values.tooltip_lines", "ui.tooltip.lines", "ui.tooltip.values", "ui.tooltip.perks", "ui.tooltip.stats"];

    public UiTooltipPerksTests()
    {
        _previous = Backend.Current;
        FakeUiValues.Install();
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.PerksTable);
        Backend.Current = new FakeUiValues.Backend(new HashSet<string>(Rows));
        UiValuesNative.ResetForTests();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        UiTooltipNative.ResetForTests();
        Events.Reset();
    }

    public void Dispose()
    {
        UiTooltipNative.ResetForTests();
        Events.Reset();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        Backend.Current = _previous;
        UiValuesNative.ResetForTests();
        FakeUiValues.Free();
    }

    private static UiValuesNative.ItemView ProvenView() => new()
    {
        Size = (uint)sizeof(UiValuesNative.ItemView), Flags = 1 | 2 | 4 | 8, LocalPlayer = 77, ClientEntity = 900,
        ServerEntity = 900, Item = 0xAA, InventoryPage = 0x5000, Count = 1,
    };

    private static (int Rc, UiValuesNative.PerkSlots Slots) Call(UiValuesNative.PerkSlots slots, UiValuesNative.ItemView? view = null)
    {
        var fn = (delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, UiValuesNative.PerkSlots*, void*, int>)FakeUiValues.PerksFn;
        UiValuesNative.ProviderContext c = default;
        c.Size = (uint)sizeof(UiValuesNative.ProviderContext);
        c.Text = FakeUiValues.Ops;
        var v = view ?? ProvenView();
        var rc = fn(&c, &v, &slots, (void*)FakeUiValues.PerksUser);
        return (rc, slots);
    }

    private static UiValuesNative.PerkSlots Slots(uint mask = 0, params uint[] perks)
    {
        UiValuesNative.PerkSlots s = default;
        s.Size = (uint)sizeof(UiValuesNative.PerkSlots);
        s.Mask = mask;
        for (var i = 0; i < perks.Length; i++) s.Perks[i] = perks[i];
        return s;
    }

    private static uint[] Perks(UiValuesNative.PerkSlots s)
    {
        var a = new uint[UiValuesNative.PerkSlotCount];
        for (var i = 0; i < a.Length; i++) a[i] = s.Perks[i];
        return a;
    }

    private static delegate* unmanaged[Cdecl]<UiValuesNative.ItemView*, UiValuesNative.StatRows*, void*, int> _stats;
    private static void* _user;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RegisterStats(ulong owner,
        delegate* unmanaged[Cdecl]<UiValuesNative.ItemView*, UiValuesNative.StatRows*, void*, int> fn, void* user,
        UiValuesNative.Registration* registration)
    {
        _stats = fn;
        _user = user;
        registration->Handle = 10;
        registration->Ok = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StatShown(uint label, int value) => label == 44 && value == -8 ? 0 : -1;

    [Fact]
    public void TooltipStatsUsesOnlyTheAppendedTableAndBoundsTheProvider()
    {
        Assert.Equal(208, sizeof(UiValuesNative.StatsTable));
        Assert.Equal(16, sizeof(UiValuesNative.StatRow));
        Assert.Equal(2056, sizeof(UiValuesNative.StatRows));
        Assert.True(UiValuesNative.StatsT == null);
        Assert.False(UiTooltipNative.StatShown(44, -8));
        FakeUiValues.Table->Header.Size = 208;
        var table = (UiValuesNative.StatsTable*)FakeUiValues.Table;
        table->TooltipStats = &RegisterStats;
        Assert.True(UiValuesNative.StatsT == null);
        table->TooltipStatShown = &StatShown;
        var count = 1;
        using var reg = UiTooltipNative.RegisterStats((in UiItemView item, Span<UiValuesNative.StatRow> rows) =>
        {
            Assert.Equal(900u, item.ServerEntity.Value);
            Assert.Equal(128, rows.Length);
            rows[0] = new() { Label = 44, Value = -8 };
            return count;
        });
        Assert.True(reg.Ok);
        var view = ProvenView();
        UiValuesNative.StatRows buffer = default;
        buffer.Size = 2056;
        Assert.Equal(0, _stats(&view, &buffer, _user));
        Assert.Equal(1u, buffer.Count);
        Assert.Equal(44u, buffer.Data[0]);
        Assert.Equal(-8, (int)buffer.Data[1]);
        Assert.True(UiTooltipNative.StatShown(44, -8));
        Assert.False(UiTooltipNative.StatShown(44, -7));
        buffer.Count = 0;
        count = 129;
        Assert.Equal(UiValuesNative.Internal, _stats(&view, &buffer, _user));
        Assert.Equal(0u, buffer.Count);
    }

    [Fact]
    public void The_records_have_the_C_layout()
    {
        Assert.Equal(32, sizeof(UiValuesNative.PerkSlots));
        Assert.Equal(192, sizeof(UiValuesNative.PerksTable));
        Assert.Equal(176, (int)Marshal.OffsetOf<UiValuesNative.PerksTable>(nameof(UiValuesNative.PerksTable.TooltipPerks)));
        Assert.Equal(184, (int)Marshal.OffsetOf<UiValuesNative.PerksTable>(nameof(UiValuesNative.PerksTable.TooltipPerksShown)));
    }

    [Fact]
    public void A_perks_provider_asks_for_the_entity_and_its_slots_reach_native_on_top_of_the_earlier_ones()
    {
        UiItemView seen = default;
        uint maskIn = 0;
        uint[] perksIn = [];
        using var reg = UiTooltipNative.RegisterPerks((in UiItemView v, ref uint mask, Span<uint> perks) =>
        {
            seen = v;
            maskIn = mask;
            perksIn = perks.ToArray();
            mask |= 0b0101;
            perks[0] = 0x601;
            perks[2] = 0;  // a suppressed slot: no row
            return true;
        });
        Assert.True(reg.Ok);
        Assert.Equal((0u, UiValuesNative.PerksServerEntity), (FakeUiValues.PerksItem, FakeUiValues.PerksFlags));
        var (rc, s) = Call(Slots(0b0010, 7, 0x502, 9));
        Assert.Equal(UiValuesNative.Ok, rc);
        Assert.Equal((new EntityId(900), 15u), (seen.ServerEntity, seen.Flags));  // told the entity, as an instance provider
        Assert.Equal(0b0010u, maskIn);
        Assert.Equal([7u, 0x502, 9, 0, 0], perksIn);
        Assert.Equal(0b0111u, s.Mask);
        Assert.Equal([0x601u, 0x502, 0, 0, 0], Perks(s));
    }

    [Fact]
    public void A_refusal_keeps_the_slots_and_a_sixth_slot_or_a_throw_is_a_fault()
    {
        var answer = false;
        uint extra = 0;
        var throws = false;
        using var reg = UiTooltipNative.RegisterPerks((in UiItemView v, ref uint mask, Span<uint> perks) =>
        {
            if (throws) throw new InvalidOperationException("boom");
            mask |= 1u | extra;
            return answer;
        });
        var (rc, s) = Call(Slots(0b0010));
        Assert.Equal((UiValuesNative.Unavailable, 0b0010u), (rc, s.Mask));
        answer = true;
        extra = 1u << 5;
        (rc, s) = Call(Slots(0b0010));
        Assert.Equal((UiValuesNative.Internal, 0b0010u), (rc, s.Mask));
        extra = 0;
        throws = true;
        Assert.Equal(UiValuesNative.Internal, Call(Slots()).Rc);
        throws = false;
        Assert.Equal((UiValuesNative.Ok, 0b0001u), (Call(Slots()).Rc, Call(Slots()).Slots.Mask));
    }

    [Fact]
    public void Shown_is_the_native_mask_inside_an_occurrence_and_0_otherwise()
    {
        FakeUiValues.ShownMask = 0b1101;
        Assert.Equal(0b1101u, UiTooltipNative.PerksShown());
        FakeUiValues.ShownRc = UiValuesNative.Unavailable;  // no item detail occurrence on this thread
        Assert.Equal(0u, UiTooltipNative.PerksShown());
        FakeUiValues.ShownRc = 0;
        FakeUiValues.ShownMask = 0xffff_ffff;
        Assert.Equal(UiValuesNative.PerkSlotMask, UiTooltipNative.PerksShown());
    }

    [Fact]
    public void An_older_core_or_a_row_that_is_off_refuses_and_shows_nothing()
    {
        // a core older than 0.2.0-dev.33.3: the table ends before tooltip_perks
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.BarFlagsTable);
        UiValuesNative.ResetForTests();
        Assert.Null(UiValuesNative.PerksT);
        Assert.Throws<KilnUnavailableException>(() => UiTooltipNative.RegisterPerks((in UiItemView v, ref uint m, Span<uint> p) => true));
        FakeUiValues.ShownMask = 0b1;
        Assert.Equal(0u, UiTooltipNative.PerksShown());

        // an unqualified client build: the row is off
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.PerksTable);
        UiValuesNative.ResetForTests();
        Backend.Current = new FakeUiValues.Backend(new HashSet<string>(Rows.Where(r => r != "ui.tooltip.perks")));
        Assert.Equal(UiTooltipNative.PerksCapability, Assert.Throws<KilnUnavailableException>(() =>
            UiTooltipNative.RegisterPerks((in UiItemView v, ref uint m, Span<uint> p) => true)).Capability);
        Assert.Throws<ArgumentNullException>(() => UiTooltipNative.RegisterPerks(null!));
    }
}
