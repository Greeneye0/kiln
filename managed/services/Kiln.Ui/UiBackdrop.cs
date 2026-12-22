// SPDX-License-Identifier: MIT
// The world behind Kiln's menu and windows (0.2.0-dev.32.2): kiln.screen's backdrop (native/core/abi/services/kiln_screen.h "the backdrop",
// docs/kiln/services/screen.md "The backdrop"), blurred and dimmed like the game's tabbed menus, asked for while Kiln's menu over the game,
// a Kiln screen that dims its background or a Kiln window that takes input is open, as the player's setting says (Kiln's config
// "backdrop", kiln/config/backdrop-client.json): On blurs (kiln.screen), DimOnly is Kiln's own plain dim as before (FlatDim: no GPU pass,
// which on a weak GPU costs as much as the blur), Off leaves the world as it is (the stand-alone menu keeps its dim: MenuDim). Where
// kiln.screen cannot draw it (switched off, failed, too slow here, an older Kiln) On falls back to the plain dim.
// A window or screen of a mod made for an older mod API than Since never asks (ForOwner): a published mod cannot opt out, so its windows
// show the world as they did; a window opts out with UiWindow.NoBackdrop (UiWindowOptions' own switch, and Kiln's popups over game screens).
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Kiln's setting <c>blurBehindMenus</c>.</summary>
internal enum BlurBehindMenus
{
    /// <summary>Blurred and dimmed by kiln.screen, like behind the game's own tabbed menus (Kiln's plain dim where kiln.screen cannot
    /// draw it, or the blur costs too much on this GPU).</summary>
    On = 0,
    /// <summary>Kiln's plain dim, as before 0.2.0-dev.32.2: the world stays sharp, and no GPU pass runs for it.</summary>
    DimOnly = 1,
    /// <summary>Nothing behind Kiln's menus and windows: the world as it is (the stand-alone Kiln menu keeps its plain dim, which its
    /// text needs).</summary>
    Off = 2,
}

/// <summary>Kiln's config "backdrop" (client): kiln/config/backdrop-client.json.</summary>
[Comment("The world behind Kiln's menu and its windows.")]
internal sealed class BackdropSettings
{
    [Comment("Behind Kiln's menu, Kiln screens and the Kiln windows that take the mouse and keys: On blurs and dims the world like the " +
             "game's own menus do (a plain dark layer where the blur would cost too much), DimOnly only darkens it with Kiln's plain dark " +
             "layer as before, the cheapest, Off leaves the world as it is.")]
    public BlurBehindMenus BlurBehindMenus { get; set; } = BlurBehindMenus.On;
}

public sealed partial class UiWindow
{
    /// <summary>True: this window never asks for the backdrop, whatever its mod or the setting. The hook of
    /// <c>UiWindowOptions.Backdrop</c> (false sets it, in the constructor), and of Kiln's own windows that sit over a game screen
    /// (the map's menu, item details) or over the world the player works on (the developer tools). Render thread reads it.</summary>
    internal bool NoBackdrop;
}

internal static unsafe class UiBackdrop
{
    internal const string ConfigName = "backdrop";
    internal const string Service = "kiln.screen";
    internal const uint None = 0, Blur = 1, Dim = 2;

    /// <summary>The mod API of the release that brings the backdrop (0.2.0-dev.32.2; the release prep bumps Kiln.Mods.ApiVersion to
    /// it, change this with it if that number moves). A mod made for an older one never asks: its windows and screens stay as they
    /// were, since it cannot opt out.</summary>
    internal static readonly Version Since = new(0, 2, 35);

    /// <summary>Whether windows and screens of <paramref name="owner"/> ask for the backdrop: Kiln's own (null), and mods made for
    /// mod API <see cref="Since"/> or later (ModContext.BuiltForApi: kilnBuild.api, else the floor of apiVersion).</summary>
    internal static bool ForOwner(ModContext? owner) => owner is null || owner.BuiltForApi is { } v && v >= Since;

    /// <summary>The window asks for the backdrop: open, taking input, not opted out, of an owner that asks (<see cref="ForOwner"/>).</summary>
    internal static bool Asks(UiWindow w) => w is { Open: true, Disposed: false, Options.Interactive: true, NoBackdrop: false } && ForOwner(w.Owner);

    /// <summary>The screen asks for the backdrop: open and dimming its background (its opt-out), of an owner that asks.</summary>
    internal static bool Asks(UiScreen s) => s is { IsOpen: true, Disposed: false, Options.DimBackground: true } && ForOwner(s.Owner);

    /// <summary>A screen of a mod made before <see cref="Since"/> that dims its background: it keeps Kiln's plain layer behind it, as
    /// before, whatever the setting.</summary>
    internal static bool KeepsOwnDim(UiScreen s) => s.Options.DimBackground && !ForOwner(s.Owner);

    /// <summary>kiln_screen.h's KilnScreenBackdrop, 80 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Request
    {
        public uint Size, Mode;
        public float Strength, FadeIn, FadeOut, Saturation;
        public fixed float Tint[4];
        public fixed float Darken[4];
        public fixed float Vignette[4];
        public float VignetteRadius, VignetteSoftness;
    }

    /// <summary>kiln_screen.h's KilnScreenBackdropStatus, 176 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Status
    {
        public uint Size, Asked, Shown, Owners;
        public byte Available, Blur, R0, R1;
        public float Level;
        public ulong Frames;
        public uint Width, Height;
        public float GpuMs;
        public uint R2;
        public fixed byte Reason[128];
    }

    /// <summary>kiln_screen.h's KilnScreenApi through the backdrop's slots, 72 bytes (Kiln.Vfx's ScreenNative has the rest).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public void* GetStatus, Play, Stop, SetStrength, IsPlaying, StopOwner;
        public delegate* unmanaged[Cdecl]<ulong, Request*, int> Backdrop;
        public delegate* unmanaged[Cdecl]<Status*, int> BackdropStatus;
    }

    public static (int Request, int Status, int Table) Sizes => (sizeof(Request), sizeof(Status), sizeof(Table));

    /// <summary>Tests: a table in place of kiln.screen's (null: the real one).</summary>
    internal static Table* TableOverride;
    /// <summary>Tests: the setting in place of the config's.</summary>
    internal static BlurBehindMenus? SettingOverride;

    private static Table* _table;
    private static int _looked, _started, _faulted;
    private static ModConfig<BackdropSettings>? _config;
    private static ulong _owner;
    private static uint _asked;

    /// <summary>kiln.screen's table with the backdrop's slots, or null (a dedicated server, kiln.screen off by its config, an older
    /// Kiln).</summary>
    internal static Table* T
    {
        get
        {
            if (TableOverride != null) return TableOverride;
            if (_table != null) return _table;
            if (Volatile.Read(ref _looked) != 0) return null;
            var t = Services.Get<Table>(Service, 1);
            if (t != null && (t->Header.Size < (uint)sizeof(Table) || t->Backdrop == null || t->BackdropStatus == null)) t = null;
            _table = t;
            Volatile.Write(ref _looked, 1);
            return _table;
        }
    }

    /// <summary>The player's setting (On until the config is registered).</summary>
    internal static BlurBehindMenus Setting => SettingOverride ?? _config?.Value.BlurBehindMenus ?? BlurBehindMenus.On;

    /// <summary>The mode kiln.screen is asked for (None: not asked). Only On asks: DimOnly is Kiln's own plain dim (kiln.screen's dim
    /// pass is the frame's copy and a full-size step, as costly as the blur on a weak GPU), Off is nothing.</summary>
    internal static uint ModeFor(BlurBehindMenus s) => s == BlurBehindMenus.On ? Blur : None;

    /// <summary>Kiln's own pages draw their plain dim this frame (the stand-alone menu's background, the layer behind screens that dim):
    /// the world is to be calmed and kiln.screen does not do it (the setting DimOnly; On with kiln.screen absent, refused or unable
    /// here). Never with the setting Off.</summary>
    internal static bool FlatDim { get; private set; }

    /// <summary>The stand-alone Kiln menu draws its plain dim this frame: <see cref="FlatDim"/>, and also with the setting Off (its
    /// page has no panel behind its text, so it needs the dim to be read).</summary>
    internal static bool MenuDim { get; private set; }

    /// <summary>kiln.screen is asked for the backdrop: Kiln.Ui keeps the overlay's frames coming (UiEngine.Recount counts it), so
    /// that the frame after the last window or the menu closes lets go of it. Any thread.</summary>
    internal static bool Holding => Volatile.Read(ref _asked) != None;

    /// <summary>Whether Kiln's windows and screens want the world calmed: a window or a screen that asks (<see cref="Asks(UiWindow)"/>,
    /// <see cref="Asks(UiScreen)"/>) is open.</summary>
    internal static bool Wanted(IReadOnlyList<UiWindow> windows, IReadOnlyList<UiScreen> screens)
    {
        for (var i = 0; i < windows.Count; i++)
            if (Asks(windows[i])) return true;
        for (var i = 0; i < screens.Count; i++)
            if (Asks(screens[i])) return true;
        return false;
    }

    /// <summary>kiln_screen_backdrop_defaults with <paramref name="mode"/>: the game's frosted glass and the approved design's
    /// saturation, edges and timing.</summary>
    internal static Request Defaults(uint mode)
    {
        var r = new Request
        {
            Size = (uint)sizeof(Request),
            Mode = mode,
            Strength = 1,
            FadeIn = 0.22f,
            FadeOut = 0.15f,
            Saturation = 0.72f,
            VignetteRadius = 0.3f,
            VignetteSoftness = 0.9f,
        };
        r.Tint[0] = r.Tint[1] = r.Tint[2] = 192 / 255f;
        r.Tint[3] = 1;
        r.Darken[0] = r.Darken[1] = r.Darken[2] = 144 / 255f;
        r.Darken[3] = 112 / 255f;
        r.Vignette[0] = 16 / 255f;
        r.Vignette[1] = 20 / 255f;
        r.Vignette[2] = 30 / 255f;
        r.Vignette[3] = 0.53f;
        return r;
    }

    /// <summary>Render thread, once a Kiln.Ui frame before anything is drawn. <paramref name="wanted"/>: Kiln's menu over the game, or
    /// what <see cref="Wanted"/> says. Asks kiln.screen for the backdrop (again when the setting changes) or lets go of it, and sets
    /// <see cref="FlatDim"/> and <see cref="MenuDim"/>.</summary>
    internal static void Frame(bool wanted)
    {
        try
        {
            Ask(wanted);
        }
        catch (Exception e)
        {
            // never the overlay's frame: Kiln dims itself
            FlatDim = MenuDim = wanted;
            if (Interlocked.Exchange(ref _faulted, 1) == 0) UiEngine.Log(LogLevel.Warn, $"backdrop: {e.Message}: Kiln's menus dim the game themselves");
        }
    }

    private static void Ask(bool wanted)
    {
        Start();
        var setting = Setting;
        var mode = wanted ? ModeFor(setting) : None;
        var drawn = false;  // kiln.screen draws it (or will, once built): Kiln draws no dim of its own
        if (mode != None || _asked != None)
        {
            var t = T;
            if (t != null)
            {
                if (mode != _asked)
                {
                    var was = _asked;
                    int rc;
                    if (mode == None)
                    {
                        rc = t->Backdrop(Owner, null);
                    }
                    else
                    {
                        var r = Defaults(mode);
                        rc = t->Backdrop(Owner, &r);
                    }
                    // refused (kiln.screen off or unable here): Kiln dims itself, and asks again next frame. Let go: nothing is asked
                    // any more, whatever it answered
                    Volatile.Write(ref _asked, mode != None && rc == 0 ? mode : None);
                    if ((was == None) != (_asked == None)) UiEngine.Recount();  // the overlay's demand: Holding
                }
                if (_asked != None)
                {
                    var s = new Status { Size = (uint)sizeof(Status) };
                    drawn = t->BackdropStatus(&s) == 0 && s.Available != 0;
                }
            }
        }
        FlatDim = wanted && setting != BlurBehindMenus.Off && !drawn;
        MenuDim = wanted && (FlatDim || setting == BlurBehindMenus.Off);
    }

    private static ulong Owner => _owner != 0 ? _owner : _owner = TableOverride != null ? 1 : Backend.Current.OwnerCreate("kiln.ui.backdrop");

    /// <summary>Registers Kiln's config "backdrop" on the tick thread (once; a game client).</summary>
    private static void Start()
    {
        if (TableOverride != null || Interlocked.Exchange(ref _started, 1) != 0) return;
        IDisposable? once = null;
        once = ServiceTick.Add("kiln backdrop setting", (in TickInfo _) =>
        {
            once?.Dispose();
            Register();
        });
    }

    private static void Register()
    {
        if (_config is not null) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own config, not the mod whose tick happened to start it
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            _config = Config.Find(ConfigName + "-client") as ModConfig<BackdropSettings> ??
                      Config.Register<BackdropSettings>(ConfigKind.Client, ConfigName);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Warn, $"backdrop-client.json unavailable ({e.Message}): the world behind Kiln's menus is blurred (the default)");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>Tests: forget the table, the ask and the setting.</summary>
    internal static void ResetForTests()
    {
        _table = null;
        _looked = 0;
        _asked = None;
        _owner = 0;
        FlatDim = MenuDim = false;
    }
}
