// Made by tools/docs-site/snippets.py from docs/kiln/modding/cosmetics.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_cosmetics_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 70 "docs/kiln/modding/cosmetics.md"
Blocks.Define("glow", new VfxBlock
{
    Particles = [new ParticleBlock { Rate = 4, Lifetime = 1 }]
});
Blocks.Define("glowing_gloves", new CosmeticBlock
{
    Name = "Glowing gloves", Slot = CosmeticSlot.Arms,
    Look = new WornLook { Like = "Vanity_TX_noble_Gloves", Vfx = "glow" }
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_cosmetics_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 97 "docs/kiln/modding/cosmetics.md"
Blocks.Define("festival-glider", new CosmeticBlock
{
    Name = "Festival Glider", Slot = CosmeticSlot.Glider,
    Look = new WornLook { Like = "Tool_Glider_T4_REWARD" },          // another glider's wing
});
Blocks.Define("owl-glider", new CosmeticBlock
{
    Name = "Owl Glider", Slot = CosmeticSlot.Glider,
    Look = new WornLook { Animated = new AnimatedModel { Model = "owl_wing" } },  // a wing of your own, a model step of assets/cook.json
});
#line default
        }
    }
}
