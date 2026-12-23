// SPDX-License-Identifier: MIT
// The aim's entity stop (since 0.2.0-dev.32.37, aim-entities; owner's live test of build 3d3bf85f: Moonbeam and Meteor Swarm
// landed BEHIND the creature under the reticle, because the voxel rays go through creatures). The view ray stops at the first
// creature or other player along it: each one's body is a vertical capsule at its origin (its feet), sized from its template's
// MovementColliderConfig (width, height) when Kiln.Abilities can read it, else a man-sized default. No ray of the step's ray
// budget is used: one pass over the world's Faction entities (World.Find) and their positions, then arithmetic; at most
// MaxBodies bodies are looked at closely per ray. Docs: docs/kiln/services/player-state.md, "Aim point".
using System.Numerics;

namespace Kiln;

/// <summary>A body the aim may stop at: a vertical capsule <paramref name="Radius"/> round and <paramref name="Height"/> tall,
/// standing on the entity's origin.</summary>
internal readonly record struct AimBody(double Radius, double Height);

/// <summary>Where the view ray met a creature's or another player's body.</summary>
/// <param name="Entity">Who.</param>
/// <param name="Distance">Metres along the ray from its start to <paramref name="Hit"/>.</param>
/// <param name="Hit">Where the ray entered the body.</param>
/// <param name="Feet">Where it stands: its origin.</param>
/// <param name="Body">Its capsule.</param>
internal readonly record struct AimEntityHit(EntityId Entity, double Distance, WorldPosition Hit, WorldPosition Feet, AimBody Body);

internal static class AimEntities
{
    /// <summary>A body when nothing better is known: about a Vukah's or a player's (MovementColliderConfig width 1, height 2).</summary>
    internal static readonly AimBody DefaultBody = new(0.5, 2.0);
    /// <summary>The largest body looked for: a candidate whose origin is further from the ray than this capsule is no candidate.</summary>
    internal static readonly AimBody MaxBody = new(4, 10);
    /// <summary>The most bodies looked at closely (their template read) per ray, nearest along the ray first.</summary>
    internal const int MaxBodies = 12;
    /// <summary>How near (metres) the ground ring may be to a body and still count as on it.</summary>
    internal const double RingSlack = 1.0;

    /// <summary>The body of an entity, or null when it is no creature or character (Kiln.Abilities sets a reader of the
    /// template's MovementColliderConfig; without it: <see cref="DefaultBody"/> for an entity with Health and Faction). Tick thread.</summary>
    internal static Func<EntityId, AimBody?>? BodyOf;

    // ---- the arithmetic (pure) ---------------------------------------------------------------------------------------

    /// <summary>The capsule's axis: from <paramref name="feet"/> up, its ends a radius in from the bottom and the top (a body
    /// lower than it is wide is a sphere).</summary>
    private static (WorldPosition A, WorldPosition B, double R) Axis(WorldPosition feet, AimBody body)
    {
        var r = Math.Max(0.01, Math.Min(body.Radius, body.Height / 2));
        var h = Math.Max(2 * r, body.Height);
        // h - r first: for a ball (h = 2r) both ends are then the same number, never the upper one below the lower
        return (feet with { Y = feet.Y + r }, feet with { Y = feet.Y + (h - r) }, r);
    }

    /// <summary>Whether <paramref name="p"/> is within <paramref name="slack"/> metres of the body on <paramref name="feet"/>.</summary>
    internal static bool Near(WorldPosition p, WorldPosition feet, AimBody body, double slack = 0)
    {
        var (a, b, r) = Axis(feet, body);
        var y = Math.Clamp(p.Y, a.Y, b.Y);
        double dx = p.X - a.X, dy = p.Y - y, dz = p.Z - a.Z;
        return dx * dx + dy * dy + dz * dz <= (r + slack) * (r + slack);
    }

    /// <summary>Where the ray from <paramref name="start"/> along <paramref name="dir"/> (unit) first enters the body standing
    /// on <paramref name="feet"/>, in metres along the ray, when that is within <paramref name="length"/>; null when it misses,
    /// or when the ray starts inside it (a mount under its rider is never the aim). Pure.</summary>
    internal static double? Enter(WorldPosition start, Vector3 dir, double length, WorldPosition feet, AimBody body)
    {
        if (!(length > 0) || Near(start, feet, body)) return null;
        var (a, b, r) = Axis(feet, body);
        double? best = null;
        void Take(double t)
        {
            if (t >= 0 && t <= length && (best is null || t < best)) best = t;
        }
        double ox = start.X - a.X, oz = start.Z - a.Z, dx = dir.X, dy = dir.Y, dz = dir.Z;
        // the side: a vertical cylinder about the axis, between its ends
        var qa = dx * dx + dz * dz;
        if (qa > 1e-12)
        {
            var qb = 2 * (ox * dx + oz * dz);
            var qc = ox * ox + oz * oz - r * r;
            var disc = qb * qb - 4 * qa * qc;
            if (disc >= 0)
            {
                var t = (-qb - Math.Sqrt(disc)) / (2 * qa);
                var y = start.Y + dy * t;
                if (y >= a.Y && y <= b.Y) Take(t);
            }
        }
        // the round ends
        foreach (var c in new[] { a, b })
        {
            double cx = start.X - c.X, cy = start.Y - c.Y, cz = start.Z - c.Z;
            var half = cx * dx + cy * dy + cz * dz;
            var cc = cx * cx + cy * cy + cz * cz - r * r;
            var disc = half * half - cc;
            if (disc >= 0) Take(-half - Math.Sqrt(disc));
        }
        return best;
    }

    /// <summary>The first body along the ray within <paramref name="length"/>: of <paramref name="candidates"/> (each with its
    /// origin), those whose origin is near enough the ray for <see cref="MaxBody"/> are looked at nearest first, at most
    /// <see cref="MaxBodies"/>, with <paramref name="bodyOf"/> (null: no body). Pure over its arguments.</summary>
    internal static AimEntityHit? First(WorldPosition start, Vector3 dir, double length,
        IEnumerable<(EntityId Entity, WorldPosition Feet)> candidates, Func<EntityId, AimBody?> bodyOf)
    {
        if (!(length > 0)) return null;
        var near = new List<(double T, EntityId E, WorldPosition Feet)>();
        foreach (var (e, feet) in candidates)
            if (!e.IsNone && Enter(start, dir, length, feet, MaxBody) is { } rough) near.Add((rough, e, feet));
            else if (!e.IsNone && Near(start, feet, MaxBody)) near.Add((0, e, feet));  // a big body may stand around the start
        AimEntityHit? best = null;
        var looked = 0;
        // nearest along the ray first, then nearest to the start (bodies the rough capsule holds the start in all say 0)
        foreach (var (rough, e, feet) in near.OrderBy(n => n.T).ThenBy(n => AimMath.Distance(start, n.Feet)))
        {
            if (best is { } b && rough > b.Distance) break;  // nothing further can be nearer
            if (looked++ >= MaxBodies) break;
            if (bodyOf(e) is not { } body) continue;
            body = new AimBody(Math.Min(body.Radius, MaxBody.Radius), Math.Min(body.Height, MaxBody.Height));
            if (Enter(start, dir, length, feet, body) is not { } t) continue;
            if (best is null || t < best.Value.Distance)
                best = new AimEntityHit(e, t, AimMath.Along(start, dir, t), feet, body);
        }
        return best;
    }

    /// <summary>Whether the ground ring at <paramref name="ring"/> lies beyond <paramref name="hit"/>'s body as the ray looks
    /// (more than <see cref="RingSlack"/> from it and further along): the game's cursor went past the creature, so the aim is the
    /// creature. A ring on or before the body is the ring. Pure.</summary>
    internal static bool RingBeyond(AimEntityHit hit, WorldPosition start, Vector3 dir, WorldPosition ring)
    {
        if (Near(ring, hit.Feet, hit.Body, RingSlack)) return false;
        var along = (ring.X - start.X) * dir.X + (ring.Y - start.Y) * dir.Y + (ring.Z - start.Z) * dir.Z;
        return along > hit.Distance;
    }

    /// <summary>How far along the ray <paramref name="p"/> is (its projection on it), at least 0. Pure.</summary>
    internal static double Projection(WorldPosition start, Vector3 dir, WorldPosition p) =>
        Math.Max(0, (p.X - start.X) * dir.X + (p.Y - start.Y) * dir.Y + (p.Z - start.Z) * dir.Z);

    // ---- the world (tick thread) -------------------------------------------------------------------------------------

    /// <summary>The creatures and characters of the world now (entities with a Faction) and where they stand; empty when the
    /// world cannot be read. One pass over the entity map. Tick thread.</summary>
    internal static List<(EntityId Entity, WorldPosition Feet)> Snapshot()
    {
        var list = new List<(EntityId, WorldPosition)>();
        if (!World.Available) return list;
        try
        {
            foreach (var e in World.Find("Faction"))
                if (World.TryGetPosition(e, out var p)) list.Add((e, p));
        }
        catch (Exception ex) when (ex is InvalidOperationException or KilnUnavailableException)
        {
            list.Clear();  // no world, not its thread: no entity stop, the voxel aim as before
        }
        return list;
    }

    /// <summary>The first creature or other player along the ray, of <paramref name="snapshot"/> (<see cref="Snapshot"/>), not
    /// <paramref name="self"/>. Tick thread.</summary>
    internal static AimEntityHit? Along(EntityId self, WorldPosition start, Vector3 dir, double length,
        IReadOnlyList<(EntityId Entity, WorldPosition Feet)> snapshot)
    {
        if (snapshot.Count == 0) return null;
        try
        {
            return First(start, dir, length, snapshot.Where(c => c.Entity != self), BodyOf ?? DefaultBodyOf);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KilnUnavailableException)
        {
            return null;
        }
    }

    /// <summary>The body of an entity with Health and Faction (a creature, a villager, a player): <see cref="DefaultBody"/>. Tick thread.</summary>
    internal static AimBody? DefaultBodyOf(EntityId e) =>
        World.Has(e, "Health") && World.Has(e, "Faction") ? DefaultBody : null;
}
