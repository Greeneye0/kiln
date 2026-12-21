// SPDX-License-Identifier: MIT
// UiDraw.BeginTableWith's sorting and ui.TableSort(): a UiTableOptions.Sortable table gets Dear ImGui's sortable bit
// only when kiln.ui has the table_sort_specs slot (an older kiln-ui.dll draws the table without sort headers rather than
// with headers that sort nothing), a UiTableColumn.Sortable false column gets ImGui's NoSort, and TableSort answers
// the slot's sort (column, direction, changed) or null when the table has no sort now. No game: a fake kiln.ui table
// with the tail records the calls and answers the sort; a second class runs the same calls on a fake without the tail.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiTableSortingTests;

[Collection(UiSerial.Name)]
public sealed unsafe class UiTableSortingTests : IDisposable
{
    private static readonly List<string> Calls = [];
    private static bool _shown = true;
    private static bool _sortAnswered = true;
    private static UiNative.TableSortInfo _sortAnswer;

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly UiDraw _ui;

    public UiTableSortingTests()
    {
        FakeUiTable.Free();
        // a table that reaches the sort tail: Header.Size past mod_keys_blocked, so UiNative takes the slot
        var table = NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableSort));
        FakeUiTable.Table = (UiNative.Table4*)table;
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.Header.Size = (uint)sizeof(UiNative.TableSort);
        t.Header.Version = 4;
        t.BeginTable = &BeginTable;
        t.TableSetupColumn = &SetupColumn;
        t.TableHeadersRow = &HeadersRow;
        // every slot a test does not set: a no-op answering 0, so nothing unplanned can crash
        var slots = (nint*)((byte*)table + sizeof(ServiceHeader));
        for (var i = 0; i < (sizeof(UiNative.TableSort) - sizeof(ServiceHeader)) / sizeof(nint); i++)
            if (slots[i] == 0) slots[i] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Zero;
        ((UiNative.TableSort*)table)->SortSpecsFn = &SortSpecs;
        _shown = true;
        _sortAnswered = true;
        _sortAnswer = default;
        Calls.Clear();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiWindowChrome.ResetForTests();
        _ui = UiEngine.DrawContext;
        _ui.Frame = new UiNative.Frame { DpiScale = 2, Number = 51 };  // Scale is 2 without the chrome
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiWindowChrome.ResetForTests();
        UiNative.ResetForTests();
        FakeUiTable.Free();  // frees the table and forgets it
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
    private static byte SortSpecs(UiNative.TableSortInfo* s)
    {
        if (s->Size < (uint)sizeof(UiNative.TableSortInfo) || !_sortAnswered) return 0;
        *s = _sortAnswer;
        s->Size = (uint)sizeof(UiNative.TableSortInfo);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Zero() => 0;

    private const uint TableFlags = (1u << 0) | (1u << 6) | (1u << 7);  // Resizable | RowBg | BordersInnerH
    private const uint Sortable = 1u << 3;                              // ImGuiTableFlags_Sortable
    private const uint Stretch = 1u << 3, Fixed = 1u << 4, NoResize = 1u << 5, NoSort = 1u << 9;

    [Fact]
    public void A_sortable_table_gets_imguis_sortable_bit_when_kiln_ui_can_read_the_sort()
    {
        Assert.True(_ui.BeginTableWith("cats", new UiTableOptions { Sortable = true },
            new UiTableColumn("Name"), new UiTableColumn("Cost")));
        Assert.Equal($"table cats 2 {TableFlags | Sortable}", Calls[0]);
        Assert.Equal("headers", Calls[3]);  // every header left: ImGui's header row, the one that sorts
    }

    [Fact]
    public void Without_the_option_the_table_is_as_before_and_the_defaults_hold()
    {
        Assert.True(new UiTableOptions().HeaderRow);
        Assert.False(new UiTableOptions().Sortable);
        Assert.True(new UiTableColumn("Name").Sortable);
        Assert.True(_ui.BeginTableWith("cats", new UiTableColumn("Name")));
        Assert.Equal($"table cats 1 {TableFlags}", Calls[0]);
    }

    [Fact]
    public void A_column_that_is_not_sortable_gets_no_sort()
    {
        Assert.True(_ui.BeginTableWith("cats", new UiTableOptions { Sortable = true },
            new UiTableColumn("Name"),
            new UiTableColumn("Actions", 60, UiColumnSizing.Fixed, NoResize: true) { Sortable = false }));
        Assert.Equal($"column Name {Stretch} 0", Calls[1]);
        Assert.Equal($"column Actions {Fixed | NoResize | NoSort} 120", Calls[2]);  // 60 UI units at scale 2
    }

    [Fact]
    public void TableSort_answers_the_slots_sort()
    {
        _sortAnswer = new UiNative.TableSortInfo
        {
            Size = (uint)sizeof(UiNative.TableSortInfo), Column = 2, Direction = UiNative.SortDescending, Changed = 1,
        };
        Assert.Equal(new UiTableSort(2, UiSortDirection.Descending, true), _ui.TableSort());
        _sortAnswer.Direction = UiNative.SortAscending;
        _sortAnswer.Changed = 0;
        Assert.Equal(new UiTableSort(2, UiSortDirection.Ascending, false), _ui.TableSort());
    }

    [Fact]
    public void The_sort_tail_sits_after_mod_keys_blocked()
    {
        // kiln_ui.h: mod_keys_blocked at 1136, table_sort_specs at 1144, sizeof(KilnUiApi) 1152; KilnUiTableSort 16 bytes
        Assert.Equal(1136, (int)Marshal.OffsetOf<UiNative.TableSort>(nameof(UiNative.TableSort.ModKeysBlocked)));
        Assert.Equal(1144, (int)Marshal.OffsetOf<UiNative.TableSort>(nameof(UiNative.TableSort.SortSpecsFn)));
        Assert.Equal(1152, sizeof(UiNative.TableSort));
        Assert.Equal(16, sizeof(UiNative.TableSortInfo));
        Assert.Equal(4, (int)Marshal.OffsetOf<UiNative.TableSortInfo>(nameof(UiNative.TableSortInfo.Column)));
        Assert.Equal(8, (int)Marshal.OffsetOf<UiNative.TableSortInfo>(nameof(UiNative.TableSortInfo.Direction)));
        Assert.Equal(12, (int)Marshal.OffsetOf<UiNative.TableSortInfo>(nameof(UiNative.TableSortInfo.Changed)));
    }

    [Fact]
    public void A_kiln_ui_that_ends_at_mod_keys_blocked_draws_no_sort_headers_and_reads_no_sort()
    {
        // the kiln.ui just before the slot: its table ends after mod_keys_blocked (1144 bytes). The slot's bytes are there in
        // this fake, so reaching them would answer a sort: the size guard alone keeps the table unsortable
        FakeUiTable.Table->Base.Base.Base.Header.Size = 1144;
        _sortAnswer = new UiNative.TableSortInfo { Column = 1, Direction = UiNative.SortAscending, Changed = 1 };
        Assert.True(_ui.BeginTableWith("cats", new UiTableOptions { Sortable = true }, new UiTableColumn("Name")));
        Assert.Equal($"table cats 1 {TableFlags}", Calls[0]);
        Assert.Null(_ui.TableSort());
    }

    [Fact]
    public void A_kiln_ui_with_the_slot_empty_draws_no_sort_headers_and_reads_no_sort()
    {
        ((UiNative.TableSort*)FakeUiTable.Table)->SortSpecsFn = null;
        Assert.True(_ui.BeginTableWith("cats", new UiTableOptions { Sortable = true }, new UiTableColumn("Name")));
        Assert.Equal($"table cats 1 {TableFlags}", Calls[0]);
        Assert.Null(_ui.TableSort());
    }

    [Fact]
    public void TableSort_is_null_when_the_table_has_no_sort_now()
    {
        _sortAnswered = false;  // kiln.ui answers no sort: a table that is not sortable, or whose every column has NoSort
        Assert.Null(_ui.TableSort());
    }
}

/// <summary>The same calls on a fake kiln.ui table without the sort tail (an older kiln-ui.dll): a table asked to sort is
/// drawn without the sortable bit, and TableSort answers null.</summary>
[Collection(UiSerial.Name)]
public sealed unsafe class UiTableSortingOldKilnTests : IDisposable
{
    private static readonly List<string> Calls = [];

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly UiDraw _ui;

    public UiTableSortingOldKilnTests()
    {
        FakeUiTable.Install();  // a v4 table: Header.Size ends before the sort tail
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.BeginTable = &BeginTable;
        Calls.Clear();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiWindowChrome.ResetForTests();
        _ui = UiEngine.DrawContext;
        _ui.Frame = new UiNative.Frame { DpiScale = 2, Number = 51 };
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
        return 1;
    }

    private const uint TableFlags = (1u << 0) | (1u << 6) | (1u << 7);

    [Fact]
    public void An_old_kiln_ui_draws_a_sortable_table_without_sort_headers()
    {
        Assert.True(_ui.BeginTableWith("cats", new UiTableOptions { Sortable = true }, new UiTableColumn("Name")));
        Assert.Equal($"table cats 1 {TableFlags}", Calls[0]);  // no sortable bit: the headers would sort nothing
        Assert.Null(_ui.TableSort());
    }
}