// SPDX-License-Identifier: MIT
// Whose state says an owner is in the air: a rider's mount, anyone else's own.
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class OwnerInAirTests
{
    [Fact]
    public void A_rider_is_in_the_air_when_the_mount_is()
    {
        var (owner, mount) = (new EntityId(1), new EntityId(8000));
        // a seated rider never stands on the ground itself: its own state is not asked
        Assert.False(GamePetMover.InAir(owner, _ => mount, e => e == owner));
        Assert.True(GamePetMover.InAir(owner, _ => mount, e => e == mount));
        Assert.True(GamePetMover.InAir(owner, _ => null, e => e == owner));
        Assert.False(GamePetMover.InAir(owner, _ => null, _ => false));
    }
}
