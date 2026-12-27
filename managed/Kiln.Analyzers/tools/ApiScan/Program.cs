// SPDX-License-Identifier: MIT
// ApiScan: derives the analyzers' API tables from Kiln's own sources, so the rules follow what the code enforces at
// run time instead of a hand-kept list.
//   tick thread: a member that (directly, or through same-assembly calls made outside lambdas) reaches
//                Services.RequireTickThread, Game.AssertTickThread or `if (!<x>.IsTickThread) throw ...`.
//                A method that branches on IsTickThread any other way is "thread-aware" (it dispatches itself, e.g.
//                Scheduler.Post when off the tick thread) and does not inherit its callees' requirement.
//   guards:      public static bool properties whose getter always asks a capability row (CapabilityGuards.cs, KILN121).
//   boot:        Mod.OnBoot's code (KILN035). Works there: a member with its own boot path, `if (Game.InBoot) return ...`
//                (Config.Register: it reads the file without writing on the boot thread), even when it needs the tick
//                thread otherwise. Refused there: a member that (directly, or through same-assembly calls made outside
//                lambdas, not through a member with a boot path) reaches `if (Game.InBoot) throw ...` (ConfigFile.Changed).
//   pass:        Mod.OnRegistry's code (KILN101 in a pass that may run off the tick, since 0.2.0-dev.32). Works there: a member
//                with its own registry-pass path, `if (RegistryContext.Current is ...) return ...` (Config.Register,
//                Config.RegisterWorld, Mod.WorldConfig: the pass's input snapshot, on the pass's thread).
// Usage: ApiScan --repo <kiln repo> --stage <dir with the built Kiln dlls> --refs <Microsoft.NETCore.App.Ref ref dir>
//                --out <KilnApis.g.cs> [--sources <dir with <project>.sources>]
// --sources: the lists of source files that a build with -p:KilnWriteSources=true left. Without it MSBuild is asked, once per project.
using System.Collections.Concurrent;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Kiln.Analyzers.Tools;

var opts = new Dictionary<string, string>();
for (var i = 0; i + 1 < args.Length; i += 2) opts[args[i].TrimStart('-')] = args[i + 1];
string Opt(string k) => opts.TryGetValue(k, out var v) ? v : throw new ArgumentException($"--{k} is required");
var repo = Path.GetFullPath(Opt("repo"));
var stage = Path.GetFullPath(Opt("stage"));
var refDir = Path.GetFullPath(Opt("refs"));
var outFile = Path.GetFullPath(Opt("out"));
var sources = opts.TryGetValue("sources", out var lists) ? Path.GetFullPath(lists) : null;

var projects = new List<(string Name, string Dir)>
{
    ("Kiln.Api", Path.Combine(repo, "managed/Kiln.Api")),
    ("Kiln.Testing", Path.Combine(repo, "managed/Kiln.Testing")),
};
var services = new List<string>();
foreach (var dir in Directory.GetDirectories(Path.Combine(repo, "managed/services")).OrderBy(d => d, StringComparer.Ordinal))
{
    var name = Path.GetFileName(dir);
    if (!File.Exists(Path.Combine(dir, name + ".csproj"))) continue;
    projects.Add((name, dir));
    if (name.StartsWith("Kiln.", StringComparison.Ordinal)) services.Add(name.Substring(5));
}

var frameworkRefs = Directory.GetFiles(refDir, "*.dll").Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
// Only what is scanned: Kiln.Game's GameTypes namespace, for one, conflicts with Kiln.Api's class of that name.
var projectRefs = projects.Select(p => (p.Name, File: Path.Combine(stage, p.Name + ".dll"))).Where(p => File.Exists(p.File))
    .Select(p => (p.Name, Ref: (MetadataReference)MetadataReference.CreateFromFile(p.File))).ToList();
// Without the flow analysis of nullable references: it only makes warnings, and is a good part of the work.
var parse = new CSharpParseOptions(LanguageVersion.Preview).WithFeatures([KeyValuePair.Create("run-nullable-analysis", "never")]);
const string implicitUsings = "global using System; global using System.Collections.Generic; global using System.IO; " +
                              "global using System.Linq; global using System.Net.Http; global using System.Threading; " +
                              "global using System.Threading.Tasks;";

var tick = new SortedDictionary<string, string>(StringComparer.Ordinal);
var completed = new SortedDictionary<string, string>(StringComparer.Ordinal);
var bootWorks = new SortedDictionary<string, string>(StringComparer.Ordinal);
var bootRefused = new SortedDictionary<string, string>(StringComparer.Ordinal);
var passWorks = new SortedDictionary<string, string>(StringComparer.Ordinal);
var guardFacts = new Dictionary<string, ApiScanGuards.Guard>(StringComparer.Ordinal);
var publicGuards = new HashSet<string>(StringComparer.Ordinal);
var errors = 0;

// The projects side by side, the largest first: what a project's code says needs no other project's scan.
var scans = new Scanned[projects.Count];
var largest = Enumerable.Range(0, projects.Count)
    .OrderByDescending(i => new FileInfo(Path.Combine(stage, projects[i].Name + ".dll")) is { Exists: true } dll ? dll.Length : 0).ToArray();
var failed = new ConcurrentBag<string>();
Parallel.ForEach(Partitioner.Create(largest, loadBalance: true), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
{
    var (name, dir) = projects[i];
    try
    {
        var (files, noWarn) = sources is null
            ? ApiScanProjectSources.Read(Path.Combine(dir, name + ".csproj"))
            : ApiScanProjectSources.ReadList(Path.Combine(sources, name + ".sources"), repo);
        scans[i] = ScanProject(name, files, noWarn);
    }
    catch (Exception e)
    {
        failed.Add($"apiscan: {name}: {(e is IOException or InvalidDataException or TimeoutException ? e.Message : e)}");
    }
});
if (!failed.IsEmpty)
{
    foreach (var line in failed.Order(StringComparer.Ordinal)) Console.Error.WriteLine(line);
    return 1;
}
foreach (var scan in scans)
{
    if (scan.Errors.Count > 0)
    {
        // Binding still works for the rest; report so a broken scan is visible.
        Console.Error.WriteLine($"apiscan: {scan.Name}: {scan.Errors.Count} compile error(s), first: {scan.Errors[0]}");
        errors += scan.Errors.Count;
    }
    foreach (var (id, guard) in scan.Guards) guardFacts[id] = guard;
    publicGuards.UnionWith(scan.PublicGuards);
}

// Methods whose returned task is always complete (Task.FromResult & co., directly or through calls). Twice over the projects:
// the second time sees the first's completed-task members of other assemblies (Kiln.Creatures awaits Kiln.Spawn).
var completedAnywhere = new HashSet<string>(StringComparer.Ordinal);
for (var pass = 0; pass < 2; pass++)
    foreach (var scan in scans)
    {
        bool Done((int Member, string? Id) m) => m.Member >= 0 ? scan.Members[m.Member].Completed : m.Id is null || completedAnywhere.Contains(m.Id);
        bool changed;
        do
        {
            changed = false;
            foreach (var m in scan.Members)
                if (!m.Completed && m.CanComplete && m.Needs.All(Done))
                    m.Completed = changed = true;
        } while (changed);
        foreach (var m in scan.Members)
            if (m.Completed && m.PublicId is { } id) completedAnywhere.Add(id);
    }

foreach (var m in scans.SelectMany(scan => scan.Members))
{
    if (m.PublicId is not { } id || id == "M:Kiln.Game.AssertTickThread") continue;  // the check itself: meant to be called anywhere
    if (m.TickWhy is not null) tick[id] = $"{m.Shown}: {m.TickWhy}";
    if (m.BootPath) bootWorks[id] = $"{m.Shown}: if (Game.InBoot) return";
    else if (m.BootWhy is not null) bootRefused[id] = $"{m.Shown}: {m.BootWhy}";
    if (m.PassPath) passWorks[id] = $"{m.Shown}: if (RegistryContext.Current is ...) return";
    if (m.Completed) completed[id] = m.Shown;
}

Scanned ScanProject(string name, IReadOnlyList<string> files, IReadOnlyList<string> noWarn)
{
    var trees = files.AsParallel().AsOrdered().Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), parse, f)).ToList();
    trees.Add(CSharpSyntaxTree.ParseText(implicitUsings, parse, "ImplicitUsings.g.cs"));
    var comp = CSharpCompilation.Create(name, trees,
        frameworkRefs.Concat(projectRefs.Where(p => !string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Ref)),
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true,
            nullableContextOptions: NullableContextOptions.Enable,
            specificDiagnosticOptions: noWarn.Select(id => KeyValuePair.Create(id, ReportDiagnostic.Suppress))));
    // CS8795: [GeneratedRegex] partials, whose other half a source generator writes (not run here).
    var diags = ApiScanCompilationErrors.Read(comp);

    // The files side by side, put together in their order: the reasons ("via ...") depend on it.
    var read = new FileFacts[trees.Count];
    Parallel.For(0, trees.Count, i => read[i] = ReadFile(comp.GetSemanticModel(trees[i]), comp));
    var facts = new Dictionary<IMethodSymbol, Facts>(SymbolEqualityComparer.Default);
    foreach (var (m, f) in read.SelectMany(r => r.Bodies)) facts.Add(m, f);
    var guards = read.SelectMany(r => r.Guards).ToList();
    var guardsPublic = read.SelectMany(r => r.PublicGuards).ToList();

    // Fixpoint over the same-assembly call graph.
    bool changed;
    do
    {
        changed = false;
        foreach (var (m, f) in facts)
        {
            foreach (var callee in f.Calls)
            {
                if (!facts.TryGetValue(callee, out var cf)) continue;
                if (!f.Tick && !f.ThreadAware && cf.Tick)
                {
                    f.Tick = true;
                    f.TickWhy = $"via {Short(callee)}";
                    changed = true;
                }
                if (!f.BootRefused && !f.BootPath && cf.BootRefused)
                {
                    f.BootRefused = true;
                    f.BootWhy = $"via {Short(callee)}";
                    changed = true;
                }
            }
        }
    } while (changed);

    // What the rest needs of it, without the compilation, which goes.
    var place = new Dictionary<IMethodSymbol, int>(SymbolEqualityComparer.Default);
    foreach (var m in facts.Keys) place[m] = place.Count;
    (int, string?) Needed(IMethodSymbol? m) => m is null ? (-1, null) : place.TryGetValue(m, out var i) ? (i, null) : (-1, m.GetDocumentationCommentId() ?? "");
    var members = facts.Select(p =>
    {
        var (m, f) = p;
        var isPublic = IsPublicApi(m);
        return new Member
        {
            PublicId = isPublic ? m.GetDocumentationCommentId() : null,
            Shown = isPublic ? Short(m) : "",
            TickWhy = f.Tick ? f.TickWhy : null,
            BootPath = f.BootPath,
            BootWhy = f.BootRefused ? f.BootWhy : null,
            PassPath = f.PassPath,
            // async: every await finds its task complete
            CanComplete = f.ReturnsTask && (f.Async ? !f.OtherAwait : !f.OtherReturn && f.Returns.Count > 0),
            Needs = (f.Async ? f.Awaits : f.Returns).Select(Needed).ToArray(),
        };
    }).ToArray();
    return new Scanned(name, diags.Select(d => d.ToString()).ToArray(), members, guards, guardsPublic);
}

var sb = new StringBuilder();
sb.AppendLine("// SPDX-License-Identifier: MIT");
sb.AppendLine("// <auto-generated> by managed/Kiln.Analyzers/tools/gen-apis.sh (ApiScan) from Kiln's managed sources. Do not edit.");
sb.AppendLine("// Regenerate after changing Kiln.Api, Kiln.Testing or a managed service.");
sb.AppendLine("namespace Kiln.Analyzers;");
sb.AppendLine();
sb.AppendLine("internal static partial class KilnApis");
sb.AppendLine("{");
sb.AppendLine("    /// <summary>Documentation ids of public members that throw when called off the tick thread (KILN101).</summary>");
sb.AppendLine("    internal static readonly string[] TickThread =");
sb.AppendLine("    {");
foreach (var (id, why) in tick) sb.AppendLine($"        \"{id}\", // {why}");
sb.AppendLine("    };");
sb.AppendLine();
sb.AppendLine("    /// <summary>Documentation ids of public Task-returning members whose task is always already complete (they");
sb.AppendLine("    /// return Task.FromResult/FromException): reading .Result does not block (KILN105).</summary>");
sb.AppendLine("    internal static readonly string[] CompletedTasks =");
sb.AppendLine("    {");
foreach (var (id, why) in completed) sb.AppendLine($"        \"{id}\", // {why}");
sb.AppendLine("    };");
sb.AppendLine();
var guards = ApiScanGuards.Resolve(guardFacts).Where(g => publicGuards.Contains(g.Key)).ToList();
sb.AppendLine("    /// <summary>Public static bool properties that answer Capabilities.Is for capability rows (KILN121): \"documentation");
sb.AppendLine("    /// id=row,row\". From the getter (Capabilities.Is(row), a helper around it, another guard) or the summary's");
sb.AppendLine("    /// \"(capability &lt;c&gt;row&lt;/c&gt;)\".</summary>");
sb.AppendLine("    internal static readonly string[] CapabilityGuards =");
sb.AppendLine("    {");
foreach (var (id, (rows, why)) in guards) sb.AppendLine($"        \"{id}={string.Join(",", rows)}\", // {why}");
sb.AppendLine("    };");
sb.AppendLine();
sb.AppendLine("    /// <summary>Kiln's managed services: assembly Kiln.&lt;name&gt;, referenced through KilnServices (KILN108).</summary>");
sb.AppendLine("    internal static readonly string[] Services =");
sb.AppendLine("    {");
foreach (var s in services) sb.AppendLine($"        \"{s}\",");
sb.AppendLine("    };");
sb.AppendLine();
sb.AppendLine("    /// <summary>Documentation ids of public members with a boot path of their own (`if (Game.InBoot) return ...`): they work");
sb.AppendLine("    /// in Mod.OnBoot even when they need the tick thread otherwise, so KILN035 leaves them alone (KILN101 does not).</summary>");
sb.AppendLine("    internal static readonly string[] BootWorks =");
sb.AppendLine("    {");
foreach (var (id, why) in bootWorks) sb.AppendLine($"        \"{id}\", // {why}");
sb.AppendLine("    };");
sb.AppendLine();
sb.AppendLine("    /// <summary>Documentation ids of public members Kiln refuses in Mod.OnBoot (`if (Game.InBoot) throw ...`, directly or");
sb.AppendLine("    /// through a call): KILN035 in boot code, whichever thread they otherwise allow.</summary>");
sb.AppendLine("    internal static readonly string[] BootRefused =");
sb.AppendLine("    {");
foreach (var (id, why) in bootRefused) sb.AppendLine($"        \"{id}\", // {why}");
sb.AppendLine("    };");
sb.AppendLine();
sb.AppendLine("    /// <summary>Documentation ids of public members with a registry-pass path of their own (`if (RegistryContext.Current is");
sb.AppendLine("    /// ...) return ...`): inside Mod.OnRegistry they read the pass's inputs on the pass's thread, so KILN101 leaves them alone");
sb.AppendLine("    /// in a pass that may run off the tick (they need the tick thread elsewhere).</summary>");
sb.AppendLine("    internal static readonly string[] PassWorks =");
sb.AppendLine("    {");
foreach (var (id, why) in passWorks) sb.AppendLine($"        \"{id}\", // {why}");
sb.AppendLine("    };");
sb.AppendLine("}");
if (errors > 0)
{
    Console.Error.WriteLine($"apiscan: refusing to replace {outFile}: {errors} compile errors while scanning");
    return 1;
}
File.WriteAllText(outFile, sb.ToString().Replace("\r\n", "\n"));
Console.WriteLine($"apiscan: {tick.Count} tick-thread, {completed.Count} completed-task members, {guards.Count} capability guards, {services.Count} services, {bootWorks.Count} boot-path, {bootRefused.Count} boot-refused and {passWorks.Count} registry-pass members -> {outFile}" +
                  (errors > 0 ? $" ({errors} compile errors while scanning)" : ""));
return 0;

// What the bodies of one file say, in the order they stand in it.
static FileFacts ReadFile(SemanticModel model, Compilation comp)
{
    var read = new FileFacts([], [], []);
    foreach (var node in model.SyntaxTree.GetRoot().DescendantNodes())
    {
        IMethodSymbol? m = null;
        SyntaxNode? body = null;
        ConstructorInitializerSyntax? initializer = null;
        switch (node)
        {
            case BaseMethodDeclarationSyntax md:
                m = model.GetDeclaredSymbol(md) as IMethodSymbol;
                body = (SyntaxNode?)md.Body ?? md.ExpressionBody;
                initializer = (md as ConstructorDeclarationSyntax)?.Initializer;
                break;
            case AccessorDeclarationSyntax ad:
                m = model.GetDeclaredSymbol(ad) as IMethodSymbol;
                body = (SyntaxNode?)ad.Body ?? ad.ExpressionBody;
                break;
            case PropertyDeclarationSyntax { ExpressionBody: { } eb } pd:
                m = (model.GetDeclaredSymbol(pd) as IPropertySymbol)?.GetMethod;
                body = eb;
                break;
            case IndexerDeclarationSyntax { ExpressionBody: { } ib } idx:
                m = (model.GetDeclaredSymbol(idx) as IPropertySymbol)?.GetMethod;
                body = ib;
                break;
        }
        if (node is PropertyDeclarationSyntax gpd && ApiScanGuards.Read(model, gpd) is { } guard &&
            model.GetDeclaredSymbol(gpd) is { GetMethod: { } getter } gp && gp.GetDocumentationCommentId() is { } gid)
        {
            read.Guards.Add((gid, guard));
            if (IsPublicApi(getter)) read.PublicGuards.Add(gid);
        }
        if (m is null || (body is null && initializer is null)) continue;
        var facts = new Facts();
        read.Bodies.Add((m.OriginalDefinition, facts));
        if (initializer is not null) Scan(model, initializer, facts, comp);
        if (body is null) continue;
        facts.ReturnsTask = m.ReturnType is INamedTypeSymbol { Name: "Task" or "ValueTask" } rt &&
                            rt.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks";
        facts.Async = m.IsAsync;
        Scan(model, body, facts, comp);
    }
    return read;
}

static string Short(IMethodSymbol m) => m.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);

static bool IsPublicApi(IMethodSymbol m)
{
    static bool Visible(Accessibility a) => a is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;
    if (!Visible(m.DeclaredAccessibility)) return false;
    if (m.AssociatedSymbol is { } assoc && !Visible(assoc.DeclaredAccessibility)) return false;
    for (var t = m.ContainingType; t != null; t = t.ContainingType)
        if (!Visible(t.DeclaredAccessibility)) return false;
    return true;
}

static void Scan(SemanticModel model, SyntaxNode body, Facts f, Compilation comp)
{
    if (body is ArrowExpressionClauseSyntax arrow) AddReturn(model, arrow.Expression, f);
    foreach (var n in Walk(body))
    {
        switch (n)
        {
            case ReturnStatementSyntax { Expression: { } rexpr }:
                AddReturn(model, rexpr, f);
                break;
            case AwaitExpressionSyntax aw:
                if (model.GetSymbolInfo(aw.Expression).Symbol is IMethodSymbol awaited && aw.Expression is InvocationExpressionSyntax)
                    f.Awaits.Add((awaited.ReducedFrom ?? awaited).OriginalDefinition);
                else f.OtherAwait = true;
                break;
            case ForEachStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }:
            case UsingStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }:
            case LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }:
                f.OtherAwait = true;
                break;
            case IfStatementSyntax ifs when IsTickGuard(ifs):
                f.Tick = true;
                f.TickWhy = "if (!IsTickThread) throw";
                break;
            case IfStatementSyntax bifs when BootBranch(model, bifs) is { } boot:
                if (boot) f.BootPath = true;
                else
                {
                    f.BootRefused = true;
                    f.BootWhy = "if (Game.InBoot) throw";
                }
                break;
            case IfStatementSyntax pifs when PassBranch(model, pifs):
                f.PassPath = true;
                break;
            case IdentifierNameSyntax { Identifier.ValueText: "IsTickThread" } id when !InsideTickGuard(id):
                f.ThreadAware = true;
                break;
            case InvocationExpressionSyntax inv:
            {
                var s = model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                if (s is null) break;
                var full = $"{s.ContainingType?.ToDisplayString()}.{s.Name}";
                if (full is "Kiln.Services.RequireTickThread" or "Kiln.Game.AssertTickThread")
                {
                    f.Tick = true;
                    f.TickWhy = full.Substring(5);
                }
                else AddCall(f, s, comp);
                break;
            }
            case BaseObjectCreationExpressionSyntax oc:
                if (model.GetSymbolInfo(oc).Symbol is IMethodSymbol ctor) AddCall(f, ctor, comp);
                break;
            case ConstructorInitializerSyntax ci:
                if (model.GetSymbolInfo(ci).Symbol is IMethodSymbol bctor) AddCall(f, bctor, comp);
                break;
            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
            {
                var expr = (ExpressionSyntax)n;
                if (n is IdentifierNameSyntax && n.Parent is MemberAccessExpressionSyntax ma && ma.Name == n) break; // seen via the member access
                var sym = model.GetSymbolInfo(expr).Symbol;
                if (sym is IPropertySymbol p)
                {
                    var assigned = expr.Parent is AssignmentExpressionSyntax a && a.Left == expr;
                    var compound = assigned && !((AssignmentExpressionSyntax)expr.Parent!).IsKind(SyntaxKind.SimpleAssignmentExpression);
                    if ((!assigned || compound) && p.GetMethod is { } g) AddCall(f, g, comp);
                    if (assigned && p.SetMethod is { } st) AddCall(f, st, comp);
                }
                else if (sym is IEventSymbol e && expr.Parent is AssignmentExpressionSyntax ea && ea.Left == expr)
                {
                    var acc = ea.IsKind(SyntaxKind.AddAssignmentExpression) ? e.AddMethod : e.RemoveMethod;
                    if (acc is not null) AddCall(f, acc, comp);
                }
                break;
            }
        }
    }
}

// A returned value: already-complete task, the result of another method, or something else.
static void AddReturn(SemanticModel model, ExpressionSyntax e, Facts f)
{
    while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
    if (e is ConditionalExpressionSyntax c)
    {
        AddReturn(model, c.WhenTrue, f);
        AddReturn(model, c.WhenFalse, f);
        return;
    }
    if (e is ThrowExpressionSyntax) return;
    var sym = model.GetSymbolInfo(e).Symbol;
    if (sym is IMethodSymbol { Name: "FromResult" or "FromException" or "FromCanceled" } m &&
        m.ContainingType?.ToDisplayString() is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask")
    {
        f.Returns.Add(null);
        return;
    }
    if (sym is IPropertySymbol { Name: "CompletedTask" }) { f.Returns.Add(null); return; }
    if (sym is IMethodSymbol callee && e is InvocationExpressionSyntax)
    {
        f.Returns.Add((callee.ReducedFrom ?? callee).OriginalDefinition);
        return;
    }
    f.OtherReturn = true;
}

// Descendants without deferred code (lambdas, anonymous methods, local functions).
static IEnumerable<SyntaxNode> Walk(SyntaxNode body) =>
    body.DescendantNodesAndSelf(n => n == body || n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax));

static void AddCall(Facts f, IMethodSymbol s, Compilation comp)
{
    s = (s.ReducedFrom ?? s).OriginalDefinition;
    if (SymbolEqualityComparer.Default.Equals(s.ContainingAssembly, comp.Assembly)) f.Calls.Add(s);
}

// `if (!x.IsTickThread) <throw>` without an else: the canonical guard.
static bool IsTickGuard(IfStatementSyntax ifs)
{
    if (ifs.Else is not null) return false;
    if (ifs.Condition is not PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } not) return false;
    var operand = not.Operand is ParenthesizedExpressionSyntax par ? par.Expression : not.Operand;
    var named = operand switch
    {
        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
        IdentifierNameSyntax id => id.Identifier.ValueText,
        _ => null,
    };
    if (named != "IsTickThread") return false;
    return ifs.Statement is ThrowStatementSyntax ||
           ifs.Statement is BlockSyntax { Statements: [ThrowStatementSyntax] };
}

// `if (Game.InBoot) return ...;` (true: the member's own boot path) or `if (Game.InBoot) throw ...;` (false: refused in boot code),
// without an else; null for any other statement.
static bool? BootBranch(SemanticModel model, IfStatementSyntax ifs)
{
    if (ifs.Else is not null) return null;
    var cond = ifs.Condition is ParenthesizedExpressionSyntax par ? par.Expression : ifs.Condition;
    if (cond is not (MemberAccessExpressionSyntax { Name.Identifier.ValueText: "InBoot" } or IdentifierNameSyntax { Identifier.ValueText: "InBoot" })) return null;
    if (model.GetSymbolInfo(cond).Symbol is not IPropertySymbol { Name: "InBoot" } p || p.ContainingType?.ToDisplayString() != "Kiln.Game") return null;
    var statement = ifs.Statement is BlockSyntax { Statements: [var only] } ? only : ifs.Statement;
    return statement switch
    {
        ReturnStatementSyntax => true,
        ThrowStatementSyntax => false,
        _ => null,
    };
}

// `if (RegistryContext.Current is { } x) return ...;` / `is not null` / `!= null`, without an else: the member's own registry-pass
// path (it answers from the pass's inputs inside Mod.OnRegistry, on the pass's thread).
static bool PassBranch(SemanticModel model, IfStatementSyntax ifs)
{
    if (ifs.Else is not null) return false;
    var cond = ifs.Condition is ParenthesizedExpressionSyntax par ? par.Expression : ifs.Condition;
    var tested = cond switch
    {
        IsPatternExpressionSyntax { Pattern: RecursivePatternSyntax or UnaryPatternSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } } } ip => ip.Expression,
        BinaryExpressionSyntax { RawKind: (int)SyntaxKind.NotEqualsExpression, Right: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } ne => ne.Left,
        _ => null,
    };
    if (tested is not (MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Current" } or IdentifierNameSyntax { Identifier.ValueText: "Current" })) return false;
    if (model.GetSymbolInfo(tested).Symbol is not { Name: "Current" } current || current.ContainingType?.ToDisplayString() != "Kiln.RegistryContext") return false;
    var statement = ifs.Statement is BlockSyntax { Statements: [var only] } ? only : ifs.Statement;
    return statement is ReturnStatementSyntax;
}

static bool InsideTickGuard(SyntaxNode n) =>
    n.Ancestors().OfType<IfStatementSyntax>().FirstOrDefault() is { } ifs && IsTickGuard(ifs) && ifs.Condition.Span.Contains(n.Span);

// What one file says: each member with a body, the properties that ask a capability row, and which of those are public.
sealed record FileFacts(List<(IMethodSymbol Member, Facts Facts)> Bodies, List<(string Id, ApiScanGuards.Guard Guard)> Guards, List<string> PublicGuards);

// A project's members as the tables need them.
sealed record Scanned(string Name, IReadOnlyList<string> Errors, Member[] Members, List<(string Id, ApiScanGuards.Guard Guard)> Guards, List<string> PublicGuards);

sealed class Member
{
    public required string? PublicId;
    public required string Shown;
    public required string? TickWhy, BootWhy;
    public required bool BootPath, PassPath, CanComplete;
    public bool Completed;
    // What must be complete: the place of a member of this project, or the documentation id of another one's; (-1, null) is always.
    public required (int Member, string? Id)[] Needs;
}

sealed class Facts
{
    public bool Tick, ThreadAware, ReturnsTask, Async;
    // Mod.OnBoot (KILN035): BootPath, the member returns early on the boot thread (`if (Game.InBoot) return`); BootRefused,
    // it throws there.
    public bool BootPath, BootRefused;
    // Mod.OnRegistry (KILN101 in a pass): the member answers from the pass's inputs (`if (RegistryContext.Current is ...) return`).
    public bool PassPath;
    public string BootWhy = "";
    // Return values: null = Task.FromResult/FromException/FromCanceled/CompletedTask; a method = whatever it returns;
    // Other = anything else.
    public readonly List<IMethodSymbol?> Returns = new();
    public bool OtherReturn;
    // async methods: what they await (a method whose task is complete keeps the method synchronous).
    public readonly List<IMethodSymbol> Awaits = new();
    public bool OtherAwait;
    public string TickWhy = "";
    public readonly HashSet<IMethodSymbol> Calls = new(SymbolEqualityComparer.Default);
}
