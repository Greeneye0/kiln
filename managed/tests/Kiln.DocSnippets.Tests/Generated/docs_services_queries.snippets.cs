// Made by tools/docs-site/snippets.py from docs/kiln/services/queries.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_queries_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 241 "docs/kiln/services/queries.md"
if (Queries.RayUsage() is { Refused: > 0 } u)
    Log.Warn($"the ray budget ran out in step {u.Step}: {string.Join("; ", u.Users)}");
#line default
        }
    }
}

namespace DocSnippets.docs_services_queries_5
{
    using static DocSnippets.docs_services_queries_5.Stubs;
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
#line 534 "docs/kiln/services/queries.md"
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

namespace DocSnippets.docs_services_queries_6
{
    using static DocSnippets.docs_services_queries_6.Stubs;
    internal static class Stubs
    {
        public static WorldPosition goal => default!;
        public static void Mark(WorldPosition at) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 579 "docs/kiln/services/queries.md"
// Wait for the ground round the goal, then find the first free cell above its lowest one.
if (!Capabilities.Is("queries.cells")) return;
if (Queries.IsAreaLoaded(WorldKind.Client, goal, radius: 8) != true) return; // not yet, or not known: ask again later
var cells = Queries.ReadCells(WorldKind.Client, goal with { Y = goal.Y - 2 }, 1, 16, 1);
if (!cells.Ok) return;
for (var y = 0; y < cells.SizeY; y++)
    if ((cells[0, y, 0] & 0xff) == 0) // the low byte is the material, 0 is nothing
    {
        Mark(cells.Origin with { Y = cells.Origin.Y + y * cells.CellSize });
        break;
    }
#line default
        }
    }
}

namespace DocSnippets.docs_services_queries_7
{
    using static DocSnippets.docs_services_queries_7.Stubs;
    internal static class Stubs
    {
        public static WorldPosition place => default!;
        public static void SpawnHerd(WorldPosition at) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 605 "docs/kiln/services/queries.md"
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

namespace DocSnippets.docs_services_queries_10
{
    using static DocSnippets.docs_services_queries_10.Stubs;
    internal static class Stubs
    {
        public static WorldPosition center => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 835 "docs/kiln/services/queries.md"
if (!Capabilities.Is("queries.overlap_origins")) return;
var near = Queries.EntitiesInSphereWith("Movement", center, radius: 30);
if (near.Ok)
    foreach (var mover in near.Entities)   // whatever has a Movement, creatures among them, nearest first
        Log.Info($"near: {mover}");
#line default
        }
    }
}
