// SPDX-License-Identifier: MIT
// Public value types for whole-character overlays (Kiln.Visuals, since 1.0).
namespace Kiln;

/// <summary>How an overlay's image comes in as its strength rises.</summary>
public enum OverlayGrowth
{
    /// <summary>The image's alpha is the order it fills in: high alpha shows first, low alpha last, alpha 0 never. One
    /// image covers "lightly bloodied" to "drenched".</summary>
    Spread = 0,

    /// <summary>The whole image fades in evenly.</summary>
    Fade = 1,
}

/// <summary>
/// One layer of a whole-character overlay (<see cref="Visuals.SetOverlay"/>): a mod's image over everything a character
/// wears and holds, such as blood, mud, ash or snow. It is projected onto the character's bind pose, so it runs across
/// body and armour and moves with them. Since 1.0.
/// </summary>
public sealed record OverlayLayer
{
    /// <summary>A PNG in the mod's folder (<c>overlays/blood.png</c>), up to 16384 x 16384 (tested up to 4096 x 4096;
    /// larger images warn once); 512 or 1024, tileable, is plenty. Every player needs the mod to see it. Null: the plain
    /// <see cref="Color"/>, which always grows as <see cref="OverlayGrowth.Fade"/>.</summary>
    public string? Texture { get; init; }

    /// <summary>Tells this mod's layers apart on one character: setting a layer replaces this mod's layer with the same
    /// key.</summary>
    public string Key { get; init; } = "";

    /// <summary>0 to 1: how far the layer has come in.</summary>
    public float Strength { get; init; } = 1f;

    /// <summary>Seconds to get to <see cref="Strength"/> from the strength shown now (from 0 for a new layer).</summary>
    public float FadeTime { get; init; }

    /// <summary>How the image comes in as the strength rises.</summary>
    public OverlayGrowth Growth { get; init; }

    /// <summary>For <see cref="OverlayGrowth.Spread"/>: how wide the edge of the filled part is, 0 to 1.</summary>
    public float Softness { get; init; } = 0.15f;

    /// <summary>How many metres of the character one image covers.</summary>
    public float TileSize { get; init; } = 1f;

    /// <summary>A tint over the image. Its alpha is ignored.</summary>
    public Color Color { get; init; } = Color.White;

    /// <summary>0 to 1: the most the layer ever hides.</summary>
    public float Opacity { get; init; } = 1f;

    /// <summary>0 stains what is under it, 1 paints over it.</summary>
    public float Cover { get; init; } = 1f;

    /// <summary>0 mirror to 1 matt; null keeps the surface's own.</summary>
    public float? Roughness { get; init; }

    /// <summary>A layer with a higher priority is on top, across all mods.</summary>
    public int Priority { get; init; }

    // Wire limits: one record names them with 16-bit lengths, and duration is a uint32 of milliseconds.
    internal const int MaxKeyBytes = 256;
    internal const int MaxPathBytes = 1024;
    internal const float TestedMaxFadeSeconds = 86400f;
    internal const float MaxFadeSeconds = 4_294_967f;  // fits uint32 milliseconds (4,294,967,000 <= uint.MaxValue)

    internal static void Validate(OverlayLayer layer, string api)
    {
        static bool Unit(float v) => float.IsFinite(v) && v >= 0f && v <= 1f;
        ArgumentNullException.ThrowIfNull(layer);
        Exception Bad(string member, object? value, string what) =>
            new ArgumentOutOfRangeException(nameof(layer), value, $"{api}: {member} must be {what}");
        ValidateKey(layer.Key, api, nameof(layer));
        if (layer.Texture is { } path && (path.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(path) > MaxPathBytes))
            throw new ArgumentException($"{api}: Texture must be a path of 1 to {MaxPathBytes} bytes, or null", nameof(layer));
        if (!Unit(layer.Strength)) throw Bad(nameof(Strength), layer.Strength, "in [0, 1]");
        if (!float.IsFinite(layer.FadeTime) || layer.FadeTime < 0f || layer.FadeTime > MaxFadeSeconds)
            throw Bad(nameof(FadeTime), layer.FadeTime, $"0 to {MaxFadeSeconds} seconds");
        if (layer.Growth is not (OverlayGrowth.Spread or OverlayGrowth.Fade)) throw Bad(nameof(Growth), layer.Growth, "Spread or Fade");
        if (!Unit(layer.Softness)) throw Bad(nameof(Softness), layer.Softness, "in [0, 1]");
        if (!float.IsFinite(layer.TileSize) || layer.TileSize <= 0f) throw Bad(nameof(TileSize), layer.TileSize, "above 0");
        if (!Unit(layer.Opacity)) throw Bad(nameof(Opacity), layer.Opacity, "in [0, 1]");
        if (!Unit(layer.Cover)) throw Bad(nameof(Cover), layer.Cover, "in [0, 1]");
        if (layer.Roughness is { } r && !Unit(r)) throw Bad(nameof(Roughness), r, "in [0, 1] or null");
    }

    internal static void ValidateKey(string key, string api, string parameter)
    {
        ArgumentNullException.ThrowIfNull(key, parameter);
        if (System.Text.Encoding.UTF8.GetByteCount(key) > MaxKeyBytes)
            throw new ArgumentException($"{api}: Key must be at most {MaxKeyBytes} bytes", parameter);
    }
}

/// <summary>One overlay layer a character has now (<see cref="Visuals.OverlayOf"/>, <see cref="Visuals.OverlaysOf"/>).
/// Since 1.0.</summary>
public sealed record OverlayState
{
    /// <summary>The id of the mod that set it.</summary>
    public string Mod { get; init; } = "";

    /// <summary>The mod whose code reads set it, on a joined client too: this is the layer <see cref="Visuals.OverlayOf"/>
    /// answers for its key. False outside mod code.</summary>
    public bool Mine { get; init; }

    /// <summary>The layer's <see cref="OverlayLayer.Key"/>.</summary>
    public string Key { get; init; } = "";

    /// <summary>Whose and which, for a player or an admin: "&lt;mod's name&gt;: &lt;key&gt;" ("Blood and Mud: blood"), the
    /// mod's id when this side does not know its name, "overlay" for a layer without a key. Never null or empty.</summary>
    public string DisplayName => $"{NamedCodeInfo.HolderOf(Mod)}: {(string.IsNullOrEmpty(Key) ? "overlay" : Key)}";

    /// <summary>The layer as it was set. While it is being cleared: with <see cref="OverlayLayer.Strength"/> 0 and the
    /// clear's fade time.</summary>
    public OverlayLayer Layer { get; init; } = new();

    /// <summary>The strength shown now, 0 to 1.</summary>
    public float CurrentStrength { get; init; }

    /// <summary>Seconds until the strength stops changing; 0 when it has.</summary>
    public float FadeRemaining { get; init; }
}
