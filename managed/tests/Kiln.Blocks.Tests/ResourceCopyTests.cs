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
    public void Derived_vfx_guid_matches_VfxId_Named_and_other_types_use_resourceCopy_kind()
    {
        var vfxGuid = ResourceCopies.DeriveGuid("riders", "soft-dragon-fire", ResourceCopies.VfxType);
        Assert.Equal(VfxId.Named("riders", "soft-dragon-fire").Guid, vfxGuid);

        var matGuid = ResourceCopies.DeriveGuid("riders", "soft-dragon-fire", "keen::RenderMaterialResource");
        Assert.NotEqual(vfxGuid, matGuid);
        Assert.NotEqual(Guid.Empty, matGuid);
    }

    [Fact]
    public void Copy_inherits_base_game_vfx_layout_even_after_VfxId_Named_notes_kiln()
    {
        var copyGuid = ResourceCopies.DeriveGuid("riders", "soft-dragon-fire", ResourceCopies.VfxType);
        // Calling VfxId.Named notes the GUID in KilnNames — a boot copy MUST still resolve to the base game VFX's layout!
        var id = VfxId.Named("riders", "soft-dragon-fire");
        Assert.Equal(copyGuid, id.Guid);

        ResourceCopiesNative.StateOverrideForTests = () => $$"""
            {
              "applied": true,
              "copies": [
                {
                  "mod": "riders",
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

        // Respects VfxLayouts.Unusable (never falls back to Kiln's 6-param layout on an unchecked game build!)
        VfxLayouts.Hosted = () => true;
        VfxLayouts.RunningDataBuild = () => 9999999;
        Assert.Null(Vfx.Layout(id));
    }

    [Fact]
    public void Read_back_exposes_served_fallback_and_client_only_records()
    {
        var g1 = ResourceCopies.DeriveGuid("riders", "soft-dragon-fire", ResourceCopies.VfxType);
        var g2 = ResourceCopies.DeriveGuid("riders", "moved-breath", ResourceCopies.VfxType);
        ResourceCopiesNative.StateOverrideForTests = () => $$"""
            {
              "applied": true,
              "copies": [
                {
                  "mod": "riders", "name": "soft-dragon-fire", "guid": "{{g1}}", "base": "{{FogDragonFireBreath}}",
                  "type": "keen::VfxResource", "part": 0, "personal": false, "served": true,
                  "allFieldsFit": true, "fallback": false, "clientOnly": false, "changes": 2, "dataBytes": 2048
                },
                {
                  "mod": "riders", "name": "moved-breath", "guid": "{{g2}}", "base": "{{FogDragonFireBreath}}",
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

        var ok = ResourceCopies.Find("riders:soft-dragon-fire")!;
        Assert.Equal(g1, ok.Guid);
        Assert.Equal(FogDragonFireBreath, ok.BaseResource);
        Assert.Equal("Soft Dragon Fire", ok.DisplayName);
        Assert.Equal("riders:soft-dragon-fire", ok.QualifiedName);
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
        Assert.Equal(g1, ResourceCopies.VfxIdOf("riders", "soft-dragon-fire").Guid);
    }

    [Fact]
    public void ResourceCopyBlock_validates_shape_and_refuses_registry_listed_types()
    {
        var boot = new BootContext("riders", 1, BootRoles.DedicatedServer, new UnavailableGameData());
        var defs = BootDefinitions.For(boot);

        // Valid VFX copy stages cleanly
        var ok = defs.Define("soft-dragon-fire", new ResourceCopyBlock
        {
            Resource = FogDragonFireBreath,
            Type = ResourceCopies.VfxType,
            Set = { ["particles[25].maxCount"] = 64 },
        });
        Assert.True(ok.Ok);
        Assert.Equal("riders:soft-dragon-fire", ok.Reference!.QualifiedName);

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
        var copyGuid = ResourceCopies.DeriveGuid("riders", "soft-dragon-fire", ResourceCopies.VfxType);
        var req = new JsonObject
        {
            ["id"] = "riders",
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
        var copyGuid = ResourceCopies.DeriveGuid("riders", "soft-dragon-fire", ResourceCopies.VfxType);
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
            var kilnOnly = new ModBlocks("riders", 1) { ManifestClients = "kiln" };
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
            var modClients = new ModBlocks("riders", 2) { ManifestClients = "mod" };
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
