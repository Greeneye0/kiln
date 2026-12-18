// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Kiln;

// Reads a typed server character appearance for Kiln.Saves' profile codec:
// "appearance": {"set": {"preset": "Preset 07", "skin": "Skin 03", "hair": "Pony Bun"}}.
// Names are CharacterCatalog's (FindPreset, FindColor, FindVoice, FindStyle). The preset applies first, as the creator's
// preset tile does, then each named part. The result is the game's 38 bytes, so only the game's own looks can be named
// here; a mod's look travels in the look overlay (Appearance.Set), which profiles don't carry yet.
internal sealed class ProfileLooks : IServerCharacterLooks
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Register a private bridge across the service dependency.")]
    internal static void Register() => ServerCharacterCodec.Looks = new ProfileLooks();

    public void Validate(AppearanceNames names) => _ = Resolve(names, null);

    public byte[] Apply(AppearanceNames names, byte[] current) => Resolve(names, current).Encode();

    internal static CharacterLook Resolve(AppearanceNames n, byte[]? current)
    {
        var look = current is { Length: CharacterLook.PackedSize or CharacterLook.OldPackedSize }
            ? CharacterLook.Decode(current)
            : new CharacterLook { NewProportions = true };
        if (n.Preset is { } preset) look = look.WithPreset((CharacterCatalog.FindPreset(preset) ?? throw Unknown("preset", preset)).Id);
        if (n.Body is { } body)
        {
            look = look with
            {
                Body = body.Equals("female", StringComparison.OrdinalIgnoreCase) ? BodyType.Female
                    : body.Equals("male", StringComparison.OrdinalIgnoreCase) ? BodyType.Male
                    : throw new InvalidDataException($"Unknown body '{body}': use female or male."),
            };
        }
        if (n.Voice is { } voice) look = look with { Voice = (CharacterCatalog.FindVoice(voice) ?? throw Unknown("voice", voice)).Id };
        if (n.Hair is { } hair) look = look with { Hair = Style(LookItemKind.Hair, "hairstyle", hair) };
        if (n.Beard is { } beard) look = look with { Beard = Style(LookItemKind.Beard, "beard", beard) };
        if (n.HairColor is { } hairColor) look = look with { HairColor = Color(CharacterColorKind.Hair, "hair colour", hairColor) };
        if (n.BeardColor is { } beardColor) look = look with { BeardColor = Color(CharacterColorKind.Hair, "beard colour", beardColor) };
        if (n.Skin is { } skin) look = look with { Skin = Color(CharacterColorKind.Skin, "skin colour", skin) };
        if (n.EyeBrows is { } eyeBrows) look = look with { EyeBrows = Color(CharacterColorKind.EyeBrows, "eyebrow colour", eyeBrows) };
        if (n.Eyes is { } eyes) look = look with { Eyes = Color(CharacterColorKind.Eyes, "eye colour", eyes) };
        return look;
    }

    // "None" (any case) is bald or no beard.
    private static LookItemRef Style(LookItemKind kind, string what, string name) =>
        name.Equals("none", StringComparison.OrdinalIgnoreCase) ? LookItemRef.None
            : (CharacterCatalog.FindStyle(kind, name) ?? throw Unknown(what, name)).Id;

    private static CharacterColorRef Color(CharacterColorKind kind, string what, string name) =>
        (CharacterCatalog.FindColor(kind, name) ?? throw Unknown(what, name)).Id;

    private static InvalidDataException Unknown(string what, string name) =>
        new($"Unknown {what} '{name}': use a name from CharacterCatalog (the creator's list, as in \"Preset 07\").");
}
