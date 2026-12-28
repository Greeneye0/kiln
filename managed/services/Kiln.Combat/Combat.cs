// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>An entity's health (engine health points).</summary>
/// <param name="Current">Health points now.</param>
/// <param name="Max">The computed maximum.</param>
/// <param name="Dead">The game's dead state (Actor state 7, read through the game's own state test) as its death check
/// leaves it at the next step: that check marks an actor dead while Health is below 1 and alive again once Health is
/// 1 or more. So a heal or <see cref="Combat.SetHealth"/> that revives a dead entity reads back alive at once, and
/// <c>SetHealth(e, 0)</c> reads back dead (dying), although the game flips its mark one step later. False without an
/// Actor.</param>
/// <param name="HasActor">The entity has an Actor (creatures, players, NPCs).</param>
/// <param name="Invulnerable">Kiln god mode is on for it.</param>
public readonly record struct Health(int Current, int Max, bool Dead, bool HasActor, bool Invulnerable)
{
    /// <summary>Current health as a fraction of the maximum (0 when the maximum is 0 or less).</summary>
    public double Fraction => Max > 0 ? (double)Current / Max : 0;
    /// <summary>The health as <c>current/max</c>, followed by <c>dead</c> and <c>god</c> when they apply.</summary>
    public override string ToString() => $"{Current}/{Max}{(Dead ? " dead" : "")}{(Invulnerable ? " god" : "")}";
}

/// <summary>Options for <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/>; a hit with a damage kind (<see cref="Combat.DamageOfKind"/>) takes only
/// <see cref="Reaction"/>, <see cref="PushBack"/>, <see cref="Blockable"/> and <see cref="BlockFrom"/>.</summary>
public sealed record DamageOptions
{
    /// <summary>Options with every setting at its default.</summary>
    public static readonly DamageOptions Default = new();

    /// <summary>Stagger of the target (none by default).</summary>
    public HitReaction Reaction { get; init; } = HitReaction.None;
    /// <summary>Push-back force 0..255.</summary>
    public byte PushBack { get; init; }
    /// <summary>Threat for enemy AI (the game's own hits use about 1).</summary>
    public float Aggro { get; init; } = 1f;
    /// <summary>The hit interrupts the target's current action.</summary>
    public bool ForceInterrupt { get; init; }
    /// <summary>No HitEvent: health changes, but no reaction, no damage number for clients, no kill credit for this hit
    /// (a player who hit the target before keeps the credit; see <see cref="NoCredit"/>).</summary>
    public bool Silent { get; init; }
    /// <summary>Clears the target's credit before the hit. The game gives a kill's XP (and kill credit) to the last player
    /// who hit the target, whoever lands the killing blow; with no attacker and this option, a kill credits nobody.</summary>
    public bool NoCredit { get; init; }
    /// <summary>The direct source entity (weapon, projectile); default: the attacker.</summary>
    public EntityId Source { get; init; }
    /// <summary>Treat the hit like one the engine produced: no synchronous <see cref="EntityHurtEvent"/>; it is held and
    /// reported in the next Pre like game hits (when anything subscribes to EntityHurtEvent).</summary>
    public bool AsGameHit { get; init; }

    /// <summary>Whether a guard counts against a hit of a damage kind (<see cref="Combat.DamageOfKind"/>), since 0.2.0-dev.33.31.
    /// The guard is the game's own: a player or creature that holds its guard towards where the blow comes from loses stamina
    /// instead of health, as against an enemy's blow, and the answer says so (<see cref="HitResult.Blocked"/>).
    /// <c>true</c>: the hit is a melee blow that a guard can block, from the attacker, or from <see cref="BlockFrom"/>.
    /// <c>false</c>: no guard stops it. <c>null</c>, the default, leaves the hit as it was before: the game checks a guard against
    /// the attacker for it too, and a hit the guard took is <see cref="HitState.Dropped"/>. A hit without a damage kind passes no
    /// guard check: <c>true</c> is refused there.</summary>
    public bool? Blockable { get; init; }

    /// <summary>The place a blockable hit comes from, when that is not where the attacker stands (a tail coming over the head),
    /// or when there is no attacker: the game takes the guard's direction and the push-back from it. The guard check looks only at
    /// its direction from the target seen from above, so name a place to the side the blow comes from: one straight above has no
    /// direction, and no guard counts. Only with <see cref="Blockable"/> true. Since 0.2.0-dev.33.31.</summary>
    public WorldPosition? BlockFrom { get; init; }
}

/// <summary>Where a hit made by <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/>, <see cref="Combat.DamageOfKind"/> or
/// <see cref="Combat.Kill"/> stands.</summary>
public enum HitState
{
    /// <summary>Waiting for the engine's next hit conclusion (or held for EntityHurtEvent handlers).</summary>
    Pending = 0,
    /// <summary>The engine applied it to the target.</summary>
    Applied = 2,
    /// <summary>Never applied: canceled by a handler, the target is invulnerable or gone, the engine skipped it.</summary>
    Dropped = 3,
}

/// <summary>Outcome of one <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/>, <see cref="Combat.DamageOfKind"/> or
/// <see cref="Combat.Kill"/> hit. A hit the game did not apply (<see cref="HitState.Dropped"/>) is the game's refusal:
/// <see cref="Ok"/> false with <see cref="Reason"/>.</summary>
/// <param name="State">Whether the hit is still waiting, was applied or was dropped.</param>
/// <param name="Target">The entity the hit was aimed at.</param>
/// <param name="Amount">The damage the hit asked for, after any <see cref="EntityHurtEvent"/> handler changed it. For a kill it is the target's health at the time (at least 1).</param>
/// <param name="HealthBefore">The target's health before the hit; -1 when it could not be read.</param>
/// <param name="HealthAfter">The target's health after the hit; -1 when it could not be read.</param>
/// <param name="KillingBlow">The hit took the target from above 0 health to 0 or below.</param>
/// <param name="Steps">How many sim steps passed from the request until the hit reached its state.</param>
public sealed record HitResult(HitState State, EntityId Target, int Amount, int HealthBefore, int HealthAfter,
    bool KillingBlow, int Steps) : IKilnResult
{
    /// <summary>What the game says happened to a hit of a damage kind (<see cref="Combat.DamageOfKind"/>): the flags of its
    /// <see cref="EntityDamagedEvent"/>, or <see cref="HitFlags.Blocked"/> alone for a hit the target's guard took, which changes no
    /// health and has no such event. <see cref="HitFlags.None"/> for hits without a damage kind, kills and dropped hits.
    /// Since 0.2.0-dev.33.31.</summary>
    public HitFlags Flags { get; init; }

    /// <summary>The target's guard took the hit (<see cref="HitFlags.Blocked"/>): it cost stamina and no health. Such a hit is
    /// <see cref="HitState.Applied"/> when it asked for the guard (<see cref="DamageOptions.Blockable"/> true), else
    /// <see cref="HitState.Dropped"/>, as before 33.31. A parry is no answer to a hit: in the game it is something a player does to
    /// an attacker. Since 0.2.0-dev.33.31.</summary>
    public bool Blocked => (Flags & HitFlags.Blocked) != 0;

    /// <summary>True when the engine applied the hit to the target (<see cref="HitState.Applied"/>).</summary>
    public bool Applied => State == HitState.Applied;

    /// <summary>The engine applied the hit (<see cref="Applied"/>). Since 0.2.0-dev.27.</summary>
    public bool Ok => Applied;

    /// <summary>Why the hit was not applied; null when it was. Since 0.2.0-dev.27.</summary>
    public string? Reason => State switch
    {
        HitState.Applied => null,
        HitState.Pending => "pending: the engine has not concluded the hit yet",
        _ when Blocked => "dropped: the target's guard took the hit",
        _ => "dropped: canceled by a handler, the target is invulnerable or gone, or the engine skipped it",
    };
    /// <summary>A short description for logs: the target, the health before and after, and how many steps it took; or the hit's state when it was not applied.</summary>
    public override string ToString() => Applied
        ? $"hit {Target}: {HealthBefore} -> {HealthAfter}{(Blocked ? " (blocked)" : "")}{(KillingBlow ? " (killing blow)" : "")} after {Steps} step(s)"
        : $"hit {Target} {State}{(Blocked ? " (blocked)" : "")}";
}

/// <summary>Counters of kiln.combat (diagnostics).</summary>
/// <param name="Health">Health reads and writes work on this build.</param>
/// <param name="Hits">Damage and kill hits and the hit hooks work on this build.</param>
/// <param name="Deaths">Death events work on this build.</param>
/// <param name="Holding">Hits are being held for the listener right now (see <see cref="EntityHurtEvent"/>).</param>
/// <param name="Interest">The mask of event kinds the listener asked for.</param>
/// <param name="HitsSeen">Hits the engine produced that kiln.combat saw.</param>
/// <param name="HitsHeld">Hits held for one step for the listener.</param>
/// <param name="HitsReleased">Held hits let go to apply.</param>
/// <param name="HitsCanceled">Held hits that handlers canceled.</param>
/// <param name="HitsModified">Held hits whose amount a handler changed.</param>
/// <param name="KilnHits">Hits from <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> and <see cref="Combat.Kill"/> that
/// were applied (a hit of <see cref="Combat.DamageOfKind"/> is a game hit, not counted here).</param>
/// <param name="GodBlocked">Hits dropped because the target was invulnerable.</param>
/// <param name="GodRestored">Other health losses that god mode took back.</param>
/// <param name="DeathsSeen">Deaths that kiln.combat reported.</param>
/// <param name="EventsDelivered">Events delivered to the listener.</param>
/// <param name="Invulnerable">How many entities are in god mode now.</param>
/// <param name="GameDiedEvents">The game's own entity-died events kiln.combat read.</param>
/// <param name="HitsDeferred">Damage hits moved to a later step (the engine applies at most 4 impacts per target per step).</param>
/// <param name="DropsSeen">Loot containers seen at corpses.</param>
/// <param name="DropsCanceled">Loot containers that handlers canceled (they are destroyed).</param>
/// <param name="RepeatHits">Held hits not reported because they repeat an impact on a target that the engine skips.</param>
public sealed record CombatStatus(bool Health, bool Hits, bool Deaths, bool Holding, uint Interest, ulong HitsSeen,
    ulong HitsHeld, ulong HitsReleased, ulong HitsCanceled, ulong HitsModified, ulong KilnHits, ulong GodBlocked,
    ulong GodRestored, ulong DeathsSeen, ulong EventsDelivered, uint Invulnerable, ulong GameDiedEvents,
    ulong HitsDeferred, ulong DropsSeen, ulong DropsCanceled, ulong RepeatHits)
{
    /// <summary>Fall damage is intercepted on this build (<see cref="EntityFallEvent"/>).</summary>
    public bool Falls { get; init; }
    /// <summary>Natural regeneration reaches <see cref="EntityHealEvent"/>.</summary>
    public bool Regeneration { get; init; }
    /// <summary>changeAttributeValue health gains reach <see cref="EntityHealEvent"/>.</summary>
    public bool AttributeHeals { get; init; }
    /// <summary>The game's revives are read on this build: <see cref="PlayerRevivedEvent"/> and
    /// <see cref="PlayerGaveUpEvent"/> are posted (since 0.2.0-dev.33.23).</summary>
    public bool Revives { get; init; }
    /// <summary>The hits a guard takes are read on this build: <see cref="HitBlockedEvent"/> is posted (capability
    /// <c>combat.blocks</c>, since 0.2.0-dev.33.42).</summary>
    public bool Blocks { get; init; }
    /// <summary>The game's parries are read on this build: <see cref="AttackParriedEvent"/> is posted (capability
    /// <c>combat.parries</c>, since 0.2.0-dev.33.42).</summary>
    public bool Parries { get; init; }
    /// <summary>Fall damage events kiln.combat saw (see <see cref="EntityFallEvent"/>).</summary>
    public ulong FallsSeen { get; init; }
    /// <summary>Fall damage events that handlers canceled.</summary>
    public ulong FallsCanceled { get; init; }
    /// <summary>Fall damage events whose damage a handler changed.</summary>
    public ulong FallsModified { get; init; }
    /// <summary>Natural regeneration events kiln.combat saw (see <see cref="EntityHealEvent"/>).</summary>
    public ulong RegenSeen { get; init; }
    /// <summary>Natural regeneration events that handlers canceled.</summary>
    public ulong RegenCanceled { get; init; }
    /// <summary>Direct health gains (<c>changeAttributeValue</c>: potions, food, skills) kiln.combat saw.</summary>
    public ulong AttributeHealsSeen { get; init; }
    /// <summary>Direct health gains that a handler canceled or changed, so Kiln corrected the health.</summary>
    public ulong AttributeHealsCorrected { get; init; }
    /// <summary>Push-back and hit-reaction events kiln.combat saw (see <see cref="EntityKnockbackEvent"/>).</summary>
    public ulong KnockbacksSeen { get; init; }
    /// <summary>Push-back and hit-reaction events that a handler changed or canceled.</summary>
    public ulong KnockbacksModified { get; init; }
}

/// <summary>
/// Health, damage, healing, kills and god mode on the server world, through the engine's own paths: health writes go
/// through the attribute system (the game copies Health into the replicated NetworkHealth every step) and damage is a
/// real engine hit (health change, killing blow, hit reaction, damage numbers and kill credit for the attacker).
/// Tick thread only. Events: <see cref="EntityHurtEvent"/>, <see cref="EntityHealEvent"/>,
/// <see cref="EntityDamagedEvent"/>, <see cref="EntityDeathEvent"/>, <see cref="PlayerRespawnEvent"/>,
/// <see cref="EntityDropsEvent"/>; <see cref="CombatChangedEvent"/> for health set and god mode; a downed player's
/// <see cref="PlayerDownedEvent"/>, <see cref="PlayerRevivedEvent"/> and <see cref="PlayerGaveUpEvent"/>; what a guard did:
/// <see cref="HitBlockedEvent"/> and <see cref="AttackParriedEvent"/>.
/// </summary>
[ServerOnly]
public static unsafe partial class Combat
{
    private sealed class Pending
    {
        public required TaskCompletionSource<HitResult> Source;
        public required ModContext? Mod;
        public required EntityId Target;
        public required int Amount;
        public ulong Id;
    }

    private static readonly object Gate = new();
    private static readonly List<Pending> PendingHits = new();
    private static readonly HashSet<ModContext> WatchedMods = new(ReferenceEqualityComparer.Instance);

    // The entities each mod turned god mode on for: native ends a mod's holds at its unload without saying which, and the
    // unload posts CombatChangedEvent for each one whose god mode that ended (under Gate).
    private static readonly Dictionary<ModContext, HashSet<uint>> GodHolds = new(ReferenceEqualityComparer.Instance);
    private static int _listening;

    static Combat()
    {
        if (!ServiceTick.StartingServices) EnsureListener();  // a call into Combat is a use; the rows' start is not
    }

    /// <summary>A call into Kiln.Combat by a mod is a use (its first one started the listener in dev.26): every public
    /// entry asks this. After the first service tick ran the static constructor for the rows, it is what starts the
    /// listener for a mod that calls Combat and has only a catch-all handler. One field read once listening; Kiln's own
    /// reads (the rows, the service tick) do not count.</summary>
    internal static void Used()
    {
        if (Volatile.Read(ref _listening) == 0 && ServiceUse.ByMod) EnsureListener();
    }

    /// <summary>True when health access works on this build and a server world runs.</summary>
    [AnyThread]
    public static bool Available
    {
        // a block with one return: the analyzers' guard table reads the returned terms (KILN121 takes this property as
        // asking kiln.combat), which a call wrapped around them would hide
        get { Used(); return CombatNative.T != null && Status is { Health: true }; }
    }

    /// <summary>True when Damage/Kill (the engine hit path) work.</summary>
    [AnyThread]
    public static bool HitsAvailable
    {
        get { Used(); return CombatNative.T != null && Status is { Hits: true }; }
    }

    /// <summary>kiln.combat's state and counters, or null when it is not loaded. Any thread.</summary>
    [AnyThread]
    public static CombatStatus? Status
    {
        get
        {
            Used();
            var t = CombatNative.T;
            if (t == null) return null;
            CombatNative.Status s = default;
            s.Size = (uint)sizeof(CombatNative.Status);  // an older native fills only what it knows (the rest stays 0)
            if (t->GetStatus(&s) != CombatNative.Ok) return null;
            return new CombatStatus(s.Health != 0, s.Hits != 0, s.Deaths != 0, s.Holding != 0, s.Interest, s.HitsSeen,
                s.HitsHeld, s.HitsReleased, s.HitsCanceled, s.HitsModified, s.KilnHits, s.GodBlocked, s.GodRestored,
                s.DeathsSeen, s.EventsDelivered, s.Invulnerable, s.GameDiedEvents, s.HitsDeferred, s.DropsSeen,
                s.DropsCanceled, s.RepeatHits)
            {
                Falls = s.Falls != 0, Regeneration = s.Regen != 0, AttributeHeals = s.AttrHeals != 0, Revives = s.Revives != 0,
                Blocks = s.Blocks != 0, Parries = s.Parries != 0,
                FallsSeen = s.FallsSeen,
                FallsCanceled = s.FallsCanceled, FallsModified = s.FallsModified, RegenSeen = s.RegenSeen,
                RegenCanceled = s.RegenCanceled, AttributeHealsSeen = s.AttrHealsSeen,
                AttributeHealsCorrected = s.AttrHealsCorrected, KnockbacksSeen = s.KnockbacksSeen,
                KnockbacksModified = s.KnockbacksModified,
            };
        }
    }

    // ------------------------------------------------------------------------------------------------ health ------

    /// <summary>The entity's health, or null when it has none (props without Health, unknown ids).</summary>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.Service)]
    public static Health? GetHealth(EntityId entity) => TryGetHealth(entity, out var h) ? h : null;

    /// <summary>The entity's health; false when it has none.</summary>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.Service)]
    public static bool TryGetHealth(EntityId entity, out Health health)
    {
        Used();
        var t = CombatNative.Require("Combat.GetHealth");
        Services.RequireTickThread("Combat.GetHealth");
        CombatNative.Health h = default;
        h.Size = (uint)sizeof(CombatNative.Health);
        if (t->GetHealth(entity.Value, &h) != CombatNative.Ok)
        {
            health = default;
            return false;
        }
        health = new Health(h.Current, h.Max, h.Dead != 0, h.HasActor != 0, h.Invulnerable != 0);
        return true;
    }

    /// <summary>Sets current health (clamped to 0..max) silently. 0 kills on the next step without a killer. Returns
    /// the new health. Posts <see cref="CombatChangedEvent"/> (<c>Health</c>) when the health changed.</summary>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.Service)]
    public static int SetHealth(EntityId entity, int value)
    {
        Used();
        var t = CombatNative.Require("Combat.SetHealth");
        Services.RequireTickThread("Combat.SetHealth");
        var watched = Events.HasSubscribers<CombatChangedEvent>();
        var before = watched && TryGetHealth(entity, out var was) ? was.Current : (int?)null;
        int applied = 0;
        // the same write as before; with the Gate's runtime it is journaled under the calling mod (creatureState.health)
        var v4 = CombatNative.V4;
        var owner = Services.CallerOwner;  // 0 outside mod code: Kiln's own writes are not a mod's
        var rc = v4 != null && owner != 0 ? v4->SetHealthBy(owner, entity.Value, value, &applied) : t->SetHealth(entity.Value, value, &applied);
        if (rc != CombatNative.Ok) throw new InvalidOperationException($"Combat.SetHealth({entity}): {CombatNative.Describe(rc)}");
        if (before is { } b && b != applied) Changed(entity, "Health", b, applied);
        return applied;
    }

    // One key per value of one entity changed by one mod: a handler that writes again waits for the next step.
    internal static readonly ChangeNotices<CombatChangedEvent, (EntityId, string, string)> Notices = new("kiln.combat");

    /// <summary>Posts <see cref="CombatChangedEvent"/> for a change that took (the caller checked that someone listens).</summary>
    internal static void Changed(EntityId entity, string what, int before, int after, string? origin = null)
    {
        if (!Events.HasSubscribers<CombatChangedEvent>()) return;
        origin ??= ModContext.CurrentMod?.Info.Id ?? "";
        Notices.Post((entity, what, origin), new CombatChangedEvent(entity, what, before, after, origin), entity);
    }

    /// <summary>Heals up to max, silently (no HitEvent). Fires <see cref="EntityHealEvent"/> first (cancelable,
    /// amount writable). Returns the health actually added (0 when canceled or already full).</summary>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.Service)]
    public static int Heal(EntityId entity, int amount)
    {
        Used();
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        var t = CombatNative.Require("Combat.Heal");
        Services.RequireTickThread("Combat.Heal");
        if (Events.HasSubscribers<EntityHealEvent>() && TryGetHealth(entity, out var h))
        {
            var ev = Events.Post(new EntityHealEvent(entity, amount, h.Current, h.Max, IsPlayerId(entity)));
            if (ev.Canceled) return 0;
            amount = ev.Amount;
        }
        int healed = 0;
        // the same heal as before; with the Gate's runtime it is counted as the calling mod's creatureState heal action
        var v4 = CombatNative.V4;
        var owner = Services.CallerOwner;
        var rc = v4 != null && owner != 0 ? v4->HealBy(owner, entity.Value, amount, &healed) : t->Heal(entity.Value, amount, &healed);
        if (rc != CombatNative.Ok) throw new InvalidOperationException($"Combat.Heal({entity}): {CombatNative.Describe(rc)}");
        return healed;
    }

    // ------------------------------------------------------------------------------------------------ hits --------

    /// <summary>Deals <paramref name="amount"/> damage to <paramref name="target"/> as an engine hit from
    /// <paramref name="attacker"/> (kill credit and XP go to the attacker when it is a player). Fires
    /// <see cref="EntityHurtEvent"/> first (unless <see cref="DamageOptions.AsGameHit"/>); a canceled event gives a
    /// Dropped result. The hit applies in the engine's next hit conclusion (this step when called in Pre); the task
    /// completes on the tick thread at the next Pre after that.</summary>
    /// <remarks>Harvesting does not go through Damage: a plant, bush, tree, rock or ore vein has no health until its first
    /// real hit, so Damage gives a Dropped result there, and its hit is not the game's harvesting hit. To harvest one with
    /// the game's own drops, credited to a player, call <c>Harvesting.Hit(entity, player)</c> (Kiln.Abilities, since
    /// 0.2.0-dev.32.17; docs/kiln/services/abilities.md "Harvesting").</remarks>
    /// <example><code>
    /// // Tick thread, server. The hit goes through the game, so the target can die from it.
    /// HitResult hit = await Combat.Damage(creature, 40, attacker: player.Entity);
    /// Log.Info($"{hit.State}: {hit.HealthBefore} to {hit.HealthAfter}");
    /// </code></example>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.Service)]
    public static Task<HitResult> Damage(EntityId target, int amount, EntityId attacker = default, DamageOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        return Hit(target, amount, attacker, options ?? DamageOptions.Default, kill: false);
    }

    /// <summary>Kills <paramref name="target"/> with a hit of exactly its current health (a killing blow; kill credit
    /// for <paramref name="attacker"/>). Fires <see cref="EntityHurtEvent"/> (Lethal) first.</summary>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.Service)]
    public static Task<HitResult> Kill(EntityId target, EntityId attacker = default, DamageOptions? options = null) =>
        Hit(target, 0, attacker, options ?? DamageOptions.Default, kill: true);

    private static Task<HitResult> Hit(EntityId target, int amount, EntityId attacker, DamageOptions o, bool kill)
    {
        if (o.Blockable == true || o.BlockFrom is not null)
            throw new ArgumentException("a guard is checked for the game's own hits only: Blockable and BlockFrom are for a hit with a damage kind (Combat.DamageOfKind)", "options");
        var t = CombatNative.Require(kill ? "Combat.Kill" : "Combat.Damage");
        Services.RequireTickThread(kill ? "Combat.Kill" : "Combat.Damage");
        EnsureListener();
        if (!TryGetHealth(target, out var h))
            return Task.FromResult(new HitResult(HitState.Dropped, target, amount, -1, -1, false, 0));
        if (kill) amount = Math.Max(1, h.Current);
        if (!o.AsGameHit && Events.HasSubscribers<EntityHurtEvent>())
        {
            var ev = Events.Post(new EntityHurtEvent(target, attacker, o.Source, amount, h.Current, h.Max, IsPlayerId(target)));
            if (ev.Canceled) return Task.FromResult(new HitResult(HitState.Dropped, target, amount, h.Current, h.Current, false, 0));
            // A kill is recalculated from live health at conclusion. A floor can have refilled its target
            // during this event even when the reserved damage equals the original (low) health.
            if (ev.Amount != amount || ev.FloorReservation.HasValue) kill = false;
            amount = ev.Amount;
            if (amount == 0) return Task.FromResult(new HitResult(HitState.Dropped, target, 0, h.Current, h.Current, false, 0));
        }
        if (!o.AsGameHit && (o.PushBack != 0 || o.Reaction != HitReaction.None) && Events.HasSubscribers<EntityKnockbackEvent>())
        {
            var kb = Events.Post(new EntityKnockbackEvent(target, attacker, o.Source, o.PushBack, o.Reaction, IsPlayerId(target)));
            o = kb.Canceled
                ? o with { PushBack = 0, Reaction = HitReaction.None }
                : o with { PushBack = (byte)kb.Strength, Reaction = kb.Reaction };
        }
        CombatNative.DamageRequest req = default;
        req.Size = (uint)sizeof(CombatNative.DamageRequest);
        req.Target = target.Value;
        req.Attacker = attacker.Value;
        req.Source = o.Source.Value;
        req.Amount = amount;
        req.Reaction = (ushort)o.Reaction;
        req.PushBack = o.PushBack;
        req.Aggro = o.Aggro;
        req.Flags = (o.ForceInterrupt ? CombatNative.DamageForceInterrupt : 0) | (o.Silent ? CombatNative.DamageSilent : 0) |
                    (o.AsGameHit ? CombatNative.DamageAsGameHit : 0) | (kill ? CombatNative.DamageKill : 0) |
                    (o.NoCredit ? CombatNative.DamageNoCredit : 0);
        ulong id = 0;
        var rc = t->Damage(Services.CallerOwner, &req, &id);
        if (rc != CombatNative.Ok)
            throw new InvalidOperationException($"Combat.{(kill ? "Kill" : "Damage")}({target}): {CombatNative.Describe(rc)}");
        var mod = ModContext.CurrentMod;
        var p = new Pending
        {
            Source = new TaskCompletionSource<HitResult>(TaskCreationOptions.RunContinuationsAsynchronously),
            Mod = mod,
            Target = target,
            Amount = amount,
            Id = id,
        };
        lock (Gate)
        {
            PendingHits.Add(p);
            Watch(mod);
        }
        GemKilnHitObserver?.Invoke(id, target, attacker, o.Source, amount);
        return p.Source.Task;
    }

    /// <summary>The root of a blow no player gets. The game counts a killing blow on a resource node only from an id of its
    /// player range, 1..1023, but a player's entity is (handle &amp; 0x3f) + 1, so 1..64 at most, and every other entity's
    /// id starts at 1024: 65..1023 are nobody's, whatever a server's slot count and whoever joins meanwhile. The first of
    /// them, because the game's own table of players (16 rows, read by that id without a bound in places a node's hit does
    /// not reach) is nearest to it. Evidence: docs/re/combat.md "A creature's or nobody's blow".</summary>
    internal static readonly EntityId NoPlayer = new(65);

    /// <summary>(Kiln.Abilities: <c>Harvesting.HitWith</c>) One true-damage hit by a creature, or by nobody (None), handed
    /// to the game's next hit conclusion as it is, without <see cref="Damage"/>'s health check: a resource node has no
    /// Health before its first hit (the conclusion adds it from the node's Destructible). Its root is
    /// <see cref="NoPlayer"/>, which mods never see: their events name the creature, or None. Null when it is queued, else
    /// why not.</summary>
    internal static string? RawHit(EntityId target, EntityId by, int amount)
    {
        var t = CombatNative.T;
        if (t == null || Status is not { Hits: true }) return "kiln.combat cannot hit on this build or has no server world";
        Services.RequireTickThread("Harvesting.HitWith");
        EnsureListener();
        CombatNative.DamageRequest req = default;
        req.Size = (uint)sizeof(CombatNative.DamageRequest);
        req.Target = target.Value;
        req.Attacker = NoPlayer.Value;
        req.Source = (by.IsNone ? NoPlayer : by).Value;
        req.Amount = amount;
        req.Flags = CombatNative.DamageAsGameHit;
        ulong id = 0;
        var rc = t->Damage(Services.CallerOwner, &req, &id);
        return rc == CombatNative.Ok ? null : $"the hit was not sent: {CombatNative.Describe(rc)}";
    }

    /// <summary>State of a hit by its native id (diagnostics; <see cref="Damage(EntityId, int, EntityId, DamageOptions)"/> already reports it).</summary>
    internal static HitResult? Status_(ulong id, EntityId target, int amount)
    {
        var t = CombatNative.T;
        if (t == null) return null;
        CombatNative.HitStatus s = default;
        s.Size = (uint)sizeof(CombatNative.HitStatus);
        if (t->HitStatus(id, &s) != CombatNative.Ok) return new HitResult(HitState.Dropped, target, amount, -1, -1, false, 0);
        var state = s.State switch { 2 => HitState.Applied, 3 => HitState.Dropped, _ => HitState.Pending };
        return new HitResult(state, target, amount, s.HealthBefore, s.HealthAfter, s.KillingBlow != 0, (int)s.Steps);
    }

    // ------------------------------------------------------------------------------------------------ god mode ----

    /// <summary>God mode for one entity (players too): damage hits on it are dropped before they apply (no reaction
    /// either), and health it loses another way (fall damage, drowning) is restored before the game's death check.
    /// Healing still works. Held per mod: it ends when the mod turns it off or unloads (and every mod that turned it
    /// on has let go). On a player it also ends when that player leaves (since 1.0), so turn it on again when they join. Posts <see cref="CombatChangedEvent"/> (<c>Invulnerable</c>) when the entity's god mode changed
    /// (not when another mod still holds it), also when a mod's unload ended it (its origin is that mod). A mod that has
    /// unloaded changes nothing here (since 1.0).</summary>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.Service)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetInvulnerable(EntityId entity, bool on = true)
    {
        Used();
        var t = CombatNative.Require("Combat.SetInvulnerable");
        Services.RequireTickThread("Combat.SetInvulnerable");
        // a gone mod's late call does nothing; its retired instance holds nothing more (letting go is what the revoke does)
        if (!ModContext.TryCallerOrRetired("Combat.SetInvulnerable", Assembly.GetCallingAssembly(), out var mod) ||
            (on && ModContext.LateCall("Combat.SetInvulnerable", mod))) return;
        var watched = Events.HasSubscribers<CombatChangedEvent>();
        var before = watched && t->Invulnerable(entity.Value) != 0;
        var rc = t->SetInvulnerable(mod?.Owner ?? 0, entity.Value, on ? (byte)1 : (byte)0);
        if (rc != CombatNative.Ok) throw new InvalidOperationException($"Combat.SetInvulnerable({entity}): {CombatNative.Describe(rc)}");
        lock (Gate)
        {
            if (mod is not null && Watch(mod))
            {
                if (!GodHolds.TryGetValue(mod, out var held)) GodHolds[mod] = held = [];
                if (on) held.Add(entity.Value);
                else held.Remove(entity.Value);
            }
        }
        if (watched && (t->Invulnerable(entity.Value) != 0) != before) Changed(entity, "Invulnerable", before ? 1 : 0, before ? 0 : 1);
    }

    /// <summary>Kiln god mode is on for the entity (<see cref="SetInvulnerable"/>, any mod). False without kiln.combat.
    /// Any thread (kiln.combat reads a counter and its holders under a lock).</summary>
    [AnyThread]
    public static bool IsInvulnerable(EntityId entity)
    {
        Used();
        var t = CombatNative.T;
        return t != null && t->Invulnerable(entity.Value) != 0;
    }

    private static bool IsPlayerId(EntityId e) => e.Value is >= 1 and <= 1023;

    // ------------------------------------------------------------------------------------------------ plumbing ----

    // Runs when the assembly is first used (a mod creating a handler for one of its events, or calling Combat): the
    // native service then calls OnEvents once per step. Kiln's first service tick loads the assembly for its rows
    // (CombatStartup): that is not a use, so the listener (hits held a step for handlers, hurt events a handler can
    // cancel) waits for one (ServiceUse).
    [ModuleInitializer]
    internal static void ModuleInit() => ServiceUse.Start(typeof(Combat).Assembly, CombatNative.Name, static () => EnsureListener());

    /// <summary>Starts the listener; false while kiln.combat's table is not there (ServiceUse then waits for it).</summary>
    internal static bool EnsureListener()
    {
        if (Volatile.Read(ref _listening) != 0) return true;
        var t = CombatNative.T;
        if (t == null) return false;
        if (Interlocked.Exchange(ref _listening, 1) != 0) return true;
        t->SetListener(&OnEvents, null);
        CombatCaps.Rows.Ensure();
        return true;
    }

    /// <summary>combat.hold_filter: kiln.combat holds only the hits a handler's entity filter lets through (a table with
    /// hold_filter, since 0.2.0-dev.27). Without it a filtered handler still gets only its entities' hits, but every hit
    /// of the world waits a step. Reported by <see cref="CombatCaps"/>.</summary>
    internal const string HoldFilterCapability = CombatCaps.HoldFilter;

    // under Gate. False for a mod that has unloaded: nothing is tracked for it (its cleanup would never run)
    private static bool Watch(ModContext? mod)
    {
        if (mod is null) return true;
        if (WatchedMods.Contains(mod)) return !mod.Gone;
        if (!mod.TryOnRetiring(() => Retire(mod))) return false;
        WatchedMods.Add(mod);
        return true;
    }

    // The mod unloads: release its god-mode entries and queued hits, drop the tasks that point into its context.
    private static void Retire(ModContext mod)
    {
        List<Pending> drop;
        List<TypedPending> typed;
        HashSet<uint>? held;
        lock (Gate)
        {
            WatchedMods.Remove(mod);
            drop = PendingHits.Where(p => ReferenceEquals(p.Mod, mod)).ToList();
            PendingHits.RemoveAll(p => ReferenceEquals(p.Mod, mod));
            typed = TakeTyped(mod);
            GodHolds.Remove(mod, out held);
        }
        var t = CombatNative.T;
        if (t != null)
        {
            // god mode the release ends: on before (this mod's hold among others), off after (it was the last)
            List<uint>? on = null;
            if (held is { Count: > 0 } && Events.HasSubscribers<CombatChangedEvent>())
                foreach (var e in held)
                    if (t->Invulnerable(e) != 0)
                        (on ??= []).Add(e);
            t->ReleaseOwner(mod.Owner);
            if (on is not null)
                foreach (var e in on)
                    if (t->Invulnerable(e) == 0)
                        Changed(new EntityId(e), "Invulnerable", 1, 0, mod.Info.Id);
        }
        foreach (var p in drop) p.Source.TrySetCanceled();
        foreach (var p in typed) p.Source.TrySetCanceled();
    }

    private static uint Interest()
    {
        uint m = 0;
        if (Events.HasSubscribers<EntityHurtEvent>()) m |= CombatNative.Mask(CombatNative.Hurt);
        if (Events.HasSubscribers<EntityHealEvent>()) m |= CombatNative.Mask(CombatNative.Heal);
        // (a typed hit waits for its damaged event: Combat.DamageOfKind, TypedHits.cs)
        if (Events.HasSubscribers<EntityDamagedEvent>() || Volatile.Read(ref _gemDamagedInterest) || Volatile.Read(ref _typedCount) > 0)
            m |= CombatNative.Mask(CombatNative.Damaged);
        var backUp = WatchesDowned();  // tells a revive, a heal and a give-up apart: deaths, backs and revives
        if (Events.HasSubscribers<EntityDeathEvent>() || Volatile.Read(ref _gemDiedInterest) || Events.HasSubscribers<PlayerDownedEvent>() || backUp)
            m |= CombatNative.Mask(CombatNative.Died);
        if (Events.HasSubscribers<PlayerRespawnEvent>() || backUp) m |= CombatNative.Mask(CombatNative.Respawned);
        if (backUp) m |= CombatNative.Mask(CombatNative.Revived);
        if (Events.HasSubscribers<EntityDropsEvent>()) m |= CombatNative.Mask(CombatNative.Drops);
        if (Events.HasSubscribers<EntityKnockbackEvent>()) m |= CombatNative.Mask(CombatNative.Knockback);
        if (Events.HasSubscribers<EntityFallEvent>()) m |= CombatNative.Mask(CombatNative.Fall);
        // read from the game's own events after the step: neither holds a hit (since Kiln 1.0)
        if (Events.HasSubscribers<HitBlockedEvent>()) m |= CombatNative.Mask(CombatNative.Blocked);
        if (Events.HasSubscribers<AttackParriedEvent>()) m |= CombatNative.Mask(CombatNative.Parried);
        return m;
    }

    // ---- the entity filter of held hits (since 0.2.0-dev.27): kiln.combat holds only the hits a handler's filter lets
    // through (Events.On<T>(handler, EventFilter)); one handler without a filter holds every hit, as before.
    private static readonly EntityWatch HitWatch =
        new([typeof(EntityHurtEvent), typeof(EntityHealEvent), typeof(EntityKnockbackEvent)], PushHoldFilter);
    private static bool _noFilterSaid;

    // The watched entities for the native side (empty: every hit), and with them the event kinds the handlers want now.
    // EntityWatch calls it when a handler was added (on the subscribing thread, before Events.On returns: a hit on its
    // entity later in the same step is held and announced) and once a step for what was removed. Both go together: a
    // widened filter without the new handler's kind held the hit and then let it go unannounced. kiln.combat takes
    // them under its own lock, from any thread; kinds are only added here, the listener's return narrows them.
    private static bool PushHoldFilter(uint[] ids)
    {
        // the table as found at the service's start (a missing table does not appear later): no lookup on a mod's
        // subscription
        var t = CombatNative.V3Found;
        if (t == null)
        {
            if (ids.Length > 0 && !_noFilterSaid)
            {
                _noFilterSaid = true;
                Backend.Current.Log(0, LogLevel.Info, "Kiln.Combat: this kiln-combat.dll has no hold filter: every hit is held while a handler wants hits");
            }
            return true;  // nothing to tell it: it holds every hit
        }
        if (ids.Length > 4096) ids = [];  // more than the native filter takes: hold every hit
        fixed (uint* p = ids) return t->HoldFilter(p, (uint)ids.Length, Interest()) == CombatNative.Ok;
    }

    internal readonly record struct GemDamagedCandidate(
        int Index, uint ImpactId, EntityId Target, EntityId Attacker, EntityId Source,
        int HealthBefore, int HealthAfter, ulong Step, CombatOrigin Origin);

    private static bool _gemDamagedInterest;
    private static bool _gemDiedInterest;
    internal static Action<EntityHurtEvent>? GemHurtObserver;
    internal static Func<bool>? GemHasPendingKilnHits;
    internal static Action<IReadOnlyList<GemDamagedCandidate>>? GemBatchPreDispatch;
    internal static Action<EntityDamagedEvent>? GemDamagedObserver;
    internal static Action<EntityDeathEvent>? GemDiedObserver;
    internal static Action<ulong, EntityId, EntityId, EntityId, int>? GemKilnHitObserver;

    internal static void SetGemDamageTracking(bool damaged, bool died)
    {
        Volatile.Write(ref _gemDamagedInterest, damaged);
        Volatile.Write(ref _gemDiedInterest, died);
        if (damaged || died) EnsureListener();
        DamageDispatch.SetGemInterest(damaged);
    }

    private static bool _sizeWarned;
    private static int _ownerResolverFaults;
    private static readonly HashSet<ulong> CanceledHits = new();

    // All pending hits released by this Pre, including synchronous Combat.Damage calls before the next Pre, spend
    // the same health. The held event's Step is when it was made, and synchronous hits have no Step.
    internal static ulong HitBatch { get; private set; }

    /// <summary>Optional internal hook for resolving the owning player of summon/totem hits
    /// (<c>(attacker, source, impactId) -&gt; owner</c>). Returning <see cref="EntityId.None"/> falls back to
    /// <c>attacker</c> when it is a player; exceptions are caught and fall back the same way.</summary>
    internal static Func<EntityId, EntityId, uint, EntityId>? OwnerPlayerResolver;

    internal static EntityId ResolveOwnerPlayer(EntityId attacker, EntityId source, uint impactId)
    {
        var custom = OwnerPlayerResolver;
        if (custom is not null)
        {
            try
            {
                var resolved = custom(attacker, source, impactId);
                if (!resolved.IsNone) return resolved;
            }
            catch (Exception ex)
            {
                if (Interlocked.Increment(ref _ownerResolverFaults) <= 3)
                {
                    try { Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Combat: OwnerPlayerResolver threw: {ex.GetType().Name}: {ex.Message}"); } catch { }
                }
            }
        }
        return attacker.IsPlayer ? attacker : EntityId.None;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint OnEvents(CombatNative.Event* events, uint count, void* user)
    {
        try
        {
            if (count > 0 && events == null) return 0;
            uint stride = count > 0 ? events[0].Size : (uint)sizeof(CombatNative.Event);
            if (count > 0 && (stride < CombatNative.MinEventSize || stride > 65536))
            {
                if (!_sizeWarned)
                {
                    _sizeWarned = true;
                    Backend.Current.Log(0, LogLevel.Error,
                        $"Kiln.Combat: native events have unsupported size {stride} bytes (minimum {CombatNative.MinEventSize}); combat events are off");
                }
                return 0;
            }
            HitBatch++;  // the native listener runs once each Pre, even for an empty batch
            CanceledHits.Clear();
            ForgetOldBlows();
            if (count == 0 || stride == (uint)sizeof(CombatNative.Event))
            {
                DispatchBatch(events, count);
            }
            else
            {
                // A kiln-combat.dll of an older or newer v1 release: step by events[0].size per kiln_combat.h
                // and write mutations back within the caller's stride so trailing bytes are never read or overwritten.
                var copyLen = Math.Min(stride, (uint)sizeof(CombatNative.Event));
                var adapted = new CombatNative.Event[count];
                var rawBase = (byte*)events;
                fixed (CombatNative.Event* p = adapted)
                {
                    for (uint i = 0; i < count; ++i)
                        Buffer.MemoryCopy(rawBase + (nuint)i * stride, &p[i], sizeof(CombatNative.Event), copyLen);
                    DispatchBatch(p, count);
                    for (uint i = 0; i < count; ++i)
                        Buffer.MemoryCopy(&p[i], rawBase + (nuint)i * stride, copyLen, copyLen);
                }
            }
            PostHeals();
            CompleteHits();
            if (Volatile.Read(ref _typedCount) > 0) ExpireTyped();
            HitWatch.Refresh();
            var interest = Interest();
            WatchRespawnTeleports((interest & CombatNative.Mask(CombatNative.Revived)) != 0);
            // kiln#244: EntityDropsEvent before a container's first open (DropsOpenGuard), while it has handlers
            DropsOpenGuard.Update((interest & CombatNative.Mask(CombatNative.Drops)) != 0);
            if (interest != 0) CombatListenerWarmup.StartOnce();
            return interest;
        }
        catch (Exception e)
        {
            try { Backend.Current.Log(0, LogLevel.Error, $"Kiln.Combat: event dispatch failed: {e}"); } catch { }
            return 0;
        }
    }

    private static void DispatchBatch(CombatNative.Event* events, uint count)
    {
        NameWhoStruck(events, count);
        if (count > 0 && GemBatchPreDispatch is { } gemPre && GemHasPendingKilnHits?.Invoke() == true)
        {
            List<GemDamagedCandidate>? candidates = null;
            for (uint i = 0; i < count; ++i)
            {
                if (events[i].Kind != CombatNative.Damaged) continue;
                ref readonly var ev = ref events[i];
                (candidates ??= new()).Add(new GemDamagedCandidate(
                    (int)i, ev.ImpactId, new EntityId(ev.Target), new EntityId(ev.Attacker), new EntityId(ev.Source),
                    ev.HealthBefore, ev.HealthAfter, ev.Step, (CombatOrigin)ev.Origin));
            }
            if (candidates is not null) gemPre(candidates);
        }
        if (Volatile.Read(ref _typedCount) > 0) { ReadTyped(); MatchTyped(events, count); AnswerBlocked(); }
        for (uint i = 0; i < count; ++i) Dispatch(ref events[i]);
    }

    // A blow no player gets (RawHit) carries NoPlayer as its root: what reads these events sees the creature that struck,
    // or None, and no owning player. Before anything else looks at them.
    private static void NameWhoStruck(CombatNative.Event* events, uint count)
    {
        for (uint i = 0; i < count; ++i)
        {
            ref var e = ref events[i];
            if (e.Attacker != NoPlayer.Value) continue;
            if (e.Source == NoPlayer.Value) e.Source = 0;
            e.Attacker = e.Source;
        }
    }

    private static void Dispatch(ref CombatNative.Event e)
    {
        switch (e.Kind)
        {
            case CombatNative.Hurt when Events.HasSubscribers<EntityHurtEvent>():
            {
                var ev = Events.Post(new EntityHurtEvent(e) { IsRepeat = WasRefused(e.ImpactId, e.Target) });
                e.Amount = ev.Amount;
                e.Canceled = ev.Canceled ? (byte)1 : (byte)0;
                (e.MaterialA, e.MaterialB) = (ev.MaterialA, ev.MaterialB);
                if (ev.Canceled) CanceledHits.Add(e.Id);
                // did not land: canceled, nothing left of it, or god mode (which drops it when it is applied)
                NoteBlow(e.ImpactId, e.Target, ev.Canceled || ev.Amount == 0 || InGodMode(e.Target));
                GemHurtObserver?.Invoke(ev);
                break;
            }
            case CombatNative.Knockback when Events.HasSubscribers<EntityKnockbackEvent>():
            {
                if (CanceledHits.Contains(e.Id)) break;  // the hit itself was canceled: nothing pushes
                var ev = Events.Post(new EntityKnockbackEvent(e));
                e.Canceled = ev.Canceled ? (byte)1 : (byte)0;
                e.PushBack = (byte)Math.Clamp(ev.Strength, 0, 255);
                e.Reaction = (ushort)ev.Reaction;
                if (ev.Direction != ev.OriginalDirection)
                    e.Direction = new CombatNative.Vec3 { X = ev.Direction.X, Y = ev.Direction.Y, Z = ev.Direction.Z };
                break;
            }
            case CombatNative.Fall when Events.HasSubscribers<EntityFallEvent>():
            {
                var ev = new EntityFallEvent(e);
                if (e.Canceled != 0) ev.Cancel();  // god mode
                Events.Post(ev);
                e.Amount = ev.Damage;
                e.Canceled = ev.Canceled ? (byte)1 : (byte)0;
                break;
            }
            case CombatNative.Heal when Events.HasSubscribers<EntityHealEvent>():
            {
                var ev = Events.Post(new EntityHealEvent(e));
                e.Amount = ev.Amount;
                e.Canceled = ev.Canceled ? (byte)1 : (byte)0;
                (e.MaterialA, e.MaterialB) = (ev.MaterialA, ev.MaterialB);
                break;
            }
            case CombatNative.Damaged when Events.HasSubscribers<EntityDamagedEvent>() || Volatile.Read(ref _gemDamagedInterest):
            {
                var ev = new EntityDamagedEvent(e, DamageNative.Parts(e.Id));
                if (Events.HasSubscribers<EntityDamagedEvent>()) Events.Post(ev);
                GemDamagedObserver?.Invoke(ev);
                break;
            }
            case CombatNative.Died:
            {
                if (Events.HasSubscribers<EntityDeathEvent>() || Volatile.Read(ref _gemDiedInterest))
                {
                    var ev = new EntityDeathEvent(e);
                    if (Events.HasSubscribers<EntityDeathEvent>()) Events.Post(ev);
                    GemDiedObserver?.Invoke(ev);
                }
                if (e.IsPlayer != 0) PlayerDown(in e);
                break;
            }
            case CombatNative.Respawned:
                if (Events.HasSubscribers<PlayerRespawnEvent>()) Events.Post(new PlayerRespawnEvent(e));
                if (e.IsPlayer != 0 && WatchesDowned()) ReviveWatch.OnBack(in e, HitBatch, RespawnRunning);
                break;
            case CombatNative.Revived:
            {
                var kind = ReviveWatch.OnRevived(e.Target, e.Attacker, HitBatch);
                if (Events.HasSubscribers<PlayerRevivedEvent>()) Events.Post(new PlayerRevivedEvent(e, kind));
                break;
            }
            case CombatNative.Blocked when Events.HasSubscribers<HitBlockedEvent>():
                Events.Post(new HitBlockedEvent(e));
                break;
            case CombatNative.Parried when Events.HasSubscribers<AttackParriedEvent>():
                Events.Post(new AttackParriedEvent(e));
                break;
            case CombatNative.Drops when Events.HasSubscribers<EntityDropsEvent>():
                e.Canceled = Events.Post(new EntityDropsEvent(e)).Canceled ? (byte)1 : (byte)0;
                break;
        }
    }

    // ---- a downed player (since 0.2.0-dev.33.23): PlayerDownedEvent at once; PlayerRevivedEvent at a revive (REVIVED); a
    // heal's PlayerRevivedEvent or a PlayerGaveUpEvent (the game's respawn sequence or its teleport) once the window after
    // the player is back passed (PlayerReviveWatch). Heals and give-ups only where the game's revives are read (else every
    // revive would look like a heal) and kiln.gameplay reports teleports (else a respawn whose sequence is not read would).

    private static readonly PlayerReviveWatch ReviveWatch = new();
    private static IDisposable? _respawnTeleports;

    private static bool WatchesDowned() => Events.HasSubscribers<PlayerRevivedEvent>() || Events.HasSubscribers<PlayerGaveUpEvent>();

    /// <summary>Heals and give-ups can be told apart now: the game's revives are read and teleports are reported.</summary>
    private static bool TellsHeals() => Status is { Revives: true } && TeleportsReported();

    /// <summary>kiln.gameplay reports teleports (its TeleportEvent; the kit reports them itself).</summary>
    internal static Func<bool> TeleportsReported = static () => Capabilities.Get(GameplayService).State == CapabilityState.Available;

    private const string GameplayService = "kiln.gameplay";  // the teleport events (kiln.gameplay's capability row)

    /// <summary>A Players.Revive (Kiln.Abilities) started for <paramref name="player"/>, naming <paramref name="reviver"/>
    /// (None: nobody) in the game's event: the RevivedPlayerEvent of that pair that follows is Kiln's
    /// (<see cref="PlayerReviveKind.KilnRevive"/>). Tick thread.</summary>
    internal static void NoteKilnRevive(EntityId player, EntityId reviver) => ReviveWatch.OnKilnRevive(player.Value, reviver.Value, HitBatch);

    /// <summary>The game's respawn: the action sequence a downed player plays when they give up. It starts from the death
    /// idle and teleports them to their altar or bed (its TeleportToTargetEvent): docs/re/combat.md "Revive".</summary>
    internal const string RespawnSequence = "Player_Respawn";  // kiln-game-value: kept: the name of the game's ActorSequenceResource 04a0b842-e6a6-4b33-8853-ed5e65353196 (decoded game data, holster-hk re-anim sequences.json; 1.75 s, TeleportToTargetEvent), compared with kiln.playerstate's read of the sequence name (players.sequence_names), which reads "" where it does not resolve: then only the teleport tells a respawn (api-player-revive review 12-20)

    /// <summary>The player runs the game's respawn now: their current action plays <see cref="RespawnSequence"/>, the
    /// sequence with the respawn's teleport; false when it cannot be read. Not the action trigger
    /// (<see cref="PlayerStateId.ActionRespawn"/>): what else the game starts with that trigger is not known, and a heal
    /// must not read as a give-up (the end-phase lab logs it). Tests replace it.</summary>
    internal static Func<uint, bool> RespawnRunning = static player =>
    {
        try
        {
            return PlayerStates.Read(new EntityId(player))?.Action?.SequenceName == RespawnSequence;
        }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            return false;
        }
    };

    /// <summary>The player is still in the game (a downed player who left is forgotten); true when it cannot be read.</summary>
    internal static Func<uint, bool> StillInGame = static player =>
    {
        try
        {
            return Players.IsPlayer(new EntityId(player));
        }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            return true;
        }
    };

    private static void PlayerDown(in CombatNative.Event e)
    {
        if (WatchesDowned() && TellsHeals() && ReviveWatch.OnDowned(in e, HitBatch) is { } decided) Post(decided);
        if (Events.HasSubscribers<PlayerDownedEvent>()) Events.Post(new PlayerDownedEvent(e));
    }

    // kiln.gameplay's TeleportEvent, observed last (Monitor): a teleport of a downed player is the respawn's move to their
    // altar or bed. Subscribed only while a mod wants the revive events (it turns on kiln.gameplay's teleport reports).
    private static void WatchRespawnTeleports(bool on)
    {
        if (on == (_respawnTeleports is not null)) return;
        if (!on)
        {
            _respawnTeleports!.Dispose();
            _respawnTeleports = null;
            return;
        }
        if (!TeleportsReported()) return;  // no teleports: no heals (TellsHeals)
        try
        {
            // a canceled teleport too: the player chose to respawn, a mod kept them where they lay
            _respawnTeleports = Events.On<TeleportEvent>(OnTeleport, EventPriority.Monitor, receiveCanceled: true);
        }
        catch (KilnUnavailableException) { }  // as above; tried again at the next batch
    }

    private static void OnTeleport(TeleportEvent e)
    {
        if (e.Entity.IsPlayer) ReviveWatch.OnTeleport(e.Entity.Value);
    }

    private static void Post(KilnEvent e)
    {
        if (Events.HasSubscribers(e.GetType())) Events.Post(e);
    }

    private static void PostHeals()
    {
        if (ReviveWatch.Count == 0) return;
        if (!WatchesDowned())
        {
            ReviveWatch.ClearAll();
            return;
        }
        if (!TellsHeals())
        {
            ReviveWatch.Clear();
            return;
        }
        if (ReviveWatch.Due(HitBatch, RespawnRunning, StillInGame) is { } due)
            foreach (var r in due) Post(r);
    }

    private static void CompleteHits()
    {
        Pending[] all;
        lock (Gate)
        {
            if (PendingHits.Count == 0) return;
            all = PendingHits.ToArray();
        }
        foreach (var p in all)
        {
            var r = Status_(p.Id, p.Target, p.Amount);
            if (r is null || r.State == HitState.Pending) continue;
            lock (Gate) PendingHits.Remove(p);
            p.Source.TrySetResult(r);
        }
    }
}
