// SPDX-License-Identifier: MIT
// Kiln's item ids, the parked ones (kiln#247 follow-up): a mod that keys its data only by ItemUid declares no InstanceKey, so
// InstanceData.Parked<T> has nothing to list for it. InstanceData.ParkedUids lists the records that hold an id, ClaimUid puts
// one on a live item and DiscardUid drops it, by the rules of the admin's /instances claim and discard (same store code).
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

public sealed partial class ItemUidTests
{
    private static IReadOnlyList<ParkedItemUid> ParkedIds() => InstanceData.ParkedUids();

    private static ParkedItemUid ParkedId(ItemUid uid) => Assert.Single(ParkedIds(), p => p.Uid == uid);

    private static string Text(ItemUidClaimResult r) => r.Reason ?? "";

    /// <summary>A damaged save: chest A's record carries chest B's id, so one item keeps it and the other copy is set aside.
    /// Returns the carrier's chest, the other chest, the set-aside copy's entry and the shared id.</summary>
    private (EntityId CarrierChest, EntityId OtherChest, ParkedItemUid Copy, ItemUid Shared) DuplicatedId()
    {
        var w = _h.World;
        w.Chest(ChestTemplate, A);
        w.Chest(ChestTemplate, B);
        var u1 = Uid(w.Give(w.HolderAt(ChestTemplate, A), 3, Sword));
        Uid(w.Give(w.HolderAt(ChestTemplate, B), 3, Sword));
        _h.Save(1);
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()), tick: false);
        foreach (var r in Store.Instances.Holders.SelectMany(h => h.Records))
            r.Values.ByMod[InstanceStore.UidOwner][InstanceStore.UidKeyName].Json = InstanceStore.UidJson(u1.Value);
        _h.Tick();
        w = _h.World;
        var carrier = Find(u1)!.Value;
        var carrierChest = w.HolderAt(ChestTemplate, w.At(w.HolderAt(ChestTemplate, A), 3) == carrier ? A : B);
        var otherChest = w.HolderAt(ChestTemplate, carrierChest == w.HolderAt(ChestTemplate, A) ? B : A);
        _uids.Clear();
        return (carrierChest, otherChest, ParkedId(u1), u1);
    }

    [Fact]
    public void A_mod_with_no_key_of_its_own_lists_the_ids_that_wait_or_are_set_aside_and_nothing_else()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        // three identical swords moved where Kiln did not see it: two with ids (one also with the mod's kills), one with kills only
        var a = w.Give(chest, 4, Sword);
        var b = w.Give(chest, 5, Sword);
        var c = w.Give(chest, 6, Sword);
        var live = w.Give(chest, 9, Rec.Of(Rec.Bow));
        _h.Tag(b, 3);
        _h.Tag(c, 4);
        var two = Uid(a);
        var three = Uid(b);
        var own = Uid(live);
        _h.Save(1);
        var snap = w.SaveGame();
        _h.Restart(2, FakeInstanceWorld.Load(new FakeInstanceWorld.Snapshot(
            [(snap.World[0].Holder, [(4, Sword), (7, Sword), (8, Sword), (9, Rec.Of(Rec.Bow))])], [])));

        var parked = ParkedIds();                        // no mod is the caller: the list is Kiln's, not a key's
        Assert.Equal(new HashSet<ItemUid> { two, three }, parked.Select(p => p.Uid).ToHashSet());
        Assert.DoesNotContain(parked, p => p.Uid == own);             // an item that carries its id is not parked
        Assert.All(parked, p =>
        {
            Assert.Equal(ParkedState.SetAside, p.State);
            Assert.Equal(Rec.Sword, p.Item);
            Assert.Equal(16, p.RecordId.Length);
            Assert.False(string.IsNullOrWhiteSpace(p.Reason));
            Assert.False(string.IsNullOrWhiteSpace(p.Holder));
            Assert.True(p.Character.IsNone);
            Assert.Contains(p.Uid.ToString(), p.ToString());
        });
        Assert.Equal([4, 5], parked.OrderBy(p => p.FlatSlot).Select(p => p.FlatSlot));
        Assert.Equal([3, 4], _h.Parked().Select(p => p.Value!.Count).Order());   // the mod's own list: its two records with kills
        Assert.DoesNotContain(parked, p => p.RecordId == _h.Parked().Single(k => k.Value!.Count == 4).RecordId);   // the kills-only one holds no id
        Assert.Equal(parked.Select(p => p.RecordId).ToHashSet(),
            Store.Instances.Holders.SelectMany(h => h.Records).Where(r => InstanceStore.UidIn(r.Values) is not null).Select(r => r.Id).ToHashSet());
    }

    [Fact]
    public void An_id_that_waits_for_its_chest_is_listed_as_waiting_and_can_be_claimed_by_another_item()
    {
        var w = _h.World;
        var a = w.Chest(ChestTemplate, A);
        var b = w.Chest(ChestTemplate, B);
        var id = Uid(w.Give(a, 3, Sword));
        var target = w.Give(b, 1, Sword);
        _h.Save(1);
        Assert.Empty(ParkedIds());
        var area = w.Unload(a);
        var waiting = Assert.Single(ParkedIds());
        Assert.Equal((id, ParkedState.Waiting, 3, Rec.Sword), (waiting.Uid, waiting.State, waiting.FlatSlot, waiting.Item));
        Assert.Null(Find(id));
        _uids.Clear();

        var result = InstanceData.ClaimUid(waiting, target);   // a waiting id can be claimed too
        Assert.True(result.Ok, result.ToString());
        Assert.Equal((id, target, waiting.RecordId), (result.Uid, result.Item, result.RecordId));
        Assert.Equal(target, Find(id));
        Assert.Empty(ParkedIds());
        var again = w.Reload(area);                            // its old chest comes back: the id is not on its old item
        _h.Tick();
        Assert.Null(TryUid(w.At(again, 3)));
        Assert.Equal(target, Find(id));
    }

    [Fact]
    public void ClaimUid_puts_a_set_aside_id_on_the_item_posts_the_event_and_the_id_stays_across_a_restart()
    {
        var (at4, at6, two, three) = SetAside(tag: false);
        _uids.Clear();
        _h.Events.Clear();
        var entry = ParkedId(three);
        var result = TestMods.As(_h.Mod, () => InstanceData.ClaimUid(entry, at6));
        Assert.True(result.Ok, result.ToString());
        Assert.Null(result.Reason);
        Assert.Equal((three, at6, entry.RecordId), (result.Uid, result.Item, result.RecordId));
        Assert.Equal(three, TryUid(at6));
        Assert.Equal(at6, Find(three));
        Assert.Null(TryUid(at4));                                // the other one stays set aside
        Assert.Equal([two], ParkedIds().Select(p => p.Uid));      // and the claimed one is no longer parked
        var restored = Assert.Single(Of<ItemUidRestoredEvent>());
        Assert.Equal((three, at6, InstanceMatch.Claimed), (restored.Uid, restored.Item, restored.Match));
        Assert.Contains("claimed by sword-mod", restored.Detail);
        Assert.Empty(Of<ItemUidLostEvent>());
        Assert.Empty(_h.Events.OfType<InstanceDataRestoredEvent>());   // Kiln's owner is never named to a mod's data handlers

        _h.Save(3);
        _h.Restart(3, FakeInstanceWorld.Load(_h.World.SaveGame()));
        var holder = _h.World.HolderAt(ChestTemplate, A);
        Assert.Equal(three, TryUid(_h.World.At(holder, 6)));     // the next save carries it on the item ...
        Assert.Equal([two], ParkedIds().Select(p => p.Uid));      // ... and the claimed record is gone
    }

    [Fact]
    public void ClaimUid_without_a_mod_as_the_caller_names_a_mod_in_the_event()
    {
        var (_, at6, _, three) = SetAside(tag: false);
        _uids.Clear();
        Assert.True(InstanceData.ClaimUid(ParkedId(three), at6).Ok);
        Assert.Contains("claimed by a mod", Assert.Single(Of<ItemUidRestoredEvent>()).Detail);
    }

    [Fact]
    public void ClaimUid_moves_only_the_id_and_leaves_the_mods_values_of_the_record_parked()
    {
        var (_, at6, _, three) = SetAside(tag: true);            // the records hold the id and the mod's kills
        var kills = _h.Parked().Single(p => p.Value!.Count == 3);
        Assert.True(InstanceData.ClaimUid(ParkedId(three), at6).Ok);
        Assert.Equal(three, TryUid(at6));
        Assert.Null(_h.Count(at6));                               // the kills did not move
        var left = _h.Parked().Single(p => p.RecordId == kills.RecordId);
        Assert.Equal(3, left.Value!.Count);                       // still parked, for the mod that owns them
        Assert.DoesNotContain(ParkedIds(), p => p.RecordId == kills.RecordId);
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Claim(left, at6)).Ok);   // that mod's own claim, as before
        Assert.Equal(3, _h.Count(at6));
        Assert.Equal(three, TryUid(at6));                         // and the id stays where it was put
    }

    [Fact]
    public void ClaimUid_refuses_an_item_that_has_an_id_of_its_own_and_nothing_moves()
    {
        var (at4, _, two, _) = SetAside(tag: false);
        var own = Uid(at4);
        _uids.Clear();
        var result = InstanceData.ClaimUid(ParkedId(two), at4);
        Assert.False(result.Ok);
        Assert.Contains("an item id of its own already", Text(result));
        Assert.Equal(own, TryUid(at4));
        Assert.Null(Find(two));
        Assert.Equal(2, ParkedIds().Count);                       // the id stays parked
        Assert.Empty(Of<ItemUidRestoredEvent>());
        Assert.StartsWith("item id ", result.ToString());
        Assert.Contains("not claimed", result.ToString());
    }

    [Fact]
    public void ClaimUid_does_not_take_an_id_a_live_item_carries_a_damaged_saves_duplicate()
    {
        var (_, _, copy, shared) = DuplicatedId();
        var third = _h.World.Give(_h.World.Chest(ChestTemplate, new WorldPosition(30, 0, 10)), 1, Rec.Of(Rec.Ring));
        var carrier = Find(shared)!.Value;
        var result = InstanceData.ClaimUid(copy, third);
        Assert.False(result.Ok);
        Assert.Contains("is on another item now", Text(result));
        Assert.Contains(carrier.ToString(), Text(result));
        Assert.Equal(carrier, Find(shared));                      // never on two items
        Assert.Null(TryUid(third));
        Assert.Equal(shared, Assert.Single(ParkedIds()).Uid);     // the copy stays set aside
        Assert.Empty(Of<ItemUidRestoredEvent>());
    }

    [Fact]
    public void ClaimUid_does_not_take_an_id_while_its_own_record_waits_for_its_item()
    {
        var (carrierChest, otherChest, copy, shared) = DuplicatedId();
        var w = _h.World;
        var target = w.At(otherChest, 3);                         // an item with no id (the copy's own, set aside)
        var area = w.Unload(carrierChest);                        // the carrier leaves with its chest: its record waits with the id
        Assert.Null(Find(shared));
        Assert.Equal(2, ParkedIds().Count);                       // the waiting record and the set-aside copy
        var result = InstanceData.ClaimUid(copy, target);
        Assert.False(result.Ok);
        Assert.Contains("waits for its own item", Text(result));
        Assert.Null(TryUid(target));
        var back = w.Reload(area);                                // it comes back: the id is on its own item again
        _h.Tick();
        Assert.Equal(w.At(back, 3), Find(shared));
        Assert.Equal(shared, TryUid(w.At(back, 3)));
        Assert.Null(TryUid(target));
    }

    [Fact]
    public void ClaimUid_does_not_take_an_id_while_an_item_that_carries_it_is_still_being_decided()
    {
        var (at4, _, two, _) = SetAside(tag: false);
        var w = _h.World;
        var player = w.Join(Hero);
        _h.Tick();
        var bow = w.Give(player, 10, Rec.Of(Rec.Bow));
        var carried = Uid(bow);
        _h.Tick();
        var copy = ParkedId(two);
        // a damaged save: the set-aside record holds the id the player's item carries
        Store.Instances.Holders.SelectMany(h => h.Records).Single(r => r.Id == copy.RecordId)
            .Values.ByMod[InstanceStore.UidOwner][InstanceStore.UidKeyName].Json = InstanceStore.UidJson(carried.Value);
        copy = ParkedId(carried);
        Assert.Contains("is on another item now", Text(InstanceData.ClaimUid(copy, at4)));
        w.Destroy(bow);                                           // gone from the inventory: destroyed, or the player leaves; not decided yet
        Assert.Null(Find(carried));
        _uids.Clear();
        Assert.Equal(2, ParkedIds().Count(p => p.Uid == carried));   // the set-aside copy, and the item being decided
        var refused = InstanceData.ClaimUid(copy, at4);
        Assert.False(refused.Ok);
        Assert.Contains("waits for its own item", Text(refused));
        Assert.Contains("not decided yet", Text(refused));
        Assert.Null(TryUid(at4));
        Assert.Empty(Of<ItemUidRestoredEvent>());
    }

    [Fact]
    public void ClaimUid_and_DiscardUid_refuse_an_entry_still_being_decided_a_stale_one_and_a_bad_item()
    {
        var (at4, at6, two, three) = SetAside(tag: false);
        var w = _h.World;
        var player = w.Join(Hero);
        _h.Tick();
        var bow = w.Give(player, 10, Rec.Of(Rec.Bow));
        var carried = Uid(bow);
        _h.Tick();
        w.Destroy(bow);
        var deciding = ParkedId(carried);                         // listed (waiting) but no saved record yet
        Assert.Equal(ParkedState.Waiting, deciding.State);
        Assert.Equal(Hero, deciding.Character);
        Assert.Throws<ArgumentException>(() => InstanceData.ClaimUid(deciding, at4));
        Assert.Throws<ArgumentException>(() => InstanceData.DiscardUid(deciding));

        var entry = ParkedId(three);
        Assert.Throws<ArgumentNullException>(() => InstanceData.ClaimUid(null!, at6));
        Assert.Throws<ArgumentNullException>(() => InstanceData.DiscardUid(null!));
        Assert.Throws<ArgumentException>(() => InstanceData.ClaimUid(entry, ItemInstanceRef.None));
        Assert.Throws<ArgumentException>(() => InstanceData.ClaimUid(entry, new ItemInstanceRef(EntityRef.None, Rec.Sword)));
        Assert.Throws<ArgumentException>(() => InstanceData.ClaimUid(entry, new ItemInstanceRef(new EntityRef(at6.Entity.Id, 0), Rec.Sword)));
        Assert.Single(ParkedIds(), p => p.Uid == carried);       // the refused calls moved nothing
        Assert.Contains(ParkedIds(), p => p.Uid == three);
        Assert.Null(TryUid(at6));

        Assert.True(InstanceData.ClaimUid(entry, at6).Ok);
        var again = Assert.Throws<ArgumentException>(() => InstanceData.ClaimUid(entry, at4));   // claimed since: no longer parked
        Assert.Contains("no longer holds", again.Message);
        Assert.False(InstanceData.DiscardUid(entry));            // like Discard<T>: false for an entry that is not parked any more
        Assert.Equal(three, TryUid(at6));
        Assert.Contains(ParkedIds(), p => p.Uid == two);
    }

    // R6 (DECISIONS "Late calls R6", rule (b)): code Kiln runs for a mod as it unloads (the retired instance on the thread)
    // gets ClaimUid's 0.2.0-dev.33.23 checks and their throws, then moves nothing, logged once: the id stays parked for a
    // later claim (33.23 moved it, by the gone mod). Code of the gone mod with no mod on the thread (its own thread, a timer,
    // an await) makes no check and does nothing (before 1.0 it moved the id as Kiln's own call).
    [Fact]
    public void The_retired_instances_ClaimUid_gets_33_23s_checks_and_then_moves_nothing()
    {
        var (_, at6, _, three) = SetAside(tag: false);
        _uids.Clear();
        _h.Events.Clear();
        var old = TestMods.Create("late-claimer");
        var entry = ParkedId(three);
        var thrown = new List<string>();
        var answers = new List<string>();
        TestKit.LateCalls.LateCall(old, () =>
        {
            try { InstanceData.ClaimUid(entry, ItemInstanceRef.None); }
            catch (ArgumentException e) { lock (thrown) thrown.Add(e.GetType().Name); }
            var claim = InstanceData.ClaimUid(entry, at6);
            lock (answers) answers.Add($"{claim.Ok} {claim.Item.IsNone}");
        }, () => (string.Join(",", ParkedIds().Select(p => p.Uid.Value).Order()), TryUid(at6), Store.Instances.LiveOf(at6) is null));
        Assert.Equal(["ArgumentException", "ArgumentException"], thrown);  // the retired instance, on the tick and on a worker
        Assert.Equal(["False True", "False True", "False True"], answers);
        Assert.Contains(ParkedIds(), p => p.Uid == three);
        Assert.Null(TryUid(at6));
        Assert.Empty(Of<ItemUidRestoredEvent>());
        Assert.Empty(Of<ItemUidLostEvent>());
    }

    // What a mod drops in its own clean-up stays dropped, as on 33.23: DiscardUid acts for the retired instance, after its
    // checks. Once a reload of the mod runs, the id is that load's business: the old instance drops nothing. A late call
    // (no mod on the thread) drops nothing either.
    [Fact]
    public void A_mods_own_clean_up_still_drops_a_parked_id_until_a_reload_runs()
    {
        var (_, at6, two, three) = SetAside(tag: false);
        _uids.Clear();
        _h.Events.Clear();
        var old = TestMods.Create("late-dropper");
        var entry = ParkedId(three);
        TestKit.LateCalls.LateCall(old, () => Assert.False(InstanceData.DiscardUid(entry)),
            () => string.Join(",", ParkedIds().Select(p => p.Uid.Value).Order()), TestKit.LateCallShapes.NullUnderFlow,
            static _ => false);
        var thrown = new List<string>();
        TestMods.As(old, () =>
        {
            try { InstanceData.DiscardUid(null!); }
            catch (ArgumentNullException) { thrown.Add("null"); }
            Assert.True(InstanceData.DiscardUid(entry));
            Assert.False(InstanceData.DiscardUid(entry));   // not parked any more
            return 0;
        });
        Assert.Equal(["null"], thrown);
        Assert.Equal(three, Assert.Single(Of<ItemUidLostEvent>()).Uid);
        Assert.DoesNotContain(ParkedIds(), p => p.Uid == three);

        var next = TestMods.Create("late-dropper");          // a reload
        ModContext.TrackLive(next);                          // (as the host tracks every instance it makes)
        var other = ParkedId(two);
        TestMods.As(old, () =>
        {
            Assert.False(InstanceData.DiscardUid(other));
            return 0;
        });
        next.Retire();
        TestMods.As(old, () =>
        {
            Assert.False(InstanceData.DiscardUid(other));   // also once that load has unloaded
            return 0;
        });
        Assert.Contains(ParkedIds(), p => p.Uid == two);
        Assert.Single(Of<ItemUidLostEvent>());
        Assert.Null(TryUid(at6));
    }

    [Fact]
    public void ClaimUid_onto_a_destroyed_item_is_refused_as_stale()
    {
        var (at4, _, two, _) = SetAside(tag: false);
        var entry = ParkedId(two);
        _h.World.Destroy(at4, seen: false);
        Assert.Throws<ArgumentException>(() => InstanceData.ClaimUid(entry, at4));
        Assert.Contains(ParkedIds(), p => p.Uid == two);
    }

    [Fact]
    public void DiscardUid_drops_a_set_aside_id_for_good_posts_the_event_and_keeps_the_mods_values()
    {
        var (at4, at6, two, three) = SetAside(tag: true);
        _h.Events.Clear();
        _uids.Clear();
        var entry = ParkedId(two);
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.DiscardUid(entry)));
        var lost = Assert.Single(Of<ItemUidLostEvent>());
        Assert.Equal((two, InstanceLossReason.Discarded, Rec.Sword), (lost.Uid, lost.Reason, lost.Item));
        Assert.Contains("discarded by sword-mod", lost.Detail);
        Assert.Equal([three], ParkedIds().Select(p => p.Uid));
        Assert.Empty(_h.Events.OfType<InstanceDataLostEvent>());   // Kiln's owner is never named to a mod's data handlers
        Assert.Equal(2, _h.Parked().Count);                       // the record still holds the mod's kills
        Assert.False(InstanceData.DiscardUid(entry));             // not parked any more
        Assert.Null(TryUid(at4));
        Assert.Null(TryUid(at6));
        Assert.Throws<ArgumentException>(() => InstanceData.ClaimUid(entry, at4));
        var drawn = Uid(at4);                                     // asked now: a new id, never the dropped one
        Assert.NotEqual(two, drawn);

        _h.Save(3);
        _h.Restart(3, FakeInstanceWorld.Load(_h.World.SaveGame()));
        Assert.DoesNotContain(ParkedIds(), p => p.Uid == two);    // gone from the next generation too
    }

    [Fact]
    public void DiscardUid_of_a_damaged_saves_copy_drops_the_copy_but_reports_no_loss_while_a_live_item_carries_the_id()
    {
        var (_, _, copy, shared) = DuplicatedId();
        var carrier = Find(shared)!.Value;
        Assert.True(InstanceData.DiscardUid(copy));               // the set-aside copy goes ...
        Assert.Empty(Of<ItemUidLostEvent>());                     // ... but the id is not lost: a mod must not drop its data
        Assert.Equal(carrier, Find(shared));
        Assert.Equal(shared, TryUid(carrier));
        Assert.Empty(ParkedIds());
    }

    [Fact]
    public void DiscardUid_of_a_damaged_saves_copy_reports_no_loss_while_the_certain_record_waits_with_the_id()
    {
        var (carrierChest, _, copy, shared) = DuplicatedId();
        var w = _h.World;
        var area = w.Unload(carrierChest);                        // the carrier leaves with its chest: its record waits with the id
        Assert.Null(Find(shared));
        _uids.Clear();
        Assert.True(InstanceData.DiscardUid(copy));
        Assert.Empty(Of<ItemUidLostEvent>());
        Assert.Single(ParkedIds(), p => p.Uid == shared && p.State == ParkedState.Waiting);
        var back = w.Reload(area);                                // it comes back with the id
        _h.Tick();
        Assert.Equal(w.At(back, 3), Find(shared));
    }

    [Fact]
    public void A_snapshot_from_before_a_restart_touches_nothing_in_the_next_session()
    {
        var (_, at6, _, three) = SetAside(tag: false);
        var old = ParkedId(three);
        _h.Save(3);
        _h.Restart(3, FakeInstanceWorld.Load(_h.World.SaveGame()));
        var now = ParkedId(three);                                // the same record, read again from the save
        Assert.Equal(old.RecordId, now.RecordId);
        var at6Now = _h.World.At(_h.World.HolderAt(ChestTemplate, A), 6);
        _uids.Clear();
        Assert.Throws<ArgumentException>(() => InstanceData.ClaimUid(old, at6Now));
        Assert.False(InstanceData.DiscardUid(old));
        Assert.Empty(_uids);
        Assert.Null(TryUid(at6Now));
        Assert.Equal(now.RecordId, ParkedId(three).RecordId);     // the new session's record is untouched
        Assert.True(InstanceData.ClaimUid(now, at6Now).Ok);
        _ = at6;
    }

    [Fact]
    public void DiscardUid_of_a_record_that_holds_only_an_id_removes_the_record()
    {
        var (_, _, two, three) = SetAside(tag: false);
        _uids.Clear();
        var entry = ParkedId(two);
        Assert.True(InstanceData.DiscardUid(entry));
        Assert.DoesNotContain(Store.Instances.Holders.SelectMany(h => h.Records), r => r.Id == entry.RecordId);
        Assert.Equal([three], ParkedIds().Select(p => p.Uid));
        Assert.Equal(InstanceLossReason.Discarded, Assert.Single(Of<ItemUidLostEvent>()).Reason);
    }

    [Fact]
    public void The_parked_id_calls_refuse_on_a_game_client_without_a_world_and_with_the_item_source_off()
    {
        var (_, at6, _, three) = SetAside(tag: false);
        var entry = ParkedId(three);
        InstanceData.JoinedClientOverride = () => true;
        foreach (var call in new Action[] { () => InstanceData.ParkedUids(), () => InstanceData.ClaimUid(entry, at6), () => InstanceData.DiscardUid(entry) })
        {
            var e = Assert.Throws<KilnUnavailableException>(call);
            Assert.Equal(InstanceStore.Capability, e.Capability);
            Assert.Contains("item ids are the server's", e.Message);
        }
        InstanceData.JoinedClientOverride = null;
        _h.World.Off = true;
        foreach (var call in new Action[] { () => InstanceData.ParkedUids(), () => InstanceData.ClaimUid(entry, at6), () => InstanceData.DiscardUid(entry) })
            Assert.Equal(InstanceStore.Capability, Assert.Throws<KilnUnavailableException>(call).Capability);
        _h.World.Off = false;
        Assert.Contains(ParkedIds(), p => p.Uid == three);        // nothing happened meanwhile
    }

    [Fact]
    public void The_admin_command_and_the_calls_share_one_claim_and_one_discard()
    {
        _ = typeof(Commands).Assembly;
        Commands.Unregister(InstanceCommand.Name);
        InstanceCommand.ResetForTests();
        Assert.True(InstanceCommand.TryRegister(final: true));
        var (at4, at6, two, three) = SetAside(tag: false);
        var holder = _h.World.HolderAt(ChestTemplate, A);
        Uid(at4);
        var records = ParkedIds().ToDictionary(p => p.Uid, p => p.RecordId);

        // the same refusal, in the admin's words and the call's
        var api = InstanceData.ClaimUid(ParkedId(two), at4);
        var admin = Commands.Execute(CommandSource.Console, $"/instances claim {records[two]} {holder.Value} 4");
        Assert.False(api.Ok);
        Assert.Contains(Text(api), string.Join(" ", admin.Output.Append(admin.Error ?? "")));

        // a claim by the call, then the admin's discard of the other one: both through the store's one code
        _uids.Clear();
        Assert.True(InstanceData.ClaimUid(ParkedId(three), at6).Ok);
        var viaCall = Assert.Single(Of<ItemUidRestoredEvent>());
        var discard = Commands.Execute(CommandSource.Console, $"/instances discard {records[two]}");
        Assert.True(discard.Ok, discard.Text);
        Assert.Contains(Of<ItemUidLostEvent>(), e => e.Uid == two && e.Reason == InstanceLossReason.Discarded);
        Assert.Equal((three, at6, InstanceMatch.Claimed), (viaCall.Uid, viaCall.Item, viaCall.Match));
        Assert.Empty(ParkedIds());
    }

    [Fact]
    public void The_admin_claim_of_a_record_with_values_and_an_id_still_moves_both()
    {
        _ = typeof(Commands).Assembly;
        Commands.Unregister(InstanceCommand.Name);
        InstanceCommand.ResetForTests();
        Assert.True(InstanceCommand.TryRegister(final: true));
        var (_, at6, _, three) = SetAside(tag: true);
        var holder = _h.World.HolderAt(ChestTemplate, A);
        _uids.Clear();
        _h.Events.Clear();
        var record = Store.Instances.Holders.SelectMany(h => h.Records).Single(r => InstanceStore.UidIn(r.Values) == three.Value).Id;
        var claim = Commands.Execute(CommandSource.Console, $"/instances claim {record} {holder.Value} 6");
        Assert.True(claim.Ok, claim.Text);
        Assert.Equal(3, _h.Count(at6));                           // the mod's values
        Assert.Equal(three, TryUid(at6));                         // and the id
        var restored = Assert.Single(Of<ItemUidRestoredEvent>());
        Assert.Equal((three, at6, InstanceMatch.Claimed), (restored.Uid, restored.Item, restored.Match));
        Assert.Contains("claimed by an admin", restored.Detail);
        Assert.Single(_h.Of<InstanceDataRestoredEvent>());        // the mod's key, not Kiln's owner
        Assert.DoesNotContain(Store.Instances.Holders.SelectMany(h => h.Records), r => r.Id == record);
    }
}
