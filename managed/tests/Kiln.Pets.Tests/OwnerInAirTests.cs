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
        static Func<EntityId, OwnerAir> Falls(EntityId who) => e => e == who ? OwnerAir.Falls : OwnerAir.No;
        Assert.Equal(OwnerAir.No, GamePetMover.AirOf(owner, _ => mount, Falls(owner)));
        Assert.Equal(OwnerAir.Falls, GamePetMover.AirOf(owner, _ => mount, Falls(mount)));
        Assert.Equal(OwnerAir.Falls, GamePetMover.AirOf(owner, _ => null, Falls(owner)));
        Assert.Equal(OwnerAir.No, GamePetMover.AirOf(owner, _ => null, _ => OwnerAir.No));
    }

    [Fact]
    public void Falling_is_told_from_gliding_and_flying()
    {
        static OwnerAir Of(params PlayerStateId[] on) => GamePetMover.AirOf(s => on.Contains(s));
        Assert.Equal(OwnerAir.Falls, Of(PlayerStateId.Airborne, PlayerStateId.LocomotionFalling));
        Assert.Equal(OwnerAir.Flies, Of(PlayerStateId.Airborne, PlayerStateId.LocomotionHangGliding));
        Assert.Equal(OwnerAir.Flies, Of(PlayerStateId.LocomotionBuildingFlying));
        Assert.Equal(OwnerAir.No, Of(PlayerStateId.LocomotionSwimming));
        Assert.Equal(OwnerAir.No, GamePetMover.AirOf(_ => null));
    }
}
