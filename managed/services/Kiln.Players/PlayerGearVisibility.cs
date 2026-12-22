// SPDX-License-Identifier: MIT
// Gear flags are read and written through PlayerState. Only verified slots enter the world's character sidecar.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>The five armour visibility slots controlled by the game's per-character gear hide flags.</summary>
[Flags]
public enum PlayerGearSlots : uint
{
    /// <summary>No gear slots.</summary>
    None = 0,

    /// <summary>The helmet slot (<see cref="PlayerStateId.HideHelmet"/>).</summary>
    Helmet = 1u << 0,

    /// <summary>The upper body armour slot (<see cref="PlayerStateId.HideUpperbodyArmour"/>).</summary>
    UpperBody = 1u << 1,

    /// <summary>The lower body armour slot (<see cref="PlayerStateId.HideLowerbodyArmour"/>).</summary>
    LowerBody = 1u << 2,

    /// <summary>The feet armour slot (<see cref="PlayerStateId.HideFeetArmour"/>).</summary>
    Feet = 1u << 3,

    /// <summary>The gloves slot (<see cref="PlayerStateId.HideGloves"/>).</summary>
    Gloves = 1u << 4,

    /// <summary>All five armour visibility slots.</summary>
    All = Helmet | UpperBody | LowerBody | Feet | Gloves,
}

/// <summary>What became of a per-slot gear visibility write (<see cref="PlayerGearVisibilityResult.Status"/>).</summary>
public enum PlayerGearVisibilityStatus : uint
{
    /// <summary>Written through the server world's tracked write path (<c>PlayerState.playerStateMask</c>).</summary>
    Written = 0,

    /// <summary>Every requested slot already held the requested visibility state; nothing was written or marked.</summary>
    Unchanged = 1,

    /// <summary>The player left, the slot changed hands, or the server world changed before confirmation.</summary>
    StaleSession = 2,

    /// <summary>The entity does not exist or lacks <c>PlayerState</c>.</summary>
    NoComponent = 3,

    /// <summary>The live <c>PlayerState</c> component does not match the reflected layout.</summary>
    OutOfRange = 4,

    /// <summary>Refused before writing by a guarded layout/session check or by the tracked-write program.</summary>
    Refused = 5,

    /// <summary>A guarded read or tracked write faulted; the component was left unchanged.</summary>
    Faulted = 6,

    /// <summary>Never ran: the server world closed or the tracked-write program is unavailable.</summary>
    Dropped = 7,
}

/// <summary>Immutable snapshot of a player's per-slot gear visibility read from <c>PlayerState.playerStateMask</c>.</summary>
/// <param name="Known">Which gear visibility slots were resolved and read on this build.</param>
/// <param name="Hidden">Which known slots are currently hidden (a set bit means hidden; clear means shown).</param>
/// <param name="Source">Where the read came from (server authority, client prediction, or replicated client world).</param>
public readonly record struct PlayerGearVisibility(PlayerGearSlots Known, PlayerGearSlots Hidden, PlayerStateOrigin Source)
{
    /// <summary>The known slots that are currently shown.</summary>
    public PlayerGearSlots Shown => Known & ~Hidden;

    /// <summary>True when <paramref name="slots"/> is non-empty, every requested slot is in <see cref="Known"/>, and all
    /// of them are currently hidden.</summary>
    /// <param name="slots">One or more gear visibility slots.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> contains unknown bits.</exception>
    public bool IsHidden(PlayerGearSlots slots)
    {
        PlayerGearVisibilityRuntime.CheckOptionalMask(slots, nameof(slots));
        return slots != PlayerGearSlots.None && (Known & slots) == slots && (Hidden & slots) == slots;
    }

    /// <summary>True when <paramref name="slots"/> is non-empty, every requested slot is in <see cref="Known"/>, and none
    /// of them are currently hidden.</summary>
    /// <param name="slots">One or more gear visibility slots.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> contains unknown bits.</exception>
    public bool IsShown(PlayerGearSlots slots)
    {
        PlayerGearVisibilityRuntime.CheckOptionalMask(slots, nameof(slots));
        return slots != PlayerGearSlots.None && (Known & slots) == slots && (Hidden & slots) == PlayerGearSlots.None;
    }

    /// <summary>Checks one named gear visibility slot: true if hidden, false if shown, null if unknown on this build.</summary>
    /// <param name="slot">Exactly one slot of <see cref="PlayerGearSlots"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is not a single named slot.</exception>
    public bool? CheckHidden(PlayerGearSlots slot)
    {
        if (!PlayerGearVisibilityRuntime.IsSingleSlot(slot))
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "Choose exactly one named gear visibility slot.");
        return (Known & slot) == slot ? (Hidden & slot) != PlayerGearSlots.None : null;
    }

    /// <summary>Human-readable summary of hidden gear slots (never null).</summary>
    public string DisplayName => Known == PlayerGearSlots.None
        ? "Unknown"
        : (Hidden & Known) == PlayerGearSlots.None
            ? "All shown"
            : "Hidden: " + PlayerGearVisibilityRuntime.FormatSlots(Hidden & Known);
}

/// <summary>The answer to a per-slot gear visibility write (<see cref="PlayerStates.SetGearVisibility(EntityId, PlayerGearSlots, bool)"/>
/// and its overloads). <see cref="Ok"/> is false with a <see cref="Reason"/> when the write did not apply.</summary>
/// <param name="Entity">The player entity the write targeted.</param>
/// <param name="Slots">The gear slots the call asked to update.</param>
/// <param name="RequestedHidden">The requested hidden bitmask restricted to <paramref name="Slots"/>.</param>
/// <param name="BeforeHidden">The hidden slots read right before the write; null when nothing was read.</param>
/// <param name="AfterHidden">The hidden slots right after the write; null when nothing was read.</param>
/// <param name="Status">What became of the write.</param>
/// <param name="Reason">Why it did not happen; null when <see cref="Ok"/>.</param>
/// <param name="Kept">Whether all requested flags still matched at server readback after another game update.
/// Null if a check was unavailable. A player's game client sends its own Hide settings with every input and the game
/// copies them into these flags each step; since 0.2.0-dev.33.4 Kiln holds the requested slots in the server's copy of
/// those settings, so a write lasts on a real player too, until <see cref="PlayerStates.ReleaseGear(EntityId, PlayerGearSlots)"/>
/// hands the slots back. This does not establish what a client rendered.</param>
/// <param name="SaveTracked">Whether the engine's write-tracking bit marks <c>PlayerState</c> for saves on this build; null when unknown.</param>
/// <param name="ReplicationTracked">Whether the engine's write-tracking bit marks <c>PlayerState</c> for replication on this build; null when unknown.</param>
/// <param name="Persisted">True when all requested slots were recorded in the current world's in-memory
/// character data for the next save. This is not a disk commit receipt. False for an unconfirmed, superseded
/// or session-only change. Null when the request did not reach the component.</param>
[ServerOnly]
public sealed record PlayerGearVisibilityResult(
    EntityId Entity,
    PlayerGearSlots Slots,
    PlayerGearSlots RequestedHidden,
    PlayerGearSlots? BeforeHidden,
    PlayerGearSlots? AfterHidden,
    PlayerGearVisibilityStatus Status,
    string? Reason,
    bool? Kept,
    bool? SaveTracked,
    bool? ReplicationTracked,
    bool? Persisted) : IKilnResult
{
    /// <summary>True when all requested slots were confirmed in the same session at readback.</summary>
    public bool Ok => (Status is PlayerGearVisibilityStatus.Written or PlayerGearVisibilityStatus.Unchanged)
        && Kept == true && Reason is null;

    /// <summary>True when the write changed a slot, even if a later update overwrote it.</summary>
    public bool Changed => Status == PlayerGearVisibilityStatus.Written
        && BeforeHidden is { } before && AfterHidden is { } after
        && (before & Slots) != (after & Slots);

    /// <summary>Human-readable summary of the write outcome (never null).</summary>
    public string DisplayName => Ok
        ? $"{Status} ({PlayerGearVisibilityRuntime.FormatSlots(Slots)})"
        : string.IsNullOrEmpty(Reason) ? Status.ToString() : $"{Status}: {Reason}";
}

public static unsafe partial class PlayerStates
{
    /// <summary>Capability row for per-slot gear visibility writes (<c>players.gear_visibility</c>): requires
    /// <c>kiln.playerstate</c>, <c>kiln.types</c> reflection for <c>PlayerState.playerStateMask</c> and all five
    /// <c>PlayerFlags.Hide*</c> bits, <c>players.records</c>, and a running server world with tracked writes ready for
    /// <c>PlayerState</c>.</summary>
    public const string GearVisibilityCapability = "players.gear_visibility";

    /// <summary>Reads the player's current per-slot gear visibility from <c>PlayerState.playerStateMask</c>. Returns null
    /// when the entity has no readable <c>PlayerState</c> or the native build lacks gear visibility support. World's thread.</summary>
    /// <param name="player">A player entity id.</param>
    /// <exception cref="InvalidOperationException">Called off the world's thread.</exception>
    [TickThreadOnly]
    public static PlayerGearVisibility? GearVisibilityOf(EntityId player) =>
        PlayerGearVisibilityRuntime.Read(player);

    /// <summary>Requests a tracked server write for the selected slots. Check the result for server readback and
    /// whether the character record was updated for the next world save.</summary>
    /// <param name="player">An in-game player entity (1 to 1023) on the server world.</param>
    /// <param name="slots">One or more gear slots to update.</param>
    /// <param name="hidden">True to hide every slot in <paramref name="slots"/>; false to show them.</param>
    /// <returns>The tracked-write outcome, including per-bit readback (<see cref="PlayerGearVisibilityResult.Kept"/>) and
    /// persistence status (<see cref="PlayerGearVisibilityResult.Persisted"/>).</returns>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(GearVisibilityCapability)]
    public static Task<PlayerGearVisibilityResult> SetGearVisibility(EntityId player, PlayerGearSlots slots, bool hidden) =>
        SetGearVisibility(player, slots, hidden ? slots : PlayerGearSlots.None);

    /// <summary>Atomically updates all gear slots selected by <paramref name="slots"/> to the hidden/shown states in
    /// <paramref name="hidden"/> (restricted to <paramref name="slots"/>) in one tracked write, preserving untouched slots
    /// and all unrelated <c>PlayerState.playerStateMask</c> flags.</summary>
    /// <param name="player">An in-game player entity (1 to 1023) on the server world.</param>
    /// <param name="slots">One or more gear slots to update.</param>
    /// <param name="hidden">Bitmask of which slots in <paramref name="slots"/> should be hidden (bits outside <paramref name="slots"/> are ignored).</param>
    /// <returns>The tracked-write outcome.</returns>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or unknown, or <paramref name="hidden"/> contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(GearVisibilityCapability)]
    public static Task<PlayerGearVisibilityResult> SetGearVisibility(EntityId player, PlayerGearSlots slots, PlayerGearSlots hidden) =>
        PlayerGearVisibilityRuntime.SetByEntity(player, slots, hidden, "PlayerStates.SetGearVisibility");

    /// <summary>Session-pinned overload of <see cref="SetGearVisibility(EntityId, PlayerGearSlots, bool)"/>: verifies that
    /// <paramref name="player"/> is still the live session occupying that entity slot before submitting and applying,
    /// returning <see cref="PlayerGearVisibilityStatus.StaleSession"/> if the player left or the slot changed hands.</summary>
    /// <param name="player">The player snapshot whose live session should be updated.</param>
    /// <param name="slots">One or more gear slots to update.</param>
    /// <param name="hidden">True to hide every slot in <paramref name="slots"/>; false to show them.</param>
    /// <returns>The tracked-write outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="player"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(GearVisibilityCapability)]
    public static Task<PlayerGearVisibilityResult> SetGearVisibility(Player player, PlayerGearSlots slots, bool hidden) =>
        SetGearVisibility(player, slots, hidden ? slots : PlayerGearSlots.None);

    /// <summary>Session-pinned batch overload of <see cref="SetGearVisibility(EntityId, PlayerGearSlots, PlayerGearSlots)"/>.</summary>
    /// <param name="player">The player snapshot whose live session should be updated.</param>
    /// <param name="slots">One or more gear slots to update.</param>
    /// <param name="hidden">Bitmask of which slots in <paramref name="slots"/> should be hidden.</param>
    /// <returns>The tracked-write outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="player"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or unknown, or <paramref name="hidden"/> contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(GearVisibilityCapability)]
    public static Task<PlayerGearVisibilityResult> SetGearVisibility(Player player, PlayerGearSlots slots, PlayerGearSlots hidden) =>
        PlayerGearVisibilityRuntime.SetByPlayer(player, slots, hidden, "PlayerStates.SetGearVisibility");

    /// <summary>Identity-checked overload of <see cref="SetGearVisibility(EntityId, PlayerGearSlots, bool)"/> for a
    /// <see cref="PlayerRef"/>: refuses offline or stale session references with
    /// <see cref="PlayerGearVisibilityStatus.StaleSession"/>.</summary>
    /// <param name="player">The player reference to update.</param>
    /// <param name="slots">One or more gear slots to update.</param>
    /// <param name="hidden">True to hide every slot in <paramref name="slots"/>; false to show them.</param>
    /// <returns>The tracked-write outcome.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(GearVisibilityCapability)]
    public static Task<PlayerGearVisibilityResult> SetGearVisibility(PlayerRef player, PlayerGearSlots slots, bool hidden) =>
        SetGearVisibility(player, slots, hidden ? slots : PlayerGearSlots.None);

    /// <summary>Identity-checked batch overload of <see cref="SetGearVisibility(EntityId, PlayerGearSlots, PlayerGearSlots)"/>
    /// for a <see cref="PlayerRef"/>.</summary>
    /// <param name="player">The player reference to update.</param>
    /// <param name="slots">One or more gear slots to update.</param>
    /// <param name="hidden">Bitmask of which slots in <paramref name="slots"/> should be hidden.</param>
    /// <returns>The tracked-write outcome.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or unknown, or <paramref name="hidden"/> contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(GearVisibilityCapability)]
    public static Task<PlayerGearVisibilityResult> SetGearVisibility(PlayerRef player, PlayerGearSlots slots, PlayerGearSlots hidden) =>
        PlayerGearVisibilityRuntime.SetByRef(player, slots, hidden, "PlayerStates.SetGearVisibility");

    /// <summary>Hands gear slots back to the player (since 0.2.0-dev.33.4). A write with
    /// <see cref="SetGearVisibility(EntityId, PlayerGearSlots, PlayerGearSlots)"/> holds its slots against the player's own
    /// Hide settings and is restored each time the character joins; this ends both for <paramref name="slots"/>. From the
    /// next step the player's own Hide settings decide those slots again, and Kiln no longer restores them on join. A slot
    /// that was never written is fine. Nothing is written now.</summary>
    /// <param name="player">An in-game player entity (1 to 1023) on the server world.</param>
    /// <param name="slots">One or more gear slots to hand back.</param>
    /// <returns>True when the slots are handed back for this session and the character's saved choice no longer names
    /// them. False when the player is not in game, or the saved choice could not be changed (kiln.log says why; the slots
    /// are still handed back for this session).</returns>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(GearVisibilityCapability)]
    public static bool ReleaseGear(EntityId player, PlayerGearSlots slots) =>
        PlayerGearVisibilityRuntime.ReleaseByEntity(player, slots, "PlayerStates.ReleaseGear");

    /// <summary>Session-pinned overload of <see cref="ReleaseGear(EntityId, PlayerGearSlots)"/>: returns false when that
    /// session ended or the entity slot changed hands (since 0.2.0-dev.33.4).</summary>
    /// <param name="player">A live player snapshot.</param>
    /// <param name="slots">One or more gear slots to hand back.</param>
    /// <returns>See <see cref="ReleaseGear(EntityId, PlayerGearSlots)"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="player"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(GearVisibilityCapability)]
    public static bool ReleaseGear(Player player, PlayerGearSlots slots) =>
        PlayerGearVisibilityRuntime.ReleaseByPlayer(player, slots, "PlayerStates.ReleaseGear");
}

public sealed partial record Player
{
    /// <summary>Current per-slot gear visibility read from <c>PlayerState.playerStateMask</c>; null when unreadable.
    /// World's thread.</summary>
    [TickThreadOnly]
    public PlayerGearVisibility? GearVisibility => PlayerGearVisibilityRuntime.Read(this);

    /// <summary>Hides or shows the specified gear slots for this live player session (see
    /// <see cref="PlayerStates.SetGearVisibility(Player, PlayerGearSlots, bool)"/>).</summary>
    /// <param name="slots">One or more gear slots to update.</param>
    /// <param name="hidden">True to hide; false to show.</param>
    /// <returns>The tracked-write outcome.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PlayerStates.GearVisibilityCapability)]
    public Task<PlayerGearVisibilityResult> SetGearVisibility(PlayerGearSlots slots, bool hidden) =>
        PlayerGearVisibilityRuntime.SetByPlayer(this, slots, hidden ? slots : PlayerGearSlots.None, "Player.SetGearVisibility");

    /// <summary>Atomically updates the specified gear slots for this live player session (see
    /// <see cref="PlayerStates.SetGearVisibility(Player, PlayerGearSlots, PlayerGearSlots)"/>).</summary>
    /// <param name="slots">One or more gear slots to update.</param>
    /// <param name="hidden">Bitmask of which slots in <paramref name="slots"/> should be hidden.</param>
    /// <returns>The tracked-write outcome.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or unknown, or <paramref name="hidden"/> contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PlayerStates.GearVisibilityCapability)]
    public Task<PlayerGearVisibilityResult> SetGearVisibility(PlayerGearSlots slots, PlayerGearSlots hidden) =>
        PlayerGearVisibilityRuntime.SetByPlayer(this, slots, hidden, "Player.SetGearVisibility");

    /// <summary>Hides all gear slots in <paramref name="slots"/> for this live player session.</summary>
    /// <param name="slots">One or more gear slots to hide.</param>
    /// <returns>The tracked-write outcome.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PlayerStates.GearVisibilityCapability)]
    public Task<PlayerGearVisibilityResult> HideGear(PlayerGearSlots slots) =>
        PlayerGearVisibilityRuntime.SetByPlayer(this, slots, slots, "Player.HideGear");

    /// <summary>Shows all gear slots in <paramref name="slots"/> for this live player session.</summary>
    /// <param name="slots">One or more gear slots to show.</param>
    /// <returns>The tracked-write outcome.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PlayerStates.GearVisibilityCapability)]
    public Task<PlayerGearVisibilityResult> ShowGear(PlayerGearSlots slots) =>
        PlayerGearVisibilityRuntime.SetByPlayer(this, slots, PlayerGearSlots.None, "Player.ShowGear");

    /// <summary>Hands gear slots back to this player's own Hide settings and stops restoring them on join (see
    /// <see cref="PlayerStates.ReleaseGear(Player, PlayerGearSlots)"/>; since 0.2.0-dev.33.4).</summary>
    /// <param name="slots">One or more gear slots to hand back.</param>
    /// <returns>See <see cref="PlayerStates.ReleaseGear(EntityId, PlayerGearSlots)"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slots"/> is empty or contains unknown bits.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.gear_visibility</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called off the server tick thread, inside a program wrap, or with no running server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(PlayerStates.GearVisibilityCapability)]
    public bool ReleaseGear(PlayerGearSlots slots) =>
        PlayerGearVisibilityRuntime.ReleaseByPlayer(this, slots, "Player.ReleaseGear");
}

internal static unsafe class PlayerGearVisibilityRuntime
{
    internal const string PersistService = "kiln.players";

    // A player with a game client sends its own Hide settings with every input and the game copies them into PlayerState
    // each step. Kiln holds the requested slots in the server's copy of those settings; without that hold a write is undone.
    internal const string NotHeldReason =
        "the requested gear flags no longer matched at server readback: this build cannot hold them against the player's own Hide settings, which the game copies back every step";
    private const uint FlagBitsKnown = 1u << 0, FlagSaved = 1u << 1, FlagReplicated = 1u << 2,
        FlagChecked = 1u << 3, FlagKept = 1u << 4, FlagRead = 1u << 5, FlagHeld = 1u << 6;
    private const ulong ReplayCheckEverySteps = 10;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeVisibility
    {
        public uint Size, World, Known, Hidden;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeWriteResult
    {
        public uint Size, Status, Entity, Mask, Requested, BeforeHidden, AfterHidden, Flags, Steps, Reserved;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeGearTable
    {
        public PlayerStates.Native.Table Base;
        public delegate* unmanaged[Cdecl]<uint, NativeVisibility*, int> GearVisibility;
        public delegate* unmanaged[Cdecl]<ulong, uint, PlayerStates.Native.InputSessionData*, uint, uint,
            delegate* unmanaged[Cdecl]<NativeWriteResult*, void*, void>, void*, ulong*, int> SetGearVisibility;
    }

    // Appended in 0.2.0-dev.33.4 (KilnPlayerStateApi.release_gear_visibility); read only when header.size covers it.
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeGearReleaseTable
    {
        public NativeGearTable Gear;
        public delegate* unmanaged[Cdecl]<ulong, uint, PlayerStates.Native.InputSessionData*, uint, int> ReleaseGearVisibility;
    }

    internal readonly record struct RawWriteOutcome(
        EntityId Entity, PlayerGearSlots Slots, PlayerGearSlots RequestedHidden,
        PlayerGearSlots? BeforeHidden, PlayerGearSlots? AfterHidden,
        PlayerGearVisibilityStatus Status, string? Reason,
        bool? Kept, bool? SaveTracked, bool? ReplicationTracked, bool Held = true);

    internal interface IBackend
    {
        bool TablePresent { get; }
        bool CapabilityAvailable { get; }
        bool ServerWorldLive { get; }
        string? UnavailableReason { get; }
        PlayerGearVisibility? Read(EntityId entity);
        int Submit(ulong owner, EntityId entity, PlayerGearSlots slots, PlayerGearSlots hidden, long id);
        int Release(ulong owner, EntityId entity, PlayerGearSlots slots);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record PersistedRecord(
        [property: JsonRequired, JsonPropertyName("v")] int Version,
        [property: JsonRequired, JsonPropertyName("specified")] uint Specified,
        [property: JsonRequired, JsonPropertyName("hidden")] uint Hidden);

    // The entity stamp alone omits the slot. Two players joining together can have identical stamps.
    private readonly record struct SessionKey(long World, EntityId Entity, uint Handle, ulong JoinedStep,
        ulong Account, Guid Character)
    {
        public bool Stable => Account != 0 && Character != Guid.Empty;
    }

    private sealed class SessionState(SessionKey key)
    {
        public readonly SessionKey Key = key;
        public PlayerGearSlots Handled; // slots resolved for this join, including explicit edits
        public PlayerGearSlots Applied; // verified, saved slots eligible for live capture
        public PlayerGearSlots Retried; // at most one retry after a settings overwrite
        public readonly Dictionary<long, PendingWrite> Pending = [];
    }

    private sealed class PendingWrite
    {
        public required TaskCompletionSource<PlayerGearVisibilityResult> Source;
        public required ModContext? Mod;
        public required SessionState Session;
        public required PlayerGearSlots Remaining;
        public required PlayerGearSlots Slots;
        public required PlayerGearSlots Requested;
        public required bool IsReplay;
    }

    private sealed class NativeBackend : IBackend
    {
        public static readonly NativeBackend Instance = new();
        private static NativeGearTable* _table;
        private static bool _looked;

        internal static NativeGearTable* Table
        {
            get
            {
                if (_table != null || _looked) return _table;
                _looked = true;
                if (sizeof(NativeVisibility) != 16 || sizeof(NativeWriteResult) != 56) return null;
                var t = Services.Get<NativeGearTable>("kiln.playerstate", 1);
                if (t != null && (t->GearVisibility == null || t->SetGearVisibility == null)) t = null;
                _table = t;
                return _table;
            }
        }

        internal static void ResetCache()
        {
            _table = null;
            _looked = false;
        }

        public bool TablePresent => Table != null;
        public bool CapabilityAvailable => TablePresent && Capabilities.Is(PlayerStates.GearVisibilityCapability);
        public bool ServerWorldLive => World.Available && World.Status.WorldLive;
        public string? UnavailableReason => TablePresent
            ? Capabilities.Why(PlayerStates.GearVisibilityCapability)
            : PlayerStates.TableHere
                ? "this kiln-players.dll does not expose per-slot gear visibility"
                : "needs kiln.playerstate";

        public PlayerGearVisibility? Read(EntityId entity)
        {
            var t = Table;
            if (t == null || entity.IsNone) return null;
            var raw = new NativeVisibility { Size = (uint)sizeof(NativeVisibility) };
            var rc = t->GearVisibility(entity.Value, &raw);
            if (rc == PlayerStates.Native.WrongThread)
                throw new InvalidOperationException("PlayerStates.GearVisibilityOf must be called on the world's thread.");
            if (rc != PlayerStates.Native.Ok) return null;
            return new PlayerGearVisibility(
                (PlayerGearSlots)(raw.Known & (uint)PlayerGearSlots.All),
                (PlayerGearSlots)(raw.Hidden & (uint)PlayerGearSlots.All),
                (PlayerStateOrigin)raw.World);
        }

        public int Submit(ulong owner, EntityId entity, PlayerGearSlots slots, PlayerGearSlots hidden, long id)
        {
            var t = Table;
            if (t == null) return PlayerStates.Native.Unavailable;
            // The native service captures the live record at submission. Do not depend on the optional input hook.
            ulong ticket = 0;
            return t->SetGearVisibility(owner, entity.Value, null, (uint)slots, (uint)hidden, &OnNativeResult, (void*)id, &ticket);
        }

        public int Release(ulong owner, EntityId entity, PlayerGearSlots slots)
        {
            var t = Table;
            if (t == null) return PlayerStates.Native.Unavailable;
            // A kiln-players.dll from before 0.2.0-dev.33.4 holds no slots: there is nothing to hand back.
            if (t->Base.Header.Size < (uint)sizeof(NativeGearReleaseTable)) return PlayerStates.Native.Ok;
            var r = (NativeGearReleaseTable*)t;
            return r->ReleaseGearVisibility == null
                ? PlayerStates.Native.Ok
                : r->ReleaseGearVisibility(owner, entity.Value, null, (uint)slots);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnNativeResult(NativeWriteResult* r, void* user)
        {
            try
            {
                if (r == null || r->Size < sizeof(NativeWriteResult))
                {
                    FailPending((long)user, "invalid native gear visibility result");
                    return;
                }
                var status = r->Status <= (uint)PlayerGearVisibilityStatus.Dropped
                    ? (PlayerGearVisibilityStatus)r->Status
                    : PlayerGearVisibilityStatus.Faulted;
                var ok = status is PlayerGearVisibilityStatus.Written or PlayerGearVisibilityStatus.Unchanged;
                var hasRead = (r->Flags & FlagRead) != 0;
                var bitsKnown = (r->Flags & FlagBitsKnown) != 0;
                var checked_ = (r->Flags & FlagChecked) != 0;
                var rawReason = r->Reason.ToString();
                var reason = ok ? null : rawReason.Length > 0 ? rawReason : $"gear visibility write did not apply ({status})";
                CompletePending((long)user, new RawWriteOutcome(
                    new EntityId(r->Entity),
                    (PlayerGearSlots)(r->Mask & (uint)PlayerGearSlots.All),
                    (PlayerGearSlots)(r->Requested & (uint)PlayerGearSlots.All),
                    hasRead ? (PlayerGearSlots)(r->BeforeHidden & (uint)PlayerGearSlots.All) : null,
                    hasRead ? (PlayerGearSlots)(r->AfterHidden & (uint)PlayerGearSlots.All) : null,
                    status,
                    reason,
                    checked_ ? (r->Flags & FlagKept) != 0 : null,
                    bitsKnown ? (r->Flags & FlagSaved) != 0 : null,
                    bitsKnown ? (r->Flags & FlagReplicated) != 0 : null,
                    (r->Flags & FlagHeld) != 0));
            }
            catch (Exception e)
            {
                FailPending((long)user, "gear visibility result delivery failed");
                Backend.Current.Log(0, LogLevel.Error, $"Kiln.Players: gear visibility result delivery failed: {e}");
            }
        }
    }

    internal static IBackend CurrentBackend { get; set; } = NativeBackend.Instance;

    private static readonly object Gate = new();
    private static readonly Dictionary<long, PendingWrite> PendingById = new();
    private static readonly Dictionary<ModContext, HashSet<long>> PendingByMod = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<EntityId, SessionState> Sessions = [];
    private static long _nextPendingId;
    private static bool _started;

    internal static void LookAgain() => NativeBackend.ResetCache();

    internal static void Start()
    {
        if (_started) return;
        _started = true;
        ServiceCharacterData.Staging += OnStaging;
        ServiceCharacterData.WorldChanged += OnWorldChanged;
        Events.On<ServerStoppingEvent>(static e =>
        {
            if (e.Reason == "world-stopping") OnWorldChanged();
        }, EventPriority.Monitor);
        ServiceTick.Add("kiln.players gear visibility keeper", static (in TickInfo t) =>
        {
            if (t.Step == 1 || t.Step % ReplayCheckEverySteps == 0) ReplayPendingJoins();
        });
    }

    internal static void ReportCapability()
    {
        if (NativeBackend.Table == null)
        {
            var reason = PlayerStates.TableHere ? CapabilityReason.ServiceOlder : CapabilityReason.ServiceMissing;
            var detail = PlayerStates.TableHere
                ? "this kiln-players.dll does not expose per-slot gear visibility"
                : "needs kiln.playerstate";
            ServiceCaps.Static(PlayerStates.GearVisibilityCapability, false, reason, detail, PlayersCaps.States);
        }
    }

    internal static void CheckRequiredMask(PlayerGearSlots slots, string paramName)
    {
        if (slots == PlayerGearSlots.None || (slots & ~PlayerGearSlots.All) != 0)
            throw new ArgumentOutOfRangeException(paramName, slots, "Choose one or more named gear visibility slots.");
    }

    internal static void CheckOptionalMask(PlayerGearSlots slots, string paramName)
    {
        if ((slots & ~PlayerGearSlots.All) != 0)
            throw new ArgumentOutOfRangeException(paramName, slots, "Gear visibility mask contains unknown slot bits.");
    }

    internal static bool IsSingleSlot(PlayerGearSlots slot) =>
        slot is PlayerGearSlots.Helmet or PlayerGearSlots.UpperBody or PlayerGearSlots.LowerBody
            or PlayerGearSlots.Feet or PlayerGearSlots.Gloves;

    internal static string FormatSlots(PlayerGearSlots slots)
    {
        slots &= PlayerGearSlots.All;
        if (slots == PlayerGearSlots.None) return "None";
        List<string> names = [];
        if ((slots & PlayerGearSlots.Helmet) != 0) names.Add("Helmet");
        if ((slots & PlayerGearSlots.UpperBody) != 0) names.Add("Upper body");
        if ((slots & PlayerGearSlots.LowerBody) != 0) names.Add("Lower body");
        if ((slots & PlayerGearSlots.Feet) != 0) names.Add("Feet");
        if ((slots & PlayerGearSlots.Gloves) != 0) names.Add("Gloves");
        return string.Join(", ", names);
    }

    internal static string Serialize(PersistedRecord rec) => JsonSerializer.Serialize(rec);

    internal static PersistedRecord? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var r = JsonSerializer.Deserialize<PersistedRecord>(json);
            if (r is null || r.Version != 1) return null;
            if ((r.Specified & ~(uint)PlayerGearSlots.All) != 0 || (r.Hidden & ~(uint)PlayerGearSlots.All) != 0) return null;
            return new PersistedRecord(1, r.Specified, r.Hidden & r.Specified);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static PlayerGearVisibility? Read(Player player)
    {
        Services.RequireTickThread("Player.GearVisibility");
        if (Backend.Current.OnServerWorldThread &&
            (FindLivePlayer(player.Entity) is not { } live || !SamePlayerSession(live, player))) return null;
        return CurrentBackend.Read(player.Entity);
    }

    internal static PlayerGearVisibility? Read(EntityId player)
    {
        Services.RequireTickThread("PlayerStates.GearVisibilityOf");
        if (player.IsNone) return null;
        return CurrentBackend.Read(player);
    }

    internal static Task<PlayerGearVisibilityResult> SetByEntity(EntityId entity, PlayerGearSlots slots, PlayerGearSlots hidden, string api)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return NotRun(entity, slots, hidden & slots);
        if (!entity.IsPlayer)
            throw new ArgumentException($"{api}: {entity} is not a player entity (1 to 1023)", nameof(entity));
        CheckRequiredMask(slots, nameof(slots));
        CheckOptionalMask(hidden, nameof(hidden));
        RequireServerWrite(api);
        var requested = hidden & slots;
        if (Outdated(api, mod)) return NotRun(entity, slots, requested);
        var live = FindLivePlayer(entity);
        if (live is null)
            return Task.FromResult(StaleResult(entity, slots, requested, $"player entity {entity} is not an in-game player session"));
        return SubmitForLive(live, slots, requested, mod);
    }

    internal static Task<PlayerGearVisibilityResult> SetByPlayer(Player player, PlayerGearSlots slots, PlayerGearSlots hidden, string api)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return NotRun(player?.Entity ?? default, slots, hidden & slots);
        ArgumentNullException.ThrowIfNull(player);
        CheckRequiredMask(slots, nameof(slots));
        CheckOptionalMask(hidden, nameof(hidden));
        RequireServerWrite(api);
        var requested = hidden & slots;
        if (Outdated(api, mod)) return NotRun(player.Entity, slots, requested);
        if (!player.InGame || !player.Entity.IsPlayer)
            return Task.FromResult(StaleResult(player.Entity, slots, requested, "that player snapshot is not in game"));
        var live = FindLivePlayer(player.Entity);
        if (live is null || !SamePlayerSession(live, player))
            return Task.FromResult(StaleResult(player.Entity, slots, requested, "that player session has ended or the entity slot changed hands"));
        return SubmitForLive(live, slots, requested, mod);
    }

    internal static Task<PlayerGearVisibilityResult> SetByRef(PlayerRef player, PlayerGearSlots slots, PlayerGearSlots hidden, string api)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return NotRun(player.Entity.Id, slots, hidden & slots);
        CheckRequiredMask(slots, nameof(slots));
        CheckOptionalMask(hidden, nameof(hidden));
        RequireServerWrite(api);
        var requested = hidden & slots;
        if (Outdated(api, mod)) return NotRun(player.Entity.Id, slots, requested);
        if (player.IsNone)
            return Task.FromResult(StaleResult(EntityId.None, slots, requested, "PlayerRef.None names no player"));

        Player? live = null;
        if (!player.Entity.IsNone)
        {
            var at = FindLivePlayer(player.Entity.Id);
            var atChar = at is not null ? PlayerIdentity.Roster.CharacterOf(at) : Guid.Empty;
            if (at is not null
                && PlayerIdentity.StampOf(at) == player.Entity.Serial
                && (player.SteamId == 0 || at.SteamId == player.SteamId)
                && (!player.HasCharacter || atChar == player.CharacterId))
                live = at;
            else
                return Task.FromResult(StaleResult(player.Entity.Id, slots, requested, "that player session is no longer online"));
        }
        else
        {
            var roster = PlayerIdentity.Roster;
            if (roster.Available)
            {
                foreach (var p in roster.InGame)
                {
                    if (!p.InGame) continue;
                    var liveChar = roster.CharacterOf(p);
                    if (player.HasCharacter && liveChar != player.CharacterId) continue;
                    var person = new PlayerRef(p.SteamId, liveChar, EntityRef.None);
                    if (person.IsSamePerson(player))
                    {
                        live = p;
                        break;
                    }
                }
            }
            if (live is null)
                return Task.FromResult(StaleResult(EntityId.None, slots, requested, "that player is not currently online"));
        }
        return SubmitForLive(live, slots, requested, mod);
    }

    private static void RequireServerWrite(string api)
    {
        Services.RequireTickThread(api);
        var b = CurrentBackend;
        if (!b.TablePresent || !b.CapabilityAvailable)
            throw PlayersCaps.Off(PlayerStates.GearVisibilityCapability, $"{api}: {b.UnavailableReason ?? "unavailable"}");
        if (!Backend.Current.OnServerWorldThread || !b.ServerWorldLive)
            throw new InvalidOperationException($"{api}: no server world runs here (writes require server authority)");
    }

    private static Player? FindLivePlayer(EntityId entity)
    {
        if (!entity.IsPlayer) return null;
        var roster = PlayerIdentity.Roster;
        if (!roster.Available) return null;
        return roster.Find(entity) is { InGame: true } p && p.Entity == entity ? p : null;
    }

    private static bool SamePlayerSession(Player live, Player snapshot) =>
        live.InGame && snapshot.InGame &&
        live.Entity == snapshot.Entity &&
        live.Handle == snapshot.Handle &&
        live.JoinedStep == snapshot.JoinedStep &&
        (snapshot.AccountId == 0 || live.AccountId == snapshot.AccountId) &&
        (snapshot.SteamId == 0 || live.SteamId == snapshot.SteamId);

    // A late call's answer: a finished task that wrote nothing.
    private static Task<PlayerGearVisibilityResult> NotRun(EntityId entity, PlayerGearSlots slots, PlayerGearSlots requested) =>
        Task.FromResult(new PlayerGearVisibilityResult(entity, slots, requested, null, null, PlayerGearVisibilityStatus.Dropped,
            "the calling mod has unloaded: nothing was written", null, null, null, null));

    // The retired instance's own write (Kiln running its code as it unloads) goes through, as in 33.23: the choice is saved
    // with the character and nothing else puts it back. Not once a newer instance of the mod runs: that one's choice wins.
    private static bool Outdated(string api, ModContext? mod) =>
        mod is { Gone: true } && ModContext.Replaced(mod) && ModContext.LateCall(api, mod);

    private static PlayerGearVisibilityResult StaleResult(EntityId entity, PlayerGearSlots slots, PlayerGearSlots requested, string reason) =>
        new(entity, slots, requested, null, null, PlayerGearVisibilityStatus.StaleSession, reason, null, null, null, null);

    private static SessionKey KeyOf(Player p) => new(Lifecycle.ServerSession, p.Entity, p.Handle, p.JoinedStep,
        PlayerCharacters.AccountOf(p), PlayerIdentity.Roster.CharacterOf(p));

    private static SessionState SessionOf(SessionKey key)
    {
        lock (Gate)
        {
            if (!Sessions.TryGetValue(key.Entity, out var state) || state.Key != key)
                Sessions[key.Entity] = state = new SessionState(key);
            return state;
        }
    }

    // mod: the mod that asked (null: Kiln's own); a replay of a saved choice is Kiln's own.
    private static Task<PlayerGearVisibilityResult> SubmitForLive(Player live, PlayerGearSlots slots, PlayerGearSlots requested,
        ModContext? mod, bool isReplay = false)
    {
        var owner = isReplay ? 0UL : Services.CallerOwner;
        var key = KeyOf(live);
        // Opening a store can itself announce a load. Do it before registering the first request in that world.
        if (key.Stable) _ = ReadyStore();
        var state = SessionOf(key);
        var id = Interlocked.Increment(ref _nextPendingId);
        var pending = new PendingWrite
        {
            Source = new TaskCompletionSource<PlayerGearVisibilityResult>(TaskCreationOptions.RunContinuationsAsynchronously),
            Mod = mod, Session = state, Slots = slots, Remaining = slots, Requested = requested, IsReplay = isReplay,
        };
        lock (Gate)
        {
            PendingById.Add(id, pending);
            state.Pending.Add(id, pending);
            // Tracked so the mod's unload cancels it. Not the retired instance's own write (it must reach the save, and
            // nothing would take it out again), and not one whose mod went gone just now: nothing here holds that mod.
            var tracked = false;
            if (mod is { Gone: false })
            {
                if (!PendingByMod.TryGetValue(mod, out var set) && mod.TryOnRetiring(() => RetireMod(mod)))
                    PendingByMod[mod] = set = [];
                tracked = set?.Add(id) == true;
            }
            if (!tracked) pending.Mod = null;
        }

        int rc;
        try { rc = CurrentBackend.Submit(owner, live.Entity, slots, requested, id); }
        catch
        {
            ForgetPending(id);
            throw;
        }
        if (rc == PlayerStates.Native.Ok) return pending.Source.Task;
        ForgetPending(id);
        if (isReplay && rc is not (PlayerStates.Native.NotFound or PlayerStates.Native.BufferTooSmall or PlayerStates.Native.Unavailable))
            state.Handled |= slots;
        return rc switch
        {
            PlayerStates.Native.NotFound => Task.FromResult(StaleResult(live.Entity, slots, requested, "that player session has ended or is no longer in game")),
            PlayerStates.Native.WrongThread => throw new InvalidOperationException("gear visibility writes must run on the server world's tick thread"),
            PlayerStates.Native.Unavailable => throw PlayersCaps.Off(PlayerStates.GearVisibilityCapability, CurrentBackend.UnavailableReason ?? "unavailable"),
            PlayerStates.Native.BufferTooSmall => Task.FromResult(new PlayerGearVisibilityResult(
                live.Entity, slots, requested, null, null, PlayerGearVisibilityStatus.Dropped,
                "tracked-write queue is full, try again on the next step", null, null, null, null)),
            _ => Task.FromResult(new PlayerGearVisibilityResult(
                live.Entity, slots, requested, null, null, PlayerGearVisibilityStatus.Refused,
                $"kiln.playerstate refused the gear visibility write ({rc})", null, null, null, null)),
        };
    }

    internal static bool ReleaseByEntity(EntityId entity, PlayerGearSlots slots, string api)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return false;
        if (!entity.IsPlayer)
            throw new ArgumentException($"{api}: {entity} is not a player entity (1 to 1023)", nameof(entity));
        CheckRequiredMask(slots, nameof(slots));
        RequireServerWrite(api);
        return !Outdated(api, mod) && FindLivePlayer(entity) is { } live && ReleaseForLive(live, slots, api);
    }

    internal static bool ReleaseByPlayer(Player player, PlayerGearSlots slots, string api)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return false;
        ArgumentNullException.ThrowIfNull(player);
        CheckRequiredMask(slots, nameof(slots));
        RequireServerWrite(api);
        if (Outdated(api, mod) || !player.InGame || !player.Entity.IsPlayer) return false;
        return FindLivePlayer(player.Entity) is { } live && SamePlayerSession(live, player) && ReleaseForLive(live, slots, api);
    }

    private static bool ReleaseForLive(Player live, PlayerGearSlots slots, string api)
    {
        var rc = CurrentBackend.Release(Services.CallerOwner, live.Entity, slots);
        switch (rc)
        {
            case PlayerStates.Native.Ok: break;
            case PlayerStates.Native.WrongThread:
                throw new InvalidOperationException($"{api} must run on the server world's tick thread, outside a program");
            case PlayerStates.Native.Unavailable:
                throw PlayersCaps.Off(PlayerStates.GearVisibilityCapability, $"{api}: {CurrentBackend.UnavailableReason ?? "unavailable"}");
            default: return false; // NotFound: that session ended
        }
        var state = SessionOf(KeyOf(live));
        lock (Gate)
        {
            state.Handled |= slots;   // no join replay of these slots in this session
            state.Applied &= ~slots;  // staging no longer saves them from the live flags
            state.Retried &= ~slots;
            foreach (var p in state.Pending.Values) p.Remaining &= ~slots; // a request still in flight no longer saves them
        }
        return ForgetPersisted(state, slots, api);
    }

    // Takes the slots out of the character's saved choice, so the next join does not restore them.
    private static bool ForgetPersisted(SessionState state, PlayerGearSlots slots, string api)
    {
        var key = state.Key;
        if (!key.Stable) return true; // a player without a known character has no saved choice
        if (ReadyStore() is not { } store)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Players: {api}: character data is not ready; the saved gear choice still names {FormatSlots(slots)}");
            return false;
        }
        try
        {
            var json = store.Get(PersistService, key.Account, key.Character);
            if (json is null) return true;
            if (Parse(json) is not { } prev)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Players: {api}: the saved gear choice is in an unknown form and was kept");
                return false; // preserve unknown versions and malformed data
            }
            var specified = prev.Specified & ~(uint)slots;
            if (specified == prev.Specified) return true;
            if (store.Set(PersistService, key.Account, key.Character, Serialize(new PersistedRecord(1, specified, prev.Hidden & specified))))
                return true;
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Players: {api}: the saved gear choice could not be changed");
            return false;
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Players: {api}: the saved gear choice could not be changed: {e.Message}");
            return false;
        }
    }

    private static PendingWrite? ForgetPending(long id)
    {
        lock (Gate)
        {
            if (!PendingById.Remove(id, out var p)) return null;
            p.Session.Pending.Remove(id);
            if (p.Mod is not null && PendingByMod.TryGetValue(p.Mod, out var set)) set.Remove(id);
            return p;
        }
    }

    private static void RetireMod(ModContext mod)
    {
        lock (Gate)
        {
            if (!PendingByMod.Remove(mod, out var set)) return;
            foreach (var id in set) ForgetPending(id)?.Source.TrySetCanceled();
        }
    }

    private static void FailPending(long id, string reason)
    {
        if (ForgetPending(id) is not { } p) return;
        p.Source.TrySetResult(new(p.Session.Key.Entity, p.Slots, p.Requested, null, null,
            PlayerGearVisibilityStatus.Faulted, reason, null, null, null, null));
    }

    private static ServiceCharacterData.IStore? ReadyStore()
    {
        try { return ServiceCharacterData.Ensure() is { Ready: true } store ? store : null; }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Players: gear data unavailable: {e.Message}");
            return null;
        }
    }

    internal static void CompletePending(long id, RawWriteOutcome outcome)
    {
        if (ForgetPending(id) is not { } p) return; // retired, detached or already delivered
        var state = p.Session;
        var key = state.Key;
        try
        {
            if (outcome.Entity != key.Entity || outcome.Slots != p.Slots || outcome.RequestedHidden != p.Requested)
                throw new InvalidOperationException("gear result did not match the request");
            bool? persisted = null;
            var reason = outcome.Reason;
            if (outcome.Status is PlayerGearVisibilityStatus.Written or PlayerGearVisibilityStatus.Unchanged)
            {
                if (FindLivePlayer(key.Entity) is not { } live || KeyOf(live) != key ||
                    Sessions.GetValueOrDefault(key.Entity) != state)
                {
                    p.Source.TrySetResult(StaleResult(key.Entity, p.Slots, p.Requested, "the player session changed before gear readback"));
                    return;
                }

                // A newer completed request supersedes only its own slots. The older callback can arrive last.
                var remaining = p.Remaining;
                foreach (var (otherId, other) in state.Pending)
                {
                    if (otherId < id) other.Remaining &= ~p.Slots;
                    else if (outcome.Kept != true) remaining &= ~other.Slots;
                }
                var confirmed = outcome.Kept == true ? remaining : PlayerGearSlots.None;
                if (outcome.Kept == false && remaining != p.Slots && remaining != 0 &&
                    CurrentBackend.Read(key.Entity) is { Source: PlayerStateOrigin.Server } snapshot)
                    confirmed = remaining & snapshot.Known & ~(snapshot.Hidden ^ p.Requested);

                state.Applied &= ~remaining;
                if (p.IsReplay)
                {
                    // One fresh replay opportunity after an overwrite. Do not fight a persistent settings producer.
                    var missed = remaining & ~confirmed;
                    state.Handled |= confirmed | (missed & state.Retried);
                    state.Retried |= missed;
                    state.Applied |= confirmed;
                    persisted = confirmed == p.Slots;
                }
                else
                {
                    // An explicit edit always takes precedence over join replay for those slots.
                    state.Handled |= remaining;
                    var recorded = confirmed != 0 && RecordPersisted(state, confirmed, p.Requested);
                    if (recorded) state.Applied |= confirmed;
                    persisted = recorded && confirmed == p.Slots;
                }
                reason = remaining != p.Slots ? "a newer gear request or ReleaseGear superseded one or more slots"
                    : outcome.Kept switch
                    {
                        false when !outcome.Held => NotHeldReason,
                        false => "the requested gear flags no longer matched at server readback",
                        null => "the requested gear flags could not be confirmed",
                        true => null,
                    };
            }
            else if (p.IsReplay && outcome.Status is PlayerGearVisibilityStatus.Refused or
                     PlayerGearVisibilityStatus.OutOfRange or PlayerGearVisibilityStatus.Faulted)
            {
                // A failed layout or guarded write is terminal for this join. Keep the saved value intact.
                state.Handled |= p.Remaining;
            }
            p.Source.TrySetResult(new(key.Entity, p.Slots, p.Requested, outcome.BeforeHidden, outcome.AfterHidden,
                outcome.Status, reason, outcome.Kept, outcome.SaveTracked, outcome.ReplicationTracked, persisted));
        }
        catch (Exception e)
        {
            p.Source.TrySetResult(new(key.Entity, p.Slots, p.Requested, null, null,
                PlayerGearVisibilityStatus.Faulted, e.Message, null, null, null, null));
        }
    }

    private static bool RecordPersisted(SessionState state, PlayerGearSlots slots, PlayerGearSlots requested)
    {
        var key = state.Key;
        if (!key.Stable || ReadyStore() is not { } store || Sessions.GetValueOrDefault(key.Entity) != state) return false;
        try
        {
            var json = store.Get(PersistService, key.Account, key.Character);
            var prev = Parse(json);
            if (json is not null && prev is null) return false; // preserve unknown versions and malformed data
            var specified = (prev?.Specified ?? 0u) | (uint)slots;
            var hidden = ((prev?.Hidden ?? 0u) & ~(uint)slots) | (uint)(requested & slots);
            return store.Set(PersistService, key.Account, key.Character, Serialize(new PersistedRecord(1, specified, hidden)));
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Players: gear data was not recorded: {e.Message}");
            return false;
        }
    }

    internal static void ReplayPendingJoins()
    {
        var b = CurrentBackend;
        var roster = PlayerIdentity.Roster;
        if (!Backend.Current.OnServerWorldThread || !b.TablePresent || !b.CapabilityAvailable || !b.ServerWorldLive ||
            !roster.Available || ReadyStore() is not { } store) return;

        foreach (var player in roster.InGame)
        {
            if (!player.InGame || !player.Entity.IsPlayer || (player.IsInGameplayKnown && !player.IsInGameplay)) continue;
            var key = KeyOf(player);
            if (!key.Stable) continue;
            var state = SessionOf(key);
            if (state.Handled == PlayerGearSlots.All || state.Pending.Count != 0) continue;
            var rec = Parse(store.Get(PersistService, key.Account, key.Character));
            var slots = (PlayerGearSlots)(rec?.Specified ?? 0);
            state.Handled |= PlayerGearSlots.All & ~slots;
            slots &= ~state.Handled;
            if (rec is null || slots == 0 || b.Read(player.Entity) is not { Source: PlayerStateOrigin.Server } snapshot ||
                (snapshot.Known & slots) != slots) continue;
            try { _ = SubmitForLive(player, slots, (PlayerGearSlots)rec.Hidden & slots, mod: null, isReplay: true); }
            catch (KilnUnavailableException) { return; } // capability changed while this tick was being dispatched
        }
    }

    // Capture only slots verified for this character. Never replace a pending or unreplayed slot with spawn defaults.
    internal static void OnStaging()
    {
        var b = CurrentBackend;
        var roster = PlayerIdentity.Roster;
        if (!Backend.Current.OnServerWorldThread || !b.TablePresent || !b.ServerWorldLive ||
            !roster.Available || ServiceCharacterData.Store is not { Ready: true } store) return;
        foreach (var player in roster.InGame)
        {
            if (!player.InGame || !Sessions.TryGetValue(player.Entity, out var state) || state.Applied == 0 ||
                state.Key != KeyOf(player)) continue;
            var key = state.Key;
            var eligible = state.Applied;
            foreach (var pending in state.Pending.Values) eligible &= ~pending.Slots;
            if (eligible == 0 || b.Read(player.Entity) is not { Source: PlayerStateOrigin.Server } live) continue;
            var rec = Parse(store.Get(PersistService, key.Account, key.Character));
            if (rec is null) continue;
            var tracked = rec.Specified & (uint)(live.Known & eligible);
            var updatedHidden = (rec.Hidden & ~tracked) | ((uint)live.Hidden & tracked);
            if (updatedHidden != rec.Hidden)
                store.Set(PersistService, key.Account, key.Character, Serialize(new PersistedRecord(1, rec.Specified, updatedHidden)));
        }
    }

    internal static void OnWorldChanged()
    {
        lock (Gate)
        {
            foreach (var p in PendingById.Values)
                p.Source.TrySetResult(StaleResult(p.Session.Key.Entity, p.Slots, p.Requested, "the world closed or reloaded before gear readback"));
            PendingById.Clear();
            foreach (var set in PendingByMod.Values) set.Clear();
            Sessions.Clear();
        }
    }

    internal static void ResetForTests()
    {
        OnWorldChanged();
        lock (Gate) PendingByMod.Clear();
        CurrentBackend = NativeBackend.Instance;
        NativeBackend.ResetCache();
    }
}
