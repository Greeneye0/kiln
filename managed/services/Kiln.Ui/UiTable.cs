// SPDX-License-Identifier: MIT
// Table columns (33.x, GitHub issue 276): UiDraw.BeginTable(id, showHeaders, params UiTableColumn[]) passes each column's
// sizing, width or weight and resize choice to kiln.ui's table_setup_column (ImGui's TableSetupColumn flags, passed through
// by native/services/ui/draw_slots.h), registers every name, and draws the header row ImGui draws (TableHeadersRow), leaves
// it out, or puts a label right or centred in its header cell through kiln.ui.blocks' table_header_label (appended after
// input_flags; a kiln.ui without it draws the header row as before, labels at the left). The old
// BeginTable(id, params string[]) keeps its flags and its columns exactly as before.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>How a table column takes its width (<see cref="UiTableColumn.Sizing"/>). Since 33.x.</summary>
public enum UiColumnSizing
{
    /// <summary>The column shares the table's width with the other stretching columns, in proportion to its weight
    /// (<see cref="UiTableColumn.Width"/>; 0 = the same weight as the others). The default.</summary>
    Stretch,
    /// <summary>The column keeps a width of its own, in pixels at UI scale 1 (<see cref="UiTableColumn.Width"/>; 0 = as wide
    /// as its contents and its header).</summary>
    Fixed,
}

/// <summary>Names of <see cref="UiColumnSizing"/> for players and logs. Since 33.x.</summary>
public static class UiColumnSizings
{
    /// <summary>The sizing's name in English, never null or empty ("Stretch", "Fixed width").</summary>
    public static string DisplayName(this UiColumnSizing sizing) => sizing switch
    {
        UiColumnSizing.Stretch => "Stretch",
        UiColumnSizing.Fixed => "Fixed width",
        _ => "Sizing " + (int)sizing,
    };
}

/// <summary>
/// One column of a table (<see cref="UiDraw.BeginTable(string, bool, UiTableColumn[])"/>). Since 33.x (GitHub issue 276).
/// </summary>
/// <param name="Name">The header's label, also the column's name in the table's right-click menu. As elsewhere in ImGui, a
/// "##" part is not shown; empty is allowed (a column without a label).</param>
/// <param name="Width">For <see cref="UiColumnSizing.Fixed"/>: the width in pixels at UI scale 1 (Kiln multiplies it by
/// <see cref="UiDraw.Scale"/>), 0 = as wide as the contents. For <see cref="UiColumnSizing.Stretch"/>: the column's weight
/// (2 = twice as wide as a column of weight 1; never scaled), 0 = the same weight as the others. A finite number, 0 or more.</param>
/// <param name="Sizing">Whether the column stretches with the table or keeps its own width.</param>
/// <param name="NoResize">The player cannot drag this column's edge (the table's other columns stay resizable).</param>
/// <param name="HeaderAlign">Where the label sits in its header cell. Right and centre need this Kiln's kiln.ui (an older
/// one shows the label at the left); a label wider than its cell starts at the left and is cut with an ellipsis, as ImGui's
/// own headers.</param>
public sealed record UiTableColumn(string Name, float Width = 0, UiColumnSizing Sizing = UiColumnSizing.Stretch,
    bool NoResize = false, TextAlign HeaderAlign = TextAlign.Left)
{
    /// <summary>The column's label as shown (without a "##" part), else "Column": never null or empty.</summary>
    public string DisplayName => UiWindowChrome.Caption(Name ?? "") is { Length: > 0 } shown ? shown : "Column";
}

public sealed unsafe partial class UiDraw
{
    // ImGuiTableColumnFlags_ of the Dear ImGui kiln.ui is built with (1.93.0, imgui.h): kiln.ui passes them straight to
    // TableSetupColumn. Checked against imgui.h by the native table fixture (native/services/ui/tests/window_table_test.cpp).
    internal const uint ColumnWidthStretch = 1u << 3, ColumnWidthFixed = 1u << 4, ColumnNoResize = 1u << 5, ColumnNoHeaderLabel = 1u << 12;

    /// <summary>The table flags of every Kiln.Ui table: resizable columns, row backgrounds, lines between rows (as since the
    /// table came).</summary>
    internal const uint TableFlags = ImGuiFlags.TableResizable | ImGuiFlags.TableRowBg | ImGuiFlags.TableBordersInnerH;

    /// <summary>
    /// A table with a header row or none and columns of their own sizes (since 33.x, GitHub issue 276): fixed or stretching
    /// columns, each with a width or a weight, columns the player cannot resize, and labels left, centred or right in their
    /// header cells. Returns false when the table is hidden (then skip the rows and do not call <see cref="EndTable"/>); call
    /// <see cref="EndTable"/> only when it returns true. Fill it as any table: <see cref="Row"/>, or <see cref="NextRow"/> and
    /// <see cref="NextColumn"/> with your own widgets (place a cell's contents with <see cref="Cursor"/> and
    /// <see cref="SetCursor"/>).
    /// </summary>
    /// <param name="id">The table's id, unique in its window.</param>
    /// <param name="showHeaders">True: the header row ImGui draws (hover, right-click menu, resizing from it), with each
    /// column's <see cref="UiTableColumn.HeaderAlign"/>. False: no header row (draw your own first row if you want one); the
    /// names are still the columns' names in the table's right-click menu.</param>
    /// <param name="columns">The columns, left to right: 1 to 64 (kiln.ui's table; none or more: false).</param>
    /// <exception cref="ArgumentNullException"><paramref name="columns"/> or a column or its name is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A <see cref="UiTableColumn.Width"/> that is negative or not a finite number,
    /// a non-finite total scaled width or stretch weight, a name starting beyond byte 32767 of the table's UTF-8
    /// name buffer (nonempty names include a terminator), or an unknown <see cref="UiTableColumn.Sizing"/> or
    /// <see cref="UiTableColumn.HeaderAlign"/>. Checked before the table begins, so a bad column never leaves a table open.</exception>
    /// <remarks>Render thread, inside a window or frame callback. The required <paramref name="showHeaders"/> keeps
    /// <c>BeginTable(id)</c>, <c>BeginTable(id, null)</c> and <c>BeginTable(id, "A", "B")</c> on the older overload.
    /// Since 33.x. Client only.</remarks>
    public bool BeginTable(string id, bool showHeaders, params UiTableColumn[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var scale = Scale;
        float fixedWidth = 0, stretchWeight = 0;
        long nameOffset = 0;
        foreach (var c in columns)
        {
            ArgumentNullException.ThrowIfNull(c, nameof(columns));
            ArgumentNullException.ThrowIfNull(c.Name, nameof(columns));
            if (c.Name.Length != 0)
            {
                // ImGui 1.93 stores each nonempty label's starting byte offset as ImS16 (TableSetupColumn).
                if (nameOffset > short.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(columns), "Column names exceed the native table's UTF-8 offset range.");
                nameOffset += Encoding.UTF8.GetByteCount(c.Name) + 1L;
            }
            if (!(float.IsFinite(c.Width) && c.Width >= 0))
                throw new ArgumentOutOfRangeException(nameof(columns), c.Width, $"column '{c.DisplayName}': Width is a finite number, 0 or more");
            if (c.Sizing is not (UiColumnSizing.Stretch or UiColumnSizing.Fixed))
                throw new ArgumentOutOfRangeException(nameof(columns), c.Sizing, $"column '{c.DisplayName}': no such sizing");
            if (c.HeaderAlign is not (TextAlign.Left or TextAlign.Center or TextAlign.Right))
                throw new ArgumentOutOfRangeException(nameof(columns), c.HeaderAlign, $"column '{c.DisplayName}': no such alignment");
            // ImGui computes both totals in floats. Even finite inputs can overflow on scaling or addition.
            if (c.Sizing == UiColumnSizing.Fixed) fixedWidth += c.Width * scale;
            else stretchWeight += c.Width == 0 ? 1 : c.Width;
            if (!float.IsFinite(fixedWidth) || !float.IsFinite(stretchWeight))
                throw new ArgumentOutOfRangeException(nameof(columns), "The scaled widths and total stretch weight must be finite.");
        }
        if (columns.Length == 0 || T == null) return false;
        var label = showHeaders ? HeaderLabelSlot() : null;
        if (T->BeginTable(Utf8.Of(id), columns.Length, TableFlags) == 0) return false;
        try
        {
            foreach (var c in columns)
            {
                var flags = c.Sizing == UiColumnSizing.Fixed ? ColumnWidthFixed : ColumnWidthStretch;
                if (c.NoResize) flags |= ColumnNoResize;
                if (label != null && c.HeaderAlign != TextAlign.Left) flags |= ColumnNoHeaderLabel;  // drawn aligned below
                // a fixed width is pixels at UI scale 1 (times the scale once); a weight is a ratio (never scaled); 0: ImGui's default
                var width = c.Sizing == UiColumnSizing.Fixed ? c.Width * scale : c.Width;
                T->TableSetupColumn(Utf8.Of(c.Name), flags, width);
            }
            if (!showHeaders) return true;
            T->TableHeadersRow();
            if (label != null)
                for (var i = 0; i < columns.Length; i++)
                    if (columns[i].HeaderAlign != TextAlign.Left)
                        label(i, Utf8.Of(columns[i].Name), columns[i].HeaderAlign == TextAlign.Right ? 1f : 0.5f);
            return true;
        }
        catch
        {
            T->EndTable();  // the caller never ends a table that did not come back true
            throw;
        }
    }

    // kiln.ui.blocks' table_header_label (appended after input_flags, 33.x): null on a kiln.ui without it
    private static delegate* unmanaged[Cdecl]<int, NativeStr, float, byte> HeaderLabelSlot()
    {
        var b = UiNative.Blocks;
        if (b == null || b->Header.Size < (uint)sizeof(BlocksTableTables)) return null;
        return ((BlocksTableTables*)b)->TableHeaderLabel;
    }

    /// <summary>kiln.ui.blocks with the slot appended after input_flags (kiln_ui_blocks.h, 33.x).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct BlocksTableTables
    {
        public UiNative.BlocksTable Base;
        /// <summary>table_header_label(column, label, align): in the header row just drawn, the label of that column at
        /// align (0 left, 0.5 centred, 1 right) of its cell, cut with an ellipsis at the cell's edge. False outside a table or
        /// for a column it does not have.</summary>
        public delegate* unmanaged[Cdecl]<int, NativeStr, float, byte> TableHeaderLabel;
    }
}
