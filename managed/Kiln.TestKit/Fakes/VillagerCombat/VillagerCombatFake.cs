// SPDX-License-Identifier: MIT
// The kit's fake of villager combat's game side (since 0.2.0-dev.31.33): Kiln.Creatures' own rules (VillagerFights) run on
// it, so a mod's VillagerCombat calls (Fight, Order, Stand, the events) run offline. Not a native table: villager combat's
// game side is three services (kiln.routines' worker skip, kiln.creatures' brain gate and enemy brain layers, kiln.combat's
// villager guard and downing driver), faked here in one, over the seam the rules already have (IVillagerCombatGame).
namespace Kiln.TestKit;

/// <summary>Plugs the fake into the kit (<see cref="IKitFake"/>): installs it as VillagerCombat's game at a harness's
/// start and puts the real one back at its end.</summary>
internal sealed class VillagerCombatFake : IKitFake
{
    private static VillagerFights? _real;

    public string Service => "kiln.villagers.combat";

    public void Register() { }

    public void Start(KilnHarness harness)
    {
        var state = StateOf(harness);
        state.Start(harness);
        _real ??= VillagerCombat.Fights;
        VillagerCombat.Fights = state.Fights = new VillagerFights(state);
    }

    public void BeforeStep(KilnHarness harness, ulong step) => StateOf(harness).Step();

    public void End(KilnHarness harness)
    {
        if (_real != null) VillagerCombat.Fights = _real;
    }

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new CoverageRow("Villager combat", CoverageKind.RecordingFake,
        ["villagers.combat"],
        "Kiln.Creatures' VillagerCombat (Fight, Order, Stand, ClearTarget, Get, Fighting, CanFight, Available) and its four events on the " +
        "kit's game side: the villagers, players and hostiles the test adds (KilnHarness.VillagerCombat), each villager's two " +
        "brains (worker skipped, enemy brain on) and guard mode as Kiln sets them, downings the test plays (Down) with the " +
        "policy's time on the harness's virtual clock, a Watch's alarm from the hostiles near its post, the build's refusal of a " +
        "style without moves that land (greatsword, hammer). Offline: the game's brains themselves (nothing walks or fights), " +
        "hits, the moves played"));

    public static VillagerCombatState StateOf(KilnHarness harness) => KitFakes.State<VillagerCombatState>(harness);
}

/// <summary>The fake game of one harness (tick thread).</summary>
internal sealed class VillagerCombatState : IVillagerCombatGame
{
    internal sealed class V
    {
        public required Villager Villager;
        public bool Body;
        public VillagerState State = VillagerState.Idle;
        public WorldPosition At;
        public int Health, MaxHealth, Level = 1;
        public bool WorkerSkipped, BrainOn, Targetable;
        public VillagerCombatMode Guard;
        public VillagerDownedPose Pose;
        public VillagerDownedPolicy Policy = VillagerDownedPolicy.Default;
        public long DownedAtMs = -1;  // the driver's downing (-1: none)
        public EntityId Target;
        public bool Held;  // his Attack order holds the target (a preference: a forget leaves the pick)
        public Guid Arsenal;
        public readonly HashSet<EntityId> Ignored = [];  // enemies beyond his Hold's leash
    }

    private KilnHarness? _harness;
    private long _session;
    internal VillagerFights? Fights;
    internal readonly Dictionary<EntityId, V> Villagers = [];
    internal readonly Dictionary<EntityId, (WorldPosition At, int Level)> Players = [];
    internal readonly Dictionary<EntityId, WorldPosition> Foes = [];
    internal readonly HashSet<EntityId> Dead = [];
    internal readonly List<string> Calls = [];
    internal string? Off;
    private uint _next = 60000;

    public void Start(KilnHarness harness)
    {
        _harness = harness;
        _session++;
        Villagers.Clear();
        Players.Clear();
        Foes.Clear();
        Dead.Clear();
        Calls.Clear();
        Off = null;
    }

    internal EntityId NewEntity() => new(_next++);

    // the driver's downings: up after the policy's time (VillagerDowning's rule)
    public void Step()
    {
        foreach (var v in Villagers.Values.ToList())
        {
            if (v.DownedAtMs < 0 || v.Policy.Then == VillagerDownedOutcome.StayDown || NowMs - v.DownedAtMs < (long)v.Policy.Duration.TotalMilliseconds)
                continue;
            v.DownedAtMs = -1;
            v.Health = Math.Max(v.Health, Math.Max(1, (int)Math.Round(v.MaxHealth * v.Policy.RecoverHealth, MidpointRounding.AwayFromZero)));
            v.Guard = v.Policy.Then == VillagerDownedOutcome.Recover ? VillagerCombatMode.Fighting : VillagerCombatMode.Civilian;
            Fights?.OnUp(v.Villager.Entity, v.Policy.Then);
        }
        Fights?.Pump();
    }

    /// <summary>The guard's downing: a lethal hit on a fighting, targetable villager.</summary>
    internal void Down(V v, EntityId attacker)
    {
        v.Health = 1;
        v.Guard = VillagerCombatMode.Downed;
        v.DownedAtMs = NowMs;
        Fights?.OnDowned(v.Villager.Entity, attacker);
    }

    private V? Of(EntityId e) => Villagers.GetValueOrDefault(e);

    public long NowMs => _harness?.VirtualMs ?? 0;
    public long Session => _session;
    public string? Unavailable() => Off;
    public bool HasBody(EntityId v) => Of(v)?.Body == true;
    public VillagerState StateOf(EntityId v) => Of(v)?.State ?? VillagerState.Invalid;

    public bool TryGetPosition(EntityId e, out WorldPosition p)
    {
        if (Of(e) is { } v)
        {
            p = v.At;
            return true;
        }
        if (Players.TryGetValue(e, out var pl))
        {
            p = pl.At;
            return true;
        }
        if (Foes.TryGetValue(e, out p)) return true;
        p = default;
        return false;
    }

    public bool IsPlayerHere(EntityId p) => Players.ContainsKey(p);
    public int? PlayerLevel(EntityId p) => Players.TryGetValue(p, out var pl) ? pl.Level : null;
    public bool Alive(EntityId e) => (Foes.ContainsKey(e) || Villagers.ContainsKey(e) || Players.ContainsKey(e)) && !Dead.Contains(e);
    public IReadOnlyList<(EntityId Entity, WorldPosition At)> Hostiles() =>
        Foes.Where(f => !Dead.Contains(f.Key)).Select(f => (f.Key, f.Value)).ToList();

    public void EndKilnCommands(Villager v) => Calls.Add($"{v.Entity}: end Follow, Stay, HoldAt");

    public void GoTo(Villager v, WorldPosition at)
    {
        Calls.Add($"{v.Entity}: goto {at}");
        if (Of(v.Entity) is { } x && x.State != VillagerState.Start) x.State = VillagerState.Roam;  // the game's GoTo gets him up
    }

    public bool Worker(Villager v, bool run)
    {
        Calls.Add($"{v.Entity}: worker {(run ? "on" : "skipped")}");
        if (Of(v.Entity) is { } x) x.WorkerSkipped = !run;
        return true;
    }

    public bool Brain(EntityId v, bool on)
    {
        Calls.Add($"{v}: brain {(on ? "on" : "off")}");
        if (Of(v) is not { } x) return !on;
        x.BrainOn = on;
        return true;
    }

    public bool Guard(EntityId v, VillagerCombatMode mode, bool targetable)
    {
        if (Of(v) is not { } x) return false;
        x.Guard = mode;
        x.Targetable = targetable && mode == VillagerCombatMode.Fighting;
        return true;
    }

    public void Downing(EntityId v, VillagerDownedPolicy policy, bool targetable)
    {
        if (Of(v) is { } x) x.Policy = policy;
    }

    public bool ReleaseDowning(EntityId v)
    {
        if (Of(v) is not { DownedAtMs: >= 0 } x) return false;
        x.DownedAtMs = -1;
        Fights?.OnUp(v, VillagerDownedOutcome.StayDown);
        return true;
    }

    public void ForgetDowning(EntityId v)
    {
        if (Of(v) is { } x)
        {
            x.DownedAtMs = -1;
            x.Policy = VillagerDownedPolicy.Default;
        }
    }

    // The build's own rule without a game: a style without moves that land on a villager (greatsword and hammer in this
    // build) is refused with VillagerMoves' words; the others play (the villager graph's merge is assumed, as in a start with
    // bodies) with their arsenal's fixed id.
    public string? Moves(EntityId villager, VillagerFightStyle style, out Guid arsenal)
    {
        var s = VillagerMoves.At((int)style);
        arsenal = s is { Landing.Count: > 0 } ? s.Arsenal : Guid.Empty;
        return s is null ? $"{style} is not a fight style" : s.Landing.Count == 0 ? VillagerMoves.WhyNot(s.Key) : null;
    }

    public void Values(EntityId v, int level, double healthFactor, double damageFactor, VillagerFightStyle style, Guid arsenal)
    {
        Calls.Add($"{v}: level {level}, health x{healthFactor}, damage x{damageFactor}, {style}");
        if (Of(v) is { } x)
        {
            x.Level = level;
            x.Arsenal = arsenal;
        }
    }

    public void Combat(EntityId v, bool on) { }
    public void Escort(EntityId v, EntityId player, double distance, double catchUp) => Calls.Add($"{v}: escort {player}");
    public void Post(EntityId v, WorldPosition post, double radius, double leash) => Calls.Add($"{v}: post {post}");
    public void ReturnToPost(EntityId v, WorldPosition post) => Calls.Add($"{v}: return to post {post}");
    public string? Walker(EntityId v) => null;

    public bool Ignore(EntityId v, EntityId enemy, bool on)
    {
        if (Of(v) is not { } x) return false;
        if (on ? x.Ignored.Add(enemy) : x.Ignored.Remove(enemy)) Calls.Add($"{v}: {(on ? "ignores" : "sees again")} {enemy}");
        return true;
    }

    public void IgnoreNone(EntityId v) => Of(v)?.Ignored.Clear();

    public void Leave(EntityId v, EntityId target) => Forget(v, target);

    public void Attack(EntityId v, EntityId target)
    {
        if (Of(v) is { } x) (x.Target, x.Held) = (target, true);
    }

    public void StopOrders(EntityId v)
    {
        if (Of(v) is { } x) (x.Target, x.Held) = (EntityId.None, false);
    }

    public void DownedPose(EntityId v, VillagerDownedPose pose)
    {
        Calls.Add($"{v}: downed pose {pose}");
        if (Of(v) is { } x) x.Pose = pose;
    }

    public void Clear(EntityId v)
    {
        if (Of(v) is { } x)
        {
            x.Level = 1;
            x.Arsenal = Guid.Empty;
        }
    }

    public (int Current, int Max)? Health(EntityId v) => Of(v) is { } x ? (x.Health, x.MaxHealth) : null;

    public void SetHealth(EntityId v, int value)
    {
        if (Of(v) is { } x) x.Health = Math.Clamp(value, 1, x.MaxHealth);
    }

    public EntityId Target(EntityId v) => Of(v)?.Target ?? EntityId.None;
    public bool Listening(Type eventType) => Events.HasSubscribers(eventType);

    public void Forget(EntityId v, EntityId target)
    {
        Calls.Add($"{v}: forget {target}");
        if (Of(v) is not { } x) throw new KeyNotFoundException($"entity {v}: no such entity (or name)");
        if (x.Target == target && !x.Held) x.Target = EntityId.None;  // his threat memory and his pick go; a held pick stays (the game: the coming step)
    }
    public int Level(EntityId v) => Of(v)?.Level ?? 0;
    public bool TryWhenRetired(ModContext mod, Action retired) => mod.TryOnRetiring(retired);

    public void Post(KilnEvent e)
    {
        if (Events.HasSubscribers(e.GetType())) Events.Post(e);
    }

    public void Warn(string text) => Calls.Add("warn: " + text);
    public void Note(string text) => Calls.Add("note: " + text);
}
