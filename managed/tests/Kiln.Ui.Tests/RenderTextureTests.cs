// SPDX-License-Identifier: MIT
// kiln.render v6 in C# (0.2.0-dev.32.14): RenderTexture over a fake kiln.render table, the ABI's layouts, the owner's
// unload, an older kiln.render, RenderDraw.ImageQuad and WorldDraw.Image's cells; world captures (0.2.0-dev.33.3).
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

    public RenderTextureTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        _table = (RenderNative.TableV6*)NativeMemory.AllocZeroed((nuint)sizeof(RenderNative.TableV6));
        var t = &_table->Base.Base.Base.Base;
        t->Header = new() { Size = (uint)sizeof(RenderNative.TableV6), Version = 6 };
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
        FakeUi.FakeUiTable.Other[RenderNative.Service] = (nint)_table;
        (_created, _released, _quads, _owner, _quadImage, _refusal, _captureFlags, _captureInterval, _quadX2) = (0, 0, 0, 0, 0, 0, 0, 0, 0);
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
}
