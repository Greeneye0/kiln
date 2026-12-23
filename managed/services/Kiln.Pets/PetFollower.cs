// SPDX-License-Identifier: MIT
// Package 4 (19d §4.3 modes, §4.3a): a live pet's movement. Follow walks the body along walk-only routes kiln.queries
// finds (QueryInput) or lets the game's own guard keep it near (EngineGuard); Stay holds it with zero input; Attack hands
// the body to the game's AI under the PetCombat lease with the target preferred. Every write is checked against the
// broker's authority right before it (Pending, Preempted: nothing is written). A far or stuck pet is put next to its owner
// on validated ground when its definition allows catch-up, else it stops; never while the owner is in the air. A search or a
// request that failed waits before the next one. Never a fly, jump, swim or door segment. A route answers some steps after
// it was asked for: it is entered where the body has got to meanwhile, not at its start; one the body is not on is asked again.
using System.Numerics;

namespace Kiln;

/// <summary>A route the follower may walk: walk-only points from the body to the owner.</summary>
internal sealed record PetRoute(IReadOnlyList<WorldPosition> Points);

/// <summary>What the follower asks of the engine (GamePetMover in a game; a fake in tests).</summary>
internal interface IPetMover
{
    /// <summary>The broker's authority for the body's input now (checked right before each write).</summary>
    bool CanDrive(PetBody body);
    /// <summary>The body may be put next to its owner: it is driven, or its base lease waits for somebody near it.</summary>
    bool CanPut(PetBody body) => CanDrive(body);
    /// <summary>The PetCombat lease is the body's Active winner.</summary>
    bool Fighting(PetBody body);
    WorldPosition? Position(PetBody body);
    /// <summary>Writes the body's input (move direction, look direction, speed 0 stop / 2 walk / 3 run).</summary>
    void Write(PetBody body, Vector3 move, Vector3 look, uint speed);
    /// <summary>Asks for a walk-only route; null when no request could be made now (the budget, the service).</summary>
    object? RequestPath(PetBody body, WorldPosition from, WorldPosition to, PetClearanceProfile clearance);
    /// <summary>A request's state: null while pending; a route or a refusal once it ended.</summary>
    (PetRoute? Route, string? Refusal)? PollPath(object request);
    void CancelPath(object request);
    /// <summary>Puts the body at <paramref name="to"/> (exactly, no ground search: the spot was validated).</summary>
    bool Teleport(PetBody body, WorldPosition to);
    /// <summary>A validated spot near <paramref name="near"/>; the owner and the pet itself never count as in the way.</summary>
    WorldPosition? SafeGround(WorldPosition near, double min, double max, PetDefinition def, EntityId owner, EntityId pet, PlacementSearch? search = null);
    /// <summary>The game's guard keeps the body near the entity (EngineGuard).</summary>
    void Guard(PetBody body, EntityId owner);
    /// <summary>The game's AI attacks the target (PetCombat: the target preferred, threat added).</summary>
    void Attack(PetBody body, EntityId target);
    /// <summary>The target is still there and alive.</summary>
    bool TargetAlive(EntityRef target);
    /// <summary>What the game says of the owner's feet (its mount's in a ride seat); the follower believes it only while the
    /// owner moves as one in the air does (<see cref="PetFollower.HoverSeconds"/>).</summary>
    OwnerAir AirOf(EntityId owner);
}

/// <summary>An owner's state: on the ground (also swimming, climbing, unknown), falling (the game's word for every body that
/// stands on nothing, a seated one too), or gliding or flying.</summary>
internal enum OwnerAir { No, Falls, Flies }

internal sealed class PetFollower
{
    internal const uint Stop = 0, Walk = 2, Run = 3;
    internal const int MaxInFlight = 4;
    internal const double ReplanMeters = 2, MaxSeparation = 160, SettleSeconds = 0.5, SettleMeters = 1, CatchUpGiveUpSeconds = 5;
    private static int _inFlight;

    private object? _ticket;
    private PetRoute? _route;
    private int _wp;
    private WorldPosition _askedFrom, _seenAt;   // where the body was at the request under way, and where it was counted last
    private double _walked;                      // the metres it went since that request, up to _seenAt
    private int _off;                            // answers in a row that were not taken: the body was not on their way
    private WorldPosition _routeTarget;
    private double _routeAt = double.NegativeInfinity;
    private double _progressAt;
    private WorldPosition? _progressFrom;
    private double _noRouteSince = double.NaN;
    private bool _guardSent;
    private EntityRef _attacking;
    private (WorldPosition To, double At)? _catchUp;
    private double _catchUpBlockedUntil = double.NegativeInfinity;
    private readonly PlacementSearch _search = new();   // a catch-up's look for the ground, over steps
    internal const double CatchUpBackoffSeconds = 10;
    /// <summary>The wait after a failed search or request (no safe ground, a refused teleport, no route) before the next one:
    /// each is world work, never repeated every step.</summary>
    internal const double RetrySeconds = 1;
    /// <summary>The wait after a path request that was not taken (this step's budget, the service): no answer about the way.</summary>
    internal const double RequestRetrySeconds = 0.25;
    /// <summary>How far from a piece of a route, sideways and in height, a body still stands on it; another floor is farther.</summary>
    internal const double BesideRouteMeters = 1.5;
    /// <summary>How much farther along a route than it walked since the request a body's place on it may be.</summary>
    internal const double RouteSlackMeters = 1;
    /// <summary>A route's point this near is passed.</summary>
    internal const double PassedMeters = 0.5;
    /// <summary>What the body moves while a request is under way counts in lengths of this: shaking against a wall is no way
    /// walked.</summary>
    internal const double WalkedMeters = 0.25;
    /// <summary>A body this far from where it was counted last was put there (a teleport) or fell, it did not walk: the way
    /// asked for from the old place is no use.</summary>
    internal const double PutMeters = 5;
    private double _routeRetryAt = double.NegativeInfinity;
    private double _requestRetryAt = double.NegativeInfinity;
    private string? _routeRefusal;
    private bool _stopped;

    /// <summary>The most one step counts toward the stuck and no-route times: a server stall (a long save, a loaded host)
    /// moves nothing and tries nothing, so a step that took longer is no more stuck time than this.</summary>
    internal const double MaxStepSeconds = 0.25;
    private double _lastNow = double.NaN;
    private double _tried;   // game seconds the pet could act in (each step at most MaxStepSeconds)

    /// <summary>An owner whose state says "in the air" but who has not moved <see cref="HoverMeters"/> for this long is
    /// hovering, seated or held, not on the way to a landing: the pet is caught up (where there is ground) instead of waiting
    /// for a landing that may never come. One who falls has to lose or gain height: a body seated on something that drives
    /// over level ground "falls" all the way.</summary>
    internal const double HoverSeconds = 3;
    internal const double HoverMeters = 2;
    /// <summary>How near its hovering owner (flat) a pet that was caught up counts as there.</summary>
    internal const double BesideMeters = 6;
    private const string InAirText = "OwnerInAir: no catch-up while the owner is in the air";
    private OwnerAir _air;
    private WorldPosition _airFrom;
    private double _airSince, _airAsked = double.NegativeInfinity;
    private bool _inAir;
    private WorldPosition? _caughtUpTo;   // where the owner was at the last catch-up

    /// <summary>Why following is limited now (ClearanceMappingUnverified, no route, ...); null when it walks.</summary>
    public string? Limited { get; private set; }
    /// <summary>Catch-ups done (tests and logs).</summary>
    public int CatchUps { get; private set; }
    /// <summary>The attack target ended (gone or dead): the roster puts the pet back on Follow.</summary>
    public bool TargetEnded { get; private set; }
    /// <summary>The pet's target may still be attacked: asked once, when the attack starts (the order may be minutes old by
    /// then). Null: it may.</summary>
    internal Func<PetRecord, bool>? MayAttack { get; init; }

    internal static void ResetForTests() => _inFlight = 0;

    public void Forget(IPetMover m)
    {
        if (_ticket is { } t)
        {
            _ticket = null;
            _inFlight = Math.Max(0, _inFlight - 1);
            m.CancelPath(t);
        }
    }

    public void Step(PetRecord p, PetDefinition def, PetOwner owner, IPetMover m, double now)
    {
        if (p.Body is not { } body) return;
        var step = double.IsNaN(_lastNow) ? 0 : Math.Clamp(now - _lastNow, 0, MaxStepSeconds);
        _tried += step;
        _lastNow = now;
        TargetEnded = false;
        if (def.Movement.Mode == PetMovementMode.Brain)
        {
            Brain(p, def, owner, m, now, body);
            return;
        }
        if (p.Order == PetOrder.Attack)
        {
            Forget(m);
            // a walk stops here (its input would stay on while the attack waits), and its way is no use after the fight
            if (_route is not null) Halt(body, m);
            _route = null;
            _off = 0;
            // the target first: an attack also ends while it waits for its body (PetControl) or for the lease to win
            if (!m.TargetAlive(p.Target))
            {
                TargetEnded = true;
                _attacking = EntityRef.None;
                return;
            }
            if (!m.Fighting(body)) return;   // waiting for its body, or admitted and not yet the winner
            if (_attacking != p.Target)
            {
                if (MayAttack?.Invoke(p) == false)
                {
                    TargetEnded = true;
                    return;
                }
                m.Attack(body, p.Target.Id);
                _attacking = p.Target;
            }
            return;
        }
        _attacking = EntityRef.None;
        var at = m.Position(body);
        if (at is null) return;
        if (_catchUp is { } c)
        {
            Settle(body, at.Value, c, m, now);
            return;
        }
        var distance = at.Value.DistanceTo(owner.Position);
        if (p.Order == PetOrder.Stay)
        {
            Forget(m);
            _route = null;   // the next Follow may be another way
            _off = 0;
            Halt(body, m);
            return;
        }
        if (def.Movement.Mode == PetMovementMode.EngineGuard)
        {
            // the game's guard walks it (AI on, SteeringAgent back): Kiln writes no input, only catches up when it is far
            if (!_guardSent && m.CanDrive(body))
            {
                m.Guard(body, owner.Entity.Id);
                _guardSent = true;
            }
            if (def.Movement.AllowCatchUp && distance > def.Movement.CatchUpDistance) CatchUp(body, at.Value, owner, def, m, now);
            else Limited = null;
            return;
        }
        if (def.Movement.AllowCatchUp && distance > def.Movement.CatchUpDistance)
        {
            CatchUp(body, at.Value, owner, def, m, now);   // also a body whose lease waits for somebody near it
            return;
        }
        if (!m.CanDrive(body)) return;   // Pending, or Preempted by a rider: never a write without authority
        if (distance <= def.Movement.FollowDistance)
        {
            Arrived(body, m, now, at.Value);
            return;
        }
        var clearance = PetClearance.For(def, out var unverified);
        if (clearance is null)
        {
            // 19d §4.3a: no measured clearance for this creature at this scale and body: no route is walked (catch-up only)
            Limited = unverified;
            Halt(body, m);
            return;
        }
        Limited = null;
        Plan(body, at.Value, owner, clearance, def, m, now);
        if (_route is null)
        {
            Halt(body, m);
            if (double.IsNaN(_noRouteSince)) _noRouteSince = _tried;
            else if (InAir(owner, m)) _noRouteSince += step;   // no route to an owner in the air: that time does not count
            if (def.Movement.AllowCatchUp && _tried - _noRouteSince >= def.Movement.StuckSeconds) CatchUp(body, at.Value, owner, def, m, now);
            return;
        }
        _noRouteSince = double.NaN;
        Advance(body, at.Value, distance, def, m, now, owner);
    }

    // PetMovementMode.Brain: the creature's brain moves it (it reads the order); Kiln writes no input of its own, only puts a
    // far pet next to its owner when the definition allows catch-up (never while it stays), and ends an attack whose
    // target is gone
    private void Brain(PetRecord p, PetDefinition def, PetOwner owner, IPetMover m, double now, PetBody body)
    {
        Forget(m);
        _route = null;
        _attacking = EntityRef.None;
        if (p.Order == PetOrder.Attack && !m.TargetAlive(p.Target))
        {
            TargetEnded = true;
            return;
        }
        var at = m.Position(body);
        if (at is null) return;
        if (_catchUp is { } c)
        {
            Settle(body, at.Value, c, m, now);
            return;
        }
        if (p.Order != PetOrder.Stay && def.Movement.AllowCatchUp && at.Value.DistanceTo(owner.Position) > def.Movement.CatchUpDistance)
            CatchUp(body, at.Value, owner, def, m, now);
        else Limited = null;
    }

    private void Arrived(PetBody body, IPetMover m, double now, WorldPosition at)
    {
        Forget(m);
        _route = null;
        _off = 0;
        Limited = null;
        _noRouteSince = double.NaN;
        _routeRetryAt = double.NegativeInfinity;
        _progressFrom = at;
        _progressAt = _tried;
        Halt(body, m);
    }

    private void Halt(PetBody body, IPetMover m)
    {
        if (!m.CanDrive(body)) return;
        m.Write(body, Vector3.Zero, Vector3.Zero, Stop);
        _stopped = true;
    }

    private void Plan(PetBody body, WorldPosition from, PetOwner owner, PetClearanceProfile clearance, PetDefinition def, IPetMover m, double now)
    {
        if (_ticket is not null && _seenAt.DistanceTo(from) > PutMeters)
        {
            Forget(m);
            _route = null;
        }
        if (_ticket is { } t)
        {
            if (Flat(_seenAt, from) is var went and >= WalkedMeters)
            {
                _walked += went;
                _seenAt = from;
            }
            if (m.PollPath(t) is not { } done) return;
            _ticket = null;
            _inFlight = Math.Max(0, _inFlight - 1);
            Limited = _routeRefusal = done.Refusal;
            if (done.Route is { Points.Count: > 0 } r)
            {
                _routeRetryAt = double.NegativeInfinity;
                Take(r, from, owner.Position);
                return;
            }
            _route = null;
            _routeRetryAt = now + RetrySeconds;
            return;
        }
        var moved = owner.Position.DistanceTo(_routeTarget) > ReplanMeters;
        var stale = _route is null || moved || now - _routeAt >= def.Movement.RepathSeconds;
        if (!stale || _inFlight >= MaxInFlight) return;
        if (from.DistanceTo(owner.Position) > MaxSeparation) return;   // farther than a request's cap: catch-up decides
        // after a refusal: again in RetrySeconds, sooner only when an owner on the ground has walked on
        if (now < _routeRetryAt && !(moved && !InAir(owner, m)))
        {
            Limited = _routeRefusal;
            return;
        }
        if (now < _requestRetryAt) return;
        var ticket = m.RequestPath(body, from, owner.Position, clearance);
        if (ticket is null)
        {
            _requestRetryAt = now + RequestRetrySeconds;
            return;
        }
        _ticket = ticket;
        _inFlight++;
        _askedFrom = _seenAt = from;
        _walked = 0;
        _routeTarget = owner.Position;
        _routeAt = now;
    }

    // the answer of the request made at _askedFrom, for a body that is at `at` now
    private void Take(PetRoute route, WorldPosition at, WorldPosition owner)
    {
        var points = route.Points;
        var entry = Entry(points, _askedFrom, at, _walked + Flat(_seenAt, at));
        if (entry < 0 || entry >= points.Count)
        {
            // the body is beside none of it, or past its end: its start or its end is walked to when the body is still about where
            // it asked, or when that is nearer the owner
            var stayed = entry < 0 && at.DistanceTo(_askedFrom) <= BesideRouteMeters;
            entry = entry < 0 ? 0 : points.Count - 1;
            if (!stayed && _off < 2 && points[entry].DistanceTo(owner) >= at.DistanceTo(owner))
            {
                // else that is the way back: once the pet goes on along the route it has, when that leads to the owner, and asks
                // again from here; the next time it stands and asks. A pet that stood is on the way it asked for, and a third
                // answer is taken as it is, so this never goes on
                if (_off++ == 0 && _route is not null && Ahead(at) && Towards(_route.Points[_wp], at, owner)) _routeAt = double.NegativeInfinity;
                else
                {
                    _off = 2;
                    _route = null;
                }
                return;
            }
        }
        _off = 0;
        _route = route;
        _wp = entry;
    }

    private static bool Towards(WorldPosition point, WorldPosition at, WorldPosition owner) =>
        (point.X - at.X) * (owner.X - at.X) + (point.Z - at.Z) * (owner.Z - at.Z) > 0;

    /// <summary>The first point to walk to on the answer of a request made at <paramref name="asked"/>, for a body now at
    /// <paramref name="at"/> that went <paramref name="walked"/> metres since. The body stands on the nearest piece (from one
    /// point to the next, the first from <paramref name="asked"/>) that it is past the start of, is beside (sideways and in
    /// height) and could have walked to: the point is that piece's end. Beside the route's start it stands on the first piece.
    /// -1: it is beside none. <c>points.Count</c>: it is past the route's end, nothing of it is ahead.</summary>
    internal static int Entry(IReadOnlyList<WorldPosition> points, WorldPosition asked, WorldPosition at, double walked)
    {
        var limit = walked + RouteSlackMeters;
        var start = asked;
        double along = 0, nearest = double.PositiveInfinity;
        var entry = -1;
        var past = false;
        for (var i = 0; i < points.Count && along <= limit; i++)
        {
            var end = points[i];
            var length = Flat(start, end);
            // no piece: a point on the one before it, and a first point that is as good as where the body was
            if (length >= (i == 0 && points.Count > 1 ? PassedMeters : 0.05))
            {
                double dx = end.X - start.X, dz = end.Z - start.Z;
                var t = ((at.X - start.X) * dx + (at.Z - start.Z) * dz) / (length * length);
                var on = Math.Clamp(t, 0, 1);
                var y = start.Y + (end.Y - start.Y) * on;
                var side = Flat(at, new WorldPosition(start.X + dx * on, y, start.Z + dz * on));
                var up = Math.Abs(at.Y - y);
                var off = Math.Sqrt(side * side + up * up);
                // of two as near (where they join), the later
                if ((t > 0 || along < PassedMeters) && side <= BesideRouteMeters && up <= BesideRouteMeters && off <= nearest && along + length * on <= limit)
                    (entry, nearest) = (i, off);
                // past the end of the last piece, beside its line, and on no other piece
                var line = Math.Abs((at.X - start.X) * dz - (at.Z - start.Z) * dx) / length;
                past = t > 1 && along + length <= limit && line <= BesideRouteMeters && up <= BesideRouteMeters && Math.Sqrt(line * line + up * up) <= nearest;
            }
            along += length;
            start = end;
        }
        return past && along <= limit ? points.Count : entry;
    }

    // passes over the points of the route the body is at; false: none is left
    private bool Ahead(WorldPosition at)
    {
        var points = _route!.Points;
        while (_wp < points.Count && Flat(points[_wp], at) < PassedMeters) _wp++;
        return _wp < points.Count;
    }

    private void Advance(PetBody body, WorldPosition at, double distance, PetDefinition def, IPetMover m, double now, PetOwner owner)
    {
        if (!Ahead(at))
        {
            Halt(body, m);
            _route = null;
            return;
        }
        var target = _route!.Points[_wp];
        var dir = new Vector3((float)(target.X - at.X), 0, (float)(target.Z - at.Z));
        if (dir.LengthSquared() < 1e-6f)
        {
            Halt(body, m);
            return;
        }
        dir = Vector3.Normalize(dir);
        if (!m.CanDrive(body)) return;
        m.Write(body, dir, dir, distance > def.Movement.RunDistance ? Run : Walk);
        if (_stopped || _progressFrom is null)
        {
            _progressFrom = at;
            _progressAt = _tried;
            _stopped = false;
        }
        else if (at.DistanceTo(_progressFrom.Value) >= 0.25)
        {
            _progressFrom = at;
            _progressAt = _tried;
        }
        else if (_tried - _progressAt >= def.Movement.StuckSeconds)
        {
            // no progress for StuckSeconds while walking: catch up when allowed, else stop and wait. An owner in a jump just now
            // only puts it off to their landing: the pet has been stuck long enough
            if (def.Movement.AllowCatchUp && InAir(owner, m))
            {
                Limited = InAirText;
                return;
            }
            _progressFrom = null;
            if (def.Movement.AllowCatchUp) CatchUp(body, at, owner, def, m, now);
            else
            {
                Halt(body, m);
                _route = null;
                Limited = "Stuck: no progress; catch-up is off for this pet";
            }
        }
    }

    /// <summary>The owner is on the way through the air (once a step at most). The state alone is not enough: see
    /// <see cref="HoverSeconds"/>.</summary>
    private bool InAir(PetOwner owner, IPetMover m)
    {
        if (_airAsked == _tried) return _inAir;
        var air = m.AirOf(owner.Entity.Id);
        var gap = _tried - _airAsked > 2 * MaxStepSeconds;   // not asked for a while: what was seen then says nothing now
        _airAsked = _tried;
        if (air == OwnerAir.No)
        {
            _air = air;
            return _inAir = false;
        }
        var moved = air == OwnerAir.Falls ? Math.Abs(owner.Position.Y - _airFrom.Y) : owner.Position.DistanceTo(_airFrom);
        if (gap || air != _air || moved > HoverMeters)
        {
            _air = air;
            _airFrom = owner.Position;
            _airSince = _tried;
        }
        return _inAir = _tried - _airSince < HoverSeconds;
    }

    private void CatchUp(PetBody body, WorldPosition at, PetOwner owner, PetDefinition def, IPetMover m, double now)
    {
        // a teleport moves the body: only with the broker's authority (never while a rider's lease preempts the pet's, nor
        // while its base lease is Pending, but for one that waits for somebody near the body: that is how it gets there),
        // checked right before it like every input write
        if (!m.CanPut(body)) return;
        // a near pet's request goes on through every wait below (canceled each step it would be asked again each step, and a way
        // that opened would never be heard of); a far one walks no route
        if (at.DistanceTo(owner.Position) > def.Movement.CatchUpDistance) Forget(m);
        // one who hovers over the same place is not caught up to twice: the pet is as near as the ground lets it be
        if (InAir(owner, m) || (_air != OwnerAir.No && _caughtUpTo is { } last && last.DistanceTo(owner.Position) <= HoverMeters && Flat(at, owner.Position) <= BesideMeters))
        {
            // the pet waits on the ground and is caught up once the owner is down or hovers; a brain's or the guard's walk goes on
            if (def.Movement.Mode == PetMovementMode.QueryInput)
            {
                _route = null;
                Halt(body, m);
            }
            Limited = InAirText;
            return;
        }
        _route = null;
        Halt(body, m);
        if (now < _catchUpBlockedUntil) return;   // the last try failed or did not settle: wait before another checked one
        if (now > _search.Until + PetRoster.LookForGroundSeconds) _search.Restart();   // left over from a catch-up given up
        var spot = m.SafeGround(owner.Position, 2, 4, def, owner.Entity.Id, body.Entity.Id, _search);
        if (!PetRoster.Looked(_search, now, ref spot, out var notLooked, waitNotLoaded: false)) return;   // the step's queries were used up: on next step
        if (spot is null)
        {
            _catchUpBlockedUntil = now + RetrySeconds;
            Limited = notLooked ?? "NoSafeGround: no validated spot near the owner to catch up to";
            return;
        }
        if (!m.Teleport(body, spot.Value))
        {
            _catchUpBlockedUntil = now + RetrySeconds;
            Limited = "CatchUpRefused: the teleport was refused";
            return;
        }
        Forget(m);
        _catchUp = (spot.Value, now);
        _caughtUpTo = owner.Position;
        CatchUps++;
    }

    private void Settle(PetBody body, WorldPosition at, (WorldPosition To, double At) c, IPetMover m, double now)
    {
        Halt(body, m);
        if (now - c.At < SettleSeconds) return;
        if (at.DistanceTo(c.To) <= SettleMeters)
        {
            _catchUp = null;
            Limited = null;
            _noRouteSince = double.NaN;   // beside its owner: only a new stretch without a route counts
            _routeRetryAt = double.NegativeInfinity;
            _progressFrom = at;
            _progressAt = _tried;
            return;
        }
        if (now - c.At >= CatchUpGiveUpSeconds)
        {
            // it did not settle where it was put: stop and wait (never an unchecked second jump)
            _catchUp = null;
            _catchUpBlockedUntil = now + CatchUpBackoffSeconds;
            Limited = "CatchUpUnsettled: the body did not settle at the catch-up spot";
        }
    }

    private static double Flat(WorldPosition a, WorldPosition b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
}
