// SPDX-License-Identifier: MIT
// The comments of a config file Kiln writes again (Config.cs): an admin's stay with the key they stand at, Kiln's own (the
// header, an entry's description and default) are written anew. What is Kiln's is only what Kiln is known to write or to
// have written there; anything else is the admin's and stays.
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

    /// <summary>Writes <paramref name="comments"/> on lines of their own.</summary>
    public static void Write(StringBuilder sb, string pad, IEnumerable<ConfigComment> comments)
    {
        foreach (var c in comments)
        {
            if (c.BlankBefore) sb.Append('\n');
            sb.Append(pad).Append(c.Text).Append('\n');
        }
    }

    /// <summary>Writes <paramref name="comments"/> at the end of the line being written.</summary>
    public static void Trail(StringBuilder sb, IEnumerable<ConfigComment>? comments)
    {
        foreach (var c in comments ?? [])
            sb.Append(c.Gap.Length > 0 ? c.Gap : " ").Append(c.Text);
    }
}

/// <summary>A key of a config file with the comments at it.</summary>
internal sealed class ConfigCommentKey(string name)
{
    public string Name { get; } = name;
    /// <summary>Above the key (and between it and its value).</summary>
    public List<ConfigComment> Above { get; init; } = [];
    /// <summary>On the line its value ends on.</summary>
    public List<ConfigComment> After { get; set; } = [];
    /// <summary>Within its value (a list's or an object's).</summary>
    public List<ConfigComment> Inside { get; set; } = [];
    /// <summary>The value as written, when comments stand within it.</summary>
    public string? Value { get; set; }
    /// <summary>The comments of an object value by key; null for any other value.</summary>
    public ConfigCommentSection? Section { get; set; }
    public bool Taken { get; set; }
}

/// <summary>The comments of one { ... } object.</summary>
internal sealed class ConfigCommentSection
{
    /// <summary>On the line of the opening brace.</summary>
    public List<ConfigComment> Open { get; set; } = [];
    public List<ConfigCommentKey> Keys { get; } = [];
    /// <summary>Below the last key, before the closing brace.</summary>
    public List<ConfigComment> End { get; set; } = [];

    /// <summary>The comments at <paramref name="name"/> (all of them, where the file holds the key twice), each key given
    /// once; null when the file has no such key.</summary>
    public ConfigCommentKey? Take(string name, StringComparison compare)
    {
        var found = Keys.Where(k => !k.Taken && string.Equals(k.Name, name, compare)).ToList();
        foreach (var k in found) k.Taken = true;
        if (found.Count < 2) return found.FirstOrDefault();
        // the last value is the one read; a section given twice is read from both
        var last = found[^1];
        var earlier = found.SkipLast(1).SelectMany(k => k.Above.Concat(k.After).Concat(k.Section is null ? k.Inside : []));
        var sections = found.Where(k => k.Section is not null).Select(k => k.Section!).ToList();
        ConfigCommentSection? section = null;
        if (sections.Count > 0)
        {
            section = new ConfigCommentSection
            {
                Open = sections[0].Open, End = [.. sections.Skip(1).SelectMany(s => s.Open), .. sections.SelectMany(s => s.End)],
            };
            section.Keys.AddRange(sections.SelectMany(s => s.Keys));
        }
        return new ConfigCommentKey(last.Name)
        {
            Above = [.. earlier, .. last.Above], After = last.After, Inside = last.Inside, Value = last.Value, Section = section,
        };
    }
}

/// <summary>The comments of a whole config file.</summary>
internal sealed class ConfigCommentFile
{
    /// <summary>Above the opening brace.</summary>
    public List<ConfigComment> Head { get; private set; } = [];
    public ConfigCommentSection Root { get; private set; } = new();
    /// <summary>On the line of the closing brace.</summary>
    public List<ConfigComment> Close { get; private set; } = [];
    /// <summary>Below the closing brace.</summary>
    public List<ConfigComment> Foot { get; private set; } = [];

    /// <summary>The comments of <paramref name="text"/>, which Kiln's JSON reader has accepted as one object.</summary>
    public static ConfigCommentFile Parse(string text)
    {
        var p = new Parser(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'));
        var file = new ConfigCommentFile { Head = p.Comments() };
        if (!p.Skip('{')) return file;
        file.Root = p.Object();
        file.Close = p.SameLine();
        file.Foot = p.Comments();
        return file;
    }

    private readonly record struct Token(int Start, int End, int Lines, string Gap);

    private sealed class Parser
    {
        private readonly string _text;
        private readonly List<Token> _tokens = [];
        private int _at;

        public Parser(string text)
        {
            _text = text;
            var i = 0;
            while (i < text.Length)
            {
                var space = i;
                var lines = 0;
                while (i < text.Length && text[i] is ' ' or '\t' or '\n')
                    if (text[i++] == '\n')
                    {
                        lines++;
                        space = i;
                    }
                if (i >= text.Length) break;
                var start = i;
                if (IsComment(i, '/'))
                    while (i < text.Length && text[i] != '\n') i++;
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
                    while (i < text.Length && text[i] is not (' ' or '\t' or '\n' or ',' or ':' or '{' or '}' or '[' or ']' or '/')) i++;
                if (i == start) i++;
                _tokens.Add(new Token(start, i, lines, text[space..start]));
            }
        }

        private bool IsComment(int i, char second) => _text[i] == '/' && i + 1 < _text.Length && _text[i + 1] == second;

        private bool Done => _at >= _tokens.Count;
        private char Next => Done ? '\0' : _text[_tokens[_at].Start];
        private bool AtComment => Next == '/';

        public bool Skip(char c)
        {
            if (Next != c) return false;
            _at++;
            return true;
        }

        private ConfigComment Comment()
        {
            var t = _tokens[_at++];
            return new ConfigComment(_text[t.Start..t.End].TrimEnd(), t.Gap, t.Lines > 1);
        }

        public List<ConfigComment> Comments()
        {
            var list = new List<ConfigComment>();
            while (AtComment) list.Add(Comment());
            return list;
        }

        // The comments that end the line being read. Those with a key after them on that line stand at that key instead.
        public List<ConfigComment> SameLine()
        {
            var end = _at;
            while (end < _tokens.Count && _tokens[end].Lines == 0 && _text[_tokens[end].Start] == '/') end++;
            if (end < _tokens.Count && _tokens[end].Lines == 0 && _text[_tokens[end].Start] is not ('}' or ']' or ',')) return [];
            var list = new List<ConfigComment>();
            while (_at < end) list.Add(Comment());
            return list;
        }

        // after the '{'
        public ConfigCommentSection Object()
        {
            var section = new ConfigCommentSection { Open = SameLine() };
            var above = new List<ConfigComment>();
            while (true)
            {
                above.AddRange(Comments());
                if (Done || Skip('}')) break;
                if (Skip(',')) continue;
                var t = _tokens[_at++];
                var key = new ConfigCommentKey(JsonSerializer.Deserialize<string>(_text[t.Start..t.End]) ?? "") { Above = above };
                above = [];
                key.Above.AddRange(Comments());
                Skip(':');
                key.Above.AddRange(Comments());
                Value(key);
                key.After = SameLine();
                if (Next == ',')
                {
                    var onTheValuesLine = _tokens[_at].Lines == 0;
                    _at++;
                    if (onTheValuesLine) key.After.AddRange(SameLine());
                }
                section.Keys.Add(key);
            }
            section.End = above;
            return section;
        }

        private void Value(ConfigCommentKey key)
        {
            if (Done) return;
            var first = _at;
            if (Skip('{')) key.Section = Object();
            else if (Skip('['))
            {
                for (var depth = 1; depth > 0 && !Done; _at++)
                    depth += Next is '[' or '{' ? 1 : Next is ']' or '}' ? -1 : 0;
            }
            else _at++;
            key.Inside = _tokens.Skip(first).Take(_at - first).Where(t => _text[t.Start] == '/')
                .Select(t => new ConfigComment(_text[t.Start..t.End].TrimEnd(), t.Gap, false)).ToList();
            if (key.Inside.Count > 0) key.Value = _text[_tokens[first].Start.._tokens[_at - 1].End];
        }
    }
}

/// <summary>What Kiln writes in one config's file, and wrote there before: by key path, so only a key's own words are taken
/// for Kiln's there.</summary>
/// <param name="previous">Adds what an earlier schema wrote; asked once, and only when a comment is not the current one's.</param>
internal sealed class ConfigKilnLines(Action<ConfigKilnLines> previous)
{
    public const string Unknown = "Unknown key: not used by the mod, kept as written.";
    public const string Edit1 = "Edit and save while the server runs: Kiln reloads it. Entries marked \"Requires a restart\" apply after the";
    public const string Edit2 = "mod reloads. Values outside a range are clamped; keys the mod does not know are kept.";

    private readonly Dictionary<string, HashSet<string>> _lines = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string[]> _blocks = [];
    private Action<ConfigKilnLines>? _previous = previous;

    /// <summary><paramref name="block"/> is what Kiln writes (or wrote) above the key at <paramref name="path"/>.</summary>
    public void Add(string path, params string[] block)
    {
        if (!_lines.TryGetValue(path, out var lines)) _lines[path] = lines = new HashSet<string>(StringComparer.Ordinal);
        // an empty line of a longer comment is Kiln's only within its block: an admin spaces comments with bare "//" lines
        foreach (var line in block)
            if (line.Length > 0) lines.Add(line);
        if (block.Length > 1) _blocks.Add(block);
    }

    private static bool IsHeader(string line) =>
        line is Edit1 or Edit2 || line.Contains(" config of mod \"", StringComparison.Ordinal) &&
        (line.EndsWith(", written by Kiln from the mod's schema.", StringComparison.Ordinal) ||
         line.EndsWith(", written by Kiln from the mod's schema. Every world has its own.", StringComparison.Ordinal));

    /// <summary>The admin's comments above the key at <paramref name="path"/>: those above Kiln's own words and those
    /// below them (all of them, where Kiln's are not there). <c>Gap</c>: an empty line stood between the first group and
    /// Kiln's.</summary>
    public (List<ConfigComment> Before, bool Gap, List<ConfigComment> After) Split(IReadOnlyList<ConfigComment> all, string path) =>
        Split(all, Owns(path));

    /// <summary><see cref="Split(IReadOnlyList{ConfigComment}, string)"/> for the lines above the file's opening brace. In a
    /// file without Kiln's header the admin's stay at the top.</summary>
    public (List<ConfigComment> Before, bool Gap, List<ConfigComment> After) SplitHeader(IReadOnlyList<ConfigComment> all) =>
        all.Any(c => c.Line is { } line && IsHeader(line)) ? Split(all, IsHeader) : ([.. all], false, []);

    /// <summary><paramref name="all"/> without Kiln's words: the admin's comments where no key follows.</summary>
    public IEnumerable<ConfigComment> Admins(IReadOnlyList<ConfigComment> all)
    {
        var (kiln, _) = Mark(all, static _ => false);
        return all.Where((_, i) => !kiln[i]);
    }

    private Func<string, bool> Owns(string path) => line => _lines.TryGetValue(path, out var own) && own.Contains(line);

    private (List<ConfigComment> Before, bool Gap, List<ConfigComment> After) Split(IReadOnlyList<ConfigComment> all, Func<string, bool> own)
    {
        var (kiln, first) = Mark(all, own);
        var before = new List<ConfigComment>();
        var after = new List<ConfigComment>();
        for (var i = 0; i < all.Count; i++)
            if (!kiln[i])
                (i < first ? before : after).Add(all[i]);
        if (before.Count > 0) before[0] = before[0] with { BlankBefore = false };
        if (first < 0 && after.Count > 0) after[0] = after[0] with { BlankBefore = false };
        return (before, before.Count > 0 && all[first].BlankBefore, after);
    }

    // Which of the comments are Kiln's, and the first of those that is this place's own (-1: none).
    private (bool[] Kiln, int First) Mark(IReadOnlyList<ConfigComment> all, Func<string, bool> own)
    {
        var lines = all.Select(c => c.Line).ToArray();
        var kiln = new bool[lines.Length];
        var first = -1;
        Look();
        if (_previous is { } add && Array.IndexOf(kiln, false) >= 0)
        {
            _previous = null;
            add(this);
            Look();
        }
        return (kiln, first);

        void Look()
        {
            foreach (var block in _blocks)
                for (var i = 0; i + block.Length <= lines.Length; i++)
                    if (lines.AsSpan(i, block.Length).SequenceEqual(block))
                        kiln.AsSpan(i, block.Length).Fill(true);
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                if (lines[i] is not { } line) continue;
                if (line == Unknown) kiln[i] = true;
                if (!own(line)) continue;
                kiln[i] = true;
                if (first < 0 || i < first) first = i;
            }
        }
    }
}
