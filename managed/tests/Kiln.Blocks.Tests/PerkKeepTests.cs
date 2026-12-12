// SPDX-License-Identifier: MIT
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln.BlocksTests;

[Collection("instance data")]
public sealed class PerkKeepTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    private readonly PerkKeepRuntime.Keeper _keeper = new();
    private static readonly InstanceFields Copy = Rec.Of(Rec.Sword, level: 7, perksAvailable: 5, perksUnlocked: 3);
    private static string?[] Slots(string perk) => [null, perk, "none", null, "example:fire"];

    public PerkKeepTests() => GearKeepRuntime.Used = true; // no marker writes
    public void Dispose()
    {
        _h.Dispose();
        GearKeepRuntime.ResetForTests();
    }

    [Fact]
    public void IndependentTwinsMoveThroughGiftsAndChestsAndRestoreOnFreshStamps()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var player = w.Join(Hero);
        var one = w.Give(chest, 0, Copy);
        var two = w.Give(player, 3, Copy);
        var fromMod = Slots("speed");
        Assert.True(_keeper.Store(one, fromMod));
        fromMod[1] = "mutated";
        Assert.Equal(Slots("speed"), _keeper.Of(one));
        _keeper.Of(one)![1] = "edited";
        Assert.True(_keeper.Store(two, Slots("strength")));
        w.Move(one, player, 5);
        w.Move(two, chest, 0);
        w.Move(one, chest, 1);
        _h.Save(1);
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        chest = w.HolderAt(ChestTemplate, A);
        var first = w.At(chest, 0);
        var second = w.At(chest, 1);
        Assert.Null(_keeper.Of(one));
        Assert.Null(_keeper.Of(two));
        Assert.Equal(Slots("speed"), _keeper.Of(second));
        Assert.Equal(Slots("strength"), _keeper.Of(first));
        var restored = new Dictionary<ItemInstanceRef, string?[]>();
        PerkKeepRuntime.Restore((_, _) => false); // registry unavailable, retry on the next pass
        PerkKeepRuntime.Restore((item, names) => restored.TryAdd(item, names));
        Assert.Equal(2, restored.Count);
        Assert.Equal(Slots("speed"), restored[second]);
        Assert.Equal(Slots("strength"), restored[first]);
        Assert.True(_keeper.Store(first, null));
        Assert.Null(_keeper.Of(first));
        _h.Save(2);
        _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        chest = w.HolderAt(ChestTemplate, A);
        Assert.Null(_keeper.Of(w.At(chest, 0)));
        Assert.Equal(Slots("speed"), _keeper.Of(w.At(chest, 1)));
    }

    [Fact]
    public void AStaleStampOrMalformedDataCannotAssignAnotherItem()
    {
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var item = w.Give(chest, 4, Copy);
        Assert.True(_keeper.Store(item, Slots("one")));
        w.Destroy(item);
        var next = w.Give(chest, 4, Copy, reuseId: item.Entity.Id.Value);
        Assert.False(_keeper.Store(item, Slots("two")));
        Assert.Null(_keeper.Of(next));
        Assert.False(_keeper.Store(next, ["short"]));
        Assert.False(_keeper.Store(next, Slots("   ")));
        next.Set(PerkKeepRuntime.Key, new PerkKeptData { Item = next.Item.Value + 1, Slots = Slots("wrong") });
        Assert.Null(_keeper.Of(next));
        PerkKeepRuntime.Restore((_, _) => throw new InvalidOperationException("wrong item"));
        next.Set(PerkKeepRuntime.Key, new PerkKeptData { Item = next.Item.Value, Slots = ["short"] });
        PerkKeepRuntime.Restore((_, _) => throw new InvalidOperationException("short payload"));
        Assert.True(_keeper.Store(next, new string?[5]));
        Assert.False(next.Has(PerkKeepRuntime.Key));
    }

    [Fact]
    public void TwinBackpackItemsAndDistinctEquippedGearReturnAfterRestart()
    {
        var w = _h.World;
        var player = w.Join(Hero);
        var ring = w.Give(player, 256, Rec.Of(Rec.Ring, level: 7));
        var first = w.Give(player, 4, Copy);
        var second = w.Give(player, 8, Copy);
        Assert.True(_keeper.Store(ring, Slots("worn")));
        Assert.True(_keeper.Store(first, Slots("left")));
        Assert.True(_keeper.Store(second, Slots("right")));
        _h.Tick();
        _h.Save(1);
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        w.PlayerLoaderWornFirst = true;
        var joined = w.Join(Hero);
        _h.Tick();
        Assert.Equal(Slots("worn"), _keeper.Of(w.At(joined, 256)));
        Assert.Equal(Slots("left"), _keeper.Of(w.At(joined, 4)));
        Assert.Equal(Slots("right"), _keeper.Of(w.At(joined, 8)));
    }
}
