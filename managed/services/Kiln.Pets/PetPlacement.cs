// SPDX-License-Identifier: MIT
// Where a body or an anchor may go (19d §4.3a, PetPlacement.Find): radii around the owner in 8 directions, front first, at
// most 24 candidates; each must have voxel ground found by kiln.queries (a loaded, Ok hit), never an unchecked spot. A spot
// is voxel/settling validation, not proof that no prop collider stands there.
namespace Kiln;

/// <summary>What placement asks of the world: kiln.queries' voxel ground, its column ray and the entity origins near a spot
/// (<see cref="PetPlacement.QueriesProbe"/> in a game; tests set their own).</summary>
internal interface IPlacementProbe
{
    /// <summary>The ground can be read here (queries.ground).</summary>
    bool Ground { get; }
    /// <summary>Entity origins near a spot can be asked for (queries.overlap_origins).</summary>
    bool Origins { get; }
    /// <summary>The last <see cref="Floor"/>, <see cref="Clear"/> or <see cref="Near"/> was not looked at: this step's budget is
    /// used up (<c>BudgetExceeded</c>, <c>FrameBudget</c>). Its answer then says nothing about the world.</summary>
    bool Spent { get; }
    /// <summary>The last <see cref="Floor"/> or <see cref="Clear"/> hit an unloaded voxel chunk (<c>NotLoaded</c>). Its
    /// answer says nothing about the world yet.</summary>
    bool NotLoaded => false;
    /// <summary>The last <see cref="Floor"/> hit hazardous terrain (a terrain material whose config carries a hazard or
    /// conditional buff, such as tar, lava or deadly fog ground).</summary>
    bool Hazardous => false;
    /// <summary>The height of the voxel floor at most <paramref name="down"/> metres below <paramref name="from"/>; null: no
    /// loaded, Ok hit.</summary>
    double? Floor(WorldPosition from, double down);
    /// <summary>The column from <paramref name="from"/> up to <paramref name="to"/> has no voxel in it.</summary>
    bool Clear(WorldPosition from, WorldPosition to);
    /// <summary>The entities whose origin is within <paramref name="radius"/> of <paramref name="center"/>, without
    /// <paramref name="exclude"/>; null when the query was refused (the spot then counts as taken).</summary>
    IReadOnlyList<EntityId>? Near(WorldPosition center, double radius, EntityId exclude);
    /// <summary>The origin of an entity <see cref="Near"/> gave; null when it cannot be read.</summary>
    WorldPosition? Origin(EntityId entity);
}

/// <summary>A search for a place that goes on over steps: the step's ground queries are shared by all mods, and what they
/// did not reach is not "no ground" (<see cref="PetPlacement.Find"/>).</summary>
internal sealed class PlacementSearch
{
    /// <summary>The candidate to look at next.</summary>
    internal int Next;
    /// <summary>The spot the candidates are around.</summary>
    internal WorldPosition Near;
    /// <summary>The best fallback spot found so far (crowded or hazardous ground, preferred in order: safe crowded,
    /// safe-centre with hazard at footprint edge, centre on hazard; within a rank, empty before crowded and most room).</summary>
    internal WorldPosition? Crowded;
    internal int FallbackRank = int.MaxValue;
    internal double Room = PetPlacement.FootRadius + PetPlacement.KeepAwayCrowded;
    /// <summary>The last look ran out of queries before an answer: ask again next step.</summary>
    internal bool NotLooked;
    /// <summary>The last finished pass found no spot and at least one candidate's voxel ray answered <c>NotLoaded</c>:
    /// the land around the spot is not loaded yet, not unsafe.</summary>
    internal bool NotLoaded;
    /// <summary>Whether any voxel ray of the current pass answered <c>NotLoaded</c> (kept across budget splits).</summary>
    internal bool SawNotLoaded;
    /// <summary>Until when the asker goes on looking while queries are used up (seconds of the pets' clock); NaN: not set.</summary>
    internal double Until = double.NaN;
    /// <summary>Until when the asker goes on waiting for unloaded ground (seconds of the pets' clock); NaN: not set.</summary>
    internal double LoadUntil = double.NaN;
    /// <summary>Earliest world-clock time for the next pass after <see cref="NotLoaded"/>.</summary>
    internal double NotBefore = double.NegativeInfinity;

    /// <summary>Resets candidate progress for another pass while keeping wait deadlines (<see cref="Until"/>,
    /// <see cref="LoadUntil"/>, <see cref="NotBefore"/>).</summary>
    internal void RestartPass()
    {
        Next = 0;
        Crowded = null;
        FallbackRank = int.MaxValue;
        Room = PetPlacement.FootRadius + PetPlacement.KeepAwayCrowded;
        NotLooked = false;
        SawNotLoaded = false;
    }

    /// <summary>A search from the start.</summary>
    internal void Restart()
    {
        RestartPass();
        NotLoaded = false;
        Until = double.NaN;
        LoadUntil = double.NaN;
        NotBefore = double.NegativeInfinity;
    }
}

internal static class PetPlacement
{
    internal const int MaxCandidates = 24;

    /// <summary>The world's answers (kiln.queries); tests replace it.</summary>
    internal static IPlacementProbe Probe { get; set; } = new QueriesProbe();

    internal sealed class QueriesProbe : IPlacementProbe
    {
        public bool Ground => Capabilities.Is("queries.ground");
        public bool Origins => Capabilities.Is("queries.overlap_origins");

        public bool Spent { get; private set; }
        public bool NotLoaded { get; private set; }
        public bool Hazardous { get; private set; }

        public double? Floor(WorldPosition from, double down)
        {
            var r = Queries.GroundBelow(from, down);
            Looked(r.Reason);
            if (r is { Ok: true, Hit: { } hit })
            {
                Hazardous = TerrainHazards.IsHazardous((byte)(hit.Voxel & 0xFF));
                return hit.Position.Y;
            }
            Hazardous = false;
            return null;
        }

        public bool Clear(WorldPosition from, WorldPosition to)
        {
            var r = Queries.RaycastVoxels(from, to);
            Looked(r.Reason);
            return r is { Ok: true, Hit: null };
        }

        public IReadOnlyList<EntityId>? Near(WorldPosition center, double radius, EntityId exclude)
        {
            var q = Queries.EntitiesInSphere(center, radius, exclude);
            Looked(q.Reason);
            return q.Ok ? q.Entities : null;
        }

        internal void Looked(string? reason)
        {
            Spent = reason is "BudgetExceeded" or "FrameBudget";
            NotLoaded = reason == "NotLoaded";
        }

        public WorldPosition? Origin(EntityId entity) => World.TryGetPosition(entity, out var p) ? p : null;
    }

    /// <summary>The candidate spots in order (no world reads): radii from <paramref name="min"/> to <paramref name="max"/>
    /// (whole metres, at least one ring), 8 directions each, +Z first and then alternating left and right.</summary>
    internal static IEnumerable<WorldPosition> Candidates(WorldPosition near, double min, double max)
    {
        var rings = new List<double>();
        for (var r = Math.Max(min, 0.5); r <= max + 1e-9 && rings.Count < 3; r += 1) rings.Add(r);
        if (rings.Count == 0) rings.Add(max);
        if (min <= 0) rings.Insert(0, 0);
        int[] order = [0, 1, 7, 2, 6, 3, 5, 4];
        var n = 0;
        foreach (var r in rings)
            foreach (var k in order)
            {
                if (n++ >= MaxCandidates) yield break;
                if (r == 0)
                {
                    yield return near;
                    break;
                }
                var a = k * Math.PI / 4;
                yield return new WorldPosition(near.X + r * Math.Sin(a), near.Y, near.Z + r * Math.Cos(a));
            }
    }

    internal const double FootRadius = 0.5, DefaultHeight = 2, MaxFloorSpread = 0.5, KeepAway = 2;
    /// <summary>How close something may lie when every spot has something within <see cref="KeepAway"/>. Origins say nothing of
    /// size or kind: one loose stone and two fallen branches took all 24 spots of an open meadow, and no pet came.</summary>
    internal const double KeepAwayCrowded = 0.75;

    /// <summary>A spot's samples: the floor under its centre and under 4 footprint points, whether the column above the floor
    /// is clear up to the body's height, and the origins of entities nearby (other than the owner and the pet itself).</summary>
    internal readonly record struct Samples(double? Centre, IReadOnlyList<double?> Foot, bool Clear, int Neighbours);

    /// <summary>19d §4.3a's checks on a spot: ground under the centre and every footprint point, a floor spread of at most
    /// 0.5 m, a clear column, no entity origin within the footprint + 2 m. Voxel/settling validation, not a collider proof.</summary>
    internal static bool Accept(Samples s) =>
        s.Centre is { } c && s.Foot.All(f => f is not null) && s.Foot.Select(f => Math.Abs(f!.Value - c)).DefaultIfEmpty(0).Max() <= MaxFloorSpread &&
        s.Clear && s.Neighbours == 0;

    /// <summary>How far the asker's middle may move before a search that goes on starts over (metres).</summary>
    internal const double SearchMoved = 1;

    /// <summary>The first candidate that passes <see cref="Accept"/>, as its floor + 0.05 m; when each of them only has something
    /// too near, the one with the most room, more than the footprint + <see cref="KeepAwayCrowded"/> (the rays see voxels only:
    /// room is all that keeps a body out of a wide prop); null when none (or the ground cannot be read here: kiln.queries' ground
    /// ray is off). A refused read only leaves its spot out, and a failed one ends the search: a crowded spot found before
    /// either still answers. <paramref name="owner"/> and <paramref name="pet"/> are never neighbours: the owner stands at the
    /// middle of every ring, and a pet caught up is itself near the spot it is put on (19d §4.3a: EntitiesInSphere excludes the
    /// owner and the current pet).
    /// <para>The step's queries (64 rays for all mods together) can run out before every candidate was looked at. With a
    /// <paramref name="search"/> the answer is then null with <see cref="PlacementSearch.NotLooked"/>, and the next call goes
    /// on at the candidate it stopped at. Without one, what was found so far answers.</para></summary>
    internal static WorldPosition? Find(WorldPosition near, double min, double max, PetDefinition def, PetCreatureInfo? creature, EntityId owner = default, EntityId pet = default, PlacementSearch? search = null)
    {
        var s = search ?? new PlacementSearch();
        s.NotLooked = false;
        s.NotLoaded = false;
        if (!double.IsFinite(near.X) || !double.IsFinite(near.Y) || !double.IsFinite(near.Z)) return null;
        var probe = Probe;
        if (!probe.Ground) return null;
        var reach = def.Movement.GroundSearchMeters;
        var height = DefaultHeight * def.Level.Scale;
        // the middle moved on: what was looked at lies elsewhere now (the time the asker waits still counts)
        if (s.Next > 0 && s.Near.DistanceTo(near) > SearchMoved) s.RestartPass();
        if (s.Next == 0) s.Near = near;
        var index = -1;
        var spent = false;
        // the step's queries are used up: this candidate is looked at again, whole, next time
        WorldPosition? Later()
        {
            if (search is null) return s.Crowded;
            s.Next = index;
            s.NotLooked = true;
            return null;
        }
        try
        {
            foreach (var c in Candidates(near, min, max))
            {
                if (++index < s.Next) continue;
                double? Floor(WorldPosition at, out bool hazardous)
                {
                    var f = probe.Floor(new WorldPosition(at.X, at.Y + reach, at.Z), reach * 2);
                    spent |= probe.Spent;
                    if (probe.NotLoaded) s.SawNotLoaded = true;
                    hazardous = f is not null && probe.Hazardous;
                    return f;
                }
                var centre = Floor(c, out var centreHazard);
                if (spent) return Later();
                if (centre is null) continue;
                // Already holding a strictly better fallback rank (or an empty spot of rank 2): a hazardous centre
                // (rank 2) cannot win, so skip its 4 footprint rays, column check and entity scan.
                if (centreHazard && s.Crowded is not null && (s.FallbackRank < 2 || double.IsPositiveInfinity(s.Room)))
                    continue;
                var foot = new List<double?>();
                var footHazard = false;
                var dominated = false;
                for (var k = 0; k < 4; k++)
                {
                    var a = k * Math.PI / 2;
                    foot.Add(Floor(new WorldPosition(c.X + FootRadius * Math.Sin(a), centre.Value, c.Z + FootRadius * Math.Cos(a)), out var fh));
                    if (spent) return Later();
                    footHazard |= fh;
                    if (footHazard && !centreHazard && s.Crowded is not null &&
                        (s.FallbackRank < 1 || (s.FallbackRank == 1 && double.IsPositiveInfinity(s.Room))))
                    {
                        dominated = true;
                        break;
                    }
                }
                if (dominated) continue;
                var clear = probe.Clear(new WorldPosition(c.X, centre.Value + 0.1, c.Z), new WorldPosition(c.X, centre.Value + height, c.Z));
                if (probe.Spent) return Later();
                if (probe.NotLoaded) s.SawNotLoaded = true;
                if (!Accept(new Samples(centre, foot, clear, 0))) continue;
                var spot = new WorldPosition(c.X, centre.Value + 0.05, c.Z);
                // 0: safe ground; 1: safe centre, footprint edge touches hazardous terrain; 2: centre on hazardous terrain
                var rank = centreHazard ? 2 : footHazard ? 1 : 0;
                double room;
                if (!probe.Origins)
                {
                    room = double.PositiveInfinity;
                }
                else
                {
                    // One query at the wide radius: each reads every entity of the world and counts them all against the asking
                    // mod's frame-read budget. Where the few it names stand then decides the narrow radius.
                    var at = new WorldPosition(c.X, centre.Value, c.Z);
                    if (probe.Near(at, FootRadius + KeepAway, owner) is not { } found)
                    {
                        if (probe.Spent) return Later();
                        continue;  // refused: counts as taken
                    }
                    var others = found.Where(e => !e.IsNone && e != owner && e != pet).ToList();
                    room = others.Count == 0
                        ? double.PositiveInfinity
                        : others.Min(e => probe.Origin(e) is { } p ? p.DistanceTo(at) : 0);  // unread: may be right here
                    if (room <= FootRadius + KeepAwayCrowded) continue;
                }
                if (rank == 0 && double.IsPositiveInfinity(room)) return Done(spot);
                if (s.Crowded is null || rank < s.FallbackRank || (rank == s.FallbackRank && room > s.Room))
                    (s.Crowded, s.FallbackRank, s.Room) = (spot, rank, room);
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            // a spot found before this stands
        }
        return Done(s.Crowded);

        // the answer: the next call with this search starts from the beginning (unless unloaded ground is still waited for)
        WorldPosition? Done(WorldPosition? at)
        {
            if (at is null && s.SawNotLoaded)
            {
                s.RestartPass();
                s.Until = double.NaN;
                s.NotLoaded = true;
                return null;
            }
            s.Restart();
            return at;
        }
    }
}
