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
/// method itself, which is <c>NoInlining</c>). It is only as good as the caller's frame: in an optimized build a mod method
/// whose last call is the API (<c>MapCanvas Make() =&gt; Map.DrawCanvas(view)</c>, a <c>Task.Run(() =&gt; Api())</c>
/// lambda) is a tail call, and the runtime drops that frame. The caller is then whatever called the method: a framework frame
/// (a delegate invoker, the thread pool) or another mod's code. The stack alone cannot make that right.</para>
/// <para>So when the caller is a framework frame, in order: the nearest mod frame above it (code the framework called on
/// behalf of the mod: <c>Lazy&lt;T&gt;</c>, <c>List.ForEach</c>), then (for a framework frame or any other code outside Kiln's
/// own load context) the mod whose callback this logical thread descends from. That last answer is a
/// <see cref="AsyncLocal{T}"/> Kiln writes where it enters a mod (the host's calls into
/// <c>OnLoad</c>, <c>OnUnload</c>, tick <c>Pre</c> and <c>Post</c>, scheduled work; a Kiln task's segments; a command or
/// config handler; <c>OnBoot</c>), so a <c>Task.Run</c>, a thread or a timer the mod started there carries it with the
/// <see cref="ExecutionContext"/>, whatever the JIT did to the mod's frames. It is weak: a long-lived thread of Kiln's own that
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
    }

    private static readonly ConditionalWeakTable<ModContext, FlowToken> Tokens = new();
    private static readonly AsyncLocal<FlowToken?> Flowed = new();
    // A Kiln handler inside a mod's entry has no owner. A mod it calls still needs the active entry.
    private static readonly FlowToken KilnHandler = new(null);
    // Sentinel dictionary key inside VariantGroup representing Flowed.Value == null (distinct from KilnHandler).
    private static readonly FlowToken NoFlow = new(null);

    // Changing an AsyncLocal allocates a new execution context. Mod ticks, spell and combat handlers can run thousands
    // of times under the same ambient context. Share only contexts that differ by this one token, keyed by the exact
    // immutable context, never by thread or by mod alone. Any other AsyncLocal write starts a different group.
    // The group must die with the last context. A nested weak table keyed by a live mod's token (or a
    // permanent sentinel token) would keep the group's contexts and all their other AsyncLocal values alive.
    private static readonly ConditionalWeakTable<ExecutionContext, VariantGroup> Variants = new();

    private sealed class VariantGroup
    {
        // Shared by workers that inherited the same context. Immutable snapshot swapped on cold miss so
        // hot-path TryGet lookups are completely lock-free and allocation-free. Tokens hold only weak refs to mods.
        private Dictionary<FlowToken, ExecutionContext>? _contexts;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGet(FlowToken token, [NotNullWhen(true)] out ExecutionContext? context)
        {
            var map = Volatile.Read(ref _contexts);
            if (map is not null) return map.TryGetValue(token, out context);
            context = null;
            return false;
        }

        internal void Cache(FlowToken previous, ExecutionContext current, FlowToken next, ExecutionContext updated)
        {
            lock (this)
            {
                var old = _contexts;
                if (old is not null && old.ContainsKey(previous) && old.ContainsKey(next)) return;
                var fresh = new Dictionary<FlowToken, ExecutionContext>((old?.Count ?? 0) + 2, ReferenceEqualityComparer.Instance);
                if (old is not null)
                {
                    // A long-running worker may see many reloads. Prune on a miss, never on the hot path.
                    foreach (var (token, ec) in old)
                        if (ReferenceEquals(token, KilnHandler) || ReferenceEquals(token, NoFlow) || token.Mod is not null)
                            fresh[token] = ec;
                }
                fresh.TryAdd(previous, current);
                fresh.TryAdd(next, updated);
                Volatile.Write(ref _contexts, fresh);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static FlowToken TokenFor(ModContext mod) =>
        Tokens.TryGetValue(mod, out var token) ? token : Tokens.GetValue(mod, static m => new FlowToken(m));

    private static void SwitchFlow(FlowToken? previous, FlowToken next)
    {
        if (ExecutionContext.Capture() is not { } current)  // flow suppressed
        {
            Flowed.Value = next;
            return;
        }
        if (Variants.TryGetValue(current, out var group))
        {
            if (group.TryGet(next, out var cached))
            {
                ExecutionContext.Restore(cached);
                return;
            }
        }
        else
        {
            group = Variants.GetOrCreateValue(current);
            if (group.TryGet(next, out var cached))
            {
                ExecutionContext.Restore(cached);
                return;
            }
        }
        Flowed.Value = next;
        var updated = ExecutionContext.Capture()!;
        Variants.AddOrUpdate(updated, group);
        group.Cache(previous ?? NoFlow, current, next, updated);
    }

    /// <summary>Makes <paramref name="mod"/> the mod this logical thread descends from (null: none: Kiln's own code), for work it
    /// starts (<c>Task.Run</c>, threads, timers, await continuations). Returns what was there; pass it to <see cref="Restore"/>
    /// in a <c>finally</c>. Call it where Kiln enters a mod, beside <c>ModContext.CurrentMod = mod</c>.</summary>
    internal static FlowToken? Enter(ModContext? mod)
    {
        var previous = Flowed.Value;
        var next = mod is null ? null : TokenFor(mod);
        if (!ReferenceEquals(previous, next))
        {
            if (next is null) Restore(null);
            else SwitchFlow(previous, next);
        }
        return previous;
    }

    /// <summary>Puts back what <see cref="Enter"/> returned.</summary>
    internal static void Restore(FlowToken? previous)
    {
        if (ReferenceEquals(Flowed.Value, previous)) return;
        if (ExecutionContext.Capture() is { } current &&
            Variants.TryGetValue(current, out var group) &&
            group.TryGet(previous ?? NoFlow, out var original))
            ExecutionContext.Restore(original);
        else
            Flowed.Value = previous;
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
        var next = mod is null ? KilnHandler : TokenFor(mod);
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
            var target = LibraryExecution.InObservation ? null : context;
            if (!ReferenceEquals(SynchronizationContext.Current, target))
                SynchronizationContext.SetSynchronizationContext(target);
        }

        internal void Restore()
        {
            ModContext.CurrentMod = caller;
            if (flow is not null) ModAttribution.Restore(flow);
            if (!ReferenceEquals(SynchronizationContext.Current, sync))
                SynchronizationContext.SetSynchronizationContext(sync);
            if (verified) LibraryExecution.Verified = true;
        }
    }

    /// <summary>The mod this logical thread descends from, or null (none, or its context is gone). It may be unloading or
    /// unloaded: the API then refuses as it does for any call of an unloading mod.</summary>
    internal static ModContext? FlowedMod => Flowed.Value?.Mod;

    /// <summary>The mod a call into an any-thread API belongs to when <see cref="ModContext.CurrentMod"/> is null (and the
    /// API's own argument, a delegate, did not name one): the mod of the calling code, then (only when that frame is a
    /// framework frame, so the caller's own is gone) the nearest mod frame above it, then the mod this thread descends
    /// from (that last one for any caller but a mod's: Kiln's own code in between, such as a task runner, is where a lost mod
    /// frame leaves it). Null, and not logged, for Kiln's own caller that no entry started (code in Kiln.Api's own load context:
    /// a call it makes for its own sake names no mod); null and logged once per <paramref name="api"/> for what none of these
    /// name.</summary>
    /// <param name="api">The API as the log says it: <c>Map.DrawCanvas</c>.</param>
    /// <param name="caller">The assembly of the code that called the API: <see cref="Assembly.GetCallingAssembly"/>, taken
    /// in the API method (<c>[MethodImpl(NoInlining)]</c>), never here.</param>
    internal static ModContext? Calling(string api, Assembly? caller)
    {
        if (caller is not null)
        {
            if (ModContext.OwnerOfAssembly(caller) is { } direct) return direct;
            var kind = KindOf(caller);
            if (kind == AssemblyKind.Framework && NearestModAboveFramework() is { } above) return above;
            if (FlowedMod is { } flowed) return flowed;
            if (kind == AssemblyKind.Kiln) return null;  // Kiln's own call (rumble for a game event, say): nothing to attribute, no failure
        }
        LogOnce(api);
        return null;
    }

    // ---- the walk ----

    /// <summary>From the API's frame up: leaves Kiln's own frames, then the framework's, and answers the mod of the first frame
    /// after them, or null when that frame (or the stack's end) is not a mod's. A mod frame lost to a tail call leaves the
    /// framework's frames that the thread started from or the mod's own caller above it.</summary>
    private static ModContext? NearestModAboveFramework()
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
            var framework = KindOf(assembly) == AssemblyKind.Framework;
            if (!passedKiln)
            {
                if (framework) passedKiln = true;  // the API's callers start here
                continue;
            }
            if (framework) continue;
            return ModContext.OwnerOfAssembly(assembly);
        }
        return null;
    }

    private enum AssemblyKind { Other, Framework, Kiln }

    private static readonly object FrameworkMark = new(), KilnMark = new(), OtherMark = new();
    private static readonly ConditionalWeakTable<Assembly, object> Kinds = new();

    private static AssemblyKind KindOf(Assembly assembly)
    {
        if (!Kinds.TryGetValue(assembly, out var mark))
        {
            mark = Kinds.GetValue(assembly, static a => Classify(a) switch
            {
                AssemblyKind.Framework => FrameworkMark,
                AssemblyKind.Kiln => KilnMark,
                _ => OtherMark,
            });
        }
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

    /// <summary>Forgets what was logged, so a test sees the line again.</summary>
    internal static void ForgetLogged() => Logged.Clear();
}
