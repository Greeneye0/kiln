// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessRenderTextures? _renderTextures;

    /// <summary>The render textures of this harness's mods (<see cref="Render.CreateTexture"/>): the pictures they set, and the
    /// graphics card's side of it. Since 1.0.</summary>
    public HarnessRenderTextures RenderTextures => _renderTextures ??= new HarnessRenderTextures(this);
}

/// <summary>A render texture as the kit's kiln.render holds it (<see cref="HarnessRenderTextures"/>). Since 1.0.</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="State">Its state now.</param>
/// <param name="Reason">Why, when it is not Ready.</param>
/// <param name="Content">What it shows now.</param>
/// <param name="MipLevels">The mipmap levels of the picture it shows: 0 without one, 1 without mipmaps.</param>
/// <param name="Pending">A picture waits for the next step.</param>
/// <param name="Owner">Who made it: the mod's id, or <c>kiln</c>.</param>
public sealed record FakeRenderTexture(int Width, int Height, RenderTextureState State, RenderTextureReason Reason,
    RenderTextureContent Content, int MipLevels, bool Pending, string Owner);

/// <summary>
/// The render textures of a harness (<see cref="KilnHarness.RenderTextures"/>): Kiln.Ui's own <see cref="RenderTexture"/> runs
/// on them. Since 1.0.
/// </summary>
/// <remarks>
/// <para><b>Modelled.</b> A mod's own pictures (<see cref="RenderTexture.SetPixels"/>, <see cref="RenderTexture.SetPng"/>,
/// <see cref="Render.CreateTextureFromPng"/>; the row <c>ui.render_texture_upload</c> a test can switch off). A picture waits
/// until the next step, and the one before it stays until then. <see cref="Pixels"/> gives what a texture shows,
/// <see cref="RefuseNext"/> refuses the next picture, <see cref="EndWorld"/> and <see cref="EndDevice"/> end every texture, and a
/// mod's unload ends its own. <see cref="FinishWorldPicture"/> stands in for a finished picture of the world on a mesh.</para>
/// <para><b>Set by the test.</b> <see cref="ViewRoom"/>: the room for a second view of the world.</para>
/// <para><b>Not modelled.</b> Captures: there is no picture of the game, so <see cref="RenderTexture.Capture"/> answers
/// <see cref="RenderTextureReason.Unreadable"/>, <see cref="RenderTexture.CaptureWorld"/>
/// <see cref="RenderTextureReason.NoWorldSource"/>, and <c>ui.render_texture</c> is off. Drawing and scene surfaces.</para>
/// </remarks>
public sealed class HarnessRenderTextures
{
    private readonly KilnHarness _harness;

    internal HarnessRenderTextures(KilnHarness harness) => _harness = harness;

    private RenderTextureFakeState State => KitFakes.State<RenderTextureFakeState>(_harness);

    /// <summary>Every texture the mods made, oldest first, ended ones too.</summary>
    public IReadOnlyList<FakeRenderTexture> All
    {
        get { lock (State.Lock) return State.All.Select(View).ToArray(); }
    }

    /// <summary>The textures that have not ended, oldest first.</summary>
    public IReadOnlyList<FakeRenderTexture> Live
    {
        get { lock (State.Lock) return State.All.Where(t => t.Live).Select(View).ToArray(); }
    }

    /// <summary>The texture behind <paramref name="texture"/>, or null: not this harness's, or disposed.</summary>
    public FakeRenderTexture? Of(RenderTexture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        lock (State.Lock) return Find(texture) is { } t ? View(t) : null;
    }

    /// <summary>The pixels <paramref name="texture"/> shows now, whether the mod asked for <c>readBack</c> or not: width x height
    /// x 4 bytes, RGBA, rows top down. Empty while it shows nothing.</summary>
    public byte[] Pixels(RenderTexture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        lock (State.Lock) return Find(texture)?.Shown is { } p ? (byte[])p.Rgba.Clone() : [];
    }

    /// <summary>Refuses the next picture a mod sets, once. <see cref="RenderTextureReason.MemoryLimit"/>: the set returns it.
    /// <see cref="RenderTextureReason.GpuMemory"/>: the set is taken, and the next step says it in
    /// <see cref="RenderTexture.LastRefusal"/>. The picture before stays either way. None: refuse nothing.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Another reason.</exception>
    public RenderTextureReason RefuseNext
    {
        get { lock (State.Lock) return (RenderTextureReason)State.RefuseNext; }
        set
        {
            if (value is not (RenderTextureReason.None or RenderTextureReason.GpuMemory or RenderTextureReason.MemoryLimit))
                throw new ArgumentOutOfRangeException(nameof(value), value, "None, GpuMemory or MemoryLimit");
            lock (State.Lock) State.RefuseNext = (uint)value;
        }
    }

    /// <summary>The game finishes a picture of the world for the meshes that show <paramref name="texture"/>
    /// (<see cref="SceneMesh.SetTexture"/>): <see cref="SceneMesh.ReadTexture"/> has it from now on. It has a size, a frame and
    /// a camera, but no pixels, and the texture itself stays as it is. Since 1.0.</summary>
    /// <param name="texture">The render texture.</param>
    /// <param name="width">Pixels across that the picture used; 0: the texture's width.</param>
    /// <param name="height">Pixels down that the picture used; 0: the texture's height.</param>
    /// <param name="view">World to view matrix it was taken with, or null for an unknown camera.</param>
    /// <param name="projection">View to clip matrix it was taken with. Give both or neither.</param>
    /// <returns>False when the texture has ended.</returns>
    /// <exception cref="ArgumentException">A size outside the texture, or one matrix without the other.</exception>
    public bool FinishWorldPicture(RenderTexture texture, int width = 0, int height = 0,
        System.Numerics.Matrix4x4? view = null, System.Numerics.Matrix4x4? projection = null)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (width < 0 || width > texture.Width || height < 0 || height > texture.Height)
            throw new ArgumentException("The picture has to fit the texture.", nameof(width));
        if (view.HasValue != projection.HasValue)
            throw new ArgumentException("Give both matrices or neither.", nameof(projection));
        lock (State.Lock)
        {
            if (Find(texture) is not { Live: true } t) return false;
            t.World = new(++State.Pictures, width == 0 ? t.Width : (uint)width, height == 0 ? t.Height : (uint)height, view, projection);
            return true;
        }
    }

    /// <summary>The client world ends (the player leaves the game): every texture ends now
    /// (<see cref="RenderTextureReason.WorldChanged"/>).</summary>
    public void EndWorld() => RenderTextureFake.End(State, (uint)RenderTextureReason.WorldChanged, "the client world changed");

    /// <summary>The game's graphics device goes away: every texture ends now
    /// (<see cref="RenderTextureReason.DeviceChanged"/>).</summary>
    public void EndDevice() => RenderTextureFake.End(State, (uint)RenderTextureReason.DeviceChanged, "the game's graphics device changed");

    /// <summary>What <see cref="Render.ViewRoom"/> answers a mod: nobody asked for a second view, until a test sets it. The kit
    /// draws no world, so this is only the answer. Since 1.0.</summary>
    public ViewRoom ViewRoom
    {
        get { lock (State.Lock) return State.Room; }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (State.Lock) State.Room = value;
        }
    }

    private RenderTextureFakeState.Tex? Find(RenderTexture texture) =>
        texture.NativeHandle is var h && h != 0 ? RenderTextureFake.Find(State, h) : null;

    private static FakeRenderTexture View(RenderTextureFakeState.Tex t) =>
        new((int)t.Width, (int)t.Height, (RenderTextureState)t.State, (RenderTextureReason)t.Reason,
            t.Shown != null ? RenderTextureContent.Pixels : RenderTextureContent.Empty, RenderTextureFake.Levels(t), t.Waiting != null,
            HarnessOutlines.OwnerName(t.Owner));
}
