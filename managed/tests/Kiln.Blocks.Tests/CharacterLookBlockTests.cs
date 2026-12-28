// SPDX-License-Identifier: MIT
// Character look blocks (char-3-looks, KILNX037): characterColors and characterPresets in code and blocks/*.json, hair and
// beard colour lists, unlock rules and previews, lowered into Kiln.Visuals' look layer (ModLooks) when they commit, and the
// race pack of mods/samples/CharacterLooks.
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

#pragma warning disable KILNX037   // the character look API is experimental

namespace Kiln.BlockTests;

[Collection("item icons")]
public sealed class CharacterLookBlockTests : IDisposable
{
    private readonly Lowered.ILoweredSink? _priorSink = Lowered._sinkOverride;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kiln-looks-{Guid.NewGuid():N}");

    public CharacterLookBlockTests()
    {
        Lowered._sinkOverride = new NullSink();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    public void Dispose()
    {
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
        Lowered._sinkOverride = _priorSink;
        try { Directory.Delete(_dir, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    private static ModBlocks Mod(string id = "looks-test") => new(id, 1) { ManifestClients = "kiln" };

    private static string Repo([CallerFilePath] string self = "")
    {
        for (var d = new DirectoryInfo(Path.GetDirectoryName(self) ?? ""); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "schema", "kiln-blocks.schema.json"))) return d.FullName;
        throw new DirectoryNotFoundException("the repository root");
    }

    // ---- colours ----

    [Fact]
    public void A_colour_block_registers_its_colour_base_and_rule_and_keeps_its_id_across_renames()
    {
        var mod = Mod();
        var ember = Compiler.Define(mod, "ember", new CharacterColorBlock { Name = "Ember", Kind = CharacterColorKind.Skin, Color = "#B8452C" });
        var c = ModLooks.Color(ember.Id)!;
        Assert.Equal((mod.Id, "ember", "Ember", CharacterColorKind.Skin), (c.Mod, c.Block, c.Name, c.Kind));
        Assert.Equal(new Color(0xb8, 0x45, 0x2c), c.Color);
        Assert.Equal(c.Color, c.Tips);                       // tips: the colour itself
        Assert.True(c.Base.IsNone);                          // none named: the closest game colour, when drawn
        Assert.Same(LookUnlock.Always, c.Unlock);
        Assert.Equal("#b8452c", (string?)mod.Lowered["ember"]["characterColor"]!["color"]);
        Assert.Equal(ember.Id, CharacterCatalog.FindColor(CharacterColorKind.Skin, $"{mod.Id}:ember")!.Id.Value);

        var hair = Compiler.Define(mod, "ash", new CharacterColorBlock
        {
            Name = "Ash", Kind = CharacterColorKind.Hair, Color = "#cbb991", Tips = "#efe6cf", Base = "Hair Colour 02",
            Unlock = LookUnlock.Knowledge("ash-dye"),
        });
        var h = ModLooks.Color(hair.Id)!;
        Assert.Equal(new Color(0xef, 0xe6, 0xcf), h.Tips);
        Assert.Equal(CharacterCatalog.FindColor(CharacterColorKind.Hair, "Hair Colour 02")!.Id, h.Base);
        Assert.Equal("ash-dye", h.Unlock.KnowledgeName);

        // a renamed block keeps its id through Was
        var other = Mod("looks-rename");
        var before = Compiler.Define(other, "ember", new CharacterColorBlock { Name = "Ember", Kind = CharacterColorKind.Skin, Color = "#b8452c" });
        var after = Compiler.Define(Mod("looks-rename"), "cinder", new CharacterColorBlock { Name = "Cinder", Kind = CharacterColorKind.Skin, Color = "#b8452c", Was = "ember" });
        Assert.Equal(before.Id, after.Id);
        Assert.Equal("cinder", ModLooks.Color(after.Id)!.Block);
    }

    [Theory]
    [InlineData("color", "{\"name\":\"X\",\"kind\":\"skin\",\"color\":\"red\"}")]
    [InlineData("color", "{\"name\":\"X\",\"kind\":\"skin\",\"color\":\"#12345\"}")]
    [InlineData("color", "{\"name\":\"X\",\"kind\":\"skin\",\"color\":\" #123456\"}")]   // the schema's lookColor has no spaces
    [InlineData("color", "{\"name\":\"X\",\"kind\":\"skin\",\"color\":\"# 12345\"}")]
    [InlineData("tips", "{\"name\":\"X\",\"kind\":\"hair\",\"color\":\"#123456\",\"tips\":\"#12345 \"}")]
    [InlineData("tips", "{\"name\":\"X\",\"kind\":\"skin\",\"color\":\"#123456\",\"tips\":\"#654321\"}")]   // tips are for hair and beard
    [InlineData("base", "{\"name\":\"X\",\"kind\":\"skin\",\"color\":\"#123456\",\"base\":\"Hair Colour 01\"}")]   // not a skin colour
    [InlineData("base", "{\"name\":\"X\",\"kind\":\"eyes\",\"color\":\"#123456\",\"base\":\"No Such Colour\"}")]
    [InlineData("kind", "{\"name\":\"X\",\"kind\":\"unknown\",\"color\":\"#123456\"}")]
    public void A_bad_colour_block_names_the_field(string field, string json)
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Define(Mod(), "bad", BlockJson.Parse<CharacterColorBlock>(json)));
        Assert.Equal(field, e.Field);
    }

    [Theory]
    [InlineData("\"always\"", "Always", null, false)]
    [InlineData("\"mods\"", "Mods only", null, true)]
    [InlineData("\"knowledge:horns\"", "Knowledge: horns", "horns", false)]
    public void Unlock_rules_read_from_json_and_write_back(string json, string display, string? knowledge, bool modOnly)
    {
        var c = BlockJson.Parse<CharacterColorBlock>($"{{\"name\":\"X\",\"kind\":\"hair\",\"color\":\"#101010\",\"unlock\":{json}}}");
        Assert.Equal((display, knowledge, modOnly), (c.Unlock!.DisplayName, c.Unlock.KnowledgeName, c.Unlock.IsModOnly));
        using var back = JsonDocument.Parse(JsonSerializer.Serialize(c, BlockJson.SharedOptions));
        Assert.Equal(json.Trim('"'), back.RootElement.GetProperty("unlock").GetString());
        Assert.Throws<JsonException>(() => BlockJson.Parse<CharacterColorBlock>("{\"name\":\"X\",\"kind\":\"hair\",\"color\":\"#101010\",\"unlock\":\"vip\"}"));
        Assert.Throws<JsonException>(() => BlockJson.Parse<CharacterColorBlock>("{\"name\":\"X\",\"kind\":\"hair\",\"color\":\"#101010\",\"unlock\":3}"));
        // what the schema's lookUnlock pattern refuses (kiln lint), Kiln refuses too
        foreach (var bad in new[] { "Always", " mods", "MODS", "knowledge: horns", "knowledge:", "Knowledge:horns", "knowledge:a\\nb" })
            Assert.Throws<JsonException>(() => BlockJson.Parse<CharacterColorBlock>($"{{\"name\":\"X\",\"kind\":\"hair\",\"color\":\"#101010\",\"unlock\":\"{bad}\"}}"));
    }

    [Fact]
    public void A_code_rule_cannot_be_written_to_json()
    {
        var c = new CharacterColorBlock { Name = "Vip", Kind = CharacterColorKind.Hair, Color = "#101010", Unlock = LookUnlock.When(_ => true, "VIP") };
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(c, BlockJson.SharedOptions));
    }

    // ---- presets ----

    [Fact]
    public void A_preset_block_is_its_base_preset_with_its_own_fields_and_the_mods_data()
    {
        var mod = Mod();
        Compiler.Define(mod, "ember", new CharacterColorBlock { Name = "Ember", Kind = CharacterColorKind.Skin, Color = "#b8452c" });
        Compiler.Define(mod, "ash", new CharacterColorBlock { Name = "Ash", Kind = CharacterColorKind.Hair, Color = "#cbb991" });
        var preset = Compiler.Define(mod, "tiefling", new CharacterPresetBlock
        {
            Name = "Tiefling", Group = "Race", Base = "Preset 08", Skin = "ember", HairColor = "ash", BeardColor = "ash",
            Eyes = "Eye Colour 03", Beard = "none", Voice = "Voice 02",
            Parts = new Dictionary<BodyPart, ItemRef> { [BodyPart.Head] = new("VC_Body_Head_01_old") },
            Data = new { darkvision = 18, tags = new[] { "fire" } },
        });

        var p = ModLooks.Preset(preset.Id)!;
        var b = CharacterCatalog.FindPreset("Preset 08")!;
        Assert.Equal(("Tiefling", "Race", b.Id), (p.Name, p.Group, p.Base));
        Assert.Equal(new CharacterPresetRef(preset.Id), p.Look.Preset);
        Assert.Equal(b.Hair, p.Look.Hair);                       // left out: the base's
        Assert.Equal(b.Body, p.Look.Body);
        Assert.Equal(LookItemRef.None, p.Look.Beard);
        Assert.Equal(CharacterCatalog.FindVoice("Voice 02")!.Id, p.Look.Voice);
        Assert.Equal(CharacterCatalog.FindColor(CharacterColorKind.Eyes, "Eye Colour 03")!.Id, p.Look.Eyes);
        Assert.Equal(ModLooks.Snapshot().Colors.Single(c => c.Block == "ember").Id, p.Look.Skin.Value);
        Assert.Equal(p.Look.HairColor, p.Look.BeardColor);       // a hair colour may be a beard colour
        Assert.Equal(CharacterCatalog.FindPart(BodyPartSlot.Head, "VC_Body_Head_01_old")!.Id, p.Parts[BodyPartSlot.Head]);   // the game's head
        Assert.Equal(18, p.Data!.Value.GetProperty("darkvision").GetInt32());
        Assert.Equal("fire", p.Data.Value.GetProperty("tags")[0].GetString());

        var info = CharacterCatalog.Presets[^1];
        Assert.Equal(("Tiefling", "Race", true, b.Id), (info.DisplayName, info.Group, info.IsMod, info.Base));
        Assert.Equal(info.Id, CharacterCatalog.FindPreset($"{mod.Id}:tiefling")!.Id);
    }

    [Theory]
    [InlineData("base", "{\"name\":\"X\",\"base\":\"Preset 99\"}")]
    [InlineData("skin", "{\"name\":\"X\",\"base\":\"Preset 08\",\"skin\":\"Hair Colour 01\"}")]   // a hair colour on the skin
    [InlineData("hairColor", "{\"name\":\"X\",\"base\":\"Preset 08\",\"hairColor\":\"Skin 01\"}")]
    [InlineData("hair", "{\"name\":\"X\",\"base\":\"Preset 08\",\"hair\":\"No Such Hair\"}")]
    [InlineData("voice", "{\"name\":\"X\",\"base\":\"Preset 08\",\"voice\":\"Voice 99\"}")]
    [InlineData("eyes", "{\"name\":\"X\",\"base\":\"Preset 08\",\"eyes\":\"no-such-block\"}")]
    [InlineData("parts.hair", "{\"name\":\"X\",\"base\":\"Preset 08\",\"parts\":{\"hair\":\"VC_Hair_04_01_pixie\"}}")]
    public void A_bad_preset_block_names_the_field(string field, string json)
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Define(Mod(), "bad", BlockJson.Parse<CharacterPresetBlock>(json)));
        Assert.Equal(field, e.Field);
    }

    [Fact]
    public void A_mods_colour_of_the_wrong_kind_is_refused_on_a_preset_field()
    {
        var mod = Mod();
        Compiler.Define(mod, "ember", new CharacterColorBlock { Name = "Ember", Kind = CharacterColorKind.Skin, Color = "#b8452c" });
        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "bad", new CharacterPresetBlock { Name = "Bad", Base = "Preset 08", Eyes = "ember" }));
        Assert.Equal("eyes", e.Field);
        Assert.Contains("skin", e.Message);
    }

    // ---- hairstyles ----

    [Fact]
    public void A_hairstyle_with_colours_a_rule_and_a_preview_registers_a_mod_style_with_its_game_base()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "previews"));
        File.WriteAllBytes(Path.Combine(_dir, "previews", "braid.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII="));
        var mod = Mod();
        mod.BootDirectory = _dir;   // the mod's folder
        Compiler.Define(mod, "ash", new CharacterColorBlock { Name = "Ash", Kind = CharacterColorKind.Hair, Color = "#cbb991" });
        var braid = Compiler.Define(mod, "braid", new HairBlock
        {
            Name = "Braid", Look = new WornLook { Like = "VC_Hair_04_01_pixie" }, Colors = ["ash", "Hair Colour 01"],
            Unlock = LookUnlock.ModOnly, Preview = "previews/braid.png",
        });
        var s = ModLooks.Style(braid.Id)!;
        Assert.Equal((LookItemKind.Hair, "braid"), (s.Kind, s.Block));
        Assert.Equal(CharacterCatalog.GameStyleNamed("VC_Hair_04_01_pixie")!.Value.Value, s.Base);
        Assert.NotEqual(0u, s.Base);
        Assert.Equal(2, s.Colors.Count);
        Assert.Equal(CharacterCatalog.FindColor(CharacterColorKind.Hair, "Hair Colour 01")!.Id.Value, s.Colors[1]);
        Assert.True(s.Unlock.IsModOnly);
        Assert.Equal(Path.GetFullPath(Path.Combine(_dir, "previews", "braid.png")), Path.GetFullPath(s.Preview!));

        // a preview that is no PNG (or is missing) is left out with the mod's error: the hairstyle, an item in players' saves,
        // is still defined
        File.WriteAllText(Path.Combine(_dir, "previews", "bad.png"), "not a png");
        var bad = Compiler.Define(mod, "bad-preview", new HairBlock
            { Name = "Bad", Look = new WornLook { Like = "VC_Hair_04_01_pixie" }, Preview = "previews/bad.png" });
        Assert.Null(ModLooks.Style(bad.Id)!.Preview);
        Assert.Contains(mod.Errors, e => e.Contains("bad-preview", StringComparison.Ordinal) && e.Contains("the preview is left out", StringComparison.Ordinal));
        var tiefling = Compiler.Define(mod, "no-picture", new CharacterPresetBlock { Name = "No Picture", Base = "Preset 08", Preview = "previews/missing.png" });
        Assert.Null(ModLooks.Preset(tiefling.Id)!.Preview);
        Assert.NotNull(mod.Lowered["braid"]["lookLayer"]);

        // a plain hairstyle registers too (the barber's mod content goes to the overlay), with no look-layer section
        var plain = Compiler.Define(mod, "plain", new BeardBlock { Name = "Plain", Look = new WornLook { Like = "VC_Beard12_stubble" } });
        Assert.Equal(LookItemKind.Beard, ModLooks.Style(plain.Id)!.Kind);
        Assert.Null(mod.Lowered["plain"]["lookLayer"]);

        // a skin colour is no hair colour
        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "bad", new HairBlock
            { Name = "Bad", Look = new WornLook { Like = "VC_Hair_04_01_pixie" }, Colors = ["Skin 01"] }));
        Assert.Equal("colors[0]", e.Field);
    }

    // ---- a tile in the game's own creator ----

    [Theory]
    [InlineData("{\"name\":\"X\",\"base\":\"Preset 08\"}", false)]
    [InlineData("{\"name\":\"X\",\"base\":\"Preset 08\",\"inCreator\":false}", false)]
    [InlineData("{\"name\":\"X\",\"base\":\"Preset 08\",\"inCreator\":true}", true)]
    public void A_preset_asks_for_a_tile_only_when_it_says_so(string json, bool asks)
    {
        var mod = Mod();
        var preset = Compiler.Define(mod, "x", BlockJson.Parse<CharacterPresetBlock>(json));
        Assert.Equal(asks, ModLooks.Preset(preset.Id)!.InCreator);
        Assert.Equal(asks, ModLooks.AnyInCreator);
        Assert.Equal(asks, CharacterCatalog.Presets[^1].InCreator);
        Assert.Equal(asks ? "true" : null, mod.Lowered["x"]["characterPreset"]!["inCreator"]?.ToJsonString());
    }

    // ---- the sample ----

    [Fact]
    public void The_character_looks_samples_race_pack_compiles_into_the_catalog()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "blocks"));
        File.Copy(Path.Combine(Repo(), "mods", "samples", "CharacterLooks", "blocks", "races.json"), Path.Combine(_dir, "blocks", "races.json"));
        var mod = Mod("character-looks");
        Assert.Equal(8, BlockJson.LoadMod(mod, _dir));   // 5 colours, a hairstyle and 2 presets
        Assert.True(mod.Errors.Count == 0, string.Join(" | ", mod.Errors));

        var tiefling = CharacterCatalog.FindPreset("character-looks:tiefling")!;
        var elf = CharacterCatalog.FindPreset("character-looks:elf")!;
        Assert.Equal(("Tiefling", "Race", 18), (tiefling.DisplayName, tiefling.Group, tiefling.Data!.Value.GetProperty("darkvision").GetInt32()));
        Assert.Equal(("Elf", "Race"), (elf.DisplayName, elf.Group));
        Assert.Equal(CharacterCatalog.FindStyle(LookItemKind.Hair, "character-looks:elf-braid")!.Id, elf.Hair);
        Assert.Equal(CharacterCatalog.FindColor(CharacterColorKind.Skin, "Ember")!.Id, tiefling.Skin);
        Assert.True(CharacterCatalog.FindColor(CharacterColorKind.Hair, "Night")!.Unlock!.IsModOnly);
        Assert.Equal(CharacterCatalog.FindColor(CharacterColorKind.Eyes, "Eye Colour 02")!.Id,
            CharacterCatalog.FindColor(CharacterColorKind.Eyes, "Moonlight")!.Base);
        Assert.Equal(3, CharacterCatalog.FindStyle(LookItemKind.Hair, "elf-braid")!.Colors.Count);
        Assert.Equal(5, ModLooks.Snapshot().Colors.Length);
    }
}
