// SPDX-License-Identifier: MIT
// Villager.WalkTo (dev.33 api-movement R): walk a villager to a point, then let his existing order go on, with his home,
// bed and order options as they were.
//
// A walk is a lease on the villager's locomotion, one per villager, bound to the mod, the server session, the villager's
// incarnation, roster id and order generation. Follow, Stay and HoldAt steering wait. A fighter's own return to
// its post continues. Health, death, combat bookkeeping, downing and timed expiry keep running.
//
// Drivers (one per walk, never both):
//   civilian (no fight order, or a calm Watch): the owner-scoped npc_go_to queue, resent while he is not walking, under kiln.routines' hold with the
//     walk's own reason (KeepHome, NoRoam) and, for a point beyond his leash, the walk's own leash layer on his private
//     copy ("kiln.villagers:walk"), never a mod's bed or work range layers. A villager in a task of his own (asleep,
//     seated, eating, talking, on his way to work) is Busy: suspending and resuming those is not proven.
//   fighter (a Hold or an alarmed Watch without a target): observe the existing return to its post. The native
//     return queue has no incarnation token and temporary home layers cannot be safely restored on a reused ID.
//     Never replace the order's destination or take ownership of its return.
// Arrival is the villager's own 3D distance to the point, also when he already stands there; never a ticket. Before
// the drive one walk-profile query checks the grid. NoStartNode yields NoGrid. An ambiguous or malformed answer is
// Unavailable. A route ending elsewhere or none is Unreachable. A query without a search result (queue full,
// timed out, too long a search) leaves the judgement to the walk itself. A point farther than one query
// (Queries.MaxPathDistance) is Unreachable at once: routes in legs are not built.
//
// A walk ends exactly once: its path query cancelled, its hold reason dropped, its leash layer removed before
// Completion. A newer WalkTo of the same mod supersedes it; another
// mod's is Busy. A public command on the villager (GoTo, Teleport, Stay, Follow, HoldAt, Release) supersedes it, as does
// a new fight order; a fight, downing, an alarm, a calm Watch, a teleport that moves him (the engine's, his unstuck
// step's, a mod's) interrupt it; despawn is Gone; another server world interrupts it.
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Where a <see cref="Villager.WalkTo"/> is. Since 0.2.0-dev.33.3.</summary>
public enum VillagerWalkState
{
    /// <summary>Waiting for the path query. A fighter’s existing return continues.</summary>
    PathPending,
    /// <summary>Steering a worker or observing a fighter’s existing return. Movement is unconfirmed.</summary>
    Walking,
    /// <summary>He is at the point (within the arrive radius, measured in 3D). The only success.</summary>
    Arrived,
    /// <summary>The game found no navigation node at the starting position.</summary>
    NoGrid,
    /// <summary>No walking route reaches the point, or it is farther than one path query.</summary>
    Unreachable,
    /// <summary>He made no headway for several walks.</summary>
    Stalled,
    /// <summary>Something else steers him now (another mod's walk, his own task, a fight, an Escort or Attack order), or a
    /// fighter was asked to walk anywhere but his own post.</summary>
    Busy,
    /// <summary>Cancelled: <see cref="VillagerWalk.Cancel"/>, or the mod unloaded.</summary>
    Canceled,
    /// <summary>A newer command took him: a WalkTo, GoTo, Teleport, Stay, Follow, HoldAt, Release or a new fight order.</summary>
    Superseded,
    /// <summary>A fight, a downing, an alarm or calm of his Watch, a teleport, or another server world ended it.</summary>
    Interrupted,
    /// <summary>He is gone (despawned, or his entity names another creature now).</summary>
    Gone,
    /// <summary>Not available here: <c>villagers.walk</c> (or, for a fighter, <c>villagers.walk.fighting</c>) is off.</summary>
    Unavailable,
}

/// <summary>How a <see cref="Villager.WalkTo"/> ended. Since 0.2.0-dev.33.3.</summary>
/// <param name="State">How it ended (never <see cref="VillagerWalkState.PathPending"/> or <see cref="VillagerWalkState.Walking"/>).</param>
/// <param name="Position">Where he stood when it ended; null when he is gone or unreadable.</param>
/// <param name="Reason">Why it did not arrive; null when <see cref="Ok"/>.</param>
public sealed record VillagerWalkResult(VillagerWalkState State, WorldPosition? Position, string? Reason) : IKilnResult
{
    /// <summary>True only for <see cref="VillagerWalkState.Arrived"/>.</summary>
    public bool Ok => State == VillagerWalkState.Arrived;

    /// <summary>In words, never null or empty: "Arrived", "No route", ...</summary>
    public string DisplayName => State.DisplayName();

    /// <summary>A one-line description.</summary>
    public override string ToString() => Reason is null ? DisplayName : $"{DisplayName}: {Reason}";
}

/// <summary>A villager's walk to a point (<see cref="Villager.WalkTo"/>). Dispose or <see cref="Cancel"/> to end it early;
/// <see cref="Completion"/> ends once, after Kiln gave his order back. Since 0.2.0-dev.33.3.</summary>
public sealed class VillagerWalk : IDisposable
{
    private readonly TaskCompletionSource<VillagerWalkResult> _done = new();
    private readonly VillagerWalks _owner;
    private volatile int _state;

    internal VillagerWalk(VillagerWalks owner, Villager villager, WorldPosition target, double arriveRadius, ModContext? mod, long session)
    {
        _owner = owner;
        Villager = villager;
        Target = target;
        ArriveRadius = arriveRadius;
        Mod = mod;
        Session = session;
        _state = (int)VillagerWalkState.PathPending;
    }

    /// <summary>The villager.</summary>
    public Villager Villager { get; }

    /// <summary>The point.</summary>
    public WorldPosition Target { get; }

    /// <summary>Within this many metres (3D) he has arrived, for civilians and fighters alike.</summary>
    public double ArriveRadius { get; }

    /// <summary>Where the walk is now.</summary>
    public VillagerWalkState State
    {
        get => (VillagerWalkState)_state;
        internal set => _state = (int)value;
    }

    /// <summary>Ends once with the outcome, after the walk released everything it held.</summary>
    public Task<VillagerWalkResult> Completion => _done.Task;

    /// <summary>In words, never null or empty: "Walk of villager 1234: walking".</summary>
    public string DisplayName => $"Walk of villager {Villager.Entity.Value}: {State.DisplayName().ToLowerInvariant()}";

    /// <summary>Ends the walk (<see cref="VillagerWalkState.Canceled"/>) unless it ended already. Kiln requests a worker stop where
    /// possible. A fighter's order keeps control. From another thread cancellation is observed on the next server step.</summary>
    [AnyThread]
    public void Cancel() => _owner.Cancel(this);

    /// <summary><see cref="Cancel"/>.</summary>
    [AnyThread]
    public void Dispose() => Cancel();

    /// <summary>A one-line description.</summary>
    public override string ToString() => DisplayName;

    // ---- the controller's state (tick thread) ----
    private static long _nextOwner;
    internal readonly Creatures.OwnerKey NativeOwner = Creatures.OwnerKey.Named($"kiln.villagers:walk:{Interlocked.Increment(ref _nextOwner)}");
    internal readonly ModContext? Mod;
    internal readonly long Session;
    internal uint NpcId, Incarnation, FollowIncarnation;
    internal EntityId FollowTarget;
    internal bool Fighter, Held, Widened, Sent, WorkerDelivered;
    internal bool Settled => State is not (VillagerWalkState.PathPending or VillagerWalkState.Walking);
    internal volatile bool CancelRequested;       // set from any thread; the next step ends the walk
    internal VillagerFightOrder? Order;           // the live fight order object at the start (reference identity)
    internal object? OrderGeneration;
    internal ulong PathRequest, WorkerOwner;
    internal Task<QueryPathResult>? Path;
    internal long PathSinceMs, NextMs, ResendAtMs, TryMs, NextReturnMs;
    internal WorldPosition? TryFrom, LastAt;
    internal long LastAtMs;
    internal int Stalls;
    internal int? Teleports;
    internal double LastAway = -1;

    internal VillagerWalkResult Settle(VillagerWalkState state, WorldPosition? at, string? reason)
    {
        State = state;
        var r = new VillagerWalkResult(state, at, state == VillagerWalkState.Arrived ? null : reason ?? state.DisplayName());
        // ExecuteSynchronously continuations run inline, even when the pump or another mod ended us.
        // Keep a retired caller identifiable too, so its continuation cannot acquire a service-owned walk.
        var outer = ModAttribution.Capture();
        try
        {
            outer.SwitchTo(Mod, Mod is { Alive: true, Unloading: false } ? Mod.Scheduler.SynchronizationContext : null);
            _done.TrySetResult(r);
        }
        finally
        {
            outer.Restore();
        }
        return r;
    }
}

public sealed partial class Villager
{
    /// <summary>Requests a walk to <paramref name="point"/> on the server step. A surviving Follow, Stay, HoldAt, Hold
    /// or Watch resumes when the walk ends. The walk never teleports him or changes his bed or saved home. Since 0.2.0-dev.33.3.</summary>
    /// <remarks>Fighters require <see cref="Villagers.WalkFightingCapability"/>. For a Hold or alarmed Watch,
    /// WalkTo can observe the order's return to its own post. A detour reports Busy unless already in range.
    /// Cancellation ends observation and leaves the order in control. Escort, Attack, occupied workers and
    /// orders in transition report Busy. A new command, task, fight or server session can end the walk early.
    /// A pending worker move can be withdrawn. Stopping after delivery is best effort.</remarks>
    /// <param name="point">Where to (a finite position, at most <see cref="Queries.MaxPathDistance"/> metres from him: farther
    /// is <see cref="VillagerWalkState.Unreachable"/>).</param>
    /// <param name="arriveRadius">Metres, measured in 3D, within which he has arrived (positive and finite, default 1).
    /// A path ending outside this radius cannot count as arrival. A worker may stop short and report Stalled. A fighter's own
    /// walk home ends once he is within 1.5 m of the post, so the default radius usually stalls there: use 2 m or more.</param>
    /// <returns>The walk; its <see cref="VillagerWalk.Completion"/> is already complete when he stands there now or the walk
    /// cannot start (<see cref="VillagerWalkState.Busy"/>, <see cref="VillagerWalkState.Unavailable"/>, ...).</returns>
    /// <exception cref="ArgumentOutOfRangeException">A point that is not finite, or a radius that is not a positive finite
    /// number.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(Villagers.WalkCapability)]
    public VillagerWalk WalkTo(WorldPosition point, double arriveRadius = 1) => Villagers.Walks.Start(this, point, arriveRadius);
}

public static partial class Villagers
{
    /// <summary>The walk state in words, or "Unknown" for an unrecognized value. Never null or empty.</summary>
    public static string DisplayName(this VillagerWalkState state) => state switch
    {
        VillagerWalkState.PathPending => "Finding a path",
        VillagerWalkState.Walking => "Walking",
        VillagerWalkState.Arrived => "Arrived",
        VillagerWalkState.NoGrid => "No navigation grid",
        VillagerWalkState.Unreachable => "No route",
        VillagerWalkState.Stalled => "Stalled",
        VillagerWalkState.Busy => "Busy",
        VillagerWalkState.Canceled => "Canceled",
        VillagerWalkState.Superseded => "Superseded",
        VillagerWalkState.Interrupted => "Interrupted",
        VillagerWalkState.Gone => "Gone",
        VillagerWalkState.Unavailable => "Unavailable",
        _ => "Unknown",
    };

    /// <summary>Villager walks (<see cref="Villager.WalkTo"/>) require worker commands with withdrawal,
    /// kiln.routines holds, path queries and server entity identity. Since 0.2.0-dev.33.3.</summary>
    public const string WalkCapability = "villagers.walk";

    /// <summary>Observing a Hold or alarmed Watch returning to its own post requires <see cref="WalkCapability"/>, villager combat and
    /// kiln.creatures' walk to a post. Since 0.2.0-dev.33.3.</summary>
    public const string WalkFightingCapability = "villagers.walk.fighting";

    internal static VillagerWalks Walks = new() { HooksWorldStop = true };
}

/// <summary>The walks of the running world, one per villager (tick thread).</summary>
internal sealed class VillagerWalks
{
    internal const long PumpMs = 250, ResendMs = 4000, StallMs = 4000, FighterSampleMs = 3000, PathWaitMs = 15_000;
    internal const int StallLimit = 3;
    internal const double StoodMetres = 1, JumpMetres = 12, ProgressMetres = 1;
    internal const long JumpMs = 2500;

    internal readonly record struct Fight(VillagerCombatMode Mode, VillagerFightOrder Order, EntityId Target, object? Generation = null, ModContext? Owner = null, bool Ready = true);

    private static readonly GameVillagers Leash = new("kiln.villagers:walk");

    // ---- seams (the defaults are the game) ----
    internal Func<long> Clock = static () => Environment.TickCount64;
    internal Func<long> Session = static () => Lifecycle.ServerSession;
    internal Func<bool> OnTickThread = static () => Game.IsTickThread;
    internal Func<bool> ServerThread = static () => Backend.Current.OnServerWorldThread;
    internal Func<bool> ServerLive = static () => Lifecycle.Phase is ServerPhase.Starting or ServerPhase.Running && World.Status.WorldLive;
    internal Func<string, bool> Can = static name => Capabilities.Is(name);
    internal Func<string, string> Why = static name => Capabilities.Why(name);
    internal Func<ModContext?> CurrentMod = static () => ModContext.CurrentMod;
    internal Func<EntityId, WorldPosition?> PositionOf = static e => World.TryGetPosition(e, out var p) ? p : null;
    internal Func<EntityId, uint> IncarnationOf = static e =>
    {
        if (!Capabilities.Is("world.entity_incarnation")) return 0;
        var entity = WorldConcurrent.OpenForService(GameVillagerCombat.Owner.Native, e);
        return entity.IsOk ? entity.Value.Generation : 0;
    };
    internal Func<EntityId, uint?> NpcOf = static e => Villagers.Of(e) is { } v ? v.NpcId : null;
    internal Func<EntityId, VillagerState> StateOf = static e => World.TryRead<byte>(e, "DynamicActiveNpcState", out var s) ? (VillagerState)s : VillagerState.Invalid;
    internal Func<EntityId, int?> TeleportsOf = static e => World.TryRead<byte>(e, "TeleportCount", out var c) ? c : null;
    internal Func<EntityId, Fight?> FightOf = static e => VillagerCombat.Fights.WalkView(e);
    internal Action<VillagerWalk, WorldPosition> SendGoTo = VillagerWalkDriver.QueueWorker;
    internal Action<VillagerWalk, WorldPosition> StopWorker = VillagerWalkDriver.QueueWorker;
    internal Func<VillagerWalk, bool> CanSteer = VillagerWalkDriver.CanSteer;
    internal Action<Villager> Hold = static v => Villagers.Holds.Retain(v.Entity, v.NpcId, VillagerHolds.ForWalk);
    internal Func<EntityId, bool> HeldForWalk = static e => Villagers.Holds.WalkReady(e);
    internal Action<EntityId> Unhold = static e => Villagers.Holds.EndWalk(e);
    internal Func<Villager, WorldPosition?> HomeOf = static v => Leash.TryGetHome(v.Entity, out var h) ? h : null;
    internal Func<Villager, double> LeashOf = static v => Leash.LeashOf(v);
    internal Func<VillagerWalk, double, bool> Widen = static (w, r) => new GameVillagers(w.NativeOwner.Name).Widen(w.Villager, r);
    internal Action<VillagerWalk> ReleaseLeash = static w => new GameVillagers(w.NativeOwner.Name).NarrowAll();
    /// <summary>One path query from the villager's position: its request id and result; null when it was refused at once.</summary>
    internal Func<EntityId, WorldPosition, WorldPosition, (ulong Request, Task<QueryPathResult> Result)?> RequestPath = static (e, from, to) =>
    {
        var t = Queries.RequestPath(new QueryPathRequest(e, from, to));
        return (t.Request, t.Completion);  // even immediate refusals carry a specific terminal status
    };
    internal Action<ulong> CancelPath = static request => Queries.CancelPath(request);
    internal Func<EntityId, ModContext?, bool> CanPause = static (e, owner) =>
        Villagers.Follows.CanPause(e, owner) && Villagers.Holds.CanPause(e, owner);
    internal Action<EntityId> CivilianResume = static e =>
    {
        Villagers.Follows.AfterWalk(e);
        Villagers.Holds.AfterWalk(e);
    };
    internal Func<ModContext, Action, bool> TryWhenRetired = static (mod, retired) => mod.TryOnRetiring(retired);
    internal bool HooksWorldStop;
    internal bool Scripted;  // TestKit supplies the walk driver and the path result

    // One slot per entity, including the short reservation while a displaced walk completes.
    // Only the walk in this slot can acquire steering. A terminal state never owns the slot.
    private readonly Dictionary<EntityId, VillagerWalk> _walks = [];
    private readonly HashSet<EntityId> _changing = [];
    // A best-effort stop is itself a destination. Keep it withdrawable until the next
    // creature step, or until a newer command for that NPC is sent, whichever comes first.
    private readonly Dictionary<uint, VillagerWalk> _stops = [];

    internal void WithdrawStop(uint npc)
    {
        if (!OnTickThread() || !ServerThread() || !_stops.Remove(npc, out var w) || w.Session != Session()) return;
        VillagerWalkDriver.WithdrawWorker(w);
    }

    private void ExpireStops()
    {
        if (_stops.Count == 0) return;
        foreach (var npc in _stops.Keys.ToArray())
        {
            try { WithdrawStop(npc); }
            catch (Exception ex) when (VillagerFights.Refusal(ex))
            {
                Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: worker stop withdrawal: " + ex.Message);
            }
        }
        _stops.Clear();
    }
    private sealed class Retirement { public volatile bool Retired; }
    private readonly ConditionalWeakTable<ModContext, Retirement> _hooked = new();
    private long _stoppingSession = -1;
    // Synchronous callbacks for a retired identity cannot command an entity reusing its ID.
    // A lost world or server step refuses every command inside the callback; a lost villager only his own entity.
    private readonly List<VillagerWalk> _callbacks = [];
    internal bool RetiredCallback(EntityId e)
    {
        foreach (var w in _callbacks)
            if (LostIdentity(w) is { } lost && (lost == VillagerWalkState.Interrupted || w.Villager.Entity == e))
                return true;
        return false;
    }

    // A manual order, path cancellation or an earlier inline continuation may have run since
    // the lease detached. Never transfer an old callback's authority to a replacement body.
    private VillagerWalkState? LostIdentity(VillagerWalk w)
    {
        if (w.Session != Session() || w.Session == _stoppingSession || !ServerThread() || !ServerLive())
            return VillagerWalkState.Interrupted;
        if (w.State == VillagerWalkState.Gone) return VillagerWalkState.Gone;
        if (w.Incarnation == 0) return null; // an unreturned reservation has no callbacks
        try
        {
            var e = w.Villager.Entity;
            return IncarnationOf(e) == w.Incarnation && NpcOf(e) == w.NpcId ? null : VillagerWalkState.Gone;
        }
        catch (Exception ex) when (VillagerFights.Refusal(ex)) { return VillagerWalkState.Unavailable; }
    }
    private int _stopHooked;
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action<bool>> _retiringOrders = new();
    private int _retirementHooked;

    internal int Count => _walks.Count;

    /// <summary>A walk is active. Follow, Stay and HoldAt steering wait.</summary>
    internal bool IsWalking(EntityId e) => _walks.TryGetValue(e, out var w) && w.Session == Session();

    private static bool SameOrder(VillagerWalk w, Fight live) =>
        ReferenceEquals(w.Order, live.Order) && ReferenceEquals(w.OrderGeneration, live.Generation);

    internal VillagerWalk Start(Villager v, WorldPosition point, double arriveRadius)
    {
        ArgumentNullException.ThrowIfNull(v);
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z))
            throw new ArgumentOutOfRangeException(nameof(point), point, "Villager.WalkTo: the point is not a finite position");
        if (!double.IsFinite(arriveRadius) || arriveRadius <= 0)
            throw new ArgumentOutOfRangeException(nameof(arriveRadius), arriveRadius, "Villager.WalkTo: the radius is not a positive finite number");
        if (!OnTickThread()) throw new InvalidOperationException("Villager.WalkTo: call it on the tick thread");
        var walk = new VillagerWalk(this, v, point, arriveRadius, CurrentMod(), Session()) { NpcId = v.NpcId };
        try { return Admit(walk); }
        catch (Exception ex) when (VillagerFights.Refusal(ex))
        {
            if (_walks.TryGetValue(v.Entity, out var active) && ReferenceEquals(active, walk))
                End(walk, VillagerWalkState.Unavailable, ex.Message, stop: false);
            else if (!walk.Settled) Done(walk, VillagerWalkState.Unavailable, null, ex.Message);
            return walk;
        }
    }

    private VillagerWalk Admit(VillagerWalk walk)
    {
        var v = walk.Villager;
        var e = v.Entity;
        var point = walk.Target;
        if (RetiredCallback(e)) return Done(walk, VillagerWalkState.Unavailable, null, "the previous villager or world has retired");
        if (!ServerThread() || !ServerLive() || walk.Session == _stoppingSession)
            return Done(walk, VillagerWalkState.Unavailable, null, "a live server step is required");
        if (Retired(walk.Mod)) return Done(walk, VillagerWalkState.Canceled, null, "the mod unloaded");
        if (_changing.Contains(e)) return Done(walk, VillagerWalkState.Busy, null, "his order is changing");
        if (!Can(Villagers.WalkCapability))
            return Done(walk, VillagerWalkState.Unavailable, null, $"{Villagers.WalkCapability} is off: {Why(Villagers.WalkCapability)}");
        uint reserved = 0;
        if (_walks.TryGetValue(e, out var old))
        {
            var changedWorld = old.Session != walk.Session;
            reserved = IncarnationOf(e);
            if (reserved == 0)
                return Done(walk, VillagerWalkState.Unavailable, null, "the server cannot identify this villager's incarnation");
            var replaced = old.Incarnation != 0 && reserved != old.Incarnation;
            if (!changedWorld && !replaced && !Retired(old.Mod) && !ReferenceEquals(old.Mod, walk.Mod))
                return Done(walk, VillagerWalkState.Busy, PositionOf(e), "another mod's walk leads him now");
            // Reserve before notifying the previous owner. Reentrant commands see an ordinary
            // request with no resources yet. They either refuse it or settle it exactly once.
            _walks[e] = walk;
            if (changedWorld) End(old, VillagerWalkState.Interrupted, "the server world changed", stop: false);
            else if (replaced) End(old, VillagerWalkState.Gone, "he left the world", stop: false);
            else if (Retired(old.Mod)) End(old, VillagerWalkState.Canceled, "the mod unloaded");
            else End(old, VillagerWalkState.Superseded, "a newer WalkTo");
            if (walk.Settled) return walk;
        }
        if (walk.Session != Session() || walk.Session == _stoppingSession || !ServerLive())
            return Done(walk, VillagerWalkState.Interrupted, null, "the server world changed");
        if (Retired(walk.Mod)) return Done(walk, VillagerWalkState.Canceled, null, "the mod unloaded");
        if (PositionOf(e) is not { } at || NpcOf(e) != v.NpcId) return Done(walk, VillagerWalkState.Gone, null, "he is not in the world");
        walk.Incarnation = IncarnationOf(e);
        if (reserved != 0 && walk.Incarnation != reserved)
            return Done(walk, VillagerWalkState.Gone, null, "he was replaced during the previous walk's completion");
        if (walk.Incarnation == 0)
            return Done(walk, VillagerWalkState.Unavailable, at, "the server cannot identify this villager's incarnation");
        if (CheckDriver(walk, starting: true) is { } no) return Done(walk, no.State, at, no.Why);
        if (!(at.DistanceTo(point) <= Queries.MaxPathDistance))
            return Done(walk, VillagerWalkState.Unreachable, at,
                $"{at.DistanceTo(point):F0} m away: one path query covers {Queries.MaxPathDistance:F0} m (walks in legs are not built)");

        if (Arrived(walk, at)) return Done(walk, VillagerWalkState.Arrived, at, null);

        if (walk.Fighter && point != VillagerWalkDriver.Post(walk))
            return Done(walk, VillagerWalkState.Busy, at, "a fighter can only return to his existing post");

        HookWorldStop();
        HookRetired(walk.Mod);
        if (Retired(walk.Mod)) return Done(walk, VillagerWalkState.Canceled, null, "the mod unloaded");
        _walks[e] = walk;
        var now = Clock();
        walk.Teleports = TeleportsOf(e);
        walk.LastAt = at;
        walk.LastAtMs = now;
        if (!walk.Fighter)
        {
            walk.Held = true;
            Hold(v);
            if (!HeldForWalk(e) || !Reach(walk, at))
            {
                End(walk, VillagerWalkState.Unavailable, "his home and worker could not be held", stop: false);
                return walk;
            }
        }
        AskPath(walk, at, now);
        return walk;
    }

    internal void Cancel(VillagerWalk walk)
    {
        walk.CancelRequested = true;
        if (OnTickThread() && ServerThread()) End(walk, VillagerWalkState.Canceled, "cancelled");
    }

    // A synchronous completion can run from ModContext.Retire after the last cleanup callback
    // was captured. Accepting an order then would leave it without any future owner cleanup.
    internal IDisposable? Manual(EntityId e, string reason, bool stop = true)
    {
        if (RetiredCallback(e)) throw new InvalidOperationException("the previous villager or world has retired");
        if (ModContext.CurrentMod is { Alive: false }) throw new InvalidOperationException("the mod has unloaded");
        return ChangeOrder(e, reason, stop: stop);
    }

    // Revoke the lease before changing either driver. Deliver completion after the new order and
    // its events are installed, so a synchronous continuation sees the new state and can replace it.
    internal IDisposable? ChangeOrder(EntityId e, string reason, bool interrupted = false, bool stop = true)
    {
        if (!OnTickThread() || !ServerThread()) return null;
        // CreatureChanged and combat events can run from inside a command even without
        // a prior walk. Only the outermost command makes the new driver available.
        if (!_changing.Add(e)) return null;
        var finish = _walks.TryGetValue(e, out var w)
            ? End(w, interrupted ? VillagerWalkState.Interrupted : VillagerWalkState.Superseded, reason, stop, defer: true)
            : null;
        return new Completion(() =>
        {
            _changing.Remove(e);
            finish?.Dispose();
        });
    }

    private sealed class Completion(Action finish) : IDisposable
    {
        private Action? _finish = finish;
        public void Dispose() => Interlocked.Exchange(ref _finish, null)?.Invoke();
    }

    // Called from Villagers.Pump (tick thread, Pre), before Follow's and HoldAt's pumps.
    internal void Pump()
    {
        if (!OnTickThread() || !ServerThread()) return;
        ExpireStops();
        DrainRetirements(true);
        if (_walks.Count == 0) return;
        var now = Clock();
        foreach (var w in _walks.Values.ToList())
        {
            if (w.Settled) continue;
            try
            {
                if (w.Mod is { } mod && Retired(mod)) { RetireWalks(mod); continue; }
                if (Step(w, now) is { } end) End(w, end.State, end.Why, end.Stop);
            }
            catch (Exception ex) when (VillagerFights.Refusal(ex))
            {
                End(w, VillagerWalkState.Unavailable, ex.Message, stop: false);
            }
        }
    }

    // One decision per step. Only the pump commits the resulting terminal state.
    private readonly record struct Exit(VillagerWalkState State, string? Why, bool Stop = false);

    private Exit? Step(VillagerWalk w, long now)
    {
        var e = w.Villager.Entity;
        if (w.Session != Session() || !ServerLive())
            return new(VillagerWalkState.Interrupted, "the server world changed");
        if (w.CancelRequested) return new(VillagerWalkState.Canceled, "cancelled", true);
        if (IncarnationOf(e) != w.Incarnation || PositionOf(e) is not { } at || NpcOf(e) != w.NpcId)
            return new(VillagerWalkState.Gone, "he left the world");
        if (!w.FollowTarget.IsNone && IncarnationOf(w.FollowTarget) != w.FollowIncarnation)
            return new(VillagerWalkState.Interrupted, "the followed entity left the world", true);
        // A queued destination can be emitted on any step. Once sent, loss of authority
        // must withdraw it immediately, even between progress samples.
        if (!w.Sent && !w.Fighter && now < w.NextMs) return null;
        if (!Can(Villagers.WalkCapability)) return new(VillagerWalkState.Unavailable, "the walk driver is no longer available", true);
        if (CheckDriver(w, starting: false) is { } end) return end;
        var teleports = TeleportsOf(e);
        var jumped = w.LastAt is { } last && now - w.LastAtMs <= JumpMs && last.DistanceTo(at) > JumpMetres;
        if ((teleports is { } t && w.Teleports is { } seen && t != seen) || jumped)
            return new(VillagerWalkState.Interrupted, "a teleport moved him");
        w.Teleports = teleports;
        w.LastAt = at;
        w.LastAtMs = now;
        if (Arrived(w, at))
            return new(VillagerWalkState.Arrived, null, at.DistanceTo(w.Target) > Villagers.HoldRadius);
        if (now < w.NextMs)
        {
            // A covering layer can disappear with its owner between progress samples.
            if (!w.Fighter && !Reach(w, at)) return new(VillagerWalkState.Unavailable, "his walking range could not be held", true);
            return null;
        }
        w.NextMs = now + PumpMs;
        if (w.State == VillagerWalkState.PathPending)
        {
            if (w.Path is { IsCompleted: false })
            {
                if (now - w.PathSinceMs >= PathWaitMs)
                {
                    // Cancellation can run other code. Revalidate before any steering.
                    w.State = VillagerWalkState.Walking;
                    DropPath(w);
                }
                return null;
            }
            if (PathAnswer(w) is { } no) return new(no.State, no.Why);
        }
        return Drive(w, at, now);
    }

    // Admission and every drive use the same ownership, order, task and brain rules.
    // Only admission binds an order. An accepted walk never changes drivers.
    private Exit? CheckDriver(VillagerWalk w, bool starting)
    {
        var e = w.Villager.Entity;
        var fight = FightOf(e);
        var busy = starting ? VillagerWalkState.Busy : VillagerWalkState.Interrupted;
        if (!starting && (fight is { } current ? !SameOrder(w, current) : w.Order != null))
            return new(VillagerWalkState.Superseded, "his combat order changed");
        if (fight is { } f)
        {
            if (!ReferenceEquals(f.Owner, w.Mod)) return new(busy, "another mod owns his combat order");
            if (f.Order is VillagerFightOrder.Escort or VillagerFightOrder.Attack)
                return new(busy, $"his {f.Order.GetType().Name} order steers him");
            if (f.Mode == VillagerCombatMode.Downed) return new(busy, "he is downed");
            if (starting)
            {
                w.Order = f.Order;
                w.OrderGeneration = f.Generation;
                w.Fighter = f.Mode == VillagerCombatMode.Fighting;
            }
            else if (w.Fighter != (f.Mode == VillagerCombatMode.Fighting))
                return new(busy, "his Watch changed mode");
            if (w.Fighter)
            {
                if (!Can(Villagers.WalkFightingCapability))
                    return new(VillagerWalkState.Unavailable, $"{Villagers.WalkFightingCapability} is off: {Why(Villagers.WalkFightingCapability)}");
                if (!f.Target.IsNone) return new(busy, "he is fighting");
                if (!f.Ready || !CanSteer(w)) return new(busy, "his worker, enemy brain or home zone is not ready to walk");
            }
        }
        if (Guarding.Orders.ContainsKey(e)) return new(busy, "a guard order steers him");
        if (!CanPause(e, w.Mod)) return new(busy, "his current order or target cannot be suspended", true);
        if (starting) w.FollowTarget = Villagers.Follows.TargetOf(e);
        if (starting && !w.FollowTarget.IsNone)
        {
            w.FollowIncarnation = IncarnationOf(w.FollowTarget);
            if (w.FollowIncarnation == 0) return new(busy, "the followed entity cannot be identified");
        }
        if (w.Fighter) return null;
        if (!starting && !HeldForWalk(e)) return new(VillagerWalkState.Unavailable, "his home and worker could no longer be held", true);
        return BusyWith(StateOf(e)) is { } task ? new(busy, task) : null;
    }

    private void AskPath(VillagerWalk w, WorldPosition from, long now)
    {
        if (RequestPath(w.Villager.Entity, from, w.Target) is { } t)
        {
            if (w.Settled)
            {
                if (!t.Result.IsCompleted && t.Request != 0) CancelTicket(w, t.Request);
                return;
            }
            w.PathRequest = t.Request;
            w.Path = t.Result;
            w.PathSinceMs = now;
            return;
        }
        if (!w.Settled) w.State = VillagerWalkState.Walking;  // no query here: the walk itself is the evidence (stalls)
    }

    // Only read completed tasks on the server step.
    private static (VillagerWalkState State, string Why)? PathAnswer(VillagerWalk w)
    {
        if (w.Path is not { } task) return (VillagerWalkState.Unavailable, "the path ticket was lost");
        var request = w.PathRequest;
        w.Path = null;
        w.PathRequest = 0;
        QueryPathResult r;
        try { r = task.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return (VillagerWalkState.Canceled, "the path request was canceled"); }
        catch (Exception) { return (VillagerWalkState.Unavailable, "the path request failed"); }
        if (r.Request != request) return (VillagerWalkState.Interrupted, "the path ticket changed");
        switch (r.Status)
        {
            case QueryPathStatus.Found when r.Ok && r.ReachesTarget:
                w.State = VillagerWalkState.Walking;
                return null;
            case QueryPathStatus.Found or QueryPathStatus.Partial or QueryPathStatus.NoPath or QueryPathStatus.NoTargetNode:
                return (VillagerWalkState.Unreachable, r.Status == QueryPathStatus.Partial || r.Status == QueryPathStatus.Found
                    ? "the navigation grid's route ends short of the point"
                    : $"the navigation grid has no route there ({r.Status})");
            case QueryPathStatus.NoStartNode:
                return (VillagerWalkState.NoGrid, $"no navigation grid here ({r.Status}): it exists near players");
            case QueryPathStatus.OwnerGone:
                return (VillagerWalkState.Gone, "he left the world");
            case QueryPathStatus.Cancelled or QueryPathStatus.OwnerRetired:
                return (VillagerWalkState.Canceled, $"the path request ended ({r.Status})");
            case QueryPathStatus.WorldClosed:
                return (VillagerWalkState.Interrupted, "the path's server world closed");
            case QueryPathStatus.OutOfGrid or QueryPathStatus.UnsupportedTraversal:
                return (VillagerWalkState.Unreachable, $"no walking route here ({r.Status})");
            // Refused includes an unsupported realm, a lost service or a malformed native update.
            // Only explicit no-answer statuses let the driver judge progress.
            case QueryPathStatus.TimedOut or QueryPathStatus.IterationLimit or
                QueryPathStatus.OwnerIdentityUnavailable or QueryPathStatus.QueueFull:
                // No search result, e.g. a search budget or a saved NPC without SpawnTime.
                w.State = VillagerWalkState.Walking;
                return null;
            default:
                return (VillagerWalkState.Unavailable, $"no reliable path answer ({r.Status})");
        }
    }

    private Exit? Drive(VillagerWalk w, WorldPosition at, long now)
    {
        var e = w.Villager.Entity;
        if (w.Fighter)
        {
            if (now < w.NextReturnMs) return null;
            var away = at.DistanceTo(w.Target);
            w.Stalls = w.LastAway >= 0 && w.LastAway - away < ProgressMetres ? w.Stalls + 1 : 0;
            if (w.Stalls >= StallLimit) return new(VillagerWalkState.Stalled, $"no headway in {StallLimit} walks ({away:F1} m away)");
            w.LastAway = away;
            w.NextReturnMs = now + FighterSampleMs;
            return null;
        }
        if (!Reach(w, at)) return new(VillagerWalkState.Unavailable, "his walking range could not be held", true);
        var state = StateOf(e);
        if (BusyWith(state) is { } task) return new(VillagerWalkState.Interrupted, task);
        if (w.TryFrom is { } from && now - w.TryMs >= StallMs)
        {
            // A worker can stay in Roam while blocked. Sample progress without restarting an active path.
            w.Stalls = at.DistanceTo(from) < StoodMetres ? w.Stalls + 1 : 0;
            w.TryFrom = at;
            w.TryMs = now;
        }
        if (w.Stalls >= StallLimit) return new(VillagerWalkState.Stalled, $"no headway in {StallLimit} walks ({at.DistanceTo(w.Target):F1} m away)", true);
        // the first GoTo goes at once (a roam of his own is not the walk); later ones while he is not walking any more
        if (w.Sent && (now < w.ResendAtMs || state == VillagerState.Roam)) return null;
        // A pending retry does not prove the previous request was still pending.
        if (w.WorkerOwner != 0 && !VillagerWalkDriver.WithdrawWorker(w)) w.WorkerDelivered = true;
        SendGoTo(w, w.Target);
        w.Sent = true;
        w.TryFrom = at;
        w.TryMs = now;
        w.ResendAtMs = now + ResendMs;
        return null;
    }

    // The walk's own leash layer when the point lies beyond his leash (as HoldAt's: the game would take him home on the way).
    private bool Reach(VillagerWalk w, WorldPosition at)
    {
        // A timed HoldAt may initially cover the walk, then remove its own range while we are moving.
        if (HomeOf(w.Villager) is not { } home) return false;
        var leash = LeashOf(w.Villager);
        var need = home.DistanceTo(at);
        if (w.State == VillagerWalkState.Walking) need = Math.Max(need, home.DistanceTo(w.Target) + w.ArriveRadius);
        if (double.IsFinite(leash) && need <= leash - VillagerFollows.LeashTrigger) return true;
        var radius = Math.Ceiling((need + VillagerFollows.LeashMargin) / VillagerFollows.LeashStep) * VillagerFollows.LeashStep;
        if (!Widen(w, radius)) return false;  // an earlier layer still needs releasing
        w.Widened = true;
        return true;
    }

    // SetRanges and a timed HoldAt can change the effective layer after this step's walk pump.
    internal void RangesChanged(EntityId e)
    {
        if (!OnTickThread() || !ServerThread() || !_walks.TryGetValue(e, out var w) || w.Fighter ||
            w.Session != Session() || !ServerLive()) return;
        try
        {
            if (IncarnationOf(e) != w.Incarnation || NpcOf(e) != w.NpcId || PositionOf(e) is not { } at) return;
            if (!Reach(w, at)) End(w, VillagerWalkState.Unavailable, "his walking range could not be held");
        }
        catch (Exception ex) when (VillagerFights.Refusal(ex))
        {
            End(w, VillagerWalkState.Unavailable, ex.Message);
        }
    }

    private bool Arrived(VillagerWalk w, WorldPosition at) =>
        at.DistanceTo(w.Target) <= w.ArriveRadius;

    private static string? BusyWith(VillagerState s) => s switch
    {
        VillagerState.Sleep or VillagerState.Sitting or VillagerState.Eating or VillagerState.Interacting or
            VillagerState.NpcSocializing or VillagerState.FindTarget or VillagerState.GoToTarget or VillagerState.FindBed or VillagerState.FinishTask =>
            $"he is busy with a task of his own ({s})",
        VillagerState.Start or VillagerState.WaitingCloseToPlayer => $"he waits for a player to come near ({s})",
        VillagerState.Invalid => "his state cannot be read",
        VillagerState.Idle or VillagerState.DecideTask or VillagerState.Roam => null,
        _ => $"his worker is occupied ({s})",
    };

    private void DropPath(VillagerWalk w)
    {
        var request = w.Path is { IsCompleted: false } ? w.PathRequest : 0;
        w.Path = null;
        w.PathRequest = 0;
        if (request != 0) CancelTicket(w, request);
    }

    private void CancelTicket(VillagerWalk w, ulong request)
    {
        // PathPump keys cancellation by the submitting mod and server session. A pump or a different
        // mod's explicit order usually has a different ambient caller. Closed worlds retire their own tickets.
        if (!ServerThread() || w.Session != Session() || w.Mod is { Alive: false }) return;
        var outer = ModAttribution.Capture();
        outer.SwitchTo(w.Mod);
        try { CancelPath(request); }
        catch (Exception x) when (VillagerFights.Refusal(x)) { }
        finally { outer.Restore(); }
    }

    // Ends a walk exactly once. The return to a post always belongs to the combat order.
    private IDisposable? End(VillagerWalk w, VillagerWalkState state, string? why, bool stop = true, bool defer = false)
    {
        if (w.Settled) return null;
        if (w.Session != Session())
        {
            state = VillagerWalkState.Interrupted;
            why = "the server world changed";
        }
        w.State = state;
        var e = w.Villager.Entity;
        if (_walks.TryGetValue(e, out var cur) && ReferenceEquals(cur, w)) _walks.Remove(e);
        // A refused read or reset must not prevent any independent release or strand Completion.
        void Attempt(Action action)
        {
            try { action(); }
            catch (Exception ex) when (VillagerFights.Refusal(ex))
            {
                if (state == VillagerWalkState.Arrived) state = VillagerWalkState.Unavailable;
                why = why == null ? ex.Message : $"{why}. {ex.Message}";
            }
        }

        WorldPosition? at = null;
        Action? notifyGone = null;
        object? follow = null, spot = null;
        // A manual command can install a different order before Finish. Cancellation of the
        // ticket or an inline completion can also retire the body after the first check.
        // Only the orders present at release are ours to invalidate.
        void InvalidateOrders(bool gone)
        {
            if (follow != null && ReferenceEquals(follow, Villagers.Follows.GenerationOf(e)) &&
                (gone || (!w.FollowTarget.IsNone && IncarnationOf(w.FollowTarget) != w.FollowIncarnation)))
                Attempt(() => Villagers.Follows.Stop(e));
            if (!gone) return;
            if (spot != null && ReferenceEquals(spot, Villagers.Holds.GenerationOf(e)))
                Attempt(() => Villagers.Holds.End(e));
            if (w.OrderGeneration is { } generation)
                Attempt(() => notifyGone = VillagerCombat.Fights.ForgetWalkOrder(e, generation));
        }

        void CheckResumption()
        {
            if (follow == null && spot == null && w.OrderGeneration == null) return;
            if (w.Session != Session() || !ServerThread() || !ServerLive()) return;
            InvalidateOrders(IncarnationOf(e) != w.Incarnation || NpcOf(e) != w.NpcId);
            if (notifyGone != null) { Attempt(notifyGone); notifyGone = null; }
        }

        Attempt(() =>
        {
            if (w.Incarnation == 0 || w.Session != Session() || !ServerThread() || !ServerLive()) return;
            if (w.Held || w.Fighter)
            {
                follow = Villagers.Follows.GenerationOf(e);
                spot = Villagers.Holds.GenerationOf(e);
            }
            var gone = IncarnationOf(e) != w.Incarnation || NpcOf(e) != w.NpcId;
            InvalidateOrders(gone);
            if (gone)
            {
                state = VillagerWalkState.Gone;
                why = "he left the world";
                return;
            }
            if (state != VillagerWalkState.Gone) at = PositionOf(e);
        });
        // The worker queue holds at most one pending move per (owner, entity). Withdraw it
        // even for task takeover or a manual command that needs no stop. Never touch another world.
        if (w.WorkerOwner != 0 && w.Session == Session() && ServerThread())
            Attempt(() => { if (VillagerWalkDriver.WithdrawWorker(w) && !w.WorkerDelivered) stop = false; });
        if (w.Widened) Attempt(() => ReleaseLeash(w));
        if (w.Held) Attempt(() => Unhold(e));
        if (!w.Fighter && at is { } here)
        {
            // A replacement may finish immediately or leave a paused spot in place.
            Attempt(() => CivilianResume(e));
            if (stop && w.Sent) Attempt(() =>
            {
                if (BusyWith(StateOf(e)) != null || FightOf(e) is { Mode: VillagerCombatMode.Fighting or VillagerCombatMode.Downed }) return;
                try
                {
                    StopWorker(w, here);
                    if (w.WorkerOwner != 0) _stops[w.NpcId] = w;
                }
                catch (Exception ex) when (VillagerFights.Refusal(ex)) { why = $"{why}. Stop refused: {ex.Message}"; }
            });
        }
        void Finish()
        {
            _callbacks.Add(w);  // nested callbacks keep every outer scope's restrictions
            try
            {
                if (notifyGone != null) { Attempt(notifyGone); notifyGone = null; }
                DropPath(w);
                Attempt(CheckResumption);
                if (LostIdentity(w) is { } lost && state != lost)
                {
                    state = lost;
                    why = lost == VillagerWalkState.Interrupted ? "the server world changed" : "the original villager is no longer available";
                    at = null;
                }
                w.Settle(state, at, why);
                Attempt(CheckResumption);
            }
            finally { _callbacks.RemoveAt(_callbacks.LastIndexOf(w)); }
        }
        if (defer) return new Completion(Finish);
        Finish();
        return null;
    }

    private VillagerWalk Done(VillagerWalk w, VillagerWalkState state, WorldPosition? at, string? why)
    {
        var e = w.Villager.Entity;
        if (_walks.TryGetValue(e, out var current) && ReferenceEquals(w, current)) _walks.Remove(e);
        w.Settle(state, at, why);
        return w;
    }

    private bool Retired(ModContext? mod) => mod != null &&
        (!mod.Alive || mod.Unloading || (_hooked.TryGetValue(mod, out var retirement) && retirement.Retired));

    private void HookRetired(ModContext? mod)
    {
        if (mod is null || _hooked.TryGetValue(mod, out _)) return;
        var retirement = new Retirement();
        _hooked.Add(mod, retirement);
        if (!TryWhenRetired(mod, () =>
        {
            retirement.Retired = true;
            if (!OnTickThread() || !ServerThread()) return;  // the pump observes retirement on the server
            RetireWalks(mod);
        })) retirement.Retired = true;
    }

    // A walk reads the live order dictionaries. Their owners can retire off-thread too.
    // The service tick still runs after a host loses the server, even without another creature step.
    internal void RetireOrder(ModContext mod, Action<bool> cleanup)
    {
        // Retirement hooks run in registration order. A fight or follow may have
        // registered first. Revoke its walks before that order can publish changes.
        void Retire(bool server)
        {
            if (server) RetireWalks(mod);
            cleanup(server);
        }
        if (OnTickThread() && (ServerThread() || Lifecycle.Phase == ServerPhase.Idle))
        {
            Retire(ServerThread());
            return;
        }
        _retiringOrders.Enqueue(Retire);
        if (Interlocked.Exchange(ref _retirementHooked, 1) == 0)
            ServiceTick.Add("villager order retirement", (in TickInfo _) =>
            {
                if (Lifecycle.Phase == ServerPhase.Idle) DrainRetirements(false);
                else if (ServerThread()) DrainRetirements(true);
            });
    }

    private void DrainRetirements(bool server)
    {
        while (_retiringOrders.TryDequeue(out var cleanup))
        {
            try { cleanup(server); }
            catch (Exception ex) when (VillagerFights.Refusal(ex))
            {
                Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: villager order retirement: " + ex.Message);
            }
        }
    }

    private void HookWorldStop()
    {
        if (!HooksWorldStop || Interlocked.Exchange(ref _stopHooked, 1) == 1) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            // A hosted world can disappear without WorldDestroy. Entry.ClientPre then runs the
            // serialized service tick in Idle, with no more server or creature steps.
            ServiceTick.Add("villager walk shutdown", (in TickInfo _) =>
            {
                if (Lifecycle.Phase != ServerPhase.Idle || (_walks.Count == 0 && _stops.Count == 0)) return;
                Clear();
            });
            Events.On<ServerStoppingEvent>(_ => Clear());
        }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException) { /* idle tick remains installed */ }
        finally { ModContext.CurrentMod = outer; }
    }

    /// <summary>The world stops: every walk ends Interrupted (kiln.routines forgets its holds with the world).</summary>
    internal void Clear()
    {
        _stoppingSession = Session();
        ExpireStops();
        EndBatch(_walks.Values, VillagerWalkState.Interrupted, "the server world stopped", stop: false);
    }

    private void RetireWalks(ModContext mod) =>
        EndBatch(_walks.Values.Where(w => ReferenceEquals(w.Mod, mod)), VillagerWalkState.Canceled, "the mod unloaded", stop: true);

    // Detach the entire retiring set before an inline continuation can observe a sibling.
    private void EndBatch(IEnumerable<VillagerWalk> batch, VillagerWalkState state, string reason, bool stop)
    {
        var finishes = new List<IDisposable>();
        foreach (var w in batch.ToList())
            if (End(w, state, reason, stop, defer: true) is { } finish)
                finishes.Add(finish);
        foreach (var finish in finishes) finish.Dispose();
    }

    /// <summary>villagers.walk and villagers.walk.fighting in the capability registry; true when villagers.walk is on.</summary>
    internal static bool Report()
    {
        if (Villagers.Walks.Scripted) return true;  // the harness owns the capability rows
        var off = WalkOff(Capabilities.Is, Capabilities.Why);
        if (off is null && !VillagerWalkDriver.WorkerHere)
            off = "kiln.creatures lacks worker commands or private range layers";
        if (off is null) ServiceCaps.Report(Villagers.WalkCapability, CapabilityState.Available);
        else ServiceCaps.Report(Villagers.WalkCapability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, off);
        var fighting = off is null ? FightingOff(Capabilities.Is, Capabilities.Why, VillagerWalkDriver.FighterHere) : $"needs {Villagers.WalkCapability}: {off}";
        if (fighting is null) ServiceCaps.Report(Villagers.WalkFightingCapability, CapabilityState.Available);
        else ServiceCaps.Report(Villagers.WalkFightingCapability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, fighting);
        return off is null;
    }

    /// <summary>Why villagers.walk is off; null when on. Pure.</summary>
    internal static string? WalkOff(Func<string, bool> on, Func<string, string> why)
    {
        foreach (var need in (string[])["kiln.creatures", "creatures.commands", Villagers.HoldCapability, "queries.path", WorldConcurrent.Capability, "world.entity_incarnation"])
            if (!on(need)) return $"needs {need}: {why(need)}";
        return null;
    }

    /// <summary>Why villagers.walk.fighting is off (villagers.walk being on); null when on. Pure.</summary>
    internal static string? FightingOff(Func<string, bool> on, Func<string, string> why, bool postWalk)
    {
        if (!on(VillagerCombat.Capability)) return $"needs {VillagerCombat.Capability}: {why(VillagerCombat.Capability)}";
        return postWalk ? null : "kiln.creatures lacks villager_return_to_post or brain inspection";
    }
}
