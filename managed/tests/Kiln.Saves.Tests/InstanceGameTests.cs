// SPDX-License-Identifier: MIT
// The adapter to the game (InstanceGame): Kiln.Items' item records and locations mapped to the store's fields and places,
// and holder identities from kiln.spawn (the TestWorld stand-in) and the players' characters. What needs the game itself
// (reads, following, the tracker's events) is the lab's.
using Xunit;

namespace Kiln;

[Collection("entity identity")]
public sealed class InstanceGameTests : IDisposable
{
    private static readonly Guid Chest = Guid.Parse("00000003-0000-0000-0000-000000000003");
    private static readonly Guid Wolf = Guid.Parse("00000004-0000-0000-0000-000000000004");
    private static readonly Guid Pickup = Guid.Parse("00000005-0000-0000-0000-000000000005");
    private static readonly CharacterKey Hero = new(0x1122334455667788, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000001"));
    private static readonly ItemInstanceRef Sword = new(new EntityRef(new EntityId(2043), (1UL << 60) | 7), new ItemId(0x5a0d0001));

    public InstanceGameTests()
    {
        TestWorld.Reset();
        TestWorld.Templates[Chest] = new(3, 9, "PropChest");        // known, saved, with a position
        TestWorld.Templates[Wolf] = new(1, 9, "Wolf");              // a creature: found within 16 m
        TestWorld.Templates[Pickup] = new(3, 11, "LootPickup");     // DoNotSave
    }

    public void Dispose() => TestWorld.Reset();

    private static ItemRecord Record(uint dye = 0, uint gem = 0) =>
        new(new ItemId(0x5a0d0001), 1, 23, 80, 100, 3200, 6400, new ItemId(dye), 2, 1, new ItemId(gem), 3);

    [Fact]
    public void ARecordMapsFieldForField()
    {
        var f = InstanceGame.FieldsOf(Record(dye: 0xd7e00001, gem: 0x6e000002), null);
        Assert.Equal(new InstanceFields(new ItemId(0x5a0d0001), 1, 23, 80, 100, 3200, 6400, new ItemId(0xd7e00001), 2, 1, new ItemId(0x6e000002), 3), f);
        var plain = InstanceGame.FieldsOf(Record(), null);
        Assert.True(plain.Dye.IsNone);
        Assert.True(plain.Gem.IsNone);
        Assert.Equal(plain.Stable, InstanceGame.FieldsOf(Record(), null).Stable);
    }

    // what the game's load makes of a level (docs/re/items.md section 10): first no item is above the highest level; then a base outside
    // the type's range goes into it, but the level never above that highest level, and up by at most the perks still locked
    internal static int Load(int level, int unlocked, int available, (int Min, int Max) range, int highest = Highest)
    {
        level = Math.Min(level, highest);
        if (range.Min <= 0) return level;
        var to = unlocked + Math.Clamp(level - unlocked, range.Min, range.Max);
        return to == level ? level : Math.Min(Math.Min(to, highest), level + available - unlocked);
    }

    internal const int Highest = 55;

    [Fact]
    public void TheLevelsFormIsTheSameBeforeAndAfterALoadForEveryLevel()
    {
        // as read on a server: perks unlocked at the give, a level above and below a type's one level, the workbench's two upgrades, those
        // two on a weapon found at 55, a level far above the range
        Assert.Equal([11, 10, 8, 10, 28, 55, 55],
            [Load(11, 3, 3, (11, 11)), Load(40, 0, 3, (10, 10)), Load(5, 0, 3, (10, 10)), Load(8, 0, 3, (10, 10)), Load(28, 2, 3, (26, 26)),
             Load(57, 2, 4, (1, 55)), Load(60, 2, 4, (1, 55))]);
        foreach (var range in new[] { (Min: 1, Max: 1), (Min: 11, Max: 11), (Min: 1, Max: 55), (Min: 30, Max: 55), (Min: 1, Max: 50), (Min: 54, Max: 54), (Min: 60, Max: 70), (Min: 0, Max: 0) })
            for (var available = 0; available <= 5; available++)
                for (var unlocked = 0; unlocked <= available; unlocked++)
                    // the lowest base Kiln and the game write is 1; perks given without their levels reach below that on a one-level type
                    for (var level = range.Min == range.Max ? 1 : unlocked + 1; level <= 90; level++)
                    {
                        int Compared(int l) => Math.Min(InstanceGame.LevelAsLoaded(l, unlocked, range), Highest);  // as the store compares it
                        var form = Compared(level);
                        var once = Load(level, unlocked, available, range);
                        var twice = Load(once, unlocked, available, range);
                        Assert.True(form == Compared(once) && form == Compared(twice),
                            $"level {level}, {unlocked} of {available} unlocked, type {range}: {form}, loaded as {once}, then {twice}");
                    }
    }

    // package P7: a level outside the type's range (Items.SetLevel with AnyLevel) is set back into it by a save load; the
    // fingerprint takes a form a load does not change, so the record made at the save finds the item after the load
    [Fact]
    public void ALevelOutsideTheTypesRangeIsFingerprintedAsTheLoadGivesItBack()
    {
        (int, int)? range = (5, 55);
        static ItemRecord AtLevel(int level, int unlocked) =>
            new(new ItemId(0x5a0d0001), 1, level, 80, 100, 0, 0, new ItemId(0), 3, unlocked, new ItemId(0), 0);
        var saved = InstanceGame.FieldsOf(AtLevel(60, 1), range);    // what the save wrote: base 59, outside 5..55
        var loaded = InstanceGame.FieldsOf(AtLevel(56, 1), range);   // what the load gives back: base clamped to 55
        Assert.Equal(56, saved.Level);
        Assert.Equal(loaded.Stable, saved.Stable);
        Assert.True(InstanceMatcher.SameFull(saved, loaded));
        Assert.Equal(23, InstanceGame.FieldsOf(Record(), range).Level);  // inside the range: unchanged
        Assert.Equal(6, InstanceGame.LevelAsLoaded(2, 1, (5, 55)));      // below it: the base comes up to 5
        Assert.Equal(60, InstanceGame.LevelAsLoaded(60, 1, null));       // no range known: unchanged
        Assert.Equal(60, InstanceGame.LevelAsLoaded(60, 1, (0, 0)));     // a type without a level range: unchanged
        Assert.Equal(0, InstanceGame.LevelAsLoaded(0, 0, (5, 55)));      // no level: unchanged
    }

    // The item list is built about three seconds after a world has loaded, and its chests are matched before that. The range
    // then comes from the game's own registry; "no list yet" is not "a type without a range" (a record at level 14 for an
    // item saved at 11 with three perks unlocked, of a type with level 11 only, found nothing in its own slot).
    [Fact]
    public void WithoutTheItemListTheRangeComesFromTheGamesRegistry()
    {
        var asked = 0;
        (int, int)? Now(ItemInstanceRef item)
        {
            Assert.Equal(Sword, item);
            asked++;
            return (11, 11);
        }
        static ItemInstanceInfo At(int level, int unlocked) =>
            new(Sword, new ItemLocation(new EntityId(2042), SlotId.Of(new EntityId(2050), 0), 1, 0),
                new(new ItemId(0x5a0d0001), 1, level, 80, 100, 0, 0, new ItemId(0), 3, unlocked, new ItemId(0), 0));
        var listed = InstanceGame.FieldsOf(At(11, 3), _ => (11, 11), Now);
        Assert.Equal((14, 0), (listed.Level, asked));                                                    // with the list nobody asks the game
        Assert.Equal(listed.Stable, InstanceGame.FieldsOf(At(11, 3), _ => null, Now).Stable);  // without it: the same item
        Assert.Equal(1, asked);
        Assert.Equal(11, InstanceGame.FieldsOf(At(40, 0), _ => null, Now).Level);              // a level outside the range (AnyLevel)
        Assert.Equal(0, InstanceGame.FieldsOf(At(0, 0), _ => null, Now).Level);                // no level: nothing to ask
        Assert.Equal(2, asked);
        Assert.Equal(40, InstanceGame.FieldsOf(At(40, 0), _ => null, _ => (0, 0)).Level);      // a type without a range
        Assert.Equal(40, InstanceGame.FieldsOf(At(40, 0), _ => null, _ => null).Level);        // nothing to read: as before
        Assert.Equal(2, asked);
    }

    [Fact]
    public void NoTableCannotMakeDifferentLevelsEqual()
    {
        Assert.False(ReflectedResources.Available);
        Assert.Equal(int.MaxValue, new InstanceGame().HighestLevel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(256)]
    public void OnlyAValidLevelCapIsUsedAndOnlyForOneWorld(int? invalid)
    {
        var reads = 0;
        var table = invalid;
        var game = new InstanceGame(() => { reads++; return table; });
        var storage = new StorageInstanceWorld(game, p => p, p => [p], _ => true);
        Assert.Equal(int.MaxValue, storage.HighestLevel);
        Assert.Equal(1, reads);
        storage.ResetLevelCap();
        table = 60;
        Assert.Equal(60, storage.HighestLevel);
        Assert.Equal(60, storage.HighestLevel);
        Assert.Equal(2, reads);
        storage.ResetLevelCap();
        table = 41;
        Assert.Equal(41, storage.HighestLevel);
        Assert.Equal(3, reads);
    }

    [Fact]
    public void ATypeMissingFromAnOtherwiseReadyListCanStillHaveARange()
    {
        var info = new ItemInstanceInfo(Sword, default, Record() with { Level = 11, PerksUnlocked = 3 });
        Assert.Equal(14, InstanceGame.FieldsOf(info, _ => null, _ => (11, 11)).Level);
        Assert.Equal(11, InstanceGame.FieldsOf(info, _ => null, _ => null).Level);
        Assert.Equal(21, InstanceGame.FieldsOf(info, _ => (18, 18), _ => (11, 11)).Level); // subsequent save after a registry edit
    }

    [Fact]
    public void APlacedItemKeepsItsHolderAndFlatSlotAsKilnItemsNumbersThem()
    {
        var holder = new EntityId(2042);
        var saved = new ItemLocation(holder, SlotId.Of(new EntityId(2050), 5), 1, 13);
        var item = InstanceGame.Map(new ItemInstanceInfo(Sword, saved, Record()));
        Assert.Equal((Sword, new InstancePlace(holder, 13)), (item.Ref, item.Place));
        // equipment, currency, customization, nested links: 256 and up, an opaque number unique in the holder
        var equipped = InstanceGame.PlaceOf(new ItemLocation(new EntityId(3), SlotId.Of(new EntityId(2060), 2), 4, 256 + 3 * 8 + 2));
        Assert.Equal(new InstancePlace(new EntityId(3), 282), equipped);
    }

    [Fact]
    public void AnItemInNoHoldersSlotHasNoPlaceAndNoHolder()
    {
        var nowhere = new ItemLocation(EntityId.None, SlotId.Of(new EntityId(2070), 0), -1, -1);
        Assert.False(nowhere.IsPlaced);
        var place = InstanceGame.PlaceOf(nowhere);
        Assert.Equal(new InstancePlace(EntityId.None, -1), place);
        Assert.Equal(HolderKind.None, InstanceGame.IdentityOf(place.Holder, _ => Hero).Kind);   // its data is for the session only
    }

    [Fact]
    public void APlayerIsFoundByItsCharacter()
    {
        var id = InstanceGame.IdentityOf(new EntityId(5), e => e.Value == 5 ? Hero : default);
        Assert.Equal((HolderKind.Player, Hero), (id.Kind, id.Character));
        var unknown = InstanceGame.IdentityOf(new EntityId(6), _ => default);
        Assert.Equal(HolderKind.Player, unknown.Kind);                 // the store keeps such a player's data for the session only
        Assert.True(unknown.Character.IsNone);
    }

    [Fact]
    public void AWorldHolderIsItsSavedTemplateAndPosition()
    {
        TestWorld.World[2042] = new SpawnLink.Ent(new EntityId(2042), Chest, null, new WorldPosition(10, 2, 30), 0);
        TestWorld.World[2044] = new SpawnLink.Ent(new EntityId(2044), Wolf, null, new WorldPosition(1, 0, 1), 0);
        TestWorld.World[2046] = new SpawnLink.Ent(new EntityId(2046), Pickup, null, new WorldPosition(5, 0, 5), 0);
        var chest = InstanceGame.IdentityOf(new EntityId(2042), _ => Hero);
        Assert.Equal((HolderKind.World, Chest, new WorldPosition(10, 2, 30), false), (chest.Kind, chest.Template, chest.Position, chest.Mobile));
        var wolf = InstanceGame.IdentityOf(new EntityId(2044), _ => Hero);
        Assert.Equal((HolderKind.World, true), (wolf.Kind, wolf.Mobile));
        Assert.Equal(HolderKind.None, InstanceGame.IdentityOf(new EntityId(2046), _ => Hero).Kind);  // never saved
        Assert.Equal(HolderKind.None, InstanceGame.IdentityOf(new EntityId(2048), _ => Hero).Kind);  // no such entity
        TestWorld.Available = false;
        Assert.Throws<KilnUnavailableException>(() => InstanceGame.IdentityOf(new EntityId(2042), _ => Hero));
    }

    [Fact]
    public void SpawnErrorsAreUnavailableNotAbsent()
    {
        var game = new InstanceGame();
        TestWorld.InspectResult = 3;
        Assert.Throws<KilnUnavailableException>(() => InstanceGame.IdentityOf(new EntityId(2042), _ => Hero));
        TestWorld.FindResult = 3;
        Assert.Throws<KilnUnavailableException>(() => game.FindHolders(Chest, default, 1));
        TestWorld.Available = false;
        Assert.Throws<KilnUnavailableException>(() => game.FindHolders(Chest, default, 1));
    }

    [Fact]
    public void HolderCaptureGrowsItsBufferAndKeepsValueCopiesOfEveryPosition()
    {
        for (uint i = 0; i < 130; i++)
            TestWorld.World[2042 + i] = new SpawnLink.Ent(new EntityId(2042 + i), Chest, null, new WorldPosition(i * 2, 2, 30), 0);
        var captured = new InstanceGame().CaptureHolders(Chest)!;
        Assert.Equal(130, captured.Count);
        Assert.Equal(2, TestWorld.FindCalls);
        TestWorld.World[2171] = TestWorld.World[2171] with { Position = new WorldPosition(900, 2, 30) };
        Assert.Equal(new WorldPosition(258, 2, 30), captured.Single(c => c.Entity.Value == 2171).Position);
    }

    [Fact]
    public void HolderCaptureFallsBackWhenAPositionCannotBeProved()
    {
        TestWorld.World[2042] = new SpawnLink.Ent(new EntityId(2042), Chest, null, new WorldPosition(10, 2, 30), 0);
        TestWorld.WithoutTransform.Add(2042);
        Assert.Null(new InstanceGame().CaptureHolders(Chest));
        TestWorld.FindResult = 3;
        Assert.Throws<KilnUnavailableException>(() => new InstanceGame().CaptureHolders(Chest));
    }

    [Fact]
    public void HoldersAreFoundThroughKilnSpawn()
    {
        TestWorld.World[2042] = new SpawnLink.Ent(new EntityId(2042), Chest, null, new WorldPosition(10, 0, 10), 0);
        TestWorld.World[2043] = new SpawnLink.Ent(new EntityId(2043), Chest, null, new WorldPosition(30, 0, 10), 0);
        var game = new InstanceGame();
        Assert.Equal([new EntityId(2042)], game.FindHolders(Chest, new WorldPosition(10.2, 0, 10), 0.5));
        Assert.Equal(2, game.FindHolders(Chest, new WorldPosition(20, 0, 10), 16).Count);
    }
}
