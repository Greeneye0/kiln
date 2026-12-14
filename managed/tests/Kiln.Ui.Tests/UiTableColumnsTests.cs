// SPDX-License-Identifier: MIT
// UiDraw.BeginTable with described columns (GitHub issue 276, since 0.2.0-dev.33.2): a UiTableColumn's width, sizing, resizing
// and header alignment reach kiln.ui's table calls (table_setup_column's flags and width, table_headers_row), a table can go
// without Kiln's header row, Kiln draws a header row with centred and right headers, CellAlign moves the cursor in a cell, and
// BeginTable(id, params string[]) makes the calls it always made. No game: a fake kiln.ui table records the calls.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiTableColumnsTests;

[Collection(UiSerial.Name)]
public sealed unsafe class UiTableColumnsTests : IDisposable
{
    private static readonly List<string> Calls = [];
    private static bool _shown = true;
    private static bool _hideColumn;
    private static int _columnsSeen;

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly UiDraw _ui;

    public UiTableColumnsTests()
    {
        FakeUiTable.Install();
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.BeginTable = &BeginTable;
        t.TableSetupColumn = &SetupColumn;
        t.TableHeadersRow = &HeadersRow;
        t.TableNextRow = &NextRow;
        t.TableNextColumn = &NextColumn;
        t.EndTable = &EndTable;
        t.Text = &Text;
        t.TextSize = &TextSize;
        FakeUiTable.Table->Base.SetCursorPos = &SetCursorPos;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiWindowChrome.ResetForTests();
        Calls.Clear();
        _shown = true;
        _hideColumn = false;
        _columnsSeen = 0;
        _ui = UiEngine.DrawContext;
        _ui.Frame = new UiNative.Frame { DpiScale = 2, Number = 51 };  // Scale is 2 without the chrome
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiWindowChrome.ResetForTests();
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BeginTable(NativeStr id, int columns, uint flags)
    {
        Calls.Add($"table {id} {columns} {flags}");
        return _shown ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetupColumn(NativeStr name, uint flags, float width) => Calls.Add($"column {name} {flags} {width}");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HeadersRow() => Calls.Add("headers");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NextRow() { Calls.Add("row"); _columnsSeen = 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte NextColumn()
    {
        var hidden = _hideColumn && _columnsSeen == 1;  // the second column is one the player hid
        _columnsSeen++;
        Calls.Add(hidden ? "cell (hidden)" : "cell");
        return hidden ? (byte)0 : (byte)1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void EndTable() => Calls.Add("end");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Text(NativeStr s) => Calls.Add($"text {s}");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(NativeStr s, float size, float* w, float* h)
    {
        *w = 8 * (float)s.Len;  // the fake cursor answers a cell 600 pixels wide, the cursor at x 0, y 0
        *h = 16;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetCursorPos(float x, float y) => Calls.Add($"cursor {x} {y}");

    private const uint Resizable = 1u << 0, RowBg = 1u << 6, BordersInnerH = 1u << 7, TableFlags = Resizable | RowBg | BordersInnerH;
    private const uint Stretch = 1u << 3, Fixed = 1u << 4, NoResize = 1u << 5;

    [Fact]
    public void The_string_overload_makes_the_calls_it_always_made()
    {
        Assert.True(_ui.BeginTable("t", "Item", "Count"));
        Assert.Equal([$"table t 2 {TableFlags}", "column Item 0 0", "column Count 0 0", "headers"], Calls);
        Calls.Clear();
        Assert.False(_ui.BeginTable("t"));  // still the string overload (the old one wins the tie), no columns, no calls
        Assert.Empty(Calls);
    }

    [Fact]
    public void A_column_s_sizing_width_and_resizing_reach_the_native_setup_call()
    {
        var shown = _ui.BeginTable("cats",
            new UiTableColumn("Shown", 40, UiColumnSizing.Fixed, NoResize: true),
            new UiTableColumn("Name"),
            new UiTableColumn("Cost", 2.5f),
            new UiTableColumn("Auto", Sizing: UiColumnSizing.Fixed),
            new UiTableColumn("Bad", float.NaN, UiColumnSizing.Fixed),
            new UiTableColumn("Neg", -3));
        Assert.True(shown);
        Assert.Equal([
            $"table cats 6 {TableFlags}",
            $"column Shown {Fixed | NoResize} 80",   // 40 UI units at scale 2
            $"column Name {Stretch} 0",              // a weight of 0 is ImGui's 1
            $"column Cost {Stretch} 2.5",            // a weight is not scaled
            $"column Auto {Fixed} 0",                // fits its header and cells
            $"column Bad {Fixed} 0",                 // not a width: ImGui's own
            $"column Neg {Stretch} 0",
            "headers",                               // every header left: ImGui's header row
        ], Calls);
    }

    [Fact]
    public void A_header_that_is_not_left_has_kilns_own_header_row()
    {
        Assert.True(_ui.BeginTable("cats",
            new UiTableColumn("Shown", 40, UiColumnSizing.Fixed, TextAlign.Center),
            new UiTableColumn("Name"),
            new UiTableColumn("Cost##cost", 60, UiColumnSizing.Fixed, TextAlign.Right)));
        Assert.Equal([
            $"table cats 3 {TableFlags}",
            $"column Shown {Fixed} 80",
            $"column Name {Stretch} 0",
            $"column Cost##cost {Fixed} 120",
            "row",
            "cell", "cursor 280 0", "text Shown",   // (600 - 5 * 8) / 2 into the cell
            "cell", "text Name",                     // left: the cursor stays
            "cell", "cursor 568 0", "text Cost",     // 600 - 4 * 8, and the id part is not shown
        ], Calls);
    }

    [Fact]
    public void A_column_the_player_hid_gets_no_header_text()
    {
        _hideColumn = true;
        Assert.True(_ui.BeginTable("cats", new UiTableColumn("A", HeaderAlign: TextAlign.Center), new UiTableColumn("B", HeaderAlign: TextAlign.Right)));
        Assert.Equal(["row", "cell", "cursor 296 0", "text A", "cell (hidden)"], Calls.Skip(3));
    }

    [Fact]
    public void A_table_can_go_without_the_header_row()
    {
        Assert.True(_ui.BeginTable("mine", new UiTableOptions { HeaderRow = false }, new UiTableColumn("A", 30, UiColumnSizing.Fixed), new UiTableColumn("B")));
        Assert.Equal([$"table mine 2 {TableFlags}", $"column A {Fixed} 60", $"column B {Stretch} 0"], Calls);
        Calls.Clear();
        // not even Kiln's own cells when a header is not left
        Assert.True(_ui.BeginTable("mine2", new UiTableOptions { HeaderRow = false }, new UiTableColumn("A", HeaderAlign: TextAlign.Center)));
        Assert.Equal([$"table mine2 1 {TableFlags}", $"column A {Stretch} 0"], Calls);
        Assert.True(new UiTableOptions().HeaderRow);
        Calls.Clear();
        // null options: the defaults
        Assert.True(_ui.BeginTable("mine3", (UiTableOptions?)null, new UiTableColumn("A")));
        Assert.Equal("headers", Calls[^1]);
    }

    [Fact]
    public void A_hidden_table_sets_nothing_up_and_no_columns_is_no_table()
    {
        _shown = false;
        Assert.False(_ui.BeginTable("cats", new UiTableColumn("A", HeaderAlign: TextAlign.Center)));
        Assert.Equal([$"table cats 1 {TableFlags}"], Calls);
        Calls.Clear();
        Assert.False(_ui.BeginTable("cats", new UiTableOptions(), []));
        Assert.Empty(Calls);
        Assert.Throws<ArgumentNullException>(() => _ui.BeginTable("cats", (UiTableColumn[])null!));
        Assert.Throws<ArgumentNullException>(() => _ui.BeginTable("cats", new UiTableColumn("A"), null!));
        Assert.Empty(Calls);  // checked before the table began: nothing left open
    }

    [Fact]
    public void CellAlign_puts_the_next_widget_in_its_cell()
    {
        _ui.CellAlign(TextAlign.Left, 20);     // the cursor stays
        _ui.CellAlign(TextAlign.Center, 20);   // (600 - 20) / 2
        _ui.CellAlign(TextAlign.Right, 20);
        _ui.CellAlign(TextAlign.Center, 700);  // wider than the cell: starts at the left
        _ui.CellAlign(TextAlign.Right, float.NaN);
        Assert.Equal(["cursor 290 0", "cursor 580 0"], Calls);
    }

    [Fact]
    public void The_column_types_have_the_defaults_the_issue_asks_for()
    {
        var c = new UiTableColumn("Name");
        Assert.Equal((0f, UiColumnSizing.Stretch, TextAlign.Left, false), (c.Width, c.Sizing, c.HeaderAlign, c.NoResize));
        Assert.Equal(UiColumnSizing.Stretch, default);
    }
}
