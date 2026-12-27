// SPDX-License-Identifier: MIT
// Lab mod: defines ~23 entries across NewContent.Register (items, recipes), Kiln.Blocks (item block),
// and data pack add lists (content/pack.json: items, recipes, buffs, perks, creatures, impacts, abilities).
using Kiln;

namespace AdoptMix;

public sealed class AdoptMixMod : Mod
{
    public static readonly Guid CodeItem01 = Guid.Parse("a1003339-0001-4000-8000-000000000001");
    public static readonly Guid CodeItem02 = Guid.Parse("a1003339-0001-4000-8000-000000000002");
    public static readonly Guid CodeItem03 = Guid.Parse("a1003339-0001-4000-8000-000000000003");
    public static readonly Guid CodeItem04 = Guid.Parse("a1003339-0001-4000-8000-000000000004");

    public static readonly Guid CodeRecipe01 = Guid.Parse("a1003339-0002-4000-8000-000000000001");
    public static readonly Guid CodeRecipe02 = Guid.Parse("a1003339-0002-4000-8000-000000000002");
    public static readonly Guid CodeRecipe03 = Guid.Parse("a1003339-0002-4000-8000-000000000003");

    public override void OnLoad()
    {
        if (!Content.Available || !NewContent.Available)
        {
            Log.Warn("adopt-mix: NewContent unavailable");
            return;
        }

        // 4 items via NewContent.Register (one with random loot)
        Content.Items.Register(new ItemDefinition
        {
            Guid = CodeItem01,
            Name = "adopt-mix.code_item_01",
            BaseOn = "Material_T1_Resin",
            DisplayName = "Mix Code Resin 01",
            Description = "Lab item registered through NewContent.Register.",
        });
        Content.Items.Register(new ItemDefinition
        {
            Guid = CodeItem02,
            Name = "adopt-mix.code_item_02",
            BaseOn = "Material_T1_Wood_Logs",
            DisplayName = "Mix Code Timber 02",
            Description = "Lab item targeted by a refused out-of-range edit.",
        });
        Content.Items.Register(new ItemDefinition
        {
            Guid = CodeItem03,
            Name = "adopt-mix.code_item_03",
            BaseOn = "Weapon_T1_1H_SwordEpic_01",
            DisplayName = "Mix Code Blade 03",
            Description = "Lab sword targeted by a perks list edit.",
        });
        Content.Items.Register(new ItemDefinition
        {
            Guid = CodeItem04,
            Name = "adopt-mix.code_item_04",
            BaseOn = "Material_T1_Resin",
            DisplayName = "Mix Code Drop 04",
            Description = "Lab item with random loot distribution.",
            Loot = new ItemLoot { Like = "Material_T1_Resin", StackMin = 1, StackMax = 3 },
        });

        // 3 recipes via NewContent.Register (with BaseOn so they adopt into the recipes registry)
        Content.Recipes.Register(new RecipeDefinition
        {
            Guid = CodeRecipe01,
            Name = "adopt-mix.code_recipe_01",
            BaseOn = "Ammo_Arrow_T3_Bronze",
            Inputs = [("Material_T1_Wood_Logs", 2)],
            Outputs = [("adopt-mix.code_item_01", 1)],
        });
        Content.Recipes.Register(new RecipeDefinition
        {
            Guid = CodeRecipe02,
            Name = "adopt-mix.code_recipe_02",
            BaseOn = "Ammo_Arrow_T3_Bronze",
            Inputs = [("Material_T1_Twigs", 3)],
            Outputs = [("adopt-mix.code_item_02", 1)],
        });
        Content.Recipes.Register(new RecipeDefinition
        {
            Guid = CodeRecipe03,
            Name = "adopt-mix.code_recipe_03",
            BaseOn = "Ammo_Arrow_T3_Bronze",
            Inputs = [("Material_T1_Resin", 2)],
            Outputs = [("adopt-mix.code_item_04", 1)],
        });

        // 1 item via Kiln.Blocks
        if (Blocks.Available)
        {
            Blocks.Define("block-shard", new ItemBlock
            {
                Name = "Mix Block Shard",
                Stack = 50,
            });
        }
    }
}
