// SPDX-License-Identifier: MIT
// The late-call ratchet (Kiln 1.0, out/v1-late-call-sweep/SWEEP.md, R5). A service decides whether a call comes from a mod
// that already unloaded through Kiln.Api's helpers: ModContext.TryCaller / LateCall (the caller, unless the call is late),
// TryOnRetiring and TryRegister (subscriptions and registrations a gone mod cannot leave behind). Three raw forms bypass them:
// reading the thread's mod (ModContext.CurrentMod, HostAccess.Current), resolving it with ModAttribution (any member but
// WithoutModFlow, which clears the flow for a worker of Kiln's own), and subscribing a
// cleanup with "Retiring +=" (stored and never run on a mod that is already gone). Per file under managed/services, this test
// counts each and fails when a file's count grows past its row in LateCallRatchet.tsv (committed beside it). Lanes that
// convert a service lower its rows in the same commit; the test's output names the rows that can be lowered. How to convert:
// docs/kiln/services/README.md, "Late calls".
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class LateCallRatchetTests(ITestOutputHelper output)
{
    /// <summary>One file's raw caller reads, <c>ModAttribution</c> uses and <c>Retiring +=</c> subscriptions.</summary>
    internal readonly record struct Counts(int Reads, int Attribution, int Retiring)
    {
        public bool Any => Reads + Attribution + Retiring > 0;
        public bool Exceeds(Counts allowed) => Reads > allowed.Reads || Attribution > allowed.Attribution || Retiring > allowed.Retiring;
        public bool Below(Counts allowed) => Reads < allowed.Reads || Attribution < allowed.Attribution || Retiring < allowed.Retiring;
        public override string ToString() => $"{Reads}\t{Attribution}\t{Retiring}";
    }

    private static string ThisDirectory([CallerFilePath] string self = "") => Path.GetDirectoryName(self)!;

    private static string BaselinePath => Path.Combine(ThisDirectory(), "LateCallRatchet.tsv");

    private static string ServicesDirectory => Path.GetFullPath(Path.Combine(ThisDirectory(), "..", "..", "services"));

    // ---- counting ----

    /// <summary>Counts the raw forms in one file's source (comments, strings and disabled #if code do not count). Another name
    /// for the three types counts as well: an alias (<c>using C = Kiln.ModContext;</c>, then <c>C.CurrentMod</c>) or a static
    /// using (<c>using static Kiln.ModContext;</c>, then a bare <c>CurrentMod</c>; <c>HostAccess</c> and a bare
    /// <c>Current</c> the same). The directive itself counts once in its column (reads for ModContext and HostAccess,
    /// attribution for ModAttribution, whose bare members a static using then hides), so a file that adds one grows.
    /// Not counted: a service's own wrapper of the raw read (<c>ModCalls.Caller</c>, <c>QuestsInternals.CurrentMod</c>) at
    /// its uses; its one raw read is the row, and converting the wrapper converts its uses.</summary>
    internal static Counts Count(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
        int reads = 0, attribution = 0, retiring = 0;
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var statics = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (Last(u.NamespaceOrType) is not { } type || type is not ("ModContext" or "HostAccess" or "ModAttribution")) continue;
            if (u.Alias is { } alias) aliases[alias.Name.Identifier.Text] = type;
            else if (u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)) statics.Add(type);
            else continue;
            if (type == "ModAttribution") attribution++;
            else reads++;
        }
        string? TypeOf(ExpressionSyntax e) => Last(e) is { } name && aliases.TryGetValue(name, out var type) ? type : Last(e);
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case MemberAccessExpressionSyntax m when IsThreadsMod(m.Name.Identifier.Text, TypeOf(m.Expression)):
                    if (!IsAssignedTo(m)) reads++;  // Kiln's own save/restore writes around an entry are no read
                    break;
                case MemberAccessExpressionSyntax m when TypeOf(m.Expression) == "ModAttribution" && m.Name.Identifier.Text != "WithoutModFlow":
                    attribution++;  // WithoutModFlow, which starts Kiln's own worker with no mod's flow, resolves no caller
                    break;
                case QualifiedNameSyntax q when TypeOf(q.Left) == "ModAttribution":  // ModAttribution.Dispatch, FlowToken as types
                    attribution++;
                    break;
                case IdentifierNameSyntax i when statics.Count > 0 && IsBare(i) &&
                                                 ((i.Identifier.Text == "CurrentMod" && statics.Contains("ModContext")) ||
                                                  (i.Identifier.Text == "Current" && statics.Contains("HostAccess"))):
                    if (!IsAssignedTo(i)) reads++;
                    break;
                case AssignmentExpressionSyntax a when a.IsKind(SyntaxKind.AddAssignmentExpression) && Last(a.Left) == "Retiring":
                    retiring++;
                    break;
            }
        }
        return new Counts(reads, attribution, retiring);
    }

    private static bool IsThreadsMod(string member, string? type) =>
        (member, type) is ("CurrentMod", "ModContext") or ("Current", "HostAccess");

    // A name on its own, not the member part of x.Name or the right of a qualified name (those are read above, by their left)
    private static bool IsBare(IdentifierNameSyntax i) =>
        i.Parent switch
        {
            MemberAccessExpressionSyntax m => m.Expression == i,
            QualifiedNameSyntax q => q.Left == i,
            MemberBindingExpressionSyntax or UsingDirectiveSyntax => false,
            _ => true,
        };

    private static bool IsAssignedTo(ExpressionSyntax e) =>
        e.Parent is AssignmentExpressionSyntax a && a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left == e;

    private static string? Last(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax i => i.Identifier.Text,
        MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
        _ => null,
    };

    /// <summary>Every file under managed/services that has a raw form, by its path below that folder ('/' separated). Build
    /// output and the services' own test folders are left out.</summary>
    internal static SortedDictionary<string, Counts> Scan(string services)
    {
        var found = new SortedDictionary<string, Counts>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(services, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(services, file).Replace('\\', '/');
            if (relative.Split('/') is var parts && parts[..^1].Any(p => p is "obj" or "bin" or "tests" || p.EndsWith(".Tests", StringComparison.Ordinal)))
                continue;
            var counts = Count(File.ReadAllText(file));
            if (counts.Any) found[relative] = counts;
        }
        return found;
    }

    // ---- the baseline ----

    internal static SortedDictionary<string, Counts> Parse(IEnumerable<string> lines)
    {
        var rows = new SortedDictionary<string, Counts>(StringComparer.Ordinal);
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var cells = line.Split('\t');
            if (cells.Length != 4) throw new FormatException($"LateCallRatchet.tsv: not 'path<TAB>reads<TAB>attribution<TAB>retiring': {line}");
            rows.Add(cells[0], new Counts(int.Parse(cells[1]), int.Parse(cells[2]), int.Parse(cells[3])));
        }
        return rows;
    }

    /// <summary>The files whose count grew past their row (a missing row allows none), as "path: what grew" lines.</summary>
    internal static List<string> Grown(IReadOnlyDictionary<string, Counts> allowed, IReadOnlyDictionary<string, Counts> now)
    {
        var grown = new List<string>();
        foreach (var (path, counts) in now)
        {
            var row = allowed.GetValueOrDefault(path);
            if (!counts.Exceeds(row)) continue;
            var parts = new List<string>();
            if (counts.Reads > row.Reads) parts.Add($"raw caller reads {row.Reads} -> {counts.Reads}");
            if (counts.Attribution > row.Attribution) parts.Add($"ModAttribution uses {row.Attribution} -> {counts.Attribution}");
            if (counts.Retiring > row.Retiring) parts.Add($"Retiring += {row.Retiring} -> {counts.Retiring}");
            grown.Add($"{path}: {string.Join(", ", parts)}");
        }
        return grown;
    }

    // ---- the tests ----

    [Fact]
    public void No_service_file_reads_its_caller_raw_more_often_than_its_baseline_row_allows()
    {
        var allowed = Parse(File.ReadLines(BaselinePath));
        var now = Scan(ServicesDirectory);
        Assert.NotEmpty(now);  // the scan found the services (a wrong path would pass everything)
        // what the rows could be now, for a lane that lowers them (or a job that pulls it back with --result)
        var current = string.Concat(now.Select(p => $"{p.Key}\t{p.Value}\n"));
        try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "LateCallRatchet.current.tsv"), current); }
        catch (IOException) { }
        foreach (var (path, row) in allowed)
            if (now.GetValueOrDefault(path) is var counts && counts.Below(row))
                output.WriteLine($"can be lowered: {path}\t{counts}   (row: {row})");
        var grown = Grown(allowed, now);
        Assert.True(grown.Count == 0,
            "Raw caller reads grew in managed/services. A service tells a late call (a mod that already unloaded) through " +
            "ModContext.TryCaller / LateCall and registers through ModContext.TryOnRetiring / TryRegister (managed/Kiln.Api/Mod.cs; " +
            "how to convert: docs/kiln/services/README.md, \"Late calls\"). If the new use is plumbing that cannot go through them (an entry " +
            "that sets the thread's mod, a dispatcher), raise its row in managed/tests/Kiln.Contract.Tests/LateCallRatchet.tsv in " +
            "the same commit and say why there.\n" + string.Join("\n", grown) + "\nRows as they are now:\n" +
            string.Concat(grown.Select(g => g[..g.IndexOf(':')]).Select(p => $"{p}\t{now[p]}\n")));
    }

    [Fact]
    public void It_counts_reads_attribution_and_subscriptions_but_not_writes_comments_or_strings()
    {
        Assert.Equal(new Counts(1, 0, 0), Count("class A { object? M() => ModContext.CurrentMod; }"));
        Assert.Equal(new Counts(0, 0, 0), Count("class A { void M(ModContext m) { ModContext.CurrentMod = m; } }"));
        Assert.Equal(new Counts(2, 0, 0), Count("class A { void M(ModContext m) { ModContext.CurrentMod ??= m; if (ModContext.CurrentMod is null) { } } }"));
        Assert.Equal(new Counts(1, 0, 0), Count("class A { string M() => $\"{Kiln.ModContext.CurrentMod?.Info.Id} x\"; }"));
        Assert.Equal(new Counts(1, 0, 0), Count("class A { void M() { var h = HostAccess.Current; HostAccess.Current = null; } }"));
        Assert.Equal(new Counts(0, 0, 0), Count(
            "/// <see cref=\"ModContext.CurrentMod\"/>\n// ModAttribution.Calling\nclass A { string S = \"mod.Retiring += x\"; " +
            "string R = \"\"\"\n ModContext.CurrentMod \n\"\"\"; }"));
        Assert.Equal(new Counts(0, 3, 0), Count(
            "class A { void M() { var d = ModAttribution.Capture(); ModAttribution.FlowToken? t = null; _ = Kiln.ModAttribution.FlowedMod; } }"));
        Assert.Equal(new Counts(0, 0, 0), Count(
            "class A { void M() { ModAttribution.WithoutModFlow(() => new Thread(() => { }).Start()); using var s = ModAttribution.WithoutModFlow(); } }"));
        Assert.Equal(new Counts(0, 0, 2), Count("class A { void M(ModContext mod, Action h) { mod.Retiring += h; mod.Retiring -= h; Retiring += h; } event Action? Retiring; }"));
        Assert.Equal(new Counts(0, 0, 0), Count("#if NEVER\nclass A { object? M() => ModContext.CurrentMod; }\n#endif\n"));
        // another name for the types: the directive counts once, and what reads through it as the plain form
        Assert.Equal(new Counts(2, 0, 0), Count("using C = Kiln.ModContext;\nclass A { object? M() => C.CurrentMod; }"));
        Assert.Equal(new Counts(3, 0, 0), Count(
            "using static Kiln.ModContext;\nclass A { object? M() => CurrentMod; string? N() => CurrentMod?.Info.Id; void S() { CurrentMod = null; } }"));
        Assert.Equal(new Counts(2, 0, 0), Count("using static Kiln.HostAccess;\nclass A { object? M() => Current; IEnumerator<int> e = null!; int N() => e.Current; }"));
        Assert.Equal(new Counts(0, 3, 0), Count(
            "using static Kiln.ModAttribution;\nusing T = Kiln.ModAttribution.FlowToken;\nusing MA = Kiln.ModAttribution;\nclass A { void M() { MA.WithoutModFlow(() => { }); } }"));
        Assert.Equal(new Counts(0, 2, 0), Count("using MA = Kiln.ModAttribution;\nclass A { object? M() => MA.FlowedMod; void S() => MA.WithoutModFlow(() => { }); }"));
        // a plain namespace using and an unrelated Current or CurrentMod member are no reads
        Assert.Equal(new Counts(0, 0, 0), Count("using Kiln;\nclass A { IEnumerator<int> e = null!; int M() => e.Current; object? N(Q q) => q.CurrentMod; }"));
    }

    [Fact]
    public void An_added_raw_read_subscription_or_attribution_in_a_service_file_fails_it()
    {
        // The committed baseline, with one real service file's row at exactly what the file has now (so this proof does not
        // depend on the rest of the tree: the gate above checks that).
        var baseline = Parse(File.ReadLines(BaselinePath));
        var (path, _) = baseline.First(p => p.Value.Reads > 0);
        var source = File.ReadAllText(Path.Combine(ServicesDirectory, path));
        var rows = new SortedDictionary<string, Counts>(baseline, StringComparer.Ordinal) { [path] = Count(source) };
        // that file, as a lane would change it
        foreach (var (added, what) in new[]
                 {
                     ("internal static class LateProbe { internal static object? M() => ModContext.CurrentMod; }", "raw caller reads"),
                     ("internal static class LateProbe { internal static void M(ModContext m) => m.Retiring += () => { }; }", "Retiring +="),
                     ("internal static class LateProbe { internal static object? M() => ModAttribution.FlowedMod; }", "ModAttribution uses"),
                 })
        {
            var changed = new SortedDictionary<string, Counts>(rows, StringComparer.Ordinal) { [path] = Count(source + "\n" + added + "\n") };
            var grown = Assert.Single(Grown(rows, changed));
            Assert.StartsWith(path + ": " + what, grown, StringComparison.Ordinal);
        }
        // a new file with one read has no row: it allows none
        var withNew = new SortedDictionary<string, Counts>(rows, StringComparer.Ordinal)
        {
            ["Kiln.Example/LateProbe.cs"] = Count("class A { object? M() => ModContext.CurrentMod; }"),
        };
        Assert.Equal(["Kiln.Example/LateProbe.cs: raw caller reads 0 -> 1"], Grown(rows, withNew));
        // a converted file (fewer reads) passes
        var lowered = new SortedDictionary<string, Counts>(rows, StringComparer.Ordinal) { [path] = new Counts(0, 0, 0) };
        Assert.Empty(Grown(rows, lowered));
    }
}
