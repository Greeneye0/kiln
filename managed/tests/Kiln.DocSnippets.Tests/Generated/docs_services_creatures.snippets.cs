// Made by tools/docs-site/snippets.py from docs/kiln/services/creatures.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_creatures_2
{
    public sealed partial class Snippet : Mod
    {
#line 126 "docs/kiln/services/creatures.md"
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

namespace DocSnippets.docs_services_creatures_4
{
    public sealed partial class Snippet : Mod
    {
#pragma warning disable KILN121
#line 363 "docs/kiln/services/creatures.md"
CircleResult OverTheAltar(EntityId dragon, WorldPosition altar) =>
    Creatures.Of(dragon).Circle(CircleOrder.Of(altar) with { Radius = 40, Height = 25, HoldFire = true });

CircleResult Hunt(EntityId dragon, EntityId player) =>                    // the circle follows the player, and it attacks
    Creatures.Of(dragon).Circle(CircleOrder.Of(player) with { Radius = 20, Height = 10 });

CircleResult PerchAt(EntityId dragon, WorldPosition perch) =>             // there, hovering, without attacks
    Creatures.Of(dragon).FlyTo(perch);

bool LetItBe(EntityId dragon) => Creatures.Of(dragon).StopCircling();     // back to its own ways

string Report(EntityId dragon) =>
    Creatures.Of(dragon).Circling is { } c ? $"{c.DisplayName}. {c.Detail}" : "no enemy AI";
#line default
#pragma warning restore KILN121
    }
}
