// SPDX-License-Identifier: MIT
// Places on the player character and regions of the body (0.2.0-dev.33.34, experimental KILNX037): BodyPlaceBlock,
// BodyPartBlock with a place and what hides it, BodyRegionBlock and WornLook.HidesRegions, presets that name placed parts.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

#pragma warning disable KILNX037 // experimental body place blocks under test

[Collection("item icons")]
public sealed class BodyPlaceBlockTests : IDisposable
{
    private const string ModId = "places-test";

    private readonly Lowered.ILoweredSink? _priorSink = Lowered._sinkOverride;
    private readonly Action<IReadOnlyList<PlacedPartDef>> _priorPublish = BodyPlaceCatalog.Publish;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kiln-places-{Guid.NewGuid():N}");
    private readonly List<ModBlocks> _mods = [];
    private IReadOnlyList<PlacedPartDef> _published = [];

    public BodyPlaceBlockTests()
    {
        Lowered._sinkOverride = new NullSink();
        BodyPlaceCatalog.ResetForTests();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = defs => _published = defs;
    }

    public void Dispose()
    {
        foreach (var mod in _mods) mod.Reset();
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _priorPublish;
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
        Lowered._sinkOverride = _priorSink;
        try { Directory.Delete(_dir, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    private ModBlocks Mod(string id = ModId, string clients = "mod")
    {
        var mod = new ModBlocks(id, 3) { ManifestClients = clients, BootDirectory = _dir };
        Directory.CreateDirectory(_dir);
        _mods.Add(mod);
        return mod;
    }

    private void File_(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static WornLook Like => new() { Like = "VC_Hair_04_01_pixie" };

    private static string Hex(Guid g) => Convert.ToHexString(g.ToByteArray()).ToLowerInvariant();

    private static string[] Strings(JsonNode? node) => node!.AsArray().Select(n => (string)n!).ToArray();

    // ---- the sample ----

    [Fact]
    public void The_character_looks_samples_place_and_its_two_parts_compile()
    {
        // the runners build outside the checkout: the repository is found from this file, not from the test's folder
        File_("blocks/places.json", File.ReadAllBytes(Path.Combine(BlockRangeTests.Repo(), "mods", "samples", "CharacterLooks", "blocks", "places.json")));
        var mod = Mod("character-looks", "kiln");

        var loaded = BlockJson.LoadMod(mod, _dir);
        Assert.True(mod.Errors.Count == 0, string.Join(" | ", mod.Errors));
        Assert.Equal(3, loaded);

        Assert.Equal(["pixie-layer", "stubble-layer"], BodyPlaceCatalog.PartsOf("character-looks:layer").Select(p => p.Block));
    }

    // ---- kiln:bodyPlaces ----

    [Fact]
    public void The_registry_gets_the_mods_places_and_how_many_parts_go_there()
    {
        var prior = BodyPlaceRegistry.Give;
        var given = new List<string>();
        string? refuse = "no declared registry here, not here";
        BodyPlaceRegistry.ResetForTests();
        BodyPlaceRegistry.Give = (_, entries) =>
        {
            if (refuse is { } why) return why;
            given.Add(entries.ToJsonString());
            return null;
        };
        try
        {
            BodyPlaceRegistry.Retry();   // no place of a mod's: the game's slots are the declaration's own
            Assert.Empty(given);

            var mod = Mod();
            Compiler.Define(mod, "back", new BodyPlaceBlock { Name = "Back" });
            Compiler.Define(mod, "pack", new BodyPartBlock { Name = "Pack", Place = "back", Look = Like });
            BodyPlaceRegistry.Retry();   // not taken: the same places are given again later
            refuse = null;
            BodyPlaceRegistry.Retry();
            Assert.Equal($$$"""{"{{{ModId}}}:back":{"game":false,"parts":1}}""", Assert.Single(given));
            BodyPlaceRegistry.Retry();
            Assert.Single(given);

            mod.Reset();
            BodyPlaceRegistry.Retry();
            Assert.Equal("{}", given[^1]);
        }
        finally
        {
            BodyPlaceRegistry.Give = prior;
            BodyPlaceRegistry.ResetForTests();
        }
    }

    // ---- where a part goes ----

    [Theory]
    [InlineData("{\"name\":\"P\",\"look\":{\"like\":\"VC_Hair_04_01_pixie\"}}", "part")]
    [InlineData("{\"name\":\"P\",\"part\":\"head\",\"place\":\"other:back\",\"look\":{\"like\":\"VC_Hair_04_01_pixie\"}}", "place")]
    public void Neither_part_nor_place_and_both_at_once_are_errors_that_name_both(string json, string field)
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Define(Mod(), "p", BlockJson.Parse<BodyPartBlock>(json)));
        Assert.Equal(field, e.Field);
        Assert.Contains("part", e.Message);
        Assert.Contains("place", e.Message);
    }

    [Fact]
    public void A_place_registers_and_a_part_names_it_by_a_short_or_a_full_name()
    {
        var mod = Mod();
        var back = Compiler.Define(mod, "back", BlockJson.Parse<BodyPlaceBlock>("""{ "name": "Back", "was": "spine" }"""));
        Assert.Equal($"{ModId}:spine", back.GameName);
        var place = BodyPlaceCatalog.FindPlace("back")!;
        Assert.Equal(($"{ModId}:spine", "Back"), (place.Key, place.Name));

        Compiler.Define(mod, "pack", new BodyPartBlock { Name = "Pack", Place = "back", Look = Like });
        Compiler.Define(mod, "far", new BodyPartBlock { Name = "Far", Place = "other-mod:back", Look = Like });
        // a full name by the block's name finds a place that keeps an older name
        Compiler.Define(mod, "also", new BodyPartBlock { Name = "Also", Place = $"{ModId}:back", Look = Like });

        Assert.Equal($"{ModId}:spine", (string?)mod.Lowered["pack"]["placedPart"]!["place"]);
        Assert.False(mod.Lowered["pack"]["worn"]!.AsObject().ContainsKey("bones"));
        Assert.Equal(["also", "pack"], BodyPlaceCatalog.PartsOf($"{ModId}:spine").Select(p => p.Block).Order());
        Assert.Equal("far", Assert.Single(BodyPlaceCatalog.PartsOf("other-mod:back")).Block);
        Assert.All(_published.Where(d => d.Item != BodyPlaceCatalog.FindPart("far")!.Item),
            d => Assert.Equal(BodyPlaceCatalog.NumberOf($"{ModId}:spine"), d.Place));
    }

    [Theory]
    [InlineData("nowhere", "no body place")]
    [InlineData("rock", "is no body place")]
    public void A_short_name_that_is_no_place_of_the_mod_is_an_error(string place, string says)
    {
        var mod = Mod();
        Compiler.Define(mod, "rock", new ItemBlock { Name = "Rock" });
        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "p", new BodyPartBlock { Name = "P", Place = place, Look = Like }));
        Assert.Equal("place", e.Field);
        Assert.Contains(says, e.Message);
    }

    [Fact]
    public void Two_names_with_one_number_the_second_is_refused_and_both_are_named()
    {
        const string first = "p229599", second = "p432382";
        Assert.Equal(BodyPlaceCatalog.NumberOf($"{ModId}:{first}"), BodyPlaceCatalog.NumberOf($"{ModId}:{second}"));
        var mod = Mod();
        Compiler.Define(mod, first, new BodyPlaceBlock { Name = "A" });
        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, second, new BodyPlaceBlock { Name = "B" }));
        Assert.Contains($"{ModId}:{first}", e.Message);
        Assert.Contains($"{ModId}:{second}", e.Message);
        Assert.Single(BodyPlaceCatalog.Places());
    }

    // ---- what a placed part is ----

    [Fact]
    public void A_placed_part_with_three_variants_gives_three_rows_and_is_in_no_slot()
    {
        var mod = Mod();
        Compiler.Define(mod, "back", new BodyPlaceBlock { Name = "Back" });
        var pack = Compiler.Define(mod, "pack", new BodyPartBlock
        {
            Name = "Pack",
            Place = "back",
            Look = new WornLook
            {
                Model = "models/pack.glb",
                Variants = { [Fit.Hood] = "models/pack_hood.glb", [Fit.Jaw01] = "models/pack_j1.glb", [Fit.Female | Fit.Hat] = "models/pack_fh.glb" },
            },
        });

        var lowered = mod.Lowered["pack"];
        var rows = lowered["worn"]!["visualModels"]!.AsArray();
        Assert.Equal(["Female+Hat", "Hood", "Jaw01"], rows.Select(r => string.Join("+", Strings(r!["mask"]))).ToArray());
        Assert.Null(lowered["bodyPart"]);

        var def = Assert.Single(_published);
        Assert.Equal([0u, (uint)(Fit.Female | Fit.Hat), (uint)Fit.Hood, (uint)Fit.Jaw01], def.Models.Select(m => m.Fits).ToArray());
        Assert.Equal(Compiler.WornModelGuid(ModId, "models/pack.glb"), def.Models[0].Model);
        Assert.All(def.Models, m => Assert.Equal(0u, m.BoneSet));
        Assert.Equal(pack.Id, def.Item);

        // the game's slots know nothing of it: their pickers would offer it for one of the game's parts
        Assert.Null(CharacterCatalog.Part(new LookItemRef(pack.Id)));
        Assert.DoesNotContain(CharacterCatalog.AllParts, p => p.Id.Value == pack.Id);
        Assert.Equal("Pack", BodyPlaceCatalog.PartByItem(pack.Id)!.Name);
    }

    [Fact]
    public void What_hides_a_placed_part_what_it_hides_and_its_gradient_reach_the_drawing_side()
    {
        var mod = Mod();
        Compiler.Define(mod, "back", new BodyPlaceBlock { Name = "Back" });
        Compiler.Define(mod, "cloak", BlockJson.Parse<BodyPartBlock>("""
            { "name": "Cloak", "place": "back", "hiddenWith": ["waist"], "hiddenBy": ["armorUpperBody", "shield"], "hiddenFor": ["hood"],
              "hideInFirstPerson": true, "gradient": "hair",
              "look": { "like": "VC_Hair_04_01_pixie", "hides": ["hair"], "fits": "hat" } }
            """));

        var def = Assert.Single(_published);
        Assert.Equal(1u << (int)BodyPart.Waist, def.HiddenWith);
        Assert.Equal(1u << (int)BodyPart.ArmorUpperBody | 1u << (int)BodyPart.Shield, def.HiddenBy);
        Assert.Equal((uint)Fit.Hood, def.HiddenFor);
        Assert.Equal(1u | 2u, def.Flags);
        Assert.Equal(1u << (int)BodyPart.Hair, def.Hides);
        Assert.Equal((uint)Fit.Hat, def.AddsFits);
        // a look that is like a game item draws that item's models
        Assert.Equal(Guid.Empty, Assert.Single(def.Models).Model);
        var placed = mod.Lowered["cloak"]["placedPart"]!;
        Assert.Equal(["BodyPart_Waist"], Strings(placed["hiddenWith"]));
        Assert.Equal("hair", (string?)placed["gradient"]);
    }

    [Fact]
    public void Fields_that_count_only_in_a_place_warn_on_a_part_in_a_slot()
    {
        var mod = Mod();
        Compiler.Define(mod, "p", new BodyPartBlock { Name = "P", Part = BodyPartSlot.Head, Look = Like, HiddenFor = Fit.Hood, HideInFirstPerson = true });
        Assert.Contains(mod.Warnings, w => w.Contains("hiddenFor", StringComparison.Ordinal));
        Assert.Contains(mod.Warnings, w => w.Contains("hideInFirstPerson", StringComparison.Ordinal));
        Assert.Empty(_published);
    }

    [Fact]
    public void A_placed_part_on_a_bone_set_carries_the_sets_number_and_may_attach_to_one_of_its_bones()
    {
        var mod = Mod();
        Compiler.Define(mod, "back", new BodyPlaceBlock { Name = "Back" });
        Compiler.Define(mod, "wing", new BodyPartBlock
        {
            Name = "Wing", Place = "back",
            Look = new WornLook { Model = "models/wing.glb", Bones = "wing-bones", Attach = "wing_root" },
        });
        Assert.Equal(BodyPlaceCatalog.NumberOf($"{ModId}:wing-bones"), Assert.Single(_published).Models[0].BoneSet);
        // the launcher reads the set's full name from the report; a look without bones has no key at all
        Assert.Equal($"{ModId}:wing-bones", (string?)mod.Lowered["wing"]["worn"]!["bones"]);
        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "no-model", new BodyPartBlock
            { Name = "N", Place = "back", Look = new WornLook { Like = "VC_Hair_04_01_pixie", Bones = "wing-bones" } }));
        Assert.Equal("bones", e.Field);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void In_one_of_the_games_slots_only_bones_that_swing_can_be_on_a_part(bool swingsOnly, bool refused)
    {
        // the cooked model says what its bone set is
        File_("models/tuft.glb", [1]);
        File_("assets/cooked/models_tuft.model.json", System.Text.Encoding.UTF8.GetBytes(
            $$"""{ "attach": "", "boneSet": { "name": "{{ModId}}:tuft-bones", "number": 77, "swingsOnly": {{(swingsOnly ? "true" : "false")}} } }"""));
        var mod = Mod();
        var part = new BodyPartBlock { Name = "Tuft", Part = BodyPartSlot.Hair, Look = new WornLook { Model = "models/tuft.glb", Bones = "tuft-bones" } };
        if (refused)
        {
            var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "tuft", part));
            Assert.Equal("look.bones", e.Field);
        }
        else Compiler.Define(mod, "tuft", part);
    }

    // ---- regions of the body ----

    private const string Ears = """
        { "name": "Ears", "of": "head", "volumes": [ { "center": [0.1, 1.733, -0.024], "radii": [0.034, 0.076, 0.056], "mirror": true } ] }
        """;

    [Fact]
    public void A_regions_shape_is_the_cooks_and_equal_regions_are_one_shape()
    {
        var block = BlockJson.Parse<BodyRegionBlock>(Ears);
        // the brief's test vector, which the cook (cook/region.py) has as a test too
        Assert.Equal("24aca0ccf5105602e5d154bff63ffaf5", Hex(Compiler.RegionShape(BodyPartSlot.Head, block.Volumes!, null, null)));

        var mod = Mod();
        Compiler.Define(mod, "ears", block);
        Compiler.Define(Mod("other-mod"), "their-ears", BlockJson.Parse<BodyRegionBlock>(Ears));
        var shape = BodyPlaceCatalog.Region($"{ModId}:ears")!.Shape;
        Assert.Equal("24aca0ccf5105602e5d154bff63ffaf5", Hex(shape));
        Assert.Equal(shape, BodyPlaceCatalog.Region("other-mod:their-ears")!.Shape);
        Assert.Equal(shape.ToString(), (string?)mod.Lowered["ears"]["bodyRegion"]!["shape"]);

        File_("models/mesh.glb", [1, 2, 3]);
        Compiler.Define(mod, "mesh", new BodyRegionBlock { Name = "M", Of = BodyPartSlot.Head, Volumes = block.Volumes, Model = "models/mesh.glb" });
        Compiler.Define(mod, "bone", new BodyRegionBlock { Name = "B", Of = BodyPartSlot.Head, Volumes = block.Volumes, Bone = "Head" });
        Assert.Equal(3, new[] { shape, BodyPlaceCatalog.Region($"{ModId}:mesh")!.Shape, BodyPlaceCatalog.Region($"{ModId}:bone")!.Shape }.Distinct().Count());
    }

    [Theory]
    [InlineData("{\"name\":\"R\",\"of\":\"head\"}", "volumes")]
    [InlineData("{\"name\":\"R\",\"of\":\"head\",\"volumes\":[{\"center\":[0,1],\"radii\":[1,1,1]}]}", "volumes[0].center")]
    [InlineData("{\"name\":\"R\",\"of\":\"head\",\"volumes\":[{\"center\":[0,1,0],\"radii\":[1,0,1]}]}", "volumes[0].radii")]
    [InlineData("{\"name\":\"R\",\"of\":\"head\",\"model\":\"models/none.glb\"}", "model")]
    [InlineData("{\"name\":\"R\",\"of\":\"head\",\"model\":\"models/mesh.obj\"}", "model")]
    public void A_region_that_cannot_be_made_names_the_field(string json, string field)
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Define(Mod(), "r", BlockJson.Parse<BodyRegionBlock>(json)));
        Assert.Equal(field, e.Field);
    }

    [Fact]
    public void A_look_hides_regions_in_a_place_in_a_slot_and_as_hair_and_armor_only_warns()
    {
        var mod = Mod();
        Compiler.Define(mod, "back", new BodyPlaceBlock { Name = "Back" });
        Compiler.Define(mod, "ears", BlockJson.Parse<BodyRegionBlock>(Ears));
        var shape = BodyPlaceCatalog.Region($"{ModId}:ears")!.Shape;
        var look = Like with { HidesRegions = ["ears", "other-mod:horns"] };

        var placed = Compiler.Define(mod, "placed", new BodyPartBlock { Name = "A", Place = "back", Look = look });
        // the other mod's region is not loaded: it has no shape yet
        Assert.Equal([shape], _published.Single(d => d.Item == placed.Id).Regions);
        var slot = Compiler.Define(mod, "slot", new BodyPartBlock { Name = "B", Part = BodyPartSlot.Head, Look = look });
        var hair = Compiler.Define(mod, "hair", new HairBlock { Name = "H", Look = look });
        foreach (var item in new[] { placed.Id, slot.Id, hair.Id })
            Assert.Equal([$"{ModId}:ears", "other-mod:horns"], BodyPlaceCatalog.RegionsOfItem(item).Regions);
        Assert.Equal([$"{ModId}:ears", "other-mod:horns"], Strings(mod.Lowered["slot"]["worn"]!["hidesRegions"]));
        Assert.DoesNotContain(mod.Warnings, w => w.Contains("hidesRegions", StringComparison.Ordinal));

        Compiler.Define(mod, "hat", new CosmeticBlock { Name = "Hat", Slot = CosmeticSlot.Head, Look = look });
        Assert.Contains(mod.Warnings, w => w.Contains("look.hidesRegions", StringComparison.Ordinal));

        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "bad",
            new BodyPartBlock { Name = "C", Part = BodyPartSlot.Head, Look = Like with { HidesRegions = ["nothing"] } }));
        Assert.Equal("look.hidesRegions[0]", e.Field);
    }

    [Fact]
    public void A_worn_effect_on_hair_or_a_body_part_warns_without_losing_the_gradient_check()
    {
        var mod = Mod();
        Compiler.Define(mod, "back", new BodyPlaceBlock { Name = "Back" });
        Compiler.Define(mod, "strand", new MaterialBlock { Gradient = true });
        var look = Like with { Vfx = "game:VFX_Dummy_Impact", Materials = new Dictionary<string, string> { ["*"] = "strand" } };
        Compiler.Define(mod, "tuft", new HairBlock { Name = "H", Look = look });
        Compiler.Define(mod, "beard", new BodyPartBlock { Name = "B", Part = BodyPartSlot.Beard, Look = look });
        Compiler.Define(mod, "braid", new BodyPartBlock { Name = "C", Place = "back", Look = look });
        Assert.Equal(3, mod.Warnings.Count(w => w.Contains("look.vfx", StringComparison.Ordinal)));
        Assert.Contains("braid", Assert.Single(mod.Warnings, w => w.Contains("gradient", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_material_that_takes_the_hair_colour_where_none_is_given_warns_and_the_other_way_round()
    {
        var mod = Mod();
        Compiler.Define(mod, "back", new BodyPlaceBlock { Name = "Back" });
        Compiler.Define(mod, "strand", new MaterialBlock { Kind = MaterialKind.Dithered, Gradient = true });
        Compiler.Define(mod, "cloth", new MaterialBlock { Kind = MaterialKind.Cloth });
        static WornLook Of(string material) => Like with { Materials = new Dictionary<string, string> { ["*"] = material } };
        string[] About(string block) => mod.Warnings.Where(w => w.Contains(block, StringComparison.Ordinal) && w.Contains("gradient", StringComparison.Ordinal)).ToArray();

        // where the game or the part gives it: nothing to say
        Compiler.Define(mod, "fine-hair", new HairBlock { Name = "H", Look = Of("strand") });
        Compiler.Define(mod, "fine-beard", new BodyPartBlock { Name = "B", Part = BodyPartSlot.Beard, Look = Of("strand") });
        Compiler.Define(mod, "fine-braid", new BodyPartBlock { Name = "C", Place = "back", Gradient = PartGradient.Hair, Look = Of("strand") });
        Compiler.Define(mod, "fine-cloth", new BodyPartBlock { Name = "D", Place = "back", Look = Of("cloth") });
        // a material of the game's, or one that isn't there yet: not known, so nothing either
        Compiler.Define(mod, "fine-game", new BodyPartBlock { Name = "E", Place = "back", Gradient = PartGradient.Hair, Look = Of("0fd4ae92-7fc6-44a9-8fe0-ff976b3559d1") });
        Compiler.Define(mod, "fine-later", new BodyPartBlock { Name = "F", Place = "back", Gradient = PartGradient.Hair, Look = Of("later") });
        Assert.Empty(About("fine-"));

        Compiler.Define(mod, "odd-braid", new BodyPartBlock { Name = "G", Place = "back", Look = Of("strand") });
        Compiler.Define(mod, "odd-chest", new BodyPartBlock { Name = "I", Part = BodyPartSlot.Chest, Look = Of("strand") });
        Compiler.Define(mod, "odd-hat", new CosmeticBlock { Name = "J", Slot = CosmeticSlot.Head, Look = Of("strand") });
        Compiler.Define(mod, "odd-cloth", new BodyPartBlock { Name = "K", Place = "back", Gradient = PartGradient.Beard, Look = Of("cloth") });
        foreach (var name in new[] { "odd-braid", "odd-chest", "odd-hat" }) Assert.Contains("\"strand\" takes the hair or beard colour", Assert.Single(About(name)));
        Assert.Contains("\"cloth\"", Assert.Single(About("odd-cloth")));
    }

    // ---- presets, the data files and unloading ----

    [Fact]
    public void A_preset_names_placed_parts_and_the_data_files_read_in_any_order()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "blocks"));
        // the preset and the part come before what they name
        File.WriteAllText(Path.Combine(_dir, "blocks", "a.json"), """
            { "format": 1,
              "characterPresets": { "scout": { "name": "Scout", "base": "Preset 08", "places": { "back": "pack" } } },
              "bodyParts": { "pack": { "name": "Pack", "place": "back", "look": { "like": "VC_Hair_04_01_pixie", "hidesRegions": ["ears"] } } } }
            """);
        File.WriteAllText(Path.Combine(_dir, "blocks", "b.json"), $$"""
            { "format": 1, "bodyPlaces": { "back": { "name": "Back" } }, "bodyRegions": { "ears": {{Ears}} } }
            """);
        var mod = Mod();
        Assert.Equal(4, BlockJson.LoadMod(mod, _dir));
        Assert.True(mod.Errors.Count == 0, string.Join(" | ", mod.Errors));

        var preset = CharacterCatalog.FindPreset($"{ModId}:scout")!;
        Assert.Equal($"{ModId}:pack", ModLooks.Preset(preset.Id.Value)!.Places![$"{ModId}:back"]);
        var look = CharacterLook.FromPreset(preset.Id);
        var worn = Assert.Single(look.Places);
        Assert.Equal($"{ModId}:back", worn.Key.Key);
        Assert.Equal(BodyPlaceCatalog.FindPart("pack")!.Item, worn.Value.Part.Value);

        mod.Reset();
        Assert.Empty(BodyPlaceCatalog.Places());
        Assert.Empty(BodyPlaceCatalog.Regions());
        Assert.Null(BodyPlaceCatalog.FindPart("pack"));
        Assert.Empty(_published);
    }

    [Fact]
    public void A_preset_that_names_a_part_for_no_place_is_an_error()
    {
        var mod = Mod();
        Compiler.Define(mod, "back", new BodyPlaceBlock { Name = "Back" });
        Compiler.Define(mod, "hat", new BodyPartBlock { Name = "Hat", Part = BodyPartSlot.Head, Look = Like });
        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "p", new CharacterPresetBlock
            { Name = "P", Base = "Preset 08", Places = new Dictionary<BodyPlaceRef, string> { ["back"] = "hat" } }));
        Assert.Equal("places.back", e.Field);
    }
}
