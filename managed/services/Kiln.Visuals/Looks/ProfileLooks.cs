// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Kiln;

// Reads a typed server character appearance for Kiln.Saves' profile codec:
// "appearance": {"set": {"preset": "Preset 07", "skin": "Skin 03", "hair": "Pony Bun", "parts": {"chest": "my-mod:elder-chest"}}}.
// Names are CharacterCatalog's (FindPreset, FindColor, FindVoice, FindStyle, FindPart). The preset applies first, as the
// creator's preset tile does, then each named field and body part. The 38 creator bytes stay vanilla-valid (players without
// Kiln see the game's base look); mod styles and custom body parts go into Kiln's carried look overlay on commit.
internal sealed class ProfileLooks : IServerCharacterLooks
{
    internal static Action<CharacterKey, LookOverlayValue?> SaveOverlay = LiveAppearanceHost.Instance.SaveOverlay;

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Register a private bridge across the service dependency.")]
    internal static void Register() => ServerCharacterCodec.Looks = new ProfileLooks();

    public void Validate(AppearanceNames names) => _ = Resolve(names, null);

    public byte[] Apply(AppearanceNames names, byte[] current) => ResolveAndSplit(names, current).Game.Encode();

    public (byte[] Bytes, Action? Commit) Apply(CharacterKey key, AppearanceNames names, byte[] current)
    {
        var (game, overlay) = ResolveAndSplit(names, current);
        var stored = overlay.IsEmpty ? null : overlay.Copy();
        Action? commit = key.IsNone ? null : () => SaveOverlay(key, stored);
        return (game.Encode(), commit);
    }

    public Action? ClearOverlay(CharacterKey key) => key.IsNone ? null : () => SaveOverlay(key, null);

    internal static (CharacterLook Game, LookOverlayValue Overlay) ResolveAndSplit(AppearanceNames n, byte[]? current)
    {
        var baseLook = current is { Length: CharacterLook.PackedSize or CharacterLook.OldPackedSize }
            ? CharacterLook.Decode(current)
            : new CharacterLook { NewProportions = true };
        return AppearanceRuntime.Split(Resolve(n, current), baseLook);
    }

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
        if (n.Hair is { } hair) look = look with { Hair = Style(LookItemKind.Hair, BodyPartSlot.Hair, "hairstyle", hair) };
        if (n.Beard is { } beard) look = look with { Beard = Style(LookItemKind.Beard, BodyPartSlot.Beard, "beard", beard) };
        if (n.HairColor is { } hairColor) look = look with { HairColor = Color(CharacterColorKind.Hair, "hair colour", hairColor) };
        if (n.BeardColor is { } beardColor) look = look with { BeardColor = Color(CharacterColorKind.Hair, "beard colour", beardColor) };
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
                if (!seen.Add(slot))
                    throw new InvalidDataException($"Duplicate body part slot '{slot}'.");
                var item = partName.Equals("none", StringComparison.OrdinalIgnoreCase)
                    ? LookItemRef.None
                    : (CharacterCatalog.FindPartByName(slot, partName, allowHex: false) ?? throw UnknownPart(slot, partName)).Id;
                look = look.WithPart(slot, item);
            }
        }
        return look;
    }

    // "None" (any case) is bald or no beard. Accepts game styles and registered mod Hair/Beard parts.
    private static LookItemRef Style(LookItemKind kind, BodyPartSlot slot, string what, string name) =>
        name.Equals("none", StringComparison.OrdinalIgnoreCase) ? LookItemRef.None
            : CharacterCatalog.FindStyle(kind, name)?.Id
              ?? CharacterCatalog.FindPartByName(slot, name, allowHex: false)?.Id
              ?? throw Unknown(what, name);

    private static CharacterColorRef Color(CharacterColorKind kind, string what, string name) =>
        (CharacterCatalog.FindColor(kind, name) ?? throw Unknown(what, name)).Id;

    private static InvalidDataException Unknown(string what, string name) =>
        new($"Unknown {what} '{name}': use a name from CharacterCatalog (the creator's list, as in \"Preset 07\").");

    private static InvalidDataException UnknownPart(BodyPartSlot slot, string name) =>
        new($"Unknown body part '{name}' for slot {slot}: use a block key, part name from CharacterCatalog, or \"none\".");
}
