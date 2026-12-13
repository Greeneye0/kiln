// SPDX-License-Identifier: MIT
// Per-slot gear visibility (Helmet, UpperBody, LowerBody, Feet, Gloves): reads and tracked-writes the five Hide* bits
// of keen::ecs::PlayerState.playerStateMask through kiln.playerstate / kiln.world so engine replication marks
// PlayerState, unrelated gameplay flags are preserved inside the step, and per-character state persists across
// disconnects and server restarts in kiln.saves' ServiceCharacters store (service/kiln.players/character/<key>).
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

    /// <summary>The player left, the entity slot changed hands, or the server world changed before the write ran.</summary>
    StaleSession = 2,

    /// <summary>The entity does not exist or lacks <c>PlayerState</c>.</summary>
    NoComponent = 3,

    /// <summary>The live <c>PlayerState</c> component is smaller than the reflected <c>playerStateMask</c> field.</summary>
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
/// <param name="Kept">Per-bit readback one server step later: true when the game's programs kept all requested hide bits,
/// false when a game program overwrote one or more of them on the next step, null when unchecked (unchanged, superseded,
/// session ended, or world closed).</param>
/// <param name="SaveTracked">Whether the engine's write-tracking bit marks <c>PlayerState</c> for saves on this build; null when unknown.</param>
/// <param name="ReplicationTracked">Whether the engine's write-tracking bit marks <c>PlayerState</c> for replication on this build; null when unknown.</param>
/// <param name="Persisted">Whether Kiln recorded this character's gear visibility in the world's character sidecar for
/// replay on rejoin and restart: true when saved, false when session-only (no character id, <c>kiln.saves</c> off, or
/// <paramref name="Kept"/> is false), null when nothing was written (<see cref="Ok"/> false).</param>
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
    /// <summary>True when the player's gear visibility holds the requested state now (written or already unchanged).</summary>
    public bool Ok => Status is PlayerGearVisibilityStatus.Written or PlayerGearVisibilityStatus.Unchanged;

    /// <summary>True when at least one requested slot changed state.</summary>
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

    /// <summary>Hides or shows all gear slots in <paramref name="slots"/> for an in-game player on the server world,
    /// preserving untouched slots and all unrelated <c>PlayerState.playerStateMask</c> flags. Writes through
    /// <c>kiln.world</c>'s tracked-write path for replication and persists per character across disconnects and server
    /// restarts when a stable <see cref="Player.CharacterId"/> and <c>kiln.saves</c> are available.</summary>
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
}

public sealed partial record Player
{
    /// <summary>Current per-slot gear visibility read from <c>PlayerState.playerStateMask</c>; null when unreadable.
    /// World's thread.</summary>
    [TickThreadOnly]
    public PlayerGearVisibility? GearVisibility => PlayerStates.GearVisibilityOf(Entity);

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
}

internal static unsafe class PlayerGearVisibilityRuntime
{
    internal const string PersistService = "kiln.players";
    private const uint FlagBitsKnown = 1u << 0, FlagSaved = 1u << 1, FlagReplicated = 1u << 2,
        FlagChecked = 1u << 3, FlagKept = 1u << 4, FlagRead = 1u << 5;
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

    internal readonly record struct RawWriteOutcome(
        EntityId Entity, PlayerGearSlots Slots, PlayerGearSlots RequestedHidden,
        PlayerGearSlots? BeforeHidden, PlayerGearSlots? AfterHidden,
        PlayerGearVisibilityStatus Status, string? Reason,
        bool? Kept, bool? SaveTracked, bool? ReplicationTracked);

    internal interface IBackend
    {
        bool TablePresent { get; }
        bool CapabilityAvailable { get; }
        bool ServerWorldLive { get; }
        string? UnavailableReason { get; }
        PlayerGearVisibility? Read(EntityId entity);
        int Submit(ulong owner, EntityId entity, PlayerGearSlots slots, PlayerGearSlots hidden, Action<RawWriteOutcome> onDone);
    }

    internal sealed record PersistedRecord(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("specified")] uint Specified,
        [property: JsonPropertyName("hidden")] uint Hidden);

    private sealed class PendingWrite
    {
        public required TaskCompletionSource<PlayerGearVisibilityResult> Source;
        public required ModContext? Mod;
        public required ulong SessionStamp;
        public required EntityId Entity;
        public required ulong AccountId;
        public required Guid CharacterId;
        public required PlayerGearSlots Slots;
        public required PlayerGearSlots Requested;
        public required bool IsReplay;
    }

    private sealed class NativeBackend : IBackend
    {
        public static readonly NativeBackend Instance = new();
        private static NativeGearTable* _table;
        private static bool _looked;
        private static readonly object CallbackGate = new();
        private static readonly Dictionary<long, Action<RawWriteOutcome>> Callbacks = new();
        private static long _nextCookie;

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
            lock (CallbackGate) Callbacks.Clear();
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

        public int Submit(ulong owner, EntityId entity, PlayerGearSlots slots, PlayerGearSlots hidden, Action<RawWriteOutcome> onDone)
        {
            var t = Table;
            if (t == null) return PlayerStates.Native.Unavailable;
            var cookie = Interlocked.Increment(ref _nextCookie);
            lock (CallbackGate) Callbacks[cookie] = onDone;
            ulong ticket = 0;
            var rc = t->SetGearVisibility(owner, entity.Value, null, (uint)slots, (uint)hidden, &OnNativeResult, (void*)cookie, &ticket);
            if (rc != PlayerStates.Native.Ok)
            {
                lock (CallbackGate) Callbacks.Remove(cookie);
            }
            return rc;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnNativeResult(NativeWriteResult* r, void* user)
        {
            try
            {
                Action<RawWriteOutcome>? cb;
                lock (CallbackGate)
                {
                    if (!Callbacks.Remove((long)user, out cb)) return;
                }
                if (r == null) return;
                var status = r->Status <= (uint)PlayerGearVisibilityStatus.Dropped
                    ? (PlayerGearVisibilityStatus)r->Status
                    : PlayerGearVisibilityStatus.Faulted;
                var ok = status is PlayerGearVisibilityStatus.Written or PlayerGearVisibilityStatus.Unchanged;
                var hasRead = (r->Flags & FlagRead) != 0;
                var bitsKnown = (r->Flags & FlagBitsKnown) != 0;
                var checked_ = (r->Flags & FlagChecked) != 0;
                var rawReason = r->Reason.ToString();
                var reason = ok ? null : rawReason.Length > 0 ? rawReason : $"gear visibility write did not apply ({status})";
                cb(new RawWriteOutcome(
                    new EntityId(r->Entity),
                    (PlayerGearSlots)(r->Mask & (uint)PlayerGearSlots.All),
                    (PlayerGearSlots)(r->Requested & (uint)PlayerGearSlots.All),
                    hasRead ? (PlayerGearSlots)(r->BeforeHidden & (uint)PlayerGearSlots.All) : null,
                    hasRead ? (PlayerGearSlots)(r->AfterHidden & (uint)PlayerGearSlots.All) : null,
                    status,
                    reason,
                    checked_ ? (r->Flags & FlagKept) != 0 : null,
                    bitsKnown ? (r->Flags & FlagSaved) != 0 : null,
                    bitsKnown ? (r->Flags & FlagReplicated) != 0 : null));
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Error, $"Kiln.Players: gear visibility result delivery failed: {e}");
            }
        }
    }

    internal static IBackend CurrentBackend { get; set; } = NativeBackend.Instance;

    private static readonly object Gate = new();
    private static readonly Dictionary<long, PendingWrite> PendingById = new();
    private static readonly Dictionary<ModContext, HashSet<long>> PendingByMod = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<ulong, int> InFlightBySession = new();
    private static readonly HashSet<ulong> HandledSessions = new();
    private static readonly HashSet<ulong> ReplayingSessions = new();
    private static readonly HashSet<ulong> AppliedSessions = new();
    private static long _nextPendingId;
    private static bool _started;

    internal static void LookAgain() => NativeBackend.ResetCache();

    internal static void Start()
    {
        if (_started) return;
        _started = true;
        ServiceCharacterData.Staging += OnStaging;
        ServiceCharacterData.WorldChanged += OnWorldChanged;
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

    internal static PlayerGearVisibility? Read(EntityId player)
    {
        Services.RequireTickThread("PlayerStates.GearVisibilityOf");
        if (player.IsNone) return null;
        return CurrentBackend.Read(player);
    }

    internal static Task<PlayerGearVisibilityResult> SetByEntity(EntityId entity, PlayerGearSlots slots, PlayerGearSlots hidden, string api)
    {
        if (!entity.IsPlayer)
            throw new ArgumentException($"{api}: {entity} is not a player entity (1 to 1023)", nameof(entity));
        CheckRequiredMask(slots, nameof(slots));
        CheckOptionalMask(hidden, nameof(hidden));
        RequireServerWrite(api);
        var requested = hidden & slots;
        var live = FindLivePlayer(entity);
        if (live is null)
            return Task.FromResult(StaleResult(entity, slots, requested, $"player entity {entity} is not an in-game player session"));
        return SubmitForLive(live, slots, requested, isReplay: false);
    }

    internal static Task<PlayerGearVisibilityResult> SetByPlayer(Player player, PlayerGearSlots slots, PlayerGearSlots hidden, string api)
    {
        ArgumentNullException.ThrowIfNull(player);
        CheckRequiredMask(slots, nameof(slots));
        CheckOptionalMask(hidden, nameof(hidden));
        RequireServerWrite(api);
        var requested = hidden & slots;
        if (!player.InGame || !player.Entity.IsPlayer)
            return Task.FromResult(StaleResult(player.Entity, slots, requested, "that player snapshot is not in game"));
        var live = FindLivePlayer(player.Entity);
        if (live is null || !SamePlayerSession(live, player))
            return Task.FromResult(StaleResult(player.Entity, slots, requested, "that player session has ended or the entity slot changed hands"));
        return SubmitForLive(live, slots, requested, isReplay: false);
    }

    internal static Task<PlayerGearVisibilityResult> SetByRef(PlayerRef player, PlayerGearSlots slots, PlayerGearSlots hidden, string api)
    {
        CheckRequiredMask(slots, nameof(slots));
        CheckOptionalMask(hidden, nameof(hidden));
        RequireServerWrite(api);
        var requested = hidden & slots;
        if (player.IsNone)
            return Task.FromResult(StaleResult(EntityId.None, slots, requested, "PlayerRef.None names no player"));

        Player? live = null;
        if (!player.Entity.IsNone)
        {
            var at = FindLivePlayer(player.Entity.Id);
            var atChar = at is not null ? PlayerIdentity.Roster.CharacterOf(at) : Guid.Empty;
            if (at is not null
                && PlayerIdentity.StampOf(at) == player.Entity.Serial
                && (player.SteamId == 0 || at.SteamId == 0 || at.SteamId == player.SteamId)
                && (!player.HasCharacter || atChar == Guid.Empty || atChar == player.CharacterId))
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
                    if (player.HasCharacter && liveChar != Guid.Empty && liveChar != player.CharacterId) continue;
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
        return SubmitForLive(live, slots, requested, isReplay: false);
    }

    private static void RequireServerWrite(string api)
    {
        Services.RequireTickThread(api);
        var b = CurrentBackend;
        if (!b.TablePresent || !b.CapabilityAvailable)
            throw PlayersCaps.Off(PlayerStates.GearVisibilityCapability, $"{api}: {b.UnavailableReason ?? "unavailable"}");
        if (!b.ServerWorldLive)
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
        PlayerIdentity.StampOf(live) == PlayerIdentity.StampOf(snapshot);

    private static PlayerGearVisibilityResult StaleResult(EntityId entity, PlayerGearSlots slots, PlayerGearSlots requested, string reason) =>
        new(entity, slots, requested, null, null, PlayerGearVisibilityStatus.StaleSession, reason, null, null, null, null);

    private static Task<PlayerGearVisibilityResult> SubmitForLive(Player live, PlayerGearSlots slots, PlayerGearSlots requested, bool isReplay)
    {
        var mod = isReplay ? null : ModContext.CurrentMod;
        var owner = isReplay ? 0UL : Services.CallerOwner;
        var stamp = PlayerIdentity.StampOf(live);
        var account = live.AccountId != 0 ? live.AccountId : PlayerCharacters.AccountOf(live);
        var charId = PlayerIdentity.Roster.CharacterOf(live);
        var id = Interlocked.Increment(ref _nextPendingId);
        var pending = new PendingWrite
        {
            Source = new TaskCompletionSource<PlayerGearVisibilityResult>(TaskCreationOptions.RunContinuationsAsynchronously),
            Mod = mod,
            SessionStamp = stamp,
            Entity = live.Entity,
            AccountId = account,
            CharacterId = charId,
            Slots = slots,
            Requested = requested,
            IsReplay = isReplay,
        };

        lock (Gate)
        {
            PendingById[id] = pending;
            InFlightBySession[stamp] = InFlightBySession.GetValueOrDefault(stamp) + 1;
            if (mod is not null)
            {
                if (!PendingByMod.TryGetValue(mod, out var set))
                {
                    PendingByMod[mod] = set = [];
                    mod.Retiring += () => RetireMod(mod);
                }
                set.Add(id);
            }
        }

        var rc = CurrentBackend.Submit(owner, live.Entity, slots, requested, outcome => CompletePending(id, outcome));
        if (rc == PlayerStates.Native.Ok) return pending.Source.Task;

        ForgetPending(id);
        return rc switch
        {
            PlayerStates.Native.NotFound => Task.FromResult(StaleResult(live.Entity, slots, requested, "that player session has ended or is no longer in game")),
            PlayerStates.Native.WrongThread => throw new InvalidOperationException("gear visibility writes must run on the server world's tick thread"),
            PlayerStates.Native.Unavailable => throw PlayersCaps.Off(PlayerStates.GearVisibilityCapability, CurrentBackend.UnavailableReason ?? "unavailable"),
            PlayerStates.Native.BufferTooSmall => Task.FromResult(new PlayerGearVisibilityResult(
                live.Entity, slots, requested, null, null, PlayerGearVisibilityStatus.Dropped,
                "tracked-write queue is full; try again on the next step", null, null, null, null)),
            _ => Task.FromResult(new PlayerGearVisibilityResult(
                live.Entity, slots, requested, null, null, PlayerGearVisibilityStatus.Refused,
                $"kiln.playerstate refused the gear visibility write ({rc})", null, null, null, null)),
        };
    }

    private static PendingWrite? ForgetPending(long id)
    {
        lock (Gate)
        {
            if (!PendingById.Remove(id, out var p)) return null;
            if (InFlightBySession.TryGetValue(p.SessionStamp, out var n))
            {
                if (n <= 1) InFlightBySession.Remove(p.SessionStamp);
                else InFlightBySession[p.SessionStamp] = n - 1;
            }
            if (p.Mod is not null && PendingByMod.TryGetValue(p.Mod, out var set)) set.Remove(id);
            return p;
        }
    }

    private static void RetireMod(ModContext mod)
    {
        List<PendingWrite> retired = [];
        lock (Gate)
        {
            if (!PendingByMod.Remove(mod, out var set)) return;
            foreach (var id in set)
            {
                if (!PendingById.Remove(id, out var p)) continue;
                if (InFlightBySession.TryGetValue(p.SessionStamp, out var n))
                {
                    if (n <= 1) InFlightBySession.Remove(p.SessionStamp);
                    else InFlightBySession[p.SessionStamp] = n - 1;
                }
                retired.Add(p);
            }
        }
        foreach (var p in retired) p.Source.TrySetCanceled();
    }

    private static void CompletePending(long id, RawWriteOutcome outcome)
    {
        if (ForgetPending(id) is not { } p) return;
        bool? persisted = null;
        var ok = outcome.Status is PlayerGearVisibilityStatus.Written or PlayerGearVisibilityStatus.Unchanged;
        if (ok)
        {
            if (outcome.Kept == false)
            {
                persisted = false;
            }
            else if (p.IsReplay)
            {
                persisted = p.CharacterId != Guid.Empty && ServiceCharacterData.Store is not null;
                lock (Gate)
                {
                    ReplayingSessions.Remove(p.SessionStamp);
                    if (persisted == true) AppliedSessions.Add(p.SessionStamp);
                }
            }
            else
            {
                persisted = RecordPersisted(p);
                if (persisted == true)
                {
                    lock (Gate)
                    {
                        HandledSessions.Add(p.SessionStamp);
                        AppliedSessions.Add(p.SessionStamp);
                    }
                }
            }
        }
        else if (p.IsReplay)
        {
            lock (Gate) ReplayingSessions.Remove(p.SessionStamp);
        }

        var result = new PlayerGearVisibilityResult(
            outcome.Entity,
            p.Slots,
            p.Requested,
            outcome.BeforeHidden,
            outcome.AfterHidden,
            outcome.Status,
            ok ? null : outcome.Reason,
            outcome.Kept,
            outcome.SaveTracked,
            outcome.ReplicationTracked,
            persisted);
        p.Source.TrySetResult(result);
    }

    private static bool RecordPersisted(PendingWrite p)
    {
        if (p.CharacterId == Guid.Empty) return false;
        // Verify this player's session was not replaced by another connection while the write settled.
        var live = FindLivePlayer(p.Entity);
        if (live is not null && PlayerIdentity.StampOf(live) != p.SessionStamp)
        {
            // Only guard against slot handoff; if the original player disconnected right after the write applied on
            // their entity, their character record may still record the change that landed on them.
            if (PlayerIdentity.Roster.CharacterOf(live) != p.CharacterId) return false;
        }
        var store = ServiceCharacterData.Ensure();
        if (store is null) return false;
        var prev = Parse(store.Get(PersistService, p.AccountId, p.CharacterId));
        var specified = (prev?.Specified ?? 0u) | (uint)p.Slots;
        var hidden = ((prev?.Hidden ?? 0u) & ~(uint)p.Slots) | (uint)(p.Requested & p.Slots);
        return store.Set(PersistService, p.AccountId, p.CharacterId, Serialize(new PersistedRecord(1, specified, hidden)));
    }

    internal static void ReplayPendingJoins()
    {
        var b = CurrentBackend;
        if (!b.TablePresent || !b.CapabilityAvailable || !b.ServerWorldLive) return;
        var roster = PlayerIdentity.Roster;
        if (!roster.Available) return;
        var store = ServiceCharacterData.Ensure();
        if (store is null) return;

        foreach (var player in roster.InGame)
        {
            if (!player.InGame || !player.Entity.IsPlayer) continue;
            var stamp = PlayerIdentity.StampOf(player);
            lock (Gate)
            {
                if (HandledSessions.Contains(stamp) || ReplayingSessions.Contains(stamp)) continue;
            }
            var charId = roster.CharacterOf(player);
            if (charId == Guid.Empty) continue;
            var account = player.AccountId != 0 ? player.AccountId : PlayerCharacters.AccountOf(player);
            var rec = Parse(store.Get(PersistService, account, charId));
            if (rec is null || rec.Specified == 0)
            {
                lock (Gate) HandledSessions.Add(stamp);
                continue;
            }
            // Wait until PlayerState is present on the spawned player entity.
            if (b.Read(player.Entity) is null) continue;
            lock (Gate)
            {
                if (!HandledSessions.Add(stamp)) continue;
                ReplayingSessions.Add(stamp);
            }
            _ = SubmitForLive(player, (PlayerGearSlots)rec.Specified, (PlayerGearSlots)(rec.Hidden & rec.Specified), isReplay: true);
        }
    }

    // Right before Kiln.Saves writes the world save: if an online character with an applied persisted record toggled
    // a tracked gear slot externally (e.g. via the stock UI), update the persisted record so their choice survives reload.
    internal static void OnStaging()
    {
        var b = CurrentBackend;
        if (!b.TablePresent || !b.ServerWorldLive) return;
        var store = ServiceCharacterData.Store;
        var roster = PlayerIdentity.Roster;
        if (store is null || !roster.Available) return;

        foreach (var player in roster.InGame)
        {
            if (!player.InGame || !player.Entity.IsPlayer) continue;
            var stamp = PlayerIdentity.StampOf(player);
            lock (Gate)
            {
                if (!AppliedSessions.Contains(stamp) || ReplayingSessions.Contains(stamp) || InFlightBySession.GetValueOrDefault(stamp) > 0)
                    continue;
            }
            var charId = roster.CharacterOf(player);
            if (charId == Guid.Empty) continue;
            var account = player.AccountId != 0 ? player.AccountId : PlayerCharacters.AccountOf(player);
            var rec = Parse(store.Get(PersistService, account, charId));
            if (rec is null || rec.Specified == 0) continue;
            if (b.Read(player.Entity) is not { } live) continue;
            var tracked = rec.Specified & (uint)live.Known;
            if (tracked == 0) continue;
            var updatedHidden = (rec.Hidden & ~tracked) | ((uint)live.Hidden & tracked);
            if (updatedHidden != rec.Hidden)
                store.Set(PersistService, account, charId, Serialize(new PersistedRecord(1, rec.Specified, updatedHidden)));
        }
    }

    internal static void OnWorldChanged()
    {
        lock (Gate)
        {
            HandledSessions.Clear();
            ReplayingSessions.Clear();
            AppliedSessions.Clear();
            InFlightBySession.Clear();
        }
    }

    internal static void ResetForTests()
    {
        CurrentBackend = NativeBackend.Instance;
        NativeBackend.ResetCache();
        lock (Gate)
        {
            PendingById.Clear();
            PendingByMod.Clear();
            InFlightBySession.Clear();
            HandledSessions.Clear();
            ReplayingSessions.Clear();
            AppliedSessions.Clear();
        }
    }
}
