// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;

namespace Kiln;

/// <summary>Line breaks inside a word. Japanese and Chinese put no spaces between their words: such a text goes to a new line
/// between any two characters, but no line starts with a closing mark, a comma or a small kana, and none ends with an opening
/// mark. Korean and every other language break at their spaces only. Pure: the caller measures.</summary>
internal static class LineBreaks
{
    // what may not start a line, and what may not end one (the first set ends with the full-width space: it stays at a line's end)
    private const string NotFirst = "、。，．・：；？！‼⁇⁈⁉）］｝」』】〉》〕〗〙〟｠»”’…‥—―ー～〜％‰℃々〻ゝゞヽヾ゛゜" +
        "ぁぃぅぇぉっゃゅょゎゕゖァィゥェォッャュョヮヵヶ｡､･｣ｰｧｨｩｪｫｬｭｮｯﾞﾟ,.:;?!)]}%/\"'·\u3000";
    private const string NotLast = "（［｛「『【〈《〔〖〘〝｟«“‘｢￥＄([{$\"'";

    /// <summary>Puts as much of <paramref name="word"/> on the line as fits <paramref name="width"/>, closes the line and goes
    /// on, until what is left fits or has no place to break; <paramref name="line"/> and <paramref name="word"/> are then what
    /// is still to be placed. A word without such places (every Latin word) stays as it is.</summary>
    /// <returns>Null, or the rest of the word where a piece of it alone is wider than the line (a long Latin name in a Japanese
    /// text): <paramref name="word"/> is then that piece, for the caller to cut or split as any long word, and the rest starts a
    /// new line after it.</returns>
    public static string? Flow(ICollection<string> lines, ref string line, ref string word, float width, Func<string, float> measure)
    {
        // (most words have no such character: no list is made for them)
        if (!(width > 0) || !word.AsSpan().ContainsAnyInRange('\u2E80', '\uFFE6')) return null;
        var at = Places(word);
        if (at.Count == 0) return null;
        var from = 0;    // how much of the word is placed
        var first = 0;   // the first place after it
        while (true)
        {
            var head = line.Length == 0 ? "" : line + " ";
            if (measure(head + word[from..]) <= width) break;
            // the last place whose piece fits
            int lo = first - 1, hi = at.Count - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (measure(head + word[from..at[mid]]) <= width) lo = mid;
                else hi = mid - 1;
            }
            if (lo < first)
            {
                if (line.Length == 0)  // the piece alone is too wide
                {
                    if (first == at.Count) break;
                    var rest = word[at[first]..];
                    word = word[from..at[first]];
                    return rest;
                }
                lines.Add(line);
                line = "";
                continue;
            }
            lines.Add(head + word[from..at[lo]]);
            line = "";
            from = at[lo];
            first = lo + 1;
        }
        word = word[from..];
        return null;
    }

    /// <summary>The places in <paramref name="word"/> (indices of the character after the break) where a line may end.</summary>
    internal static List<int> Places(string word)
    {
        var at = new List<int>();
        Rune before = default;
        var i = 0;
        foreach (var c in word.EnumerateRunes())
        {
            if (i > 0 && (Wide(before) || Wide(c)) && !In(NotFirst, c) && !In(NotLast, before) && !Joins(c) && !Glue(before) && !Glue(c)) at.Add(i);
            before = c;
            i += c.Utf16SequenceLength;
        }
        return at;
    }

    private static bool In(string set, Rune c) => c.IsBmp && set.Contains((char)c.Value);

    // a mark drawn with the character before it
    private static bool Joins(Rune c) => Rune.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark
        or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format;

    // no line ends beside these: the no-break spaces and the joiners
    private static bool Glue(Rune c) => c.Value is 0x00A0 or 0x202F or 0x200D or 0x2060 or 0xFEFF;

    // kana, ideographs and their full-width marks (no Hangul: Korean breaks at spaces)
    private static bool Wide(Rune c) => c.Value is >= 0x2E80 and <= 0x312F or >= 0x3190 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF
        or >= 0xFE30 and <= 0xFE4F or >= 0xFF00 and <= 0xFF9F or >= 0xFFE0 and <= 0xFFE6 or >= 0x20000 and <= 0x3FFFF;
}
