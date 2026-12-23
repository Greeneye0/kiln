// SPDX-License-Identifier: MIT
// Since 1.0 undo, redo and job rollback all move water and blocks in the same order:
// draw recorded water out, then cells, then props, then pour recorded water back.
// Actors 96350-96373.
using System.Reflection;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

public sealed partial class WaterTests
{
    private static (UndoResult Result, int Ticks) RunReversal(KilnHarness kiln, Func<Task<UndoResult?>> call, int maxTicks = 200)
    {
        var task = kiln.Run(call);
        var ticks = kiln.StepUntil(() => task.IsCompleted, maxTicks);
        Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString() ?? "reversal did not finish in time");
        Assert.NotNull(task.Result);
        return (task.Result!, ticks);
    }

    private static long TotalIn(Fake f, IReadOnlyList<(int X, int Z)> columns) =>
        columns.Sum(c => (long)Held(f, c));

    private static void WriteBox(KilnHarness kiln, CellBox box, Voxel v, BuildOptions options) =>
        kiln.Run(() => Build.Write(box, Enumerable.Repeat(v, (int)box.Count).ToArray(), options));

    private static void AssertBox(KilnHarness kiln, CellBox box, Voxel expected) =>
        Assert.All(kiln.Run(() => Build.Read(box)), v => Assert.Equal(expected, v));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_mods_undo_that_cuts_and_pours_more_than_a_tick_of_water_stays_on_the_tick_thread(bool unloads)
    {
        // A real server, 1.0 before its release: the wait after a cut goes on in Kiln's own tick, outside the mod's
        // context. The next wait was for the mod's scheduler, and .NET then went on in the thread pool, where reading
        // water throws. The fake waits here as the game's side does (BuildWaterWorld.NextTick).
        using var kiln = Start(out var f);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("water-undo-wide"));
        kiln.Step(2);
        const uint actor = 96373;
        var wide = new CellBox(64, FakeBuildTable.GroundY, 64, 300, 1, 1);  // more columns than two ticks of water take
        for (var x = 0; x < wide.SizeX; x++) f.Wet[new(wide.X + x, wide.Y, wide.Z)] = 256;
        var before = Total(f);
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "drain and build" }));
        var clear = kiln.Run(() => Water.Clear(wide, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = 1000 }));
        Assert.True(Finish(kiln, clear).Ok, clear.Result.Reason);
        WriteBox(kiln, wide with { SizeX = 1 }, Voxel.Of(3), tx.Options);
        kiln.Run(() => tx.Commit());
        Assert.Equal(0, Total(f));

        f.NextTickWith = new BuildWaterWorld().NextTick;
        var offTick = 0;
        f.SampleRefusal = _ => { if (!Game.IsTickThread) Interlocked.Increment(ref offTick); return null; };
        f.WaterWriting = () => { if (!Game.IsTickThread) Interlocked.Increment(ref offTick); };
        var undo = kiln.As(mod, () => Build.Undo("player:96373"));
        if (unloads)
        {
            kiln.StepUntil(() => Total(f) > 0, 100);
            Assert.InRange(Total(f), 1, before - 1);
            // Kiln finishes what the mod began, as for blocks (nobody is left to be told: the mod's own task stays open)
            kiln.Unload(mod, checkCollected: false);
            kiln.StepUntil(() => kiln.Run(() => Build.RedoHistory("player:96373").Count) == 1, 100);
        }
        else
        {
            kiln.StepUntil(() => undo.IsCompleted, 300, TimeSpan.FromMilliseconds(2));
            Assert.True(undo.IsCompletedSuccessfully, undo.Exception?.ToString() ?? "the undo did not end");
            Assert.True(undo.Result!.Complete, undo.Result.Reason);
        }
        Assert.Equal(before, Total(f));
        Assert.Equal(0, Volatile.Read(ref offTick));
    }

    [Fact]
    public async Task Clear_then_build_undo_redo_undo_preserves_water_and_orders_blocks_before_pour_and_draw_before_blocks()
    {
        using var kiln = Start(out var f);
        var row = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        var box = new CellBox(64, Floor, 64, 5, 2, 1);
        const uint actor = 96350;
        const string owner = "player:96350";

        f.Solids = true;
        f.ColumnRemove = true;
        Full(f, row);
        var startVolume = Total(f);

        // One transaction: drain the pool while it levels, then build solid blocks in the cleared pool.
        f.Waiting = () => Level(f, row);
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "clear and build" }));
        for (var pass = 0; Total(f) > 0; pass++)
        {
            Assert.True(pass < 200, "the pool never drained");
            var cleared = await kiln.Run(() => Water.Clear(box, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = 1 }));
            Assert.True(cleared.Ok, cleared.Reason);
            Level(f, row);
        }
        WriteBox(kiln, box, Voxel.Of(3), tx.Options);
        kiln.Run(() => tx.Commit());
        Assert.Equal(0, Total(f));
        AssertBox(kiln, box, Voxel.Of(3));

        // Undo: blocks must be removed before pouring, and the post-cut wait applies to undo too.
        var undoTick = 0;
        f.TakesNothing = () => undoTick < 5;
        var sawSolidDuringPour = false;
        f.WaterWriting = () =>
        {
            sawSolidDuringPour |= Enumerable.Range(0, 5).Any(dx => Enumerable.Range(0, 2)
                .Any(dy => FakeBuildTable.Get(new(64 + dx, Floor + dy, 64)) != Voxel.Air));
        };
        f.Calls.Clear();
        var undoTask = kiln.Run(() => Build.Undo(owner));
        var firstPourTick = f.Calls.Contains("water add") ? 0 : -1;
        while (!undoTask.IsCompleted && undoTick < 100)
        {
            f.Calls.Clear();
            undoTick++;
            kiln.Step();
            if (firstPourTick < 0 && f.Calls.Contains("water add")) firstPourTick = undoTick;
        }
        Assert.True(undoTask.IsCompletedSuccessfully, undoTask.Exception?.ToString());
        var undo1 = undoTask.Result!;
        f.TakesNothing = null;
        Level(f, row);
        Assert.False(sawSolidDuringPour, "undo poured water before the built blocks were removed");
        Assert.InRange(firstPourTick, 7, 10);
        Assert.True(undo1.Complete, undo1.Reason);
        Assert.Equal(startVolume, Total(f));
        AssertBox(kiln, box, Voxel.Air);

        // Redo: water must be drawn before the blocks are placed back.
        FakeBuildTable.ResetCounts();
        var sawBlocksDuringDraw = false;
        f.WaterWriting = () =>
        {
            sawBlocksDuringDraw |= FakeBuildTable.Commits > 0
                || Enumerable.Range(0, 5).Any(dx => Enumerable.Range(0, 2)
                    .Any(dy => FakeBuildTable.Get(new(64 + dx, Floor + dy, 64)) != Voxel.Air));
        };
        var (redo1, redoTicks) = RunReversal(kiln, () => Build.Redo(owner));
        Assert.False(sawBlocksDuringDraw, "redo placed blocks before drawing the water");
        Assert.True(redo1.Complete, redo1.Reason);
        Assert.Equal(0, redoTicks);  // no cut, no settle wait
        Assert.Equal(0, Total(f));
        AssertBox(kiln, box, Voxel.Of(3));

        // Second undo: blocks out before pour again, volume preserved.
        sawSolidDuringPour = false;
        f.WaterWriting = () =>
        {
            sawSolidDuringPour |= Enumerable.Range(0, 5).Any(dx => Enumerable.Range(0, 2)
                .Any(dy => FakeBuildTable.Get(new(64 + dx, Floor + dy, 64)) != Voxel.Air));
        };
        var (undo2, undo2Ticks) = RunReversal(kiln, () => Build.Undo(owner));
        Level(f, row);
        Assert.False(sawSolidDuringPour, "second undo poured water before removing blocks");
        Assert.InRange(undo2Ticks, 8, 12);
        Assert.True(undo2.Complete, undo2.Reason);
        Assert.InRange(Total(f), startVolume - 255, startVolume);
        AssertBox(kiln, box, Voxel.Air);
    }

    [Fact]
    public async Task Dig_then_fill_undo_redo_undo_preserves_water_and_order_without_extra_ticks()
    {
        using var kiln = Start(out var f);
        var row = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        var box = new CellBox(64, Floor, 64, 5, 2, 1);
        const uint actor = 96351;
        const string owner = "player:96351";

        f.Solids = true;
        f.ColumnRemove = true;
        WriteBox(kiln, box, Voxel.Of(2), new() { Journal = false });

        f.Waiting = () => Level(f, row);
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "dig and fill" }));
        WriteBox(kiln, box, Voxel.Air, tx.Options);
        var filled = await kiln.Run(() => Water.Fill(box, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = 1 }));
        Assert.True(filled.Ok, filled.Reason);
        kiln.Run(() => tx.Commit());
        Level(f, row);
        var poured = Total(f);
        Assert.True(poured > 0);

        // Undo: draw water first (before ground comes back), no settle wait.
        FakeBuildTable.ResetCounts();
        var sawGroundDuringDraw = false;
        f.WaterWriting = () => sawGroundDuringDraw |= FakeBuildTable.Commits > 0;
        var (undo1, undo1Ticks) = RunReversal(kiln, () => Build.Undo(owner));
        Assert.False(sawGroundDuringDraw, "undo restored ground before drawing the water");
        Assert.Equal(0, undo1Ticks);
        Assert.True(undo1.Complete, undo1.Reason);
        Assert.Equal(0, Total(f));
        AssertBox(kiln, box, Voxel.Of(2));

        // Redo: cut ground first, wait after cut, then pour water.
        var sawGroundDuringPour = false;
        f.WaterWriting = () =>
        {
            sawGroundDuringPour |= Enumerable.Range(0, 5).Any(dx => Enumerable.Range(0, 2)
                .Any(dy => FakeBuildTable.Get(new(64 + dx, Floor + dy, 64)) != Voxel.Air));
        };
        var (redo1, redo1Ticks) = RunReversal(kiln, () => Build.Redo(owner));
        Level(f, row);
        Assert.False(sawGroundDuringPour, "redo poured water before cutting the ground");
        Assert.InRange(redo1Ticks, 8, 12);
        Assert.True(redo1.Complete, redo1.Reason);
        Assert.InRange(Total(f), poured - 255, poured);
        AssertBox(kiln, box, Voxel.Air);

        // Second undo: draw first, then ground back, 0 ticks.
        FakeBuildTable.ResetCounts();
        sawGroundDuringDraw = false;
        f.WaterWriting = () => sawGroundDuringDraw |= FakeBuildTable.Commits > 0;
        var (undo2, undo2Ticks) = RunReversal(kiln, () => Build.Undo(owner));
        Assert.False(sawGroundDuringDraw);
        Assert.Equal(0, undo2Ticks);
        Assert.True(undo2.Complete, undo2.Reason);
        Assert.Equal(0, Total(f));
        AssertBox(kiln, box, Voxel.Of(2));
    }

    [Fact]
    public async Task Mixed_clear_build_and_dig_fill_in_one_transaction_runs_draw_cells_pour_both_ways()
    {
        using var kiln = Start(out var f);
        var rowA = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        var rowB = Enumerable.Range(76, 5).Select(x => (X: x, Z: 64)).ToArray();
        var boxA = new CellBox(64, Floor, 64, 5, 2, 1);
        var boxB = new CellBox(76, Floor, 64, 5, 2, 1);
        const uint actor = 96352;
        const string owner = "player:96352";

        f.Solids = true;
        f.ColumnRemove = true;
        Full(f, rowA);
        var startA = TotalIn(f, rowA);
        WriteBox(kiln, boxB, Voxel.Of(2), new() { Journal = false });

        void LevelBoth() { Level(f, rowA); Level(f, rowB); }
        f.Waiting = LevelBoth;
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "mixed" }));
        for (var pass = 0; TotalIn(f, rowA) > 0; pass++)
        {
            Assert.True(pass < 200);
            Assert.True((await kiln.Run(() => Water.Clear(boxA, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = 1 }))).Ok);
            LevelBoth();
        }
        WriteBox(kiln, boxA, Voxel.Of(3), tx.Options);
        WriteBox(kiln, boxB, Voxel.Air, tx.Options);
        Assert.True((await kiln.Run(() => Water.Fill(boxB, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = 1 }))).Ok);
        kiln.Run(() => tx.Commit());
        LevelBoth();
        var pouredB = TotalIn(f, rowB);
        Assert.Equal(0, TotalIn(f, rowA));
        Assert.True(pouredB > 0);

        // Undo: draw B -> restore B ground & cut A blocks -> pour A.
        var order = new List<string>();
        void NotePhase(string phase) { if (order.Count == 0 || order[^1] != phase) order.Add(phase); }
        FakeBuildTable.ResetCounts();
        f.WaterWriting = () =>
        {
            if (f.Calls[^1] == "water remove")
            {
                Assert.Equal(0, FakeBuildTable.Commits);
                NotePhase("draw");
            }
            else
            {
                Assert.True(FakeBuildTable.Commits > 0);
                Assert.Equal(Voxel.Air, FakeBuildTable.Get(boxA.Min));
                Assert.Equal(Voxel.Of(2), FakeBuildTable.Get(boxB.Min));
                NotePhase("pour");
            }
        };
        var (undo1, _) = RunReversal(kiln, () => Build.Undo(owner));
        LevelBoth();
        Assert.True(undo1.Complete, undo1.Reason);
        Assert.Equal(["draw", "pour"], order);
        Assert.Equal(startA, TotalIn(f, rowA));
        Assert.Equal(0, TotalIn(f, rowB));
        AssertBox(kiln, boxA, Voxel.Air);
        AssertBox(kiln, boxB, Voxel.Of(2));
        var patchesAfterUndo = Newest(owner, redo: true).Water.Count;

        // Redo: draw A -> cut B ground & place A blocks -> pour B.
        order.Clear();
        FakeBuildTable.ResetCounts();
        f.WaterWriting = () =>
        {
            if (f.Calls[^1] == "water remove")
            {
                Assert.Equal(0, FakeBuildTable.Commits);
                Assert.Equal(Voxel.Air, FakeBuildTable.Get(boxA.Min));
                NotePhase("draw");
            }
            else
            {
                Assert.True(FakeBuildTable.Commits > 0);
                Assert.Equal(Voxel.Of(3), FakeBuildTable.Get(boxA.Min));
                Assert.Equal(Voxel.Air, FakeBuildTable.Get(boxB.Min));
                NotePhase("pour");
            }
        };
        var (redo1, _) = RunReversal(kiln, () => Build.Redo(owner));
        LevelBoth();
        Assert.True(redo1.Complete, redo1.Reason);
        Assert.Equal(["draw", "pour"], order);
        Assert.Equal(0, TotalIn(f, rowA));
        Assert.InRange(TotalIn(f, rowB), pouredB - 255, pouredB);
        AssertBox(kiln, boxA, Voxel.Of(3));
        AssertBox(kiln, boxB, Voxel.Air);
        Assert.True(Newest(owner).Water.Count <= patchesAfterUndo,
            $"water patches grew from {patchesAfterUndo} to {Newest(owner).Water.Count}");

        // Second undo: back to start.
        f.WaterWriting = null;
        var (undo2, _) = RunReversal(kiln, () => Build.Undo(owner));
        LevelBoth();
        Assert.True(undo2.Complete, undo2.Reason);
        Assert.InRange(TotalIn(f, rowA), startA - 255, startA);
        Assert.Equal(0, TotalIn(f, rowB));
        AssertBox(kiln, boxA, Voxel.Air);
        AssertBox(kiln, boxB, Voxel.Of(2));
    }

    [Fact]
    public async Task Mixed_clear_and_fill_in_the_same_column_keeps_separate_records_for_both_passes()
    {
        using var kiln = Start(out var f);
        var row = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        var lower = new CellBox(64, Floor, 64, 5, 1, 1);
        var upper = new CellBox(64, Floor + 1, 64, 5, 1, 1);
        var both = new CellBox(64, Floor, 64, 5, 2, 1);
        const uint actor = 96353;
        const string owner = "player:96353";

        f.Solids = true;
        f.ColumnRemove = true;
        foreach (var (x, z) in row) f.Wet[new(x, Floor, z)] = 256;
        var startVolume = Total(f);  // 1280

        // Clear the lower pool, lay a stone floor in its cells, then fill the layer on top of that floor.
        void LevelLayer(int y)
        {
            var total = row.Sum(c => (long)f.Wet.GetValueOrDefault(new(c.X, y, c.Z)));
            for (var i = 0; i < row.Length; i++)
            {
                var u = (ushort)(total / row.Length + (i < total % row.Length ? 1 : 0));
                var p = new CellPos(row[i].X, y, row[i].Z);
                if (u > 0) f.Wet[p] = u; else f.Wet.Remove(p);
            }
        }
        f.Waiting = () => { LevelLayer(Floor); LevelLayer(Floor + 1); };
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "replace floor water" }));
        for (var pass = 0; Total(f) > 0; pass++)
        {
            Assert.True(pass < 100);
            Assert.True((await kiln.Run(() => Water.Clear(both, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = 1 }))).Ok);
            LevelLayer(Floor);
        }
        WriteBox(kiln, lower, Voxel.Of(3), tx.Options);
        Assert.True((await kiln.Run(() => Water.Fill(both, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = 1 }))).Ok);
        kiln.Run(() => tx.Commit());
        LevelLayer(Floor + 1);
        var upperVolume = Total(f);
        Assert.InRange(upperVolume, 512, startVolume);

        // Undo: draw upper layer -> remove stone floor -> pour lower layer.
        f.WaterWriting = null;
        var (undo1, _) = RunReversal(kiln, () => Build.Undo(owner));
        LevelLayer(Floor); LevelLayer(Floor + 1);
        Assert.True(undo1.Complete, undo1.Reason);
        AssertBox(kiln, lower, Voxel.Air);
        Assert.Equal(startVolume, row.Sum(c => (long)f.Wet.GetValueOrDefault(new(c.X, Floor, c.Z))));
        Assert.Equal(0, row.Sum(c => (long)f.Wet.GetValueOrDefault(new(c.X, Floor + 1, c.Z))));

        // Redo: draw lower layer -> place stone floor -> pour upper layer.
        var (redo1, _) = RunReversal(kiln, () => Build.Redo(owner));
        LevelLayer(Floor); LevelLayer(Floor + 1);
        Assert.True(redo1.Complete, redo1.Reason);
        AssertBox(kiln, lower, Voxel.Of(3));
        Assert.Equal(0, row.Sum(c => (long)f.Wet.GetValueOrDefault(new(c.X, Floor, c.Z))));
        Assert.InRange(row.Sum(c => (long)f.Wet.GetValueOrDefault(new(c.X, Floor + 1, c.Z))), upperVolume - 255, upperVolume);

        // Second undo: back to lower layer filled and stone removed.
        var (undo2, _) = RunReversal(kiln, () => Build.Undo(owner));
        LevelLayer(Floor); LevelLayer(Floor + 1);
        Assert.True(undo2.Complete, undo2.Reason);
        AssertBox(kiln, lower, Voxel.Air);
        Assert.InRange(row.Sum(c => (long)f.Wet.GetValueOrDefault(new(c.X, Floor, c.Z))), startVolume - 255, startVolume);
        Assert.Equal(0, row.Sum(c => (long)f.Wet.GetValueOrDefault(new(c.X, Floor + 1, c.Z))));
    }

    // Extended A_stop_at_any_step: with cells (clear+build, dig+fill, and both mixed), stopping at every step either as a
    // job's rollback (a fresh JournalReversal finishes the rest) or as a stopped undo (the same JournalReversal goes on).
    [Theory]
    [InlineData("clear-build", false)]
    [InlineData("clear-build", true)]
    [InlineData("dig-fill", false)]
    [InlineData("dig-fill", true)]
    [InlineData("mixed", false)]
    [InlineData("mixed", true)]
    public async Task A_stop_at_any_step_with_cells_and_water_leaves_matching_credits_and_record(string kind, bool resumeSame)
    {
        using var kiln = Start(out var f);
        var rowA = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        var rowB = Enumerable.Range(76, 5).Select(x => (X: x, Z: 64)).ToArray();
        var boxA = new CellBox(64, Floor, 64, 5, 2, 1);
        var boxB = new CellBox(76, Floor, 64, 5, 2, 1);
        var actor = (kind, resumeSame) switch
        {
            ("clear-build", false) => 96354u,
            ("clear-build", true) => 96355u,
            ("dig-fill", false) => 96356u,
            ("dig-fill", true) => 96357u,
            ("mixed", false) => 96358u,
            _ => 96359u,
        };
        var owner = $"player:{actor}";
        var hasClear = kind is "clear-build" or "mixed";
        var hasFill = kind is "dig-fill" or "mixed";
        var steps = 1;
        for (var stop = 0; stop < steps; stop++)
        {
            f.Wet.Clear();
            f.Solids = true;
            f.ColumnRemove = true;
            WriteBox(kiln, boxA, Voxel.Air, new() { Journal = false });
            WriteBox(kiln, boxB, hasFill ? Voxel.Of(2) : Voxel.Air, new() { Journal = false });
            if (hasClear) Full(f, rowA);
            var wantA = TotalIn(f, rowA);
            void LevelAll() { if (hasClear) Level(f, rowA); if (hasFill) Level(f, rowB); }
            f.Waiting = LevelAll;
            var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = kind }));
            if (hasClear)
            {
                for (var pass = 0; TotalIn(f, rowA) > 0; pass++)
                {
                    Assert.True(pass < 200);
                    Assert.True((await kiln.Run(() => Water.Clear(boxA, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = 1 }))).Ok);
                    LevelAll();
                }
                WriteBox(kiln, boxA, Voxel.Of(3), tx.Options);
            }
            if (hasFill)
            {
                WriteBox(kiln, boxB, Voxel.Air, tx.Options);
                Assert.True((await kiln.Run(() => Water.Fill(boxB, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = 1 }))).Ok);
                LevelAll();
            }
            kiln.Run(() => tx.Commit());
            var entry = Newest(owner);
            var startA = TotalIn(f, rowA);
            var startB = TotalIn(f, rowB);
            var recorded = Credits(entry);

            kiln.Run(() =>
            {
                var first = new JournalReversal(entry);
                var n = 0;
                for (; n < stop && !first.Done; n++) StepOne(first, n);
                Check(first, startA, startB, startA, startB);

                if (resumeSame)
                {
                    _ = first.Partial();  // as Journal.Stopped does on a stopped run
                    for (; !first.Done; n++) { Assert.True(n < 5000, "resumed reversal never ended"); StepOne(first, n); }
                    Check(first, startA, startB, startA, startB);
                    if (stop == 0) steps = n + 1;
                }
                else
                {
                    var second = new JournalReversal(entry);
                    var fromA = TotalIn(f, rowA);
                    var fromB = TotalIn(f, rowB);
                    for (n = 0; !second.Done; n++) { Assert.True(n < 5000, "second reversal never ended"); StepOne(second, n); }
                    Check(second, fromA, fromB, startA, startB);
                    if (stop == 0) steps = n + 1;
                }
                LevelAll();
                if (hasClear)
                {
                    Assert.True(Math.Abs(TotalIn(f, rowA) - wantA) <= 25, $"{kind} stop {stop}: A has {TotalIn(f, rowA)} of {wantA}");
                    AssertBox(kiln, boxA, Voxel.Air);
                }
                if (hasFill)
                {
                    Assert.True(TotalIn(f, rowB) <= 25, $"{kind} stop {stop}: B has {TotalIn(f, rowB)} left");
                    AssertBox(kiln, boxB, Voxel.Of(2));
                }
            });

            void StepOne(JournalReversal r, int n)
            {
                r.Step(8192);
                if (r.WaitingToSettle) r.Settled();
                if (n % 3 == 2) LevelAll();
            }
            void Check(JournalReversal r, long beforeA, long beforeB, long initA, long initB)
            {
                var nowA = TotalIn(f, rowA);
                var nowB = TotalIn(f, rowB);
                var totalMoved = (nowA - initA) + (initB - nowB);
                Assert.Equal(recorded, Credits(entry) + totalMoved);
                var part = r.Partial();
                var recA = part?.Water.Where(p => p.Box.X < 70).Sum(p => p.Credits.Sum(c => (long)c)) ?? 0;
                var recB = part?.Water.Where(p => p.Box.X >= 70).Sum(p => p.Credits.Sum(c => (long)c)) ?? 0;
                Assert.Equal(nowA - beforeA, recA);
                Assert.Equal(nowB - beforeB, recB);
                var stepMoved = (nowA - beforeA) + (beforeB - nowB);
                Assert.Equal(stepMoved / 256.0, r.Result.WaterRestored);
            }
        }
        Assert.InRange(steps, 15, 500);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(32.0)]
    public void A_job_rollback_of_clear_and_build_waits_for_the_cut_without_hanging_or_expiring(double? msPerTick)
    {
        using var kiln = Start(out var f);
        using var clock = msPerTick is not null ? new MillisecondClock() : null;
        var actor = msPerTick is null ? 96360u : 96361u;
        var box = BasinBox with { SizeX = 8, SizeZ = 4 };  // 32 columns, 64 cells
        var columns = (from z in Enumerable.Range(64, 4) from x in Enumerable.Range(64, 8) select (X: x, Z: z)).ToArray();

        f.Solids = true;
        f.ColumnRemove = true;
        Full(f, columns);
        var startVolume = Total(f);

        // LoadTimeout = TimeSpan.Zero proves the 8-tick settle wait does not count against LoadTimeout.
        var options = new BuildOptions { Actor = new(actor), LoadTimeout = TimeSpan.Zero, MillisecondsPerTick = msPerTick };
        var job = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3), options));
        IDisposable hold = null!;
        kiln.Run(() =>
        {
            hold = job.Hold();
            var cleared = Water.Clear(box, new() { Actor = options.Actor, Transaction = job.Options.Transaction, ColumnsPerStep = 4096 });
            Assert.True(cleared.IsCompletedSuccessfully && cleared.Result.Ok, cleared.Exception?.ToString());
        });
        // Let the job write its blocks into the cleared pool while held open, then cancel it.
        kiln.StepUntil(() => job.Progress.CellsProcessed == box.Count, 20);
        Assert.Equal(0, Total(f));
        AssertBox(kiln, box, Voxel.Of(3));

        var sawSolidDuringPour = false;
        f.WaterWriting = () =>
            sawSolidDuringPour |= columns.Any(c => FakeBuildTable.Get(new(c.X, Floor, c.Z)) != Voxel.Air
                || FakeBuildTable.Get(new(c.X, Floor + 1, c.Z)) != Voxel.Air);
        var tick = 0;
        f.TakesNothing = () => tick < 11;  // longer than the 8-tick wait: exercises both settle and open-cell retry in BuildJob.Tick
        kiln.Run(job.Cancel);
        var mostWater = 0;
        while (!job.Completed.IsCompleted && tick < 60)
        {
            f.Calls.Clear();
            tick++;
            kiln.Step();
            mostWater = Math.Max(mostWater, f.Calls.Count(c => c == "water add"));
        }
        hold.Dispose();
        Assert.True(job.Completed.IsCompleted, "job rollback hung on the wait after a cut");
        var result = job.Completed.Result;
        Assert.True(result.RollbackComplete, result.Reason);
        Assert.False(sawSolidDuringPour, "job rollback poured water before removing blocks");
        Assert.Equal(startVolume, Total(f));
        AssertBox(kiln, box, Voxel.Air);
        Assert.True(tick >= 11, $"expected settle wait plus open-cell retry, took {tick} ticks");
        if (msPerTick is not null) Assert.InRange(mostWater, 16, 32);
    }

    [Fact]
    public async Task A_prop_in_a_cleared_pool_is_removed_before_pour_and_restored_after_draw()
    {
        using var kiln = Start(out var f);
        var box = new CellBox(64, Floor, 64, 2, 2, 2);
        var columns = (from z in Enumerable.Range(64, 2) from x in Enumerable.Range(64, 2) select (x, z)).ToArray();
        var spot = new WorldPosition(32.25, 52.25, 32.25);
        const uint actor = 96362;
        const string owner = "player:96362";

        f.Solids = true;
        f.ColumnRemove = true;
        Full(f, columns);
        var startVolume = Total(f);

        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "clear and prop" }));
        Assert.True((await kiln.Run(() => Water.Clear(box, new() { Actor = new(actor), Transaction = tx }))).Ok);
        var placed = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), spot, options: tx.Options));
        kiln.Run(() => tx.Commit());
        Assert.Equal(0, Total(f));
        Assert.NotNull(kiln.Run(() => Build.Prop(placed)));

        // Undo: prop is removed before water is poured back.
        var propPresentDuringPour = false;
        f.WaterWriting = () => propPresentDuringPour |= Build.Prop(placed) is not null;
        var (undo1, _) = RunReversal(kiln, () => Build.Undo(owner));
        Assert.False(propPresentDuringPour, "undo poured water while the placed prop still stood in the pool");
        Assert.True(undo1.Complete, undo1.Reason);
        Assert.Equal(1, undo1.PropsRemoved);
        Assert.Null(kiln.Run(() => Build.Prop(placed)));
        Assert.Equal(startVolume, Total(f));

        // Redo: water is drawn before the prop is placed back.
        var beforeProp = FakeBuildTable.LastPlaced;
        var propPlacedDuringDraw = false;
        f.WaterWriting = () => propPlacedDuringDraw |= FakeBuildTable.LastPlaced != beforeProp;
        var (redo1, _) = RunReversal(kiln, () => Build.Redo(owner));
        Assert.False(propPlacedDuringDraw, "redo put the prop back before drawing the water");
        Assert.True(redo1.Complete, redo1.Reason);
        Assert.Equal(1, redo1.PropsRestored);
        var restored = FakeBuildTable.LastPlaced;
        Assert.NotEqual(beforeProp, restored);
        Assert.NotNull(kiln.Run(() => Build.Prop(restored)));
        Assert.Equal(0, Total(f));

        // Second undo: prop goes before pour again.
        propPresentDuringPour = false;
        f.WaterWriting = () => propPresentDuringPour |= Build.Prop(restored) is not null;
        var (undo2, _) = RunReversal(kiln, () => Build.Undo(owner));
        Assert.False(propPresentDuringPour);
        Assert.True(undo2.Complete, undo2.Reason);
        Assert.Equal(startVolume, Total(f));
    }

    [Theory]
    [InlineData(1)]   // items finish during the 8-tick settle wait, before pour completes
    [InlineData(12)]  // items finish after pour completes (WaitingForItems after pour)
    public async Task A_removed_chest_in_a_cleared_pool_gets_its_items_back_and_redoes_cleanly(int readyAfter)
    {
        using var kiln = Start(out var f);
        var prevIo = JournalItems.IO;
        try
        {
            var items = new FakeJournalItems { RealTicks = true, ReadyAfter = readyAfter };
            var template = Guid.NewGuid();
            items.ContainerTemplates.Add(template);
            JournalItems.IO = items;
            var actor = readyAfter == 1 ? 96363u : 96364u;
            var owner = $"player:{actor}";
            var box = new CellBox(64, Floor, 64, 2, 1, 2);
            var columns = (from z in Enumerable.Range(64, 2) from x in Enumerable.Range(64, 2) select (x, z)).ToArray();

            f.Solids = true;
            f.ColumnRemove = true;
            foreach (var (x, z) in columns) f.Wet[new(x, Floor, z)] = 256;
            var startVolume = Total(f);
            var chest = kiln.Run(() => Build.PlaceProp(template, Beside, options: new() { Journal = false }));
            items.Put(chest, 0, new ItemId(0x1001), 20);

            var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "clear chest build" }));
            Assert.True((await kiln.Run(() => Water.Clear(box, new() { Actor = new(actor), Transaction = tx }))).Ok);
            Assert.True(kiln.Run(() => Build.RemoveProp(chest, tx.Options)));
            WriteBox(kiln, box, Voxel.Of(3), tx.Options);
            kiln.Run(() => tx.Commit());

            // Undo: blocks cut -> chest put back -> 8-tick settle -> water poured -> items wait finishes.
            var (undo, _) = RunReversal(kiln, () => Build.Undo(owner));
            Assert.True(undo.Complete, undo.Reason);
            Assert.Equal(startVolume, Total(f));
            AssertBox(kiln, box, Voxel.Air);
            var back = FakeBuildTable.LastPlaced;
            Assert.Equal(20, items.Of(back).Slots[0].Count);

            // Redo: water drawn -> blocks placed -> chest removed (its items match).
            var (redo, _) = RunReversal(kiln, () => Build.Redo(owner));
            Assert.True(redo.Complete, redo.Reason);
            Assert.Equal(0, Total(f));
            AssertBox(kiln, box, Voxel.Of(3));
            Assert.Null(kiln.Run(() => Build.Prop(back)));
        }
        finally { JournalItems.IO = prevIo; }
    }

    [Fact]
    public async Task A_zone_appearing_between_draw_cells_and_pour_stops_cleanly_and_the_next_run_finishes()
    {
        using var kiln = Start(out var f);
        using var zones = new TestZones();
        var boxA = new CellBox(64, Floor, 64, 2, 1, 1);  // world x 32..33: clear + build
        var boxB = new CellBox(96, Floor, 64, 2, 1, 1);  // world x 48..49: fill only (no cells on B)
        const uint actor = 96365;
        const string owner = "player:96365";

        f.Solids = true;
        f.ColumnRemove = true;
        f.Wet[new(64, Floor, 64)] = 256;
        f.Wet[new(65, Floor, 64)] = 256;

        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "two passes zoned" }));
        Assert.True((await kiln.Run(() => Water.Clear(boxA, new() { Actor = new(actor), Transaction = tx }))).Ok);
        WriteBox(kiln, boxA, Voxel.Of(3), tx.Options);
        Assert.True((await kiln.Run(() => Water.Fill(boxB, new() { Actor = new(actor), Transaction = tx }))).Ok);
        kiln.Run(() => tx.Commit());
        var id = Build.History(owner)[0].Id;

        var options = new BuildHistoryOptions { Actor = new(actor), RespectZones = true };
        var heard = new List<BuildEditEvent>();
        using var listener = Listen(kiln, heard);

        // Run 1: draw finishes on B, then a zone appears over A before cells run.
        var draws = 0;
        f.WaterWriting = () => { if (++draws == 2) zones.Add(21, new(32.1, 52.1, 32.1), new(32.9, 52.4, 32.4)); };
        var (run1, _) = RunReversal(kiln, () => Build.UndoWith(owner, null, options));
        f.WaterWriting = null;
        Assert.Equal((BuildRefusal.Zone, 21u), (run1.Refusal, run1.Zone));
        Assert.Equal(0, f.Wet.GetValueOrDefault(new(96, Floor, 64)) + f.Wet.GetValueOrDefault(new(97, Floor, 64)));
        AssertBox(kiln, boxA, Voxel.Of(3));  // cells did not run
        Assert.Single(Build.History(owner));
        var e1 = Assert.Single(heard);
        Assert.True(e1.Changed);
        Assert.Equal(id, e1.ReversedId);
        Assert.Null(e1.Result);  // only draw water ran

        // Draw on B is done: a zone over B alone no longer refuses CheckUndo (WaterParts skips finished draw).
        zones.Clear();
        zones.Add(22, new(48.1, 52.1, 32.1), new(48.9, 52.4, 32.4));
        Assert.True(kiln.Run(() => Build.CheckUndo(id, options)).Ok);

        // Run 2: cells cut A, then during the 8-tick settle wait a zone appears over A before pour runs.
        heard.Clear();
        var run2Task = kiln.Run(() => Build.UndoWith(owner, null, options));
        Assert.False(run2Task.IsCompleted);  // cells ran and entered settle wait
        AssertBox(kiln, boxA, Voxel.Air);
        zones.Add(23, new(32.1, 52.1, 32.1), new(32.9, 52.4, 32.4));
        kiln.StepUntil(() => run2Task.IsCompleted, 20);
        var run2 = run2Task.Result!;
        Assert.Equal((BuildRefusal.Zone, 23u), (run2.Refusal, run2.Zone));
        Assert.Equal(0, Total(f));  // pour did not run
        Assert.Single(Build.History(owner));
        var e2 = Assert.Single(heard);
        Assert.True(e2.Changed);
        Assert.Equal(2, e2.Result!.CellsChanged);

        // Run 3: remove A's zone (keep B's zone 22!) -> pour finishes A cleanly.
        zones.Clear();
        zones.Add(22, new(48.1, 52.1, 32.1), new(48.9, 52.4, 32.4));
        heard.Clear();
        var (run3, _) = RunReversal(kiln, () => Build.UndoWith(owner, null, options));
        Assert.True(run3.Complete, run3.Reason);
        Assert.Equal(512, Total(f));
        Assert.Empty(Build.History(owner));
        Assert.Single(Build.RedoHistory(owner));
        var e3 = Assert.Single(heard);
        Assert.True(e3.Changed);
        Assert.Null(e3.Result);  // only pour water ran

        // One redo brings back all three runs' work.
        zones.Clear();
        var (redo, _) = RunReversal(kiln, () => Build.Redo(owner));
        Assert.True(redo.Complete, redo.Reason);
        AssertBox(kiln, boxA, Voxel.Of(3));
        Assert.Equal(0, f.Wet.GetValueOrDefault(new(64, Floor, 64)) + f.Wet.GetValueOrDefault(new(65, Floor, 64)));
        Assert.Equal(512, f.Wet.GetValueOrDefault(new(96, Floor, 64)) + f.Wet.GetValueOrDefault(new(97, Floor, 64)));
    }

    [Fact]
    public async Task A_base_permission_refusal_between_water_passes_leaves_a_state_the_next_run_finishes()
    {
        using var kiln = Start(out var f);
        var boxA = new CellBox(64, Floor, 64, 2, 1, 1);  // clear + build
        var boxB = new CellBox(96, Floor, 64, 2, 1, 1);  // fill
        const uint actor = 96366;
        const string owner = "player:96366";

        f.Solids = true;
        f.ColumnRemove = true;
        f.Wet[new(64, Floor, 64)] = 256;
        f.Wet[new(65, Floor, 64)] = 256;

        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "two passes base" }));
        Assert.True((await kiln.Run(() => Water.Clear(boxA, new() { Actor = new(actor), Transaction = tx }))).Ok);
        WriteBox(kiln, boxA, Voxel.Of(3), tx.Options);
        Assert.True((await kiln.Run(() => Water.Fill(boxB, new() { Actor = new(actor), Transaction = tx }))).Ok);
        kiln.Run(() => tx.Commit());

        // One base covering A and B. Allow upfront check, Draw (2 cells) and Cells (1 slice), then refuse Pour.
        FakeBuildTable.ResetCounts();
        FakeBuildTable.WaterBases = [new(new(777), new(40, 52, 32), new(20, 4, 4), false)];
        var allowPour = false;
        var options = new BuildHistoryOptions
        {
            BasePermission = _ => allowPour || FakeBuildTable.Commits == 0,
        };
        var (stopped, _) = RunReversal(kiln, () => Build.UndoWith(owner, null, options));
        Assert.Equal((BuildRefusal.Base, 777u), (stopped.Refusal, stopped.Zone));
        Assert.Equal(0, Total(f));       // B drawn, A not poured yet
        AssertBox(kiln, boxA, Voxel.Air);  // A's blocks already cut
        Assert.Single(Build.History(owner));

        allowPour = true;
        var (finished, _) = RunReversal(kiln, () => Build.UndoWith(owner, null, options));
        Assert.True(finished.Complete, finished.Reason);
        Assert.Equal(512, Total(f));
        Assert.Empty(Build.History(owner));

        var (redo, _) = RunReversal(kiln, () => Build.Redo(owner));
        Assert.True(redo.Complete, redo.Reason);
        AssertBox(kiln, boxA, Voxel.Of(3));
        Assert.Equal(512, f.Wet.GetValueOrDefault(new(96, Floor, 64)) + f.Wet.GetValueOrDefault(new(97, Floor, 64)));
        Assert.Equal(0, f.Wet.GetValueOrDefault(new(64, Floor, 64)) + f.Wet.GetValueOrDefault(new(65, Floor, 64)));
    }

    // A pool of one row, two cells deep, drained and built full in one step of history, then an undo that has taken the
    // blocks out and waits before it pours.
    private static async Task<(Task<UndoResult?> Undo, JournalEntry Entry)> UndoWaitingToPour(KilnHarness kiln, Fake f, uint actor)
    {
        var box = new CellBox(64, Floor, 64, 5, 2, 1);
        f.Solids = true;
        Full(f, PoolRow);
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "clear and build" }));
        Assert.True((await kiln.Run(() => Water.Clear(box, new() { Actor = new(actor), Transaction = tx }))).Ok);
        WriteBox(kiln, box, Voxel.Of(3), tx.Options);
        kiln.Run(() => tx.Commit());
        var entry = Newest($"player:{actor}");
        f.Calls.Clear();
        var undo = kiln.Run(() => Build.Undo($"player:{actor}"));
        Assert.False(undo.IsCompleted);
        AssertBox(kiln, box, Voxel.Air);
        Assert.DoesNotContain("water add", f.Calls);
        return (undo, entry);
    }

    private static readonly (int X, int Z)[] PoolRow = Enumerable.Range(64, 5).Select(x => (x, 64)).ToArray();

    // What others do in the ticks between the cut and the pour is theirs: the pool is filled up to its old surface and no
    // further, and what no longer fits is in the result.
    [Theory]
    [InlineData("pour", 300, 2560)]
    [InlineData("floor", 256, 2304)]
    [InlineData("full", 512, 2048)]
    public async Task What_others_do_between_the_cut_and_the_pour_is_kept_and_the_result_says_what_is_missing(string what, int missing, int total)
    {
        using var kiln = Start(out var f);
        var (undo, _) = await UndoWaitingToPour(kiln, f, what switch { "pour" => 96367u, "floor" => 96368u, _ => 96369u });
        kiln.Step(3);
        if (what == "pour") { f.Wet[new(64, Floor, 64)] = 256; f.Wet[new(64, Floor + 1, 64)] = 44; }
        else WriteBox(kiln, new(68, Floor, 64, 1, what == "full" ? 2 : 1, 1), Voxel.Of(4), new() { Journal = false });
        kiln.StepUntil(() => undo.IsCompleted, 60);
        var result = undo.Result!;
        Assert.Equal((false, missing / 256.0, (2560 - missing) / 256.0), (result.Complete, result.WaterMissing, result.WaterRestored));
        Assert.Contains("water", result.Reason);
        Assert.Equal(total, Total(f));
        Assert.DoesNotContain(f.Wet, w => w.Key.Y > Floor + 1 && w.Value > 0);
    }

    [Fact]
    public async Task Tiles_that_unload_between_the_cut_and_the_pour_lose_no_water()
    {
        using var kiln = Start(out var f);
        var (undo, _) = await UndoWaitingToPour(kiln, f, 96370);
        f.Loaded = false;  // the voxel tiles; the water there is still simulated
        var tick = 0;
        f.TakesNothing = () => tick < 12;  // longer than the wait after the cut
        while (!undo.IsCompleted && tick < 60) { tick++; kiln.Step(); }
        var result = (await undo)!;
        Assert.True(result.Complete, result.Reason);
        Assert.Equal(2560, Total(f));
    }

    // The walk is worked out in the step that ends a pass. Should that fail (out of memory), the next run works it out.
    [Fact]
    public async Task A_walk_that_could_not_be_worked_out_is_worked_out_by_the_next_run()
    {
        using var kiln = Start(out var f);
        Full(f, PoolRow);
        await Drain(kiln, f, 96371, new(64, Floor, 64, 5, 2, 1), PoolRow, 1);
        var entry = Newest("player:96371");
        kiln.Run(() =>
        {
            var r = new JournalReversal(entry);
            while (!Walking(r)) r.Step(8192);
            typeof(JournalReversal).GetField("_sweep", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(r, null);
            for (var i = 0; !r.Done; i++) { Assert.True(i < 5000, "it never ended"); r.Step(8192); }
            Assert.True(r.Result.Complete, r.Result.Reason);
        });
        Assert.Equal(2560, Total(f));
    }

    // An undo that drew from a column and poured into it leaves two records for it. A redo in two runs, stopped at any
    // step, brings both back.
    [Fact]
    public async Task A_redo_in_two_runs_brings_back_both_directions_of_one_column()
    {
        using var kiln = Start(out var f);
        const uint actor = 96372;
        const string owner = "player:96372";
        var lower = new CellBox(64, Floor, 64, 5, 1, 1);
        var both = lower with { SizeY = 2 };
        long Layer(int y) => PoolRow.Sum(c => (long)f.Wet.GetValueOrDefault(new(c.X, y, c.Z)));
        f.Solids = f.ColumnRemove = true;
        var steps = 1;
        for (var stop = 0; stop < steps; stop++)
        {
            f.Wet.Clear();
            WriteBox(kiln, both, Voxel.Air, new() { Journal = false });
            foreach (var (x, z) in PoolRow) f.Wet[new(x, Floor, z)] = 256;
            var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "raise the pool" }));
            Assert.True((await kiln.Run(() => Water.Clear(both, new() { Actor = new(actor), Transaction = tx }))).Ok);
            WriteBox(kiln, lower, Voxel.Of(3), tx.Options);
            Assert.True((await kiln.Run(() => Water.Fill(both, new() { Actor = new(actor), Transaction = tx }))).Ok);
            kiln.Run(() => tx.Commit());
            Assert.Equal((0L, 1280L), (Layer(Floor), Layer(Floor + 1)));
            var (undo, _) = RunReversal(kiln, () => Build.Undo(owner));
            Assert.True(undo.Complete, undo.Reason);
            Assert.Equal((1280L, 0L), (Layer(Floor), Layer(Floor + 1)));
            var entry = Newest(owner, redo: true);
            Assert.Equal(10, entry.Water.Count);
            kiln.Run(() =>
            {
                var r = new JournalReversal(entry, redo: true);
                var n = 0;
                for (; !r.Done; n++)
                {
                    Assert.True(n < 500, "it never ended");
                    if (n == stop) _ = r.Partial();  // as Journal.Stopped does on a stopped run
                    r.Step(8192);
                    if (r.WaitingToSettle) r.Settled();
                }
                steps = n;
                Assert.True(r.Result.Complete, r.Result.Reason);
                Assert.Equal(0, r.Inverse.Water.Sum(p => p.Credits.Sum(c => (long)c)));  // as much drawn as poured
            });
            Assert.Equal((0L, 1280L), (Layer(Floor), Layer(Floor + 1)));
            AssertBox(kiln, lower, Voxel.Of(3));
        }
        Assert.InRange(steps, 10, 100);
    }
}
