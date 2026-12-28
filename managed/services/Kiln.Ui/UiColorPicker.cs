// SPDX-License-Identifier: MIT
// UiDraw.ColorPicker (since 0.2.0-dev.32.35): a visual colour picker, a saturation/value square beside a hue bar with an
// optional row of swatches, drawn from the kiln.ui v3 layout calls (SelectableEx, GetItem, DrawRectIn) and the pointer. The
// player picks by pointing, with the arrow keys and the D-pad on the focused square or bar, or since 1.0 by typing or
// pasting the colour's code into the box under them (UiColorCode.cs; docs/kiln/ui.md "A colour picker"). UiColorMath holds
// the colour maths (Kiln.Ui.Tests UiColorPickerTests).
namespace Kiln;

/// <summary>HSV and RGB for <see cref="UiDraw.ColorPicker"/>: hue, saturation and value each 0 to 1 (hue wraps: 1 is 0).</summary>
internal static class UiColorMath
{
    /// <summary><paramref name="x"/> within 0 to 1; NaN is 0.</summary>
    public static float Clamp01(float x) => float.IsNaN(x) ? 0 : x < 0 ? 0 : x > 1 ? 1 : x;

    /// <summary>The colour's hue (0 to just under 1), saturation and value. A grey has hue 0 and saturation 0; black has
    /// all three 0. Alpha is not part of it.</summary>
    public static (float H, float S, float V) ToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (max <= 0) return (0, 0, 0);
        var s = delta / max;
        if (delta <= 0) return (0, 0, (float)max);
        double h6;
        if (max == r) h6 = (g - b) / delta;
        else if (max == g) h6 = (b - r) / delta + 2;
        else h6 = (r - g) / delta + 4;
        if (h6 < 0) h6 += 6;
        var h = (float)(h6 / 6);
        if (h >= 1) h = 0;
        return (h, (float)s, (float)max);
    }

    /// <summary>The colour of hue <paramref name="h"/> (wrapped into 0 to 1; NaN or infinite is 0), saturation
    /// <paramref name="s"/> and value <paramref name="v"/> (each clamped to 0 to 1), with alpha <paramref name="a"/>.</summary>
    public static Color FromHsv(float h, float s, float v, byte a = 255)
    {
        double hh = float.IsFinite(h) ? h - Math.Floor(h) : 0;
        double ss = Clamp01(s), vv = Clamp01(v);
        var h6 = hh * 6;
        var i = (int)Math.Floor(h6);
        var f = h6 - i;
        var p = vv * (1 - ss);
        var q = vv * (1 - ss * f);
        var t = vv * (1 - ss * (1 - f));
        var (r, g, b) = (i % 6) switch
        {
            0 => (vv, t, p),
            1 => (q, vv, p),
            2 => (p, vv, t),
            3 => (p, q, vv),
            4 => (t, p, vv),
            _ => (vv, p, q),
        };
        return new Color(Byte(r), Byte(g), Byte(b), a);
    }

    private static byte Byte(double x) => (byte)Math.Clamp(Math.Round(x * 255, MidpointRounding.AwayFromZero), 0, 255);

    /// <summary>The saturation (left 0, right 1) and value (top 1, bottom 0) under the pointer in the square from
    /// (<paramref name="minX"/>, <paramref name="minY"/>) to (<paramref name="maxX"/>, <paramref name="maxY"/>), clamped to
    /// its edges (a drag past them holds the edge). A square of no size gives (0, 1).</summary>
    public static (float S, float V) PickSv(float px, float py, float minX, float minY, float maxX, float maxY)
    {
        float w = maxX - minX, h = maxY - minY;
        if (!(w > 0) || !(h > 0)) return (0, 1);
        return (Clamp01((px - minX) / w), 1 - Clamp01((py - minY) / h));
    }

    /// <summary>One arrow-key or D-pad press moves saturation, value or hue by this much: 32 presses from edge to edge.</summary>
    public const float NavStep = 1f / 32;

    /// <summary>The highest hue: just under 1 (the bar's bottom end), as the pointer reaches it.</summary>
    public static readonly float HueMax = MathF.BitDecrement(1f);

    /// <summary><paramref name="x"/> moved one <see cref="NavStep"/> in <paramref name="dir"/> (-1 or +1) and held within 0 to 1.</summary>
    public static float Step(float x, int dir) => Clamp01(x + dir * NavStep);

    /// <summary><paramref name="h"/> moved one <see cref="NavStep"/> in <paramref name="dir"/> and held within 0 to <see cref="HueMax"/>
    /// (the bar has two ends; the hue does not wrap there).</summary>
    public static float StepHue(float h, int dir)
    {
        var n = h + dir * NavStep;
        return !(n > 0) ? 0 : n >= 1 ? HueMax : n;
    }

    /// <summary>The hue under the pointer on the bar from <paramref name="minY"/> (0, red) to <paramref name="maxY"/> (just
    /// under 1, red again), clamped to its ends.</summary>
    public static float PickHue(float py, float minY, float maxY)
    {
        var h = maxY - minY;
        if (!(h > 0)) return 0;
        var t = Clamp01((py - minY) / h);
        return t >= 1 ? MathF.BitDecrement(1f) : t;
    }

    /// <summary>One picker's hue, saturation and value between frames: a pick that ends on grey or black keeps the hue (and,
    /// on black, the saturation) the player had, which the colour alone no longer holds.</summary>
    internal sealed class PickerState
    {
        public float H, S, V;
        /// <summary>The box for the colour's code under the picker.</summary>
        public readonly UiColorCode.BoxState Code = new();
        private Color? _last;

        /// <summary>Takes <paramref name="c"/> as the colour now: unchanged since this picker made it, nothing moves; else
        /// its HSV, keeping the hue of a grey and the hue and saturation of black.</summary>
        public void Sync(Color c)
        {
            if (_last is { } last && last.R == c.R && last.G == c.G && last.B == c.B) return;
            var (h, s, v) = ToHsv(c);
            if (v > 0)
            {
                if (s > 0) H = h;
                S = s;
            }
            V = v;
            _last = c;
        }

        /// <summary>The colour of the state now, with alpha <paramref name="a"/>; remembered as this picker's own.</summary>
        public Color Current(byte a)
        {
            var c = FromHsv(H, S, V, a);
            _last = c;
            return c;
        }
    }

    // keyed by (mod id, picker id) without building a string: the picker is drawn every frame and allocates nothing
    private static readonly Dictionary<(string Mod, string Id), PickerState> States = new();
    private const int MaxStates = 512;

    /// <summary>The state of the picker <paramref name="id"/> of <paramref name="mod"/> (UI thread). Past
    /// <see cref="MaxStates"/> pickers it starts over: a forgotten state only loses the hue of a grey pick.</summary>
    internal static PickerState StateOf(string mod, string id)
    {
        if (States.TryGetValue((mod, id), out var s)) return s;
        if (States.Count >= MaxStates) States.Clear();
        s = new PickerState();
        States[(mod, id)] = s;
        return s;
    }

    private static string[] _swatchIds = [];

    /// <summary>"##swatch" + <paramref name="k"/>, made once per index (UI thread).</summary>
    internal static string SwatchId(int k)
    {
        if (k >= _swatchIds.Length)
        {
            var grown = new string[Math.Max(k + 1, Math.Max(16, _swatchIds.Length * 2))];
            _swatchIds.CopyTo(grown, 0);
            _swatchIds = grown;
        }
        return _swatchIds[k] ??= "##swatch" + k.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}

public sealed partial class UiDraw
{
    private static readonly Color PickerEdge = new(0, 0, 0, 200);
    private static readonly Color PickerMark = new(255, 255, 255, 255);
    private static readonly Color PickerFocus = new(255, 214, 90, 255);   // the keyboard / gamepad focus, over the square's own art

    /// <summary>
    /// A colour picker: a square to pick saturation (left to right) and brightness (top to bottom), a bar beside it to pick
    /// the hue, a box for the colour's code (since 1.0), and under them a row of <paramref name="swatches"/> to pick with one
    /// click (also with a gamepad or the keyboard: they are ordinary selectable widgets). Press and drag in the square or the bar; a drag past their edges
    /// holds the edge. With the keyboard or gamepad focus on the square the arrow keys or the D-pad move the pick one step
    /// (a 32nd of the way) per press, repeating while held; on the bar up and down move the hue. A press that could not
    /// move the pick (at an edge) is left to the game's navigation, so the focus moves on to the next widget there; Tab
    /// leaves any time; A, Enter or Space on the square or the bar do not move the pick. The box takes <c>#1E90FF</c>,
    /// <c>1E90FF</c>, <c>#19F</c> and <c>30, 144, 255</c>, typed or pasted; a text that is no colour changes nothing and is
    /// marked. A on it opens a letter board for a controller. Draw it every frame with the same
    /// <paramref name="id"/>; it keeps the hue of a grey or black pick between frames. Returns true in the frames
    /// <paramref name="color"/> changed. The picker never changes <see cref="Color.A"/>: a swatch gives its red, green and
    /// blue, and so does the box (<see cref="ColorPickerWithAlpha"/> takes an alpha too). Since 0.2.0-dev.32.35.
    /// </summary>
    /// <param name="id">The picker's id, unique in its window (as a widget label's <c>##id</c>). Nothing of it is shown.</param>
    /// <param name="color">The colour, changed by the player's pick.</param>
    /// <param name="swatches">Colours to offer as one-click swatches under the picker (wrapped into rows); empty: none.</param>
    /// <param name="size">The square's side in pixels; 0: about ten text lines, fit to the space left.</param>
    /// <returns>True when <paramref name="color"/> changed this frame.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is null or empty.</exception>
    /// <remarks>Needs kiln.ui's layout calls (<see cref="HasLayout"/>); without them (an older Kiln) it draws a short note
    /// and returns false. Dragging needs the pointer (<see cref="Pointer"/>); the swatches work without it.</remarks>
    /// <example><code>
    /// var tint = Color.White;
    /// UiDraw.Window("Tint", ui =&gt;
    /// {
    ///     ui.Text("Cloak");
    ///     if (ui.ColorPicker("cloak", ref tint, [new Color(176, 32, 32), new Color(32, 96, 176)])) Apply(tint);
    /// });
    /// </code></example>
    public bool ColorPicker(string id, ref Color color, ReadOnlySpan<Color> swatches = default, float size = 0) =>
        PickColor("UiDraw.ColorPicker", id, ref color, swatches, size, alpha: false);

    private bool PickColor(string api, string id, ref Color color, ReadOnlySpan<Color> swatches, float size, bool alpha)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        // a late call (no mod on the thread under a gone mod's flow) draws and picks nothing (since 1.0); a gone mod's own
        // leftover draw code (a boot author's window after its OnBoot) keeps its picker, whose state is its own
        if (!ModContext.TryCaller(api, out var owner, LateCallKind.StillReads) && owner is null) return false;
        if (!HasLayout)
        {
            TextDisabled("(this Kiln cannot draw a colour picker)");
            return false;
        }

        var cur = Cursor;
        var font = cur.FontSize > 0 ? cur.FontSize : 16;
        var gap = MathF.Max(4, MathF.Round(font * 0.5f));
        var barWidth = MathF.Max(10, MathF.Round(font * 1.2f));
        var side = size > 0
            ? size
            : MathF.Round(MathF.Max(font * 4, MathF.Min(font * 10, cur.AvailWidth - barWidth - gap)));

        var state = UiColorMath.StateOf(owner?.Info.Id ?? "", id);
        state.Sync(color);
        var picked = false;
        var before = color;

        using (Id(id))
        {
            if (CodeBoard(state.Code, ref color, alpha))
            {
                state.Sync(color);
                return color != before;
            }
            Selectable("##sv", false, side, side);
            var square = LastItem;
            // a mouse press picks under the pointer; A or Enter / Space also make the item active (while held), with the
            // pointer wherever the mouse was left, so they pick nothing (the keys move the pick)
            if (square.Active && ButtonHeld() && Pointer is { } p)
            {
                (state.S, state.V) = UiColorMath.PickSv(p.X, p.Y, square.MinX, square.MinY, square.MaxX, square.MaxY);
                picked = true;
            }
            else if (square.Focused) picked = NudgeSquare(state);
            SameLine(0, gap);
            if (state.Code.TakeReturn()) FocusKeyboardHere();  // the letter board closed: the focus is beside the box again
            Selectable("##hue", false, barWidth, side);
            var bar = LastItem;
            if (bar.Active && ButtonHeld() && Pointer is { } q)
            {
                state.H = UiColorMath.PickHue(q.Y, bar.MinY, bar.MaxY);
                picked = true;
            }
            else if (bar.Focused) picked |= NudgeBar(state);
            if (picked) color = state.Current(color.A);

            DrawPickerSquare(square, state);
            DrawPickerBar(bar, state.H);

            CodeBox(state.Code, ref color, alpha, side + gap + barWidth, picked);
            state.Sync(color);

            if (!swatches.IsEmpty)
            {
                var chip = MathF.Max(12, MathF.Round(font * 1.4f));
                var perRow = Math.Max(1, (int)((side + gap + barWidth + gap) / (chip + gap)));
                for (var k = 0; k < swatches.Length; k++)
                {
                    var sw = swatches[k];
                    var on = sw.R == color.R && sw.G == color.G && sw.B == color.B;
                    if (k % perRow != 0) SameLine(0, gap);
                    var clicked = Selectable(UiColorMath.SwatchId(k), on, chip, chip);
                    var it = LastItem;
                    DrawRect(UiLayer.Window, it.MinX, it.MinY, it.MaxX, it.MaxY, sw with { A = 255 }, 3);
                    DrawRect(UiLayer.Window, it.MinX, it.MinY, it.MaxX, it.MaxY, on ? PickerMark : PickerEdge, 3, on ? 2 : 1);
                    if (it.Focused) DrawRect(UiLayer.Window, it.MinX - 2, it.MinY - 2, it.MaxX + 2, it.MaxY + 2, PickerFocus, 4, 2);
                    if (clicked)
                    {
                        color = sw with { A = color.A };
                        state.Sync(color);
                    }
                }
            }
        }
        return color != before;
    }

    /// <summary>One direction of the picker's keys: the arrow key or the D-pad (repeating while held). It is claimed from the
    /// game's navigation only while the pick can still move that way, so a press at an edge moves the focus on instead
    /// (a claimed press reaches no one else: with the square focused and no way out, the pad would be stuck there).</summary>
    private bool NavPressed(UiKey arrow, UiKey pad, bool canMove)
    {
        var a = KeyPressed(arrow, repeat: true, claim: canMove);
        var b = KeyPressed(pad, repeat: true, claim: canMove);
        return canMove && (a | b);
    }

    /// <summary>The square has the focus: the arrow keys and the D-pad move saturation (left, right) and value (up, down).</summary>
    private bool NudgeSquare(UiColorMath.PickerState st)
    {
        int ds = 0, dv = 0;
        if (NavPressed(UiKey.Left, UiKey.GamepadDpadLeft, st.S > 0)) ds--;
        if (NavPressed(UiKey.Right, UiKey.GamepadDpadRight, st.S < 1)) ds++;
        if (NavPressed(UiKey.Up, UiKey.GamepadDpadUp, st.V < 1)) dv++;
        if (NavPressed(UiKey.Down, UiKey.GamepadDpadDown, st.V > 0)) dv--;
        if (ds == 0 && dv == 0) return false;
        st.S = UiColorMath.Step(st.S, ds);
        st.V = UiColorMath.Step(st.V, dv);
        return true;
    }

    /// <summary>The bar has the focus: up and down move the hue (left and right are left to the navigation).</summary>
    private bool NudgeBar(UiColorMath.PickerState st)
    {
        var dh = 0;
        if (NavPressed(UiKey.Up, UiKey.GamepadDpadUp, st.H > 0)) dh--;
        if (NavPressed(UiKey.Down, UiKey.GamepadDpadDown, st.H < UiColorMath.HueMax)) dh++;
        if (dh == 0) return false;
        st.H = UiColorMath.StepHue(st.H, dh);
        return true;
    }

    private void DrawPickerSquare(UiItem sq, UiColorMath.PickerState state)
    {
        var side = MathF.Min(sq.Width, sq.Height);
        if (!(side > 0)) return;
        var n = Math.Clamp((int)(side / 6), 8, 24);
        for (var i = 0; i < n; i++)
        {
            var x0 = MathF.Floor(sq.MinX + sq.Width * i / n);
            var x1 = MathF.Floor(sq.MinX + sq.Width * (i + 1) / n);
            var s = (i + 0.5f) / n;
            for (var j = 0; j < n; j++)
            {
                var y0 = MathF.Floor(sq.MinY + sq.Height * j / n);
                var y1 = MathF.Floor(sq.MinY + sq.Height * (j + 1) / n);
                DrawRect(UiLayer.Window, x0, y0, x1, y1, UiColorMath.FromHsv(state.H, s, 1 - (j + 0.5f) / n));
            }
        }
        DrawRect(UiLayer.Window, sq.MinX, sq.MinY, sq.MaxX, sq.MaxY, PickerEdge, 0, 1);
        if (sq.Focused) DrawRect(UiLayer.Window, sq.MinX - 2, sq.MinY - 2, sq.MaxX + 2, sq.MaxY + 2, PickerFocus, 0, 2);
        var mx = sq.MinX + state.S * sq.Width;
        var my = sq.MinY + (1 - state.V) * sq.Height;
        DrawRect(UiLayer.Window, mx - 6, my - 6, mx + 6, my + 6, PickerEdge, 3, 3);
        DrawRect(UiLayer.Window, mx - 5, my - 5, mx + 5, my + 5, PickerMark, 3, 2);
    }

    private void DrawPickerBar(UiItem bar, float hue)
    {
        if (!(bar.Height > 0) || !(bar.Width > 0)) return;
        var m = Math.Clamp((int)(bar.Height / 4), 12, 48);
        for (var k = 0; k < m; k++)
        {
            var y0 = MathF.Floor(bar.MinY + bar.Height * k / m);
            var y1 = MathF.Floor(bar.MinY + bar.Height * (k + 1) / m);
            DrawRect(UiLayer.Window, bar.MinX, y0, bar.MaxX, y1, UiColorMath.FromHsv((k + 0.5f) / m, 1, 1));
        }
        DrawRect(UiLayer.Window, bar.MinX, bar.MinY, bar.MaxX, bar.MaxY, PickerEdge, 0, 1);
        if (bar.Focused) DrawRect(UiLayer.Window, bar.MinX - 2, bar.MinY - 2, bar.MaxX + 2, bar.MaxY + 2, PickerFocus, 0, 2);
        var y = bar.MinY + hue * bar.Height;
        DrawRect(UiLayer.Window, bar.MinX - 2, y - 3, bar.MaxX + 2, y + 3, PickerEdge, 2, 2);
        DrawRect(UiLayer.Window, bar.MinX - 1, y - 2, bar.MaxX + 1, y + 2, PickerMark, 2, 1);
    }
}
