// Made by tools/docs-site/snippets.py from docs/kiln/services/queries.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_queries_4
{
    using static DocSnippets.docs_services_queries_4.Stubs;
    internal static class Stubs
    {
        public static System.Collections.Generic.List<WorldPosition> hooves => default!;
        public static void Plant(WorldPosition hoof, double height) { }
        public static double heading => default!;
        public static WorldPosition chest => default!;
        public static WorldPosition ahead => default!;
        public static void FoldWings(double free) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 486 "docs/kiln/services/queries.md"
// Where each hoof stands, on the player's own game.
if (!Capabilities.Is("queries.cells")) return;
foreach (var hoof in hooves)
{
    var ground = Queries.GroundHeight(WorldKind.Client, hoof with { Y = hoof.Y + 1 }, maxDown: 3);
    if (ground.Found && !ground.Inside) Plant(hoof, ground.Height);
}

// Do spread wings clear the way ahead? A box as wide as the wings, turned with the flight.
var wings = CastShape.Box(2.0, 0.3, 0.6, yawDegrees: heading);
var way = Queries.ShapeCast(WorldKind.Client, chest, ahead, wings);
if (way.Ok && way.Hit) FoldWings(way.Distance);
#line default
        }
    }
}

namespace DocSnippets.docs_services_queries_5
{
    using static DocSnippets.docs_services_queries_5.Stubs;
    internal static class Stubs
    {
        public static WorldPosition place => default!;
        public static void SpawnHerd(WorldPosition at) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 527 "docs/kiln/services/queries.md"
// No herd in the shroud: asked when a herd's place is chosen, not every step.
if (!Capabilities.Is("queries.shroud")) return;
var shroud = Queries.ShroudAt(place);
if (!shroud.Ok) return;           // "NotLoaded": ask again later
if (shroud.InShroud) return;      // shroud.Deadly: a player cannot live there at all
SpawnHerd(place);
#line default
        }
    }
}
