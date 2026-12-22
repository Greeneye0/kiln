// SPDX-License-Identifier: MIT
// Rings on the scene in C# (0.2.0-dev.33.27, native/core/abi/services/kiln_render.h "Rings"): Render.CreateRings,
// WorldRingBatch and WorldRing. A ring batch is a world face batch with other records (KILN_RENDER_FACES_RINGS), so the
// limits, the ends and the states are WorldFaceBatch's; see docs/kiln/render.md "Rings on the scene".
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>One ring of a <see cref="WorldRingBatch"/>: the line where a ball around <see cref="Center"/> meets what the game
/// drew. It lies on ground, slopes, walls and every bump, and also over characters and props inside the ball. 40 bytes, laid
/// out as kiln.render's KilnRenderRing. Since 0.2.0-dev.33.27.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct WorldRing : IEquatable<WorldRing>
{
    private readonly Vector3 _center;
    private readonly float _radius, _width, _fill;
    private readonly uint _reserved0, _reserved1, _reserved2;
    private readonly uint _rgba;

    /// <summary>A ring. Since 0.2.0-dev.33.27.</summary>
    /// <param name="center">The ball's centre, in metres relative to the batch's origin (within 65,536 m).</param>
    /// <param name="radius">The ball's radius in metres: above 0, up to 65,536.</param>
    /// <param name="color">The line's colour and alpha.</param>
    /// <param name="width">The line's width in screen pixels, 0..256; it stays the same near and far. 0: no line.</param>
    /// <param name="fill">The share of the alpha given to the surface inside the ball, 0..1. 0: only the line.</param>
    public WorldRing(Vector3 center, float radius, Color color, float width = 2f, float fill = 0f)
    {
        _center = center;
        _radius = radius;
        _width = width;
        _fill = fill;
        _rgba = color.Rgba;
    }

    /// <summary>The ball's centre, relative to the batch's origin. Since 0.2.0-dev.33.27.</summary>
    public Vector3 Center => _center;
    /// <summary>The ball's radius in metres. Since 0.2.0-dev.33.27.</summary>
    public float Radius => _radius;
    /// <summary>The line's width in screen pixels. Since 0.2.0-dev.33.27.</summary>
    public float Width => _width;
    /// <summary>The share of the alpha given to the surface inside the ball. Since 0.2.0-dev.33.27.</summary>
    public float Fill => _fill;
    /// <summary>The line's colour and alpha. Since 0.2.0-dev.33.27.</summary>
    public Color Color => Color.FromRgba(_rgba);

    internal bool Valid => Within(_center.X) && Within(_center.Y) && Within(_center.Z) && _radius is > 0 and <= 65536 &&
        _width is >= 0 and <= 256 && _fill is >= 0 and <= 1;
    private static bool Within(float v) => v is >= -65536 and <= 65536;

    /// <summary>Same centre, radius, width, fill and colour. Since 0.2.0-dev.33.27.</summary>
    public bool Equals(WorldRing other) => _center.Equals(other._center) && _radius.Equals(other._radius) && _width.Equals(other._width) &&
        _fill.Equals(other._fill) && _rgba == other._rgba;
    /// <summary>Same centre, radius, width, fill and colour. Since 0.2.0-dev.33.27.</summary>
    public override bool Equals(object? obj) => obj is WorldRing r && Equals(r);
    /// <summary>A hash of the values <see cref="Equals(WorldRing)"/> compares. Since 0.2.0-dev.33.27.</summary>
    public override int GetHashCode() => HashCode.Combine(_center, _radius, _width, _fill, _rgba);
    /// <summary>Equal values. Since 0.2.0-dev.33.27.</summary>
    public static bool operator ==(WorldRing a, WorldRing b) => a.Equals(b);
    /// <summary>Different values. Since 0.2.0-dev.33.27.</summary>
    public static bool operator !=(WorldRing a, WorldRing b) => !a.Equals(b);
    /// <summary>The centre, the radius, the width, the fill and the colour. Since 0.2.0-dev.33.27.</summary>
    public override string ToString() => FormattableString.Invariant($"WorldRing({_center}, {_radius} m, {_width} px, fill {_fill}, #{_rgba:X8})");
}

/// <summary>Where and how a <see cref="WorldRingBatch"/> draws. Changing them costs no copy of the rings
/// (<see cref="WorldRingBatch.SetOptions"/>). Since 0.2.0-dev.33.27.</summary>
public sealed record WorldRingOptions
{
    /// <summary>The world position the rings are relative to (metres, within 1e9 of 0). Since 0.2.0-dev.33.27.</summary>
    public WorldPosition Origin { get; init; }
    /// <summary>Kept but not drawn. Since 0.2.0-dev.33.27.</summary>
    public bool Hidden { get; init; }
    /// <summary>The frame budget's order (higher first) and the drawing order (higher on top), together with world faces.
    /// Since 0.2.0-dev.33.27.</summary>
    public int Priority { get; init; }

    internal WorldFaceOptions ToFaces() =>
        new() { Origin = Origin, Hidden = Hidden, Priority = Priority, Rings = true, DepthBias = 0, DepthBiasPerMetre = 0 };
}

/// <summary>A set of rings on the scene for a mod (since 0.2.0-dev.33.27), drawn by Kiln's overlay at every frame while it
/// lives, under Kiln's windows: brush outlines, reach and area marks that follow the ground. The overlay finds each pixel's
/// place in the world from the game's scene depth, so a ring needs one of the game's upscalers (DLSS or DLAA, FSR, ...): in a
/// frame without the depth nothing is drawn, <see cref="CanDraw"/> is false and <see cref="Detail"/> says why. Draw something
/// else then, a circle with <see cref="WorldDraw"/> for example. It is a <see cref="WorldFaceBatch"/> with rings for faces:
/// the same limits, states and ends (its mod's unload disposes it, and it ends with the client world it was made in), and it
/// also draws while a game menu covers the world unless <see cref="WorldRingOptions.Hidden"/>. Every member works on any
/// thread.</summary>
[ClientOnly]
public sealed class WorldRingBatch : IDisposable
{
    private readonly object _lock = new();
    private readonly WorldFaceBatch _faces;
    private WorldRingOptions _options;
    private IReadOnlyList<WorldRing> _rings;

    internal WorldRingBatch(WorldFaceBatch faces, WorldRingOptions options, ReadOnlySpan<WorldRing> rings)
    {
        _faces = faces;
        _options = options;
        _rings = Array.AsReadOnly(rings.ToArray());
    }

    /// <summary>The name given at creation, or "World rings". Never null. Since 0.2.0-dev.33.27.</summary>
    public string DisplayName => _faces.DisplayName;
    /// <summary>The options last taken (<see cref="SetOptions"/>). Never null. Since 0.2.0-dev.33.27.</summary>
    public WorldRingOptions Options { get { lock (_lock) return _options; } }
    /// <summary>The rings last taken (<see cref="SetRings"/>), or those given at creation: also after the batch ended, and for a
    /// batch that is Failed or Unavailable, which draws none of them. Never null. Since 0.2.0-dev.33.27.</summary>
    public IReadOnlyList<WorldRing> Rings { get { lock (_lock) return _rings; } }

    /// <summary>The current state, also after disposal. Since 0.2.0-dev.33.27.</summary>
    public WorldFaceBatchState State => _faces.State;
    /// <summary>Why the batch is in its state (None while live). Since 0.2.0-dev.33.27.</summary>
    public WorldFaceBatchReason Reason => _faces.Reason;
    /// <summary>The last <see cref="SetRings"/>' refusal (None: taken). Since 0.2.0-dev.33.27.</summary>
    public WorldFaceBatchReason LastRefusal => _faces.LastRefusal;
    /// <summary>Why it is not live, or why the last frame could not draw it (no scene depth, no pipeline for rings), in words;
    /// empty when nothing is wrong. Never null. Since 0.2.0-dev.33.27.</summary>
    public string Detail => _faces.Detail;
    /// <summary>What the last overlay frame did with it: NoDepth without the scene depth, Gpu where the game's graphics device
    /// could not make what rings need. Since 0.2.0-dev.33.27.</summary>
    public WorldFaceShown Shown => _faces.Shown;
    /// <summary>Rings drawn in the last overlay frame. Since 0.2.0-dev.33.27.</summary>
    public int Drawn => _faces.Drawn;
    /// <summary>The overlay frame (present count) that last drew some of it; 0 before the first. Since 0.2.0-dev.33.27.</summary>
    public ulong Frame => _faces.Frame;
    /// <summary>Nothing keeps it from drawing, as far as the last overlay frame shows: it is live, and that frame had a camera,
    /// the scene depth and what the rings need on the graphics device. False before its first frame. A hidden or empty batch, or
    /// one out of view, was not tried, and counts as able. Draw a stand-in while this is false. Since 0.2.0-dev.33.27.</summary>
    public bool CanDraw => _faces.State == WorldFaceBatchState.Live &&
        _faces.Shown is WorldFaceShown.All or WorldFaceShown.Budget or WorldFaceShown.Hidden or WorldFaceShown.Empty or WorldFaceShown.OutOfView;

    /// <summary>Replaces all of the batch's rings (an empty span empties it); the native side copies them. Returns None when
    /// taken, else why not (FaceLimit: the old rings stay; Released and the like: the batch is not live). Since 0.2.0-dev.33.27.</summary>
    /// <exception cref="ArgumentOutOfRangeException">More than <see cref="Render.MaxFacesPerBatch"/> rings.</exception>
    /// <exception cref="ArgumentException">A ring has a value that is out of its range or not finite.</exception>
    /// <exception cref="ObjectDisposedException">The batch was disposed.</exception>
    public WorldFaceBatchReason SetRings(ReadOnlySpan<WorldRing> rings)
    {
        Render.ValidateRings(rings);
        lock (_lock)
        {
            var refusal = _faces.SetFaces(MemoryMarshal.Cast<WorldRing, WorldFace>(rings));
            if (refusal == WorldFaceBatchReason.None) _rings = Array.AsReadOnly(rings.ToArray());
            return refusal;
        }
    }

    /// <summary>Replaces where and how the batch draws (moving or hiding it costs no copy of the rings). Returns None when
    /// taken, else why not (the batch is not live). Since 0.2.0-dev.33.27.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The origin is not finite or beyond 1e9 m.</exception>
    /// <exception cref="ObjectDisposedException">The batch was disposed.</exception>
    public WorldFaceBatchReason SetOptions(WorldRingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_lock)
        {
            var refusal = _faces.SetOptions(options.ToFaces());
            if (refusal == WorldFaceBatchReason.None) _options = options;
            return refusal;
        }
    }

    /// <summary>Ends the batch now. Idempotent; also called when the mod unloads. Since 0.2.0-dev.33.27.</summary>
    public void Dispose() => _faces.Dispose();
}

public static partial class Render
{
    /// <summary>Rings on the scene (<see cref="CreateRings"/>) work on this client: <see cref="FacesAvailable"/> and
    /// <see cref="FaceDepthAvailable"/>. A frame still has no scene depth while the game's anti-aliasing does not upscale:
    /// <see cref="WorldRingBatch.CanDraw"/> says whether a batch draws now. Since 0.2.0-dev.33.27.</summary>
    [AnyThread]
    public static bool RingsAvailable => FacesAvailable && FaceDepthAvailable;

    internal static void ValidateRings(ReadOnlySpan<WorldRing> rings)
    {
        ValidateFaceCount(rings.Length);
        foreach (ref readonly var r in rings)
            if (!r.Valid)
                throw new ArgumentException("a ring's centre lies within 65,536 m of the origin, its radius is above 0 and up to 65,536 m, its width 0..256 pixels and its fill 0..1",
                    nameof(rings));
    }

    /// <summary>A batch of rings on the scene for the calling mod (since 0.2.0-dev.33.27), drawn at every frame until it is
    /// disposed. Never null: where world faces do not work it is Unavailable, past a limit (a ring counts as a face, see
    /// <see cref="CreateFaces"/>) Failed, and <see cref="WorldRingBatch.Detail"/> says why. A late call (your mod has unloaded: its
    /// own thread, a timer or an await that resumes after the unload) gets a batch that has already Ended, with the reason
    /// OwnerUnloaded (its Detail "the mod has unloaded"), and that Kiln does not keep (since 1.0). A ring costs graphics time for every
    /// pixel its ball covers on the screen, whatever its line: a few big ones, or many small ones, but not hundreds of big ones
    /// over each other. Any thread.</summary>
    /// <param name="rings">The rings (0..131,072), copied.</param>
    /// <param name="options">Where and how it draws; null: at the world's origin.</param>
    /// <param name="displayName">A name for logs and tools; null: "World rings".</param>
    /// <exception cref="ArgumentOutOfRangeException">Too many rings, or the origin out of its range.</exception>
    /// <exception cref="ArgumentException">A ring has a value that is out of its range or not finite.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
    [AnyThread]
    public static WorldRingBatch CreateRings(ReadOnlySpan<WorldRing> rings, WorldRingOptions? options = null, string? displayName = null)
    {
        ValidateRings(rings);
        options ??= new WorldRingOptions();
        var name = string.IsNullOrWhiteSpace(displayName) ? "World rings" : displayName;
        return new WorldRingBatch(CreateFaces("Render.CreateRings", MemoryMarshal.Cast<WorldRing, WorldFace>(rings), options.ToFaces(), name),
            options, rings);
    }
}
