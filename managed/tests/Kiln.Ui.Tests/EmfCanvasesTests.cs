// SPDX-License-Identifier: MIT
// EMF's canvases on the play HUD (EmfCanvases.cs, kiln-emf's private service "kiln.emf.canvas"): the painter's rectangle from a
// corner and the cut of every shape at it, the items from the first one drawn (the map under or not), the picture's texture
// coordinates after a cut, the tick's reading and subscribing (nothing while no canvas exists), the play-HUD-only rule, and the
// native table's marshalling. No game: a fake service, a recording target, and a fake native table of function pointers.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EmfCanvasesTests;

internal sealed class RecordingTarget : IEmfCanvasTarget
{
    public readonly List<string> Calls = [];
    public readonly List<(ulong Image, Vector2[] Corners, Vector2[] Uv, Color Tint)> Quads = [];
    public readonly List<Vector2[]> Polygons = [];
    public readonly List<(float X0, float Y0, float X1, float Y1, Color Color)> Rects = [];
    public readonly List<(string Text, float X, float Y, Color Color, float Size)> Texts = [];
    public float TextWidth = 10, TextHeight = 8;

    public void FillRect(float x0, float y0, float x1, float y1, Color color)
    {
        Rects.Add((x0, y0, x1, y1, color));
        Calls.Add("rect");
    }

    public void FillPolygon(ReadOnlySpan<Vector2> points, Color color)
    {
        Polygons.Add(points.ToArray());
        Calls.Add("polygon");
    }

    public void FillCircle(float x, float y, float radius, Color color) => Calls.Add($"circle {x:0.##} {y:0.##} {radius:0.##}");

    public void Circle(float x, float y, float radius, Color color, float thickness) => Calls.Add($"ring {x:0.##} {y:0.##} {radius:0.##} {thickness:0.##}");

    public void Line(Vector2 a, Vector2 b, Color color, float thickness) => Calls.Add($"line {a.X:0.##},{a.Y:0.##} {b.X:0.##},{b.Y:0.##} {thickness:0.##}");

    public void Text(float x, float y, string text, Color color, float size)
    {
        Texts.Add((text, x, y, color, size));
        Calls.Add("text");
    }

    public (float Width, float Height) MeasureText(string text, float size) => (TextWidth, TextHeight);

    public void Quad(ulong image, ReadOnlySpan<Vector2> corners, ReadOnlySpan<Vector2> uv, Color tint)
    {
        Quads.Add((image, corners.ToArray(), uv.ToArray(), tint));
        Calls.Add("quad");
    }
}

public sealed class EmfCanvasPainterTests
{
    private static EmfCanvasHead Head(int first, int count, int afterMap = 0, bool map = false, bool hidden = false, byte corner = 0,
        float x = 10, float y = 20, float w = 200, float h = 100) =>
        new(corner, 0, hidden, map ? EmfCanvasNative.FlagHasMap : (byte)0, x, y, w, h, first, count, afterMap);

    private static EmfCanvasItem Item(uint kind, uint rgba, float a0 = 0, float a1 = 0, float a2 = 0, float a3 = 0, float a4 = 0, float a5 = 0,
        float a6 = 0, float a7 = 0, float a8 = 0, string? text = null, ulong image = 0) =>
        new(kind, rgba, image, a0, a1, a2, a3, a4, a5, a6, a7, a8, text);

    private static RecordingTarget Paint(EmfCanvasHead[] heads, EmfCanvasItem[] items, float w = 1920, float h = 1080, bool mapReady = false)
    {
        var t = new RecordingTarget();
        EmfCanvasPainter.Draw(t, new EmfCanvasSnapshot(heads, items), w, h, mapReady);
        return t;
    }

    private static RecordingTarget One(EmfCanvasItem item, float w = 1920, float h = 1080, float x = 10, float y = 20, float cw = 200, float ch = 100)
    {
        var t = new RecordingTarget();
        EmfCanvasPainter.Draw(t, new EmfCanvasSnapshot([Head(0, 1, x: x, y: y, w: cw, h: ch)], [item]), w, h, false);
        return t;
    }

    [Fact]
    public void The_rectangle_comes_from_the_corner_in_units_of_a_1080_pixel_screen()
    {
        var c = Head(0, 0, x: 16, y: 32, w: 200, h: 100);
        Assert.Equal((16f, 32f, 200f, 100f), EmfCanvasPainter.Layout(c, 1920, 1080));
        Assert.Equal((1920f - 16 - 200, 32f, 200f, 100f), EmfCanvasPainter.Layout(c with { Corner = 1 }, 1920, 1080));
        Assert.Equal((16f, 1080f - 32 - 100, 200f, 100f), EmfCanvasPainter.Layout(c with { Corner = 2 }, 1920, 1080));
        Assert.Equal((3840f - 32 - 400, 2160f - 64 - 200, 400f, 200f), EmfCanvasPainter.Layout(c with { Corner = 3 }, 3840, 2160));  // twice the size
        Assert.Equal((2560f - 16 - 200, 32f, 200f, 100f), EmfCanvasPainter.Layout(c with { Corner = 1 }, 2560, 1080));  // a wide screen: the height's scale
    }

    [Fact]
    public void A_filled_rectangle_is_cut_at_the_canvas_and_left_out_outside_it()
    {
        // the canvas is at (10, 20), 200 x 100 units, at 1 px per unit
        var inside = One(Item(EmfCanvasNative.RectFill, 0x11223344, 5, 5, 20, 10));
        Assert.Equal([(15f, 25f, 35f, 35f, new Color(0x11, 0x22, 0x33, 0x44))], inside.Rects);
        var cut = One(Item(EmfCanvasNative.RectFill, 0xFFFFFFFF, -5, -5, 30, 30));
        Assert.Equal([(10f, 20f, 35f, 45f, Color.White)], cut.Rects);
        var past = One(Item(EmfCanvasNative.RectFill, 0xFFFFFFFF, 190, 90, 50, 50));
        Assert.Equal([(200f, 110f, 210f, 120f, Color.White)], past.Rects);
        Assert.Empty(One(Item(EmfCanvasNative.RectFill, 0xFFFFFFFF, 300, 5, 10, 10)).Calls);
        Assert.Empty(One(Item(EmfCanvasNative.RectFill, 0xFFFFFFFF, 5, 5, 0, 10)).Calls);
    }

    [Fact]
    public void Everything_scales_with_the_display_height()
    {
        var t = One(Item(EmfCanvasNative.RectFill, 0xFFFFFFFF, 5, 5, 20, 10), 3840, 2160);
        Assert.Equal([(30f, 50f, 70f, 70f, Color.White)], t.Rects);  // (10 + 5) * 2, (20 + 5) * 2
    }

    [Fact]
    public void A_rectangle_outline_is_four_bands_centred_on_its_edges()
    {
        var t = One(Item(EmfCanvasNative.RectLine, 0xFF0000FF, 10, 10, 100, 50, a4: 4));
        // x 20..120, y 30..80 on the screen; 2 px each side of the edge
        Assert.Equal(
        [
            (18f, 28f, 122f, 32f, new Color(255, 0, 0)),
            (18f, 78f, 122f, 82f, new Color(255, 0, 0)),
            (18f, 32f, 22f, 78f, new Color(255, 0, 0)),
            (118f, 32f, 122f, 78f, new Color(255, 0, 0)),
        ], t.Rects);
        // the canvas's own frame: half of each band is outside the canvas and is cut
        var frame = One(Item(EmfCanvasNative.RectLine, 0xFFFFFFFF, 0, 0, 200, 100, a4: 4));
        Assert.Equal(4, frame.Rects.Count);
        Assert.Equal((10f, 20f, 210f, 22f, Color.White), frame.Rects[0]);
        Assert.All(frame.Rects, r => Assert.True(r.X0 >= 10 && r.Y0 >= 20 && r.X1 <= 210 && r.Y1 <= 120));
    }

    [Fact]
    public void A_circle_inside_is_a_circle_and_one_that_crosses_the_edge_is_a_cut_polygon()
    {
        Assert.Equal(["circle 110 70 30"], One(Item(EmfCanvasNative.CircleFill, 0xFFFFFFFF, 100, 50, 30)).Calls);
        Assert.Equal(["ring 110 70 30 3"], One(Item(EmfCanvasNative.CircleLine, 0xFFFFFFFF, 100, 50, 30, 3)).Calls);
        var cut = One(Item(EmfCanvasNative.CircleFill, 0xFFFFFFFF, 0, 50, 30));  // its left third is outside
        Assert.Equal(["polygon"], cut.Calls);
        Assert.All(cut.Polygons[0], p => Assert.True(p.X >= 10 - 1e-3 && p.X <= 210 && p.Y >= 20 && p.Y <= 120));
        Assert.True(cut.Polygons[0].Length > 20);
        // a ring that crosses the edge: its segments, each cut
        var ring = One(Item(EmfCanvasNative.CircleLine, 0xFFFFFFFF, 0, 50, 30, 3));
        Assert.NotEmpty(ring.Calls);
        Assert.All(ring.Polygons.SelectMany(p => p), p => Assert.True(p.X >= 10 - 1e-3));
        // a circle wholly outside: nothing
        Assert.Empty(One(Item(EmfCanvasNative.CircleFill, 0xFFFFFFFF, -100, 50, 30)).Calls);
    }

    [Fact]
    public void A_line_is_at_least_one_pixel_wide_and_a_line_across_the_edge_is_a_cut_quad()
    {
        Assert.Equal(["line 20,30 60,40 1"], One(Item(EmfCanvasNative.LineKind, 0xFFFFFFFF, 10, 10, 50, 20, a4: 0.25f)).Calls);
        Assert.Equal(["line 20,30 60,40 3"], One(Item(EmfCanvasNative.LineKind, 0xFFFFFFFF, 10, 10, 50, 20, a4: 3)).Calls);
        var across = One(Item(EmfCanvasNative.LineKind, 0xFFFFFFFF, -20, 50, 50, 50, a4: 4));
        Assert.Equal(["polygon"], across.Calls);
        var q = across.Polygons[0];
        Assert.Equal(4, q.Length);
        Assert.All(q, p => Assert.True(p.X >= 10 - 1e-3 && p.Y >= 68 - 1e-3 && p.Y <= 72 + 1e-3));  // 4 px across the line at y = 70
        Assert.Equal(60f, q.Max(p => p.X), 3);
        Assert.Equal(10f, q.Min(p => p.X), 3);
        Assert.Empty(One(Item(EmfCanvasNative.LineKind, 0xFFFFFFFF, 5, 5, 5, 5, a4: 2)).Calls);  // no length: nothing
        Assert.Empty(One(Item(EmfCanvasNative.LineKind, 0xFFFFFFFF, -50, 5, -10, 5, a4: 2)).Calls);  // wholly outside
    }

    [Fact]
    public void A_triangle_is_a_clockwise_polygon_cut_at_the_edge()
    {
        var t = One(Item(EmfCanvasNative.Tri, 0x00FF00FF, 100, 10, 120, 50, 80, 50));
        Assert.Equal(["polygon"], t.Calls);
        Assert.Equal(3, t.Polygons[0].Length);
        Assert.True(Area(t.Polygons[0]) > 0);
        // the same points the other way round: also clockwise when drawn
        var back = One(Item(EmfCanvasNative.Tri, 0x00FF00FF, 100, 10, 80, 50, 120, 50));
        Assert.True(Area(back.Polygons[0]) > 0);
        // a triangle that sticks out at the top: cut into a four-sided polygon with its points on the edge
        var cut = One(Item(EmfCanvasNative.Tri, 0xFFFFFFFF, 100, -20, 140, 40, 60, 40));
        Assert.Equal(4, cut.Polygons[0].Length);
        Assert.All(cut.Polygons[0], p => Assert.True(p.Y >= 20 - 1e-3));
        Assert.Empty(One(Item(EmfCanvasNative.Tri, 0xFFFFFFFF, 100, -50, 140, -20, 60, -20)).Calls);
    }

    private static float Area(Vector2[] p)
    {
        var a = 0f;
        for (var i = 0; i < p.Length; i++) a += p[i].X * p[(i + 1) % p.Length].Y - p[(i + 1) % p.Length].X * p[i].Y;
        return a / 2;
    }

    [Fact]
    public void Text_is_centred_with_a_shadow_a_pixel_down_and_right_at_three_quarters_of_the_alpha()
    {
        var t = One(Item(EmfCanvasNative.TextKind, 0xFFE08A80, 100, 11, 15, text: "N"));
        Assert.Equal(2, t.Texts.Count);
        Assert.Equal(("N", 111f, 32f, new Color(0, 0, 0, 96), 15f), t.Texts[0]);  // 0x80 * 3 / 4
        Assert.Equal(("N", 110f, 31f, new Color(0xFF, 0xE0, 0x8A, 0x80), 15f), t.Texts[1]);
        // a text that does not fit inside the canvas cannot be cut: it is left out
        var wide = new RecordingTarget { TextWidth = 400 };
        EmfCanvasPainter.Draw(wide, new EmfCanvasSnapshot([Head(0, 1)], [Item(EmfCanvasNative.TextKind, 0xFFFFFFFF, 100, 50, 15, text: "wide")]), 1920, 1080, false);
        Assert.Empty(wide.Texts);
        Assert.Empty(One(Item(EmfCanvasNative.TextKind, 0xFFFFFFFF, 100, 50, 15, text: null)).Calls);
        // the size follows the display
        Assert.Equal(30f, One(Item(EmfCanvasNative.TextKind, 0xFFFFFFFF, 100, 11, 15, text: "N"), 3840, 2160).Texts[0].Size);
    }

    [Fact]
    public void A_picture_is_one_quad_with_its_texture_coordinates_and_the_tint()
    {
        var t = One(Item(EmfCanvasNative.ImageKind, 0xFFFFFF80, 10, 10, 40, 20, 0, 0, 1, 1, 0, image: 0x77));
        var q = Assert.Single(t.Quads);
        Assert.Equal(0x77ul, q.Image);
        Assert.Equal([new Vector2(20, 30), new Vector2(60, 30), new Vector2(60, 50), new Vector2(20, 50)], q.Corners);
        Assert.Equal([new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1)], q.Uv);
        Assert.Equal(new Color(255, 255, 255, 0x80), q.Tint);
        // part of the picture
        var part = One(Item(EmfCanvasNative.ImageKind, 0xFFFFFFFF, 10, 10, 40, 20, 0.25f, 0.5f, 0.75f, 1, 0, image: 5)).Quads[0];
        Assert.Equal([new Vector2(0.25f, 0.5f), new Vector2(0.75f, 0.5f), new Vector2(0.75f, 1), new Vector2(0.25f, 1)], part.Uv);
    }

    [Fact]
    public void A_picture_across_the_edge_is_cut_and_its_texture_follows_the_cut()
    {
        // 40 x 20 units at (-10, 10): its left quarter is outside the canvas (x < 0 units)
        var t = One(Item(EmfCanvasNative.ImageKind, 0xFFFFFFFF, -10, 10, 40, 20, 0, 0, 1, 1, 0, image: 9));
        // the cut rectangle is a fan of two triangles, each a quad that repeats its last corner
        Assert.Equal(2, t.Quads.Count);
        Assert.All(t.Quads, q => Assert.Equal(9ul, q.Image));
        Assert.All(t.Quads, q => Assert.Equal(q.Corners[2], q.Corners[3]));
        var all = t.Quads.SelectMany(x => x.Corners).ToArray();
        Assert.All(all, p => Assert.True(p.X >= 10 - 1e-3 && p.X <= 40 + 1e-3));
        var uvs = t.Quads.SelectMany(x => x.Uv).ToArray();
        Assert.Equal(0.25f, uvs.Min(u => u.X), 3);  // the cut at a quarter of the width
        Assert.Equal(1f, uvs.Max(u => u.X), 3);
        Assert.Equal(0f, uvs.Min(u => u.Y), 3);
        Assert.Equal(1f, uvs.Max(u => u.Y), 3);
    }

    [Fact]
    public void A_turned_picture_is_a_quad_about_its_centre()
    {
        // 20 x 20 at (50, 30): centre (60, 40) in the canvas = (70, 60) on the screen; a quarter turn
        var t = One(Item(EmfCanvasNative.ImageKind, 0xFFFFFFFF, 50, 30, 20, 20, 0, 0, 1, 1, 90, image: 4));
        var q = Assert.Single(t.Quads);
        // (-10, -10) turned by 90 degrees about the centre: (cx + 10, cy - 10)
        Assert.Equal(80f, q.Corners[0].X, 3);
        Assert.Equal(50f, q.Corners[0].Y, 3);
        Assert.Equal(80f, q.Corners[1].X, 3);
        Assert.Equal(70f, q.Corners[1].Y, 3);
        Assert.Equal(new Vector2(0, 0), q.Uv[0]);
        Assert.Equal(new Vector2(1, 0), q.Uv[1]);
        // a picture with no handle: nothing
        Assert.Empty(One(Item(EmfCanvasNative.ImageKind, 0xFFFFFFFF, 50, 30, 20, 20, 0, 0, 1, 1, 0, image: 0)).Calls);
    }

    [Fact]
    public void What_is_before_the_last_map_is_drawn_only_when_the_game_does_not_draw_the_map()
    {
        EmfCanvasItem[] items =
        [
            Item(EmfCanvasNative.RectFill, 0x000000FF, 0, 0, 200, 100),   // the background, under the map
            Item(EmfCanvasNative.CircleFill, 0xFFFFFFFF, 100, 50, 5),     // over the map
            Item(EmfCanvasNative.RectFill, 0xFF0000FF, 1, 1, 5, 5),       // over the map
        ];
        var head = Head(0, 3, afterMap: 1, map: true);
        Assert.Equal(3, Paint([head], items, mapReady: false).Calls.Count);  // no map from the game: everything shows
        var over = Paint([head], items, mapReady: true);
        Assert.Equal(2, over.Calls.Count);
        Assert.Equal(["circle 110 70 5", "rect"], over.Calls);
        // a list without a MAP command is drawn whole whatever the map does
        Assert.Equal(3, Paint([Head(0, 3, afterMap: 0, map: false)], items, mapReady: true).Calls.Count);
    }

    [Fact]
    public void Hidden_canvases_and_each_canvas_s_own_items_are_kept_apart()
    {
        EmfCanvasItem[] items =
        [
            Item(EmfCanvasNative.RectFill, 0xFFFFFFFF, 0, 0, 10, 10),
            Item(EmfCanvasNative.RectFill, 0x00FF00FF, 0, 0, 10, 10),
            Item(EmfCanvasNative.RectFill, 0x0000FFFF, 0, 0, 10, 10),
        ];
        var t = Paint([Head(0, 1), Head(1, 1, hidden: true), Head(2, 1, corner: 3, x: 0, y: 0, w: 50, h: 50)], items);
        Assert.Equal(2, t.Rects.Count);
        Assert.Equal(Color.White, t.Rects[0].Color);
        Assert.Equal(new Color(0, 0, 255), t.Rects[1].Color);
        Assert.Equal((1870f, 1030f, 1880f, 1040f), (t.Rects[1].X0, t.Rects[1].Y0, t.Rects[1].X1, t.Rects[1].Y1));  // the bottom right corner
        // items the snapshot does not have are not read
        Assert.Empty(Paint([Head(0, 5, x: 5000)], []).Calls);
    }
}

internal sealed class FakeCanvasService : IEmfCanvasService
{
    public uint Gen;
    public EmfCanvasSnapshot Snapshot = new([], []);
    public int Reads;
    public bool Fail, Map;

    public uint Generation => Gen;

    public bool MapReady => Map;

    public bool TryRead(out uint generation, out EmfCanvasSnapshot? snapshot)
    {
        Reads++;
        generation = Gen;
        snapshot = Fail ? null : Snapshot;
        return !Fail;
    }

    public void Set(EmfCanvasHead[] heads, EmfCanvasItem[]? items = null)
    {
        Snapshot = new EmfCanvasSnapshot(heads, items ?? []);
        Gen++;
    }
}

[Collection(UiSerial.Name)]
public sealed class EmfCanvasesTests : IDisposable
{
    private readonly FakeCanvasService _svc = new();
    private long _now = 10_000;
    private int _subscribed, _disposed;
    private Action<RenderFrameEvent>? _handler;

    public EmfCanvasesTests()
    {
        EmfCanvases.ResetForTests();
        EmfCanvases.Finder = () => _svc;
        EmfCanvases.Clock = () => _now;
        EmfCanvases.Subscribe = handler =>
        {
            _subscribed++;
            _handler = handler;
            return new Gone(this);
        };
    }

    public void Dispose() => EmfCanvases.ResetForTests();

    private sealed class Gone(EmfCanvasesTests t) : IDisposable
    {
        public void Dispose() => t._disposed++;
    }

    private static EmfCanvasHead Canvas(bool refresh = false, bool map = false) =>
        new(0, 0, false, (byte)((refresh ? EmfCanvasNative.FlagRefresh : 0) | (map ? EmfCanvasNative.FlagHasMap : 0)), 10, 20, 200, 100, 0, 1, 0);

    private static readonly EmfCanvasItem Dot = new(EmfCanvasNative.RectFill, 0xFFFFFFFF, 0, 0, 0, 10, 10, 0, 0, 0, 0, 0, null);

    private static RenderFrameEvent Frame(GameScreen? screen) => new() { Width = 1920, Height = 1080, Scale = 1, ScreenSnapshot = screen };

    private static GameScreen Screen(GameUiState state, HudScreen hud) =>
        new(state, hud, GameScreen.KindOf(state, hud, 0), 0, null, 0, 1);

    [Fact]
    public void Nothing_is_read_or_subscribed_while_no_canvas_has_ever_been_set()
    {
        for (var i = 0; i < 5; i++) EmfCanvases.Tick();
        Assert.Equal(0, _svc.Reads);
        Assert.Equal(0, _subscribed);
        Assert.Null(EmfCanvases.Current);
    }

    [Fact]
    public void Nothing_happens_without_the_service()
    {
        EmfCanvases.Finder = () => null;
        EmfCanvases.Tick();
        Assert.Equal(0, _subscribed);
        Assert.Null(EmfCanvases.Current);
    }

    [Fact]
    public void A_canvas_gets_one_read_and_one_subscription_and_a_quiet_generation_is_not_read_again()
    {
        _svc.Set([Canvas()], [Dot]);
        EmfCanvases.Tick();
        Assert.Equal(1, _svc.Reads);
        Assert.Equal(1, _subscribed);
        Assert.True(EmfCanvases.Subscribed);
        _now += 5000;
        EmfCanvases.Tick();
        EmfCanvases.Tick();
        Assert.Equal(1, _svc.Reads);  // nothing changes without fog, markers or a picture on its way
        Assert.Equal(1, _subscribed);
        _svc.Set([Canvas()], [Dot, Dot]);
        EmfCanvases.Tick();
        Assert.Equal(2, _svc.Reads);
        Assert.Equal(2, EmfCanvases.Current!.Items.Length);
        Assert.Equal(1, _subscribed);
    }

    [Fact]
    public void A_canvas_with_fog_or_markers_is_read_again_twice_a_second()
    {
        _svc.Set([Canvas(refresh: true)], [Dot]);
        EmfCanvases.Tick();
        Assert.Equal(1, _svc.Reads);
        _now += EmfCanvases.RefreshMs - 1;
        EmfCanvases.Tick();
        Assert.Equal(1, _svc.Reads);
        _now += 1;
        EmfCanvases.Tick();
        Assert.Equal(2, _svc.Reads);
        _now += 100;
        EmfCanvases.Tick();
        Assert.Equal(2, _svc.Reads);
        _now -= 10_000;  // a clock that went back: read again at once
        EmfCanvases.Tick();
        Assert.Equal(3, _svc.Reads);
    }

    [Fact]
    public void The_last_canvas_going_takes_the_subscription_with_it_and_a_new_one_brings_it_back()
    {
        _svc.Set([Canvas()], [Dot]);
        EmfCanvases.Tick();
        Assert.Equal(1, _subscribed);
        _svc.Set([], []);
        EmfCanvases.Tick();
        Assert.Equal(1, _disposed);
        Assert.False(EmfCanvases.Subscribed);
        _svc.Set([Canvas()], [Dot]);
        EmfCanvases.Tick();
        Assert.Equal(2, _subscribed);
    }

    [Fact]
    public void A_service_that_goes_takes_the_copy_and_the_subscription_with_it()
    {
        _svc.Set([Canvas()], [Dot]);
        EmfCanvases.Tick();
        EmfCanvases.Finder = () => null;
        EmfCanvases.Tick();
        Assert.Equal(1, _disposed);
        Assert.Null(EmfCanvases.Current);
    }

    [Fact]
    public void A_read_that_fails_is_asked_again_at_the_next_tick()
    {
        _svc.Set([Canvas()], [Dot]);
        _svc.Fail = true;
        EmfCanvases.Tick();
        EmfCanvases.Tick();
        Assert.Equal(2, _svc.Reads);
        Assert.Equal(0, _subscribed);
        _svc.Fail = false;
        EmfCanvases.Tick();
        Assert.Equal(1, _subscribed);
    }

    [Fact]
    public void The_frame_handler_draws_on_the_play_HUD_only()
    {
        _svc.Set([Canvas()], [Dot]);
        EmfCanvases.Tick();
        var playing = new RecordingTarget();
        EmfCanvases.DrawFrame(Frame(Screen(GameUiState.Play, HudScreen.InGame)), playing);
        Assert.Single(playing.Rects);
        foreach (var (state, hud) in new[] { (GameUiState.Play, HudScreen.Map), (GameUiState.Play, HudScreen.Backpack), (GameUiState.PreGame, HudScreen.Invalid), (GameUiState.Play, HudScreen.SettingsMenu) })
        {
            var covered = new RecordingTarget();
            var ev = Frame(Screen(state, hud));
            Assert.False(ev.PlayHudShown);
            EmfCanvases.DrawFrame(ev, covered);
            Assert.Empty(covered.Calls);
        }
        // a screen Kiln does not know, or none known: drawn, as every play-HUD drawing
        var unknown = new RecordingTarget();
        EmfCanvases.DrawFrame(Frame(null), unknown);
        Assert.Single(unknown.Rects);
    }

    [Fact]
    public void The_map_state_comes_from_the_service_only_for_a_list_with_a_map()
    {
        var under = new EmfCanvasItem(EmfCanvasNative.RectFill, 0x000000FF, 0, 0, 0, 200, 100, 0, 0, 0, 0, 0, null);
        _svc.Set([new EmfCanvasHead(0, 0, false, EmfCanvasNative.FlagHasMap, 10, 20, 200, 100, 0, 2, 1)], [under, Dot]);
        EmfCanvases.Tick();
        var ev = Frame(Screen(GameUiState.Play, HudScreen.InGame));
        var without = new RecordingTarget();
        EmfCanvases.DrawFrame(ev, without);
        Assert.Equal(2, without.Rects.Count);
        _svc.Map = true;
        var with = new RecordingTarget();
        EmfCanvases.DrawFrame(ev, with);
        Assert.Single(with.Rects);
    }
}

public sealed unsafe class EmfCanvasNativeTests : IDisposable
{
    private static readonly List<EmfCanvasNative.Head> Heads = [];
    private static readonly List<EmfCanvasNative.Item> Items = [];
    private static byte[] _text = [];
    private static uint _generation, _mapReady;
    private static int _answer, _calls, _minItems;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly EmfCanvasNative.Table* _table;

    private static EmfCanvasNative.Item Make(uint kind, uint rgba, float a0, float a1, float a2, uint textOffset = 0, uint textLength = 0, ulong image = 0)
    {
        var item = new EmfCanvasNative.Item { Kind = kind, Rgba = rgba, Image = image, TextOffset = textOffset, TextLength = textLength };
        item.A[0] = a0;
        item.A[1] = a1;
        item.A[2] = a2;
        item.A[8] = 45;
        return item;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NGeneration() => _generation;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NMapReady() => _mapReady;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NSnapshot(EmfCanvasNative.Snapshot* io)
    {
        _calls++;
        io->HeadCount = (uint)Heads.Count;
        io->ItemCount = (uint)Items.Count;
        io->TextUsed = (uint)_text.Length;
        io->Generation = _generation;
        if (_answer != 0) return _answer;
        if (io->Size < (uint)sizeof(EmfCanvasNative.Snapshot)) return 1;
        if (Heads.Count > io->HeadCapacity || Items.Count > io->ItemCapacity || _text.Length > io->TextCapacity || io->ItemCapacity < _minItems)
            return EmfCanvasNative.BufferTooSmall;
        for (var i = 0; i < Heads.Count; i++) io->Heads[i] = Heads[i];
        for (var i = 0; i < Items.Count; i++) io->Items[i] = Items[i];
        for (var i = 0; i < _text.Length; i++) io->Text[i] = _text[i];
        return 0;
    }

    public EmfCanvasNativeTests()
    {
        Heads.Clear();
        Items.Clear();
        _text = [];
        _generation = 3;
        _mapReady = 0;
        _answer = 0;
        _calls = 0;
        _minItems = 0;
        FakeUiTable.Install();
        _table = (EmfCanvasNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(EmfCanvasNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(EmfCanvasNative.Table), Version = 1 };
        _table->Generation = &NGeneration;
        _table->Snapshot = &NSnapshot;
        _table->MapReady = &NMapReady;
        EmfCanvasNative.ResetForTests();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        EmfCanvasNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_table);
    }

    [Fact]
    public void The_structs_are_the_sizes_canvas_service_h_says()
    {
        Assert.Equal(40, sizeof(EmfCanvasNative.Head));
        Assert.Equal(64, sizeof(EmfCanvasNative.Item));
        Assert.Equal(56, sizeof(EmfCanvasNative.Snapshot));
        Assert.Equal(8 + 3 * sizeof(nint), sizeof(EmfCanvasNative.Table));
    }

    [Fact]
    public void A_table_is_used_only_when_it_is_whole_and_of_a_version_this_understands()
    {
        Assert.NotNull(EmfCanvasNative.Of(_table));
        Assert.Null(EmfCanvasNative.Of(null));
        _table->Header.Size -= 1;
        Assert.Null(EmfCanvasNative.Of(_table));
        _table->Header.Size += 1;
        _table->Header.Version = 0;
        Assert.Null(EmfCanvasNative.Of(_table));
        _table->Header.Version = 1;
        var map = _table->MapReady;
        _table->MapReady = null;
        Assert.Null(EmfCanvasNative.Of(_table));
        _table->MapReady = map;
    }

    [Fact]
    public void Canvases_come_over_with_their_items_and_text_in_UTF8()
    {
        var text = Encoding.UTF8.GetBytes("N é日");
        _text = text;
        Heads.Add(new EmfCanvasNative.Head { Corner = 3, Shape = 1, Hidden = 1, Flags = 3, X = 16, Y = 64, W = 220, H = 220, FirstItem = 0, ItemCount = 2, AfterMap = 1 });
        Items.Add(Make(EmfCanvasNative.RectFill, 0x11223344, 1, 2, 3));
        Items.Add(Make(EmfCanvasNative.TextKind, 0xFFFFFFFF, 110, 11, 15, 0, (uint)text.Length));
        Items.Add(Make(EmfCanvasNative.ImageKind, 0x01020304, 5, 6, 7, image: 0xABCDEF));
        Heads.Add(new EmfCanvasNative.Head { Corner = 0, X = 1, Y = 2, W = 30, H = 40, FirstItem = 2, ItemCount = 1 });
        var svc = EmfCanvasNative.Of(_table)!;
        Assert.Equal(3u, svc.Generation);
        Assert.False(svc.MapReady);
        _mapReady = 1;
        Assert.True(svc.MapReady);
        Assert.True(svc.TryRead(out var gen, out var snap));
        Assert.Equal(3u, gen);
        Assert.Equal(2, snap!.Heads.Length);
        Assert.Equal(new EmfCanvasHead(3, 1, true, 3, 16, 64, 220, 220, 0, 2, 1), snap.Heads[0]);
        Assert.True(snap.Heads[0].Refresh && snap.Heads[0].HasMap && snap.Refresh);
        Assert.Equal(new EmfCanvasHead(0, 0, false, 0, 1, 2, 30, 40, 2, 1, 0), snap.Heads[1]);
        Assert.Equal(3, snap.Items.Length);
        Assert.Equal(new EmfCanvasItem(EmfCanvasNative.RectFill, 0x11223344, 0, 1, 2, 3, 0, 0, 0, 0, 0, 45, null), snap.Items[0]);
        Assert.Equal("N é日", snap.Items[1].Text);
        Assert.Equal(0xABCDEFul, snap.Items[2].Image);
    }

    [Fact]
    public void A_buffer_that_is_too_small_is_made_larger_and_the_read_goes_on()
    {
        for (var i = 0; i < 6000; i++) Items.Add(Make(EmfCanvasNative.RectFill, 0xFFFFFFFF, i, 0, 1));
        Heads.Add(new EmfCanvasNative.Head { W = 100, H = 100, FirstItem = 0, ItemCount = 6000 });
        var svc = EmfCanvasNative.Of(_table)!;
        Assert.True(svc.TryRead(out _, out var snap));
        Assert.Equal(6000, snap!.Items.Length);
        Assert.Equal(5999f, snap.Items[5999].A0);
        Assert.Equal(2, _calls);  // too small once, then it fits
        _calls = 0;
        Assert.True(svc.TryRead(out _, out snap));
        Assert.Equal(1, _calls);  // the buffer is kept
    }

    [Fact]
    public void A_refusal_or_a_head_the_table_has_wrong_is_no_crash()
    {
        var svc = EmfCanvasNative.Of(_table)!;
        Heads.Add(new EmfCanvasNative.Head { W = 100, H = 100, FirstItem = 0, ItemCount = 9 });  // past its items
        Items.Add(Make(EmfCanvasNative.RectFill, 0, 0, 0, 1));
        Assert.False(svc.TryRead(out _, out var snap));
        Assert.Null(snap);
        Heads.Clear();
        Heads.Add(new EmfCanvasNative.Head { W = 100, H = 100, FirstItem = 0, ItemCount = 1, AfterMap = 5 });  // after-map past its items
        Assert.False(svc.TryRead(out _, out _));
        Heads.Clear();
        Items.Clear();
        Items.Add(Make(EmfCanvasNative.TextKind, 0, 0, 0, 1, 0, 40));  // text past what the table gave
        Heads.Add(new EmfCanvasNative.Head { W = 100, H = 100, FirstItem = 0, ItemCount = 1 });
        Assert.False(svc.TryRead(out _, out _));
        Items.Clear();
        Heads.Clear();
        _answer = 1;
        Assert.False(svc.TryRead(out _, out snap));
        Assert.Null(snap);
        _answer = 0;
        Assert.True(svc.TryRead(out _, out snap));
        Assert.Empty(snap!.Heads);
    }

    [Fact]
    public void Find_takes_the_table_from_the_backend_and_remembers_it()
    {
        Backend.Current = new FakeUiTable.Backend();
        Assert.Null(EmfCanvasNative.Find());
        EmfCanvasNative.ResetForTests();
        FakeUiTable.Other["kiln.emf.canvas"] = (nint)_table;
        var first = EmfCanvasNative.Find();
        Assert.NotNull(first);
        Assert.Same(first, EmfCanvasNative.Find());
        FakeUiTable.Other.Remove("kiln.emf.canvas");
        Assert.Same(first, EmfCanvasNative.Find());
    }

    [Fact]
    public void A_miss_is_not_asked_again_every_tick()
    {
        Backend.Current = new FakeUiTable.Backend();
        Assert.Null(EmfCanvasNative.Find());
        FakeUiTable.Other["kiln.emf.canvas"] = (nint)_table;
        Assert.Null(EmfCanvasNative.Find());
        FakeUiTable.Other.Remove("kiln.emf.canvas");
    }
}
