// SPDX-License-Identifier: MIT
// The Dear ImGui flag values Kiln.Ui hands kiln.ui, which passes them unchanged to the ImGui it is built with
// (native/third_party/imgui, 1.93). ImGuiFlagsTests pins every one of them, and the public UiWindowFlags / UiChildFlags /
// UiSelectableFlags, against that imgui.h: the numbering moved between ImGui versions (1.89's NoNavInputs and NoNavFocus,
// bits 18 and 19, are 16 and 17 since 1.90, and 18 became UnsavedDocument), so no call site writes a bit number itself.
namespace Kiln;

internal static class ImGuiFlags
{
    // ImGuiWindowFlags_
    public const uint NoTitleBar = 1u << 0;
    public const uint NoResize = 1u << 1;
    public const uint NoMove = 1u << 2;
    public const uint NoScrollbar = 1u << 3;
    public const uint NoScrollWithMouse = 1u << 4;
    public const uint NoCollapse = 1u << 5;
    public const uint AlwaysAutoResize = 1u << 6;
    public const uint NoBackground = 1u << 7;
    public const uint NoSavedSettings = 1u << 8;
    public const uint NoMouseInputs = 1u << 9;
    public const uint NoFocusOnAppearing = 1u << 12;
    public const uint NoBringToFrontOnFocus = 1u << 13;
    public const uint AlwaysVerticalScrollbar = 1u << 14;
    public const uint NoNavInputs = 1u << 16;
    public const uint NoNavFocus = 1u << 17;
    public const uint UnsavedDocument = 1u << 18;  // never passed: a bullet after the title
    public const uint NoNav = NoNavInputs | NoNavFocus;
    /// <summary>A window the player only looks at: no mouse, no keyboard or gamepad navigation into it or focus on it.</summary>
    public const uint NoInputs = NoMouseInputs | NoNav;

    // ImGuiTableFlags_
    public const uint TableResizable = 1u << 0;
    public const uint TableSortable = 1u << 3;
    public const uint TableRowBg = 1u << 6;
    public const uint TableBordersInnerH = 1u << 7;
    // ImGuiTableColumnFlags_ (UiTableColumn: sizing, resizing and sorting)
    public const uint TableColumnWidthStretch = 1u << 3;
    public const uint TableColumnWidthFixed = 1u << 4;
    public const uint TableColumnNoResize = 1u << 5;
    public const uint TableColumnNoSort = 1u << 9;

    // ImGuiTreeNodeFlags_
    public const uint TreeDefaultOpen = 1u << 5;

    // ImGuiInputTextFlags_
    public const uint InputReadOnly = 1u << 9;
    public const uint InputAutoSelectAll = 1u << 12;
}
