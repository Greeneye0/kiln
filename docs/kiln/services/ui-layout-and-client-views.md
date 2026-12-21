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

Not built: per-mod placement rules (a mod's own policy is its own), a top-left default for windows that do not ask for it.

## Window ids

Since 0.2.0-dev.33.4 (the Busy Hands 0.2.19 lane found it; nobody had seen it in the game).

ImGui keeps a window's place and size in `kiln/data/kiln.ui/imgui.ini` under the id after `###` in the window's name, and
skips a window's first-use `Position`, `Width` and `Height` when that file already holds the id. Kiln made the id
`###kiln.w<N>` from a counter of the windows created in this game start, so `N` meant another window as soon as the
mods loaded in another order, or one was added or removed: a window could open where a different window had been, at
that window's size. The id is now built from what the window is, never from when it was made:

`###kiln.w.<mod id>.<name>-<hash>` with an optional `~2`, `~3` at the end:

| Part | What |
|---|---|
| mod id | the owning mod's id; `kiln` for Kiln's own windows |
| name | the window's key: `UiWindowOptions.PlacementId`, else the title it was created with (a title with its own `###id` is keyed by that id, so a translated title is one key). Cut to letters, digits and `-_.` for readability |
| hash | 12 hex digits of FNV-1a over the exact mod id and key: two keys that read the same after the cut ("Orders!", "Orders?") stay apart, and a long key or one with `#`, `]`, a line break or a NUL never reaches the file or ImGui's id syntax |
| `~n` | the window is the nth live window of that mod with that key. Two windows of one mod with the same name still get different ids: the first made has none, the next `~2`. A window that is removed (or whose mod unloads) gives its id back, so a window made again takes the same id as before |

Consequences:

- A window's saved place and size no longer depend on other mods: the same window gets the same id in every game start,
  also when mods are added, removed or loaded in another order.
- A window that sets `PlacementId` keeps its id when it changes its title before it is made (a language, a count in it).
  Kiln's own windows with a translated title (the item details window, the developer tools, the block windows of
  `kiln.blocks`) set one for that reason.
- Two windows of one mod with the same name get `~n` in the order the mod makes them: keep that order, or give them
  different names (`PlacementId`).
- **Old entries.** A game start before 0.2.0-dev.33.4 left entries such as `[Window][Orders###kiln.w3]` in imgui.ini. They
  cannot be moved to the new ids (the number never said which window it was). Nothing uses them any more; they stay in
  the file as three lines each, harmless. A window without `RememberPlacement` opens at its `Position` / `Width` / `Height`
  once more, then ImGui saves where the player leaves it under the new id. A window with `RememberPlacement` is not
  touched: its place is in `ui-placement.json`, keyed by mod and `PlacementId`, as before.
- Screens (`Ui.Screen`) are not changed: they ask ImGui for their place and size every time they appear (`Appearing`),
  which imgui.ini never overrides.

## Titles

`UiWindow.Title` (settable) and `UiWindow.TitleNote` are the 0.2.0-dev.33.2 members ([ui.md](../ui.md#changing-a-windows-title-since-020-dev332)).
Since 0.2.0-dev.33.3 they behave as follows as well:

- Title and note are published together as one value with a compare-and-swap: the frame being drawn shows either the old
  pair or the new one, never half of each, and a title and a note set at the same time from two threads both stay.
- The window's ImGui ID is made once when the window is made: a new title or note never changes it. Until
  0.2.0-dev.33.3 it was a creation counter (`###kiln.wN`); from 0.2.0-dev.33.4 it comes from the window's owner and
  name ([Window ids](#window-ids)). An embedded NUL in either is drawn as U+FFFD (it would cut the ID off the C string), a trailing `#` gets a space before
  the ID (ImGui's hash reads `###` triples), and a `##` in the note is shown as `# #` (never hidden, never an ID).
- With a note, the classic title bar reads the visible title (without its `##` part), ` · ` and the note.
- A disposed window keeps what is set, as in 0.2.0-dev.33.2; nothing is drawn for it.

## Table columns

Table columns (fixed or stretched widths, no-resize, header alignment, no header row) are the 0.2.0-dev.33.2 API:
`UiTableColumn`, `UiTableOptions`, `ui.BeginTableWith` and `ui.CellAlign` ([ui.md](../ui.md#table-columns-since-020-dev332)).
Sortable headers (since 1.0) build on the same calls: `UiTableOptions.Sortable` and `UiTableColumn.Sortable` set Dear
ImGui's sort flags, and the optional `table_sort_specs` slot answers `ui.TableSort()` with the current sort; the rows
stay the mod's to sort, and a kiln.ui without the slot draws the table without sort headers
([ui.md](../ui.md#sortable-table-headers-since-10)).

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
