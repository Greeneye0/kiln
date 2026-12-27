// SPDX-License-Identifier: MIT
using Kiln.Analyzers.Tools;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Kiln.Analyzers.Tests;

public sealed class ApiScanSourceTests
{
    [Theory]
    [InlineData("public static partial void Missing();", true)]
    [InlineData("[GeneratedRegex(\"x\")] private static partial int Pattern();", true)]
    [InlineData("[GeneratedRegex(\"[\")] private static partial Regex Pattern();", true)]
    [InlineData("[GeneratedRegex(\"x\")] private static partial Regex Pattern();", false)]
    public void Missing_partial_implementations_fail_except_for_the_known_regex_generator(string method, bool error)
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var compilation = CSharpCompilation.Create("ApiScanFixture",
            [CSharpSyntaxTree.ParseText("using System.Text.RegularExpressions; public partial class Sample { " + method + " }", cancellationToken: TestContext.Current.CancellationToken)],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Contains(compilation.GetDiagnostics(TestContext.Current.CancellationToken), d => d.Id == "CS8795");
        Assert.Equal(error, ApiScanCompilationErrors.Read(compilation).Count != 0);
    }

    // Kiln.Chat's ChatLinesJsonContext (merge-chat-rich): ApiScan does not run the System.Text.Json generator either, so a
    // [JsonSerializable] context misses its generated constructor, overrides and type-info properties. Only those are exempt.
    [Theory]
    [InlineData("", false)]
    [InlineData("static string Use() => JsonSerializer.Serialize(new Dto(), Ctx.Default.Dto) + JsonSerializer.Serialize(new Dto(), new Ctx(new JsonSerializerOptions()).Dto);", false)]
    [InlineData("static object Use() => new Ctx().Default;", true)]                  // Default is generated static
    [InlineData("static object Use() => Ctx.Dto;", true)]                            // type info is generated instance
    [InlineData("static object Use() => new Ctx().Missing;", true)]                  // not a type the context lists
    [InlineData("static object Use() => new Ctx(1);", true)]                         // not a JsonSerializerOptions argument
    [InlineData("static object Use() => new Ctx(1, 2);", true)]                      // no generated constructor takes two
    [InlineData("static object Use() => Other.Default;", true)]                      // not a [JsonSerializable] context
    public void A_json_source_generated_context_is_exempt_only_for_what_its_generator_writes(string use, bool error)
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var source = """
            using System.Text.Json;
            using System.Text.Json.Serialization;
            public sealed class Dto { public string? Name { get; set; } }
            [JsonSerializable(typeof(Dto))]
            public sealed partial class Ctx : JsonSerializerContext { }
            public sealed partial class Other { }
            public static class Uses {
            """ + use + "}";
        var compilation = CSharpCompilation.Create("ApiScanFixture",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        Assert.Contains(compilation.GetDiagnostics(TestContext.Current.CancellationToken), d => d.Id == "CS0534");
        var errors = ApiScanCompilationErrors.Read(compilation);
        Assert.True(error == (errors.Count != 0), string.Join("\n", errors));
    }

    [Fact]
    public void A_json_contexts_unrelated_abstract_member_is_not_generator_written()
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var source = """
            using System.Text.Json;
            using System.Text.Json.Serialization;
            public sealed class Dto { }
            public abstract class Base : JsonSerializerContext {
                protected Base() : base(null) { }
                public abstract void Missing();
            }
            [JsonSerializable(typeof(Dto))]
            public sealed partial class Ctx : Base { }
            """;
        var compilation = CSharpCompilation.Create("ApiScanFixture",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Contains(ApiScanCompilationErrors.Read(compilation), d => d.Id == "CS0534" && d.GetMessage().Contains("Missing"));
    }

    [Theory]
    [InlineData("public Ctx(int value) { }")]
    [InlineData("public Ctx(string value) : base() { }")]
    public void A_user_written_context_constructor_is_not_generator_written(string constructor)
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var source = """
            using System.Text.Json;
            using System.Text.Json.Serialization;
            public sealed class Dto { }
            [JsonSerializable(typeof(Dto))]
            public sealed partial class Ctx : JsonSerializerContext {
            """ + constructor + "}";
        var compilation = CSharpCompilation.Create("ApiScanFixture",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Contains(ApiScanCompilationErrors.Read(compilation), d => d.Id == "CS7036");
    }

    [Fact]
    public void Capability_guards_come_from_the_getter_or_the_summary()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            namespace Kiln
            {
                public static class Capabilities { public static bool Is(string name) => true; }
                public static unsafe class Services { public static T* Get<T>(string name, int version) where T : unmanaged => null; }
                [System.AttributeUsage(System.AttributeTargets.Property)]
                internal sealed class CapabilityGuardAttribute(params string[] rows) : System.Attribute { public string[] Rows { get; } = rows; }
                // dev.32 api-shape: test seams (a static delegate asking the row) and parameterless helpers, and Kiln's declaration
                public static class Seams
                {
                    internal static System.Func<bool> StacksOn = () => Capabilities.Is("svc.stacks");
                    internal static System.Func<string, bool> Is = name => Capabilities.Is(name);
                    internal static bool StepsOn() => Is("svc.steps");
                    internal static bool Busy() => Svc.Side;
                    public static bool StacksAvailable => StacksOn();
                    public static bool StepsAvailable => StepsOn();
                    public static bool NotAvailable => Busy();
                    [CapabilityGuard("svc.host", "svc.host.live")]
                    public static bool HostAvailable => Transport?.Invoke() == true;
                    internal static System.Func<bool>? Transport;
                }
                // 32.11 base-red: a table published once through a static Lazy (UiGameLook.Available's ThemeNative,
                // UiWidgets.Available's WidgetsNative); a Lazy made from a method group is not followed
                public static unsafe class LazySvc
                {
                    private struct Table { public int X; }
                    private const string Service = "kiln.lazy";
                    private static System.Lazy<nint> _table = new(() => (nint)Services.Get<Table>(Service, 1));
                    private static Table* T => (Table*)System.Threading.Volatile.Read(ref _table).Value;
                    internal static bool Here => T != null;
                    public static bool Available => Here;
                    private static System.Lazy<nint> _found = new(Find);
                    private static nint Find() => 0;
                    private static Table* F => (Table*)System.Threading.Volatile.Read(ref _found).Value;
                    public static bool FoundAvailable => F != null;
                }
                public static unsafe class Svc
                {
                    private struct Table { public int X; }
                    private static Table* _t;
                    private static Table* T => _t != null ? _t : (_t = Services.Get<Table>("kiln.svc", 1));
                    private const string Row = "svc.thing";
                    private static bool Can(string capability) => Capabilities.Is(capability);
                    public static bool Available => T != null;
                    private static Table* U => T;
                    public static bool DelegatedAvailable => U != null;
                    public static bool LocalAvailable { get { var t = T; return t != null && t->X > 0; } }
                    public static bool ThingAvailable => Available && Can(Row);
                    public static bool DirectAvailable { get { var on = Capabilities.Is("svc.direct"); return on && T is not null; } }
                    /// <summary>Works on this build (capability <c>svc.doc</c>).</summary>
                    public static bool DocAvailable => _t == null;
                    /// <summary>Needs the game's hook (feature <c>svc.feature</c>).</summary>
                    public static bool FeatureAvailable => false;
                    /// <summary>True when kiln.plain is loaded (it reads kiln.mod.json).</summary>
                    public static bool PlainAvailable => _t == null;
                    /// <summary>Client: capability <c>svc.local</c>. Server: capability <c>svc.relay</c>.</summary>
                    public static bool SideAvailable => Side ? Capabilities.Is("svc.relay") : Capabilities.Is("svc.local");
                    public static bool Side { get; set; }
                    /// <summary>Something else entirely.</summary>
                    public static bool OtherAvailable => _t == null || Capabilities.Is("svc.either");
                    public static bool Ready => Capabilities.Is("svc.ready");
                    public static bool Count => Capabilities.Is("svc.count");
                    public static bool SupportsThing => SvcCaps.Is("svc.thing2");
                    public static bool Busy => _t == null;
                    public static bool EarlyAvailable { get { var t = T; if (t == null) return false; Touch(); return t->X > 0; } }
                    public static bool CachedAvailable { get { if (_cached) return true; var t = T; if (t == null) return false; return true; } }
                    private static bool _cached;
                    private static void Touch() { }
                }
                internal static class SvcCaps
                {
                    private static void Touch() { }
                    public static bool Is(string capability) { Touch(); return Capabilities.Is(capability); }
                }
            }
            """, new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Parse), cancellationToken: TestContext.Current.CancellationToken);
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var compilation = CSharpCompilation.Create("Kiln.Svc", [tree], paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        var model = compilation.GetSemanticModel(tree);
        var facts = new Dictionary<string, ApiScanGuards.Guard>(StringComparer.Ordinal);
        foreach (var pd in tree.GetRoot(TestContext.Current.CancellationToken).DescendantNodes().OfType<PropertyDeclarationSyntax>())
            if (ApiScanGuards.Read(model, pd, TestContext.Current.CancellationToken) is { } g)
                facts[model.GetDeclaredSymbol(pd, TestContext.Current.CancellationToken)!.GetDocumentationCommentId()!] = g;
        var resolved = ApiScanGuards.Resolve(facts);
        var rows = resolved.Where(r => r.Key.StartsWith("P:Kiln.Svc.", StringComparison.Ordinal))
            .ToDictionary(r => r.Key.Substring("P:Kiln.Svc.".Length), r => string.Join(",", r.Value.Rows));
        // dev.32 api-shape (docs lane C's C8: Taming.Available, ItemCosts.StacksAvailable, Registry.Available were not guards)
        Assert.Equal(("svc.stacks", "StacksOn(): Is(\"svc.stacks\")"), Row("P:Kiln.Seams.StacksAvailable"));  // a delegate seam
        Assert.Equal(("svc.steps", "StepsOn(): Is(\"svc.steps\")"), Row("P:Kiln.Seams.StepsAvailable"));     // a helper through one
        Assert.False(resolved.ContainsKey("P:Kiln.Seams.NotAvailable"));                                     // a helper that asks none
        Assert.Equal(("svc.host,svc.host.live", "[CapabilityGuard(\"svc.host\")]; [CapabilityGuard(\"svc.host.live\")]"), Row("P:Kiln.Seams.HostAvailable"));
        (string, string) Row(string id) => (string.Join(",", resolved[id].Rows), resolved[id].Why);
        Assert.Equal(("kiln.lazy", "T != null: Services.Get(\"kiln.lazy\")"), Row("P:Kiln.LazySvc.Here"));  // through a static Lazy
        Assert.Equal(("kiln.lazy", "via Kiln.LazySvc.Here"), Row("P:Kiln.LazySvc.Available"));
        Assert.False(resolved.ContainsKey("P:Kiln.LazySvc.FoundAvailable"));                               // new(Find): not followed
        Assert.Equal("kiln.svc", rows["Available"]);              // T != null, T from Services.Get("kiln.svc")
        Assert.Equal("kiln.svc", rows["DelegatedAvailable"]);     // through U => T
        Assert.Equal("kiln.svc", rows["LocalAvailable"]);         // through var t = T
        Assert.Equal("kiln.svc,svc.thing", rows["ThingAvailable"]); // a helper around Capabilities.Is, and another guard
        // a summary is not code: what it names makes no guard (Codex review, finding 10)
        Assert.False(rows.ContainsKey("DocAvailable"));
        Assert.False(rows.ContainsKey("FeatureAvailable"));
        Assert.False(rows.ContainsKey("PlainAvailable"));
        Assert.False(rows.ContainsKey("SideAvailable"));           // one row on one side, another on the other: neither always
        Assert.Equal("kiln.svc", rows["DirectAvailable"]);         // T is not null; the local "on" is not followed
        Assert.False(rows.ContainsKey("OtherAvailable"));          // || asks nothing for sure
        Assert.Equal("svc.ready", rows["Ready"]);
        Assert.Equal("svc.count", rows["Count"]);                  // the name does not matter, the getter does
        Assert.Equal("svc.thing2", rows["SupportsThing"]);         // a helper in another class, a call before its return
        Assert.False(rows.ContainsKey("Busy"));                    // asks no row
        Assert.Equal("kiln.svc", rows["EarlyAvailable"]);          // returns false first when the table is null
        Assert.False(rows.ContainsKey("CachedAvailable"));         // answers from a cache before the check
    }

    [Theory]
    [InlineData("new(() => (nint)Services.Get<Table>(\"kiln.lazy\", 1))", "(Table*)_table.Value", true)]
    [InlineData("new(() => (nint)Services.Get<Table>(\"kiln.lazy\", 1))", "(Table*)System.Threading.Volatile.Read(ref _table).Value", true)]
    [InlineData("new(() => { _ = Services.Get<Table>(\"kiln.lazy\", 1); return (nint)1; })", "(Table*)_table.Value", false)]
    [InlineData("new(() => Services.Get<Table>(\"kiln.lazy\", 1) == null ? (nint)1 : (nint)2)", "(Table*)_table.Value", false)]
    [InlineData("new(() => (nint)Services.Get<Table>(\"kiln.lazy\", 1))", "(Table*)_table.GetHashCode()", false)]
    [InlineData("new(() => (nint)Services.Get<Table>(\"kiln.lazy\", 1))", "(Table*)(_table.IsValueCreated ? 1 : 2)", false)]
    [InlineData("new(() => (nint)Services.Get<Table>(\"kiln.lazy\", 1))", "(Table*)(_table.Value + 1)", false)]
    [InlineData("new(() => (nint)1), _other = new(() => (nint)Services.Get<Table>(\"kiln.lazy\", 1))", "(Table*)_table.Value", false)]
    public void Lazy_guard_requires_the_service_result_to_be_the_tested_pointer(string initializer, string pointer, bool guard)
    {
        var tree = CSharpSyntaxTree.ParseText($$"""
            namespace Kiln;
            public static unsafe class Services { public static T* Get<T>(string name, int version) where T : unmanaged => null; }
            public static unsafe class LazySvc
            {
                private struct Table { public int X; }
                private static System.Lazy<nint> _table = {{initializer}};
                private static Table* T => {{pointer}};
                public static bool Available => T != null;
            }
            """, cancellationToken: TestContext.Current.CancellationToken);
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var compilation = CSharpCompilation.Create("Kiln.LazySvc", [tree], paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        var model = compilation.GetSemanticModel(tree);
        var available = tree.GetRoot(TestContext.Current.CancellationToken).DescendantNodes().OfType<PropertyDeclarationSyntax>()
            .Single(p => p.Identifier.ValueText == "Available");
        Assert.Equal(guard, ApiScanGuards.Read(model, available, TestContext.Current.CancellationToken) is not null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sources_follow_compile_removals_and_linked_release_inputs(bool underBinParent)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../..", "apiscan inputs " + Guid.NewGuid().ToString("N")));
        var dir = Path.Combine(root, underBinParent ? "bin" : "source", "Service");
        Directory.CreateDirectory(Path.Combine(dir, "tests"));
        try
        {
            var project = Path.Combine(dir, "Service.csproj");
            var live = Path.Combine(dir, "Live.cs");
            var linked = Path.Combine(root, "Linked.cs");
            File.WriteAllText(live, "public class Live { }");
            File.WriteAllText(linked, "public class Linked { }");
            File.WriteAllText(Path.Combine(dir, "tests", "Excluded.cs"), "public class ExcludedTestApi { }");
            File.WriteAllText(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><NoWarn>$(NoWarn);KILNX002</NoWarn></PropertyGroup>
                  <ItemGroup>
                    <Compile Remove="tests/**/*.cs" />
                    <Compile Include="../../Linked.cs" Condition="'$(Configuration)' == 'Release'" />
                  </ItemGroup>
                </Project>
                """);
            var (files, noWarn) = ApiScanProjectSources.Read(project);
            Assert.Equal(new[] { live, linked }.Order(StringComparer.Ordinal), files);
            Assert.Contains("KILNX002", noWarn);  // the scan compiles with the project's own suppressions
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void The_list_a_build_leaves_reads_as_msbuilds_answer()
    {
        var root = Path.Combine(Path.GetTempPath(), $"kiln-apiscan-{Guid.NewGuid():N}");
        var list = Path.Combine(root, "Service.sources");
        Directory.CreateDirectory(root);
        try
        {
            const string names = "nowarn 1701,1702, KILNX002,1701\nmanaged/b.cs\nmanaged/../Linked.cs\nmanaged/B.cs\nmanaged/b.cs\n";
            Directory.CreateDirectory(Path.Combine(root, "managed"));
            // B.cs and b.cs are one file on Windows: the one that is missing has a name of its own
            foreach (var f in new[] { "Linked.cs", "managed/B.cs", "managed/b.cs" }) File.WriteAllText(Path.Combine(root, f), "");
            File.WriteAllText(list, names + "managed/gone.cs\n");
            Assert.Contains($"names {Path.Combine("managed", "gone.cs")}, which is not in", Assert.Throws<FileNotFoundException>(() => ApiScanProjectSources.ReadList(list, root)).Message);
            File.WriteAllText(list, names);
            var (files, noWarn) = ApiScanProjectSources.ReadList(list, root);
            Assert.Equal(new[] { "Linked.cs", "managed/B.cs", "managed/b.cs" }.Select(f => Path.GetFullPath(Path.Combine(root, f))), files);
            Assert.Equal(["1701", "1702", "KILNX002"], noWarn);
            File.WriteAllText(list, "managed/b.cs\n");
            Assert.Contains("is not a list of source files", Assert.Throws<InvalidDataException>(() => ApiScanProjectSources.ReadList(list, root)).Message);
            Assert.Contains("KilnWriteSources", Assert.Throws<FileNotFoundException>(() => ApiScanProjectSources.ReadList(list + "x", root)).Message);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
