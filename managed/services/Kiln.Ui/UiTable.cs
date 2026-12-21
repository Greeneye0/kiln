// SPDX-License-Identifier: MIT
// UiDraw's tables with column descriptions (GitHub issue 276, since 0.2.0-dev.33.2): per-column width and sizing, no resize,
// header alignment, a table without Kiln's header row, and a helper that puts a widget at the left, centre or right of its
// cell. All over the table calls kiln.ui always had (begin_table, table_setup_column with its flags and width, table_headers_row).
// The entry is UiDraw.BeginTableWith, a name of its own: a new BeginTable overload would break dev.26 code that takes
// ui.BeginTable as a method group. UiDraw.BeginTable(id, params string[]) is unchanged. Usage: docs/kiln/ui.md "Table columns".
namespace Kiln;

/// <summary>How a <see cref="UiTableColumn"/> takes its width.</summary>
public enum UiColumnSizing
{
    /// <summary>The column shares the width the fixed columns leave, by its <see cref="UiTableColumn.Width"/> as a weight (0 = 1):
    /// a column of weight 3 is three times as wide as one of weight 1. The default.</summary>
    Stretch = 0,
    /// <summary>The column is <see cref="UiTableColumn.Width"/> UI units wide, times <see cref="UiDraw.Scale"/> (0 = as wide as
    /// its header and cells ask). The player can drag it wider or narrower unless <see cref="UiTableColumn.NoResize"/>.</summary>
    Fixed = 1,
}

/// <summary>A column of a table (<see cref="UiDraw.BeginTableWith(string, UiTableColumn[])"/>). Since 0.2.0-dev.33.2 (GitHub issue 276).</summary>
/// <param name="Name">The header text; ImGui's "##" id rule applies (the text after "##" is not shown).</param>
/// <param name="Width">Fixed: the width in UI units (pixels at UI scale 1, times <see cref="UiDraw.Scale"/>), 0 = fits its header and
/// cells. Stretch: the weight against the other stretching columns, 0 = 1. Not finite or negative: 0.</param>
/// <param name="Sizing">How the column takes its width: <see cref="UiColumnSizing.Stretch"/> (the default) or
/// <see cref="UiColumnSizing.Fixed"/>.</param>
/// <param name="HeaderAlign">Where the header sits in its column: left (the default), centre or right. A table with any header
/// that is not left has its header row drawn by Kiln as plain cells (no header background); all left is ImGui's own header
/// row, as <see cref="UiDraw.BeginTable(string, string[])"/> draws it.</param>
/// <param name="NoResize">The player cannot drag this column's edge.</param>
public sealed record UiTableColumn(string Name, float Width = 0, UiColumnSizing Sizing = UiColumnSizing.Stretch,
    TextAlign HeaderAlign = TextAlign.Left, bool NoResize = false)
{
    /// <summary>False: the player cannot sort by this column (an actions column, say) — its header carries no sort arrow and
    /// clicking it does nothing. True (the default): the column sorts when its table is sortable
    /// (<see cref="UiTableOptions.Sortable"/>). Since 1.0.</summary>
    public bool Sortable { get; init; } = true;
}

/// <summary>How <see cref="UiDraw.BeginTableWith(string, UiTableOptions, UiTableColumn[])"/> draws a table. Since 0.2.0-dev.33.2.</summary>
public sealed record UiTableOptions
{
    /// <summary>Kiln draws the header row from the columns' names (the default). False: no header row, for a table whose first
    /// row you draw yourself (<see cref="UiDraw.NextRow"/>, <see cref="UiDraw.NextColumn"/>); the columns keep their names, which
    /// the player sees nowhere but the column setup uses (resizing, ids).</summary>
    public bool HeaderRow { get; init; } = true;

    /// <summary>Sortable headers: the player clicks one to sort the table by it and clicks it again to reverse the direction
    /// (Dear ImGui's own sortable table). Read the sort with <see cref="UiDraw.TableSort"/> between the table's begin and
    /// end and order your rows by it — the rows are yours to sort, Kiln only draws the headers. False (the default): the headers
    /// do not sort. Sorting uses Dear ImGui's header row, so every header must be left (<see cref="UiTableColumn.HeaderAlign"/>):
    /// a table whose header is not left has Kiln's own plain-cell row, which carries no sort. The table has a sort from its first
    /// frame: the one the player left it with (kept across game starts with its column widths, but not in a
    /// <see cref="UiScreenOptions.FullScreen"/> screen or on a page of the Kiln menu), else its first column whose
    /// <see cref="UiTableColumn.Sortable"/> is not false, ascending. A kiln.ui without the sort slot answers no sort at all: such
    /// a table is drawn without sort headers, and <see cref="UiDraw.TableSort"/> answers null (read it back that way).
    /// Since 1.0.</summary>
    public bool Sortable { get; init; }
}

/// <summary>Which way a sortable table's column sorts (<see cref="UiDraw.TableSort"/>). Since 1.0.</summary>
public enum UiSortDirection
{
    /// <summary>0 to 9, A to Z.</summary>
    Ascending = 1,
    /// <summary>9 to 0, Z to A.</summary>
    Descending = 2,
}

/// <summary>A sortable table's current sort (<see cref="UiDraw.TableSort"/>). Since 1.0.</summary>
/// <param name="Column">The sorted column's index, in the <see cref="UiTableColumn"/> order the table was begun with.</param>
/// <param name="Direction">Which way the column sorts.</param>
/// <param name="Changed">True on every read in the frame the table first answers this sort — the player clicked a header, or
/// this is the table's first sort: sort your rows then, and keep the sorted order. False in the next frames until the sort is
/// another one. A read has no side effect: two places reading the same table in a frame agree, and a frame you don't read
/// loses nothing (the next read says true). It is about the sort, not your rows: also sort when your rows are new. The table
/// keeps its sort when your mod is reloaded or fills its rows again, and says false then.</param>
public readonly record struct UiTableSort(int Column, UiSortDirection Direction, bool Changed);

public sealed unsafe partial class UiDraw
{
    private const uint TableFlags = ImGuiFlags.TableResizable | ImGuiFlags.TableRowBg | ImGuiFlags.TableBordersInnerH;

    /// <summary>A table with described columns; returns false when hidden (then skip the rows). Pair with <see cref="EndTable"/>
    /// only when true. Each <see cref="UiTableColumn"/> sets its sizing, width, resizing and header alignment; Kiln draws the
    /// header row. The columns' widths are in UI units, times <see cref="Scale"/>.</summary>
    /// <remarks>Since 0.2.0-dev.33.2 (GitHub issue 276); <see cref="BeginTable(string, string[])"/> is unchanged.</remarks>
    /// <exception cref="ArgumentNullException">The columns, or one of them, are null.</exception>
    public bool BeginTableWith(string id, params UiTableColumn[] columns) => BeginTableWith(id, null, columns);

    /// <summary><see cref="BeginTableWith(string, UiTableColumn[])"/> with <paramref name="options"/> (null: the defaults), for a table
    /// without Kiln's header row (<see cref="UiTableOptions.HeaderRow"/> false) or with sortable headers
    /// (<see cref="UiTableOptions.Sortable"/>, the sort read with <see cref="TableSort"/>).</summary>
    /// <remarks>Since 0.2.0-dev.33.2 (GitHub issue 276).</remarks>
    /// <exception cref="ArgumentNullException">The columns, or one of them, are null.</exception>
    public bool BeginTableWith(string id, UiTableOptions? options, params UiTableColumn[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        foreach (var c in columns) ArgumentNullException.ThrowIfNull(c);
        if (columns.Length == 0) return false;
        // Sortable headers need kiln.ui's table_sort_specs slot, through which the sort is read; on a kiln.ui without it the
        // table is drawn without sort headers rather than with headers that sort nothing.
        var tableFlags = TableFlags |
                         ((options?.Sortable ?? false) && UiNative.TableSortSpecsSlot != null ? ImGuiFlags.TableSortable : 0);
        if (T->BeginTable(Utf8.Of(id), columns.Length, tableFlags) == 0) return false;
        var scale = Scale;
        var allLeft = true;
        foreach (var c in columns)
        {
            var width = float.IsFinite(c.Width) && c.Width > 0 ? c.Width : 0;
            var fixedWidth = c.Sizing == UiColumnSizing.Fixed;
            var flags = (fixedWidth ? ImGuiFlags.TableColumnWidthFixed : ImGuiFlags.TableColumnWidthStretch) |
                        (c.NoResize ? ImGuiFlags.TableColumnNoResize : 0) |
                        (c.Sortable ? 0u : ImGuiFlags.TableColumnNoSort);
            T->TableSetupColumn(Utf8.Of(c.Name), flags, fixedWidth ? width * scale : width);
            allLeft &= c.HeaderAlign == TextAlign.Left;
        }
        if (options?.HeaderRow ?? true) HeaderRowOf(columns, allLeft);
        return true;
    }

    // ImGui's header row when every header is left, else Kiln's own cells (ImGui has no header alignment).
    private void HeaderRowOf(UiTableColumn[] columns, bool allLeft)
    {
        if (allLeft)
        {
            T->TableHeadersRow();
            return;
        }
        T->TableNextRow();
        foreach (var c in columns)
        {
            if (T->TableNextColumn() == 0) continue;  // a column the player hid
            var name = c.Name ?? "";
            var id = name.IndexOf("##", StringComparison.Ordinal);
            if (id >= 0) name = name[..id];
            CellAlign(c.HeaderAlign, MeasureText(name).Width);
            T->Text(Utf8.Of(name));
        }
    }

    /// <summary>Moves the cursor so the next widget, <paramref name="width"/> pixels wide, sits at the left, centre or right of the
    /// space left on the line (in a table: of its cell): a check box or a number centred under its header. Left leaves the
    /// cursor; a widget wider than the space starts at the left. Measure text with <see cref="MeasureText"/>.</summary>
    /// <remarks>Since 0.2.0-dev.33.2 (GitHub issue 276).</remarks>
    public void CellAlign(TextAlign align, float width)
    {
        if (align == TextAlign.Left || !float.IsFinite(width)) return;
        var c = Cursor;
        var room = c.AvailWidth - width;
        if (!(room > 0)) return;
        SetCursor(c.X + (align == TextAlign.Center ? room / 2 : room), c.Y);
    }

    /// <summary>A sortable table's current sort: the sorted column and its direction, and whether it is new this frame
    /// (<see cref="UiTableSort.Changed"/>). Call it between <see cref="BeginTableWith(string, UiTableOptions, UiTableColumn[])"/>
    /// and <see cref="EndTable"/> of a table begun with <see cref="UiTableOptions.Sortable"/>, as often as you like (a read
    /// has no side effect), and order your rows by <see cref="UiTableSort.Column"/> and <see cref="UiTableSort.Direction"/> — the
    /// rows are yours to sort. A sortable table has a sort from its first frame: the one the player left it with, else its first
    /// column whose <see cref="UiTableColumn.Sortable"/> is not false, ascending; never a column whose Sortable is false. Null:
    /// outside a table or a frame callback, a table that is not sortable or whose every column has Sortable false, or a
    /// kiln.ui without the slot (an older kiln-ui.dll: a table asked to sort is then drawn without sort headers at all; draw your
    /// rows in your own order). Since 1.0.</summary>
    public UiTableSort? TableSort()
    {
        var f = UiNative.TableSortSpecsSlot;
        if (f == null) return null;
        UiNative.TableSortInfo s = default;
        s.Size = (uint)sizeof(UiNative.TableSortInfo);
        if (f(&s) == 0) return null;
        return new UiTableSort((int)s.Column,
            s.Direction == UiNative.SortDescending ? UiSortDirection.Descending : UiSortDirection.Ascending,
            s.Changed != 0);
    }
}
