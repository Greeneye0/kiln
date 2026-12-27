// SPDX-License-Identifier: MIT
// What Kiln reads of the game's data once it is there: how many of an item go on a stack, how long a recipe takes, how many of each there are.
//   ITEMS { name: most on a stack }   RECIPES { name: { seconds, needs } }   COUNTS { items, recipes }, then DONE
using System.Text.Json.Nodes;
using Kiln;

namespace LoadersProbe;

public sealed class LoadersProbeMod : Mod
{
    private static readonly string[] Stacks = ["Material_T1_Wood_Logs", "Material_T2_Wood_Planks", "Build_TerrainMaterial_T1_Stone", "Material_T1_Resin", "Material_T1_Charcoal", "Material_T1_Metal_Scraps"];
    private static readonly string[] Crafts = ["Material_T3_Factory_BronzeBar_SM", "Material_T2_Factory_Fired_Bricks", "Food_T3_Flat_Bread"];

    public override void OnLoad() => Content.OnReady(_ =>
    {
        try
        {
            JsonObject items = [], recipes = [];
            foreach (var name in Stacks) items[name] = Content.Items.Get(name)?.MaxStack;
            foreach (var name in Crafts)
                recipes[name] = Content.Recipes.Get(name) is { } r ? new JsonObject { ["seconds"] = r.CraftingDuration.TotalSeconds, ["needs"] = r.Inputs.Sum(i => (int)i.Count) } : null;
            Say("ITEMS", items);
            Say("RECIPES", recipes);
            Say("COUNTS", new() { ["items"] = Content.Items.Count, ["recipes"] = Content.Recipes.Count });
            Log.Info("DONE");
        }
        catch (Exception e) { Log.Info($"FAILED {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
    });

    private void Say(string kind, JsonObject what) => Log.Info($"{kind} {what.ToJsonString()}");
}
