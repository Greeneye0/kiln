// SPDX-License-Identifier: MIT
// The one cloak slot all mods share (Visuals.AddCloakSlot, 1.0) and VisualSlot.Cloak, on the test kit's player storage: who
// keeps the slot there, what fits, how the worn cloak reaches the list Kiln clients draw (kiln:body-parts), its place among the
// other looks and beside the parts of the character's own look, and what goes when a mod, a player or the world does.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class CloakSlotTests : IDisposable
{
    private const string Key = "kiln:_e1.cloak";
    private static readonly VisualColors Red = VisualColors.All(new Color(200, 0, 0)), Blue = VisualColors.All(new Color(0, 0, 200));

    private readonly PlainBackend _plain;
    private readonly KilnHarness _kit = new();
    private readonly ModContext _a, _b;
    private readonly FakePlayer _player;
    private readonly ItemId _wool, _silk, _dye, _hat;
    private readonly object _blocks = new();

    public CloakSlotTests(PlainBackend plain)
    {
        _plain = plain;
        (_a, _b) = (NewMod("mod-a"), NewMod("mod-b"));
        _wool = _kit.Items.AddItem("Test_Cloak_Wool", 1, ItemCategory.Equipment);
        _silk = _kit.Items.AddItem("Test_Cloak_Silk", 1, ItemCategory.Equipment);
        _dye = _kit.Items.AddItem("Test_Dye", 10, ItemCategory.ColorPalette);
        _hat = _kit.Items.AddItem("Test_Hat", 1, ItemCategory.Equipment);
        _player = _kit.Players.Join("Test", 1, position: default(WorldPosition));
        CloakPaint.ColorsOverride = item => item == _dye.Value ? (0x010203u, 0x040506u, 0x070809u) : null;
        _kit.Step(2);
    }

    public void Dispose()
    {
        CloakPaint.ColorsOverride = null;
        try
        {
            CloakSlots.Forget(_blocks);
            _kit.Dispose();
            BodyPartSync.Reset();
            VisualsRuntime.Reset();
        }
        finally
        {
            _plain.Restore();
        }
    }

    private static ModContext NewMod(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0", Path.GetTempPath()),
        Backend.Current.OwnerCreate("mod:" + id), Path.GetTempPath());

    private T As<T>(ModContext mod, Func<T> call) => _kit.Run(() =>
    {
        var outer = HostAccess.Current;
        HostAccess.Current = mod;
        try { return call(); }
        finally { HostAccess.Current = outer; }
    });

    private void As(ModContext mod, Action call) => As(mod, () => { call(); return 0; });

    private void End(ModContext mod) => _kit.Run(() =>
    {
        mod.Retire();
        Backend.Current.OwnerRevoke(mod.Owner);
    });

    private void Sweep() => _kit.Step(SlotLooksRuntime.SweepSteps + 1);

    private ItemId? In(ExtraEquipmentSlot slot) => _kit.Run(() => slot.Equipped(_player.Entity))?.Item;

    private void Put(ExtraEquipmentSlot slot, ItemId item)
    {
        var holder = _kit.Items.Of(_kit.Run(() => slot.Storage.EntityOf(_player.Entity)))!;
        holder.Clear();
        if (!item.IsNone) Assert.Equal(1, holder.Put(item));
    }

    private VisualOverride? Seen() => _kit.Run(() => Visuals.Effective(_player.Entity, VisualSlot.Cloak));

    /// <summary>The row Kiln clients draw in Kiln's place.</summary>
    private PlacedRow? Row() => BodyPartSync.Held.GetValueOrDefault(_player.Entity.Value)?.Parts
        .Where(p => p.Place == CloakSlots.Number).Select(p => (PlacedRow?)p).SingleOrDefault();

    /// <summary>A mod with two cloaks is loaded, and the player's storages are there.</summary>
    private ExtraEquipmentSlot Ready()
    {
        _kit.Run(VisualsRuntime.EnsureStarted);
        _kit.Run(() =>
        {
            CloakSlots.AskFor(_blocks, _wool);
            CloakSlots.AskFor(_blocks, _silk);
        });
        _kit.Step(2);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        return Visuals.CloakSlot!;
    }

    // ---- the slot ----

    [Fact]
    public void Nobody_asks_nobody_pays()
    {
        _kit.Run(VisualsRuntime.EnsureStarted);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step(50);
        Assert.Null(Visuals.CloakSlot);
        Assert.Null(Visuals.GliderSlot);
        Assert.Empty(_kit.Run(PlayerStorageRuntime.EquipmentSlots));
        Assert.Empty(Visuals.SlotLooks);
        Assert.Empty(BodyPartSync.Held);
        Assert.Null(BodyPlaces.Find(CloakSlots.Place));
        Assert.Null(Seen());
    }

    [Fact]
    public void AddCloakSlot_alone_opens_an_empty_slot_that_accepts_only_later_definitions()
    {
        var asked = As(_a, Visuals.AddCloakSlot);
        Assert.NotNull(asked);
        _kit.Step(200);
        Assert.Same(asked, Visuals.CloakSlot);
        Assert.Same(asked, Assert.Single(_kit.Run(PlayerStorageRuntime.EquipmentSlots)));
        Assert.False(_kit.Run(() => asked.Accepts(_wool)));
        Assert.False(_kit.Run(() => asked.Accepts(_hat)));
        _kit.Run(() => CloakSlots.AskFor(_blocks, _wool));
        _kit.Step(2);
        Assert.Same(asked, Visuals.CloakSlot);
        Assert.True(_kit.Run(() => asked.Accepts(_wool)));
        Assert.False(_kit.Run(() => asked.Accepts(_hat)));
        // the cloak's mod goes while the other still asks: the slot stays for what is in it
        _kit.Run(() => CloakSlots.Forget(_blocks));
        _kit.Step(SharedSlot.GraceSteps + 10);
        Assert.NotNull(Visuals.CloakSlot);
    }

    [Fact]
    public async Task The_last_definition_closes_admission_even_while_the_slot_stays_open()
    {
        var slot = Ready();
        As(_a, Visuals.AddCloakSlot);
        _player.Inventory.Put(_wool);
        Assert.Single(_kit.Run(() => EquipmentSnapshot.Read(_player.Entity, [slot])).Choices);
        _kit.Run(() => CloakSlots.Forget(_blocks));
        _kit.Step();
        Assert.False(_kit.Run(() => slot.Accepts(_wool)));
        Assert.Empty(_kit.Run(() => EquipmentSnapshot.Read(_player.Entity, [slot])).Choices);
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Available));
        var result = await _kit.Run(() => slot.Equip(_player.Entity, Items.Read(_player.Entity)!.Slots.Single(s => !s.IsEmpty)));
        Assert.Equal(ItemsStatus.Filtered, result.Status);
        _kit.Run(() => CloakSlots.AskFor(_blocks, _silk));
        _kit.Step();
        Assert.True(_kit.Run(() => slot.Accepts(_silk)));
        Assert.False(_kit.Run(() => slot.Accepts(_wool)));
    }

    [Fact]
    public void Five_mods_reloading_in_reverse_keep_the_same_holder_and_replace_the_choices()
    {
        _kit.Run(VisualsRuntime.EnsureStarted);
        var mods = Enumerable.Range(0, 5).Select(_ => new object()).ToArray();
        var cloaks = Enumerable.Range(0, 20).Select(i => _kit.Items.AddItem($"Cloak_{i}", 1, ItemCategory.Equipment)).ToArray();
        void Register(int i) => CloakSlots.AskFor(mods[i / 4], cloaks[i]);
        _kit.Run(() => { for (int i = 0; i < cloaks.Length; i++) Register(i); });
        _kit.Step(2);
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        var slot = Visuals.CloakSlot!;
        Put(slot, cloaks[7]);
        var holder = _kit.Run(() => slot.Storage.EntityOf(_player.Entity));
        _kit.Run(() => Array.ForEach(mods, CloakSlots.Forget));
        _kit.Step();
        Assert.Equal(cloaks[7], In(slot));
        Assert.All(cloaks, id => Assert.False(_kit.Run(() => slot.Accepts(id))));
        _kit.Run(() => { for (int i = cloaks.Length - 1; i >= 0; i--) Register(i); });
        _kit.Step();
        Assert.Same(slot, Visuals.CloakSlot);
        Assert.Equal(holder, _kit.Run(() => slot.Storage.EntityOf(_player.Entity)));
        Assert.Equal(cloaks[7], In(slot));
        Assert.All(cloaks, id => Assert.True(_kit.Run(() => slot.Accepts(id))));
        _kit.Run(() => Array.ForEach(mods, CloakSlots.Forget));
    }

    [Fact]
    public void One_slot_for_all_mods_that_goes_with_the_last()
    {
        _kit.Run(() => CloakSlots.AskFor(_blocks, _wool));
        var slot = As(_a, Visuals.AddCloakSlot);
        Assert.NotNull(slot);
        Assert.Same(slot, As(_b, Visuals.AddCloakSlot));
        _kit.Step(2);
        Assert.Same(slot, Assert.Single(_kit.Run(PlayerStorageRuntime.EquipmentSlots)));
        Assert.Equal((CloakSlot.FullId, Key, "Cloak"), (slot.FullId, slot.Storage.FullKey, slot.DisplayName));
        Assert.Equal(VisualSlot.Cloak, Visuals.SlotLookOf(slot)!.Shown);
        End(_a);
        _kit.Run(() => CloakSlots.Forget(_blocks));
        _kit.Step(SharedSlot.GraceSteps + 10);
        Assert.Same(slot, Visuals.CloakSlot);
        End(_b);
        _kit.Step(SharedSlot.GraceSteps + 2);
        Assert.Null(Visuals.CloakSlot);
        Assert.Null(BodyPlaces.Find(CloakSlots.Place));
        Assert.Null(As(_b, Visuals.AddCloakSlot));  // a late call
        Assert.Null(BodyPlaces.Find(CloakSlots.Place));
        Assert.Empty(_kit.Run(PlayerStorageRuntime.EquipmentSlots));
    }

    [Fact]
    public void The_gliders_slot_and_the_cloaks_stand_side_by_side_and_leave_alone()
    {
        var wings = new object();
        _kit.Run(() =>
        {
            GliderSlots.AskFor(wings, _hat);
            CloakSlots.AskFor(_blocks, _wool);
        });
        var glider = As(_a, Visuals.AddGliderSlot)!;
        var cloak = As(_b, Visuals.AddCloakSlot)!;
        _kit.Step(2);
        Assert.Equal([glider, cloak], _kit.Run(PlayerStorageRuntime.EquipmentSlots));
        End(_a);
        _kit.Run(() => GliderSlots.Forget(wings));
        _kit.Step(SharedSlot.GraceSteps + 2);
        Assert.Null(Visuals.GliderSlot);
        Assert.Same(cloak, Assert.Single(_kit.Run(PlayerStorageRuntime.EquipmentSlots)));
        Assert.Same(cloak, Visuals.CloakSlot);
    }

    [Fact]
    public void Only_the_mods_cloaks_fit_and_a_new_one_fits_at_once()
    {
        var slot = Ready();
        Assert.True(_kit.Run(() => slot.Accepts(_wool)));
        Assert.False(_kit.Run(() => slot.Accepts(_hat)));
        var other = new object();
        _kit.Run(() => CloakSlots.AskFor(other, _hat));
        _kit.Step();
        Assert.True(_kit.Run(() => slot.Accepts(_hat)));
        _kit.Run(() => CloakSlots.Forget(other));
        _kit.Step();
        Assert.False(_kit.Run(() => slot.Accepts(_hat)));
    }

    [Fact]
    public void Putting_one_on_and_taking_it_off_are_changes_of_what_the_player_is_seen_in()
    {
        var slot = Ready();
        var told = new List<SeenGearChangedEvent>();
        _kit.Run(() => Events.On<SeenGearChangedEvent>(e => { if (e.Slot == VisualSlot.Cloak) told.Add(e); }));
        _kit.Step(SeenGearWatch.Every + 1);
        Assert.Empty(told);
        Put(slot, _wool);
        Sweep();
        _kit.Step(SeenGearWatch.Every + 1);
        Assert.Equal((_player.Entity, _wool), (Assert.Single(told).Player, told[0].Now.Item));
        Put(slot, ItemId.None);
        Sweep();
        _kit.Step(SeenGearWatch.Every + 1);
        Assert.Equal((2, _wool, false), (told.Count, told[1].Before.Item, told[1].Now.IsShown));
    }

    // ---- no player loses a cloak ----

    [Fact]
    public void A_stand_in_in_the_cloak_slot_keeps_the_saved_part_and_the_same_item()
    {
        var slot = Ready();
        var saved = new PlacedRow(CloakSlots.Number, _silk.Value, 0, 0, 0, 0);
        _kit.Run(() => BodyPartSync.Set(_player.Entity, new PlacedDraw([saved], [])));
        Put(slot, _wool);
        Sweep();
        Assert.Equal(_wool.Value, Row()?.Item);
        try
        {
            StandInItems.Add(_wool.Value);
            Sweep();
            Assert.Equal(_wool, In(slot));
            Assert.Equal(saved, Row());
            Assert.Null(Seen());
            StandInItems.Set([]);
            Sweep();
            Assert.Equal(_wool.Value, Row()?.Item);
            Assert.Equal(_wool, In(slot));
        }
        finally { StandInItems.Set([]); }
    }

    [Fact]
    public void A_mod_that_goes_leaves_its_cloak_in_the_slot_unseen_while_another_asks_and_shows_it_again_when_it_is_back()
    {
        var slot = Ready();
        As(_a, Visuals.AddCloakSlot);
        Put(slot, _wool);
        Sweep();
        Assert.Equal(_wool, Seen()?.Item);
        _kit.Run(() => CloakSlots.Forget(_blocks));
        Sweep();
        Assert.Equal(_wool, In(slot));
        Assert.Null(Seen());
        Assert.Null(Row());
        _kit.Run(() => CloakSlots.AskFor(_blocks, _wool));
        Sweep();
        Assert.Equal(_wool, Seen()?.Item);
    }

    [Fact]
    public void After_the_last_mod_the_cloak_is_kept_for_the_player()
    {
        var slot = Ready();
        Put(slot, _wool);
        Sweep();
        _kit.Run(() => CloakSlots.Forget(_blocks));
        _kit.Step(SharedSlot.GraceSteps + 2);
        Assert.Null(Visuals.CloakSlot);
        Assert.Null(Row());
        Assert.Equal(_wool, Assert.Single(_kit.PlayerStorage.Parked(_player, Key)).Item);
    }

    [Fact]
    public void A_death_leaves_the_cloak_in_the_slot()
    {
        var slot = Ready();
        Put(slot, _wool);
        _kit.PlayerStorage.Die(_player, EntityId.None, HarnessTombstoneMode.Everything);
        Sweep();
        Assert.Equal(_wool, In(slot));
    }

    [Fact]
    public void A_character_comes_back_with_its_cloak_on()
    {
        _kit.Run(VisualsRuntime.EnsureStarted);
        _kit.Run(() => CloakSlots.AskFor(_blocks, _wool));
        _kit.Step(2);
        _kit.PlayerStorage.JoinAndRestore(_player, new HarnessStorageCopy(Key, 1, [new(0, _wool, 1)]));
        Sweep();
        Assert.Equal(_wool, In(Visuals.CloakSlot!));
        Assert.Equal(_wool.Value, Row()?.Item);
    }

    // ---- what is seen ----

    [Fact]
    public void The_worn_cloak_is_drawn_in_kilns_place_and_follows_the_slot()
    {
        var slot = Ready();
        var told = new List<(EntityId, VisualSlot)>();
        As(_b, () => Visuals.EffectiveChanged += (who, at) => told.Add((who, at)));
        Put(slot, _wool);
        Sweep();
        Assert.Equal(new PlacedRow(CloakSlots.Number, _wool.Value, 7, 0xFFFFFF, 0xFFFFFF, 0xFFFFFF), Row());
        Put(slot, _silk);
        Sweep();
        Assert.Equal(_silk.Value, Row()?.Item);
        Put(slot, default);
        Sweep();
        Assert.Null(Row());
        Assert.Empty(BodyPartSync.Held);
        Assert.Equal(Enumerable.Repeat((_player.Entity, VisualSlot.Cloak), 3), told);
        Assert.Empty(_kit.Visuals.Calls);  // native has no such slot and is never asked
    }

    [Fact]
    public void It_stands_beside_the_looks_own_parts_and_wins_in_its_place()
    {
        var slot = Ready();
        var tail = new PlacedRow(77, 5, 0, 0, 0, 0);
        var saved = new PlacedRow(CloakSlots.Number, 9, 0, 0, 0, 0);
        var region = Guid.NewGuid();
        _kit.Run(() => BodyPartSync.Set(_player.Entity, new PlacedDraw([tail, saved], [region])));
        Put(slot, _wool);
        Sweep();
        PlacedDraw Now() => BodyPartSync.Held[_player.Entity.Value];
        Assert.Equal([CloakSlots.Number, 77u], Now().Parts.Select(p => p.Place));
        Assert.Equal((_wool.Value, region), (Now().Parts[0].Item, Assert.Single(Now().Regions)));
        // the look changes under the cloak
        _kit.Run(() => BodyPartSync.Set(_player.Entity, new PlacedDraw([saved], [])));
        Assert.Equal(_wool.Value, Assert.Single(Now().Parts).Item);
        Put(slot, default);
        Sweep();
        Assert.Equal(9u, Assert.Single(Now().Parts).Item);
        _kit.Run(() => BodyPartSync.Set(_player.Entity, null));
        Assert.Empty(BodyPartSync.Held);
    }

    [Fact]
    public void A_mod_shows_hides_and_recolours_over_the_worn_one()
    {
        var slot = Ready();
        Put(slot, _wool);
        Sweep();
        As(_a, () => Visuals.Set(_player.Entity, VisualOverride.Recolor(VisualSlot.Cloak, Red)));
        Assert.Equal((_wool.Value, 0xC80000u), (Row()!.Value.Item, Row()!.Value.Color0));
        Assert.Equal((_wool, Red), (Seen()!.Value.Item, Seen()!.Value.Colors));
        As(_a, () => Visuals.Set(_player.Entity, VisualOverride.Show(VisualSlot.Cloak, _silk, _dye)));
        Assert.Equal((_silk.Value, 0x010203u, 0x070809u), (Row()!.Value.Item, Row()!.Value.Color0, Row()!.Value.Color2));
        As(_a, () => Visuals.Set(_player.Entity, VisualOverride.Hide(VisualSlot.Cloak)));
        Assert.Null(Row());
        Assert.True(Seen()!.Value.Hidden);
        Assert.Equal(_wool, In(slot));
        As(_a, () => Visuals.Clear(_player.Entity, VisualSlot.Cloak));
        Assert.Equal(_wool.Value, Row()?.Item);
        // with nothing worn too, and gone with the mod
        Put(slot, default);
        Sweep();
        As(_a, () => Visuals.Set(_player.Entity, [VisualOverride.Show(VisualSlot.Cloak, _silk), VisualOverride.Hide(VisualSlot.Head)]));
        Assert.Equal(_silk.Value, Row()?.Item);
        Assert.True(_kit.Visuals.Effective(_player.Entity, VisualSlot.Head)!.Value.Hidden);
        End(_a);
        Assert.Null(Row());
        Assert.Null(Seen());
    }

    [Fact]
    public void A_missing_cloak_override_leaves_the_worn_one_and_returns_with_its_own_colours()
    {
        var slot = Ready();
        Put(slot, _wool);
        Sweep();
        try
        {
            StandInItems.Add(_silk.Value);
            As(_a, () => Visuals.Set(_player.Entity, VisualOverride.Show(VisualSlot.Cloak, _silk) with { Colors = Blue }));
            Assert.Equal(_wool, Seen()?.Item);
            Assert.Equal(_wool.Value, Row()?.Item);
            StandInItems.Set([]);
            Sweep();
            Assert.Equal((_silk, Blue), (Seen()!.Value.Item, Seen()!.Value.Colors));
            StandInItems.Add(_silk.Value);
            Sweep();
            Assert.Equal(_wool.Value, Row()?.Item);
            End(_a);
            StandInItems.Set([]);
            Sweep();
            Assert.Equal(_wool, In(slot));
            Assert.NotEqual(_silk.Value, Row()?.Item);
        }
        finally { StandInItems.Set([]); }
    }

    [Fact]
    public void An_entity_purge_discards_even_a_cloak_that_was_never_drawn()
    {
        var who = _player.Entity;
        try
        {
            StandInItems.Add(_silk.Value);
            As(_a, () => Visuals.Set(who, VisualOverride.Show(VisualSlot.Cloak, _silk)));
            Assert.Null(Seen());
            Assert.Null(Row());
            _kit.Run(() => VisualsRuntime.PurgeEntity(who));
            StandInItems.Set([]);
            Sweep();
            Assert.Null(Seen());
            Assert.Null(Row());
        }
        finally { StandInItems.Set([]); }
    }

    [Fact]
    public void Another_mods_cloak_does_not_take_the_worn_ones_colours()
    {
        _kit.Run(VisualsRuntime.EnsureStarted);
        As(_b, () => Visuals.Set(_player.Entity, VisualOverride.Show(VisualSlot.Cloak, _wool, priority: -5) with { Colors = Blue }));
        As(_a, () => Visuals.Set(_player.Entity, VisualOverride.Show(VisualSlot.Cloak, _silk)));
        Assert.Equal((_silk.Value, 0xFFFFFFu), (Row()!.Value.Item, Row()!.Value.Color0));
        As(_a, () => Visuals.ClearAll(_player.Entity));
        Assert.Equal((_wool.Value, 0x0000C8u), (Row()!.Value.Item, Row()!.Value.Color0));
    }

    [Fact]
    public void A_players_leaving_takes_the_cloak_and_a_new_world_keeps_only_its_own()
    {
        var slot = Ready();
        Put(slot, _wool);
        Sweep();
        Assert.NotNull(Row());
        _kit.Run(BodyPartSync.ClearAll);  // the looks start over in the world the cloak belongs to
        Assert.Equal(_wool.Value, Row()?.Item);
        _kit.Run(() => VisualsRuntime.PurgeEntity(_player.Entity));
        Assert.Empty(BodyPartSync.Held);
    }

    [Fact]
    public void Another_extra_slot_can_show_a_cloak_too()
    {
        Ready();
        var pin = As(_a, () => Items.RegisterEquipmentSlot("pin", "Pin", _hat, StorageFilter.Any));
        As(_a, () => Visuals.SetSlotLook(pin, VisualSlot.Cloak));
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step(2);
        Put(pin, _hat);
        Sweep();
        Assert.Null(Row());  // no cloak
        Put(pin, _silk);
        Sweep();
        Assert.Equal(_silk.Value, Row()?.Item);
    }
}
