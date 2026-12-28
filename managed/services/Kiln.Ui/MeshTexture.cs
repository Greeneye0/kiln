// SPDX-License-Identifier: MIT
// A render texture's picture of the world on a mesh (kiln.render mesh_texture, 1.0; docs/kiln/modding/
// scene-textures-and-surfaces.md).
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>What a mesh shows of the texture set with <see cref="SceneMesh.SetTexture"/>. Since 1.0.</summary>
public enum MeshTextureState
{
    /// <summary>No texture is set: the mesh shows the picture it was drawn with.</summary>
    None = 0,
    /// <summary>A texture is set but has no finished picture yet: the mesh still shows its own.</summary>
    Waiting = 1,
    /// <summary>The mesh shows the texture's newest finished picture.</summary>
    Shown = 2
}

/// <summary>Which picture of the world a mesh shows. Everything in it belongs to that one picture, which is the newest
/// finished one and never the current frame's. Since 1.0.</summary>
public sealed class MeshTextureReading
{
    internal MeshTextureReading(string why) => Detail = why;
    internal unsafe MeshTextureReading(in RenderNative.MeshTexture r, RenderTexture? texture)
    {
        State = (MeshTextureState)r.State;
        Texture = texture;
        Frame = (long)r.Frame;
        Session = r.Session;
        (Width, Height) = ((int)r.Width, (int)r.Height);
        Exposure = r.Exposure;
        if (r.HasCamera != 0) (View, Projection) = (r.View, r.Projection);
        fixed (byte* detail = r.Detail) Detail = RenderNative.Text(detail, 128);
    }

    /// <summary>What the mesh shows.</summary>
    public MeshTextureState State { get; }
    /// <summary>The texture set with <see cref="SceneMesh.SetTexture"/>, or null for none.</summary>
    public RenderTexture? Texture { get; }
    /// <summary>The game's number of the frame the picture was captured in, the count of <see cref="Render.GpuFrames"/>.
    /// Zero before the first picture. The same number means the same picture.</summary>
    public long Frame { get; }
    /// <summary>The client's world number the picture was captured in.</summary>
    public uint Session { get; }
    /// <summary>Pixels across that the picture used, from the image's left edge. The game's upscaler and dynamic
    /// resolution may change it from one picture to the next; the mesh follows.</summary>
    public int Width { get; }
    /// <summary>Pixels down that the picture used, from the image's top edge.</summary>
    public int Height { get; }
    /// <summary>The game's exposure of that frame, or zero when it is not known.</summary>
    public float Exposure { get; }
    /// <summary>World to view matrix the picture was taken with, or null when it is not known. For row vectors, as
    /// <see cref="Vector4.Transform(Vector4, Matrix4x4)"/> uses it.</summary>
    public Matrix4x4? View { get; }
    /// <summary>View to clip matrix the picture was taken with, or null when it is not known. Depth is one at the near
    /// plane and falls toward zero. Holds the small offset of the game's anti-aliasing.</summary>
    public Matrix4x4? Projection { get; }
    /// <summary>What is missing, in words. Empty when the picture shows.</summary>
    public string Detail { get; }
    /// <summary>A readable name for the state, never null.</summary>
    public string DisplayName => State.ToString();
}

public sealed unsafe partial class SceneMesh
{
    private readonly object _textureLock = new();
    private RenderTexture? _texture;  // keeps the texture alive while this handle does

    /// <summary>Shows a texture's picture of the world on this model in place of its own picture. Use
    /// <see cref="RenderTexture.CaptureWorld"/> or <see cref="RenderTexture.CaptureWorldEvery"/> to fill the texture. The
    /// graphics card copies the picture and the game's own passes draw it, so depth, exposure and anti-aliasing apply.
    /// The model keeps its own picture until the first one is finished, and the last one when capturing stops.
    /// <see cref="Update"/>, <see cref="Move"/> and a new material keep the texture. Since 1.0.</summary>
    /// <param name="texture">A render texture of the same mod. Several models may share it.</param>
    /// <returns>Null when set, otherwise the reason; the model then stays as it was.</returns>
    [AnyThread]
    public string? SetTexture(RenderTexture texture)
    {
        return ApplyTexture(nameof(SetTexture), texture);
    }

    /// <summary>Goes back to the picture the model was drawn with. Since 1.0.</summary>
    /// <returns>Null when done, otherwise the reason.</returns>
    [AnyThread]
    public string? ClearTexture() => ApplyTexture(nameof(ClearTexture), null);

    /// <summary>Which picture of the world the model shows, with the camera and the frame it was captured in. Never waits.
    /// Since 1.0.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public MeshTextureReading ReadTexture()
    {
        if (_handle == 0) return new(_detail);
        if (!ModContext.TryReader("SceneMesh.ReadTexture", Assembly.GetCallingAssembly(), out var reader) ||
            UiModCalls.OwnerId(reader) != _owner) return new("This draw belongs to another or unloaded mod.");
        var table = RenderNative.Pictures;
        if (table == null) return new(NoTextures);
        RenderNative.MeshTexture r = new() { Size = (uint)sizeof(RenderNative.MeshTexture) };
        lock (_textureLock)
        {
            if (table->MeshTextureRead(_owner, _handle, &r) != 0) return new("The draw has ended.");
            return new(r, r.Texture == 0 ? null : _texture);
        }
    }

    private const string NoTextures = "This client cannot show a render texture on a mesh (kiln.render is older than 1.0).";

    private string? ApplyTexture(string method, RenderTexture? texture)
    {
        if (_handle == 0) return _detail;
        if (!UiModCalls.TryOwner("SceneMesh." + method, out var mod) || UiModCalls.OwnerId(mod) != _owner)
            return UiModCalls.Unloaded;
        if (method == nameof(SetTexture)) ArgumentNullException.ThrowIfNull(texture);
        var table = RenderNative.Pictures;
        if (table == null) return NoTextures;
        var handle = texture?.NativeHandle ?? 0;
        if (texture != null && handle == 0) return "This render texture was disposed or never made.";
        RenderNative.MeshTexture r = new() { Size = (uint)sizeof(RenderNative.MeshTexture) };
        lock (_textureLock)
        {
            int rc = table->MeshTexture(_owner, _handle, handle, &r);
            if (rc == 0)
            {
                _texture = texture;
                return null;
            }
            return r.Detail[0] != 0 ? RenderNative.Text(r.Detail, 128) : $"This model could not take the texture (result {rc}).";
        }
    }
}

public static partial class Render
{
    /// <summary>A mesh can show a render texture's picture of the world (<see cref="SceneMesh.SetTexture"/>): the sigdb
    /// feature that finds how the game keeps such a picture. Since 1.0.</summary>
    public const string MeshTextureCapability = "render.scene_picture";

    /// <summary><see cref="MeshTextureCapability"/> is available now. Since 1.0.</summary>
    [AnyThread]
    public static bool MeshTexturesAvailable => Capabilities.Is(MeshTextureCapability) && RenderNative.HasPictures;
}
