// SPDX-License-Identifier: MIT
// UiDraw.BeginTable(id, showHeaders, params UiTableColumn[]) (33.x, GitHub issue 276): the column flags kiln.ui's
// table_setup_column passes to ImGui (fixed, stretch, no resize, no header label), a fixed width times Ui.Scale once and a
// stretch weight never scaled, no header row on request, names always registered, aligned labels through kiln.ui.blocks'
// table_header_label (a kiln.ui without it: the header row as before), bad columns refused before the table begins, a
// table that does not begin, and the old BeginTable(id, params string[]) unchanged (BeginTable(id), BeginTable(id, null)).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiTableTests;

[Collection(UiSerial.Name)]
public sealed unsafe class UiTableColumnsTests : IDisposable
{
    private const uint Stretch = 1u << 3, Fixed = 1u << 4, NoResize = 1u << 5, NoHeaderLabel = 1u << 12;
    private const uint LegacyTableFlags = 1u | (1u << 6) | (1u << 7);

    private static readonly List<string> Calls = [];
    private static bool _begins = true;

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly FakeUiTable.Backend _backend = new();
    private UiDraw.BlocksTableTables* _blocks;

    public UiTableColumnsTests()
    {
        FakeUiTable.Install();
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.BeginTable = &BeginTable;
        t.TableSetupColumn = &SetupColumn;
        t.TableHeadersRow = &HeadersRow;
        t.EndTable = &EndTable;
        Backend.Current = _backend;
        UiNative.ResetForTests();
        Calls.Clear();
        _begins = true;
        Scale(1);
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        if (_blocks != null) NativeMemory.Free(_blocks);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BeginTable(NativeStr id, int columns, uint flags)
    {
        Calls.Add($"begin {id} {columns} {flags}");
        return _begins ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetupColumn(NativeStr label, uint flags, float width) =>
        Calls.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"column '{label}' {flags} {width}"));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HeadersRow() => Calls.Add("headers");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void EndTable() => Calls.Add("end");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte HeaderLabel(int column, NativeStr label, float align)
    {
        Calls.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"label {column} '{label}' {align}"));
        return 1;
    }

    private static void Scale(float s) =>
        UiEngine.DrawContext.Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = s };

    // a kiln.ui.blocks with table_header_label (this Kiln's), or the one before it (input_flags last)
    private void Blocks(bool withLabels)
    {
        _blocks = (UiDraw.BlocksTableTables*)NativeMemory.AllocZeroed((nuint)sizeof(UiDraw.BlocksTableTables));
        _blocks->Base.Header.Size = withLabels ? (uint)sizeof(UiDraw.BlocksTableTables) : (uint)sizeof(UiNative.BlocksTable);
        _blocks->Base.Header.Version = 1;
        var slots = (nint*)((byte*)_blocks + sizeof(ServiceHeader));
        for (var i = 0; i < 5; i++) slots[i] = 1;  // never called here
        if (withLabels) _blocks->TableHeaderLabel = &HeaderLabel;
        FakeUiTable.Other["kiln.ui.blocks"] = (nint)_blocks;
        UiNative.ResetForTests();
    }

    private static UiDraw Ui => UiEngine.DrawContext;

    // ---- the old overload ----

    [Fact]
    public void The_old_overload_is_unchanged()
    {
        Assert.True(Ui.BeginTable("t", "Name", "Count"));
        Assert.Equal(["begin t 2 " + LegacyTableFlags, "column 'Name' 0 0", "column 'Count' 0 0", "headers"], Calls);
    }

    [Fact]
    public void Legacy_calls_without_columns_or_with_null_stay_on_the_old_overload_and_answer_false()
    {
        Assert.False(Ui.BeginTable("t"));
        Assert.False(Ui.BeginTable("t", null!));
        Assert.False(Ui.BeginTable("t", Array.Empty<string>()));
        Assert.Empty(Calls);
        string[] array = ["A"];
        Assert.True(Ui.BeginTable("t", array));  // a params array still binds there
        Assert.Equal(["begin t 1 " + LegacyTableFlags, "column 'A' 0 0", "headers"], Calls);
    }

    // ---- the new overload ----

    [Fact]
    public void Mixed_fixed_and_stretch_columns_pass_their_flags_and_sizes()
    {
        Assert.True(Ui.BeginTable("cats", true,
            new UiTableColumn("Icon", 32, UiColumnSizing.Fixed, NoResize: true),
            new UiTableColumn("Name", 2),
            new UiTableColumn("Note"),
            new UiTableColumn("Count", 0, UiColumnSizing.Fixed)));
        Assert.Equal([
            "begin cats 4 " + LegacyTableFlags,
            $"column 'Icon' {Fixed | NoResize} 32",
            $"column 'Name' {Stretch} 2",
            $"column 'Note' {Stretch} 0",
            $"column 'Count' {Fixed} 0",
            "headers",
        ], Calls);
    }

    [Fact]
    public void A_fixed_width_is_scaled_once_and_a_weight_never()
    {
        Scale(1.5f);
        Assert.True(Ui.BeginTable("t", false, new UiTableColumn("A", 40, UiColumnSizing.Fixed), new UiTableColumn("B", 3)));
        Assert.Contains($"column 'A' {Fixed} 60", Calls);
        Assert.Contains($"column 'B' {Stretch} 3", Calls);
        Calls.Clear();
        Scale(2);
        Assert.True(Ui.BeginTable("t", false, new UiTableColumn("A", 40, UiColumnSizing.Fixed), new UiTableColumn("B", 3)));
        Assert.Contains($"column 'A' {Fixed} 80", Calls);
        Assert.Contains($"column 'B' {Stretch} 3", Calls);
    }

    [Fact]
    public void Without_headers_the_names_are_still_registered_and_no_header_row_is_drawn()
    {
        Blocks(withLabels: true);
        Assert.True(Ui.BeginTable("t", false, new UiTableColumn("Left"), new UiTableColumn("Right", HeaderAlign: TextAlign.Right)));
        Assert.Equal(["begin t 2 " + LegacyTableFlags, $"column 'Left' {Stretch} 0", $"column 'Right' {Stretch} 0"], Calls);
    }

    [Fact]
    public void Aligned_labels_are_drawn_into_the_real_header_row()
    {
        Blocks(withLabels: true);
        Assert.True(Ui.BeginTable("t", true,
            new UiTableColumn("Name"),
            new UiTableColumn("Count", 60, UiColumnSizing.Fixed, HeaderAlign: TextAlign.Right),
            new UiTableColumn("État ✓", HeaderAlign: TextAlign.Center),
            new UiTableColumn("", HeaderAlign: TextAlign.Center)));
        Assert.Equal([
            "begin t 4 " + LegacyTableFlags,
            $"column 'Name' {Stretch} 0",
            $"column 'Count' {Fixed | NoHeaderLabel} 60",
            $"column 'État ✓' {Stretch | NoHeaderLabel} 0",
            $"column '' {Stretch | NoHeaderLabel} 0",
            "headers",
            "label 1 'Count' 1",
            "label 2 'État ✓' 0.5",
            "label 3 '' 0.5",
        ], Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    [InlineData(48)]
    [InlineData(55)]
    [InlineData(56)]
    public void A_kiln_ui_without_the_label_slot_draws_the_header_row_as_before(int bytes)
    {
        Assert.Equal(48, sizeof(UiNative.BlocksTable));
        Assert.Equal(56, sizeof(UiDraw.BlocksTableTables));
        Assert.Equal(48, (int)Marshal.OffsetOf<UiDraw.BlocksTableTables>(nameof(UiDraw.BlocksTableTables.TableHeaderLabel)));
        if (bytes != 0)
        {
            // Old tables have a callable canary just outside the advertised prefix. A missing size guard must fail.
            Blocks(withLabels: bytes < 56);
            _blocks->Base.Header.Size = (uint)bytes;
        }
        Assert.True(Ui.BeginTable("t", true, new UiTableColumn("Count", HeaderAlign: TextAlign.Right)));
        Assert.Equal(["begin t 1 " + LegacyTableFlags, $"column 'Count' {Stretch} 0", "headers"], Calls);
    }

    [Fact]
    public void Without_the_main_ui_service_the_new_overload_is_inactive()
    {
        FakeUiTable.Free();
        Assert.False(Ui.BeginTable("t", true, new UiTableColumn("Count", HeaderAlign: TextAlign.Right)));
        Assert.Empty(Calls);
    }

    [Fact]
    public void A_table_that_does_not_begin_sets_up_nothing_and_needs_no_end()
    {
        _begins = false;
        Assert.False(Ui.BeginTable("t", true, new UiTableColumn("A")));
        Assert.Equal(["begin t 1 " + LegacyTableFlags], Calls);
        Calls.Clear();
        Assert.False(Ui.BeginTable("t", true));
        Assert.Empty(Calls);
    }

    public static TheoryData<UiTableColumn> BadColumns() =>
    [
        new UiTableColumn("A", -1),
        new UiTableColumn("A", float.NaN),
        new UiTableColumn("A", float.PositiveInfinity, UiColumnSizing.Fixed),
        new UiTableColumn("A", 0, (UiColumnSizing)7),
        new UiTableColumn("A", HeaderAlign: (TextAlign)9),
    ];

    [Theory]
    [MemberData(nameof(BadColumns))]
    public void A_bad_column_is_refused_before_the_table_begins(UiTableColumn bad)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.BeginTable("t", true, new UiTableColumn("Good"), bad));
        Assert.Empty(Calls);
    }

    [Fact]
    public void Scaled_width_and_total_weight_must_be_representable_before_begin()
    {
        Scale(2);
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.BeginTable("t", true, new UiTableColumn("A", float.MaxValue, UiColumnSizing.Fixed)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.BeginTable("t", true,
            new UiTableColumn("A", float.MaxValue), new UiTableColumn("B", float.MaxValue)));
        Assert.Empty(Calls);
    }

    [Fact]
    public void A_later_name_must_fit_the_native_signed_16_bit_UTF8_offset()
    {
        var label = new string('é', 16384);
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.BeginTable("t", true, new UiTableColumn(label), new UiTableColumn("B")));
        Assert.Empty(Calls);
        Assert.True(Ui.BeginTable("t", true, new UiTableColumn(label[..^1]), new UiTableColumn("B")));
        Ui.EndTable();
    }

    [Fact]
    public void Null_columns_are_refused_before_the_table_begins()
    {
        Assert.Throws<ArgumentNullException>(() => Ui.BeginTable("t", true, (UiTableColumn[])null!));
        Assert.Throws<ArgumentNullException>(() => Ui.BeginTable("t", true, new UiTableColumn("A"), null!));
        Assert.Empty(Calls);
    }

    [Fact]
    public void Columns_and_sizings_always_have_a_name()
    {
        Assert.Equal("Count", new UiTableColumn("Count##c").DisplayName);
        Assert.Equal("Column", new UiTableColumn("").DisplayName);
        Assert.Equal("Column", new UiTableColumn("##only-id").DisplayName);
        Assert.Equal("Column", new UiTableColumn(null!).DisplayName);
        Assert.Equal("Stretch", UiColumnSizing.Stretch.DisplayName());
        Assert.Equal("Fixed width", UiColumnSizing.Fixed.DisplayName());
        Assert.False(string.IsNullOrWhiteSpace(((UiColumnSizing)42).DisplayName()));
    }
}
