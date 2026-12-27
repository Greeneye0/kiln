// SPDX-License-Identifier: MIT
// Mod API 0.2.80: Queries.EntitiesInSphereWith, the entities near a point that have a component.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace QueriesTests;

public sealed class EntitiesWithTests
{
    private static KilnHarness Started()
    {
        var kiln = new KilnHarness();
        kiln.Step(2);
        return kiln;
    }

    [Fact]
    public void The_answer_is_EntitiesInSphere_with_the_others_left_out()
    {
        using var kiln = Started();
        var random = new Random(7);
        WorldPosition At() => new(random.Next(-20, 21), random.Next(-5, 6), random.Next(-20, 21));  // whole metres: ties happen
        var made = new List<EntityId>();
        for (var i = 0; i < 200; i++)
        {
            var e = kiln.Entities.Create(At());
            if (random.Next(3) == 0) kiln.Entities.SetBytes(e, "Movement", new byte[80]);
            made.Add(e);
        }
        for (var i = 0; i < 40; i++)
        {
            var center = At();
            var radius = random.Next(0, 25);
            var exclude = made[random.Next(made.Count)];
            var max = i % 3 == 0 ? random.Next(1, 5) : Queries.MaxEntities;
            var expected = kiln.Run(() => Queries.EntitiesInSphere(center, radius, exclude).Entities.Where(e => World.Has(e, "Movement")).ToList());
            var got = kiln.Run(() => Queries.EntitiesInSphereWith("Movement", center, radius, exclude, max));
            Assert.True(got.Ok);
            Assert.Null(got.Reason);
            Assert.Equal(expected.Take(max), got.Entities);
            Assert.Equal(expected.Count, got.Total);
            Assert.Equal(expected.Count > max, got.Truncated);
        }
    }

    [Fact]
    public void A_component_nothing_has_gives_nothing_and_bad_arguments_are_refused()
    {
        using var kiln = Started();
        var center = new WorldPosition(0, 10, 0);
        kiln.Entities.Create(center);

        var none = kiln.Run(() => Queries.EntitiesInSphereWith("NoSuchComponent", center, 5));
        Assert.True(none.Ok);
        Assert.Empty(none.Entities);
        Assert.Equal(0, none.Total);

        Assert.Throws<InvalidOperationException>(() => Queries.EntitiesInSphereWith("Movement", center, 5));  // off the tick thread
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.EntitiesInSphereWith("", center, 5)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.EntitiesInSphereWith("Movement", center, -1)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.EntitiesInSphereWith("Movement", center, double.NaN)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.EntitiesInSphereWith("Movement", center, 5, max: 0)));
    }
}
