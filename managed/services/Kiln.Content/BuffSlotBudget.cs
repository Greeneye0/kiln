// SPDX-License-Identifier: MIT
// Public buff-slot budget reader (Content.Buffs.GetSlotBudget, since 0.2.0-dev.33.38, mod API 0.2.81) and native mirrors
// for kiln.internal.buff_room v1 (kiln_buff_room.h) and the v1 prefix of kiln.playerstate (kiln_playerstate.h).
using System.Buffers;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Outcome of <see cref="GameDataRegistry.GetSlotBudget(EntityId)"/>. Since mod API 0.2.81
/// (0.2.0-dev.33.38).</summary>
public enum BuffSlotBudgetStatus
{
    /// <summary>Authoritative server-world Buff slot counts and holders were read.</summary>
    Ready = 0,
    /// <summary>No server world is running yet.</summary>
    NotReady = 1,
    /// <summary>The target entity is none or has no BuffContainer in the server world.</summary>
    TargetNotFound = 2,
    /// <summary>This process is a joined client: it cannot read the server's BuffContainer or bank.</summary>
    RemoteIncomplete = 3,
    /// <summary>The underlying reader could not read the target's buff slots.</summary>
    Unavailable = 4,
}

/// <summary>Why a target does not have Kiln's 128-slot Buff room active. Mirrors <c>KILN_BUFF_ROOM_REASON_*</c> in
/// <c>kiln_buff_room.h</c>, plus <see cref="ServiceMissing"/> and <see cref="NotPlayer"/>. Since mod API 0.2.81
/// (0.2.0-dev.33.38).</summary>
public enum BuffSlotRoomReason
{
    /// <summary>The 128-slot Buff room is active for this target.</summary>
    None = 0,
    /// <summary><c>"expandedRoom": false</c> in <c>kiln/config/content.json</c>.</summary>
    DisabledByConfig = 1,
    /// <summary>This game build has no verified entry for what the room needs.</summary>
    UnsupportedBuild = 2,
    /// <summary>A required game hook could not be installed.</summary>
    HookUnavailable = 3,
    /// <summary>This process does not run that player's world (a joined client).</summary>
    RemoteWorld = 4,
    /// <summary>Buff definitions could not be read, so which effects may leave the window is unknown.</summary>
    DefinitionsUnavailable = 5,
    /// <summary>Memory for the bank could not be reserved.</summary>
    MemoryUnavailable = 6,
    /// <summary>Not decided yet (no world, or the player is not known yet).</summary>
    NotReady = 7,
    /// <summary><c>kiln.internal.buff_room</c> is not loaded (older <c>kiln-content.dll</c>).</summary>
    ServiceMissing = 8,
    /// <summary>Expanded buff slots apply to players only; creatures and NPCs keep the game's 16 Buff slots.</summary>
    NotPlayer = 9,
}

/// <summary>One Buff-group slot holder reported by <see cref="GameDataRegistry.GetSlotBudget(EntityId)"/>. Since mod
/// API 0.2.81 (0.2.0-dev.33.38).</summary>
/// <param name="Index">Current slot index in the Buff group: 0..15 in the game's replicated window, 16..127 in Kiln's
/// bank. Current location only, not identity across steps.</param>
/// <param name="Buff">The buff type id.</param>
/// <param name="Key">The buff's registry key or debug name when known, else <c>buff_&lt;hex&gt;</c>.</param>
/// <param name="DisplayName">What players call this buff (never null or empty).</param>
/// <param name="BuffEntity">The effect entity occupying the row; <see cref="EntityId.None"/> for a partial row.</param>
/// <param name="PendingCleanse">True while the row's pending-removal flag is set.</param>
/// <param name="HiddenInUi"><c>BuffType.hideInUi</c> when buff definitions can be read, else null.</param>
/// <param name="DurationHiddenInUi"><c>BuffType.hideDurationInUi</c> when buff definitions can be read, else null.</param>
/// <param name="Saved">Whether this buff saves with a character when buff definitions can be read, else null (for a game
/// buff, its live <c>BuffType.isSaved</c>; for a buff clone, true only when its own definition or a later edit sets
/// <c>isSaved</c> to true—an inherited flag alone does not save).</param>
/// <param name="ClientDependent">True when an item's <c>equipment.appliedBuff</c> references this buff (must stay in the
/// replicated window so clients can inspect it); null when unknown (native interaction-lock checks are not exposed here).</param>
/// <param name="Remaining">Time left until expiry on the server clock, or null when permanent or unknown.</param>
/// <param name="Level">The buff's level from <c>BuffNetworkData</c>.</param>
public sealed record BuffSlotHolder(
    int Index,
    BuffId Buff,
    string Key,
    string DisplayName,
    EntityId BuffEntity,
    bool PendingCleanse,
    bool? HiddenInUi,
    bool? DurationHiddenInUi,
    bool? Saved,
    bool? ClientDependent,
    TimeSpan? Remaining,
    int Level)
{
    /// <summary>True when this row is currently in Kiln's bank (index 16..127), false when in the game's 16-row window.</summary>
    public bool InBank => Index >= BuffRoomNative.WindowCapacity;

    /// <summary>True when the row carries a buff type id without an effect entity (<c>entity == 0, type != 0</c>).</summary>
    public bool PartialRow => BuffEntity.IsNone && !Buff.IsNone;
}

/// <summary>A target entity's Buff-group slot budget and current holders from
/// <see cref="GameDataRegistry.GetSlotBudget(EntityId)"/>. Since mod API 0.2.81 (0.2.0-dev.33.38).</summary>
public sealed record BuffSlotBudgetResult : IKilnResult
{
    /// <summary>True when authoritative Buff slot counts were read (<see cref="Status"/> is <see cref="BuffSlotBudgetStatus.Ready"/>).</summary>
    public bool Ok { get; init; }

    /// <summary>Why <see cref="Ok"/> is false; null when ready.</summary>
    public string? Reason { get; init; }

    /// <summary>Read outcome (<see cref="BuffSlotBudgetStatus.Ready"/>, <see cref="BuffSlotBudgetStatus.RemoteIncomplete"/>, etc.).</summary>
    public BuffSlotBudgetStatus Status { get; init; }

    /// <summary>True when read from the authoritative server world.</summary>
    public bool Authoritative { get; init; }

    /// <summary>True when every Buff row of the target was read (false on a joined client or a truncated read).</summary>
    public bool Complete { get; init; }

    /// <summary>The queried entity.</summary>
    public EntityId Target { get; init; }

    /// <summary>True when Kiln's 128-slot Buff room is active for this target.</summary>
    public bool Expanded { get; init; }

    /// <summary>Why <see cref="Expanded"/> is false; <see cref="BuffSlotRoomReason.None"/> when active.</summary>
    public BuffSlotRoomReason ExpansionReason { get; init; }

    /// <summary>Human-readable explanation of <see cref="ExpansionReason"/>; null when <see cref="Expanded"/> is true.</summary>
    public string? ExpansionDetail { get; init; }

    /// <summary>Total Buff-group capacity for this target (128 when expanded, 16 otherwise; 0 when not ready).</summary>
    public int Capacity { get; init; }

    /// <summary>Occupied Buff-group rows across window and bank.</summary>
    public int Used { get; init; }

    /// <summary>Free Buff-group rows (<c>Capacity - Used</c>, clamped at 0).</summary>
    public int Free => Math.Max(0, Capacity - Used);

    /// <summary>Capacity of the game's replicated Buff window (16 when ready, 0 otherwise).</summary>
    public int WindowCapacity { get; init; }

    /// <summary>Occupied rows in the game's 16-row replicated window (indices 0..15).</summary>
    public int WindowUsed { get; init; }

    /// <summary>Free rows in the game's 16-row replicated window.</summary>
    public int WindowFree => Math.Max(0, WindowCapacity - WindowUsed);

    /// <summary>True when all 16 replicated window rows are occupied (a client may refuse a consumable even while
    /// <see cref="Free"/> is positive in the bank).</summary>
    public bool WindowSaturated => WindowCapacity > 0 && WindowUsed >= WindowCapacity;

    /// <summary>Capacity of Kiln's Buff bank (112 when expanded, 0 otherwise).</summary>
    public int BankCapacity { get; init; }

    /// <summary>Occupied rows in Kiln's Buff bank (indices 16..127).</summary>
    public int BankUsed { get; init; }

    /// <summary>Free rows in Kiln's Buff bank.</summary>
    public int BankFree => Math.Max(0, BankCapacity - BankUsed);

    /// <summary>Active Buff-group effects that will save with the character (game buffs with live <c>isSaved</c> true and
    /// buff clones whose own definition or a later edit sets <c>isSaved</c> to true).</summary>
    public int SavedCount { get; init; }

    /// <summary>Maximum Buff-group effects the character file keeps (16 when ready, 0 otherwise).</summary>
    public int SavedCapacity { get; init; }

    /// <summary>Active saveable Buff-group effects beyond the 16-effect character save cap that cannot carry over.</summary>
    public int SavedOver => Math.Max(0, SavedCount - SavedCapacity);

    /// <summary>Current Buff-group slot holders in index order (0..15 window, 16..127 bank).</summary>
    public IReadOnlyList<BuffSlotHolder> Holders { get; init; } = [];
}

/// <summary>Mirror of <c>native/core/abi/services/kiln_buff_room.h</c> (<c>kiln.internal.buff_room</c> v1) and the v1
/// prefix of <c>kiln_playerstate.h</c> (<c>kiln.playerstate</c> v1).</summary>
internal static unsafe class BuffRoomNative
{
    public const string RoomService = "kiln.internal.buff_room";
    public const uint RoomVersion = 1;
    public const string PlayerStateService = "kiln.playerstate";
    public const uint PlayerStateVersion = 1;

    public const int WindowCapacity = 16;
    public const int BankCapacity = 112;
    public const int ExpandedCapacity = 128;
    public const int SavedCapacity = 16;

    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5;

    public const uint ReasonNone = 0, ReasonConfig = 1, ReasonBuild = 2, ReasonHook = 3, ReasonWorld = 4,
        ReasonData = 5, ReasonMemory = 6, ReasonNotReady = 7;

    public const uint RefusedFull = 1, RefusedWindow = 2, RefusedSaved = 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct Row  // 16 bytes
    {
        public uint Entity, Type, State, Index;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Budget  // 36 bytes
    {
        public uint Size, Active, Reason, Capacity, Used, WindowUsed, BankUsed, Saved, SavedOver;

        public static Budget New() => new() { Size = (uint)sizeof(Budget) };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Refusal  // 24 bytes
    {
        public ulong Step;
        public uint Player, Item, Type, What;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RoomTable  // 40 bytes on 64-bit
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, Row*, uint, uint*, int> Rows;
        public delegate* unmanaged[Cdecl]<uint, Budget*, int> Budget;
        public delegate* unmanaged[Cdecl]<uint, uint, int> Contains;
        public delegate* unmanaged[Cdecl]<Refusal*, uint, uint*, int> TakeRefusals;
    }

    // ---- kiln.playerstate v1 prefix ----

    [StructLayout(LayoutKind.Sequential)]
    public struct PsStatus  // 200 bytes
    {
        public uint Size;
        public byte Reflection, Cancel, Names, Items;
        public uint Sources;
        public byte ClientHold, Aim, R2, R3;
        public ulong Scans, EntitiesRead, ScanNs;
        public fixed byte Detail[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PsAction  // 64 bytes
    {
        public uint Sequence;
        public ushort Trigger;
        public byte Input, CallIndex;
        public long TriggerTime, PlayedNs, LengthNs;
        public ulong UsedSlot;
        public uint UsedItem, UsedPide, AmmoItem, CostItem, SubIndex, Host;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PsSnapshot  // 544 bytes
    {
        public uint Size, Entity, World, Known;
        public fixed ulong Values[24];
        public PsAction Action;
        public byte HasAction, HasVitals, HasJump, InBase;
        public ushort Health, HealthMax, Stamina, StaminaMax, Mana, ManaMax, BodyHeat, BodyHeatMax, Special, SpecialMax,
            Fog, FogMax, Oxygen, OxygenMax, Level, Comfort;
        public byte JumpCount, CanSwim, CanDive, HasBuffs;
        public byte FoodBuffs, Buffs, Debuffs, RestedBuff, TerrainDebuff, Hungry, R1, R2;
        public long LastJumpTime, ServerTime, GliderTime;
        public float WaterDepth, R3;
        public fixed uint ClientVersions[48];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PsBuff  // 40 bytes
    {
        public uint Id, Entity, Slot, Cleansed;
        public long LifeNs, EndNs;
        public uint Level, Index;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PsItemInfo  // 288 bytes
    {
        public uint Size, Id, Category, Ammunition, Slot, Buff, BuffSlot, NameLen;
        public fixed byte Name[128];
        public fixed byte CategoryName[32];
        public fixed byte SlotName[32];
        public fixed byte AmmunitionName[32];
        public fixed byte BuffSlotName[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PsTablePrefix  // first 80 bytes of kiln.playerstate v1 (every v1 table is >= 136 bytes)
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<PsStatus*, int> GetStatus;
        public void* GetSourceInfo;
        public void* EnumEntry;
        public delegate* unmanaged[Cdecl]<uint*, uint, uint, PsSnapshot*, int> Scan;
        public void* GetEquipment;
        public void* EquipmentSlotName;
        public delegate* unmanaged[Cdecl]<uint, PsBuff*, uint, uint*, int> GetBuffs;
        public void* SlotItem;
        public delegate* unmanaged[Cdecl]<uint, PsItemInfo*, int> GetItemInfo;
    }

    private static IKilnBackend? _roomBackend;
    private static RoomTable* _room;
    private static IKilnBackend? _psBackend;
    private static PsTablePrefix* _ps;

    internal static bool LayoutValid =>
        sizeof(Row) == 16 && sizeof(Budget) == 36 && sizeof(Refusal) == 24 && sizeof(RoomTable) == 8 + 4 * sizeof(nint) &&
        sizeof(PsStatus) == 200 && sizeof(PsAction) == 64 && sizeof(PsSnapshot) == 544 &&
        sizeof(PsBuff) == 40 && sizeof(PsItemInfo) == 288;

    internal static RoomTable* Room()
    {
        if (!LayoutValid) return null;
        var b = Backend.Current;
        if (ReferenceEquals(b, _roomBackend) && _room != null) return _room;
        var p = (RoomTable*)b.Service(RoomService, RoomVersion);
        if (p != null && (p->Header.Version != RoomVersion || p->Header.Size < (uint)sizeof(RoomTable))) p = null;
        _roomBackend = b;
        _room = p;
        return p;
    }

    internal static PsTablePrefix* PlayerState()
    {
        if (!LayoutValid) return null;
        var b = Backend.Current;
        if (ReferenceEquals(b, _psBackend) && _ps != null) return _ps;
        var p = (PsTablePrefix*)b.Service(PlayerStateService, PlayerStateVersion);
        if (p != null && (p->Header.Version < PlayerStateVersion || p->Header.Size < (uint)sizeof(PsTablePrefix))) p = null;
        _psBackend = b;
        _ps = p;
        return p;
    }

    internal static bool? PlayerStateReflection()
    {
        var ps = PlayerState();
        if (ps == null || ps->GetStatus == null) return null;
        PsStatus s = default;
        s.Size = (uint)sizeof(PsStatus);
        return ps->GetStatus(&s) == Ok && s.Reflection != 0;
    }

    internal static void ResetCaches()
    {
        _roomBackend = null;
        _room = null;
        _psBackend = null;
        _ps = null;
    }
}

/// <summary>Implements <see cref="GameDataRegistry.GetSlotBudget(EntityId)"/> and shared buff-slot metadata lookup.</summary>
internal static unsafe class BuffSlotBudgetReader
{
    internal readonly record struct BuffMeta(
        string Key,
        string DisplayName,
        bool? HiddenInUi,
        bool? DurationHiddenInUi,
        bool? Saved,
        bool? ClientDependent);

    /// <summary>Tests: overrides buff-type metadata lookup (null uses Content.Buffs + DisplayNames + item appliedBuff cache).</summary>
    internal static Func<uint, BuffMeta>? MetaOverride;

    private static ulong _appliedBuffGen = ulong.MaxValue;
    private static HashSet<uint>? _appliedBuffs;

    internal static void ResetForTests()
    {
        BuffRoomNative.ResetCaches();
        BuffSaveability.ResetForTests();
        MetaOverride = null;
        _appliedBuffGen = ulong.MaxValue;
        _appliedBuffs = null;
    }

    internal static BuffSlotRoomReason MapReason(uint code) => code switch
    {
        BuffRoomNative.ReasonNone => BuffSlotRoomReason.None,
        BuffRoomNative.ReasonConfig => BuffSlotRoomReason.DisabledByConfig,
        BuffRoomNative.ReasonBuild => BuffSlotRoomReason.UnsupportedBuild,
        BuffRoomNative.ReasonHook => BuffSlotRoomReason.HookUnavailable,
        BuffRoomNative.ReasonWorld => BuffSlotRoomReason.RemoteWorld,
        BuffRoomNative.ReasonData => BuffSlotRoomReason.DefinitionsUnavailable,
        BuffRoomNative.ReasonMemory => BuffSlotRoomReason.MemoryUnavailable,
        BuffRoomNative.ReasonNotReady => BuffSlotRoomReason.NotReady,
        _ => BuffSlotRoomReason.NotReady,
    };

    internal static string ReasonDetail(BuffSlotRoomReason reason) => reason switch
    {
        BuffSlotRoomReason.None => "",
        BuffSlotRoomReason.DisabledByConfig => "\"expandedRoom\": false in kiln/config/content.json",
        BuffSlotRoomReason.UnsupportedBuild => "this game build has no verified entry for expanded buff slots",
        BuffSlotRoomReason.HookUnavailable => "a required buff-room hook could not be installed",
        BuffSlotRoomReason.RemoteWorld => "this process does not run that player's world (joined client)",
        BuffSlotRoomReason.DefinitionsUnavailable => "buff definitions could not be read",
        BuffSlotRoomReason.MemoryUnavailable => "memory for the expanded buff room could not be reserved",
        BuffSlotRoomReason.NotReady => "not decided yet (no world, or the player is not known yet)",
        BuffSlotRoomReason.ServiceMissing => "kiln.internal.buff_room is not loaded",
        BuffSlotRoomReason.NotPlayer => "expanded buff slots apply to players only",
        _ => "expanded buff slots are not active",
    };

    internal static BuffSlotBudgetResult Read(EntityId target)
    {
        var ps = BuffRoomNative.PlayerState();
        if (ps == null || ps->GetStatus == null || ps->Scan == null || ps->GetBuffs == null)
            throw ContentCaps.Off(ContentCaps.BuffSlotBudget, "kiln.playerstate is not loaded");
        BuffRoomNative.PsStatus st = default;
        st.Size = (uint)sizeof(BuffRoomNative.PsStatus);
        if (ps->GetStatus(&st) != BuffRoomNative.Ok || st.Reflection == 0)
            throw ContentCaps.Off(ContentCaps.BuffSlotBudget, "kiln.playerstate read nothing from the game's reflection");

        // Probe world side and server clock via Scan before reading BuffContainer.
        var probe = target.IsNone ? 1u : target.Value;
        BuffRoomNative.PsSnapshot snap = default;
        snap.Size = (uint)sizeof(BuffRoomNative.PsSnapshot);
        var scanRc = ps->Scan(&probe, 1, 0, &snap);
        if (scanRc == BuffRoomNative.WrongThread)
            throw new InvalidOperationException("GameDataRegistry.GetSlotBudget: not on the world's thread");
        if (scanRc == BuffRoomNative.Unavailable)
        {
            return new BuffSlotBudgetResult
            {
                Ok = false,
                Reason = "no server world is running",
                Status = BuffSlotBudgetStatus.NotReady,
                Authoritative = false,
                Complete = false,
                Target = target,
                Expanded = false,
                ExpansionReason = BuffSlotRoomReason.NotReady,
                ExpansionDetail = "no server world is running",
            };
        }
        if (scanRc != BuffRoomNative.Ok)
        {
            return new BuffSlotBudgetResult
            {
                Ok = false,
                Reason = $"kiln.playerstate scan failed (result {scanRc})",
                Status = BuffSlotBudgetStatus.Unavailable,
                Authoritative = false,
                Complete = false,
                Target = target,
                Expanded = false,
                ExpansionReason = BuffSlotRoomReason.NotReady,
                ExpansionDetail = $"kiln.playerstate scan failed (result {scanRc})",
            };
        }
        if (snap.World != 0)
        {
            return new BuffSlotBudgetResult
            {
                Ok = false,
                Reason = "a joined client cannot read the server's buff slots or bank",
                Status = BuffSlotBudgetStatus.RemoteIncomplete,
                Authoritative = false,
                Complete = false,
                Target = target,
                Expanded = false,
                ExpansionReason = BuffSlotRoomReason.RemoteWorld,
                ExpansionDetail = ReasonDetail(BuffSlotRoomReason.RemoteWorld),
            };
        }
        if (target.IsNone)
        {
            return new BuffSlotBudgetResult
            {
                Ok = false,
                Reason = "no target entity",
                Status = BuffSlotBudgetStatus.TargetNotFound,
                Authoritative = true,
                Complete = true,
                Target = target,
                Expanded = false,
                ExpansionReason = BuffSlotRoomReason.NotPlayer,
                ExpansionDetail = "no target entity",
            };
        }

        // Read every row of BuffContainer (+ bank when kiln.internal.buff_room is active) using fast stackalloc + ArrayPool retry.
        var (readRc, rows, complete) = ReadBuffs(ps, target);
        if (readRc == BuffRoomNative.WrongThread)
            throw new InvalidOperationException("GameDataRegistry.GetSlotBudget: not on the world's thread");
        if (readRc == BuffRoomNative.NotFound)
        {
            return new BuffSlotBudgetResult
            {
                Ok = false,
                Reason = $"entity {target} has no buff container in the server world",
                Status = BuffSlotBudgetStatus.TargetNotFound,
                Authoritative = true,
                Complete = true,
                Target = target,
                Expanded = false,
                ExpansionReason = BuffSlotRoomReason.NotReady,
                ExpansionDetail = $"entity {target} has no buff container in the server world",
            };
        }
        if (readRc != BuffRoomNative.Ok && readRc != BuffRoomNative.BufferTooSmall)
        {
            return new BuffSlotBudgetResult
            {
                Ok = false,
                Reason = $"kiln.playerstate buffs failed (result {readRc})",
                Status = BuffSlotBudgetStatus.Unavailable,
                Authoritative = true,
                Complete = false,
                Target = target,
                Expanded = false,
                ExpansionReason = BuffSlotRoomReason.NotReady,
                ExpansionDetail = $"kiln.playerstate buffs failed (result {readRc})",
            };
        }

        var nowNs = snap.ServerTime;
        var holders = BuildHolders(rows, nowNs, ps, st.Items != 0);

        // Fallback counts computed directly from holders (used when kiln.internal.buff_room is missing or entity is not a player).
        int fallbackWindowUsed = 0, fallbackSaved = 0;
        foreach (var h in holders)
        {
            if (h.PartialRow) continue;
            if (!h.InBank) fallbackWindowUsed++;
            if (h.Saved == true) fallbackSaved++;
        }

        var room = BuffRoomNative.Room();
        bool expanded = false;
        BuffSlotRoomReason expansionReason;
        string? expansionDetail;
        int capacity = BuffRoomNative.WindowCapacity;
        int windowCap = BuffRoomNative.WindowCapacity;
        int bankCap = 0;
        int windowUsed = fallbackWindowUsed;
        int bankUsed = 0;
        int used = fallbackWindowUsed;
        int saved = fallbackSaved;
        int savedCap = BuffRoomNative.SavedCapacity;

        if (room == null || room->Budget == null)
        {
            expansionReason = BuffSlotRoomReason.ServiceMissing;
            expansionDetail = ReasonDetail(expansionReason);
        }
        else
        {
            var nb = BuffRoomNative.Budget.New();
            var brc = room->Budget(target.Value, &nb);
            if (brc == BuffRoomNative.Ok)
            {
                if (nb.Reason == BuffRoomNative.ReasonWorld)
                {
                    return new BuffSlotBudgetResult
                    {
                        Ok = false,
                        Reason = "a joined client cannot read the server's buff slots or bank",
                        Status = BuffSlotBudgetStatus.RemoteIncomplete,
                        Authoritative = false,
                        Complete = false,
                        Target = target,
                        Expanded = false,
                        ExpansionReason = BuffSlotRoomReason.RemoteWorld,
                        ExpansionDetail = ReasonDetail(BuffSlotRoomReason.RemoteWorld),
                    };
                }
                expanded = nb.Active != 0;
                expansionReason = expanded ? BuffSlotRoomReason.None : MapReason(nb.Reason);
                expansionDetail = expanded ? null : ReasonDetail(expansionReason);
                capacity = nb.Capacity > 0 ? (int)nb.Capacity : (expanded ? BuffRoomNative.ExpandedCapacity : BuffRoomNative.WindowCapacity);
                bankCap = expanded ? Math.Max(0, capacity - windowCap) : 0;
                windowUsed = (int)nb.WindowUsed;
                bankUsed = (int)nb.BankUsed;
                used = (int)nb.Used;
                saved = (int)nb.Saved;
            }
            else if (brc == BuffRoomNative.NotFound)
            {
                // Entity has a BuffContainer in the server world, so it is a creature/NPC (not a player).
                expansionReason = BuffSlotRoomReason.NotPlayer;
                expansionDetail = ReasonDetail(expansionReason);
            }
            else
            {
                expansionReason = BuffSlotRoomReason.NotReady;
                expansionDetail = ReasonDetail(expansionReason);
            }
        }

        return new BuffSlotBudgetResult
        {
            Ok = true,
            Reason = null,
            Status = BuffSlotBudgetStatus.Ready,
            Authoritative = true,
            Complete = complete,
            Target = target,
            Expanded = expanded,
            ExpansionReason = expansionReason,
            ExpansionDetail = expansionDetail,
            Capacity = capacity,
            Used = used,
            WindowCapacity = windowCap,
            WindowUsed = windowUsed,
            BankCapacity = bankCap,
            BankUsed = bankUsed,
            SavedCount = saved,
            SavedCapacity = savedCap,
            Holders = holders,
        };
    }

    internal static (int Rc, BuffRoomNative.PsBuff[] Rows, bool Complete) ReadBuffs(BuffRoomNative.PsTablePrefix* ps, EntityId target)
    {
        const int StackCap = 40;
        var fast = stackalloc BuffRoomNative.PsBuff[StackCap];
        uint n = 0;
        var rc = ps->GetBuffs(target.Value, fast, StackCap, &n);
        if (rc == BuffRoomNative.Ok)
        {
            var count = (int)Math.Min(n, (uint)StackCap);
            var copy = count == 0 ? [] : new BuffRoomNative.PsBuff[count];
            for (var i = 0; i < count; i++) copy[i] = fast[i];
            return (rc, copy, true);
        }
        if (rc != BuffRoomNative.BufferTooSmall || n == 0) return (rc, [], false);

        BuffRoomNative.PsBuff[]? rented = null;
        try
        {
            var cap = Math.Clamp((int)n, StackCap, 4096);
            rented = ArrayPool<BuffRoomNative.PsBuff>.Shared.Rent(cap);
            fixed (BuffRoomNative.PsBuff* p = rented) rc = ps->GetBuffs(target.Value, p, (uint)rented.Length, &n);
            if (rc == BuffRoomNative.BufferTooSmall && n > (uint)rented.Length && n <= 4096)
            {
                ArrayPool<BuffRoomNative.PsBuff>.Shared.Return(rented);
                rented = ArrayPool<BuffRoomNative.PsBuff>.Shared.Rent((int)n);
                fixed (BuffRoomNative.PsBuff* p = rented) rc = ps->GetBuffs(target.Value, p, (uint)rented.Length, &n);
            }
            if (rc != BuffRoomNative.Ok && rc != BuffRoomNative.BufferTooSmall) return (rc, [], false);
            var count = (int)Math.Min(n, (uint)rented.Length);
            var copy = count == 0 ? [] : new BuffRoomNative.PsBuff[count];
            Array.Copy(rented, copy, count);
            return (rc, copy, rc == BuffRoomNative.Ok);
        }
        finally
        {
            if (rented is not null) ArrayPool<BuffRoomNative.PsBuff>.Shared.Return(rented);
        }
    }

    private static List<BuffSlotHolder> BuildHolders(BuffRoomNative.PsBuff[] rows, long nowNs, BuffRoomNative.PsTablePrefix* ps, bool hasItems)
    {
        var holders = new List<BuffSlotHolder>();
        for (var i = 0; i < rows.Length; i++)
        {
            ref readonly var b = ref rows[i];
            if (b.Slot != 1u) continue;  // Buff slot group only (Food/Debuff/Rested/Terrain have separate fixed arrays)
            var meta = ResolveMeta(b.Id, ps, hasItems);
            TimeSpan? remaining = b.EndNs > 0 && nowNs > 0 && b.EndNs != long.MaxValue
                ? TimeSpan.FromTicks(Math.Max(0, b.EndNs - nowNs) / 100)
                : null;
            holders.Add(new BuffSlotHolder(
                Index: (int)b.Index,
                Buff: new BuffId(b.Id),
                Key: meta.Key,
                DisplayName: meta.DisplayName,
                BuffEntity: new EntityId(b.Entity),
                PendingCleanse: (b.Cleansed & 0xFFu) != 0,
                HiddenInUi: meta.HiddenInUi,
                DurationHiddenInUi: meta.DurationHiddenInUi,
                Saved: meta.Saved,
                ClientDependent: meta.ClientDependent,
                Remaining: remaining,
                Level: (int)b.Level));
        }
        if (holders.Count > 1) holders.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        return holders;
    }

    internal static BuffMeta ResolveMeta(uint buffId, BuffRoomNative.PsTablePrefix* ps = null, bool hasItems = false)
    {
        if (MetaOverride is { } ov) return ov(buffId);
        var key = $"buff_{buffId:x8}";
        string? displayName = null;
        bool? hidden = null, durationHidden = null, saved = null;
        if (buffId != 0 && Content.GameDataAvailable)
        {
            try
            {
                if (Content.Buffs.Get(buffId) is { } entry)
                {
                    if (!string.IsNullOrEmpty(entry.Name)) key = entry.Name;
                    displayName = entry.DisplayName;
                    hidden = TryReadBool(entry, "hideInUi");
                    durationHidden = TryReadBool(entry, "hideDurationInUi");
                    saved = BuffSaveability.EffectiveSaved(entry);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException
                                          or NotSupportedException or KilnUnavailableException)
            {
                // Definitions unavailable right now; fall back to DisplayNames below.
            }
        }
        displayName ??= buffId == 0 ? BuffId.None.DisplayName : DisplayNames.Buff(buffId).Name;
        bool? clientDependent = IsItemAppliedBuff(buffId, ps, hasItems) ? true : null;
        return new BuffMeta(key, displayName, hidden, durationHidden, saved, clientDependent);
    }

    private static bool? TryReadBool(GameDataEntry entry, string path)
    {
        try { return entry.Get(path).Bool; }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            return null;
        }
    }

    // Builds the set of BuffType ids referenced by any ItemInfo.equipment.appliedBuff once per content generation.
    private static bool IsItemAppliedBuff(uint buffId, BuffRoomNative.PsTablePrefix* ps, bool hasItems)
    {
        if (buffId == 0 || ps == null || !hasItems || ps->GetItemInfo == null) return false;
        try
        {
            var status = Content.Status();
            if (status is not { Ready: true }) return false;
            if (_appliedBuffs is not null && _appliedBuffGen == status.Generation) return _appliedBuffs.Contains(buffId);
            var set = new HashSet<uint>();
            BuffRoomNative.PsItemInfo info = default;
            info.Size = (uint)sizeof(BuffRoomNative.PsItemInfo);
            foreach (var item in Content.Items)
            {
                info.Size = (uint)sizeof(BuffRoomNative.PsItemInfo);
                if (ps->GetItemInfo(item.Id, &info) == BuffRoomNative.Ok && info.Buff != 0)
                    set.Add(info.Buff);
            }
            _appliedBuffs = set;
            _appliedBuffGen = status.Generation;
            return set.Contains(buffId);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            return false;
        }
    }
}
