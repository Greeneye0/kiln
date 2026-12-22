// SPDX-License-Identifier: MIT
// The shared late-call check (Kiln.TestKit/Shared/LateCalls.cs, Kiln 1.0 R5) every converted service's test makes: what it
// finds and what it lets pass, on two small services written here (one as R2-R4 convert a service, one as services read
// their caller today), and one proof use on a real member (Chat.Styles.Prefix, converted with Kiln.Chat's caller helper).
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class LateCallHelperTests : KilnTest
{
    // A value per mod id, as many services keep: the risky kind, since the same mod loaded again reads the same id. The
    // instance that set it is kept beside it, so the converted member's undo and cleanup take back only their own entry.
    private static readonly Dictionary<string, (ModContext? Owner, string Value)> Values = new(StringComparer.Ordinal);
    private static readonly object Lock = new();

    private static string State()
    {
        lock (Lock) return string.Join(";", Values.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value.Value));
    }

    /// <summary>A member converted as R2-R4 convert one: TryCaller, then TryRegister with the per-mod cleanup, whose undo and
    /// cleanup compare the instance (the next load of the same id may hold the entry by then).</summary>
    private static void Converted(string value)
    {
        if (!ModContext.TryCaller("Test.Converted", out var mod)) return;
        var id = mod?.Info.Id ?? "kiln";
        if (mod is null)
        {
            lock (Lock) Values[id] = (null, value);
            return;
        }
        void Remove()
        {
            lock (Lock)
                if (Values.TryGetValue(id, out var entry) && ReferenceEquals(entry.Owner, mod)) Values.Remove(id);
        }
        mod.TryRegister(() => { lock (Lock) Values[id] = (mod, value); }, Remove, Remove);
    }

    /// <summary>A member as most read their caller today: the raw field, null as Kiln's, the plain subscription.</summary>
    private static void Raw(string value)
    {
        var mod = ModContext.CurrentMod;
        var id = mod?.Info.Id ?? "kiln";
        lock (Lock) Values[id] = (mod, value);
        if (mod is not null) mod.Retiring += () => { lock (Lock) Values.Remove(id); };
    }

    public LateCallHelperTests()
    {
        lock (Lock) Values.Clear();
        Chat.ResetRichForTests();
        ModAttribution.ForgetLogged();
    }

    public override void Dispose()
    {
        lock (Lock) Values.Clear();
        Chat.ResetRichForTests();
        ModAttribution.ForgetLogged();
        base.Dispose();
    }

    [Fact]
    public void A_converted_member_passes_in_every_shape_and_still_acts_for_a_live_mod()
    {
        var mod = NewMod("lantern");
        As(mod, () => Converted("lit"));
        Assert.Equal("lantern=lit", State());
        LateCalls.LateCall(mod, () => Converted("late"), State);  // the cleanup removed it; nothing comes back
        Assert.Equal("", State());
        var next = NewMod("lantern");
        As(next, () => Converted("again"));
        LateCalls.LateCall(mod, () => Converted("late"), State);
        Assert.Equal("lantern=again", State());  // the next load keeps its own
        Assert.True(Backend.Logged("lantern: Test.Converted was called after the mod unloaded, so it did nothing"));
    }

    [Fact]
    public void A_raw_member_is_caught_changing_state_as_the_dead_instance()
    {
        var mod = NewMod("lantern");
        var failed = Assert.Throws<LateCallException>(() => LateCalls.LateCall(mod, () => Raw("late"), State));
        Assert.StartsWith("OnTick: the late call of lantern changed the state: before , after lantern=late", failed.Message);
    }

    [Fact]
    public void A_late_plain_subscription_is_caught_even_when_nothing_else_changed()
    {
        var mod = NewMod("watcher");
        var failed = Assert.Throws<LateCallException>(() =>
            LateCalls.LateCall(mod, () => { if (ModContext.CurrentMod is { } m) m.Retiring += () => { }; }, State));
        Assert.StartsWith("OnTick: the late call of watcher subscribed 1 cleanup(s) on the retired mod", failed.Message);
    }

    [Fact]
    public void A_check_of_the_dead_instance_alone_misses_the_null_caller_under_its_flow()
    {
        // the check most late-call fixes made so far: the dead instance refused, a null caller filed as Kiln's
        void Checked()
        {
            if (ModContext.CurrentMod is { Alive: false }) return;
            Raw("late");
        }
        var mod = NewMod("timer-mod");
        LateCalls.LateCall(mod, Checked, State, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker);
        var failed = Assert.Throws<LateCallException>(() => LateCalls.LateCall(mod, Checked, State, LateCallShapes.NullUnderFlow));
        Assert.StartsWith("NullUnderFlow: the late call of timer-mod changed the state: before , after kiln=late", failed.Message);
    }

    [Fact]
    public void The_kept_unloading_throws_pass_and_any_other_throw_fails()
    {
        var mod = NewMod("thrower");
        // the default passes 1.0's kept throw only: "has unloaded"
        LateCalls.LateCall(mod, () => throw new InvalidOperationException("Affixes.Define: the mod has unloaded; it is called by code of the mod that outlived it"), State);
        // a tick-thread refusal is what a late check placed after the tick check throws from a worker: never passed by default
        var tick = Assert.Throws<LateCallException>(() =>
            LateCalls.LateCall(mod, () => throw new InvalidOperationException("This must run on the tick thread; use Scheduler.Post."), State));
        Assert.StartsWith("OnTick: the late call of thrower threw InvalidOperationException: This must run on the tick thread", tick.Message);
        // nor the pre-1.0 "must be called from a mod (on the tick thread or in OnLoad)" a late call used to get
        Assert.Throws<LateCallException>(() =>
            LateCalls.LateCall(mod, () => throw new InvalidOperationException("X must be called from a mod (on the tick thread or in OnLoad)"), State));
        // the pre-1.0 "is unloading" only where a test names it (a member that documents it)
        Assert.Throws<LateCallException>(() => LateCalls.LateCall(mod, () => throw new InvalidOperationException("the mod is unloading"), State));
        LateCalls.LateCall(mod, () => throw new InvalidOperationException("the mod is unloading"), State,
            LateCallShapes.OnTick | LateCallShapes.DeadOnWorker, refused: LateCalls.IsUnloadingRefusal);
        // and only from a shape with the retired instance on the thread: with no mod on it nothing is unloading
        var unloading = Assert.Throws<LateCallException>(() =>
            LateCalls.LateCall(mod, () => throw new InvalidOperationException("the mod is unloading"), State, refused: LateCalls.IsUnloadingRefusal));
        Assert.StartsWith("NullUnderFlow: the late call of thrower threw InvalidOperationException: the mod is unloading", unloading.Message);
        var failed = Assert.Throws<LateCallException>(() => LateCalls.LateCall(mod, () => throw new NullReferenceException("oops"), State));
        Assert.StartsWith("OnTick: the late call of thrower threw NullReferenceException: oops", failed.Message);
        // a test that pins "silent" refuses every throw
        Assert.Throws<LateCallException>(() =>
            LateCalls.LateCall(mod, () => throw new InvalidOperationException("the mod has unloaded"), State, refused: _ => false));
    }

    [Fact]
    public void The_shapes_run_as_the_sweep_describes_them()
    {
        var mod = NewMod("shapes");
        var seen = new List<string>();
        var thread = Environment.CurrentManagedThreadId;
        LateCalls.LateCall(mod, () =>
        {
            lock (seen)
                seen.Add($"{(Environment.CurrentManagedThreadId == thread ? "this" : "worker")}:" +
                         $"{(ReferenceEquals(ModContext.CurrentMod, mod) ? "dead" : ModContext.CurrentMod is null ? "null" : "other")}:" +
                         $"{(ReferenceEquals(ModAttribution.FlowedMod, mod) ? "flow" : "no flow")}:{ModContext.IsLateCall(ModContext.CurrentMod)}");
        });
        Assert.Equal(["this:dead:flow:True", "worker:dead:flow:True", "worker:null:flow:True"], seen);
        Assert.Null(ModContext.CurrentMod);  // the calling thread is back as it was
        Assert.Null(ModAttribution.FlowedMod);
    }

    [Fact]
    public void RunsHere_is_true_only_for_the_mod_whose_callback_runs_on_the_thread()
    {
        var mod = NewMod("here");
        var other = NewMod("elsewhere");
        Assert.True(As(mod, () => ModContext.RunsHere(mod)));
        Assert.False(As(other, () => ModContext.RunsHere(mod)));
        Assert.False(As(null, () => ModContext.RunsHere(mod)));
        Assert.True(As(null, () => ModContext.RunsHere(null)));
        Assert.False(As(mod, () => ModContext.RunsHere(null)));
        var seen = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        // gone: the instance on the tick and on a worker, then its own thread, where only its flow names it
        LateCalls.LateCall(mod, () => seen.Enqueue(ModContext.RunsHere(mod)));
        Assert.Equal([true, true, false], seen);
    }

    // 1.0 (DECISIONS, 12-21 1:53 PM): the retired instance's own call keeps its 33.23 answer everywhere, so a member with a
    // documented refusal of a retired mod reads its caller with TryCallerOrRetired. That instance passes, with no log line;
    // every late shape still answers false (logged once); a live mod and Kiln's own call pass as with TryCaller.
    [Fact]
    public void TryCallerOrRetired_lets_the_retired_instance_through_and_refuses_every_late_shape()
    {
        static string Ask() => ModContext.TryCallerOrRetired("Test.Kept", out var c) ? $"pass {c?.Info.Id ?? "kiln"}" : $"late {c?.Info.Id ?? "none"}";
        var live = NewMod("lamp");
        Assert.Equal("pass lamp", As(live, Ask));
        Assert.Equal("pass kiln", As(null, Ask));
        var boot = NewMod("boot-lamp");
        boot.EndBoot();  // a boot author's code after its OnBoot: alive, never retired, but gone
        Assert.Equal("late boot-lamp", As(boot, Ask));
        Assert.True(Backend.Logged("boot-lamp: Test.Kept was called after its OnBoot returned, so it did nothing"));
        var old = NewMod("old-lamp");
        var answers = new System.Collections.Concurrent.ConcurrentQueue<string>();
        // the dead instance on the tick and on a worker: passed to the member's own 33.23 refusal, unlogged
        LateCalls.LateCall(old, () => answers.Enqueue(Ask()), State, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker);
        Assert.Equal(["pass old-lamp", "pass old-lamp"], answers);
        Assert.False(Backend.Logged("old-lamp: Test.Kept"));
        // its own thread, a timer, an await (no mod on the thread, its flow): late, logged once
        LateCalls.LateCall(old, () => answers.Enqueue(Ask()), State, LateCallShapes.NullUnderFlow);
        Assert.Equal(["pass old-lamp", "pass old-lamp", "late none"], answers);
        Assert.True(Backend.Logged("old-lamp: Test.Kept was called after the mod unloaded, so it did nothing"));
        // the same on the tick: no mod on the thread under the gone mod's flow
        var flow = ModAttribution.Enter(old);
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // not As(null, ...): HostAccess.Current enters the mod's flow as well
        try { Assert.Equal("late none", Ask()); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(flow);
        }
        // TryCaller, for comparison, refuses the retired instance as well
        Assert.False(As(old, () => ModContext.TryCaller("Test.Plain", out _)));
    }

    // The retired instance's own call (Kiln running its code as it unloads) did nothing, but nothing of it outlived the mod:
    // its line says so instead of asking the author to stop it in OnUnload. Its own thread keeps the old wording.
    [Fact]
    public void The_retired_instances_own_call_is_logged_as_Kiln_still_running_its_code()
    {
        var old = NewMod("unloading-lamp");
        old.Retire();
        As(old, () => Assert.True(ModContext.LateCall("Test.Own", old)));
        Assert.True(Backend.Logged("unloading-lamp: Test.Own was called after the mod unloaded, so it did nothing. " +
                                   "Kiln was still running the mod's code as it unloaded"));
        var flow = ModAttribution.Enter(old);
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try { Assert.True(ModContext.LateCall("Test.Thread", null)); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(flow);
        }
        Assert.True(Backend.Logged("unloading-lamp: Test.Thread was called after the mod unloaded, so it did nothing. Code of the mod outlived it"));
    }

    // A reload of a retired mod: the same id and side, running. What Kiln.Saves asks before a retired instance's late save.
    [Fact]
    public void Replaced_is_true_while_a_later_instance_of_the_same_mod_runs_and_once_it_ran()
    {
        var old = NewMod("reloaded-lamp");
        old.Retire();
        Assert.False(ModContext.Replaced(old));
        var other = NewMod("other-lamp");
        ModContext.TrackLive(other);
        var boot = NewMod("reloaded-lamp");
        ModContext.TrackLive(boot);
        boot.EndBoot();  // a boot author's context after its OnBoot runs nothing
        Assert.False(ModContext.Replaced(old));
        var next = NewMod("reloaded-lamp");
        ModContext.TrackLive(next);
        Assert.True(ModContext.Replaced(old));
        Assert.False(ModContext.Replaced(next));  // itself does not count
        next.Retire();
        Assert.True(ModContext.Replaced(old));    // what the later one saved still wins
        Assert.False(ModContext.Replaced(next));  // the last one to run
        other.Retire();
    }

    // A mod with a GameStart registry author has a second, older context of its id while the game starts (made before any mod
    // loads, retired once the registry is ready). It is no reload: what the mod's own instance saves as it unloads is kept.
    [Fact]
    public void An_older_context_of_the_same_mod_that_still_runs_does_not_replace_it()
    {
        var author = NewMod("author-lamp");
        ModContext.TrackLive(author);
        var mod = NewMod("author-lamp");
        ModContext.TrackLive(mod);
        mod.Retire();
        Assert.False(ModContext.Replaced(mod));
        author.Retire();
        Assert.False(ModContext.Replaced(mod));
    }

    // ---- a proof use on a real member ----

    [Fact]
    public void Chat_Styles_Prefix_does_nothing_for_a_late_call_in_any_shape()
    {
        var old = NewMod("loot-mod");
        As(old, () => Chat.Styles.Prefix(ChatText.Of("[Old] ")));
        old.Retire();  // a reload: the old instance unloads, then the same mod loads again and sets its own
        var next = NewMod("loot-mod");
        As(next, () => Chat.Styles.Prefix(ChatText.Of("[Next] ")));
        (string?, string?) Prefixes() => (Chat.PrefixOf("loot-mod")?.Plain, Chat.PrefixOf("kiln")?.Plain);
        // the prefix is kept by the mod's id, which the next load holds: the old instance's late call must not touch it, and
        // the mod's own thread (no mod on it, the dead mod's flow) must not set Kiln's either (R2 converted ModCalls.Caller)
        LateCalls.LateCall(old, () => Chat.Styles.Prefix(ChatText.Of("[Late] ")), Prefixes);
        Assert.Equal(("[Next] ", (string?)null), Prefixes());
        // a late read answers "none", not Kiln's own prefix
        As(null, () => Chat.Styles.Prefix(ChatText.Of("[Kiln] ")));
        var read = new List<string?>();
        LateCalls.LateCall(old, () => { lock (read) read.Add(Chat.Styles.PrefixOf()?.Plain); });
        Assert.Equal([null, null, null], read);
    }

    // R3a (the R2 review's N2/F4): a dispatcher's skip and a call that answers a handle that still reads have their own lines;
    // "was called ..., so it did nothing" was wrong for both. A dispatcher never skips code no mod owns.
    [Fact]
    public void A_dispatchers_skip_and_a_handle_that_still_reads_log_their_own_line_once()
    {
        var mod = NewMod("brazier");
        Assert.False(ModContext.Skips("Test.Handler", mod));  // a live mod's code runs
        Assert.False(ModContext.Skips("Test.Handler", null));  // and Kiln's own, always
        mod.Retire();
        Assert.True(ModContext.Skips("Test.Handler", mod));
        Assert.True(ModContext.Skips("Test.Handler", mod));
        Assert.True(ModContext.LateCall("Test.Of", mod, LateCallKind.StillReads));
        Assert.True(ModContext.LateCall("Test.Handler", mod));  // the same name as a call: its own line
        Assert.True(Backend.Logged("brazier: its Test.Handler was skipped: Kiln runs no code of a mod that has unloaded"));
        Assert.True(Backend.Logged("brazier: Test.Of was called after the mod unloaded: what it answered still reads, and nothing changes through it"));
        Assert.True(Backend.Logged("brazier: Test.Handler was called after the mod unloaded, so it did nothing"));
        lock (Backend.Lines) Assert.Single(Backend.Lines, l => l.Contains("its Test.Handler was skipped", StringComparison.Ordinal));  // once
    }
}
