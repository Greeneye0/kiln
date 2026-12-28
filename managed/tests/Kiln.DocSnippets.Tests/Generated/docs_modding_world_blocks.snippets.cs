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

namespace DocSnippets.docs_modding_world_blocks_11
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 477 "docs/kiln/modding/world-blocks.md"
var mirrors = Blocks.Define("mirrors", new GameFurnitureBlock
{
    Pieces = ["Prop_Decoration_T5_Mirror_*"],
    OnInteract = new InteractBlock { Verb = InteractVerb.Inspect },
});
// said once, for every mirror there is and every one still to come
GameFurniture.OnUse(mirrors, use => Log.Info($"{use.Player} looks into {use.Entity}"));

// a tub to sit in, which heals whoever does
Blocks.Define("baths", new GameFurnitureBlock
{
    Pieces = ["Prop_Decoration_*_BathroomTub"],
    Sits = new SpotBlock { At = new(0, 0.35f, 0), Facing = 0 },
    OnInteract = new InteractBlock { Effects = [new EffectBlock { Heal = 50 }] },
});

// carved cabinets hold food, and the area deposit fills them
Blocks.Define("pantries", new GameFurnitureBlock
{
    Pieces = ["Prop_Decoration_T1_Cabinet_Carved_*"],
    Holds = new FurnitureStorage { Slots = 48, WindowTitle = "Pantry", Accepts = ItemSelector.Where("category", "food"), AreaDeposit = true },
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_world_blocks_12
{
    using static DocSnippets.docs_modding_world_blocks_12.Stubs;
    internal static class Stubs
    {
        public static EntityId entity => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 530 "docs/kiln/modding/world-blocks.md"
if (GameFurniture.Of(entity) is { } piece)
    Log.Info($"{piece.DisplayName}: {piece.Block}, {piece.Status} {piece.Why}");
if (Blocks.Find("mirrors") is BlockHandle<GameFurnitureBlock> known)
    Log.Info($"{GameFurniture.Placed(known).Count} mirrors stand in this world");
#line default
        }
    }
}
