// SPDX-License-Identifier: MIT
// Which mod an any-thread API names when no mod's callback runs on the calling thread (ModAttribution, 33.4): the calling
// code's load context; the nearest mod frame above a framework frame (a delegate invoker, Lazy, List.ForEach: the caller's
// own frame is gone or hidden); the mod whose entry the logical thread descends from, which survives a tail call in an optimized
// build because it does not read the stack at all (Task.Run, threads, await). What Kiln's own entries write, that the flow
// is weak, and that a call nothing names stays unattributed and is logged once per API. Nothing here depends on what the JIT
// did to a frame: the fixtures lose theirs by calling through reflection.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Xunit;

#pragma warning disable xUnit1031, xUnit1051

namespace Kiln.Api.Tests;

/// <summary>Code loaded again in a test load context, standing in for a mod.</summary>
public static class AttributionWork
{
    /// <summary>An any-thread API as every one of them names its caller's mod.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ModContext? Api() => ModAttribution.Calling("Test.Api", Assembly.GetCallingAssembly());

    /// <summary>The mod's own frame, kept: more follows the call.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static ModContext? Direct()
    {
        var mod = Api();
        return mod;
    }

    /// <summary>The mod's frame, kept, calling the API through the framework (<c>Lazy&lt;T&gt;</c>): the caller the API sees is
    /// the framework's, and the mod's frame is further up.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static ModContext? ThroughTheFramework()
    {
        var lazy = new Lazy<ModContext?>(Api);
        return lazy.Value;
    }

    /// <summary>A method that is only a call of the API: the last call, so a tail call in an optimized build and no frame of its
    /// own there.</summary>
    public static ModContext? OnlyTheCall() => Api();
}

public sealed class ModAttributionTests : IDisposable
{
    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly Capture _log = new();
    private readonly List<AssemblyLoadContext> _loads = [];

    public ModAttributionTests()
    {
        Backend.Current = _log;
        ModAttribution.ForgetLogged();
        HostAccess.Current = null;  // an earlier test on this thread may have left a host entry; no mod runs here
    }

    public void Dispose()
    {
        Backend.Current = _previousBackend;
        ModAttribution.ForgetLogged();
        foreach (var load in _loads) load.Unload();
    }

    private sealed class Capture : IKilnBackend
    {
        public readonly List<(LogLevel Level, string Text)> Lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { lock (Lines) Lines.Add((level, text)); }
        public nint Service(string name, uint minVersion) => 0;
    }

    private static ModContext NewMod(string id, ulong owner) => HostAccess.CreateContext(new ModInfo(id, id, "1.0", "."), owner, ".");

    private MethodInfo Load(ModContext mod, string method)
    {
        var load = new AssemblyLoadContext("attribution-" + mod.Info.Id, isCollectible: true);
        _loads.Add(load);
        var code = load.LoadFromAssemblyPath(typeof(AttributionWork).Assembly.Location);
        ModContext.Remember(code, mod);
        return code.GetType(typeof(AttributionWork).FullName!)!.GetMethod(method)!;
    }

    // The API handed to the framework as a delegate: the thread pool (or a timer) calls it with no frame of the mod's in
    // between, as it calls a lambda whose only call is the API (a tail call in a Release build).
    private static readonly Func<ModContext?> ApiFromThePool = AttributionWork.Api;

    private string[] Warnings() { lock (_log.Lines) return _log.Lines.Where(l => l.Level == LogLevel.Warn).Select(l => l.Text).ToArray(); }

    [Fact]
    public void The_calling_codes_load_context_names_its_mod()
    {
        var mod = NewMod("direct", 11);
        Assert.Same(mod, (ModContext?)Load(mod, nameof(AttributionWork.Direct)).Invoke(null, null));
        Assert.Empty(Warnings());
    }

    [Fact]
    public void The_nearest_mod_frame_above_a_framework_frame_names_the_mod()
    {
        // Api's caller is Lazy (a framework frame), no flow anywhere: the mod's own frame is what is left.
        var mod = NewMod("above", 12);
        Assert.Same(mod, (ModContext?)Load(mod, nameof(AttributionWork.ThroughTheFramework)).Invoke(null, null));
        Assert.Empty(Warnings());
    }

    [Fact]
    public async Task A_frame_that_is_gone_names_the_mod_the_work_descends_from()
    {
        // The worker's own frame is not on the stack and no mod's code is above it: only the flow can say whose it is.
        var mod = NewMod("flow", 15);
        Task<ModContext?> work;
        var entry = HostAccess.Current;
        HostAccess.Current = mod;  // the host enters the mod's OnLoad, tick handler or scheduled work
        try { work = Task.Run(ApiFromThePool); }
        finally { HostAccess.Current = entry; }
        Assert.Same(mod, await work);
        Assert.Empty(Warnings());
        // what starts after the entry left has no mod
        Assert.Null(await Task.Run(ApiFromThePool));
    }

    [Fact]
    public async Task A_thread_and_a_timer_started_in_the_entry_carry_it_too()
    {
        var mod = NewMod("flow-thread", 16);
        var fromThread = new TaskCompletionSource<ModContext?>();
        var fromTimer = new TaskCompletionSource<ModContext?>();
        Timer? timer = null;
        var entry = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            new Thread(() => fromThread.SetResult(AttributionWork.Api())).Start();
            timer = new Timer(_ => fromTimer.TrySetResult(AttributionWork.Api()), null, 1, Timeout.Infinite);
        }
        finally { HostAccess.Current = entry; }
        using (timer)
        {
            Assert.Same(mod, await fromThread.Task);
            Assert.Same(mod, await fromTimer.Task);
        }
    }

    [Fact]
    public async Task Warm_enter_and_restore_stay_allocation_free_and_preserve_nested_and_async_attribution()
    {
        var a = NewMod("enter-a", 91);
        var b = NewMod("enter-b", 92);
        var tokenA = ModAttribution.TokenOf(a);
        var tokenB = ModAttribution.TokenOf(b);

        // Warm the variant group for both mods and nested transitions.
        for (var pass = 0; pass < 3; pass++)
        {
            var outer = ModAttribution.EnterToken(tokenA);
            try
            {
                Assert.Same(a, ModAttribution.FlowedMod);
                var inner = ModAttribution.Enter(b);
                try { Assert.Same(b, ModAttribution.FlowedMod); }
                finally { ModAttribution.Restore(inner); }
                Assert.Same(a, ModAttribution.FlowedMod);
            }
            finally { ModAttribution.Restore(outer); }
            Assert.Null(ModAttribution.FlowedMod);
        }

        // Steady per-tick Enter/Restore must allocate 0 bytes.
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            var prevA = ModAttribution.EnterToken(tokenA);
            ModAttribution.Restore(prevA);
            var prevB = ModAttribution.EnterToken(tokenB);
            var nested = ModAttribution.Enter(a);
            ModAttribution.Restore(nested);
            ModAttribution.Restore(prevB);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Null(ModAttribution.FlowedMod);

        // Async work started under warm EnterToken(tokenA) still flows attribution to mod A.
        Task<ModContext?> work;
        var prev = ModAttribution.EnterToken(tokenA);
        try { work = Task.Run(ApiFromThePool); }
        finally { ModAttribution.Restore(prev); }
        Assert.Same(a, await work);
        Assert.Null(ModAttribution.FlowedMod);

        // Unrelated AsyncLocal mutated inside Enter is preserved on Restore.
        var unrelated = new AsyncLocal<string?>();
        unrelated.Value = "before";
        var p2 = ModAttribution.EnterToken(tokenA);
        try
        {
            Assert.Equal("before", unrelated.Value);
            unrelated.Value = "after";
        }
        finally { ModAttribution.Restore(p2); }
        Assert.Null(ModAttribution.FlowedMod);
        Assert.Equal("after", unrelated.Value);
        unrelated.Value = null;

        // Clearing an unrelated AsyncLocal inside Enter and then entering null on a clean thread (yielding
        // ExecutionContext.Default) must not evict ExecutionContext.Default's warmed variant group.
        long clearAlloc = -1;
        Exception? clearErr = null;
        using (ExecutionContext.SuppressFlow())
        {
            var t = new Thread(() =>
            {
                try
                {
                    // Warm ExecutionContext.Default with tokenA and tokenB.
                    for (var pass = 0; pass < 2; pass++)
                    {
                        var pa = ModAttribution.EnterToken(tokenA);
                        ModAttribution.Restore(pa);
                        var pb = ModAttribution.EnterToken(tokenB);
                        ModAttribution.Restore(pb);
                    }
                    // Dirty EC with an unrelated AsyncLocal, clear it inside Enter, then Enter(null) -> ExecutionContext.Default.
                    unrelated.Value = "temp";
                    var pTemp = ModAttribution.EnterToken(tokenA);
                    try
                    {
                        unrelated.Value = null;
                        var pNull = ModAttribution.Enter(null);
                        try { Assert.Null(ModAttribution.FlowedMod); }
                        finally { ModAttribution.Restore(pNull); }
                        Assert.Same(a, ModAttribution.FlowedMod);
                    }
                    finally { ModAttribution.Restore(pTemp); }
                    Assert.Null(ModAttribution.FlowedMod);
                    var b0 = GC.GetAllocatedBytesForCurrentThread();
                    var warmCheck = ModAttribution.EnterToken(tokenB);
                    ModAttribution.Restore(warmCheck);
                    clearAlloc = GC.GetAllocatedBytesForCurrentThread() - b0;
                }
                catch (Exception ex) { clearErr = ex; }
            });
            t.Start();
            Assert.True(t.Join(TimeSpan.FromSeconds(5)));
        }
        Assert.Null(clearErr);
        Assert.Equal(0, clearAlloc);

        // Flow suppression is respected during Enter/Restore.
        using (ExecutionContext.SuppressFlow())
        {
            var p3 = ModAttribution.EnterToken(tokenB);
            try
            {
                Assert.Same(b, ModAttribution.FlowedMod);
                Assert.True(ExecutionContext.IsFlowSuppressed());
            }
            finally { ModAttribution.Restore(p3); }
            Assert.Null(ModAttribution.FlowedMod);
            Assert.True(ExecutionContext.IsFlowSuppressed());
        }
        GC.KeepAlive(a);
        GC.KeepAlive(b);
    }

    [Fact]
    public async Task An_await_continuation_started_in_the_entry_carries_it_off_the_tick()
    {
        var mod = NewMod("flow-await", 17);
        Task<ModContext?> work;
        var entry = HostAccess.Current;
        HostAccess.Current = mod;
        try { work = AwaitThenCall(); }
        finally { HostAccess.Current = entry; }
        Assert.Same(mod, await work);

        static async Task<ModContext?> AwaitThenCall()
        {
            await Task.Delay(1).ConfigureAwait(false);  // resumes on a pool thread, as a mod's own async code does
            return AttributionWork.Api();
        }
    }

    [Fact]
    public void Kilns_entry_points_that_run_a_mod_write_the_flow_and_put_it_back()
    {
        var mod = NewMod("entries", 18);
        var other = NewMod("entries-other", 19);
        Assert.Null(ModAttribution.FlowedMod);
        ModContext? inside = null, nested = null, after = null;
        Assert.True(ModInvoke.Run(mod, () =>
        {
            inside = ModAttribution.FlowedMod;
            ModInvoke.Run(other, () => nested = ModAttribution.FlowedMod, "nested");
            after = ModAttribution.FlowedMod;
        }, "outer"));
        Assert.Same(mod, inside);
        Assert.Same(other, nested);
        Assert.Same(mod, after);
        Assert.Null(ModAttribution.FlowedMod);
    }

    [Fact]
    public void Without_any_of_them_the_call_is_unattributed_and_logged_once_per_api()
    {
        Assert.Null(Task.Run(ApiFromThePool).GetAwaiter().GetResult());
        Assert.Null(Task.Run(ApiFromThePool).GetAwaiter().GetResult());
        var lines = Warnings();
        var one = Assert.Single(lines);
        Assert.StartsWith("Test.Api: Kiln could not tell which mod called it", one);
        Assert.Contains("not removed when a mod unloads", one);
        Assert.Null(ModAttribution.Calling("Test.Other", typeof(object).Assembly));  // another API logs its own line
        Assert.Equal(2, Warnings().Length);
        ModAttribution.ForgetLogged();
        Assert.Null(Task.Run(ApiFromThePool).GetAwaiter().GetResult());
        Assert.Equal(3, Warnings().Length);
    }

    [Fact]
    public void Kilns_own_caller_is_not_a_failure_and_is_not_logged()
    {
        Assert.Null(AttributionWork.Api());  // this test's own code: Kiln's load context, no entry, nothing to name
        Assert.Null(ModAttribution.Calling("Test.Kiln", typeof(ModAttribution).Assembly));
        Assert.Null(ModAttribution.Calling("Test.Kiln", typeof(ModAttributionTests).Assembly));
        Assert.Empty(Warnings());
    }

    [Fact]
    public void The_calling_code_wins_over_the_flow()
    {
        // Mod A's entry is on this logical thread, and mod B's own code makes the call: B is the caller.
        var a = NewMod("wins-a", 20);
        var b = NewMod("wins-b", 21);
        var direct = Load(b, nameof(AttributionWork.Direct));
        var previous = ModAttribution.Enter(a);
        try { Assert.Same(b, (ModContext?)direct.Invoke(null, null)); }
        finally { ModAttribution.Restore(previous); }
    }

    [Fact]
    public void A_flow_that_names_a_retired_mod_still_names_it()
    {
        // A worker that outlives its mod gets the mod's own refusal ("the mod is unloading"), not a registration that stays.
        var mod = NewMod("retired", 22);
        var previous = ModAttribution.Enter(mod);
        try
        {
            mod.Retire();
            var named = AttributionWork.Api();
            Assert.Same(mod, named);
            Assert.False(named!.Alive);
        }
        finally { ModAttribution.Restore(previous); }
    }

    [Fact]
    public void The_flow_holds_its_mod_weakly()
    {
        // A thread of Kiln's own that was started under a mod and lives on must not keep the mod's context (and its load context).
        var (weak, thread, release, result) = StartHeldThread();
        for (var i = 0; i < 10 && weak.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        try { Assert.False(weak.IsAlive); }
        finally
        {
            release.Set();
            thread.Join();
        }
        Assert.True(result.Value);  // the thread's own read: the mod is gone, the flow names nothing
    }

    private sealed class Box { public volatile bool Value; }

    [Fact]
    public void A_warm_dispatch_does_not_keep_a_retired_handler_alive()
    {
        var previous = ModAttribution.Enter(NewMod("long-lived-entry", 24));
        try
        {
            var weak = DispatchRetiredHandler();
            for (var i = 0; i < 10 && weak.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            Assert.False(weak.IsAlive);
        }
        finally { ModAttribution.Restore(previous); }
    }

    [Fact]
    public void Warm_dispatch_stays_allocation_free_with_many_owners()
    {
        var entry = NewMod("entry", 80);
        var listeners = Enumerable.Range(1, 70).Select(i => NewMod($"listener-{i}", (ulong)i)).ToArray();
        var previous = ModAttribution.Enter(entry);
        try
        {
            var dispatch = ModAttribution.Capture();
            long before = 0;
            for (var pass = 0; pass < 5; ++pass)
            {
                if (pass == 4) before = GC.GetAllocatedBytesForCurrentThread();
                try { foreach (var mod in listeners) dispatch.SwitchTo(mod); }
                finally { dispatch.Restore(); }
            }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Same(entry, ModAttribution.FlowedMod);
            GC.KeepAlive(listeners);
        }
        finally { ModAttribution.Restore(previous); }
    }

    [Fact]
    public void A_finished_entry_releases_cached_variant_contexts_even_while_mods_stay_loaded()
    {
        var outer = NewMod("stay-loaded-entry", 26);
        var handler = NewMod("stay-loaded-handler", 27);
        var payload = new AsyncLocal<object?>();
        var (weakModEntry, weakKilnEntry) = DispatchFinishedEntries(outer, handler, payload);
        for (var i = 0; i < 10 && (weakModEntry.IsAlive || weakKilnEntry.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(weakModEntry.IsAlive);
        Assert.False(weakKilnEntry.IsAlive);
        GC.KeepAlive(outer);
        GC.KeepAlive(handler);
        GC.KeepAlive(payload);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference ModEntry, WeakReference KilnEntry) DispatchFinishedEntries(
        ModContext outer, ModContext handler, AsyncLocal<object?> payload)
    {
        WeakReference Run(ModContext? target)
        {
            var box = new object();
            payload.Value = box;
            var previous = ModAttribution.Enter(outer);
            try
            {
                var scope = ModAttribution.Capture();
                try { scope.SwitchTo(target); }
                finally { scope.Restore(); }
            }
            finally
            {
                ModAttribution.Restore(previous);
                payload.Value = null;
            }
            return new WeakReference(box);
        }
        return (Run(handler), Run(null));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DispatchRetiredHandler()
    {
        var handler = NewMod("weak-service", 25);
        for (var i = 0; i < 2; ++i)
        {
            var outer = ModAttribution.Capture();
            try { outer.SwitchTo(handler); Assert.Same(handler, ModAttribution.FlowedMod); }
            finally { outer.Restore(); }
        }
        handler.Retire();
        return new WeakReference(handler);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Weak, Thread Thread, ManualResetEventSlim Release, Box Result) StartHeldThread()
    {
        var mod = NewMod("weak-flow", 23);
        var started = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var result = new Box();
        var previous = ModAttribution.Enter(mod);
        Thread thread;
        try
        {
            thread = new Thread(() =>
            {
                started.Set();
                release.Wait();
                result.Value = ModAttribution.FlowedMod is null;
            });
            thread.Start();
        }
        finally { ModAttribution.Restore(previous); }
        started.Wait();
        return (new WeakReference(mod), thread, release, result);
    }
}

public sealed class ModAttributionTaskTests : TaskTest
{
    [Fact]
    public void A_task_segment_writes_the_flow_for_the_work_it_starts_and_puts_it_back()
    {
        var mod = NewMod("alpha");
        ModContext? seen = null, inSegment = null;
        var task = mod.Tasks.Run("starts-work", ctx =>
        {
            inSegment = ModAttribution.FlowedMod;
            seen = Task.Run(() => ModAttribution.FlowedMod).Result;  // raw Task.Run: the scope is gone, the flow is not
        });
        Ended(task);
        Assert.Equal(KilnTaskState.Completed, task.State);
        Assert.Same(mod, inSegment);
        Assert.Same(mod, seen);
        Assert.Null(ModAttribution.FlowedMod);  // the test's own thread never had one
        // Pool.Leaks (checked at the end) is empty: every dispatch restored its thread
    }
}

public sealed class ModAttributionDispatchTests : KilnTest
{
    // The API handed to the thread pool as a delegate: no frame of the handler's mod above it, only the flow can name it.
    private static readonly Func<ModContext?> ApiFromThePool = AttributionWork.Api;

    // Mod A's tick posts an event (or the game function it called fires a hook) that mod B and Kiln handle. A worker B's handler
    // starts is B's, Kiln's handler's is no mod's: neither is A's, whose unload would otherwise retire what B's worker made.
    [Fact]
    public void A_handler_inside_another_mods_entry_hands_its_workers_its_own_mod()
    {
        var (fromB, fromKiln, flowAfter) = PostInsideAnEntry(() => Events.Post(new PingEvent()));
        Assert.Equal("post-b", fromB?.Info.Id);
        Assert.Null(fromKiln);
        Assert.Equal("post-a", flowAfter?.Info.Id);  // put back for the rest of A's tick
    }

    [Fact]
    public void The_main_threads_dispatch_does_the_same()
    {
        var (fromB, fromKiln, flowAfter) = PostInsideAnEntry(() => ClientEvents.Dispatch(new PingEvent()));
        Assert.Equal("post-b", fromB?.Info.Id);
        Assert.Null(fromKiln);
        Assert.Equal("post-a", flowAfter?.Info.Id);
    }

    [Fact]
    public void A_nested_chat_callback_restores_the_outer_flow_after_an_exception()
    {
        var outer = NewMod("chat-outer");
        var handler = NewMod("chat-handler");
        Task<ModContext?>? owned = null, internalCall = null, inherited = null;
        As(outer, () =>
        {
            Assert.False(ModCalls.Try(handler, () =>
            {
                owned = Task.Run(ApiFromThePool);
                throw new InvalidOperationException("handler failed");
            }, out var error));
            Assert.IsType<InvalidOperationException>(error);
            Assert.Same(outer, ModContext.CurrentMod);
            Assert.Same(outer, ModAttribution.FlowedMod);
            Assert.True(ModCalls.Try(null, () => internalCall = Task.Run(ApiFromThePool), out _, asKiln: true));
            Assert.True(ModCalls.Try(null, () => inherited = Task.Run(ApiFromThePool), out _));
            Assert.Same(outer, ModAttribution.FlowedMod);
        });
        Assert.Same(handler, owned!.GetAwaiter().GetResult());
        Assert.Null(internalCall!.GetAwaiter().GetResult());
        Assert.Same(outer, inherited!.GetAwaiter().GetResult());
    }

    [Fact]
    public void A_service_on_a_worker_restores_the_flow_even_when_the_threads_mod_is_null()
    {
        var origin = NewMod("worker-origin");
        var handler = NewMod("worker-handler");
        Task? worker = null;
        As(origin, () => worker = Task.Run(() =>
        {
            Assert.Null(ModContext.CurrentMod);
            Assert.Same(origin, ModAttribution.FlowedMod);
            var outer = ModAttribution.Capture();
            try
            {
                outer.SwitchTo(null);
                Assert.Null(ModAttribution.FlowedMod);
                outer.SwitchTo(handler);  // the next handler still descends from an active entry
                Assert.Same(handler, ModContext.CurrentMod);
                Assert.Same(handler, ModAttribution.FlowedMod);
            }
            finally { outer.Restore(); }
            Assert.Null(ModContext.CurrentMod);
            Assert.Same(origin, ModAttribution.FlowedMod);
        }));
        worker!.GetAwaiter().GetResult();
    }

    [Fact]
    public void Repeated_dispatches_preserve_other_async_locals_and_flow_suppression()
    {
        var origin = NewMod("ambient-origin");
        var handler = NewMod("ambient-handler");
        var unrelated = new AsyncLocal<string?>();
        As(origin, () =>
        {
            unrelated.Value = "first";
            for (int i = 0; i < 3; ++i)
            {
                var outer = ModAttribution.Capture();
                try
                {
                    outer.SwitchTo(handler);
                    Assert.Equal(i < 2 ? "first" : "second", unrelated.Value);
                    Assert.Same(handler, ModAttribution.FlowedMod);
                    if (i == 1) unrelated.Value = "second";
                }
                finally { outer.Restore(); }
                Assert.Same(origin, ModAttribution.FlowedMod);
                Assert.Equal(i == 0 ? "first" : "second", unrelated.Value);
            }
            using (ExecutionContext.SuppressFlow())
            {
                var outer = ModAttribution.Capture();
                try
                {
                    outer.SwitchTo(handler);
                    Assert.Same(handler, ModAttribution.FlowedMod);
                    Assert.True(ExecutionContext.IsFlowSuppressed());
                    // A synchronously awaited task can inline on this thread, where the token is still present.
                    ModContext? inherited = handler;
                    var worker = new Thread(() => inherited = ModAttribution.FlowedMod);
                    worker.Start();
                    Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
                    Assert.Null(inherited);
                }
                finally { outer.Restore(); }
                Assert.True(ExecutionContext.IsFlowSuppressed());
            }
            Assert.Same(origin, ModAttribution.FlowedMod);
            unrelated.Value = null;
        });
    }

    [Fact]
    public void Service_dispatch_suspends_verified_library_authority_and_restores_it()
    {
        var outer = NewMod("lib-outer");
        var other = NewMod("lib-other");
        var prevVerified = LibraryExecution.Verified;
        bool directVerified = true, otherVerified = true, deputyVerified = true, afterDeputyVerified = true;
        bool inheritedVerified = true, kilnLangVerified = true;
        ModContext? kilnLangMod = outer, kilnLangFlow = outer;
        As(outer, () =>
        {
            LibraryExecution.Verified = true;
            try
            {
                // Same-mod service callback must not borrow the outer verified library frame.
                var scope = ModAttribution.Capture();
                try
                {
                    scope.SwitchTo(outer);
                    directVerified = LibraryExecution.Verified;
                }
                finally { scope.Restore(); }
                Assert.True(LibraryExecution.Verified);

                // Confused deputy: outer -> other -> outer must stay unverified throughout and restore on exit.
                var outerScope = ModAttribution.Capture();
                try
                {
                    outerScope.SwitchTo(other);
                    otherVerified = LibraryExecution.Verified;
                    var innerScope = ModAttribution.Capture();
                    try
                    {
                        innerScope.SwitchTo(outer);
                        deputyVerified = LibraryExecution.Verified;
                    }
                    finally { innerScope.Restore(); }
                    afterDeputyVerified = LibraryExecution.Verified;
                }
                finally { outerScope.Restore(); }
                Assert.True(LibraryExecution.Verified);

                // Inherited chat callback (null mod, asKiln: false) must still strip library authority.
                Assert.True(ModCalls.Try(null, () => inheritedVerified = LibraryExecution.Verified, out _));
                Assert.True(LibraryExecution.Verified);

                // A Kiln-owned KilnLanguage.Changed handler must not inherit the outer mod or its library authority.
                KilnLanguage.ResetForTests();
                try
                {
                    var saved = HostAccess.Current;
                    HostAccess.Current = null;
                    try
                    {
                        KilnLanguage.Changed += () =>
                        {
                            kilnLangMod = ModContext.CurrentMod;
                            kilnLangFlow = ModAttribution.FlowedMod;
                            kilnLangVerified = LibraryExecution.Verified;
                        };
                    }
                    finally { HostAccess.Current = saved; }
                    KilnLanguage.Raise();
                }
                finally { KilnLanguage.ResetForTests(); }
                Assert.True(LibraryExecution.Verified);
                Assert.Same(outer, ModContext.CurrentMod);
                Assert.Same(outer, ModAttribution.FlowedMod);
            }
            finally { LibraryExecution.Verified = prevVerified; }
        });
        Assert.False(directVerified);
        Assert.False(otherVerified);
        Assert.False(deputyVerified);
        Assert.False(afterDeputyVerified);
        Assert.False(inheritedVerified);
        Assert.False(kilnLangVerified);
        Assert.Null(kilnLangMod);
        Assert.Null(kilnLangFlow);
    }

    private sealed class FakeLibraryClient(bool allow) : ILibraryClient
    {
        public int Enters, Leaves;
        public bool Allow = allow;
        public bool MayReceiveEvent => Allow;
        public bool TryEnterEvent()
        {
            if (!Allow) return false;
            Enters++;
            return true;
        }
        public void LeaveEvent() => Leaves++;
        public LibraryWorld Capture() => default;
        public string? Origin => null;
        public string? Caller => null;
        public LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null) => default;
        public LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key) => default;
        public LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order) => new(LibraryStatus.Unavailable);
        public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) => LibraryStatus.Unavailable;
    }

    [Fact]
    public void Loading_a_library_does_not_spend_its_chat_handler_fault_budget()
    {
        var client = new FakeLibraryClient(allow: false);
        var owner = NewMod("loading-chat");
        owner.Libraries = new ModLibraries(client);
        int hits = 0;
        ChatMessageHandler handler = _ => hits++;
        As(owner, () => Chat.Received += handler);
        try
        {
            var message = new ChatMessage(1, null, 0x41, "hello", false);
            for (int i = 0; i < 6; i++) Chat.Dispatch(message);
            Assert.Equal(0, hits);
            client.Allow = true;
            Chat.Dispatch(message);
            Assert.Equal(1, hits);
            Assert.Equal(1, client.Enters);
            Assert.Equal(1, client.Leaves);
        }
        finally { Chat.Received -= handler; }
    }

    [Fact]
    public void Chat_and_language_callbacks_enforce_library_admission_and_observation_sync_context()
    {
        var stagedClient = new FakeLibraryClient(allow: false);
        var liveClient = new FakeLibraryClient(allow: true);
        var staged = NewMod("chat-lib-staged");
        staged.Libraries = new ModLibraries(stagedClient);
        var live = NewMod("chat-lib-live");
        live.Libraries = new ModLibraries(liveClient);

        int stagedHits = 0, liveHits = 0, insideChat = 0, insideLang = 0;
        SynchronizationContext? obsSync = live.Scheduler.SynchronizationContext;
        var savedSync = SynchronizationContext.Current;
        try
        {
            Assert.False(ModCalls.Try(staged, () => stagedHits++, out _));
            Assert.True(ModCalls.Try(live, () =>
            {
                liveHits++;
                insideChat = liveClient.Enters - liveClient.Leaves;
            }, out _));

            using (new LibraryExecution.Observation())
            {
                Assert.True(ModCalls.Try(live, () => obsSync = SynchronizationContext.Current, out _));
                Assert.Null(SynchronizationContext.Current);
            }

            KilnLanguage.ResetForTests();
            try
            {
                As(staged, () => KilnLanguage.Changed += () => stagedHits++);
                As(live, () => KilnLanguage.Changed += () =>
                {
                    liveHits++;
                    insideLang = liveClient.Enters - liveClient.Leaves;
                });
                KilnLanguage.Raise();
            }
            finally { KilnLanguage.ResetForTests(); }
        }
        finally { SynchronizationContext.SetSynchronizationContext(savedSync); }

        Assert.Equal(0, stagedHits);
        Assert.Equal(0, stagedClient.Enters);
        Assert.Equal(2, liveHits);
        Assert.Equal(3, liveClient.Enters);
        Assert.Equal(3, liveClient.Leaves);
        Assert.Equal(1, insideChat);
        Assert.Equal(1, insideLang);
        Assert.Null(obsSync);
    }

    [Fact]
    public void A_dispatch_outside_any_entry_writes_no_flow()
    {
        var b = NewMod("post-b");
        ModContext? inHandler = b;
        As(b, () => Events.On<PingEvent>(_ => inHandler = ModAttribution.FlowedMod));
        Assert.Null(ModAttribution.FlowedMod);
        Events.Post(new PingEvent());
        Assert.Null(inHandler);  // the hot path stays as it was: no entry, nothing written
        Assert.Null(ModAttribution.FlowedMod);
    }

    private (ModContext? FromB, ModContext? FromKiln, ModContext? FlowAfter) PostInsideAnEntry(Action post)
    {
        var a = NewMod("post-a");
        var b = NewMod("post-b");
        Task<ModContext?>? fromB = null, fromKiln = null;
        ModContext? flowAfter = null;
        As(b, () => Events.On<PingEvent>(_ => fromB = Task.Run(ApiFromThePool)));
        As(null, () => Events.On<PingEvent>(_ => fromKiln = Task.Run(ApiFromThePool)));  // Kiln's own handler
        As(a, () =>
        {
            post();
            flowAfter = ModAttribution.FlowedMod;
        });
        return (fromB!.GetAwaiter().GetResult(), fromKiln!.GetAwaiter().GetResult(), flowAfter);
    }
}
