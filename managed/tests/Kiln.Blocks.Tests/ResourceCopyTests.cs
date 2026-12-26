// SPDX-License-Identifier: MIT
// Boot resource copies (ResourceCopyBlock, ResourceCopies, blocks/*.json "resourceCopies", Vfx.Layout inheritance,
// VfxData.Lower in spells/effects/statuses/sequences, and clients: "mod" enforcement).
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class ResourceCopyTests : IDisposable
{
    // Attack_Boss_Enemy_FogDragon_FireBreath_Swipe (game-vfx-params.tsv line 131):
    // #ff44800d:float, #2bc1b3d7:float, #154e3481:color, ..., distance:float, targetPosition:float3, duration:float, radius:float
    private static readonly Guid FogDragonFireBreath = Guid.Parse("129ddc47-de2b-485d-88fb-79a861718878");

    public ResourceCopyTests()
    {
        ResourceCopiesNative.StateOverrideForTests = null;
        VfxLayouts.ClearCopyCacheForTests();
        VfxLayouts.Hosted = () => false;
        VfxLayouts.RunningDataBuild = () => null;
    }

    public void Dispose()
    {
        ResourceCopiesNative.StateOverrideForTests = null;
        VfxLayouts.ClearCopyCacheForTests();
        VfxLayouts.Hosted = () => false;
        VfxLayouts.RunningDataBuild = () => null;
    }

    [Fact]
    public void Failed_copy_cannot_replace_an_existing_effect_layout_or_hide_its_failure()
    {
        var id = VfxId.Named("existing", "own");
        ResourceCopiesNative.StateOverrideForTests = () => $$$"""
            {"applied":true,"copies":[{"guid":"{{{id.Guid}}}","base":"{{{FogDragonFireBreath}}}",
                "type":"keen::VfxResource","mod":"bad","name":"collision","served":false,"error":"ExistingGuid"}]}
            """;
        Assert.True(Vfx.Layout(id)!.IsKiln);
        Assert.False(VfxLayouts.IsCopy(id.Guid));
        Assert.Equal("ExistingGuid", ResourceCopies.Find(id.Guid)!.Error);
        Assert.Throws<InvalidOperationException>(() => ResourceCopies.VfxIdOf("bad", "collision"));
    }

    [Fact]
    public void Unpublished_boot_definitions_do_not_change_global_parameter_layouts()
    {
        var request = $$$"""
            {"id":"draft","dir":"","clients":"mod","staged":[
              {"kind":"resourceCopies","key":"own","json":"{\"resource\":\"{{{FogDragonFireBreath}}}\",\"type\":\"keen::VfxResource\"}"}
            ]}
            """;
        var response = JsonNode.Parse(BootLowering.LowerOwner(request))!;
        Assert.True((bool)response["ok"]!);
        Assert.True(Vfx.Layout(VfxId.Named("draft", "own"))!.IsKiln);
    }

    [Fact]
    public void Bow_layer_selection_survives_boot_lowering()
    {
        var request = """
            {"id":"archery","dir":"","clients":"mod","staged":[
              {"kind":"resourceCopies","key":"mist","json":"{\"resource\":\"069e4bf9-3cc4-41e8-a503-44bda661fa2a\",\"type\":\"keen::VfxResource\",\"omitVfxLayers\":[0,10]}"}
            ]}
            """;
        var response = JsonNode.Parse(BootLowering.LowerOwner(request))!;
        Assert.True((bool)response["ok"]!, response.ToJsonString());
        Assert.Equal("[0,10]", response["docs"]!["patches"]![0]!["document"]!["omitVfxLayers"]!.ToJsonString());
        Assert.NotNull(typeof(ResourceCopyBlock).GetProperty("OmitVfxLayers"));
    }

    [Fact]
    public void A_copy_with_its_own_guid_is_named_right_before_it_is_made()
    {
        // OnLoad runs before the game's resources are up: kiln.content knows the published copies, and none is made yet.
        var own = Guid.Parse("11111111-2222-3333-4444-555555555555");
        ResourceCopiesNative.StateOverrideForTests = () => $$$"""
            {"applied":false,"copies":[],"planned":[{"mod":"example","name":"breath","guid":"{{{own}}}","type":"keen::VfxResource"}]}
            """;
        Assert.Equal(own, ResourceCopies.VfxIdOf("example", "breath").Guid);
        Assert.Equal(own, ResourceCopies.VfxIdOf("other", "example:breath").Guid);
        Assert.Equal(ResourceCopies.DeriveGuid("other", "breath", ResourceCopies.VfxType), ResourceCopies.VfxIdOf("other", "breath").Guid);
        Assert.Empty(ResourceCopies.All());  // the read-back still says nothing of a copy that is not made
        Assert.Null(ResourceCopies.Find("example:breath"));
    }

    [Fact]
    public void The_finished_copies_are_read_once_however_often_an_effect_plays()
    {
        var asked = 0;
        var applied = "false";
        var copy = ResourceCopies.DeriveGuid("example", "breath", ResourceCopies.VfxType);
        ResourceCopiesNative.StateOverrideForTests = () =>
        {
            asked++;
            return $$$"""
                {"applied":{{{applied}}},"copies":[{"mod":"example","name":"breath","guid":"{{{copy}}}","base":"{{{FogDragonFireBreath}}}",
                    "type":"keen::VfxResource","served":true}]}
                """;
        };
        ResourceCopies.All();
        ResourceCopies.All();
        Assert.Equal(2, asked);  // not made yet: the next answer can differ
        applied = "true";
        for (var i = 0; i < 100; i++) Assert.Equal(copy, ResourceCopies.VfxIdOf("example", "breath").Guid);
        Assert.Equal(3, asked);
    }

    [Fact]
    public void Copies_of_two_types_can_share_a_guid_and_are_told_apart_by_type()
    {
        var both = Guid.Parse("11111111-2222-3333-4444-555555555555");
        ResourceCopiesNative.StateOverrideForTests = () => $$$"""
            {"applied":true,"copies":[
              {"mod":"example","name":"skin","guid":"{{{both}}}","base":"{{{FogDragonFireBreath}}}","type":"keen::RenderMaterialResource","served":true},
              {"mod":"example","name":"breath","guid":"{{{both}}}","base":"{{{FogDragonFireBreath}}}","type":"keen::VfxResource","served":true}]}
            """;
        Assert.Equal("skin", ResourceCopies.Find(both)!.Name);
        Assert.Equal("breath", ResourceCopies.Find(both, ResourceCopies.VfxType)!.Name);
        Assert.Null(ResourceCopies.Find(both, "keen::RenderModel"));
    }

    [Fact]
    public void A_null_guid_in_a_blocks_file_is_a_derived_one()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-rescopy-null-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "blocks", "fx.json"), $$$"""
                {"format":1,"resourceCopies":{"breath":{"resource":"{{{FogDragonFireBreath}}}","type":"keen::VfxResource","guid":null} } }
                """);
            var mod = new ModBlocks("example", 1) { ManifestClients = "mod" };
            BlockJson.Read(mod, dir);
            Assert.Equal(ResourceCopies.DeriveGuid("example", "breath", ResourceCopies.VfxType), mod.ResourceCopies["breath"].Guid);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Derived_vfx_guid_matches_VfxId_Named_and_other_types_use_resourceCopy_kind()
    {
        var vfxGuid = ResourceCopies.DeriveGuid("example", "soft-dragon-fire", ResourceCopies.VfxType);
        Assert.Equal(VfxId.Named("example", "soft-dragon-fire").Guid, vfxGuid);

        var matGuid = ResourceCopies.DeriveGuid("example", "soft-dragon-fire", "keen::RenderMaterialResource");
        Assert.NotEqual(vfxGuid, matGuid);
        Assert.NotEqual(Guid.Empty, matGuid);
    }

    [Fact]
    public void Copy_inherits_base_game_vfx_layout_even_after_VfxId_Named_notes_kiln()
    {
        var copyGuid = ResourceCopies.DeriveGuid("example", "soft-dragon-fire", ResourceCopies.VfxType);
        // Calling VfxId.Named notes the GUID in KilnNames — a boot copy MUST still resolve to the base game VFX's layout!
        var id = VfxId.Named("example", "soft-dragon-fire");
        Assert.Equal(copyGuid, id.Guid);

        ResourceCopiesNative.StateOverrideForTests = () => $$"""
            {
              "applied": true,
              "copies": [
                {
                  "mod": "example",
                  "name": "soft-dragon-fire",
                  "guid": "{{copyGuid}}",
                  "base": "{{FogDragonFireBreath}}",
                  "type": "keen::VfxResource",
                  "part": 0,
                  "personal": false,
                  "served": true,
                  "allFieldsFit": true,
                  "fallback": false,
                  "clientOnly": false,
                  "changes": 2,
                  "dataBytes": 4096
                }
              ]
            }
            """;

        var baseLayout = Vfx.Layout(VfxId.Of(FogDragonFireBreath))!;
        var copyLayout = Vfx.Layout(id)!;
        Assert.NotNull(baseLayout);
        Assert.NotNull(copyLayout);
        Assert.False(copyLayout.IsKiln);
        Assert.Equal(copyGuid, copyLayout.Vfx);
        Assert.Equal("Soft Dragon Fire", copyLayout.DisplayName);
        Assert.Equal(DisplayNameSource.Mod, copyLayout.DisplayNameSource);
        Assert.Equal(baseLayout.Parameters.Count, copyLayout.Parameters.Count);
        Assert.Equal(baseLayout.Defaults.ToArray(), copyLayout.Defaults.ToArray());
        Assert.NotNull(copyLayout.Find("distance"));
        Assert.NotNull(copyLayout.Find("radius"));
        Assert.NotNull(copyLayout.Find("duration"));
        Assert.NotNull(copyLayout.TintParameter);
        Assert.False(VfxLayouts.IsKilns(copyGuid));
        Assert.True(VfxLayouts.IsCopy(copyGuid));
        var clone = new GameDataClone { Guid = Guid.NewGuid(), Name = "t.breath", Base = "VFX_NPC_Place" }
            .WithVfxParameters(id, new VfxParams().Set("radius", 6f));
        Assert.Equal(copyGuid.ToString(), (string?)clone.Fields["VfxComponentResource.vfx"]);
        Assert.Equal(BitConverter.SingleToUInt32Bits(6f), (uint)clone.Fields["VfxParametersTemplateComponent.parameters.data[12]"]!);

        // Respects VfxLayouts.Unusable (never falls back to Kiln's 6-param layout on an unchecked game build!)
        VfxLayouts.Hosted = () => true;
        VfxLayouts.RunningDataBuild = () => 9999999;
        Assert.Null(Vfx.Layout(id));
    }

    [Fact]
    public void Read_back_exposes_served_fallback_and_client_only_records()
    {
        var g1 = ResourceCopies.DeriveGuid("example", "soft-dragon-fire", ResourceCopies.VfxType);
        var g2 = ResourceCopies.DeriveGuid("example", "moved-breath", ResourceCopies.VfxType);
        ResourceCopiesNative.StateOverrideForTests = () => $$"""
            {
              "applied": true,
              "copies": [
                {
                  "mod": "example", "name": "soft-dragon-fire", "guid": "{{g1}}", "base": "{{FogDragonFireBreath}}",
                  "type": "keen::VfxResource", "part": 0, "personal": false, "served": true,
                  "allFieldsFit": true, "fallback": false, "clientOnly": false, "changes": 2, "dataBytes": 2048
                },
                {
                  "mod": "example", "name": "moved-breath", "guid": "{{g2}}", "base": "{{FogDragonFireBreath}}",
                  "type": "keen::VfxResource", "part": 0, "personal": false, "served": true,
                  "allFieldsFit": false, "fallback": true, "clientOnly": false, "changes": 0, "dataBytes": 2048,
                  "warning": "\"particles[25].old\": VfxParticleSystem has no member old"
                }
              ]
            }
            """;

        Assert.True(ResourceCopies.Available);
        var all = ResourceCopies.All();
        Assert.Equal(2, all.Count);

        var ok = ResourceCopies.Find("example:soft-dragon-fire")!;
        Assert.Equal(g1, ok.Guid);
        Assert.Equal(FogDragonFireBreath, ok.BaseResource);
        Assert.Equal("Soft Dragon Fire", ok.DisplayName);
        Assert.Equal("example:soft-dragon-fire", ok.QualifiedName);
        Assert.True(ok.Served);
        Assert.True(ok.AllFieldsFit);
        Assert.False(ok.UsedFallback);
        Assert.Equal(2, ok.Changes);
        Assert.Equal(2048, ok.DataBytes);
        Assert.Null(ok.Warning);

        var fb = ResourceCopies.Find(g2)!;
        Assert.True(fb.Served);
        Assert.False(fb.AllFieldsFit);
        Assert.True(fb.UsedFallback);
        Assert.Contains("old", fb.Warning);
        Assert.Equal(g1, ResourceCopies.VfxIdOf("example", "soft-dragon-fire").Guid);
    }

    [Fact]
    public void ResourceCopyBlock_validates_shape_and_refuses_registry_listed_types()
    {
        var boot = new BootContext("example", 1, BootRoles.DedicatedServer, new UnavailableGameData());
        var defs = BootDefinitions.For(boot);

        // Valid VFX copy stages cleanly
        var ok = defs.Define("soft-dragon-fire", new ResourceCopyBlock
        {
            Resource = FogDragonFireBreath,
            Type = ResourceCopies.VfxType,
            Set = { ["particles[25].maxCount"] = 64 },
        });
        Assert.True(ok.Ok);
        Assert.Equal("example:soft-dragon-fire", ok.Reference!.QualifiedName);

        // Same guid as base -> refused
        Assert.Throws<ArgumentException>(() => defs.Define("self-guid", new ResourceCopyBlock
        {
            Resource = FogDragonFireBreath,
            Type = ResourceCopies.VfxType,
            Guid = FogDragonFireBreath,
        }));

        // Registry-listed types -> refused with clear reason
        foreach (var bad in new[] { "keen::ItemInfo", "keen::RecipeInfo", "keen::Perk", "keen::actor::ActorSequenceResource", "keen::BuffType", "keen::BalancingTable" })
        {
            var ex = Assert.Throws<ArgumentException>(() => defs.Define("bad-type", new ResourceCopyBlock
            {
                Resource = FogDragonFireBreath,
                Type = bad,
            }));
            Assert.Contains("UnsupportedCopyType", ex.Message);
        }
    }

    [Fact]
    public void BootLowering_lowers_ResourceCopyBlock_and_allows_staged_blocks_to_use_it_with_base_parameters()
    {
        var copyGuid = ResourceCopies.DeriveGuid("example", "soft-dragon-fire", ResourceCopies.VfxType);
        var req = new JsonObject
        {
            ["id"] = "example",
            ["clients"] = "mod",
            ["dir"] = "",
            ["staged"] = new JsonArray
            {
                new JsonObject
                {
                    ["kind"] = "resourceCopies",
                    ["key"] = "soft-dragon-fire",
                    ["json"] = $$$"""{"resource":"{{{FogDragonFireBreath}}}","type":"keen::VfxResource","set":{"particles[25].maxCount":64}}""",
                },
                new JsonObject
                {
                    ["kind"] = "effects",
                    ["key"] = "dragon-burst",
                    ["json"] = """{"vfx":{"name":"soft-dragon-fire","tint":"#4488ff","seconds":2,"parameters":{"radius":4.5,"distance":12}}}""",
                },
                new JsonObject
                {
                    ["kind"] = "statuses",
                    ["key"] = "dragon-aura",
                    ["json"] = """{"name":"Dragon Aura","seconds":5,"vfx":{"name":"soft-dragon-fire","tint":"#4488ff","parameters":{"radius":4.5,"distance":12}}}""",
                },
            },
        };

        var answer = JsonNode.Parse(BootLowering.LowerOwner(req.ToJsonString()))!.AsObject();
        Assert.True((bool)answer["ok"]!, answer.ToJsonString());

        // Emitted into the patches collector under "resourceCopies@soft-dragon-fire"
        var patches = answer["docs"]!["patches"]!.AsArray();
        Assert.Contains(patches, p => (string)p!["key"]! == "resourceCopies@soft-dragon-fire");

        // EffectBlock's carrier template in docs.content carries the copy's GUID and the base game VFX's parameter block!
        var content = answer["docs"]!["content"]!.AsArray();
        var contentJson = content.ToJsonString();
        Assert.Contains(copyGuid.ToString(), contentJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Vfx.TemplateParametersComponent, contentJson);
    }

    [Fact]
    public void Referencing_copied_vfx_by_name_or_guid_requires_clients_mod_and_works_from_blocks_json()
    {
        var copyGuid = ResourceCopies.DeriveGuid("example", "soft-dragon-fire", ResourceCopies.VfxType);
        var dir = Path.Combine(Path.GetTempPath(), "kiln-rescopy-blocks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "blocks", "fx.json"), $$"""
                {
                  "format": 1,
                  "resourceCopies": {
                    "soft-dragon-fire": {
                      "resource": "{{FogDragonFireBreath}}",
                      "type": "keen::VfxResource",
                      "set": { "particles[25].maxCount": 64 }
                    }
                  }
                }
                """);

            // With clients: "kiln" -> refused! Copy requires clients: "mod".
            var kilnOnly = new ModBlocks("example", 1) { ManifestClients = "kiln" };
            BlockJson.Read(kilnOnly, dir);
            Assert.Empty(kilnOnly.Errors);
            Assert.True(kilnOnly.ResourceCopies.ContainsKey("soft-dragon-fire"));

            var ctxKiln = new BlockContext(kilnOnly, "breath-spell") { Low = new Lowered(kilnOnly) };
            var exName = Assert.Throws<BlockError>(() =>
                VfxData.Lower(ctxKiln, new VfxRef("soft-dragon-fire") { Tint = "#ff8844" }, "cast.vfx"));
            Assert.Contains("clients", exName.Message, StringComparison.OrdinalIgnoreCase);

            var exGuid = Assert.Throws<BlockError>(() =>
                VfxData.Lower(ctxKiln, new VfxRef(copyGuid.ToString()) { Tint = "#ff8844" }, "cast.vfx"));
            Assert.Contains("clients", exGuid.Message, StringComparison.OrdinalIgnoreCase);

            // With clients: "mod" -> succeeds and lays out the FogDragon FireBreath parameters!
            var modClients = new ModBlocks("example", 2) { ManifestClients = "mod" };
            BlockJson.Read(modClients, dir);
            var ctxMod = new BlockContext(modClients, "breath-spell") { Low = new Lowered(modClients) };
            var target = VfxData.Lower(ctxMod, new VfxRef("soft-dragon-fire")
            {
                Tint = "#ff8844",
                Parameters = new() { ["radius"] = 3.5f, ["duration"] = 2.0f },
            }, "cast.vfx");

            Assert.Equal(copyGuid, target.Known);
            Assert.True(target.HasBlock);
            var notifier = VfxData.Notifier(ctxMod, target, "seq");
            Assert.Equal(copyGuid.ToString(), (string)notifier["events[VfxNotifierEvent#0].vfx"]!);
            Assert.True((bool)notifier["events[VfxNotifierEvent#0].hasVfxParameters"]!);
            // FogDragon FireBreath's radius is at byte offset 48 (word 12), duration at 44 (word 11), first color #154e3481 at 8 (word 2)
            Assert.Equal(BitConverter.SingleToUInt32Bits(3.5f), (uint)notifier["events[VfxNotifierEvent#0].vfxParameters.parameters.data[12]"]!);
            Assert.Equal(BitConverter.SingleToUInt32Bits(2.0f), (uint)notifier["events[VfxNotifierEvent#0].vfxParameters.parameters.data[11]"]!);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
