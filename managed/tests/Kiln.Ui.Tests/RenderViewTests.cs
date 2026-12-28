// SPDX-License-Identifier: MIT
// A second view of the world in C# (1.0): Render.CreateView and RenderView over a fake kiln.render table: the ABI's layouts, that
// every setting arrives where the C record has it, what is refused and why, and that nothing outlives its mod.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace RenderViewTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class RenderViewTests : IDisposable
{
    private const ulong Owner = 611, Texture = 41, Handle = 9;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly ModContext? _old = HostAccess.Current;
    private readonly ModContext _mod;
    private static RenderNative.TableSecondViews* _table;
    private static RenderNative.View _wish;
    private static RenderNative.ViewState _state;
    private static RenderNative.Work _work;
    private static uint _textureState;
    private static int _sets, _ends, _releases, _rc;

    public RenderViewTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        _table = (RenderNative.TableSecondViews*)NativeMemory.AllocZeroed((nuint)sizeof(RenderNative.TableSecondViews));
        var t = (RenderNative.TableV6*)_table;
        ((RenderNative.Table*)t)->Header = new() { Size = (uint)sizeof(RenderNative.TableSecondViews), Version = 6 };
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
        t->TextureClear = &Clear;
        t->GetTextureStatus = &TextureStatus;
        var pictures = (RenderNative.TablePictures*)_table;
        pictures->MeshTexture = &MeshTexture;
        pictures->MeshTextureRead = &MeshTextureRead;
        pictures->WorkRead = &ReadWork;
        _table->ViewSet = &Set;
        _table->ViewRead = &Read;
        (_wish, _state, _work, _textureState, _sets, _ends, _releases, _rc) = (default, default, default, 0, 0, 0, 0, 0);
        FakeUi.FakeUiTable.Other[RenderNative.Service] = (nint)_table;
        UiNative.ResetForTests(); RenderNative.ResetForTests();
        _mod = HostAccess.CreateContext(new ModInfo("window", "Window", "1.0.0", Path.GetTempPath()), Owner, Path.GetTempPath());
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
    private static int Info(ulong h, RenderNative.TextureInfo* i) { i->State = _textureState; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Image(ulong h, ulong* image) { *image = 77; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadPixels(ulong h, byte* rgba, nuint capacity, nuint* bytes) => 3;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong h) { _releases++; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clear(ulong h) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureStatus(RenderNative.TextureStatus* s) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MeshTexture(ulong owner, ulong mesh, ulong texture, RenderNative.MeshTexture* o) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MeshTextureRead(ulong owner, ulong mesh, RenderNative.MeshTexture* o) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadWork(ulong view, RenderNative.Work* w)
    {
        if (w->Size != (uint)sizeof(RenderNative.Work)) return 1;
        *w = _work;
        if (view != Handle) (w->ViewFrame, w->ViewGpuNs, w->ViewPairs) = (0, -1, 0);
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Set(ulong owner, ulong handle, RenderNative.View* v, ulong* result)
    {
        _sets++;
        if (owner != Owner || (handle != 0 && handle != Handle) || v->Size != (uint)sizeof(RenderNative.View)) return 1;
        if (_rc != 0) return _rc;
        _wish = *v;
        *result = Handle;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong owner, ulong handle, RenderNative.ViewState* o)
    {
        if (owner != Owner || handle != Handle) return 2;
        if (o == null) { _ends++; return 0; }
        if (o->Size != (uint)sizeof(RenderNative.ViewState)) return 1;
        *o = _state;
        return 0;
    }

    private static readonly WorldPosition Eye = new(1200.5, 60, -340.25);

    [Fact]
    public void TheLayoutsMatchKilnRenderH()
    {
        static int At<T>(string field) => (int)Marshal.OffsetOf<T>(field);
        Assert.Equal((256, 464, 648), (sizeof(RenderNative.View), sizeof(RenderNative.ViewState), sizeof(RenderNative.TableSecondViews)));
        Assert.Equal((232, 248), (At<RenderNative.View>("Omit"), At<RenderNative.View>("ObjectRange")));
        Assert.Equal((360, 368, 400, 432), (At<RenderNative.ViewState>("ContentFrame"), At<RenderNative.ViewState>("Objects"),
            At<RenderNative.ViewState>("Plants"), At<RenderNative.ViewState>("Actors")));
        Assert.Equal((32, 24), (sizeof(RenderNative.ViewCount), At<RenderNative.ViewCount>("Reasons")));
        Assert.Equal((16, 40, 136, 152), (At<RenderNative.View>("Position"), At<RenderNative.View>("Corners"), At<RenderNative.View>("Rotation"), At<RenderNative.View>("Fov")));
        Assert.Equal((164, 168, 176, 216, 228), (At<RenderNative.View>("Every"), At<RenderNative.View>("BudgetMs"), At<RenderNative.View>("Features"),
            At<RenderNative.View>("Detail"), At<RenderNative.View>("Reserved")));
        Assert.Equal((24, 48, 72, 136, 144, 160), (At<RenderNative.ViewState>("Drawn"), At<RenderNative.ViewState>("Width"), At<RenderNative.ViewState>("Position"),
            At<RenderNative.ViewState>("DrawingMs"), At<RenderNative.ViewState>("StepMs"), At<RenderNative.ViewState>("Detail")));
        Assert.Equal((632, 640), (At<RenderNative.TableSecondViews>("ViewSet"), At<RenderNative.TableSecondViews>("ViewRead")));
    }

    [Fact]
    public void ContentCanExceedTheDefaultsAndHasItsOwnDrawingTime()
    {
        using var view = Render.CreateView(Eye, Quaternion.Identity);
        Assert.Equal((0u, 256u, 96u, 24u, 160f, 120f), (_wish.Omit, _wish.Objects, _wish.Actors, _wish.Parts, _wish.ObjectRange, _wish.ActorRange));
        RenderViewContent c = new() { Objects = false, Actors = false, LocalPlayer = false, MaxObjects = 601, MaxActors = 111,
            MaxActorParts = 50, ObjectRange = 300, ActorRange = 200 };
        Assert.Null(view.Update(view.Options with { Content = c }));
        Assert.Equal(c, view.Options.Content);
        Assert.Equal((7u, 601u, 111u, 50u, 300f, 200f), (_wish.Omit, _wish.Objects, _wish.Actors, _wish.Parts, _wish.ObjectRange, _wish.ActorRange));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.Update(new() { Content = new() { MaxActors = 0 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.Update(new() { Content = new() { ObjectRange = float.NaN } }));
        Assert.Throws<ArgumentNullException>(() => view.Update(new() { Content = null! }));
        _state.ContentFrame = 89;
        _state.Objects = new() { Ms = 0.125f, Shown = 11, Waiting = 2, Omitted = 3, Failed = 4, Removed = 5, Reasons = 16 | 2048, Scanned = 61 };
        _state.Plants.Shown = 91;
        _state.Actors.Reasons = 32;
        var cost = view.ReadCost();
        Assert.False(cost.Ready);
        Assert.Equal(89, cost.ContentFrame);
        Assert.Equal(new RenderViewCount(TimeSpan.FromMilliseconds(0.125), 11, 2, 3, 4, 5,
            RenderViewOmission.Budget | RenderViewOmission.Scanning, 61), cost.Objects);
        Assert.Equal((91, RenderViewOmission.Cloth), (cost.Plants.Shown, cost.Actors.Reasons));
    }

    [Fact]
    public void AViewStartsCheapAndEverySettingArrives()
    {
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1);
        using var view = Render.CreateView(Eye, q);
        Assert.Equal(("Second view 1024x768", 1024, 768), (view.DisplayName, view.Texture.Width, view.Texture.Height));
        var w = _wish;
        Assert.Equal((Texture, 0u, 3u, 1.5f, 1f), (w.Texture, w.Flags, w.Every, w.BudgetMs, w.Scale));
        Assert.Equal((Eye.X, Eye.Y, Eye.Z, q.Y, q.W), (w.Position[0], w.Position[1], w.Position[2], w.Rotation[1], w.Rotation[3]));
        Assert.Equal((1u | 2 | 4 | 8, 3u, 512u, 0u, 0u, 0.5f), (w.Features, w.ShadowMaps, w.ShadowSize, w.Fog, w.Occlusion, w.OcclusionScale));
        Assert.Equal((16f, 64f, 96f), (w.Detail[0], w.Detail[1], w.Detail[2]));
        Assert.Equal(MathF.PI / 3, w.Fov, 5);

        Assert.Null(view.Update(new()
        {
            FieldOfViewDegrees = 90, NearPlane = 0.5f, FarPlane = 900, Every = 5, BudgetMilliseconds = 4, Scale = 0.25f, Fixed = true, Hidden = true,
            Quality = new()
            {
                Features = RenderViewFeatures.Shadows | RenderViewFeatures.Water, ShadowMaps = 6, ShadowSize = 1536, ShadowQuality = 3, LightShadows = 4,
                Fog = RenderViewLevel.Ultra, Occlusion = 2, OcclusionScale = 1, Reflections = RenderViewLevel.High, Water = RenderViewLevel.Medium,
                FinestDetail = 20, FineDetail = 80, CoarseDetail = 160,
            },
        }));
        w = _wish;
        Assert.Equal((RenderNative.ViewHidden | RenderNative.ViewFixed, 0.5f, 900f, 5u, 4f, 0.25f), (w.Flags, w.NearPlane, w.FarPlane, w.Every, w.BudgetMs, w.Scale));
        Assert.Equal((1u | 128, 6u, 1536u, 3u, 4u), (w.Features, w.ShadowMaps, w.ShadowSize, w.ShadowQuality, w.LightShadows));
        Assert.Equal((3u, 2u, 1f, 2u, 1u, 0u), (w.Fog, w.Occlusion, w.OcclusionScale, w.Reflections, w.Water, w.Reserved));
        Assert.Equal((20f, 80f, 160f, Eye.X), (w.Detail[0], w.Detail[1], w.Detail[2], w.Position[0]));
        Assert.True(view.Hidden && view.Options.Fixed);
        view.Hidden = false;
        Assert.Equal((RenderNative.ViewFixed, 5u), (_wish.Flags, _wish.Every));
        var sets = _sets;
        view.Hidden = false;  // nothing new
        Assert.Equal(sets, _sets);

        // a move is only the place; a cut is said once
        Assert.Null(view.Move(new(1, 2, 3), Quaternion.Identity, cut: true));
        Assert.Equal((RenderNative.ViewFixed | RenderNative.ViewCut, 2.0, 5u), (_wish.Flags, _wish.Position[1], _wish.Every));
        Assert.Null(view.Move(new(1, 3, 3), Quaternion.Identity));
        Assert.Equal((RenderNative.ViewFixed, 3.0), (_wish.Flags, _wish.Position[1]));
    }

    [Fact]
    public void AnOpeningIsFourCornersUntilTheNextMove()
    {
        var door = new ViewOpening(new(1, 2, 3), new(4, 5, 6), new(7, 8, 9), new(10, 11, 12));
        using var view = Render.CreateView(Eye, door);
        Assert.Equal(RenderNative.ViewCorners, _wish.Flags);
        for (var i = 0; i < 12; i++) Assert.Equal(i + 1.0, _wish.Corners[i]);
        Assert.Equal(door, view.Opening);
        Assert.Null(view.Update(view.Options with { Every = 1 }));  // other options keep the opening
        Assert.Equal((RenderNative.ViewCorners, 1u), (_wish.Flags, _wish.Every));
        Assert.Null(view.Move(Eye, Quaternion.Identity));
        Assert.True(_wish.Flags == 0 && view.Opening is null);
        Assert.Null(view.LookThrough(Eye, door, cut: true));
        Assert.Equal(RenderNative.ViewCorners | RenderNative.ViewCut, _wish.Flags);
        _rc = 1;
        Assert.Contains("near side", view.LookThrough(Eye, door));
    }

    [Fact]
    public void AReadingIsTheNativeOne()
    {
        using var view = Render.CreateView(Eye, Quaternion.Identity);
        _state = new() { Reason = 4, Age = ulong.MaxValue, DrawingMs = -1, AverageMs = -1 };
        var r = view.Read();
        Assert.Equal((RenderViewState.Waiting, ViewRoomReason.NoWorld, (long?)null, "Waiting (NoWorld)", Quaternion.Identity), (r.State, r.Reason, r.Age, r.DisplayName, r.Rotation));
        Assert.True(r.DrawingTime is null && r.AverageTime is null);
        _state = new()
        {
            State = 3, Drawn = 12, Skipped = 2, Age = 1, UsedWidth = 640, UsedHeight = 448, Every = 3, Scale = 0.625f, Fov = MathF.PI / 2, Aspect = 4f / 3,
            NearPlane = 0.1f, FarPlane = 4000, ShiftX = 0.25f, ShiftY = -0.5f, DrawingMs = 3, AverageMs = 1, StepMs = 0.5f, RecordMs = 0.75f, Features = 15, Made = 2,
        };
        (_state.Position[0], _state.Position[2], _state.Rotation[3]) = (7, 9, 1);
        r = view.Read();
        Assert.Equal((RenderViewState.Live, "Live", 12L, 2L, (long?)1, 640, 448), (r.State, r.DisplayName, r.Drawings, r.Skipped, r.Age, r.UsedWidth, r.UsedHeight));
        Assert.Equal((3, 0.625f, new WorldPosition(7, 0, 9), Quaternion.Identity, 2), (r.Every, r.Scale, r.Position, r.Rotation, r.TimesMade));
        Assert.Equal((90f, 0.1f, 4000f, new Vector2(0.25f, -0.5f), RenderViewFeatures.Standard), (MathF.Round(r.FieldOfViewDegrees, 3), r.NearPlane, r.FarPlane, r.LensShift, r.Features));
        Assert.Equal((3.0, 1.0, 0.5, 0.75), (r.DrawingTime!.Value.TotalMilliseconds, r.AverageTime!.Value.TotalMilliseconds, r.StepTime.TotalMilliseconds, r.RecordTime.TotalMilliseconds));

        // its texture ends with the world: the view is over, whatever the native side still says
        _textureState = (uint)RenderTextureState.Ended;
        r = view.Read();
        Assert.Equal((RenderViewState.Ended, ViewRoomReason.Texture), (r.State, r.Reason));
    }

    [Fact]
    public void ItsCostIsItsOwnFramesAndTheWholeOnes()
    {
        using var view = Render.CreateView(Eye, Quaternion.Identity);
        _work = new() { State = 1, Frame = 100, GpuNs = 9_000_000, ViewFrame = 98, ViewGpuNs = 2_500_000, Pairs = 140, ViewPairs = 31 };
        var c = view.ReadCost();
        Assert.Equal((true, 98L, 2.5, 31), (c.Ready, c.Frame, c.Graphics!.Value.TotalMilliseconds, c.CommandLists));
        Assert.Equal((100L, 9.0, 140), (c.WholeFrame.Frame, c.WholeFrame.Graphics!.Value.TotalMilliseconds, c.WholeFrame.CommandLists));
        _work.ViewGpuNs = -1;  // not known is not zero
        c = view.ReadCost();
        Assert.True(c.Ready && c.Graphics is null);
        _work.ViewFrame = 0;
        Assert.False(view.ReadCost().Ready);
        Assert.Equal(140, Render.ReadFrameCost().CommandLists);
    }

    [Fact]
    public void ASettingOutOfRangeIsNamedAndARefusalKeepsTheOldOne()
    {
        void Bad(string name, RenderViewOptions o)
        {
            Assert.Equal(name, Assert.Throws<ArgumentOutOfRangeException>(() => Render.CreateView(Eye, Quaternion.Identity, o)).ParamName);
        }
        Bad("Width", new() { Width = 128 });
        Bad("Height", new() { Height = 5000 });
        Bad("Every", new() { Every = 0 });
        Bad("Scale", new() { Scale = float.NaN });
        Bad("FieldOfViewDegrees", new() { FieldOfViewDegrees = 180 });
        Bad("FarPlane", new() { NearPlane = 5, FarPlane = 4 });
        Bad("ShadowMaps", new() { Quality = new() { ShadowMaps = 7 } });
        Bad("FineDetail", new() { Quality = new() { FineDetail = 8 } });
        Bad("Features", new() { Quality = new() { Features = RenderViewFeatures.Fog } });
        Bad("Features", new() { Quality = new() { Features = (RenderViewFeatures)4096 } });
        Assert.Equal(0, _sets);
        using var view = Render.CreateView(Eye, Quaternion.Identity);
        var before = _wish;
        _rc = 1;
        Assert.NotNull(view.Move(new(double.NaN, 0, 0), Quaternion.Identity));
        Assert.NotNull(view.Update(new() { Every = 9 }));
        Assert.Equal(3, view.Options.Every);
        _rc = 0;
        Assert.Null(view.Update(view.Options));
        Assert.Equal((before.Position[0], before.Every), (_wish.Position[0], _wish.Every));
    }

    [Fact]
    public void ItEndsOnceAndNothingIsCalledAfterItsMod()
    {
        var view = Render.CreateView(Eye, Quaternion.Identity);
        view.Dispose();
        view.Dispose();
        Assert.Equal((1, 1), (_ends, _releases));
        Assert.Equal((RenderViewState.Ended, "the view was disposed"), (view.Read().State, view.Read().Detail));
        Assert.Equal("the view was disposed", view.Move(Eye, Quaternion.Identity));
        Assert.False(view.ReadCost().Ready);

        // refused from the start: never null, and it says why
        _rc = 3;
        using (var refused = Render.CreateView(Eye, Quaternion.Identity))
            Assert.Equal((RenderViewState.Ended, refused.Read().Detail), (refused.Read().State, refused.Move(Eye, Quaternion.Identity)));
        _rc = 0;
        ((RenderNative.Table*)_table)->Header.Size = (uint)sizeof(RenderNative.TablePictures);
        RenderNative.ResetForTests();
        using (var older = Render.CreateView(Eye, Quaternion.Identity)) Assert.Contains("older than 1.0", older.Read().Detail);
        ((RenderNative.Table*)_table)->Header.Size = (uint)sizeof(RenderNative.TableSecondViews);
        RenderNative.ResetForTests();

        var kept = Render.CreateView(Eye, Quaternion.Identity);
        var sets = _sets;
        _mod.Retire();
        Assert.Equal((RenderViewState.Ended, "the mod has unloaded"), (kept.Read().State, kept.Read().Detail));
        Assert.Equal("the mod has unloaded", kept.Move(Eye, Quaternion.Identity));
        Assert.Equal("the mod has unloaded", kept.Update(new()));
        Assert.False(kept.ReadCost().Ready);
        Assert.Equal(sets, _sets);
    }
}
