// SPDX-License-Identifier: MIT
// Villager.Follow and Villager.Stay: the bookkeeping, over the game side (IVillagerGame), so the rules are tested over a
// fake world (managed/tests/Kiln.Creatures.Tests). Pumped once a second per villager from the creature pump.
// Neither may move the villager's home: the game's bed upkeep drops a bed farther than the bed radius (50 m) from it, on
// both ends and for good (Living Legends, Marshall). The game's Reset, bed upkeep and leash: docs/re/creatures.md,
// "Home, leash and bed".

namespace Kiln;

/// <summary>What Follow and Stay need from the game. <see cref="GameVillagers"/> is the real one.</summary>
internal interface IVillagerGame
{
    /// <summary>Milliseconds of a monotonic clock.</summary>
    long NowMs { get; }

    /// <summary>The server world in this process (Lifecycle.ServerSession): entity ids mean nothing in another one.</summary>
    long Session { get; }

    bool TryGetPosition(EntityId entity, out WorldPosition position);

    /// <summary>Since 0.2.0-dev.31.34: the entity is in the air now (gliding, falling or flying, Kiln's character flight
    /// too: <see cref="CatchUpAir"/>); false when on the ground, or when that cannot be read.</summary>
    bool InAir(EntityId entity);

    /// <summary>Since 0.2.0-dev.32.3: its state machine now (DynamicActiveNpcState); Invalid when unreadable.</summary>
    VillagerState StateOf(EntityId entity);

    /// <summary>The game's NpcCommandEvent GoToPosition.</summary>
    void GoTo(Villager villager, WorldPosition at);

    /// <summary>The game's NpcCommandEvent Reset: teleports it and makes the point its home. Follow and Stay never send
    /// it (Villager.Teleport does, on purpose); the tests' fake world records it to check that.</summary>
    void Reset(Villager villager, WorldPosition at);

    /// <summary>Its home (ActiveNpcStateSaved.spawnPosition); false when unreadable or zero (the game's "none").</summary>
    bool TryGetHome(EntityId entity, out WorldPosition home);

    /// <summary>The engine's teleport (the Teleport component, fast travel's), which leaves the home alone: next to
    /// <paramref name="nextTo"/>, or at <paramref name="at"/> when that is None. Null when it could not start.</summary>
    Task? Move(Villager villager, WorldPosition at, EntityId nextTo);

    /// <summary>Its leash as it reads it now: max(targetRadius, bedRadius) + 1 m of its ActiveNpcState; NaN unknown.</summary>
    double LeashOf(Villager villager);

    /// <summary>Kiln's own layer on the villager's private ActiveNpcState copy: bedRadius = <paramref name="bedRadius"/>.
    /// False when refused.</summary>
    bool Widen(Villager villager, double bedRadius);

    /// <summary>Drops Kiln's layer; the villager reads the shared template again when no other layer is left. False when
    /// it could not run now (off the tick thread or without a server world: a mod unloading as a hosted world closes).</summary>
    bool Narrow(Villager villager);

    /// <summary>Drops Kiln's layer from every villager (kiln.creatures' release of Kiln's owner: off the tick thread it
    /// runs at the next Pre).</summary>
    void NarrowAll();

    /// <summary>Calls <paramref name="retired"/> when <paramref name="owner"/> (the mod that started a follow or a stay)
    /// unloads.</summary>
    void WhenRetired(object owner, Action retired);

    void Warn(string text);
}

/// <summary>The follows and stays Kiln runs, one per villager. Neither ever moves the villager's home
/// (ActiveNpcStateSaved.spawnPosition): a catch-up is the engine's teleport, a stay is a hold Kiln keeps with GoTo,
/// and the game's leash (a villager farther than max(targetRadius, bedRadius) + 1 m from home is teleported home) is
/// widened for this villager alone, in Kiln's layer on its private ActiveNpcState copy, only as far as it has to go.
/// Nothing of that is saved: a saved game keeps the home and the bed, and after a reload the leash is the game's
/// again.</summary>
internal sealed class VillagerFollows
{
    internal const long PumpMs = 1000;
    /// <summary>Kiln widens the leash once the villager (or a catch-up's destination) is within LeashTrigger m of it, to
    /// LeashMargin m beyond where he is (about 10 s of walking).</summary>
    internal const double LeashTrigger = 20, LeashMargin = 64;
    /// <summary>The widened leash grows in steps, so the copy is written rarely.</summary>
    internal const double LeashStep = 256;
    /// <summary>A stay walks the villager back when he is farther than HoldDistance + 2 m from the spot (villagers stop
    /// about 3 m short of a GoTo); beyond HoldCatchUp the engine's teleport brings him back.</summary>
    internal const double HoldDistance = 2, HoldCatchUp = 40;
    /// <summary>Since 0.2.0-dev.32 (Living Legends #45): a Follow is looked at every FollowPumpMs and aimed again (a new GoTo
    /// at where the target is now) while he walks, at most every ReAimMs: when the target has gone ReAimMetres on from his
    /// last aim, or he is within ArriveMetres of it (where the game's walk ends) while the target is beyond Follow's
    /// distance.</summary>
    internal const long FollowPumpMs = 500, ReAimMs = 500;
    internal const double ReAimMetres = 2, ArriveMetres = 3;
    /// <summary>A target within this of his aim has not moved for the arrival re-aim (a standing player's or creature's
    /// position drifts a little from one look to the next; a GoTo is a new path).</summary>
    internal const double StillMetres = 0.5;
    /// <summary>Since 0.2.0-dev.32.3 (Living Legends #48): a follower getting up out of bed (<see cref="GettingUp"/>) is
    /// waited for at most this long; then the Follow wakes him with its GoTo as before.</summary>
    internal const long GetUpMs = 8000;
    /// <summary>Since 0.2.0-dev.32.3 (Living Legends #50): a follower who moves less than HeadwayMetres in
    /// NoPathCatchUpMs (Follow's default; VillagerFollowOptions.NoPathCatchUp) while the target is farther than his start
    /// distance has no path to it, and is caught up.</summary>
    internal const long NoPathCatchUpMs = 6000;
    internal const double HeadwayMetres = 1;

    internal sealed class Entry
    {
        public required Villager V;
        public EntityId Target;          // Follow: whom; None for a stay
        public object? WalkGeneration;    // only allocated when a walk releases this order
        public WorldPosition? Spot;      // Stay: where
        public double Distance, CatchUp;
        public long NextMs, Session;
        public object? Owner;
        public WorldPosition? Home;      // his home, read again at each pump (Villager.SetHome)
        public double Leash = double.NaN;  // the leash the villager reads now
        public bool Widened;             // Kiln's layer is on
        public bool NoWiden;             // the copy was refused: not asked again
        public Task? Moving;             // a catch-up in flight
        public bool Looked;              // since 0.2.0-dev.31.33: the Follow's first look is over (Wake)
        // since 0.2.0-dev.32 (Living Legends #45)
        public double Start;             // a Follow sets off beyond this (Distance + 2 m unless FollowWith said)
        public bool ReAim = true;        // aimed again while he walks
        public WorldPosition? Aim;       // the GoTo he walks now (none: standing by)
        public long AimMs;
        // since 0.2.0-dev.32.3 (Living Legends #48): getting up out of bed since (-1: not), and given up on in this Follow
        public long UpSinceMs = -1;
        public bool UpGivenUp;
        // since 0.2.0-dev.32.3 (Living Legends #50): the no-path catch-up (0: never), and where and since when he stands
        public long NoPathMs;
        public WorldPosition? StandFrom;
        public long StandMs;
    }

    /// <summary>Villager.FollowWith's options, checked before anything changes.</summary>
    internal static void Check(VillagerFollowOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!double.IsFinite(options.Distance) || options.Distance < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.Distance, "Distance must be finite and 0 m or more");
        if (double.IsNaN(options.CatchUp))
            throw new ArgumentOutOfRangeException(nameof(options), options.CatchUp, "CatchUp is a number (0 or less: never)");
        if (options.StartDistance is { } start && (!(start >= options.Distance) || double.IsInfinity(start)))
            throw new ArgumentOutOfRangeException(nameof(options), start, "StartDistance is finite and at least Distance");
        if (options.Distance < 1)
            SoftLimits.WarnOnce("VillagerFollows.Distance",
                () => $"Villager.FollowWith: Distance {options.Distance:G} m is below the tested 1 m minimum; under 1 m the villager may crowd or bump the target");
    }

    private readonly Dictionary<EntityId, Entry> _all = [];
    private readonly IVillagerGame _game;

    /// <summary>Since 0.2.0-dev.31.33: a Follow ended (stopped, its villager or target gone, another world, a Stay in its
    /// place): Kiln's hold on the villager goes (VillagerHolds.cs). Null in the tests.</summary>
    internal Action<EntityId>? FollowEnded;

    /// <summary>Since 0.2.0-dev.31.33: a follower's look before the walk (the villager, the target's position, whether it
    /// is the Follow's first look); true when it sent the villager a GoTo of its own (a sleeper or a busy villager woken).
    /// Null in the tests.</summary>
    internal Func<Villager, WorldPosition, bool, bool>? Wake;

    /// <summary>Since 0.2.0-dev.32.3 (Living Legends #48): the follower is getting up out of bed the game's way (his
    /// hold has kiln.routines finish his Sleep; FinishTask puts him beside the bed). While it says so (at most
    /// <see cref="GetUpMs"/>) the Follow sends him nothing: no GoTo, no catch-up. Null in the tests.</summary>
    internal Func<Villager, bool>? GettingUp;

    /// <summary>Since 0.2.0-dev.32.3 (Living Legends #51): a Stay ended (stopped, its villager gone, another world, a Follow
    /// in its place): its home-keeping hold goes (VillagerHolds.ForStay). Null in the tests.</summary>
    internal Action<EntityId>? StayEnded;
    private bool _warnedNoWiden;
    // the mods whose unload ends their follows and stays (Follow and Stay alike)
    private readonly HashSet<object> _owners = [];
    // Kiln's layers that could not be dropped when their follow or stay ended (a mod unloading off the tick thread as
    // a hosted world closes): dropped at the next pump, on the tick
    private readonly List<(Villager V, long Session)> _undropped = [];
    // Kiln's layers may be left on villagers of an older server world: kiln.creatures keeps a copy until its villager
    // is gone, and an entity id of the next world can name the same villager again (a hosted world loaded again in the
    // same game). Then all of Kiln's layers go at the next pump, before this world's follows widen anything.
    private bool _dropAll;

    internal VillagerFollows(IVillagerGame game) => _game = game;

    internal int Count => _all.Count;

    /// <summary>A Follow runs (not a stay).</summary>
    internal bool IsFollowing(EntityId entity) => _all.TryGetValue(entity, out var f) && f.Spot is null && f.Session == _game.Session;

    /// <summary>Since 0.2.0-dev.32.3: a Stay runs (not a Follow).</summary>
    internal bool IsStaying(EntityId entity) => _all.TryGetValue(entity, out var f) && f.Spot is not null && f.Session == _game.Session;

    internal bool CanPause(EntityId e, ModContext? owner) =>
        !_all.TryGetValue(e, out var f) || f.Session != _game.Session ||
        (ReferenceEquals(f.Owner, owner) && f.Moving is not { IsCompleted: false } &&
            (f.Spot != null || _game.TryGetPosition(f.Target, out _)));

    internal object? GenerationOf(EntityId e) =>
        _all.TryGetValue(e, out var f) && f.Session == _game.Session ? f.WalkGeneration ??= new() : null;

    internal EntityId TargetOf(EntityId e) => IsFollowing(e) ? _all[e].Target : EntityId.None;

    internal void AfterWalk(EntityId e)
    {
        if (!_all.TryGetValue(e, out var f) || f.Session != _game.Session) return;
        f.Aim = f.StandFrom = null;  // time spent walking elsewhere is not a failed Follow
        f.NextMs = 0;
        ReachNow(f);
    }

    internal void Follow(Villager v, EntityId target, double distance, double catchUp, object? owner, double? start = null, bool reAim = true,
        long noPathMs = NoPathCatchUpMs)
    {
        if (!double.IsFinite(distance) || distance < 0)
            throw new ArgumentOutOfRangeException(nameof(distance), distance, "Distance must be finite and 0 m or more");
        if (distance < 1)
            SoftLimits.WarnOnce("VillagerFollows.Distance",
                () => $"Villager.Follow: Distance {distance:G} m is below the tested 1 m minimum; under 1 m the villager may crowd or bump the target",
                owner as ModContext, scope: this, sink: _game.Warn);
        var f = Take(v, owner);
        if (f.Spot is not null) StayEnded?.Invoke(v.Entity);  // since 0.2.0-dev.32.3: a Follow in a Stay's place
        f.Target = target;
        f.Spot = null;
        f.Distance = distance;
        f.CatchUp = catchUp;
        f.NextMs = 0;
        f.Looked = false;
        f.Start = Math.Max(f.Distance, start ?? f.Distance + 2);
        f.ReAim = reAim;
        f.Aim = null;
        f.UpSinceMs = -1;
        f.UpGivenUp = false;
        f.NoPathMs = Math.Max(0, noPathMs);
        f.StandFrom = null;
        ReachNow(f);
    }

    // Since 0.2.0-dev.32.3 (Living Legends: "Come with me" from a Wait): a Follow or Stay widens the leash for where he stands
    // when it starts, not only at its first pump. Release() (or HoldAt's end) took the hold's layer off at once, so a game
    // step before that pump saw the game's own leash (51 m), took a villager far from home there, and the pump then found
    // him far from the target and caught up at once. A try: a refusal here is the pump's to decide (and to warn about).
    private void ReachNow(Entry f)
    {
        if (!_game.TryGetPosition(f.V.Entity, out var me)) return;
        if (_game.TryGetHome(f.V.Entity, out var home)) f.Home = home;
        Reach(f, me, soft: true);
    }

    /// <summary>Holds the villager where he stands. False when he has no position, or already stays within reach of
    /// this spot (Living Legends' job loop calls Stay every 2 s at a station: nothing new is sent).</summary>
    internal bool Stay(Villager v, object? owner)
    {
        if (!_game.TryGetPosition(v.Entity, out var p))
        {
            Stop(v.Entity);
            return false;
        }
        if (_all.TryGetValue(v.Entity, out var held) && held.Session == _game.Session && held.Spot is { } s &&
            s.DistanceTo(p) <= HoldDistance + 2)
        {
            held.Owner = owner;
            Watch(owner);
            return false;
        }
        if (_all.TryGetValue(v.Entity, out var was) && was.Spot is null && was.Session == _game.Session) FollowEnded?.Invoke(v.Entity);
        var f = Take(v, owner);
        f.Target = EntityId.None;
        f.Spot = p;
        f.Distance = HoldDistance;
        f.CatchUp = HoldCatchUp;
        f.NextMs = _game.NowMs + PumpMs;
        ReachNow(f);       // since 0.2.0-dev.32.3: his leash reaches the spot before the next game step
        _game.GoTo(v, p);  // stops a walk he is on (the game ignores it in state Start, where he stands anyway)
        return true;
    }

    // The villager's entry: a running one keeps its home and leash (a Follow turning into a Stay widens nothing again).
    private Entry Take(Villager v, object? owner)
    {
        var session = _game.Session;
        // A native copy can survive a hosted world's stop. Drop its old layers before reading the new entry's leash,
        // not at the next pump after ReachNow has trusted (or widened over) that stale copy.
        if (_dropAll || _undropped.Count > 0 || _all.Values.Any(x => x.Session != session)) DropLeftovers(session);
        _all.TryGetValue(v.Entity, out var f);
        if (f == null)
        {
            f = new Entry
            {
                V = v, Session = _game.Session, Home = _game.TryGetHome(v.Entity, out var h) ? h : null, Leash = _game.LeashOf(v),
            };
            _all[v.Entity] = f;
        }
        f.WalkGeneration = null; // Take can reuse the entry for a different order
        f.Owner = owner;  // a catch-up in flight stays tracked: one teleport at a time
        Watch(owner);
        return f;
    }

    // The owner's unload ends its follows and stays, whichever of Follow and Stay it called first.
    private void Watch(object? owner)
    {
        if (owner == null || !_owners.Add(owner)) return;
        _game.WhenRetired(owner, () =>
        {
            if (owner is ModContext { Alive: false } mod) Villagers.Walks.RetireOrder(mod, Cleanup);
            else Cleanup(true);
        });

        void Cleanup(bool server)
        {
            _owners.Remove(owner);
            if (server) { Retire(owner); return; }
            foreach (var f in _all.Values.Where(f => ReferenceEquals(f.Owner, owner)).ToList())
            {
                _all.Remove(f.V.Entity);
                _dropAll |= f.Widened;
            }
        }
    }

    // An entry of an older server world: its entity id names another entity now, so nothing is sent for it; a layer
    // it had is dropped with all of Kiln's at the next pump.
    private void Forget(Entry f)
    {
        _all.Remove(f.V.Entity);
        if (f.Spot is null) FollowEnded?.Invoke(f.V.Entity);
        else StayEnded?.Invoke(f.V.Entity);
        if (f.Widened) _dropAll = true;
    }

    /// <summary>Ends a follow or a stay: Kiln's leash layer goes, and the game's leash takes a villager who is farther
    /// from home than his leash home (its own teleport), with the home and the bed as they were.</summary>
    internal void Stop(EntityId entity)
    {
        if (!_all.TryGetValue(entity, out var f)) return;
        if (f.Session != _game.Session)
        {
            Forget(f);
            return;
        }
        _all.Remove(entity);
        if (f.Spot is null) FollowEnded?.Invoke(entity);
        else StayEnded?.Invoke(entity);
        Release(f);
    }

    private void Release(Entry f)
    {
        if (!f.Widened) return;
        f.Widened = false;
        if (!_game.Narrow(f.V)) _undropped.Add((f.V, f.Session));
    }

    // Kiln's layers that are still on villagers without a follow or stay that needs them: those of this world are
    // dropped one by one, those of an older world all at once (before anything of this world is widened: the entries
    // of an older world are forgotten at the start of this world's first pump).
    private void DropLeftovers(long session)
    {
        foreach (var f in _all.Values.Where(f => f.Session != session).ToList()) Forget(f);
        if (_undropped.Count > 0)
        {
            foreach (var (v, s) in _undropped)
            {
                if (s != session) _dropAll = true;
                else if (!(_all.TryGetValue(v.Entity, out var f) && f.Widened)) _game.Narrow(v);  // unless a new one widened it
            }
            _undropped.Clear();
        }
        if (!_dropAll) return;
        _dropAll = false;
        _game.NarrowAll();
        // defensive: a layer of this world went with them; it is widened again in this pump
        foreach (var f in _all.Values.Where(f => f.Widened))
        {
            f.Widened = false;
            f.Leash = _game.LeashOf(f.V);
            f.NextMs = 0;
        }
    }

    /// <summary>Since 0.2.0-dev.31.33: a mod's <c>Villager.SetRanges</c> or <c>ResetRanges</c> changed the layers of this
    /// villager's private copy, and the layer written last is the one the game reads. Kiln's widened leash goes back on top
    /// (it is wider than any SetRanges: <c>Villager.MaxRange</c> is 256 m, Kiln widens in steps of LeashStep), so a mod's
    /// smaller value written during a long Follow never brings the follower home; a leash Kiln has not widened is read
    /// again and widened at once if the villager stands farther out than the new ranges reach.</summary>
    internal void RangesChanged(EntityId entity)
    {
        if (!_all.TryGetValue(entity, out var f) || f.Session != _game.Session) return;
        if (f.Widened && _game.Widen(f.V, f.Leash - 1)) return;
        f.Leash = _game.LeashOf(f.V);
        if (_game.TryGetPosition(f.V.Entity, out var me)) Reach(f, me);
    }

    /// <summary>The owner (a mod) unloads: its follows and stays end.</summary>
    internal void Retire(object owner)
    {
        foreach (var f in _all.Values.Where(f => ReferenceEquals(f.Owner, owner)).ToList()) Stop(f.V.Entity);
    }

    internal void Pump()
    {
        var session = _game.Session;
        if (_dropAll || _undropped.Count > 0 || _all.Values.Any(f => f.Session != session)) DropLeftovers(session);
        if (_all.Count == 0) return;
        var now = _game.NowMs;
        foreach (var f in _all.Values.ToList())
        {
            if (now < f.NextMs) continue;
            if (Villagers.Walks.IsWalking(f.V.Entity)) continue;  // since 0.2.0-dev.33.3: a WalkTo leads him; the Follow or Stay waits
            f.NextMs = now + (f.Spot is null && f.ReAim ? FollowPumpMs : PumpMs);
            if (!_game.TryGetPosition(f.V.Entity, out var me))
            {
                Stop(f.V.Entity);  // despawned
                continue;
            }
            // since 0.2.0-dev.31.33: his home as it is now (Villager.SetHome may have moved it), the one the game's leash
            // measures from; an unreadable one keeps the last
            if (_game.TryGetHome(f.V.Entity, out var home)) f.Home = home;
            WorldPosition to;
            if (f.Spot is { } spot) to = spot;
            else if (!_game.TryGetPosition(f.Target, out to))
            {
                Stop(f.V.Entity);
                continue;
            }
            var d = me.DistanceTo(to);
            // since 0.2.0-dev.32.3 (Living Legends #48): asleep in his bed, a GoTo would leave him standing on it; his hold
            // gets him up the game's way, and a catch-up now would be undone by FinishTask's teleport back to the bedside
            if (f.Spot is null && !f.UpGivenUp && GettingUp?.Invoke(f.V) == true)
            {
                if (f.UpSinceMs < 0) f.UpSinceMs = now;
                if (now - f.UpSinceMs < GetUpMs)
                {
                    f.Aim = null;
                    f.Looked = true;  // up, he stands in the hold's Idle: nothing of his own to wake him from
                    Reach(f, me);
                    continue;
                }
                f.UpGivenUp = true;  // the game did not get him up: Wake's GoTo below, as before
            }
            else f.UpSinceMs = -1;
            if (f.CatchUp > 0 && d > f.CatchUp)
            {
                // since 0.2.0-dev.31.34 (Living Legends #34): no catch-up while the target is in the air (a glide, a fall,
                // a flight): the engine's ground search looks only about 10 m around the spot beside it, so the follower
                // would land in the air, fall, fall behind and be teleported again. He walks after it meanwhile, with his
                // leash out to where it is (the walk below may go past his leash, and the game would take him home), and
                // the catch-up goes at the first pump after it landed.
                if (f.Spot is null && _game.InAir(f.Target)) Reach(f, to);
                else
                {
                    if (f.Moving is { IsCompleted: false }) continue;
                    if (Reach(f, to) && (f.Moving = _game.Move(f.V, to, f.Spot is null ? f.Target : EntityId.None)) != null)
                    {
                        f.Aim = null;  // he lands next to it: a new walk when it walks off
                        continue;
                    }
                }
            }
            Reach(f, me);
            if (f.Spot is null && NoPath(f, me, to, d, now))
            {
                f.Aim = null;  // he lands next to it: a new walk when it walks off
                continue;
            }
            var first = !f.Looked;
            f.Looked = true;
            if (f.Spot is null && Wake?.Invoke(f.V, to, first) == true)
            {
                // asleep or busy: a GoTo at once
                f.Aim = to;
                f.AimMs = now;
                continue;
            }
            if (f.Spot is null && f.ReAim) Walk(f, me, to, d, now);
            else if (d > (f.Spot is null ? f.Start : f.Distance + 2)) _game.GoTo(f.V, to);  // a stay; a Follow without ReAim
        }
    }

    // Since 0.2.0-dev.32 (Living Legends #45): a Follow's walk. He sets off once the target is farther than Start; while
    // he walks, the GoTo is aimed again at where the target is now (the target went ReAimMetres on from his aim, or he is
    // at his old aim while the target has moved StillMetres or more and is still beyond Distance), at most every ReAimMs; once within Distance, that walk ends
    // where it ends. Before, a GoTo went once a second only while the target was beyond Distance + 2: he reached the old
    // point, stood, and set off again a few metres later (a GoTo is a new path, so at most two a second per follower).
    private void Walk(Entry f, WorldPosition me, WorldPosition to, double d, long now)
    {
        if (f.Aim is not { } aim)
        {
            if (d > f.Start) Aim(f, to, now);
            return;
        }
        if (d <= f.Distance)
        {
            f.Aim = null;
            return;
        }
        var since = now - f.AimMs;
        var moved = to.DistanceTo(aim);
        if ((since >= ReAimMs && (moved >= ReAimMetres || (moved >= StillMetres && me.DistanceTo(aim) <= ArriveMetres))) ||
            (since >= PumpMs && d > f.Start))  // Follow's own once a second while far (a walk the game cut short)
            Aim(f, to, now);
    }

    // Since 0.2.0-dev.32.3 (Living Legends #50): no headway (less than HeadwayMetres) for NoPathMs while the target is farther
    // than Start: the game has no path for him to it (a bridge, a ladder, a platform he cannot walk onto). Its walk ends
    // where he stands; before kiln.routines' no-roam hold its roam then walked him toward home, and the gap never reached
    // CatchUp. He is caught up as there. The time runs only while he could walk (Idle, DecideTask, Roam; not while a player
    // talks to him, WaitingCloseToPlayer, nor in a socializing call), the target is on the ground and no teleport is in
    // flight. True when a catch-up started.
    private bool NoPath(Entry f, WorldPosition me, WorldPosition to, double d, long now)
    {
        if (f.NoPathMs <= 0) return false;
        if (d <= f.Start || f.Moving is { IsCompleted: false } || _game.InAir(f.Target) || !CouldWalk(_game.StateOf(f.V.Entity)))
        {
            f.StandFrom = null;
            return false;
        }
        if (f.StandFrom is not { } from || me.DistanceTo(from) >= HeadwayMetres)
        {
            f.StandFrom = me;
            f.StandMs = now;
            return false;
        }
        if (now - f.StandMs < f.NoPathMs) return false;
        f.StandFrom = null;
        return Reach(f, to) && (f.Moving = _game.Move(f.V, to, f.Target)) != null;
    }

    // the states a follower stands in when his walk ended (or went nowhere); unreadable counts as one
    private static bool CouldWalk(VillagerState s) =>
        s is VillagerState.Idle or VillagerState.DecideTask or VillagerState.Roam or VillagerState.Invalid;

    private void Aim(Entry f, WorldPosition to, long now)
    {
        f.Aim = to;
        f.AimMs = now;
        _game.GoTo(f.V, to);
    }

    // Makes the villager's leash reach `at` with LeashMargin to spare once `at` comes within LeashTrigger of it. False
    // when it cannot (no copy on this build) and `at` is beyond the leash he has. Soft (a Follow's or Stay's start): a
    // refusal changes nothing (NoWiden and its warning are the pump's).
    private bool Reach(Entry f, WorldPosition at, bool soft = false)
    {
        if (f.Home is not { } home) return true;  // no home: the game has nothing to pull him back to
        var away = home.DistanceTo(at);
        if (!double.IsNaN(f.Leash) && away <= f.Leash - LeashTrigger) return true;
        if (f.NoWiden) return !double.IsNaN(f.Leash) && away <= f.Leash;
        var radius = Math.Ceiling((away + LeashMargin) / LeashStep) * LeashStep;
        if (_game.Widen(f.V, radius))
        {
            f.Widened = true;
            f.Leash = double.IsNaN(f.Leash) ? radius + 1 : Math.Max(f.Leash, radius + 1);
            return true;
        }
        if (soft) return false;
        f.NoWiden = true;  // asked once per villager: a refusal is the build's, and native logs each one
        if (!_warnedNoWiden)
        {
            _warnedNoWiden = true;
            _game.Warn($"villager {f.V.Entity}: the game's leash cannot be widened on this build (kiln.creatures' private " +
                       $"ActiveNpcState copy refused): followers and stays stay within {f.Leash:F0} m of home; the game " +
                       "takes a villager farther out home");
        }
        return !double.IsNaN(f.Leash) && away <= f.Leash;
    }
}

/// <summary>The real game: kiln.world reads and teleports, kiln.creatures' NpcCommandEvent and private template copies.</summary>
internal sealed unsafe class GameVillagers : IVillagerGame
{
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    // Kiln's own owner of the leash layer: a mod's Ai.Reset or CreatureRef.Reset never drops it, and it never drops a mod's.
    // Since 0.2.0-dev.31.33 Villager.HoldAt widens with an owner of its own ("kiln.villagers:hold", VillagerHolds.cs), so
    // neither one's NarrowAll drops the other's layers.
    private readonly Creatures.OwnerKey Owner;

    internal GameVillagers(string owner = "kiln.villagers:leash") => Owner = Creatures.OwnerKey.Named(owner);
    private const string Npc = "ActiveNpcState", BedRadius = "searchTargetSetup.bedRadius", TargetRadius = "searchTargetSetup.targetRadius";

    public long NowMs => Clock.ElapsedMilliseconds;
    public long Session => Lifecycle.ServerSession;
    public bool TryGetPosition(EntityId entity, out WorldPosition position) => World.TryGetPosition(entity, out position);
    // CatchUpAir (Guarding.cs): read in the server world (a dedicated server or the host); an entity Kiln cannot read
    // (kiln.players unavailable) counts as not in the air.
    public bool InAir(EntityId entity) => CatchUpAir.InAir(entity);
    public VillagerState StateOf(EntityId entity) =>
        World.TryRead<byte>(entity, "DynamicActiveNpcState", out var s) ? (VillagerState)s : VillagerState.Invalid;
    public void GoTo(Villager villager, WorldPosition at) => Villagers.Send(1, villager.NpcId, at, 0);
    public void Reset(Villager villager, WorldPosition at) => Villagers.Send(0, villager.NpcId, at, 0);

    // ActiveNpcStateSaved (48 B on 26430253): spawnPosition float3 at +0 (sigdb types; docs/re/creatures.md 7.6).
    public bool TryGetHome(EntityId entity, out WorldPosition home) => ReadHome(entity, out home);

    /// <summary>Its home now; false when unreadable or zero (the game's "none"). Villager.Home reads it too.</summary>
    internal static bool ReadHome(EntityId entity, out WorldPosition home)
    {
        home = default;
        if (!World.TryRead<System.Numerics.Vector3>(entity, "ActiveNpcStateSaved", out var h)) return false;
        if (!float.IsFinite(h.X) || !float.IsFinite(h.Y) || !float.IsFinite(h.Z) || h == System.Numerics.Vector3.Zero) return false;
        home = new WorldPosition(h.X, h.Y, h.Z);
        return true;
    }

    public Task? Move(Villager villager, WorldPosition at, EntityId nextTo)
    {
        if (!Teleport.Available) return null;
        try
        {
            return nextTo.IsNone
                ? Teleport.To(villager.Entity, at, new TeleportOptions { FindGround = true })
                : Teleport.ToEntity(villager.Entity, nextTo);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException)
        {
            return null;
        }
    }

    public double LeashOf(Villager villager)
    {
        var t = CreaturesNative.T;
        if (t == null) return double.NaN;
        var target = Read(t, villager.Entity, TargetRadius);
        var bed = Read(t, villager.Entity, BedRadius);
        return double.IsNaN(target) || double.IsNaN(bed) ? double.NaN : Math.Max(target, bed) + 1;
    }

    private static double Read(CreaturesNative.Table* t, EntityId e, string path)
    {
        var cs = new CreaturesNative.Utf8(Npc);
        var ps = new CreaturesNative.Utf8(path);
        var buf = stackalloc byte[64];
        nuint len = 0;
        uint priv = 0;
        int rc;
        fixed (byte* a = cs.Bytes)
        fixed (byte* b = ps.Bytes)
            rc = t->AiGet(e.Value, cs.Str(a), ps.Str(b), buf, 64, &len, &priv);
        return rc == CreaturesNative.Ok && double.TryParse(System.Text.Encoding.UTF8.GetString(buf, (int)len),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : double.NaN;
    }

    public bool Widen(Villager villager, double bedRadius)
    {
        var t = CreaturesNative.T;
        if (t == null) return false;
        var cs = new CreaturesNative.Utf8(Npc);
        var ps = new CreaturesNative.Utf8(BedRadius);
        var vs = new CreaturesNative.Utf8(bedRadius.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        fixed (byte* a = cs.Bytes)
        fixed (byte* b = ps.Bytes)
        fixed (byte* d = vs.Bytes)
            return t->AiSet(Owner.Native, villager.Entity.Value, cs.Str(a), ps.Str(b), vs.Str(d)) == CreaturesNative.Ok;
    }

    public bool Narrow(Villager villager)
    {
        var t = CreaturesNative.T;
        if (t == null) return true;  // no kiln.creatures: no layer either
        var cs = new CreaturesNative.Utf8(Npc);
        var ps = new CreaturesNative.Utf8(BedRadius);
        uint n = 0;
        fixed (byte* a = cs.Bytes)
        fixed (byte* b = ps.Bytes)
            return t->AiReset(Owner.Native, villager.Entity.Value, cs.Str(a), ps.Str(b), &n) == CreaturesNative.Ok;
    }

    public void NarrowAll()
    {
        var t = CreaturesNative.T;
        if (t != null) t->ReleaseOwner(Owner.Native);
    }

    public void WhenRetired(object owner, Action retired)
    {
        if (owner is ModContext mod) mod.Retiring += retired;
    }

    public void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: " + text);
}
