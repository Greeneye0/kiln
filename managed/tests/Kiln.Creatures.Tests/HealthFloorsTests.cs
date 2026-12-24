// SPDX-License-Identifier: MIT
// /creature set <e> min-health and max-health, /creature dummy (0.2.0-dev.32.37): the floor's arithmetic and max-health's value.
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class HealthFloorsTests
{
    [Theory]
    [InlineData(100, 30, 1, 30)]   // above the floor: the whole hit
    [InlineData(20, 30, 1, 19)]    // would kill: down to the floor
    [InlineData(1, 30, 1, 0)]      // at the floor: nothing
    [InlineData(60, 30, 50, 10)]   // a higher floor
    [InlineData(40, 30, 50, 0)]    // already under it: nothing more
    [InlineData(-1, 30, 1, 30)]    // unknown health: unchanged
    public void A_hit_never_takes_health_below_the_floor(int before, int amount, int min, int expected) =>
        Assert.Equal(expected, HealthFloors.Clamp(before, amount, min));

    [Theory]
    [InlineData(70, 100, 1, false)]
    [InlineData(50, 100, 1, true)]   // half: refilled
    [InlineData(1, 100, 1, true)]    // at the floor
    [InlineData(1, 0, 1, true)]
    public void A_dummy_refills_once_it_is_low(int after, int max, int min, bool expected) =>
        Assert.Equal(expected, HealthFloors.NeedsRefill(after, max, min));

    [Fact]
    public void Max_health_takes_a_number_or_a_factor_of_the_creatures_own()
    {
        Assert.Equal(5000, HealthFloors.MaxHealthTarget("5000", 99));
        Assert.Equal(990, HealthFloors.MaxHealthTarget("x10", 99));
        Assert.Equal(149, HealthFloors.MaxHealthTarget("X1.5", 99));
        // Values above 1,000,000,000 up to int.MaxValue are accepted without clamping (W33); > int.MaxValue still fails (Class 1).
        Assert.Equal(1_500_000_000, HealthFloors.MaxHealthTarget("1500000000", 99));
        Assert.Equal(2_000_000_000, HealthFloors.MaxHealthTarget("x20000000", 100));
        Assert.Throws<OverflowException>(() => HealthFloors.MaxHealthTarget("3000000000", 99));
        Assert.Throws<FormatException>(() => HealthFloors.MaxHealthTarget("x30000000", 100));
        Assert.Throws<FormatException>(() => HealthFloors.MaxHealthTarget("0", 99));
        Assert.Throws<FormatException>(() => HealthFloors.MaxHealthTarget("x0", 99));
        Assert.Throws<FormatException>(() => HealthFloors.MaxHealthTarget("x2", 0));
        Assert.Throws<FormatException>(() => HealthFloors.MaxHealthTarget("lots", 99));
    }
}

public sealed class DespawnPickTests
{
    [Fact]
    public void Dead_takes_only_corpses()
    {
        var list = Despawn.Dead([
            (new EntityId(5010), new Health(0, 119, true, true, false)),
            (new EntityId(5011), new Health(50, 119, false, true, false)),
            (new EntityId(5012), new Health(0, 119, false, true, false)),
            (new EntityId(5013), null),
        ]);
        Assert.Equal([new EntityId(5010), new EntityId(5012)], list);
    }

    [Fact]
    public void Players_are_never_picked()
    {
        Assert.Empty(Despawn.Dead([(new EntityId(3), new Health(0, 100, true, true, false))]));
        Assert.Empty(Despawn.Spawned([(new EntityId(3), true, new WorldPosition(0, 0, 0), true)], new WorldPosition(0, 0, 0), 30));
    }

    [Fact]
    public void Spawned_takes_live_tracked_creatures_within_the_radius()
    {
        var at = new WorldPosition(0, 0, 0);
        var list = Despawn.Spawned([
            (new EntityId(5020), true, new WorldPosition(5, 0, 0), true),
            (new EntityId(5021), true, new WorldPosition(50, 0, 0), true),    // too far
            (new EntityId(5022), false, new WorldPosition(1, 0, 0), true),    // record of a gone entity
            (EntityId.None, true, new WorldPosition(1, 0, 0), true),
            (new EntityId(5023), true, new WorldPosition(2, 0, 0), false),    // an item, a prop or a building a mod spawned
        ], at, 30);
        Assert.Equal([new EntityId(5020)], list);
    }

    [Fact]
    public void A_floor_is_not_set_on_a_player()
    {
        Assert.Throws<ArgumentException>(() => HealthFloors.Set(new EntityId(3), 1, false));
        Assert.Null(HealthFloors.Of(new EntityId(3)));
    }
}
