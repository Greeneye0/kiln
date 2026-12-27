// Made by tools/docs-site/snippets.py from docs/kiln/services/gamedata.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_gamedata_1
{
    using static DocSnippets.docs_services_gamedata_1.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 150 "docs/kiln/services/gamedata.md"
if (!Capabilities.Is("gamedata.buff_slot_budget")) return;
var budget = Content.Buffs.GetSlotBudget(player);
if (budget.Ok)
    Log.Info($"buffs {budget.Used}/{budget.Capacity} (window {budget.WindowUsed}/{budget.WindowCapacity}, bank {budget.BankUsed}/{budget.BankCapacity}, saved {budget.SavedCount}/{budget.SavedCapacity})");
#line default
        }
    }
}
