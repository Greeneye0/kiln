// SPDX-License-Identifier: MIT
// Item data on gear in a chest over restarts, where the level in the save is not the level the game gives back: gear with
// perks unlocked at the give, a level outside its type's range (AnyLevel). A world's chests are matched about three seconds
// before Kiln has the item list, so the type's range has to come from the game then (InstanceGame.FieldsOf). The fake world
// holds the raw save records here and reads them through that adapter; the store, the matcher and the files are the real ones.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed class InstanceLevelRangeTests : IDisposable
{
    private static readonly ItemId Dagger = new(0xb94d9036), Helmet = new(0x5cbda3d9), Axe = new(0x5a0d0009), Relic = new(0x5a0d000a);

    // the types' ranges as the game's registry has them; Relic has none
    private static readonly Dictionary<ItemId, (int Min, int Max)> Ranges = new() { [Dagger] = (11, 11), [Helmet] = (10, 10), [Axe] = (1, 55), [Relic] = (0, 0) };

    private readonly InstanceHarness _h = new();

    public void Dispose() => _h.Dispose();

    private enum How
    {
        ListThere,   // the item list is there: every read of a running world
        NoListYet,   // the first seconds of a world: this version
        NoListOld,   // the first seconds of a world up to 0.2.0-dev.33.40: the range counted as none
    }

    private static FakeInstanceWorld As(FakeInstanceWorld w, How how, int highest = InstanceGameTests.Highest)
    {
        w.HighestLevel = how == How.NoListOld ? int.MaxValue : highest;  // which an older version did not know
        w.Adapter = (item, f) => InstanceGame.FieldsOf(
            new ItemInstanceInfo(item, default, new ItemRecord(f.Item, f.Count, f.Level, f.Durability, f.DurabilityMax, f.Fuel, f.FuelMax, f.Dye,
                f.PerksAvailable, f.PerksUnlocked, f.Gem, f.GemLevel)),
            id => how == How.ListThere ? Ranges[id] : null,
            i => how == How.NoListYet ? Ranges[i.Item] : null);
        return w;
    }

    private static InstanceFields Gear(ItemId type, int level, int unlocked, int perks = 3) => Rec.Of(type, level, perksAvailable: perks, perksUnlocked: unlocked);

    private EntityId Chest() => _h.World.HolderAt(InstanceHarness.ChestTemplate, InstanceHarness.A);

    private int?[] Counts(params int[] slots) => [.. slots.Select(s => _h.Count(_h.World.At(Chest(), s)))];

    // a new process loads the save: the chests are matched without the list, then the list is there and the world is saved again
    private void Start(uint loads, How how, uint? saves = null, int highest = InstanceGameTests.Highest)
    {
        _h.Events.Clear();
        var world = FakeInstanceWorld.Load(_h.World.SaveGame());
        foreach (var i in world.Items.Values)
            i.Fields = i.Fields with { Level = InstanceGameTests.Load(i.Fields.Level, i.Fields.PerksUnlocked, i.Fields.PerksAvailable, Ranges[i.Fields.Item], highest) };
        _h.Restart(loads, As(world, how, highest));
        As(_h.World, How.ListThere, highest);
        _h.Tick();
        if (saves is { } to) _h.Save(to);
    }

    private EntityId Filled(params (int Slot, InstanceFields Fields, int? Count)[] items)
    {
        As(_h.World, How.ListThere);
        var chest = _h.World.Chest(InstanceHarness.ChestTemplate, InstanceHarness.A);
        foreach (var (slot, fields, count) in items)
        {
            var item = _h.World.Give(chest, slot, fields);
            if (count is { } c) _h.Tag(item, c);
        }
        _h.Save(1);
        return chest;
    }

    [Fact]
    public void GearWithItsPerksUnlockedAtTheGiveKeepsItsDataInAChest()
    {
        // three of a kind and one without unlocked perks, all at 11 in the save; the three are 14 in Kiln's record
        Filled((0, Gear(Dagger, 11, 3), 1), (1, Gear(Dagger, 11, 3), 2), (2, Gear(Dagger, 11, 3), 3), (3, Gear(Dagger, 11, 0), 4));
        for (uint r = 1; r <= 3; r++)
        {
            Start(r, How.NoListYet, saves: r + 1);
            Assert.Equal([1, 2, 3, 4], Counts(0, 1, 2, 3));
            Assert.Equal(4, _h.Of<InstanceDataRestoredEvent>().Count);  // each once
            Assert.Empty(_h.Of<InstanceDataParkedEvent>());
            Assert.Empty(_h.Of<InstanceDataLostEvent>());
        }
    }

    [Fact]
    public void ALevelOutsideTheTypesRangeKeepsItsDataInAChest()
    {
        // the load makes 40 a 10, and 5 first an 8 (three perks locked), then a 10
        Filled((0, Gear(Helmet, 40, 0), 7), (1, Gear(Helmet, 10, 0), 8), (2, Gear(Helmet, 5, 0), 9));
        for (uint r = 1; r <= 3; r++)
        {
            Start(r, How.NoListYet, saves: r + 1);
            Assert.Equal(r == 1 ? 8 : 10, _h.World.Of(_h.World.At(Chest(), 2)).Fields.Level);
            Assert.Equal([7, 8, 9], Counts(0, 1, 2));
        }
    }

    [Fact]
    public void TheRecordOnDiskIsTheOneOlderVersionsWriteAndRead()
    {
        Filled((0, Gear(Dagger, 11, 3), 1));
        var text = string.Join('\n', _h.Scopes(1).Select(s => _h.Bundle(1, s)?.ToJsonString()));
        Assert.Contains($"{Dagger.Value},1,14,", text.Replace(" ", ""));  // item, count, level: the form a load does not change, not the 11 in the save
        // an older version once the list is there (a chest that streams in later) finds it
        Start(1, How.ListThere, saves: 2);
        Assert.Equal([1], Counts(0));
        // before the list it does not, as ever, and loses nothing: this version finds it again
        Start(2, How.NoListOld, saves: 3);
        Assert.Equal(InstanceParkReason.NoCandidate, Assert.Single(_h.Of<InstanceDataParkedEvent>()).Reason);
        Start(3, How.NoListYet);
        Assert.Equal([1], Counts(0));
    }

    [Fact]
    public void RecordsThatWaitSinceEarlierStartsComeBackWhereOnlyOneItemFits()
    {
        Filled((0, Gear(Dagger, 11, 3), 1), (1, Gear(Helmet, 10, 3), 2), (2, Gear(Axe, 20, 0), 3));
        for (uint r = 1; r <= 3; r++)
        {
            Start(r, How.NoListOld, saves: r + 1);
            Assert.Equal([null, null, 3], Counts(0, 1, 2));
            Assert.Equal(2, _h.Parked().Count);
        }
        Start(4, How.NoListYet, saves: 5);
        Assert.Equal([1, 2, 3], Counts(0, 1, 2));
        Assert.Empty(_h.Parked());
        Assert.Equal(3, _h.Of<InstanceDataRestoredEvent>().Count);
        Start(5, How.NoListYet);
        Assert.Equal([1, 2, 3], Counts(0, 1, 2));
        Assert.Equal(3, _h.Of<InstanceDataRestoredEvent>().Count);
    }

    [Fact]
    public void LookAlikesOfARecordThatWaitedStayUndecided()
    {
        // nobody followed the two while the fault was there, so nobody knows which one is which
        Filled((0, Gear(Dagger, 11, 3), 1), (1, Gear(Dagger, 11, 3), 2));
        Start(1, How.NoListOld, saves: 2);
        _h.World.Swap(_h.World.At(Chest(), 0), _h.World.At(Chest(), 1), seen: false);
        _h.Save(3);
        Start(3, How.NoListYet, saves: 4);
        Assert.Equal([null, null], Counts(0, 1));
        Assert.Equal(2, _h.Parked().Count);  // both can still be claimed
        Start(4, How.NoListYet);
        Assert.Equal([null, null], Counts(0, 1));
        Assert.Equal(2, _h.Parked().Count);
    }

    [Fact]
    public void TheSameShownLevelWithOtherPerksIsNoLookAlike()
    {
        // both show level 14: one of a base of 11 with three perks, one made at 14
        Filled((0, Gear(Axe, 14, 3), 1), (1, Gear(Axe, 14, 0), 2), (2, Gear(Dagger, 11, 3), 3), (3, Gear(Dagger, 11, 0), null));
        Start(1, How.NoListOld, saves: 2);
        Assert.Equal([1, 2, null, null], Counts(0, 1, 2, 3));
        // the two daggers changed places while the record waited: it belongs to the one with the perks
        _h.World.Swap(_h.World.At(Chest(), 2), _h.World.At(Chest(), 3), seen: false);
        _h.Save(3);
        Start(3, How.NoListYet);
        Assert.Equal([1, 2, null, 3], Counts(0, 1, 2, 3));
    }

    // A weapon found at level 55 and upgraded twice at the workbench is level 57; the game's load sets every item above 55 down to 55
    // (item_level_check), also inside the type's range, which counts without the upgrades.
    [Theory]
    [InlineData(57, 2)]   // the ordinary weapon
    [InlineData(60, 2)]   // a level above the range (AnyLevel)
    [InlineData(60, 0)]
    public void GearAboveTheGamesHighestLevelKeepsItsDataInAChest(int level, int unlocked)
    {
        Filled((0, Gear(Axe, level, unlocked, perks: 4), 1), (1, Gear(Axe, 20, 2, perks: 4), 2), (2, Gear(Relic, level, unlocked), 3));
        for (uint r = 1; r <= 3; r++)
        {
            Start(r, How.NoListYet, saves: r + 1);
            Assert.Equal(55, _h.World.Of(_h.World.At(Chest(), 0)).Fields.Level);
            Assert.Equal([1, 2, 3], Counts(0, 1, 2));
            Assert.Equal(3, _h.Of<InstanceDataRestoredEvent>().Count);
            Assert.Empty(_h.Of<InstanceDataParkedEvent>());
            Assert.Empty(_h.Of<InstanceDataLostEvent>());
        }
    }

    [Fact]
    public void LookAlikesAfterTheLoadAreKeptApartByTheirSlots()
    {
        // different levels at the save, the same after the load; one more perk is no look-alike
        Filled((0, Gear(Axe, 57, 2, perks: 4), 1), (1, Gear(Axe, 60, 2, perks: 4), 2), (2, Gear(Axe, 55, 2, perks: 4), 3), (3, Gear(Axe, 58, 3, perks: 4), 4));
        for (uint r = 1; r <= 2; r++)
        {
            Start(r, How.NoListYet, saves: r + 1);
            Assert.Equal([1, 2, 3, 4], Counts(0, 1, 2, 3));
            Assert.Equal(4, _h.Of<InstanceDataRestoredEvent>().Count);
            Assert.Empty(_h.Of<InstanceDataParkedEvent>());
        }
    }

    [Theory]
    [InlineData("swap")]
    [InlineData("removed")]
    [InlineData("split")]
    public void AChangedChestNeverGivesACappedRecordToItsLookAlike(string change)
    {
        var gear = Gear(Axe, 55, 2);
        Filled((0, gear with { Level = 57, Count = 2 }, 7), (1, gear, null));
        var world = As(FakeInstanceWorld.Load(_h.World.SaveGame()), How.NoListYet);
        var chest = world.HolderAt(InstanceHarness.ChestTemplate, InstanceHarness.A);
        var first = world.At(chest, 0);
        var second = world.At(chest, 1);
        world.SetFields(first, gear with { Count = 2 });
        if (change == "swap") world.Swap(first, second, seen: false);
        if (change == "removed") world.Destroy(first, seen: false);
        if (change == "split")
        {
            world.SetFields(first, gear);
            world.Give(chest, 2, gear);
        }
        _h.Restart(1, world);
        Assert.All(world.Items.Values, i => Assert.Null(_h.Count(i.Ref)));
        Assert.Empty(_h.Of<InstanceDataRestoredEvent>());
        Assert.Equal(7, Assert.Single(_h.Parked()).Value!.Count);
        _h.Save(2);
        Start(2, How.NoListYet);
        Assert.Equal(7, Assert.Single(_h.Parked()).Value!.Count);
        Assert.Empty(_h.Of<InstanceDataRestoredEvent>());
    }

    [Fact]
    public void AnUnreadableCapCannotMakeTheOnlySurvivorCertain()
    {
        var sword = Gear(Axe, 55, 2);
        Filled((0, sword, 7), (1, sword with { Level = 57 }, null));
        var world = As(FakeInstanceWorld.Load(_h.World.SaveGame()), How.NoListYet);
        world.HighestLevel = null;
        var chest = world.HolderAt(InstanceHarness.ChestTemplate, InstanceHarness.A);
        world.Destroy(world.At(chest, 0), seen: false);
        var other = world.At(chest, 1);
        world.SetFields(other, sword); // the server did apply 55, but this reader cannot establish the cap
        _h.Restart(1, world);
        Assert.Null(_h.Count(other));
        Assert.Equal(7, Assert.Single(_h.Parked()).Value!.Count);
    }

    [Fact]
    public void ALevelThatIsStillAboveTheCapCannotBeTheResultOfALoadAtALowerLevel()
    {
        Filled((0, Gear(Axe, 55, 2), 7));
        var world = As(FakeInstanceWorld.Load(_h.World.SaveGame()), How.NoListYet);
        var chest = world.HolderAt(InstanceHarness.ChestTemplate, InstanceHarness.A);
        world.Destroy(world.At(chest, 0), seen: false);
        var other = world.Give(chest, 0, Gear(Axe, 57, 2));
        _h.Restart(1, world);
        Assert.Null(_h.Count(other));
        Assert.Equal(7, Assert.Single(_h.Parked()).Value!.Count);
    }

    [Fact]
    public void ARecordAboveTheHighestLevelThatWaitedComesBackWhereOnlyOneItemFits()
    {
        Filled((0, Gear(Axe, 57, 2, perks: 4), 1), (1, Gear(Axe, 58, 3, perks: 4), 2), (2, Gear(Axe, 59, 3, perks: 4), 3));
        // on disk the level is the one older versions write; they do not find the item with it, and keep the record
        Assert.Contains($"{Axe.Value},1,57,", string.Join('\n', _h.Scopes(1).Select(x => _h.Bundle(1, x)?.ToJsonString())).Replace(" ", ""));
        for (uint r = 1; r <= 2; r++)
        {
            Start(r, How.NoListOld, saves: r + 1);
            Assert.Equal([null, null, null], Counts(0, 1, 2));
            Assert.Equal(3, _h.Parked().Count);
        }
        _h.World.Swap(_h.World.At(Chest(), 1), _h.World.At(Chest(), 2), seen: false);  // nobody followed these two
        _h.Save(4);
        Start(4, How.NoListYet, saves: 5);
        Assert.Equal([1, null, null], Counts(0, 1, 2));
        Assert.Equal(2, _h.Parked().Count);  // both can still be claimed
        Start(5, How.NoListYet);
        Assert.Equal([1, null, null], Counts(0, 1, 2));
        Assert.Equal(2, _h.Parked().Count);
    }

    [Fact]
    public void AGameUpdateThatRaisesTheHighestLevelKeepsTheData()
    {
        Filled((0, Gear(Axe, 57, 2, perks: 4), 1), (1, Gear(Axe, 55, 2, perks: 4), 2));
        Start(1, How.NoListYet, saves: 2, highest: 60);
        Assert.Equal(57, _h.World.Of(_h.World.At(Chest(), 0)).Fields.Level);
        Assert.Equal([1, 2], Counts(0, 1));
        Start(2, How.NoListYet, highest: 60);
        Assert.Equal([1, 2], Counts(0, 1));
    }

    [Fact]
    public void ATypeWithoutARangeKeepsTheLevelOfItsRecord()
    {
        Filled((0, Gear(Relic, 9, 2), 1), (1, Gear(Relic, 12, 2), 2));
        Start(1, How.NoListYet, saves: 2);
        Assert.Equal([1, 2], Counts(0, 1));
        Start(2, How.ListThere);
        Assert.Equal([1, 2], Counts(0, 1));
    }

    [Fact]
    public void WhatHappenedWhileARecordWaitedIsKept()
    {
        Filled((0, Gear(Dagger, 11, 3), 1), (1, Gear(Helmet, 10, 3), 2));
        Start(1, How.NoListOld);
        // the mod set the dagger's value again, and claimed the helmet's record for the helmet
        _h.Tag(_h.World.At(Chest(), 0), 11);
        var helmets = _h.Parked().Single(p => p.Item == Helmet);
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Claim(helmets, _h.World.At(Chest(), 1))).Ok);
        _h.Save(2);
        Start(2, How.NoListYet, saves: 3);
        Assert.Equal([11, 2], Counts(0, 1));           // never the older value over the newer one
        Assert.Equal(1, Assert.Single(_h.Parked()).Value!.Count);  // the older one still waits, for a claim
        Assert.Equal(2, _h.Of<InstanceDataRestoredEvent>().Count);
        Start(3, How.NoListYet);
        Assert.Equal([11, 2], Counts(0, 1));
        Assert.Single(_h.Parked());
    }

    [Fact]
    public void AnItemTakenOutWhileItsRecordWaitedGetsNothingElse()
    {
        Filled((0, Gear(Dagger, 11, 3), 1), (1, Gear(Dagger, 11, 0), null));
        Start(1, How.NoListOld, saves: 2);
        _h.World.Destroy(_h.World.At(Chest(), 0));  // a player took it
        _h.Save(3);
        Start(3, How.NoListYet);
        Assert.Equal([null], Counts(1));  // the one without the perks is not it
        Assert.Single(_h.Parked());
    }
}
