// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class GameDataCloneTests
{
    private static readonly Guid SampleGuid = Guid.Parse("6b1e0c52-93a4-4f7e-b2d8-1c5a7e9f3d40");

    [Fact]
    public void ToJson_omits_empty_template_component_and_array_collections()
    {
        var json = new GameDataClone
        {
            Guid = SampleGuid,
            Name = "Bare_Clone",
            Base = "Enemy_Vukah_Melee",
        }.ToJson();

        Assert.Null(json["addComponents"]);
        Assert.Null(json["removeComponents"]);
        Assert.Null(json["copyComponents"]);
        Assert.Null(json["growArrays"]);
        Assert.False(json.ContainsKey("startsOnGround"));
    }

    [Fact]
    public void ToJson_writes_the_added_events_with_the_keys_kiln_gamedata_reads()
    {
        var bare = new GameDataClone { Guid = SampleGuid, Name = "Bare_Cast", Base = "Attack_Player_Melee_Heavy_2H_Axe_01" };
        Assert.False(bare.ToJson().ContainsKey("addEvents"));

        var json = new GameDataClone
        {
            Guid = SampleGuid,
            Name = "Axe_Heavy_Plus",
            Base = "Attack_Player_Melee_Heavy_2H_Axe_01",
            AddEvents =
            {
                new GameDataEventCopy { Event = "SpawnImpact" },
                new GameDataEventCopy
                {
                    Event = "RootMotionScaleModifierEvent#1",
                    From = "Attack_Player_Melee_Heavy_2H_GreatSword_Uppercut",
                    Time = TimeSpan.FromMilliseconds(250),
                    SubSequence = 1,
                    Extend = true,
                    Fields = { ["duration"] = JsonValue.Create(0.5) },
                },
            },
        }.ToJson();

        var events = json["addEvents"]!.AsArray();
        Assert.Equal(2, events.Count);
        Assert.Equal("{\"event\":\"SpawnImpact\"}", events[0]!.ToJsonString());
        Assert.Equal(
            "{\"event\":\"RootMotionScaleModifierEvent#1\",\"from\":\"Attack_Player_Melee_Heavy_2H_GreatSword_Uppercut\",\"time\":0.25,\"subSequence\":1,\"extend\":true,\"fields\":{\"duration\":0.5}}",
            events[1]!.ToJsonString());
    }

    [Fact]
    public void ToJson_says_that_a_flyer_starts_on_the_ground()
    {
        var json = new GameDataClone
        {
            Guid = SampleGuid,
            Name = "Winged_Horse",
            Base = "Enemy_Vukah_Melee",
            AddComponents = ["Flying"],
            StartsOnGround = true,
        }.ToJson();

        Assert.True((bool)json["startsOnGround"]!);  // the key kiln.gamedata reads (a JSON boolean)
    }

    [Fact]
    public void ToJson_serializes_copyComponents_addComponents_removeComponents_and_growArrays()
    {
        var clone = new GameDataClone
        {
            Guid = SampleGuid,
            Name = "Authored_Door_Clone",
            Base = "Prop_Door_Base",
            RemoveComponents = ["SubEntities"],
            AddComponents = ["ColliderResourceComponent", "LogicGraphNodeComponent"],
            CopyComponents =
            {
                ["Destructible"] = "Prop_Door_Large_Iron_02",
                ["Interactable"] = "item:Prop_Door_Large_Iron_02",
            },
            GrowArrays =
            {
                ["ColliderResourceComponent.colliders"] = 1,
                ["ColliderResourceComponent.colliders[0].dataArray"] = new GameDataArrayGrow(2, "BoxColliderData"),
                ["ColliderResourceComponent.colliders[0].joltObjects"] = 1,
                ["ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList"] = 2,
            },
            Fields =
            {
                ["LogicGraphNodeComponent.type"] = JsonValue.Create("3c69cf61-bf54-434c-8484-a59e96cf945e"),
            },
        };

        var json = clone.ToJson();

        Assert.Equal(["SubEntities"], json["removeComponents"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(["ColliderResourceComponent", "LogicGraphNodeComponent"], json["addComponents"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("Prop_Door_Large_Iron_02", (string)json["copyComponents"]!["Destructible"]!);
        Assert.Equal("item:Prop_Door_Large_Iron_02", (string)json["copyComponents"]!["Interactable"]!);

        var grow = json["growArrays"]!.AsObject();
        Assert.Equal(
            [
                "ColliderResourceComponent.colliders",
                "ColliderResourceComponent.colliders[0].dataArray",
                "ColliderResourceComponent.colliders[0].joltObjects",
                "ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList",
            ],
            grow.Select(kv => kv.Key));
        Assert.Equal(1, (int)grow["ColliderResourceComponent.colliders"]!);
        var variantSpec = grow["ColliderResourceComponent.colliders[0].dataArray"]!.AsObject();
        Assert.Equal(2, (int)variantSpec["count"]!);
        Assert.Equal("BoxColliderData", (string)variantSpec["type"]!);
        Assert.Equal(1, (int)grow["ColliderResourceComponent.colliders[0].joltObjects"]!);
        Assert.Equal(2, (int)grow["ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList"]!);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65)]
    public void ToJson_rejects_growArrays_count_outside_native_bounds(int count)
    {
        var clone = new GameDataClone
        {
            Guid = SampleGuid,
            Name = "Bad_Grow_Count",
            Base = "Prop_Door_Base",
            GrowArrays = { ["ColliderResourceComponent.colliders"] = count },
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => clone.ToJson());
    }

    [Fact]
    public void ToJson_rejects_default_growArrays_spec()
    {
        var clone = new GameDataClone
        {
            Guid = SampleGuid,
            Name = "Bad_Grow_Default",
            Base = "Prop_Door_Base",
            GrowArrays = { ["ColliderResourceComponent.colliders"] = default },
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => clone.ToJson());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ToJson_rejects_empty_or_whitespace_growArrays_variant_type(string badType)
    {
        var clone = new GameDataClone
        {
            Guid = SampleGuid,
            Name = "Bad_Grow_Type",
            Base = "Prop_Door_Base",
            GrowArrays = { ["ColliderResourceComponent.colliders[0].dataArray"] = new GameDataArrayGrow(2, badType) },
        };

        Assert.Throws<ArgumentException>(() => clone.ToJson());
    }

    [Fact]
    public void ToJson_serializes_null_type_grow_spec_as_plain_count_and_preserves_legacy_properties_and_null_collections()
    {
        var clone = new GameDataClone
        {
            Guid = SampleGuid,
            Name = "Legacy_Clone",
            Base = "Enemy_Vukah_Melee",
            DisplayName = "Legacy Name",
            Description = "Legacy Desc",
            Fields = null!,
            RemoveComponents = null!,
            AddComponents = null!,
            CopyComponents = null!,
            GrowArrays = { ["ColliderResourceComponent.colliders"] = new GameDataArrayGrow(3, null) },
            Texts =
            {
                ["en"] = new GameDataTexts { Name = "En Name", Description = "En Desc" },
            },
        };
        clone.Values.Add(new Field<float>("templates", "scale"), 2.0f);

        var json = clone.ToJson();
        Assert.Equal("Legacy Name", (string)json["displayName"]!);
        Assert.Equal("Legacy Desc", (string)json["description"]!);
        Assert.Equal(2.0f, (float)json["fields"]!["scale"]!);
        Assert.Equal(3, (int)json["growArrays"]!["ColliderResourceComponent.colliders"]!);
        Assert.Equal("En Name", (string)json["texts"]!["en"]!["name"]!);
        Assert.Null(json["removeComponents"]);
        Assert.Null(json["addComponents"]);
        Assert.Null(json["copyComponents"]);
    }
}
