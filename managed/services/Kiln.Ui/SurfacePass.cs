// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces in C# (0.2.0-dev.33): how a SceneSurface draws (SurfacePass) and the typed reference to an
// authored surface program (SurfaceShaderRef; render.surface_shader is held in this build: a pass with one is refused).
using System.Numerics;

namespace Kiln;

/// <summary>How a <see cref="SceneSurface"/> draws (<see cref="Render.DrawSurface"/>): its tint, how it meets the scene's
/// depth and its texture coordinates. Immutable: a change is a new pass (<see cref="SurfaceDraw.SetPass"/>), and
/// <see cref="Render.OverrideSurface"/> edits it before Kiln hands it to the overlay. Since 0.2.0-dev.33.</summary>
/// <param name="Tint">Multiplies each texel, alpha included (<see cref="Color.White"/>: as captured).</param>
/// <param name="Depth">How the surface meets the scene (<see cref="WorldFaceDepth.Tested"/>: a part behind terrain, a wall
/// or a character is not drawn; a frame without the scene depth omits the surface).</param>
/// <param name="UvTransform">Texture coordinates: X, Y scale and Z, W offset (a corner's 0..1 position times the scale plus
/// the offset; (1, 1, 0, 0): the whole texture). Outside 0..1 the edge texels continue (clamped).</param>
/// <param name="DisplayName">A name for logs and tools; null or blank: "Surface pass".</param>
public sealed record SurfacePass(Color Tint, WorldFaceDepth Depth, Vector4 UvTransform, string DisplayName)
{
    private readonly string _displayName = NameOf(DisplayName);

    /// <summary>The whole texture as captured, tested against the scene's depth. Since 0.2.0-dev.33.</summary>
    public static SurfacePass Default { get; } = new(Color.White, WorldFaceDepth.Tested, new Vector4(1, 1, 0, 0), "Surface pass");

    /// <summary>The name given, or "Surface pass". Never null. Since 0.2.0-dev.33.</summary>
    public string DisplayName { get => _displayName; init => _displayName = NameOf(value); }

    /// <summary>An authored surface program instead of Kiln's stock pass; null (the default) keeps the stock pass.
    /// render.surface_shader is held in this build: <see cref="Render.DrawSurface"/> refuses a pass with a shader
    /// (<see cref="KilnUnavailableException"/>), and an override that sets one is not applied. Since 0.2.0-dev.33.</summary>
    public SurfaceShaderRef? Shader { get; init; }

    /// <summary>Metres a part may lie behind the scene and still count as in front, 0..1000 (default 0.02: a surface on a
    /// wall stays visible). Since 0.2.0-dev.33.</summary>
    public float DepthBias { get; init; } = 0.02f;

    /// <summary>Plus this share of the part's distance, 0..1 (default 0.001: 1 mm per metre). Since 0.2.0-dev.33.</summary>
    public float DepthBiasPerMetre { get; init; } = 0.001f;

    /// <summary>The drawing order among surfaces (higher later: on top), then the order of creation. Since 0.2.0-dev.33.</summary>
    public int Priority { get; init; }

    /// <summary>Kept but not drawn (no overlay frame is drawn for it). Since 0.2.0-dev.33.</summary>
    public bool Hidden { get; init; }

    private static string NameOf(string? name) => string.IsNullOrWhiteSpace(name) ? "Surface pass" : name;

    internal void Validate(string param)
    {
        if (!Enum.IsDefined(Depth)) throw new ArgumentOutOfRangeException(param, Depth, "not a depth mode");
        if (!Finite(UvTransform.X) || !Finite(UvTransform.Y) || !Finite(UvTransform.Z) || !Finite(UvTransform.W))
            throw new ArgumentOutOfRangeException(param, UvTransform, "texture coordinates are finite, within 1e6");
        if (!InRange(DepthBias, 0, 1000)) throw new ArgumentOutOfRangeException(param, DepthBias, "DepthBias is 0..1000 m");
        if (!InRange(DepthBiasPerMetre, 0, 1)) throw new ArgumentOutOfRangeException(param, DepthBiasPerMetre, "DepthBiasPerMetre is 0..1");
    }

    private static bool Finite(float v) => float.IsFinite(v) && Math.Abs(v) <= 1e6f;
    private static bool InRange(float v, float lo, float hi) => float.IsFinite(v) && v >= lo && v <= hi;
}

/// <summary>A typed reference to an authored surface program in the calling mod's cooked assets
/// (<see cref="SurfacePass.Shader"/>). render.surface_shader is held in 0.2.0-dev.33: Kiln does not yet bind authored
/// surface programs (their inputs and draw ABI are not validated), so a pass with one is refused where it is drawn. The
/// reference itself only names the asset and the mod that asked for it. Since 0.2.0-dev.33.</summary>
public readonly struct SurfaceShaderRef : IEquatable<SurfaceShaderRef>
{
    private readonly string? _key;

    private SurfaceShaderRef(string key, ulong owner)
    {
        _key = key;
        Owner = owner;
    }

    /// <summary>The asset key of the calling mod's surface program. Since 0.2.0-dev.33.</summary>
    /// <param name="key">The cooked asset's key in the calling mod (not blank, no control characters).</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> is null, blank or has a control character.</exception>
    public static SurfaceShaderRef FromAsset(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Any(char.IsControl)) throw new ArgumentException("an asset key has no control characters", nameof(key));
        return new SurfaceShaderRef(key, UiModCalls.OwnerId(UiModCalls.Caller));
    }

    /// <summary>The asset key; empty for the default value. Never null. Since 0.2.0-dev.33.</summary>
    public string Key => _key ?? "";

    /// <summary>"Surface shader KEY", or "No surface shader" for the default value. Never null. Since 0.2.0-dev.33.</summary>
    public string DisplayName => _key is null ? "No surface shader" : $"Surface shader {_key}";

    /// <summary>The native owner of the mod that made it (0: Kiln's own, or the default value).</summary>
    internal ulong Owner { get; }

    /// <summary>Same key from the same mod. Since 0.2.0-dev.33.</summary>
    public bool Equals(SurfaceShaderRef other) => Key == other.Key && Owner == other.Owner;
    /// <summary>Same key from the same mod. Since 0.2.0-dev.33.</summary>
    public override bool Equals(object? obj) => obj is SurfaceShaderRef o && Equals(o);
    /// <summary>A hash of the key and the mod. Since 0.2.0-dev.33.</summary>
    public override int GetHashCode() => HashCode.Combine(Key, Owner);
    /// <summary>Same key from the same mod. Since 0.2.0-dev.33.</summary>
    public static bool operator ==(SurfaceShaderRef a, SurfaceShaderRef b) => a.Equals(b);
    /// <summary>Not the same key from the same mod. Since 0.2.0-dev.33.</summary>
    public static bool operator !=(SurfaceShaderRef a, SurfaceShaderRef b) => !a.Equals(b);
    /// <summary><see cref="DisplayName"/>. Since 0.2.0-dev.33.</summary>
    public override string ToString() => DisplayName;
}
