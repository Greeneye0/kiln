// Made by tools/docs-site/snippets.py from docs/kiln/modding/npc-blocks.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_npc_blocks_5
{
    public sealed partial class Snippet : Mod
    {
#pragma warning disable KILN121
#line 403 "docs/kiln/modding/npc-blocks.md"
public override void OnLoad()
{
    // every creature of a block of your own
    Blocks.Define("wader", new CreatureBlock
    {
        Body = Bodies.Vukah,
        AI = AIs.Vukah with { Tune = new Dictionary<string, string> { ["Locomotion.waterConfig.minSwimWaterDepth"] = "1.6" } },
    });
}

// one creature that is there already; .Reset(path) in place of .Set(path, value) gives it its template's number back
void WadesDeeper(EntityId creature) => Creatures.Of(creature).Ai.Set("Locomotion.waterConfig.minSwimWaterDepth", 1.6);
#line default
#pragma warning restore KILN121
    }
}
