// SPDX-License-Identifier: MIT
// The game look's frame, toasts and HUD lines from Kiln.Ui's side (0.2.0-dev.32.2; UiWindowChrome.cs, UiToastsLook.cs,
// UiHudLook.cs over kiln.ui.chrome, kiln_ui_chrome.h): the layouts against the C header, which windows wear the frame, the
// surface's opacity, the caption and ImGui name, the backdrop opt-out, a toast's title and body, places and captions, the
// scale switch handed to kiln.ui once per change, Ui.Scale following the look in effect, and the toasts handed over with
// their stagger kept and the gone ones dropped. No game: a fake kiln.ui.chrome table.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // UiWindowOptions.Backdrop is experimental

namespace Kiln.WindowChromeTests;

[Collection(UiSerial.Name)]
public sealed unsafe class WindowChromeTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly ChromeNative.Table* _table;

    private static readonly List<uint> Options = [];
    private static float _scale;
    private static readonly List<(string Caption, string Title, string Body, uint Place, uint Tone, float Age, float Hold, float Delay)> Seen = [];
    private static readonly List<uint> ToastFlags = [];
    private static bool _clickOnDismiss;
    private static readonly List<(uint Anchor, string Text, uint Color)> HudLines = [];
    private static readonly List<(ulong Icon, string Value)> HudParts = [];
    private static readonly List<(string Name, string Caption, uint Flags, uint WindowFlags, float Alpha)> Begun = [];
    private static readonly List<ulong> Marks = [];
    private static readonly List<string> Notes = [];
    private static readonly List<string> ImGuiTitles = [];
    private static ulong _nextImage = 700;
    private static uint _beginResult;
    private static int _ends;
    private static readonly List<uint> Classic = [];
    private static readonly List<uint> Styles = [];
    private static readonly List<float> FontSizes = [];
    private static int _fontPops;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PushFontSize(float size) => FontSizes.Add(size);

    private static readonly List<uint> ImGuiBegun = [];

    // kiln.ui's own window begin (a window drawn without the chrome): visible, its flags recorded
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte KilnBegin(NativeStr title, byte* open, uint flags)
    {
        ImGuiBegun.Add(flags);
        ImGuiTitles.Add(title.ToString());
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PopFontSize() => _fontPops++;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PushClassic(uint style) => Classic.Add(style);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PushStyle(uint style) => Styles.Add(style);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetOptions(ChromeNative.Options* o)
    {
        Options.Add(o->MatchGameScale);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float ScaleHere() => _scale;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Begin(NativeStr name, ChromeNative.Window* w)
    {
        Begun.Add((name.ToString(), w->Caption.ToString(), w->Flags, w->WindowFlags, w->PanelAlpha));
        Notes.Add(w->Note.ToString());
        Marks.Add(w->Mark);
        return _beginResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void End() => _ends++;

    // the native side's stagger stand-in: 160 ms after the one before; the second one listed is gone
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Toasts(ChromeNative.Toast* list, uint n)
    {
        for (var i = 0; i < n; i++)
        {
            ref var e = ref list[i];
            Seen.Add((e.Caption.ToString(), e.Title.ToString(), e.Body.ToString(), e.Place, e.Tone, e.AgeMs, e.HoldMs, e.DelayMs));
            ToastFlags.Add(e.Flags);
            if (e.DelayMs < 0) e.DelayMs = 160 * i;
            e.State = i == 1 && !_clickOnDismiss ? ChromeNative.Done : ChromeNative.Shown;
            // kiln.ui.chrome's click on a toast the player clicks away (window_skin.h toast_clicked)
            if (_clickOnDismiss && (e.Flags & ChromeNative.ToastDismiss) != 0) e.Flags |= ChromeNative.ToastClicked;
        }
        return n - 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Hud(uint anchor, ChromeNative.Line* lines, uint n)
    {
        for (var i = 0; i < n; i++)
        {
            HudLines.Add((anchor, lines[i].Text.ToString(), lines[i].Color));
            HudParts.Add((lines[i].Icon, lines[i].Value.ToString()));
        }
    }

    public WindowChromeTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        FakeUiTable.Table->Base.Base.Base.PushStyle = &PushStyle;  // kiln.ui's push_style, recorded
        FakeUiTable.Table->Base.PushFontSize = &PushFontSize;
        FakeUiTable.Table->Base.PopFontSize = &PopFontSize;
        _table = (ChromeNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ChromeNative.Extended));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(ChromeNative.Table), Version = 1 };
        _table->Begin = &Begin;
        _table->End = &End;
        _table->Toasts = &Toasts;
        _table->Hud = &Hud;
        _table->SetOptions = &SetOptions;
        _table->ScaleHere = &ScaleHere;
        _table->PushClassic = &PushClassic;
        FakeUiTable.Other[ChromeNative.Service] = (nint)_table;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiWindowChrome.ResetForTests();
        Options.Clear();
        Seen.Clear();
        ToastFlags.Clear();
        _clickOnDismiss = false;
        HudLines.Clear();
        HudParts.Clear();
        Begun.Clear();
        Marks.Clear();
        Notes.Clear();
        ImGuiTitles.Clear();
        ModIcons.ResetForTests();
        Classic.Clear();
        Styles.Clear();
        FontSizes.Clear();
        _fontPops = 0;
        _scale = 0;
        _beginResult = ChromeNative.Visible;
        _ends = 0;
    }

    public void Dispose()
    {
        ModIcons.ResetForTests();
        Backend.Current = _previous;
        UiWindowChrome.ResetForTests();
        UiNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_table);
    }

    private static int _hudFocus;
    private static HudScreen _hudScreen;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PanelScreen(UiNative.Screen* s)
    {
        s->UiState = (byte)GameUiState.Play;
        s->HudScreen = (byte)_hudScreen;
        s->Frame = 41;
        s->Available = 1;
        return UiNative.Ok;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FocusHudWindow() => _hudFocus++;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HudTick(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void> tick, void* user, ulong* handle)
    {
        *handle = 1;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HudTake(ulong owner, UiNative.Share* share, delegate* unmanaged[Cdecl]<ulong, uint, void*, void> end,
        void* user, ulong* handle)
    {
        *handle = 2;
        return owner == 0 ? 0 : -1;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HudEnd(ulong handle) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HudSet(ulong handle, UiNative.Share* share) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HudList(UiNative.ShareInfo* rows, uint count, uint size, uint* total) => 0;

    [Fact]
    public void HudMouse_pad_gives_one_existing_panel_focus_once_and_only_the_participants_take_input()
    {
        Backend.Current = new HudReflectionBackend(Backend.Current, FakeHudTypes.Default);
        UiNative.ResetForTests();
        _hudScreen = HudScreen.InGame;
        FakeUiTable.Table->Base.Base.Base.GetScreen = &PanelScreen;
        var input = new UiNative.InputTable
        {
            Header = new ServiceHeader { Size = (uint)sizeof(UiNative.InputTable), Version = 1 },
            ShareTake = &HudTake, ShareEnd = &HudEnd, ShareSet = &HudSet, ShareList = &HudList,
        };
        FakeUiTable.Table->Base.Base.Base.SetNextWindowFocus = &FocusHudWindow;
        FakeUiTable.Table->Base.Base.Base.SubscribeUiTick = &HudTick;
        UiNative.SetInputForTests(&input);
        _hudFocus = 0;
        UiWindowChrome.LookOverride = UiLook.Game;
        var ui = UiEngine.DrawContext;
        ui.Frame = new UiNative.Frame { DpiScale = 1, Number = 41 };
        using var key = HudMouseKey.Register();
        static bool Pad(bool down) => UiEngine.Key(new UiNative.Key
        {
            Size = 20, Vk = PadKeys.RS, Mods = (uint)KeyMods.PadLS, Down = (byte)(down ? 1 : 0),
        });
        try
        {
            Assert.False(Pad(true));
            var options = new UiWindowOptions { Interactive = false, HudMouse = true };
            using var plain = UiEngine.AddWindow(new UiWindow("Gauge", _ => { }, options with { HudMouse = false }, null));
            using var a = UiEngine.AddWindow(new UiWindow("Notes", _ => { }, options, null));
            using var b = UiEngine.AddWindow(new UiWindow("Supplies", _ => { }, options, null));
            Assert.True(Pad(true));
            Assert.False(Kiln.Hud.MouseActive);
            UiKeyDispatch.Drain();
            Assert.True(Kiln.Hud.MouseActive);
            UiEngine.DrawWindow(ui, plain);
            Assert.Equal(ImGuiFlags.NoInputs, Begun[^1].WindowFlags & ImGuiFlags.NoInputs);
            Assert.Equal(0, _hudFocus);
            UiEngine.DrawWindow(ui, a);
            Assert.Equal(0u, Begun[^1].WindowFlags & ImGuiFlags.NoInputs);
            UiEngine.DrawWindow(ui, b);
            Assert.Equal(0u, Begun[^1].WindowFlags & ImGuiFlags.NoInputs);
            UiEngine.DrawWindow(ui, a);
            Assert.Equal(1, _hudFocus);
            Pad(false);
            UiKeyDispatch.Drain();
            Assert.False(Kiln.Hud.MouseActive);
            _hudScreen = HudScreen.InGameMenu;
            Assert.False(Pad(true));
            UiEngine.DrawWindow(ui, b);
            Assert.Equal(ImGuiFlags.NoInputs, Begun[^1].WindowFlags & ImGuiFlags.NoInputs);
        }
        finally
        {
            UiNative.SetInputForTests(null);
        }
    }

    [Fact]
    public void The_layouts_are_the_c_headers()
    {
        Assert.Equal(56, sizeof(ChromeNative.Window));
        Assert.Equal(96, sizeof(ChromeNative.Toast));
        Assert.Equal(48, sizeof(ChromeNative.Line));
        Assert.Equal(24, (int)Marshal.OffsetOf<ChromeNative.Line>(nameof(ChromeNative.Line.Icon)));
        Assert.Equal(32, (int)Marshal.OffsetOf<ChromeNative.Line>(nameof(ChromeNative.Line.Value)));
        Assert.Equal(32, sizeof(ChromeNative.Options));
        Assert.Equal(8 + 7 * 8, sizeof(ChromeNative.Table));
        Assert.Equal(88, sizeof(ChromeNative.Extended));
        Assert.Equal(64, (int)Marshal.OffsetOf<ChromeNative.Extended>(nameof(ChromeNative.Extended.ToastsAvoiding)));
        Assert.Equal(72, (int)Marshal.OffsetOf<ChromeNative.Extended>(nameof(ChromeNative.Extended.HudLayout)));
        Assert.Equal(80, (int)Marshal.OffsetOf<ChromeNative.Extended>(nameof(ChromeNative.Extended.HudLayoutAvoiding)));
        Assert.Equal(64, sizeof(ChromeNative.HudLayout));
        Assert.Equal(16, sizeof(UiRect));
        Assert.Equal(24, (int)Marshal.OffsetOf<ChromeNative.HudLayout>(nameof(ChromeNative.HudLayout.Rect)));
        Assert.Equal(24, (int)Marshal.OffsetOf<ChromeNative.Window>(nameof(ChromeNative.Window.Mark)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ChromeNative.Toast>(nameof(ChromeNative.Toast.Id)));
        Assert.Equal(72, (int)Marshal.OffsetOf<ChromeNative.Toast>(nameof(ChromeNative.Toast.AgeMs)));
        Assert.Equal(80, (int)Marshal.OffsetOf<ChromeNative.Toast>(nameof(ChromeNative.Toast.DelayMs)));
        Assert.Equal(84, (int)Marshal.OffsetOf<ChromeNative.Toast>(nameof(ChromeNative.Toast.Flags)));
        // kiln_ui_chrome.h KILN_UI_TOAST_DISMISS, KILN_UI_TOAST_CLICKED
        var header = File.ReadAllText(Path.Combine(RepoRoot(), "native", "core", "abi", "services", "kiln_ui_chrome.h"));
        Assert.Matches(@"KILN_UI_TOAST_DISMISS = 1u,", header);
        Assert.Matches(@"KILN_UI_TOAST_CLICKED = 0x10000u,", header);
        Assert.Equal((1u, 0x10000u), (ChromeNative.ToastDismiss, ChromeNative.ToastClicked));
    }

    /// <summary>(0.2.0-dev.33.2, issue 270) A window's title changes from the next frame and its muted note is handed to
    /// kiln.ui.chrome beside the caption (null or empty: none); the ImGui id, which holds the window's place and size, stays.
    /// Where the window does not wear the frame the title bar reads "title · note".</summary>
    [Fact]
    public void A_window_s_title_and_note_change_on_the_next_frame_and_the_note_reaches_the_frame()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        var ui = UiEngine.DrawContext;
        ui.Frame = new UiNative.Frame { DpiScale = 1, Number = 41 };
        var w = UiEngine.AddWindow(new UiWindow("Perennial Crops", _ => { }, new UiWindowOptions(), Mod("crops", new Version(0, 2, 56))));
        try
        {
            Assert.Equal("Perennial Crops", w.Title);
            Assert.Null(w.TitleNote);
            UiEngine.DrawWindow(ui, w);
            w.Title = "Perennial Crops - Restart Needed";
            w.TitleNote = "restart needed";
            Assert.Single(Begun);  // nothing drawn yet: it applies on the next frame
            UiEngine.DrawWindow(ui, w);
            w.TitleNote = "";  // empty clears it
            Assert.Null(w.TitleNote);
            UiEngine.DrawWindow(ui, w);
            w.TitleNote = "again";
            w.TitleNote = null;
            UiEngine.DrawWindow(ui, w);

            Assert.Equal(["Perennial Crops", "Perennial Crops - Restart Needed", "Perennial Crops - Restart Needed", "Perennial Crops - Restart Needed"],
                Begun.Select(b => b.Caption));
            Assert.Equal(["", "restart needed", "", ""], Notes);
            // one ImGui id for all of them: the window keeps its place and size
            Assert.Single(Begun.Select(b => UiWindowChrome.IdOnly(b.Name)).Distinct());
            Assert.Throws<ArgumentNullException>(() => w.Title = null!);
            Assert.Equal("Perennial Crops - Restart Needed", w.Title);
        }
        finally
        {
            w.Dispose();
        }
        // the classic look has ImGui's own title bar: the note follows the title there, the ImGui id stays
        FakeUiTable.Table->Base.Base.Base.Begin = &KilnBegin;
        var classic = UiEngine.AddWindow(new UiWindow("Fixed", _ => { }, new UiWindowOptions { ClassicLook = true }, Mod("crops", new Version(0, 2, 56))));
        try
        {
            UiEngine.DrawWindow(ui, classic);
            classic.TitleNote = "restart needed";
            UiEngine.DrawWindow(ui, classic);
            classic.Title = "Fixed 2";
            UiEngine.DrawWindow(ui, classic);
            Assert.Equal(3, ImGuiTitles.Count);
            Assert.StartsWith("Fixed###kiln.w", ImGuiTitles[0]);
            Assert.StartsWith("Fixed · restart needed###kiln.w", ImGuiTitles[1]);
            Assert.StartsWith("Fixed 2 · restart needed###kiln.w", ImGuiTitles[2]);
            Assert.Single(ImGuiTitles.Select(t => t[t.IndexOf("###", StringComparison.Ordinal)..]).Distinct());
        }
        finally
        {
            classic.Dispose();
        }
    }

    /// <summary>The note's word in the layout: the frame's window record has room for it where the reserved words were.</summary>
    [Fact]
    public void The_window_record_carries_the_note_where_the_reserved_words_were()
    {
        Assert.Equal(40, (int)Marshal.OffsetOf<ChromeNative.Window>(nameof(ChromeNative.Window.Note)));
        var header = File.ReadAllText(Path.Combine(RepoRoot(), "native", "core", "abi", "services", "kiln_ui_chrome.h"));
        Assert.Matches(@"KilnStr note;", header);
        Assert.DoesNotMatch(@"uint32_t reserved\[4\];\s*\} KilnUiChromeWindow;", header);
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    /// <summary>(0.2.0-dev.32.11, notice-dup) a toast the player clicks away goes to kiln.ui.chrome flagged, its hold rolling
    /// a day ahead of its age (no timer) while an everyday one keeps its seconds; a click kiln.ui.chrome saw on it dismisses
    /// it, and from then on it is held only to the moment of the click (it leaves) and no longer flagged.</summary>
    [Fact]
    public void A_toast_the_player_clicks_away_is_flagged_held_and_dismissed_by_a_click_on_it()
    {
        var now = new DateTime(2026, 12, 2, 18, 0, 0, DateTimeKind.Utc);
        var items = new List<ToastItem>
        {
            new("Kiln: 3 mods did not start.\nA, B, C\nSee Mods.", ToastKind.Warning, 12, HudAnchor.BottomRight, now, dismiss: true),
            new("Altar pinned", ToastKind.Success, 3, HudAnchor.BottomRight, now),
        };
        Assert.DoesNotContain(items[0], UiToastsLook.Draw(items, now.AddMinutes(5)));  // five minutes on: still there (no click yet)
        Assert.Equal(new[] { ChromeNative.ToastDismiss, 0u }, ToastFlags);
        Assert.Equal((TimeSpan.FromDays(1) + TimeSpan.FromMinutes(5)).TotalMilliseconds, Seen[0].Hold, 1);
        Assert.Equal(3000f, Seen[1].Hold);
        Assert.Null(items[0].DismissedAt);
        _clickOnDismiss = true;
        var at = now.AddMinutes(6);
        UiToastsLook.Draw(items, at);
        Assert.Equal(at, items[0].DismissedAt);
        Assert.Null(items[1].DismissedAt);  // an everyday toast is never dismissed by a click
        ToastFlags.Clear();
        Seen.Clear();
        _clickOnDismiss = false;
        UiToastsLook.Draw(items, at.AddMilliseconds(100));
        Assert.Equal(new[] { 0u, 0u }, ToastFlags);  // no close mark while it leaves
        Assert.Equal((at - now).TotalMilliseconds - items[0].DelayMs, Seen[0].Hold, 1);  // it leaves from the click
    }

    [Fact]
    public void Windows_in_the_game_look_wear_the_frame_and_others_keep_theirs()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        Assert.True(UiWindowChrome.Wears(null, UiStyle.Player, null));
        Assert.True(UiWindowChrome.Wears(null, UiStyle.Game, null));
        Assert.False(UiWindowChrome.Wears(null, UiStyle.Kiln, null));  // the mod chose Kiln's ember look
        UiWindowChrome.LookOverride = UiLook.Translucent;           // the game's look, see-through: the frame too
        Assert.True(UiWindowChrome.Wears(null, UiStyle.Player, null));
        UiWindowChrome.LookOverride = UiLook.Kiln;                  // the player chose Kiln's ember look
        Assert.False(UiWindowChrome.Wears(null, UiStyle.Player, null));
        Assert.True(UiWindowChrome.Wears(null, UiStyle.Game, null));      // a window asking for the game look still gets it
        UiWindowChrome.LookOverride = UiLook.Theme;
        Assert.False(UiWindowChrome.Wears(null, UiStyle.Player, null));
        // without kiln.ui.chrome (an older kiln.ui): as before
        UiWindowChrome.LookOverride = UiLook.Game;
        FakeUiTable.Other.Remove(ChromeNative.Service);
        ChromeNative.ResetForTests();
        Assert.False(UiWindowChrome.Wears(null, UiStyle.Player, null));
        Assert.True(UiWindowChrome.IsGameLook(null, UiStyle.Player));
    }

    [Fact]
    public void The_surface_is_solid_unless_the_window_or_the_player_wants_it_see_through()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        Assert.Equal(1f, UiWindowChrome.PanelAlpha(null, UiStyle.Player));
        Assert.Equal(0.6f, UiWindowChrome.PanelAlpha(0.6f, UiStyle.Player));
        Assert.Equal(0.05f, UiWindowChrome.PanelAlpha(0f, UiStyle.Player));  // never invisible
        Assert.Equal(1f, UiWindowChrome.PanelAlpha(float.NaN, UiStyle.Player));
        Assert.Equal(1f, UiWindowChrome.PanelAlpha(3f, UiStyle.Player));
        UiWindowChrome.LookOverride = UiLook.Translucent;
        Assert.InRange(UiWindowChrome.PanelAlpha(null, UiStyle.Player), 0.1f, 1f);
        Assert.Equal(1f, UiWindowChrome.PanelAlpha(null, UiStyle.Game));  // an explicit game look stays solid
    }

    [Fact]
    public void The_caption_is_the_title_and_imgui_gets_only_the_id()
    {
        Assert.Equal("Altar ledger", UiWindowChrome.Caption("Altar ledger"));
        Assert.Equal("Altar ledger", UiWindowChrome.Caption("Altar ledger##two"));
        Assert.Equal("", UiWindowChrome.Caption("###only.id"));
        Assert.Equal("###kiln.w7", UiWindowChrome.IdOnly("Altar ledger###kiln.w7"));
        Assert.Equal("###kiln.screen3", UiWindowChrome.IdOnly("World setup###kiln.screen3"));
        Assert.Equal("###plain", UiWindowChrome.IdOnly("plain"));
    }

    [Fact]
    public void Begin_hands_the_caption_flags_and_surface_and_reports_the_close_button()
    {
        Assert.True(UiWindowChrome.Begin("Altar ledger###kiln.w7", "Altar ledger", 1u << 6, titleRow: true, closeButton: true, 0.8f, out var closed));
        Assert.False(closed);
        var b = Assert.Single(Begun);
        Assert.Equal("###kiln.w7", b.Name);
        Assert.Equal("Altar ledger", b.Caption);
        Assert.Equal(ChromeNative.TitleRow | ChromeNative.Close, b.Flags);
        Assert.Equal(1u << 6, b.WindowFlags);
        Assert.Equal(0.8f, b.Alpha);
        UiWindowChrome.End();
        Assert.Equal(1, _ends);
        // the close button pressed; a window without a title row has no close button
        _beginResult = ChromeNative.Visible | ChromeNative.Closed;
        Assert.True(UiWindowChrome.Begin("x###a", "x", 0, titleRow: true, closeButton: true, 1, out closed));
        Assert.True(closed);
        _beginResult = 0;
        Assert.False(UiWindowChrome.Begin("x###b", "x", 0, titleRow: false, closeButton: true, 1, out closed));
        Assert.Equal(0u, Begun[^1].Flags);
    }

    [Fact]
    public void A_window_opts_out_of_the_backdrop()
    {
        var keep = new UiWindowOptions();
        Assert.True(keep.Backdrop);  // the default: the world calms while the window takes input
        Assert.False(new UiWindow("Ledger", _ => { }, keep, null).NoBackdrop);
        // the option is the backdrop's hook (UiBackdrop.cs): set when the window is made, before its first frame
        var utility = new UiWindow("Map pins", _ => { }, new UiWindowOptions { Backdrop = false }, null);
        Assert.True(utility.NoBackdrop);
        Assert.False(UiBackdrop.Wanted([utility], []));
    }

    private static ModContext Mod(string id, Version? builtFor)
    {
        var m = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());
        m.BuiltForApi = builtFor;
        return m;
    }

    [Fact]
    public void A_mod_made_for_an_older_mod_api_keeps_the_look_its_windows_had()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        var old = Mod("old-editor", new Version(0, 2, 34));
        var unknown = Mod("no-api", null);
        var current = Mod("new-ledger", new Version(0, 2, 35));
        // the frame: Kiln's own windows and mods made for the redesign's mod API (the backdrop's line, UiBackdrop.Since)
        Assert.True(UiWindowChrome.Wears(null, UiStyle.Player, null));
        Assert.True(UiWindowChrome.Wears(null, UiStyle.Player, current));
        Assert.False(UiWindowChrome.Wears(null, UiStyle.Player, old));
        Assert.False(UiWindowChrome.Wears(null, UiStyle.Game, unknown));
        // their look: the classic game look (kiln.ui.chrome's push_classic) where they asked for the game's or the player's
        var ui = new UiDraw();
        ui.Frame = new UiNative.Frame { DpiScale = 1, Number = 7 };
        Assert.True(ui.PushWindowLook(null, UiStyle.Player, old));
        Assert.True(ui.PushWindowLook(null, UiStyle.Game, unknown));
        Assert.Equal(new uint[] { 2, 1 }, Classic);
        Assert.Equal(2, ui.LookDepth);  // counted as looks: Kiln takes them off as any other
        // Kiln's ember look, a mod's own theme or a mod made for the redesign: as before (kiln.ui's push_style)
        Assert.True(ui.PushWindowLook(null, UiStyle.Kiln, old));
        Assert.True(ui.PushWindowLook(null, UiStyle.Player, current));
        Assert.True(ui.PushWindowLook(null, UiStyle.Player, null));
        Assert.Equal(new uint[] { 2, 1 }, Classic);
        Assert.Equal(new uint[] { 0, 2, 2 }, Styles);
        ui.RestoreLooks(0);
    }

    [Fact]
    public void An_older_mods_own_look_switch_gives_the_classic_look()
    {
        // ui.Look(UiStyle.Game) inside a mod made for an older mod API: the game look it had (push_classic), not the redesign's
        var old = Mod("old-editor", new Version(0, 2, 34));
        var current = Mod("new-ledger", new Version(0, 2, 35));
        var ui = UiEngine.DrawContext;  // a scope ends the look on the engine's UiDraw
        ui.Frame = new UiNative.Frame { DpiScale = 1, Number = 11 };
        var outer = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = old;
            using (ui.Look(UiStyle.Game)) { }
            using (ui.Look(UiStyle.Kiln)) { }
            ModContext.CurrentMod = current;
            using (ui.Look(UiStyle.Game)) { }
            ModContext.CurrentMod = null;  // Kiln's own
            using (ui.Look(UiStyle.Player)) { }
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
        Assert.Equal(new uint[] { 1 }, Classic);
        Assert.Equal(new uint[] { 0, 1, 2 }, Styles);
        Assert.Equal(0, ui.LookDepth);
    }

    [Fact]
    public void A_window_or_screen_that_asks_for_the_classic_look_is_drawn_as_an_older_mods()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        var current = Mod("fixed-panel", new Version(0, 2, 35));
        var ui = UiEngine.DrawContext;
        ui.Frame = new UiNative.Frame { DpiScale = 1.25f, Number = 21 };
        _scale = 1.25f;  // the classic look's Ui.Scale: the DPI scale (kiln.ui.chrome's scale_here answers the look pushed)
        FakeUiTable.Table->Base.Base.Base.Begin = &KilnBegin;
        ImGuiBegun.Clear();
        var lookInside = new List<int>();
        float scaleInside = 0;
        Action<UiDraw> draw = d =>
        {
            scaleInside = d.Scale;
            lookInside.Add(Classic.Count);
            using (d.Look(UiStyle.Game)) lookInside.Add(Classic.Count);  // the callback's own look switch: classic too
        };
        // the option off: the redesign's look and frame (push_style, kiln.ui.chrome's begin)
        Assert.False(new UiWindowOptions().ClassicLook);
        Assert.False(new UiScreenOptions().ClassicLook);
        var framed = UiEngine.AddWindow(new UiWindow("Ledger", draw, new UiWindowOptions(), current));
        try
        {
            UiEngine.DrawWindow(ui, framed);
            Assert.Single(Begun);
            Assert.Empty(Classic);
            Assert.Equal(new uint[] { 2, 1 }, Styles);
        }
        finally
        {
            framed.Dispose();
        }
        // ClassicLook: push_classic as for an older mod, ImGui's own window (no chrome begin), its ui.Look classic too
        Styles.Clear();
        lookInside.Clear();
        var classic = UiEngine.AddWindow(new UiWindow("Fixed", draw, new UiWindowOptions { ClassicLook = true }, current));
        try
        {
            UiEngine.DrawWindow(ui, classic);
            Assert.Single(Begun);                       // still the one from before: no chrome begin
            Assert.Single(ImGuiBegun);                  // ImGui's own window, as an older mod's
            Assert.Equal(new uint[] { 2, 1 }, Classic);  // the classic player's look, then the callback's classic game look
            Assert.Empty(Styles);
            Assert.Equal(new[] { 1, 2 }, lookInside);
            Assert.Equal(1.25f, scaleInside);
            Assert.False(ui.ClassicHere);  // only inside its callback
            Assert.Equal(0, ui.LookDepth);
        }
        finally
        {
            classic.Dispose();
        }
        // the same for a screen
        Classic.Clear();
        var screen = UiEngine.AddScreen(new UiScreen("Fixed screen", draw,
            new UiScreenOptions { ClassicLook = true, DimBackground = false }, current));
        try
        {
            screen.Open();
            UiEngine.DrawScreens(ui);
            Assert.Single(Begun);
            Assert.Equal(new uint[] { 2, 1 }, Classic);
            Assert.Empty(Styles);
        }
        finally
        {
            screen.Close();
            screen.Dispose();
        }
        // a window the player only looks at: no mouse and no keyboard or pad focus (ImGui 1.93's NoInputs), never the unsaved
        // bullet, framed or not; no close button in its title row
        ImGuiBegun.Clear();
        var hudWindow = UiEngine.AddWindow(new UiWindow("Gauge", _ => { }, new UiWindowOptions { Interactive = false, ClassicLook = true }, current));
        var hudFramed = UiEngine.AddWindow(new UiWindow("Gauge 2", _ => { }, new UiWindowOptions { Interactive = false }, current));
        try
        {
            UiEngine.DrawWindow(ui, hudWindow);
            UiEngine.DrawWindow(ui, hudFramed);
            Assert.Equal(ImGuiFlags.NoInputs, ImGuiBegun.Single() & ImGuiFlags.NoInputs);
            Assert.Equal(0u, ImGuiBegun.Single() & (ImGuiFlags.UnsavedDocument | (1u << 19)));
            Assert.Equal(ImGuiFlags.NoInputs, Begun[^1].WindowFlags & ImGuiFlags.NoInputs);
            Assert.Equal(0u, Begun[^1].WindowFlags & (ImGuiFlags.UnsavedDocument | (1u << 19)));
            Assert.Equal(ChromeNative.TitleRow, Begun[^1].Flags);
        }
        finally
        {
            hudWindow.Dispose();
            hudFramed.Dispose();
        }
        // with a theme or Kiln's look the option changes nothing (drawn as they always were)
        Classic.Clear();
        Assert.True(ui.PushWindowLook(null, UiStyle.Kiln, current, classic: true));
        Assert.Empty(Classic);
        Assert.False(UiWindowChrome.Wears(null, UiStyle.Player, current, classic: true));
        Assert.True(UiWindowChrome.Wears(null, UiStyle.Player, current, classic: false));
        ui.RestoreLooks(0);
    }

    [Fact]
    public void An_older_mods_config_page_keeps_its_look_scale_and_text_size_inside_kilns_menu()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        var old = Mod("old-editor", new Version(0, 2, 34));
        var current = Mod("new-ledger", new Version(0, 2, 35));
        var ui = new UiDraw();
        ui.Frame = new UiNative.Frame { DpiScale = 1.25f, Number = 13 };
        _scale = 1.25f;  // the classic look is at the DPI scale: its Ui.Scale
        float seenScale = 0;
        ModContext? seenMod = null;
        Assert.True(UiWindowChrome.InvokeModPage(ui, old, d =>
        {
            seenScale = d.Scale;
            seenMod = ModContext.CurrentMod;
        }, "config page old-editor"));
        Assert.Equal(new uint[] { 2 }, Classic);         // the classic player's look, as Kiln's menu had in 0.2.0-dev.32.1
        Assert.Equal(new[] { 16f / 1.25f }, FontSizes);  // the text at the size around it (16 px): 16 px again at its scale
        Assert.Equal(1, _fontPops);
        Assert.Equal(1.25f, seenScale);
        Assert.Same(old, seenMod);
        Assert.Equal(0, ui.LookDepth);                   // taken off after the page
        // Kiln's own pages and a mod made for the redesign: in the look around them
        Assert.True(UiWindowChrome.InvokeModPage(ui, current, _ => { }, "config page new-ledger"));
        Assert.True(UiWindowChrome.InvokeModPage(ui, null, _ => { }, "config page kiln"));
        Assert.Single(Classic);
        Assert.Single(FontSizes);
        // a page that throws: false, and its look and text size still go
        Assert.False(UiWindowChrome.InvokeModPage(ui, old, _ => throw new InvalidOperationException("page"), "config page old-editor"));
        Assert.Equal(2, _fontPops);
        Assert.Equal(0, ui.LookDepth);
    }

    [Fact]
    public void An_older_mods_page_in_the_settings_form_sees_what_the_mod_managers_details_give_it()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        var old = Mod("old-pages", new Version(0, 2, 34));
        var ui = new UiDraw();
        ui.Frame = new UiNative.Frame { DpiScale = 1.25f, Number = 13 };
        _scale = 1.25f;  // the classic look is at the DPI scale: the Ui.Scale its page had in 0.2.0-dev.32.1
        var seen = new List<(float Scale, ModContext? Mod)>();
        var previous = HostAccess.Current;
        HostAccess.Current = old;
        IDisposable page;
        try { page = UiEngine.AddConfigPage("old-pages", d => seen.Add((d.Scale, ModContext.CurrentMod))); }
        finally { HostAccess.Current = previous; }
        try
        {
            UiEngine.DrawConfig(ui, "old-pages", 1, (_, _, _) => { });  // the mod manager's details (the 32.1 config screen)
            using (ui.TokenLook()) UiEngine.DrawConfigPages(ui, "old-pages");  // the Settings form, in the token look
            Assert.Equal(2, seen.Count);
            Assert.Equal(seen[0], seen[1]);
            Assert.Equal(1.25f, seen[1].Scale);
            Assert.Same(old, seen[1].Mod);
            Assert.Equal(new uint[] { 2, 2 }, Classic);  // the classic player's look both times
            Assert.Equal(0, ui.LookDepth);
        }
        finally
        {
            page.Dispose();
        }
    }

    [Fact]
    public void The_scale_switch_goes_to_kiln_ui_once_per_change()
    {
        UiWindowChrome.MatchOverride = true;
        UiWindowChrome.Frame();
        UiWindowChrome.Frame();
        Assert.Equal(new uint[] { 1 }, Options);
        UiWindowChrome.MatchOverride = false;  // the player keeps the DPI rule
        UiWindowChrome.Frame();
        UiWindowChrome.Frame();
        Assert.Equal(new uint[] { 1, 0 }, Options);
    }

    [Fact]
    public void Ui_scale_is_the_look_in_effect_or_the_dpi_scale()
    {
        var ui = new UiDraw();
        ui.Frame = new UiNative.Frame { DpiScale = 1.25f };
        _scale = 2;  // inside a game-look window at 4K: the game's scale
        Assert.Equal(2f, ui.Scale);
        _scale = 0;  // outside a frame
        Assert.Equal(1.25f, ui.Scale);
        _scale = float.NaN;
        Assert.Equal(1.25f, ui.Scale);
        FakeUiTable.Other.Remove(ChromeNative.Service);  // an older kiln.ui
        ChromeNative.ResetForTests();
        _scale = 2;
        Assert.Equal(1.25f, ui.Scale);
    }

    [Fact]
    public void The_widgets_scale_is_a_framed_windows_own_where_it_is_not_the_games()
    {
        // kiln.ui's rule (window_skin.h unit_in_window, 0.2.0-dev.32.17): a page sizes its panels and rows from Ui.Scale, and
        // kiln.ui.widgets draws them at the framed window's scale; no kiln.ui.theme here: the game's scale is 1
        Assert.Equal(1f, UiWindowChrome.WidgetScale);  // outside any framed window: the game's
        _scale = 1.5f;  // "Match the game's UI scale" off at Windows 150 %: the window's look at the display's DPI
        Assert.True(UiWindowChrome.Begin("Creative###creative", "Creative", 0, titleRow: true, closeButton: true, 1, out _));
        Assert.Equal(1.5f, UiWindowChrome.WidgetScale);
        _scale = 2;  // a framed window begun inside it: its own, then the outer one's again
        _beginResult = 0;  // not visible: its end still comes (as ImGui's)
        Assert.False(UiWindowChrome.Begin("Inner###inner", "Inner", 0, titleRow: true, closeButton: true, 1, out _));
        Assert.Equal(2f, UiWindowChrome.WidgetScale);
        UiWindowChrome.End();
        Assert.Equal(1.5f, UiWindowChrome.WidgetScale);
        UiWindowChrome.End();
        Assert.Equal(1f, UiWindowChrome.WidgetScale);
        UiWindowChrome.End();  // an end without a begin ends nothing
        Assert.Equal(1f, UiWindowChrome.WidgetScale);
        // the game's scale within 0.1 % (the switch on, the default): the game's, bit for bit
        _scale = 1.0005f;
        UiWindowChrome.Begin("Creative###creative", "Creative", 0, titleRow: true, closeButton: true, 1, out _);
        Assert.Equal(1f, UiWindowChrome.WidgetScale);
        UiWindowChrome.End();
        // a window a frame left open (a begin without its end) does not reach the next frame
        _scale = 1.5f;
        UiWindowChrome.Begin("Creative###creative", "Creative", 0, titleRow: true, closeButton: true, 1, out _);
        UiWindowChrome.MatchOverride = true;
        UiWindowChrome.Frame();
        Assert.Equal(1f, UiWindowChrome.WidgetScale);
    }

    [Theory]
    [InlineData(1f, 0f, 1f)]            // no framed window: the game's
    [InlineData(1.3333334f, 1.3333334f, 1.3333334f)]  // the switch on: the game's
    [InlineData(1.3333334f, 1.3338f, 1.3333334f)]     // within 0.1 %: the game's, bit for bit
    [InlineData(1f, 1.5f, 1.5f)]        // the switch off at Windows 150 %, 1080p: the window's
    [InlineData(2f, 1.5f, 1.5f)]        // ... at 4K (the game's 2): the window's
    [InlineData(1f, float.NaN, 1f)]
    [InlineData(1f, -1f, 1f)]
    [InlineData(0f, 1.5f, 0f)]          // no game scale: left as it is (the caller's fallback)
    public void The_widgets_unit_in_a_window_is_kiln_uis_rule(float game, float window, float expected) =>
        Assert.Equal(expected, UiWindowChrome.UnitInWindow(game, window));

    [Fact]
    public void A_toast_is_a_title_and_a_body_and_a_server_notice_one_message()
    {
        Assert.Equal(("Altar pinned", "Cinderwatch is marked on your compass."), UiToastsLook.Split("Altar pinned\nCinderwatch is marked on your compass."));
        Assert.Equal(("Saved", ""), UiToastsLook.Split("  Saved  "));
        Assert.Equal(("One", "Two\nThree"), UiToastsLook.Split("One\r\nTwo\r\nThree\r\n"));
        Assert.Equal(("Embervale will restart in ten minutes. Save now.", ""),
            UiToastsLook.Split("Embervale will restart in ten minutes.\n\nSave now.", oneMessage: true));
        Assert.Equal(("", ""), UiToastsLook.Split(""));
        // places: the server notices' NoticePlace anchors, every bottom corner the design's stack at the left
        Assert.Equal(ChromeNative.PlaceTopCenter, UiToastsLook.PlaceOf(HudAnchor.TopCenter));
        Assert.Equal(ChromeNative.PlaceTopLeft, UiToastsLook.PlaceOf(HudAnchor.TopLeft));
        Assert.Equal(ChromeNative.PlaceTopRight, UiToastsLook.PlaceOf(HudAnchor.TopRight));
        Assert.Equal(ChromeNative.PlaceStack, UiToastsLook.PlaceOf(HudAnchor.BottomRight));
        Assert.Equal(ChromeNative.PlaceStack, UiToastsLook.PlaceOf(HudAnchor.BottomLeft));
        // the captions: the kind in words, the server notice's own
        Assert.Equal("Information", UiToastsLook.CaptionOf(ToastKind.Info, ChromeNative.PlaceStack));
        Assert.Equal("Success", UiToastsLook.CaptionOf(ToastKind.Success, ChromeNative.PlaceStack));
        Assert.Equal("Warning", UiToastsLook.CaptionOf(ToastKind.Warning, ChromeNative.PlaceTopLeft));
        Assert.Equal("Error", UiToastsLook.CaptionOf(ToastKind.Error, ChromeNative.PlaceStack));
        Assert.Equal("Server notice", UiToastsLook.CaptionOf(ToastKind.Warning, ChromeNative.PlaceTopCenter));
    }

    private static readonly List<UiRect> Obstacles = [];
    private static ChromeNative.HudLayout _layout;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Avoid(ChromeNative.Toast* list, uint n, UiRect* boxes, uint count)
    {
        for (var i = 0; i < count; ++i) Obstacles.Add(boxes[i]);
        list->DelayMs = 45;
        list->Flags |= ChromeNative.ToastClicked;
        list[1].State = ChromeNative.Done;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Layout(uint anchor, ChromeNative.Line* lines, uint count, ChromeNative.HudLayout* layout)
    {
        _layout = *layout;
        HudLines.Add((anchor, lines->Text.ToString(), count));
        layout->Rect = new(100, 200, 300, 100);
        layout->Original = new(72, 234, 150, 50);
        layout->BaseScale = 1.25f;
        layout->AppliedScale = 2.5f;
    }

    private static readonly List<UiRect> HudObstacles = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void LayoutAvoiding(uint anchor, ChromeNative.Line* lines, uint count, ChromeNative.HudLayout* layout,
        UiRect* panels, uint panelCount)
    {
        HudObstacles.Clear();
        for (uint i = 0; i < panelCount; i++) HudObstacles.Add(panels[i]);
        _layout = *layout;
        HudLines.Add((anchor, lines->Text.ToString(), count));
        layout->Rect = new(100, 120, 300, 100);
        layout->Original = new(72, 234, 150, 50);
        layout->BaseScale = 1.25f;
        layout->AppliedScale = 2.5f;
    }

    [Fact]
    public void Hud_panel_calls_check_each_optional_slot_and_keep_legacy_tables()
    {
        var now = DateTime.UtcNow;
        ToastItem[] items = [new("first", ToastKind.Info, 2, HudAnchor.TopLeft, now, true),
            new("second", ToastKind.Success, 3, HudAnchor.TopLeft, now)];
        UiRect[] boxes = [new(5, 6, 78, 90), new(900, 15, 20, 135)];
        Obstacles.Clear();
        HudObstacles.Clear();
        var ext = (ChromeNative.Extended*)_table;
        ext->ToastsAvoiding = &Avoid;
        ext->HudLayout = &Layout;
        ext->HudLayoutAvoiding = &LayoutAvoiding;
        // Short table with trap slots: the old prefix remains usable, neither suffix is callable yet.
        Assert.True(ChromeNative.Available);
        var layout = new HudPanelLayout(HudAnchor.BottomRight, -14, -8, 2);
        HudRow[] rows = [new("A", Color.White), new("B", Color.White)];
        Assert.Null(UiHudLook.Draw(HudAnchor.TopLeft, rows, layout, boxes));
        Assert.Equal(2, HudLines.Count);
        Assert.Empty(HudObstacles);
        Assert.Null(UiHudLook.Draw(HudAnchor.TopLeft, rows, layout with { Hidden = true }));
        Assert.Equal(2, HudLines.Count);
        Assert.Same(items[1], Assert.Single(UiToastsLook.Draw(items, now, boxes)));
        Assert.Empty(Obstacles);
        // A partially extended table can avoid rectangles without a layout entry.
        _table->Header.Size += 8;
        Assert.Null(UiHudLook.Draw(HudAnchor.TopLeft, rows, layout, boxes));
        Assert.Empty(HudObstacles);
        Assert.Same(items[1], Assert.Single(UiToastsLook.Draw(items, now, boxes)));
        Assert.Equal(boxes, Obstacles);
        Assert.Equal(45, items[0].DelayMs);
        Assert.Equal(now, items[0].DismissedAt);
        Obstacles.Clear();
        Seen.Clear();
        UiToastsLook.Draw(items, now, []);  // removed immediately, no retained obstacles
        Assert.Empty(Obstacles);
        Assert.Equal(2, Seen.Count);
        // 80-byte table: HudLayout works, HudLayoutAvoiding is not called yet.
        _table->Header.Size += 8;
        var box = UiHudLook.Draw(HudAnchor.TopLeft, rows, layout, boxes);
        Assert.Equal(new HudBox(new(100, 200, 300, 100), new(72, 234, 150, 50), 2.5f, 1.25f), box);
        Assert.Empty(HudObstacles);
        Assert.Equal((0u, "A", 2u), HudLines[^1]);
        Assert.Equal((64u, 1u, 8u, -14f, -8f, 2f),
            (_layout.Size, _layout.Flags, _layout.Anchor, _layout.OffsetX, _layout.OffsetY, _layout.Scale));
        UiHudLook.Draw(HudAnchor.TopLeft, rows, layout with { Hidden = true });
        Assert.Equal(3u, _layout.Flags);
        UiHudLook.Draw(HudAnchor.TopLeft, rows);
        Assert.Equal(0u, _layout.Flags);
        // 88-byte table: HudLayoutAvoiding receives borrowed obstacles when non-empty; empty list uses HudLayout.
        _table->Header.Size += 8;
        var avoided = UiHudLook.Draw(HudAnchor.TopLeft, rows, layout, boxes);
        Assert.Equal(new HudBox(new(100, 120, 300, 100), new(72, 234, 150, 50), 2.5f, 1.25f), avoided);
        Assert.Equal(boxes, HudObstacles);
        HudObstacles.Clear();
        var noPanels = UiHudLook.Draw(HudAnchor.TopLeft, rows, layout, []);
        Assert.Equal(new HudBox(new(100, 200, 300, 100), new(72, 234, 150, 50), 2.5f, 1.25f), noPanels);
        Assert.Empty(HudObstacles);
        // A host may reserve space for a slot it does not yet implement.
        ext->ToastsAvoiding = null;
        ext->HudLayout = null;
        ext->HudLayoutAvoiding = null;
        Seen.Clear();
        HudLines.Clear();
        Assert.Null(UiHudLook.Draw(HudAnchor.TopLeft, rows, layout, boxes));
        Assert.Equal(2, HudLines.Count);
        Assert.Same(items[1], Assert.Single(UiToastsLook.Draw(items, now, boxes)));
        Assert.Equal(2, Seen.Count);
        Assert.Empty(Obstacles);
    }

    [Fact]
    public void Hud_line_box_avoidance_tracks_animating_panel_top_edge_keeps_home_and_stacks_without_overlap()
    {
        var home = new UiRect(1628, 925.5f, 220, 46.5f);
        const float gap = 11f;
        // Nothing overlaps -> untouched
        Assert.Equal(home, UiHudLook.AvoidPanels(home, [new(1560, 975, 300, 60)], 1920, 1080, gap, preferUp: true));
        Assert.Equal(home, UiHudLook.AvoidPanels(home, [], 1920, 1080, gap, preferUp: true));
        // Animating panel: closed (top 940) -> open (top 600) keeps exact gap and is strictly monotonic
        var prevY = float.MaxValue;
        for (var top = 940f; top >= 600f; top -= 20f)
        {
            var panel = new UiRect(1560, top, 300, 1020 - top);
            var got = UiHudLook.AvoidPanels(home, [panel], 1920, 1080, gap, preferUp: true);
            Assert.Equal(home.X, got.X);
            Assert.Equal(gap, panel.Y - (got.Y + got.Height), precision: 3);
            Assert.True(got.Y < prevY);
            prevY = got.Y;
        }
        // Multiple line boxes avoid both the panel and each other
        var obs = new List<UiRect> { new(1560, 700, 300, 320) };
        var b1 = UiHudLook.AvoidPanels(new UiRect(1628, 860, 220, 46.5f), obs, 1920, 1080, gap, preferUp: true);
        obs.Add(b1);
        var b2 = UiHudLook.AvoidPanels(home, obs, 1920, 1080, gap, preferUp: true);
        Assert.Equal(gap, obs[0].Y - (b1.Y + b1.Height), precision: 3);
        Assert.Equal(gap, b1.Y - (b2.Y + b2.Height), precision: 3);
        // Fallback look preserves Original while moving Rect around a panel
        var ui = new UiDraw { Frame = new UiNative.Frame { Width = 900, Height = 600, DpiScale = 1 } };
        _scale = 1;
        UiNative.T->DrawText = &RecordText;
        UiNative.T->DrawRect = &RecordRect;
        UiNative.T->TextSize = &TextSize;
        DrawnRects.Clear();
        DrawnRows.Clear();
        var baseBox = UiHudLook.DrawFallback(ui, HudAnchor.BottomRight, [("Line", Color.White, 100, 20)], null);
        var panelAtBottom = new UiRect(baseBox.Rect.X - 20, baseBox.Rect.Y + 5, baseBox.Rect.Width + 40, 80);
        var movedBox = UiHudLook.DrawFallback(ui, HudAnchor.BottomRight, [("Line", Color.White, 100, 20)], null, [panelAtBottom]);
        Assert.Equal(baseBox.Original, movedBox.Original);
        Assert.Equal(8f, panelAtBottom.Y - (movedBox.Rect.Y + movedBox.Rect.Height), precision: 3);
        Assert.Equal(movedBox.Rect, DrawnRects[^1]);

        // End-to-end DrawHud: two anchor groups + registered panel step aside without colliding; while arranging they stay home
        var prevReady = UiEngine.HudReady;
        var prevLook = UiWindowChrome.LookOverride;
        var prevHost = HostAccess.Current;
        var mod = Mod("htr.test", new Version(1, 0, 0));
        HostAccess.Current = mod;
        UiEngine.HudReady = true;
        UiWindowChrome.LookOverride = UiLook.Kiln;  // exercise deterministic fallback draw in DrawHud
        try
        {
            using var panel = Kiln.Hud.Panel("drawer", new HudPanelOptions { Width = 220, Height = 120, Anchor = HudAnchor.BottomRight });
            HudPanels.Plan(new UiViewport(900, 600, 1), 991001, covered: false);
            using var h1 = Kiln.Hud.Show("l1", "Alpha", HudAnchor.BottomRight);
            using var h2 = Kiln.Hud.Show("l2", "Beta", HudAnchor.BottomCenter);
            // Place panel so it overlaps both BottomRight and BottomCenter home boxes
            panel.OccupiedRect = new UiRect(300, 500, 600, 90);
            DrawnRects.Clear();
            UiEngine.DrawHud(ui, [h1, h2]);
            Assert.Equal(2, DrawnRects.Count);
            // Both line boxes stepped above panel top (y = 500) with 8 px gap
            foreach (var r in DrawnRects) Assert.True(r.Y + r.Height <= 500f - 8f + 0.1f);
            // Neither line box overlaps the other
            Assert.True(DrawnRects[0].X + DrawnRects[0].Width <= DrawnRects[1].X ||
                        DrawnRects[1].X + DrawnRects[1].Width <= DrawnRects[0].X ||
                        DrawnRects[0].Y + DrawnRects[0].Height <= DrawnRects[1].Y ||
                        DrawnRects[1].Y + DrawnRects[1].Height <= DrawnRects[0].Y);
            // While arranging, line boxes stay at their home positions without avoidance
            using (var arrange = Kiln.Hud.BeginArrangement())
            {
                Assert.NotNull(arrange);
                DrawnRects.Clear();
                UiEngine.DrawHud(ui, [h1, h2]);
                Assert.Contains(DrawnRects, r => r.Y + r.Height > 500f);
            }
            // When panel disappears, boxes return to home
            panel.Visible = false;
            DrawnRects.Clear();
            UiEngine.DrawHud(ui, [h1, h2]);
            Assert.Contains(DrawnRects, r => r.Y + r.Height > 500f);

            // Animated collapsible drawer (HTR scenario): collapsed -> rising -> fully open -> closing -> disposed
            panel.Visible = true;
            panel.OccupiedRect = default(UiRect);
            DrawnRects.Clear();
            UiEngine.DrawHud(ui, [h1]);
            var homeBox = Assert.Single(DrawnRects);
            var prevTop = float.MaxValue;
            for (var h = 60f; h <= 240f; h += 30f)
            {
                var panelTop = 600f - h;
                panel.OccupiedRect = new UiRect(640, panelTop, 260, h);
                DrawnRects.Clear();
                UiEngine.DrawHud(ui, [h1]);
                var moved = Assert.Single(DrawnRects);
                Assert.Equal(homeBox.X, moved.X, precision: 3);
                Assert.Equal(8f, panelTop - (moved.Y + moved.Height), precision: 2);
                Assert.True(moved.Y < prevTop);
                prevTop = moved.Y;
            }
            panel.Dispose();
            DrawnRects.Clear();
            UiEngine.DrawHud(ui, [h1]);
            Assert.Equal(homeBox, Assert.Single(DrawnRects));
        }
        finally
        {
            HudPanels.SyncLines([]);
            mod.Retire();
            HostAccess.Current = prevHost;
            UiWindowChrome.LookOverride = prevLook;
            UiEngine.HudReady = prevReady;
        }
    }

    [Fact]
    public void Hud_panel_avoidance_clears_both_edges_and_has_no_frame_history()
    {
        static (float, float) At(UiRect[] boxes, bool top = true) =>
            UiToastsLook.ClearPanels(boxes, 20, top ? 90 : 150, 120, 30, 8, top, 800, 300);
        Assert.Equal((20f, 90f), At([new(140, 80, 110, 100), new(25, 60, float.NaN, 300)]));
        Assert.Equal((20f, 168f), At([new(22, 132, 98, 28), new(135, 110, 12, 20)]));
        Assert.Equal((20f, 124f), At([new(135, 132, 12, 20)], false));
        Assert.Equal((158f, 90f), At([new(0, 0, 150, 300)]));
        Assert.Equal((20f, 90f), At([]));
        Assert.Equal((20f, 90f), At([new(0, 0, 800, 300)]));  // no free space: keep the notice reachable
    }

    [Fact]
    public void Hud_panel_fallback_stacks_reserve_each_notice_without_pushing_older_ones_off_screen()
    {
        var stack = new UiToastsLook.FallbackStack([new(0, 50, 150, 250)], 800, 300, 1);
        Assert.Equal((20f, 12f), stack.Place(HudAnchor.BottomLeft, 120, 30));
        Assert.Equal((158f, 112f), stack.Place(HudAnchor.BottomLeft, 120, 30));
        // An unrelated top stack may need the very same lateral space. It also avoids earlier notices.
        Assert.Equal((286f, 90f), stack.Place(HudAnchor.TopLeft, 120, 30));

        stack = new UiToastsLook.FallbackStack([new(0, 0, 150, 250)], 800, 300, 1);
        Assert.Equal((20f, 258f), stack.Place(HudAnchor.TopLeft, 120, 30));
        Assert.Equal((158f, 128f), stack.Place(HudAnchor.TopLeft, 120, 30));
        stack = new UiToastsLook.FallbackStack([], 800, 600, 2);
        Assert.Equal((40f, 180f), stack.Place(HudAnchor.TopLeft, 120, 30));
        Assert.Equal((40f, 226f), stack.Place(HudAnchor.TopLeft, 120, 30));
        Assert.Equal((340f, 180f), stack.Place(HudAnchor.TopCenter, 120, 30));
        Assert.Equal((640f, 330f), stack.Place(HudAnchor.BottomRight, 120, 30));
    }

    [Fact]
    public void Hud_panel_fallback_avoids_panels_inside_a_small_view_even_when_the_default_margin_does_not_fit()
    {
        var stack = new UiToastsLook.FallbackStack([new(0, 0, 150, 200)], 320, 200, 2);
        Assert.Equal((166f, 0f), stack.Place(HudAnchor.BottomLeft, 120, 30));
        Assert.Equal((166f, 170f), stack.Place(HudAnchor.TopLeft, 120, 30));
    }

    private static readonly List<(float X, float Y, float Size)> DrawnRows = [];
    private static readonly List<UiRect> DrawnRects = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(NativeStr text, float size, float* w, float* h)
    {
        *w = 10;
        *h = 20;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RecordText(float x, float y, uint color, float size, NativeStr text) => DrawnRows.Add((x, y, size));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RecordRect(float x, float y, float right, float bottom, uint color, float rounding, int filled) =>
        DrawnRects.Add(new UiRect(x, y, right - x, bottom - y));

    [Fact]
    public void Hud_panel_fallback_scales_the_whole_measured_group_at_the_active_look_scale()
    {
        var ui = new UiDraw { Frame = new UiNative.Frame { Width = 900, Height = 600, DpiScale = 1 } };
        _scale = 2;
        UiNative.T->DrawText = &RecordText;
        UiNative.T->DrawRect = &RecordRect;
        UiNative.T->TextSize = &TextSize;
        DrawnRects.Clear();
        DrawnRows.Clear();
        HudBox Draw(HudPanelLayout? layout) => UiHudLook.DrawFallback(ui, HudAnchor.TopLeft,
            [("first", Color.White, 100, 20), ("second", Color.White, 60, 20)], layout);
        var original = Draw(null);
        Assert.Equal(new UiRect(20, 80, 120, 58), original.Rect);
        Assert.Equal(original.Rect, Assert.Single(DrawnRects));
        Assert.Equal((30f, 85f, 0f), DrawnRows[0]);
        Assert.Equal((30f, 109f, 0f), DrawnRows[1]);
        var layout = new HudPanelLayout(HudAnchor.BottomRight, -15, -10, 1.5f);
        var moved = Draw(layout);
        Assert.Equal(new HudBox(new(690, 493, 180, 87), original.Rect, 3, 2), moved);
        Assert.Equal(moved.Rect, DrawnRects[^1]);
        Assert.Equal((705f, 500.5f, 30f), DrawnRows[2]);
        Assert.Equal((765f, 536.5f, 30f), DrawnRows[3]);
        Assert.Equal(moved, Draw(layout with { Hidden = true }));
        Assert.Equal(2, DrawnRects.Count);
        Assert.Equal(4, DrawnRows.Count);
    }

    [Fact]
    public void Hud_panel_fallback_skips_a_missing_viewport_and_fits_a_multiline_group_on_restore()
    {
        var ui = new UiDraw { Frame = new UiNative.Frame { Width = 0, Height = 200, DpiScale = 1 } };
        UiNative.T->DrawText = &RecordText;
        UiNative.T->DrawRect = &RecordRect;
        UiNative.T->TextSize = &TextSize;
        DrawnRects.Clear();
        DrawnRows.Clear();
        HudBox Draw(bool hidden) => UiHudLook.DrawFallback(ui, HudAnchor.TopLeft,
            [("first\nsecond", Color.White, 390, 40)], new(HudAnchor.BottomRight, 0, 0, 2, hidden));
        Assert.Equal(default, Draw(true));
        Assert.Empty(DrawnRects);
        Assert.Empty(DrawnRows);
        ui.Frame = new UiNative.Frame { Width = 100, Height = 200, DpiScale = 1 };
        var hidden = Draw(true);
        Assert.Empty(DrawnRects);
        Assert.Empty(DrawnRows);
        Assert.Equal(new UiRect(0, 188.25f, 100, 11.75f), hidden.Rect);
        Assert.Equal(.25f, hidden.Scale);
        Assert.Equal(hidden, Draw(false));
        Assert.Equal(hidden.Rect, Assert.Single(DrawnRects));
        Assert.Equal((1.25f, 188.875f, 5f), Assert.Single(DrawnRows));
    }

    [Fact]
    public void Toasts_go_to_kiln_ui_with_their_time_and_keep_their_stagger()
    {
        var now = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);
        var items = new List<ToastItem>
        {
            new("Server settings received\nEmbervale has synced its world rules.", ToastKind.Info, 4.8, HudAnchor.BottomRight, now),
            new("Altar pinned", ToastKind.Success, 3, HudAnchor.BottomRight, now.AddMilliseconds(500)),
            new("Embervale will restart\nin ten minutes.", ToastKind.Warning, 10, HudAnchor.TopCenter, now.AddMilliseconds(500)),
        };
        Assert.True(items[0].Id < items[1].Id && items[1].Id < items[2].Id);
        var gone = UiToastsLook.Draw(items, now.AddSeconds(1));
        Assert.Equal(3, Seen.Count);
        Assert.Equal(("Information", "Server settings received", "Embervale has synced its world rules."), (Seen[0].Caption, Seen[0].Title, Seen[0].Body));
        Assert.Equal((ChromeNative.PlaceStack, 0u, 1000f, 4800f, -1f), (Seen[0].Place, Seen[0].Tone, Seen[0].Age, Seen[0].Hold, Seen[0].Delay));
        Assert.Equal(("Success", "Altar pinned", "", 1u, 500f), (Seen[1].Caption, Seen[1].Title, Seen[1].Body, Seen[1].Tone, Seen[1].Age));
        Assert.Equal(("Server notice", "Embervale will restart in ten minutes.", "", ChromeNative.PlaceTopCenter), (Seen[2].Caption, Seen[2].Title, Seen[2].Body, Seen[2].Place));
        // the stagger kiln.ui set is kept for the next frame; the one it says is gone is handed back to be dropped
        Assert.Equal(new[] { 0f, 160f, 320f }, items.Select(i => i.DelayMs));
        Assert.Same(items[1], Assert.Single(gone));
        Seen.Clear();
        UiToastsLook.Draw(items, now.AddSeconds(2));
        Assert.Equal(new[] { 0f, 160f, 320f }, Seen.Select(s => s.Delay));
        Assert.Empty(UiToastsLook.Draw([], now));
    }

    [Fact]
    public void Hud_lines_go_to_their_anchor_in_their_colour_or_the_looks_ink()
    {
        UiHudLook.Draw(HudAnchor.TopLeft, [new("Cinderwatch · 84 m", Color.White), new("Pinned", Color.Yellow)]);
        Assert.Equal(2, HudLines.Count);
        Assert.Equal((0u, "Cinderwatch · 84 m", 0u), HudLines[0]);  // white is the default: the look's ink
        Assert.Equal((0u, "Pinned", Color.Yellow.Rgba), HudLines[1]);
        Assert.All(HudParts, p => Assert.Equal((0ul, ""), p));      // an older caller's line: no icon, no value
        UiHudLook.Draw(HudAnchor.BottomRight, []);
        Assert.Equal(2, HudLines.Count);
        UiHudLook.Draw(HudAnchor.BottomRight, [new("x", Color.White)]);
        Assert.Equal(8u, HudLines[^1].Anchor);
        // a text with line breaks is several lines of the box, in its colour (as ImGui drew it before); the icon on the first
        // part, the value on the last
        HudLines.Clear();
        HudParts.Clear();
        var icon = new UiImage { Handle = 77, Width = 23, Height = 23 };
        UiHudLook.Draw(HudAnchor.TopRight, [new("Wind 12 m/s\r\nGusts", Color.Yellow, icon, "20 m/s"), new("Calm", Color.White)]);
        Assert.Equal([(2u, "Wind 12 m/s", Color.Yellow.Rgba), (2u, "Gusts", Color.Yellow.Rgba), (2u, "Calm", 0u)], HudLines);
        Assert.Equal([(77ul, ""), (0ul, "20 m/s"), (0ul, "")], HudParts);
        var many = Enumerable.Range(0, 20).Select(i => new HudRow($"a{i}\nb{i}", Color.White)).ToArray();
        Assert.Equal(32, UiHudLook.Split(many).Count);
        IReadOnlyList<HudRow> plain = [new("one", Color.White)];
        Assert.Same(plain, UiHudLook.Split(plain));  // no copy every frame
    }

    [Fact]
    public void A_hud_lines_icon_and_value_reach_kiln_ui_and_older_lines_are_unchanged()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        var line = Kiln.Hud.Show("plates.target", "Cinderwatch", HudAnchor.TopLeft);
        var other = Kiln.Hud.Show("plates.older", "Lanterns lit: 3 of 6", HudAnchor.TopLeft);
        var icon = new UiImage { Handle = 91, Width = 64, Height = 64 };
        try
        {
            Assert.Same(line, Kiln.Hud.Find("plates.target"));  // the read by the id Show took (33.23)
            Assert.Null(Kiln.Hud.Find("plates.nothing"));
            Assert.Null(line.Icon);
            Assert.Null(line.Value);
            line.Icon = icon;
            line.Value = "84 m";
            UiEngine.DrawHudForTests(UiEngine.DrawContext);
            Assert.Equal([(0u, "Cinderwatch", 0u), (0u, "Lanterns lit: 3 of 6", 0u)], HudLines);
            Assert.Equal([(91ul, "84 m"), (0ul, "")], HudParts);
            // a disposed image is no icon; a line with only a value still shows
            HudLines.Clear();
            HudParts.Clear();
            icon.Handle = 0;
            line.Text = "";
            UiEngine.DrawHudForTests(UiEngine.DrawContext);
            Assert.Equal([(0ul, "84 m"), (0ul, "")], HudParts);
        }
        finally
        {
            line.Dispose();
            Kiln.Hud.Remove("plates.older");
            other.Dispose();
        }
        Assert.Null(Kiln.Hud.Find("plates.target"));  // gone once removed, by the line or by its id
        Assert.Null(Kiln.Hud.Find("plates.older"));
    }

    // ---- the title row's mark (UiTitleMark, GitHub issue 256) ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong ImageLoad(ulong owner, void* data, nuint len) => ++_nextImage;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ImageSize(ulong h, uint* w, uint* hh)
    {
        *w = 256;
        *hh = 256;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ImageFree(ulong h) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong ImageLoadNothing(ulong owner, void* data, nuint len) => 0;

    /// <summary>kiln.ui's image slots: every PNG decodes to a new handle (or none).</summary>
    private static void FakeImages(bool decode = true)
    {
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.ImageLoad = decode ? &ImageLoad : &ImageLoadNothing;
        t.ImageSize = &ImageSize;
        t.ImageFree = &ImageFree;
    }

    /// <summary>A mod made for the redesign whose folder has <paramref name="icon"/> as its mod-icon.png (null: no icon).</summary>
    private static ModContext ModWithIcon(string id, byte[]? icon)
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-mark-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        if (icon is not null) File.WriteAllBytes(Path.Combine(dir, ModIcons.Convention), icon);
        var m = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", dir), 0, dir);
        m.BuiltForApi = new Version(0, 2, 56);
        return m;
    }

    private static ulong MarkOfWindow(UiWindowOptions options, ModContext? owner)
    {
        UiEngine.DrawContext.Frame = new UiNative.Frame { DpiScale = 1, Number = 31 };
        var w = UiEngine.AddWindow(new UiWindow("Weather", _ => { }, options, owner));
        // the window started its owner's icon read when it was made (off the render thread): wait for it, as a game frame
        // that comes a little later would find it read
        if (owner is not null && options.TitleMark is { IsOwnerIcon: true }) Assert.True(UiTitleMark.ReadOwnerIcon(owner).Wait(10_000));
        try
        {
            Marks.Clear();
            UiEngine.DrawWindow(UiEngine.DrawContext, w);
            return Assert.Single(Marks);
        }
        finally
        {
            w.Dispose();
            UiEngine.DrawContext.RestoreLooks(0);
        }
    }

    [Fact]
    public void Begin_hands_the_title_marks_image_to_kiln_ui()
    {
        Assert.True(UiWindowChrome.Begin("Weather###kiln.w9", "Weather", 0, titleRow: true, closeButton: true, 1, out _, mark: 4242));
        Assert.Equal(4242ul, Assert.Single(Marks));
        UiWindowChrome.End();
        Assert.True(UiWindowChrome.Begin("Weather###kiln.w9", "Weather", 0, titleRow: true, closeButton: true, 1, out _));
        Assert.Equal(0ul, Marks[^1]);  // no mark given: Kiln's own (kiln_ui_chrome.h: 0)
        UiWindowChrome.End();
    }

    [Fact]
    public void A_mods_window_shows_its_own_icon_in_the_title_row_by_default()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        FakeImages();
        var mod = ModWithIcon("time-and-weather", Kiln.ModIconsTests.ModIconsTests.Png(256, 256));
        try
        {
            Assert.True(new UiWindowOptions().TitleMark!.IsOwnerIcon);
            Assert.True(new UiScreenOptions().TitleMark!.IsOwnerIcon);
            var icon = ModIcons.For("kiln", mod.Info.Directory);
            Assert.False(icon.IsDefault);
            var mark = MarkOfWindow(new UiWindowOptions(), mod);
            Assert.NotEqual(0ul, mark);
            Assert.Equal(ModIcons.Image(icon)!.Handle, mark);  // the same image Kiln's Mods page draws
            // the same for a screen
            var read = UiTitleMark.ReadOwnerIcon(mod);
            var screen = UiEngine.AddScreen(new UiScreen("Weather screen", _ => { }, new UiScreenOptions { DimBackground = false }, mod));
            Assert.Same(read, UiTitleMark.ReadOwnerIcon(mod));  // one read per loaded mod, shared by its windows and screens
            try
            {
                Marks.Clear();
                UiEngine.DrawContext.Frame = new UiNative.Frame { DpiScale = 1, Number = 32 };
                screen.Open();
                UiEngine.DrawScreens(UiEngine.DrawContext);
                Assert.Equal(mark, Assert.Single(Marks));
            }
            finally
            {
                screen.Close();
                screen.Dispose();
                UiEngine.DrawContext.RestoreLooks(0);
            }
        }
        finally
        {
            Directory.Delete(mod.Info.Directory, true);
        }
    }

    [Fact]
    public void A_window_opts_back_into_kilns_mark()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        FakeImages();
        var mod = ModWithIcon("time-and-weather", Kiln.ModIconsTests.ModIconsTests.Png(256, 256));
        try
        {
            Assert.Equal(0ul, MarkOfWindow(new UiWindowOptions { TitleMark = UiTitleMark.KilnMark }, mod));
            Assert.Equal(0ul, MarkOfWindow(new UiWindowOptions { TitleMark = null }, mod));  // null: Kiln's mark too
            UiImage? none = null;
            UiTitleMark fromNull = none;  // a null image (ModIcons.Image on a server) converts to Kiln's mark
            Assert.Same(UiTitleMark.KilnMark, fromNull);
            Assert.True(UiTitleMark.KilnMark.IsKilnMark);
            Assert.Equal("Kiln's mark", UiTitleMark.KilnMark.ToString());
        }
        finally
        {
            Directory.Delete(mod.Info.Directory, true);
        }
    }

    [Fact]
    public void A_mod_without_a_usable_icon_and_kilns_own_windows_keep_kilns_mark()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        FakeImages();
        var bare = ModWithIcon("no-icon", null);
        var broken = ModWithIcon("broken-icon", [1, 2, 3, 4]);  // not a PNG: the emblem would show, never in the title row
        var undecodable = ModWithIcon("undecodable", Kiln.ModIconsTests.ModIconsTests.Png(256, 256));
        try
        {
            Assert.Equal(0ul, MarkOfWindow(new UiWindowOptions(), bare));
            Assert.Equal(0ul, MarkOfWindow(new UiWindowOptions(), broken));
            Assert.Equal(0ul, MarkOfWindow(new UiWindowOptions(), null));  // Kiln's own window
            FakeImages(decode: false);  // a PNG the overlay cannot decode: Kiln's mark, not the engine's emblem
            Assert.Equal(0ul, MarkOfWindow(new UiWindowOptions(), undecodable));
        }
        finally
        {
            Directory.Delete(bare.Info.Directory, true);
            Directory.Delete(broken.Info.Directory, true);
            Directory.Delete(undecodable.Info.Directory, true);
        }
    }

    [Fact]
    public void A_window_shows_any_image_as_its_mark_while_the_image_lives()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        FakeImages();
        var mod = ModWithIcon("time-and-weather", null);
        try
        {
            var picture = new UiImage { Handle = 555, Width = 64, Height = 64 };
            Assert.Equal(555ul, MarkOfWindow(new UiWindowOptions { TitleMark = picture }, mod));  // a UiImage converts
            var mark = UiTitleMark.Of(picture);
            Assert.Same(picture, mark.Image);
            Assert.Equal(555ul, MarkOfWindow(new UiWindowOptions { TitleMark = mark }, mod));
            // another mod's picture, looked up each frame
            var emblem = ModIcons.Default("xhl");
            Assert.Equal(ModIcons.Image(emblem)!.Handle, MarkOfWindow(new UiWindowOptions { TitleMark = UiTitleMark.Of(emblem) }, mod));
            Assert.Throws<ArgumentNullException>(() => UiTitleMark.Of((ModIcon)null!));
            // disposed (its handle gone): Kiln's mark, never a freed handle
            picture.Dispose();
            Assert.Equal(0ul, picture.Handle);
            Assert.Equal(0ul, MarkOfWindow(new UiWindowOptions { TitleMark = mark }, mod));
            // the mark only reaches a framed window: the classic look has no title row of Kiln's
            Marks.Clear();
            var classic = UiEngine.AddWindow(new UiWindow("Fixed", _ => { }, new UiWindowOptions { ClassicLook = true, TitleMark = UiTitleMark.Of(new UiImage { Handle = 9 }) }, mod));
            try
            {
                UiEngine.DrawWindow(UiEngine.DrawContext, classic);
                Assert.Empty(Marks);
            }
            finally
            {
                classic.Dispose();
                UiEngine.DrawContext.RestoreLooks(0);
            }
        }
        finally
        {
            Directory.Delete(mod.Info.Directory, true);
        }
    }

    [Fact]
    public void The_owners_icon_is_read_off_the_render_thread_once_per_loaded_mod()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        FakeImages();
        var png = Kiln.ModIconsTests.ModIconsTests.Png(256, 256);
        var mod = ModWithIcon("time-and-weather", png);
        var other = ModWithIcon("other", png);
        try
        {
            // a window that keeps Kiln's mark reads nothing; one with the default starts the read when it is made
            var plain = new UiWindow("Plain", _ => { }, new UiWindowOptions { TitleMark = UiTitleMark.KilnMark }, other);
            Assert.False(UiTitleMark.OwnerIconStarted(other));
            var w = new UiWindow("Weather", _ => { }, new UiWindowOptions(), mod);
            Assert.True(UiTitleMark.OwnerIconStarted(mod));
            var read = UiTitleMark.ReadOwnerIcon(mod);
            var second = new UiScreen("Weather screen", _ => { }, new UiScreenOptions(), mod);
            Assert.Same(read, UiTitleMark.ReadOwnerIcon(mod));
            Assert.True(read.Wait(10_000));
            var first = MarkOfWindow(new UiWindowOptions(), mod);
            Assert.NotEqual(0ul, first);
            // a hot reload is a new ModContext: a changed icon is read again and shows
            var reloaded = HostAccess.CreateContext(new ModInfo("time-and-weather", "time-and-weather", "1.0.1", mod.Info.Directory), 0, mod.Info.Directory);
            reloaded.BuiltForApi = mod.BuiltForApi;
            // a different length too: ModIcons knows a changed file by (length, last write time), and two writes inside the file
            // system's time step (a few ms on a fast runner) with header-only PNGs of one length would read as unchanged
            File.WriteAllBytes(Path.Combine(mod.Info.Directory, ModIcons.Convention), Kiln.ModIconsTests.ModIconsTests.Png(128, 128, pad: 96));
            var again = MarkOfWindow(new UiWindowOptions(), reloaded);
            Assert.NotEqual(0ul, again);
            Assert.NotEqual(first, again);
            Assert.NotSame(read, UiTitleMark.ReadOwnerIcon(reloaded));
            Assert.Equal((128, 128), ModIcons.PngSize(UiTitleMark.ReadOwnerIcon(reloaded).Result!.Png.Span));
            plain.Dispose();
            w.Dispose();
            second.Dispose();
        }
        finally
        {
            Directory.Delete(mod.Info.Directory, true);
            Directory.Delete(other.Info.Directory, true);
        }
    }

    [Fact]
    public void The_mark_follows_kilns_icon_cache_when_it_lets_a_picture_go()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        FakeImages();
        var mod = ModWithIcon("time-and-weather", Kiln.ModIconsTests.ModIconsTests.Png(256, 256));
        try
        {
            var before = MarkOfWindow(new UiWindowOptions(), mod);
            var icon = ModIcons.Default("eml");
            var emblem = MarkOfWindow(new UiWindowOptions { TitleMark = UiTitleMark.Of(icon) }, mod);
            ModIcons.ResetForTests();  // as the 256-picture cache drops the mods' pictures: the next frame makes them again
            var after = MarkOfWindow(new UiWindowOptions(), mod);
            Assert.NotEqual(0ul, after);
            Assert.NotEqual(before, after);
            Assert.Equal(ModIcons.Image(ModIcons.For("kiln", mod.Info.Directory))!.Handle, after);
            Assert.NotEqual(emblem, MarkOfWindow(new UiWindowOptions { TitleMark = UiTitleMark.Of(icon) }, mod));
        }
        finally
        {
            Directory.Delete(mod.Info.Directory, true);
        }
    }

    [Fact]
    public void Another_mods_image_as_the_mark_falls_back_to_kilns_when_that_mod_unloads()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        FakeImages();
        var mod = ModWithIcon("time-and-weather", null);
        var lender = ModWithIcon("lender", null);
        try
        {
            // what Ui.LoadImage makes for a mod: an image it owns, tracked so its unload frees it
            UiImage? picture = new UiImage { Handle = 777, Owner = lender, Width = 64, Height = 64 };
            UiEngine.TrackImage(picture);
            var options = new UiWindowOptions { TitleMark = picture };
            var shown = MarkOfWindow(options, mod);
            Assert.NotEqual(0ul, shown);
            Assert.Equal(picture!.Handle, shown);
            lender.Retire();  // its images are freed with it
            Assert.Equal(0ul, picture.Handle);
            Assert.Equal(0ul, MarkOfWindow(options, mod));
        }
        finally
        {
            Directory.Delete(mod.Info.Directory, true);
            Directory.Delete(lender.Info.Directory, true);
        }
    }

    [Fact]
    public void An_item_image_as_the_mark_draws_the_items_icon_from_kilns_cache()
    {
        UiWindowChrome.LookOverride = UiLook.Game;
        FakeImages();
        var logs = Guid.Parse("3f4093ae-75ed-4e5d-bd0b-784ba83b88f5");
        var item = new ItemId(NewContent.IdOf(logs));
        ulong uploads = 900;
        ItemIcons.ResetForTests();
        ItemIcons.Synchronous = true;
        ItemIcons.Session = () => 1;
        ItemIcons.GameItem = id => id.Value == item.Value ? logs : null;
        ItemIcons.Defined = _ => null;
        ItemIcons.IconState = _ => 0;
        ItemIcons.Decode = (g, bucket) => (new byte[bucket * bucket * 4], bucket, bucket);
        ItemIcons.Upload = (px, w, h) => ++uploads;
        ItemIcons.Free = _ => { };
        ItemIcons.ImageState = _ => 2;  // KILN_UI_IMAGE_READY
        var mod = ModWithIcon("time-and-weather", null);
        try
        {
            var image = ItemIcons.View(item);  // Ui.ItemImage
            Assert.NotNull(image);
            Assert.Equal(0ul, image!.Handle);  // an item image has no handle of its own
            var options = new UiWindowOptions { TitleMark = image };
            var first = MarkOfWindow(options, mod);
            Assert.Equal(ItemIcons.Placeholder(), first);  // the first frame: the placeholder while it loads
            Assert.NotEqual(0ul, first);
            var loaded = MarkOfWindow(options, mod);
            Assert.NotEqual(0ul, loaded);
            Assert.NotEqual(first, loaded);
            Assert.Equal(ItemIcons.Handle(item, UiTitleMark.ItemPixels, out _, out _), loaded);
        }
        finally
        {
            ItemIcons.ResetForTests();
            Directory.Delete(mod.Info.Directory, true);
        }
    }
}
