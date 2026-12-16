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
}
