// SPDX-License-Identifier: MIT
// CharacterLook (KILNX037): the three byte forms of keen::CharacterSetup, the shipped catalog of the creator's lists
// (Data/character-looks.tsv, client 27410447) with the id types' names, and the merge of the game's own rows over it.
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]   // the catalog is shared with the Visuals and Appearance tests
public sealed class CharacterLookTests : IDisposable
{
    public CharacterLookTests() => CharacterCatalog.ResetForTests();
    public void Dispose() => CharacterCatalog.ResetForTests();

    private static byte[] Packed(byte gender, uint[] ids, byte? proportions)
    {
        var b = new byte[proportions is null ? 37 : 38];
        b[0] = gender;
        for (var i = 0; i < 9; i++) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(1 + 4 * i), ids[i]);
        if (proportions is { } p) b[37] = p;
        return b;
    }

    private static readonly uint[] Ids =
        [0xd65cb555, 0x8dda1c5c, 0xa58a85a9, 0x11223344, 0x234d55c1, 0x9a935e0c, 0x1e70734c, 0x1aae2ee7, 0x6ddfe44a];

    [Fact]
    public void Packed_38_bytes_decode_field_by_field_and_encode_back()
    {
        var bytes = Packed(1, Ids, 1);
        var look = CharacterLook.Decode(bytes);
        Assert.Equal(BodyType.Male, look.Body);
        Assert.Equal(new VoicePackRef(0xd65cb555), look.Voice);
        Assert.Equal(new CharacterPresetRef(0x8dda1c5c), look.Preset);
        Assert.Equal(new LookItemRef(0xa58a85a9), look.Hair);
        Assert.Equal(new ItemId(0x11223344), (ItemId)look.Beard);
        Assert.Equal(new CharacterColorRef(0x234d55c1), look.HairColor);
        Assert.Equal(new CharacterColorRef(0x9a935e0c), look.BeardColor);
        Assert.Equal(new CharacterColorRef(0x1e70734c), look.Skin);
        Assert.Equal(new CharacterColorRef(0x1aae2ee7), look.EyeBrows);
        Assert.Equal(new CharacterColorRef(0x6ddfe44a), look.Eyes);
        Assert.True(look.NewProportions);
        Assert.Equal(bytes, look.Encode());
        Assert.Equal(look, CharacterLook.FromHex(look.ToHex()));
        Assert.Equal(76, look.ToHex().Length);
    }

    [Fact]
    public void Packed_37_bytes_are_a_character_before_revision_5_and_encode_to_38()
    {
        var look = CharacterLook.Decode(Packed(0, Ids, null));
        Assert.Equal(BodyType.Female, look.Body);
        Assert.False(look.NewProportions);
        var again = look.Encode();
        Assert.Equal(38, again.Length);
        Assert.Equal(0, again[37]);
        Assert.Equal(look, CharacterLook.Decode(again));
    }

    [Fact]
    public void The_44_byte_component_decodes_and_encodes_at_its_offsets()
    {
        var c = new byte[44];
        c[0] = 1;
        for (var i = 0; i < 9; i++) BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(4 + 4 * i), Ids[i]);
        c[0x28] = 1;
        var look = CharacterLook.DecodeComponent(c);
        Assert.Equal(CharacterLook.Decode(Packed(1, Ids, 1)), look);
        var back = new byte[44];
        look.EncodeComponent(back);
        Assert.Equal(c, back);
        Assert.Throws<ArgumentException>(() => look.EncodeComponent(new byte[43]));
        // the in-memory component is Kiln's own: the public Decode takes the packed forms only
        Assert.Throws<ArgumentException>(() => CharacterLook.Decode(c));
        Assert.Throws<ArgumentException>(() => CharacterLook.DecodeComponent(new byte[38]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(36)]
    [InlineData(39)]
    [InlineData(43)]
    [InlineData(44)]
    [InlineData(45)]
    public void Other_lengths_are_refused(int length) =>
        Assert.Throws<ArgumentException>(() => CharacterLook.Decode(new byte[length]));

    [Fact]
    public void Unknown_body_bytes_and_ids_pass_through_unchanged()
    {
        var bytes = Packed(7, [1, 2, 3, 4, 5, 6, 7, 8, 9], 2);
        var look = CharacterLook.Decode(bytes);
        Assert.Equal((BodyType)7, look.Body);
        Assert.True(look.NewProportions);
        var back = look.Encode();
        Assert.Equal(bytes[..37], back[..37]);
        Assert.Equal(1, back[37]);   // the flag is a bool: any non-zero byte reads as on and writes as 1
    }

    [Fact]
    public void Ids_are_the_games_fnv_of_the_guid_bytes()
    {
        // ids read from the game's data (tools/kfc character-looks, client 27410447)
        Assert.Equal(0xd65cb555u, VoicePackRef.Of(Guid.Parse("bbb90dea-746a-42c0-b436-772e5dc7bb67")).Value);
        Assert.Equal(0x23bb889cu, CharacterColorRef.Of(Guid.Parse("14f5a76a-131b-4b56-8a0b-6507fcce14b5")).Value);
        Assert.Equal(0u, CharacterPresetRef.Of(Guid.Empty).Value);
        Assert.Equal("0x8dda1c5c", new CharacterPresetRef(0x8dda1c5c).ToString());
    }

    [Fact]
    public void The_shipped_table_has_the_creators_lists_in_order()
    {
        Assert.False(CharacterCatalog.FromGame);   // no game here: the table
        Assert.Equal(54, CharacterCatalog.Presets.Count);
        Assert.Equal(25, CharacterCatalog.Presets.Count(p => p.Offered));
        Assert.Equal(Enumerable.Range(1, 25), CharacterCatalog.Presets.Take(25).Select(p => p.Number));
        Assert.All(CharacterCatalog.Presets.Skip(25), p => Assert.Equal(0, p.Number));
        Assert.Equal(15, CharacterCatalog.SkinColors.Count);
        Assert.Equal(23, CharacterCatalog.HairColors.Count);
        Assert.Equal(15, CharacterCatalog.EyeColors.Count);
        Assert.Equal(8, CharacterCatalog.EyeBrowColors.Count);
        Assert.Equal(61, CharacterCatalog.AllColors.Count);
        Assert.Equal(10, CharacterCatalog.Voices.Count);
        Assert.Equal(40, CharacterCatalog.HairStyles.Count);
        Assert.Equal(14, CharacterCatalog.Beards.Count);
        Assert.All(CharacterCatalog.HairColors, c => Assert.NotEqual(Guid.Empty, c.Gradient));
        Assert.All(CharacterCatalog.SkinColors, c => Assert.Equal(Guid.Empty, c.Gradient));
        var first = CharacterCatalog.Presets[0];
        Assert.Equal(new CharacterPresetRef(0x8dda1c5c), first.Id);
        Assert.Equal(BodyType.Male, first.Body);
        Assert.Equal(new VoicePackRef(0xd65cb555), first.Voice);
        Assert.Equal(new CharacterColorRef(0x2df51029), first.Skin);
        Assert.Equal(new LookItemRef(0xf3c51cf2), first.Hair);
        Assert.Equal(new Color(0x3d, 0x15, 0x0b), CharacterCatalog.SkinColors[0].Swatch);
        Assert.Equal(new Color(0x2f, 0x0e, 0x06), CharacterCatalog.SkinColors[0].Tint);
    }

    [Fact]
    public void Every_id_type_has_a_name()
    {
        Assert.Equal("Preset 01", new CharacterPresetRef(0x8dda1c5c).DisplayName);
        Assert.Equal("Preset deadbeef", new CharacterPresetRef(0xdeadbeef).DisplayName);
        Assert.Equal("No preset", CharacterPresetRef.None.DisplayName);
        Assert.Equal("Skin 01", new CharacterColorRef(0x1e70734c).DisplayName);
        Assert.Equal("Hair Colour 01", new CharacterColorRef(0x23bb889c).DisplayName);
        Assert.StartsWith("Eye Colour ", CharacterCatalog.EyeColors[2].DisplayName);
        Assert.Equal("Eyebrow Colour 03", CharacterCatalog.EyeBrowColors[2].DisplayName);
        Assert.Equal("Colour deadbeef", new CharacterColorRef(0xdeadbeef).DisplayName);
        Assert.Equal("No colour", CharacterColorRef.None.DisplayName);
        Assert.Equal("Voice 01", new VoicePackRef(0x28c5c26c).DisplayName);
        Assert.Equal("No voice", VoicePackRef.None.DisplayName);
        Assert.Equal("None", LookItemRef.None.DisplayName);
        Assert.Equal("Hair: Pony Bun", new LookItemRef(0xba5888d7).DisplayName);
        Assert.All(CharacterCatalog.HairStyles.Concat(CharacterCatalog.Beards), s => Assert.False(string.IsNullOrWhiteSpace(s.DisplayName)));
        Assert.False(string.IsNullOrEmpty(new LookItemRef(0x12345678).DisplayName));
        var look = CharacterCatalog.Presets[1].Look;
        Assert.StartsWith("Preset 02 (Female), ", look.DisplayName);
        Assert.Equal(look.DisplayName, look.ToString());
    }

    [Fact]
    public void Find_takes_names_numbers_and_ids()
    {
        Assert.Equal(new CharacterPresetRef(0x8dda1c5c), CharacterCatalog.FindPreset("Preset 01")!.Id);
        Assert.Equal(new CharacterPresetRef(0x8dda1c5c), CharacterCatalog.FindPreset("preset 01")!.Id);
        Assert.Equal(new CharacterPresetRef(0x8dda1c5c), CharacterCatalog.FindPreset("1")!.Id);
        Assert.Equal(new CharacterPresetRef(0x8dda1c5c), CharacterCatalog.FindPreset("0x8dda1c5c")!.Id);
        Assert.Null(CharacterCatalog.FindPreset("Preset 99"));
        Assert.Null(CharacterCatalog.FindPreset(""));
        Assert.Equal(CharacterCatalog.SkinColors[2], CharacterCatalog.FindColor(CharacterColorKind.Skin, "Skin 03"));
        Assert.Equal(CharacterCatalog.SkinColors[2], CharacterCatalog.FindColor(CharacterColorKind.Skin, "3"));
        Assert.Equal(CharacterCatalog.HairColors[2], CharacterCatalog.FindColor(CharacterColorKind.Hair, "3"));
        Assert.Equal(CharacterCatalog.HairColors[2], CharacterCatalog.FindColor(CharacterColorKind.Unknown, "Hair Colour 03"));
        Assert.Null(CharacterCatalog.FindColor(CharacterColorKind.Unknown, "3"));   // a bare number needs a list
        Assert.Equal(CharacterCatalog.Voices[3], CharacterCatalog.FindVoice("Voice 04"));
        Assert.Equal(new LookItemRef(0xba5888d7), CharacterCatalog.FindStyle(LookItemKind.Hair, "Pony Bun")!.Id);
        Assert.Equal(new LookItemRef(0xba5888d7), CharacterCatalog.FindStyle(LookItemKind.Hair, "hair: pony bun")!.Id);
        Assert.Null(CharacterCatalog.FindStyle(LookItemKind.Beard, "Pony Bun"));
    }

    [Fact]
    public void A_preset_applies_as_the_creator_applies_it()
    {
        var p = CharacterCatalog.FindPreset("2")!;
        var look = CharacterLook.FromPreset(p.Id);
        Assert.Equal(p.Id, look.Preset);
        Assert.Equal(p.Body, look.Body);
        Assert.Equal(p.Voice, look.Voice);
        Assert.Equal(p.Hair, look.Hair);
        Assert.Equal(p.Beard, look.Beard);
        Assert.Equal(p.HairColor, look.HairColor);
        Assert.Equal(p.BeardColor, look.BeardColor);
        Assert.Equal(p.Skin, look.Skin);
        Assert.Equal(p.EyeBrows, look.EyeBrows);
        Assert.Equal(p.Eyes, look.Eyes);
        Assert.True(look.NewProportions);
        var old = look with { NewProportions = false, Skin = new(5) };
        var re = old.WithPreset(CharacterCatalog.Presets[0].Id);
        Assert.False(re.NewProportions);   // presets don't carry it
        Assert.Equal(CharacterCatalog.Presets[0].Skin, re.Skin);
        Assert.Equal(new CharacterPresetRef(0xdeadbeef), old.WithPreset(new(0xdeadbeef)).Preset);
        Assert.Equal(old.Skin, old.WithPreset(new(0xdeadbeef)).Skin);   // unknown preset: only the id changes
    }

    [Fact]
    public void A_servers_rows_keep_the_tables_lists_and_add_its_unknown_colours()
    {
        var shipped = LookRows.Parse(
            "# test\n" +
            "preset\t1\t00000001\t00000000\tmale\t00000010\t00000000\t00000000\t00000020\t00000020\t00000030\t00000040\t00000050\n" +
            "skin\t1\t00000030\t00000000\taabbcc\t112233\t-\n" +
            "hair\t1\t00000020\t00000000\tffeedd\t000000\t11111111-2222-3333-4444-555555555555\n" +
            "voice\t1\t00000010\t00000000\taacc3a58-1975-4ef8-96cd-5b484112ec74\n" +
            "hairstyle\t1\t000000aa\t00000000\tVC_Hair_01_02_pony_bun\n" +
            "broken line\n");
        var live = new LookRows(
        [
            new("preset", 1, 1, 0, ["female", "00000010", "000000aa", "00000000", "00000020", "00000020", "00000030", "00000040", "00000050"]),
            new("preset", 0, 2, 0, ["male", "00000010", "00000000", "00000000", "00000020", "00000020", "00000030", "00000040", "00000050"]),
            new("colour", 0, 0x30, 0, ["445566", "445566", "-"]),
            new("colour", 0, 0x99, 0, ["010203", "010203", "-"]),
        ], hasUi: false);
        var merged = LookRows.Merge(shipped, live);
        var data = LookCatalogData.From(merged, fromGame: true);
        Assert.Equal(2, data.Presets.Length);
        Assert.Equal(BodyType.Female, data.PresetById[1].Body);   // the game's values win
        Assert.Equal(new LookItemRef(0xaa), data.PresetById[1].Hair);
        var skin = data.ColorById[0x30];
        Assert.Equal(CharacterColorKind.Skin, skin.Kind);         // the table's list and number
        Assert.Equal(1, skin.Number);
        Assert.Equal(new Color(0xaa, 0xbb, 0xcc), skin.Swatch);
        Assert.Equal(new Color(0x44, 0x55, 0x66), skin.Tint);     // the game's tint
        var extra = data.ColorById[0x99];
        Assert.Equal(CharacterColorKind.Unknown, extra.Kind);
        Assert.Equal(0, extra.Number);
        Assert.Equal(extra, data.AllColors[^1]);
        Assert.Single(data.Voices);
        Assert.Single(data.Styles(LookItemKind.Hair));
        Assert.Equal("VC_Hair_01_02_pony_bun", data.StyleDebugNames[0xaa]);
    }

    [Fact]
    public void A_clients_rows_are_taken_whole_with_the_tables_item_names()
    {
        var shipped = LookRows.Parse("hairstyle\t1\t000000aa\t00000000\tVC_Hair_01_02_pony_bun\n");
        var live = new LookRows(
        [
            new("hairstyle", 1, 0xbb, 7, ["-"]),
            new("hairstyle", 2, 0xaa, 0, ["-"]),
            new("eyes", 1, 0x40, 0, ["0a0b0c", "000000", "-"]),
        ], hasUi: true);
        var data = LookCatalogData.From(LookRows.Merge(shipped, live), fromGame: true);
        Assert.Equal([0xbbu, 0xaau], data.Styles(LookItemKind.Hair).Select(s => s.Id.Value));
        Assert.Equal(7u, data.Styles(LookItemKind.Hair)[0].Knowledge);
        Assert.Equal("VC_Hair_01_02_pony_bun", data.StyleDebugNames[0xaa]);
        Assert.False(data.StyleDebugNames.ContainsKey(0xbb));
        Assert.Equal(CharacterColorKind.Eyes, data.ColorById[0x40].Kind);
    }

    [Fact]
    public void The_catalog_takes_the_games_rows_once_they_read()
    {
        var calls = 0;
        CharacterCatalog.LiveRows = () => { calls++; return null; };   // not readable yet
        Assert.False(CharacterCatalog.FromGame);
        Assert.Equal(54, CharacterCatalog.Presets.Count);
        Assert.Equal(2, calls);   // every use tries again
        CharacterCatalog.LiveRows = () =>
        {
            calls++;
            return new LookRows([new("preset", 1, 0x8dda1c5c, 0, ["female"]), new("colour", 0, 0x77, 0, ["000000", "000000", "-"])], hasUi: false);
        };
        Assert.True(CharacterCatalog.FromGame);
        Assert.Single(CharacterCatalog.Presets);
        Assert.Equal(BodyType.Female, CharacterCatalog.Presets[0].Body);
        Assert.Equal(CharacterColorKind.Unknown, CharacterCatalog.Color(new(0x77))!.Kind);
        Assert.Equal(15, CharacterCatalog.SkinColors.Count);   // the table's lists stay
        var before = calls;
        _ = CharacterCatalog.Presets;
        Assert.Equal(before, calls);   // read once
    }

    [Fact]
    public void A_game_read_that_fails_keeps_the_table()
    {
        CharacterCatalog.LiveRows = () => throw new InvalidDataException("no collection");
        Assert.False(CharacterCatalog.FromGame);
        Assert.Equal(54, CharacterCatalog.Presets.Count);
        CharacterCatalog.LiveRows = () => throw new InvalidOperationException("not again");
        Assert.Equal(25, CharacterCatalog.Presets.Count(p => p.Offered));   // tried once only
    }
}
