// SPDX-License-Identifier: MIT
// Character looks as blocks (char-3-looks, experimental KILNX037; character editor PROPOSAL 3.2, 3.4, 3.5): a mod's named
// colours (CharacterColorBlock) and presets (CharacterPresetBlock). Nothing reaches the game's data: each block is checked and
// lowered into Kiln's look layer (ModLooks, Kiln.Visuals) when the mod's blocks commit. CharacterCatalog lists them after the
// game's entries, Appearance keeps them in the look overlay (the game's bytes take each one's vanilla Base) and draws them for
// Kiln clients, server character profiles name them by block name. Both are server data (clients "none"): a client draws a
// mod's colour from the colour itself, sent with the look, and needs no mod. Ids: FNV-1a-32 of BlockIds.Derive(mod,
// "character-color" | "character-preset", the block's oldest name), so saves keep them across renames (Was).
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>A look a preset or a hairstyle names: one of the game's ("Preset 07", "Hair Colour 12", "Pony Bun",
/// "VC_Hair_04_01_pixie") or a mod's block (a handle, its block name, or <c>"other-mod:name"</c>). In JSON a string.
/// Since 0.2.0-dev.33.18.</summary>
/// <param name="Value">The name as written.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
[JsonConverter(typeof(LookRefConverter))]
public readonly record struct LookRef(string Value)
{
    /// <summary>A look by name.</summary>
    public static implicit operator LookRef(string value) => new(value);

    /// <summary>The block a handle names (<c>mod:name</c>).</summary>
    public static implicit operator LookRef(BlockHandle handle) => new(handle.ToString());

    /// <summary><see cref="Value"/>.</summary>
    public override string ToString() => Value;
}

internal sealed class LookRefConverter : JsonConverter<LookRef>
{
    public override LookRef Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) =>
        r.TokenType == JsonTokenType.String ? new(r.GetString()!) : throw new JsonException("a look is named by a string");

    public override void Write(Utf8JsonWriter w, LookRef v, JsonSerializerOptions o) => w.WriteStringValue(v.Value);
}

/// <summary>A <see cref="LookUnlock"/> in JSON: <c>"always"</c>, <c>"mods"</c> or <c>"knowledge:&lt;name&gt;"</c>.</summary>
internal sealed class LookUnlockConverter : JsonConverter<LookUnlock>
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Give Kiln.Visuals' unlock rules Kiln's knowledge test without a reverse dependency.")]
    internal static void Register() => LookUnlock.KnowledgeTest ??= static (c, name) => Knowledge.Has(c, name);

    public override LookUnlock? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.Null) return null;
        if (r.TokenType != JsonTokenType.String) throw new JsonException("unlock is \"always\", \"mods\" or \"knowledge:<name>\"");
        return Parse(r.GetString()!) ?? throw new JsonException($"unlock \"{r.GetString()}\": use \"always\", \"mods\" or \"knowledge:<name>\"");
    }

    // As schema/kiln-blocks.schema.json's lookUnlock pattern ^(always|mods|knowledge:\S.*)$ takes it, so kiln lint and Kiln agree:
    // exactly "always" or "mods", or "knowledge:" and a name on one line that doesn't start with a space.
    internal static LookUnlock? Parse(string s)
    {
        if (s == "always") return LookUnlock.Always;
        if (s == "mods") return LookUnlock.ModOnly;
        const string k = "knowledge:";
        return s.StartsWith(k, StringComparison.Ordinal) && s.Length > k.Length && !char.IsWhiteSpace(s[k.Length])
               && s.AsSpan(k.Length).IndexOfAny("\n\r\u2028\u2029") < 0
            ? LookUnlock.Knowledge(s[k.Length..])
            : null;
    }

    // a rule made in code (LookUnlock.When) has no JSON form: writing it as "always" would lose what it refuses
    public override void Write(Utf8JsonWriter w, LookUnlock v, JsonSerializerOptions o) =>
        w.WriteStringValue(v.IsModOnly ? "mods" : v.KnowledgeName is { } n ? $"knowledge:{n}"
            : ReferenceEquals(v, LookUnlock.Always) ? "always"
            : throw new JsonException($"the unlock rule \"{v.DisplayName}\" is code (LookUnlock.When): it has no JSON form"));
}

/// <summary>
/// A named character colour of a mod: a skin, hair, beard, eye or eyebrow colour pickers offer beside the game's
/// (<see cref="CharacterCatalog"/>) and looks name (<c>Appearance.Set</c>, a <see cref="CharacterPresetBlock"/>, a server
/// character profile). Kiln clients draw skin, eye and eyebrow colours exactly. A hair or beard colour runs from
/// <see cref="Color"/> at the root to <see cref="Tips"/>; the game draws hair through a gradient image, and until Kiln makes
/// its own, clients draw it with the gradient of <see cref="Base"/>. The game's bytes keep
/// <see cref="Base"/> (the game's colour of the kind closest to it when none is named): what players without Kiln see, and
/// what stays when the mod is removed. In <c>blocks/*.json</c> under
/// <c>"characterColors"</c>. Server data; asks nothing of players' games. Since 0.2.0-dev.33.18 (experimental).
/// <code>
/// var ember = Blocks.Define("ember", new CharacterColorBlock { Name = "Ember", Kind = CharacterColorKind.Skin, Color = "#b8452c" });
/// Blocks.Define("ash-blond", new CharacterColorBlock { Name = "Ash Blond", Kind = CharacterColorKind.Hair, Color = "#d8c8a0", Tips = "#f2ead6" });
/// </code>
/// </summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
[BlockClients(ClientsLevel.None)]
public sealed record CharacterColorBlock : IBlock
{
    /// <summary>The colour's name on every picker (its <c>DisplayName</c>). Required.</summary>
    public required string Name { get; init; }

    /// <summary>Which list it is in: <see cref="CharacterColorKind.Skin"/>, <see cref="CharacterColorKind.Hair"/> (hair and
    /// beards), <see cref="CharacterColorKind.Beard"/> (beards only), <see cref="CharacterColorKind.Eyes"/> or
    /// <see cref="CharacterColorKind.EyeBrows"/>. In JSON <c>"skin"</c>, <c>"hair"</c>, <c>"beard"</c>, <c>"eyes"</c>,
    /// <c>"eyeBrows"</c>.</summary>
    public required CharacterColorKind Kind { get; init; }

    /// <summary>The colour, <c>"#rrggbb"</c>: a hair or beard colour's at the root.</summary>
    public required string Color { get; init; }

    /// <summary>Hair and beard: the colour at the tips, <c>"#rrggbb"</c>; null: <see cref="Color"/> all along.</summary>
    public string? Tips { get; init; }

    /// <summary>The game's colour of the same list the game's bytes keep ("Skin 03", "Hair Colour 12", its number or its id);
    /// null: the game's colour closest to <see cref="Color"/>.</summary>
    public string? Base { get; init; }

    /// <summary>Who may pick it in the barber and Kiln's pickers (null: anyone). Mods always may.</summary>
    [JsonConverter(typeof(LookUnlockConverter))]
    public LookUnlock? Unlock { get; init; }

    /// <inheritdoc cref="WeaponBlock.Was"/>
    public string? Was { get; init; }
}

/// <summary>
/// A character preset of a mod: what a character made from it looks like (body type, voice, hairstyle, beard, the five
/// colours, body part items), grouped by the mod's own <see cref="Group"/> ("Race" is the mod's word, not Kiln's), with a
/// picture and the mod's own <see cref="Data"/>. Every field it leaves out is its <see cref="Base"/>'s, a preset of the game:
/// the game's bytes keep that preset (and the game's own looks the preset names), so players without Kiln, and the game
/// itself, draw the Base. <c>Appearance.Set(character, CharacterLook.FromPreset(handle))</c> applies it; pickers list it
/// (<see cref="CharacterCatalog.Presets"/>), server character profiles name it by block name. In <c>blocks/*.json</c> under
/// <c>"characterPresets"</c>. Server data; asks nothing of players' games beyond the looks it names. Since 0.2.0-dev.33.18
/// (experimental).
/// <code>
/// Blocks.Define("tiefling", new CharacterPresetBlock
/// {
///     Name = "Tiefling", Group = "Race", Base = "Preset 07",
///     Skin = ember, Eyes = "my-mod:gold-eyes", Hair = braids, HairColor = "Hair Colour 03",
///     Data = new { darkvision = 18 },
/// });
/// </code>
/// </summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
[BlockClients(ClientsLevel.None)]
public sealed record CharacterPresetBlock : IBlock
{
    /// <summary>The preset's name on every picker (its <c>DisplayName</c>). Required.</summary>
    public required string Name { get; init; }

    /// <summary>The mod's grouping of its presets ("Race", "Class", "Faction"): pickers show presets by group. Null: none.</summary>
    public string? Group { get; init; }

    /// <summary>The game's preset it starts from ("Preset 07", its number, or its id): every field left out is its, and the
    /// game's bytes keep it. Required.</summary>
    public required string Base { get; init; }

    /// <summary>The body type; null: <see cref="Base"/>'s.</summary>
    public BodyType? Body { get; init; }

    /// <summary>The voice: one of the game's ("Voice 04", its number or id); null: <see cref="Base"/>'s.</summary>
    public string? Voice { get; init; }

    /// <summary>The hairstyle: a <see cref="HairBlock"/>, one of the game's ("Pony Bun", "VC_Hair_04_01_pixie") or
    /// <c>"none"</c> (bald); null: <see cref="Base"/>'s.</summary>
    public LookRef? Hair { get; init; }

    /// <summary>The beard: a <see cref="BeardBlock"/>, one of the game's, or <c>"none"</c>; null: <see cref="Base"/>'s.</summary>
    public LookRef? Beard { get; init; }

    /// <summary>The hair colour: a hair <see cref="CharacterColorBlock"/> or one of the game's hair colours; null: <see cref="Base"/>'s.</summary>
    public LookRef? HairColor { get; init; }

    /// <summary>The beard colour: a hair or beard <see cref="CharacterColorBlock"/> or one of the game's hair colours; null: <see cref="Base"/>'s.</summary>
    public LookRef? BeardColor { get; init; }

    /// <summary>The skin colour: a skin <see cref="CharacterColorBlock"/> or one of the game's; null: <see cref="Base"/>'s.</summary>
    public LookRef? Skin { get; init; }

    /// <summary>The eyebrow colour: an eyebrow <see cref="CharacterColorBlock"/> or one of the game's; null: <see cref="Base"/>'s.</summary>
    public LookRef? EyeBrows { get; init; }

    /// <summary>The eye colour: an eye <see cref="CharacterColorBlock"/> or one of the game's; null: <see cref="Base"/>'s.</summary>
    public LookRef? Eyes { get; init; }

    /// <summary>The preset's own body parts, by part: <see cref="BodyPart.Head"/> and <see cref="BodyPart.Neck"/> to
    /// <see cref="BodyPart.Feet"/> (the parts a game preset names). Each is a <see cref="BodyPartBlock"/> of that part (this
    /// mod's by name, another mod's as <c>"mod:name"</c>, or its handle), one of the game's parts of that slot
    /// (<c>"VC_Body_Chest_01"</c>, <c>CharacterCatalog.Parts</c>), or <c>"none"</c> to hide the slot. A part left out is
    /// <see cref="Base"/>'s. Applying the preset gives these in place of a character's custom parts (Kiln clients draw them;
    /// the game's bytes keep <see cref="Base"/>). A part that names nothing of its slot is left out with the mod's error: the
    /// preset still loads.</summary>
    [JsonConverter(typeof(PresetPartsConverter))]
    public IReadOnlyDictionary<BodyPart, ItemRef> Parts { get; init; } = new Dictionary<BodyPart, ItemRef>();

    /// <summary>Parts in mods' places, by place: the place (a <see cref="BodyPlaceBlock"/> of this mod by its name, or
    /// <c>mod-id:name</c>) and the part's block (a <see cref="BodyPartBlock"/> with a <see cref="BodyPartBlock.Place"/>, of
    /// this mod by its name, or <c>mod-id:name</c>). A preset clears every place it doesn't name. Since 0.2.0-dev.33.34
    /// (experimental), not yet seen in a real game.</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public IReadOnlyDictionary<BodyPlaceRef, string> Places { get; init; } = new Dictionary<BodyPlaceRef, string>();

    /// <summary>The preset's picture for pickers: a PNG in the mod's folder (at most 1024x1024; a missing or broken one is left
    /// out with an error). Shown where the mod's files are (a client with the mod); null: none.</summary>
    public string? Preview { get; init; }

    /// <summary>True: the preset is also a tile in the first tab of the game's own creator and barber, after the game's, and
    /// picking it is like picking one of them. False (the default): only pickers mods make offer it. Players see it with Kiln
    /// on a client where <c>CharacterEditor.PresetTilesAvailable</c> is true; <see cref="Preview"/> is its picture (2 wide to
    /// 3 high, 512x768 is best), without one <see cref="Base"/>'s with the <see cref="Name"/> on it. One that
    /// <see cref="Unlock"/> doesn't allow is drawn locked. Not yet seen in a running game. Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
    public bool InCreator { get; init; }

    /// <summary>Who may pick it in Kiln's pickers and as a tile (<see cref="InCreator"/>; null: anyone). Mods always may. The
    /// creator has no character to ask about yet: there every rule but <c>"always"</c> locks the tile.</summary>
    [JsonConverter(typeof(LookUnlockConverter))]
    public LookUnlock? Unlock { get; init; }

    /// <summary>The mod's own data of the preset (any value JSON can hold: <c>new { darkvision = 18 }</c>), handed back as
    /// <see cref="CharacterPresetInfo.Data"/>. Null: none.</summary>
    public object? Data { get; init; }

    // A body shape (BodyShape) is no field of a preset yet: applying a preset keeps the character's size.

    /// <inheritdoc cref="WeaponBlock.Was"/>
    public string? Was { get; init; }
}

// The default enum dictionary converter accepts numbers and combines comma-separated names as flags.
// BodyPart is a slot, so those can silently replace or hide a different part.
internal sealed class PresetPartsConverter : JsonConverter<IReadOnlyDictionary<BodyPart, ItemRef>>
{
    public override IReadOnlyDictionary<BodyPart, ItemRef> Read(ref Utf8JsonReader r, Type type, JsonSerializerOptions options)
    {
        if (r.TokenType != JsonTokenType.StartObject) throw new JsonException("parts must be an object of slot names and items");
        var parts = new Dictionary<BodyPart, ItemRef>();
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            var slot = NamedEnumConverter<BodyPart>.Parse(r.GetString());
            if (!r.Read() || r.TokenType != JsonTokenType.String) throw new JsonException($"parts.{slot} requires an item name or \"none\"");
            if (!parts.TryAdd(slot, new ItemRef(r.GetString()!))) throw new JsonException($"duplicate body part slot {slot}");
        }
        return parts;
    }

    public override void Write(Utf8JsonWriter w, IReadOnlyDictionary<BodyPart, ItemRef> parts, JsonSerializerOptions options)
    {
        w.WriteStartObject();
        foreach (var (slot, item) in parts) w.WriteString(NamedEnumConverter<BodyPart>.Name(slot), item.Value);
        w.WriteEndObject();
    }
}

internal static partial class Compiler
{
    private static BlockHandle DefineCharacterColor(BlockContext ctx, Lowered low, string name, CharacterColorBlock c)
    {
        RequireName(ctx, c.Name, "a character colour");
        if (c.Kind is not (CharacterColorKind.Skin or CharacterColorKind.Hair or CharacterColorKind.Beard or CharacterColorKind.Eyes or CharacterColorKind.EyeBrows))
            throw new BlockError(ctx.Block, "kind", "a colour is a skin, hair, beard, eyes or eyeBrows colour");
        var color = LookRgb(ctx, c.Color, "color");
        var hairy = c.Kind is CharacterColorKind.Hair or CharacterColorKind.Beard;
        if (c.Tips != null && !hairy) throw new BlockError(ctx.Block, "tips", "only hair and beard colours have tips");
        var tips = c.Tips is { } t ? LookRgb(ctx, t, "tips") : color;
        var list = hairy ? CharacterColorKind.Hair : c.Kind;
        var baseColor = CharacterColorRef.None;
        if (c.Base is { } b)
            baseColor = (CharacterCatalog.FindGameColor(list, b) ?? throw new BlockError(ctx.Block, "base",
                $"no game {ColorKindText(list)} colour \"{b}\": a name of the creator's list, as \"{ColorExample(list)}\" (CharacterCatalog)")).Id;
        var handle = new BlockHandle<CharacterColorBlock>(ctx.Mod.Id, name, BlockIds.Derive(ctx.Mod.Id, "character-color", c.Was ?? name),
            $"{ctx.Mod.Id}:{name}", c);
        var unlock = c.Unlock ?? LookUnlock.Always;
        low.Json["characterColor"] = new JsonObject
        {
            ["id"] = $"0x{LookApi.Hex(handle.Id)}",
            ["kind"] = c.Kind.ToString(),
            ["color"] = LookHex(color),
            ["tips"] = LookHex(tips),
            ["base"] = baseColor.IsNone ? null : baseColor.ToString(),
            ["unlock"] = unlock.DisplayName,
        };
        var entry = new ModColor(ctx.Mod.Id, name, handle.Id, c.Name, c.Kind, color, tips, baseColor, unlock);
        low.AfterCommit(() => ModLooks.Register(entry));
        return handle;
    }

    // The parts a game preset names: head, then neck to feet (keen::VisualEquippedItems 0 and 4..14).
    private static bool PresetPart(BodyPart p) => p == BodyPart.Head || (p >= BodyPart.Neck && p <= BodyPart.Feet);

    private static BlockHandle DefineCharacterPreset(BlockContext ctx, Lowered low, string name, CharacterPresetBlock p)
    {
        RequireName(ctx, p.Name, "a character preset");
        if (string.IsNullOrWhiteSpace(p.Base)) throw new BlockError(ctx.Block, "base", "a preset starts from one of the game's presets, as \"Preset 07\"");
        var basePreset = CharacterCatalog.FindGamePreset(p.Base) ?? throw new BlockError(ctx.Block, "base",
            $"no game preset \"{p.Base}\": one of the game's presets, as \"Preset 07\" (CharacterCatalog.Presets)");
        var handle = new BlockHandle<CharacterPresetBlock>(ctx.Mod.Id, name, BlockIds.Derive(ctx.Mod.Id, "character-preset", p.Was ?? name),
            $"{ctx.Mod.Id}:{name}", p);
        var b = CharacterLook.FromPreset(basePreset.Id);
        var look = b with
        {
            Preset = new CharacterPresetRef(handle.Id),
            Body = p.Body ?? b.Body,
            Voice = p.Voice is { } v ? (CharacterCatalog.FindVoice(v) ?? throw new BlockError(ctx.Block, "voice",
                $"no game voice \"{v}\": one of the creator's, as \"Voice 04\" (CharacterCatalog.Voices)")).Id : b.Voice,
            Hair = p.Hair is { } h ? LookStyle(ctx, h, LookItemKind.Hair, "hair") : b.Hair,
            Beard = p.Beard is { } bd ? LookStyle(ctx, bd, LookItemKind.Beard, "beard") : b.Beard,
            HairColor = p.HairColor is { } hc ? LookColor(ctx, hc, CharacterColorKind.Hair, "hairColor") : b.HairColor,
            BeardColor = p.BeardColor is { } bc ? LookColor(ctx, bc, CharacterColorKind.Beard, "beardColor") : b.BeardColor,
            Skin = p.Skin is { } s ? LookColor(ctx, s, CharacterColorKind.Skin, "skin") : b.Skin,
            EyeBrows = p.EyeBrows is { } eb ? LookColor(ctx, eb, CharacterColorKind.EyeBrows, "eyeBrows") : b.EyeBrows,
            Eyes = p.Eyes is { } e ? LookColor(ctx, e, CharacterColorKind.Eyes, "eyes") : b.Eyes,
        };
        var parts = new Dictionary<BodyPartSlot, LookItemRef>();
        var bindings = new Dictionary<BodyPartSlot, PresetPartBinding>();
        var partNames = new JsonObject();
        var partItems = new JsonObject();
        foreach (var (part, item) in p.Parts ?? new Dictionary<BodyPart, ItemRef>())
        {
            var path = $"parts.{JsonNamingPolicy.CamelCase.ConvertName(part.ToString())}";
            if (!PresetPart(part)) throw new BlockError(ctx.Block, path, "a preset names head and neck to feet; hair, beard and colours have fields of their own");
            var slot = (BodyPartSlot)(byte)part;   // the same ordinals (keen::VisualEquippedItems)
            var resolved = PresetPartItem(ctx, slot, item, path, out var problem, out var key);
            if (key is not null)
            {
                var raw = item.Value.Trim();
                var dotted = raw.Contains('.') && !raw.Contains(':') ? raw : null;
                bindings[slot] = WatchPresetPart(low, ctx.Mod, ctx.Block, slot, path, key, dotted, partNames, partItems, problem);
            }
            else if (resolved is null) PresetPartRefused(ctx.Mod, ctx.Block, path, problem);
            if (resolved is not { } value) continue;
            parts[slot] = value.Item;
            partNames[part.ToString()] = value.Name;
            partItems[slot.ToString()] = $"0x{LookApi.Hex(value.Item.Value)}";
        }
        var places = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (place, part) in p.Places ?? new Dictionary<BodyPlaceRef, string>())
        {
            var path = $"places.{place.Key}";
            var written = part?.Trim() ?? "";
            if (written.Length == 0) throw new BlockError(ctx.Block, path, "a part's block name is required");
            if (!written.Contains(':'))
            {
                if (ctx.Find(written, path) is not BlockHandle<BodyPartBlock> { Block.Place: not null })
                    throw new BlockError(ctx.Block, path, $"\"{written}\" is no part for a place of this mod: a bodyParts block with a place, or another mod's as \"mod-id:name\"");
                written = $"{ctx.Mod.Id}:{written}";
            }
            places[PlaceOf(ctx, place, path)] = written;
        }
        var preview = p.Preview is { } png ? BlockIcons.OptionalPng(ctx, png, "preview") : null;
        JsonElement? data;
        try { data = p.Data is null ? null : JsonSerializer.SerializeToElement(p.Data); }
        catch (Exception x) when (x is NotSupportedException or JsonException or InvalidOperationException)
        {
            throw new BlockError(ctx.Block, "data", $"the data doesn't write as JSON ({x.Message})");
        }
        var unlock = p.Unlock ?? LookUnlock.Always;
        low.Json["characterPreset"] = new JsonObject
        {
            ["id"] = $"0x{LookApi.Hex(handle.Id)}",
            ["group"] = p.Group,
            ["base"] = basePreset.Id.ToString(),
            ["look"] = look.ToHex(),
            ["parts"] = partNames,       // each part's name: an item's game name, a game part's debug name, or "none"
            ["partItems"] = partItems,   // its item id (0x00000000: hidden)
            ["preview"] = p.Preview,
            ["unlock"] = unlock.DisplayName,
        };
        if (p.InCreator) low.Json["characterPreset"]!["inCreator"] = true;
        if (places.Count > 0)
            low.Json["characterPreset"]!["places"] = new JsonObject(places.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value))));
        var entry = new ModPreset(ctx.Mod.Id, name, handle.Id, p.Name, string.IsNullOrWhiteSpace(p.Group) ? null : p.Group.Trim(), basePreset.Id,
            look, parts, preview, data, unlock, places.Count > 0 ? places : null) { Bindings = bindings.Count == 0 ? null : bindings.AsReadOnly(), InCreator = p.InCreator };
        low.AfterCommit(() => ModLooks.Register(entry));
        return handle;
    }

    /// <summary>A preset's part for <paramref name="slot"/>: a <see cref="BodyPartBlock"/> of the slot (by name, <c>"mod:name"</c>
    /// or its handle's game name), one of the game's parts of the slot (debug name, display name or 8-digit id), or "none"
    /// (hidden). Null, with what is wrong, for anything else: the caller leaves the slot to the base preset.</summary>
    private static (LookItemRef Item, string Name)? PresetPartItem(BlockContext ctx, BodyPartSlot slot, ItemRef r, string path,
        out string problem, out string? key)
    {
        problem = "";
        key = null;
        var name = r.Value?.Trim() ?? "";
        if (name.Length == 0)
        {
            problem = "a body part's name, or \"none\", is required";
            return null;
        }
        if (name.Equals("none", StringComparison.OrdinalIgnoreCase)) return (LookItemRef.None, "none");
        var own = ctx.Mod.Id + ":";
        var local = name.StartsWith(own, StringComparison.Ordinal) ? name[own.Length..] : name;
        var colon = name.IndexOf(':');
        var qualified = colon > 0 && ValidName(name[(colon + 1)..]);
        // Keep the authored binding even when the provider currently defines another kind of
        // block, or an unqualified name resolves to a game part before the local block loads.
        if (qualified) key = name;
        else if (ValidName(name)) key = own + name;
        BlockHandle? h;
        try
        {
            // An explicitly qualified local reference still uses this compilation's pending data.
            // A display name such as "Chest: Male Elder" is not a mod key.
            h = colon < 0 || qualified ? ctx.Find(local, path) : null;
            if (colon < 0 && HandleByGameName(ctx, name, path) is { } handle)
            {
                if (h is not null && h != handle)
                {
                    problem = $"ambiguous item \"{name}\": use \"{h}\" or \"{handle}\"";
                    return null;
                }
                h = handle;
            }
        }
        catch (BlockError e)
        {
            // another mod that isn't loaded, or a block of this mod that failed to compile: the slot is left to the base
            problem = e.Block == ctx.Block ? e.Problem : e.Message;
            return null;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException or InvalidOperationException or KeyNotFoundException)
        {
            // Pending data is parsed on first reference. Its own data pass also reports the bad block.
            problem = $"could not read body part \"{name}\": {e.Message}";
            return null;
        }
        if (h is BlockHandle<BodyPartBlock> part)
        {
            key = part.ToString();
            if (part.Block.Part == slot) return (new LookItemRef(part.Id), part.GameName);
            problem = $"\"{name}\" is a body part for the {PartText(part.Block.Part)}, not the {PartText(slot)}";
            return null;
        }
        if (h != null)
        {
            problem = h switch
            {
                BlockHandle<HairBlock> => $"\"{name}\" is a hairstyle: a preset names it in \"hair\"",
                BlockHandle<BeardBlock> => $"\"{name}\" is a beard: a preset names it in \"beard\"",
                BlockHandle<CharacterColorBlock> => $"\"{name}\" is a character colour, no body part",
                _ => $"\"{name}\" is a {h.BlockType.Name.Replace("Block", "", StringComparison.Ordinal).ToLowerInvariant()}, no body part",
            };
            return null;
        }
        if (!qualified && CharacterCatalog.FindGamePart(slot, name) is { } game) return (game.Id, game.DebugName.Length > 0 ? game.DebugName : name);
        if (CharacterCatalog.FindGamePart(null, name) is { } other)
        {
            problem = other.Part switch
            {
                BodyPartSlot.Hair => $"\"{name}\" is one of the game's hairstyles: a preset names it in \"hair\"",
                BodyPartSlot.Beard => $"\"{name}\" is one of the game's beards: a preset names it in \"beard\"",
                _ => $"\"{name}\" is the game's part for the {PartText(other.Part)}, not the {PartText(slot)}",
            };
            return null;
        }
        if (CharacterCatalog.FindGameStyle(LookItemKind.Hair, name) is not null)
        {
            problem = $"\"{name}\" is one of the game's hairstyles: a preset names it in \"hair\"";
            return null;
        }
        if (CharacterCatalog.FindGameStyle(LookItemKind.Beard, name) is not null)
        {
            problem = $"\"{name}\" is one of the game's beards: a preset names it in \"beard\"";
            return null;
        }
        var example = CharacterCatalog.Parts(slot).FirstOrDefault(x => !x.IsMod && x.DebugName.Length > 0)?.DebugName;
        problem = $"no {PartText(slot)} part \"{name}\": a bodyParts block (another mod's as \"mod:name\"), one of the game's " +
                  (example is null ? "" : $"(as \"{example}\", CharacterCatalog.Parts) ") + "or \"none\"";
        return null;
    }

    // An item block's handle written as an ItemRef is its game name, "<mod>.<block>": this mod's (compiled now when its data
    // file comes later) or a loaded mod's. A game name has no dot.
    private static BlockHandle? HandleByGameName(BlockContext ctx, string name, string path)
    {
        if (name.IndexOf('.') <= 0 || name.IndexOf(':') >= 0) return null;
        var own = ctx.Mod.Id + ".";
        BlockHandle? found = null;
        if (name.StartsWith(own, StringComparison.Ordinal) && name.Length > own.Length
            && ctx.Find(name[own.Length..], path) is { } mine && mine.GameName == name) found = mine;
        foreach (var m in Blocks.AllMods)
        {
            if (m.Id == ctx.Mod.Id || name.Length <= m.Id.Length + 1 || name[m.Id.Length] != '.' || !name.StartsWith(m.Id, StringComparison.Ordinal)) continue;
            if (Blocks.Find(name[(m.Id.Length + 1)..], m.Id) is not { } h || h.GameName != name) continue;
            if (found is not null) throw new BlockError(ctx.Block, path, $"ambiguous item \"{name}\": use \"{found}\" or \"{h}\"");
            found = h;
        }
        return found;
    }

    private static string PartText(BodyPartSlot slot) => slot switch
    {
        BodyPartSlot.EyeBrow => "eyebrow",
        BodyPartSlot.UpperArms => "upper arms",
        BodyPartSlot.LowerArms => "lower arms",
        BodyPartSlot.UpperLegs => "upper legs",
        BodyPartSlot.LowerLegs => "lower legs",
        _ => slot.ToString().ToLowerInvariant(),
    };

    // As BlockIcons' refusal: a part the preset can't give never takes the preset (in players' saves) with it. The mod's
    // error says what is wrong; the slot draws the base preset's part.
    private static string PresetPartRefused(ModBlocks mod, string block, string path, string problem, bool pending = false)
    {
        var text = $"block {block}, {path}: {problem}; the preset leaves the slot to its base";
        lock (mod.Errors) mod.Errors.Add(text);
        mod.ReportDirty = true;
        if (Lowered._bootLowering) return text;
        void Log() => BlocksBridge.Log(LogLevel.Error, $"blocks: {mod.Id}: {text}");
        if (pending) BlockRuntime.AddReady(mod, _ =>
        {
            lock (mod.Errors) if (!mod.Errors.Contains(text)) return;
            Log();
        });
        else Log();
        return text;
    }

    // Keep the block report consistent with the catalog if the provider loads later or reloads.
    // Capture only this preset's report, never another mod's handle or its owner.
    private static PresetPartBinding WatchPresetPart(Lowered low, ModBlocks mod, string block, BodyPartSlot slot, string path,
        string key, string? dotted, JsonObject names, JsonObject items, string problem)
    {
        var field = slot.ToString();
        string? error = null;
        if (problem.Length > 0)
            low.AfterCommit(() => error = PresetPartRefused(mod, block, path, problem, pending: true));
        return new(dotted is null ? key : $"{mod.Id}:{dotted}", dotted, (part, ambiguous) =>
        {
            if (error is not null) lock (mod.Errors) mod.Errors.Remove(error);
            error = null;
            if (part?.Part == slot)
            {
                names[field] = part.BlockKey!.Replace(':', '.');
                items[field] = $"0x{LookApi.Hex(part.Id.Value)}";
            }
            else
            {
                names.Remove(field);
                items.Remove(field);
                error = PresetPartRefused(mod, block, path, ambiguous
                    ? $"ambiguous item \"{dotted}\": use \"mod:name\" to identify the part"
                    : part is null ? $"body part \"{dotted ?? key}\" is no longer loaded"
                    : $"\"{part.BlockKey}\" is for the {PartText(part.Part)}, not the {PartText(slot)}", pending: part is null);
            }
            mod.ReportDirty = true;
        });
    }

    /// <summary>A colour a look names: a <see cref="CharacterColorBlock"/> of a kind the field takes, or one of the game's.</summary>
    internal static CharacterColorRef LookColor(BlockContext ctx, LookRef r, CharacterColorKind field, string path)
    {
        var name = r.Value?.Trim() ?? "";
        if (name.Length == 0) throw new BlockError(ctx.Block, path, "a colour's name is required");
        if (ctx.Find(name, path) is { } h)
        {
            if (h is not BlockHandle<CharacterColorBlock> c) throw new BlockError(ctx.Block, path, $"\"{name}\" is no character colour");
            var ok = field switch
            {
                CharacterColorKind.Hair => c.Block.Kind == CharacterColorKind.Hair,
                CharacterColorKind.Beard => c.Block.Kind is CharacterColorKind.Hair or CharacterColorKind.Beard,
                _ => c.Block.Kind == field,
            };
            if (!ok) throw new BlockError(ctx.Block, path, $"\"{name}\" is a {ColorKindText(c.Block.Kind)} colour; this field takes a {ColorKindText(field)} colour");
            return new CharacterColorRef(c.Id);
        }
        var list = field == CharacterColorKind.Beard ? CharacterColorKind.Hair : field;
        return (CharacterCatalog.FindGameColor(list, name) ?? throw new BlockError(ctx.Block, path,
            $"no {ColorKindText(field)} colour \"{name}\": a character colour block, or one of the game's, as \"{ColorExample(list)}\"")).Id;
    }

    /// <summary>A hairstyle or beard a look names: a <see cref="HairBlock"/> (<see cref="BeardBlock"/>), one of the game's, or "none".</summary>
    internal static LookItemRef LookStyle(BlockContext ctx, LookRef r, LookItemKind kind, string path)
    {
        var name = r.Value?.Trim() ?? "";
        if (name.Equals("none", StringComparison.OrdinalIgnoreCase)) return LookItemRef.None;
        if (name.Length == 0) throw new BlockError(ctx.Block, path, "a style's name, or \"none\", is required");
        if (ctx.Find(name, path) is { } h)
        {
            var ok = kind == LookItemKind.Hair ? h is BlockHandle<HairBlock> : h is BlockHandle<BeardBlock>;
            if (!ok) throw new BlockError(ctx.Block, path, $"\"{name}\" is no {(kind == LookItemKind.Hair ? "hair" : "beard")} block");
            return new LookItemRef(h.Id);
        }
        return (CharacterCatalog.FindGameStyle(kind, name) ?? throw new BlockError(ctx.Block, path,
            $"no {(kind == LookItemKind.Hair ? "hairstyle" : "beard")} \"{name}\": a {(kind == LookItemKind.Hair ? "hair" : "beard")} block, one of the game's (CharacterCatalog), or \"none\"")).Id;
    }

    private static string ColorKindText(CharacterColorKind k) => k switch
    {
        CharacterColorKind.Skin => "skin",
        CharacterColorKind.Hair => "hair",
        CharacterColorKind.Beard => "beard",
        CharacterColorKind.Eyes => "eye",
        CharacterColorKind.EyeBrows => "eyebrow",
        _ => "character",
    };

    private static string ColorExample(CharacterColorKind k) => k switch
    {
        CharacterColorKind.Skin => "Skin 03",
        CharacterColorKind.Eyes => "Eye Colour 02",
        CharacterColorKind.EyeBrows => "Eyebrow Colour 05",
        _ => "Hair Colour 12",
    };

    // As the schema's lookColor pattern ^#[0-9A-Fa-f]{6}$: no spaces around or inside it.
    private static Color LookRgb(BlockContext ctx, string? s, string path)
    {
        var v = s ?? "";
        if (v.Length == 7 && v[0] == '#' && !v.AsSpan(1).ContainsAnyExcept("0123456789abcdefABCDEF")
            && uint.TryParse(v.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var x))
            return new Color((byte)(x >> 16), (byte)(x >> 8), (byte)x);
        throw new BlockError(ctx.Block, path, $"\"{s}\" is no colour: \"#rrggbb\"");
    }

    private static string LookHex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";
}
