// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Kiln;

// Reads a typed server character appearance for Kiln.Saves' profile codec:
// "appearance": {"set": {"preset": "Preset 07", "skin": "Skin 03", "hair": "Pony Bun", "parts": {"chest": "my-mod:elder-chest"}}}.
// Names are CharacterCatalog's (FindPreset, FindColor, FindVoice, FindStyle, FindPartByName): the game's ("Preset 07") and the
// mods' blocks ("my-mod:tiefling", or the block name alone). The preset applies first, as the creator's preset tile does, then
// each named field and body part ("parts": the 13 slots other than Hair and Beard, which "hair" and "beard" name; "none" hides
// a slot). The game's 38 bytes keep the game's own looks (vanilla-valid: players without Kiln see the game's base look); a mod's
// look or body part named goes into Kiln's look overlay (as Appearance.Set splits a look), written into the character's carried
// data after the profile's mod data. Only the named fields change in the overlay (a preset names every field and the body
// parts): a game look named there clears the overlay's field.
// The body shape: "appearance": {"set": {"shape": {"height": 1.2}}} saves BodyShape factors into the carried overlay after the
// named looks (CommitShape, a fresh read of the overlay), and a captured profile carries the shape.
internal sealed class ProfileLooks : IServerCharacterLooks
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Register a private bridge across the service dependency.")]
    internal static void Register() => ServerCharacterCodec.Looks = new ProfileLooks();

    /// <summary>Test seams: the character's carried overlay (Kiln's "kiln-looks" owner).</summary>
    internal static Func<CharacterKey, LookOverlayValue?> LoadOverlay = AppearanceRuntime.ReadProfileLayer;
    internal static Action<CharacterKey, LookOverlayValue?> SaveOverlay = static (k, v) => LiveAppearanceHost.Instance.SaveOverlay(k, v);

    public void Validate(AppearanceNames names) => _ = Resolve(names, null);

    public byte[] Apply(AppearanceNames names, byte[] current) => Apply(CharacterKey.None, names, current, out _);

    public byte[] Apply(CharacterKey key, AppearanceNames names, byte[] current, out Action? overlay)
    {
        var start = Start(current);
        var look = Resolve(names, current);
        var (game, split) = AppearanceRuntime.Split(look, start);
        var all = names.Preset is not null;
        // only the named parts change: the bytes keep every other field as they were (an id the catalog doesn't know too)
        var bytes = start with
        {
            NewProportions = look.NewProportions,
            Body = all || names.Body != null ? game.Body : start.Body,
            Preset = all ? game.Preset : start.Preset,
            Voice = all || names.Voice != null ? game.Voice : start.Voice,
            Hair = all || names.Hair != null ? game.Hair : start.Hair,
            Beard = all || names.Beard != null ? game.Beard : start.Beard,
            HairColor = all || names.HairColor != null ? game.HairColor : start.HairColor,
            BeardColor = all || names.BeardColor != null ? game.BeardColor : start.BeardColor,
            Skin = all || names.Skin != null ? game.Skin : start.Skin,
            EyeBrows = all || names.EyeBrows != null ? game.EyeBrows : start.EyeBrows,
            Eyes = all || names.Eyes != null ? game.Eyes : start.Eyes,
        };
        overlay = key.IsNone ? null : () => SaveOverlay(key, Merge(LoadOverlay(key), names, split));
        return bytes.Encode();
    }

    /// <summary>The stored overlay with the named parts replaced by <paramref name="split"/>'s (0: the game's bytes show);
    /// null when nothing is left.</summary>
    internal static LookOverlayValue? Merge(LookOverlayValue? stored, AppearanceNames n, LookOverlayValue split)
    {
        var o = stored?.Copy() ?? new LookOverlayValue();
        var all = n.Preset is not null;
        if (all || n.Body != null) o.Body = split.Body;
        if (all) o.Preset = split.Preset;
        if (all || n.Voice != null) o.Voice = split.Voice;
        if (all || n.Hair != null) o.Hair = split.Hair;
        if (all || n.Beard != null) o.Beard = split.Beard;
        if (all || n.HairColor != null) o.HairColor = split.HairColor;
        if (all || n.BeardColor != null) o.BeardColor = split.BeardColor;
        if (all || n.Skin != null) o.Skin = split.Skin;
        if (all || n.EyeBrows != null) o.EyeBrows = split.EyeBrows;
        if (all || n.Eyes != null) o.Eyes = split.Eyes;
        // a preset: its own parts (Resolve's WithPreset, in the split) in place of the stored ones; the named ones are in it too
        if (all) o.Parts = split.Parts is { Count: > 0 } given ? new(given, StringComparer.OrdinalIgnoreCase) : null;
        if (all) o.Places = split.Places;   // a preset's places replace what was in places
        if (n.Parts is { Count: > 0 } parts)
        {
            foreach (var slotName in parts.Keys)
            {
                if (!LookCatalogData.TryParsePartSlot(slotName, out var slot)) continue;   // Resolve rejected it
                var key = slot.ToString();
                if (split.TryGetPart(slot, out var item)) (o.Parts ??= new(StringComparer.OrdinalIgnoreCase))[key] = item;
                else o.Parts?.Remove(key);   // not split out (Split keeps every named part): the preset's part shows
            }
            if (o.Parts is { Count: 0 }) o.Parts = null;
        }
        return o.IsEmpty ? null : o;
    }

    public Action? ClearOverlay(CharacterKey key, bool keepShape) => key.IsNone ? null : () =>
    {
        var shape = keepShape ? LoadOverlay(key)?.Shape : null;
        SaveOverlay(key, shape is null ? null : new LookOverlayValue { Shape = shape.Copy() });
    };

    private static CharacterLook Start(byte[]? current) => current is { Length: CharacterLook.PackedSize or CharacterLook.OldPackedSize }
        ? CharacterLook.Decode(current)
        : new CharacterLook { NewProportions = true };

    public Action CommitShape(CharacterKey key, ShapeFactors shape)
    {
        var body = ShapeOf(shape);   // validated by the codec; throws here for anything it let through
        return () => AppearanceRuntime.SaveCarriedShape(key, body);
    }

    public ShapeFactors? CaptureShape(CharacterKey key) =>
        AppearanceRuntime.CarriedShape(key) is { IsNormal: false } s
            ? new ShapeFactors(s.Height, s.Width, s.Labels, s.Colliders, s.Step, s.Camera, FactorsOf(s.Proportions))
            : null;

    public void ValidateShape(ShapeFactors shape)
    {
        try { _ = ShapeOf(shape); }
        catch (ArgumentException e) { throw new InvalidDataException(e.Message); }
    }

    internal static BodyShape ShapeOf(ShapeFactors f) => new()
    {
        Height = f.Height, Width = f.Width, Labels = f.Labels, Colliders = f.Colliders, Step = f.Step, Camera = f.Camera,
        Proportions = f.Proportions is not { } p ? null : new BodyProportions
        {
            Head = SizeOf(p.Head), Neck = SizeOf(p.Neck), Torso = SizeOf(p.Torso), Arms = SizeOf(p.Arms),
            Hands = SizeOf(p.Hands), Legs = SizeOf(p.Legs), Feet = SizeOf(p.Feet),
            Bones = p.Bones?.ToDictionary(b => b.Key, b => SizeOf(b.Value)!, StringComparer.Ordinal)!,
        },
    };

    private static BoneSize? SizeOf(SizeFactors? f) => f is null ? null : new BoneSize(f.Length, f.Thickness);

    private static SizeFactors? FactorsOf(BoneSize? s) => s is null ? null : new SizeFactors(s.Length, s.Thickness);

    private static ProportionFactors? FactorsOf(BodyProportions? p) => p is null ? null : new ProportionFactors(
        FactorsOf(p.Head), FactorsOf(p.Neck), FactorsOf(p.Torso), FactorsOf(p.Arms), FactorsOf(p.Hands), FactorsOf(p.Legs),
        FactorsOf(p.Feet), p.Bones.Count == 0 ? null : p.Bones.ToDictionary(b => b.Key, b => FactorsOf(b.Value)!, StringComparer.Ordinal));

    internal static CharacterLook Resolve(AppearanceNames n, byte[]? current)
    {
        var look = Start(current);
        if (n.Preset is { } preset)
        {
            var pick = IsBlockKey(preset)
                ? CharacterCatalog.Presets.FirstOrDefault(p => p.IsMod && string.Equals($"{p.Mod}:{p.Block}", preset, StringComparison.OrdinalIgnoreCase))
                : CharacterCatalog.FindPreset(preset);
            if (pick is null) throw Unknown("preset", preset, CharacterCatalog.Presets.Select(p => (p.IsMod, p.IsMod ? $"{p.Mod}:{p.Block}" : p.DisplayName)));
            look = look.WithPreset(pick.Id);
        }
        if (n.Body is { } body)
        {
            look = look with
            {
                Body = body.Equals("female", StringComparison.OrdinalIgnoreCase) ? BodyType.Female
                    : body.Equals("male", StringComparison.OrdinalIgnoreCase) ? BodyType.Male
                    : throw new InvalidDataException($"Unknown body '{body}': use female or male."),
            };
        }
        if (n.Voice is { } voice) look = look with { Voice = (CharacterCatalog.FindVoice(voice) ?? throw Unknown("voice", voice, CharacterCatalog.Voices.Select(v => (false, v.DisplayName)))).Id };
        if (n.Hair is { } hair) look = look with { Hair = Style(LookItemKind.Hair, BodyPartSlot.Hair, "hairstyle", hair) };
        if (n.Beard is { } beard) look = look with { Beard = Style(LookItemKind.Beard, BodyPartSlot.Beard, "beard", beard) };
        if (n.HairColor is { } hairColor) look = look with { HairColor = Color(CharacterColorKind.Hair, "hair colour", hairColor) };
        if (n.BeardColor is { } beardColor) look = look with { BeardColor = Color(CharacterColorKind.Beard, "beard colour", beardColor) };
        if (n.Skin is { } skin) look = look with { Skin = Color(CharacterColorKind.Skin, "skin colour", skin) };
        if (n.EyeBrows is { } eyeBrows) look = look with { EyeBrows = Color(CharacterColorKind.EyeBrows, "eyebrow colour", eyeBrows) };
        if (n.Eyes is { } eyes) look = look with { Eyes = Color(CharacterColorKind.Eyes, "eye colour", eyes) };
        if (n.Parts is { Count: > 0 } parts)
        {
            var seen = new HashSet<BodyPartSlot>();
            foreach (var (slotName, partName) in parts)
            {
                if (!LookCatalogData.TryParsePartSlot(slotName, out var slot))
                    throw new InvalidDataException($"Unknown body part slot '{slotName}': use a BodyPartSlot name (such as Head, Chest, Hands, Feet).");
                if (slot is BodyPartSlot.Hair or BodyPartSlot.Beard)
                    throw new InvalidDataException($"Name the {(slot == BodyPartSlot.Hair ? "hairstyle with \"hair\"" : "beard with \"beard\"")}, not in \"parts\".");
                if (!seen.Add(slot))
                    throw new InvalidDataException($"Duplicate body part slot '{slot}'.");
                var item = LookItemRef.None;
                if (!partName.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    var part = CharacterCatalog.FindPartByName(slot, partName, allowHex: false);
                    if (part is null || (IsBlockKey(partName) && !string.Equals(part.BlockKey, partName, StringComparison.OrdinalIgnoreCase)))
                        throw UnknownPart(slot, partName);
                    item = part.Id;
                }
                look = look.WithPart(slot, item);
            }
        }
        return look;
    }

    // A qualified key must still refer to its provider when that mod is missing or its slot
    // changes. Display names such as "Chest: Male Elder" are still names.
    private static bool IsBlockKey(string name) =>
        name.IndexOf(':') is > 0 && !name.Any(char.IsWhiteSpace);

    // "None" (any case) is bald or no beard. Accepts game styles and registered mod Hair/Beard parts.
    private static LookItemRef Style(LookItemKind kind, BodyPartSlot slot, string what, string name) =>
        name.Equals("none", StringComparison.OrdinalIgnoreCase) ? LookItemRef.None
            : (CharacterCatalog.FindStyle(kind, name)?.Id ?? CharacterCatalog.FindPartByName(slot, name, allowHex: false)?.Id
               ?? throw Unknown(what, name,
                   (kind == LookItemKind.Hair ? CharacterCatalog.HairStyles : CharacterCatalog.Beards).Select(s => (s.IsMod, s.IsMod ? $"{s.Mod}:{s.Block}" : s.DisplayName))));

    private static CharacterColorRef Color(CharacterColorKind kind, string what, string name) =>
        (CharacterCatalog.FindColor(kind, name) ?? throw Unknown(what, name,
            CharacterCatalog.FindColorList(kind).Select(c => (c.IsMod, c.IsMod ? $"{c.Mod}:{c.Block}" : c.DisplayName)))).Id;

    // The error names the choices: the game's first few and every mod's (by block name), so a typo or a mod that isn't loaded shows.
    private static InvalidDataException Unknown(string what, string name, IEnumerable<(bool Mod, string Name)> choices)
    {
        var list = choices.ToList();
        var mods = list.Where(c => c.Mod).Select(c => c.Name).ToList();
        var game = list.Where(c => !c.Mod).Select(c => c.Name).ToList();
        var shown = game.Take(3).Concat(game.Count > 3 ? ["…"] : []).Concat(mods.Take(20)).Concat(mods.Count > 20 ? ["…"] : []);
        var hint = name.Contains(':') ? " A mod's block is named mod:block and needs that mod loaded on this server." : "";
        return new($"Unknown {what} '{name}': use a name from CharacterCatalog (the creator's list, as in \"Preset 07\", or a mod's " +
                   $"block, as in \"my-mod:tiefling\"). There are: {string.Join(", ", shown)}.{hint}");
    }

    private static InvalidDataException UnknownPart(BodyPartSlot slot, string name) =>
        new($"Unknown body part '{name}' for slot {slot}: use a block key, part name from CharacterCatalog, or \"none\".");
}
