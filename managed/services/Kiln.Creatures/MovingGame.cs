// SPDX-License-Identifier: MIT
// CreatureRef.MoveAlong in the game: what Moving.cs' rules read and do through Kiln's services. The waypoint is the game's own
// TestTransform template (a place and nothing else), never saved; kiln-emf's enemy_move uses the same one.
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>kiln.creatures' calm (offset 376, since 0.2.0-dev.32.23).</summary>
internal static unsafe class CalmNative
{
    public const uint All = 1;

    /// <summary>KilnCreatureCalmResult (160 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Out
    {
        public uint Size, Slots, Dropped, Reserved;
        public fixed byte DisplayName[128];
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Explicit, Size = 384)]
    internal struct Table
    {
        [FieldOffset(0)] public ServiceHeader Header;
        [FieldOffset(376)] public delegate* unmanaged[Cdecl]<ulong, uint, uint, Out*, int> Calm;
    }

    internal static bool Ready
    {
        get
        {
            var t = (Table*)CreaturesNative.T;
            return t != null && t->Header.Size >= 384 && t->Calm != null;
        }
    }

    internal static bool Call(ulong owner, EntityId creature)
    {
        if (!Ready) return false;
        var o = new Out { Size = (uint)sizeof(Out) };
        return ((Table*)CreaturesNative.T)->Calm(owner, creature.Value, All, &o) == CreaturesNative.Ok;
    }
}

internal sealed unsafe class MovingGame : IMoveGame
{
    internal static readonly Guid Waypoint = new("6d71f70d-602c-4d55-9de2-73e5b84133b5");
    private const string Service = "kiln.creatures moves";

    private static readonly object Gate = new();
    private static IDisposable? _tick;
    private static int _tickGeneration = -1;
    private static EventSubscription? _stopping;
    private static double _clock;  // simulated milliseconds: a paused game is not a creature that is stuck

    internal static Moves Moves = new(new MovingGame());

    internal static void EnsureTick()
    {
        lock (Gate)
        {
            if (_tick is not null && _tickGeneration == ServiceTick.Generation) return;
            var caller = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // the service owns the hook even if a mod asks first
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();
                _stopping?.Dispose();
                _stopping = Events.On<ServerStoppingEvent>(static _ => Moves.Drop(null), EventPriority.Monitor);
                _tickGeneration = ServiceTick.Generation;
                _tick = ServiceTick.Add("kiln.creatures moves", static (in TickInfo tick) =>
                {
                    _clock += tick.ClockDelta * (1000.0 / 60);
                    Moves.Step();
                });
            }
            finally { ModContext.CurrentMod = caller; }
        }
    }

    private static readonly Creatures.OwnerKey StrollOwner = Creatures.OwnerKey.Named("kiln.creatures:moves");
    private static readonly string[] StrollRadius = ["roamingSetup.minRadius", "roamingSetup.maxRadius"];

    // A real native owner: aggro_hold checks it at the first claim. Neither release may touch a mod's own hold.
    private static Creatures.OwnerKey _fightOwner;
    private static Creatures.OwnerKey FightOwner
    {
        get
        {
            if (_fightOwner.IsNone) _fightOwner = new(Backend.Current.OwnerCreate(Service), null, Service);
            return _fightOwner;
        }
    }

    public long NowMs => (long)_clock;

    public MoveBody? Read(EntityId creature)
    {
        if (new CreatureRef(creature, default).Inspect() is not { } i) return null;
        var boss = Creatures.Template(i.Template) is { } t && (t.Flags & (CreatureFlags.Boss | CreatureFlags.BossHealthBar)) != 0;
        return new MoveBody(i.HasAi, i.Dead || (i.HealthMax > 0 && i.Health <= 0), boss, i.Faction == Faction.PlayerAlly, i.State, i.Target, i.Guard);
    }

    public bool IsPlayer(EntityId entity) => entity.IsPlayer || Players.IsPlayer(entity);

    public EntityRef Capture(EntityId entity) => EntityRef.Of(entity);
    // IsAlive, not a comparison with EntityRef.Of: for a step Of can have no serial, or one from another source
    public bool Current(EntityRef entity) => entity.IsAlive;

    public ulong CircleOf(EntityId creature)
    {
        var t = CircleNative.T;
        if (t == null) return 0;
        var s = new CircleNative.State { Size = (uint)sizeof(CircleNative.State) };
        return t->Get(creature.Value, &s) == CreaturesNative.Ok && (s.Flags & CircleNative.IsOrdered) != 0 ? s.Owner : 0;
    }

    public void StopCircle(CreatureMove move) => new CreatureRef(move.Creature, move.Owner).StopCircling();

    public void Warn(CreatureMove move, Exception ex) =>
        Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Creatures: move of {move.Creature} for {move.Owner.Name}: {ex.Message}");

    public WorldPosition? Position(EntityId entity) => World.Exists(entity) && World.TryGetPosition(entity, out var p) ? p : null;

    public ulong Acquire(CreatureMove move, out string? why)
    {
        if (EntityRef.Of(move.Creature) is not { IsNone: false } body)
        {
            why = "no such creature";
            return 0;
        }
        var r = CreatureControl.AcquireAs(Service, move.Owner.Mod, body, ControlRole.EngineGuard);
        why = r.Reason;
        return r.Ok ? r.Lease.Value : 0;
    }

    public MoveLease Lease(CreatureMove move)
    {
        var id = new ControlLeaseId(move.Lease);
        if (CreatureControl.Inspect(id) is not { } s) return new MoveLease(MoveLeaseState.Ended);
        if (s.IsTerminal)
            return new MoveLease(MoveLeaseState.Ended, s.TransitionSequence,
                BodyGone: s.Result is ControlResultCode.BodyGone or ControlResultCode.Retired, WorldEnded: s.Result == ControlResultCode.WorldEnded);
        var state = s.State == ControlLeaseState.Preempted ? MoveLeaseState.Preempted
            : CreatureControl.CanDriveNow(id) ? MoveLeaseState.Active : MoveLeaseState.Pending;
        return new MoveLease(state, s.TransitionSequence);
    }

    public void Release(CreatureMove move) => CreatureControl.ReleaseNow(new ControlLeaseId(move.Lease));

    public EntityRef SpawnWaypoint(WorldPosition at)
    {
        var r = Spawn.TryEntity(Waypoint, at, 0, new SpawnOptions { Flags = SpawnFlags.Transient | SpawnFlags.NoTrack });
        return r.Ok ? r.Entity : EntityRef.None;
    }

    public void Destroy(EntityId waypoint) => Spawn.Destroy(waypoint);

    public void Guard(EntityId creature, EntityId target) => Send(CreaturesNative.CmdGuard, creature, target);

    public void StopGuard(EntityId creature, EntityId target) => Send(CreaturesNative.CmdStopGuard, creature, target);

    public void SetHome(CreatureMove move, WorldPosition home) => new CreatureRef(move.Creature, move.Owner).Home = home;

    public double GuardDistance(EntityId creature)
    {
        try
        {
            return double.TryParse(new CreatureRef(creature, default).Ai.Get("guardSetup.targetDistance"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var d) ? d : 0;
        }
        catch (Exception) { return 0; }  // no copy to read: the rules' own number
    }

    public bool ClearLine(WorldPosition from, WorldPosition to) =>
        Queries.LineOfSightBetween(from, to, LineOfSight.Doors) is { Ok: true, Visible: true };

    public bool Calm(CreatureMove move) => CalmNative.Call(move.Owner.Native, move.Creature);

    public void Attack(CreatureMove move, EntityId target) => new CreatureRef(move.Creature, FightOwner).PreferTarget(target);

    public void Rouse(CreatureMove move) => new CreatureRef(move.Creature, move.Owner).Rouse();

    // The game looks whether an idle creature is due for a stroll before it looks at a guard order, and after a fight it
    // always is. The move's own layer, so a mod's settings for the creature stay as they are.
    public void Stroll(CreatureMove move, bool may)
    {
        var ai = new CreatureRef(move.Creature, StrollOwner).Ai;
        if (may) ai.Reset();
        else foreach (var path in StrollRadius) ai.Set(path, 0);
    }

    public void Remember(CreatureMove move, EntityId target) => new CreatureRef(move.Creature, FightOwner).HoldThreat(target);

    public void Forget(CreatureMove move, EntityId target)
    {
        var c = new CreatureRef(move.Creature, FightOwner);
        try { c.ReleaseThreat(target); }
        finally { c.ReleaseTarget(); }
    }

    private static void Send(uint kind, EntityId creature, EntityId target)
    {
        var t = CreaturesNative.T;
        if (t == null) return;
        var c = new CreaturesNative.Command { Size = (uint)sizeof(CreaturesNative.Command), Kind = kind, Entity = creature.Value, Target = target.Value };
        Creatures.Check(t->SendCommand(&c), $"entity {creature}: guard command {kind}");
    }
}

public readonly unsafe partial struct CreatureRef
{
    /// <summary>Sends an enemy along 1 to 16 points on foot, by the game's own path finding, and then hands it back to the
    /// game. It keeps its AI. A player must be near enough for it to run. On arrival the last point becomes its home
    /// until this mod resets it or unloads. If it guarded somebody who is still there, it guards them again instead.
    /// A new move, Circle or FlyTo by the same mod replaces its order. Another mod's move, circle or base lease blocks
    /// the move. It waits during a ride. Players, bosses, dead creatures and creatures without enemy AI are refused,
    /// as are players' allies unless <see cref="MoveAlongOptions.Allies"/> is set. The move ends with the calling mod.
    /// Server world, tick thread. Since 1.0.</summary>
    /// <param name="points">The points, in order.</param>
    /// <param name="options">How it moves (null: <see cref="MoveAlongOptions.Default"/>).</param>
    /// <returns>The move, or why it was refused.</returns>
    /// <example><code>
    /// var way = enemy.MoveAlong([left, behindThePlayer], new MoveAlongOptions { Fights = MoveFights.Resume });
    /// if (way.Move is { } move &amp;&amp; await move.Completion == MoveEnd.Arrived)
    ///     Context.Log.Info("behind the player");
    /// </code></example>
    /// <exception cref="ArgumentException">No points, more than 16, or one that is not a number.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of its range.</exception>
    /// <exception cref="KilnUnavailableException">Creature control or spawning is off on this build, or, for
    /// <see cref="MoveFights.Drop"/> and <see cref="MoveFights.Resume"/>, kiln.creatures cannot clear targets, or, for
    /// <see cref="MoveAlongOptions.NeedsClearLine"/>, lines of sight are off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <seealso cref="CreatureCommands.MoveTo"/>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    [RequiresCapability("creature_control")]
    public MoveAlongResult MoveAlong(IEnumerable<WorldPosition> points, MoveAlongOptions? options = null)
    {
        const string api = "CreatureRef.MoveAlong";
        if (Creatures.IsLate(_owner, api, () => Creatures.RequireTick(api))) return new MoveAlongResult(false, null, "the mod has unloaded");
        ArgumentNullException.ThrowIfNull(points);
        Creatures.RequireTick(api);
        var owner = Creatures.RequireOwner(_owner, api);
        var o = options ?? MoveAlongOptions.Default;
        WorldPosition[] way = [.. points.Take(Moves.PointsMax + 1)];
        Moves.Check(way, o);
        if (!Backend.Current.OnServerWorldThread || Lifecycle.Phase is ServerPhase.Idle or ServerPhase.Stopping)
            return new MoveAlongResult(false, null, "no running server world");
        if (o.Fights != MoveFights.OnTheWay && !CalmNative.Ready)
            throw new KilnUnavailableException("kiln.creatures", $"{api}: this kiln.creatures cannot clear targets (needs 0.2.0-dev.32.23)");
        if (o.NeedsClearLine)  // throws here when lines of sight are off, not on the way
            Queries.LineOfSightBetween(way[0], new WorldPosition(way[0].X, way[0].Y + 1, way[0].Z), LineOfSight.Doors);
        MovingGame.EnsureTick();
        var r = MovingGame.Moves.Begin(Entity, way, o, owner);
        if (r.Ok) Creatures.Changed(Entity, "Move");
        return r;
    }

    /// <summary>The move this creature is on (<see cref="MoveAlong"/>), whichever mod began it, or null. Tick thread.
    /// Since 1.0.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public CreatureMove? Move
    {
        get
        {
            Services.RequireTickThread("CreatureRef.Move");
            return MovingGame.Moves.Of(Entity);
        }
    }
}
