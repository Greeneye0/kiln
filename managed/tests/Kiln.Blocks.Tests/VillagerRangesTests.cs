// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>Villager.SetRanges (since mod API 0.2.30) without a game: the arguments and the template fields it names. The
/// edit itself is kiln.gamedata's (a lab: mods/tests/ll-api-test).</summary>
public sealed class VillagerRangesTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ARangeNotPositiveFiniteIsABadArgument(double v) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Villager.Check(v, "bed"));

    [Theory]
    [InlineData(null)]
    [InlineData(0.5d)]
    [InlineData(1d)]
    [InlineData(50d)]
    [InlineData(256d)]
    [InlineData(257d)]
    public void NullKeepsAndAnyPositiveFiniteRangeIsTaken(double? v) => Villager.Check(v, "work");

    [Fact]
    public void TheRangesAreTheTemplatesBedAndTargetRadius()
    {
        // ActiveNpcState.searchTargetSetup: bedRadius (the game's bed upkeep and Survivors.AssignBed) and targetRadius
        Assert.Equal("ActiveNpcState.searchTargetSetup.bedRadius", Villager.BedPath);
        Assert.Equal("ActiveNpcState.searchTargetSetup.targetRadius", Villager.WorkPath);
        Assert.Equal(256, Villager.MaxRange);
    }

    // review (0.2.0-dev.31.33): kiln.creatures keeps a layer as long as its entity, and a hosted world loaded again in the
    // same game can give the same villager the same entity id: a mod's ranges must not carry into the next world.
    [Fact]
    public void AnOlderWorldsRangesComeOffAtTheNextWorldsFirstPump()
    {
        long session = 1;
        var dropped = new List<(EntityId, ulong)>();
        var l = new VillagerRangeLayers { Session = () => session, ResetLayers = (e, o) => dropped.Add((e, o.Native)) };
        var mod = Creatures.OwnerKey.Named("test-mod");
        l.Wrote(new EntityId(5), mod);
        l.Wrote(new EntityId(6), mod);
        l.Pump();
        Assert.Empty(dropped);  // this world's
        l.Reset(new EntityId(6), mod);
        session++;
        l.Pump();
        Assert.Equal([(new EntityId(5), mod.Native)], dropped);  // 6 was reset by the mod already
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public void TheModsFirstSetRangesInTheNextWorldTakesTheOldLayerOffFirst()
    {
        long session = 1;
        var dropped = new List<EntityId>();
        var l = new VillagerRangeLayers { Session = () => session, ResetLayers = (e, _) => dropped.Add(e) };
        var mod = Creatures.OwnerKey.Named("test-mod");
        l.Wrote(new EntityId(5), mod);
        session++;
        l.Wrote(new EntityId(5), mod);  // before Kiln's first pump in the next world: the old bed and work layers go first
        Assert.Equal([new EntityId(5)], dropped);
        l.Pump();
        Assert.Single(dropped);  // the new one stays
        Assert.Equal(1, l.Count);
    }
}
