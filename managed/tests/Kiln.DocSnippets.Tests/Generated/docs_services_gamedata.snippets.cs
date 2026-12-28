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
#line 155 "docs/kiln/services/gamedata.md"
if (!Capabilities.Is("gamedata.buff_slot_budget")) return;
var budget = Content.Buffs.GetSlotBudget(player);
if (budget.Ok)
    Log.Info($"buffs {budget.Used}/{budget.Capacity} (window {budget.WindowUsed}/{budget.WindowCapacity}, bank {budget.BankUsed}/{budget.BankCapacity}, saved {budget.SavedCount}/{budget.SavedCapacity})");
#line default
        }
    }
}

namespace DocSnippets.docs_services_gamedata_2
{
    using Kiln;
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 574 "docs/kiln/services/gamedata.md"


if (Capabilities.Is("kiln.content")) Content.OnReady(_ =>
{
    if (!Content.GameDataAvailable || !Capabilities.Is("gamedata.template_clones")) return;
    var made = Content.Sequences.Define(new GameDataClone
    {
        Guid = Guid.Parse("3f6d1a2b-7c4e-4f19-9b0a-6d2e8c5a1f47"),
        Name = "MyMod_Daggers_Heavy",
        Base = "Attack_Player_Melee_Heavy_Daggers_1_HitFlee",
        AddEvents =
        {
            new GameDataEventCopy
            {
                Event = "RootMotionScaleModifierEvent",
                From = "Attack_Player_Melee_Heavy_2H_GreatSword_Uppercut",
                Time = TimeSpan.FromSeconds(0.2),
                Fields = { ["scaleMod.z"] = 1.5, ["duration"] = 0.4 },
            },
        },
    });
    if (Content.Sequences.Get(made.Name) is not { } clone) { Log.Warn($"not built yet: {made.Error}"); return; }
    foreach (var e in clone.GetJson("events")!["value"]!.AsArray())
        Log.Info($"{(string?)e!["$type"]} at {e["time"]}");
});
#line default
        }
    }
}
