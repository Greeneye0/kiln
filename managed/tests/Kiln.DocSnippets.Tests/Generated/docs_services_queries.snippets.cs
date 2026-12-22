// Made by tools/docs-site/snippets.py from docs/kiln/services/queries.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_queries_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 226 "docs/kiln/services/queries.md"
if (Queries.RayUsage() is { Refused: > 0 } u)
    Log.Warn($"the ray budget ran out in step {u.Step}: {string.Join("; ", u.Users)}");
#line default
        }
    }
}
