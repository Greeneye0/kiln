// SPDX-License-Identifier: MIT
// The managed record of a PreferTarget hold (Creatures.Held, read back by CreatureRef.Reset through DropHolds) agrees with
// native's (rules.cpp target_prefer_api): an endless or huge hold is held until it is let go, never an expiry in the past.
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class TargetHoldTests
{
    [Theory]
    [InlineData(double.PositiveInfinity, 0x7e57_0001u)]
    [InlineData(double.MaxValue, 0x7e57_0002u)]
    [InlineData(1e300, 0x7e57_0003u)]
    [InlineData(5.0, 0x7e57_0004u)]
    public void An_endless_or_huge_hold_is_still_held(double seconds, uint id)
    {
        var owner = new Creatures.OwnerKey(id, null, "target-hold-tests");
        var creature = new EntityId(id);
        Creatures.Held(owner, creature, Creatures.Hold.Target, true, seconds);
        Assert.Equal(Creatures.Hold.Target, Creatures.DropHolds(owner, creature));
    }
}
