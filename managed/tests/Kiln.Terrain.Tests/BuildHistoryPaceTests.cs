// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 0.2.0-dev.32.18 undo and redo go at the job pace: at most BuildJobSettings.CellsPerTick cells a tick, in whole
// engine blocks. An entry that fits finishes in the call as before. Undos and redos queue in call order and never
// interleave; cells changed between steps are kept.
[Collection(nameof(BuildGuardTests))]
public sealed class BuildHistoryPaceTests
{
    private static readonly CellBox Big = new(64, 104, 64, 16, 16, 32);  // 8192 cells, 2 x 2 x 4 blocks

    private static KilnHarness Start(int cellsPerTick)
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = cellsPerTick, MinimumTicksPerSecond = 0 }));
        return kiln;
    }

    private static void Reset(KilnHarness kiln) => kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));

    private static BuildOptions As(uint actor) => new() { Actor = new EntityId(actor) };

    private static void Fill(KilnHarness kiln, CellBox box, byte material, uint actor) =>
        kiln.Run(() => Build.Write(box, Enumerable.Repeat(Voxel.Of(material), (int)box.Count).ToArray(), As(actor)));

    private static int Count(KilnHarness kiln, CellBox box, Voxel v) => kiln.Run(() => Build.Read(box)).Count(x => x == v);

    [Fact]
    public void A_large_undo_goes_at_the_job_pace_over_several_ticks_in_whole_blocks()
    {
        using var kiln = Start(cellsPerTick: 2048);
        Fill(kiln, Big, 3, 95001);
        FakeBuildTable.ResetCounts();
        var undo = kiln.Run(() => Build.Undo("player:95001"));
        Assert.False(undo.IsCompleted);
        Assert.Equal(2048, Count(kiln, Big, Voxel.Air));  // the first slice went in the call
        var ticks = kiln.StepUntil(() => undo.IsCompleted, 20);
        Assert.Equal(3, ticks);
        Assert.True(undo.IsCompletedSuccessfully, undo.Exception?.ToString());
        Assert.Equal(8192, undo.Result!.CellsRestored);
        Assert.True(undo.Result.Complete, undo.Result.Reason);
        Assert.All(FakeBuildTable.WriteBoxes, w => Assert.True(w.Count <= 2048 && w.Count % 512 == 0, $"undo write {w}"));
        Assert.Equal(16, FakeBuildTable.BlockCommits);  // each block once
        Assert.Equal(8192, Count(kiln, Big, Voxel.Air));
        Assert.Single(Build.RedoHistory("player:95001"));
        Reset(kiln);
    }

    [Fact]
    public void An_entry_that_fits_the_budget_still_finishes_in_the_call()
    {
        using var kiln = Start(cellsPerTick: 2048);
        Fill(kiln, Big with { SizeZ = 8 }, 3, 95002);
        var undo = kiln.Run(() => Build.Undo("player:95002"));
        Assert.True(undo.IsCompletedSuccessfully, undo.Exception?.ToString());
        Assert.Equal(2048, undo.Result!.CellsRestored);
        Reset(kiln);
    }

    [Fact]
    public void Undos_queue_in_call_order_and_never_interleave_on_overlapping_entries()
    {
        using var kiln = Start(cellsPerTick: 2048);
        var a = Big; var b = Big with { X = Big.X + 8 };  // b overlaps a's upper half in x
        Fill(kiln, a, 3, 95003);
        Fill(kiln, b, 4, 95004);
        var (ub, ua) = kiln.Run(() => (Build.Undo("player:95004"), Build.Undo("player:95003")));
        Assert.False(ub.IsCompleted); Assert.False(ua.IsCompleted);
        var aOnly = new CellPos(64, 104, 64);  // a's cell outside b
        var interleaved = false;
        kiln.StepUntil(() =>
        {
            // a's undo starts only after b's has finished
            if (!ub.IsCompleted && FakeBuildTable.Get(aOnly) != Voxel.Of(3)) interleaved = true;
            if (ua.IsCompleted && !ub.IsCompleted) interleaved = true;
            return ua.IsCompleted;
        }, 40);
        Assert.False(interleaved, "a's undo ran before b's finished");
        Assert.True(ub.Result!.Complete, ub.Result.Reason);
        // in order, b's overlap went back to a's 3 and then a's undo took it to air: nothing was left alone
        Assert.True(ua.Result!.Complete, ua.Result.Reason);
        Assert.Equal(0, ua.Result.CellsKept);
        Assert.Equal(8192, Count(kiln, a, Voxel.Air));
        Assert.Equal(8192, Count(kiln, b, Voxel.Air));
        Reset(kiln);
    }

    [Fact]
    public void Two_undos_of_one_owner_take_its_two_newest_entries_one_after_the_other()
    {
        using var kiln = Start(cellsPerTick: 2048);
        Fill(kiln, Big, 3, 95005);
        var older = Build.History("player:95005")[0].Id;
        Fill(kiln, Big with { X = 128 }, 5, 95005);
        var newer = Build.History("player:95005")[0].Id;
        var (first, second) = kiln.Run(() => (Build.Undo("player:95005"), Build.Undo("player:95005")));
        kiln.StepUntil(() => first.IsCompleted && second.IsCompleted, 40);
        Assert.Equal(newer, first.Result!.Id);
        Assert.Equal(older, second.Result!.Id);
        Assert.Empty(Build.History("player:95005"));
        Assert.Equal(2, Build.RedoHistory("player:95005").Count);
        Reset(kiln);
    }

    [Fact]
    public void A_cell_changed_between_steps_is_kept_and_the_rest_is_still_restored()
    {
        using var kiln = Start(cellsPerTick: 2048);
        Fill(kiln, Big, 3, 95006);
        var undo = kiln.Run(() => Build.Undo("player:95006"));
        var restored = new CellPos(64, 104, 64);  // in the first slice, already back to air
        var pending = new CellPos(70, 110, 90);   // in a later slice
        kiln.Run(() =>
        {
            Build.Write(new CellBox(restored.X, restored.Y, restored.Z, 1, 1, 1), [Voxel.Of(7)], new BuildOptions { Journal = false });
            Build.Write(new CellBox(pending.X, pending.Y, pending.Z, 1, 1, 1), [Voxel.Of(8)], new BuildOptions { Journal = false });
        });
        kiln.StepUntil(() => undo.IsCompleted, 20);
        var r = undo.Result!;
        Assert.Equal(1, r.CellsKept);         // only the cell the undo had not reached yet
        Assert.Equal(8191, r.CellsRestored);
        Assert.False(r.Complete);
        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(restored));  // a restored cell is never written again
        Assert.Equal(Voxel.Of(8), FakeBuildTable.Get(pending));
        Assert.Equal(8190, Count(kiln, Big, Voxel.Air));
        Reset(kiln);
    }

    [Fact]
    public void A_cell_changed_after_a_paced_undo_restored_it_is_kept_by_the_redo_where_the_entrys_writes_overlapped()
    {
        using var kiln = Start(cellsPerTick: 512);  // one block a tick
        const string owner = "player:95013";
        var a = new CellBox(64, 104, 64, 16, 8, 8);  // x 64..80: two blocks
        var b = new CellBox(76, 104, 64, 12, 8, 8);  // x 76..88: overlaps a inside a's second block
        kiln.Run(() =>
        {
            var t = Build.BeginTransaction(As(95013));
            Build.Write(a, Enumerable.Repeat(Voxel.Of(3), (int)a.Count).ToArray(), t.Options);
            Build.Write(b, Enumerable.Repeat(Voxel.Of(4), (int)b.Count).ToArray(), t.Options);
            t.Commit(); t.Dispose();
        });
        var c = new CellPos(77, 104, 64);  // in the overlap: b's write is its change, a's is a no-op there
        // b's patch goes first: its clipped block x 76..80 in the call, then x 80..88; then a's x 64..72 and x 72..80
        var undo = kiln.Run(() => Build.Undo(owner));
        Assert.False(undo.IsCompleted);
        Assert.Equal(Voxel.Air, FakeBuildTable.Get(c));  // restored by the first slice
        kiln.Run(() => Build.Write(new CellBox(c.X, c.Y, c.Z, 1, 1, 1), [Voxel.Of(7)], new BuildOptions { Journal = false }));
        kiln.StepUntil(() => undo.IsCompleted, 20);
        Assert.True(undo.Result!.Complete, undo.Result.Reason);
        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(c));  // a's slice over x 72..80 wrote around it, not over it
        Assert.Single(Build.RedoHistory(owner));
        var redo = kiln.Run(() => Build.Redo(owner));
        kiln.StepUntil(() => redo.IsCompleted, 20);
        // the later 7 wins: had a's slice been composed with b's in the undo's record, it would say c went 4 -> 7, and the
        // redo would write 4 over the 7
        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(c));
        Assert.Equal(1, redo.Result!.CellsKept);
        Assert.False(redo.Result.Complete);
        Assert.Equal((int)b.Count - 1, Count(kiln, b, Voxel.Of(4)));
        Assert.Equal(12 * 8 * 8, Count(kiln, a, Voxel.Of(3)));  // a's x 64..76
        Reset(kiln);
    }

    [Fact]
    public void An_owners_own_edit_during_a_paced_undo_drops_that_undos_redo()
    {
        using var kiln = Start(cellsPerTick: 2048);
        Fill(kiln, Big, 3, 95007);
        var undo = kiln.Run(() => Build.Undo("player:95007"));
        kiln.Run(() => Build.Write(new CellBox(200, 104, 200, 1, 1, 1), [Voxel.Of(9)], As(95007)));
        kiln.StepUntil(() => undo.IsCompleted, 20);
        Assert.True(undo.Result!.Complete, undo.Result.Reason);
        Assert.Empty(Build.RedoHistory("player:95007"));
        Assert.Single(Build.History("player:95007"));
        Reset(kiln);
    }

    [Fact]
    public void A_redo_after_a_paced_undo_is_paced_too_and_puts_back_what_the_undo_restored()
    {
        using var kiln = Start(cellsPerTick: 2048);
        Fill(kiln, Big, 3, 95008);
        var undo = kiln.Run(() => Build.Undo("player:95008"));
        kiln.StepUntil(() => undo.IsCompleted, 20);
        FakeBuildTable.ResetCounts();
        var redo = kiln.Run(() => Build.Redo("player:95008"));
        Assert.False(redo.IsCompleted);
        kiln.StepUntil(() => redo.IsCompleted, 20);
        Assert.True(redo.Result!.Complete, redo.Result.Reason);
        Assert.Equal(8192, redo.Result.CellsRestored);
        Assert.Equal(16, FakeBuildTable.BlockCommits);
        Assert.Equal(8192, Count(kiln, Big, Voxel.Of(3)));
        Assert.Single(Build.History("player:95008"));
        Reset(kiln);
    }

    [Fact]
    public void A_paced_undo_posts_its_edit_event_once_after_the_last_step_and_no_editing_event()
    {
        using var kiln = Start(cellsPerTick: 2048);
        Fill(kiln, Big, 3, 95009);
        var edits = new List<BuildEditEvent>();
        var editing = new List<BuildEditingEvent>();
        using var a = kiln.Run(() => Events.On<BuildEditEvent>(edits.Add));
        using var b = kiln.Run(() => Events.On<BuildEditingEvent>(editing.Add));
        var undo = kiln.Run(() => Build.Undo("player:95009"));
        Assert.False(undo.IsCompleted);
        kiln.StepUntil(() =>
        {
            if (!undo.IsCompleted) Assert.Empty(edits);
            return undo.IsCompleted;
        }, 20);
        var e = Assert.Single(edits);
        Assert.Equal(BuildEditKind.Undo, e.Kind);
        Assert.Equal("kiln", e.Origin);
        Assert.Empty(editing);
        Reset(kiln);
    }

    [Fact]
    public void A_server_stop_during_a_paced_undo_faults_it()
    {
        using var kiln = Start(cellsPerTick: 2048);
        Fill(kiln, Big, 3, 95010);
        var undo = kiln.Run(() => Build.Undo("player:95010"));
        kiln.Step();
        Assert.False(undo.IsCompleted);
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));
        kiln.Stop();
        Assert.True(undo.IsFaulted);
        Assert.Contains("server world ended", undo.Exception!.InnerException!.Message);
    }

    [Fact]
    public void A_mods_paced_undo_finishes_after_the_mod_unloads_and_the_queue_moves_on()
    {
        using var kiln = Start(cellsPerTick: 2048);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("build-pace-unload"));
        kiln.Step(2);
        kiln.As(mod, () => Build.Write(Big, Enumerable.Repeat(Voxel.Of(3), 8192).ToArray()));
        Fill(kiln, Big with { X = 128 }, 4, 95011);
        var undo = kiln.As(mod, () => Build.Undo());
        Assert.False(undo.IsCompleted);
        var next = kiln.Run(() => Build.Undo("player:95011"));
        kiln.Unload(mod, checkCollected: false);
        kiln.StepUntil(() => next.IsCompleted, 40);
        Assert.True(next.Result!.Complete, next.Result.Reason);
        Assert.Equal(8192, Count(kiln, Big, Voxel.Air));  // the unloaded mod's undo still finished
        Assert.Equal(8192, Count(kiln, Big with { X = 128 }, Voxel.Air));
        Reset(kiln);
    }

    [Fact]
    public void A_paced_undo_waits_for_tiles_that_stream_out_between_steps()
    {
        using var kiln = Start(cellsPerTick: 2048);
        Fill(kiln, Big, 3, 95012);
        var undo = kiln.Run(() => Build.Undo("player:95012"));
        FakeBuildTable.Loaded = false;
        kiln.Step(3);
        Assert.False(undo.IsCompleted);
        FakeBuildTable.Loaded = true;
        kiln.StepUntil(() => undo.IsCompleted, 20);
        Assert.True(undo.IsCompletedSuccessfully, undo.Exception?.ToString());
        Assert.True(undo.Result!.Complete, undo.Result.Reason);
        Assert.Equal(8192, Count(kiln, Big, Voxel.Air));
        Reset(kiln);
    }

    // A reversal that stops partway (here: tiles that stream out for longer than its wait) keeps what it did with the
    // entry: the next one goes on from there, and its redo puts back all of it (Kiln 1.0).
    [Fact]
    public async Task A_stopped_undo_is_finished_by_the_next_and_redone_whole()
    {
        using var kiln = Start(cellsPerTick: 2048);
        const string owner = "player:95140";
        Fill(kiln, Big, 3, 95140);
        var undo = kiln.Run(() => Build.Undo(owner, TimeSpan.Zero));
        FakeBuildTable.Loaded = false;
        kiln.StepUntil(() => undo.IsCompleted, 20);
        FakeBuildTable.Loaded = true;
        await Assert.ThrowsAsync<BuildException>(() => undo);
        Assert.Equal(2048, Count(kiln, Big, Voxel.Air));  // the first slice, put back before the stop

        var again = kiln.Run(() => Build.Undo(owner));
        kiln.StepUntil(() => again.IsCompleted, 20);
        Assert.Equal(8192, (await again)!.CellsRestored);
        var redo = kiln.Run(() => Build.Redo(owner));
        kiln.StepUntil(() => redo.IsCompleted, 20);
        Assert.Equal(8192, (await redo)!.CellsRestored);
        Assert.Equal(8192, Count(kiln, Big, Voxel.Of(3)));
        Reset(kiln);
    }

    [Fact]
    public async Task A_stopped_redo_that_an_edit_then_drops_keeps_the_undo_of_what_it_put_back()
    {
        using var kiln = Start(cellsPerTick: 2048);
        const string owner = "player:95141";
        Fill(kiln, Big, 3, 95141);
        var undo = kiln.Run(() => Build.Undo(owner));
        kiln.StepUntil(() => undo.IsCompleted, 20);
        var redo = kiln.Run(() => Build.Redo(owner, TimeSpan.Zero));
        FakeBuildTable.Loaded = false;
        kiln.StepUntil(() => redo.IsCompleted, 20);
        FakeBuildTable.Loaded = true;
        await Assert.ThrowsAsync<BuildException>(() => redo);
        Assert.Equal(2048, Count(kiln, Big, Voxel.Of(3)));

        Fill(kiln, Big with { X = 128, SizeZ = 8 }, 5, 95141);  // a new edit: nothing left to redo
        Assert.Empty(Build.RedoHistory(owner));
        for (var i = 0; i < 2; i++)
        {
            var back = kiln.Run(() => Build.Undo(owner));
            kiln.StepUntil(() => back.IsCompleted, 20);
        }
        Assert.Equal(8192, Count(kiln, Big, Voxel.Air));
        Reset(kiln);
    }

    // Since 0.2.0-dev.33.27 an undo or redo that still waits for its turn when its mod unloads never takes an edit the mod's
    // next load made. There it still ran, on the entries there were at the unload; since 1.0 only one asked from OnUnload (the
    // mod's cleanup) does, and any other answers null and changes nothing.

    private static readonly CellBox Own = new(96, 104, 64, 1, 1, 1);
    private static readonly CellBox Other = new(104, 104, 64, 1, 1, 1);
    private static readonly CellBox Later = new(100, 104, 64, 1, 1, 1);

    private static void Put(KilnHarness kiln, ModHandle mod, CellBox cell, byte material) =>
        kiln.As(mod, () => Build.Write(cell, [Voxel.Of(material)]));

    // A player's large undo that holds the queue for several ticks.
    private static Task<UndoResult?> Busy(KilnHarness kiln)
    {
        Fill(kiln, Big, 3, 95200);
        var busy = kiln.Run(() => Build.Undo("player:95200"));
        Assert.False(busy.IsCompleted);
        return busy;
    }

    private static void Drain(KilnHarness kiln, Task<UndoResult?> busy)
    {
        kiln.StepUntil(() => busy.IsCompleted, 40);
        kiln.Step(5);  // the waiting turns (their tasks' own continuations went to the unloaded mod's scheduler)
    }

    private static int Cells(KilnHarness kiln, CellBox cell, byte material) =>
        Count(kiln, cell, material == 0 ? Voxel.Air : Voxel.Of(material));

    [Theory]
    [InlineData(null)]
    [InlineData("*")]
    public void A_waiting_undo_of_an_unloaded_mod_leaves_the_next_loads_edit(string? owner)
    {
        using var kiln = Start(cellsPerTick: 2048);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("waiting-undo" + owner?.Length));
        kiln.Step(2);
        Put(kiln, mod, Own, 3);
        var busy = Busy(kiln);
        kiln.As(mod, () => Build.Undo(owner));

        var next = kiln.Reload(mod, checkCollected: false);
        Put(kiln, next, Later, 7);
        Drain(kiln, busy);

        Assert.Equal(1, Cells(kiln, Own, 3));  // the waiting undo did nothing
        Assert.Equal(1, Cells(kiln, Later, 7));
        Reset(kiln);
    }

    [Fact]
    public void Two_waiting_undos_of_an_unloaded_mod_change_nothing()
    {
        using var kiln = Start(cellsPerTick: 2048);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("waiting-undo-two"));
        kiln.Step(2);
        Put(kiln, mod, Own, 3);
        Put(kiln, mod, Other, 4);
        var busy = Busy(kiln);
        kiln.As(mod, () => Build.Undo());
        kiln.As(mod, () => Build.Undo());

        var next = kiln.Reload(mod, checkCollected: false);
        Put(kiln, next, Later, 7);
        Drain(kiln, busy);

        Assert.Equal(1, Cells(kiln, Own, 3));
        Assert.Equal(1, Cells(kiln, Other, 4));
        Assert.Equal(1, Cells(kiln, Later, 7));
        Reset(kiln);
    }

    [Fact]
    public void A_waiting_redo_of_an_unloaded_mod_leaves_what_it_undid_undone()
    {
        using var kiln = Start(cellsPerTick: 2048);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("waiting-redo"));
        kiln.Step(2);
        Put(kiln, mod, Own, 3);
        var undone = kiln.As(mod, () => Build.Undo());
        Assert.True(undone.IsCompleted);
        var busy = Busy(kiln);
        kiln.As(mod, () => Build.Redo());

        var next = kiln.Reload(mod, checkCollected: false);
        Drain(kiln, busy);

        Assert.Equal(1, Cells(kiln, Own, 0));
        Reset(kiln);
    }

    // The next load's edit reaches the redo list while the old redo still waits: a player's undo queued before it.
    [Theory]
    [InlineData("player:95201")]
    [InlineData("*")]
    public void A_waiting_redo_of_an_unloaded_mod_leaves_an_edit_made_after_it(string owner)
    {
        using var kiln = Start(cellsPerTick: 2048);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("waiting-redo-next" + owner.Length));
        kiln.Step(2);
        var busy = Busy(kiln);
        var player = kiln.Run(() => Build.Undo("player:95201"));
        kiln.As(mod, () => Build.Redo(owner));

        var next = kiln.Reload(mod, checkCollected: false);
        kiln.As(next, () => Build.Write(Later, [Voxel.Of(7)], As(95201)));
        Drain(kiln, busy);

        Assert.True(player.IsCompleted);
        Assert.Equal(1, Cells(kiln, Later, 0));  // the player's undo stands
        Reset(kiln);
    }

    [Fact]
    public void An_undo_asked_from_OnUnload_that_waits_takes_only_an_edit_there_was_then()
    {
        using var kiln = Start(cellsPerTick: 2048);
        var mod = kiln.Load<UnloadUndoFixture>(new ModManifest("waiting-cleanup"));
        kiln.Step(2);
        Put(kiln, mod, Own, 3);
        var busy = Busy(kiln);
        AppContext.SetData(UnloadUndoFixture.Cleanup, (Action)(() => _ = Build.Undo()));
        try
        {
            var next = kiln.Reload(mod, checkCollected: false);
            AppContext.SetData(UnloadUndoFixture.Cleanup, null);
            Put(kiln, next, Later, 7);
            Drain(kiln, busy);
        }
        finally { AppContext.SetData(UnloadUndoFixture.Cleanup, null); }

        Assert.Equal(1, Cells(kiln, Own, 0));
        Assert.Equal(1, Cells(kiln, Later, 7));
        Reset(kiln);
    }
}

// Its OnUnload runs what a test sets. (The harness loads the mod from a copy of this assembly: handed over by AppContext.)
public sealed class UnloadUndoFixture : Mod
{
    internal const string Cleanup = "unload-undo-fixture.unload";
    public override void OnUnload() => (AppContext.GetData(Cleanup) as Action)?.Invoke();
}
