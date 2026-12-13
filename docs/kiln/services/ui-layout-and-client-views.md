# Window placement, titles, table columns and client views (33.x)

Kiln.Ui lets a mod remember a window’s corner, read its placement before opening it, change its title
and choose widths and header alignment for table columns. See the [modding examples](../modding/ui-layout-and-client-views.md)
and [limits on joined-client data and recipe marks](#not-in-this-version).

| Layer | File |
|---|---|
| Managed | `managed/services/Kiln.Ui` (`Ui.cs`: `UiWindowOptions.FirstUsePivot` / `RememberPivot`, `UiWindow.RememberedPlacement` / `Retitle` / `TitleNote`; `UiPlacement.cs`: `SavedWindowPlacement`, the placement file; `UiTable.cs`: `UiTableColumn`, `UiColumnSizing`, `UiDraw.BeginTable(id, showHeaders, columns)`) |
| C table | `native/core/abi/services/kiln_ui_blocks.h` (`kiln.ui.blocks` v1, `table_header_label` appended at byte 48, header.size 56) |
| Native | `native/services/ui/draw_slots_blocks.inl` (`t_table_header_label`), `native/services/ui/ui.cpp` (`kBlocksTable`) |
| Tests | `managed/tests/Kiln.Ui.Tests` (`UiPlacementPivotTests`, `WindowRetitleTests`, `UiTableColumnsTests`), `managed/tests/Kiln.TestKit.Tests` (`UiPlacementPivotKitTests`), `native/services/ui/tests/window_table_test.cpp` (in `run-window-state.sh`: real Dear ImGui 1.93.0, headless, ASan/UBSan) |

The client draws the windows, including on a hosted world. The placement belongs to the player's profile and
survives world changes. A dedicated server has no window renderer. This API sends no network data and leaves world saves alone.

## Window placement (H)

| Member | Thread | What |
|---|---|---|
| `UiWindowOptions.RememberPivot` `(float X, float Y)?` | any (init) | with `RememberPlacement`: the point of the window Kiln remembers and puts back, as fractions of the window (0, 0 top left; 1, 1 bottom right). Null (default): the centre, as before. Each value 0..1, else `ArgumentOutOfRangeException` when the window is made |
| `UiWindowOptions.FirstUsePivot` `(float X, float Y)?` | any (init) | the point of the window that `Position` places. Null (default): the centre, as before. Same range check |
| `UiWindow.RememberedPlacement` `SavedWindowPlacement?` | any | what Kiln has saved for this window, read under the placement store's lock; valid before the window is first shown (`StartOpen = false`) and without a viewport. Null: the window does not remember (`RememberPlacement` false), nothing saved yet, or the window was disposed |
| `SavedWindowPlacement(X, Y, PivotX, PivotY, Width, Height)` | any | `X` and `Y` are fractions of the viewport. `PivotX` and `PivotY` are fractions of the window. Width and height are pixels at UI scale 1. `DisplayName` always describes the placement. |

**Precedence.** Explicit `UiWindow.MoveTo` and `Resize` take priority over saved placement, followed by
`Position` with `FirstUsePivot`, then ImGui's default. Docking keeps its existing placement rules.

**First use.** Set both `Position` and `FirstUsePivot` on a remembering window to scope initial placement to
the mod and placement ID. Kiln applies them on appearance until it saves the window’s placement. Leaving
`FirstUsePivot` null preserves ImGui’s original first-use rule and centres the window on `Position`.

**Keeping a corner.** With `RememberPivot = (0, 0)`, a window that follows its contents grows down and right
from the saved top left corner on the next start. Kiln converts a different pivot, including a legacy centre,
using the saved dimensions and current UI scale on the first valid viewport. An auto-sized window takes its
size from its contents. Kiln checks the bounds once after seeing the visible outer rectangle, yielding to a drag,
resize or explicit move. Older native versions lack the hidden measurement flag and may use a provisional rectangle.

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
- **Stretch.** Kiln uses `Width` as an unscaled weight. Zero selects the default weight of 1.
- **NoResize:** the player cannot drag the column's edge.
- **Names** are always registered (ImGui's header context menu and its settings use them), with or without the header
  row. `showHeaders = false` leaves the header row out; draw your own first row if you want one.
- **HeaderAlign** `Left` (default) is ImGui's own header label. `Center` and `Right` turn ImGui's label off for that
  column (`NoHeaderLabel`) and draw it through `kiln.ui.blocks`' `table_header_label`: placed in the cell, cut with an
  ellipsis at the cell's edge, shown in full under the pointer when cut, and counted in the column's fit-to-contents width
  (the player's double click on the column's edge) as ImGui's own label is (native fixture: the same width to the pixel).
  The header cell stays ImGui's: clicking, the context menu and sorting state are unchanged.
- **Validation.** Kiln rejects null arrays, elements or names, invalid sizing or alignment, negative or non-finite
  widths, and non-finite totals for scaled fixed widths or stretch weights. Each nonempty name has to start at byte
  32767 or earlier in ImGui's UTF-8 buffer, counting a terminator for each nonempty name. These checks run before
  opening the table. An empty array returns false. If setup throws after opening the table, Kiln ends it before rethrowing.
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
| `kiln.ui` | Existing client window and table calls. The optional `window_state` reports hidden measurement frames with `KILN_UI_WINDOW_STATE_HIDDEN` |
| `kiln.ui.chrome` | The game look uses `KILN_UI_CHROME_CLIP_CAPTION` for dynamic captions and muted notes |
| `kiln.ui.blocks` | A non-null `table_header_label` at header size 56 or greater enables alignment. Earlier versions draw left-aligned headers |

These additions reuse existing services and need no new capability row.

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
