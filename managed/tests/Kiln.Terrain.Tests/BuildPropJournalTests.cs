// SPDX-License-Identifier: MIT
// Undo and redo of journaled prop removals and placements (since 0.2.0-dev.32.18): a removed prop comes back at the scale
// it had (also one Kiln never set, such as a scattered prop's random size), with the items it held (FakeJournalItems
// stands in for Kiln.Items) and with the state another service keeps on it (a loot chest's policy in production;
// MemStatePatch here), and the events list the props a reversal actually put back and removed. The fake kiln.build table
// stands in for the engine (FakeBuildTable.TemplateScales: the templates' own scales, as game data has them); what the game
// does with a put-back prop is checked in a running game, not here.
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildPropJournalTests
{
    private static readonly WorldPosition At = new(32, 52, 32);

    private static KilnHarness Start()
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness(); kiln.Step(2); FakeBuildTable.Reset();
        kiln.Capabilities.Override("build.prop_scale", true);
        return kiln;
    }

    // actors 95020-95099 (BuildHistoryPaceTests has 95001-95013): Build's history lives for the process, so no other
    // test of this suite may use them
    private static BuildOptions Options(uint actor) => new() { Actor = new EntityId(actor) };

    private static async Task<(UndoResult? Result, BuildEditEvent Event)> Reverse(KilnHarness kiln, string owner, bool redo)
    {
        var events = new List<BuildEditEvent>();
        var task = kiln.Run(() =>
        {
            using var on = Events.On<BuildEditEvent>(events.Add);
            return redo ? Build.Redo(owner) : Build.Undo(owner);
        });
        var result = await task;
        return (result, Assert.Single(events));
    }

    // a prop at a scale of its own that Kiln never set: a scattered prop's random size, written by the game
    private static EntityId Scattered(KilnHarness kiln, Guid template, float scale)
    {
        var prop = kiln.Run(() => Build.PlaceProp(template, At, options: new BuildOptions { Journal = false }));
        FakeBuildTable.ScaleProp(prop, scale);
        return prop;
    }

    [Fact]
    public async Task Undo_puts_a_removed_prop_back_at_the_scale_it_had_and_redo_and_undo_again_keep_it()
    {
        using var kiln = Start();
        const string owner = "player:95050";
        var prop = Scattered(kiln, Guid.NewGuid(), 0.83f);                  // its template has no scale of its own (1)
        Assert.True(kiln.Run(() => Build.RemoveProp(prop, Options(95050))));
        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.Equal(1, undo!.PropsRestored);
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal(0.83f, FakeBuildTable.LastPlaceScale);
        Assert.Equal(new Vector3(0.83f), FakeBuildTable.ScaleOf(FakeBuildTable.LastPlaced));
        var redo = await kiln.Run(() => Build.Redo(owner));
        Assert.Equal(1, redo!.PropsRemoved);
        Assert.True(redo.Complete, redo.Reason);
        var again = await kiln.Run(() => Build.Undo(owner));
        Assert.True(again!.Complete, again.Reason);
        Assert.Equal(new Vector3(0.83f), FakeBuildTable.ScaleOf(FakeBuildTable.LastPlaced));
    }

    [Fact]
    public async Task A_template_with_a_scale_of_its_own_gets_the_props_scale_back_not_the_templates()
    {
        using var kiln = Start();
        var template = Guid.NewGuid();
        FakeBuildTable.TemplateScales[template] = 1.4f;
        var prop = Scattered(kiln, template, 1.07f);
        Assert.True(kiln.Run(() => Build.RemoveProp(prop, Options(95051))));
        var undo = await kiln.Run(() => Build.Undo("player:95051"));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Equal(new Vector3(1.07f), FakeBuildTable.ScaleOf(FakeBuildTable.LastPlaced));
    }

    [Fact]
    public async Task A_props_own_scale_without_build_prop_scale_is_put_back_at_the_templates_and_named()
    {
        using var kiln = Start();
        kiln.Capabilities.Override("build.prop_scale", false, "switched off by the test");
        var prop = Scattered(kiln, Guid.NewGuid(), 0.71f);
        Assert.True(kiln.Run(() => Build.RemoveProp(prop, Options(95052))));
        var undo = await kiln.Run(() => Build.Undo("player:95052"));
        Assert.Equal(1, undo!.PropsRestored);
        Assert.False(undo.Complete);
        Assert.Contains("0.71", undo.Reason);
        Assert.Contains("build.prop_scale", undo.Reason);
        Assert.Equal(0f, FakeBuildTable.LastPlaceScale);
        Assert.Equal(Vector3.One, FakeBuildTable.ScaleOf(FakeBuildTable.LastPlaced));
    }

    // A service whose state is lost with its prop (as a loot chest's policy), registered as Kiln.Blocks registers its own.
    private static IDisposable StateGoesWithProps() =>
        JournalStates.OnRemoval(e => MemStatePatch.State.TryGetValue(e, out var v) ? new MemStatePatch(e, v, null, prop: true) : null);

    private static void Removed(EntityId e) => MemStatePatch.Set(e, null);  // the service drops a gone prop's state

    [Fact]
    public async Task A_removed_props_state_comes_back_with_it_and_redo_takes_it_off_again()
    {
        using var kiln = Start();
        MemStatePatch.State.Clear();
        using var registered = StateGoesWithProps();
        const string owner = "player:95020";
        var x = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        MemStatePatch.Set(x, "loot a");
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95020))));
        Removed(x);

        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.True(undo!.Complete, undo.Reason);
        var y = FakeBuildTable.LastPlaced;
        Assert.Equal("loot a", MemStatePatch.State.GetValueOrDefault(y));

        var redo = await kiln.Run(() => Build.Redo(owner));    // takes the state off, then removes the prop
        Assert.True(redo!.Complete, redo.Reason);
        Assert.Equal(1, redo.PropsRemoved);
        Assert.Null(kiln.Run(() => Build.Prop(y)));
        Assert.False(MemStatePatch.State.ContainsKey(y));

        var again = await kiln.Run(() => Build.Undo(owner));
        Assert.True(again!.Complete, again.Reason);
        Assert.Equal("loot a", MemStatePatch.State.GetValueOrDefault(FakeBuildTable.LastPlaced));
    }

    [Fact]
    public async Task A_prop_without_state_and_a_prop_placed_and_removed_in_one_entry_record_none()
    {
        using var kiln = Start();
        MemStatePatch.State.Clear();
        using var registered = StateGoesWithProps();
        var plain = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        Assert.True(kiln.Run(() => Build.RemoveProp(plain, Options(95021))));
        var undo = await kiln.Run(() => Build.Undo("player:95021"));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Empty(MemStatePatch.State);

        kiln.Run(() =>
        {
            using var t = Build.BeginTransaction(Options(95022));
            var p = Build.PlaceProp(Guid.NewGuid(), At, options: t.Options);
            MemStatePatch.Set(p, "loot b");
            Assert.True(Build.RemoveProp(p, t.Options));
            Assert.False(t.Entry.HasContent);
            Assert.Equal(0L, t.Commit());
        });
        Assert.Empty(Build.History("player:95022"));
    }

    [Fact]
    public void An_unjournaled_removal_reads_no_state()
    {
        using var kiln = Start();
        MemStatePatch.State.Clear();
        var reads = 0;
        using var registered = JournalStates.OnRemoval(_ => { reads++; return null; });
        var p = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        Assert.True(kiln.Run(() => Build.RemoveProp(p, new BuildOptions { Journal = false })));
        Assert.Equal(0, reads);
        var q = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        Assert.True(kiln.Run(() => Build.RemoveProp(q, Options(95023))));
        Assert.Equal(1, reads);
    }

    // ---- items (since 0.2.0-dev.32.18) ----

    private static readonly ItemId Wood = new(0x1001), Sword = new(0x2002), Can = new(0x3003), Ruby = new(0x4004);

    // a container template and the items service that knows it
    private static (FakeJournalItems Items, Guid Chest) Containers()
    {
        var items = new FakeJournalItems();
        var chest = Guid.NewGuid();
        items.ContainerTemplates.Add(chest);
        JournalItems.IO = items;
        return (items, chest);
    }

    // a chest that has been in the world a while: its inventory is set up
    private static EntityId Chest(KilnHarness kiln, FakeJournalItems items, Guid template)
    {
        var chest = kiln.Run(() => Build.PlaceProp(template, At, options: new BuildOptions { Journal = false }));
        items.Of(chest);
        return chest;
    }

    private static readonly JournalGear Upgraded = new(34, 4, new ItemId(0x5005), true, 300, 1200, Socket: true, ItemId.None, 0);

    [Fact]
    public async Task Undo_gives_a_removed_containers_items_back_into_their_slots_and_redo_removes_them_with_it()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        const string owner = "player:95030";
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        items.PutGear(x, 3, Sword, 34, ItemRarity.Epic, Upgraded);
        items.PutGear(x, 5, Can, 0, ItemRarity.Common, new JournalGear(0, 0, ItemId.None, false, 0, 0, false, ItemId.None, 0), fuel: 300);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95030))));

        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.True(undo!.Complete, undo.Reason);
        var y = FakeBuildTable.LastPlaced;
        var slots = items.Of(y).Slots;
        Assert.Equal((Wood, 20), (slots[0].Item, slots[0].Count));
        Assert.Equal((Sword, 34, (ItemRarity?)ItemRarity.Epic), (slots[3].Item, slots[3].Level, slots[3].Rarity));
        Assert.Equal(Upgraded, items.Gears[slots[3].Entity]);       // its upgrades, dye, wear and gem slot asked for again
        Assert.Equal(Can, slots[5].Item);
        Assert.Equal(300, items.Fuels[slots[5].Entity]);            // and the can's water
        Assert.Equal(new[] { 0, 3, 5 }, items.Gives.Select(g => g.Slot.Index));
        Assert.All(items.Gives, g => Assert.Equal(y, g.Slot.Inventory));
        Assert.True(items.Ticks > 0);                                 // the undo waited for the gives

        var redo = await kiln.Run(() => Build.Redo(owner));          // removes it again, with its items
        Assert.True(redo!.Complete, redo.Reason);
        Assert.Equal(1, redo.PropsRemoved);
        Assert.Null(kiln.Run(() => Build.Prop(y)));
        var again = await kiln.Run(() => Build.Undo(owner));         // and puts both back again
        Assert.True(again!.Complete, again.Reason);
        var z = items.Of(FakeBuildTable.LastPlaced).Slots;
        Assert.Equal((Wood, 20), (z[0].Item, z[0].Count));
        Assert.Equal(Upgraded, items.Gears[z[3].Entity]);
        Assert.Equal(300, items.Fuels[z[5].Entity]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Undo_leaves_a_newly_placed_container_with_items_or_unreadable_items_alone(bool unreadable, bool notReady)
    {
        using var kiln = Start();
        var (items, template) = Containers();
        MemStatePatch.State.Clear();
        const string owner = "player:95055";
        var x = kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(Options(95055));
            var chest = Build.PlaceProp(template, At, options: tx.Options);
            MemStatePatch.Set(chest, "loot, lock and timer");
            tx.Entry.States.Add(new MemStatePatch(chest, null, "loot, lock and timer", prop: true));
            Build.PlaceProp(Guid.NewGuid(), At, options: tx.Options);   // an unrelated placement still reverses
            return chest;
        });
        items.Put(x, 0, Wood, 20);
        items.Unreadable = unreadable;
        if (notReady) { items.Of(x).Ready = false; items.ReadyAfter = int.MaxValue; }

        var (undo, edit) = await Reverse(kiln, owner, redo: false);
        Assert.False(undo!.Complete);
        Assert.Contains(unreadable || notReady ? "could not be read" : "holds items", undo.Reason);
        Assert.Equal(1, undo.PropsRemoved);                            // only the unrelated prop
        Assert.DoesNotContain(x, edit.PropsRemoved);
        Assert.NotNull(kiln.Run(() => Build.Prop(x)));
        Assert.Equal(20, items.Of(x).Slots[0].Count);
        Assert.Equal("loot, lock and timer", MemStatePatch.State.GetValueOrDefault(x));
        Assert.Equal(1, Assert.Single(Build.RedoHistory(owner)).PropsRemoved);
    }

    [Fact]
    public async Task Undo_removes_an_empty_newly_placed_container()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        var x = kiln.Run(() => Build.PlaceProp(template, At, options: Options(95056)));
        items.Of(x);
        var undo = await kiln.Run(() => Build.Undo("player:95056"));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Equal(1, undo.PropsRemoved);
        Assert.Null(kiln.Run(() => Build.Prop(x)));
    }

    [Fact]
    public async Task Undo_leaves_a_filled_container_that_an_earlier_undo_put_back_under_a_new_identity()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        const string owner = "player:95057";
        var x = kiln.Run(() => Build.PlaceProp(template, At, options: Options(95057)));
        items.Of(x);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95057))));
        Assert.True((await kiln.Run(() => Build.Undo(owner)))!.Complete);
        var y = FakeBuildTable.LastPlaced;
        items.Put(y, 0, Wood, 20);

        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.False(undo!.Complete);
        Assert.Contains("holds items", undo.Reason);
        Assert.Equal(0, undo.PropsRemoved);
        Assert.NotNull(kiln.Run(() => Build.Prop(y)));
        Assert.Equal(20, items.Of(y).Slots[0].Count);
    }

    [Fact]
    public async Task Redo_leaves_a_container_whose_items_changed_since_alone()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        MemStatePatch.State.Clear();
        using var registered = StateGoesWithProps();
        const string owner = "player:95031";
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        MemStatePatch.Set(x, "loot, lock and timer");
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95031))));
        Removed(x);
        Assert.True((await kiln.Run(() => Build.Undo(owner)))!.Complete);
        var y = FakeBuildTable.LastPlaced;
        items.Put(y, 0, Wood, 15);                                    // a player took 5

        var redo = await kiln.Run(() => Build.Redo(owner));
        Assert.False(redo!.Complete);
        Assert.Contains("a container's items changed since and it was left alone", redo.Reason);
        Assert.Equal(0, redo.PropsRemoved);
        Assert.NotNull(kiln.Run(() => Build.Prop(y)));
        Assert.Equal(15, items.Of(y).Slots[0].Count);
        Assert.Equal("loot, lock and timer", MemStatePatch.State.GetValueOrDefault(y));
        Assert.Empty(Build.History(owner));                            // no policy-only inverse of a refused removal
    }

    [Theory]
    [InlineData(1200, true)]
    [InlineData(600, false)]
    public async Task Undo_names_a_maximum_durability_that_the_recreated_item_did_not_keep(int maximum, bool complete)
    {
        using var kiln = Start();
        var (items, template) = Containers();
        var x = Chest(kiln, items, template);
        items.PutGear(x, 1, Sword, 34, ItemRarity.Epic, Upgraded);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95058))));
        items.RestoredDurabilityMax = maximum;

        var undo = await kiln.Run(() => Build.Undo("player:95058"));
        Assert.Equal(complete, undo!.Complete);
        Assert.Equal(maximum, items.Gears[items.Of(FakeBuildTable.LastPlaced).Slots[1].Entity].DurabilityMax);
        if (complete) Assert.Empty(undo.Reason);
        else
        {
            Assert.Contains("maximum durability", undo.Reason);
            Assert.Contains("1200", undo.Reason);
            Assert.Contains("600", undo.Reason);
        }
    }

    private sealed record JournalAffix(int Power);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Undo_gives_each_recreated_item_its_instance_data_without_leaving_old_records(bool noticeGone, bool rollback)
    {
        using var kiln = Start();
        var (items, template) = Containers();
        items.AnswerAsync = true;
        items.RealTicks = true;
        async Task<UndoResult?> ReverseItems(bool redo)
        {
            var task = kiln.Run(() => redo ? Build.Redo("player:95059") : Build.Undo("player:95059"));
            kiln.StepUntil(() => task.IsCompleted, 40);
            return await task;
        }
        var store = SavesRuntime.Store.Instances;
        var previous = store.World;
        var world = new FakeInstanceWorld();
        store.World = world;
        try
        {
            items.RefOf = (holder, entity, item, slot) =>
            {
                Assert.True(Game.IsTickThread);
                if (world.Items.TryGetValue(entity.Value, out var existing)) return existing.Ref;
                world.Holders[holder.Value] = new FakeInstanceWorld.FakeHolder
                    { Entity = holder, Identity = HolderIdentity.OfWorld(template, At, false) };
                return world.Give(holder, slot, Rec.Of(item), reuseId: entity.Value);
            };
            var x = Chest(kiln, items, template);
            items.PutGear(x, 1, Sword, 34, ItemRarity.Epic, Upgraded);
            items.PutGear(x, 3, Sword, 34, ItemRarity.Epic, Upgraded);
            var refs = kiln.Run(() => items.Read(x)!.Slots.Where(s => !s.IsEmpty).Select(s => s.Ref).ToArray());
            for (var i = 0; i < refs.Length; i++)
            {
                var live = store.Lookup(refs[i], null, create: true)!;
                live.Values.ByMod["journal-test"] = new(StringComparer.Ordinal)
                {
                    ["affix"] = new InstanceSlot { Value = new JournalAffix(i + 11), Type = typeof(JournalAffix) },
                    ["session"] = new InstanceSlot { Json = $"{{\"Power\":{i + 21}}}", Session = true },
                };
            }
            var job = rollback ? kiln.Run(() => Build.StartJob(new CellBox(64, 104, 64, 1, 1, 1), (_, _) => Voxel.Of(3), Options(95059))) : null;
            Assert.True(kiln.Run(() => Build.RemoveProp(x, job?.Options ?? Options(95059))));
            foreach (var item in refs) store.LiveOf(item)!.Values.ByMod["journal-test"]["affix"].Value = new JournalAffix(99);
            if (noticeGone) world.Unload(x);                          // already parked, or tracker has not noticed yet
            else foreach (var item in refs) world.Destroy(item, seen: false);

            if (job is not null)
            {
                kiln.Run(job.Cancel);
                kiln.StepUntil(() => job.Completed.IsCompleted, 40);
                var result = await job.Completed;
                Assert.True(result.Canceled);
                Assert.True(result.RollbackComplete, result.Reason);
            }
            else
            {
                var undo = await ReverseItems(redo: false);
                Assert.True(undo!.Complete, undo.Reason);
            }
            var y = FakeBuildTable.LastPlaced;
            var restored = kiln.Run(() => items.Read(y)!.Slots.Where(s => !s.IsEmpty).Select(s => s.Ref).ToArray());
            for (var i = 0; i < restored.Length; i++)
            {
                var live = store.LiveOf(restored[i]);
                Assert.NotNull(live);
                Assert.Equal($"{{\"Power\":{i + 11}}}", live.Values.ByMod["journal-test"]["affix"].Json);
                Assert.True(live.Values.ByMod["journal-test"]["session"].Session);
            }
            Assert.Equal(2, store.LiveCount);
            Assert.All(store.Holders, h => Assert.Empty(h.Records));  // no stale copy for the matcher to attach later
            Assert.Equal(0, items.OffTick);
            if (rollback) return;
            var recordIds = restored.Select(r => store.LiveOf(r)!.RecordId).ToArray();
            Assert.True((await ReverseItems(redo: true))!.Complete);
            world.Unload(y);
            Assert.True((await ReverseItems(redo: false))!.Complete);
            var again = kiln.Run(() => items.Read(FakeBuildTable.LastPlaced)!.Slots.Where(s => !s.IsEmpty).Select(s => s.Ref).ToArray());
            Assert.Equal(recordIds, again.Select(r => store.LiveOf(r)!.RecordId));
            Assert.Equal(2, store.LiveCount);
            Assert.All(store.Holders, h => Assert.Empty(h.Records));
        }
        finally
        {
            store.Clear();
            store.World = previous;
        }
    }

    [Fact]
    public async Task An_empty_container_comes_back_empty_and_redo_leaves_it_once_something_was_put_in()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        const string owner = "player:95032";
        var x = Chest(kiln, items, template);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95032))));
        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Empty(items.Gives);
        items.Put(FakeBuildTable.LastPlaced, 2, Wood, 1);
        var redo = await kiln.Run(() => Build.Redo(owner));
        Assert.False(redo!.Complete);
        Assert.Equal(0, redo.PropsRemoved);
    }

    [Fact]
    public async Task Items_that_could_not_be_read_at_removal_are_named_and_the_prop_still_comes_back()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        items.Unreadable = true;
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95033))));
        items.Unreadable = false;
        var undo = await kiln.Run(() => Build.Undo("player:95033"));
        Assert.Equal(1, undo!.PropsRestored);
        Assert.False(undo.Complete);
        Assert.Contains("could not be read when it was removed", undo.Reason);
        Assert.Contains("switched off by the test", undo.Reason);
    }

    [Fact]
    public async Task Items_that_could_not_be_given_back_are_named_and_the_rest_come_back()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        items.PutGear(x, 1, Sword, 34, ItemRarity.Epic, Upgraded);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95034))));
        items.Refuse = (Wood, "the game refused it");
        var undo = await kiln.Run(() => Build.Undo("player:95034"));
        Assert.False(undo!.Complete);
        Assert.Contains("20 x", undo.Reason);
        Assert.Contains("could not be put back", undo.Reason);
        Assert.Contains("the game refused it", undo.Reason);
        Assert.Equal(Sword, items.Of(FakeBuildTable.LastPlaced).Slots[1].Item);
    }

    [Fact]
    public async Task A_container_whose_inventory_is_not_set_up_in_time_comes_back_without_its_items_and_says_so()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        const string owner = "player:95035";
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95035))));
        items.ReadyAfter = int.MaxValue;
        var undo = await kiln.Run(() => Build.Undo(owner, TimeSpan.FromMilliseconds(100)));
        Assert.Equal(1, undo!.PropsRestored);
        Assert.False(undo.Complete);
        Assert.Contains("was not ready in time", undo.Reason);
        Assert.Empty(items.Gives);
        var redo = await kiln.Run(() => Build.Redo(owner));           // what it holds is not known: left alone
        Assert.Contains("could not be checked", redo!.Reason);
        Assert.Equal(0, redo.PropsRemoved);
    }

    [Fact]
    public async Task Gear_whose_values_could_not_be_read_and_a_socketed_gem_are_named()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        var x = Chest(kiln, items, template);
        items.PutGear(x, 1, Sword, 20, ItemRarity.Rare, gear: null);
        items.PutGear(x, 2, Sword, 34, ItemRarity.Epic, Upgraded with { Gem = Ruby, GemLevel = 5 });
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95036))));
        var undo = await kiln.Run(() => Build.Undo("player:95036"));
        Assert.False(undo!.Complete);
        Assert.Contains("without its upgrades, dye, wear or gem slot", undo.Reason);
        Assert.Contains("beside it, not in the slot", undo.Reason);
        var slots = items.Of(FakeBuildTable.LastPlaced).Slots;
        Assert.Equal((Sword, 20, (ItemRarity?)ItemRarity.Rare), (slots[1].Item, slots[1].Level, slots[1].Rarity));  // its level and rarity
        var gem = Assert.Single(items.Gives, g => g.Stack.Item == Ruby);
        Assert.Equal(5, gem.Stack.Level);
        Assert.Contains(slots, s => s.Item == Ruby);
    }

    // ---- review (prop-journal review) ----

    // kiln.items completes its tasks with their continuations run asynchronously, and Kiln's own /build undo runs with no
    // synchronization context (as KilnHarness.Run does). Before the review an await of a give then went on on the thread
    // pool: the socketed gem's give, the can's water and the read of what the chest held right after were made off the
    // tick thread, where kiln.items refuses them (the gem lost, the water lost, redo always leaving the chest alone).
    [Fact]
    public async Task Kilns_own_undo_gives_everything_back_on_the_tick_thread_when_kiln_items_answers_asynchronously()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        items.AnswerAsync = true;
        const string owner = "player:95037";
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        items.PutGear(x, 2, Sword, 34, ItemRarity.Epic, Upgraded with { Gem = Ruby, GemLevel = 5 });
        items.PutGear(x, 5, Can, 0, ItemRarity.Common, new JournalGear(0, 0, ItemId.None, false, 0, 0, false, ItemId.None, 0), fuel: 300);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95037))));

        var undo = await kiln.Run(() => Build.Undo(owner, TimeSpan.FromSeconds(2)));
        Assert.Equal(0, items.OffTick);
        Assert.Equal(1, undo!.PropsRestored);
        Assert.Contains("beside it, not in the slot", undo.Reason);   // the gem's note, and nothing that fell short
        Assert.DoesNotContain("could not", undo.Reason);
        var y = FakeBuildTable.LastPlaced;
        var slots = items.Of(y).Slots;
        Assert.Equal((Wood, 20), (slots[0].Item, slots[0].Count));
        Assert.Contains(slots, s => s.Item == Ruby);
        Assert.Equal(300, items.Fuels[slots[5].Entity]);

        var redo = await kiln.Run(() => Build.Redo(owner, TimeSpan.FromSeconds(2)));  // what it held was read: removed again
        Assert.Equal(0, items.OffTick);
        Assert.True(redo!.Complete, redo.Reason);
        Assert.Equal(1, redo.PropsRemoved);
    }

    // kiln.items cannot read at all (off on this build): before the review every journaled prop removal was recorded as
    // a container whose items could not be read, so undo of a rock was incomplete and redo left every prop it had put back
    // alone. Game data says which templates have an inventory (IJournalItems.HoldsItems).
    [Fact]
    public async Task With_items_unreadable_a_prop_whose_template_has_no_inventory_comes_back_complete_and_redo_removes_it()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        items.Unreadable = true;                                       // the whole session
        const string owner = "player:95038";
        var rock = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        Assert.True(kiln.Run(() => Build.RemoveProp(rock, Options(95038))));
        var undo = await kiln.Run(() => Build.Undo(owner));
        Assert.True(undo!.Complete, undo.Reason);
        var redo = await kiln.Run(() => Build.Redo(owner));
        Assert.True(redo!.Complete, redo.Reason);
        Assert.Equal(1, redo.PropsRemoved);

        // a container is still named, and so is any prop while game data cannot say (kiln.gamedata off)
        var chest = Chest(kiln, items, template);
        Assert.True(kiln.Run(() => Build.RemoveProp(chest, Options(95039))));
        Assert.Contains("could not be read when it was removed", (await kiln.Run(() => Build.Undo("player:95039")))!.Reason);
        items.TemplatesKnown = false;
        var unknown = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        Assert.True(kiln.Run(() => Build.RemoveProp(unknown, Options(95039))));
        Assert.Contains("could not be read when it was removed", (await kiln.Run(() => Build.Undo("player:95039")))!.Reason);
    }

    // The calling mod unloads while its undo waits for the put-back chest's inventory: its scheduler drops the undo's
    // continuation. Before the review the restore ran on that scheduler too (the items were never given back), the entry
    // stayed an undo entry (props and items could come back twice) and the owner stayed locked ("already running").
    [Fact]
    public async Task A_mod_that_unloads_while_its_undo_waits_leaves_the_items_given_back_and_the_entry_reversed_once()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        items.RealTicks = true;
        var mod = kiln.Load<TerrainFixture>(new ModManifest("prop-journal-unload")); kiln.Step(2);
        const string owner = "player:95040";
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95040))));
        items.ReadyAfter = 3;                                          // the chest put back sets up its inventory ticks later

        var pending = kiln.As(mod, () => Build.Undo(owner));
        Assert.False(pending.IsCompleted);
        var y = FakeBuildTable.LastPlaced;
        Assert.Empty(Build.History(owner));                            // in history already: only the gives are left
        Assert.Single(Build.RedoHistory(owner));

        kiln.Unload(mod, checkCollected: false);
        kiln.StepUntil(() => items.Of(y).Slots[0].Count == 20, 20);    // given back all the same

        // Not held up: undos and redos queue (since 0.2.0-dev.32.18), and the unloaded mod's undo gave up its turn, so this
        // redo runs in the call (no step would ever start it otherwise, and the await would never end).
        var call = kiln.Run(() => Build.Redo(owner));
        Assert.True(call.IsCompleted);
        var redo = await call;                                         // what the chest holds was never recorded, so it
        Assert.Equal(0, redo!.PropsRemoved);                           // is left alone
        Assert.Contains("could not be checked", redo.Reason);
        Assert.Equal(20, kiln.Run(() => items.Of(y).Slots[0].Count));
        Assert.Empty(Build.History(owner));                            // nothing to put back a second time
    }

    // Undos and redos queue in call order (since 0.2.0-dev.32.18): an undo whose mod unloads while its chest's items are
    // given back gives its turn to the call queued behind it, as one waiting on water does. That call goes on and takes
    // the owner's next entry, not the chest's again (the chest's undo is in history before its gives, or the chest would
    // come back twice), and the gives still end. Without the turn given up, the queued undo, and every one after it, would
    // wait for good.
    [Fact]
    public async Task An_undo_queued_behind_one_whose_mod_unloads_while_its_items_are_given_back_goes_on_with_the_next_entry()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        items.RealTicks = true;
        var mod = kiln.Load<TerrainFixture>(new ModManifest("prop-journal-queue")); kiln.Step(2);
        const string owner = "player:95042";
        var rockTemplate = Guid.NewGuid();
        var rock = kiln.Run(() => Build.PlaceProp(rockTemplate, At, options: new BuildOptions { Journal = false }));
        Assert.True(kiln.Run(() => Build.RemoveProp(rock, Options(95042))));            // the older entry: a rock
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95042))));               // the newest: a chest
        items.ReadyAfter = 3;                                                              // set up ticks after it is back

        var first = kiln.As(mod, () => Build.Undo(owner));                                // the chest, waiting for its gives
        var chest = FakeBuildTable.LastPlaced;
        var second = kiln.Run(() => Build.Undo(owner));                                   // queued behind it
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        kiln.Unload(mod, checkCollected: false);
        kiln.StepUntil(() => second.IsCompleted, 20);
        var undo = await second;
        Assert.Equal(1, undo!.PropsRestored);
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal(rockTemplate, kiln.Run(() => Build.Prop(FakeBuildTable.LastPlaced))!.Template);  // not a second chest
        Assert.Empty(Build.History(owner));
        Assert.Equal(2, Build.RedoHistory(owner).Count);
        kiln.StepUntil(() => items.Of(chest).Slots[0].Count == 20, 20);                   // the chest's items, all the same
    }

    // A timeout with no end (TimeSpan.MaxValue, "until it is done", as Build.Load takes it since 0.2.0-dev.32.18): the
    // chest's inventory deadline (now + timeout) threw ArgumentOutOfRangeException right after the chest was put back, so
    // the undo failed with the chest back, still an undo entry and its items not given; and the items wait's bound (twice
    // the timeout) threw OverflowException. The chest's inventory here is set up a tick after it is back, so the undo waits.
    [Fact]
    public async Task An_undo_whose_timeout_has_no_end_gives_a_containers_items_back()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        items.RealTicks = true;
        const string owner = "player:95043";
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95043))));

        var undo = kiln.Run(() => Build.Undo(owner, TimeSpan.MaxValue));
        kiln.StepUntil(() => undo.IsCompleted, 20);
        var result = await undo;
        Assert.True(result!.Complete, result.Reason);
        var slot = kiln.Run(() => items.Of(FakeBuildTable.LastPlaced).Slots[0]);
        Assert.Equal((Wood, 20), (slot.Item, slot.Count));
        Assert.Single(Build.RedoHistory(owner));
    }

    // The chest an undo put back went (a player dismantled it) or its id went to another entity before its inventory was
    // set up: the items wait polled the bare id until its end, which an endless timeout never reaches, and gave the
    // stacks to whatever later had the id with an inventory. It ends there now, the items named as not put back.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task An_undo_whose_chest_goes_before_its_inventory_is_set_up_gives_its_items_to_no_other(bool reused, bool stamped)
    {
        using var kiln = Start();
        var (items, template) = Containers();
        items.RealTicks = true;
        var actor = !stamped ? 95064u : reused ? 95061u : 95060u;
        var owner = $"player:{actor}";
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(actor))));
        items.ReadyAfter = int.MaxValue;
        var other = new HashSet<EntityId>();
        if (stamped) items.SerialOf = e => Build.Prop(e) is null ? 0 : other.Contains(e) ? 8u : 7u;

        var undo = kiln.Run(() => Build.Undo(owner, TimeSpan.MaxValue));
        kiln.StepUntil(() => FakeBuildTable.LastPlaced != x && Build.Prop(FakeBuildTable.LastPlaced) is not null, 20);
        var back = FakeBuildTable.LastPlaced;
        kiln.Step(2);
        if (reused)
        {
            other.Add(back);  // another entity has the id now, and its inventory is set up
            kiln.Run(() => items.Of(back).Ready = true);
        }
        else Assert.True(kiln.Run(() => Build.RemoveProp(back, new BuildOptions { Journal = false })));
        kiln.StepUntil(() => undo.IsCompleted, 40);

        var result = await undo;
        Assert.False(result!.Complete);
        Assert.Contains("not put back", result.Reason);
        Assert.DoesNotContain(items.Gives, g => g.Container == back);
    }

    // A job whose LoadTimeout is Timeout.InfiniteTimeSpan (no deadline since 0.2.0-dev.32.18) and whose rollback puts back a
    // chest a removal joined to it: the rollback's items wait (JournalReversal.ItemsTimeout = the job's LoadTimeout) has no
    // end, so the chest gets its items back. Read as -1 ms, the wait would be over before the chest's inventory is set up
    // (a tick after it is back here) and the items would not be given.
    [Fact]
    public async Task A_job_whose_timeout_has_no_end_gives_a_container_its_rollback_puts_back_its_items()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        items.RealTicks = true;
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);

        var box = new CellBox(64, 104, 64, 1, 1, 1);   // the job writes on a later tick: its options are live now
        var job = kiln.Run(() => Build.StartJob(box, (_, _) => Voxel.Of(3),
            new BuildOptions { Actor = new EntityId(95044), LoadTimeout = Timeout.InfiniteTimeSpan }));
        var options = job.Options;
        Assert.True(kiln.Run(() => Build.RemoveProp(x, options)));   // joins the job's undo step
        Assert.Null(kiln.Run(() => Build.Prop(x)));
        kiln.Run(job.Cancel);
        kiln.StepUntil(() => job.Completed.IsCompleted, 40);

        var result = await job.Completed;
        Assert.True(result.Canceled);
        Assert.True(result.RollbackComplete, result.Reason);
        var slot = kiln.Run(() => items.Of(FakeBuildTable.LastPlaced).Slots[0]);
        Assert.Equal((Wood, 20), (slot.Item, slot.Count));
        Assert.Contains(items.Gives, g => g.Slot.Inventory == FakeBuildTable.LastPlaced);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(0)]
    public async Task A_replacement_after_undo_is_left_alone_even_with_identical_items(int now)
    {
        using var kiln = Start();
        var (items, template) = Containers();
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95066))));
        ulong serial = 0;
        items.SerialOf = _ => serial;
        items.AfterTick = () => serial = 7;
        var undo = await kiln.Run(() => Build.Undo("player:95066"));
        Assert.True(undo!.Complete, undo.Reason);
        var back = FakeBuildTable.LastPlaced;
        serial = (ulong)now;
        var redo = await kiln.Run(() => Build.Redo("player:95066"));
        Assert.Equal(0, redo!.PropsRemoved);
        Assert.False(redo.Complete);
        Assert.NotNull(kiln.Run(() => Build.Prop(back)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redo_checks_the_stamp_of_a_chest_a_second_undo_put_back_under_a_new_id(bool replaced)
    {
        using var kiln = Start();
        uint owner = replaced ? 95067u : 95069u;
        uint other = owner + 1;
        var (items, template) = Containers();
        var chest = Chest(kiln, items, template);
        items.Put(chest, 0, Wood, 20);
        ulong serial = 7;
        items.SerialOf = _ => serial;
        Assert.True(kiln.Run(() => Build.RemoveProp(chest, Options(owner))));
        Assert.True((await kiln.Run(() => Build.Undo($"player:{owner}")))!.Complete);
        var first = FakeBuildTable.LastPlaced;
        Assert.True(kiln.Run(() => Build.RemoveProp(first, Options(other))));
        serial = 8;
        Assert.True((await kiln.Run(() => Build.Undo($"player:{other}")))!.Complete);
        var alias = FakeBuildTable.LastPlaced;
        Assert.NotEqual(first, alias);
        if (replaced) serial = 9;
        var redo = await kiln.Run(() => Build.Redo($"player:{owner}"));
        Assert.Equal(replaced ? 0 : 1, redo!.PropsRemoved);
        Assert.Equal(!replaced, redo.Complete);
        Assert.Equal(replaced, kiln.Run(() => Build.Prop(alias) is not null));
    }

    [Fact]
    public async Task Losing_an_empty_chest_while_waiting_for_its_inventory_is_incomplete()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        var x = Chest(kiln, items, template);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95065))));
        ulong serial = 7;
        items.SerialOf = _ => serial;
        items.AfterTick = () => serial = 8;
        var undo = await kiln.Run(() => Build.Undo("player:95065"));
        Assert.False(undo!.Complete);
        Assert.Contains("gone", undo.Reason);
        var redo = await kiln.Run(() => Build.Redo("player:95065"));
        Assert.Equal(0, redo!.PropsRemoved);
    }

    // Item safety: a player who takes items from the chest while the undo gives them back keeps those, and the chest holds
    // the rest. Redo removes the chest with what it holds then (read at that removal), so a second undo does not give back
    // what the player took.
    [Fact]
    public async Task A_replacement_chest_does_not_receive_the_gem_or_become_the_redo_target()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        var x = Chest(kiln, items, template);
        items.PutGear(x, 2, Sword, 34, ItemRarity.Epic, Upgraded with { Gem = Ruby, GemLevel = 5 });
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95062))));
        ulong serial = 7;
        items.SerialOf = _ => serial;
        items.AfterTick = () =>
        {
            if (items.Gives.Count == 0 || serial != 7) return;
            serial++;
            items.Inventories[FakeBuildTable.LastPlaced] = new() { Ready = true };
        };
        var undo = await kiln.Run(() => Build.Undo("player:95062"));
        Assert.DoesNotContain(items.Gives, g => g.Stack.Item == Ruby);
        Assert.False(undo!.Complete);
        var redo = await kiln.Run(() => Build.Redo("player:95062"));
        Assert.Equal(0, redo!.PropsRemoved);
    }

    [Fact]
    public async Task A_placed_chest_can_become_visible_a_step_after_placement()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95063))));
        items.Exists = _ => items.Ticks > 0;
        items.SerialOf = _ => items.Ticks == 0 ? 0u : 7u;
        var undo = await kiln.Run(() => Build.Undo("player:95063"));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Equal(20, Assert.Single(items.Gives).Stack.Count);
    }

    [Fact]
    public async Task A_player_who_takes_items_while_they_are_given_back_does_not_get_them_twice()
    {
        using var kiln = Start();
        var (items, template) = Containers();
        const string owner = "player:95041";
        var x = Chest(kiln, items, template);
        items.Put(x, 0, Wood, 20);
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95041))));
        items.AfterTick = () =>                                        // takes 5 right after the gives land
        {
            foreach (var (e, inv) in items.Inventories)
                if (e != x && inv.Slots[0].Item == Wood && inv.Slots[0].Count == 20) inv.Slots[0].Count = 15;
        };
        var undo = await kiln.Run(() => Build.Undo(owner));
        items.AfterTick = null;
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Equal(15, items.Of(FakeBuildTable.LastPlaced).Slots[0].Count);

        var redo = await kiln.Run(() => Build.Redo(owner));            // it holds what the undo saw right after: removed
        Assert.Equal(1, redo!.PropsRemoved);
        var again = await kiln.Run(() => Build.Undo(owner));
        Assert.True(again!.Complete, again.Reason);
        Assert.Equal(15, items.Of(FakeBuildTable.LastPlaced).Slots[0].Count);
    }

    [Fact]
    public async Task Undo_and_redo_events_list_the_props_they_put_back_and_removed_by_the_id_each_had()
    {
        using var kiln = Start();
        const string owner = "player:95053";
        var x = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(95053)));   // entry 1 places x
        Assert.True(kiln.Run(() => Build.RemoveProp(x, Options(95053))));                         // entry 2 removes it

        var (undo2, putBack) = await Reverse(kiln, owner, redo: false);   // x comes back as y
        Assert.Equal(1, undo2!.PropsRestored);
        var y = FakeBuildTable.LastPlaced;
        Assert.NotEqual(x, y);
        Assert.Equal(new[] { y }, putBack.PropsPlaced);
        Assert.Empty(putBack.PropsRemoved);
        Assert.Equal(BuildEditKind.Undo, putBack.Kind);
        Assert.True(putBack.Changed);

        var (undo1, removed) = await Reverse(kiln, owner, redo: false);   // entry 1's undo removes y (it placed x)
        Assert.Equal(1, undo1!.PropsRemoved);
        Assert.Null(kiln.Run(() => Build.Prop(y)));
        Assert.Equal(new[] { y }, removed.PropsRemoved);
        Assert.Empty(removed.PropsPlaced);

        var (redo1, placedAgain) = await Reverse(kiln, owner, redo: true); // y comes back as z
        Assert.Equal(1, redo1!.PropsRestored);
        var z = FakeBuildTable.LastPlaced;
        Assert.Equal(new[] { z }, placedAgain.PropsPlaced);
        Assert.Empty(placedAgain.PropsRemoved);

        var (redo2, removedAgain) = await Reverse(kiln, owner, redo: true); // entry 2's redo removes z (it removed x)
        Assert.Equal(1, redo2!.PropsRemoved);
        Assert.Equal(new[] { z }, removedAgain.PropsRemoved);
        Assert.Empty(removedAgain.PropsPlaced);
    }

    [Fact]
    public async Task An_undo_lists_no_prop_it_did_not_remove()
    {
        using var kiln = Start();
        var gone = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(95054)));
        Assert.True(kiln.Run(() => Build.RemoveProp(gone, new BuildOptions { Journal = false })));  // already gone
        var (undo, e) = await Reverse(kiln, "player:95054", redo: false);
        Assert.Equal(0, undo!.PropsRemoved);
        Assert.Empty(e.PropsRemoved);  // before 0.2.0-dev.32.18: [gone]
        Assert.Empty(e.PropsPlaced);
        Assert.False(e.Changed);
    }
}
