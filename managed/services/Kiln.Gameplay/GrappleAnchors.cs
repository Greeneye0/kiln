// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Settings for a collisionless pull-self point. Since 1.0.</summary>
public sealed class GrappleAnchorOptions
{
    /// <summary>Maximum distance in metres to start a shot. An ongoing pull may go farther.</summary>
    public double Range { get; init; } = 30;
    /// <summary>Time in the server's game clock. Null keeps it until removed, lost or unloaded.</summary>
    public TimeSpan? Lifetime { get; init; }
    /// <summary>Only these current player sessions. Null allows everyone whose game supports the point.</summary>
    public IReadOnlyList<EntityId>? Players { get; init; }
    /// <summary>On an entity, a named joint or, by default, the entity root.</summary>
    public OfferOrigin From { get; init; }
    /// <summary>On an entity, metres from the root or joint along the entity's axes.</summary>
    public Vector3 Offset { get; init; }
}

/// <summary>One hook taking hold, arriving or ending without arrival. Since 1.0.</summary>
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
    /// <summary>The entity or joint went away.</summary>
    TargetGone,
    /// <summary>The point ran out of time.</summary>
    Expired,
    /// <summary>The owner removed the point.</summary>
    Removed,
}

/// <summary>A change for one player at one point, on the server tick thread. Since 1.0.</summary>
public sealed class GrappleChange
{
    internal GrappleChange(GrappleAnchor anchor, EntityId player, WorldPosition position, GrappleChangeKind kind) =>
        (Anchor, Player, Position, Kind) = (anchor, player, position, kind);

    /// <summary>The point that owns this pull.</summary>
    public GrappleAnchor Anchor { get; }
    /// <summary>The player in the session that took hold.</summary>
    public EntityId Player { get; }
    /// <summary>The player's feet on this step, or their last known position on loss.</summary>
    public WorldPosition Position { get; }
    /// <summary>What happened, including the reason for an early end.</summary>
    public GrappleChangeKind Kind { get; }
    /// <summary>A short name for logs.</summary>
    public string DisplayName => $"{Anchor.DisplayName}, player {Player}: {Kind}";
}

/// <summary>An owned pull-self point. Use on the server tick thread. Since 1.0.</summary>
[ServerOnly, TickThreadOnly]
public sealed class GrappleAnchor : IDisposable
{
    internal readonly ulong Id;
    internal ModContext? Owner;
    internal Action<GrappleChange>? Handler;
    internal readonly Dictionary<EntityId, ulong>? Audience;
    internal readonly Dictionary<EntityId, (ulong Session, WorldPosition Feet)> Riders = [];
    internal readonly long World = Lifecycle.ServerSession;
    internal readonly OfferOrigin From;
    internal readonly Vector3 Offset;
    internal double Remaining;
    internal Vector3 Velocity;
    internal WorldPosition Previous;

    internal GrappleAnchor(ulong id, ModContext? owner, EntityRef body, WorldPosition point,
        GrappleAnchorOptions options, Dictionary<EntityId, ulong>? audience, Action<GrappleChange>? handler)
    {
        Id = id;
        Owner = owner;
        Entity = body;
        Position = Previous = point;
        Range = options.Range;
        Remaining = options.Lifetime?.TotalSeconds ?? double.PositiveInfinity;
        From = options.From;
        Offset = options.Offset;
        Audience = audience;
        Handler = handler;
    }

    /// <summary>True while this point is registered.</summary>
    public bool Active => Owner is not null;
    /// <summary>The attached body, or none for a free point.</summary>
    public EntityRef Entity { get; }
    /// <summary>Current world point in metres.</summary>
    public WorldPosition Position { get; internal set; }
    /// <summary>The starting range in metres.</summary>
    public double Range { get; }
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
        Active && session != 0 && (Audience is null || Audience.GetValueOrDefault(player) == session) &&
        feet.DistanceTo(Position) <= Range;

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

/// <summary>Points the game's own hook can pull a player to. Server tick thread, since 1.0.</summary>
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

    /// <summary>Follows a captured entity or a joint. Throws if the body has no current identity or the joint cannot be found.</summary>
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
            !float.IsFinite(options.Offset.X) || !float.IsFinite(options.Offset.Y) || !float.IsFinite(options.Offset.Z))
            throw new ArgumentOutOfRangeException(nameof(options), "Use a positive range and lifetime and a finite offset.");
        if (attach)
        {
            if (!body.HasSerial || World.Locate(body, options.From, options.Offset) is not { } at)
                throw new ArgumentException("The body or joint could not be identified.", nameof(body));
            point = at;
        }
        else if (options.From.JointName != null || options.Offset != default)
            throw new ArgumentException("Only an attached point takes a joint or offset.", nameof(options));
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
        var anchor = new GrappleAnchor(++_next, owner, body, point, options, audience, changed);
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
            if (a.World != Lifecycle.ServerSession || !Lifecycle.IsServerRunning) End(a, GrappleChangeKind.Travel);
            else if ((a.Remaining -= dt) <= 0) End(a, GrappleChangeKind.Expired);
            else
            {
                if (!a.Entity.IsNone)
                {
                    if (World.Locate(a.Entity, a.From, a.Offset) is not { } at || !Valid(at))
                    {
                        End(a, GrappleChangeKind.TargetGone);
                        continue;
                    }
                    a.Position = at;
                }
                if (dt > 0)
                {
                    a.Velocity = (a.Position.ToVector3() - a.Previous.ToVector3()) / (float)dt;
                    a.Previous = a.Position;
                    if (a.Velocity.LengthSquared() > 12.01f * 12.01f)
                        SoftLimits.WarnOnce("GrappleAnchors.Speed", () => "A grapple point is moving faster than the tested 12 m/s. The rope may miss on turns.", a.Owner);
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
            var target = a.Position;
            foreach (var observation in World.Observe(a.Id))
            {
                if (!a.Active) break;
                var (player, session, feet, why) = observation;
                if (session == 0 || World.Session(player) != session) continue;
                if (why is { } end) Finish(a, player, feet, end);
                else
                {
                    var first = !a.Riders.ContainsKey(player);
                    a.Riders[player] = (session, feet);
                    if (first) a.Tell(player, feet, GrappleChangeKind.Held);
                    if (a.Active && feet.DistanceTo(target) <= Arrival)
                        Finish(a, player, feet, GrappleChangeKind.Arrived);
                }
            }
        }
    }

    internal const double Arrival = 1;
    private static void Finish(GrappleAnchor a, EntityId player, WorldPosition feet, GrappleChangeKind kind)
    {
        if (!a.Riders.Remove(player)) return;
        World.Release(player, a.Id);
        a.Tell(player, feet, kind);
    }
}

internal readonly record struct AnchorObservation(EntityId Player, ulong Session, WorldPosition Feet, GrappleChangeKind? End);

internal interface IAnchorWorld
{
    ulong Session(EntityId player);
    WorldPosition? Locate(EntityRef body, OfferOrigin origin, Vector3 offset);
    bool Draining { get; }
    bool Prepare(IReadOnlyList<GrappleAnchor> anchors);
    IReadOnlyList<AnchorObservation> Observe(ulong id);
    void Release(EntityId player, ulong id);
    void Remove(ulong id);
}
