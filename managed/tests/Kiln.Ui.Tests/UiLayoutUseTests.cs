// SPDX-License-Identifier: MIT
// UI layouts at work: saved, used live, taken back, kept in their files; other displays, other profiles, mods that come later or
// not at all, an open editor, and a drag in the same second. No game: the fake kiln.ui table.
#pragma warning disable KILNX033
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace UiLayoutsTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class UiLayoutUseTests : IDisposable
{
    private static (float X, float Y, float Px, float Py)? _pos;
    private static (float W, float H)? _size;
    private static uint _posCond;
    private static UiRect _rect;
    private static ulong _frame = 70000;

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly bool _ready = UiEngine.HudReady;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-layouts-").FullName;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly List<ModContext> _owners = [];
    private readonly List<IDisposable> _made = [];
    private readonly HashSet<string> _here = [];
    private UiViewport _view = new(1920, 1080, 1);

    public UiLayoutUseTests()
    {
        FakeUiTable.Install();
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.SetNextWindowPos = &SetPos;
        t.SetNextWindowSize = &SetSize;
        t.Begin = &Begin;
        t.WindowRect = &GetRect;
        Backend.Current = _backend;
        UiNative.ResetForTests();
        UiEngine.HudReady = true;
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        Restart();
        Display(1920, 1080);
        _rect = default;
    }

    // a new start of the game: every file is read again
    private void Restart()
    {
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
        UiLayouts.ResetForTests();
        UiLayoutStore.Debounce = TimeSpan.FromHours(1);
        UiLayouts.IsHere = _here.Contains;
        PlayerBarEdits.SubscribeTick = static () => { };
    }

    private static void FlushAll()
    {
        UiPlacements.Flush();
        HudLayouts.Flush();
        UiLayouts.Flush();
    }

    public void Dispose()
    {
        HostAccess.Current = null;
        foreach (var d in _made) d.Dispose();
        foreach (var o in _owners) o.Retire();
        HudPanels.SyncLines([]);
        HudPanels.ResetGameParts();
        PlayerBarEdits.ResetForTests();
        UiLayouts.ResetForTests();
        UiPlacements.ResetForTests();
        HudLayouts.ResetForTests();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        UiEngine.HudReady = _ready;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetPos(float x, float y, uint cond, float px, float py) => (_pos, _posCond) = ((x, y, px, py), cond);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetSize(float w, float h, uint cond) => _size = (w, h);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Begin(NativeStr title, byte* open, uint flags) => 1;

    // "ImGui": the window is where it was last put, unless a test dragged it
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetRect(float* x, float* y, float* w, float* h)
    {
        (*x, *y, *w, *h) = (_rect.X, _rect.Y, _rect.Width, _rect.Height);
        var during = _during;
        _during = null;
        during?.Invoke();
    }

    // runs once, after a window was placed and before Kiln notes where it was drawn: where a call from another thread can land
    private static Action? _during;

    private void Display(float w, float h, float scale = 1)
    {
        _view = new(w, h, scale);
        UiEngine.DrawContext.Frame = new UiNative.Frame { Width = w, Height = h, DpiScale = scale };
        Plan();
    }

    private void Plan() => HudPanels.Plan(_view, ++_frame, false);

    private static readonly UiRect Vitals = new(40, 940, 430, 100), Hotbar = new(710, 960, 500, 90), Compass = new(640, 20, 640, 60);

    // the game's HUD at a width of its 1080-high canvas: vitals at the left, hotbar and compass in the middle, quests at the right
    private void Game(float width)
    {
        HudPanels.SyncGameParts(
        [
            new(GameHudPart.Vitals, true, true, Vitals),
            new(GameHudPart.Hotbar, true, true, Hotbar with { X = width / 2 - 250 }),
            new(GameHudPart.Compass, true, true, Compass with { X = width / 2 - 320 }),
            new(GameHudPart.Quests, true, true, new UiRect(width - 400, 200, 380, 300)),
        ], width, 1080, true);
    }

    private static UiRect GameRect(GameHudPart part)
    {
        Span<HudPanels.GameSnapshot> all = stackalloc HudPanels.GameSnapshot[GameHudNative.PlayPartCount];
        HudPanels.PlanGameParts(all);
        return all[(int)part].ScreenUnits;
    }

    private ModContext Mod(string id)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", _root), (ulong)(30000 + _owners.Count), _root);
        _owners.Add(mod);
        _here.Add(id);
        return mod;
    }

    private UiWindow Window(ModContext mod, string id = "list", UiWindowOptions? options = null)
    {
        var w = UiEngine.AddWindow(new UiWindow("Spell list", _ => { }, options ?? new UiWindowOptions { RememberPlacement = true, PlacementId = id }, mod));
        _made.Add(w);
        return w;
    }

    private static void Frame(UiWindow w)
    {
        _pos = null;
        _size = null;
        UiEngine.DrawWindow(UiEngine.DrawContext, w);
    }

    private static void Drag(UiWindow w, UiRect to)
    {
        Frame(w);
        _rect = to;
        Frame(w);
    }

    private HudPanel Panel(ModContext mod, string id = "meter", HudPanelOptions? options = null)
    {
        HostAccess.Current = mod;
        var p = Hud.Panel(id, options ?? new HudPanelOptions { Width = 200, Height = 100, Anchor = HudAnchor.TopLeft, OffsetX = 20, OffsetY = 20 });
        HostAccess.Current = null;
        _made.Add(p);
        Plan();
        return p;
    }

    private static void Save(HudPanelKey key, HudPanelLayout? layout)
    {
        var r = HudPanels.UseLayout(new UiLayoutData { Name = "test", Pieces = new Dictionary<HudPanelKey, LayoutPiece?> { [key] = layout is { } l ? new LayoutPiece(l) : null } }, out _);
        Assert.Equal(HudPanels.LayoutUse.Done, r);
    }

    private static bool Hid(HudPanel p) => p.Saved is { Hidden: true };

    private static HudPanelKey Key(GameHudPart part) => HudPanels.LayoutPartKeys.Single(k => HudPanels.PartOf(k) == part);

    // ---- save, use, undo ----

    [Theory]
    [InlineData("live")]
    [InlineData("restart")]
    [InlineData("code")]
    public void A_layout_keeps_the_sign_window_fitting_each_sign_until_a_player_resizes_it(string through)
    {
        var window = Window(Mod("signs"), "text", new UiWindowOptions { RememberPlacement = true, PlacementId = "text", Resizable = true });
        _rect = new UiRect(100, 120, 860, 460);
        window.Placer.Fit(860, 460);
        Frame(window);
        Assert.False(window.Placer.SizedByPlayer);
        var name = Ui.Layouts.Save("Signs")!.DisplayName;
        if (through == "code") name = Ui.Layouts.SaveCode(Ui.Layouts.ToCode(name)!)!.DisplayName;
        if (through == "restart")
        {
            FlushAll();
            Restart();
        }

        _rect = new UiRect(100, 120, 860, 700);
        window.Placer.Fit(860, 700);
        Frame(window);
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Use(name));
        Assert.False(window.Placer.SizedByPlayer);
        _rect = new UiRect(100, 120, 860, 460);
        Frame(window);
        Assert.False(window.Placer.SizedByPlayer);
        _rect = new UiRect(100, 120, 860, 510);
        Frame(window);
        Assert.True(window.Placer.SizedByPlayer);
    }

    [Fact]
    public void A_layout_brings_everything_back_at_once_and_undo_takes_it_back()
    {
        Game(1920);
        var mod = Mod("grimoire");
        var window = Window(mod);
        var panel = Panel(mod);
        Drag(window, new UiRect(100, 100, 400, 300));
        Save(panel.Key, new(HudAnchor.TopLeft, 300, 200, 1, false));
        Save(Key(GameHudPart.Compass), new(HudAnchor.TopLeft, 0, 0, 1, true));
        HudLayouts.WriteBars(BarsOps.SetColor(BarsOps.Move(BarsLayout.None, HudBar.Mana, 50, 60), HudBar.Mana, BarColorSlot.Fill, 0x11223344));
        Plan();
        var first = panel.Rect;
        Assert.Equal("Home", Ui.Layouts.Save(" Home ")!.DisplayName);

        Drag(window, new UiRect(900, 500, 600, 500));
        Save(panel.Key, new(HudAnchor.TopLeft, 900, 800, 1, true));
        Save(Key(GameHudPart.Compass), null);
        Save(Key(GameHudPart.Vitals), new(HudAnchor.TopLeft, 200, -100, 1));
        HudLayouts.WriteBars(BarsOps.SetColor(BarsLayout.None, HudBar.Mana, BarColorSlot.Fill, 0x55667788));
        Plan();
        Assert.Equal(new UiRect(240, 840, 430, 100), GameRect(GameHudPart.Vitals));

        UiLayoutInfo? told = null;
        var times = 0;
        HostAccess.Current = mod;
        Ui.Layouts.Applied += l => { told = l; times++; };
        HostAccess.Current = null;
        Assert.False(Ui.Layouts.CanUndo);
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Use("HOME"));
        Assert.Equal(("Home", 1), (told!.DisplayName, times));
        Assert.Equal("Home", Ui.Layouts.LastUsed!.DisplayName);
        Plan();
        Frame(window);
        Assert.Equal((300f, 250f, .5f, .5f), _pos);
        Assert.Equal((400f, 300f), _size);
        Assert.Equal(1u, _posCond);  // now, not at the next opening
        Assert.Equal(first, panel.Rect);
        Assert.False(Hid(panel));
        Assert.Equal(Vitals, GameRect(GameHudPart.Vitals));  // it was where it belongs, so it is again
        Assert.True(HudLayouts.Read(Key(GameHudPart.Compass))!.Value.Hidden);
        Assert.Equal((50f, 60f), (HudLayouts.ReadBars().Mana.X, HudLayouts.ReadBars().Mana.Y));
        Assert.Equal(0x55667788u, HudLayouts.ReadBars().Mana.Fill);  // colours are no part of a layout

        Assert.True(Ui.Layouts.CanUndo);
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Undo());
        Assert.Equal((null, 2), (told, times));
        Plan();
        Frame(window);
        Assert.Equal((1200f, 750f, .5f, .5f), _pos);
        Assert.True(Hid(panel));
        Assert.Equal(new UiRect(240, 840, 430, 100), GameRect(GameHudPart.Vitals));
        Assert.Null(HudLayouts.Read(Key(GameHudPart.Compass)));
        Assert.Equal(0f, HudLayouts.ReadBars().Mana.X);
        Assert.False(Ui.Layouts.CanUndo);
        Assert.Equal(UiLayoutResult.NotFound, Ui.Layouts.Undo());
    }

    [Fact]
    public void What_a_layout_does_not_name_stays_and_a_window_fixed_in_place_stays_fixed()
    {
        var mod = Mod("grimoire");
        Ui.Layouts.Save("Empty");
        var window = Window(mod);
        var fixedWindow = Window(mod, "fixed", new UiWindowOptions { Position = (.5f, .5f) });
        var panel = Panel(mod);
        Drag(window, new UiRect(100, 100, 400, 300));
        Save(panel.Key, new(HudAnchor.TopLeft, 300, 200));
        Plan();
        var rect = panel.Rect;
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Use("Empty"));
        Plan();
        Frame(window);
        Assert.Equal((300f, 250f), (_pos!.Value.X, _pos.Value.Y));
        Assert.Equal(rect, panel.Rect);
        Frame(fixedWindow);
        Assert.Equal((960f, 540f), (_pos!.Value.X, _pos.Value.Y));
    }

    [Fact]
    public void Using_the_same_layout_twice_keeps_the_way_back()
    {
        var panel = Panel(Mod("meter"));
        Ui.Layouts.Save("A");
        Save(panel.Key, new(HudAnchor.TopLeft, 500, 500));
        Ui.Layouts.Use("A");
        Ui.Layouts.Use("A");
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Undo());
        Assert.Equal(500, HudLayouts.Read(panel.Key)!.Value.OffsetX);
    }

    [Fact]
    public void An_open_window_does_not_write_its_old_place_over_the_layout()
    {
        var window = Window(Mod("grimoire"));
        Drag(window, new UiRect(100, 100, 400, 300));
        Ui.Layouts.Save("A");
        Drag(window, new UiRect(900, 500, 400, 300));
        // the player drags on, and the layout is called up in the middle of a frame
        _during = () => Ui.Layouts.Use("A");
        _rect = new UiRect(1000, 600, 400, 300);
        Frame(window);
        Assert.Null(_during);
        Assert.Equal(300f / 1920, UiPlacements.Get("grimoire", true, "list")!.Value.X, 5);
        FlushAll();
        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "config", "ui-placement.json")))!;
        Assert.Equal(300d / 1920, (double)file["mods"]!["grimoire"]!["windows"]!["list"]!["x"]!, 5);
        // the next drag counts again
        Frame(window);
        _rect = new UiRect(0, 0, 400, 300);
        Frame(window);
        Assert.Equal(200f / 1920, UiPlacements.Get("grimoire", true, "list")!.Value.X, 5);
    }

    [Fact]
    public void A_drag_and_a_layout_in_the_same_second_are_both_on_disk()
    {
        var mod = Mod("grimoire");
        var window = Window(mod);
        var panel = Panel(mod);
        Drag(window, new UiRect(100, 100, 400, 300));
        Save(panel.Key, new(HudAnchor.TopLeft, 300, 200));
        Ui.Layouts.Save("A");
        Drag(window, new UiRect(900, 500, 400, 300));
        Ui.Layouts.Use("A");
        Save(new("other", "bar"), new(HudAnchor.Center, 5, 5));
        FlushAll();
        Restart();
        Assert.Equal(300f / 1920, UiPlacements.Get("grimoire", true, "list")!.Value.X, 5);
        Assert.Equal(300, HudLayouts.Read(panel.Key)!.Value.OffsetX);
        Assert.Equal(5, HudLayouts.Read(new("other", "bar"))!.Value.OffsetX);
        Assert.Equal("A", Ui.Layouts.LastUsed!.DisplayName);
        Assert.True(Ui.Layouts.CanUndo);
        Ui.Layouts.Undo();
        Assert.Equal(1100f / 1920, UiPlacements.Get("grimoire", true, "list")!.Value.X, 5);
    }

    // ---- editors ----

    [Fact]
    public void While_a_hud_editor_is_open_nothing_changes()
    {
        var mod = Mod("meter");
        var panel = Panel(mod);
        Ui.Layouts.Save("A");
        Save(panel.Key, new(HudAnchor.TopLeft, 500, 500));
        HostAccess.Current = mod;
        var lease = Hud.BeginArrangement()!;
        HostAccess.Current = null;
        Assert.Equal(UiLayoutResult.EditorOpen, Ui.Layouts.Use("A"));
        Assert.Equal(500, HudLayouts.Read(panel.Key)!.Value.OffsetX);
        Assert.False(Ui.Layouts.CanUndo);
        HostAccess.Current = mod;
        lease.Dispose();
        HostAccess.Current = null;
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Use("A"));
        Assert.Null(HudLayouts.Read(panel.Key));
    }

    // ---- mods that are not here ----

    [Fact]
    public void Places_of_a_mod_that_is_not_here_wait_for_it()
    {
        var code = UiLayoutCode.Write(new UiLayoutData
        {
            Name = "Raid", Width = 1920,
            Windows = new Dictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?> { [("late", true, "list")] = new UiPlacements.Entry(.25f, .5f, 400, 300) },
            Pieces = new Dictionary<HudPanelKey, LayoutPiece?>
            {
                [new("late", "meter")] = new LayoutPiece(new(HudAnchor.TopLeft, 300, 200, 1, true)),
                [Key(GameHudPart.Compass)] = new LayoutPiece(new(HudAnchor.TopLeft, 0, 0, 1, true)),
            },
        })!;
        Assert.True(Ui.Layouts.TryReadCode("try this: " + code, out var info, out var reason));
        Assert.Null(reason);
        Assert.Equal(("Raid", 1, 2, 2), (info.DisplayName, info.Windows, info.HudPieces, info.MissingPlaces));
        Assert.Equal(["late"], info.MissingMods);
        Assert.Equal(2, info.Hidden.Count);
        Assert.Empty(Ui.Layouts.All);  // reading saves nothing
        Assert.Equal("Raid", Ui.Layouts.SaveCode(code)!.DisplayName);
        Assert.Equal("Raid (2)", Ui.Layouts.SaveCode(code)!.DisplayName);
        Assert.Null(HudLayouts.Read(new("late", "meter")));  // saving a pasted one uses nothing
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Use("Raid"));
        FlushAll();
        Restart();

        var mod = Mod("late");
        var panel = Panel(mod);
        Assert.True(Hid(panel));
        var window = Window(mod);
        Frame(window);
        Assert.Equal((480f, 540f), (_pos!.Value.X, _pos.Value.Y));
        Assert.Empty(Ui.Layouts.Find("raid")!.MissingMods);
        // the layout still has them after another game start without the mod
        _here.Clear();
        Assert.Equal(["late"], Ui.Layouts.Find("Raid")!.MissingMods);
    }

    [Fact]
    public void A_mod_that_is_loaded_again_finds_its_panel_where_the_layout_put_it()
    {
        var mod = Mod("meter");
        var panel = Panel(mod);
        Save(panel.Key, new(HudAnchor.TopLeft, 700, 300));
        Plan();
        var there = panel.Rect;
        Ui.Layouts.Save("A");
        Save(panel.Key, null);
        mod.Retire();
        Ui.Layouts.Use("A");
        var again = Panel(Mod("meter"));
        Assert.Equal(there, again.Rect);
    }

    [Fact]
    public void A_mods_handler_goes_with_the_mod_and_a_late_call_does_nothing()
    {
        var mod = Mod("listener");
        var times = 0;
        HostAccess.Current = mod;
        Ui.Layouts.Applied += _ => times++;
        Ui.Layouts.Save("A");
        Ui.Layouts.Use("A");
        Assert.Equal(1, times);
        mod.Retire();
        UiEngine.Retire(mod);
        Assert.Null(Ui.Layouts.Save("B"));
        Assert.Equal(UiLayoutResult.Unavailable, Ui.Layouts.Use("A"));
        Assert.Equal(UiLayoutResult.Unavailable, Ui.Layouts.Remove("A"));
        HostAccess.Current = null;
        Ui.Layouts.Use("A");
        Assert.Equal(1, times);
        Assert.Equal(["A"], Ui.Layouts.All.Select(l => l.DisplayName));
    }

    // ---- other displays ----

    public static TheoryData<float, float, float> Displays => new()
    {
        { 1280, 800, 1 }, { 1920, 1080, 1 }, { 3440, 1440, 1 }, { 3840, 2160, 1 }, { 3840, 2160, 2 }, { 1280, 800, 1.5f }, { 1920, 1080, 2 },
    };

    [Theory]
    [MemberData(nameof(Displays))]
    public void Everything_is_on_the_screen_on_another_display(float w, float h, float scale)
    {
        // made on a 3440x1440: pieces in every corner of it
        Display(3440, 1440);
        Game(2580);
        var mod = Mod("grimoire");
        var window = Window(mod);
        Drag(window, new UiRect(3000, 1100, 430, 330));
        var corners = new List<HudPanel>();
        foreach (var a in Enum.GetValues<HudAnchor>())
        {
            var p = Panel(mod, "p" + a);
            Save(p.Key, new(HudAnchor.TopLeft, (int)a % 3 * 1600, (int)a / 3 * 660, 1.2f));
            corners.Add(p);
        }
        Save(Key(GameHudPart.Vitals), new(HudAnchor.TopLeft, 2580 - 430 - 40, 0));   // from the left to the right edge
        Save(Key(GameHudPart.Quests), new(HudAnchor.TopLeft, -(2580 - 420), 0));     // from the right to the left edge
        Save(Key(GameHudPart.Compass), new(HudAnchor.TopLeft, 0, 900));              // stays in the middle
        Plan();
        Assert.NotNull(Ui.Layouts.Save("Wide"));
        var code = Ui.Layouts.ToCode("Wide")!;

        Restart();
        Display(w, h, scale);
        var canvas = w / h * 1080;
        Game(canvas);
        Ui.Layouts.SaveCode(code);
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Use("Wide"));
        Plan();
        foreach (var p in corners)
        {
            Assert.InRange(p.Rect.X, 0, w - p.Rect.Width);
            Assert.InRange(p.Rect.Y, 0, h - p.Rect.Height);
        }
        // the four corners are still the four corners
        Assert.True(corners[0].Rect.X < w / 3 && corners[0].Rect.Y < h / 3);
        Assert.True(corners[2].Rect.X + corners[2].Rect.Width > w * 2 / 3 && corners[2].Rect.Y < h / 3);
        Assert.True(corners[8].Rect.X + corners[8].Rect.Width > w * 2 / 3 && corners[8].Rect.Y + corners[8].Rect.Height > h * 2 / 3);
        Frame(window);
        var (px, py, ax, ay) = _pos!.Value;
        var (sw, sh) = _size!.Value;
        Assert.InRange(px - ax * sw, -1, w - sw + 1);
        Assert.InRange(py - ay * sh, -1, h - sh + 1);
        var vitals = GameRect(GameHudPart.Vitals);
        Assert.Equal(canvas - 430, vitals.X, 0);  // at the right edge of this display, as far in as it was
        Assert.InRange(GameRect(GameHudPart.Quests).X, -1, 25);
        Assert.Equal(canvas / 2 - 320, GameRect(GameHudPart.Compass).X, 0);
    }

    [Fact]
    public void A_part_moved_past_the_edge_of_a_smaller_screen_is_put_back_inside()
    {
        // the offset of a wide display, as an older file or another Kiln could have it (no width said)
        Game(1728);
        var there = new UiLayoutData { Name = "x", Pieces = new Dictionary<HudPanelKey, LayoutPiece?> { [Key(GameHudPart.Vitals)] = new LayoutPiece(new(HudAnchor.TopLeft, 2100, -900)) } };
        UiLayoutStore.Put(there);
        Ui.Layouts.Use("x");
        Game(1728);
        var r = GameRect(GameHudPart.Vitals);
        Assert.InRange(r.X, 0, 1728 - r.Width);
        Assert.InRange(r.Y, 0, 1080 - r.Height);
    }

    // ---- names ----

    [Fact]
    public void Layouts_are_renamed_saved_over_and_removed()
    {
        var panel = Panel(Mod("meter"));
        Assert.Null(Ui.Layouts.Save(" \t"));
        Ui.Layouts.Save("A");
        Ui.Layouts.Save("B");
        Ui.Layouts.Use("A");
        Save(panel.Key, new(HudAnchor.TopLeft, 500, 500, 1, true));
        Assert.Equal(1, Ui.Layouts.Save("a")!.HudPieces);
        Assert.Equal(["a", "B"], Ui.Layouts.All.Select(l => l.DisplayName));
        Assert.Equal(UiLayoutResult.NameTaken, Ui.Layouts.Rename("a", "b"));
        Assert.Equal(UiLayoutResult.BadName, Ui.Layouts.Rename("a", "  "));
        Assert.Equal(UiLayoutResult.NotFound, Ui.Layouts.Rename("c", "d"));
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Rename("a", "A"));
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Rename("A", "Raid"));
        Assert.Equal("Raid", Ui.Layouts.LastUsed!.DisplayName);
        FlushAll();
        Restart();
        Assert.Equal(["Raid", "B"], Ui.Layouts.All.Select(l => l.DisplayName));
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Remove("raid"));
        Assert.Equal(UiLayoutResult.NotFound, Ui.Layouts.Remove("Raid"));
        Assert.Null(Ui.Layouts.LastUsed);
        Assert.Equal(UiLayoutResult.NotFound, Ui.Layouts.Use("Raid"));
        FlushAll();
        Restart();
        Assert.Equal(["B"], Ui.Layouts.All.Select(l => l.DisplayName));
    }

    // ---- files and profiles ----

    private string LayoutsFile => Path.Combine(_root, "data", "kiln-ui", "layouts.json");

    [Fact]
    public void Every_profile_has_the_layouts_and_its_own_arrangement_and_way_back()
    {
        var panel = Panel(Mod("meter"));
        Save(panel.Key, new(HudAnchor.TopLeft, 300, 200));
        Ui.Layouts.Save("A");
        Save(panel.Key, new(HudAnchor.TopLeft, 1, 1));
        Ui.Layouts.Use("A");
        // the other profile, before anything of the first was written
        var first = KilnPaths.Config;
        KilnPaths.Config = Path.Combine(_root, "profiles", "two");
        Assert.Equal(["A"], Ui.Layouts.All.Select(l => l.DisplayName));
        Assert.Null(Ui.Layouts.LastUsed);
        Assert.False(Ui.Layouts.CanUndo);
        HudLayouts.Load();
        Assert.Null(HudLayouts.Read(panel.Key));
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Use("A"));
        Assert.Equal(300, HudLayouts.Read(panel.Key)!.Value.OffsetX);
        // and back: the first one's step is still there
        KilnPaths.Config = first;
        HudLayouts.Load();
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Undo());
        Assert.Equal(1, HudLayouts.Read(panel.Key)!.Value.OffsetX);
        FlushAll();
        Assert.True(File.Exists(Path.Combine(_root, "profiles", "two", UiLayoutUndo.FileName)));
        Assert.True(File.Exists(Path.Combine(first, UiLayoutUndo.FileName)));
    }

    [Fact]
    public void A_window_moved_just_before_the_profile_changed_is_still_saved()
    {
        var window = Window(Mod("grimoire"));
        Drag(window, new UiRect(100, 100, 400, 300));
        var first = KilnPaths.Config;
        KilnPaths.Config = Path.Combine(_root, "profiles", "two");
        Assert.Null(UiPlacements.Get("grimoire", true, "list"));
        UiPlacements.Flush();
        Assert.Contains("grimoire", File.ReadAllText(Path.Combine(first, "ui-placement.json")));
        Assert.False(File.Exists(Path.Combine(_root, "profiles", "two", "ui-placement.json")));
    }

    [Theory]
    [InlineData("not json {")]
    [InlineData("""{"version":2,"layouts":[],"new":"things"}""")]
    [InlineData("""{"layouts":[]}""")]
    [InlineData("""[]""")]
    public void A_file_that_cannot_be_read_or_is_newer_is_never_written_over(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LayoutsFile)!);
        File.WriteAllText(LayoutsFile, text);
        var undo = Path.Combine(KilnPaths.Config, UiLayoutUndo.FileName);
        Directory.CreateDirectory(KilnPaths.Config);
        File.WriteAllText(undo, text);
        Restart();
        Assert.True(UiLayoutStore.IsReadOnly);
        Assert.NotNull(Ui.Layouts.Save("A"));  // works until the game is closed
        Assert.Equal(UiLayoutResult.Done, Ui.Layouts.Use("A"));
        FlushAll();
        Assert.Equal(text, File.ReadAllText(LayoutsFile));
        Assert.Equal(text, File.ReadAllText(undo));
    }

    [Fact]
    public void A_file_with_wrong_things_in_it_gives_the_layouts_that_are_right()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LayoutsFile)!);
        File.WriteAllText(LayoutsFile, """
        {"version":1,"layouts":[
          5, {"name":7}, {"name":"  "}, {"mods":{}},
          {"name":"Good","width":-4,"mods":{"m":{"windows":{"a":{"x":0.5,"y":0.5,"width":10,"height":10},"b":{"x":"no"},"c":null},"hud":{"p":{"anchor":"Nowhere"},"q":null},"other":{"x":1}},"n":3},
           "bars":{"mana":{"dx":1e9,"hidden":true,"fill":"#ff0000","follow":7},"order":["mana"]}},
          {"name":"good","mods":{}}, {"name":"Two"}
        ]}
        """);
        Restart();
        Assert.Equal(["good", "Two"], UiLayoutStore.All().Select(l => l.Name));
        var one = UiLayoutJson.Read(System.Text.Json.JsonDocument.Parse("""{"name":"G","mods":{"m":{"windows":{"a":{"x":0.5,"y":0.5,"width":10,"height":10},"b":{"x":"no"},"c":null},"hud":{"p":{"anchor":"Nowhere"},"q":null}}},"bars":{"mana":{"dx":1e9,"hidden":true,"fill":"#ff0000","follow":7}}}""").RootElement)!;
        Assert.Equal(["a", "c"], one.Windows.Keys.Select(k => k.Id));
        Assert.Equal(["q"], one.Pieces.Keys.Select(k => k.Id));
        Assert.Equal(new BarPlace(0, 0, true), one.Bars!.Mana);
    }

    [Fact]
    public void A_layout_another_game_of_this_folder_saved_meanwhile_is_kept()
    {
        Ui.Layouts.Save("Mine");
        FlushAll();
        var file = JsonNode.Parse(File.ReadAllText(LayoutsFile))!;
        file["layouts"]!.AsArray().Add(new JsonObject { ["name"] = "Theirs" });
        File.WriteAllText(LayoutsFile, file.ToJsonString());
        Ui.Layouts.Save("Mine too");
        FlushAll();
        Assert.Equal(["Mine", "Theirs", "Mine too"], Ui.Layouts.All.Select(l => l.DisplayName));
        Restart();
        Assert.Equal(["Mine", "Theirs", "Mine too"], Ui.Layouts.All.Select(l => l.DisplayName));
    }

    [Fact]
    public void A_saved_layout_is_the_same_after_a_restart()
    {
        var l = UiLayoutCodeTests.Sample(20, 20);
        UiLayoutStore.Put(l);
        FlushAll();
        Restart();
        var back = UiLayoutStore.Find(l.Name)!;
        Assert.Equal(UiLayoutCode.Write(l), UiLayoutCode.Write(back));
        Assert.Equal(l.Bars, back.Bars);
    }

    [Fact]
    public void A_game_that_never_uses_layouts_reads_and_writes_nothing_of_them()
    {
        var mod = Mod("grimoire");
        var window = Window(mod);
        Panel(mod);
        Drag(window, new UiRect(100, 100, 400, 300));
        FlushAll();
        UiEngine.Retire(mod);
        Assert.False(Directory.Exists(Path.Combine(_root, "data")));
        Assert.False(File.Exists(Path.Combine(KilnPaths.Config, UiLayoutUndo.FileName)));
        // nor does a look at the empty list make a file
        Assert.Empty(Ui.Layouts.All);
        FlushAll();
        Assert.False(Directory.Exists(Path.Combine(_root, "data")));
    }

    [Fact]
    public void The_import_of_an_older_hud_mod_still_sees_that_the_player_has_arranged_parts()
    {
        Game(1920);
        Save(Key(GameHudPart.Compass), new(HudAnchor.TopLeft, 10, 10));
        Ui.Layouts.Save("A");
        Save(Key(GameHudPart.Compass), null);
        Assert.False(HudLayouts.Any(HudPanels.IsGameKey));
        Ui.Layouts.Use("A");
        Assert.True(HudLayouts.Any(HudPanels.IsGameKey));
        Assert.Equal(HudLayouts.ImportWriteResult.ExistingLayout, HudLayouts.TryWriteImportPartsAndBars(KilnPaths.Config,
            new Dictionary<HudPanelKey, HudPanelLayout> { [Key(GameHudPart.Vitals)] = new(HudAnchor.TopLeft, 1, 1) }, BarsLayout.None));
        FlushAll();
        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(KilnPaths.Config, HudLayouts.FileName)))!;
        Assert.Equal(1, (int)file["version"]!);
        Assert.Equal(10, (int)file["mods"]!["@kiln"]!["game-compass"]!["offsetX"]!);
    }

    [Fact]
    public void Without_an_overlay_there_are_no_layouts_and_nothing_throws()
    {
        FakeUiTable.StatusError = "the overlay's drawing is off: test";
        Assert.False(Ui.Layouts.Available);
        Assert.Empty(Ui.Layouts.All);
        Assert.Null(Ui.Layouts.Save("A"));
        Assert.Null(Ui.Layouts.Find("A"));
        Assert.Null(Ui.Layouts.ToCode("A"));
        Assert.Null(Ui.Layouts.SaveCode("KILNUI1:abcd"));
        Assert.False(Ui.Layouts.TryReadCode("KILNUI1:abcd", out _, out var reason));
        Assert.NotEmpty(reason);
        Assert.Equal(UiLayoutResult.Unavailable, Ui.Layouts.Use("A"));
        Assert.Equal(UiLayoutResult.Unavailable, Ui.Layouts.Undo());
        Assert.False(Ui.Layouts.CanUndo);
    }

    // ---- the page ----

    private static void Answer(ConfirmRequest? asked, bool yes)
    {
        Assert.NotNull(asked);
        asked.Answer(yes);
    }

    [Fact]
    public void The_page_shows_a_pasted_layout_before_it_saves_it()
    {
        var page = new PageHud();
        page.StartLayouts(null, "no code here");
        Assert.Equal((PageHud.LayoutNowKey, null, "There is no layout code on your clipboard. A code starts with KILNUI1:"), page.LayoutsNow);
        page.StartLayouts(null, "KILNUI7:abcd");
        Assert.Equal("This code was made with a newer Kiln. Update Kiln to use it.", page.LayoutsNow.Said);
        var code = UiLayoutCode.Write(UiLayoutCodeTests.Sample())!;
        page.StartLayouts(null, code[..^9]);
        Assert.Equal("This code is not complete. Copy all of it and try again.", page.LayoutsNow.Said);
        page.StartLayouts(null, code);
        Assert.Equal((PageHud.LayoutNowKey, UiLayoutCodeTests.Sample().Name, ""), page.LayoutsNow);
        Assert.Empty(UiLayoutStore.All());
        page.Hidden();
        Assert.Null(page.LayoutsNow.Pasted);  // leaving the page drops it
    }

    [Fact]
    public void The_page_copies_a_code_and_says_when_a_chat_message_cannot_hold_it()
    {
        var copy = PageHud.CopyText;
        try
        {
            var copied = "";
            PageHud.CopyText = t => { copied = t; return true; };
            var page = new PageHud();
            page.CopyLayout(UiLayoutCodeTests.Sample());
            Assert.StartsWith(UiLayoutCode.Prefix, copied);
            Assert.Equal("Copied. Paste it into a chat to share it.", page.LayoutsNow.Said);
            page.CopyLayout(UiLayoutCodeTests.Sample(400, 400));
            Assert.InRange(copied.Length, PageHud.ChatMessage + 1, UiLayoutCode.MaxCode);
            Assert.Contains("Discord takes 2,000", page.LayoutsNow.Said);
            PageHud.CopyText = _ => false;
            page.CopyLayout(UiLayoutCodeTests.Sample());
            Assert.Equal("The clipboard could not be used. Try again.", page.LayoutsNow.Said);
        }
        finally { PageHud.CopyText = copy; }
    }

    [Fact]
    public void The_page_asks_before_it_saves_over_or_removes_a_layout()
    {
        ConfirmPanel.ResetForTests();
        try
        {
            ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
            var panel = Panel(Mod("meter"));
            var page = new PageHud();
            page.SaveLayout("  ");
            Assert.Equal("Give it a name first.", page.LayoutsNow.Said);
            page.SaveLayout("A");
            Assert.Equal((PageHud.LayoutKey("A"), "Saved as A."), (page.LayoutsNow.Row, page.LayoutsNow.Said));
            Save(panel.Key, new(HudAnchor.TopLeft, 500, 500));
            page.SaveLayout("a");  // asks: nothing yet
            Assert.Equal(0, UiLayoutStore.Find("A")!.PieceCount);
            Answer(ConfirmPanel.Current, false);
            Assert.Equal(0, UiLayoutStore.Find("A")!.PieceCount);
            Answer(page.AskSaveOver("A"), true);
            Assert.Equal(1, UiLayoutStore.Find("A")!.PieceCount);
            Answer(page.AskRemoveLayout("A"), false);
            Assert.NotNull(UiLayoutStore.Find("A"));
            Answer(page.AskRemoveLayout("A"), true);
            Assert.Null(UiLayoutStore.Find("A"));
            Assert.Equal(PageHud.LayoutNowKey, page.LayoutsNow.Row);
        }
        finally { ConfirmPanel.ResetForTests(); }
    }
}
