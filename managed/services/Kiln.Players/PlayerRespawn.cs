// SPDX-License-Identifier: MIT
// Players.RespawnPointOf (since 0.2.0-dev.32.37, More Spells "Word of Recall"): where a player respawns. The player record
// holds the character's respawn point as a scene id (kiln.characters: record + CharacterId offset + 0x20, the world's
// KnownCharacter.lastRespawnPoint; docs/re/characters.md); the spawn point is the PlayerSpawnPoint entity whose StoredSceneId
// is that id. A record with no respawn point (0) respawns at the world's start location. Docs: docs/kiln/services/player-state.md.
namespace Kiln;

/// <summary>What kind of respawn point a player has (the game's <c>keen::ecs::PlayerSpawnType</c>, mapped by name). Since 0.2.0-dev.32.37.</summary>
// kiln-game-value: not a game value: stable Kiln ids; Players.SpawnTypes maps keen::ecs::PlayerSpawnType by name.
public enum RespawnKind
{
    /// <summary>The world's start location: where a new character arrives, and where a player without another respawn point returns.</summary>
    StartLocation = 0,
    /// <summary>A save point of the world (a spire or shrine the player activated).</summary>
    SavePoint = 1,
    /// <summary>A base: a Flame Altar the player respawns at.</summary>
    Base = 2,
    /// <summary>A spawn point the game marks as no respawn.</summary>
    NoRespawn = 3,
}

/// <summary>Where a player respawns (<see cref="Players.RespawnPointOf"/>). Since 0.2.0-dev.32.37.</summary>
/// <param name="Kind">The spawn point's kind, as the game marks it.</param>
/// <param name="SceneId">The respawn point's scene id as the player record holds it (0: none set, the start location).</param>
/// <param name="SpawnPoint">The spawn point entity (it has the game's <c>PlayerSpawnPoint</c>): <see cref="Teleport.ToSpawnPoint"/>
/// lands on its pads as a respawn does.</param>
/// <param name="Position">Where the spawn point stands.</param>
public sealed record RespawnPoint(RespawnKind Kind, uint SceneId, EntityId SpawnPoint, WorldPosition Position)
{
    /// <summary>True when the player has no respawn point of their own and returns to the start location.</summary>
    public bool IsDefault => SceneId == 0;

    /// <summary>The respawn point's kind in words, never null or empty: "Start location", "Save point", "Base", "No respawn".</summary>
    public string DisplayName => Kind switch
    {
        RespawnKind.StartLocation => "Start location",
        RespawnKind.SavePoint => "Save point",
        RespawnKind.Base => "Base",
        RespawnKind.NoRespawn => "No respawn",
        _ => $"Respawn point {(int)Kind}",
    };
}

public static partial class Players
{
    private static readonly object RespawnGate = new();
    private static readonly ReflectedEnum<RespawnKind> SpawnTypes = new("keen::ecs::PlayerSpawnType", sizeof(byte));
    // Spawn points seen, by entity (they do not move): a respawn point far away is found again by its scene id after its
    // entity was unloaded. A start location may carry no StoredSceneId (scene 0).
    private static Dictionary<uint, (uint Scene, RespawnKind Kind, WorldPosition At)> SpawnPoints = new();
    private static long? _spawnPointsScanned;
    private static long _spawnWorld;

    /// <summary>Where <paramref name="player"/> respawns (since 0.2.0-dev.32.37): the respawn point the game keeps for the
    /// character (a Flame Altar of a base, a save point), or the world's start location when the character has none (the
    /// nearest one to the player when the world has several). For a "recall" teleport:
    /// <c>Teleport.ToSpawnPoint(player, point.SpawnPoint)</c> lands on the spawn point's pads as a respawn does. Server, tick
    /// thread. One pass over the world's spawn points every few seconds at most; points seen once are remembered by scene
    /// id.</summary>
    /// <param name="player">The player.</param>
    /// <returns>The respawn point; null when it is not known: no player in game with that entity, the record was not read (an
    /// older kiln.characters, or a build without the record offset), or the spawn point is not in the server world now and was
    /// never seen.</returns>
    /// <exception cref="KilnUnavailableException"><c>kiln.players</c> or kiln.world is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PlayersCaps.Service)]
    public static RespawnPoint? RespawnPointOf(EntityId player)
    {
        Services.RequireTickThread("Players.RespawnPointOf");
        if (player.IsNone || Find(player) is not { InGame: true } p) return null;
        if (PlayerCharacters.RespawnSceneOf(p) is not { } scene) return null;
        ScanSpawnPoints(force: false);
        var near = World.Position(player);
        RespawnPoint? FindPoint() => CheckedPoint(PickRespawn(scene, near, SnapshotSpawnPoints()), World.Exists, ReadPoint);
        var found = FindPoint();
        if (found is null && scene != 0)
        {
            ScanSpawnPoints(force: true);  // a point that came into the world since the last pass
            found = FindPoint();
        }
        return found;
    }

    // Capture and creation sometimes run without a live player. Profile files refer to a point
    // by kind and position, never by the numeric StoredSceneId that is local to a world.
    internal static IReadOnlyList<RespawnPoint> ServerCharacterSpawns()
    {
        Services.RequireTickThread("ServerCharacterSpawns");
        var result = new List<RespawnPoint>();
        foreach (var e in World.Find("PlayerSpawnPoint"))
        {
            if (!World.TryRead<byte>(e, "PlayerSpawnPoint", out var target) || World.Position(e) is not { } at ||
                !SpawnTypes.TryFrom(target, out var kind, out _) || kind is not (RespawnKind.SavePoint or RespawnKind.Base) ||
                !World.TryRead<uint>(e, "StoredSceneId", out var scene) || scene == 0) continue;
            result.Add(new RespawnPoint(kind, scene, e, at));
        }
        return result;
    }

    // A scene can be far away, but an id already in use again must still be that very point.
    internal static RespawnPoint? CheckedPoint(RespawnPoint? point, Func<EntityId, bool> exists, Func<EntityId, RespawnPoint?> read)
    {
        if (point == null || !exists(point.SpawnPoint)) return point;
        var live = read(point.SpawnPoint);
        return live != null && live.Kind == point.Kind && (point.SceneId == 0 || point.SceneId == live.SceneId)
            ? point with { Position = live.Position } : null;
    }

    private static RespawnPoint? ReadPoint(EntityId e)
    {
        if (!World.TryRead<byte>(e, "PlayerSpawnPoint", out var target) || World.Position(e) is not { } at ||
            !SpawnTypes.TryFrom(target, out var kind, out _)) return null;
        var scene = World.TryRead<uint>(e, "StoredSceneId", out var id) ? id : 0;
        return new RespawnPoint(kind, scene, e, at);
    }

    private static List<(uint Scene, RespawnKind Kind, EntityId Entity, WorldPosition At)> SnapshotSpawnPoints()
    {
        lock (RespawnGate) return SpawnPoints.Select(kv => (kv.Value.Scene, kv.Value.Kind, new EntityId(kv.Key), kv.Value.At)).ToList();
    }

    // A pass every 5 s at most; a forced one (a scene id not seen yet) once a second at most, so an id that names no spawn
    // point in the world (a far altar, or a record offset a game update moved) does not cost a full pass every call.
    internal static bool ScanDue(long now, long session, bool force)
    {
        lock (RespawnGate)
        {
            if (_spawnWorld != session)
            {
                SpawnPoints.Clear();
                _spawnWorld = session;
            }
            else if (_spawnPointsScanned is { } last && now - last < (force ? 1000 : 5000)) return false;
            _spawnPointsScanned = now;
            return true;
        }
    }

    private static void ScanSpawnPoints(bool force)
    {
        if (!ScanDue(Environment.TickCount64, Lifecycle.ServerSession, force)) return;
        var found = new List<(uint Id, uint Scene, RespawnKind Kind, WorldPosition At)>();
        foreach (var e in World.Find("PlayerSpawnPoint"))
            if (ReadPoint(e) is { } p) found.Add((e.Value, p.SceneId, p.Kind, p.Position));
        // Only the tick thread writes the cache. Keep calls into the game outside the gate.
        Dictionary<uint, (uint Scene, RespawnKind Kind, WorldPosition At)> updated;
        lock (RespawnGate) updated = new(SpawnPoints);
        MergeSpawnPoints(updated, found, id => World.Exists(new EntityId(id)));
        lock (RespawnGate) SpawnPoints = updated;
    }

    /// <summary>A pass's spawn points into the known ones. Kept: the ones not found whose entity is gone (an unloaded area:
    /// found again by scene id). Dropped: an id that exists but is no spawn point now (another entity has it), and an
    /// older entry of a scene found under another id. Pure.</summary>
    internal static void MergeSpawnPoints(Dictionary<uint, (uint Scene, RespawnKind Kind, WorldPosition At)> known,
        IReadOnlyList<(uint Id, uint Scene, RespawnKind Kind, WorldPosition At)> found, Func<uint, bool> exists)
    {
        var seen = new HashSet<uint>();
        var scenes = new Dictionary<uint, uint>();
        foreach (var f in found)
        {
            seen.Add(f.Id);
            if (f.Scene != 0) scenes[f.Scene] = f.Id;
            known[f.Id] = (f.Scene, f.Kind, f.At);
        }
        foreach (var (id, point) in known.ToArray())
            if (scenes.TryGetValue(point.Scene, out var current) && current != id || !seen.Contains(id) && exists(id))
                known.Remove(id);
    }

    /// <summary>The respawn point for a scene id among the spawn points known: the one with that id, or for 0 the start
    /// location nearest to <paramref name="near"/>. Pure.</summary>
    internal static RespawnPoint? PickRespawn(uint scene, WorldPosition? near, IReadOnlyList<(uint Scene, RespawnKind Kind, EntityId Entity, WorldPosition At)> points)
    {
        if (scene != 0)
            return points.FirstOrDefault(s => s.Scene == scene) is { Entity.IsNone: false } hit
                ? new RespawnPoint(hit.Kind, scene, hit.Entity, hit.At) : null;
        var starts = points.Where(s => s.Kind == RespawnKind.StartLocation).ToList();
        if (starts.Count == 0) return null;
        var best = near is { } n ? starts.MinBy(s => AimMath.Distance(s.At, n)) : starts.MinBy(s => s.Scene);
        return new RespawnPoint(RespawnKind.StartLocation, 0, best.Entity, best.At);
    }
}
