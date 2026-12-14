// SPDX-License-Identifier: MIT
// BuildOptions.KeepFilledContainers, PasteOptions.KeepFilledContainers and Build.TryRemoveProp (since 0.2.0-dev.32.18): a
// removal that never destroys items says so with a defined refusal, and RemoveProp's answer is unchanged for everything
// else. FakeJournalItems stands in for Kiln.Items (a container template's props have one 8-slot inventory) and the fake
// kiln.build table for the engine. Every test here fails on 0.2.0-dev.32.17 code: the switch, TryRemoveProp, its result
// and PasteResult.PropsKept do not exist there (and RemoveProp destroyed a filled chest whatever the options).
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildKeepFilledTests
{
    private static readonly WorldPosition At = new(32, 52, 32);
    private static readonly ItemId Wood = new(0x1001), Sword = new(0x2002);

    private static KilnHarness Start(out FakeJournalItems items, out Guid chest)
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness(); kiln.Step(2); FakeBuildTable.Reset();
        items = new FakeJournalItems();
        chest = Guid.NewGuid();
        items.ContainerTemplates.Add(chest);
        JournalItems.IO = items;
        return kiln;
    }

    // actors 96101-96199: Build's history lives for the process, so no other test of this suite may use them (96101-96112 used)
    private static BuildOptions Keep(uint actor) => new() { Actor = new EntityId(actor), KeepFilledContainers = true };

    // a chest that has been in the world a while: its inventory is set up
    private static EntityId Chest(KilnHarness kiln, FakeJournalItems items, Guid template, WorldPosition? at = null, uint item = uint.MaxValue)
    {
        var chest = kiln.Run(() => Build.PlaceProp(template, at ?? At, itemId: item, options: new BuildOptions { Journal = false }));
        items.Of(chest);
        return chest;
    }

    [Fact]
    public void A_prop_that_holds_items_is_left_where_it_is_with_a_defined_refusal_and_nothing_journaled()
    {
        using var kiln = Start(out var items, out var template);
        var chest = Chest(kiln, items, template);
        items.Put(chest, 0, Wood, 20);
        items.PutGear(chest, 4, Sword, 34, ItemRarity.Epic, null);

        var r = kiln.Run(() => Build.TryRemoveProp(chest, Keep(96101)));
        Assert.False(r.Ok);
        Assert.Equal(PropRemoveRefusal.HoldsItems, r.Refusal);
        Assert.Equal(2, r.FilledSlots);
        Assert.Equal(chest, r.Entity);
        Assert.Equal(chest, r.Prop!.Entity);
        Assert.Contains("holds items (2 slots)", r.Reason);
        Assert.Contains("KeepFilledContainers", r.Reason);
        Assert.False(string.IsNullOrEmpty(r.DisplayName));
        Assert.NotNull(kiln.Run(() => Build.Prop(chest)));                   // still there, with its items
        Assert.Equal(20, items.Of(chest).Slots[0].Count);
        Assert.Empty(kiln.Run(() => Build.History("player:96101")));         // a refusal records nothing

        Assert.False(kiln.Run(() => Build.RemoveProp(chest, Keep(96101))));  // RemoveProp answers false
        Assert.NotNull(kiln.Run(() => Build.Prop(chest)));
    }

    [Fact]
    public void Without_the_switch_a_prop_that_holds_items_is_removed_as_before()
    {
        using var kiln = Start(out var items, out var template);
        var chest = Chest(kiln, items, template);
        items.Put(chest, 0, Wood, 20);
        var r = kiln.Run(() => Build.TryRemoveProp(chest, new BuildOptions { Actor = new EntityId(96102) }));
        Assert.True(r.Ok, r.Reason);
        Assert.Null(r.Reason);
        Assert.Equal(PropRemoveRefusal.None, r.Refusal);
        Assert.Null(kiln.Run(() => Build.Prop(chest)));
        Assert.Single(kiln.Run(() => Build.History("player:96102")));
    }

    [Fact]
    public void An_empty_container_and_a_prop_without_an_inventory_are_removed_with_the_switch()
    {
        using var kiln = Start(out var items, out var template);
        var empty = Chest(kiln, items, template);
        var plain = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));

        var a = kiln.Run(() => Build.TryRemoveProp(empty, Keep(96103)));
        Assert.True(a.Ok, a.Reason);
        Assert.Equal(0, a.FilledSlots);
        Assert.True(kiln.Run(() => Build.RemoveProp(plain, Keep(96103))));
        Assert.Null(kiln.Run(() => Build.Prop(empty)));
        Assert.Null(kiln.Run(() => Build.Prop(plain)));
        Assert.Equal(2, kiln.Run(() => Build.History("player:96103")).Count);  // each removal is journaled as usual
    }

    [Fact]
    public void A_prop_whose_items_cannot_be_read_is_kept_rather_than_risked()
    {
        using var kiln = Start(out var items, out var template);
        var chest = Chest(kiln, items, template);
        items.Unreadable = true;                                             // as with kiln.items off
        var r = kiln.Run(() => Build.TryRemoveProp(chest, Keep(96104)));
        Assert.Equal(PropRemoveRefusal.ItemsUnreadable, r.Refusal);
        Assert.Contains("could not be read", r.Reason);
        Assert.Contains("switched off by the test", r.Reason);
        Assert.NotNull(kiln.Run(() => Build.Prop(chest)));

        items.Unreadable = false;
        Assert.True(kiln.Run(() => Build.RemoveProp(chest, Keep(96104))));   // readable and empty: it goes
    }

    // The journal's own rule for "has an inventory" (JournalItems.Snapshot, prop-journal review): with items unreadable, a
    // prop whose template has no inventory by game data (kiln.gamedata) holds nothing, so it is removed, never
    // ItemsUnreadable; when game data cannot say either, it is kept. Fails on the code before this rule: there every prop
    // was ItemsUnreadable while items could not be read.
    [Fact]
    public void With_items_unreadable_a_prop_without_an_inventory_by_game_data_is_removed()
    {
        using var kiln = Start(out var items, out var template);
        var chest = Chest(kiln, items, template);
        var rock = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        items.Unreadable = true;

        var r = kiln.Run(() => Build.TryRemoveProp(rock, Keep(96109)));
        Assert.True(r.Ok, r.Reason);
        Assert.Null(kiln.Run(() => Build.Prop(rock)));
        Assert.Equal(PropRemoveRefusal.ItemsUnreadable, kiln.Run(() => Build.TryRemoveProp(chest, Keep(96109))).Refusal);
        Assert.NotNull(kiln.Run(() => Build.Prop(chest)));

        var stone = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        items.TemplatesKnown = false;                                        // kiln.gamedata off: no one can say
        Assert.Equal(PropRemoveRefusal.ItemsUnreadable, kiln.Run(() => Build.TryRemoveProp(stone, Keep(96110))).Refusal);
        Assert.NotNull(kiln.Run(() => Build.Prop(stone)));
    }

    [Fact]
    public void A_container_whose_inventory_is_not_set_up_yet_is_kept_as_unreadable()
    {
        using var kiln = Start(out var items, out var template);
        items.ReadyAfter = 100;                                              // the game sets it up a few frames later
        var fresh = kiln.Run(() => Build.PlaceProp(template, At, options: new BuildOptions { Journal = false }));
        var r = kiln.Run(() => Build.TryRemoveProp(fresh, Keep(96105)));
        Assert.Equal(PropRemoveRefusal.ItemsUnreadable, r.Refusal);
        Assert.Contains("not set up yet", r.Reason);
        Assert.NotNull(kiln.Run(() => Build.Prop(fresh)));
    }

    [Fact]
    public void TryRemoveProp_names_a_missing_prop_and_a_canceled_removal()
    {
        using var kiln = Start(out var items, out var template);
        var gone = kiln.Run(() => Build.TryRemoveProp(new EntityId(4242424), Keep(96106)));
        Assert.Equal(PropRemoveRefusal.NotFound, gone.Refusal);
        Assert.Null(gone.Prop);
        Assert.Equal("Entity 0040bbf8", gone.DisplayName);
        Assert.Contains("4242424", gone.Reason);

        var chest = Chest(kiln, items, template);
        var canceled = kiln.Run(() =>
        {
            using var no = Events.On<BuildEditingEvent>(e => { if (e.Kind == BuildEditKind.RemoveProp) e.Cancel(); });
            return Build.TryRemoveProp(chest, Keep(96106));
        });
        Assert.Equal(PropRemoveRefusal.Canceled, canceled.Refusal);
        Assert.Contains("BuildEditingEvent", canceled.Reason);
        Assert.NotNull(kiln.Run(() => Build.Prop(chest)));
    }

    [Fact]
    public async Task A_paste_that_clears_props_leaves_the_filled_containers_and_counts_them()
    {
        using var kiln = Start(out var items, out var template);
        var corner = kiln.Run(() => Build.CellOf(At));  // tick-thread API: never from the test's thread (it passed only after another test cached the grid)
        var box = new CellBox(corner.X, corner.Y, corner.Z, 4, 4, 4);
        var lo = kiln.Run(() => Build.CornerOf(corner));
        WorldPosition In(double d) => new(lo.X + d, lo.Y + d, lo.Z + d);
        // building props (an item gives them back), all inside the paste's box
        var full = Chest(kiln, items, template, In(0.3), 0x7001);
        var empty = Chest(kiln, items, template, In(0.6), 0x7001);
        var plain = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), In(0.9), itemId: 0x7002, options: new BuildOptions { Journal = false }));
        items.Put(full, 3, Wood, 5);
        var schematic = new Schematic(4, 4, 4, Enumerable.Repeat(Voxel.Of(155), 64).ToArray());

        var r = await kiln.Run(() => schematic.PasteAt(box.Min, new PasteOptions
        {
            ClearProps = true, KeepFilledContainers = true, Actor = new EntityId(96107),
        }));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(1, r.PropsKept);
        Assert.Equal(2, r.PropsCleared);
        Assert.NotNull(kiln.Run(() => Build.Prop(full)));
        Assert.Equal(5, items.Of(full).Slots[3].Count);
        Assert.Null(kiln.Run(() => Build.Prop(empty)));
        Assert.Null(kiln.Run(() => Build.Prop(plain)));
    }

    [Fact]
    public async Task A_paste_that_clears_props_without_the_switch_removes_a_filled_container_as_before()
    {
        using var kiln = Start(out var items, out var template);
        var corner = kiln.Run(() => Build.CellOf(At));
        var lo = kiln.Run(() => Build.CornerOf(corner));
        var full = Chest(kiln, items, template, new WorldPosition(lo.X + 0.3, lo.Y + 0.3, lo.Z + 0.3), 0x7001);
        items.Put(full, 0, Wood, 5);
        var schematic = new Schematic(4, 4, 4, Enumerable.Repeat(Voxel.Of(155), 64).ToArray());
        var r = await kiln.Run(() => schematic.PasteAt(corner, new PasteOptions { ClearProps = true, Actor = new EntityId(96108) }));
        Assert.Equal(0, r.PropsKept);
        Assert.Equal(1, r.PropsCleared);
        Assert.Null(kiln.Run(() => Build.Prop(full)));
    }

    // tx.Options and job.Options carry the switch: a removal that joins the edit's undo step keeps the filled chest too.
    // Fails on the first 0.2.0-dev.32.18 merge: BuildTransaction copied actor, flags, label and timeout but not the switch,
    // so RemoveProp(chest, tx.Options) destroyed the items.
    [Fact]
    public void A_removal_that_joins_a_transaction_or_a_job_keeps_the_switch()
    {
        using var kiln = Start(out var items, out var template);
        var chest = Chest(kiln, items, template);
        items.Put(chest, 0, Wood, 20);

        var r = kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(Keep(96111));
            Assert.True(tx.Options.KeepFilledContainers);
            return Build.TryRemoveProp(chest, tx.Options);
        });
        Assert.Equal(PropRemoveRefusal.HoldsItems, r.Refusal);
        Assert.NotNull(kiln.Run(() => Build.Prop(chest)));
        Assert.Equal(20, items.Of(chest).Slots[0].Count);

        var box = new CellBox(64, 104, 64, 1, 1, 1);   // the job writes on a later tick: its options are live now
        var job = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3), Keep(96112)));
        var options = job.Options;
        Assert.True(options.KeepFilledContainers);
        Assert.Equal(PropRemoveRefusal.HoldsItems, kiln.Run(() => Build.TryRemoveProp(chest, options)).Refusal);
        Assert.NotNull(kiln.Run(() => Build.Prop(chest)));
        kiln.Run(job.Cancel);
        kiln.StepUntil(() => job.Completed.IsCompleted, 20);
    }
}
