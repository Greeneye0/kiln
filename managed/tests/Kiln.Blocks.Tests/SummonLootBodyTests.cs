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
        var bodies = new Dictionary<uint, (long At, ulong Serial)> { [40] = (1000, 7), [41] = (1000, 0) };
        Assert.False(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 8, noLoot: false));  // a wolf with id 40 now
        Assert.False(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 0, noLoot: false));
        Assert.True(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 7, noLoot: false));   // the summon's own body
        bodies[40] = (1000, 7);
        Assert.False(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 0, noLoot: false));  // present without a stamp
        Assert.True(SummonLoot.Takes(bodies, new EntityId(40), now: 2000, serialNow: 0, noLoot: false, gone: true));
        Assert.False(SummonLoot.Takes(bodies, new EntityId(41), now: 2000, serialNow: 9, noLoot: false));  // the new stamp proves no match
        Assert.True(SummonLoot.Takes(bodies, new EntityId(41), now: 2000, serialNow: 0, noLoot: false));   // no serial source: as before
        Assert.False(SummonLoot.Takes(bodies, new EntityId(42), now: 2000, serialNow: 3, noLoot: false));
        Assert.True(SummonLoot.Takes(bodies, new EntityId(42), now: 2000, serialNow: 3, noLoot: true));    // a summon still tracked
    }

    [Fact]
    public void A_body_older_than_a_minute_is_forgotten()
    {
        var bodies = new Dictionary<uint, (long At, ulong Serial)> { [40] = (1000, 7) };
        Assert.False(SummonLoot.Takes(bodies, new EntityId(40), now: 1000 + SummonLoot.DropsMs + 1, serialNow: 7, noLoot: false));
        Assert.Empty(bodies);
    }
}
