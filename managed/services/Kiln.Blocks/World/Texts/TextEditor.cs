// SPDX-License-Identifier: MIT
// What stands in the text window of a mouse and keyboard player (since 1.0): the buttons that put tags in, the paints, the text
// field with all the room the window has, and the sign itself as it will look. The edits are TextMarks' (Kiln.Ui), plain and tested
// without a screen; here is only where things stand.
using System.Globalization;
using System.Text;

namespace Kiln;

internal sealed class TextEditor(TextAsk ask)
{
    // kiln-game-value: not a game value: paints that suit a sign
    internal static readonly Color[] Paints =
    [
        new(0x2a, 0x1a, 0x10), new(0x15, 0x15, 0x15), new(0xa3, 0x2b, 0x1c), new(0x2f, 0x5f, 0x2c), new(0x23, 0x4c, 0x8a), new(0xc9, 0x8b, 0x1e), new(0xe8, 0xdc, 0xc0),
    ];
    private static readonly Color Chosen = new(255, 214, 90), Edge = new(0, 0, 0, 200);
    private const int MostDrawn = 3000;

    private readonly TextLetters _letters = new();
    // what is marked in the field, as it was while it had the keys: a click on a button takes them away
    private (int From, int To) _marked = (int.MaxValue, int.MaxValue);
    private bool _give = true, _keys = true;  // the mark goes to the field; so do the keys
    private bool _picked;
    /// <summary>The player opened the picker for any paint.</summary>
    internal bool Picking { get; set; }
    private float _below;                     // height of what stands under the field, as drawn last
    private (string Text, int From, int To) _known = ("", -1, -1);
    private (TextAlign? Align, bool Bold, bool Italic, bool List, Color? Paint) _state;
    private (string Text, int Version, MarkedText Read, TextFitted? Fit, TextInk Ink)? _view;

    /// <summary>The window's height in pixels in which nothing has to scroll, as of the last frame.</summary>
    internal float Wanted { get; private set; }

    internal (int From, int To) Marked => _marked;

    /// <summary>The middle of each button and paint, as drawn last.</summary>
    internal readonly Dictionary<string, (float X, float Y)> Places = [];

    private bool Marks => ask.Style?.Marks == true;

    internal static int Rows(int lines) => Math.Max(6, lines);

    /// <summary>The buttons, the field and the sign. What stands below them is <paramref name="under"/>'s, drawn with the text as it is now.</summary>
    internal void Draw(UiDraw d, ref string text, int most, Action<UiDraw, string> under)
    {
        var start = d.Cursor;
        var em = start.FontSize > 0 ? start.FontSize : 16 * d.Scale;
        var gap = MathF.Round(em * 0.4f);
        var aside = gap * 2;
        if (Marks) Tools(d, ref text, start, em, gap);
        var body = d.Cursor;
        if (_below <= 0) _below = em * 5;
        var room = MathF.Max(em * 3, body.AvailHeight - _below - gap);
        var wide = body.AvailWidth;
        var beside = ask.Style is not null && wide >= em * 36;
        var picker = Picking ? MathF.Min(em * 8, room * 0.6f) : 0;
        var field = beside ? MathF.Floor(wide * 0.56f) : wide;
        // the picker is a square and a bar; the sign stands beside it if there is room for both
        var column = wide - field - aside;
        var both = picker > 0 && column - picker * 1.4f - aside >= em * 9;
        // under the field the sign has what the field can spare
        var plate = ask.Style is null ? 0 : beside ? room - (picker > 0 && !both ? picker + gap : 0)
            : MathF.Min(room * 0.36f, field * ask.Style.Height / ask.Style.Width + em);
        if (!beside && room - plate - (picker > 0 ? picker + gap : 0) < em * 6) plate = 0;
        var tall = beside ? room : room - (plate > 0 ? plate + gap : 0) - (picker > 0 ? picker + gap : 0);
        tall = MathF.Max(em * 2.5f, tall);
        if (!beside && picker > 0)
        {
            Picker(d, ref text, picker);
            d.SetCursor(body.X, d.Cursor.Y + gap - MathF.Max(0, d.Cursor.Y - (body.Y + picker)));
            body = d.Cursor;
        }
        Field(d, ref text, most, field, tall);
        if (beside)
        {
            var (x, y) = (body.X + field + aside, body.Y);
            if (picker > 0)
            {
                d.SetCursor(x, y);
                Picker(d, ref text, picker);
                if (both) x += picker * 1.4f + aside;
                else y += picker + gap;
            }
            if (plate > em * 3)
            {
                d.SetCursor(x, y);
                View(d, text, body.X + wide - x, plate, em);
            }
        }
        else if (plate > 0)
        {
            d.SetCursor(body.X, body.Y + tall + gap);
            View(d, text, wide, plate, em);
        }
        d.SetCursor(body.X, body.Y + (beside ? room : tall + (plate > 0 ? plate + gap : 0)) + gap);
        var foot = d.Cursor.Y;
        under(d, text);
        _below = d.Cursor.Y - foot;
        // the frame around the contents, the buttons, and a line for each the sign takes
        var tools = start.AvailHeight - body.AvailHeight;
        var frame = d.OuterWindowRect.Height - start.AvailHeight;
        var rows = ask.Lines == 1 && ask.Style is null ? 2 : Rows(ask.Lines);  // one line with nothing beside it
        Wanted = frame + tools + (rows + 1) * em + gap + _below;
    }

    // ---- the text field ----

    private void Field(UiDraw d, ref string text, int most, float width, float height)
    {
        if (_keys) d.FocusKeyboardHere();
        if (ask.Lines == 1)
        {
            d.NextItemWidth(width);
            d.InputText("##kiln-text", ref text, most);
        }
        else
        {
            TextGlyphs.Wrap();
            d.InputMultiline("##kiln-text", ref text, most, width, height);
        }
        if (_give)
        {
            if (!TextGlyphs.Mark(Bytes(text, _marked.From), Bytes(text, _marked.To))) return;
            (_give, _keys) = (false, false);
            _marked = (Math.Min(_marked.From, text.Length), Math.Min(_marked.To, text.Length));
        }
        else if (TextGlyphs.Marked() is { } m) _marked = (Characters(text, m.From), Characters(text, m.To));
    }

    /// <summary>UTF-8 bytes before character <paramref name="at"/>.</summary>
    internal static int Bytes(string text, int at) => Encoding.UTF8.GetByteCount(text.AsSpan(0, Math.Clamp(at, 0, text.Length)));

    /// <summary>The character at so many UTF-8 bytes.</summary>
    internal static int Characters(string text, int bytes)
    {
        var at = 0;
        foreach (var r in text.EnumerateRunes())
        {
            if (bytes <= 0) break;
            bytes -= r.Utf8SequenceLength;
            at += r.Utf16SequenceLength;
        }
        return at;
    }

    /// <summary>What a button does: the text changes, and the field gets the keys and the mark back.</summary>
    internal void Apply(ref string text, TextMarks.Edit edit, bool keys = true)
    {
        text = edit.Text;
        _marked = (edit.From, edit.To);
        _give = true;
        _keys = keys;
    }

    // ---- the buttons ----

    private void Tools(UiDraw d, ref string text, UiCursor start, float em, float gap)
    {
        var own = ask.Style!.Align;
        int from = Math.Min(_marked.From, text.Length), to = Math.Min(_marked.To, text.Length);
        if (_known != (text, from, to))
        {
            _known = (text, from, to);
            _state = (TextMarks.AlignOf(text, from, to, own), TextMarks.Has(text, from, to, false), TextMarks.Has(text, from, to, true),
                TextMarks.Listed(text, from, to), TextMarks.PaintOf(text, from, to));
        }
        var row = new Row(d, start.ScreenX + start.AvailWidth, gap, em, Places);
        TextMarks.Edit? edit = null;
        if (row.Button(TextTexts.Left, "left", _state.Align == TextAlign.Left)) edit = TextMarks.Align(text, from, to, TextAlign.Left, own);
        if (row.Button(TextTexts.Center, "center", _state.Align == TextAlign.Center)) edit = TextMarks.Align(text, from, to, TextAlign.Center, own);
        if (row.Button(TextTexts.Right, "right", _state.Align == TextAlign.Right)) edit = TextMarks.Align(text, from, to, TextAlign.Right, own);
        row.Apart();
        if (row.Button(TextTexts.Bold, "bold", _state.Bold, UiFont.GameBold)) edit = TextMarks.Toggle(text, from, to, italic: false);
        if (row.Button(TextTexts.Italic, "italic", _state.Italic, UiFont.GameItalic)) edit = TextMarks.Toggle(text, from, to, italic: true);
        if (row.Button(TextTexts.List, "list", _state.List)) edit = TextMarks.List(text, from, to);
        row.Next();
        if (row.Button(TextTexts.AsTheSign, "own", _state.Paint is null)) edit = TextMarks.Paint(text, from, to, null);
        for (var i = 0; i < Paints.Length; i++)
            if (row.Chip(i, Paints[i], _state.Paint == Paints[i])) edit = TextMarks.Paint(text, from, to, Paints[i]);
        if (row.Button(TextTexts.OtherPaint, "other", Picking)) Picking = !Picking;
        if (edit is { } e) Apply(ref text, e);
        d.Space(1, gap / 2);
    }

    /// <summary>Things beside each other as long as they fit, then in the next line.</summary>
    private struct Row(UiDraw d, float right, float gap, float em, Dictionary<string, (float X, float Y)> places)
    {
        private float _end = float.NegativeInfinity, _apart, _tall = em * 1.6f;

        internal void Apart() => _apart = gap * 2;
        internal void Next() => _end = float.NegativeInfinity;

        private void Before(float width)
        {
            var space = gap + _apart;
            if (float.IsFinite(_end) && _end + space + width <= right) d.SameLine(0, space);
            _apart = 0;
        }

        internal bool Button(UiText words, string id, bool on, UiFont font = UiFont.Default)
        {
            var label = words.ToString();
            using var face = d.Font(font);
            var width = MathF.Ceiling(d.MeasureText(label).Width + em * 1.4f);
            Before(width);
            var pressed = d.Button($"{label}##kiln-text-{id}", width);
            var at = d.LastItem;
            places[id] = ((at.MinX + at.MaxX) / 2, (at.MinY + at.MaxY) / 2);
            if (on) d.DrawRect(UiLayer.Window, at.MinX + em * 0.3f, at.MaxY - em * 0.16f, at.MaxX - em * 0.3f, at.MaxY - em * 0.04f, Chosen);
            (_end, _tall) = (at.MaxX, at.MaxY - at.MinY);
            return pressed;
        }

        internal bool Chip(int n, Color paint, bool on)
        {
            var side = MathF.Round(_tall);
            Before(side);
            // as high as the buttons beside it: a thing without a frame starts where their words do
            var c = d.Cursor;
            d.SetCursor(c.X, c.Y - (_tall - em) / 2);
            var pressed = d.Selectable($"##kiln-text-paint{n}", false, side, side);
            // the item reaches into the space around it: the paint does not
            var at = d.LastItem;
            float cx = (at.MinX + at.MaxX) / 2, cy = (at.MinY + at.MaxY) / 2;
            places[$"paint{n}"] = (cx, cy);
            at = at with { MinX = cx - side / 2, MaxX = cx + side / 2, MinY = cy - side / 2, MaxY = cy + side / 2 };
            d.DrawRect(UiLayer.Window, at.MinX, at.MinY, at.MaxX, at.MaxY, paint, 3);
            var marked = on || at.Focused || at.Hovered;
            d.DrawRect(UiLayer.Window, at.MinX, at.MinY, at.MaxX, at.MaxY, marked ? Chosen : Edge, 3, on ? 3 : marked ? 2 : 1);
            _end = at.MaxX;
            return pressed;
        }
    }

    private void Picker(UiDraw d, ref string text, float side)
    {
        int from = Math.Min(_marked.From, text.Length), to = Math.Min(_marked.To, text.Length);
        var paint = TextMarks.PaintOf(text, from, to) ?? ask.Style!.Drawn.Paint with { A = 255 };
        if (d.ColorPicker("kiln-text-picker", ref paint, size: side))
        {
            // the keys stay with the picker; the field takes the text once the player lets go, as one step to undo
            Apply(ref text, TextMarks.Paint(text, from, to, paint), keys: false);
            (_give, _picked) = (false, true);
        }
        else if (_picked && !d.ButtonHeld()) (_give, _picked) = (true, false);
    }

    // ---- the sign ----

    /// <summary>The text on a plate as bright as the sign, through the layout the sign itself has.</summary>
    private void View(UiDraw d, string text, float width, float height, float em)
    {
        var style = ask.Style!.Drawn;
        d.Space(width, height);
        var box = d.LastItem;
        // some wood around the place of the text
        float edge = MathF.Round(em * 0.7f), rim = MathF.Max(2, em * 0.12f);
        var perMetre = MathF.Min((width - 2 * edge) / style.Width, (height - 2 * edge) / style.Height);
        float w = style.Width * perMetre, h = style.Height * perMetre, x = MathF.Round(box.MinX + (width - w) / 2), y = MathF.Round(box.MinY + edge);
        d.DrawRect(UiLayer.Window, x - edge, y - edge, x + w + edge, y + h + edge, Plate(style.SurfaceBrightness * 0.7f));
        d.DrawRect(UiLayer.Window, x - edge + rim, y - edge + rim, x + w + edge - rim, y + h + edge - rim, Plate(style.SurfaceBrightness));

        _letters.Fonts(TextGlyphs.Generation);
        for (var i = 0; i < 4 && _letters.Next(64) is { } next && TextGlyphs.Read(next.Font, next.Letters, out var line, out var ascent) is { } got; i++)
            _letters.Take(next.Font, line, got, Environment.TickCount64, ascent);
        _letters.Again(Environment.TickCount64);
        if (_view is not { } v || v.Text != text || v.Version != _letters.VersionOf(TextLayout.Fonts(v.Read, style.Font)))
        {
            // as the server will keep it
            var read = TextMarks.Read(PlainText.Of(text, ask.Letters, ask.Lines, style.Marks), style.Marks);
            if (_letters.For(style.Font, read) is { } ink) _view = v = (text, ink.Version, read, TextLayout.Fit(read, style, ink), ink);
            else if (_view is { } old) v = old;  // the letters come at the next frame
            else return;
        }
        if (v.Fit is not { } fit) return;
        var perPixel = fit.MetresPerPixel * perMetre;
        var drawn = 0;
        foreach (var some in fit.Glyphs.GroupBy(g => g.Font))
        {
            using var cut = d.Font(some.Key);
            using var regular = cut.Pushed || some.Key == UiFont.Default ? default : d.Font(UiFont.Game);
            var size = v.Ink.Faces[some.Key].Line * perPixel;
            foreach (var g in some)
            {
                if (++drawn > MostDrawn) return;
                float gx = x + fit.X * perMetre + g.X * perPixel, gy = y + fit.Y * perMetre + g.Y * perPixel;
                var paint = (g.Paint ?? style.Paint) with { A = style.Paint.A };
                if (g.Ink.Found) d.DrawText(UiLayer.Window, gx - g.Ink.Left * perPixel, gy - g.Ink.Top * perPixel, new Rune(g.Rune).ToString(), paint, size);
                else d.DrawRect(UiLayer.Window, gx, gy, gx + g.Ink.Width * perPixel, gy + g.Ink.Height * perPixel, paint, 0, 1);
            }
        }
    }

    /// <summary>Wood as bright as the sign says; a bright surface turns to plaster.</summary>
    internal static Color Plate(float brightness)
    {
        const float wood = 0.45f;
        float r = 150, g = 106, b = 66;
        if (brightness <= wood) (r, g, b) = (r * brightness / wood, g * brightness / wood, b * brightness / wood);
        else
        {
            var t = (brightness - wood) / (1 - wood);
            (r, g, b) = (r + (255 - r) * t, g + (255 - g) * t, b + (255 - b) * t);
        }
        return new((byte)r, (byte)g, (byte)b);
    }

    /// <summary>What the player reads under the field: how many letters, or what is too much. Null: the text can go as it is.</summary>
    internal static (string Words, bool Over) Count(string text, TextAsk ask)
    {
        var marks = ask.Style?.Marks == true;
        var clean = PlainText.Of(text, marks ? PlainText.Longest : 20_000, ask.Lines);
        var count = PlainText.Letters(TextMarks.Plain(clean, marks));
        if (count <= ask.Letters && marks && PlainText.Letters(clean) > PlainText.WithTags(ask.Letters)) return (TextTexts.TooManyTags.ToString(), true);
        return (string.Format(CultureInfo.CurrentCulture, TextTexts.Letters.ToString(), count, ask.Letters), count > ask.Letters);
    }

    /// <summary>The field's size in bytes: room to go over the limit a little and read so.</summary>
    internal static int Most(TextAsk ask)
    {
        var letters = ask.Style?.Marks == true ? PlainText.WithTags(ask.Letters) : ask.Letters;
        return Math.Min(Math.Max(letters * 4 + ask.Lines, Encoding.UTF8.GetByteCount(ask.Text)) + 64, 1 << 16);
    }
}
