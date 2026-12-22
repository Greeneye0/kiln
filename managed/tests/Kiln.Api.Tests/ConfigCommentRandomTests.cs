// SPDX-License-Identifier: MIT
// Random config files with comments in every place JSONC allows them, against an independent check: System.Text.Json reads the
// file Kiln writes and the one it writes from the same file without the comments, and both must hold the same keys and values
// in the same order. Every comment must be there once, and a second load must change nothing. A failure names its seed.
using System.Text;
using System.Text.Json;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class RandomConfig
{
    [Comment("A count.\nOver two lines.\n\nAnd one below a gap."), Range(1, 50)]
    public int Count { get; set; } = 3;
    public string Text { get; set; } = "Hi // there /* you */ \"all\"";
    public Difficulty Difficulty { get; set; } = Difficulty.Normal;
    [Range(1, 3600)]
    public TimeSpan Cooldown { get; set; } = TimeSpan.FromSeconds(30);
    [RequiresRestart]
    public double Rate { get; set; } = 1.5;
    [Comment("Names // with marks /* in them */.")]
    public List<string> Names { get; set; } = ["a, b", "c // d"];
    public List<int> Numbers { get; set; } = [1, 2];
    [Comment("A section."), Synced]
    public RandomInner Inner { get; set; } = new();
    public RandomEmpty Empty { get; set; } = new();
    public bool Flag { get; set; }
}

public sealed class RandomInner
{
    [Comment("A factor.")]
    public double Factor { get; set; } = 1;
    public List<double> Weights { get; set; } = [];
    public RandomDeep Deep { get; set; } = new();
}

public sealed class RandomDeep
{
    public int Level { get; set; } = 1;
    [Comment("A note.")]
    public string Note { get; set; } = "";
}

public sealed class RandomEmpty;

public sealed class ConfigCommentRandomTests : KilnTest
{
    /// <summary>Writes one random file twice: with comments and odd spacing, and without.</summary>
    private sealed class Writer(Random r)
    {
        public readonly StringBuilder With = new(), Without = new();
        public readonly List<string> Marks = [];

        private static readonly string[] Bodies =
        [
            "\"count\": 7,", "}", "{ [", "/* open", "// again", "ключ 😀 é", "back\\", "\"unclosed", "\tx\t", "* / ** /", "a:b,c", "Default: 3", "'", "\\u0022",
        ];

        private bool Chance(int percent) => r.Next(100) < percent;
        private T Pick<T>(params T[] of) => of[r.Next(of.Length)];
        private string NewLine() => Pick("\n", "\n", "\r\n", "\r");

        private void Both(string text)
        {
            With.Append(text);
            Without.Append(text);
        }

        public string Mark()
        {
            var mark = $"#{Marks.Count}#";
            Marks.Add(mark);
            return mark;
        }

        private void Trivia(bool last = false)
        {
            for (var n = r.Next(4); n > 0; n--)
                switch (r.Next(9))
                {
                    case 0 or 1: With.Append(' '); break;
                    case 2: With.Append('\t'); break;
                    case 3 or 4: With.Append(NewLine()); break;
                    case 5:
                        With.Append(Pick("//", "/**/", "/* */", "// ", "/***/"));
                        if (With[^1] is not '/' || With[^2] == '/') With.Append(NewLine());
                        break;
                    case 6:
                        With.Append("/*").Append(Pick("", " ", "*", "/")).Append(Mark()).Append(Pick(Bodies).Replace("*/", "")).Append(Chance(40) ? NewLine() + "  more" : "")
                            .Append(Pick("", " ", "*")).Append("*/");
                        break;
                    default:
                        With.Append("//").Append(Pick("", " ", "/", "*", "  ")).Append(Mark()).Append(Pick("", " ") + Pick([.. Bodies, "*/ odd"])).Append(Pick("", "  "));
                        if (last && n == 1 && Chance(50)) return;  // the file's last line without its end
                        With.Append(NewLine());
                        break;
                }
        }

        private string Text() => JsonSerializer.Serialize(Pick("", "a", "x // y", "/* z */", "q\"q", "back\\", "é😀", "{", "}", "a,b:c", "#", "line\nend", "\t"),
            Chance(50) ? ConfigSchema.JsonText : JsonSerializerOptions.Default);

        private string Number() => Pick("0", "1", "-3", "7", "2.50", "1e2", "0.125", "12.0", "99", "1E-3");

        private void Value(int depth)
        {
            switch (r.Next(depth > 3 ? 5 : 8))
            {
                case 0 or 1: Both(Text()); break;
                case 2 or 3: Both(Number()); break;
                case 4: Both(Pick("true", "false", "null")); break;
                case 5 or 6: Array(() => Value(depth + 1)); break;
                default: Object(() => Key(Unknown(), () => Value(depth + 1)), r.Next(4)); break;
            }
        }

        private void Array(Action item)
        {
            Both("[");
            Trivia();
            var n = r.Next(4);
            for (var i = 0; i < n; i++)
            {
                item();
                Trivia();
                if (i < n - 1 || Chance(20)) Both(",");
                Trivia();
            }
            Both("]");
        }

        private void Object(Action entry, int count)
        {
            Both("{");
            Trivia();
            for (var i = 0; i < count; i++)
            {
                entry();
                Trivia();
                if (i < count - 1 || Chance(20)) Both(",");
                Trivia();
            }
            Both("}");
        }

        private string Unknown() => Pick("foo", "Foo", "a.b", "ключ", "//k", "/*k*/", "q\"q", "count2", "x", "y", "z", "");

        private void Key(string name, Action value)
        {
            var text = JsonSerializer.Serialize(name, Chance(50) ? ConfigSchema.JsonText : JsonSerializerOptions.Default);
            if (name.Length > 1 && char.IsAsciiLetter(name[1]) && Chance(10)) text = $"\"{name[0]}\\u{(int)name[1]:x4}{name[2..]}\"";
            Both(text);
            With.Append(Pick("", "", " ", "\t", "\n", "\r\n"));  // no comment: System.Text.Json refuses one between a key and its colon
            Both(":");
            Trivia();
            value();
        }

        private void Known((string Name, Action Value)[] keys)
        {
            var (name, value) = Pick(keys);
            if (Chance(10)) name = Pick(name.ToUpperInvariant(), name.ToLowerInvariant());
            Key(name, Chance(10) ? () => Value(1) : value);  // now and then of the wrong kind
        }

        public Writer File()
        {
            (string, Action)[] deep = [("level", () => Both(Number())), ("note", () => Both(Text()))];
            (string, Action)[] inner =
            [
                ("factor", () => Both(Number())), ("weights", () => Array(() => Both(Number()))),
                ("deep", () => Object(() => Entry(deep), r.Next(4))),
            ];
            (string, Action)[] root =
            [
                ("count", () => Both(Number())), ("text", () => Both(Text())), ("difficulty", () => Both(Pick("\"Hard\"", "\"easy\"", "\"none\"", "1"))),
                ("cooldown", () => Both(Pick("\"90s\"", "\"5m\"", "12", "\"x\""))), ("rate", () => Both(Number())),
                ("names", () => Array(() => Both(Text()))), ("numbers", () => Array(() => Both(Number()))),
                ("inner", () => Object(() => Entry(inner), r.Next(6))), ("empty", () => Object(() => Entry(deep), r.Next(2))),
                ("flag", () => Both(Pick("true", "false", "\"on\""))),
            ];
            Trivia();
            Object(() => Entry(root), r.Next(14));
            Trivia(last: true);
            return this;

            void Entry((string, Action)[] keys)
            {
                if (Chance(25)) Key(Unknown(), () => Value(1));
                else Known(keys);
            }
        }

        /// <summary>An admin's second visit: more comments at line starts and line ends of what Kiln wrote.</summary>
        public string Again(string text)
        {
            var lines = text.Split('\n');
            var marks = Marks.Count;
            for (var i = 0; i < lines.Length; i++)
            {
                if (Chance(8)) lines[i] += Pick("", " ", "\t") + "// " + Mark();
                if (Chance(8)) lines[i] = Pick("", "  ", "\n") + "//" + Mark() + "\n" + lines[i];
            }
            var edited = string.Join('\n', lines);
            if (ConfigComments.Readable(edited)) return edited;
            Marks.RemoveRange(marks, Marks.Count - marks);  // one came between a key and its colon: Kiln leaves such a file alone
            return text;
        }
    }

    private static readonly JsonDocumentOptions Jsonc = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The keys and values of a JSONC text, in order, by System.Text.Json's own reading.</summary>
    private static string Values(string text)
    {
        using var doc = JsonDocument.Parse(text, Jsonc);
        var sb = new StringBuilder();
        Add(doc.RootElement);
        return sb.ToString();

        void Add(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    sb.Append('{');
                    foreach (var p in e.EnumerateObject())
                    {
                        sb.Append(JsonSerializer.Serialize(p.Name)).Append(':');
                        Add(p.Value);
                        sb.Append(',');
                    }
                    sb.Append('}');
                    break;
                case JsonValueKind.Array:
                    sb.Append('[');
                    foreach (var i in e.EnumerateArray())
                    {
                        Add(i);
                        sb.Append(',');
                    }
                    sb.Append(']');
                    break;
                case JsonValueKind.String: sb.Append(JsonSerializer.Serialize(e.GetString())); break;
                case JsonValueKind.Number: sb.Append(e.GetDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture)); break;
                default: sb.Append(e.ValueKind); break;
            }
        }
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    private void SameAsWithout(string with, string without, List<string> marks, string at)
    {
        if (Values(without) != Values(with)) Assert.Fail($"{at}: other keys or values\n--- without\n{without}\n--- with\n{with}");
        foreach (var mark in marks)
            if (Count(with, mark) != 1) Assert.Fail($"{at}: comment {mark} is there {Count(with, mark)} times\n{with}");
        if (Backend.Logged("could not be kept")) Assert.Fail($"{at}: {Backend.Lines.First(l => l.Contains("could not be kept"))}");
    }

    [Theory]
    [InlineData(0, 400)]
    public void Random_files_keep_every_value_and_every_comment_and_settle_at_once(int from, int to)
    {
        for (var seed = from; seed < to; seed++)
        {
            var r = new Random(seed);
            var w = new Writer(r).File();
            string a = Path.Combine(Root, "config", $"a{seed}.json"), b = Path.Combine(Root, "config", $"b{seed}.json");
            File.WriteAllText(a, w.With.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: r.Next(4) == 0));
            File.WriteAllText(b, w.Without.ToString());
            ModContext ma = NewMod($"a{seed}"), mb = NewMod($"b{seed}");
            var with = As(ma, () => Config.Register<RandomConfig>());
            var without = As(mb, () => Config.Register<RandomConfig>());
            try
            {
                Check("load");
                File.WriteAllText(a, w.Again(File.ReadAllText(a)));
                with.Reload();
                Check("second edit");
                for (var i = 0; i < 4; i++)
                {
                    (string Path, object Value) set = r.Next(5) switch
                    {
                        0 => ("count", r.Next(1, 50)), 1 => ("text", "t // " + i), 2 => ("names", new[] { "n" + r.Next(3), "/* n */" }),
                        3 => ("inner.weights", new[] { r.Next(3) / 2.0 }), _ => ("inner.deep.note", "}" + i),
                    };
                    with.Set(set.Path, set.Value);
                    without.Set(set.Path, set.Value);
                    Check("set " + set.Path);
                }
            }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException)
            {
                Assert.Fail($"seed {seed}: {e}\n{w.With}");
            }
            ma.Retire();
            mb.Retire();
            File.Delete(a);
            File.Delete(b);

            void Check(string step)
            {
                var at = $"seed {seed}, {step}";
                var text = File.ReadAllText(a);
                SameAsWithout(text, File.ReadAllText(b), w.Marks, at);
                Assert.True(without.ValuesJson() == with.ValuesJson(), at);
                File.SetLastWriteTimeUtc(a, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                with.Reload();
                if (File.ReadAllText(a) is var again && again != text) Assert.Fail($"{at}: a second load writes something else\n--- first\n{text}\n--- second\n{again}");
                Assert.True(File.GetLastWriteTimeUtc(a).Year == 2020, at + ": a second load writes the file");
            }
        }
    }

    [Fact]
    public void Text_that_is_no_config_never_costs_Kilns_own_text()
    {
        const string plain = "// Kiln's\n{\n  // Default: 1\n  \"a\": 1,\n\n  // Default: []\n  \"b\": [\"x\"]\n}\n";
        const string letters = "{{}}[]::,,\"\"//**\\\n\r\t ab1é";
        for (var seed = 0; seed < 10_000; seed++)
        {
            var r = new Random(seed);
            var text = string.Concat(Enumerable.Range(0, r.Next(60)).Select(_ => letters[r.Next(letters.Length)]));
            if (r.Next(2) == 0) text = plain.Insert(r.Next(plain.Length), text);
            var kept = ConfigComments.Keep(plain, text, null, out _);
            if (Values(plain) != Values(kept)) Assert.Fail($"seed {seed}:\n{text}\n---\n{kept}");
        }
        foreach (var text in new[]
                 {
                     "", "// only", "/* only", "{", "{\"a\"", "{\"a\":", "{\"a\": [", "[1]", "{} {}", "{\"a\": 1} x", string.Concat(Enumerable.Repeat("{\"a\":", 100_000)),
                     "{\"a\": " + new string('[', 100_000), "{\"a\\ud800\": 1 // half a pair\n}",
                 })
            Assert.Equal(Values(plain), Values(ConfigComments.Keep(plain, text, null, out _)));
    }

    [Fact]
    public void A_text_whose_values_would_change_is_not_used()
    {
        Assert.True(ConfigComments.SameJson("{\"a\": [1.50, \"\\u0041\"] /* x */, }", "{ \"a\": [1.5, \"A\"] }"));
        foreach (var other in new[] { "{\"a\": [1.5]}", "{\"a\": [1.51, \"A\"]}", "{\"a\": [1.5, \"a\"]}", "{\"A\": [1.5, \"A\"]}", "{\"a\": [1.5, \"A\"], \"b\": 1}", "{}" })
            Assert.False(ConfigComments.SameJson(other, "{\"a\": [1.5, \"A\"]}"));
        Assert.False(ConfigComments.SameJson("{\"a\": 1, \"b\": 2}", "{\"b\": 2, \"a\": 1}"));
        Assert.False(ConfigComments.SameJson("{\"a\": 12345678901234567890123456789012.1}", "{\"a\": 12345678901234567890123456789012.2}"));
    }
}
