// SPDX-License-Identifier: MIT
// kiln.render v6's render textures in C# (0.2.0-dev.32.14, native/core/abi/services/kiln_render.h): Render.CreateTexture,
// RenderTexture and its captures of the game's picture; world captures (0.2.0-dev.33.3: the picture of the world before the
// game's HUD, docs/kiln/services/scene-textures-and-surfaces.md). The idea (a picture of the game's frame, shown on a plane in the
// world) follows GreeneyeDS' Town Portals (MIT, town-portals-enshrouded); see docs/kiln/services/render-textures.md.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>The progress of one local photo. Since 1.0.</summary>
public enum PhotoState
{
    /// <summary>No photo has been requested.</summary>
    Idle = 0,
    /// <summary>The local character is hidden while the view settles.</summary>
    Settling = 1,
    /// <summary>The copy is waiting for a submitted overlay frame.</summary>
    Recorded = 2,
    /// <summary>The photo was published to the texture.</summary>
    Ready = 3,
    /// <summary>Another photo is active or this texture already has work pending.</summary>
    Busy = 4,
    /// <summary>The world, owner, renderer or required hooks are unavailable.</summary>
    Unavailable = 5,
    /// <summary>Three seconds passed without a complete photo.</summary>
    TimedOut = 6,
    /// <summary>The photo ended before publication.</summary>
    Cancelled = 7,
    /// <summary>The pre-HUD picture was unavailable.</summary>
    NoWorldSource = 8,
}

/// <summary>The result of taking or checking a photo of the player's view. Since 1.0.</summary>
public sealed class PhotoReading
{
    internal PhotoReading(RenderNative.Photo p)
    {
        State = (PhotoState)p.State;
        Generation = p.Generation;
        Frame = p.Frame;
        Frames = p.Frames;
        ReadyMilliseconds = p.ReadyMs;
        ElapsedMilliseconds = p.ElapsedMs;
        Body = p.Body != 0;
        Equipment = p.Equipment != 0;
        Unequipped = p.Unequipped != 0;
        DisplayName = State.ToString();
    }

    /// <summary>The result of the request or the last progress check.</summary>
    public PhotoState State { get; }
    /// <summary>The accepted request number, or zero for no request.</summary>
    public ulong Generation { get; }
    /// <summary>The primary frame copied, or zero before recording.</summary>
    public ulong Frame { get; }
    /// <summary>Consecutive ready frames.</summary>
    public uint Frames { get; }
    /// <summary>How long the view has stayed ready in milliseconds.</summary>
    public uint ReadyMilliseconds { get; }
    /// <summary>Milliseconds since the photo began, frozen when it ends.</summary>
    public uint ElapsedMilliseconds { get; }
    /// <summary>The last check saw the local body hide call.</summary>
    public bool Body { get; }
    /// <summary>The last check saw the local equipment hide call.</summary>
    public bool Equipment { get; }
    /// <summary>A client query confirmed no equipment was linked to the player.</summary>
    public bool Unequipped { get; }
    /// <summary>A readable name for this state, never null.</summary>
    public string DisplayName { get; }
}

/// <summary>A <see cref="RenderTexture"/>'s state. Since 0.2.0-dev.32.14.</summary>
public enum RenderTextureState
{
    /// <summary>No picture yet, or the last one is stale (<see cref="RenderTexture.Reason"/> says why). Since 0.2.0-dev.32.14.</summary>
    Waiting = 0,
    /// <summary>A captured picture is in it and draws. Since 0.2.0-dev.32.14.</summary>
    Ready = 1,
    /// <summary>Terminal: disposed, its mod unloaded, the world changed, or the game's graphics device went away. Since 0.2.0-dev.32.14.</summary>
    Ended = 2,
    /// <summary>Terminal: refused at creation (<see cref="RenderTextureReason.ImageLimit"/>) or a capture's GPU image could
    /// not be made. Since 0.2.0-dev.32.14.</summary>
    Failed = 3,
    /// <summary>No render textures here (a dedicated server, Kiln's overlay off, an older Kiln). Since 0.2.0-dev.32.14.</summary>
    Unavailable = 4,
}

/// <summary>Why a <see cref="RenderTexture"/> is in its state, or why a capture
/// (<see cref="RenderTexture.Capture(RenderCaptureArea?, bool)"/>) or a picture
/// (<see cref="RenderTexture.SetPixels"/>, <see cref="RenderTexture.SetPng"/>) was refused. Since 0.2.0-dev.32.14.</summary>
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
    /// <summary>The graphics card has no memory left. A capture's image or read-back buffer: the texture failed. A picture
    /// your mod set (since 0.2.0-dev.33.42): only that one is refused, and the picture that shows stays. Since 0.2.0-dev.32.14.</summary>
    GpuMemory = 9,
    /// <summary>Not given since 0.2.0-dev.33.42: a mod may hold more than the 16 live render textures Kiln was tested with, and the log
    /// says so once. Before, the texture failed. Since 0.2.0-dev.32.14.</summary>
    OwnerLimit = 10,
    /// <summary>Not given since 0.2.0-dev.33.42: more than the 64 live render textures Kiln was tested with, all mods together, may
    /// exist. Before, the texture failed. Since 0.2.0-dev.32.14.</summary>
    TotalLimit = 11,
    /// <summary>This computer has no memory left for the picture your mod set: it is refused, and the picture that shows
    /// stays. Before 0.2.0-dev.33.42 it meant over 128 MiB a mod or 512 MiB in all: now only a line in the log. Since 0.2.0-dev.32.14.</summary>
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
    /// <summary>A photo holds this texture. Since 1.0.</summary>
    PhotoBusy = 16,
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
        RenderTextureReason.MemoryLimit => "Out of memory",
        RenderTextureReason.PictureChanged => "The picture format changed",
        RenderTextureReason.ImageLimit => "The overlay's image limit",
        RenderTextureReason.NoWorldSource => "No picture of the world before the HUD",
        RenderTextureReason.PhotoBusy => "A photo is using this texture",
        _ => $"Reason {(int)reason}",
    };
}

/// <summary>What a <see cref="RenderTexture"/> shows now (<see cref="RenderTexture.Content"/>). Since 0.2.0-dev.33.42.</summary>
public enum RenderTextureContent
{
    /// <summary>No picture yet, or the texture ended. Since 0.2.0-dev.33.42.</summary>
    Empty = 0,
    /// <summary>A capture of the game's presented picture (<see cref="RenderTexture.Capture"/>). Since 0.2.0-dev.33.42.</summary>
    Picture = 1,
    /// <summary>A world capture (<see cref="RenderTexture.CaptureWorld"/>): the world before the game's HUD. Since 0.2.0-dev.33.42.</summary>
    World = 2,
    /// <summary>Pixels a mod set (<see cref="RenderTexture.SetPixels"/> or <see cref="RenderTexture.SetPng"/>). Since 0.2.0-dev.33.42.</summary>
    Pixels = 3,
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
/// <param name="Pending">Textures with a capture, or since 0.2.0-dev.33.42 a picture a mod set, waiting for one of Kiln's overlay frames.</param>
/// <param name="Bytes">Graphics memory the textures hold, with their read-back buffers and the buffers pictures go through.</param>
/// <param name="Captures">Captures recorded since the game started (pictures mods set are not counted).</param>
/// <param name="Deferred">Overlay frames in which a due capture or picture had to wait for the budget.</param>
/// <param name="Detail">Why render textures are off, in words; empty when they work. Never null.</param>
public readonly record struct RenderTextureStats(bool Available, int Live, int Pending, long Bytes, long Captures, long Deferred, string Detail);

/// <summary>A picture Kiln keeps on the GPU for a mod (since 0.2.0-dev.32.14), filled by captures of the game's presented
/// frame: the 3D view with the game's HUD and menus, and Kiln's screen effects when they show; never Kiln's own overlay
/// (windows, HUD lines, render-event drawings). Or, since 0.2.0-dev.33.42, by the mod's own pictures (<see cref="SetPng"/>,
/// <see cref="SetPixels"/>). Draw it with <see cref="Image"/> anywhere a <see cref="UiImage"/> draws
/// (<see cref="UiDraw.Image(UiImage, float, float)"/>, <see cref="RenderDraw.Image(UiImage, float, float, float, float, Color?)"/>,
/// <see cref="RenderDraw.ImageQuad(UiImage, System.Numerics.Vector2, System.Numerics.Vector2, System.Numerics.Vector2, System.Numerics.Vector2, Color?)"/>
/// and on a plane in the world with <see cref="WorldDraw.Image"/>); it draws nothing until <see cref="State"/> is Ready.
/// It belongs to the calling mod: its unload disposes it, and it also ends when the client world it was made in stops or
/// another starts. Where there are no render textures it is Unavailable, and with every overlay image of Kiln in use it is
/// Failed; <see cref="Detail"/> says why. Every member works on any thread.</summary>
[ClientOnly]
public sealed unsafe partial class RenderTexture : IDisposable
{
    private readonly object _lock = new();
    private readonly RenderNative.TableV6* _table;
    private ulong _handle;
    private RenderNative.TextureInfo _info;
    private string _detail;
    private bool _disposed;
    private bool _noUploads;  // the last request was a picture, and kiln.render is older than they are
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
    /// the newest completed capture or the newest picture set, and nothing before the first or once the texture ended.
    /// Since 0.2.0-dev.32.14.</summary>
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
            if (_noUploads) info.Refusal = (uint)RenderTextureReason.NoBackend;
            _info = info;
            _detail = _noUploads ? "kiln.render takes no pictures from mods (older than 0.2.0-dev.33.42)" : RenderNative.Text(info.Detail, 128);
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
    /// <summary>Why the last capture asked for, or the last picture set, was refused (None: it was not). Since 0.2.0-dev.32.14.</summary>
    public RenderTextureReason LastRefusal => (RenderTextureReason)Read().Refusal;
    /// <summary>Why, in words; empty when nothing is wrong. Never null. Since 0.2.0-dev.32.14.</summary>
    public string Detail { get { lock (_lock) { Refresh(); return _detail; } } }
    /// <summary>Captures completed into it. Since 0.2.0-dev.32.14.</summary>
    public long Captures => (long)Read().Captures;
    /// <summary>The overlay frame (present count) of the last completed capture; 0 before the first. Since 0.2.0-dev.32.14.</summary>
    public ulong Frame => Read().Frame;
    /// <summary>A capture, or a picture the mod set, waits for one of Kiln's overlay frames. Since 0.2.0-dev.32.14.</summary>
    public bool Pending => (Read().Flags & RenderNative.TexturePending) != 0;
    /// <summary>A repeating capture is on (<see cref="CaptureEvery"/>). Since 0.2.0-dev.32.14.</summary>
    public bool Repeating => (Read().Flags & RenderNative.TextureRepeating) != 0;
    /// <summary>Kiln's screen pass (its effects, the blurred backdrop behind Kiln's menus) drew over the last captured
    /// frame. Since 0.2.0-dev.32.14.</summary>
    public bool Covered => (Read().Flags & RenderNative.TextureCovered) != 0;
    /// <summary>The pixels of the picture it shows can be read (<see cref="ReadPixels"/>; asked with readBack). Since 0.2.0-dev.32.14.</summary>
    public bool PixelsReady => (Read().Flags & RenderNative.TexturePixels) != 0;
    /// <summary>The picture the texture holds now comes from a world capture (<see cref="CaptureWorld"/>): the world before
    /// the game's HUD and Kiln's overlay, in Kiln's own 8-bit sRGB format whatever the swapchain. A waiting capture changes it
    /// only when it completes: after <see cref="CaptureWorld"/> it stays false while the texture still holds an earlier
    /// presented picture (HUD included) or none, so Ready together with WorldCapture means a picture without the HUD.
    /// Since 0.2.0-dev.33.3.</summary>
    public bool WorldCapture => (Read().Flags & RenderNative.TextureWorldCapture) != 0;

    /// <summary>What the texture shows now: Empty, a capture's Picture or World, or the mod's own Pixels
    /// (<see cref="SetPixels"/> / <see cref="SetPng"/>). Since 0.2.0-dev.33.42.</summary>
    public RenderTextureContent Content
    {
        get
        {
            var reads = ReadReads();
            return reads is { } r ? (RenderTextureContent)r.Content : RenderTextureContent.Empty;
        }
    }

    /// <summary>The picture's mip levels: 0 while it holds nothing, 1 without mipmaps (a capture's picture has none),
    /// the chain's count once <see cref="SetPixels"/> or <see cref="SetPng"/> asked for them. Since 0.2.0-dev.33.42.</summary>
    public int MipLevels
    {
        get
        {
            var reads = ReadReads();
            return reads is { } r ? (int)r.MipLevels : 0;
        }
    }

    /// <summary>The memory it holds now, in bytes: on the graphics card, for read-back, and for a picture on its way. Since 0.2.0-dev.33.42.</summary>
    public long MemoryBytes
    {
        get
        {
            var reads = ReadReads();
            return reads is { } r ? (long)r.MemoryBytes : 0;
        }
    }

    private RenderNative.TextureReads? ReadReads()
    {
        lock (_lock)
        {
            if (_disposed || _handle == 0) return null;
            if (RenderNative.TU != null) return RenderNative.ReadTextureReads(_handle);
            Refresh();  // an older kiln.render: what it shows is a capture
            if (_info.State != (uint)RenderTextureState.Ready) return null;
            var world = (_info.Flags & RenderNative.TextureWorldCapture) != 0;
            return new() { Content = world ? RenderNative.TextureContentWorld : RenderNative.TextureContentPicture, MipLevels = 1 };
        }
    }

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

    /// <summary>Take one pre-HUD picture while hiding this player's body and equipment on their own
    /// screen for up to three seconds. Keep the texture alive and check <see cref="ReadPhoto"/> until
    /// it is ready. Only the mod that made the texture can ask. Since 1.0.</summary>
    /// <param name="area">The area of the scene to copy, or the whole picture.</param>
    /// <param name="readBack">Also copy pixels for <see cref="ReadPixels"/>.</param>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public PhotoReading CapturePhoto(RenderCaptureArea? area = null, bool readBack = false)
    {
        if (!ModContext.TryCaller("RenderTexture.CapturePhoto", Assembly.GetCallingAssembly(), out var mod))
            return PhotoUnavailable();
        var a = area ?? RenderCaptureArea.Whole;
        if (!a.Valid) throw new ArgumentOutOfRangeException(nameof(area));
        RenderNative.Capture request = new() { Size = (uint)sizeof(RenderNative.Capture),
            Flags = readBack ? RenderNative.CaptureReadBack : 0, X0 = a.X0, Y0 = a.Y0, X1 = a.X1, Y1 = a.Y1 };
        return Photo(mod, &request);
    }

    /// <summary>Read the last photo's result without starting a capture or hiding anything. Since 1.0.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public PhotoReading ReadPhoto() =>
        ModContext.TryReader("RenderTexture.ReadPhoto", Assembly.GetCallingAssembly(), out var mod)
            ? Photo(mod, null) : PhotoUnavailable();

    /// <summary>Stop this texture's photo immediately and keep the previous picture. Since 1.0.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public PhotoReading CancelPhoto()
    {
        if (!ModContext.TryCaller("RenderTexture.CancelPhoto", Assembly.GetCallingAssembly(), out var mod))
            return PhotoUnavailable();
        RenderNative.Capture request = new() { Size = (uint)sizeof(RenderNative.Capture), Flags = RenderNative.CaptureStop };
        return Photo(mod, &request);
    }

    private static PhotoReading PhotoUnavailable() => new(new RenderNative.Photo { State = (uint)PhotoState.Unavailable });

    private PhotoReading Photo(ModContext? mod, RenderNative.Capture* request)
    {
        var owner = UiModCalls.OwnerId(mod);
        if (owner == 0 || owner != UiModCalls.OwnerId(Owner)) return PhotoUnavailable();
        lock (_lock)
        {
            var table = (RenderNative.TablePhotos*)_table;
            if (_disposed || _handle == 0 || table == null || ((RenderNative.Table*)table)->Header.Size < sizeof(RenderNative.TablePhotos)
                || table->TexturePhoto == null) return PhotoUnavailable();
            RenderNative.Photo p = new() { Size = (uint)sizeof(RenderNative.Photo) };
            return table->TexturePhoto(owner, _handle, request, &p) == 0 ? new(p) : PhotoUnavailable();
        }
    }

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
            _noUploads = false;
            var rc = _table->TextureCapture(_handle, &c);
            Refresh();
            if (rc == 0) return RenderTextureReason.None;
            if (rc == 1) throw new ArgumentOutOfRangeException(nameof(area), a, "kiln.render refused the capture's values");
            return _info.Refusal != 0 ? (RenderTextureReason)_info.Refusal
                : _info.Reason != 0 ? (RenderTextureReason)_info.Reason : RenderTextureReason.Released;
        }
    }

    /// <summary>The pixels of the picture it shows (asked with readBack): <see cref="Width"/> x <see cref="Height"/> x 4 bytes
    /// of 8-bit sRGB RGBA, rows top down. A capture's alpha is 255 (an HDR picture is mapped to SDR, highlights clipped); a
    /// picture your mod set (since 0.2.0-dev.33.42) comes back as it was, with its own alpha. Null while none are ready
    /// (<see cref="PixelsReady"/>). Since 0.2.0-dev.32.14.</summary>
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
        ulong handle;
        lock (_lock)
        {
            if (_disposed || _handle == 0 || _table == null) return false;
            handle = _handle;
        }
        // without the lock, which the draws take every frame: a big picture takes a while. Disposed meanwhile: false
        nuint bytes = 0;
        fixed (byte* p = rgba) return _table->TextureRead(handle, p, (nuint)rgba.Length, &bytes) == 0;
    }

    /// <summary>Puts your mod's own picture on the texture: 8-bit sRGB RGBA, straight alpha, rows top down, exactly
    /// <see cref="Width"/> x <see cref="Height"/> x 4 bytes. Returns None when it was taken: the picture before it stays until
    /// this one is on the graphics card, usually at the next overlay frame. Otherwise the refusal (also
    /// <see cref="LastRefusal"/>; <see cref="Detail"/> says why). A set replaces a waiting or repeating capture, and a later
    /// capture replaces the picture. The copy and the mipmaps are made on the calling thread: set big pictures from a worker;
    /// the game and your draws go on meanwhile. Since 0.2.0-dev.33.42.</summary>
    /// <param name="rgba">The pixels. Kiln copies them: the memory is yours again when the call returns.</param>
    /// <param name="mipmaps">Also make the smaller versions of the picture that keep it calm when it is drawn small or far
    /// away.</param>
    /// <param name="readBack">Keep the pixels in memory for <see cref="ReadPixels"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="rgba"/> is not exactly the texture's size.</exception>
    /// <exception cref="ObjectDisposedException">The texture was disposed.</exception>
    public RenderTextureReason SetPixels(ReadOnlySpan<byte> rgba, bool mipmaps = true, bool readBack = false)
    {
        var need = Width * Height * 4;
        if (rgba.Length != need)
            throw new ArgumentException($"the texture's pixels take {need} bytes, the span holds {rgba.Length}", nameof(rgba));
        return Set(false, rgba, mipmaps, readBack);
    }

    /// <summary>Puts a PNG on the texture, as <see cref="SetPixels"/> puts pixels on it. The PNG is read on the calling thread
    /// and must be <see cref="Width"/> x <see cref="Height"/>; <see cref="Render.CreateTextureFromPng"/> takes the size from
    /// the picture. Since 0.2.0-dev.33.42.</summary>
    /// <param name="png">The file's bytes, up to 64 MiB.</param>
    /// <param name="mipmaps">As for <see cref="SetPixels"/>.</param>
    /// <param name="readBack">As for <see cref="SetPixels"/>.</param>
    /// <exception cref="ArgumentException">The bytes are not a PNG Kiln can read, or it has another size (the message names
    /// both).</exception>
    /// <exception cref="ObjectDisposedException">The texture was disposed.</exception>
    public RenderTextureReason SetPng(ReadOnlySpan<byte> png, bool mipmaps = true, bool readBack = false)
    {
        if (!TryPngSize(png, out var w, out var h)) throw new ArgumentException("the bytes are not a PNG", nameof(png));
        if (w != (uint)Width || h != (uint)Height)
            throw new ArgumentException($"the PNG is {w}x{h}, the texture is {Width}x{Height}", nameof(png));
        return Set(true, png, mipmaps, readBack);
    }

    private RenderTextureReason Set(bool isPng, ReadOnlySpan<byte> bytes, bool mipmaps, bool readBack)
    {
        var uploads = RenderNative.TU;
        ulong handle;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_handle == 0)
            {
                _info.Refusal = _info.Reason;
                return (RenderTextureReason)_info.Reason;
            }
            _noUploads = uploads == null;
            if (uploads == null)
            {
                Refresh();
                return RenderTextureReason.NoBackend;
            }
            handle = _handle;
        }
        // Without the lock: reading a big PNG and making its mipmaps takes a part of a second, and the draws ask for the
        // handle and the state every frame. Disposed meanwhile, the native texture has ended and takes nothing more.
        var flags = (mipmaps ? RenderNative.TextureSetMipmaps : 0u) | (readBack ? RenderNative.TextureSetReadBack : 0u);
        int rc;
        fixed (byte* p = bytes)
            rc = isPng ? uploads->TextureSetPng(handle, p, (nuint)bytes.Length, flags)
                       : uploads->TextureSetPixels(handle, p, (nuint)bytes.Length, flags);
        lock (_lock)
        {
            if (_disposed)
            {
                _info.Refusal = (uint)RenderTextureReason.Released;
                return RenderTextureReason.Released;
            }
            Refresh();
            if (rc == 0) return RenderTextureReason.None;
            if (rc == 1) throw new ArgumentException(_detail.Length > 0 ? _detail : "kiln.render cannot read it", isPng ? "png" : "rgba");
            return _info.Refusal != 0 ? (RenderTextureReason)_info.Refusal
                : _info.Reason != 0 ? (RenderTextureReason)_info.Reason : RenderTextureReason.Released;
        }
    }

    /// <summary>A PNG's IHDR width and height (the first chunk after the signature), 0x0 when the bytes are not a PNG.
    /// internal: the Render partial's CreateTextureFromPng reads the size before it makes the texture.</summary>
    internal static bool TryPngSize(ReadOnlySpan<byte> png, out uint width, out uint height)
    {
        width = height = 0;
        if (png.Length < 24 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47 || png[4] != 0x0D ||
            png[5] != 0x0A || png[6] != 0x1A || png[7] != 0x0A || png[12] != (byte)'I' || png[13] != (byte)'H' ||
            png[14] != (byte)'D' || png[15] != (byte)'R')
            return false;
        width = ((uint)png[16] << 24) | ((uint)png[17] << 16) | ((uint)png[18] << 8) | png[19];
        height = ((uint)png[20] << 24) | ((uint)png[21] << 16) | ((uint)png[22] << 8) | png[23];
        return width > 0 && height > 0;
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

    /// <summary>A mod's own pictures on render textures (<see cref="RenderTexture.SetPixels"/>,
    /// <see cref="RenderTexture.SetPng"/>, <see cref="CreateTextureFromPng"/>): available on a game client once Kiln's overlay
    /// draws with Vulkan on the game's device; pending before that, unavailable with the reason otherwise
    /// (<see cref="Capabilities.Why"/>). They do not need <see cref="TextureCapability"/>: the game's own picture is never
    /// read. Since 0.2.0-dev.33.42.</summary>
    public const string TextureUploadCapability = "ui.render_texture_upload";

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

    /// <summary><see cref="TextureUploadCapability"/> is available now. Since 0.2.0-dev.33.42.</summary>
    [AnyThread]
    public static bool TexturesUploadAvailable => Capabilities.Is(TextureUploadCapability);

    /// <summary><see cref="WorldImageCapability"/> is available now. Since 0.2.0-dev.32.14.</summary>
    [AnyThread]
    public static bool WorldImagesAvailable => Capabilities.Is(WorldImageCapability);

    /// <summary>A render texture of <paramref name="width"/> x <paramref name="height"/> pixels (1..4096 each) for the
    /// calling mod (since 0.2.0-dev.32.14). Never null: where render textures do not work it is Unavailable, with every
    /// overlay image of Kiln in use Failed, and <see cref="RenderTexture.Detail"/> says why. Kiln was tested with 16 of them a
    /// mod and 64 in all, 256 MiB a mod and 512 MiB in all: more work too, and the log says once which mod is past which
    /// number (before 1.0 they failed). Dispose it when done; the mod's unload does too. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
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
        var table = RenderNative.T6;
        ulong handle = 0;
        var detail = RenderNative.Available ? "kiln.render has no render textures (older than 0.2.0-dev.32.14)"
            : UiNative.Available ? "kiln.render is not here" : "Kiln's overlay (kiln.ui) is not here";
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

    /// <summary>A render texture with a PNG on it: as large as the picture, filled as <see cref="RenderTexture.SetPng"/> fills
    /// one. Never null: where render textures do not work it is Unavailable; a refused picture leaves the texture empty; and
    /// <see cref="RenderTexture.Detail"/> says why. Any thread: load big pictures on a worker. Since 0.2.0-dev.33.42.</summary>
    /// <param name="png">The file's bytes: up to 64 MiB, 1..4096 pixels a side.</param>
    /// <param name="displayName">A name for logs and tools; null: "Render texture WxH".</param>
    /// <param name="mipmaps">As for <see cref="RenderTexture.SetPixels"/>.</param>
    /// <param name="readBack">As for <see cref="RenderTexture.SetPixels"/>.</param>
    /// <exception cref="ArgumentException">The bytes are not a PNG Kiln can read, or a side is out of range.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
    [AnyThread]
    public static unsafe RenderTexture CreateTextureFromPng(ReadOnlySpan<byte> png, string? displayName = null,
        bool mipmaps = true, bool readBack = false)
    {
        if (!RenderTexture.TryPngSize(png, out var w, out var h)) throw new ArgumentException("the bytes are not a PNG", nameof(png));
        RenderTexture.ValidateSize((int)w, (int)h);
        var texture = CreateTexture((int)w, (int)h, displayName);
        try
        {
            _ = texture.SetPng(png, mipmaps, readBack);  // refused: the texture is empty, and its Detail says why
        }
        catch (ObjectDisposedException)
        {
            return texture;  // the mod unloaded on another thread meanwhile: a texture that has ended
        }
        catch  // a PNG that cannot be read: no texture is left behind
        {
            texture.Dispose();
            throw;
        }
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
