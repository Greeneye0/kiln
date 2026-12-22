// SPDX-License-Identifier: MIT
// kiln.render v7 in C# (0.2.0-dev.32.16): WorldFaceBatch over a fake kiln.render table, the ABI's layouts, the options'
// ranges, WorldFace.CellSide's orientation, rings (0.2.0-dev.33.27), the owner's unload, an older kiln.render and each tail degrading on its own.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace WorldFacesTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class WorldFacesTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private static RenderNative.TableV7* _table;
    private static int _created, _released, _sets, _lastCount;
    private static ulong _owner;
    private static int _setResult, _createResult;
    private static RenderNative.FaceBatch _lastBatch;
    private static RenderNative.FaceInfo _info;
    private static WorldFace _firstFace;

    public WorldFacesTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        _table = (RenderNative.TableV7*)NativeMemory.AllocZeroed((nuint)sizeof(RenderNative.TableV7));
        var t = &_table->Base.Base.Base.Base.Base;
        t->Header = new() { Size = (uint)sizeof(RenderNative.TableV7), Version = 7 };
        t->GetStatus = &Status;
        _table->FacesCreate = &Create;
        _table->FacesSet = &Set;
        _table->FacesOptions = &Options;
        _table->FacesInfo = &Info;
        _table->FacesRelease = &Release;
        _table->FacesClear = &Clear;
        _table->GetFacesStatus = &FacesStatus;
        FakeUi.FakeUiTable.Other[RenderNative.Service] = (nint)_table;
        (_created, _released, _sets, _lastCount, _owner, _setResult, _createResult) = (0, 0, 0, 0, 0, 0, 0);
        _lastBatch = default;
        _firstFace = default;
        _info = new() { Size = (uint)sizeof(RenderNative.FaceInfo), State = (uint)WorldFaceBatchState.Live, WhyNot = (uint)WorldFaceShown.Waiting };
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
    private static int Create(ulong owner, RenderNative.FaceBatch* b, WorldFace* faces, uint count, ulong* handle)
    {
        _created++;
        _owner = owner;
        _lastBatch = *b;
        _lastCount = (int)count;
        if (count > 0) _firstFace = faces[0];
        _info.Faces = count;
        if (_createResult != 0) return _createResult;
        *handle = 51;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Set(ulong h, WorldFace* faces, uint count)
    {
        _sets++;
        if (_setResult != 0)
        {
            _info.Refusal = (uint)WorldFaceBatchReason.FaceLimit;
            return _setResult;
        }
        _lastCount = (int)count;
        _info.Faces = count;
        _info.Refusal = 0;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Options(ulong h, RenderNative.FaceBatch* b) { _lastBatch = *b; return _info.State == 0 ? 0 : 3; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(ulong h, RenderNative.FaceInfo* i) { *i = _info; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong h)
    {
        _released++;
        _info.State = (uint)WorldFaceBatchState.Ended;
        _info.Reason = (uint)WorldFaceBatchReason.Released;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clear(ulong owner) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FacesStatus(RenderNative.FacesStatus* s)
    {
        s->Available = 1;
        s->Batches = 2;
        s->Faces = 40;
        s->Budget = 131072;
        s->DepthFrames = 7;
        s->DepthDetail[0] = (byte)'x';
        return 0;
    }

    [Fact]
    public void AbiLayoutsMatchTheNativeContract()
    {
        Assert.Equal(40, sizeof(WorldFace));
        Assert.Equal(64, sizeof(RenderNative.FaceBatch));
        Assert.Equal(8, Marshal.OffsetOf<RenderNative.FaceBatch>(nameof(RenderNative.FaceBatch.X)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<RenderNative.FaceBatch>(nameof(RenderNative.FaceBatch.DepthMode)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<RenderNative.FaceBatch>(nameof(RenderNative.FaceBatch.Priority)).ToInt32());
        Assert.Equal(176, sizeof(RenderNative.FaceInfo));
        Assert.Equal(40, Marshal.OffsetOf<RenderNative.FaceInfo>(nameof(RenderNative.FaceInfo.Frame)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<RenderNative.FaceInfo>(nameof(RenderNative.FaceInfo.Detail)).ToInt32());
        Assert.Equal(312, sizeof(RenderNative.FacesStatus));
        Assert.Equal(40, Marshal.OffsetOf<RenderNative.FacesStatus>(nameof(RenderNative.FacesStatus.DepthFrames)).ToInt32());
        Assert.Equal(56, Marshal.OffsetOf<RenderNative.FacesStatus>(nameof(RenderNative.FacesStatus.Detail)).ToInt32());
        Assert.Equal(184, Marshal.OffsetOf<RenderNative.FacesStatus>(nameof(RenderNative.FacesStatus.DepthDetail)).ToInt32());
        Assert.Equal(304, sizeof(RenderNative.TableV7));
        Assert.Equal(248, Marshal.OffsetOf<RenderNative.TableV7>(nameof(RenderNative.TableV7.FacesCreate)).ToInt32());
        Assert.Equal(296, Marshal.OffsetOf<RenderNative.TableV7>(nameof(RenderNative.TableV7.GetFacesStatus)).ToInt32());
        // the colour as 0xRRGGBBAA in the face's last four bytes
        var f = new WorldFace(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, new Color(0x11, 0x22, 0x33, 0x44));
        Assert.Equal(0x11223344u, *(uint*)((byte*)&f + 36));
        Assert.Equal(new Color(0x11, 0x22, 0x33, 0x44), f.Color);
    }

    [Fact]
    public void CreateSetOptionsAndDispose()
    {
        var faces = new[] { WorldFace.CellSide(Vector3.Zero, 0.5f, WorldCellSide.Up, new Color(255, 0, 0, 128)) };
        var options = new WorldFaceOptions { Origin = new WorldPosition(10, 20, 30), Depth = WorldFaceDepth.TestedOrPlain,
            OccludedAlpha = 0.25f, CullBackFaces = true, Priority = 3 };
        var b = Render.CreateFaces(faces, options);
        Assert.Equal("World faces", b.DisplayName);
        Assert.Equal(1, _created);
        Assert.Equal(1, _lastCount);
        Assert.Equal(faces[0], _firstFace);
        Assert.Equal(64u, _lastBatch.Size);
        Assert.Equal((10.0, 20.0, 30.0), (_lastBatch.X, _lastBatch.Y, _lastBatch.Z));
        Assert.Equal((uint)WorldFaceDepth.TestedOrPlain, _lastBatch.DepthMode);
        Assert.Equal(RenderNative.FacesCullBack, _lastBatch.Flags);
        Assert.Equal((0.25f, 0.02f, 0.001f, 3), (_lastBatch.OccludedAlpha, _lastBatch.DepthBias, _lastBatch.DepthBiasRel, _lastBatch.Priority));
        Assert.Equal(WorldFaceBatchState.Live, b.State);
        Assert.Equal(WorldFaceShown.Waiting, b.Shown);
        Assert.Equal(1, b.FaceCount);
        Assert.Same(options, b.Options);

        Assert.Equal(WorldFaceBatchReason.None, b.SetFaces(new WorldFace[3]));
        Assert.Equal(3, _lastCount);
        Assert.Equal(WorldFaceBatchReason.None, b.SetFaces(ReadOnlySpan<WorldFace>.Empty));
        Assert.Equal(0, _lastCount);
        _setResult = 3;
        Assert.Equal(WorldFaceBatchReason.FaceLimit, b.SetFaces(new WorldFace[2]));
        Assert.Equal(WorldFaceBatchReason.FaceLimit, b.LastRefusal);
        _setResult = 1;
        Assert.Throws<ArgumentException>(() => b.SetFaces(new WorldFace[1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => b.SetFaces(new WorldFace[Render.MaxFacesPerBatch + 1]));

        var hidden = options with { Hidden = true, Origin = new WorldPosition(1, 2, 3) };
        Assert.Equal(WorldFaceBatchReason.None, b.SetOptions(hidden));
        Assert.Equal(RenderNative.FacesHidden | RenderNative.FacesCullBack, _lastBatch.Flags);
        Assert.Same(hidden, b.Options);
        Assert.Throws<ArgumentOutOfRangeException>(() => b.SetOptions(options with { OccludedAlpha = 2 }));
        Assert.Throws<ArgumentNullException>(() => b.SetOptions(null!));

        b.Dispose();
        b.Dispose();
        Assert.Equal(1, _released);
        Assert.Equal(WorldFaceBatchState.Ended, b.State);
        Assert.Equal(WorldFaceShown.Ended, b.Shown);
        Assert.Equal(0, b.FaceCount);
        Assert.Throws<ObjectDisposedException>(() => b.SetFaces(faces));
        Assert.Throws<ObjectDisposedException>(() => b.SetOptions(options));

        var stats = Render.FaceStats;
        Assert.NotNull(stats);
        Assert.Equal(new WorldFaceStats(true, false, false, 2, 40, 0, 131072, 0, 0, 7, 0, "", "x"), stats);
    }

    [Fact]
    public void OptionsOutOfRangeAreRefusedBeforeTheNativeCall()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.CreateFaces([], new WorldFaceOptions { DepthBias = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.CreateFaces([], new WorldFaceOptions { DepthBiasPerMetre = float.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.CreateFaces([], new WorldFaceOptions { Origin = new WorldPosition(2e9, 0, 0) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.CreateFaces([], new WorldFaceOptions { Depth = (WorldFaceDepth)7 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.CreateFaces(new WorldFace[Render.MaxFacesPerBatch + 1]));
        Assert.Equal(0, _created);
        using var b = Render.CreateFaces([], null, "named");
        Assert.Equal("named", b.DisplayName);
        Assert.Equal(WorldFaceDepth.Tested, b.Options.Depth);
        Assert.Equal(0u, _lastBatch.Flags);
    }

    [Theory]
    [InlineData(WorldCellSide.West, -1, 0, 0)]
    [InlineData(WorldCellSide.East, 1, 0, 0)]
    [InlineData(WorldCellSide.Down, 0, -1, 0)]
    [InlineData(WorldCellSide.Up, 0, 1, 0)]
    [InlineData(WorldCellSide.South, 0, 0, -1)]
    [InlineData(WorldCellSide.North, 0, 0, 1)]
    public void CellSidesFaceOutOfTheCellAndLieOnIt(WorldCellSide side, float nx, float ny, float nz)
    {
        var min = new Vector3(2, 3, 4);
        const float size = 0.5f;
        var f = WorldFace.CellSide(min, size, side, Color.White);
        var n = Vector3.Normalize(Vector3.Cross(f.EdgeU, f.EdgeV));
        Assert.Equal(new Vector3(nx, ny, nz), n);
        Assert.Equal(size, f.EdgeU.Length(), 1e-6f);
        Assert.Equal(size, f.EdgeV.Length(), 1e-6f);
        // every corner on the cube's side: the side's axis at min or min + size, the others inside
        var centre = f.Corner + (f.EdgeU + f.EdgeV) / 2;
        var expect = min + new Vector3(size / 2) + new Vector3(nx, ny, nz) * (size / 2);
        Assert.Equal(expect, centre);
        Assert.Throws<ArgumentOutOfRangeException>(() => WorldFace.CellSide(min, 0, side, Color.White));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorldFace.CellSide(min, 1, (WorldCellSide)9, Color.White));
    }

    [Fact]
    public void AnOlderKilnRenderGivesAnUnavailableBatchAndRow()
    {
        var h = &_table->Base.Base.Base.Base.Base.Header;
        (h->Size, h->Version) = (248, 6);  // v6: no world faces
        RenderNative.ResetForTests();
        UiCaps.Rows.Ensure();
        using var b = Render.CreateFaces([WorldFace.CellSide(Vector3.Zero, 1, WorldCellSide.Up, Color.White)], displayName: "probe");
        Assert.Equal("probe", b.DisplayName);
        Assert.Equal(WorldFaceBatchState.Unavailable, b.State);
        Assert.Equal(WorldFaceBatchReason.NoBackend, b.Reason);
        Assert.Contains("older than 0.2.0-dev.32.16", b.Detail);
        Assert.Equal(WorldFaceBatchReason.NoBackend, b.SetFaces([]));
        Assert.Equal(0, _created);
        Assert.Null(Render.FaceStats);
        var (ok, reason, _) = UiCaps.WorldFacesState();
        Assert.False(ok);
        Assert.Equal(CapabilityReason.ServiceOlder, reason);
    }

    [Fact]
    public void EachKilnRenderTailDegradesOnItsOwn()
    {
        Assert.True(RenderNative.HasFaces);
        Assert.False(RenderNative.HasImageQuad);  // v6's members left null: textures are off, faces still work
        _table->FacesClear = null;  // a v7 table missing one member is no face table
        RenderNative.ResetForTests();
        Assert.False(RenderNative.HasFaces);
        Assert.Null(RenderNative.T7);
    }

    // ---- rings on the scene (0.2.0-dev.33.27): WorldRingBatch over the same table ----

    [Fact]
    public void ARingTakesAFacesPlace()
    {
        Assert.Equal(40, sizeof(WorldRing));
        var r = new WorldRing(new Vector3(1, 2, 3), 4, new Color(0x11, 0x22, 0x33, 0x44), 5, 0.5f);
        var f = (float*)&r;
        Assert.Equal((1f, 2f, 3f, 4f, 5f, 0.5f), (f[0], f[1], f[2], f[3], f[4], f[5]));
        Assert.Equal((0u, 0u, 0u, 0x11223344u), (((uint*)&r)[6], ((uint*)&r)[7], ((uint*)&r)[8], ((uint*)&r)[9]));
        Assert.Equal((new Vector3(1, 2, 3), 4f, 5f, 0.5f, new Color(0x11, 0x22, 0x33, 0x44)), (r.Center, r.Radius, r.Width, r.Fill, r.Color));
        Assert.Equal((2f, 0f), (new WorldRing(default, 1, Color.White).Width, new WorldRing(default, 1, Color.White).Fill));
        Assert.True(r == new WorldRing(new Vector3(1, 2, 3), 4, new Color(0x11, 0x22, 0x33, 0x44), 5, 0.5f));
        Assert.True(r != new WorldRing(new Vector3(1, 2, 3), 4, new Color(0x11, 0x22, 0x33, 0x44), 5, 0.6f));
    }

    [Fact]
    public void RingsCreateReadBackAndDispose()
    {
        var rings = new[] { new WorldRing(new Vector3(1, 0, 0), 3, Color.White), new WorldRing(default, 2, Color.White, 1, 0.2f) };
        var options = new WorldRingOptions { Origin = new WorldPosition(10, 20, 30), Priority = 7 };
        var b = Render.CreateRings(rings, options);
        Assert.Equal("World rings", b.DisplayName);
        Assert.Equal((1, 2), (_created, _lastCount));
        Assert.Equal(rings[0], Unsafe.As<WorldFace, WorldRing>(ref _firstFace));
        Assert.Equal(RenderNative.FacesRings, _lastBatch.Flags);
        Assert.Equal(((uint)WorldFaceDepth.Tested, 0f, 0f, 0f, 7), (_lastBatch.DepthMode, _lastBatch.OccludedAlpha, _lastBatch.DepthBias,
            _lastBatch.DepthBiasRel, _lastBatch.Priority));  // the native side refuses anything else for rings
        Assert.Equal((10.0, 20.0, 30.0), (_lastBatch.X, _lastBatch.Y, _lastBatch.Z));
        Assert.Same(options, b.Options);
        Assert.Equal(rings, b.Rings);
        rings[0] = default;
        Assert.Equal(3, b.Rings[0].Radius);  // a copy

        var one = new[] { new WorldRing(default, 9, Color.White) };
        Assert.Equal(WorldFaceBatchReason.None, b.SetRings(one));
        Assert.Equal(one, b.Rings);
        _setResult = 3;
        Assert.Equal(WorldFaceBatchReason.FaceLimit, b.SetRings(new[] { new WorldRing(default, 1, Color.White) }));
        Assert.Equal(WorldFaceBatchReason.FaceLimit, b.LastRefusal);
        Assert.Equal(one, b.Rings);  // the refused set is not what the batch holds

        var hidden = options with { Hidden = true };
        Assert.Equal(WorldFaceBatchReason.None, b.SetOptions(hidden));
        Assert.Equal(RenderNative.FacesHidden | RenderNative.FacesRings, _lastBatch.Flags);
        Assert.Same(hidden, b.Options);
        Assert.Throws<ArgumentNullException>(() => b.SetOptions(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => b.SetOptions(new WorldRingOptions { Origin = new WorldPosition(2e9, 0, 0) }));
        Assert.Same(hidden, b.Options);

        b.Dispose();
        b.Dispose();
        Assert.Equal((1, WorldFaceBatchState.Ended, WorldFaceBatchReason.Released), (_released, b.State, b.Reason));
        Assert.Equal(one, b.Rings);
        Assert.Throws<ObjectDisposedException>(() => b.SetRings(one));
        Assert.Throws<ObjectDisposedException>(() => b.SetOptions(options));
    }

    [Fact]
    public void ARingBatchSaysWhetherItCanDraw()
    {
        using var b = Render.CreateRings([new WorldRing(default, 1, Color.White)], displayName: "brush");
        Assert.Equal("brush", b.DisplayName);
        Assert.False(b.CanDraw);  // no frame yet
        foreach (var (shown, can) in new[] { (WorldFaceShown.All, true), (WorldFaceShown.Budget, true), (WorldFaceShown.Hidden, true),
                     (WorldFaceShown.Empty, true), (WorldFaceShown.OutOfView, true), (WorldFaceShown.NoDepth, false),
                     (WorldFaceShown.NoCamera, false), (WorldFaceShown.Gpu, false), (WorldFaceShown.Waiting, false) })
        {
            _info.WhyNot = (uint)shown;
            Assert.Equal((shown, can), (b.Shown, b.CanDraw));
        }
        fixed (byte* d = _info.Detail) "no scene depth"u8.CopyTo(new Span<byte>(d, 128));
        Assert.Equal("no scene depth", b.Detail);  // a live batch's reason comes through
        _info.WhyNot = (uint)WorldFaceShown.All;
        _info.State = (uint)WorldFaceBatchState.Ended;
        Assert.False(b.CanDraw);
    }

    [Fact]
    public void RingsOutOfRangeAreRefusedBeforeTheNativeCall()
    {
        WorldRing[] bad =
        [
            default,  // radius 0
            new(new Vector3(float.NaN, 0, 0), 1, Color.White), new(new Vector3(0, 70000, 0), 1, Color.White), new(default, -1, Color.White),
            new(default, float.PositiveInfinity, Color.White), new(default, 1, Color.White, -1), new(default, 1, Color.White, 257),
            new(default, 1, Color.White, float.NaN), new(default, 1, Color.White, 2, 1.1f), new(default, 1, Color.White, 2, float.NaN),
        ];
        using var b = Render.CreateRings([]);
        foreach (var r in bad)
        {
            Assert.Throws<ArgumentException>(() => Render.CreateRings([r]));
            Assert.Throws<ArgumentException>(() => b.SetRings([r]));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => b.SetRings(new WorldRing[Render.MaxFacesPerBatch + 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render.CreateRings([], new WorldRingOptions { Origin = new WorldPosition(double.NaN, 0, 0) }));
        Assert.Equal((1, 0), (_created, _sets));
    }

    [Fact]
    public void AKilnRenderWithoutRingsGivesAnUnavailableBatch()
    {
        _createResult = 1;  // an older kiln.render refuses the flag
        using var b = Render.CreateRings([new WorldRing(default, 1, Color.White)]);
        Assert.Equal((WorldFaceBatchState.Unavailable, WorldFaceBatchReason.NoBackend, false), (b.State, b.Reason, b.CanDraw));
        Assert.Contains("no rings", b.Detail);
        Assert.Single(b.Rings);
        Assert.Throws<ArgumentException>(() => Render.CreateFaces([]));  // for faces the same answer is a bad face
    }

    [Fact]
    public void ModUnloadEndsItsRings()
    {
        var mod = HostAccess.CreateContext(new ModInfo("rings-test", "World rings test", "1.0.0", Path.GetTempPath()), 655, Path.GetTempPath());
        var old = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            var b = Render.CreateRings([new WorldRing(default, 1, Color.White)]);
            Assert.Equal(655ul, _owner);
            mod.Retire();
            Assert.Equal((1, WorldFaceBatchState.Ended), (_released, b.State));
        }
        finally { HostAccess.Current = old; mod.Retire(); }
    }

    // 1.0: a call with no mod on the thread (a mod's own thread, a timer, the rest of an await) is the mod's whose code
    // started it. Its rings end with it, and the same thread's call after the unload makes nothing.
    [Fact]
    public void RingsFromAModsOwnThreadAreItsAndEndWithIt()
    {
        var mod = HostAccess.CreateContext(new ModInfo("rings-thread", "World rings thread", "1.0.0", Path.GetTempPath()), 656, Path.GetTempPath());
        ((FakeUi.FakeUiTable.Backend)Backend.Current).TickThreadId = Environment.CurrentManagedThreadId;  // a worker is not the tick
        WorldRingBatch FromItsThread()
        {
            WorldRingBatch? made = null;
            Exception? error = null;
            var flow = ModAttribution.Enter(mod);
            try
            {
                var worker = new Thread(() =>
                {
                    try { made = Render.CreateRings([new WorldRing(default, 1, Color.White)]); }
                    catch (Exception e) { error = e; }
                }) { IsBackground = true };
                worker.Start();
                Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
            }
            finally { ModAttribution.Restore(flow); }
            Assert.Null(error);
            return made!;
        }
        try
        {
            var live = FromItsThread();
            Assert.Equal((1, 656ul, WorldFaceBatchState.Live), (_created, _owner, live.State));
            mod.Retire();
            Assert.Equal((1, WorldFaceBatchState.Ended), (_released, live.State));

            var late = FromItsThread();
            Assert.Equal((WorldFaceBatchState.Ended, WorldFaceBatchReason.OwnerUnloaded, false), (late.State, late.Reason, late.CanDraw));
            Assert.Equal((1, 1), (_created, _released));  // nothing reached kiln.render
        }
        finally { mod.Retire(); ModAttribution.ForgetLogged(); }
    }

    [Fact]
    public void ModUnloadDisposesItsBatchesAndLateCreationCannotLeak()
    {
        var mod = HostAccess.CreateContext(new ModInfo("faces-test", "World faces test", "1.0.0", Path.GetTempPath()), 654, Path.GetTempPath());
        var old = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            var b = Render.CreateFaces([]);
            Assert.Equal(654ul, _owner);
            mod.Retire();
            Assert.Equal(1, _released);
            Assert.Equal(WorldFaceBatchState.Ended, b.State);
            Assert.Throws<InvalidOperationException>(() => Render.CreateFaces([]));
            Assert.Equal(1, _created);
        }
        finally { HostAccess.Current = old; mod.Retire(); }
    }
}
