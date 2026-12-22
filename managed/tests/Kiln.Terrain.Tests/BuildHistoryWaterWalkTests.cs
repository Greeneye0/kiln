// SPDX-License-Identifier: MIT
using System.Reflection;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// The walk at the end of a reversal's water (since 1.0), where it could take or give water that is not the entry's:
// what it moved is used up, also after a stop or an exception, and it stays between the levels the water stood at.
// Actors 96311-96330.
public sealed partial class WaterTests
{
    private static JournalEntry Newest(string owner, bool redo = false) =>
        (JournalEntry)typeof(Build).Assembly.GetType("Kiln.Journal")!.GetMethod("Last")!.Invoke(null, [owner, redo])!;

    // Every recorded cell has had its turn; what follows is the walk over the columns.
    private static bool Walking(JournalReversal? r) =>
        r is not null && (int)typeof(JournalReversal).GetField("_waterPatch", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(r)! < 0;

    // A fill that ran on into columns it had not reached yet; what it poured.
    private static async Task<long> RunningFill(KilnHarness kiln, Fake f, uint actor)
    {
        f.ColumnRemove = true;
        f.Waiting = () => Level(f, Basin);
        var filled = await kiln.Run(() => Water.Fill(BasinBox, new() { Actor = new(actor), ColumnsPerStep = 32 }));
        Assert.True(filled.Ok, filled.Reason);
        Level(f, Basin);
        return Total(f);
    }

    // The water of the first `cells` cells above the floor levels out; what is higher stays where it is.
    private static void LevelPool(Fake f, IReadOnlyList<(int X, int Z)> columns, int cells)
    {
        var total = columns.Sum(c => Enumerable.Range(Floor, cells).Sum(y => (long)f.Wet.GetValueOrDefault(new(c.X, y, c.Z))));
        for (var i = 0; i < columns.Count; i++)
        {
            var units = total / columns.Count + (i < total % columns.Count ? 1 : 0);
            for (var y = Floor; y < Floor + cells; y++, units -= Math.Min(units, 256))
                f.Wet[new(columns[i].X, y, columns[i].Z)] = (ushort)Math.Min(units, 256);
        }
    }

    // Clears the box, column by column while the pool levels out, until nothing is left in it.
    private static async Task DrainPool(KilnHarness kiln, Fake f, uint actor, CellBox box, IReadOnlyList<(int X, int Z)> pool, int cells, int perStep)
    {
        f.Waiting = () => LevelPool(f, pool, cells);
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "drain" }));
        for (var pass = 0; Total(f) > 0; pass++)
        {
            Assert.True(pass < 200, "the pool never drained");
            var cleared = await kiln.Run(() => Water.Clear(box, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = perStep }));
            Assert.True(cleared.Ok, cleared.Reason);
            LevelPool(f, pool, cells);
        }
        kiln.Run(() => tx.Commit());
    }

    [Fact]
    public async Task What_the_walk_moved_is_used_up_when_the_entry_is_kept()
    {
        using var kiln = Start(out var f);
        var poured = await RunningFill(kiln, f, 96311);
        var entry = Newest("player:96311");
        kiln.Run(() =>
        {
            // as a job's rollback that stops in the walk: the job's entry stays in history with what is left
            var rollback = new JournalReversal(entry);
            while (!Walking(rollback)) rollback.Step(8192);
            var before = Total(f);
            for (var i = 0; i < 5000 && Total(f) > before - 300 && !rollback.Done; i++) rollback.Step(8192);
            Assert.False(rollback.Done, "the walk ended before the test could stop it");
            Assert.InRange(Total(f), 1, before - 300);
            // then somebody pours water of their own
            var held = Total(f);
            foreach (var (x, z) in Basin) f.Wet[new(x, Floor + 3, z)] = 256;
            LevelPool(f, Basin, 6);
            var next = new JournalReversal(entry);
            for (var i = 0; i < 20000 && !next.Done; i++) next.Step(8192);
            Assert.True(next.Done);
            Assert.Equal(256 * 256, Total(f));  // all of theirs, none of the fill's
            Assert.Equal(held / 256.0, next.Result.WaterRestored);
        });
        Assert.True(poured > 0);
    }

    [Fact]
    public async Task An_exception_out_of_a_write_of_the_walk_moves_nothing_twice()
    {
        using var kiln = Start(out var f);
        const string owner = "player:96312";
        var poured = await RunningFill(kiln, f, 96312);
        foreach (var (x, z) in Basin) f.Wet[new(x, Floor + 3, z)] = 20;  // others' water since
        Level(f, Basin);
        var others = Total(f) - poured;
        var entry = Newest(owner);
        f.AfterRemove = () =>
        {
            if (!Walking(entry.Reversal)) return;
            f.AfterRemove = null;
            throw new InvalidOperationException("injected");
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => kiln.Run(() => Build.Undo(owner)));
        var undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal(others, Total(f));
        var redo = (await kiln.Run(() => Build.Redo(owner)))!;
        Assert.True(redo.Complete, redo.Reason);
        // the part the exception hid too (the level itself was recorded in whole units, which can cost a fraction of a cell)
        Assert.InRange(Total(f), poured + others - 255, poured + others);
        Assert.Equal((poured + others - Total(f)) / 256.0, redo.WaterMissing);
    }

    [Fact]
    public async Task A_puddle_on_a_ledge_does_not_raise_the_pool_below_it()
    {
        using var kiln = Start(out var f);
        Full(f, Basin);
        var ledge = new CellPos(64, Floor + 5, 64);
        f.Wet[ledge] = 200;
        await DrainPool(kiln, f, 96313, BasinBox with { SizeY = 6 }, Basin, 4, 32);
        var above = false;
        f.WaterWriting = () => above |= f.Wet.Any(w => w.Key.Y >= Floor + 2 && w.Key != ledge && w.Value > 0);
        var undo = (await kiln.Run(() => Build.Undo("player:96313")))!;
        f.WaterWriting();
        Assert.False(above, "error undo poured above the pool's old surface, toward the puddle's");
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal(200, f.Wet[ledge]);
        Assert.Equal(BasinUnits + 200, Total(f));
    }

    [Fact]
    public async Task Water_falling_into_a_pool_does_not_raise_it()
    {
        using var kiln = Start(out var f);
        var row = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        Full(f, row);
        for (var y = Floor + 2; y < Floor + 7; y++) f.Wet[new(64, y, 64)] = 40;
        await DrainPool(kiln, f, 96314, new(64, Floor, 64, 5, 7, 1), row, 2, 1);
        var above = false;
        f.WaterWriting = () => above |= f.Wet.Any(w => w.Key.X != 64 && w.Key.Y >= Floor + 2 && w.Value > 0);
        var undo = (await kiln.Run(() => Build.Undo("player:96314")))!;
        f.WaterWriting();
        Assert.False(above, "error undo poured the pool up to where the falling water began");
        Assert.True(undo.WaterRestored > 9, undo.Reason);  // 10 cells of pool
    }

    [Fact]
    public async Task A_pool_behind_a_ridge_keeps_the_water_it_had()
    {
        using var kiln = Start(out var f);
        f.ColumnRemove = true;
        // a pool two cells deep, a ridge as high as its surface, a dry basin; the fill puts one cell over all of it
        for (var x = 64; x < 68; x++) { f.Wet[new(x, Floor, 64)] = 256; f.Wet[new(x, Floor + 1, 64)] = 256; }
        kiln.Run(() => Build.Write(new CellBox(68, Floor, 64, 1, 2, 1), [Voxel.Of(2), Voxel.Of(2)], new() { Journal = false }));
        var filled = await kiln.Run(() => Water.Fill(new CellBox(64, Floor, 64, 9, 3, 1), new() { Actor = new(96315), ColumnsPerStep = 9 }));
        Assert.True(filled.Ok, filled.Reason);
        for (var x = 64; x < 68; x++) f.Wet[new(x, Floor + 2, 64)] = 0;  // what was poured on the pool ran off elsewhere
        var undo = (await kiln.Run(() => Build.Undo("player:96315")))!;
        Assert.All(Enumerable.Range(64, 4), x => Assert.Equal(512, Held(f, (x, 64))));
        Assert.All(Enumerable.Range(68, 5), x => Assert.Equal(0, Held(f, (x, 64))));
        Assert.Equal(4, undo.WaterMissing);
    }

    [Fact]
    public async Task The_walk_pours_nothing_on_what_was_built_since()
    {
        using var kiln = Start(out var f);
        var row = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        Full(f, row);
        await Drain(kiln, f, 96316, new(64, Floor, 64, 5, 2, 1), row, 1);
        // the last column, recorded with little water, has a roof over its lowest cell now
        kiln.Run(() => Build.Write(new CellBox(68, Floor + 1, 64, 1, 1, 1), [Voxel.Of(3)], new() { Journal = false }));
        f.Solids = true;
        var undo = (await kiln.Run(() => Build.Undo("player:96316")))!;
        Assert.DoesNotContain(f.Wet, w => w.Key.X == 68 && w.Key.Y > Floor && w.Value > 0);
        Assert.Equal(256, Held(f, (68, 64)));
        Assert.Equal(1, undo.WaterMissing);
    }

    [Fact]
    public async Task Water_falling_into_a_pool_is_not_taken_out_of_the_pool()
    {
        using var kiln = Start(out var f);
        f.ColumnRemove = true;
        var row = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        Full(f, row);
        var filled = await kiln.Run(() => Water.Fill(new CellBox(64, Floor, 64, 5, 7, 1), new() { Actor = new(96320), ColumnsPerStep = 5 }));
        Assert.True(filled.Ok, filled.Reason);
        // what was poured ran off elsewhere, and a stream falls into the first column from now on
        for (var y = Floor + 2; y < Floor + 7; y++) foreach (var (x, z) in row) f.Wet[new(x, y, z)] = 0;
        var entry = Newest("player:96320");
        f.SampleRefusal = _ => { if (Walking(entry.Reversal)) f.Wet[new(64, Floor + 6, 64)] = 40; return null; };
        var undo = (await kiln.Run(() => Build.Undo("player:96320")))!;
        Assert.All(row, c => Assert.Equal((256, 256), (f.Wet[new(c.X, Floor, c.Z)], f.Wet[new(c.X, Floor + 1, c.Z)])));
        Assert.True(undo.WaterRestored > 0);
    }

    // A base round all of the test's water, so that every write is asked about.
    private static void BaseRound() => FakeBuildTable.WaterBases = [new(new(777), new(32, 52, 32), new(20, 20, 20), false)];

    [Fact]
    public async Task A_roof_a_permission_builds_while_it_is_asked_gets_no_water_on_it()
    {
        using var kiln = Start(out var f);
        var row = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        Full(f, row);
        var box = new CellBox(64, Floor, 64, 5, 2, 1);
        await Drain(kiln, f, 96321, box, row, 1);
        BaseRound();
        f.Solids = true;
        var entry = Newest("player:96321");
        var held = -1L;  // in and above the roof's cells
        long High() => f.Wet.Where(w => w.Key.Y > Floor).Sum(w => (long)w.Value);
        var options = new BuildHistoryOptions
        {
            BasePermission = _ =>
            {
                if (held >= 0 || !Walking(entry.Reversal)) return true;
                held = High();
                Build.Write(box with { Y = Floor + 1, SizeY = 1 }, Enumerable.Repeat(Voxel.Of(3), 5).ToArray(), new() { Journal = false });
                return true;
            },
        };
        var undo = (await kiln.Run(() => Build.UndoWith("player:96321", null, options)))!;
        Assert.True(held >= 0, "the walk was never asked about");
        Assert.Equal(held, High());
        Assert.False(undo.Complete);
    }

    [Fact]
    public async Task A_column_a_permission_changed_is_looked_at_again()
    {
        using var kiln = Start(out var f);
        await kiln.Run(() => Water.Fill(Box, new() { Actor = new(96322) }));
        f.Wet.Clear();  // it ran off, and some comes back at the end
        BaseRound();
        var entry = Newest("player:96322");
        bool back = false, changed = false;
        f.SampleRefusal = _ => { if (!back && Walking(entry.Reversal)) { back = true; f.Wet[Box.Min] = 200; } return null; };
        var options = new BuildHistoryOptions
        {
            BasePermission = _ => { if (!changed && Walking(entry.Reversal)) { changed = true; f.Wet[Box.Min] = 150; } return true; },
        };
        var undo = (await kiln.Run(() => Build.UndoWith("player:96322", null, options)))!;
        Assert.True(changed);
        Assert.Equal(0, Total(f));
        Assert.Equal(150 / 256.0, undo.WaterRestored);
    }

    // At every step: what the entry has left to give, what the record says and what the water did agree, and the next run
    // takes or pours exactly the rest it can.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_at_any_step_leaves_credits_and_record_that_match_the_water(bool fill)
    {
        using var kiln = Start(out var f);
        var row = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        var box = new CellBox(64, Floor, 64, 5, 2, 1);
        var actor = fill ? 96323u : 96324u;
        var steps = 1;
        for (var stop = 0; stop < steps; stop++)
        {
            f.Wet.Clear(); f.ColumnRemove = fill;
            if (fill)
            {
                f.Waiting = () => Level(f, row);
                Assert.True((await kiln.Run(() => Water.Fill(box, new() { Actor = new(actor), ColumnsPerStep = 1 }))).Ok);
                Level(f, row);
            }
            else { Full(f, row); await Drain(kiln, f, actor, box, row, 1); }
            var entry = Newest($"player:{actor}");
            var start = Total(f);
            var recorded = Credits(entry);
            kiln.Run(() =>
            {
                var first = new JournalReversal(entry);
                var n = 0;
                for (; n < stop && !first.Done; n++) Step(first, n);
                Check(first, start);
                var second = new JournalReversal(entry);
                var from = Total(f);
                for (n = 0; !second.Done; n++) { Assert.True(n < 5000, "it never ended"); Step(second, n); }
                Check(second, from);
                if (stop == 0) steps = n + 1;
                // all of it, but for the level's own whole units (1 %, as for a complete result)
                Assert.True(Math.Abs(Total(f) - (fill ? 0 : 5 * 512)) <= 25, $"stopped after {stop} steps: {Total(f)} units in the end");
            });

            void Step(JournalReversal r, int n)
            {
                r.Step(8192);
                if (n % 3 == 2) Level(f, row);
            }
            void Check(JournalReversal r, long before)
            {
                Assert.Equal(recorded, Credits(entry) + Math.Abs(Total(f) - start));
                Assert.Equal(Total(f) - before, r.Partial()?.Water.Sum(p => p.Credits.Sum(c => (long)c)) ?? 0);
                Assert.Equal(Math.Abs(Total(f) - before) / 256.0, r.Result.WaterRestored);
            }
        }
        Assert.InRange(steps, 20, 500);
    }

    private static long Credits(JournalEntry entry) => entry.Water.Sum(p => p.Credits.Sum(c => (long)Math.Abs(c)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_and_redo_in_turn_lose_no_water_and_the_record_does_not_grow(bool fill)
    {
        using var kiln = Start(out var f);
        var actor = fill ? 96317u : 96318u;
        var owner = $"player:{actor}";
        long done = BasinUnits, patches = 0;
        if (fill) done = await RunningFill(kiln, f, actor);
        else { Full(f, Basin); await Drain(kiln, f, actor, BasinBox, Basin, 32); }
        for (var round = 0; round < 8; round++)
        {
            var undo = (await kiln.Run(() => Build.Undo(owner)))!;
            Assert.True(undo.Complete, undo.Reason);
            Level(f, Basin);
            Assert.True(Total(f) == (fill ? 0 : done), $"undo {round}: {Total(f)} units");
            var redo = (await kiln.Run(() => Build.Redo(owner)))!;
            Assert.True(redo.Complete, redo.Reason);
            Level(f, Basin);
            // (levels are recorded in whole units, so a fill can come back a fraction of a cell short, but not a bit more each time)
            Assert.True(fill ? Total(f) > done - 256 && Total(f) <= done : Total(f) == 0, $"redo {round}: {Total(f)} units of {done}");
            var now = Newest(owner).Water.Count;
            if (round == 0) patches = Math.Max(now, Basin.Count);
            Assert.True(now <= patches, $"round {round}: {now} water patches, {patches} after the first");
        }
    }

    [Fact]
    public async Task A_permission_that_changes_the_water_it_is_asked_about_is_seen()
    {
        using var kiln = Start(out var f);
        var cell = Box with { SizeY = 1 };
        f.Wet[Box.Min] = 256;
        await kiln.Run(() => Water.Clear(cell, new() { Actor = new(96319) }));
        FakeBuildTable.WaterBases = [new(new(777), new(32, 52, 32), new(4, 4, 4), false)];
        var asked = 0;
        var options = new BuildHistoryOptions { BasePermission = _ => { if (++asked == 2) f.Wet[Box.Min] = 200; return true; } };
        var undo = (await kiln.Run(() => Build.UndoWith("player:96319", null, options)))!;
        Assert.Equal(2, asked);
        Assert.Equal(256, Total(f));  // not 256 on top of the 200
        Assert.Equal(56 / 256.0, undo.WaterRestored);
    }
}
