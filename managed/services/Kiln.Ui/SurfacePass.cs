// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces in C# (0.2.0-dev.33.3): how a SceneSurface draws (SurfacePass), always with Kiln's stock
// pass (a mod's own surface program, render.surface_shader, is held: no public API names it yet).
using System.Numerics;

namespace Kiln;

/// <summary>How a <see cref="SceneSurface"/> draws (<see cref="Render.DrawSurface"/>): its tint, how it meets the scene's
/// depth and its texture coordinates. Immutable: a change is a new pass (<see cref="SurfaceDraw.Update"/>), and
/// <see cref="Render.OverrideSurface"/> edits it before Kiln hands it to the overlay. Since 0.2.0-dev.33.3.</summary>
/// <param name="Tint">Multiplies each texel, alpha included (<see cref="Color.White"/>: as captured).</param>
/// <param name="Depth">How the surface meets the scene (<see cref="WorldFaceDepth.Tested"/>: a part behind terrain, a wall
/// or a character is not drawn; a frame without the scene depth omits the surface).</param>
/// <param name="UvTransform">Texture coordinates: X, Y scale and Z, W offset (a corner's 0..1 position times the scale plus
/// the offset; (1, 1, 0, 0): the whole texture). Outside 0..1 the edge texels continue (clamped).</param>
/// <param name="DisplayName">A name for logs and tools; null or blank: "Surface pass".</param>
public sealed record SurfacePass(Color Tint, WorldFaceDepth Depth, Vector4 UvTransform, string DisplayName)
{
    private readonly string _displayName = NameOf(DisplayName);

    /// <summary>The whole texture as captured, tested against the scene's depth. Since 0.2.0-dev.33.3.</summary>
    public static SurfacePass Default { get; } = new(Color.White, WorldFaceDepth.Tested, new Vector4(1, 1, 0, 0), "Surface pass");

    /// <summary>The name given, or "Surface pass". Never null. Since 0.2.0-dev.33.3.</summary>
    public string DisplayName { get => _displayName; init => _displayName = NameOf(value); }

    /// <summary>Metres a part may lie behind the scene and still count as in front, 0..1000 (default 0.02: a surface on a
    /// wall stays visible). On rough stone the relief can hide part of a surface placed at the crosshair's point. About
    /// 0.15 clears that, and the surface then also paints over anything standing less than that far in front of it.
    /// Since 0.2.0-dev.33.3.</summary>
    public float DepthBias { get; init; } = 0.02f;

    /// <summary>Plus this share of the part's distance, 0..1 (default 0.001: 1 mm per metre). Since 0.2.0-dev.33.3.</summary>
    public float DepthBiasPerMetre { get; init; } = 0.001f;

    /// <summary>The drawing order among surfaces (higher later: on top), then the order of creation. Since 0.2.0-dev.33.3.</summary>
    public int Priority { get; init; }

    /// <summary>Kept but not drawn (no overlay frame is drawn for it). Since 0.2.0-dev.33.3.</summary>
    public bool Hidden { get; init; }

    /// <summary>An optional full-view <see cref="RenderTexture.CaptureWorldEvery"/> with read-back. Each new picture
    /// of the world estimates the brightness under this surface and dims its RGB tint, keeping its alpha. Share one
    /// small capture across surfaces. The caller owns it. Until a reading arrives, or if the capture ends, the original
    /// tint applies. See <see cref="SurfaceDraw.Brightness"/>. Since 1.0.</summary>
    public RenderTexture? LightFrom { get; init; }

    /// <summary>How bright white paint is under the <see cref="LightFrom"/> estimate, 1..16 (default 1). The estimate is the
    /// brightness of the scene's own pixels at the surface, so it holds the colour of the wall as well as its light: white on dark
    /// wood comes out as dark as the wood. A gain takes the wall's colour out again: about 1 / (the wall's own brightness in
    /// daylight), 2.2 for wood. Each colour of <see cref="Tint"/> is multiplied by gain and estimate and stays at most 1, so the
    /// picture never gets brighter than it was made. Used only while <see cref="LightFrom"/> is set. Since 1.0.</summary>
    public float LightGain { get; init; } = 1f;

    private static string NameOf(string? name) => string.IsNullOrWhiteSpace(name) ? "Surface pass" : name;

    internal void Validate(string param)
    {
        if (!Enum.IsDefined(Depth)) throw new ArgumentOutOfRangeException(param, Depth, "not a depth mode");
        if (!Finite(UvTransform.X) || !Finite(UvTransform.Y) || !Finite(UvTransform.Z) || !Finite(UvTransform.W))
            throw new ArgumentOutOfRangeException(param, UvTransform, "texture coordinates are finite, within 1e6");
        if (!InRange(DepthBias, 0, 1000)) throw new ArgumentOutOfRangeException(param, DepthBias, "DepthBias is 0..1000 m");
        if (!InRange(DepthBiasPerMetre, 0, 1)) throw new ArgumentOutOfRangeException(param, DepthBiasPerMetre, "DepthBiasPerMetre is 0..1");
        if (!InRange(LightGain, 1, 16)) throw new ArgumentOutOfRangeException(param, LightGain, "LightGain is 1..16");
    }

    private static bool Finite(float v) => float.IsFinite(v) && Math.Abs(v) <= 1e6f;
    private static bool InRange(float v, float lo, float hi) => float.IsFinite(v) && v >= lo && v <= hi;
}
