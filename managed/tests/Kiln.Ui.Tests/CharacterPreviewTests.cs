// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace CharacterPreviewTestSuite;

[Collection(FakeUi.UiSerial.Name)]
public sealed unsafe class CharacterPreviewTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private static PreviewNative.TableV2* _table;
    private static RenderNative.Table* _render;
    private static int _created, _released, _rotations, _rotationRc;
    private static float _lastRotation;
    private static ulong _owner, _rotationHandle, _uiImage, _renderImage;
    private static bool _installed;
    private static string _statusDetail = "";
    private static PreviewNative.Info _info;

    public CharacterPreviewTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        _table = (PreviewNative.TableV2*)NativeMemory.AllocZeroed((nuint)sizeof(PreviewNative.TableV2));
        *_table = new()
        {
            Base = new()
            {
                Header = new() { Size = (uint)sizeof(PreviewNative.TableV2), Version = 2 },
                Create = &Create, Resize = &Resize, GetInfo = &Info, Release = &Release, Image = &Image, GetStatus = &Status,
            },
            SetRotation = &SetRotation,
        };
        _render = (RenderNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(RenderNative.Table));
        _render->Header = new() { Size = (uint)sizeof(RenderNative.Table), Version = 1 };
        _render->Image = &RenderImage;
        _render->GetStatus = &RenderStatus;
        FakeUi.FakeUiTable.Other[PreviewNative.Service] = (nint)_table;
        FakeUi.FakeUiTable.Other[RenderNative.Service] = (nint)_render;
        FakeUi.FakeUiTable.Table->Base.Base.Base.Image = &UiImage;
        (_created, _released, _rotations, _rotationRc, _lastRotation, _owner, _rotationHandle, _uiImage, _renderImage, _installed, _statusDetail) =
            (0, 0, 0, 0, 0f, 0, 0, 0, 0, false, "");
        _info = new() { Size = (uint)sizeof(PreviewNative.Info), State = (uint)UiCharacterPreviewState.Unavailable,
            Session = 19, Frame = 23, Reason = 1 };
        UiNative.ResetForTests(); PreviewNative.ResetForTests(); RenderNative.ResetForTests();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests(); PreviewNative.ResetForTests(); RenderNative.ResetForTests();
        FakeUi.FakeUiTable.Other.Remove(PreviewNative.Service);
        FakeUi.FakeUiTable.Other.Remove(RenderNative.Service);
        FakeUi.FakeUiTable.Free();
        NativeMemory.Free(_table); NativeMemory.Free(_render);
        _table = null; _render = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Create(ulong owner, uint width, uint height, ulong* h)
    { _created++; _owner = owner; _info.Width = width; _info.Height = height; *h = 17; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Resize(ulong h, uint width, uint height) { _info.Width = width; _info.Height = height; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(ulong h, PreviewNative.Info* i) { *i = _info; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong h) { _released++; _info.State = (uint)UiCharacterPreviewState.Ended; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Image(ulong h, ulong* image)
    { *image = _info.State is (uint)UiCharacterPreviewState.Ended or (uint)UiCharacterPreviewState.Failed ? 0ul : 91ul; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(PreviewNative.Status* s)
    {
        s->Installed = _installed ? 1u : 0;
        var bytes = System.Text.Encoding.UTF8.GetBytes(_statusDetail);
        for (var n = 0; n != Math.Min(bytes.Length, 127); ++n) s->Detail[n] = bytes[n];
        s->Detail[Math.Min(bytes.Length, 127)] = 0;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetRotation(ulong h, float radians)
    { _rotations++; _rotationHandle = h; _lastRotation = radians; return _rotationRc; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void UiImage(ulong h, float width, float height) { _uiImage = h; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RenderImage(ulong h, float x0, float y0, float x1, float y1, float u0, float v0, float u1, float v1, uint tint)
    { _renderImage = h; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RenderStatus(RenderNative.Status* status) { status->Camera = 1; return 0; }

    [Fact]
    public void AbiLayoutsMatchTheNativeContract()
    {
        Assert.Equal(168, sizeof(PreviewNative.Info));
        Assert.Equal(140, sizeof(PreviewNative.Status));
        Assert.Equal(56, sizeof(PreviewNative.Table));
        Assert.Equal(48, Marshal.OffsetOf<PreviewNative.Table>(nameof(PreviewNative.Table.GetStatus)).ToInt32());
        Assert.Equal(64, sizeof(PreviewNative.TableV2));
        Assert.Equal(56, Marshal.OffsetOf<PreviewNative.TableV2>(nameof(PreviewNative.TableV2.SetRotation)).ToInt32());
    }

    [Fact]
    public void CreateReadsStateAndResizeAndDisposeAreIdempotent()
    {
        var p = Ui.CreateCharacterPreview(200, 300);
        Assert.Equal(1, _created);
        Assert.Equal(UiCharacterPreviewState.Unavailable, p.State);
        Assert.Equal(1u, p.Reason);
        Assert.Equal((200, 300), (p.Width, p.Height));
        Assert.Equal(19ul, p.Session); Assert.Equal(23ul, p.Frame);
        p.Resize(400, 500);
        Assert.Equal((400, 500), (p.Width, p.Height));
        p.Dispose(); p.Dispose();
        Assert.Equal(1, _released);
        Assert.Equal(UiCharacterPreviewState.Ended, p.State);
        Assert.Throws<ObjectDisposedException>(() => p.Resize(20, 30));
    }

    [Theory]
    [InlineData(0, 1)] [InlineData(1, -1)] [InlineData(4097, 1)] [InlineData(1, 4097)]
    public void DimensionsAreCheckedBeforeNativeCalls(int w, int h)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.CreateCharacterPreview(w, h));
        Assert.Equal(0, _created);
        using var p = Ui.CreateCharacterPreview(1, 4096);
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Resize(w, h));
    }

    [Fact]
    public void CapabilityRequiresACompleteServiceAndAnInstalledBackend()
    {
        Assert.False(PreviewNative.BackendInstalled);
        UiCaps.Rows.Refresh();
        Assert.False(Capabilities.Is(Ui.CharacterPreviewCapability));
        _installed = true;
        Assert.True(PreviewNative.BackendInstalled);
        UiCaps.Rows.Refresh();
        Assert.True(Capabilities.Is(Ui.CharacterPreviewCapability));
        _table->Base.GetStatus = null;
        Assert.False(PreviewNative.BackendInstalled);
        _table->Base.Header.Size = 8;
        Assert.False(PreviewNative.BackendInstalled);
        FakeUi.FakeUiTable.Other.Remove(PreviewNative.Service);
        PreviewNative.ResetForTests();
        Assert.False(PreviewNative.BackendInstalled);
        using var p = Ui.CreateCharacterPreview(10, 20);
        Assert.Equal(UiCharacterPreviewState.Unavailable, p.State);
        Assert.NotEmpty(p.Detail);
        Assert.Equal(0, _created);
    }

    // kiln#167 step 3: the backend is in (status.installed) but faulted this session: its detail says so, and Kiln.Ui's row
    // is unavailable with it (kiln-ui's own native row says the same; the worst report is the one shown).
    [Fact]
    public void CapabilityIsUnavailableWithTheBackendsFaultDetail()
    {
        _installed = true;
        UiCaps.Rows.Refresh();
        Assert.True(Capabilities.Is(Ui.CharacterPreviewCapability));
        _statusDetail = "the character preview backend faulted in recording a preview frame and is off for this session";
        UiCaps.Rows.Refresh();
        Assert.False(Capabilities.Is(Ui.CharacterPreviewCapability));
        Assert.Equal(CapabilityReason.Faulted, Capabilities.Get(Ui.CharacterPreviewCapability).Reason);
        Assert.Contains("faulted in recording", Capabilities.Why(Ui.CharacterPreviewCapability));
        _installed = false;
        _statusDetail = "the character preview backend is not in this build yet";
        UiCaps.Rows.Refresh();
        Assert.Equal(CapabilityReason.ServiceMissing, Capabilities.Get(Ui.CharacterPreviewCapability).Reason);
        Assert.Contains("not in this build", Capabilities.Why(Ui.CharacterPreviewCapability));
    }

    // kiln#167 step 3: a preview with nothing published yet (WAITING) is drawn through its kiln.ui image like any other; the
    // native draw samples nothing until a target is published, so both overloads only pass the image, never throw, and
    // never ask the backend to render.
    [Theory]
    [InlineData(UiCharacterPreviewState.Waiting)] [InlineData(UiCharacterPreviewState.Ready)]
    public void DrawWithOrWithoutAPublishedTargetOnlyPassesTheImage(UiCharacterPreviewState state)
    {
        _installed = true;
        using var p = Ui.CreateCharacterPreview(64, 32);
        _info.State = (uint)state;
        _info.Reason = 0;
        Assert.Equal(state, p.State);
        var ui = new UiDraw { Frame = new UiNative.Frame { DpiScale = 2 } };
        ui.CharacterPreview(p);
        var render = new RenderDraw(); render.Begin();
        render.CharacterPreview(p, 0, 0, 64, 32);
        render.End();
        Assert.Equal(91ul, _uiImage); Assert.Equal(91ul, _renderImage);
        Assert.Equal(1, _created);
        Assert.Equal(0, _released);
    }

    [Fact]
    public void BothDrawOverloadsUseTheUiImageNotThePreviewHandle()
    {
        using var p = Ui.CreateCharacterPreview(20, 30);
        var ui = new UiDraw { Frame = new UiNative.Frame { DpiScale = 1 } };
        ui.CharacterPreview(p, 40, 50);
        var render = new RenderDraw(); render.Begin();
        render.CharacterPreview(p, 1, 2, 41, 52);
        Assert.Equal(91ul, _uiImage); Assert.Equal(91ul, _renderImage);
        (_uiImage, _renderImage) = (0, 0);
        p.Dispose();
        ui.CharacterPreview(p); render.CharacterPreview(p, 1, 2, 3, 4); render.End();
        Assert.Equal(0ul, _uiImage); Assert.Equal(0ul, _renderImage);
    }

    [Fact]
    public void NativeSessionEndStopsDrawingAndCannotResizeOrRebind()
    {
        using var p = Ui.CreateCharacterPreview(20, 30);
        _info.State = (uint)UiCharacterPreviewState.Ended;
        _info.Reason = 3;
        Assert.Equal(UiCharacterPreviewState.Ended, p.State);
        Assert.Equal(19ul, p.Session);
        Assert.Equal(3u, p.Reason);
        Assert.Equal(0ul, p.ImageHandle);
        Assert.Throws<InvalidOperationException>(() => p.Resize(30, 40));
    }

    [Fact]
    public void CreationRacingUnloadAlwaysReleasesTheAllocatedNativeHandle()
    {
        for (var i = 0; i != 30; ++i)
        {
            var mod = HostAccess.CreateContext(new ModInfo("preview-race-" + i, "Preview race", "1.0.0", Path.GetTempPath()),
                (ulong)(200 + i), Path.GetTempPath());
            var t = PreviewNative.T;
            var p = new UiCharacterPreview(t, 17, 20, 30, mod);
            Parallel.Invoke(() =>
            {
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = mod;
                try { UiEngine.TrackPreview(p); }
                catch (InvalidOperationException) { }
                finally { ModContext.CurrentMod = outer; }
            }, mod.Retire);
            Assert.True(p.Disposed);
            Assert.Equal(UiCharacterPreviewState.Ended, p.State);
        }
        Assert.Equal(30, _released);
    }

    [Fact]
    public void ModUnloadDisposesItsPreviewsAndLateCreationCannotLeak()
    {
        var mod = HostAccess.CreateContext(new ModInfo("preview-test", "Preview test", "1.0.0", Path.GetTempPath()), 123, Path.GetTempPath());
        var old = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            var p = Ui.CreateCharacterPreview(10, 20);
            Assert.Equal(123ul, _owner);
            mod.Retire();
            Assert.Equal(1, _released);
            Assert.Equal(UiCharacterPreviewState.Ended, p.State);
            Assert.Throws<InvalidOperationException>(() => Ui.CreateCharacterPreview(10, 20));
            Assert.Equal(1, _created);
        }
        finally { HostAccess.Current = old; mod.Retire(); }
    }

    [Fact]
    public void RotationRoundTripsAndUpdatesNative()
    {
        _installed = true;
        _info.State = (uint)UiCharacterPreviewState.Waiting;
        _info.Reason = 0;
        using var p = Ui.CreateCharacterPreview(200, 300);
        Assert.Equal(0f, p.Rotation);
        Assert.Equal(0, _rotations);

        p.Rotation = 0.25f;
        Assert.Equal(0.25f, p.Rotation);
        Assert.Equal(1, _rotations);
        Assert.Equal(0.25f, _lastRotation);
        Assert.Equal(UiCharacterPreviewState.Waiting, p.State);

        _info.State = (uint)UiCharacterPreviewState.Ready;
        foreach (var radians in new[] { 1.25f, -0.75f, 0f, -0f, 7.5f, -12.3f, 1e6f, float.MaxValue, -float.MaxValue })
        {
            p.Rotation = radians;
            Assert.Equal(radians, p.Rotation);
            Assert.Equal(BitConverter.SingleToInt32Bits(radians), BitConverter.SingleToInt32Bits(p.Rotation));
            Assert.Equal(17ul, _rotationHandle);
            Assert.Equal(radians, _lastRotation);
            Assert.Equal(UiCharacterPreviewState.Ready, p.State);
        }
        Assert.Equal(10, _rotations);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void RotationRejectsNonFiniteValues(float bad)
    {
        _installed = true;
        _info.State = (uint)UiCharacterPreviewState.Ready;
        using var p = Ui.CreateCharacterPreview(200, 300);
        p.Rotation = 1.5f;
        var before = _rotations;
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Rotation = bad);
        Assert.Equal(1.5f, p.Rotation);
        Assert.Equal(before, _rotations);
        Assert.Equal(1.5f, _lastRotation);
    }

    [Fact]
    public void RotationOldAbiFallbackDoesNotCallPastTableEnd()
    {
        // v1 table: strictly 56 bytes, Version = 1 (no SetRotation slot).
        var v1 = (PreviewNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(PreviewNative.Table));
        try
        {
            *v1 = new()
            {
                Header = new() { Size = (uint)sizeof(PreviewNative.Table), Version = 1 },
                Create = &Create, Resize = &Resize, GetInfo = &Info, Release = &Release, Image = &Image, GetStatus = &Status,
            };
            FakeUi.FakeUiTable.Other[PreviewNative.Service] = (nint)v1;
            PreviewNative.ResetForTests();
            _info.State = (uint)UiCharacterPreviewState.Ready;

            using (var p = Ui.CreateCharacterPreview(120, 180))
            {
                p.Rotation = 2.25f;
                Assert.Equal(2.25f, p.Rotation);
                Assert.Equal(0, _rotations);
            }
        }
        finally
        {
            FakeUi.FakeUiTable.Other[PreviewNative.Service] = (nint)_table;
            PreviewNative.ResetForTests();
            NativeMemory.Free(v1);
        }

        // Table reporting Version = 2 with v1 size (56) or null slot: does not call SetRotation.
        _info.State = (uint)UiCharacterPreviewState.Ready;
        _table->Base.Header.Size = (uint)sizeof(PreviewNative.Table);
        using (var p = Ui.CreateCharacterPreview(120, 180))
        {
            p.Rotation = -1.0f;
            Assert.Equal(-1.0f, p.Rotation);
            Assert.Equal(0, _rotations);
        }

        _info.State = (uint)UiCharacterPreviewState.Ready;
        _table->Base.Header.Size = (uint)sizeof(PreviewNative.TableV2);
        _table->SetRotation = null;
        using (var p = Ui.CreateCharacterPreview(120, 180))
        {
            p.Rotation = 0.5f;
            Assert.Equal(0.5f, p.Rotation);
            Assert.Equal(0, _rotations);
        }

        // Table reporting Version = 1 even with a 64-byte size and non-null slot: does not call SetRotation.
        _info.State = (uint)UiCharacterPreviewState.Ready;
        _table->Base.Header.Version = 1;
        _table->Base.Header.Size = (uint)sizeof(PreviewNative.TableV2);
        _table->SetRotation = &SetRotation;
        try
        {
            using var p = Ui.CreateCharacterPreview(120, 180);
            p.Rotation = -2.0f;
            Assert.Equal(-2.0f, p.Rotation);
            Assert.Equal(0, _rotations);
        }
        finally { _table->Base.Header.Version = 2; }

        // No kiln.preview service at all (Unavailable handle 0): still round-trips cleanly.
        FakeUi.FakeUiTable.Other.Remove(PreviewNative.Service);
        PreviewNative.ResetForTests();
        _info.State = (uint)UiCharacterPreviewState.Unavailable;
        using (var p = Ui.CreateCharacterPreview(120, 180))
        {
            p.Rotation = 3.14f;
            Assert.Equal(3.14f, p.Rotation);
        }
    }

    [Fact]
    public void RotationChecksDisposedAndEndedAndNativeErrors()
    {
        _installed = true;
        _info.State = (uint)UiCharacterPreviewState.Ready;
        var p = Ui.CreateCharacterPreview(64, 64);
        p.Rotation = 0.75f;

        _rotationRc = 1;
        Assert.Throws<InvalidOperationException>(() => p.Rotation = 1.0f);
        Assert.Equal(0.75f, p.Rotation);
        _rotationRc = 0;

        _info.State = (uint)UiCharacterPreviewState.Ended;
        Assert.Throws<InvalidOperationException>(() => p.Rotation = 1.0f);
        Assert.Equal(0.75f, p.Rotation);

        _info.State = (uint)UiCharacterPreviewState.Failed;
        Assert.Throws<InvalidOperationException>(() => p.Rotation = 1.0f);
        Assert.Equal(0.75f, p.Rotation);

        p.Dispose();
        Assert.Equal(0.75f, p.Rotation);
        Assert.Throws<ObjectDisposedException>(() => p.Rotation = 2.0f);
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Rotation = float.NaN);
    }

    [Fact]
    public void RotationIsThreadSafeAcrossConcurrentOperations()
    {
        _installed = true;
        _info.State = (uint)UiCharacterPreviewState.Ready;
        _info.Reason = 0;
        var p = Ui.CreateCharacterPreview(200, 300);
        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            start.Wait();
            for (var i = 0; i < 200; ++i)
            {
                var angle = (worker * 200 + i) * 0.01f;
                try
                {
                    p.Rotation = angle;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                var read = p.Rotation;
                Assert.True(float.IsFinite(read));
                _ = p.State;
            }
        })).ToArray();
        start.Set();
        Thread.Sleep(5);
        p.Dispose();
        Task.WaitAll(tasks);
        Assert.True(p.Disposed);
        Assert.Equal(UiCharacterPreviewState.Ended, p.State);
        Assert.True(float.IsFinite(p.Rotation));
        Assert.Equal(1, _released);
    }
}
