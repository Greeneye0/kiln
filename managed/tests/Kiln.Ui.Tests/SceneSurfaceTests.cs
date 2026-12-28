// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces in C# (0.2.0-dev.33.3): SurfaceDraw over a fake kiln.render table, the ABI's layouts, the
// values refused before the native call, no public API for the held parts, overrides in order (re-submitted with replaces), faulty
// overrides, re-entrancy, an older kiln.render, each tail degrading on its own, the owner's unload, display names.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace SceneSurfaceTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class SceneSurfaceTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private static RenderNative.TableSurfaces* _table;
    private static int _created, _released, _textureFails;
    private static ulong _owner, _nextHandle;
    private static bool _notFoundOnReplace;
    private static RenderNative.Surface _last;
    private static ulong _light;
    private static RenderNative.SurfaceInfo _info;
    private static readonly List<ulong> Replaced = new();

    public SceneSurfaceTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        _table = (RenderNative.TableSurfaces*)NativeMemory.AllocZeroed((nuint)sizeof(RenderNative.TableProbes));
        var t6 = &_table->Base.Base.Base;
        var t = &t6->Base.Base.Base.Base;
        t->Header = new() { Size = (uint)sizeof(RenderNative.TableSurfaces), Version = 9 };
        t->GetStatus = &Status;
        t6->ImageQuad = &Quad;
        t6->TextureCreate = &TextureCreate;
        t6->TextureCapture = &TextureCapture;
        t6->TextureInfoOf = &TextureInfo;
        t6->TextureImage = &TextureImage;
        t6->TextureRead = &TextureRead;
        t6->TextureRelease = &TextureRelease;
        t6->TextureClear = &Clear;
        t6->GetTextureStatus = &TextureStatus;
        _table->SurfaceCreate = &Create;
        _table->SurfaceInfoOf = &Info;
        _table->SurfaceRelease = &Release;
        _table->SurfaceClear = &Clear;
        _table->GetSurfaceStatus = &SurfaceStatus;
        FakeUi.FakeUiTable.Other[RenderNative.Service] = (nint)_table;
        (_created, _released, _textureFails, _owner, _nextHandle, _notFoundOnReplace) = (0, 0, 0, 0, 100, false);
        _last = default;
        Replaced.Clear();
        _info = new() { Size = (uint)sizeof(RenderNative.SurfaceInfo), State = (uint)SurfaceDrawState.Live, WhyNot = (uint)SurfaceDrawOutcome.Waiting };
        UiNative.ResetForTests(); RenderNative.ResetForTests();
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int Probe(ulong owner, RenderNative.Surface* area, ulong* id)
    {
        _last = *area;
        *id = 99;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int ProbeRead(ulong owner, ulong id, RenderNative.ProbeResult* r)
    {
        if (id != 99) return 1;
        if (r == null) { ++_released; return 0; }
        r->State = 1;
        r->X = 8;
        r->Nz = -1;
        r->Bias = 0.16f;
        r->Frame = 41;
        return 0;
    }

    [Fact]
    public void DepthProbeUsesItsOwnTailAndReleasesOnce()
    {
        using var texture = Render.CreateTexture(32, 32);
        var area = new SceneSurface(new WorldPosition(8, 2, 1), Vector3.UnitX, Vector3.UnitY, 2, 1, texture, "Wall");
        using var older = Render.ProbeSurface(area);
        Assert.Equal(SurfaceProbeState.Unknown, older.Read().State);
        Assert.NotEmpty(older.Read().Detail);
        var table = (RenderNative.TableProbes*)_table;
        ((RenderNative.Table*)table)->Header.Size = (uint)sizeof(RenderNative.TableProbes);
        Assert.Equal(496, sizeof(RenderNative.TableProbes));
        Assert.Equal(168, sizeof(RenderNative.ProbeResult));
        table->Probe = &Probe;
        table->ProbeRead = &ProbeRead;
        using var probe = Render.ProbeSurface(area);
        Assert.Equal(2, _last.Width);
        var hit = probe.Read();
        Assert.Equal(SurfaceProbeState.Hit, hit.State);
        Assert.Equal(8, hit.Position.X);
        Assert.Equal(-Vector3.UnitZ, hit.Normal);
        Assert.Equal(0.16f, hit.DepthBias);
        Assert.Equal(41ul, hit.Frame);
        probe.Dispose();
        probe.Dispose();
        Assert.Equal(1, _released);
    }

    [Fact]
    public void LightSourceIsOptionalAndReadsBlackSeparatelyFromMissing()
    {
        using var photo = Render.CreateTexture(32, 32);
        using var light = Render.CreateTexture(64, 36);
        var area = new SceneSurface(new WorldPosition(0, 2, 3), Vector3.UnitX, Vector3.UnitY, 2, 1, photo, "Wall");
        using var draw = Render.DrawSurface(area, SurfacePass.Default with { LightFrom = light });
        Assert.Equal(128u, _last.Size); // older host
        var table = (RenderNative.TableProbes*)_table;
        ((RenderNative.Table*)table)->Header.Size = (uint)sizeof(RenderNative.TableProbes);
        table->Probe = &Probe;
        table->ProbeRead = &ProbeRead;
        Assert.Equal(SurfaceDrawReason.None, draw.Update(area, draw.Pass));
        Assert.Equal(136u, _last.Size);
        Assert.Equal(light.NativeHandle, _light);
        Assert.Same(light, draw.EffectivePass.LightFrom);
        Assert.Null(draw.Brightness);
        _info.Brightness = 1;
        Assert.Equal(0f, draw.Brightness);
        _info.Brightness = 256;
        Assert.Equal(1f, draw.Brightness);
        // the gain goes over with the colours, only where there is a light
        Assert.Equal(SurfaceDrawReason.None, draw.Update(area, draw.Pass with { Tint = new Color(255, 51, 0, 51), LightGain = 2.5f }));
        Assert.Equal((2.5f, 0.5f, 0f, 0.2f), (_last.TintR, _last.TintG, _last.TintB, _last.TintA));
        Assert.Equal(SurfaceDrawReason.None, draw.Update(area, SurfacePass.Default with { LightGain = 2.5f }));
        Assert.Equal((1f, 1f), (_last.TintR, _last.TintA));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Update(area, SurfacePass.Default with { LightGain = 0.5f }));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Update(area, SurfacePass.Default with { LightGain = float.NaN }));
        Assert.Equal(SurfaceDrawReason.None, draw.Update(area, SurfacePass.Default));
        Assert.Equal(128u, _last.Size);
        Assert.Equal(0ul, _light);
    }

    public void Dispose()
    {
        SceneSurfaces.ResetForTests();  // before the fake table goes: no draw may call into freed memory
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
    private static void Quad(ulong image, float* xy, float* uv, uint tint) { }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureCreate(ulong owner, uint w, uint h, ulong* handle)
    {
        if (_textureFails > 0)
        {
            _textureFails--;
            return 3;
        }
        *handle = 41;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureCapture(ulong h, RenderNative.Capture* c) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureInfo(ulong h, RenderNative.TextureInfo* i)
    {
        *i = new() { Size = (uint)sizeof(RenderNative.TextureInfo), State = (uint)RenderTextureState.Ready, Width = 64, Height = 32 };
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureImage(ulong h, ulong* image) { *image = 77; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureRead(ulong h, byte* rgba, nuint capacity, nuint* bytes) => 3;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureRelease(ulong h) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TextureStatus(RenderNative.TextureStatus* s) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Create(ulong owner, RenderNative.Surface* s, ulong* handle)
    {
        if (s->Replaces != 0 && _notFoundOnReplace)
        {
            _notFoundOnReplace = false;
            return 2;
        }
        _created++;
        _owner = owner;
        _last = *s;
        _light = s->Size == 136 ? ((RenderNative.LitSurface*)s)->Light : 0;
        if (s->Replaces != 0) Replaced.Add(s->Replaces);
        *handle = ++_nextHandle;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(ulong h, RenderNative.SurfaceInfo* i) { *i = _info; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong h) { _released++; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clear(ulong owner) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SurfaceStatus(RenderNative.SurfaceStatus* s)
    {
        s->Available = 1;
        s->Live = 3;
        s->Drawn = 2;
        s->Depth = 1;
        s->Frames = 9;
        s->Detail[0] = (byte)'d';
        return 0;
    }

    private static SceneSurface Wall(RenderTexture t, string name = "wall") =>
        new(new WorldPosition(10, 20, 30), new Vector3(2, 0, 0), new Vector3(0, 0.5f, 0), 4, 2, t, name);

    [Fact]
    public void AbiLayoutsMatchTheNativeContract()
    {
        Assert.Equal(128, sizeof(RenderNative.Surface));
        Assert.Equal(8, Marshal.OffsetOf<RenderNative.Surface>(nameof(RenderNative.Surface.X)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<RenderNative.Surface>(nameof(RenderNative.Surface.RightX)).ToInt32());
        Assert.Equal(44, Marshal.OffsetOf<RenderNative.Surface>(nameof(RenderNative.Surface.UpX)).ToInt32());
        Assert.Equal(64, Marshal.OffsetOf<RenderNative.Surface>(nameof(RenderNative.Surface.Texture)).ToInt32());
        Assert.Equal(72, Marshal.OffsetOf<RenderNative.Surface>(nameof(RenderNative.Surface.TintR)).ToInt32());
        Assert.Equal(88, Marshal.OffsetOf<RenderNative.Surface>(nameof(RenderNative.Surface.UvScaleX)).ToInt32());
        Assert.Equal(104, Marshal.OffsetOf<RenderNative.Surface>(nameof(RenderNative.Surface.DepthMode)).ToInt32());
        Assert.Equal(116, Marshal.OffsetOf<RenderNative.Surface>(nameof(RenderNative.Surface.Priority)).ToInt32());
        Assert.Equal(120, Marshal.OffsetOf<RenderNative.Surface>(nameof(RenderNative.Surface.Replaces)).ToInt32());
        Assert.Equal(160, sizeof(RenderNative.SurfaceInfo));
        Assert.Equal(24, Marshal.OffsetOf<RenderNative.SurfaceInfo>(nameof(RenderNative.SurfaceInfo.Frame)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<RenderNative.SurfaceInfo>(nameof(RenderNative.SurfaceInfo.Detail)).ToInt32());
        Assert.Equal(160, sizeof(RenderNative.SurfaceStatus));
        Assert.Equal(24, Marshal.OffsetOf<RenderNative.SurfaceStatus>(nameof(RenderNative.SurfaceStatus.Frames)).ToInt32());
        Assert.Equal(352, sizeof(RenderNative.TableSurfaces));
        Assert.Equal(312, Marshal.OffsetOf<RenderNative.TableSurfaces>(nameof(RenderNative.TableSurfaces.SurfaceCreate)).ToInt32());
        Assert.Equal(344, Marshal.OffsetOf<RenderNative.TableSurfaces>(nameof(RenderNative.TableSurfaces.GetSurfaceStatus)).ToInt32());
    }

    [Fact]
    public void DrawUpdateAndDispose()
    {
        using var texture = Render.CreateTexture(64, 32);
        var pass = new SurfacePass(new Color(255, 128, 0, 51), WorldFaceDepth.TestedOrPlain, new Vector4(0.5f, 1, 0.25f, 0), "half")
            { DepthBias = 0.5f, DepthBiasPerMetre = 0.01f, Priority = 4 };
        var d = Render.DrawSurface(Wall(texture), pass);
        Assert.Equal("wall", d.DisplayName);
        Assert.Equal(1, _created);
        Assert.Equal(128u, _last.Size);
        Assert.Equal((10.0, 20.0, 30.0), (_last.X, _last.Y, _last.Z));
        Assert.Equal((2f, 0f, 0f, 0f, 0.5f, 0f), (_last.RightX, _last.RightY, _last.RightZ, _last.UpX, _last.UpY, _last.UpZ));
        Assert.Equal((4f, 2f, 41ul), (_last.Width, _last.Height, _last.Texture));
        Assert.Equal((1f, 128 / 255f, 0f, 0.2f), (_last.TintR, _last.TintG, _last.TintB, _last.TintA));
        Assert.Equal((0.5f, 1f, 0.25f, 0f), (_last.UvScaleX, _last.UvScaleY, _last.UvOffsetX, _last.UvOffsetY));
        Assert.Equal(((uint)WorldFaceDepth.TestedOrPlain, 0.5f, 0.01f, 4, 0u, 0ul),
            (_last.DepthMode, _last.DepthBias, _last.DepthBiasRel, _last.Priority, _last.Flags, _last.Replaces));
        Assert.Equal(SurfaceDrawState.Live, d.State);
        Assert.Equal(SurfaceDrawOutcome.Waiting, d.LastFrame);
        Assert.Same(pass, d.Pass);
        Assert.Same(pass, d.EffectivePass);

        // a new placement: one native record replaces the other in the same step
        var moved = Wall(texture, "moved") with { Center = new WorldPosition(1, 2, 3) };
        Assert.Equal(SurfaceDrawReason.None, d.Update(moved, pass with { Hidden = true }));
        Assert.Equal(2, _created);
        Assert.Equal([101ul], Replaced);
        Assert.Equal(RenderNative.SurfaceHidden, _last.Flags);
        Assert.Equal((1.0, 2.0, 3.0), (_last.X, _last.Y, _last.Z));
        Assert.Equal("moved", d.DisplayName);

        _info.Tested = 1;
        _info.Frame = 77;
        _info.WhyNot = (uint)SurfaceDrawOutcome.Drawn;
        Assert.True(d.DepthTested);
        Assert.Equal(77ul, d.Frame);
        Assert.Equal(SurfaceDrawOutcome.Drawn, d.LastFrame);

        d.Dispose();
        d.Dispose();
        Assert.Equal(1, _released);
        Assert.Equal(SurfaceDrawState.Ended, d.State);
        Assert.Equal(SurfaceDrawReason.Released, d.Reason);
        Assert.Equal(SurfaceDrawOutcome.Ended, d.LastFrame);
        Assert.Throws<ObjectDisposedException>(() => d.Update(moved, pass));
        Assert.Equal(new SceneSurfaceStats(true, 3, 2, true, 9, "d"), Render.SurfaceStats);
        Assert.Equal("Scene surfaces", Render.SurfaceStats!.Value.DisplayName);
    }

    [Fact]
    public void AnEndedRecordIsMadeAgainInsteadOfReplaced()
    {
        using var texture = Render.CreateTexture(8, 8);
        using var d = Render.DrawSurface(Wall(texture), SurfacePass.Default);
        _notFoundOnReplace = true;  // the world ended the native record meanwhile
        Assert.Equal(SurfaceDrawReason.None, d.Update(Wall(texture), SurfacePass.Default with { Priority = 1 }));
        Assert.Equal(2, _created);
        Assert.Equal(0ul, _last.Replaces);
        Assert.Equal(1, _last.Priority);
    }

    [Fact]
    public void AnOverrideChangeDoesNotMakeAnEndedDrawAgain()
    {
        using var texture = Render.CreateTexture(8, 8);
        using var d = Render.DrawSurface(Wall(texture), SurfacePass.Default);
        Assert.Equal(1, _created);
        // the world ended the native record (menu -> join B); the mod has not looked at the draw since
        (_info.State, _info.Reason, _info.WhyNot) =
            ((uint)SurfaceDrawState.Ended, (uint)SurfaceDrawReason.WorldChanged, (uint)SurfaceDrawOutcome.Ended);
        _notFoundOnReplace = true;
        // another mod's override re-submits every draw: an ended one stays ended (never made again in the new world)
        using var o = Render.OverrideSurface((s, p) => p with { Priority = 9 });
        Assert.Equal(1, _created);
        Assert.Equal((SurfaceDrawState.Ended, SurfaceDrawReason.WorldChanged), (d.State, d.Reason));
        Assert.Equal(9, d.EffectivePass.Priority);
        // its own mod's Update makes it again (documented: call Update in the new world)
        _info = new() { Size = (uint)sizeof(RenderNative.SurfaceInfo), State = (uint)SurfaceDrawState.Live, WhyNot = (uint)SurfaceDrawOutcome.Waiting };
        Assert.Equal(SurfaceDrawReason.None, d.Update(Wall(texture), SurfacePass.Default));
        Assert.Equal((2, 0ul, 9), (_created, _last.Replaces, _last.Priority));
    }

    [Fact]
    public void AnOverrideChangeLeavesADrawWhoseTextureWasDisposedLive()
    {
        var texture = Render.CreateTexture(8, 8);
        using var d = Render.DrawSurface(Wall(texture), SurfacePass.Default);
        texture.Dispose();  // the draw stays live and shows nothing (NoTexture), as documented
        using var o = Render.OverrideSurface((s, p) => p with { Priority = 4 });
        Assert.Equal(SurfaceDrawState.Live, d.State);
        Assert.Equal((1, 0), (_created, _released));
        Assert.Equal(4, d.EffectivePass.Priority);
    }

    [Fact]
    public void HeldPartsExposeNoPublicApi()
    {
        // Q9 (second viewpoint), Q10 (per-instance model texture) and Q11's authored surface programs are held: no public
        // type or member promises them (a public API that can only refuse is permanent API debt)
        var exported = typeof(Render).Assembly.GetExportedTypes().Select(t => t.Name).ToHashSet();
        foreach (var held in new[] { "SurfaceShaderRef", "SceneView", "ModelTextureSlot" }) Assert.DoesNotContain(held, exported);
        Assert.Null(typeof(SurfacePass).GetProperty("Shader"));
        var render = typeof(Render).GetMembers().Select(m => m.Name).ToHashSet();
        foreach (var held in new[] { "SurfaceShaderCapability", "SurfaceShadersAvailable", "TextureSlots" }) Assert.DoesNotContain(held, render);
        var texture = typeof(RenderTexture).GetMembers().Select(m => m.Name).ToHashSet();
        foreach (var held in new[] { "RenderView", "StopView" }) Assert.DoesNotContain(held, texture);
    }

    [Fact]
    public void ValuesOutOfRangeAreRefusedBeforeTheNativeCall()
    {
        using var texture = Render.CreateTexture(8, 8);
        var ok = Wall(texture);
        var pass = SurfacePass.Default;
        Assert.Throws<ArgumentNullException>(() => Render.DrawSurface(null!, pass));
        Assert.Throws<ArgumentNullException>(() => Render.DrawSurface(ok, null!));
        Assert.Throws<ArgumentNullException>(() => Render.DrawSurface(ok with { Texture = null! }, pass));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok with { Right = Vector3.Zero }, pass));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok with { Up = new Vector3(3, 0, 0) }, pass));  // parallel
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok with { Up = new Vector3(float.NaN, 1, 0) }, pass));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok with { Width = 0 }, pass));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok with { Height = 70000 }, pass));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok with { Center = new WorldPosition(double.NaN, 0, 0) }, pass));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok with { Center = new WorldPosition(0, 2e9, 0) }, pass));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok, pass with { Depth = (WorldFaceDepth)7 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok, pass with { UvTransform = new Vector4(float.NaN, 1, 0, 0) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok, pass with { DepthBias = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(ok, pass with { DepthBiasPerMetre = 2 }));
        var gone = Render.CreateTexture(8, 8);
        gone.Dispose();
        Assert.Throws<ObjectDisposedException>(() => Render.DrawSurface(ok with { Texture = gone }, pass));
        Assert.Equal(0, _created);
    }

    [Fact]
    public void OverridesApplyInRegistrationOrderAndResubmitWithReplaces()
    {
        using var texture = Render.CreateTexture(8, 8);
        var pass = SurfacePass.Default;
        using var d = Render.DrawSurface(Wall(texture), pass);
        var seen = new List<string>();
        var red = Render.OverrideSurface((s, p) => { seen.Add($"red:{s.DisplayName}:{p.Priority}"); return p with { Tint = new Color(255, 0, 0) }; });
        Assert.Equal(2, _created);
        Assert.Equal([101ul], Replaced);
        Assert.Equal((1f, 0f, 0f), (_last.TintR, _last.TintG, _last.TintB));
        var up = Render.OverrideSurface((s, p) => { seen.Add($"up:{p.Tint.R}"); return p with { Priority = p.Priority + 5 }; });
        Assert.Equal(3, _created);
        Assert.Equal((1f, 5), (_last.TintR, _last.Priority));
        Assert.Equal(["red:wall:0", "red:wall:0", "up:255"], seen);  // red ran first both times, up saw red's tint
        Assert.Same(pass, d.Pass);
        Assert.Equal(5, d.EffectivePass.Priority);
        // a new draw gets both too
        using var d2 = Render.DrawSurface(Wall(texture, "second"), pass);
        Assert.Equal((1f, 5, 0ul), (_last.TintR, _last.Priority, _last.Replaces));
        red.Dispose();
        red.Dispose();
        Assert.Equal((1f, 5), (_last.TintG, _last.Priority));  // white again: red is gone, up stays
        up.Dispose();
        Assert.Equal(0, _last.Priority);
        Assert.Same(pass, d.EffectivePass);
        Assert.Equal(0, SceneSurfaces.OverrideCount);
    }

    [Fact]
    public void AFaultyOverrideIsSkippedAndTheOthersStillApply()
    {
        using var texture = Render.CreateTexture(8, 8);
        using var d = Render.DrawSurface(Wall(texture), SurfacePass.Default);
        using var throws = Render.OverrideSurface((s, p) => throw new InvalidOperationException("boom"));
        using var nulls = Render.OverrideSurface((s, p) => null!);
        using var wild = Render.OverrideSurface((s, p) => p with { DepthBias = -5 });
        using var good = Render.OverrideSurface((s, p) => p with { Priority = 9 });
        Assert.Equal(9, _last.Priority);
        Assert.Equal(0.02f, _last.DepthBias);
        Assert.Equal(SurfaceDrawState.Live, d.State);
    }

    [Fact]
    public void AnOverridesEditCannotDrawUpdateOrOverrideSurfaces()
    {
        using var texture = Render.CreateTexture(8, 8);
        using var d = Render.DrawSurface(Wall(texture), SurfacePass.Default);
        int refused = 0;
        void Refused(Action a)
        {
            try { a(); }
            catch (InvalidOperationException) { refused++; }
        }
        using var o = Render.OverrideSurface((s, p) =>
        {
            Refused(() => Render.DrawSurface(s, p).Dispose());
            Refused(() => Render.OverrideSurface((a, b) => b).Dispose());
            Refused(() => d.Update(s, p));
            return p;
        });
        Assert.Equal(3, refused);
        Assert.Equal(2, _created);  // the draw's own re-submission only
        Assert.Equal(1, SceneSurfaces.OverrideCount);
    }

    [Fact]
    public void ATextureThatNeverWorkedGivesAnUnavailableDraw()
    {
        _textureFails = 1;
        using var texture = Render.CreateTexture(8, 8);
        using var d = Render.DrawSurface(Wall(texture), SurfacePass.Default);
        Assert.Equal(SurfaceDrawState.Unavailable, d.State);
        Assert.Contains("render texture", d.Detail);
        Assert.Equal(0, _created);
    }

    [Fact]
    public void AnOlderKilnRenderGivesAnUnavailableDraw()
    {
        var h = &_table->Base.Base.Base.Base.Base.Base.Base.Header;
        (h->Size, h->Version) = (312, 9);  // v9 before 0.2.0-dev.33.3: no scene surfaces
        RenderNative.ResetForTests();
        Assert.False(RenderNative.HasSurfaces);
        using var texture = Render.CreateTexture(8, 8);
        using var d = Render.DrawSurface(Wall(texture, "probe"), SurfacePass.Default);
        Assert.Equal("probe", d.DisplayName);
        Assert.Equal(SurfaceDrawState.Unavailable, d.State);
        Assert.Equal(SurfaceDrawReason.NoBackend, d.Reason);
        Assert.Contains("older than 0.2.0-dev.33.3", d.Detail);
        Assert.Equal(SurfaceDrawReason.NoBackend, d.Update(Wall(texture), SurfacePass.Default));
        Assert.Equal(0, _created);
        Assert.Null(Render.SurfaceStats);
    }

    [Fact]
    public void EachKilnRenderTailDegradesOnItsOwn()
    {
        Assert.True(RenderNative.HasSurfaces);
        Assert.True(RenderNative.HasImageQuad);
        Assert.False(RenderNative.HasFaces);  // v7's members left null: faces are off, surfaces still work
        _table->SurfaceClear = null;  // a table missing one surface member has no surfaces
        RenderNative.ResetForTests();
        Assert.False(RenderNative.HasSurfaces);
        Assert.Null(RenderNative.TS);
        Assert.True(RenderNative.HasImageQuad);
    }

    [Fact]
    public void ModUnloadEndsItsDrawsAndRemovesItsOverrides()
    {
        using var texture = Render.CreateTexture(8, 8);
        using var other = Render.DrawSurface(Wall(texture, "other"), SurfacePass.Default);
        var mod = HostAccess.CreateContext(new ModInfo("scene-test", "Scene surface test", "1.0.0", Path.GetTempPath()), 655, Path.GetTempPath());
        var old = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            var d = Render.DrawSurface(Wall(texture), SurfacePass.Default);
            Assert.Equal(655ul, _owner);
            Render.OverrideSurface((s, p) => p with { Priority = 3 });
            Assert.Equal(3, other.EffectivePass.Priority);
            mod.Retire();
            Assert.Equal(SurfaceDrawState.Ended, d.State);
            Assert.Equal(0, SceneSurfaces.OverrideCount);
            Assert.Equal(0, other.EffectivePass.Priority);  // the other mod's surface is re-submitted without it
            Assert.Equal(0, _last.Priority);
            Assert.Throws<InvalidOperationException>(() => Render.DrawSurface(Wall(texture), SurfacePass.Default));
            Assert.Throws<InvalidOperationException>(() => Render.OverrideSurface((s, p) => p));
        }
        finally { HostAccess.Current = old; mod.Retire(); }
    }

    [Fact]
    public void DisplayNamesAreNeverNullOrEmpty()
    {
        using var texture = Render.CreateTexture(8, 8);
        Assert.Equal("Scene surface", Wall(texture, null!).DisplayName);
        Assert.Equal("Scene surface", (Wall(texture) with { DisplayName = " " }).DisplayName);
        Assert.Equal("Surface pass", new SurfacePass(Color.White, WorldFaceDepth.Plain, Vector4.One, null!).DisplayName);
        Assert.Equal("Surface pass", SurfacePass.Default.DisplayName);
        foreach (var v in Enum.GetValues<SurfaceDrawState>().Append((SurfaceDrawState)9)) Assert.False(string.IsNullOrEmpty(v.DisplayName()));
        foreach (var v in Enum.GetValues<SurfaceDrawReason>().Append((SurfaceDrawReason)99)) Assert.False(string.IsNullOrEmpty(v.DisplayName()));
        foreach (var v in Enum.GetValues<SurfaceDrawOutcome>().Append((SurfaceDrawOutcome)99)) Assert.False(string.IsNullOrEmpty(v.DisplayName()));
        Assert.Equal("Out of view", SurfaceDrawOutcome.OutOfView.DisplayName());
    }
}
