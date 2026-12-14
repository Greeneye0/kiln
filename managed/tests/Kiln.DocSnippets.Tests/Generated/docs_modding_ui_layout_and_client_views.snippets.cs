// Made by tools/docs-site/snippets.py from docs/kiln/modding/ui-layout-and-client-views.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_ui_layout_and_client_views_1
{
    using static DocSnippets.docs_modding_ui_layout_and_client_views_1.Stubs;
    internal static class Stubs
    {
        public static void DrawShelf(UiDraw ui) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 15 "docs/kiln/modding/ui-layout-and-client-views.md"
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
#line default
        }
    }
}
