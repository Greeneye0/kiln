// SPDX-License-Identifier: MIT
// A villager's mind at run time (NpcBlock.AI and NpcBlock.Behaviour). Here: which villager it is for, and the fighting mind of one with a
// combat body (NpcCompiler.Villager.cs); the mind of one without: VillagerMinds.Civilian.cs. The server world's tick
// thread only (a dedicated server's, or the world a client hosts). For each NPC block with one, the villager of its clone template:
//   at once                  his mind's AI values and feature switches go on once per villager, as layers of the NPC's own owner
//                            ("blocks:<mod>:npc:<key>"). A field a fight order also writes (VillagerMind.OrderPaths: guard distances, post
//                            radius, aggro, health scale, range, arsenal) waits while his order holds it now (VillagerFights.OrderHolds: what
//                            the order and its options wrote and have not dropped), since the last layer set is on top. Each goes on once:
//                            a later order's layer goes on top of his, and its stand-down or calm drops only its own
//   his order's arsenal      the behaviour's own attacks and rules (VillagerMind.Own) go on the arsenal any fight order of his sets (his
//                            style's or its reach variant): an arsenal of his own, from it, under the NPC's owner (Kiln.Creatures'
//                            VillagerArsenals), bound while his mind has him and the entity is still that body; letting go sets his
//                            order's arsenal again first, then removes his own. Its rules run while his enemy brain does: while he fights
//   while he fights          his faction (when the block has one), the target picker every PickEvery seconds, and a brain of the block that
//                            drives him (NpcRuntime, under kiln.creature_control's lease) until he is no longer fighting (downed, stood down)
//   each attack his brain starts   the attack picker, through VillagerAttackChoices: one chooser per mod whose picker code a mind runs
//                            (registered as that mod, so the ordering mod's own come first), answering only under the fight order the
//                            mind has bound (its generation); an attack's cooldown counts from the last chosen attack that started
// The mod unloads or reloads, the NPC is defined again without one, or he is gone: his layers go, the brain stops, the chooser goes with the
// last picker. One who is running away just then keeps his own attacks and rules until he has stopped: the rule among them that takes him
// back to his post (NpcCompiler.AfterFlee) runs when he stops, and without it he would cower where he is until something hits him.
// His villager worker, routine, talk, vendor, roster, place and save are never touched here.
using System.Diagnostics;

namespace Kiln;

/// <summary>An attack a villager's mind can name: a game sequence, and when it may be chosen.</summary>
internal sealed record VillagerMindAttack(Guid Sequence, double Range, double? MinRange, double? Cooldown, double? Chance);

/// <summary>Something he is to play, looked up in his animation graph once he is in the world: one of his attacks (<paramref name="Field"/>
/// null), or a motion of his enemy brain by the field that names it: a sequence, or with <paramref name="State"/> a state itself.</summary>
/// <param name="Lacks">The game data Kiln was made with has no such state in his graph: the answer where the running game can't be read.</param>
internal sealed record VillagerMotion(string Name, string? Field = null, Guid Sequence = default, bool State = false, bool Lacks = false);

/// <summary>A villager's mind as NpcCompiler lowered it.</summary>
internal sealed class VillagerMind
{
    public required string Mod;
    public required string Name;
    public required string Key;
    /// <summary>He has no combat body: the mind is for the one brain he has, the villagers' worker (NpcCompiler.Civilian.cs;
    /// VillagerMinds.Civilian.cs runs it).</summary>
    public bool Civilian;
    /// <summary>A civilian's roaming range when the block gives one: the game's way home must leave him that far.</summary>
    public double? Wanders;
    /// <summary>His clone template: the world has at most one villager of it.</summary>
    public required Guid Clone;
    /// <summary>What his brain and his layers run with (the NPC's own owner, context, sight, faction, perception, attack sequences).</summary>
    public required NpcCreature Info;
    public ModContext? Definition, TargetContext, AttackContext, FilterContext;
    public required ModContext[] Owners;
    public AIBlock? Ai;
    /// <summary>His enemy brain's values by path (<c>Enemy01BehaviorState</c> unless a path names another component).</summary>
    public required IReadOnlyDictionary<string, string> Values;
    public EnemyFeatures Enable, Disable;
    /// <summary>How far from his post, or from the player he escorts, he goes after an enemy (VillagerFights.OwnLeash); null: as his order says.</summary>
    public double? Leash;
    public Faction? Faction;
    public Func<NpcView, EntityId>? PickTarget;
    public Func<NpcView, string?>? PickAttack;
    public double PickEvery = 0.25;
    public IReadOnlyDictionary<string, VillagerMindAttack> Attacks = new Dictionary<string, VillagerMindAttack>();
    /// <summary>What of it his graph has to have a state for; what it has none for is named in kiln.log.</summary>
    public IReadOnlyList<VillagerMotion> Motions = [];
    /// <summary>His behaviour's own attacks and rules on his order's arsenal; null when it has none.</summary>
    public VillagerAdditions? Own;
    /// <summary>The mod instance that defined it: when another is loaded (or none), the mind goes.</summary>
    public ModInfo? Instance;

    /// <summary>The fields of his enemy brain a fight order writes under its own owner (GameVillagerCombat: GuardTarget, GuardStart,
    /// HomeRadius, Aggro, HealthScale, LeashPath): his values for these go on only while no order holds them, so the order's stay on
    /// top.</summary>
    internal static readonly string[] OrderPaths =
    [
        "guardSetup.targetDistance", "guardSetup.startDistance", "homeZoneSetup.radius", "combatCommitmentSetup.gain.inRange.range",
        "EnemyScaling.enemyLevelScaling.healthScaleFactor", "EnemyArsenalReference.arsenal", ChaseLeash.Component + "." + ChaseLeash.Field,
        .. VillagerRanged.Paths,
    ];

    internal static bool IsOrderPath(string path) => OrderPaths.Contains(Bare(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>A path of Enemy01BehaviorState without that component's name (how villager combat names its fields).</summary>
    internal static string Bare(string path) =>
        path.StartsWith("Enemy01BehaviorState.", StringComparison.OrdinalIgnoreCase) ? path["Enemy01BehaviorState.".Length..] : path;

    /// <summary>His values that go on at once.</summary>
    internal IReadOnlyDictionary<string, string> Free => Values.Where(x => !IsOrderPath(x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
    /// <summary>His values for the fields a fight order writes: each on once his order does not hold it.</summary>
    internal IReadOnlyDictionary<string, string> Held => Values.Where(x => IsOrderPath(x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
}

/// <summary>What <see cref="VillagerMinds"/> needs from the game (a fake in tests).</summary>
internal interface IVillagerMindGame
{
    /// <summary>The server world's tick thread (NpcServerSide.Now).</summary>
    bool ServerNow { get; }
    /// <summary>A game client with no hosted world: whatever the minds held went with the world.</summary>
    bool WorldGone { get; }
    long NowMs { get; }
    long Session { get; }
    ulong Incarnation(EntityId e);
    bool Alive(VillagerMind m);
    /// <summary>The villager of a clone template now; None when the world has none.</summary>
    EntityId Find(Guid clone);
    /// <summary>The villager an entity is now; null when it is none.</summary>
    Villager? Of(EntityId e);
    bool Exists(EntityId e);
    /// <summary>His combat body is in this start (villagers.combat.body): his enemy brain is there to tune.</summary>
    bool HasBody(EntityId e);
    /// <summary>His fight order now; null when no mod ordered him.</summary>
    VillagerWalks.Fight? Fight(EntityId e);
    /// <summary>The fields his fight order holds now (VillagerFights.OrderHolds); null when no mod ordered him.</summary>
    IReadOnlyList<string>? OrderHolds(EntityId e);
    /// <summary>Whether his graph of this start has a state for it, as both are in the running game; null when that can't be read.</summary>
    bool? Shows(VillagerMind m, EntityId e, VillagerMotion motion);
    /// <summary>These values on his enemy brain, and with <paramref name="features"/> his mind's feature switches.</summary>
    void Apply(VillagerMind m, EntityId e, IReadOnlyDictionary<string, string> values, bool features);
    void SetFaction(VillagerMind m, EntityId e, Faction? faction);
    /// <summary>The leash of his own in every fight from now on (VillagerFights.OwnLeash); null: none any more.</summary>
    void SetLeash(VillagerMind m, EntityId e, double? metres);
    void PreferTarget(VillagerMind m, EntityId e, EntityId target, double seconds);
    void ReleaseTarget(VillagerMind m, EntityId e);
    /// <summary>Everything the mind's owner holds on him.</summary>
    void Clear(VillagerMind m, EntityId e);
    /// <summary>His own attacks and rules on his order's arsenal from now on, while <paramref name="current"/> holds (VillagerArsenals.Bind).</summary>
    void AddOwn(VillagerMind m, EntityId e, Func<bool> current);
    /// <summary>He runs away now, or waits where he stopped (EnemyState.Flee, WaitAfterFlee).</summary>
    bool Flees(EntityId e);
    /// <summary>His order's arsenal without them (in the same world), then they go (VillagerArsenals.Unbind).</summary>
    void DropOwn(VillagerMind m, EntityId e, bool sameWorld);
    void StartBrain(VillagerMind m, EntityId e, Func<bool> current, Func<bool> sameBody);
    void StopBrain(VillagerMind m, EntityId e);
    /// <summary>A civilian's values as his own layers, his side, and room for his roaming range.</summary>
    void ApplyCivilian(VillagerMind m, EntityId e);
    /// <summary>The roaming range saved with him, which the game takes before his template's: a player chose it, or a mod placed him with
    /// it. Null when there is none.</summary>
    double? SavedRange(EntityId e);
    /// <summary>His worker is to rest whenever nothing before the brain wants him (VillagerHolds.StartBrain). Null, or why not.</summary>
    string? Hold(VillagerMind m, Villager v);
    void EndHold(Villager v);
    /// <summary>The brain may act on him in this step (VillagerHolds.BrainHas).</summary>
    bool BrainHas(EntityId e);
    /// <summary>In the step the brain lost him: somebody Kiln can name wanted him (VillagerHolds.Wanted).</summary>
    bool Wanted(EntityId e);
    /// <summary>He is on a command of the game's (VillagerHolds.TookCommand).</summary>
    bool TookCommand(EntityId e);
    /// <summary>Starts the block's brain on a civilian; <paramref name="threw"/> is called once if it throws. False: it did not start.</summary>
    bool Drive(VillagerMind m, EntityId e, Func<bool> current, Func<bool> sameBody, Action threw);
    /// <summary>The block's brain still has him (its lease has not ended).</summary>
    bool Drives(VillagerMind m, EntityId e);
    /// <summary>His npcai row and sense filter (AiRuntime), for this incarnation.</summary>
    bool Track(VillagerMind m, EntityId e, Func<bool> current);
    void Untrack(VillagerMind m, EntityId e, bool sameWorld);
    /// <summary>Runs the mod's code (a picker) as the mod that defined the mind.</summary>
    T As<T>(ModContext? owner, Func<T> code);
    double? Distance(EntityId a, EntityId b);
    double Roll();
    /// <summary>Adds a chooser as <paramref name="mod"/> (null: Kiln), told whether each of its choices started.</summary>
    IDisposable Choose(ModContext? mod, VillagerAttackChooser chooser, Action<VillagerAttackResult> result);
    void Log(LogLevel level, string text);
}

internal static partial class VillagerMinds
{
    // kiln-game-value: not a game value: how often (in steps) the world is searched for a mind's villager, and his fight order read
    internal const ulong FindEvery = 24, FightEvery = 6;

    internal static IVillagerMindGame Game = new GameVillagerMinds();

    private sealed class Live
    {
        public required VillagerMind Mind;
        public EntityId Villager;
        public long Session;
        public ulong Incarnation, PickedLife;
        public EntityId PickedTarget;
        public object? Generation, PickedFor, Obsolete;
        public bool Applied, HeldOn, Tracked, Driven, Preferred, Owned, Leashed;
        public Civil? Civil;  // a civilian's brain (VillagerMinds.Civilian.cs)
        public long NextPick, PickedUntil, LastStart = long.MinValue;
        public string? Picked;
        public readonly HashSet<string> Warned = new(StringComparer.Ordinal);
        public readonly HashSet<string> HeldDone = new(StringComparer.Ordinal);  // his order-path values that went on
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<(string Mod, string Key), Live> Minds = new();
    private static readonly List<Live> Retired = [];
    private static readonly List<Live> Leaving = [];  // gone, but their villager still runs away on their rules (tick thread)
    private static readonly HashSet<ModContext> Watched = [];
    private static IDisposable? _tick;
    // the attack choosers: one per mod whose picker code a mind runs (KilnKey: a picker of no mod's)
    private static readonly Dictionary<object, IDisposable> Choosers = [];
    private static readonly object KilnKey = new();

    /// <summary>How many minds are registered now (tests).</summary>
    internal static int Count
    {
        get { lock (Gate) return Minds.Count; }
    }

    /// <summary>The NPC block <paramref name="key"/> of <paramref name="mod"/> was defined: its mind from now on (null: none). Any thread; the
    /// world is touched on the next server tick.</summary>
    internal static void Register(string mod, string key, VillagerMind? mind)
    {
        lock (Gate)
        {
            if (mind != null)
            {
                foreach (var owner in mind.Owners)
                {
                    if (!owner.Alive || owner.Unloading) return;
                    if (Watched.Add(owner)) owner.Retiring += () => Retire(owner);
                    if (!owner.Alive) { Watched.Remove(owner); return; }
                }
            }
            if (Minds.Remove((mod, key), out var old)) Retired.Add(old);
            if (mind != null) Minds[(mod, key)] = new Live { Mind = mind };
            else if (old == null) return;
            _tick ??= BlocksBridge.AddTick("kiln villager minds", OnTick);
        }
        Chooser();
    }

    /// <summary>A mod instance unloads: its minds go at the next server tick.</summary>
    private static void Retire(ModContext context)
    {
        lock (Gate)
        {
            Watched.Remove(context);
            foreach (var k in Minds.Where(x => x.Value.Mind.Owners.Contains(context)).Select(x => x.Key).ToList())
            {
                Retired.Add(Minds[k]);
                Minds.Remove(k);
            }
        }
        Chooser();
    }

    internal static void OnTick(ulong step)
    {
        if (!Game.ServerNow)
        {
            if (Game.WorldGone) Forget();
            return;
        }
        List<Live> retired, minds;
        lock (Gate) minds = [.. Minds.Values];
        var gone = minds.Where(l => !Game.Alive(l.Mind)).ToList();
        lock (Gate)
        {
            foreach (var l in gone)
                if (Minds.TryGetValue((l.Mind.Mod, l.Mind.Key), out var current) && ReferenceEquals(current, l))
                {
                    Minds.Remove((l.Mind.Mod, l.Mind.Key));
                    Retired.Add(l);
                }
            retired = [.. Retired];
            Retired.Clear();
            minds = [.. Minds.Values];
        }
        if (retired.Count > 0) Chooser();
        foreach (var l in retired) Guard(l, "drop", () => Undo(l));
        foreach (var l in Leaving.Where(l => !RunsAway(l)).ToList())
        {
            Leaving.Remove(l);
            Guard(l, "drop", () => Game.DropOwn(l.Mind, l.Villager, SameBody(l, l.Villager)));
        }
        var now = Game.NowMs;
        foreach (var l in minds) Guard(l, "run", () => Step(l, step, now));
    }

    private static bool Registered(Live l)
    {
        lock (Gate) return Minds.TryGetValue((l.Mind.Mod, l.Mind.Key), out var current) && ReferenceEquals(l, current);
    }

    private static bool SameBody(Live l, EntityId e) =>
        Game.ServerNow && l.Session == Game.Session && l.Villager == e && !e.IsNone && Game.Exists(e) &&
        l.Incarnation != 0 && Game.Incarnation(e) == l.Incarnation;

    private static bool Current(Live l, EntityId e) =>
        Registered(l) && Game.Alive(l.Mind) && SameBody(l, e) && (l.Mind.Civilian || Game.HasBody(e));

    // WalkView supplies the actual order generation, even for a Fight reusing the very same order object.
    // Mode alone also includes the interval where the worker is still waking up.
    private static bool Fighting(Live l, EntityId e, object generation) =>
        Current(l, e) && Game.Fight(e) is { Mode: VillagerCombatMode.Fighting, Ready: true } f &&
        ReferenceEquals(f.Generation, generation);

    private static void Step(Live l, ulong step, long now)
    {
        var m = l.Mind;
        if (!Registered(l) || !Game.Alive(m)) return;
        if (!l.Villager.IsNone && !SameBody(l, l.Villager))
        {
            // Combat can still hold the old order for this entity id until its next pump.
            l.Obsolete = l.Generation ?? l.PickedFor ?? l.Obsolete;
            Undo(l);
        }
        if (l.Villager.IsNone || step % FindEvery == 0)
        {
            var e = Game.Find(m.Clone);
            if (e != l.Villager)
            {
                if (!l.Villager.IsNone) Undo(l);
                if (e.IsNone || !Registered(l) || !Game.Alive(m)) return;
                var incarnation = Game.Incarnation(e);
                if (incarnation == 0)
                {
                    Warn(l, "identity", LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: cannot identify the live villager {e}, waiting for its incarnation");
                    return;
                }
                l.Session = Game.Session;
                l.Incarnation = incarnation;
                l.Villager = e;
            }
        }
        var v = l.Villager;
        if (m.Civilian)
        {
            if (!v.IsNone) StepCivilian(l, v, now);
            return;
        }
        if (v.IsNone || step % FightEvery != 0 && l.Generation == null && l.Applied) return;
        if (!Game.HasBody(v))
        {
            if (l.Applied || l.Tracked) Undo(l);
            Warn(l, "body", LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: {v} has no combat body in this start (villagers.combat.body): his ai and behaviour wait for one");
            return;
        }
        if (!l.Tracked)
        {
            var life = l.Incarnation;
            l.Tracked = Game.Track(m, v, () => l.Incarnation == life && Current(l, v));
            if (!l.Tracked)
                Warn(l, "npcai", LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: waiting for npcai to track {v} for relations and sense filtering");
            if (!Current(l, v)) return;
        }
        if (!l.Applied)
        {
            var free = m.Free;
            if (free.Count > 0 || m.Enable != EnemyFeatures.None || m.Disable != EnemyFeatures.None) Game.Apply(m, v, free, features: true);
            l.Applied = true;
            Look(l, v);
        }
        if (m.Leash != null && !l.Leashed)
        {
            l.Leashed = true;
            Game.SetLeash(m, v, m.Leash);
        }
        if (!Current(l, v)) return;
        var fight = Game.Fight(v);
        // Binding his own sets his order's arsenal again: never an order of the body this entity id had before.
        var stale = l.Obsolete != null && ReferenceEquals(l.Obsolete, fight?.Generation);
        if (m.Own != null && !l.Owned && !stale)
        {
            l.Owned = true;
            var life = l.Incarnation;
            Game.AddOwn(m, v, () => life == l.Incarnation && Current(l, v));
            if (!Current(l, v)) return;
        }
        if (!l.HeldOn) Hold(l, v);
        if (stale) return;
        l.Obsolete = null;
        var generation = fight is { Mode: VillagerCombatMode.Fighting, Ready: true } f ? f.Generation : null;
        if (l.Generation != null && !ReferenceEquals(l.Generation, generation))
        {
            EndFight(l, v);
            if (generation == null || !Fighting(l, v, generation)) return;
        }
        if (generation == null) return;
        if (l.Generation == null)
        {
            l.Generation = generation;
            l.NextPick = now;
            if (m.Faction is { } faction) Game.SetFaction(m, v, faction);
            if (!Fighting(l, v, generation)) return;
            if (m.Info.Brain != null)
            {
                l.Driven = true;
                var life = l.Incarnation;
                Game.StartBrain(m, v, () => ReferenceEquals(l.Generation, generation) && Fighting(l, v, generation),
                    () => life == l.Incarnation && SameBody(l, v));
                if (!Fighting(l, v, generation)) return;
            }
        }
        // Attack owns the native preference slot. A second PreferTarget would evict it, even with another owner.
        if (fight?.Order is VillagerFightOrder.Attack || m.PickTarget is not { } pick || now < l.NextPick) return;
        l.NextPick = now + (long)(m.PickEvery * 1000);
        var target = Picked(l, "pickTarget", m.TargetContext, () => pick(new NpcView(v)));
        if (!Fighting(l, v, generation)) return;
        if (!target.IsNone && Game.Exists(target))
        {
            Game.PreferTarget(m, v, target, m.PickEvery * 3);
            l.Preferred = true;
        }
        else if (l.Preferred)
        {
            Game.ReleaseTarget(m, v);
            l.Preferred = false;
        }
    }

    // What he is to play and his graph has no state for, once per definition. Asked with his values on him: a field may name another
    // sequence than his body's, and a game update may change the sequences or the graph.
    private static void Look(Live l, EntityId v)
    {
        var m = l.Mind;
        foreach (var x in m.Motions)
        {
            if (Game.Shows(m, v, x) ?? !x.Lacks) continue;
            Warn(l, $"motion {x.Field} {x.Name}", LogLevel.Warn, x.Field == null
                ? $"blocks: {m.Mod}: npc {m.Name}: attack \"{x.Name}\" plays a state his graph does not have, so he stands still while it hits. Let it play one of the player's melee states his styles bring, or a game sequence that does"
                : $"blocks: {m.Mod}: npc {m.Name}: {x.Name}: his {x.Field} plays a state his graph does not have, so nothing is seen of it. Set ai.tune[\"{x.Field}\"] to a game {(x.State ? "state" : "sequence")} his graph can play");
        }
    }

    // His values for fields a fight order writes: each goes on once his order does not hold it now (a later set is on top, so
    // one set while the order holds it would hide the order's). Once on, the order's later layer sits on top of it and its
    // reset shows it again.
    private static void Hold(Live l, EntityId v)
    {
        var m = l.Mind;
        var holds = Game.OrderHolds(v);
        var now = m.Held.Where(x => !l.HeldDone.Contains(x.Key) &&
            (holds == null || !holds.Contains(VillagerMind.Bare(x.Key), StringComparer.OrdinalIgnoreCase)))
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        if (now.Count > 0)
        {
            Game.Apply(m, v, now, features: false);
            l.HeldDone.UnionWith(now.Keys);
        }
        l.HeldOn = l.HeldDone.Count == m.Held.Count;
    }

    private static void EndFight(Live l, EntityId v)
    {
        var m = l.Mind;
        l.Generation = null;
        ResetPick(l);
        if (l.Driven)
        {
            l.Driven = false;
            Game.StopBrain(m, v);
        }
        if (m.Faction != null && SameBody(l, v)) Game.SetFaction(m, v, null);
        if (l.Preferred && SameBody(l, v)) Game.ReleaseTarget(m, v);
        l.Preferred = false;
    }

    private static void Undo(Live l)
    {
        var v = l.Villager;
        if (v.IsNone) return;
        l.Generation = null;
        if (l.Tracked) Game.Untrack(l.Mind, v, l.Session == Game.Session);
        if (l.Driven) Game.StopBrain(l.Mind, v);
        EndCivilian(l);
        if (l.Leashed) Game.SetLeash(l.Mind, v, null);  // whoever has the id now: only what this mind gave it
        if (l.Owned && RunsAway(l))
            Leaving.Add(new Live { Mind = l.Mind, Villager = v, Session = l.Session, Incarnation = l.Incarnation, Owned = true });
        else if (l.Owned) Game.DropOwn(l.Mind, v, SameBody(l, v));  // his order's arsenal without them first, then they go
        if (SameBody(l, v) && (l.Applied || l.Tracked)) Game.Clear(l.Mind, v);
        Reset(l);
    }

    // In a fight whose order still stands (another mod's, when his own has unloaded).
    private static bool RunsAway(Live l) =>
        SameBody(l, l.Villager) && Game.Fight(l.Villager) is { Mode: VillagerCombatMode.Fighting } && Game.Flees(l.Villager);

    private static void ResetPick(Live l)
    {
        l.PickedFor = null;
        l.Picked = null;
        l.PickedUntil = 0;
    }

    private static void Reset(Live l)
    {
        l.Villager = default;
        l.Generation = null;
        l.Incarnation = 0;
        l.Applied = l.HeldOn = l.Driven = l.Preferred = l.Tracked = l.Owned = l.Leashed = false;
        l.HeldDone.Clear();
        l.Civil = null;
        l.LastStart = long.MinValue;  // a cooldown is his body's: a new body starts without one
        ResetPick(l);
    }

    /// <summary>The hosted world stopped. Drop managed references without calling the old world.</summary>
    private static void Forget()
    {
        lock (Gate)
        {
            foreach (var l in Retired.Concat(Leaving).Concat(Minds.Values))
            {
                if (l.Tracked) Game.Untrack(l.Mind, l.Villager, false);
                if (l.Owned) Game.DropOwn(l.Mind, l.Villager, false);
                Reset(l);
            }
            Retired.Clear();
            Leaving.Clear();
        }
    }

    private static T Picked<T>(Live l, string what, ModContext? owner, Func<T> code)
    {
        try { return Game.As(owner, code); }
        catch (Exception x)
        {
            Warn(l, what, LogLevel.Error, $"blocks: {l.Mind.Mod}: npc {l.Mind.Name}: its {what} threw, and the game chooses for it: {x.Message}");
            return default!;
        }
    }

    private static void Guard(Live l, string what, Action run)
    {
        try { run(); }
        catch (Exception x) when (x is ArgumentException or InvalidOperationException or NotSupportedException or KeyNotFoundException or KilnUnavailableException)
        {
            Warn(l, what + x.GetType().Name, LogLevel.Error, $"blocks: {l.Mind.Mod}: npc {l.Mind.Name}: his mind could not {what} on {l.Villager}: {x.Message}");
        }
    }

    private static void Warn(Live l, string key, LogLevel level, string text)
    {
        if (l.Warned.Add(key)) Game.Log(level, text);
    }

    // ---- the attack picker ----

    private static object KeyOf(VillagerMind m) => (object?)m.AttackContext ?? KilnKey;

    // One chooser per mod whose picker a mind runs, registered as that mod: VillagerAttackChoices asks the ordering mod's own
    // choosers first, admits only a live mod and names it in its log lines.
    private static void Chooser()
    {
        var drop = new List<IDisposable>();
        lock (Gate)
        {
            var want = Minds.Values.Where(l => l.Mind.PickAttack != null).Select(l => KeyOf(l.Mind)).ToHashSet();
            foreach (var k in Choosers.Keys.Where(k => !want.Contains(k)).ToList())
            {
                drop.Add(Choosers[k]);
                Choosers.Remove(k);
            }
            foreach (var k in want.Where(k => !Choosers.ContainsKey(k)).ToList())
                Choosers[k] = Game.Choose(k as ModContext, ask => Choose(ask, k), Started);
        }
        foreach (var d in drop) d.Dispose();
    }

    /// <summary>A chooser's choice started (or not): a started one is his last attack, which the cooldowns count from.</summary>
    internal static void Started(VillagerAttackResult r)
    {
        if (!r.Started) return;
        Live? l;
        lock (Gate) l = Minds.Values.FirstOrDefault(x => x.Villager == r.Villager && x.Mind.PickAttack != null);
        if (l != null && SameBody(l, r.Villager)) l.LastStart = Game.NowMs;
    }

    /// <summary>Kiln's chooser for the minds whose picker is <paramref name="key"/>'s (null: any): for a villager whose mind has an attack
    /// picker, the attack it names (a game sequence) when it may be chosen now (its range to his target, the cooldown since his last chosen
    /// attack started, its chance), asked under the fight order the mind has bound; null (his brain's own) for everyone else and otherwise.</summary>
    internal static VillagerAttackChoice? Choose(VillagerAttackAsk ask, object? key = null)
    {
        if (!Game.ServerNow || ask.Fight is not { Mode: VillagerCombatMode.Fighting } snapshot || snapshot.Target.IsNone ||
            ask.Generation is not { } asked) return null;
        var e = snapshot.Villager.Entity;
        Live? l;
        lock (Gate) l = Minds.Values.FirstOrDefault(x => x.Villager == e && x.Mind.PickAttack != null && (key == null || KeyOf(x.Mind) == key));
        if (l == null || !Current(l, e) ||
            Game.Fight(e) is not { Mode: VillagerCombatMode.Fighting, Ready: true, Generation: { } generation } fight ||
            !ReferenceEquals(asked, generation) || !ReferenceEquals(l.Generation, generation) ||
            ReferenceEquals(l.Obsolete, generation) || !ReferenceEquals(snapshot.Order, fight.Order) || !ReferenceEquals(snapshot.Owner, fight.Owner?.Info) ||
            snapshot.Target != fight.Target) return null;
        var targetLife = Game.Incarnation(snapshot.Target);
        if (targetLife == 0) return null;
        var m = l.Mind;
        var now = Game.NowMs;
        if (!ReferenceEquals(l.PickedFor, generation))
        {
            ResetPick(l);
            l.PickedFor = generation;
        }
        if (now >= l.PickedUntil || l.PickedTarget != snapshot.Target || l.PickedLife != targetLife)
        {
            var picked = Picked(l, "pickAttack", m.AttackContext, () => m.PickAttack!(new NpcView(e)));
            if (!Fighting(l, e, generation) || Game.Fight(e)?.Target != snapshot.Target ||
                Game.Incarnation(snapshot.Target) != targetLife) return null;
            l.Picked = picked;
            l.PickedTarget = snapshot.Target;
            l.PickedLife = targetLife;
            l.PickedUntil = now + (long)(m.PickEvery * 1000);
        }
        if (l.Picked is not { } name) return null;
        if (!m.Attacks.TryGetValue(name, out var a))
        {
            Warn(l, "unknown:" + name, LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: pickAttack named \"{name}\", which is not one of its attacks ({string.Join(", ", m.Attacks.Keys)}): his brain attacks as its own");
            return null;
        }
        if (a.Cooldown is { } cd && l.LastStart != long.MinValue && now - l.LastStart < cd * 1000) return null;
        if (Game.Distance(e, snapshot.Target) is not { } d || !double.IsFinite(d) || d > a.Range || d < (a.MinRange ?? 0)) return null;
        if (a.Chance is { } chance && Game.Roll() >= chance) return null;
        return VillagerAttackChoice.Sequence(a.Sequence);
    }

    /// <summary>Tests: no minds, no chooser, no tick.</summary>
    internal static void ResetForTests()
    {
        List<IDisposable> choosers;
        IDisposable? tick;
        lock (Gate)
        {
            Minds.Clear();
            Retired.Clear();
            Leaving.Clear();
            Watched.Clear();
            choosers = [.. Choosers.Values];
            Choosers.Clear();
            (tick, _tick) = (_tick, null);
        }
        foreach (var c in choosers) c.Dispose();
        tick?.Dispose();
    }
}

/// <summary>The game behind <see cref="VillagerMinds"/>.</summary>
internal sealed partial class GameVillagerMinds : IVillagerMindGame
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public bool ServerNow => NpcServerSide.Now && Backend.Current.OnServerWorldThread && Lifecycle.IsServerRunning;
    public long Session => Lifecycle.ServerSession;
    public ulong Incarnation(EntityId e) => Capabilities.Is("world.entity_incarnation")
        ? Villagers.Walks.IncarnationOf(e) : AiNative.Lifetime(e);
    public bool WorldGone => NpcServerSide.IsClient() && !NpcServerSide.ServerRunning();
    public long NowMs => Clock.ElapsedMilliseconds;

    public bool Alive(VillagerMind m) =>
        m.Owners.All(c => c.Alive && !c.Unloading) &&
        (m.Definition != null || Mods.IsLoaded(m.Mod) && (m.Instance == null || ReferenceEquals(Mods.Get(m.Mod)?.Info, m.Instance)));

    public EntityId Find(Guid clone) => Villagers.Find(clone)?.Entity ?? default;
    public Villager? Of(EntityId e) => Villagers.Of(e);
    public bool Exists(EntityId e) => World.Exists(e);
    public bool HasBody(EntityId e) => Villagers.Of(e) is { } v && VillagerCombat.Fights.CanFight(v);
    public VillagerWalks.Fight? Fight(EntityId e)
    {
        var view = VillagerCombat.Fights.WalkView(e);
        if (view is not { Ready: true } f) return view;
        return f with { Ready = f.Owner is not ({ Alive: false } or { Unloading: true }) &&
            Villagers.Holds.SkipsWorker(e) && !Villagers.Walks.IsWalking(e) &&
            Villagers.Holds.GenerationOf(e) == null && Villagers.Follows.GenerationOf(e) == null };
    }

    private static CreatureRef Of(VillagerMind m, EntityId e) => Creatures.Of(e).As(m.Info.Owner);

    public bool? Shows(VillagerMind m, EntityId e, VillagerMotion x)
    {
        if (VillagerMoves.Graph() != PlayerAnimGraphState.Merged) return null;
        try
        {
            var id = x.Field == null ? x.Sequence : Guid.TryParse(Of(m, e).Ai.Get(x.Field), out var now) ? now : Guid.Empty;
            if (id == Guid.Empty) return null;
            var states = x.State ? [id] : NpcReactions.States(id);
            return states is { Count: > 0 } ? states.Any(s => VillagerMoves.Enters(PlayerAnimStates.IdOf(s))) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            return null;
        }
    }

    public void Apply(VillagerMind m, EntityId e, IReadOnlyDictionary<string, string> values, bool features)
    {
        var c = Of(m, e);
        foreach (var (path, value) in values)
            try { c.Ai.Set(path, value); }
            catch (ArgumentException x)
            {
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: ai: {path} = {value} is not a field of his enemy brain, or not a value it takes ({x.Message}): it stays as his body has it");
            }
        if (!features) return;
        if (m.Disable != EnemyFeatures.None) c.Features.Disable(m.Disable);
        if (m.Enable != EnemyFeatures.None) c.Features.Enable(m.Enable);
    }

    public bool Flees(EntityId e)
    {
        try { return Creatures.Of(e).Inspect() is { State: EnemyState.Flee or EnemyState.WaitAfterFlee }; }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException or KeyNotFoundException or KilnUnavailableException) { return false; }
    }

    public void SetLeash(VillagerMind m, EntityId e, double? metres) => VillagerCombat.Fights.OwnLeash(e, m, metres);

    public void SetFaction(VillagerMind m, EntityId e, Faction? faction)
    {
        var c = Of(m, e);
        if (faction is { } f) c.Faction = f;
        else c.ResetField(CreaturesNative.Faction, 0);
    }

    public void PreferTarget(VillagerMind m, EntityId e, EntityId target, double seconds) => Of(m, e).PreferTarget(target, seconds);
    public void ReleaseTarget(VillagerMind m, EntityId e) => Of(m, e).ReleaseTarget();
    public void Clear(VillagerMind m, EntityId e)
    {
        Of(m, e).Reset();
        if (m.Civilian) Villagers.RangesChanged(e);  // Kiln's own leash layer (Follow, Stay, HoldAt, a brain) is on top again if he needs it
    }
    public void AddOwn(VillagerMind m, EntityId e, Func<bool> current) => VillagerArsenals.Bind(e, m.Own!, current);
    public void DropOwn(VillagerMind m, EntityId e, bool sameWorld) => VillagerArsenals.Unbind(e, m.Own!, sameWorld);
    public void StartBrain(VillagerMind m, EntityId e, Func<bool> current, Func<bool> sameBody) => NpcRuntime.Spawned(m.Info, e, current, sameBody);
    public void StopBrain(VillagerMind m, EntityId e) => NpcRuntime.Stop(m.Info, e);

    public bool Track(VillagerMind m, EntityId e, Func<bool> current) =>
        m.Ai == null || AiRuntime.TrackVillager(m.Info, m.Ai, m.FilterContext, e, current);

    public void Untrack(VillagerMind m, EntityId e, bool sameWorld) => AiRuntime.DetachVillager(m.Info, e, sameWorld);

    public T As<T>(ModContext? owner, Func<T> code)
    {
        using var admission = ModAttribution.Admit(owner);
        if (admission.Refused) return default!;
        var previous = ModAttribution.Capture();
        previous.SwitchTo(owner);
        try { return code(); }
        finally { previous.Restore(); }
    }

    public double? Distance(EntityId a, EntityId b) =>
        World.TryGetPosition(a, out var pa) && World.TryGetPosition(b, out var pb) ? pa.DistanceTo(pb) : null;

    public double Roll() => Random.Shared.NextDouble();
    public IReadOnlyList<string>? OrderHolds(EntityId e) => VillagerCombat.Fights.OrderHolds(e);

    public IDisposable Choose(ModContext? mod, VillagerAttackChooser chooser, Action<VillagerAttackResult> result) =>
        VillagerAttackChoices.Add(chooser, mod, result);
    public void Log(LogLevel level, string text) => BlocksBridge.Log(level, text);
}
