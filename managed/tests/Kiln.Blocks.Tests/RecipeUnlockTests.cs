// SPDX-License-Identifier: MIT
// A recipe's "unlock": "knowledge:<name>" lowers to the requirement the game's own recipes have, on a knowledge the mod's quests/*.json declares.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class RecipeUnlockTests : IDisposable
{
    private const string Mod = "unlock-test";
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-unlock-").FullName;
    // commits are kept here: no Kiln core in a test process
    private readonly Lowered.ILoweredSink? _previous = Lowered._sinkOverride;
    private readonly KeptSink _sink = new();

    public RecipeUnlockTests()
    {
        Lowered._sinkOverride = _sink;
        Directory.CreateDirectory(Path.Combine(_root, "quests"));
        File.WriteAllText(Path.Combine(_root, "quests", "stable.json"), """
            {
              // as War Horse declares one
              "knowledge": {
                "horn_made": {},
                "horses_tamed": { "type": "counter", "scope": "world" },
                "marks": { "type": "flags" }
              },
            }
            """);
    }

    public void Dispose()
    {
        Lowered._sinkOverride = _previous;
        Directory.Delete(_root, true);
    }

    private sealed class KeptSink : Lowered.ILoweredSink
    {
        public readonly List<RecipeDefinition> Recipes = [];
        public void Program(ulong owner, Guid guid, byte[] blob) { }
        public void Clone(ulong owner, string section, JsonObject def) { }
        public void Item(ulong owner, ItemDefinition d) { }
        public void Recipe(ulong owner, RecipeDefinition d) => Recipes.Add(d);
    }

    /// <summary>The recipe as kiln.content is sent it.</summary>
    private JsonObject Lower(string? unlock, string clients = "mod")
    {
        var mod = new ModBlocks(Mod, 1) { ManifestClients = clients, BootDirectory = _root };
        var block = new RecipeBlock { Output = "Material_T1_Wood_Logs", Needs = { ["Material_T1_Twigs"] = 1 }, Unlock = unlock };
        Compiler.Lower(mod, "logs", block).Low.CommitRegistrations();
        return NewContent.ToJson(_sink.Recipes[^1]);
    }

    private static void Asks(JsonObject recipe, uint id, int value, string compare, string type, bool players)
    {
        var f = recipe["fields"]!.AsObject();
        Assert.Equal(id, f["knowledgeRequirement.knowledgeOrQueryId"]!.GetValue<long>());
        Assert.Equal(value, f["knowledgeRequirement.compareValue"]!.GetValue<long>());
        Assert.Equal(compare, f["knowledgeRequirement.compareOperator"]!.GetValue<string>());
        Assert.Equal(type, f["knowledgeRequirement.type"]!.GetValue<string>());
        Assert.Equal(players, f["knowledgeRequirement.isExplicitPlayerKnowledgeQuery"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("always")]
    public void Without_a_knowledge_the_recipe_is_as_before(string? unlock) => Assert.Null(Lower(unlock)["fields"]);

    [Fact]
    public void A_declared_knowledge_becomes_the_requirement_the_games_recipes_have() =>
        Asks(Lower("knowledge:horn_made"), NativeIds.Knowledge(Mod, "horn_made"), 1, "Equals", "SimpleBool", players: true);

    [Fact]
    public void A_counter_of_the_world_is_asked_as_a_count_of_the_worlds_own() =>
        Asks(Lower("knowledge:horses_tamed"), NativeIds.Knowledge(Mod, "horses_tamed"), 0, "GreaterThan", "SimpleCount", players: false);

    [Fact]
    public void Another_mods_knowledge_is_named_with_its_id() =>
        Asks(Lower("knowledge:other-mod:met"), NativeIds.Knowledge("other-mod", "met"), 1, "Equals", "SimpleBool", players: true);

    [Theory]
    [InlineData("mods")]
    [InlineData("knowledge:")]
    [InlineData("horn_made")]
    [InlineData("knowledge:marks")]
    public void Anything_else_is_refused_by_field(string unlock)
    {
        var e = Assert.Throws<BlockError>(() => Lower(unlock));
        Assert.Contains("unlock", e.Message);
    }

    [Fact]
    public void Players_need_the_mod_for_it() => Assert.Throws<BlockError>(() => Lower("knowledge:horn_made", clients: "kiln"));
}
