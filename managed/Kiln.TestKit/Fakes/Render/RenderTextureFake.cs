// SPDX-License-Identifier: MIT
// kiln.render's render textures under the kit (kiln_render.h v6 and the 1.0 functions for a mod's own picture; kiln#440):
// Kiln.Ui's RenderTexture runs on them. A picture a mod sets waits until the next step (the overlay's next frame) and is
// then what the texture shows; the test reads its pixels back, refuses the next one, or ends the world or the graphics
// device (KilnHarness.RenderTextures). There is no picture of the game to capture: Capture answers Unreadable, as on a
// game whose swapchain cannot be copied, and CaptureWorld NoWorldSource.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.TestKit;

internal sealed class RenderTextureFakeState
{
    public sealed class Picture
    {
        public byte[] Rgba = [];
        public bool Mipmaps, ReadBack;
    }

    /// <summary>A picture of the world a test finished for the meshes that show the texture.</summary>
    public sealed record WorldPicture(ulong Frame, uint Width, uint Height, System.Numerics.Matrix4x4? View,
        System.Numerics.Matrix4x4? Projection);

    public sealed class Tex
    {
        public ulong Handle, Owner, Frame;
        public uint Width, Height, State, Reason, Refusal, Photo;
        public RenderNative.CameraPhoto? CameraPhoto;
        public string Detail = "";
        public Picture? Waiting, Shown;
        public WorldPicture? World;
        public bool Replaced, Forgotten;
        public bool Live => State is RenderTextureFake.WaitingState or RenderTextureFake.Ready;
    }

    public readonly object Lock = new();
    public readonly List<Tex> All = [];
    public ulong NextHandle = 1, Frames, Pictures;  // Pictures: the number of the last finished picture of the world
    public uint RefuseNext;
    public ViewRoom Room = new();
}

internal static unsafe class RenderTextureFake
{
    public const string Row = Render.TextureUploadCapability;
    public const uint WaitingState = 0, Ready = 1, Ended = 2, Unavailable = 4;
    private const uint OverlayOff = 2, Unreadable = 3, Released = 5, GpuMemory = 9, MemoryLimit = 12, NoWorldSource = 15;
    private const string NoPicture = "the test kit has no picture of the game to capture";
    private const uint Rgba8 = 37;  // VK_FORMAT_R8G8B8A8_UNORM

    /// <summary>The members of <paramref name="t"/> this file answers for.</summary>
    public static void Fill(RenderNative.TableUploads* t)
    {
        var v6 = (RenderNative.TableV6*)t;
        v6->ImageQuad = &ImageQuad;
        v6->TextureCreate = &Create;
        v6->TextureCapture = &Capture;
        v6->TextureInfoOf = &Info;
        v6->TextureImage = &Image;
        v6->TextureRead = &Read;
        v6->TextureRelease = &Release;
        v6->TextureClear = &Clear;
        v6->GetTextureStatus = &Status;
        t->TextureSetPixels = &SetPixels;
        t->TextureSetPng = &SetPng;
        t->TextureReadsOf = &Reads;
        ((RenderNative.TablePhotos*)t)->TexturePhoto = &Photo;
        ((RenderNative.TableCameraPhoto*)t)->CameraPhoto = &CameraPhoto;
        ((RenderNative.TableViewRoom*)t)->ViewRoom = &ViewRoom;
    }

    public static CoverageRow Coverage => new("Render textures", CoverageKind.RecordingFake, [RenderFake.Service, Row],
        "Kiln.Ui's own RenderTexture on the kit's kiln.render: a picture a mod sets (SetPixels, SetPng, CreateTextureFromPng) " +
        "waits until the next step and is then what the texture shows; ReadPixels gives it back when it was set with readBack, " +
        "KilnHarness.RenderTextures.Pixels always. RefuseNext refuses the next picture (GpuMemory, MemoryLimit), EndWorld and " +
        "EndDevice end the textures. CaptureAtRevision records the lease and revision and answers NoWorldSource. ViewRoom is what the test sets. " +
        "FinishWorldPicture finishes a picture of the world without pixels for the meshes that show a texture. " +
        "Offline: captures (there is no picture of the game: Unreadable, NoWorldSource; " +
        "ui.render_texture is off), drawing, scene surfaces.");

    /// <summary>The overlay's next frame: the pictures that wait are shown.</summary>
    public static void Frame(RenderTextureFakeState st)
    {
        lock (st.Lock)
        {
            st.Frames++;
            foreach (var t in st.All)
            {
                if (!t.Live || t.Waiting is not { } next) continue;
                t.Waiting = null;
                if (st.RefuseNext == GpuMemory)  // the graphics card says it only when it gets the picture
                {
                    st.RefuseNext = 0;
                    (t.Refusal, t.Detail) = (GpuMemory, "the graphics card has no memory left for the picture");
                    continue;
                }
                t.Replaced |= t.Shown != null;
                t.Shown = next;
                (t.State, t.Reason, t.Detail, t.Frame) = (Ready, 0, "", st.Frames);
            }
        }
    }

    public static void End(RenderTextureFakeState st, uint reason, string detail)
    {
        lock (st.Lock)
            foreach (var t in st.All)
                if (t.Live) EndOne(t, reason, detail);
    }

    private static void EndOne(RenderTextureFakeState.Tex t, uint reason, string detail)
    {
        (t.State, t.Reason, t.Detail) = (Ended, reason, detail);
        t.Waiting = t.Shown = null;
        t.World = null;
    }

    private static RenderTextureFakeState? State =>
        FakeTables.Active(RenderFake.Service) is { } h ? KitFakes.State<RenderTextureFakeState>(h) : null;

    public static RenderTextureFakeState.Tex? Find(RenderTextureFakeState st, ulong handle) =>
        st.All.FirstOrDefault(t => t.Handle == handle && !t.Forgotten);

    public static int Levels(RenderTextureFakeState.Tex t) =>
        t.Shown is not { } p ? 0 : p.Mipmaps ? System.Numerics.BitOperations.Log2(Math.Max(t.Width, t.Height)) + 1 : 1;

    private static ulong Bytes(RenderTextureFakeState.Tex t)
    {
        ulong n = 0;
        if (t.Shown is { } p)
        {
            for (var l = 0; l < Levels(t); l++) n += 4ul * Math.Max(1, t.Width >> l) * Math.Max(1, t.Height >> l);
            if (t.Replaced) n *= 2;  // the image the next picture goes into
            if (p.ReadBack) n += (ulong)p.Rgba.Length;
        }
        return n + (ulong)(t.Waiting?.Rgba.Length ?? 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ImageQuad(ulong image, float* xy, float* uv, uint tint) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Create(ulong owner, uint w, uint h, ulong* o)
    {
        if (o == null) return FakeTables.InvalidArgument;
        *o = 0;
        if (w is < 1 or > 4096 || h is < 1 or > 4096) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.Unavailable;
        var off = FakeTables.Off(Row);
        lock (st.Lock)
        {
            var t = new RenderTextureFakeState.Tex
            {
                Handle = (0x54ul << 56) | st.NextHandle++, Owner = owner, Width = w, Height = h,
                State = off ? Unavailable : WaitingState, Reason = off ? OverlayOff : Unreadable,
                Detail = off ? $"{Row} is switched off by the test" : NoPicture,
            };
            st.All.Add(t);
            *o = t.Handle;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Photo(ulong owner, ulong handle, RenderNative.Capture* request, RenderNative.Photo* result)
    {
        if (result == null || result->Size < sizeof(RenderNative.Photo)) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } t || t.Owner != owner || !t.Live) return FakeTables.NotFound;
            if (request != null && request->Flags != RenderNative.CaptureStop) t.Photo = (uint)PhotoState.NoWorldSource;
            *result = new() { Size = (uint)sizeof(RenderNative.Photo), State = t.Photo };
            return FakeTables.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CameraPhoto(ulong owner, ulong handle, RenderNative.CameraPhotoRequest* request, RenderNative.CameraPhoto* result)
    {
        if (result == null || result->Size < sizeof(RenderNative.CameraPhoto) ||
            (request != null && request->Size < sizeof(RenderNative.CameraPhotoRequest))) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } t || t.Owner != owner || !t.Live) return FakeTables.NotFound;
            if (request != null && request->Capture.Flags != RenderNative.CaptureStop)
                t.CameraPhoto = new RenderNative.CameraPhoto {
                    Size = (uint)sizeof(RenderNative.CameraPhoto), Reason = (uint)CameraPhotoReason.NoWorldSource,
                    Player = request->Player, Session = request->Session, Lease = request->Lease, Revision = request->Revision,
                    Progress = new() { Size = (uint)sizeof(RenderNative.Photo), State = (uint)PhotoState.NoWorldSource }
                };
            *result = t.CameraPhoto ?? new RenderNative.CameraPhoto { Size = (uint)sizeof(RenderNative.CameraPhoto),
                Progress = new() { Size = (uint)sizeof(RenderNative.Photo) } };
            return FakeTables.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Capture(ulong handle, RenderNative.Capture* c)
    {
        if (c == null || c->Size < (uint)sizeof(RenderNative.Capture)) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } t) return FakeTables.NotFound;
            if ((c->Flags & RenderNative.CaptureStop) != 0) return FakeTables.Ok;
            t.Refusal = !t.Live ? t.Reason : (c->Flags & RenderNative.CaptureWorld) != 0 ? NoWorldSource : Unreadable;
            if (t.Live) t.Detail = NoPicture;
        }
        return FakeTables.Unavailable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(ulong handle, RenderNative.TextureInfo* o)
    {
        if (o == null || o->Size < (uint)sizeof(RenderNative.TextureInfo)) return FakeTables.InvalidArgument;
        var size = o->Size;
        *o = default;
        o->Size = size;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } t) return FakeTables.NotFound;
            (o->State, o->Reason, o->Refusal, o->Width, o->Height, o->Frame) = (t.State, t.Reason, t.Refusal, t.Width, t.Height, t.Frame);
            o->Format = t.Shown != null ? Rgba8 : 0;
            o->Flags = (t.Waiting != null ? RenderNative.TexturePending : 0) |
                (t.Shown is { ReadBack: true } ? RenderNative.TexturePixels : 0);
            Text(o->Detail, 128, t.Detail);
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Image(ulong handle, ulong* o)
    {
        if (o == null) return FakeTables.InvalidArgument;
        *o = 0;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } t) return FakeTables.NotFound;
            if (t.Live) *o = t.Handle;  // drawing is not modelled: any number but 0
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong handle, byte* rgba, nuint capacity, nuint* bytes)
    {
        if (bytes != null) *bytes = 0;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } t) return FakeTables.NotFound;
            if (t.Shown is not { ReadBack: true } p) return FakeTables.Unavailable;
            if (bytes != null) *bytes = (nuint)p.Rgba.Length;
            if (rgba == null || capacity < (nuint)p.Rgba.Length) return FakeTables.BufferTooSmall;
            p.Rgba.CopyTo(new Span<byte>(rgba, p.Rgba.Length));
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong handle)
    {
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } t) return FakeTables.NotFound;
            if (t.Live) EndOne(t, Released, "the texture was released");
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clear(ulong owner)
    {
        if (State is not { } st) return FakeTables.Ok;
        lock (st.Lock)
            foreach (var t in st.All.Where(t => t.Owner == owner))
            {
                if (t.Live) EndOne(t, Released, "the texture was released");
                t.Forgotten = true;  // texture_info answers NOT_FOUND from now on
            }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(RenderNative.TextureStatus* s)
    {
        if (s == null || s->Size < (uint)sizeof(RenderNative.TextureStatus)) return FakeTables.InvalidArgument;
        var size = s->Size;
        *s = default;
        s->Size = size;
        if (State is { } st)
            lock (st.Lock)
                foreach (var t in st.All.Where(t => t.Live))
                {
                    s->Live++;
                    if (t.Waiting != null) s->Pending++;
                    s->Bytes += Bytes(t);
                }
        Text(s->Detail, 128, NoPicture);
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPixels(ulong handle, byte* rgba, nuint size, uint flags) =>
        rgba == null ? FakeTables.InvalidArgument : Set(handle, new ReadOnlySpan<byte>(rgba, checked((int)size)), flags, png: false);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPng(ulong handle, byte* png, nuint size, uint flags) =>
        png == null || size > 64u << 20 ? FakeTables.InvalidArgument : Set(handle, new ReadOnlySpan<byte>(png, (int)size), flags, png: true);

    private static int Set(ulong handle, ReadOnlySpan<byte> bytes, uint flags, bool png)
    {
        try
        {
            if ((flags & ~(RenderNative.TextureSetMipmaps | RenderNative.TextureSetReadBack)) != 0) return FakeTables.InvalidArgument;
            if (State is not { } st) return FakeTables.NotFound;
            lock (st.Lock)
            {
                if (Find(st, handle) is not { } t) return FakeTables.NotFound;
                if (!t.Live)
                {
                    t.Refusal = t.Reason;
                    return FakeTables.Unavailable;
                }
                if (FakeTables.Off(Row))
                {
                    (t.Refusal, t.Detail) = (OverlayOff, $"{Row} is switched off by the test");
                    return FakeTables.Unavailable;
                }
                t.Refusal = 0;
                byte[] rgba;
                if (png)
                {
                    DataImage image;
                    try
                    {
                        image = DataImage.DecodePng(bytes);
                    }
                    catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException)
                    {
                        t.Detail = $"the PNG could not be read: {e.Message}";
                        return FakeTables.InvalidArgument;
                    }
                    if (image.Width != t.Width || image.Height != t.Height)
                    {
                        t.Detail = $"the PNG is {image.Width}x{image.Height}, the texture is {t.Width}x{t.Height}";
                        return FakeTables.InvalidArgument;
                    }
                    rgba = image.ToRgba8();
                }
                else
                {
                    if ((ulong)bytes.Length != 4ul * t.Width * t.Height) return FakeTables.InvalidArgument;
                    rgba = bytes.ToArray();
                }
                if (st.RefuseNext == MemoryLimit)
                {
                    st.RefuseNext = 0;
                    (t.Refusal, t.Detail) = (MemoryLimit, "this computer has no memory left for the picture");
                    return FakeTables.Unavailable;
                }
                t.Waiting = new RenderTextureFakeState.Picture
                {
                    Rgba = rgba, Mipmaps = (flags & RenderNative.TextureSetMipmaps) != 0,
                    ReadBack = (flags & RenderNative.TextureSetReadBack) != 0,
                };
                if (t.Reason == 0) t.Detail = "";
            }
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ViewRoom(RenderNative.Views* o)
    {
        if (o == null || o->Size < (uint)sizeof(RenderNative.Views)) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.NotFound;
        ViewRoom r;
        lock (st.Lock) r = st.Room;
        *o = new RenderNative.Views
        {
            Size = o->Size, State = (uint)r.State, Reason = (uint)r.Reason, Requested = (uint)r.Requested, NextStart = (uint)r.NextStart,
            Room = (uint)r.Room, Held = (uint)r.Views, Previews = (uint)r.Previews, Scenes = (uint)r.Scenes, Queues = (uint)r.TaskQueues,
            QueuesUsed = (uint)r.TaskQueuesInUse, DrawnLimit = r.ViewsPerFrame > 0 ? (uint)r.ViewsPerFrame - 1 : 0, Fog = r.FogRoom ? 1u : 0u,
            TerrainBytes = (ulong)r.TerrainBytes, MovedBytes = (ulong)r.MovedBytes, Moved = (uint)r.MovedRequests, Empty = (uint)r.FailedRequests,
        };
        var text = System.Text.Encoding.UTF8.GetBytes(r.Detail);
        for (var i = 0; i < Math.Min(text.Length, 199); ++i) o->Detail[i] = text[i];
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Reads(ulong handle, RenderNative.TextureReads* o)
    {
        if (o == null || o->Size < (uint)sizeof(RenderNative.TextureReads)) return FakeTables.InvalidArgument;
        var size = o->Size;
        *o = default;
        o->Size = size;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } t) return FakeTables.NotFound;
            o->Content = t.Shown != null ? RenderNative.TextureContentPixels : RenderNative.TextureContentEmpty;
            o->MipLevels = (uint)Levels(t);
            o->MemoryBytes = Bytes(t);
        }
        return FakeTables.Ok;
    }

    public static void Text(byte* to, int size, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var i = 0; i < bytes.Length && i < size - 1; i++) to[i] = bytes[i];
    }
}
