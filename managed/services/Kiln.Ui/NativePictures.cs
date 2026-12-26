// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;

namespace Kiln;

/// <summary>An owned, updatable RGBA8 picture for the game UI and Kiln's overlay. Since 1.0.</summary>
[ClientOnly]
public sealed unsafe class NativeUiPicture : IDisposable
{
    private static readonly ConcurrentDictionary<ulong, NativeUiPicture> Live = new();
    private readonly object _gate = new();
    private readonly NativeUiNative.Table* _api;
    private readonly ModContext _owner;
    private ulong _handle;
    private UiImage? _overlay;
    internal ulong Handle => Volatile.Read(ref _handle);

    private NativeUiPicture(NativeUiNative.Table* api, ModContext owner, ulong handle, int width, int height)
    {
        _api = api;
        _owner = owner;
        _handle = handle;
        Width = width;
        Height = height;
    }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }
    /// <summary>Height in pixels.</summary>
    public int Height { get; }
    /// <summary>True until disposal or owner retirement. The game can still be uploading the first frame.</summary>
    public bool Active => Handle != 0;
    /// <summary>Image dimensions for diagnostics.</summary>
    public string DisplayName => $"{Width} × {Height}";

    internal static NativeUiPicture? Create(int width, int height, ReadOnlySpan<byte> pixels)
    {
        if (!UiModCalls.TryOwner("Ui.NativePanel.CreatePicture", out var owner) || owner == null) return null;
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || pixels.Length != width * height * 4)
            throw new ArgumentException("Expected four RGBA bytes per pixel and dimensions from 1 through 4096.");
        var t = NativeUiNative.T;
        if (t == null || t->Header.Size < 288 || t->PictureCreate == null || t->PictureUpdate == null ||
            t->PictureRelease == null || t->DrawPicture == null) return null;
        UiModCalls.Watch(owner);
        ulong handle = 0;
        fixed (byte* p = pixels)
            if (t->PictureCreate(owner.Owner, (uint)width, (uint)height, p, (nuint)pixels.Length, &handle) != 0 || handle == 0)
                return null;
        var picture = new NativeUiPicture(t, owner, handle, width, height);
        Live[handle] = picture;
        if (owner.Alive && !owner.Unloading) return picture;
        picture.Dispose();
        return null;
    }

    /// <summary>Copies the latest tightly packed RGBA8 frame. The game keeps showing the old frame until a new one
    /// is ready. Returns false after disposal, retirement or a refused copy. Any thread.</summary>
    [AnyThread]
    public bool Update(ReadOnlySpan<byte> rgba)
    {
        if (rgba.Length != Width * Height * 4) throw new ArgumentException("Expected four bytes per pixel.", nameof(rgba));
        lock (_gate)
        {
            if (_handle == 0 || !_owner.Alive || _owner.Unloading) return false;
            fixed (byte* p = rgba)
                if (_api->PictureUpdate(_owner.Owner, _handle, p, (nuint)rgba.Length) != 0) return false;
            _overlay?.Free();
            _overlay = null;
            return true;
        }
    }

    /// <summary>The current overlay image, made on first access. Ask again after Update. Null when unavailable.
    /// The picture frees this copy on update or disposal. Any thread.</summary>
    [AnyThread]
    public UiImage? Overlay
    {
        get
        {
            lock (_gate)
            {
                if (_handle == 0 || !_owner.Alive || _owner.Unloading || _api->PictureOverlay == null) return null;
                if (_overlay != null) return _overlay;
                var image = _api->PictureOverlay(_owner.Owner, _handle);
                if (image == 0) return null;
                return _overlay = new UiImage { Width = Width, Height = Height, Handle = image, Owner = _owner, KilnOwned = true };
            }
        }
    }

    /// <summary>Forgets the pixels. GPU resources retire once their last frame completes. Any thread.</summary>
    [AnyThread]
    public void Dispose()
    {
        lock (_gate)
        {
            if (_handle == 0) return;
            var handle = _handle;
            Volatile.Write(ref _handle, 0);
            Live.TryRemove(handle, out _);
            _api->PictureRelease(_owner.Owner, handle);
            _overlay?.Free();
            _overlay = null;
        }
    }

    internal static void Retire(ModContext owner)
    {
        foreach (var entry in Live)
            if (ReferenceEquals(entry.Value._owner, owner)) entry.Value.Dispose();
    }
}

public static partial class Ui
{
    public static partial class NativePanel
    {
        /// <summary>Copies a mod's own tightly packed RGBA8 picture, up to 4096 by 4096. Null without an active
        /// mod owner or native image support. Dispose it when finished. Since 1.0.</summary>
        [AnyThread]
        public static NativeUiPicture? CreatePicture(int width, int height, ReadOnlySpan<byte> rgba) =>
            NativeUiPicture.Create(width, height, rgba);
    }
}

public sealed unsafe partial class NativeUiDraw
{
    /// <summary>Draws your picture's newest fully uploaded frame. Since 1.0.</summary>
    [ClientMainThread]
    public void Image(float x, float y, float width, float height, NativeUiPicture image, Color? tint = null, float brightness = 1f)
    {
        Guard();
        ArgumentNullException.ThrowIfNull(image);
        var handle = image.Handle;
        if (handle != 0 && _table->Header.Size >= 288 && _table->DrawPicture != null)
            CheckNative(_table->DrawPicture(x, y, width, height, handle, NativeUiNative.PackColor(tint ?? Color.White), brightness), nameof(Image));
    }
}

public sealed partial class NativeUiListBuilder
{
    /// <summary>Records a reference to the live picture. Updating its pixels needs no list rebuild. Since 1.0.</summary>
    public NativeUiListBuilder Image(float x, float y, float width, float height, NativeUiPicture image, Color? tint = null, float brightness = 1f)
    {
        ArgumentNullException.ThrowIfNull(image);
        Commands.Add((new NativeUiNative.Cmd
        {
            Kind = 14, Size = NativeUiNative.CmdSize, Key = image.Handle,
            X = x, Y = y, Width = width, Height = height,
            Rgba = NativeUiNative.PackColor(tint ?? Color.White), Brightness = brightness,
        }, null));
        return this;
    }
}
