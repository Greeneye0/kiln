// SPDX-License-Identifier: MIT
// Every member of Kiln that asks whose call it is (Assembly.GetCallingAssembly, about 260), read from the compiled services. In
// optimized code the frame of a method whose last call is the member is gone before the member runs, and a small method is inside
// its caller; the member then takes the framework, another mod or a Kiln service for its caller. The runtime optimizes a mod's code
// from its first call on, and Kiln's services after a while, so it happens in every game and in no Debug test. Two attributes hold
// the frame (DynamicSecurityMethodAttribute.cs), and this test fails for a member that has not both.
// The second half does it for real: mod code compiled optimized and loaded in a load context of its own, in every shape that lost
// its frame. Without the attribute it fails in a Debug run too.
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Kiln.TestKit;
using Xunit;

#pragma warning disable xUnit1031  // the shapes block on purpose: the call has to run on the thread the test says

namespace Kiln.Contract.Tests;

public sealed class CallingAssemblyRuleTests(ITestOutputHelper output)
{
    private const string Attributes = "[MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]";

    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(c => c.Value);

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static string Managed([CallerFilePath] string self = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", ".."));

    // Kiln's projects, with the calls of GetCallingAssembly their source has. The harness and the build tools are no part of a game.
    private static List<(string Name, int Asks)> Projects()
    {
        var found = new List<(string, int)>();
        foreach (var project in Directory.GetDirectories(Path.Combine(Managed(), "services")).Concat(Directory.GetDirectories(Managed(), "Kiln.*")))
        {
            if (Path.GetFileName(project) is "Kiln.TestKit" or "Kiln.Analyzers" or "Kiln.LibraryCheck" or "Kiln.Sdk") continue;
            var asks = Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories)
                .Where(f => !Path.GetRelativePath(project, f).Split('/', '\\')[..^1].Any(p => p is "obj" or "bin" or "tests"))
                .SelectMany(File.ReadLines).Count(l => l.Split("//")[0].Contains("GetCallingAssembly()", StringComparison.Ordinal));
            found.Add((Path.GetFileName(project), asks));
        }
        return found;
    }

    // The methods a method's code names, with how (a call, or ldftn: made into a delegate).
    private static IEnumerable<(OpCode Code, MethodBase Method)> Named(MethodBase method)
    {
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } il) yield break;
        var typeArguments = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethodDefinition ? method.GetGenericArguments() : null;
        for (var at = 0; at < il.Length;)
        {
            var code = il[at] == 0xFE ? Codes[unchecked((short)(0xFE00 | il[at + 1]))] : Codes[il[at]];
            at += code.Size;
            var operand = at;
            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, operand),
                _ => 4,
            };
            if (code.OperandType == OperandType.InlineMethod)
                yield return (code, method.Module.ResolveMethod(BitConverter.ToInt32(il, operand), typeArguments, methodArguments)!);
        }
    }

    private static string NameOf(MethodBase m) => $"{m.Module.Assembly.GetName().Name} {m.DeclaringType?.FullName}.{m.Name}";

    private static (Module, int) IdOf(MethodBase m) => (m.Module, m.MetadataToken);

    [Fact]
    public void Every_member_that_asks_for_its_calling_assembly_keeps_its_callers_frame()
    {
        var projects = Projects();
        var expected = projects.Sum(p => p.Asks);
        Assert.True(expected > 200, $"only {expected} places in the source: the scan reads the wrong folder");
        var problems = new List<string>();
        var asking = new Dictionary<(Module, int), string>();
        var handed = new List<(string By, MethodBase Method)>();
        foreach (var (name, asks) in projects)
        {
            var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
            if (!File.Exists(path))
            {
                if (asks > 0) problems.Add($"{name} asks for its calling assembly and is not in this project's output: reference it");
                continue;
            }
            var read = 0;
            foreach (var type in Assembly.LoadFrom(path).GetTypes())
                foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
                    foreach (var (code, named) in Named(method))
                    {
                        if (code == OpCodes.Ldftn || code == OpCodes.Ldvirtftn) handed.Add((NameOf(method), named));
                        if (named.DeclaringType != typeof(Assembly) || named.Name != nameof(Assembly.GetCallingAssembly)) continue;
                        read++;
                        asking[IdOf(method)] = NameOf(method);
                        if (method.Name.Contains('<') || type.Name.Contains('<'))
                            problems.Add($"{NameOf(method)}: a lambda, a local function or an async body has the framework as its caller; ask in the member itself and pass the assembly on");
                        else if ((method.Attributes & MethodAttributes.RequireSecObject) == 0 || !method.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining))
                            problems.Add($"{NameOf(method)}: needs {Attributes}");
                    }
            if (read != asks) problems.Add($"{name}: {asks} places in the source, {read} read from the assembly");
        }
        // One of these handed over as a delegate is called by the framework, not by the service (ModAttribution.CodeOf relies on it).
        foreach (var (by, method) in handed)
            if (asking.TryGetValue(IdOf(method), out var member)) problems.Add($"{by} hands over {member} as a delegate: call it in a lambda");
        output.WriteLine($"{asking.Count} members:");
        foreach (var member in asking.Values.Order(StringComparer.Ordinal)) output.WriteLine(member);
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    // ---- the shapes, with real mod code ----

    // What mods write. Every method is one call or a lambda that is one call: optimized, none of them keeps a frame by itself.
    private const string ModCode = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Kiln.Contract.Tests;

        public static class Shapes
        {
            public static string OnlyTheCall() => FrameProbe.Caller();
            public static string Property => FrameProbe.Caller();
            public static string Generic() => FrameProbe.Caller<int>();
            public static string OnAnObject() => FrameProbe.Instance.Mine;
            public static void TokenCallback(CancellationToken token) => token.Register(() => FrameProbe.Note());
            public static void Continuation(Task task) => task.ContinueWith(_ => FrameProbe.Note(), TaskContinuationOptions.ExecuteSynchronously);
            public static void HandedOver() => new List<int> { 1 }.ForEach(FrameProbe.Take);
            public static Task<string> Pool() => Task.Run(() => FrameProbe.Caller());
            public static string OnlyTheCallUnkept() => FrameProbe.CallerUnkept();
        }
        """;

    // A mod that calls a library's small method.
    private const string AppCode = """
        public static class App
        {
            public static string ThroughTheLibrary() { var answer = Shapes.OnlyTheCall(); return answer + "!"; }
        }
        """;

    private static readonly Lazy<MetadataReference[]> References = new(() =>
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => p.Length > 0 && File.Exists(p)).Select(p => MetadataReference.CreateFromFile(p))]);

    private static byte[] Compile(string name, string source, params byte[][] uses)
    {
        var made = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)],
            [.. References.Value, .. uses.Select(u => MetadataReference.CreateFromImage(u))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var image = new MemoryStream();
        var result = made.Emit(image);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return image.ToArray();
    }

    // As Kiln.Host loads a mod: a collectible load context of its own, a library's assembly found in the library's.
    private static Assembly Load(byte[] image, ModContext mod, List<AssemblyLoadContext> loads, Assembly? library = null)
    {
        var load = new AssemblyLoadContext("frames of " + mod.Info.Id, isCollectible: true);
        load.Resolving += (_, name) => name.Name == library?.GetName().Name ? library : null;
        loads.Add(load);
        using var stream = new MemoryStream(image);
        var code = load.LoadFromStream(stream);
        ModContext.Remember(code, mod);
        return code;
    }

    private static T Make<T>(Assembly code, string type, string method) where T : Delegate => code.GetType(type, throwOnError: true)!.GetMethod(method)!.CreateDelegate<T>();

    [Fact]
    public void Optimized_mod_code_is_named_in_every_shape_that_leaves_no_frame_by_itself()
    {
        var loads = new List<AssemblyLoadContext>();
        var previous = Backend.Current;
        var running = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = null;
            var tick = new FrameBackend(previous) { Tick = true };
            Backend.Current = tick;
            var library = HostAccess.CreateContext(new ModInfo("frames-lib", "Lib", "1.0.0", "."), 0x7a01, ".");
            var app = HostAccess.CreateContext(new ModInfo("frames-app", "App", "1.0.0", "."), 0x7a02, ".");
            var image = Compile("FramesLib", ModCode);
            var code = Load(image, library, loads);
            var appCode = Load(Compile("FramesApp", AppCode, image), app, loads, code);

            // The runtime does drop the frame: without the attribute the same call has this test (no mod's code) as its caller. If this
            // fails, the runtime changed, and the rest of the test proves nothing.
            Assert.Equal("kiln", Make<Func<string>>(code, "Shapes", "OnlyTheCallUnkept")());

            Assert.Equal("frames-lib", Make<Func<string>>(code, "Shapes", "OnlyTheCall")());
            Assert.Equal("frames-lib", Make<Func<string>>(code, "Shapes", "get_Property")());
            Assert.Equal("frames-lib", Make<Func<string>>(code, "Shapes", "Generic")());
            Assert.Equal("frames-lib", Make<Func<string>>(code, "Shapes", "OnAnObject")());
            // a library's small method is the library's call, not the mod's that uses it
            Assert.Equal("frames-lib!", Make<Func<string>>(appCode, "App", "ThroughTheLibrary")());

            // callbacks the framework runs on the tick thread, with no mod on it
            FrameProbe.Noted = "";
            using (var source = new CancellationTokenSource())
            {
                Make<Action<CancellationToken>>(code, "Shapes", "TokenCallback")(source.Token);
                source.Cancel();
            }
            Assert.Equal("frames-lib", FrameProbe.Noted);
            FrameProbe.Noted = "";
            var task = new TaskCompletionSource();
            Make<Action<Task>>(code, "Shapes", "Continuation")(task.Task);
            task.SetResult();
            Assert.Equal("frames-lib", FrameProbe.Noted);

            // the member itself handed to the framework: no frame to keep, so the mod whose work it is
            FrameProbe.Noted = "";
            var flow = ModAttribution.Enter(library);
            try { Make<Action>(code, "Shapes", "HandedOver")(); }
            finally { ModAttribution.Restore(flow); }
            Assert.Equal("frames-lib", FrameProbe.Noted);

            // off the tick, on a pool thread that no mod's entry started
            tick.Tick = false;
            Assert.Equal("frames-lib", Make<Func<Task<string>>>(code, "Shapes", "Pool")().GetAwaiter().GetResult());
        }
        finally
        {
            Backend.Current = previous;
            ModContext.CurrentMod = running;
            foreach (var load in loads) load.Unload();
        }
    }

    private sealed class FrameBackend(IKilnBackend inner) : IKilnBackend
    {
        public bool Tick;
        public string Version => inner.Version;
        public bool IsTickThread => Tick;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }
}

/// <summary>Stands in for Kiln's members: each answers the id of the mod whose call it takes this for, "kiln" for none.</summary>
public sealed class FrameProbe
{
    public static readonly FrameProbe Instance = new();
    public static string Noted = "";

    private static string Name(Assembly calling) => ModContext.TryCaller("Test.Frame", calling, out var mod) ? mod?.Info.Id ?? "kiln" : "late";

    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static string Caller() => Name(Assembly.GetCallingAssembly());

    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static string Caller<T>() => Name(Assembly.GetCallingAssembly());

    public string Mine
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        get => Name(Assembly.GetCallingAssembly());
    }

    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Note() => Noted = Name(Assembly.GetCallingAssembly());

    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Take(int _) => Noted = Name(Assembly.GetCallingAssembly());

    /// <summary>As <see cref="Caller()"/>, without what keeps the caller's frame.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string CallerUnkept() => Name(Assembly.GetCallingAssembly());
}
