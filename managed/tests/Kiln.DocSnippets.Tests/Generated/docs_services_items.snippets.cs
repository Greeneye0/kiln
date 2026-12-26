// Made by tools/docs-site/snippets.py from docs/kiln/services/items.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_items_23
{
    using static DocSnippets.docs_services_items_23.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static EntityId chest => default!;
        public static ItemId wood => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2308 "docs/kiln/services/items.md"
using var keep = Items.Transfers.KeepAmount(wood, 10, player);
uint minimum = Items.Transfers.KeptAmount(wood, player);
var moved = await Items.QuickStack(player, chest);
Log.Info($"Kept at least {minimum} if available. Move result {moved.Status}.");
#line default
        }
    }
}
