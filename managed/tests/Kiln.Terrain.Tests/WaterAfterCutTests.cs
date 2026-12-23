// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 1.0: for some ticks after a cell is cut the game's water does not see it, so an add there takes nothing. Water.Fill
// and Water.Pour wait those out after a cut of Kiln's, and ask again when the game takes nothing into room that is there.
public sealed partial class WaterTests
{
    // Four cells of stone just under the fake's ground: cutting them leaves a pit of four cells of water.
    private static readonly CellBox Pit = new(64, FakeBuildTable.GroundY - 1, 64, 2, 1, 2);
    private const int Blind = 6;  // the game's add takes nothing for this long after a cut (measured on 33.26: 4 to 6)

    // Ticks pass while the water waits, and the game is blind to a cut for a while.
    private static KilnHarness Cutting(out Fake f)
    {
        var kiln = Start(out f);
        f.Ticking = true; f.Blind = Blind;
        var clock = kiln;
        FakeBuildTable.Now = () => clock.CurrentStep;
        return kiln;
    }

    private static T Finish<T>(KilnHarness kiln, Task<T> task)
    {
        kiln.StepUntil(() => task.IsCompleted, 300);
        return task.Result;
    }

    private static Voxel[] Cells(CellBox box, Voxel v) => Enumerable.Repeat(v, (int)box.Count).ToArray();

    private static void Cut(KilnHarness kiln, CellBox box, bool journal = true) =>
        kiln.Run(() => Build.Write(box, Cells(box, Voxel.Air), new() { Actor = new(97001), Journal = journal }));

    private static Task<WaterResult> StartFill(KilnHarness kiln, CellBox box, TimeSpan? timeout = null) =>
        kiln.Run(() => Water.Fill(box, new() { Actor = new(97001), LoadTimeout = timeout ?? TimeSpan.FromSeconds(20) }));

    // The middle of a cell, in world metres (half-metre cells).
    private static WorldPosition Middle(CellPos c) => new(c.X * .5 + .25, c.Y * .5 + .25, c.Z * .5 + .25);

    // One pour into one cell, its whole box read in one tick, so that the reading itself takes no time.
    private static Task<WaterResult> StartPour(KilnHarness kiln, double cells = 1) =>
        kiln.Run(() => Water.Pour(Middle(Pit.Min), cells, .25, new() { Actor = new(97002), ColumnsPerStep = 1000 }));

    private static int Adds(Fake f) => f.Calls.Count(c => c == "water add");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_fill_right_after_a_cut_waits_and_fills(bool journaledCut)
    {
        using var kiln = Cutting(out var f);
        Cut(kiln, Pit, journaledCut);
        var cutAt = kiln.CurrentStep;
        var r = Finish(kiln, StartFill(kiln, Pit));
        Assert.True(r.Ok, r.Reason); Assert.Equal(4, r.CellsAdded); Assert.Equal(1024, Total(f));
        Assert.Equal(4, Adds(f));  // no add was asked while the game could not take it
        Assert.InRange(f.AddedAt[0] - cutAt, 8UL, 10UL);
    }

    [Fact]
    public void A_pour_right_after_a_cut_waits_and_pours()
    {
        using var kiln = Cutting(out var f);
        Cut(kiln, Pit);
        var cutAt = kiln.CurrentStep;
        var r = Finish(kiln, StartPour(kiln));
        Assert.True(r.Ok, r.Reason); Assert.Equal(1, r.CellsAdded); Assert.Equal(1, Adds(f));
        Assert.InRange(f.AddedAt[0] - cutAt, 8UL, 10UL);
    }

    [Fact]
    public void A_pour_that_reads_its_columns_for_that_long_does_not_wait_on_top()
    {
        using var kiln = Cutting(out var f);
        Cut(kiln, Pit);
        var cutAt = kiln.CurrentStep;
        // a column a tick (the default): sixteen columns
        var r = Finish(kiln, kiln.Run(() => Water.Pour(Middle(Pit.Min), 1, .25, new() { Actor = new(97002) })));
        Assert.True(r.Ok, r.Reason); Assert.Equal(1, r.CellsAdded);
        Assert.InRange(f.AddedAt[0] - cutAt, 8UL, 16UL);
    }

    [Fact]
    public void A_fill_after_a_cut_is_planned_from_the_water_there_when_the_wait_ends()
    {
        using var kiln = Cutting(out var f);
        Cut(kiln, Pit);
        var fill = StartFill(kiln, Pit);
        kiln.Step(3);
        f.Wet[Pit.Min] = 256;  // water ran into one cell of the pit
        var r = Finish(kiln, fill);
        Assert.True(r.Ok, r.Reason); Assert.Equal(3, r.CellsAdded); Assert.Equal(1024, Total(f));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_zone_that_appears_while_the_water_waits_refuses_it(bool pour)
    {
        using var kiln = Cutting(out var f);
        Cut(kiln, Pit);
        var task = pour ? StartPour(kiln) : StartFill(kiln, Pit);
        kiln.Step(3);
        Assert.False(task.IsCompleted, "error the water did not wait");
        f.Denial = "a protected zone";
        var r = Finish(kiln, task);
        Assert.False(r.Ok); Assert.Equal("a protected zone", r.Reason); Assert.Equal(0, Adds(f)); Assert.Equal(0, Total(f));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_load_timeout_that_is_shorter_than_the_wait_refuses_the_water(bool pour)
    {
        using var kiln = Cutting(out var f);
        Cut(kiln, Pit);
        var r = Finish(kiln, pour
            ? kiln.Run(() => Water.Pour(Middle(Pit.Min), 1, .25, new() { LoadTimeout = TimeSpan.Zero, ColumnsPerStep = 1000 }))
            : StartFill(kiln, Pit, TimeSpan.Zero));
        Assert.False(r.Ok); Assert.Contains("cut", r.Reason); Assert.Contains("timed out", r.Reason); Assert.Equal(0, Adds(f));
    }

    [Fact]
    public void A_dig_and_a_broken_block_are_waited_for_as_a_write_is()
    {
        using (var kiln = Cutting(out var f))
        {
            var dig = kiln.Run(() => Build.Dig(BuildShape.Box(new(32.5, 49.75, 32.5), .5, .25, .5), new() { Actor = new(97003) }));
            Assert.Equal(4, Finish(kiln, dig).CellsChanged);
            var cutAt = kiln.CurrentStep;
            var r = Finish(kiln, StartFill(kiln, Pit));
            Assert.True(r.Ok, r.Reason); Assert.Equal(4, r.CellsAdded); Assert.InRange(f.AddedAt[0] - cutAt, 8UL, 10UL);
        }
        FakeBuildTable.BlockRows(true);
        try
        {
            using var kiln = Cutting(out var f);
            // the fake's break changes no cell: the pit is opened behind Kiln's back, then the break's own box is noted
            FakeBuildTable.Pickaxe(Pit);
            kiln.Step(20);
            var broken = kiln.Run(() => Build.BreakBox(Pit, new() { Build = new() { Journal = false } }));
            Assert.True(broken.Removed > 0);
            var cutAt = kiln.CurrentStep;
            var r = Finish(kiln, StartFill(kiln, Pit));
            Assert.True(r.Ok, r.Reason); Assert.InRange(f.AddedAt[0] - cutAt, 8UL, 10UL);
        }
        finally { FakeBuildTable.BlockRows(false); }
    }

    [Fact]
    public void Prepared_block_writes_that_cut_are_waited_for()
    {
        FakeBuildTable.Use();
        FakeBuildTable.PatchRows(true);
        try
        {
            using var kiln = new KilnHarness();
            kiln.Capabilities.Override("build.read", true);
            kiln.Capabilities.Override("build.write", true);
            kiln.Step(2);
            FakeBuildTable.Reset();
            var f = new Fake { Ticking = true, Blind = Blind };
            Water.Writes = f; Water.World = f;
            FakeBuildTable.Now = () => kiln.CurrentStep;
            kiln.Run(() =>
            {
                var set = new BuildPatchSet(Build.Grid!);
                for (var x = 0; x < 2; x++)
                for (var z = 0; z < 2; z++) set.Add(new(Pit.X + x, Pit.Y, Pit.Z + z), Voxel.Air);
                Build.ApplyPatches(set, 8, new() { Actor = new(97004) });
            });
            var cutAt = kiln.CurrentStep;
            var r = Finish(kiln, StartFill(kiln, Pit));
            Assert.True(r.Ok, r.Reason); Assert.Equal(4, r.CellsAdded); Assert.InRange(f.AddedAt[0] - cutAt, 8UL, 10UL);
        }
        finally { FakeBuildTable.PatchRows(false); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_a_cut_Kiln_did_not_see_the_game_is_asked_again(bool pour)
    {
        using var kiln = Cutting(out var f);
        FakeBuildTable.Pickaxe(Pit);
        var r = Finish(kiln, pour ? StartPour(kiln) : StartFill(kiln, Pit));
        Assert.True(r.Ok, r.Reason); Assert.Equal(pour ? 1 : 4, r.CellsAdded);
        Assert.Equal(pour ? 256 : 1024, Total(f));
        Assert.InRange(Adds(f), 2, 16);
        if (pour)
        {
            // one patch, one credit: the history takes back what was poured, once
            var undo = Finish(kiln, kiln.Run(() => Build.Undo("player:97002")));
            Assert.True(undo!.Complete, undo.Reason); Assert.Equal(1, undo.WaterRestored); Assert.Equal(0, Total(f));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Water_the_game_never_takes_is_not_ok_and_the_asking_ends(bool pour)
    {
        using var kiln = Cutting(out var f);
        var wide = Pit with { SizeX = 3, SizeZ = 2 };
        FakeBuildTable.Pickaxe(wide);
        kiln.Step(20);
        f.TakesNothing = () => true;
        var r = Finish(kiln, pour ? StartPour(kiln) : StartFill(kiln, wide));
        Assert.False(r.Ok); Assert.Contains("took no water", r.Reason);
        Assert.Equal(0, r.CellsAdded); Assert.Equal(0, r.JournalId);
        Assert.Equal(pour ? 1 : 6, r.ColumnsRefused);
        // 8 more asks an add, 32 in one call: six columns, one add each and 32 asks
        Assert.Equal(pour ? 9 : 38, Adds(f));
    }

    [Fact]
    public void What_was_poured_before_the_game_stopped_taking_stays_counted()
    {
        using var kiln = Cutting(out var f);
        FakeBuildTable.Pickaxe(Pit);
        kiln.Step(20);
        var asked = 0;
        f.TakesNothing = () => ++asked > 1;
        var r = Finish(kiln, StartFill(kiln, Pit));
        Assert.False(r.Ok); Assert.Contains("took no water", r.Reason);
        Assert.Equal(1, r.CellsAdded); Assert.Equal(4, r.Columns); Assert.Equal(3, r.ColumnsRefused); Assert.True(r.JournalId > 0);
    }

    // Already as before this change: a column with no room, or already full, is Ok and waits for no one.
    [Fact]
    public void A_column_with_no_room_or_already_full_is_ok()
    {
        using var kiln = Cutting(out var f);
        var rock = Pit with { Y = Pit.Y - 3 };
        var r = Finish(kiln, StartFill(kiln, rock));
        Assert.True(r.Ok, r.Reason); Assert.Equal(0, Adds(f));
        FakeBuildTable.Pickaxe(Pit);
        kiln.Step(20);
        var one = Pit with { SizeX = 1, SizeZ = 1 };
        f.Wet[one.Min] = 256;
        r = Finish(kiln, StartFill(kiln, one));
        Assert.True(r.Ok, r.Reason); Assert.Equal(0, Adds(f));
        f.Wet[one.Min] = 248;  // a full cell as a sample reads it: the game takes nothing more
        f.TakesNothing = () => true;
        r = Finish(kiln, StartFill(kiln, one));
        Assert.True(r.Ok, r.Reason); Assert.Equal(1, Adds(f));
        // a pour into solid rock, which the game takes nothing of
        r = Finish(kiln, kiln.Run(() => Water.Pour(Middle(rock.Min), 1, .25, new() { ColumnsPerStep = 1000 })));
        Assert.True(r.Ok, r.Reason); Assert.Equal(2, Adds(f));
    }

    // Already as before this change: only a cut where the write reaches is waited for.
    [Fact]
    public void Water_away_from_a_cut_does_not_wait()
    {
        using var kiln = Cutting(out var f);
        Cut(kiln, Pit);
        var far = Pit with { X = Pit.X + 20, Y = FakeBuildTable.GroundY };
        var fill = StartFill(kiln, far with { SizeX = 1, SizeZ = 1 });
        Assert.True(fill.IsCompleted, "error a fill away from the cut waited");
        Assert.True(fill.Result.Ok, fill.Result.Reason);
        var pour = kiln.Run(() => Water.Pour(Middle(far.Min), 1, .25, new() { ColumnsPerStep = 1000 }));
        Assert.True(pour.IsCompleted, "error a pour away from the cut waited");
        // nothing opened: cells filled in, and air written over air
        kiln.Run(() =>
        {
            Build.Write(far with { Y = far.Y + 10 }, Cells(far, Voxel.Of(2)), new() { Actor = new(97001) });
            Build.Write(far with { Y = far.Y + 20 }, Cells(far, Voxel.Air), new() { Actor = new(97001) });
        });
        foreach (var (y, tall) in new[] { (far.Y + 10, 2), (far.Y + 20, 1) })
        {
            fill = StartFill(kiln, far with { Y = y, SizeX = 1, SizeY = tall, SizeZ = 1 });
            Assert.True(fill.IsCompleted, "error a fill beside a write that cut nothing waited");
        }
    }

    [Fact]
    public void Cuts_of_a_world_that_ended_are_forgotten()
    {
        using (var before = Cutting(out _)) Cut(before, Pit);
        using var kiln = Cutting(out _);
        // the new world's ground there is whole; the box reaches down to where the last world's cut was
        var fill = StartFill(kiln, Pit with { SizeX = 1, SizeY = 2, SizeZ = 1 });
        Assert.True(fill.IsCompleted, "error a cut of the last world was waited for");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_base_that_appears_while_the_water_waits_refuses_it(bool pour)
    {
        using var kiln = Cutting(out var f);
        var real = new BuildWaterWorld();
        f.CheckWith = real.Check;
        Cut(kiln, Pit);
        var task = pour ? StartPour(kiln) : StartFill(kiln, Pit);
        kiln.Step(3);
        Assert.False(task.IsCompleted, "error the water did not wait");
        FakeBuildTable.WaterBases = [new(new(777), Middle(Pit.Min), new(4, 4, 4), false)];
        var r = Finish(kiln, task);
        Assert.False(r.Ok); Assert.Contains("base", r.Reason); Assert.Equal(0, Adds(f)); Assert.Equal(0, Total(f));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_transaction_that_ends_while_the_water_waits_stops_it(bool pour)
    {
        using var kiln = Cutting(out var f);
        var opts = new BuildOptions { Actor = new(97005) };
        var job = kiln.Run(() => Build.StartJob(new CellBox(32, FakeBuildTable.GroundY, 32, 1, 1, 1), (_, v) => v, opts));
        kiln.Run(() => { job.Hold(); Build.Write(Pit, Cells(Pit, Voxel.Air), job.Options); });
        var task = kiln.Run(() => pour
            ? Water.Pour(Middle(Pit.Min), 1, .25, new() { Actor = opts.Actor, Transaction = job.Options.Transaction, ColumnsPerStep = 1000 })
            : Water.Fill(Pit, new() { Actor = opts.Actor, Transaction = job.Options.Transaction }));
        kiln.Step(3);
        Assert.False(task.IsCompleted, "error the water did not wait");
        kiln.Run(job.Cancel);
        kiln.StepUntil(() => task.IsCompleted, 30);
        Assert.True(task.IsFaulted); Assert.IsType<InvalidOperationException>(task.Exception!.InnerException);
        Assert.Equal(0, Adds(f)); Assert.Equal(0, Total(f));
        kiln.StepUntil(() => job.Completed.IsCompleted, 30);
        Assert.True(job.Completed.Result.RollbackComplete, job.Completed.Result.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_spent_read_budget_after_the_wait_waits_for_the_next_step(bool pour)
    {
        using var kiln = Cutting(out var f);
        Cut(kiln, Pit);
        var cutAt = kiln.CurrentStep;
        var task = pour ? StartPour(kiln) : StartFill(kiln, Pit);
        kiln.Step(3);
        Assert.False(task.IsCompleted, "error the water did not wait");
        f.SampleRefusal = _ => "FrameBudget";
        kiln.Step(10);
        Assert.False(task.IsCompleted, "error the water did not wait for the read budget");
        Assert.Equal(0, Adds(f)); Assert.Equal(0, Total(f));
        f.SampleRefusal = null;
        var r = Finish(kiln, task);
        Assert.True(r.Ok, r.Reason); Assert.Equal(pour ? 1 : 4, r.CellsAdded); Assert.True(f.AddedAt[0] >= cutAt + 13);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_session_that_ends_while_the_water_waits_refuses_it(bool pour, bool newSession)
    {
        using var kiln = Cutting(out var f);
        Cut(kiln, Pit);
        var task = pour ? StartPour(kiln) : StartFill(kiln, Pit);
        kiln.Step(3);
        Assert.False(task.IsCompleted, "error the water did not wait");
        var saved = Lifecycle.Phase;
        try
        {
            kiln.Run(() =>
            {
                if (newSession) { Lifecycle.Phase = ServerPhase.Booting; Lifecycle.Phase = ServerPhase.Running; }
                else Lifecycle.Phase = ServerPhase.Stopping;
            });
            var r = Finish(kiln, task);
            Assert.False(r.Ok); Assert.Contains("server stopped", r.Reason); Assert.Equal(0, Adds(f)); Assert.Equal(0, Total(f));
        }
        finally { Lifecycle.Phase = saved; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_mod_that_unloads_while_the_water_waits_refuses_it(bool pour)
    {
        using var kiln = Cutting(out var f);
        var mod = kiln.Load<TerrainFixture>(new ModManifest(pour ? "water-cut-unload-pour" : "water-cut-unload-fill"));
        kiln.Step(2);
        Cut(kiln, Pit);
        var task = kiln.As(mod, () => pour
            ? Water.Pour(Middle(Pit.Min), 1, .25, new() { ColumnsPerStep = 1000 })
            : Water.Fill(Pit));
        kiln.Step(3);
        Assert.False(task.IsCompleted, "error the water did not wait");
        kiln.Unload(mod, checkCollected: false);
        var r = Finish(kiln, task);
        Assert.False(r.Ok); Assert.Contains("unloaded", r.Reason); Assert.Equal(0, Adds(f)); Assert.Equal(0, Total(f));
        kiln.Step(2);
        Assert.Equal(ModState.Unloaded, mod.State);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void An_unawaited_fill_or_pour_waiting_on_a_cut_refuses_an_immediate_commit(bool pour, bool unseenCut)
    {
        using var kiln = Cutting(out var f);
        var one = Pit with { SizeX = 1, SizeZ = 1 };
        var actor = new EntityId((uint)(97010 + (pour ? 2 : 0) + (unseenCut ? 1 : 0)));
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = actor, Label = "basin" }));
        if (unseenCut) FakeBuildTable.Pickaxe(one);
        else kiln.Run(() => Build.Write(one, Cells(one, Voxel.Air), tx.Options));
        var task = kiln.Run(() => pour
            ? Water.Pour(Middle(one.Min), 1, .25, new() { Actor = actor, Transaction = tx, ColumnsPerStep = 1000 })
            : Water.Fill(one, new() { Actor = actor, Transaction = tx }));
        Assert.False(task.IsCompleted, "error the water did not wait");
        kiln.Run(() => Assert.Throws<InvalidOperationException>(() => tx.Commit()));
        kiln.Run(() => Assert.Throws<InvalidOperationException>(() => tx.Dispose()));
        var r = Finish(kiln, task);
        Assert.True(r.Ok, r.Reason); Assert.Equal(1, r.CellsAdded); Assert.Equal(256, Total(f));
        var id = kiln.Run(() => tx.Commit());
        Assert.True(id > 0); Assert.Equal(id, tx.JournalId);
        // another edit made after Commit sits above it in history, and UndoEntry(id) reaches the right one
        var other = Pit with { X = Pit.X + 6, SizeX = 1, SizeZ = 1 };
        var id2 = kiln.Run(() => Build.Write(other, Cells(other, Voxel.Air), new() { Actor = actor, Label = "second" }));
        Assert.True(id2.Changed);
        var history = Build.History($"player:{actor.Value}");
        Assert.Equal(2, history.Count);
        Assert.Equal("second", history[0].Label);
        Assert.Equal("basin", history[1].Label);
        var undo = Finish(kiln, kiln.Run(() => Build.UndoEntry(id)));
        Assert.True(undo!.Complete, undo.Reason); Assert.Equal(1, undo.WaterRestored); Assert.Equal(0, Total(f));
        if (!unseenCut) Assert.Equal(Voxel.Of(1), FakeBuildTable.Get(one.Min));
    }

    [Fact]
    public void A_mod_unload_with_an_open_transaction_commits_the_earlier_cells()
    {
        using var kiln = Cutting(out var f);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("water-cut-tx-unload"));
        kiln.Step(2);
        var one = Pit with { SizeX = 1, SizeZ = 1 };
        var actor = new EntityId(97016);
        var tx = kiln.As(mod, () => Build.BeginTransaction(new() { Actor = actor, Label = "half" }));
        kiln.As(mod, () => Build.Write(one, Cells(one, Voxel.Air), tx.Options));
        var task = kiln.As(mod, () => Water.Fill(one, new() { Actor = actor, Transaction = tx }));
        Assert.False(task.IsCompleted);
        kiln.Unload(mod, checkCollected: false);
        var r = Finish(kiln, task);
        Assert.False(r.Ok); Assert.Contains("unloaded", r.Reason);
        Assert.True(tx.JournalId > 0);
        Assert.Single(Build.History($"player:{actor.Value}"));
        var undo = Finish(kiln, kiln.Run(() => Build.Undo($"player:{actor.Value}")));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Equal(Voxel.Of(1), FakeBuildTable.Get(one.Min));
        Assert.Equal(0, Total(f));
    }

    [Fact]
    public void An_unawaited_fill_with_more_columns_than_one_step_still_refuses_an_immediate_commit()
    {
        using var kiln = Cutting(out _);
        var actor = new EntityId(97015);
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = actor }));
        kiln.Run(() => Build.Write(Pit, Cells(Pit, Voxel.Air), tx.Options));
        var task = kiln.Run(() => Water.Fill(Pit, new() { Actor = actor, Transaction = tx }));
        kiln.Run(() => Assert.Throws<InvalidOperationException>(() => tx.Commit()));
        var r = Finish(kiln, task);
        Assert.True(r.Ok, r.Reason);
        kiln.Run(() => tx.Commit());
        Assert.Single(Build.History($"player:{actor.Value}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_asynchronous_tick_source_still_resumes_on_the_tick_thread(bool withMod)
    {
        using var kiln = Cutting(out var f);
        ModHandle? mod = withMod ? kiln.Load<TerrainFixture>(new ModManifest("water-async-tick")) : null;
        if (mod is not null) kiln.Step(2);
        var offTick = 0;
        f.CheckWith = (_, _) => { if (!Game.IsTickThread) Interlocked.Increment(ref offTick); return ""; };
        f.WaterWriting = () => { if (!Game.IsTickThread) Interlocked.Increment(ref offTick); };
        f.NextTickWith = () =>
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Build.NextServiceTick().GetAwaiter().UnsafeOnCompleted(() => tcs.TrySetResult());
            return tcs.Task;
        };
        using var sub = kiln.Run(() => Events.On<BuildEditEvent>(_ => { if (!Game.IsTickThread) Interlocked.Increment(ref offTick); }));
        Cut(kiln, Pit with { SizeX = 1, SizeZ = 1 });
        var task = mod is not null
            ? kiln.As(mod, () => Water.Fill(Pit with { SizeX = 1, SizeZ = 1 }))
            : StartFill(kiln, Pit with { SizeX = 1, SizeZ = 1 });
        kiln.StepUntil(() => task.IsCompleted, 300, TimeSpan.FromMilliseconds(2));
        var r = task.Result;
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(1, r.CellsAdded);
        Assert.Equal(0, Volatile.Read(ref offTick));
    }

    [Fact]
    public void An_asynchronous_tick_completing_during_mod_unload_never_resumes_off_the_tick_thread()
    {
        using var kiln = Cutting(out var f);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("water-async-unload"));
        kiln.Step(2);
        var offTick = 0;
        using var sub = kiln.Run(() => Events.On<BuildEditEvent>(_ => { if (!Game.IsTickThread) Interlocked.Increment(ref offTick); }));
        var due = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.WaitTask = due.Task;
        // runs before Water.Run's own UnloadStarting delegate: mod.Unloading is already true while the water wait is still armed
        mod.Context.UnloadStarting += () =>
        {
            var fired = new ManualResetEventSlim();
            Task.Run(() => { due.TrySetResult(); Thread.Sleep(25); fired.Set(); });
            fired.Wait(TimeSpan.FromSeconds(2));
            return null;
        };
        Cut(kiln, Pit with { SizeX = 1, SizeZ = 1 });
        var task = kiln.As(mod, () => Water.Fill(Pit with { SizeX = 1, SizeZ = 1 }));
        Assert.False(task.IsCompleted);
        kiln.Unload(mod, checkCollected: false);
        var r = Finish(kiln, task);
        Assert.False(r.Ok); Assert.Contains("unloaded", r.Reason);
        Assert.Equal(0, Volatile.Read(ref offTick));
    }

    [Fact]
    public void A_fill_from_a_mods_task_resumes_in_the_tasks_tick_context()
    {
        using var kiln = Cutting(out var f);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("water-cut-task"));
        kiln.Step(2);
        var one = Pit with { SizeX = 1, SizeZ = 1 };
        var two = Pit with { X = Pit.X + 1, SizeX = 1, SizeZ = 1 };
        var three = Pit with { X = Pit.X + 2, SizeX = 1, SizeZ = 1 };
        Cut(kiln, one);
        var real = new BuildWaterWorld();
        f.CheckWith = real.Check;
        FakeBuildTable.WaterBases = [new(new(777), Middle(Pit.Min), new(4, 4, 4), false)];
        SynchronizationContext? startSync = null, afterSync = null, afterSecondSync = null;
        var offTickChecks = 0; var wrongSyncChecks = 0; var checkCount = 0;
        bool afterTick = false, afterSecondTick = false;
        WaterResult? first = null, second = null, third = null;
        var task = kiln.As(mod, () => mod.Context.Tasks.Run("fill", async ctx =>
        {
            await ctx.ToTick();
            startSync = SynchronizationContext.Current;
            var opts = new WaterOptions
            {
                Flags = BuildFlags.InBases,
                BasePermission = _ =>
                {
                    checkCount++;
                    if (!Game.IsTickThread) offTickChecks++;
                    if (!ReferenceEquals(SynchronizationContext.Current, startSync)) wrongSyncChecks++;
                    return true;
                },
            };
            first = await Water.Fill(one, opts);
            afterTick = Game.IsTickThread;
            afterSync = SynchronizationContext.Current;
            Build.Write(two, Cells(two, Voxel.Air), new() { Flags = BuildFlags.InBases });
            second = await Water.Fill(two, opts);
            afterSecondTick = Game.IsTickThread;
            afterSecondSync = SynchronizationContext.Current;
            // Even when the caller explicitly opts out with ConfigureAwait(false), Water.Fill itself still runs
            // every check, write and event on the tick thread in the task's tick context without faulting.
            Build.Write(three, Cells(three, Voxel.Air), new() { Flags = BuildFlags.InBases });
            third = await Water.Fill(three, opts).ConfigureAwait(false);
        }));
        kiln.Tasks.Settle();
        Assert.Equal(KilnTaskState.Completed, task.State);
        Assert.NotNull(startSync);
        Assert.NotSame(mod.Context.Scheduler.SynchronizationContext, startSync);
        Assert.True(first!.Ok, first.Reason); Assert.Equal(1, first.CellsAdded);
        Assert.True(second!.Ok, second.Reason); Assert.Equal(1, second.CellsAdded);
        Assert.True(third!.Ok, third.Reason); Assert.Equal(1, third.CellsAdded);
        Assert.True(checkCount >= 3); Assert.Equal(0, offTickChecks); Assert.Equal(0, wrongSyncChecks);
        Assert.True(afterTick); Assert.Same(startSync, afterSync);
        Assert.True(afterSecondTick); Assert.Same(startSync, afterSecondSync);
    }

    [Fact]
    public void A_mod_call_without_a_synchronization_context_still_resumes_on_the_tick_thread()
    {
        using var kiln = Cutting(out var f);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("water-cut-no-sync"));
        kiln.Step(2);
        var offTick = 0;
        f.CheckWith = (_, _) => { if (!Game.IsTickThread) Interlocked.Increment(ref offTick); return ""; };
        f.WaterWriting = () => { if (!Game.IsTickThread) Interlocked.Increment(ref offTick); };
        f.NextTickWith = () =>
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Build.NextServiceTick().GetAwaiter().UnsafeOnCompleted(() => tcs.TrySetResult());
            return tcs.Task;
        };
        using var sub = kiln.Run(() => Events.On<BuildEditEvent>(_ => { if (!Game.IsTickThread) Interlocked.Increment(ref offTick); }));
        Cut(kiln, Pit with { SizeX = 1, SizeZ = 1 });
        var task = kiln.As(mod, () =>
        {
            var saved = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try { return Water.Fill(Pit with { SizeX = 1, SizeZ = 1 }); }
            finally { SynchronizationContext.SetSynchronizationContext(saved); }
        });
        kiln.StepUntil(() => task.IsCompleted, 300, TimeSpan.FromMilliseconds(2));
        var r = task.Result;
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(1, r.CellsAdded);
        Assert.Equal(0, Volatile.Read(ref offTick));
    }

    [Fact]
    public void A_long_fill_does_not_grow_an_unload_wait_list()
    {
        using var kiln = Cutting(out _);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("water-long-fill"));
        kiln.Step(2);
        var wide = new CellBox(64, FakeBuildTable.GroundY, 64, 150, 1, 1);
        var task = kiln.As(mod, () => Water.Fill(wide, new() { ColumnsPerStep = 1, Journal = false }));
        kiln.Step(100);
        Assert.False(task.IsCompleted);
        var retained = 0;
        var field = typeof(ModContext).GetField("UnloadStarting", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var del = (Delegate)field.GetValue(mod.Context)!;
        var contField = typeof(Task).GetField("m_continuationObject", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        foreach (var d in del.GetInvocationList())
        {
            if (d.Target is null) continue;
            foreach (var fInfo in d.Target.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
            {
                if (fInfo.GetValue(d.Target) is TaskCompletionSource tcs && contField.GetValue(tcs.Task) is System.Collections.ICollection c)
                    retained = Math.Max(retained, c.Count);
            }
        }
        Assert.True(retained < 10, $"error unload wake retained {retained} continuations across 100 waits");
        kiln.Unload(mod, checkCollected: false);
        var r = Finish(kiln, task);
        Assert.False(r.Ok); Assert.Contains("unloaded", r.Reason);
    }

    [Fact]
    public void RecentCuts_does_not_allocate_after_warmup_and_resets_with_the_tick_generation()
    {
        using var kiln = Cutting(out _);
        // warm up all 8 tick slots with disjoint boxes
        for (var t = 0; t < RecentCuts.Ticks; t++)
        {
            kiln.Step();
            kiln.Run(() =>
            {
                for (var i = 0; i < 4; i++) RecentCuts.Note(new CellBox(1000 + t * 100 + i * 10, 50, 1000, 1, 1, 1));
                _ = RecentCuts.ReadyAt(new CellBox(0, 0, 0, 1, 1, 1));
                _ = RecentCuts.ReadyAt(new CellBox(1000 + t * 100, 50, 1000, 1, 1, 1));
            });
        }
        kiln.Step();
        var alloc = kiln.Run(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var target = new CellBox(2000, 50, 2000, 2, 2, 2);
            var far = new CellBox(5000, 50, 5000, 1, 1, 1);
            for (var i = 0; i < 50; i++) RecentCuts.Note(target);
            for (var i = 0; i < 200; i++)
            {
                _ = RecentCuts.ReadyAt(far);
                _ = RecentCuts.ReadyAt(target);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        });
        Assert.Equal(0, alloc);
    }

    [Fact]
    public void A_pour_whose_column_fills_during_a_chunk_wait_stays_ok()
    {
        using var kiln = Cutting(out var f);
        // a 1-cell cavity under stone so the column cannot stack upward once full
        var cave = new CellBox(64, FakeBuildTable.GroundY - 3, 64, 1, 1, 1);
        FakeBuildTable.Pickaxe(cave);
        kiln.Step(20);
        f.UnloadedWrites = 1;
        f.Waiting = () => { f.Wet[cave.Min] = 256; f.TakesNothing = () => true; };
        var r = Finish(kiln, kiln.Run(() => Water.Pour(Middle(cave.Min), 1, .25, new() { Actor = new(97020), ColumnsPerStep = 1000 })));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(0, r.CellsAdded);
        Assert.Equal(2, Adds(f));  // 1 ChunkNotLoaded + 1 Ok/0 into the now-full cell, no false unseen-cut retry
    }

    [Fact]
    public void A_dry_run_cut_is_not_waited_for()
    {
        using var kiln = Cutting(out _);
        var one = Pit with { SizeX = 1, SizeZ = 1 };
        var reach = one with { SizeY = 2 };
        kiln.Run(() => Build.Write(one, Cells(one, Voxel.Air), new() { Flags = BuildFlags.DryRun }));
        var fill = StartFill(kiln, reach);
        Assert.True(fill.IsCompleted, "error a dry-run write made water wait");
        var dig = kiln.Run(() => Build.Dig(BuildShape.Box(new(32.5, 49.75, 32.5), .5, .25, .5), new() { Flags = BuildFlags.DryRun }));
        Finish(kiln, dig);
        fill = StartFill(kiln, reach);
        Assert.True(fill.IsCompleted, "error a dry-run dig made water wait");
        FakeBuildTable.BlockRows(true);
        try
        {
            kiln.Run(() => Build.BreakBox(one, new() { Build = new() { Flags = BuildFlags.DryRun, Journal = false } }));
            fill = StartFill(kiln, reach);
            Assert.True(fill.IsCompleted, "error a dry-run BreakBox made water wait");
        }
        finally { FakeBuildTable.BlockRows(false); }
    }

    [Fact]
    public void An_undo_that_cuts_ground_is_waited_for()
    {
        using var kiln = Cutting(out var f);
        var above = new CellBox(64, FakeBuildTable.GroundY, 64, 1, 1, 1);
        kiln.Run(() => Build.Write(above, [Voxel.Of(2)], new() { Actor = new(97021) }));
        var undo = Finish(kiln, kiln.Run(() => Build.Undo("player:97021")));
        Assert.True(undo!.Complete, undo.Reason);
        var cutAt = kiln.CurrentStep;
        var r = Finish(kiln, StartFill(kiln, above));
        Assert.True(r.Ok, r.Reason); Assert.Equal(1, r.CellsAdded);
        Assert.InRange(f.AddedAt[0] - cutAt, 8UL, 10UL);
    }

    [Fact]
    public void A_replace_that_opens_unpainted_building_blocks_is_waited_for()
    {
        using var kiln = Cutting(out var f);
        var above = new CellBox(64, FakeBuildTable.GroundY, 64, 1, 1, 1);
        // unpainted building block: material 143, fill 0 (not Open)
        kiln.Run(() => Build.Write(above, [Voxel.Of(143, 0)], new() { Actor = new(97022), Journal = false }));
        var rep = kiln.Run(() => Build.Replace(BuildShape.Box(Middle(above.Min), .25, .25, .25), 143, 155,
            new() { Actor = new(97022), Journal = false }));
        Assert.True(Finish(kiln, rep).Changed);
        var cutAt = kiln.CurrentStep;
        var r = Finish(kiln, StartFill(kiln, above));
        Assert.True(r.Ok, r.Reason); Assert.Equal(1, r.CellsAdded);
        Assert.InRange(f.AddedAt[0] - cutAt, 8UL, 10UL);
    }
}
