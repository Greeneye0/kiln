// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;

namespace Kiln;

/// <summary>Line breaks inside a word. Japanese and Chinese put no spaces between their words: such a text goes to a new line
/// between any two characters, but no line starts with a closing mark, a comma or a small kana, and none ends with an opening
/// mark. Korean and every other language break at their spaces only. Pure: the caller measures.</summary>
internal static class LineBreaks
{
    // what may not start a line, and what may not end one
    private const string NotFirst = "、。，．・：；？！）］｝」』】〉》〕〗〙〟｠»”’…‥—―ー～〜％‰℃々〻ゝゞヽヾ゛゜" +
        "ぁぃぅぇぉっゃゅょゎゕゖァィゥェォッャュョヮヵヶ｡､･｣ｰ,.:;?!)]}%/\"'·";
    private const string NotLast = "（［｛「『【〈《〔〖〘〝｟«“‘｢￥＄([{$\"'";

    /// <summary>Puts as much of <paramref name="word"/> on the line as fits <paramref name="width"/>, closes the line and goes
    /// on, until what is left fits or has no place to break; <paramref name="line"/> and <paramref name="word"/> are then what
    /// is still to be placed. A word without such places (every Latin word) stays as it is.</summary>
    public static void Flow(ICollection<string> lines, ref string line, ref string word, float width, Func<string, float> measure)
    {
        if (!(width > 0)) return;
        var at = Places(word);
        if (at.Count == 0) return;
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
                if (line.Length == 0) break;  // the piece alone is too wide: the caller cuts or splits it, as a long word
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
    }

    /// <summary>The places in <paramref name="word"/> (indices of the character after the break) where a line may end.</summary>
    internal static List<int> Places(string word)
    {
        var at = new List<int>();
        Rune before = default;
        var i = 0;
        foreach (var c in word.EnumerateRunes())
        {
            if (i > 0 && (Wide(before) || Wide(c)) && !In(NotFirst, c) && !In(NotLast, before) && !Joins(c)) at.Add(i);
            before = c;
            i += c.Utf16SequenceLength;
        }
        return at;
    }

    private static bool In(string set, Rune c) => c.IsBmp && set.Contains((char)c.Value);

    // a mark drawn with the character before it
    private static bool Joins(Rune c) => Rune.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark
        or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format;

    // kana, ideographs and their full-width marks (no Hangul: Korean breaks at spaces)
    private static bool Wide(Rune c) => c.Value is >= 0x2E80 and <= 0x312F or >= 0x3190 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF
        or >= 0xFE30 and <= 0xFE4F or >= 0xFF00 and <= 0xFF9F or >= 0xFFE0 and <= 0xFFE6 or >= 0x20000 and <= 0x3FFFF;
}
