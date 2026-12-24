// SPDX-License-Identifier: MIT
// 0.2.0-dev.33.3 F: one game entry's own texts by its exact id (SetTexts(RegistryId, ...)): the IR opts in with "gameTexts": true
// and an exact "select"; the pattern overload stays as before (no opt-in).
using System.Linq;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registries;
using Xunit;
namespace Kiln.RegistryTests;
public sealed class RegistryGameTextTests
{
    private static RegistryContext Frame(RegistryPhase phase, RegistryEntryPoint point = RegistryEntryPoint.GameStart)
        => new(HostAccess.CreateContext(new ModInfo("test", "Test", "1", "."), 77, "."), point, phase, null, "entries",
            (_, _, _) => "10", (_, _) => ["game:wood"]);

    [Fact]
    public void TextLabelsHaveAnEffectiveNameEvenBeforeTheGameStarts()
    {
        Assert.Equal("Plank", new RegistryTexts { Name = new() { ["*"] = "Board", ["en"] = "Plank" } }.DisplayName);
        Assert.Equal("Brett", new RegistryTexts { Name = new() { ["de"] = "Brett" } }.DisplayName);
        Assert.False(string.IsNullOrWhiteSpace(new RegistryTexts { Description = "Strong" }.DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new RegistryTexts { Name = "   " }.DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new RegistryTexts().DisplayName));
    }

    [Fact]
    public void SetTextsByIdOptsInToOneGameEntry()
    {
        var alter = Frame(RegistryPhase.Alter); using var scope = alter.Enter(); var view = DataRegistry.For(alter);
        view.Alter(stage => stage.Items.SetTexts(RegistryId.Game("ammo_t1_spell_ice_bolt_lvl5"),
            new RegistryTexts { Name = new() { ["en"] = "Frost Lance", ["de"] = "Frostlanze" } }));
        var edit = JsonNode.Parse(alter.CaptureIr()!)!["edits"]![0]!;
        Assert.Equal("items", edit["registry"]!.GetValue<string>());
        Assert.Equal("game:ammo_t1_spell_ice_bolt_lvl5", edit["select"]!.GetValue<string>());
        Assert.True(edit["gameTexts"]!.GetValue<bool>());
        Assert.Equal("""{"de":"Frostlanze","en":"Frost Lance"}""", edit["name"]!.ToJsonString());  // languages in ordinal order
        Assert.Null(edit["description"]); Assert.Null(edit["field"]); Assert.Null(edit["entry"]);
        alter.Close();
    }

    [Fact]
    public void PerksAndBuffsTakeTheSameEditAndTheFinalPassKeepsItsStage()
    {
        var final = Frame(RegistryPhase.Final); using var scope = final.Enter(); var view = DataRegistry.For(final);
        view.Final(stage =>
        {
            stage.Perks.SetTexts(RegistryId.Game("perk_x"), new RegistryTexts { Description = "Sharper." });
            stage.Buffs.SetTexts(RegistryId.Game("buff_y"), new RegistryTexts { Name = "Chilled" });
        });
        var ir = JsonNode.Parse(final.CaptureIr()!)!;
        Assert.Equal("final", ir["stage"]!.GetValue<string>());
        var edits = ir["edits"]!.AsArray();
        Assert.Equal(new[] { "perks", "buffs" }, edits.Select(e => e!["registry"]!.GetValue<string>()));
        Assert.All(edits, e => Assert.True(e!["gameTexts"]!.GetValue<bool>()));
        Assert.Equal("\"Sharper.\"", edits[0]!["description"]!.ToJsonString());
        final.Close();
    }

    [Fact]
    public void ThePatternOverloadDoesNotOptIn()
    {
        var alter = Frame(RegistryPhase.Alter); using var scope = alter.Enter(); var view = DataRegistry.For(alter);
        view.Alter(stage => stage.Items.SetTexts("game:ammo_t1_spell_ice_bolt_lvl5", new RegistryTexts { Name = "Frost Lance" }));
        var edit = JsonNode.Parse(alter.CaptureIr()!)!["edits"]![0]!;
        Assert.Null(edit["gameTexts"]);
        alter.Close();
    }

    [Fact]
    public void ExactAdditionsUseTheExistingEditWithoutAStockCapability()
    {
        var alter = Frame(RegistryPhase.Alter); using var scope = alter.Enter(); var view = DataRegistry.For(alter);
        var id = new RegistryId("test:wood");
        var texts = new RegistryTexts { Name = "Plank" };
        view.Alter(stage =>
        {
            stage.Items.SetTexts(id, texts);
            stage.Perks.SetTexts(id, texts);
            stage.Buffs.SetTexts(id, texts);
        });
        var edits = JsonNode.Parse(alter.CaptureIr()!)!["edits"]!.AsArray();
        Assert.Equal(new[] { "items", "perks", "buffs" }, edits.Select(e => e!["registry"]!.GetValue<string>()));
        Assert.All(edits, edit =>
        {
            Assert.Equal(id.Value, edit!["select"]!.GetValue<string>());
            Assert.Null(edit["gameTexts"]);
        });
        alter.Close();
    }

    [Fact]
    public void DeclaringAnEditDoesNotRequireTheClientsPresentationCapability()
    {
        var methods = typeof(RegistryEntryOperations).GetMethods()
            .Where(m => m.Name == nameof(RegistryEntryOperations.SetTexts) && m.GetParameters()[1].ParameterType == typeof(RegistryId))
            .ToArray();
        Assert.Equal(4, methods.Length);  // items, perks, buffs, lore
        Assert.All(methods, method => Assert.False(method.IsDefined(typeof(RequiresCapabilityAttribute), false)));
    }

    [Fact]
    public void ADefaultIdOrNoTextIsRefusedBeforeAnythingIsRecorded()
    {
        static void Refused<TException>(Action<RegistryStage> edit) where TException : Exception
        {
            var alter = Frame(RegistryPhase.Alter); using var scope = alter.Enter(); var view = DataRegistry.For(alter);
            Assert.Throws<TException>(() => view.Alter(edit));
            Assert.Null(alter.CaptureIr());
            alter.Close();
        }
        Refused<ArgumentException>(stage => stage.Items.SetTexts(default(RegistryId), new RegistryTexts { Name = "x" }));
        Refused<ArgumentException>(stage => stage.Items.SetTexts(RegistryId.Game("wood"), new RegistryTexts()));
        Refused<ArgumentNullException>(stage => stage.Items.SetTexts(RegistryId.Game("wood"), null!));
    }

    [Fact]
    public void ALoreNoteTakesAnyLengthAndAnItemNoMoreThanBefore()
    {
        var body = new string('L', 20_000);
        var alter = Frame(RegistryPhase.Alter); using var scope = alter.Enter(); var view = DataRegistry.For(alter);
        view.Alter(stage => stage.Lore.SetTexts(RegistryId.Game("lore_1a2b3c4d"), new RegistryTexts { Name = "A Title", Description = body }));
        Assert.Throws<ArgumentException>(() => view.Alter(stage => stage.Items.SetTexts(RegistryId.Game("wood"), new RegistryTexts { Description = body })));
        var edit = Assert.Single(JsonNode.Parse(alter.CaptureIr()!)!["edits"]!.AsArray())!;
        Assert.Equal("lore", edit["registry"]!.GetValue<string>());
        Assert.Equal("game:lore_1a2b3c4d", edit["select"]!.GetValue<string>());
        Assert.True(edit["gameTexts"]!.GetValue<bool>());
        Assert.Equal(body, edit["description"]!.GetValue<string>());
        alter.Close();
    }
}
