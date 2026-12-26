// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A vertex of a model placed in the player's scene. Since 1.0.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct MeshVertex
{
    /// <summary>Makes a vertex. Positions and UVs are copied when a draw is submitted.</summary>
    /// <param name="position">Position in metres before the model transform.</param>
    /// <param name="uv">Texture coordinates with zero at the top left and one at the bottom right.</param>
    /// <param name="tint">Straight linear RGBA. Use Vector4.One to keep the picture's colours.</param>
    public MeshVertex(Vector3 position, Vector2 uv, Vector4 tint) => (Position, Uv, Tint) = (position, uv, tint);

    /// <summary>Local position in metres.</summary>
    public Vector3 Position { get; }
    /// <summary>Texture coordinates, clamped at the edges.</summary>
    public Vector2 Uv { get; }
    /// <summary>Per-vertex linear colour and opacity.</summary>
    public Vector4 Tint { get; }
}

/// <summary>Where an owned model joins the player's frame. Since 1.0.</summary>
public enum MeshStage
{
    /// <summary>The requested contribution was absent.</summary>
    None = 0,
    /// <summary>Before the game downsamples depth for water and effects.</summary>
    BeforeWater = 1,
    /// <summary>Before the first compatible effects pass.</summary>
    BeforeEffects = 2,
    /// <summary>Immediately before glow.</summary>
    BeforeGlow = 4,
    /// <summary>In the jittered frame before anti-aliasing.</summary>
    BeforeAA = 8,
    /// <summary>Use the first available early stage. Never falls through to AfterScene.</summary>
    Auto = 32,
    /// <summary>After scene colour and anti-aliasing, before the HUD. Ignores walls.</summary>
    AfterScene = 16
}

/// <summary>How a mesh interacts with scene depth. Since 1.0.</summary>
public enum MeshDepth
{
    /// <summary>Ignore scene depth. Required for AfterScene.</summary>
    Off = 0,
    /// <summary>Hide fragments behind closer scene geometry.</summary>
    Test = 1,
    /// <summary>Test, then write depth for opaque fragments so later passes also see this model.</summary>
    TestAndWrite = 2
}

/// <summary>A snapshot of one retained model in the calling mod's scene. Since 1.0.</summary>
public sealed class MeshReading
{
    internal MeshReading(string why) => Detail = why;
    internal unsafe MeshReading(RenderNative.MeshResult r)
    {
        Generation = r.Generation;
        Frame = r.Frame;
        Requested = r.Requested == 0 ? MeshStage.Auto : (MeshStage)r.Requested;
        Depth = (MeshDepth)r.Depth;
        EffectiveDepth = (MeshDepth)r.EffectiveDepth;
        HalfDepth = r.HalfDepth != 0;
        Motion = r.Motion != 0;
        MotionRequested = r.MotionRequested != 0;
        Priority = r.Priority;
        Effective = (MeshStage)r.Effective;
        Drawn = r.Drawn != 0;
        Detail = RenderNative.Text(r.Detail, 128);
    }
    /// <summary>The accepted model revision, starting at one. Zero for an ended or unavailable draw.</summary>
    public ulong Generation { get; }
    /// <summary>The game frame in which Kiln attempted this revision, or zero before an attempt.</summary>
    public ulong Frame { get; }
    /// <summary>The requested stage.</summary>
    public MeshStage Requested { get; }
    /// <summary>The stage that received the triangles, or None.</summary>
    public MeshStage Effective { get; }
    /// <summary>True after recording the triangles. They may be outside the camera view.</summary>
    public bool Drawn { get; }
    /// <summary>Requested interaction with scene depth.</summary>
    public MeshDepth Depth { get; }
    /// <summary>The depth operation that actually ran.</summary>
    public MeshDepth EffectiveDepth { get; }
    /// <summary>Whether the second effects pass also received opaque half-resolution depth.</summary>
    public bool HalfDepth { get; }
    /// <summary>Whether motion was requested.</summary>
    public bool MotionRequested { get; }
    /// <summary>Whether this frame received motion from a continuous previous pose.</summary>
    public bool Motion { get; }
    /// <summary>Lower priorities draw first within the same stage.</summary>
    public int Priority { get; }
    /// <summary>Why the triangles or a contribution were skipped or the request ended. Empty on success.</summary>
    public string Detail { get; }
}

/// <summary>A retained, client-local model. Dispose it to remove it. Changing worlds or unloading
/// the mod ends the draw. Since 1.0.</summary>
public sealed unsafe partial class SceneMesh : IDisposable
{
    private readonly ulong _owner, _handle;
    private readonly string _detail;

    internal SceneMesh(ulong owner, ulong handle, string name, string detail)
        => (_owner, _handle, DisplayName, _detail) = (owner, handle, name, detail);

    /// <summary>The mod's name for this model.</summary>
    public string DisplayName { get; }

    /// <summary>Returns the latest status without waiting for a frame.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public MeshReading Read()
    {
        if (_handle == 0) return new(_detail);
        if (!ModContext.TryReader("SceneMesh.Read", Assembly.GetCallingAssembly(), out var reader) ||
            UiModCalls.OwnerId(reader) != _owner) return new("This draw belongs to another or unloaded mod.");
        var table = RenderNative.TM;
        RenderNative.MeshResult result = new() { Size = (uint)sizeof(RenderNative.MeshResult) };
        return table != null && table->MeshRead(_owner, _handle, &result) == 0
            ? new(result) : new("The draw has ended.");
    }

    /// <summary>Replaces this model and its picture and resets the material to stock.
    /// Invalid input leaves the current generation unchanged.</summary>
    /// <param name="vertices">Local positions, UVs and colours.</param>
    /// <param name="indices">One zero-based index per triangle corner.</param>
    /// <param name="transform">Local to world matrix, in metres.</param>
    /// <param name="picture">A PNG file, tightly packed sRGB RGBA8 pixels or empty for white.</param>
    /// <param name="width">Pixel width for RGBA8, zero otherwise.</param>
    /// <param name="height">Pixel height for RGBA8, zero otherwise.</param>
    /// <param name="stage">A strict stage or Auto for the earliest compatible placement.</param>
    /// <param name="depth">Use Test or TestAndWrite at an early stage for occlusion.</param>
    /// <param name="motion">Write opaque motion with a matching depth test and continuous pose.</param>
    /// <param name="priority">Lower values draw first.</param>
    [AnyThread]
    public bool Update(ReadOnlySpan<MeshVertex> vertices, ReadOnlySpan<uint> indices, Matrix4x4 transform,
        ReadOnlySpan<byte> picture = default, int width = 0, int height = 0, int priority = 0,
        MeshStage stage = MeshStage.AfterScene, MeshDepth depth = MeshDepth.Off, bool motion = false) =>
        _handle != 0 && UiModCalls.TryOwner("SceneMesh.Update", out var mod) && UiModCalls.OwnerId(mod) == _owner &&
        Write(_owner, _handle, vertices, indices, transform, picture, width, height, priority, stage, depth, motion, out _) == _handle;

    /// <summary>Changes the pose while keeping the uploaded picture, geometry and stage.</summary>
    /// <param name="transform">The new model-to-world matrix in metres.</param>
    /// <param name="cut">True for a teleport or camera cut. Suppresses motion across the change.</param>
    [AnyThread]
    public bool Move(Matrix4x4 transform, bool cut = false)
    {
        if (_handle == 0 || !UiModCalls.TryOwner("SceneMesh.Move", out var mod) || UiModCalls.OwnerId(mod) != _owner)
            return false;
        foreach (float f in MemoryMarshal.Cast<Matrix4x4, float>(new ReadOnlySpan<Matrix4x4>(in transform)))
            if (!float.IsFinite(f)) return false;
        var table = RenderNative.TM;
        RenderNative.Mesh d = new() { Size = (uint)sizeof(RenderNative.Mesh), Transform = transform,
            Move = 1, Cut = cut ? 1u : 0u };
        ulong result = 0;
        return table != null && table->MeshDraw(_owner, _handle, &d, &result) == 0 && result == _handle;
    }

    /// <summary>Removes the draw. Safe to call again.</summary>
    [AnyThread]
    public void Dispose()
    {
        if (_handle == 0 || !UiModCalls.TryOwner("SceneMesh.Dispose", out var mod) || UiModCalls.OwnerId(mod) != _owner) return;
        var table = RenderNative.TM;
        if (table != null) table->MeshRead(_owner, _handle, null);
    }

    internal static ulong Write(ulong owner, ulong handle, ReadOnlySpan<MeshVertex> vertices, ReadOnlySpan<uint> indices,
        Matrix4x4 transform, ReadOnlySpan<byte> picture, int width, int height, int priority,
        MeshStage stage, MeshDepth depth, bool motion, out string detail)
    {
        detail = "Expected finite vertices, complete indexed triangles and a valid PNG or RGBA8 picture.";
        if (stage == MeshStage.None || !Enum.IsDefined(stage) || !Enum.IsDefined(depth) ||
            (stage == MeshStage.AfterScene && depth != MeshDepth.Off) || (motion && depth == MeshDepth.Off))
        {
            detail = "Choose an early stage for depth and a depth test for motion.";
            return 0;
        }
        if (vertices.IsEmpty || indices.IsEmpty || indices.Length % 3 != 0 ||
            ((width != 0 || height != 0) && (width is < 1 or > 4096 || height is < 1 or > 4096 ||
             picture.Length != width * height * 4))) return 0;
        foreach (var i in indices) if (i >= vertices.Length) return 0;
        foreach (float f in MemoryMarshal.Cast<MeshVertex, float>(vertices)) if (!float.IsFinite(f)) return 0;
        foreach (float f in MemoryMarshal.Cast<Matrix4x4, float>(new ReadOnlySpan<Matrix4x4>(in transform)))
            if (!float.IsFinite(f)) return 0;
        var table = RenderNative.TM;
        if (owner == 0 || table == null) { detail = "This client has no scene mesh service."; return 0; }
        fixed (MeshVertex* v = vertices)
        fixed (uint* i = indices)
        fixed (byte* p = picture)
        {
            RenderNative.Mesh d = new()
            {
                Size = (uint)sizeof(RenderNative.Mesh), Stage = stage == MeshStage.Auto ? 0u : (uint)stage,
                Depth = (uint)depth, Motion = motion ? 1u : 0u, Priority = priority,
                Png = !picture.IsEmpty && width == 0 ? 1u : 0u, Transform = transform, Vertices = v, Indices = i,
                VertexCount = (uint)vertices.Length, IndexCount = (uint)indices.Length, Picture = p,
                Bytes = (nuint)picture.Length, Width = (uint)width, Height = (uint)height
            };
            ulong result = 0;
            var rc = table->MeshDraw(owner, handle, &d, &result);
            if (rc == 0 && result != 0) { detail = ""; return result; }
            if (rc != 1) detail = rc == 6 ? UiModCalls.Unloaded : $"The game renderer refused this model (result {rc}).";
            return 0;
        }
    }
}

public static partial class Render
{
    /// <summary>Draws an indexed model inside the player's frame before the HUD. Kiln copies every input.
    /// Read the returned handle for progress or failure. Client only. Since 1.0.</summary>
    /// <param name="vertices">Local positions, UVs and colours.</param>
    /// <param name="indices">One zero-based index per triangle corner.</param>
    /// <param name="transform">Local to world matrix, in metres.</param>
    /// <param name="picture">A PNG file, tightly packed sRGB RGBA8 pixels or empty for white.</param>
    /// <param name="width">Pixel width for RGBA8, zero otherwise.</param>
    /// <param name="height">Pixel height for RGBA8, zero otherwise.</param>
    /// <param name="stage">A strict stage or Auto for the earliest compatible placement.</param>
    /// <param name="depth">Use Test or TestAndWrite at an early stage for occlusion.</param>
    /// <param name="motion">Write opaque motion with a matching depth test and continuous pose.</param>
    /// <param name="priority">Lower values draw first. Equal priorities follow creation order.</param>
    /// <param name="displayName">Name of this model for the mod's tools.</param>
    [AnyThread]
    public static SceneMesh DrawMesh(ReadOnlySpan<MeshVertex> vertices, ReadOnlySpan<uint> indices, Matrix4x4 transform,
        ReadOnlySpan<byte> picture = default, int width = 0, int height = 0, int priority = 0, string? displayName = null,
        MeshStage stage = MeshStage.AfterScene, MeshDepth depth = MeshDepth.Off, bool motion = false)
    {
        string name = string.IsNullOrWhiteSpace(displayName) ? "Scene mesh" : displayName;
        if (!UiModCalls.TryOwner("Render.DrawMesh", out var mod)) return new(0, 0, name, UiModCalls.Unloaded);
        var owner = UiModCalls.OwnerId(mod);
        var handle = SceneMesh.Write(owner, 0, vertices, indices, transform, picture, width, height, priority, stage, depth, motion, out var detail);
        return new(owner, handle, name, detail);
    }
}
