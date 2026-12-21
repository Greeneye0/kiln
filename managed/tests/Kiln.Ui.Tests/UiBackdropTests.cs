// SPDX-License-Identifier: MIT
// The world behind Kiln's menu and windows (UiBackdrop, 0.2.0-dev.32.2): the mirror of kiln.screen's backdrop slots, when Kiln.Ui asks for the
// backdrop (Kiln's menu over the game, a screen that dims, a window that takes input), the player's setting, and Kiln's own plain dim where
// kiln.screen does not draw one. No game: a fake kiln.screen table records the calls. The pixels: native/services/screen/tests/test_gpu.py.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiBackdropTests;

[Collection(UiSerial.Name)]
public sealed unsafe class UiBackdropTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly UiBackdrop.Table* _table;
    private static readonly List<uint> Asks = [];  // the mode of each call, 0 = let go
    private static int _result;
    private static byte _available = 1;

    public UiBackdropTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiBackdrop.ResetForTests();
        _table = (UiBackdrop.Table*)NativeMemory.AllocZeroed((nuint)sizeof(UiBackdrop.Table));
        _table->Header.Size = (uint)sizeof(UiBackdrop.Table);
        _table->Header.Version = 1;
        _table->Backdrop = &Ask;
        _table->BackdropStatus = &ReadStatus;
        lock (Asks) Asks.Clear();
        _result = 0;
        _available = 1;
        UiBackdrop.TableOverride = _table;
        UiBackdrop.SettingOverride = BlurBehindMenus.On;
    }

    public void Dispose()
    {
        UiBackdrop.TableOverride = null;
        UiBackdrop.SettingOverride = null;
        UiBackdrop.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_table);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Ask(ulong owner, UiBackdrop.Request* r)
    {
        lock (Asks) Asks.Add(r == null ? 0u : r->Mode);
        return r == null ? 0 : _result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadStatus(UiBackdrop.Status* s)
    {
        if (s->Size < (uint)sizeof(UiBackdrop.Status)) return 1;
        s->Available = _available;
        s->Blur = _available;
        return 0;
    }

    private static uint[] Calls()
    {
        lock (Asks) return [.. Asks];
    }

    [Fact]
    public void TheMirrorIsKilnScreensLayout()
    {
        // kiln_screen.h: KilnScreenBackdrop 80, KilnScreenBackdropStatus 176, KilnScreenApi through backdrop_status 72 (all of it 80 since
        // 1.0, effect_info appended: Kiln.Vfx reads that one); screen.cpp asserts the same
        Assert.Equal((80, 176, 72), UiBackdrop.Sizes);
        Assert.Equal(56, (int)Marshal.OffsetOf<UiBackdrop.Table>(nameof(UiBackdrop.Table.Backdrop)));
    }

    [Fact]
    public void DefaultsAreTheGamesFrostedGlassAndTheDesigns()
    {
        var r = UiBackdrop.Defaults(UiBackdrop.Blur);
        Assert.Equal(80u, r.Size);
        Assert.Equal(UiBackdrop.Blur, r.Mode);
        Assert.Equal(1f, r.Strength);
        Assert.Equal(0.22f, r.FadeIn);   // the shell opens over 220 ms
        Assert.Equal(0.15f, r.FadeOut);  // and closes over 150 ms
        Assert.Equal(0.72f, r.Saturation);
        Assert.Equal(192 / 255f, r.Tint[0]);   // menu.frostedGlassDefaultTint #c0c0c0
        Assert.Equal(144 / 255f, r.Darken[2]); // menu.backgroundDarkenerColor #909090 a112
        Assert.Equal(112 / 255f, r.Darken[3]);
        Assert.Equal(0.53f, r.Vignette[3]);
    }

    [Fact]
    public void TheSettingPicksTheMode()
    {
        // only On asks kiln.screen: DimOnly is Kiln's own plain dim (no GPU pass, which costs as much as the blur on a weak GPU)
        Assert.Equal(UiBackdrop.Blur, UiBackdrop.ModeFor(BlurBehindMenus.On));
        Assert.Equal(UiBackdrop.None, UiBackdrop.ModeFor(BlurBehindMenus.DimOnly));
        Assert.Equal(UiBackdrop.None, UiBackdrop.ModeFor(BlurBehindMenus.Off));
        Assert.Equal(BlurBehindMenus.On, new BackdropSettings().BlurBehindMenus);
    }

    private static ModContext Mod(string id, Version? builtFor)
    {
        var m = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());
        m.BuiltForApi = builtFor;
        return m;
    }

    [Fact]
    public void OnlyKilnAndModsMadeForTheBackdropAskForIt()
    {
        // a published mod cannot opt out: its windows and screens show the world as they did
        var old = Mod("old-editor", new Version(0, 2, 34));
        var unknown = Mod("no-api", null);
        var current = Mod("new-ledger", new Version(0, 2, 35));
        var later = Mod("later", new Version(0, 3, 0));
        Assert.True(UiBackdrop.ForOwner(null));  // Kiln's own
        Assert.False(UiBackdrop.ForOwner(old));
        Assert.False(UiBackdrop.ForOwner(unknown));
        Assert.True(UiBackdrop.ForOwner(current));
        Assert.True(UiBackdrop.ForOwner(later));
        Assert.Equal(new Version(0, 2, 35), UiBackdrop.Since);

        var oldWindow = new UiWindow("Equipment", _ => { }, new UiWindowOptions(), old);
        var newWindow = new UiWindow("Ledger", _ => { }, new UiWindowOptions(), current);
        Assert.False(UiBackdrop.Wanted([oldWindow], []));
        Assert.True(UiBackdrop.Wanted([oldWindow, newWindow], []));
        newWindow.NoBackdrop = true;  // UiWindowOptions.Backdrop false; Kiln's popups over game screens
        Assert.False(UiBackdrop.Wanted([oldWindow, newWindow], []));

        var oldScreen = new UiScreen("Altars", _ => { }, new UiScreenOptions(), old);
        var newScreen = new UiScreen("Pets", _ => { }, new UiScreenOptions(), current);
        oldScreen.Open();
        newScreen.Open();
        Assert.False(UiBackdrop.Wanted([], [oldScreen]));
        Assert.True(UiBackdrop.KeepsOwnDim(oldScreen));  // its plain layer, as it was made, whatever the setting
        Assert.True(UiBackdrop.Wanted([], [newScreen]));
        Assert.False(UiBackdrop.KeepsOwnDim(newScreen));
        oldScreen.Close();
        newScreen.Close();
    }

    [Fact]
    public void WhileItAsksTheOverlayKeepsDrawingSoTheMenuClosingLetsGo()
    {
        // kiln.ui calls no frame without demand: the frame after the last window or the menu closed must still come to let go
        var demands = new List<uint>();
        _demands = demands;
        FakeUiTable.Table->Base.Base.Base.SetDemand = &RecordDemand;
        try
        {
            UiEngine.Recount();
            var before = demands.Count > 0 ? demands[^1] : (uint?)null;
            UiBackdrop.Frame(true);
            Assert.True(UiBackdrop.Holding);
            Assert.NotEmpty(demands);
            var held = demands[^1];
            Assert.True(before is null || held == before + 1, $"demand {before} -> {held}");
            UiBackdrop.Frame(false);
            Assert.False(UiBackdrop.Holding);
            Assert.Equal(held - 1, demands[^1]);
            Assert.Equal(new[] { UiBackdrop.Blur, 0u }, Calls());
        }
        finally
        {
            _demands = null;
        }
    }

    private static List<uint>? _demands;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RecordDemand(uint n) => _demands?.Add(n);

    [Fact]
    public void WindowsThatTakeInputAndScreensThatDimWantIt()
    {
        var input = new UiWindow("Ledger", _ => { }, new UiWindowOptions(), null);
        var panel = new UiWindow("Tracker", _ => { }, new UiWindowOptions { Interactive = false }, null);
        var dims = new UiScreen("Altars", _ => { }, new UiScreenOptions(), null);
        var plain = new UiScreen("Map", _ => { }, new UiScreenOptions { DimBackground = false }, null);
        Assert.False(UiBackdrop.Wanted([panel], []));
        Assert.True(UiBackdrop.Wanted([panel, input], []));
        input.Open = false;
        Assert.False(UiBackdrop.Wanted([input], []));
        Assert.False(UiBackdrop.Wanted([], [dims, plain]));  // not open yet
        dims.Open();
        plain.Open();
        Assert.True(UiBackdrop.Wanted([], [dims]));
        Assert.False(UiBackdrop.Wanted([], [plain]));
        dims.Close();
        plain.Close();
    }

    [Fact]
    public void AsksOnceWhileWantedAndLetsGo()
    {
        UiBackdrop.Frame(true);
        UiBackdrop.Frame(true);
        Assert.Equal(new[] { UiBackdrop.Blur }, Calls());
        Assert.False(UiBackdrop.FlatDim);  // kiln.screen draws it
        UiBackdrop.Frame(false);
        UiBackdrop.Frame(false);
        Assert.Equal(new[] { UiBackdrop.Blur, 0u }, Calls());
        Assert.False(UiBackdrop.FlatDim);
    }

    [Fact]
    public void ASettingChangeAppliesWhileOpen()
    {
        UiBackdrop.Frame(true);
        Assert.False(UiBackdrop.FlatDim);
        Assert.False(UiBackdrop.MenuDim);  // blurred by kiln.screen
        UiBackdrop.SettingOverride = BlurBehindMenus.DimOnly;
        UiBackdrop.Frame(true);
        Assert.Equal(new[] { UiBackdrop.Blur, 0u }, Calls());  // let go: Kiln's own plain dim, no GPU pass
        Assert.True(UiBackdrop.FlatDim);
        Assert.True(UiBackdrop.MenuDim);
        UiBackdrop.SettingOverride = BlurBehindMenus.Off;
        UiBackdrop.Frame(true);
        Assert.Equal(new[] { UiBackdrop.Blur, 0u }, Calls());
        Assert.False(UiBackdrop.FlatDim);  // Off: nothing behind screens and windows
        Assert.True(UiBackdrop.MenuDim);   // but the stand-alone menu keeps its dim: its text has no panel behind it
        UiBackdrop.Frame(false);
        Assert.False(UiBackdrop.MenuDim);
        UiBackdrop.SettingOverride = BlurBehindMenus.On;
        UiBackdrop.Frame(true);
        Assert.Equal(new[] { UiBackdrop.Blur, 0u, UiBackdrop.Blur }, Calls());
    }

    [Fact]
    public void WithoutKilnScreenOffIsStillNothing()
    {
        UiBackdrop.TableOverride = null;
        UiBackdrop.SettingOverride = BlurBehindMenus.Off;
        UiBackdrop.Frame(true);
        Assert.False(UiBackdrop.FlatDim);
        Assert.True(UiBackdrop.MenuDim);
        UiBackdrop.SettingOverride = BlurBehindMenus.DimOnly;
        UiBackdrop.Frame(true);
        Assert.True(UiBackdrop.FlatDim);
        Assert.Empty(Calls());
    }

    [Fact]
    public void RefusedOrUnavailableKilnDimsItself()
    {
        _result = 3;  // KILN_ERR_UNAVAILABLE: kiln.screen is off or cannot draw this swapchain
        UiBackdrop.Frame(true);
        Assert.True(UiBackdrop.FlatDim);
        UiBackdrop.Frame(true);
        Assert.Equal(new[] { UiBackdrop.Blur, UiBackdrop.Blur }, Calls());  // asked again each frame: it may come back
        _result = 0;
        UiBackdrop.Frame(true);
        Assert.False(UiBackdrop.FlatDim);
        _available = 0;  // the backdrop could not be built later on
        UiBackdrop.Frame(true);
        Assert.True(UiBackdrop.FlatDim);
    }

    [Fact]
    public void WithoutKilnScreenKilnDimsItself()
    {
        UiBackdrop.TableOverride = null;
        UiBackdrop.Frame(true);
        Assert.True(UiBackdrop.FlatDim);
        UiBackdrop.Frame(false);
        Assert.False(UiBackdrop.FlatDim);
        Assert.Empty(Calls());
    }

    [Fact]
    public void TheShellAsksForTheBackdropAndDimsOnlyWhereItIsNotDrawn()
    {
        // the shell over the game page asks too (the old game page host did not), the setting decides what is behind its pages
        Assert.True(UiEngine.WantsBackdrop(MenuHost.GamePage, shell: true));
        Assert.False(UiEngine.WantsBackdrop(MenuHost.GamePage));
        UiBackdrop.Frame(UiEngine.WantsBackdrop(MenuHost.GamePage, shell: true));
        Assert.Equal(new[] { UiBackdrop.Blur }, Calls());
        Assert.False(KilnShell.DimsItself(legacyPage: false));  // On: kiln.screen blurs and dims, the shell draws no dim
        Assert.False(KilnShell.DimsItself(legacyPage: true));
        UiBackdrop.SettingOverride = BlurBehindMenus.DimOnly;
        UiBackdrop.Frame(true);
        Assert.True(KilnShell.DimsItself(legacyPage: false));  // Dim only: Kiln's flat dim behind every page
        Assert.True(KilnShell.DimsItself(legacyPage: true));
        UiBackdrop.SettingOverride = BlurBehindMenus.Off;
        UiBackdrop.Frame(true);
        Assert.False(KilnShell.DimsItself(legacyPage: false));  // Off: nothing behind the redesign's pages (solid panels)
        Assert.True(KilnShell.DimsItself(legacyPage: true));    // today's pages keep the menu's dim: no panel behind their text
        UiBackdrop.Frame(false);
        Assert.False(KilnShell.DimsItself(legacyPage: true));   // closed: nothing
    }

    [Fact]
    public void TheShellAsksForTheBackdropWhileItShowsButNotOverTheGamesErrorPopup()
    {
        Assert.True(KilnShell.AsksBackdrop(MenuHost.Standalone, default, visible: false));
        Assert.True(KilnShell.AsksBackdrop(MenuHost.GamePage, default, visible: true));
        Assert.True(KilnShell.AsksBackdrop(MenuHost.None, default, visible: true));    // its closing motion
        Assert.False(KilnShell.AsksBackdrop(MenuHost.None, default, visible: false));  // closed: let go
        // the game's error popup over its main-menu page: the shell draws nothing and the player answers the game's dialog,
        // which the blur and dim would cover
        Assert.False(KilnShell.AsksBackdrop(MenuHost.GamePage, default(MenuPageView) with { ErrorPopup = true }, visible: true));
    }
}
