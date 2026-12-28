// SPDX-License-Identifier: MIT
// The game look's frame around Kiln's windows and screens (0.2.0-dev.32.2, the approved design's plate 09): kiln.ui.chrome
// (native/core/abi/services/kiln_ui_chrome.h, native/services/ui/window_skin.cpp) draws the solid reading surface, the
// game's ornamented frame and the title row (Kiln's mark, the caption in capitals, the close button) around a Ui.Window or
// Ui.Screen whose look is the game's: the player's look when it is the game's (UiStyle.Player), or UiStyle.Game, without
// a mod theme. Plain ImGui inside takes the game look's tokens. The scale switch: Kiln's config "game-look"
// (kiln/config/game-look-client.json) "Match the game's UI scale" makes those windows, and Ui.Scale inside them, follow the
// game's own UI scale (the default), or the display's DPI rule as before.
using System.Runtime.InteropServices;


namespace Kiln;

/// <summary>Kiln's config "game-look" (client): kiln/config/game-look-client.json.</summary>
[Comment("Kiln's windows in the game's look.")]
internal sealed class GameLookSettings
{
    [Comment("Kiln's windows and mods' windows in the game's look follow the game's own UI scale, as large as the game's menus at " +
             "any resolution and UI scale (1440p, ultrawide, 4K); Kiln's size setting applies on top. Off: the size they had before " +
             "0.2.0-dev.32.2, from the display's DPI only.")]
    public bool MatchGameUiScale { get; set; } = true;
}

/// <summary>kiln.ui.chrome v1 (kiln_ui_chrome.h). Layouts mirror the C header (sizes checked by WindowChromeTests).</summary>
internal static unsafe class ChromeNative
{
    public const string Service = "kiln.ui.chrome";

    // KilnUiChromeWindow.flags, begin's result bits
    public const uint TitleRow = 1, Close = 2, NoFrame = 4, NoMotion = 8, Silent = 16;
    public const uint Visible = 1, Closed = 2, Appearing = 4;
    // KilnUiChromeToast.state
    public const uint Waiting = 0, Entering = 1, Shown = 2, Leaving = 3, Done = 4;
    // KILN_UI_PLACE_*
    public const uint PlaceStack = 0, PlaceTopCenter = 1, PlaceTopLeft = 2, PlaceTopRight = 3;
    // KilnUiChromeToast.flags (0.2.0-dev.32.11): in, one the player clicks away; out, a left click landed on it
    // kiln-game-value: not a game value: kiln.ui.chrome ABI flag bits, mirrored from kiln_ui_chrome.h
    public const uint ToastDismiss = 1, ToastClicked = 0x10000;

    [StructLayout(LayoutKind.Sequential)]
    public struct Window
    {
        public uint Size, Flags;
        public NativeStr Caption;
        public ulong Mark;
        public uint WindowFlags;
        public float PanelAlpha;
        /// <summary>Since 0.2.0-dev.33.2 (was the reserved words): a muted suffix after the caption; empty: none.</summary>
        public NativeStr Note;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Toast
    {
        public uint Size, Tone, Place, State;
        public ulong Id;
        public NativeStr Caption, Title, Body;
        public float AgeMs, HoldMs, DelayMs;
        public uint Flags;
        public fixed uint Reserved[2];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Line
    {
        public NativeStr Text;
        public uint Color, Reserved;
        public ulong Icon;
        public NativeStr Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Options
    {
        public uint Size, MatchGameScale;
        public fixed uint Reserved[6];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeStr, Window*, uint> Begin;
        public delegate* unmanaged[Cdecl]<void> End;
        public delegate* unmanaged[Cdecl]<Toast*, uint, uint> Toasts;
        public delegate* unmanaged[Cdecl]<uint, Line*, uint, void> Hud;
        public delegate* unmanaged[Cdecl]<Options*, int> SetOptions;
        public delegate* unmanaged[Cdecl]<float> ScaleHere;
        public delegate* unmanaged[Cdecl]<uint, void> PushClassic;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HudLayout
    {
        public uint Size, Flags, Anchor;
        public float OffsetX, OffsetY, Scale;
        public UiRect Rect, Original;
        public float AppliedScale, BaseScale;
    }

    public const uint HudPlaced = 1, HudHidden = 2;

    // Keep Find() on the original v1 prefix. Check each appended pointer against the actual table size before reading it.
    public static readonly uint ToastsAvoidingMinSize = (uint)Marshal.OffsetOf<Extended>(nameof(Extended.ToastsAvoiding)) + (uint)sizeof(nint);
    public static readonly uint HudLayoutMinSize = (uint)Marshal.OffsetOf<Extended>(nameof(Extended.HudLayout)) + (uint)sizeof(nint);
    public static readonly uint HudLayoutAvoidingMinSize = (uint)sizeof(Extended);

    [StructLayout(LayoutKind.Sequential)]
    public struct Extended
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<Toast*, uint, UiRect*, uint, uint> ToastsAvoiding;
        public delegate* unmanaged[Cdecl]<uint, Line*, uint, HudLayout*, void> HudLayout;
        public delegate* unmanaged[Cdecl]<uint, Line*, uint, HudLayout*, UiRect*, uint, void> HudLayoutAvoiding;
    }

    private static Lazy<nint> _table = new(Find);

    private static nint Find()
    {
        var t = Services.Get<Table>(Service, 1);
        return t != null && t->Header.Size >= (uint)sizeof(Table) ? (nint)t : 0;
    }

    public static Table* T => (Table*)Volatile.Read(ref _table).Value;
    public static bool Available => T != null;

    internal static void ResetForTests() => Volatile.Write(ref _table, new Lazy<nint>(Find));
}

/// <summary>Kiln.Ui's use of kiln.ui.chrome: which windows wear the game look's frame, their begin and end, the scale
/// switch and Ui.Scale inside a look.</summary>
internal static unsafe class UiWindowChrome
{
    internal const string ConfigName = "game-look";

    private static int _started;
    private static ModConfig<GameLookSettings>? _config;
    private static int _handed = -1;  // the MatchGameUiScale kiln.ui has (-1: none yet)
    // the look scale of each framed window open now, innermost last: what kiln.ui.chrome records at its begin (Begin; Frame
    // drops what a frame left open)
    private static readonly List<float> OpenScales = [];

    /// <summary>Tests: the player's look in place of kiln.json's.</summary>
    internal static UiLook? LookOverride;
    /// <summary>Tests: the setting in place of the config's.</summary>
    internal static bool? MatchOverride;

    /// <summary>The player's setting (on until the config is registered).</summary>
    internal static bool MatchGameUiScale => MatchOverride ?? _config?.Value.MatchGameUiScale ?? true;

    private static UiLook PlayerLookKind => LookOverride ?? PlayerLook.Current.Kind;

    /// <summary>The look a window with this theme and style is drawn in is the game look: the player's when it is the game's
    /// (also see-through), or UiStyle.Game; never a mod's own theme (its author chose the look) or Kiln's ember look.</summary>
    internal static bool IsGameLook(UiTheme? theme, UiStyle style) =>
        theme is null && (style == UiStyle.Game || (style == UiStyle.Player && PlayerLookKind is UiLook.Game or UiLook.Translucent));

    /// <summary>The redesign's look reaches a window of <paramref name="owner"/>: Kiln's own, or a mod made for mod API 0.2.35 or
    /// later (the backdrop's line, UiBackdrop.ForOwner). A published mod made for an older one keeps the look its windows had in
    /// 0.2.0-dev.32.1: the classic game look, at the display's DPI, without the frame (<see cref="UiDraw.PushWindowLook"/>).</summary>
    internal static bool NewLookFor(ModContext? owner) => UiBackdrop.ForOwner(owner);

    /// <summary>The redesign's look reaches this window or screen: <see cref="NewLookFor(ModContext?)"/> its owner, and it did not
    /// ask for the classic look (<see cref="UiWindowOptions.ClassicLook"/>, <see cref="UiScreenOptions.ClassicLook"/>): then it is
    /// drawn as an older mod's.</summary>
    internal static bool NewLookFor(ModContext? owner, bool classic) => !classic && NewLookFor(owner);

    /// <summary>A window or screen of <paramref name="owner"/> with these looks wears the frame here: the game look, a window the
    /// redesign reaches (<see cref="NewLookFor(ModContext?, bool)"/>), kiln.ui.chrome there.</summary>
    internal static bool Wears(UiTheme? theme, UiStyle style, ModContext? owner, bool classic = false) =>
        ChromeNative.Available && IsGameLook(theme, style) && NewLookFor(owner, classic);

    /// <summary>Draws a page of <paramref name="owner"/> inside one of Kiln's own (a config page in Kiln's menu): a mod made for an
    /// older mod API than the redesign's gets the look it had there in 0.2.0-dev.32.1, the classic player's look at the DPI
    /// scale (its Ui.Scale) with the text at the size it has here; Kiln's own pages and mods made for the redesign draw in
    /// the look around them. False when the page threw (as UiModCalls.Invoke).</summary>
    internal static bool InvokeModPage(UiDraw ui, ModContext? owner, Action<UiDraw> draw, string what)
    {
        var looks = ui.LookDepth;
        UiDraw.FontScope size = default;
        if (!NewLookFor(owner))
        {
            var px = ui.Cursor.FontSize;  // the text size around it, in pixels
            if (ui.PushWindowLook(null, UiStyle.Player, owner) && px > 0 && ui.Scale is var sc && sc > 0) size = ui.FontSize(px / sc);
        }
        try
        {
            return UiModCalls.Invoke(owner, draw, ui, what);
        }
        finally
        {
            size.Dispose();
            ui.RestoreLooks(looks);
        }
    }

    /// <summary>The reading surface's opacity: the window's own BackgroundAlpha, else the player's see-through look's
    /// background, else solid.</summary>
    internal static float PanelAlpha(float? windowAlpha, UiStyle style)
    {
        if (windowAlpha is { } a && float.IsFinite(a)) return Math.Clamp(a, 0.05f, 1f);
        return style == UiStyle.Player && PlayerLookKind == UiLook.Translucent ? Math.Clamp(PlayerLook.Current.Background, 0.1f, 1f) : 1f;
    }

    /// <summary>The caption of a window's title row: its title, without ImGui's "##" id part.</summary>
    internal static string Caption(string title)
    {
        var i = title.IndexOf("##", StringComparison.Ordinal);
        return (i >= 0 ? title[..i] : title).Trim();
    }

    /// <summary>The ImGui name a framed window is begun with: only its "###" id (the caption is the chrome's, not ImGui's title
    /// bar's), so the window keeps its place and size when it gains or loses the frame.</summary>
    internal static string IdOnly(string key)
    {
        var i = key.IndexOf("###", StringComparison.Ordinal);
        return i >= 0 ? key[i..] : "###" + key;
    }

    /// <summary>Begins a framed window (after its look was pushed and its placement applied). <paramref name="mark"/>: the kiln.ui
    /// image in the title row's mark (0: Kiln's own; <see cref="UiTitleMark"/>). <paramref name="closed"/>: the close button was
    /// pressed. <paramref name="note"/>: the muted suffix after the caption (<see cref="UiWindow.TitleNote"/>).</summary>
    internal static bool Begin(string key, string caption, uint imguiFlags, bool titleRow, bool closeButton, float panelAlpha,
        out bool closed, ulong mark = 0, string? note = null)
    {
        closed = false;
        var t = ChromeNative.T;
        if (t == null) return false;
        var w = new ChromeNative.Window
        {
            Size = (uint)sizeof(ChromeNative.Window),
            Flags = (titleRow ? ChromeNative.TitleRow : 0) | (titleRow && closeButton ? ChromeNative.Close : 0),
            Caption = Utf8.Of(caption),
            Mark = mark,
            WindowFlags = imguiFlags,
            PanelAlpha = panelAlpha,
            Note = titleRow && !string.IsNullOrEmpty(note) ? Utf8.Of(note) : default,  // an older kiln.ui.chrome leaves these bytes alone
        };
        var name = Utf8.Of(IdOnly(key));
        OpenScales.Add(t->ScaleHere != null ? t->ScaleHere() : 0);  // the look around it, as kiln.ui.chrome reads it at its begin
        var r = t->Begin(name, &w);
        closed = (r & ChromeNative.Closed) != 0;
        return (r & ChromeNative.Visible) != 0;
    }

    /// <summary>The image handle of a framed window's title-row mark this frame (<see cref="UiWindowOptions.TitleMark"/>; null:
    /// Kiln's mark): 0 is Kiln's own. Render thread.</summary>
    internal static ulong MarkOf(UiWindow w) => (w.Options.TitleMark ?? UiTitleMark.KilnMark).Handle(w.Owner);

    /// <summary><see cref="MarkOf(UiWindow)"/> of a screen (<see cref="UiScreenOptions.TitleMark"/>).</summary>
    internal static ulong MarkOf(UiScreen s) => (s.Options.TitleMark ?? UiTitleMark.KilnMark).Handle(s.Owner);

    /// <summary>Ends a window <see cref="Begin"/> began (always, as ImGui's End).</summary>
    internal static void End()
    {
        var t = ChromeNative.T;
        if (OpenScales.Count > 0) OpenScales.RemoveAt(OpenScales.Count - 1);
        if (t != null) t->End();
    }

    /// <summary>Pixels per unit of kiln.ui.widgets here (its panels, rows, widths, the styled text): inside a framed window that
    /// does not draw at the game's UI scale ("Match the game's UI scale" off), the window's own scale (its Ui.Scale), elsewhere
    /// the game look's (<see cref="UiGameLook.Scale"/>). A page that lays out in pixels at another scale (Ui.Scale in a window
    /// of Kiln's ember look) turns its sizes into widget units with this one (kiln.ui's own rule, window_skin.h
    /// unit_in_window; since 0.2.0-dev.32.17). Render thread.</summary>
    internal static float WidgetScale => UnitInWindow(UiGameLook.Scale.Scale, OpenScales.Count > 0 ? OpenScales[^1] : 0) * ContentScale;

    /// <summary>The <see cref="UiWindow.ContentScale"/> of the window whose callback draws now (1: none, as everywhere else).
    /// <see cref="UiDraw.Scale"/>, <see cref="WidgetScale"/> and the sizes of styled text follow it; UiKit starts from Ui.Scale.
    /// Set around a mod window's callback and put back after it. Render thread.</summary>
    internal static float ContentScale = 1;

    /// <summary>window_skin.h unit_in_window: the game's <paramref name="unit"/> where <paramref name="window"/> (a framed
    /// window's scale, 0: none) is it within 0.1 % (the default: bit for bit), else the window's.</summary>
    internal static float UnitInWindow(float unit, float window)
    {
        if (!(float.IsFinite(window) && window > 0) || !(float.IsFinite(unit) && unit > 0)) return unit;
        return MathF.Abs(window - unit) <= unit * 1e-3f ? unit : window;
    }

    /// <summary>Ui.Scale here: the scale of the look in effect (kiln.ui.chrome's scale_here: every look is built at its own
    /// scale), else the frame's DPI scale (outside a frame, or a kiln.ui without the chrome).</summary>
    internal static float ScaleHere(float dpiScale)
    {
        var t = ChromeNative.T;
        if (t == null || t->ScaleHere == null) return dpiScale;
        var s = t->ScaleHere();
        return s > 0 && float.IsFinite(s) ? s : dpiScale;
    }

    /// <summary>Render thread, once a Kiln.Ui frame: hands the player's scale switch to kiln.ui when it changed (the game look
    /// is built with it from the next frame), and registers the config once.</summary>
    internal static void Frame()
    {
        OpenScales.Clear();
        ContentScale = 1;  // a frame never starts inside a window's callback
        var t = ChromeNative.T;
        if (t == null) return;
        Start();
        var match = MatchGameUiScale ? 1 : 0;
        if (match == _handed) return;
        var o = new ChromeNative.Options { Size = (uint)sizeof(ChromeNative.Options), MatchGameScale = (uint)match };
        if (t->SetOptions(&o) == 0) _handed = match;
    }

    private static void Start()
    {
        if (MatchOverride is not null || Interlocked.Exchange(ref _started, 1) != 0) return;
        IDisposable? once = null;
        once = ServiceTick.Add("kiln game look setting", (in TickInfo _) =>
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
            _config = Config.Find(ConfigName + "-client") as ModConfig<GameLookSettings> ??
                      Config.Register<GameLookSettings>(ConfigKind.Client, ConfigName);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Warn, $"game-look-client.json unavailable ({e.Message}): Kiln's windows follow the game's UI scale (the default)");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>Tests: forget what was handed to kiln.ui and the overrides.</summary>
    internal static void ResetForTests()
    {
        _handed = -1;
        LookOverride = null;
        MatchOverride = null;
        OpenScales.Clear();
        ContentScale = 1;
        ChromeNative.ResetForTests();
    }
}

public sealed unsafe partial class UiDraw
{
    /// <summary>Inside a window or screen that asked for the classic look (<see cref="UiWindowOptions.ClassicLook"/>): its
    /// callback's own <see cref="Look(UiStyle)"/> gets the classic look too, as an older mod's does (render thread).</summary>
    internal bool ClassicHere { get; set; }

    /// <summary>Pushes the look a window or panel of <paramref name="owner"/> is drawn in: a mod made for an older mod API than the
    /// redesign's (or a window that asked for it: <paramref name="classic"/>, <see cref="UiWindowOptions.ClassicLook"/>) keeps the
    /// classic game look where it asked for the game's or the player's (kiln.ui.chrome's push_classic; Ui.Scale inside is the
    /// display's DPI scale again), everything else <see cref="PushLookRaw"/>. True when something was pushed.</summary>
    internal bool PushWindowLook(UiTheme? theme, UiStyle style, ModContext? owner, bool classic = false)
    {
        var t = ChromeNative.T;
        if (theme is null && style != UiStyle.Kiln && !UiWindowChrome.NewLookFor(owner, classic || ClassicHere) && UiNative.HasGameUi &&
            t != null && t->PushClassic != null)
        {
            t->PushClassic((uint)style);
            LookPushed();
            return true;
        }
        return PushLookRaw(theme, style);
    }
}
