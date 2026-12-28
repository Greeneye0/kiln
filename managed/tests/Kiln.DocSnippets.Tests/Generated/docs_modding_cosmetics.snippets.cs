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
#line 99 "docs/kiln/modding/cosmetics.md"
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

namespace DocSnippets.docs_modding_cosmetics_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 133 "docs/kiln/modding/cosmetics.md"
Blocks.Define("wool-cloak", new CosmeticBlock
{
    Name = "Wool Cloak", Slot = CosmeticSlot.Cloak,
    Look = new WornLook { Model = "models/wool-cloak.glb" },     // weighted to the player's bones, so it moves with the body
});
Blocks.Define("storm-cloak", new ArmorBlock
{
    Name = "Storm Cloak", Slot = ArmorSlot.Cloak,
    Look = new WornLook { Model = "models/storm-cloak.glb" },
    Stats = new ArmorStats { Level = 10, Physical = 12, Rarity = Rarity.Rare, Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Health] = 40 } },
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_cosmetics_5
{
    public sealed partial class Snippet : Mod
    {
#line 172 "docs/kiln/modding/cosmetics.md"
public override void OnLoad() => Events.On<PlayerStorageRestoredEvent>(e =>
{
    if (e.Key == "kiln:_e1.cloak") _ = MoveOldCloak(e.Player);
});

private async Task MoveOldCloak(EntityId player)
{
    if (!Capabilities.Is("items.equip") || !Items.CheckedMovesAvailable) return;
    if (Visuals.CloakSlot is not { } cloaks || !cloaks.Status(player).Restored) return;
    foreach (var ring in new[] { EquipmentSlot.Ring0, EquipmentSlot.Ring1 })
    {
        var result = await cloaks.EquipWorn(player, ring);
        if (result.Status is not (ItemsStatus.Filtered or ItemsStatus.SlotChanged)) return;
    }
}
#line default
    }
}
