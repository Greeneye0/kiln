// SPDX-License-Identifier: MIT
// Villager combat over the real game (since 0.2.0-dev.31.33): kiln.routines' hold that skips the worker (VillagerHolds),
// kiln.creatures' villager brain gate and the enemy brain's layers (Kiln's own owner, kiln.villagers:combat), kiln.combat's
// villager guard and downing driver (vc-body: VillagerGuard, VillagerDowning), and the capability villagers.combat.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The real game for <see cref="VillagerFights"/>.</summary>
internal sealed unsafe partial class GameVillagerCombat : IVillagerCombatGame
{
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    // Kiln's own owner of every layer a fight puts on a villager's enemy brain: a mod's own CreatureRef layers on him never
    // drop it, and Stand drops only it.
    internal static readonly Creatures.OwnerKey Owner = Creatures.OwnerKey.Named("kiln.villagers:combat");

    // the order's fields on his private Enemy01BehaviorState copy (kiln.creatures' copies: him alone)
    private const string GuardTarget = "guardSetup.targetDistance", GuardStart = "guardSetup.startDistance",
        HomeRadius = "homeZoneSetup.radius", Aggro = "combatCommitmentSetup.gain.inRange.range",
        HealthScale = "EnemyScaling.enemyLevelScaling.healthScaleFactor";
    // since 1.0: a Hold's leash, in his own EnemySettings (CreatureRef.SetLeash)
    private const string LeashPath = ChaseLeash.Component + "." + ChaseLeash.Field;
    // CreatureRef.Arsenal's field (Values: his style's arsenal; Range: its reach variant)
    private const string ArsenalPath = "EnemyArsenalReference.arsenal";

    /// <summary>The fields of his enemy brain this owner holds for <paramref name="order"/> with <paramref name="options"/>:
    /// what <see cref="Values"/> and <see cref="Range"/> wrote (kept until Stand) and, while he fights
    /// (<paramref name="fighting"/>), what <see cref="Escort"/> or <see cref="Post"/> wrote (<see cref="StopOrders"/> drops
    /// those when he calms down or goes down). Bare paths of Enemy01BehaviorState, or a component's qualified one.</summary>
    internal static IReadOnlyList<string> Holds(VillagerFightOrder order, VillagerFightOptions options, bool fighting, double? leash = null)
    {
        var held = new List<string> { ArsenalPath };
        if (options.HealthFactor != 1) held.Add(HealthScale);
        if (options.Range != null) held.AddRange(VillagerRanged.Paths);
        if (!fighting) return held;
        switch (order)
        {
            case VillagerFightOrder.Escort:
                held.Add(GuardTarget);
                held.Add(GuardStart);
                break;
            case VillagerFightOrder.Hold or VillagerFightOrder.Watch:
                held.Add(HomeRadius);
                held.Add(Aggro);
                if (VillagerFights.Limits(leash ?? (order as VillagerFightOrder.Hold)?.Leash ?? double.PositiveInfinity)) held.Add(LeashPath);
                break;
        }
        return held;
    }

    // enemy01's ReturnHome (server 41bef0566 0x13b912 / client 598f0973 0x37e2e2) copies his template's homeZoneSetup.radius
    // into DynamicPathWalker.maxArriveTargetDistance every update: the walk home ends that far from the end of its path. Its
    // only other reader is the IsTargetInHomeZoneConstraint (0x11ffff), which no arsenal of the game uses. The chase
    // leash is another field (GameVillagerCombat.Leash.cs). Before 0.2.0-dev.33 the post's radius was the order's Leash, so a
    // walk back stopped Leash m short of the post.
    // kiln-game-value: not a game value: Kiln sets this arrival radius for its own posts, inside the return retry tolerance.
    internal const double PostArriveRadius = 1.5;

    private static bool _downingHooked;

    public GameVillagerCombat()
    {
        // kiln.combat's downing driver tells villager combat (VillagerDowned.cs)
        if (_downingHooked) return;
        _downingHooked = true;
        VillagerDowning.Started += d => VillagerCombat.Fights.OnDowned(d.Villager, d.Attacker);
        VillagerDowning.Ended += (d, outcome) => VillagerCombat.Fights.OnUp(d.Villager, outcome);
    }

    public long NowMs => Clock.ElapsedMilliseconds;
    public long Session => Lifecycle.ServerSession;

    public string? Unavailable() => VillagerCombatCaps.Report();

    public bool HasBody(EntityId v) =>
        !v.IsNone && World.Has(v, "DynamicActiveNpcState") && World.Has(v, "DynamicEnemy01BehaviorState");

    public VillagerState StateOf(EntityId v) =>
        World.TryRead<byte>(v, "DynamicActiveNpcState", out var s) ? (VillagerState)s : VillagerState.Invalid;

    public bool TryGetPosition(EntityId e, out WorldPosition p) => World.TryGetPosition(e, out p);

    public bool IsPlayerHere(EntityId p) => p.IsPlayer && World.TryGetPosition(p, out _);

    public int? PlayerLevel(EntityId p)
    {
        try { return PlayerStates.Read(p)?.Level; }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { return null; }
    }

    public bool Alive(EntityId e) => World.Exists(e) && (!Kiln.Combat.TryGetHealth(e, out var h) || (!h.Dead && h.Current > 0));

    public IReadOnlyList<(EntityId Entity, WorldPosition At)> Hostiles()
    {
        var r = new List<(EntityId, WorldPosition)>();
        foreach (var e in World.Find("DynamicEnemy01BehaviorState"))
        {
            if (World.Has(e, "DynamicActiveNpcState") || !World.TryGetPosition(e, out var at)) continue;  // villagers are no foes
            Faction f;
            try { f = Creatures.Of(e).Faction; }
            catch (Exception ex) when (ex is NotSupportedException or KeyNotFoundException or InvalidOperationException) { continue; }
            if (!Hostile(f) || !Alive(e)) continue;
            r.Add((e, at));
        }
        return r;
    }

    // Hostile to the players' side (NpcRuntime.Hostile's rule: the environment is no one's foe)
    internal static bool Hostile(Faction f) =>
        f is not (Faction.Environment or Faction.Player or Faction.AutomatedPlayer or Faction.PlayerAlly or Faction.FarmAnimal or Faction.Wildlife);

    public void EndKilnCommands(Villager v)
    {
        Villagers.StopFollow(v.Entity);  // a Follow or a Stay
        Villagers.Holds.End(v.Entity);   // a HoldAt
    }

    public void GoTo(Villager v, WorldPosition at) => Villagers.Send(1, v.NpcId, at, 0);

    public bool Worker(Villager v, bool run)
    {
        if (run)
        {
            Villagers.Holds.Drop(v.Entity, VillagerHolds.ForFight);
            return true;
        }
        Villagers.Holds.Retain(v.Entity, v.NpcId, VillagerHolds.ForFight);
        if (Villagers.Holds.SkipsWorker(v.Entity)) return true;
        Villagers.Holds.Drop(v.Entity, VillagerHolds.ForFight);  // refused: no fight reason left behind
        return false;
    }

    public bool Brain(EntityId v, bool on) => VillagerBrainsNative.Set(Owner.Native, v, on);

    public bool Guard(EntityId v, VillagerCombatMode mode, bool targetable) =>
        VillagerGuard.SetMode(v, (uint)mode, targetable && mode == VillagerCombatMode.Fighting) == VillagerGuard.Ok;

    public void Downing(EntityId v, VillagerDownedPolicy policy, bool targetable)
    {
        VillagerDowning.SetPolicy(v, policy);
        VillagerDowning.Fighting(v, targetable);
    }

    public bool ReleaseDowning(EntityId v) => VillagerDowning.Release(v);

    public void ForgetDowning(EntityId v) => VillagerDowning.Forget(v);

    private static CreatureRef Ref(EntityId v) => Creatures.Of(v).As(Owner);

    public string? Moves(VillagerFightStyle style, out Guid arsenal)
    {
        arsenal = Guid.Empty;
        try
        {
            if (VillagerCombat.StyleWhyNot(style) is { } why) return why;
            arsenal = VillagerCombat.StyleArsenal(style);  // written on the first ask in this process
            return null;
        }
        catch (Exception ex) when (VillagerFights.Refusal(ex))
        {
            return ex.Message;  // the arsenal writer refused: the order is refused with its words
        }
    }

    // Health: the game's enemy_scaling (server 27235125 0x131a10 / client 27234833 0x3743e0) passes his EnemyScaling's
    // enemyLevelScaling.healthScaleFactor (+0x1c, times the player-count factor) to MaxHealth, which multiplies the level's
    // health by it last; enemy_scaling writes Health_Max_Base and scales Health proportionally when prevLastLevel != 0. It
    // reads EnemyScaling through his template slot (the program's template list), so his private copy is his alone, and
    // skips when neither lastTargets nor lastLevel changed. kiln.creatures invalidates DynamicEnemyScaling.lastLevel (with a
    // non-zero sentinel) when an EnemyScaling edit changes what he reads, so same-level HealthFactor changes, resets to 1.0,
    // and Stand -> Fight rescale on the next step without healing to full; the reset and set of an unchanged factor here
    // re-scale nothing (a re-run at the same base would undo a Combat.RaiseMaxHealth raise).
    public void Values(EntityId v, int level, double healthFactor, double damageFactor, VillagerFightStyle style, Guid arsenal)
    {
        var c = Ref(v);
        c.Arsenal = arsenal;  // his style's moves (VillagerMoves): never his body's own arsenal (ArsenalPath)
        c.DamageFactor = (float)damageFactor;
        c.Ai.Reset(HealthScale);  // his body's own factor, then this fight's
        if (healthFactor != 1)
        {
            var own = c.Ai.GetNumber(HealthScale);
            c.Ai.Set(HealthScale, own * healthFactor);
        }
        c.Level = level;  // last: a changed level re-scales his health on the next enemy_scaling step
    }

    public void Combat(EntityId v, bool on)
    {
        var c = Ref(v);
        if (on) c.Features.Enable(EnemyFeatures.Combat);
        else c.ResetField(CreaturesNative.FeaturesOn, 0);
    }

    public void Escort(EntityId v, EntityId player, double distance, double catchUp)
    {
        var c = Ref(v);
        c.Ai.Set(GuardTarget, distance);
        c.Ai.Set(GuardStart, distance + 4);
        c.Command.Guard(player, new GuardOptions { CatchUpDistance = catchUp, StuckSeconds = catchUp > 0 ? 4 : 0 });
    }

    public void Post(EntityId v, WorldPosition post, double radius, double leash)
    {
        var c = Ref(v);
        c.Home = post;  // his enemy brain's home zone (never his villager home: enemy01 never writes ActiveNpcStateSaved)
        c.Ai.Set(HomeRadius, PostArriveRadius);
        c.Ai.Set(Aggro, radius);
        if (VillagerFights.Limits(leash)) Leash(c, leash);
    }

    public void ReturnToPost(EntityId v, WorldPosition post) => VillagerPostNative.ReturnToPost(Owner.Native, v, post);

    public string? Walker(EntityId v) => WalkerWord.Of(v);

    public bool Investigating(EntityId v)
    {
        try { return Creatures.Of(v).State == EnemyState.Investigate; }
        catch (Exception ex) when (ex is NotSupportedException or KeyNotFoundException or InvalidOperationException or KilnUnavailableException) { return false; }
    }

    public void Attack(EntityId v, EntityId target) => Ref(v).PreferTarget(target, 6, 5000);

    public void StopOrders(EntityId v)
    {
        VillagerPostNative.Clear(Owner.Native, v);
        if (!World.Exists(v)) return;
        var c = Ref(v);
        if (Guarding.Orders.TryGetValue(v, out var g) && g.Owner == Owner) c.Command.StopGuarding(g.Target);
        c.ReleaseTarget();
        c.ResetField(CreaturesNative.Home, 0);
        c.ResetField(CreaturesNative.Leash, 0);
        foreach (var path in new[] { GuardTarget, GuardStart, HomeRadius, Aggro }) c.Ai.Reset(path);
    }

    public void DownedPose(EntityId v, VillagerDownedPose pose)
    {
        if (pose == VillagerDownedPose.None)
        {
            VillagerAnimStateNative.Clear(Owner.Native, v);
            return;
        }
        var (fall, idle) = VillagerDownedPoses.Resolve();
        var stateId = pose == VillagerDownedPose.Fall
            ? (fall != 0 ? fall : idle)
            : (idle != 0 ? idle : fall);
        if (stateId == 0) return;
        var retrigger = pose == VillagerDownedPose.Fall && fall != 0;
        VillagerAnimStateNative.Set(Owner.Native, v, stateId, retrigger);
    }

    public void Clear(EntityId v)
    {
        if (World.Exists(v)) Ref(v).Reset();
    }

    public (int Current, int Max)? Health(EntityId v) => Kiln.Combat.TryGetHealth(v, out var h) ? (h.Current, h.Max) : null;

    public void SetHealth(EntityId v, int value) => Kiln.Combat.SetHealth(v, value);

    public EntityId Target(EntityId v)
    {
        try { return Creatures.Of(v).Target; }
        catch (Exception ex) when (ex is NotSupportedException or KeyNotFoundException or InvalidOperationException) { return EntityId.None; }
    }

    public int Level(EntityId v)
    {
        try { return Creatures.Of(v).Level; }
        catch (Exception ex) when (ex is NotSupportedException or KeyNotFoundException or InvalidOperationException) { return 0; }
    }

    public void WhenRetired(ModContext mod, Action retired) => mod.Retiring += retired;

    public bool Listening(Type eventType) => Events.HasSubscribers(eventType);

    // the calling mod's own forget (its owner holds the claim): VillagerCombat.ClearTarget runs in the mod's call
    public void Forget(EntityId v, EntityId target) => Creatures.Of(v).ForgetTarget(target);

    public void Post(KilnEvent e)
    {
        if (Events.HasSubscribers(e.GetType())) Events.Post(e);
    }

    public void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: villager combat: " + text);

    public void Note(string text) => Backend.Current.Log(0, LogLevel.Info, "Kiln.Creatures: " + text);
}

/// <summary>kiln.creatures' villager brain members (kiln_creatures.h, since 0.2.0-dev.31.33).</summary>
internal static unsafe class VillagerBrainsNative
{
    public const uint Off = 0, Waiting = 1, Pending = 2, Active = 3, Failed = 4;  // KILN_VILLAGER_BRAINS_*

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, State, Villagers, On;
        public ulong Slices, VillagerSlices, UnknownSlices, StageWrites, PreWrites;
        public fixed byte Detail[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public CreaturesNative.Table Base;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> VillagerBrain;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    private static Table* T
    {
        get
        {
            var t = (Table*)CreaturesNative.T;
            return t != null && t->Base.Header.Size >= (uint)sizeof(Table) && t->VillagerBrain != null && t->GetStatus != null ? t : null;
        }
    }

    public static bool Here => T != null;

    public static bool Set(ulong owner, EntityId v, bool on)
    {
        var t = T;
        return t != null && t->VillagerBrain(owner, v.Value, on ? 1u : 0u) == CreaturesNative.Ok;
    }

    public static (uint State, string Detail)? Read()
    {
        var t = T;
        if (t == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        if (t->GetStatus(&s) != CreaturesNative.Ok) return null;
        return (s.State, CreaturesNative.Text(s.Detail, 160));
    }
}

/// <summary>Resolves the downed animation state ids from kiln.playeranim's live graph (no hardcoded hashes) and
/// verifies that the served merged villager graph enters each id.</summary>
internal static class VillagerDownedPoses
{
    private static readonly object Gate = new();
    private static bool _cached;
    private static uint _fall, _idle;

    // Seams for tests (mirror VillagerMoves).
    internal static Func<PlayerAnimGraphState> Graph = () => PlayerAnimStates.VillagerGraph;
    internal static Func<string, IReadOnlyList<PlayerAnimGameState>> Find = PlayerAnimStates.FindGameStates;
    internal static Func<uint, bool> Enters = PlayerAnimStates.VillagerEnters;

    internal static (uint Fall, uint Idle) Resolve()
    {
        if (Graph() != PlayerAnimGraphState.Merged) return (0, 0);
        lock (Gate)
        {
            if (_cached) return (_fall, _idle);
            var fall = FirstEntered("SM_Main/Die_FullBody");
            var idle = FirstEntered("SM_Die_Idle_Fullbody/Death_Loop");
            if (idle == 0) idle = FirstEntered("SM_Main/Die_Idle_Fullbody");
            if (fall != 0 || idle != 0)
            {
                _fall = fall;
                _idle = idle;
                _cached = true;
            }
            return (fall, idle);
        }
    }

    private static uint FirstEntered(string name)
    {
        foreach (var s in Find(name))
            foreach (var id in s.Ids)
                if (id != 0 && Enters(id)) return id;
        return 0;
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            _cached = false;
            _fall = 0;
            _idle = 0;
        }
    }
}

/// <summary>kiln.creatures' animation state hold members (kiln_creatures.h, appended after calm_ready).</summary>
internal static unsafe class VillagerAnimStateNative
{
    public const uint Retrigger = 1u << 0;  // KILN_ANIM_STATE_RETRIGGER

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, State, Held, Reserved;
        public ulong Slices, Writes, Retriggers;
        public fixed byte Detail[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public CreaturesNative.Table Base;  // 0..319
        public void* VillagerBrain;         // 320
        public void* VillagerBrainsStatus;  // 328
        public void* GateSet;               // 336
        public void* GateBelow;             // 344
        public void* NpcMotion;             // 352
        public delegate* unmanaged[Cdecl]<ulong, uint, CreaturesNative.Vec3, int> NpcGoTo; // 360
        public delegate* unmanaged[Cdecl]<ulong, uint, int> NpcGoToDrop;                   // 368
        public void* Calm;                  // 376
        public void* CalmReady;             // 384
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, int> AnimStateSet;   // 392
        public delegate* unmanaged[Cdecl]<uint, uint*, int> AnimStateGet;               // 400
        public delegate* unmanaged[Cdecl]<Status*, int> AnimStateStatus;                // 408
    }

    private static Table* T
    {
        get
        {
            var t = (Table*)CreaturesNative.T;
            return t != null && t->Base.Header.Size >= (uint)sizeof(Table) && t->AnimStateSet != null ? t : null;
        }
    }

    public static bool Here => T != null;

    public static bool Set(ulong owner, EntityId entity, uint stateId, bool retrigger)
    {
        var t = T;
        return t != null && t->AnimStateSet(owner, entity.Value, stateId, retrigger ? Retrigger : 0u) == CreaturesNative.Ok;
    }

    public static bool Clear(ulong owner, EntityId entity)
    {
        var t = T;
        return t != null && t->AnimStateSet(owner, entity.Value, 0u, 0u) == CreaturesNative.Ok;
    }
}

/// <summary>A villager's path walker's word on its last walk, for kiln.log (since 0.2.0-dev.33.2): DynamicPathWalker's
/// <c>state</c> and <c>lastPathfindingResult</c>, read at the offsets and named with the values of the running build's own
/// reflection (kiln.types), never a number of Kiln's. Null when kiln.types or a field is missing.</summary>
internal static class WalkerWord
{
    private static bool _tried;
    private static int _state = -1, _result = -1;
    private static GameType? _stateType, _resultType;

    internal static string? Of(EntityId v)
    {
        if (!_tried && GameTypes.Available)  // kiln.types loads after some services: ask again until it is here
        {
            _tried = true;
            try
            {
                if (GameTypes.Find("keen::ecs::DynamicPathWalker") is { } w)
                {
                    if (w.Resolved.Field("state") is { } s && s.Type.Resolved.Size == 1) (_state, _stateType) = (s.Offset, s.Type.Resolved);
                    if (w.Resolved.Field("lastPathfindingResult") is { } r && r.Type.Resolved.Size == 1) (_result, _resultType) = (r.Offset, r.Type.Resolved);
                }
            }
            catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { }
        }
        if (_state < 0) return null;
        Span<byte> b = stackalloc byte[1];
        if (!World.TryReadAt(v, "DynamicPathWalker", _state, b)) return null;
        var text = "path walker " + Name(_stateType, b[0]);
        if (_result >= 0 && World.TryReadAt(v, "DynamicPathWalker", _result, b)) text += ", last path result " + Name(_resultType, b[0]);
        return text;
    }

    private static string Name(GameType? e, byte value)
    {
        foreach (var (name, v) in e?.EnumValues ?? []) if (v == value) return name;
        return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>kiln.creatures' villager_return_to_post (kiln_creatures.h, appended after anim_state_status): starts his enemy
/// brain's walk home to a post; a null post ends that walk (an order that no longer holds the post).</summary>
internal static unsafe class VillagerPostNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public VillagerAnimStateNative.Table Base;  // 0..415
        public delegate* unmanaged[Cdecl]<ulong, uint, CreaturesNative.Vec3*, int> VillagerReturnToPost;  // 416
    }

    private static Table* T
    {
        get
        {
            var t = (Table*)CreaturesNative.T;
            return t != null && t->Base.Base.Header.Size >= (uint)sizeof(Table) && t->VillagerReturnToPost != null ? t : null;
        }
    }

    public static bool Here => T != null;

    public static bool ReturnToPost(ulong owner, EntityId entity, WorldPosition post)
    {
        var t = T;
        if (t == null) return false;
        var v = new CreaturesNative.Vec3 { X = post.X, Y = post.Y, Z = post.Z };
        return t->VillagerReturnToPost(owner, entity.Value, &v) == CreaturesNative.Ok;
    }

    public static bool Clear(ulong owner, EntityId entity)
    {
        var t = T;
        return t != null && t->VillagerReturnToPost(owner, entity.Value, null) == CreaturesNative.Ok;
    }
}

/// <summary>kiln.creatures' target_forget (kiln_creatures.h, appended after villager_return_to_post, since 0.2.0-dev.33.2):
/// a creature forgets one target. A kiln.creatures from before it has a shorter table: <see cref="Here"/> is false.</summary>
internal static unsafe class TargetForgetNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public VillagerPostNative.Table Base;  // 0..423
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> TargetForget;  // 424
    }

    internal static Table* T
    {
        get
        {
            var t = (Table*)CreaturesNative.T;
            return t != null && t->Base.Base.Base.Header.Size >= (uint)sizeof(Table) && t->TargetForget != null ? t : null;
        }
    }

    public static bool Here => T != null;
}

/// <summary>The row <c>villagers.combat</c>: the villager death guard (kiln.combat), the villager brain gate
/// (kiln.creatures) and the worker skip (kiln.routines) are here, and this start made villager combat bodies.</summary>
internal static unsafe class VillagerCombatCaps
{
    /// <summary>The four checks, in the order the row asks them; the first that refuses is the row's reason. Their names are
    /// kiln.log's (<see cref="VillagerCombatLog"/>). Since 0.2.0-dev.32.3.</summary>
    internal const string GuardCheck = "death guard (kiln.combat)", WorkerCheck = "worker skip (kiln.routines)",
        GateCheck = "brain gate (kiln.creatures)", GateStateCheck = "brain gate state (kiln.creatures)";

    /// <summary>One check: <paramref name="Why"/> is empty when it passes, else its refusal with the row's
    /// <paramref name="Reason"/>. Since 0.2.0-dev.32.3.</summary>
    internal readonly record struct Check(string Name, CapabilityReason Reason, string Why)
    {
        public bool Ok => Why.Length == 0;
    }

    // Since 0.2.0-dev.32.3 (review-vcf): the periodic refresh and an order/Available read share this whole operation.
    // Serializing only the log or registry writes lets an older status read publish after a newer one and revert the row.
    private static readonly object ReportGate = new();

    // kiln.log's "villagers.combat:" lines, when a check's refusal or the row changes (any thread: Report is)
    private static readonly VillagerCombatLog Log = new(static (level, text) => Backend.Current.Log(0, level, text));

    /// <summary>Reports the row (ServiceCaps.Report writes it once per registry binding and change); null when it is on,
    /// else why. Since 0.2.0-dev.31.34 without a change cache of its own: that one kept the row out of every later
    /// binding. Since 0.2.0-dev.32.3 kiln.log says why it is off whenever that changes (LL #52).</summary>
    public static string? Report()
    {
        lock (ReportGate)
        {
            var checks = Checks(VillagerGuard.Why(), VillagerGuard.T != null, HoldsNative.Flags(), VillagerBrainsNative.Read(), Lifecycle.ServerSession);
            var (state, reason, text) = Decide(checks);
            ServiceCaps.Report(VillagerCombat.Capability, state, reason, text);
            Log.Tell(checks, state, reason, text, Side());
            return state == CapabilityState.Available ? null : text;
        }
    }

    // The current world side, for kiln.log only: ServerSession counts past worlds (and the client's initial mod load).
    private static string Side()
    {
        var t = WorldNative.T;
        var world = t != null && t->ServerWorld != null && t->ServerWorld() != 0;
        return (Mods.Side, world) switch
        {
            (ModSide.Client, true) => "self-hosted world",
            (ModSide.Client, false) => "client without a server world",
            (_, true) => "dedicated server",
            _ => "dedicated server, no world yet",
        };
    }

    /// <summary>The four checks over what the services say (every one asked, so kiln.log names each refusal):
    /// <paramref name="guardWhy"/> VillagerGuard.Why, <paramref name="guardTable"/> kiln.combat.villagers is here,
    /// <paramref name="holdFlags"/> kiln.routines' hold flags, <paramref name="brain"/> the brain gate's status (null: an
    /// older kiln.creatures), <paramref name="serverSession"/> the server world in this process (0: none).</summary>
    internal static Check[] Checks(string guardWhy, bool guardTable, uint holdFlags, (uint State, string Detail)? brain, long serverSession) =>
    [
        new(GuardCheck, guardTable ? CapabilityReason.Policy : CapabilityReason.ServiceMissing, guardWhy),
        new(WorkerCheck, CapabilityReason.ServiceOlder, (holdFlags & VillagerHolds.SkipWorker) != 0 ? ""
            : "kiln.routines cannot skip a villager's worker (0.2.0-dev.31.33 or later, with routines.decisions on)"),
        new(GateCheck, CapabilityReason.ServiceOlder, brain is not null ? "" : "kiln.creatures has no villager brain gate (0.2.0-dev.31.33 or later)"),
        new(GateStateCheck, CapabilityReason.Faulted,
            brain is { } b && b.State is VillagerBrainsNative.Failed or VillagerBrainsNative.Off && serverSession != 0
                ? "the villager brain gate is off: " + b.Detail : ""),
    ];

    /// <summary>The row: the first check that refuses, else on.</summary>
    internal static (CapabilityState State, CapabilityReason Reason, string Text) Decide(IReadOnlyList<Check> checks)
    {
        foreach (var c in checks)
            if (!c.Ok) return (CapabilityState.Unavailable, c.Reason, c.Why);
        return (CapabilityState.Available, CapabilityReason.None,
            "villagers with a combat body fight on a mod's order (the death guard, the brain gate and the worker skip are here)");
    }
}

/// <summary>Started by Kiln at its first service tick (ServiceTick.AutoStart; since 0.2.0-dev.32.3, Living Legends #52): the
/// row <c>villagers.combat</c> is there from the start, also when no mod has used Kiln.Creatures yet (before, it came at
/// Kiln.Creatures' first use, so a world whose mods only asked the row had none), and it follows the death guard, the brain
/// gate and the worker skip every 25 steps (the brain gate's state changes after the start: kiln.world applies its stage in a
/// later Pre). An order reports it at once as before. It also registers Kiln's built-in <c>/creature</c> admin command.</summary>
internal static class VillagerCombatStartup
{
    internal static readonly ServiceCapRows Rows = new(VillagerCombat.Capability, static () =>
    {
        VillagerCombatCaps.Report();
        HoldsNative.Report();
        VillagerWalks.Report();  // publish before first use, and follow the brain gate through hosted world changes
    }, everySteps: 25);

    static VillagerCombatStartup()
    {
        Rows.Ensure();
        CreatureAdminCommands.Start();
    }
}

/// <summary>kiln.log's <c>villagers.combat:</c> lines (since 0.2.0-dev.32.3, LL #52): a check's refusal when it starts or
/// its reason changes, its "ok" when it passes again, and the row's verdict when it changes; nothing for a state already
/// said, so a mod asking <see cref="VillagerCombat.Available"/> every step writes nothing more. A warning when the start has
/// bodies (the death guard passes) and a later check refuses; else Info (a start without bodies is no fault). Any thread.</summary>
internal sealed class VillagerCombatLog(Action<LogLevel, string> write)
{
    private readonly Dictionary<string, string> _said = [];  // check name ("" the row) -> its last line
    private readonly object _gate = new();

    /// <summary>Writes the lines that changed; their count.</summary>
    public int Tell(IReadOnlyList<VillagerCombatCaps.Check> checks, CapabilityState state, CapabilityReason reason, string text, string side)
    {
        var lines = new List<(LogLevel, string)>();
        lock (_gate)
        {
            var bodies = checks.Count > 0 && checks[0].Ok;
            for (var i = 0; i < checks.Count; i++)
            {
                var c = checks[i];
                var line = c.Ok ? $"villagers.combat: {c.Name}: ok" : $"villagers.combat: {c.Name}: refuses: {c.Why}";
                // a check that never refused says nothing for its "ok"
                if (c.Ok && !_said.ContainsKey(c.Name)) continue;
                if (Said(c.Name, line)) continue;
                lines.Add((!c.Ok && bodies && i > 0 ? LogLevel.Warn : LogLevel.Info, line));
            }
            var at = "row";
            foreach (var c in checks)
                if (!c.Ok)
                {
                    at = c.Name;
                    break;
                }
            var verdict = state == CapabilityState.Available
                ? $"villagers.combat: on ({side}): {text}"
                : $"villagers.combat: off ({side}; {reason} at the {at}): {text}";
            if (!Said("", verdict))
                lines.Add((state != CapabilityState.Available && bodies ? LogLevel.Warn : LogLevel.Info, verdict));
            // Keep emission in the cache's order: a slower report must not write an old verdict after a newer one.
            foreach (var (level, line) in lines) write(level, line);
            return lines.Count;
        }
    }

    // True when this line is the one last said for the key, else it becomes that line
    private bool Said(string key, string line)
    {
        if (_said.TryGetValue(key, out var last) && last == line) return true;
        _said[key] = line;
        return false;
    }
}
