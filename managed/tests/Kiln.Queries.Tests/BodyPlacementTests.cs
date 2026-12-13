// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace QueriesTests;

public sealed class BodyPlacementTests
{
    public sealed class PlacementMod : Mod { }

    [Fact]
    public unsafe void Placement_slots_follow_the_shipped_queries_prefix()
    {
        Assert.Equal(176, (int)Marshal.OffsetOf<QueriesNative.PlacementTail>(nameof(QueriesNative.PlacementTail.PlacementOriginsBy)));
        Assert.Equal(184, (int)Marshal.OffsetOf<QueriesNative.VolumeTail>(nameof(QueriesNative.VolumeTail.Check)));
        Assert.Equal(192, sizeof(QueriesNative.VolumeTail));
    }

    private static readonly BodyPlacementRequest Spot = new(new WorldPosition(100, 10.05, 200), 0.55, 0.65, 1.8)
    {
        RequiredCoverage = BodyPlacementCoverage.Sampled,
    };

    private static FakeVoxelAnswer Floor(FakeVoxelRay ray) => ray.To.Y < ray.From.Y
        ? FakeVoxelAnswer.Hit(new WorldPosition(ray.From.X, 10, ray.From.Z))
        : FakeVoxelAnswer.Clear;

    private static KilnHarness Started()
    {
        var kiln = new KilnHarness();
        kiln.Queries.Voxels = Floor;
        kiln.Step(2);
        return kiln;
    }

    [Fact]
    public void Volume_box_encloses_feet_below_a_rounded_cell_boundary()
    {
        var feet = Math.BitDecrement(1024.0);
        var request = Spot with { Origin = Spot.Origin with { Y = feet }, Height = 2 };
        var shape = Queries.BodyPlacementBox(request);
        Assert.Equal(1025, shape.Center.Y);
        Assert.True(shape.Center.Y - shape.HalfExtents.Y <= feet);
        Assert.True(shape.Center.Y + shape.HalfExtents.Y >= feet + request.Height);
    }

    [Fact]
    public void Sampled_origin_scan_includes_an_entity_at_the_feet_when_the_centre_rounds_up()
    {
        using var kiln = Started();
        var request = Spot with { Origin = Spot.Origin with { Y = 10.25 }, Height = 1.8 };
        kiln.Entities.Create(request.Origin);
        var result = kiln.Run(() => Queries.CheckBodyPlacement(request));
        Assert.Equal(BodyPlacementStatus.Blocked, result.Status);
        Assert.Equal("EntityOriginInBody", result.Reason);
    }

    [Fact]
    public void Overhanging_prop_outside_the_origin_box_cannot_supply_full_clearance()
    {
        using var kiln = Started();
        // The prop's model reaches from its remote origin into the body box. The fake only reports origins.
        var prop = kiln.Entities.Create(new WorldPosition(102, 11, 200));
        var propReaches = new WorldPosition(100.4, 11, 200);
        Assert.True(Math.Abs(propReaches.X - Spot.Origin.X) < Spot.HalfWidth);
        var partial = kiln.Run(() => Queries.CheckBodyPlacement(Spot));
        Assert.Equal(BodyPlacementStatus.Candidate, partial.Status);
        Assert.NotNull(partial.Candidate);
        Assert.Equal(BodyPlacementCoverage.Sampled, partial.Coverage);

        var contention = kiln.Run(() => Queries.CheckBodyPlacement(Spot));
        Assert.Equal(BodyPlacementStatus.PendingBudget, contention.Status);
        Assert.Equal("BudgetExceeded", contention.Reason);
        kiln.Step();
        var strict = kiln.Run(() => Queries.CheckBodyPlacement(Spot with { RequiredCoverage = BodyPlacementCoverage.FullClearance }));
        Assert.Equal(BodyPlacementStatus.Unresolved, strict.Status);
        Assert.Equal("InsufficientCoverage", strict.Reason);
        Assert.Null(strict.Candidate);
        Assert.Equal(BodyPlacementCoverage.Sampled, strict.Coverage);
        Assert.DoesNotContain(prop, kiln.Run(() => Queries.EntitiesInBox(Spot.Origin, new WorldPosition(Spot.HalfWidth, Spot.Height, Spot.HalfDepth))).Entities);
    }

    [Fact]
    public void An_unreadable_transform_cannot_yield_a_clear_body_box()
    {
        using var kiln = Started();
        var broken = kiln.Entities.Create();
        kiln.Entities.SetBytes(broken, "CurrentTransform", new byte[1]);
        var result = kiln.Run(() => Queries.CheckBodyPlacement(Spot));
        Assert.Equal(BodyPlacementStatus.Unresolved, result.Status);
        Assert.Equal("OriginUnreadable", result.Reason);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void A_sampled_scan_can_read_a_world_larger_than_the_fallback_transform_buffer()
    {
        using var kiln = Started();
        kiln.Run(() =>
        {
            for (int i = 0; i < 4097; ++i) kiln.Entities.Create();
        });
        kiln.Entities.Create(new WorldPosition(100, 11, 200));
        var result = kiln.Run(() => Queries.CheckBodyPlacement(Spot));
        Assert.Equal(BodyPlacementStatus.Blocked, result.Status);
        Assert.Equal("EntityOriginInBody", result.Reason);
    }

    [Fact]
    public void A_low_roof_over_a_corner_blocks_a_clear_centre()
    {
        using var kiln = Started();
        kiln.Queries.Voxels = ray => ray.From.X > Spot.Origin.X && ray.From.Z > Spot.Origin.Z && ray.To.Y > ray.From.Y
            ? FakeVoxelAnswer.Hit(new WorldPosition(ray.From.X, 10.8, ray.From.Z))
            : Floor(ray);
        var result = kiln.Run(() => Queries.CheckBodyPlacement(Spot));
        Assert.Equal(BodyPlacementStatus.Blocked, result.Status);
        Assert.Equal("VoxelObstruction", result.Reason);
        Assert.Null(result.Candidate);
        Assert.InRange(kiln.Queries.Rays.Count, 1, Queries.MaxBodyPlacementRays);
    }

    [Fact]
    public void An_earlier_candidate_does_not_clear_an_obstruction_that_moved_afterward()
    {
        using var kiln = Started();
        var entity = kiln.Entities.Create(new WorldPosition(103, 11, 200));
        var candidate = Assert.IsType<BodyPlacementCandidate>(kiln.Run(() => Queries.CheckBodyPlacement(Spot)).Candidate);
        kiln.Step();
        kiln.Entities.SetPosition(entity, new WorldPosition(100.4, 11, 200));

        var result = kiln.Run(() => Queries.RevalidateBodyPlacement(candidate, Spot));
        Assert.Equal(BodyPlacementStatus.Blocked, result.Status);
        Assert.Equal("EntityOriginInBody", result.Reason);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void Unloaded_and_shared_budget_have_distinct_answers_and_no_partial_candidate()
    {
        using var kiln = Started();
        kiln.Queries.Voxels = ray => ray.From.X > Spot.Origin.X
            ? FakeVoxelAnswer.Refused("NotLoaded")
            : Floor(ray);
        var unloaded = kiln.Run(() => Queries.CheckBodyPlacement(Spot));
        Assert.Equal(BodyPlacementStatus.Unresolved, unloaded.Status);
        Assert.Equal("NotLoaded", unloaded.Reason);
        Assert.Null(unloaded.Candidate);

        kiln.Step();
        kiln.Queries.Voxels = Floor;
        kiln.Queries.MaxRaysPerStep = Queries.MaxBodyPlacementRays;
        Assert.True(kiln.Run(() => Queries.GroundBelow(Spot.Origin, 0.25)).Ok);
        var pending = kiln.Run(() => Queries.CheckBodyPlacement(Spot));
        Assert.Equal(BodyPlacementStatus.PendingBudget, pending.Status);
        Assert.Equal("BudgetExceeded", pending.Reason);
        Assert.Null(pending.Candidate);

        kiln.Step();
        Assert.Equal(BodyPlacementStatus.Candidate, kiln.Run(() => Queries.CheckBodyPlacement(Spot)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unqualified_lifetime_blocks_exclusions_without_spending_the_ordinary_query_budget(bool asBody)
    {
        using var kiln = Started();
        var mod = kiln.Load<PlacementMod>(new ModManifest("held-placement-test"));
        var body = kiln.Entities.Create(Spot.Origin);
        var opened = kiln.As(mod, () => WorldConcurrent.Open(body));
        Assert.True(opened.IsOk);
        var request = asBody ? Spot with { Body = opened.Value } : Spot with { Exclusions = new[] { opened.Value } };
        var held = kiln.As(mod, () => Queries.CheckBodyPlacement(request));
        Assert.Equal(BodyPlacementStatus.Unresolved, held.Status);
        Assert.Equal("EntityLifetimeUnverified", held.Reason);
        Assert.Equal(BodyPlacementCoverage.None, held.Coverage);
        Assert.Empty(kiln.Queries.Rays);
        var ordinary = kiln.As(mod, () => Queries.CheckBodyPlacement(Spot));
        Assert.Equal(BodyPlacementStatus.Blocked, ordinary.Status);
        Assert.Equal("EntityOriginInBody", ordinary.Reason);
    }

    [Fact]
    public void Body_and_exclusions_are_current_generations()
    {
        using var kiln = new KilnHarness();
        kiln.Capabilities.Override("queries.placement_exclusions", true); // test-only authoritative generations
        var mod = kiln.Load<PlacementMod>(new ModManifest("body-placement-test"));
        kiln.Queries.Voxels = Floor;
        kiln.Step(2);
        var body = kiln.Entities.Create(Spot.Origin);
        var rider = kiln.Players.Join("Rider", 76561198000000701, position: Spot.Origin);
        kiln.Step();
        var request = kiln.As(mod, () =>
        {
            var bodyRef = WorldConcurrent.Open(body);
            var riderRef = WorldConcurrent.Open(rider.Entity);
            Assert.True(bodyRef.IsOk);
            Assert.True(riderRef.IsOk);
            return Spot with { Body = bodyRef.Value, Exclusions = new[] { riderRef.Value } };
        });
        var candidate = Assert.IsType<BodyPlacementCandidate>(kiln.As(mod, () => Queries.CheckBodyPlacement(request)).Candidate);
        Assert.Equal(request.Body, candidate.Body);
        rider.Leave();
        kiln.Step();
        var replacement = kiln.Players.Join("Replacement", 76561198000000702, position: Spot.Origin);
        kiln.Step();
        Assert.Equal(rider.Entity, replacement.Entity);
        var invalid = kiln.As(mod, () => Queries.RevalidateBodyPlacement(candidate, request));
        Assert.Equal(BodyPlacementStatus.Unresolved, invalid.Status);
        Assert.Equal("ExclusionIdentityUnavailable", invalid.Reason);

        var noExclusion = kiln.As(mod, () => Queries.RevalidateBodyPlacement(candidate, request with { Exclusions = default }));
        Assert.Equal(BodyPlacementStatus.Blocked, noExclusion.Status);
        kiln.Entities.Destroy(body);
        var staleBody = kiln.As(mod, () => Queries.RevalidateBodyPlacement(candidate, request));
        Assert.Equal(BodyPlacementStatus.Unresolved, staleBody.Status);
        Assert.Equal("BodyIdentityUnavailable", staleBody.Reason);
    }

    [Fact]
    public void A_body_that_disappears_during_sampling_cannot_still_be_excluded()
    {
        using var kiln = new KilnHarness();
        kiln.Capabilities.Override("queries.placement_exclusions", true); // test-only authoritative generations
        var mod = kiln.Load<PlacementMod>(new ModManifest("body-placement-test"));
        kiln.Step(2);
        var body = kiln.Entities.Create(Spot.Origin);
        var bodyRef = kiln.As(mod, () => WorldConcurrent.Open(body));
        Assert.True(bodyRef.IsOk);
        var request = Spot with { Body = bodyRef.Value };
        var removed = false;
        kiln.Queries.Voxels = ray =>
        {
            if (!removed)
            {
                removed = true;
                kiln.Entities.Destroy(body);
            }
            return Floor(ray);
        };

        var result = kiln.As(mod, () => Queries.CheckBodyPlacement(request));
        Assert.True(removed);
        Assert.Equal(BodyPlacementStatus.Unresolved, result.Status);
        Assert.Equal("BodyIdentityUnavailable", result.Reason);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void A_changed_destination_and_realm_are_checked_from_scratch()
    {
        using var kiln = Started();
        var candidate = Assert.IsType<BodyPlacementCandidate>(kiln.Run(() => Queries.CheckBodyPlacement(Spot)).Candidate);
        kiln.Step();
        var changed = Spot with
        {
            Origin = Spot.Origin with { X = 300 },
            Height = 3,
            Realm = 2,
        };
        var switched = kiln.Run(() => Queries.RevalidateBodyPlacement(candidate, changed));
        Assert.Equal(BodyPlacementStatus.Unresolved, switched.Status);
        Assert.Equal("EntityRealmUnavailable", switched.Reason);
        Assert.All(kiln.Queries.Rays.Skip(Queries.MaxBodyPlacementRays), ray => Assert.Equal(2, ray.Realm));
        Assert.Contains(kiln.Queries.Rays, ray => ray.Realm == 2 && ray.From == changed.Origin && ray.To.Y == changed.Origin.Y + 3);
    }

    [Fact]
    public void A_candidate_from_another_world_and_calls_off_tick_are_refused()
    {
        BodyPlacementCandidate candidate;
        using (var oldWorld = Started())
            candidate = Assert.IsType<BodyPlacementCandidate>(oldWorld.Run(() => Queries.CheckBodyPlacement(Spot)).Candidate);

        using var kiln = Started();
        Assert.Throws<InvalidOperationException>(() => Queries.CheckBodyPlacement(Spot));
        var result = kiln.Run(() => Queries.RevalidateBodyPlacement(candidate, Spot));
        Assert.Equal(BodyPlacementStatus.Unresolved, result.Status);
        Assert.Equal("WorldChanged", result.Reason);
        Assert.Empty(kiln.Queries.Rays);
    }
}
