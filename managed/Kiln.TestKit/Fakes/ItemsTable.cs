// SPDX-License-Identifier: MIT
// The fake kiln.items (native/core/abi/services/kiln_items.h: the v1 table and v8's gear functions; v2-v7 answer
// unavailable) under the real Kiln.Items.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.TestKit;

/// <summary>Mirror of <c>kiln_items.h</c>'s v1 table, the v8 gear functions and the structs they use. The sizes are pinned
/// by tests to Kiln.Items' private mirrors (ItemsNative).</summary>
internal static unsafe partial class ItemsAbi
{
    public const string Service = "kiln.items";
    // the whole v9 table: v1, the gear functions (v8) and container renames (v9) are modelled; water (v2), instances (v4),
    // equip (v5), equipment sets (v6) and socket rolls (v7) answer unavailable; v3 (moves, names, transfers, the result peek)
    // is left null
    public const uint Version = 9;
    public const int MaxChanges = 16, MaxInventories = 32, MessageMax = 160;

    // KilnItemsRequest.flags
    public const uint Level = 0x01, Rarity = 0x02, ExactSlot = 0x04, AllOrNothing = 0x08, Notify = 0x10, NoMerge = 0x20,
        DryRun = 0x40, Recipe = 0x80, Unlock = 0x100, GemSlot = 0x200;
    // v7 (the gem wave): sockets on any gear and the re-creation of gear; the kit models none of them (Unavailable)
    public const uint GemSlotAny = 0x400, Replace = 0x800, Dye = 0x1000, Durability = 0x2000;
    public const uint KnownFlags = 0x3FFF;
    // 1.0 (GitHub #416): a give in place of a whole plain stack (KilnItemsStackReplaceRequest), modelled; status2 says so
    public const uint ReplaceStack = 0x20000, HasReplaceStack = 0x100;
    public const int ProgramNone = 0, ProgramPending = 1, ProgramActive = 2, ProgramRunning = 3, ProgramBroken = 4;

    // KilnItemsResult.status
    public const int Done = 0, Partial = 1, NoRoom = 2, NotEnough = 3, NoInventory = 4, UnknownItem = 5, SlotChanged = 6, Refused = 7,
        StatusUnavailable = 8, Dropped = 9;

    // find_inventories flags; InventorySetup flags
    public const uint FindContainers = 1, FindPlayers = 2, FindNpcs = 4, FindNonEmpty = 8;
    public const byte SetupIsPlayer = 0x01;
    public const byte CategoryGeneric = 4;
    public const byte SlotGear = 0x04;
    public const uint ItemFlagHasPide = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    public struct Request
    {
        public uint Size, Flags, Entity, Item, Count, Level;
        public byte Rarity, Unlock, R1, R2;
        public uint Pide;
        public ulong Slot;
    }

    /// <summary>KilnItemsStackReplaceRequest (1.0, GitHub #416): the give and its v7 extension (dye, durability: the kit
    /// models neither), then the item and the whole count of the stack replaced. 72 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StackReplaceRequest
    {
        public Request Base;
        public uint Dye;
        public float Durability;
        public uint R0, R1;
        public uint OldItem, OldCount;
        public uint R2, R3;
    }

    /// <summary>KilnItemsStatus2 (v3's status): the kit fills only <see cref="Reserved"/>'s bits (moves, names and transfer
    /// hooks stay off: the v3 functions are not there). 216 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status2
    {
        public uint Size;
        public byte Moves, Names, TransferHooks, HooksInstalled;
        public uint Rules, Handlers, Reporters, Pad;
        public ulong TransfersSeen, TransfersCanceled, MovesDone;
        public uint NamesFound, Reserved;
        public fixed byte Detail[MessageMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Change
    {
        public ulong Slot;
        public uint Item, Amount, Pide, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Result
    {
        public uint Size;
        public int Status;
        public ulong Ticket;
        public uint Entity, Item, Requested, Done, GameError, ChangeCount, Flags, Steps;
        public fixed byte Changes[MaxChanges * 24];
        public fixed byte Message[MessageMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Slot
    {
        public ulong Id;
        public uint Item, Count, Pide;
        public ushort Level;
        public byte Rarity, Flags, Link, Category;
        public ushort State;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Inventory
    {
        public uint Size, Entity;
        public byte Initialized, SetupFlags, GenericSlots, AvailableSlots;
        public uint InventoryCount, SlotTotal, UsedSlots;
        public fixed uint Inventories[MaxInventories];
        public fixed byte Categories[MaxInventories];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ItemInfo
    {
        public uint Size, Id;
        public fixed byte Guid[16];
        public ushort MaxStack;
        public byte Category, Rarity;
        public uint ItemFlags, LevelMin, LevelMax;
        public byte EquipSlot, Gear, Class, R1;
        public NativeStr Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte Transactions, Read, Catalog, Program;
        public uint Pending, Items;
        public ulong Committed, RolledBack, ProgramUpdates;
        public fixed byte Detail[MessageMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, Request*, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, ulong*, int> Give;
        public delegate* unmanaged[Cdecl]<ulong, Request*, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, ulong*, int> Take;
        public delegate* unmanaged[Cdecl]<ulong, int> Cancel;
        public delegate* unmanaged[Cdecl]<ulong, void> CancelOwner;
        public delegate* unmanaged[Cdecl]<uint, Inventory*, Slot*, uint, uint*, int> Read;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint, uint*, int> FindInventories;
        public delegate* unmanaged[Cdecl]<uint> ItemCount;
        public delegate* unmanaged[Cdecl]<uint, ItemInfo*, int> ItemAt;
        public delegate* unmanaged[Cdecl]<uint, ItemInfo*, int> ItemInfoOf;
        public delegate* unmanaged[Cdecl]<NativeStr, uint> FindItem;
        public delegate* unmanaged[Cdecl]<byte*, uint> IdOfGuid;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    // ---- v8: gear (kiln_items.h "gear") ----
    public const uint GearAvailable = 0x01, GearUnlocked = 0x02, GearLevel = 0x04, GearForceSlot = 0x08, GearDurabilityRefresh = 0x10,
        GearDurabilityRepair = 0x20, GearDryRun = 0x40, GearNotEquipped = 0x80;
    public const uint GearAnyLevel = 0x200, GearDurabilityMax = 0x400;  // package P7
    public const int GearMaxDurability = 1000000;
    public const uint GearOps = GearAvailable | GearUnlocked | GearLevel | GearDurabilityRefresh | GearDurabilityRepair | GearDurabilityMax;
    public const uint GearFlags = GearOps | GearForceSlot | GearDryRun | GearNotEquipped | GearAnyLevel;
    public const int GearDone = 0, GearStale = 1, GearNotGear = 2, GearNoSlot = 3, GearOutOfRange = 4, GearEquipped = 5, GearUnavailable = 6,
        GearDropped = 7, GearRefused = 8;
    public const uint GearChangedPerks = 0x01, GearChangedLevel = 0x02, GearChangedDurability = 0x04, GearChangedState = 0x08,
        GearChangedDurabilityMax = 0x10;
    public const uint GearHasPerks = 0x01, GearHasLevel = 0x02, GearHasDurability = 0x04, GearEquippedNow = 0x08, GearDurabilityInit = 0x10;
    public const ushort StateDurabilityInitialized = 0x02, StateHasLevel = 0x10, StateHasGemSlot = 0x100;  // ItemStateFlag masks

    [StructLayout(LayoutKind.Sequential)]
    public struct GearRequest
    {
        public uint Size, Flags, Entity, Stamp, Item;
        public byte Available, Unlocked;
        public ushort Reserved0;
        public uint Level;
        public int DurabilityMax;  // package P7 (was reserved)
        public uint R0, R1;
    }

    // ---- v8 (package P7): power and armour scales (kiln_items.h "power and armour scales") ----
    public const uint ScalePower = 0x01, ScaleArmor = 0x02;
    public const int ScaleCapacity = 8192;

    [StructLayout(LayoutKind.Sequential)]
    public struct GearScale
    {
        public uint Size, Flags, Entity, Stamp;
        public float Power, Armor;
        public uint R0, R1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ScaleStatus
    {
        public uint Size;
        public byte Power, Armor, PowerHooked, ArmorHooked;
        public uint Entries, Capacity, Reserved;
        public ulong Powered, Armored, Faults;
        public fixed byte Detail[MessageMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GearState
    {
        public uint Flags, Item;
        public byte Available, Unlocked, Rarity, TypeRarity, MaxAvailable, RarityUi, LevelUi, Reserved0;
        public uint Level, LevelMax, TypeLevelMin, TypeLevelMax;
        public int Durability, DurabilityMax;
        public ushort State, Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GearResult
    {
        public uint Size;
        public int Status;
        public ulong Ticket;
        public uint Entity, Stamp, Flags, Changed, Steps, Reserved;
        public ulong Step;
        public GearState Before, After;
        public fixed byte Message[MessageMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GearStatus
    {
        public uint Size;
        public byte Available, Program, Replicated, Saved;
        public uint Pending;
        public ulong Writes, Refused;
        public fixed byte Detail[MessageMax];
    }

    // ---- v8 (package P3): upgrades (kiln_items.h "upgrades") ----
    public const uint UpgradeWrite = 0x01, UpgradeDryRun = 0x02;
    public const int UpgradeCantPay = 9, UpgradeBadPayer = 10, UpgradeChanged = 11, UpgradeMaxCosts = 8, UpgradeMaxPayers = 8, UpgradeMaxCount = 100000;

    [StructLayout(LayoutKind.Sequential)]
    public struct UpgradeRequest
    {
        public uint Size, Flags, Player, CostCount, PayerCount, ExpectAvailable;
        public GearRequest Gear;
        public fixed uint Costs[16];  // (item, count) pairs
        public fixed uint Payers[8];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UpgradeResult
    {
        public uint Size;
        public int Status;
        public ulong Ticket;
        public uint Flags, CostCount, PaidFromPlayer, Reserved;
        public fixed uint Paid[8];
        public fixed uint Have[8];
        public GearResult Gear;
    }

    /// <summary><c>KilnItemsInstancesStatus</c> (v4), filled by the stub with flags 0 and why.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct InstancesStatus
    {
        public uint Size, Flags;
        public ulong StampsIssued, Reads;
        public uint TableSize, Resets, NextEntityId, Mismatches, HolderRebuilds, Reserved;
        public fixed byte Detail[MessageMax];
    }

    /// <summary>The whole v8 table: v1, then v2 to v7 (stubs that answer unavailable; v3 is null, which Kiln.Items reads as
    /// no v3, so moves, names, transfers and <c>items.result_peek</c> stay off as before), then the gear functions. Struct pointers are <c>void*</c> and
    /// callbacks <c>nint</c> where the kit does not model them (the same calls).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FullTable
    {
        public Table V1;
        // v2: water
        public delegate* unmanaged[Cdecl]<ulong, void*, nint, void*, ulong*, int> Fuel;
        public delegate* unmanaged[Cdecl]<uint, int*, int*, int> FuelRead;
        public delegate* unmanaged[Cdecl]<ulong, void*, nint, void*, ulong*, int> FuelKeep;
        public delegate* unmanaged[Cdecl]<ulong, int> FuelKeepEnd;
        // v3: moves, names, transfers, status2, the result peek
        public delegate* unmanaged[Cdecl]<ulong, void*, nint, void*, ulong*, int> Move;
        public delegate* unmanaged[Cdecl]<uint, byte*, uint, uint*, int> ContainerName;
        public delegate* unmanaged[Cdecl]<ulong, void*, ulong*, int> TransferRuleAdd;
        public delegate* unmanaged[Cdecl]<ulong, void*, void*, ulong*, int> TransferListen;
        public delegate* unmanaged[Cdecl]<ulong, nint, void*, ulong*, int> TransferReportAdd;
        public delegate* unmanaged[Cdecl]<ulong, int> TransferEnd;
        public delegate* unmanaged[Cdecl]<void*, int> GetStatus2;
        public nint PeekResult;
        // v4: item instances
        public delegate* unmanaged[Cdecl]<void*, uint, uint, uint, int> ReadInstances;
        public delegate* unmanaged[Cdecl]<uint, void*, uint, uint, uint*, byte*, int> ReadHolder;
        public delegate* unmanaged[Cdecl]<InstancesStatus*, int> GetInstancesStatus;
        // v5: equip
        public delegate* unmanaged[Cdecl]<ulong, void*, nint, void*, ulong*, int> Equip;
        public delegate* unmanaged[Cdecl]<void*, int> GetEquipStatus;
        // v6: equipment sets
        public delegate* unmanaged[Cdecl]<ulong, uint, void*, int> SetCapture;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> SetRelease;
        public delegate* unmanaged[Cdecl]<void*, int> GetSetStatus;
        public delegate* unmanaged[Cdecl]<ulong, ulong, void*, uint, void*, int> SetPlanOf;
        public delegate* unmanaged[Cdecl]<ulong, void*, nint, void*, ulong*, int> EquipSet;
        public delegate* unmanaged[Cdecl]<ulong, int> SetCancel;
        // v7: socket rolls
        public delegate* unmanaged[Cdecl]<ulong, void*, int> SocketRoll;
        // v8: gear
        public delegate* unmanaged[Cdecl]<ulong, GearRequest*, delegate* unmanaged[Cdecl]<GearResult*, void*, void>, void*, ulong*, int> GearWrite;
        public delegate* unmanaged[Cdecl]<uint, uint, GearState*, int> GearRead;
        public delegate* unmanaged[Cdecl]<GearStatus*, int> GetGearStatus;
        // v8 (package P5): rarity_rolls, roll_status. Not modelled by the kit: null, so the rolls read as unavailable.
        public void* RarityRolls;
        public void* RollStatus;
        // v8 (package P3): gear_upgrade
        public delegate* unmanaged[Cdecl]<ulong, UpgradeRequest*, delegate* unmanaged[Cdecl]<UpgradeResult*, void*, void>, void*, ulong*, int> GearUpgrade;
        // v8 (package P7): gear_scale, gear_scale_read, scale_status (the table without the game's hooks)
        public delegate* unmanaged[Cdecl]<GearScale*, int> GearScaleSet;
        public delegate* unmanaged[Cdecl]<uint, uint, GearScale*, int> GearScaleRead;
        public delegate* unmanaged[Cdecl]<ScaleStatus*, int> ScaleStatusOf;
        // v9 (0.2.0-dev.30.3): container_rename, rename_status
        public delegate* unmanaged[Cdecl]<ulong, RenameRequest*, delegate* unmanaged[Cdecl]<RenameResult*, void*, void>, void*, ulong*, RenameResult*, int> ContainerRename;
        public delegate* unmanaged[Cdecl]<RenameStatus*, int> RenameStatusOf;
        public delegate* unmanaged[Cdecl]<ulong, GiveEquipRequest*, nint, void*, ulong*, int> GiveEquip;
    }

    // ---- v9: renaming a container (KilnItemsRenameRequest, -Result, -Status; KILN_ITEMS_NAME_*, KILN_ITEMS_RENAME_*) ----
    public const int NameCapacity = 256, NameMaxBytes = 64, NameMaxChars = 48;
    public const int RenameDone = 0, RenameGone = 1, RenameNotContainer = 2, RenameTooLong = 3, RenameBadText = 4, RenameNotServer = 5,
        RenameFull = 6, RenameUnavailable = 7, RenameDropped = 8;

    [StructLayout(LayoutKind.Sequential)]
    public struct RenameRequest
    {
        public uint Size, Entity, Len, Reserved;
        public fixed byte Text[NameCapacity];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RenameResult
    {
        public uint Size;
        public int Status;
        public ulong Ticket;
        public uint Entity, GameError, Steps;
        public byte Changed, Cleared;
        public ushort Reserved;
        public fixed byte Message[MessageMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RenameStatus
    {
        public uint Size;
        public byte Available, Feature, Server, Reserved0;
        public uint Pending, Done, Refused, Reserved1;
        public fixed byte Detail[MessageMax];
    }

    /// <summary>The game's ItemId: FNV-1a-32 over the item GUID's 16 bytes.</summary>
    public static uint IdOf(ReadOnlySpan<byte> guid)
    {
        uint h = 0x811c9dc5;
        foreach (var b in guid) h = (h ^ b) * 0x01000193;
        return h;
    }
}

/// <summary>The C# functions behind the fake <c>kiln.items</c> table: give, take, cancel, read, find_inventories, the item
/// catalog and status (v1), gear_write, gear_read and gear_status (v8), and stubs for v2 to v7 that answer unavailable.</summary>
internal static unsafe partial class ItemsTable
{
    private static ItemsAbi.Table* _table;

    public static nint Create()
    {
        if (_table != null) return (nint)_table;
        var full = (ItemsAbi.FullTable*)NativeMemory.AllocZeroed((nuint)sizeof(ItemsAbi.FullTable));  // process lifetime, never freed
        var t = &full->V1;
        t->Header = new ServiceHeader { Size = (uint)sizeof(ItemsAbi.FullTable), Version = ItemsAbi.Version };
        t->Give = &Give;
        t->Take = &Take;
        t->Cancel = &Cancel;
        t->CancelOwner = &CancelOwner;
        t->Read = &Read;
        t->FindInventories = &FindInventories;
        t->ItemCount = &ItemCount;
        t->ItemAt = &ItemAt;
        t->ItemInfoOf = &ItemInfoOf;
        t->FindItem = &FindItem;
        t->IdOfGuid = &IdOfGuid;
        t->GetStatus = &GetStatus;
        // v2 to v7: not modelled, every call answers unavailable (a status call too: Kiln.Items then reads them as off)
        full->Fuel = &Off5;
        full->FuelRead = &OffFuelRead;
        full->FuelKeep = &Off5;
        full->FuelKeepEnd = &OffHandle;
        // v3 (moves, names, transfers, the result peek) stays null: Kiln.Items reads a null move function as no v3, so its
        // move, name and transfer calls throw as they did on the v1 table. status2 alone is there (1.0, GitHub #416): its
        // KILN_ITEMS_HAS_REPLACE_STACK says the kit gives stack replacements (Items.StackReplacesAvailable)
        full->GetStatus2 = &Status2Of;
        full->ReadInstances = &OffReadInstances;
        full->ReadHolder = &OffReadHolder;
        full->GetInstancesStatus = &InstancesOff;
        full->Equip = &Off5;
        full->GetEquipStatus = &OffStatus;
        full->SetCapture = &OffCapture;
        full->SetRelease = &OffRelease;
        full->GetSetStatus = &OffStatus;
        full->SetPlanOf = &OffPlan;
        full->EquipSet = &Off5;
        full->SetCancel = &OffHandle;
        full->SocketRoll = &OffSocketRoll;
        // v8: gear
        full->GearWrite = &GearWrite;
        full->GearRead = &GearRead;
        full->GetGearStatus = &GearStatusOf;
        full->GearUpgrade = &GearUpgrade;  // package P3
        full->GearScaleSet = &GearScaleSet;  // package P7
        full->GearScaleRead = &GearScaleRead;
        full->ScaleStatusOf = &ScaleStatusOf;
        full->ContainerRename = &ContainerRename;  // v9
        full->RenameStatusOf = &RenameStatusOf;
        full->GiveEquip = &GiveEquip;
        _table = t;
        return (nint)t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status2Of(void* out_)
    {
        var s = (ItemsAbi.Status2*)out_;
        if (s == null || s->Size < (uint)sizeof(ItemsAbi.Status2)) return FakeTables.InvalidArgument;
        *s = default;
        s->Size = (uint)sizeof(ItemsAbi.Status2);
        if (Fake is not null) s->Reserved = ItemsAbi.HasReplaceStack;
        return FakeTables.Ok;
    }

    // ---- v2 to v7: unavailable ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Off5(ulong owner, void* request, nint done, void* user, ulong* ticket)
    {
        if (ticket != null) *ticket = 0;
        return FakeTables.Unavailable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffFuelRead(uint entity, int* units, int* max) => FakeTables.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffHandle(ulong handle) => FakeTables.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffStatus(void* out_) => FakeTables.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffReadInstances(void* items, uint count, uint itemSize, uint flags) => FakeTables.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffReadHolder(uint holder, void* out_, uint capacity, uint itemSize, uint* count, byte* initialized)
    {
        if (count != null) *count = 0;
        return FakeTables.Unavailable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int InstancesOff(ItemsAbi.InstancesStatus* out_)
    {
        try
        {
            if (out_ == null || out_->Size < (uint)sizeof(ItemsAbi.InstancesStatus)) return FakeTables.InvalidArgument;
            var size = out_->Size;
            *out_ = default;
            out_->Size = size;
            SpawnAbi.CopyText("item instances (stamps, locations, save-record fields) are not modelled by the test kit", out_->Detail, ItemsAbi.MessageMax);
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffCapture(ulong owner, uint player, void* out_) => FakeTables.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffRelease(ulong owner, ulong token) => FakeTables.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffPlan(ulong owner, ulong token, void* entries, uint count, void* out_) => FakeTables.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffSocketRoll(ulong owner, void* roll) => FakeTables.Unavailable;

    // ---- v8: gear ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GearWrite(ulong owner, ItemsAbi.GearRequest* request, delegate* unmanaged[Cdecl]<ItemsAbi.GearResult*, void*, void> done, void* user, ulong* ticket)
    {
        try
        {
            if (ticket != null) *ticket = 0;
            if (request == null || !ItemsFake.GearRequestValid(*request)) return FakeTables.InvalidArgument;
            if (Fake is not { } f) return FakeTables.Unavailable;
            return f.SubmitGear(owner, *request, (nint)done, (nint)user, ticket);
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GearRead(uint entity, uint stamp, ItemsAbi.GearState* out_)
    {
        try
        {
            if (out_ == null || entity == 0) return FakeTables.InvalidArgument;
            *out_ = default;
            if (Fake is not { } f || FakeTables.Off(ItemsFake.GearFeature) || f.Program != ItemsAbi.ProgramRunning) return FakeTables.Unavailable;
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            return f.ReadGear(entity, stamp, out_);
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GearUpgrade(ulong owner, ItemsAbi.UpgradeRequest* request, delegate* unmanaged[Cdecl]<ItemsAbi.UpgradeResult*, void*, void> done, void* user, ulong* ticket)
    {
        try
        {
            if (ticket != null) *ticket = 0;
            if (request == null || !ItemsFake.UpgradeRequestValid(*request)) return FakeTables.InvalidArgument;
            if (Fake is not { } f) return FakeTables.Unavailable;
            return f.SubmitUpgrade(owner, *request, (nint)done, (nint)user, ticket);
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GearStatusOf(ItemsAbi.GearStatus* out_)
    {
        try
        {
            if (out_ == null || out_->Size < (uint)sizeof(ItemsAbi.GearStatus)) return FakeTables.InvalidArgument;
            var size = out_->Size;
            var s = new ItemsAbi.GearStatus { Size = size };
            if (Fake is { } f) f.FillGear(ref s);
            else SpawnAbi.CopyText("no server runs in this process now (the test kit's harness is gone)", s.Detail, ItemsAbi.MessageMax);
            *out_ = s;
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    // ---- v8 (package P7): the scales ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GearScaleSet(ItemsAbi.GearScale* s)
    {
        try
        {
            if (s == null || !ItemsFake.ScaleRequestValid(*s)) return FakeTables.InvalidArgument;
            return Fake is { } f ? f.SetScale(*s) : FakeTables.Unavailable;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GearScaleRead(uint entity, uint stamp, ItemsAbi.GearScale* out_)
    {
        try
        {
            if (out_ == null || entity == 0) return FakeTables.InvalidArgument;
            *out_ = new ItemsAbi.GearScale { Size = (uint)sizeof(ItemsAbi.GearScale) };
            return Fake is { } f ? f.ReadScale(entity, stamp, out_) : FakeTables.Unavailable;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ScaleStatusOf(ItemsAbi.ScaleStatus* out_)
    {
        try
        {
            if (out_ == null || out_->Size < (uint)sizeof(ItemsAbi.ScaleStatus)) return FakeTables.InvalidArgument;
            var s = new ItemsAbi.ScaleStatus { Size = out_->Size, Capacity = ItemsAbi.ScaleCapacity };
            if (Fake is { } f) f.FillScale(ref s);
            *out_ = s;
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    // ---- v9: container renames ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ContainerRename(ulong owner, ItemsAbi.RenameRequest* request, delegate* unmanaged[Cdecl]<ItemsAbi.RenameResult*, void*, void> done,
        void* user, ulong* ticket, ItemsAbi.RenameResult* refusal)
    {
        try
        {
            if (ticket != null) *ticket = 0;
            if (Fake is not { } f)
            {
                if (refusal != null) *refusal = new ItemsAbi.RenameResult { Size = (uint)sizeof(ItemsAbi.RenameResult), Status = ItemsAbi.RenameUnavailable };
                return FakeTables.Unavailable;
            }
            return f.Rename(owner, request, (nint)done, (nint)user, ticket, refusal);
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RenameStatusOf(ItemsAbi.RenameStatus* out_)
    {
        try
        {
            if (out_ == null || out_->Size < (uint)sizeof(ItemsAbi.RenameStatus)) return FakeTables.InvalidArgument;
            // feature: what kiln.items decided when it resolved, fixed for the process (the kit models it); a test's switch
            // (HarnessCapabilities.Override) is the row's, and makes renames unavailable now
            var on = FakeTables.Off(ItemsFake.RenameFeature) ? (byte)0 : (byte)1;
            var s = new ItemsAbi.RenameStatus { Size = (uint)sizeof(ItemsAbi.RenameStatus), Feature = 1, Server = 1, Available = on };
            if (Fake is { } f) f.FillRename(ref s);
            *out_ = s;
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    private static ItemsFake? Fake => FakeTables.Active(ItemsAbi.Service)?.ItemsFake;

    // ---- kiln.items.inventory_kinds v1 (0.2.0-dev.31, GitHub issue #138): find_inventories' matches with their kinds ----

    private static InventoryKindsNative.Table* _kinds;

    /// <summary>The fake kiln.items.inventory_kinds table (process lifetime): find with kiln.items' guards and the bounded
    /// buffer of kiln_items_inventory_kinds.h; the kinds are the fake's (FakeInventory.Kind).</summary>
    public static nint CreateKinds()
    {
        if (_kinds != null) return (nint)_kinds;
        var t = (InventoryKindsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(InventoryKindsNative.Table));
        t->Header = new ServiceHeader { Size = (uint)sizeof(InventoryKindsNative.Table), Version = InventoryKindsNative.Version };
        t->Find = &FindKinds;
        return (nint)(_kinds = t);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FindKinds(uint flags, InventoryKindsNative.Row* out_, uint capacity, uint* count)
    {
        try
        {
            if (count != null) *count = 0;
            if ((out_ == null && capacity > 0) || (flags & ~(0xFu | StorageNative.FindPlayerStorage)) != 0) return FakeTables.InvalidArgument;
            if (Fake is not { } f || FakeTables.Off(ItemsFake.ReadFeature)) return FakeTables.Unavailable;
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            var found = f.Find(flags);
            if (count != null) *count = (uint)found.Count;
            for (var i = 0; i < found.Count && i < capacity; i++)
                out_[i] = new InventoryKindsNative.Row { Entity = found[i], Kind = (uint)f.KindOf(found[i]) };
            return found.Count > capacity ? FakeTables.BufferTooSmall : FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Give(ulong owner, ItemsAbi.Request* request, delegate* unmanaged[Cdecl]<ItemsAbi.Result*, void*, void> done, void* user, ulong* ticket) =>
        Submit(false, owner, request, done, user, ticket);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Take(ulong owner, ItemsAbi.Request* request, delegate* unmanaged[Cdecl]<ItemsAbi.Result*, void*, void> done, void* user, ulong* ticket) =>
        Submit(true, owner, request, done, user, ticket);

    private static int Submit(bool take, ulong owner, ItemsAbi.Request* request, delegate* unmanaged[Cdecl]<ItemsAbi.Result*, void*, void> done, void* user,
        ulong* ticket)
    {
        try
        {
            if (ticket != null) *ticket = 0;
            if (request == null || request->Size < (uint)sizeof(ItemsAbi.Request)) return FakeTables.InvalidArgument;
            if (Fake is not { } f) return FakeTables.Unavailable;
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            uint oldItem = 0, oldCount = 0;
            if (!take && (request->Flags & ItemsAbi.ReplaceStack) != 0)
            {
                // items.cpp submit: always the whole KilnItemsStackReplaceRequest, its reserved words 0
                var rq = (ItemsAbi.StackReplaceRequest*)request;
                if (request->Size < (uint)sizeof(ItemsAbi.StackReplaceRequest) || rq->R0 != 0 || rq->R1 != 0 || rq->R2 != 0 || rq->R3 != 0)
                    return FakeTables.InvalidArgument;
                (oldItem, oldCount) = (rq->OldItem, rq->OldCount);
            }
            return f.Submit(take, owner, *request, (nint)done, (nint)user, ticket, oldItem, oldCount);
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cancel(ulong ticket)
    {
        try
        {
            return Fake?.Cancel(ticket) == true ? FakeTables.Ok : FakeTables.NotFound;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CancelOwner(ulong owner)
    {
        try
        {
            Fake?.CancelOwner(owner);
        }
        catch
        {
            // never across into native code
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(uint entity, ItemsAbi.Inventory* info, ItemsAbi.Slot* slots, uint capacity, uint* count)
    {
        try
        {
            // entity 0 is the native read's InvalidArgument (items.cpp t_read), not NotFound (kiln#253: a parked storage row's none holder)
            if (entity == 0 || info == null || info->Size < (uint)sizeof(ItemsAbi.Inventory) || count == null || (slots == null && capacity > 0))
                return FakeTables.InvalidArgument;
            *count = 0;
            if (Fake is not { } f || FakeTables.Off(ItemsFake.ReadFeature)) return FakeTables.Unavailable;
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            return f.Read(entity, info, slots, capacity, count);
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FindInventories(uint flags, uint* out_, uint capacity, uint* count)
    {
        try
        {
            // KILN_ITEMS_FIND_PLAYER_STORAGE (0x10, kiln_items_storage.h) is the one bit past kiln.items' own
            if (count == null || (out_ == null && capacity > 0) || (flags & ~(0xFu | StorageNative.FindPlayerStorage)) != 0) return FakeTables.InvalidArgument;
            *count = 0;
            if (Fake is not { } f || FakeTables.Off(ItemsFake.ReadFeature)) return FakeTables.Unavailable;
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            var found = f.Find(flags);
            *count = (uint)found.Count;
            for (var i = 0; i < found.Count && i < capacity; i++) out_[i] = found[i];
            return found.Count > capacity ? FakeTables.BufferTooSmall : FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ItemCount()
    {
        try
        {
            // a client that joined another's world has no item list of a world (since 1.0, as in the game)
            return FakeTables.Active(ItemsAbi.Service) is { Options.Side: HarnessSide.JoinedClient } ? 0 : (uint)(Fake?.Catalog.Length ?? 0);
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ItemAt(uint index, ItemsAbi.ItemInfo* out_)
    {
        try
        {
            if (out_ == null || out_->Size < (uint)sizeof(ItemsAbi.ItemInfo)) return FakeTables.InvalidArgument;
            var all = Fake?.Catalog ?? [];
            if (index >= all.Length) return FakeTables.NotFound;
            ItemsFake.Fill(all[index], out_);
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ItemInfoOf(uint id, ItemsAbi.ItemInfo* out_)
    {
        try
        {
            if (out_ == null || out_->Size < (uint)sizeof(ItemsAbi.ItemInfo)) return FakeTables.InvalidArgument;
            if (Fake?.Item(id) is not { } item) return FakeTables.NotFound;
            ItemsFake.Fill(item, out_);
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FindItem(NativeStr name)
    {
        try
        {
            var all = Fake?.Catalog ?? [];
            var n = name.ToString();
            return (all.FirstOrDefault(i => i.Name == n) ?? all.FirstOrDefault(i => string.Equals(i.Name, n, StringComparison.OrdinalIgnoreCase)))?.Id ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint IdOfGuid(byte* guid) => guid == null ? 0 : ItemsAbi.IdOf(new ReadOnlySpan<byte>(guid, 16));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetStatus(ItemsAbi.Status* out_)
    {
        try
        {
            if (out_ == null || out_->Size < (uint)sizeof(ItemsAbi.Status)) return FakeTables.InvalidArgument;
            var s = new ItemsAbi.Status { Size = (uint)sizeof(ItemsAbi.Status) };
            if (Fake is { } f) f.Fill(ref s);
            else SpawnAbi.CopyText("no server runs in this process now (the test kit's harness is gone)", s.Detail, ItemsAbi.MessageMax);
            *out_ = s;
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }
}

/// <summary>An item the fake <c>kiln.items</c> registry has (the test added it: the kit does not know the game's).</summary>
internal sealed record FakeItem(uint Id, Guid Guid, string Name, int MaxStack, ItemCategory Category, ItemRarity Rarity, bool Gear, int LevelMin,
    int LevelMax, nint NameUtf8, int NameLength)
{
    /// <summary>The equipment type configured by HarnessItems.SetEquipmentSlotType; 0 means not equippable.</summary>
    public byte EquipmentSlotType { get; set; }

    /// <summary>The class configured by HarnessItems.SetItemClass (ItemClass's numbers).</summary>
    public byte Class { get; set; }

    /// <summary>Gear: how many of the type's five perk slots are filled (its last filled one + 1): the highest rarity + 1
    /// a gear write gives without FORCE_SLOT. Every slot unless the test says (HarnessItems.SetPerkSlots).</summary>
    public int PerkSlots { get; set; } = 5;

    /// <summary>Gear: the max durability a new item gets (0: no Durability).</summary>
    public int Durability { get; set; } = 100;
}

/// <summary>Item names as UTF-8 for <c>KilnItemInfo.name</c>, which the header promises stay valid for the process: each
/// distinct name is allocated once per process and never freed (a test run keeps a few dozen bytes per name it used).</summary>
internal static unsafe class ItemNames
{
    private static readonly object Lock = new();
    private static readonly Dictionary<string, (nint Ptr, int Length)> Interned = new(StringComparer.Ordinal);

    public static (nint Ptr, int Length) Of(string name)
    {
        lock (Lock)
        {
            if (Interned.TryGetValue(name, out var have)) return have;
            var bytes = Encoding.UTF8.GetBytes(name);
            var p = (byte*)NativeMemory.Alloc((nuint)Math.Max(bytes.Length, 1));  // process lifetime, never freed
            bytes.CopyTo(new Span<byte>(p, bytes.Length));
            return Interned[name] = ((nint)p, bytes.Length);
        }
    }

    /// <summary>The bytes kept now (the names and their lengths).</summary>
    public static long Bytes
    {
        get
        {
            lock (Lock) return Interned.Values.Sum(v => (long)Math.Max(v.Length, 1));
        }
    }
}

/// <summary>One harness's kiln.items: the item registry the test made, an inventory per fake player and per container,
/// and the give and take requests mods made, run at the start of the next step.</summary>
internal sealed unsafe partial class ItemsFake
{
    // The sigdb features of the v1 table the kit models, and those of the later tables it does not.
    public const string TransactionFeature = "items.transaction", ReadFeature = "items.read", ProgramFeature = "items.program";

    public static readonly string[] Features = [TransactionFeature, ReadFeature, ProgramFeature, GearFeature, PowerFeature, ArmorFeature, RenameFeature, GiveEquipFeature,
        InstanceAmmoFeature, ContentsFeature];

    public static readonly string[] OfflineRows = ["items.fuel", "items.move", "items.names", "items.transfer", "items.moves", "items.instances",
        "items.equip", "items.equip_sets", "items.pide_options", "items.result_peek", "items.recipe"];

    internal sealed class Stack
    {
        public uint Item, Pide;
        public int Count;
        public ushort Level;
        public byte Rarity;
    }

    internal sealed class Inv
    {
        public required uint Owner;
        public required bool IsPlayer;
        public required List<uint> Links;  // the 8-slot inventories, each an entity; a container's first is itself
        public required Stack[] Slots;
        public FakePlayer? Player;
        // a player storage's holder (Fakes/ItemsStorage): found only with KILN_ITEMS_FIND_PLAYER_STORAGE, its filter on gives
        public bool Storage;
        // kiln.items.inventory_kinds: what the test says a container is (null: Unknown, as an ordinary chest)
        public InventoryOwnerKind? Kind;
        public Func<uint, bool>? Accepts;

        public ulong SlotId(int i) => Links[i / 8] | ((ulong)(uint)(i % 8) << 32);

        public int IndexOf(ulong slot)
        {
            var link = Links.IndexOf((uint)(slot & 0xFFFFFFFF));
            var index = (int)((slot >> 32) & 0xFF);
            return link < 0 || index >= 8 ? -1 : link * 8 + index;
        }
    }

    private sealed class Job
    {
        public required bool Take;
        public required ulong Ticket, Owner, Step;
        public required ItemsAbi.Request Request;
        public required nint User;
        public required nint Done;  // 0 once canceled: the transaction still runs, nobody is told
        public required string? Mod;
        public uint OldItem, OldCount;  // a stack replacement (ItemsAbi.ReplaceStack): the stack the slot must hold
    }

    private static long _tickets;  // per process: tickets never repeat

    private readonly KilnHarness _harness;
    private readonly object _lock = new();
    private readonly List<FakeItem> _items = [];
    private FakeItem[] _catalog = [];
    private readonly Dictionary<uint, Inv> _inventories = [];
    private readonly List<Job> _pending = [];
    private readonly List<FakeItemsCall> _calls = [];
    private ulong _committed, _rolledBack, _updates;

    public ItemsFake(KilnHarness harness)
    {
        _harness = harness;
        ResetCatalogCache();
        ItemUpgrades.Roller = null;  // the server's random numbers until the test names rolls (HarnessItems.SetUpgradeRolls)
    }

    /// <summary>The 8-slot inventories a fake player's inventory gets when it is first used.</summary>
    public int PlayerInventories { get; set; } = 5;

    // Kiln.Items keeps the catalog it read for the process while the item count stays the same (and an empty registry
    // keeps the last one): the next harness's registry is another, so the cache is dropped (reflection: the cache is
    // private to Kiln.Items; a Kiln.Items without these fields has nothing to drop).
    private static void ResetCatalogCache()
    {
        try
        {
            var catalog = typeof(Items).Assembly.GetType("Kiln.ItemCatalog");
            if (catalog is null) return;
            foreach (var field in catalog.GetFields(BindingFlags.Static | BindingFlags.NonPublic))
            {
                if (field.Name == "_loadedCount") field.SetValue(null, 0u);
                else if (field.Name == "_all") field.SetValue(null, Array.Empty<ItemInfo>());
                else if (field.Name.StartsWith("_by", StringComparison.Ordinal) && field.GetValue(null) is System.Collections.IDictionary d) d.Clear();
            }
        }
        catch (Exception e) when (e is ArgumentException or FieldAccessException or TargetException or NotSupportedException)
        {
            // a cache of another shape: nothing to drop
        }
    }

    public void Ended()
    {
        ResetCatalogCache();
        lock (_lock)
        {
            _items.Clear();  // the names stay: KilnItemInfo.name is valid for the process (ItemNames)
            _catalog = [];
            _gear.Clear();
            _gearPending.Clear();
            _scales.Clear();
            _names.Clear();
            _renamePending.Clear();
            _giveEquipPending.Clear();
            _equipment.Clear();
            _ammoCells.Clear();
        }
    }

    // ---- the catalog ----

    public FakeItem[] Catalog
    {
        get
        {
            lock (_lock) return _catalog;
        }
    }

    public FakeItem? Item(uint id)
    {
        lock (_lock) return _items.FirstOrDefault(i => i.Id == id);
    }

    public FakeItem AddItem(string name, int maxStack, ItemCategory category, ItemRarity rarity, bool gear, int levelMin, int levelMax, Guid guid)
    {
        if (guid == Guid.Empty)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("kiln-testkit-item:" + name));
            hash[7] = (byte)((hash[7] & 0x0F) | 0x80);
            hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
            guid = new Guid(hash.AsSpan(0, 16));
        }
        var id = ItemsAbi.IdOf(guid.ToByteArray());
        lock (_lock)
        {
            foreach (var i in _items)
            {
                if (i.Id == id) throw new ArgumentException($"the game has item {id:x8} already ({i.Name})", nameof(guid));
                if (i.Name == name) throw new ArgumentException($"the game has an item {name} already", nameof(name));
            }
            var (utf8, length) = ItemNames.Of(name);
            var item = new FakeItem(id, guid, name, gear ? 1 : maxStack, category, rarity, gear, levelMin, levelMax, utf8, length);
            _items.Add(item);
            _catalog = [.. _items.OrderBy(i => i.Name, StringComparer.Ordinal)];
            return item;
        }
    }

    public static void Fill(FakeItem i, ItemsAbi.ItemInfo* out_)
    {
        var size = out_->Size;
        *out_ = default;
        out_->Size = size;
        out_->Id = i.Id;
        i.Guid.TryWriteBytes(new Span<byte>(out_->Guid, 16));
        out_->MaxStack = (ushort)i.MaxStack;
        out_->Category = (byte)i.Category;
        out_->Rarity = (byte)i.Rarity;
        out_->ItemFlags = i.Gear ? ItemsAbi.ItemFlagHasPide : 0;
        out_->LevelMin = (uint)i.LevelMin;
        out_->LevelMax = (uint)i.LevelMax;
        out_->Gear = i.Gear ? (byte)1 : (byte)0;
        out_->EquipSlot = i.EquipmentSlotType;  // ItemInfo.EquipSlot (the game's EquipmentSlotType), as SetEquipmentSlotType set it
        out_->Class = i.Class;
        out_->Name = new NativeStr { Ptr = (byte*)i.NameUtf8, Len = (nuint)i.NameLength };
    }

    // ---- inventories (tick thread) ----

    private EntitiesFake World => _harness.EntitiesFake ?? throw new InvalidOperationException("the harness has no world yet");

    private const int InventorySize = 96;  // keen::ecs::Inventory on both exact builds (sigdb/types)

    public Inv AddContainer(uint entity, int inventories)
    {
        if (!World.Exists(entity)) throw new ArgumentException($"entity {entity} is not in the fake world (make it with kiln.Entities.Create)", nameof(entity));
        lock (_lock)
        {
            if (_inventories.ContainsKey(entity)) throw new ArgumentException($"entity {entity} has an inventory already", nameof(entity));
            var links = new List<uint> { entity };
            for (var i = 1; i < inventories; i++) links.Add(World.Create(null));  // each further 8-slot inventory is an entity of its own
            var inv = new Inv { Owner = entity, IsPlayer = false, Links = links, Slots = NewSlots(inventories) };
            _inventories[entity] = inv;
            _held?.Add(entity, []);  // a container made while somebody listens: what comes in from now on is a change
            // the game's container carries keen::ecs::Inventory (sigdb types: 96 bytes, slots: StaticArray<ItemStack, 8>),
            // which World.Has, World.Find and the task-thread queries see; its bytes stay zero here (the contents are the
            // items fake's: Items.Read)
            World.Set(entity, "Inventory", new byte[TypesFake.Find(WorldAbi.Hash("Inventory"))?.Size ?? InventorySize], false);
            return inv;
        }
    }

    private static Stack[] NewSlots(int inventories)
    {
        var slots = new Stack[inventories * 8];
        for (var i = 0; i < slots.Length; i++) slots[i] = new Stack();
        return slots;
    }

    /// <summary>The inventory of an entity: a container's, or an in-game fake player's (made at its first use); null
    /// when the entity has none.</summary>
    public Inv? Of(uint entity)
    {
        lock (_lock)
        {
            if (_inventories.TryGetValue(entity, out var inv))
            {
                if (inv.Player is null) return World.Exists(entity) ? inv : null;
                if (inv.Player.InGame && inv.Player.Entity.Value == entity) return inv;
                _inventories.Remove(entity);  // the player who held the slot left: the next one starts with their own
            }
        }
        return PlayerAt(entity) is { } player ? OfPlayer(player) : null;
    }

    private FakePlayer? PlayerAt(uint entity) =>
        _harness.PlayersFake?.Present.FirstOrDefault(p => p.InGame && p.Entity.Value == entity);

    public Inv OfPlayer(FakePlayer player)
    {
        lock (_lock)
        {
            var e = player.Entity.Value;
            if (_inventories.TryGetValue(e, out var inv) && ReferenceEquals(inv.Player, player)) return inv;
            var links = new List<uint>();
            for (var i = 0; i < PlayerInventories; i++) links.Add(World.Create(null));
            inv = new Inv { Owner = e, IsPlayer = true, Links = links, Slots = NewSlots(PlayerInventories), Player = player };
            _inventories[e] = inv;
            return inv;
        }
    }

    /// <summary>The kind kiln.items.inventory_kinds answers for an owner Find found: a holder, a player, else the test's.</summary>
    public InventoryOwnerKind KindOf(uint entity)
    {
        var inv = Of(entity);
        lock (_lock)
            return inv is null ? InventoryOwnerKind.Unknown
                : inv.Storage ? InventoryOwnerKind.PlayerStorage
                : inv.IsPlayer ? InventoryOwnerKind.Player
                : inv.Kind ?? InventoryOwnerKind.Unknown;
    }

    public List<uint> Find(uint flags)
    {
        var found = new List<uint>();
        foreach (var p in _harness.PlayersFake?.Present ?? [])
            if (p.InGame && ((flags & ItemsAbi.FindPlayers) != 0 || (flags & 7u) == 0)) OfPlayer(p);
        lock (_lock)
        {
            foreach (var (e, inv) in _inventories.OrderBy(kv => kv.Key))
            {
                if (Of(e) is null) continue;
                var kind = inv.Storage ? StorageNative.FindPlayerStorage : inv.IsPlayer ? ItemsAbi.FindPlayers : ItemsAbi.FindContainers;
                var kinds = flags & (7u | StorageNative.FindPlayerStorage);
                if (kinds == 0 ? inv.Storage : (kinds & kind) == 0) continue;  // no kind bit: every kind but player storage
                if ((flags & ItemsAbi.FindNonEmpty) != 0 && inv.Slots.All(s => s.Count == 0)) continue;
                found.Add(e);
            }
        }
        return found;
    }

    public int Read(uint entity, ItemsAbi.Inventory* info, ItemsAbi.Slot* slots, uint capacity, uint* count)
    {
        if (Of(entity) is not { } inv) return FakeTables.NotFound;
        lock (_lock)
        {
            var size = info->Size;
            *info = default;
            info->Size = size;
            info->Entity = entity;
            info->Initialized = 1;
            info->SetupFlags = inv.IsPlayer ? ItemsAbi.SetupIsPlayer : (byte)0;
            info->GenericSlots = (byte)Math.Min(inv.Slots.Length, 255);
            info->AvailableSlots = (byte)Math.Min(inv.Slots.Length, 255);
            info->InventoryCount = (uint)inv.Links.Count;
            info->SlotTotal = (uint)inv.Slots.Length;
            info->UsedSlots = (uint)inv.Slots.Count(s => s.Count > 0);
            for (var i = 0; i < inv.Links.Count && i < ItemsAbi.MaxInventories; i++)
            {
                info->Inventories[i] = inv.Links[i];
                info->Categories[i] = ItemsAbi.CategoryGeneric;
            }
            var n = Math.Min((uint)inv.Slots.Length, capacity);
            for (var i = 0; i < n; i++)
            {
                var s = inv.Slots[i];
                var item = s.Count > 0 ? Item(s.Item) : null;
                slots[i] = new ItemsAbi.Slot
                {
                    Id = inv.SlotId(i),
                    Item = s.Count > 0 ? s.Item : 0,
                    Count = (uint)s.Count,
                    Pide = s.Pide,
                    Level = s.Level,
                    Rarity = s.Count == 0 ? (byte)0xFF : s.Pide != 0 ? s.Rarity : (byte)(item?.Rarity ?? 0),
                    Flags = s.Pide != 0 ? ItemsAbi.SlotGear : (byte)0,
                    Link = (byte)(i / 8),
                    Category = ItemsAbi.CategoryGeneric,
                    Reserved = s.Pide != 0 ? StampOf(s.Pide) : 0,  // gear: its stamp (kiln.items v4's, here the kit's)
                };
            }
            *count = n;
            return inv.Slots.Length > capacity ? FakeTables.BufferTooSmall : FakeTables.Ok;
        }
    }

    // ---- requests ----

    public int Submit(bool take, ulong owner, ItemsAbi.Request request, nint done, nint user, ulong* ticket, uint oldItem = 0,
        uint oldCount = 0)
    {
        // items.cpp submit(), in its order
        if (request.Entity == 0 || request.Item == 0 || request.Count is 0 or > 100000) return FakeTables.InvalidArgument;
        var allowed = take ? ItemsAbi.ExactSlot | ItemsAbi.DryRun
            : ItemsAbi.Level | ItemsAbi.Rarity | ItemsAbi.AllOrNothing | ItemsAbi.Notify | ItemsAbi.NoMerge | ItemsAbi.DryRun | ItemsAbi.Recipe |
              ItemsAbi.Unlock | ItemsAbi.GemSlot | ItemsAbi.GemSlotAny | ItemsAbi.Replace | ItemsAbi.Dye | ItemsAbi.Durability |
              ItemsAbi.ReplaceStack;
        const uint gearOptions = ItemsAbi.Unlock | ItemsAbi.GemSlot | ItemsAbi.GemSlotAny | ItemsAbi.Dye | ItemsAbi.Durability;
        if ((request.Flags & ~allowed) != 0) return FakeTables.InvalidArgument;
        if ((request.Flags & gearOptions) != 0 && (request.Flags & ItemsAbi.Recipe) != 0) return FakeTables.InvalidArgument;
        if ((request.Flags & ItemsAbi.GemSlotAny) != 0 && (request.Flags & ItemsAbi.GemSlot) == 0) return FakeTables.InvalidArgument;
        if ((request.Flags & ItemsAbi.Unlock) != 0 ? request.Unlock is not (>= 1 and <= 5 or 255) : request.Unlock != 0) return FakeTables.InvalidArgument;
        if ((request.Flags & ItemsAbi.Replace) != 0 &&
            (request.Count != 1 || request.Slot == 0 || request.Pide == 0 || (request.Flags & (ItemsAbi.Recipe | ItemsAbi.NoMerge)) != 0))
            return FakeTables.InvalidArgument;
        // a stack replacement (GitHub #416): a slot and the stack in it, no item entity, not with RECIPE or REPLACE
        if ((request.Flags & ItemsAbi.ReplaceStack) != 0 &&
            (request.Slot == 0 || request.Pide != 0 || oldItem == 0 || oldCount is 0 or > 100000 ||
             (request.Flags & (ItemsAbi.Recipe | ItemsAbi.Replace)) != 0))
            return FakeTables.InvalidArgument;
        // upgrades, gem slots (items.pide_options / gems.sockets) and the re-creation of gear are not modelled by the kit
        if ((request.Flags & (gearOptions | ItemsAbi.Replace)) != 0) return FakeTables.Unavailable;
        if ((request.Flags & ItemsAbi.Recipe) != 0 && ((request.Flags & (ItemsAbi.Level | ItemsAbi.Rarity)) != 0 || request.Slot != 0)) return FakeTables.InvalidArgument;
        if ((request.Flags & ItemsAbi.Rarity) != 0 && request.Rarity > 4) return FakeTables.InvalidArgument;
        if ((request.Flags & ItemsAbi.Level) != 0 && request.Level is 0 or > 255) return FakeTables.InvalidArgument;
        if (request.Slot != 0 && ((request.Slot >> 40) != 0 || ((request.Slot >> 32) & 0xFF) > 7 || (uint)request.Slot == 0)) return FakeTables.InvalidArgument;
        if ((request.Flags & ItemsAbi.ExactSlot) != 0 && request.Slot == 0) return FakeTables.InvalidArgument;
        if (FakeTables.Off(TransactionFeature) || Program is ItemsAbi.ProgramNone or ItemsAbi.ProgramBroken) return FakeTables.Unavailable;
        var job = new Job
        {
            Take = take, Ticket = (ulong)Interlocked.Increment(ref _tickets), Owner = owner, Step = _harness.CurrentStep, Request = request,
            Done = done, User = user, Mod = HostAccess.Current?.Info.Id, OldItem = oldItem, OldCount = oldCount,
        };
        lock (_lock)
        {
            if (_pending.Count >= MaxPending) return FakeTables.Unavailable;
            _pending.Add(job);
        }
        if (ticket != null) *ticket = job.Ticket;
        return FakeTables.Ok;
    }

    // A cancel drops the callback, not the transaction (items.cpp t_cancel and t_cancel_owner erase g_callbacks only):
    // the request still runs at the next step, and nobody is told.
    public bool Cancel(ulong ticket)
    {
        lock (_lock)
        {
            var job = _pending.FirstOrDefault(j => j.Ticket == ticket && j.Done != 0);
            if (job is null) return CancelGear(ticket) || CancelUpgrade(ticket) || CancelRename(ticket) || CancelGiveEquip(ticket);
            job.Done = 0;
            return true;
        }
    }

    public void CancelOwner(ulong owner)
    {
        lock (_lock)
            foreach (var job in _pending.Where(j => j.Owner == owner)) job.Done = 0;
        CancelGearOwner(owner);
        CancelUpgradeOwner(owner);
        CancelRenameOwner(owner);
        foreach (var q in _giveEquipPending.Where(q => q.Owner == owner)) q.Done = 0;
    }

    private const int MaxPending = 1024;  // items.cpp kMaxPending

    /// <summary>KILN_ITEMS_PROGRAM_*: pending until the server world stepped, then running; none when switched off.</summary>
    public int Program =>
        FakeTables.Off(ProgramFeature) ? ItemsAbi.ProgramNone
        : _harness.State is HarnessState.Created ? ItemsAbi.ProgramPending
        : ItemsAbi.ProgramRunning;

    public IReadOnlyList<FakeItemsCall> Calls
    {
        get
        {
            lock (_lock) return [.. _calls];
        }
    }

    public void Fill(ref ItemsAbi.Status s)
    {
        lock (_lock)
        {
            s.Transactions = FakeTables.Off(TransactionFeature) ? (byte)0 : (byte)1;
            s.Read = FakeTables.Off(ReadFeature) ? (byte)0 : (byte)1;
            s.Catalog = 1;
            s.Program = (byte)Program;
            s.Pending = (uint)_pending.Count;
            s.Items = (uint)_items.Count;
            s.Committed = _committed;
            s.RolledBack = _rolledBack;
            s.ProgramUpdates = _updates;
        }
    }

    /// <summary>The service's program at the start of a step: every request made before it runs as one transaction, in
    /// order, and its callback is called (the game's: in the next sim step's Pre).</summary>
    public void BeforeStep(ulong step)
    {
        List<Job> jobs;
        DeriveGear();
        lock (_lock)
        {
            _updates++;
            jobs = [.. _pending];
            _pending.Clear();
        }
        foreach (var job in jobs)
        {
            var r = new ItemsAbi.Result
            {
                Size = (uint)sizeof(ItemsAbi.Result), Ticket = job.Ticket, Entity = job.Request.Entity, Item = job.Request.Item,
                Requested = job.Request.Count, Flags = job.Request.Flags, Steps = (uint)Math.Max(0L, (long)step - (long)job.Step - 1),
            };
            var changes = new List<ItemsAbi.Change>();
            string message;
            if (FakeTables.Off(TransactionFeature) || Program != ItemsAbi.ProgramRunning)
            {
                r.Status = ItemsAbi.StatusUnavailable;
                message = "give/take were switched off since the request was accepted; nothing changed";
            }
            else if (!job.Take && (job.Request.Flags & ItemsAbi.Recipe) != 0)
            {
                r.Status = ItemsAbi.StatusUnavailable;
                message = "recipe results (items.recipe) are not modelled by the test kit";
            }
            else if (!job.Take && (job.Request.Flags & ItemsAbi.ReplaceStack) != 0)
                (r.Status, r.Done, r.GameError, message) = RunStackReplace(job.Request, job.OldItem, job.OldCount, changes);
            else (r.Status, r.Done, r.GameError, message) = job.Take ? RunTake(job.Request, changes) : RunGive(job.Request, changes);
            var dry = (job.Request.Flags & ItemsAbi.DryRun) != 0;
            lock (_lock)
            {
                if (r.Status is ItemsAbi.Done or ItemsAbi.Partial && !dry) _committed++;
                else _rolledBack++;
                if (!dry && r.Done > 0 && _inventories.TryGetValue(job.Request.Entity, out var touched)) Touched(touched, job.Owner, 0);
                _calls.Add(new FakeItemsCall(step, job.Mod, job.Take, new EntityId(job.Request.Entity), new ItemId(job.Request.Item),
                    (int)job.Request.Count, (int)r.Done, (ItemsStatus)r.Status, dry));
            }
            r.ChangeCount = (uint)Math.Min(changes.Count, ItemsAbi.MaxChanges);
            var c = (ItemsAbi.Change*)r.Changes;
            for (var i = 0; i < r.ChangeCount; i++) c[i] = changes[i];
            SpawnAbi.CopyText(message, r.Message, ItemsAbi.MessageMax);
            if (job.Done != 0) ((delegate* unmanaged[Cdecl]<ItemsAbi.Result*, void*, void>)job.Done)(&r, (void*)job.User);
        }
        RunGear(step);
        RunUpgrades(step);
        RunRenames(step);
        RunGiveEquips(step);
        DeliverContents(step);
    }

    private const uint ErrorNoItem = 0x15, ErrorNoSetup = 0x16;

    // freed: a stack replacement's slot (RunStackReplace), taken out in the same transaction: empty for the plan, emptied at
    // the commit before the new item goes in
    private (int Status, uint Done, uint GameError, string Message) RunGive(ItemsAbi.Request q, List<ItemsAbi.Change> changes, int freed = -1)
    {
        if (Of(q.Entity) is not { } inv) return (ItemsAbi.NoInventory, 0, ErrorNoSetup, $"entity {q.Entity} has no inventory");
        if (Item(q.Item) is not { } item) return (ItemsAbi.UnknownItem, 0, ErrorNoItem, $"item 0x{q.Item:x8} is not in the game's item registry");
        if (inv.Accepts is { } accepts && !accepts(item.Id))
            return ((int)StorageNative.ItemsFiltered, 0, 0, $"the player storage's filter does not take {item.Name}");
        var dry = (q.Flags & ItemsAbi.DryRun) != 0;
        var all = (q.Flags & ItemsAbi.AllOrNothing) != 0;
        var noMerge = (q.Flags & ItemsAbi.NoMerge) != 0;
        lock (_lock)
        {
            // plan on a copy: the slots change only when the transaction commits
            var plan = new List<(int Index, int Amount)>();
            var room = inv.Slots.Select(s => (s.Item, s.Count)).ToArray();
            if (freed >= 0) room[freed] = (0, 0);
            var left = (int)q.Count;
            var hint = q.Slot != 0 ? inv.IndexOf(q.Slot) : -1;
            if (q.Slot != 0 && hint < 0) return (ItemsAbi.SlotChanged, 0, 0, $"slot {q.Slot:x} is not one of entity {q.Entity}'s");
            void Fill(int i)
            {
                if (left == 0) return;
                var (have, n) = room[i];
                if (n > 0 && (have != item.Id || item.Gear)) return;
                if (n > 0 && noMerge) return;
                var put = Math.Min(left, item.MaxStack - n);
                if (put <= 0) return;
                room[i] = (item.Id, n + put);
                plan.Add((i, put));
                left -= put;
            }
            if (hint >= 0) Fill(hint);
            if (!item.Gear && !noMerge)
                for (var i = 0; i < room.Length && left > 0; i++)
                    if (room[i].Count > 0 && room[i].Item == item.Id) Fill(i);
            for (var i = 0; i < room.Length && left > 0; i++)
                if (room[i].Count == 0) Fill(i);
            var done = (int)q.Count - left;
            if (done == 0 || (all && left > 0))
                return (ItemsAbi.NoRoom, 0, 0, $"no room: {(done == 0 ? "nothing" : $"only {done} of {q.Count}")} fit in entity {q.Entity}'s inventory");
            if (freed >= 0 && !dry)
            {
                var old = inv.Slots[freed];
                old.Item = 0;
                old.Count = 0;
                old.Pide = 0;
                old.Level = 0;
                old.Rarity = 0;
            }
            var level = (ushort)(item.Gear ? Clamp((q.Flags & ItemsAbi.Level) != 0 ? (int)q.Level : item.LevelMin, item.LevelMin, item.LevelMax) : 0);
            var rarity = (q.Flags & ItemsAbi.Rarity) != 0 ? q.Rarity : (byte)item.Rarity;
            foreach (var (i, amount) in plan)
            {
                var pide = item.Gear && !dry ? World.Create(null) : 0u;  // gear: an item entity of its own, created at the commit
                if (pide != 0) NewGear(pide, item, level, rarity);
                changes.Add(new ItemsAbi.Change { Slot = inv.SlotId(i), Item = item.Id, Amount = (uint)amount, Pide = pide, Reserved = pide != 0 ? StampOf(pide) : 0 });
                if (dry) continue;
                var s = inv.Slots[i];
                s.Item = item.Id;
                s.Count += amount;
                if (item.Gear)
                {
                    s.Pide = pide;
                    s.Level = level;
                    s.Rarity = rarity;
                }
            }
            return left > 0
                ? (ItemsAbi.Partial, (uint)done, 0u, $"only {done} of {q.Count} fit in entity {q.Entity}'s inventory; the rest was never created")
                : (ItemsAbi.Done, (uint)done, 0u, "");
        }
    }

    // A give in place of a whole plain stack (items.cpp run_give with KILN_ITEMS_REPLACE_STACK): the slot must be one of the
    // owner's and hold exactly that stack now (gear: Refused), then the whole stack goes and the new item comes in one
    // transaction, in that slot first, then in empty slots, never on other stacks, all or nothing.
    private (int Status, uint Done, uint GameError, string Message) RunStackReplace(ItemsAbi.Request q, uint oldItem, uint oldCount,
        List<ItemsAbi.Change> changes)
    {
        if (Of(q.Entity) is not { } inv) return (ItemsAbi.NoInventory, 0, ErrorNoSetup, $"entity {q.Entity} has no inventory");
        if (Item(q.Item) is null) return (ItemsAbi.UnknownItem, 0, ErrorNoItem, $"item 0x{q.Item:x8} is not in the game's item registry");
        lock (_lock)
        {
            var at = inv.IndexOf(q.Slot);
            if (at < 0) return (ItemsAbi.SlotChanged, 0, 0, $"the slot (inventory {(uint)q.Slot}) is not one of entity {q.Entity}'s slots");
            var s = inv.Slots[at];
            if (s.Count == 0 || s.Item != oldItem || s.Count != oldCount)
                return (ItemsAbi.SlotChanged, 0, 0, $"the slot holds {s.Count} x 0x{s.Item:x8}, not {oldCount} x 0x{oldItem:x8}");
            if (s.Pide != 0)
                return (ItemsAbi.Refused, 0, 0, $"the slot holds gear (item entity {s.Pide}): KILN_ITEMS_REPLACE_LINKED replaces one piece of gear");
            q.Flags |= ItemsAbi.AllOrNothing | ItemsAbi.NoMerge;  // always both
            return RunGive(q, changes, at);
        }
    }

    private static int Clamp(int level, int min, int max) => max > 0 ? Math.Clamp(level, Math.Max(min, 1), max) : Math.Max(level, 0);

    private (int Status, uint Done, uint GameError, string Message) RunTake(ItemsAbi.Request q, List<ItemsAbi.Change> changes)
    {
        if (Of(q.Entity) is not { } inv) return (ItemsAbi.NoInventory, 0, ErrorNoSetup, $"entity {q.Entity} has no inventory");
        if (Item(q.Item) is null) return (ItemsAbi.UnknownItem, 0, ErrorNoItem, $"item 0x{q.Item:x8} is not in the game's item registry");
        var dry = (q.Flags & ItemsAbi.DryRun) != 0;
        lock (_lock)
        {
            var order = new List<int>();
            if ((q.Flags & ItemsAbi.ExactSlot) != 0)
            {
                var i = inv.IndexOf(q.Slot);
                if (i < 0 || inv.Slots[i].Count == 0 || inv.Slots[i].Item != q.Item || (q.Pide != 0 && inv.Slots[i].Pide != q.Pide))
                    return (ItemsAbi.SlotChanged, 0, 0, $"slot {q.Slot:x} no longer holds item 0x{q.Item:x8}");
                order.Add(i);
            }
            else
            {
                var hint = q.Slot != 0 ? inv.IndexOf(q.Slot) : -1;
                if (hint >= 0) order.Add(hint);
                for (var i = 0; i < inv.Slots.Length; i++)
                    if (i != hint) order.Add(i);
            }
            var there = order.Where(i => inv.Slots[i].Count > 0 && inv.Slots[i].Item == q.Item).Sum(i => inv.Slots[i].Count);
            if (there < q.Count) return (ItemsAbi.NotEnough, 0, 0, $"only {there} of {q.Count} are there; nothing was taken");
            var left = (int)q.Count;
            foreach (var i in order)
            {
                var s = inv.Slots[i];
                if (left == 0) break;
                if (s.Count == 0 || s.Item != q.Item) continue;
                var took = Math.Min(left, s.Count);
                changes.Add(new ItemsAbi.Change { Slot = inv.SlotId(i), Item = s.Item, Amount = (uint)took, Pide = s.Pide, Reserved = s.Pide != 0 ? StampOf(s.Pide) : 0 });
                left -= took;
                if (dry) continue;
                s.Count -= took;
                if (s.Count > 0) continue;
                if (s.Pide != 0) DestroyGear(s.Pide);  // gear taken out is destroyed by the game
                s.Item = 0;
                s.Pide = 0;
                s.Level = 0;
                s.Rarity = 0;
            }
            return (ItemsAbi.Done, q.Count, 0, "");
        }
    }

    // ---- the test's hand: as if the game had changed the inventory (no transaction, no event) ----

    public int Put(Inv inv, FakeItem item, int count)
    {
        lock (_lock)
        {
            var fit = 0;
            Quietly(inv, () => fit = PutNow(inv, item, count));
            return fit;
        }
    }

    private int PutNow(Inv inv, FakeItem item, int count)
    {
        lock (_lock)
        {
            var left = count;
            for (var pass = 0; pass < 2 && left > 0; pass++)
                for (var i = 0; i < inv.Slots.Length && left > 0; i++)
                {
                    var s = inv.Slots[i];
                    if (pass == 0 ? s.Count == 0 || s.Item != item.Id || item.Gear : s.Count != 0) continue;
                    var put = Math.Min(left, item.MaxStack - s.Count);
                    if (put <= 0) continue;
                    s.Item = item.Id;
                    s.Count += put;
                    if (item.Gear)
                    {
                        s.Pide = World.Create(null);
                        s.Level = (ushort)Math.Max(item.LevelMin, 0);
                        s.Rarity = (byte)item.Rarity;
                        NewGear(s.Pide, item, s.Level, s.Rarity);
                    }
                    left -= put;
                }
            return count - left;
        }
    }

    public void Clear(Inv inv)
    {
        lock (_lock) Quietly(inv, () => ClearNow(inv));
    }

    private void ClearNow(Inv inv)
    {
        lock (_lock)
            foreach (var s in inv.Slots)
            {
                if (s.Pide != 0) DestroyGear(s.Pide);
                s.Item = 0;
                s.Count = 0;
                s.Pide = 0;
                s.Level = 0;
                s.Rarity = 0;
            }
    }

    /// <summary>A player storage's holder goes (Fakes/ItemsStorage): its inventory and its further 8-slot inventories.</summary>
    public void RemoveInventory(uint entity)
    {
        lock (_lock)
        {
            if (!_inventories.Remove(entity, out var inv)) return;
            foreach (var s in inv.Slots)
                if (s.Pide != 0) DestroyGear(s.Pide);
        }
    }

    public object Lock => _lock;
}
