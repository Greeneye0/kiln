// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;
using static Kiln.UiHudNativePanels;
using PanelHost = Kiln.UiHudNativePanels.Host;

namespace Kiln.NativePanelTests;

[Collection(UiSerial.Name)]
public sealed unsafe class UiHudNativePanelsTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly bool _ready = UiEngine.HudReady;
    private readonly Owners* _owners = (Owners*)NativeMemory.AllocZeroed((nuint)sizeof(Owners));
    private readonly PanelHost* _host = (PanelHost*)NativeMemory.AllocZeroed((nuint)sizeof(PanelHost));
    private static Provider _provider;
    private static bool _retired;
    private static int _screenReads;

    public UiHudNativePanelsTests()
    {
        FakeUiTable.Install();
        FakeUiTable.Table->Base.Base.Base.GetScreen = &NoScreen;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiEngine.HudReady = true;
        _provider = default;
        _retired = false;
        _owners->Header = new() { Size = (uint)sizeof(Owners), Version = 2 };
        _owners->Id = &Id;
        _host->Header = new() { Size = (uint)sizeof(PanelHost), Version = 1 };
        _host->Attach = &Attach;
        FakeUiTable.Other["kiln.internal.owners"] = (nint)_owners;
        FakeUiTable.Other["kiln.internal.ui.hudpanels"] = (nint)_host;
    }

    public void Dispose()
    {
        if (_provider.Retire != null)
        {
            _provider.Retire(14);
            _provider.Retire(19);
        }
        _provider = default;
        UiEngine.HudReady = _ready;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_host);
        NativeMemory.Free(_owners);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Id(ulong owner, byte* data, nuint capacity, nuint* length)
    {
        if (_retired && owner == 14) return 6;
        var name = "compass"u8;
        if (capacity <= (nuint)name.Length) return 5;
        name.CopyTo(new Span<byte>(data, name.Length));
        *length = (nuint)name.Length;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Attach(Provider* provider)
    {
        _provider = *provider;
        return 0;
    }

    [Fact]
    public void Attach_requires_a_live_matching_host_and_owner_lookup()
    {
        UiEngine.HudReady = false;
        Start();
        Assert.True(_provider.Add == null);
        UiEngine.HudReady = true;
        _host->Header.Size--;
        Start();
        Assert.True(_provider.Add == null);
        _host->Header.Size++;
        _owners->Header.Version = 1;
        Start();
        Assert.True(_provider.Add == null);
        _owners->Header.Version++;
        Start();
        Assert.True(_provider.Add != null);
        Assert.Equal(1u, _provider.Header.Version);
        Assert.Equal(48u, _provider.Header.Size);
        Assert.Equal(64, sizeof(Options));
        Assert.Equal(40, sizeof(Layout));
    }

    private static Options Defaults => new()
    {
        Size = (uint)sizeof(Options), Width = 80, Height = 20, OffsetX = -12, Anchor = (uint)HudAnchor.TopRight,
    };

    private static ulong Register(ulong owner, ReadOnlySpan<byte> id, Options options, int expected = 0)
    {
        Assert.True(_provider.Add != null);
        ulong handle = 0;
        fixed (byte* ptr = id)
            Assert.Equal(expected, _provider.Add(owner, new() { Ptr = ptr, Len = (nuint)id.Length }, &options, &handle));
        Assert.Equal(expected == 0, handle != 0);
        return handle;
    }

    [Fact]
    public void Owner_name_is_separate_from_a_similarly_named_mod_and_editor_uses_the_same_panel()
    {
        Start();
        var previous = HostAccess.Current;
        var mod = HostAccess.CreateContext(new ModInfo("compass", "Compass", "1.0.0", "."), 21, ".");
        HostAccess.Current = mod;
        try
        {
            using var managed = Hud.Panel("hint", new() { Width = 12, Height = 8 });
            var handle = Register(14, "hint"u8, Defaults);
            var frame = new UiNative.Frame { Number = 28140, Width = 1920, Height = 1080, DpiScale = 1 };
            Layout box;
            Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
            Assert.True(managed.IsVisible);
            Assert.Equal(12f, managed.Rect.Width);
            Assert.Equal(1828f, box.X);
            Assert.Equal(1u, box.Flags);
            var snapshot = Assert.Single(Hud.Panels, p => p.ModId == "native:compass" && p.Id == "hint");
            Assert.Equal(box.Width, snapshot.Rect.Width);
            Assert.False(snapshot.HasPreview);
            using var editor = Hud.BeginArrangement();
            Assert.NotNull(editor);
            Assert.True(editor.MoveTo(snapshot, 20, 30));
            Assert.True(editor.SetHidden(snapshot, true));
            ++frame.Number;
            Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
            Assert.Equal((20f, 30f, 2u), (box.X, box.Y, box.Flags));
            Assert.True(managed.IsVisible);
            Assert.True(editor.Cancel());
            ++frame.Number;
            Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
            Assert.Equal((1828f, 1u), (box.X, box.Flags));
            _provider.Retire(14);
            Assert.True(managed.Available);
            Assert.DoesNotContain(Hud.Panels, p => p.ModId == snapshot.ModId);
        }
        finally
        {
            HostAccess.Current = previous;
            mod.Retire();
        }
    }

    [Fact]
    public void Early_and_late_subscribers_share_one_layout_and_never_return_old_geometry()
    {
        Start();
        var handle = Register(14, "before"u8, Defaults);
        var frame = new UiNative.Frame { Number = 28200, Width = 1600, Height = 900, DpiScale = 1.25f };
        Layout box;
        Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
        Assert.Equal((frame.Number, 1485f, 100f, 1.25f), (box.Frame, box.X, box.Width, box.Scale));
        HudPanels.Plan(new(999, 555, 1), frame.Number, false);
        Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
        Assert.Equal(1485f, box.X);
        var options = Defaults;
        options.Flags = 1 | 2 | 4 | 8 | 16;
        options.PivotX = options.PivotY = .5f;
        options.OffsetX = -80;
        options.OffsetY = 25;
        var late = Register(14, "after"u8, options);
        Assert.Equal(3, _provider.Read(14, late, &frame, &box));
        ++frame.Number;
        frame.Width = 2560;
        frame.Height = 2160;
        HudPanels.Plan(new(frame.Width, frame.Height, frame.DpiScale), frame.Number, covered: true);
        Assert.Equal(0, _provider.Read(14, late, &frame, &box));
        Assert.Equal((frame.Number, 2320f, 30f, 160f, 2f, 0u), (box.Frame, box.X, box.Y, box.Width, box.Scale, box.Flags));
        Assert.False(Assert.Single(Hud.Panels, p => p.Id == "after").Resizable);
        Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
        Assert.Equal((frame.Number, 2445f, 1u), (box.Frame, box.X, box.Flags));
        ++frame.Number;
        frame.Height = 0;
        Assert.Equal(3, _provider.Read(14, handle, &frame, &box));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoScreen(UiNative.Screen* screen) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClosingMenu(UiNative.Screen* screen)
    {
        if (++_screenReads > 1) return 1;
        screen->Available = 1;
        screen->UiState = (byte)GameUiState.PreGame;
        return 0;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Native_read_and_managed_planner_share_the_screen_sample_in_both_orders(bool nativeFirst)
    {
        Start();
        _screenReads = 0;
        FakeUiTable.Table->Base.Base.Base.GetScreen = &ClosingMenu;
        var options = Defaults;
        options.Flags = 4; // Play only.
        var handle = Register(14, "sample"u8, options);
        var frame = new UiNative.Frame
        {
            Number = nativeFirst ? 28400u : 28500u, Width = 1920, Height = 1080, DpiScale = 1,
        };
        Layout box;
        if (!nativeFirst) Assert.True(HudPanels.PlanFrame(frame).CoversWorld);
        Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
        Assert.Equal(0u, box.Flags);
        Assert.True(HudPanels.PlanFrame(frame).CoversWorld);
        Assert.Equal(1, _screenReads);
        ++frame.Number;
        Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
        Assert.Equal(1u, box.Flags);
        Assert.False(HudPanels.PlanFrame(frame).CoversWorld);
        Assert.Equal(2, _screenReads);
    }

    [Fact]
    public void Handle_belongs_to_one_live_owner_generation_and_release_cannot_remove_a_replacement()
    {
        Start();
        var handle = Register(14, "x"u8, Defaults);
        var other = Defaults;
        other.Width = 128;
        Assert.Equal(handle, Register(14, "x"u8, other));
        Register(19, "x"u8, Defaults, 1);
        var frame = new UiNative.Frame { Number = 28300, Width = 1920, Height = 1080, DpiScale = 1 };
        Layout box;
        Assert.Equal(2, _provider.Read(19, handle, &frame, &box));
        Assert.Equal(2, _provider.Visible(19, handle, 0));
        Assert.Equal(2, _provider.Release(19, handle));
        Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
        Assert.Equal((80f, 1u), (box.Width, box.Flags));
        Assert.Equal(0, _provider.Visible(14, handle, 0));
        Assert.Equal(0, _provider.Read(14, handle, &frame, &box));
        Assert.Equal(0u, box.Flags);
        Assert.Equal(0, _provider.Release(14, handle));
        var replacement = Register(14, "x"u8, Defaults);
        Assert.NotEqual(handle, replacement);
        Assert.Equal(2, _provider.Release(14, handle));
        Register(14, "y"u8, Defaults);
        _retired = true;
        _provider.Retire(14);
        Assert.DoesNotContain(Hud.Panels, p => p.ModId == "native:compass");
        Register(14, "x"u8, Defaults, 6);
        var next = Register(19, "x"u8, Defaults);
        Assert.NotEqual(replacement, next);
        Assert.Equal(2, _provider.Release(14, next));
        Assert.Equal(0, _provider.Release(19, next));
    }

    [Fact]
    public void Rejects_bad_utf8_control_characters_unknown_flags_and_invalid_dimensions_before_registration()
    {
        Start();
        Register(14, [0xfe, 0xff], Defaults, 1);
        Register(14, "x\0y"u8, Defaults, 1);
        Register(14, " "u8, Defaults, 1);
        var options = Defaults;
        options.Flags = 32;
        Register(14, "x"u8, options, 1);
        options.Flags = 0;
        options.Width = float.NaN;
        Register(14, "x"u8, options, 1);
        options = Defaults;
        options.Title = new() { Len = 1 };
        Register(14, "x"u8, options, 1);
        Assert.DoesNotContain(Hud.Panels, p => p.ModId == "native:compass");
    }
}
