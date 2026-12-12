// SPDX-License-Identifier: MIT
using System.Numerics;
using Xunit;

namespace Kiln.AbilitiesTests;

// A server Pre with a fake view, body and floor. The ordinary answer and the ground zone share only the voxel work.
[Collection("aim cache")]
public sealed class ZoneGroundTests : IDisposable
{
    private static readonly Player Caster = new()
    {
        Entity = new EntityId(2), Handle = 65, JoinedStep = 4, AccountId = 7, State = PlayerState.InGame,
    };
    private static readonly PlayerAim View = new(new WorldPosition(0, 1.5, -2), Vector3.UnitZ, Quaternion.Identity, 2, 1, default);
    private static readonly VoxelRayResult Miss = new(true, null, null), Unloaded = new(false, "NotLoaded", null);
    private static VoxelRayResult Hit(WorldPosition p, double distance) => new(true, null, new VoxelRayHit(p, distance, 0, 0));
    private readonly Dictionary<uint, AimEntry> _entries = [];
    private readonly List<WorldPosition> _rays = [];
    private AimEntry Entry => _entries[Caster.Entity.Value];
    private readonly bool _auto = AimCache.AutoStart;

    public ZoneGroundTests()
    {
        AimCache.AutoStart = false;
        AimCache.Reset();
    }

    public void Dispose()
    {
        AimCache.Reset();
        AimCache.AutoStart = _auto;
    }

    private int Sample(float[] ranges, VoxelRayResult view, Func<WorldPosition, VoxelRayResult> below,
        WorldPosition? ring = null, bool body = false, bool zone = true, bool camera = true)
    {
        _rays.Clear();
        foreach (var range in ranges) AimCache.Want(range, ground: zone);
        var queries = new AimQueries(
            (_, end) => { _rays.Add(end); return view; },
            from => { _rays.Add(from); return below(from); },
            (_, _, _, _) => body ? new AimEntityHit(new EntityId(4), 3, new(0, 1.5, 3), new(0, 0, 3), AimEntities.DefaultBody) : null);
        var count = AimCache.Sample(Caster, ranges, 1000, 8, _entries, queries, zone, camera ? View : null,
            new WorldPosition(0, 0, 0), ring != null, ring);
        Assert.Equal(_rays.Count, count);
        return count;
    }

    [Fact]
    public void Checked_ring_beats_surface_and_body_only_for_the_ground_zone()
    {
        var ring = new WorldPosition(0.25, 6, 16);
        var surface = Hit(new WorldPosition(0, 1.5, 12), 12);
        Assert.Equal(2, Sample([20, 40], surface, p => Hit(p with { Y = 1 }, p.Y - 1), ring, body: true));
        Assert.Equal(ring with { Y = 6.25 }, _rays[1]);
        Assert.Equal(ring with { Y = 1 }, Entry.Zone!.Floors[20].Floor);
        Assert.Equal(Entry.Zone.Floors[20], Entry.Zone.Floors[40]);
        Assert.Equal(new WorldPosition(0, 0, 3), AimCache.Answer(Entry, 20, 1000)!.Value.Point);
        // The selected ring has no floor. Never retry the surface or creature behind or before it.
        Assert.Equal(2, Sample([20], surface, _ => Miss, ring, body: true));
        Assert.Empty(Entry.Zone!.Floors);
    }

    [Fact]
    public void Without_a_usable_ring_the_surface_or_exact_view_endpoint_ignores_the_body()
    {
        var surface = Hit(new WorldPosition(0, 1.5, 12), 12);
        Assert.Equal(3, Sample([10.1f, 15], surface, p => Hit(p with { Y = 0 }, p.Y), new(0, 0, 40), body: true));
        Assert.Equal(new WorldPosition(0, 0, 10.1f), Entry.Zone!.Floors[10.1f].Floor);
        Assert.Equal(new WorldPosition(0, 0, 12), Entry.Zone.Floors[15].Floor);
        Assert.Equal([10.1f, 15f], AimCache.RangesFor(2));
        Assert.Equal(new WorldPosition(0, 0, 3), AimCache.Answer(Entry, 15, 1000)!.Value.Point);
        Assert.Equal(2, Sample([15], surface, p => Hit(p with { Y = 0 }, p.Y), body: true));
        Assert.Equal(new WorldPosition(0, 0, 12), Entry.Zone!.Floors[15].Floor);
        Assert.Equal(new WorldPosition(0, 1.5, 3), AimCache.Answer(Entry, 15, 1000)!.Value.Point);
    }

    [Fact]
    public void Empty_unloaded_invalid_out_of_range_or_missing_refresh_cannot_leave_a_floor()
    {
        var surface = Hit(new WorldPosition(0, 1.5, 7), 7);
        var floor = Hit(new WorldPosition(0, 0, 7), 1.75);
        foreach (var invalid in new[] { Miss, Unloaded, Hit(new(0, double.NaN, 7), 1), Hit(new(0, -20, 7), 21.75),
            Hit(new(2, 1, 7), 1), Hit(new(0, 2, 7), 0) })
        {
            Sample([10], surface, _ => floor);
            Assert.Single(Entry.Zone!.Floors);
            Sample([10], surface, _ => invalid);
            Assert.Empty(Entry.Zone!.Floors);
        }
        Sample([10], Hit(new(0, 18, 7), 7), _ => floor);
        Assert.Empty(Entry.Zone!.Floors); // aim too far, even if the projected point is near
        Sample([10], Miss, _ => Miss);
        Assert.Empty(Entry.Zone!.Floors);
        Sample([10], surface, _ => floor);
        Sample([10], Unloaded, _ => floor);
        Assert.Null(Entry.Zone);
        Sample([10], surface, _ => floor);
        Sample([10], surface, _ => floor, camera: false);
        Assert.Null(Entry.Zone);
    }

    [Theory]
    [InlineData("ring")]
    [InlineData("surface")]
    [InlineData("endpoint")]
    public void A_downward_ray_starting_inside_a_voxel_is_not_a_floor(string source)
    {
        var view = source == "endpoint" ? Miss : Hit(new(0, 1.5, 8), 8);
        WorldPosition? ring = source == "ring" ? new(0, 2, 9) : null;
        Sample([10], view, p => Hit(p, 0), ring);
        Assert.Empty(Entry.Zone!.Floors);
        Assert.NotNull(AimCache.Answer(Entry, 10, 1000));
        // A float origin can round down in Y, making its return position look slightly below the original double.
        Sample([10], view, p => Hit(p with { Y = p.Y - 0.000001 }, 0), ring);
        Assert.Empty(Entry.Zone!.Floors);
    }

    [Fact]
    public void An_occupied_view_origin_only_allows_an_independently_checked_ring()
    {
        var view = Hit(new(0, 1.5, 0), 0);
        VoxelRayResult Below(WorldPosition p) => Hit(p with { Y = 0 }, p.Y);
        Sample([10], view, Below);
        Assert.Empty(Entry.Zone!.Floors);
        Assert.NotNull(AimCache.Answer(Entry, 10, 1000));
        Sample([10], view, Below, new(0, 0, 8));
        Assert.Single(Entry.Zone!.Floors);
    }

    [Fact]
    public void Budget_shares_endpoints_and_projects_each_ring_or_surface_only_once()
    {
        float[] ranges = [10, 20, 30, 40, 50, 60];
        VoxelRayResult Floor(WorldPosition p) => Hit(p with { Y = 1 }, p.Y - 1);
        Assert.Equal(7, Sample(ranges, Miss, Floor));
        Assert.Equal(6, Entry.Zone!.Floors.Count);
        Assert.Equal(8, Sample(ranges, Miss, Floor, new(0, 6, 40)));
        // Four ordinary endpoints, the surface at 49, one ring and one view.
        Assert.Equal(7, Sample(ranges, Hit(new(0, 1.5, 49), 49), Floor, new(0, 6, 60)));
        Assert.Equal(2, Sample(ranges, Hit(new(0, 1.5, 5), 5), _ => throw new InvalidOperationException()));
        Assert.Empty(Entry.Zone!.Floors);
        Assert.Equal(2, AimCache.HotRoom(AimCache.RaysPerStep, 0, zones: true));
        Assert.Equal(1, AimCache.HotRoom(AimCache.RaysPerStep, 1, zones: true));
        Assert.Equal(1, Sample(ranges, Hit(new(0, 1.5, 5), 5), Floor, new(0, 6, 40), zone: false));
        Assert.Null(Entry.Zone);
    }

    [Theory]
    [InlineData(1.5, 11, 0, 1)] // the aim is exactly at the limit after moving, the floor is too far
    [InlineData(6, 10, 1.5, 1.8)] // only the original ring is out of range
    public void A_waiting_player_can_move_out_of_reach_of_the_aim_or_floor_before_the_drift_limit(
        double ringY, double z, double floorY, double back)
    {
        Sample([10, 20], Miss, p => Hit(p with { Y = floorY }, p.Y - floorY), new(0, ringY, z), body: true);
        byte Placed(AimEntry? entry, float range) =>
            ZoneGround.Fill(entry, Caster.Entity, Lifecycle.ServerSession, range, 1020, new byte[56], new byte[12]);
        Assert.Equal(1, Placed(Entry, 10));
        var kept = AimCache.Retain(Entry, new(0, 0, -back), true);
        Assert.Equal(0, Placed(kept, 10));
        Assert.Equal(1, Placed(kept, 20));
        Assert.Equal(new WorldPosition(0, 0, 3), AimCache.Answer(kept, 10, 1020)!.Value.Point);
        Assert.Equal(1, Placed(Entry, 10)); // no mutation of a published sample
        Assert.Equal(0, Placed(AimCache.Retain(Entry, null, true), 20));
        Assert.Null(AimCache.Retain(Entry, new(0, 0, -9), true));
    }

    [Fact]
    public void A_Pre_with_no_server_snapshot_cannot_bring_back_an_earlier_floor_on_a_later_turn()
    {
        Sample([10], Miss, p => Hit(p with { Y = 1 }, p.Y - 1));
        Assert.Single(Entry.Zone!.Floors);
        var kept = AimCache.Retain(Entry, new(0, 0, 0), previousPreComplete: false);
        Assert.Null(kept!.Zone);
        Assert.NotNull(AimCache.Answer(kept, 10, 1020));
    }

    [Fact]
    public void Exact_range_world_join_and_age_gate_writes()
    {
        Sample([20], Miss, p => Hit(p with { Y = 1 }, 0.5));
        var zone = Entry.Zone!;
        Assert.True(zone.Current(Caster, zone.Session));
        Assert.False(zone.Current(Caster with { AccountId = 9 }, zone.Session));
        Assert.False(zone.Current(Caster with { JoinedStep = 8 }, zone.Session));
        Assert.False(zone.Current(Caster with { Handle = 129 }, zone.Session));
        Assert.False(zone.Current(Caster with { State = PlayerState.Leaving }, zone.Session));
        Assert.False(zone.Current(Caster, zone.Session + 1));
        var point = new byte[56];
        var pos = new byte[12];
        Assert.Equal(0, ZoneGround.Fill(Entry, Caster.Entity, zone.Session, 19.9f, 1000, point, pos));
        Assert.Equal(0, ZoneGround.Fill(Entry, Caster.Entity, zone.Session, 20, 1001 + AimCache.MaxAgeMs, point, pos));
        Assert.Equal(0, ZoneGround.Fill(Entry, Caster.Entity, zone.Session + 1, 20, 1000, point, pos));
        Assert.Equal(0, ZoneGround.Fill(Entry, new EntityId(8), zone.Session, 20, 1000, point, pos));
        Assert.Equal(0, ZoneGround.Fill(Entry, Caster.Entity, zone.Session, 20, 1000, point, []));
        Assert.Equal(new byte[56], point);
        Assert.Equal(new byte[12], pos);
        Assert.Equal(1, ZoneGround.Fill(Entry, Caster.Entity, zone.Session, 20, 1000, point, pos));
        Assert.Equal(20f, BitConverter.ToSingle(pos, 8));
        Assert.Equal(20L << 32, BitConverter.ToInt64(point, 16));
    }
}
