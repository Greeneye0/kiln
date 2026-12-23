// SPDX-License-Identifier: MIT
// Combat.RaiseMaxHealth / ReleaseMaxHealth / GetMaxHealth (since 0.2.0-dev.32.11): a creature's maximum health, raised
// server side through the game's own max-health modifier (the Health_Max_Adder attribute that food, rings and armour add
// to), so every client sees it through the game's NetworkHealth. Native: kiln_combat.h max_health_*; evidence
// docs/re/combat.md "Maximum health"; usage docs/kiln/services/combat.md "Maximum health".
using System.Runtime.CompilerServices;
using System.Reflection;
namespace Kiln;

/// <summary>Why <see cref="Combat.RaiseMaxHealth"/>, <see cref="Combat.ReleaseMaxHealth"/> or
/// <see cref="Combat.GetMaxHealth"/> did nothing.</summary>
public enum MaxHealthRefusal
{
    /// <summary>Nothing was refused.</summary>
    None = 0,
    /// <summary>No such entity, or it has no health (a prop).</summary>
    NoHealth = 1,
    /// <summary>A player: their health is saved and recomputed by the game's player programs, so a raise is not supported
    /// for players (use the game's own buffs and gear).</summary>
    Player = 2,
    /// <summary>The value is outside 1..1,000,000,000, or the entity is none.</summary>
    InvalidValue = 3,
    /// <summary>This game build has no max-health modifier Kiln understands (logged at the first server world), or this
    /// Kiln runtime's kiln.combat has no max-health functions (capability <c>combat.max_health</c>).</summary>
    Unavailable = 4,
    /// <summary>4096 other entities are raised already.</summary>
    TooMany = 5,
    /// <summary>No server world runs yet.</summary>
    NoWorld = 6,
    /// <summary>Kiln cannot tell this entity apart from a later one that gets its id (neither kiln.world's generation of
    /// the id nor kiln.spawn's identity stamp could be read), so it never raises it: a raise must never land on another
    /// creature. Since 0.2.0-dev.32.11.</summary>
    NoIdentity = 7,
    /// <summary>The calling mod has unloaded (a late call: code of the mod that outlived it, on a thread, a timer or after an
    /// await), so nothing was changed. Since 1.0.</summary>
    ModUnloaded = 8,
}

/// <summary>An entity's maximum health and Kiln's raise of it (<see cref="Combat.RaiseMaxHealth"/>,
/// <see cref="Combat.ReleaseMaxHealth"/>, <see cref="Combat.GetMaxHealth"/>). When the call was refused
/// (<see cref="Ok"/> false) the numbers are the entity's as far as they could be read, else 0.</summary>
/// <param name="Entity">The entity.</param>
/// <param name="Refusal">Why the call did nothing; <see cref="MaxHealthRefusal.None"/> when it worked.</param>
/// <param name="Current">Health now (after the call).</param>
/// <param name="Max">The maximum now.</param>
/// <param name="Natural">The maximum without Kiln's raise: what the game makes of the creature's level, the player count
/// and its buffs.</param>
/// <param name="Bonus">What Kiln adds now: <c>Max - Natural</c>, 0 when the creature's own maximum is high enough.</param>
/// <param name="Target">The highest "at least" any mod holds on the entity, 0 when none.</param>
/// <param name="OwnTarget">The calling mod's own "at least", 0 when it holds none.</param>
public sealed record MaxHealthResult(EntityId Entity, MaxHealthRefusal Refusal, int Current, int Max, int Natural, int Bonus,
    int Target, int OwnTarget) : IKilnResult
{
    /// <summary>The call worked (<see cref="Refusal"/> is <see cref="MaxHealthRefusal.None"/>).</summary>
    public bool Ok => Refusal == MaxHealthRefusal.None;

    /// <summary>Why the call did nothing; null when it worked.</summary>
    public string? Reason => Refusal switch
    {
        MaxHealthRefusal.None => null,
        MaxHealthRefusal.NoHealth => "no such entity, or it has no health",
        MaxHealthRefusal.Player => "players are not supported: their health is saved and recomputed by the game",
        MaxHealthRefusal.InvalidValue => "the value must be 1 to 1,000,000,000 and the entity not none",
        MaxHealthRefusal.Unavailable => "unavailable: this game build has no max-health modifier Kiln understands, or this Kiln runtime is older (update Kiln)",
        MaxHealthRefusal.TooMany => "4096 other entities are raised already",
        MaxHealthRefusal.NoWorld => "no server world runs yet",
        MaxHealthRefusal.NoIdentity => "Kiln cannot identify this entity (no generation, no spawn stamp), so it is never raised",
        MaxHealthRefusal.ModUnloaded => "the calling mod has unloaded, so nothing was changed",
        _ => $"refused ({Refusal})",
    };

    /// <summary>Current health as a fraction of the maximum (0 when the maximum is 0 or less).</summary>
    public double Fraction => Max > 0 ? (double)Current / Max : 0;

    /// <summary>The values on one line for a log: <c>current/max (natural N + Kiln B)</c>, or the refusal.</summary>
    public override string ToString() => Ok
        ? $"{Entity}: {Current}/{Max} (natural {Natural} + Kiln {Bonus}{(Target > 0 ? $", at least {Target}" : "")})"
        : $"{Entity}: {Reason}";
}

public static unsafe partial class Combat
{
    /// <summary>combat.max_health: <see cref="RaiseMaxHealth"/> works on this build and a server world runs. Reported by
    /// <see cref="CombatCaps"/>.</summary>
    internal const string MaxHealthCapability = CombatCaps.MaxHealth;

    /// <summary>Raises <paramref name="entity"/>'s maximum health to at least <paramref name="atLeast"/>, server side,
    /// through the game's own max-health modifier (the attribute food, rings and armour raise it with): every player's
    /// game sees the new maximum through the game's normal sync. Never lowers it: a creature whose own maximum is already
    /// <paramref name="atLeast"/> or more is unchanged (<see cref="MaxHealthResult.Bonus"/> 0). The current health keeps its
    /// share of the maximum (the game's own rule: a full creature stays full, one at half stays at half).
    /// <para>Held by the calling mod until <see cref="ReleaseMaxHealth"/> or its unload; a second call replaces its value.
    /// Several mods: the highest value wins. Kiln keeps it every step: when the creature's own maximum moves (its level, the
    /// number of players, a buff) Kiln's share follows, and when the game's enemy scaling resets the current health to its
    /// base maximum Kiln puts it back at its share.</para>
    /// <para>For this session only: the game does not save health, so a server restart, a world reload or the creature's
    /// despawn ends it (raise again when your mod sees the creature again). Not for players
    /// (<see cref="MaxHealthRefusal.Player"/>). Kiln's share is its own: the game's and other mods' modifiers of the same
    /// attribute (also negative ones) add to it, and a release removes exactly Kiln's share. Kiln identifies the creature by
    /// its id's generation (else its spawn stamp) each step: another creature that later gets the id is never touched, and
    /// a creature Kiln cannot identify is refused (<see cref="MaxHealthRefusal.NoIdentity"/>).</para></summary>
    /// <param name="entity">A creature, NPC or animal with health.</param>
    /// <param name="atLeast">The maximum it should have at least, 1 to 1,000,000,000.</param>
    /// <returns>The values after the raise; <see cref="MaxHealthResult.Ok"/> false with the refusal otherwise.</returns>
    /// <remarks>Tick thread only. Capability <c>combat.max_health</c>. Since 0.2.0-dev.32.11. A mod that has unloaded raises
    /// nothing (<see cref="MaxHealthRefusal.ModUnloaded"/>, since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.MaxHealth)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MaxHealthResult RaiseMaxHealth(EntityId entity, int atLeast) =>
        MaxHealthCall(entity, MaxHealthOp.Raise, atLeast, "Combat.RaiseMaxHealth", Assembly.GetCallingAssembly());

    /// <summary>Ends the calling mod's <see cref="RaiseMaxHealth"/> of <paramref name="entity"/>: its maximum falls back
    /// to another mod's raise or to its own value at once, the current health keeping its share. Ok also when the mod
    /// held none.</summary>
    /// <remarks>Tick thread only. Capability <c>combat.max_health</c>. Since 0.2.0-dev.32.11.</remarks>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.MaxHealth)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MaxHealthResult ReleaseMaxHealth(EntityId entity) =>
        MaxHealthCall(entity, MaxHealthOp.Release, 0, "Combat.ReleaseMaxHealth", Assembly.GetCallingAssembly());

    /// <summary>The entity's maximum health with Kiln's raise of it (<see cref="MaxHealthResult.Natural"/>,
    /// <see cref="MaxHealthResult.Bonus"/>, the targets). Works on any entity with health (players too: their numbers,
    /// no raise).</summary>
    /// <remarks>Tick thread only. Capability <c>combat.max_health</c>. Since 0.2.0-dev.32.11.</remarks>
    [TickThreadOnly]
    [RequiresCapability(CombatCaps.MaxHealth)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MaxHealthResult GetMaxHealth(EntityId entity) =>
        MaxHealthCall(entity, MaxHealthOp.Get, 0, "Combat.GetMaxHealth", Assembly.GetCallingAssembly());

    private enum MaxHealthOp { Raise, Release, Get }

    private static MaxHealthResult MaxHealthCall(EntityId entity, MaxHealthOp op, int atLeast, string api, Assembly calling)
    {
        Used();
        Services.RequireTickThread(api);
        CombatNative.Require(api);  // kiln.combat missing: KilnUnavailableException, as every Combat member
        var t = CombatNative.V5;
        if (t == null) return new MaxHealthResult(entity, MaxHealthRefusal.Unavailable, 0, 0, 0, 0, 0, 0);  // an older runtime
        // 1..1,000,000,000: anything else is refused here, the native is not asked (0 is never a release)
        if (op == MaxHealthOp.Raise && atLeast is < 1 or > MaxHealthTargetMax)
            return new MaxHealthResult(entity, MaxHealthRefusal.InvalidValue, 0, 0, 0, 0, 0, 0);
        ModContext? mod;
        if (op == MaxHealthOp.Get) ModContext.TryCallerOrRetired(api, calling, out mod, kind: LateCallKind.StillReads);
        else if (!ModContext.TryCallerOrRetired(api, calling, out mod) || (op == MaxHealthOp.Raise && ModContext.LateCall(api, mod)))
            return new MaxHealthResult(entity, MaxHealthRefusal.ModUnloaded, 0, 0, 0, 0, 0, 0);  // a gone mod changes nothing
        var caller = mod?.Owner ?? 0;
        var owner = caller == 0 ? KilnOwnOwner : caller;  // Kiln's own calls (no mod): one shared owner of Kiln's
        CombatNative.MaxHealth m = default;
        m.Size = (uint)sizeof(CombatNative.MaxHealth);
        var rc = op switch
        {
            MaxHealthOp.Raise => t->MaxHealthRaise(owner, entity.Value, atLeast, &m),
            MaxHealthOp.Release => t->MaxHealthRelease(owner, entity.Value, &m),
            _ => t->MaxHealthGet(caller, entity.Value, &m),
        };
        if (rc == CombatNative.ErrWrongThread) throw new InvalidOperationException($"{api}: not on the tick thread");
        var refusal = rc == CombatNative.Ok ? MaxHealthRefusal.None : RefusalOf(m.Refusal, rc);
        if (rc == CombatNative.Ok && op == MaxHealthOp.Raise) WatchMaxHealth(mod);
        return new MaxHealthResult(entity, refusal, m.Current, m.Max, m.Natural, m.Bonus, m.Target, m.OwnTarget);
    }

    /// <summary>KILN_MAX_HEALTH_TARGET_MAX.</summary>
    internal const int MaxHealthTargetMax = 1_000_000_000;

    /// <summary>The owner Kiln's own (mod-less) raises are held under: any non-zero value no mod owner takes (mod owners are
    /// handed out by the core; this one is never released by an unload).</summary>
    internal const ulong KilnOwnOwner = 0x4B494C4E_4D415848;  // "KILNMAXH"

    internal static MaxHealthRefusal RefusalOf(uint refusal, int rc) => refusal switch
    {
        1 => MaxHealthRefusal.NoHealth,
        2 => MaxHealthRefusal.Player,
        3 => MaxHealthRefusal.InvalidValue,
        4 => MaxHealthRefusal.Unavailable,
        5 => MaxHealthRefusal.TooMany,
        6 => MaxHealthRefusal.NoWorld,
        7 => MaxHealthRefusal.NoIdentity,
        _ => rc switch
        {
            CombatNative.ErrNotFound => MaxHealthRefusal.NoHealth,
            CombatNative.ErrInvalidArgument => MaxHealthRefusal.InvalidValue,
            5 => MaxHealthRefusal.TooMany,  // KILN_ERR_BUFFER_TOO_SMALL
            CombatNative.ErrRevoked => MaxHealthRefusal.ModUnloaded,
            _ => MaxHealthRefusal.Unavailable,
        },
    };

    // a mod that raised something: its unload ends its raises (Retire calls the native release_owner)
    private static void WatchMaxHealth(ModContext? mod)
    {
        if (mod is null) return;
        lock (Gate) Watch(mod);
    }
}
