// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Settings for a collisionless pull-self point. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class GrappleAnchorOptions
{
    /// <summary>Maximum distance in metres to start a shot. An ongoing pull may go farther.</summary>
    public double Range { get; init; } = 30;
    /// <summary>Time in the server's game clock. Null keeps it until removed, lost or unloaded.</summary>
    public TimeSpan? Lifetime { get; init; }
    /// <summary>Only these current player sessions. Null allows everyone whose game supports the point.</summary>
    public IReadOnlyList<EntityId>? Players { get; init; }
    /// <summary>On an entity, a named joint or, by default, the entity root. A joint that nothing animates on the server
    /// answers with its place on the body at rest, and <see cref="GrappleAnchor.Live"/> is false then. For a point that must
    /// not do that, use <see cref="Slot"/>.</summary>
    public OfferOrigin From { get; init; }
    /// <summary>On an entity, one slot of its body as it is animated on the server now, never at rest. The same value as a
    /// seat's <c>RideSeat.Slot</c>, so a seat's slot and the position of its offset give the place of its rider. Null, the
    /// default, uses <see cref="From"/>. Use one of the two.</summary>
    public RideSlot? Slot { get; init; }
    /// <summary>On an entity, metres from the root, joint or slot. With <see cref="From"/> along the entity's axes. With
    /// <see cref="Slot"/> along the joint's own axes, so the point turns with the joint. With a slot that has a
    /// <see cref="RideSlot.Rest"/> it is a place on the body at rest, from its root, and the slot's movement comes on top.</summary>
    public Vector3 Offset { get; init; }
    /// <summary>How close the player's feet must come, in metres. The point counts all the way it goes during the step, so a
    /// fast body needs no larger number. A point above a creature's back can't be reached from below, because the body is
    /// in the way: put it where the way is free, or choose a distance that reaches through the body. The default is 1.</summary>
    public double ArrivalDistance { get; init; } = 1;
    /// <summary>On an entity, whether the game draws its own rope to that body, on every screen and also for players without
    /// Kiln. It ends where the game aims at the body, not at <see cref="Offset"/>. False draws none, for a rope of your own from
    /// <see cref="GrappleLines"/>. A free point never has the game's rope. The default is true.</summary>
    public bool GameRope { get; init; } = true;
}

/// <summary>One hook taking hold, arriving or ending without arrival. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public enum GrappleChangeKind
{
    /// <summary>The game started the pull.</summary>
    Held,
    /// <summary>The player reached the point.</summary>
    Arrived,
    /// <summary>The game let go short of the point, including an interrupted or blocked pull.</summary>
    Cancelled,
    /// <summary>The player died or went down.</summary>
    Died,
    /// <summary>The player teleported or left this world.</summary>
    Travel,
    /// <summary>The player's connection ended or lost the channel.</summary>
    Disconnected,
    /// <summary>The entity or joint went away, or a <see cref="GrappleAnchorOptions.Slot"/> could not be read for half a
    /// second. In that last case the point itself stays.</summary>
    TargetGone,
    /// <summary>The point ran out of time.</summary>
    Expired,
    /// <summary>The owner removed the point.</summary>
    Removed,
}

/// <summary>A change for one player at one point, on the server tick thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class GrappleChange
{
    internal GrappleChange(GrappleAnchor anchor, EntityId player, WorldPosition position, GrappleChangeKind kind) =>
        (Anchor, Player, Position, Kind, Target, AimedAt) = (anchor, player, position, kind, anchor.Position, anchor.Aimed);

    /// <summary>The point that owns this pull.</summary>
    public GrappleAnchor Anchor { get; }
    /// <summary>The player in the session that took hold.</summary>
    public EntityId Player { get; }
    /// <summary>The player's feet on this step, or their last known position on loss.</summary>
    public WorldPosition Position { get; }
    /// <summary>Where the point is now, after this step's movement.</summary>
    public WorldPosition Target { get; }
    /// <summary>Where the point was when this step began, which is where the game pulled the player to. On a body at 24 m/s this
    /// is up to 1.2 m behind <see cref="Target"/> in a 50 ms step. To a fast point the pull goes over a place up to 4 m above it
    /// until the last 2 m.</summary>
    public WorldPosition AimedAt { get; }
    /// <summary>What happened, including the reason for an early end.</summary>
    public GrappleChangeKind Kind { get; }
    /// <summary>A short name for logs.</summary>
    public string DisplayName => $"{Anchor.DisplayName}, player {Player}: {Kind}";
}

/// <summary>An owned pull-self point. Use on the server tick thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
[ServerOnly, TickThreadOnly]
public sealed class GrappleAnchor : IDisposable
{
    internal readonly ulong Id;
    internal ModContext? Owner;
    internal Action<GrappleChange>? Handler;
    internal readonly Dictionary<EntityId, ulong>? Audience;
    internal readonly Dictionary<EntityId, (ulong Session, WorldPosition Feet)> Riders = [];
    internal readonly long World = Lifecycle.ServerSession;
    internal readonly AnchorSpot Spot;
    internal AttachmentOffset? LastSlot;
    internal double Remaining, Missing, TooFast;
    internal WorldPosition Aimed;
    internal readonly GrappleSpeed Speed;

    internal GrappleAnchor(ulong id, ModContext? owner, EntityRef body, WorldPosition point,
        GrappleAnchorOptions options, Dictionary<EntityId, ulong>? audience, Action<GrappleChange>? handler)
    {
        Id = id;
        Owner = owner;
        Entity = body;
        Position = Aimed = point;
        Speed = new(point);
        Options = options;
        Remaining = options.Lifetime?.TotalSeconds ?? double.PositiveInfinity;
        Spot = AnchorSpot.Of(options);
        Audience = audience;
        Handler = handler;
    }

    /// <summary>True while this point is registered.</summary>
    public bool Active => Owner is not null;
    /// <summary>The attached body, or none for a free point.</summary>
    public EntityRef Entity { get; }
    /// <summary>The settings this point was made with.</summary>
    public GrappleAnchorOptions Options { get; }
    /// <summary>Current world point in metres. On an entity Kiln reads it before each step's movement, and again after it while
    /// a player is on the line. While
    /// <see cref="Live"/> is false for a <see cref="GrappleAnchorOptions.Slot"/>, it is the slot's last place on the body, at
    /// first the body's root.</summary>
    public WorldPosition Position { get; internal set; }
    /// <summary>How fast the point goes, in metres a second. That is over the last step, or over the last tenth of a second
    /// when the server's steps were not equally long. Players' games use it to guess the point ahead of the server's
    /// answer.</summary>
    public Vector3 Velocity { get; internal set; }
    /// <summary>Whether the point was read where it is now. False on a <see cref="GrappleAnchorOptions.Slot"/> the body's
    /// animation does not place: nobody can take hold then, and a pull ends after half a second. Also false on a joint of
    /// <see cref="GrappleAnchorOptions.From"/> that answers with its place at rest, which can still be used. Always true for a
    /// root and a free point.</summary>
    public bool Live { get; internal set; } = true;
    /// <summary>The starting range in metres.</summary>
    public double Range => Options.Range;
    /// <summary>Time left on the server's game clock. Null without a <see cref="GrappleAnchorOptions.Lifetime"/>, zero once
    /// the point has ended.</summary>
    public TimeSpan? TimeLeft => !Active ? TimeSpan.Zero : double.IsPositiveInfinity(Remaining) ? null
        : TimeSpan.FromSeconds(Math.Max(0, Remaining));
    /// <summary>Players currently on the line. A new snapshot each time.</summary>
    public IReadOnlyList<EntityId> Players => Riders.Keys.ToArray();
    /// <summary>A short name for logs.</summary>
    public string DisplayName => $"Grapple point {Id} at {Position}";

    /// <summary>Moves a free point. False for another mod, an attached or an ended point.</summary>
    public bool Move(WorldPosition position)
    {
        if (Owner is not { } owner || !ModContext.TryCallerOrRetired("GrappleAnchor.Move", out var mod) ||
            owner != mod || !Entity.IsNone || owner.Unloading) return false;
        Services.RequireTickThread("GrappleAnchor.Move");
        GrappleAnchors.Check(position);
        Position = position;
        return true;
    }

    /// <summary>Ends this mod's point and releases everyone on it. Safe to repeat.</summary>
    public void Dispose()
    {
        if (Owner is not { } owner || !ModContext.TryCallerOrRetired("GrappleAnchor.Dispose", out var mod) || mod != owner) return;
        Services.RequireTickThread("GrappleAnchor.Dispose");
        GrappleAnchors.End(this, GrappleChangeKind.Removed);
    }

    internal bool Allows(EntityId player, ulong session, WorldPosition feet) =>
        Active && session != 0 && (Live || Spot.Slot is null) &&
        (Audience is null || Audience.GetValueOrDefault(player) == session) && feet.DistanceTo(Position) <= Range;

    internal bool ShowsRope => Options.GameRope && !Entity.IsNone;

    // The player lands where the point was when the step began. A body that flies on during the step has not got away.
    internal bool Reached(WorldPosition feet) => Reached(feet, Aimed, Position, Options.ArrivalDistance);
    internal static bool Reached(WorldPosition feet, WorldPosition aimed, WorldPosition now, double within)
    {
        var way = GrappleAnchors.Way(aimed, now);
        var there = GrappleAnchors.Way(aimed, feet);
        var length = way.LengthSquared();
        var part = length > 0 ? Math.Clamp(Vector3.Dot(there, way) / length, 0, 1) : 0;
        return Vector3.Distance(there, way * part) <= within;
    }

    internal void Tell(EntityId player, WorldPosition feet, GrappleChangeKind kind)
    {
        if (Owner is { Alive: true, Unloading: false } owner && Handler is { } handler)
            ModInvoke.Run(owner, () => handler(new(this, player, feet, kind)), "a grapple point handler");
    }

    internal string? Unload()
    {
        GrappleAnchors.End(this, GrappleChangeKind.Removed);
        return null;
    }
}

/// <summary>Points the game's own hook can pull a player to. Server tick thread, since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
[ServerOnly, TickThreadOnly]
public static class GrappleAnchors
{
    private static readonly List<GrappleAnchor> Points = [];
    private static IDisposable? _tick;
    private static ulong _next;
    internal static bool Running => _tick != null;
    internal static IAnchorWorld World = new LiveAnchorWorld();

    /// <summary>Adds a free point. Move it with the returned handle. The handler runs as your mod.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GrappleAnchor Add(WorldPosition position, Action<GrappleChange> changed, GrappleAnchorOptions? options = null) =>
        Create(Assembly.GetCallingAssembly(), default, position, changed, options ?? new(), false);

    /// <summary>Follows a captured entity, a joint or a slot. Throws if the body has no current identity, or the joint or the
    /// slot's name cannot be found. A slot the body's animation has not placed yet is no error: read
    /// <see cref="GrappleAnchor.Live"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GrappleAnchor Attach(EntityRef entity, Action<GrappleChange> changed, GrappleAnchorOptions? options = null) =>
        Create(Assembly.GetCallingAssembly(), entity, default, changed, options ?? new(), true);

    /// <summary>A snapshot of your mod's active points, oldest first.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IReadOnlyList<GrappleAnchor> Own()
    {
        if (!ModContext.TryReader("GrappleAnchors.Own", Assembly.GetCallingAssembly(), out var mod) || mod is null) return [];
        Services.RequireTickThread("GrappleAnchors.Own");
        return Points.Where(a => a.Owner == mod).ToArray();
    }

    /// <summary>Whether this session's game supports moving points. Does not test equipment, aim or stamina.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool CanUse(EntityId player)
    {
        if (!ModContext.TryReader("GrappleAnchors.CanUse", Assembly.GetCallingAssembly(), out _)) return false;
        Services.RequireTickThread("GrappleAnchors.CanUse");
        return player.IsPlayer && World.Session(player) != 0;
    }

    internal static bool Valid(WorldPosition p) => Fits(p.X) && Fits(p.Y) && Fits(p.Z);
    private static bool Fits(double x) => x >= int.MinValue && x < -(double)int.MinValue;
    internal static Vector3 Way(WorldPosition from, WorldPosition to) =>
        new((float)(to.X - from.X), (float)(to.Y - from.Y), (float)(to.Z - from.Z));
    internal static WorldPosition Ahead(WorldPosition point, Vector3 velocity, double seconds)
    {
        var way = velocity * (float)seconds;
        WorldPosition p = new(point.X + way.X, point.Y + way.Y, point.Z + way.Z);
        return Valid(p) ? p : point;
    }
    internal static void Check(WorldPosition position)
    {
        if (!Valid(position)) throw new ArgumentOutOfRangeException(nameof(position), "The point must fit a world position.");
    }

    private static GrappleAnchor Create(Assembly caller, EntityRef body, WorldPosition point, Action<GrappleChange> changed,
        GrappleAnchorOptions options, bool attach)
    {
        if (!ModContext.TryCallerOrRetired(attach ? "GrappleAnchors.Attach" : "GrappleAnchors.Add", caller, out var owner, changed))
            return new(0, null, body, point, options, null, null);
        Services.RequireTickThread("GrappleAnchors");
        if (owner is not { Alive: true, Unloading: false } || !Lifecycle.IsServerRunning)
            throw new InvalidOperationException("A grapple point needs a live mod and server world.");
        ArgumentNullException.ThrowIfNull(changed);
        if (!double.IsFinite(options.Range) || options.Range <= 0 || options.Lifetime <= TimeSpan.Zero ||
            !double.IsFinite(options.ArrivalDistance) || options.ArrivalDistance <= 0 ||
            !float.IsFinite(options.Offset.X) || !float.IsFinite(options.Offset.Y) || !float.IsFinite(options.Offset.Z) ||
            options.Slot is { Rest: { } rest } && !RideSeats.ValidateOffset(rest))
            throw new ArgumentOutOfRangeException(nameof(options),
                "Use a positive range, lifetime and arrival distance, a finite offset and a sound place for the slot at rest.");
        var live = true;
        AttachmentOffset? last = null;
        if (attach)
        {
            var spot = AnchorSpot.Of(options);
            if (spot.Slot is { } slot)
            {
                if (options.From.JointName != null)
                    throw new ArgumentException("Use From or Slot, not both.", nameof(options));
                if (World.Knows(slot) == false)
                    throw new ArgumentException($"The game has no slot named '{slot.Name}'.", nameof(options));
            }
            if (!body.HasSerial || World.Locate(body, spot, ref last) is not { } at)
                throw new ArgumentException("The body or joint could not be identified.", nameof(body));
            (point, live) = at;
        }
        else if (options.From.JointName != null || options.Slot != null || options.Offset != default)
            throw new ArgumentException("Only an attached point takes a joint, slot or offset.", nameof(options));
        Check(point);
        if (options.Range > 30)
            SoftLimits.WarnOnce("GrappleAnchors.Range", () => "Grapple point range exceeds the tested 30 m. A distant point may be outside the loaded world.", owner);
        Dictionary<EntityId, ulong>? audience = null;
        if (options.Players != null)
        {
            audience = [];
            foreach (var p in options.Players)
            {
                if (!p.IsPlayer) throw new ArgumentException("An audience must name players.", nameof(options));
                audience[p] = World.Session(p);
            }
        }
        var anchor = new GrappleAnchor(++_next, owner, body, point, options, audience, changed) { Live = live, LastSlot = last };
        if (!Points.Any(a => a.Owner == owner)) owner.Tick.Post += Post;
        Points.Add(anchor);
        owner.UnloadStarting += anchor.Unload;
        _tick ??= ServiceTick.Add("grapple points", Pre);
        return anchor;
    }

    internal static void End(GrappleAnchor a, GrappleChangeKind kind)
    {
        if (a.Owner is not { } owner || !Points.Remove(a)) return;
        owner.UnloadStarting -= a.Unload;
        if (!Points.Any(point => point.Owner == owner)) owner.Tick.Post -= Post;
        var riders = a.Riders.ToArray();
        a.Riders.Clear();
        a.Owner = null;
        var handler = a.Handler;
        a.Handler = null;
        World.Remove(a.Id);
        if (Points.Count == 0 && !World.Draining)
        {
            _tick?.Dispose();
            _tick = null;
        }
        if (owner is { Alive: true, Unloading: false } && handler != null)
            foreach (var (player, rider) in riders)
                ModInvoke.Run(owner, () => handler(new(a, player, rider.Feet, kind)), "a grapple point handler");
    }

    private static void Pre(in TickInfo tick)
    {
        var dt = tick.ClockDeltaTime.TotalSeconds;
        foreach (var a in Points.ToArray())
        {
            if (!a.Active) continue;  // another point's handler ended it
            if (a.World != Lifecycle.ServerSession || !Lifecycle.IsServerRunning) End(a, GrappleChangeKind.Travel);
            else if ((a.Remaining -= dt) <= 0) End(a, GrappleChangeKind.Expired);
            else
            {
                if (!a.Entity.IsNone)
                {
                    if (World.Locate(a.Entity, a.Spot, ref a.LastSlot) is not { } at || !Valid(at.Point))
                    {
                        End(a, GrappleChangeKind.TargetGone);
                        continue;
                    }
                    (a.Position, a.Live) = at;
                    a.Missing = a.Live || a.Spot.Slot is null ? 0 : a.Missing + dt;
                    if (a.Missing >= SlotPatience)
                        foreach (var (p, rider) in a.Riders.ToArray()) Finish(a, p, rider.Feet, GrappleChangeKind.TargetGone);
                    if (!a.Active) continue;
                }
                a.Aimed = a.Position;
                if (dt > 0)
                {
                    a.Velocity = a.Speed.Step(a.Position, dt);
                    // For half a second: an uneven step alone can make a slower body read this fast.
                    a.TooFast = a.Velocity.LengthSquared() > 24.05f * 24.05f ? a.TooFast + dt : 0;
                    if (a.TooFast > .5)
                        SoftLimits.WarnOnce("GrappleAnchors.Speed", () => "A grapple point is moving faster than the tested 24 m/s. The game pulls at about 30 m/s, so a player may never catch up.", a.Owner);
                }
            }
        }
        if (_tick == null || World.Prepare(Points) || Points.Count != 0) return;
        _tick?.Dispose();
        _tick = null;
    }

    private static ulong _postStep;
    private static long _postWorld = -1;
    private static void Post(in TickInfo tick)
    {
        if (_postStep == tick.Step && _postWorld == Lifecycle.ServerSession) return;
        (_postStep, _postWorld) = (tick.Step, Lifecycle.ServerSession);
        foreach (var a in Points.ToArray())
        {
            foreach (var (p, rider) in a.Riders.ToArray())
                if (World.Session(p) != rider.Session)
                    Finish(a, p, rider.Feet, GrappleChangeKind.Disconnected);
            var seen = World.Observe(a.Id);
            // The movement of this step is done. Where is the body now? One that went away meanwhile ends before the next step.
            if (!a.Entity.IsNone && seen.Count != 0 && World.Locate(a.Entity, a.Spot, ref a.LastSlot) is { } now && Valid(now.Point))
                (a.Position, a.Live) = now;
            foreach (var observation in seen)
            {
                if (!a.Active) break;
                var (player, session, feet, why) = observation;
                if (session == 0 || World.Session(player) != session) continue;
                if (why is { } end) Finish(a, player, feet ?? a.Riders.GetValueOrDefault(player).Feet, end);
                else if (feet is { } at)
                {
                    var first = !a.Riders.ContainsKey(player);
                    a.Riders[player] = (session, at);
                    if (first) a.Tell(player, at, GrappleChangeKind.Held);
                    if (a.Active && a.Reached(at))
                        Finish(a, player, at, GrappleChangeKind.Arrived);
                }
            }
        }
    }

    // Seconds a pull goes on to the last place of a slot that cannot be read.
    internal const double SlotPatience = .5;
    private static void Finish(GrappleAnchor a, EntityId player, WorldPosition feet, GrappleChangeKind kind)
    {
        if (!a.Riders.Remove(player)) return;
        World.Release(player, a.Id);
        a.Tell(player, feet, kind);
    }
}

// Feet: null when they can't be read any more, which only an end has.
internal readonly record struct AnchorObservation(EntityId Player, ulong Session, WorldPosition? Feet, GrappleChangeKind? End);

/// <summary>What of a body a point is on. A slot is never answered with the rest pose.</summary>
internal readonly record struct AnchorSpot(OfferOrigin From, RideSlot? Slot, Vector3 Offset)
{
    internal static AnchorSpot Of(GrappleAnchorOptions o) => new(o.From, o.Slot, o.Offset);

    /// <summary>The point in the slot's own frame, in metres.</summary>
    internal Vector3 InSlot => Slot is { Rest: { } rest }
        ? RidePlaces.Compose(RidePlaces.Inverse(rest), new(Offset, Quaternion.Identity)).Position : Offset;

    internal WorldPosition At(WorldPosition root, Quaternion turn, AttachmentOffset slot)
    {
        var place = Vector3.Transform(slot.Position + Vector3.Transform(InSlot, slot.Orientation), turn);
        return new(root.X + place.X, root.Y + place.Y, root.Z + place.Z);
    }
}

/// <summary>A point on a body, and whether it was read there or is the best there is.</summary>
internal readonly record struct AnchorPlace(WorldPosition Point, bool Live);

internal interface IAnchorWorld
{
    ulong Session(EntityId player);
    /// <summary>False: the game has no such slot. Null: nobody can say on this build.</summary>
    bool? Knows(RideSlot slot);
    /// <summary>Null: the body or its joint is gone. <paramref name="last"/> keeps where a slot was read last.</summary>
    AnchorPlace? Locate(EntityRef body, AnchorSpot spot, ref AttachmentOffset? last);
    bool Draining { get; }
    bool Prepare(IReadOnlyList<GrappleAnchor> anchors);
    IReadOnlyList<AnchorObservation> Observe(ulong id);
    void Release(EntityId player, ulong id);
    void Remove(ulong id);
}
