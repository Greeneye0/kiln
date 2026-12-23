// Made by tools/docs-site/snippets.py from docs/kiln/modding/npc-ai.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_npc_ai_5
{
    public sealed partial class Snippet : Mod
    {
#line 203 "docs/kiln/modding/npc-ai.md"
void RideQuietly(EntityId player, EntityId horse)
{
    if (!FoeSight.Available) return;                  // a client that joined somebody's world
    FoeSight.Set(player, 0.6);                        // a foe that would see them from 30 m sees them from 18
    FoeSight.Set(horse, 0.6);                         // foes look at the mount too, so set both
}

void Gallop(EntityId player, EntityId horse)
{
    FoeSight.Reset(player);
    FoeSight.Reset(horse);
}

void Smoke(EntityId player)
{
    if (FoeSight.Available) FoeSight.Set(player, 0, 8);   // not seen at all for 8 seconds, then as before
}

string Describe(EntityId player)
{
    var now = FoeSight.Of(player);                    // Factor 1 when nobody set anything
    return now.Seconds is { } left ? $"seen from {now.Factor:P0} for {left:0} s more" : $"seen from {now.Factor:P0}";
}
#line default
    }
}
