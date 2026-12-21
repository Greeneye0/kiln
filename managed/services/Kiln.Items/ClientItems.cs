// SPDX-License-Identifier: MIT
// ClientItems (since 0.2.0-dev.32.13, equips since 0.2.0-dev.32.33): a game client's own view of inventories, and the
// local player's item moves and equips sent the way the game's inventory and chest windows send them, so a mod on a
// joined player's client works on any server (one without Kiln too). Native: kiln.items.client
// (native/core/abi/services/kiln_items_client.h, in kiln-items.dll); guide: docs/kiln/services/items.md ("From a joined
// client"). Credit: GreeneyeDS's MIT mods Quick Deposit (enshrouded-quick-deposit) and Find (find-enshrouded) found the
// game's client request path.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The blittable mirror of kiln.items.client v3 (v1: move 40, status 184, move status 64, table 72; v2 adds
/// equip 24, equip status 48, status2 184, table v2 96 on x64; v3 adds the storage cell 16 and table v3 104). Kiln.Items.Tests' ClientItemsTests check every size.</summary>
internal static unsafe class ClientItemsNative
{
    public const string Service = "kiln.items.client";
    public const uint Version = 1;
    public const uint Version2 = 2;
    public const uint Version3 = 3;
    public const int MaxStorageCells = 4;  // KILN_ITEMS_CLIENT_MAX_STORAGE_CELLS
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5,
        Revoked = 6, InternalError = 7;
    public const int ErrBusy = 200, ErrStale = 201;  // KILN_ITEMS_CLIENT_ERR_BUSY, _STALE

    [StructLayout(LayoutKind.Sequential)]
    public struct Move
    {
        public uint Size, Amount;
        public ulong SourceSlot, TargetSlot;
        public uint Source, Target, Count, Flag;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte Reads, Moves, World, Hooked;
        public uint Queued, Command;
        public ulong Sent;
        public fixed byte Detail[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MoveStatus
    {
        public uint Size, State;
        public ulong AgeMs, Step;
        public Move Move;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Equip
    {
        public uint Size, Reserved;
        public ulong From;
        public uint Slot, Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EquipStatus
    {
        public uint Size, State;
        public ulong AgeMs, Step;
        public Equip Equip;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status2
    {
        public uint Size;
        public byte Equips, Reserved0, Reserved1, Reserved2;
        public uint EquipCommand, EquipQueued;
        public ulong EquipsSent;
        public fixed byte Detail[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3
    {
        public double X, Y, Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<uint, ItemsNative.Inventory*, ItemsNative.Slot*, uint, uint*, int> Read;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint, uint*, int> FindInventories;
        public delegate* unmanaged[Cdecl]<uint, byte*, uint, uint*, int> ContainerName;
        public delegate* unmanaged[Cdecl]<uint, Vec3*, int> Position;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Move*, uint*, int> Submit;
        public delegate* unmanaged[Cdecl]<ulong, uint, MoveStatus*, int> GetMoveStatus;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint*, int> CancelFn;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TableV2
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<Status2*, int> GetStatus2;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Equip*, uint*, int> SubmitEquip;
        public delegate* unmanaged[Cdecl]<ulong, uint, EquipStatus*, int> GetEquipStatus;
    }

    /// <summary>KilnItemsClientStorageCell (16 bytes): a storage cell the server says an equipment slot selects.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StorageCell
    {
        public ulong Slot;
        public uint Item;
        public byte EquipmentSlot, Reserved0, Reserved1, Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TableV3
    {
        public TableV2 V2;
        public delegate* unmanaged[Cdecl]<StorageCell*, uint, int> StorageCells;
    }

    internal static bool LayoutOk =>
        sizeof(Move) == 40 && sizeof(Status) == 184 && sizeof(MoveStatus) == 64 && sizeof(Table) == 72 &&
        sizeof(Equip) == 24 && sizeof(EquipStatus) == 48 && sizeof(Status2) == 184 && sizeof(TableV2) == 96 &&
        sizeof(StorageCell) == 16 && sizeof(TableV3) == 104;

    private static Table* _table;
    private static TableV2* _table2;
    private static TableV3* _table3;
    private static Table* _forTests;
    private static bool _testSeam;
    private static readonly object Lock = new();

    /// <summary>The v1 table, or null when kiln-items.dll does not serve it (an older one; the test kit has none). A
    /// dedicated server serves it too, answering unavailable. Looked up until found.</summary>
    public static Table* T
    {
        get
        {
            if (_testSeam) return _forTests;
            if (_table != null) return _table;
            if (!LayoutOk) return null;
            lock (Lock)
            {
                if (_table != null) return _table;
                var t = Services.Get<Table>(Service, Version);
                return _table = t != null && t->Header.Size >= (uint)sizeof(Table) && t->CancelFn != null ? t : null;
            }
        }
    }

    /// <summary>The v2 table (equips), or null when kiln-items.dll is older than v2 or absent.</summary>
    public static TableV2* T2
    {
        get
        {
            if (_testSeam)
                return _forTests != null && _forTests->Header.Size >= (uint)sizeof(TableV2) &&
                       _forTests->Header.Version >= Version2 && _forTests->CancelFn != null &&
                       ((TableV2*)_forTests)->SubmitEquip != null && ((TableV2*)_forTests)->GetStatus2 != null &&
                       ((TableV2*)_forTests)->GetEquipStatus != null
                    ? (TableV2*)_forTests
                    : null;
            if (_table2 != null) return _table2;
            if (!LayoutOk) return null;
            lock (Lock)
            {
                if (_table2 != null) return _table2;
                var t = Services.Get<TableV2>(Service, Version2);
                return _table2 = t != null && t->V1.Header.Size >= (uint)sizeof(TableV2) &&
                                 t->V1.Header.Version >= Version2 && t->V1.CancelFn != null &&
                                 t->GetStatus2 != null && t->SubmitEquip != null && t->GetEquipStatus != null
                    ? t
                    : null;
            }
        }
    }

    /// <summary>The v3 table (storage cells), or null when kiln-items.dll is older than v3 or absent (since
    /// 0.2.0-dev.32.37).</summary>
    public static TableV3* T3
    {
        get
        {
            if (_testSeam)
                return _forTests != null && _forTests->Header.Size >= (uint)sizeof(TableV3) && _forTests->Header.Version >= Version3 &&
                       ((TableV3*)_forTests)->StorageCells != null
                    ? (TableV3*)_forTests
                    : null;
            if (_table3 != null) return _table3;
            if (!LayoutOk) return null;
            lock (Lock)
            {
                if (_table3 != null) return _table3;
                var t = Services.Get<TableV3>(Service, Version3);
                return _table3 = t != null && t->V2.V1.Header.Size >= (uint)sizeof(TableV3) && t->V2.V1.Header.Version >= Version3 &&
                                 t->StorageCells != null
                    ? t
                    : null;
            }
        }
    }

    internal static void UseForTests(Table* table)
    {
        lock (Lock)
        {
            _forTests = table;
            _testSeam = true;
            _table = null;
            _table2 = null;
            _table3 = null;
        }
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _forTests = null;
            _testSeam = false;
            _table = null;
            _table2 = null;
            _table3 = null;
        }
    }
}

/// <summary>
/// Inventories as the game client itself has them, and the local player's item moves sent through the game's own request
/// path, for a mod that runs on a player's client: one that joined someone else's world, on any server (with or without
/// Kiln), or a hosting player's own client. Since 0.2.0-dev.32.13.
/// </summary>
/// <remarks>
/// <para><b>Reads.</b> <see cref="Read"/>, <see cref="FindInventories"/>, <see cref="ContainerName"/> and
/// <see cref="Position"/> read the client's own world: the chests, players and NPCs the server sent this client, with the
/// contents it sent, as fresh as its last update (typically within a second of a change). They are not the server's
/// inventories (<see cref="Items"/> reads those, on the server). Call them on the game's main thread: a client tick, a UI
/// callback. Off (<see cref="ReadCapability"/>) on a dedicated server or where kiln.items' reads did not resolve.</para>
/// <para><b>Moves.</b> <see cref="Move"/>, <see cref="QuickStack"/>, <see cref="MoveAll"/> and <see cref="Transfer"/> queue a request of the
/// local player that Kiln hands, one per frame at most, to the game client's UI dispatcher: the same command the game's
/// inventory and chest windows build when a player drags a stack, splits one, or quick stacks. The game sends it in
/// the player's input; the server checks and runs it as the player's own (ownership, range, locks, room) and changes
/// nothing it refuses. Nothing answers for one move: <see cref="ClientMoveState.Sent"/> means the game took the command, so
/// read the inventories again to see what happened. Moves are paced (one per <see cref="MoveGapMilliseconds"/> and per two
/// client steps), so a queue of 40 takes about four seconds. Off (<see cref="MoveCapability"/>) on a dedicated server, on a
/// game build whose request path sigdb or the build's reflection does not qualify, and after a fault.</para>
/// <para><b>Equips.</b> <see cref="Equip"/> queues one equipment change of the local player through the game client's UI
/// dispatcher (<c>ChangeEquipmentEvent</c> -> <c>ClientPlayerInput.changeEquipmentAction</c>), equipping gear, backpacks,
/// spells or arrows from the local player's inventory (selecting <see cref="EquipmentSlot.Spell"/> or
/// <see cref="EquipmentSlot.Arrow"/> in place when in the backpack/action bar). Off (<see cref="EquipCapability"/>)
/// independently of <see cref="MoveCapability"/> on a dedicated server, on a game build that does not qualify, or after
/// a fault.</para>
/// <para>Credit: GreeneyeDS's MIT mods Quick Deposit and Find found the game's client request path and its command; Kiln
/// reads every value of it per game build.</para>
/// </remarks>
public static unsafe class ClientItems
{
    /// <summary>The capability row of the reads (kiln.items.client reports it). Since 0.2.0-dev.32.13.</summary>
    public const string ReadCapability = "items.client_reads";

    /// <summary>The capability row of the moves (sigdb feature, checked against the build's reflection at the first move).
    /// Since 0.2.0-dev.32.13.</summary>
    public const string MoveCapability = "items.client_moves";

    /// <summary>The capability row of the equips (sigdb feature, checked against the build's reflection at the first equip).
    /// Since 0.2.0-dev.32.33.</summary>
    public const string EquipCapability = "items.client_equip";

    /// <summary>At least this many milliseconds (and two client steps) between two moves or equips handed to the game.
    /// Since 0.2.0-dev.32.13.</summary>
    public const int MoveGapMilliseconds = 100;

    /// <summary>A move or equip still queued after this many milliseconds ends <see cref="ClientMoveState.TimedOut"/>.
    /// Since 0.2.0-dev.32.13.</summary>
    public const int MoveQueueMilliseconds = 10000;

    /// <summary>Moves and equips queued at once, all mods together; one more is refused
    /// <see cref="ClientMoveRefusal.Busy"/>. Since 0.2.0-dev.32.13.</summary>
    public const int MaxQueuedMoves = 256;

    internal static readonly ServiceCapRows Rows = new(ClientItemsNative.Service, LowerWithoutService);

    static ClientItems() => Rows.Ensure();

    private static void LowerWithoutService()
    {
        var t = ClientItemsNative.T;
        if (t == null)
            ServiceCaps.LowerFeatures(ClientItemsNative.Service, ReadCapability, MoveCapability, EquipCapability);
        else if (ClientItemsNative.T2 == null)
            ServiceCaps.Lower(EquipCapability, CapabilityReason.ServiceOlder,
                $"kiln.items.client v{t->Header.Version} has no equips (update Kiln)");
    }

    /// <summary>The reads work here: a game client whose kiln.items reads resolved. Any thread. Since 0.2.0-dev.32.13.</summary>
    [AnyThread]
    public static bool ReadsAvailable => ClientItemsNative.T != null && Capabilities.Is(ReadCapability) && Status is { Reads: true };

    /// <summary>The moves work here: a game client whose build qualifies the request path, nothing faulted. Any thread.
    /// Since 0.2.0-dev.32.13.</summary>
    [AnyThread]
    public static bool MovesAvailable => ClientItemsNative.T != null && Capabilities.Is(MoveCapability) && Status is { Moves: true };

    /// <summary>The equips work here: a game client whose build qualifies the equip path, nothing faulted. Any thread.
    /// Since 0.2.0-dev.32.33.</summary>
    [AnyThread]
    public static bool EquipAvailable => ClientItemsNative.T2 != null && Capabilities.Is(EquipCapability) && Status is { Equips: true };

    /// <summary>What works and the moves' and equips' counts; null when kiln.items.client is not here. Any thread. Since
    /// 0.2.0-dev.32.13.</summary>
    [AnyThread]
    public static ClientItemsStatus? Status
    {
        get
        {
            var t = ClientItemsNative.T;
            if (t == null) return null;
            ClientItemsNative.Status s = default;
            s.Size = (uint)sizeof(ClientItemsNative.Status);
            if (t->GetStatus(&s) != ClientItemsNative.Ok) return null;
            var status = new ClientItemsStatus(s.Reads != 0, s.Moves != 0, s.World != 0, s.Hooked != 0, (int)s.Queued,
                (int)s.Command, s.Sent, ItemsNative.Text(s.Detail, 160));
            var t2 = ClientItemsNative.T2;
            if (t2 == null) return status;
            ClientItemsNative.Status2 s2 = default;
            s2.Size = (uint)sizeof(ClientItemsNative.Status2);
            if (t2->GetStatus2(&s2) != ClientItemsNative.Ok) return status;
            return status with
            {
                Equips = s2.Equips != 0,
                EquipCommand = (int)s2.EquipCommand,
                EquipQueued = (int)s2.EquipQueued,
                EquipsSent = s2.EquipsSent,
                EquipDetail = ItemsNative.Text(s2.Detail, 160),
            };
        }
    }

    // ------------------------------------------------------------------------------------------- reads -----------

    /// <summary>The inventory of <paramref name="entity"/> as the client's world has it, or null when the client has none
    /// for it (no such entity here, no inventory, or no client world: the main menu). Since 0.2.0-dev.32.13.</summary>
    /// <param name="entity">A chest, a player, an NPC the server sent this client.</param>
    /// <returns>A copy of its slots (at most 256). Slot ids are the ones <see cref="Move"/> takes; <see cref="InventorySlot.Ref"/>
    /// is always <see cref="ItemInstanceRef.None"/> (item instances are the server's).</returns>
    /// <exception cref="KilnUnavailableException"><see cref="ReadCapability"/> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, ClientOnly, RequiresCapability(ReadCapability)]
    public static InventoryContents? Read(EntityId entity)
    {
        var t = Require("ClientItems.Read");
        if (entity.IsNone) return null;
        const int cap = 32 * 8;
        var slots = stackalloc ItemsNative.Slot[cap];
        ItemsNative.Inventory info = default;
        info.Size = (uint)sizeof(ItemsNative.Inventory);
        uint n = 0;
        var rc = t->Read(entity.Value, &info, slots, cap, &n);
        if (rc == ClientItemsNative.NotFound || NoWorld(rc)) return null;
        if (rc != ClientItemsNative.Ok && rc != ClientItemsNative.BufferTooSmall) throw Failure("ClientItems.Read", rc);
        return Items.Contents(entity, info, slots, Math.Min(n, (uint)cap), null);
    }

    /// <summary>The entities of the client's world that hold an initialized inventory of these kinds (one pass over its
    /// entities); empty without a client world. Players' storages are not in a client's world:
    /// <see cref="InventoryKinds.PlayerStorage"/> is ignored. Since 0.2.0-dev.32.13.</summary>
    /// <param name="kinds">Which kinds of inventory owner to find (default: containers).</param>
    /// <exception cref="KilnUnavailableException"><see cref="ReadCapability"/> is off, or this build cannot scan the
    /// client's entities.</exception>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, ClientOnly, RequiresCapability(ReadCapability)]
    public static IReadOnlyList<EntityId> FindInventories(InventoryKinds kinds = InventoryKinds.Containers)
    {
        var t = Require("ClientItems.FindInventories");
        var flags = (uint)(kinds & ~InventoryKinds.PlayerStorage);
        if ((kinds & InventoryKinds.PlayerStorage) != 0 && (flags & (uint)InventoryKinds.All) == 0) return [];
        var cap = 4096u;
        while (true)
        {
            var buf = new uint[cap];
            uint n;
            int rc;
            fixed (uint* p = buf) rc = t->FindInventories(flags, p, cap, &n);
            if (rc == ClientItemsNative.BufferTooSmall && cap < (1u << 20)) { cap = Math.Max(cap * 2, n + 64); continue; }
            if (NoWorld(rc)) return [];
            if (rc != ClientItemsNative.Ok && rc != ClientItemsNative.BufferTooSmall) throw Failure("ClientItems.FindInventories", rc);
            var list = new List<EntityId>((int)Math.Min(n, cap));
            for (var i = 0; i < n && i < cap; i++) list.Add(new EntityId(buf[i]));
            return list;
        }
    }

    /// <summary>The name a player gave <paramref name="entity"/> with the Rename button, from the client world's copy of the
    /// game's name table; null when it has none, or when this client's world keeps no such table (not checked in a game
    /// yet: a joined client may have none). Since 0.2.0-dev.32.13.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="ReadCapability"/> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, ClientOnly, RequiresCapability(ReadCapability)]
    public static string? ContainerName(EntityId entity)
    {
        var t = Require("ClientItems.ContainerName");
        if (entity.IsNone) return null;
        var buf = stackalloc byte[512];
        uint len = 0;
        var rc = t->ContainerName(entity.Value, buf, 512, &len);
        switch (rc)
        {
            case ClientItemsNative.Ok:
            case ClientItemsNative.BufferTooSmall:
                return System.Text.Encoding.UTF8.GetString(buf, (int)Math.Min(len, 511));
            case ClientItemsNative.NotFound:
                return null;
            case ClientItemsNative.Unavailable when ReadsAvailable:  // no client world now, or no name table in it
                return null;
            default:
                throw Failure("ClientItems.ContainerName", rc);
        }
    }

    /// <summary>Where <paramref name="entity"/> is in the client's world (its transform), or null when the client has no
    /// such entity or no world. Since 0.2.0-dev.32.13.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="ReadCapability"/> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, ClientOnly, RequiresCapability(ReadCapability)]
    public static WorldPosition? Position(EntityId entity)
    {
        var t = Require("ClientItems.Position");
        if (entity.IsNone) return null;
        ClientItemsNative.Vec3 v = default;
        var rc = t->Position(entity.Value, &v);
        if (rc == ClientItemsNative.NotFound || NoWorld(rc)) return null;
        if (rc != ClientItemsNative.Ok) throw Failure("ClientItems.Position", rc);
        return new WorldPosition(v.X, v.Y, v.Z);
    }

    // ------------------------------------------------------------------------------------------- moves -----------

    /// <summary>Moves the stack in <paramref name="from"/> (or <paramref name="count"/> of it) to the slot
    /// <paramref name="to"/>, as a drag (or a split) in the game's windows does. The server merges, swaps or refuses as
    /// for the player's own drag. Since 0.2.0-dev.32.13.</summary>
    /// <param name="from">A slot of an inventory the local player may take from (its own, an open chest's), from
    /// <see cref="Read"/>.</param>
    /// <param name="to">The slot to put it in.</param>
    /// <param name="count">0 = the whole stack; 1 to 65535 = that many (a split).</param>
    /// <returns>Queued, or refused with the reason. Follow <see cref="ClientMove.State"/> until it is final, then read the
    /// inventories again. A late call (code of the mod after it unloaded: from a
    /// thread, a timer or an await) queues nothing: <see cref="ClientMoveRefusal.ModUnloaded"/> (since 1.0).</returns>
    /// <exception cref="ArgumentException"><paramref name="from"/> or <paramref name="to"/> is no slot.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is outside 0 to 65535.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="MoveCapability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called outside mod code.</exception>
    [AnyThread, ClientOnly, RequiresCapability(MoveCapability)]
    public static ClientMoveResult Move(SlotId from, SlotId to, int count = 0)
    {
        if (from.IsNone) throw new ArgumentException("ClientItems.Move: no source slot", nameof(from));
        if (to.IsNone) throw new ArgumentException("ClientItems.Move: no target slot", nameof(to));
        if (count is < 0 or > 0xFFFF) throw new ArgumentOutOfRangeException(nameof(count), count, "0 (the whole stack) or 1 to 65535");
        return Submit(new ClientTransfer
        {
            SourceSlot = from, TargetSlot = to,
            Amount = count == 0 ? ClientTransferAmount.All : ClientTransferAmount.CustomAmount, CustomAmount = count,
        }, "ClientItems.Move");
    }

    /// <summary>The game's quick stack from the local player into <paramref name="chest"/> (the R key held; Quick
    /// Deposit's deposit): the server moves the player's stacks of items the chest already holds, as much as fits. Since
    /// 0.2.0-dev.32.13.</summary>
    /// <param name="chest">A container the local player may put into (in reach, not locked to them).</param>
    /// <returns>Queued, or refused with the reason (<see cref="ClientMoveRefusal.Stale"/> without a local player). A late call (code of the mod after it unloaded: from a
    /// thread, a timer or an await) queues nothing: <see cref="ClientMoveRefusal.ModUnloaded"/> (since 1.0).</returns>
    /// <exception cref="ArgumentException"><paramref name="chest"/> is no entity.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="MoveCapability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called outside mod code.</exception>
    [AnyThread, ClientOnly, RequiresCapability(MoveCapability)]
    public static ClientMoveResult QuickStack(EntityId chest) => FromPlayer(chest, refill: true, "ClientItems.QuickStack");

    /// <summary>The game's move all from the local player into <paramref name="chest"/>: the server moves every stack of
    /// the player's storage that fits. Since 0.2.0-dev.32.13.</summary>
    /// <param name="chest">A container the local player may put into.</param>
    /// <returns>Queued, or refused with the reason (<see cref="ClientMoveRefusal.Stale"/> without a local player). A late call (code of the mod after it unloaded: from a
    /// thread, a timer or an await) queues nothing: <see cref="ClientMoveRefusal.ModUnloaded"/> (since 1.0).</returns>
    /// <exception cref="ArgumentException"><paramref name="chest"/> is no entity.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="MoveCapability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called outside mod code.</exception>
    [AnyThread, ClientOnly, RequiresCapability(MoveCapability)]
    public static ClientMoveResult MoveAll(EntityId chest) => FromPlayer(chest, refill: false, "ClientItems.MoveAll");

    /// <summary>Queues one transfer request of the local player with the game's own fields: the same
    /// <see cref="ClientTransfer"/> <see cref="Items.Transfers.ParseAction"/> reads on the server. <see cref="Move"/>,
    /// <see cref="QuickStack"/> and <see cref="MoveAll"/> are its common shapes; <see cref="ClientTransferAmount.Destroy"/>
    /// and <see cref="ClientTransfer.Gifting"/> are the game's own and are passed as they are. Since 0.2.0-dev.32.13.</summary>
    /// <param name="transfer">The request: a source slot or entity, a target slot or entity, the amount
    /// (<see cref="ClientTransfer.CustomAmount"/> 1 to 65535 with <see cref="ClientTransferAmount.CustomAmount"/>), and
    /// at most one of <see cref="ClientTransfer.RefillStacks"/>, <see cref="ClientTransfer.MoveAllStacks"/> and
    /// <see cref="ClientTransfer.Gifting"/> (the game's command carries one flag).</param>
    /// <returns>Queued, or refused with the reason (<see cref="ClientMoveRefusal.Rejected"/> for a field outside its rule,
    /// or an amount or flag this game build does not name). A late call (code of the mod after it unloaded: from a
    /// thread, a timer or an await) queues nothing: <see cref="ClientMoveRefusal.ModUnloaded"/> (since 1.0).</returns>
    /// <exception cref="ArgumentException">More than one flag is set.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="MoveCapability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called outside mod code.</exception>
    [AnyThread, ClientOnly, RequiresCapability(MoveCapability)]
    public static ClientMoveResult Transfer(ClientTransfer transfer) => Submit(transfer, "ClientItems.Transfer");

    private static ClientMoveResult FromPlayer(EntityId chest, bool refill, string api)
    {
        if (chest.IsNone) throw new ArgumentException($"{api}: no chest", nameof(chest));
        var player = Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;
        if (player.IsNone)
        {
            RequireMoves(api);
            return Refused(ClientMoveRefusal.Stale, "no local player (the main menu or a loading screen)");
        }
        return Submit(new ClientTransfer
        {
            Source = player, Target = chest, Amount = ClientTransferAmount.All, RefillStacks = refill, MoveAllStacks = !refill,
        }, api);
    }

    // KilnItemsClientMove.flag of a request: its one flag (KILN_ITEMS_CLIENT_FLAG_*).
    internal static uint FlagOf(in ClientTransfer transfer, string api)
    {
        var n = (transfer.RefillStacks ? 1 : 0) + (transfer.MoveAllStacks ? 1 : 0) + (transfer.Gifting ? 1 : 0);
        if (n > 1) throw new ArgumentException($"{api}: the game's request carries one flag (RefillStacks, MoveAllStacks or Gifting)", nameof(transfer));
        return transfer.RefillStacks ? 1u : transfer.MoveAllStacks ? 2u : transfer.Gifting ? 5u : 0u;
    }

    private static ClientMoveResult Submit(ClientTransfer transfer, string api)
    {
        var flag = FlagOf(transfer, api);
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) queues nothing, before the capability
        // check. The retired instance's own call (Kiln running its code as it unloads) makes 0.2.0-dev.33.23's checks (the
        // capability, a mod) and then queues nothing, logged once: ModUnloaded, the answer 33.23 gave once its owner was
        // revoked (R6, rule (b)). A live mod's own thread, timer or await is the mod's (its flow; R6, decision 3).
        if (!ModContext.TryCallerOrRetired(api, null, out var mod)) return Refused(ClientMoveRefusal.ModUnloaded, Late(mod));
        var t = RequireMoves(api);
        RequireMod(mod, api);
        if (ModContext.LateCall(api, mod)) return Refused(ClientMoveRefusal.ModUnloaded, Late(mod));
        var owner = mod.Owner;
        var custom = transfer.Amount == ClientTransferAmount.CustomAmount;
        var m = new ClientItemsNative.Move
        {
            Size = (uint)sizeof(ClientItemsNative.Move), Amount = (uint)transfer.Amount,
            SourceSlot = transfer.SourceSlot.Value, TargetSlot = transfer.TargetSlot.Value,
            Source = transfer.Source.Value, Target = transfer.Target.Value,
            Count = !custom ? 0u : transfer.CustomAmount is >= 0 and <= 0xFFFF ? (uint)transfer.CustomAmount : uint.MaxValue,
            Flag = flag,
        };
        uint id = 0;
        var rc = t->Submit(owner, 0, &m, &id);
        return rc switch
        {
            ClientItemsNative.Ok when id != 0 => new ClientMoveResult(true, null, ClientMoveRefusal.None, new ClientMove(id, transfer, owner)),
            ClientItemsNative.ErrBusy => Refused(ClientMoveRefusal.Busy,
                $"{MaxQueuedMoves} moves or equips are queued already (all mods together); ask again when some are final"),
            ClientItemsNative.ErrStale => Refused(ClientMoveRefusal.Stale, "no client world or local player (the main menu or a loading screen)"),
            ClientItemsNative.Revoked => Refused(ClientMoveRefusal.ModUnloaded, $"mod '{mod.Info.Id}' is unloading"),
            ClientItemsNative.Unavailable => throw ServiceCaps.Unavailable(MoveCapability, $"{api}: {Detail("the client's moves are off here")}"),
            ClientItemsNative.InvalidArgument when owner == 0 =>
                throw new InvalidOperationException($"{api}: mod '{mod.Info.Id}' has no native owner (it was not loaded by Kiln's host)"),
            ClientItemsNative.InvalidArgument => Refused(ClientMoveRefusal.Rejected,
                $"kiln.items.client refused {transfer}: a field is outside its rule, or this game build does not name its amount or flag"),
            _ => Refused(ClientMoveRefusal.Rejected, $"kiln.items.client refused the move ({rc})"),
        };
    }

    // ------------------------------------------------------------------------------------------- equips ----------

    /// <summary>Equips the item in <paramref name="from"/> into <paramref name="slot"/> as the local player, through the
    /// game client's UI dispatcher (<c>ChangeEquipmentEvent</c> -> <c>ClientPlayerInput.changeEquipmentAction</c>). The
    /// server checks and performs it on any server (hosted or dedicated, with or without Kiln): selecting spells, arrows,
    /// ranged weapons and bait in place from the backpack/action bar, or equipping/swapping worn gear, rings, shields,
    /// hookshots, gliders and backpacks. Since 0.2.0-dev.32.33.</summary>
    /// <param name="from">The local player inventory slot holding the item, spell or ammo, from <see cref="Read"/>.</param>
    /// <param name="slot">The equipment slot to equip into.</param>
    /// <returns>Queued, or refused with the reason. Follow <see cref="ClientEquip.State"/> until
    /// <see cref="ClientEquip.IsFinal"/> is true, then read the inventories again to see what changed. A late call (code of the mod after it unloaded: from a
    /// thread, a timer or an await) queues nothing: <see cref="ClientMoveRefusal.ModUnloaded"/> (since 1.0).</returns>
    /// <exception cref="ArgumentException"><paramref name="from"/> is no slot or <paramref name="slot"/> is not a defined
    /// <see cref="EquipmentSlot"/>.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="EquipCapability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called outside mod code.</exception>
    [AnyThread, ClientOnly, RequiresCapability(EquipCapability)]
    public static ClientEquipResult Equip(SlotId from, EquipmentSlot slot)
    {
        if (from.IsNone) throw new ArgumentException("ClientItems.Equip: no source slot", nameof(from));
        if (!Enum.IsDefined(slot)) throw new ArgumentException("ClientItems.Equip: not an equipment slot", nameof(slot));
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) queues nothing, before the capability
        // check. The retired instance's own call makes 0.2.0-dev.33.23's checks (the capability, a mod) and then queues
        // nothing, logged once: ModUnloaded (R6, For R6 C25, rule (b); kiln.items.client's own refusals are not reproduced).
        // A live mod's own thread, timer or await is the mod's (its flow; R6, decision 3).
        if (!ModContext.TryCallerOrRetired("ClientItems.Equip", null, out var mod)) return RefusedEquip(ClientMoveRefusal.ModUnloaded, Late(mod));
        var t2 = RequireEquips("ClientItems.Equip");
        RequireMod(mod, "ClientItems.Equip");
        if (ModContext.LateCall("ClientItems.Equip", mod)) return RefusedEquip(ClientMoveRefusal.ModUnloaded, Late(mod));
        var owner = mod.Owner;
        var eq = new ClientItemsNative.Equip
        {
            Size = (uint)sizeof(ClientItemsNative.Equip),
            From = from.Value,
            Slot = (uint)slot,
        };
        uint id = 0;
        var rc = t2->SubmitEquip(owner, 0, &eq, &id);
        return rc switch
        {
            ClientItemsNative.Ok when id != 0 => new ClientEquipResult(true, null, ClientMoveRefusal.None, new ClientEquip(id, from, slot, owner)),
            ClientItemsNative.ErrBusy => RefusedEquip(ClientMoveRefusal.Busy,
                $"{MaxQueuedMoves} moves or equips are queued already (all mods together); ask again when some are final"),
            ClientItemsNative.ErrStale => RefusedEquip(ClientMoveRefusal.Stale, "no client world or local player (the main menu or a loading screen)"),
            ClientItemsNative.Revoked => RefusedEquip(ClientMoveRefusal.ModUnloaded, $"mod '{mod.Info.Id}' is unloading"),
            ClientItemsNative.Unavailable => throw ServiceCaps.Unavailable(EquipCapability, $"ClientItems.Equip: {EquipDetail("the client's equips are off here")}"),
            ClientItemsNative.InvalidArgument when owner == 0 =>
                throw new InvalidOperationException($"ClientItems.Equip: mod '{mod.Info.Id}' has no native owner (it was not loaded by Kiln's host)"),
            ClientItemsNative.InvalidArgument => RefusedEquip(ClientMoveRefusal.Rejected,
                $"kiln.items.client refused equip {from} -> {slot}: a field is outside its rule, or this game build does not name its equipment slot"),
            _ => RefusedEquip(ClientMoveRefusal.Rejected, $"kiln.items.client refused the equip ({rc})"),
        };
    }

    // The caller ModContext.TryCallerOrRetired answered for a call that is not late: Kiln's own call (none) is refused.
    private static void RequireMod([System.Diagnostics.CodeAnalysis.NotNull] ModContext? mod, string api)
    {
        if (mod is null)
            throw new InvalidOperationException($"{api} must be called from mod code (OnLoad, a tick, a client tick, Client.Post work, an event handler or a Kiln task)");
    }

    private static string Late(ModContext? gone) => $"{(gone is null ? "the mod" : $"mod '{gone.Info.Id}'")} has unloaded";

    private static ClientMoveResult Refused(ClientMoveRefusal refusal, string reason) => new(false, reason, refusal, null);

    private static ClientEquipResult RefusedEquip(ClientMoveRefusal refusal, string reason) => new(false, reason, refusal, null);

    private static string Detail(string fallback) => Status?.Detail is { Length: > 0 } d ? d : fallback;

    private static string EquipDetail(string fallback) => Status?.EquipDetail is { Length: > 0 } d ? d : fallback;

    // A reads refusal that only means "no client world now" (the reads themselves are on).
    private static bool NoWorld(int rc) => rc == ClientItemsNative.Unavailable && ReadsAvailable;

    private static ClientItemsNative.Table* Require(string api)
    {
        var t = ClientItemsNative.T;
        if (t == null) throw ServiceCaps.Unavailable(ReadCapability, $"{api}: kiln.items.client is not loaded (a Kiln before 0.2.0-dev.32.13)");
        if (!Capabilities.Is(ReadCapability)) throw ServiceCaps.Unavailable(ReadCapability, $"{api}: {Detail("the client's reads are off here")}");
        return t;
    }

    private static ClientItemsNative.Table* RequireMoves(string api)
    {
        var t = ClientItemsNative.T;
        if (t == null) throw ServiceCaps.Unavailable(MoveCapability, $"{api}: kiln.items.client is not loaded (a Kiln before 0.2.0-dev.32.13)");
        if (!Capabilities.Is(MoveCapability)) throw ServiceCaps.Unavailable(MoveCapability, $"{api}: {Detail("the client's moves are off here")}");
        return t;
    }

    private static ClientItemsNative.TableV2* RequireEquips(string api)
    {
        var t = ClientItemsNative.T2;
        if (t == null)
        {
            var v1 = ClientItemsNative.T;
            throw ServiceCaps.Unavailable(EquipCapability,
                v1 == null
                    ? $"{api}: kiln.items.client is not loaded (a Kiln before 0.2.0-dev.32.13)"
                    : $"{api}: kiln.items.client v{v1->Header.Version} has no equips (update Kiln)");
        }
        if (!Capabilities.Is(EquipCapability)) throw ServiceCaps.Unavailable(EquipCapability, $"{api}: {EquipDetail("the client's equips are off here")}");
        return t;
    }

    private static Exception Failure(string api, int rc) => rc switch
    {
        ClientItemsNative.WrongThread => new InvalidOperationException($"{api} must be called on the game's main thread (a client tick, a UI callback)"),
        ClientItemsNative.Unavailable => ServiceCaps.Unavailable(ReadCapability, $"{api}: {Detail("the client's reads are off here")}"),
        _ => new InvalidOperationException($"{api} failed ({rc})"),
    };
}

/// <summary>What <see cref="ClientItems"/> works with now. Since 0.2.0-dev.32.13.</summary>
/// <param name="Reads">The reads work on this client.</param>
/// <param name="Moves">The moves work on this client's game build and nothing faulted.</param>
/// <param name="World">A client world runs now (in game, not in the menu).</param>
/// <param name="Hooked">The game's UI command loop is hooked (after the first move).</param>
/// <param name="Queued">Moves and equips waiting, all mods together.</param>
/// <param name="TransferCommand">The game's transfer command id on this build (0 while moves are off).</param>
/// <param name="Sent">Moves handed to the game since it started.</param>
/// <param name="Detail">Why the moves (or the reads) are off, or what the last dropped move met; empty otherwise.</param>
public readonly record struct ClientItemsStatus(bool Reads, bool Moves, bool World, bool Hooked, int Queued, int TransferCommand,
    ulong Sent, string Detail)
{
    private readonly string? _equipDetail;

    /// <summary>The equips work on this client's game build and nothing faulted. Since 0.2.0-dev.32.33.</summary>
    public bool Equips { get; init; }

    /// <summary>The game's equip command id on this build (0 while equips are off). Since 0.2.0-dev.32.33.</summary>
    public int EquipCommand { get; init; }

    /// <summary>Equips waiting, all mods together. Since 0.2.0-dev.32.33.</summary>
    public int EquipQueued { get; init; }

    /// <summary>Equips handed to the game since it started. Since 0.2.0-dev.32.33.</summary>
    public ulong EquipsSent { get; init; }

    /// <summary>Why the equips are off, or what the last dropped equip met; empty otherwise. Since 0.2.0-dev.32.33.</summary>
    public string EquipDetail
    {
        get => _equipDetail ?? "";
        init => _equipDetail = value;
    }
}

/// <summary>Where a client move is (<see cref="ClientMove.State"/>). Since 0.2.0-dev.32.13.</summary>
public enum ClientMoveState : uint
{
    /// <summary>Not one of this mod's recent moves (it fell out of the kept ones), or it cannot be read.</summary>
    Unknown = 0,

    /// <summary>Waiting for its turn (one move per <see cref="ClientItems.MoveGapMilliseconds"/>).</summary>
    Queued = 1,

    /// <summary>Final: handed to the game, which sends it to the server; the server decides. Read the inventories.</summary>
    Sent = 2,

    /// <summary>Final: cancelled while queued (<see cref="ClientMove.Cancel"/>), or its mod unloaded.</summary>
    Cancelled = 3,

    /// <summary>Final: still queued after <see cref="ClientItems.MoveQueueMilliseconds"/> (no frame ran it: a loading
    /// screen).</summary>
    TimedOut = 4,

    /// <summary>Final: its client world stopped, the session changed, the local player went away, or the game's path
    /// faulted (moves are then off; <see cref="ClientItemsStatus.Detail"/> says why).</summary>
    Dropped = 5,
}

/// <summary>Why a client move was refused (<see cref="ClientMoveResult.Refusal"/>). Since 0.2.0-dev.32.13.</summary>
public enum ClientMoveRefusal : uint
{
    /// <summary>Not refused: the move is queued.</summary>
    None = 0,

    /// <summary><see cref="ClientItems.MaxQueuedMoves"/> moves are queued (all mods together).</summary>
    Busy = 1,

    /// <summary>No client world or local player (the main menu, a loading screen).</summary>
    Stale = 2,

    /// <summary>The calling mod is unloading, or has unloaded (a late call: code of the mod after it unloaded, from a thread, a
    /// timer or an await, since 1.0).</summary>
    ModUnloaded = 3,

    /// <summary>kiln.items.client refused it: a field outside its rule, or a flag this game build does not name.</summary>
    Rejected = 4,
}

/// <summary>The answer of <see cref="ClientItems.Move"/>, <see cref="ClientItems.QuickStack"/>,
/// <see cref="ClientItems.MoveAll"/> or <see cref="ClientItems.Transfer"/>. <see cref="Ok"/> means queued, never "moved". Since 0.2.0-dev.32.13.</summary>
/// <param name="Ok">True when the move was queued.</param>
/// <param name="Reason">Why not; null when queued.</param>
/// <param name="Refusal">Why not, as a value; <see cref="ClientMoveRefusal.None"/> when queued.</param>
/// <param name="Move">The queued move; null when refused.</param>
public sealed record ClientMoveResult(bool Ok, string? Reason, ClientMoveRefusal Refusal, ClientMove? Move) : IKilnResult;

/// <summary>One queued client move (<see cref="ClientItems.Move"/>). Any thread; never waits, never throws. Since
/// 0.2.0-dev.32.13.</summary>
[ClientOnly]
public sealed unsafe class ClientMove
{
    private readonly ulong _owner;

    internal ClientMove(uint id, ClientTransfer request, ulong owner)
    {
        Id = id;
        Request = request;
        _owner = owner;
    }

    /// <summary>kiln.items.client's id of the move; never 0.</summary>
    public uint Id { get; }

    /// <summary>What was asked.</summary>
    public ClientTransfer Request { get; }

    private ClientItemsNative.MoveStatus Read()
    {
        var s = new ClientItemsNative.MoveStatus { Size = (uint)sizeof(ClientItemsNative.MoveStatus) };
        var t = ClientItemsNative.T;
        if (t == null || t->GetMoveStatus(_owner, Id, &s) != ClientItemsNative.Ok) s.State = 0;
        return s;
    }

    /// <summary>Where the move is now.</summary>
    [AnyThread]
    public ClientMoveState State
    {
        get
        {
            var s = Read().State;
            return s <= (uint)ClientMoveState.Dropped ? (ClientMoveState)s : ClientMoveState.Unknown;
        }
    }

    /// <summary>True once <see cref="State"/> is not <see cref="ClientMoveState.Queued"/>.</summary>
    [AnyThread]
    public bool IsFinal => State != ClientMoveState.Queued;

    /// <summary>The client world step it was handed to the game in (0 before <see cref="ClientMoveState.Sent"/>).</summary>
    [AnyThread]
    public ulong Step => Read().Step;

    /// <summary>Cancels the move while it is still queued. A sent move cannot be called back.</summary>
    /// <returns>True when it was queued and is now <see cref="ClientMoveState.Cancelled"/>.</returns>
    [AnyThread]
    public bool Cancel()
    {
        var t = ClientItemsNative.T;
        if (t == null) return false;
        uint cancelled = 0;
        return t->CancelFn(_owner, Id, &cancelled) == ClientItemsNative.Ok && cancelled != 0;
    }

    /// <summary><c>client move 4 (ClientTransfer { ... })</c>.</summary>
    public override string ToString() => $"client move {Id} ({Request})";
}

/// <summary>The answer of <see cref="ClientItems.Equip"/>. <see cref="Ok"/> means queued, never "equipped". Since
/// 0.2.0-dev.32.33.</summary>
/// <param name="Ok">True when the equip was queued.</param>
/// <param name="Reason">Why not; null when queued.</param>
/// <param name="Refusal">Why not, as a value; <see cref="ClientMoveRefusal.None"/> when queued.</param>
/// <param name="Equip">The queued equip; null when refused.</param>
public sealed record ClientEquipResult(bool Ok, string? Reason, ClientMoveRefusal Refusal, ClientEquip? Equip) : IKilnResult;

/// <summary>One queued client equip (<see cref="ClientItems.Equip"/>). Any thread; never waits, never throws. Since
/// 0.2.0-dev.32.33.</summary>
[ClientOnly]
public sealed unsafe class ClientEquip
{
    private readonly ulong _owner;

    internal ClientEquip(uint id, SlotId from, EquipmentSlot slot, ulong owner)
    {
        Id = id;
        From = from;
        Slot = slot;
        _owner = owner;
    }

    /// <summary>kiln.items.client's id of the equip; never 0.</summary>
    public uint Id { get; }

    /// <summary>The source slot asked to equip.</summary>
    public SlotId From { get; }

    /// <summary>The target equipment slot asked for.</summary>
    public EquipmentSlot Slot { get; }

    private ClientItemsNative.EquipStatus Read()
    {
        var s = new ClientItemsNative.EquipStatus { Size = (uint)sizeof(ClientItemsNative.EquipStatus) };
        var t = ClientItemsNative.T2;
        if (t == null || t->GetEquipStatus(_owner, Id, &s) != ClientItemsNative.Ok) s.State = 0;
        return s;
    }

    /// <summary>Where the equip is now.</summary>
    [AnyThread]
    public ClientMoveState State
    {
        get
        {
            var s = Read().State;
            return s <= (uint)ClientMoveState.Dropped ? (ClientMoveState)s : ClientMoveState.Unknown;
        }
    }

    /// <summary>True once <see cref="State"/> is not <see cref="ClientMoveState.Queued"/>.</summary>
    [AnyThread]
    public bool IsFinal => State != ClientMoveState.Queued;

    /// <summary>The client world step it was handed to the game in (0 before <see cref="ClientMoveState.Sent"/>).</summary>
    [AnyThread]
    public ulong Step => Read().Step;

    /// <summary>Cancels the equip while it is still queued. A sent equip cannot be called back.</summary>
    /// <returns>True when it was queued and is now <see cref="ClientMoveState.Cancelled"/>.</returns>
    [AnyThread]
    public bool Cancel()
    {
        var t = ClientItemsNative.T;
        if (t == null) return false;
        uint cancelled = 0;
        return t->CancelFn(_owner, Id, &cancelled) == ClientItemsNative.Ok && cancelled != 0;
    }

    /// <summary><c>client equip 4 (1000#2 -&gt; Spell)</c>.</summary>
    public override string ToString() => $"client equip {Id} ({From} -> {Slot})";
}
