// Made by tools/docs-site/snippets.py from docs/kiln/modding/world-blocks.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_world_blocks_8
{
    public sealed partial class Snippet : Mod
    {
        public override void OnLoad()
        {
#line 336 "docs/kiln/modding/world-blocks.md"
Blocks.Define("bookshelf", new ContainerBlock
{
    Name = "Bookshelf", Slots = 16, Visual = new VisualBlock { Model = "item:Prop_Decoration_T1_Shelf_Carved_Wooden" },
    Looks =
    [
        new ContainerLook { Model = "item:Prop_Decoration_T0_Shelf_Roughwood", FullAtMost = 0 },    // empty
        new ContainerLook { Model = "item:Prop_Decoration_T5_Shelf", FullAtLeast = 0.75 },          // 12 of its 16 slots and more
    ],
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_world_blocks_9
{
    public sealed partial class Snippet : Mod
    {
        public override void OnLoad()
        {
#line 369 "docs/kiln/modding/world-blocks.md"
Blocks.Define("large-pantry", new ContainerBlock { Name = "Large Pantry", Slots = 48, Accepts = ItemSelector.Where("category", "food") });
Blocks.Define("pantry", new ContainerBlock
{
    Name = "Pantry", Slots = 16, Accepts = ItemSelector.Where("category", "food"),
    Upgrade = new ContainerUpgrade { To = "large-pantry", Needs = new Dictionary<ItemRef, int> { ["Material_T1_Twigs"] = 20, ["Material_T1_Metal_Scraps"] = 5 } },
    StockUpgrade = new ContainerUpgrade { Needs = new Dictionary<ItemRef, int> { ["Material_T1_Metal_Scraps"] = 10 } },
});
#line default
        }
    }
}
