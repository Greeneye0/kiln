// SPDX-License-Identifier: MIT
// The spawn points Kiln has seen, kept by entity so a far one (its area unloaded) is found again by its scene id. A pass
// drops what it proves stale: an id that is another entity now (the game hands ids out again), and an older entry of a
// scene found under another id (the altar's area loaded again). Else recall picked the first entry of the scene: the
// stale id, the position and entity of whatever had the id.
using Kiln;
using Xunit;

namespace Kiln.PlayerTests;

public sealed class RespawnPointCacheTests
{
    private static readonly WorldPosition Altar = new(100, 0, 100), Start = new(0, 0, 0);

    [Fact]
    public void The_first_lookup_in_a_new_hosted_world_never_reuses_the_previous_scan()
    {
        var now = Environment.TickCount64;
        Assert.True(Players.ScanDue(now, -1, false));
        Assert.False(Players.ScanDue(now + 1, -1, false));
        Assert.True(Players.ScanDue(now + 2, -2, false));
    }

    [Fact]
    public void Between_scans_an_unloaded_point_is_kept_but_a_changed_point_is_not_returned()
    {
        var point = new RespawnPoint(RespawnKind.Base, 77, new EntityId(5000), Altar);
        Assert.Same(point, Players.CheckedPoint(point, _ => false, _ => null));
        Assert.Null(Players.CheckedPoint(point, _ => true, _ => null));
        Assert.Null(Players.CheckedPoint(point, _ => true, _ => point with { SceneId = 88 }));
        Assert.Equal(Start, Players.CheckedPoint(point, _ => true, _ => point with { Position = Start })!.Position);
    }

    [Fact]
    public void A_pass_drops_reused_ids_and_older_entries_of_a_scene_found_again()
    {
        var known = new Dictionary<uint, (uint Scene, RespawnKind Kind, WorldPosition At)>
        {
            [5000] = (0x77, RespawnKind.Base, Altar),         // the altar before its area unloaded; 5000 is a wolf now
            [5100] = (0x88, RespawnKind.SavePoint, Altar),    // a far save point, unloaded: kept
            [5200] = (0, RespawnKind.StartLocation, Start),   // a start location, unloaded: kept
        };
        Players.MergeSpawnPoints(known, [(6000u, 0x77u, RespawnKind.Base, Altar)], id => id is 5000 or 6000);
        Assert.Equal([5100u, 5200u, 6000u], known.Keys.Order());
        var altar = Players.PickRespawn(0x77, null, [.. known.Select(kv => (kv.Value.Scene, kv.Value.Kind, new EntityId(kv.Key), kv.Value.At))])!;
        Assert.Equal(new EntityId(6000), altar.SpawnPoint);
    }

    [Fact]
    public void An_id_that_is_no_spawn_point_now_goes_even_when_its_scene_is_not_found_again()
    {
        var known = new Dictionary<uint, (uint Scene, RespawnKind Kind, WorldPosition At)> { [5000] = (0x77, RespawnKind.Base, Altar) };
        Players.MergeSpawnPoints(known, [], id => id == 5000);
        Assert.Empty(known);
    }
}
