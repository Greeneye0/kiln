// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 1.0: for some ticks after the cells under it were cut the game's add takes nothing, so a redo that has cut cells
// waits before it adds water, and asks again.
public sealed partial class WaterTests
{
    // "Replace into Water": soil cut out and water poured where it was, in one step of history, then undone.
    private static async Task CutFillAndUndo(KilnHarness kiln, Fake f, uint actor, CellBox box)
    {
        var n = (int)box.Count;
        kiln.Run(() => Build.Write(box, Enumerable.Repeat(Voxel.Of(2), n).ToArray(), new() { Journal = false }));
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(actor), Label = "pool" }));
        kiln.Run(() => Build.Write(box, Enumerable.Repeat(Voxel.Air, n).ToArray(), tx.Options));
        var fill = await kiln.Run(() => Water.Fill(box, new() { Actor = new(actor), Transaction = tx }));
        Assert.True(fill.Ok, fill.Reason);
        kiln.Run(() => tx.Commit());
        var undo = (await kiln.Run(() => Build.Undo($"player:{actor}")))!;
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal(0, Total(f));
        f.Calls.Clear();
    }

    private static readonly CellBox Pool = new(64, Floor, 64, 2, 1, 2);

    [Fact]
    public async Task A_redo_that_cut_cells_waits_before_it_adds_water()
    {
        using var kiln = Start(out var f);
        await CutFillAndUndo(kiln, f, 96305, Pool);
        // the game's add takes nothing until a few ticks after the cut (measured on 33.26: 4 to 6)
        var tick = 0;
        f.TakesNothing = () => tick < 6;
        var redo = kiln.Run(() => Build.Redo("player:96305"));
        var first = f.Calls.Contains("water add") ? 0 : -1;
        while (!redo.IsCompleted && tick < 100)
        {
            tick++; kiln.Step();
            if (first < 0 && f.Calls.Contains("water add")) first = tick;
        }
        var result = (await redo)!;
        Assert.True(result.Complete, result.Reason);
        Assert.Equal(4, result.WaterRestored); Assert.Equal(1024, Total(f));
        Assert.InRange(first, 7, 10);  // about 8 ticks
    }

    [Fact]
    public async Task An_add_that_takes_nothing_on_cut_cells_is_asked_again()
    {
        using var kiln = Start(out var f);
        await CutFillAndUndo(kiln, f, 96306, Pool);
        var tick = 0;
        f.TakesNothing = () => tick < 12;  // longer than the wait after the cut
        var redo = kiln.Run(() => Build.Redo("player:96306"));
        while (!redo.IsCompleted && tick < 100) { tick++; kiln.Step(); }
        var result = (await redo)!;
        Assert.True(result.Complete, result.Reason);
        Assert.Equal(4, result.WaterRestored); Assert.Equal(1024, Total(f));
    }

    [Fact]
    public async Task Asking_again_ends_and_the_water_counts_as_missing()
    {
        using var kiln = Start(out var f);
        await CutFillAndUndo(kiln, f, 96307, Pool);
        f.TakesNothing = () => true;
        var redo = kiln.Run(() => Build.Redo("player:96307"));
        var ticks = kiln.StepUntil(() => redo.IsCompleted, 60);
        var result = (await redo)!;
        Assert.False(result.Complete);
        Assert.Equal((0.0, 4.0), (result.WaterRestored, result.WaterMissing));
        Assert.InRange(f.Calls.Count(c => c == "water add"), 5, 44);  // asked again, but not for ever
        Assert.InRange(ticks, 9, 45);
    }

    [Fact]
    public async Task A_redo_with_no_cut_or_no_water_does_not_wait()
    {
        using var kiln = Start(out var f);
        await kiln.Run(() => Water.Fill(Pool, new() { Actor = new(96308) }));
        Assert.True((await kiln.Run(() => Build.Undo("player:96308")))!.Complete);
        var redo = kiln.Run(() => Build.Redo("player:96308"));
        Assert.True(redo.IsCompleted, "error a redo that cut nothing waited");
        Assert.Equal(1024, Total(f));
        var soil = Pool with { Y = Floor + 4 };
        kiln.Run(() => Build.Write(soil, Enumerable.Repeat(Voxel.Of(2), 4).ToArray(), new() { Journal = false }));
        kiln.Run(() => Build.Write(soil, Enumerable.Repeat(Voxel.Air, 4).ToArray(), new() { Actor = new(96309) }));
        Assert.True((await kiln.Run(() => Build.Undo("player:96309")))!.Complete);
        redo = kiln.Run(() => Build.Redo("player:96309"));
        Assert.True(redo.IsCompleted, "error a redo with no water waited");
        Assert.True((await redo)!.Complete);
    }
}
