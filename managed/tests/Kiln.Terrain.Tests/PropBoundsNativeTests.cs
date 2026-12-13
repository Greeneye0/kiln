// SPDX-License-Identifier: MIT
// Prop extents (33.x, api-geometry): Kiln.Build's mirrors of kiln_build.h's prop extent records and their conversion to
// PropGeometry / PropOverlap: unknown is null (never empty), known empty is false, the match bits, completeness only with
// no reason. Internal to Kiln.Build (this project sees its internals); the public contract is Kiln.Contract.Tests'
// PropBoundsContractTests, the geometry native/services/build/tests/prop_bounds_test.sh.
using System.Numerics;
using System.Runtime.CompilerServices;
using Kiln;
using Xunit;

namespace TerrainTests;

public sealed unsafe class PropBoundsNativeTests
{
    private static PlacedProp Lantern() => new(new EntityId(5001), Guid.Empty, "Prop_Lantern_01", new WorldPosition(10, 20, 30),
        Quaternion.Identity, Vector3.One, 0, default, PropFlags.Placed);

    [Fact]
    public void PropBounds_NativeMirrorsMatchKilnBuildH()
    {
        Assert.Equal(336, Unsafe.SizeOf<PropGeometryNative.Geometry>());
        Assert.Equal(64, Unsafe.SizeOf<PropGeometryNative.OverlapQuery>());
        Assert.Equal(24, Unsafe.SizeOf<PropGeometryNative.OverlapResult>());
        Assert.Equal(256, Unsafe.SizeOf<PropGeometryNative.Table>());
        // KILN_BUILD_EXTENT_* and the managed enum are the same numbers
        Assert.Equal(1, (int)PropExtent.Model);
        Assert.Equal(2, (int)PropExtent.Collider);
        Assert.Equal(3, (int)PropExtent.Either);
        Assert.Null(PropGeometryNative.Of(null));
    }

    [Fact]
    public void PropBounds_UnknownIsNullAndKnownEmptyIsFalse()
    {
        // unknown model (a dedicated server): null box, not known, visibility unknown, the reason says why
        var g = new PropGeometryNative.Geometry { ModelReason = 1, ColliderReason = 9, Parts = 2 };
        var unknown = PropGeometryNative.ToGeometry(&g, Lantern(), matchable: false);
        Assert.Null(unknown.Model);
        Assert.False(unknown.ModelKnown);
        Assert.Null(unknown.HasVisibleModel);
        Assert.Contains("dedicated server", unknown.Reason);
        Assert.Contains("collider: not qualified", unknown.Reason);
        Assert.Equal(2, unknown.Parts);
        Assert.Null(unknown.MatchedBy);

        // known no model: null box but known, and known not visible (false, never null)
        g = new PropGeometryNative.Geometry { Flags = PropGeometryNative.FModelNone | PropGeometryNative.FVisibleKnown, ColliderReason = 9 };
        var none = PropGeometryNative.ToGeometry(&g, Lantern(), matchable: false);
        Assert.Null(none.Model);
        Assert.True(none.ModelKnown);
        Assert.False(none.HasVisibleModel);
        Assert.DoesNotContain("model:", none.Reason);

        // known box, visible
        g = new PropGeometryNative.Geometry { Flags = PropGeometryNative.FModel | PropGeometryNative.FVisibleKnown | PropGeometryNative.FVisible };
        g.ModelMin[0] = -1; g.ModelMin[1] = 0; g.ModelMin[2] = -2;
        g.ModelMax[0] = 1; g.ModelMax[1] = 3; g.ModelMax[2] = 2;
        var known = PropGeometryNative.ToGeometry(&g, Lantern(), matchable: false);
        Assert.Equal(new WorldAabb(new(-1, 0, -2), new(1, 3, 2)), known.Model);
        Assert.True(known.ModelKnown);
        Assert.True(known.HasVisibleModel);
        Assert.Null(known.Collider);
        Assert.False(known.ColliderKnown);
    }

    [Fact]
    public void PropBounds_MatchedByFollowsTheMatchBits()
    {
        var g = new PropGeometryNative.Geometry { Flags = PropGeometryNative.FModel | PropGeometryNative.FMatchModel };
        Assert.Equal(PropExtent.Model, PropGeometryNative.ToGeometry(&g, Lantern(), matchable: true).MatchedBy);
        g.Flags = PropGeometryNative.FMatchCollider;
        Assert.Equal(PropExtent.Collider, PropGeometryNative.ToGeometry(&g, Lantern(), matchable: true).MatchedBy);
        g.Flags = PropGeometryNative.FMatchModel | PropGeometryNative.FMatchCollider;
        Assert.Equal(PropExtent.Either, PropGeometryNative.ToGeometry(&g, Lantern(), matchable: true).MatchedBy);
        Assert.Null(PropGeometryNative.ToGeometry(&g, Lantern(), matchable: false).MatchedBy);
    }

    [Fact]
    public void PropBounds_OverlapIsCompleteOnlyWithNoReason()
    {
        var empty = Array.Empty<PropGeometry>();
        var done = PropGeometryNative.ToOverlap(empty, new PropGeometryNative.OverlapResult { Complete = 1, Scanned = 4 });
        Assert.True(done.Complete);
        Assert.Equal("", done.Reason);
        Assert.Equal(4, done.Scanned);

        var partial = PropGeometryNative.ToOverlap(empty, new PropGeometryNative.OverlapResult
        {
            Complete = 0, Undecided = 3,
            Incomplete = PropGeometryNative.IModelUnknown | PropGeometryNative.IColliderUnknown | PropGeometryNative.IUnloaded |
                         PropGeometryNative.IUnproved | PropGeometryNative.IParts,
        });
        Assert.False(partial.Complete);
        Assert.Equal(3, partial.Undecided);
        foreach (var part in (string[])["model extents are unknown", "collider extents", "not loaded", "residency", "parts"])
            Assert.Contains(part, partial.Reason);

        // a native "complete" with a reason bit is not complete (never trust one half)
        var odd = PropGeometryNative.ToOverlap(empty, new PropGeometryNative.OverlapResult { Complete = 1, Incomplete = PropGeometryNative.IUnloaded });
        Assert.False(odd.Complete);
        // incomplete without a bit still says something
        var bare = PropGeometryNative.ToOverlap(empty, new PropGeometryNative.OverlapResult());
        Assert.False(bare.Complete);
        Assert.False(string.IsNullOrEmpty(bare.Reason));
    }
}
