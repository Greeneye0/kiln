// Made by tools/docs-site/snippets.py from docs/kiln/modding/lifecycle.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_lifecycle_6
{
    using static DocSnippets.docs_modding_lifecycle_6.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 276 "docs/kiln/modding/lifecycle.md"
var reply = TextIn(Players.LanguageOf(player) ?? "en-us", "shop.buy", 12);
#line default
        }
    }
}
