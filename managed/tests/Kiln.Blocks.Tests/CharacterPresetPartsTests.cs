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
    public void A_dotted_name_that_also_names_a_handle_requires_an_explicit_key()
    {
        var other = TheBlocks.ModFor(Other, () => 1);
        other.ManifestClients = "kiln";
        var foreign = Compiler.Define(other, "horns", Part("Horns", BodyPartSlot.Head, "VC_Body_Head_01_old"));
        var mod = Mod();
        var local = Compiler.Define(mod, foreign.GameName, Part("Local horns", BodyPartSlot.Head, "VC_Body_Head_01_old"));
        var source = new CharacterPresetBlock
        {
            Name = "Satyr", Base = "Preset 07",
            Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = foreign },
        };
        var ambiguous = Compiler.Define(mod, "ambiguous", source);
        Assert.Empty(CharacterLook.FromPreset(new(ambiguous.Id)).Parts);
        Assert.Contains(mod.Errors, e => e.Contains("ambiguous item", StringComparison.Ordinal));
        foreach (var part in new[] { local, foreign })
        {
            var preset = Compiler.Define(mod, part == local ? "local" : "foreign", source with
            {
                Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = part.ToString() },
            });
            Assert.Equal(new LookItemRef(part.Id), CharacterLook.FromPreset(new(preset.Id)).Part(BodyPartSlot.Head));
        }
    }

    [Fact]
    public void A_preset_applied_after_its_part_provider_reloads_uses_only_the_current_slot_and_id()
    {
        var other = TheBlocks.ModFor(Other, () => 1);
        other.ManifestClients = "kiln";
        var original = Compiler.Define(other, "horns", Part("Horns", BodyPartSlot.Head, "VC_Body_Head_01_old"));
        var mod = Mod();
        var preset = Compiler.Define(mod, "satyr", new CharacterPresetBlock
        {
            Name = "Satyr", Base = "Preset 07",
            Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = original, [BodyPart.Feet] = "none" },
        });
        var saved = CharacterLook.FromPreset(new(preset.Id));
        Assert.Equal(new LookItemRef(original.Id), saved.Part(BodyPartSlot.Head));
        other.Reset();
        Assert.Null(CharacterLook.FromPreset(new(preset.Id)).Part(BodyPartSlot.Head));
        Assert.Equal(new LookItemRef(original.Id), saved.Part(BodyPartSlot.Head));
        other.ManifestClients = "kiln";
        Compiler.Define(other, "horns", Part("Wrong", BodyPartSlot.Feet, "VC_Body_Feet_01"));
        Assert.Null(CharacterLook.FromPreset(new(preset.Id)).Part(BodyPartSlot.Head));
        other.Reset();
        other.ManifestClients = "kiln";
        var replacement = Compiler.Define(other, "horns",
            Part("Replaced", BodyPartSlot.Head, "VC_Body_Head_01_old") with { Was = "crown" });
        Assert.NotEqual(original.Id, replacement.Id);
        var applied = CharacterLook.FromPreset(new(preset.Id));
        Assert.Equal(new LookItemRef(replacement.Id), applied.Part(BodyPartSlot.Head));
        Assert.Equal(LookItemRef.None, applied.Part(BodyPartSlot.Feet));
    }

    [Fact]
    public void A_qualified_part_can_recover_when_a_provider_replaces_a_different_block_kind()
    {
        var other = TheBlocks.ModFor(Other, () => 1);
        other.ManifestClients = "kiln";
        Compiler.Define(other, "horns", new CharacterColorBlock { Name = "Horns", Kind = CharacterColorKind.Skin, Color = "#b8452c" });
        var mod = Mod();
        var preset = Compiler.Define(mod, "satyr", new CharacterPresetBlock
        {
            Name = "Satyr", Base = "Preset 07",
            Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = $"{Other}:horns" },
        });
        Assert.Empty(CharacterLook.FromPreset(new(preset.Id)).Parts);
        Assert.Contains(mod.Errors, e => e.Contains("character colour", StringComparison.Ordinal));
        other.Reset();
        other.ManifestClients = "kiln";
        var replacement = Compiler.Define(other, "horns", Part("Horns", BodyPartSlot.Head, "VC_Body_Head_01_old"));
        Assert.Equal(new LookItemRef(replacement.Id), CharacterLook.FromPreset(new(preset.Id)).Part(BodyPartSlot.Head));
        Assert.Empty(mod.Errors);
        Assert.Equal($"0x{replacement.Id:x8}", (string?)mod.Lowered["satyr"]["characterPreset"]!["partItems"]!["Head"]);
    }

    [Fact]
    public void A_local_part_named_like_a_game_part_has_the_same_precedence_in_either_order()
    {
        const string name = "VC_Body_Head_01_old";
        var mod = Mod();
        var source = new CharacterPresetBlock
        {
            Name = "Satyr", Base = "Preset 07",
            Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = name },
        };
        var before = Compiler.Define(mod, "before", source);
        Assert.Equal(Game(BodyPartSlot.Head, name), CharacterLook.FromPreset(new(before.Id)).Part(BodyPartSlot.Head));
        var own = Compiler.Define(mod, name, Part("Horns", BodyPartSlot.Head, "VC_Body_Head_Male_01_young_caucasian"));
        var after = Compiler.Define(mod, "after", source);
        Assert.Equal(new LookItemRef(own.Id), CharacterLook.FromPreset(new(after.Id)).Part(BodyPartSlot.Head));
        Assert.Equal(new LookItemRef(own.Id), CharacterLook.FromPreset(new(before.Id)).Part(BodyPartSlot.Head));
        Assert.Empty(mod.Errors);
    }

    [Fact]
    public void A_late_conflicting_name_cannot_silently_choose_a_different_provider()
    {
        var other = TheBlocks.ModFor(Other, () => 1);
        other.ManifestClients = "kiln";
        var mod = Mod();
        var part = Part("Horns", BodyPartSlot.Head, "VC_Body_Head_01_old");
        var name = $"{Other}.horns";
        var local = Compiler.Define(mod, name, part);
        var preset = Compiler.Define(mod, "satyr", new CharacterPresetBlock
        {
            Name = "Satyr", Base = "Preset 07",
            Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = name },
        });
        Assert.Equal(new LookItemRef(local.Id), CharacterLook.FromPreset(new(preset.Id)).Part(BodyPartSlot.Head));
        Compiler.Define(other, "horns", part);
        Assert.Empty(CharacterLook.FromPreset(new(preset.Id)).Parts);
        Assert.Contains(mod.Errors, e => e.Contains("ambiguous item", StringComparison.Ordinal));
        other.Reset();
        Assert.Equal(new LookItemRef(local.Id), CharacterLook.FromPreset(new(preset.Id)).Part(BodyPartSlot.Head));
        Assert.Empty(mod.Errors);
    }

    [Fact]
    public void A_serialized_handle_resolves_even_when_its_provider_registers_after_the_preset()
    {
        var other = TheBlocks.ModFor(Other, () => 1);
        other.ManifestClients = "kiln";
        var part = Part("Horns", BodyPartSlot.Head, "VC_Body_Head_01_old") with { Was = "old.horns" };
        var original = Compiler.Define(other, "new.horns", part);
        var data = System.Text.Json.JsonSerializer.Serialize(new CharacterPresetBlock
        {
            Name = "Satyr", Base = "Preset 07",
            Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = original },
        }, BlockJson.SharedOptions);
        other.Reset();
        var mod = Mod();
        var preset = Compiler.Define(mod, "satyr", BlockJson.Parse<CharacterPresetBlock>(data));
        Assert.Empty(CharacterLook.FromPreset(new(preset.Id)).Parts);
        other.ManifestClients = "kiln";
        Compiler.Define(other, "new.horns", part);
        Assert.Equal(new LookItemRef(original.Id), CharacterLook.FromPreset(new(preset.Id)).Part(BodyPartSlot.Head));
        Assert.Empty(mod.Errors);
        Assert.Equal(original.GameName, (string?)mod.Lowered["satyr"]["characterPreset"]!["parts"]!["Head"]);
        other.Reset();
        Assert.Empty(CharacterLook.FromPreset(new(preset.Id)).Parts);
    }

    [Fact]
    public void A_qualified_local_name_and_a_broken_later_part_do_not_depend_on_file_order()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "blocks"));
        File.WriteAllText(Path.Combine(_dir, "blocks", "races.json"), """
            {
              "format": 1,
              "characterPresets": {
                "satyr": { "name": "Satyr", "base": "Preset 08", "parts": { "head": "preset-parts:horns", "feet": "broken", "hands": "none" } }
              },
              "bodyParts": {
                "horns": { "name": "Horns", "part": "head", "look": { "like": "VC_Body_Head_01_old" } },
                "broken": { "name": "Broken", "part": "badSlot", "look": { "like": "VC_Body_Feet_01" } }
              }
            }
            """);
        var mod = Mod();
        Assert.Equal(2, BlockJson.LoadMod(mod, _dir));
        var parts = CharacterCatalog.FindPreset("preset-parts:satyr")!.Parts;
        Assert.Equal(new LookItemRef(mod.Handles["horns"].Id), parts[BodyPartSlot.Head]);
        Assert.Equal(LookItemRef.None, parts[BodyPartSlot.Hands]);
        Assert.False(parts.ContainsKey(BodyPartSlot.Feet));
        Assert.Contains(mod.Errors, e => e.Contains("parts.feet", StringComparison.Ordinal));
        Assert.DoesNotContain(mod.Errors, e => e.Contains("parts.head", StringComparison.Ordinal));
    }

    [Fact]
    public void A_preset_may_name_a_part_defined_later_in_code_or_a_dependency()
    {
        var mod = Mod();
        var preset = Compiler.Define(mod, "satyr", new CharacterPresetBlock
        {
            Name = "Satyr", Base = "Preset 07",
            Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = "horns", [BodyPart.Feet] = $"{Other}:hooves" },
        });
        Assert.Empty(CharacterLook.FromPreset(new(preset.Id)).Parts);
        var horns = Compiler.Define(mod, "horns", Part("Horns", BodyPartSlot.Head, "VC_Body_Head_01_old"));
        var other = TheBlocks.ModFor(Other, () => 1);
        other.ManifestClients = "kiln";
        var feet = Compiler.Define(other, "hooves", Part("Hooves", BodyPartSlot.Feet, "VC_Body_Feet_01"));
        var look = CharacterLook.FromPreset(new(preset.Id));
        Assert.Equal(new LookItemRef(horns.Id), look.Part(BodyPartSlot.Head));
        Assert.Equal(new LookItemRef(feet.Id), look.Part(BodyPartSlot.Feet));
        Assert.Empty(mod.Errors);
        Assert.Equal($"0x{feet.Id:x8}", (string?)mod.Lowered["satyr"]["characterPreset"]!["partItems"]!["Feet"]);
    }

    [Theory]
    [InlineData("\"0\":\"none\"")]
    [InlineData("\"neck, chest\":\"none\"")]
    [InlineData("\"feet\":\"none\",\"Feet\":\"VC_Body_Feet_01\"")]
    public void Invalid_or_duplicate_json_slot_names_cannot_become_an_override(string parts)
    {
        Assert.Throws<System.Text.Json.JsonException>(() => BlockJson.Parse<CharacterPresetBlock>(
            "{\"name\":\"Bad\",\"base\":\"Preset 07\",\"parts\":{" + parts + "}}"));
    }

    [Fact]
    public void Part_names_round_trip_and_a_game_display_name_with_a_colon_is_not_a_mod_key()
    {
        var mod = Mod();
        var game = CharacterCatalog.FindPart(BodyPartSlot.Chest, "VC_Body_Chest_Male_04_elder")!;
        var source = new CharacterPresetBlock
        {
            Name = "Elder", Base = "Preset 08",
            Parts = new Dictionary<BodyPart, ItemRef>
            {
                [BodyPart.Chest] = game.DisplayName, [BodyPart.UpperLegs] = "none", [BodyPart.Head] = "0x6c1c0af2",
            },
        };
        var json = System.Text.Json.JsonSerializer.Serialize(source, BlockJson.SharedOptions);
        var decoded = BlockJson.Parse<CharacterPresetBlock>(json);
        Assert.Equal(source.Parts, decoded.Parts);
        var preset = Compiler.Define(mod, "elder", decoded);
        Assert.Empty(mod.Errors);
        var look = CharacterLook.FromPreset(new(preset.Id));
        Assert.Equal(game.Id, look.Part(BodyPartSlot.Chest));
        Assert.Equal(LookItemRef.None, look.Part(BodyPartSlot.UpperLegs));
        Assert.Equal(new LookItemRef(0x6c1c0af2), look.Part(BodyPartSlot.Head));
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
