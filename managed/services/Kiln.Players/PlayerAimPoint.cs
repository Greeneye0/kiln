// SPDX-License-Identifier: MIT
// Players.AimPoint (since 0.2.0-dev.32.37, More Spells K3): the point a player aims at, from the camera their client sends
// every step (PlayerStates.AimOf) and kiln.queries' voxel rays. Docs: docs/kiln/services/player-state.md, "Aim point".
using System.Numerics;

namespace Kiln;

/// <summary>What <see cref="Players.AimPoint"/> or <see cref="Players.GroundAimPoint"/> found along a player's view.</summary>
public enum AimTargetKind
{
    /// <summary>The view ray met a voxel surface (terrain or a building) within the range: the point is on it.</summary>
    Surface = 0,
    /// <summary>The view ray met nothing within the range: the point is the ground (the first voxel surface) below the
    /// ray's end.</summary>
    Ground = 1,
    /// <summary>The view ray met nothing within the range and there is no ground within 100 m below its end: the point is
    /// the ray's end, in the air.</summary>
    Air = 2,
    /// <summary>The ground ring the player's game shows for the spell in hand (a spell with <c>cast.aim</c> ground): the
    /// point the player's game marks, as the server judged it. Since 0.2.0-dev.32.37. On a creature,
    /// <see cref="Players.AimPoint"/> can name it in <see cref="AimTarget.Entity"/>.
    /// <see cref="Players.GroundAimPoint"/> keeps the ring without selecting the creature.</summary>
    Reticle = 3,
    /// <summary>The view ray met a creature or another player before any surface (or the ground ring lay behind them): the
    /// point is where it met their body, or where they stand while the player holds a ground-aimed spell
    /// (<see cref="AimTarget.Entity"/>, <see cref="AimTarget.EntityHit"/>, <see cref="AimTarget.EntityFeet"/>). Since
    /// 0.2.0-dev.32.37 (before, the aim went through creatures to the ground behind them).</summary>
    Entity = 4,
}

/// <summary>The point a player aims at for combat (<see cref="Players.AimPoint"/>) or placement
/// (<see cref="Players.GroundAimPoint"/>). Since 0.2.0-dev.32.37.</summary>
/// <param name="Position">The point, in world metres.</param>
/// <param name="Kind">The aim is on a surface, the ground, a ground ring or an entity, or ends in the air.</param>
/// <param name="Distance">Metres from the player's chest (1.5 m above where the player stands) to <paramref name="Position"/>.</param>
/// <param name="Aim">The camera the point was found from (<see cref="PlayerStates.AimOf"/>).</param>
/// <param name="From">The player's chest: where the ray was measured from.</param>
public sealed record AimTarget(WorldPosition Position, AimTargetKind Kind, double Distance, PlayerAim Aim, WorldPosition From)
{
    /// <summary>True when the point is on something: a surface the ray met, the ground below its end, the ground ring or a
    /// creature (<see cref="AimTargetKind.Air"/> is not).</summary>
    public bool OnGround => Kind != AimTargetKind.Air;

    /// <summary>The creature or other player selected by <see cref="Players.AimPoint"/> for a body hit or a ring
    /// on that body. <see cref="EntityId.None"/> when no one was selected, including every
    /// <see cref="Players.GroundAimPoint"/> result. Since 0.2.0-dev.32.37.</summary>
    public EntityId Entity { get; init; }

    /// <summary>Where the view ray met <see cref="Entity"/>'s body (its hit shape, about); null without one. Since 0.2.0-dev.32.37.</summary>
    public WorldPosition? EntityHit { get; init; }

    /// <summary>Where <see cref="Entity"/> stands (its origin: its feet, or for a flying creature its body); null without one.
    /// Since 0.2.0-dev.32.37.</summary>
    public WorldPosition? EntityFeet { get; init; }

    /// <summary>The point in words, never null or empty: what it is and how far, e.g. "Surface, 12.1 m away".</summary>
    public string DisplayName => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Kind switch
    {
        AimTargetKind.Surface => "Surface",
        AimTargetKind.Ground => "Ground",
        AimTargetKind.Air => "Air",
        AimTargetKind.Reticle => "Ground ring",
        AimTargetKind.Entity => "Creature",
        _ => "Aim point",
    }}, {Distance:0.0} m away");

    /// <summary>The heading from the player to the point, in degrees about +Y (0 = +Z, 90 = +X, 0..360), counted as
    /// <c>EntityTransform.YawDegrees</c> counts an entity's; the camera's heading when the point is straight above or below.</summary>
    public float YawDegrees
    {
        get
        {
            double dx = Position.X - From.X, dz = Position.Z - From.Z;
            if (dx * dx + dz * dz < 1e-6) return Aim.YawDegrees;
            var yaw = (float)(Math.Atan2(dx, dz) * 180 / Math.PI);
            return yaw < 0 ? yaw + 360f : yaw;
        }
    }
}

public static partial class Players
{
    /// <summary>The default reach of <see cref="AimPoint"/> and <see cref="GroundAimPoint"/>, in metres.</summary>
    public const double DefaultAimRange = 50;

    /// <summary>The longest reach accepted by <see cref="AimPoint"/> and <see cref="GroundAimPoint"/>, in metres.</summary>
    public const double MaxAimRange = 200;

    /// <summary>Height of the chest above where a player stands: where <see cref="AimPoint"/> measures from.</summary>
    internal const double ChestHeight = 1.5;

    /// <summary>Where <paramref name="player"/> aims, including the ground ring and creatures or other players in the way.
    /// The camera's view ray finds the first voxel surface (terrain or a building) within <paramref name="maxRange"/> metres;
    /// when the ray meets nothing, the ground below the ray's end (<see cref="AimTargetKind.Ground"/>), or the ray's end in
    /// the air when there is no ground within 100 m below it (<see cref="AimTargetKind.Air"/>). The camera is third person
    /// (<see cref="PlayerAim"/>): the ray starts where it passes the player's chest, so a wall behind the player is never
    /// the point, and the range is counted from there. Voxel rays see no creatures, props or players. One ray, two when it
    /// meets nothing (the step's shared ray budget, docs/kiln/services/queries.md). Server, tick thread.
    /// <para>While the player holds a staff with a ground-aimed spell (Kiln.Blocks' <c>cast.aim</c> ground, since
    /// 0.2.0-dev.32.37), the point is the ground ring their game shows (<see cref="AimTargetKind.Reticle"/>): the cursor
    /// their client sends, when the server's own check of it passes and it is within <paramref name="maxRange"/> (2 m of
    /// slack); no ray. Otherwise the view ray as above.</para>
    /// <para>Creatures and other players stop the aim (since 0.2.0-dev.32.37): the first one the view ray meets before a
    /// surface is the aim (<see cref="AimTargetKind.Entity"/>): the point is where the ray met its body, or, while the player
    /// holds a ground-aimed spell, where it stands, so a ground spell lands on the creature, not behind it. A ground ring that
    /// lies behind a creature the view meets first gives way to that creature the same way; a ring on a creature stays the
    /// ring's point, with <see cref="AimTarget.Entity"/> set. A body is a capsule on the creature's origin sized from its
    /// template (its movement collider), a creature's own hit shapes may be larger; a mount the player rides is never one.
    /// No extra ray: one pass over the world's creatures.</para></summary>
    /// <param name="player">The player.</param>
    /// <param name="maxRange">How far the view reaches, in metres: more than 0, at most <see cref="MaxAimRange"/>.</param>
    /// <returns>The point; null when it is not known now: the entity is no player in game, its client sent no camera
    /// yet, or the ray was refused (the ground there is not loaded, or the step's ray budget is spent: ask again next
    /// step).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRange"/> is not more than 0 and at most
    /// <see cref="MaxAimRange"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.aim</c>, <c>players.positions</c> or kiln.queries' rays
    /// (<c>queries.voxel_ray</c>, <c>queries.ground</c>) are off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update.</exception>
    /// <example><code>
    /// if (Players.AimPoint(player, 30) is { OnGround: true } aim)
    ///     await Explosions.Explode(aim.Position, new ExplosionSpec { Radius = 3, Owner = player });
    /// </code></example>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PlayerAim.Capability)]
    [RequiresCapability(PlayersCaps.Positions)]
    [RequiresCapability("queries.voxel_ray")]
    public static AimTarget? AimPoint(EntityId player, double maxRange = DefaultAimRange) =>
        ReadAimPoint(player, maxRange, includeEntities: true);

    /// <summary>Where a player aims for placement, ignoring creatures and other players. Since 0.2.0-dev.32.38.
    /// When the player holds a ground-aimed spell, returns the server-accepted ring unchanged within the range
    /// plus 2 m. Otherwise follows the same voxel ray as <see cref="AimPoint"/>. If that ray misses, looks for
    /// ground up to 100 m below its end. The result never names an entity. Server tick thread.</summary>
    /// <param name="player">The player whose view to read.</param>
    /// <param name="maxRange">View range in metres, greater than zero and at most <see cref="MaxAimRange"/>.</param>
    /// <returns>The ring, a surface, the ground below the ray, or <see cref="AimTargetKind.Air"/> at its end.
    /// Returns null for a missing player or camera, or a refused query, including a ray too short to represent
    /// at game precision. Check footing separately before teleporting.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The range is outside the allowed interval.</exception>
    /// <exception cref="KilnUnavailableException">A required player read or voxel query is unavailable.</exception>
    /// <exception cref="InvalidOperationException">Called off the tick thread or during a world update.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PlayerAim.Capability)]
    [RequiresCapability(PlayersCaps.Positions)]
    [RequiresCapability("queries.voxel_ray")]
    [RequiresCapability("queries.ground")]
    public static AimTarget? GroundAimPoint(EntityId player, double maxRange = DefaultAimRange) =>
        ReadAimPoint(player, maxRange, includeEntities: false);

    private static AimTarget? ReadAimPoint(EntityId player, double maxRange, bool includeEntities)
    {
        if (!(maxRange > 0) || !(maxRange <= MaxAimRange))
            throw new ArgumentOutOfRangeException(nameof(maxRange), maxRange,
                $"Players.{(includeEntities ? nameof(AimPoint) : nameof(GroundAimPoint))}: the range is more than 0 and at most {MaxAimRange} m");
        if (player.IsNone) return null;
        if (PlayerStates.AimOf(player) is not { } aim) return null;
        if (PositionOf(player) is not { } at) return null;
        var chest = at with { Y = at.Y + ChestHeight };
        var groundSpell = GroundCursor.Holds(player);
        var cursor = groundSpell ? GroundCursor.PointOf(player) : null;
        return AimQueries.World.Resolve(player, aim, chest, maxRange, groundSpell, cursor, includeEntities);
    }
}

/// <summary>World reads for the two targeting modes. Only combat aim needs a snapshot of nearby bodies.</summary>
internal sealed record AimQueries(
    Func<WorldPosition, WorldPosition, VoxelRayResult> Raycast,
    Func<WorldPosition, VoxelRayResult> Below,
    Func<EntityId, WorldPosition, Vector3, double, AimEntityHit?> FirstBody)
{
    internal static readonly AimQueries World = new(
        static (start, end) => Queries.RaycastVoxels(start, end),
        static end => Queries.GroundBelow(end, 100),
        static (player, start, direction, length) => AimEntities.Along(player, start, direction, length,
            AimScan.Fresh.Near(player, start, direction, length, 0, 0)));

    internal AimTarget? Resolve(EntityId player, PlayerAim aim, WorldPosition chest, double maxRange,
        bool groundSpell, WorldPosition? cursor, bool includeEntities)
    {
        var start = AimMath.RayStart(aim, chest);
        if (groundSpell && cursor is { } ring && GroundCursor.Within(chest, ring, maxRange))
        {
            if (!includeEntities)
                return new AimTarget(ring, AimTargetKind.Reticle, AimMath.Distance(chest, ring), aim, chest);
            // the ring, unless it lies behind a creature the view meets first (the game's cursor may pass through them)
            var length = Math.Min(maxRange, AimEntities.Projection(start, aim.Direction, ring) + AimEntities.RingSlack);
            var body = FirstBody(player, start, aim.Direction, length);
            return AimMath.WithRing(ring, body, start, aim, chest);
        }
        var end = AimMath.Along(start, aim.Direction, maxRange);
        try
        {
            var ray = Raycast(start, end);
            if (!ray.Ok) return null;
            if (includeEntities && FirstBody(player, start, aim.Direction, ray.Hit?.Distance ?? maxRange) is { } met)
                return AimMath.OnEntity(met, groundSpell, aim, chest);
            if (ray.Hit is { } hit) return new AimTarget(hit.Position, AimTargetKind.Surface, AimMath.Distance(chest, hit.Position), aim, chest);
            var ground = Below(end);
            if (!ground.Ok) return null;
            return ground.Hit is { } g
                ? new AimTarget(g.Position, AimTargetKind.Ground, AimMath.Distance(chest, g.Position), aim, chest)
                : new AimTarget(end, AimTargetKind.Air, AimMath.Distance(chest, end), aim, chest);
        }
        catch (ArgumentException) when (!includeEntities)
        {
            // A valid reach can round to a zero-length ray in the game's floats. Placement treats that as
            // a refused query. Preserve the existing combat API's exception behavior.
            return null;
        }
    }
}

/// <summary>The arithmetic of <see cref="Players.AimPoint"/>, apart from the game (unit tests).</summary>
internal static class AimMath
{
    /// <summary>Where the view ray passes <paramref name="chest"/>: the point of the ray nearest to it, never behind the
    /// camera.</summary>
    internal static WorldPosition RayStart(PlayerAim aim, WorldPosition chest)
    {
        var d = aim.Direction;
        var t = (chest.X - aim.Origin.X) * d.X + (chest.Y - aim.Origin.Y) * d.Y + (chest.Z - aim.Origin.Z) * d.Z;
        return Along(aim.Origin, d, Math.Max(0, t));
    }

    internal static WorldPosition Along(WorldPosition from, Vector3 direction, double metres) =>
        new(from.X + direction.X * metres, from.Y + direction.Y * metres, from.Z + direction.Z * metres);

    internal static double Distance(WorldPosition a, WorldPosition b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>The aim on a creature <paramref name="met"/>: where the ray met its body, or with <paramref name="ground"/> (a
    /// ground-aimed spell in hand) where it stands. Pure.</summary>
    internal static AimTarget OnEntity(AimEntityHit met, bool ground, PlayerAim aim, WorldPosition chest)
    {
        var p = ground ? met.Feet : met.Hit;
        return new AimTarget(p, AimTargetKind.Entity, Distance(chest, p), aim, chest)
        {
            Entity = met.Entity, EntityHit = met.Hit, EntityFeet = met.Feet,
        };
    }

    /// <summary>The aim with the ground ring at <paramref name="ring"/>: the ring, unless it lies behind the body the view met
    /// first (<paramref name="met"/>), then that creature's feet; a ring on that body names it. Pure.</summary>
    internal static AimTarget WithRing(WorldPosition ring, AimEntityHit? met, WorldPosition start, PlayerAim aim, WorldPosition chest)
    {
        if (met is { } m && AimEntities.RingBeyond(m, start, aim.Direction, ring)) return OnEntity(m, true, aim, chest);
        var t = new AimTarget(ring, AimTargetKind.Reticle, Distance(chest, ring), aim, chest);
        return met is { } on && AimEntities.Near(ring, on.Feet, on.Body, AimEntities.RingSlack)
            ? t with { Entity = on.Entity, EntityHit = on.Hit, EntityFeet = on.Feet }
            : t;
    }
}
