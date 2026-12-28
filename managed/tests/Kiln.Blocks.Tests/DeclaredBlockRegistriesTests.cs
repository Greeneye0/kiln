// SPDX-License-Identifier: MIT
// kiln:rarityRolls and kiln:lootTables (Items/DeclaredBlockRegistries.cs; lane G13): the blocks are the registries' base, the
// registry's resolved values come back into the rules and the plans; values a block's checks refuse keep the block's.
using System.Text.Json.Nodes;
using Kiln.Registry;
using Xunit;

namespace Kiln.BlockTests;

[Collection("declared registries")]
public sealed class DeclaredBlockRegistriesTests : IDisposable
{
    private sealed class Fake : DeclaredNative.IBackend
    {
        public readonly Dictionary<string, string> Given = new(StringComparer.Ordinal);
        public readonly Dictionary<string, JsonObject> Resolved = new(StringComparer.Ordinal);
        public Action<string, string>? Watch;
        public (int Rc, string Text) Declare(ulong owner, string schema) => (0, "{\"ok\":true}");
        public (int Rc, string Text) Entries(ulong owner, string registry, string entries) { Given[registry] = entries; return (0, "{\"ok\":true}"); }
        public (int Rc, string Text) Resolved_(string registry) => Resolved.TryGetValue(registry, out var e)
            ? (0, new JsonObject { ["registry"] = registry, ["generation"] = 3, ["staged"] = true, ["entries"] = e.DeepClone() }.ToJsonString()) : (2, "");
        (int Rc, string Text) DeclaredNative.IBackend.Resolved(string registry) => Resolved_(registry);
        public (int Rc, ulong Handle, string Text) Change(ulong owner, string ir) => (3, 0, "{}");
        public int Revert(ulong owner, ulong handle) => 2;
        public bool SubscribeAll(Action<string, string> fn) { Watch = fn; return true; }
        public (int Rc, string Text) List() => (0, "{\"declared\":[]}");
    }

    private readonly Fake _fake = new();
    public DeclaredBlockRegistriesTests()
    {
        DeclaredNative.TestBackend = _fake;
        RarityRollRegistry.ResetForTests();
        LootTableRegistry.ResetForTests();
    }
    public void Dispose()
    {
        DeclaredNative.TestBackend = null;
        RarityRollRegistry.ResetForTests();
        LootTableRegistry.ResetForTests();
    }

    private static RarityRollRuntime.Def Rule(string id, double legendary) => new(id, id.Split(':')[0], id.Split(':')[1], 1, null!,
        new RarityRollBlock { Items = ["Weapon_*"], Weights = new Dictionary<Rarity, double> { [Rarity.Common] = 50, [Rarity.Legendary] = legendary } });

    [Fact]
    public void RarityRulesAreTheBaseAndTheResolvedWeightsComeBack()
    {
        var defs = new[] { Rule("ember:rolls", 1), Rule("other:rolls", 2) };
        var same = RarityRollRegistry.Apply(defs);
        Assert.Same(defs[0].Block, same[0].Block);  // nothing resolved yet: the blocks as they are
        var given = JsonNode.Parse(_fake.Given["kiln:rarityRolls"])!;
        Assert.Equal(1.0, given["ember:rolls"]!["weights"]!["legendary"]!.GetValue<double>());
        Assert.Equal(["craft", "loot"], given["ember:rolls"]!["sources"]!.AsArray().Select(x => x!.GetValue<string>()));
        // the registry resolves: a pack made ember's legendary x10; other's sources none (its block's checks refuse that: kept)
        _fake.Resolved["kiln:rarityRolls"] = new JsonObject
        {
            ["ember:rolls"] = new JsonObject { ["sources"] = new JsonArray("craft"), ["weights.common"] = 50.0, ["weights.legendary"] = 10.0 },
            ["other:rolls"] = new JsonObject { ["sources"] = new JsonArray(), ["weights.legendary"] = 99.0 },
        };
        DeclaredWatchers.Dispatch("kiln:rarityRolls", new JsonObject { ["registry"] = "kiln:rarityRolls", ["generation"] = 3, ["staged"] = true, ["entries"] = _fake.Resolved["kiln:rarityRolls"].DeepClone() }.ToJsonString());
        var now = RarityRollRegistry.Apply(defs);
        Assert.Equal(10.0, now[0].Block.Weights[Rarity.Legendary]);
        Assert.Equal(ItemSource.Craft, now[0].Block.Sources);
        Assert.Same(defs[1].Block, now[1].Block);
        Assert.True(RarityRollRegistry.Changes > 0);
    }

    [Fact]
    public void ALootTablesRollsUseTheRegistrysPlan()
    {
        var plan = new LootPlan { Label = "ember:cache", Rolls = 1, Pick = LootPick.Each, Entries = [new("Material_T1_Wood_Logs", 2, 2, 1, 1), new("ember.shard", 1, 1, 0.5, 1)] };
        LootTableRegistry.Register("ember", "cache", plan);
        var given = JsonNode.Parse(_fake.Given["kiln:lootTables"])!["ember:cache"]!;
        Assert.Equal("game:material_t1_wood_logs", given["entries"]![0]!["item"]!.GetValue<string>());
        Assert.Equal("ember:shard", given["entries"]![1]!["item"]!.GetValue<string>());
        Assert.Same(plan, LootTableRegistry.Override(plan));
        var entries = new JsonArray(
            new JsonObject { ["item"] = "game:material_t1_wood_logs", ["countMin"] = 3, ["countMax"] = 3, ["chance"] = 1.0, ["weight"] = 1.0 },
            new JsonObject { ["item"] = "ember:shard", ["countMin"] = 5, ["countMax"] = 1, ["chance"] = 1.0, ["weight"] = 1.0 });  // max < min: kept
        DeclaredWatchers.Dispatch("kiln:lootTables", new JsonObject { ["registry"] = "kiln:lootTables", ["generation"] = 4, ["staged"] = true,
            ["entries"] = new JsonObject { ["ember:cache"] = new JsonObject { ["rolls"] = 5, ["pick"] = "each", ["entries"] = entries } } }.ToJsonString());
        var o = LootTableRegistry.Override(plan);
        Assert.NotSame(plan, o);
        Assert.Equal(5, o.Rolls);
        Assert.Equal((3, 3), (o.Entries[0].Min, o.Entries[0].Max));
        Assert.Equal(plan.Entries[1], o.Entries[1]);
        var stacks = plan.Roll(new Random(1));  // a roll of the block's plan rolls the registry's
        Assert.Equal(15, stacks.Single(s => s.Item == "Material_T1_Wood_Logs").Count);
        LootTableRegistry.Forget("ember");
        Assert.Equal("{}", _fake.Given["kiln:lootTables"]);
    }

    // review-gate-g13 R13: kiln:lootTables' stacks are a list a pack may append to or remove from (ops "list"); the plan took
    // the resolved list's numbers by index, so a removed stack handed its numbers to the next one. A list whose items are not
    // the block's, place by place, keeps the block's stacks (rolls and pick still apply), and kiln.log says so.
    [Fact]
    public void AStacksListThatNoLongerMatchesTheBlockKeepsTheBlocksStacks()
    {
        var plan = new LootPlan { Label = "ember:cache", Rolls = 1, Pick = LootPick.Each, Entries = [new("Material_T1_Wood_Logs", 2, 2, 1, 1), new("ember.shard", 1, 1, 0.5, 1)] };
        LootTableRegistry.Register("ember", "cache", plan);
        // a pack removed the logs' stack: the list holds the shard alone, with the pack's numbers
        var entries = new JsonArray(new JsonObject { ["item"] = "ember:shard", ["countMin"] = 7, ["countMax"] = 9, ["chance"] = 1.0, ["weight"] = 1.0 });
        DeclaredWatchers.Dispatch("kiln:lootTables", new JsonObject { ["registry"] = "kiln:lootTables", ["generation"] = 5, ["staged"] = true,
            ["entries"] = new JsonObject { ["ember:cache"] = new JsonObject { ["rolls"] = 2, ["pick"] = "each", ["entries"] = entries } } }.ToJsonString());
        var o = LootTableRegistry.Override(plan);
        Assert.Equal(2, o.Rolls);
        Assert.Equal(plan.Entries, o.Entries);  // the logs keep 2..2, never the shard's 7..9
    }
}
