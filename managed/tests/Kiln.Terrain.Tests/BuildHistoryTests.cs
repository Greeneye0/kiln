// SPDX-License-Identifier: MIT
extern alias kbuild;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildHistoryTests
{
    private static readonly CellBox Box = new(64, 104, 64, 2, 1, 1);
    private static BuildOptions Options(uint actor) => new() { Actor = new EntityId(actor) };

    [Fact]
    public async Task Undo_and_redo_follow_the_account_across_slots()
    {
        using var kiln = Start();
        const ulong steam = 76561190000000981;
        var ada = kiln.Players.Join("Ada", steam);
        kiln.Step();
        var options = Options(ada.Entity.Value);
        var owner = kiln.Run(() => Build.JournalOwner(options));
        kiln.Run(() => Build.Write(Box, [Voxel.Of(2), Voxel.Of(2)], options));
        Assert.Single(Build.History(owner));
        await kiln.Run(() => Build.Undo(owner));
        Assert.Single(Build.RedoHistory(owner));
        Assert.True(ada.Leave());
        kiln.Step();
        var bob = kiln.Players.Join("Bob", steam + 1);
        var back = kiln.Players.Join("Ada", steam);
        kiln.Step();
        Assert.Equal(ada.Entity, bob.Entity);
        Assert.NotEqual(ada.Entity, back.Entity);
        Assert.Empty(Build.RedoHistory(kiln.Run(() => Build.JournalOwner(options))));
        var again = kiln.Run(() => Build.JournalOwner(Options(back.Entity.Value)));
        Assert.Equal(owner, again);
        await kiln.Run(() => Build.Redo(again));
        Assert.Single(Build.History(again));
        Assert.Empty(Build.History(kiln.Run(() => Build.JournalOwner(options))));
    }

    [Fact]
    public async Task Numeric_player_filters_still_mean_the_current_occupant()
    {
        using var kiln = Start();
        var ada = kiln.Players.Join("Ada", 76561190000000991);
        kiln.Step();
        var slot = $"player:{ada.Entity.Value}";
        var options = Options(ada.Entity.Value);
        kiln.Run(() => Build.Write(Box, [Voxel.Of(2), Voxel.Of(2)], options));
        Assert.Single(Build.History(slot));
        await kiln.Run(() => Build.Undo(slot));
        Assert.Single(Build.RedoHistory(slot));
        Assert.True(ada.Leave());
        kiln.Step();
        var bob = kiln.Players.Join("Bob", 76561190000000992);
        kiln.Step();
        Assert.Equal(ada.Entity, bob.Entity);
        Assert.Empty(Build.RedoHistory(slot));
        Assert.Null(await kiln.Run(() => Build.Redo(slot)));
    }

    [Fact]
    public void An_owners_edits_do_not_evict_another_owners_history()
    {
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() =>
        {
            Build.Write(Box, [Voxel.Of(2), Voxel.Of(2)], Options(91001));
            for (var i = 0; i < 65; i++)
                Build.Write(Box, [Voxel.Of((byte)(3 + i)), Voxel.Of((byte)(3 + i))], Options(91002));
            Assert.Single(Build.History("player:91001"));
            Assert.Equal(64, Build.History("player:91002").Count);
        });
    }

    private static KilnHarness Start()
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness(); kiln.Step(2); FakeBuildTable.Reset();
        // The harness resets the budget. Keep the history trim that ConfigureJobs used to do here.
        kiln.Run(kbuild::Kiln.Journal.TrimServer);
        return kiln;
    }

    // Since 1.0: an undo that leaves cells says why, once however many slices met the same thing.
    [Theory]
    [InlineData(true, "some cells could not be written back: a protection zone denies the edit (zone 7)")]
    [InlineData(false, "some written cells read back differently")]
    public async Task An_undo_that_leaves_cells_says_why(bool refused, string reason)
    {
        using var kiln = Start();
        kiln.Run(() =>
        {
            using var t = Build.BeginTransaction(new BuildOptions { Actor = new EntityId(91050), Label = "two" });
            Build.Write(Box, [Voxel.Of(2), Voxel.Of(2)], t.Options);
            Build.Write(Box with { Y = Box.Y + 16 }, [Voxel.Of(2), Voxel.Of(2)], t.Options);
            t.Commit();
        });
        if (refused) { FakeBuildTable.CellRefusal = BuildNative.RZone; FakeBuildTable.CellRefusalZone = 7; }
        else FakeBuildTable.UnverifiedWrite = true;
        var undo = await kiln.Run(() => Build.Undo("player:91050"));
        Assert.False(undo!.Complete);
        Assert.Equal(reason, undo.Reason);
    }

    [Theory]
    [InlineData(8192)]
    [InlineData(2)]
    public async Task A_transaction_groups_overlapping_cells_and_props_and_replays_actual_changes_only(int previousBudget)
    {
        // BuildJobsTests and BuildJobGroupingTests leave their process-wide budget behind when their harness ends.
        using (var previous = Start())
            previous.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = previousBudget }));
        using var kiln = Start();
        Assert.Equal(new BuildJobSettings(), Build.JobSettings);
        const string owner = "player:91003";
        EntityId prop = default;
        var tx = kiln.Run(() =>
        {
            var t = Build.BeginTransaction(new BuildOptions { Actor = new EntityId(91003), Label = "group" });
            Build.Write(Box, [Voxel.Of(2), Voxel.Of(2)], t.Options);
            Build.Write(Box, [Voxel.Of(3), Voxel.Of(3)], t.Options);
            prop = Build.PlaceProp(Guid.NewGuid(), new WorldPosition(32, 52, 32), options: t.Options);
            Assert.Empty(Build.History(owner));
            t.Commit(); t.Dispose();
            return t;
        });
        Assert.Single(Build.History(owner));
        Assert.True(tx.JournalId > 0);
        kiln.Run(() => Build.Write(Box with { SizeX = 1 }, [Voxel.Of(2)], new BuildOptions { Journal = false }));
        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.Equal(1, undo!.CellsKept); // final value was 3, so a later 2 must NOT revert to air
        Assert.Null(kiln.Run(() => Build.Prop(prop)));
        Assert.Equal(new[] { Voxel.Of(2), Voxel.Air }, kiln.Run(() => Build.Read(Box)));
        Assert.Single(Build.RedoHistory(owner));
        var redo = await kiln.Run(() => Build.Redo(owner));
        Assert.Equal(1, redo!.CellsRestored);
        Assert.Equal(1, redo.PropsRestored);
        Assert.Equal(new[] { Voxel.Of(2), Voxel.Of(3) }, kiln.Run(() => Build.Read(Box)));
        Assert.Null(kiln.Run(() => Build.Prop(prop))); // recreation has a NEW identity
        await kiln.Run(() => Build.Undo(owner));
        Assert.Equal(new[] { Voxel.Of(2), Voxel.Air }, kiln.Run(() => Build.Read(Box)));
        kiln.Run(() => Assert.Throws<InvalidOperationException>(() => Build.Write(Box, [Voxel.Air, Voxel.Air], tx.Options)));
    }

    [Fact]
    public async Task Redo_preserves_later_cells_and_props_and_only_its_owner_clears_the_stack()
    {
        using var kiln = Start();
        var options = Options(91004);
        const string owner = "player:91004";
        kiln.Run(() => Build.Write(Box, [Voxel.Of(3), Voxel.Of(3)], options));
        await kiln.Run(() => Build.Undo(owner));
        kiln.Run(() => Build.Write(Box with { SizeX = 1 }, [Voxel.Of(9)], Options(91005)));
        var r = await kiln.Run(() => Build.Redo(owner));
        Assert.Equal(1, r!.CellsKept);
        Assert.Equal(new[] { Voxel.Of(9), Voxel.Of(3) }, kiln.Run(() => Build.Read(Box)));
        await kiln.Run(() => Build.Undo(owner));
        kiln.Run(() => Build.Write(Box with { SizeX = 1 }, [Voxel.Of(7)], new BuildOptions { Actor = options.Actor, Journal = false }));
        Assert.Empty(Build.RedoHistory(owner));

        var prop = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), new WorldPosition(32, 52, 32), options: options));
        FakeBuildTable.MoveProp(prop);
        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.False(undo!.Complete);
        Assert.NotNull(kiln.Run(() => Build.Prop(prop)));
    }

    [Fact]
    public void History_depth_bounds_entries_and_cells_per_owner_but_keeps_an_oversized_newest()
    {
        using var kiln = Start();
        const string owner = "player:91006";
        kiln.Run(() =>
        {
            Build.ConfigureHistory(new BuildHistoryDepth { Entries = 2, Cells = 4 }, owner);
            Assert.Equal(2, Build.HistoryDepth(owner).Entries);
            for (byte i = 1; i <= 3; i++) Build.Write(Box, [Voxel.Of(i), Voxel.Of(i)], Options(91006));
            Assert.Equal(2, Build.History(owner).Count);
            var newest = Build.History(owner)[0].Id;
            Build.ConfigureHistory(new BuildHistoryDepth { Entries = 10, Cells = 1 }, owner);
            Assert.Equal(newest, Assert.Single(Build.History(owner)).Id);
            Build.Write(Box, [Voxel.Of(8), Voxel.Of(8)], Options(91006));
            // As before 0.2.0-dev.32.16: the newest entry is never evicted by the cell bound (a big paste stays undoable).
            var first = Assert.Single(Build.History(owner)).Id;
            Build.Write(Box, [Voxel.Of(9), Voxel.Of(9)], Options(91006));
            Assert.True(Assert.Single(Build.History(owner)).Id > first); // the older one goes, the newest stays
            Build.ConfigureHistory(new BuildHistoryDepth { Entries = 0, Cells = 1 }, owner);
            Assert.Empty(Build.History(owner));
            Assert.Throws<ArgumentOutOfRangeException>(() => Build.ConfigureHistory(new BuildHistoryDepth { Entries = -1 }, owner));
            using var tx = Build.BeginTransaction(Options(91007));
            Assert.Throws<InvalidOperationException>(() => Build.Write(Box, [Voxel.Air, Voxel.Air], new BuildOptions { Transaction = tx }));
            Assert.Throws<ArgumentException>(() => Build.BeginTransaction(new BuildOptions { Journal = false }));
        });
    }

    [Fact]
    public async Task Undo_does_not_call_the_writer_when_every_cell_is_already_restored()
    {
        using var kiln = Start();
        kiln.Run(() => Build.Write(Box, [Voxel.Of(3), Voxel.Of(3)], Options(91008)));
        kiln.Run(() => Build.Write(Box, [Voxel.Air, Voxel.Air], new BuildOptions { Journal = false }));
        FakeBuildTable.FailWrites = true;
        var undo = await kiln.Run(() => Build.Undo("player:91008"));
        Assert.Equal(0, undo!.CellsRestored);
        Assert.True(undo.Complete);
    }

    [Fact]
    public async Task Redo_events_report_cell_only_changes_to_observers()
    {
        using var kiln = Start();
        kiln.Run(() => Build.Write(Box, [Voxel.Of(3), Voxel.Of(3)], Options(91009)));
        await kiln.Run(() => Build.Undo("player:91009"));
        var events = new List<BuildEditEvent>();
        var redo = kiln.Run(() =>
        {
            using var listener = Events.On<BuildEditEvent>(events.Add);
            return Build.Redo("player:91009");
        });
        await redo;
        var changed = Assert.Single(events);
        Assert.Equal(BuildEditKind.Redo, changed.Kind);
        Assert.True(changed.Changed);
    }

    [Fact]
    public void Undo_refusals_stay_on_the_returned_task_as_before()
    {
        using var kiln = Start();
        // off the tick thread: Undo/UndoEntry were async before 0.2.0-dev.32.16, so the refusal faulted the task
        var undo = Build.Undo("player:91010");
        var entry = Build.UndoEntry(12345);
        var redo = Build.Redo("player:91010");
        Assert.True(undo.IsFaulted);
        Assert.True(entry.IsFaulted);
        Assert.True(redo.IsFaulted);
    }

    [Fact]
    public async Task Undo_removes_a_placed_prop_whose_state_was_not_readable_at_placement()
    {
        using var kiln = Start();
        FakeBuildTable.HidePropInfo = true;
        var prop = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), new WorldPosition(32, 52, 32), options: Options(91011)));
        FakeBuildTable.HidePropInfo = false;
        var undo = await kiln.Run(() => Build.Undo("player:91011"));
        Assert.Equal(1, undo!.PropsRemoved);
        Assert.Null(kiln.Run(() => Build.Prop(prop)));
    }

    [Fact]
    public async Task Undo_puts_a_removed_prop_whose_scale_kiln_did_not_set_back_at_that_scale()
    {
        using var kiln = Start();
        kiln.Capabilities.Override("build.prop_scale", true);
        var prop = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), new WorldPosition(32, 52, 32), options: new BuildOptions { Journal = false }));
        FakeBuildTable.ScaleProp(prop, 2);  // not through Kiln
        Assert.True(kiln.Run(() => Build.RemoveProp(prop, Options(91012))));
        var undo = await kiln.Run(() => Build.Undo("player:91012"));
        // 0.2.0-dev.32.17 put it back at its template's own (1); since 0.2.0-dev.32.18 a prop comes back at the scale it had
        Assert.Equal(1, undo!.PropsRestored);
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal("", undo.Reason);
        Assert.Equal(2f, FakeBuildTable.LastPlaceScale);
        kiln.Run(() => Build.Write(Box, [Voxel.Of(4), Voxel.Of(4)], Options(91013)));
        var clean = await kiln.Run(() => Build.Undo("player:91013"));
        Assert.True(clean!.Complete);
        Assert.Equal("", clean.Reason);
    }

    [Fact]
    public void A_server_wide_cell_cap_evicts_the_globally_oldest_but_never_an_owners_newest()
    {
        using var kiln = Start();
        var defaults = Build.JobSettings;
        Assert.Equal(96L << 20, defaults.HistoryCells);
        try
        {
            kiln.Run(() =>
            {
                Build.ConfigureJobs(defaults with { HistoryCells = 4 });
                Build.Write(Box, [Voxel.Of(2), Voxel.Of(2)], Options(91020)); // a1
                Build.Write(Box, [Voxel.Of(3), Voxel.Of(3)], Options(91021)); // b1
                Build.Write(Box, [Voxel.Of(4), Voxel.Of(4)], Options(91020)); // a2: 6 cells > 4, a1 goes
                Assert.Single(Build.History("player:91020"));
                Assert.Single(Build.History("player:91021"));
                Build.Write(Box, [Voxel.Of(5), Voxel.Of(5)], Options(91022)); // c1: every entry is an owner's newest
                Assert.Equal(3, Build.History().Count(e => e.Owner is "player:91020" or "player:91021" or "player:91022"));
                Build.Write(Box, [Voxel.Of(6), Voxel.Of(6)], Options(91021)); // b2: b1 goes (oldest that is not a newest)
                var b = Assert.Single(Build.History("player:91021"));
                Assert.Equal(BuildEditKind.Write, b.Kind);
                Assert.Single(Build.History("player:91020"));
                Assert.Throws<ArgumentOutOfRangeException>(() => Build.ConfigureJobs(defaults with { HistoryCells = -1 }));
            });
        }
        finally { kiln.Run(() => Build.ConfigureJobs(defaults)); }
    }
}
