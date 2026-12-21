// SPDX-License-Identifier: MIT
// Exercise a self-drawn panel and a separate editor through the overlay's actual frame order.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace HudPanelsTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class HudPanelConsumerTests : IDisposable
{
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly bool _ready = UiEngine.HudReady;
    private readonly UiNative.Frame _previousFrame = UiEngine.DrawContext.Frame;
    private readonly string _config = KilnPaths.Config;
    private readonly string _profile = Directory.CreateTempSubdirectory("kiln-hud-consumer-").FullName;
    private readonly List<ModContext> _mods = [];
    private static readonly List<string> Order = [];
    private static bool _covered;
    private static ulong _number = 8_000_000; // Each frame has a distinct id across test instances.

    public HudPanelConsumerTests()
    {
        KilnPaths.Config = _profile;
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
        FakeUiTable.Install();
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.Begin = &BeginWindow;
        t.GetScreen = &GetScreen;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        RenderNative.ResetForTests();
        UiEngine.EnsureStarted();
        UiEngine.HudReady = true; // The fake host has no frame pump. Frame() supplies each callback below.
    }

    public void Dispose()
    {
        foreach (var mod in _mods) mod.Retire();
        HudLayouts.ResetForTests();
        KilnPaths.Config = _config == Path.Combine(KilnPaths.Root, "config") ? null! : _config;
        UiEngine.DrawContext.Frame = _previousFrame;
        UiEngine.HudReady = _ready;
        Backend.Current = _backend;
        UiNative.ResetForTests();
        RenderNative.ResetForTests();
        FakeUiTable.Free();
        Order.Clear();
        Directory.Delete(_profile, recursive: true);
    }

    private ModContext Mod(string id, ulong owner)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", _profile), owner, _profile);
        _mods.Add(mod);
        return mod;
    }

    private static T As<T>(ModContext mod, Func<T> action)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { return action(); }
        finally { HostAccess.Current = previous; }
    }

    // A late call is code of a mod that already unloaded (its thread, a timer, an await) that still calls Kiln. Its retired
    // instance is refused as before ("the mod is unloading"); with no mod on its thread it used to add a HUD line, a frame
    // handler and a config page as Kiln's own, which no unload takes away.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_adds_no_hud_line_frame_handler_or_config_page()
    {
        var mod = Mod("hud-late", 0x5c01);
        Action<UiDraw> draw = _ => { };
        (int, int, int) State() => (UiEngine.HudLines().Length, UiEngine.FrameHandlers.Count, UiEngine.ConfigPageCount);
        Kiln.TestKit.LateCalls.LateCall(mod, () => Hud.Show("hud-late-line", "late"), State, refused: Kiln.TestKit.LateCalls.IsUnloadingRefusal);
        Kiln.TestKit.LateCalls.LateCall(mod, () => Ui.Frame += draw, State, refused: Kiln.TestKit.LateCalls.IsUnloadingRefusal);
        Kiln.TestKit.LateCalls.LateCall(mod, () => Ui.AddConfigPage("hud-late", draw), State, refused: Kiln.TestKit.LateCalls.IsUnloadingRefusal);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BeginWindow(NativeStr title, byte* open, uint flags) =>
        title.ToString().StartsWith("Arrange hints", StringComparison.Ordinal) ? (byte)1 : (byte)0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScreen(UiNative.Screen* screen)
    {
        if (!_covered) return 1; // no game screen known
        screen->Available = 1;
        screen->UiState = (byte)GameUiState.PreGame;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ChangingMenu(UiNative.Screen* screen)
    {
        // Each read sees a different state. Unrelated UI work can also sample the game (e.g. language).
        var covered = _covered;
        _covered = !covered;
        if (!covered) return 1;
        screen->Available = 1;
        screen->UiState = (byte)GameUiState.PreGame;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong BeginScope(ulong owner)
    {
        Order.Add($"begin {owner}");
        return owner;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void EndScope(ulong token) => Order.Add($"end {token}");

    private static void Frame(float width = 1920, float height = 1080, float dpi = 1,
        bool covered = false, bool menu = false, bool captured = false)
    {
        _covered = covered;
        FakeUiTable.MenuOpen = menu;
        Order.Clear();
        FakeUiTable.Texts.Clear();
        UiEngine.Frame(new UiNative.Frame
        {
            Size = (uint)sizeof(UiNative.Frame), Number = ++_number, DeltaSeconds = 1f / 60,
            Width = width, Height = height, DpiScale = dpi,
            MenuOpen = (byte)(menu ? 1 : 0), Capturing = (byte)(captured ? 1 : 0),
        });
    }

    private static HudPanel Register(ModContext mod, Action<UiDraw>? preview = null) =>
        As(mod, () => Hud.Panel("hints", new HudPanelOptions
        {
            Title = "Build hints", Width = 216, Height = 54, PlayHudOnly = true, Preview = preview,
            // Example build hint position, one quarter of the viewport height right of centre.
            Anchor = HudAnchor.Center, PivotX = 0, PivotY = 0,
            Units = HudPanelUnits.Canvas1080, OffsetX = 270, OffsetY = -135,
        }));

    private static HudPanelSnapshot Hints() =>
        Hud.Panels.Single(p => p.ModId == "materials" && p.Id == "hints");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Panels_render_handlers_and_play_only_lines_use_the_same_screen_sample(bool nativeFirst)
    {
        var mod = Mod("hints", 61);
        var panel = Register(mod);
        bool? play = null, screenCovered = null;
        using var subscription = As(mod, () => Events.On<RenderFrameEvent>(e =>
        {
            play = e.PlayHudShown;
            screenCovered = e.Screen.CoversWorld;
        }));
        var calls = 0;
        using var line = As(mod, () => Hud.Show("line", () => { calls++; return ""; }));
        line.PlayHudOnly = true;
        FakeUiTable.Table->Base.Base.Base.GetScreen = &ChangingMenu;
        if (nativeFirst)
        {
            _covered = true;
            HudPanels.PlanFrame(new UiNative.Frame { Number = _number + 1, Width = 1920, Height = 1080, DpiScale = 1 });
        }
        Frame(covered: true);
        Assert.Equal(panel.IsVisible, play);
        Assert.Equal(!panel.IsVisible, screenCovered);
        Assert.Equal(panel.IsVisible ? 1 : 0, calls);
        if (nativeFirst) Assert.False(panel.IsVisible);
        FakeUiTable.Table->Base.Base.Base.GetScreen = &GetScreen;
        calls = 0;
        Frame();
        Assert.True(panel.IsVisible);
        Assert.True(play);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void A_captured_editor_draws_over_the_owners_preview_even_when_play_hints_are_absent()
    {
        var provider = Mod("materials", 41);
        var editor = Mod("arrange", 42);
        var draws = new List<UiRect>();
        var frames = new List<(bool PlayHud, bool Menu, bool Captured, bool Visible, UiRect Rect)>();
        var previews = new List<UiRect>();
        var selections = new List<HudPanelSnapshot>();
        var fail = true;
        HudPanel panel = null!;
        panel = Register(provider, ui =>
        {
            Order.Add($"preview {HostAccess.Current?.Info.Id}");
            previews.Add(panel.Rect);
            if (fail) throw new InvalidOperationException("broken hint sample");
            ui.DrawText(UiLayer.Background, panel.Rect.X, panel.Rect.Y, "Replace Material", Color.White);
        });
        using var subscription = As(provider, () => Events.On<RenderFrameEvent>(e =>
        {
            Order.Add($"render {HostAccess.Current?.Info.Id}");
            frames.Add((e.PlayHudShown, e.MenuOpen, e.Capturing, panel.IsVisible, panel.Rect));
            if (e.MenuOpen || e.Capturing || !panel.IsVisible) return;
            e.PlayHud.Text(panel.Rect.X, panel.Rect.Y, "Replace Material");
            draws.Add(panel.Rect);
        }));

        Frame();
        Frame(3440, 1440, dpi: 1.5f);
        Frame(covered: true);
        var normal = new UiRect(1230, 405, 216, 54);
        var wide = new UiRect(2080, 540, 288, 72);
        Assert.Equal([normal, wide], draws);
        Assert.Equal((true, false, false, true, normal), frames[0]);
        Assert.Equal((false, false, false, false, normal), frames[2]);
        Assert.Empty(previews);

        As(provider, () => panel.Visible = false);
        using var lease = As(editor, Hud.BeginArrangement);
        Assert.NotNull(lease);
        using var screen = As(editor, () =>
        {
            var s = Ui.Screen("Arrange hints", ui =>
            {
                Order.Add($"editor {HostAccess.Current?.Info.Id}");
                var selected = Hints();
                selections.Add(selected);
                ui.Text(selected.Title);
            }, new UiScreenOptions { FullScreen = true, DimBackground = false, Style = UiStyle.Kiln });
            s.Closed += () => lease.Cancel();
            s.Open();
            return s;
        });
        UiNativeDrawScope.BeginOverride = &BeginScope;
        UiNativeDrawScope.EndOverride = &EndScope;

        // Handlers catch mod exceptions. Observe outside the frame so failed assertions cannot be swallowed.
        Frame(covered: true, menu: true, captured: true);
        Assert.Equal((false, true, true, false, normal), frames[^1]);
        Assert.Equal(["render materials", "begin 41", "preview materials", "end 41",
            "begin 42", "editor arrange", "end 42"], Order);
        Assert.Equal(normal, Assert.Single(previews));
        Assert.Equal(normal, Assert.Single(selections).Rect);
        Assert.Contains("Build hints", FakeUiTable.Texts);

        fail = false;
        As(provider, () => panel.Visible = true);
        Frame(3440, 1440, dpi: 1.5f, captured: true);
        Assert.Equal((true, false, true, false, wide), frames[^1]);
        Assert.Equal(wide, previews[1]);
        Assert.True(selections[1].IsPreview);
        Assert.Equal(wide, selections[1].Rect);
        Assert.Equal(["Replace Material", "Build hints"],
            FakeUiTable.Texts.Where(t => t is "Replace Material" or "Build hints"));
        screen.Close();
        Assert.False(Hud.IsArranging);
        Frame();
        Assert.Equal([normal, wide, normal], draws);
        Assert.Equal([normal, wide], previews);
    }

    [Fact]
    public void Editor_changes_reach_the_next_render_frame_and_only_live_snapshots_edit_a_reloaded_panel()
    {
        var provider = Mod("materials", 51);
        var editor = Mod("arrange", 52);
        var panel = Register(provider);
        var renders = new List<UiRect>();
        using var subscription = As(provider, () => Events.On<RenderFrameEvent>(_ => renders.Add(panel.Rect)));
        Action<HudPanelSnapshot>? edit = null;
        var seen = new List<HudPanelSnapshot>();
        using var first = As(editor, () =>
        {
            Ui.Frame += _ =>
            {
                var selected = Hints();
                seen.Add(selected);
                edit?.Invoke(selected);
                edit = null;
            };
            return Hud.BeginArrangement();
        });
        Assert.NotNull(first);
        var baseline = new UiRect(1230, 405, 216, 54);
        var moved = new UiRect(100, 200, 324, 81);
        void EditFrame(Func<HudPanelSnapshot, bool> change)
        {
            var accepted = false;
            edit = s => accepted = change(s);
            Frame();
            Assert.True(accepted);
        }

        static bool Drag(HudArrangement session, HudPanelSnapshot selected) =>
            session.MoveTo(selected, 100, 200) && session.Resize(selected, 1.5f);

        EditFrame(s => Drag(first, s));
        Assert.Equal(baseline, Assert.Single(seen).Rect);
        EditFrame(_ => first.Cancel());
        Assert.Equal(moved, seen[1].Rect);
        Frame();
        Assert.False(Hud.IsArranging);
        Assert.Equal([baseline, moved, baseline], renders);

        using var second = As(editor, Hud.BeginArrangement);
        Assert.NotNull(second);
        EditFrame(s => Drag(second, s));
        EditFrame(_ => second.Apply());
        Assert.False(Hud.IsArranging);
        var stale = seen[^1];
        provider.Retire();
        Assert.DoesNotContain(Hud.Panels, p => p.ModId == "materials");
        var replacement = Mod("materials", 53);
        var reloaded = Register(replacement);
        var afterReload = new List<UiRect>();
        using var next = As(replacement, () => Events.On<RenderFrameEvent>(_ => afterReload.Add(reloaded.Rect)));
        using var third = As(editor, Hud.BeginArrangement);
        Assert.NotNull(third);
        bool? staleAccepted = null;
        EditFrame(fresh =>
        {
            staleAccepted = third.MoveTo(stale, 500, 300);
            return third.Resize(fresh, 1);
        });
        Assert.False(staleAccepted);
        Frame();
        Assert.Equal([moved, new UiRect(100, 200, 216, 54)], afterReload);
        editor.Retire(); // unloading the editor also cancels its uncommitted resize
        Frame();
        Assert.False(Hud.IsArranging);
        Assert.Equal(moved, afterReload[^1]);
    }
}
