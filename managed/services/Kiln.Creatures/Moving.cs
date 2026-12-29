// SPDX-License-Identifier: MIT
// CreatureRef.MoveAlong (since 1.0, kiln#511): an enemy walks along 1 to 16 points. This file has the public shapes and the
// rules, without the game (MovingGame.cs gives them the services). The rules are kiln-emf's enemy_move
// (native/plugins/emf/src/orders_model.cpp), which has been in the game since 0.2.0-dev.31.13:
//  - a move holds an EngineGuard lease of kiln.creature_control (the AI stays on); nothing is sent unless it is Active;
//  - the game's own guard order on a hidden waypoint at the next point walks the creature there;
//  - it ends as arrived, stuck, timed out, gone or cancelled, with the guard it had before given back, or its home there.
namespace Kiln;

/// <summary>What a creature does with a fight while it moves (<see cref="MoveAlongOptions.Fights"/>). Since 1.0.</summary>
public enum MoveFights
{
    /// <summary>It may fight on the way, as the game has it, and walks on afterwards.</summary>
    OnTheWay = 0,

    /// <summary>It lets go of every target while it walks. After its arrival the game's own AI looks for one again.</summary>
    Drop = 1,

    /// <summary>As <see cref="Drop"/>. When the walk ends as <see cref="MoveEnd.Arrived"/>, <see cref="MoveEnd.Stuck"/> or
    /// <see cref="MoveEnd.TimedOut"/>, it tries to fight its original target again if that is still there and alive and the
    /// move still controls the creature. It holds the target and threat until the fight lasts one second, for at most five
    /// seconds. <see cref="CreatureMove.Completion"/> comes after that and still says how the walk ended, even if the fight
    /// never starts.</summary>
    Resume = 2,
}

/// <summary>How a move ended (<see cref="CreatureMove.Completion"/>). Since 1.0.</summary>
public enum MoveEnd
{
    /// <summary>It reached the last point.</summary>
    Arrived = 0,

    /// <summary>It came no nearer for <see cref="MoveAlongOptions.StuckAfter"/>, or the game would not take the order.</summary>
    Stuck = 1,

    /// <summary><see cref="MoveAlongOptions.TimeLimit"/> ran out.</summary>
    TimedOut = 2,

    /// <summary>The creature died or is gone.</summary>
    Gone = 3,

    /// <summary>The mod cancelled or replaced its order, the creature became an excluded ally, the mod unloaded or
    /// the world ended.</summary>
    Cancelled = 4,
}

/// <summary>How <see cref="CreatureRef.MoveAlong"/> moves a creature. Since 1.0.</summary>
public sealed record MoveAlongOptions
{
    /// <summary>The defaults below.</summary>
    public static readonly MoveAlongOptions Default = new();

    /// <summary>How near a point counts as reached, in metres (0.5 to 50, default 2). The game stops a guard a few metres
    /// short of what it guards, so a creature that stands there has arrived too.</summary>
    public double Arrive { get; init; } = 2;

    /// <summary>The longest the walk may take (up to 1 hour); zero, the default: no limit. The return to the fight with
    /// <see cref="MoveFights.Resume"/> comes on top, at most 5 seconds.</summary>
    public TimeSpan TimeLimit { get; init; }

    /// <summary>How long it may come no nearer before the move ends as <see cref="MoveEnd.Stuck"/> (2 to 120 seconds, default
    /// 15). A fight or a ride pauses the clock. A stroll gets up to 30 seconds before this clock starts.</summary>
    public TimeSpan StuckAfter { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>What it does with a fight on the way (default <see cref="MoveFights.OnTheWay"/>).</summary>
    public MoveFights Fights { get; init; }

    /// <summary>A point counts as reached only with nothing solid between it and the creature: not from behind a wall or a
    /// closed door (default false).</summary>
    public bool NeedsClearLine { get; init; }

    /// <summary>Moves a player's ally too, such as a tamed beast (default false: it is refused).</summary>
    public bool Allies { get; init; }
}

/// <summary>The answer of <see cref="CreatureRef.MoveAlong"/>. Since 1.0.</summary>
/// <param name="Ok">The move has begun.</param>
/// <param name="Move">The move, or null when it was refused.</param>
/// <param name="Reason">Why it was refused, or null.</param>
public sealed record MoveAlongResult(bool Ok, CreatureMove? Move, string? Reason) : IKilnResult
{
    /// <summary>The answer in plain English (never null or empty).</summary>
    public string DisplayName => Ok ? "Moving" : $"Refused: {Reason}";
}

/// <summary>One creature on its way along points (<see cref="CreatureRef.MoveAlong"/>). It ends by itself, and with the mod
/// that began it. Since 1.0.</summary>
public sealed class CreatureMove
{
    private readonly TaskCompletionSource<MoveEnd> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Moves _moves;

    internal CreatureMove(Moves moves, EntityId creature, IReadOnlyList<WorldPosition> points, MoveAlongOptions options, Creatures.OwnerKey owner)
    {
        _moves = moves;
        Creature = creature;
        Points = Array.AsReadOnly(points.ToArray());
        Options = options;
        Owner = owner;
    }

    /// <summary>The creature that moves.</summary>
    public EntityId Creature { get; }

    /// <summary>The points it goes along.</summary>
    public IReadOnlyList<WorldPosition> Points { get; }

    /// <summary>How it moves.</summary>
    public MoveAlongOptions Options { get; }

    /// <summary>The index in <see cref="Points"/> it is on its way to.</summary>
    public int Next { get; internal set; }

    /// <summary>Whether the move is over.</summary>
    public bool Ended => _done.Task.IsCompleted;

    /// <summary>Completes when the move ends, with how it ended. It never fails. An await in a mod's tick handler
    /// resumes on the mod's scheduler while the mod is loaded.</summary>
    public Task<MoveEnd> Completion => _done.Task;

    /// <summary>Ends the move here: the creature is the game's again. Only the mod that began it may cancel.
    /// False if already over, called by another mod or inside a waypoint change. Tick thread.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public bool Cancel()
    {
        if (Creatures.IsLate(Owner, "CreatureMove.Cancel", static () => Creatures.RequireTick("CreatureMove.Cancel"))) return false;
        Services.RequireTickThread("CreatureMove.Cancel");
        return ModContext.TryCaller("CreatureMove.Cancel", out var caller) && caller == Owner.Mod && _moves.Cancel(this);
    }

    internal Creatures.OwnerKey Owner { get; }
    internal ulong Lease;
    internal EntityRef Waypoint, PriorGuard, PriorTarget;
    internal EntityId OldWaypoint;
    internal bool StrollOff, Warned;
    internal WorldPosition WaypointAt;
    internal long Until, Since, LastGuard, LastPlace;  // Until 0: no limit
    internal long BackSince = -1, BackAsked, BackFights;  // Resume starts at BackSince, which can be clock zero
    internal MoveEnd Walked;  // how the walk ended, once BackSince is set
    internal double Best, GuardDistance = -1;
    internal ulong GuardSequence;
    internal int Replaced;

    internal void Finish(MoveEnd end) => _done.TrySetResult(end);
}

/// <summary>What the rules read of a creature.</summary>
internal readonly record struct MoveBody(bool Ai, bool Dead, bool Boss, bool Ally, EnemyState State, EntityId Target, EntityId Guard);

internal enum MoveLeaseState { Pending, Active, Preempted, Ended }

/// <summary>A move's lease now. Active only while the broker lets it drive; Sequence is new after every resume.</summary>
internal readonly record struct MoveLease(MoveLeaseState State, ulong Sequence = 0, bool BodyGone = false, bool WorldEnded = false);

/// <summary>What the rules need of the game.</summary>
internal interface IMoveGame
{
    long NowMs { get; }
    MoveBody? Read(EntityId creature);
    bool IsPlayer(EntityId entity);
    EntityRef Capture(EntityId entity);
    bool Current(EntityRef entity);
    ulong CircleOf(EntityId creature);
    void StopCircle(CreatureMove move);
    void Warn(CreatureMove move, Exception ex);
    WorldPosition? Position(EntityId entity);
    ulong Acquire(CreatureMove move, out string? why);  // 0: refused
    MoveLease Lease(CreatureMove move);
    void Release(CreatureMove move);
    EntityRef SpawnWaypoint(WorldPosition at);  // None: could not
    void Destroy(EntityId waypoint);
    void Guard(EntityId creature, EntityId target);
    void StopGuard(EntityId creature, EntityId target);
    void SetHome(CreatureMove move, WorldPosition home);
    double GuardDistance(EntityId creature);  // 0 or less: not known
    bool ClearLine(WorldPosition from, WorldPosition to);
    bool Calm(CreatureMove move);  // false: its targets could not be cleared
    void Attack(CreatureMove move, EntityId target);
    void Rouse(CreatureMove move);
    void Stroll(CreatureMove move, bool may);  // whether the game may let it stroll about
    void Remember(CreatureMove move, EntityId target);
    void Forget(CreatureMove move, EntityId target);
}

/// <summary>The rules of every move. Tick thread.</summary>
internal sealed class Moves(IMoveGame game)
{
    internal const int MovesMax = 256, PointsMax = 16;
    private const long ResendMs = 3000;       // a guard order the game does not follow is sent again this often
    private const double Progress = 1;        // metres nearer that count as progress
    private const double UpDown = 2;          // a point is reached within the radius and this up or down
    private const double GuardFactor = 1.2;   // kiln-game-value: not a game value: a margin of Kiln's own over the template's distance, which the game varies (docs/re/creatures.md 12)
    private const double GuardSlack = 1, GuardMax = 8, GuardFallback = 3;
    private const long BackMs = 5000, BackAskMs = 1000, BackHoldsMs = 1000;  // back into its fight: at most so long, told again so often, over once it fought so long
    private const long StrollMs = 30000;      // a stroll it is on already goes to its end first: so long that is not being stuck
    private const int ReplacedMax = 3;        // a waypoint that vanished is placed again this often

    private readonly List<CreatureMove> _moves = [];
    // Spawn and Destroy post events inline. The same creature cannot take another order inside one of those events.
    private readonly HashSet<EntityId> _changing = [];
    internal bool Changing(EntityId creature) => _changing.Contains(creature);

    internal void GuardChanged(EntityId creature, EntityId target, EntityId stopped = default)
    {
        if (Of(creature) is { } m && (stopped.IsNone || stopped == m.PriorGuard.Id))
            m.PriorGuard = target.IsNone ? default : game.Capture(target);
    }

    internal int Count => _moves.Count;

    internal CreatureMove? Of(EntityId creature) => _moves.Find(m => m.Creature.Equals(creature));

    internal static void Check(IReadOnlyList<WorldPosition> points, MoveAlongOptions o)
    {
        if (points.Count is 0 or > PointsMax) throw new ArgumentException($"a move takes 1 to {PointsMax} points, not {points.Count}", nameof(points));
        foreach (var p in points)
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z)) throw new ArgumentException("a point is not a number", nameof(points));
        if (!(o.Arrive >= 0.5 && o.Arrive <= 50)) throw new ArgumentOutOfRangeException(nameof(MoveAlongOptions.Arrive), o.Arrive, "must be 0.5 to 50 metres");
        if (o.TimeLimit < TimeSpan.Zero || o.TimeLimit > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(MoveAlongOptions.TimeLimit), o.TimeLimit, "must be zero (no limit) to 1 hour");
        if (o.StuckAfter < TimeSpan.FromSeconds(2) || o.StuckAfter > TimeSpan.FromSeconds(120)) throw new ArgumentOutOfRangeException(nameof(MoveAlongOptions.StuckAfter), o.StuckAfter, "must be 2 to 120 seconds");
        if (!Enum.IsDefined(o.Fights)) throw new ArgumentOutOfRangeException(nameof(MoveAlongOptions.Fights), o.Fights, "is no MoveFights");
    }

    internal MoveAlongResult Begin(EntityId creature, IReadOnlyList<WorldPosition> points, MoveAlongOptions o, Creatures.OwnerKey owner)
    {
        Check(points, o);
        if (Changing(creature)) return No("its waypoint is changing");
        if (game.IsPlayer(creature)) return No("that is a player");
        if (game.Read(creature) is not { } c) return No("no such creature");
        if (!c.Ai) return No("it has no enemy AI to move");
        if (c.Boss) return No("it is a boss: its fight and its leash stay the game's");
        if (c.Ally && !o.Allies) return No("it is a player's ally (a tamed beast): set MoveAlongOptions.Allies to move it");
        if (c.Dead) return No("it is dead");
        var old = Of(creature);
        if (old is not null && old.Owner != owner) return No("another mod is moving it");
        var circle = game.CircleOf(creature);
        if (circle != 0 && circle != owner.Native) return No("another mod is circling it");
        if (old is null && _moves.Count >= MovesMax) return No($"too many moves ({MovesMax})");

        var now = game.NowMs;
        var lease = old is null ? new MoveLease(MoveLeaseState.Ended) : game.Lease(old);
        var previous = lease.State == MoveLeaseState.Ended ? null : old;
        // A kept order may not have reached the game yet. Never carry orders across a change of body.
        var guard = !lease.BodyGone && Guarding.Orders.TryGetValue(creature, out var kept) ? kept.Target : c.Guard;
        var m = new CreatureMove(this, creature, points, o, owner)
        {
            PriorGuard = previous?.PriorGuard ?? game.Capture(guard),
            PriorTarget = previous is not null && (c.Target.IsNone || c.Target == previous.PriorTarget.Id)
                ? previous.PriorTarget : game.Capture(c.Target),
        };
        if (o.TimeLimit > TimeSpan.Zero) m.Until = now + (long)Math.Ceiling(o.TimeLimit.TotalMilliseconds);
        // Keep the first move intact until its replacement has a waypoint. The same mod can keep its live lease.
        if (previous is null)
        {
            m.Lease = game.Acquire(m, out var why);
            if (m.Lease == 0) return No(why ?? "it cannot be controlled now");
        }
        try
        {
            if (!Place(m, now, fresh: true)) return No("its waypoint could not be spawned");
            if (circle != 0) game.StopCircle(m);
        }
        catch
        {
            DestroyWaypoint(m);
            m.Waypoint = default;
            throw;
        }
        finally
        {
            if (m.Waypoint.IsNone && m.Lease != 0) Release(m);
        }
        if (old is not null)
        {
            if (m.Lease == 0)
            {
                m.Lease = old.Lease;
                old.Lease = 0;
                if (lease.State == MoveLeaseState.Active)
                {
                    m.StrollOff = old.StrollOff;
                    old.StrollOff = false;
                }
                m.OldWaypoint = old.Waypoint.IsNone ? old.OldWaypoint : old.Waypoint.Id;
            }
            End(old, lease.BodyGone ? MoveEnd.Gone : MoveEnd.Cancelled, write: false);
        }
        _moves.Add(m);
        return new MoveAlongResult(true, m, null);
    }

    private static MoveAlongResult No(string why) => new(false, null, why);

    internal bool Cancel(CreatureMove m)
    {
        if (Changing(m.Creature) || !_moves.Contains(m)) return false;
        End(m, MoveEnd.Cancelled, write: true);
        return true;
    }

    /// <summary>Ends the moves of an unloading mod, or (null) every move: the world ends.</summary>
    internal void Drop(ModContext? mod)
    {
        foreach (var m in _moves.ToList())
            if (mod is null || m.Owner.Mod == mod) Cancel(m);
    }

    internal void Step()
    {
        if (_moves.Count == 0) return;
        foreach (var m in _moves.ToList())
        {
            if (m.Ended) continue;  // ended by the code of an earlier one
            MoveEnd? end;
            try
            {
                var now = game.NowMs;
                end = m.BackSince >= 0 ? Back(m, now) : Tick(m, now);
                if (end is { } walked && m.BackSince < 0 && GoBack(m, walked, now)) continue;
            }
            catch (Exception ex)
            {
                Warn(m, ex);
                end = m.BackSince >= 0 ? m.Walked : MoveEnd.Stuck;
            }
            if (end is { } e) End(m, e, write: e != MoveEnd.Gone);
        }
    }

    private MoveEnd? Tick(CreatureMove m, long now)
    {
        var lease = game.Lease(m);
        if (lease.State == MoveLeaseState.Ended) return lease.BodyGone ? MoveEnd.Gone : lease.WorldEnded ? MoveEnd.Cancelled : MoveEnd.Stuck;
        if (game.Read(m.Creature) is not { Ai: true, Dead: false } c || game.Position(m.Creature) is not { } at) return MoveEnd.Gone;
        if (c.Ally && !m.Options.Allies) return MoveEnd.Cancelled;  // tamed on the way: it is somebody's now
        Stroll(m, lease.State != MoveLeaseState.Active);
        var late = m.Until != 0 && now >= m.Until;
        if (lease.State != MoveLeaseState.Active)  // not granted yet, or ridden: nothing is sent, and the stuck clock waits
        {
            if (late) return MoveEnd.TimedOut;
            m.Since = now;
            m.Best = at.DistanceTo(m.Points[m.Next]);
            m.GuardSequence = 0;
            return null;
        }

        var point = m.Points[m.Next];
        if (Reached(m, c, at, point))
        {
            if (m.Next + 1 >= m.Points.Count) return MoveEnd.Arrived;
            if (late) return MoveEnd.TimedOut;
            DestroyWaypoint(m);
            m.OldWaypoint = m.Waypoint;
            m.Waypoint = default;
            m.Next++;
            m.Replaced = 0;
            m.GuardDistance = -1;
            if (!Place(m, now, fresh: true)) return MoveEnd.Stuck;
            SendGuard(m, now, lease.Sequence);
            return null;
        }
        if (late) return MoveEnd.TimedOut;
        if (m.Options.Fights != MoveFights.OnTheWay)
        {
            if (!game.Calm(m)) return MoveEnd.Stuck;
            if (game.Read(m.Creature) is not { } calmed) return MoveEnd.Gone;
            c = calmed;
        }

        var distance = at.DistanceTo(point);
        if (!WaypointAlive(m))
        {
            if (!m.Waypoint.IsNone) m.OldWaypoint = m.Waypoint;
            m.Waypoint = default;
            if (now - m.LastPlace >= ResendMs && (++m.Replaced > ReplacedMax || !Place(m, now, fresh: false))) return MoveEnd.Stuck;
        }
        if (!m.Waypoint.IsNone && m.GuardSequence != lease.Sequence) SendGuard(m, now, lease.Sequence);  // granted, or given back after a ride
        if (!c.Target.IsNone && Fighting(c.State))
        {
            m.Since = m.LastGuard = now;
            m.Best = distance;
            return null;
        }
        if (distance <= m.Best - Progress || (c.State == EnemyState.Roaming && now - m.LastPlace < StrollMs))
        {
            m.Best = distance;
            m.Since = now;
        }
        else if (now - m.Since >= m.Options.StuckAfter.TotalMilliseconds) return MoveEnd.Stuck;
        var guards = c.State == EnemyState.Guard && c.Guard.Equals(m.Waypoint.Id);
        if (!m.Waypoint.IsNone && !guards && now - m.LastGuard >= ResendMs) SendGuard(m, now, lease.Sequence);
        return null;
    }

    // The walk ended by itself with Resume: the move stays until the creature is back in its fight.
    private bool GoBack(CreatureMove m, MoveEnd walked, long now)
    {
        if (m.Options.Fights != MoveFights.Resume || walked is not (MoveEnd.Arrived or MoveEnd.Stuck or MoveEnd.TimedOut)) return false;
        if (game.Lease(m).State != MoveLeaseState.Active || !Alive(m.PriorTarget)) return false;
        m.Walked = walked;
        m.BackSince = m.BackAsked = now;
        CheckKeptGuard(m, walked);
        HandBack(m, walked);
        game.Attack(m, m.PriorTarget);
        return true;
    }

    // A target alone does not start a fight in a creature at rest, and the game may take the first state back (kiln#511).
    private MoveEnd? Back(CreatureMove m, long now)
    {
        var lease = game.Lease(m);
        if (lease.BodyGone) return MoveEnd.Gone;
        if (lease.WorldEnded) return MoveEnd.Cancelled;
        if (lease.State != MoveLeaseState.Active) return m.Walked;
        if (game.Read(m.Creature) is not { Ai: true, Dead: false } c) return MoveEnd.Gone;
        if (c.Ally && !m.Options.Allies) return MoveEnd.Cancelled;
        if (now - m.BackSince >= BackMs || !Alive(m.PriorTarget)) return m.Walked;
        game.Remember(m, m.PriorTarget);  // dropping the fight emptied its threat memory, and without an entry the game drops the target again
        if (!c.Target.Equals(m.PriorTarget.Id))
        {
            m.BackFights = 0;
            if (now - m.BackAsked < BackAskMs) return null;
            m.BackAsked = now;
            game.Attack(m, m.PriorTarget);
        }
        else if (!Fighting(c.State))
        {
            m.BackFights = 0;
            game.Rouse(m);
        }
        else if (m.BackFights == 0) m.BackFights = now;
        else if (now - m.BackFights >= BackHoldsMs) return m.Walked;
        return null;
    }

    private bool Reached(CreatureMove m, in MoveBody c, WorldPosition at, WorldPosition point)
    {
        var radius = m.Options.Arrive;
        if (!m.Waypoint.IsNone && c.Guard.Equals(m.Waypoint.Id))  // it guards this waypoint: it stops short of it
        {
            if (m.GuardDistance < 0)
            {
                var g = game.GuardDistance(m.Creature);
                m.GuardDistance = Math.Min((double.IsFinite(g) && g > 0 ? g : GuardFallback) * GuardFactor, GuardMax);
            }
            radius = Math.Max(radius, m.GuardDistance + GuardSlack);
        }
        double dx = at.X - point.X, dz = at.Z - point.Z;
        if (Math.Sqrt(dx * dx + dz * dz) > radius || Math.Abs(at.Y - point.Y) > radius + UpDown) return false;
        return !m.Options.NeedsClearLine
            || game.ClearLine(new WorldPosition(at.X, at.Y + 1, at.Z), new WorldPosition(point.X, point.Y + 1, point.Z));
    }

    internal static bool Fighting(EnemyState s) => s is EnemyState.Combat or EnemyState.ControlledByAttack or EnemyState.Hit
        or EnemyState.Circling or EnemyState.BlockProjectile or EnemyState.Stunned or EnemyState.Falling or EnemyState.Landing;

    private bool Place(CreatureMove m, long now, bool fresh)
    {
        var p = m.Points[m.Next];
        m.LastPlace = now;
        m.WaypointAt = p;
        _changing.Add(m.Creature);
        try { m.Waypoint = game.SpawnWaypoint(p); }
        finally { _changing.Remove(m.Creature); }
        if (m.Waypoint.IsNone) return false;
        m.WaypointAt = game.Position(m.Waypoint) ?? p;
        m.GuardSequence = 0;  // its guard order goes out once the lease is Active
        if (fresh)
        {
            m.Since = now;
            m.Best = game.Position(m.Creature) is { } at ? at.DistanceTo(p) : double.MaxValue;
        }
        return true;
    }

    // an id is used again after a while: the waypoint is ours only where we put it
    private bool WaypointAlive(CreatureMove m) =>
        !m.Waypoint.IsNone && game.Current(m.Waypoint) && game.Position(m.Waypoint) is { } at && at.DistanceTo(m.WaypointAt) <= 0.1;

    private bool There(EntityRef e) => !e.IsNone && game.Current(e) && game.Position(e) is not null;

    private bool Alive(EntityRef e) => There(e) && game.Read(e) is not { Dead: true };

    private void SendGuard(CreatureMove m, long now, ulong sequence)
    {
        game.Guard(m.Creature, m.Waypoint);
        m.LastGuard = now;
        m.GuardSequence = sequence;
    }

    private void Warn(CreatureMove m, Exception ex)
    {
        if (m.Warned) return;
        m.Warned = true;
        try { game.Warn(m, ex); } catch (Exception) { }
    }

    private void Stroll(CreatureMove m, bool may)
    {
        if (m.StrollOff == !may) return;
        m.StrollOff = !may;
        try { game.Stroll(m, may); }
        catch (Exception ex) { Warn(m, ex); }
    }

    private void DestroyWaypoint(CreatureMove m)
    {
        _changing.Add(m.Creature);
        try { if (WaypointAlive(m)) game.Destroy(m.Waypoint); }
        catch (Exception ex) { Warn(m, ex); }
        finally { _changing.Remove(m.Creature); }
    }

    private void Release(CreatureMove m)
    {
        try { game.Release(m); }
        catch (Exception ex) { Warn(m, ex); }
    }

    private void HandBack(CreatureMove m, MoveEnd end)
    {
        DestroyWaypoint(m);
        if (!m.Waypoint.IsNone) game.StopGuard(m.Creature, m.Waypoint);
        if (!m.OldWaypoint.IsNone && !m.OldWaypoint.Equals(m.Waypoint.Id)) game.StopGuard(m.Creature, m.OldWaypoint);
        if (There(m.PriorGuard)) game.Guard(m.Creature, m.PriorGuard);  // a dead player comes back under the same id
        else if (end == MoveEnd.Arrived) game.SetHome(m, m.Points[^1]);
    }

    // Otherwise the guard keeper could send the old id again as soon as we give the creature back.
    private void CheckKeptGuard(CreatureMove m, MoveEnd end)
    {
        if (!Guarding.Orders.TryGetValue(m.Creature, out var order)) return;
        try
        {
            if (end == MoveEnd.Gone || !There(m.PriorGuard)) Guarding.Stop(m.Creature, order.Target);
        }
        catch (Exception ex) { Warn(m, ex); }
    }

    private void End(CreatureMove m, MoveEnd end, bool write)
    {
        _moves.Remove(m);
        Stroll(m, true);
        CheckKeptGuard(m, end);
        try
        {
            if (m.BackSince >= 0) game.Forget(m, m.PriorTarget);  // handed back when its walk ended
            else
            {
                var active = false;
                try { active = write && game.Lease(m).State == MoveLeaseState.Active; }
                catch (Exception ex) { Warn(m, ex); }
                if (active) HandBack(m, end);
                else DestroyWaypoint(m);
            }
        }
        catch (Exception ex) { Warn(m, ex); }
        finally
        {
            if (m.Lease != 0) Release(m);
            m.Finish(end);
        }
    }
}
