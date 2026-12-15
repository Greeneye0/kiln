// SPDX-License-Identifier: MIT
// Station Visual.Like / Visual.Model lowering, animation stripping on model swap, cursor model refs,
// placed vs non-placed mod block resolution, and shipped/live donor validation.
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AffixBlockFace;
using Xunit;

namespace Kiln.BlockTests;

public sealed class StationVisualTests : IDisposable
{
    private static readonly string[] ExpectedRemovedAnimation =
    [
        "AnimationGraphComponent2",
        "AnimationGraphResourceComponent2",
        "AnimationGraphSlotComponent",
        "ClientAnimationGraphInput",
        "ClientAnimationGraphInputLerp",
        "NetworkAnimationGraphInput",
        "ServerAnimationGraphComponent2",
        "ServerAnimationGraphInput",
        "ServerAnimationGraphSlotComponent",
        "ToggleAnimation",
    ];

    private readonly Lowered.ILoweredSink? _wasSink = Lowered._sinkOverride;
    private readonly bool _wasBoot = Lowered._bootLowering;

    public void Dispose()
    {
        StationModels.LiveHasModelForTests = null;
        RunningGame.SetForTests(false, null);
        Lowered._bootLowering = _wasBoot;
        Lowered._sinkOverride = _wasSink;
    }

    private static ModBlocks Ledger(string id) => new(id, 1) { ManifestClients = "mod", OwnedByMod = true };

    private static (BlockHandle Handle, JsonObject Json) Lower<T>(ModBlocks mod, string name, T block) where T : class, IBlock
    {
        var (handle, low, _) = Compiler.Lower(mod, name, block);
        return (handle, low.Json);
    }

    private static string[] Removed(JsonObject lowered) =>
        lowered["templates"]![0]!["removeComponents"]?.AsArray().Select(n => n!.GetValue<string>()).ToArray() ?? [];

    private static uint ShippedIdOf(string debugName) =>
        ItemCatalog.ShippedDebugNames().First(x => string.Equals(x.Debug, debugName, StringComparison.Ordinal)).Id;

    [Fact]
    public void Station_without_model_replacement_keeps_starter_animation_and_cursor()
    {
        var plain = Lower(Ledger("keep"), "a", new StationBlock { Name = "A", Kind = StationKind.Forge }).Json;
        var tinted = Lower(Ledger("keep"), "b", new StationBlock { Name = "B", Kind = StationKind.Forge, Visual = new VisualBlock { Tint = "#cc4422" } }).Json;
        var iconOnly = Lower(Ledger("keep"), "c", new StationBlock { Name = "C", Kind = StationKind.Forge, Visual = new VisualBlock { Icon = "item:Material_T1_Wood_Logs" } }).Json;
        var sameStarter = Lower(Ledger("keep"), "d", new StationBlock { Name = "D", Kind = StationKind.Forge, Visual = new VisualBlock { Like = "prop_production_t1_forge" } }).Json;

        Assert.Empty(Removed(plain));
        Assert.Empty(Removed(tinted));
        Assert.Empty(Removed(iconOnly));
        Assert.Empty(Removed(sameStarter));
        Assert.Equal("item:prop_production_t1_forge", sameStarter["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("forge")]
    [InlineData("grinder")]
    [InlineData("tannery")]
    [InlineData("table-saw")]
    [InlineData("loom")]
    public void Animated_station_kinds_strip_animation_components_when_model_changes(string kindKey)
    {
        var kind = StationKind.All.Single(k => k.Key == kindKey);
        var byLike = Lower(Ledger("anim"), "s1", new StationBlock
        {
            Name = "S1", Kind = kind,
            Visual = new VisualBlock { Like = "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier" }
        }).Json;
        Assert.Equal(ExpectedRemovedAnimation, Removed(byLike));
        Assert.Equal("item:Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier", byLike["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());

        var guid = Guid.NewGuid().ToString();
        var byGuid = Lower(Ledger("anim"), "s2", new StationBlock
        {
            Name = "S2", Kind = kind,
            Visual = new VisualBlock { Model = guid }
        }).Json;
        Assert.Equal(ExpectedRemovedAnimation, Removed(byGuid));
        Assert.Null(byGuid["templates"]![0]!["copyComponents"]);
        Assert.Equal(guid, byGuid["templates"]![0]!["fields"]!["ModelResource.model"]!.GetValue<string>());
        Assert.Equal("none", byGuid["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

        var byItemModel = Lower(Ledger("anim"), "s3", new StationBlock
        {
            Name = "S3", Kind = kind,
            Visual = new VisualBlock { Model = "item:Prop_Decoration_Comfort1_T0_Table_Medium" }
        }).Json;
        Assert.Equal(ExpectedRemovedAnimation, Removed(byItemModel));
        Assert.Equal("item:Prop_Decoration_Comfort1_T0_Table_Medium.iconModel", byItemModel["templateRules"]!["ModelResource.model"]!.GetValue<string>());
        Assert.Equal("none", byItemModel["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());
    }

    [Fact]
    public void Forge_using_the_brazier_item_model_detaches_animations_without_borrowing_the_placed_template()
    {
        const string model = "item:Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier";
        var (_, forge) = Lower(Ledger("brazier"), "forge", new StationBlock
        {
            Name = "Brazier", Kind = StationKind.Forge, Visual = new VisualBlock { Model = model }
        });
        Assert.Equal(ExpectedRemovedAnimation, Removed(forge));
        Assert.Null(forge["templates"]![0]!["copyComponents"]?["ModelResource"]);
        Assert.Equal(model + ".iconModel", forge["templateRules"]!["ModelResource.model"]!.GetValue<string>());
        Assert.Equal("none", forge["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());
    }

    [Fact]
    public void Station_like_copies_both_cursor_refs_and_honors_dropped_override()
    {
        var (_, j) = Lower(Ledger("pot"), "forge", new StationBlock
        {
            Name = "Pot Forge", Kind = StationKind.Forge,
            Visual = new VisualBlock { Like = "Flower_Pot_Long_Wall_White", Dropped = "Material_T1_Wood_Logs" }
        });
        var refs = j["items"]![0]!["refs"]!;
        Assert.Equal("item:Material_T1_Wood_Logs", refs["iconModel"]!.GetValue<string>());
        Assert.Equal("item:Flower_Pot_Long_Wall_White", refs["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("item:Flower_Pot_Long_Wall_White", refs["equipment.cursorSkinnedModel"]!.GetValue<string>());
        Assert.Equal("item:Flower_Pot_Long_Wall_White", j["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());
    }

    [Fact]
    public void Station_and_prop_like_resolve_mod_furniture_props_and_stations_by_name_and_handle()
    {
        var ledger = Ledger("furn");
        var (prop, _) = Lower(ledger, "table", new PropBlock { Name = "Table", Visual = new VisualBlock { Like = "Prop_Decoration_Comfort1_T0_Table_Medium" } });
        var (chest, _) = Lower(ledger, "chest", new ContainerBlock { Name = "Chest", Slots = 24 });
        var (door, _) = Lower(ledger, "door", new DoorBlock { Name = "Door" });
        var (bed, _) = Lower(ledger, "bed", new BedBlock { Name = "Bed" });
        var (seat, _) = Lower(ledger, "seat", new SeatBlock { Name = "Seat" });
        var (forge, _) = Lower(ledger, "forge", new StationBlock { Name = "Forge", Kind = StationKind.Forge });
        ledger.Handles["table"] = prop;
        ledger.Handles["chest"] = chest;
        ledger.Handles["door"] = door;
        ledger.Handles["bed"] = bed;
        ledger.Handles["seat"] = seat;
        ledger.Handles["forge"] = forge;

        foreach (var (like, expected) in new (ItemRef Like, string Expected)[]
        {
            ("table", "furn.table.prop"),
            (prop, "furn.table.prop"),
            ("chest", "furn.chest.prop"),
            (chest, "furn.chest.prop"),
            ("door", "furn.door.prop"),
            (door, "furn.door.prop"),
            ("bed", "furn.bed.prop"),
            (bed, "furn.bed.prop"),
            ("seat", "furn.seat.prop"),
            (seat, "furn.seat.prop"),
            ("forge", "furn.forge.station"),
            (forge, "furn.forge.station"),
        })
        {
            var (_, st) = Lower(ledger, "s", new StationBlock { Name = "S", Kind = StationKind.Workbench, Visual = new VisualBlock { Like = like } });
            Assert.Equal(expected, st["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());
        }

        // PropBlock liking a ContainerBlock by handle also points directly at its template.
        var (_, propFromChest) = Lower(ledger, "decor-chest", new PropBlock { Name = "Decor Chest", Visual = new VisualBlock { Like = chest } });
        Assert.Equal("furn.chest.prop", propFromChest["templates"]![0]!["base"]!.GetValue<string>());
    }

    [Fact]
    public void Station_like_refuses_non_placed_mod_blocks_and_blank_names_at_define_time()
    {
        var ledger = Ledger("non-placed");
        var (item, _) = Lower(ledger, "gem", new ItemBlock { Name = "Gem" });
        var (sword, _) = Lower(ledger, "blade", new WeaponBlock { Name = "Blade", Class = WeaponClass.Sword });
        var (armor, _) = Lower(ledger, "tunic", new ArmorBlock { Name = "Tunic", Slot = ArmorSlot.Chest });
        var (effect, _) = Lower(ledger, "zap", new EffectBlock());
        ledger.Handles["gem"] = item;
        ledger.Handles["blade"] = sword;
        ledger.Handles["tunic"] = armor;
        ledger.Handles["zap"] = effect;

        foreach (ItemRef bad in new ItemRef[] { "gem", item, "blade", sword, "tunic", armor, "zap", "", "   " })
        {
            var err = Assert.Throws<BlockError>(() => Lower(ledger, "forge", new StationBlock
            {
                Name = "Bad Forge", Kind = StationKind.Forge, Visual = new VisualBlock { Like = bad }
            }));
            Assert.Equal("visual.like", err.Field);
        }
    }

    [Fact]
    public void Station_models_shipped_lookup_matches_case_insensitive_hex_decimal_and_guid_selectors()
    {
        var build = StationModels.ShippedBuild;
        var woodId = ShippedIdOf("Material_T1_Wood_Logs");
        var woodGuid = BlockIds.WithFnv(woodId).ToString("D");
        var potId = ShippedIdOf("Flower_Pot_Long_Wall_White");
        var potGuid = BlockIds.WithFnv(potId).ToString("D");

        foreach (var bad in new[] { "material_t1_wood_logs", $"0x{woodId:x8}", $"0X{woodId:X8}", woodId.ToString(), woodGuid })
        {
            Assert.Equal(false, StationModels.Shipped(bad, build));
            var err = Assert.Throws<BlockError>(() => Lower(Ledger("sel"), "f", new StationBlock
            {
                Name = "F", Kind = StationKind.Forge, Visual = new VisualBlock { Like = bad }
            }));
            Assert.Equal("visual.like", err.Field);
        }

        foreach (var good in new[] { "flower_pot_long_wall_white", $"0x{potId:x8}", $"0X{potId:X8}", potId.ToString(), potGuid })
        {
            Assert.Equal(true, StationModels.Shipped(good, build));
            var (_, st) = Lower(Ledger("sel"), "f", new StationBlock
            {
                Name = "F", Kind = StationKind.Forge, Visual = new VisualBlock { Like = good }
            });
            Assert.Equal("item:" + good, st["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());
        }

        // Unknown / external selectors stay indeterminate so runtime native checks handle them.
        Assert.Null(StationModels.Shipped("External_Mod_Prop", build));
        Assert.Null(StationModels.Shipped("0x00000001", build));
        Assert.Null(StationModels.Shipped(Guid.NewGuid().ToString("D"), build));
    }

    [Fact]
    public void Station_like_respects_hosted_build_and_live_registry_seam_and_boot_lowering_guard()
    {
        const string wood = "Material_T1_Wood_Logs";
        const string brazier = "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier";

        // Different hosted data build: shipped catalog must not falsely refuse.
        RunningGame.SetForTests(true, StationModels.ShippedBuild + 1);
        var (_, futureOk) = Lower(Ledger("build"), "f1", new StationBlock
        {
            Name = "F1", Kind = StationKind.Forge, Visual = new VisualBlock { Like = wood }
        });
        Assert.Equal("item:" + wood, futureOk["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());

        // Matching hosted data build: shipped catalog refuses.
        RunningGame.SetForTests(true, StationModels.ShippedBuild);
        Assert.Equal("visual.like", Assert.Throws<BlockError>(() => Lower(Ledger("build"), "f2", new StationBlock
        {
            Name = "F2", Kind = StationKind.Forge, Visual = new VisualBlock { Like = wood }
        })).Field);

        // Live registry takes priority over shipped catalog when not boot-lowering.
        var liveCalls = 0;
        StationModels.LiveHasModelForTests = item =>
        {
            liveCalls++;
            return item == brazier ? false : item == wood ? true : null;
        };
        Assert.Equal("visual.like", Assert.Throws<BlockError>(() => Lower(Ledger("live"), "f3", new StationBlock
        {
            Name = "F3", Kind = StationKind.Forge, Visual = new VisualBlock { Like = brazier }
        })).Field);
        var (_, liveAllowed) = Lower(Ledger("live"), "f4", new StationBlock
        {
            Name = "F4", Kind = StationKind.Forge, Visual = new VisualBlock { Like = wood }
        });
        Assert.Equal("item:" + wood, liveAllowed["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());
        Assert.Equal(2, liveCalls);

        // During boot lowering, live registry lookup is bypassed in favor of the shipped catalog.
        Lowered._bootLowering = true;
        var (_, bootAllowed) = Lower(Ledger("boot"), "f5", new StationBlock
        {
            Name = "F5", Kind = StationKind.Forge, Visual = new VisualBlock { Like = brazier }
        });
        Assert.Equal("item:" + brazier, bootAllowed["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());
        Assert.Equal(2, liveCalls);
    }

    [Fact]
    public void Sample_twins_json_cold_forge_lowers_with_borrowed_brazier_and_stripped_animation()
    {
        var twins = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SelfPath())!, "../../..", "mods/samples/StationBlocks/blocks/twins.json"));
        var doc = JsonNode.Parse(File.ReadAllText(twins))!.AsObject();
        var forgeJson = doc["stations"]!["cold-forge-json"]!.ToJsonString();
        var block = BlockJson.Parse<StationBlock>(forgeJson);
        var ledger = Ledger("station-blocks");
        var (hearth, _) = Lower(ledger, "warm-hearth-json", new ComfortBlock { Amount = 2, Category = ComfortCategory.Hearth, Range = 5, Warmth = 1 });
        ledger.Handles["warm-hearth-json"] = hearth;

        var (_, lowered) = Lower(ledger, "cold-forge-json", block);
        var tmpl = lowered["templates"]![0]!.AsObject();
        Assert.Equal("T1_Forge_Factory", tmpl["base"]!.GetValue<string>());
        Assert.Equal("item:Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier", tmpl["copyComponents"]!["ModelResource"]!.GetValue<string>());
        Assert.Equal(ExpectedRemovedAnimation, Removed(lowered));
        var refs = lowered["items"]![0]!["refs"]!;
        Assert.Equal("item:Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier", refs["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("item:Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier", refs["equipment.cursorSkinnedModel"]!.GetValue<string>());
    }

    // ---- station VFX conflicts and timed crafting-state toggle ----------------------------------------------------

    private static readonly Guid LanternVfx = Guid.Parse("0043def4-4a46-4df3-9c35-ded487281eb6");
    private static readonly Guid ForgeVfx = Guid.Parse("a35cea0b-a516-471e-9cc2-12237b987c39");
    private static readonly Guid RunningSoundGuid = Guid.Parse("633cc47d-51a7-446c-b980-63333e58231c");

    [Fact]
    public void Station_refuses_processing_running_vfx_combined_with_light_or_visual_vfx_including_parts_and_game_templates()
    {
        var mod = TheBlocks.ModFor($"vfx-conflict-{Guid.NewGuid():N}", () => 7);
        (mod.ManifestClients, mod.OwnedByMod) = ("mod", true);
        var (procPart, _) = Lower(mod, "hot-proc", new ProcessingBlock
        {
            Slots = 12,
            Running = new RunningBlock { Vfx = VfxRef.Game("T1_Forge_Factory") },
        });
        var (lookPart, _) = Lower(mod, "glow-look", new VisualBlock
        {
            Like = "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier",
            Vfx = VfxRef.Game("Prop_Torch01_Wall_On_Craftable"),
        });
        var (ownVfx, _) = Lower(mod, "ember-glow", new VfxBlock { Light = new LightBlock { Color = "#ff8040", Radius = 6f, Brightness = 3f } });
        mod.Handles["hot-proc"] = procPart;
        mod.Handles["glow-look"] = lookPart;
        mod.Handles["ember-glow"] = ownVfx;

        // Valid single templated Processing part (no Light / Visual.Vfx) still lowers cleanly.
        var (_, validPartLow, _) = Compiler.Lower(mod, "ok-proc", new StationBlock
        {
            Name = "OK Proc",
            Processing = (BlockHandle<ProcessingBlock>)procPart,
        });
        validPartLow.RunAfterCommitForTests();
        Assert.Equal("none", validPartLow.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        Assert.Single(validPartLow.VfxLates);
        Assert.Empty(mod.Warnings);

        // Inline GUID Running.Vfx + Light
        var err1 = Assert.Throws<BlockError>(() => Lower(mod, "s1", new StationBlock
        {
            Name = "S1", Kind = StationKind.Forge,
            Processing = new ProcessingBlock { Running = new RunningBlock { Vfx = ForgeVfx.ToString() } },
            Light = LanternVfx.ToString(),
        }));
        Assert.Equal("light", err1.Field);
        Assert.Contains("processing.running.vfx", err1.Problem, StringComparison.OrdinalIgnoreCase);

        // Inline Running.Vfx + Visual.Vfx
        var err2 = Assert.Throws<BlockError>(() => Lower(mod, "s2", new StationBlock
        {
            Name = "S2", Kind = StationKind.DryingRack,
            Processing = new ProcessingBlock { Running = new RunningBlock { Vfx = (BlockHandle<VfxBlock>)ownVfx } },
            Visual = new VisualBlock { Vfx = LanternVfx.ToString() },
        }));
        Assert.Equal("visual.vfx", err2.Field);
        Assert.Contains("processing.running.vfx", err2.Problem, StringComparison.OrdinalIgnoreCase);

        // Part-referenced Processing (with game:<template> VFX) + Light (game:<template> VFX)
        var err3 = Assert.Throws<BlockError>(() => Lower(mod, "s3", new StationBlock
        {
            Name = "S3", Kind = StationKind.Forge,
            Processing = "hot-proc",
            Light = VfxRef.Game("Prop_Torch01_Wall_On_Craftable"),
        }));
        Assert.Equal("light", err3.Field);
        Assert.Contains("processing.running.vfx", err3.Problem, StringComparison.OrdinalIgnoreCase);

        // Part-referenced Processing + Part-referenced Visual (both game:<template> VFX), default kind (DryingRack)
        var err4 = Assert.Throws<BlockError>(() => Lower(mod, "s4", new StationBlock
        {
            Name = "S4",
            Processing = (BlockHandle<ProcessingBlock>)procPart,
            Visual = (BlockHandle<VisualBlock>)lookPart,
        }));
        Assert.Equal("visual.vfx", err4.Field);
        Assert.Contains("processing.running.vfx", err4.Problem, StringComparison.OrdinalIgnoreCase);

        // JSON form with templated/referenced parts also refuses before registration
        var jsonBlock = BlockJson.Parse<StationBlock>("""
            { "name": "S5", "kind": "drying-rack", "processing": "hot-proc", "light": "game:Prop_Torch01_Wall_On_Craftable" }
            """);
        var err5 = Assert.Throws<BlockError>(() => Lower(mod, "s5", jsonBlock));
        Assert.Equal("light", err5.Field);

        // All three set (Processing.Running.Vfx + Light + Visual.Vfx)
        var err6 = Assert.Throws<BlockError>(() => Lower(mod, "s6", new StationBlock
        {
            Name = "S6", Kind = StationKind.Forge,
            Processing = "hot-proc",
            Light = LanternVfx.ToString(),
            Visual = "glow-look",
        }));
        Assert.Equal("visual.vfx", err6.Field);

        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Timed_station_single_light_or_visual_vfx_keeps_working_with_actionable_warning_and_manual_benches_stay_clean()
    {
        var mod = Ledger("vfx-warn");
        var (glowLook, _) = Lower(mod, "glow-look", new VisualBlock { Vfx = LanternVfx.ToString() });
        mod.Handles["glow-look"] = glowLook;

        // Manual stations (Workbench, Carpenter, Kitchen, and default Kind=null without Processing) stay clean (steady light, no warning).
        foreach (var (name, kind) in new (string, StationKind?)[]
        {
            ("bench-default", null),
            ("bench-wb", StationKind.Workbench),
            ("bench-carp", StationKind.Carpenter),
            ("bench-kitchen", StationKind.Kitchen),
        })
        {
            var (_, lowLight, _) = Compiler.Lower(mod, name + "-light", new StationBlock { Name = name, Kind = kind, Light = LanternVfx.ToString() });
            lowLight.RunAfterCommitForTests();
            Assert.Equal(LanternVfx.ToString(), lowLight.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
            Assert.Contains("VfxComponent", lowLight.Json["templates"]![0]!["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Contains("VfxComponentResource", lowLight.Json["templates"]![0]!["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal(1, lowLight.Json["templates"]![0]!["fields"]!["VfxComponent.attachmentOffset.orientationOffset.w"]!.GetValue<int>());

            var (_, lowLook, _) = Compiler.Lower(mod, name + "-vfx", new StationBlock { Name = name, Kind = kind, Visual = "glow-look" });
            lowLook.RunAfterCommitForTests();
            Assert.Equal(LanternVfx.ToString(), lowLook.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        }
        Assert.Empty(mod.Warnings);

        // Plain prop with Light stays clean (no station toggle warning).
        var (_, propLow, _) = Compiler.Lower(mod, "lamp-prop", new PropBlock
        {
            Name = "Lamp", Visual = new VisualBlock { Like = "Prop_Decoration_T2_Vase_Clay_01" }, Light = LanternVfx.ToString()
        });
        propLow.RunAfterCommitForTests();
        Assert.Empty(mod.Warnings);

        // Timed station (DryingRack, including Nova's kind with slots=12) with Light alone STILL lowers cleanly AND warns.
        var (_, timedLight, _) = Compiler.Lower(mod, "essence-forge", new StationBlock
        {
            Name = "Essence Forge", Kind = StationKind.DryingRack,
            Processing = new ProcessingBlock { Slots = 12 },
            Light = VfxRef.Game("Prop_Torch01_Wall_On_Craftable"),
        });
        Assert.Equal("none", timedLight.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        Assert.Single(timedLight.VfxLates);
        Assert.Empty(mod.Warnings); // not emitted until commit
        timedLight.RunAfterCommitForTests();
        var wLight = Assert.Single(mod.Warnings);
        Assert.Contains("station essence-forge", wLight, StringComparison.Ordinal);
        Assert.Contains("light", wLight, StringComparison.Ordinal);
        Assert.Contains("drying-rack", wLight, StringComparison.Ordinal);
        Assert.Contains("processing.running.vfx", wLight, StringComparison.Ordinal);

        // Deduplicated on repeat commit.
        timedLight.RunAfterCommitForTests();
        Assert.Single(mod.Warnings);

        // Timed station with Visual.Vfx alone (via reusable VisualBlock part) STILL lowers cleanly AND warns.
        var (_, timedVisual, _) = Compiler.Lower(mod, "glowing-forge", new StationBlock
        {
            Name = "Glowing Forge", Kind = StationKind.Forge,
            Visual = "glow-look",
        });
        timedVisual.RunAfterCommitForTests();
        Assert.Equal(2, mod.Warnings.Count);
        Assert.Contains("station glowing-forge", mod.Warnings[1], StringComparison.Ordinal);
        Assert.Contains("visual.vfx", mod.Warnings[1], StringComparison.Ordinal);
        Assert.Contains("forge", mod.Warnings[1], StringComparison.Ordinal);

        // Default Kind=null with Processing (defaults to DryingRack) + Running.Sound alone + Light: no error, keeps sound + light, warns once.
        var (_, soundAndLight, _) = Compiler.Lower(mod, "humming-rack", new StationBlock
        {
            Name = "Humming Rack",
            Processing = new ProcessingBlock { Running = new RunningBlock { Sound = RunningSoundGuid } },
            Light = LanternVfx.ToString(),
        });
        Assert.Equal(RunningSoundGuid.ToString(), soundAndLight.Json["templates"]![0]!["fields"]!["FactoryStationClient.soundLoopRunning"]!.GetValue<string>());
        Assert.Equal(LanternVfx.ToString(), soundAndLight.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        soundAndLight.RunAfterCommitForTests();
        Assert.Equal(3, mod.Warnings.Count);

        // Refused timed station (invalid recipe) leaves NO warning behind.
        var before = mod.Warnings.Count;
        Assert.Equal("recipes[0].seconds", Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad-timed", new StationBlock
        {
            Name = "Bad", Kind = StationKind.Forge, Light = LanternVfx.ToString(),
            Recipes = [new RecipeBlock { Output = "Material_T1_Metal_Sheets", Needs = { ["Material_T1_Metal_Scraps"] = 1 }, Seconds = -1 }],
        })).Field);
        Assert.Equal(before, mod.Warnings.Count);
    }

    [Fact]
    public void Timed_station_running_vfx_and_running_sound_alone_lower_cleanly_including_loom_vfx_components()
    {
        var mod = Ledger("running-clean");

        // Running.Sound alone: no VFX components added, no warnings.
        var (_, soundOnly, _) = Compiler.Lower(mod, "quiet-forge", new StationBlock
        {
            Name = "Quiet Forge", Kind = StationKind.Forge,
            Processing = new ProcessingBlock { Running = new RunningBlock { Sound = RunningSoundGuid } },
        });
        soundOnly.RunAfterCommitForTests();
        Assert.Equal(RunningSoundGuid.ToString(), soundOnly.Json["templates"]![0]!["fields"]!["FactoryStationClient.soundLoopRunning"]!.GetValue<string>());
        Assert.Null(soundOnly.Json["templates"]![0]!["addComponents"]);
        Assert.Null(soundOnly.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]);

        // Running.Vfx alone across timed kinds including Loom (T4_Loom_Factory lacks starter VfxComponent/VfxComponentResource).
        foreach (var kind in new[] { StationKind.Forge, StationKind.DryingRack, StationKind.Loom })
        {
            var (_, runningVfx, _) = Compiler.Lower(mod, $"run-{kind.Key}", new StationBlock
            {
                Name = $"Run {kind.Key}", Kind = kind,
                Processing = new ProcessingBlock { Slots = 12, Running = new RunningBlock { Vfx = ForgeVfx.ToString() } },
            });
            runningVfx.RunAfterCommitForTests();
            var tmpl = runningVfx.Json["templates"]![0]!;
            var added = tmpl["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
            Assert.Contains("VfxComponent", added);
            Assert.Contains("VfxComponentResource", added);
            Assert.Equal(1, tmpl["fields"]!["VfxComponent.attachmentOffset.orientationOffset.w"]!.GetValue<int>());
            Assert.Equal(ForgeVfx.ToString(), tmpl["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        }

        // Running.Vfx + Running.Sound together, with game:<template> VFX: clean, zero warnings.
        var (_, both, _) = Compiler.Lower(mod, "run-both", new StationBlock
        {
            Name = "Run Both", Kind = StationKind.DryingRack,
            Processing = new ProcessingBlock
            {
                GoesOutInRain = false,
                Running = new RunningBlock { Sound = RunningSoundGuid, Vfx = VfxRef.Game("T1_Forge_Factory") },
            },
        });
        both.RunAfterCommitForTests();
        Assert.Equal(RunningSoundGuid.ToString(), both.Json["templates"]![0]!["fields"]!["FactoryStationClient.soundLoopRunning"]!.GetValue<string>());
        Assert.Equal("none", both.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        Assert.Single(both.VfxLates);
        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Blank_item_prefix_in_visual_model_is_refused()
    {
        foreach (var bad in new[] { "item:", "item:   " })
        {
            var err = Assert.Throws<BlockError>(() => Lower(Ledger("blank-item"), "f", new StationBlock
            {
                Name = "F", Kind = StationKind.Forge, Visual = new VisualBlock { Model = bad }
            }));
            Assert.Equal("visual.model", err.Field);
        }
    }

    [Theory]
    [InlineData("forge")]
    [InlineData("grinder")]
    [InlineData("tannery")]
    [InlineData("table-saw")]
    [InlineData("loom")]
    public void Animated_starters_with_brazier_item_model_or_like_preserve_collision_and_gameplay(string kindKey)
    {
        const string brazier = "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier";
        var kind = StationKind.All.Single(k => k.Key == kindKey);
        var baseBlock = new StationBlock
        {
            Name = "Custom " + kindKey,
            Kind = kind,
            Processing = new ProcessingBlock { Slots = 14, GoesOutInRain = false },
            Comfort = new ComfortBlock { Amount = 2, Category = ComfortCategory.Hearth },
            Recipes = [new RecipeBlock { Seconds = 5, Burns = { ["Material_T1_Charcoal"] = 1 }, Needs = { ["Material_T1_Metal_Scraps"] = 2 }, Output = "Material_T1_Metal_Sheets" }],
        };
        var plain = Lower(Ledger("pres"), "s", baseBlock).Json;
        var byLike = Lower(Ledger("pres"), "s", baseBlock with { Visual = new VisualBlock { Like = brazier } }).Json;
        var byItemModel = Lower(Ledger("pres"), "s", baseBlock with { Visual = new VisualBlock { Model = "item:" + brazier } }).Json;

        foreach (var variant in new[] { byLike, byItemModel })
        {
            var tmpl = variant["templates"]![0]!.AsObject();
            Assert.Equal(kind.Template, tmpl["base"]!.GetValue<string>());
            Assert.Equal(kind.Item, variant["items"]![0]!["base"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(plain["templates"]![0]!["fields"], tmpl["fields"]));
            Assert.True(JsonNode.DeepEquals(plain["workshop"], variant["workshop"]));
            Assert.True(JsonNode.DeepEquals(plain["recipes"], variant["recipes"]));
            Assert.Equal(ExpectedRemovedAnimation, Removed(variant));
            // Starter collision and placement colliders stay untouched.
            Assert.DoesNotContain(tmpl["fields"]!.AsObject().Select(kv => kv.Key), k => k.StartsWith("ColliderResourceComponent", StringComparison.Ordinal));
            Assert.DoesNotContain(variant["items"]![0]!["fields"]!.AsObject().Select(kv => kv.Key), k => k.StartsWith("equipment.placement", StringComparison.Ordinal));
        }

        // Visual.Like copies ONLY ModelResource (not Brazier's VfxComponent/ClientToggleState/Collider) and copies both cursor refs.
        var likeCopy = byLike["templates"]![0]!["copyComponents"]!.AsObject();
        Assert.Equal(["ModelResource"], likeCopy.Select(kv => kv.Key).ToArray());
        Assert.Equal("item:" + brazier, likeCopy["ModelResource"]!.GetValue<string>());
        Assert.Equal("item:" + brazier, byLike["items"]![0]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("item:" + brazier, byLike["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

        // Visual.Model = "item:..." uses templateRules iconModel without borrowing the placed template.
        Assert.Null(byItemModel["templates"]![0]!["copyComponents"]);
        Assert.Equal($"item:{brazier}.iconModel", byItemModel["templateRules"]!["ModelResource.model"]!.GetValue<string>());
        Assert.Equal($"item:{brazier}.iconModel", byItemModel["items"]![0]!["refs"]!["iconModel"]!.GetValue<string>());
        Assert.Equal($"item:{brazier}.iconModel", byItemModel["items"]![0]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("none", byItemModel["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

        // Station still refuses custom Collider / Colliders to protect starter collision.
        Assert.Equal("collider", Assert.Throws<BlockError>(() => Lower(Ledger("pres"), "bad-col", baseBlock with
        {
            Visual = new VisualBlock { Like = brazier },
            Collider = new BoxCollider { Size = new(1, 1, 1) },
        })).Field);
    }

    [Fact]
    public void Rigid_drying_rack_with_forge_menu_and_brazier_look_or_item_model_preserves_collision_menu_and_gameplay()
    {
        const string brazier = "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier";
        var baseRack = new StationBlock
        {
            Name = "Essence Forge",
            Kind = StationKind.DryingRack,
            Menu = new MenuBlock { Like = StationKind.Forge },
            Processing = new ProcessingBlock { Slots = 12 },
            Recipes = [new RecipeBlock { Seconds = 10, Needs = { ["Material_T1_Metal_Scraps"] = 1 }, Output = "Material_T1_Metal_Sheets" }],
        };
        var plain = Lower(Ledger("rack"), "essence", baseRack).Json;
        var byLike = Lower(Ledger("rack"), "essence", baseRack with { Visual = new VisualBlock { Like = brazier } }).Json;
        var byModel = Lower(Ledger("rack"), "essence", baseRack with { Visual = new VisualBlock { Model = "item:" + brazier } }).Json;

        Assert.Empty(Removed(plain));
        foreach (var variant in new[] { plain, byLike, byModel })
        {
            Assert.Equal("T1_Drying_Rack_Factory", variant["templates"]![0]!["base"]!.GetValue<string>());
            Assert.Equal("Prop_Production_T1_Drying_Rack", variant["items"]![0]!["base"]!.GetValue<string>());
            Assert.Equal(StationKind.Forge.Workshop, variant["workshop"]!["menu"]!.GetValue<string>());
            Assert.True(variant["workshop"]!["own"]!.GetValue<bool>());
            Assert.Equal(StationKind.Forge.Workshop, variant["recipes"]![0]!["menu"]!.GetValue<string>());
            Assert.Equal(10.0, variant["recipes"]![0]!["seconds"]!.GetValue<double>());
            var fields = variant["templates"]![0]!["fields"]!.AsObject();
            Assert.Equal(12, fields["InventorySetup.genericSlotCount"]!.GetValue<int>());
            Assert.Equal(12, fields["InventorySetup.availableSlotCount"]!.GetValue<int>());
            Assert.Equal(fields["Crafting.workshopId"]!.GetValue<uint>(), fields["CraftingInteraction.workshopId"]!.GetValue<uint>());
            Assert.True(JsonNode.DeepEquals(plain["templates"]![0]!["fields"], fields));
        }

        Assert.Equal("item:" + brazier, byLike["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());
        Assert.Equal("item:" + brazier, byLike["items"]![0]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("item:" + brazier, byLike["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

        Assert.Null(byModel["templates"]![0]!["copyComponents"]);
        Assert.Equal($"item:{brazier}.iconModel", byModel["templateRules"]!["ModelResource.model"]!.GetValue<string>());
        Assert.Equal($"item:{brazier}.iconModel", byModel["items"]![0]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("none", byModel["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

        // Shared workshop (OwnWorkshop = false) with Menu.Like = Forge keeps DryingRack's Crafting workshop and opens Forge's menu.
        var shared = Lower(Ledger("rack"), "shared", new StationBlock
        {
            Name = "Shared Rack",
            Kind = StationKind.DryingRack,
            OwnWorkshop = false,
            Menu = new MenuBlock { Like = StationKind.Forge },
            Visual = new VisualBlock { Like = brazier },
        }).Json;
        var sharedFields = shared["templates"]![0]!["fields"]!.AsObject();
        Assert.Null(sharedFields["Crafting.workshopId"]);
        Assert.Equal(Convert.ToUInt32(StationKind.Forge.Workshop, 16), sharedFields["CraftingInteraction.workshopId"]!.GetValue<uint>());
        Assert.Equal(StationKind.DryingRack.Workshop, shared["workshop"]!["station"]!.GetValue<string>());
        Assert.Equal(StationKind.Forge.Workshop, shared["workshop"]!["menu"]!.GetValue<string>());
    }

    [Fact]
    public void Docs_workbench_light_and_timed_ember_rack_examples_lower_cleanly_in_csharp_and_json()
    {
        var mod = Ledger("docs-examples");
        var litBenchCs = new StationBlock
        {
            Name = "Lit Workbench", Kind = StationKind.Workbench,
            Light = VfxRef.Game("Prop_Torch01_Wall_On_Craftable"),
        };
        var emberRackCs = new StationBlock
        {
            Name = "Ember Rack", Kind = StationKind.DryingRack,
            Visual = new VisualBlock { Like = "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier" },
            Menu = new MenuBlock { Like = StationKind.Forge },
            Processing = new ProcessingBlock { Slots = 12, Running = new RunningBlock { Vfx = VfxRef.Game("T1_Forge_Factory") } },
            Recipes = [new RecipeBlock { Seconds = 10, Needs = { ["Material_T1_Metal_Scraps"] = 1 }, Output = "Material_T1_Metal_Sheets" }],
        };
        var litBenchJson = BlockJson.Parse<StationBlock>("""
            { "name": "Lit Workbench", "kind": "workbench", "light": "game:Prop_Torch01_Wall_On_Craftable" }
            """);
        var emberRackJson = BlockJson.Parse<StationBlock>("""
            { "name": "Ember Rack", "kind": "drying-rack",
              "visual": { "like": "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier" },
              "menu": { "like": "forge" },
              "processing": { "slots": 12, "running": { "vfx": "game:T1_Forge_Factory" } },
              "recipes": [ { "seconds": 10, "needs": { "Material_T1_Metal_Scraps": 1 }, "output": "Material_T1_Metal_Sheets" } ] }
            """);

        var (_, benchA, _) = Compiler.Lower(mod, "lit-bench", litBenchCs);
        var (_, benchB, _) = Compiler.Lower(mod, "lit-bench", litBenchJson);
        benchA.RunAfterCommitForTests();
        benchB.RunAfterCommitForTests();
        Assert.True(JsonNode.DeepEquals(benchA.Json, benchB.Json));
        Assert.Equal("Craftingstation_Workbench", benchA.Json["templates"]![0]!["base"]!.GetValue<string>());
        Assert.Single(benchA.VfxLates);

        var (_, rackA, _) = Compiler.Lower(mod, "ember-rack", emberRackCs);
        var (_, rackB, _) = Compiler.Lower(mod, "ember-rack", emberRackJson);
        rackA.RunAfterCommitForTests();
        rackB.RunAfterCommitForTests();
        Assert.True(JsonNode.DeepEquals(rackA.Json, rackB.Json));
        Assert.Equal("T1_Drying_Rack_Factory", rackA.Json["templates"]![0]!["base"]!.GetValue<string>());
        Assert.Equal(StationKind.Forge.Workshop, rackA.Json["workshop"]!["menu"]!.GetValue<string>());
        Assert.Equal("item:Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier", rackA.Json["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());
        Assert.Single(rackA.VfxLates);

        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Every_timed_station_kind_warns_on_light_and_every_manual_kind_stays_clean()
    {
        var mod = Ledger("all-kinds-light");
        var timedCount = 0;
        foreach (var kind in StationKind.All)
        {
            var (_, low, _) = Compiler.Lower(mod, "s-" + kind.Key, new StationBlock { Name = kind.Key, Kind = kind, Light = LanternVfx.ToString() });
            low.RunAfterCommitForTests();
            if (kind.Timed) timedCount++;
        }
        Assert.Equal(12, timedCount);
        Assert.Equal(timedCount, mod.Warnings.Count);
        Assert.All(StationKind.All.Where(k => !k.Timed),
            manual => Assert.DoesNotContain(mod.Warnings, w => w.Contains($"station s-{manual.Key}", StringComparison.Ordinal)));
    }

    [Fact]
    public void Animated_starters_keep_animation_on_own_starter_like_and_strip_on_part_visual_or_item_model_override()
    {
        const string brazier = "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier";
        var mod = Ledger("anim-parts");
        var (likePart, _) = Lower(mod, "brazier-like", new VisualBlock { Like = brazier });
        var (modelPart, _) = Lower(mod, "brazier-model", new VisualBlock { Model = "item:" + brazier });
        mod.Handles["brazier-like"] = likePart;
        mod.Handles["brazier-model"] = modelPart;

        foreach (var kindKey in new[] { "forge", "grinder", "tannery", "table-saw", "loom" })
        {
            var kind = StationKind.All.Single(k => k.Key == kindKey);
            var ownStarter = Lower(mod, "own-" + kindKey, new StationBlock
            {
                Name = "Own " + kindKey, Kind = kind,
                Visual = new VisualBlock { Like = kind.Item.ToLowerInvariant() },
            }).Json;
            Assert.Empty(Removed(ownStarter));

            var viaLikePart = Lower(mod, "lp-" + kindKey, new StationBlock { Name = "LP", Kind = kind, Visual = "brazier-like" }).Json;
            Assert.Equal(ExpectedRemovedAnimation, Removed(viaLikePart));
            Assert.Equal("item:" + brazier, viaLikePart["templates"]![0]!["copyComponents"]!["ModelResource"]!.GetValue<string>());

            var viaModelPart = Lower(mod, "mp-" + kindKey, new StationBlock { Name = "MP", Kind = kind, Visual = "brazier-model" }).Json;
            Assert.Equal(ExpectedRemovedAnimation, Removed(viaModelPart));
            Assert.Equal($"item:{brazier}.iconModel", viaModelPart["templateRules"]!["ModelResource.model"]!.GetValue<string>());
            Assert.Equal("none", viaModelPart["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

            // Explicit Visual.Model takes priority over Visual.Like on animated starters.
            var both = Lower(mod, "both-" + kindKey, new StationBlock
            {
                Name = "Both", Kind = kind,
                Visual = new VisualBlock { Like = "Material_T1_Wood_Logs", Model = "item:" + brazier },
            }).Json;
            Assert.Equal(ExpectedRemovedAnimation, Removed(both));
            Assert.Null(both["templates"]![0]!["copyComponents"]);
            Assert.Equal($"item:{brazier}.iconModel", both["templateRules"]!["ModelResource.model"]!.GetValue<string>());
            Assert.Equal("none", both["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());
        }
    }

    [Fact]
    public void Processing_part_validates_running_vfx_and_sound_at_define_time()
    {
        var mod = Ledger("proc-part-check");

        Assert.Equal("running.vfx", Assert.Throws<BlockError>(() => Lower(mod, "blank-vfx", new ProcessingBlock
        {
            Running = new RunningBlock { Vfx = "" },
        })).Field);
        Assert.Equal("running.vfx", Assert.Throws<BlockError>(() => Lower(mod, "missing-vfx", new ProcessingBlock
        {
            Running = new RunningBlock { Vfx = "no-such-vfx" },
        })).Field);
        Assert.Equal("running.vfx.loop", Assert.Throws<BlockError>(() => Lower(mod, "loop-vfx", new ProcessingBlock
        {
            Running = new RunningBlock { Vfx = new VfxRef("game:T1_Forge_Factory") { Loop = true } },
        })).Field);
        Assert.Equal("running.sound", Assert.Throws<BlockError>(() => Lower(mod, "blank-sound", new ProcessingBlock
        {
            Running = new RunningBlock { Sound = "   " },
        })).Field);

        var kilnOnly = new ModBlocks("proc-kiln-only", 1) { ManifestClients = "kiln", OwnedByMod = true };
        Assert.Equal("running.sound", Assert.Throws<BlockError>(() => Lower(kilnOnly, "own-sound", new ProcessingBlock
        {
            Running = new RunningBlock { Sound = "forge-hum" },
        })).Field);
        Assert.Equal("running.sound", Assert.Throws<BlockError>(() => Lower(mod, "missing-sound", new ProcessingBlock
        {
            Running = new RunningBlock { Sound = "no-such-cue" },
        })).Field);
        Assert.Equal("processing.running.sound", Assert.Throws<BlockError>(() => Lower(mod, "station-missing-sound", new StationBlock
        {
            Name = "Missing Sound", Kind = StationKind.Forge,
            Processing = new ProcessingBlock { Running = new RunningBlock { Sound = "unloaded-mod:hum" } },
        })).Field);

        // Valid reusable parts (GUID sound, defined SoundBlock cue with clients:mod, game:<template> VFX) still define cleanly.
        mod.Handles["forge-hum"] = new BlockHandle<SoundBlock>(mod.Id, "forge-hum", RunningSoundGuid, "forge-hum",
            new SoundBlock { Clips = ["audio/hum.wav"] });
        Lower(kilnOnly, "guid-sound", new ProcessingBlock { Running = new RunningBlock { Sound = RunningSoundGuid } });
        Lower(kilnOnly, "game-vfx", new ProcessingBlock { Running = new RunningBlock { Vfx = VfxRef.Game("T1_Forge_Factory") } });
        Lower(mod, "named-sound", new ProcessingBlock { Running = new RunningBlock { Sound = "forge-hum" } });
    }

    [Fact]
    public void Cross_mod_processing_and_visual_parts_resolve_owner_vfx_and_sound_and_preserve_conflicts()
    {
        var ownerId = $"part-owner-{Guid.NewGuid():N}";
        var owner = TheBlocks.ModFor(ownerId, () => 8);
        (owner.ManifestClients, owner.OwnedByMod) = ("mod", true);
        var (ember, _) = Lower(owner, "ember", new VfxBlock { Light = new LightBlock { Color = "#ff8040", Radius = 6f, Brightness = 3f } });
        owner.Handles["ember"] = ember;
        var customSoundGuid = Guid.Parse("77777777-8888-4999-8aaa-bbbbbbbbbbbb");
        owner.Handles["forge-hum"] = new BlockHandle<SoundBlock>(ownerId, "forge-hum", customSoundGuid, "forge-hum",
            new SoundBlock { Clips = ["audio/hum.wav"] });

        var (hotProc, _) = Lower(owner, "hot-proc", new ProcessingBlock
        {
            Slots = 10,
            Running = new RunningBlock { Vfx = "ember", Sound = "forge-hum" },
        });
        var (humOnly, _) = Lower(owner, "hum-only", new ProcessingBlock
        {
            Slots = 8,
            Running = new RunningBlock { Sound = "forge-hum" },
        });
        var (glowLook, _) = Lower(owner, "glow-look", new VisualBlock { Vfx = "ember" });
        owner.Handles["hot-proc"] = hotProc;
        owner.Handles["hum-only"] = humOnly;
        owner.Handles["glow-look"] = glowLook;

        var consumer = Ledger("part-consumer");

        // Cross-mod Processing part on Loom resolves owner's local VfxBlock and SoundBlock GUIDs and adds Loom VFX components.
        var (_, loomRun, _) = Compiler.Lower(consumer, "loom-run", new StationBlock
        {
            Name = "Loom Run", Kind = StationKind.Loom,
            Processing = $"{ownerId}:hot-proc",
        });
        loomRun.RunAfterCommitForTests();
        var loomTmpl = loomRun.Json["templates"]![0]!;
        Assert.Equal(ember.Guid.ToString(), loomTmpl["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        Assert.Equal(customSoundGuid.ToString(), loomTmpl["fields"]!["FactoryStationClient.soundLoopRunning"]!.GetValue<string>());
        Assert.Contains("VfxComponent", loomTmpl["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("VfxComponentResource", loomTmpl["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Cross-mod Sound-only Processing part on Loom adds no VFX components and emits no warnings.
        var (_, loomSound, _) = Compiler.Lower(consumer, "loom-sound", new StationBlock
        {
            Name = "Loom Sound", Kind = StationKind.Loom,
            Processing = $"{ownerId}:hum-only",
        });
        loomSound.RunAfterCommitForTests();
        Assert.Equal(customSoundGuid.ToString(), loomSound.Json["templates"]![0]!["fields"]!["FactoryStationClient.soundLoopRunning"]!.GetValue<string>());
        Assert.Null(loomSound.Json["templates"]![0]!["addComponents"]);

        // Cross-mod Visual part on manual Workbench resolves owner's local VfxBlock cleanly without warnings.
        var (_, benchGlow, _) = Compiler.Lower(consumer, "bench-glow", new StationBlock
        {
            Name = "Bench Glow", Kind = StationKind.Workbench,
            Visual = $"{ownerId}:glow-look",
        });
        benchGlow.RunAfterCommitForTests();
        Assert.Equal(ember.Guid.ToString(), benchGlow.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        Assert.Empty(consumer.Warnings);

        // Cross-mod conflict checks still refuse Processing.Running.Vfx + Light or Visual.Vfx.
        Assert.Equal("light", Assert.Throws<BlockError>(() => Lower(consumer, "bad-1", new StationBlock
        {
            Name = "Bad 1", Kind = StationKind.Forge,
            Processing = $"{ownerId}:hot-proc",
            Light = LanternVfx.ToString(),
        })).Field);
        Assert.Equal("visual.vfx", Assert.Throws<BlockError>(() => Lower(consumer, "bad-2", new StationBlock
        {
            Name = "Bad 2", Kind = StationKind.Forge,
            Processing = $"{ownerId}:hot-proc",
            Visual = $"{ownerId}:glow-look",
        })).Field);

        // Cross-mod Sound-only Processing + Visual.Vfx keeps both and warns once for timed station.
        var (_, humAndGlow, _) = Compiler.Lower(consumer, "hum-glow", new StationBlock
        {
            Name = "Hum Glow", Kind = StationKind.Forge,
            Processing = $"{ownerId}:hum-only",
            Visual = $"{ownerId}:glow-look",
        });
        humAndGlow.RunAfterCommitForTests();
        Assert.Equal(customSoundGuid.ToString(), humAndGlow.Json["templates"]![0]!["fields"]!["FactoryStationClient.soundLoopRunning"]!.GetValue<string>());
        Assert.Equal(ember.Guid.ToString(), humAndGlow.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        var warn = Assert.Single(consumer.Warnings);
        Assert.Contains("visual.vfx", warn, StringComparison.Ordinal);
        Assert.Contains("forge", warn, StringComparison.Ordinal);
    }

    [Fact]
    public void Fireplace_strips_starter_vfx_parameters_when_replacing_vfx_and_keeps_them_otherwise()
    {
        var mod = Ledger("fireplace-vfx");

        var plain = Lower(mod, "fp-plain", new StationBlock { Name = "FP Plain", Kind = StationKind.Fireplace }).Json;
        var soundOnly = Lower(mod, "fp-sound", new StationBlock
        {
            Name = "FP Sound", Kind = StationKind.Fireplace,
            Processing = new ProcessingBlock { Running = new RunningBlock { Sound = RunningSoundGuid } },
        }).Json;
        Assert.Empty(Removed(plain));
        Assert.Empty(Removed(soundOnly));

        var running = Lower(mod, "fp-run", new StationBlock
        {
            Name = "FP Run", Kind = StationKind.Fireplace,
            Processing = new ProcessingBlock { Running = new RunningBlock { Vfx = ForgeVfx.ToString() } },
        }).Json;
        Assert.Contains(Vfx.TemplateParametersComponent, Removed(running));
        Assert.DoesNotContain(Vfx.TemplateParametersComponent, running["templates"]![0]!["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()));

        var (_, litLow, _) = Compiler.Lower(mod, "fp-light", new StationBlock
        {
            Name = "FP Light", Kind = StationKind.Fireplace,
            Light = LanternVfx.ToString(),
        });
        litLow.RunAfterCommitForTests();
        Assert.Contains(Vfx.TemplateParametersComponent, Removed(litLow.Json));
        Assert.Single(mod.Warnings);

        var tinted = Lower(mod, "fp-tinted", new StationBlock
        {
            Name = "FP Tinted", Kind = StationKind.Fireplace,
            Processing = new ProcessingBlock
            {
                Running = new RunningBlock { Vfx = new VfxRef(ForgeVfx.ToString()) { Tint = "#4080ff" } },
            },
        }).Json;
        Assert.Contains(Vfx.TemplateParametersComponent, Removed(tinted));
        var added = tinted["templates"]![0]!["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains(Vfx.TemplateParametersComponent, added);
        Assert.Contains(Vfx.EntityParametersComponent, added);
    }

    [Fact]
    public void Loom_running_vfx_supports_game_template_and_parameterized_vfx_while_sound_only_adds_no_vfx()
    {
        var mod = Ledger("loom-vfx");
        var (ember, _) = Lower(mod, "ember", new VfxBlock { Light = new LightBlock { Color = "#ff8040", Radius = 6f, Brightness = 3f } });
        mod.Handles["ember"] = ember;

        var (_, loomGame, _) = Compiler.Lower(mod, "loom-game", new StationBlock
        {
            Name = "Loom Game", Kind = StationKind.Loom,
            Processing = new ProcessingBlock { Running = new RunningBlock { Vfx = VfxRef.Game("T1_Forge_Factory") } },
        });
        loomGame.RunAfterCommitForTests();
        var gameAdded = loomGame.Json["templates"]![0]!["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("VfxComponent", gameAdded);
        Assert.Contains("VfxComponentResource", gameAdded);
        Assert.Equal(1, loomGame.Json["templates"]![0]!["fields"]!["VfxComponent.attachmentOffset.orientationOffset.w"]!.GetValue<int>());
        Assert.Equal("none", loomGame.Json["templates"]![0]!["fields"]!["VfxComponentResource.vfx"]!.GetValue<string>());
        Assert.Single(loomGame.VfxLates);

        var (_, loomParam, _) = Compiler.Lower(mod, "loom-param", new StationBlock
        {
            Name = "Loom Param", Kind = StationKind.Loom,
            Processing = new ProcessingBlock
            {
                Running = new RunningBlock { Vfx = new VfxRef("ember") { Tint = "#4080ff", Size = 1.5f } },
            },
        });
        loomParam.RunAfterCommitForTests();
        var paramAdded = loomParam.Json["templates"]![0]!["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("VfxComponent", paramAdded);
        Assert.Contains("VfxComponentResource", paramAdded);
        Assert.Contains(Vfx.TemplateParametersComponent, paramAdded);
        Assert.Contains(Vfx.EntityParametersComponent, paramAdded);
        Assert.False(loomParam.Json["templates"]![0]!["fields"]!["VfxParametersOverwriteComponent.useVfxDefaultParameters"]!.GetValue<bool>());

        var (_, loomSound, _) = Compiler.Lower(mod, "loom-sound", new StationBlock
        {
            Name = "Loom Sound", Kind = StationKind.Loom,
            Processing = new ProcessingBlock { Running = new RunningBlock { Sound = RunningSoundGuid } },
        });
        loomSound.RunAfterCommitForTests();
        Assert.Null(loomSound.Json["templates"]![0]!["addComponents"]);
        Assert.Equal(RunningSoundGuid.ToString(), loomSound.Json["templates"]![0]!["fields"]!["FactoryStationClient.soundLoopRunning"]!.GetValue<string>());
        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Timed_station_warning_repeat_commit_does_not_redirty_report()
    {
        var mod = Ledger("warn-once");
        var (_, low, _) = Compiler.Lower(mod, "lit-forge", new StationBlock
        {
            Name = "Lit Forge", Kind = StationKind.Forge, Light = LanternVfx.ToString(),
        });
        mod.ReportDirty = false;
        low.RunAfterCommitForTests();
        Assert.Single(mod.Warnings);
        Assert.True(mod.ReportDirty);

        mod.ReportDirty = false;
        low.RunAfterCommitForTests();
        Assert.Single(mod.Warnings);
        Assert.False(mod.ReportDirty);
    }

    [Fact]
    public void Station_visual_model_trims_item_prefix_and_refuses_blank_like_with_explicit_model()
    {
        const string brazier = "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier";
        var mod = Ledger("visual-trim");

        var trimmed = Lower(mod, "trim-forge", new StationBlock
        {
            Name = "Trim Forge", Kind = StationKind.Forge,
            Visual = new VisualBlock { Model = $"item:  {brazier}  " },
        }).Json;
        Assert.Equal(ExpectedRemovedAnimation, Removed(trimmed));
        Assert.Equal($"item:{brazier}.iconModel", trimmed["templateRules"]!["ModelResource.model"]!.GetValue<string>());
        Assert.Equal($"item:{brazier}.iconModel", trimmed["items"]![0]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("none", trimmed["items"]![0]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

        foreach (var blank in new[] { "", "   " })
        {
            var err = Assert.Throws<BlockError>(() => Lower(mod, "blank-like", new StationBlock
            {
                Name = "Blank Like", Kind = StationKind.Forge,
                Visual = new VisualBlock { Like = blank, Model = "item:" + brazier },
            }));
            Assert.Equal("visual.like", err.Field);
        }
    }

    private static string SelfPath([CallerFilePath] string self = "") => self;
}
