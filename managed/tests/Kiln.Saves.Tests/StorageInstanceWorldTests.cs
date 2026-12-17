// SPDX-License-Identifier: MIT
using Xunit;
namespace Kiln;

[Collection("instance data")]
public sealed class StorageInstanceWorldTests
{
    [Fact]
    public void Character_witness_includes_storage_and_restores_item_data_in_distinct_slots()
    {
        using var h = new InstanceHarness();
        var player = h.World.Join(InstanceHarness.Hero);
        var holder = h.World.Chest(Guid.NewGuid(), default);
        var fields = new InstanceFields(new ItemId(123), 1, 5, 0, 0, 0, 0, default, 0, 0, default, 0);
        var bagItem = h.World.Give(player, 0, fields);
        var storedFields = fields with { Level = 6 };
        var storedItem = h.World.Give(holder, 0, storedFields);
        var map = new StorageInstanceWorld(h.World, p => p.Holder == holder ? new(player, 1024 + p.FlatSlot) : p,
            p => p == player ? [player, holder] : [p], _ => true);
        InstanceHarness.Store.Instances.World = map;
        h.Tag(bagItem, 11);
        h.Tag(storedItem, 22);
        h.Save(1);
        var items = map.ReadHolder(player, out var initialized);
        Assert.True(initialized);
        Assert.Equal(new[] { 0, 1024 }, items.Select(i => i.Place.FlatSlot).ToArray());
        Assert.Equal(player, map.Read(storedItem)!.Value.Place.Holder);
        var world = new FakeInstanceWorld(9000);
        var newPlayer = world.Join(InstanceHarness.Hero);
        var newHolder = world.Chest(Guid.NewGuid(), default);
        var newBag = world.Give(newPlayer, 0, fields);
        var newStored = world.Give(newHolder, 0, storedFields);
        h.Restart(1, world, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world,
            p => p.Holder == newHolder ? new(newPlayer, 1024 + p.FlatSlot) : p,
            p => p == newPlayer ? [newPlayer, newHolder] : [p], _ => true);
        h.Tick();
        Assert.Equal(11, h.Count(newBag));
        Assert.Equal(22, h.Count(newStored));
    }

    [Fact]
    public void Waiting_storage_defers_the_whole_character_witness()
    {
        var inner = new FakeInstanceWorld();
        var player = inner.Join(InstanceHarness.Hero);
        var map = new StorageInstanceWorld(inner, p => p, p => [p], _ => false);
        Assert.Empty(map.ReadHolder(player, out var ready));
        Assert.False(ready);
    }

    [Fact]
    public void Twin_rings_and_stored_item_reattach_on_rejoin_despite_large_entity_id_gap_to_storage()
    {
        // Reproduced Bug 1A: 30 vanilla items (including two identical twin rings in worn slots 257 & 258) plus a
        // Kiln player-storage item restored >350 entity ids later on rejoin. Both twin rings must attach via Rule 1
        // and the stored item must retain its own instance data.
        var ring = Rec.Of(Rec.Ring, level: 25, perksAvailable: 3, perksUnlocked: 3);
        var lantern = Rec.Of(Rec.Can, level: 10);
        using var h = new InstanceHarness();
        h.World.PlayerLoaderWornFirst = true;
        var player = h.World.Join(InstanceHarness.Hero);
        var r1 = h.World.Give(player, 257, ring);
        var r2 = h.World.Give(player, 258, ring);
        for (var s = 0; s < 28; s++) h.World.Give(player, s, Rec.Of(Rec.Sword, level: 10 + s));
        var holder = h.World.Chest(Guid.NewGuid(), default);
        var stored = h.World.Give(holder, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == holder ? new(player, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == player ? [player, holder] : [p], _ => true);
        h.Tag(r1, 11);
        h.Tag(r2, 22);
        h.Tag(stored, 33);
        h.Tick();
        h.Save(1);
        var snap = h.World.SaveGame();

        // Simulate rejoin: vanilla character loads at 12555..12584, ~375 entities are created in the world while
        // storage restore runs, then storage holder 12960 + stored lantern 12961 are built.
        var world = FakeInstanceWorld.Load(snap, firstId: 12554);
        world.PlayerLoaderWornFirst = true;
        var newPlayer = world.Join(InstanceHarness.Hero);
        for (var i = 0; i < 375; i++) world.Chest(Guid.NewGuid(), new WorldPosition(i, 0, 0));
        var newHolder = world.Chest(Guid.NewGuid(), default);
        var newStored = world.Give(newHolder, 0, lantern);
        h.Restart(1, world, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world,
            p => p.Holder == newHolder ? new(newPlayer, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == newPlayer ? [newPlayer, newHolder] : [p], _ => true);
        h.Events.Clear();
        h.Tick();

        Assert.Equal(11, h.Count(world.At(newPlayer, 257)));
        Assert.Equal(22, h.Count(world.At(newPlayer, 258)));
        Assert.Equal(33, h.Count(newStored));
        Assert.Empty(h.Of<InstanceDataLostEvent>());
        Assert.Empty(h.Parked());
        Assert.Equal(3, h.Of<InstanceDataRestoredEvent>().Count(e => e.Match == InstanceMatch.Exact));
    }

    [Fact]
    public void Look_alike_across_vanilla_and_player_storage_still_blocks_rule_one()
    {
        var ring = Rec.Of(Rec.Ring, level: 25, perksAvailable: 3, perksUnlocked: 3);
        using var h = new InstanceHarness();
        h.World.PlayerLoaderWornFirst = true;
        var player = h.World.Join(InstanceHarness.Hero);
        var r1 = h.World.Give(player, 257, ring);
        var holder = h.World.Chest(Guid.NewGuid(), default);
        var r2 = h.World.Give(holder, 0, ring);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == holder ? new(player, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == player ? [player, holder] : [p], _ => true);
        h.Tag(r1, 11);
        h.Tag(r2, 22);
        h.Tick();
        h.Save(1);
        var snap = h.World.SaveGame();

        var world = FakeInstanceWorld.Load(snap, firstId: 12554);
        world.PlayerLoaderWornFirst = true;
        var newPlayer = world.Join(InstanceHarness.Hero);
        for (var i = 0; i < 100; i++) world.Chest(Guid.NewGuid(), new WorldPosition(i, 0, 0));
        var newHolder = world.Chest(Guid.NewGuid(), default);
        var newStored = world.Give(newHolder, 0, ring);
        h.Restart(1, world, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world,
            p => p.Holder == newHolder ? new(newPlayer, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == newPlayer ? [newPlayer, newHolder] : [p], _ => true);
        h.Tick();

        Assert.Null(h.Count(world.At(newPlayer, 257)));
        Assert.Null(h.Count(newStored));
        Assert.Equal(2, h.Parked().Count(p => p.State == ParkedState.SetAside));
    }

    [Fact]
    public void External_non_storage_item_with_large_id_gap_still_blocks_twin_rings_when_storage_is_present()
    {
        var ring = Rec.Of(Rec.Ring, level: 25, perksAvailable: 3, perksUnlocked: 3);
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 10);
        using var h = new InstanceHarness();
        h.World.PlayerLoaderWornFirst = true;
        var player = h.World.Join(InstanceHarness.Hero);
        var r1 = h.World.Give(player, 257, ring);
        var r2 = h.World.Give(player, 258, ring);
        h.World.Give(player, 10, sword);
        var holder = h.World.Chest(Guid.NewGuid(), default);
        h.World.Give(holder, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == holder ? new(player, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == player ? [player, holder] : [p], _ => true);
        h.Tag(r1, 11);
        h.Tag(r2, 22);
        h.Tick();
        h.Save(1);
        var snap = h.World.SaveGame();

        var world = FakeInstanceWorld.Load(snap, firstId: 12554);
        world.PlayerLoaderWornFirst = true;
        var newPlayer = world.Join(InstanceHarness.Hero);
        // Before match runs, the vanilla sword at slot 10 is replaced by an item created >100 ids later.
        world.Destroy(world.At(newPlayer, 10));
        for (var i = 0; i < 120; i++) world.Chest(Guid.NewGuid(), new WorldPosition(i, 0, 0));
        world.Give(newPlayer, 10, sword);
        var newHolder = world.Chest(Guid.NewGuid(), default);
        world.Give(newHolder, 0, lantern);
        h.Restart(1, world, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world,
            p => p.Holder == newHolder ? new(newPlayer, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == newPlayer ? [newPlayer, newHolder] : [p], _ => true);
        h.Tick();

        Assert.Null(h.Count(world.At(newPlayer, 257)));
        Assert.Null(h.Count(world.At(newPlayer, 258)));
        Assert.Equal(2, h.Parked().Count(p => p.State == ParkedState.SetAside));
    }

    [Fact]
    public void Vanilla_twins_attach_when_storage_mod_is_disabled_and_stored_item_recovers_when_reenabled()
    {
        var ring = Rec.Of(Rec.Ring, level: 25, perksAvailable: 3, perksUnlocked: 3);
        var lantern = Rec.Of(Rec.Can, level: 10);
        using var h = new InstanceHarness();
        h.World.PlayerLoaderWornFirst = true;
        var player = h.World.Join(InstanceHarness.Hero);
        var r1 = h.World.Give(player, 257, ring);
        var r2 = h.World.Give(player, 258, ring);
        var holder = h.World.Chest(Guid.NewGuid(), default);
        var stored = h.World.Give(holder, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == holder ? new(player, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == player ? [player, holder] : [p], _ => true);
        h.Tag(r1, 11);
        h.Tag(r2, 22);
        h.Tag(stored, 33);
        h.Tick();
        h.Save(1);
        var snap = h.World.SaveGame();

        // Session 2: storage mod disabled (no storage holder in _parts). Vanilla twins attach; stored lantern stays parked.
        var world2 = FakeInstanceWorld.Load(snap, firstId: 12554);
        world2.PlayerLoaderWornFirst = true;
        var p2 = world2.Join(InstanceHarness.Hero);
        h.Restart(1, world2, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world2, p => p, p => [p], _ => true);
        h.Events.Clear();
        h.Tick();

        Assert.Equal(11, h.Count(world2.At(p2, 257)));
        Assert.Equal(22, h.Count(world2.At(p2, 258)));
        Assert.Empty(h.Of<InstanceDataLostEvent>());
        var parked = Assert.Single(h.Parked());
        Assert.Equal(ParkedState.Waiting, parked.State);
        Assert.Equal(PlayerStorageStore.BandBase, parked.FlatSlot);
        h.Save(2);
        var snap2 = world2.SaveGame();

        // Session 3: storage mod comes back and restores the lantern -> all three items carry their data.
        var world3 = FakeInstanceWorld.Load(snap2, firstId: 20000);
        world3.PlayerLoaderWornFirst = true;
        var p3 = world3.Join(InstanceHarness.Hero);
        for (var i = 0; i < 200; i++) world3.Chest(Guid.NewGuid(), new WorldPosition(i, 0, 0));
        var h3 = world3.Chest(Guid.NewGuid(), default);
        var stored3 = world3.Give(h3, 0, lantern);
        h.Restart(2, world3, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world3,
            p => p.Holder == h3 ? new(p3, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p3 ? [p3, h3] : [p], _ => true);
        h.Tick();

        Assert.Equal(11, h.Count(world3.At(p3, 257)));
        Assert.Equal(22, h.Count(world3.At(p3, 258)));
        Assert.Equal(33, h.Count(stored3));
        Assert.Empty(h.Parked());
    }

    [Fact]
    public void Disabled_storage_item_never_steals_unrelated_vanilla_item_when_player_loots_look_alike()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 10);
        using var h = new InstanceHarness();
        var player = h.World.Join(InstanceHarness.Hero);
        h.World.Give(player, 10, sword);
        var holder = h.World.Chest(Guid.NewGuid(), default);
        var stored = h.World.Give(holder, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == holder ? new(player, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == player ? [player, holder] : [p], _ => true);
        h.Tag(stored, 33);
        h.Tick();
        h.Save(1);
        var snap = h.World.SaveGame();

        // Session 2: storage mod disabled, player also has a brand-new untagged lantern in vanilla slot 11.
        var world2 = FakeInstanceWorld.Load(snap, firstId: 12554);
        var p2 = world2.Join(InstanceHarness.Hero);
        var newVanillaLantern = world2.Give(p2, 11, lantern);
        h.Restart(1, world2, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world2, p => p, p => [p], _ => true);
        h.Events.Clear();
        h.Tick();

        Assert.Null(h.Count(newVanillaLantern));
        Assert.Empty(h.Of<InstanceDataLostEvent>());
        var parked = Assert.Single(h.Parked());
        Assert.Equal(ParkedState.Waiting, parked.State);
        Assert.Equal(PlayerStorageStore.BandBase, parked.FlatSlot);
    }

    [Fact]
    public void Disabled_storage_parked_return_temp_holder_reattaches_metadata_before_move_to_backpack()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 10);
        using var h = new InstanceHarness();
        var player = h.World.Join(InstanceHarness.Hero);
        h.World.Give(player, 10, sword);
        var holder = h.World.Chest(Guid.NewGuid(), default);
        var stored = h.World.Give(holder, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == holder ? new(player, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == player ? [player, holder] : [p], _ => true);
        h.Tag(stored, 33);
        h.Tick();
        h.Save(1);
        var snap = h.World.SaveGame();

        // Session 2: storage mod is disabled (no ordinary holder). Initially stored lantern stays parked.
        var world2 = FakeInstanceWorld.Load(snap, firstId: 12554);
        var p2 = world2.Join(InstanceHarness.Hero);
        h.Restart(1, world2, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world2, p => p, p => [p], _ => true);
        h.Events.Clear();
        h.Tick();
        Assert.Equal(ParkedState.Waiting, Assert.Single(h.Parked()).State);

        // Player releases parked storage: native builds a temporary return holder mapped to BandBase + 64 (temp half-band).
        var tempHolder = world2.Chest(Guid.NewGuid(), default);
        var returned = world2.Give(tempHolder, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world2,
            p => p.Holder == tempHolder ? new(p2, PlayerStorageStore.BandBase + 64 + p.FlatSlot) : p,
            p => p == p2 ? [p2, tempHolder] : [p], _ => true);
        InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, p2);

        Assert.Equal(33, h.Count(returned));
        Assert.Empty(h.Parked());
        h.Tick();
        Assert.Equal(InstanceMatch.Moved, Assert.Single(h.Of<InstanceDataRestoredEvent>()).Match);
    }

    [Fact]
    public void Mid_visit_storage_park_after_save_preserves_witness_order_and_reattaches_twins()
    {
        // End-to-end persistence test: Save 1 (< JoinIdBase) has Ring1 in Band 0 (1024) and Ring2 in backpack (12).
        // Player moves Ring1 to backpack (11), then a second storage band parks via StorageParked, allocating a newer
        // JoinIdBase | 2 witness AFTER Save 1. After saving and restarting, Witness.Order round-trips through JSON so
        // IsNewerObservation knows Save 1 is older than JoinIdBase | 2 and both twin rings attach via Rule 1.
        var sword = Rec.Of(Rec.Sword, level: 10);
        var ring = Rec.Of(Rec.Ring, level: 25, perksAvailable: 3, perksUnlocked: 3);
        var bow = Rec.Of(Rec.Bow, level: 5);
        using var h = new InstanceHarness();
        h.World.PlayerLoaderWornFirst = true;
        var player = h.World.Join(InstanceHarness.Hero);
        h.World.Give(player, 10, sword);
        var band0 = h.World.Chest(Guid.NewGuid(), default);
        var band1 = h.World.Chest(Guid.NewGuid(), default);
        var b1Item = h.World.Give(band1, 0, bow);
        var band1Visible = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band0 ? new(player, PlayerStorageStore.BandBase + p.FlatSlot)
                : p.Holder == band1 ? new(player, PlayerStorageStore.BandBase + 128 + p.FlatSlot)
                : p,
            p => p == player ? (band1Visible ? [player, band0, band1] : [player, band0]) : [p],
            _ => true);
        h.Tick();
        var r2 = h.World.Give(player, 12, ring);
        var r1 = h.World.Give(band0, 0, ring);
        h.Tag(r1, 11);
        h.Tag(r2, 22);
        h.Save(1);

        // Move Ring1 out of Band 0 into backpack slot 11 alongside Ring2 (slot 12), then park Band 1 mid-visit.
        h.World.Move(r1, player, 11);
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, player, band1, PlayerStorageStore.BandBase + 128, "mod:extra");
        band1Visible = false;
        h.World.Destroy(b1Item);
        h.World.Holders.Remove(band1.Value);

        // Player leaves cleanly so Ring1 and Ring2 park with Seen = JoinIdBase | 2 and Alt containing older Save 1.
        h.World.SendCharacter(player);
        h.World.Leave(player);
        h.Tick();
        h.Save(2);
        var snap = h.World.SaveGame();

        // Restart from generation 2 (loading persisted Witness.Order) and rejoin with Band 0 empty & active.
        var world2 = FakeInstanceWorld.Load(snap, firstId: 15000);
        world2.PlayerLoaderWornFirst = true;
        var p2 = world2.Join(InstanceHarness.Hero);
        var band0Next = world2.Chest(Guid.NewGuid(), default);
        h.Restart(2, world2, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world2,
            p => p.Holder == band0Next ? new(p2, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p2 ? [p2, band0Next] : [p], _ => true);
        h.Events.Clear();
        h.Tick();

        Assert.Equal(11, h.Count(world2.At(p2, 11)));
        Assert.Equal(22, h.Count(world2.At(p2, 12)));
        Assert.Empty(h.Parked());
        Assert.Empty(h.Of<InstanceDataLostEvent>());
        Assert.Equal(2, h.Of<InstanceDataRestoredEvent>().Count(e => e.Match == InstanceMatch.Exact));
    }

    [Fact]
    public void Mid_visit_storage_restore_after_full_state_window_keeps_new_state_and_blind_save()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        using var h = new InstanceHarness();
        var player = h.World.Join(InstanceHarness.Hero);
        var s = h.World.Give(player, 0, sword);
        var holder = h.World.Chest(Guid.NewGuid(), default);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == holder ? new(player, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == player ? [player, holder] : [p], _ => true);
        h.Tag(s, 5);
        h.Tick();
        for (uint g = 1; g <= 4; g++) h.Save(g);
        // Save 5 is blind mid-visit (inventory list unreadable while player is already playing).
        h.World.Unreadable.Add(player.Value);
        h.Save(5);
        h.World.Unreadable.Clear();

        InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, player);
        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);
        Assert.Equal(InstanceStore.PlayerStatesKept, entry.States.Count);
        Assert.True(entry.States[^1].Id >= InstanceStore.JoinIdBase);
        Assert.Contains(entry.States, st => st.Id == 5 && st.SlotOf is null);
    }

    [Theory]
    [InlineData(false)] // Deferred retry via Tick() after transient KilnUnavailableException during StorageRestored
    [InlineData(true)]  // Sequential multi-band StorageRestored: first returns !initialized (clearing Matched), second succeeds
    public void Mid_visit_deferred_storage_restore_preserves_blind_save_and_prevents_twin_swap(bool secondBandRetry)
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        using var h = new InstanceHarness();
        var player = h.World.Join(InstanceHarness.Hero);
        var s1 = h.World.Give(player, 10, sword);
        var s2 = h.World.Give(player, 11, sword);
        var holder = h.World.Chest(Guid.NewGuid(), default);
        var ready = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == holder ? new(player, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == player ? [player, holder] : [p], _ => ready);
        h.Tag(s1, 11);
        h.Tag(s2, 22);
        h.Tick();
        h.Save(1);

        // Swap twins and take a blind save (Save 2) that the client receives, then swap back so live matches Save 1.
        h.World.Swap(s1, s2);
        h.World.Unreadable.Add(player.Value);
        h.Save(2);
        h.World.SendCharacter(player); // Client holds Save 2's swapped twins!
        h.World.Unreadable.Clear();
        h.World.Swap(s1, s2);

        // Trigger mid-visit StorageRestored that fails/defers on first attempt and completes on retry.
        if (secondBandRetry)
        {
            ready = false;
            InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, player); // !initialized -> Matched stays false
            ready = true;
            InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, player); // second call sees Matched == false
        }
        else
        {
            h.World.Unreadable.Add(player.Value);
            InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, player); // KilnUnavailableException -> deferred
            h.World.Unreadable.Clear();
            h.Tick(); // JoinPlayers retries TryBindPlayer
        }

        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);
        Assert.Contains(entry.States, st => st.Id == 2 && st.SlotOf is null);

        // Crash and rejoin with Save 2's file: twins MUST be set aside (never silently swapped to wrong data!).
        h.World.Crash(player);
        h.Tick();
        var back = h.World.Join(InstanceHarness.Hero);
        var holder2 = h.World.Chest(Guid.NewGuid(), default);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == holder2 ? new(back, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == back ? [back, holder2] : [p], _ => true);
        h.Tick();
        Assert.Null(h.Count(h.World.At(back, 10)));
        Assert.Null(h.Count(h.World.At(back, 11)));
        Assert.Equal(2, h.Parked().Count(p => p.State == ParkedState.SetAside));
    }

    [Fact]
    public void StorageParked_with_zero_visit_preserves_bound_visit_and_isolates_reused_slot()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 5);
        using var h = new InstanceHarness();
        var p1 = h.World.Join(InstanceHarness.Hero);
        var bagItem = h.World.Give(p1, 10, sword);
        var band = h.World.Chest(Guid.NewGuid(), default);
        var storedItem = h.World.Give(band, 0, lantern);
        var bandVisible = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band ? new(p1, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p1 ? (bandVisible ? [p1, band] : [p1]) : [p], _ => true);
        h.Tag(bagItem, 11);
        h.Tag(storedItem, 22);
        h.Tick();
        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);
        var visit1 = entry.BoundVisit;
        Assert.NotEqual(0UL, visit1);

        // Simulate InstanceGame.Holder returning Visit == 0 when the player is leaving (p.InGame == false).
        h.World.Holders[p1.Value].Identity = h.World.Holders[p1.Value].Identity with { Visit = 0 };
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p1, band, PlayerStorageStore.BandBase, "mod:bag");
        Assert.Equal(visit1, entry.BoundVisit);
        Assert.All(entry.States, st => Assert.Equal(visit1, st.Visit));
        var visit1StateIds = entry.States.Select(st => st.Id).ToHashSet();

        // Leave cleanly and rejoin Visit 2 on the exact same reused EntityId; save before Tick() must not leak Visit 1 states.
        bandVisible = false;
        h.World.Destroy(storedItem);
        h.World.Holders.Remove(band.Value);
        h.World.SendCharacter(p1);
        h.World.Leave(p1);
        h.Tick();

        // Clear parked records so Tag(fresh) does not trigger MatchHolderOf->TryBindPlayer before Save(1), directly
        // exercising Observe() while Visit 1's StorageParked state is still in entry.States on the same EntityId.
        entry.Records.Clear();
        var p2 = h.World.Join(InstanceHarness.Hero, reuseId: p1);
        var fresh = h.World.Give(p2, 12, Rec.Of(Rec.Bow, level: 3));
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World, p => p, p => [p], _ => true);
        h.Tag(fresh, 33);
        h.Save(1);
        var rec = h.Bundle(1, $"character-instances/{InstanceHarness.Hero.Text}/sword-mod")!["holders"]![0]!["records"]!
            .AsArray().Single(r => r!["slot"]!.GetValue<int>() == 12)!;
        Assert.Null(rec["alt"]); // No Visit 1 states leaked into Visit 2!
        Assert.DoesNotContain(entry.States, st => st.Visit == 0);
        Assert.True(visit1StateIds.Count >= 2);
    }

    [Theory]
    [InlineData(false)] // Visit 1 already unbound by CheckBound before Visit 2 reuses EntityId
    [InlineData(true)]  // Visit 1 still bound (no Tick between leave and rejoin) when Visit 2 reuses EntityId
    public void StorageRestored_with_zero_visit_on_reused_slot_defers_and_does_not_contaminate_visits(bool stillBound)
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 5);
        using var h = new InstanceHarness();
        var p1 = h.World.Join(InstanceHarness.Hero);
        var bag1 = h.World.Give(p1, 10, sword);
        var band1 = h.World.Chest(Guid.NewGuid(), default);
        var stored1 = h.World.Give(band1, 0, lantern);
        var band1Visible = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band1 ? new(p1, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p1 ? (band1Visible ? [p1, band1] : [p1]) : [p], _ => true);
        h.Tag(bag1, 11);
        h.Tag(stored1, 22);
        h.Tick();
        h.Save(1);
        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);
        var visit1 = entry.BoundVisit;
        Assert.NotEqual(0UL, visit1);

        // Leave Visit 1: park storage band, send character, leave.
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p1, band1, PlayerStorageStore.BandBase, "mod:bag");
        band1Visible = false;
        h.World.Destroy(stored1);
        h.World.Holders.Remove(band1.Value);
        h.World.SendCharacter(p1);
        h.World.Leave(p1);
        if (!stillBound) h.Tick();

        // Visit 2 reuses the exact same EntityId p1, with brand-new item entities; Holder(p2) temporarily returns Visit == 0.
        var p2 = h.World.Join(InstanceHarness.Hero, reuseId: p1);
        var visit2 = h.World.Holders[p2.Value].Identity.Visit;
        Assert.NotEqual(visit1, visit2);
        var band2 = h.World.Chest(Guid.NewGuid(), default);
        var stored2 = h.World.Give(band2, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band2 ? new(p2, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p2 ? [p2, band2] : [p], _ => true);
        h.World.Holders[p2.Value].Identity = h.World.Holders[p2.Value].Identity with { Visit = 0 };
        h.World.Holders[p2.Value].InGame = false;

        // StorageRestored with Visit == 0 on a reused slot must defer rather than clobber BoundVisit or mix Visit 1 states.
        InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, p2);
        Assert.False(entry.Matched);
        Assert.Null(h.Count(stored2));
        Assert.DoesNotContain(entry.States, st => st.Visit == 0);
        if (stillBound) Assert.Equal(visit1, entry.BoundVisit);

        // Once Players reports Visit 2 InGame, Tick() drops Visit 1 states and binds/attaches Visit 2 cleanly.
        h.World.Holders[p2.Value].Identity = h.World.Holders[p2.Value].Identity with { Visit = visit2 };
        h.World.Holders[p2.Value].InGame = true;
        h.Tick();
        Assert.Equal(visit2, entry.BoundVisit);
        Assert.All(entry.States, st => Assert.Equal(visit2, st.Visit));
        Assert.Equal(22, h.Count(stored2));
        Assert.Equal(11, h.Count(h.World.At(p2, 10)));

        // Save Visit 2, leave cleanly, and rejoin Visit 3: must attach cleanly with zero Vouch.Ambiguous / SetAside.
        h.Save(2);
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p2, band2, PlayerStorageStore.BandBase, "mod:bag");
        h.World.Destroy(stored2);
        h.World.Holders.Remove(band2.Value);
        h.World.SendCharacter(p2);
        h.World.Leave(p2);
        h.Tick();

        var p3 = h.World.Join(InstanceHarness.Hero, reuseId: p1);
        var band3 = h.World.Chest(Guid.NewGuid(), default);
        var stored3 = h.World.Give(band3, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band3 ? new(p3, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p3 ? [p3, band3] : [p], _ => true);
        h.Tick();
        Assert.Equal(11, h.Count(h.World.At(p3, 10)));
        Assert.Equal(22, h.Count(stored3));
        Assert.Empty(h.Parked());
        Assert.Empty(h.Of<InstanceDataLostEvent>());
    }

    [Fact]
    public void StorageRestored_mid_visit_with_zero_visit_recovers_visit_from_live_items()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 5);
        using var h = new InstanceHarness();
        var p1 = h.World.Join(InstanceHarness.Hero);
        var bagItem = h.World.Give(p1, 10, sword);
        var band = h.World.Chest(Guid.NewGuid(), default);
        var storedItem = h.World.Give(band, 0, lantern);
        var bandVisible = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band ? new(p1, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p1 ? (bandVisible ? [p1, band] : [p1]) : [p], _ => true);
        h.Tag(bagItem, 11);
        h.Tag(storedItem, 22);
        h.Tick();
        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);
        var visit1 = entry.BoundVisit;

        // Park and rebuild storage band mid-visit while Holder(p1) transiently reports Visit == 0.
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p1, band, PlayerStorageStore.BandBase, "mod:bag");
        bandVisible = false;
        h.World.Destroy(storedItem);
        h.World.Holders.Remove(band.Value);
        band = h.World.Chest(Guid.NewGuid(), default);
        var rebuilt = h.World.Give(band, 0, lantern);
        bandVisible = true;
        h.World.Holders[p1.Value].Identity = h.World.Holders[p1.Value].Identity with { Visit = 0 };

        InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, p1);
        Assert.Equal(visit1, entry.BoundVisit);
        Assert.Equal(22, h.Count(rebuilt));
        Assert.Equal(visit1, InstanceHarness.Store.Instances.LiveOf(rebuilt)!.Holder.Visit);
        Assert.All(entry.States, st => Assert.Equal(visit1, st.Visit));

        // MatchHolderOf on an untagged item while a parked record waits and Holder(p1) reports Visit == 0 must not clobber BoundVisit.
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p1, band, PlayerStorageStore.BandBase, "mod:bag");
        bandVisible = false;
        h.World.Destroy(rebuilt);
        h.World.Holders.Remove(band.Value);
        var extra = h.World.Give(p1, 12, Rec.Of(Rec.Bow, level: 3));
        Assert.Null(h.Count(extra));
        Assert.Equal(visit1, entry.BoundVisit);
        Assert.All(entry.States, st => Assert.Equal(visit1, st.Visit));
    }

    [Fact]
    public void StorageParked_after_unbind_recovers_visit_and_never_steals_prior_visit_on_reused_slot()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 5);
        using var h = new InstanceHarness();
        var p1 = h.World.Join(InstanceHarness.Hero);
        var bag1 = h.World.Give(p1, 10, sword);
        var band1 = h.World.Chest(Guid.NewGuid(), default);
        var stored1 = h.World.Give(band1, 0, lantern);
        var band1Visible = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band1 ? new(p1, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p1 ? (band1Visible ? [p1, band1] : [p1]) : [p], _ => true);
        h.Tag(bag1, 11);
        h.Tag(stored1, 22);
        h.Tick();
        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);
        var visit1 = entry.BoundVisit;

        // 1. CheckBound unbinds entry while player is leaving (InGame == false, Visit == 0) before StorageParked runs:
        //    StorageParked must recover visit1 BEFORE Bind (never clobbering BoundVisit to 0).
        h.World.BeginLeave(p1);
        h.Tick();
        Assert.False(entry.IsBound);
        h.World.Holders[p1.Value].Identity = h.World.Holders[p1.Value].Identity with { Visit = 0 };
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p1, band1, PlayerStorageStore.BandBase, "mod:bag");
        Assert.Equal(visit1, entry.BoundVisit);
        Assert.All(entry.States, st => Assert.Equal(visit1, st.Visit));

        // 2. Finish Visit 1 leave and unbind via Tick(), then let Visit 2 reuse EntityId p1 with brand-new untagged items
        //    and Visit == 0 when StorageParked runs: it must neither steal visit1 nor inject a Visit == 0 state.
        band1Visible = false;
        h.World.Destroy(stored1);
        h.World.Holders.Remove(band1.Value);
        h.World.SendCharacter(p1);
        h.World.Leave(p1);
        h.Tick();
        Assert.False(entry.IsBound);

        var p2 = h.World.Join(InstanceHarness.Hero, reuseId: p1);
        var band2 = h.World.Chest(Guid.NewGuid(), default);
        _ = h.World.Give(band2, 0, Rec.Of(Rec.Bow, level: 3));
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band2 ? new(p2, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p2 ? [p2, band2] : [p], _ => true);
        h.World.Holders[p2.Value].Identity = h.World.Holders[p2.Value].Identity with { Visit = 0 };
        h.World.Holders[p2.Value].InGame = false;
        var stateIdsBeforeVisit2Park = entry.States.Select(st => st.Id).ToHashSet();

        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p2, band2, PlayerStorageStore.BandBase, "mod:bag");
        Assert.Equal(stateIdsBeforeVisit2Park, entry.States.Select(st => st.Id).ToHashSet());
        Assert.DoesNotContain(entry.States, st => st.Visit == 0);
        Assert.False(entry.IsBound);
    }

    [Fact]
    public void StorageParked_with_zero_visit_on_still_bound_reused_slot_never_steals_prior_visit_or_breaks_pending_leave()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 5);
        using var h = new InstanceHarness();
        var p1 = h.World.Join(InstanceHarness.Hero);
        var bag1 = h.World.Give(p1, 10, sword);
        var band1 = h.World.Chest(Guid.NewGuid(), default);
        var stored1 = h.World.Give(band1, 0, lantern);
        var band1Visible = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band1 ? new(p1, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p1 ? (band1Visible ? [p1, band1] : [p1]) : [p], _ => true);
        h.Tag(bag1, 11);
        h.Tag(stored1, 22);
        h.Tick();
        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);
        var visit1 = entry.BoundVisit;
        Assert.NotEqual(0UL, visit1);

        // Leave Visit 1 without running Tick(): entry stays bound to visit1 and bag1 stays in _pending (Visit == visit1).
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p1, band1, PlayerStorageStore.BandBase, "mod:bag");
        band1Visible = false;
        h.World.Destroy(stored1);
        h.World.Holders.Remove(band1.Value);
        h.World.SendCharacter(p1);
        h.World.Leave(p1);
        Assert.Equal(visit1, entry.BoundVisit);
        var visit1StateIds = entry.States.Select(st => st.Id).ToHashSet();

        // Visit 2 immediately reuses p1 with brand-new item entities while !InGame (Visit == 0), and StorageParked fires.
        var p2 = h.World.Join(InstanceHarness.Hero, reuseId: p1);
        var visit2 = h.World.Holders[p2.Value].Identity.Visit;
        var band2 = h.World.Chest(Guid.NewGuid(), default);
        var stored2 = h.World.Give(band2, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band2 ? new(p2, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p2 ? [p2, band2] : [p], _ => true);
        h.World.Holders[p2.Value].Identity = h.World.Holders[p2.Value].Identity with { Visit = 0 };
        h.World.Holders[p2.Value].InGame = false;

        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p2, band2, PlayerStorageStore.BandBase, "mod:bag");
        Assert.Equal(visit1, entry.BoundVisit);
        Assert.Equal(visit1StateIds, entry.States.Select(st => st.Id).ToHashSet());
        Assert.DoesNotContain(entry.States, st => st.Visit == 0);

        // Once Visit 2 enters game, Tick() parks Visit 1's pending bag1 with Visit 1's states only and binds Visit 2 cleanly.
        h.World.Holders[p2.Value].Identity = h.World.Holders[p2.Value].Identity with { Visit = visit2 };
        h.World.Holders[p2.Value].InGame = true;
        h.Events.Clear();
        h.Tick();

        Assert.Equal(visit2, entry.BoundVisit);
        Assert.All(entry.States, st => Assert.Equal(visit2, st.Visit));
        Assert.Equal(11, h.Count(h.World.At(p2, 10)));
        Assert.Equal(22, h.Count(stored2));
        Assert.Empty(h.Parked());
        Assert.Empty(h.Of<InstanceDataLostEvent>());
    }

    [Fact]
    public void First_visit_zero_visit_StorageRestored_defers_and_preserves_in_game_destroy_classification()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 5);
        using var h = new InstanceHarness();
        var p0 = h.World.Join(InstanceHarness.Hero);
        var s0 = h.World.Give(p0, 10, sword);
        var band0 = h.World.Chest(Guid.NewGuid(), default);
        var st0 = h.World.Give(band0, 0, lantern);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band0 ? new(p0, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p0 ? [p0, band0] : [p], _ => true);
        h.Tag(s0, 11);
        h.Tag(st0, 22);
        h.Tick();
        h.Save(1);
        var snap = h.World.SaveGame();

        // Fresh server restart: entry has zero States and is unbound.
        var world2 = FakeInstanceWorld.Load(snap, firstId: 12000);
        var p1 = world2.Join(InstanceHarness.Hero);
        var visit1 = world2.Holders[p1.Value].Identity.Visit;
        var band1 = world2.Chest(Guid.NewGuid(), default);
        var st1 = world2.Give(band1, 0, lantern);
        h.Restart(1, world2, tick: false);
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(world2,
            p => p.Holder == band1 ? new(p1, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p1 ? [p1, band1] : [p], _ => true);

        // Joining before p.InGame flips true: InstanceGame.Holder reports Visit == 0.
        world2.Holders[p1.Value].Identity = world2.Holders[p1.Value].Identity with { Visit = 0 };
        world2.Holders[p1.Value].InGame = false;
        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);

        InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, p1);
        Assert.False(entry.IsBound);
        Assert.Empty(entry.States);
        Assert.Null(h.Count(world2.At(p1, 10)));
        Assert.Null(h.Count(st1));

        // Once InGame flips true, Tick() binds with visit1 and attaches both items with Visit == visit1.
        world2.Holders[p1.Value].Identity = world2.Holders[p1.Value].Identity with { Visit = visit1 };
        world2.Holders[p1.Value].InGame = true;
        h.Tick();

        var sword1 = world2.At(p1, 10);
        Assert.Equal(visit1, entry.BoundVisit);
        Assert.Equal(11, h.Count(sword1));
        Assert.Equal(22, h.Count(st1));
        Assert.Equal(visit1, InstanceHarness.Store.Instances.LiveOf(sword1)!.Holder.Visit);
        Assert.Equal(visit1, InstanceHarness.Store.Instances.LiveOf(st1)!.Holder.Visit);

        // Destroying sword1 in-game before any save must classify as Destroyed (never wrongly ParkLeft).
        h.Events.Clear();
        world2.Destroy(sword1);
        world2.Step += InstanceStore.LeaveWindowSteps + 1;
        h.Tick();
        var lost = Assert.Single(h.Of<InstanceDataLostEvent>());
        Assert.Equal(InstanceLossReason.Destroyed, lost.Reason);
        Assert.Empty(h.Parked());
    }

    [Fact]
    public void StorageParked_before_first_match_or_after_deferred_restore_does_not_strand_waiting_records()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 5);
        var bow = Rec.Of(Rec.Bow, level: 3);
        using var h = new InstanceHarness();
        var p1 = h.World.Join(InstanceHarness.Hero);
        var bag1 = h.World.Give(p1, 10, sword);
        var band0 = h.World.Chest(Guid.NewGuid(), default);
        var stored0 = h.World.Give(band0, 0, lantern);
        var band1 = h.World.Chest(Guid.NewGuid(), default);
        var stored1 = h.World.Give(band1, 0, bow);
        var band0Visible = true;
        var band1Visible = true;
        var ready = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band0 ? new(p1, PlayerStorageStore.BandBase + p.FlatSlot)
                : p.Holder == band1 ? new(p1, PlayerStorageStore.BandBase + 128 + p.FlatSlot)
                : p,
            p =>
            {
                if (p != p1) return [p];
                var parts = new List<EntityId> { p1 };
                if (band0Visible) parts.Add(band0);
                if (band1Visible) parts.Add(band1);
                return parts;
            }, _ => ready);
        h.Tag(bag1, 11);
        h.Tag(stored0, 22);
        h.Tag(stored1, 33);
        h.Tick();
        h.Save(1);

        // Part A: Mid-visit, band0 parks & rebuilds with StorageRestored deferred (ready == false), then band1 parks
        //         before Tick(). Next Tick() (ready == true) must still attach band0's rebuilt lantern.
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p1, band0, PlayerStorageStore.BandBase, "mod:bag0");
        band0Visible = false;
        h.World.Destroy(stored0);
        h.World.Holders.Remove(band0.Value);
        band0 = h.World.Chest(Guid.NewGuid(), default);
        stored0 = h.World.Give(band0, 0, lantern);
        band0Visible = true;
        ready = false;
        InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, p1);
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p1, band1, PlayerStorageStore.BandBase + 128, "mod:bag1");
        band1Visible = false;
        h.World.Destroy(stored1);
        h.World.Holders.Remove(band1.Value);

        ready = true;
        h.Tick();
        Assert.Equal(22, h.Count(stored0));

        // Part B: Leave Visit 1 cleanly so bag1 is waiting, rejoin Visit 2 (Visit > 0), and fire StorageParked on band2
        //         BEFORE Tick() runs JoinPlayers. Next Tick() must still attach bag1 instead of stranding it.
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p1, band0, PlayerStorageStore.BandBase, "mod:bag0");
        band0Visible = false;
        h.World.Destroy(stored0);
        h.World.Holders.Remove(band0.Value);
        h.World.SendCharacter(p1);
        h.World.Leave(p1);
        h.Tick();

        var p2 = h.World.Join(InstanceHarness.Hero, reuseId: p1);
        var band2 = h.World.Chest(Guid.NewGuid(), default);
        var extra2 = h.World.Give(band2, 0, Rec.Of(Rec.Ring, level: 2));
        var band2Visible = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band2 ? new(p2, PlayerStorageStore.BandBase + 256 + p.FlatSlot) : p,
            p => p == p2 ? (band2Visible ? [p2, band2] : [p2]) : [p], _ => true);

        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p2, band2, PlayerStorageStore.BandBase + 256, "mod:bag2");
        band2Visible = false;
        h.World.Destroy(extra2);
        h.World.Holders.Remove(band2.Value);

        h.Tick();
        Assert.Equal(11, h.Count(h.World.At(p2, 10)));
    }

    [Fact]
    public void ResolveVisitFromItems_with_multiple_prior_visits_never_falls_back_to_older_visit()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var bow = Rec.Of(Rec.Bow, level: 5);
        using var h = new InstanceHarness();
        var chest = h.World.Chest(Guid.NewGuid(), default);
        var p1 = h.World.Join(InstanceHarness.Hero);
        var sharedSword = h.World.Give(p1, 10, sword);
        h.Tick();
        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);
        var visit1 = entry.BoundVisit;

        // Move untagged sharedSword to chest (so its entity survives across visits without being in _live) and leave Visit 1.
        h.World.Move(sharedSword, chest, 0);
        h.World.SendCharacter(p1);
        h.World.Leave(p1);
        h.Tick();

        // Visit 2 reuses p1 with a brand-new bow and runs Save(1) BEFORE Tick() runs TryBindPlayer(visit2),
        // leaving entry.States with BOTH Visit 1 (containing sharedSword) and Visit 2 (containing bow2).
        var p2 = h.World.Join(InstanceHarness.Hero, reuseId: p1);
        var visit2 = h.World.Holders[p2.Value].Identity.Visit;
        var bow2 = h.World.Give(p2, 11, bow);
        h.Save(1);
        Assert.Contains(entry.States, st => st.Entity == p1 && st.Visit == visit1);
        Assert.Contains(entry.States, st => st.Entity == p1 && st.Visit == visit2);

        // Drop bow2, move sharedSword back from chest, and fire StorageRestored while Holder(p2) reports Visit == 0.
        // ResolveVisitFromItems must check only Visit 2 (latestVisit), never falling back to Visit 1.
        h.World.Destroy(bow2);
        h.World.Move(sharedSword, p2, 10);
        h.World.Holders[p2.Value].Identity = h.World.Holders[p2.Value].Identity with { Visit = 0 };
        h.World.Holders[p2.Value].InGame = false;

        InstanceHarness.Store.Instances.StorageRestored(InstanceHarness.Hero, p2);
        Assert.False(entry.IsBound);
        Assert.Contains(entry.States, st => st.Entity == p1 && st.Visit == visit2);
        Assert.DoesNotContain(entry.States, st => st.Visit == 0);

        // Restoring Visit 2 InGame binds Visit 2 cleanly.
        h.World.Holders[p2.Value].Identity = h.World.Holders[p2.Value].Identity with { Visit = visit2 };
        h.World.Holders[p2.Value].InGame = true;
        h.Tick();
        Assert.Equal(visit2, entry.BoundVisit);
        Assert.All(entry.States, st => Assert.Equal(visit2, st.Visit));
    }

    [Fact]
    public void Zero_visit_live_item_Observe_and_Save_never_leak_prior_visit_or_clobber_BoundVisit()
    {
        var sword = Rec.Of(Rec.Sword, level: 10);
        var lantern = Rec.Of(Rec.Can, level: 5);
        using var h = new InstanceHarness();
        var p1 = h.World.Join(InstanceHarness.Hero);
        var sword1 = h.World.Give(p1, 10, sword);
        var band1 = h.World.Chest(Guid.NewGuid(), default);
        var lantern1 = h.World.Give(band1, 0, lantern);
        var band1Visible = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band1 ? new(p1, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p1 ? (band1Visible ? [p1, band1] : [p1]) : [p], _ => true);
        h.Tag(sword1, 11);
        h.Tick();
        var entry = InstanceHarness.Store.Instances.Holders.Single(x => x.Key.Character == InstanceHarness.Hero);
        var visit1 = entry.BoundVisit;

        // 1. Mid-visit: tagging a new item and saving while Holder(p1) reports Visit == 0 must not clobber BoundVisit or inject Visit == 0 states.
        h.World.Holders[p1.Value].Identity = h.World.Holders[p1.Value].Identity with { Visit = 0 };
        var bow1 = h.World.Give(p1, 12, Rec.Of(Rec.Bow, level: 3));
        h.Tag(bow1, 44);
        h.Save(1);
        Assert.Equal(visit1, entry.BoundVisit);
        Assert.Equal(visit1, InstanceHarness.Store.Instances.LiveOf(bow1)!.Holder.Visit);
        Assert.All(entry.States, st => Assert.Equal(visit1, st.Visit));

        // 2. Leave Visit 1 cleanly (leaving Visit 1's states in entry.States), then let Visit 2 reuse p1 while Visit == 0.
        h.World.Holders[p1.Value].Identity = h.World.Holders[p1.Value].Identity with { Visit = visit1 };
        band1Visible = false;
        h.World.Destroy(lantern1);
        h.World.Holders.Remove(band1.Value);
        h.World.SendCharacter(p1);
        h.World.Leave(p1);
        h.Tick();
        entry.Records.Clear(); // Isolate Visit 2's brand-new tagged item from Visit 1's records.

        var p2 = h.World.Join(InstanceHarness.Hero, reuseId: p1);
        var visit2 = h.World.Holders[p2.Value].Identity.Visit;
        var band2 = h.World.Chest(Guid.NewGuid(), default);
        var lantern2 = h.World.Give(band2, 0, lantern);
        var band2Visible = true;
        InstanceHarness.Store.Instances.World = new StorageInstanceWorld(h.World,
            p => p.Holder == band2 ? new(p2, PlayerStorageStore.BandBase + p.FlatSlot) : p,
            p => p == p2 ? (band2Visible ? [p2, band2] : [p2]) : [p], _ => true);
        h.World.Holders[p2.Value].Identity = h.World.Holders[p2.Value].Identity with { Visit = 0 };
        h.World.Holders[p2.Value].InGame = false;

        // Tag lantern2 while Visit == 0, then park band2 and save: Visit 1's state must never leak into lantern2.Alt.
        h.Tag(lantern2, 99);
        InstanceHarness.Store.Instances.StorageParked(InstanceHarness.Hero, p2, band2, PlayerStorageStore.BandBase, "mod:bag");
        band2Visible = false;
        h.World.Destroy(lantern2);
        h.World.Holders.Remove(band2.Value);
        h.Save(2);

        var parkedLantern = Assert.Single(entry.Records);
        Assert.Empty(parkedLantern.Alt);
        Assert.DoesNotContain(entry.States, st => st.Visit == 0);

        // Rebuilding band2 and entering Visit 2 InGame attaches lantern2 cleanly (zero Vouch.Ambiguous / SetAside).
        band2 = h.World.Chest(Guid.NewGuid(), default);
        var lantern2Rebuilt = h.World.Give(band2, 0, lantern);
        band2Visible = true;
        h.World.Holders[p2.Value].Identity = h.World.Holders[p2.Value].Identity with { Visit = visit2 };
        h.World.Holders[p2.Value].InGame = true;
        h.Tick();

        Assert.Equal(99, h.Count(lantern2Rebuilt));
        Assert.Empty(h.Parked());
        Assert.Empty(h.Of<InstanceDataLostEvent>());
    }
}
