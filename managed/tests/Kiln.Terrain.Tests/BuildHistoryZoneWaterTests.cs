// SPDX-License-Identifier: MIT
// The water parts of BuildHistoryZoneTests (on WaterTests' fake water).
using Kiln;
using Xunit;

namespace TerrainTests;

public sealed partial class WaterTests
{
    [Fact]
    public async Task A_zone_beside_a_water_column_refuses_its_undo_before_the_first_write()
    {
        using var kiln = Start(out var f);
        using var zones = new TestZones();
        const string owner = "player:95250";
        var prop = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), Beside, options: new BuildOptions { Journal = false }));
        kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(new() { Actor = new(95250) });
            Build.Write(new CellBox(96, 104, 64, 1, 1, 1), [Voxel.Of(2)], tx.Options);
            Assert.True(Build.RemoveProp(prop, tx.Options));
            var fill = Water.Fill(Box, new() { Actor = new(95250), Transaction = tx });
            Assert.True(fill.IsCompletedSuccessfully && fill.Result.Ok, fill.Exception?.ToString());
        });
        var full = Wet(f);
        var calls = f.Calls.Count;
        var placed = FakeBuildTable.LastPlaced;
        // one column beside the water column (x 32.5..33): the removal's half-cell radius reaches it
        zones.Add(11, new(32.6, 52.1, 32.1), new(32.9, 52.4, 32.4), GameplayActions.Terraform);
        FakeBuildTable.ResetCounts();
        var options = new BuildHistoryOptions { Actor = new(95250), RespectZones = true };

        var undo = (await kiln.Run(() => Build.UndoWith(owner, null, options)))!;

        Assert.Equal((BuildRefusal.Zone, 11u), (undo.Refusal, undo.Zone));
        Assert.Equal(new CellBox(Box.X - 1, Box.Y, Box.Z - 1, 3, Box.SizeY, 3), undo.RefusedAt);
        Assert.Equal((0.0, 0L, 0), (undo.WaterRestored, undo.CellsRestored, undo.PropsRestored));
        Assert.Equal(full, Wet(f));
        Assert.Equal(calls, f.Calls.Count);
        Assert.Equal(0, FakeBuildTable.Commits);
        Assert.Equal(placed, FakeBuildTable.LastPlaced);
        Assert.Single(Build.History(owner));
        Assert.Empty(Build.RedoHistory(owner));

        zones.Clear();
        var again = (await kiln.Run(() => Build.UndoWith(owner, null, options)))!;
        Assert.True(again.Complete, again.Reason);
        Assert.Equal(0, Wet(f));
        Assert.Contains(zones.Asked, q => q.Actions == (GameplayActions.Build | GameplayActions.Terraform)
            && Math.Abs(q.Low.X - 31.51) < 1e-9 && Math.Abs(q.High.X - 32.99) < 1e-9);  // the forward edit's question
    }

    [Fact]
    public async Task A_zone_that_appears_between_water_steps_stops_the_run_and_the_next_one_finishes_it()
    {
        using var kiln = Start(out var f);
        using var zones = new TestZones();
        const string owner = "player:95251";
        await kiln.Run(() => Water.Fill(Box, new() { Actor = new(95251) }));
        var full = Wet(f);
        f.WaterWriting = () => { zones.Add(12, new(0, 0, 0), new(100, 100, 100)); f.WaterWriting = null; };
        var options = new BuildHistoryOptions { Actor = new(95251), RespectZones = true };
        var stopped = (await kiln.Run(() => Build.UndoWith(owner, null, options)))!;
        Assert.Equal((BuildRefusal.Zone, 12u), (stopped.Refusal, stopped.Zone));
        Assert.True(Wet(f) > 0 && Wet(f) < full);
        Assert.Single(Build.History(owner));
        zones.Clear();
        var next = (await kiln.Run(() => Build.UndoWith(owner, null, options)))!;
        Assert.True(next.Complete, next.Reason);
        Assert.Equal(0, Wet(f));
        var redo = (await kiln.Run(() => Build.Redo(owner)))!;
        Assert.True(redo.Complete, redo.Reason);
        Assert.Equal(full, Wet(f));
    }

    [Fact]
    public async Task Out_of_memory_right_after_a_water_write_keeps_the_record()
    {
        using var kiln = Start(out var f);
        const string owner = "player:95252";
        await kiln.Run(() => Water.Fill(Box, new() { Actor = new(95252) }));
        var full = Wet(f);
        f.AfterRemove = () => { f.AfterRemove = null; throw new OutOfMemoryException("injected"); };
        await Assert.ThrowsAsync<OutOfMemoryException>(() => kiln.Run(() => Build.Undo(owner)));
        Assert.True(Wet(f) < full);
        await kiln.Run(() => Build.Undo(owner));
        Assert.Equal(0, Wet(f));
        var redo = (await kiln.Run(() => Build.Redo(owner)))!;
        Assert.True(redo.Complete, redo.Reason);
        Assert.Equal(full, Wet(f));  // both parts
    }

    [Fact]
    public async Task A_water_entry_covers_the_column_it_changed_and_so_does_what_its_undo_wrote()
    {
        using var kiln = Start(out _);
        const string owner = "player:95253";
        await kiln.Run(() => Water.Fill(Box, new() { Actor = new(95253) }));
        Assert.Equal([Box], Build.History(owner)[0].Boxes);
        var undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal([Box], Build.RedoHistory(owner)[0].Boxes);
    }
}
