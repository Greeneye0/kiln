// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlocksTests;

public sealed class PerkValueTests
{
    // Perk_Recharge_Mana_T6, client 27234833 and server 27235125. The game-data
    // reader flattens BlobVariants and typed IDs in the two raw config lists.
    private static readonly Guid Mana = new("335b3122-d02d-45a9-b337-ba5f1fa57931");
    private const uint Label = 3808378345;
    private static TooltipValue Row(int raw = 24) => new(Label, null, raw, raw, "", TooltipValueFormat.Normal, true, false);
    private static JsonArray Configs() => JsonNode.Parse("""
        [{"$type":"Sint32ImpactConfig","configId":168593383,"valueFormat":"Normal",
          "locaTag":"69a2d5c8-263c-4dbc-9183-e75c034ff2f4","value":24},
         {"$type":"AttributeReferenceConfig","configId":2}]
        """)!.AsArray();
    private static JsonObject Off() => new() { ["isSet"] = false };
    private static PerkValues.Field? Select(JsonArray configs, params TooltipValue[] rows) =>
        PerkValues.Select(configs, [], rows, Off(), Off());

    [Fact]
    public void LevelRollIsSelfContainedDeterministicAndKeepsTheBaseIntact()
    {
        Func<ItemInstanceRef, Task<GearResult>> consumer = item => Items.SetPerkValue(item, 0, "game:perk_recharge_mana_t6", 150);
        Assert.NotNull(consumer);
        var source = Configs();
        var field = Select(source, Row())!.Value;
        Assert.Equal("impactValues.0x0a0c87e7", field.Path);
        var roll = new PerkValues.Roll(Mana, field.Tag, 150);
        var other = roll with { Value = 75 };
        Assert.NotEqual(roll.Id, other.Id);
        Assert.Equal(roll.Name, PerkNames.Catalog.CloneName(roll.GameName, roll.Id));
        Assert.Equal(roll, PerkValues.Parse(roll.Name));
        Assert.True(field.Accepts(150));
        Assert.False(field.Accepts(1.5));
        Assert.True(field.Matches(roll, 150, [Row(150)]));
        Assert.False(field.Matches(roll, 150, [Row(24)]));
        Assert.False(field.Matches(roll, 75, [Row(150)]));
        Assert.False(field.Matches(roll, 150, [Row(150) with { IsScaled = true }]));
        Assert.False(field.Matches(roll, 150, [Row(150) with { LocaId = 3 }]));
        var definition = field.Definition(roll);
        Assert.Equal(Mana.ToString(), (string?)definition["base"]);
        Assert.Single(definition["fields"]!.AsObject());
        Assert.Equal(150d, (double)definition["fields"]![field.Path]!);
        Assert.Equal(24, (int)source[0]!["value"]!);
        var saved = new PerkKeptData { Item = 77, Slots = [roll.Name, other.Name, null, null, null] };
        var data = JsonSerializer.Deserialize<PerkKeptData>(JsonSerializer.Serialize(saved))!;
        Assert.Equal(roll.Id, PerkValues.Parse(data.Slots[0])!.Value.Id);
        Assert.Equal(other.Id, PerkValues.Parse(data.Slots[1])!.Value.Id);
        var slot = new PerkSlot(0, true, true, true) { IsOverridden = true, PerkName = data.Slots[0] };
        Assert.Equal(150f, slot.ValueOverride);
        Assert.Equal(Mana.ToString(), slot.ValueSource?.Value);
        Assert.Null((slot with { IsOverridden = false }).ValueOverride);
        Assert.Null((slot with { PerkName = "other:sharp" }).ValueSource);
    }

    [Fact]
    public void PercentageAndMillisecondsPreserveTheGamesUnitsAndRounding()
    {
        var configs = Configs();
        configs[0]!["$type"] = "FloatImpactConfig";
        configs[0]!["valueFormat"] = "Percentage";
        var row = Row(20) with { Format = TooltipValueFormat.Percentage };
        var percent = Select(configs, row)!.Value;
        var roll = new PerkValues.Roll(Mana, percent.Tag, .20f);
        Assert.True(percent.Matches(roll, .20f, [row]));
        Assert.False(percent.Matches(roll, .20f, [row with { Raw = 0 }]));
        Assert.True(percent.Matches(roll with { Value = -.125f }, -.125f, [row with { Raw = -13 }]));
        configs[0]!["$type"] = "Sint32ImpactConfig";
        configs[0]!["valueFormat"] = "DurationMilliseconds";
        var duration = Select(configs, Row(-350) with { Format = TooltipValueFormat.DurationMilliseconds })!.Value;
        Assert.NotEqual(percent.Tag, duration.Tag);
        Assert.True(duration.Accepts(-350));
        Assert.False(duration.Accepts(-.35));
    }

    [Theory]
    [InlineData(true, "magicalIceDamage", "damageModifier.distribution.magicalIceDamage")]
    [InlineData(false, "fog", "perkArmorSetup.distribution.fog")]
    public void AShareOnlyChangesOneExistingChannel(bool damage, string stat, string path)
    {
        var group = new JsonObject { ["isSet"] = true, ["distribution"] = JsonNode.Parse("{\"" + stat + "\":0.1,\"unused\":0}") };
        PerkValues.Field? Pick() => PerkValues.Select([], [], [], damage ? group : Off(), damage ? Off() : group);
        var field = Pick()!.Value;
        Assert.Equal(path, field.Path);
        Assert.True(field.Accepts(.2));
        Assert.True(field.Accepts(0));
        Assert.False(field.Accepts(-.5));
        Assert.False(field.Accepts(10.001));
        Assert.True(field.Matches(new(Mana, field.Tag, .2f), .2f, []));
        Assert.Null(PerkValues.Select([], [], [], group, group));
        group["distribution"]!["fire"] = JsonNode.Parse("0.2");
        Assert.Null(Pick());
    }

    [Fact]
    public void RefusesAmbiguousShapesAndMalformedSaves()
    {
        var field = Select(Configs(), Row())!.Value;
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 100001, -100001, double.Epsilon })
            Assert.False(field.Accepts(bad));
        Assert.Null(Select(Configs()));
        Assert.Null(Select(Configs(), Row(), Row()));
        Assert.Null(Select(Configs(), Row() with { LocaId = 9 }));
        Assert.Null(Select(Configs(), Row() with { IsScaled = true }));
        Assert.Null(PerkValues.Select(Configs(), Configs(), [Row()], Off(), Off()));
        var duplicate = Configs();
        duplicate.Add(duplicate[0]!.DeepClone());
        Assert.Null(Select(duplicate, Row()));
        duplicate[2]!["configId"] = 3u;
        Assert.Null(Select(duplicate, Row()));
        var roll = new PerkValues.Roll(Mana, field.Tag, 150);
        Assert.Null(PerkValues.Parse(roll.Name + "0"));
        Assert.Null(PerkValues.Parse(roll.Name.ToUpperInvariant()));
        Assert.Null(PerkValues.Parse((roll with { Value = float.NaN }).Name));
        Assert.Null(PerkValues.Parse((roll with { Source = Guid.Empty }).Name));
        var pass = new PerkValues.RestorePass();
        Assert.False(pass.Prepare([roll.Name + "0"]));
        Assert.True(pass.Prepare([null, "game:perk_damage_ice", "none"]));
    }
}
