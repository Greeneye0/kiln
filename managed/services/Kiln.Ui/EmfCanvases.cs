// SPDX-License-Identifier: MIT
// EMF's canvases (canvas_set / canvas_draw of EMF v35) drawn on the play HUD. kiln-emf keeps the canvases of its mods and offers
// them through its private service "kiln.emf.canvas" v1 (native/plugins/emf/src/canvas_service.h has the table, the items and
// their units): every canvas with its drawing as flat items in canvas units, FOG and MARKERS commands already expanded. The game
// draws a canvas's MAP command itself (kiln.map's canvases, created by kiln-emf); this draws everything else, on top of it.
//
// From the UI tick this holds one copy of the service's snapshot (read when its generation moves, and twice a second while a
// canvas has fog, markers or a picture on its way) and subscribes a RenderFrameEvent handler only while that copy has a
// canvas. The handler draws on RenderFrameEvent.PlayHud: nothing while the map, a menu or a game screen covers the world.
// kiln.render has no clip, so every shape is cut at the canvas's rectangle here (Sutherland-Hodgman on the points; a picture
// keeps its texture coordinates; a text that does not fit inside the rectangle is left out, it cannot be cut). Without the
// service (an older kiln-emf, or none) nothing happens.
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>One canvas of the snapshot: where it is (EMF's corner, x, y, w, h in units of a 1080-pixel-high screen) and where its
/// items are.</summary>
internal readonly record struct EmfCanvasHead(byte Corner, byte Shape, bool Hidden, byte Flags, float X, float Y, float W, float H,
    int FirstItem, int ItemCount, int AfterMap)
{
    /// <summary>The items change without a new list: read again at least twice a second.</summary>
    internal bool Refresh => (Flags & EmfCanvasNative.FlagRefresh) != 0;

    /// <summary>The list has a MAP command, drawn by the game: the items before <see cref="AfterMap"/> are under it.</summary>
    internal bool HasMap => (Flags & EmfCanvasNative.FlagHasMap) != 0;
}

/// <summary>One drawing item in canvas units (<see cref="EmfCanvasNative"/> has what each number is).</summary>
internal readonly record struct EmfCanvasItem(uint Kind, uint Rgba, ulong Image, float A0, float A1, float A2, float A3, float A4,
    float A5, float A6, float A7, float A8, string? Text);

/// <summary>What one read of the service gave.</summary>
internal sealed record EmfCanvasSnapshot(EmfCanvasHead[] Heads, EmfCanvasItem[] Items)
{
    /// <summary>Some canvas has items that change without a new list.</summary>
    internal bool Refresh => Heads.Any(h => h.Refresh);
}

/// <summary>What the drawer needs of kiln-emf's canvases, as one seam (tests have a fake; <see cref="EmfCanvasNative"/> is the table).</summary>
internal interface IEmfCanvasService
{
    /// <summary>Goes up whenever a canvas or a list changes. Cheap, no lock: every tick may ask.</summary>
    uint Generation { get; }

    /// <summary>The canvases and the generation of exactly them; false when they could not be read (asked again at the next tick).</summary>
    bool TryRead(out uint generation, out EmfCanvasSnapshot? snapshot);

    /// <summary>The game draws the map canvases now: what a list puts before its last MAP is under the map and is not drawn.</summary>
    bool MapReady { get; }
}

/// <summary>The table of kiln.emf.canvas v1 (canvas_service.h).</summary>
internal static unsafe class EmfCanvasNative
{
    internal const int Ok = 0, BufferTooSmall = 5;
    internal const int MaxCanvases = 32;
    internal const byte FlagRefresh = 1, FlagHasMap = 2;
    internal const uint RectFill = 1, RectLine = 2, CircleFill = 3, CircleLine = 4, LineKind = 5, Tri = 6, TextKind = 7, ImageKind = 8;

    /// <summary>The most items one read takes (the model's own limits keep it far below).</summary>
    internal const int ItemLimit = 1 << 20;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Head
    {
        public byte Corner, Shape, Hidden, Flags;
        public float X, Y, W, H;
        public uint FirstItem, ItemCount, AfterMap, R0, R1;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Item
    {
        public uint Kind, Rgba;
        public ulong Image;
        public fixed float A[9];
        public uint TextOffset, TextLength, R0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Snapshot
    {
        public uint Size, Generation;
        public Head* Heads;
        public uint HeadCapacity, HeadCount;
        public Item* Items;
        public uint ItemCapacity, ItemCount;
        public byte* Text;
        public uint TextCapacity, TextUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> Generation;
        public delegate* unmanaged[Cdecl]<Snapshot*, int> Snapshot;
        public delegate* unmanaged[Cdecl]<uint> MapReady;
    }

    /// <summary>The table's functions, or null when the table is missing, older or has a slot empty (as EmfHudNative.Of checks).</summary>
    internal static IEmfCanvasService? Of(Table* table) =>
        table is null || table->Header.Size < (uint)sizeof(Table) || table->Header.Version < 1
        || table->Generation == null || table->Snapshot == null || table->MapReady == null ? null : new Native(table);

    /// <summary>A kiln-emf that registered the service, else null. A table found is kept (it lives as long as the process); a miss is
    /// asked again after a few seconds (kiln-emf may start after Kiln.Ui does), not every tick.</summary>
    internal static IEmfCanvasService? Find()
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (_found is not null) return _found;
            if (_missAt != long.MinValue && now - _missAt < RetryMs) return null;
            _missAt = now;
            try { _found = Of(Services.Get<Table>("kiln.emf.canvas", 1)); }
            catch (Exception) { _found = null; }  // no backend: no service
            return _found;
        }
    }

    internal const long RetryMs = 5000;
    private static readonly object Gate = new();
    private static IEmfCanvasService? _found;
    private static long _missAt = long.MinValue;

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _found = null;
            _missAt = long.MinValue;
        }
    }

    private sealed class Native(Table* table) : IEmfCanvasService
    {
        private readonly Table* _t = table;
        // the buffers of one read, kept and grown (read on the tick thread only)
        private Head* _heads = (Head*)NativeMemory.AllocZeroed((nuint)(MaxCanvases * sizeof(Head)));
        private Item* _items;
        private byte* _text;
        private uint _itemCapacity, _textCapacity;

        public uint Generation => _t->Generation();

        public bool MapReady => _t->MapReady() != 0;

        public bool TryRead(out uint generation, out EmfCanvasSnapshot? snapshot)
        {
            generation = 0;
            snapshot = null;
            if (_itemCapacity == 0) Grow(4096, 16384);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var io = new Snapshot
                {
                    Size = (uint)sizeof(Snapshot),
                    Heads = _heads, HeadCapacity = MaxCanvases,
                    Items = _items, ItemCapacity = _itemCapacity,
                    Text = _text, TextCapacity = _textCapacity,
                };
                var rc = _t->Snapshot(&io);
                if (rc == BufferTooSmall)
                {
                    if (io.HeadCount > MaxCanvases || io.ItemCount > ItemLimit || io.TextUsed > 16 * ItemLimit) return false;
                    Grow(Math.Max(_itemCapacity, io.ItemCount + io.ItemCount / 4 + 256), Math.Max(_textCapacity, io.TextUsed + io.TextUsed / 4 + 1024));
                    continue;
                }
                if (rc != Ok || io.HeadCount > MaxCanvases || io.ItemCount > _itemCapacity || io.TextUsed > _textCapacity) return false;
                var heads = new EmfCanvasHead[io.HeadCount];
                for (var i = 0; i < heads.Length; i++)
                {
                    var h = _heads[i];
                    if ((ulong)h.FirstItem + h.ItemCount > io.ItemCount || h.AfterMap > h.ItemCount) return false;  // a table that says something else
                    heads[i] = new EmfCanvasHead(h.Corner, h.Shape, h.Hidden != 0, h.Flags, h.X, h.Y, h.W, h.H, (int)h.FirstItem, (int)h.ItemCount, (int)h.AfterMap);
                }
                var items = new EmfCanvasItem[io.ItemCount];
                for (var i = 0; i < items.Length; i++)
                {
                    var n = _items + i;
                    string? text = null;
                    if (n->TextLength > 0)
                    {
                        if ((ulong)n->TextOffset + n->TextLength > io.TextUsed) return false;
                        text = Encoding.UTF8.GetString(_text + n->TextOffset, (int)n->TextLength);
                    }
                    items[i] = new EmfCanvasItem(n->Kind, n->Rgba, n->Image, n->A[0], n->A[1], n->A[2], n->A[3], n->A[4], n->A[5], n->A[6], n->A[7], n->A[8], text);
                }
                generation = io.Generation;
                snapshot = new EmfCanvasSnapshot(heads, items);
                return true;
            }
            return false;
        }

        private void Grow(uint items, uint text)
        {
            if (items > _itemCapacity)
            {
                _items = (Item*)NativeMemory.Realloc(_items, (nuint)items * (nuint)sizeof(Item));
                _itemCapacity = items;
            }
            if (text > _textCapacity)
            {
                _text = (byte*)NativeMemory.Realloc(_text, text);
                _textCapacity = text;
            }
        }
    }
}

/// <summary>What the painter draws with, in pixels: <see cref="RenderCanvasTarget"/> on a frame's PlayHud, a recording one in tests.
/// The painter has cut everything at the canvas's rectangle: a shape comes whole and inside, or as a convex polygon.</summary>
internal interface IEmfCanvasTarget
{
    void FillRect(float x0, float y0, float x1, float y1, Color color);

    /// <summary>A convex polygon of three points or more, clockwise on the screen.</summary>
    void FillPolygon(ReadOnlySpan<Vector2> points, Color color);

    void FillCircle(float x, float y, float radius, Color color);

    void Circle(float x, float y, float radius, Color color, float thickness);

    void Line(Vector2 a, Vector2 b, Color color, float thickness);

    /// <summary>Text centred on (x, y), one colour, no shadow of its own.</summary>
    void Text(float x, float y, string text, Color color, float size);

    (float Width, float Height) MeasureText(string text, float size);

    /// <summary>A picture through its kiln.ui image handle on four corners (top left, top right, bottom right, bottom left)
    /// with their texture coordinates; a triangle repeats its last corner.</summary>
    void Quad(ulong image, ReadOnlySpan<Vector2> corners, ReadOnlySpan<Vector2> uv, Color tint);
}

/// <summary>The target on a render frame's pixel drawing.</summary>
internal sealed class RenderCanvasTarget(RenderDraw draw) : IEmfCanvasTarget
{
    private const int CircleSegments = 48;

    public void FillRect(float x0, float y0, float x1, float y1, Color color) => draw.FillRect(x0, y0, x1, y1, color);

    public void FillPolygon(ReadOnlySpan<Vector2> points, Color color) => draw.FillPolygon(points, color);

    public void FillCircle(float x, float y, float radius, Color color) => draw.FillCircle(x, y, radius, color, CircleSegments);

    public void Circle(float x, float y, float radius, Color color, float thickness) => draw.Circle(x, y, radius, color, thickness, CircleSegments);

    public void Line(Vector2 a, Vector2 b, Color color, float thickness) => draw.Line(a, b, color, thickness);

    public void Text(float x, float y, string text, Color color, float size) =>
        draw.Text(x, y, text, color, size, TextAlign.Center, TextStyle.Plain, middle: true);

    public (float Width, float Height) MeasureText(string text, float size) => draw.MeasureText(text, size);

    public void Quad(ulong image, ReadOnlySpan<Vector2> corners, ReadOnlySpan<Vector2> uv, Color tint) =>
        draw.Quad(image, corners[0], corners[1], corners[2], corners[3], uv[0], uv[1], uv[2], uv[3], tint.Rgba);
}

/// <summary>The drawer: holds the snapshot and its subscription from the UI tick; draws it on the play HUD's frames. Tick thread for
/// <see cref="Tick"/>, render thread for the drawing.</summary>
internal static class EmfCanvases
{
    /// <summary>How often a snapshot with fog, markers or a picture on its way is read again.</summary>
    internal const long RefreshMs = 500;

    /// <summary>Finds the service (a test gives its fake).</summary>
    internal static Func<IEmfCanvasService?> Finder = EmfCanvasNative.Find;

    /// <summary>The clock of the refresh, in milliseconds (tests give their own).</summary>
    internal static Func<long> Clock = static () => Environment.TickCount64;

    /// <summary>Puts the frame handler on the bus (a test counts the subscriptions).</summary>
    internal static Func<Action<RenderFrameEvent>, IDisposable?> Subscribe = SubscribeOnBus;

    private static IEmfCanvasService? _service;
    private static EmfCanvasSnapshot? _snapshot;
    private static IDisposable? _subscription;
    private static uint _generation;
    private static bool _read, _refresh;
    private static long _readAt;

    /// <summary>The frame handler is on the bus (tests).</summary>
    internal static bool Subscribed => _subscription is not null;

    /// <summary>The snapshot the drawer holds (tests).</summary>
    internal static EmfCanvasSnapshot? Current => Volatile.Read(ref _snapshot);

    /// <summary>Every game UI tick: reads the service when its generation moved (or the refresh is due), and keeps the frame handler
    /// on the bus exactly while a canvas exists. A service that was never used and has no canvas costs a generation read.</summary>
    internal static void Tick()
    {
        var service = Finder();
        if (service is null)
        {
            Release();
            return;
        }
        if (!ReferenceEquals(service, _service))
        {
            Release();
            _service = service;
        }
        var generation = service.Generation;
        var now = Clock();
        var due = _read && _refresh && (now - _readAt >= RefreshMs || now < _readAt);
        if (!_read && generation == 0) return;  // no canvas has ever been set
        if (!_read || generation != _generation || due)
        {
            if (service.TryRead(out var read, out var snapshot) && snapshot is not null)  // a failed read is asked again at the next tick
            {
                Volatile.Write(ref _snapshot, snapshot);
                _generation = read;
                _read = true;
                _refresh = snapshot.Refresh;
                _readAt = now;
            }
        }
        var any = Volatile.Read(ref _snapshot) is { Heads.Length: > 0 };
        if (any && _subscription is null) _subscription = Subscribe(Draw);
        else if (!any && _subscription is not null) Unsubscribe();
    }

    private static IDisposable? SubscribeOnBus(Action<RenderFrameEvent> handler)
    {
        // This draws every mod's canvases: it belongs to Kiln, not to a mod that happens to be running.
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try { return Events.On(handler); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            UiEngine.Log(LogLevel.Info, $"emf canvases: no drawing on this side: {e.Message}");
            return null;
        }
        finally { ModContext.CurrentMod = outer; }
    }

    private static void Unsubscribe()
    {
        var s = _subscription;
        _subscription = null;
        s?.Dispose();
    }

    // the service went (or another one came): the copy and the handler of the old one go
    private static void Release()
    {
        Unsubscribe();
        Volatile.Write(ref _snapshot, null);
        _service = null;
        _read = _refresh = false;
        _generation = 0;
    }

    /// <summary>The frame handler (render thread).</summary>
    private static void Draw(RenderFrameEvent ev) => DrawFrame(ev, new RenderCanvasTarget(ev.PlayHud));

    /// <summary>Draws the held canvases on <paramref name="target"/> for this frame: nothing unless the play HUD shows.</summary>
    internal static void DrawFrame(RenderFrameEvent ev, IEmfCanvasTarget target)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        if (snapshot is null || snapshot.Heads.Length == 0 || !ev.PlayHudShown) return;
        var mapReady = snapshot.Heads.Any(h => h.HasMap && !h.Hidden) && (_service?.MapReady ?? false);
        EmfCanvasPainter.Draw(target, snapshot, ev.Width, ev.Height, mapReady);
    }

    internal static void ResetForTests()
    {
        Release();
        Finder = EmfCanvasNative.Find;
        Clock = static () => Environment.TickCount64;
        Subscribe = SubscribeOnBus;
        _readAt = 0;
    }
}

/// <summary>EMF's draw_canvases on a target: each canvas that is not hidden at its place (corner, x, y, w, h in units of a 1080-pixel
/// screen, scaled to the display's height), its items from the first one drawn, everything cut at the rectangle.</summary>
internal static class EmfCanvasPainter
{
    private const int CircleSegments = 48;
    private const float TurnToRadians = 0.017453293f;

    /// <summary>The canvas's rectangle in display pixels (EMF's canvas_layout): x, y, width, height.</summary>
    internal static (float X, float Y, float W, float H) Layout(EmfCanvasHead c, float displayW, float displayH)
    {
        var k = displayH > 0 ? displayH / 1080f : 1f;
        var w = c.W * k;
        var h = c.H * k;
        var left = c.Corner is 0 or 2;  // EMF_CANVAS_TOP_LEFT, EMF_CANVAS_BOTTOM_LEFT
        var top = c.Corner is 0 or 1;   // TOP_LEFT, TOP_RIGHT
        return (left ? c.X * k : displayW - c.X * k - w, top ? c.Y * k : displayH - c.Y * k - h, w, h);
    }

    internal static void Draw(IEmfCanvasTarget t, EmfCanvasSnapshot snapshot, float displayW, float displayH, bool mapReady)
    {
        foreach (var head in snapshot.Heads)
        {
            if (head.Hidden || head.ItemCount <= 0) continue;
            var (rx, ry, rw, rh) = Layout(head, displayW, displayH);
            if (!(rw > 0) || !(rh > 0) || !float.IsFinite(rx) || !float.IsFinite(ry)) continue;
            var k = rw / head.W;  // pixels per canvas unit
            var clip = new Clip(rx, ry, rx + rw, ry + rh);
            // what the list puts before its last MAP is under the map: drawn only when the game does not draw it
            var first = head.FirstItem + (head.HasMap && mapReady ? head.AfterMap : 0);
            var end = Math.Min(head.FirstItem + head.ItemCount, snapshot.Items.Length);
            for (var i = Math.Max(first, 0); i < end; i++) One(t, snapshot.Items[i], clip, k);
        }
    }

    internal readonly record struct Clip(float X0, float Y0, float X1, float Y1);

    private static void One(IEmfCanvasTarget t, in EmfCanvasItem m, Clip clip, float k)
    {
        var colour = Color.FromRgba(m.Rgba);
        float X(float v) => clip.X0 + v * k;
        float Y(float v) => clip.Y0 + v * k;
        switch (m.Kind)
        {
            case EmfCanvasNative.RectFill:
                FillRect(t, X(m.A0), Y(m.A1), X(m.A0 + m.A2), Y(m.A1 + m.A3), colour, clip);
                break;
            case EmfCanvasNative.RectLine:
                RectOutline(t, X(m.A0), Y(m.A1), X(m.A0 + m.A2), Y(m.A1 + m.A3), m.A4 * k, colour, clip);
                break;
            case EmfCanvasNative.CircleFill:
                CircleFill(t, X(m.A0), Y(m.A1), m.A2 * k, colour, clip);
                break;
            case EmfCanvasNative.CircleLine:
                CircleOutline(t, X(m.A0), Y(m.A1), m.A2 * k, m.A3 * k, colour, clip);
                break;
            case EmfCanvasNative.LineKind:
                ThickLine(t, new Vector2(X(m.A0), Y(m.A1)), new Vector2(X(m.A2), Y(m.A3)), Math.Max(1f, m.A4 * k), colour, clip);
                break;
            case EmfCanvasNative.Tri:
                Triangle(t, new Vector2(X(m.A0), Y(m.A1)), new Vector2(X(m.A2), Y(m.A3)), new Vector2(X(m.A4), Y(m.A5)), colour, clip);
                break;
            case EmfCanvasNative.TextKind:
                CentredText(t, m.Text, X(m.A0), Y(m.A1), m.A2 * k, colour, clip);
                break;
            case EmfCanvasNative.ImageKind:
                Picture(t, m, clip, k, colour);
                break;
        }
    }

    private static void FillRect(IEmfCanvasTarget t, float x0, float y0, float x1, float y1, Color c, Clip clip)
    {
        x0 = Math.Max(x0, clip.X0);
        y0 = Math.Max(y0, clip.Y0);
        x1 = Math.Min(x1, clip.X1);
        y1 = Math.Min(y1, clip.Y1);
        if (x1 > x0 && y1 > y0) t.FillRect(x0, y0, x1, y1, c);
    }

    // the border is centred on the rectangle's edge, as the overlay's AddRect draws it: four bands
    private static void RectOutline(IEmfCanvasTarget t, float x0, float y0, float x1, float y1, float thickness, Color c, Clip clip)
    {
        var h = thickness * 0.5f;
        FillRect(t, x0 - h, y0 - h, x1 + h, y0 + h, c, clip);
        FillRect(t, x0 - h, y1 - h, x1 + h, y1 + h, c, clip);
        if (y1 - h > y0 + h)
        {
            FillRect(t, x0 - h, y0 + h, x0 + h, y1 - h, c, clip);
            FillRect(t, x1 - h, y0 + h, x1 + h, y1 - h, c, clip);
        }
    }

    private static bool Inside(Clip clip, float x0, float y0, float x1, float y1) =>
        x0 >= clip.X0 && y0 >= clip.Y0 && x1 <= clip.X1 && y1 <= clip.Y1;

    private static void CircleFill(IEmfCanvasTarget t, float cx, float cy, float r, Color c, Clip clip)
    {
        if (!(r > 0) || !float.IsFinite(cx + cy + r)) return;
        if (Inside(clip, cx - r, cy - r, cx + r, cy + r))
        {
            t.FillCircle(cx, cy, r, c);
            return;
        }
        Span<Vector2> ring = stackalloc Vector2[CircleSegments];
        for (var i = 0; i < CircleSegments; i++)
        {
            var a = i * MathF.Tau / CircleSegments;  // clockwise on the screen (y grows down)
            ring[i] = new Vector2(cx + r * MathF.Cos(a), cy + r * MathF.Sin(a));
        }
        Polygon(t, ring, c, clip);
    }

    private static void CircleOutline(IEmfCanvasTarget t, float cx, float cy, float r, float thickness, Color c, Clip clip)
    {
        if (!(r > 0) || !float.IsFinite(cx + cy + r + thickness)) return;
        var h = thickness * 0.5f;
        if (Inside(clip, cx - r - h, cy - r - h, cx + r + h, cy + r + h))
        {
            t.Circle(cx, cy, r, c, thickness);
            return;
        }
        // a ring cut at the rectangle: its segments, each a line
        var prev = new Vector2(cx + r, cy);
        for (var i = 1; i <= CircleSegments; i++)
        {
            var a = i * MathF.Tau / CircleSegments;
            var next = new Vector2(cx + r * MathF.Cos(a), cy + r * MathF.Sin(a));
            ThickLine(t, prev, next, thickness, c, clip);
            prev = next;
        }
    }

    private static void ThickLine(IEmfCanvasTarget t, Vector2 a, Vector2 b, float width, Color c, Clip clip)
    {
        var d = b - a;
        var len = d.Length();
        if (!(len > 1e-4f) || !float.IsFinite(len) || !(width > 0)) return;
        var h = width * 0.5f;
        if (Inside(clip, Math.Min(a.X, b.X) - h, Math.Min(a.Y, b.Y) - h, Math.Max(a.X, b.X) + h, Math.Max(a.Y, b.Y) + h))
        {
            t.Line(a, b, c, width);
            return;
        }
        var n = new Vector2(-d.Y, d.X) / len * h;
        Span<Vector2> quad = [a + n, b + n, b - n, a - n];
        Polygon(t, quad, c, clip);
    }

    private static void Triangle(IEmfCanvasTarget t, Vector2 a, Vector2 b, Vector2 c, Color colour, Clip clip)
    {
        Span<Vector2> tri = [a, b, c];
        Polygon(t, tri, colour, clip);
    }

    // a convex polygon of any winding, cut at the rectangle, clockwise on the screen
    private static void Polygon(IEmfCanvasTarget t, Span<Vector2> points, Color c, Clip clip)
    {
        foreach (var p in points)
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) return;
        var n = EmfCanvasClip.Polygon(points, clip, Scratch);
        if (n < 3) return;
        var cut = Scratch.Result;
        var area = 0f;
        for (var i = 0; i < n; i++) area += cut[i].X * cut[(i + 1) % n].Y - cut[(i + 1) % n].X * cut[i].Y;
        if (area == 0 || !float.IsFinite(area)) return;
        Span<Vector2> ordered = n <= 64 ? stackalloc Vector2[n] : new Vector2[n];
        for (var i = 0; i < n; i++) ordered[i] = area > 0 ? cut[i] : cut[n - 1 - i];
        t.FillPolygon(ordered, c);
    }

    private static readonly EmfCanvasClip.Buffers Scratch = new();

    // EMF drew a text's shadow one pixel down and right in black at three quarters of the text's alpha, then the text
    private static void CentredText(IEmfCanvasTarget t, string? text, float x, float y, float size, Color c, Clip clip)
    {
        if (string.IsNullOrEmpty(text) || !(size > 0) || !float.IsFinite(x + y + size)) return;
        var (w, h) = t.MeasureText(text, size);
        if (!Inside(clip, x - w * 0.5f, y - h * 0.5f, x + w * 0.5f, y + h * 0.5f)) return;  // it cannot be cut: left out
        t.Text(x + 1, y + 1, text, new Color(0, 0, 0, (byte)(c.A * 3 / 4)), size);
        t.Text(x, y, text, c, size);
    }

    private static void Picture(IEmfCanvasTarget t, in EmfCanvasItem m, Clip clip, float k, Color tint)
    {
        if (m.Image == 0) return;
        var x0 = clip.X0 + m.A0 * k;
        var y0 = clip.Y0 + m.A1 * k;
        var x1 = clip.X0 + (m.A0 + m.A2) * k;
        var y1 = clip.Y0 + (m.A1 + m.A3) * k;
        if (!float.IsFinite(x0 + y0 + x1 + y1) || !(x1 > x0) || !(y1 > y0)) return;
        Span<Vector2> p = [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)];
        if (m.A8 != 0)  // turned about its centre
        {
            var cc = new Vector2((x0 + x1) * 0.5f, (y0 + y1) * 0.5f);
            float hw = (x1 - x0) * 0.5f, hh = (y1 - y0) * 0.5f, a = m.A8 * TurnToRadians;
            float cs = MathF.Cos(a), sn = MathF.Sin(a);
            Vector2 Rot(float dx, float dy) => new(cc.X + dx * cs - dy * sn, cc.Y + dx * sn + dy * cs);
            p[0] = Rot(-hw, -hh);
            p[1] = Rot(hw, -hh);
            p[2] = Rot(hw, hh);
            p[3] = Rot(-hw, hh);
        }
        Span<Vector2> uv = [new(m.A4, m.A5), new(m.A6, m.A5), new(m.A6, m.A7), new(m.A4, m.A7)];
        var n = EmfCanvasClip.Textured(p, uv, clip, Scratch);
        if (n < 3) return;
        if (n == 4 && Scratch.Whole)
        {
            t.Quad(m.Image, p, uv, tint);
            return;
        }
        // a polygon: a fan of triangles, each as a quad that repeats its last corner
        var cut = Scratch.Result;
        var tuv = Scratch.Uv;
        Span<Vector2> cp = stackalloc Vector2[4];
        Span<Vector2> cu = stackalloc Vector2[4];
        for (var i = 1; i + 1 < n; i++)
        {
            cp[0] = cut[0]; cp[1] = cut[i]; cp[2] = cut[i + 1]; cp[3] = cut[i + 1];
            cu[0] = tuv[0]; cu[1] = tuv[i]; cu[2] = tuv[i + 1]; cu[3] = tuv[i + 1];
            t.Quad(m.Image, cp, cu, tint);
        }
    }
}

/// <summary>Sutherland-Hodgman against an axis-aligned rectangle, for a convex polygon, with texture coordinates carried along.</summary>
internal static class EmfCanvasClip
{
    /// <summary>The working space of a cut (render thread only): the result's points and texture coordinates.</summary>
    internal sealed class Buffers
    {
        private readonly List<(Vector2 P, Vector2 Uv)> _a = [], _b = [];

        /// <summary>The cut polygon's points (valid until the next cut).</summary>
        internal List<Vector2> Result { get; } = [];

        /// <summary>Its texture coordinates, after <see cref="Textured"/>.</summary>
        internal List<Vector2> Uv { get; } = [];

        /// <summary>The last cut left the polygon as it was: it was wholly inside.</summary>
        internal bool Whole { get; set; }

        internal List<(Vector2 P, Vector2 Uv)> A => _a;
        internal List<(Vector2 P, Vector2 Uv)> B => _b;
    }

    internal static int Polygon(ReadOnlySpan<Vector2> points, EmfCanvasPainter.Clip clip, Buffers buf)
    {
        Span<Vector2> none = stackalloc Vector2[points.Length];
        return Textured(points, none, clip, buf);
    }

    internal static int Textured(ReadOnlySpan<Vector2> points, ReadOnlySpan<Vector2> uv, EmfCanvasPainter.Clip clip, Buffers buf)
    {
        var src = buf.A;
        var dst = buf.B;
        src.Clear();
        var whole = true;
        for (var i = 0; i < points.Length; i++)
        {
            src.Add((points[i], uv[i]));
            whole &= points[i].X >= clip.X0 && points[i].X <= clip.X1 && points[i].Y >= clip.Y0 && points[i].Y <= clip.Y1;
        }
        buf.Whole = whole;
        if (!whole)
            for (var side = 0; side < 4 && src.Count > 0; side++)
            {
                dst.Clear();
                for (var i = 0; i < src.Count; i++)
                {
                    var cur = src[i];
                    var prev = src[(i + src.Count - 1) % src.Count];
                    var curIn = Inside(cur.P, side, clip);
                    var prevIn = Inside(prev.P, side, clip);
                    if (curIn != prevIn) dst.Add(Cross(prev, cur, side, clip));
                    if (curIn) dst.Add(cur);
                }
                (src, dst) = (dst, src);
            }
        buf.Result.Clear();
        buf.Uv.Clear();
        foreach (var (p, u) in src)
        {
            buf.Result.Add(p);
            buf.Uv.Add(u);
        }
        return buf.Result.Count;
    }

    private static bool Inside(Vector2 p, int side, EmfCanvasPainter.Clip c) => side switch
    {
        0 => p.X >= c.X0,
        1 => p.X <= c.X1,
        2 => p.Y >= c.Y0,
        _ => p.Y <= c.Y1,
    };

    private static (Vector2 P, Vector2 Uv) Cross((Vector2 P, Vector2 Uv) a, (Vector2 P, Vector2 Uv) b, int side, EmfCanvasPainter.Clip c)
    {
        var edge = side switch { 0 => c.X0, 1 => c.X1, 2 => c.Y0, _ => c.Y1 };
        var da = side < 2 ? a.P.X : a.P.Y;
        var db = side < 2 ? b.P.X : b.P.Y;
        var s = db == da ? 0f : (edge - da) / (db - da);
        var p = Vector2.Lerp(a.P, b.P, s);
        p = side < 2 ? new Vector2(edge, p.Y) : new Vector2(p.X, edge);
        return (p, Vector2.Lerp(a.Uv, b.Uv, s));
    }
}
