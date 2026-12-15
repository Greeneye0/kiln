// SPDX-License-Identifier: MIT
// Prop extents (33.x, api-geometry): Build.PropBounds and Build.PropsOverlapping by the public contract. The geometry is
// pinned natively (native/services/build/tests/prop_bounds_test.sh); the native record mirrors and their conversion
// (unknown versus known-empty, match and completeness reporting) by Kiln.Terrain.Tests' PropBoundsNativeTests.
using System.Numerics;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class PropBoundsContractTests : ContractTest
{
    private static PlacedProp Lantern() => new(new EntityId(5001), Guid.Empty, "Prop_Lantern_01", new WorldPosition(10, 20, 30),
        Quaternion.Identity, Vector3.One, 0, default, PropFlags.Placed);

    [Fact]
    public void PropBounds_WithoutKilnBuild_ThrowsUnavailableNamingIt()
    {
        AssertUnavailable("kiln.build", () => Build.PropBounds(new EntityId(5000)));
        AssertUnavailable("kiln.build", () => Build.PropColliderBounds(new EntityId(5000)));
        AssertUnavailable("kiln.build", () => Build.PropsOverlapping(new(0, 0, 0), new(1, 1, 1)));
    }

    [Fact]
    public void PropBounds_ArgumentsAreCheckedBeforeTheService()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Build.PropsOverlapping(default, default, filter: (PropFilter)8));
        Assert.Throws<ArgumentException>(() => Build.PropsOverlapping(new(double.NaN, 0, 0), new(1, 1, 1)));
        Assert.Throws<ArgumentException>(() => Build.PropsOverlapping(new(0, 0, 0), new(1, double.PositiveInfinity, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build.PropsOverlapping(new(0, 0, 0), new(1, 1, 1), (PropExtent)0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build.PropsOverlapping(default, default, (PropExtent)3));
    }

    [Fact]
    public void PropBounds_MembersCarryTheirContract()
    {
        var bounds = Method(typeof(Build), "PropBounds", typeof(EntityId));
        var collider = Method(typeof(Build), "PropColliderBounds", typeof(EntityId));
        AssertHas<TickThreadOnlyAttribute>(collider);
        AssertHas<ServerOnlyAttribute>(collider);
        AssertRequires(collider, "kiln.build");
        var overlap = Method(typeof(Build), "PropsOverlapping", typeof(WorldPosition), typeof(WorldPosition), typeof(PropExtent), typeof(PropFilter));
        AssertHas<TickThreadOnlyAttribute>(bounds);
        AssertHas<TickThreadOnlyAttribute>(overlap);
        AssertHas<ServerOnlyAttribute>(bounds);  // a joined client has no server world to read
        AssertHas<ServerOnlyAttribute>(overlap);
        AssertRequires(bounds, "kiln.build");
        AssertRequires(overlap, "kiln.build");
        Assert.Equal(PropExtent.Model, (PropExtent)overlap.GetParameters()[2].DefaultValue!);
        Assert.Equal(PropFilter.Placed, (PropFilter)overlap.GetParameters()[3].DefaultValue!);
    }

    [Fact]
    public void PropBounds_WorldAabbIsClosed()
    {
        var a = new WorldAabb(new(0, 0, 0), new(1, 1, 1));
        Assert.True(a.Intersects(new WorldAabb(new(1, 0, 0), new(2, 1, 1))));   // a shared face
        Assert.True(a.Intersects(new WorldAabb(new(1, 1, 1), new(1, 1, 1))));   // a shared corner
        Assert.False(a.Intersects(new WorldAabb(new(1.0001, 0, 0), new(2, 1, 1))));
        Assert.True(a.Contains(new(1, 1, 1)));
        Assert.False(a.Contains(new(-0.0001, 0.5, 0.5)));
        Assert.Equal(new WorldPosition(0.5, 0.5, 0.5), a.Center);
        var extreme = new WorldPosition(double.MaxValue, -double.MaxValue, 0);
        Assert.Equal(extreme, new WorldAabb(extreme, extreme).Center);
    }

    [Fact]
    public void PropBounds_EveryNewValueHasADisplayName()
    {
        foreach (var e in Enum.GetValues<PropExtent>()) Assert.False(string.IsNullOrEmpty(PropExtents.DisplayName(e)));
        Assert.False(string.IsNullOrEmpty(PropExtents.DisplayName((PropExtent)99)));
        Assert.Equal("2 x 3 x 4 m at (1, 1.5, 2)", new WorldAabb(new(0, 0, 0), new(2, 3, 4)).DisplayName);
        var g = new PropGeometry(Lantern(), null, null, "model: x");
        Assert.False(string.IsNullOrEmpty(g.DisplayName));
        Assert.Equal(Lantern().DisplayName, g.DisplayName);
        Assert.False(string.IsNullOrEmpty(new PropGeometry(null!, null, null, "").DisplayName));
        Assert.False(string.IsNullOrEmpty(new PropOverlap(null!, false, "").DisplayName));
        Assert.Equal("0 props", new PropOverlap([], true, "").DisplayName);
        Assert.Equal("1 prop (maybe more)", new PropOverlap([g], false, "why").DisplayName);
        Assert.Equal("2 props", new PropOverlap([g, g], true, "").DisplayName);
    }
}
