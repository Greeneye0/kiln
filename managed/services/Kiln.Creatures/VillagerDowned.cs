// SPDX-License-Identifier: MIT
// Downed villagers (since 0.2.0-dev.31.33; docs/kiln/services/villager-bodies.md "Never deleted"): kiln.combat's villager guard
// turns a lethal hit on a villager with a combat body into a downing at 1 health (the game would delete him at his death). What
// happens next is the owning mod's choice, VillagerDownedPolicy: Kiln's default is down for 20 seconds at 1 health, then up at a
// quarter of his health as a civilian, his routine walking him home. This file holds the policy and the driver that carries it out
// (VillagerDowning, pumped by Kiln.Creatures' tick); VillagerCombat gives it each fighter's policy and is told when a downing
// starts and ends.
namespace Kiln;

/// <summary>What a villager does once he is up again after going down.</summary>
public enum VillagerDownedOutcome
{
    /// <summary>He goes home: back to a civilian (no hit lands on him, no one targets him), his routine resumes and walks him
    /// home. Kiln's default.</summary>
    GoHome,
    /// <summary>He gets up and fights on: his order goes on (an escort follows again, a post is held again).</summary>
    Recover,
    /// <summary>He stays down at 1 health until his mod stands him up (<c>VillagerCombat.Stand</c>) or orders him again.</summary>
    StayDown,
}

/// <summary>What a villager with a combat body does when a lethal hit downs him. Kiln never lets him die: the game would delete him.
/// While down he keeps 1 health, no hit lands on him and no one targets him. <see cref="Default"/>: 20 seconds down, then up at a
/// quarter of his health, going home.</summary>
public sealed record VillagerDownedPolicy
{
    /// <summary>Kiln's default: down for 20 seconds, up at 25 % health, home.</summary>
    public static VillagerDownedPolicy Default { get; } = new();

    /// <summary>How long he stays down before he gets up (greater than zero; tested 1 second to 1 hour). Not used by
    /// <see cref="VillagerDownedOutcome.StayDown"/>.</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>His health when he gets up, as a share of his maximum (greater than 0; tested up to 1; 1 health at the least,
    /// and the game caps recovery at maximum health).</summary>
    public double RecoverHealth { get; init; } = 0.25; // kiln-game-value: not a game value: Kiln's default villager recovery share

    /// <summary>What he does once he is up.</summary>
    public VillagerDownedOutcome Then { get; init; } = VillagerDownedOutcome.GoHome;

    /// <summary>Why this policy cannot be carried out; null when it can.</summary>
    internal string? Problem()
    {
        if (Duration <= TimeSpan.Zero) return $"Duration {Duration} must be greater than zero";
        if (!double.IsFinite(RecoverHealth) || RecoverHealth <= 0) return $"RecoverHealth {RecoverHealth} must be finite and greater than zero";
        if (!Enum.IsDefined(Then)) return $"Then {(int)Then} is not an outcome";
        return null;
    }

    internal void WarnSoftLimits(ModContext? mod = null, object? scope = null, Action<string>? sink = null)
    {
        if (Duration < TimeSpan.FromSeconds(1) || Duration > TimeSpan.FromHours(1))
            SoftLimits.WarnOnce("VillagerDownedPolicy.Duration",
                () => $"VillagerDownedPolicy: Duration {Duration} is outside the tested 1 s..1 h range; very short durations may skip the collapse pose and very long ones keep the villager downed until it expires",
                mod, scope, sink);
        if (RecoverHealth > 1)
            SoftLimits.WarnOnce("VillagerDownedPolicy.RecoverHealth",
                () => $"VillagerDownedPolicy: RecoverHealth {RecoverHealth:G} exceeds 1 (tested (0, 1]); the game caps health at maximum health, so recovery is clamped to maximum health",
                mod, scope, sink);
    }

    internal static int RecoverTarget(int maxHealth, double recoverHealth)
    {
        var scaled = Math.Round(maxHealth * recoverHealth, MidpointRounding.AwayFromZero);
        if (!double.IsFinite(scaled) || scaled >= maxHealth) return Math.Max(1, maxHealth);
        return Math.Max(1, (int)scaled);
    }
}

/// <summary>Carries out the downed policies: reads kiln.combat's downings each tick, keeps the downed villagers down for their policy's
/// time, then stands them up at their recover health with their outcome. Kiln's own; VillagerCombat sets the policies and listens to
/// <see cref="Started"/> and <see cref="Ended"/>.</summary>
internal static class VillagerDowning
{
    /// <summary>What the driver needs of the game and of kiln.combat (the native guard in a server; a fake in tests).</summary>
    internal interface IPort
    {
        bool Armed { get; }
        long NowMs { get; }
        long Session { get; }  // the server world's session: entity ids repeat across worlds
        IReadOnlyList<VillagerGuard.Downing> ReadDowned();
        (uint Mode, bool Targetable) ModeOf(EntityId villager);
        int SetMode(EntityId villager, uint mode, bool targetable);
        (int Current, int Max)? Health(EntityId villager);
        void SetHealth(EntityId villager, int value);
    }

    /// <summary>One downing.</summary>
    internal sealed record Down(EntityId Villager, EntityId Attacker, long SinceMs, VillagerDownedPolicy Policy, bool WasTargetable);

    private sealed class NativePort : IPort
    {
        private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        public bool Armed => VillagerGuard.Armed;
        public long NowMs => Clock.ElapsedMilliseconds;
        public long Session => Lifecycle.ServerSession;
        public IReadOnlyList<VillagerGuard.Downing> ReadDowned() => VillagerGuard.ReadDowned();
        public (uint Mode, bool Targetable) ModeOf(EntityId villager) => VillagerGuard.ModeOf(villager);
        public int SetMode(EntityId villager, uint mode, bool targetable) => VillagerGuard.SetMode(villager, mode, targetable);
        public (int Current, int Max)? Health(EntityId villager) => Combat.TryGetHealth(villager, out var h) ? (h.Current, h.Max) : null;
        public void SetHealth(EntityId villager, int value) => Combat.SetHealth(villager, value);
    }

    internal static IPort Port = new NativePort();
    private static readonly Dictionary<EntityId, VillagerDownedPolicy> Policies = [];
    private static readonly Dictionary<EntityId, bool> Targetable = [];  // his targetable flag while he fought (Recover gives it back)
    private static readonly Dictionary<EntityId, Down> Downed = [];
    private static bool? _armed;
    private static long _session = -1, _askedMs;

    /// <summary>A downing started (tick thread, the Pre after the lethal hit): the villager is down at 1 health.</summary>
    internal static event Action<Down>? Started;

    /// <summary>A downing ended (tick thread): he is up with this outcome (GoHome: a civilian again; Recover: fighting again), or
    /// <c>StayDown</c> when <see cref="Release"/> ended it.</summary>
    internal static event Action<Down, VillagerDownedOutcome>? Ended;

    /// <summary>The policy of one villager (VillagerFightOptions.Downed); null puts back the default.</summary>
    /// <exception cref="ArgumentException">A policy that cannot be carried out.</exception>
    internal static void SetPolicy(EntityId villager, VillagerDownedPolicy? policy)
    {
        if (policy?.Problem() is { } problem) throw new ArgumentException(problem, nameof(policy));
        policy?.WarnSoftLimits();
        if (policy is null || ReferenceEquals(policy, VillagerDownedPolicy.Default)) Policies.Remove(villager);
        else Policies[villager] = policy;
    }

    /// <summary>His policy now.</summary>
    internal static VillagerDownedPolicy PolicyOf(EntityId villager) => Policies.GetValueOrDefault(villager) ?? VillagerDownedPolicy.Default;

    /// <summary>His downing now, or null when he is not down.</summary>
    internal static Down? Of(EntityId villager) => Downed.GetValueOrDefault(villager);

    /// <summary>The villagers down now.</summary>
    internal static IReadOnlyCollection<Down> All => Downed.Values;

    /// <summary>Notes that he fights (and whether he is targetable), so a Recover gives that back. VillagerCombat calls it with each order.</summary>
    internal static void Fighting(EntityId villager, bool targetable) => Targetable[villager] = targetable;

    /// <summary>Ends his downing now without an outcome of its own (his mod stood him up or ordered him again): <see cref="Ended"/> with
    /// StayDown. His mode is the caller's to set. False when he was not down.</summary>
    internal static bool Release(EntityId villager)
    {
        if (!Downed.Remove(villager, out var d)) return false;
        Ended?.Invoke(d, VillagerDownedOutcome.StayDown);
        return true;
    }

    /// <summary>Forgets him (gone, or his mod unloaded): no event.</summary>
    internal static void Forget(EntityId villager)
    {
        Downed.Remove(villager);
        Policies.Remove(villager);
        Targetable.Remove(villager);
    }

    /// <summary>Forgets every villager (the server world stopped).</summary>
    internal static void Reset()
    {
        Downed.Clear();
        Policies.Clear();
        Targetable.Clear();
        _armed = null;
        _session = -1;
        _askedMs = 0;
    }

    /// <summary>Once a tick (Kiln.Creatures' pump). Nothing to do in a start without villager combat bodies.</summary>
    internal static void Pump()
    {
        // armed once the guard runs in this start (kiln.combat arms it at the server world's first Pre); asked again about once a
        // second until then, never cached as "no"
        if (_armed != true)
        {
            var at = Port.NowMs;
            if (_armed is false && at - _askedMs < 1000) return;
            _askedMs = at;
            _armed = Port.Armed;
            if (_armed != true) return;
        }
        if (Port.Session != _session)  // a new server world: the last one's villagers are not this one's (ids repeat)
        {
            if (_session != -1)
            {
                Downed.Clear();
                Policies.Clear();
                Targetable.Clear();
            }
            _session = Port.Session;
        }
        var now = Port.NowMs;
        foreach (var d in Port.ReadDowned())
        {
            var v = new EntityId(d.Entity);
            if (Downed.ContainsKey(v)) continue;  // one downing at a time; the guard keeps him at 1 meanwhile
            var down = new Down(v, new EntityId(d.Attacker), now, PolicyOf(v), Targetable.GetValueOrDefault(v, true));
            Downed[v] = down;
            Started?.Invoke(down);
        }
        if (Downed.Count == 0) return;
        List<Down>? up = null;
        foreach (var d in Downed.Values)
            if (d.Policy.Then != VillagerDownedOutcome.StayDown && d.Policy.Duration.TotalMilliseconds <= now - d.SinceMs) (up ??= []).Add(d);
        if (up is null) return;
        foreach (var d in up)
        {
            Downed.Remove(d.Villager);
            if (Port.Health(d.Villager) is not { } h)  // gone meanwhile
            {
                Forget(d.Villager);
                continue;
            }
            var want = VillagerDownedPolicy.RecoverTarget(h.Max, d.Policy.RecoverHealth);
            if (want > h.Current) Port.SetHealth(d.Villager, want);
            if (d.Policy.Then == VillagerDownedOutcome.Recover) Port.SetMode(d.Villager, VillagerGuard.Fighting, d.WasTargetable);
            else Port.SetMode(d.Villager, VillagerGuard.Civilian, false);
            Ended?.Invoke(d, d.Policy.Then);
        }
    }
}
