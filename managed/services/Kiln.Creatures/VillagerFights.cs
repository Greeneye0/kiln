// SPDX-License-Identifier: MIT
// Villager combat's rules (since 0.2.0-dev.31.33): VillagerCombat's orders over the game side (IVillagerCombatGame), so they
// are tested over a fake (managed/tests/Kiln.Creatures.Tests/VillagerCombatTests.cs). Pumped from the creature pump.
//
// One brain at a time (docs/re/villager-combat.md §4.3):
//  - civilian: his enemy brain off (kiln.creatures' villager brain gate, off by default from his first step), his worker on,
//    the guard's Civilian (no hit lands on him, no one targets him);
//  - fighting: his worker skipped (kiln.routines' hold with SKIP_WORKER, VillagerHolds.ForFight), his enemy brain on with
//    the Combat feature, the guard's Fighting, the order applied on the enemy brain (the game's guard order kept by Guarding
//    for an escort; a home zone and leash for a post; a held target for an attack);
//  - downed: both brains off (he lies where he fell), the guard's Downed; kiln.combat's downing driver (VillagerDowning)
//    gets him up by his policy.
// Never the game's Reset: a catch-up is Kiln's teleport, the home and the bed are never written. Kiln never makes a villager
// fight by itself (a Watch's alarm is the mod's order), one mod owns a villager, and nothing of a fight is saved.
namespace Kiln;

/// <summary>The downed pose held on a villager while he is <see cref="VillagerCombatMode.Downed"/>.</summary>
internal enum VillagerDownedPose : byte
{
    /// <summary>No hold: the game's own locomotion and animation take over again.</summary>
    None = 0,
    /// <summary>Collapse into the ground (SM_Main/Die_FullBody, retriggered once on entry).</summary>
    Fall = 1,
    /// <summary>Looping lying pose after the collapse finishes (SM_Die_Idle_Fullbody/Death_Loop).</summary>
    Idle = 2,
}

/// <summary>What villager combat needs of the game. <see cref="GameVillagerCombat"/> is the real one.</summary>
internal interface IVillagerCombatGame
{
    long NowMs { get; }
    /// <summary>The server world in this process: a fight ends with its world.</summary>
    long Session { get; }
    /// <summary>Why <c>villagers.combat</c> is off; null when it is on.</summary>
    string? Unavailable();
    /// <summary>His template got a combat body in this start (DynamicActiveNpcState and the enemy brain's state).</summary>
    bool HasBody(EntityId villager);
    VillagerState StateOf(EntityId villager);
    bool TryGetPosition(EntityId entity, out WorldPosition position);
    /// <summary>A player who is in the world now.</summary>
    bool IsPlayerHere(EntityId player);
    int? PlayerLevel(EntityId player);
    /// <summary>It exists and is not dead.</summary>
    bool Alive(EntityId entity);
    /// <summary>The creatures hostile to the players' side that are alive, with where they stand.</summary>
    IReadOnlyList<(EntityId Entity, WorldPosition At)> Hostiles();
    /// <summary>Kiln's own commands on him end (Follow, Stay, HoldAt).</summary>
    void EndKilnCommands(Villager villager);
    /// <summary>The game's GoTo (it takes a villager out of bed or a seat).</summary>
    void GoTo(Villager villager, WorldPosition at);
    /// <summary>His worker: skipped (run false: kiln.routines' hold with SKIP_WORKER) or back (true). False: refused.</summary>
    bool Worker(Villager villager, bool run);
    /// <summary>His enemy brain on or off (kiln.creatures' villager brain gate). False: refused.</summary>
    bool Brain(EntityId villager, bool on);
    /// <summary>kiln.combat's villager guard: his mode and whether enemies' hits land while he fights. False: refused.</summary>
    bool Guard(EntityId villager, VillagerCombatMode mode, bool targetable);
    /// <summary>kiln.combat's downing driver: his policy, and that he fights (and is targetable).</summary>
    void Downing(EntityId villager, VillagerDownedPolicy policy, bool targetable);
    /// <summary>Ends his downing in the driver (no outcome of its own); false when he was not down there.</summary>
    bool ReleaseDowning(EntityId villager);
    /// <summary>The driver forgets him.</summary>
    void ForgetDowning(EntityId villager);
    /// <summary>Why <paramref name="style"/>'s moves cannot play on this villager (VillagerMoves.WhyNot: the graph he uses,
    /// moves that land); null when they can, with <paramref name="arsenal"/> their arsenal (written on the first ask).</summary>
    string? Moves(EntityId villager, VillagerFightStyle style, out Guid arsenal);
    /// <summary>His level, health and damage factors and his style's arsenal (layers of Kiln's owner on his enemy brain).</summary>
    void Values(EntityId villager, int level, double healthFactor, double damageFactor, VillagerFightStyle style, Guid arsenal);
    /// <summary>His brain's class and distance band (VillagerRangedGame.cs); null: his brain's own. After <see cref="Values"/>.</summary>
    void Range(EntityId villager, VillagerFightStyle style, Guid arsenal, VillagerFightRange? range) { }
    /// <summary>The arsenal of his order: his style's <paramref name="arsenal"/>, or its reach variant for an attack band, with his
    /// NPC block's own attacks and rules on it when it has some (VillagerArsenals). After <see cref="Range"/>.</summary>
    void Arsenal(EntityId villager, VillagerFightStyle style, Guid arsenal, VillagerFightRange? range) { }
    /// <summary>The Combat feature of his enemy brain (off in his body's template).</summary>
    void Combat(EntityId villager, bool on);
    void Escort(EntityId villager, EntityId player, double distance, double catchUp);
    /// <summary>His post is his enemy brain's home zone, its walk there ends within 1.5 m of it, and hostiles within
    /// <paramref name="radius"/> m are his. <paramref name="leash"/> (since 1.0): the game's own chase leash, so he attacks no target
    /// farther than that from the post; infinite: none is set. One the game does not take is logged, the order stands.</summary>
    void Post(EntityId villager, WorldPosition post, double radius, double leash);
    /// <summary>Since 1.0: the game's own chase leash alone, as <see cref="Post"/> sets it; infinite: none.</summary>
    void Leash(EntityId villager, double leash) { }
    /// <summary>Since 1.0 (VillagerFights.Leash.cs): he ignores <paramref name="enemy"/> from the next step on, over whatever a mod
    /// set for the two, which stays as it is under it (on), or that is over (off). He alone. False: it could not be set here.</summary>
    bool Ignore(EntityId villager, EntityId enemy, bool on) => false;
    /// <summary>Since 1.0: he ignores no one any more for Kiln.</summary>
    void IgnoreNone(EntityId villager) { }
    /// <summary>Since 1.0: Kiln's own CreatureRef.ForgetTarget on him.</summary>
    void Leave(EntityId villager, EntityId target) { }
    /// <summary>Starts his enemy brain's walk home (ReturnHome) to <paramref name="post"/> from Idle on its next update
    /// (kiln.creatures' villager_return_to_post); never in a fight, and a walk under way to the same post is left as it is.</summary>
    void ReturnToPost(EntityId villager, WorldPosition post);
    /// <summary>His path walker's word on its last walk, for kiln.log: its state and last path result by the game's names
    /// ("path walker TargetNotReachable, last path result NoPathFound"); null when this build's layout does not name them.</summary>
    string? Walker(EntityId villager);
    /// <summary>His enemy brain is currently in Investigate (turning or moving toward a suspicious hit, with no target yet).</summary>
    bool Investigating(EntityId villager) => false;
    void Attack(EntityId villager, EntityId target);
    /// <summary>The order's parts on his enemy brain go (the guard order, the home zone and its walk there, the held target).</summary>
    void StopOrders(EntityId villager);
    /// <summary>Holds or clears a downed animation pose on the villager (kiln.creatures' anim_state stage on locomotion_animation).</summary>
    void DownedPose(EntityId villager, VillagerDownedPose pose);
    /// <summary>Every layer of Kiln's owner on him goes: his body's own values come back.</summary>
    void Clear(EntityId villager);
    (int Current, int Max)? Health(EntityId villager);
    void SetHealth(EntityId villager, int value);
    EntityId Target(EntityId villager);
    /// <summary>The calling mod's CreatureRef.ForgetTarget on him (a refusal throws, as Creatures.Check does).</summary>
    void Forget(EntityId villager, EntityId target);
    /// <summary>A handler of <paramref name="eventType"/> exists now: the look at his target costs a native read per villager.</summary>
    bool Listening(Type eventType);
    int Level(EntityId villager);
    /// <summary>Calls <paramref name="retired"/> once when <paramref name="mod"/> unloads.</summary>
    bool TryWhenRetired(ModContext mod, Action retired);
    void Post(KilnEvent e);
    void Warn(string text);
    /// <summary>An Info line in kiln.log.</summary>
    void Note(string text);
}

/// <summary>The fights of the running world, one per villager (tick thread).</summary>
internal sealed partial class VillagerFights
{
    internal const long PumpMs = 250, WatchMs = 1000, AttackRefreshMs = 4000, WakeMs = 3000;
    // A held post: Kiln starts the walk there again at most every PostReturnRetryMs while he is away from it with no target,
    // and doubles the wait (up to PostReturnMaxRetryMs) after a walk that brought him less than PostReturnProgress m nearer
    // (a post the navigation grid cannot reach costs a path query per wait, not per step). He is at his post within
    // PostReturnDistance m across and PostReturnHeight m up or down: above the 1.5 m the game's walk stops at
    // (GameVillagerCombat.PostArriveRadius, from the end of the path on the grid), so a villager who arrived stays in Idle.
    internal const long PostReturnRetryMs = 3000, PostReturnMaxRetryMs = 24000;
    // kiln-game-value: not a game value: Kiln chooses these position and progress tolerances to avoid repeated post orders.
    internal const double PostReturnDistance = 2.0, PostReturnHeight = 3.0, PostReturnProgress = 1.0;
    // kiln-game-value: not a game value: Kiln's floor between two runs of "a walk got him nowhere" lines for one villager.
    internal const long StallNoteGapMs = 60000;
    // Die_FullBody is 150 frames @ 60 fps (2.50 s) and Die_Idle_Fullbody blends in over 0.30 s; switching at 2.40 s
    // blends seamlessly into looping Death_Loop so late-streaming clients see him lying down instead of collapsing late.
    internal const long DownedIdleAfterMs = 2400;
    internal static readonly TimeSpan DefaultCalm = TimeSpan.FromSeconds(10);

    internal sealed class Entry
    {
        public required Villager V;
        public ModContext? Mod;
        public required VillagerFightOrder Order;
        public required VillagerFightOptions Options;
        public object OrderGeneration = new();
        public VillagerCombatMode Mode;
        public long Session;
        public bool WorkerSkipped, BrainOn;  // the two halves of the switch as Kiln made them
        public long WakeUntilMs;  // > 0: woken by a GoTo, the switch waits for him to leave bed or seat
        public long NextMs, NextWatchMs, NextAttackMs, CalmSinceMs = -1;
        public long NextReturnMs, ReturnWaitMs;  // the walk to his post: next look, and the wait after the last start
        public double ReturnAway = -1;           // metres from the post when Kiln last started it (-1: not since)
        public int ReturnStalls;                 // walks to this post in a row that brought him less than 1 m nearer
        public bool StallRunLogged;              // this run of such walks is in kiln.log (its 1st line was written)
        public long StallQuietUntilMs;           // no new run in kiln.log before this (kept across orders: see NoteStall)
        public bool Releasing;    // VillagerCombat ended the driver's downing: its Ended is ours
        public VillagerDownedOutcome? OwnThen;  // the downing event changed the outcome: Kiln's own timer
        public long DownSinceMs;
        public bool DownedPoseActive, DownedIdle;  // downed animation hold (Fall -> Idle -> None)
        public EntityId LastTarget;  // his target at Kiln's last look (VillagerTargetChangedEvent); valid while TargetKnown
        public bool TargetKnown;     // false: nobody listened at the last look, so the next look only takes the baseline
        public Dictionary<EntityId, Beyond>? Ignored;  // since 1.0: those who left his leash (VillagerFights.Leash.cs)
    }

    private readonly Dictionary<EntityId, Entry> _all = [];
    private readonly HashSet<ModContext> _hooked = [];
    private readonly IVillagerCombatGame _game;
    private long _session = -1;
    private long _nextMs;
    private IReadOnlyList<(EntityId Entity, WorldPosition At)>? _hostiles;

    internal VillagerFights(IVillagerCombatGame game) => _game = game;

    internal int Count => _all.Count;

    internal string? Unavailable() => _game.Unavailable();

    internal bool CanFight(Villager v) => _game.HasBody(v.Entity);

    internal VillagerCombatSnapshot? Get(EntityId e)
    {
        Sync();
        return _all.TryGetValue(e, out var f) ? Snapshot(f) : null;
    }

    internal IReadOnlyList<VillagerCombatSnapshot> All()
    {
        Sync();
        return _all.Values.Select(Snapshot).ToList();
    }

    private VillagerCombatSnapshot Snapshot(Entry f)
    {
        var h = _game.Health(f.V.Entity);
        return new VillagerCombatSnapshot(f.V, f.Mode, f.Order, _game.Target(f.V.Entity), h?.Current ?? 0, h?.Max ?? 0,
            _game.Level(f.V.Entity), f.Options.Style, f.Mod?.Info);
    }

    private static VillagerCombatResult Ok() => new(true, VillagerCombatRefusal.None, "");
    private static VillagerCombatResult No(VillagerCombatRefusal r, string why) => new(false, r, why);

    // ---- checks ----

    private static void Finite(WorldPosition p, string name)
    {
        // The enemy brain stores the post in a float3. Reject overflow before applying any part of the order.
        if (!(Math.Abs(p.X) <= float.MaxValue && Math.Abs(p.Y) <= float.MaxValue && Math.Abs(p.Z) <= float.MaxValue))
            throw new ArgumentOutOfRangeException(name, p, "the post must fit in a finite float3");
    }

    private static void PositiveFinite(double v, string name)
    {
        if (!double.IsFinite(v) || v <= 0) throw new ArgumentOutOfRangeException(name, v, "must be finite and above zero");
    }

    private static void NonNegativeFinite(double v, string name)
    {
        if (!double.IsFinite(v) || v < 0) throw new ArgumentOutOfRangeException(name, v, "must be finite and zero or more");
    }

    internal static void Check(VillagerFightOrder order, EntityId self, ModContext? mod = null, object? scope = null, Action<string>? warn = null)
    {
        switch (order)
        {
            case VillagerFightOrder.Escort e:
                if (e.Player.IsNone) throw new ArgumentOutOfRangeException(nameof(order), "an escort names a player");
                PositiveFinite(e.Distance, "Distance");
                NonNegativeFinite(e.CatchUp, "CatchUp");
                if (e.Distance is < 1 or > 30)
                    SoftLimits.WarnOnce("VillagerCombat.Escort.Distance",
                        () => $"VillagerCombat: Escort Distance {e.Distance:G} m is outside the tested 1..30 m range; very small distances may crowd the player and very large distances let the villager lag behind",
                        mod, scope, warn);
                if (e.CatchUp > 0 && e.CatchUp is < 10 or > 500)
                    SoftLimits.WarnOnce("VillagerCombat.Escort.CatchUp",
                        () => $"VillagerCombat: Escort CatchUp {e.CatchUp:G} m is outside the tested 10..500 m range; small catch-up distances teleport often and very large ones let the villager fall far behind",
                        mod, scope, warn);
                break;
            case VillagerFightOrder.Hold h:
                Finite(h.Post, "Post");
                PositiveFinite(h.Radius, "Radius");
                if (!(h.Leash >= h.Radius)) throw new ArgumentOutOfRangeException("Leash", h.Leash, $"below the Radius ({h.Radius})");
                if (h.Radius is < 2 or > 100)
                    SoftLimits.WarnOnce("VillagerCombat.Hold.Radius",
                        () => $"VillagerCombat: Hold Radius {h.Radius:G} m is outside the tested 2..100 m range; very small radii miss nearby threats and very large ones scan wider areas",
                        mod, scope, warn);
                break;
            case VillagerFightOrder.Watch w:
                Finite(w.Post, "Post");
                PositiveFinite(w.AlertRadius, "AlertRadius");
                if (w.CalmAfter < TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException("CalmAfter", w.CalmAfter, "must be zero or more");
                if (w.AlertRadius is < 2 or > 100)
                    SoftLimits.WarnOnce("VillagerCombat.Watch.AlertRadius",
                        () => $"VillagerCombat: Watch AlertRadius {w.AlertRadius:G} m is outside the tested 2..100 m range; very small radii miss nearby threats and very large ones scan wider areas",
                        mod, scope, warn);
                if (w.CalmAfter > TimeSpan.FromHours(1))
                    SoftLimits.WarnOnce("VillagerCombat.Watch.CalmAfter",
                        () => $"VillagerCombat: Watch CalmAfter {w.CalmAfter} exceeds the tested 0..1 hour range; the villager stays in combat mode until it expires or the order changes",
                        mod, scope, warn);
                break;
            case VillagerFightOrder.Attack a:
                if (a.Target.IsNone || a.Target.Equals(self)) throw new ArgumentOutOfRangeException(nameof(order), "an attack names a target that is not him");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(order), order, "not an order of this Kiln");
        }
    }

    internal static void Check(VillagerFightOptions o, ModContext? mod = null, object? scope = null, Action<string>? warn = null)
    {
        if (!Enum.IsDefined(o.Style)) throw new ArgumentOutOfRangeException("Style", o.Style, "not a fight style");
        if (o.Level is { } l && l < 1) throw new ArgumentOutOfRangeException("Level", l, "must be 1 or more");
        PositiveFinite(o.HealthFactor, "HealthFactor");
        NonNegativeFinite(o.DamageFactor, "DamageFactor");
        ArgumentNullException.ThrowIfNull(o.Downed, "Downed");
        if (o.Downed.Problem() is { } p) throw new ArgumentException(p, "Downed");
        VillagerRanged.Check(o.Range);
        if (o.Level is > 60)
            SoftLimits.WarnOnce("VillagerCombat.Options.Level",
                () => $"VillagerCombat: Level {o.Level} exceeds the tested 1..60 range; creature level is also capped by the template's levelMax unless raised via creatures.levelMax",
                mod, scope, warn);
        if (o.HealthFactor is < 0.1 or > 10)
            SoftLimits.WarnOnce("VillagerCombat.Options.HealthFactor",
                () => $"VillagerCombat: HealthFactor {o.HealthFactor:G} is outside the tested 0.1..10 range; extreme factors can make the villager fragile or overflow enemy scaling",
                mod, scope, warn);
        if (o.DamageFactor > 10)
            SoftLimits.WarnOnce("VillagerCombat.Options.DamageFactor",
                () => $"VillagerCombat: DamageFactor {o.DamageFactor:G} exceeds the tested 0..10 range",
                mod, scope, warn);
        o.Downed.WarnSoftLimits(mod, scope, warn);
    }

    // A refusal the order's target gives (the villager's own were checked)
    private VillagerCombatResult? Refused(VillagerFightOrder order)
    {
        switch (order)
        {
            case VillagerFightOrder.Escort e when !_game.IsPlayerHere(e.Player):
                return No(VillagerCombatRefusal.PlayerOffline, $"player {e.Player} is not in the world");
            case VillagerFightOrder.Attack a when !_game.Alive(a.Target):
                return No(VillagerCombatRefusal.Other, $"{a.Target} is gone or dead");
            default:
                return null;
        }
    }

    // ---- orders ----

    internal VillagerCombatResult Fight(Villager v, VillagerFightOrder order, VillagerFightOptions options, ModContext? mod)
    {
        Check(order, v.Entity, mod, this, _game.Warn);
        Check(options, mod, this, _game.Warn);
        if (Villagers.Walks.RetiredCallback(v.Entity)) return No(VillagerCombatRefusal.Unavailable, "the previous villager or world has retired");
        if (mod is { Alive: false }) return No(VillagerCombatRefusal.Unavailable, "the mod has unloaded");
        Sync();
        if (_game.Unavailable() is { } off) return No(VillagerCombatRefusal.Unavailable, off);
        if (!_game.HasBody(v.Entity))
            return No(VillagerCombatRefusal.NotCombatReady, $"villager {v.Entity}: his template has no combat body in this start (no villager combat block names him)");
        _all.TryGetValue(v.Entity, out var f);
        if (f != null && !ReferenceEquals(f.Mod, mod))
            return No(VillagerCombatRefusal.OrderedByAnotherMod, $"villager {v.Entity}: mod {f.Mod?.Info.Id ?? "?"}'s order holds him");
        if (f is { Mode: VillagerCombatMode.Downed } && !StaysDown(f))
            return No(VillagerCombatRefusal.Downed, $"villager {v.Entity}: he is down and gets up on his own");
        // his style's moves (lane vc-anim's VillagerMoves): never a fight with his body's own arsenal, which does not work on a
        // villager's body
        if (_game.Moves(v.Entity, options.Style, out var arsenal) is { } noMoves)
            return No(VillagerCombatRefusal.NotCombatReady, $"villager {v.Entity}: {options.Style}: {noMoves}");
        // (his villager state is his worker's: while it is skipped the state is the one he had)
        if (f is not { WorkerSkipped: true } && _game.StateOf(v.Entity) == VillagerState.WaitingCloseToPlayer)
            return No(VillagerCombatRefusal.Busy, $"villager {v.Entity}: a player is talking with him");
        if (Refused(order) is { } r) return r;
        using var walk = Villagers.Walks.ChangeOrder(v.Entity, "a new fight order");
        if (f != null && !Current(f, f.Mode))
            return No(VillagerCombatRefusal.Unavailable, "the ordered villager left the world");
        var fresh = f == null;
        if (f == null)
        {
            if (!Watch(mod)) return No(VillagerCombatRefusal.Unavailable, "the mod has unloaded");
            f = new Entry { V = v, Mod = mod, Order = order, Options = options, Session = _game.Session };
            _all[v.Entity] = f;
            WatchTarget(f);  // the target he has before the order: the first change is measured from it
        }
        var from = f.Mode;
        try
        {
            if (fresh) _game.EndKilnCommands(v);  // a Follow, Stay or HoldAt ends: the fight is his order now
            if (from == VillagerCombatMode.Downed) GetUp(f);
            if (f.Mode == VillagerCombatMode.Fighting && !ReferenceEquals(f.Order, order))
                _game.StopOrders(v.Entity);
            if (!order.Equals(f.Order)) IgnoreNone(f);  // the same Hold sent again goes on as it is
            f.OrderGeneration = new();  // a reissued order can reuse the same record
            f.Order = order;
            f.Options = options;
            _game.Values(v.Entity, LevelFor(f), options.HealthFactor, options.DamageFactor, options.Style, arsenal);
            _game.Range(v.Entity, options.Style, arsenal, options.Range);  // ask S: ranged and caster bands (VillagerRangedGame.cs)
            _game.Arsenal(v.Entity, options.Style, arsenal, options.Range);  // his reach variant, and his own additions (VillagerArsenals)
            if (order is VillagerFightOrder.Watch && f.Mode != VillagerCombatMode.Fighting) Civilian(f);
            else if (!Engage(f, out var why))
                return fresh ? Undo(f, why) : Dropped(f, from, why, StoodUpRecovery(f, from));
        }
        catch (Exception ex) when (Refusal(ex))
        {
            // a native refusal (Creatures.Check throws): nothing of the order stays half done
            var why = $"the game refused a part of the order ({ex.Message})";
            return fresh ? Undo(f, why) : Dropped(f, from, why, StoodUpRecovery(f, from));
        }
        var (mode, generation) = (f.Mode, f.OrderGeneration);
        if (from == VillagerCombatMode.Downed)  // his mod ordered him up
            _game.Post(new VillagerRecoveredEvent(f.V, VillagerDownedOutcome.StayDown, _game.Health(v.Entity)?.Current ?? 0, f.Mod?.Info));
        // a handler of that Recovered that stood him down or ordered him again posted its own change: ours would be stale
        if (from != VillagerCombatMode.Downed || Current(f, mode, generation))
            Changed(f, from, VillagerCombatChange.Order);
        return Ok();
    }

    // What the game side throws when a native call refuses (Creatures.Check, the arsenal writer, a missing service)
    internal static bool Refusal(Exception ex) =>
        ex is InvalidOperationException or ArgumentException or NotSupportedException or KeyNotFoundException or KilnUnavailableException;

    internal VillagerCombatResult Order(Villager v, VillagerFightOrder order, ModContext? mod)
    {
        Check(order, v.Entity, mod, this, _game.Warn);
        if (Villagers.Walks.RetiredCallback(v.Entity)) return No(VillagerCombatRefusal.Unavailable, "the previous villager or world has retired");
        Sync();
        if (!_all.TryGetValue(v.Entity, out var f))
            return No(VillagerCombatRefusal.Other, $"villager {v.Entity}: he has no fight order to change (VillagerCombat.Fight gives one)");
        if (!ReferenceEquals(f.Mod, mod))
            return No(VillagerCombatRefusal.OrderedByAnotherMod, $"villager {v.Entity}: mod {f.Mod?.Info.Id ?? "?"}'s order holds him");
        return Fight(v, order, f.Options, mod);
    }

    internal VillagerCombatResult Stand(EntityId e, ModContext? mod)
    {
        if (Villagers.Walks.RetiredCallback(e)) return No(VillagerCombatRefusal.Unavailable, "the previous villager or world has retired");
        if (mod is { Alive: false }) return No(VillagerCombatRefusal.Unavailable, "the mod has unloaded");
        Sync();
        if (!_all.TryGetValue(e, out var f)) return Ok();  // no order: nothing to do
        if (!ReferenceEquals(f.Mod, mod))
            return No(VillagerCombatRefusal.OrderedByAnotherMod, $"villager {f.V.Entity}: mod {f.Mod?.Info.Id ?? "?"}'s order holds him");
        using var walk = Villagers.Walks.ChangeOrder(e, "Stand");
        if (Current(f, f.Mode)) End(f, VillagerCombatChange.Stand);
        return Ok();
    }

    internal VillagerCombatResult ClearTarget(Villager v)
    {
        Sync();
        if (_game.Unavailable() is { } off) return No(VillagerCombatRefusal.Unavailable, off);
        if (!_game.HasBody(v.Entity))
            return No(VillagerCombatRefusal.NotCombatReady, $"villager {v.Entity}: his template has no combat body in this start (no villager combat block names him)");
        var target = _game.Target(v.Entity);
        if (target.IsNone) return Ok();  // nothing to forget
        try
        {
            _game.Forget(v.Entity, target);
        }
        catch (KeyNotFoundException ex)
        {
            return No(VillagerCombatRefusal.Other, $"villager {v.Entity}: he is gone ({ex.Message})");
        }
        catch (NotSupportedException ex)  // also KilnUnavailableException: no server world, kiln.creatures or the game's target write is not here
        {
            return No(VillagerCombatRefusal.Unavailable, $"villager {v.Entity}: the game's target write is not available ({ex.Message})");
        }
        catch (Exception ex) when (Refusal(ex))
        {
            return No(VillagerCombatRefusal.Other, $"villager {v.Entity}: the game refused to forget {target} ({ex.Message})");
        }
        return Ok();
    }

    // ---- the switch ----

    private int LevelFor(Entry f) => f.Options.Level ?? (f.Order is VillagerFightOrder.Escort e ? _game.PlayerLevel(e.Player) ?? 1 : 1);

    private static bool Wakes(VillagerState s) =>
        s is VillagerState.Sleep or VillagerState.FindBed or VillagerState.Sitting or VillagerState.Interacting or VillagerState.Eating;

    // Fighting: his worker skipped, his enemy brain on. A villager in bed or in a seat gets the game's GoTo first (it takes
    // him out of either); the switch follows once he is up (or after WakeMs).
    private bool Engage(Entry f, out string why)
    {
        why = "";
        f.Mode = VillagerCombatMode.Fighting;
        f.CalmSinceMs = -1;
        if (!f.WorkerSkipped && f.WakeUntilMs == 0 && Wakes(_game.StateOf(f.V.Entity)) && _game.TryGetPosition(f.V.Entity, out var at))
        {
            _game.GoTo(f.V, at);
            f.WakeUntilMs = _game.NowMs + WakeMs;
            return true;
        }
        return Switch(f, out why);
    }

    // False (with why) when the game refused a part: the caller makes him a civilian again (Undo, or Civilian for a Watch)
    private bool Switch(Entry f, out string why)
    {
        why = "kiln.routines or kiln.creatures refused the brain switch";
        f.WakeUntilMs = 0;
        var e = f.V.Entity;
        try
        {
            if (!f.WorkerSkipped)
            {
                if (!_game.Worker(f.V, run: false)) return false;
                f.WorkerSkipped = true;
            }
            if (!f.BrainOn)
            {
                if (!_game.Brain(e, true)) return false;  // the caller undoes the worker's half (Civilian)
                f.BrainOn = true;
            }
            if (!_game.Guard(e, VillagerCombatMode.Fighting, f.Options.Targetable))
            {
                // kiln.combat refuses FIGHTING (no death backstop): never a fighter the guard still takes for a civilian
                why = "kiln.combat's villager guard refused his fighting mode (its death backstop is off)";
                return false;
            }
            _game.Downing(e, f.Options.Downed, f.Options.Targetable);
            _game.Combat(e, true);
            Apply(f);
            return true;
        }
        catch (Exception ex) when (Refusal(ex))
        {
            why = $"the game refused a part of the switch ({ex.Message})";
            return false;
        }
    }

    private void Apply(Entry f)
    {
        var e = f.V.Entity;
        switch (f.Order)
        {
            case VillagerFightOrder.Escort x:
                _game.Escort(e, x.Player, x.Distance, x.CatchUp);
                break;
            case VillagerFightOrder.Hold x:
                _game.Post(e, x.Post, x.Radius, LeashOf(f));
                ForgetReturn(f);
                MaybeReturnToPost(f, x.Post, _game.NowMs);
                break;
            case VillagerFightOrder.Watch x:
                _game.Post(e, x.Post, x.AlertRadius, LeashOf(f));  // a Watch has none but his own
                ForgetReturn(f);
                MaybeReturnToPost(f, x.Post, _game.NowMs);
                break;
            case VillagerFightOrder.Attack x:
                _game.Attack(e, x.Target);
                f.NextAttackMs = _game.NowMs + AttackRefreshMs;
                break;
        }
    }

    // Civilian: his enemy brain off, his worker back; the order (a Watch) stays his. The switch comes first and is never left
    // half done: then the order's parts on his enemy brain (off by then) go, a refusal there only logged.
    private void Civilian(Entry f)
    {
        var e = f.V.Entity;
        f.Mode = VillagerCombatMode.Civilian;
        f.WakeUntilMs = 0;
        ForgetReturn(f);
        f.CalmSinceMs = -1;
        ClearDownedPose(f);
        IgnoreNone(f);
        _game.Brain(e, false);
        f.BrainOn = false;
        _game.Guard(e, VillagerCombatMode.Civilian, false);
        if (f.WorkerSkipped) _game.Worker(f.V, run: true);
        f.WorkerSkipped = false;
        Quietly(f, "the Combat feature", () => _game.Combat(e, false));
        Quietly(f, "his order's parts", () => _game.StopOrders(e));
    }

    private void Quietly(Entry f, string what, Action a)
    {
        try { a(); }
        catch (Exception ex) when (Refusal(ex)) { _game.Warn($"villager {f.V.Entity}: {what} could not be undone: {ex.Message}"); }
    }

    private VillagerCombatResult Undo(Entry f, string why)
    {
        _game.Warn($"villager {f.V.Entity}: {why}; he stays a civilian");
        Forget(f);
        return No(VillagerCombatRefusal.Unavailable, why);
    }

    // An order Kiln had taken is refused afterwards (Living Legends #39): undone as Undo, and his mod hears it (a Refused
    // change back to civilian, the order gone). Undo alone is for a first order, whose refusal the Fight's result says.
    // recovered: the villager stood up first (GetUp or a timed recovery): he is up all the same, so the Recovered comes
    // first (after Undo/Civilian finishes the state change), then the Refused change, unless a handler of the Recovered
    // gave him a new order (its own change says where he is now; a late Refused would say civilian).
    private VillagerCombatResult Dropped(Entry f, VillagerCombatMode from, string why,
        (VillagerDownedOutcome Outcome, int Health)? recovered = null)
    {
        var r = Undo(f, why);
        if (recovered is { } up)
            _game.Post(new VillagerRecoveredEvent(f.V, up.Outcome, up.Health, f.Mod?.Info));
        if (!_all.ContainsKey(f.V.Entity))
            _game.Post(new VillagerCombatChangedEvent(f.V, from, VillagerCombatMode.Civilian, null, VillagerCombatChange.Refused,
                f.Mod?.Info, r.Refusal, r.Reason));
        return r;
    }

    // f is still his entry as it was (no handler of an event posted just before ended or replaced his order)
    private bool Current(Entry f, VillagerCombatMode mode) =>
        _all.TryGetValue(f.V.Entity, out var cur) && ReferenceEquals(cur, f) && f.Mode == mode;

    // ... and under the order it had then: a Fight or Order from the handler reissues the order on the same entry (a new
    // OrderGeneration) and posts its own change, so a change of the call that posted the event is stale as well
    private bool Current(Entry f, VillagerCombatMode mode, object generation) =>
        Current(f, mode) && ReferenceEquals(f.OrderGeneration, generation);

    // Fight's GetUp ran for a villager who was down (it leaves him out of the Downed mode; a GetUp that threw does not)
    private (VillagerDownedOutcome Outcome, int Health)? StoodUpRecovery(Entry f, VillagerCombatMode from) =>
        from == VillagerCombatMode.Downed && f.Mode != VillagerCombatMode.Downed
            ? (VillagerDownedOutcome.StayDown, _game.Health(f.V.Entity)?.Current ?? 0)
            : null;

    // A switch refused after the order was taken, on a later step (a sleeper got up, a recovery): a Watch stays his and he
    // keeps watching as a civilian (as when the alarm's own switch is refused); any other order is dropped. Either way a
    // Refused change says it.
    private void Refused(Entry f, VillagerCombatMode from, string why,
        (VillagerDownedOutcome Outcome, int Health)? recovered = null)
    {
        if (f.Order is not VillagerFightOrder.Watch)
        {
            Dropped(f, from, why, recovered);
            return;
        }
        _game.Warn($"villager {f.V.Entity}: {why}; he stays a civilian and keeps watching");
        Civilian(f);
        var generation = f.OrderGeneration;
        if (recovered is { } up)
            _game.Post(new VillagerRecoveredEvent(f.V, up.Outcome, up.Health, f.Mod?.Info));
        if (recovered is null || Current(f, VillagerCombatMode.Civilian, generation))  // else a handler's call posted its own
            _game.Post(new VillagerCombatChangedEvent(f.V, from, VillagerCombatMode.Civilian, f.Order, VillagerCombatChange.Refused,
                f.Mod?.Info, VillagerCombatRefusal.Unavailable, why));
    }

    // His order ends: a civilian of his own again, his body's values back.
    private void End(Entry f, VillagerCombatChange reason)
    {
        var from = f.Mode;
        if (from == VillagerCombatMode.Downed) GetUp(f);
        Forget(f);
        if (from == VillagerCombatMode.Downed)  // his mod stood him up
            _game.Post(new VillagerRecoveredEvent(f.V, VillagerDownedOutcome.StayDown, _game.Health(f.V.Entity)?.Current ?? 0, f.Mod?.Info));
        // a handler of that Recovered that ordered him again (his entry is a new one) posted its own change
        if (from != VillagerCombatMode.Downed || !_all.ContainsKey(f.V.Entity))
            _game.Post(new VillagerCombatChangedEvent(f.V, from, VillagerCombatMode.Civilian, null, reason, f.Mod?.Info));
    }

    private void Forget(Entry f)
    {
        Civilian(f);
        Quietly(f, "Kiln's layers on his enemy brain", () => _game.Clear(f.V.Entity));
        _game.ForgetDowning(f.V.Entity);
        _all.Remove(f.V.Entity);
    }

    private void Changed(Entry f, VillagerCombatMode from, VillagerCombatChange reason) =>
        _game.Post(new VillagerCombatChangedEvent(f.V, from, f.Mode, f.Order, reason, f.Mod?.Info));

    private bool Watch(ModContext? mod)
    {
        if (mod == null) return true;
        if (mod.Gone) return false;
        if (_hooked.Contains(mod)) return true;
        if (!_game.TryWhenRetired(mod, () =>
        {
            if (mod.Alive) Cleanup(true);  // a driver ending its reservation before the mod retires
            else Villagers.Walks.RetireOrder(mod, Cleanup);
        })) return false;
        return _hooked.Add(mod);

        void Cleanup(bool server)
        {
            _hooked.Remove(mod);
            foreach (var f in _all.Values.Where(x => ReferenceEquals(x.Mod, mod)).ToList())
            {
                if (!_all.TryGetValue(f.V.Entity, out var current) || !ReferenceEquals(f, current)) continue;
                if (server && f.Session == _game.Session) End(f, VillagerCombatChange.ModUnloaded);
                else _all.Remove(f.V.Entity);
            }
        }
    }

    // ---- downed ----

    private static bool StaysDown(Entry f) => (f.OwnThen ?? f.Options.Downed.Then) == VillagerDownedOutcome.StayDown;

    private void ClearDownedPose(Entry f)
    {
        if (!f.DownedPoseActive) return;
        f.DownedPoseActive = false;
        f.DownedIdle = false;
        _game.DownedPose(f.V.Entity, VillagerDownedPose.None);
    }

    // Up from a downing that Kiln ends (Stand, or an order for one who stays down): out of the driver, at his recover health.
    private void GetUp(Entry f)
    {
        Release(f);
        f.OwnThen = null;
        ClearDownedPose(f);
        Heal(f);
        f.Mode = VillagerCombatMode.Civilian;
    }

    // The driver's Release calls its Ended at once: that one is Kiln's own, not an outcome
    private void Release(Entry f)
    {
        f.Releasing = true;
        try { _game.ReleaseDowning(f.V.Entity); }
        finally { f.Releasing = false; }
    }

    private int Heal(Entry f)
    {
        if (_game.Health(f.V.Entity) is not { } h) return 0;
        var want = VillagerDownedPolicy.RecoverTarget(h.Max, f.Options.Downed.RecoverHealth);
        if (want <= h.Current) return h.Current;
        _game.SetHealth(f.V.Entity, want);
        return want;
    }

    /// <summary>kiln.combat's driver downed him (its Started).</summary>
    internal void OnDowned(EntityId e, EntityId attacker)
    {
        if (!_all.TryGetValue(e, out var f) || f.Mode == VillagerCombatMode.Downed) return;
        var from = f.Mode;
        using var walk = Villagers.Walks.ChangeOrder(e, "he was downed", interrupted: true, stop: false);
        if (!Current(f, from)) return;
        f.Mode = VillagerCombatMode.Downed;
        f.DownSinceMs = _game.NowMs;
        ForgetReturn(f);
        IgnoreNone(f);
        f.OwnThen = null;
        _game.Brain(e, false);  // he lies where he fell: both brains off (his worker stays skipped)
        f.BrainOn = false;
        Quietly(f, "the Combat feature", () => _game.Combat(e, false));
        Quietly(f, "his order's parts", () => _game.StopOrders(e));
        f.DownedPoseActive = true;
        f.DownedIdle = false;
        _game.DownedPose(e, VillagerDownedPose.Fall);
        var ev = new VillagerDowningEvent(f.V, attacker, f.Options.Downed, f.Mod?.Info);
        var generation = f.OrderGeneration;
        _game.Post(ev);
        // a handler that stood him down or ordered him again posted its own change and got him up: he is not downed, and the
        // outcome it chose (or the downed change below) would be for an entry that is gone or no longer down
        if (!Current(f, VillagerCombatMode.Downed, generation)) return;
        if (ev.Then != f.Options.Downed.Then)
        {
            // the mod chose another outcome for him: the driver lets go, Kiln's own timer carries it out
            Release(f);
            f.OwnThen = ev.Then;
        }
        Changed(f, from, VillagerCombatChange.Downed);
    }

    /// <summary>kiln.combat's driver got him up (its Ended): his health and the guard's mode are set already.</summary>
    internal void OnUp(EntityId e, VillagerDownedOutcome outcome)
    {
        if (!_all.TryGetValue(e, out var f) || f.Releasing) return;  // Releasing: VillagerCombat ended it itself
        if (f.Mode != VillagerCombatMode.Downed || outcome == VillagerDownedOutcome.StayDown) return;
        Up(f, outcome, _game.Health(e)?.Current ?? 0);
    }

    private void Up(Entry f, VillagerDownedOutcome outcome, int health)
    {
        f.OwnThen = null;
        ClearDownedPose(f);
        if (outcome == VillagerDownedOutcome.Recover)
        {
            f.Mode = VillagerCombatMode.Fighting;
            if (!Switch(f, out var why))  // his worker never ran meanwhile; his brain comes back on
            {
                Refused(f, VillagerCombatMode.Downed, why, (outcome, health));
                return;
            }
            var generation = f.OrderGeneration;
            _game.Post(new VillagerRecoveredEvent(f.V, outcome, health, f.Mod?.Info));
            if (Current(f, VillagerCombatMode.Fighting, generation))  // a handler's Stand or new order posted its own change
                Changed(f, VillagerCombatMode.Downed, VillagerCombatChange.Recovered);
        }
        else
        {
            Forget(f);
            _game.Post(new VillagerRecoveredEvent(f.V, outcome, health, f.Mod?.Info));
            if (!_all.ContainsKey(f.V.Entity))  // a handler that ordered him again posted its own change
                _game.Post(new VillagerCombatChangedEvent(f.V, VillagerCombatMode.Downed, VillagerCombatMode.Civilian, null,
                    VillagerCombatChange.Recovered, f.Mod?.Info));
        }
    }

    // ---- the pump ----

    // A new server world: the last one's fights are gone with it (entity ids repeat across worlds).
    private void Sync()
    {
        var s = _game.Session;
        if (s == _session) return;
        if (_session != -1)
        {
            _all.Clear();
            _own.Clear();
        }
        _session = s;
    }

    internal void Pump()
    {
        Sync();
        if (_all.Count == 0) return;
        var now = _game.NowMs;
        if (now < _nextMs) return;
        _nextMs = now + PumpMs;
        _hostiles = null;
        foreach (var f in _all.Values.ToList())
        {
            // Another villager's alarm or walk completion can remove and replace this entry.
            if (!_all.TryGetValue(f.V.Entity, out var current) || !ReferenceEquals(current, f)) continue;
            try { Step(f, now); }
            catch (Exception ex) { _game.Warn($"villager {f.V.Entity}: {ex.Message}"); }
        }
    }

    private void Step(Entry f, long now)
    {
        var e = f.V.Entity;
        if (!_game.TryGetPosition(e, out var at))
        {
            ClearDownedPose(f);
            IgnoreNone(f);
            _game.ForgetDowning(e);
            _all.Remove(e);
            _game.Post(new VillagerCombatChangedEvent(f.V, f.Mode, VillagerCombatMode.Civilian, null, VillagerCombatChange.Gone, f.Mod?.Info));
            return;
        }
        WatchTarget(f);
        if (!_all.TryGetValue(e, out var live) || !ReferenceEquals(live, f)) return;  // a handler stood him down or ordered him anew
        switch (f.Mode)
        {
            case VillagerCombatMode.Downed:
                if (f.OwnThen is { } then && then != VillagerDownedOutcome.StayDown &&
                    f.Options.Downed.Duration.TotalMilliseconds <= now - f.DownSinceMs)
                {
                    var health = Heal(f);
                    if (then == VillagerDownedOutcome.Recover) _game.Guard(e, VillagerCombatMode.Fighting, f.Options.Targetable);
                    Up(f, then, health);
                    return;
                }
                if (f.DownedPoseActive && !f.DownedIdle && now - f.DownSinceMs >= DownedIdleAfterMs)
                {
                    f.DownedIdle = true;
                    _game.DownedPose(e, VillagerDownedPose.Idle);
                }
                return;
            case VillagerCombatMode.Fighting when f.WakeUntilMs > 0:
                if (!Wakes(_game.StateOf(e)) || now >= f.WakeUntilMs)
                    if (!Switch(f, out var refused)) Refused(f, VillagerCombatMode.Fighting, refused);
                return;
        }
        switch (f.Order)
        {
            case VillagerFightOrder.Escort x when !_game.IsPlayerHere(x.Player):
                End(f, VillagerCombatChange.PlayerLeft);
                return;
            case VillagerFightOrder.Hold x when f.Mode == VillagerCombatMode.Fighting:
                KeepLeash(f, x.Post, now);
                MaybeReturnToPost(f, x.Post, now, at);
                return;
            case VillagerFightOrder.Escort x when f.Mode == VillagerCombatMode.Fighting:
                if (_own.Count > 0 && _game.TryGetPosition(x.Player, out var with)) KeepLeash(f, with, now);
                else IgnoreNone(f);
                return;
            case VillagerFightOrder.Attack x when !_game.Alive(x.Target):
                End(f, VillagerCombatChange.TargetGone);
                return;
            case VillagerFightOrder.Attack x when now >= f.NextAttackMs:
                _game.Attack(e, x.Target);  // the held target lasts a few seconds: hold it again
                f.NextAttackMs = now + AttackRefreshMs;
                return;
            case VillagerFightOrder.Watch x:
                if (now >= f.NextWatchMs)
                {
                    f.NextWatchMs = now + WatchMs;
                    var near = HostileNear(x.Post, x.AlertRadius);
                    if (f.Mode == VillagerCombatMode.Civilian)
                    {
                        if (!near || _game.StateOf(e) == VillagerState.WaitingCloseToPlayer) return;
                        using var walk = Villagers.Walks.ChangeOrder(e, "his Watch was alarmed", interrupted: true);
                        if (!Current(f, VillagerCombatMode.Civilian)) return;
                        if (Engage(f, out var why)) Changed(f, VillagerCombatMode.Civilian, VillagerCombatChange.Alarm);
                        else Refused(f, VillagerCombatMode.Civilian, why);
                        return;
                    }
                    if (near) f.CalmSinceMs = -1;
                    else if (f.CalmSinceMs < 0) f.CalmSinceMs = now;
                    else if (now - f.CalmSinceMs >= (long)(x.CalmAfter > TimeSpan.Zero ? x.CalmAfter : DefaultCalm).TotalMilliseconds)
                    {
                        using var walk = Villagers.Walks.ChangeOrder(e, "his Watch calmed down", interrupted: true);
                        if (!Current(f, VillagerCombatMode.Fighting)) return;
                        Civilian(f);
                        Changed(f, VillagerCombatMode.Fighting, VillagerCombatChange.Calm);
                        return;
                    }
                }
                if (f.Mode == VillagerCombatMode.Fighting)
                {
                    KeepLeash(f, x.Post, now);
                    MaybeReturnToPost(f, x.Post, now, at);
                }
                return;
        }
    }

    // His target at this look against the one at the last (VillagerTargetChangedEvent, since 0.2.0-dev.33.2): one event per change,
    // whoever made it (the game's pick, his mod's Attack, a ClearTarget). The look is a native read, so nothing is read while no
    // handler exists; a look that finds one takes the baseline and posts nothing.
    private void WatchTarget(Entry f)
    {
        if (!_game.Listening(typeof(VillagerTargetChangedEvent)))
        {
            f.TargetKnown = false;
            return;
        }
        var now = _game.Target(f.V.Entity);
        var was = f.LastTarget;
        var known = f.TargetKnown;
        f.LastTarget = now;
        f.TargetKnown = true;
        if (known && now != was) _game.Post(new VillagerTargetChangedEvent(f.V, was, now, f.Mod?.Info));
    }

    // His walk to a held post (a Hold, or a Watch while alarmed). The game's enemy brain walks a fighter to his home zone
    // only when a fight ends (enemy01 enters ReturnHome from Combat or Investigate, never from Idle), so with no target and
    // away from the post Kiln starts that walk (kiln.creatures' villager_return_to_post). A walk still under way to
    // the same post is left alone. Only retries wait. Arrival or a fight ends that walk even during the wait.
    private void MaybeReturnToPost(Entry f, WorldPosition post, long now, WorldPosition? current = null)
    {
        var e = f.V.Entity;
        WorldPosition at;
        if (current is { } p) at = p;
        else if (!_game.TryGetPosition(e, out at)) return;
        if (AtPost(at, post) || !_game.Target(e).IsNone)
        {
            ForgetReturn(f);
            return;
        }
        if (now < f.NextReturnMs) return;
        if (_game.Investigating(e))
        {
            ForgetReturn(f);
            f.NextReturnMs = now + PostReturnRetryMs;
            return;
        }
        var away = at.DistanceTo(post);
        var stalled = f.ReturnAway >= 0 && f.ReturnAway - away < PostReturnProgress;
        var lastWaitMs = f.ReturnWaitMs;
        f.ReturnWaitMs = stalled
            ? Math.Min(Math.Max(f.ReturnWaitMs, PostReturnRetryMs) * 2, PostReturnMaxRetryMs)
            : PostReturnRetryMs;
        f.ReturnStalls = stalled ? f.ReturnStalls + 1 : 0;
        if (stalled) NoteStall(f, post, away, f.ReturnAway - away, lastWaitMs, now);
        f.ReturnAway = away;
        _game.ReturnToPost(e, post);
        f.NextReturnMs = now + f.ReturnWaitMs;
    }

    // Since 0.2.0-dev.33.2 (a Hold whose villager stood still 16-20 m from his post): kiln.log says when a walk to the post
    // got him nowhere, with his path walker's word on it (TargetNotReachable or Stuck, and the grid's last path result), so a
    // report shows why. The 1st, 2nd, 4th, 8th... such walk of one order in a row: a post he never reaches costs a few lines.
    // A run starts again when an order is sent again or a target comes and goes, so a new run's lines wait StallNoteGapMs
    // after his last run's first line: a mod that sends its Hold every few seconds costs a line a minute, not one per send.
    private void NoteStall(Entry f, WorldPosition post, double away, double gain, long waitedMs, long now)
    {
        var n = f.ReturnStalls;
        if ((n & (n - 1)) != 0) return;
        if (n == 1)
        {
            f.StallRunLogged = now >= f.StallQuietUntilMs;
            if (f.StallRunLogged) f.StallQuietUntilMs = now + StallNoteGapMs;
        }
        if (!f.StallRunLogged) return;
        var walker = _game.Walker(f.V.Entity) ?? "his path walker's state is not readable on this build";
        var moved = gain >= 0 ? FormattableString.Invariant($"got him {gain:0.0} m nearer") : FormattableString.Invariant($"left him {-gain:0.0} m farther");
        var row = n > 1 ? FormattableString.Invariant($" ({n} such walks in a row)") : "";
        _game.Note(FormattableString.Invariant(
            $"villagers.combat: villager {f.V.Entity}: the walk to his post {post} {moved} in {waitedMs / 1000.0:0.#} s, {away:0.0} m from it ({walker}); next walk in {f.ReturnWaitMs / 1000.0:0.#} s{row}"));
    }

    // A reused entity still has a position. Forget only the generation that the walk saw.
    // Stand would change the brains of the replacement. Notify after the walk has detached.
    internal Action? ForgetWalkOrder(EntityId e, object generation)
    {
        if (!_all.TryGetValue(e, out var f) || !ReferenceEquals(f.OrderGeneration, generation)) return null;
        _all.Remove(e);
        IgnoreNone(f);
        _game.ForgetDowning(e);
        if (f.WorkerSkipped) _game.Worker(f.V, run: true);
        return () => _game.Post(new VillagerCombatChangedEvent(f.V, f.Mode, VillagerCombatMode.Civilian, null,
            VillagerCombatChange.Gone, f.Mod?.Info));
    }

    /// <summary>The fields of his enemy brain his fight order holds now under villager combat's owner
    /// (<see cref="GameVillagerCombat.Holds"/>); null without a fight order. A layer of another owner set on one of them now
    /// would sit on top of the order's (the last set is on top); on any other it stays under a later order's.</summary>
    internal IReadOnlyList<string>? OrderHolds(EntityId e)
    {
        Sync();
        return _all.TryGetValue(e, out var f) ? GameVillagerCombat.Holds(f.Order, f.Options, f.Mode == VillagerCombatMode.Fighting, LeashOf(f)) : null;
    }

    /// <summary>His order's arsenal set again (VillagerArsenals bound or unbound his own attacks and rules): false without a fight
    /// order, or when his style's moves cannot play now (his next order says why). A refusal is logged; his order stands.</summary>
    internal bool Rearm(EntityId e)
    {
        Sync();
        if (!_all.TryGetValue(e, out var f) || _game.Moves(e, f.Options.Style, out var arsenal) is not null) return false;
        try
        {
            _game.Arsenal(e, f.Options.Style, arsenal, f.Options.Range);
            return true;
        }
        catch (Exception ex) when (Refusal(ex))
        {
            _game.Warn($"villager {e}: his order's arsenal could not be set again ({ex.Message})");
            return false;
        }
    }

    /// <summary>Since 0.2.0-dev.33.3 (Villager.WalkTo): his order, mode and target now; null without a fight order.</summary>
    internal VillagerWalks.Fight? WalkView(EntityId e)
    {
        Sync();
        if (!_all.TryGetValue(e, out var f)) return null;
        var ready = f.Mode == VillagerCombatMode.Fighting && f.WorkerSkipped && f.BrainOn && f.WakeUntilMs == 0 &&
            (_game is not GameVillagerCombat || VillagerWalkDriver.FighterHere);
        return new VillagerWalks.Fight(f.Mode, f.Order, ready ? _game.Target(e) : EntityId.None, f.OrderGeneration, f.Mod, ready);
    }

    private static void ForgetReturn(Entry f)
    {
        f.NextReturnMs = 0;
        f.ReturnWaitMs = 0;
        f.ReturnAway = -1;
        f.ReturnStalls = 0;
        f.StallRunLogged = false;
    }

    internal static bool AtPost(WorldPosition at, WorldPosition post)
    {
        double dx = at.X - post.X, dz = at.Z - post.Z;
        return dx * dx + dz * dz <= PostReturnDistance * PostReturnDistance && Math.Abs(at.Y - post.Y) <= PostReturnHeight;
    }

    private bool HostileNear(WorldPosition post, double radius)
    {
        _hostiles ??= _game.Hostiles();
        foreach (var (_, at) in _hostiles)
            if (at.DistanceTo(post) <= radius) return true;
        return false;
    }
}
