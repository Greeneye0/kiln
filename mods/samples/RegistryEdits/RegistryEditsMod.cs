// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Registry;

namespace RegistryEdits;

// Since API 0.2.17. Omit the attribute to author only at GameStart.
[RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad | RegistryEntryPoint.HotReload)]
public sealed class RegistryEditsMod : Mod
{
    public sealed class Settings
    {
        [Range(1, 10000)] public int WoodStack { get; set; } = 500;
        [Range(1, 10)] public double LegendaryBoost { get; set; } = 2;
    }
    public override void OnRegistry(RegistryContext context)
    {
        // The host supplies a read-only input snapshot when no live config is registered yet.
        // Observed settings, code, point, pass and world identity contribute to context.Identity.
        var settings = Config.Register<Settings>().Value;
        if (!Registries.Available) return;                   // kiln.registry: the host's registry transport
        var registry = Registries.For(context);
        if (context.EntryPoint == RegistryEntryPoint.GameStart)
        {
            // New identities and visibility are process decisions: never restate them at later entry points. Adding and
            // removing entries have rows of their own (registry.items.add, registry.loot.remove): ask them.
            if (Capabilities.Is("registry.items.add"))
                registry.Add(stage => stage.Items.AddLike(new("registry-edits:stout_logs"), new("game:material_t1_wood_logs"),
                    item => item.MaxStack = 100));
            // This hides only random-loot candidates, not already-owned logs or their recipes/direct drops.
            if (Capabilities.Is("registry.loot.remove"))
                registry.Alter(stage => stage.Loot.Remove("game:material_t1_wood_logs"));
            // World rules (dev.32) are restart fields: GameStart only. Build anywhere, and let worlds set enemy damage up to 10x.
            registry.Alter(stage => stage.World.NoBuildZones.Clear());
            registry.Alter(stage => stage.Difficulty.EnemyDamageFactor.Max = Math.Max(stage.Difficulty.EnemyDamageFactor.Max, 10));
            // dev.32: an ordinary storage chest counts as its base's crafting stock (the linked storage a
            // station's fill takes from), as a Magic chest does. At GameStart it is made in the templates (area deposits can
            // follow); since 0.2.0-dev.32.3 a later change applies at once through Kiln's list of each base's crafting stock.
            registry.Alter(stage => stage.Storage["game:prop_decoration_t1_storage_24"].CraftingStock = true);
        }
        // ...and takes area deposits (read at every deposit, so any entry point); a container that is not crafting stock has
        // no such switch: read it only where CraftingStock is true at the start
        registry.Alter(stage =>
        {
            var chest = stage.Storage["game:prop_decoration_t1_storage_24"];
            if (chest.CraftingStock) chest.AreaDeposit = true;
        });
        registry.Alter(stage => stage.Items["game:material_t1_wood_logs"].MaxStack = settings.WoodStack);
        // dev.32: creatures, arsenals and perks. A creature edit is global to its kind (every Vukah warrior);
        // the level and other values a creature copies as it spawns reach those that spawn after it, its sight at once.
        registry.Alter(stage =>
        {
            var vukah = stage.Creatures["game:enemy_vukah_melee"];
            vukah.Sight.Range = vukah.Sight.Range * 1.5;
            vukah.Resist.Fire = 2.0;  // takes double fire damage
            stage.Arsenals["game:enemy_vukah_melee"].Attacks[0].Chance = 0.5;
            stage.Perks["game:perk_max_adder_health_t7"].Value = 150;  // a whole-number value: a fraction would be refused
            // a wild animal's taming (read at once by every animal of the entry): the white dog takes 3 pettings, not 2;
            // whether it is tameable and its favourite bait are read only
            var dog = stage.Creatures["game:animal_wildlife_dog_05_white_ag2"];
            if (dog.Tameable) dog.TamingSteps = 3;
        });
        // Since 0.2.0-dev.32: a skill node's cost (game:skill_<node id>; Airborne Architect here) and recipes by their station
        // (a stations id: the id of the item that builds the station). Stations and recipes.station are read-only.
        registry.Alter(stage => stage.Skills["game:skill_4475e8dd"].Cost = 0);
        // dev.32: how much a node gives, and how much more a node with levels gives at each level (read when its effect starts:
        // an unlock, a join). Only nodes that have the value: a few attribute nodes give no amount (it reads 0 here, and an edit
        // of it is refused for that node), so leave those alone.
        registry.Alter(stage =>
        {
            foreach (var node in stage.Skills.Select())
                if (node.Kind == SkillNodeKind.Attribute && node.Amount != 0) node.Amount = node.Amount * 2;  // +2 for every attribute point node
        });
        var forge = new RegistryId("game:prop_production_t1_forge");
        registry.Alter(stage =>
        {
            foreach (var recipe in stage.Recipes.Select())
                if (recipe.Station == forge) recipe.Duration /= 2;
        });
        // Since 0.2.0-dev.32: the world-wide rarity weights and every random loot table (read at each roll, server world).
        // Reads leave this mod's own layers out, so x LegendaryBoost restates the intent at every point and never stacks.
        registry.Alter(stage =>
        {
            var weights = stage.LootRules.RarityWeights;
            weights.Legendary = weights.Legendary * settings.LegendaryBoost;
            foreach (var table in stage.RandomLoot.Select("game:labels_*"))  // enemies and generic containers
                if (table.Rarity.Legendary.Mode == RandomLootMode.Set)     // the elite, boss and chest tables with their own odds
                    table.Rarity.Legendary.Weight = table.Rarity.Legendary.Weight * settings.LegendaryBoost;
        });
        // A Final helper is explicit. Ordinary assignments target Alter and are ignored in Add/Final.
        // Do not retain context, entries or lists: their operations expire when this callback returns.
    }
}
