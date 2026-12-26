// Made by tools/docs-site/snippets.py from docs/kiln/modding/offers.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_offers_2
{
    using static DocSnippets.docs_modding_offers_2.Stubs;
    internal static class Stubs
    {
        public static EntityId creature => default!;
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 66 "docs/kiln/modding/offers.md"
var options = new OfferOptions
{
    Reach = 1.5,
    From = OfferOrigin.Joint("nose"),
    RangeMeters = 6
};
Offers.Add(creature, null, OfferVerbs.Pet, a => Log.Info($"Pet by {a.Player}"), options);
if (Offers.PickOf(player) == creature)
    Log.Info("This player has the prompt");
#line default
        }
    }
}
