# Windows that keep their corner (0.2.0-dev.33.3)

Window placement additions to Kiln.Ui for mod authors, client side. The contract (precedence, file format,
fallbacks): [services/ui-layout-and-client-views.md](../services/ui-layout-and-client-views.md). A title that changes
(`UiWindow.Title`, `UiWindow.TitleNote`) and table columns (`ui.BeginTableWith`) came in 0.2.0-dev.33.2: see
[ui.md](../ui.md#changing-a-windows-title-since-020-dev332).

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

Inside `UiKit.BeginBody` (a scrolling inspector body) or any child region, `ui.WindowRect` measures that region, not the
window. `ui.OuterWindowRect` (since 1.0) is the window around it.

## The player's saved layouts (since 1.0)

`Ui.Layouts` is for the layouts a player saves under a name: every window and HUD piece at once, to call up again or to
share as a short text. Your windows are in them by themselves, when they have `RememberPlacement` and the player moved them,
and so are your `Hud.Panel`s. Keep a panel's id and a window's `PlacementId` the same from version to version: a saved
layout finds them by it. The calls and two examples: [ui.md](../ui.md#layouts-from-a-mod).

## Cleanup

Dispose your windows when your mod unloads (`shelf.Dispose()`), as for any window. A disposed window's
`RememberedPlacement` is null. The saved placement stays in the player's file for the next start.

## Not in this version: the joined client's views and recipe-list marks

A list of the other players on the local client (the planned `OtherPlayers` of `Client`) and marks on a crafting
screen's recipe rows (the planned `MarkWhen` of `Ui.Crafting`) are not in this version: Kiln has not proven where the
game keeps that data on a joined client, or which row of the recipe list is which recipe. Use `ClientTime` and
client-world queries on a joined client today, and `Ui.Crafting.Current.Recipe` with `Ui.Crafting.AddPanel` beside a
crafting screen. The local player's own journal and knowledge can be read since 0.2.0-dev.33.17 with
`LocalJournal.Watch` ([quests](../services/quests.md)). Details:
[services/ui-layout-and-client-views.md](../services/ui-layout-and-client-views.md#not-in-this-version).
