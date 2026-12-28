// Made by tools/docs-site/snippets.py from docs/kiln/modding/lifecycle.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_lifecycle_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 176 "docs/kiln/modding/lifecycle.md"
// every loader's skipped mods on this side, not only .NET mods
foreach (var skipped in Mods.SkippedStarts)
    Log.Warn($"{skipped.Name} ({skipped.Loader}) skipped since {skipped.Since:u}");
// take one off the list: it starts at the next start of the game; a .NET mod can be started at once with a reload
if (Mods.SkippedStarts.FirstOrDefault(s => s.Id == "my-mod") is { } held && Mods.TryAgain(held.Kind, held.Id))
    Mods.Reload(held.Id, result => Log.Info(result.Message));
#line default
        }
    }
}

namespace DocSnippets.docs_modding_lifecycle_7
{
    using static DocSnippets.docs_modding_lifecycle_7.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 357 "docs/kiln/modding/lifecycle.md"
var reply = TextIn(Players.LanguageOf(player) ?? "en-us", "shop.buy", 12);
#line default
        }
    }
}
