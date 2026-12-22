// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 1.0 a job's rollback puts its water back at the pace of an undo (128 steps a tick, all rollbacks together), where
// it took one step a tick. Actors 96331-96340.
public sealed partial class WaterTests
{
    private sealed class MillisecondClock : IDisposable  // one more at every look
    {
        private readonly Func<long> _real = EditPace.Clock;
        private long _now;
        public MillisecondClock() => EditPace.Clock = () => _now += System.Diagnostics.Stopwatch.Frequency / 1000;
        public void Dispose() => EditPace.Clock = _real;
    }

    // A job that drained the box and is held open.
    private static BuildJob Drained(KilnHarness kiln, CellBox box, BuildOptions options)
    {
        var job = kiln.Run(() => Build.StartJob(new CellBox(32, 104, 32, 1, 1, 1), (_, v) => v, options));
        kiln.Run(() =>
        {
            job.Hold();
            var cleared = Water.Clear(box, new() { Actor = options.Actor, Transaction = job.Options.Transaction, ColumnsPerStep = 4096 });
            Assert.True(cleared.IsCompletedSuccessfully && cleared.Result.Ok, cleared.Exception?.ToString());
        });
        return job;
    }

    [Theory]
    [InlineData(8192)]
    [InlineData(2)]  // water takes none of the cells
    public void A_canceled_job_puts_its_water_back_at_the_undos_pace(int cellsPerTick)
    {
        using var kiln = Start(out var f);
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = cellsPerTick, MinimumTicksPerSecond = 0 }));
        Full(f, Basin);
        var job = Drained(kiln, BasinBox, new() { Actor = new(96331) });
        Assert.Equal(0, Total(f));
        kiln.Run(job.Cancel);
        var ticks = kiln.StepUntil(() => job.Completed.IsCompleted, 10);  // 512 cells of water
        Assert.True(job.Completed.Result.RollbackComplete, job.Completed.Result.Reason);
        Assert.InRange(ticks, 4, 6);
        Assert.Equal(BasinUnits, Total(f));
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));
    }

    [Fact]
    public void A_rollbacks_water_stays_inside_the_jobs_own_time()
    {
        using var kiln = Start(out var f);
        using var clock = new MillisecondClock();
        Full(f, Basin);
        var job = Drained(kiln, BasinBox, new() { Actor = new(96332), MillisecondsPerTick = 32 });
        kiln.Run(job.Cancel);
        var most = 0;
        kiln.StepUntil(() =>
        {
            most = Math.Max(most, f.Calls.Count(c => c == "water add"));
            f.Calls.Clear();
            return job.Completed.IsCompleted;
        }, 40);
        Assert.InRange(most, 16, 32);
        Assert.True(job.Completed.Result.RollbackComplete, job.Completed.Result.Reason);
        Assert.Equal(BasinUnits, Total(f));
    }

    [Fact]
    public void Rollbacks_share_the_water_steps_of_a_tick_and_none_stands_still()
    {
        using var kiln = Start(out var f);
        Full(f, Basin);
        var first = Drained(kiln, BasinBox with { SizeX = 8 }, new() { Actor = new(96333) });
        var second = Drained(kiln, BasinBox with { X = 72, SizeX = 8 }, new() { Actor = new(96334) });
        kiln.Run(() => { first.Cancel(); second.Cancel(); });
        f.Calls.Clear();
        kiln.Step();
        Assert.InRange(f.Calls.Count, 128, 129);
        kiln.StepUntil(() => first.Completed.IsCompleted && second.Completed.IsCompleted, 10);
        Assert.True(first.Completed.Result.RollbackComplete && second.Completed.Result.RollbackComplete);
        Assert.Equal(BasinUnits, Total(f));
    }

    [Fact]
    public void A_rollback_goes_on_to_its_cells_in_the_tick_its_water_is_done()
    {
        using var kiln = Start(out var f);
        var soil = new CellBox(96, 104, 64, 4, 4, 4);
        var options = new BuildOptions { Actor = new(96335) };
        var job = kiln.Run(() => Build.StartJob(new CellBox(32, 104, 32, 1, 1, 1), (_, v) => v, options));
        kiln.Run(() =>
        {
            job.Hold();
            var filled = Water.Fill(Box, new() { Actor = options.Actor, Transaction = job.Options.Transaction, ColumnsPerStep = 4096 });
            Assert.True(filled.IsCompletedSuccessfully && filled.Result.Ok, filled.Exception?.ToString());
            Build.Write(soil, Enumerable.Repeat(Voxel.Of(3), 64).ToArray(), job.Options);
        });
        kiln.Run(job.Cancel);
        Assert.InRange(kiln.StepUntil(() => job.Completed.IsCompleted, 10), 1, 2);
        Assert.Equal(0, Total(f));
        Assert.All(kiln.Run(() => Build.Read(soil)), v => Assert.Equal(Voxel.Air, v));
    }
}
