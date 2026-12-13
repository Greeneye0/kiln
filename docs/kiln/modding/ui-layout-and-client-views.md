# Windows that keep their corner, titles that change, tables with real columns (33.x)

Three small additions to Kiln.Ui windows for mod authors, all client side. The contract (precedence, file format,
fallbacks): [services/ui-layout-and-client-views.md](../services/ui-layout-and-client-views.md).

## A window that keeps its top left corner

An auto-sized window that the player put in a corner should stay in that corner when it grows. Kiln remembers the
window's centre by default, so a window that grows by 200 pixels starts 100 pixels higher next time. Remember a corner
instead:

```csharp
var shelf = Ui.Window("Shelf", DrawShelf, new UiWindowOptions
{
    AutoResize = true,
    RememberPlacement = true,
    PlacementId = "shelf",            // keep it when you rename the window
    RememberPivot = (0f, 0f),         // remember the top left corner
    Position = (0.02f, 0.25f),        // the first time: 2% from the left, a quarter down ...
    FirstUsePivot = (0f, 0f),         // ... measured to the window's top left corner, not its centre
    StartOpen = false,
});

// Before the window is shown: what Kiln saved for it (null until the player has seen it once).
if (shelf.RememberedPlacement is { } saved)
    Log.Info(saved.DisplayName);      // "Saved placement: top left corner at 2%, 25%, 260 x 180"
```

A placement saved by an older version of your mod (the centre) is converted to the corner on the first frame, through
the size Kiln saved with it. The file still holds the centre too, so going back to an older Kiln keeps the window where it
was. `MoveTo` and `Resize` still win over everything.

Inside `UiKit.BeginBody` (a scrolling inspector body), `ui.WindowRect` measures the body, not the window: read it before
`BeginBody` when you size or place things by the window.

## A title that changes

```csharp
var chest = Ui.Window("Chest", DrawChest, new UiWindowOptions { RememberPlacement = true });
ShowChest("Arrows", 12, 40);

void ShowChest(string name, int used, int capacity)   // call it from any thread
{
    chest.Retitle(name);
    chest.TitleNote = $"{used} / {capacity}";  // shown after the title: "Arrows · 12 / 40"
}
```

The window keeps its place, size, dock and remembered placement through every retitle (its ID never changes; the
remembered placement stays under `PlacementId`, else the first title). Neither the title nor the note is a format string:
`"50% {0}"` shows as written. `TitleNote = null` removes the note. The game look mutes the note and clips the caption
before the close button. Classic and older native frames use the title’s colour.

## A table with fixed, stretched and right-aligned columns

```csharp
static readonly UiTableColumn[] Columns =
{
    new("Item"),                                                          // stretches, weight 1
    new("Count", 70, UiColumnSizing.Fixed, HeaderAlign: TextAlign.Right), // 70 px at scale 1, label at the right
    new("Value", 2, HeaderAlign: TextAlign.Center),                       // stretches twice as much as Item
    new("##icon", 24, UiColumnSizing.Fixed, NoResize: true),              // no label, the player cannot resize it
};

void DrawShelf(UiDraw ui)
{
    if (!ui.BeginTable("shelf", true, Columns)) return;
    foreach (var row in rows)
    {
        ui.NextRow();
        ui.NextColumn(); ui.Text(row.Name);
        ui.NextColumn(); ui.Text(row.Count.ToString());
        ui.NextColumn(); ui.Text(row.Value);
        ui.NextColumn(); ui.ItemIcon(row.Item, 20);
    }
    ui.EndTable();
}
```

- A fixed width is pixels at UI scale 1: Kiln scales it once. A stretch width is a weight and is never scaled.
- Pass `false` for `showHeaders` to leave the header row out (the names still name the columns in ImGui's column menu).
- Kiln checks the columns before opening the table. Supply non-null names, valid sizing and alignment, and finite,
  nonnegative widths. The scaled width and stretch weight totals must stay finite. Each nonempty name must start at
  byte 32767 or earlier in the UTF-8 buffer. Count one terminating byte per nonempty name.
- On a Kiln whose native UI does not have the aligned header label yet, the labels sit at the left; everything else works.
  For a guaranteed alignment there, draw your own first row with `ui.MeasureText` and `ui.SetCursor`.
- The old `ui.BeginTable("id", "A", "B")` is unchanged.

## Cleanup

Dispose your windows when your mod unloads (`shelf.Dispose()`), as for any window. A disposed window ignores `Retitle`
and `TitleNote`, and its `RememberedPlacement` is null. The saved placement stays in the player's file for the next start.

## Not in this version: the joined client's views and recipe-list marks

The local client's own players list, knowledge and journal (`Client.OtherPlayers`, `Client.LocalKnowledge`,
`Client.LocalQuests`) and marks on a crafting screen's recipe rows (`Ui.Crafting.MarkWhen`) were planned with these
blocks but are not in this version: Kiln has not proven where the game keeps that data on a joined client, or which row of
the recipe list is which recipe. Use `ClientTime` and client-world queries on a joined client today, and
`Ui.Crafting.Current.Recipe` with `Ui.Crafting.AddPanel` beside a crafting screen. Details:
[services/ui-layout-and-client-views.md](../services/ui-layout-and-client-views.md#not-in-this-version).
