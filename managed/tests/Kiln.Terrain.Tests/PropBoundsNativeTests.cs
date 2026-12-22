// SPDX-License-Identifier: MIT
// Prop extents (33.x, api-geometry): Kiln.Build's mirrors of kiln_build.h's prop extent records and their conversion to
// PropGeometry / PropOverlap: unknown is null (never empty), known empty is false, the match bits, completeness only with
// no reason. Internal to Kiln.Build (this project sees its internals); the public contract is Kiln.Contract.Tests'
// PropBoundsContractTests, the geometry native/services/build/tests/prop_bounds_test.sh.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace TerrainTests;

public sealed unsafe class PropBoundsNativeTests
{
    private static PlacedProp Lantern() => new(new EntityId(5001), Guid.Empty, "Prop_Lantern_01", new WorldPosition(10, 20, 30),
        Quaternion.Identity, Vector3.One, 0, default, PropFlags.Placed);

    private static PropGeometryNative.Geometry Measured(uint flags) =>
        new() { Size = 288, Prop = new() { Size = 216 }, Parts = 1, Flags = flags };

    [Fact]
    public void PropBounds_NativeMirrorsMatchKilnBuildH()
    {
        Assert.Equal(216, Unsafe.SizeOf<BuildNative.PropInfo>());
        Assert.Equal(288, Unsafe.SizeOf<PropGeometryNative.Geometry>());
        Assert.Equal(64, Unsafe.SizeOf<PropGeometryNative.OverlapQuery>());
        Assert.Equal(24, Unsafe.SizeOf<PropGeometryNative.OverlapResult>());
        Assert.Equal(264, Unsafe.SizeOf<PropGeometryNative.Table>());
        Assert.Equal(272, Unsafe.SizeOf<PropGeometryNative.ColliderTable>());
        Assert.Equal(2, (int)PropExtent.Collider);
        // KILN_BUILD_EXTENT_* and the managed enum are the same numbers
        Assert.Equal(1, (int)PropExtent.Model);
        Assert.Null(PropGeometryNative.Of(null));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Bounds(uint id, PropGeometryNative.Geometry* result) => BuildNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Overlap(PropGeometryNative.OverlapQuery* query, PropGeometryNative.Geometry* rows,
        nuint capacity, PropGeometryNative.OverlapResult* result) => BuildNative.Ok;

    [Fact]
    public void PropBounds_RequiresBothAppendedMembersAndTheFullTable()
    {
        PropGeometryNative.Table table = default;
        var prefix = (BuildNative.Table*)&table;
        prefix->Header.Version = 1;
        table.PropGeometry = &Bounds;
        table.PropsOverlapping = &Overlap;
        Assert.Equal(248, Marshal.OffsetOf<PropGeometryNative.Table>(nameof(table.PropGeometry)).ToInt32());
        Assert.Equal(256, Marshal.OffsetOf<PropGeometryNative.Table>(nameof(table.PropsOverlapping)).ToInt32());
        foreach (var size in new uint[] { 136, 184, 240, 248, 256, 263 })
        {
            prefix->Header.Size = size;
            Assert.True(PropGeometryNative.Of(prefix) == null);
        }
        prefix->Header.Size = 264;
        Assert.True(PropGeometryNative.Of(prefix) == &table);
        table.PropsOverlapping = null;
        Assert.True(PropGeometryNative.Of(prefix) == null);
        table.PropsOverlapping = &Overlap;
        table.PropGeometry = null;
        Assert.True(PropGeometryNative.Of(prefix) == null);
    }

    [Fact]
    public void ColliderQueriesNeedTheAppendAndCannotConfuseModelAndShapeEvidence()
    {
        PropGeometryNative.ColliderTable t = default;
        var prefix = (BuildNative.Table*)&t;
        prefix->Header.Version = 1;
        t.Base.PropGeometry = &Bounds;
        t.Base.PropsOverlapping = &Overlap;
        t.PropColliderBounds = &Bounds;
        prefix->Header.Size = 264;
        Assert.True(PropGeometryNative.Of(prefix) != null);
        Assert.True(PropGeometryNative.Colliders(PropGeometryNative.Of(prefix)) == null);
        prefix->Header.Size = 272;
        Assert.True(PropGeometryNative.Colliders(PropGeometryNative.Of(prefix)) == &t);
        t.PropColliderBounds = null;
        Assert.True(PropGeometryNative.Colliders(PropGeometryNative.Of(prefix)) == null);
        var g = Measured(PropGeometryNative.FCollider | PropGeometryNative.FMatchCollider);
        var p = PropGeometryNative.ToGeometry(&g, Lantern(), true, PropExtent.Collider);
        Assert.True(p.ColliderKnown);
        Assert.NotNull(p.Collider);
        Assert.False(p.ModelKnown);
        Assert.Null(p.HasVisibleModel);
        Assert.Equal(PropExtent.Collider, p.MatchedBy);
        var r = new PropGeometryNative.OverlapResult { Size = 24, Complete = 1, Count = 1, Scanned = 1 };
        Assert.True(PropGeometryNative.ToOverlap([p], r, extent: PropExtent.Collider).Complete);
        Assert.False(PropGeometryNative.ToOverlap([p], r).Complete);
        var away = new WorldAabb(new(1, 1, 1), new(2, 2, 2));
        Assert.Empty(PropGeometryNative.ToOverlap([p], r, away, extent: PropExtent.Collider).Matches);
        g.ModelMin[0] = double.NaN;
        Assert.False(PropGeometryNative.ToGeometry(&g, Lantern(), true, PropExtent.Collider).ColliderKnown);
        g = Measured(PropGeometryNative.FModel | PropGeometryNative.FCollider);
        Assert.False(PropGeometryNative.ToGeometry(&g, Lantern(), true, PropExtent.Collider).ColliderKnown);
        Assert.False(PropGeometryNative.ToGeometry(&g, Lantern(), true).ModelKnown);
        g = Measured(PropGeometryNative.FColliderNone);
        var empty = PropGeometryNative.ToGeometry(&g, Lantern(), true, PropExtent.Collider);
        Assert.True(empty.ColliderKnown);
        Assert.Null(empty.Collider);
        Assert.Null(empty.MatchedBy);
        // Conflicting visibility/model/none bits, nonzero reason, or inverted corners cannot certify collider bounds.
        g = Measured(PropGeometryNative.FCollider | PropGeometryNative.FVisibleKnown);
        Assert.False(PropGeometryNative.ToGeometry(&g, Lantern(), true, PropExtent.Collider).ColliderKnown);
        g = Measured(PropGeometryNative.FCollider | PropGeometryNative.FColliderNone);
        Assert.False(PropGeometryNative.ToGeometry(&g, Lantern(), true, PropExtent.Collider).ColliderKnown);
        g = Measured(PropGeometryNative.FCollider | PropGeometryNative.FMatchCollider);
        g.ModelReason = 10;
        var badReason = PropGeometryNative.ToGeometry(&g, Lantern(), true, PropExtent.Collider);
        Assert.False(badReason.ColliderKnown);
        Assert.Contains("collider:", badReason.Reason);
        g.ModelReason = 0;
        g.ModelMin[0] = 2;
        g.ModelMax[0] = 1;
        Assert.False(PropGeometryNative.ToGeometry(&g, Lantern(), true, PropExtent.Collider).ColliderKnown);
        var partialCollider = PropGeometryNative.ToOverlap([], new()
        {
            Size = 24, Complete = 0, Undecided = 2,
            Incomplete = PropGeometryNative.IColliderUnknown | PropGeometryNative.IFilter,
        }, extent: PropExtent.Collider);
        Assert.False(partialCollider.Complete);
        Assert.Contains("collider extents are unknown", partialCollider.Reason);
        Assert.Contains("save flags are unknown", partialCollider.Reason);
    }

    private static int _matches, _firstEntity;
    private static readonly List<(int Capacity, bool Blank)> Passes = [];

    // props_overlapping with _matches props. It notes what each pass was handed, then writes over every row it was given.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Found(PropGeometryNative.OverlapQuery* query, PropGeometryNative.Geometry* rows,
        nuint capacity, PropGeometryNative.OverlapResult* result)
    {
        var want = new PropGeometryNative.Geometry { Size = 288 };
        var blank = true;
        for (var i = 0; i < (int)capacity; i++)
        {
            blank &= new ReadOnlySpan<byte>(rows + i, 288).SequenceEqual(new ReadOnlySpan<byte>(&want, 288));
            new Span<byte>(rows + i, 288).Fill(0xAB);
        }
        Passes.Add(((int)capacity, blank));
        for (var i = 0; i < Math.Min(_matches, (int)capacity); i++)
        {
            var row = Measured(PropGeometryNative.FCollider | PropGeometryNative.FMatchCollider);
            row.Prop.Entity = (uint)(_firstEntity + i);
            row.ModelMax[0] = row.ModelMax[1] = row.ModelMax[2] = 1;
            rows[i] = row;
        }
        *result = new() { Size = 24, Complete = 1, Scanned = (uint)_matches, Count = (uint)_matches };
        return _matches > (int)capacity ? BuildNative.BufferTooSmall : BuildNative.Ok;
    }

    private static PropOverlap Query(int matches, int firstEntity)
    {
        (_matches, _firstEntity) = (matches, firstEntity);
        Passes.Clear();
        PropGeometryNative.Table table = default;
        table.PropsOverlapping = &Found;
        PropGeometryNative.OverlapQuery q = default;
        return PropGeometryNative.Query(&table, &q, new WorldAabb(default, new(1, 1, 1)), PropFilter.All, PropExtent.Collider);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    [InlineData(1024)]
    [InlineData(1025)]
    public void PropsOverlapping_WalksTheWorldOnceUpTo1024Matches(int matches)
    {
        var first = Query(matches, 5000);
        Assert.Equal(matches > 1024 ? [(1024, true), (matches, true)] : [(1024, true)], Passes);
        Assert.True(first.Complete, first.Reason);
        Assert.Equal(matches, first.Matches.Count);

        // The rows are pooled: a later query finds them cleared, and nothing an earlier answer holds is in them.
        var second = Query(matches, 9000);
        Assert.All(Passes, pass => Assert.True(pass.Blank));
        Assert.Equal(Enumerable.Range(5000, matches), first.Matches.Select(m => (int)m.Prop.Entity.Value));
        Assert.Equal(Enumerable.Range(9000, matches), second.Matches.Select(m => (int)m.Prop.Entity.Value));
        Assert.All(first.Matches, m => Assert.Equal(new WorldAabb(default, new(1, 1, 1)), m.Collider));
    }

    [Fact]
    public void PropBounds_UnqualifiedOrCorruptRowsCannotCertifyVisibilityOrCompleteness()
    {
        var g = new PropGeometryNative.Geometry
        {
            Size = 288, Prop = new() { Size = 216 }, Parts = 1,
            Flags = PropGeometryNative.FModel | PropGeometryNative.FVisibleKnown | PropGeometryNative.FVisible |
                    PropGeometryNative.FMatchModel, ModelReason = 9,
        };
        var row = PropGeometryNative.ToGeometry(&g, Lantern(), true);
        Assert.False(row.ModelKnown);
        Assert.Null(row.HasVisibleModel);
        Assert.Null(row.MatchedBy);
        g.ModelReason = 0;
        g.ModelMin[0] = double.NaN;
        Assert.Null(PropGeometryNative.ToGeometry(&g, Lantern(), true).Model);
        var invalid = PropGeometryNative.ToOverlap([row], new() { Size = 24, Complete = 1, Scanned = 1, Count = 1 });
        Assert.False(invalid.Complete);
        Assert.Empty(invalid.Matches);
        var valid = new PropGeometry(Lantern(), new(default, new(1, 1, 1)), true, "") { MatchedBy = PropExtent.Model };
        var reply = new PropGeometryNative.OverlapResult { Size = 24, Complete = 1, Scanned = 3, Count = 3 };
        var partial = PropGeometryNative.ToOverlap([row, valid, valid], reply);
        Assert.False(partial.Complete);
        Assert.Same(valid, Assert.Single(partial.Matches));
        Assert.Empty(PropGeometryNative.ToOverlap([valid], reply, new(new(2, 2, 2), new(3, 3, 3))).Matches);
        g.Flags = PropGeometryNative.FModelNone | PropGeometryNative.FVisibleKnown | PropGeometryNative.FVisible;
        Assert.Null(PropGeometryNative.ToGeometry(&g, Lantern(), false).HasVisibleModel);
        Assert.False(PropGeometryNative.ToOverlap([], new() { Size = 24, Complete = 1, Undecided = 1 }).Complete);
        Assert.False(PropGeometryNative.ToOverlap([], new() { Size = 24, Complete = 2 }).Complete);
        Assert.False(PropGeometryNative.ToOverlap([], new() { Size = 24, Complete = 1, Count = 1 }).Complete);
    }

    [Theory]
    [InlineData(287, 216, 1)]
    [InlineData(288, 215, 1)]
    [InlineData(288, 216, 0)]
    public void PropBounds_RejectsTruncatedOrUnmeasuredRows(int size, int propSize, int parts)
    {
        var g = new PropGeometryNative.Geometry
        {
            Size = (uint)size, Prop = new() { Size = (uint)propSize }, Parts = (uint)parts,
            Flags = PropGeometryNative.FModel | PropGeometryNative.FMatchModel |
                    PropGeometryNative.FVisibleKnown | PropGeometryNative.FVisible,
        };
        var row = PropGeometryNative.ToGeometry(&g, Lantern(), true);
        Assert.False(row.ModelKnown);
        Assert.Null(row.HasVisibleModel);
        Assert.Null(row.MatchedBy);
    }

    [Fact]
    public void PropBounds_TruncatedSummaryCannotProveEmpty() =>
        Assert.False(PropGeometryNative.ToOverlap([], new() { Size = 23, Complete = 1 }).Complete);

    [Fact]
    public void PropBounds_UnknownIsNullAndKnownEmptyIsFalse()
    {
        // unknown model (a dedicated server): null box, not known, visibility unknown, the reason says why
        var g = new PropGeometryNative.Geometry { Size = 288, Prop = new() { Size = 216 }, ModelReason = 1, Parts = 2 };
        var unknown = PropGeometryNative.ToGeometry(&g, Lantern(), matchable: false);
        Assert.Null(unknown.Model);
        Assert.False(unknown.ModelKnown);
        Assert.Null(unknown.HasVisibleModel);
        Assert.Contains("dedicated server", unknown.Reason);
        Assert.Equal(2, unknown.Parts);
        Assert.Null(unknown.MatchedBy);

        // known no model: null box but known, and known not visible (false, never null)
        g = Measured(PropGeometryNative.FModelNone | PropGeometryNative.FVisibleKnown);
        var none = PropGeometryNative.ToGeometry(&g, Lantern(), matchable: false);
        Assert.Null(none.Model);
        Assert.True(none.ModelKnown);
        Assert.False(none.HasVisibleModel);
        Assert.DoesNotContain("model:", none.Reason);

        // known box, visible
        g = Measured(PropGeometryNative.FModel | PropGeometryNative.FVisibleKnown | PropGeometryNative.FVisible);
        g.ModelMin[0] = -1; g.ModelMin[1] = 0; g.ModelMin[2] = -2;
        g.ModelMax[0] = 1; g.ModelMax[1] = 3; g.ModelMax[2] = 2;
        var known = PropGeometryNative.ToGeometry(&g, Lantern(), matchable: false);
        Assert.Equal(new WorldAabb(new(-1, 0, -2), new(1, 3, 2)), known.Model);
        Assert.True(known.ModelKnown);
        Assert.True(known.HasVisibleModel);
    }

    [Fact]
    public void PropBounds_MatchedByFollowsTheMatchBits()
    {
        var g = Measured(PropGeometryNative.FModel | PropGeometryNative.FMatchModel);
        Assert.Equal(PropExtent.Model, PropGeometryNative.ToGeometry(&g, Lantern(), matchable: true).MatchedBy);
        Assert.Null(PropGeometryNative.ToGeometry(&g, Lantern(), matchable: false).MatchedBy);
    }

    [Fact]
    public void PropBounds_OverlapIsCompleteOnlyWithNoReason()
    {
        var empty = Array.Empty<PropGeometry>();
        var done = PropGeometryNative.ToOverlap(empty, new PropGeometryNative.OverlapResult { Size = 24, Complete = 1, Scanned = 4 });
        Assert.True(done.Complete);
        Assert.Equal("", done.Reason);
        Assert.Equal(4, done.Scanned);

        var partial = PropGeometryNative.ToOverlap(empty, new PropGeometryNative.OverlapResult
        {
            Size = 24, Complete = 0, Undecided = 3,
            Incomplete = PropGeometryNative.IModelUnknown | PropGeometryNative.IUnloaded |
                         PropGeometryNative.IUnproved | PropGeometryNative.IParts,
        });
        Assert.False(partial.Complete);
        Assert.Equal(3, partial.Undecided);
        foreach (var part in (string[])["model extents are unknown", "not loaded", "residency", "parts"])
            Assert.Contains(part, partial.Reason);

        // a native "complete" with a reason bit is not complete (never trust one half)
        var odd = PropGeometryNative.ToOverlap(empty, new PropGeometryNative.OverlapResult { Size = 24, Complete = 1, Incomplete = PropGeometryNative.IUnloaded });
        Assert.False(odd.Complete);
        // incomplete without a bit still says something
        var bare = PropGeometryNative.ToOverlap(empty, new PropGeometryNative.OverlapResult());
        Assert.False(bare.Complete);
        Assert.False(string.IsNullOrEmpty(bare.Reason));
    }
}
