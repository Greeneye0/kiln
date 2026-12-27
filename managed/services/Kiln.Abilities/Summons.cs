// SPDX-License-Identifier: MIT
// Summons (since 0.2.0-dev.32.37, reported by the More Spells author): what a summon's caster is to it. A summon spawned by a
// SummonBlock, or any entity a mod hands to Summons.Track, goes when its caster dies or leaves, when the mod that made it unloads
// and when the world ends, and a cap per caster keeps the newest ones (or refuses one more). Docs: docs/kiln/services/abilities.md,
// "Summons"; docs/kiln/modding/blocks.md, "Summons".
//
// Why Kiln keeps the link (docs/re/abilities.md, "A summon's link to its caster", server 27235125): the game's link is the DespawnLink
// component {parentEntityId, despawnOnDeath}, which its despawn_link system follows (a child goes when its parent is gone, and with
// despawnOnDeath when the parent has no actor state or tests dead). An actor's SpawnEntityEvent can set it to the actor; in an Impact
// program, spawnEntity's addDespawnLink sets it to the program's own entity with despawnOnDeath forced on, and a SummonBlock's program
// is its delivery, which ends at once and has no actor state: its summon would go with it. Nothing a program calls names the caster
// there. The game's cap (SpawnLimit on the summon's template, LimitedEntitySpawn on its owner) has eight fixed pools (totems, the
// skeleton spell, ...) with the game's own limits: no per-block max.
//
// Threads: the program's calls of kiln.Summon run on the game's job threads inside the step; they only read the table and queue. The
// tick thread (between steps) adds what was queued, despawns and sweeps, on the server world's thread only (a game client's service
// tick also runs in its main menu and on its client world). One lock; neither side holds it long, and a queued summon leaves its
// reservation and enters the table under the same hold, so a cast's room check sees it as one or the other.
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Collections.Concurrent;

namespace Kiln;

/// <summary>When Kiln takes a summon away with its caster (<see cref="SummonOptions.DespawnWith"/>,
/// <c>SummonBlock.DespawnWith</c>). Since 0.2.0-dev.32.37.</summary>
public enum SummonDespawn
{
    /// <summary>When its caster dies or leaves, when the mod that made it unloads, and when the world ends (the default).</summary>
    Caster = 0,
    /// <summary>Never for its caster: it lives on as a creature of the world. Its lifetime and a cap's
    /// <see cref="SummonOverflow.ReplaceOldest"/> still take it.</summary>
    Never = 1,
}

/// <summary>What a cap does when the caster has as many as it allows (<see cref="Summons.MakeRoom"/>, <c>SummonBlock.OnMax</c>).
/// Since 0.2.0-dev.32.37.</summary>
public enum SummonOverflow
{
    /// <summary>The oldest go to make room for the new ones (the default).</summary>
    ReplaceOldest = 0,
    /// <summary>The new ones are not summoned: the ones there stay.</summary>
    Refuse = 1,
}

/// <summary>How <see cref="Summons.Track"/> keeps a summon. Since 0.2.0-dev.32.37.</summary>
public sealed record SummonOptions
{
    /// <summary>What it is counted with for its caster (<see cref="Summons.Count"/>, <see cref="Summons.MakeRoom"/>): any name, such as
    /// "skeletons". A SummonBlock's summons are in "&lt;mod&gt;:&lt;block&gt;". Empty: the mod's id.</summary>
    public string? Group { get; init; }
    /// <summary>When Kiln takes it away with its caster.</summary>
    public SummonDespawn DespawnWith { get; init; } = SummonDespawn.Caster;
    /// <summary>Seconds it lives, counted from now (more than 0). Null: as long as nothing else takes it.</summary>
    public double? Lifetime { get; init; }
}

/// <summary>Summons and their casters, on the server: Kiln takes a tracked summon away when its caster dies (the game's dead state)
/// or leaves, when the mod that tracked it unloads, when the world ends, and when its lifetime is over, and counts them per caster for a
/// cap. A SummonBlock's summons are tracked this way (unless it says <c>despawnWith: never</c>, has no <c>max</c> and no
/// <c>noLoot</c>); a mod's own summons (<see cref="Spawn.Entity(string, WorldPosition, float, SpawnOptions?)"/>, a program of its own)
/// can be too. A summon that dies is forgotten (its body is the game's; it no longer counts for a cap). Memory is one entry per live
/// summon; a sweep about every 0.2 s looks at each once. Since 0.2.0-dev.32.37.</summary>
[ServerOnly]
public static class Summons
{
    /// <summary>Starts tracking <paramref name="summon"/> as <paramref name="owner"/>'s (its caster). Tracking it again moves it to the
    /// new owner and options. False when either is none, or the same entity, or the summon is a player. Tick thread. Since 1.0,
    /// also false for a mod that has unloaded: nothing is tracked.</summary>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Track(EntityId summon, EntityId owner, SummonOptions? options = null)
    {
        const string api = "Summons.Track";
        if (!ModContext.TryCallerOrRetired(api, Assembly.GetCallingAssembly(), out var mod)) return false;
        Game.AssertTickThread();
        options ??= new SummonOptions();
        if (options.Lifetime is { } l && !(l > 0)) throw new ArgumentOutOfRangeException(nameof(options), "a lifetime is more than 0 seconds");
        if (ModContext.LateCall(api, mod)) return false;
        // with no mod on the thread the mod's code names it, so it goes at its unload; it is counted where it was before
        // 1.0, in the group of no mod
        var group = GroupOf(options.Group, ModContext.FiledAsKilns(mod) ? null : mod);
        SummonRuntime.Start();
        if (!SummonRuntime.WatchMod(mod)) return false;
        return SummonRuntime.Table.Track(summon, owner, group, options.DespawnWith, options.Lifetime, mod?.Info.Id);
    }

    /// <summary>A cap of <paramref name="max"/> on <paramref name="owner"/>'s summons in <paramref name="group"/>, before
    /// <paramref name="incoming"/> new ones: with <see cref="SummonOverflow.ReplaceOldest"/> the oldest go now until they fit, and it is
    /// true; with <see cref="SummonOverflow.Refuse"/> nothing goes, and it is false when they do not fit. Tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="max"/> is less than 1, or <paramref name="incoming"/> is less than 0 or
    /// more than <paramref name="max"/>.</exception>
    [TickThreadOnly]
    public static bool MakeRoom(EntityId owner, string group, int max, int incoming = 1, SummonOverflow onMax = SummonOverflow.ReplaceOldest)
    {
        Game.AssertTickThread();
        ArgumentNullException.ThrowIfNull(group);
        if (max < 1) throw new ArgumentOutOfRangeException(nameof(max), "a cap is at least 1");
        if (incoming < 0 || incoming > max) throw new ArgumentOutOfRangeException(nameof(incoming), "0 to max");
        return SummonRuntime.Table.MakeRoom(owner, group, max, incoming, onMax);
    }

    /// <summary>How many tracked summons <paramref name="owner"/> has (in <paramref name="group"/>; null: in all). Any thread.</summary>
    public static int Count(EntityId owner, string? group = null) => SummonRuntime.Table.Count(owner, group);

    /// <summary><paramref name="owner"/>'s tracked summons (in <paramref name="group"/>; null: in all), oldest first. Any thread.</summary>
    public static IReadOnlyList<EntityId> Of(EntityId owner, string? group = null) => SummonRuntime.Table.Of(owner, group);

    /// <summary>The caster a tracked summon belongs to, or none. Any thread.</summary>
    public static EntityId OwnerOf(EntityId summon) => SummonRuntime.Table.OwnerOf(summon);

    /// <summary>Stops tracking <paramref name="summon"/> and leaves it in the world. False when it was not tracked. Any thread.</summary>
    public static bool Release(EntityId summon) => SummonRuntime.Table.Release(summon);

    /// <summary>Takes <paramref name="owner"/>'s tracked summons (in <paramref name="group"/>; null: all) away now; returns how many.
    /// Tick thread.</summary>
    [TickThreadOnly]
    public static int Despawn(EntityId owner, string? group = null)
    {
        Game.AssertTickThread();
        return SummonRuntime.Table.Despawn(owner, group);
    }

    internal static string GroupOf(string? group, ModContext? mod) => string.IsNullOrEmpty(group) ? mod?.Info.Id ?? "" : group;
}

/// <summary>What the game is to the summon table: a seam the tests replace.</summary>
internal interface ISummonWorld
{
    long NowMs { get; }
    bool Exists(EntityId entity);
    /// <summary>The entity is dead by the game's own state (an actor whose health says dead).</summary>
    bool Dead(EntityId entity);
    /// <summary>What tells this entity from a later one with its id: its template and spawn time, or null.</summary>
    (Guid Template, long? SpawnTime)? Stamp(EntityId entity);
    bool Destroy(EntityId entity);
}

/// <summary>A SummonBlock's rule, which its program names by <see cref="Key"/> (FNV-1a-32 of <see cref="Group"/>).</summary>
internal sealed record SummonRule(string Group, int Count, int? Max, SummonOverflow OnMax, SummonDespawn DespawnWith, double? Lifetime, string? Mod,
    bool NoLoot = false)
{
    public uint Key => AbilitiesNative.Fnv(Group);
}

/// <summary>The table: summons by entity and by (owner, group) oldest first, what programs reserved for a refusing cap, and what they
/// queued from their job threads.</summary>
internal sealed class SummonTable(ISummonWorld world)
{
    internal sealed class Entry
    {
        public EntityId Summon, Owner;
        public required string Group;
        public SummonDespawn DespawnWith;
        public long? ExpiresMs;
        public (Guid Template, long? SpawnTime)? Stamp;
        public string? Mod;
        public bool NoLoot;  // its rule's NoLoot: its body's drops are Kiln.Blocks' to take away (SummonLoot)
    }

    private sealed record Reservation(uint Impact, EntityId Owner, string Group, int Count, long AtMs);

    /// <summary>A reservation a program never confirmed (its instance stopped between the check and the spawn) is let go after this.</summary>
    internal const long ReservationMs = 2000;
    /// <summary>How often the tick thread looks at every summon.</summary>
    internal const long SweepMs = 200;

    private readonly object _gate = new();
    private readonly Dictionary<uint, Entry> _bySummon = new();
    // The spawn step can report Dead before the game initializes a new actor's health. Keep its identity
    // and cap slot immediately, but inspect health one server tick later, independent of the sweep clock.
    private readonly Dictionary<uint, Entry> _initializing = new();
    private readonly Dictionary<(uint Owner, string Group), List<Entry>> _groups = new();
    private readonly List<Reservation> _reserved = new();
    private readonly ConcurrentDictionary<uint, SummonRule> _rules = new();
    private readonly ConcurrentQueue<(EntityId Summon, EntityId Owner, uint Rule, uint Impact)> _queued = new();
    private long _nextSweep;
    private readonly ISummonWorld _world = world;

    internal int Tracked { get { lock (_gate) return _bySummon.Count; } }

    /// <summary>Tick thread, after a program's summon is tracked: what its rule asks of it beyond the table (Kiln.Blocks: a
    /// NoLoot summon's experience and loot). A throw is the hook's to log; the summon stays tracked.</summary>
    internal Action<EntityId, SummonRule>? OnTracked { get; set; }
    /// <summary>Tick thread, when the first health check or a sweep finds a NoLoot summon dead (Kiln.Blocks: its body's drops go).</summary>
    internal Action<EntityId>? OnNoLootDied { get; set; }
    /// <summary>What a tracking or death hook threw. The runtime logs it and the queue goes on.</summary>
    internal Action<Exception>? HookFault { get; set; }
    internal bool HasWork { get { lock (_gate) return _bySummon.Count > 0 || _reserved.Count > 0; } }

    // ---- rules (a block's compile) ---------------------------------------------------------------------------------

    /// <summary>Adds or replaces (a block compiled again) the rule. <paramref name="clash"/>: another group's rule had its key (an
    /// FNV-1a-32 collision of two groups), which this one replaces.</summary>
    internal uint AddRule(SummonRule r, out SummonRule? clash)
    {
        SummonRule? seen = null;
        _rules.AddOrUpdate(r.Key, r, (_, old) =>
        {
            seen = old.Group != r.Group ? old : null;
            return r;
        });
        clash = seen;
        return r.Key;
    }

    internal uint AddRule(SummonRule r) => AddRule(r, out _);

    internal SummonRule? RuleOf(uint key) => _rules.TryGetValue(key, out var r) ? r : null;

    internal void ForgetRules(string mod)
    {
        foreach (var (k, r) in _rules)
            if (r.Mod == mod) _rules.TryRemove(k, out _);
    }

    // ---- the program's calls (job threads) -------------------------------------------------------------------------

    /// <summary>kiln.Summon op 0: may <paramref name="owner"/> have the rule's Count more? A refusing cap reserves them for the
    /// program's instance until it tracks them; replacing the oldest always may (the tick thread makes the room).</summary>
    internal bool Room(uint impact, EntityId owner, uint key)
    {
        if (owner.IsNone || RuleOf(key) is not { } r || r.Max is not { } max || r.OnMax == SummonOverflow.ReplaceOldest) return true;
        lock (_gate)
        {
            var now = _world.NowMs;
            _reserved.RemoveAll(x => now - x.AtMs > ReservationMs);
            if (LiveCount(owner, r.Group) + Held(owner, r.Group) + r.Count > max) return false;
            _reserved.Add(new Reservation(impact, owner, r.Group, r.Count, now));
            return true;
        }
    }

    /// <summary>kiln.Summon op 1: <paramref name="summon"/> was spawned for <paramref name="owner"/> by the rule: queued for the tick
    /// thread (none: the spawn failed, and only its reservation goes).</summary>
    internal void Queue(EntityId summon, EntityId owner, uint key, uint impact) => _queued.Enqueue((summon, owner, key, impact));

    // ---- the tick thread -------------------------------------------------------------------------------------------

    /// <summary>Checks last step's new summons, adds what programs queued, makes room for a cap that replaces
    /// and sweeps about every <see cref="SweepMs"/>.</summary>
    internal void Tick()
    {
        Entry[]? ready = null;
        lock (_gate)
        {
            if (_initializing.Count != 0)
            {
                ready = _initializing.Values.ToArray();
                _initializing.Clear();
            }
        }
        if (ready != null)
            foreach (var e in ready) CheckHealth(e);

        HashSet<(EntityId, string, int)>? trim = null;
        while (_queued.TryDequeue(out var q))
        {
            var rule = RuleOf(q.Rule);
            var track = rule != null && Trackable(q.Summon, q.Owner);
            var stamp = track ? _world.Stamp(q.Summon) : null;  // a call into the game: outside the lock
            lock (_gate)
            {
                // its reservation goes and it comes into the table under one hold: a cast's Room never sees it as neither
                var i = _reserved.FindIndex(x => x.Impact == q.Impact && x.Owner == q.Owner && (rule == null || x.Group == rule.Group));
                if (i >= 0)
                {
                    var x = _reserved[i];
                    if (x.Count > 1) _reserved[i] = x with { Count = x.Count - 1 };
                    else _reserved.RemoveAt(i);
                }
                if (track)
                {
                    Add(q.Summon, q.Owner, rule!.Group, rule.DespawnWith, rule.Lifetime, rule.Mod, stamp, rule.NoLoot);
                    _initializing.Add(q.Summon.Value, _bySummon[q.Summon.Value]);
                }
            }
            if (!track) continue;
            try
            {
                OnTracked?.Invoke(q.Summon, rule!);
            }
            catch (Exception e)
            {
                HookFault?.Invoke(e);
            }
            if (rule is { Max: { } max, OnMax: SummonOverflow.ReplaceOldest }) (trim ??= new()).Add((q.Owner, rule.Group, max));
        }
        if (trim != null)
            foreach (var (owner, group, max) in trim) MakeRoom(owner, group, max, 0, SummonOverflow.ReplaceOldest);
        var now = _world.NowMs;
        if (now < _nextSweep) return;
        _nextSweep = now + SweepMs;
        Sweep(now);
    }

    internal bool Track(EntityId summon, EntityId owner, string group, SummonDespawn despawnWith, double? lifetime, string? mod)
    {
        if (!Trackable(summon, owner)) return false;
        var stamp = _world.Stamp(summon);
        lock (_gate) Add(summon, owner, group, despawnWith, lifetime, mod, stamp);
        return true;
    }

    private static bool Trackable(EntityId summon, EntityId owner) => !summon.IsNone && !owner.IsNone && summon != owner && !summon.IsPlayer;

    // _gate held
    private void Add(EntityId summon, EntityId owner, string group, SummonDespawn despawnWith, double? lifetime, string? mod,
        (Guid Template, long? SpawnTime)? stamp, bool noLoot = false)
    {
        if (_bySummon.TryGetValue(summon.Value, out var old)) Unlink(old);
        var e = new Entry
        {
            Summon = summon, Owner = owner, Group = group, DespawnWith = despawnWith, Stamp = stamp, Mod = mod, NoLoot = noLoot,
            ExpiresMs = lifetime is { } s ? _world.NowMs + (long)Math.Ceiling(s * 1000) : null,
        };
        _bySummon[summon.Value] = e;
        var key = (owner.Value, group);
        if (!_groups.TryGetValue(key, out var list)) _groups[key] = list = new List<Entry>();
        list.Add(e);
    }

    internal bool MakeRoom(EntityId owner, string group, int max, int incoming, SummonOverflow onMax)
    {
        List<Entry> drop;
        lock (_gate)
        {
            // what programs reserved in this step counts too (a mod's own cap on a block's group)
            var over = LiveCount(owner, group) + Held(owner, group) + incoming - max;
            if (over <= 0) return true;
            if (onMax == SummonOverflow.Refuse) return false;
            drop = _groups.TryGetValue((owner.Value, group), out var live) ? live.Take(over).ToList() : [];
            foreach (var e in drop) Unlink(e);
        }
        foreach (var e in drop) Kill(e);
        return true;
    }

    internal int Count(EntityId owner, string? group)
    {
        lock (_gate) return group != null ? LiveCount(owner, group) : _groups.Where(g => g.Key.Owner == owner.Value).Sum(g => g.Value.Count);
    }

    internal IReadOnlyList<EntityId> Of(EntityId owner, string? group)
    {
        lock (_gate)
            return group != null
                ? _groups.TryGetValue((owner.Value, group), out var l) ? l.Select(e => e.Summon).ToArray() : []
                : _bySummon.Values.Where(e => e.Owner == owner).Select(e => e.Summon).ToArray();
    }

    /// <summary>A tracked summon of a NoLoot rule, until a health check finds it dead.</summary>
    internal bool IsNoLoot(EntityId summon)
    {
        Entry? entry;
        lock (_gate)
            if (!_bySummon.TryGetValue(summon.Value, out entry) || !entry.NoLoot) return false;
        if (Gone(entry)) return false; // an open can beat the next sweep. Inspect outside the lock.
        lock (_gate) return _bySummon.GetValueOrDefault(summon.Value) == entry;
    }

    internal EntityId OwnerOf(EntityId summon)
    {
        lock (_gate) return _bySummon.TryGetValue(summon.Value, out var e) ? e.Owner : EntityId.None;
    }

    internal bool Release(EntityId summon)
    {
        lock (_gate)
        {
            if (!_bySummon.TryGetValue(summon.Value, out var e)) return false;
            Unlink(e);
            return true;
        }
    }

    /// <summary>Takes the owner's summons away now (all of them, <see cref="SummonDespawn.Never"/> too: asked for by name).</summary>
    internal int Despawn(EntityId owner, string? group) =>
        End(e => e.Owner == owner && (group == null || e.Group == group), keepNever: false);

    /// <summary>The owner left: its summons that go with it go, the others are let go.</summary>
    internal int OwnerLeft(EntityId owner) => End(e => e.Owner == owner, keepNever: true);

    /// <summary>The mod unloaded: what it tracked goes (or is let go, with <see cref="SummonDespawn.Never"/>).</summary>
    internal int ModEnded(string mod)
    {
        ForgetRules(mod);
        return End(e => e.Mod == mod, keepNever: true);
    }

    /// <summary>The world ends: everything goes (or is let go), and the table is empty.</summary>
    internal int WorldEnded()
    {
        var n = End(_ => true, keepNever: true);
        lock (_gate) _reserved.Clear();
        _queued.Clear();
        return n;
    }

    // Each summon once: gone ones are forgotten (an id the game gave to another entity since too), dead ones too (a body is no longer
    // one of the caster's and leaves its cap's room; the game keeps or clears the body, with its loot), expired ones go, and those
    // whose caster died or left go with it (or are let go).
    private void Sweep(long now)
    {
        Entry[] all;
        lock (_gate)
        {
            _reserved.RemoveAll(x => now - x.AtMs > ReservationMs);
            all = _bySummon.Values.ToArray();
        }
        var owners = new Dictionary<uint, bool>();
        foreach (var e in all)
        {
            if (!CheckHealth(e)) continue;
            if (e.ExpiresMs is { } t && now >= t)
            {
                // Release can run on any thread. A callback can also retrack the same actor during this sweep.
                if (Forget(e)) Kill(e);
                continue;
            }
            if (!owners.TryGetValue(e.Owner.Value, out var gone)) owners[e.Owner.Value] = gone = !_world.Exists(e.Owner) || Dead(e.Owner);
            if (gone && Forget(e) && e.DespawnWith == SummonDespawn.Caster) Kill(e);
        }
    }

    private bool Dead(EntityId id)
    {
        // A new summon can itself be the caster of another summon.
        lock (_gate) if (_initializing.ContainsKey(id.Value)) return false;
        return _world.Dead(id);
    }

    private bool CheckHealth(Entry e)
    {
        if (Gone(e))
        {
            Forget(e);
            return false;
        }
        if (!Dead(e.Summon)) return true;
        if (Forget(e) && e.NoLoot)
        {
            try
            {
                OnNoLootDied?.Invoke(e.Summon);
            }
            catch (Exception ex)
            {
                HookFault?.Invoke(ex);
            }
        }
        return false;
    }

    private int End(Func<Entry, bool> which, bool keepNever)
    {
        Entry[] hit;
        lock (_gate)
        {
            hit = _bySummon.Values.Where(which).ToArray();
            foreach (var e in hit) Unlink(e);
        }
        var n = 0;
        foreach (var e in hit)
            if ((!keepNever || e.DespawnWith == SummonDespawn.Caster) && Kill(e)) n++;
        return n;
    }

    // The tracked entity is not in the world any more: its id is free, or the game gave it to another entity since.
    private bool Gone(Entry e) =>
        e.Stamp is { } want ? _world.Stamp(e.Summon) is not { } now || now != want : !_world.Exists(e.Summon);

    // Destroys the summon if it is still the entity that was tracked (an id the game gave to another entity since is left alone).
    private bool Kill(Entry e) => !Gone(e) && _world.Destroy(e.Summon);

    private bool Forget(Entry e)
    {
        lock (_gate)
        {
            if (!_bySummon.TryGetValue(e.Summon.Value, out var cur) || !ReferenceEquals(cur, e)) return false;
            Unlink(e);
            return true;
        }
    }

    // _gate held
    private void Unlink(Entry e)
    {
        _bySummon.Remove(e.Summon.Value);
        _initializing.Remove(e.Summon.Value);
        var key = (e.Owner.Value, e.Group);
        if (_groups.TryGetValue(key, out var list) && list.Remove(e) && list.Count == 0) _groups.Remove(key);
    }

    // _gate held: what programs reserved for the owner's group and have not handed over yet
    private int Held(EntityId owner, string group)
    {
        var held = 0;
        foreach (var x in _reserved)
            if (x.Owner == owner && x.Group == group) held += x.Count;
        return held;
    }

    // _gate held
    private int LiveCount(EntityId owner, string group) => _groups.TryGetValue((owner.Value, group), out var l) ? l.Count : 0;
}

/// <summary>The table in the game: the native kiln.Summon, the tick, and the ends Kiln hears of (a player leaving, a mod unloading,
/// the world ending).</summary>
internal static class SummonRuntime
{
    internal const string NativeName = "kiln.Summon";
    /// <summary>kiln.Summon(op, caster, summon, rule) -> 1 or 0. op 0: may the caster have the rule's summons (a refusing cap reserves
    /// them)? op 1: the summon was spawned for the caster by the rule (none: the spawn failed); always 1.</summary>
    internal static readonly NativeArg[] NativeArgs =
    [
        new("uint32"),                          // args[0] op: 0 room, 1 track
        new("ecs.EntityId"),                    // args[1] caster
        new("ecs.EntityId", Optional: true),    // args[2] the summon (op 1)
        new("uint32"),                          // args[3] the rule: FNV-1a-32 of its group
    ];
    internal const uint OpRoom = 0, OpTrack = 1;

    internal static SummonTable Table { get; set; } = new(new GameSummonWorld())
    {
        HookFault = e => Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: a summon's rule hook threw: {e.GetType().Name}: {e.Message}"),
    };

    /// <summary>Tests: false keeps the service tick from starting (see AimCache.AutoStart).</summary>
    internal static bool AutoStart = true;

    private static int _started, _registered;
    private static volatile bool _demand;
    private static IDisposable? _tick;
    private static readonly ConcurrentDictionary<ModContext, bool> Watched = new();

    /// <summary>A block's summon rule: its key for the program, and the native wanted from now on.</summary>
    internal static uint Rule(SummonRule r)
    {
        // a mod that has unloaded adds no rule: its rules were forgotten at its unload, and nothing would forget this one
        var own = ModContext.CurrentMod is { } m && m.Info.Id == r.Mod ? m : null;
        if (!WatchMod(own))
        {
            ModContext.LateCall("SummonBlock", own);
            return r.Key;
        }
        _demand = true;
        Start();
        var key = Table.AddRule(r, out var clash);
        if (clash != null)
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: summon groups \"{r.Group}\" and \"{clash.Group}\" have the same key 0x{key:x8}: " +
                $"the later one's rule is used for both; rename one block");
        return key;
    }

    /// <summary>The native's handler (job thread).</summary>
    internal static byte Call(ref NativeCall call)
    {
        var op = call.GetU32(0);
        var caster = call.GetEntity(1);
        var key = call.GetU32(3);
        if (op == OpRoom) return Table.Room(call.ImpactId, caster, key) ? (byte)1 : (byte)0;
        Table.Queue(call.IsConnected(2) ? call.GetEntity(2) : EntityId.None, caster, key, call.ImpactId);
        return 1;
    }

    internal static void Start()
    {
        if (!AutoStart || Interlocked.Exchange(ref _started, 1) != 0) return;
        using var noModFlow = ModAttribution.WithoutModFlow();
        _tick = ServiceTick.Add("kiln.abilities summons", static (in TickInfo _) => Tick(ServerWorldLinks.Here));
        // Kiln's own handlers, not the calling mod's: Start runs once, from the first mod that tracks or compiles a summon, and a
        // handler of that mod's would go with its unload (Events.Add owns it by ModContext.CurrentMod), for every mod's summons
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            Events.On<PlayerLeftEvent>(e => Table.OwnerLeft(e.Player.Entity));
            Events.On<ServerStoppingEvent>(_ => Table.WorldEnded());
            Events.On<ModDisabledEvent>(e => Table.ModEnded(e.Id));
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: summons hear of no leaves or world ends here: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>What the mod tracked goes when its unload begins. False for a mod that has unloaded, and then nothing is to
    /// be kept for it (null, Kiln's own call, is true).</summary>
    internal static bool WatchMod(ModContext? mod)
    {
        if (mod == null) return true;
        if (Watched.ContainsKey(mod)) return !mod.Gone;
        // refused for a gone mod, and first: an unload step added to it would never run
        if (!mod.TryOnRetiring(() => Watched.TryRemove(mod, out _))) return false;
        if (!Watched.TryAdd(mod, true)) return true;
        var id = mod.Info.Id;
        mod.UnloadStarting += () =>
        {
            Watched.TryRemove(mod, out _);
            try { Table.ModEnded(id); }
            catch (Exception e) { Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: summons of {id} at its unload: {e.Message}"); }
            return null;
        };
        return true;
    }

    /// <summary>The service tick. <paramref name="serverWorld"/>: on the server world's thread (ServerWorldLinks.Here). Elsewhere (a
    /// game client's main menu or client world) nothing happens: the core registers natives only on the server world's thread (it
    /// answers WRONG_THREAD, and a refusal is not asked again), and the summons' ids are the server world's.</summary>
    internal static void Tick(bool serverWorld)
    {
        if (!serverWorld) return;
        if (_demand && Volatile.Read(ref _registered) == 0 && Capabilities.Is(AbilitiesCaps.NativesSync))
        {
            _registered = 1;
            try
            {
                Abilities.Natives.RegisterKiln(NativeName, Call, NativeArgs);
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: {NativeName} is not registered: {e.Message}");
            }
        }
        try
        {
            Table.Tick();
        }
        catch (InvalidOperationException)
        {
            // no server world yet, or not its thread: next step
        }
        catch (KilnUnavailableException e)
        {
            if (Interlocked.Exchange(ref _warned, 1) == 0) Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: summons: {e.Message}");
        }
    }

    private static int _warned;
}

/// <summary>The game's answers for the table (tick thread).</summary>
internal sealed class GameSummonWorld : ISummonWorld
{
    public long NowMs => Environment.TickCount64;
    public bool Exists(EntityId entity) => World.Exists(entity);

    public bool Dead(EntityId entity)
    {
        try
        {
            return Combat.TryGetHealth(entity, out var h) && h.HasActor && h.Dead;
        }
        catch (KilnUnavailableException)
        {
            return false;
        }
    }

    public (Guid Template, long? SpawnTime)? Stamp(EntityId entity)
    {
        try
        {
            return Spawn.Inspect(entity) is { } i ? (i.Template ?? Guid.Empty, i.SpawnTime) : null;
        }
        catch (KilnUnavailableException)
        {
            return null;  // kiln.spawn is off: the table tells entities apart by World.Exists alone
        }
    }

    public bool Destroy(EntityId entity) => !entity.IsPlayer && Spawn.Destroy(entity);
}
