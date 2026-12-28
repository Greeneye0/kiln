// Made by tools/docs-site/snippets.py from docs/kiln/services/markers.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_markers_8
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 507 "docs/kiln/services/markers.md"
if (!Capabilities.Is("markers.catalog") || !Capabilities.Is("markers.local")) return;
if (Markers.Icons.Resolve("well_plant").Icon is not { } icon) return;
var set = Markers.Set(new MarkerSpec("den", new WorldPosition(3670, 820, 1500), "Den", icon.Icon,
    MarkerSurface.Map) { MapScale = 0.6f });
if (!set.Ok) Log.Warn($"the den's marker was refused: {set.Reason}");
#line default
        }
    }
}
