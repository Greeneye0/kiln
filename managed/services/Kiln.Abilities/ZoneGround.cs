// SPDX-License-Identifier: MIT
// The stationary zone's server-side aim. Pre shares the combat cache's view and downward rays,
// but never its creature hits. An Impact job only reads the finished floor for its exact range.
namespace Kiln;

internal sealed record ZoneGround(long Session, Player Owner, IReadOnlyDictionary<float, ZoneGround.Anchor> Floors)
{
    internal readonly record struct Anchor(WorldPosition Aim, WorldPosition Floor);

    internal const string NativeName = "kiln.ZoneGround";
    internal static readonly NativeArg[] NativeArgs =
    [
        new("ecs.EntityId"), new("float32"),
        new("WorldTransform", NativeArgDirection.Out), new("float3", NativeArgDirection.Out),
    ];

    // Never carry an aim across a slot change. A local host with no observed join or handle
    // can use the current sample but cannot borrow one from an earlier step.
    internal bool Current(Player player, long session) =>
        Session == session && Owner.Entity == player.Entity && Owner.Handle == player.Handle &&
        Owner.JoinedStep == player.JoinedStep && Owner.AccountId == player.AccountId && Owner.SteamId == player.SteamId &&
        player.State == PlayerState.InGame && (player.Handle != 0 || player.JoinedStep != 0);

    // Even a small step away from the aim can put it or the floor beyond a spell's reach. Keep
    // the other ranges, without modifying the dictionary still visible to a reader of the last Pre.
    internal ZoneGround? WithinReach(WorldPosition chest)
    {
        Dictionary<float, Anchor>? kept = null;
        foreach (var (range, anchor) in Floors)
        {
            if (GroundCursor.Within(chest, anchor.Aim, range) && GroundCursor.Within(chest, anchor.Floor, range)) continue;
            kept ??= new(Floors);
            kept.Remove(range);
        }
        return kept is null ? this : kept.Count == 0 ? null : this with { Floors = kept };
    }

    internal static byte Call(ref NativeCall call)
    {
        var who = call.GetEntity(0);
        var range = call.GetFloat(1);
        if (who.IsNone || !(range > 0 && range <= Players.MaxAimRange)) return 0;
        AimCache.Touch(who.Value, range, ground: true);
        if (!Lifecycle.IsServerRunning) return 0;
        return Fill(AimCache.ZoneOf(who), who, Lifecycle.ServerSession, range, AimCache.Now, call.BytesCore(2), call.BytesCore(3));
    }

    internal static byte Fill(AimEntry? entry, EntityId who, long session, float range, long now, Span<byte> point, Span<byte> position)
    {
        if (entry?.Zone is not { } zone || zone.Session != session || zone.Owner.Entity != who || zone.Owner.State != PlayerState.InGame ||
            now < entry.Ticks || now - entry.Ticks > AimCache.MaxAgeMs ||
            !zone.Floors.TryGetValue(range, out var anchor) || position.Length != 12) return 0;
        return AimCache.WriteAnswer(anchor.Floor, AimCache.Facing(entry, anchor.Floor), point, position);
    }

    // One instance per player in one Pre. The view was cast at the longest range. Each shorter range
    // sees the same first surface if in reach, or just the unobstructed part up to its own endpoint.
    internal sealed class Probe(VoxelRayResult view, Func<WorldPosition, VoxelRayResult> castBelow)
    {
        private readonly Dictionary<WorldPosition, VoxelRayResult> _below = [];
        internal int Rays => _below.Count;

        internal VoxelRayResult Below(WorldPosition from)
        {
            if (_below.TryGetValue(from, out var result)) return result;
            try { result = castBelow(from); }
            catch (Exception e) when (e is ArgumentException or KilnUnavailableException or InvalidOperationException)
            {
                // A refused projection must not disable ordinary aim or be attempted once per range.
                result = new VoxelRayResult(false, null, null);
            }
            return _below[from] = result;
        }

        internal Anchor? Floor(EntityId who, PlayerAim aim, WorldPosition chest, bool groundSpell, WorldPosition? ring, float range)
        {
            var rays = AimQueries.World with { Raycast = ViewWithin, Below = Below };
            VoxelRayResult ViewWithin(WorldPosition start, WorldPosition end)
            {
                // A shorter view may have collapsed to a point at game precision.
                if ((float)start.X == (float)end.X && (float)start.Y == (float)end.Y && (float)start.Z == (float)end.Z)
                    return new VoxelRayResult(false, null, null);
                if (view.Hit is not { } hit) return view;
                if (!(hit.Distance > 0 && double.IsFinite(hit.Distance))) return new VoxelRayResult(false, null, null);
                return hit.Distance > range ? view with { Hit = null } : view;
            }
            // The same checked ring and body-free choice as Players.GroundAimPoint, from this cast's sample.
            var target = rays.Resolve(who, aim, chest, range, groundSpell, ring, includeEntities: false);
            if (target is null || !target.OnGround) return null;
            var source = target.Kind == AimTargetKind.Ground
                ? AimMath.Along(AimMath.RayStart(aim, chest), aim.Direction, range)
                : target.Position;
            if (!GroundCursor.Within(chest, source, range)) return null;
            // Below returns the cached ray on a view miss. A ring or surface needs one more ray.
            // Starting inside an occupied voxel gives a raw hit at distance zero, even if converting
            // its float position back to double makes it appear slightly below the requested origin.
            var from = target.Kind == AimTargetKind.Ground ? source : source with { Y = source.Y + 0.25 };
            if (Below(from) is not { Ok: true, Hit: { Distance: > 0 and <= 100 } hit }) return null;
            var point = hit.Position;
            var drop = from.Y - point.Y;
            if (!(drop > 0 && drop <= 100) || !(Math.Abs(source.X - point.X) <= 0.01 && Math.Abs(source.Z - point.Z) <= 0.01))
                return null;
            var floor = source with { Y = point.Y };
            return GroundCursor.Within(chest, floor, range) ? new Anchor(source, floor) : null;
        }
    }
}
