// Made by tools/docs-site/snippets.py from docs/kiln/modding/map-views-and-pan.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_map_views_and_pan_2
{
    using Kiln;
#line 67 "docs/kiln/modding/map-views-and-pan.md"


#pragma warning disable KILNX002 // round canvases are experimental

public static class MinimapLimit
{
    // Call it from your mod's update: a round canvas the frame has no room for becomes a rectangle.
    public static void Fit(MapCanvas minimap)
    {
        if (minimap.Status == MapCanvasStatus.DrawLimit && minimap.View.Shape == MapCanvasShape.Round)
            minimap.Update(minimap.View with { Shape = MapCanvasShape.Rectangle });
    }
}
#line default
}
