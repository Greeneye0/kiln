// SPDX-License-Identifier: MIT
// An undo or redo that stops partway (water that does not load, the mod unloading while it waits) keeps what it did with
// the entry: the next one goes on from there and nothing is put back twice (Kiln 1.0).
using System.Runtime.CompilerServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

public sealed partial class WaterTests
{
    private static readonly WorldPosition Beside = new(40.25, 52.25, 40.25);

    private static int Wet(Fake f) => f.Wet.Values.Sum(x => (int)x);

    // Water that does not answer for the bottom cell: a removal draws the top cell (surface first) and then stalls.
    private static string? BottomStalls(CellBox b) => b.SizeY == 1 && b.Contains(Box.Min) ? "FrameBudget" : null;

    [Fact]
    public async Task A_stopped_redo_puts_a_prop_back_once()
    {
        using var kiln = Start(out var f);
        const string owner = "player:95142";
        var options = new BuildOptions { Actor = new(95142) };
        var tx = kiln.Run(() => Build.BeginTransaction(options));
        kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), Beside, options: tx.Options));
        await kiln.Run(() => Water.Fill(Box, new() { Actor = new(95142), Transaction = tx }));
        kiln.Run(() => tx.Commit());
        var full = Wet(f);
        await kiln.Run(() => Build.Undo(owner));
        f.SampleRefusal = _ => "FrameBudget";  // the redo puts the prop back and then waits for the water
        await Assert.ThrowsAsync<BuildException>(() => kiln.Run(() => Build.Redo(owner, TimeSpan.Zero)));
        var put = FakeBuildTable.LastPlaced;
        f.SampleRefusal = null;

        var redo = await kiln.Run(() => Build.Redo(owner));
        Assert.Equal(put, FakeBuildTable.LastPlaced);
        Assert.True(redo!.Complete, redo.Reason);
        Assert.Equal(1, redo.PropsRestored);
        Assert.Equal(full, Wet(f));
        var back = await kiln.Run(() => Build.Undo(owner));
        Assert.True(back!.Complete, back.Reason);
        Assert.Equal(1, back.PropsRemoved);
        Assert.Equal(0, Wet(f));
    }

    [Fact]
    public async Task A_stopped_undo_of_a_removed_chest_gives_it_back_once_and_redoes_the_whole_edit()
    {
        using var kiln = Start(out var f);
        const string owner = "player:95143";
        var items = new FakeJournalItems();
        var template = Guid.NewGuid();
        items.ContainerTemplates.Add(template);
        JournalItems.IO = items;
        var chest = kiln.Run(() => Build.PlaceProp(template, Beside, options: new BuildOptions { Journal = false }));
        items.Of(chest);
        items.Put(chest, 0, new ItemId(0x1001), 20);
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(95143) }));
        Assert.True(kiln.Run(() => Build.RemoveProp(chest, tx.Options)));
        await kiln.Run(() => Water.Fill(Box, new() { Actor = new(95143), Transaction = tx }));
        kiln.Run(() => tx.Commit());
        var full = Wet(f);
        f.SampleRefusal = BottomStalls;
        await Assert.ThrowsAsync<BuildException>(() => kiln.Run(() => Build.Undo(owner, TimeSpan.Zero)));
        f.SampleRefusal = null;

        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Equal(1, undo.PropsRestored);
        var back = FakeBuildTable.LastPlaced;
        Assert.Equal(20, items.Of(back).Slots[0].Count);
        var redo = await kiln.Run(() => Build.Redo(owner));
        Assert.True(redo!.Complete, redo.Reason);
        Assert.Null(kiln.Run(() => Build.Prop(back)));
        Assert.Equal(full, Wet(f));
    }

    [Fact]
    public void A_mod_that_unloads_while_its_undo_waits_for_water_is_not_kept_by_history()
    {
        using var kiln = Start(out var f);
        var context = UndoAndUnload(kiln, f);
        f.SampleRefusal = null;
        BuildLateCallTests.AssertCollected(context);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]  // the mod's handle and its tasks stay in this frame
    private static WeakReference UndoAndUnload(KilnHarness kiln, Fake f)
    {
        var mod = kiln.Load<TerrainFixture>(new ModManifest("stopped-unload-collected"));
        kiln.Step(2);
        var fill = kiln.As(mod, () => Water.Fill(Box));
        kiln.StepUntil(() => fill.IsCompleted, 20);
        f.SampleRefusal = BottomStalls;
        f.WaitTask = new TaskCompletionSource().Task;
        var undo = kiln.As(mod, () => Build.Undo());
        Assert.False(undo.IsCompleted);
        f.WaitTask = null;  // the wait that never ends holds the run's continuation, and the run is the mod's
        var context = new WeakReference(mod.Context);
        kiln.Unload(mod);
        return context;
    }

    [Fact]
    public async Task An_undo_whose_mod_unloads_while_it_waits_is_finished_by_the_next_and_redone_whole()
    {
        using var kiln = Start(out var f);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("stopped-unload"));
        kiln.Step(2);
        await kiln.As(mod, () => Water.Fill(Box));
        var full = Wet(f);
        f.SampleRefusal = BottomStalls;
        f.WaitTask = new TaskCompletionSource().Task;  // the mod's scheduler drops the wait with the mod
        var undo = kiln.As(mod, () => Build.Undo());
        Assert.False(undo.IsCompleted);
        kiln.Unload(mod, checkCollected: false);
        f.SampleRefusal = null;
        f.WaitTask = null;

        var next = await kiln.Run(() => Build.Undo("stopped-unload"));
        Assert.True(next!.Complete, next.Reason);
        Assert.Equal(0, Wet(f));
        var redo = await kiln.Run(() => Build.Redo("stopped-unload"));
        Assert.True(redo!.Complete, redo.Reason);
        Assert.Equal(full, Wet(f));
    }

    // Its water takes several ticks, and the mod's own scheduler is gone by then.
    [Fact]
    public async Task An_undo_asked_from_OnUnload_finishes_its_water_too()
    {
        using var kiln = Start(out var f);
        var mod = kiln.Load<LateBuildFixture>(new ModManifest("water-cleanup"));
        kiln.Step(2);
        Assert.True((await kiln.As(mod, () => Water.Fill(BasinBox, new() { ColumnsPerStep = 256 }))).Ok);
        Assert.Equal(BasinUnits, Total(f));
        AppContext.SetData(LateBuildFixture.Cleanup, (Action)(() => _ = Build.Undo()));
        try { kiln.Unload(mod, checkCollected: false); }
        finally { AppContext.SetData(LateBuildFixture.Cleanup, null); }
        kiln.StepUntil(() => Total(f) == 0, 20);
        kiln.Step(2);
        Assert.Empty(Build.History("water-cleanup"));
    }
}
