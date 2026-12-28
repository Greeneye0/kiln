// Made by tools/docs-site/snippets.py from docs/kiln/services/stations.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_stations_17
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1448 "docs/kiln/services/stations.md"
Blocks.Define("swap-essence", new RecipeBlock
{
    Station = Stations.GemForge,
    Needs = { ["Material_T3_Green_Essence"] = 5 },
    Output = "Material_T4_Green_Essence",
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_stations_18
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1491 "docs/kiln/services/stations.md"
EntityId forge = EntityId.None;
var window = Ui.Window("Essence ritual", ui => ui.Text($"At forge {forge}"), new UiWindowOptions { StartOpen = false });
Ui.Crafting.AddPanel("Essence ritual", (ui, screen) =>
{
    if (!ui.Button("Begin")) return;
    forge = screen.Station;
    window.Show();
}, new CraftingPanelOptions { AtGemForge = true, Width = 220 });
#line default
        }
    }
}
