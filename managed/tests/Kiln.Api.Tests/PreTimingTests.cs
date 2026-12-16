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
    public void Lap_reads_the_clock_once_on_normal_and_noted_paths_and_twice_only_when_warning()
    {
        var clockReads = 0;
        PreTiming.Clock = () => { clockReads++; return _now; };
        var label = new PreTiming.Label("kiln lap count");

        // Fast call (< NoteMs): exactly 1 clock read
        var start = _now;
        Spend(5);
        clockReads = 0;
        var next = PreTiming.Lap(label, start);
        Assert.Equal(1, clockReads);
        Assert.Equal(_now, next);

        // Noted call (NoteMs <= t <= WarnMs): still 1 clock read
        start = _now;
        Spend(80);
        clockReads = 0;
        next = PreTiming.Lap(label, start);
        Assert.Equal(1, clockReads);
        Assert.Equal(_now, next);
        Assert.Equal("kiln lap count", PreTiming.Worst(out _)?.Name);

        // First slow warning (> WarnMs): 2 clock reads so warning output time is excluded
        PreTiming.Warn = text => { _warned.Add(text); Spend(150); };
        start = _now;
        Spend(300);
        clockReads = 0;
        next = PreTiming.Lap(label, start);
        Assert.Equal(2, clockReads);
        Assert.Equal(_now, next);
        Assert.Single(_warned);

        // Subsequent slow call in the same session (already warned): back to 1 clock read
        start = _now;
        Spend(300);
        clockReads = 0;
        next = PreTiming.Lap(label, start);
        Assert.Equal(1, clockReads);
        Assert.Equal(_now, next);
        Assert.Single(_warned);
    }

    [Fact]
    public void ServiceTick_idle_step_reuses_timestamps_and_skips_empty_links_and_queue()
    {
        var clockReads = 0;
        PreTiming.Clock = () => { clockReads++; return _now; };

        for (var i = 0; i < 10; i++)
            ServiceTick.Add($"kiln idle {i}", (in TickInfo _) => { });

        // Warm up first step (autostart/init)
        PreTiming.BeginStep();
        Step();

        clockReads = 0;
        PreTiming.BeginStep();
        Step();
        // 1 initial Now + 1 Lap(Notices) + 1 Lap(CapRows) + 10 handlers * 1 Lap = 13 reads
        // (before optimization: 1 + 2 Links + 2 Notices + 2 CapRows + 1 DrainQueued + 1 Now + 10 * 3 = 39 reads)
        Assert.Equal(13, clockReads);

        // Holding() still reports the active service handler name using the reused timestamp
        string? holding = null;
        ServiceTick.Add("kiln active probe", (in TickInfo _) =>
        {
            Spend(42);
            holding = PreTiming.Holding();
        });
        PreTiming.BeginStep();
        PreTiming.BeginWork();
        try { Step(); }
        finally { PreTiming.EndWork(); }
        Assert.NotNull(holding);
        Assert.Contains("kiln active probe", holding);
    }
}
