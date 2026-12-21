// SPDX-License-Identifier: MIT
// PlayerSelectingAmmoEvent (0.2.0-dev.33.23): a player's inventoryStockCycleAction, held alone by Kiln.Players while a
// handler listens (a named filter), decoded from the action's bytes by the game's own field name, posted with the kind,
// the item and the slot's item before, and cancelable. The game's side (the consumer skipping a consumed version) is
// docs/re/game-input.md; Kiln.Players' hold is its own tests'.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

public sealed class AmmoSelectionTests : IDisposable
{
    private readonly ClientActionDecisions.IIntake? _intake = ClientActionDecisions.Intake;

    public AmmoSelectionTests()
    {
        AmmoSelectGuard.ResetForTests();
        AmmoSelectGuard.ItemOffsetOverride = 4;  // keen::ecs::InventoryStockCycleAction.selectedItemId on every pinned build
        AmmoSelectGuard.KindOverride = item => item.Value switch
        {
            0x101 => AmmoKinds.Arrow,
            0x201 or 0x202 => AmmoKinds.Spell,
            0x301 => AmmoKinds.BuildingMaterial,
            _ => AmmoKinds.None,
        };
        AmmoSelectGuard.PreviousOverride = (player, kind) => kind == AmmoKinds.Spell ? new ItemId(0x202) : null;
    }

    public void Dispose()
    {
        AmmoSelectGuard.ResetForTests();
        ClientActionDecisions.SetIntake(_intake);
    }

    private static KilnHarness Kiln()
    {
        var k = new KilnHarness();
        k.Capabilities.Override(AmmoSelectGuard.Row, true);
        return k;
    }

    // keen::ecs::InventoryStockCycleAction (8 bytes): versionData, selectedItemId
    private static byte[] Choice(uint item, uint version = 9)
    {
        var p = new byte[8];
        BitConverter.TryWriteBytes(p.AsSpan(0), version);
        BitConverter.TryWriteBytes(p.AsSpan(4), item);
        return p;
    }

    private sealed class SelectiveIntake(string? whyNotHeld = null) : ClientActionDecisions.IIntake
    {
        public readonly List<string> Asked = [];
        public void Start() { }
        public string? WhyNotSelective() => null;
        public string? WhyNotHeld(string action)
        {
            Asked.Add(action);
            return whyNotHeld;
        }
    }

    [Fact]
    public void TheActionsBytesGiveTheItemItsKindAndTheSlotBefore()
    {
        var ev = AmmoSelectGuard.Decode(new EntityId(5), Choice(0x201), canCancel: true);
        Assert.NotNull(ev);
        Assert.Equal((new EntityId(5), AmmoKinds.Spell, new ItemId(0x201), (ItemId?)new ItemId(0x202), true),
            (ev.Player, ev.Kind, ev.Item, ev.Previous, ev.CanCancel));
        Assert.True(ev.Involves(new EntityId(5)));
        Assert.False(ev.Involves(new EntityId(6)));
        Assert.False(string.IsNullOrEmpty(ev.ItemName));
        Assert.Contains("Spell", ev.ToString());
        // a building material: no slot the player's state reads names, so no Previous
        var block = AmmoSelectGuard.Decode(new EntityId(5), Choice(0x301), canCancel: true);
        Assert.Equal((AmmoKinds.BuildingMaterial, (ItemId?)null), (block!.Kind, block.Previous));
        // after the fact (no hold): no Previous, it ran already
        Assert.Null(AmmoSelectGuard.Decode(new EntityId(5), Choice(0x201), canCancel: false)!.Previous);
        // an item that takes no list still comes, as None (the game ignores it)
        Assert.Equal(AmmoKinds.None, AmmoSelectGuard.Decode(new EntityId(5), Choice(0x999), canCancel: true)!.Kind);
        // item 0 (the game finds none), short bytes, or no field named on this build: nothing
        Assert.Null(AmmoSelectGuard.Decode(new EntityId(5), Choice(0), canCancel: true));
        Assert.Null(AmmoSelectGuard.Decode(new EntityId(5), new byte[6], canCancel: true));
        AmmoSelectGuard.ItemOffsetOverride = -1;
        Assert.Null(AmmoSelectGuard.Decode(new EntityId(5), Choice(0x201), canCancel: true));
    }

    // Security (review of 33.23): the item comes from the player's game. The game's consumer equips only a stack of it that
    // the player carries (docs/re/game-input.md "The server's side of a choice"); the event says how many the player has,
    // by the server's own read, so a handler never has to trust the client's item.
    [Fact]
    public void TheEventSaysHowManyOfTheItemThePlayerCarriesByTheServersOwnRead()
    {
        using var kiln = Kiln();
        var player = kiln.Players.Join("Archer", 76561198000003323, position: new WorldPosition(0, 0, 0));
        var fire = kiln.Items.AddItem("Ammo_Arrow_Fire", 99, ItemCategory.Ammunition);
        var ice = kiln.Items.AddItem("Ammo_Arrow_Ice", 99, ItemCategory.Ammunition);
        kiln.Items.PlayerInventories = 2;
        kiln.Step(2);
        var bag = kiln.Items.Of(player.Entity)!;
        Assert.Equal(120, bag.Put(fire, 120));  // two stacks: 99 + 21
        AmmoSelectGuard.KindOverride = _ => AmmoKinds.Arrow;
        PlayerSelectingAmmoEvent Choose(ItemId item) => kiln.Run(() => AmmoSelectGuard.Decode(player.Entity, Choice(item.Value), true))!;
        Assert.Equal(120, Choose(fire).Carried);
        Assert.Equal(0, Choose(ice).Carried);                  // a choice of an item the player does not have
        Assert.Equal(0, Choose(new ItemId(0x7777)).Carried);    // nor any item at all
        Assert.Contains("carries 0", Choose(ice).ToString());
        // not known: the server cannot read the player's inventory (no tick thread here; kiln.items off): null, no throw
        Assert.Null(AmmoSelectGuard.Decode(player.Entity, Choice(fire.Value), true)!.Carried);
        AmmoSelectGuard.CarriedOverride = (_, _) => null;
        Assert.Null(Choose(fire).Carried);
        AmmoSelectGuard.CarriedOverride = (p, i) => p == player.Entity && i == ice ? 5 : 0;
        Assert.Equal((5, 0), (Choose(ice).Carried, Choose(fire).Carried));
    }

    [Fact]
    public void TheEquipmentSlotTypesNamesGiveTheKinds()
    {
        Assert.Equal(AmmoKinds.Arrow, AmmoSelectGuard.KindOfSlotType("Arrow"));
        Assert.Equal(AmmoKinds.Spell, AmmoSelectGuard.KindOfSlotType("Spell"));
        Assert.Equal(AmmoKinds.FishingBait, AmmoSelectGuard.KindOfSlotType("FishingBait"));
        Assert.Equal(AmmoKinds.TerrainMaterial, AmmoSelectGuard.KindOfSlotType("TerrainMaterial"));
        Assert.Equal(AmmoKinds.BuildingMaterial, AmmoSelectGuard.KindOfSlotType("BlueprintMaterial_Default"));
        Assert.Equal(AmmoKinds.RoofMaterial, AmmoSelectGuard.KindOfSlotType("BlueprintMaterial_Roof"));
        Assert.Equal(AmmoKinds.OvergrowthMaterial, AmmoSelectGuard.KindOfSlotType("OvergrowthMaterial"));
        Assert.Equal(AmmoKinds.None, AmmoSelectGuard.KindOfSlotType("MeleeWeapon"));
        Assert.Equal(AmmoKinds.None, AmmoSelectGuard.KindOfSlotType(""));
    }

    [Fact]
    public void AHandlerSeesTheChoiceBeforeTheGameAndMayCancelIt()
    {
        using var kiln = Kiln();
        var seen = new List<PlayerSelectingAmmoEvent>();
        kiln.Run(() => Events.On<PlayerSelectingAmmoEvent>(e =>
        {
            seen.Add(e);
            if (e.Item == new ItemId(0x201)) e.Cancel();
        }));
        Assert.True(kiln.Run(() => AmmoSelectGuard.Decide(new EntityId(2), Choice(0x201), false)));   // canceled
        Assert.False(kiln.Run(() => AmmoSelectGuard.Decide(new EntityId(2), Choice(0x101), false)));  // runs
        Assert.Equal(2, seen.Count);
        Assert.Equal((AmmoKinds.Spell, new ItemId(0x201)), (seen[0].Kind, seen[0].Item));
        Assert.Equal(AmmoKinds.Arrow, seen[1].Kind);
        // already canceled by the generic event: stays canceled, nothing posted
        Assert.True(kiln.Run(() => AmmoSelectGuard.Decide(new EntityId(2), Choice(0x101), true)));
        Assert.Equal(2, seen.Count);
        // bytes without an item: the game's own, nothing posted
        Assert.False(kiln.Run(() => AmmoSelectGuard.Decide(new EntityId(2), Choice(0), false)));
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void TheActionIsHeldAloneOnlyWhileAHandlerListens()
    {
        using var kiln = Kiln();
        var intake = new SelectiveIntake();
        ClientActionDecisions.SetIntake(intake);
        kiln.Run(() => AmmoSelectGuard.Start());
        Assert.Contains(AmmoSelectGuard.Instance, ClientActionFilters.All);
        Assert.Equal("inventoryStockCycleAction", AmmoSelectGuard.Instance.Action);
        Assert.False(kiln.Run(() => AmmoSelectGuard.Instance.On));  // nobody listens: the game runs every choice as before
        var handler = kiln.Run(() => Events.On<PlayerSelectingAmmoEvent>(_ => { }));
        // Kiln.Players' pump can precede the guard's tick: its first read already sees the handler
        Assert.True(kiln.Run(() => AmmoSelectGuard.Instance.On));
        Assert.Contains("inventoryStockCycleAction", intake.Asked);
        Assert.False(AmmoSelectGuard.FollowsGeneric);
        handler.Dispose();
        Assert.False(kiln.Run(() => AmmoSelectGuard.Instance.On));
    }

    [Fact]
    public void WhereTheActionCannotBeHeldAloneTheGenericEventIsFollowed()
    {
        using var kiln = Kiln();
        kiln.Run(() => AmmoSelectGuard.Update(listened: true, selective: false));
        Assert.True(!AmmoSelectGuard.On && AmmoSelectGuard.FollowsGeneric);
        kiln.Run(() => AmmoSelectGuard.Update(listened: false, selective: false));
        Assert.False(AmmoSelectGuard.On || AmmoSelectGuard.FollowsGeneric);
        kiln.Run(() => AmmoSelectGuard.Update(listened: true, selective: true));
        Assert.True(AmmoSelectGuard.On && !AmmoSelectGuard.FollowsGeneric);
    }

    [Fact]
    public void WithoutTheFieldsNameTheEventIsRefusedWithWhy()
    {
        using var kiln = Kiln();
        AmmoSelectGuard.Start();
        Assert.Null(AmmoSelectGuard.WhyOff());
        AmmoSelectGuard.ItemOffsetOverride = -1;
        Assert.Contains("selectedItemId", AmmoSelectGuard.WhyOff());
        var e = Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Events.On<PlayerSelectingAmmoEvent>(_ => { })));
        Assert.Contains("selectedItemId", e.Message);
    }

    [Fact]
    public void TheNewKindsAreAdditiveAndTheStorageFiltersStillTakeArrowAndSpellOnly()
    {
        Assert.Equal((0, 1, 2, 4, 8, 16, 32, 64), ((int)AmmoKinds.None, (int)AmmoKinds.Arrow, (int)AmmoKinds.Spell, (int)AmmoKinds.FishingBait,
            (int)AmmoKinds.TerrainMaterial, (int)AmmoKinds.BuildingMaterial, (int)AmmoKinds.RoofMaterial, (int)AmmoKinds.OvergrowthMaterial));
        _ = StorageFilter.Ammunition(AmmoKinds.Arrow | AmmoKinds.Spell);
        Assert.Throws<ArgumentException>(() => StorageFilter.Ammunition(AmmoKinds.FishingBait));
        Assert.Throws<ArgumentException>(() => StorageFilter.Ammunition(AmmoKinds.Arrow | AmmoKinds.BuildingMaterial));
        Assert.Throws<ArgumentException>(() => StorageFilter.Ammunition(AmmoKinds.None));
    }
}
