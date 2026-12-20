// SPDX-License-Identifier: MIT
// A character preset's own body parts (KILNX037, v1-looks): CharacterPresetBlock.Parts resolved when the block compiles, to
// a bodyParts block of this mod or another's (by name, "mod:name" or its handle), one of the game's parts of the slot, or
// "none" (hidden), and kept with the preset (ModPreset.Parts, CharacterPresetInfo.Parts, its Look). A part that doesn't
// resolve, or is for another slot, is left out with the mod's error: the preset still loads and the slot is its base's.
using AffixBlockFace;
using Xunit;

#pragma warning disable KILNX037   // the character look API is experimental

namespace Kiln.BlockTests;

[Collection("item icons")]
public sealed class CharacterPresetPartsTests : IDisposable
{
    private const string Other = "preset-parts-other";
    private readonly Lowered.ILoweredSink? _priorSink = Lowered._sinkOverride;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kiln-preset-parts-{Guid.NewGuid():N}");

    public CharacterPresetPartsTests()
    {
        Lowered._sinkOverride = new NullSink();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    public void Dispose()
    {
        TheBlocks.ModFor(Other, () => 1).Reset();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
        Lowered._sinkOverride = _priorSink;
        try { Directory.Delete(_dir, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    private static ModBlocks Mod(string id = "preset-parts") => new(id, 1) { ManifestClients = "kiln" };

    private static BodyPartBlock Part(string name, BodyPartSlot slot, string like) =>
        new() { Name = name, Part = slot, Look = new WornLook { Like = like } };

    private static LookItemRef Game(BodyPartSlot slot, string debugName) =>
        CharacterCatalog.Parts(slot).Single(p => !p.IsMod && p.DebugName == debugName).Id;

    [Fact]
    public void A_presets_parts_resolve_to_its_mods_parts_the_games_and_none()
    {
        var mod = Mod();
        var horns = Compiler.Define(mod, "horns", Part("Horns", BodyPartSlot.Head, "VC_Body_Head_01_old"));
        var chest = Compiler.Define(mod, "scaled-chest", Part("Scaled Chest", BodyPartSlot.Chest, "VC_Body_Chest_Male_04_elder"));
        var preset = Compiler.Define(mod, "tiefling", new CharacterPresetBlock
        {
            Name = "Tiefling", Base = "Preset 08",
            Parts = new Dictionary<BodyPart, ItemRef>
            {
                [BodyPart.Head] = "horns",                                   // a block of the mod, by name
                [BodyPart.Chest] = chest,                                    // its handle
                [BodyPart.Hands] = "VC_Body_Hands_Male_04_elder",            // one of the game's hands
                [BodyPart.Feet] = "none",                                    // hidden
            },
        });
        Assert.True(mod.Errors.Count == 0, string.Join(" | ", mod.Errors));

        var want = new Dictionary<BodyPartSlot, LookItemRef>
        {
            [BodyPartSlot.Head] = new(horns.Id), [BodyPartSlot.Chest] = new(chest.Id),
            [BodyPartSlot.Hands] = Game(BodyPartSlot.Hands, "VC_Body_Hands_Male_04_elder"), [BodyPartSlot.Feet] = LookItemRef.None,
        };
        Assert.Equal(want.OrderBy(kv => kv.Key), ModLooks.Preset(preset.Id)!.Parts.OrderBy(kv => kv.Key));
        var info = CharacterCatalog.FindPreset($"{mod.Id}:tiefling")!;
        Assert.Equal(want.OrderBy(kv => kv.Key), info.Parts.OrderBy(kv => kv.Key));
        Assert.Equal(want.OrderBy(kv => kv.Key), info.Look.Parts.OrderBy(kv => kv.Key));
        Assert.Equal(CharacterCatalog.FindPreset("Preset 08")!.Hair, info.Look.Hair);

        // the lowered preset names each part (the launcher's catalog) and carries the resolved ids
        var lowered = mod.Lowered["tiefling"]["characterPreset"]!;
        Assert.Equal($"{mod.Id}.horns", (string?)lowered["parts"]!["Head"]);
        Assert.Equal("none", (string?)lowered["parts"]!["Feet"]);
        Assert.Equal($"0x{horns.Id:x8}", (string?)lowered["partItems"]!["Head"]);
        Assert.Equal($"0x{Game(BodyPartSlot.Hands, "VC_Body_Hands_Male_04_elder").Value:x8}", (string?)lowered["partItems"]!["Hands"]);
        Assert.Equal("0x00000000", (string?)lowered["partItems"]!["Feet"]);
    }

    [Fact]
    public void Another_mods_parts_are_the_same_items_by_name_or_by_handle()
    {
        var other = TheBlocks.ModFor(Other, () => 1);
        other.ManifestClients = "kiln";
        var horns = Compiler.Define(other, "horns", Part("Horns", BodyPartSlot.Head, "VC_Body_Head_01_old"));
        var feet = Compiler.Define(other, "hooves", Part("Hooves", BodyPartSlot.Feet, "VC_Body_Feet_Male_04_elder"));

        var mod = Mod();
        var preset = Compiler.Define(mod, "satyr", new CharacterPresetBlock
        {
            Name = "Satyr", Base = "Preset 07",
            Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = $"{Other}:horns", [BodyPart.Feet] = feet },
        });
        Assert.True(mod.Errors.Count == 0, string.Join(" | ", mod.Errors));
        var parts = ModLooks.Preset(preset.Id)!.Parts;
        Assert.Equal(new LookItemRef(horns.Id), parts[BodyPartSlot.Head]);
        Assert.Equal(new LookItemRef(feet.Id), parts[BodyPartSlot.Feet]);
        Assert.Equal(new LookItemRef(horns.Id), CharacterCatalog.FindPart(BodyPartSlot.Head, $"{Other}:horns")!.Id);   // the catalog's item
    }

    [Fact]
    public void A_part_that_doesnt_resolve_or_fit_its_slot_is_left_out_with_the_mods_error_and_the_preset_still_loads()
    {
        var mod = Mod();
        Compiler.Define(mod, "horns", Part("Horns", BodyPartSlot.Head, "VC_Body_Head_01_old"));
        Compiler.Define(mod, "ember", new CharacterColorBlock { Name = "Ember", Kind = CharacterColorKind.Skin, Color = "#b8452c" });
        Compiler.Define(mod, "braid", new HairBlock { Name = "Braid", Look = new WornLook { Like = "VC_Hair_04_01_pixie" } });
        var preset = Compiler.Define(mod, "odd", new CharacterPresetBlock
        {
            Name = "Odd", Base = "Preset 08",
            Parts = new Dictionary<BodyPart, ItemRef>
            {
                [BodyPart.Head] = "VC_Body_Head_01_old",          // fine: the game's head
                [BodyPart.Chest] = "horns",                       // a head on the chest
                [BodyPart.Hands] = "VC_Body_Feet_01",             // the game's feet on the hands
                [BodyPart.Feet] = "ember",                        // a colour
                [BodyPart.Neck] = "braid",                        // a hairstyle
                [BodyPart.Waist] = "no-such-part",                // nothing of that name
                [BodyPart.Crotch] = "missing-mod:loincloth",      // a mod that isn't loaded
                [BodyPart.Collar] = "  ",                         // empty
                [BodyPart.UpperArms] = "VC_Hair_04_01_pixie",     // the game's hairstyle
            },
        });

        var p = ModLooks.Preset(preset.Id)!;                       // still defined: a preset is in players' saves
        Assert.Equal(new[] { BodyPartSlot.Head }, p.Parts.Keys);
        Assert.Equal(Game(BodyPartSlot.Head, "VC_Body_Head_01_old"), p.Parts[BodyPartSlot.Head]);

        string Error(string path) => Assert.Single(mod.Errors, e => e.Contains($" odd, {path}:", StringComparison.Ordinal));
        Assert.Contains("for the head, not the chest", Error("parts.chest"));
        Assert.Contains("for the feet, not the hands", Error("parts.hands"));
        Assert.Contains("character colour", Error("parts.feet"));
        Assert.Contains("\"hair\"", Error("parts.neck"));
        Assert.Contains("VC_Body_Waist", Error("parts.waist"));      // the error shows how a game part is named
        Assert.Contains("missing-mod", Error("parts.crotch"));
        Assert.Contains("none", Error("parts.collar"));
        Assert.Contains("game's hairstyles", Error("parts.upperArms"));
        Assert.All(mod.Errors, e => Assert.EndsWith("the preset leaves the slot to its base", e));
        Assert.Equal(8, mod.Errors.Count);

        // hair, beard and eyebrows are no preset parts: still an error of the block, as before
        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "bad", new CharacterPresetBlock
            { Name = "Bad", Base = "Preset 08", Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Beard] = "none" } }));
        Assert.Equal("parts.beard", e.Field);
    }

    [Fact]
    public void A_data_file_preset_may_name_parts_defined_later_in_its_files()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "blocks"));
        File.WriteAllText(Path.Combine(_dir, "blocks", "a-races.json"), """
            {
              "format": 1,
              "characterPresets": {
                "tiefling": { "name": "Tiefling", "base": "Preset 08", "parts": { "head": "horns", "upperArms": "none", "hands": "VC_Body_Hands_01" } }
              }
            }
            """);
        File.WriteAllText(Path.Combine(_dir, "blocks", "b-parts.json"), """
            {
              "format": 1,
              "bodyParts": { "horns": { "name": "Horns", "part": "head", "look": { "like": "VC_Body_Head_01_old" } } }
            }
            """);
        var mod = Mod("preset-parts-json");
        Assert.Equal(2, BlockJson.LoadMod(mod, _dir));
        Assert.True(mod.Errors.Count == 0, string.Join(" | ", mod.Errors));

        var tiefling = CharacterCatalog.FindPreset("preset-parts-json:tiefling")!;
        Assert.Equal(CharacterCatalog.FindPart(BodyPartSlot.Head, "preset-parts-json:horns")!.Id, tiefling.Parts[BodyPartSlot.Head]);
        Assert.Equal(LookItemRef.None, tiefling.Parts[BodyPartSlot.UpperArms]);
        Assert.Equal(Game(BodyPartSlot.Hands, "VC_Body_Hands_01"), tiefling.Parts[BodyPartSlot.Hands]);
        Assert.Equal(3, tiefling.Parts.Count);
    }
}
