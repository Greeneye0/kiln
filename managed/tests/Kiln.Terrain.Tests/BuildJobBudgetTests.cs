// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 0.2.0-dev.32.18 a job uses its whole CellsPerTick: when a slice of whole blocks is smaller than the budget, more
// slices follow in the same tick, but a leftover smaller than the next whole block waits for the next tick instead of
// splitting the block (a block is split only when the whole budget is smaller than it).
[Collection(nameof(BuildGuardTests))]
public sealed class BuildJobBudgetTests
{
    private static KilnHarness Start(int cellsPerTick)
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = cellsPerTick, MinimumTicksPerSecond = 0 }));
        return kiln;
    }

    // Runs the job to its end; the cells of the slices written in each tick.
    private static (BuildJob Job, List<long> PerTick, List<CellBox> Slices) RunJob(KilnHarness kiln, CellBox box, uint actor)
    {
        var slices = new List<CellBox>();
        var tick = 0L;
        using var handler = kiln.Run(() => Events.On<BuildEditingEvent>(e => { if (e.Kind == BuildEditKind.Write) { slices.Add(e.Box); tick += e.Box.Count; } }));
        var job = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3), new BuildOptions { Actor = new EntityId(actor) }));
        var perTick = new List<long>();
        for (var i = 0; i < 100 && !job.Completed.IsCompleted; i++)
        {
            tick = 0;
            kiln.Step();
            perTick.Add(tick);
        }
        Assert.True(job.Completed.IsCompleted);
        return (job, perTick, slices);
    }

    [Fact]
    public void A_job_adds_slices_in_the_same_tick_while_its_budget_lasts()
    {
        using var kiln = Start(cellsPerTick: 3072);  // a block layer and a half
        var box = new CellBox(64, 104, 64, 16, 16, 48);  // six layers of 2 x 2 blocks (2048 cells each)
        var (job, perTick, slices) = RunJob(kiln, box, 93101);
        Assert.True(job.Completed.Result.Succeeded, job.Completed.Result.Reason);
        Assert.Equal([3072L, 3072, 3072, 3072], perTick);  // one slice per tick took six ticks
        Assert.All(slices, s => Assert.True(s.Count % 512 == 0, $"slice {s} is not whole blocks"));
        Assert.Equal(24, FakeBuildTable.BlockCommits);    // each block once
        Assert.All(kiln.Run(() => Build.Read(box)), v => Assert.Equal(Voxel.Of(3), v));
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));
    }

    [Fact]
    public void A_leftover_smaller_than_the_next_block_waits_for_the_next_tick()
    {
        using var kiln = Start(cellsPerTick: 1000);  // a block fits, two do not
        var box = new CellBox(64, 104, 64, 16, 8, 8);  // two blocks in a row
        var (job, perTick, slices) = RunJob(kiln, box, 93102);
        Assert.True(job.Completed.Result.Succeeded, job.Completed.Result.Reason);
        Assert.Equal([new CellBox(64, 104, 64, 8, 8, 8), new CellBox(72, 104, 64, 8, 8, 8)], slices);
        Assert.Equal([512L, 512], perTick);
        Assert.Equal(2, FakeBuildTable.BlockCommits);
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));
    }

    [Fact]
    public void A_job_a_leftover_could_not_serve_goes_first_the_next_tick_and_is_not_starved()
    {
        // The big job takes two rows of blocks (8192 cells) a tick and leaves 256, less than a block, every tick. Were the
        // small job only ever given that leftover (nothing) with the big job first again every tick, it would wait for the
        // whole big one (16 ticks).
        using var kiln = Start(cellsPerTick: 8192 + 256);
        var big = kiln.Run(() => Build.StartJob(new CellBox(64, 104, 64, 64, 32, 64), (_, _) => Voxel.Of(3),
            new BuildOptions { Actor = new EntityId(93104) }));
        var small = kiln.Run(() => Build.StartJob(new CellBox(200, 104, 200, 16, 16, 16), (_, _) => Voxel.Of(4),
            new BuildOptions { Actor = new EntityId(93105) }));
        for (var i = 0; i < 4 && !small.Completed.IsCompleted; i++) kiln.Step();
        Assert.True(small.Completed.IsCompleted, $"the small job did {small.Progress.CellsProcessed} cells in 4 ticks beside the big one");
        Assert.True(small.Completed.Result.Succeeded, small.Completed.Result.Reason);
        Assert.False(big.Completed.IsCompleted);
        Assert.True(big.Progress.CellsProcessed > 8192);  // the big one kept going too
        kiln.StepUntil(() => big.Completed.IsCompleted, 40);
        Assert.True(big.Completed.Result.Succeeded, big.Completed.Result.Reason);
        Assert.All(kiln.Run(() => Build.Read(new CellBox(200, 104, 200, 16, 16, 16))), v => Assert.Equal(Voxel.Of(4), v));
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));
    }

    [Fact]
    public void A_job_left_unfinished_at_a_server_stop_does_not_change_the_next_servers_order()
    {
        using (var stopped = Start(cellsPerTick: 512))
        {
            stopped.Run(() => Build.StartJob(new CellBox(64, 104, 64, 16, 16, 16), (_, _) => Voxel.Of(3), new BuildOptions { Actor = new EntityId(93106) }));
            stopped.Step();
        }
        using var kiln = Start(cellsPerTick: 512);
        var jobs = kiln.Run(() => new[] { 64, 128 }.Select(x => Build.StartJob(new CellBox(x, 104, 64, 16, 16, 16), (_, _) => Voxel.Of(3),
            new BuildOptions { Actor = new EntityId(93107) })).ToArray());
        kiln.Step();
        Assert.Equal([512L, 0L], jobs.Select(j => j.Progress.CellsProcessed));  // the job asked for first goes first
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));
    }

    [Fact]
    public void A_cancel_rollback_uses_the_whole_budget_too()
    {
        using var kiln = Start(cellsPerTick: 3072);
        var box = new CellBox(64, 104, 64, 16, 16, 48);
        var job = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3), new BuildOptions { Actor = new EntityId(93103) }));
        kiln.StepUntil(() => job.Progress.CellsProcessed >= 9216, 10);
        kiln.Run(job.Cancel);
        FakeBuildTable.ResetCounts();
        var ticks = kiln.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.True(job.Completed.Result.RollbackComplete, job.Completed.Result.Reason);
        Assert.True(ticks <= 4, $"rollback of 9216 cells at 3072 per tick took {ticks} ticks");
        Assert.All(FakeBuildTable.WriteBoxes, w => Assert.True(w.Count % 512 == 0, $"rollback write {w} is not whole blocks"));
        Assert.All(kiln.Run(() => Build.Read(box)), v => Assert.Equal(Voxel.Air, v));
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));
    }
}
