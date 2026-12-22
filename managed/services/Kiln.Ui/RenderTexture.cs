// SPDX-License-Identifier: MIT
// kiln.render v6's render textures in C# (0.2.0-dev.32.14, native/core/abi/services/kiln_render.h): Render.CreateTexture,
// RenderTexture and its captures of the game's picture; world captures (0.2.0-dev.33.3: the picture of the world before the
// game's HUD, docs/kiln/services/scene-textures-and-surfaces.md). The idea (a picture of the game's frame, shown on a plane in the
// world) follows GreeneyeDS' Town Portals (MIT, town-portals-enshrouded); see docs/kiln/services/render-textures.md.
namespace Kiln;

/// <summary>A <see cref="RenderTexture"/>'s state. Since 0.2.0-dev.32.14.</summary>
public enum RenderTextureState
{
    /// <summary>No picture yet, or the last one is stale (<see cref="RenderTexture.Reason"/> says why). Since 0.2.0-dev.32.14.</summary>
    Waiting = 0,
    /// <summary>A captured picture is in it and draws. Since 0.2.0-dev.32.14.</summary>
    Ready = 1,
    /// <summary>Terminal: disposed, its mod unloaded, the world changed, or the game's graphics device went away. Since 0.2.0-dev.32.14.</summary>
    Ended = 2,
    /// <summary>Terminal: refused at creation (a limit) or its GPU image failed. Since 0.2.0-dev.32.14.</summary>
    Failed = 3,
    /// <summary>No render textures here (a dedicated server, Kiln's overlay off, an older Kiln). Since 0.2.0-dev.32.14.</summary>
    Unavailable = 4,
}

/// <summary>Why a <see cref="RenderTexture"/> is in its state, or why a capture was refused
/// (<see cref="RenderTexture.Capture(RenderCaptureArea?, bool)"/>). Since 0.2.0-dev.32.14.</summary>
public enum RenderTextureReason
{
    /// <summary>Nothing is wrong. Since 0.2.0-dev.32.14.</summary>
    None = 0,
    /// <summary>A dedicated server, or a process without Kiln's overlay or kiln.render v6. Since 0.2.0-dev.32.14.</summary>
    NoBackend = 1,
    /// <summary>Kiln's overlay does not draw with Vulkan in this session. Since 0.2.0-dev.32.14.</summary>
    OverlayOff = 2,
    /// <summary>The game's swapchain cannot be copied from (the surface offers no TRANSFER_SRC). Since 0.2.0-dev.32.14.</summary>
    Unreadable = 3,
    /// <summary>The game's picture format cannot be copied on this GPU, or the asked area is empty at this size. Since 0.2.0-dev.32.14.</summary>
    Format = 4,
    /// <summary>Disposed (ended). Since 0.2.0-dev.32.14.</summary>
    Released = 5,
    /// <summary>Its mod unloaded (ended). Since 0.2.0-dev.32.14.</summary>
    OwnerUnloaded = 6,
    /// <summary>The client world it was made in stopped, or another started (ended). Since 0.2.0-dev.32.14.</summary>
    WorldChanged = 7,
    /// <summary>The game's graphics device went away or changed (ended). Since 0.2.0-dev.32.14.</summary>
    DeviceChanged = 8,
    /// <summary>Its GPU image or read-back buffer could not be made (failed). Since 0.2.0-dev.32.14.</summary>
    GpuMemory = 9,
    /// <summary>The mod holds 16 live render textures already (failed). Since 0.2.0-dev.32.14.</summary>
    OwnerLimit = 10,
    /// <summary>64 live render textures exist, all mods together (failed). Since 0.2.0-dev.32.14.</summary>
    TotalLimit = 11,
    /// <summary>Over the memory budget: 128 MiB a mod, 512 MiB in all (failed, or a refused read-back). Since 0.2.0-dev.32.14.</summary>
    MemoryLimit = 12,
    /// <summary>The game's picture format changed since the capture (SDR and HDR): capture again (waiting). Since 0.2.0-dev.32.14.</summary>
    PictureChanged = 13,
    /// <summary>Kiln's overlay holds its 960 images already (failed). Since 0.2.0-dev.32.14.</summary>
    ImageLimit = 14,
    /// <summary>A world capture (<see cref="RenderTexture.CaptureWorld"/>) has no picture of the world before the HUD:
    /// the game's anti-aliasing does not upscale (no upscaler pass), its colour is in a format the copy does not read, no
    /// world was drawn for 2 seconds (the main menu, a loading screen), or this game build's site is not known
    /// (render.capture_world). Never a fallback to the presented picture: the mod asks again, or chooses
    /// <see cref="RenderTexture.Capture(RenderCaptureArea?, bool)"/>. Since 0.2.0-dev.33.3.</summary>
    NoWorldSource = 15,
}

/// <summary>Readable names of <see cref="RenderTextureReason"/> values. Since 0.2.0-dev.33.3.</summary>
public static class RenderTextureReasons
{
    /// <summary>A short readable name of <paramref name="reason"/> for logs and UIs; never null or empty (a value this
    /// Kiln does not know reads "Reason N"). Since 0.2.0-dev.33.3.</summary>
    public static string DisplayName(this RenderTextureReason reason) => reason switch
    {
        RenderTextureReason.None => "None",
        RenderTextureReason.NoBackend => "No render textures here",
        RenderTextureReason.OverlayOff => "Kiln's overlay is off",
        RenderTextureReason.Unreadable => "The game's picture cannot be copied",
        RenderTextureReason.Format => "Picture format or area not copied",
        RenderTextureReason.Released => "Disposed",
        RenderTextureReason.OwnerUnloaded => "Its mod unloaded",
        RenderTextureReason.WorldChanged => "The world changed",
        RenderTextureReason.DeviceChanged => "The graphics device changed",
        RenderTextureReason.GpuMemory => "Out of GPU memory",
        RenderTextureReason.OwnerLimit => "The mod's texture limit",
        RenderTextureReason.TotalLimit => "The texture limit",
        RenderTextureReason.MemoryLimit => "The memory budget",
        RenderTextureReason.PictureChanged => "The picture format changed",
        RenderTextureReason.ImageLimit => "The overlay's image limit",
        RenderTextureReason.NoWorldSource => "No picture of the world before the HUD",
        _ => $"Reason {(int)reason}",
    };
}

/// <summary>The part of the game's presented picture a capture copies, in 0..1 of its width and height (top left is
/// 0, 0), stretched over the whole texture. Since 0.2.0-dev.32.14.</summary>
/// <param name="X0">Left edge, 0..1.</param>
/// <param name="Y0">Top edge, 0..1.</param>
/// <param name="X1">Right edge, 0..1, more than <paramref name="X0"/>.</param>
/// <param name="Y1">Bottom edge, 0..1, more than <paramref name="Y0"/>.</param>
public readonly record struct RenderCaptureArea(float X0, float Y0, float X1, float Y1)
{
    /// <summary>The whole picture. Since 0.2.0-dev.32.14.</summary>
    public static RenderCaptureArea Whole => new(0, 0, 1, 1);

    /// <summary>The largest part of a <paramref name="pictureWidth"/> x <paramref name="pictureHeight"/> picture with the
    /// texture's aspect ratio (<paramref name="textureWidth"/> x <paramref name="textureHeight"/>), centred: a capture into it
    /// is not stretched. Since 0.2.0-dev.32.14.</summary>
    public static RenderCaptureArea Centered(float pictureWidth, float pictureHeight, int textureWidth, int textureHeight)
    {
        if (!(pictureWidth > 0) || !(pictureHeight > 0) || textureWidth <= 0 || textureHeight <= 0) return Whole;
        var picture = pictureWidth / pictureHeight;
        var texture = (float)textureWidth / textureHeight;
        if (!float.IsFinite(picture) || !float.IsFinite(texture)) return Whole;
        if (texture < picture)
        {
            var w = texture / picture;
            return new((1 - w) / 2, 0, (1 + w) / 2, 1);
        }
        var h = picture / texture;
        return new(0, (1 - h) / 2, 1, (1 + h) / 2);
    }

    internal bool Valid => Unit(X0) && Unit(Y0) && Unit(X1) && Unit(Y1) && X1 > X0 && Y1 > Y0;
    private static bool Unit(float v) => float.IsFinite(v) && v >= 0 && v <= 1;
}

/// <summary><see cref="Render.TextureStats"/>: the render textures of every mod. Since 0.2.0-dev.32.14.</summary>
/// <param name="Available">Textures and captures work now (<see cref="Render.TextureCapability"/>'s native side).</param>
/// <param name="Live">Live textures, all mods.</param>
/// <param name="Pending">Captures waiting for one of Kiln's overlay frames.</param>
/// <param name="Bytes">GPU and read-back memory the textures hold.</param>
/// <param name="Captures">Captures recorded since the game started.</param>
/// <param name="Deferred">Overlay frames in which a due capture had to wait for the budget.</param>
/// <param name="Detail">Why render textures are off, in words; empty when they work. Never null.</param>
public readonly record struct RenderTextureStats(bool Available, int Live, int Pending, long Bytes, long Captures, long Deferred, string Detail);

/// <summary>A picture Kiln keeps on the GPU for a mod (since 0.2.0-dev.32.14), filled by captures of the game's presented
/// frame: the 3D view with the game's HUD and menus, and Kiln's screen effects when they show; never Kiln's own overlay
/// (windows, HUD lines, render-event drawings). Draw it with <see cref="Image"/> anywhere a <see cref="UiImage"/> draws
/// (<see cref="UiDraw.Image(UiImage, float, float)"/>, <see cref="RenderDraw.Image(UiImage, float, float, float, float, Color?)"/>,
/// <see cref="RenderDraw.ImageQuad(UiImage, System.Numerics.Vector2, System.Numerics.Vector2, System.Numerics.Vector2, System.Numerics.Vector2, Color?)"/>
/// and on a plane in the world with <see cref="WorldDraw.Image"/>); it draws nothing until <see cref="State"/> is Ready.
/// It belongs to the calling mod: its unload disposes it, and it also ends when the client world it was made in stops or
/// another starts. Where there are no render textures it is Unavailable and <see cref="Detail"/> says why; past a limit it
/// is Failed. Every member works on any thread.</summary>
[ClientOnly]
public sealed unsafe class RenderTexture : IDisposable
{
    private readonly object _lock = new();
    private readonly RenderNative.TableV6* _table;
    private ulong _handle;
    private RenderNative.TextureInfo _info;
    private string _detail;
    private bool _disposed;
    internal ModContext? Owner { get; }
    internal bool Disposed => Volatile.Read(ref _disposed);
    /// <summary>The native texture handle (texture_create's), 0 once disposed or when it never had one.</summary>
    internal ulong NativeHandle { get { lock (_lock) return _disposed ? 0 : _handle; } }

    internal RenderTexture(RenderNative.TableV6* table, ulong handle, int width, int height, string displayName, ModContext? owner,
        string detail)
    {
        _table = table;
        _handle = handle;
        Owner = owner;
        DisplayName = displayName;
        Width = width;
        Height = height;
        _detail = detail;
        _info = new() { Size = (uint)sizeof(RenderNative.TextureInfo), State = (uint)RenderTextureState.Unavailable,
            Reason = (uint)RenderTextureReason.NoBackend, Width = (uint)width, Height = (uint)height };
        ulong image = 0;
        if (table != null && handle != 0 && table->TextureImage(handle, &image) != 0) image = 0;
        Image = new UiImage { Handle = image, Width = width, Height = height, KilnOwned = true };
    }

    /// <summary>A late call's texture (since 1.0): Ended because its mod unloaded, as the unload ends a texture it made; no
    /// native texture, never drawn, not kept.</summary>
    internal static RenderTexture OfUnloadedMod(int width, int height, string displayName)
    {
        var t = new RenderTexture(null, 0, width, height, displayName, null, UiModCalls.Unloaded);
        t._info.State = (uint)RenderTextureState.Ended;
        t._info.Reason = (uint)RenderTextureReason.OwnerUnloaded;
        return t;
    }

    /// <summary>The name given at creation, or "Render texture WxH". Never null. Since 0.2.0-dev.32.14.</summary>
    public string DisplayName { get; }
    /// <summary>Width in pixels (1..4096), fixed at creation. Since 0.2.0-dev.32.14.</summary>
    public int Width { get; }
    /// <summary>Height in pixels (1..4096), fixed at creation. Since 0.2.0-dev.32.14.</summary>
    public int Height { get; }

    /// <summary>The image to draw: Kiln's (its Dispose does nothing), the same object for the texture's life. It draws
    /// the newest completed capture, and nothing before the first or once the texture ended. Since 0.2.0-dev.32.14.</summary>
    public UiImage Image { get; }

    private RenderNative.TextureInfo Read()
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
        RenderNative.TextureInfo info = default;
        info.Size = (uint)sizeof(RenderNative.TextureInfo);
        if (_table->TextureInfoOf(_handle, &info) == 0)
        {
            _info = info;
            _detail = RenderNative.Text(info.Detail, 128);
        }
        else
        {
            _info.State = (uint)RenderTextureState.Ended;
            _info.Reason = (uint)RenderTextureReason.Released;
            _detail = "the texture's native record is gone (texture_clear)";
        }
    }

    /// <summary>The current state, also after disposal. Since 0.2.0-dev.32.14.</summary>
    public RenderTextureState State => (RenderTextureState)Read().State;
    /// <summary>Why the texture is in its state (None when Ready or freshly Waiting). Since 0.2.0-dev.32.14.</summary>
    public RenderTextureReason Reason => (RenderTextureReason)Read().Reason;
    /// <summary>The last capture request's refusal (None: accepted). Since 0.2.0-dev.32.14.</summary>
    public RenderTextureReason LastRefusal => (RenderTextureReason)Read().Refusal;
    /// <summary>Why, in words; empty when nothing is wrong. Never null. Since 0.2.0-dev.32.14.</summary>
    public string Detail { get { lock (_lock) { Refresh(); return _detail; } } }
    /// <summary>Captures completed into it. Since 0.2.0-dev.32.14.</summary>
    public long Captures => (long)Read().Captures;
    /// <summary>The overlay frame (present count) of the last completed capture; 0 before the first. Since 0.2.0-dev.32.14.</summary>
    public ulong Frame => Read().Frame;
    /// <summary>A capture waits for one of Kiln's overlay frames. Since 0.2.0-dev.32.14.</summary>
    public bool Pending => (Read().Flags & RenderNative.TexturePending) != 0;
    /// <summary>A repeating capture is on (<see cref="CaptureEvery"/>). Since 0.2.0-dev.32.14.</summary>
    public bool Repeating => (Read().Flags & RenderNative.TextureRepeating) != 0;
    /// <summary>Kiln's screen pass (its effects, the blurred backdrop behind Kiln's menus) drew over the last captured
    /// frame. Since 0.2.0-dev.32.14.</summary>
    public bool Covered => (Read().Flags & RenderNative.TextureCovered) != 0;
    /// <summary>The last capture's pixels can be read (<see cref="ReadPixels"/>; asked with readBack). Since 0.2.0-dev.32.14.</summary>
    public bool PixelsReady => (Read().Flags & RenderNative.TexturePixels) != 0;
    /// <summary>The picture the texture holds now comes from a world capture (<see cref="CaptureWorld"/>): the world before
    /// the game's HUD and Kiln's overlay, in Kiln's own 8-bit sRGB format whatever the swapchain. A waiting capture changes it
    /// only when it completes: after <see cref="CaptureWorld"/> it stays false while the texture still holds an earlier
    /// presented picture (HUD included) or none, so Ready together with WorldCapture means a picture without the HUD.
    /// Since 0.2.0-dev.33.3.</summary>
    public bool WorldCapture => (Read().Flags & RenderNative.TextureWorldCapture) != 0;

    /// <summary>Asks for one capture of <paramref name="area"/> (default: the whole picture) at Kiln's next overlay frame
    /// (a frame the budget has room for), replacing a waiting or repeating one. <paramref name="readBack"/> also copies the
    /// pixels back for <see cref="ReadPixels"/> (counted in the memory budget). Returns None when it was queued, else the
    /// refusal (also <see cref="LastRefusal"/>; <see cref="Detail"/> says why). Since 0.2.0-dev.32.14.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The area is not inside 0..1 or is empty.</exception>
    /// <exception cref="ObjectDisposedException">The texture was disposed.</exception>
    public RenderTextureReason Capture(RenderCaptureArea? area = null, bool readBack = false) =>
        Request(area, readBack ? RenderNative.CaptureReadBack : 0, 0);

    /// <summary>Like <see cref="Capture(RenderCaptureArea?, bool)"/>, again every <paramref name="interval"/> (16 ms to one
    /// hour) until <see cref="StopCapturing"/>, another request or the texture's end: a live picture at that rate, as far as
    /// the budget allows. Since 0.2.0-dev.32.14.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The interval or the area is out of range.</exception>
    /// <exception cref="ObjectDisposedException">The texture was disposed.</exception>
    public RenderTextureReason CaptureEvery(TimeSpan interval, RenderCaptureArea? area = null, bool readBack = false)
    {
        if (interval < TimeSpan.FromMilliseconds(16) || interval > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "the interval is 16 ms to one hour");
        return Request(area, RenderNative.CaptureRepeat | (readBack ? RenderNative.CaptureReadBack : 0), (uint)interval.TotalMilliseconds);
    }

    /// <summary>Asks for one capture of the world before the game draws its HUD (and before Kiln's overlay, mods' UI
    /// included): <paramref name="area"/> of the game's rendered scene (default: all of it), copied in the game's own frame
    /// where its upscaler pass reads the scene, ready at the frame after it (<see cref="WorldCapture"/>). Replaces a
    /// waiting or repeating capture. Refused with <see cref="RenderTextureReason.NoWorldSource"/> where there is no such
    /// picture (anti-aliasing that does not upscale, no world drawn, an unknown game build: <see cref="Render.WorldCaptureAvailable"/>);
    /// never a copy of the presented picture instead. <paramref name="readBack"/> as for
    /// <see cref="Capture(RenderCaptureArea?, bool)"/>. A presented picture the texture holds stays shown (and readable)
    /// until the world picture replaces it, and stays when the world capture is refused or stopped first. Returns None when
    /// it was queued, else the refusal. Since 0.2.0-dev.33.3.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The area is not inside 0..1 or is empty.</exception>
    /// <exception cref="ObjectDisposedException">The texture was disposed.</exception>
    public RenderTextureReason CaptureWorld(RenderCaptureArea? area = null, bool readBack = false) =>
        Request(area, RenderNative.CaptureWorld | (readBack ? RenderNative.CaptureReadBack : 0), 0);

    /// <summary>Like <see cref="CaptureWorld"/>, again every <paramref name="interval"/> (16 ms to one hour) until
    /// <see cref="StopCapturing"/>, another request or the texture's end: a live picture of the world without the HUD.
    /// A frame with no such picture ends the repeat with <see cref="RenderTextureReason.NoWorldSource"/> (the picture
    /// already in it stays). Since 0.2.0-dev.33.3.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The interval or the area is out of range.</exception>
    /// <exception cref="ObjectDisposedException">The texture was disposed.</exception>
    public RenderTextureReason CaptureWorldEvery(TimeSpan interval, RenderCaptureArea? area = null, bool readBack = false)
    {
        if (interval < TimeSpan.FromMilliseconds(16) || interval > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "the interval is 16 ms to one hour");
        return Request(area, RenderNative.CaptureWorld | RenderNative.CaptureRepeat | (readBack ? RenderNative.CaptureReadBack : 0),
            (uint)interval.TotalMilliseconds);
    }

    /// <summary>Cancels the waiting or repeating capture; the picture already in it stays. Since 0.2.0-dev.32.14.</summary>
    public void StopCapturing()
    {
        lock (_lock)
        {
            if (_disposed || _handle == 0 || _table == null) return;
            RenderNative.Capture c = default;
            c.Size = (uint)sizeof(RenderNative.Capture);
            c.Flags = RenderNative.CaptureStop;
            _table->TextureCapture(_handle, &c);
        }
    }

    private RenderTextureReason Request(RenderCaptureArea? area, uint flags, uint intervalMs)
    {
        var a = area ?? RenderCaptureArea.Whole;
        if (!a.Valid) throw new ArgumentOutOfRangeException(nameof(area), a, "the area is inside 0..1 and not empty");
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_handle == 0 || _table == null)
            {
                _info.Refusal = _info.Reason;
                return (RenderTextureReason)_info.Reason;
            }
            RenderNative.Capture c = default;
            c.Size = (uint)sizeof(RenderNative.Capture);
            c.Flags = flags;
            (c.X0, c.Y0, c.X1, c.Y1) = (a.X0, a.Y0, a.X1, a.Y1);
            c.IntervalMs = intervalMs;
            var rc = _table->TextureCapture(_handle, &c);
            Refresh();
            if (rc == 0) return RenderTextureReason.None;
            if (rc == 1) throw new ArgumentOutOfRangeException(nameof(area), a, "kiln.render refused the capture's values");
            return _info.Refusal != 0 ? (RenderTextureReason)_info.Refusal
                : _info.Reason != 0 ? (RenderTextureReason)_info.Reason : RenderTextureReason.Released;
        }
    }

    /// <summary>The last capture's pixels (asked with readBack): <see cref="Width"/> x <see cref="Height"/> x 4 bytes of
    /// 8-bit sRGB RGBA, rows top down, alpha 255 (an HDR picture is mapped to SDR, highlights clipped). Null while none are
    /// ready (<see cref="PixelsReady"/>). Since 0.2.0-dev.32.14.</summary>
    public byte[]? ReadPixels()
    {
        var pixels = new byte[Width * Height * 4];
        return TryReadPixels(pixels) ? pixels : null;
    }

    /// <summary><see cref="ReadPixels"/> into <paramref name="rgba"/> (at least <see cref="Width"/> x <see cref="Height"/>
    /// x 4 bytes); false while none are ready. Since 0.2.0-dev.32.14.</summary>
    /// <exception cref="ArgumentException"><paramref name="rgba"/> is too small.</exception>
    public bool TryReadPixels(Span<byte> rgba)
    {
        var need = Width * Height * 4;
        if (rgba.Length < need) throw new ArgumentException($"the texture's pixels take {need} bytes", nameof(rgba));
        lock (_lock)
        {
            if (_disposed || _handle == 0 || _table == null) return false;
            nuint bytes = 0;
            fixed (byte* p = rgba) return _table->TextureRead(_handle, p, (nuint)rgba.Length, &bytes) == 0;
        }
    }

    /// <summary>Ends the texture now; its GPU image goes once no frame in flight uses it. Idempotent; also called when the
    /// mod unloads. Since 0.2.0-dev.32.14.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            Refresh();
            _disposed = true;
            if (_handle != 0 && _table != null) _table->TextureRelease(_handle);
            _handle = 0;
            if (_info.State is not ((uint)RenderTextureState.Failed or (uint)RenderTextureState.Unavailable or (uint)RenderTextureState.Ended))
            {
                _info.State = (uint)RenderTextureState.Ended;
                _info.Reason = (uint)RenderTextureReason.Released;
                _detail = "the texture was released";
            }
            _info.Flags = 0;
        }
    }

    internal static void ValidateSize(int width, int height)
    {
        if (width is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(width), width, "a render texture's width is 1..4096");
        if (height is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(height), height, "a render texture's height is 1..4096");
    }
}

public static partial class Render
{
    /// <summary>Render textures and frame capture (<see cref="CreateTexture"/>): available on a game client once Kiln's
    /// overlay draws with Vulkan on the game's device and the game's swapchain can be copied; pending before that,
    /// unavailable with the reason otherwise (<see cref="Capabilities.Why"/>). Since 0.2.0-dev.32.14.</summary>
    public const string TextureCapability = "ui.render_texture";

    /// <summary>Images on planes in the world (<see cref="WorldDraw.Image"/>) and four-cornered image draws
    /// (<see cref="RenderDraw.ImageQuad(UiImage, System.Numerics.Vector2, System.Numerics.Vector2, System.Numerics.Vector2, System.Numerics.Vector2, Color?)"/>):
    /// kiln.render v6 with Kiln's overlay. A world image also needs the camera (render.camera). Since 0.2.0-dev.32.14.</summary>
    public const string WorldImageCapability = "ui.world_image";

    /// <summary>World captures (<see cref="RenderTexture.CaptureWorld"/>): the picture of the world before the game's
    /// HUD, read where the game's upscaler pass reads its scene colour (a game client; the game build's site known to
    /// sigdb). Needs <see cref="TextureCapability"/> too. Since 0.2.0-dev.33.3.</summary>
    public const string WorldCaptureCapability = "render.capture_world";

    /// <summary><see cref="WorldCaptureCapability"/> and <see cref="TextureCapability"/> are available now (a frame without
    /// an upscaler pass still refuses a capture: <see cref="RenderTextureReason.NoWorldSource"/>). Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public static bool WorldCaptureAvailable => Capabilities.Is(WorldCaptureCapability) && Capabilities.Is(TextureCapability);

    /// <summary><see cref="TextureCapability"/> is available now. Since 0.2.0-dev.32.14.</summary>
    [AnyThread]
    public static bool TexturesAvailable => Capabilities.Is(TextureCapability);

    /// <summary><see cref="WorldImageCapability"/> is available now. Since 0.2.0-dev.32.14.</summary>
    [AnyThread]
    public static bool WorldImagesAvailable => Capabilities.Is(WorldImageCapability);

    /// <summary>A render texture of <paramref name="width"/> x <paramref name="height"/> pixels (1..4096 each) for the
    /// calling mod (since 0.2.0-dev.32.14). Never null: where render textures do not work it is Unavailable, past a limit
    /// (16 a mod, 64 in all, 128 MiB a mod, 512 MiB in all) Failed, and <see cref="RenderTexture.Detail"/> says why.
    /// Dispose it when done; the mod's unload does too. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// gets a texture that has already Ended, with the reason OwnerUnloaded (its Detail "the mod has unloaded"), and that Kiln
    /// does not keep (since 1.0). Any thread.</summary>
    /// <param name="width">Width in pixels, 1..4096.</param>
    /// <param name="height">Height in pixels, 1..4096.</param>
    /// <param name="displayName">A name for logs and tools; null: "Render texture WxH".</param>
    /// <exception cref="ArgumentOutOfRangeException">A size is out of range.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
    [AnyThread]
    public static unsafe RenderTexture CreateTexture(int width, int height, string? displayName = null)
    {
        RenderTexture.ValidateSize(width, height);
        var name = string.IsNullOrWhiteSpace(displayName) ? $"Render texture {width}x{height}" : displayName;
        // a late call: an Ended texture (OwnerUnloaded) Kiln does not keep, not even as Kiln's own
        if (!UiModCalls.TryCaller("Render.CreateTexture", out var owner)) return RenderTexture.OfUnloadedMod(width, height, name);
        UiModCalls.RequireAlive(owner);
        UiCaps.Rows.Ensure();
        var table = UiNative.Available ? RenderNative.T6 : null;
        ulong handle = 0;
        var detail = !UiNative.Available ? "Kiln's overlay (kiln.ui) is not here"
            : RenderNative.Available ? "kiln.render has no render textures (older than 0.2.0-dev.32.14)" : "kiln.render is not here";
        if (table != null)
        {
            var rc = table->TextureCreate(UiModCalls.OwnerId(owner), (uint)width, (uint)height, &handle);
            if (rc == 6)
            {
                UiModCalls.Refuse(owner);
                return RenderTexture.OfUnloadedMod(width, height, name);
            }
            if (rc != 0 || handle == 0)
            {
                handle = 0;
                detail = $"kiln.render could not make a render texture (result {rc})";
            }
        }
        var texture = new RenderTexture(handle != 0 ? table : null, handle, width, height, name, owner, detail);
        UiEngine.TrackTexture(texture);
        return texture;
    }

    /// <summary>Every mod's render textures together, and why they are off; null without kiln.render v6. Since 0.2.0-dev.32.14.</summary>
    [AnyThread]
    public static unsafe RenderTextureStats? TextureStats
    {
        get
        {
            if (RenderNative.ReadTextureStatus() is not { } s) return null;
            return new RenderTextureStats(s.Available != 0, (int)s.Live, (int)s.Pending, (long)s.Bytes, (long)s.Captures,
                (long)s.Deferred, RenderNative.Text(s.Detail, 128));
        }
    }
}
