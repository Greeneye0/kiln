// SPDX-License-Identifier: MIT
// BuffGainedEvent / BuffEndedEvent and the take-off half of buff immunities (since 0.2.0-dev.32.37).
//
// The game has no buff-gained or buff-ended callback Kiln can attach to on every path (applyBuff the native is one of
// several callers of applyBuffCore: sequences' ApplyBuffEvent, foods and potions call it directly, and a buff's end is its
// entity's lifetime running out), so Kiln compares the buff slots of the entities it watches once a step: one
// kiln.playerstate read per entity (the BuffContainer and each buff's BuffNetworkData), into arrays kept from step to
// step. A step where nothing changed allocates nothing and posts nothing; an event is built only when a slot changed and
// someone subscribes. Nothing here touches the disk.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>One buff slot as the watch reads it.</summary>
internal struct BuffSlotRead
{
    public uint Id, Entity;
    public BuffSlots Slot;
    public long EndNs;
    public int Level;
}

/// <summary>What the buff watch needs of the game. <see cref="GameBuffWatch"/> is the real one.</summary>
internal interface IBuffWatchGame
{
    /// <summary>A server world runs (its buff slots can be read).</summary>
    bool Running { get; }
    /// <summary>The server world's session: a new world starts over.</summary>
    long Session { get; }
    /// <summary>Changes when players join or leave.</summary>
    ulong RosterVersion { get; }
    /// <summary>The players in game, into <paramref name="into"/> (cleared first). False when the players cannot be read
    /// now (the watch then keeps the players it had); <paramref name="complete"/> false when a player in game has no entity
    /// yet (the watch asks again soon).</summary>
    bool Roster(List<EntityId> into, out bool complete);
    /// <summary>The entity's buff slots into <paramref name="into"/>: how many, -1 when the entity has no buff slots (it
    /// left the world), -2 when they cannot be read this step.</summary>
    int Read(EntityId entity, Span<BuffSlotRead> into);
    /// <summary>The server's program time in ns (the clock of a buff's end); 0 when unknown.</summary>
    long NowNs(EntityId entity);
    bool WantGained { get; }
    bool WantEnded { get; }
    void Post(KilnEvent e);
    /// <summary>The game's removeBuff of the buff (Abilities.RemoveBuff), for an immunity.</summary>
    void Remove(EntityId target, uint buff);
    void Warn(string text);
}

/// <summary>The buff watch: which entities are watched, their slots at the previous step, and the diff.</summary>
internal sealed class BuffWatch
{
    /// <summary>Slots an entity has: 4 food, 128 buffs (16 window + 112 bank since 0.2.0-dev.33.38), 16 debuffs,
    /// rested and terrain (150).</summary>
    internal const int MaxSlots = 150;
    /// <summary>A buff gone this close to its end (or after) ran out.</summary>
    internal const long ExpirySlackNs = 100_000_000;
    /// <summary>Steps an immunity waits for its removal before it asks the game again.</summary>
    internal const ulong RemoveRetrySteps = 30;
    /// <summary>Steps a note of Kiln's own removal is kept for the end it explains.</summary>
    internal const ulong RemovedNoteSteps = 120;
    /// <summary>The players are listed again this often (steps) while one in game had no entity yet or the list could not
    /// be read, besides at every join and leave.</summary>
    internal const ulong RosterEvery = 60;
    /// <summary>Otherwise this often (steps): a player whose entity changed without a join or a leave. Listing the players
    /// allocates, so a quiet step does not.</summary>
    internal const ulong RosterFallbackEvery = 600;

    private sealed class Watched(EntityId entity)
    {
        public readonly EntityId Entity = entity;
        public readonly BuffSlotRead[] Prev = new BuffSlotRead[MaxSlots];
        public int Count;
        public bool Seen;   // Prev holds a read (the first read is no gain)
        public bool Player; // in the roster
        public bool WasPlayer;  // in the roster before it was read again
        public int Asked;   // WatchBuffs handles on it
        public bool Keep;   // set while the watched set is made again
    }

    private readonly IBuffWatchGame _game;
    private readonly Dictionary<uint, Watched> _watched = new();
    private readonly List<uint> _gone = new();
    private List<EntityId> _roster = new(64), _rosterRead = new(64);  // swapped at each read; room for every player
    private readonly BuffSlotRead[] _cur = new BuffSlotRead[MaxSlots];
    // Pre-sized scratch tables for O(n) zero-allocation multiset diffs when slots reorder (e.g. window <-> bank) or change.
    private readonly Dictionary<uint, int> _prevCounts = new(MaxSlots);
    private readonly Dictionary<uint, int> _curCounts = new(MaxSlots);
    private readonly Dictionary<uint, int> _seenRank = new(MaxSlots);
    private readonly Dictionary<ulong, (string? Mod, ulong Step)> _removedBy = new();
    private readonly Dictionary<ulong, ulong> _removing = new();
    private readonly List<ulong> _stale = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<EntityId> _unasked = new(), _askedLater = new();
    private bool _inStep;  // a handler of an event posted by the step asks: the watched set changes at the next step
    private ulong _step, _rosterVersion = ulong.MaxValue, _rosterAt, _immunityVersion = ulong.MaxValue;
    private long _session = long.MinValue;
    private bool _watchingPlayers, _rosterComplete;
    private int _hooked;
    private IDisposable? _tick;

    internal BuffWatch(IBuffWatchGame game, BuffImmunities immunities)
    {
        _game = game;
        Immunities = immunities;
    }

    internal BuffImmunities Immunities { get; }

    /// <summary>Steps run (tests).</summary>
    internal ulong StepCount => _step;

    /// <summary>The entities watched now (tests, diagnostics).</summary>
    internal int WatchedCount => _watched.Count;

    internal bool IsWatching(EntityId e) => _watched.ContainsKey(e.Value);

    /// <summary>Kiln's own step (not a mod's, which would end with that mod), at the first subscriber, immunity or
    /// WatchBuffs.</summary>
    internal void Hook()
    {
        if (Interlocked.Exchange(ref _hooked, 1) == 1) return;
        var outer = ModContext.CurrentMod;
        using var noModFlow = ModAttribution.WithoutModFlow();
        ModContext.CurrentMod = null;
        try
        {
            _tick = ServiceTick.Add("kiln.abilities buff watch", (in TickInfo _) =>
            {
                try { Step(); }
                catch (Exception e) { _game.Warn(e.Message); }
            });
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>A mod watches <paramref name="entity"/> (WatchBuffs); <paramref name="on"/> false lets go of one ask.</summary>
    internal void Ask(EntityId entity, bool on)
    {
        if (entity.IsNone) return;
        if (_inStep)
        {
            (on ? _askedLater : _unasked).Enqueue(entity);
            return;
        }
        if (!_watched.TryGetValue(entity.Value, out var w))
        {
            if (!on) return;
            _watched[entity.Value] = w = new Watched(entity);
        }
        w.Asked = Math.Max(0, w.Asked + (on ? 1 : -1));
        if (!on && w.Asked == 0 && !w.Player && !Immunities.Targets(entity.Value)) _watched.Remove(entity.Value);
    }

    /// <summary>Kiln's RemoveBuff took the buff off (the game's answer): the end it causes is a removal by that mod.</summary>
    internal void NoteRemoved(EntityId target, uint buff, string? mod)
    {
        if (!_watched.ContainsKey(target.Value)) return;
        _removedBy[Key(target.Value, buff)] = (mod, _step);
    }

    /// <summary>Lets go of one ask: now on the tick thread, else at the next step.</summary>
    internal void Unask(EntityId entity, bool onTickThread)
    {
        if (onTickThread) Ask(entity, false);
        else _unasked.Enqueue(entity);
    }

    internal static ulong Key(uint entity, uint buff) => ((ulong)entity << 32) | buff;

    /// <summary>The server world closes (any thread): the immunities of one entity end with it. The watched set starts over
    /// at the next world's first step (its session).</summary>
    internal void WorldStopping() => Immunities.EndTargeted(BuffImmunityEnd.WorldEnded);

    private int _stopHooked;

    /// <summary>Kiln's own handler of the server world's stop, at the first immunity (no step runs after the world closes,
    /// the next one is the next world's: so no immunity of one entity outlives its world for IsImmune, Active or a client
    /// back in its menu).</summary>
    internal void HookStop()
    {
        if (Interlocked.Exchange(ref _stopHooked, 1) == 1) return;
        var outer = ModContext.CurrentMod;
        using var noModFlow = ModAttribution.WithoutModFlow();
        ModContext.CurrentMod = null;
        try { Events.On<ServerStoppingEvent>(_ => WorldStopping()); }
        finally { ModContext.CurrentMod = outer; }
    }

    /// <summary>One step: the watched set, then each entity's slots against the previous step's.</summary>
    internal void Step()
    {
        _step++;
        while (_askedLater.TryDequeue(out var ask)) Ask(ask, true);
        while (_unasked.TryDequeue(out var let)) Ask(let, false);
        Immunities.Sync();
        _inStep = true;
        try { StepCore(); }
        finally { _inStep = false; }
    }

    private void StepCore()
    {
        if (!_game.Running)
        {
            if (_watched.Count > 0) Forget();
            return;
        }
        var session = _game.Session;
        if (session != _session)
        {
            if (_session != long.MinValue) Immunities.EndTargeted(BuffImmunityEnd.WorldEnded);
            _session = session;
            Forget();
        }
        var gained = _game.WantGained;
        var ended = _game.WantEnded;
        var players = gained || ended || Immunities.AnyForAll;
        if (!players && Immunities.TargetCount == 0 && !AnyAsked())
        {
            if (_watched.Count > 0) Forget();
            return;
        }
        Membership(players);
        var enforce = Immunities.Version != _immunityVersion;
        _immunityVersion = Immunities.Version;
        long now = 0;
        foreach (var w in _watched.Values) Diff(w, gained, ended, enforce, ref now);
        foreach (var e in _gone) GoneOne(e);
        _gone.Clear();
        if (_step % RosterEvery == 0) Prune();
    }

    private bool AnyAsked()
    {
        foreach (var w in _watched.Values)
            if (w.Asked > 0) return true;
        return false;
    }

    // Players (when wanted), the entities asked for and the immune targets. Made again only when one of them changed.
    private void Membership(bool players)
    {
        var version = _game.RosterVersion;
        var every = _rosterComplete ? RosterFallbackEvery : RosterEvery;
        var rosterDue = players && (version != _rosterVersion || _step >= _rosterAt + every || !_watchingPlayers);
        var targetsChanged = Immunities.Version != _immunityVersion;
        if (!rosterDue && !targetsChanged && players == _watchingPlayers) return;
        var read = false;
        if (rosterDue)
        {
            _rosterAt = _step;
            _rosterVersion = version;  // a failed read is asked again after RosterEvery, not every step
            if (_game.Roster(_rosterRead, out var complete))
            {
                (_roster, _rosterRead) = (_rosterRead, _roster);
                _rosterComplete = complete;
                read = true;
            }
            else
            {
                // the players cannot be read now: keep those of the last list (nobody left), ask again soon
                _rosterComplete = false;
                if (!targetsChanged && players == _watchingPlayers) return;
            }
        }
        else if (!players) _roster.Clear();
        _watchingPlayers = players;
        foreach (var w in _watched.Values)
        {
            w.WasPlayer = w.Player;
            w.Keep = w.Asked > 0;
            w.Player = false;
        }
        if (players)
            foreach (var p in _roster) Add(p).Player = true;
        foreach (var t in Immunities.TargetEntities()) Add(new EntityId(t)).Keep = true;
        // a player who left the roster (read this step; the game may have taken the entity first): its buffs ended with
        // it, its immunities end and a WatchBuffs on it watches nothing more (the id comes back as the next player's)
        var left = read && players;
        foreach (var w in _watched.Values)
            if ((!w.Keep && !w.Player) || (left && w.WasPlayer && !w.Player)) _gone.Add(w.Entity.Value);
        foreach (var e in _gone)
        {
            if (!_watched.Remove(e, out var w) || !w.WasPlayer) continue;
            Ended(w);
            if (left) Immunities.EndTarget(w.Entity, BuffImmunityEnd.TargetGone);
        }
        _gone.Clear();
    }

    private Watched Add(EntityId e)
    {
        if (!_watched.TryGetValue(e.Value, out var w)) _watched[e.Value] = w = new Watched(e);
        w.Keep = true;
        return w;
    }

    private void Diff(Watched w, bool gained, bool ended, bool enforce, ref long now)
    {
        var cur = _cur.AsSpan();
        var n = _game.Read(w.Entity, cur);
        if (n == -2) return;  // not readable this step: keep what was seen
        if (n < 0)
        {
            _gone.Add(w.Entity.Value);
            return;
        }
        n = Math.Min(n, MaxSlots);
        if (!w.Seen)
        {
            Keep(w, n);
            w.Seen = true;
            for (var i = 0; i < n; i++) Enforce(w.Entity, w.Prev[i].Id);
            return;
        }
        // An immune entity's buffs are looked at in every step, not only the new ones: a buff can stay, because the removal
        // did not take it off or the ground gave it again before this read (tar does, at every step). Enforce asks again
        // only after RemoveRetrySteps; an entity with no immunity is not looked at.
        enforce = enforce || Immunities.AnyForAll || Immunities.Targets(w.Entity.Value);
        if (Same(w, n))
        {
            Keep(w, n);  // ends and levels move with renewals
            if (enforce)
                for (var i = 0; i < n; i++) Enforce(w.Entity, w.Prev[i].Id);
            return;
        }
        var prev = w.Prev.AsSpan(0, w.Count);
        var curSlice = cur[..n];
        _prevCounts.Clear();
        foreach (ref readonly var b in prev) CollectionsMarshal.GetValueRefOrAddDefault(_prevCounts, b.Id, out _)++;
        _curCounts.Clear();
        foreach (ref readonly var b in curSlice) CollectionsMarshal.GetValueRefOrAddDefault(_curCounts, b.Id, out _)++;

        _seenRank.Clear();
        for (var i = 0; i < prev.Length; i++)
        {
            ref readonly var b = ref prev[i];
            var rank = ++CollectionsMarshal.GetValueRefOrAddDefault(_seenRank, b.Id, out _);
            _curCounts.TryGetValue(b.Id, out var curCount);
            if (rank <= curCount) continue;  // still there (as often as it was)
            if (ended) _game.Post(new BuffEndedEvent(w.Entity, b.Id, b.Slot, ReasonOf(w.Entity, in b, ref now, out var mod), mod));
            _removing.Remove(Key(w.Entity.Value, b.Id));
        }

        _seenRank.Clear();
        for (var i = 0; i < n; i++)
        {
            ref readonly var b = ref cur[i];
            var rank = ++CollectionsMarshal.GetValueRefOrAddDefault(_seenRank, b.Id, out _);
            _prevCounts.TryGetValue(b.Id, out var prevCount);
            var isNew = rank > prevCount;
            if (isNew && gained)
            {
                if (now == 0) now = _game.NowNs(w.Entity);
                TimeSpan? left = b.EndNs > 0 && b.EndNs != long.MaxValue && now > 0 ? TimeSpan.FromTicks(Math.Max(0, b.EndNs - now) / 100) : null;
                _game.Post(new BuffGainedEvent(w.Entity, b.Id, b.Slot, left, b.Level, new EntityId(b.Entity)));
            }
            if (isNew || enforce) Enforce(w.Entity, b.Id);
        }
        Keep(w, n);
    }

    private void Keep(Watched w, int n)
    {
        var cur = _cur.AsSpan(0, n);
        // A buff's own data (its end) is gone a step before its slot is empty: it keeps the end it had, or every buff that
        // ran out would count as taken off. Only the same buff does: a renewal is another buff entity with its own end.
        foreach (ref var b in cur)
        {
            if (b.EndNs != 0) continue;
            foreach (ref readonly var p in w.Prev.AsSpan(0, w.Count))
            {
                if (p.Id != b.Id || p.Slot != b.Slot || (b.Entity != 0 && b.Entity != p.Entity)) continue;
                b.EndNs = p.EndNs;
                break;
            }
        }
        cur.CopyTo(w.Prev);
        w.Count = n;
    }

    // The same buffs in the same slots (the game's order is fixed: its slot groups, then their indices).
    private bool Same(Watched w, int n)
    {
        if (w.Count != n) return false;
        for (var i = 0; i < n; i++)
            if (w.Prev[i].Id != _cur[i].Id || w.Prev[i].Slot != _cur[i].Slot) return false;
        return true;
    }

    /// <summary>Why a buff that was there at the previous step is gone.</summary>
    internal BuffEndReason ReasonOf(EntityId target, in BuffSlotRead b, ref long now, out string? mod)
    {
        mod = null;
        if (_removedBy.Remove(Key(target.Value, b.Id), out var note))
        {
            mod = note.Mod;
            return BuffEndReason.Removed;
        }
        if (b.EndNs > 0 && b.EndNs != long.MaxValue)
        {
            if (now == 0) now = _game.NowNs(target);
            if (now > 0 && now + ExpirySlackNs >= b.EndNs) return BuffEndReason.Expired;
        }
        return BuffEndReason.Removed;
    }

    // An immune entity has the buff (it came by a path the applyBuff attachment does not see, or before the immunity):
    // the game's removeBuff takes it off, asked again only after RemoveRetrySteps.
    private void Enforce(EntityId target, uint buff)
    {
        if (!Immunities.IsImmune(target.Value, buff)) return;
        var key = Key(target.Value, buff);
        if (_removing.TryGetValue(key, out var at) && _step - at < RemoveRetrySteps) return;
        _removing[key] = _step;
        Immunities.CountTakenOff();
        _game.Remove(target, buff);
    }

    // The entity left the world: its buffs ended with it, its immunities end, and it is no longer watched.
    private void GoneOne(uint e)
    {
        if (!_watched.Remove(e, out var w)) return;
        Ended(w);
        if (w.Player) _rosterComplete = false;  // list the players again within RosterEvery (its entity may have changed)
        // a WatchBuffs handle on a gone entity watches nothing more (the id may come back as another entity)
        Immunities.EndTarget(w.Entity, BuffImmunityEnd.TargetGone);
    }

    private void Ended(Watched w)
    {
        if (w.Seen && _game.WantEnded)
            for (var i = 0; i < w.Count; i++)
                _game.Post(new BuffEndedEvent(w.Entity, w.Prev[i].Id, w.Prev[i].Slot, BuffEndReason.TargetGone, null));
        w.Seen = false;
        w.Count = 0;
    }

    // No server world, a new one, or nothing wanted: nothing is watched (an entity id of an ended world may be another
    // entity in the next, so the asks of WatchBuffs end too).
    private void Forget()
    {
        _watched.Clear();
        _removedBy.Clear();
        _removing.Clear();
        _rosterVersion = ulong.MaxValue;
        _watchingPlayers = false;
    }

    private void Prune()
    {
        foreach (var kv in _removedBy)
            if (_step - kv.Value.Step > RemovedNoteSteps) _stale.Add(kv.Key);
        foreach (var k in _stale) _removedBy.Remove(k);
        _stale.Clear();
        foreach (var kv in _removing)
            if (_step - kv.Value > RemoveRetrySteps) _stale.Add(kv.Key);
        foreach (var k in _stale) _removing.Remove(k);
        _stale.Clear();
    }
}

/// <summary>The game side of <see cref="BuffWatch"/>.</summary>
internal sealed class GameBuffWatch : IBuffWatchGame
{
    public bool Running => Spawn.WorldRunning && World.Available;
    public long Session => Lifecycle.ServerSession;

    public ulong RosterVersion
    {
        get
        {
            try { return Players.LastSequence; }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return 0; }
        }
    }

    public bool Roster(List<EntityId> into, out bool complete)
    {
        into.Clear();
        complete = true;
        try
        {
            if (!Players.Available) return false;
            foreach (var p in Players.All)
            {
                if (!p.InGame) continue;
                if (p.Entity.IsNone) complete = false;
                else into.Add(p.Entity);
            }
            return true;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            into.Clear();
            return false;
        }
    }

    private readonly PlayerStates.Native.Buff[] _raw = new PlayerStates.Native.Buff[BuffWatch.MaxSlots];  // tick thread

    public int Read(EntityId entity, Span<BuffSlotRead> into)
    {
        var raw = _raw.AsSpan();
        var n = PlayerStates.ReadBuffSlots(entity, raw);
        if (n < 0) return n;
        n = Math.Min(n, into.Length);
        for (var i = 0; i < n; i++)
        {
            ref readonly var b = ref raw[i];
            into[i] = new BuffSlotRead { Id = b.Id, Entity = b.Entity, Slot = BuffSlotNames.Of(b.Slot), EndNs = b.EndNs, Level = (int)b.Level };
        }
        return n;
    }

    public long NowNs(EntityId entity) => PlayerStates.ServerTimeNs(entity);
    public bool WantGained => Events.HasSubscribers<BuffGainedEvent>();
    public bool WantEnded => Events.HasSubscribers<BuffEndedEvent>();

    public void Post(KilnEvent e)
    {
        try { Events.Post(e); }
        catch (Exception x) { Warn($"{e.GetType().Name}: {x.Message}"); }
    }

    public void Remove(EntityId target, uint buff)
    {
        try { _ = Abilities.RemoveBuff(target, buff); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            Warn($"immunity: buff 0x{buff:x8} on {target} not taken off: {e.Message}");
        }
    }

    private string? _lastWarning;
    private long _lastWarnedMs;

    // A removal the game keeps refusing would say the same every RemoveRetrySteps: once a minute per text is plenty.
    public void Warn(string text)
    {
        var now = Environment.TickCount64;
        if (text == _lastWarning && now - _lastWarnedMs < 60_000) return;
        _lastWarning = text;
        _lastWarnedMs = now;
        Backend.Current.Log(0, LogLevel.Warn, "Kiln.Abilities: buff watch: " + text);
    }
}

/// <summary>A <see cref="Abilities.WatchBuffs"/> handle: Dispose to stop watching. Since 0.2.0-dev.32.37.</summary>
internal sealed class BuffWatchHandle : IDisposable
{
    private readonly EntityId _entity;
    private readonly BuffWatch _watch;
    private readonly ModContext? _mod;
    private readonly Action _retire;
    private int _done;

    internal BuffWatchHandle(BuffWatch watch, EntityId entity, ModContext? mod)
    {
        _watch = watch;
        _entity = entity;
        _mod = mod;
        _retire = Dispose;
        if (mod is not null && !mod.TryOnRetiring(_retire)) Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _done, 1) == 1) return;
        if (_mod is not null) _mod.Retiring -= _retire;  // a mod that watches and lets go many times keeps no handles
        _watch.Unask(_entity, Game.IsTickThread);
    }
}

public static partial class Abilities
{
    internal static readonly BuffImmunities Immunities = new(new GameImmunityNatives());
    internal static readonly BuffWatch BuffWatcher = new(new GameBuffWatch(), Immunities);

    /// <summary>Also watches <paramref name="entity"/> (a creature, an NPC) for <see cref="BuffGainedEvent"/> and
    /// <see cref="BuffEndedEvent"/>: players in game are always watched while anyone subscribes, other entities only when
    /// a mod asks (each one is one buff-slot read a step). Dispose the handle to stop; it ends with the calling mod
    /// (unload), and when the entity leaves the world (its buffs end with <see cref="BuffEndReason.TargetGone"/>; the
    /// handle then watches nothing more, as the id may come back as another entity). The first step after the call reads
    /// the entity's buffs as they are (no gains for them). Tick thread, server. Since 0.2.0-dev.32.37.</summary>
    /// <example><code>
    /// using var watch = Abilities.WatchBuffs(boss);
    /// Events.On&lt;BuffGainedEvent&gt;(e => { if (e.Target == boss) Log.Info($"boss got {e.Buff.DisplayName}"); });
    /// </code></example>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is none.</exception>
    /// <exception cref="KilnUnavailableException"><c>abilities.buff_list</c> is off.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.BuffList)]
    public static IDisposable WatchBuffs(EntityId entity)
    {
        Game.AssertTickThread();
        if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
        AbilitiesCaps.Require(AbilitiesCaps.BuffList);
        BuffWatcher.Hook();
        BuffWatcher.Ask(entity, true);
        return new BuffWatchHandle(BuffWatcher, entity, ModContext.CurrentMod);
    }
}
