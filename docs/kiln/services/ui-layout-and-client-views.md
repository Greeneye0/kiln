# Window placement, titles, table columns and client views (33.x)

Contract of the 33.x interface building blocks in Kiln.Ui (client only): remembered window corners and a pre-show read of
the saved placement (H), stable retitling and a title note (M), table columns with sizing and aligned header labels (O).
Reading the joined client's own players, knowledge and journal (Q3) and marks on a crafting screen's recipe list (Q5) are
**not part of this version**: see [Not in this version](#not-in-this-version). How-to with examples:
[modding/ui-layout-and-client-views.md](../modding/ui-layout-and-client-views.md).

| Layer | File |
|---|---|
| Managed | `managed/services/Kiln.Ui` (`Ui.cs`: `UiWindowOptions.FirstUsePivot` / `RememberPivot`, `UiWindow.RememberedPlacement` / `Retitle` / `TitleNote`; `UiPlacement.cs`: `SavedWindowPlacement`, the placement file; `UiTable.cs`: `UiTableColumn`, `UiColumnSizing`, `UiDraw.BeginTable(id, showHeaders, columns)`) |
| C table | `native/core/abi/services/kiln_ui_blocks.h` (`kiln.ui.blocks` v1, `table_header_label` appended at byte 48, header.size 56) |
| Native | `native/services/ui/draw_slots_blocks.inl` (`t_table_header_label`), `native/services/ui/ui.cpp` (`kBlocksTable`) |
| Tests | `managed/tests/Kiln.Ui.Tests` (`UiPlacementPivotTests`, `WindowRetitleTests`, `UiTableColumnsTests`), `managed/tests/Kiln.TestKit.Tests` (`UiPlacementPivotKitTests`), `native/services/ui/tests/window_table_test.cpp` (in `run-window-state.sh`: real Dear ImGui 1.93.0, headless, ASan/UBSan) |

Side: client. A dedicated server has no windows; on a hosted world the host's game client draws them like any client.
Nothing here crosses the network or touches a save.

## Window placement (H)

| Member | Thread | What |
|---|---|---|
| `UiWindowOptions.RememberPivot` `(float X, float Y)?` | any (init) | with `RememberPlacement`: the point of the window Kiln remembers and puts back, as fractions of the window (0, 0 top left; 1, 1 bottom right). Null (default): the centre, as before. Each value 0..1, else `ArgumentOutOfRangeException` when the window is made |
| `UiWindowOptions.FirstUsePivot` `(float X, float Y)?` | any (init) | the point of the window that `Position` places. Null (default): the centre, as before. Same range check |
| `UiWindow.RememberedPlacement` `SavedWindowPlacement?` | any | what Kiln has saved for this window, read under the placement store's lock; valid before the window is first shown (`StartOpen = false`) and without a viewport. Null: the window does not remember (`RememberPlacement` false), nothing saved yet, or the window was disposed |
| `SavedWindowPlacement(X, Y, PivotX, PivotY, Width, Height)` | - | the remembered point (`X`, `Y`: fractions of the screen) and which point of the window it is (`PivotX`, `PivotY`), and the size it was last drawn at, in pixels at UI scale 1 (for an auto-sized window only an estimate Kiln uses to
place it, never applied as its size). `DisplayName` is never empty ("Saved placement: top left corner at 10%, 20%, 300 x 200") |

**Precedence**, highest first: `UiWindow.MoveTo` / `Resize`; the remembered placement; `Position` with `FirstUsePivot`;
ImGui's default. Docking (`DockTo`) keeps its own placement as before.

**First use.** For a window that remembers (`RememberPlacement`) and has nothing saved yet, `Position` (with
`FirstUsePivot`) applies when the window appears; Kiln saves where it was drawn, and from then on the saved placement
wins. First use is scoped by mod and placement id, not by ImGui's settings slot (which follows the order windows were
made in). For other windows `Position` applies on ImGui's first use, as before.

**Keeping a corner.** With `RememberPivot = (0, 0)` the top left corner stays where the player left it, so a window that
grows and shrinks with its contents (`AutoResize`) grows down and right from there instead of drifting around its centre
on the next start. Kiln saves the remembered point with its pivot. When the saved entry has another pivot (an older
file, or a window whose pivot option changed), Kiln converts it through the saved size at the current UI scale on the
first frame with a valid viewport. An auto-sized window's saved size is only that estimate: Kiln never applies it as the
window's size. When the estimate was wrong, Kiln clamps the window into the screen once, on the first frame after it
appears with its actual size; it never moves the window while the player drags it.

**The placement file** (`ui-placement.json` in the active profile's config folder, beside `keybinds.json`; format 1):
an entry keeps `x`, `y` (the centre, fractions of the screen), `width` and `height` (pixels at UI scale 1) as before, and
gains an optional `"anchor": {"x", "y", "pivotX", "pivotY"}`. The centre is always written, so an older Kiln reads
the same place (it ignores `anchor`). Entries with a non-finite value or a pivot outside 0..1 in `anchor` keep their
centre and drop the anchor.

**Measuring.** `UiDraw.WindowRect` measures the window being drawn. Inside `UiKit.BeginBody` (a scrolling child) it
measures that child, not the window: read it before `BeginBody` when you need the window's own rectangle.

Not built: per-mod placement rules (a mod's own policy is its own), moving every window's saved id at once, a top-left
default for windows that do not ask for it.

## Titles (M)

| Member | Thread | What |
|---|---|---|
| `UiWindow.Retitle(string title)` | any | changes the visible title. Null, empty or whitespace: `ArgumentNullException` / `ArgumentException`, as when the window is made. Same title: no change. A disposed window: ignored |
| `UiWindow.TitleNote` `string?` | any | a note shown after the title (`"Chest · 12 / 40"`). Null or whitespace: no note |

The window's ImGui ID is `###kiln.wN`, made once when the window is made: a new title or note never changes it, so the
window keeps its position, size, focus, dock, remembered placement (`PlacementId`, else the first title) and docking key.
A `##` or `###` inside a new title is shown up to its first `##` as at creation and never becomes the ID; a `##` in the
note is shown as `# #`. Title and note are published together as one value: the frame being drawn shows either the old
pair or the new one, never half of each. Neither is a format string. The caption is clipped before the window's own
buttons as before.

The game look clips a changed caption to the available width and draws the note in the theme’s muted colour.
The `kiln.ui.chrome` flag `KILN_UI_CHROME_CLIP_CAPTION` tells the frame to use the last `reserved[0]` UTF-8 bytes of
the caption for the note. Classic titles use one colour. Older native frames still receive the full caption in one colour
and may widen a window to fit it.

## Table columns (O)

```text
enum UiColumnSizing { Stretch, Fixed }                                   (UiColumnSizings.DisplayName(this UiColumnSizing))
record UiTableColumn(string Name, float Width = 0, UiColumnSizing Sizing = Stretch, bool NoResize = false,
                     TextAlign HeaderAlign = TextAlign.Left)             (DisplayName: the name as shown, else "Column")
bool UiDraw.BeginTable(string id, bool showHeaders, params UiTableColumn[] columns)    render thread
```

- **Fixed:** `Width` is pixels at UI scale 1; Kiln multiplies it by `UiDraw.Scale` once. 0 = as wide as the contents.
- **Stretch:** `Width` is the column's weight among the stretched columns, never scaled. 0 = the same weight as the
  others.
- **NoResize:** the player cannot drag the column's edge.
- **Names** are always registered (ImGui's header context menu and its settings use them), with or without the header
  row. `showHeaders = false` leaves the header row out; draw your own first row if you want one.
- **HeaderAlign** `Left` (default) is ImGui's own header label. `Center` and `Right` turn ImGui's label off for that
  column (`NoHeaderLabel`) and draw it through `kiln.ui.blocks`' `table_header_label`: placed in the cell, cut with an
  ellipsis at the cell's edge, shown in full under the pointer when cut, and counted in the column's fit-to-contents width
  (the player's double click on the column's edge) as ImGui's own label is (native fixture: the same width to the pixel).
  The header cell stays ImGui's: clicking, the context menu and sorting state are unchanged.
- **Validation before the table begins:** a null array or element, a `Width` that is negative or not finite, or a
  `Sizing` / `HeaderAlign` that is no such value throws, and nothing is drawn or left open. No columns: false. If a
  column's setup throws after the table began, Kiln ends the table before rethrowing.
- **Returns** false when the table is hidden; pair a true return with `EndTable` as before.
- The old `BeginTable(string id, params string[] columns)` keeps its flags (resizable, row backgrounds, lines between
  rows), equal stretch weights and its header row; a null column array now returns false instead of throwing.

**Older native UI.** Kiln.Ui checks `kiln.ui.blocks`' header size before using `table_header_label`. A `kiln-ui.dll`
without it (header.size 48) draws every header label at the left, as before; nothing else changes. To align on such a
build, use `showHeaders = false` and draw the first row yourself (`ui.MeasureText` for the label's width, `ui.SetCursor` to place
it in the cell).

### Capability rows

| Row | Availability |
|---|---|
| `kiln.ui` | the window and table calls, as before (client only) |
| `kiln.ui.blocks` | `table_header_label` when header.size >= 56 (since 0.2.0-dev.33); without it, the left-aligned fallback |

No new capability row: H and M are managed; O's slot is a size-guarded tail of an existing table.

## Not in this version

**Q3: the joined client's players, knowledge and journal.** `Client.OtherPlayers`, `Client.LocalKnowledge` and
`Client.LocalQuests` are not built. A joined client's character list needs the client's `BasicPlayerInfos` tied to the
streamed `CharacterSetup` entities with the local player and NPC lookalikes excluded; its knowledge needs the local
player's slice of the client's `G38Knowledge`; its journal is a view the game computes, not a registry
([players.md](players.md#on-a-joined-client-what-else-is-there-020-dev3212)). None of these is proven for the client
profiles, so Kiln does not offer them. Platform identifiers are left out by owner decision. What a joined client can read
today: `ClientTime`, and streamed characters through
`WorldConcurrent.Query(new EntityQuery(WorldKind.Client, "CharacterSetup", "RenderTransform"))` (no identity, no names).

**Q5: marks on a crafting screen's recipe list.** `Ui.Crafting.MarkWhen` is not built. The recipe list draws its entries
as item icons, not item slots, so `Ui.Inventory.MarkWhen` does not reach them
([ui.md](../ui.md#not-on-the-recipe-list-checked-in-020-dev3212)); a mark on a row needs the row's recipe, output and
clipped rectangle from the game's recipe list drawing, proven per client build. Today: `Ui.Crafting.Current.Recipe` (the
selected recipe) with `Ui.Crafting.AddPanel` beside the screen.
