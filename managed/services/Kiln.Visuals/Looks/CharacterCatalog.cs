// SPDX-License-Identifier: MIT
// CharacterCatalog (0.2.0-dev.33.17, experimental KILNX037): the game's character look lists in the creator's order (presets,
// skin, hair, eye and eyebrow colours, voices, hairstyles, beards) and the names of the look id types. Two sources, one row
// model (LookRow, the columns of tools/kfc/kfc/characterlooks.py):
//  - Data/character-looks.tsv, shipped with Kiln (kfc.py character-looks): what a dedicated server needs, as it has no UI
//    bundle (FbUiBundle.characterCustomizationOptions is client data) and the preset collection alone doesn't say which list
//    a colour is in;
//  - the running game's own data through ReflectedResources (CharacterCatalogLive): the whole lists on a client, the
//    presets and colours on a server (merged with the table: the table gives the kinds and numbers, the game the values).
// Reads never wait on game data: the id types' DisplayName uses what is loaded (the table at first); the catalog's lists
// load the game's data on first use when kiln.assets can read it.
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace Kiln;

/// <summary>Which of the creator's colour lists a <see cref="CharacterColorInfo"/> is in. Since 0.2.0-dev.33.17.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum CharacterColorKind
{
    /// <summary>In none of the creator's lists (a colour of the game's data the creator doesn't offer).</summary>
    Unknown = 0,

    /// <summary>A skin colour (the creator's Skin tab).</summary>
    Skin = 1,

    /// <summary>A hair colour (the Hair Colour and Beard Colour tabs): drawn through a colour gradient texture.</summary>
    Hair = 2,

    /// <summary>An eye colour.</summary>
    Eyes = 3,

    /// <summary>An eyebrow colour.</summary>
    EyeBrows = 4,

    /// <summary>A beard colour only: a mod's (<c>CharacterColorBlock</c>). The game's beards take its hair colours, and a mod's
    /// <see cref="Hair"/> colours are offered for beards too (<see cref="CharacterCatalog.BeardColors"/>).</summary>
    Beard = 5,
}

/// <summary>Whether a <see cref="LookItemInfo"/> is a hairstyle or a beard. Since 0.2.0-dev.33.17.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum LookItemKind
{
    /// <summary>A hairstyle (the body's hair slot).</summary>
    Hair = 0,

    /// <summary>A beard (the body's beard slot).</summary>
    Beard = 1,
}

/// <summary>One of the game's character presets: the body parts it draws and the voice, styles and colours the creator
/// gives a character made from it. Since 0.2.0-dev.33.17.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class CharacterPresetInfo
{
    internal CharacterPresetInfo(CharacterPresetRef id, int number, BodyType body, VoicePackRef voice, LookItemRef hair,
        LookItemRef beard, CharacterColorRef hairColor, CharacterColorRef beardColor, CharacterColorRef skin,
        CharacterColorRef eyeBrows, CharacterColorRef eyes)
    {
        Id = id; Number = number; Body = body; Voice = voice; Hair = hair; Beard = beard; HairColor = hairColor;
        BeardColor = beardColor; Skin = skin; EyeBrows = eyeBrows; Eyes = eyes;
        Base = id;
    }

    /// <summary>A mod's preset.</summary>
    internal CharacterPresetInfo(ModPreset p) : this(new(p.Id), 0, p.Look.Body, p.Look.Voice, p.Look.Hair, p.Look.Beard,
        p.Look.HairColor, p.Look.BeardColor, p.Look.Skin, p.Look.EyeBrows, p.Look.Eyes)
    {
        Mod = p.Mod; Block = p.Block; Group = p.Group; Base = p.Base; Preview = p.Preview; Data = p.Data; Unlock = p.Unlock;
        Name = p.Name; InCreator = p.InCreator;
        Parts = p.Parts;   // ModPreset's read-only copy: never Hair or Beard (the preset's own fields)
    }

    private static readonly IReadOnlyDictionary<BodyPartSlot, LookItemRef> NoParts =
        new Dictionary<BodyPartSlot, LookItemRef>().AsReadOnly();

    internal string? Name { get; }

    /// <summary>The preset.</summary>
    public CharacterPresetRef Id { get; }

    /// <summary>The creator's number of the preset (1-based, the order of its tiles), or 0 for one it doesn't offer (an
    /// NPC's, or a mod's).</summary>
    public int Number { get; }

    /// <summary>The mod that defines the preset (a <c>CharacterPresetBlock</c>), or null for the game's.</summary>
    public string? Mod { get; }

    /// <summary>The preset's block name in <see cref="Mod"/>, or null for the game's.</summary>
    public string? Block { get; }

    /// <summary>True for a mod's preset.</summary>
    public bool IsMod => Mod is not null;

    /// <summary>The mod's grouping of its presets ("Race", "Class": the mod's word), or null (the game's, or none).</summary>
    public string? Group { get; }

    /// <summary>The game's preset the game's bytes keep for a mod's preset: what players without Kiln, and the game itself,
    /// draw the body from. The game's own presets: <see cref="Id"/>.</summary>
    public CharacterPresetRef Base { get; }

    /// <summary>The preset's picture for pickers: a PNG file of the mod (an absolute path), or null.</summary>
    public string? Preview { get; }

    /// <summary>The mod's own data of the preset (its <c>Data</c>, as JSON), or null.</summary>
    public JsonElement? Data { get; }

    /// <summary>Who may pick the preset (a mod's), or null for the game's (see the creator's lists).</summary>
    public LookUnlock? Unlock { get; }

    /// <summary>True when the creator offers the preset (<see cref="Number"/> is not 0).</summary>
    public bool Offered => Number > 0;

    /// <summary>True for a mod's preset that asks for a tile in the first tab of the game's own creator and barber
    /// (<c>CharacterPresetBlock.InCreator</c>). <see cref="CharacterEditor.PresetTiles"/> has those that have one now. Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
    public bool InCreator { get; }

    /// <summary>The preset's body type.</summary>
    public BodyType Body { get; }

    /// <summary>The voice a character made from the preset gets.</summary>
    public VoicePackRef Voice { get; }

    /// <summary>The hairstyle a character made from the preset gets.</summary>
    public LookItemRef Hair { get; }

    /// <summary>The beard a character made from the preset gets.</summary>
    public LookItemRef Beard { get; }

    /// <summary>The hair colour a character made from the preset gets.</summary>
    public CharacterColorRef HairColor { get; }

    /// <summary>The beard colour a character made from the preset gets.</summary>
    public CharacterColorRef BeardColor { get; }

    /// <summary>The skin colour a character made from the preset gets.</summary>
    public CharacterColorRef Skin { get; }

    /// <summary>The eyebrow colour a character made from the preset gets.</summary>
    public CharacterColorRef EyeBrows { get; }

    /// <summary>The eye colour a character made from the preset gets.</summary>
    public CharacterColorRef Eyes { get; }

    /// <summary>The body parts the preset gives (a mod's preset, <c>CharacterPresetBlock.Parts</c>): a slot to a mod's part
    /// or the game's, <see cref="LookItemRef.None"/> for a slot it hides. A slot left out draws <see cref="Base"/>'s part.
    /// Applying the preset (<see cref="CharacterLook.WithPreset"/>) sets these in place of a look's custom parts. Empty for
    /// the game's presets (the game draws their parts) and a mod's without parts; never null, never Hair or Beard (the
    /// preset's own <see cref="Hair"/> and <see cref="Beard"/>). Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
    public IReadOnlyDictionary<BodyPartSlot, LookItemRef> Parts { get; } = NoParts;

    /// <summary>The preset's name (<see cref="CharacterPresetRef.DisplayName"/>: "Preset 07", a mod's block <c>Name</c>).</summary>
    public string DisplayName => Id.DisplayName;

    /// <summary>The look of a new character made from this preset (<see cref="CharacterLook.FromPreset"/>).</summary>
    public CharacterLook Look => CharacterLook.FromPreset(Id);

    /// <summary><see cref="DisplayName"/> and the body type.</summary>
    public override string ToString() => $"{DisplayName} ({Body})";
}

/// <summary>One of the game's character colour presets. Since 0.2.0-dev.33.17.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class CharacterColorInfo
{
    internal CharacterColorInfo(CharacterColorRef id, CharacterColorKind kind, int number, Color swatch, Color tint,
        Guid gradient, uint knowledge)
    {
        Id = id; Kind = kind; Number = number; Swatch = swatch; Tint = tint; Gradient = gradient; Knowledge = knowledge;
        Tips = swatch;
    }

    /// <summary>A mod's colour.</summary>
    internal CharacterColorInfo(ModColor c) : this(new(c.Id), c.Kind, 0, c.Color, c.Color, Guid.Empty, 0)
    {
        Mod = c.Mod; Block = c.Block; Tips = c.Tips; Unlock = c.Unlock; _mod = c; Name = c.Name;
    }

    private readonly ModColor? _mod;
    internal string? Name { get; }

    /// <summary>The colour.</summary>
    public CharacterColorRef Id { get; }

    /// <summary>The creator's list the colour is in.</summary>
    public CharacterColorKind Kind { get; }

    /// <summary>The creator's number of the colour in its list (1-based), or 0 when it is in none (a mod's colour).</summary>
    public int Number { get; }

    /// <summary>The mod that defines the colour (a <c>CharacterColorBlock</c>), or null for the game's.</summary>
    public string? Mod { get; }

    /// <summary>The colour's block name in <see cref="Mod"/>, or null for the game's.</summary>
    public string? Block { get; }

    /// <summary>True for a mod's colour.</summary>
    public bool IsMod => Mod is not null;

    /// <summary>Hair and beard: the colour at the tips (a mod's colour runs from <see cref="Swatch"/> at the root to it on
    /// Kiln clients). Otherwise, and for the game's colours, <see cref="Swatch"/>.</summary>
    public Color Tips { get; }

    /// <summary>The game's colour the game's bytes keep for a mod's colour (its <c>Base</c>, else the game's colour of its
    /// kind closest to it): what players without Kiln see. The game's own colours: <see cref="Id"/>.</summary>
    public CharacterColorRef Base => _mod is { } m ? ModLooks.BaseOf(m) : Id;

    /// <summary>Who may pick the colour (a mod's), or null for the game's (see <see cref="Knowledge"/>).</summary>
    public LookUnlock? Unlock { get; }

    /// <summary>The colour the creator draws the colour's swatch with (its <c>uiDisplayColor</c>, 8 bits a channel; black
    /// when the game's data gives none). A mod's: its colour.</summary>
    public Color Swatch { get; }

    /// <summary>The colour the game tints the body with (its <c>color</c>). The game's hair colours have none (black): the
    /// game draws hair through <see cref="Gradient"/>. A mod's: its colour.</summary>
    public Color Tint { get; }

    /// <summary>The colour gradient texture (a <c>keen::RenderTextureResource</c>, 256x1) a game hair colour is drawn with,
    /// or <see cref="Guid.Empty"/> (a mod's colour: Kiln makes its own).</summary>
    public Guid Gradient { get; }

    /// <summary>The knowledge query the creator and the barber check before offering the colour, or 0 when it is always
    /// offered.</summary>
    public uint Knowledge { get; }

    /// <summary>The colour's name (<see cref="CharacterColorRef.DisplayName"/>: "Skin 03", a mod's block <c>Name</c>).</summary>
    public string DisplayName => Id.DisplayName;

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>One of the game's voice packs. Since 0.2.0-dev.33.17.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class VoicePackInfo
{
    internal VoicePackInfo(VoicePackRef id, int number, Guid resource, uint knowledge)
    {
        Id = id; Number = number; Resource = resource; Knowledge = knowledge;
    }

    /// <summary>The voice.</summary>
    public VoicePackRef Id { get; }

    /// <summary>The creator's number of the voice (1-based), or 0 when it doesn't list it.</summary>
    public int Number { get; }

    /// <summary>The <c>keen::VoicePackResource</c> GUID.</summary>
    public Guid Resource { get; }

    /// <summary>The knowledge query the creator checks before offering the voice, or 0 when it is always offered.</summary>
    public uint Knowledge { get; }

    /// <summary>The voice's name (<see cref="VoicePackRef.DisplayName"/>: "Voice 04").</summary>
    public string DisplayName => Id.DisplayName;

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>One of the hairstyles or beards the creator and the barber offer. Since 0.2.0-dev.33.17.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class LookItemInfo
{
    internal LookItemInfo(LookItemRef id, LookItemKind kind, int number, uint knowledge)
    {
        Id = id; Kind = kind; Number = number; Knowledge = knowledge;
        Base = id;
    }

    /// <summary>A mod's style.</summary>
    internal LookItemInfo(ModStyle s) : this(new(s.Item), s.Kind, 0, 0)
    {
        Mod = s.Mod; Block = s.Block; Base = new(s.Base); Colors = [.. s.Colors.Select(c => new CharacterColorRef(c))];
        Preview = s.Preview; Unlock = s.Unlock;
    }

    /// <summary>The style (an item; <see cref="LookItemRef.None"/> is the creator's "None").</summary>
    public LookItemRef Id { get; }

    /// <summary>Hairstyle or beard.</summary>
    public LookItemKind Kind { get; }

    /// <summary>The creator's number of the style in its list (1-based), or 0 for a mod's.</summary>
    public int Number { get; }

    /// <summary>The mod that defines the style (a <c>HairBlock</c> or <c>BeardBlock</c>), or null for the game's.</summary>
    public string? Mod { get; }

    /// <summary>The style's block name in <see cref="Mod"/>, or null for the game's.</summary>
    public string? Block { get; }

    /// <summary>True for a mod's style.</summary>
    public bool IsMod => Mod is not null;

    /// <summary>The game's style the game's bytes keep for a mod's style (the one its look is <c>like</c>, when that is one of
    /// the game's styles; <see cref="LookItemRef.None"/>: the character's own or its preset's). The game's own: <see cref="Id"/>.</summary>
    public LookItemRef Base { get; }

    /// <summary>The colours pickers offer with the style (a mod's <c>Colors</c>); empty: every colour of the list.</summary>
    public IReadOnlyList<CharacterColorRef> Colors { get; } = [];

    /// <summary>The style's picture for pickers: a PNG file of the mod (an absolute path), or null (the picture of the game
    /// style it starts from).</summary>
    public string? Preview { get; }

    /// <summary>Who may pick the style (a mod's), or null for the game's (see <see cref="Knowledge"/>).</summary>
    public LookUnlock? Unlock { get; }

    /// <summary>The knowledge query the barber checks before offering the style (the creator leaves such styles out), or 0
    /// when it is always offered.</summary>
    public uint Knowledge { get; }

    /// <summary>The style's name (<see cref="LookItemRef.DisplayName"/>: "Hair: Pony Bun", a mod's block <c>Name</c>).</summary>
    public string DisplayName => Id.DisplayName;

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>One humanoid body part on the existing player rig: either one of the game's own body parts (including
/// hairstyles and beards) or a custom part registered by a mod (<c>BodyPartBlock</c>, <c>HairBlock</c>,
/// <c>BeardBlock</c>). Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class BodyPartInfo
{
    private readonly string? _displayName;

    internal BodyPartInfo(LookItemRef id, BodyPartSlot part, int number, bool isMod, string? blockKey, string? debugName,
        string? displayName)
    {
        Id = id;
        Part = part;
        Number = number;
        IsMod = isMod;
        BlockKey = blockKey;
        DebugName = debugName ?? "";
        _displayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
    }

    /// <summary>The item representing this body part.</summary>
    public LookItemRef Id { get; }

    /// <summary>Which humanoid body slot this part occupies on the player rig.</summary>
    public BodyPartSlot Part { get; }

    /// <summary>The 1-based number of this part in its slot's game list (0 for mod parts or unlisted game parts).</summary>
    public int Number { get; }

    /// <summary>True when a mod registered this part; false for one of the game's own body parts.</summary>
    public bool IsMod { get; }

    /// <summary>The mod's block key (<c>mod-id:part-name</c>) when <see cref="IsMod"/> is true; null for game parts.</summary>
    public string? BlockKey { get; }

    /// <summary>The game item's debug name (for example <c>VC_Body_Chest_Male_04_elder</c>), or empty when unknown.</summary>
    public string DebugName { get; }

    /// <summary>The part's readable name, never null or empty. Any thread.</summary>
    public string DisplayName => _displayName ?? Id.DisplayName;

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>
/// The character look lists, in the creator's order: presets, skin, hair, eye and eyebrow colours, voices, hairstyles and
/// beards, with their names; after the game's entries, the mods' (<c>CharacterPresetBlock</c>, <c>CharacterColorBlock</c>,
/// <c>HairBlock</c>, <c>BeardBlock</c>: <see cref="CharacterPresetInfo.IsMod"/>), in mod load order. The game's are read from
/// the running game when Kiln can read its data (all of it on a game client; on a dedicated server, which has no creator data,
/// Kiln's shipped table of the lists completes the game's presets and colours). Any thread. Since 0.2.0-dev.33.17.
/// </summary>
/// <example><code>
/// var preset = CharacterCatalog.FindPreset("Preset 07")!;           // or "7", its id "0x8dda1c5c", a mod's "my-mod:tiefling"
/// var look = preset.Look with { Skin = CharacterCatalog.FindColor(CharacterColorKind.Skin, "Skin 03")!.Id };
/// foreach (var c in CharacterCatalog.HairColors) Log.Info($"{c.DisplayName}: {c.Swatch}");
/// </code></example>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public static class CharacterCatalog
{
    /// <summary>Every preset: the creator's in its order, then the game's other presets (<see cref="CharacterPresetInfo.Number"/> 0),
    /// then the mods'.</summary>
    public static IReadOnlyList<CharacterPresetInfo> Presets => All().Presets;

    /// <summary>The creator's skin colours, in its order, then the mods'.</summary>
    public static IReadOnlyList<CharacterColorInfo> SkinColors => All().Colors(CharacterColorKind.Skin);

    /// <summary>The creator's hair colours, in its order, then the mods' hair colours.</summary>
    public static IReadOnlyList<CharacterColorInfo> HairColors => All().Colors(CharacterColorKind.Hair);

    /// <summary>The colours a beard is offered in: the creator's hair colours (its beard tab lists them), then the mods' hair
    /// colours and beard colours (<see cref="CharacterColorKind.Beard"/>).</summary>
    public static IReadOnlyList<CharacterColorInfo> BeardColors => All().Colors(CharacterColorKind.Beard);

    /// <summary>The creator's eye colours, in its order, then the mods'.</summary>
    public static IReadOnlyList<CharacterColorInfo> EyeColors => All().Colors(CharacterColorKind.Eyes);

    /// <summary>The creator's eyebrow colours, in its order, then the mods'.</summary>
    public static IReadOnlyList<CharacterColorInfo> EyeBrowColors => All().Colors(CharacterColorKind.EyeBrows);

    /// <summary>Every colour preset the game has, the creator's lists first, then the mods' colours.</summary>
    public static IReadOnlyList<CharacterColorInfo> AllColors => All().AllColors;

    /// <summary>The creator's voices, in its order.</summary>
    public static IReadOnlyList<VoicePackInfo> Voices => Load().Voices;

    /// <summary>The creator's hairstyles, in its order, then the mods' (<c>HairBlock</c>).</summary>
    public static IReadOnlyList<LookItemInfo> HairStyles => All().Styles(LookItemKind.Hair);

    /// <summary>The creator's beards, in its order, then the mods' (<c>BeardBlock</c>).</summary>
    public static IReadOnlyList<LookItemInfo> Beards => All().Styles(LookItemKind.Beard);

    /// <summary>Every humanoid body part across all 15 slots: the game's body parts (in slot order) followed by any
    /// custom body parts registered by loaded mods. Any thread. Since 0.2.0-dev.33.18 (experimental).</summary>
    public static IReadOnlyList<BodyPartInfo> AllParts
    {
        get
        {
            var game = Load().GameParts;
            var styles = All().StyleParts.Values;
            lock (ModPartsGate)
            {
                if (ModParts.Count == 0 && styles.Count == 0) return game;
                var all = new List<BodyPartInfo>(game.Length + styles.Count + ModParts.Count);
                all.AddRange(game);
                all.AddRange(styles);
                foreach (var e in ModParts) all.Add(e.Info);
                return all;
            }
        }
    }

    /// <summary>The body parts for <paramref name="part"/>: the game's parts for that slot followed by any custom parts
    /// registered by loaded mods. Any thread. Since 0.2.0-dev.33.18 (experimental).</summary>
    /// <param name="part">The body part slot.</param>
    /// <returns>The parts for that slot.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="part"/> is not a valid <see cref="BodyPartSlot"/>.</exception>
    public static IReadOnlyList<BodyPartInfo> Parts(BodyPartSlot part)
    {
        if (!Enum.IsDefined(part)) throw new ArgumentOutOfRangeException(nameof(part), part, "not a valid BodyPartSlot");
        var game = Load().GamePartsFor(part);
        List<BodyPartInfo>? mod = null;
        // the mods' hairstyles and beards come from the look catalog (HairBlock, BeardBlock), in its order
        if (part is BodyPartSlot.Hair or BodyPartSlot.Beard)
            foreach (var s in All().StyleParts.Values)
                if (s.Part == part) (mod ??= []).Add(s);
        lock (ModPartsGate)
        {
            foreach (var e in ModParts)
                if (e.Info.Part == part) (mod ??= []).Add(e.Info);
            if (mod is null) return game;
            var combined = new BodyPartInfo[game.Count + mod.Count];
            for (var i = 0; i < game.Count; i++) combined[i] = game[i];
            for (var i = 0; i < mod.Count; i++) combined[game.Count + i] = mod[i];
            return combined;
        }
    }

    /// <summary>The body part with this item id (mod part or game part), or null when unknown. Any thread. Since
    /// 0.2.0-dev.33.18 (experimental).</summary>
    /// <param name="id">The item id.</param>
    public static BodyPartInfo? Part(LookItemRef id)
    {
        if (id.IsNone) return null;
        lock (ModPartsGate)
            if (ModPartsById.TryGetValue(id.Value, out var mod)) return mod;
        if (All().StyleParts.TryGetValue(id.Value, out var style)) return style;
        return Load().GamePartById.GetValueOrDefault(id.Value);
    }

    /// <summary>Finds a body part for <paramref name="part"/> by mod block key (<c>mod-id:name</c> or short unique
    /// <c>name</c>), <see cref="BodyPartInfo.DisplayName"/> (full or suffix after <c>": "</c>), game debug name
    /// (<c>VC_Body_...</c>), 1-based number in the slot, or 8-digit hex id. Null when nothing matches. Any thread.
    /// Since 0.2.0-dev.33.18 (experimental).</summary>
    /// <param name="part">The body part slot.</param>
    /// <param name="name">The block key, name, debug name, number or id.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="part"/> is not a valid <see cref="BodyPartSlot"/>.</exception>
    public static BodyPartInfo? FindPart(BodyPartSlot part, string name) =>
        FindPartIn(Parts(part), name, allowNumber: true, allowHex: true);

    /// <summary>Finds a body part across all 15 slots by mod block key (<c>mod-id:name</c> or short unique <c>name</c>),
    /// <see cref="BodyPartInfo.DisplayName"/>, game debug name (<c>VC_Body_...</c>), or 8-digit hex id. Null when
    /// nothing matches. Any thread. Since 0.2.0-dev.33.18 (experimental).</summary>
    /// <param name="name">The block key, name, debug name or id.</param>
    public static BodyPartInfo? FindPart(string name) =>
        FindPartIn(AllParts, name, allowNumber: false, allowHex: true);

    internal static BodyPartInfo? FindPartByName(BodyPartSlot part, string name, bool allowHex) =>
        FindPartIn(Parts(part), name, allowNumber: true, allowHex: allowHex);

    /// <summary>One of the game's body parts (no mod's) by debug name (<c>VC_Body_...</c>), display name or 8-digit id: of
    /// <paramref name="part"/>, or of any slot when null. For a mod preset's parts (Kiln.Blocks).</summary>
    internal static BodyPartInfo? FindGamePart(BodyPartSlot? part, string name) =>
        FindPartIn(part is { } slot ? Load().GamePartsFor(slot) : Load().GameParts, name, allowNumber: false, allowHex: true);

    private static BodyPartInfo? FindPartIn(IReadOnlyList<BodyPartInfo> list, string? name, bool allowNumber, bool allowHex)
    {
        var key = name?.Trim();
        if (string.IsNullOrEmpty(key)) return null;
        // 1. Exact block key (mod-id:part-name)
        foreach (var p in list)
            if (p.BlockKey is not null && string.Equals(p.BlockKey, key, StringComparison.OrdinalIgnoreCase)) return p;
        // 2. Unqualified mod block name (part-name after ':') if unambiguous
        if (key.IndexOf(':') < 0)
        {
            BodyPartInfo? shortMatch = null;
            var ambiguous = false;
            foreach (var p in list)
            {
                if (p.BlockKey is null) continue;
                var colon = p.BlockKey.IndexOf(':');
                if (colon >= 0 && string.Equals(p.BlockKey[(colon + 1)..], key, StringComparison.OrdinalIgnoreCase))
                {
                    if (shortMatch is not null) { ambiguous = true; break; }
                    shortMatch = p;
                }
            }
            if (shortMatch is not null && !ambiguous) return shortMatch;
        }
        // 3. Exact DisplayName
        foreach (var p in list)
            if (string.Equals(p.DisplayName, key, StringComparison.OrdinalIgnoreCase)) return p;
        // 4. DisplayName suffix after ": " (for example "Male Elder" for "Chest: Male Elder", or "Pony Bun")
        foreach (var p in list)
        {
            var dn = p.DisplayName;
            var colon = dn.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0 && string.Equals(dn[(colon + 2)..], key, StringComparison.OrdinalIgnoreCase)) return p;
        }
        // 5. Game debug name (for example "VC_Body_Chest_Male_04_elder")
        foreach (var p in list)
            if (p.DebugName.Length > 0 && string.Equals(p.DebugName, key, StringComparison.OrdinalIgnoreCase)) return p;
        // 6. 1-based slot number
        if (allowNumber && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
            foreach (var p in list)
                if (p.Number == n) return p;
        // 7. 8-digit hex id
        if (allowHex)
        {
            var hex = key.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? key[2..] : key;
            if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
                foreach (var p in list)
                    if (p.Id.Value == v) return p;
        }
        return null;
    }

    /// <summary>True when the lists were read from the running game; false while they are Kiln's shipped table (before the
    /// game's data can be read, or without kiln.assets).</summary>
    public static bool FromGame => Load().FromGame;

    /// <summary>The preset with this id (the game's or a mod's), or null when there is none.</summary>
    public static CharacterPresetInfo? Preset(CharacterPresetRef id) =>
        Load().PresetById.GetValueOrDefault(id.Value) ?? All().ModPresets.GetValueOrDefault(id.Value);

    /// <summary>The colour preset with this id (the game's or a mod's), or null when there is none.</summary>
    public static CharacterColorInfo? Color(CharacterColorRef id) =>
        Load().ColorById.GetValueOrDefault(id.Value) ?? All().ModColors.GetValueOrDefault(id.Value);

    /// <summary>The voice with this id, or null when the creator doesn't list it.</summary>
    public static VoicePackInfo? Voice(VoicePackRef id) => Load().VoiceById.GetValueOrDefault(id.Value);

    /// <summary>The hairstyle or beard with this item: the creator's, or a mod's (<c>HairBlock</c>, <c>BeardBlock</c>). Null
    /// for an item that is neither.</summary>
    public static LookItemInfo? Style(LookItemRef id) =>
        All().ModStyles.GetValueOrDefault(id.Value) ?? Load().StyleById.GetValueOrDefault(id.Value);

    /// <summary>A preset by name: its <see cref="CharacterPresetRef.DisplayName"/> ("Preset 07", a mod's "Tiefling"; any
    /// case), a mod's block name ("my-mod:tiefling", or "tiefling"), its creator number ("7", "07") or its id in hex
    /// ("0x8dda1c5c", "8dda1c5c"). Null when nothing matches.</summary>
    /// <param name="name">The name, number or id.</param>
    public static CharacterPresetInfo? FindPreset(string name)
    {
        var key = name?.Trim();
        var presets = Presets;
        // An exact qualified block wins even when a different preset has the key as its display name.
        if (key is not null && key.IndexOf(':') > 0 && presets.FirstOrDefault(p => p.IsMod &&
            string.Equals($"{p.Mod}:{p.Block}", key, StringComparison.OrdinalIgnoreCase)) is { } match) return match;
        return Find(presets, key, static p => p.DisplayName, static p => (p.Mod, p.Block), static p => p.Number, static p => p.Id.Value);
    }

    /// <summary>A colour by name in one of the lists: its <see cref="CharacterColorRef.DisplayName"/> ("Skin 03", a mod's
    /// "Ember"; any case), a mod's block name ("my-mod:ember", or "ember"), its number in the creator's list ("3") or its id
    /// in hex. With <see cref="CharacterColorKind.Unknown"/> every colour is searched by name and id. Null when nothing
    /// matches.</summary>
    /// <param name="kind">The list (<see cref="CharacterColorKind.Beard"/>: <see cref="BeardColors"/>).</param>
    /// <param name="name">The name, number or id.</param>
    public static CharacterColorInfo? FindColor(CharacterColorKind kind, string name) =>
        Find(kind == CharacterColorKind.Unknown ? AllColors : All().Colors(kind), name, static c => c.DisplayName,
            static c => (c.Mod, c.Block), c => kind == CharacterColorKind.Unknown ? 0 : c.Number, static c => c.Id.Value);

    /// <summary>The game's colour of a creator's list whose swatch (<see cref="CharacterColorInfo.Swatch"/>) is closest to
    /// <paramref name="color"/> (alpha ignored; ties go to the earlier one); mods' colours are not in the running. Hair
    /// colours without a gradient are skipped (the game cannot draw them). What the game's bytes take for a mod's colour
    /// without a <c>Base</c>, and the game colour whose gradient draws a free hair or beard colour
    /// (<see cref="VisualSlot.Hair"/>; Kiln makes no gradients of its own yet). Null when the list is empty.</summary>
    /// <param name="kind">The list (<see cref="CharacterColorKind.Unknown"/>: every colour; <see cref="CharacterColorKind.Beard"/>:
    /// the hair colours).</param>
    /// <param name="color">The colour asked for.</param>
    public static CharacterColorInfo? Nearest(CharacterColorKind kind, Color color)
    {
        if (kind == CharacterColorKind.Beard) kind = CharacterColorKind.Hair;
        var list = kind == CharacterColorKind.Unknown ? Load().AllColors : Load().Colors(kind);
        CharacterColorInfo? best = null;
        var bestDistance = long.MaxValue;
        foreach (var c in list)
        {
            if (kind == CharacterColorKind.Hair && c.Gradient == Guid.Empty) continue;
            var d = ColorDistance(c.Swatch, color);
            if (d < bestDistance)
            {
                best = c;
                bestDistance = d;
            }
        }
        return best;
    }

    // "Redmean" weighted RGB distance (squared, x512): cheap and closer to what the eye sees than plain RGB.
    internal static long ColorDistance(Color a, Color b)
    {
        long rm = (a.R + b.R) / 2;
        long dr = a.R - b.R, dg = a.G - b.G, db = a.B - b.B;
        return ((512 + rm) * dr * dr) + (1024 * dg * dg) + ((767 - rm) * db * db);
    }

    /// <summary>A voice by name ("Voice 04", any case), number or id in hex. Null when nothing matches.</summary>
    /// <param name="name">The name, number or id.</param>
    public static VoicePackInfo? FindVoice(string name) =>
        Find(Voices, name, static v => v.DisplayName, static _ => (null, null), static v => v.Number, static v => v.Id.Value);

    /// <summary>A hairstyle or beard by name ("Hair: Pony Bun" or "Pony Bun", a mod's item name; any case), a mod's block name
    /// ("my-mod:braids", or "braids"), number in the creator's list or item id in hex. Null when nothing matches.</summary>
    /// <param name="kind">Hairstyles or beards.</param>
    /// <param name="name">The name, number or id.</param>
    public static LookItemInfo? FindStyle(LookItemKind kind, string name)
    {
        var list = All().Styles(kind);
        if (Find(list, name, static s => s.DisplayName, static s => (s.Mod, s.Block), static s => s.Number, static s => s.Id.Value) is { } hit) return hit;
        var key = name?.Trim() ?? "";
        foreach (var s in list)
        {
            var dn = s.DisplayName;
            var colon = dn.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0 && string.Equals(dn[(colon + 2)..], key, StringComparison.OrdinalIgnoreCase)) return s;
        }
        return null;
    }

    private static T? Find<T>(IReadOnlyList<T> list, string? name, Func<T, string> display, Func<T, (string? Mod, string? Block)> block,
        Func<T, int> number, Func<T, uint> id)
        where T : class
    {
        var key = name?.Trim();
        if (string.IsNullOrEmpty(key)) return null;
        foreach (var x in list)
            if (string.Equals(display(x), key, StringComparison.OrdinalIgnoreCase)) return x;
        // a mod's block: "mod:block", or the block name alone (the first mod's, in load order)
        var colon = key.IndexOf(':');
        foreach (var x in list)
        {
            if (block(x) is not { Mod: { } m, Block: { } b }) continue;
            if (colon > 0 ? string.Equals(m, key[..colon], StringComparison.OrdinalIgnoreCase) && string.Equals(b, key[(colon + 1)..], StringComparison.OrdinalIgnoreCase)
                          : string.Equals(b, key, StringComparison.OrdinalIgnoreCase)) return x;
        }
        if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
            foreach (var x in list)
                if (number(x) == n) return x;
        var hex = key.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? key[2..] : key;
        if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            foreach (var x in list)
                if (id(x) == v) return x;
        return null;
    }

    // ---- names of the id types (never load the game's data: what is loaded answers) ----

    internal static string NameOf(CharacterPresetRef id)
    {
        if (id.IsNone) return "No preset";
        var p = Loaded().PresetById.GetValueOrDefault(id.Value);
        if (p is null && ModLooks.Preset(id.Value) is { } mp) return ModName(mp.Name, mp.Block);
        return p is { Number: > 0 } ? $"Preset {p.Number:00}" : $"Preset {LookApi.Hex(id.Value)}";
    }

    internal static string NameOf(CharacterColorRef id)
    {
        if (id.IsNone) return "No colour";
        var c = Loaded().ColorById.GetValueOrDefault(id.Value);
        if (c is null && ModLooks.Color(id.Value) is { } mc) return ModName(mc.Name, mc.Block);
        return c is null || c.Number == 0 ? $"Colour {LookApi.Hex(id.Value)}" : c.Kind switch
        {
            CharacterColorKind.Skin => $"Skin {c.Number:00}",
            CharacterColorKind.Hair => $"Hair Colour {c.Number:00}",
            CharacterColorKind.Eyes => $"Eye Colour {c.Number:00}",
            CharacterColorKind.EyeBrows => $"Eyebrow Colour {c.Number:00}",
            _ => $"Colour {LookApi.Hex(id.Value)}",
        };
    }

    private static string ModName(string name, string block) => string.IsNullOrWhiteSpace(name) ? block : name;

    internal static string NameOf(VoicePackRef id)
    {
        if (id.IsNone) return "No voice";
        var v = Loaded().VoiceById.GetValueOrDefault(id.Value);
        return v is { Number: > 0 } ? $"Voice {v.Number:00}" : $"Voice {LookApi.Hex(id.Value)}";
    }

    internal static string NameOf(LookItemRef id)
    {
        if (id.IsNone) return "None";
        lock (ModPartsGate)
            if (ModPartsById.TryGetValue(id.Value, out var mod)) return mod.DisplayName;
        // a mod's hairstyle or beard: its block's Name, as a mod's preset and colour are named
        if (ModLooks.Style(id.Value) is { Name: { Length: > 0 } styleName }) return styleName;
        var loaded = Loaded();
        var debugName = loaded.PartDebugNames.GetValueOrDefault(id.Value) ?? loaded.StyleDebugNames.GetValueOrDefault(id.Value);
        var name = DisplayNames.Item(id.Value, debugName).Name;
        return string.IsNullOrEmpty(name) ? $"Item {LookApi.Hex(id.Value)}" : name;
    }

    // ---- the game's entries and the mods' ----

    /// <summary>The game's lists with the mods' entries after them, rebuilt when either changes.</summary>
    private sealed class Combined
    {
        internal required LookCatalogData Data;
        internal int Version;
        internal CharacterPresetInfo[] Presets = [];
        internal CharacterColorInfo[] AllColors = [];
        internal readonly Dictionary<CharacterColorKind, CharacterColorInfo[]> ColorLists = [];
        internal readonly Dictionary<LookItemKind, LookItemInfo[]> StyleLists = [];
        internal readonly Dictionary<uint, CharacterPresetInfo> ModPresets = [];
        internal readonly Dictionary<uint, CharacterColorInfo> ModColors = [];
        internal readonly Dictionary<uint, LookItemInfo> ModStyles = [];
        /// <summary>The mods' hairstyles and beards (HairBlock, BeardBlock) as parts of the Hair and Beard slots: one
        /// registration (ModLooks), read here, never registered a second time as body parts.</summary>
        internal readonly Dictionary<uint, BodyPartInfo> StyleParts = [];

        internal IReadOnlyList<CharacterColorInfo> Colors(CharacterColorKind kind) => ColorLists.GetValueOrDefault(kind) ?? [];
        internal IReadOnlyList<LookItemInfo> Styles(LookItemKind kind) => StyleLists.GetValueOrDefault(kind) ?? [];
    }

    private static volatile Combined? _all;

    private static Combined All()
    {
        var d = Load();
        var c = _all;
        if (c is not null && ReferenceEquals(c.Data, d) && c.Version == ModLooks.Version) return c;
        var (colors, presets, styles, version) = ModLooks.Snapshot();
        c = new Combined { Data = d, Version = version };
        foreach (var p in presets) c.ModPresets[p.Id] = new CharacterPresetInfo(p);
        foreach (var x in colors) c.ModColors[x.Id] = new CharacterColorInfo(x);
        foreach (var s in styles) c.ModStyles[s.Item] = new LookItemInfo(s);
        foreach (var s in c.ModStyles.Values)
            c.StyleParts[s.Id.Value] = new BodyPartInfo(s.Id, s.Kind == LookItemKind.Beard ? BodyPartSlot.Beard : BodyPartSlot.Hair,
                number: 0, isMod: true, blockKey: $"{s.Mod}:{s.Block}", debugName: "", displayName: s.DisplayName);
        c.Presets = [.. d.Presets, .. c.ModPresets.Values];
        c.AllColors = [.. d.AllColors, .. c.ModColors.Values];
        foreach (var k in new[] { CharacterColorKind.Skin, CharacterColorKind.Hair, CharacterColorKind.Eyes, CharacterColorKind.EyeBrows })
            c.ColorLists[k] = [.. d.Colors(k), .. c.ModColors.Values.Where(m => m.Kind == k)];
        c.ColorLists[CharacterColorKind.Beard] =
            [.. d.Colors(CharacterColorKind.Hair), .. c.ModColors.Values.Where(m => m.Kind is CharacterColorKind.Hair or CharacterColorKind.Beard)];
        // a client's lists hold the mods' styles too (kiln.content's barber lists): they are listed as the mods'
        foreach (var k in new[] { LookItemKind.Hair, LookItemKind.Beard })
            c.StyleLists[k] = [.. d.Styles(k).Where(g => !c.ModStyles.ContainsKey(g.Id.Value)), .. c.ModStyles.Values.Where(m => m.Kind == k)];
        _all = c;
        return c;
    }

    /// <summary>The list <see cref="FindColor"/> searches for a kind.</summary>
    internal static IReadOnlyList<CharacterColorInfo> FindColorList(CharacterColorKind kind) =>
        kind == CharacterColorKind.Unknown ? AllColors : All().Colors(kind);

    /// <summary>A preset of the game's own (not a mod's, not unknown).</summary>
    internal static bool IsGamePreset(CharacterPresetRef id) => !id.IsNone && Load().PresetById.ContainsKey(id.Value);

    /// <summary>A colour preset of the game's own.</summary>
    internal static bool IsGameColor(CharacterColorRef id) => !id.IsNone && Load().ColorById.ContainsKey(id.Value);

    /// <summary>A voice the creator lists.</summary>
    internal static bool IsGameVoice(VoicePackRef id) => !id.IsNone && Load().VoiceById.ContainsKey(id.Value);

    /// <summary>A game colour by name in one of the creator's lists (no mod's): as <see cref="FindColor"/>.</summary>
    internal static CharacterColorInfo? FindGameColor(CharacterColorKind kind, string name)
    {
        if (kind == CharacterColorKind.Beard) kind = CharacterColorKind.Hair;
        var list = kind == CharacterColorKind.Unknown ? Load().AllColors : Load().Colors(kind);
        return Find(list, name, static c => c.DisplayName, static _ => (null, null), c => kind == CharacterColorKind.Unknown ? 0 : c.Number,
            static c => c.Id.Value);
    }

    /// <summary>A game preset by name (no mod's): as <see cref="FindPreset"/>.</summary>
    internal static CharacterPresetInfo? FindGamePreset(string name) =>
        Find(Load().Presets, name, static p => p.DisplayName, static _ => (null, null), static p => p.Number, static p => p.Id.Value);

    /// <summary>A game style by name (no mod's): as <see cref="FindStyle"/>, or the item's debug name ("VC_Hair_04_01_pixie").</summary>
    internal static LookItemInfo? FindGameStyle(LookItemKind kind, string name)
    {
        var d = Load();
        var list = d.Styles(kind).Where(s => IsGameStyle(s.Id)).ToArray();
        if (Find(list, name, static s => s.DisplayName, static _ => (null, null), static s => s.Number, static s => s.Id.Value) is { } hit) return hit;
        var key = name?.Trim() ?? "";
        foreach (var s in list)
        {
            if (d.StyleDebugNames.TryGetValue(s.Id.Value, out var dn) && string.Equals(dn, key, StringComparison.OrdinalIgnoreCase)) return s;
            var n = s.DisplayName;
            var colon = n.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0 && string.Equals(n[(colon + 2)..], key, StringComparison.OrdinalIgnoreCase)) return s;
        }
        return null;
    }

    /// <summary>The game style with this item debug name ("VC_Hair_04_01_pixie"), from what is loaded; null when none.</summary>
    internal static LookItemRef? GameStyleNamed(string debugName)
    {
        foreach (var (id, dn) in Loaded().StyleDebugNames)
            if (string.Equals(dn, debugName, StringComparison.OrdinalIgnoreCase) && IsGameStyle(new LookItemRef(id))) return new LookItemRef(id);
        return null;
    }

    // ---- mod body part registration (Kiln.Blocks) ----

    private sealed record ModPartEntry(BodyPartInfo Info, string ModId);
    private static readonly object ModPartsGate = new();
    private static readonly List<ModPartEntry> ModParts = [];
    private static readonly Dictionary<uint, BodyPartInfo> ModPartsById = new();

    // Both mod ids and block names may contain dots. Match registered keys instead
    // of guessing where the provider's name ends.
    internal static BodyPartInfo? ResolveDottedPart(PresetPartBinding binding, out bool ambiguous)
    {
        ambiguous = false;
        BodyPartInfo? found = null;
        lock (ModPartsGate)
        {
            foreach (var entry in ModParts)
            {
                if (entry.Info.BlockKey is not { } key || !binding.Matches(key)) continue;
                if (found is not null)
                {
                    ambiguous = true;
                    return null;
                }
                found = entry.Info;
            }
        }
        return found;
    }

    internal static void RegisterPart(LookItemRef id, BodyPartSlot part, string blockKey, string? displayName, string? modId)
    {
        if (id.IsNone || !Enum.IsDefined(part)) return;
        var cleanKey = string.IsNullOrWhiteSpace(blockKey) ? null : blockKey.Trim();
        var cleanName = string.IsNullOrWhiteSpace(displayName)
            ? (cleanKey is not null ? DisplayNames.FromId(cleanKey) : null)
            : displayName.Trim();
        // Never leave a mod part without a name of its own: its DisplayName would fall back to the id's, which NameOf
        // answers from this very part (endless recursion).
        if (string.IsNullOrWhiteSpace(cleanName)) cleanName = $"Item {LookApi.Hex(id.Value)}";
        var info = new BodyPartInfo(id, part, number: 0, isMod: true, blockKey: cleanKey, debugName: "", displayName: cleanName);
        var owner = modId ?? "";
        List<string>? displaced = null;
        lock (ModPartsGate)
        {
            for (var i = ModParts.Count - 1; i >= 0; i--)
            {
                if (ModParts[i].Info.Id == id ||
                    (cleanKey is not null && string.Equals(ModParts[i].Info.BlockKey, cleanKey, StringComparison.OrdinalIgnoreCase)))
                {
                    if (ModParts[i].Info.BlockKey is { } old && old != cleanKey) (displaced ??= []).Add(old);
                    ModParts.RemoveAt(i);
                }
            }
            ModParts.Add(new ModPartEntry(info, owner));
            RebuildModPartsIndexLocked();
        }
        if (displaced is not null)
            foreach (var key in displaced) ModLooks.PartChanged(key, null);
        ModLooks.PartChanged(cleanKey, info);
    }

    internal static void UnregisterModParts(string? modId)
    {
        if (string.IsNullOrEmpty(modId)) return;
        List<ModPartEntry> removed;
        lock (ModPartsGate)
        {
            removed = ModParts.FindAll(e => string.Equals(e.ModId, modId, StringComparison.OrdinalIgnoreCase));
            if (removed.Count == 0) return;
            ModParts.RemoveAll(e => string.Equals(e.ModId, modId, StringComparison.OrdinalIgnoreCase));
            RebuildModPartsIndexLocked();
        }
        foreach (var e in removed) ModLooks.PartChanged(e.Info.BlockKey, null);
    }

    private static void RebuildModPartsIndexLocked()
    {
        ModPartsById.Clear();
        foreach (var e in ModParts) ModPartsById[e.Info.Id.Value] = e.Info;
    }

    // ---- loading ----

    private static readonly object Gate = new();
    private static volatile LookCatalogData? _data;
    private static bool _liveDone;

    /// <summary>Test seam: the running game's rows (CharacterCatalogLive.Read by default); null when they can't be read yet.</summary>
    internal static Func<LookRows?> LiveRows = CharacterCatalogLive.Read;

    /// <summary>Test seam: the shipped table's text (the embedded Data/character-looks.tsv by default).</summary>
    internal static Func<string> ShippedText = ReadShipped;

    /// <summary>Test seam: the shipped body-parts table's text (the embedded Data/character-parts.tsv by default).</summary>
    internal static Func<string> ShippedPartsText = ReadShippedParts;

    private static LookCatalogData Loaded()
    {
        var d = _data;
        if (d is not null) return d;
        lock (Gate)
        {
            return _data ??= LookCatalogData.From(LookRows.Parse(ShippedText()), fromGame: false, ShippedPartsText());
        }
    }

    private static LookCatalogData Load()
    {
        var d = Loaded();
        if (d.FromGame || Volatile.Read(ref _liveDone)) return d;
        lock (Gate)
        {
            if (_liveDone || _data!.FromGame) return _data!;
            LookRows? live;
            try { live = LiveRows(); }
            catch (Exception x)
            {
                _liveDone = true;   // the game's data doesn't read: keep the table, say it once
                Backend.Current.Log(0, LogLevel.Warn,
                    $"looks: the game's character look lists didn't read ({x.GetBaseException().Message}); Kiln's table is used");
                return _data!;
            }
            if (live is null) return _data!;   // not readable yet (no kiln.assets, or too early): try again on the next use
            _liveDone = true;
            _data = LookCatalogData.From(LookRows.Merge(LookRows.Parse(ShippedText()), live), fromGame: true, ShippedPartsText());
            return _data;
        }
    }

    private static string ReadShipped()
    {
        using var s = typeof(CharacterCatalog).Assembly.GetManifestResourceStream("Kiln.character-looks.tsv");
        if (s is null) return "";
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    private static string ReadShippedParts()
    {
        using var s = typeof(CharacterCatalog).Assembly.GetManifestResourceStream("Kiln.character-parts.tsv");
        if (s is null) return "";
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    private static HashSet<uint>? _shippedStyles;

    /// <summary>A hairstyle or beard of the game's own lists, as Kiln's shipped table has them (or none). The running game's
    /// lists can't tell: on a client Kiln adds mod styles to them (kiln.content's barber lists).</summary>
    internal static bool IsGameStyle(LookItemRef style)
    {
        if (style.IsNone) return true;
        var set = _shippedStyles;
        if (set is null)
        {
            lock (Gate)
            {
                set = _shippedStyles ??= [.. LookRows.Parse(ShippedText()).Rows.Where(static r => r.Kind is "hairstyle" or "beard").Select(static r => r.Id)];
            }
        }
        return set.Contains(style.Value);
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _data = null;
            _all = null;
            _shippedStyles = null;
            _liveDone = false;
            LiveRows = CharacterCatalogLive.Read;
            ShippedText = ReadShipped;
            ShippedPartsText = ReadShippedParts;
        }
        lock (ModPartsGate)
        {
            ModParts.Clear();
            ModPartsById.Clear();
        }
    }
}
