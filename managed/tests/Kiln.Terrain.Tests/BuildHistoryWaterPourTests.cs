// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 1.0: what the water level stops a reversal from putting back is poured or drawn at the end (a pool levels out
// while it is drained). Actors 96301-96399, with BuildHistoryWaterCutTests.
public sealed partial class WaterTests
{
    private const int Floor = 104;
    private static readonly IReadOnlyList<(int X, int Z)> Basin =
        (from z in Enumerable.Range(64, 16) from x in Enumerable.Range(64, 16) select (x, z)).ToArray();
    private static readonly CellBox BasinBox = new(64, Floor, 64, 16, 2, 16);
    private const long BasinUnits = 16 * 16 * 2 * 256;

    private static long Total(Fake f) => f.Wet.Values.Sum(v => (long)v);
    private static int Held(Fake f, (int X, int Z) c) => Enumerable.Range(Floor, 8).Sum(y => f.Wet.GetValueOrDefault(new(c.X, y, c.Z)));

    // The water levels out over the columns, bottom up; what does not divide goes to the first ones.
    private static void Level(Fake f, IReadOnlyList<(int X, int Z)> columns)
    {
        var total = columns.Sum(c => (long)Held(f, c));
        for (var i = 0; i < columns.Count; i++)
        {
            var units = total / columns.Count + (i < total % columns.Count ? 1 : 0);
            for (var y = Floor; y < Floor + 8; y++, units -= Math.Min(units, 256))
            {
                var p = new CellPos(columns[i].X, y, columns[i].Z);
                if (units > 0) f.Wet[p] = (ushort)Math.Min(units, 256);
                else f.Wet.Remove(p);
            }
        }
    }

    private static void Full(Fake f, IReadOnlyList<(int X, int Z)> columns)
    {
        foreach (var (x, z) in columns) { f.Wet[new(x, Floor, z)] = 256; f.Wet[new(x, Floor + 1, z)] = 256; }
    }

    // Drains the columns dry in one transaction while the water levels out between the slices: a column whose turn comes
    // late is recorded with less water than it had, and water that flowed back is cleared again.
    private static async Task Drain(KilnHarness kiln, Fake f, uint actor, CellBox box, IReadOnlyList<(int X, int Z)> columns, int perStep)
    {
        f.Waiting = () => Level(f, columns);
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "drain" }));
        for (var pass = 0; Total(f) > 0; pass++)
        {
            Assert.True(pass < 200, "the pool never drained");
            var cleared = await kiln.Run(() => Water.Clear(box, new() { Actor = new(actor), Transaction = tx, ColumnsPerStep = perStep }));
            Assert.True(cleared.Ok, cleared.Reason);
            Level(f, columns);
        }
        kiln.Run(() => tx.Commit());
    }

    [Fact]
    public async Task A_pool_drained_while_it_levelled_comes_back_whole_and_redo_and_undo_again()
    {
        using var kiln = Start(out var f);
        Full(f, Basin);
        await Drain(kiln, f, 96301, BasinBox, Basin, 32);
        const string owner = "player:96301";
        var undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.True(Total(f) == BasinUnits, $"error undo put back {Total(f) / 256.0} of {BasinUnits / 256.0} cells: {undo.Reason}");
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal(BasinUnits / 256.0, undo.WaterRestored);
        Assert.Equal(0, undo.WaterMissing);
        var redo = (await kiln.Run(() => Build.Redo(owner)))!;
        Assert.True(Total(f) == 0, $"error redo left {Total(f) / 256.0} cells: {redo.Reason}");
        Assert.True(redo.Complete, redo.Reason);
        undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal(BasinUnits, Total(f));
    }

    // The mirror image: a big fill runs out of the columns poured first into those it has not reached yet, so each
    // column's record holds less or more than is in it when the undo comes to it.
    [Fact]
    public async Task A_fill_that_ran_into_later_columns_is_undone_whole_and_redo_and_undo_again()
    {
        using var kiln = Start(out var f);
        f.Waiting = () => Level(f, Basin);
        var filled = await kiln.Run(() => Water.Fill(BasinBox, new() { Actor = new(96310), ColumnsPerStep = 32 }));
        Assert.True(filled.Ok, filled.Reason);
        Level(f, Basin);
        var poured = Total(f);
        const string owner = "player:96310";
        var undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.True(Total(f) == 0, $"error undo left {Total(f) / 256.0} of {poured / 256.0} cells: {undo.Reason}");
        Assert.True(undo.Complete, undo.Reason);
        var redo = (await kiln.Run(() => Build.Redo(owner)))!;
        Assert.True(redo.Complete, redo.Reason);
        // a leftover under a cell is not worth a walk over the columns, and the result says how much it is
        Assert.InRange(Total(f), poured - 255, poured);
        Assert.Equal((poured - Total(f)) / 256.0, redo.WaterMissing);
        undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.True(undo.Complete, undo.Reason); Assert.Equal(0, Total(f));
    }

    [Fact]
    public async Task Water_let_in_since_the_drain_is_never_topped_up_above_the_old_surface()
    {
        using var kiln = Start(out var f);
        Full(f, Basin);
        await Drain(kiln, f, 96302, BasinBox, Basin, 32);
        foreach (var (x, z) in Basin) f.Wet[new(x, Floor, z)] = 100;
        var outside = Total(f);
        var above = false;
        f.WaterWriting = () => above |= f.Wet.Any(w => w.Key.Y >= Floor + 2 && w.Value > 0);
        var undo = (await kiln.Run(() => Build.Undo("player:96302")))!;
        Assert.False(above, "error undo poured water above the old surface");
        Assert.DoesNotContain(f.Wet, w => w.Key.Y >= Floor + 2 && w.Value > 0);
        Assert.Equal(BasinUnits, Total(f));
        Assert.Equal((BasinUnits - outside) / 256.0, undo.WaterRestored);
        Assert.Equal(outside / 256.0, undo.WaterMissing);
        Assert.False(undo.Complete); Assert.Contains("water", undo.Reason);
    }

    [Fact]
    public async Task What_a_rule_refused_is_not_poured_elsewhere()
    {
        using var kiln = Start(out var f);
        var row = Enumerable.Range(64, 5).Select(x => (X: x, Z: 64)).ToArray();
        Full(f, row);
        await Drain(kiln, f, 96303, new(64, Floor, 64, 5, 2, 1), row, 1);
        // the last column may no longer be written: with their side cells, that keeps the last two columns as they are
        f.DenyBox = b => b.Contains(new CellPos(68, b.Y, 64)) ? "a protected zone" : "";
        var entry = (JournalEntry)typeof(Build).Assembly.GetType("Kiln.Journal")!.GetMethod("Last")!.Invoke(null, ["player:96303", false])!;
        var allowed = entry.Water.Where(p => p.Box.X <= 66).Sum(p => -p.Credits.Sum(c => (long)c));
        var undo = (await kiln.Run(() => Build.Undo("player:96303")))!;
        Assert.Equal(Math.Min(allowed, 3 * 512), Total(f));
        Assert.All(new[] { 67, 68 }, x => Assert.Equal(0, Held(f, (x, 64))));
        Assert.False(undo.Complete); Assert.Contains("protected zone", undo.Reason);
    }

    [Fact]
    public async Task A_pour_stopped_midway_goes_on_in_the_next_run_and_pours_nothing_twice()
    {
        using var kiln = Start(out var f);
        Full(f, Basin);
        await Drain(kiln, f, 96304, BasinBox, Basin, 32);
        using var cancel = new CancellationTokenSource();
        var ticks = 0;
        // 512 cells take 4 ticks, looking at 256 columns 2 more: the seventh tick is in the pour
        f.Waiting = () => { Level(f, Basin); if (++ticks == 7) cancel.Cancel(); };
        var options = new BuildHistoryOptions { CancellationToken = cancel.Token };
        var undo = (await kiln.Run(() => Build.UndoWith("player:96304", null, options)))!;
        Assert.Equal(BuildRefusal.Canceled, undo.Refusal);
        Assert.InRange(Total(f), 1, BasinUnits - 1);
        f.Waiting = () => Level(f, Basin);
        undo = (await kiln.Run(() => Build.Undo("player:96304")))!;
        Assert.Equal(BasinUnits, Total(f)); Assert.True(undo.Complete, undo.Reason);
        var redo = (await kiln.Run(() => Build.Redo("player:96304")))!;
        Assert.True(redo.Complete, redo.Reason); Assert.Equal(0, Total(f));
    }
}
