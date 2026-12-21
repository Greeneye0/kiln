// SPDX-License-Identifier: MIT
// Rich chat text (GitHub issue 44 phase 2, docs/kiln/services/chat.md "Rich text"): an immutable tree of styled pieces
// that Kiln.Chat sends to Kiln clients as components (kiln:chatlines v1) and to every other client as its plain text.
using System.Globalization;
using System.Text;

namespace Kiln;

/// <summary>What a <see cref="ChatText"/> node shows. Since 0.2.0-dev.32.11.</summary>
public enum TextKind
{
    /// <summary>Its <see cref="ChatText.Content"/> as it is (and then its children).</summary>
    Text = 0,
    /// <summary>An item's name (<see cref="ChatText.Item"/>): <see cref="ChatText.Content"/> holds the name the server resolved.</summary>
    Item = 1,
    /// <summary>A player's name (<see cref="ChatText.Player"/>): <see cref="ChatText.Content"/> holds the name.</summary>
    Player = 3,
    /// <summary>A key binding's label (<see cref="ChatText.Key"/>), resolved by the reader's client: <see cref="ChatText.Content"/>
    /// holds the binding's id. Plain text shows its readable last segment, for example <c>[Commands]</c>.</summary>
    Key = 4,
    /// <summary>One of the game's small UI images by name (<see cref="ChatText.Image"/>). Clients that do not know the name
    /// leave it out; plain text has nothing for it.</summary>
    Image = 5,
}

/// <summary>A colour of rich chat text: inherit (the default), one of 16 named colours (the reader's client picks how
/// close it can draw it) or an exact RGB. Since 0.2.0-dev.32.11.</summary>
/// <remarks><see cref="Value"/> is the wire form: 0 = inherit, <c>0x01RRGGBB</c> = exact RGB, <c>0x02000000 | index</c> =
/// named colour 0-15 (black, dark blue, dark green, dark aqua, dark red, dark purple, gold, gray, dark gray, blue, green,
/// aqua, red, light purple, yellow, white: the order of <c>&amp;0</c>-<c>&amp;f</c>).</remarks>
public readonly record struct TextColor
{
    private const uint RgbTag = 0x01000000, NamedTag = 0x02000000;

    internal static readonly string[] Names =
    [
        "black", "dark_blue", "dark_green", "dark_aqua", "dark_red", "dark_purple", "gold", "gray",
        "dark_gray", "blue", "green", "aqua", "red", "light_purple", "yellow", "white",
    ];

    // the usual values of the 16 named colours (what a reader without a closer native colour draws)
    internal static readonly int[] NamedRgb =
    [
        0x000000, 0x0000AA, 0x00AA00, 0x00AAAA, 0xAA0000, 0xAA00AA, 0xFFAA00, 0xAAAAAA,
        0x555555, 0x5555FF, 0x55FF55, 0x55FFFF, 0xFF5555, 0xFF55FF, 0xFFFF55, 0xFFFFFF,
    ];

    /// <summary>A colour from its wire value (see the remarks of <see cref="TextColor"/>).</summary>
    /// <param name="value">0, <c>0x01RRGGBB</c> or <c>0x02000000 | 0..15</c>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is none of those.</exception>
    public TextColor(uint value)
    {
        if (!IsValid(value)) throw new ArgumentOutOfRangeException(nameof(value), $"0x{value:x8} is not a chat text colour");
        Value = value;
    }

    /// <summary>The wire value (see the remarks of <see cref="TextColor"/>).</summary>
    public uint Value { get; }

    internal static bool IsValid(uint value) => value == 0 || (value >> 24) == 1 || ((value >> 24) == 2 && (value & 0xFFFFFF) < 16);

    /// <summary>The parent's colour (the default).</summary>
    public static TextColor Inherit => default;
    /// <summary>Named colour 0 (<c>&amp;0</c>).</summary>
    public static TextColor Black => Named(0);
    /// <summary>Named colour 1 (<c>&amp;1</c>).</summary>
    public static TextColor DarkBlue => Named(1);
    /// <summary>Named colour 2 (<c>&amp;2</c>).</summary>
    public static TextColor DarkGreen => Named(2);
    /// <summary>Named colour 3 (<c>&amp;3</c>).</summary>
    public static TextColor DarkAqua => Named(3);
    /// <summary>Named colour 4 (<c>&amp;4</c>).</summary>
    public static TextColor DarkRed => Named(4);
    /// <summary>Named colour 5 (<c>&amp;5</c>).</summary>
    public static TextColor DarkPurple => Named(5);
    /// <summary>Named colour 6 (<c>&amp;6</c>).</summary>
    public static TextColor Gold => Named(6);
    /// <summary>Named colour 7 (<c>&amp;7</c>).</summary>
    public static TextColor Gray => Named(7);
    /// <summary>Named colour 8 (<c>&amp;8</c>).</summary>
    public static TextColor DarkGray => Named(8);
    /// <summary>Named colour 9 (<c>&amp;9</c>).</summary>
    public static TextColor Blue => Named(9);
    /// <summary>Named colour 10 (<c>&amp;a</c>).</summary>
    public static TextColor Green => Named(10);
    /// <summary>Named colour 11 (<c>&amp;b</c>).</summary>
    public static TextColor Aqua => Named(11);
    /// <summary>Named colour 12 (<c>&amp;c</c>).</summary>
    public static TextColor Red => Named(12);
    /// <summary>Named colour 13 (<c>&amp;d</c>).</summary>
    public static TextColor LightPurple => Named(13);
    /// <summary>Named colour 14 (<c>&amp;e</c>).</summary>
    public static TextColor Yellow => Named(14);
    /// <summary>Named colour 15 (<c>&amp;f</c>).</summary>
    public static TextColor White => Named(15);

    internal static TextColor Named(int index) => new(NamedTag | (uint)index);

    /// <summary>An exact colour.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A component is outside 0-255.</exception>
    public static TextColor FromRgb(int r, int g, int b)
    {
        if ((uint)r > 255 || (uint)g > 255 || (uint)b > 255)
            throw new ArgumentOutOfRangeException(nameof(r), $"({r}, {g}, {b}) is not an RGB colour (0-255 each)");
        return new TextColor(RgbTag | (uint)(r << 16 | g << 8 | b));
    }

    /// <summary>True for <see cref="Inherit"/>.</summary>
    public bool IsInherit => Value == 0;

    /// <summary>The colour as RGB (<c>0xRRGGBB</c>): the exact one, or a named colour's usual value; -1 for
    /// <see cref="Inherit"/>.</summary>
    public int Rgb => (Value >> 24) switch
    {
        1 => (int)(Value & 0xFFFFFF),
        2 => NamedRgb[Value & 0xF],
        _ => -1,
    };

    /// <summary>The colour's name as markup writes it: <c>"red"</c>, <c>"#ff8800"</c>, or <c>"inherit"</c>.</summary>
    public override string ToString() => (Value >> 24) switch
    {
        1 => "#" + (Value & 0xFFFFFF).ToString("x6", CultureInfo.InvariantCulture),
        2 => Names[Value & 0xF],
        _ => "inherit",
    };

    /// <summary>A named colour (<c>red</c>, <c>dark_blue</c>, <c>grey</c>) or <c>#rrggbb</c> / <c>#rgb</c>.</summary>
    internal static bool TryParse(string text, out TextColor color)
    {
        color = default;
        var s = text.Trim().ToLowerInvariant().Replace("grey", "gray");
        var i = Array.IndexOf(Names, s);
        if (i >= 0)
        {
            color = Named(i);
            return true;
        }
        if (s.Length is 7 or 4 && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit))
        {
            var hex = s.Length == 4 ? string.Concat(s.Skip(1).Select(c => new string(c, 2))) : s[1..];
            color = new TextColor(RgbTag | uint.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            return true;
        }
        return false;
    }
}

/// <summary>How a <see cref="ChatText"/> node looks. A style a node turns on applies to it and to its children; a child cannot
/// turn its parent's style off (start a new piece instead). Since 0.2.0-dev.32.11.</summary>
/// <param name="Color">Its colour; <see cref="TextColor.Inherit"/> takes the parent's.</param>
/// <param name="Bold">Bold.</param>
/// <param name="Italic">Italic.</param>
/// <param name="Underline">Underlined (shown in Kiln's chat log; the game's chat line has no underline).</param>
/// <param name="Strikethrough">Struck through (shown in Kiln's chat log; the game's chat line has none).</param>
public readonly record struct ChatTextStyle(TextColor Color, bool Bold, bool Italic, bool Underline, bool Strikethrough)
{
    internal byte Flags => (byte)((Bold ? 1 : 0) | (Italic ? 2 : 0) | (Underline ? 4 : 0) | (Strikethrough ? 8 : 0));

    internal static ChatTextStyle FromFlags(TextColor color, byte flags) =>
        new(color, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0, (flags & 8) != 0);
}

/// <summary>What clicking a piece of rich text does (<see cref="ChatText.OnClick"/>). Since 0.2.0-dev.32.11.</summary>
public enum ClickKind
{
    /// <summary>Runs the line as if the player typed it (a command: it starts with <see cref="Commands.Prefix"/>).</summary>
    Run = 0,
    /// <summary>Puts the text in the player's chat field, to edit and send.</summary>
    Suggest = 1,
    /// <summary>Copies the text to the player's clipboard.</summary>
    Copy = 2,
    /// <summary>Opens an https address, after the client's own Open/Copy/Cancel question showing the address.</summary>
    OpenUrl = 3,
    /// <summary>Runs a mod's code on the server (<see cref="ClickAction.Callback"/>). Since 0.2.0-dev.32.11.</summary>
    Callback = 4,
}

/// <summary>A click action of rich chat text. The player's client asks for nothing by itself: the player clicks, and a
/// <see cref="ClickKind.Run"/> line goes through the same checks as a typed one. Since 0.2.0-dev.32.11.</summary>
/// <remarks>Clicks need a Kiln client that has clickable chat lines; every other reader gets the plain text (and, with the
/// server setting <c>plainClickHints</c>, a run line's command in brackets).</remarks>
public sealed class ClickAction
{
    // wire kinds of kiln:chatlines v1: 0 run, 1 suggest, 2 copy, 3 url, 4 callback, 5 internal
    internal const byte WireCallback = 4, WireInternal = 5;

    internal ClickAction(byte wireKind, string value, ushort ttlSeconds = 0)
    {
        WireKind = wireKind;
        Value = value;
        TtlSeconds = ttlSeconds;
    }

    private ClickAction(Action<ChatClick> onClick, int uses, ushort ttlSeconds, ModContext? owner) : this(WireCallback, "", ttlSeconds)
    {
        OnClick = onClick;
        Uses = uses;
        Owner = owner;
    }

    internal byte WireKind { get; }
    internal ushort TtlSeconds { get; }

    /// <summary>A callback's code (null for every other kind, and for a callback read from the wire).</summary>
    internal Action<ChatClick>? OnClick { get; }

    /// <summary>A callback's clicks per reader (0 for every other kind).</summary>
    internal int Uses { get; }

    /// <summary>The mod that made the callback (null: Kiln, or code outside a mod).</summary>
    internal ModContext? Owner { get; }

    /// <summary>How long a callback stays clickable by default: 10 minutes.</summary>
    internal static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(10);

    /// <summary>What the click does. A kind this Kiln has no name for yet reads as its number.</summary>
    public ClickKind Kind => (ClickKind)WireKind;

    /// <summary>The line, text or address.</summary>
    public string Value { get; }

    /// <summary>Clicking runs <paramref name="line"/> as if the player typed it: a command line starting with
    /// <see cref="Commands.Prefix"/>, one line, at most 256 UTF-8 bytes. The server checks the player's permissions as for
    /// a typed line.</summary>
    /// <exception cref="ArgumentException">Not such a line.</exception>
    public static ClickAction Run(string line)
    {
        Check(line, TextLimits.RunBytes, nameof(line));
        if (Commands.Prefix.Length == 0 || !line.StartsWith(Commands.Prefix, StringComparison.Ordinal) || line.Length <= Commands.Prefix.Length)
            throw new ArgumentException($"a run line is a command line starting with '{Commands.Prefix}'", nameof(line));
        return new ClickAction(0, line);
    }

    /// <summary>Clicking puts <paramref name="text"/> in the player's chat field (at most 1024 UTF-8 bytes).</summary>
    /// <exception cref="ArgumentException">Empty, too long, or with control characters.</exception>
    public static ClickAction Suggest(string text) => new(1, Check(text, TextLimits.SuggestBytes, nameof(text)));

    /// <summary>Clicking copies <paramref name="text"/> to the player's clipboard (at most 4096 UTF-8 bytes).</summary>
    /// <exception cref="ArgumentException">Empty, too long, or with control characters.</exception>
    public static ClickAction Copy(string text) => new(2, Check(text, TextLimits.CopyBytes, nameof(text)));

    /// <summary>Clicking opens <paramref name="url"/>: an absolute <c>https</c> address of at most 2048 bytes. The client
    /// asks first (Open/Copy/Cancel, the address shown), and a player can turn links off.</summary>
    /// <exception cref="ArgumentException">Not an https address, or too long.</exception>
    public static ClickAction OpenUrl(string url)
    {
        Check(url, TextLimits.UrlBytes, nameof(url));
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(u.Host))
            throw new ArgumentException("a link is an absolute https:// address", nameof(url));
        return new ClickAction(3, url);
    }

    /// <summary>Clicking runs <paramref name="onClick"/> on the server, on the tick thread, in the calling mod's context, for
    /// the player who clicked (<see cref="ChatClick"/>). Each reader of the line may click it <paramref name="uses"/> times
    /// within <paramref name="ttl"/> (default 10 minutes); after that the button answers "This button has expired." A
    /// line sent to several players gives each of them their own uses. The callback is dropped when the mod unloads. Only
    /// readers whose Kiln client has clickable lines can click it; everyone else sees the text without it.
    /// Since 0.2.0-dev.32.11.</summary>
    /// <param name="onClick">What a click does. Exceptions go to the mod's log.</param>
    /// <param name="uses">Clicks per reader, 1-1000.</param>
    /// <param name="ttl">How long the line stays clickable, 1 second to 18 hours (65535 s); null: 10 minutes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="onClick"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="uses"/> or <paramref name="ttl"/> is out of range.</exception>
    /// <example><code>
    /// var claim = ClickAction.Callback(click =&gt; Rewards.Claim(click.Player.Entity));
    /// Chat.TellRich(player, ChatText.Of("[Claim your reward]").Color(TextColor.Gold).OnClick(claim));
    /// </code></example>
    public static ClickAction Callback(Action<ChatClick> onClick, int uses = 1, TimeSpan? ttl = null)
    {
        ArgumentNullException.ThrowIfNull(onClick);
        if (uses is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(uses), uses, "1 to 1000 clicks per reader");
        var span = ttl ?? DefaultTtl;
        if (span < TimeSpan.FromSeconds(1) || span.TotalSeconds > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(ttl), span, "1 second to 65535 seconds (18 hours)");
        // A late call of an unloaded mod gets an action that does nothing when clicked (and keeps nothing of the mod).
        if (!ModCalls.TryCaller("ClickAction.Callback", out var mod, onClick) || !ModCalls.Watch(mod))
            return new ClickAction(static _ => { }, uses, (ushort)Math.Ceiling(span.TotalSeconds), null);
        return new ClickAction(onClick, uses, (ushort)Math.Ceiling(span.TotalSeconds), mod);
    }

    /// <summary>A Kiln-only client action (wire kind 5): <c>"commands"</c> opens the Kiln menu on Commands.</summary>
    internal static ClickAction Internal(string value) => new(WireInternal, Check(value, 256, nameof(value)));

    internal static string Check(string? text, int maxBytes, string name)
    {
        if (string.IsNullOrEmpty(text)) throw new ArgumentException("empty", name);
        if (text.Any(char.IsControl)) throw new ArgumentException("control characters (line breaks, tabs) are not allowed", name);
        if (TextLimits.Utf8Length(text) is var n && (n < 0 || n > maxBytes))
            throw new ArgumentException(n < 0 ? "not valid Unicode" : $"{n} bytes; at most {maxBytes}", name);
        return text;
    }

    /// <summary><c>run: /help</c> and so on.</summary>
    public override string ToString() => $"{(WireKind <= WireCallback ? Kind.ToString().ToLowerInvariant() : WireKind.ToString(CultureInfo.InvariantCulture))}: {Value}";
}

/// <summary>Limits of one rich chat line (DESIGN 4.1 and the wire caps of kiln:chatlines v1).</summary>
internal static class TextLimits
{
    internal const int Depth = 8, Nodes = 256, TextBytes = 4096, Actions = 16, PieceBytes = 1024, HoverBytes = 512;
    internal const int RunBytes = 256, SuggestBytes = 1024, CopyBytes = 4096, UrlBytes = 2048, OwnerBytes = 64;
    private static readonly UTF8Encoding Strict = new(false, true);

    /// <summary>UTF-8 length, or -1 when the text is not valid Unicode (an unpaired surrogate).</summary>
    internal static int Utf8Length(string text)
    {
        try { return Strict.GetByteCount(text); }
        catch (EncoderFallbackException) { return -1; }
    }
}

/// <summary>
/// Rich chat text: an immutable tree of pieces, each with a style, an optional click action and hover text. Build it
/// with <see cref="Of"/>, <see cref="Parse"/> (a MiniMessage-like markup) or <see cref="Legacy"/> (<c>&amp;</c> codes),
/// and the builder methods, each of which returns a new <see cref="ChatText"/>; send it with
/// <see cref="Chat.TellRich(EntityId, ChatText)"/>, <see cref="Chat.BroadcastRich(ChatText)"/> or <see cref="CommandContext.ReplyRich(ChatText)"/>.
/// Since 0.2.0-dev.32.11.
/// </summary>
/// <remarks>
/// <para>One <see cref="ChatText"/> is one chat line: line breaks, tabs and other control characters become spaces.</para>
/// <para>Who sees what: a player whose Kiln client draws rich lines gets the pieces (colours, bold, italic, images, click
/// and hover); everybody else, vanilla clients and other loaders included, gets <see cref="Plain"/>, the line as it would
/// have been sent as a string.</para>
/// <para>Limits per line: depth 8, 256 pieces, 4096 UTF-8 bytes of text (1024 per piece), 16 click actions, hover text of
/// 512 bytes. A builder that would pass one throws <see cref="ArgumentException"/>; <see cref="TryParse"/> returns the error.</para>
/// <para>Any thread. ChatText a player typed is never parsed as markup by Kiln.</para>
/// </remarks>
public sealed class ChatText
{
    private static readonly IReadOnlyList<ChatText> NoChildren = Array.Empty<ChatText>();
    private readonly HashSet<ClickAction> _actions = [];

    private ChatText(TextKind kind, string content, ChatTextStyle style, ClickAction? click, ChatText? hover, IReadOnlyList<ChatText> children)
    {
        Kind = kind;
        Content = content;
        Style = style;
        Click = click;
        Hover = hover;
        Children = children.Count == 0 ? NoChildren : Array.AsReadOnly(children.ToArray());
        var depth = 0;
        Nodes = 1;
        TextBytes = TextLimits.Utf8Length(content);
        if (click is not null) _actions.Add(click);
        foreach (var c in children)
        {
            depth = Math.Max(depth, c.Depth);
            Nodes += c.Nodes;
            TextBytes += c.TextBytes;
            _actions.UnionWith(c._actions);
        }
        Actions = _actions.Count;  // the wire stores shared action objects once, not once per referring component
        Depth = depth + 1;
        if (Depth > TextLimits.Depth) throw new ArgumentException($"rich text is nested {Depth} deep; at most {TextLimits.Depth}");
        if (Nodes > TextLimits.Nodes) throw new ArgumentException($"rich text has {Nodes} pieces; at most {TextLimits.Nodes}");
        if (TextBytes > TextLimits.TextBytes) throw new ArgumentException($"rich text has {TextBytes} bytes of text; at most {TextLimits.TextBytes}");
        if (Actions > TextLimits.Actions) throw new ArgumentException($"rich text has {Actions} click actions; at most {TextLimits.Actions}");
    }

    internal int Depth { get; }
    internal int Nodes { get; }
    internal int TextBytes { get; }
    internal int Actions { get; }

    /// <summary>No text.</summary>
    public static ChatText Empty { get; } = new(TextKind.Text, "", default, null, null, NoChildren);

    /// <summary>What this node shows.</summary>
    public TextKind Kind { get; }

    /// <summary>This node's own text: the text (<see cref="TextKind.Text"/>), the resolved name (item, player), the binding
    /// id (key) or the image name. Its children follow it.</summary>
    public string Content { get; }

    /// <summary>The pieces after <see cref="Content"/>, which take this node's style, click and hover unless they set their own.</summary>
    public IReadOnlyList<ChatText> Children { get; }

    /// <summary>This node's style.</summary>
    public ChatTextStyle Style { get; }

    /// <summary>This node's click action, or null (a child without one takes its parent's).</summary>
    public ClickAction? Click { get; }

    /// <summary>The text shown when the pointer rests on this node, or null (a child without one takes its parent's).
    /// Readers show it as plain text.</summary>
    public ChatText? Hover { get; }

    /// <summary>The line as plain text, as every reader without rich chat sees it: the pieces' text in order, a key
    /// binding as a readable last-segment name in brackets (for example <c>[Commands]</c>), images left out.</summary>
    public string Plain
    {
        get
        {
            var sb = new StringBuilder();
            AppendPlain(sb);
            return sb.ToString();
        }
    }

    internal void AppendPlain(StringBuilder sb)
    {
        switch (Kind)
        {
            case TextKind.Key: sb.Append('[').Append(KeyFallback(Content)).Append(']'); break;
            case TextKind.Image: break;
            default: sb.Append(Content); break;
        }
        foreach (var c in Children) c.AppendPlain(sb);
    }

    // Same fallback as kiln.ui's key_fallback: the last dotted segment, ASCII title-cased, with word separators.
    internal static string KeyFallback(string id)
    {
        var tail = id.AsSpan(id.LastIndexOf('.') + 1);
        var text = new StringBuilder(tail.Length);
        var word = true;
        foreach (var c in tail)
        {
            if (c is '_' or '-' or ' ')
            {
                if (text.Length > 0 && text[^1] != ' ') text.Append(' ');
                word = true;
                continue;
            }
            text.Append(word && c is >= 'a' and <= 'z' ? (char)(c - 'a' + 'A') :
                !word && c is >= 'A' and <= 'Z' ? (char)(c - 'A' + 'a') : c);
            word = false;
        }
        if (text.Length > 0 && text[^1] == ' ') text.Length--;
        return text.Length == 0 ? "Key" : text.ToString();
    }

    /// <summary>A piece of text. Control characters become spaces.</summary>
    /// <exception cref="ArgumentException">More than 1024 UTF-8 bytes, or not valid Unicode.</exception>
    public static ChatText Of(string text) => Piece(TextKind.Text, text ?? "");

    internal static ChatText Piece(TextKind kind, string text)
    {
        var clean = Clean(text);
        var n = TextLimits.Utf8Length(clean);
        if (n < 0) throw new ArgumentException("not valid Unicode (an unpaired surrogate)", nameof(text));
        if (n > TextLimits.PieceBytes) throw new ArgumentException($"a piece of text is at most {TextLimits.PieceBytes} UTF-8 bytes, not {n}", nameof(text));
        return new ChatText(kind, clean, default, null, null, NoChildren);
    }

    private static string Clean(string text)
    {
        if (!text.Any(char.IsControl)) return text;
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (char.IsControl(chars[i])) chars[i] = ' ';
        return new string(chars);
    }

    /// <summary>Reads markup (a MiniMessage-like subset): colours <c>&lt;red&gt;</c>, <c>&lt;#ff8800&gt;</c>,
    /// <c>&lt;color:gold&gt;</c>; <c>&lt;b&gt;</c>, <c>&lt;i&gt;</c>, <c>&lt;u&gt;</c>, <c>&lt;s&gt;</c>; <c>&lt;reset&gt;</c>;
    /// <c>&lt;click:run|suggest|copy|url:'value'&gt;</c>; <c>&lt;hover:'text'&gt;</c>; inserts <c>&lt;item:ID&gt;</c>,
    /// <c>&lt;key:binding&gt;</c>, <c>&lt;img:name&gt;</c>. A tag ends at its closing tag (<c>&lt;/red&gt;</c>,
    /// <c>&lt;/color&gt;</c>, <c>&lt;/b&gt;</c>, <c>&lt;/click&gt;</c>), at <c>&lt;reset&gt;</c> or at the end.
    /// <c>\&lt;</c> is a literal <c>&lt;</c> and <c>\\</c> a backslash; a <c>&lt;</c> not followed by a tag name is text.</summary>
    /// <exception cref="FormatException">The markup is not valid; the message names the position.</exception>
    public static ChatText Parse(string markup) =>
        TryParse(markup, out var text, out var error) ? text : throw new FormatException(error);

    /// <summary>As <see cref="Parse"/>, without throwing.</summary>
    /// <param name="markup">The markup.</param>
    /// <param name="text">The text, or <see cref="Empty"/> when the markup is not valid.</param>
    /// <param name="error">Null, or what is wrong and at which position (0-based, in UTF-16 code units).</param>
    /// <returns>True when the markup is valid.</returns>
    public static bool TryParse(string markup, out ChatText text, out string? error) => TextMarkup.TryParse(markup ?? "", out text, out error);

    /// <summary>Reads <c>&amp;</c> codes: <c>&amp;0</c>-<c>&amp;9</c>, <c>&amp;a</c>-<c>&amp;f</c> (colours, which also
    /// end bold and the rest), <c>&amp;l</c> bold, <c>&amp;o</c> italic, <c>&amp;n</c> underline, <c>&amp;m</c> strikethrough,
    /// <c>&amp;r</c> reset; <c>&amp;&amp;</c> is a literal <c>&amp;</c>; any other <c>&amp;</c> is text.</summary>
    /// <exception cref="ArgumentException">The text passes a limit.</exception>
    public static ChatText Legacy(string codes) => TextMarkup.Legacy(codes ?? "");

    /// <summary>An item's name for players (its <c>DisplayName</c>: the game's text, Kiln's shipped name, the mod's name,
    /// else one made from its id). Never empty.</summary>
    public static ChatText Item(ItemId item)
    {
        var name = DisplayNames.Item(item.Value, null).Name;
        return Piece(TextKind.Item, string.IsNullOrEmpty(name) ? DisplayNames.NoItem : name);
    }

    /// <summary>A player's name: their name in game now, else "Player". Tick thread for a name in game.</summary>
    public static ChatText Player(PlayerRef player)
    {
        string? name = null;
        try
        {
            if (!player.Entity.Id.IsNone) name = Chat.FindPlayer(player.Entity.Id)?.Name;
            if (string.IsNullOrEmpty(name) && player.SteamId != 0 && Players.Available) name = Players.FindBySteamId(player.SteamId)?.Name;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            // no player service here: the fallback
        }
        return Piece(TextKind.Player, string.IsNullOrEmpty(name) ? "Player" : name);
    }

    /// <summary>A key binding's label as the reader's client has it bound (<c>kiln.commands</c>, a mod's binding id); plain
    /// text shows its last segment in title case and brackets (<c>kiln.commands</c> becomes <c>[Commands]</c>).</summary>
    /// <exception cref="ArgumentException">Not a binding id (letters, digits, <c>._-</c>, 1-64 characters).</exception>
    public static ChatText Key(string bindingId)
    {
        if (!IsName(bindingId, 64, extra: "._-")) throw new ArgumentException($"'{bindingId}' is not a key binding id", nameof(bindingId));
        return Piece(TextKind.Key, bindingId);
    }

    /// <summary>One of the game's small UI images by its markup name (<c>info_circle</c>, <c>warning_triangle</c>,
    /// <c>external_link</c>, <c>edit</c>, ...). A client that does not know the name leaves it out.</summary>
    /// <exception cref="ArgumentException">Not a name (lower-case letters, digits, <c>_</c>, 1-48 characters).</exception>
    public static ChatText Image(string legacyName)
    {
        if (!IsName(legacyName, 48, extra: "_") || legacyName.Any(char.IsUpper))
            throw new ArgumentException($"'{legacyName}' is not an image name", nameof(legacyName));
        return Piece(TextKind.Image, legacyName);
    }

    internal static bool IsName(string? s, int max, string extra) =>
        !string.IsNullOrEmpty(s) && s.Length <= max && s.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' || extra.Contains(c));

    /// <summary>This text followed by <paramref name="text"/> (which takes this node's style, click and hover unless it sets its own).</summary>
    /// <exception cref="ArgumentException">The result passes a limit.</exception>
    public ChatText Append(ChatText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new ChatText(Kind, Content, Style, Click, Hover, [.. Children, text]);
    }

    /// <summary>This text followed by a plain piece (<see cref="Of"/>).</summary>
    public ChatText Append(string text) => Append(Of(text));

    internal static ChatText Node(ChatTextStyle style, ClickAction? click, ChatText? hover, IReadOnlyList<ChatText> children) =>
        new(TextKind.Text, "", style, click, hover, children.Count == 0 ? NoChildren : children.ToArray());

    internal ChatText With(ChatTextStyle style) => new(Kind, Content, style, Click, Hover, Children);

    /// <summary>This text in <paramref name="color"/>.</summary>
    public ChatText Color(TextColor color) => With(Style with { Color = color });

    /// <summary>This text bold (or not).</summary>
    public ChatText Bold(bool on = true) => With(Style with { Bold = on });

    /// <summary>This text italic (or not).</summary>
    public ChatText Italic(bool on = true) => With(Style with { Italic = on });

    /// <summary>This text underlined (or not).</summary>
    public ChatText Underline(bool on = true) => With(Style with { Underline = on });

    /// <summary>This text struck through (or not).</summary>
    public ChatText Strikethrough(bool on = true) => With(Style with { Strikethrough = on });

    /// <summary>Clicking this text does <paramref name="action"/>.</summary>
    /// <exception cref="ArgumentException">The line would have more than 16 click actions.</exception>
    public ChatText OnClick(ClickAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return new ChatText(Kind, Content, Style, action, Hover, Children);
    }

    /// <summary>Resting the pointer on this text shows <paramref name="text"/> (as plain text, at most 512 UTF-8 bytes).</summary>
    /// <exception cref="ArgumentException">The hover text is longer than 512 bytes.</exception>
    public ChatText OnHover(ChatText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (TextLimits.Utf8Length(text.Plain) is var n && n > TextLimits.HoverBytes)
            throw new ArgumentException($"hover text is at most {TextLimits.HoverBytes} UTF-8 bytes, not {n}", nameof(text));
        return new ChatText(Kind, Content, Style, Click, text, Children);
    }

    /// <summary>The text as markup that <see cref="Parse"/> reads back to the same text.</summary>
    public string ToMarkup() => TextMarkup.Write(this);

    /// <summary><see cref="Plain"/>.</summary>
    public override string ToString() => Plain;
}
