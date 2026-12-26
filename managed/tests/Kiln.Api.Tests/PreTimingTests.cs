// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Api.Tests;

/// <summary>0.2.0-dev.32.17 (freeze-fixes, player report Dw7ar2f5D): the host's Pre names its slow handler. Each service
/// tick handler, queued event and Kiln part is timed; over 250 ms it logs "&lt;name&gt; took N ms in Pre" once per
/// session, and the step's slowest of at least 50 ms is what tick-stats' worst step gets. A fake clock in Stopwatch
/// ticks: a handler "takes" what it adds to it.</summary>
public sealed class PreTimingTests : KilnTest
{
    private long _now = 1_000_000;
    private readonly List<string> _warned = [];

    public PreTimingTests()
    {
        PreTiming.ResetForTests();
        PreTiming.Clock = () => _now;
        PreTiming.Warn = _warned.Add;
        PreTiming.Pause = () => _pause;
    }

    private TimeSpan _pause = TimeSpan.FromSeconds(10);

    public override void Dispose()
    {
        PreTiming.ResetForTests();
        base.Dispose();
    }

    private void Spend(double ms) => _now += PreTiming.TicksOf(ms);

    private sealed class SlowQueuedEvent : KilnEvent;

    [Fact]
    public void A_slow_service_handler_is_named_once_per_session()
    {
        ServiceTick.Add("kiln fast", (in TickInfo _) => Spend(10));
        ServiceTick.Add("kiln craft stock", (in TickInfo _) => Spend(300));
        ServiceTick.Add("kiln medium", (in TickInfo _) => Spend(100));
        PreTiming.BeginStep();
        Step();
        Assert.Equal(new[] { "kiln craft stock took 300 ms in Pre" }, _warned);
        Assert.Equal("kiln craft stock", PreTiming.Worst(out var ms)?.Name);
        Assert.Equal(300, ms, 3);
        PreTiming.BeginStep();
        Step(3);
        Assert.Single(_warned);  // once per session, however often it is slow
        PreTiming.NewSession();
        Step();
        Assert.Equal(2, _warned.Count);
        Assert.Equal("kiln craft stock took 300 ms in Pre", _warned[1]);
    }

    [Fact]
    public void The_steps_GC_pause_is_what_passed_since_the_step_began()
    {
        PreTiming.BeginStep();
        Assert.Equal(0, PreTiming.StepPauseMs());
        _pause += TimeSpan.FromMilliseconds(12.5);
        Assert.Equal(12.5, PreTiming.StepPauseMs(), 3);
        PreTiming.BeginStep();
        Assert.Equal(0, PreTiming.StepPauseMs());
    }

    [Fact]
    public void The_totals_name_what_the_time_and_the_allocations_went_to()
    {
        // the owner's hosted world: "host" took 6.5-9 s a minute and no line said which handlers
        byte[]? kept = null;
        ServiceTick.Add("kiln long", (in TickInfo _) => Spend(3));
        ServiceTick.Add("kiln hungry", (in TickInfo _) => { Spend(1); kept = new byte[1 << 20]; });
        PreTiming.TakeTotals();
        for (var i = 0; i < 4; i++)
        {
            PreTiming.BeginStep();
            Step();
        }
        var lines = PreTiming.TakeTotals();
        GC.KeepAlive(kept);
        Assert.StartsWith("handlers by time, 16.0 ms in all: kiln long (Pre) 12.0 ms / 4 (max 3.0), ", lines[0]);
        Assert.Matches(@"in all: kiln hungry \(Pre\) 4\.0 ms / 4 \(max 1\.0\), 409[6-9] KB", lines[1]);
        Assert.StartsWith("handlers by time, 0.0 ms in all: ", PreTiming.TakeTotals()[0]);  // they start over
    }

    [Fact]
    public void What_hooks_allocate_between_the_Pre_and_the_Post_is_not_the_first_Posts()
    {
        var post = new PreTiming.Label("mod quiet", "Post");
        PreTiming.BeginStep();
        var kept = new byte[1 << 20];  // a hook's handler, in the game's own step
        PreTiming.BeginWork();
        PreTiming.Account(post, PreTiming.TicksOf(1));
        PreTiming.EndWork();
        GC.KeepAlive(kept);
        Assert.Matches(@"mod quiet \(Post\) 1\.0 ms / 1 \(max 1\.0\), [0-9] KB", PreTiming.TakeTotals()[1]);
    }

    [Fact]
    public void A_slow_handler_whose_step_waited_for_a_GC_says_so()
    {
        // 0.2.0-dev.32.37, the owner's hosted world under Wine: "kiln gc pacing took 1341 ms in Pre", and the stats line's GC
        // "pause +1369.59 ms": the collection waited for the runtime to stop the threads, the handler itself did nothing slow
        ServiceTick.Add("kiln quick part", (in TickInfo _) => Spend(1));
        ServiceTick.Add("kiln gc-held part", (in TickInfo _) =>
        {
            Spend(1341);
            _pause += TimeSpan.FromMilliseconds(1330);
        });
        PreTiming.BeginStep();
        Step();
        var line = Assert.Single(_warned);
        Assert.StartsWith("kiln gc-held part took 1341 ms in Pre (1330 ms of this step were GC pauses", line);
        Assert.Contains("wineserver", line);
        // a step's GC pauses under 50 ms are no part of the line
        Assert.Equal("x took 300 ms in Pre", PreTiming.WarnText("x", 300, 49));
    }

    [Fact]
    public void A_step_names_only_a_handler_of_at_least_50_ms()
    {
        ServiceTick.Add("kiln quick", (in TickInfo _) => Spend(49));
        PreTiming.BeginStep();
        Step();
        Assert.Null(PreTiming.Worst(out _));
        Assert.Empty(_warned);
        ServiceTick.Add("kiln slower", (in TickInfo _) => Spend(60));
        PreTiming.BeginStep();
        Step();
        Assert.Equal("kiln slower", PreTiming.Worst(out var ms)?.Name);
        Assert.Equal(60, ms, 3);
        Assert.Empty(_warned);  // 60 ms: tick-stats' worst step, not a warning
        PreTiming.BeginStep();
        Assert.Null(PreTiming.Worst(out _));  // the next step starts empty
    }

    [Fact]
    public void A_slow_queued_event_is_named_by_its_type()
    {
        Events.On<SlowQueuedEvent>(_ => Spend(400));
        Events.Enqueue(new SlowQueuedEvent());
        PreTiming.BeginStep();
        Step();
        Assert.Equal(new[] { "kiln queued event SlowQueuedEvent took 400 ms in Pre" }, _warned);
        Assert.Equal("kiln queued event SlowQueuedEvent", PreTiming.Worst(out _)?.Name);
    }

    [Fact]
    public void A_throwing_handler_is_still_timed_and_the_next_one_is_not_charged()
    {
        ServiceTick.Add("kiln slow and bad", (in TickInfo _) =>
        {
            Spend(260);
            throw new InvalidOperationException("tick boom");
        });
        ServiceTick.Add("kiln after", (in TickInfo _) => Spend(1));
        PreTiming.BeginStep();
        Step();
        Assert.Equal(new[] { "kiln slow and bad took 260 ms in Pre" }, _warned);
        Assert.True(Backend.Logged("tick boom"));
    }

    private sealed class AllocationQueuedEvent : KilnEvent;

    [Fact]
    public void Timing_the_first_queued_dispatch_does_not_allocate_a_label()
    {
        Events.On<AllocationQueuedEvent>(_ => Spend(60));
        Events.Post(new AllocationQueuedEvent()); // warm the event bus, but not its queued timing label
        Events.Enqueue(new AllocationQueuedEvent());
        var before = GC.GetAllocatedBytesForCurrentThread();
        Events.DrainQueued();
        _ = PreTiming.Worst(out _)?.Utf8;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Writing_a_slow_warning_is_not_charged_to_the_next_handler()
    {
        PreTiming.Warn = text => { _warned.Add(text); Spend(800); };
        ServiceTick.Add("kiln slow", (in TickInfo _) => Spend(300));
        ServiceTick.Add("kiln fast after warning", (in TickInfo _) => Spend(1));
        PreTiming.BeginStep();
        Step();
        Assert.Equal(new[] { "kiln slow took 300 ms in Pre" }, _warned);
        Assert.Equal("kiln slow", PreTiming.Worst(out _)?.Name);
    }

    [Fact]
    public void The_first_slow_note_does_not_allocate_its_encoded_name()
    {
        var warm = new PreTiming.Label("warm");
        _ = warm.Utf8;
        var label = new PreTiming.Label("kiln cold note");
        var before = GC.GetAllocatedBytesForCurrentThread();
        _ = label.Utf8;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Timing_a_call_allocates_nothing()
    {
        PreTiming.ResetForTests();  // the real clock
        PreTiming.WarnTicks = long.MaxValue;  // a busy machine can hold a call for 250 ms, and a warning is a text
        var label = new PreTiming.Label("kiln probe");
        var t = PreTiming.Now();
        for (var i = 0; i < 100; i++) t = PreTiming.Lap(label, t);  // warm up
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++)
        {
            PreTiming.BeginStep();
            t = PreTiming.Lap(label, t);
            PreTiming.Account(label, PreTiming.TicksOf(60));  // a slow step's bookkeeping too (no warning below 250 ms)
            _ = PreTiming.Worst(out _);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Consecutive_fast_service_handlers_read_clock_once_per_handler()
    {
        var reads = 0;
        PreTiming.Clock = () => { reads++; return _now; };
        PreTiming.BeginStep();
        reads = 0;
        Step();
        var baseline = reads;

        for (var i = 0; i < 5; i++) ServiceTick.Add($"kiln fast {i}", (in TickInfo _) => Spend(1));
        PreTiming.BeginStep();
        reads = 0;
        Step();
        // Each added fast service handler costs exactly 1 timestamp read (Lap reuses prior timestamp for Enter
        // and skips the post-account re-read when no slow warning was written), down from 3 reads per handler.
        Assert.Equal(5, reads - baseline);
    }

    [Fact]
    public void A_Post_label_warns_with_Post_phase_and_GC_context()
    {
        Assert.Equal("mod x took 3554 ms in Post", PreTiming.WarnText("mod x", 3554, 49, "Post"));
        Assert.StartsWith("mod x took 3554 ms in Post (120 ms of this step were GC pauses",
            PreTiming.WarnText("mod x", 3554, 120, "Post"));

        var label = new PreTiming.Label("mod slow-post (Post)", "Post", "mod slow-post");
        PreTiming.BeginStep();
        PreTiming.Account(label, PreTiming.TicksOf(3554));
        Assert.Equal(new[] { "mod slow-post took 3554 ms in Post" }, _warned);
        Assert.Equal("mod slow-post (Post)", PreTiming.Worst(out var ms)?.Name);
        Assert.Equal(3554, ms, 3);
        Assert.Equal("\"mod slow-post (Post)\" took 3554 ms", PreTiming.LastWorst());

        // Once per session for Post, independent of Pre.
        PreTiming.BeginStep();
        PreTiming.Account(label, PreTiming.TicksOf(400));
        Assert.Single(_warned);
        PreTiming.NewSession();
        PreTiming.Account(label, PreTiming.TicksOf(400));
        Assert.Equal(2, _warned.Count);
        Assert.Equal("mod slow-post took 400 ms in Post", _warned[1]);
    }

    [Fact]
    public void StepTop_tracks_the_slowest_handler_below_50ms_across_Pre_and_Post()
    {
        var pre = new PreTiming.Label("mod pre-heavy");
        var post = new PreTiming.Label("mod post-heavy (Post)", "Post", "mod post-heavy");
        PreTiming.BeginStep();
        Assert.Null(PreTiming.StepTop(out _));

        PreTiming.Account(pre, PreTiming.TicksOf(12));
        Assert.Null(PreTiming.Worst(out _));  // still below 50 ms worst.hostSlow mark
        Assert.Equal("mod pre-heavy", PreTiming.StepTop(out var ms)?.Name);
        Assert.Equal(12, ms, 3);

        PreTiming.Account(post, PreTiming.TicksOf(38));
        Assert.Null(PreTiming.Worst(out _));
        Assert.Equal("mod post-heavy (Post)", PreTiming.StepTop(out ms)?.Name);
        Assert.Equal(38, ms, 3);

        PreTiming.BeginStep();
        Assert.Null(PreTiming.StepTop(out _));
    }
}
