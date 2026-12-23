// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Kiln;

/// <summary>
/// Which mod an any-thread API call belongs to when no mod's callback is running on the calling thread (a mod's own worker
/// thread, a timer, a thread-pool task). <see cref="ModContext.CurrentMod"/> names the mod on the tick thread and in every
/// callback Kiln makes; this is the rest: the code that calls the API, then where that code came from.
/// </summary>
/// <remarks>
/// <para>The first answer is the calling code's own load context (<see cref="Assembly.GetCallingAssembly"/>, taken by the API
/// method itself). It is only as good as the caller's frame, and optimized code drops it: a mod method whose last call is the API
/// (<c>MapCanvas Make() =&gt; Map.DrawCanvas(view)</c>, a <c>Task.Run(() =&gt; Api())</c> lambda) jumps to it, and a small method is
/// copied into its caller. So every API method that asks is <c>NoInlining</c> and has <c>System.Security.DynamicSecurityMethod</c>,
/// which keeps the frame of the code that calls it (CallingAssemblyRuleTests holds that for every one). A member that passes no
/// calling assembly has no such promise, and the walk for a library's code (<see cref="FlowedCaller"/>) can miss a frame there.</para>
/// <para>No frame of the mod's is left in one case: it hands the API itself to the framework as a delegate
/// (<c>names.ForEach(Commands.Remove)</c>, <c>Task.Run(Api)</c>).</para>
/// <para>So when the caller is a framework frame, in order: the nearest mod frame above it (code the framework called on
/// behalf of the mod: <c>Lazy&lt;T&gt;</c>, <c>List.ForEach</c>), then (for a framework frame or any other code outside Kiln's
/// own load context) the mod whose callback this logical thread descends from. That last answer is a
/// <see cref="AsyncLocal{T}"/> Kiln writes where it enters a mod (the host's calls into
/// <c>OnLoad</c>, <c>OnUnload</c>, tick <c>Pre</c> and <c>Post</c>, scheduled work; a Kiln task's segments; a command or
/// config handler; <c>OnBoot</c>), so a <c>Task.Run</c>, a thread or a timer the mod started there carries it with the
/// <see cref="ExecutionContext"/>. It is weak: a long-lived thread of Kiln's own that
/// was started under a mod never keeps that mod's load context alive. Event, game-hook and service dispatchers do not start
/// a flow of their own on the hot path: a worker started in a handler that runs outside any entry falls back to
/// the stack. Inside another mod's entry (an event posted or a hook fired during its tick) the dispatch moves the flow to the
/// handler's mod (<see cref="Within"/>), so that worker never names the mod whose tick it ran in. A service uses
/// <see cref="Capture"/> to keep the thread's mod and the flow together across every handler and restore both on exit.
/// A Kiln handler of its own that runs inside a mod's entry and calls one of these APIs (the game's vibration sounds
/// as rumble) enters <c>null</c> first, or its call would be the mod's.</para>
/// <para>A call that cannot be tied to a mod stays unattributed, as before, and is logged once per API.</para>
/// </remarks>
internal static class ModAttribution
{
    /// <summary>What the flow holds for one mod: a weak handle, so a thread or task that outlives the mod pins nothing.</summary>
    internal sealed class FlowToken(ModContext? mod)
    {
        private readonly WeakReference<ModContext>? _mod = mod is null ? null : new(mod);
        internal ModContext? Mod => _mod is not null && _mod.TryGetTarget(out var m) ? m : null;

        /// <summary>The mod's id, for the late-call log line after its context was collected ("" for Kiln's tokens).</summary>
        internal string Id { get; } = mod?.Info.Id ?? "";

        /// <summary>The mod shares code with others: it exports an assembly, or it uses a mod that may. Only then can another
        /// mod's code run on a thread that carries this flow (<see cref="OtherCode"/>).</summary>
        internal bool SharesCode { get; } = mod is not null && (mod.Info.Exports.Count > 0 || mod.Info.Dependencies.Count > 0);

        // Set when the mod retires or its OnBoot ends (MarkGone): the weak handle cannot answer once the context is collected,
        // and a worker the mod started can outlive that.
        private volatile bool _gone = mod is { Gone: true };
        private volatile bool _bootEnded = mod is { BootEnded: true };

        /// <summary>The mod this flow descends from is <see cref="ModContext.Gone"/> (also after its context was collected).
        /// False for Kiln's own tokens.</summary>
        internal bool Gone => _gone || Mod is { Gone: true };

        /// <summary>The mod was a boot author whose OnBoot returned (also after its context was collected): the late-call line
        /// says so.</summary>
        internal bool BootEnded => _bootEnded || Mod is { BootEnded: true };

        internal void MarkGone(bool bootEnded)
        {
            if (bootEnded) _bootEnded = true;
            _gone = true;
        }
    }

    private static readonly ConditionalWeakTable<ModContext, FlowToken> Tokens = new();
    private static readonly AsyncLocal<FlowToken?> Flowed = new();
    // A Kiln handler inside a mod's entry has no owner. A mod it calls still needs the active entry.
    private static readonly FlowToken KilnHandler = new(null);
    // Sentinel dictionary key inside VariantGroup representing Flowed.Value == null (never stored into Flowed.Value).
    private static readonly FlowToken NoFlow = new(null);

    // Changing an AsyncLocal allocates a new execution context. Spell and combat handlers (and per-mod ticks) can run
    // thousands of times under the same baseline context. Share only contexts that differ by this one token, keyed by
    // the exact immutable context, never by thread or by mod alone. Any other AsyncLocal write starts a different group.
    // The group must die with the last context. A nested weak table keyed by a live mod's token (or the
    // permanent Kiln token) would keep the group's contexts and all their other AsyncLocal values alive.
    private static readonly ConditionalWeakTable<ExecutionContext, VariantGroup> Variants = new();

    private sealed class VariantGroup
    {
        // Shared by workers that inherited the same context. Tokens hold only weak references to mods.
        private readonly Dictionary<FlowToken, ExecutionContext> _contexts = new();

        internal bool TryGet(FlowToken token, [NotNullWhen(true)] out ExecutionContext? context)
        {
            lock (_contexts) return _contexts.TryGetValue(token, out context);
        }

        internal void Cache(FlowToken previous, ExecutionContext current, FlowToken next, ExecutionContext updated)
        {
            lock (_contexts)
            {
                // A long-running worker may see many reloads. Prune on a miss, never on the hot path.
                foreach (var token in _contexts.Keys)
                    if (!ReferenceEquals(token, KilnHandler) && !ReferenceEquals(token, NoFlow) && token.Mod is null) _contexts.Remove(token);
                _contexts.TryAdd(previous, current);
                _contexts.TryAdd(next, updated);
            }
        }
    }

    /// <summary>The cached weak flow token for <paramref name="mod"/> (callers on hot paths like DeliverTick may cache it).</summary>
    internal static FlowToken TokenOf(ModContext mod) => Tokens.GetValue(mod, static m => Made(new FlowToken(m)));

    /// <summary>Tests only (null otherwise): runs on the thread that made a mod's token, after the token read the mod's flags
    /// and before the table holds it, the window <see cref="MarkGone(ModContext)"/> must cover. Runs once per mod, never on a
    /// lookup.</summary>
    internal static Action<FlowToken>? TokenMadeForTests;

    private static FlowToken Made(FlowToken token)
    {
        TokenMadeForTests?.Invoke(token);
        return token;
    }

    /// <summary>Makes <paramref name="mod"/> the mod this logical thread descends from (null: none: Kiln's own code), for work it
    /// starts (<c>Task.Run</c>, threads, timers, await continuations). Returns what was there; pass it to <see cref="Restore"/>
    /// in a <c>finally</c>. Call it where Kiln enters a mod, beside <c>ModContext.CurrentMod = mod</c>.</summary>
    internal static FlowToken? Enter(ModContext? mod) => EnterToken(mod is null ? null : TokenOf(mod));

    /// <summary>Same as <see cref="Enter"/> using a pre-resolved <see cref="FlowToken"/> to skip table lookup.</summary>
    internal static FlowToken? EnterToken(FlowToken? next)
    {
        var previous = Flowed.Value;
        if (ReferenceEquals(previous, next)) return previous;
        SwitchFlow(previous, next);
        return previous;
    }

    /// <summary>Puts back what <see cref="Enter"/> returned.</summary>
    internal static void Restore(FlowToken? previous)
    {
        if (ReferenceEquals(Flowed.Value, previous)) return;
        var target = previous ?? NoFlow;
        if (ExecutionContext.Capture() is { } current &&
            Variants.TryGetValue(current, out var group) && group.TryGet(target, out var original))
            ExecutionContext.Restore(original);
        else
            Flowed.Value = previous;
    }

    private static void SwitchFlow(FlowToken? previous, FlowToken? next)
    {
        if (ExecutionContext.Capture() is not { } current)  // flow suppressed
        {
            Flowed.Value = next;
            return;
        }
        var nextKey = next ?? NoFlow;
        var group = Variants.GetOrCreateValue(current);
        if (group.TryGet(nextKey, out var cached))
        {
            ExecutionContext.Restore(cached);
            return;
        }
        Flowed.Value = next;
        if (ExecutionContext.Capture() is not { } updated) return;
        if (!Variants.TryAdd(updated, group) && Variants.TryGetValue(updated, out var existing) && !ReferenceEquals(existing, group))
        {
            // Clearing Flowed back to null when all other AsyncLocals are null yields the singleton
            // ExecutionContext.Default: join its existing group instead of clobbering its warmed entries.
            group = existing;
            Variants.AddOrUpdate(current, group);
        }
        group.Cache(previous ?? NoFlow, current, nextKey, updated);
    }

    /// <summary>The entry this logical thread runs in, as <see cref="Enter"/> wrote it (null: none). A dispatcher reads it once
    /// before its handlers and passes it to <see cref="Within"/>, then to <see cref="Restore"/> when it is not null.</summary>
    internal static FlowToken? Outer => Flowed.Value;

    /// <summary>A dispatcher (an event, a game hook) runs <paramref name="mod"/>'s handler (null: Kiln's own) while
    /// <paramref name="outer"/> is the entry the thread runs in: an event posted or a hook fired inside another mod's tick. The
    /// flow follows the handler, so a worker it starts never names the mod whose tick it happened to run in (that mod's unload
    /// would retire the worker's registrations, and its <c>PadRumble.StopAll</c> would stop the other's rumble). Writes nothing
    /// when <paramref name="outer"/> is null (no entry: the usual dispatch, the hottest path; a worker started there falls
    /// back to the stack) or already names <paramref name="mod"/>.</summary>
    internal static void Within(FlowToken? outer, ModContext? mod)
    {
        if (outer is null) return;
        var next = mod is null ? KilnHandler : TokenOf(mod);
        var previous = Flowed.Value;
        if (ReferenceEquals(previous, next)) return;
        SwitchFlow(previous, next);
    }

    /// <summary>Hold a published library owner until its synchronous callback returns. For an ordinary
    /// mod or Kiln itself this is an empty scope. A refused listener stays registered for later dispatch.</summary>
    internal static ModLibraries.EventAdmission Admit(ModContext? mod) => new(mod?.Libraries);

    /// <summary>Save once per dispatch. The thread may have no current mod while a worker still carries a flow.
    /// A public callback never inherits a library action. Switch before each callback and restore in a finally
    /// on the same thread, including after a handler changes the synchronization context or throws.</summary>
    internal static Dispatch Capture() => new(ModContext.CurrentMod, Outer, SynchronizationContext.Current, LibraryExecution.Verified);

    internal readonly struct Dispatch(ModContext? caller, FlowToken? flow, SynchronizationContext? sync, bool verified)
    {
        // If the caller was on its own scheduler, move awaits to the handler's scheduler too. Keep unrelated
        // contexts (for example a tool's), and do not install a tick scheduler on an ordinary worker thread.
        internal void SwitchTo(ModContext? mod) =>
            SwitchTo(mod, caller is not null && ReferenceEquals(sync, caller.Scheduler.SynchronizationContext)
                ? mod?.Scheduler.SynchronizationContext : sync);

        internal void SwitchToScheduled(ModContext? mod) => SwitchTo(mod, mod?.Scheduler.SynchronizationContext);

        internal void SwitchTo(ModContext? mod, SynchronizationContext? context)
        {
            if (verified) LibraryExecution.Verified = false;
            Within(flow, mod);
            ModContext.CurrentMod = mod;
            SynchronizationContext.SetSynchronizationContext(LibraryExecution.InObservation ? null : context);
        }

        internal void Restore()
        {
            ModContext.CurrentMod = caller;
            if (flow is not null) ModAttribution.Restore(flow);
            SynchronizationContext.SetSynchronizationContext(sync);
            if (verified) LibraryExecution.Verified = true;
        }
    }

    /// <summary>The mod this logical thread descends from, or null (none, or its context was collected). It may be unloading
    /// or gone: a service checks the call with <see cref="ModContext.LateCall"/> before it acts.</summary>
    internal static ModContext? FlowedMod => Flowed.Value?.Mod;

    /// <summary>This logical thread descends from a mod that is <see cref="ModContext.Gone"/> (retired, or a boot author whose
    /// OnBoot ended), also when that mod's context was collected since: the work runs on a thread, a timer, a <c>Task.Run</c>
    /// or a continuation the mod started and that outlived it. False with no flow, Kiln's own (<see cref="Enter"/> with null),
    /// or a live mod's. One <see cref="AsyncLocal{T}"/> read. A long-lived thread or timer of Kiln's own must therefore start
    /// without a mod's flow (<see cref="WithoutModFlow{T}"/>), or once that mod is gone its own calls would read as late.</summary>
    internal static bool FlowGone => Flowed.Value is { } token && token.Gone;

    /// <summary>A call with no mod on the thread comes from code that is gone: the flow is a gone mod's (<see cref="FlowGone"/>)
    /// and the code that calls is not another, live mod's. A library that starts its thread or timer inside a call of a mod that uses
    /// it (its first use) gives that thread the using mod's flow for good; that mod's unload must not silence the library. One
    /// <see cref="AsyncLocal{T}"/> read while the flow's mod lives.</summary>
    internal static bool CallerGone => FlowGone && OtherCode() is not { Gone: false };

    /// <summary>The mod of a call that nothing but its thread names: the mod whose code runs, when that is another than the one
    /// the logical thread descends from (a library's own thread that first started inside a call of a mod that uses it, or that
    /// mod's handler on the library's thread), else <see cref="FlowedMod"/>. So what a library adds there stays when the mod that
    /// happened to start it unloads. It may be gone, as <see cref="FlowedMod"/> may.</summary>
    internal static ModContext? FlowedCaller => OtherCode() ?? FlowedMod;

    // The nearest mod frame on the stack when it is another mod's than the flow's. Walks the stack only under the flow of a mod
    // that shares code (FlowToken.SharesCode): no other flow can have foreign code on its thread.
    private static ModContext? OtherCode()
    {
        if (Flowed.Value is not { SharesCode: true } token) return null;
        StackFrame[] frames;
        try { frames = new StackTrace(skipFrames: 1, fNeedFileInfo: false).GetFrames(); }
        catch { return null; }
        var limit = Math.Min(frames.Length, 256);
        for (var i = 0; i < limit; i++)
            if (frames[i].GetMethod()?.DeclaringType?.Assembly is { } assembly && ModContext.OwnerOfAssembly(assembly) is { } mod)
                return ReferenceEquals(mod, token.Mod) ? null : mod;
        return null;
    }

    /// <summary>Marks the flow token of <paramref name="mod"/> gone (Retire and EndBoot call it, after the mod's flag flipped),
    /// so <see cref="FlowGone"/> stays true for its workers after its context is collected. It takes the token through
    /// <see cref="TokenOf"/>, not a lookup: a token another thread makes at this moment (a first dispatch to the mod off the
    /// tick) may have read the mod as live before the flag flipped, and the table hands both threads the same token, so this
    /// mark reaches it whichever thread adds it. A token made later reads the flag itself.</summary>
    internal static void MarkGone(ModContext mod) => TokenOf(mod).MarkGone(mod.BootEnded);

    /// <summary>Starts Kiln's own long-lived work (a thread, a timer, a pump task) with no mod's flow: <paramref name="start"/>
    /// runs with the flow switched to none (as <see cref="Enter"/> with null) and the flow is put back after it. What it starts
    /// captures the execution context then, so the work never names the mod whose entry it happened to start in: neither as
    /// <see cref="FlowedMod"/> (which <see cref="Calling"/> attributes a Kiln frame's call to) nor, after that mod unloads, as
    /// a late call (<see cref="FlowGone"/>). Every other async-local value still flows. Use it at a start site that can run
    /// inside a mod's entry (a lazy first use, a static constructor, a service call from a mod); boot-time starts need none.
    /// One-shot work done for the calling mod (a <c>Task.Run</c> whose result the call returns) keeps the mod's flow.</summary>
    internal static T WithoutModFlow<T>(Func<T> start)
    {
        var previous = EnterToken(null);
        try
        {
            return start();
        }
        finally
        {
            Restore(previous);
        }
    }

    /// <summary><see cref="WithoutModFlow{T}"/> for a start that returns nothing (<c>thread.Start()</c>).</summary>
    internal static void WithoutModFlow(Action start)
    {
        var previous = EnterToken(null);
        try
        {
            start();
        }
        finally
        {
            Restore(previous);
        }
    }

    /// <summary><see cref="WithoutModFlow{T}"/> as a scope, for a start method whose whole body starts Kiln's own work:
    /// <c>using var noModFlow = ModAttribution.WithoutModFlow();</c> clears the flow until the method returns (its body
    /// stays in place, for the tests that read a start method's IL).</summary>
    internal static NoModFlowScope WithoutModFlow() => new(EnterToken(null));

    /// <summary>The scope <see cref="WithoutModFlow()"/> returns: disposing it puts the flow back. Dispose once, on the thread
    /// that made it.</summary>
    internal readonly struct NoModFlowScope : IDisposable
    {
        private readonly FlowToken? _previous;

        internal NoModFlowScope(FlowToken? previous) => _previous = previous;

        public void Dispose() => Restore(_previous);
    }

    /// <summary>The mod a call into an any-thread API belongs to when <see cref="ModContext.CurrentMod"/> is null (and the
    /// API's own argument, a delegate, did not name one): the mod of the calling code, then (only when that frame is a
    /// framework frame, so the API was handed over as a delegate) the nearest mod frame above it (<see cref="CodeOf"/>), then the
    /// mod this thread descends from (that last one for any caller but a mod's). Null, and not logged, for Kiln's own caller that no
    /// entry started (code in Kiln.Api's own load context: a call it makes for its own sake names no mod); null and logged once per
    /// <paramref name="api"/> for what none of these name.</summary>
    /// <param name="api">The API as the log says it: <c>Map.DrawCanvas</c>.</param>
    /// <param name="caller">The assembly of the code that called the API: <see cref="Assembly.GetCallingAssembly"/>, taken
    /// in the API method (<c>[MethodImpl(NoInlining), System.Security.DynamicSecurityMethod]</c>), never here.</param>
    internal static ModContext? Calling(string api, Assembly? caller)
    {
        if (caller is not null)
        {
            if ((CodeOf(caller) ?? FlowedCaller) is { } mod) return mod;
            if (KindOf(caller) == AssemblyKind.Kiln) return null;  // Kiln's own call (rumble for a game event, say): nothing to attribute, no failure
        }
        // a gone mod's worker whose context was collected since: no "could not tell" line; the service's LateCall says it
        if (!FlowGone) LogOnce(api);
        return null;
    }

    /// <summary>The mod whose code calls, without the flow of the thread for any code that is there: the mod of
    /// <paramref name="caller"/> (<see cref="Assembly.GetCallingAssembly"/>, taken in the API method). Only for a framework frame
    /// (the mod handed the API itself to the framework as a delegate) is it the nearest mod frame above it, then the mod this
    /// thread descends from. None of Kiln's services hands a member over like that (CallingAssemblyRuleTests), so this never
    /// names a mod for Kiln's own call. Null for Kiln's own code and for code of no loaded mod. Any thread.</summary>
    internal static ModContext? CodeOf(Assembly caller)
    {
        if (ModContext.OwnerOfAssembly(caller) is { } direct) return direct;
        if (KindOf(caller) != AssemblyKind.Framework) return null;
        return (NearestCallerAboveFramework() is { } above ? ModContext.OwnerOfAssembly(above) : null) ?? FlowedCaller;
    }

    /// <summary>For an API that requires the calling mod's own frame. A constructor can leave a callback
    /// and fail before Bind. Its assembly must never inherit a later author's flow. Only Kiln's own
    /// context (including the in-process harness) can stand in for an author through the flow.</summary>
    internal static ModContext? BoundCaller(Assembly caller)
    {
        if (!caller.IsCollectible && KindOf(caller) == AssemblyKind.Framework)
        {
            if (NearestCallerAboveFramework(stopAtCollectible: true) is not { } above) return null;
            caller = above;
        }
        return AssemblyLoadContext.GetLoadContext(caller) == KilnContext ? FlowedMod : ModContext.OwnerOfAssembly(caller);
    }

    // ---- the walk ----

    /// <summary>From the API's frame up, skip Kiln's own frames and then the framework's. For a bound
    /// caller, even a mod assembly named System.* or Microsoft.* must end the walk.</summary>
    private static Assembly? NearestCallerAboveFramework(bool stopAtCollectible = false)
    {
        StackFrame[] frames;
        try { frames = new StackTrace(skipFrames: 1, fNeedFileInfo: false).GetFrames(); }
        catch { return null; }
        var passedKiln = false;
        var limit = Math.Min(frames.Length, 256);
        for (var i = 0; i < limit; i++)
        {
            var assembly = frames[i].GetMethod()?.DeclaringType?.Assembly;
            if (assembly is null) continue;
            var framework = !(stopAtCollectible && assembly.IsCollectible) && KindOf(assembly) == AssemblyKind.Framework;
            if (!passedKiln)
            {
                if (framework) passedKiln = true;  // the API's callers start here
                continue;
            }
            if (framework) continue;
            return assembly;
        }
        return null;
    }

    /// <summary>The assembly is one of Kiln's own services (<c>Kiln.Network</c>, <c>Kiln.Audio</c>, ...), so a call its code
    /// makes with no mod on the thread is Kiln's own, whatever mod this logical thread descends from. False for Kiln.Api:
    /// its task runner and dispatchers can call a member a mod handed over as a delegate, so such a call is the flow's mod's
    /// (<see cref="Calling"/>). False for what only shares Kiln's load context and stands in for a mod (the tests and the
    /// in-process harness).</summary>
    internal static bool IsKilnService(Assembly assembly) =>
        KindOf(assembly) == AssemblyKind.Kiln && ReferenceEquals(Services.GetValue(assembly, static a =>
            a != typeof(ModAttribution).Assembly && a.GetName().Name is { } name && name.StartsWith("Kiln.", StringComparison.Ordinal) &&
            name != "Kiln.TestKit" && !name.EndsWith(".Tests", StringComparison.Ordinal) ? KilnMark : OtherMark), KilnMark);

    /// <summary><see cref="IsKilnService(Assembly)"/> for a delegate handed over: a service's own method or a lambda that
    /// captures nothing. False for a closure, which may hold a mod's delegate.</summary>
    internal static bool IsKilnService(Delegate code) =>
        IsKilnService(code.Method.Module.Assembly) && code.Target?.GetType().Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal) != true;

    private static readonly ConditionalWeakTable<Assembly, object> Services = new();

    private enum AssemblyKind { Other, Framework, Kiln }

    private static readonly object FrameworkMark = new(), KilnMark = new(), OtherMark = new();
    private static readonly ConditionalWeakTable<Assembly, object> Kinds = new();

    private static AssemblyKind KindOf(Assembly assembly)
    {
        var mark = Kinds.GetValue(assembly, static a => Classify(a) switch
        {
            AssemblyKind.Framework => FrameworkMark,
            AssemblyKind.Kiln => KilnMark,
            _ => OtherMark,
        });
        return ReferenceEquals(mark, FrameworkMark) ? AssemblyKind.Framework : ReferenceEquals(mark, KilnMark) ? AssemblyKind.Kiln : AssemblyKind.Other;
    }

    private static AssemblyKind Classify(Assembly assembly)
    {
        // reflection-emit stubs and compiled expressions stand between a caller and the API like the framework's own frames
        if (assembly == typeof(object).Assembly || assembly.IsDynamic) return AssemblyKind.Framework;
        string? name;
        try { name = assembly.GetName().Name; }
        catch { return AssemblyKind.Other; }
        if (name is null) return AssemblyKind.Other;
        if (name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal) ||
            name is "System" or "mscorlib" or "netstandard" or "WindowsBase")
            return AssemblyKind.Framework;
        // Kiln's own and what hosts it (the tests, the harness) share Kiln.Api's load context; a mod's code never does.
        return AssemblyLoadContext.GetLoadContext(assembly) == KilnContext ? AssemblyKind.Kiln : AssemblyKind.Other;
    }

    private static readonly AssemblyLoadContext? KilnContext = AssemblyLoadContext.GetLoadContext(typeof(ModAttribution).Assembly);

    // ---- the log ----

    private static readonly ConcurrentDictionary<string, byte> Logged = new();

    private static void LogOnce(string api)
    {
        if (!Logged.TryAdd(api, 0)) return;
        try
        {
            Backend.Current.Log(0, LogLevel.Warn,
                $"{api}: Kiln could not tell which mod called it (no mod's callback is running on this thread and the calling code is not a " +
                "loaded mod's), so what it registers belongs to no mod and is not removed when a mod unloads. Call it from the mod's own " +
                "code or from a Kiln callback (OnLoad, a tick, an event, a task). Logged once.");
        }
        catch
        {
            // a log line must not fail the call
        }
    }

    // Per mod instance (its flow token: one per context, kept after the context is collected while a worker holds it) the
    // APIs whose late call was logged.
    private static readonly ConditionalWeakTable<FlowToken, ConcurrentDictionary<string, byte>> LoggedLate = new();

    /// <summary>The line of <see cref="ModContext.LateCall"/>, once per mod instance and
    /// <paramref name="api"/>: Kiln's own (owner 0, since the mod's owner is revoked by then), naming the mod, so its author
    /// can find the thread, timer or await that outlived the unload. Never throws.</summary>
    /// <param name="api">The member as the log says it.</param>
    /// <param name="caller">The late caller; null: the gone mod of this logical thread's flow.</param>
    /// <param name="kind">How the line reads: the call did nothing, a dispatcher skipped the mod's code, or the call answered
    /// something that still reads.</param>
    internal static void LogLate(string api, ModContext? caller, LateCallKind kind = LateCallKind.DidNothing)
    {
        try
        {
            var token = caller is not null ? TokenOf(caller) : Flowed.Value;
            if (token is null) return;
            var key = kind == LateCallKind.DidNothing ? api : $"{api}#{kind}";
            if (!LoggedLate.GetValue(token, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal)).TryAdd(key, 0)) return;
            var boot = caller is { BootEnded: true } || (caller is null && token.BootEnded);
            var how = boot ? "after its OnBoot returned" : "after the mod unloaded";
            var id = caller?.Info.Id ?? token.Id;
            // the retired instance itself on the thread: Kiln runs its code as it unloads, so nothing of it outlived anything
            var outlived = caller is { Alive: false } && ReferenceEquals(caller, ModContext.CurrentMod)
                ? "Kiln was still running the mod's code as it unloaded (a Retiring handler, or the rest of a Kiln task). Logged once per API."
                : "Code of the mod outlived it (a thread, a timer, a Task.Run or an await); stop it in OnUnload " +
                  "(docs/kiln/modding/lifecycle.md). Logged once per API.";
            Backend.Current.Log(0, LogLevel.Warn, kind switch
            {
                LateCallKind.Skipped =>
                    $"{id}: its {api} was skipped: Kiln runs no code of a mod {(boot ? "whose OnBoot returned" : "that has unloaded")}. " +
                    "Logged once per API.",
                LateCallKind.StillReads => $"{id}: {api} was called {how}: what it answered still reads, and nothing changes through it. {outlived}",
                _ => $"{id}: {api} was called {how}, so it did nothing. {outlived}",
            });
        }
        catch
        {
            // a log line must not fail the call
        }
    }

    /// <summary>Forgets what was logged, so a test sees the line again.</summary>
    internal static void ForgetLogged()
    {
        Logged.Clear();
        LoggedLate.Clear();
    }
}
