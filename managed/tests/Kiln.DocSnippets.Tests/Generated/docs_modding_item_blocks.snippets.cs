// Made by tools/docs-site/snippets.py from docs/kiln/modding/item-blocks.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_item_blocks_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 56 "docs/kiln/modding/item-blocks.md"
Blocks.Define("glow-daggers", new WeaponBlock
{
    Name = "Glow Daggers", Class = WeaponClass.Daggers,
    Visual = new VisualBlock
    {
        Vfx = VfxRef.Game("Prop_Castle_Chandelier_01_On") with
        {
            Slot = VfxSlot.LeftHand, Offset = System.Numerics.Vector3.Zero,
            Tint = "#ff8833", Size = 0.5f, Parameters = new() { ["light_radius"] = 2f }
        }
    }
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_item_blocks_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 78 "docs/kiln/modding/item-blocks.md"
Blocks.Define("war-horn", new ItemBlock
{
    Name = "War Horn",
    OnUse = [new EffectBlock { Heal = 1 }],
    Visual = new VisualBlock { Model = "6c1f0c5e-6a4b-4f0a-9c57-2d8f6b1a9e11", Carry = CarryStyle.GreatSword },
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_item_blocks_6
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 109 "docs/kiln/modding/item-blocks.md"
Blocks.Define("drake-glider", new ItemBlock
{
    Name = "Drake Glider",
    Tool = new ToolBlock { Harvests = ToolClass.Glider },
    // "drake_wing": the model step of assets/cook.json; "item:" shows the game's own glider on the ground
    Visual = new VisualBlock { Model = "item:Tool_Glider_T3", Animated = new AnimatedModel { Model = "drake_wing" } },
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_item_blocks_17
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 525 "docs/kiln/modding/item-blocks.md"
Blocks.Define("war-saddle", new ItemBlock { Name = "War Saddle" });
Blocks.Define("make-war-saddle", new RecipeBlock
{
    Output = "war-saddle", Station = "0xbddd74e6",  // the Carpenter
    Needs = { ["Material_T1_Wood_Logs"] = 4 },
    Unlock = "knowledge:horn_made",
});
#line default
        }
    }
}
