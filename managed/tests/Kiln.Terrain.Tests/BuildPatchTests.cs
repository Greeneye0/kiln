// SPDX-License-Identifier: MIT
extern alias kbuild;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 0.2.0-dev.32.18: prepared block writes. Build.ReadInto, Build.Snapshot, BuildPatchSet (filled on any thread),
// Build.ApplyPatches (one native write_blocks call per apply, the fake's in FakeBuildTable) and Build.StartPatchJob, and the
// journal's compose index that keeps thousands of block patches linear. All of it is new API: on the code before 0.2.0-dev.32.18
// none of these tests compiles. The compose test is the exception: it holds on the old code too, as it checks the indexed
// compose against the old full scan, cell for cell.
[Collection(nameof(BuildGuardTests))]
public sealed class BuildPatchTests : IDisposable
{
    private const int B = FakeBuildTable.Block;
    private const int Per = B * B * B;
    private static readonly Voxel Air = Voxel.Air;

    public void Dispose() => FakeBuildTable.PatchRows(false);

    // Only the paced jobs override the harness's default budget.
    private static KilnHarness Start(bool patches = true, int? cellsPerTick = null)
    {
        FakeBuildTable.Use();
        FakeBuildTable.PatchRows(patches);
        var kiln = new KilnHarness();
        kiln.Capabilities.Override("build.read", true);
        kiln.Capabilities.Override("build.write", true);
        kiln.Step(2);
        FakeBuildTable.Reset();
        if (cellsPerTick is { } budget)
            kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = budget, MinimumTicksPerSecond = 0 }));
        else
            kiln.Run(kbuild::Kiln.Journal.TrimServer);  // ConfigureJobs also trims history.
        return kiln;
    }

    [Fact]
    public void A_paced_patch_fixture_does_not_slow_the_next_unpaced_fixture()
    {
        using (var paced = Start(cellsPerTick: Per))
        {
            Assert.Equal(Per, Build.JobSettings.CellsPerTick);
            Assert.Equal(0, Build.JobSettings.MinimumTicksPerSecond);
        }
        using var ordinary = Start();
        Assert.Equal(new BuildJobSettings(), Build.JobSettings);
    }

    private static void ResetJobs(KilnHarness kiln) => kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));

    private static BuildOptions As(uint actor) => new() { Actor = new EntityId(actor) };

    private static VoxelGrid Grid(KilnHarness kiln) => kiln.Run(() => Build.Grid!);

    private static Voxel[] Fill(long count, Voxel v) => Enumerable.Repeat(v, (int)count).ToArray();

    // A block box above the fake's ground (air), block-aligned.
    private static CellBox BlockAt(int bx, int by, int bz) => new(bx * B, by * B, bz * B, B, B, B);

    private static void Undo(KilnHarness kiln, string owner)
    {
        var undo = kiln.Run(() => Build.Undo(owner));
        kiln.StepUntil(() => undo.IsCompleted, 40);
        Assert.NotNull(undo.Result);
    }

    [Fact]
    public void The_grid_reports_the_commit_block_edge()
    {
        using var kiln = Start();
        Assert.Equal(B, Grid(kiln).BlockEdge);
    }

    [Fact]
    public void ReadInto_fills_the_callers_buffer_as_Read_does_and_allocates_nothing()
    {
        using var kiln = Start();
        var box = new CellBox(64, 98, 64, 5, 4, 3);  // across the fake's ground at y 100
        kiln.Run(() => Build.Write(new CellBox(65, 101, 65, 1, 1, 1), [Voxel.Of(9)], new BuildOptions { Journal = false }));
        var (read, into, tail, allocated) = kiln.Run(() =>
        {
            var buffer = new Voxel[box.Count + 4];
            buffer[^1] = Voxel.Of(77);
            Assert.True(Build.ReadInto(box, buffer));
            for (var i = 0; i < 5; i++) Build.ReadInto(box, buffer);  // warm-up
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 50; i++) Build.ReadInto(box, buffer);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            return (Build.Read(box), buffer[..(int)box.Count], buffer[^1], bytes);
        });
        Assert.Equal(read, into);
        Assert.Equal(Voxel.Of(77), tail);   // beyond the box: left as it was
        Assert.Equal(0L, allocated);
        kiln.Run(() => Assert.Throws<ArgumentException>(() => Build.ReadInto(box, new Voxel[box.Count - 1])));
        FakeBuildTable.Loaded = false;
        Assert.False(kiln.Run(() => Build.ReadInto(box, new Voxel[box.Count])));
    }

    [Fact]
    public async Task A_snapshot_taken_on_the_tick_reads_on_a_worker_thread()
    {
        using var kiln = Start();
        var box = new CellBox(64, 104, 64, 4, 3, 2);
        var snap = kiln.Run(() =>
        {
            Build.Write(new CellBox(66, 105, 65, 1, 1, 1), [Voxel.Of(5)], new BuildOptions { Journal = false });
            return Build.Snapshot(box);
        });
        var tick = Environment.CurrentManagedThreadId;
        var (thread, at, copy, sub) = await Task.Factory.StartNew(() =>
        {
            Assert.Throws<InvalidOperationException>(() => Build.ReadInto(box, new Voxel[box.Count]));
            Assert.Throws<InvalidOperationException>(() => Build.Snapshot(box));
            var all = new Voxel[box.Count];
            snap.CopyTo(all);
            return (Environment.CurrentManagedThreadId, snap.At(new CellPos(66, 105, 65)), all,
                snap.Expected(new CellBox(65, 105, 65, 2, 1, 1)));
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.NotEqual(tick, thread);
        Assert.Equal(Voxel.Of(5), at);
        Assert.Equal(kiln.Run(() => Build.Read(box)), copy);
        Assert.Equal(new[] { Air, Voxel.Of(5) }, sub);
        Assert.Equal(box, snap.Box);
        Assert.Equal(B, snap.Grid.BlockEdge);
        Assert.Throws<ArgumentOutOfRangeException>(() => snap.At(new CellPos(0, 0, 0)));
        Assert.Throws<ArgumentException>(() => snap.Expected(new CellBox(66, 104, 64, 3, 1, 1)));
        Assert.Throws<ArgumentException>(() => snap.CopyTo(new Voxel[3]));
        Assert.False(string.IsNullOrEmpty(snap.DisplayName));
    }

    [Fact]
    public void A_set_filled_on_worker_threads_bins_its_cells_into_blocks()
    {
        using var kiln = Start();
        var set = new BuildPatchSet(Grid(kiln));
        Parallel.For(0, 8, i => set.Add(BlockAt(8 + i, 13, 8), Fill(Per, Voxel.Of((byte)(i + 2)))));
        Assert.Equal(8, set.Blocks);
        Assert.Equal(8 * Per, set.Cells);
        Assert.Equal(new CellBox(64, 104, 64, 64, 8, 8), set.Bounds);
        Assert.False(string.IsNullOrEmpty(set.DisplayName));
        var p = kiln.Run(() => Build.ApplyPatches(set, 100));
        Assert.True(p.Done);
        Assert.Equal(8, p.BlocksApplied);
        Assert.Equal(8 * Per, p.CellsChanged);
        Assert.True(p.Verified);
        Assert.Equal(1, FakeBuildTable.PatchCalls);   // one native call for the apply
        Assert.Equal(8, FakeBuildTable.BlockCommits);  // each block committed once
        for (var i = 0; i < 8; i++)
            Assert.All(kiln.Run(() => Build.Read(BlockAt(8 + i, 13, 8))), v => Assert.Equal(Voxel.Of((byte)(i + 2)), v));
    }

    [Fact]
    public void A_cell_whose_expected_value_is_its_new_value_is_dropped_and_a_later_add_replaces_an_earlier()
    {
        using var kiln = Start();
        var set = new BuildPatchSet(Grid(kiln));
        set.Add(new CellPos(64, 104, 64), Voxel.Of(3));
        set.Add(new CellPos(70, 104, 64), Voxel.Of(4));
        set.Add(new CellPos(200, 104, 64), Voxel.Of(5), Voxel.Of(5));  // no change: no block for it
        Assert.Equal(2, set.Cells);
        Assert.Equal(1, set.Blocks);
        Assert.Equal(new CellBox(64, 104, 64, 7, 1, 1), set.Bounds);
        set.Add(new CellPos(70, 104, 64), Voxel.Of(6), Voxel.Of(6));    // replaces the held cell with a no-change: dropped
        Assert.Equal(1, set.Cells);
        Assert.Equal(new CellBox(64, 104, 64, 1, 1, 1), set.Bounds);
        set.Add(new CellPos(64, 104, 64), Voxel.Of(8));                 // replaces
        set.Add(new CellBox(64, 105, 64, 2, 1, 1), [Voxel.Of(1), Voxel.Of(2)], mask: [false, true]);
        set.Add(new CellPos(-1, 104, -9), Voxel.Of(7));                 // below zero: block -8,104,-16
        Assert.Equal(3, set.Cells);
        Assert.Equal(2, set.Blocks);
        Assert.Equal(new CellBox(-1, 104, -9, 67, 2, 74), set.Bounds);
        Assert.Throws<ArgumentOutOfRangeException>(() => set.Add(new CellPos(1 << 24, 104, 0), Voxel.Of(1)));
        Assert.Throws<ArgumentException>(() => set.Add(new CellBox(0, 0, 0, 2, 1, 1), [Voxel.Of(1)]));
        Assert.Equal(3, set.Cells);  // a refused add leaves the set as it was
        kiln.Run(() => Build.ApplyPatches(set, 8));
        Assert.Equal(Voxel.Of(8), FakeBuildTable.Get(new CellPos(64, 104, 64)));
        Assert.Equal(Air, FakeBuildTable.Get(new CellPos(64, 105, 64)));
        Assert.Equal(Voxel.Of(2), FakeBuildTable.Get(new CellPos(65, 105, 64)));
        Assert.Equal(Air, FakeBuildTable.Get(new CellPos(70, 104, 64)));
        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(new CellPos(-1, 104, -9)));
    }

    [Fact]
    public void A_box_with_overflowing_volume_is_rejected_before_visiting_its_cells()
    {
        using var kiln = Start();
        var set = new BuildPatchSet(Grid(kiln));
        // The coordinates fit the grid bound, but the product wraps to zero in a long.
        var box = new CellBox(0, 0, 0, 1 << 22, 1 << 22, 1 << 22);
        Assert.Throws<ArgumentException>(() => set.Add(box, []));
        Assert.Equal(0, set.Cells);
    }

    [Fact]
    public void ApplyPatches_goes_maxBlocks_a_call_one_history_entry_each_and_only_the_sets_blocks()
    {
        using var kiln = Start();
        const string owner = "player:96001";
        var set = new BuildPatchSet(Grid(kiln));
        // three single cells in three blocks far apart: a box over them would hold millions of cells
        set.Add(new CellPos(64, 104, 64), Voxel.Of(3));
        set.Add(new CellPos(1000, 120, 64), Voxel.Of(3));
        set.Add(new CellPos(64, 104, 3000), Voxel.Of(3));
        var first = kiln.Run(() => Build.ApplyPatches(set, 2, new BuildOptions { Actor = new EntityId(96001), Flags = BuildFlags.GameSave }));
        Assert.Equal(2, first.BlocksApplied);
        Assert.Equal(1, first.BlocksLeft);
        Assert.False(first.Done);
        Assert.Equal(2u, FakeBuildTable.LastPatchCount);
        Assert.Equal((uint)BuildFlags.GameSave, FakeBuildTable.LastPatchFlags);
        var second = kiln.Run(() => Build.ApplyPatches(set, 2, As(96001)));
        Assert.True(second.Done);
        Assert.Equal(3, second.BlocksApplied);
        Assert.Equal(3, second.CellsChanged);
        Assert.Equal("", second.Reason);
        Assert.Equal(2, FakeBuildTable.PatchCalls);
        Assert.Equal(3, FakeBuildTable.BlockCommits);
        Assert.Equal(2, Build.History(owner).Count);  // one entry a call
        var third = kiln.Run(() => Build.ApplyPatches(set, 2, As(96001)));  // done: no call
        Assert.True(third.Done);
        Assert.Equal(2, FakeBuildTable.PatchCalls);
        Undo(kiln, owner);
        Undo(kiln, owner);
        Assert.Equal(Air, FakeBuildTable.Get(new CellPos(64, 104, 64)));
        Assert.Equal(Air, FakeBuildTable.Get(new CellPos(1000, 120, 64)));
        Assert.Equal(Air, FakeBuildTable.Get(new CellPos(64, 104, 3000)));
    }

    [Fact]
    public async Task A_cell_that_changed_since_the_snapshot_is_kept_and_counted()
    {
        using var kiln = Start();
        var box = new CellBox(64, 104, 64, 4, 1, 1);
        var snap = kiln.Run(() => Build.Snapshot(box));
        var set = await Task.Run(() =>
        {
            var s = new BuildPatchSet(snap.Grid);
            s.Add(box, Fill(box.Count, Voxel.Of(4)), snap.Expected(box));
            return s;
        });
        kiln.Run(() => Build.Write(new CellBox(65, 104, 64, 1, 1, 1), [Voxel.Of(9)], new BuildOptions { Journal = false }));  // after the read
        var p = kiln.Run(() => Build.ApplyPatches(set, 1));
        Assert.True(p.Done);
        Assert.Equal(3, p.CellsChanged);
        Assert.Equal(1, p.CellsKept);
        Assert.Equal(new[] { Voxel.Of(4), Voxel.Of(9), Voxel.Of(4), Voxel.Of(4) }, kiln.Run(() => Build.Read(box)));
        Assert.Equal(1, set.Progress.CellsKept);
    }

    [Fact]
    public void A_transaction_makes_the_whole_set_one_undo_entry()
    {
        using var kiln = Start();
        const string owner = "player:96002";
        var set = new BuildPatchSet(Grid(kiln));
        for (var i = 0; i < 4; i++) set.Add(BlockAt(8 + 2 * i, 13, 8), Fill(Per, Voxel.Of(6)));
        kiln.Run(() =>
        {
            var tx = Build.BeginTransaction(new BuildOptions { Actor = new EntityId(96002), Label = "paste" });
            BuildPatchProgress p;
            do p = Build.ApplyPatches(set, 1, tx.Options); while (!p.Done);
            Assert.Empty(Build.History(owner));
            tx.Commit();
        });
        Assert.Single(Build.History(owner));
        Undo(kiln, owner);
        for (var i = 0; i < 4; i++) Assert.All(kiln.Run(() => Build.Read(BlockAt(8 + 2 * i, 13, 8))), v => Assert.Equal(Air, v));
    }

    [Fact]
    public void Undo_of_a_grouped_patch_preserves_later_edits_to_the_blocks_untouched_cells()
    {
        using var kiln = Start();
        const string owner = "player:96008";
        var later = new CellBox(64, 104, 64, 1, 1, 1);
        var adjacent = new CellPos(65, 104, 64);
        var set = new BuildPatchSet(Grid(kiln));
        set.Add(adjacent, Voxel.Of(4));
        kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(As(96008));
            Build.Write(later, [Voxel.Of(3)], tx.Options);
            Build.Write(later, [Voxel.Of(9)], new BuildOptions { Journal = false });
            Assert.True(Build.ApplyPatches(set, 1, tx.Options).Done);
        });

        Assert.Single(Build.History(owner));
        Undo(kiln, owner);
        Assert.Equal(Voxel.Of(9), FakeBuildTable.Get(later.Min));
        Assert.Equal(Air, FakeBuildTable.Get(adjacent));
    }

    [Fact]
    public void An_edit_callback_cannot_apply_the_same_set_reentrantly()
    {
        using var kiln = Start();
        var set = new BuildPatchSet(Grid(kiln));
        set.Add(new CellPos(64, 104, 64), Voxel.Of(3));
        set.Add(new CellPos(80, 104, 64), Voxel.Of(3));
        var attempted = false;
        var refused = false;
        using var handler = kiln.Run(() => Events.On<BuildEditingEvent>(_ =>
        {
            if (attempted) return;
            attempted = true;
            try { Build.ApplyPatches(set, 1); }
            catch (InvalidOperationException) { refused = true; }
        }));

        var p = kiln.Run(() => Build.ApplyPatches(set, 1));
        Assert.True(attempted && refused);
        Assert.Equal(1, FakeBuildTable.PatchCalls);
        Assert.Equal(1, p.BlocksApplied);
        Assert.True(kiln.Run(() => Build.ApplyPatches(set, 1)).Done);
    }

    [Fact]
    public void A_refusal_writes_nothing_of_the_call_and_the_set_stays_where_it_was()
    {
        using var kiln = Start();
        var set = new BuildPatchSet(Grid(kiln));
        set.Add(new CellPos(64, 104, 64), Voxel.Of(3));
        set.Add(new CellPos(80, 104, 64), Voxel.Of(3));
        FakeBuildTable.PatchRefusal = 1u << 3; FakeBuildTable.PatchRefusalZone = 77;  // KILN_BUILD_R_BASE
        var refused = kiln.Run(() => Build.ApplyPatches(set, 8));
        Assert.True(refused.Refused);
        Assert.Equal(BuildRefusal.Base, refused.Refusal);
        Assert.Contains("altar 77", refused.Reason);
        Assert.Equal(0, refused.BlocksApplied);
        Assert.Equal(2, refused.BlocksLeft);
        Assert.Equal(0, FakeBuildTable.BlockCommits);
        Assert.Equal(Air, FakeBuildTable.Get(new CellPos(64, 104, 64)));
        FakeBuildTable.PatchRefusalZone = 0;
        Assert.Contains("player-base mapping", kiln.Run(() => Build.ApplyPatches(set, 8)).Reason);
        FakeBuildTable.PatchRefusal = 0;
        var p = kiln.Run(() => Build.ApplyPatches(set, 8));
        Assert.True(p.Done && !p.Refused);
        Assert.Equal(Voxel.Of(3), FakeBuildTable.Get(new CellPos(80, 104, 64)));
    }

    [Fact]
    public void Missing_tiles_wait_without_events_and_the_blocks_before_them_go()
    {
        using var kiln = Start();
        var set = new BuildPatchSet(Grid(kiln));
        for (var i = 0; i < 3; i++) set.Add(new CellPos(64 + 8 * i, 104, 64), Voxel.Of(5));
        var editing = 0;
        using var handler = kiln.Run(() => Events.On<BuildEditingEvent>(_ => editing++));
        FakeBuildTable.Loaded = false;
        var waiting = kiln.Run(() => Build.ApplyPatches(set, 8));
        Assert.True(waiting.Waiting);
        Assert.False(waiting.Refused);
        Assert.Contains("voxel tiles", waiting.Reason);
        Assert.Equal(0, editing);                    // nothing posted while the first block's tiles stream in
        Assert.Equal(0, FakeBuildTable.PatchCalls);
        FakeBuildTable.Loaded = true;
        FakeBuildTable.PatchNotLoadedAt = 1;         // the second block's tiles are missing
        var part = kiln.Run(() => Build.ApplyPatches(set, 8));
        Assert.True(part.Waiting);
        Assert.Equal(1, part.BlocksApplied);
        Assert.Equal(1, editing);
        FakeBuildTable.PatchNotLoadedAt = -1;
        var rest = kiln.Run(() => Build.ApplyPatches(set, 8));
        Assert.True(rest.Done && !rest.Waiting);
        Assert.Equal(3, rest.CellsChanged);
    }

    [Fact]
    public void A_writer_fault_records_the_done_blocks_and_what_it_changed_of_the_faulted_one()
    {
        using var kiln = Start();
        const string owner = "player:96003";
        var set = new BuildPatchSet(Grid(kiln));
        set.Add(BlockAt(8, 13, 8), Fill(Per, Voxel.Of(4)));
        set.Add(BlockAt(10, 13, 8), Fill(Per, Voxel.Of(4)));
        FakeBuildTable.PatchFaultAt = 1;  // the second changed block faults after its first cell went in
        kiln.Run(() => Assert.Throws<BuildException>(() => Build.ApplyPatches(set, 8, As(96003))));
        Assert.Equal(1, set.Progress.BlocksApplied);
        Assert.Equal(Voxel.Of(4), FakeBuildTable.Get(new CellPos(80, 104, 64)));
        Assert.Single(Build.History(owner));
        FakeBuildTable.PatchFaultAt = -1;
        Undo(kiln, owner);
        Assert.All(kiln.Run(() => Build.Read(BlockAt(8, 13, 8))), v => Assert.Equal(Air, v));
        Assert.Equal(Air, FakeBuildTable.Get(new CellPos(80, 104, 64)));
    }

    [Fact]
    public void A_set_is_applied_by_calls_or_by_one_job_and_takes_no_cells_once_applied()
    {
        using var kiln = Start();
        var grid = Grid(kiln);
        var set = new BuildPatchSet(grid);
        set.Add(new CellPos(64, 104, 64), Voxel.Of(3));
        set.Add(new CellPos(80, 104, 64), Voxel.Of(3));
        kiln.Run(() => Build.ApplyPatches(set, 1));
        Assert.Throws<InvalidOperationException>(() => set.Add(new CellPos(96, 104, 64), Voxel.Of(3)));
        kiln.Run(() => Assert.Throws<InvalidOperationException>(() => Build.StartPatchJob(set)));
        var other = new BuildPatchSet(grid);
        other.Add(new CellPos(64, 104, 96), Voxel.Of(3));
        kiln.Run(() => Build.StartPatchJob(other));
        kiln.Run(() => Assert.Throws<InvalidOperationException>(() => Build.ApplyPatches(other, 1)));
        kiln.Run(() => Assert.Throws<InvalidOperationException>(() => Build.StartPatchJob(other)));
        kiln.Run(() => Assert.Throws<ArgumentException>(() => Build.ApplyPatches(new BuildPatchSet(grid), 1, new BuildOptions { Flags = BuildFlags.DryRun })));
        kiln.Run(() => Assert.Throws<ArgumentOutOfRangeException>(() => Build.ApplyPatches(new BuildPatchSet(grid), 0)));
        Assert.Throws<ArgumentException>(() => new BuildPatchSet(grid with { BlockEdge = 0 }));

        var invalid = new BuildPatchSet(grid);
        kiln.Run(() => Assert.Throws<ArgumentException>(() =>
            Build.ApplyPatches(invalid, 1, new BuildOptions { Flags = BuildFlags.Transient | BuildFlags.GameSave })));
        invalid.Add(new CellPos(96, 104, 64), Voxel.Of(3));
        var tx = kiln.Run(() => Build.BeginTransaction());
        kiln.Run(() => tx.Commit());
        kiln.Run(() => Assert.Throws<InvalidOperationException>(() => Build.ApplyPatches(invalid, 1, tx.Options)));
        invalid.Add(new CellPos(104, 104, 64), Voxel.Of(3));
    }

    [Fact]
    public void A_patch_job_walks_only_its_sets_blocks_and_makes_one_history_entry()
    {
        using var kiln = Start(cellsPerTick: 2 * Per);
        try
        {
            const string owner = "player:96004";
            var set = new BuildPatchSet(Grid(kiln));
            CellPos[] cells = [new(64, 104, 64), new(1024, 104, 64), new(64, 104, 2048), new(2048, 200, 2048)];
            foreach (var c in cells) set.Add(c, Voxel.Of(7));
            var job = kiln.Run(() => Build.StartPatchJob(set, As(96004)));
            Assert.Equal(set.Cells, job.Progress.TotalCells);
            Assert.False(job.Progress.NotUndoable);  // it records its 4 blocks, not the millions of cells of its bounds
            var ticks = kiln.StepUntil(() => job.Completed.IsCompleted, 50);
            var result = job.Completed.Result;
            Assert.True(result.Succeeded, result.Reason);
            Assert.Equal(2, ticks);                          // two blocks a tick
            Assert.Equal(4, FakeBuildTable.PatchBlocks);     // only the set's blocks went to the writer
            Assert.Equal(4, FakeBuildTable.BlockCommits);
            Assert.Equal(set.Cells, job.Progress.CellsProcessed);
            Assert.Equal(4, job.Progress.CellsChanged);
            Assert.All(cells, c => Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(c)));
            Assert.Single(Build.History(owner));
            Assert.Equal(result.JournalId, Build.History(owner)[0].Id);
            Undo(kiln, owner);
            Assert.All(cells, c => Assert.Equal(Air, FakeBuildTable.Get(c)));
        }
        finally { ResetJobs(kiln); }
    }

    [Fact]
    public void A_canceled_or_refused_patch_job_rolls_back_what_it_wrote()
    {
        using var kiln = Start(cellsPerTick: Per);
        try
        {
            var set = new BuildPatchSet(Grid(kiln));
            for (var i = 0; i < 3; i++) set.Add(BlockAt(8 + 2 * i, 13, 8), Fill(Per, Voxel.Of(5)));
            var job = kiln.Run(() => Build.StartPatchJob(set, As(96005)));
            kiln.StepUntil(() => job.Progress.CellsProcessed > 0, 20);
            kiln.Run(job.Cancel);
            kiln.StepUntil(() => job.Completed.IsCompleted, 50);
            Assert.True(job.Completed.Result.Canceled);
            Assert.True(job.Completed.Result.RollbackComplete);
            for (var i = 0; i < 3; i++) Assert.All(kiln.Run(() => Build.Read(BlockAt(8 + 2 * i, 13, 8))), v => Assert.Equal(Air, v));
            Assert.Empty(Build.History("player:96005"));

            var refused = new BuildPatchSet(Grid(kiln));
            for (var i = 0; i < 2; i++) refused.Add(BlockAt(8 + 2 * i, 13, 12), Fill(Per, Voxel.Of(5)));
            var second = kiln.Run(() => Build.StartPatchJob(refused, As(96006)));
            kiln.StepUntil(() => second.Progress.CellsProcessed > 0, 20);
            FakeBuildTable.PatchRefusal = 1u << 3; FakeBuildTable.PatchRefusalZone = 12;  // KILN_BUILD_R_BASE
            kiln.StepUntil(() => second.Completed.IsCompleted, 50);
            Assert.False(second.Completed.Result.Succeeded);
            Assert.Contains("player base", second.Completed.Result.Reason);
            Assert.All(kiln.Run(() => Build.Read(BlockAt(8, 13, 12))), v => Assert.Equal(Air, v));
        }
        finally { ResetJobs(kiln); }
    }

    // LoadTimeout = Timeout.InfiniteTimeSpan is no deadline for a patch job's tiles, as for StartJob (kap-timeouts). Before
    // the rel3218 merge StartPatchJob refused it as a negative timeout (ArgumentException at the StartPatchJob line); with
    // the old TileWaitExpired the job would have rolled back at its first wait (waited >= -1 ms). Any other negative timeout
    // is still refused. ApplyPatches never waits, so its LoadTimeout plays no part.
    [Fact]
    public void An_infinite_tile_timeout_lets_a_patch_job_wait_without_an_end()
    {
        using var kiln = Start(cellsPerTick: Per);
        try
        {
            var set = new BuildPatchSet(Grid(kiln));
            set.Add(new CellPos(64, 104, 64), Voxel.Of(6));
            set.Add(new CellPos(80, 104, 64), Voxel.Of(6));
            var job = kiln.Run(() => Build.StartPatchJob(set, new BuildOptions { LoadTimeout = Timeout.InfiniteTimeSpan }));
            FakeBuildTable.Loaded = false;
            kiln.Step(5);
            Assert.Equal(BuildJobState.Waiting, job.Progress.State);
            Assert.False(job.Completed.IsCompleted);
            Assert.Equal(0, FakeBuildTable.PatchCalls);
            FakeBuildTable.Loaded = true;
            kiln.StepUntil(() => job.Completed.IsCompleted, 20);
            Assert.True(job.Completed.Result.Succeeded, job.Completed.Result.Reason);
            Assert.Equal(Voxel.Of(6), FakeBuildTable.Get(new CellPos(80, 104, 64)));
            var other = new BuildPatchSet(Grid(kiln));
            other.Add(new CellPos(64, 104, 96), Voxel.Of(6));
            kiln.Run(() => Assert.Throws<ArgumentException>(() =>
                Build.StartPatchJob(other, new BuildOptions { LoadTimeout = TimeSpan.FromMilliseconds(-2) })));
        }
        finally { ResetJobs(kiln); }
    }

    // A patch job takes StartJob's own pace (kb-jobs: BuildOptions.CellsPerTick / MillisecondsPerTick) and BuildJob.Hold.
    // Before the kb-jobs merge StartPatchJob did not call Build.CheckJobPace (a TODO): CellsPerTick = 0 started a job that
    // never ran (its own pace gave Tick a budget of 0), so the first Assert.Throws fails on that code. A refused start leaves
    // the set unclaimed. With a pace of one block, the job writes one block a tick beside the large shared budget; a hold
    // keeps its edit open after the last block, a write on a later tick joins it, and it ends (Finish(true, true)) with one
    // history entry once the hold is released.
    [Fact]
    public void A_patch_job_takes_its_own_pace_and_a_hold_keeps_its_edit_open()
    {
        using var kiln = Start(cellsPerTick: 8 * Per);
        try
        {
            const string owner = "player:96007";
            var set = new BuildPatchSet(Grid(kiln));
            CellPos[] cells = [new(64, 104, 64), new(80, 104, 64), new(96, 104, 64)];
            foreach (var c in cells) set.Add(c, Voxel.Of(8));
            kiln.Run(() =>
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => Build.StartPatchJob(set, new BuildOptions { CellsPerTick = 0 }));
                Assert.Throws<ArgumentOutOfRangeException>(() => Build.StartPatchJob(set, new BuildOptions { MillisecondsPerTick = 0 }));
            });
            var job = kiln.Run(() => Build.StartPatchJob(set, new BuildOptions { Actor = new EntityId(96007), CellsPerTick = Per }));
            var hold = kiln.Run(job.Hold);
            var perTick = new List<int>();
            for (var i = 0; i < 3; i++)
            {
                var before = FakeBuildTable.PatchBlocks;
                kiln.Step();
                perTick.Add((int)(FakeBuildTable.PatchBlocks - before));
            }
            Assert.Equal([1, 1, 1], perTick);  // one block a tick, its own pace, not the shared 8
            Assert.All(cells, c => Assert.Equal(Voxel.Of(8), FakeBuildTable.Get(c)));
            kiln.Step();
            Assert.False(job.Completed.IsCompleted);
            Assert.Equal(BuildJobState.Waiting, job.Progress.State);
            Assert.Contains("1 hold", job.Progress.Reason);
            kiln.Run(() => Build.Write(new CellBox(64, 104, 96, 1, 1, 1), [Voxel.Of(8)], job.Options));
            kiln.Step();
            Assert.Empty(Build.History(owner));
            hold.Dispose();
            kiln.StepUntil(() => job.Completed.IsCompleted, 5);
            Assert.True(job.Completed.Result.Succeeded, job.Completed.Result.Reason);
            Assert.Equal(job.Completed.Result.JournalId, Assert.Single(Build.History(owner)).Id);
            Undo(kiln, owner);
            Assert.All(cells, c => Assert.Equal(Air, FakeBuildTable.Get(c)));
            Assert.Equal(Air, FakeBuildTable.Get(new CellPos(64, 104, 96)));
        }
        finally { ResetJobs(kiln); }
    }

    [Fact]
    public void Patches_are_off_on_a_kiln_build_without_write_blocks()
    {
        using var kiln = Start(patches: false);
        Assert.False(kiln.Run(() => Build.PatchesAvailable));
        var set = new BuildPatchSet(Grid(kiln));
        set.Add(new CellPos(64, 104, 64), Voxel.Of(3));
        kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Build.ApplyPatches(set, 1)));
        kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Build.StartPatchJob(set)));
        Assert.Equal(Air, FakeBuildTable.Get(new CellPos(64, 104, 64)));
    }

    [Fact]
    public void Patches_are_on_with_write_blocks_build_read_and_build_write()
    {
        using var kiln = Start();
        Assert.True(kiln.Run(() => Build.PatchesAvailable));
        Assert.True(kiln.Run(() => Capabilities.Is("build.patches")));
        kiln.Capabilities.Override("build.write", false, "writes held for the test");
        Assert.False(kiln.Run(() => Build.PatchesAvailable));  // build.write is read when asked, not only at the first tick
        Assert.True(kiln.Run(() => Capabilities.Is("build.patches")));
    }

    [Fact]
    public void A_table_with_an_empty_write_blocks_slot_does_not_advertise_patches()
    {
        using var kiln = Start();
        FakeBuildTable.ClearPatchSlot();
        Assert.False(kiln.Run(() => Build.PatchesAvailable));
    }

    // The journal's compose index (JournalIndex.cs) must give exactly what the full scan gave: thousands of block patches
    // (and odd boxes, some below zero) over one small region, so most of them overlap, composed both ways.
    [Fact]
    public void Composing_thousands_of_block_patches_equals_the_full_scan()
    {
        var random = new Random(3218);
        var entry = new JournalEntry(BuildEditKind.Write, "test");
        var scan = new List<(CellBox Box, Voxel[] Before, Voxel[] After)>();
        BuildEditKind[] kinds = Enum.GetValues<BuildEditKind>();
        var inventory = new JournalInventory([], null);
        for (var n = 0; n < 3000; n++)
        {
            var box = random.Next(10) < 8
                ? new CellBox(random.Next(-4, 4) * B, random.Next(0, 4) * B, random.Next(-4, 4) * B, B, B, B)
                : new CellBox(random.Next(-40, 40), random.Next(-8, 40), random.Next(-40, 40), random.Next(1, 20), random.Next(1, 12), random.Next(1, 20));
            var before = new Voxel[box.Count];
            var after = new Voxel[box.Count];
            for (var i = 0; i < before.Length; i++)
            {
                before[i] = Voxel.Of((byte)random.Next(3));
                after[i] = random.Next(3) == 0 ? before[i] : Voxel.Of((byte)random.Next(3));
            }
            // Every tenth patch comes through Append, cycling through the journal kinds and carrying prop state, inventory
            // and water data. None of those should change the voxel arrays.
            if (n % 10 == 9)
            {
                var call = new JournalEntry(kinds[(n / 10) % kinds.Length], "test") { WaterUnknownUnits = 1 };
                var placed = new EntityId((uint)n);
                var removed = new EntityId((uint)(n + 3000));
                PlacedProp prop = new(placed, Guid.Empty, "test", default, default, default, 0, default, default);
                call.Placed.Add(placed);
                call.PlacedState[placed] = prop;
                call.PlacedItems[placed] = ("test items", (ulong)n);
                call.AddRemoved(prop with { Entity = removed }, [new NoState(removed)], inventory);
                call.AddCells(box, before.ToArray(), after.ToArray());
                entry.Append(call);
            }
            else entry.AddCells(box, before.ToArray(), after.ToArray());
            var b = before.ToArray();
            ScanCompose(scan, box, b);
            scan.Add((box, b, after.ToArray()));
        }
        Assert.Equal(300, entry.States.Count);
        Assert.Equal(300, entry.PlacedState.Count);
        Assert.Equal(300, entry.PlacedItems.Count);
        Assert.All(entry.PlacedItems, pair => Assert.Equal((ulong)pair.Key.Value, pair.Value.Serial));
        Assert.Equal(300, entry.RemovedItems.Count);
        Assert.Equal(300, entry.WaterUnknownUnits);
        Assert.Equal(scan.Count, entry.Cells.Count);
        for (var i = 0; i < scan.Count; i++)
        {
            Assert.Equal(scan[i].Box, entry.Cells[i].Box);
            Assert.True(scan[i].Before.AsSpan().SequenceEqual(entry.Cells[i].Before), $"patch {i}: before differs");
            Assert.True(scan[i].After.AsSpan().SequenceEqual(entry.Cells[i].After), $"patch {i}: after differs");
        }
    }

    // A state patch that is never reversed here: it only rides along in the entry.
    private sealed class NoState(EntityId entity) : JournalStatePatch(entity)
    {
        public override JournalStateOutcome Reverse(EntityId entity, bool fresh) => JournalStateOutcome.Done(null);
    }

    // JournalEntry.Compose as it was before 0.2.0-dev.32.18: every earlier patch, in order.
    private static void ScanCompose(List<(CellBox Box, Voxel[] Before, Voxel[] After)> cells, CellBox box, Voxel[] before)
    {
        foreach (var old in cells)
        {
            var x0 = Math.Max(box.X, old.Box.X); var x1 = Math.Min(box.End.X, old.Box.End.X);
            var y0 = Math.Max(box.Y, old.Box.Y); var y1 = Math.Min(box.End.Y, old.Box.End.Y);
            var z0 = Math.Max(box.Z, old.Box.Z); var z1 = Math.Min(box.End.Z, old.Box.End.Z);
            for (var z = z0; z < z1; z++)
            for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var i = old.Box.Index(x - old.Box.X, y - old.Box.Y, z - old.Box.Z);
                if (old.Before[i] == old.After[i]) continue;
                before[box.Index(x - box.X, y - box.Y, z - box.Z)] = old.Before[i];
                old.After[i] = old.Before[i];
            }
        }
    }
}
