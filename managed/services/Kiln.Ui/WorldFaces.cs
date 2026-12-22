// SPDX-License-Identifier: MIT
// kiln.render v7's world faces in C# (0.2.0-dev.32.16, native/core/abi/services/kiln_render.h): Render.CreateFaces,
// WorldFaceBatch and WorldFace. Translucent four-sided faces in the world (voxel sides, building previews, area marks),
// drawn by Kiln's overlay at every frame and tested against the game's scene depth. Faces tested against the scene's depth
// follow GreeneyeDS' Town Portals (MIT, town-portals-enshrouded); see docs/kiln/render.md "World faces".
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A side of an axis-aligned cell, for <see cref="WorldFace.CellSide"/> (x east, y up, z north). Since 0.2.0-dev.32.16.</summary>
public enum WorldCellSide
{
    /// <summary>The side facing west (-x). Since 0.2.0-dev.32.16.</summary>
    West = 0,
    /// <summary>The side facing east (+x). Since 0.2.0-dev.32.16.</summary>
    East = 1,
    /// <summary>The bottom (-y). Since 0.2.0-dev.32.16.</summary>
    Down = 2,
    /// <summary>The top (+y). Since 0.2.0-dev.32.16.</summary>
    Up = 3,
    /// <summary>The side facing south (-z). Since 0.2.0-dev.32.16.</summary>
    South = 4,
    /// <summary>The side facing north (+z). Since 0.2.0-dev.32.16.</summary>
    North = 5,
}

/// <summary>One flat four-sided face of a <see cref="WorldFaceBatch"/>: the parallelogram <c>Corner + a * EdgeU + b * EdgeV</c>
/// for a and b in 0..1, in metres relative to the batch's origin (<see cref="WorldFaceOptions.Origin"/>), with its own
/// colour and alpha. Its front is the side <c>cross(EdgeU, EdgeV)</c> points to (what <see cref="WorldFaceOptions.CullBackFaces"/>
/// keeps). 40 bytes, laid out as kiln.render's KilnRenderFace. Since 0.2.0-dev.32.16.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct WorldFace : IEquatable<WorldFace>
{
    private readonly Vector3 _corner, _edgeU, _edgeV;
    private readonly uint _rgba;

    /// <summary>A face from a corner and two edges (metres, relative to the batch's origin). Since 0.2.0-dev.32.16.</summary>
    public WorldFace(Vector3 corner, Vector3 edgeU, Vector3 edgeV, Color color)
    {
        _corner = corner;
        _edgeU = edgeU;
        _edgeV = edgeV;
        _rgba = color.Rgba;
    }

    /// <summary>The corner the edges start from (metres from the batch's origin). Since 0.2.0-dev.32.16.</summary>
    public Vector3 Corner => _corner;
    /// <summary>The first edge (metres). Since 0.2.0-dev.32.16.</summary>
    public Vector3 EdgeU => _edgeU;
    /// <summary>The second edge (metres). Since 0.2.0-dev.32.16.</summary>
    public Vector3 EdgeV => _edgeV;
    /// <summary>The face's colour and alpha. Since 0.2.0-dev.32.16.</summary>
    public Color Color => Color.FromRgba(_rgba);

    /// <summary>The <paramref name="side"/> of the cube from <paramref name="min"/> to <paramref name="min"/> +
    /// <paramref name="size"/> on each axis (metres from the batch's origin), its front facing out of the cube: one voxel's
    /// side with the cell size the mod uses. Since 0.2.0-dev.32.16.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is not a positive finite number, or
    /// <paramref name="side"/> is not a side.</exception>
    public static WorldFace CellSide(Vector3 min, float size, WorldCellSide side, Color color)
    {
        if (!float.IsFinite(size) || size <= 0) throw new ArgumentOutOfRangeException(nameof(size), size, "a cell's size is a positive number of metres");
        Vector3 x = new(size, 0, 0), y = new(0, size, 0), z = new(0, 0, size);
        return side switch
        {
            WorldCellSide.West => new(min, z, y, color),
            WorldCellSide.East => new(min + x, y, z, color),
            WorldCellSide.Down => new(min, x, z, color),
            WorldCellSide.Up => new(min + y, z, x, color),
            WorldCellSide.South => new(min, y, x, color),
            WorldCellSide.North => new(min + z, x, y, color),
            _ => throw new ArgumentOutOfRangeException(nameof(side), side, "not a side of a cell"),
        };
    }

    /// <summary>Same corner, edges and colour. Since 0.2.0-dev.32.16.</summary>
    public bool Equals(WorldFace other) =>
        _corner.Equals(other._corner) && _edgeU.Equals(other._edgeU) && _edgeV.Equals(other._edgeV) && _rgba == other._rgba;
    /// <summary>Same corner, edges and colour. Since 0.2.0-dev.32.16.</summary>
    public override bool Equals(object? obj) => obj is WorldFace f && Equals(f);
    /// <summary>A hash of the corner, edges and colour. Since 0.2.0-dev.32.16.</summary>
    public override int GetHashCode() => HashCode.Combine(_corner, _edgeU, _edgeV, _rgba);
    /// <summary>Same corner, edges and colour. Since 0.2.0-dev.32.16.</summary>
    public static bool operator ==(WorldFace a, WorldFace b) => a.Equals(b);
    /// <summary>Not the same corner, edges or colour. Since 0.2.0-dev.32.16.</summary>
    public static bool operator !=(WorldFace a, WorldFace b) => !a.Equals(b);
    /// <summary>The corner, the edges and the colour. Since 0.2.0-dev.32.16.</summary>
    public override string ToString() => $"WorldFace({_corner}, {_edgeU}, {_edgeV}, #{_rgba:X8})";
}

/// <summary>How a <see cref="WorldFaceBatch"/> meets the game's scene (<see cref="WorldFaceOptions.Depth"/>). Since 0.2.0-dev.32.16.</summary>
public enum WorldFaceDepth
{
    /// <summary>Tested against the scene depth: a face behind terrain, a wall or a character is hidden (or dimmed:
    /// <see cref="WorldFaceOptions.OccludedAlpha"/>). In a frame without the scene depth the batch is not drawn. Since 0.2.0-dev.32.16.</summary>
    Tested = 0,
    /// <summary>Tested when the frame has the scene depth, else drawn over the picture untested. Since 0.2.0-dev.32.16.</summary>
    TestedOrPlain = 1,
    /// <summary>Never tested: drawn over the picture like <see cref="RenderDraw"/>'s shapes. Since 0.2.0-dev.32.16.</summary>
    Plain = 2,
}

/// <summary>A <see cref="WorldFaceBatch"/>'s state. Since 0.2.0-dev.32.16.</summary>
public enum WorldFaceBatchState
{
    /// <summary>Drawn at each of Kiln's overlay frames (<see cref="WorldFaceBatch.Shown"/> says what the last one did). Since 0.2.0-dev.32.16.</summary>
    Live = 0,
    /// <summary>Terminal: disposed, its mod unloaded, or the world changed. Since 0.2.0-dev.32.16.</summary>
    Ended = 1,
    /// <summary>Terminal: refused at creation (a limit). Since 0.2.0-dev.32.16.</summary>
    Failed = 2,
    /// <summary>No world faces here (a dedicated server, Kiln's overlay off, an older Kiln). Since 0.2.0-dev.32.16.</summary>
    Unavailable = 3,
}

/// <summary>Why a <see cref="WorldFaceBatch"/> is in its state, or why a change was refused. Since 0.2.0-dev.32.16.</summary>
public enum WorldFaceBatchReason
{
    /// <summary>Nothing is wrong. Since 0.2.0-dev.32.16.</summary>
    None = 0,
    /// <summary>A dedicated server, or a process without Kiln's overlay or kiln.render v7. Since 0.2.0-dev.32.16.</summary>
    NoBackend = 1,
    /// <summary>Kiln's overlay does not draw with Vulkan in this session. Since 0.2.0-dev.32.16.</summary>
    OverlayOff = 2,
    /// <summary>Disposed (ended). Since 0.2.0-dev.32.16.</summary>
    Released = 3,
    /// <summary>Its mod unloaded (ended). Since 0.2.0-dev.32.16.</summary>
    OwnerUnloaded = 4,
    /// <summary>The client world it was made in stopped, or another started (ended). Since 0.2.0-dev.32.16.</summary>
    WorldChanged = 5,
    /// <summary>The mod holds 64 live batches already (failed). Since 0.2.0-dev.32.16.</summary>
    OwnerLimit = 6,
    /// <summary>512 live batches exist, all mods together (failed). Since 0.2.0-dev.32.16.</summary>
    TotalLimit = 7,
    /// <summary>Over 262,144 faces for the mod or 524,288 in all (failed, or a refused <see cref="WorldFaceBatch.SetFaces"/>). Since 0.2.0-dev.32.16.</summary>
    FaceLimit = 8,
}

/// <summary>What Kiln's last overlay frame did with a live <see cref="WorldFaceBatch"/>. Since 0.2.0-dev.32.16.</summary>
public enum WorldFaceShown
{
    /// <summary>Every face was drawn (back faces <see cref="WorldFaceOptions.CullBackFaces"/> dropped count as drawn). Since 0.2.0-dev.32.16.</summary>
    All = 0,
    /// <summary>No overlay frame since it was made. Since 0.2.0-dev.32.16.</summary>
    Waiting = 1,
    /// <summary><see cref="WorldFaceOptions.Hidden"/>. Since 0.2.0-dev.32.16.</summary>
    Hidden = 2,
    /// <summary>It has no faces. Since 0.2.0-dev.32.16.</summary>
    Empty = 3,
    /// <summary>Its faces are all outside the view or behind the camera. Since 0.2.0-dev.32.16.</summary>
    OutOfView = 4,
    /// <summary>The frame's face budget (131,072 faces, all batches) cut some or all of it. Since 0.2.0-dev.32.16.</summary>
    Budget = 5,
    /// <summary><see cref="WorldFaceDepth.Tested"/> and the frame had no scene depth. Since 0.2.0-dev.32.16.</summary>
    NoDepth = 6,
    /// <summary>The camera was not known that frame. Since 0.2.0-dev.32.16.</summary>
    NoCamera = 7,
    /// <summary>The batch is not live. Since 0.2.0-dev.32.16.</summary>
    Ended = 8,
    /// <summary>Its GPU buffer could not be made; tried again at the next frame. Since 0.2.0-dev.32.16.</summary>
    Gpu = 9,
}

/// <summary>Where and how a <see cref="WorldFaceBatch"/> draws. Changing them costs no face copy
/// (<see cref="WorldFaceBatch.SetOptions"/>). Since 0.2.0-dev.32.16.</summary>
public sealed record WorldFaceOptions
{
    /// <summary>The world position the faces are relative to (metres, within 1e9 of 0). Since 0.2.0-dev.32.16.</summary>
    public WorldPosition Origin { get; init; }
    /// <summary>How the faces meet the scene (default <see cref="WorldFaceDepth.Tested"/>). Since 0.2.0-dev.32.16.</summary>
    public WorldFaceDepth Depth { get; init; } = WorldFaceDepth.Tested;
    /// <summary>The share of a face's alpha kept where the scene covers it, 0..1 (default 0: hidden there). Since 0.2.0-dev.32.16.</summary>
    public float OccludedAlpha { get; init; }
    /// <summary>Metres a face may lie behind the scene and still count as in front, 0..1000 (default 0.02: a face on a
    /// surface stays visible). Since 0.2.0-dev.32.16.</summary>
    public float DepthBias { get; init; } = 0.02f;
    /// <summary>Plus this share of the face's distance, 0..1 (default 0.001: 1 mm per metre). Since 0.2.0-dev.32.16.</summary>
    public float DepthBiasPerMetre { get; init; } = 0.001f;
    /// <summary>Draw each face only from its front (<see cref="WorldFace"/>). Since 0.2.0-dev.32.16.</summary>
    public bool CullBackFaces { get; init; }
    /// <summary>Kept but not drawn. Since 0.2.0-dev.32.16.</summary>
    public bool Hidden { get; init; }
    /// <summary>The frame budget's order (higher first) and the drawing order (higher on top). Since 0.2.0-dev.32.16.</summary>
    public int Priority { get; init; }
    /// <summary>The records are <see cref="WorldRing"/>s (WorldRings.cs).</summary>
    internal bool Rings { get; init; }

    internal void Validate()
    {
        if (!double.IsFinite(Origin.X) || !double.IsFinite(Origin.Y) || !double.IsFinite(Origin.Z) ||
            Math.Abs(Origin.X) > 1e9 || Math.Abs(Origin.Y) > 1e9 || Math.Abs(Origin.Z) > 1e9)
            throw new ArgumentOutOfRangeException(nameof(Origin), Origin, "the origin is within 1e9 m of 0");
        if (!Enum.IsDefined(Depth)) throw new ArgumentOutOfRangeException(nameof(Depth), Depth, "not a depth mode");
        if (!InRange(OccludedAlpha, 0, 1)) throw new ArgumentOutOfRangeException(nameof(OccludedAlpha), OccludedAlpha, "0..1");
        if (!InRange(DepthBias, 0, 1000)) throw new ArgumentOutOfRangeException(nameof(DepthBias), DepthBias, "0..1000 m");
        if (!InRange(DepthBiasPerMetre, 0, 1)) throw new ArgumentOutOfRangeException(nameof(DepthBiasPerMetre), DepthBiasPerMetre, "0..1");
    }

    private static bool InRange(float v, float lo, float hi) => float.IsFinite(v) && v >= lo && v <= hi;

    internal RenderNative.FaceBatch ToNative()
    {
        RenderNative.FaceBatch b = default;
        b.Size = (uint)Marshal.SizeOf<RenderNative.FaceBatch>();
        b.Flags = (Hidden ? RenderNative.FacesHidden : 0) | (CullBackFaces ? RenderNative.FacesCullBack : 0) | (Rings ? RenderNative.FacesRings : 0);
        (b.X, b.Y, b.Z) = (Origin.X, Origin.Y, Origin.Z);
        b.DepthMode = (uint)Depth;
        b.OccludedAlpha = OccludedAlpha;
        b.DepthBias = DepthBias;
        b.DepthBiasRel = DepthBiasPerMetre;
        b.Priority = Priority;
        return b;
    }
}

/// <summary><see cref="Render.FaceStats"/>: the world faces of every mod. Since 0.2.0-dev.32.16.</summary>
/// <param name="Available">Batches draw now (<see cref="Render.FacesCapability"/>'s native side).</param>
/// <param name="Depth">The scene depth can be read on this game build (<see cref="Render.FaceDepthCapability"/>'s native side).</param>
/// <param name="DepthLive">The last overlay frame had the scene depth.</param>
/// <param name="Batches">Live batches, all mods.</param>
/// <param name="Faces">Faces in them.</param>
/// <param name="Drawn">Faces drawn in the last overlay frame.</param>
/// <param name="Budget">Faces an overlay frame draws at most, all batches.</param>
/// <param name="DepthWidth">The last depth copy's width (the game's render width).</param>
/// <param name="DepthHeight">The last depth copy's height.</param>
/// <param name="DepthFrames">Copies of the scene depth made since the game started.</param>
/// <param name="Frames">Overlay frames that drew faces.</param>
/// <param name="Detail">Why batches do not draw, in words; empty when they do. Never null.</param>
/// <param name="DepthDetail">Why the last frame had no scene depth; empty when it had. Never null.</param>
public readonly record struct WorldFaceStats(bool Available, bool Depth, bool DepthLive, int Batches, int Faces, int Drawn, int Budget,
    int DepthWidth, int DepthHeight, long DepthFrames, long Frames, string Detail, string DepthDetail);

/// <summary>A set of translucent faces in the world for a mod (since 0.2.0-dev.32.16), drawn by Kiln's overlay at every
/// frame while it lives, under Kiln's windows and <see cref="RenderDraw"/>'s drawings, and tested against the game's scene
/// depth as <see cref="WorldFaceOptions.Depth"/> says. Faces draw also while a game menu covers the world: set
/// <see cref="WorldFaceOptions.Hidden"/> when they should not (<see cref="RenderFrameEvent.PlayHudShown"/>). It belongs to the
/// calling mod: its unload disposes it, and it also ends when the client world it was made in stops or another starts.
/// Where there are no world faces it is Unavailable and <see cref="Detail"/> says why; past a limit it is Failed (draw the
/// faces with <see cref="RenderDraw.FillPolygon"/> instead). Every member works on any thread.</summary>
[ClientOnly]
public sealed unsafe class WorldFaceBatch : IDisposable
{
    private readonly object _lock = new();
    private readonly RenderNative.TableV7* _table;
    private ulong _handle;
    private RenderNative.FaceInfo _info;
    private string _detail;
    private WorldFaceOptions _options;
    private bool _disposed;
    internal ModContext? Owner { get; }
    internal bool Disposed => Volatile.Read(ref _disposed);

    internal WorldFaceBatch(RenderNative.TableV7* table, ulong handle, WorldFaceOptions options, string displayName, ModContext? owner,
        string detail)
    {
        _table = table;
        _handle = handle;
        _options = options;
        Owner = owner;
        DisplayName = displayName;
        _detail = detail;
        _info = new() { Size = (uint)sizeof(RenderNative.FaceInfo), State = (uint)WorldFaceBatchState.Unavailable,
            Reason = (uint)WorldFaceBatchReason.NoBackend, WhyNot = (uint)WorldFaceShown.Ended };
    }

    /// <summary>A late call's batch (since 1.0): Ended because its mod unloaded, as the unload ends a batch it made; no
    /// native batch, never drawn, not kept.</summary>
    internal static WorldFaceBatch OfUnloadedMod(WorldFaceOptions options, string displayName)
    {
        var b = new WorldFaceBatch(null, 0, options, displayName, null, UiModCalls.Unloaded);
        b._info.State = (uint)WorldFaceBatchState.Ended;
        b._info.Reason = (uint)WorldFaceBatchReason.OwnerUnloaded;
        return b;
    }

    /// <summary>The name given at creation, or "World faces". Never null. Since 0.2.0-dev.32.16.</summary>
    public string DisplayName { get; }

    /// <summary>The options last taken (<see cref="SetOptions"/>). Never null. Since 0.2.0-dev.32.16.</summary>
    public WorldFaceOptions Options { get { lock (_lock) return _options; } }

    private RenderNative.FaceInfo Read()
    {
        lock (_lock)
        {
            Refresh();
            return _info;
        }
    }

    private void Refresh()
    {
        if (_handle == 0 || _disposed || _table == null) return;
        RenderNative.FaceInfo info = default;
        info.Size = (uint)sizeof(RenderNative.FaceInfo);
        if (_table->FacesInfo(_handle, &info) == 0)
        {
            _info = info;
            _detail = RenderNative.Text(info.Detail, 128);
        }
        else
        {
            _info.State = (uint)WorldFaceBatchState.Ended;
            _info.Reason = (uint)WorldFaceBatchReason.Released;
            _info.WhyNot = (uint)WorldFaceShown.Ended;
            _detail = "the batch's native record is gone (faces_clear)";
        }
    }

    /// <summary>The current state, also after disposal. Since 0.2.0-dev.32.16.</summary>
    public WorldFaceBatchState State => (WorldFaceBatchState)Read().State;
    /// <summary>Why the batch is in its state (None while live). Since 0.2.0-dev.32.16.</summary>
    public WorldFaceBatchReason Reason => (WorldFaceBatchReason)Read().Reason;
    /// <summary>The last <see cref="SetFaces"/>' refusal (None: taken). Since 0.2.0-dev.32.16.</summary>
    public WorldFaceBatchReason LastRefusal => (WorldFaceBatchReason)Read().Refusal;
    /// <summary>Why, in words; empty when nothing is wrong. Never null. Since 0.2.0-dev.32.16.</summary>
    public string Detail { get { lock (_lock) { Refresh(); return _detail; } } }
    /// <summary>Faces in the batch (0 once it ended). Since 0.2.0-dev.32.16.</summary>
    public int FaceCount { get { var i = Read(); return i.State == (uint)WorldFaceBatchState.Live ? (int)i.Faces : 0; } }
    /// <summary>Faces drawn in the last overlay frame. Since 0.2.0-dev.32.16.</summary>
    public int Drawn => (int)Read().Drawn;
    /// <summary>What the last overlay frame did with it. Since 0.2.0-dev.32.16.</summary>
    public WorldFaceShown Shown => (WorldFaceShown)Read().WhyNot;
    /// <summary>The last frame's faces were tested against the scene depth. Since 0.2.0-dev.32.16.</summary>
    public bool DepthTested => Read().Tested != 0;
    /// <summary>The overlay frame (present count) that last drew some of it; 0 before the first. Since 0.2.0-dev.32.16.</summary>
    public ulong Frame => Read().Frame;

    /// <summary>Replaces all of the batch's faces (an empty span empties it); the native side copies them. Returns None when
    /// taken, else why not (FaceLimit: the old faces stay; Released and the like: the batch is not live). Since 0.2.0-dev.32.16.</summary>
    /// <exception cref="ArgumentOutOfRangeException">More than <see cref="Render.MaxFacesPerBatch"/> faces.</exception>
    /// <exception cref="ArgumentException">A face has a value that is not finite or lies beyond 65,536 m of the origin.</exception>
    /// <exception cref="ObjectDisposedException">The batch was disposed.</exception>
    public WorldFaceBatchReason SetFaces(ReadOnlySpan<WorldFace> faces)
    {
        Render.ValidateFaceCount(faces.Length);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_handle == 0 || _table == null) return (WorldFaceBatchReason)_info.Reason;
            int rc;
            fixed (WorldFace* p = faces) rc = _table->FacesSet(_handle, p, (uint)faces.Length);
            if (rc == 1) throw new ArgumentException("a face has a value that is not finite or lies beyond 65,536 m of the origin", nameof(faces));
            Refresh();
            if (rc == 0) return WorldFaceBatchReason.None;
            return _info.Refusal != 0 ? (WorldFaceBatchReason)_info.Refusal
                : _info.Reason != 0 ? (WorldFaceBatchReason)_info.Reason : WorldFaceBatchReason.Released;
        }
    }

    /// <summary>Replaces where and how the batch draws (moving or hiding it costs no face copy). Returns None when taken,
    /// else why not (the batch is not live). Since 0.2.0-dev.32.16.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of its range.</exception>
    /// <exception cref="ObjectDisposedException">The batch was disposed.</exception>
    public WorldFaceBatchReason SetOptions(WorldFaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_handle == 0 || _table == null) return (WorldFaceBatchReason)_info.Reason;
            var b = options.ToNative();
            var rc = _table->FacesOptions(_handle, &b);
            if (rc == 1) throw new ArgumentOutOfRangeException(nameof(options), "kiln.render refused the options' values");
            Refresh();
            if (rc == 0)
            {
                _options = options;
                return WorldFaceBatchReason.None;
            }
            return _info.Reason != 0 ? (WorldFaceBatchReason)_info.Reason : WorldFaceBatchReason.Released;
        }
    }

    /// <summary>Ends the batch now; its GPU buffer goes once no frame in flight uses it. Idempotent; also called when the
    /// mod unloads. Since 0.2.0-dev.32.16.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            Refresh();
            _disposed = true;
            if (_handle != 0 && _table != null) _table->FacesRelease(_handle);
            _handle = 0;
            if (_info.State == (uint)WorldFaceBatchState.Live)
            {
                _info.State = (uint)WorldFaceBatchState.Ended;
                _info.Reason = (uint)WorldFaceBatchReason.Released;
                _detail = "released";
            }
            _info.WhyNot = (uint)WorldFaceShown.Ended;
            _info.Drawn = 0;
        }
    }
}

public static partial class Render
{
    /// <summary>World faces (<see cref="CreateFaces"/>): available on a game client once Kiln's overlay draws with Vulkan on
    /// the game's device; pending before that, unavailable with the reason otherwise (<see cref="Capabilities.Why"/>). Faces
    /// draw without the scene depth too (<see cref="FaceDepthCapability"/>). Since 0.2.0-dev.32.16.</summary>
    public const string FacesCapability = "ui.world_faces";

    /// <summary>The game's scene depth for world faces (<see cref="WorldFaceDepth.Tested"/>): the sigdb feature that finds the
    /// game's upscaler pass on this build; off without it, when its links failed or faulted, or with Kiln's overlay off.
    /// While it is available a frame still has no depth when the game's anti-aliasing does not upscale (no FSR 3,
    /// DLSS/DLAA or the game's own upscaler): <see cref="FaceStats"/>' DepthDetail says so. Since 0.2.0-dev.32.16.</summary>
    public const string FaceDepthCapability = "ui.world_faces.depth";

    /// <summary>Faces a batch holds at most (131,072). Since 0.2.0-dev.32.16.</summary>
    public const int MaxFacesPerBatch = 131072;

    /// <summary><see cref="FacesCapability"/> is available now. Since 0.2.0-dev.32.16.</summary>
    [AnyThread]
    public static bool FacesAvailable => Capabilities.Is(FacesCapability);

    /// <summary><see cref="FaceDepthCapability"/> is available now. Since 0.2.0-dev.32.16.</summary>
    [AnyThread]
    public static bool FaceDepthAvailable => Capabilities.Is(FaceDepthCapability);

    internal static void ValidateFaceCount(int count)
    {
        if (count > MaxFacesPerBatch)
            throw new ArgumentOutOfRangeException(nameof(count), count, $"a batch holds {MaxFacesPerBatch} faces at most");
    }

    /// <summary>A batch of world faces for the calling mod (since 0.2.0-dev.32.16), drawn at every frame until it is
    /// disposed. Never null: where world faces do not work it is Unavailable, past a limit (64 batches and 262,144 faces a
    /// mod, 512 batches and 524,288 faces in all) Failed, and <see cref="WorldFaceBatch.Detail"/> says why. A late call
    /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) gets a batch that has already
    /// Ended, with the reason OwnerUnloaded (its Detail "the mod has unloaded"), and that Kiln does not keep (since 1.0). Any
    /// thread.</summary>
    /// <param name="faces">The faces (0..131,072), copied.</param>
    /// <param name="options">Where and how it draws; null: at the world's origin, tested against the scene depth.</param>
    /// <param name="displayName">A name for logs and tools; null: "World faces".</param>
    /// <exception cref="ArgumentOutOfRangeException">Too many faces, or an option out of its range.</exception>
    /// <exception cref="ArgumentException">A face has a value that is not finite or lies beyond 65,536 m of the origin.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
    [AnyThread]
    public static WorldFaceBatch CreateFaces(ReadOnlySpan<WorldFace> faces, WorldFaceOptions? options = null, string? displayName = null) =>
        CreateFaces("Render.CreateFaces", faces, options, displayName);

    /// <summary><paramref name="api"/>: the member the mod called (this one or <see cref="CreateRings"/>), which a late call is
    /// logged under.</summary>
    private static unsafe WorldFaceBatch CreateFaces(string api, ReadOnlySpan<WorldFace> faces, WorldFaceOptions? options, string? displayName)
    {
        ValidateFaceCount(faces.Length);
        options ??= new WorldFaceOptions();
        options.Validate();
        var name = string.IsNullOrWhiteSpace(displayName) ? "World faces" : displayName;
        // a late call: an Ended batch (OwnerUnloaded) Kiln does not keep, not even as Kiln's own
        if (!UiModCalls.TryCaller(api, out var owner)) return WorldFaceBatch.OfUnloadedMod(options, name);
        UiModCalls.RequireAlive(owner);
        UiCaps.Rows.Ensure();
        var table = UiNative.Available ? RenderNative.T7 : null;
        ulong handle = 0;
        var detail = !UiNative.Available ? "Kiln's overlay (kiln.ui) is not here"
            : RenderNative.Available ? "kiln.render has no world faces (older than 0.2.0-dev.32.16)" : "kiln.render is not here";
        if (table != null)
        {
            var b = options.ToNative();
            int rc;
            fixed (WorldFace* p = faces) rc = table->FacesCreate(UiModCalls.OwnerId(owner), &b, p, (uint)faces.Length, &handle);
            if (rc == 6)
            {
                UiModCalls.Refuse(owner);
                return WorldFaceBatch.OfUnloadedMod(options, name);
            }
            if (rc == 1 && !options.Rings)
                throw new ArgumentException("a face has a value that is not finite or lies beyond 65,536 m of the origin", nameof(faces));
            if (rc != 0 || handle == 0)
            {
                handle = 0;
                detail = rc == 1 ? "kiln.render has no rings (older than 0.2.0-dev.33.27)" : $"kiln.render could not make a face batch (result {rc})";
            }
        }
        var batch = new WorldFaceBatch(handle != 0 ? table : null, handle, options, name, owner, detail);
        UiEngine.TrackFaces(batch);
        return batch;
    }

    /// <summary>Every mod's world faces together, the scene depth's state, and why they are off; null without kiln.render v7.
    /// Since 0.2.0-dev.32.16.</summary>
    [AnyThread]
    public static unsafe WorldFaceStats? FaceStats
    {
        get
        {
            if (RenderNative.ReadFacesStatus() is not { } s) return null;
            return new WorldFaceStats(s.Available != 0, s.Depth != 0, s.DepthLive != 0, (int)s.Batches, (int)s.Faces, (int)s.Drawn,
                (int)s.Budget, (int)s.DepthWidth, (int)s.DepthHeight, (long)s.DepthFrames, (long)s.Frames, RenderNative.Text(s.Detail, 128),
                RenderNative.Text(s.DepthDetail, 128));
        }
    }
}
