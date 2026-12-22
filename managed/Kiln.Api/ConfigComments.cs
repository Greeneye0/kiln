// SPDX-License-Identifier: MIT
// The comments of a file Kiln writes again (Config.cs; permissions.json, Kiln.Permissions). Kiln makes its own text first, as
// if there were no others; Keep then puts an admin's comments from the text it replaces into it, each at the key it stood at.
// Only comments and blank lines go in, and a list the admin wrote comments into stays as written while it says the same.
// The result is used only when a JSON reader finds the very same keys and values in it as in Kiln's own text: whatever goes
// wrong here costs a comment, never a value and never the file.
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>One comment as written, with LF line ends.</summary>
/// <param name="Text">"// ..." or "/* ... */".</param>
/// <param name="Gap">The blanks before it on its line.</param>
/// <param name="BlankBefore">An empty line stands above it.</param>
internal readonly record struct ConfigComment(string Text, string Gap, bool BlankBefore)
{
    /// <summary>The words of a <c>//</c> comment as <see cref="ConfigSchema.CommentLines"/> gives them; null for a block
    /// comment, which Kiln never writes.</summary>
    public string? Line => !Text.StartsWith("//", StringComparison.Ordinal) ? null
        : Text.StartsWith("// ", StringComparison.Ordinal) ? Text[3..] : Text[2..];
}

/// <summary>A key of a JSONC text with the comments at it, and where its parts stand in the text.</summary>
internal sealed class ConfigCommentKey(string name)
{
    public string Name { get; } = name;
    /// <summary>Above the key (and between it and its value).</summary>
    public List<ConfigComment> Above { get; init; } = [];
    /// <summary>On the line its value ends on.</summary>
    public List<ConfigComment> After { get; } = [];
    /// <summary>All of those within its value (a list's or an object's).</summary>
    public List<ConfigComment> Inside { get; set; } = [];
    /// <summary>The comments of an object value by key; null for any other value.</summary>
    public ConfigCommentSection? Section { get; set; }
    /// <summary>The first comment above the key, or the key.</summary>
    public int Start { get; init; }
    public int KeyStart { get; init; }
    public (int Start, int End) Value { get; set; }
    /// <summary>Behind the value and the comma on its line.</summary>
    public int End { get; set; }
}

/// <summary>One { ... } object of a JSONC text.</summary>
internal sealed class ConfigCommentSection
{
    /// <summary>On the line of the opening brace.</summary>
    public List<ConfigComment> Open { get; init; } = [];
    public List<ConfigCommentKey> Keys { get; } = [];
    /// <summary>Below the last key, before the closing brace.</summary>
    public List<ConfigComment> End { get; set; } = [];
    public int OpenBrace { get; init; }
    public int CloseBrace { get; set; }
    /// <summary>Its first key stands on a line of its own.</summary>
    public bool Lines { get; init; }
}

/// <summary>A JSONC text Kiln's JSON reader has accepted as one object, taken apart by its comments.</summary>
internal sealed class ConfigCommentFile
{
    /// <summary>As deep as Kiln's JSON reader goes.</summary>
    private const int MaxDepth = 64;

    public string Text { get; }
    /// <summary>Above the opening brace.</summary>
    public List<ConfigComment> Head { get; }
    public ConfigCommentSection Root { get; }
    /// <summary>On the line of the closing brace.</summary>
    public List<ConfigComment> Close { get; }
    /// <summary>Below the closing brace.</summary>
    public List<ConfigComment> Foot { get; }

    private readonly List<Token> _tokens;
    private int _at;

    // Gap: where the blanks before it on its line start; Lines: line ends between it and the token before.
    private readonly record struct Token(int Start, int End, int Gap, int Lines);

    public ConfigCommentFile(string text)
    {
        Text = text;
        _tokens = Tokens(text);
        Head = Comments();
        if (Next != '{') throw new FormatException("the text is no { ... } object");
        Root = Object(1);
        Close = SameLine();
        Foot = Comments();
        if (_at < _tokens.Count) throw new FormatException("text after the closing brace");
    }

    private static List<Token> Tokens(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (true)
        {
            var gap = i;
            var lines = 0;
            for (; i < text.Length && text[i] is ' ' or '\t' or '\n' or '\r'; i++)
                if (text[i] == '\n' || text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n'))
                {
                    lines++;
                    gap = i + 1;
                }
            if (i >= text.Length) return tokens;
            var start = i;
            if (IsComment(i, '/'))
                while (i < text.Length && text[i] is not ('\n' or '\r')) i++;
            else if (IsComment(i, '*'))
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
            }
            else if (text[i] == '"')
            {
                for (i++; i < text.Length && text[i] != '"'; i++)
                    if (text[i] == '\\') i++;
                i = Math.Min(i + 1, text.Length);
            }
            else if (text[i] is '{' or '}' or '[' or ']' or ':' or ',') i++;
            else
                while (i < text.Length && text[i] is not (' ' or '\t' or '\n' or '\r' or ',' or ':' or '{' or '}' or '[' or ']' or '/')) i++;
            if (i == start) i++;
            tokens.Add(new Token(start, i, gap, lines));
        }

        bool IsComment(int at, char second) => text[at] == '/' && at + 1 < text.Length && text[at + 1] == second;
    }

    private char Next => _at < _tokens.Count ? Text[_tokens[_at].Start] : '\0';

    private Token Skip(char c)
    {
        if (Next != c) throw new FormatException($"no '{c}' where one belongs");
        return _tokens[_at++];
    }

    private ConfigComment Comment(Token t) => new(
        Text[t.Start..t.End].Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd(), Text[t.Gap..t.Start], t.Lines > 1);

    private List<ConfigComment> Comments()
    {
        var list = new List<ConfigComment>();
        while (Next == '/') list.Add(Comment(_tokens[_at++]));
        return list;
    }

    // The comments that end the line being read. Those with a key after them on that line stand at that key instead.
    private List<ConfigComment> SameLine()
    {
        var end = _at;
        while (end < _tokens.Count && _tokens[end].Lines == 0 && Text[_tokens[end].Start] == '/') end++;
        if (end < _tokens.Count && _tokens[end].Lines == 0 && Text[_tokens[end].Start] is not ('}' or ']' or ',')) return [];
        var list = new List<ConfigComment>();
        while (_at < end) list.Add(Comment(_tokens[_at++]));
        return list;
    }

    private ConfigCommentSection Object(int depth)
    {
        if (depth > MaxDepth) throw new FormatException($"objects nested deeper than {MaxDepth}");
        var open = Skip('{').Start;
        var section = new ConfigCommentSection { OpenBrace = open, Lines = _at < _tokens.Count && _tokens[_at].Lines > 0, Open = SameLine() };
        var above = new List<ConfigComment>();
        var start = open;
        while (true)
        {
            if (above.Count == 0 && _at < _tokens.Count) start = _tokens[_at].Start;
            above.AddRange(Comments());
            if (Next == '}')
            {
                section.End = above;
                section.CloseBrace = _tokens[_at++].Start;
                return section;
            }
            if (Next == ',')
            {
                _at++;
                continue;
            }
            var name = Skip('"');
            var key = new ConfigCommentKey(Name(Text[name.Start..name.End]))
            {
                Above = above, Start = start, KeyStart = name.Start,
            };
            above = [];
            key.Above.AddRange(Comments());
            Skip(':');
            key.Above.AddRange(Comments());
            Value(key, depth);
            key.After.AddRange(SameLine());
            if (Next == ',' && _tokens[_at].Lines == 0)
            {
                key.End = _tokens[_at++].End;
                key.After.AddRange(SameLine());
            }
            section.Keys.Add(key);
        }
    }

    private static string Name(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(json)!;
        }
        catch (JsonException)
        {
            return json;  // half a surrogate pair: no key of a mod's
        }
    }

    private void Value(ConfigCommentKey key, int depth)
    {
        if (_at >= _tokens.Count) throw new FormatException("a key without a value");
        var first = _at;
        if (Next == '{') key.Section = Object(depth + 1);
        else if (Next == '[')
        {
            var open = 0;
            do
            {
                if (_at >= _tokens.Count) throw new FormatException("a list without its end");
                open += Next is '[' or '{' ? 1 : Next is ']' or '}' ? -1 : 0;
                _at++;
            }
            while (open > 0);
        }
        else _at++;
        key.Value = (_tokens[first].Start, _tokens[_at - 1].End);
        key.End = key.Value.End;
        for (var i = first; i < _at; i++)
            if (Text[_tokens[i].Start] == '/') key.Inside.Add(Comment(_tokens[i]) with { BlankBefore = false });
    }
}

/// <summary>What Kiln writes in one file, and wrote there before: by key path, so only a key's own words are taken for Kiln's
/// there. Anything else is the admin's.</summary>
/// <param name="earlier">What earlier versions wrote (<see cref="Add"/>'s arguments); asked once, and only for a file with a
/// comment that is not one of today's.</param>
internal sealed class ConfigKilnLines(Func<IEnumerable<(string Path, string[] Block)>>? earlier)
{
    public const string Unknown = "Unknown key: not used by the mod, kept as written.";

    private readonly HashSet<string> _header = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _lines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string[]>> _blocks = new(StringComparer.Ordinal);  // by their first line
    private Func<IEnumerable<(string Path, string[] Block)>>? _earlier = earlier;

    /// <summary>Everything <paramref name="kiln"/>, a text all of whose comments are Kiln's, says.</summary>
    public void Add(ConfigCommentFile kiln)
    {
        foreach (var c in kiln.Head)
            if (c.Line is { Length: > 0 } line) _header.Add(line);
        Add(kiln.Root, "");
    }

    private void Add(ConfigCommentSection section, string path)
    {
        foreach (var key in section.Keys)
        {
            var at = Join(path, key.Name);
            Add(at, [.. key.Above.Select(c => c.Line).OfType<string>()]);
            if (key.Section is not null && !IsUnknown(key)) Add(key.Section, at);
        }
    }

    /// <summary><paramref name="block"/> is what Kiln writes (or wrote) above the key at <paramref name="path"/>.</summary>
    private void Add(string path, string[] block)
    {
        if (!_lines.TryGetValue(path, out var lines)) _lines[path] = lines = new HashSet<string>(StringComparer.Ordinal);
        // an empty line of a longer comment is Kiln's only within its block: an admin spaces comments with bare "//" lines
        foreach (var line in block)
            if (line.Length > 0) lines.Add(line);
        if (block.Length < 2) return;
        if (!_blocks.TryGetValue(block[0], out var blocks)) _blocks[block[0]] = blocks = [];
        blocks.Add(block);
    }

    public static string Join(string path, string key) => path.Length > 0 ? path + "." + key : key;

    /// <summary>A key the mod does not know: its value stands in Kiln's text as the admin wrote it, comments and all.</summary>
    public static bool IsUnknown(ConfigCommentKey key) => key.Above.Any(c => c.Line == Unknown);

    // the header names the config and the world: a file copied from another has another's
    private bool IsHeader(string line) => _header.Contains(line) || line.Contains(" config of mod \"", StringComparison.Ordinal) &&
        (line.EndsWith(", written by Kiln from the mod's schema.", StringComparison.Ordinal) ||
         line.EndsWith(", written by Kiln from the mod's schema. Every world has its own.", StringComparison.Ordinal));

    /// <summary>The admin's comments above the key at <paramref name="path"/>: those above Kiln's own words and those
    /// below them (all of them, where Kiln's are not there). <c>Gap</c>: an empty line stood between the first group and
    /// Kiln's.</summary>
    public (List<ConfigComment> Before, bool Gap, List<ConfigComment> After) Split(IReadOnlyList<ConfigComment> all, string path) =>
        Split(all, line => _lines.TryGetValue(path, out var own) && own.Contains(line));

    /// <summary><see cref="Split(IReadOnlyList{ConfigComment}, string)"/> for the lines above the file's opening brace. In a
    /// file without Kiln's header the admin's stay at the top.</summary>
    public (List<ConfigComment> Before, bool Gap, List<ConfigComment> After) SplitHeader(IReadOnlyList<ConfigComment> all) =>
        all.Any(c => c.Line is { } line && IsHeader(line)) ? Split(all, IsHeader) : (NoBlankAbove([.. all]), false, []);

    /// <summary>The admin's of the comments that stand at no key.</summary>
    public IEnumerable<ConfigComment> Admins(IReadOnlyList<ConfigComment> all)
    {
        var (kiln, _) = Mark(all, static _ => false);
        return all.Where((_, i) => !kiln[i]);
    }

    /// <summary>The admin's comments within the value of <paramref name="key"/>, which stands at <paramref name="path"/>.</summary>
    public IEnumerable<ConfigComment> Within(ConfigCommentKey key, string path) =>
        (key.Section is null ? key.Inside : Within(key.Section, path)).Select(c => c with { BlankBefore = false });

    private IEnumerable<ConfigComment> Within(ConfigCommentSection section, string path)
    {
        foreach (var c in section.Open) yield return c;
        foreach (var key in section.Keys)
            foreach (var c in All(key, Join(path, key.Name)))
                yield return c;
        foreach (var c in Admins(section.End)) yield return c;
    }

    /// <summary>The admin's comments above, within and behind <paramref name="key"/>, which stands at <paramref name="path"/>.</summary>
    public IEnumerable<ConfigComment> All(ConfigCommentKey key, string path)
    {
        var (before, _, after) = Split(key.Above, path);
        return before.Concat(after).Concat(Within(key, path)).Concat(key.After).Select(c => c with { BlankBefore = false });
    }

    /// <summary><paramref name="comments"/> without the empty line above the first.</summary>
    public static List<ConfigComment> NoBlankAbove(List<ConfigComment> comments)
    {
        if (comments.Count > 0) comments[0] = comments[0] with { BlankBefore = false };
        return comments;
    }

    private (List<ConfigComment> Before, bool Gap, List<ConfigComment> After) Split(IReadOnlyList<ConfigComment> all, Func<string, bool> own)
    {
        var (kiln, first) = Mark(all, own);
        var before = new List<ConfigComment>();
        var after = new List<ConfigComment>();
        for (var i = 0; i < all.Count; i++)
            if (!kiln[i])
                (i < first ? before : after).Add(all[i]);
        return (NoBlankAbove(before), before.Count > 0 && all[first].BlankBefore, first < 0 ? NoBlankAbove(after) : after);
    }

    // Which of the comments are Kiln's, and the first of those that is this place's own (-1: none).
    private (bool[] Kiln, int First) Mark(IReadOnlyList<ConfigComment> all, Func<string, bool> own)
    {
        var kiln = new bool[all.Count];
        if (all.Count == 0) return (kiln, -1);
        var lines = all.Select(c => c.Line).ToArray();
        var first = -1;
        Look();
        if (_earlier is { } ask && Array.IndexOf(kiln, false) >= 0)
        {
            _earlier = null;
            foreach (var (path, block) in ask()) Add(path, block);
            Look();
        }
        return (kiln, first);

        void Look()
        {
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i] is not { } line) continue;
                if (_blocks.TryGetValue(line, out var blocks))
                    foreach (var block in blocks)
                        if (i + block.Length <= lines.Length && lines.AsSpan(i, block.Length).SequenceEqual(block))
                            kiln.AsSpan(i, block.Length).Fill(true);
                if (line == Unknown) kiln[i] = true;
                if (!own(line)) continue;
                kiln[i] = true;
                if (first < 0 || i < first) first = i;
            }
        }
    }
}

/// <summary>Puts the admin's comments of the text a file holds into the text Kiln is about to write there.</summary>
internal static class ConfigComments
{
    /// <summary><paramref name="plain"/>, Kiln's own new text, with the admin's comments of <paramref name="source"/>, the text
    /// it replaces (null: none). Never throws: when a comment cannot be kept without touching a key or a value, the answer is
    /// <paramref name="plain"/> and <paramref name="problem"/> says why.</summary>
    /// <param name="earlier">What earlier versions wrote above a key path (<see cref="ConfigKilnLines"/>).</param>
    public static string Keep(string plain, string? source, Func<IEnumerable<(string Path, string[] Block)>>? earlier, out string? problem)
    {
        problem = null;
        if (source is null || source == plain) return plain;
        try
        {
            var text = Merge.Run(new ConfigCommentFile(plain), new ConfigCommentFile(source), new ConfigKilnLines(earlier));
            if (text == plain || SameJson(text, plain)) return text;
            problem = "a key or a value would change";
        }
        catch (Exception e)  // any: plain is good, and the file must be written
        {
            problem = $"{e.GetType().Name}: {e.Message}";
        }
        return plain;
    }

    /// <summary>Whether <paramref name="text"/> holds the key at <paramref name="path"/> once, with exactly the comment lines
    /// <paramref name="block"/> above it and no other comment at it, nor one right below it (Kiln leaves an empty line there).
    /// False for a text that cannot be taken apart.</summary>
    public static bool StandsWith(string text, string path, string[] block)
    {
        try
        {
            var section = new ConfigCommentFile(text).Root;
            ConfigCommentKey? key = null;
            var below = new List<ConfigComment>();
            foreach (var name in path.Split('.'))
            {
                if (section is null) return false;
                var here = section.Keys.Where(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (here.Count != 1) return false;
                key = here[0];
                var next = section.Keys.IndexOf(key) + 1;
                below = next < section.Keys.Count ? section.Keys[next].Above : section.End;
                section = key.Section;
            }
            return key is { After.Count: 0, Inside.Count: 0 } && (below.Count == 0 || below[0].BlankBefore) &&
                key.Above.Select(c => c.Line).SequenceEqual(block);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Whether Kiln's JSON reader takes <paramref name="text"/> for one { ... } object.</summary>
    public static bool Readable(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, ConfigSchema.ReadOptions);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Whether two JSONC texts hold the same keys and values in the same order.
    /// <exception cref="JsonException">one of them is no JSON</exception></summary>
    internal static bool SameJson(string a, string b)
    {
        var options = new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        var x = new Utf8JsonReader(Encoding.UTF8.GetBytes(a), options);
        var y = new Utf8JsonReader(Encoding.UTF8.GetBytes(b), options);
        while (x.Read())
        {
            if (!y.Read() || x.TokenType != y.TokenType) return false;
            if (x.ValueSpan.SequenceEqual(y.ValueSpan) && x.ValueIsEscaped == y.ValueIsEscaped) continue;
            var same = x.TokenType switch
            {
                JsonTokenType.PropertyName or JsonTokenType.String => x.GetString() == y.GetString(),
                // 1.50 and 1.5 (within what a decimal holds exactly)
                JsonTokenType.Number => x.ValueSpan.Length <= 28 && y.ValueSpan.Length <= 28 &&
                    x.TryGetDecimal(out var m) && y.TryGetDecimal(out var n) && m == n,
                _ => false,
            };
            if (!same) return false;
        }
        return !y.Read();
    }

    // Copies Kiln's text from front to back, with the comments put in on the way.
    private sealed class Merge(ConfigCommentFile now, ConfigCommentFile old, ConfigKilnLines kiln)
    {
        private readonly StringBuilder _sb = new(now.Text.Length + old.Text.Length);
        private int _done;

        public static string Run(ConfigCommentFile now, ConfigCommentFile old, ConfigKilnLines kiln)
        {
            kiln.Add(now);
            return new Merge(now, old, kiln).Run();
        }

        private string Run()
        {
            var (before, gap, after) = kiln.SplitHeader(old.Head);
            Lines("", before);
            if (gap && now.Head.Count > 0) _sb.Append('\n');
            if (after.Count > 0) Lines(Line(now.Root.OpenBrace), after);
            Section(now.Root, [old.Root], "");
            To(now.Root.CloseBrace + 1);
            Trail(old.Close);
            To(now.Text.Length);
            Lines("", old.Foot);
            return _sb.ToString();
        }

        // `was`: what the old text holds for this object: more than one where it gives the key twice.
        private void Section(ConfigCommentSection section, List<ConfigCommentSection> was, string path)
        {
            To(section.OpenBrace + 1);
            Trail(was[0].Open);
            var at = Match(section, was, out var gone);
            foreach (var key in section.Keys)
                if (at.TryGetValue(key, out var mine)) Key(key, mine, ConfigKilnLines.Join(path, key.Name));
            // a key the old text held and this one does not: its comments stay in the object
            var end = gone.SelectMany(k => kiln.All(k, ConfigKilnLines.Join(path, k.Name)))
                .Concat(was.Skip(1).SelectMany(s => s.Open)).Concat(was.SelectMany(s => kiln.Admins(s.End))).ToList();
            if (end.Count > 0) Lines(Line(section.CloseBrace) + "  ", end);
        }

        // `mine`: the key in the old text; more than one where it is given twice: the last value is the one read.
        private void Key(ConfigCommentKey key, List<ConfigCommentKey> mine, string path)
        {
            var last = mine[^1];
            var twice = mine.SkipLast(1).ToList();
            var above = twice.SelectMany(k => k.Above.Concat(k.After)).Concat(last.Above).ToList();
            var (before, gap, after) = kiln.Split(above, path);
            if (key.Above.Count == 0)
            {
                after = ConfigKilnLines.NoBlankAbove([.. before, .. after]);
                before = [];
            }
            string? written = null;
            var sections = new List<ConfigCommentSection>();
            if (ConfigKilnLines.IsUnknown(key))
            {
                // the value stands there as written, with the comments it had at the last read
                var there = key.Inside.Select(c => c.Text).ToHashSet(StringComparer.Ordinal);
                after.AddRange(mine.SelectMany(k => kiln.Within(k, path)).Where(c => !there.Contains(c.Text)));
            }
            else if (key.Section is { Lines: true })
            {
                sections.AddRange(mine.Where(k => k.Section is not null).Select(k => k.Section!));
                after.AddRange(mine.Where(k => k.Section is null).SelectMany(k => kiln.Within(k, path)));
            }
            else
            {
                // a value on one line: as the admin wrote it, comments and all, while it says the same; otherwise its
                // comments move above the key
                after.AddRange(twice.SelectMany(k => kiln.Within(k, path)));
                if (last.Inside.Count > 0)
                {
                    var text = old.Text[last.Value.Start..last.Value.End].Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                    if (SameJson(text, now.Text[key.Value.Start..key.Value.End])) written = text;
                    else after.AddRange(kiln.Within(last, path));
                }
            }
            if (before.Count > 0)
            {
                Lines(Line(key.Start), before);
                if (gap) _sb.Append('\n');
            }
            if (after.Count > 0) Lines(Line(key.KeyStart), after);
            if (sections.Count > 0) Section(key.Section!, sections, path);
            if (written is not null)
            {
                To(key.Value.Start);
                _sb.Append(written);
                _done = key.Value.End;
            }
            if (last.After.Count == 0) return;
            To(key.End);
            Trail(last.After);
        }

        // Which keys of the old text a key of the new one was: by its name, else (a mod's own keys) by its name in other case.
        private static Dictionary<ConfigCommentKey, List<ConfigCommentKey>> Match(ConfigCommentSection section, List<ConfigCommentSection> was,
            out List<ConfigCommentKey> gone)
        {
            var exact = new Dictionary<string, ConfigCommentKey>(StringComparer.Ordinal);
            var loose = new Dictionary<string, ConfigCommentKey>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in section.Keys)
            {
                exact.TryAdd(key.Name, key);
                loose.TryAdd(key.Name, key);
            }
            var found = new Dictionary<ConfigCommentKey, List<ConfigCommentKey>>();
            gone = [];
            foreach (var k in was.SelectMany(s => s.Keys))
            {
                if (!exact.TryGetValue(k.Name, out var key) && !loose.TryGetValue(k.Name, out key)) gone.Add(k);
                else if (found.TryGetValue(key, out var list)) list.Add(k);
                else found[key] = [k];
            }
            return found;
        }

        private void To(int at)
        {
            if (at < _done) throw new InvalidOperationException("a comment's place lies behind the one before it");
            _sb.Append(now.Text, _done, at - _done);
            _done = at;
        }

        // Goes to the start of the line `at` stands on; the blanks before it there.
        private string Line(int at)
        {
            var start = at;
            while (start > 0 && now.Text[start - 1] is ' ' or '\t') start--;
            if (start > 0 && now.Text[start - 1] != '\n') throw new InvalidOperationException("a comment's place is not on a line of its own");
            To(start);
            return now.Text[start..at];
        }

        private void Lines(string pad, List<ConfigComment> comments)
        {
            foreach (var c in comments)
            {
                if (c.BlankBefore) _sb.Append('\n');
                _sb.Append(pad).Append(c.Text).Append('\n');
            }
        }

        private void Trail(List<ConfigComment> comments)
        {
            foreach (var c in comments) _sb.Append(c.Gap.Length > 0 ? c.Gap : " ").Append(c.Text);
        }
    }
}
