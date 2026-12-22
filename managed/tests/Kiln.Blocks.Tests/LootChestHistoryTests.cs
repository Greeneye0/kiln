// SPDX-License-Identifier: MIT
// Loot chest policy edits in Build's history (LootChests.SetPolicy/ClearPolicy, since 0.2.0-dev.32.17): undo and redo put
// the policy back only where the chest still has the one the edit left; a failed or refused edit records nothing. The
// chests are LootFakeWorld's; the history is Build's own journal entry and reversal (no props here, so no game). Since
// 0.2.0-dev.32.18 a journaled removal of a chest records its policy too (LootChestHistory.Removing), so undo of the
// removal brings the chest back with it.
using Xunit;

namespace Kiln;

[Collection("loot chests")]
public sealed class LootChestHistoryTests
{
    private static readonly ItemId Scrap = new(0x1001), Lockpick = new(0x1002);
    private static readonly EntityId ChestA = new(2101), ChestB = new(2102), ChestC = new(2103), Alice = new(5);
    private static uint _actors = 93000;

    private readonly LootFakeWorld world = new();
    private readonly LootMemStore store;
    private readonly LootChestCore core;
    private readonly EntityId actor = new(Interlocked.Increment(ref _actors));
    private BuildOptions Options => new() { Actor = actor };
    private string Owner => $"player:{actor.Value}";

    public LootChestHistoryTests()
    {
        world.Catalog[Scrap.Value] = ("Material_Scrap", false);
        world.Catalog[Lockpick.Value] = ("Lockpick", false);
        world.Chests[ChestA.Value] = new LootFakeWorld.Chest();
        world.Chests[ChestB.Value] = new LootFakeWorld.Chest();
        store = new LootMemStore(world);
        core = new LootChestCore(world, store, new Random(7));
    }

    private static LootChestPolicy Loot(int count = 3, LootChestLock? lk = null) =>
        new() { Entries = [new LootChestEntry { Item = Scrap, CountMin = count }], Lock = lk };

    private static LootChestLock Pick(int amount = 1) => new() { Item = Lockpick, Amount = amount };

    private BuildTransaction Tx(EntityId? who = null) => new(new BuildOptions { Actor = who ?? actor, Label = "shaper chest" }, null);

    private LootChestResult Set(EntityId chest, LootChestPolicy policy, BuildOptions? o = null) =>
        LootChestHistory.Set(core, () => core, chest, policy, "m", o ?? Options);

    private LootChestResult Clear(EntityId chest, BuildOptions? o = null) => LootChestHistory.Clear(core, () => core, chest, o ?? Options);

    // An undo (or the redo of its inverse) as Build runs it: the entry's reversal to the end.
    private static UndoResult Reverse(JournalEntry entry, out JournalEntry inverse)
    {
        var r = new JournalReversal(entry);
        while (!r.Done) r.Step(int.MaxValue);
        inverse = r.Inverse;
        return r.Result;
    }

    private int CountOf(EntityId chest) => core.Get(chest)!.Policy.Entries![0].CountMin;

    [Fact]
    public void Undo_of_a_policy_edit_puts_the_old_policy_back_and_redo_the_new_one()
    {
        Assert.True(core.Set(ChestA, Loot(3), "m").Ok);
        var tx = Tx();
        Assert.True(Set(ChestA, Loot(5, Pick()), tx.Options).Ok);
        Assert.Equal(5, CountOf(ChestA));
        Assert.Single(tx.Entry.States);
        // what a chest does after the edit (its lock state, fills, timers) is not a change of its policy
        Assert.True(core.SetLocked(ChestA, false).Ok);

        var undo = Reverse(tx.Entry, out var inverse);
        Assert.True(undo.Complete, undo.Reason);
        Assert.Equal("", undo.Reason);
        Assert.Equal(3, CountOf(ChestA));
        Assert.Null(core.Get(ChestA)!.Policy.Lock);
        Assert.Equal("m", core.Get(ChestA)!.Owner);
        Assert.Contains("\"min\":3", store.Records[ChestA.Value]);
        Assert.Empty(world.Protections);

        var redo = Reverse(inverse, out var again);
        Assert.True(redo.Complete, redo.Reason);
        Assert.Equal(5, CountOf(ChestA));
        Assert.False(core.Get(ChestA)!.Locked);                 // as it was when it was undone
        Assert.Single(again.States);
    }

    [Fact]
    public void Undo_of_a_clear_puts_the_policy_back_with_its_lock_state_and_redo_clears_it_again()
    {
        Assert.True(core.Set(ChestA, Loot(lk: Pick()), "m").Ok);
        Assert.True(core.SetLocked(ChestA, false).Ok);        // unlocked (an admin's reset) before the clear
        Assert.True(core.Set(ChestB, Loot(lk: Pick(2)), "m").Ok);
        Assert.NotEqual(0u, world.ProtectionOf(ChestB));
        var tx = Tx();
        Assert.True(Clear(ChestA, tx.Options).Ok);
        Assert.True(Clear(ChestB, tx.Options).Ok);
        Assert.Null(core.Get(ChestA));
        Assert.Empty(store.Records);
        Assert.Empty(world.Protections);

        var undo = Reverse(tx.Entry, out var inverse);
        Assert.True(undo.Complete, undo.Reason);
        var a = core.Get(ChestA)!;
        Assert.False(a.Locked);                                  // as it was: unlocked
        Assert.NotNull(a.Policy.Lock);
        var b = core.Get(ChestB)!;
        Assert.True(b.Locked);                                   // as it was: locked, and held shut again
        Assert.Equal(2, b.Policy.Lock!.Amount);
        Assert.NotEqual(0u, world.ProtectionOf(ChestB));
        Assert.Equal(2, store.Records.Count);

        var redo = Reverse(inverse, out _);
        Assert.True(redo.Complete, redo.Reason);
        Assert.Null(core.Get(ChestA));
        Assert.Null(core.Get(ChestB));
        Assert.Empty(store.Records);
        Assert.Empty(world.Protections);
    }

    [Fact]
    public void Undo_of_a_first_policy_takes_it_off_again()
    {
        var tx = Tx();
        Assert.True(Set(ChestA, Loot(), tx.Options).Ok);
        var undo = Reverse(tx.Entry, out var inverse);
        Assert.True(undo.Complete, undo.Reason);
        Assert.Null(core.Get(ChestA));
        Assert.Empty(store.Records);
        Assert.True(Reverse(inverse, out _).Complete);
        Assert.Equal(3, CountOf(ChestA));
    }

    [Fact]
    public void A_policy_changed_since_is_left_alone_and_the_undo_says_so()
    {
        var tx = Tx();
        Assert.True(Set(ChestA, Loot(5), tx.Options).Ok);
        Assert.True(core.Set(ChestA, Loot(7), "other").Ok);     // another mod's later edit wins
        var undo = Reverse(tx.Entry, out var inverse);
        Assert.False(undo.Complete);
        Assert.Contains("a loot chest's policy changed since and was left alone", undo.Reason);
        Assert.Equal(7, CountOf(ChestA));
        Assert.False(inverse.HasContent);                        // nothing restored: nothing to redo
    }

    [Fact]
    public void A_chest_with_a_payment_in_flight_is_left_alone()
    {
        world.Instant = false;
        var tx = Tx();
        Assert.True(Set(ChestA, Loot(lk: Pick(2)), tx.Options).Ok);
        world.Held[(Alice.Value, Lockpick.Value)] = 5;
        Assert.True(core.Press(ChestA, Alice, world.ProtectionOf(ChestA)));
        var undo = Reverse(tx.Entry, out var inverse);
        Assert.False(undo.Complete);
        Assert.Contains("busy", undo.Reason);
        Assert.NotNull(core.Get(ChestA)!.Policy.Lock);
        Assert.False(inverse.HasContent);
    }

    [Fact]
    public void A_failed_or_refused_edit_records_nothing()
    {
        var tx = Tx();
        Assert.Equal(LootChestStatus.NotAChest, Set(new EntityId(3000), Loot(), tx.Options).Status);
        Assert.Equal(LootChestStatus.NoPolicy, Clear(ChestB, tx.Options).Status);
        Assert.Throws<ArgumentException>(() => Set(ChestA, new LootChestPolicy { Rolls = 0 }, tx.Options));
        store.Persistent = false;
        Assert.Equal(LootChestStatus.NotPersistent, Set(ChestA, Loot(), tx.Options).Status);
        Assert.False(tx.Entry.HasContent);
        // on their own (no transaction): no history entry either
        Assert.Equal(LootChestStatus.NotAChest, Set(new EntityId(3000), Loot()).Status);
        Assert.Empty(Build.History(Owner));
    }

    [Fact]
    public void A_policy_edit_without_a_transaction_is_its_own_history_entry()
    {
        Assert.True(Set(ChestA, Loot()).Ok);
        Assert.True(Clear(ChestA, new BuildOptions { Actor = actor, Label = "clear vault" }).Ok);
        var history = Build.History(Owner);
        Assert.Equal(2, history.Count);
        Assert.Equal((BuildEditKind.State, "clear vault"), (history[0].Kind, history[0].Label));
        Assert.Equal((BuildEditKind.State, "loot chest policy"), (history[1].Kind, history[1].Label));
        // Journal=false is the plain Set: nothing recorded
        Assert.True(Set(ChestB, Loot(), new BuildOptions { Actor = actor, Journal = false }).Ok);
        Assert.Equal(2, Build.History(Owner).Count);
    }

    [Fact]
    public void A_transaction_of_another_actor_throws_before_the_chest_changes()
    {
        var tx = Tx(new EntityId(93999));
        Assert.Throws<InvalidOperationException>(() => Set(ChestA, Loot(), new BuildOptions { Actor = actor, Transaction = tx }));
        Assert.Throws<ArgumentException>(() => Set(ChestA, Loot(), new BuildOptions { Actor = new EntityId(93999), Transaction = tx, Journal = false }));
        Assert.Null(core.Get(ChestA));
        Assert.False(tx.Entry.HasContent);
    }

    [Fact]
    public void A_policy_goes_back_onto_the_chest_an_undo_put_back_and_a_gone_chest_waits()
    {
        Assert.True(core.Set(ChestA, Loot(4), "m").Ok);
        var tx = Tx();
        Assert.True(Clear(ChestA, tx.Options).Ok);
        var patch = Assert.Single(tx.Entry.States);
        world.Chests.Remove(ChestA.Value);                       // the chest was removed too
        var gone = patch.Reverse(ChestA, fresh: false);
        Assert.True(gone.Gone);
        Assert.Null(core.Get(ChestA));
        world.Chests[ChestC.Value] = new LootFakeWorld.Chest();  // ... and an undo put it back as a new entity
        var back = patch.Reverse(ChestC, fresh: true);
        Assert.Null(back.Why);
        Assert.Equal(4, CountOf(ChestC));
        Assert.Equal(ChestC, back.Inverse!.Entity);
    }

    // Review fix 1: several policy edits on a chest that the reversal put back under a new identity all go back, newest
    // first; only the first one meets a chest with no policy yet.
    [Fact]
    public void Several_policy_edits_go_back_onto_the_chest_a_reversal_put_back()
    {
        EntityId d = new(2301), e = new(2303);
        world.Chests[d.Value] = new LootFakeWorld.Chest();
        var tx = Tx();
        Assert.True(Set(d, Loot(4), tx.Options).Ok);
        Assert.True(Set(d, Loot(6, Pick()), tx.Options).Ok);
        Assert.Equal(2, tx.Entry.States.Count);
        var undo = Reverse(tx.Entry, out var inverse);            // both policies off (the chest's removal is Build's)
        Assert.True(undo.Complete, undo.Reason);
        Assert.Null(core.Get(d));

        world.Chests.Remove(d.Value);                             // the undo removed the chest...
        world.Chests[e.Value] = new LootFakeWorld.Chest();        // ...and the redo put it back as e
        var redo = new JournalEntry(BuildEditKind.Transaction, Owner);
        var why = new List<string>();
        var states = new JournalStateReversal(inverse, redo, why.Add);
        states.Before();                                          // d is gone: both wait for the props
        states.PutBack(d, e);
        states.After();
        Assert.Empty(why);
        Assert.Equal(6, CountOf(e));
        Assert.Equal(1, core.Get(e)!.Policy.Lock!.Amount);
        Assert.Equal(2, redo.States.Count);
    }

    // A journaled removal of ChestA as Build records it (Build.RemovePropCore): the policy read before the chest goes, then
    // the chest gone. Build puts the chest back as another entity; JournalStateReversal is told so (PutBack).
    private JournalEntry RemoveChestA()
    {
        var entry = new JournalEntry(BuildEditKind.RemoveProp, Owner);
        if (LootChestHistory.Removing(core, () => core, ChestA) is { } patch) entry.States.Add(patch);
        world.Chests.Remove(ChestA.Value);
        return entry;
    }

    private static (JournalEntry Inverse, List<string> Why) PutBack(JournalEntry entry, EntityId was, EntityId now)
    {
        var inverse = new JournalEntry(entry.Kind, entry.Owner);
        var why = new List<string>();
        var states = new JournalStateReversal(entry, inverse, why.Add);
        states.Before();          // the chest is gone: its policy waits for the props
        states.PutBack(was, now);
        states.After();
        return (inverse, why);
    }

    [Fact]
    public void Undo_of_a_chests_removal_puts_its_policy_and_lock_state_on_the_chest_it_brings_back_and_redo_takes_it_off()
    {
        Assert.True(core.Set(ChestA, Loot(4, Pick(2)), "m").Ok);
        Assert.True(core.SetLocked(ChestA, false).Ok);            // opened before the removal
        var entry = RemoveChestA();
        Assert.Single(entry.States);
        core.Tick(check: true);                                   // the next check drops the gone chest's record
        Assert.Null(core.Get(ChestA));

        world.Chests[ChestC.Value] = new LootFakeWorld.Chest();   // the undo put it back as ChestC
        var (inverse, why) = PutBack(entry, ChestA, ChestC);
        Assert.Empty(why);
        var back = core.Get(ChestC)!;
        Assert.Equal(4, back.Policy.Entries![0].CountMin);
        Assert.Equal(2, back.Policy.Lock!.Amount);
        Assert.Equal("m", back.Owner);
        Assert.False(back.Locked);                                // as it was: open
        Assert.True(store.Records.ContainsKey(ChestC.Value));

        // redo: the policy comes off before the chest is removed again (Build's reversal runs states before props)
        var redo = Reverse(inverse, out var again);
        Assert.True(redo.Complete, redo.Reason);
        Assert.Null(core.Get(ChestC));
        Assert.False(store.Records.ContainsKey(ChestC.Value));
        Assert.Single(again.States);
    }

    [Fact]
    public void A_chest_without_a_policy_records_nothing_when_removed()
    {
        Assert.Null(LootChestHistory.Removing(core, () => core, ChestB));
        Assert.Null(LootChestHistory.Removing(null, () => null, ChestB));  // loot chests not started
    }

    [Fact]
    public void A_policy_given_to_the_brought_back_chest_since_is_left_alone()
    {
        Assert.True(core.Set(ChestA, Loot(4), "m").Ok);
        var entry = RemoveChestA();
        var brought = new EntityId(2402);
        world.Chests[brought.Value] = new LootFakeWorld.Chest();
        Assert.True(core.Set(brought, Loot(9), "other").Ok);      // something set one on the new chest first
        var (inverse, why) = PutBack(entry, ChestA, brought);
        Assert.Contains("a loot chest's policy changed since and was left alone", why);
        Assert.Equal(9, CountOf(brought));
        Assert.Empty(inverse.States);
    }

    [Fact]
    public void Loot_chests_register_the_removal_snapshot_with_builds_history_when_they_start()
    {
        Assert.True(core.Set(ChestA, Loot(4), "m").Ok);
        var json = core.Snapshot(ChestA);
        var saved = ServiceEntityData.Store;
        ServiceEntityData.Store = null;                           // no records of other tests handed over
        var live = LootChestRuntime.StartForTests(world);
        try
        {
            live.Loaded(ChestA, json);
            var patch = Assert.Single(JournalStates.Removing(ChestA)!);
            Assert.IsType<LootChestPatch>(patch);
            Assert.Equal(ChestA, patch.Entity);
            Assert.Null(JournalStates.Removing(ChestB));
        }
        finally
        {
            LootChestRuntime.ResetForTests();
            ServiceEntityData.Store = saved;
        }
    }
}
