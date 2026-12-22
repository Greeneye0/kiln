// SPDX-License-Identifier: MIT
// The late-call check of Kiln 1.0 (out/v1-late-call-sweep/SWEEP.md, R5): a call into Kiln from code of a mod that already
// unloaded must do nothing. Compiled into Kiln.TestKit (Kiln.Api.Tests and the kit's tests use it from there) and shared by
// source with the other test projects of Kiln's services: <Compile Include="../../Kiln.TestKit/Shared/LateCalls.cs"
// Link="Shared/LateCalls.cs" />. Needs Kiln.Api's internals: a test project without them gets an InternalsVisibleTo line
// in Kiln.Api.csproj first. No xunit dependency: a failed check throws LateCallException, which every test framework
// reports.
namespace Kiln.TestKit;

/// <summary>The three ways code of a mod that already unloaded still calls Kiln (SWEEP.md section 1, routes 1 to 3).</summary>
[Flags]
internal enum LateCallShapes
{
    /// <summary>The dead instance on the calling (tick) thread: <c>ModContext.CurrentMod</c> is it, and so is the flow. What
    /// a dispatcher that runs a stored delegate of the mod without a liveness check produces (route 5).</summary>
    OnTick = 1,

    /// <summary>The dead instance on a worker thread: <c>CurrentMod</c> is it (a Kiln task's pool segment that ignored its
    /// cancellation, route 1).</summary>
    DeadOnWorker = 2,

    /// <summary>A worker thread with no mod on it (<c>CurrentMod</c> null) whose logical thread descends from the dead mod: its
    /// own thread, <c>Timer</c>, <c>Task.Run</c> or code after <c>ConfigureAwait(false)</c> (routes 2 and 3).</summary>
    NullUnderFlow = 4,

    /// <summary>All three.</summary>
    All = OnTick | DeadOnWorker | NullUnderFlow,
}

/// <summary>A late call changed something, subscribed a cleanup on the retired mod, or threw what a late call must not.</summary>
internal sealed class LateCallException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Runs a call as code of a mod that already unloaded and checks that it did nothing.</summary>
internal static class LateCalls
{
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Retires <paramref name="mod"/> (if it is still alive) and runs <paramref name="action"/> as its code in each of
    /// <paramref name="shapes"/>, one after another. After each: <paramref name="state"/> answers what it answered before the
    /// first (compared with <see cref="EqualityComparer{T}.Default"/>: return a string, a record or a value tuple of what the
    /// call could change: the service's entries, what the next load of the same mod id reads, what reached the fake native
    /// table), and the retired mod holds no more cleanup subscriptions than before (a late <c>Retiring +=</c> is stored and
    /// never runs). Throws <see cref="LateCallException"/> naming the shape otherwise.</summary>
    /// <param name="mod">The mod; retired here when it is not already.</param>
    /// <param name="action">The call, as the mod's code makes it (<c>() =&gt; Chat.Styles.Prefix(...)</c>).</param>
    /// <param name="state">What the call must not change.</param>
    /// <param name="shapes">The shapes to run (default all). A tick-only member whose tick check a test cannot pass on a worker
    /// thread may leave the worker shapes out.</param>
    /// <param name="refused">Which exception counts as "did nothing" (default <see cref="IsKeptRefusal"/>: "has unloaded"
    /// only). The decision for 1.0 keeps a member's existing documented throws; a test names such a throw here
    /// (<see cref="IsUnloadingRefusal"/>, or the member's own wording). Anything else a late call throws fails the
    /// check.</param>
    internal static void LateCall<T>(ModContext mod, Action action, Func<T> state, LateCallShapes shapes = LateCallShapes.All,
        Func<Exception, bool>? refused = null)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(state);
        mod.Retire();
        var before = state();
        var handlers = mod.RetiringHandlers;
        foreach (var shape in new[] { LateCallShapes.OnTick, LateCallShapes.DeadOnWorker, LateCallShapes.NullUnderFlow })
        {
            if ((shapes & shape) == 0) continue;
            var error = shape == LateCallShapes.OnTick ? RunOnThisThread(mod, action) : RunOnWorker(mod, action, shape);
            if (error is not null && !Refused(refused ?? IsKeptRefusal, error, shape))
                throw new LateCallException($"{shape}: the late call of {mod.Info.Id} threw {error.GetType().Name}: {error.Message}", error);
            var after = state();
            if (!EqualityComparer<T>.Default.Equals(before, after))
                throw new LateCallException($"{shape}: the late call of {mod.Info.Id} changed the state: before {Show(before)}, after {Show(after)}");
            if (mod.RetiringHandlers != handlers)
                throw new LateCallException(
                    $"{shape}: the late call of {mod.Info.Id} subscribed {mod.RetiringHandlers - handlers} cleanup(s) on the retired mod, " +
                    "which never run (use ModContext.TryOnRetiring or TryRegister, which refuse a gone mod)");
        }
    }

    /// <summary><see cref="LateCall{T}"/> that checks only that nothing was subscribed on the retired mod and nothing
    /// unexpected was thrown.</summary>
    internal static void LateCall(ModContext mod, Action action, LateCallShapes shapes = LateCallShapes.All, Func<Exception, bool>? refused = null) =>
        LateCall(mod, action, static () => 0, shapes, refused);

    // ---- does a late call keep the mod? ----

    /// <summary>Runs the static method <paramref name="method"/> of <paramref name="code"/> as a mod's own code that calls
    /// Kiln after the mod retired: from a second copy of its assembly, in a collectible load context that is the mod's, in
    /// each of <paramref name="shapes"/> (<see cref="LateCall{T}"/>). Then nothing here holds the mod any more, and its load
    /// context is unloading: <see cref="Collected"/> says whether Kiln still holds something of it (a delegate it kept, the
    /// instance in a tracker).</summary>
    /// <param name="load">Makes the mod's instance.</param>
    /// <param name="code">A class whose static method makes the call with delegates of its own.</param>
    /// <param name="method">The method (public or not); its arguments are <paramref name="args"/>, of types the test and
    /// the copy share (Kiln's and the runtime's, never the test assembly's own).</param>
    /// <param name="shapes">The shapes to run.</param>
    /// <param name="args">The method's arguments.</param>
    /// <returns>The mod's load context and its instance, held weakly.</returns>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static WeakReference[] FromModCode(Func<ModContext> load, Type code, string method, LateCallShapes shapes = LateCallShapes.All,
        params object?[] args)
    {
        var mod = load();
        var context = new System.Runtime.Loader.AssemblyLoadContext("late call of " + mod.Info.Id, isCollectible: true);
        try
        {
            var copy = context.LoadFromAssemblyPath(code.Assembly.Location);
            ModContext.Remember(copy, mod);
            var call = copy.GetType(code.FullName!, throwOnError: true)!.GetMethod(method,
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                ?? throw new LateCallException($"{code.Name} has no static method {method}");
            LateCall(mod, () => call.Invoke(null, System.Reflection.BindingFlags.DoNotWrapExceptions, null, args, null), shapes, static _ => false);
        }
        finally { context.Unload(); }
        return [new WeakReference(context), new WeakReference(mod)];
    }

    /// <summary>Whether everything <see cref="FromModCode"/> gave is collected: no late call left a reference to it.</summary>
    internal static bool Collected(WeakReference[] left)
    {
        for (var i = 0; i < 20 && Array.Exists(left, w => w.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        return !Array.Exists(left, w => w.IsAlive);
    }

    /// <summary>The refusal a late call may still throw by default: an <see cref="InvalidOperationException"/> that says the
    /// mod has unloaded (the wording of 1.0's kept throws). Nothing else passes: not a tick-thread refusal (a member whose late
    /// check comes after its tick check throws one from a worker shape, which is what a late test must catch), and not the
    /// pre-1.0 "the mod is unloading". A member whose documented kept throw reads otherwise names it in the test's own
    /// <c>refused</c> (<see cref="IsUnloadingRefusal"/> for the "is unloading" one).</summary>
    internal static bool IsKeptRefusal(Exception e) =>
        e is InvalidOperationException && e.Message.Contains("has unloaded", StringComparison.Ordinal);

    /// <summary>A member's documented pre-1.0 refusal of a retired mod's own call, "the mod is unloading" (decision 1 for 1.0
    /// keeps it): an <see cref="InvalidOperationException"/> that says "is unloading", from a shape with that instance on the
    /// thread (<see cref="LateCallShapes.OnTick"/>, <see cref="LateCallShapes.DeadOnWorker"/>). With no mod on the thread
    /// (<see cref="LateCallShapes.NullUnderFlow"/>: the mod's own thread, a timer or an await) no instance is there to be
    /// unloading, and the member answers nothing: such a throw fails there. Never the default: a test passes it as
    /// <c>refused</c> for a member that documents that throw.</summary>
    internal static bool IsUnloadingRefusal(Exception e) =>
        e is InvalidOperationException && e.Message.Contains("is unloading", StringComparison.Ordinal) &&
        _judging != LateCallShapes.NullUnderFlow;

    // The shape whose throw LateCall is judging, for IsUnloadingRefusal (it runs on LateCall's own thread, after the call).
    [ThreadStatic] private static LateCallShapes _judging;

    private static bool Refused(Func<Exception, bool> refused, Exception error, LateCallShapes shape)
    {
        _judging = shape;
        try { return refused(error); }
        finally { _judging = 0; }
    }

    private static Exception? RunOnThisThread(ModContext mod, Action action)
    {
        var previousMod = ModContext.CurrentMod;
        var previousFlow = ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try
        {
            action();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
        finally
        {
            ModContext.CurrentMod = previousMod;
            ModAttribution.Restore(previousFlow);
        }
    }

    private static Exception? RunOnWorker(ModContext mod, Action action, LateCallShapes shape)
    {
        Exception? error = null;
        var worker = new Thread(() =>
        {
            // DeadOnWorker: the dead instance is the thread's mod. NullUnderFlow: no mod on the thread; the flow it was started
            // with (below) is the dead mod's, as for a thread the mod started itself.
            if (shape == LateCallShapes.DeadOnWorker)
            {
                ModAttribution.Enter(mod);
                ModContext.CurrentMod = mod;
            }
            try { action(); }
            catch (Exception e) { error = e; }
            finally { ModContext.CurrentMod = null; }
        }) { IsBackground = true, Name = "kiln late call (" + shape + ")" };
        var previousFlow = ModAttribution.Enter(mod);  // the thread captures the mod's flow
        try { worker.Start(); }
        finally { ModAttribution.Restore(previousFlow); }
        if (!worker.Join(WorkerTimeout))
            throw new LateCallException($"{shape}: the late call of {mod.Info.Id} did not return within {WorkerTimeout.TotalSeconds} s");
        return error;
    }

    private static string Show<T>(T value) => value is null ? "null" : value.ToString() ?? "";
}
