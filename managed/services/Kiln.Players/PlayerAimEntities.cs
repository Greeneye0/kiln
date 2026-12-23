// SPDX-License-Identifier: MIT
// The aim's entity stop (since 0.2.0-dev.32.37, aim-entities; owner's live test of build 3d3bf85f: Moonbeam and Meteor Swarm
// landed BEHIND the creature under the reticle, because the voxel rays go through creatures). The view ray stops at the first
// creature or other player along it: each one's body is a vertical capsule at its origin (its feet), sized from its template's
// MovementColliderConfig (width, height) when Kiln.Abilities can read it, else a man-sized default. No ray of the step's ray
// budget is used: the world's Faction entities (World.Find) and their positions, then arithmetic; at most MaxBodies bodies
// are looked at closely per ray. Which entities have a Faction is kept between steps (AimScan): asking the world for all of
// it every step cost 1 ms and 128 KB of garbage a step. Docs: docs/kiln/services/player-state.md, "Aim point".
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
        void End(WorldPosition c)
        {
            double cx = start.X - c.X, cy = start.Y - c.Y, cz = start.Z - c.Z;
            var half = cx * dx + cy * dy + cz * dz;
            var cc = cx * cx + cy * cy + cz * cz - r * r;
            var disc = half * half - cc;
            if (disc >= 0) Take(-half - Math.Sqrt(disc));
        }
        End(a);
        End(b);
        return best;
    }

    private readonly record struct Candidate(double Along, double FromStart, EntityId Entity, WorldPosition Feet);

    private static readonly Comparison<Candidate> NearestFirst = static (a, b) =>
        a.Along != b.Along ? a.Along.CompareTo(b.Along)
        : a.FromStart != b.FromStart ? a.FromStart.CompareTo(b.FromStart)
        : a.Entity.Value.CompareTo(b.Entity.Value);

    // one ray's candidates, kept for the next: taken while in use (a body read that aimed again gets its own)
    [ThreadStatic] private static List<Candidate>? _spare;

    /// <summary>The first body along the ray within <paramref name="length"/>: of <paramref name="candidates"/> (each with its
    /// origin; not <paramref name="self"/>), those whose origin is near enough the ray for <see cref="MaxBody"/> are looked at
    /// nearest first, at most <see cref="MaxBodies"/>, with <paramref name="bodyOf"/> (null: no body). Pure over its
    /// arguments.</summary>
    internal static AimEntityHit? First(WorldPosition start, Vector3 dir, double length,
        IReadOnlyList<(EntityId Entity, WorldPosition Feet)> candidates, Func<EntityId, AimBody?> bodyOf, EntityId self = default)
    {
        if (!(length > 0)) return null;
        var near = _spare ?? [];
        _spare = null;
        try
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var (e, feet) = candidates[i];
                if (e.IsNone || (!self.IsNone && e == self)) continue;
                var along = Enter(start, dir, length, feet, MaxBody);
                // a big body may stand around the start: that one is looked at first
                if (along is null && !Near(start, feet, MaxBody)) continue;
                near.Add(new Candidate(along ?? 0, AimMath.Distance(start, feet), e, feet));
            }
            // nearest along the ray first, then nearest to the start (bodies the rough capsule holds the start in all say 0)
            near.Sort(NearestFirst);
            AimEntityHit? best = null;
            var looked = 0;
            for (var i = 0; i < near.Count; i++)
            {
                var (rough, _, e, feet) = near[i];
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
        finally
        {
            near.Clear();
            _spare = near;
        }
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

    /// <summary>The first creature or other player along the ray, of <paramref name="candidates"/> (<see cref="AimScan.Near"/>),
    /// not <paramref name="self"/>. Tick thread.</summary>
    internal static AimEntityHit? Along(EntityId self, WorldPosition start, Vector3 dir, double length,
        IReadOnlyList<(EntityId Entity, WorldPosition Feet)> candidates)
    {
        if (candidates.Count == 0) return null;
        try
        {
            return First(start, dir, length, candidates, BodyOf ?? DefaultBodyOf, self);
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

/// <summary>The creatures and characters of the world (entities with a Faction) for the aim, in buffers kept between calls:
/// which entities they are is asked every <paramref name="lookMs"/> (0: at every call), where they stand is read for those
/// near enough a ray. One caller at a time, tick thread.</summary>
internal sealed class AimScan(long lookMs)
{
    /// <summary>How often the aim cache asks who has a Faction: a new creature stops a view that much later at most.</summary>
    internal const long CacheLookMs = 200;
    /// <summary>How far (metres) a creature may be from where it was last seen and still be found: 50 m/s between two looks.</summary>
    internal const double MoveSlack = 10;
    // the middle of the largest body above its origin: every point of that body (and of a smaller one inside it) is within
    // this of its middle, so a ray that meets a body passes within this of it
    private static readonly double Middle = AimEntities.MaxBody.Height / 2;
    /// <summary>A creature whose largest body's middle, where it was last seen, is further than this from the ray is not read
    /// again: it cannot meet it, unless it moved more than <see cref="MoveSlack"/> since.</summary>
    internal static readonly double Reach = Middle + MoveSlack;

    /// <summary>The aim cache's (kiln.AimPoint): a look every <see cref="CacheLookMs"/>.</summary>
    internal static readonly AimScan Cache = new(CacheLookMs);
    /// <summary><see cref="Players.AimPoint"/>'s: the world as it is at the call.</summary>
    internal static readonly AimScan Fresh = new(0);

    private readonly List<(EntityId Entity, WorldPosition Feet)> _near = [];
    private uint[] _ids = [];
    private WorldPosition[] _at = [];
    private int _count;
    private bool _looked;  // a look that found someone: one that failed or found nobody is not kept
    private long _lookedMs;
    private ulong _lookedStep;

    /// <summary>How many looks were made, and how many the last one found (what the aim cache says it costs).</summary>
    internal int Looks { get; private set; }
    internal int Seen => _count;

    /// <summary>The creatures that may meet the ray from <paramref name="start"/> along <paramref name="dir"/> (unit) within
    /// <paramref name="length"/>, but not <paramref name="self"/>, each where it stands now; one that is gone since the last
    /// look is left out. Empty when the world cannot be read (no entity stop: the voxel aim as before). The list is this
    /// scan's, good until its next call. <paramref name="now"/> is the clock in ms, <paramref name="step"/> the Pre the call
    /// is in: within the step of a look the places are not read a second time. Tick thread.</summary>
    internal List<(EntityId Entity, WorldPosition Feet)> Near(EntityId self, WorldPosition start, Vector3 dir, double length, long now, ulong step)
    {
        _near.Clear();
        if (!(length > 0)) return _near;
        try
        {
            var looks = !_looked || now - _lookedMs >= lookMs || now < _lookedMs;
            if (looks)
            {
                _lookedStep = step;
                Look(now);
            }
            var current = looks || step == _lookedStep;  // the same Pre: nothing has moved since
            for (var i = 0; i < _count; i++)
            {
                if (_ids[i] == self.Value || !Reaches(start, dir, length, _at[i])) continue;
                var e = new EntityId(_ids[i]);
                var p = _at[i];
                if (!current)
                {
                    if (!World.TryGetPosition(e, out p)) continue;  // died since the look
                    _at[i] = p;
                }
                _near.Add((e, p));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KilnUnavailableException)
        {
            _near.Clear();  // no world, not its thread: asked again at the next call
            _count = 0;
            _looked = false;
        }
        return _near;
    }

    // whether the largest body standing at p comes within MoveSlack of the ray's segment
    private static bool Reaches(WorldPosition start, Vector3 dir, double length, WorldPosition p)
    {
        double dx = p.X - start.X, dy = p.Y + Middle - start.Y, dz = p.Z - start.Z;
        var t = Math.Clamp(dx * dir.X + dy * dir.Y + dz * dir.Z, 0, length);
        dx -= dir.X * t;
        dy -= dir.Y * t;
        dz -= dir.Z * t;
        return dx * dx + dy * dy + dz * dz <= Reach * Reach;
    }

    // who has a Faction, and where each stands now. Nobody at all is no answer to keep: whoever looks has a Faction too, so
    // the world was not ready (its first steps), and until the next look every view would pass through its creatures
    private void Look(long now)
    {
        Looks++;
        _looked = false;
        _lookedMs = now;
        _count = 0;
        if (!World.Available) return;
        var found = World.FindInto("Faction", ref _ids);
        if (_at.Length < found) _at = new WorldPosition[_ids.Length];
        for (var i = 0; i < found; i++)
            if (World.TryGetPosition(new EntityId(_ids[i]), out var p))
            {
                _ids[_count] = _ids[i];
                _at[_count++] = p;
            }
        _looked = _count > 0;
    }

    /// <summary>Forget what was seen: another world, whose ids start again.</summary>
    internal void Forget()
    {
        _looked = false;
        _count = 0;
        _near.Clear();
    }
}
