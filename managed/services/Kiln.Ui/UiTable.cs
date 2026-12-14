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
    TextAlign HeaderAlign = TextAlign.Left, bool NoResize = false);

/// <summary>How <see cref="UiDraw.BeginTableWith(string, UiTableOptions, UiTableColumn[])"/> draws a table. Since 0.2.0-dev.33.2.</summary>
public sealed record UiTableOptions
{
    /// <summary>Kiln draws the header row from the columns' names (the default). False: no header row, for a table whose first
    /// row you draw yourself (<see cref="UiDraw.NextRow"/>, <see cref="UiDraw.NextColumn"/>); the columns keep their names, which
    /// the player sees nowhere but the column setup uses (resizing, ids).</summary>
    public bool HeaderRow { get; init; } = true;
}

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
    /// without Kiln's header row (<see cref="UiTableOptions.HeaderRow"/> false).</summary>
    /// <remarks>Since 0.2.0-dev.33.2 (GitHub issue 276).</remarks>
    /// <exception cref="ArgumentNullException">The columns, or one of them, are null.</exception>
    public bool BeginTableWith(string id, UiTableOptions? options, params UiTableColumn[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        foreach (var c in columns) ArgumentNullException.ThrowIfNull(c);
        if (columns.Length == 0) return false;
        if (T->BeginTable(Utf8.Of(id), columns.Length, TableFlags) == 0) return false;
        var scale = Scale;
        var allLeft = true;
        foreach (var c in columns)
        {
            var width = float.IsFinite(c.Width) && c.Width > 0 ? c.Width : 0;
            var fixedWidth = c.Sizing == UiColumnSizing.Fixed;
            var flags = (fixedWidth ? ImGuiFlags.TableColumnWidthFixed : ImGuiFlags.TableColumnWidthStretch) |
                        (c.NoResize ? ImGuiFlags.TableColumnNoResize : 0);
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
}
