// SPDX-License-Identifier: MIT
// Extra equipment slots whose item is only looked at (1.0), on the test kit's player storage and kiln.visuals: the link any mod
// can set (Visuals.SetSlotLook) with its place among the other looks, and the one slot for a cosmetic glider that all mods share
// (Visuals.AddGliderSlot): who keeps it there, what fits, and where a player's glider is in each case.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class SlotLooksTests : IDisposable
{
    private const string Key = "kiln:_e1.glider";

    private readonly PlainBackend _plain;  // the harness puts its own in, and the other tests here want theirs back
    private readonly KilnHarness _kit = new();
    private readonly ModContext _a, _b;
    private readonly FakePlayer _player;
    private readonly ItemId _first, _eagle, _hat, _food;

    public SlotLooksTests(PlainBackend plain)
    {
        _plain = plain;
        (_a, _b) = (NewMod("mod-a"), NewMod("mod-b"));
        _first = Glider(GliderSlots.GameGlider);
        _eagle = Glider("Test_Glider_Eagle");
        _hat = _kit.Items.AddItem("Test_Hat", 1, ItemCategory.Equipment);
        _kit.Items.SetEquipmentSlotType(_hat, EquipmentSlot.ArmourHead);
        _food = _kit.Items.AddItem("Test_Food", 5, ItemCategory.Consumables);
        _player = _kit.Players.Join("Test", 1, position: default(WorldPosition));
        _kit.Step(2);
    }

    public void Dispose()
    {
        try
        {
            _kit.Dispose();
            VisualsRuntime.Reset();
        }
        finally
        {
            _plain.Restore();
        }
    }

    // ---- hands ----

    private static ModContext NewMod(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0", Path.GetTempPath()),
        Backend.Current.OwnerCreate("mod:" + id), Path.GetTempPath());

    private ItemId Glider(string name)
    {
        var id = _kit.Items.AddItem(name, 1, ItemCategory.Tools);
        _kit.Items.SetEquipmentSlotType(id, EquipmentSlot.Glider);
        return id;
    }

    private T As<T>(ModContext mod, Func<T> call) => _kit.Run(() =>
    {
        var outer = HostAccess.Current;
        HostAccess.Current = mod;
        try { return call(); }
        finally { HostAccess.Current = outer; }
    });

    private void As(ModContext mod, Action call) => As(mod, () => { call(); return 0; });

    /// <summary>The mod unloads, as Kiln.Host ends it.</summary>
    private void End(ModContext mod) => _kit.Run(() =>
    {
        mod.Retire();
        Backend.Current.OwnerRevoke(mod.Owner);
    });

    private ExtraEquipmentSlot Register(ModContext mod, string id, int order = 0) =>
        As(mod, () => Items.RegisterEquipmentSlot(id, id, _hat, StorageFilter.Any, "Test", order));

    /// <summary>Long enough for the next look at every linked slot.</summary>
    private void Sweep() => _kit.Step(SlotLooksRuntime.SweepSteps + 1);

    private ItemId? Shown(VisualSlot at) => _kit.Visuals.Effective(_player.Entity, at)?.Item;

    private ItemId? In(ExtraEquipmentSlot slot) => _kit.Run(() => slot.Equipped(_player.Entity))?.Item;

    private void Put(ExtraEquipmentSlot slot, ItemId item)
    {
        var holder = _kit.Items.Of(_kit.Run(() => slot.Storage.EntityOf(_player.Entity)))!;
        holder.Clear();
        if (!item.IsNone) Assert.Equal(1, holder.Put(item));
    }

    private int Warnings(string part) => _kit.Logs.Count(l => l.Level >= LogLevel.Warn && l.Text.Contains(part, StringComparison.Ordinal));

    // ---- the link ----

    [Fact]
    public void The_shown_piece_follows_the_slot_and_the_link()
    {
        var slot = Register(_a, "hat");
        As(_a, () => Visuals.SetSlotLook(slot, VisualSlot.Head));
        Assert.Equal(new SlotLook(slot, VisualSlot.Head, VisualOverrideFlags.None), Visuals.SlotLookOf(slot));
        _kit.PlayerStorage.JoinAndRestore(_player);
        Sweep();
        Assert.Null(Shown(VisualSlot.Head));  // empty: the worn helmet
        Put(slot, _hat);
        Sweep();
        Assert.Equal(_hat, Shown(VisualSlot.Head));
        Put(slot, _food);  // changed
        Sweep();
        Assert.Equal(_food, Shown(VisualSlot.Head));
        Put(slot, default);
        Sweep();
        Assert.Null(Shown(VisualSlot.Head));

        Put(slot, _hat);
        Sweep();
        Assert.False(As(_b, () => Visuals.ClearSlotLook(slot)));  // not this mod's link
        Assert.Equal(_hat, Shown(VisualSlot.Head));
        Assert.True(As(_a, () => Visuals.ClearSlotLook(slot)));
        _kit.Step(2);  // at once, not at the next sweep
        Assert.Null(Shown(VisualSlot.Head));
        Assert.Null(Visuals.SlotLookOf(slot));
        Assert.Equal(_hat, In(slot));  // the item stays where it is
    }

    [Fact]
    public void A_restored_item_shows_after_a_join_and_nothing_is_left_when_the_player_leaves()
    {
        var slot = Register(_a, "hat");
        As(_a, () => Visuals.SetSlotLook(slot, VisualSlot.Head));
        _kit.PlayerStorage.JoinAndRestore(_player, new HarnessStorageCopy(slot.Storage.FullKey, 1, [new(0, _hat, 1)]));
        Sweep();
        Assert.Equal(_hat, Shown(VisualSlot.Head));
        _kit.PlayerStorage.Leave(_player);
        _player.Leave();
        Sweep();
        Assert.Equal(0, _kit.Visuals.ActiveEntryCount);
    }

    [Fact]
    public void A_stand_in_with_the_gliders_equipment_type_never_replaces_the_worn_wing()
    {
        var slot = Ask(_a);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _eagle);
        Sweep();
        Assert.Equal(_eagle, Shown(VisualSlot.Glider));
        try
        {
            StandInItems.Add(_eagle.Value);
            Sweep();
            Assert.Equal(_eagle, In(slot));
            Assert.Null(Shown(VisualSlot.Glider));
            Assert.Null(_kit.Run(() => VisualsRuntime.ServerGlider(_player.Entity)));
            StandInItems.Set([]);
            Sweep();
            Assert.Equal(_eagle, Shown(VisualSlot.Glider));
            Assert.Equal(_eagle, In(slot));
        }
        finally { StandInItems.Set([]); }
    }

    [Fact]
    public void A_reused_player_id_does_not_keep_the_old_look_while_waiting_for_storage()
    {
        var slot = Ask(_a);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _eagle);
        Sweep();
        Assert.Equal(_eagle, Shown(VisualSlot.Glider));
        // The roster still contains this entity but its old holder has already gone.
        _kit.PlayerStorage.Leave(_player);
        Sweep();
        Assert.Null(Shown(VisualSlot.Glider));
        _kit.PlayerStorage.JoinAndRestore(_player, new HarnessStorageCopy(Key, 1, [new(0, _eagle, 1)]));
        Sweep();
        Assert.Equal(_eagle, Shown(VisualSlot.Glider));
    }

    [Fact]
    public void A_purge_forgets_the_cache_but_an_unchanged_roster_needs_no_writes()
    {
        Ask(_a);
        var roster = new List<FakePlayer> { _player };
        for (var n = 2; n <= 16; n++) roster.Add(_kit.Players.Join($"P{n}", (uint)n, position: default(WorldPosition)));
        _kit.Step(2);
        foreach (var player in roster)
            _kit.PlayerStorage.JoinAndRestore(player, new HarnessStorageCopy(Key, 1, [new(0, _eagle, 1)]));
        Sweep();
        Assert.Equal(16, _kit.Visuals.ActiveEntryCount);
        _kit.Visuals.ClearCalls();
        Sweep();
        Assert.Empty(_kit.Visuals.Calls);
        _kit.Run(VisualsRuntime.OnServerStopping);
        Assert.Equal(0, _kit.Visuals.ActiveEntryCount);
        Sweep();
        Assert.Equal(16, _kit.Visuals.ActiveEntryCount);
    }

    [Fact]
    public void A_failed_write_is_told_once_and_retried()
    {
        var host = new VisualsRuntimeTests.MockVisualsHost { IsHosting = true, WorldAvailable = false, FailSet = true };
        VisualsRuntime.Reset(host);
        Ask(_a);
        _kit.PlayerStorage.JoinAndRestore(_player, new HarnessStorageCopy(Key, 1, [new(0, _eagle, 1)]));
        void Poll() => _kit.Run(() =>
        {
            for (var n = 0; n <= SlotLooksRuntime.SweepSteps; n++) SlotLooksRuntime.Pump(host.ServerWorldSession);
        });
        Poll();
        Poll();
        Assert.Equal(1, Warnings("test row unavailable"));
        host.FailSet = false;
        Poll();
        Assert.Equal(_eagle, VisualsRuntime.ServerGlider(_player.Entity));
    }

    [Fact]
    public void The_look_goes_with_the_links_mod_and_with_the_slots_mod()
    {
        var slot = Register(_a, "hat");
        As(_a, () => Visuals.SetSlotLook(slot, VisualSlot.Head));
        As(_b, () => Visuals.SetSlotLook(slot, VisualSlot.Arms));  // another mod shows it elsewhere: the newest link counts
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _hat);
        Sweep();
        Assert.Equal((null, _hat), (Shown(VisualSlot.Head), Shown(VisualSlot.Arms)));
        End(_b);
        Sweep();
        Assert.Equal((_hat, null), (Shown(VisualSlot.Head), Shown(VisualSlot.Arms)));  // the earlier link is back
        End(_a);
        Sweep();
        Assert.Equal(0, _kit.Visuals.ActiveEntryCount);
        Assert.Empty(Visuals.SlotLooks);
        Assert.Equal(_hat, Assert.Single(_kit.PlayerStorage.Parked(_player, slot.Storage.FullKey)).Item);
    }

    [Fact]
    public void Every_look_a_mod_sets_wins_over_the_slot_whatever_its_priority()
    {
        var slot = Register(_a, "hat");
        As(_a, () => Visuals.SetSlotLook(slot, VisualSlot.Head));
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _hat);
        Sweep();
        As(_b, () => Visuals.Set(_player.Entity, VisualOverride.Show(VisualSlot.Head, _food, priority: -100)));
        Assert.Equal(_food, Shown(VisualSlot.Head));
        Sweep();
        Assert.Equal(_food, Shown(VisualSlot.Head));
        As(_b, () => Visuals.Clear(_player.Entity, VisualSlot.Head));
        Assert.Equal(_hat, Shown(VisualSlot.Head));
        As(_b, () => Visuals.Set(_player.Entity, VisualOverride.Show(VisualSlot.Head, _food)));
        End(_b);
        Sweep();
        Assert.Equal(_hat, Shown(VisualSlot.Head));
    }

    [Fact]
    public void Of_two_slots_for_one_place_the_first_filled_one_of_the_sheet_shows()
    {
        var second = Register(_a, "second", order: 2);
        var first = Register(_a, "first", order: 1);
        As(_a, () =>
        {
            Visuals.SetSlotLook(second, VisualSlot.Head);
            Visuals.SetSlotLook(first, VisualSlot.Head);
        });
        Assert.Equal([first, second], Visuals.SlotLooks.Select(l => l.Slot));
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(second, _food);
        Sweep();
        Assert.Equal(_food, Shown(VisualSlot.Head));
        Put(first, _hat);
        Sweep();
        Assert.Equal(_hat, Shown(VisualSlot.Head));
        Put(first, default);
        Sweep();
        Assert.Equal(_food, Shown(VisualSlot.Head));
    }

    [Fact]
    public void What_is_no_glider_is_left_out_of_the_glider_and_told_once()
    {
        var slot = Register(_a, "wing");
        As(_a, () => Visuals.SetSlotLook(slot, VisualSlot.Glider));
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _hat);
        Sweep();
        Sweep();
        Assert.Null(Shown(VisualSlot.Glider));
        Assert.Equal(1, Warnings("is no glider"));
        Put(slot, _eagle);
        Sweep();
        Assert.Equal(_eagle, Shown(VisualSlot.Glider));
    }

    [Fact]
    public void A_body_slot_an_unknown_flag_and_kilns_own_slot_are_refused()
    {
        var slot = Register(_a, "hat");
        Assert.Throws<ArgumentException>(() => As(_a, () => Visuals.SetSlotLook(slot, VisualSlot.Hair)));
        Assert.Throws<ArgumentException>(() => As(_a, () => Visuals.SetSlotLook(slot, VisualSlot.Head, (VisualOverrideFlags)0x4000)));
        Assert.Null(Visuals.SlotLookOf(slot));
        As(_a, () => Visuals.AddGliderSlot());
        var own = Visuals.GliderSlot!;
        As(_a, () => Visuals.SetSlotLook(own, VisualSlot.Head));
        Assert.Equal(VisualSlot.Glider, Visuals.SlotLookOf(own)!.Shown);
        Assert.Equal(1, Warnings("Kiln's own slot kiln:glider"));
    }

    [Fact]
    public void A_late_call_changes_nothing()
    {
        var slot = Register(_b, "hat");
        End(_a);
        As(_a, () =>
        {
            Visuals.SetSlotLook(slot, VisualSlot.Head);
            Assert.False(Visuals.ClearSlotLook(slot));
            Assert.Null(Visuals.AddGliderSlot());
        });
        Assert.Empty(Visuals.SlotLooks);
        Assert.Null(Visuals.GliderSlot);
    }

    // ---- the slot for a glider ----

    private ExtraEquipmentSlot Ask(ModContext mod)
    {
        var slot = As(mod, Visuals.AddGliderSlot);
        Assert.NotNull(slot);
        return slot;
    }

    [Fact]
    public void An_opener_waiting_for_storage_does_not_block_a_storage_predicate_reading_the_slot()
    {
        _kit.Run(VisualsRuntime.EnsureStarted);
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var storage = typeof(PlayerStorageRuntime).GetField("Gate", flags)!.GetValue(null)!;
        var shared = typeof(GliderSlots).GetField("Shared", flags)!.GetValue(null)!;
        var slot = typeof(SharedSlot).GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(shared)!;
        Exception? error = null;
        var opener = new Thread(() =>
        {
            try { GliderSlots.Ask(_a); }
            catch (Exception e) { error = e; }
        });
        bool waiting, canRead;
        lock (storage)
        {
            opener.Start();
            waiting = SpinWait.SpinUntil(() => (opener.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 5000);
            // A predicate may call Visuals.GliderSlot here. Probe the lock with a bound so a regression cannot hang the suite.
            canRead = Monitor.TryEnter(slot, 1000);
            if (canRead) Monitor.Exit(slot);
        }
        Assert.True(opener.Join(5000));
        Assert.Null(error);
        Assert.True(waiting);
        Assert.True(canRead);
        Assert.NotNull(Visuals.GliderSlot);
    }

    [Fact]
    public void A_full_storage_budget_retries_with_one_owner_and_recovers_when_room_returns()
    {
        As(_b, () =>
        {
            for (var i = 0; i < StorageNative.MaxSlotsPlayer / StorageNative.MaxSlots; i++)
                Items.RegisterPlayerStorage("bag" + i, StorageNative.MaxSlots, StorageFilter.Any);
        });
        Assert.Null(As(_a, Visuals.AddGliderSlot));
        _kit.Step(100);
        var before = Backend.Current.OwnerCreate("test:before");
        _kit.Step(650);
        var after = Backend.Current.OwnerCreate("test:after");
        // about twenty tries in that time: one owner each would show, another service's own on its first use may be among them
        Assert.InRange(after - before, 1UL, 5UL);
        Assert.Null(Visuals.GliderSlot);
        End(_b);
        _kit.Step(650);
        Assert.Same(Visuals.GliderSlot, Assert.Single(_kit.Run(PlayerStorageRuntime.EquipmentSlots)));
    }

    [Fact]
    public void A_joined_client_cannot_leave_requests_or_links_for_a_later_host()
    {
        var slot = Register(_a, "hat");
        var host = new VisualsRuntimeTests.MockVisualsHost { IsClient = true, IsHosting = false, ServerWorldSession = 0 };
        VisualsRuntime.Reset(host);
        As(_a, () =>
        {
            Assert.Null(Visuals.AddGliderSlot());
            Visuals.SetSlotLook(slot, VisualSlot.Head);
            Assert.Null(Visuals.SlotLookOf(slot));
            Assert.False(Visuals.ClearSlotLook(slot));
        });
        host.IsHosting = true;
        host.ServerWorldSession = 1;
        _kit.Run(GliderSlots.Pump);
        Assert.Null(Visuals.GliderSlot);
        Assert.Empty(Visuals.SlotLooks);
        Assert.NotNull(Ask(_a));
        As(_a, () => Visuals.SetSlotLook(slot, VisualSlot.Head));
        host.IsHosting = false;
        Assert.False(As(_a, () => Visuals.ClearSlotLook(slot)));
        host.IsHosting = true;
        Assert.NotNull(Visuals.SlotLookOf(slot));
    }

    [Fact]
    public void No_mod_asks_no_slot_and_the_first_one_that_asks_brings_it()
    {
        _kit.Step(100);
        Assert.Null(Visuals.GliderSlot);
        Assert.Empty(_kit.Run(PlayerStorageRuntime.EquipmentSlots));
        var slot = Ask(_a);
        Assert.Equal((CosmeticGliderSlot.FullId, Key), (slot.FullId, slot.Storage.FullKey));
        Assert.Equal(new SlotLook(slot, VisualSlot.Glider, VisualOverrideFlags.None), Assert.Single(Visuals.SlotLooks));
        Assert.True(_kit.Run(() => slot.Accepts(_eagle)));
        Assert.True(_kit.Run(() => slot.Accepts(_first)));
        Assert.False(_kit.Run(() => slot.Accepts(_hat)));
        Assert.False(_kit.Run(() => slot.Accepts(_food)));
    }

    [Fact]
    public void Two_mods_ask_for_one_slot_and_one_leaving_takes_nothing()
    {
        var slot = Ask(_a);
        Assert.Same(slot, Ask(_b));
        Assert.Same(slot, Ask(_a));
        Assert.Single(_kit.Run(PlayerStorageRuntime.EquipmentSlots));
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _eagle);
        Sweep();
        End(_a);
        _kit.Step(GliderSlots.GraceSteps + 10);
        Assert.Same(slot, Visuals.GliderSlot);
        Assert.Equal(_eagle, In(slot));
        Assert.Equal(_eagle, Shown(VisualSlot.Glider));
    }

    [Fact]
    public void A_mod_that_reloads_leaves_the_glider_where_it_is()
    {
        var slot = Ask(_a);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _eagle);
        Sweep();
        End(_a);
        _kit.Step(GliderSlots.GraceSteps - 100);
        Assert.Equal(_eagle, Shown(VisualSlot.Glider));
        Assert.Same(slot, Ask(NewMod("mod-a")));
        _kit.Step(GliderSlots.GraceSteps + 10);
        Assert.Equal(_eagle, In(slot));
        Assert.Equal(_eagle, Shown(VisualSlot.Glider));
    }

    // What follows in the game, the way back to the backpack, is kiln.items.storage's (native/services/items/tests, "gone:_e1.ring"):
    // here it is enough that the item is the storage service's again, under the slot's key.
    [Fact]
    public void The_last_asker_gone_ends_the_slot_and_hands_the_glider_to_the_storage_service()
    {
        var slot = Ask(_a);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _eagle);
        Sweep();
        End(_a);
        _kit.Step(GliderSlots.GraceSteps + 2);
        Assert.Null(Visuals.GliderSlot);
        Sweep();
        Assert.Null(Shown(VisualSlot.Glider));
        Assert.Empty(_kit.Run(PlayerStorageRuntime.EquipmentSlots));
        Assert.Equal(new HarnessStorageRecord(0, _eagle, 1), Assert.Single(_kit.PlayerStorage.Parked(_player, Key)));

        // a mod asks again: the glider is back in the slot
        Assert.Same(slot, Ask(_b));
        _kit.Step(2);
        Sweep();
        Assert.Equal(_eagle, In(slot));
        Assert.Equal(_eagle, Shown(VisualSlot.Glider));
        Assert.Empty(_kit.PlayerStorage.Parked(_player, Key));
    }

    [Fact]
    public void A_glider_the_item_list_gains_fits_and_the_one_in_the_slot_stays()
    {
        var slot = Ask(_a);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _eagle);
        Sweep();
        var later = Glider("Test_Glider_Later");
        var holder = _kit.Run(() => slot.Storage.EntityOf(_player.Entity));
        var registration = slot.Storage;
        var changes = new List<ExtraEquipmentChangedEvent>();
        using var sub = _kit.Run(() => Events.On<ExtraEquipmentChangedEvent>(changes.Add));
        Assert.False(_kit.Run(() => slot.Accepts(later)));
        _kit.Step();
        // A restore following the next service tick must not park a newly defined glider as filtered.
        Assert.True(_kit.Run(() => slot.Accepts(later)));
        changes.Clear();
        var joining = _kit.Players.Join("Joining", 2, position: default(WorldPosition));
        _kit.Step(2);
        _kit.PlayerStorage.JoinAndRestore(joining, new HarnessStorageCopy(Key, 1, [new(0, later, 1)]));
        _kit.Step(130);
        Assert.Same(slot, Visuals.GliderSlot);
        Assert.Same(registration, slot.Storage);
        Assert.Equal(holder, _kit.Run(() => slot.Storage.EntityOf(_player.Entity)));
        var restored = Assert.Single(changes);
        Assert.Equal((joining.Entity, later), (restored.Player, restored.Current!.Item));
        Assert.Equal(later, _kit.Run(() => slot.Equipped(joining.Entity))?.Item);
        Assert.True(_kit.Run(() => slot.Accepts(later)));
        Assert.Equal(_eagle, In(slot));
        Assert.Equal(_eagle, Shown(VisualSlot.Glider));
        Assert.Empty(_kit.PlayerStorage.Parked(_player, Key));
    }

    [Fact]
    public void A_cosmetic_mod_leaving_while_another_asks_closes_its_filter_without_moving_the_item()
    {
        var look = _kit.Items.AddItem("Test_Limited_Wing", 1, ItemCategory.Tools);
        var blocks = new object();
        GliderSlots.AskFor(blocks, look);
        var slot = Ask(_a);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, look);
        Sweep();
        Assert.True(_kit.Run(() => slot.Accepts(look)));
        GliderSlots.Forget(blocks);
        _kit.Step();
        Assert.False(_kit.Run(() => slot.Accepts(look)));
        Sweep();
        Assert.Equal(look, In(slot)); // still retrievable
        Assert.Null(Shown(VisualSlot.Glider));
        GliderSlots.AskFor(blocks, look);
        _kit.Step();
        Assert.True(_kit.Run(() => slot.Accepts(look)));
        Sweep();
        Assert.Equal(look, Shown(VisualSlot.Glider));
    }

    [Fact]
    public void A_mods_cosmetic_glider_brings_the_slot_by_itself_and_fits_though_it_is_no_equipment()
    {
        _kit.Run(VisualsRuntime.EnsureStarted);
        var look = _kit.Items.AddItem("Test_Cosmetic_Glider", 1, ItemCategory.Tools);  // no equipment type: no real glider
        var blocks = new object();
        _kit.Run(() => GliderSlots.AskFor(blocks, look));
        _kit.Step(2);
        var slot = Visuals.GliderSlot;
        Assert.NotNull(slot);
        Assert.True(_kit.Run(() => slot.Accepts(look)));
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, look);
        Sweep();
        Assert.Equal(look, Shown(VisualSlot.Glider));

        // the blocks compile again (a reload): forgotten and asked for in one go, nothing moves
        _kit.Run(() =>
        {
            GliderSlots.Forget(blocks);
            GliderSlots.AskFor(blocks, look);
        });
        _kit.Step(130);
        Assert.Equal(look, In(slot));
        Assert.Equal(look, Shown(VisualSlot.Glider));

        _kit.Run(() => GliderSlots.Forget(blocks));
        _kit.Step(GliderSlots.GraceSteps + 2);
        Assert.Null(Visuals.GliderSlot);
        Assert.Equal(look, Assert.Single(_kit.PlayerStorage.Parked(_player, Key)).Item);
    }

    [Fact]
    public void Putting_a_glider_in_is_told_on_join_and_on_every_change_but_never_as_worn_equipment()
    {
        var slot = Ask(_a);
        var seen = new List<ExtraEquipmentChangedEvent>();
        var worn = 0;
        using var extra = _kit.Run(() => Events.On<ExtraEquipmentChangedEvent>(seen.Add));
        using var equipped = _kit.Run(() => Events.On<PlayerEquipmentChangedEvent>(_ => worn++));
        _kit.PlayerStorage.JoinAndRestore(_player, new HarnessStorageCopy(Key, 1, [new(0, _eagle, 1)]));
        Sweep();
        var join = Assert.Single(seen);
        Assert.Null(join.Previous);
        Assert.Equal((_player.Entity, slot, _eagle), (join.Player, join.Slot, join.Current!.Item));
        Put(slot, _first);
        Sweep();
        Assert.Equal((_eagle, _first), (seen[1].Previous!.Item, seen[1].Current!.Item));
        Put(slot, default);
        Sweep();
        Assert.Equal((3, 0), (seen.Count, worn));
        Assert.Null(seen[2].Current);
    }

    [Fact]
    public void A_death_leaves_the_glider_in_the_slot()
    {
        var slot = Ask(_a);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        Put(slot, _eagle);
        _kit.PlayerStorage.Die(_player, EntityId.None, HarnessTombstoneMode.Everything);
        Sweep();
        Assert.Equal(_eagle, In(slot));
    }

    [Fact]
    public void A_missing_glider_override_leaves_the_lower_owner_and_never_returns_after_clear()
    {
        var who = _player.Entity;
        As(_a, () => Visuals.Set(who, VisualOverride.Show(VisualSlot.Glider, _first)));
        try
        {
            StandInItems.Add(_eagle.Value);
            As(_b, () => Visuals.Set(who, [VisualOverride.Show(VisualSlot.Glider, _eagle, priority: 2), VisualOverride.Hide(VisualSlot.Head)]));
            Assert.Equal(_first, Shown(VisualSlot.Glider));
            Assert.True(_kit.Visuals.Effective(who, VisualSlot.Head)!.Value.Hidden);
            StandInItems.Set([]);
            Sweep();
            Assert.Equal(_eagle, Shown(VisualSlot.Glider));
            StandInItems.Add(_eagle.Value);
            Sweep();
            Assert.Equal(_first, Shown(VisualSlot.Glider));
            As(_b, () => Visuals.Clear(who, VisualSlot.Glider));
            StandInItems.Set([]);
            Sweep();
            Assert.Equal(_first, Shown(VisualSlot.Glider));
        }
        finally { StandInItems.Set([]); }
    }

    [Fact]
    public void The_glide_event_gets_the_shown_glider_but_no_try_on()
    {
        var slot = Ask(_a);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        uint? Seen() => _kit.Run(() => PlayerStateWatch.ShownGlider!(_player.Entity));
        Assert.Null(Seen());  // the worn one
        Put(slot, _eagle);
        Sweep();
        Assert.Equal(_eagle.Value, Seen());
        As(_b, () => Visuals.Set(_player.Entity, VisualOverride.Show(VisualSlot.Glider, _first)));
        Assert.Equal(_first.Value, Seen());
        As(_b, () => Visuals.Set(_player.Entity, VisualOverride.Show(VisualSlot.Glider, _food)));  // opens no wing: the worn one shows
        Assert.Null(Seen());
    }
}
