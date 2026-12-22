// SPDX-License-Identifier: MIT
// Combat.Shelter (0.2.0-dev.32.1): a player who is no one's target. The native side is kiln.combat.shelter
// (native/core/abi/services/kiln_combat_shelter.h, native/services/combat/shelter.cpp): the villager guard's civilian path
// (no hit lands on him, he is no one's target) extended to players. Asked for Kilnwarden's calm zones (Kiln.Admin).
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Kiln;

public static unsafe partial class Combat
{
    private static readonly object ShelterGate = new();
    private static readonly HashSet<ModContext> ShelterMods = new(ReferenceEqualityComparer.Instance);

    /// <summary>Makes a player no one's target until the returned handle is disposed: no hit of a creature that is not on
    /// the players' side lands on them (melee, projectiles and area hits are dropped before they apply: no damage, no
    /// stagger, no hit number), and enemies don't pick them as a target and let go of one they have.</summary>
    /// <remarks>
    /// <para>Holds are counted: each call is one hold, from any number of mods, and the player stays sheltered while any is
    /// left. Disposing a handle twice, or after the hold already ended, does nothing. A mod's holds end when it unloads,
    /// every hold on a player ends when the player leaves, and all of them when the server world stops; shelter the
    /// player again after <c>Players.Joined</c> if you still want it.</para>
    /// <para>Unchanged: hits of players (player against player is <see cref="PlayerHostility"/>'s), of pets, allies and
    /// villagers (the players' side), of traps and hazards (spikes, mines, saw blades, fog barrels: no creature behind
    /// them), the player's own hits on creatures, heals, and damage that is no hit (falls, drowning, the Shroud).</para>
    /// <para>Status effects: an enemy's buffs and debuffs (poison, burning, acid, frost, tar, its Shroud) are not applied to
    /// a sheltered player either, whoever its attack was aimed at, and a lingering acid, fire or fog pool it left gives
    /// them none while that enemy is in the world (a pool whose enemy is gone is judged by its own Faction; most pools have
    /// none, so theirs apply). Applied as before: the player's own buffs (food, potions, spells), those of other players, pets, allies
    /// and villagers, a trap's or hazard's (a fire trap's burn, a fog barrel's Shroud), and environmental ones (a campfire,
    /// a jump pad, the ground, water, cold, hunger). Not covered: an enemy's debuff already running when the hold starts
    /// stays until it runs out (its damage ticks are the enemy's hits, so they drop; a slow of its own keeps working; remove
    /// it with <c>Abilities.RemoveBuff</c> if your mod wants it gone), and an enemy's
    /// area that changes an attribute directly instead of with a buff (a fog zone's drain of the Shroud timer, a shock
    /// wave's mana).</para>
    /// <para>Kiln provides the mechanism; where it applies (a safe zone, a cutscene, an AFK rule) is the mod's choice.</para>
    /// <para>Capability <c>combat.shelter</c>: on when the hits part works here. Its text says whether the aggro part does
    /// too (<c>aggro: true</c>; <c>aggro: false (why)</c> when kiln.npcai's faction hooks or the reflected aggro layout are
    /// not there: then hits are still dropped, but enemies may keep chasing and swinging), and the buffs part
    /// (<c>buffs: true</c>; <c>buffs: false (why)</c> when the game's applyBuff does not match on this build or
    /// kiln.abilities has no native attachments: then enemies' debuffs still land). A target another mod holds with
    /// <c>CreatureRef.PreferTarget</c> is kept (its hits still drop). Server world only (a dedicated server or the host of a
    /// local game).</para>
    /// </remarks>
    /// <param name="player">A player entity (1 to 1023) in the server world.</param>
    /// <returns>The hold; dispose it to end it.</returns>
    /// <exception cref="ArgumentException">Not a player entity.</exception>
    /// <exception cref="KilnUnavailableException"><c>combat.shelter</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, on a joined client, or the player is not in the
    /// server world.</exception>
    /// <example><code>
    /// IDisposable? calm = null;
    /// if (inside &amp;&amp; calm is null) calm = Combat.Shelter(player);
    /// else if (!inside) { calm?.Dispose(); calm = null; }
    /// </code></example>
    [TickThreadOnly]
    [RequiresCapability("combat.shelter")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable Shelter(EntityId player)
    {
        Used();
        if (!player.IsPlayer)
            throw new ArgumentException($"Combat.Shelter: {player} is not a player entity (1 to 1023)", nameof(player));
        if (ActionSpeedState.IsJoinedClient())
            throw new InvalidOperationException("Combat.Shelter: a joined client cannot shelter a player; the host or the server decides");
        Services.RequireTickThread("Combat.Shelter");
        var t = ShelterNative.T;
        if (t == null || ShelterNative.Read() is not { Hits: not 0 })
            throw CombatCaps.Off(ShelterNative.Row, "Combat.Shelter: " + ShelterNative.Why());
        // a gone mod shelters no one (1.0): the handle holds nothing
        if (!ModContext.TryCallerOrRetired("Combat.Shelter", Assembly.GetCallingAssembly(), out var mod) ||
            ModContext.LateCall("Combat.Shelter", mod) || !WatchShelter(mod))
            return InertHandle.Instance;
        ulong id = 0;
        var rc = t->Hold(mod?.Owner ?? 0, player.Value, &id);
        switch (rc)
        {
            case ShelterNative.Ok: return new ShelterHold(id, player);
            case ShelterNative.ErrNotFound: throw new InvalidOperationException($"Combat.Shelter: {player} is not in the server world");
            case ShelterNative.ErrWrongThread: throw new InvalidOperationException("Combat.Shelter must be called on the tick thread");
            case ShelterNative.ErrBufferTooSmall: throw new InvalidOperationException("Combat.Shelter: 65536 shelter holds already (dispose the ones you no longer need)");
            case ShelterNative.ErrUnavailable: throw CombatCaps.Off(ShelterNative.Row, "Combat.Shelter: " + ShelterNative.Why());
            default: throw new InvalidOperationException($"Combat.Shelter({player}) failed (kiln error {rc})");
        }
    }

    /// <summary>The player is sheltered now (<see cref="Shelter"/>, any mod). False for any entity that is not a player, and
    /// without kiln.combat.shelter.</summary>
    [AnyThread]
    public static bool IsSheltered(EntityId entity)
    {
        var t = ShelterNative.T;
        return t != null && entity.IsPlayer && t->Sheltered(entity.Value) != 0;
    }

    // The mod's holds end when it unloads. False for one that has unloaded.
    private static bool WatchShelter(ModContext? mod)
    {
        if (mod is null) return true;
        lock (ShelterGate)
        {
            if (ShelterMods.Contains(mod)) return !mod.Gone;
            if (!mod.TryOnRetiring(() => RetireShelter(mod))) return false;
            ShelterMods.Add(mod);
            return true;
        }
    }

    private static void RetireShelter(ModContext mod)
    {
        lock (ShelterGate) ShelterMods.Remove(mod);
        var t = ShelterNative.T;
        if (t != null && mod.Owner != 0) t->ReleaseOwner(mod.Owner);
    }

    // One hold: ends once, from any thread (the native release takes a lock; an ended id is a no-op there too).
    private sealed class ShelterHold(ulong id, EntityId player) : IDisposable
    {
        private ulong _id = id;

        public void Dispose()
        {
            var id = Interlocked.Exchange(ref _id, 0);
            if (id == 0) return;
            var t = ShelterNative.T;
            if (t != null) t->Release(id);
        }

        public override string ToString() => $"shelter of {player}{(Volatile.Read(ref _id) == 0 ? " (ended)" : "")}";
    }
}

/// <summary>The native kiln.combat.shelter table (native/core/abi/services/kiln_combat_shelter.h). Field order and types
/// must match.</summary>
internal static unsafe class ShelterNative
{
    public const string Name = "kiln.combat.shelter";
    public const uint Version = 1;
    /// <summary>The capability row (reported by kiln-combat.dll at its load).</summary>
    public const string Row = "combat.shelter";
    public const int Ok = 0, ErrInvalidArgument = 1, ErrNotFound = 2, ErrUnavailable = 3, ErrWrongThread = 4, ErrBufferTooSmall = 5;

    /// <summary>KilnShelterStatus (256 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, Hits, Aggro, Players, Holds, Buffs;
        public ulong DroppedHits, ClearedSlots, DroppedTargets, KeptTargets, Ended, DroppedBuffs;
        public fixed byte Detail[DetailSize];
    }

    /// <summary>KilnShelterStatus.detail's bytes.</summary>
    public const int DetailSize = 184;

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong*, int> Hold;
        public delegate* unmanaged[Cdecl]<ulong, int> Release;
        public delegate* unmanaged[Cdecl]<ulong, uint> ReleaseOwner;
        public delegate* unmanaged[Cdecl]<uint, uint> Sheltered;
        public delegate* unmanaged[Cdecl]<uint*, uint, uint> List;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    static ShelterNative()
    {
        if (sizeof(Status) != 256) throw new InvalidOperationException($"Kiln.Combat: shelter status is {sizeof(Status)} bytes, expected 256");
    }

    private static Table* _t;

    /// <summary>The table, or null when kiln.combat.shelter is not there (an older kiln-combat.dll, or none).</summary>
    public static Table* T => _t != null ? _t : _t = Services.Get<Table>(Name, Version);

    public static Status? Read()
    {
        var t = T;
        if (t == null || t->GetStatus == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        return t->GetStatus(&s) == Ok ? s : null;
    }

    public static string Detail(Status s)
    {
        var p = s.Detail;
        var n = 0;
        while (n < DetailSize && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n);
    }

    /// <summary>Why <see cref="Combat.Shelter"/> refuses here.</summary>
    public static string Why()
    {
        if (T == null) return "kiln.combat.shelter is not loaded (a kiln-combat.dll older than the dev.32 shelter, or none)";
        if (Read() is not { } s) return "kiln.combat.shelter gave no status";
        var d = Detail(s);
        return s.Hits == 0 ? (d.Length > 0 ? d : "the shelter needs the hit hook (combat.hits)") : "";
    }
}

/// <summary>combat.shelter in the capability registry: kiln-combat.dll reports it at its load (on with the hit hook; the
/// text says whether the aggro and buffs parts run). Kiln.Combat lowers it only when that table is missing (an older or no
/// kiln-combat.dll), so the row names the cause instead of not being there.</summary>
internal static unsafe class ShelterCaps
{
    internal static readonly ServiceCapRows Rows = new(ShelterNative.Name, Report);

    private static void Report()
    {
        if (ShelterNative.T != null) return;  // the native row stands
        var (reason, text) = ServiceCaps.Cause(CapabilityReason.ServiceOlder,
            "kiln.combat.shelter is not loaded (a kiln-combat.dll older than the dev.32 shelter, or none)", CombatNative.Name);
        ServiceCaps.Lower(ShelterNative.Row, reason, text);
    }
}
