// SPDX-License-Identifier: MIT
// Late calls (Kiln 1.0, out/v1-late-call-sweep/SWEEP.md, R1): a call into Kiln from code of a mod that already unloaded. The
// core every service converts to: ModContext.Gone, IsLateCall (the dead instance, or no mod on the thread while the logical
// thread descends from a gone mod: its own thread, timer, Task.Run, or an inline continuation in a Kiln pump), the
// once-per-(mod, API) log line, TryOnRetiring and TryRegister (race-free against Retire on another thread), Retire running
// the cleanups subscribed while its cleanups run, and WithoutModFlow for Kiln's own long-lived workers.
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

#pragma warning disable xUnit1031, xUnit1051

namespace Kiln.Api.Tests;

public sealed class LateCallTests : IDisposable
{
    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly Capture _log = new();

    public LateCallTests()
    {
        Backend.Current = _log;
        ModAttribution.ForgetLogged();
        HostAccess.Current = null;  // an earlier test on this thread may have left a host entry; no mod runs here
    }

    public void Dispose()
    {
        Backend.Current = _previousBackend;
        ModAttribution.ForgetLogged();
        HostAccess.Current = null;
    }

    private sealed class Capture : IKilnBackend
    {
        public readonly List<(ulong Owner, LogLevel Level, string Text)> Lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { lock (Lines) Lines.Add((owner, level, text)); }
        public nint Service(string name, uint minVersion) => 0;
    }

    private static ulong _owners = 9000;

    [Fact]
    public void A_shared_watch_refuses_after_retirement_even_before_its_cleanup_has_run()
    {
        var mod = NewMod("shared-watch");
        HashSet<ModContext> watched = [];
        var admitted = true;
        Assert.True(mod.TryOnRetiring(() => admitted = mod.TryWatchRetirement(watched, Remove)));
        Assert.True(mod.TryWatchRetirement(watched, Remove));
        Assert.True(mod.TryWatchRetirement(watched, Remove));
        Assert.Equal(2, mod.RetiringHandlers);
        mod.Retire();
        Assert.False(admitted);
        Assert.Empty(watched);
        Assert.False(mod.TryWatchRetirement(watched, Remove));
        Assert.Empty(watched);
        Assert.Equal(0, mod.RetiringHandlers);
        void Remove(ModContext m) => watched.Remove(m);
    }

    [Fact]
    public void A_retired_mod_cannot_subscribe_to_language_changes_or_leave_a_cleanup()
    {
        var gone = NewMod("late-language");
        gone.Retire();
        HostAccess.Current = gone;
        KilnLanguage.Changed += static () => Assert.Fail("retired handler");
        Assert.Equal(0, gone.RetiringHandlers);
    }

    private static ModContext NewMod(string id) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0", "."), Interlocked.Increment(ref _owners), ".");

    private (ulong Owner, LogLevel Level, string Text)[] Lines() { lock (_log.Lines) return [.. _log.Lines]; }

    private static T InFlowOf<T>(ModContext? mod, Func<T> start)
    {
        var previous = ModAttribution.Enter(mod);
        try { return start(); }
        finally { ModAttribution.Restore(previous); }
    }

    // ---- Gone and IsLateCall ----

    [Fact]
    public void A_mod_is_gone_once_it_retires_and_not_while_it_unloads()
    {
        var mod = NewMod("gone");
        Assert.False(mod.Gone);
        Assert.False(ModContext.IsLateCall(mod));
        mod.BeginUnload();  // OnUnload runs now: its calls are no late calls
        Assert.True(mod.Unloading);
        Assert.False(mod.Gone);
        Assert.False(ModContext.IsLateCall(mod));
        mod.Retire();
        Assert.True(mod.Gone);
        Assert.True(ModContext.IsLateCall(mod));  // a Kiln task's pool segment, or a dispatcher that runs its stored delegate
    }

    [Fact]
    public async Task A_boot_author_whose_OnBoot_ended_is_gone_and_so_is_its_flow()
    {
        var boot = NewMod("booted");
        using var go = new ManualResetEventSlim();
        var worker = InFlowOf(boot, () => Task.Run(() => { go.Wait(); return ModContext.IsLateCall(null); }));
        Assert.False(boot.Gone);
        boot.EndBoot();
        Assert.True(boot.Gone);
        Assert.True(ModContext.IsLateCall(boot));
        go.Set();
        Assert.True(await worker);  // a thread its OnBoot started
        Assert.False(boot.TryOnRetiring(() => { }));  // never retired: a cleanup stored on it would never run
        Assert.Equal(0, boot.RetiringHandlers);
    }

    [Fact]
    public async Task A_null_caller_on_a_worker_the_mod_started_is_late_once_the_mod_is_gone()
    {
        var mod = NewMod("worker");
        using var asked = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        // the mod's OnLoad starts a Task.Run (a thread or a timer the same): no mod runs on that thread
        var worker = InFlowOf(mod, () => Task.Run(() =>
        {
            var before = (ModContext.CurrentMod, ModContext.IsLateCall(ModContext.CurrentMod));
            asked.Set();
            go.Wait();
            return (before, after: ModContext.IsLateCall(ModContext.CurrentMod));
        }));
        asked.Wait();
        mod.Retire();
        go.Set();
        var (before, after) = await worker;
        Assert.Null(before.CurrentMod);
        Assert.False(before.Item2);  // the mod was live: its worker's calls are its own, as before
        Assert.True(after);
    }

    [Fact]
    public async Task An_inline_continuation_of_a_gone_mods_await_in_a_Kiln_pump_is_late()
    {
        var mod = NewMod("awaits");
        // as Kiln's services complete their sources in ServiceTick (Knowledge, WorldProgress, Progression): continuations
        // run inline on the completing thread
        var source = new TaskCompletionSource();
        bool? late = null;
        ModContext? onThread = null;
        int thread = 0;
        async Task ModCode()
        {
            await source.Task.ConfigureAwait(false);
            onThread = ModContext.CurrentMod;
            late = ModContext.IsLateCall(onThread);
            thread = Environment.CurrentManagedThreadId;
        }
        var code = InFlowOf(mod, ModCode);
        mod.Retire();
        // Kiln's pump: no mod on the thread, no flow of any mod
        Assert.Null(ModContext.CurrentMod);
        Assert.False(ModContext.IsLateCall(null));
        source.SetResult();
        await code;
        Assert.Equal(Environment.CurrentManagedThreadId, thread);  // it ran inline, in the pump
        Assert.Null(onThread);
        Assert.True(late);
        Assert.False(ModContext.IsLateCall(null));  // and the pump's own calls after it are Kiln's again
    }

    [Fact]
    public async Task Kilns_own_null_caller_is_never_late()
    {
        var mod = NewMod("live");
        Assert.False(ModContext.IsLateCall(null));  // no flow at all
        Assert.False(InFlowOf(mod, () => ModContext.IsLateCall(null)));  // a Kiln frame inside a live mod's entry
        Assert.False(await InFlowOf(mod, () => Task.Run(() => ModContext.IsLateCall(null))));  // a live mod's worker
        var gone = NewMod("gone-outer");
        gone.Retire();
        // a dispatcher running Kiln's own handler inside an entry (ModAttribution.Within with null): Kiln's, not the mod's
        Assert.False(InFlowOf(gone, () =>
        {
            ModAttribution.Within(ModAttribution.Outer, null);
            return ModContext.IsLateCall(null);
        }));
        Assert.False(ModContext.IsLateCall(null));
    }

    [Fact]
    public async Task The_flow_stays_gone_after_the_mods_context_is_collected()
    {
        var (weak, worker, go) = StartWorkerOfAModThatUnloads();
        for (var i = 0; i < 10 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);  // nothing of Kiln's (the flow's token, the log's table) held the context
        go.Set();
        var (flowed, flowGone, late) = await worker;
        Assert.Null(flowed);
        Assert.True(flowGone);
        Assert.True(late);
        // and an any-thread API's attribution says nothing about "could not tell which mod": the late-call line is the one
        Assert.DoesNotContain(Lines(), l => l.Text.Contains("could not tell", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_boot_authors_worker_is_named_as_such_after_its_context_is_collected()
    {
        var (weak, worker, go) = StartWorkerOfABootAuthor();
        for (var i = 0; i < 10 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);
        go.Set();
        Assert.True(await worker);
        var line = Assert.Single(Lines(), l => l.Text.Contains("Test.Late", StringComparison.Ordinal));
        Assert.StartsWith("boot-collected: Test.Late was called after its OnBoot returned, so it did nothing", line.Text);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference, Task<bool>, ManualResetEventSlim) StartWorkerOfABootAuthor()
    {
        var boot = NewMod("boot-collected");
        var go = new ManualResetEventSlim();
        var worker = InFlowOf(boot, () => Task.Run(() =>
        {
            go.Wait();
            return ModContext.LateCall("Test.Late", null);
        }));
        boot.EndBoot();
        return (new WeakReference(boot), worker, go);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference, Task<(ModContext?, bool, bool)>, ManualResetEventSlim) StartWorkerOfAModThatUnloads()
    {
        var mod = NewMod("collected");
        var go = new ManualResetEventSlim();
        var worker = InFlowOf(mod, () => Task.Run(() =>
        {
            go.Wait();
            _ = ModAttribution.Calling("Test.Api", typeof(object).Assembly);
            return (ModAttribution.FlowedMod, ModAttribution.FlowGone, ModContext.IsLateCall(null));
        }));
        mod.Retire();
        return (new WeakReference(mod), worker, go);
    }

    // The race MarkGone covers: another thread makes the mod's first token (a first dispatch to it off the tick), the token
    // reads the mod as live, and before the table holds it the mod goes on this thread. The seam stops that thread in the
    // window, so the interleaving is forced, not hoped for. A lookup in MarkGone would find nothing there and the worker
    // would add its live token: its flow would read live once the context is collected.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_token_made_while_the_mod_goes_is_marked_gone_whichever_thread_adds_it(bool bootEnds)
    {
        var mod = NewMod(bootEnds ? "token-race-boot" : "token-race");
        using var made = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        ModAttribution.FlowToken? stale = null, got = null;
        var worker = new Thread(() => got = ModAttribution.TokenOf(mod)) { IsBackground = true };
        ModAttribution.TokenMadeForTests = token =>
        {
            if (!ReferenceEquals(Thread.CurrentThread, worker)) return;  // this thread's own token (MarkGone's) passes
            stale = token;
            made.Set();
            go.Wait(TimeSpan.FromSeconds(30));  // bounded: a table that made tokens under its lock fails below, not hangs
        };
        try
        {
            worker.Start();
            Assert.True(made.Wait(TimeSpan.FromSeconds(30)));  // the worker's token read the flags; the table holds none yet
            if (bootEnds) mod.EndBoot();
            else mod.Retire();
            go.Set();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            ModAttribution.TokenMadeForTests = null;
            go.Set();
        }
        Assert.NotNull(stale);
        Assert.False(Flag(stale, "_gone"));  // the interleaving happened: the worker's token was made while the mod was live
        Assert.NotSame(stale, got);  // the table kept the token MarkGone made and marked, and handed it to the worker
        Assert.Same(ModAttribution.TokenOf(mod), got);
        Assert.True(Flag(got!, "_gone"));  // what the flow answers from once the context is collected
        Assert.Equal(bootEnds, Flag(got!, "_bootEnded"));
    }

    private static bool Flag(ModAttribution.FlowToken token, string field) =>
        (bool)typeof(ModAttribution.FlowToken).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(token)!;

    // ---- the log line ----

    [Fact]
    public void A_late_call_logs_once_per_mod_and_API_as_Kilns_own_line()
    {
        var mod = NewMod("stray-timer");
        var live = NewMod("still-here");
        Assert.False(ModContext.LateCall("Hud.Show", live));
        Assert.False(ModContext.LateCall("Hud.Show", null));
        Assert.Empty(Lines());

        mod.Retire();
        Assert.True(ModContext.LateCall("Hud.Show", mod));
        Assert.True(ModContext.LateCall("Hud.Show", mod));
        Assert.True(InFlowOf(mod, () => ModContext.LateCall("Hud.Show", null)));  // its own thread: the same mod and API
        var line = Assert.Single(Lines());
        Assert.Equal(0UL, line.Owner);  // the mod's owner is revoked by now: Kiln's line, naming it
        Assert.Equal(LogLevel.Warn, line.Level);
        Assert.StartsWith("stray-timer: Hud.Show was called after the mod unloaded, so it did nothing", line.Text);

        Assert.True(ModContext.LateCall("Hud.Remove", mod));  // another API: its own line
        var next = NewMod("stray-timer");  // the same id loaded again, then gone again: its own instance, its own lines
        next.Retire();
        Assert.True(ModContext.LateCall("Hud.Show", next));
        Assert.Equal(3, Lines().Length);

        var boot = NewMod("boot-author");
        boot.EndBoot();
        Assert.True(ModContext.LateCall("Blocks.Define", boot));
        Assert.Contains(Lines(), l => l.Text.StartsWith("boot-author: Blocks.Define was called after its OnBoot returned", StringComparison.Ordinal));
    }

    [Fact]
    public void TryCaller_reads_the_threads_mod_and_answers_false_for_a_late_call()
    {
        var mod = NewMod("caller");
        HostAccess.Current = mod;
        try
        {
            Assert.True(ModContext.TryCaller("Map.Draw", out var caller));
            Assert.Same(mod, caller);
            mod.Retire();
            Assert.False(ModContext.TryCaller("Map.Draw", out caller));
            Assert.Same(mod, caller);
        }
        finally { HostAccess.Current = null; }
        Assert.True(ModContext.TryCaller("Map.Draw", out var none));  // Kiln's own call
        Assert.Null(none);
        Assert.Single(Lines());
    }

    // ---- Retiring, TryOnRetiring ----

    [Fact]
    public void A_cleanup_subscribed_while_the_cleanups_run_runs_too()
    {
        var mod = NewMod("chained");
        var ran = new List<string>();
        bool? tryDuring = null;
        mod.Retiring += () =>
        {
            ran.Add("first");
            // one service's cleanup reaching another service's tracker, which subscribes the plain way
            mod.Retiring += () =>
            {
                ran.Add("second");
                mod.Retiring += () => ran.Add("third");
            };
            tryDuring = mod.TryOnRetiring(() => ran.Add("refused"));  // the mod is gone: TryOnRetiring refuses
        };
        mod.Retire();
        Assert.Equal(["first", "second", "third"], ran);
        Assert.False(tryDuring);
        Assert.Equal(0, mod.RetiringHandlers);
    }

    [Fact]
    public void A_cleanup_that_throws_is_logged_and_the_others_still_run()
    {
        var mod = NewMod("faulty-cleanup");
        var ran = new List<string>();
        mod.Retiring += () => ran.Add("first");
        mod.Retiring += () => throw new InvalidOperationException("the table is gone");
        mod.Retiring += () => ran.Add("third");
        mod.Retire();
        Assert.Equal(["first", "third"], ran);
        var line = Assert.Single(Lines());
        Assert.Equal(0UL, line.Owner);
        Assert.Equal(LogLevel.Warn, line.Level);
        Assert.StartsWith("faulty-cleanup: a cleanup at its unload threw InvalidOperationException: the table is gone (", line.Text);
        Assert.EndsWith("); the other cleanups still run", line.Text);
    }

    [Fact]
    public void TryOnRetiring_runs_the_cleanup_once_and_refuses_a_gone_mod()
    {
        var mod = NewMod("tracked");
        var runs = 0;
        Assert.True(mod.TryOnRetiring(() => runs++));
        mod.BeginUnload();  // OnUnload: still taken
        Assert.True(mod.TryOnRetiring(() => runs++));
        mod.Retire();
        Assert.Equal(2, runs);
        Assert.False(mod.TryOnRetiring(() => runs++));  // a late call's tracker: nothing stored
        Assert.Equal(0, mod.RetiringHandlers);
        mod.Retire();
        Assert.Equal(2, runs);
    }

    // ---- TryRegister ----

    [Fact]
    public void TryRegister_runs_nothing_for_a_gone_mod()
    {
        var mod = NewMod("refused");
        mod.Retire();
        var calls = new List<string>();
        Assert.False(mod.TryRegister(() => calls.Add("add"), () => calls.Add("undo"), () => calls.Add("cleanup")));
        Assert.Empty(calls);
        Assert.Equal(0, mod.RetiringHandlers);
    }

    [Fact]
    public void TryRegister_undoes_what_it_added_when_the_mod_goes_while_it_adds()
    {
        var mod = NewMod("racing");
        var entries = new HashSet<string>();
        var calls = new List<string>();
        var ok = mod.TryRegister(
            add: () =>
            {
                entries.Add("entry");
                calls.Add("add");
                mod.Retire();  // the unload runs between the add and the second look (another thread, in production)
            },
            undo: () => { entries.Remove("entry"); calls.Add("undo"); },
            cleanup: () => { entries.Remove("entry"); calls.Add("cleanup"); });
        Assert.False(ok);
        Assert.Empty(entries);
        Assert.Equal(["add", "cleanup", "undo"], calls);  // both ran: they are idempotent with each other
        Assert.Equal(0, mod.RetiringHandlers);
    }

    [Fact]
    public void A_registration_from_OnUnload_stands_and_its_cleanup_runs_at_retirement()
    {
        var mod = NewMod("unloading");
        var entries = new HashSet<int>();
        mod.BeginUnload();
        Assert.True(mod.TryRegister(() => entries.Add(1), () => entries.Remove(1), () => entries.Remove(1)));
        Assert.Contains(1, entries);
        mod.Retire();
        Assert.Empty(entries);
    }

    [Fact]
    public void TryRegister_gives_back_what_add_made_and_takes_its_cleanup_back_when_add_throws()
    {
        var mod = NewMod("handles");
        Assert.True(mod.TryRegister(() => "handle", _ => { }, null, out var made));
        Assert.Equal("handle", made);
        Assert.Equal(0, mod.RetiringHandlers);
        Assert.Throws<ArgumentException>(() => mod.TryRegister(() => throw new ArgumentException("bad"), () => { }, () => { }));
        Assert.Equal(0, mod.RetiringHandlers);
        mod.Retire();
        Assert.False(mod.TryRegister(() => "late", _ => { }, null, out made));
        Assert.Null(made);
    }

    // ---- the races: Retire on one thread, the registration on another, started together ----

    private const int Rounds = 3000;

    private static void Together(int rounds, Action<int> first, Action<int> second)
    {
        using var start = new Barrier(2);
        Exception? failed = null;
        Thread Run(Action<int> body) => new(() =>
        {
            try
            {
                for (var i = 0; i < rounds; i++)
                {
                    start.SignalAndWait();
                    body(i);
                }
            }
            catch (Exception e)
            {
                failed ??= e;
                start.RemoveParticipant();
            }
        }) { IsBackground = true };
        var a = Run(first);
        var b = Run(second);
        a.Start();
        b.Start();
        Assert.True(a.Join(TimeSpan.FromSeconds(60)) && b.Join(TimeSpan.FromSeconds(60)), "the race rounds did not finish");
        if (failed is not null) throw failed;
    }

    [Fact]
    public void TryRegister_racing_Retire_never_leaves_an_entry_behind()
    {
        var mods = Enumerable.Range(0, Rounds).Select(i => NewMod("race-" + i)).ToArray();
        var entries = Enumerable.Range(0, Rounds).Select(_ => new ConcurrentDictionary<int, byte>()).ToArray();
        var answers = new bool[Rounds];
        Together(Rounds,
            i => mods[i].Retire(),
            i =>
            {
                var set = entries[i];
                answers[i] = mods[i].TryRegister(
                    add: () =>
                    {
                        set[1] = 0;
                        Thread.SpinWait(i % 64);  // sweep the window between the add and the second look
                    },
                    undo: () => set.TryRemove(1, out _),
                    cleanup: () => set.TryRemove(1, out _));
            });
        for (var i = 0; i < Rounds; i++)
        {
            Assert.True(entries[i].IsEmpty, $"round {i}: the entry outlived the unload (TryRegister answered {answers[i]})");
            Assert.Equal(0, mods[i].RetiringHandlers);
        }
    }

    [Fact]
    public void TryOnRetiring_racing_Retire_runs_the_cleanup_exactly_when_it_answered_true()
    {
        var mods = Enumerable.Range(0, Rounds).Select(i => NewMod("tracker-" + i)).ToArray();
        var answers = new bool[Rounds];
        var runs = new int[Rounds];
        Together(Rounds,
            i => mods[i].Retire(),
            i =>
            {
                Thread.SpinWait(i % 64);
                answers[i] = mods[i].TryOnRetiring(() => Interlocked.Increment(ref runs[i]));
            });
        for (var i = 0; i < Rounds; i++)
        {
            Assert.True(runs[i] == (answers[i] ? 1 : 0), $"round {i}: answered {answers[i]}, ran {runs[i]} time(s)");
            Assert.Equal(0, mods[i].RetiringHandlers);
        }
    }

    // ---- Kiln's own workers ----

    [Fact]
    public async Task Kilns_own_worker_started_in_a_mods_entry_without_its_flow_is_never_late()
    {
        var mod = NewMod("lazy-start");
        using var go = new ManualResetEventSlim();
        Func<(ModContext?, bool)> work = () =>
        {
            var flowed = ModAttribution.FlowedMod;
            go.Wait();
            return (flowed, ModContext.IsLateCall(null));
        };
        Task<(ModContext?, bool)> inherited, unflowed, scoped;
        (ModContext?, bool) onThread = default;
        Thread thread;
        var previous = ModAttribution.Enter(mod);  // the mod's OnLoad calls a service that starts its worker on first use
        try
        {
            inherited = Task.Run(work);
            unflowed = ModAttribution.WithoutModFlow(() => Task.Run(work));
            thread = ModAttribution.WithoutModFlow(() =>
            {
                var t = new Thread(() => onThread = work()) { IsBackground = true };
                t.Start();
                return t;
            });
            Assert.Same(mod, ModAttribution.FlowedMod);
            using (ModAttribution.WithoutModFlow())  // the scope form, for a start method's whole body (UiEngine.EnsureStarted)
            {
                Assert.Null(ModAttribution.FlowedMod);
                scoped = Task.Run(work);
            }
            Assert.Same(mod, ModAttribution.FlowedMod);  // the entry's flow is back
        }
        finally { ModAttribution.Restore(previous); }
        mod.Retire();
        go.Set();
        Assert.Equal((mod, true), await inherited);  // the caveat: an inherited flow reads as the gone mod's
        Assert.Equal(((ModContext?)null, false), await unflowed);
        Assert.Equal(((ModContext?)null, false), await scoped);
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Equal(((ModContext?)null, false), onThread);
    }
}
