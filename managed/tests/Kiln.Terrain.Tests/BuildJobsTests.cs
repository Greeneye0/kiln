// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildJobsTests
{
    [Fact]
    public void Jobs_share_the_server_budget_load_first_and_cancel_with_sliced_rollback()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 10 }));
        var box = new CellBox(64, 104, 64, 8, 1, 1);
        var a = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3), new BuildOptions { Actor = new EntityId(92001) }));
        var b = kiln.Run(() => Build.StartJob(box.Offset(new CellPos(0, 2, 0)), (_, _) => Voxel.Of(4), new BuildOptions { Actor = new EntityId(92002) }));
        FakeBuildTable.Loaded = false;
        kiln.Step();
        Assert.Equal(0, a.Progress.CellsProcessed + b.Progress.CellsProcessed);
        Assert.Equal(0, FakeBuildTable.Commits);
        FakeBuildTable.Loaded = true;
        kiln.Step();
        Assert.Equal(2, a.Progress.CellsProcessed + b.Progress.CellsProcessed);
        kiln.Step();
        Assert.Equal(2, a.Progress.CellsProcessed);
        Assert.Equal(2, b.Progress.CellsProcessed);
        kiln.Run(() => { a.Cancel(); b.Cancel(); });
        kiln.StepUntil(() => a.Completed.IsCompleted && b.Completed.IsCompleted, 30);
        Assert.True(a.Completed.Result.Canceled);
        Assert.True(a.Completed.Result.RollbackComplete);
        Assert.True(b.Completed.Result.RollbackComplete);
        Assert.All(kiln.Run(() => Build.Read(box)), v => Assert.Equal(Voxel.Air, v));
        Assert.Empty(Build.History("player:92001"));
    }

    [Fact]
    public void Successful_job_is_one_edit_and_a_callback_failure_rolls_back()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        var box = new CellBox(64, 104, 64, 6, 1, 1);
        var job = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3), new BuildOptions { Actor = new EntityId(92003) }));
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.True(job.Completed.Result.Succeeded);
        Assert.Equal(6, job.Progress.CellsProcessed);
        Assert.Single(Build.History("player:92003"));
        var failed = kiln.Run(() => Build.StartJob(box, (p, _) => p.X >= 66 ? throw new Exception("kernel failed") : Voxel.Of(5),
            new BuildOptions { Actor = new EntityId(92004) }));
        kiln.StepUntil(() => failed.Completed.IsCompleted, 30);
        Assert.False(failed.Completed.Result.Succeeded);
        Assert.Contains("kernel failed", failed.Completed.Result.Reason);
        Assert.True(failed.Completed.Result.RollbackComplete);
        Assert.All(kiln.Run(() => Build.Read(box)), v => Assert.Equal(Voxel.Of(3), v));
    }

    // 1.0: a job is paced, so a zone check can refuse it after earlier slices are written: its result says how much was.
    [Fact]
    public void A_job_refused_partway_says_how_much_it_had_written()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        var box = new CellBox(64, 104, 64, 6, 1, 1);
        FakeBuildTable.ZoneAfterWrites = 2;  // two slices of two cells, then "could not be checked"
        var job = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3),
            new BuildOptions { Actor = new EntityId(92005), Flags = BuildFlags.RespectZones }));
        kiln.StepUntil(() => job.Completed.IsCompleted, 30);
        var result = job.Completed.Result;
        Assert.False(result.Succeeded);
        Assert.Equal("the protection zones there could not be checked", result.Reason);
        Assert.Equal((4L, true, 0L), (result.CellsChanged, result.RollbackComplete, result.JournalId));
        Assert.All(kiln.Run(() => Build.Read(box)), v => Assert.Equal(Voxel.Air, v));
    }

    [Fact]
    public void Low_tick_rate_pauses_jobs_and_cancellation_until_the_threshold_is_changed()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness(new KilnHarnessOptions { WallDeltaMs = 200 });
        kiln.Step(2); FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 10 }));
        var job = kiln.Run(() => Build.StartJob(new CellBox(64, 104, 64, 4096, 2048, 1), (_, _) => Voxel.Of(3)));
        kiln.Step(2);
        Assert.Equal(BuildJobState.Paused, job.Progress.State);
        Assert.Equal(0, FakeBuildTable.Commits);
        kiln.Run(job.Cancel);
        kiln.Step();
        Assert.False(job.Completed.IsCompleted);
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.True(job.Completed.Result.Canceled);
        Assert.True(job.Completed.Result.RollbackComplete);
    }

    [Fact]
    public void A_later_edit_wins_over_cancel_rollback_and_an_unloaded_mod_is_never_called_again()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2); FakeBuildTable.Reset();
        var mod = kiln.Load<TerrainFixture>(new ModManifest("build-job-unload"));
        kiln.Step(2);
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        var calls = 0;
        var box = new CellBox(64, 104, 64, 6, 1, 1);
        var job = kiln.As(mod, () => Build.StartJob(box, (_, _) => { calls++; return Voxel.Of(3); }));
        kiln.Step();
        Assert.Equal(2, calls);
        kiln.Run(() => Build.Write(box with { SizeX = 1 }, [Voxel.Of(9)], new BuildOptions { Journal = false }));
        kiln.Unload(mod, checkCollected: false);
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.Equal(2, calls);
        Assert.True(job.Completed.Result.Canceled);
        Assert.False(job.Completed.Result.RollbackComplete);
        Assert.Equal(new[] { Voxel.Of(9), Voxel.Air, Voxel.Air, Voxel.Air, Voxel.Air, Voxel.Air }, kiln.Run(() => Build.Read(box)));
        Assert.Single(Build.History("build-job-unload"));
    }

    [Fact]
    public void Invalid_settings_and_job_options_refuse_without_writes()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2); FakeBuildTable.Reset();
        kiln.Run(() =>
        {
            Assert.True(Build.TransactionsAvailable);
            Assert.True(Build.JobsAvailable);
            Assert.Throws<ArgumentOutOfRangeException>(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 0 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => Build.ConfigureJobs(new BuildJobSettings { MinimumTicksPerSecond = double.NaN }));
            var box = new CellBox(64, 104, 64, 1, 1, 1);
            Assert.Throws<ArgumentException>(() => Build.StartJob(box, (_, v) => v, new BuildOptions { Journal = false }));
            Assert.Throws<ArgumentException>(() => Build.StartJob(box, (_, v) => v, new BuildOptions { Flags = BuildFlags.DryRun }));
            Assert.Throws<ArgumentException>(() => Build.StartJob(default, (_, v) => v));
        });
        Assert.Equal(0, FakeBuildTable.Commits);
    }

    [Fact]
    public void A_native_partial_write_failure_is_included_in_the_cancel_rollback()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2); FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        var box = new CellBox(64, 104, 64, 2, 1, 1);
        var job = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3), new BuildOptions { Actor = new EntityId(92005) }));
        FakeBuildTable.FailAfterFirstCell = true;
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.False(job.Completed.Result.Succeeded);
        Assert.All(kiln.Run(() => Build.Read(box)), v => Assert.Equal(Voxel.Air, v));
        Assert.True(job.Completed.Result.RollbackComplete);
    }

    [Fact]
    public void Server_stop_settles_pending_jobs_without_deferring_old_world_writes_to_a_new_session()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2); FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        var job = kiln.Run(() => Build.StartJob(new CellBox(64, 104, 64, 32, 1, 1), (_, _) => Voxel.Of(3),
            new BuildOptions { Actor = new EntityId(92007) }));
        kiln.Step();
        kiln.Stop();
        Assert.True(job.Completed.IsCompleted);
        Assert.True(job.Completed.Result.Canceled);
        Assert.False(job.Completed.Result.RollbackComplete);
        Assert.Contains("server", job.Completed.Result.Reason);
        Assert.Empty(Build.History("player:92007"));
    }

    [Fact]
    public void Pausing_does_not_expire_a_tiles_active_loading_window()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness(new KilnHarnessOptions { WallDeltaMs = 200 });
        kiln.Step(2); FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 10 }));
        var job = kiln.Run(() => Build.StartJob(new CellBox(64, 104, 64, 4, 1, 1), (_, _) => Voxel.Of(3)));
        FakeBuildTable.Loaded = false;
        // Deterministic clock seam: no sleeping. Model a wait that started well before the paused interval.
        var clock = typeof(BuildJob).GetField("_loadingSince", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? typeof(BuildJob).GetField("_deadline", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(clock);
        kiln.Run(() => clock.SetValue(job, TimeSpan.FromMilliseconds(Environment.TickCount64) - TimeSpan.FromHours(1)));
        kiln.Step();
        Assert.Equal(BuildJobState.Paused, job.Progress.State);
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        kiln.Step();
        Assert.Equal(BuildJobState.Waiting, job.Progress.State);
        FakeBuildTable.Loaded = true;
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.True(job.Completed.Result.Succeeded);
    }

    [Fact]
    public void A_large_valid_tile_timeout_does_not_overflow_the_job_clock()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2); FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        var job = kiln.Run(() => Build.StartJob(new CellBox(64, 104, 64, 2, 1, 1), (_, _) => Voxel.Of(3),
            new BuildOptions { LoadTimeout = TimeSpan.MaxValue }));
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.True(job.Completed.Result.Succeeded);
    }

    // 32.18: BuildOptions.LoadTimeout = Timeout.InfiniteTimeSpan is no deadline for a job, as for WriteAsync and the other
    // edits that wait through Build.Load. On the old code StartJob refused it as a negative timeout (ArgumentException at
    // the StartJob line), and past that the job compared the time it had waited with -1 ms, so with the tiles missing it
    // rolled back at its first step ("did not stream in in time"). Any other negative timeout is still refused.
    [Fact]
    public void An_infinite_tile_timeout_lets_a_job_wait_without_an_end()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2); FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        var job = kiln.Run(() => Build.StartJob(new CellBox(64, 104, 64, 2, 1, 1), (_, _) => Voxel.Of(3),
            new BuildOptions { LoadTimeout = Timeout.InfiniteTimeSpan }));
        FakeBuildTable.Loaded = false;
        kiln.Step(5);
        Assert.Equal(BuildJobState.Waiting, job.Progress.State);
        Assert.False(job.Completed.IsCompleted);
        FakeBuildTable.Loaded = true;
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.True(job.Completed.Result.Succeeded);
        kiln.Run(() =>
        {
            Assert.Throws<ArgumentException>(() => Build.StartJob(new CellBox(64, 104, 64, 2, 1, 1), (_, v) => v,
                new BuildOptions { LoadTimeout = TimeSpan.FromMilliseconds(-2) }));
        });
    }

    [Fact]
    public void A_job_addresses_only_the_cells_its_edit_changes()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2); FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 8, MinimumTicksPerSecond = 0 }));
        var box = new CellBox(64, 104, 64, 8, 1, 1);
        // a native write addresses every unmasked cell (a kept write takes those out of the transient journal), so a job
        // must not address the cells its kernel returned unchanged
        var job = kiln.Run(() => Build.StartJob(box, (p, v) => p.X < 66 ? Voxel.Of(3) : v));
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.True(job.Completed.Result.Succeeded);
        Assert.Equal(2, FakeBuildTable.LastWriteAddressed);
        Assert.Equal(2, job.Progress.CellsChanged);
        FakeBuildTable.LastWriteAddressed = -1;
        var noop = kiln.Run(() => Build.StartJob(box, (_, v) => v));
        kiln.StepUntil(() => noop.Completed.IsCompleted, 20);
        Assert.True(noop.Completed.Result.Succeeded);
        Assert.Equal(-1, FakeBuildTable.LastWriteAddressed); // nothing to change: no write at all
    }

    [Fact]
    public void A_job_larger_than_its_owners_history_says_up_front_that_it_may_not_be_undoable()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2); FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 8, MinimumTicksPerSecond = 0 }));
        var big = new BuildOptions { Actor = new EntityId(92030) };
        kiln.Run(() => Build.ConfigureHistory(new BuildHistoryDepth { Cells = 4 }, "player:92030"));
        var box = new CellBox(64, 104, 64, 8, 1, 1);
        var job = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3), big));
        Assert.True(job.Progress.NotUndoable); // before any tick
        Assert.Contains("history", job.Progress.NotUndoableReason);
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.True(job.Completed.Result.Succeeded); // not refused
        Assert.True(job.Completed.Result.NotUndoable);
        Assert.Contains("history", job.Completed.Result.NotUndoableReason);
        var small = kiln.Run(() => Build.StartJob(box with { SizeX = 2 }, (_, _) => Voxel.Of(4), new BuildOptions { Actor = new EntityId(92031) }));
        Assert.False(small.Progress.NotUndoable);
        Assert.Equal("", small.Progress.NotUndoableReason);
        kiln.StepUntil(() => small.Completed.IsCompleted, 20);
        Assert.False(small.Completed.Result.NotUndoable);
    }
}
