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
#line 13 "docs/kiln/modding/ui-layout-and-client-views.md"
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

namespace DocSnippets.docs_modding_ui_layout_and_client_views_2
{
    using static DocSnippets.docs_modding_ui_layout_and_client_views_2.Stubs;
    internal static class Stubs
    {
        public static void DrawChest(UiDraw ui) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 39 "docs/kiln/modding/ui-layout-and-client-views.md"
var chest = Ui.Window("Chest", DrawChest, new UiWindowOptions { RememberPlacement = true });
ShowChest("Arrows", 12, 40);

void ShowChest(string name, int used, int capacity)   // call it from any thread
{
    chest.Retitle(name);
    chest.TitleNote = $"{used} / {capacity}";  // shown after the title: "Arrows · 12 / 40"
}
#line default
        }
    }
}

namespace DocSnippets.docs_modding_ui_layout_and_client_views_3
{
    using static DocSnippets.docs_modding_ui_layout_and_client_views_3.Stubs;
    internal static class Stubs
    {
        public static System.Collections.Generic.List<ShelfRow> rows => default!;
    }
    public sealed record ShelfRow(string Name, int Count, string Value, ItemId Item);
    public sealed partial class Snippet : Mod
    {
#line 57 "docs/kiln/modding/ui-layout-and-client-views.md"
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
#line default
    }
}
