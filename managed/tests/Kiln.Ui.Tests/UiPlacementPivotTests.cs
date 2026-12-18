// SPDX-License-Identifier: MIT
// A window's remembered corner and first-use pivot (33.x, REQUESTS "remembered window placement for content-sized windows"):
// UiWindow.RememberedPlacement read before the first frame, UiWindowOptions.RememberPivot kept in ui-placement.json as an
// optional anchor beside the centre (an older Kiln reads the centre), an old centre converted through its size, the top left
// corner kept while an AutoResize window's contents grow (no drift), UI scale and aspect changes, a corrupt anchor, docking's
// kept position, FirstUsePivot scoped to the mod and id, the one-shot clamp once ImGui knows the size, and the precedence
// (MoveTo / Resize, then the remembered placement, then Position with FirstUsePivot). A fake kiln.ui table records the
// SetNextWindowPos / SetNextWindowSize calls and answers WindowRect.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiPlacementTests;

[Collection(UiSerial.Name)]
public sealed unsafe class UiPlacementPivotTests : IDisposable
{
    private const uint Always = 1, FirstUseEver = 4, Appearing = 8;

    private static readonly List<(float X, float Y, uint Cond, float Px, float Py)> Pos = [];
    private static readonly List<(float W, float H, uint Cond)> Size = [];
    private static (float X, float Y, float W, float H) _rect;
    // what the window's own draw callback leaves WindowRect at (a child region inside UiKit.BeginBody)
    private static (float X, float Y, float W, float H)? _inner;

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-pivot-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _made = [];
    private readonly FakeUiTable.Backend _backend = new();
    private readonly ModContext _mod;

    public UiPlacementPivotTests()
    {
        FakeUiTable.Install();
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.SetNextWindowPos = &SetPos;
        t.SetNextWindowSize = &SetSize;
        t.Begin = &Begin;
        t.WindowRect = &GetRect;
        Backend.Current = _backend;
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);
        _mod = HostAccess.CreateContext(new ModInfo("busyhands", "Busy Hands", "1.0.0", _root), 0, _root);
        Viewport(1920, 1080, 1);
        Pos.Clear();
        Size.Clear();
        _rect = default;
        _inner = null;
    }

    public void Dispose()
    {
        foreach (var d in _made) d.Dispose();
        UiPlacements.ResetForTests();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetPos(float x, float y, uint cond, float px, float py) => Pos.Add((x, y, cond, px, py));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetSize(float w, float h, uint cond) => Size.Add((w, h, cond));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Begin(NativeStr title, byte* open, uint flags) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetRect(float* x, float* y, float* w, float* h)
    {
        var r = _inner ?? _rect;
        *x = r.X;
        *y = r.Y;
        *w = r.W;
        *h = r.H;
    }

    private static void Viewport(float w, float h, float scale) =>
        UiEngine.DrawContext.Frame = new UiNative.Frame { Width = w, Height = h, DpiScale = scale };

    private UiWindow Window(UiWindowOptions o, string title = "Hands", Action<UiDraw>? draw = null)
    {
        var w = UiEngine.AddWindow(new UiWindow(title, draw ?? (_ => { }), o, _mod));
        _made.Add(w);
        return w;
    }

    private static ((float X, float Y, uint Cond, float Px, float Py)? Pos, (float W, float H, uint Cond)? Size) Frame(UiWindow w)
    {
        Pos.Clear();
        Size.Clear();
        _inner = null;
        UiEngine.DrawWindow(UiEngine.DrawContext, w);
        return (Pos.Count > 0 ? Pos[^1] : null, Size.Count > 0 ? Size[^1] : null);
    }

    private string PlacementFile => Path.Combine(_root, "config", "ui-placement.json");

    private void Write(string json) => File.WriteAllText(PlacementFile, json);

    private JsonNode Saved(string id = "Hands")
    {
        UiPlacements.Flush();
        return JsonNode.Parse(File.ReadAllText(PlacementFile))!["mods"]!["busyhands"]!["windows"]![id]!;
    }

    // a game start: the window is made again and reads the file
    private void Restart(UiWindow old)
    {
        UiPlacements.Flush();
        old.Dispose();
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);
    }

    private static void Near(SavedWindowPlacement? want, SavedWindowPlacement? got)
    {
        Assert.NotNull(got);
        Assert.Equal(want!.X, got!.X, 4);
        Assert.Equal(want.Y, got.Y, 4);
        Assert.Equal((want.PivotX, want.PivotY, want.Width, want.Height), (got.PivotX, got.PivotY, got.Width, got.Height));
    }

    private static void At((float X, float Y, uint Cond, float Px, float Py) want, (float X, float Y, uint Cond, float Px, float Py)? got)
    {
        Assert.NotNull(got);
        Assert.Equal(want.X, got!.Value.X, 2);
        Assert.Equal(want.Y, got.Value.Y, 2);
        Assert.Equal((want.Cond, want.Px, want.Py), (got.Value.Cond, got.Value.Px, got.Value.Py));
    }

    private static readonly UiWindowOptions Corner = new() { AutoResize = true, RememberPlacement = true, RememberPivot = (0, 0) };

    // ---- the options ----

    [Fact]
    public void Window_and_option_display_names_are_never_blank()
    {
        var w = Window(new UiWindowOptions(), "##technical");
        Assert.Equal("Window", w.DisplayName);
        Assert.False(string.IsNullOrWhiteSpace(w.Options.DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(Corner.DisplayName));
        w.Title = "Coffre##hidden";
        w.TitleNote = "3";
        Assert.Equal("Coffre", w.DisplayName);
    }

    [Fact]
    public void The_new_options_are_off_by_default_and_change_nothing()
    {
        var o = new UiWindowOptions();
        Assert.Null(o.FirstUsePivot);
        Assert.Null(o.RememberPivot);
        var w = Window(new UiWindowOptions { RememberPlacement = true, Width = 400, Height = 300, Position = (0.25f, 0.75f) });
        var (pos, size) = Frame(w);
        // a remembering window's options place and size apply whenever it appears (Appearing), not FirstUseEver: imgui.ini
        // already holds this window's stable id, so FirstUseEver would be skipped and a stale place or size would win
        Assert.Equal((480f, 810f, Appearing, 0.5f, 0.5f), pos);
        Assert.Equal((400f, 300f, Appearing), size);
        _rect = (100, 50, 400, 300);
        Frame(w);
        var saved = Saved();
        Assert.Null(saved["anchor"]);  // nothing new in the file without the option
        Assert.Equal(300.0 / 1920, (double)saved["x"]!, 4);
    }

    [Theory]
    [InlineData(-0.1f, 0f)]
    [InlineData(0f, 1.5f)]
    [InlineData(float.NaN, 0f)]
    public void A_pivot_outside_the_window_is_refused_when_the_window_is_made(float x, float y)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UiWindow("A", _ => { }, new UiWindowOptions { RememberPivot = (x, y) }, _mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UiWindow("A", _ => { }, new UiWindowOptions { FirstUsePivot = (x, y) }, _mod));
    }

    // ---- RememberedPlacement ----

    [Fact]
    public void RememberedPlacement_is_null_without_remembering_or_before_anything_is_remembered()
    {
        Assert.Null(Window(new UiWindowOptions { StartOpen = false }, "Plain").RememberedPlacement);
        Assert.Null(Window(new UiWindowOptions { StartOpen = false, RememberPlacement = true }).RememberedPlacement);
    }

    [Fact]
    public void RememberedPlacement_reads_an_older_Kiln_s_centre_before_the_first_frame_without_a_viewport()
    {
        Write("""{"version": 1, "mods": {"busyhands": {"windows": {"Hands": {"x": 0.25, "y": 0.5, "width": 400, "height": 300}}}}}""");
        UiEngine.DrawContext.Frame = default;  // no viewport at all
        var w = Window(new UiWindowOptions { StartOpen = false, RememberPlacement = true, RememberPivot = (0, 0) });
        var p = w.RememberedPlacement!;
        Assert.Equal(new SavedWindowPlacement(0.25f, 0.5f, 0.5f, 0.5f, 400, 300), p);
        Assert.False(w.Open);
        Assert.StartsWith("Saved placement: centre at 25%, 50%", p.DisplayName);
    }

    [Fact]
    public void RememberedPlacement_is_null_once_the_window_is_removed()
    {
        Write("""{"mods": {"busyhands": {"windows": {"Hands": {"x": 0.25, "y": 0.5, "width": 400, "height": 300}}}}}""");
        var w = Window(new UiWindowOptions { RememberPlacement = true });
        Assert.NotNull(w.RememberedPlacement);
        w.Dispose();
        Assert.Null(w.RememberedPlacement);
    }

    [Fact]
    public void Two_ids_keep_their_own_placements()
    {
        Write("""
        {"mods": {"busyhands": {"windows": {
          "a": {"x": 0.1, "y": 0.2, "width": 100, "height": 100, "anchor": {"x": 0.05, "y": 0.1, "pivotX": 0, "pivotY": 0}},
          "b": {"x": 0.9, "y": 0.8, "width": 200, "height": 100}}}}}
        """);
        var a = Window(new UiWindowOptions { RememberPlacement = true, PlacementId = "a", RememberPivot = (0, 0) }, "Same title");
        var b = Window(new UiWindowOptions { RememberPlacement = true, PlacementId = "b" }, "Same title");
        Assert.Equal(new SavedWindowPlacement(0.05f, 0.1f, 0, 0, 100, 100), a.RememberedPlacement);
        Assert.Equal(new SavedWindowPlacement(0.9f, 0.8f, 0.5f, 0.5f, 200, 100), b.RememberedPlacement);
        Assert.Contains("top left corner", a.RememberedPlacement!.DisplayName);
    }

    // ---- RememberPivot ----

    [Fact]
    public void The_top_left_corner_round_trips_through_the_file_with_the_centre_beside_it()
    {
        var w = Window(Corner);
        Frame(w);
        _rect = (100, 50, 400, 300);  // the player left it here
        Frame(w);
        var saved = Saved();
        Assert.Equal(300.0 / 1920, (double)saved["x"]!, 4);  // the centre, for an older Kiln
        Assert.Equal(200.0 / 1080, (double)saved["y"]!, 4);
        Assert.Equal(100.0 / 1920, (double)saved["anchor"]!["x"]!, 4);
        Assert.Equal(50.0 / 1080, (double)saved["anchor"]!["y"]!, 4);
        Assert.Equal(0.0, (double)saved["anchor"]!["pivotX"]!);
        Assert.Equal(0.0, (double)saved["anchor"]!["pivotY"]!);
        Restart(w);
        var again = Window(Corner);
        Near(new SavedWindowPlacement(100f / 1920, 50f / 1080, 0, 0, 400, 300), again.RememberedPlacement);
        var (pos, size) = Frame(again);
        Assert.Null(size);  // AutoResize: its contents size it
        Assert.Equal(Appearing, pos!.Value.Cond);
        Assert.Equal((0f, 0f), (pos.Value.Px, pos.Value.Py));
        Assert.Equal(100f, pos.Value.X, 2);
        Assert.Equal(50f, pos.Value.Y, 2);
    }

    [Fact]
    public void An_auto_sized_window_that_grows_keeps_its_top_left_corner_across_starts()
    {
        var w = Window(Corner);
        Frame(w);
        _rect = (100, 50, 400, 300);
        Frame(w);
        for (var i = 0; i < 3; i++)
        {
            Restart(w);
            w = Window(Corner);
            var (pos, _) = Frame(w);
            Assert.Equal(100f, pos!.Value.X, 2);
            Assert.Equal(50f, pos.Value.Y, 2);
            _rect = (100, 50, 400, 300 + 150 * (i + 1));  // its contents grew downward
            Frame(w);
        }
        Assert.Equal(100.0 / 1920, (double)Saved()["anchor"]!["x"]!, 4);
        Assert.Equal(50.0 / 1080, (double)Saved()["anchor"]!["y"]!, 4);
    }

    [Fact]
    public void Without_the_option_the_same_window_drifts_as_before()
    {
        var o = new UiWindowOptions { AutoResize = true, RememberPlacement = true };
        var w = Window(o);
        Frame(w);
        _rect = (100, 50, 400, 300);
        Frame(w);
        Restart(w);
        w = Window(o);
        var (pos, _) = Frame(w);
        Assert.Equal((0.5f, 0.5f), (pos!.Value.Px, pos.Value.Py));  // the centre, where the old size put it
        Assert.Equal(300f, pos.Value.X, 2);
        Assert.Equal(200f, pos.Value.Y, 2);
    }

    [Theory]
    [InlineData(1f, 760f, 390f)]
    [InlineData(2f, 560f, 240f)]
    public void An_older_Kiln_s_centre_is_converted_through_its_size_at_this_scale(float scale, float x, float y)
    {
        Write("""{"mods": {"busyhands": {"windows": {"Hands": {"x": 0.5, "y": 0.5, "width": 400, "height": 300}}}}}""");
        Viewport(1920, 1080, scale);
        var w = Window(Corner);
        var (pos, _) = Frame(w);
        At((x, y, Appearing, 0f, 0f), pos);
        _rect = (x, y, 400 * scale, 300 * scale);
        Frame(w);
        Assert.Equal(x / 1920, (double)Saved()["anchor"]!["x"]!, 4);  // kept for the corner from now on
    }

    [Fact]
    public void A_remembered_corner_ignores_a_new_UI_scale_and_follows_a_new_aspect()
    {
        Write("""
        {"mods": {"busyhands": {"windows": {"Hands": {"x": 0.2, "y": 0.2, "width": 400, "height": 300,
          "anchor": {"x": 0.05, "y": 0.1, "pivotX": 0, "pivotY": 0}}}}}}
        """);
        Viewport(1920, 1080, 2);
        var w = Window(Corner);
        var (pos, _) = Frame(w);
        Assert.Equal(96f, pos!.Value.X, 2);
        Assert.Equal(108f, pos.Value.Y, 2);
        Restart(w);
        Viewport(2560, 1080, 1);
        w = Window(Corner);
        (pos, _) = Frame(w);
        Assert.Equal(128f, pos!.Value.X, 2);
        Assert.Equal(108f, pos.Value.Y, 2);
    }

    [Theory]
    [InlineData("""{"x": 0.1, "y": 0.1, "pivotX": 2, "pivotY": 0}""")]
    [InlineData("""{"x": "left", "y": 0.1, "pivotX": 0, "pivotY": 0}""")]
    [InlineData("""[0.1, 0.1]""")]
    [InlineData("""{"y": 0.1, "pivotX": 0, "pivotY": 0}""")]
    public void A_bad_anchor_is_dropped_and_the_centre_still_places_the_window(string anchor)
    {
        Write("""{"mods": {"busyhands": {"windows": {"Hands": {"x": 0.5, "y": 0.5, "width": 400, "height": 300, "anchor": """ + anchor + "}}}}}");
        var w = Window(Corner);
        Assert.Equal(new SavedWindowPlacement(0.5f, 0.5f, 0.5f, 0.5f, 400, 300), w.RememberedPlacement);
        var (pos, _) = Frame(w);
        At((760f, 390f, Appearing, 0f, 0f), pos);
    }

    [Fact]
    public void A_window_that_dropped_the_option_reads_the_centre_again()
    {
        Write("""
        {"mods": {"busyhands": {"windows": {"Hands": {"x": 0.2, "y": 0.3, "width": 400, "height": 300,
          "anchor": {"x": 0.1, "y": 0.2, "pivotX": 0, "pivotY": 0}}}}}}
        """);
        var w = Window(new UiWindowOptions { RememberPlacement = true });
        var (pos, _) = Frame(w);
        At((384f, 324f, Appearing, 0.5f, 0.5f), pos);
    }

    [Fact]
    public void Another_pivot_is_converted_from_the_kept_anchor()
    {
        Write("""
        {"mods": {"busyhands": {"windows": {"Hands": {"x": 0.2, "y": 0.3, "width": 400, "height": 300,
          "anchor": {"x": 0.1, "y": 0.2, "pivotX": 0, "pivotY": 0}}}}}}
        """);
        var w = Window(new UiWindowOptions { RememberPlacement = true, RememberPivot = (1, 1) });
        var (pos, size) = Frame(w);
        Assert.Equal((400f, 300f, Appearing), size);
        Assert.Equal(192f + 400, pos!.Value.X, 2);  // the bottom right corner of the same rect
        Assert.Equal(216f + 300, pos.Value.Y, 2);
        Assert.Equal((1f, 1f), (pos.Value.Px, pos.Value.Py));
    }

    [Fact]
    public void A_drag_resize_cycle_keeps_writing_the_corner()
    {
        var w = Window(new UiWindowOptions { RememberPlacement = true, RememberPivot = (0, 0), Width = 400, Height = 300 });
        Frame(w);
        foreach (var r in new[] { (300f, 200f, 400f, 300f), (300f, 200f, 600f, 500f), (10f, 20f, 600f, 500f), (10f, 20f, 200f, 100f) })
        {
            _rect = r;
            Frame(w);
            Assert.Equal(new SavedWindowPlacement(r.Item1 / 1920, r.Item2 / 1080, 0, 0, r.Item3, r.Item4), w.RememberedPlacement);
        }
    }

    [Fact]
    public void A_dock_s_place_keeps_the_remembered_corner()
    {
        var w = Window(Corner);
        Frame(w);
        _rect = (100, 50, 400, 300);
        Frame(w);
        var vp = new UiViewport(1920, 1080, 1);
        w.Placer.Drawn(vp, 900, 700, 420, 310, visible: true, keepPosition: true);  // placed by a dock, resized
        var p = w.RememberedPlacement!;
        Assert.Equal(100f / 1920, p.X, 5);
        Assert.Equal(50f / 1080, p.Y, 5);
        Assert.Equal((420f, 310f), (p.Width, p.Height));
    }

    [Fact]
    public void Once_ImGui_knows_the_size_a_corner_near_the_edge_is_moved_inside_once()
    {
        // left at the bottom right while small; the contents are bigger this start
        Write("""
        {"mods": {"busyhands": {"windows": {"Hands": {"x": 0.9, "y": 0.9, "width": 200, "height": 100,
          "anchor": {"x": 0.85, "y": 0.85, "pivotX": 0, "pivotY": 0}}}}}}
        """);
        var w = Window(Corner);
        _rect = (1632, 918, 400, 300);  // ImGui sizes it to its contents in its first frame: it runs off the right and bottom
        var (pos, _) = Frame(w);
        At((1632f, 918f, Appearing, 0f, 0f), pos);
        (pos, _) = Frame(w);
        Assert.Equal((1520f, 780f, Always, 0f, 0f), pos);
        _rect = (1520, 780, 400, 300);
        (pos, _) = Frame(w);
        Assert.Equal(Appearing, pos!.Value.Cond);  // once: only the remembered place for its next appearance, no Always again
    }

    [Fact]
    public void A_fractional_pivot_round_trips_without_a_spurious_migration()
    {
        var pivot = (1f / 3, 2f / 3);
        var o = Corner with { RememberPivot = pivot };
        var w = Window(o);
        _rect = (80, 60, 450, 300);
        Frame(w);
        Restart(w);
        var saved = Window(o).RememberedPlacement!;
        Assert.Equal(pivot, (saved.PivotX, saved.PivotY));
    }

    [Fact]
    public void ImGui_truncating_restored_pixels_does_not_walk_the_corner_up_or_left()
    {
        var w = Window(Corner);
        _rect = (100, 50, 400, 300);
        Frame(w);
        for (var i = 0; i < 3; ++i)
        {
            Restart(w);
            w = Window(Corner);
            var pos = Frame(w).Pos!.Value;
            _rect = (MathF.Truncate(pos.X), MathF.Truncate(pos.Y), 400, 300 + 50 * i);
            Assert.Equal((100f, 50f), (_rect.X, _rect.Y));
            Frame(w);
        }
    }

    [Fact]
    public void An_explicit_resize_is_used_when_clamping_the_saved_point_on_open()
    {
        UiPlacements.Put("busyhands", true, "Hands", new UiPlacements.Entry(0.9f, 0.9f, 100, 80)
            { Anchor = (0.85f, 0.85f, 0, 0) });
        var w = Window(Corner with { AutoResize = false });
        w.Resize(400, 300);
        var (pos, size) = Frame(w);
        Assert.Equal((400f, 300f, Always), size);
        At((1520f, 780f, Appearing, 0, 0), pos);
    }

    [Fact]
    public void A_saved_size_larger_than_the_new_contents_does_not_push_a_corner_away_from_the_edge()
    {
        UiPlacements.Put("busyhands", true, "Hands", new UiPlacements.Entry(0.9f, 0.9f, 500, 400)
            { Anchor = (0.8f, 0.8f, 0, 0) });
        Viewport(1000, 800, 1);
        var w = Window(Corner);
        _rect = (800, 640, 180, 120);
        At((800, 640, Appearing, 0, 0), Frame(w).Pos);
        Assert.Equal(Appearing, Frame(w).Pos!.Value.Cond);
    }

    [Fact]
    public void A_reopened_window_is_clamped_after_its_new_contents_are_measured()
    {
        var w = Window(Corner);
        _rect = (1632, 918, 200, 100);
        Frame(w);
        w.Hide();
        w.Show();
        _rect = (1632, 918, 400, 300);
        Frame(w);
        At((1520, 780, Always, 0, 0), Frame(w).Pos);
    }

    [Fact]
    public void A_non_remembering_first_use_pivot_still_clamps_its_content_size_once()
    {
        var w = Window(new UiWindowOptions { AutoResize = true, Position = (0.9f, 0.9f), FirstUsePivot = (0, 0) });
        _rect = (1728, 972, 400, 300);
        Frame(w);
        At((1520, 780, Always, 0, 0), Frame(w).Pos);
        Assert.Equal(FirstUseEver, Frame(w).Pos!.Value.Cond);
    }

    private static uint _stateFlags;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte State(NativeStr name, UiNative.WindowState* state)
    {
        state->Flags = UiNative.WindowExists | _stateFlags;
        return 1;
    }

    [Fact]
    public void Hidden_measurement_does_not_replace_the_saved_rect_or_consume_the_clamp()
    {
        var saved = new UiPlacements.Entry(0.9f, 0.9f, 200, 100) { Anchor = (0.85f, 0.85f, 0, 0) };
        UiPlacements.Put("busyhands", true, "Hands", saved);
        UiNative.WindowStateOverride = &State;
        _stateFlags = 8;  // hidden while measuring, but Begin returns true
        var w = Window(Corner);
        _rect = (60, 60, 32, 32);
        Frame(w);
        Assert.Null(w.Placement);
        Assert.Equal(saved, UiPlacements.Get("busyhands", true, "Hands"));
        _stateFlags = 0;
        _rect = (1632, 918, 400, 300);
        Frame(w);
        At((1520, 780, Always, 0, 0), Frame(w).Pos);
    }

    [Theory]
    [InlineData(UiNative.WindowMoving)]
    [InlineData(UiNative.WindowResizing)]
    public void The_one_shot_clamp_does_not_override_a_live_drag_or_resize(uint flags)
    {
        var w = Window(Corner with { Position = (0.9f, 0.9f), FirstUsePivot = (0, 0) });
        _rect = (1728, 972, 400, 300);
        Frame(w);
        UiNative.WindowStateOverride = &State;
        _stateFlags = flags;
        Assert.Equal(Appearing, Frame(w).Pos!.Value.Cond);
        _stateFlags = 0;
        Assert.Equal(Appearing, Frame(w).Pos!.Value.Cond);
    }

    [Fact]
    public void A_frame_without_a_viewport_does_not_consume_the_pending_first_placement()
    {
        var w = Window(Corner with { AutoResize = false });
        w.MoveTo(0.25f, 0.5f, 0, 0);
        w.Resize(360, 240);
        Viewport(0, 0, 1);
        var noViewport = Frame(w);
        Assert.Null(noViewport.Pos);
        Assert.Null(noViewport.Size);
        Viewport(1920, 1080, 1);
        var (pos, size) = Frame(w);
        At((480, 540, Always, 0, 0), pos);
        Assert.Equal((360f, 240f, Always), size);
    }

    [Fact]
    public void The_placement_measures_the_window_not_a_child_region_its_draw_opens()
    {
        var w = Window(Corner, draw: _ => _inner = (130, 90, 200, 120));  // UiKit.BeginBody's child region
        Frame(w);
        _rect = (100, 50, 400, 300);
        Frame(w);
        Assert.Equal(new SavedWindowPlacement(100f / 1920, 50f / 1080, 0, 0, 400, 300), w.RememberedPlacement);
    }

    // ---- FirstUsePivot ----

    [Fact]
    public void FirstUsePivot_places_that_point_of_a_window_on_ImGui_s_first_use()
    {
        var w = Window(new UiWindowOptions { Position = (0.1f, 0.1f), FirstUsePivot = (0, 0) });
        At((192f, 108f, FirstUseEver, 0f, 0f), Frame(w).Pos);
        var none = Window(new UiWindowOptions { FirstUsePivot = (0, 0) }, "No position");
        Assert.Null(Frame(none).Pos);  // ignored without a position
    }

    [Fact]
    public void A_remembering_window_takes_its_first_use_spot_until_something_is_remembered()
    {
        var o = new UiWindowOptions { RememberPlacement = true, Position = (1f, 0f), FirstUsePivot = (1, 0), Width = 300, Height = 200 };
        var w = Window(o);
        var (pos, _) = Frame(w);
        Assert.Equal((1920f, 0f, Appearing, 1f, 0f), pos);  // its own first use: not an imgui.ini slot of another window
        _rect = (1620, 0, 300, 200);
        Frame(w);
        _rect = (40, 40, 300, 200);  // the player moved it
        Frame(w);
        Restart(w);
        w = Window(o);
        (pos, _) = Frame(w);
        At((190f, 140f, Appearing, 0.5f, 0.5f), pos);  // the remembered place wins over the option
    }

    [Fact]
    public void MoveTo_wins_over_the_remembered_corner_and_the_first_use_spot()
    {
        Write("""
        {"mods": {"busyhands": {"windows": {"Hands": {"x": 0.2, "y": 0.3, "width": 400, "height": 300,
          "anchor": {"x": 0.1, "y": 0.2, "pivotX": 0, "pivotY": 0}}}}}}
        """);
        var w = Window(Corner with { Position = (0.5f, 0.5f), FirstUsePivot = (0, 0) });
        w.MoveTo(0.5f, 0.5f, 1, 1);
        var (pos, _) = Frame(w);
        Assert.Equal((960f, 540f, Always, 1f, 1f), pos);
    }

    [Fact]
    public void SavedWindowPlacement_always_has_a_name()
    {
        foreach (var p in new[]
                 {
                     new SavedWindowPlacement(0, 0, 0, 0, 0, 0), new SavedWindowPlacement(1, 1, 1, 1, 1, 1),
                     new SavedWindowPlacement(float.NaN, 0.5f, 0.25f, 0.75f, 10, 10), new SavedWindowPlacement(0.5f, 0.5f, 1, 0, 1, 1),
                 })
            Assert.False(string.IsNullOrWhiteSpace(p.DisplayName));
    }
}
