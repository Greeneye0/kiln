// SPDX-License-Identifier: MIT
// The tags in a text on a placed thing (since 1.0): [b] and [i] around letters, [color=#rrggbb] around letters, and [left], [center]
// or [right] at the start of a line. The one reader of them, for the server's limits, the layout, the text window and a mod's plain
// read. A tag that is unknown, broken, not closed or not opened is letters like any other: no text ever disappears.
using System.Globalization;
using System.Text;

namespace Kiln;

/// <summary>One letter of a text, with what the tags around it say.</summary>
/// <param name="Rune">The code point; <c>'\n'</c> ends a line.</param>
/// <param name="Bold">Inside [b].</param>
/// <param name="Italic">Inside [i].</param>
/// <param name="Paint">Inside [color=..]; null: the sign's own paint.</param>
/// <param name="At">Where it stands in the text as typed (UTF-16).</param>
internal readonly record struct TextLetter(int Rune, bool Bold = false, bool Italic = false, Color? Paint = null, int At = 0)
{
    /// <summary>The cut of <paramref name="font"/> it is drawn with. The font of Kiln's windows has one cut only.</summary>
    internal UiFont Font(UiFont font)
    {
        if (font == UiFont.Default) return font;
        var bold = Bold || font is UiFont.GameBold or UiFont.GameBoldItalic;
        var italic = Italic || font is UiFont.GameItalic or UiFont.GameBoldItalic;
        return (bold, italic) switch { (true, true) => UiFont.GameBoldItalic, (true, false) => UiFont.GameBold, (false, true) => UiFont.GameItalic, _ => UiFont.Game };
    }

    internal bool SameLook(TextLetter o) => Bold == o.Bold && Italic == o.Italic && Paint == o.Paint;
}

/// <summary>A text read: its letters, and the alignment each typed line asks for (null: the sign's own).</summary>
internal sealed class MarkedText(TextLetter[] letters, TextAlign?[] aligns, int length)
{
    internal readonly TextLetter[] Letters = letters;
    internal readonly TextAlign?[] Aligns = aligns;
    /// <summary>The length of the text as typed.</summary>
    internal readonly int Length = length;

    /// <summary>What it says, without a tag.</summary>
    internal string Plain
    {
        get
        {
            var s = new StringBuilder(Letters.Length);
            foreach (var l in Letters) s.Append(new Rune(l.Rune).ToString());
            return s.ToString();
        }
    }
}

internal static class TextMarks
{
    // kiln-game-value: not a game value: Unicode's "bullet"
    internal const int Bullet = 0x2022;

    private enum Tag { Bold, Italic, Paint }

    private readonly record struct Found(int At, int Length, Tag Tag, bool Opens, Color Paint);

    /// <summary>Reads a text. <paramref name="marks"/> false: the place takes no tags, every character is a letter.</summary>
    internal static MarkedText Read(string text, bool marks = true)
    {
        var letters = new List<TextLetter>(text.Length);
        var aligns = new List<TextAlign?>();
        var tags = marks ? Pairs(text) : [];
        int next = 0, bold = 0, italic = 0;
        var paints = new Stack<Color>();
        var starts = true;
        for (var i = 0; i < text.Length;)
        {
            if (starts)
            {
                starts = false;
                var length = 0;
                var align = marks ? AlignAt(text, i, out length) : null;
                aligns.Add(align);
                if (align is not null)
                {
                    i += length;
                    continue;
                }
            }
            if (next < tags.Count && tags[next].At == i)
            {
                var t = tags[next++];
                switch (t.Tag)
                {
                    case Tag.Bold: bold += t.Opens ? 1 : -1; break;
                    case Tag.Italic: italic += t.Opens ? 1 : -1; break;
                    default:
                        if (t.Opens) paints.Push(t.Paint);
                        else paints.Pop();
                        break;
                }
                i += t.Length;
                continue;
            }
            Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var used);
            letters.Add(new(rune.Value, bold > 0, italic > 0, paints.Count > 0 ? paints.Peek() : null, i));
            i += used;
            starts = rune.Value == '\n';
        }
        if (starts) aligns.Add(null);
        return new([.. letters], [.. aligns], text.Length);
    }

    /// <summary>What a text says without its tags.</summary>
    internal static string Plain(string text, bool marks) => marks && text.Contains('[') ? Read(text).Plain : text;

    // Every tag that has its partner, in order. Each kind pairs up on its own: [b]a[i]b[/b]c[/i] is what it looks like.
    private static List<Found> Pairs(string text)
    {
        var all = new List<Found>();
        if (!text.Contains('[')) return all;
        var open = new[] { new Stack<int>(), new Stack<int>(), new Stack<int>() };
        var paired = new List<bool>();
        for (var i = text.IndexOf('['); i >= 0 && i < text.Length;)
        {
            if (TagAt(text, i) is { } t)
            {
                all.Add(t);
                paired.Add(false);
                var waiting = open[(int)t.Tag];
                if (t.Opens) waiting.Push(all.Count - 1);
                else if (waiting.TryPop(out var from)) paired[from] = paired[^1] = true;
                i += t.Length;
            }
            else i++;
            i = i < text.Length ? text.IndexOf('[', i) : -1;
        }
        var kept = new List<Found>();
        for (var i = 0; i < all.Count; i++) if (paired[i]) kept.Add(all[i]);
        return kept;
    }

    private static bool Is(string text, int at, string tag) => string.Compare(text, at, tag, 0, tag.Length, StringComparison.OrdinalIgnoreCase) == 0;

    private static Found? TagAt(string text, int i)
    {
        if (Is(text, i, "[b]")) return new(i, 3, Tag.Bold, true, default);
        if (Is(text, i, "[/b]")) return new(i, 4, Tag.Bold, false, default);
        if (Is(text, i, "[i]")) return new(i, 3, Tag.Italic, true, default);
        if (Is(text, i, "[/i]")) return new(i, 4, Tag.Italic, false, default);
        if (Is(text, i, "[/color]")) return new(i, 8, Tag.Paint, false, default);
        const int whole = 15;  // [color=#rrggbb]
        if (Is(text, i, "[color=#") && i + whole <= text.Length && text[i + whole - 1] == ']' &&
            uint.TryParse(text.AsSpan(i + 8, 6), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v))
            return new(i, whole, Tag.Paint, true, Color.FromRgba(v << 8 | 0xff));
        return null;
    }

    private static TextAlign? AlignAt(string text, int i, out int length)
    {
        foreach (var align in (ReadOnlySpan<TextAlign>)[TextAlign.Left, TextAlign.Center, TextAlign.Right])
            if (Is(text, i, TagOf(align)))
            {
                length = TagOf(align).Length;
                return align;
            }
        length = 0;
        return null;
    }

    private static string TagOf(TextAlign align) => align switch { TextAlign.Left => "[left]", TextAlign.Right => "[right]", _ => "[center]" };

    // ---- writing ----

    /// <summary>The text of these letters, each tag once around all it holds. <paramref name="at"/>: where each letter stands in it.</summary>
    internal static string Write(IReadOnlyList<TextLetter> letters, IReadOnlyList<TextAlign?> aligns, int[]? at = null)
    {
        var s = new StringBuilder(letters.Count + 32);
        var now = default(TextLetter);
        var line = 0;
        Align();
        for (var i = 0; i < letters.Count; i++)
        {
            var l = letters[i];
            if (l.Rune == '\n') l = Break(i);
            Turn(l);
            if (at is not null) at[i] = s.Length;
            s.Append(new Rune(l.Rune).ToString());
            if (l.Rune == '\n') Align();
        }
        Turn(default);
        return s.ToString();

        void Align()
        {
            if (line < aligns.Count && aligns[line] is { } a) s.Append(TagOf(a));
            line++;
        }

        // closed before opened, so that a colour never closes the one after it
        void Turn(TextLetter to)
        {
            if (now.Paint is not null && now.Paint != to.Paint) s.Append("[/color]");
            if (now.Italic && !to.Italic) s.Append("[/i]");
            if (now.Bold && !to.Bold) s.Append("[/b]");
            if (to.Paint is { } c && now.Paint != to.Paint) s.Append(CultureInfo.InvariantCulture, $"[color=#{c.R:x2}{c.G:x2}{c.B:x2}]");
            if (to.Bold && !now.Bold) s.Append("[b]");
            if (to.Italic && !now.Italic) s.Append("[i]");
            now = to;
        }

        // a line break is inside a tag only when the letters on both sides are
        TextLetter Break(int i)
        {
            var after = i;
            while (after < letters.Count && letters[after].Rune == '\n') after++;
            var next = after < letters.Count ? letters[after] : default;
            return new('\n', now.Bold && next.Bold, now.Italic && next.Italic, now.Paint == next.Paint ? now.Paint : null);
        }
    }

    // ---- the text window's buttons ----

    /// <summary>A text and what is marked in it (UTF-16, From &lt;= To; equal: only the caret).</summary>
    internal readonly record struct Edit(string Text, int From, int To);

    // The letters marked: [first, end).
    private static (int First, int End) Marked(MarkedText t, int from, int to)
    {
        int first = 0, end = 0;
        while (first < t.Letters.Length && t.Letters[first].At < from) first++;
        end = first;
        while (end < t.Letters.Length && t.Letters[end].At < to) end++;
        return (first, end);
    }

    // The typed lines the marked part touches, and the letters of those lines without the last line break.
    private static (int Line, int LastLine, int First, int End) Lines(MarkedText t, int from, int to)
    {
        var (first, end) = Marked(t, from, to);
        if (end > first && t.Letters[end - 1].Rune == '\n') end--;  // marked to the start of the next line
        var line = 0;
        for (var i = 0; i < first; i++) if (t.Letters[i].Rune == '\n') line++;
        var last = line;
        for (var i = first; i < end; i++) if (t.Letters[i].Rune == '\n') last++;
        while (first > 0 && t.Letters[first - 1].Rune != '\n') first--;
        while (end < t.Letters.Length && t.Letters[end].Rune != '\n') end++;
        return (line, last, first, end);
    }

    private static Edit Done(IReadOnlyList<TextLetter> letters, IReadOnlyList<TextAlign?> aligns, int first, int end)
    {
        var at = new int[letters.Count];
        var text = Write(letters, aligns, at);
        int Start(int i) => i < at.Length ? at[i] : text.Length;
        int After(int i) => i > 0 ? at[i - 1] + new Rune(letters[i - 1].Rune).Utf16SequenceLength : 0;
        return end > first ? new(text, Start(first), After(end)) : new(text, Caret(), Caret());

        // behind the letter before it on its line, else before the first of the line
        int Caret() => first > 0 && letters[first - 1].Rune != '\n' ? After(first) : first < at.Length ? Start(first) : text.Length;
    }

    /// <summary>How the marked lines stand; null: not all alike.</summary>
    internal static TextAlign? AlignOf(string text, int from, int to, TextAlign own)
    {
        var t = Read(text);
        var (line, last, _, _) = Lines(t, from, to);
        var a = t.Aligns[line] ?? own;
        for (var i = line + 1; i <= last; i++) if ((t.Aligns[i] ?? own) != a) return null;
        return a;
    }

    /// <summary>Puts the marked lines, or the caret's, to the left, the middle or the right. The sign's own way needs no tag.</summary>
    internal static Edit Align(string text, int from, int to, TextAlign align, TextAlign own)
    {
        var t = Read(text);
        var (first, end) = Marked(t, from, to);
        var (line, last, _, _) = Lines(t, from, to);
        for (var i = line; i <= last; i++) t.Aligns[i] = align == own ? null : align;
        return Done(t.Letters, t.Aligns, first, end);
    }

    /// <summary>Every marked letter is bold / italic already.</summary>
    internal static bool Has(string text, int from, int to, bool italic)
    {
        var t = Read(text);
        var (first, end) = Marked(t, from, to);
        var any = false;
        for (var i = first; i < end; i++)
        {
            if (t.Letters[i].Rune == '\n') continue;
            if (!(italic ? t.Letters[i].Italic : t.Letters[i].Bold)) return false;
            any = true;
        }
        return any;
    }

    /// <summary>Bold or italic around what is marked, off again when all of it is; with nothing marked a pair of tags with the caret
    /// between them.</summary>
    internal static Edit Toggle(string text, int from, int to, bool italic)
    {
        var t = Read(text);
        var (first, end) = Marked(t, from, to);
        if (first == end)
        {
            // never inside a tag, nor before a line's alignment
            var at = Outside(text, from);
            var tag = italic ? "i" : "b";
            return new(text.Insert(at, $"[{tag}][/{tag}]"), at + 3, at + 3);
        }
        var on = !Has(text, from, to, italic);
        for (var i = first; i < end; i++) t.Letters[i] = italic ? t.Letters[i] with { Italic = on } : t.Letters[i] with { Bold = on };
        return Done(t.Letters, t.Aligns, first, end);
    }

    private static int Outside(string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        if (text.Length == 0) return 0;
        if (caret > 0 && caret < text.Length && char.IsSurrogatePair(text[caret - 1], text[caret])) caret++;
        var i = text.LastIndexOf('[', Math.Max(0, Math.Min(caret, text.Length - 1)));
        if (i < 0) return caret;
        if ((i == 0 || text[i - 1] == '\n') && AlignAt(text, i, out var align) is not null) return Math.Max(caret, i + align);
        var tag = Pairs(text).Find(p => p.At == i);
        return caret > i && caret < i + tag.Length ? i + tag.Length : caret;
    }

    /// <summary>The paint of what is marked, or of the caret's line; null: the sign's own, or several.</summary>
    internal static Color? PaintOf(string text, int from, int to)
    {
        var t = Read(text);
        var (first, end) = Marked(t, from, to);
        if (first == end) (_, _, first, end) = Lines(t, from, to);
        Color? paint = null;
        var any = false;
        for (var i = first; i < end; i++)
        {
            if (t.Letters[i].Rune is '\n' or ' ') continue;
            if (any && t.Letters[i].Paint != paint) return null;
            (paint, any) = (t.Letters[i].Paint, true);
        }
        return paint;
    }

    /// <summary>Paints what is marked, or the caret's line. Null: as the sign.</summary>
    internal static Edit Paint(string text, int from, int to, Color? paint)
    {
        var t = Read(text);
        var (first, end) = Marked(t, from, to);
        var (a, b) = (first, end);
        if (a == b) (_, _, a, b) = Lines(t, from, to);
        for (var i = a; i < b; i++) t.Letters[i] = t.Letters[i] with { Paint = paint is { } c ? c with { A = 255 } : null };
        return Done(t.Letters, t.Aligns, first, end);
    }

    private static bool Dotted(IReadOnlyList<TextLetter> letters, int i) =>
        i + 1 < letters.Count && letters[i].Rune == Bullet && letters[i + 1].Rune == ' ';

    /// <summary>Every marked line that says something begins with a dot.</summary>
    internal static bool Listed(string text, int from, int to)
    {
        var t = Read(text);
        var (_, _, first, end) = Lines(t, from, to);
        for (var i = first; i <= end; i++)
        {
            if (!(i == first || t.Letters[i - 1].Rune == '\n')) continue;
            if (!Dotted(t.Letters, i) && (i < end && t.Letters[i].Rune != '\n' || first == end)) return false;
        }
        return true;
    }

    /// <summary>A dot before each marked line, or away again when all have one.</summary>
    internal static Edit List(string text, int from, int to)
    {
        var t = Read(text);
        var (first, end) = Marked(t, from, to);
        var (_, _, a, b) = Lines(t, from, to);
        var off = Listed(text, from, to);
        var letters = new List<TextLetter>(t.Letters.Length + 16);
        int newFirst = first, newEnd = end;
        for (var i = 0; i <= t.Letters.Length; i++)
        {
            var starts = i >= a && i <= b && (i == a || t.Letters[i - 1].Rune == '\n');
            var empty = i >= t.Letters.Length || t.Letters[i].Rune == '\n';
            if (starts && off && Dotted(t.Letters, i))
            {
                i += 2;
                newFirst -= Math.Clamp(first - (i - 2), 0, 2);
                newEnd -= Math.Clamp(end - (i - 2), 0, 2);
            }
            else if (starts && !off && !Dotted(t.Letters, i) && (!empty || a == b))
            {
                letters.Add(new(Bullet));
                letters.Add(new(' '));
                if (i < first || i == first && first == end) newFirst += 2;
                if (i < end || i == end && first == end) newEnd += 2;
            }
            if (i < t.Letters.Length) letters.Add(t.Letters[i]);
        }
        return Done(letters, t.Aligns, newFirst, Math.Max(newFirst, newEnd));
    }
}
