// SPDX-License-Identifier: MIT
// What an AIBlock needs while the game runs: each creature of the block gets its own relations (kiln.npcai's row for that entity) and its
// SenseFilter's answers (pairs, refreshed every SenseEvery seconds for what is within its sight); summons are tracked for Is.SummonsBelow and
// their lifetime; casts and heals run here, queued by rules. Tick thread of a server world only (a dedicated server's, or one a client hosts).
namespace Kiln;

/// <summary>A creature block's AI as the runtime knows it.</summary>
internal sealed class AiCreature
{
    public required NpcCreature Info;
    public byte[]? Row;                                   // 256 relations, null: none of its own
    public Func<NpcView, EntityId, bool>? Filter;
    public double Every = 0.5;
    public double Range = 30;
    public ModContext? Context;
    // Villager clones have a live order-independent binding, separate from the creature variant poll.
    public Func<bool>? VillagerCurrent;
    public string RowOwner => VillagerCurrent == null ? Info.Mod : Info.Owner.Name;
}

internal static class AiRuntime
{
    internal static readonly Dictionary<string, Func<NpcView, EntityId, bool>> Filters = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, AiCreature> ByVariant = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, Tracked> Live = new();
    private sealed record Summoned(EntityId E, long Until, ulong Lifetime, int Depth, AiLimits.Lease Lease);
    private static readonly Dictionary<(uint Entity, ulong Life), List<Summoned>> Summons = new();
    private static readonly AiLimits Limits = new();
    private static readonly Dictionary<string, ModContext?> FilterContexts = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> FilterMods = new(StringComparer.Ordinal);
    // The plain name of a filter a live mod registered with no mod on the thread (its own thread, a timer, an await), to its
    // key "mod:name": 0.2.0-dev.33 kept such a filter under the plain name, which data files of every mod could give.
    private static readonly Dictionary<string, string> PlainNames = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ModInfo?> Instances = new(StringComparer.Ordinal);
    private static ulong _step;
    private static readonly HashSet<string> LifetimeWarnings = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Watched = new(StringComparer.Ordinal);
    private static IDisposable? _tick;
    private static bool _redefined;   // under Gate: a variant's definition changed since the last look at Live
    private static long _now;
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Counters for tests and <c>/npcai</c>: filter calls, pairs set neutral, rows written, summons made, casts run.</summary>
    internal static long FilterCalls, FilterRefused, RowsWritten, SummonsMade, CastsRun;

    internal sealed class Tracked
    {
        public required AiCreature Creature;
        public required EntityId Entity;
        public long NextLook;
        public ulong Lifetime;
        public bool FilterFailed, LookPending;
        public readonly HashSet<uint> Refused = new();

        internal void Schedule(ModContext context, Action look)
        {
            LookPending = true;
            context.Scheduler.Post(() =>
            {
                LookPending = false;
                if (context.Alive && !context.Unloading && Current(this)) look();
            });
        }
    }

    /// <summary>The longest kiln.npcai keeps what a SenseFilter answered about a pair, in seconds (pair_set).</summary>
    internal const double LongestAnswer = 86400;

    // ---- registration ----

    /// <summary>A creature block compiled: what of its AI needs the runtime. Nothing when it has no relations, filter or flee of its own.</summary>
    internal static void Attach(NpcCreature info, AIBlock ai)
    {
        Watch(info.Mod, info.Owner.Mod);
        var filter = ai.SenseFilter ?? (ai.SenseFilterName is { } n ? FindFilter(info.Mod, n) : null);
        var context = ai.SenseFilterName is { } fn ? FilterContext(info.Mod, fn) ?? info.Owner.Mod : info.Owner.Mod;
        var creature = Prepare(info, ai, filter, context);
        lock (Gate)
        {
            // what the old definition set on living creatures goes on the next tick (Redefined); its queued looks end now (Current)
            _redefined |= ByVariant.Remove(info.Variant);
            if (creature == null) return;
            ByVariant[info.Variant] = creature;
        }
        if (filter != null) ObserveUnload(info.Mod, filter, info.Owner.Mod?.Info);
        EnsureTick();
    }

    private static AiCreature? Prepare(NpcCreature info, AIBlock ai, Func<NpcView, EntityId, bool>? filter, ModContext? context)
    {
        byte[]? row = null;
        if (ai.Relations is { Count: > 0 } rel)
        {
            row = new byte[256];
            foreach (var (f, r) in rel) row[(byte)f] = (byte)r;
        }
        return row == null && filter == null ? null : new AiCreature
        {
            Info = info, Row = row, Filter = filter, Context = context, Every = ai.SenseEvery ?? 0.5,
            Range = Math.Max(ai.Sight ?? info.Sight, 8) * 1.25,
        };
    }

    // VillagerMinds owns the definition and teardown. Never publish it under a creature variant name or
    // release a whole mod's faction settings when one NPC is redefined.
    internal static bool TrackVillager(NpcCreature info, AIBlock ai, ModContext? context, EntityId e, Func<bool> current)
    {
        var c = Prepare(info, ai, ai.SenseFilter, context);
        if (c == null) return true;
        c.VillagerCurrent = current;
        EnsureTick();
        return current() && Track(c, e);
    }

    internal static void DetachVillager(NpcCreature info, EntityId e, bool sameWorld)
    {
        lock (Gate)
        {
            if (!Live.TryGetValue(e.Value, out var tr) || tr.Creature.VillagerCurrent == null ||
                !ReferenceEquals(tr.Creature.Info, info)) return;
            if (sameWorld) Forget(tr);
            else Live.Remove(e.Value);
            AiNative.Forget(tr.Creature.RowOwner);
        }
    }

    /// <summary>A creature of a block appeared (spawned by the block's handle).</summary>
    internal static void Spawned(NpcCreature info, EntityId e)
    {
        AiCreature? c;
        lock (Gate) ByVariant.TryGetValue(info.Variant, out c);
        if (c != null && NpcServerSide.Now) Track(c, e);
    }

    /// <summary>Follows one instance of a mod: when it is gone (unloaded, or replaced by a reload), what it set goes (<see cref="CheckMods"/>).
    /// <paramref name="owner"/> is the instance the caller acts for; by default the calling mod's own context, and only then the mod list. The
    /// mod list cannot name an instance while its OnLoad runs: Kiln.Host publishes the loaded instance after OnLoad returns, so until then
    /// <see cref="Mods.Get"/> gives the entry from before the load (Pending at boot, the old instance at a reload; another ModInfo object either
    /// way) or none, and the first tick would take the change for a reload and drop everything the mod registered in OnLoad (its creature blocks'
    /// relations and filters, its named filters, its faction table).
    /// <para>An instance that is gone (code of an unloaded mod that runs late: its thread, a timer, an await, or a block compiled for it)
    /// changes nothing: it neither takes the watch nor retires what the loaded instance set.</para></summary>
    internal static void Watch(string mod, ModContext? owner = null)
    {
        if (owner is null)
        {
            if (!ModContext.TryCaller("AI blocks", out var caller)) return;
            if (caller is not null && caller.Info.Id == mod) owner = caller;
        }
        if (owner is { Gone: true }) return;
        var instance = owner?.Info ?? Mods.Get(mod)?.Info;
        lock (Gate)
        {
            if (owner is { Gone: true }) return;   // it unloaded meanwhile (its unload's next tick retires what it set)
            if (Watched.Contains(mod) && !ReferenceEquals(Instances.GetValueOrDefault(mod), instance)) Retire(mod);
            Watched.Add(mod);
            Instances[mod] = instance;
        }
        EnsureTick();
    }

    internal static void Released(string mod)
    {
        // Reset clears native relations, but registered filters still need unload cleanup.
        lock (Gate)
            foreach (var tr in Live.Values.Where(x => x.Creature.RowOwner == mod)) tr.Refused.Clear();
    }

    private static void EnsureTick()
    {
        lock (Gate) _tick ??= BlocksBridge.AddTick("kiln creature ai", OnTick);
    }

    private static unsafe bool Track(AiCreature c, EntityId e)
    {
        var lifetime = AiNative.Lifetime(e);
        if (lifetime == 0) return false;
        lock (Gate)
        {
            if (Live.TryGetValue(e.Value, out var old))
            {
                if (old.Lifetime == lifetime && ReferenceEquals(old.Creature, c)) return true;
                Forget(old);
            }
        }
        var t = AiNative.T;
        if (c.Row != null && t != null)
        {
            fixed (byte* p = c.Row)
            {
                var rc = t->EntityRow(AiNative.Owner(c.RowOwner), e.Value, p);
                if (rc == AiNative.Ok) Interlocked.Increment(ref RowsWritten);
                else BlocksBridge.Log(LogLevel.Warn, $"blocks: creature {c.Info.Name}: its relations could not be set for {e}: {AiNative.Describe(rc)}");
            }
        }
        lock (Gate) Live[e.Value] = new Tracked { Creature = c, Entity = e, Lifetime = lifetime };
        return true;
    }

    // ---- the tick ----

    internal static void OnTick(ulong step)
    {
        if (!NpcServerSide.Now) return;
        _step = step;
        BeginBudget();
        _now = Clock.ElapsedMilliseconds;
        CheckMods();
        Redefined();
        if (step % 24 == 11) Poll();
        List<Tracked> live;
        lock (Gate) live = Live.Values.ToList();
        foreach (var tr in live)
        {
            if (tr.Creature.VillagerCurrent?.Invoke() == false) continue; // VillagerMinds detaches it on the server tick
            if (!World.Exists(tr.Entity) || Dead(tr.Entity) || tr.Lifetime != AiNative.Lifetime(tr.Entity))
            {
                Forget(tr);
                continue;
            }
            if (!tr.FilterFailed && !tr.LookPending && tr.Creature.Filter is { } filter && _now >= tr.NextLook)
            {
                tr.NextLook = _now + (long)(tr.Creature.Every * 1000);
                // Scheduler establishes the owning mod's context as well as the tick thread. Unload drops queued work.
                if (tr.Creature.Context is { } context)
                    tr.Schedule(context, () => { if (World.Exists(tr.Entity)) Look(tr, filter); });
            }
        }
        ExpireSummons();
    }

    private static bool Dead(EntityId e) => Creatures.Of(e).Inspect() is { HealthMax: > 0, Health: <= 0 };

    private static bool Current(Tracked tr)
    {
        if (!NpcServerSide.Now || tr.Creature.VillagerCurrent?.Invoke() == false || tr.Lifetime != AiNative.Lifetime(tr.Entity)) return false;
        lock (Gate) return Live.TryGetValue(tr.Entity.Value, out var current) && ReferenceEquals(current, tr) && Defined(tr.Creature);
    }

    // Under Gate. A villager's mind says itself whether its definition is current.
    private static bool Defined(AiCreature c) => c.VillagerCurrent != null || ReferenceEquals(ByVariant.GetValueOrDefault(c.Info.Variant), c);

    /// <summary>Creature blocks defined again: their living creatures drop what the old definition set (its row and its filter's answers,
    /// not the pairs the same mod set with Factions.RelatePair) and take the new one. Where that has a filter too, the old answers stand until
    /// it has looked: without them a creature would take whom it ignores for an enemy in between.</summary>
    internal static void Redefined()
    {
        List<(Tracked Old, AiCreature? Now)> changed;
        lock (Gate)
        {
            if (!_redefined) return;
            _redefined = false;
            changed = Live.Values.Where(x => !Defined(x.Creature)).Select(x => (x, ByVariant.GetValueOrDefault(x.Creature.Info.Variant))).ToList();
        }
        foreach (var (old, now) in changed)
        {
            lock (Gate) Live.Remove(old.Entity.Value);
            if (old.Lifetime != AiNative.Lifetime(old.Entity)) continue;   // the entity went, and its settings with it
            GiveBackRow(old);
            if (now?.Filter == null) GiveBackPairs(old);
            if (now == null || !Track(now, old.Entity)) continue;
            lock (Gate)
                if (Live.TryGetValue(old.Entity.Value, out var tr)) tr.Refused.UnionWith(old.Refused);
        }
    }

    /// <summary>The mod set this pair itself (Factions.RelatePair): it is no answer of its filter's any more, to be given back as one.</summary>
    internal static void Related(string mod, EntityId who, EntityId other)
    {
        lock (Gate)
            if (Live.TryGetValue(who.Value, out var tr) && tr.Creature.RowOwner == mod) tr.Refused.Remove(other.Value);
    }

    private static unsafe void GiveBackRow(Tracked tr)
    {
        var t = AiNative.T;
        if (t != null && tr.Creature.Row != null) t->EntityRow(AiNative.Owner(tr.Creature.RowOwner), tr.Entity.Value, null);
    }

    private static unsafe void GiveBackPairs(Tracked tr)
    {
        var t = AiNative.T;
        if (t == null) return;
        var o = AiNative.Owner(tr.Creature.RowOwner);
        foreach (var other in tr.Refused) t->PairSet(o, tr.Entity.Value, other, (uint)Relation.Game, 0);
        tr.Refused.Clear();
    }

    private static unsafe void Forget(Tracked tr)
    {
        lock (Gate)
        {
            if (!Live.TryGetValue(tr.Entity.Value, out var current) || !ReferenceEquals(current, tr)) return;
            Live.Remove(tr.Entity.Value);
        }
        var t = AiNative.T;
        // a body that went took its settings with it (npcai.cpp on_destroy_entity): what is there now is another body's
        if (t == null || tr.Lifetime != AiNative.Lifetime(tr.Entity)) return;
        var o = AiNative.Owner(tr.Creature.RowOwner);
        t->EntityRow(o, tr.Entity.Value, null);
        t->PairClear(o, tr.Entity.Value);
    }

    /// <summary>Creatures of a block that the game spawned (spawn rules, saves), which no block call saw.</summary>
    private static void Poll()
    {
        Dictionary<string, AiCreature> byVariant;
        lock (Gate)
        {
            if (ByVariant.Count == 0) return;
            byVariant = new(ByVariant, StringComparer.Ordinal);
        }
        foreach (var e in World.Find("Enemy01BehaviorState"))
        {
            lock (Gate)
                if (Live.ContainsKey(e.Value))
                    continue;
            if (CreatureVariants.Of(e) is { } v && byVariant.TryGetValue(v.Id, out var c)) Track(c, e);
        }
    }

    // calling: the assembly of the code that called Blocks.SenseFilter (null: Kiln's own call through no entry).
    internal static void RegisterFilter(string name, Func<NpcView, EntityId, bool> filter, System.Reflection.Assembly? calling = null)
    {
        // Whose filter it is: the mod whose callback runs on this thread; with no mod on it (a live mod's own thread, a timer,
        // an await), the mod whose code the filter is, else the mod of the calling code (1.0, decision 3). Never Kiln's
        // ("kiln") for a live mod's filter: filed so, the mod's unload took Kiln's own filters with it, and its own stayed. A
        // late call (code of a mod that already unloaded; a boot author's after OnBoot) registers nothing, before any check.
        if (!ModContext.TryCallerOrRetired("Blocks.SenseFilter", out var onThread) ||
            !ModContext.TryCallerOrRetired("Blocks.SenseFilter", calling, out var context, filter)) return;
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(filter);
        // the unloading instance's own call (Kiln running its code as it unloads): 0.2.0-dev.33.23's argument checks, then nothing
        if (ModContext.LateCall("Blocks.SenseFilter", context)) return;
        var mod = context?.Info.Id ?? "kiln";
        Watch(mod, context);
        var key = context == null || name.Contains(':') ? name : $"{mod}:{name}";
        lock (Gate)
        {
            // gone since the check: the filter would replace the next load's of the same name
            if (context is { Gone: true }) return;
            Filters[key] = filter;
            FilterContexts[key] = context;
            FilterMods[key] = mod;
            // the plain name is the last registration's that had it in 0.2.0-dev.33: Kiln's own, or one with no mod on the thread
            if (context is null) PlainNames.Remove(name);
            else if (onThread is null && key != name) PlainNames[name] = key;
        }
        ObserveUnload(mod, filter, context?.Info);
    }

    // The key a data file of mod means by name: the mod's own filter; else the one that has the plain name (PlainNames, else
    // the name as kept). Under Gate.
    private static string FilterKey(string mod, string name)
    {
        if (name.Contains(':')) return name;
        if ($"{mod}:{name}" is var own && Filters.ContainsKey(own)) return own;
        return PlainNames.TryGetValue(name, out var key) && Filters.ContainsKey(key) ? key : name;
    }

    internal static Func<NpcView, EntityId, bool>? FindFilter(string mod, string name)
    {
        lock (Gate) return Filters.GetValueOrDefault(FilterKey(mod, name));
    }

    internal static Func<NpcView, EntityId, bool>? FindFilter(string mod, string name, out ModContext? owner)
    {
        lock (Gate)
        {
            var key = FilterKey(mod, name);
            owner = FilterContexts.GetValueOrDefault(key);
            return Filters.GetValueOrDefault(key);
        }
    }

    // ---- the read-back of RegisterFilter (Blocks.FindSenseFilter, Blocks.SenseFilters; since 1.0) ----

    /// <summary>The filter a data file of the reading mod names by <paramref name="name"/> (FilterKey): whose it is, never
    /// the code. Null for none, for a gone owner's leftover (Retire runs on a later tick), and for a late call.</summary>
    internal static NamedCodeInfo? FilterInfo(string api, System.Reflection.Assembly calling, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!ModContext.TryReader(api, calling, out var reader)) return null;
        lock (Gate)
        {
            var key = FilterKey(reader?.Info.Id ?? "kiln", name);
            return Filters.ContainsKey(key) ? FilterEntry(key, reader) : null;
        }
    }

    /// <summary>Every filter kept, by key (ordinal); empty for a late call.</summary>
    internal static IReadOnlyList<NamedCodeInfo> FilterInfos(string api, System.Reflection.Assembly calling)
    {
        if (!ModContext.TryReader(api, calling, out var reader)) return [];
        var list = new List<NamedCodeInfo>();
        lock (Gate)
            foreach (var key in Filters.Keys.Order(StringComparer.Ordinal))
                if (FilterEntry(key, reader) is { } info)
                    list.Add(info);
        return list;
    }

    // RegisterFilter files a filter under its mod's id ("kiln" for none), and its instance when one called. Under Gate.
    private static NamedCodeInfo? FilterEntry(string key, ModContext? reader)
    {
        var owner = FilterContexts.GetValueOrDefault(key);
        if (owner is { Gone: true }) return null;
        var mod = owner?.Info.Id ?? FilterMods.GetValueOrDefault(key);
        if (owner is null && mod == "kiln") mod = null;  // RegisterFilter's name for no mod: Kiln's own
        return NamedCodeInfo.Of(key, mod, owner, reader);
    }

    private static ModContext? FilterContext(string mod, string name)
    {
        lock (Gate) return FilterContexts.GetValueOrDefault(FilterKey(mod, name));
    }

    private static void ObserveUnload(string mod, Delegate callback, ModInfo? instance)
    {
        if (System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(callback.Method.Module.Assembly) is { IsCollectible: true } alc)
            alc.Unloading += _ =>
            {
                // the old assembly's unload comes after a reload's new instance took the watch: what that one set stays
                lock (Gate)
                    if (instance is not null && Watched.Contains(mod) && !ReferenceEquals(Instances.GetValueOrDefault(mod), instance))
                        return;
                Retire(mod);
            };
    }

    private static void CheckMods()
    {
        List<string> gone;
        lock (Gate) gone = Watched.Where(m => !Mods.IsLoaded(m) || !ReferenceEquals(Instances.GetValueOrDefault(m), Mods.Get(m)?.Info)).ToList();
        foreach (var mod in gone) Retire(mod);
    }

    internal static unsafe void Retire(string mod)
    {
        var t = AiNative.T;
        if (t != null) t->OwnerRelease(AiNative.Owner(mod));
        AiNative.ReleaseSight(mod);
        lock (Gate)
        {
            Watched.Remove(mod);
            Instances.Remove(mod);
            foreach (var v in ByVariant.Where(x => x.Value.Info.Mod == mod).Select(x => x.Key).ToList()) ByVariant.Remove(v);
            foreach (var k in Live.Where(x => x.Value.Creature.VillagerCurrent == null && x.Value.Creature.Info.Mod == mod).Select(x => x.Key).ToList()) Live.Remove(k);
            foreach (var name in FilterMods.Where(x => x.Value == mod).Select(x => x.Key).ToList())
            {
                Filters.Remove(name);
                FilterContexts.Remove(name);
                FilterMods.Remove(name);
                foreach (var plain in PlainNames.Where(x => x.Value == name).Select(x => x.Key).ToList()) PlainNames.Remove(plain);
            }
            Limits.Release(mod);
            LifetimeWarnings.Remove(mod);
        }
        FoeSight.Retire(mod);
        AiNative.Forget(mod);
    }

    /// <summary>The SenseFilter's look: everything it could notice within its range, asked once each; what it refuses it ignores until asked again.</summary>
    private static unsafe void Look(Tracked tr, Func<NpcView, EntityId, bool> filter)
    {
        if (!NpcServerSide.Now) return;
        var t = AiNative.T;
        if (t == null || !World.TryGetPosition(tr.Entity, out var at)) return;
        var seen = new HashSet<uint>();
        var hold = (float)Math.Clamp(tr.Creature.Every * 4, 2, LongestAnswer);
        void Ask(EntityId other)
        {
            if (tr.FilterFailed || seen.Count >= 256 || other == tr.Entity || !seen.Add(other.Value)) return;
            AiRuntime.Ask(tr, filter, other, hold);
        }
        foreach (var p in Players.All)
            if (!p.Entity.IsNone && World.TryGetPosition(p.Entity, out var pp) && pp.DistanceTo(at) <= tr.Creature.Range)
                Ask(p.Entity);
        foreach (var e in Creatures.Near(at, tr.Creature.Range)) Ask(e);
        // out of range now: what it refused before is forgotten (the pair runs out by itself)
        tr.Refused.RemoveWhere(x => !seen.Contains(x));
    }

    /// <summary>Asks the filter about one it could notice, and sets or gives back that pair by the answer.</summary>
    internal static unsafe void Ask(Tracked tr, Func<NpcView, EntityId, bool> filter, EntityId other, float hold)
    {
        var t = AiNative.T;
        if (t == null || !Current(tr)) return;
        var owner = AiNative.Owner(tr.Creature.RowOwner);
        bool ok;
        Interlocked.Increment(ref FilterCalls);
        try { ok = filter(new NpcView(tr.Entity), other); }
        catch (Exception x)
        {
            BlocksBridge.Log(LogLevel.Error, $"blocks: creature {tr.Creature.Info.Name}: its sense filter threw, and is off for {tr.Entity}: {x.Message}");
            if (!Current(tr)) return;
            tr.FilterFailed = true;
            GiveBackPairs(tr);
            return;
        }
        // The callback may retire its mod, redefine the block or replace the body.
        if (!Current(tr)) return;
        if (!ok)
        {
            Interlocked.Increment(ref FilterRefused);
            t->PairSet(owner, tr.Entity.Value, other.Value, (uint)Relation.Neutral, hold);
            tr.Refused.Add(other.Value);
        }
        else if (tr.Refused.Remove(other.Value))
        {
            t->PairSet(owner, tr.Entity.Value, other.Value, (uint)Relation.Game, 0);
        }
    }

    // ---- conditions that read the world ----

    /// <summary>Creatures (and players) within metres that it would fight (enemies) or that are on its side, by the game's checks with Kiln's in them.</summary>
    internal static int CountNear(EntityId me, double metres, bool enemies)
    {
        if (!World.TryGetPosition(me, out var at)) return 0;
        var n = 0;
        var useHooks = AiNative.Loaded && Factions.Available;
        var mine = SafeFaction(me);
        bool Counts(EntityId other)
        {
            if (useHooks)
            {
                try
                {
                    var (fights, friends) = Factions.Between(me, other);
                    return enemies ? fights : friends;
                }
                catch (Exception x) when (x is KeyNotFoundException or NotSupportedException) { return false; }
            }
            var hostile = NpcRuntime.Hostile(mine, SafeFaction(other));
            return enemies ? hostile : !hostile && mine == SafeFaction(other);
        }
        foreach (var e in Creatures.Near(at, metres))
            if (e != me && !Dead(e) && Counts(e)) n++;
        if (enemies)
            foreach (var p in Players.All)
                if (!p.Entity.IsNone && World.TryGetPosition(p.Entity, out var pp) && pp.DistanceTo(at) <= metres && Counts(p.Entity))
                    n++;
        return n;
    }

    private static Faction SafeFaction(EntityId e)
    {
        try { return Creatures.Of(e).Faction; }
        catch (Exception x) when (x is NotSupportedException or KeyNotFoundException or InvalidOperationException or ArgumentException) { return Faction.None; }
    }

    internal static IReadOnlyList<EntityId> SummonList(EntityId summoner)
    {
        lock (Gate)
            return Summons.TryGetValue((summoner.Value, AiNative.Lifetime(summoner)), out var l) ? l.Where(Alive).Select(x => x.E).ToList() : [];
    }

    internal static int SummonsOf(EntityId summoner)
    {
        lock (Gate)
            return Summons.TryGetValue((summoner.Value, AiNative.Lifetime(summoner)), out var l) ? l.Count(Alive) : 0;
    }

    // ---- actions ----

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RuleAction, object> BoundedActions = new();

    internal static RuleAction? Bounded(RuleAction action)
    {
        if (BoundedActions.TryGetValue(action, out _)) return action;
        if (action.Use?.Fn is not { } run) return null;
        EnsureTick();
        var bounded = Act.Custom(npc =>
        {
            BeginBudget();
            if (NpcServerSide.Now && World.Exists(npc.Entity) && !Dead(npc.Entity) && Limits.Action(npc.Entity.Value)) run(npc);
        });
        BoundedActions.Add(bounded, new object());
        return bounded;
    }

    private static void BeginBudget()
    {
        var step = AiNative.Step;
        Limits.Begin(step == 0 ? _step : step);
    }

    internal static void Heal(NpcView npc, double fraction)
    {
        if (fraction <= 0 || npc.HealthMax <= 0 || npc.Health <= 0) return;
        Combat.Heal(npc.Entity, (int)Math.Clamp(Math.Round(npc.HealthMax * fraction), 0, int.MaxValue));
    }

    internal static RuleAction SummonAction(SummonSpec spec) => Bounded(Act.Custom(npc => _ = SummonGuarded(spec, npc)))!;

    private static async Task SummonGuarded(SummonSpec spec, NpcView npc)
    {
        try { await Summon(spec, npc); }
        catch (Exception x) { BlocksBridge.Log(LogLevel.Warn, $"blocks: {spec.Mod}: a summon failed: {x.Message}"); }
    }

    private static async Task Summon(SummonSpec s, NpcView npc)
    {
        if (!NpcServerSide.Now || !World.TryGetPosition(npc.Entity, out var at)) return;
        Watch(s.Mod);
        var parentLife = AiNative.Lifetime(npc.Entity);
        if (parentLife == 0)
        {
            if (LifetimeWarnings.Add(s.Mod)) BlocksBridge.Log(LogLevel.Warn, $"blocks: {s.Mod}: summon refused: entity lifetime tracking is unavailable on this build");
            return;
        }
        var depth = Summons.Values.SelectMany(x => x).FirstOrDefault(x => x.E == npc.Entity && x.Lifetime == parentLife)?.Depth ?? 0;
        var (variant, handle) = Resolve(s);
        if (variant == null)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: {s.Mod}: a rule summons \"{s.Creature}\", which is no creature block, variant or game creature");
            return;
        }
        var side = s.Side == SummonSide.Summoner ? SafeFaction(npc.Entity) : Faction.None;
        var target = npc.Target;
        var targetLife = target.IsNone ? 0 : AiNative.Lifetime(target);
        var rng = Random.Shared;
        for (var i = 0; i < s.Count; i++)
        {
            if (!NpcServerSide.Now || parentLife != AiNative.Lifetime(npc.Entity) || Dead(npc.Entity)) return;
            BeginBudget();
            var lease = Limits.Reserve(s.Mod, npc.Entity.Value, depth, parentLife);
            if (lease == null) return;
            var claimed = false;
            EntityId made = default;
            ulong madeLife = 0;
            try
            {
                var a = rng.NextDouble() * Math.PI * 2;
                var d = s.Radius * (0.5 + 0.5 * rng.NextDouble());
                var pos = new WorldPosition(at.X + Math.Cos(a) * d, at.Y, at.Z + Math.Sin(a) * d);
                EntityId e;
                try { e = await Creatures.Spawn(variant, pos, (float)(rng.NextDouble() * 360), new CreatureSpawnOptions { Tag = $"blocks:{s.Mod}:summon", Flags = SpawnFlags.Transient }); }
                catch (Exception x) when (x is ArgumentException or KeyNotFoundException or InvalidOperationException or NotSupportedException)
                {
                    BlocksBridge.Log(LogLevel.Warn, $"blocks: {s.Mod}: a summon of \"{s.Creature}\" failed: {x.Message}");
                    return;
                }
                made = e;
                madeLife = AiNative.Lifetime(e);
                if (!NpcServerSide.Now || !lease.Active || parentLife != AiNative.Lifetime(npc.Entity))
                {
                    if (NpcServerSide.Now) Spawn.Destroy(e);
                    return;
                }
                var childLife = madeLife;
                if (childLife == 0) { Spawn.Destroy(e); return; }
                Interlocked.Increment(ref SummonsMade);
                if (handle != null)
                {
                    NpcRuntime.Spawned(handle.Info, e);
                    Spawned(handle.Info, e);
                }
                lock (Gate)
                {
                    if (!Summons.TryGetValue((npc.Entity.Value, parentLife), out var list)) Summons[(npc.Entity.Value, parentLife)] = list = new();
                    list.Add(new Summoned(e, s.Seconds > 0 ? Clock.ElapsedMilliseconds + (long)(s.Seconds * 1000) : 0, childLife, depth + 1, lease));
                }
                claimed = true;
                try
                {
                    var c = Creatures.Of(e);
                    if (side != Faction.None) c.Faction = side;
                    if (!target.IsNone && targetLife != 0 && targetLife == AiNative.Lifetime(target)) c.Command.Attack(target, 5000);
                }
                catch (Exception x) when (x is NotSupportedException or InvalidOperationException or KeyNotFoundException or ArgumentException) { }
            }
            finally
            {
                if (!claimed)
                {
                    lease.Dispose();
                    if (NpcServerSide.Now && madeLife != 0 && madeLife == AiNative.Lifetime(made)) Spawn.Destroy(made);
                }
            }
        }
        Watch(s.Mod);
        EnsureTick();
    }

    // A creature block of this mod or another ("mod:name"), a variant, or a game template, in that order.
    private static (string? Variant, CreatureHandle? Handle) Resolve(SummonSpec s)
    {
        var name = s.Creature;
        var mod = s.Mod;
        if (name.Contains(':'))
        {
            mod = name[..name.IndexOf(':')];
            name = name[(name.IndexOf(':') + 1)..];
        }
        if (Blocks.Find(name, mod) is CreatureHandle h) return (h.Variant, h);
        if (CreatureVariants.Get(s.Creature) != null) return (s.Creature, null);
        return (Creatures.Template(s.Creature) != null ? s.Creature : null, null);
    }

    private static bool Alive(Summoned x) => x.Lease.Active && World.Exists(x.E) && x.Lifetime == AiNative.Lifetime(x.E) && !Dead(x.E);

    private static void ExpireSummons()
    {
        List<Summoned> drop = [];
        lock (Gate)
        {
            if (Summons.Count == 0) return;
            foreach (var (k, list) in Summons.ToList())
            {
                foreach (var x in list.ToList())
                {
                    var alive = World.Exists(x.E) && x.Lifetime == AiNative.Lifetime(x.E);
                    if (alive && (!x.Lease.Active || x.Until > 0 && x.Until <= _now)) drop.Add(x);
                    if (!Alive(x) || x.Until > 0 && x.Until <= _now)
                    {
                        x.Lease.Dispose();
                        list.Remove(x);
                    }
                }
                if (list.Count == 0) Summons.Remove(k);
            }
        }
        foreach (var x in drop)
            try
            {
                if (World.Exists(x.E) && x.Lifetime == AiNative.Lifetime(x.E)) Spawn.Destroy(x.E);
            }
            catch (Exception) { }
    }

    internal static void Cast(NpcCreature c, Guid program, NpcView npc)
    {
        if (!World.TryGetPosition(npc.Entity, out var at)) return;
        var target = npc.Target;
        var yaw = 0f;
        if (!target.IsNone && World.TryGetPosition(target, out var tp))
            yaw = (float)(Math.Atan2(tp.X - at.X, tp.Z - at.Z) * 180 / Math.PI);
        var options = new ImpactOptions
        {
            Root = npc.Entity, YawDegrees = yaw, Tag = $"blocks:{c.Mod}:{c.Name}:cast",
            Configs = target.IsNone ? null : new ImpactConfigs { [$"0x{EffectEmitter.CfgTarget:x8}"] = target },
        };
        _ = RunCast(c, program, at, options);
    }

    private static async Task RunCast(NpcCreature c, Guid program, WorldPosition at, ImpactOptions options)
    {
        try
        {
            await Abilities.RunProgram(program, at, options);
            Interlocked.Increment(ref CastsRun);
        }
        catch (Exception x) { BlocksBridge.Log(LogLevel.Warn, $"blocks: creature {c.Name}: a cast did not start: {x.Message}"); }
    }
}

/// <summary>What the AI blocks did since the server started, for tests and admin commands. Tick thread.</summary>
public static class AiStats
{
    /// <summary>Sense filter calls, and how many of them refused.</summary>
    public static long FilterCalls => Interlocked.Read(ref AiRuntime.FilterCalls);
    /// <summary>How many of the <see cref="FilterCalls"/> refused.</summary>
    public static long FilterRefused => Interlocked.Read(ref AiRuntime.FilterRefused);
    /// <summary>Creatures given their own relations.</summary>
    public static long Rows => Interlocked.Read(ref AiRuntime.RowsWritten);
    /// <summary>Creatures summoned by rules.</summary>
    public static long Summons => Interlocked.Read(ref AiRuntime.SummonsMade);
    /// <summary>Casts started by rules.</summary>
    public static long Casts => Interlocked.Read(ref AiRuntime.CastsRun);
    /// <summary>The creatures this one summoned that still live. Tick thread.</summary>
    [TickThreadOnly]
    public static IReadOnlyList<EntityId> SummonsOf(EntityId summoner)
    {
        Game.AssertTickThread();
        return AiRuntime.SummonList(summoner);
    }
}
