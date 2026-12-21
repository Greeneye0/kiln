// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>A KilnHarness made in this test assembly's own load context installs the kit's backend as Backend.Current for the
/// rest of the run, and with no harness attached that backend answers "not the tick thread": every later test here without a
/// harness that needs the tick then fails, and only in some orders (2026-12-21: 64 Creative tests in a full Windows run, one on
/// Linux, after Rules.Apply's late tests). So every harness here runs in fresh Kiln assemblies.</summary>
/// <remarks>The check reads this assembly's compiled code, not its sources, so a second test in a file that already isolates
/// its scenarios does not slip past, nor does another way of writing the constructor. From every test class's tests,
/// constructors and disposal it follows each call, <c>new</c> and delegate into this assembly (lambdas, local functions, async
/// and iterator bodies included) and fails a path that reaches <c>new KilnHarness(...)</c>. A scenario that a test runs through
/// reflection in a collectible AssemblyLoadContext (<c>MethodInfo.Invoke</c>, as <c>CreativePauseTests.InIsolation</c> does) is
/// no call into this assembly, so it is not followed. The kit is known here by name only: the check runs none of its code (its
/// module initializer would put in place the very backend this guards against).</remarks>
public sealed class HarnessIsolationTests
{
    private const string Harness = "Kiln.TestKit.KilnHarness";
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private static readonly OpCode[] OneByte = new OpCode[0x100], TwoByte = new OpCode[0x100];

    static HarnessIsolationTests()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.GetValue(null) is OpCode op)
                (op.Size == 1 ? OneByte : TwoByte)[(ushort)op.Value & 0xFF] = op;
    }

    [Fact]
    public void Every_harness_here_runs_in_fresh_Kiln_assemblies()
    {
        var backend = global::Kiln.Backend.Current;
        var tests = typeof(HarnessIsolationTests).Assembly.GetTypes().Where(IsTestClass).ToList();
        var unisolated = Unisolated(tests.SelectMany(Roots));
        Assert.Same(backend, global::Kiln.Backend.Current);  // the check ran no code of the kit's
        Assert.Contains(typeof(RulesApplyLateCallTests), tests);  // it sees the tests (a test class of this project's)
        Assert.True(unisolated.Count == 0,
            "these make a KilnHarness in the test assembly's own load context (the test, then each call down to the method that " +
            "makes it): " + string.Join("; ", unisolated) + ". That leaves the kit's backend in Backend.Current and tells every " +
            "later test here without a harness that it is not on the tick thread. Make the harness in a scenario that runs in " +
            "fresh Kiln assemblies, called only through them: a collectible AssemblyLoadContext of the test's own (as " +
            "RulesApplyLateCallTests and ProtectedTeleportAvailabilityTests do) or CreativePauseTests.InIsolation.");
    }

    // The check finds what it is for: a harness made straight in a method, and one made in a lambda that a local function of
    // an async method hands on (the probe below is never run).
    [Fact]
    public void The_check_finds_a_harness_made_in_this_assembly_s_own_context()
    {
        var backend = global::Kiln.Backend.Current;
        var found = Unisolated([typeof(Probe).GetMethod(nameof(Probe.Straight), All)!, typeof(Probe).GetMethod(nameof(Probe.Later), All)!]);
        Assert.Same(backend, global::Kiln.Backend.Current);
        Assert.Equal(2, found.Count);
        Assert.Contains("HarnessIsolationTests+Probe.Straight", found);
        Assert.Contains(found, static f => f.StartsWith("HarnessIsolationTests+Probe.Later -> ", StringComparison.Ordinal) &&
                                          f.Contains("MoveNext", StringComparison.Ordinal) && f.Contains("Make", StringComparison.Ordinal));
    }

    private static class Probe
    {
        internal static void Straight() => new global::Kiln.TestKit.KilnHarness().Dispose();

        internal static async Task Later()
        {
            await Task.Yield();
            Make();
            static void Make() => Hand(static () => new global::Kiln.TestKit.KilnHarness().Dispose());
        }

        private static void Hand(Action make) => make();
    }

    private static bool IsTestClass(Type type) =>
        type.GetMethods(All & ~BindingFlags.DeclaredOnly).Any(static m => m.GetCustomAttributesData().Any(IsTest));

    private static bool IsTest(CustomAttributeData a) => typeof(Xunit.v3.IFactAttribute).IsAssignableFrom(a.AttributeType);

    // What xunit runs in this assembly's own context: the tests, the constructors (field initializers are in them) and disposal.
    private static IEnumerable<MethodBase> Roots(Type type) =>
        type.GetMethods(All).Where(static m => m.GetCustomAttributesData().Any(IsTest) || m.Name is "Dispose" or "DisposeAsync" or "InitializeAsync")
            .Concat<MethodBase>(type.GetConstructors(All));

    // Every path from roots to a `new KilnHarness`, as "root -> ... -> the method that makes it".
    private static SortedSet<string> Unisolated(IEnumerable<MethodBase> roots)
    {
        var module = typeof(HarnessIsolationTests).Module;
        var from = new Dictionary<MethodBase, MethodBase?>();
        var queue = new Queue<MethodBase>();
        foreach (var root in roots)
            if (from.TryAdd(root, null)) queue.Enqueue(root);
        var found = new SortedSet<string>(StringComparer.Ordinal);
        while (queue.TryDequeue(out var method))
            foreach (var (target, makes) in Calls(method))
                if (makes) found.Add(Chain(method, from));
                else if (target.Module == module && from.TryAdd(target, method)) queue.Enqueue(target);
        return found;
    }

    // What a method calls, makes or takes as a delegate (call, callvirt, newobj, ldftn, ldvirtftn), and whether it is a new
    // KilnHarness (by name: nothing of the kit's runs).
    private static IEnumerable<(MethodBase Target, bool Makes)> Calls(MethodBase method)
    {
        // an async method's or an iterator's body is its state machine's MoveNext, which the method itself never calls
        if (method.GetCustomAttribute<StateMachineAttribute>()?.StateMachineType.GetMethod("MoveNext", All) is { } body)
            yield return (body, false);
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } il) yield break;
        var typeArgs = method.DeclaringType is { IsGenericType: true } type ? type.GetGenericArguments() : null;
        var methodArgs = method is MethodInfo { IsGenericMethod: true } generic ? generic.GetGenericArguments() : null;
        for (var at = 0; at < il.Length;)
        {
            var op = il[at] == 0xFE ? TwoByte[il[at + 1]] : OneByte[il[at]];
            at += op.Size;
            if (op.OperandType == OperandType.InlineMethod && Resolve(method.Module, BitConverter.ToInt32(il, at), typeArgs, methodArgs) is { } target)
                yield return (target, op == OpCodes.Newobj && IsHarness(target.DeclaringType));
            at += op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
                _ => 4,  // a branch target, a token, an int32 or a float32
            };
        }
    }

    private static MethodBase? Resolve(System.Reflection.Module module, int token, Type[]? typeArgs, Type[]? methodArgs)
    {
        try { return module.ResolveMethod(token, typeArgs, methodArgs); }
        catch (ArgumentException) { return null; }  // a generic context the token does not fit
    }

    private static bool IsHarness(Type? type)
    {
        for (; type is not null; type = type.BaseType)
            if (type.FullName == Harness) return true;
        return false;
    }

    private static string Chain(MethodBase maker, Dictionary<MethodBase, MethodBase?> from)
    {
        var chain = new List<string>();
        for (MethodBase? m = maker; m is not null; m = from[m])
            chain.Add($"{m.DeclaringType?.FullName?.Replace(typeof(HarnessIsolationTests).Namespace + ".", "") ?? m.DeclaringType?.Name}.{m.Name}");
        chain.Reverse();
        return string.Join(" -> ", chain);
    }
}
