// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>dev.32 (owner 2026-11-27, "no limits for mods"): the difficulty bounds kiln.settings widened for the values mods set
/// outside the game's own range (kiln/state/settings-bounds.json) are each installed mod's own layer in the next start's stage;
/// a mod that is not installed gets none.</summary>
public sealed class SettingsBoundsTests : ModsFixture
{
    private const string File1 = """
        {"format": 1, "about": "x", "mods": {
          "hello": {"enemyDamageFactor.max": 8, "playerHealthFactor.min": 0.1, "dayTimeDuration.max": 7200},
          "gone": {"bossDamageFactor.max": 9}}}
        """;

    [Fact]
    public void The_file_gives_one_final_batch_per_installed_mod_and_names_the_others()
    {
        var (batches, absent) = SettingsBounds.Read(File1, ["other", "hello"]);
        var (mod, ir, fields) = Assert.Single(batches);
        Assert.Equal("hello", mod);
        Assert.Equal(["gone"], absent);
        var doc = JsonNode.Parse(ir)!;
        Assert.Equal(1, doc["ir"]!.GetValue<int>());
        Assert.Equal("hello", doc["mod"]!.GetValue<string>());
        Assert.Equal("final", doc["stage"]!.GetValue<string>());
        Assert.Equal("kiln.settings", doc["source"]!.GetValue<string>());
        var edits = doc["edits"]!.AsArray();
        Assert.Equal(3, edits.Count);
        Assert.Equal("difficulty", edits[0]!["registry"]!.GetValue<string>());
        Assert.Equal("game:difficulty", edits[0]!["select"]!["id"]!.GetValue<string>());
        Assert.Equal("enemyDamageFactor.max", edits[0]!["field"]!.GetValue<string>());
        Assert.Equal(8, edits[0]!["op"]!["min"]!.GetValue<double>());   // never below 8
        Assert.True(edits[0]!["op"]!["raiseOnly"]!.GetValue<bool>());   // never below what the layers under it give
        Assert.Equal("playerHealthFactor.min", edits[1]!["field"]!.GetValue<string>());
        Assert.Equal(0.1, edits[1]!["op"]!["max"]!.GetValue<double>());
        Assert.True(edits[1]!["op"]!["lowerOnly"]!.GetValue<bool>());
        Assert.Equal(7200, edits[2]!["op"]!["min"]!.GetValue<double>()); // the registry's seconds
        Assert.Contains("enemyDamageFactor.max >= 8", fields);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"format": 2, "mods": {"hello": {"enemyDamageFactor.max": 8}}}""")]
    [InlineData("""{"format": 1, "mods": {"hello": {"enemyDamageFactor.top": 8, "x.max": "8", "a b.max": 1}}}""")]
    public void Text_that_is_not_a_store_or_rows_that_are_not_a_bound_give_nothing(string? text)
    {
        var (batches, _) = SettingsBounds.Read(text, ["hello"]);
        Assert.Empty(batches);
    }

    [Fact]
    public void An_installed_mod_s_widened_bounds_are_its_layer_in_the_stage_and_a_removed_mod_s_are_left_out()
    {
        InstallHello();
        var file = Path.Combine(Root, "settings-bounds.json");
        File.WriteAllText(file, File1);
        using var native = new FakeRegistry { Phase = 0 };
        using var manager = NewManager(native.Host, new ModManagerOptions
        {
            KilnVersion = native.Host.Version, HasFeature = native.Host.HasFeature, StateFile = Path.Combine(LogsDir, "mods.txt"),
            SettingsBoundsFile = file,
        });
        manager.PrepareRegistry(100);
        var (owner, ir) = Assert.Single(native.StageBatches);
        Assert.Equal("settings:hello", native.Host.OwnerIds[owner]);  // bound to the mod: its place in the order, its layer
        Assert.Equal("hello", JsonNode.Parse(ir)!["mod"]!.GetValue<string>());
        Assert.True(native.Host.Has("registry: hello: the settings it set outside the game's own range keep their bounds"), native.Host.Dump());
        Assert.True(native.Host.Has("widened settings bounds of gone left out: not installed at this start"), native.Host.Dump());
        Assert.DoesNotContain(owner, native.Host.Revoked);  // revoking it would drop the queued batch
        manager.Dispose();
        Assert.Contains(owner, native.Host.Revoked);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("""{"format": 2, "mods": {"hello": {"enemyDamageFactor.max": 8}}}""")]
    [InlineData("""{"format": 1, "mods": []}""")]
    public void A_file_that_is_not_a_store_is_said_at_the_start(string text)
    {
        // review of OWNER-CALLS: a cut-short, hand-edited or newer file gave no layer and no word (kiln.settings then wrote
        // over it at the next set, every mod's widened bounds gone); the start says why the bounds are missing
        InstallHello();
        var file = Path.Combine(Root, "settings-bounds.json");
        File.WriteAllText(file, text);
        using var native = new FakeRegistry { Phase = 0 };
        using var manager = NewManager(native.Host, new ModManagerOptions
        {
            KilnVersion = native.Host.Version, HasFeature = native.Host.HasFeature, SettingsBoundsFile = file,
        });
        manager.PrepareRegistry(100);
        Assert.Empty(native.StageBatches);
        Assert.True(native.Host.Has("settings-bounds.json is not a file Kiln can read"), native.Host.Dump());
    }

    [Fact]
    public void A_SET_mod_s_widened_bounds_are_kiln_set_s_to_submit_never_the_Host_s()
    {
        // SET-NOLIMITS: kiln.settings keeps a SET mod's widenings in the file's "set" section, by folder; kiln-set submits them at
        // the next start as that SET mod's layer. The Host submits only the Kiln mods' ("mods"): a SET mod named like an installed
        // Kiln mod gets no Host batch, and a SET mod is never named as a Kiln mod that is not installed.
        InstallHello();
        var file = Path.Combine(Root, "settings-bounds.json");
        File.WriteAllText(file, """
            {"format": 1, "about": "x", "mods": {"hello": {"enemyDamageFactor.max": 8}},
             "set": {"hello": {"bossDamageFactor.max": 9}, "myheal": {"enemyDamageFactor.max": 7}}}
            """);
        using var native = new FakeRegistry { Phase = 0 };
        using var manager = NewManager(native.Host, new ModManagerOptions
        {
            KilnVersion = native.Host.Version, HasFeature = native.Host.HasFeature, SettingsBoundsFile = file,
        });
        manager.PrepareRegistry(100);
        var (_, ir) = Assert.Single(native.StageBatches);
        var edits = JsonNode.Parse(ir)!["edits"]!.AsArray();
        Assert.Equal("enemyDamageFactor.max", Assert.Single(edits)!["field"]!.GetValue<string>());  // the Kiln mod's own row only
        Assert.False(native.Host.Has("myheal"), native.Host.Dump());
        Assert.False(native.Host.Has("left out"), native.Host.Dump());
    }

    [Fact]
    public void No_file_submits_nothing()
    {
        InstallHello();
        using var native = new FakeRegistry { Phase = 0 };
        using var manager = NewManager(native.Host, new ModManagerOptions
        {
            KilnVersion = native.Host.Version, HasFeature = native.Host.HasFeature, SettingsBoundsFile = Path.Combine(Root, "none.json"),
        });
        manager.PrepareRegistry(100);
        Assert.Empty(native.StageBatches);
        Assert.False(native.Host.Has("widened settings bounds"), native.Host.Dump());
    }
}
