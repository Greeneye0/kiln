// SPDX-License-Identifier: MIT
// kiln.render v6 in C# (0.2.0-dev.32.14): RenderTexture over a fake kiln.render table, the ABI's layouts, the owner's
// unload, an older kiln.render, RenderDraw.ImageQuad and WorldDraw.Image's cells; world captures (0.2.0-dev.33.3);
// the pixel upload (1.0, kiln#440): SetPixels/SetPng/CreateTextureFromPng and the reads over a fake upload tail.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace RenderTextureTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class RenderTextureTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private static RenderNative.TableV6* _table;
    private static int _created, _released, _quads;
    private static ulong _owner, _quadImage;
    private static uint _refusal, _captureFlags, _captureInterval;
    private static RenderNative.TextureInfo _info;
    private static float _quadX2;
    // the pixel upload (1.0, kiln#440): what the fakes were asked and what they answer
    private static ulong _setHandle;
    private static nuint _setSize;
    private static uint _setFlags;
    private static int _setRc;
    private static bool _setPng;
    private static byte[] _setData = Array.Empty<byte>();
    private static uint _readsContent, _readsMips;
    private static ulong _readsMemory;
    private static Action? _during;  // runs inside the native set and the native read: other threads call meanwhile

    public RenderTextureTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        // the table carries the 1.0 upload tail (480 bytes): the upload tests below and the degrade-without-it test
        _table = (RenderNative.TableV6*)NativeMemory.AllocZeroed((nuint)sizeof(RenderNative.TableCameraPhoto));
        var t = &_table->Base.Base.Base.Base;
        t->Header = new() { Size = (uint)sizeof(RenderNative.TableUploads), Version = 6 };
        t->GetStatus = &Status;
        _table->Base.Base.TextStyled = &TextStyled;
        _table->Base.Base.Base.GetOutlineStatus = &OutlineStatus;
        _table->ImageQuad = &Quad;
        _table->TextureCreate = &Create;
        _table->TextureCapture = &Capture;
        _table->TextureInfoOf = &Info;
        _table->TextureImage = &Image;
        _table->TextureRead = &Read;
        _table->TextureRelease = &Release;
        _table->TextureClear = &Clear;
        _table->GetTextureStatus = &TextureStatus;
        var tu = (RenderNative.TableUploads*)_table;
        tu->TextureSetPixels = &SetPixelsStub;
        tu->TextureSetPng = &SetPngStub;
        tu->TextureReadsOf = &ReadsOfStub;
        FakeUi.FakeUiTable.Other[RenderNative.Service] = (nint)_table;
        (_created, _released, _quads, _owner, _quadImage, _refusal, _captureFlags, _captureInterval, _quadX2) = (0, 0, 0, 0, 0, 0, 0, 0, 0);
        (_setHandle, _setSize, _setFlags, _setRc, _readsContent, _readsMips, _readsMemory) = (0, 0, 0, 0, 0, 0, 0);
        _setPng = false;
        _setData = Array.Empty<byte>();
        _during = null;
        _info = new() { Size = (uint)sizeof(RenderNative.TextureInfo), State = (uint)RenderTextureState.Waiting, Width = 64, Height = 32 };
        UiNative.ResetForTests(); RenderNative.ResetForTests();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests(); RenderNative.ResetForTests();
        FakeUi.FakeUiTable.Other.Remove(RenderNative.Service);
        FakeUi.FakeUiTable.Free();
        NativeMemory.Free(_table);
        _table = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(RenderNative.Status* s) { s->Camera = 1; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextStyled(uint style, float x, float y, byte* text, float size, uint flags) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OutlineStatus(RenderNative.OutlineStatus* s) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Quad(ulong image, float* xy, float* uv, uint tint) { _quads++; _quadImage = image; _quadX2 = Math.Max(_quadX2, xy[2]); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Create(ulong owner, uint w, uint h, ulong* handle) { _created++; _owner = owner; *handle = 41; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Capture(ulong h, RenderNative.Capture* c)
    {
        _captureFlags = c->Flags;
        _captureInterval = c->IntervalMs;
        _info.Refusal = _refusal;
        return _refusal == 0 ? 0 : 3;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(ulong h, RenderNative.TextureInfo* i) { *i = _info; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Image(ulong h, ulong* image) { *image = 77; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong h, byte* rgba, nuint capacity, nuint* bytes)
    {
        _during?.Invoke();
        if ((_info.Flags & RenderNative.TexturePixels) == 0) return 3;
        for (nuint n = 0; n < capacity; n++) rgba[n] = 9;
        *bytes = capacity;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong h) { _released++; _info.State = (uint)RenderTextureState.Ended; _info.Reason = 5; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clear(ulong owner) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureStatus(RenderNative.TextureStatus* s) { s->Available = 1; s->Live = 2; s->Deferred = 3; return 0; }

    // the pixel upload (1.0, kiln#440): the fakes record what they were asked and answer with _setRc / the reads
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPixelsStub(ulong h, byte* rgba, nuint size, uint flags)
    {
        (_setHandle, _setSize, _setFlags, _setPng) = (h, size, flags, false);
        _setData = new byte[size];
        for (nuint i = 0; i < size; i++) _setData[i] = rgba[i];
        _during?.Invoke();
        return _setRc;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPngStub(ulong h, byte* png, nuint size, uint flags)
    {
        (_setHandle, _setSize, _setFlags, _setPng) = (h, size, flags, true);
        _setData = new byte[size];
        for (nuint i = 0; i < size; i++) _setData[i] = png[i];
        _during?.Invoke();
        return _setRc;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadsOfStub(ulong h, RenderNative.TextureReads* r)
    {
        r->Content = _readsContent;
        r->MipLevels = _readsMips;
        r->MemoryBytes = _readsMemory;
        return 0;
    }

    [Fact]
    public void AbiLayoutsMatchTheNativeContract()
    {
        Assert.Equal(32, sizeof(RenderNative.Capture));
        Assert.Equal(176, sizeof(RenderNative.TextureInfo));
        Assert.Equal(48, Marshal.OffsetOf<RenderNative.TextureInfo>(nameof(RenderNative.TextureInfo.Detail)).ToInt32());
        Assert.Equal(168, sizeof(RenderNative.TextureStatus));
        Assert.Equal(248, sizeof(RenderNative.TableV6));
        Assert.Equal(176, Marshal.OffsetOf<RenderNative.TableV6>(nameof(RenderNative.TableV6.ImageQuad)).ToInt32());
        Assert.Equal(240, Marshal.OffsetOf<RenderNative.TableV6>(nameof(RenderNative.TableV6.GetTextureStatus)).ToInt32());
        // the pixel upload tail (1.0, #440): appended at 456, the table 480 bytes, the reads 24
        Assert.Equal(480, sizeof(RenderNative.TableUploads));
        Assert.Equal(24, sizeof(RenderNative.TextureReads));
        Assert.Equal(456, Marshal.OffsetOf<RenderNative.TableUploads>(nameof(RenderNative.TableUploads.TextureSetPixels)).ToInt32());
        Assert.Equal(464, Marshal.OffsetOf<RenderNative.TableUploads>(nameof(RenderNative.TableUploads.TextureSetPng)).ToInt32());
        Assert.Equal(472, Marshal.OffsetOf<RenderNative.TableUploads>(nameof(RenderNative.TableUploads.TextureReadsOf)).ToInt32());
    }

    [Fact]
    public void CreateCaptureReadAndDispose()
    {
        var t = Render.CreateTexture(64, 32);
        Assert.Equal("Render texture 64x32", t.DisplayName);
        Assert.Equal(RenderTextureState.Waiting, t.State);
        Assert.Equal(77ul, t.Image.Handle);
        Assert.Equal((64, 32), (t.Image.Width, t.Image.Height));
        t.Image.Dispose();  // Kiln's: does nothing
        Assert.Equal(77ul, t.Image.Handle);
        Assert.Equal(RenderTextureReason.None, t.Capture());
        Assert.Equal(RenderTextureReason.None, t.CaptureEvery(TimeSpan.FromMilliseconds(100), RenderCaptureArea.Whole, readBack: true));
        Assert.Equal(RenderNative.CaptureRepeat | RenderNative.CaptureReadBack, _captureFlags);
        Assert.Equal(100u, _captureInterval);
        Assert.Throws<ArgumentOutOfRangeException>(() => t.CaptureEvery(TimeSpan.FromMilliseconds(5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => t.Capture(new RenderCaptureArea(0.5f, 0, 0.4f, 1)));
        _refusal = (uint)RenderTextureReason.Unreadable;
        Assert.Equal(RenderTextureReason.Unreadable, t.Capture());
        Assert.Equal(RenderTextureReason.Unreadable, t.LastRefusal);
        Assert.Null(t.ReadPixels());
        _info.Flags = RenderNative.TexturePixels;
        _info.State = (uint)RenderTextureState.Ready;
        Assert.True(t.PixelsReady);
        Assert.Equal(9, t.ReadPixels()![64 * 32 * 4 - 1]);
        Assert.Throws<ArgumentException>(() => t.TryReadPixels(new byte[16]));
        t.Dispose();
        t.Dispose();
        Assert.Equal(1, _released);
        Assert.Equal(RenderTextureState.Ended, t.State);
        Assert.Throws<ObjectDisposedException>(() => t.Capture());
        Assert.Equal(new RenderTextureStats(true, 2, 0, 0, 0, 3, ""), Render.TextureStats);
    }

    [Fact]
    public void CaptureWorldAsksForTheWorldPictureAndReportsItsRefusal()
    {
        using var t = Render.CreateTexture(64, 32);
        Assert.Equal(RenderTextureReason.None, t.CaptureWorld());
        Assert.Equal(RenderNative.CaptureWorld, _captureFlags);
        Assert.Equal(0u, _captureInterval);
        Assert.Equal(RenderTextureReason.None, t.CaptureWorld(RenderCaptureArea.Whole, readBack: true));
        Assert.Equal(RenderNative.CaptureWorld | RenderNative.CaptureReadBack, _captureFlags);
        Assert.Equal(RenderTextureReason.None, t.CaptureWorldEvery(TimeSpan.FromMilliseconds(250)));
        Assert.Equal(RenderNative.CaptureWorld | RenderNative.CaptureRepeat, _captureFlags);
        Assert.Equal(250u, _captureInterval);
        Assert.Throws<ArgumentOutOfRangeException>(() => t.CaptureWorldEvery(TimeSpan.FromMilliseconds(5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => t.CaptureWorld(new RenderCaptureArea(0, 0.5f, 1, 0.5f)));
        // the presented-picture capture does not carry the world flag
        Assert.Equal(RenderTextureReason.None, t.Capture());
        Assert.Equal(0u, _captureFlags & RenderNative.CaptureWorld);
        // no picture of the world before the HUD: refused, never a presented-picture fallback
        _refusal = (uint)RenderTextureReason.NoWorldSource;
        Assert.Equal(RenderTextureReason.NoWorldSource, t.CaptureWorld());
        Assert.Equal(RenderTextureReason.NoWorldSource, t.LastRefusal);
        Assert.Equal(RenderNative.CaptureWorld, _captureFlags);
        // the info flag
        Assert.False(t.WorldCapture);
        _info.Flags = RenderNative.TextureWorldCapture;
        Assert.True(t.WorldCapture);
    }

    [Fact]
    public void ReasonDisplayNamesAreReadableAndNeverEmpty()
    {
        var names = new HashSet<string>();
        foreach (var r in Enum.GetValues<RenderTextureReason>())
        {
            var name = r.DisplayName();
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.True(names.Add(name), name);
            Assert.DoesNotContain("Reason ", name);
        }
        Assert.Equal(15, (int)RenderTextureReason.NoWorldSource);
        Assert.Equal("Reason 99", ((RenderTextureReason)99).DisplayName());
    }

    [Fact]
    public void AnOlderKilnRenderGivesAnUnavailableTextureAndRow()
    {
        var h = &_table->Base.Base.Base.Base.Header;
        (h->Size, h->Version) = (176, 5);  // v5 (mesh shapes only): no render textures
        RenderNative.ResetForTests();
        UiCaps.Rows.Ensure();
        using var t = Render.CreateTexture(8, 8, "probe");
        Assert.Equal("probe", t.DisplayName);
        Assert.Equal(RenderTextureState.Unavailable, t.State);
        Assert.Contains("older than 0.2.0-dev.32.14", t.Detail);
        Assert.Equal(RenderTextureReason.NoBackend, t.Capture());
        Assert.Equal(0, _created);
        var (ok, reason, _) = UiCaps.RenderTexturesState();
        Assert.False(ok);
        Assert.Equal(CapabilityReason.ServiceOlder, reason);
    }

    [Fact]
    public void EachKilnRenderTailDegradesOnItsOwn()
    {
        // v6 with v5's shape members left null: textures still work, shapes are service-older
        RenderNative.ResetForTests();
        Assert.False(RenderNative.HasShapes);
        Assert.True(RenderNative.HasImageQuad);
        // a v6 table missing one texture member is no texture table
        _table->TextureRead = null;
        RenderNative.ResetForTests();
        Assert.False(RenderNative.HasImageQuad);
        Assert.Null(RenderNative.T6);
    }

    [Fact]
    public void SceneMeshHasAnIndependentTailAndAnInertLateHandle()
    {
        Assert.Equal(36, sizeof(MeshVertex));
        Assert.Equal(144, sizeof(RenderNative.Mesh));
        Assert.Equal(184, sizeof(RenderNative.MeshResult));
        Assert.Equal(528, sizeof(RenderNative.TableMeshes));
        Assert.Equal(536, sizeof(RenderNative.TableMaterials));
        Assert.Equal(184, sizeof(RenderNative.Material));
        Assert.Equal(528, Marshal.OffsetOf<RenderNative.TableMaterials>(nameof(RenderNative.TableMaterials.MeshMaterial)).ToInt32());
        Assert.Equal(512, Marshal.OffsetOf<RenderNative.TableMeshes>(nameof(RenderNative.TableMeshes.MeshDraw)).ToInt32());
        Assert.True(RenderNative.TM == null);
        Assert.True(RenderNative.Materials == null);
        var mod = HostAccess.CreateContext(new ModInfo("mesh-test", "Mesh test", "1.0.0", Path.GetTempPath()), 322, Path.GetTempPath());
        var old = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            MeshVertex[] v = [new(Vector3.Zero, Vector2.Zero, Vector4.One), new(Vector3.UnitY, Vector2.Zero, Vector4.One),
                new(Vector3.UnitX, Vector2.Zero, Vector4.One)];
            using var missing = Render.DrawMesh(v, [0, 1, 2], Matrix4x4.Identity);
            Assert.Contains("no scene mesh", missing.Read().Detail);
            Assert.Contains("no scene mesh", missing.ProjectLight(Vector3.One, 1));
            Assert.False(missing.Update(v, [0, 1, 2], Matrix4x4.Identity));
            using var bad = Render.DrawMesh(v, [0, 1, uint.MaxValue], Matrix4x4.Identity);
            Assert.Contains("indexed triangles", bad.Read().Detail);
            mod.Retire();
            using var late = Render.DrawMesh(v, [0, 1, 2], Matrix4x4.Identity);
            Assert.Equal("the mod has unloaded", late.Read().Detail);
            Assert.Equal(0ul, late.Read().Generation);
            Assert.Equal("the mod has unloaded", late.ClearMaterial());
        }
        finally { HostAccess.Current = old; mod.Retire(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Photo(ulong owner, ulong handle, RenderNative.Capture* request, RenderNative.Photo* result)
    {
        if (owner != _owner || handle != 41 || result->Size != 48) return 1;
        _captureFlags = request == null ? 0 : request->Flags;
        result->State = request == null ? 3u : _captureFlags == RenderNative.CaptureStop ? 7u : 1u;
        result->Generation = 88;
        result->Body = result->Equipment = 1;
        result->Frames = 24;
        result->ReadyMs = 400;
        return 0;
    }

    [Fact]
    public void CameraPhotoRequiresOwnerAndTailAndCarriesThePreviousPicture()
    {
        Assert.Equal(568, sizeof(RenderNative.TableCameraPhoto));
        Assert.Equal(560, Marshal.OffsetOf<RenderNative.TableCameraPhoto>(nameof(RenderNative.TableCameraPhoto.CameraPhoto)).ToInt32());
        Assert.Equal(72, sizeof(RenderNative.CameraPhotoRequest));
        Assert.Equal(112, sizeof(RenderNative.CameraPhotoStamp));
        Assert.Equal(352, sizeof(RenderNative.CameraPhoto));
        var mod = HostAccess.CreateContext(new ModInfo("photo", "Photo", "1.0.0", Path.GetTempPath()), 322, Path.GetTempPath());
        var other = HostAccess.CreateContext(mod.Info, 323, Path.GetTempPath());
        var old = HostAccess.Current;
        HostAccess.Current = mod;
        var lease = new CameraLease(11, CameraEndpoint.Local, new(19), 21);
        try
        {
            using var t = Render.CreateTexture(8, 8);
            var tail = (RenderNative.TableCameraPhoto*)_table;
            var header = (RenderNative.Table*)tail;
            header->Header.Size = 568;
            Assert.Equal(PhotoState.Unavailable, t.ReadCameraPhoto().State);
            tail->CameraPhoto = &CameraPhoto;
            header->Header.Size = 560;
            Assert.Equal(PhotoState.Unavailable, t.CaptureAtRevision(lease, 8).State);
            header->Header.Size = 568;
            Assert.Throws<ArgumentOutOfRangeException>(() => t.CaptureAtRevision(lease, 8, area: default(RenderCaptureArea)));
            Assert.Equal(CameraPhotoReason.RevisionChanged, t.CaptureAtRevision(lease with { Endpoint = CameraEndpoint.Remote }, 8).Reason);
            var request = t.CaptureAtRevision(lease, 8, hideLocal: false, readBack: true);
            Assert.Equal((lease, 8ul, 71ul, PhotoState.Settling), (request.Lease, request.Revision, request.Generation, request.State));
            Assert.Equal(RenderNative.CaptureReadBack, _captureFlags);
            var result = t.ReadCameraPhoto();
            Assert.Equal(PhotoState.Ready, result.State);
            Assert.NotEmpty(result.DisplayName);
            var stamp = Assert.IsType<CameraPhotoStamp>(result.Picture);
            Assert.Equal((lease, 7ul, 62ul), (stamp.Lease, stamp.Revision, stamp.Frame));
            Assert.Equal((3d, Quaternion.Identity, 90f), (stamp.Pose.Position.X, stamp.Pose.Rotation, stamp.FieldOfViewDegrees));
            Assert.Equal((2f, .1f, 100f, RenderCaptureArea.Whole, false),
                (stamp.AspectRatio, stamp.NearPlane, stamp.FarPlane, stamp.Area, stamp.HideLocal));
            Assert.Equal(PhotoState.Cancelled, t.CancelCameraPhoto(71).State);
            HostAccess.Current = other;
            Assert.Equal(PhotoState.Unavailable, t.ReadCameraPhoto().State);
            Assert.Equal(PhotoState.Unavailable, t.CancelCameraPhoto(71).State);
            Assert.Equal(PhotoState.Unavailable, t.CaptureAtRevision(lease, 8).State);
            HostAccess.Current = mod;
            mod.Retire();
            Assert.Equal(PhotoState.Unavailable, t.ReadCameraPhoto().State);
            Assert.Equal(PhotoState.Unavailable, t.CancelCameraPhoto(71).State);
            Assert.Equal(PhotoState.Unavailable, t.CaptureAtRevision(lease, 8).State);
        }
        finally { HostAccess.Current = old; mod.Retire(); other.Retire(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CameraPhoto(ulong owner, ulong handle, RenderNative.CameraPhotoRequest* r, RenderNative.CameraPhoto* result)
    {
        if (owner != 322 || result->Size != 352) return -1;
        _captureFlags = r == null ? 0 : r->Capture.Flags;
        if (r != null && (r->Size != 72 || r->Capture.Size != 32 || (_captureFlags == RenderNative.CaptureStop
            ? r->Generation != 71 : r->Lease != 11 || r->Revision != 8 || r->Player != 19 || r->Session != 21 || r->HideLocal != 0))) return -1;
        result->Progress = new() { Size = 48, Generation = 71, State = r == null ? 3u : _captureFlags == RenderNative.CaptureStop ? 7u : 1u };
        result->Lease = 11; result->Revision = 8; result->Player = 19; result->Session = 21;
        result->Picture = new() { Size = 112, Lease = 11, Revision = 7, Player = 19, Session = 21, Frame = 62,
            X = 3, Qw = 1, Fov = MathF.PI / 2, Aspect = 2, Near = .1f, Far = 100, X1 = 1, Y1 = 1 };
        return 0;
    }

    [Fact]
    public void PhotosRequireTheirOwnerAndTheWholeTail()
    {
        Assert.Equal(544, sizeof(RenderNative.TablePhotos));
        Assert.Equal(536, Marshal.OffsetOf<RenderNative.TablePhotos>(nameof(RenderNative.TablePhotos.TexturePhoto)).ToInt32());
        Assert.Equal(48, sizeof(RenderNative.Photo));
        var mod = HostAccess.CreateContext(new ModInfo("photo", "Photo", "1.0.0", Path.GetTempPath()), 322, Path.GetTempPath());
        var other = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", Path.GetTempPath()), 323, Path.GetTempPath());
        var old = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            using var t = Render.CreateTexture(8, 8);
            var tail = (RenderNative.TablePhotos*)_table;
            tail->TexturePhoto = &Photo;
            ((RenderNative.Table*)tail)->Header.Size = 536;
            Assert.Equal(PhotoState.Unavailable, t.CapturePhoto().State);
            ((RenderNative.Table*)tail)->Header.Size = 544;
            Assert.Throws<ArgumentOutOfRangeException>(() => t.CapturePhoto(new RenderCaptureArea(0, 0, 2, 1)));
            Assert.Equal(PhotoState.Settling, t.CapturePhoto(readBack: true).State);
            Assert.Equal(RenderNative.CaptureReadBack, _captureFlags);
            var p = t.ReadPhoto();
            Assert.Equal((PhotoState.Ready, 88ul, 24u, 400u), (p.State, p.Generation, p.Frames, p.ReadyMilliseconds));
            Assert.True(p.Body && p.Equipment && !p.Unequipped);
            Assert.Equal(PhotoState.Cancelled, t.CancelPhoto().State);
            HostAccess.Current = other;
            Assert.Equal(PhotoState.Unavailable, t.ReadPhoto().State);
            Assert.Equal(PhotoState.Unavailable, t.CancelPhoto().State);
            Assert.Equal(PhotoState.Unavailable, t.CapturePhoto().State);
            HostAccess.Current = mod;
            mod.Retire();
            Assert.Equal(PhotoState.Unavailable, t.ReadPhoto().State);
            Assert.Equal(PhotoState.Unavailable, t.CapturePhoto().State);
            Assert.Equal(PhotoState.Unavailable, t.CancelPhoto().State);
        }
        finally { HostAccess.Current = old; mod.Retire(); other.Retire(); }
    }

    private static int _terrainCalls;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Watch(ulong owner, ulong handle, RenderNative.TerrainRequest* request, ulong* result)
    {
        ++_terrainCalls;
        if (owner != 322 || handle != 0 || request->Size != 40 || request->Capacity != 48) return 1;
        *result = 72;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TerrainRead(ulong owner, ulong handle, RenderNative.TerrainResult* state, byte* data, nuint capacity)
    {
        ++_terrainCalls;
        if (owner != 322 || handle != 72 || state == null || state->Size != 336) return 1;
        state->Bytes = data == null ? 40ul : 48ul;
        state->Chunks = 1;
        state->Revision = data == null ? 12ul : 13ul;
        if (data == null) return 0;
        if (capacity < state->Bytes) return 5;
        *(RenderNative.TerrainHeader*)data = new() { X = -3, SizeX = 2, SizeY = 2, SizeZ = 2, AgeMs = 33 };
        new Span<ushort>(data + 32, 8).Fill(0x8077);
        return 0;
    }

    [Fact]
    public void TerrainChecksItsOwnerSideAndTailAndRetriesAGrowingGrid()
    {
        Assert.Equal(560, sizeof(RenderNative.TableTerrain));
        Assert.Equal(544, Marshal.OffsetOf<RenderNative.TableTerrain>(nameof(RenderNative.TableTerrain.TerrainWatch)).ToInt32());
        Assert.Equal(552, Marshal.OffsetOf<RenderNative.TableTerrain>(nameof(RenderNative.TableTerrain.TerrainRead)).ToInt32());
        Assert.Equal(40, sizeof(RenderNative.TerrainRequest));
        Assert.Equal(32, sizeof(RenderNative.TerrainHeader));
        Assert.Equal(336, sizeof(RenderNative.TerrainResult));
        var mod = HostAccess.CreateContext(new ModInfo("terrain", "Terrain", "1.0.0", Path.GetTempPath()), 322, Path.GetTempPath());
        var other = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", Path.GetTempPath()), 323, Path.GetTempPath());
        var old = HostAccess.Current;
        var server = UiCaps.ServerForTests;
        HostAccess.Current = mod;
        _terrainCalls = 0;
        TerrainRegion Start() => Render.WatchTerrain(-Vector3.One, Vector3.One, capacityBytes: 48);
        try
        {
            var tail = (RenderNative.TableTerrain*)_table;
            tail->TerrainWatch = &Watch;
            ((RenderNative.Table*)tail)->Header.Size = 560;
            Assert.Contains("no terrain observer", Start().Read().Detail);
            tail->TerrainRead = &TerrainRead;
            ((RenderNative.Table*)tail)->Header.Size = 544;
            Assert.Contains("no terrain observer", Start().Read().Detail);
            ((RenderNative.Table*)tail)->Header.Size = 560;
            UiCaps.ServerForTests = true;
            Assert.Contains("dedicated server", Start().Read().Detail);
            UiCaps.ServerForTests = false;
            Assert.Contains("finite", Render.WatchTerrain(new(float.NaN), Vector3.One).Read().Detail);
            Assert.Equal(0, _terrainCalls);
            using var region = Start();
            var snapshot = region.Read();
            Assert.Equal(13ul, snapshot.Revision);
            var chunk = Assert.Single(snapshot.Chunks);
            Assert.Equal((-1.5f, 33ul, 8, (ushort)0x8077), (chunk.Origin.X, chunk.AgeMilliseconds, chunk.Samples.Length, chunk.Samples.Span[7]));
            Assert.False(region.Update(Vector3.One, Vector3.Zero));
            HostAccess.Current = other;
            region.Dispose();
            Assert.False(region.Update(Vector3.Zero, Vector3.One));
            Assert.Equal(0ul, region.Read().Revision);
            HostAccess.Current = mod;
            mod.Retire();
            region.Dispose();
            Assert.False(region.Update(Vector3.Zero, Vector3.One));
            Assert.Equal(0ul, region.Read().Revision);
            Assert.Equal(0ul, Start().Read().Revision);
            Assert.Equal(4, _terrainCalls);
        }
        finally { UiCaps.ServerForTests = server; HostAccess.Current = old; mod.Retire(); other.Retire(); }
    }

    [Fact]
    public void TerrainRejectsIncompleteAndOverflowingGrids()
    {
        RenderNative.TerrainResult state = new() { Revision = 1, Bytes = 40, Chunks = 1 };
        byte[] data = new byte[40];
        RenderNative.TerrainHeader header = new() { SizeX = int.MaxValue, SizeY = int.MaxValue, SizeZ = 4 };
        MemoryMarshal.Write(data, in header);
        Assert.Contains("incomplete", TerrainRegion.Decode(state, data).Detail);
        header.SizeX = header.SizeY = header.SizeZ = 1;
        MemoryMarshal.Write(data, in header);
        state.Bytes = 34;
        Assert.Contains("incomplete", TerrainRegion.Decode(state, data).Detail);
        state.Chunks = ulong.MaxValue;
        Assert.Contains("incomplete", TerrainRegion.Decode(state, data).Detail);
        state.Chunks = 1;
        state.Bytes = 0;
        Assert.Contains("incomplete", TerrainRegion.Decode(state, []).Detail);
    }

    [Fact]
    public void ModUnloadDisposesItsTexturesAndLateCreationCannotLeak()
    {
        var mod = HostAccess.CreateContext(new ModInfo("rtex-test", "Render texture test", "1.0.0", Path.GetTempPath()), 321, Path.GetTempPath());
        var old = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            var t = Render.CreateTexture(10, 20);
            Assert.Equal(321ul, _owner);
            mod.Retire();
            Assert.Equal(1, _released);
            Assert.Equal(RenderTextureState.Ended, t.State);
            Assert.Throws<InvalidOperationException>(() => Render.CreateTexture(10, 20));
            Assert.Equal(1, _created);
        }
        finally { HostAccess.Current = old; mod.Retire(); }
    }

    [Fact]
    public void QuadsAndWorldImagesDrawThroughImageQuad()
    {
        var image = new UiImage { Handle = 5, Width = 4, Height = 4 };
        var ev = new RenderFrameEvent { Width = 1920, Height = 1080, Scale = 1,
            Camera = new RenderCamera(new WorldPosition(0, 0, 0), Quaternion.Identity, MathF.PI / 3) };
        ev.Draw.Begin();
        try
        {
            ev.Draw.ImageQuad(image, new Vector2(0, 0), new Vector2(10, 0), new Vector2(10, 10), new Vector2(0, 10));
            Assert.Equal((1, 5ul), (_quads, _quadImage));
            // a 2 m square 10 m ahead: on screen, in cells; behind the camera: nothing
            _quads = 0;
            Assert.True(ev.World.Image(image, new WorldPosition(0, 0, 10), Vector3.UnitX, Vector3.UnitY, 2, 2));
            Assert.True(_quads >= 1 && _quadX2 > 1920 / 2f);
            _quads = 0;
            Assert.False(ev.World.Image(image, new WorldPosition(0, 0, -10), Vector3.UnitX, Vector3.UnitY, 2, 2));
            Assert.False(ev.World.Image(image, new WorldPosition(0, 0, 10), Vector3.Zero, Vector3.UnitY, 2, 2));
            Assert.Equal(0, _quads);
            // a plane reaching behind the camera: only the cells in front
            Assert.True(ev.World.Image(image, new WorldPosition(0, -1, 0), Vector3.UnitX, Vector3.UnitZ, 4, 40));
            Assert.InRange(_quads, 1, 16 * 16 - 1);
        }
        finally { ev.Draw.End(); }
    }

    [Fact]
    public void CenteredAreaKeepsTheTexturesAspect()
    {
        var a = RenderCaptureArea.Centered(1920, 1080, 512, 512);
        Assert.Equal(0, a.Y0);
        Assert.Equal(1, a.Y1);
        Assert.Equal(1080f / 1920, a.X1 - a.X0, 1e-4f);
        Assert.Equal(RenderCaptureArea.Whole, RenderCaptureArea.Centered(0, 1080, 1, 1));
    }

    // ---- the pixel upload (1.0, kiln#440) ----

    [Fact]
    public void SetPixelsPutsTheModPixelsOnAndNamesBothSizes()
    {
        using var t = Render.CreateTexture(64, 32);
        var px = new byte[64 * 32 * 4];
        px[0] = 1;
        px[1] = 2;
        Assert.Equal(RenderTextureReason.None, t.SetPixels(px, mipmaps: true, readBack: true));
        Assert.Equal(41ul, _setHandle);
        Assert.Equal((nuint)(64 * 32 * 4), _setSize);
        Assert.Equal((uint)(RenderNative.TextureSetMipmaps | RenderNative.TextureSetReadBack), _setFlags);
        Assert.False(_setPng);
        Assert.Equal((1, 2), (_setData[0], _setData[1]));  // the span's bytes go as they are
        Assert.Equal(RenderTextureReason.None, t.SetPixels(px, mipmaps: false));
        Assert.Equal(0u, _setFlags);  // neither asked: no flags
        // a span that is not exactly the texture's size throws, naming both
        var ex = Assert.Throws<ArgumentException>(() => t.SetPixels(new byte[64 * 32 * 4 - 1]));
        Assert.Contains("8191", ex.Message);  // 64*32*4 - 1
        Assert.Contains("8192", ex.Message);
        Assert.Throws<ArgumentException>(() => t.SetPixels(new byte[64 * 32 * 4 + 4]));
        // the refusal maps like a capture's
        _info.Refusal = (uint)RenderTextureReason.OverlayOff;
        _setRc = 3;
        Assert.Equal(RenderTextureReason.OverlayOff, t.SetPixels(px));
        Assert.Equal(RenderTextureReason.OverlayOff, t.LastRefusal);
        _setRc = 0;
        _info.Refusal = 0;
        Assert.Throws<ObjectDisposedException>(() => { t.Dispose(); t.SetPixels(px); });
    }

    [Fact]
    public void SetPngChecksTheHeaderAndTheTexturesSize()
    {
        using var t = Render.CreateTexture(64, 32);
        var png = PngHeader(64, 32);
        Assert.Equal(RenderTextureReason.None, t.SetPng(png));
        Assert.True(_setPng);
        Assert.Equal((nuint)png.Length, _setSize);
        Assert.Equal(png[^1], _setData[^1]);
        // a PNG of another size throws, naming both
        var ex = Assert.Throws<ArgumentException>(() => t.SetPng(PngHeader(32, 64)));
        Assert.Contains("32x64", ex.Message);
        Assert.Contains("64x32", ex.Message);
        // a picture whose header is fine and whose rest the native side cannot read: its words, under SetPng's own name
        _setRc = 1;
        _info.Detail[0] = (byte)'c';
        _info.Detail[1] = (byte)'u';
        _info.Detail[2] = (byte)'t';
        ex = Assert.Throws<ArgumentException>(() => t.SetPng(png));
        Assert.Equal("png", ex.ParamName);
        Assert.Contains("cut", ex.Message);
        (_setRc, _info.Detail[0]) = (0, 0);
        // a file that is not a readable PNG throws too
        Assert.Throws<ArgumentException>(() => t.SetPng(new byte[64]));
        Assert.Throws<ArgumentException>(() => t.SetPng(Array.Empty<byte>()));
        Assert.Throws<ArgumentException>(() => t.SetPng(PngHeader(0, 32)));
    }

    [Fact]
    public void CreateTextureFromPngTakesItsSizeFromThePicture()
    {
        var png = PngHeader(128, 64);
        using var t = Render.CreateTextureFromPng(png, "poster");
        Assert.Equal("poster", t.DisplayName);
        Assert.Equal((128, 64), (t.Width, t.Height));
        Assert.True(_setPng);
        Assert.Equal((nuint)png.Length, _setSize);
        Assert.Equal((uint)RenderNative.TextureSetMipmaps, _setFlags);  // mipmaps on by default, read-back off (as SetPng's)
        Assert.Throws<ArgumentException>(() => Render.CreateTextureFromPng(new byte[33]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.CreateTextureFromPng(PngHeader(5000, 10)));
    }

    [Fact]
    public void ContentMipLevelsAndMemoryComeFromTheNativeReads()
    {
        using var t = Render.CreateTexture(64, 32);
        Assert.Equal(RenderTextureContent.Empty, t.Content);  // the stub answers Empty, no mips, no bytes
        Assert.Equal(0, t.MipLevels);
        Assert.Equal(0L, t.MemoryBytes);
        _readsContent = (uint)RenderTextureContent.Pixels;
        _readsMips = 3;
        _readsMemory = 12345;
        Assert.Equal(RenderTextureContent.Pixels, t.Content);
        Assert.Equal(3, t.MipLevels);
        Assert.Equal(12345L, t.MemoryBytes);
        t.Dispose();
        Assert.Equal(RenderTextureContent.Empty, t.Content);  // disposed: no reads at all
        Assert.Equal(0, t.MipLevels);
        Assert.Equal(0L, t.MemoryBytes);
    }

    [Fact]
    public void WithoutTheUploadTailASetIsRefusedAndTheRowSaysServiceOlder()
    {
        var h = &_table->Base.Base.Base.Base.Header;
        (h->Size, h->Version) = (352, 6);  // a v6 table with the scene surfaces' tail, none of the upload's
        RenderNative.ResetForTests();
        Assert.Null(RenderNative.TU);
        using var t = Render.CreateTexture(64, 32);
        Assert.Equal(RenderTextureContent.Empty, t.Content);
        Assert.Equal(0, t.MipLevels);
        Assert.Equal(0L, t.MemoryBytes);
        // without the tail nothing is queued: the refusal says so (never a false None)
        Assert.Equal(RenderTextureReason.NoBackend, t.SetPixels(new byte[64 * 32 * 4]));
        Assert.Equal(RenderTextureReason.NoBackend, t.SetPng(PngHeader(64, 32)));
        Assert.Equal(0ul, _setSize);
        Assert.Equal(RenderTextureReason.NoBackend, t.LastRefusal);
        Assert.Contains("older than 0.2.0-dev.33.42", t.Detail);
        Assert.Equal(RenderTextureState.Waiting, t.State);  // captures work on
        // what it shows is said all the same: a capture's picture, or the world's
        _info.State = (uint)RenderTextureState.Ready;
        Assert.Equal((RenderTextureContent.Picture, 1), (t.Content, t.MipLevels));
        _info.Flags = RenderNative.TextureWorldCapture;
        Assert.Equal((RenderTextureContent.World, 1), (t.Content, t.MipLevels));
        Assert.Equal(RenderTextureReason.None, t.Capture());
        Assert.Equal((RenderTextureReason.None, ""), (t.LastRefusal, t.Detail));
        var (ok, reason, _) = UiCaps.RenderTextureUploadsState();
        Assert.False(ok);
        Assert.Equal(CapabilityReason.ServiceOlder, reason);
    }

    /// <summary>A call made on another thread while this one is inside kiln.render; it must not wait for it.</summary>
    private static T Meanwhile<T>(Func<T> call)
    {
        var other = Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return other.Wait(TimeSpan.FromSeconds(5)) ? other.Result : throw new TimeoutException("it waited for the picture");
    }

    [Fact]
    public void ABigPictureOnAWorkerDoesNotStopTheDraws()
    {
        // decoding and mipmaps take a part of a second on the mod's worker; the frame asks for the state and the handle meanwhile
        using var t = Render.CreateTexture(64, 32);
        Exception? failure = null;
        var asked = 0;
        _during = () =>
        {
            try
            {
                Assert.Equal(RenderTextureState.Waiting, Meanwhile(() => t.State));
                Assert.Equal(41ul, Meanwhile(() => t.NativeHandle));
                Assert.Equal("", Meanwhile(() => t.Detail));
                Assert.Equal(RenderTextureContent.Empty, Meanwhile(() => t.Content));
                asked++;
            }
            catch (Exception e) { failure ??= e; }
        };
        Assert.Equal(RenderTextureReason.None, t.SetPixels(new byte[64 * 32 * 4]));
        Assert.Equal(RenderTextureReason.None, t.SetPng(PngHeader(64, 32)));
        _info.Flags = RenderNative.TexturePixels;
        Assert.NotNull(t.ReadPixels());
        _during = null;
        Assert.Null(failure);
        Assert.Equal(3, asked);
    }

    [Fact]
    public void ATextureDisposedDuringASetAnswersReleasedAndThrowsNothing()
    {
        foreach (var rc in new[] { 0, 1, 3 })
        {
            _info.State = (uint)RenderTextureState.Waiting;
            _info.Reason = 0;
            _setRc = rc;
            var t = Render.CreateTexture(64, 32);
            Exception? failure = null;
            _during = () =>
            {
                try { Meanwhile(() => { t.Dispose(); return 0; }); }
                catch (Exception e) { failure ??= e; }
            };
            var answer = t.SetPixels(new byte[64 * 32 * 4]);
            _during = null;
            Assert.Null(failure);
            Assert.Equal(RenderTextureReason.Released, answer);
            Assert.Equal((RenderTextureState.Ended, RenderTextureReason.Released), (t.State, t.LastRefusal));
            Assert.Throws<ObjectDisposedException>(() => t.SetPixels(new byte[64 * 32 * 4]));  // from then on, as a capture
        }
    }

    /// <summary>A PNG's first bytes: the signature, then an IHDR chunk naming w x h (the rest of a real file is not
    /// needed: the header check reads no further).</summary>
    private static byte[] PngHeader(uint w, uint h)
    {
        var b = new byte[33];
        b[0] = 0x89;
        b[1] = (byte)'P';
        b[2] = (byte)'N';
        b[3] = (byte)'G';
        b[4] = 0x0D;
        b[5] = 0x0A;
        b[6] = 0x1A;
        b[7] = 0x0A;
        b[12] = (byte)'I';
        b[13] = (byte)'H';
        b[14] = (byte)'D';
        b[15] = (byte)'R';
        b[16] = (byte)(w >> 24);
        b[17] = (byte)(w >> 16);
        b[18] = (byte)(w >> 8);
        b[19] = (byte)w;
        b[20] = (byte)(h >> 24);
        b[21] = (byte)(h >> 16);
        b[22] = (byte)(h >> 8);
        b[23] = (byte)h;
        return b;
    }
}
