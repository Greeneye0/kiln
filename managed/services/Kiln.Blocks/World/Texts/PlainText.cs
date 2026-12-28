// SPDX-License-Identifier: MIT
// What players type is untrusted. Everything a placed text holds went through here, on the server, whoever set it: plain letters of
// any language, no control or format characters (they could turn a neighbour's text around or hide a word), at most so many
// letters and lines. The only markup are the few tags of TextMarks (Kiln.Ui), which change how letters look and never what they say;
// the letters they leave are counted, and the length of the whole text has its own limit.
using System.Globalization;
using System.Text;

namespace Kiln;

internal static class PlainText
{
    /// <summary>The most a text holds, tags included: it goes to a player in one message.</summary>
    internal const int Longest = 16000;
    private const int MostMarks = 8;

    /// <summary>How long a text with <paramref name="letters"/> letters can be with its tags: room for a colour on each few words.</summary>
    internal static int WithTags(int letters) => Math.Max(letters, Math.Min(Longest, letters * 8 + 256));

    /// <summary>What is kept of a text whose place may be formatted (<paramref name="marks"/>): tags do not count as letters.</summary>
    internal static string Of(string? text, int letters, int lines, bool marks)
    {
        if (!marks) return Of(text, letters, lines);
        var kept = Of(text, WithTags(letters), lines);
        if (!kept.Contains('[')) return Of(kept, letters, lines);
        // One round is enough but for letters that become a tag when a tag between them went: then there are fewer, never more.
        for (var most = letters; ; kept = Of(kept, WithTags(letters), lines))
        {
            var read = TextMarks.Read(kept);
            var seen = Seen(read.Letters);
            if (seen.Count == 0) return "";
            if (seen.Count == read.Letters.Length && seen.Count <= most) return kept;
            most = Math.Min(most, seen.Count);
            while (most > 0 && seen[most - 1].Rune is ' ' or '\n') most--;
            if (most == 0) return "";
            seen.RemoveRange(most, seen.Count - most);
            kept = TextMarks.Write(seen, read.Aligns);
            // written anew it can be longer than it was typed (crossed tags, or an own pair for each line)
            if (Letters(kept) > WithTags(letters)) most = most * 3 / 4;
        }
    }

    // The letters without the marks that a tag hid from the count of marks on one letter, and without space at the end.
    private static List<TextLetter> Seen(TextLetter[] letters)
    {
        var seen = new List<TextLetter>(letters.Length);
        var marks = -1;
        foreach (var l in letters)
        {
            if (Rune.GetUnicodeCategory(new Rune(l.Rune)) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                if (marks is < 0 or >= MostMarks) continue;
                marks++;
            }
            else marks = l.Rune is ' ' or '\n' ? -1 : 0;
            seen.Add(l);
        }
        while (seen.Count > 0 && seen[^1].Rune is ' ' or '\n') seen.RemoveAt(seen.Count - 1);
        return seen;
    }

    /// <summary>What is kept of <paramref name="text"/>: at most <paramref name="letters"/> letters (code points) in at most
    /// <paramref name="lines"/> lines. A further line break becomes a space. Empty when nothing is left.</summary>
    internal static string Of(string? text, int letters, int lines)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // a letter of the limit is at most a handful of UTF-16 units before composing: a huge text costs no more than its limit
        var most = Math.Min(text.Length, checked(letters * 8 + 64));
        var plain = Composed(text.AsSpan(0, most));
        var made = new StringBuilder(Math.Min(plain.Length, letters * 2));
        int count = 0, breaks = 0;
        var space = false;  // a space is written with the letter after it: none at a line's end
        var start = true;   // at a line's start
        var pendingBreaks = 0;
        foreach (var rune in plain.EnumerateRunes())
        {
            if (rune.Value is '\n')
            {
                if (made.Length > 0) pendingBreaks++;
                space = false;
                start = true;
                continue;
            }
            if (rune.Value == '\t' || Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator)
            {
                space = !start;
                continue;
            }
            if (!Letter(rune)) continue;
            if (pendingBreaks > 0)
            {
                // empty lines between two words stay as far as there are lines for them
                var take = Math.Min(pendingBreaks, lines - 1 - breaks);
                pendingBreaks = 0;
                if (take == 0) space = true;
                else
                {
                    if (count + take >= letters) break;
                    made.Append('\n', take);
                    breaks += take;
                    count += take;
                }
            }
            if (space)
            {
                if (count + 2 > letters) break;
                made.Append(' ');
                count++;
                space = false;
            }
            if (count >= letters) break;
            made.Append(rune.ToString());
            count++;
            start = false;
        }
        return made.ToString();
    }

    /// <summary>Its letters, as the limit counts them.</summary>
    internal static int Letters(string text)
    {
        var n = 0;
        foreach (var _ in text.EnumerateRunes()) n++;
        return n;
    }

    private static string Composed(ReadOnlySpan<char> text)
    {
        // Bound combining runs before normalization (which may reorder an entire run). Leave room for
        // vowel signs and accents together. No mark starts a word or attaches to an invisible control.
        var clean = new StringBuilder(text.Length);
        var marks = -1;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is '\n' or '\t' or 0x0b or 0x0c or 0x85 or 0x2028 or 0x2029)
            {
                clean.Append(rune.Value == '\t' ? ' ' : '\n');
                marks = -1;
                continue;
            }
            if (rune == Rune.ReplacementChar || !Letter(rune)) continue;
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                if (marks is < 0 or >= MostMarks) continue;
                marks++;
            }
            else marks = category == UnicodeCategory.SpaceSeparator ? -1 : 0;
            clean.Append(rune.ToString());
        }
        return clean.ToString().Normalize(NormalizationForm.FormC);
    }

    private static bool Letter(Rune rune) => (rune.Value & 0xfffe) != 0xfffe && Rune.GetUnicodeCategory(rune) is not
        (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or
         UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
}
