// SPDX-License-Identifier: MIT
// What the Kiln shell's four "system" pages share (Keys, Server, Conflicts, Tools: lane C4 of the in-game UI redesign,
// 0.2.0-dev.32.2; plates 03-06 and 14; the mock's style.css .split.system-split): the split of the work area into the list
// book on the left and the framed inspector on the right, the book's head (title, counter), the inspector's motif, and the
// small drawing pieces (styled text in another colour token, wrapped paragraphs, the game's icons, badges, a scroll rail).
// Since 0.2.0-dev.32.9 the pieces live in the public UiKit (UiKit.cs), which mods draw with too; SystemDraw starts it with the
// shell's scale and navigation state and forwards to it.
// Sizes are UI units (1920x1080 = 1 unit a pixel) times the shell's scale; colours are the tokens in effect (the shell's
// open / section fade included). Without kiln.ui.widgets (an older kiln-ui.dll) each page shows today's page instead.
// Render thread only.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

/// <summary>The rectangles of a system page in screen pixels.</summary>
/// <param name="Book">The list book on the left (the page's records).</param>
/// <param name="Info">The framed inspector on the right.</param>
internal readonly record struct SystemSplit(PageRect Book, PageRect Info)
{
    /// <summary>style.css .system-split: two columns 1.46fr : 0.87fr with a 22-unit gap (UiKit's split).</summary>
    internal const float BookShare = UiKit.BookShare, InfoShare = UiKit.InfoShare, Gap = UiKit.SplitGap;

    /// <summary>The split of a work area <paramref name="c"/> at <paramref name="s"/> pixels per unit (<see cref="UiKit.Split"/>).</summary>
    public static SystemSplit Of(PageRect c, float s)
    {
        var (x, y, book, h, infoX, infoW) = UiKit.SplitOf(c.X, c.Y, c.Width, c.Height, s);
        return new SystemSplit(new PageRect(x, y, book, h), new PageRect(infoX, y, infoW, h));
    }
}

/// <summary>The drawing pieces of the system pages, for one frame (<see cref="Begin"/>): the public <see cref="UiKit"/> (the
/// same pieces a mod's window draws with), started with the shell's scale and navigation state, in the shell's page
/// rectangles. Every piece forwards to the kit, so Kiln's pages and a mod's cannot drift apart.</summary>
internal sealed class SystemDraw
{
    /// <summary>The kit every piece draws with (the shell plays its pages' sounds itself: the kit's are off).</summary>
    public readonly UiKit Kit = new() { PlaysSounds = false };

    public UiDraw Ui => Kit.Draw;
    public ShellPageContext Ctx = null!;

    /// <summary>Pixels per UI unit (the shell's).</summary>
    public float S
    {
        get => Kit.Scale;
        set => Kit.Scale = value;
    }

    /// <summary>The tokens in effect when the frame began.</summary>
    public UiTokens T
    {
        get => Kit.Tokens;
        set => Kit.Tokens = value;
    }

    /// <summary>Starts a frame of a page: the tokens in effect now (the shell's fade included).</summary>
    public SystemDraw Begin(UiDraw ui, ShellPageContext ctx)
    {
        Ctx = ctx;
        Kit.BeginFor(ui, ctx.Scale, ctx.NavVisible);
        return this;
    }

    /// <summary><paramref name="units"/> in pixels.</summary>
    public float U(float units) => Kit.U(units);

    public Color C(UiToken token, float alpha = 1) => Kit.TokenColor(token, alpha);

    // ---- text ----

    /// <summary>Styled text at (x, y) screen pixels; <paramref name="size"/> in units (0: the style's); <paramref
    /// name="ink"/> another colour token than the style's.</summary>
    public void Text(float x, float y, string? text, GameTextStyle style, float size = 0, UiToken? ink = null, TextAlign align = TextAlign.Left) =>
        Kit.Text(x, y, text, style, size, ink, align);

    /// <summary>The override that draws <paramref name="style"/> in <paramref name="ink"/> under tokens <paramref name="t"/>
    /// (made once per tokens' revision). Render thread.</summary>
    internal static UiTokenOverride InkOf(UiTokens t, GameTextStyle style, UiToken ink) => UiKit.InkOf(t, style, ink);

    /// <summary>The size of styled text in pixels.</summary>
    public (float W, float H) Measure(string? text, GameTextStyle style, float size = 0) => Kit.Measure(text, style, size);

    /// <summary>The face's line: 1.2 em, what the game's Harmonique measures (MeasureStyledText's height) at every size.</summary>
    internal const float LineEm = UiKit.LineEm;

    /// <summary>The height a line of <paramref name="style"/> at <paramref name="size"/> units (0: the style's) takes in a stack of
    /// rows, in pixels: the face's line, not the measured text, so the rows keep the plates' rhythm with any font (the
    /// preview's stand-in faces measure 1.36 em and pushed every following row down).</summary>
    public float Line(GameTextStyle style, float size = 0) => Kit.LineHeight(style, size);

    /// <summary>Text cut with "…" to fit <paramref name="width"/> pixels.</summary>
    public string Fit(string text, GameTextStyle style, float size, float width) => Kit.Fit(text, style, size, width);

    /// <summary>A paragraph wrapped at <paramref name="width"/> pixels from (x, y); answers its height in pixels.
    /// <paramref name="maxLines"/> cuts it (the last line ends in "…").</summary>
    public float Paragraph(float x, float y, float width, string? text, GameTextStyle style, float size = 0, UiToken? ink = null,
        int maxLines = int.MaxValue, float lineGap = 1.3f) => Kit.Paragraph(x, y, width, text, style, size, ink, maxLines, lineGap);

    /// <summary>How many lines of a <see cref="Paragraph"/> in <paramref name="style"/> at <paramref name="size"/> units fit in
    /// <paramref name="height"/> pixels (0 when not one).</summary>
    public int LinesIn(float height, GameTextStyle style, float size = 0, float lineGap = 1.3f) => Kit.LinesIn(height, style, size, lineGap);

    /// <summary>The lines of a wrapped paragraph (cached per text, style and width).</summary>
    public string[] Wrap(string text, GameTextStyle style, float size, float width) => Kit.Wrap(text, style, size, width);

    /// <summary>A tip with <paramref name="text"/> whole over everything, at (x, y) (its top left; kept left of <paramref
    /// name="right"/>): a name a row had to cut, shown while the pointer is on it or it has the focus.</summary>
    public void Tip(float x, float y, string text, float right) => Kit.Tip(x, y, text, right);

    // ---- shapes and art ----

    public void Rect(float x0, float y0, float x1, float y1, Color c, float thickness = 0) => Kit.Rect(x0, y0, x1, y1, c, thickness);

    /// <summary>A hairline across (x0, x1) at y.</summary>
    public void Rule(float x0, float x1, float y, UiToken token = UiToken.Rule, float alpha = 1) => Kit.Rule(x0, x1, y, token, alpha);

    /// <summary>A white-mask icon of the game's UI art (its configuration's field path), tinted. False when it is not ready.</summary>
    public bool Icon(string path, float x, float y, float size, Color tint) => Kit.Icon(path, x, y, size, tint);

    /// <summary><see cref="Icon"/>, or Kiln's own emblem in its place (a diamond in a diamond, tinted) when this game build
    /// has no such art or it is not read yet: never a blank.</summary>
    public void IconOr(string path, float x, float y, float size, Color tint) => Kit.IconOr(path, x, y, size, tint);

    /// <summary>The design's small diamond (the game's art, or a square).</summary>
    public void Diamond(float cx, float cy, float size, Color fill) => Kit.Diamond(cx, cy, size, fill);

    // ---- placing widgets ----

    /// <summary>The cursor at (x, y) screen pixels in the current window or child region (its scroll included).</summary>
    public void At(float x, float y) => Kit.At(x, y);

    /// <summary>A state badge (kiln.ui.widgets) whose right edge is at <paramref name="right"/>, centred on <paramref
    /// name="cy"/>; answers its left edge.</summary>
    public float Badge(float right, float cy, string text, UiTone tone) => Kit.Badge(right, cy, text, tone);

    /// <summary>The width <see cref="Badge"/> gives a badge with <paramref name="text"/> (the kit's: its words at the player's
    /// text scale), to place one by its left edge.</summary>
    public float BadgeWidth(string text) => Kit.BadgeWidth(text);

    /// <summary>A thin scroll rail with the game's thumb at the right edge of a scrolled region (x is the rail's left).</summary>
    public void ScrollRail(float x, float y0, float y1, float scroll, float scrollMax) => Kit.ScrollRail(x, y0, y1, scroll, scrollMax);

    /// <summary>A clickable area (an ImGui selectable without its own drawing) over (x0, y0)-(x1, y1) screen pixels; the page
    /// draws it. Answers the click and its hover and focus.</summary>
    public (bool Clicked, UiItem Item) Hit(string id, float x0, float y0, float x1, float y1, bool focusNow = false, bool disabled = false) =>
        Kit.Hit(id, x0, y0, x1, y1, focusNow, disabled);

    /// <summary>The focus outline around a hand-drawn control, when keyboard or controller navigation shows.</summary>
    public void Focus(float x0, float y0, float x1, float y1) => Kit.Focus(x0, y0, x1, y1);

    // ---- the split's parts ----

    /// <summary>The book's head: the screen title in capitals and a counter on the right. Answers the head's bottom.</summary>
    public float Head(PageRect book, string title, string? counter, UiTone? counterTone = null) =>
        Kit.BookHead(new UiRect(book.X, book.Y, book.Width, book.Height), title, counter, counterTone);

    /// <summary>Units from the inspector's bottom edge to its foot's buttons' bottom: more than the framed panel's padding
    /// (32), or the panel (an ImGui child without NoScrollbar) scrolls by the difference: a scrollbar shows and the focus
    /// scrolls its items away from what the page draws at fixed places.</summary>
    internal const float InfoFoot = UiKit.InspectorFoot;

    /// <summary>Units between the inspector's paragraph and its first divider (style.css .info p's margin and the section
    /// head's).</summary>
    internal const float InfoSectionGap = UiKit.SectionGap;

    /// <summary>Where the inspector's foot buttons end (screen pixels).</summary>
    public float FootBottom(PageRect info) => Kit.InspectorFootBottom(new UiRect(info.X, info.Y, info.Width, info.Height));

    /// <summary>The inspector's motif (the section's icon over the rule) and its caption and heading; answers where the body
    /// starts.</summary>
    public float InfoTop(PageRect info, string icon, string caption, string heading) =>
        Kit.InspectorTop(new UiRect(info.X, info.Y, info.Width, info.Height), icon, caption, heading);

    /// <summary><see cref="InfoTop(PageRect, string, string, string)"/>, or without its motif (<paramref name="motif"/> false:
    /// the caption where the motif would be, and no caption either where it is null) for a foot that needs the room.</summary>
    public float InfoTop(PageRect info, string icon, string? caption, string heading, bool motif) => motif
        ? InfoTop(info, icon, caption ?? "", heading)
        : Kit.InspectorTopPlain(new UiRect(info.X, info.Y, info.Width, info.Height), caption, heading);

    /// <summary>Where <see cref="InfoTop(PageRect, string, string, string, bool)"/> would start the body, drawing nothing.</summary>
    public float InfoBodyTop(PageRect info, string? caption, string heading, bool motif) =>
        Kit.InspectorBodyTop(new UiRect(info.X, info.Y, info.Width, info.Height), caption, heading, motif);

    /// <summary>A caption with the diamond-tipped rule across (x0, x1) at y (style.css .divider), and a trailing note; answers
    /// the bottom.</summary>
    public float Divider(float x0, float x1, float y, string caption, string? trailing = null) => Kit.Divider(x0, x1, y, caption, trailing);

    /// <summary>A key on the left and a value on the right over a hairline (style.css .pair, 42 units); answers the bottom.</summary>
    public float Pair(float x0, float x1, float y, string key, string value, UiToken valueInk = UiToken.Ink, float height = 42) =>
        Kit.Pair(x0, x1, y, key, value, valueInk, height);
}

/// <summary>Word wrapping and cutting by a measure (pure: the tests give a measure of their own).</summary>
internal static class TextFit
{
    /// <summary>The lines of <paramref name="text"/> no wider than <paramref name="width"/> (a word wider than that alone on
    /// its line, cut; Japanese and Chinese at <see cref="LineBreaks"/>); new lines in the text are kept.</summary>
    public static string[] Wrap(string text, float width, Func<string, float> measure)
    {
        var lines = new List<string>();
        foreach (var para in text.Replace("\r", "").Split('\n'))
        {
            var words = para.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                lines.Add("");
                continue;
            }
            var line = "";
            foreach (var each in words)
                for (string? rest = each; rest is not null;)
                {
                    var word = rest;
                    rest = LineBreaks.Flow(lines, ref line, ref word, width, measure);
                    var next = line.Length == 0 ? word : line + " " + word;
                    if (line.Length > 0 && measure(next) > width)
                    {
                        lines.Add(line);
                        line = word;
                    }
                    else line = next;
                    if (measure(line) > width) line = Ellipsize(line, width, measure);
                    if (rest is null) continue;
                    lines.Add(line);
                    line = "";
                }
            lines.Add(line);
        }
        return [.. lines];
    }

    /// <summary>Text for a widget's label that carries words from elsewhere (a mod's name, a server's window title): its
    /// "##" broken up, as ImGui shows a label only up to its first "##" and takes what follows as the widget's id.</summary>
    public static string NoId(string text)
    {
        // "###" broken up once is "# ##"
        while (text.Contains("##", StringComparison.Ordinal)) text = text.Replace("##", "# #", StringComparison.Ordinal);
        return text;
    }

    /// <summary>The text size at which words <paramref name="wide"/> pixels wide at <paramref name="full"/> units fit
    /// <paramref name="room"/> pixels: a whole unit, never under <paramref name="least"/> (the caller cuts what is wider still). A
    /// translation longer than the English gets a little smaller before it is cut.</summary>
    public static float SizeFor(float wide, float room, float full, float least) =>
        !(room > 0) || wide <= room ? full : Math.Clamp(MathF.Floor(full * room / wide), Math.Min(least, full), full);

    /// <summary><paramref name="text"/>, or its start and "…" when it is wider than <paramref name="width"/>.</summary>
    public static string Ellipsize(string text, float width, Func<string, float> measure)
    {
        if (measure(text) <= width) return text;
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (measure(text[..mid].TrimEnd() + "…") <= width) lo = mid;
            else hi = mid - 1;
        }
        // never split a surrogate pair
        if (lo > 0 && lo < text.Length && char.IsHighSurrogate(text[lo - 1])) lo--;
        return lo == 0 ? "…" : text[..lo].TrimEnd() + "…";
    }

    /// <summary>A code name in words: "maxStack" -> "Max stack", "build_radius" -> "Build radius", "game:wood_logs" -> "Wood
    /// logs", "kiln.devtools.status" -> "Status" (the last part). For records Kiln has no name of; the raw form stays behind
    /// the raw-ID view.</summary>
    public static string Humanize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        var s = code.Trim();
        var colon = s.LastIndexOf(':');
        if (colon >= 0 && colon < s.Length - 1) s = s[(colon + 1)..];
        var dot = s.LastIndexOf('.');
        if (dot >= 0 && dot < s.Length - 1) s = s[(dot + 1)..];
        var sb = new System.Text.StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch is '_' or '-' or '/')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            // a capital after a small letter or a digit starts a word ("maxStack", "tier2Cap"); a run of capitals stays ("UIScale" -> "UI scale")
            if (char.IsUpper(ch) && i > 0 && (char.IsLower(s[i - 1]) || char.IsDigit(s[i - 1]) ||
                                              (char.IsUpper(s[i - 1]) && i + 1 < s.Length && char.IsLower(s[i + 1]))))
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            sb.Append(ch);
        }
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            var acronym = w.Length > 1 && w.All(c => !char.IsLetter(c) || char.IsUpper(c));
            words[i] = i == 0 ? char.ToUpperInvariant(w[0]) + (acronym ? w[1..] : w[1..].ToLowerInvariant())
                              : acronym ? w : w.ToLowerInvariant();
        }
        return string.Join(' ', words);
    }
}
