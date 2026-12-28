// SPDX-License-Identifier: MIT
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

public sealed class ExtraEquipmentTests : IDisposable
{
    private readonly KilnHarness _kit = new();
    private readonly ModContext _mod;
    private readonly FakePlayer _player;
    private readonly ItemId _ring, _other;

    public ExtraEquipmentTests()
    {
        _mod = HostAccess.CreateContext(new ModInfo("accessories", "Accessories", "1.0", Path.GetTempPath()),
            Backend.Current.OwnerCreate("mod:accessories"), Path.GetTempPath());
        _ring = _kit.Items.AddItem("Test_Ring", 1, ItemCategory.Equipment);
        _other = _kit.Items.AddItem("Test_Food", 5, ItemCategory.Consumables);
        _player = _kit.Players.Join("Test", 1, position: default(WorldPosition));
        _kit.Step(2);
    }

    public void Dispose() => _kit.Dispose();

    private ExtraEquipmentSlot Register(string id = "ring", string name = "Second ring") => _kit.Run(() =>
    {
        var outer = HostAccess.Current;
        HostAccess.Current = _mod;
        try
        {
            return Items.RegisterEquipmentSlot(id, name, _ring, StorageFilter.Categories(ItemCategory.Equipment)
                .And(StorageFilter.Where(i => i.Id == _ring)), "Jewellery", 3);
        }
        finally { HostAccess.Current = outer; }
    });

    [Fact]
    public void CheckingAnEmptyEquipmentListDoesNotAllocateEachTick()
    {
        _kit.Run(() =>
        {
            Assert.Empty(PlayerStorageRuntime.EquipmentSlots());
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; ++i) PlayerStorageRuntime.EquipmentSlots();
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        });
    }

    [Fact]
    public void DeclarationAndFilterBelongToOneMod()
    {
        Assert.Throws<ArgumentException>(() => Register("_bag"));
        Assert.Throws<ArgumentException>(() => Register(name: " "));
        Assert.Throws<ArgumentException>(() => Register(name: "bad\nname"));
        Assert.Throws<ArgumentException>(() => Register(name: new string('ä', 128)));
        Assert.Throws<ArgumentException>(() => _kit.Run(() => Items.RegisterEquipmentSlot("empty", "Empty", default)));
        var slot = Register();
        Assert.Equal(("ring", "accessories:ring", "Second ring", _ring, "Jewellery", 3),
            (slot.Id, slot.FullId, slot.DisplayName, slot.Icon, slot.Group, slot.Order));
        Assert.Throws<InvalidOperationException>(() => Register());
        Assert.Equal("accessories:_e1.ring", slot.Storage.FullKey);
        Assert.Equal(StorageDeath.Keep, slot.Storage.Death);
        Assert.Equal(1, slot.Storage.Slots);
        Assert.True(_kit.Run(() => slot.Accepts(_ring)));
        Assert.False(_kit.Run(() => slot.Accepts(_other)));
        Assert.False(_kit.Run(() => slot.Accepts(ItemId.None)));
    }

    [Fact]
    public void EquipmentSheetStaysCappedAt32SlotsToProtectFitsBitmask()
    {
        Assert.Equal(32, EquipmentSheet.MaxSlots);
        var second = HostAccess.CreateContext(new ModInfo("moreacc", "More", "1.0", Path.GetTempPath()),
            Backend.Current.OwnerCreate("mod:moreacc"), Path.GetTempPath());
        for (var i = 0; i < 32; i++) Register($"s{i:D2}", $"Slot {i}");
        _kit.Run(() =>
        {
            var outer = HostAccess.Current;
            HostAccess.Current = second;
            try
            {
                Items.RegisterEquipmentSlot("extra", "Extra", _ring, StorageFilter.Categories(ItemCategory.Equipment));
            }
            finally { HostAccess.Current = outer; }
        });
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        _player.Inventory.Put(_ring);
        var link = Connect(false);
        var sheet = Assert.Single(link.Updates);
        Assert.Equal(32, sheet.Slots.Length);
        Assert.Single(sheet.Pack);
        Assert.Equal(uint.MaxValue, sheet.Pack[0].Fits);
    }

    [Fact]
    public void NonEquipmentStoragesBeyond32DoNotCrowdOutExtraEquipmentSlots()
    {
        var bagsA = HostAccess.CreateContext(new ModInfo("bagsa", "Bags A", "1.0", Path.GetTempPath()),
            Backend.Current.OwnerCreate("mod:bagsa"), Path.GetTempPath());
        var bagsB = HostAccess.CreateContext(new ModInfo("bagsb", "Bags B", "1.0", Path.GetTempPath()),
            Backend.Current.OwnerCreate("mod:bagsb"), Path.GetTempPath());
        _kit.Run(() =>
        {
            var outer = HostAccess.Current;
            try
            {
                HostAccess.Current = bagsA;
                for (var i = 0; i < 20; i++) Items.RegisterPlayerStorage($"b{i}", 8, StorageFilter.Any);
                HostAccess.Current = bagsB;
                for (var i = 0; i < 20; i++) Items.RegisterPlayerStorage($"b{i}", 8, StorageFilter.Any);
            }
            finally { HostAccess.Current = outer; }
        });
        Register("charm", "Charm");
        Register("ring2", "Second Ring");
        Register("cloak", "Cloak");
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        _player.Inventory.Put(_ring);
        var link = Connect(false, expectedMirroredStorages: 40);
        var sheet = Assert.Single(link.Updates);
        Assert.Equal(3, sheet.Slots.Length);
        Assert.Equal(["accessories:charm", "accessories:cloak", "accessories:ring2"], sheet.Slots.Select(s => s.FullId).ToArray());
        Assert.Equal(40, link.MirroredStorages);
    }

    [Fact]
    public async Task CarriedRestoreAndDeathPreserveEquipmentAndPostOnlyChanges()
    {
        var slot = Register();
        var seen = new List<ExtraEquipmentChangedEvent>();
        _kit.Run(() => Events.On<ExtraEquipmentChangedEvent>(seen.Add));
        _kit.PlayerStorage.Join(_player);
        _kit.PlayerStorage.Restore(_player, PlayerStorageSource.Client, true, 9, new HarnessStorageCopy(slot.Storage.FullKey, 1,
            [new(0, _ring, 1)]));
        _kit.PlayerStorage.Apply(_player);
        _kit.Step(2);
        Assert.Equal(_ring, _kit.Run(() => slot.Equipped(_player.Entity))!.Item);
        var equipped = Assert.Single(seen);
        Assert.Null(equipped.Previous);
        Assert.Equal((_player.Entity, _ring, slot.DisplayName), (equipped.Player, equipped.Current!.Item, equipped.DisplayName));
        _kit.PlayerStorage.Die(_player, EntityId.None, HarnessTombstoneMode.Everything);
        _kit.Step();
        Assert.Single(seen);
        Assert.Equal(_ring, _kit.Run(() => slot.Equipped(_player.Entity))!.Item);
        var take = _kit.Run(() => Items.Take(slot.Storage.EntityOf(_player.Entity), _ring, 1));
        _kit.Step(2);
        Assert.Equal(ItemsStatus.Done, (await take).Status);
        Assert.Equal(2, seen.Count);
        Assert.Null(seen[1].Current);
        Assert.Equal(_ring, seen[1].Previous!.Item);
    }

    private ExtraEquipmentSlot Ready()
    {
        var slot = Register();
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        // Kiln.Saves reports its own managed row offline. Simulate the attached writer here.
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Available));
        return slot;
    }

    private InventorySlot Backpack() => _kit.Run(() => Items.Read(_player.Entity)!.Slots.Single(s => !s.IsEmpty));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnUnchangedMatchingItemMovesAndFullPackKeepsTheOriginal(bool hosting)
    {
        var slot = Ready();
        var link = Connect(hosting);
        void CheckSheet(ItemId expected)
        {
            Pass();
            if (hosting) Assert.Empty(link.Updates);
            else PlayerStorageMirror.ReceiveSheet(link.Updates.Last());
            var view = Assert.Single(Items.LocalExtraEquipment);
            Assert.Equal((slot.FullId, expected), (view.FullId, view.Item));
        }
        CheckSheet(ItemId.None);
        var player = _player.Entity;
        var holder = _kit.Run(() => slot.Storage.EntityOf(player));
        var moves = 0;
        // TestKit's v2 items table has no checked moves. Stand in only at the checked transaction.
        EquipmentWatch.Move = (from, source, to, count, destination) =>
        {
            moves++;
            Assert.Equal((_ring, 1), (source.Item, count));
            Assert.Equal(from == player ? holder : player, to);
            if (to == holder) Assert.True(destination!.IsEmpty);
            else Assert.Null(destination);
            var target = _kit.Items.Of(to)!;
            if (target.Put(source.Item) == 0)
                return Task.FromResult(MoveResult.Fail(ItemsStatus.NoRoom, MoveKind.Stack, from, to, "Full"));
            _kit.Items.Of(from)!.Clear();
            return Task.FromResult(new MoveResult(ItemsStatus.Done, MoveKind.Stack, from, to, 1, 1, 1, [], "", 0, false, 1, false));
        };
        _player.Inventory.Put(_other);
        var wrong = Backpack();
        Assert.Equal(ItemsStatus.Filtered, (await _kit.Run(() => slot.Equip(player, wrong))).Status);
        _player.Inventory.Clear();
        _player.Inventory.Put(_ring);
        var ring = Backpack();
        Assert.Equal(ItemsStatus.SlotChanged, (await _kit.Run(() => slot.Equip(player, wrong))).Status);
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Unavailable, CapabilityReason.Faulted));
        Assert.Equal(ItemsStatus.Unavailable, (await _kit.Run(() => slot.Equip(player, ring))).Status);
        Assert.Equal(0, moves);
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Available));
        var result = await _kit.Run(() => slot.Equip(player, ring));
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(0, _player.Inventory.Count(_ring));
        CheckSheet(_ring);
        Assert.Equal(_ring, _kit.Run(() => slot.Equipped(player))!.Item);
        Assert.Equal(ItemsStatus.NoRoom, (await _kit.Run(() => slot.Equip(player, ring))).Status);
        _player.Inventory.Put(_other, 2048);
        Assert.Equal(ItemsStatus.NoRoom, (await _kit.Run(() => slot.Unequip(player))).Status);
        Assert.Equal(_ring, _kit.Run(() => slot.Equipped(player))!.Item);
        _player.Inventory.Clear();
        Assert.True((await _kit.Run(() => slot.Unequip(player))).Succeeded);
        Assert.Equal(1, _player.Inventory.Count(_ring));
        Assert.Null(_kit.Run(() => slot.Equipped(player)));
        CheckSheet(ItemId.None);
        Assert.Equal(3, moves);
    }

    [Fact]
    public async Task AKitWithoutCharacterSavesAnswersUnavailableAndMovesNothing()
    {
        // What a mod's own TestKit test sees (docs/kiln/modding/inventory.md): no saves.player_storage, no move hook.
        var slot = Register();
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        _player.Inventory.Put(_ring);
        var pack = Backpack();
        Assert.True(_kit.Run(() => slot.Accepts(_ring)));
        Assert.Equal(ItemsStatus.Unavailable, (await _kit.Run(() => slot.Equip(_player.Entity, pack))).Status);
        _kit.Step(2);
        Assert.Null(_kit.Run(() => slot.Equipped(_player.Entity)));
        Assert.Equal(1, _player.Inventory.Count(_ring));
    }

    [Fact]
    public async Task UnpairedFallbackRefusesBothDirections()
    {
        var filled = Register();
        var empty = Register("another");
        _kit.PlayerStorage.Join(_player);
        _kit.PlayerStorage.Restore(_player, PlayerStorageSource.Server, false, 9,
            new HarnessStorageCopy(filled.Storage.FullKey, 1, [new(0, _ring, 1)]));
        _kit.PlayerStorage.Apply(_player);
        _kit.Step();
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Available));
        _player.Inventory.Put(_ring);
        var pack = Backpack();
        Assert.Equal(ItemsStatus.Refused, (await _kit.Run(() => filled.Unequip(_player.Entity))).Status);
        Assert.Equal(ItemsStatus.Refused, (await _kit.Run(() => empty.Equip(_player.Entity, pack))).Status);
        Assert.Equal(_ring, _kit.Run(() => filled.Equipped(_player.Entity))!.Item);
        Assert.Equal(1, _player.Inventory.Count(_ring));
    }

    [Fact]
    public void JoiningClientGetsRestoredItemAndAnOlderCopyCannotUndoTheClear()
    {
        var slot = Register();
        _kit.PlayerStorage.JoinAndRestore(_player, new HarnessStorageCopy(slot.Storage.FullKey, 1, [new(0, _ring, 1)]));
        _kit.Step();
        var link = Connect(false);
        var first = Assert.Single(link.Updates);
        PlayerStorageMirror.ReceiveSheet(first);
        var view = Assert.Single(Items.LocalExtraEquipment);
        Assert.Equal((slot.FullId, slot.DisplayName, _ring, 1), (view.FullId, view.DisplayName, view.Item, view.Count));
        Assert.True(first.Allows(0, -1));
        _kit.Run(_mod.Retire);
        Pass();
        var removed = link.Updates.Last();
        Assert.True(removed.Seq > first.Seq);
        PlayerStorageMirror.ReceiveSheet(removed);
        PlayerStorageMirror.ReceiveSheet(first);
        Assert.Empty(Items.LocalExtraEquipment);
    }

    [Fact]
    public void LosingTheChannelWhileTheLastSlotDisappearsStillSendsAClear()
    {
        Ready();
        var link = Connect(false);
        var first = Assert.Single(link.Updates);
        PlayerStorageMirror.ReceiveSheet(first);
        PlayerStorageMirror.AckSheet(_player.Entity, new(first.View, first.Seq));
        Assert.Single(Items.LocalExtraEquipment);
        link.Online = false;
        Pass();
        _kit.Run(_mod.Retire);
        Pass();
        Assert.Single(link.Updates);
        link.Online = true;
        Pass();
        var clear = link.Updates.Last();
        Assert.Empty(clear.Slots);
        Assert.NotEqual(first.View, clear.View);
        Pass(5100);
        Assert.Equal(3, link.Updates.Count);
        PlayerStorageMirror.ReceiveSheet(link.Updates.Last());
        Assert.Empty(Items.LocalExtraEquipment);
        PlayerStorageMirror.AckSheet(_player.Entity, new(clear.View, clear.Seq));
        Pass(60_000);
        Assert.Equal(3, link.Updates.Count);
    }

    [Fact]
    public void ATemporaryRosterGapCannotLoseTheLastSheetClear()
    {
        Ready();
        var link = Connect(false);
        var first = Assert.Single(link.Updates);
        PlayerStorageMirror.ReceiveSheet(first);
        PlayerStorageMirror.AckSheet(_player.Entity, new(first.View, first.Seq));
        Assert.Single(Items.LocalExtraEquipment);
        link.Listed = false;
        Pass();
        _kit.Run(_mod.Retire);
        link.Listed = true;
        Pass();
        var clear = link.Updates.Last();
        Assert.Empty(clear.Slots);
        Assert.NotEqual(first.View, clear.View);
        PlayerStorageMirror.ReceiveSheet(clear);
        Assert.Empty(Items.LocalExtraEquipment);
    }

    private sealed class Link(StorageMirrorViewer viewer, int expectedMirroredStorages = 0) : IStorageMirrorLink
    {
        internal readonly List<EquipmentSheet> Updates = [];
        internal int MirroredStorages;
        public bool Hosting => viewer.Local;
        public EntityId LocalPlayer => viewer.Local ? viewer.Player : default;
        public bool Listed = true;
        public IReadOnlyList<StorageMirrorViewer> Viewers() => Listed ? [viewer] : [];
        public bool Online = true;
        public bool CanSend(EntityId player) => Online && player == viewer.Player;
        public bool Send(EntityId player, StorageMirrorUpdate update)
        {
            Assert.Equal(expectedMirroredStorages, update.Storages.Length);
            MirroredStorages = update.Storages.Length;
            return true;
        }
        public bool SendPick(StorageAmmoPick pick) => false;
        public bool SendSheet(EntityId player, EquipmentSheet sheet)
        {
            Assert.Equal(viewer.Player, player);
            var w = new NetWriter();
            EquipmentSheet.Encode(sheet, w);
            var r = new NetReader(w.WrittenSpan);
            Updates.Add(EquipmentSheet.Decode(ref r));
            return true;
        }
    }

    private long _now;
    private Link Connect(bool local, int expectedMirroredStorages = 0)
    {
        var p = _kit.Run(() => Players.Find(_player.Entity))!;
        var link = new Link(new(p.Entity, p.AccountId, local, p.Handle, p.JoinedStep), expectedMirroredStorages);
        PlayerStorageMirror.UseLinkForTests(link);
        PlayerStorageMirror.Clock = () => _now;
        Pass();
        return link;
    }

    private void Pass(long ms = 300)
    {
        _now += ms;
        _kit.Run(PlayerStorageMirror.Pass);
    }

    // The server sends Kiln's own slot in English; each player's game names it in its language. A mod's names stay as they are.
    [Fact]
    public void KilnsGliderSlotIsNamedOnThePlayersSideAndAModsSlotAsItsModSays()
    {
        var kiln = new ExtraEquipmentSlotView(CosmeticGliderSlot.FullId, CosmeticGliderSlot.Name, CosmeticGliderSlot.Group, _ring, _ring, 1, 0);
        var other = new ExtraEquipmentSlotView("accessories:glider", CosmeticGliderSlot.Name, "Jewellery", _ring, default, 0, 0);
        Assert.Equal((KilnText.T("equipment_manager.cosmetic_glider"), KilnText.T("equipment_manager.appearance")), (kiln.DisplayName, kiln.Group));
        Assert.Equal((CosmeticGliderSlot.Name, "Jewellery"), (other.DisplayName, other.Group));

        var w = new NetWriter();
        EquipmentSheet.Encode(new EquipmentSheet(1, 1, [kiln, other], [], ItemsStatus.Done), w);
        var r = new NetReader(w.WrittenSpan);
        var got = EquipmentSheet.Decode(ref r);
        Assert.Equal([(CosmeticGliderSlot.Name, CosmeticGliderSlot.Group), (CosmeticGliderSlot.Name, "Jewellery")], got.Slots.Select(s => (s.SentName, s.SentGroup)));
        Assert.Equal(kiln.DisplayName, got.Slots[0].DisplayName);
    }

    [Fact]
    public void PeerSeesOnlyFittingChoicesAndPicksCannotOutliveSenderSourceOrRevision()
    {
        var slot = Ready();
        _player.Inventory.Put(_ring);
        _player.Inventory.Put(_other);
        var link = Connect(false);
        var sheet = Assert.Single(link.Updates);
        Assert.Equal(_ring, Assert.Single(sheet.Pack).Item);
        Assert.Equal(slot.FullId, Assert.Single(sheet.Slots).FullId);
        Assert.Empty(Items.LocalExtraEquipment);
        Pass(5100);
        Assert.Equal(2, link.Updates.Count);
        PlayerStorageMirror.AckSheet(_player.Entity, new(sheet.View, sheet.Seq));
        Pass(5100);
        Assert.Equal(2, link.Updates.Count);
        var moved = 0;
        EquipmentWatch.Move = (from, source, to, count, destination) =>
        {
            moved++;
            return new TaskCompletionSource<MoveResult>().Task;
        };
        var pick = new EquipmentPick(sheet.View, sheet.Seq, 0, 0);
        void Request(EntityId player, EquipmentPick p) => _kit.Run(() => PlayerStorageMirror.HandleEquipment(player, p));
        Request(new EntityId(99), pick);
        Request(_player.Entity, pick with { View = sheet.View + 1 });
        Request(_player.Entity, pick with { Choice = 1 });
        _player.Inventory.Clear();
        Request(_player.Entity, pick);
        Pass();
        Assert.Equal(ItemsStatus.SlotChanged, link.Updates.Last().Result);
        Assert.Empty(link.Updates.Last().Pack);
        _player.Inventory.Put(_ring);
        Pass();
        Request(_player.Entity, pick);
        Assert.Equal(0, moved);
        pick = pick with { Seq = link.Updates.Last().Seq };
        Request(_player.Entity, pick);
        Request(_player.Entity, pick);
        Assert.Equal(1, moved);
        _kit.Run(_mod.Retire);
        Pass();
        Assert.Empty(link.Updates.Last().Slots);
        Assert.Equal(ItemsStatus.Dropped, link.Updates.Last().Result);
    }

    [Fact]
    public async Task EquipWornLeavesAnotherCopyInTheBackpack()
    {
        var slot = Ready();
        var player = _player.Entity;
        _player.Inventory.Put(_ring);
        var other = Backpack();
        var piece = other with { Slot = SlotId.Of(new EntityId(77), 0), ItemEntity = new EntityId(901), IsEquipped = true };
        EquipmentWatch.Worn = (_, _) => piece;
        EquipmentWatch.TakeOff = (who, where) => Task.FromResult(new EquipResult(ItemsStatus.Done, who, where, true,
            piece.Item, piece.ItemEntity, piece.Slot, other.Slot, default, default, default, "", 0, 1, false));
        EquipmentWatch.Move = (from, _, to, _, _) =>
            Task.FromResult(MoveResult.Fail(ItemsStatus.Refused, MoveKind.Stack, from, to, "wrong copy"));
        var result = await _kit.Run(() => slot.EquipWorn(player, EquipmentSlot.Ring0));
        Assert.Equal(ItemsStatus.SlotChanged, result.Status);
        Assert.Equal(other, Backpack());
    }

    [Fact]
    public async Task EquipWornRefusesARetiredCallerBeforeReadingALiveSharedSlot()
    {
        var slot = Ready();
        var retired = HostAccess.CreateContext(new ModInfo("retired", "Retired", "1.0", Path.GetTempPath()),
            Backend.Current.OwnerCreate("mod:retired"), Path.GetTempPath());
        EquipmentWatch.Worn = (_, _) => throw new Xunit.Sdk.XunitException("unexpected equipment read");
        var move = await _kit.Run(() =>
        {
            retired.Retire();
            Backend.Current.OwnerRevoke(retired.Owner);
            var outer = HostAccess.Current;
            HostAccess.Current = retired;
            try { return slot.EquipWorn(_player.Entity, EquipmentSlot.Ring0); }
            finally { HostAccess.Current = outer; }
        });
        Assert.Equal(ItemsStatus.Dropped, move.Status);
    }

    [Fact]
    public async Task EquipWornStopsWhenThePlayerLeavesBetweenTheTwoMoves()
    {
        var slot = Ready();
        var player = _player.Entity;
        _player.Inventory.Put(_ring);
        var to = Backpack();
        var piece = to with { Slot = SlotId.Of(new EntityId(77), 0), IsEquipped = true };
        var off = new TaskCompletionSource<EquipResult>();
        EquipmentWatch.Worn = (_, _) => piece;
        EquipmentWatch.TakeOff = (_, _) => off.Task;
        EquipmentWatch.Move = (_, _, _, _, _) => throw new Xunit.Sdk.XunitException("unexpected move");
        var pending = _kit.Run(() => slot.EquipWorn(player, EquipmentSlot.Ring0));
        _kit.PlayerStorage.Leave(_player);
        Assert.True(_player.Leave());
        _kit.Step(2);
        _kit.Run(() => off.SetResult(new EquipResult(ItemsStatus.Done, player, EquipmentSlot.Ring0, true, piece.Item,
            piece.ItemEntity, piece.Slot, to.Slot, default, default, default, "", 0, 1, false)));
        Assert.Equal(ItemsStatus.Dropped, (await pending).Status);
    }

    [Fact]
    public async Task EquipWornReservesTheEmptyCellWhileTakingTheFirstRingOff()
    {
        var slot = Ready();
        var off = new TaskCompletionSource<EquipResult>();
        var calls = 0;
        var player = _player.Entity;
        EquipmentWatch.Worn = (_, where) => new InventorySlot(SlotId.Of(new EntityId(77), where == EquipmentSlot.Ring0 ? 0 : 1),
            _ring, 1, default, 1, null, InventoryCategory.Generic, 0, true, true, false, 0);
        EquipmentWatch.TakeOff = (who, where) => ++calls == 1 ? off.Task :
            Task.FromResult(EquipResult.Fail(ItemsStatus.NoRoom, who, where, true, default, "second unequip", false));
        var first = _kit.Run(() => slot.EquipWorn(player, EquipmentSlot.Ring0));
        var second = await _kit.Run(() => slot.EquipWorn(player, EquipmentSlot.Ring1));
        _kit.Run(() => off.SetResult(EquipResult.Fail(ItemsStatus.NoRoom, player, EquipmentSlot.Ring0, true, default, "full", false)));
        Assert.Equal(ItemsStatus.NoRoom, (await first).Status);
        Assert.Equal(ItemsStatus.NoRoom, second.Status);
        Assert.Equal(1, calls);
    }

    // A mod's cloak that players wear as a ring moves into the mod's new slot (1.0). The piece is in exactly one place after each
    // answer: the ring slot, the backpack or the new slot.
    [Fact]
    public async Task WhatIsWornInAGameSlotMovesHereOrStaysWhereItIs()
    {
        var slot = Ready();
        var player = _player.Entity;
        var holder = _kit.Run(() => slot.Storage.EntityOf(player));
        var (worn, takenOff, moves, room, refuse) = (_other, 0, 0, true, false);
        InventorySlot At(ItemId item) => new(SlotId.Of(new EntityId(77), 0), item, item.IsNone ? 0 : 1, EntityId.None, 1, null,
            InventoryCategory.Generic, 0, true, true, false, 0);
        EquipmentWatch.Worn = (who, where) => who == player && where == EquipmentSlot.Ring0 ? At(worn) : null;
        EquipmentWatch.TakeOff = (who, where) =>
        {
            takenOff++;
            EquipResult Off(ItemsStatus status, SlotId to) => new(status, who, where, true, worn, EntityId.None, At(worn).Slot, to,
                ItemId.None, EntityId.None, default, "", 0, 1, false);
            if (!room) return Task.FromResult(Off(ItemsStatus.NoRoom, default));
            _player.Inventory.Put(worn);
            var result = Off(ItemsStatus.Done, Backpack().Slot);
            worn = ItemId.None;
            return Task.FromResult(result);
        };
        EquipmentWatch.Move = (from, source, to, count, destination) =>
        {
            moves++;
            if (refuse) return Task.FromResult(MoveResult.Fail(ItemsStatus.Refused, MoveKind.Stack, from, to, "The game said no"));
            _kit.Items.Of(to)!.Put(source.Item);
            _kit.Items.Of(from)!.Clear();
            return Task.FromResult(new MoveResult(ItemsStatus.Done, MoveKind.Stack, from, to, 1, 1, 1, [], "", 0, false, 1, false));
        };
        ItemId? Here() => _kit.Run(() => slot.Equipped(player))?.Item;
        async Task<ItemsStatus> Call(EquipmentSlot from = EquipmentSlot.Ring0) => (await _kit.Run(() => slot.EquipWorn(player, from))).Status;

        Assert.Equal(ItemsStatus.Filtered, await Call());                       // another mod's ring stays on
        Assert.Equal(ItemsStatus.SlotChanged, await Call(EquipmentSlot.Ring1)); // nothing worn there
        worn = _ring;
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Unavailable, CapabilityReason.Faulted));
        Assert.Equal(ItemsStatus.Unavailable, await Call());
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Available));
        Assert.Equal(0, takenOff);
        room = false;
        Assert.Equal(ItemsStatus.NoRoom, await Call());                         // a full backpack: it stays on
        Assert.Equal((_ring, 1, 0), (worn, takenOff, moves));
        room = true;

        Assert.Equal(ItemsStatus.Done, await Call());
        Assert.Equal((ItemId.None, _ring, true), (worn, Here(), _kit.Run(() => Items.Read(player)!.Slots.All(s => s.IsEmpty))));

        worn = _ring;                                                           // a second one: the slot is taken
        takenOff = 0;
        Assert.Equal(ItemsStatus.NoRoom, await Call());
        Assert.Equal((_ring, 0), (worn, takenOff));
        _kit.Items.Of(holder)!.Clear();
        refuse = true;                                                          // the second step fails: it is in the backpack
        Assert.Equal(ItemsStatus.Refused, await Call());
        Assert.Equal((ItemId.None, _ring, (ItemId?)null), (worn, Backpack().Item, Here()));

        worn = _ring;                                                           // a late call
        takenOff = 0;
        _kit.Run(_mod.Retire);
        Assert.Equal(ItemsStatus.NoInventory, await Call());
        Assert.Equal((_ring, 0), (worn, takenOff));
    }

    // The client's move gate (Kiln.Ui's EquipmentMoves) counts on both halves: a newer sheet always answers an older pick,
    // and a pick sent twice for the same sheet moves the item once.
    [Fact]
    public void NoNewerSheetGoesOutWhileAPickRunsAndEachSheetTakesOnePick()
    {
        Ready();
        _player.Inventory.Put(_ring);
        var link = Connect(false);
        var sheet = Assert.Single(link.Updates);
        var move = new TaskCompletionSource<MoveResult>();
        var moved = 0;
        EquipmentWatch.Move = (from, source, to, count, destination) =>
        {
            moved++;
            return move.Task;
        };
        void Request() => _kit.Run(() =>
            PlayerStorageMirror.HandleEquipment(_player.Entity, new(sheet.View, sheet.Seq, 0, 0)));
        Request();
        _player.Inventory.Put(_other);
        Pass(5100);
        Assert.Single(link.Updates);
        Request();
        Assert.Equal(1, moved);
        move.SetResult(MoveResult.Fail(ItemsStatus.Refused, MoveKind.Stack, _player.Entity, default, "test"));
        Pass();
        Assert.Equal((sheet.Seq + 1, ItemsStatus.Refused), (link.Updates[^1].Seq, link.Updates[^1].Result));
        Request();
        Assert.Equal(1, moved);
    }

    [Fact]
    public void ReplacingTheLocalEntityInOnePassKeepsTheNewHostsSheet()
    {
        var slot = Ready();
        Connect(true);
        var old = Assert.Single(Items.LocalExtraEquipment);
        Assert.True(old.Item.IsNone);

        var next = _kit.Players.Join("Replacement", 2, position: default(WorldPosition));
        _kit.PlayerStorage.JoinAndRestore(next, new HarnessStorageCopy(slot.Storage.FullKey, 1, [new(0, _ring, 1)]));
        _kit.Step();
        var p = _kit.Run(() => Players.Find(next.Entity))!;
        PlayerStorageMirror.UseLinkForTests(new Link(new(p.Entity, p.AccountId, true, p.Handle, p.JoinedStep)));
        Pass();
        Assert.Equal(_ring, Assert.Single(Items.LocalExtraEquipment).Item);
        Pass();
        Assert.Equal(_ring, Assert.Single(Items.LocalExtraEquipment).Item);
    }

    [Fact]
    public void IntegratedHostEntersTheCheckedMoveOnThisTickOrNever()
    {
        Ready();
        _player.Inventory.Put(_ring);
        var link = Connect(true);
        var sheet = PlayerStorageMirror.Sheet!;
        var moves = 0;
        EquipmentWatch.Move = (from, source, to, count, destination) =>
        {
            moves++;
            Assert.Equal((_player.Entity, _ring, 1), (from, source.Item, count));
            Assert.True(destination!.IsEmpty);
            return Task.FromResult(MoveResult.Fail(ItemsStatus.Refused, MoveKind.Stack, from, to, "test"));
        };
        Assert.False(PlayerStorageMirror.PickEquipment(sheet, 0, 0, remoteOnly: true));
        Pass();
        Assert.Equal(0, moves); // no delayed pick from the remote-only call
        _kit.Run(() =>
        {
            bool Pick(EntityId player, EquipmentSheet shown) => PlayerStorageMirror.PickHostedEquipment(player, shown, 0, 0);
            Assert.False(Pick(new(99), sheet));
            Assert.False(Pick(_player.Entity, sheet with { }));
            Assert.True(Pick(_player.Entity, sheet));
            Assert.Equal(1, moves);
            Assert.False(Pick(_player.Entity, sheet));
        });
        Pass();
        Assert.Equal(ItemsStatus.Refused, PlayerStorageMirror.Sheet!.Result);
        Assert.False(_kit.Run(() => PlayerStorageMirror.PickHostedEquipment(_player.Entity, sheet, 0, 0)));
        Assert.Equal(1, moves);
        Assert.Empty(link.Updates);
    }

    [Fact]
    public void HostQueuesLocallyAndClearsStateOnWorldStop()
    {
        Ready();
        _player.Inventory.Put(_ring);
        var link = Connect(true);
        Assert.Empty(link.Updates);
        var sheet = PlayerStorageMirror.Sheet!;
        Assert.Single(Items.LocalExtraEquipment);
        var moves = 0;
        EquipmentWatch.Move = (from, source, to, count, destination) =>
        {
            moves++;
            return Task.FromResult(MoveResult.Fail(ItemsStatus.Refused, MoveKind.Stack, from, to, "test"));
        };
        Assert.True(PlayerStorageMirror.PickEquipment(sheet, 0, 0));
        Assert.Equal(0, moves);
        Pass();
        Assert.Equal(ItemsStatus.Refused, PlayerStorageMirror.Sheet!.Result);
        Assert.Equal(1, moves);
        Assert.False(PlayerStorageMirror.PickEquipment(sheet, 0, 0));
        PlayerStorageMirror.WorldStopping();
        Assert.Empty(Items.LocalExtraEquipment);
    }

    [Fact]
    public async Task RemovedEquipmentCanReturnThroughTheParkedTransactionOnlyOnce()
    {
        const string key = "accessories:_e1.ring";
        _kit.PlayerStorage.JoinAndRestore(_player, new HarnessStorageCopy(key, 1, [new(0, _ring, 1)]));
        _kit.Step();
        Task<MoveResult> Return() => _kit.Run(() => Items.PlayerStorages.ReturnOrphans(_player.Entity, key, OrphanTarget.Backpack));
        _player.Inventory.Put(_other, 2048);
        var full = Return();
        _kit.Step(2);
        Assert.Equal(ItemsStatus.NoRoom, (await full).Status);
        Assert.Equal(0, _player.Inventory.Count(_ring));
        _player.Inventory.Clear();
        var back = Return();
        _kit.Step(2);
        Assert.Equal(ItemsStatus.Done, (await back).Status);
        var again = Return();
        _kit.Step(2);
        Assert.Equal(ItemsStatus.NotEnough, (await again).Status);
        Assert.Equal(1, _player.Inventory.Count(_ring));
    }

    private static ModContext OtherOwner() => HostAccess.CreateContext(
        new ModInfo("moreacc", "More", "1.0", Path.GetTempPath()),
        Backend.Current.OwnerCreate("mod:moreacc"), Path.GetTempPath());

    private ExtraEquipmentSlot Declare(ModContext owner, string id, string name, string group, int order, ItemId item) =>
        _kit.Run(() =>
        {
            var outer = HostAccess.Current;
            HostAccess.Current = owner;
            try { return Items.RegisterEquipmentSlot(id, name, item, StorageFilter.Items(item), group, order); }
            finally { HostAccess.Current = outer; }
        });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(12)]
    [InlineData(24)]
    [InlineData(32)]
    public void IndependentRegistrationsShareOneSortedSheet(int count)
    {
        var second = OtherOwner();
        var label = new string('Ä', 127) + "A"; // exact 255-byte limit
        var category = new string('装', 85);
        var item = _kit.Items.AddItem("Ring_" + new string('g', 90), 1, ItemCategory.Equipment);
        var expected = new List<string>();
        for (var n = count - 1; n >= 0; n--)
        {
            // Reverse registration order. Adjacent slots share their local id, name, group and order.
            var owner = n % 2 == 0 ? _mod : second;
            var id = $"s{n / 2:D2}";
            var group = n < 2 || n >= 6 ? category : "Accessories";
            Declare(owner, id, label, group, -(n / 2), item);
        }
        // Independently construct the expected sequence by walking pairs in each group.
        foreach (var earlier in new[] { true, false })
            for (int pair = (count - 1) / 2; pair >= 0 && count != 0; pair--)
            {
                if (earlier != (pair is 1 or 2)) continue;
                expected.Add($"accessories:s{pair:D2}");
                if (2 * pair + 1 < count) expected.Add($"moreacc:s{pair:D2}");
            }
        _kit.PlayerStorage.JoinAndRestore(_player);
        _kit.Step();
        var link = Connect(false);
        if (count == 0)
        {
            Assert.Empty(link.Updates);
            Assert.Empty(Items.LocalExtraEquipment);
            return;
        }
        var empty = Assert.Single(link.Updates);
        Assert.Empty(empty.Pack);
        Assert.Equal(expected, empty.Slots.Select(s => s.FullId));
        Assert.All(empty.Slots, s => Assert.Equal(label, s.DisplayName));
        Assert.Equal(category, empty.Slots[^1].Group);
        _player.Inventory.Put(_other);
        _player.Inventory.Put(item);
        Pass();
        var sheet = link.Updates.Last();
        Assert.True(sheet.Seq > empty.Seq);
        var choice = Assert.Single(sheet.Pack);
        Assert.Equal(item, choice.Item);
        Assert.Equal((uint)((1UL << count) - 1), choice.Fits);
        for (var i = 0; i < count; i++) Assert.True(sheet.Allows(i, 0));
        Assert.False(sheet.Allows(count, 0));
        PlayerStorageMirror.ReceiveSheet(sheet);
        Assert.Equal(expected, Items.LocalExtraEquipment.Select(s => s.FullId));
    }

    [Fact]
    public void SharedLocalIdRoutesOnlyToChosenOwnerAndRetiredSheetCannotRetarget()
    {
        var first = Register();
        var second = OtherOwner();
        var selected = Declare(second, "ring", first.DisplayName, "Jewellery", 3, _ring);
        var fallback = Declare(_mod, "spare", "Other ring", "Jewellery", 4, _ring);
        Declare(second, "pouch", "Snack", "Accessories", 99, _other);
        Assert.Equal("moreacc:_e1.ring", selected.Storage.FullKey);
        // JoinAndRestore with a saved copy simulates an unpaired fallback, which refuses all moves.
        // Use a paired character here so the chosen owner's checked transaction is reached.
        _kit.PlayerStorage.Join(_player);
        _kit.PlayerStorage.Restore(_player, PlayerStorageSource.Client, true, 9,
            new HarnessStorageCopy(first.Storage.FullKey, 1, [new(0, _ring, 1)]));
        _kit.PlayerStorage.Apply(_player);
        _kit.Step();
        Assert.True(_kit.Run(() => selected.Status(_player.Entity)) is { Restored: true, Paired: true });
        _kit.Run(() => Capabilities.Report("saves.player_storage", CapabilityState.Available));
        _player.Inventory.Put(_ring);
        _player.Inventory.Put(_other);
        var link = Connect(false);
        var sheet = Assert.Single(link.Updates);
        Assert.Equal(["moreacc:pouch", "accessories:ring", "moreacc:ring", "accessories:spare"],
            sheet.Slots.Select(s => s.FullId).ToArray());
        var ring = Array.FindIndex(sheet.Pack, p => p.Item == _ring);
        Assert.Equal(2, sheet.Pack.Length);
        Assert.Equal(0b1110u, sheet.Pack[ring].Fits);
        Assert.Equal(0b0001u, sheet.Pack[1 - ring].Fits);
        Assert.True(sheet.Allows(1, -1));
        Assert.False(sheet.Allows(1, ring)); // fits, but occupied
        Assert.True(sheet.Allows(2, ring));
        Assert.True(sheet.Allows(3, ring));
        var holder = _kit.Run(() => selected.Storage.EntityOf(_player.Entity));
        var calls = 0;
        EquipmentWatch.Move = (from, source, to, amount, destination) =>
        {
            ++calls;
            Assert.Same(second, HostAccess.Current);
            Assert.Equal((_player.Entity, _ring, holder, 1), (from, source.Item, to, amount));
            Assert.True(destination!.IsEmpty);
            return Task.FromResult(MoveResult.Fail(ItemsStatus.Refused, MoveKind.Stack, from, to, "test refusal"));
        };
        void Request(EquipmentSheet shown, int slot) => _kit.Run(() =>
            PlayerStorageMirror.HandleEquipment(_player.Entity, new(shown.View, shown.Seq, slot, ring)));
        Request(sheet, 0);
        Request(sheet, 1);
        Assert.Equal(0, calls);
        Request(sheet, 2);
        Request(sheet, 3);
        Pass();
        var refused = link.Updates.Last();
        Assert.Equal(ItemsStatus.Refused, refused.Result);
        Assert.Equal(1, calls);
        _kit.Run(second.Retire);
        Pass();
        var remaining = link.Updates.Last();
        Assert.True(remaining.Seq > refused.Seq);
        Assert.Equal([first.FullId, fallback.FullId], remaining.Slots.Select(s => s.FullId).ToArray());
        Assert.Equal(3u, Assert.Single(remaining.Pack).Fits);
        Request(refused, 1); // index 1 now identifies the empty spare
        Assert.Equal(1, calls);
        Assert.Equal(1, _player.Inventory.Count(_ring));
        Assert.Equal(_ring, _kit.Run(() => first.Equipped(_player.Entity))!.Item);
        Assert.Null(_kit.Run(() => fallback.Equipped(_player.Entity)));
    }

    [Fact]
    public void StockDev3310StorageV1EquipmentBodiesStayCompatible()
    {
        // Fixed e7dbb16 bodies, independent of NetWriter. No network frame or transport padding.
        Assert.Equal(("kiln:storage", "1"), (PlayerStorageMirror.ChannelName, PlayerStorageMirror.ChannelVersion));
        Assert.Equal(((ushort)5, (ushort)6, (ushort)7), (EquipmentSheet.Id, EquipmentPick.Id, EquipmentAck.Id));
        const string header = "0403020114131211";
        var body = Convert.FromHexString(header + "0701" +
            "086163633A72696E67" + "0648C3BC667465" + "03536574" +
            "DDCCBBAA000000000000000000000000" +
            "010078563412020000001900000001000000");
        var reader = new NetReader(body);
        var sheet = EquipmentSheet.Decode(ref reader);
        Assert.Equal((0x01020304u, 0x11121314u, ItemsStatus.Refused), (sheet.View, sheet.Seq, sheet.Result));
        var slot = Assert.Single(sheet.Slots);
        Assert.Equal(("acc:ring", "Hüfte", "Set", 0xAABBCCDDu), (slot.FullId, slot.DisplayName, slot.Group, slot.Icon.Value));
        Assert.True(slot.Item.IsNone);
        Assert.Equal(new EquipmentChoice(new(0x12345678), 2, 25, 1), Assert.Single(sheet.Pack));
        var writer = new NetWriter();
        EquipmentSheet.Encode(sheet, writer);
        Assert.Equal(body, writer.ToArray());
        var ack = new NetReader(Convert.FromHexString(header));
        Assert.Equal(new EquipmentAck(sheet.View, sheet.Seq), EquipmentAck.Decode(ref ack));
        foreach (var (choice, encoded) in new[] { (0, "00000000"), (-1, "FFFFFFFF"), (255, "FF000000") })
        {
            var expected = Convert.FromHexString(header + "1F" + encoded);
            writer.Clear();
            var pick = new EquipmentPick(sheet.View, sheet.Seq, 31, choice);
            EquipmentPick.Encode(pick, writer);
            Assert.Equal(expected, writer.ToArray());
            var pickReader = new NetReader(expected);
            Assert.Equal(pick, EquipmentPick.Decode(ref pickReader));
        }
    }
}
