// SPDX-License-Identifier: MIT
// A villager's fighting mind at run time (NpcBlock.AI and NpcBlock.Behaviour, lowered in NpcCompiler.Villager.cs). The server world's tick
// thread only (a dedicated server's, or the world a client hosts). For each NPC block with one, the villager of its clone template:
//   at once                  his mind's AI values and feature switches go on once per villager, as layers of the NPC's own owner
//                            ("blocks:<mod>:npc:<key>"). The values of the fields a fight order also writes (VillagerMind.OrderPaths: guard
//                            distances, post radius, aggro, health scale) wait while he has an order, so the order's sit on top (the later
//                            layer is) while it lasts; its stand-down drops only its own, and his show again
//   while he fights          his faction (when the block has one), the target picker every PickEvery seconds, and a brain of the block that
//                            drives him (NpcRuntime, under kiln.creature_control's lease) until he is no longer fighting (downed, stood down)
//   each attack his brain starts   the attack picker, through VillagerAttackChoices (one chooser of Kiln's while any mind has a picker)
// The mod unloads or reloads, the NPC is defined again without one, or he is gone: his layers go, the brain stops, the chooser goes with the
// last picker. His villager worker, routine, talk, vendor, roster, place and save are never touched here.
using System.Diagnostics;

namespace Kiln;

/// <summary>An attack a villager's mind can name: a game sequence, and when it may be chosen.</summary>
internal sealed record VillagerMindAttack(Guid Sequence, double Range, double? MinRange, double? Cooldown, double? Chance);

/// <summary>A villager's fighting mind as NpcCompiler lowered it.</summary>
internal sealed class VillagerMind
{
    public required string Mod;
    public required string Name;
    public required string Key;
    /// <summary>His clone template: the world has at most one villager of it.</summary>
    public required Guid Clone;
    /// <summary>What his brain and his layers run with (the NPC's own owner, context, sight, faction, perception, attack sequences).</summary>
    public required NpcCreature Info;
    /// <summary>The same for his npcai row and sense filter (AiRuntime), under the mod's owner as a creature block's are, so a sense filter
    /// from code runs as the mod.</summary>
    public required NpcCreature AiInfo;
    public AIBlock? Ai;
    /// <summary>His enemy brain's values by path (<c>Enemy01BehaviorState</c> unless a path names another component).</summary>
    public required IReadOnlyDictionary<string, string> Values;
    public EnemyFeatures Enable, Disable;
    public Faction? Faction;
    public Func<NpcView, EntityId>? PickTarget;
    public Func<NpcView, string?>? PickAttack;
    public double PickEvery = 0.25;
    public IReadOnlyDictionary<string, VillagerMindAttack> Attacks = new Dictionary<string, VillagerMindAttack>();
    /// <summary>The mod instance that defined it: when another is loaded (or none), the mind goes.</summary>
    public ModInfo? Instance;

    /// <summary>The fields of his enemy brain a fight order writes under its own owner (GameVillagerCombat: GuardTarget, GuardStart,
    /// HomeRadius, Aggro, HealthScale): his values for these go on only while he has no order, so the order's stay on top.</summary>
    internal static readonly string[] OrderPaths =
    [
        "guardSetup.targetDistance", "guardSetup.startDistance", "homeZoneSetup.radius", "combatCommitmentSetup.gain.inRange.range",
        "EnemyScaling.enemyLevelScaling.healthScaleFactor",
    ];

    internal static bool IsOrderPath(string path) =>
        Array.IndexOf(OrderPaths, path.StartsWith("Enemy01BehaviorState.", StringComparison.Ordinal) ? path["Enemy01BehaviorState.".Length..] : path) >= 0;

    /// <summary>His values that go on at once.</summary>
    internal IReadOnlyDictionary<string, string> Free => Values.Where(x => !IsOrderPath(x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
    /// <summary>His values for the fields a fight order writes: on while he has no order.</summary>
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
    bool Alive(VillagerMind m);
    /// <summary>The villager of a clone template now; None when the world has none.</summary>
    EntityId Find(Guid clone);
    bool Exists(EntityId e);
    /// <summary>His combat body is in this start (villagers.combat.body): his enemy brain is there to tune.</summary>
    bool HasBody(EntityId e);
    /// <summary>His fight order now; null when no mod ordered him.</summary>
    VillagerCombatSnapshot? Fight(EntityId e);
    /// <summary>These values on his enemy brain, and with <paramref name="features"/> his mind's feature switches.</summary>
    void Apply(VillagerMind m, EntityId e, IReadOnlyDictionary<string, string> values, bool features);
    void SetFaction(VillagerMind m, EntityId e, Faction? faction);
    void PreferTarget(VillagerMind m, EntityId e, EntityId target, double seconds);
    void ReleaseTarget(VillagerMind m, EntityId e);
    /// <summary>Everything the mind's owner holds on him.</summary>
    void Clear(VillagerMind m, EntityId e);
    void StartBrain(VillagerMind m, EntityId e);
    void StopBrain(VillagerMind m, EntityId e);
    /// <summary>His npcai row and sense filter (AiRuntime), for this incarnation.</summary>
    void Track(VillagerMind m, EntityId e);
    /// <summary>Runs the mod's code (a picker) as the mod that defined the mind.</summary>
    T As<T>(VillagerMind m, Func<T> code);
    double? Distance(EntityId a, EntityId b);
    double Roll();
    IDisposable Choose(VillagerAttackChooser chooser);
    void Log(LogLevel level, string text);
}

internal static class VillagerMinds
{
    // kiln-game-value: not a game value: how often (in steps) the world is searched for a mind's villager, and his fight order read
    internal const ulong FindEvery = 24, FightEvery = 6;

    internal static IVillagerMindGame Game = new GameVillagerMinds();

    private sealed class Live
    {
        public required VillagerMind Mind;
        public EntityId Villager;
        public bool Applied, HeldOn, Fighting, Driven;
        public long NextPick, PickedUntil, LastAsk = long.MinValue;
        public string? Picked;
        public readonly HashSet<string> Warned = new(StringComparer.Ordinal);
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<(string Mod, string Key), Live> Minds = new();
    private static readonly List<Live> Retired = [];
    private static readonly HashSet<ModContext> Watched = [];
    private static IDisposable? _tick, _chooser;

    /// <summary>How many minds are registered now (tests).</summary>
    internal static int Count
    {
        get { lock (Gate) return Minds.Count; }
    }

    /// <summary>The NPC block <paramref name="key"/> of <paramref name="mod"/> was defined: its mind from now on (null: none). Any thread; the
    /// world is touched on the next server tick.</summary>
    internal static void Register(string mod, string key, VillagerMind? mind)
    {
        Live? old;
        lock (Gate)
        {
            if (Minds.Remove((mod, key), out old)) Retired.Add(old);
            if (mind != null) Minds[(mod, key)] = new Live { Mind = mind };
        }
        if (old == null && mind == null) return;
        // npcai: his relations and sense filter (none: an earlier definition's go from its registry)
        if (mind?.Ai is { } ai) AiRuntime.Attach(mind.AiInfo, ai);
        else if (old?.Mind.Ai != null) AiRuntime.Attach(old.Mind.AiInfo, new AIBlock());
        if (mind?.Info.Context is { } context)
            lock (Gate)
                if (Watched.Add(context))
                    context.Retiring += () => Retire(context);
        Chooser();
        lock (Gate) _tick ??= BlocksBridge.AddTick("kiln villager minds", OnTick);
    }

    /// <summary>A mod instance unloads: its minds go at the next server tick.</summary>
    private static void Retire(ModContext context)
    {
        lock (Gate)
        {
            Watched.Remove(context);
            foreach (var k in Minds.Where(x => ReferenceEquals(x.Value.Mind.Info.Context, context)).Select(x => x.Key).ToList())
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
        var now = Game.NowMs;
        foreach (var l in minds) Guard(l, "run", () => Step(l, step, now));
    }

    private static void Step(Live l, ulong step, long now)
    {
        var m = l.Mind;
        if (l.Villager.IsNone || step % FindEvery == 0)
        {
            var e = Game.Find(m.Clone);
            if (e != l.Villager)
            {
                // a new incarnation (summoned, loaded, respawned): the old one's state goes with it
                if (!l.Villager.IsNone) Undo(l);
                l.Villager = e;
                if (!e.IsNone)
                {
                    Game.Track(m, e);
                    if (!Game.HasBody(e)) Warn(l, "body", LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: {e} has no combat body in this start (villagers.combat.body): his ai and behaviour wait for one");
                }
            }
        }
        if (l.Villager.IsNone) return;
        var v = l.Villager;
        if (!Game.Exists(v))
        {
            Reset(l);
            return;
        }
        if (step % FightEvery != 0 && !l.Fighting && l.Applied) return;
        if (!Game.HasBody(v)) return;
        var fight = Game.Fight(v);
        // his values go on at once; those of the fields an order writes wait while he has one, so its stay on top (a later layer is)
        if (!l.Applied)
        {
            var free = m.Free;
            if (free.Count > 0 || m.Enable != EnemyFeatures.None || m.Disable != EnemyFeatures.None) Game.Apply(m, v, free, features: true);
            l.Applied = true;
        }
        if (!l.HeldOn && fight == null)
        {
            var held = m.Held;
            if (held.Count > 0) Game.Apply(m, v, held, features: false);
            l.HeldOn = true;
        }
        var fighting = fight?.Mode == VillagerCombatMode.Fighting;
        if (fighting && !l.Fighting)
        {
            l.Fighting = true;
            l.NextPick = now;
            if (m.Faction is { } f) Game.SetFaction(m, v, f);
            if (m.Info.Brain != null)
            {
                Game.StartBrain(m, v);
                l.Driven = true;
            }
        }
        else if (!fighting && l.Fighting) EndFight(l, v);
        if (l.Fighting && m.PickTarget is { } pick && now >= l.NextPick)
        {
            l.NextPick = now + (long)(m.PickEvery * 1000);
            var target = Picked(l, "pickTarget", () => pick(new NpcView(v)));
            if (!target.IsNone) Game.PreferTarget(m, v, target, m.PickEvery * 3);
        }
    }

    private static void EndFight(Live l, EntityId v)
    {
        var m = l.Mind;
        l.Fighting = false;
        l.Picked = null;
        l.PickedUntil = 0;
        if (l.Driven)
        {
            l.Driven = false;
            Game.StopBrain(m, v);
        }
        if (m.Faction != null) Game.SetFaction(m, v, null);
        if (m.PickTarget != null) Game.ReleaseTarget(m, v);
    }

    /// <summary>The mind lets go of its villager: its brain, its layers, its target.</summary>
    private static void Undo(Live l)
    {
        var v = l.Villager;
        if (!v.IsNone && Game.Exists(v))
        {
            if (l.Driven) Game.StopBrain(l.Mind, v);
            Game.Clear(l.Mind, v);
        }
        else if (!v.IsNone && l.Driven) Game.StopBrain(l.Mind, v);   // gone: NpcRuntime lets go of a body that is gone by itself; this only says so
        Reset(l);
    }

    private static void Reset(Live l)
    {
        l.Villager = default;
        l.Applied = l.HeldOn = l.Fighting = l.Driven = false;
        l.Picked = null;
        l.PickedUntil = 0;
        l.LastAsk = long.MinValue;
    }

    /// <summary>A game client's hosted world stopped: what the minds held went with it, so nothing is touched.</summary>
    private static void Forget()
    {
        lock (Gate)
        {
            Retired.Clear();
            foreach (var l in Minds.Values) Reset(l);
        }
    }

    private static T Picked<T>(Live l, string what, Func<T> code)
    {
        try { return Game.As(l.Mind, code); }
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
            Warn(l, what + x.GetType().Name, LogLevel.Error, $"blocks: {l.Mind.Mod}: npc {l.Mind.Name}: his fighting mind could not {what} on {l.Villager}: {x.Message}");
        }
    }

    private static void Warn(Live l, string key, LogLevel level, string text)
    {
        if (l.Warned.Add(key)) Game.Log(level, text);
    }

    // ---- the attack picker ----

    private static void Chooser()
    {
        bool want;
        lock (Gate) want = Minds.Values.Any(l => l.Mind.PickAttack != null);
        IDisposable? drop = null;
        lock (Gate)
        {
            if (want && _chooser == null) _chooser = Game.Choose(Choose);
            else if (!want && _chooser != null) (drop, _chooser) = (_chooser, null);
        }
        drop?.Dispose();
    }

    /// <summary>Kiln's chooser: for a villager whose mind has an attack picker, the attack it names (a game sequence) when it may be chosen
    /// now (its range to his target, the cooldown since his last attack, its chance); null (his brain's own) for everyone else and otherwise.</summary>
    internal static VillagerAttackChoice? Choose(VillagerAttackAsk ask)
    {
        var e = ask.Fight.Villager.Entity;
        Live? l;
        lock (Gate) l = Minds.Values.FirstOrDefault(x => x.Villager == e && x.Mind.PickAttack != null);
        if (l == null) return null;
        var m = l.Mind;
        var now = Game.NowMs;
        var last = l.LastAsk;
        l.LastAsk = now;
        if (now >= l.PickedUntil)
        {
            l.Picked = Picked(l, "pickAttack", () => m.PickAttack!(new NpcView(e)));
            l.PickedUntil = now + (long)(m.PickEvery * 1000);
        }
        if (l.Picked is not { } name) return null;
        if (!m.Attacks.TryGetValue(name, out var a))
        {
            Warn(l, "unknown:" + name, LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: pickAttack named \"{name}\", which is not one of its attacks ({string.Join(", ", m.Attacks.Keys)}): his brain attacks as its own");
            return null;
        }
        if (a.Cooldown is { } cd && last != long.MinValue && now - last < cd * 1000) return null;
        if (!ask.Fight.Target.IsNone && Game.Distance(e, ask.Fight.Target) is { } d && (d > a.Range || d < (a.MinRange ?? 0))) return null;
        if (a.Chance is { } chance && Game.Roll() >= chance) return null;
        return VillagerAttackChoice.Sequence(a.Sequence);
    }

    /// <summary>Tests: no minds, no chooser, no tick.</summary>
    internal static void ResetForTests()
    {
        IDisposable? chooser, tick;
        lock (Gate)
        {
            Minds.Clear();
            Retired.Clear();
            Watched.Clear();
            (chooser, _chooser, tick, _tick) = (_chooser, null, _tick, null);
        }
        chooser?.Dispose();
        tick?.Dispose();
    }
}

/// <summary>The game behind <see cref="VillagerMinds"/>.</summary>
internal sealed class GameVillagerMinds : IVillagerMindGame
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public bool ServerNow => NpcServerSide.Now;
    public bool WorldGone => NpcServerSide.IsClient() && !NpcServerSide.ServerRunning();
    public long NowMs => Clock.ElapsedMilliseconds;

    public bool Alive(VillagerMind m) =>
        m.Info.Context is { } c ? c.Alive : Mods.IsLoaded(m.Mod) && (m.Instance == null || ReferenceEquals(Mods.Get(m.Mod)?.Info, m.Instance));

    public EntityId Find(Guid clone) => Villagers.Find(clone)?.Entity ?? default;
    public bool Exists(EntityId e) => World.Exists(e);
    public bool HasBody(EntityId e) => Villagers.Of(e) is { } v && VillagerCombat.Fights.CanFight(v);
    public VillagerCombatSnapshot? Fight(EntityId e) => VillagerCombat.Fights.Get(e);

    private static CreatureRef Of(VillagerMind m, EntityId e) => Creatures.Of(e).As(m.Info.Owner);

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

    public void SetFaction(VillagerMind m, EntityId e, Faction? faction)
    {
        var c = Of(m, e);
        if (faction is { } f) c.Faction = f;
        else c.ResetField(CreaturesNative.Faction, 0);
    }

    public void PreferTarget(VillagerMind m, EntityId e, EntityId target, double seconds) => Of(m, e).PreferTarget(target, seconds);
    public void ReleaseTarget(VillagerMind m, EntityId e) => Of(m, e).ReleaseTarget();
    public void Clear(VillagerMind m, EntityId e) => Of(m, e).Reset();
    public void StartBrain(VillagerMind m, EntityId e) => NpcRuntime.Spawned(m.Info, e);

    public void StopBrain(VillagerMind m, EntityId e)
    {
        NpcRuntime.Stop(e);
        // a brain without a movement lease switched the game's AI off under his owner (NpcRuntime.Spawned): it comes back on with the fight's end
        if (World.Exists(e)) Of(m, e).AiEnabled = true;
    }

    public void Track(VillagerMind m, EntityId e) => AiRuntime.Spawned(m.AiInfo, e);

    public T As<T>(VillagerMind m, Func<T> code)
    {
        using var admission = ModAttribution.Admit(m.Info.Context);
        if (admission.Refused) return default!;
        var previous = ModAttribution.Capture();
        previous.SwitchTo(m.Info.Context);
        try { return code(); }
        finally { previous.Restore(); }
    }

    public double? Distance(EntityId a, EntityId b) =>
        World.TryGetPosition(a, out var pa) && World.TryGetPosition(b, out var pb) ? pa.DistanceTo(pb) : null;

    public double Roll() => Random.Shared.NextDouble();
    public IDisposable Choose(VillagerAttackChooser chooser) => VillagerAttackChoices.Add(chooser, null);
    public void Log(LogLevel level, string text) => BlocksBridge.Log(level, text);
}
