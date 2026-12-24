// Made by tools/docs-site/snippets.py from docs/kiln/services/creatures.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_creatures_2
{
    public sealed partial class Snippet : Mod
    {
#line 127 "docs/kiln/services/creatures.md"
void GiveSize(EntityId entity)
{
    if (!Capabilities.Is("kiln.creatures") || !Capabilities.Is("kiln.saves")) return;
    float size = 0.94f + 0.12f * Random.Shared.NextSingle();        // 94 % to 106 %
    Creatures.Of(entity).Scale = size;                              // this mod's layer: unloading the mod takes it back
    EntityData.Set(entity, "size", new HorseSize { Scale = size });  // Kiln.Saves keeps the number; set it again on load
}

public sealed class HorseSize { public float Scale { get; set; } }
#line default
    }
}
