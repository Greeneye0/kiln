// SPDX-License-Identifier: MIT
// A NoLoot summon's body keeps no drops: its id is remembered for a minute after its death. Kept by id alone, a creature
// that got the id since (the game hands ids out again) and died in that minute lost its drops too. The serial at death
// tells them apart while the dead creature is still there to read, as it is when its drops are reported.
using Kiln;
using Xunit;

namespace Kiln.BlockTests;

public sealed class SummonLootBodyTests
{
    [Fact]
    public void Another_creature_with_the_dead_summons_id_keeps_its_drops()
    {
        var bodies = new Dictionary<uint, (long At, ulong Serial, WorldPosition? Place)> { [40] = (1000, 7, null), [41] = (1000, 0, null) };
        Assert.False(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 8, noLoot: false));  // a wolf with id 40 now
        Assert.False(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 0, noLoot: false));
        Assert.True(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 7, noLoot: false));   // the summon's own body
        bodies[40] = (1000, 7, null);
        Assert.False(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 0, noLoot: false));  // present without a stamp
        Assert.True(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 0, noLoot: false, gone: true));
        Assert.False(SummonLoot.Takes(bodies, new EntityId(41), now: 2000, serialNow: 9, noLoot: false));  // the new stamp proves no match
        Assert.True(SummonLoot.Takes(bodies, new EntityId(41), now: 2000, serialNow: 0, noLoot: false));   // no serial source: as before
        Assert.False(SummonLoot.Takes(bodies, new EntityId(42), now: 2000, serialNow: 3, noLoot: false));
        Assert.True(SummonLoot.Takes(bodies, new EntityId(42), now: 2000, serialNow: 3, noLoot: true));    // a summon still tracked
    }

    // A body that is gone gives no serial, and neither does a game without a serial source: then the place tells them apart.
    // A wild creature that got the id and died elsewhere keeps its drops; the summon's own may still come.
    [Fact]
    public void A_wild_creature_with_the_id_that_dies_elsewhere_keeps_its_drops_after_its_body_is_gone()
    {
        var died = new WorldPosition(100, 20, 100);
        var bodies = new Dictionary<uint, (long At, ulong Serial, WorldPosition? Place)> { [40] = (1000, 7, died), [41] = (1000, 0, died) };
        var far = new WorldPosition(150, 20, 100);
        Assert.False(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 0, noLoot: false, gone: true, container: far));
        Assert.False(SummonLoot.Takes(bodies, new EntityId(41), now: 2000, serialNow: 0, noLoot: false, container: far));  // no serial source
        Assert.Equal(2, bodies.Count);
        var near = new WorldPosition(103, 19, 101);  // the summon's own drops, late, a few metres from where it died
        Assert.True(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 0, noLoot: false, gone: true, container: near));
        Assert.True(SummonLoot.Takes(bodies, new EntityId(41), now: 2000, serialNow: 0, noLoot: false, container: near));
        Assert.Empty(bodies);
    }

    [Fact]
    public void Where_a_place_cannot_be_read_the_body_is_taken_as_before()
    {
        var bodies = new Dictionary<uint, (long At, ulong Serial, WorldPosition? Place)>
        {
            [40] = (1000, 7, null),  // where it died was not read
            [41] = (1000, 7, new WorldPosition(100, 20, 100)),
        };
        Assert.True(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 0, noLoot: false, gone: true,
            container: new WorldPosition(150, 20, 100)));
        Assert.True(SummonLoot.Takes(bodies, new EntityId(41), now: 2000, serialNow: 0, noLoot: false, gone: true, container: null));
        Assert.Empty(bodies);
    }

    [Fact]
    public void A_serial_that_proves_the_summon_takes_its_body_wherever_it_lies()
    {
        // a flying summon killed in the air: its body comes down far below where the sweep saw it dead
        var bodies = new Dictionary<uint, (long At, ulong Serial, WorldPosition? Place)> { [40] = (1000, 7, new WorldPosition(100, 60, 100)) };
        Assert.True(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 7, noLoot: false,
            container: new WorldPosition(100, 20, 100)));
    }

    [Fact]
    public void A_body_older_than_a_minute_is_forgotten()
    {
        var bodies = new Dictionary<uint, (long At, ulong Serial, WorldPosition? Place)> { [40] = (1000, 7, null) };
        Assert.False(SummonLoot.Takes(bodies, new EntityId(40), now: 1000 + SummonLoot.DropsMs + 1, serialNow: 7, noLoot: false));
        Assert.Empty(bodies);
    }
}
