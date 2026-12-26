// Made by tools/docs-site/snippets.py from docs/kiln/services/queries.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_queries_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 231 "docs/kiln/services/queries.md"
if (Queries.RayUsage() is { Refused: > 0 } u)
    Log.Warn($"the ray budget ran out in step {u.Step}: {string.Join("; ", u.Users)}");
#line default
        }
    }
}

namespace DocSnippets.docs_services_queries_8
{
    using static DocSnippets.docs_services_queries_8.Stubs;
    internal static class Stubs
    {
        public static WorldPosition center => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 733 "docs/kiln/services/queries.md"
if (!Capabilities.Is("queries.overlap_origins")) return;
var near = Queries.EntitiesInSphereWith("Movement", center, radius: 30);
if (near.Ok)
    foreach (var mover in near.Entities)   // whatever has a Movement, creatures among them, nearest first
        Log.Info($"near: {mover}");
#line default
        }
    }
}
