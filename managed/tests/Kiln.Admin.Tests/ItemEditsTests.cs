// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031 // the registry schema is experimental
using System.Text.Json.Nodes;
using Kiln.TestKit;
using Xunit;
using Server = Kiln.Admin.Tests.GodReleaseScenarios.Server;

namespace Kiln.Admin.Tests;

/// <summary>Kiln.Admin's kept registry edits (item_edits_*, progression_rules_*): checked against the registry schema,
/// kept in registry-edits.json, written as a data pack the registry stage reads at every start, read again at load. The
/// kit has no live registry, so the "now" part answers that it waits for the next start.</summary>
public sealed class ItemEditsTests
{
    [Fact]
    public void Item_edits_are_checked_kept_and_written_as_a_start_time_pack() =>
        GodReleaseTests.RunIsolated(nameof(ItemEditsScenarios.KeptAndPacked), typeof(ItemEditsScenarios));

    [Fact]
    public void Bad_item_edits_are_refused_and_change_nothing() =>
        GodReleaseTests.RunIsolated(nameof(ItemEditsScenarios.Refused), typeof(ItemEditsScenarios));

    [Fact]
    public void Progression_rules_keep_the_level_cap_for_the_next_start_and_apply_the_skill_cost_now() =>
        GodReleaseTests.RunIsolated(nameof(ItemEditsScenarios.Progression), typeof(ItemEditsScenarios));

    // the lab's first live edit (maxStack 777) failed here: "A value of type 'System.Int64' cannot be converted to a 'System.Double'"
    [Fact]
    public void A_kept_value_converts_to_the_typed_property_whether_it_was_set_or_read_back()
    {
        var stack = Kiln.Registry.RegistrySchema.Find("items.maxStack")!;
        Assert.Equal(777, Ops.ClrValue(typeof(int), stack, System.Text.Json.Nodes.JsonValue.Create(777L)));
        Assert.Equal(777, Ops.ClrValue(typeof(int), stack, JsonNode.Parse("777")));
        Assert.Equal(2.5f, Ops.ClrValue(typeof(float), stack, System.Text.Json.Nodes.JsonValue.Create(2.5)));
        Assert.Equal(1.5, Ops.ClrValue(typeof(double), stack, JsonNode.Parse("1.5")));
        Assert.Equal(TimeSpan.FromSeconds(30), Ops.ClrValue(typeof(TimeSpan), stack, System.Text.Json.Nodes.JsonValue.Create(30L)));
        var rarity = Kiln.Registry.RegistrySchema.Find("items.rarity")!;
        Assert.Equal(Kiln.Registry.RegistryRarity.Rare, Ops.ClrValue(typeof(Kiln.Registry.RegistryRarity), rarity, System.Text.Json.Nodes.JsonValue.Create("rare")));
    }

    [Fact]
    public void An_edit_or_rule_that_cannot_be_saved_fails_and_changes_nothing() =>
        GodReleaseTests.RunIsolated(nameof(ItemEditsScenarios.Unsaved), typeof(ItemEditsScenarios));

    [Fact]
    public void Kept_edits_are_read_again_at_load_and_the_pack_is_written_again_when_it_is_gone() =>
        GodReleaseTests.RunIsolated(nameof(ItemEditsScenarios.ReadAtLoad), typeof(ItemEditsScenarios));
}

public static class ItemEditsScenarios
{
    private const string Logs = "game:material_t1_wood_logs";

    private static string? Pack(Server s) =>
        Directory.EnumerateFiles(s.K.ModsDirectory, "registry-edits.json", SearchOption.AllDirectories).FirstOrDefault();

    private static JsonObject PackJson(Server s)
    {
        var text = File.ReadAllText(Pack(s)!);
        return (JsonObject)JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions
        {
            CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        })!;
    }

    public static void KeptAndPacked()
    {
        using var s = new Server();
        Assert.Null(Pack(s));  // no edits: no pack, and the registry start stays lazy
        var fields = s.Kap.Call("item_edit_fields", new JsonObject(), () => s.K.Step())["data"]!.AsArray();
        var stack = Assert.Single(fields, f => f!["field"]!.GetValue<string>() == "maxStack")!;
        Assert.Equal("worldLoad", stack["applies"]!.GetValue<string>());
        Assert.Contains(fields, f => f!["field"]!.GetValue<string>() == "damage.cut" && f["applies"]!.GetValue<string>() == "now");
        Assert.Contains(fields, f => f!["field"]!.GetValue<string>() == "rarity" && f["values"] is JsonArray);
        Assert.DoesNotContain(fields, f => f!["field"]!.GetValue<string>() is "perks" or "hasDamage");  // a list, read-only

        var r = s.Ok("item_edits_set", new JsonObject { ["item"] = Logs, ["field"] = "maxStack", ["value"] = 500 });
        Assert.Equal("worldLoad", r["applies"]!.GetValue<string>());
        Assert.False(r["live"]!["applied"]!.GetValue<bool>());  // no live registry in the kit: at the next start
        s.Ok("item_edits_set", new JsonObject { ["item"] = Logs, ["field"] = "rarity", ["value"] = "LEGENDARY" });
        s.Ok("item_edits_set", new JsonObject { ["item"] = Logs, ["field"] = "maxStack", ["value"] = 999 });  // replaces
        var list = s.Kap.Call("item_edits_list", new JsonObject(), () => s.K.Step())["data"]!.AsArray();
        Assert.Equal(2, list.Count);
        Assert.Contains(list, e => e!["field"]!.GetValue<string>() == "maxStack" && e["value"]!.GetValue<long>() == 999);
        Assert.Contains(list, e => e!["field"]!.GetValue<string>() == "rarity" && e["value"]!.GetValue<string>() == "legendary");

        var kept = JsonNode.Parse(File.ReadAllText(Path.Combine(s.Data, "registry-edits.json")))!;
        Assert.Equal(1, kept["format"]!.GetValue<int>());
        Assert.Equal(2, kept["items"]!.AsArray().Count);
        var final = PackJson(s)["registry"]!["final"]!.AsArray();
        Assert.Contains(final, a => a!["registry"]!.GetValue<string>() == "items" && a["select"]!["id"]!.GetValue<string>() == Logs &&
                                    a["field"]!.GetValue<string>() == "maxStack" && a["op"]!.GetValue<long>() == 999);
        Assert.True(s.K.HasLog("kiln-admin: item edit game:material_t1_wood_logs maxStack = 999"), s.K.DumpLogs());

        s.Ok("item_edits_remove", new JsonObject { ["item"] = Logs, ["field"] = "maxStack" });
        s.Ok("item_edits_remove", new JsonObject { ["item"] = Logs, ["field"] = "rarity" });
        Assert.Null(Pack(s));  // the last edit gone: the pack goes too
        var again = s.Kap.Call("item_edits_remove", new JsonObject { ["item"] = Logs, ["field"] = "rarity" }, () => s.K.Step());
        Assert.False(again["ok"]!.GetValue<bool>());
    }

    // the kept file can't be written (a folder has the name of its temporary file): each op fails and nothing changed
    public static void Unsaved()
    {
        using var s = new Server();
        s.Ok("item_edits_set", new JsonObject { ["item"] = Logs, ["field"] = "maxStack", ["value"] = 500 });
        var tmp = Path.Combine(s.Data, ".registry-edits.json.tmp");
        Directory.CreateDirectory(tmp);
        foreach (var (op, args) in new (string, JsonObject)[]
        {
            ("item_edits_set", new() { ["item"] = Logs, ["field"] = "rarity", ["value"] = "rare" }),
            ("item_edits_set", new() { ["item"] = Logs, ["field"] = "maxStack", ["value"] = 600 }),
            ("item_edits_remove", new() { ["item"] = Logs, ["field"] = "maxStack" }),
            ("progression_rules_set", new() { ["levelCap"] = 50 }),
        })
        {
            var r = s.Kap.Call(op, args, () => s.K.Step());
            Assert.False(r["ok"]!.GetValue<bool>(), op + ": " + r.ToJsonString());
        }
        var list = s.Kap.Call("item_edits_list", new JsonObject(), () => s.K.Step())["data"]!.AsArray();
        var only = Assert.Single(list)!;
        Assert.Equal(("maxStack", 500L), (only["field"]!.GetValue<string>(), only["value"]!.GetValue<long>()));
        var rules = s.Kap.Call("progression_rules_get", new JsonObject(), () => s.K.Step())["data"]!;
        Assert.Null(rules["levelCap"]);
        Directory.Delete(tmp);
    }

    public static void Refused()
    {
        using var s = new Server();
        foreach (var (args, error) in new (JsonObject, string)[]
        {
            (new() { ["item"] = Logs, ["field"] = "nonsense", ["value"] = 1 }, "items has no field"),
            (new() { ["item"] = Logs, ["field"] = "perks", ["value"] = 1 }, "cannot be edited here"),
            (new() { ["item"] = Logs, ["field"] = "maxStack", ["value"] = 1.5 }, "whole number"),
            (new() { ["item"] = Logs, ["field"] = "maxStack", ["value"] = "lots" }, "must be a number"),
            (new() { ["item"] = Logs, ["field"] = "maxStack", ["value"] = -1 }, "at least"),
            (new() { ["item"] = Logs, ["field"] = "rarity", ["value"] = "mythic" }, "is one of"),
            (new() { ["item"] = Logs, ["field"] = "socket", ["value"] = 1 }, "true or false"),
            (new() { ["item"] = Logs, ["field"] = "maxStack", ["value"] = new JsonArray(1) }, "single value"),
            (new() { ["item"] = "bad id!", ["field"] = "maxStack", ["value"] = 1 }, "not a Kiln id"),
            (new() { ["field"] = "maxStack", ["value"] = 1 }, "item must be"),
        })
        {
            var r = s.Kap.Call("item_edits_set", args, () => s.K.Step());
            Assert.False(r["ok"]!.GetValue<bool>(), r.ToJsonString());
            Assert.Contains(error, r["error"]!.GetValue<string>());
        }
        Assert.Empty(s.Kap.Call("item_edits_list", new JsonObject(), () => s.K.Step())["data"]!.AsArray());
        Assert.False(File.Exists(Path.Combine(s.Data, "registry-edits.json")));
        Assert.Null(Pack(s));
    }

    public static void Progression()
    {
        using var s = new Server();
        var r = s.Ok("progression_rules_get", new JsonObject());
        Assert.Null(r["levelCap"]);
        Assert.Equal(1, r["skillCost"]!.GetValue<double>());
        r = s.Ok("progression_rules_set", new JsonObject { ["levelCap"] = 60, ["skillPointsPerLevel"] = 3, ["skillCost"] = 0 });
        Assert.Equal(60, r["levelCap"]!.GetValue<int>());
        Assert.Equal("restart", r["applies"]!["levelCap"]!.GetValue<string>());
        Assert.Equal(0, r["skillCost"]!.GetValue<double>());
        var set = s.K.Run(() => Assert.Single(Rules.Active, x => x.Label == "kiln-admin:progression"));
        Assert.Equal(0, set.Rules.SkillCost);
        Assert.Equal(RuleScope.Everyone, set.Scope);
        var final = PackJson(s)["registry"]!["final"]!.AsArray();
        Assert.Contains(final, a => a!["registry"]!.GetValue<string>() == "balance" && a["field"]!.GetValue<string>() == "levelCap" && a["op"]!.GetValue<int>() == 60);
        Assert.Contains(final, a => a!["field"]!.GetValue<string>() == "skillPointsPerLevel" && a["op"]!.GetValue<int>() == 3);

        foreach (var (args, error) in new (JsonObject, string)[]
        {
            (new() { ["skillCost"] = 0.3 }, "skillCost is 1"),
            (new() { ["levelCap"] = 0 }, "levelCap is a whole number"),
            (new() { ["levelCap"] = 1001 }, "levelCap is a whole number"),
            (new() { ["skillPointsPerLevel"] = 2.5 }, "skillPointsPerLevel is a whole number"),
            (new(), "give levelCap"),
        })
        {
            var bad = s.Kap.Call("progression_rules_set", args, () => s.K.Step());
            Assert.False(bad["ok"]!.GetValue<bool>(), bad.ToJsonString());
            Assert.Contains(error, bad["error"]!.GetValue<string>());
        }
        Assert.Equal(60, s.Ok("progression_rules_get", new JsonObject())["levelCap"]!.GetValue<int>());

        // half, then the game's price again: the rule set follows; null clears the level cap
        s.Ok("progression_rules_set", new JsonObject { ["skillCost"] = 0.5 });
        Assert.Equal(0.5, s.K.Run(() => Assert.Single(Rules.Active, x => x.Label == "kiln-admin:progression")).Rules.SkillCost);
        r = s.Ok("progression_rules_set", new JsonObject { ["skillCost"] = 1, ["levelCap"] = null });
        Assert.DoesNotContain(s.K.Run(() => Rules.Active), x => x.Label == "kiln-admin:progression");
        Assert.Null(r["levelCap"]);
        Assert.Equal(1, PackJson(s)["registry"]!["final"]!.AsArray().Count);  // skill points per level stays
    }

    public static void ReadAtLoad()
    {
        using var s = new Server(data => File.WriteAllText(Path.Combine(data, "registry-edits.json"), """
            // kept by an earlier start
            {
              "format": 1,
              "items": [ { "item": "game:material_t1_wood_logs", "field": "maxStack", "value": 750 },
                         { "item": "game:material_t1_wood_logs", "field": "fieldOfAnOlderKiln", "value": 1 } ],
              "levelCap": 70,
              "skillCost": 0.5
            }
            """));
        var list = s.Kap.Call("item_edits_list", new JsonObject(), () => s.K.Step())["data"]!.AsArray();
        Assert.Equal(750, Assert.Single(list)!["value"]!.GetValue<long>());  // a field this Kiln does not have is left out
        Assert.Equal(70, s.Ok("progression_rules_get", new JsonObject())["levelCap"]!.GetValue<int>());
        Assert.Equal(0.5, s.K.Run(() => Assert.Single(Rules.Active, x => x.Label == "kiln-admin:progression")).Rules.SkillCost);
        // the pack was not there (a Kiln update replaced Kiln.Admin's folder): written again at load, with a warning
        var final = PackJson(s)["registry"]!["final"]!.AsArray();
        Assert.Equal(2, final.Count);
        Assert.True(s.K.HasLog("was missing or different from the kept edits"), s.K.DumpLogs());
        // this start's registry stage never read that pack: removing the edit leaves nothing waiting for a restart
        var rm = s.Ok("item_edits_remove", new JsonObject { ["item"] = Logs, ["field"] = "maxStack" });
        Assert.False(rm["untilRestart"]!.GetValue<bool>(), rm.ToJsonString());
    }
}
