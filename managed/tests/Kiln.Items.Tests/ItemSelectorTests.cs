// SPDX-License-Identifier: MIT
// ItemSelector (1.0): the select of a registry edit as a value of its own, in JSON and C#, and the items it names. The registry
// is a stand-in that knows ids and has, as kiln.registry's select does; where is compared here (ItemSelectors.Holds).
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Kiln;

[Collection("game names")]
public sealed class ItemSelectorTests : IDisposable
{
    private const uint Logs = 1, Sword = 2, Berry = 3, Jam = 4, Frost = 5;

    private sealed class Registry : RegistryReads.IBackend
    {
        public readonly Dictionary<string, JsonObject> Items = new()
        {
            ["game:material_t1_wood_logs"] = new() { ["category"] = "materials", ["maxStack"] = 100 },
            ["game:weapon_t1_1h_sword_01"] = new() { ["category"] = "equipment", ["maxStack"] = 1, ["magic"] = false },
            ["game:food_t1_berry"] = new() { ["category"] = "food", ["maxStack"] = 50 },
            ["my-mod:jam"] = new() { ["category"] = "food", ["maxStack"] = 20 },
        };
        public int Rc;
        public bool Status(out uint phase, out ulong generation, out uint edits)
        {
            (phase, generation, edits) = (4, 1, 0);
            return true;
        }
        public int Report(out string json) { json = "{}"; return 0; }
        public int Read(string view, string id, string field, out string text) { text = ""; return 3; }
        public int Select(string view, string selector, out string text) { text = ""; return 3; }
        public int SelectResolved(string registry, string selectorJson, out string text)
        {
            text = "still preparing";
            if (Rc != 0) return Rc;
            Assert.Equal("items", registry);
            var node = JsonNode.Parse(selectorJson)!;
            Assert.Null((node as JsonObject)?["where"]);  // kiln.registry's select refuses it
            var glob = node is JsonObject o ? (string)o["id"]! : (string)node!;
            var has = (node as JsonObject)?["has"]?.AsArray().Select(x => (string)x!).ToArray() ?? [];
            var pattern = "^" + Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            text = JsonSerializer.Serialize(Items.Keys.Where(k => Regex.IsMatch(k, pattern) && has.All(h => h == "weapon" && k.Contains("weapon"))));
            return 0;
        }
        public int ReadMany(string view, string request, out string text)
        {
            var r = JsonNode.Parse(request)!;
            var fields = r["fields"]!.AsArray().Select(x => (string)x!).ToArray();
            var refused = new JsonObject();
            for (var k = 0; k < fields.Length; k++)
                if (fields[k] is not ("category" or "maxStack" or "magic")) refused[k.ToString()] = "no such field";
            var rows = new JsonArray();
            foreach (var id in r["ids"]!.AsArray().Select(x => (string)x!))
            {
                var e = Items[id];
                var none = new JsonArray();
                for (var k = 0; k < fields.Length; k++) if (e[fields[k]] is null) none.Add(k);
                var row = new JsonObject { ["id"] = id, ["values"] = new JsonArray([.. fields.Select(f => e[f]?.DeepClone())]) };
                if (none.Count > 0) row["refused"] = none;
                rows.Add(row);
            }
            var answer = new JsonObject { ["view"] = view, ["fields"] = new JsonArray([.. fields.Select(f => (JsonNode)f)]), ["entries"] = rows };
            if (refused.Count > 0) answer["refused"] = refused;
            text = answer.ToJsonString();
            return 0;
        }
    }

    private readonly Registry _registry = new();

    public ItemSelectorTests()
    {
        RegistryReads.Override = _registry;
        ItemRegistryNames.ResetForTests();
        ItemRegistryNames.ListOverride = () =>
        [
            Info(Logs, "Material_T1_Wood_Logs"), Info(Sword, "Weapon_T1_1H_Sword_01"), Info(Berry, "Food_T1_Berry"), Info(Jam, "my-mod.jam"),
        ];
    }

    public void Dispose()
    {
        RegistryReads.Override = null;
        ItemRegistryNames.ResetForTests();
    }

    private static ItemInfo Info(uint id, string name) => new(new ItemId(id), name, null, 100, ItemCategory.Materials, ItemRarity.Common, false, 1, 1, 0, 0, Guid.Empty);

    private static uint[] Of(ItemSelector s)
    {
        var r = ItemSelectors.Resolve(s);
        Assert.True(r.Ready, string.Join("; ", r.Problems));
        return r.Items;
    }

    [Fact]
    public void Ids_globs_lists_and_a_mods_block_item_are_found()
    {
        Assert.Equal([Logs], Of("game:material_t1_wood_logs"));
        Assert.Equal([Logs], Of("Material_T1_Wood_Logs"));  // the old debug name
        Assert.Equal([Logs, Sword], Of(new[] { "game:material_*", "game:weapon_*" }));
        Assert.Equal([Jam], Of("my-mod:*"));
        Assert.Equal([Logs, Sword, Berry, Jam], Of(ItemSelector.All));
        Assert.Equal([Sword, Frost], Of(ItemSelector.OfItems(new ItemId(Frost), new ItemId(Sword))));  // also one no list has
    }

    [Fact]
    public void Where_and_has_choose_by_the_registry_s_values()
    {
        Assert.Equal([Berry, Jam], Of(ItemSelector.Where("category", "food")));
        Assert.Equal([Jam], Of(ItemSelector.Where("category", "Food", "my-mod:*")));
        Assert.Equal([Logs, Berry], Of(ItemSelector.Where("maxStack", ">=50")));
        Assert.Equal([Sword], Of(ItemSelector.Where("magic", false)));  // the others have no such value
        Assert.Equal([Sword], Of(ItemSelector.Where(null, has: ["weapon"])));
        Assert.Equal([Logs, Berry, Jam], Of(ItemSelector.Where("category", "food").Or("game:material_*")));
    }

    [Theory]
    [InlineData("5", "5", true)]
    [InlineData("5", "\">4\"", true)]
    [InlineData("5", "\"<=4\"", false)]
    [InlineData("5", "\"!=5\"", false)]
    [InlineData("5", "\"==5\"", true)]
    [InlineData("5", "\"five\"", false)]
    [InlineData("\"Ring\"", "\"ring\"", true)]
    [InlineData("\"Ring\"", "\"!=ring\"", false)]
    [InlineData("\"Ring\"", "\"!=head\"", true)]
    [InlineData("\"Ring\"", "\">=1\"", false)]
    [InlineData("true", "true", true)]
    [InlineData("true", "\"true\"", false)]
    [InlineData("null", "\"!=ring\"", true)]
    [InlineData("[1]", "1", false)]
    public void A_condition_means_what_it_means_in_a_registry_edit(string value, string condition, bool holds) =>
        Assert.Equal(holds, ItemSelectors.Holds(JsonDocument.Parse(value).RootElement, JsonNode.Parse(condition)!));

    [Fact]
    public void What_names_nothing_is_said_and_a_registry_that_is_not_ready_is_asked_again()
    {
        var r = ItemSelectors.Resolve("game:no_such_thing");
        Assert.True(r.Ready);
        Assert.Empty(r.Items);
        Assert.Contains("game:no_such_thing", Assert.Single(r.Problems));
        r = ItemSelectors.Resolve(ItemSelector.Where("colour", "red"));
        Assert.True(r.Ready);
        Assert.Contains("no such field", Assert.Single(r.Problems));
        _registry.Rc = 3;
        r = ItemSelectors.Resolve("game:material_*");
        Assert.False(r.Ready);
        Assert.Contains("still preparing", Assert.Single(r.Problems));
        Assert.Equal([Sword], Of(ItemSelector.OfItems(new ItemId(Sword))));  // needs no registry
    }

    [Theory]
    [InlineData("\"game:weapon_*\"", "\"game:weapon_*\"")]
    [InlineData("\"Weapon_T1_*\"", "\"game:weapon_t1_*\"")]
    [InlineData("\"*\"", "\"*\"")]
    [InlineData("[\"my-mod:a\", \"my-mod:b\", \"my-mod:a\"]", "[\"my-mod:a\",\"my-mod:b\"]")]
    [InlineData("{\"id\": \"my-mod:a\"}", "\"my-mod:a\"")]
    [InlineData("{\"where\": {\"maxStack\": \">=5\", \"category\": \"food\"}}", "{\"id\":\"*\",\"where\":{\"category\":\"food\",\"maxStack\":\">=5\"}}")]
    [InlineData("{\"has\": [\"weapon\"], \"hasNot\": []}", "{\"id\":\"*\",\"has\":[\"weapon\"]}")]
    [InlineData("[]", "[]")]
    public void The_json_reads_back_the_same(string json, string written)
    {
        var s = ItemSelector.Parse(json);
        Assert.Equal(written, s.ToJson());
        Assert.Equal(s, ItemSelector.Parse(s.ToJson()));
        Assert.Equal(s.GetHashCode(), ItemSelector.Parse(s.ToJson()).GetHashCode());
        Assert.Equal(written, JsonSerializer.Serialize(JsonSerializer.Deserialize<ItemSelector>(json)));
    }

    [Fact]
    public void Json_and_code_say_the_same()
    {
        Assert.Equal(ItemSelector.Parse("{\"id\": \"game:*\", \"where\": {\"category\": \"food\"}}"), ItemSelector.Where("category", "food", "game:*"));
        Assert.Equal(ItemSelector.Parse("[\"a:b\", {\"where\": {\"maxStack\": 5}}]"), ItemSelector.Of("a:b").Or(ItemSelector.Where("maxStack", 5)));
        Assert.True(ItemSelector.Of("a:b") != ItemSelector.All);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("{\"ids\": \"a:b\"}")]
    [InlineData("{\"id\": 5}")]
    [InlineData("{\"where\": {\"maxStack\": [5]}}")]
    [InlineData("{\"where\": {\"a[0]\": 5}}")]
    [InlineData("{\"has\": \"weapon\"}")]
    [InlineData("[[\"a:b\"]]")]
    [InlineData("nonsense")]
    public void What_is_no_selector_is_refused_with_words(string json) =>
        Assert.True(Assert.Throws<FormatException>(() => ItemSelector.Parse(json)).Message.Length > 10);
}
