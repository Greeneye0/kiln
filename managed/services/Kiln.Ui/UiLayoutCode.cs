// SPDX-License-Identifier: MIT
// A UI layout as a short text a player can put into a chat message, and back (docs/kiln/ui.md "Your layouts").
//   KILNUI1:<base64, without the '=' at the end> of  [3 bytes: the start of the content's SHA-256] [the content, Brotli]
// The number is the format's version. The content is a list of names and whole numbers (Write below is its description).
// A code comes from anybody: what is read is bounded before and after unpacking, every count, name and number is checked, and
// the first thing that is not right makes the whole code unreadable. Nothing in it is ever a path, a type or a command.
using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Kiln;

/// <summary>Why a text is no layout.</summary>
internal enum UiLayoutCodeProblem
{
    None,
    /// <summary>There is no layout code in the text.</summary>
    NoCode,
    /// <summary>A newer Kiln made it.</summary>
    Newer,
    /// <summary>A part is missing or changed.</summary>
    Damaged,
    /// <summary>More than any layout holds.</summary>
    TooLarge,
}

internal static class UiLayoutCode
{
    internal const string Mark = "KILNUI";
    internal const int Version = 1;
    internal const string Prefix = "KILNUI1:";

    /// <summary>Far above a real layout (one entry is about 15 characters), so that no text can use up memory or time.</summary>
    internal const int MaxText = 256 * 1024, MaxCode = 128 * 1024, MaxContent = 256 * 1024, MaxEntries = 4000;

    private const int Sum = 3, Fraction = 8192, Steps = 4, MaxSize = 100_000, MaxFraction = 1 << 20;
    private const int MaxOffset = 1 << 24;

    // The pieces every game has, by their place in this list (frozen: a code from another Kiln means the same place). New ones
    // go to the end while there is room in the 24 bits, else into the list by name.
    internal static readonly HudPanelKey[] Known =
    [
        new("@kiln", "game-vitals"), new("@kiln", "game-buffs"), new("@kiln", "game-hotbar"), new("@kiln", "game-compass"),
        new("@kiln", "game-shroud"), new("@kiln", "game-quests"), new("@kiln", "game-oxygen"), new("@kiln", "game-loot"),
        new("@kiln", "game-boss"), new("@kiln", "game-chat"), new("@kiln", "game-notifications"), new("@kiln", "game-multitool"),
        new("@kiln", "game-stamina_ring"),
        new("@kiln", "hud-lines-TopLeft"), new("@kiln", "hud-lines-TopCenter"), new("@kiln", "hud-lines-TopRight"),
        new("@kiln", "hud-lines-MiddleLeft"), new("@kiln", "hud-lines-Center"), new("@kiln", "hud-lines-MiddleRight"),
        new("@kiln", "hud-lines-BottomLeft"), new("@kiln", "hud-lines-BottomCenter"), new("@kiln", "hud-lines-BottomRight"),
    ];

    private static readonly BarOrder[] Orders =
    [
        new(HudBar.Health, HudBar.Mana, HudBar.Stamina), new(HudBar.Health, HudBar.Stamina, HudBar.Mana),
        new(HudBar.Mana, HudBar.Health, HudBar.Stamina), new(HudBar.Mana, HudBar.Stamina, HudBar.Health),
        new(HudBar.Stamina, HudBar.Health, HudBar.Mana), new(HudBar.Stamina, HudBar.Mana, HudBar.Health),
    ];

    private static readonly UTF8Encoding Utf8 = new(false, true);

    // ---- writing ----

    /// <summary>The code of a layout; null when it holds more than a code can (<see cref="MaxEntries"/>).</summary>
    public static string? Write(UiLayoutData layout)
    {
        var content = Content(layout);
        if (content is null || content.Length > MaxContent) return null;
        var packed = new byte[Sum + BrotliEncoder.GetMaxCompressedLength(content.Length)];
        SHA256.HashData(content).AsSpan(0, Sum).CopyTo(packed);
        if (!BrotliEncoder.TryCompress(content, packed.AsSpan(Sum), out var written, quality: 11, window: 18)) return null;
        var code = Prefix + Convert.ToBase64String(packed, 0, Sum + written).TrimEnd('=');
        return code.Length <= MaxCode ? code : null;
    }

    internal static byte[]? Content(UiLayoutData l)
    {
        // a window at its mod's own place is only in what Undo keeps, never in a layout that is shared
        var windows = l.Windows.Where(w => w.Value is { } e && Good(e) && HudLayouts.ValidId(w.Key.Mod) && HudLayouts.ValidId(w.Key.Id))
            .Select(w => (w.Key, Entry: w.Value!.Value))
            .OrderBy(w => w.Key.Mod, StringComparer.Ordinal).ThenBy(w => w.Key.Window).ThenBy(w => w.Key.Id, StringComparer.Ordinal).ToArray();
        var pieces = l.Pieces.Where(p => Array.IndexOf(Known, p.Key) < 0 && HudLayouts.ValidId(p.Key.Mod) && HudLayouts.ValidId(p.Key.Id))
            .OrderBy(p => p.Key.Mod, StringComparer.Ordinal).ThenBy(p => p.Key.Id, StringComparer.Ordinal).ToArray();
        if (windows.Length + pieces.Length > MaxEntries) return null;
        var mods = windows.Select(w => w.Key.Mod).Concat(pieces.Select(p => p.Key.Mod)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        var o = new Output();
        // the names first, the numbers after them: like beside like packs smaller
        o.Text(UiLayoutData.CleanName(l.Name) ?? "Layout");
        o.Number((uint)(l.Width is > 0 and <= UiLayoutData.MaxWidth ? MathF.Round(l.Width) : 0));
        uint named = 0, placed = 0;
        for (var i = 0; i < Known.Length; i++)
        {
            if (!l.Pieces.TryGetValue(Known[i], out var p)) continue;
            named |= 1u << i;
            if (p is not null) placed |= 1u << i;
        }
        o.Bits24(named);
        o.Bits24(placed);
        o.Number((uint)mods.Length);
        foreach (var mod in mods)
        {
            o.Text(mod);
            var own = windows.Where(w => w.Key.Mod == mod).ToArray();
            foreach (var window in new[] { false, true })
            {
                var some = own.Where(w => w.Key.Window == window).ToArray();
                o.Number((uint)some.Length);
                foreach (var w in some) o.Text(w.Key.Id);
            }
            var hud = pieces.Where(p => p.Key.Mod == mod).ToArray();
            o.Number((uint)hud.Length);
            foreach (var p in hud) o.Text(p.Key.Id);
        }
        // the numbers, in the order of the names above: known pieces, windows, mods' panels, bars
        for (var i = 0; i < Known.Length; i++)
            if ((placed >> i & 1) != 0) Piece(o, l.Pieces[Known[i]]!.Value);
        foreach (var (_, e) in windows) Window(o, e);
        foreach (var (_, p) in pieces)
            if (p is { } piece) Piece(o, piece);
            else o.Byte(0x80);
        Bars(o, l.Bars);
        return o.Bytes();
    }

    private static bool Good(in UiPlacements.Entry e) =>
        float.IsFinite(e.X) && float.IsFinite(e.Y) && e.Width > 0 && e.Height > 0 && float.IsFinite(e.Width) && float.IsFinite(e.Height);

    private static int Whole(float v, float unit, int max) => float.IsFinite(v) ? (int)Math.Clamp(MathF.Round(v * unit), -max, max) : 0;

    private static void Window(Output o, in UiPlacements.Entry e)
    {
        o.Byte((byte)((e.Anchor is null ? 0 : 1) | (e.Fitted ? 2 : 0)));
        o.Signed(Whole(e.X, Fraction, MaxFraction));
        o.Signed(Whole(e.Y, Fraction, MaxFraction));
        o.Number((uint)Math.Clamp(MathF.Round(e.Width), 1, MaxSize));
        o.Number((uint)Math.Clamp(MathF.Round(e.Height), 1, MaxSize));
        if (e.Anchor is not { } a) return;
        o.Byte((byte)Math.Clamp(MathF.Round(a.PivotX * 250), 0, 250));
        o.Byte((byte)Math.Clamp(MathF.Round(a.PivotY * 250), 0, 250));
        o.Signed(Whole(a.X, Fraction, MaxFraction));
        o.Signed(Whole(a.Y, Fraction, MaxFraction));
    }

    private static void Piece(Output o, LayoutPiece p)
    {
        var follow = Whole(p.Follow, 2, 2);
        var scale = Math.Clamp(Whole(p.Layout.Scale, 1000, MaxSize), 1, MaxSize);
        o.Byte((byte)((int)p.Layout.Anchor | (p.Layout.Hidden ? 0x10 : 0) | (scale != 1000 ? 0x20 : 0) | (follow != 0 ? 0x40 : 0)));
        o.Signed(Whole(p.Layout.OffsetX, Steps, MaxOffset));
        o.Signed(Whole(p.Layout.OffsetY, Steps, MaxOffset));
        if (scale != 1000) o.Number((uint)scale);
        if (follow != 0) o.Signed(follow);
    }

    private static void Bars(Output o, BarsPlace? bars)
    {
        if (bars is not { } b)
        {
            o.Byte(0);
            return;
        }
        var order = Array.IndexOf(Orders, b.Order);
        o.Byte((byte)(1 | (b.StatusUp ? 2 : 0) | Math.Max(order, 0) << 2));
        foreach (var bar in BarColors.Bars)
        {
            var p = b.Of(bar);
            var follow = Whole(p.Follow, 2, 2);
            o.Byte((byte)((p.Hidden ? 1 : 0) | (follow + 2) << 1));
            o.Signed(Whole(p.Dx, 1, (int)BarsOps.MoveMax));
            o.Signed(Whole(p.Dy, 1, (int)BarsOps.MoveMax));
        }
    }

    // ---- reading ----

    /// <summary>The layout of the first code in <paramref name="text"/> (other words around it do not matter), or why there is
    /// none. Never throws for what a text holds.</summary>
    public static UiLayoutData? Read(string? text, out UiLayoutCodeProblem problem)
    {
        problem = UiLayoutCodeProblem.NoCode;
        if (string.IsNullOrEmpty(text)) return null;
        var all = text.AsSpan(0, Math.Min(text.Length, MaxText));
        var from = 0;
        while (from < all.Length && all[from..].IndexOf(Mark, StringComparison.Ordinal) is var at && at >= 0)
        {
            var start = from + at + Mark.Length;
            var digits = start;
            while (digits < all.Length && char.IsAsciiDigit(all[digits])) digits++;
            from = digits;
            if (digits == start || digits >= all.Length || all[digits] != ':') continue;  // the word alone, in a sentence
            if (!int.TryParse(all[start..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version > Version)
            {
                problem = UiLayoutCodeProblem.Newer;
                return null;
            }
            if (version != Version) continue;
            var rest = all[(digits + 1)..];
            // up to the first character no code has; a chat may have broken a long one into lines, so then without the spaces
            var layout = Unpack(Letters(rest, spaces: false), out problem);
            if (layout is null && problem == UiLayoutCodeProblem.Damaged) layout = Unpack(Letters(rest, spaces: true), out problem);
            return layout;
        }
        return null;
    }

    private static char[] Letters(ReadOnlySpan<char> text, bool spaces)
    {
        var some = new List<char>(Math.Min(text.Length, 4096));
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '+' or '/') some.Add(c);
            else if (!spaces || !char.IsWhiteSpace(c)) break;
            if (some.Count > MaxCode) break;
        }
        return [.. some];
    }

    private static UiLayoutData? Unpack(char[] letters, out UiLayoutCodeProblem problem)
    {
        problem = UiLayoutCodeProblem.TooLarge;
        if (letters.Length > MaxCode) return null;
        problem = UiLayoutCodeProblem.Damaged;
        if (letters.Length % 4 == 1) return null;
        var full = new char[(letters.Length + 3) / 4 * 4];
        Array.Fill(full, '=');
        letters.CopyTo(full, 0);
        var packed = new byte[full.Length / 4 * 3];
        if (!Convert.TryFromBase64Chars(full, packed, out var size) || size <= Sum) return null;
        var buffer = ArrayPool<byte>.Shared.Rent(MaxContent);
        try
        {
            int read, written;
            OperationStatus status;
            using (var brotli = new BrotliDecoder())
                status = brotli.Decompress(packed.AsSpan(Sum, size - Sum), buffer.AsSpan(0, MaxContent), out read, out written);
            if (status == OperationStatus.DestinationTooSmall) problem = UiLayoutCodeProblem.TooLarge;
            if (status != OperationStatus.Done || read != size - Sum) return null;
            var content = buffer.AsSpan(0, written);
            if (!SHA256.HashData(content).AsSpan(0, Sum).SequenceEqual(packed.AsSpan(0, Sum))) return null;
            var layout = Parse(content);
            if (layout is not null) problem = UiLayoutCodeProblem.None;
            return layout;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>The layout of an unpacked content; null when one thing in it is not right.</summary>
    internal static UiLayoutData? Parse(ReadOnlySpan<byte> content)
    {
        var i = new Input(content);
        var name = UiLayoutData.CleanName(i.Text()) ?? "Layout";
        var width = i.Number((uint)UiLayoutData.MaxWidth);
        var named = i.Bits24();
        var placed = i.Bits24();
        var known = (1u << Known.Length) - 1;
        if ((named & ~known) != 0 || (placed & ~named) != 0) return null;
        var windowKeys = new List<(string Mod, bool Window, string Id)>();
        var pieceKeys = new List<HudPanelKey>();
        var mods = i.Number(MaxEntries);
        for (var m = 0; m < mods && !i.Bad; m++)
        {
            var mod = i.Id();
            foreach (var window in new[] { false, true })
            {
                var count = i.Number((uint)(MaxEntries - windowKeys.Count - pieceKeys.Count));
                for (var n = 0; n < count && !i.Bad; n++) windowKeys.Add((mod, window, i.Id()));
            }
            var hud = i.Number((uint)(MaxEntries - windowKeys.Count - pieceKeys.Count));
            for (var n = 0; n < hud && !i.Bad; n++) pieceKeys.Add(new(mod, i.Id()));
        }
        if (i.Bad) return null;
        var pieces = new Dictionary<HudPanelKey, LayoutPiece?>();
        for (var k = 0; k < Known.Length; k++)
            if ((named >> k & 1) != 0) pieces[Known[k]] = (placed >> k & 1) != 0 ? i.Piece(i.Byte()) : null;
        var windows = new Dictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?>();
        foreach (var key in windowKeys)
            if (!windows.TryAdd(key, i.Window())) return null;
        foreach (var key in pieceKeys)
        {
            var head = i.Byte();
            if (Array.IndexOf(Known, key) >= 0 || !pieces.TryAdd(key, head == 0x80 ? null : i.Piece(head))) return null;
        }
        var bars = i.Bars();
        if (i.Bad || !i.AtEnd) return null;
        return new UiLayoutData { Name = name, Width = width, Windows = windows, Pieces = pieces, Bars = bars };
    }

    private sealed class Output
    {
        private readonly List<byte> _bytes = [];
        public byte[] Bytes() => [.. _bytes];
        public void Byte(byte b) => _bytes.Add(b);
        public void Bits24(uint v)
        {
            for (var i = 0; i < 3; i++) Byte((byte)(v >> 8 * i));
        }
        public void Number(uint v)
        {
            for (; v >= 0x80; v >>= 7) Byte((byte)(v | 0x80));
            Byte((byte)v);
        }
        public void Signed(int v) => Number((uint)(v << 1 ^ v >> 31));
        public void Text(string s)
        {
            var b = Utf8.GetBytes(s);
            Number((uint)b.Length);
            _bytes.AddRange(b);
        }
    }

    // Reads on after a mistake with zeros (Bad says so): the caller asks once in a while and at the end.
    private ref struct Input(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _rest = bytes;
        public bool Bad;
        public readonly bool AtEnd => _rest.IsEmpty;

        private T Fail<T>(T value)
        {
            Bad = true;
            _rest = default;
            return value;
        }

        public byte Byte()
        {
            if (_rest.IsEmpty) return Fail((byte)0);
            var b = _rest[0];
            _rest = _rest[1..];
            return b;
        }

        public uint Bits24() => (uint)(Byte() | Byte() << 8 | Byte() << 16);

        public uint Number(uint max)
        {
            ulong v = 0;
            for (var shift = 0; shift < 35; shift += 7)
            {
                var b = Byte();
                v |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) return v <= max ? (uint)v : Fail(0u);
            }
            return Fail(0u);
        }

        private int Signed(int max)
        {
            var v = Number((uint)max * 2);
            return (int)(v >> 1) ^ -(int)(v & 1);
        }

        public string Text()
        {
            var length = (int)Number(1024);
            if (length > _rest.Length) return Fail("");
            try
            {
                var s = Utf8.GetString(_rest[..length]);
                _rest = _rest[length..];
                return s;
            }
            catch (DecoderFallbackException) { return Fail(""); }
        }

        public string Id()
        {
            var s = Text();
            return HudLayouts.ValidId(s) ? s : Fail("");
        }

        public UiPlacements.Entry Window()
        {
            var head = Byte();
            var x = Signed(MaxFraction) / (float)Fraction;
            var y = Signed(MaxFraction) / (float)Fraction;
            float w = Number(MaxSize), h = Number(MaxSize);
            if (head > 3 || w == 0 || h == 0) return Fail(default(UiPlacements.Entry));
            var e = new UiPlacements.Entry(x, y, w, h) { Fitted = (head & 2) != 0 };
            if ((head & 1) == 0) return e;
            int px = Byte(), py = Byte();
            if (px > 250 || py > 250) return Fail(e);
            return e with { Anchor = (Signed(MaxFraction) / (float)Fraction, Signed(MaxFraction) / (float)Fraction, px / 250f, py / 250f) };
        }

        public LayoutPiece Piece(byte head)
        {
            if ((head & 0x80) != 0 || (head & 0x0f) > 8) return Fail(default(LayoutPiece));
            var x = Signed(MaxOffset) / (float)Steps;
            var y = Signed(MaxOffset) / (float)Steps;
            var scale = (head & 0x20) != 0 ? Number(MaxSize) / 1000f : 1;
            var follow = (head & 0x40) != 0 ? Signed(2) / 2f : 0;
            if (!(scale > 0)) return Fail(default(LayoutPiece));
            return new(new HudPanelLayout((HudAnchor)(head & 0x0f), x, y, scale, (head & 0x10) != 0), follow);
        }

        public BarsPlace? Bars()
        {
            var head = Byte();
            if (head == 0) return null;
            if ((head & 1) == 0 || head >> 2 >= Orders.Length) return Fail<BarsPlace?>(null);
            var places = new BarPlace[3];
            for (var n = 0; n < 3; n++)
            {
                var b = Byte();
                if (b >> 1 > 4) return Fail<BarsPlace?>(null);
                float x = Signed((int)BarsOps.MoveMax), y = Signed((int)BarsOps.MoveMax);
                places[n] = new(x, y, (b & 1) != 0, ((b >> 1) - 2) / 2f);
            }
            return new BarsPlace(places[0], places[1], places[2], Orders[head >> 2], (head & 2) != 0);
        }
    }
}
