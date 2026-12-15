// SPDX-License-Identifier: MIT
// Station Visual.Like / Visual.Model lowering, animation stripping on model swap, cursor model refs,
// placed vs non-placed mod block resolution, and shipped/live donor validation.
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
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

    private static string SelfPath([CallerFilePath] string self = "") => self;
}
