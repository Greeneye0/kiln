// SPDX-License-Identifier: MIT
// CharacterLook (0.2.0-dev.33.17, experimental KILNX037): the typed form of a character's appearance, the game's
// keen::CharacterSetup. Mods see the packed form a save and the creator upload hold (38 bytes: u8 gender, u32 voicePackId,
// presetId, hair, beard, hairColorId, beardColorId, skinColor, eyeBrowColor, eyeColor, u8 useNewProportions; 37 bytes below
// character revision 5, without the last byte; docs/re/player-storage.md). Kiln alone reads and writes the 44-byte ECS
// component (gender u8 +0, voicePackId +4, presetId +8, hair +0xc, beard +0x10, hairColorId +0x14, beardColorId +0x18,
// skinColor +0x1c, eyeBrowColor +0x20, eyeColor +0x24, useNewProportions u8 +0x28; docs/re/character-editor-creator.md):
// that in-memory layout is the game's, so it stays internal (review of char-1a-look). Every id is the game's FNV-1a-32 of
// the thing's GUID; the id types name themselves through CharacterCatalog.
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Kiln;

/// <summary>The experimental id of the character look API (<c>KILNX037</c>) and its documentation link.</summary>
internal static class LookApi
{
    internal const string Id = "KILNX037";
    internal const string Url = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx037";

    /// <summary>The game's id of a GUID reference: FNV-1a-32 of its 16 bytes as stored; 0 for <see cref="Guid.Empty"/>.</summary>
    internal static uint IdOf(Guid guid)
    {
        if (guid == Guid.Empty) return 0;
        Span<byte> b = stackalloc byte[16];
        guid.TryWriteBytes(b);
        var h = 0x811c9dc5u;
        foreach (var x in b) h = (h ^ x) * 0x01000193u;
        return h;
    }

    internal static string Hex(uint v) => v.ToString("x8", CultureInfo.InvariantCulture);
}

/// <summary>The body a character is drawn with: the game's <c>keen::Gender</c>, picked in the creator's preset tab ("Body
/// type"). Other byte values pass through unchanged. Since 0.2.0-dev.33.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum BodyType : byte
{
    /// <summary>The female body (0).</summary>
    Female = 0,

    /// <summary>The male body (1).</summary>
    Male = 1,
}

/// <summary>A character preset: the game's <c>CharacterPresetId</c>, FNV-1a-32 of the preset's GUID. The creator's preset
/// tab lists 25 of the game's 54; the rest are NPC presets. <c>default</c> is <see cref="None"/>. Since 0.2.0-dev.33.</summary>
/// <param name="Value">The id; 0 is none.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public readonly record struct CharacterPresetRef(uint Value)
{
    /// <summary>No preset (0).</summary>
    public static readonly CharacterPresetRef None = default;

    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Value == 0;

    /// <summary>The preset's name, never null or empty: the creator's number ("Preset 07"; the game labels its tiles with
    /// the number only), "Preset 8dda1c5c" for one the creator doesn't offer, "No preset" for <see cref="None"/>. Any
    /// thread.</summary>
    public string DisplayName => CharacterCatalog.NameOf(this);

    /// <summary>The id the game gives the preset with this GUID.</summary>
    public static CharacterPresetRef Of(Guid preset) => new(LookApi.IdOf(preset));

    /// <summary>The id as <c>0x&lt;8 hex digits&gt;</c>.</summary>
    public override string ToString() => $"0x{LookApi.Hex(Value)}";
}

/// <summary>A colour preset of a character (skin, hair, beard, eyes or eyebrows): the game's <c>ColorPresetId</c>,
/// FNV-1a-32 of the colour's GUID. <c>default</c> is <see cref="None"/>. Since 0.2.0-dev.33.</summary>
/// <param name="Value">The id; 0 is none.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public readonly record struct CharacterColorRef(uint Value)
{
    /// <summary>No colour (0).</summary>
    public static readonly CharacterColorRef None = default;

    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Value == 0;

    /// <summary>The colour's name, never null or empty: its list and the creator's number in it ("Skin 03", "Hair Colour
    /// 12", "Eye Colour 02", "Eyebrow Colour 05"), "Colour 1aae2ee7" for one the creator doesn't list, "No colour" for
    /// <see cref="None"/>. Any thread.</summary>
    public string DisplayName => CharacterCatalog.NameOf(this);

    /// <summary>The id the game gives the colour preset with this GUID.</summary>
    public static CharacterColorRef Of(Guid color) => new(LookApi.IdOf(color));

    /// <summary>The id as <c>0x&lt;8 hex digits&gt;</c>.</summary>
    public override string ToString() => $"0x{LookApi.Hex(Value)}";
}

/// <summary>A voice pack: the game's <c>VoicePackId</c>, FNV-1a-32 of the <c>keen::VoicePackResource</c> GUID.
/// <c>default</c> is <see cref="None"/>. Since 0.2.0-dev.33.</summary>
/// <param name="Value">The id; 0 is none.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public readonly record struct VoicePackRef(uint Value)
{
    /// <summary>No voice (0).</summary>
    public static readonly VoicePackRef None = default;

    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Value == 0;

    /// <summary>The voice's name, never null or empty: the creator's number ("Voice 04"), "Voice 28c5c26c" for one it
    /// doesn't list, "No voice" for <see cref="None"/>. Any thread.</summary>
    public string DisplayName => CharacterCatalog.NameOf(this);

    /// <summary>The id the game gives the voice pack resource with this GUID.</summary>
    public static VoicePackRef Of(Guid voicePack) => new(LookApi.IdOf(voicePack));

    /// <summary>The id as <c>0x&lt;8 hex digits&gt;</c>.</summary>
    public override string ToString() => $"0x{LookApi.Hex(Value)}";
}

/// <summary>A hairstyle or beard: the item the game draws in the body's hair or beard slot (an <see cref="ItemId"/>; the
/// game's styles are <c>VC_Hair...</c> and <c>VC_Beard...</c> items, a mod's are its own items). Converts from and to
/// <see cref="ItemId"/>. <c>default</c> is <see cref="None"/>. Since 0.2.0-dev.33.</summary>
/// <param name="Value">The item id; 0 is none (no hair, no beard).</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public readonly record struct LookItemRef(uint Value)
{
    /// <summary>No item (0): no hair or no beard.</summary>
    public static readonly LookItemRef None = default;

    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Value == 0;

    /// <summary>The item.</summary>
    public ItemId Item => new(Value);

    /// <summary>The style's name, never null or empty: the item's name ("Hair: Pony Bun", "Beard: Chin Curtain" for the
    /// game's styles, which have no text of their own), "None" for <see cref="None"/>. Any thread.</summary>
    public string DisplayName => CharacterCatalog.NameOf(this);

    /// <summary>The style of an item.</summary>
    public static implicit operator LookItemRef(ItemId item) => new(item.Value);

    /// <summary>The item of a style.</summary>
    public static implicit operator ItemId(LookItemRef style) => new(style.Value);

    /// <summary>The id as <c>0x&lt;8 hex digits&gt;</c>.</summary>
    public override string ToString() => $"0x{LookApi.Hex(Value)}";
}

/// <summary>
/// A character's look, typed: the game's <c>keen::CharacterSetup</c> (what the creator and the barber pick). Immutable; change
/// it with <c>with</c> (<c>look with { Skin = CharacterCatalog.SkinColors[4].Id }</c>) and apply it with
/// <see cref="Appearance.Set"/>. <see cref="Decode"/> reads and <see cref="Encode"/> writes the 38-byte form saves and the
/// creator upload hold (37 bytes for characters from before revision 5). Since 0.2.0-dev.33.
/// </summary>
/// <remarks>Ids are kept as they are: a look may name a preset, colour or item the game doesn't have, and Kiln refuses none
/// (mechanism, not policy). In the game's own bytes such an id draws nothing in those body slots
/// (docs/re/character-editor-body.md), so <see cref="Appearance.Set"/> keeps it in Kiln's look overlay instead.
/// <see cref="CharacterCatalog"/> lists the game's own.</remarks>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record CharacterLook
{
    /// <summary>The packed form's size: 38 bytes (character revision 5 and later).</summary>
    public const int PackedSize = 38;

    /// <summary>The packed form's size below character revision 5: 37 bytes (no <see cref="NewProportions"/> byte).</summary>
    public const int OldPackedSize = 37;

    /// <summary>The ECS component's size (<c>CharacterSetup</c> in memory): 44 bytes. Kiln's own (the layout is the game's).</summary>
    internal const int ComponentSize = 44;

    /// <summary>The body type (the creator's preset tab picks it with the preset).</summary>
    public BodyType Body { get; init; }

    /// <summary>The voice pack.</summary>
    public VoicePackRef Voice { get; init; }

    /// <summary>The preset: the body parts (head, torso, arms, legs) the game draws come from it.</summary>
    public CharacterPresetRef Preset { get; init; }

    /// <summary>The hairstyle (<see cref="LookItemRef.None"/>: bald).</summary>
    public LookItemRef Hair { get; init; }

    /// <summary>The beard (<see cref="LookItemRef.None"/>: none).</summary>
    public LookItemRef Beard { get; init; }

    /// <summary>The hair's colour preset.</summary>
    public CharacterColorRef HairColor { get; init; }

    /// <summary>The beard's colour preset (the creator offers the hair colours).</summary>
    public CharacterColorRef BeardColor { get; init; }

    /// <summary>The skin's colour preset.</summary>
    public CharacterColorRef Skin { get; init; }

    /// <summary>The eyebrows' colour preset.</summary>
    public CharacterColorRef EyeBrows { get; init; }

    /// <summary>The eyes' colour preset.</summary>
    public CharacterColorRef Eyes { get; init; }

    /// <summary>The game's <c>useNewProportions</c> flag: the creator sets it for every new character (characters from
    /// before revision 5 have it off).</summary>
    public bool NewProportions { get; init; }

    private readonly BodyShape _shape = BodyShape.Normal;

    /// <summary>The body's shape (its size; <see cref="BodyShape.Normal"/> by default, also when set to null). Kiln's look
    /// layer only: the game's bytes have no place for it, so <see cref="Encode"/> leaves it out, <see cref="Decode"/> gives
    /// <see cref="BodyShape.Normal"/>, and players without Kiln see the game's size. <see cref="CharacterBody"/> reads and
    /// sets it on its own.</summary>
    public BodyShape Shape
    {
        get => _shape;
        init => _shape = value ?? BodyShape.Normal;
    }

    /// <summary>A short name of the look, never null or empty: its preset, body, skin and hair
    /// ("Preset 07 (Female), Skin 03, Hair: Pony Bun, Hair Colour 12"), then the shape when it isn't the game's size
    /// (", Height 1.2"). Any thread.</summary>
    public string DisplayName =>
        $"{Preset.DisplayName} ({Body}), {Skin.DisplayName}, {Hair.DisplayName}, {HairColor.DisplayName}" +
        (_shape.IsNormal ? "" : $", {_shape.DisplayName}");

    /// <summary>Reads a look from the packed form, told apart by length: 38 bytes, or 37 (before character revision 5:
    /// <see cref="NewProportions"/> false). Little-endian.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The look.</returns>
    /// <exception cref="ArgumentException"><paramref name="bytes"/> is not 37 or 38 bytes long.</exception>
    public static CharacterLook Decode(ReadOnlySpan<byte> bytes) => bytes.Length switch
    {
        PackedSize or OldPackedSize => new CharacterLook
        {
            Body = (BodyType)bytes[0],
            Voice = new(U32(bytes, 1)),
            Preset = new(U32(bytes, 5)),
            Hair = new(U32(bytes, 9)),
            Beard = new(U32(bytes, 13)),
            HairColor = new(U32(bytes, 17)),
            BeardColor = new(U32(bytes, 21)),
            Skin = new(U32(bytes, 25)),
            EyeBrows = new(U32(bytes, 29)),
            Eyes = new(U32(bytes, 33)),
            NewProportions = bytes.Length == PackedSize && bytes[37] != 0,
        },
        _ => throw new ArgumentException(
            $"a character look is {PackedSize} bytes ({OldPackedSize} below revision 5), not {bytes.Length}", nameof(bytes)),
    };

    /// <summary>Reads the 44-byte ECS component (<c>CharacterSetup</c> in memory). Kiln's own.</summary>
    internal static CharacterLook DecodeComponent(ReadOnlySpan<byte> bytes) => bytes.Length == ComponentSize
        ? new CharacterLook
        {
            Body = (BodyType)bytes[0],
            Voice = new(U32(bytes, 0x04)),
            Preset = new(U32(bytes, 0x08)),
            Hair = new(U32(bytes, 0x0c)),
            Beard = new(U32(bytes, 0x10)),
            HairColor = new(U32(bytes, 0x14)),
            BeardColor = new(U32(bytes, 0x18)),
            Skin = new(U32(bytes, 0x1c)),
            EyeBrows = new(U32(bytes, 0x20)),
            Eyes = new(U32(bytes, 0x24)),
            NewProportions = bytes[0x28] != 0,  // kiln-game-value: kept: CharacterSetup's new-proportions byte, the same 44-byte layout on every sigdb client and server build (char-1a-look review 12-18; characters/tests/character_editor_sigdb_test.py checks it per build), size checked at runtime
        }
        : throw new ArgumentException($"the component is {ComponentSize} bytes, not {bytes.Length}", nameof(bytes));

    /// <summary>The 38-byte packed form (what a save and the creator upload hold; the launcher's save editor reads it).
    /// <see cref="Shape"/> is not in it (Kiln's look layer keeps it).</summary>
    /// <returns>A new array of <see cref="PackedSize"/> bytes.</returns>
    public byte[] Encode()
    {
        var b = new byte[PackedSize];
        b[0] = (byte)Body;
        W(b, 1, Voice.Value);
        W(b, 5, Preset.Value);
        W(b, 9, Hair.Value);
        W(b, 13, Beard.Value);
        W(b, 17, HairColor.Value);
        W(b, 21, BeardColor.Value);
        W(b, 25, Skin.Value);
        W(b, 29, EyeBrows.Value);
        W(b, 33, Eyes.Value);
        b[37] = NewProportions ? (byte)1 : (byte)0;
        return b;
    }

    /// <summary>Writes the 44-byte ECS component form into <paramref name="component"/>: the ten fields at their offsets,
    /// padding bytes left as they are (the game's component keeps them zero).</summary>
    internal void EncodeComponent(Span<byte> component)
    {
        if (component.Length < ComponentSize) throw new ArgumentException($"the component is {ComponentSize} bytes", nameof(component));
        component[0] = (byte)Body;
        W(component, 0x04, Voice.Value);
        W(component, 0x08, Preset.Value);
        W(component, 0x0c, Hair.Value);
        W(component, 0x10, Beard.Value);
        W(component, 0x14, HairColor.Value);
        W(component, 0x18, BeardColor.Value);
        W(component, 0x1c, Skin.Value);
        W(component, 0x20, EyeBrows.Value);
        W(component, 0x24, Eyes.Value);
        component[0x28] = NewProportions ? (byte)1 : (byte)0;  // kiln-game-value: kept: CharacterSetup's new-proportions byte, the same 44-byte layout on every sigdb client and server build (char-1a-look review 12-18; characters/tests/character_editor_sigdb_test.py checks it per build), size checked at runtime
    }

    /// <summary>The look with <paramref name="preset"/> applied the way the game's creator applies a preset tile: the
    /// preset's body type, voice, hairstyle, beard and five colours, and the preset itself. <see cref="NewProportions"/>
    /// stays (presets don't carry it). A preset <see cref="CharacterCatalog"/> doesn't know only changes
    /// <see cref="Preset"/>.</summary>
    /// <param name="preset">The preset.</param>
    /// <returns>The new look.</returns>
    public CharacterLook WithPreset(CharacterPresetRef preset)
    {
        if (CharacterCatalog.Preset(preset) is not { } p) return this with { Preset = preset };
        return this with
        {
            Preset = preset, Body = p.Body, Voice = p.Voice, Hair = p.Hair, Beard = p.Beard, HairColor = p.HairColor,
            BeardColor = p.BeardColor, Skin = p.Skin, EyeBrows = p.EyeBrows, Eyes = p.Eyes,
        };
    }

    /// <summary>The look of a new character made from <paramref name="preset"/>: <see cref="WithPreset"/> on an empty look,
    /// with <see cref="NewProportions"/> on (as the creator does).</summary>
    /// <param name="preset">The preset.</param>
    /// <returns>The look.</returns>
    public static CharacterLook FromPreset(CharacterPresetRef preset) =>
        new CharacterLook { NewProportions = true }.WithPreset(preset);

    /// <summary>The packed form in lowercase hex (76 digits), as server character profiles write an appearance.</summary>
    /// <returns>The hex text.</returns>
    public string ToHex() => Convert.ToHexStringLower(Encode());

    /// <summary>Reads a look from hex text of a form <see cref="Decode"/> takes (76 digits, or 74 before revision 5).</summary>
    /// <param name="hex">The hex text.</param>
    /// <returns>The look.</returns>
    /// <exception cref="FormatException"><paramref name="hex"/> is not hex.</exception>
    /// <exception cref="ArgumentException">It is not 37 or 38 bytes.</exception>
    public static CharacterLook FromHex(string hex) => Decode(Convert.FromHexString(hex ?? throw new ArgumentNullException(nameof(hex))));

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;

    private static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    private static void W(Span<byte> b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b[at..], v);
}
