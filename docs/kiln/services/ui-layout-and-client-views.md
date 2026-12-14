# Window placement, titles and client views (0.2.0-dev.33.3)

Kiln.Ui lets a mod remember a window’s corner and read its placement before opening it. A window's title and note
(`UiWindow.Title`, `UiWindow.TitleNote`) and table columns (`UiTableColumn`, `ui.BeginTableWith`) came in 0.2.0-dev.33.2:
[ui.md](../ui.md#changing-a-windows-title-since-020-dev332) and [ui.md](../ui.md#table-columns-since-020-dev332). See the
[modding examples](../modding/ui-layout-and-client-views.md) and
[limits on joined-client data and recipe marks](#not-in-this-version).

| Layer | File |
|---|---|
| Managed | `managed/services/Kiln.Ui` (`Ui.cs`: `UiWindowOptions.FirstUsePivot` / `RememberPivot`, `UiWindow.RememberedPlacement`, the title state behind `UiWindow.Title` / `TitleNote`; `UiPlacement.cs`: `SavedWindowPlacement`, the placement file) |
| C table | `native/core/abi/services/kiln_ui.h` (`window_state`: `KILN_UI_WINDOW_STATE_HIDDEN`) |
| Native | `native/services/ui/draw_slots_window.inl` (`t_window_state`) |
| Tests | `managed/tests/Kiln.Ui.Tests` (`UiPlacementPivotTests`, `WindowRetitleTests`), `managed/tests/Kiln.TestKit.Tests` (`UiPlacementPivotKitTests`), `native/services/ui/tests/window_placement_test.cpp` (in `run-window-state.sh`: real Dear ImGui 1.93.0, headless, ASan/UBSan) |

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

## Titles

`UiWindow.Title` (settable) and `UiWindow.TitleNote` are the 0.2.0-dev.33.2 members ([ui.md](../ui.md#changing-a-windows-title-since-020-dev332)).
Since 0.2.0-dev.33.3 they behave as follows as well:

- Title and note are published together as one value with a compare-and-swap: the frame being drawn shows either the old
  pair or the new one, never half of each, and a title and a note set at the same time from two threads both stay.
- The window's ImGui ID is `###kiln.wN`, made once when the window is made: a new title or note never changes it. An
  embedded NUL in either is drawn as U+FFFD (it would cut the ID off the C string), a trailing `#` gets a space before
  the ID (ImGui's hash reads `###` triples), and a `##` in the note is shown as `# #` (never hidden, never an ID).
- With a note, the classic title bar reads the visible title (without its `##` part), ` · ` and the note.
- A disposed window keeps what is set, as in 0.2.0-dev.33.2; nothing is drawn for it.

## Table columns

Table columns (fixed or stretched widths, no-resize, header alignment, no header row) are the 0.2.0-dev.33.2 API:
`UiTableColumn`, `UiTableOptions`, `ui.BeginTableWith` and `ui.CellAlign` ([ui.md](../ui.md#table-columns-since-020-dev332)).

### Capability rows

| Row | Availability |
|---|---|
| `kiln.ui` | Existing client window and table calls. The optional `window_state` reports hidden measurement frames with `KILN_UI_WINDOW_STATE_HIDDEN` |

These additions reuse existing services and need no new capability row.

## Not in this version

**Q3: the joined client's players, knowledge and journal.** The planned `OtherPlayers`, `LocalKnowledge` and
`LocalQuests` members of `Client` are not built. A joined client's character list needs the client's `BasicPlayerInfos` tied to the
streamed `CharacterSetup` entities with the local player and NPC lookalikes excluded; its knowledge needs the local
player's slice of the client's `G38Knowledge`; its journal is a view the game computes, not a registry
([players.md](players.md#on-a-joined-client-what-else-is-there-020-dev3212)). None of these is proven for the client
profiles, so Kiln does not offer them. Platform identifiers are left out by owner decision. What a joined client can read
today: `ClientTime`, and streamed characters through
`WorldConcurrent.Query(new EntityQuery(WorldKind.Client, "CharacterSetup", "RenderTransform"))` (no identity, no names).

**Q5: marks on a crafting screen's recipe list.** The planned `MarkWhen` of `Ui.Crafting` is not built. The recipe list draws its entries
as item icons, not item slots, so `Ui.Inventory.MarkWhen` does not reach them
([ui.md](../ui.md#not-on-the-recipe-list-checked-in-020-dev3212)); a mark on a row needs the row's recipe, output and
clipped rectangle from the game's recipe list drawing, proven per client build. Today: `Ui.Crafting.Current.Recipe` (the
selected recipe) with `Ui.Crafting.AddPanel` beside the screen.
