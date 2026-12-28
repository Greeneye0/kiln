// SPDX-License-Identifier: MIT
// dev.32 round 3, lane G6 (the Gate): mod-made entries through the registry, on a dedicated lab server (no game client).
//  - GameStart: entry add (AddLike) for items, recipes, loot, creatures, impacts, buffs, perks, abilities, skills and stations,
//    each lowered into its own back-end (kiln.content, kiln.gamedata clones, kiln.skills, a workshop of the mod's own);
//  - in the running world: each is defined and registered, reads its own values through the registry, the creature is spawned
//    by its GUID, the skill node is in the tree the world built, the item drops as random loot;
//  - an older block's clone (the Frostbolt sample's Chilled status, when it is installed) is a registry entry of its mod, its own
//    values unchanged, and a live registry edit of it applies and reverts.
#pragma warning disable KILNX001
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registry;

namespace RegistryEntriesG6Test;

public sealed class RegistryEntriesG6TestMod : Mod
{
    private const string M = "registry-entries-g6-test";
    private const string Logs = M + ":logs", Planks = M + ":planks", Wolf = M + ":frost_vukah", Bolt = M + ":bolt", Chill = M + ":chill",
        Venom = M + ":venom", Throw = M + ":throw", Ward = M + ":ward", BenchItem = M + ":bench_item", Bench = M + ":bench",
        BenchRecipe = M + ":bench_recipe";
    private const string Wood = "game:material_t1_wood_logs", Vukah = "game:enemy_vukah_melee", Fireball = "game:projectile_player_staff_fireball_1",
        FrostSlow = "game:buff_5f5d2f5c", PoisonPerk = "game:perk_ondamage_dealt_debuff_poisoned_t2", MageInt = "game:skill_cfa5985b",
        Workbench = "game:craftingstation_workbench";
    // the block (mods/samples/FrostboltBlock, an older front-end): its status is a kiln.gamedata buff clone named "<mod>.<block>"
    private const string BlockMod = "frostbolt-block", BlockStatus = BlockMod + ":chilled";
    // the lab world's spot the other spawn tests use (registry-entries-test, blocks-loot-test)
    private static readonly WorldPosition LabSpot = new(3855.8, 834.5, 1399.8);
    private string _ability = "";
    private bool _ran;
    private int _pass, _fail, _loadedTicks;

    private void Check(bool ok, string message)
    {
        if (ok) ++_pass; else ++_fail;
        Log.Info($"{M}: {(ok ? "PASS" : "FAIL")} {message}");
    }

    public override void OnRegistry(RegistryContext context)
    {
        var registry = DataRegistry.For(context);
        registry.Add(view =>
        {
            view.Items.AddLike(new(Logs), new(Wood), item => item.MaxStack = 77);
            view.Loot.AddLike(new(Logs), new(Wood), loot => { loot.Stack.Min = 2; loot.Stack.Max = 4; });
            var recipe = view.Recipes.Select("game:*")[0].Id;
            view.Recipes.AddLike(new(Planks), recipe, r =>
            {
                r.Inputs.Clear(); var i = r.Inputs.AppendNew(); i.Item = new(Wood); i.Count = 1;
                r.Outputs.Clear(); var o = r.Outputs.AppendNew(); o.Item = new(Logs); o.Count = 2;
            });
            view.Creatures.AddLike(new(Wolf), new(Vukah), c => c.Level = 12);
            view.Impacts.AddLike(new(Bolt), new(Fireball), i => i.Lifetime = TimeSpan.FromSeconds(4));
            view.Buffs.AddLike(new(Chill), new(FrostSlow), b => b.Duration = TimeSpan.FromSeconds(12));
            view.Perks.AddLike(new(Venom), new(PoisonPerk), _ => { });
            _ability = view.Abilities.Select("game:*")[0].Id.Value!;
            view.Abilities.AddLike(new(Throw), new(_ability), _ => { });
            view.Skills.AddLike(new(Ward), new(MageInt), [new(MageInt)], s => s.Cost = 3);
            view.Items.AddLike(new(BenchItem), new(Workbench), _ => { });
            view.Stations.AddLike(new(Bench), new(Workbench), new RegistryId(BenchItem), _ => { });
            view.Recipes.AddLike(new(BenchRecipe), recipe, new RegistryId(Bench), r =>
            {
                r.Inputs.Clear(); var i = r.Inputs.AppendNew(); i.Item = new(Wood); i.Count = 3;
                r.Outputs.Clear(); var o = r.Outputs.AppendNew(); o.Item = new(Logs); o.Count = 1;
            });
        });
    }

    public override void OnLoad()
    {
        Context.Tick.Pre += (in TickInfo tick) =>
        {
            if (_ran || !Content.Ready || !Saves.WorldDataReady || Saves.Status?.State != "running") return;
            if (++_loadedTicks < 150) return;  // past the world's tree load and its first registry report
            _ran = true;
            try { Run(); }
            catch (Exception e) { Check(false, e.ToString()); Done(); return; }
            _ = Spawned();
        };
    }

    private void Done() => Log.Info($"{M}: DONE pass={_pass} fail={_fail}");

    private static T Read<T>(Func<RegistryStage, T> read)
    {
        T value = default!;
        DataRegistry.Read(view => value = read(view));
        return value;
    }

    private void Run()
    {
        // kiln.content's definitions: the items and recipes, the added item carrying its loot entry, the recipe at the mod's workshop
        var defs = NewContent.Definitions().Where(d => d.DefinitionJson is not null)
            .Select(d => (Definition: d, Body: JsonNode.Parse(d.DefinitionJson!)!))
            .Where(d => d.Body["registryId"]?.GetValue<string>()?.StartsWith(M + ":", StringComparison.Ordinal) == true).ToArray();
        (ContentDefinition Definition, JsonNode Body)? Def(string id, ContentKind kind) =>
            defs.Where(d => d.Body["registryId"]!.GetValue<string>() == id && d.Definition.Kind == kind).Select(d => ((ContentDefinition, JsonNode)?)d).FirstOrDefault();
        var logs = Def(Logs, ContentKind.Items);
        Check(logs is { } l && l.Definition.Worlds.Contains("server") && l.Definition.Problem is null, $"items AddLike: {Logs} is registered in the server world ({logs?.Definition})");
        Check(logs is { } l2 && l2.Body["loot"]?["like"] is not null && l2.Body["loot"]?["stackSizeMax"]?.GetValue<double>() == 4,
            $"loot AddLike: the item's own random-loot entry, like {Wood}, stacks 2..4 ({logs?.Body["loot"]?.ToJsonString()})");
        Check(Def(Planks, ContentKind.Recipes) is { } p && p.Definition.Worlds.Contains("server"), $"recipes AddLike: {Planks} is registered");
        var benchRecipe = Def(BenchRecipe, ContentKind.Recipes);
        Check(benchRecipe is { } b && b.Definition.Worlds.Contains("server") && b.Body["station"]?.GetValue<string>()?.StartsWith("workshop:", StringComparison.Ordinal) == true &&
              b.Body["stationItem"] is not null,
            $"stations AddLike: {BenchRecipe} is registered at the mod's own workshop ({benchRecipe?.Body["station"]}, {benchRecipe?.Definition})");
        // review-gate-g6 F1: what a player places is the mod's own station: the station's item places a template of its own (a copy
        // of what the workbench's item places) that runs and shows the workshop the recipes at the station are crafted at
        var placed = Content.GameDataDefinitions().FirstOrDefault(d => d.Name == Bench.Replace(':', '.') + ".station");
        Check(placed is { State: "registered" }, $"stations AddLike: the station's own placed template is registered ({placed?.State} {placed?.Error} base {placed?.Base})");
        var benchItem = Def(BenchItem, ContentKind.Items);
        var placedRef = benchItem is { } bi ? Content.Items.Get(bi.Definition.Id)?.GetRef("equipment.placedEntity") : null;
        Check(placed is { } pt && placedRef == pt.Guid, $"the station's item places that template ({placedRef}, template {placed?.Guid})");
        var recipeWorkshop = benchRecipe is { } br ? Content.Recipes.Get(br.Definition.Id)?.GetNumber("workshopId") : null;
        var template = placed is { } pt2 ? Content.Templates.Get(pt2.Guid) : null;
        double? crafting = template?.GetNumber("Crafting.workshopId"), shows = template?.GetNumber("CraftingInteraction.workshopId");
        Check(recipeWorkshop is { } w && crafting == w && shows == w,
            $"the placed station runs and shows the workshop its recipes are crafted at (recipe {recipeWorkshop}, Crafting {crafting}, CraftingInteraction {shows})");
        Check(benchRecipe is { } br2 && br2.Body["menu"]?.GetValue<string>() is { Length: > 2 }, $"the recipe at the station is listed in its like station's menu ({benchRecipe?.Body["menu"]})");
        Check(Read(v => v.Items[Logs].MaxStack) == 77, "the added item reads its own value through the registry");
        // kiln.gamedata's clones: registered in this world, under "<mod>.<name>"
        var clones = Content.GameDataDefinitions();
        GameDataDefinition? Clone(string id) => clones.FirstOrDefault(d => d.Name == id.Replace(':', '.'));
        foreach (var id in new[] { Wolf, Bolt, Chill, Venom, Throw })
        {
            var c = Clone(id);
            Check(c is { State: "registered" }, $"{id}: a kiln.gamedata clone of its like, registered ({c?.Section} {c?.State} {c?.Error} base {c?.Base})");
        }
        Check(Read(v => v.Creatures[Wolf].Level) == 12, "creatures AddLike: the clone reads its own level through the registry (the live back-end found it by its GUID)");
        Check(Read(v => v.Buffs[Chill].Duration) == TimeSpan.FromSeconds(12), "buffs AddLike: the clone's duration");
        Check(Read(v => v.Impacts[Bolt].Lifetime) == TimeSpan.FromSeconds(4), "impacts AddLike: the clone's lifetime");
        Check(Content.Templates.Get(Clone(Wolf)?.Guid ?? Guid.Empty) is { IsClone: true }, "the creature is in the world's templates section, a clone");
        // kiln.skills: the node is in the tree the world built, its cost the registry's
        var node = GameTree.Definitions.FirstOrDefault(n => n.Name == Ward.Replace(':', '.'));
        Check(node is { State: "in-tree" } n && n.Index >= 0, $"skills AddLike: the node is in the tree the world built ({node})");
        Check(Read(v => v.Skills[Ward].Cost) == 3, "the node's cost through the registry");
        Check(node is { } owned && owned.Owner == M, $"review-gate-g6 F2: the node is its mod's in kiln.skills (owner '{node?.Owner}')");
        // an older block's clone: a registry entry of its mod, its own values, edited and reverted through the live back-end
        if (Clone(BlockStatus) is { } block)
        {
            Check(block.State == "registered", $"the block's status clone is registered as before ({block.State}, guid {block.Guid}, base {block.Base})");
            var before = Read(v => v.Buffs[BlockStatus].Duration);
            Check(before == TimeSpan.FromSeconds(8), $"the block's clone reads its own duration (8 s, the block's seconds) through the registry: {before}");
            var change = DataRegistry.Change(v => v.Buffs[BlockStatus].Duration = TimeSpan.FromSeconds(9));
            Check(change.Result.Ok && Read(v => v.Buffs[BlockStatus].Duration) == TimeSpan.FromSeconds(9), $"a live registry edit of the adopted clone applies ({change.Result.Outcome})");
            Check(change.Revert().Ok && Read(v => v.Buffs[BlockStatus].Duration) == TimeSpan.FromSeconds(8), "and reverts to the clone's own value");
            Check(Content.Buffs.Get(block.Guid)?.GetNumber("defaultLifeTime") == 8, "the clone's record holds the block's value unchanged");
        }
        else Log.Info($"{M}: SKIP the Frostbolt block sample is not installed: no older block clone to check");
    }

    private async Task Spawned()
    {
        try
        {
            for (var i = 0; i < 25 * 60 && !Spawn.WorldRunning; i++) await Context.Scheduler.NextTick();
            var wolf = Content.GameDataDefinitions().FirstOrDefault(d => d.Name == Wolf.Replace(':', '.'));
            if (wolf is null) { Check(false, "no creature clone to spawn"); return; }
            var e = await Spawn.Entity(wolf.Guid, LabSpot, 0, new SpawnOptions { Tag = M, Flags = SpawnFlags.Transient });
            Check(Spawn.Exists(e), $"the added creature spawns in the world by its GUID ({Spawn.Inspect(e)})");
            Spawn.Destroy(e);
        }
        catch (Exception x) { Check(false, "spawn: " + x.Message); }
        finally { Done(); }
    }
}
