// SPDX-License-Identifier: MIT
// Kiln.PlayerHostility (Kiln 0.2.0-dev.31.33, mod API 0.2.30): which players' attacks can hit which players. The
// public surface is the admin spec's §3.4; the native side is kiln.combat.hostility (PlayerHostilityNative.cs,
// native/services/combat/hostility.cpp). Evidence: docs/re/admin-protect.md section 1.
using System.Runtime.CompilerServices;
using System.Reflection;
namespace Kiln;

/// <summary>Which parts of <see cref="PlayerHostility"/> work here (capabilities <c>combat.pvp</c>,
/// <c>combat.pvp.masks</c>). Since mod API 0.2.30.</summary>
/// <param name="Natives">isEnemy, isFriend and filterFriends are wrapped (direct hits).</param>
/// <param name="Masks">filterFaction and hasFaction are wrapped.</param>
/// <param name="AreaQueries">The faction-mask range queries are wrapped (false in 0.2.30: deferred, with the reason).</param>
/// <param name="HostilePairs">Group pairs declared now, all mods.</param>
/// <param name="HitsMade">Answers the wraps changed to "enemy" since start.</param>
/// <param name="Reason">Why a part is off, or null.</param>
public sealed record PlayerHostilityStatus(bool Natives, bool Masks, bool AreaQueries, int HostilePairs, ulong HitsMade,
                                           string? Reason);

/// <summary>Which players' attacks can hit which players. The game never lets one player's attack hit another (its
/// faction rules make players friends; docs/re/admin-protect.md 1). With a hostile pair declared here, Kiln's wraps of the
/// game's target natives answer "enemy" for that pair, so the hit goes through the game's own damage path: armour,
/// reactions, numbers, EntityHurtEvent, god mode and kill credit as for any hit. Groups are numbers a mod gives players;
/// Kiln knows no teams. Nothing changes until a mod declares a hostile pair. Since mod API 0.2.30.</summary>
/// <remarks>
/// <para>Kiln provides the mechanism; teams, safe zones and whether PvP is on are the mod's choice (Kiln.Admin's Teams
/// &amp; PvP page is one such mod). Refusing or scaling a player's hit stays with <see cref="EntityHurtEvent"/> handlers.</para>
/// <para>Effective rule: a player's attack can hit another player when ANY mod gave both of them a group (they are not
/// the same player) and declared that pair of its groups hostile. A mod's groups and pairs are its own and go when it
/// unloads; a player's groups end when the player leaves (entity ids are reused: set them again at
/// <c>Players.Joined</c>).</para>
/// <para>What v1 covers: weapon swings, projectiles and spells that hit directly (the natives isEnemy, isFriend,
/// filterFriends, and the faction masks of filterFaction and hasFaction). Not in v1: area spells that collect targets by a
/// faction-mask range query, and summons or tamed animals choosing players as targets (their AI is not changed).
/// Server world only: a dedicated server or the host of a local game; vanilla clients see the hit as any hit.</para>
/// </remarks>
/// <example><code>
/// // two teams that can fight each other, and friendly fire off
/// PlayerHostility.SetGroup(alice, 1);
/// PlayerHostility.SetGroup(bob, 2);
/// PlayerHostility.SetHostile(1, 2);
/// </code></example>
[ServerOnly]
public static unsafe class PlayerHostility
{
    /// <summary>The highest group number.</summary>
    public const int MaxGroup = 4095;

    private static readonly object Gate = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    /// <summary>The wraps are in (capability <c>combat.pvp</c>).</summary>
    [AnyThread]
    public static bool Available
    {
        get { HostilityCaps.Rows.Ensure(); return HostilityNative.Read() is { Natives: not 0 }; }
    }

    /// <summary>Which parts work here, each false one with its reason.</summary>
    [AnyThread]
    public static PlayerHostilityStatus Status
    {
        get
        {
            HostilityCaps.Rows.Ensure();
            if (HostilityNative.Read() is not { } s)
                return new PlayerHostilityStatus(false, false, false, 0, 0,
                    "kiln.combat.hostility is not loaded (a kiln-combat.dll older than 0.2.0-dev.31.33, or none)");
            var reason = HostilityNative.Reason(s);
            if (reason.Length == 0) reason = AreaQueriesDeferred;
            else reason += "; " + AreaQueriesDeferred;
            return new PlayerHostilityStatus(s.Natives != 0, s.Masks != 0, s.AreaQueries != 0, (int)s.HostilePairs, s.HitsMade, reason);
        }
    }

    internal const string AreaQueriesDeferred =
        "the faction-mask range queries (area spells) are not wrapped in mod API 0.2.30: they come after the census of the game's attack programs";

    /// <summary>Puts a player in one of this mod's groups (1..<see cref="MaxGroup"/>), until the player leaves, the mod
    /// clears it or unloads. 0 clears.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Group out of range.</exception>
    /// <exception cref="ArgumentException">Not a player entity.</exception>
    /// <exception cref="KilnUnavailableException">A group other than 0 while <c>combat.pvp</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or on a joined client.</exception>
    [TickThreadOnly]
    [RequiresCapability(HostilityCaps.Pvp)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetGroup(EntityId player, int group) => SetGroupFor(Assembly.GetCallingAssembly(), player, group);

    private static void SetGroupFor(Assembly calling, EntityId player, int group)
    {
        if (group is < 0 or > MaxGroup)
            throw new ArgumentOutOfRangeException(nameof(group), group, $"PlayerHostility.SetGroup: a group is 1 to {MaxGroup} (0 clears)");
        if (!player.IsPlayer)
            throw new ArgumentException($"PlayerHostility.SetGroup: {player} is not a player entity (1 to 1023)", nameof(player));
        var t = Table("SetGroup", require: group != 0);
        if (t == null) return;  // nothing to clear without the service
        if (!TryOwner("PlayerHostility.SetGroup", calling, adds: group != 0, out var owner)) return;
        Check(t->SetGroup(owner, player.Value, (uint)group), "SetGroup");
    }

    /// <summary>Takes a player out of this mod's group (as <c>SetGroup(player, 0)</c>).</summary>
    /// <exception cref="ArgumentException">Not a player entity.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearGroup(EntityId player) => SetGroupFor(Assembly.GetCallingAssembly(), player, 0);

    /// <summary>This mod's group of the player; 0 = none.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static int GroupOf(EntityId player)
    {
        Services.RequireTickThread("PlayerHostility.GroupOf");
        var t = HostilityNative.T;
        if (t == null || !player.IsPlayer) return 0;
        ModContext.TryCallerOrRetired("PlayerHostility.GroupOf", Assembly.GetCallingAssembly(), out var mod, kind: LateCallKind.StillReads);
        return (int)t->GroupOf(mod?.Owner ?? 0, player.Value);
    }

    /// <summary>Declares (or withdraws) that players of <paramref name="groupA"/> and <paramref name="groupB"/> can hit
    /// each other (symmetric). <c>groupA == groupB</c> is friendly fire inside a group. Group 0 is never hostile.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A group outside 1..MaxGroup.</exception>
    /// <exception cref="KilnUnavailableException">Declaring a pair while <c>combat.pvp</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or on a joined client.</exception>
    [TickThreadOnly]
    [RequiresCapability(HostilityCaps.Pvp)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetHostile(int groupA, int groupB, bool hostile = true)
    {
        if (groupA is < 1 or > MaxGroup)
            throw new ArgumentOutOfRangeException(nameof(groupA), groupA, $"PlayerHostility.SetHostile: a group is 1 to {MaxGroup}");
        if (groupB is < 1 or > MaxGroup)
            throw new ArgumentOutOfRangeException(nameof(groupB), groupB, $"PlayerHostility.SetHostile: a group is 1 to {MaxGroup}");
        var t = Table("SetHostile", require: hostile);
        if (t == null) return;
        if (!TryOwner("PlayerHostility.SetHostile", Assembly.GetCallingAssembly(), adds: hostile, out var owner)) return;
        Check(t->SetHostile(owner, (uint)groupA, (uint)groupB, hostile ? (byte)1 : (byte)0), "SetHostile");
    }

    /// <summary>Withdraws every group and pair of this mod.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Clear()
    {
        var t = Table("Clear", require: false);
        if (t == null) return;
        if (!TryOwner("PlayerHostility.Clear", Assembly.GetCallingAssembly(), adds: false, out var owner)) return;
        Check(t->ClearOwner(owner), "Clear");
    }

    /// <summary>The effective answer for an attacker's root player and a target player (any mod).</summary>
    /// <remarks>Pass the attacking player (the root of an attack, as <see cref="EntityHurtEvent"/> reports the attacker);
    /// false for any entity that is not a player.</remarks>
    [AnyThread]
    public static bool IsHostile(EntityId attacker, EntityId target)
    {
        var t = HostilityNative.T;
        return t != null && attacker.IsPlayer && target.IsPlayer && t->IsHostile(attacker.Value, target.Value) != 0;
    }

    // ---- internals ----

    // The table for a change, after the side and thread checks; null without the service when `require` is false.
    private static HostilityNative.Table* Table(string api, bool require)
    {
        if (ActionSpeedState.IsJoinedClient())
            throw new InvalidOperationException(
                $"PlayerHostility.{api}: a joined client cannot change hostility; the host or the server decides who can hit whom");
        Services.RequireTickThread($"PlayerHostility.{api}");
        var t = HostilityNative.T;
        if (!require) return t;
        if (t == null || HostilityNative.Read() is not { Natives: not 0 })
            throw HostilityCaps.Off(HostilityCaps.Pvp, $"PlayerHostility.{api}: " + HostilityCaps.Why());
        return t;
    }

    // The owner a change is filed under; what a mod declares is withdrawn when it unloads. False: do nothing (1.0: a late
    // call, or the retired instance declaring something). Withdrawing needs no watch.
    private static bool TryOwner(string api, Assembly calling, bool adds, out ulong owner)
    {
        owner = 0;
        if (!ModContext.TryCallerOrRetired(api, calling, out var mod) || (adds && ModContext.LateCall(api, mod))) return false;
        if (mod is null) return true;
        owner = mod.Owner;
        if (!adds) return true;
        lock (Gate)
        {
            if (Watched.Contains(mod)) return !mod.Gone;
            if (!mod.TryOnRetiring(() => Retire(mod))) return false;
            Watched.Add(mod);
            return true;
        }
    }

    private static void Retire(ModContext mod)
    {
        lock (Gate) Watched.Remove(mod);
        var t = HostilityNative.T;
        if (t != null && mod.Owner != 0) t->ClearOwner(mod.Owner);
    }

    private static void Check(int rc, string api)
    {
        switch (rc)
        {
            case HostilityNative.Ok: return;
            case HostilityNative.ErrInvalidArgument: throw new ArgumentException($"PlayerHostility.{api}: refused by kiln.combat.hostility (invalid argument)");
            case HostilityNative.ErrWrongThread: throw new InvalidOperationException($"PlayerHostility.{api} must be called on the tick thread");
            default: throw new InvalidOperationException($"PlayerHostility.{api} failed (kiln error {rc})");
        }
    }
}

/// <summary>Kiln.PlayerHostility's capability rows: <c>combat.pvp</c> and <c>combat.pvp.masks</c> are sigdb features (the
/// core's rows), lowered here when kiln.combat.hostility cannot serve them.</summary>
internal static unsafe class HostilityCaps
{
    public const string Service = HostilityNative.Name;
    public const string Pvp = "combat.pvp";
    public const string Masks = "combat.pvp.masks";

    internal static readonly ServiceCapRows Rows = new(Service, Report);

    private static void Report()
    {
        if (HostilityNative.Read() is not { } s)
        {
            var (reason, text) = ServiceCaps.Cause(CapabilityReason.ServiceMissing,
                "kiln.combat.hostility is not loaded (a kiln-combat.dll older than 0.2.0-dev.31.33, or none)", Service);
            ServiceCaps.Lower(Pvp, reason, text);
            ServiceCaps.Lower(Masks, reason, text);
            return;
        }
        var why = HostilityNative.Reason(s);
        if (s.Natives == 0) ServiceCaps.LowerOff(Pvp, CapabilityReason.Faulted, why.Length > 0 ? why : "see kiln.log (hostility:)");
        if (s.Masks == 0) ServiceCaps.LowerOff(Masks, CapabilityReason.Faulted, why.Length > 0 ? why : "see kiln.log (hostility:)");
    }

    public static string Why()
    {
        if (HostilityNative.Read() is not { } s) return "kiln.combat.hostility is not loaded (update Kiln)";
        var why = HostilityNative.Reason(s);
        return why.Length > 0 ? why : "combat.pvp is off on this game build";
    }

    public static KilnUnavailableException Off(string capability, string detail)
    {
        Rows.Ensure();
        return ServiceCaps.Unavailable(capability, detail);
    }
}
