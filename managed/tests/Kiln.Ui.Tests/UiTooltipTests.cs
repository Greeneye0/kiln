// SPDX-License-Identifier: MIT
// Ui.Tooltip against the fake kiln.ui.values table: lines registered for the game's own item detail view (their colour,
// size and place reach the native writer as KilnUiLineFlags), the fallback to the details window on a native service
// without the tooltip slots, value providers (factors multiply, a refusal keeps, a bad factor is a fault) and the error
// rule. The drawing itself is native/core/tests/ui_values_tooltip_test.inc's.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace UiValuesTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class UiTooltipTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private static readonly string[] Rows =
        ["ui.values.detail", "ui.values.tooltip_lines", "ui.tooltip.lines", "ui.tooltip.values"];

    public UiTooltipTests()
    {
        _previous = Backend.Current;
        FakeUiValues.Install();
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.TooltipTable);
        Backend.Current = new FakeUiValues.Backend(new HashSet<string>(Rows));
        UiValuesNative.ResetForTests();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        UiTooltipBridge.ResetForTests();
        UiTooltipNative.ResetForTests();
        Events.Reset();
    }

    public void Dispose()
    {
        UiTooltipNative.ResetForTests();
        UiTooltipBridge.ResetForTests();
        Events.Reset();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        Backend.Current = _previous;
        UiValuesNative.ResetForTests();
        FakeUiValues.Free();
    }

    private static readonly List<(ulong Text, uint Flags)> Appended = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int AppendLine(UiValuesNative.LineWriter* w, ulong id, uint flags)
    {
        if (w->Count >= w->Capacity) return UiValuesNative.BufferTooSmall;
        Appended.Add((id, flags));
        w->Count++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Append(UiValuesNative.LineWriter* w, ulong id)
    {
        if (w->Count >= w->Capacity) return UiValuesNative.BufferTooSmall;
        Appended.Add((id, 0xFFFF_FFFF));  // the plain append: no flags at all
        w->Count++;
        return 0;
    }

    private static (int Rc, List<(string Text, uint Flags)> Lines) CallLines(bool styled = true, uint capacity = 16, UiValuesNative.ItemView? view = null)
    {
        var fn = (delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, UiValuesNative.LineWriter*, void*, int>)FakeUiValues.LinesFn;
        UiValuesNative.ProviderContext c = default;
        c.Size = (uint)sizeof(UiValuesNative.ProviderContext);
        c.Text = FakeUiValues.Ops;
        UiValuesNative.ItemView v = view ?? default;
        v.Size = (uint)sizeof(UiValuesNative.ItemView);
        v.Item = 0xAA;
        UiValuesNative.LineWriter w = default;
        // an older native writer ends before AppendLine
        w.Size = styled ? (uint)sizeof(UiValuesNative.LineWriter) : (uint)(sizeof(UiValuesNative.LineWriter) - 8);
        w.Capacity = capacity;
        w.Append = &Append;
        if (styled) w.AppendLine = &AppendLine;
        Appended.Clear();
        var rc = fn(&c, &v, &w, (void*)FakeUiValues.LinesUser);
        return (rc, Appended.Select(a => (FakeUiValues.Texts[a.Text], a.Flags)).ToList());
    }

    private static (int Rc, float Scale) CallScale(float scale, UiValuesNative.ItemView? view = null)
    {
        var fn = (delegate* unmanaged[Cdecl]<UiValuesNative.ProviderContext*, UiValuesNative.ItemView*, float*, void*, int>)FakeUiValues.ValuesFn;
        UiValuesNative.ProviderContext c = default;
        c.Size = (uint)sizeof(UiValuesNative.ProviderContext);
        c.Text = FakeUiValues.Ops;
        UiValuesNative.ItemView v = view ?? default;
        v.Size = (uint)sizeof(UiValuesNative.ItemView);
        v.Item = 0xAA;
        var rc = fn(&c, &v, &scale, (void*)FakeUiValues.ValuesUser);
        return (rc, scale);
    }

    [Fact]
    public void The_native_records_have_the_C_layout()
    {
        Assert.Equal(296, sizeof(UiValuesNative.LineWriter));
        Assert.Equal(288, (int)Marshal.OffsetOf<UiValuesNative.LineWriter>(nameof(UiValuesNative.LineWriter.AppendLine)));
        Assert.Equal(152, sizeof(UiValuesNative.TooltipNativeState));
        Assert.Equal(152, sizeof(UiValuesNative.TooltipTable));
    }

    [Fact]
    public void AddLines_registers_for_the_game_tooltip_and_passes_colour_size_and_place()
    {
        using var end = Ui.Tooltip.AddLines(new ItemId(0xAA), (in UiValueContext c, in UiItemView v) =>
            UiTooltipLines.With(new TooltipLine("+12 % fire", TooltipColor.Positive), new TooltipLine("Set: 2 of 4", TooltipColor.Epic, Small: true)));
        Assert.True(end.Ok);
        Assert.Equal(UiValuesNative.LinesInGameTooltip, FakeUiValues.NativeLinesFlags);
        var (rc, lines) = CallLines();
        Assert.Equal(0, rc);
        Assert.Equal([("+12 % fire", 1u), ("Set: 2 of 4", 6u | 0x10u)], lines);
        using var after = Ui.Tooltip.AddLines((in UiValueContext c, in UiItemView v) => UiTooltipLines.With(new TooltipLine("Affix: sharp")), TooltipPlace.AfterStats);
        Assert.Equal([("Affix: sharp", 0x100u)], CallLines().Lines);
        Assert.Equal([("Affix: sharp", 0xFFFF_FFFFu)], CallLines(styled: false).Lines);  // an older writer: text only
    }

    [Fact]
    public void TooltipStatsRemainingLineSpaceIsScopedToTheCurrentWriter()
    {
        using var reg = Ui.Tooltip.AddInstanceLines((in UiValueContext c, in UiItemView v) =>
            UiTooltipLines.With(new TooltipLine($"space {UiTooltipNative.LineCapacity}")));
        Assert.Equal("space 2", Assert.Single(CallLines(capacity: 2).Lines).Text);
        Assert.Equal(16, UiTooltipNative.LineCapacity);
        Assert.Equal("space 7", Assert.Single(CallLines(styled: false, capacity: 7).Lines).Text);
        Assert.Equal(16, UiTooltipNative.LineCapacity);
    }

    [Fact]
    public void A_refusal_or_too_many_lines_adds_none_and_a_bad_colour_is_a_fault()
    {
        var answer = UiTooltipLines.Refuse("no data yet");
        using var reg = Ui.Tooltip.AddLines((in UiValueContext c, in UiItemView v) => answer);
        Assert.Equal(UiValuesNative.Unavailable, CallLines().Rc);
        answer = UiTooltipLines.With(Enumerable.Range(1, 5).Select(i => new TooltipLine($"line {i}")).ToArray());
        Assert.Equal(UiValuesNative.Unavailable, CallLines(capacity: 4).Rc);
        answer = UiTooltipLines.With(new TooltipLine("x", (TooltipColor)12));
        Assert.Equal(UiValuesNative.Internal, CallLines().Rc);
        answer = UiTooltipLines.With(default(TooltipLine));
        Assert.Equal(UiValuesNative.Internal, CallLines().Rc);
        Assert.Throws<ArgumentNullException>(() => Ui.Tooltip.AddLines(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.Tooltip.AddLines((in UiValueContext c, in UiItemView v) => UiTooltipLines.None, (TooltipPlace)7));
    }

    [Fact]
    public void AddLines_on_a_native_service_without_tooltip_slots_feeds_the_details_window()
    {
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.Table);
        UiValuesNative.ResetForTests();
        using var reg = Ui.Tooltip.AddLines((in UiValueContext c, in UiItemView v) =>
            UiTooltipLines.With(new TooltipLine("in the window", TooltipColor.Rare)));
        Assert.True(reg.Ok);
        Assert.Equal(0u, FakeUiValues.NativeLinesFlags);  // registered through tooltip_lines
        Assert.Equal([("in the window", 0xFFFF_FFFFu)], CallLines(styled: false).Lines);
        Assert.False(Ui.Tooltip.InGame);
        Assert.Throws<KilnUnavailableException>(() => Ui.Tooltip.AddValues((in UiValueContext c, in UiItemView v) => UiTooltipScale.None));
    }

    [Fact]
    public void AddValues_factors_multiply_a_refusal_keeps_and_a_bad_factor_is_a_fault()
    {
        var answer = UiTooltipScale.By(1.5f);
        using var reg = Ui.Tooltip.AddValues(new ItemId(0xAA), (in UiValueContext c, in UiItemView v) => answer);
        Assert.Equal((0, 3.0f), CallScale(2.0f));
        answer = UiTooltipScale.Refuse("no instance data");
        Assert.Equal((UiValuesNative.Unavailable, 2.0f), CallScale(2.0f));
        answer = UiTooltipScale.By(float.NaN);
        Assert.Equal(UiValuesNative.Internal, CallScale(2.0f).Rc);
        answer = UiTooltipScale.By(600);
        Assert.Equal(UiValuesNative.Internal, CallScale(2.0f).Rc);  // 1200 in all: over 1000
    }

    [Fact]
    public void Values_without_their_row_throw_and_InGame_follows_the_native_state()
    {
        Backend.Current = new FakeUiValues.Backend(new HashSet<string>(["ui.values.detail", "ui.values.tooltip_lines"]));
        Assert.Equal(Ui.Tooltip.ValuesCapability, Assert.Throws<KilnUnavailableException>(() =>
            Ui.Tooltip.AddValues((in UiValueContext c, in UiItemView v) => UiTooltipScale.None)).Capability);
        Assert.False(Ui.Tooltip.InGame);
        FakeUiValues.NativeLinesOn = 1;
        Assert.True(Ui.Tooltip.InGame);
    }

    // ---- kiln#249: the opt-in for a provider that reads the exact item ----

    private const uint Detail = 8, Slot = 4, Client = 1, Server = 2;

    private static UiValuesNative.ItemView ProvenView() => new()
    {
        Flags = Detail | Slot | Client | Server, ClientEntity = 900, ServerEntity = 900, InventoryPage = 0x5000, Item = 0xAA,
    };

    [Fact]
    public void AddInstanceLines_asks_native_for_the_server_entity_and_AddLines_does_not()
    {
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.TooltipFlagsTable);
        using var plain = Ui.Tooltip.AddLines((in UiValueContext c, in UiItemView v) => UiTooltipLines.None);
        Assert.Equal(UiValuesNative.LinesInGameTooltip, FakeUiValues.NativeLinesFlags);
        using var any = Ui.Tooltip.AddInstanceLines((in UiValueContext c, in UiItemView v) => UiTooltipLines.None);
        Assert.True(any.Ok);
        Assert.Equal(UiValuesNative.LinesInGameTooltip | UiValuesNative.LinesServerEntity, FakeUiValues.NativeLinesFlags);
        using var one = Ui.Tooltip.AddInstanceLines(new ItemId(0xAA), (in UiValueContext c, in UiItemView v) =>
            UiTooltipLines.With(new TooltipLine("Affix: sharp")), TooltipPlace.AfterStats);
        Assert.Equal(UiValuesNative.LinesInGameTooltip | UiValuesNative.LinesServerEntity, FakeUiValues.NativeLinesFlags);
        Assert.Equal([("Affix: sharp", 0x100u)], CallLines().Lines);  // the place and the lines are AddLines' own
    }

    [Fact]
    public void AddInstanceValues_registers_through_tooltip_values_flags_and_AddValues_through_tooltip_values()
    {
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.TooltipFlagsTable);
        using var plain = Ui.Tooltip.AddValues((in UiValueContext c, in UiItemView v) => UiTooltipScale.None);
        Assert.Equal(FakeUiValues.PlainValues, FakeUiValues.ValuesFlags);
        using var any = Ui.Tooltip.AddInstanceValues((in UiValueContext c, in UiItemView v) => UiTooltipScale.None);
        Assert.True(any.Ok);
        Assert.Equal(UiValuesNative.ValuesServerEntity, FakeUiValues.ValuesFlags);
        using var one = Ui.Tooltip.AddInstanceValues(new ItemId(0xAA), (in UiValueContext c, in UiItemView v) => UiTooltipScale.By(2));
        Assert.Equal(UiValuesNative.ValuesServerEntity, FakeUiValues.ValuesFlags);
        Assert.Equal(2f, CallScale(1f).Scale);
    }

    [Fact]
    public void On_a_core_without_tooltip_values_flags_an_instance_provider_works_and_asks_for_nothing_more()
    {
        // header.size stops before tooltip_values_flags: an older core. The provider is registered as AddLines / AddValues do
        // (a flag bit that core does not know would be refused); it is told no entity, as everywhere on that core.
        Assert.Equal((uint)sizeof(UiValuesNative.TooltipTable), FakeUiValues.Table->Header.Size);
        var scales = new List<EntityId>();
        using var lines = Ui.Tooltip.AddInstanceLines((in UiValueContext c, in UiItemView v) => UiTooltipLines.With(new TooltipLine("x")));
        Assert.True(lines.Ok);
        Assert.Equal(UiValuesNative.LinesInGameTooltip, FakeUiValues.NativeLinesFlags);
        using var values = Ui.Tooltip.AddInstanceValues((in UiValueContext c, in UiItemView v) =>
        {
            scales.Add(v.ServerEntity);
            return UiTooltipScale.By(1.5f);
        });
        Assert.True(values.Ok);
        Assert.Equal(FakeUiValues.PlainValues, FakeUiValues.ValuesFlags);
        Assert.Equal(1.5f, CallScale(1f, new UiValuesNative.ItemView { Flags = Detail | Client, ClientEntity = 900 }).Scale);
        Assert.Equal([EntityId.None], scales);
    }

    [Fact]
    public void An_instance_provider_is_told_the_entity_native_proved_and_a_type_only_provider_never()
    {
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.TooltipFlagsTable);
        var asked = new List<(EntityId Server, uint Flags)>();
        using var instance = Ui.Tooltip.AddInstanceLines((in UiValueContext c, in UiItemView v) =>
        {
            asked.Add((v.ServerEntity, v.Flags));
            return UiTooltipLines.With(new TooltipLine("line"));
        });
        Assert.Equal(0, CallLines(view: ProvenView()).Rc);
        Assert.Equal(0, CallLines(view: new UiValuesNative.ItemView { Flags = Detail | Slot | Client, ClientEntity = 960, Item = 0xAA }).Rc);
        Assert.Equal([(new EntityId(900), Detail | Slot | Client | Server), (EntityId.None, Detail | Slot | Client)], asked);

        // a core (or a table of a test) that fills the entity for every provider: one that did not ask still sees none
        var plainSaw = new List<(EntityId Server, uint Flags)>();
        using var plain = Ui.Tooltip.AddLines((in UiValueContext c, in UiItemView v) =>
        {
            plainSaw.Add((v.ServerEntity, v.Flags));
            return UiTooltipLines.With(new TooltipLine("line"));
        });
        Assert.Equal(0, CallLines(view: ProvenView()).Rc);
        Assert.Equal([(EntityId.None, Detail | Slot | Client)], plainSaw);
    }

    [Fact]
    public void A_values_provider_shaped_like_the_gear_keepers_reads_the_entity_it_asked_for()
    {
        // Kiln's own GearKeep: an any-item provider that answers by the item's synced value under ServerEntity and passes
        // for an item without one (a factor of 1)
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.TooltipFlagsTable);
        var kept = new Dictionary<EntityId, float> { [new EntityId(900)] = 1.5f };
        using var reg = Ui.Tooltip.AddInstanceValues((in UiValueContext c, in UiItemView v) =>
            v.ServerEntity.IsNone || !kept.TryGetValue(v.ServerEntity, out var f) ? UiTooltipScale.None : UiTooltipScale.By(f));
        Assert.Equal(UiValuesNative.ValuesServerEntity, FakeUiValues.ValuesFlags);
        Assert.Equal(1.5f, CallScale(1f, ProvenView()).Scale);
        Assert.Equal(1f, CallScale(1f, new UiValuesNative.ItemView { Flags = Detail | Slot | Client, ClientEntity = 900, Item = 0xAA }).Scale);  // not proven
        Assert.Equal(1f, CallScale(1f, new UiValuesNative.ItemView { Flags = Detail | Slot | Client | Server, ClientEntity = 960, ServerEntity = 960, Item = 0xAA }).Scale);  // proven, no kept value
        // a type-only values provider is handed none even by a table that fills it
        reg.Dispose();
        var saw = new List<EntityId>();
        using var plain = Ui.Tooltip.AddValues((in UiValueContext c, in UiItemView v) =>
        {
            saw.Add(v.ServerEntity);
            return UiTooltipScale.None;
        });
        CallScale(1f, ProvenView());
        Assert.Equal([EntityId.None], saw);
    }
}
