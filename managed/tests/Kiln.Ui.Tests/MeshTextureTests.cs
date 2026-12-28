// SPDX-License-Identifier: MIT
// kiln.render's 1.0 picture and cost functions in C#: SceneMesh.SetTexture/ClearTexture/ReadTexture and Render.ReadFrameCost
// over a fake kiln.render table, the ABI's layouts, the owner's unload and an older kiln.render.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace MeshTextureTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class MeshTextureTests : IDisposable
{
    private const ulong Owner = 511, Mesh = 7, Texture = 41;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly ModContext? _old = HostAccess.Current;
    private readonly ModContext _mod;
    private static RenderNative.TablePictures* _table;
    private static ulong _shown;
    private static int _sets, _reads, _rc;
    private static string _why = "";
    private static RenderNative.MeshTexture _picture;
    private static RenderNative.Work _work;

    public MeshTextureTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        _table = (RenderNative.TablePictures*)NativeMemory.AllocZeroed((nuint)sizeof(RenderNative.TablePictures));
        var t = (RenderNative.TableV6*)_table;
        ((RenderNative.Table*)t)->Header = new() { Size = (uint)sizeof(RenderNative.TablePictures), Version = 6 };
        ((RenderNative.Table*)t)->GetStatus = &Status;
        t->Base.Base.TextStyled = &TextStyled;
        t->Base.Base.Base.GetOutlineStatus = &OutlineStatus;
        t->ImageQuad = &Quad;
        t->TextureCreate = &Create;
        t->TextureCapture = &Capture;
        t->TextureInfoOf = &Info;
        t->TextureImage = &Image;
        t->TextureRead = &ReadPixels;
        t->TextureRelease = &Release;
        t->TextureClear = &Release;
        t->GetTextureStatus = &TextureStatus;
        ((RenderNative.TableMeshes*)_table)->MeshDraw = &Draw;
        ((RenderNative.TableMeshes*)_table)->MeshRead = &Read;
        _table->MeshTexture = &SetTexture;
        _table->MeshTextureRead = &ReadTexture;
        _table->WorkRead = &ReadWork;
        (_shown, _sets, _reads, _rc, _why, _picture, _work) = (0, 0, 0, 0, "", default, default);
        FakeUi.FakeUiTable.Other[RenderNative.Service] = (nint)_table;
        UiNative.ResetForTests(); RenderNative.ResetForTests();
        _mod = HostAccess.CreateContext(new ModInfo("pane", "Pane", "1.0.0", Path.GetTempPath()), Owner, Path.GetTempPath());
        HostAccess.Current = _mod;
    }

    public void Dispose()
    {
        HostAccess.Current = _old;
        _mod.Retire();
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
    private static void Quad(ulong image, float* xy, float* uv, uint tint) { }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Create(ulong owner, uint w, uint h, ulong* handle) { *handle = Texture; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Capture(ulong h, RenderNative.Capture* c) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(ulong h, RenderNative.TextureInfo* i) { i->Width = 64; i->Height = 32; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Image(ulong h, ulong* image) { *image = 77; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadPixels(ulong h, byte* rgba, nuint capacity, nuint* bytes) => 3;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong h) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureStatus(RenderNative.TextureStatus* s) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Draw(ulong owner, ulong id, RenderNative.Mesh* d, ulong* result) { *result = Mesh; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong owner, ulong id, RenderNative.MeshResult* r) => 0;

    private static void Text(byte* to, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var i = 0; i < 128; ++i) to[i] = i < bytes.Length ? bytes[i] : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetTexture(ulong owner, ulong mesh, ulong texture, RenderNative.MeshTexture* o)
    {
        _sets++;
        if (owner != Owner || mesh != Mesh || o->Size != (uint)sizeof(RenderNative.MeshTexture)) return 1;
        Text(o->Detail, _why);
        if (_rc == 0) _shown = texture;
        return _rc;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadTexture(ulong owner, ulong mesh, RenderNative.MeshTexture* o)
    {
        _reads++;
        if (owner != Owner || mesh != Mesh || o->Size != (uint)sizeof(RenderNative.MeshTexture)) return 1;
        if (_rc != 0) return _rc;
        *o = _picture;
        o->Texture = _shown;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadWork(ulong view, RenderNative.Work* w)
    {
        if (view != 0 || w->Size != (uint)sizeof(RenderNative.Work)) return 1;
        *w = _work;
        Text(w->Detail, _why);
        return _rc;
    }

    private static SceneMesh Pane()
    {
        MeshVertex[] v = [new(Vector3.Zero, Vector2.Zero, Vector4.One), new(Vector3.UnitY, Vector2.Zero, Vector4.One),
            new(Vector3.UnitX, Vector2.Zero, Vector4.One)];
        return Render.DrawMesh(v, [0, 1, 2], Matrix4x4.Identity);
    }

    [Fact]
    public void TheLayoutsMatchKilnRenderH()
    {
        Assert.Equal(304, sizeof(RenderNative.MeshTexture));
        Assert.Equal(48, (int)Marshal.OffsetOf<RenderNative.MeshTexture>(nameof(RenderNative.MeshTexture.View)));
        Assert.Equal(176, (int)Marshal.OffsetOf<RenderNative.MeshTexture>(nameof(RenderNative.MeshTexture.Detail)));
        Assert.Equal(208, sizeof(RenderNative.Work));
        Assert.Equal(16, (int)Marshal.OffsetOf<RenderNative.Work>(nameof(RenderNative.Work.GpuNs)));
        Assert.Equal(56, (int)Marshal.OffsetOf<RenderNative.Work>(nameof(RenderNative.Work.ViewFrame)));
        Assert.Equal(72, (int)Marshal.OffsetOf<RenderNative.Work>(nameof(RenderNative.Work.Detail)));
        Assert.Equal(632, sizeof(RenderNative.TablePictures));
        Assert.Equal(608, (int)Marshal.OffsetOf<RenderNative.TablePictures>(nameof(RenderNative.TablePictures.MeshTexture)));
        Assert.Equal(624, (int)Marshal.OffsetOf<RenderNative.TablePictures>(nameof(RenderNative.TablePictures.WorkRead)));
    }

    [Fact]
    public void AMeshTakesATextureAndReadsOnePictureWithItsCamera()
    {
        using var pane = Pane();
        using var view = Render.CreateTexture(64, 32, "View");
        Assert.Null(pane.SetTexture(view));
        Assert.Equal(Texture, _shown);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1, 2, 0.1f, 100);
        _picture = new() { State = 2, Frame = 1234, Session = 3, Width = 48, Height = 24, Exposure = 0.5f, HasCamera = 1,
            View = Matrix4x4.CreateTranslation(1, 2, 3), Projection = projection };
        var r = pane.ReadTexture();
        Assert.Equal((MeshTextureState.Shown, 1234L, 3u, 48, 24, 0.5f, "", "Shown"),
            (r.State, r.Frame, r.Session, r.Width, r.Height, r.Exposure, r.Detail, r.DisplayName));
        Assert.Same(view, r.Texture);
        Assert.Equal(Matrix4x4.CreateTranslation(1, 2, 3), r.View);
        Assert.Equal(projection, r.Projection);
        _picture.HasCamera = 0;
        r = pane.ReadTexture();
        Assert.True(r.View is null && r.Projection is null);

        // a refusal says why and changes nothing
        (_rc, _why) = (3, "no room for the picture");
        Assert.Equal("no room for the picture", pane.ClearTexture());
        _why = "";
        Assert.Contains("result 3", pane.ClearTexture());
        Assert.Equal("The draw has ended.", pane.ReadTexture().Detail);
        _rc = 0;
        Assert.Same(view, pane.ReadTexture().Texture);
        Assert.Null(pane.ClearTexture());
        Assert.Equal(0ul, _shown);
        Assert.Null(pane.ReadTexture().Texture);
        Assert.Throws<ArgumentNullException>(() => pane.SetTexture(null!));
        view.Dispose();
        var before = _sets;
        Assert.Contains("disposed", pane.SetTexture(view));
        Assert.Equal(before, _sets);
    }

    [Fact]
    public void AfterTheModEndsAndWithAnOlderKilnNothingIsCalled()
    {
        var pane = Pane();
        using var view = Render.CreateTexture(64, 32, "View");
        ((RenderNative.Table*)_table)->Header.Size = (uint)sizeof(RenderNative.TableOutlines);
        RenderNative.ResetForTests();
        Assert.False(RenderNative.HasPictures);
        Assert.Contains("older than 1.0", pane.SetTexture(view));
        Assert.Contains("older than 1.0", pane.ReadTexture().Detail);
        Assert.Contains("older than 1.0", Render.ReadFrameCost().Detail);
        ((RenderNative.Table*)_table)->Header.Size = (uint)sizeof(RenderNative.TablePictures);
        RenderNative.ResetForTests();
        Assert.True(RenderNative.HasPictures);
        _work = new() { State = 1, Frame = 100 };
        _mod.Retire();
        var late = Render.ReadFrameCost();
        Assert.False(late.Ready);
        Assert.Equal("the mod has unloaded", late.Detail);
        Assert.Equal("the mod has unloaded", pane.SetTexture(null!));
        Assert.Equal("the mod has unloaded", pane.SetTexture(view));
        Assert.Equal("the mod has unloaded", pane.ClearTexture());
        Assert.Equal(MeshTextureState.None, pane.ReadTexture().State);
        Assert.Equal((0, 0), (_sets, _reads));
    }

    [Fact]
    public void AFrameIsMeasuredOrSaysWhyNot()
    {
        (_work, _why) = (new() { GpuNs = -1 }, "Measuring has begun: ask again in a few frames.");
        var first = Render.ReadFrameCost();
        Assert.Equal((false, 0L, (TimeSpan?)null), (first.Ready, first.Frame, first.Graphics));
        Assert.Equal(_why, first.Detail);
        (_work, _why) = (new() { State = 1, Frame = 99, GpuNs = 6_500_000, PicturesNs = 1000, CopiesNs = 2000, MeshesNs = 3000,
            ViewsNs = 4000 }, "");
        var cost = Render.ReadFrameCost();
        Assert.Equal((true, 99L, 6.5), (cost.Ready, cost.Frame, cost.Graphics!.Value.TotalMilliseconds));
        Assert.Equal((1.0, 2.0, 3.0, 4.0), (cost.Pictures.TotalMicroseconds, cost.Copies.TotalMicroseconds,
            cost.Meshes.TotalMicroseconds, cost.Views.TotalMicroseconds));
        Assert.Equal((10.0, ""), (cost.KilnTotal.TotalMicroseconds, cost.Detail));
        // Kiln's share is known, the graphics card's is not
        (_work.GpuNs, _why) = (-1, "too many command lists");
        cost = Render.ReadFrameCost();
        Assert.True(cost.Ready && cost.Graphics is null);
        Assert.Equal("too many command lists", cost.Detail);
        (_rc, _why) = (3, "");
        Assert.Contains("result 3", Render.ReadFrameCost().Detail);
    }
}
