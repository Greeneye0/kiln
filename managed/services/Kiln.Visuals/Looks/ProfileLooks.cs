// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Kiln;

// Reads a typed server character appearance for Kiln.Saves' profile codec:
// "appearance": {"set": {"preset": "Preset 07", "skin": "Skin 03", "hair": "Pony Bun"}}.
// Names are CharacterCatalog's (FindPreset, FindColor, FindVoice, FindStyle): the game's ("Preset 07") and the mods'
// blocks ("my-mod:tiefling", or the block name alone; char-3-looks). The preset applies first, as the creator's preset tile
// does, then each named part. The game's 38 bytes keep the game's own looks; a mod's look named goes into Kiln's look
// overlay (as Appearance.Set splits a look), written into the character's carried data after the profile's mod data. Only the
// named parts change in the overlay (a preset names them all): a game look named there clears the overlay's field.
// The body shape (char-1b-body): "appearance": {"set": {"shape": {"height": 1.2}}} saves BodyShape factors into the carried
// overlay after the named looks (CommitShape, a fresh read of the overlay), and a captured profile carries the shape.
internal sealed class ProfileLooks : IServerCharacterLooks
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Register a private bridge across the service dependency.")]
    internal static void Register() => ServerCharacterCodec.Looks = new ProfileLooks();

    /// <summary>Test seams: the character's carried overlay (Kiln's "kiln-looks" owner).</summary>
    internal static Func<CharacterKey, LookOverlayValue?> LoadOverlay = static k => LiveAppearanceHost.Instance.LoadOverlay(k);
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
        return o.IsEmpty ? null : o;
    }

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
            ? new ShapeFactors(s.Height, s.Width, s.Labels, s.Colliders, s.Step, s.Camera)
            : null;

    internal static BodyShape ShapeOf(ShapeFactors f) => new()
    {
        Height = f.Height, Width = f.Width, Labels = f.Labels, Colliders = f.Colliders, Step = f.Step, Camera = f.Camera,
    };

    internal static CharacterLook Resolve(AppearanceNames n, byte[]? current)
    {
        var look = Start(current);
        if (n.Preset is { } preset) look = look.WithPreset((CharacterCatalog.FindPreset(preset) ?? throw Unknown("preset", preset, CharacterCatalog.Presets.Select(p => (p.IsMod, p.IsMod ? $"{p.Mod}:{p.Block}" : p.DisplayName)))).Id);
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
        if (n.Hair is { } hair) look = look with { Hair = Style(LookItemKind.Hair, "hairstyle", hair) };
        if (n.Beard is { } beard) look = look with { Beard = Style(LookItemKind.Beard, "beard", beard) };
        if (n.HairColor is { } hairColor) look = look with { HairColor = Color(CharacterColorKind.Hair, "hair colour", hairColor) };
        if (n.BeardColor is { } beardColor) look = look with { BeardColor = Color(CharacterColorKind.Beard, "beard colour", beardColor) };
        if (n.Skin is { } skin) look = look with { Skin = Color(CharacterColorKind.Skin, "skin colour", skin) };
        if (n.EyeBrows is { } eyeBrows) look = look with { EyeBrows = Color(CharacterColorKind.EyeBrows, "eyebrow colour", eyeBrows) };
        if (n.Eyes is { } eyes) look = look with { Eyes = Color(CharacterColorKind.Eyes, "eye colour", eyes) };
        return look;
    }

    // "None" (any case) is bald or no beard.
    private static LookItemRef Style(LookItemKind kind, string what, string name) =>
        name.Equals("none", StringComparison.OrdinalIgnoreCase) ? LookItemRef.None
            : (CharacterCatalog.FindStyle(kind, name) ?? throw Unknown(what, name,
                (kind == LookItemKind.Hair ? CharacterCatalog.HairStyles : CharacterCatalog.Beards).Select(s => (s.IsMod, s.IsMod ? $"{s.Mod}:{s.Block}" : s.DisplayName)))).Id;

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
}
