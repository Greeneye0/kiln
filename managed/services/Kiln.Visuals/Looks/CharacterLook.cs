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
    internal const string Url = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx037";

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
/// type"). Other byte values pass through unchanged. Since 0.2.0-dev.33.17.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum BodyType : byte
{
    /// <summary>The female body (0).</summary>
    Female = 0,

    /// <summary>The male body (1).</summary>
    Male = 1,
}

// kiln-game-value: not a game value: Kiln's own BodyPartSlot ordinal (mapped via kiln.types in native)
/// <summary>One of the 15 humanoid body-part slots on the existing player rig (matching the game's <c>BodyPart_*</c>
/// visual slots). Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum BodyPartSlot : byte
{
    /// <summary>Head mesh (<c>BodyPart_Head</c>).</summary>
    Head = 0,

    /// <summary>Hairstyle mesh (<c>BodyPart_Hair</c>).</summary>
    Hair = 1,

    /// <summary>Eyebrow mesh (<c>BodyPart_EyeBrow</c>; empty in vanilla presets).</summary>
    EyeBrow = 2,

    /// <summary>Beard mesh (<c>BodyPart_Beard</c>).</summary>
    Beard = 3,

    /// <summary>Neck mesh (<c>BodyPart_Neck</c>).</summary>
    Neck = 4,

    /// <summary>Collar / upper-shoulders mesh (<c>BodyPart_Collar</c>).</summary>
    Collar = 5,

    /// <summary>Chest mesh (<c>BodyPart_Chest</c>).</summary>
    Chest = 6,

    /// <summary>Waist mesh (<c>BodyPart_Waist</c>).</summary>
    Waist = 7,

    /// <summary>Hips / pelvis mesh (<c>BodyPart_Crotch</c>).</summary>
    Crotch = 8,

    /// <summary>Upper-arms mesh (<c>BodyPart_UpperArms</c>).</summary>
    UpperArms = 9,

    /// <summary>Forearms mesh (<c>BodyPart_LowerArms</c>).</summary>
    LowerArms = 10,

    /// <summary>Hands mesh (<c>BodyPart_Hands</c>).</summary>
    Hands = 11,

    /// <summary>Thighs / upper-legs mesh (<c>BodyPart_UpperLegs</c>).</summary>
    UpperLegs = 12,

    /// <summary>Shins / lower-legs mesh (<c>BodyPart_LowerLegs</c>).</summary>
    LowerLegs = 13,

    /// <summary>Feet mesh (<c>BodyPart_Feet</c>).</summary>
    Feet = 14,
}

/// <summary>A character preset: the game's <c>CharacterPresetId</c>, FNV-1a-32 of the preset's GUID. The creator's preset
/// tab lists 25 of the game's 54; the rest are NPC presets. <c>default</c> is <see cref="None"/>. Since 0.2.0-dev.33.17.</summary>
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
/// FNV-1a-32 of the colour's GUID. <c>default</c> is <see cref="None"/>. Since 0.2.0-dev.33.17.</summary>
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
/// <c>default</c> is <see cref="None"/>. Since 0.2.0-dev.33.17.</summary>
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

/// <summary>A hairstyle, beard or body part: the item the game draws in a humanoid body slot (an <see cref="ItemId"/>;
/// the game's styles and parts are <c>VC_Hair...</c>, <c>VC_Beard...</c> and <c>VC_Body_...</c> items, a mod's are its
/// own items). Converts from and to <see cref="ItemId"/>. <c>default</c> is <see cref="None"/>. Since 0.2.0-dev.33.17.</summary>
/// <param name="Value">The item id; 0 is none (no hair, no beard, or hidden body part).</param>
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
/// creator upload hold (37 bytes for characters from before revision 5). Since 0.2.0-dev.33.17.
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

    // A copy of a saved look keeps the original game base. WithPreset is a new
    // selection, even for the same id. Neither equality nor packing includes this.
    internal (CharacterLook Game, CharacterLook Worn)? Carried { get; init; }

    // CurrentLook can carry a player's barber tile through a mod's unrelated
    // "with" edit. Assigning the style explicitly is a mod choice, even when
    // it assigns the same id. These flags are not part of the look's value.
    internal bool BarberHair { get; init; }
    internal bool BarberBeard { get; init; }

    /// <summary>The hairstyle (<see cref="LookItemRef.None"/>: bald).</summary>
    public LookItemRef Hair { get; init { field = value; BarberHair = false; } }

    /// <summary>The beard (<see cref="LookItemRef.None"/>: none).</summary>
    public LookItemRef Beard { get; init { field = value; BarberBeard = false; } }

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

    private static readonly IReadOnlyDictionary<BodyPartSlot, LookItemRef> EmptyParts =
        new Dictionary<BodyPartSlot, LookItemRef>().AsReadOnly();

    private IReadOnlyDictionary<BodyPartSlot, LookItemRef> _parts = EmptyParts;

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
        init
        {
            _shape = value ?? BodyShape.Normal;
            ShapeNamed = true;
        }
    }

    // Somebody gave the look this shape, the game's size too. CurrentLook at the barber shows the size the character has
    // without it, so a draft made from that look names the size only when a mod sets one. Not part of the look's value.
    internal bool ShapeNamed { get; init; }

    /// <summary>Custom body-part overrides on the existing player rig for the 13 body slots other than
    /// <see cref="BodyPartSlot.Hair"/> and <see cref="BodyPartSlot.Beard"/> (which are <see cref="Hair"/> and
    /// <see cref="Beard"/>). Missing slot: the preset's default part draws (a mod preset's: its base preset's).
    /// <see cref="LookItemRef.None"/>: the slot is hidden. Non-zero item id: that part draws on Kiln clients (carried in
    /// Kiln's look overlay; the game's 38-byte look stays vanilla-valid for players without Kiln). <see cref="WithPreset"/>
    /// puts a mod preset's own parts here (<see cref="CharacterPresetInfo.Parts"/>). Prefer <see cref="WithPart"/>,
    /// <see cref="WithoutPart"/> and <see cref="WithoutParts"/> to edit. Since 0.2.0-dev.33.18 (experimental).</summary>
    public IReadOnlyDictionary<BodyPartSlot, LookItemRef> Parts
    {
        get => _parts;
        init => _parts = SnapshotParts(value);
    }

    private IReadOnlyDictionary<BodyPlaceRef, PlacedPart> _places = BodyPlaces.Nothing;

    /// <summary>What the character wears in mods' places (<see cref="BodyPlaces"/>): one part per place, any number of
    /// places. Kiln's look layer only, as <see cref="Parts"/>: the 38-byte form (<see cref="Encode"/>) has no place for it,
    /// and players without Kiln don't see it. Prefer <see cref="WithPlace"/>, <see cref="WithoutPlace"/> and
    /// <see cref="WithoutPlaces"/> to edit. Since 0.2.0-dev.33.34 (experimental, not yet seen in a real game).</summary>
    public IReadOnlyDictionary<BodyPlaceRef, PlacedPart> Places
    {
        get => _places;
        init => _places = SnapshotPlaces(value);
    }

    /// <summary>A short name of the look, never null or empty: its preset, body, skin and hair
    /// ("Preset 07 (Female), Skin 03, Hair: Pony Bun, Hair Colour 12"), plus the count of custom body parts when any are
    /// set, then the shape when it isn't the game's size (", Height 1.2"). Any thread.</summary>
    public string DisplayName =>
        $"{Preset.DisplayName} ({Body}), {Skin.DisplayName}, {Hair.DisplayName}, {HairColor.DisplayName}" +
        (_parts.Count == 0 ? "" : $", {_parts.Count} custom {(_parts.Count == 1 ? "part" : "parts")}") +
        (_places.Count == 0 ? "" : $", {_places.Count} in places") +
        (_shape.IsNormal ? "" : $", {_shape.DisplayName}");

    /// <summary>The item in body slot <paramref name="slot"/>: <see cref="Hair"/> for <see cref="BodyPartSlot.Hair"/>,
    /// <see cref="Beard"/> for <see cref="BodyPartSlot.Beard"/>, or the override in <see cref="Parts"/> (null when the
    /// slot uses the preset's default; <see cref="LookItemRef.None"/> when hidden).</summary>
    /// <param name="slot">The body part slot.</param>
    /// <returns>The item reference, or null when the preset's default draws.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is not a valid <see cref="BodyPartSlot"/>.</exception>
    public LookItemRef? Part(BodyPartSlot slot)
    {
        if (!Enum.IsDefined(slot)) throw new ArgumentOutOfRangeException(nameof(slot), slot, "not a valid BodyPartSlot");
        if (slot == BodyPartSlot.Hair) return Hair;
        if (slot == BodyPartSlot.Beard) return Beard;
        return _parts.TryGetValue(slot, out var item) ? item : null;
    }

    /// <summary>The look with <paramref name="item"/> assigned to body slot <paramref name="slot"/> (replaces the preset's
    /// part, adds into an empty slot such as <see cref="BodyPartSlot.EyeBrow"/>, or hides the slot when
    /// <paramref name="item"/> is <see cref="LookItemRef.None"/>). For <see cref="BodyPartSlot.Hair"/> and
    /// <see cref="BodyPartSlot.Beard"/> sets <see cref="Hair"/> or <see cref="Beard"/>.</summary>
    /// <param name="slot">The body part slot.</param>
    /// <param name="item">The body part item, or <see cref="LookItemRef.None"/> to hide the slot (or bald / no beard).</param>
    /// <returns>The new look.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is not a valid <see cref="BodyPartSlot"/>.</exception>
    public CharacterLook WithPart(BodyPartSlot slot, LookItemRef item)
    {
        if (!Enum.IsDefined(slot)) throw new ArgumentOutOfRangeException(nameof(slot), slot, "not a valid BodyPartSlot");
        if (slot == BodyPartSlot.Hair) return this with { Hair = item };
        if (slot == BodyPartSlot.Beard) return this with { Beard = item };
        var next = new Dictionary<BodyPartSlot, LookItemRef>(_parts.Count + 1);
        foreach (var kv in _parts) next[kv.Key] = kv.Value;
        next[slot] = item;
        return this with { Parts = next };
    }

    /// <summary>The look with the custom override for <paramref name="slot"/> removed so the preset's default part draws.
    /// For <see cref="BodyPartSlot.Hair"/> and <see cref="BodyPartSlot.Beard"/> restores the preset's style (or
    /// <see cref="LookItemRef.None"/> when the preset is unknown).</summary>
    /// <param name="slot">The body part slot.</param>
    /// <returns>The new look.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is not a valid <see cref="BodyPartSlot"/>.</exception>
    public CharacterLook WithoutPart(BodyPartSlot slot)
    {
        if (!Enum.IsDefined(slot)) throw new ArgumentOutOfRangeException(nameof(slot), slot, "not a valid BodyPartSlot");
        if (slot == BodyPartSlot.Hair) return this with { Hair = CharacterCatalog.Preset(Preset)?.Hair ?? LookItemRef.None };
        if (slot == BodyPartSlot.Beard) return this with { Beard = CharacterCatalog.Preset(Preset)?.Beard ?? LookItemRef.None };
        if (!_parts.ContainsKey(slot)) return this;
        if (_parts.Count == 1) return this with { Parts = EmptyParts };
        var next = new Dictionary<BodyPartSlot, LookItemRef>(_parts.Count - 1);
        foreach (var kv in _parts)
            if (kv.Key != slot) next[kv.Key] = kv.Value;
        return this with { Parts = next };
    }

    /// <summary>The look with all custom overrides in <see cref="Parts"/> cleared so the preset's body parts draw (a mod
    /// preset's own parts go too: its base preset's draw; <see cref="WithPreset"/> gives them back).</summary>
    /// <returns>The new look.</returns>
    public CharacterLook WithoutParts() => _parts.Count == 0 ? this : this with { Parts = EmptyParts };

    /// <summary>What a place holds (null: nothing).</summary>
    /// <param name="place">The place.</param>
    public PlacedPart? Place(BodyPlaceRef place) => place.Key is not null && _places.TryGetValue(place, out var p) ? p : null;

    /// <summary>The look with <paramref name="part"/> in <paramref name="place"/>, over what was there. A part of
    /// <see cref="LookItemRef.None"/> leaves the place empty.</summary>
    /// <param name="place">The place.</param>
    /// <param name="part">The part and its colours.</param>
    /// <returns>The new look.</returns>
    public CharacterLook WithPlace(BodyPlaceRef place, PlacedPart part)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentException.ThrowIfNullOrEmpty(place.Key, nameof(place));
        if (part.Part.IsNone) return WithoutPlace(place);
        var next = new Dictionary<BodyPlaceRef, PlacedPart>(_places) { [place] = part };
        return this with { Places = next };
    }

    /// <summary>The look with <paramref name="place"/> empty.</summary>
    /// <param name="place">The place.</param>
    /// <returns>The new look.</returns>
    public CharacterLook WithoutPlace(BodyPlaceRef place)
    {
        if (place.Key is null || !_places.ContainsKey(place)) return this;
        var next = new Dictionary<BodyPlaceRef, PlacedPart>(_places);
        next.Remove(place);
        return this with { Places = next };
    }

    /// <summary>The look with every place empty.</summary>
    /// <returns>The new look.</returns>
    public CharacterLook WithoutPlaces() => _places.Count == 0 ? this : this with { Places = BodyPlaces.Nothing };

    private static IReadOnlyDictionary<BodyPlaceRef, PlacedPart> SnapshotPlaces(IReadOnlyDictionary<BodyPlaceRef, PlacedPart>? value)
    {
        if (value is null || value.Count == 0) return BodyPlaces.Nothing;
        var copy = new Dictionary<BodyPlaceRef, PlacedPart>(value.Count);
        foreach (var (place, part) in value)
        {
            if (string.IsNullOrEmpty(place.Key)) throw new ArgumentException("Places holds a place without a name", nameof(value));
            if (part is null || part.Part.IsNone) continue;
            copy[place] = part;
        }
        return copy.Count == 0 ? BodyPlaces.Nothing : copy.AsReadOnly();
    }

    /// <inheritdoc />
    public bool Equals(CharacterLook? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        if (Body != other.Body || Voice != other.Voice || Preset != other.Preset || Hair != other.Hair ||
            Beard != other.Beard || HairColor != other.HairColor || BeardColor != other.BeardColor ||
            Skin != other.Skin || EyeBrows != other.EyeBrows || Eyes != other.Eyes ||
            NewProportions != other.NewProportions || Shape != other.Shape || _parts.Count != other._parts.Count ||
            _places.Count != other._places.Count)
            return false;
        foreach (var (slot, item) in _parts)
            if (!other._parts.TryGetValue(slot, out var o) || o != item) return false;
        foreach (var (place, part) in _places)
            if (!other._places.TryGetValue(place, out var o) || o != part) return false;
        return true;
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Body);
        hc.Add(Voice);
        hc.Add(Preset);
        hc.Add(Hair);
        hc.Add(Beard);
        hc.Add(HairColor);
        hc.Add(BeardColor);
        hc.Add(Skin);
        hc.Add(EyeBrows);
        hc.Add(Eyes);
        hc.Add(NewProportions);
        hc.Add(Shape);
        var partsHash = 0;
        foreach (var (slot, item) in _parts)
            partsHash ^= HashCode.Combine(slot, item);
        hc.Add(partsHash);
        var placesHash = 0;
        foreach (var (place, part) in _places)
            placesHash ^= HashCode.Combine(place, part);
        hc.Add(placesHash);
        return hc.ToHashCode();
    }

    private static IReadOnlyDictionary<BodyPartSlot, LookItemRef> SnapshotParts(IReadOnlyDictionary<BodyPartSlot, LookItemRef>? value)
    {
        if (value is null || value.Count == 0) return EmptyParts;
        if (ReferenceEquals(value, EmptyParts)) return EmptyParts;
        var copy = new Dictionary<BodyPartSlot, LookItemRef>(value.Count);
        foreach (var (slot, item) in value)
        {
            if (!Enum.IsDefined(slot))
                throw new ArgumentOutOfRangeException(nameof(value), slot, "Parts contains an invalid BodyPartSlot");
            if (slot is BodyPartSlot.Hair or BodyPartSlot.Beard)
                throw new ArgumentException($"Use CharacterLook.{slot} or WithPart(BodyPartSlot.{slot}, ...) instead of Parts.", nameof(value));
            copy[slot] = item;
        }
        return copy.AsReadOnly();
    }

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
    /// preset's body type, voice, hairstyle, beard and five colours, and the preset itself. The custom <see cref="Parts"/>
    /// overrides and every place go, and the preset's own come in their place (<see cref="CharacterPresetInfo.Parts"/>, and
    /// the places it names: a mod's preset may give some; the game's give none, their parts are the game's own). Per-slot
    /// changes after this (<see cref="WithPart"/>, <see cref="WithPlace"/>) win over the preset's.
    /// <see cref="NewProportions"/> and <see cref="Shape"/> stay (presets don't carry them). A preset
    /// <see cref="CharacterCatalog"/> doesn't know (a mod that isn't loaded) only changes <see cref="Preset"/> and clears
    /// <see cref="Parts"/> and <see cref="Places"/>.</summary>
    /// <param name="preset">The preset.</param>
    /// <returns>The new look.</returns>
    public CharacterLook WithPreset(CharacterPresetRef preset)
    {
        if (CharacterCatalog.Preset(preset) is not { } p)
            return this with { Preset = preset, Carried = null, Parts = EmptyParts, Places = BodyPlaces.Nothing };
        return this with
        {
            Preset = preset, Carried = null, Body = p.Body, Voice = p.Voice, Hair = p.Hair, Beard = p.Beard, HairColor = p.HairColor,
            BeardColor = p.BeardColor, Skin = p.Skin, EyeBrows = p.EyeBrows, Eyes = p.Eyes, Parts = p.Parts,
            Places = PresetPlaces(preset),
        };
    }

    /// <summary>The places a mod's preset names, with the parts loaded now (a part no loaded mod has is left out).</summary>
    internal static IReadOnlyDictionary<BodyPlaceRef, PlacedPart> PresetPlaces(CharacterPresetRef preset)
    {
        if (ModLooks.Preset(preset.Value)?.Places is not { Count: > 0 } named) return BodyPlaces.Nothing;
        var places = new Dictionary<BodyPlaceRef, PlacedPart>(named.Count);
        foreach (var (place, part) in named)
            if (BodyPlaceCatalog.FindPart(part) is { } p) places[new BodyPlaceRef(BodyPlaceCatalog.ResolvePlace(place))] = new PlacedPart(new LookItemRef(p.Item));
        return places;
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
