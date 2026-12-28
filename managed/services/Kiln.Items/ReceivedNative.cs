// SPDX-License-Identifier: MIT
// The blittable mirror of kiln.items.received v1 (native/core/abi/services/kiln_items_received.h, served by kiln-items.dll;
// 0.2.0-dev.32.11): x64 32 bytes, the header at 0, listen at 8, end at 16, status at 24; rows of 72 bytes, the status 216.
// v2 (0.2.0-dev.32.11): listen_v2 at 32 (table 40 bytes) with 96-byte rows: the v1 row, then the item it replaced.
// v3 (0.2.0-dev.32.12): listen_v3 at 40 (table 48 bytes) with 184-byte rows: the v2 row, then who made a World row's
// source (kiln.spawn's origin, checked at the commit); the status's reserved2 bit 0x1 says the rows can name it.
// v4 (1.0.0): listen_contents at 48 (table 56 bytes) with 48-byte rows for the holders that are not players; status bit 0x2.
// v5 (1.0.0): listen_v5 at 56 (table 64 bytes) with 200-byte rows: the v3 row, then the fresh reward it is; status bit 0x4.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class ReceivedNative
{
    public const string Service = "kiln.items.received";
    public const uint Version = 1;
    public const uint KindUnknown = 0, KindInventory = 1, KindWorld = 2, KindCreated = 3;
    // kiln-game-value: not a game value: Kiln's own ABI flags KILN_RECEIVED_* (kiln_items_received.h)
    public const uint FlagPickup = 0x1, FlagByKiln = 0x2, FlagGear = 0x4, FlagLevel = 0x8;
    // kiln-game-value: not a game value: Kiln's own ABI flag KILN_RECEIVED_REPLACES (kiln_items_received.h, v2)
    public const uint FlagReplaces = 0x10;
    // kiln-game-value: not a game value: Kiln's own ABI codes KILN_RECEIVED_ORIGIN_* (kiln_items_received.h, v3)
    public const uint OriginUnknown = 0, OriginGame = 1, OriginMod = 2;
    // kiln-game-value: not a game value: Kiln's own ABI bit KILN_RECEIVED_HAS_SOURCE_ORIGIN (status reserved2, v3)
    public const uint StatusHasSourceOrigin = 0x1;
    // kiln-game-value: not a game value: Kiln's own ABI bit KILN_RECEIVED_HAS_CONTENTS (status reserved2, v4)
    public const uint StatusHasContents = 0x2;
    // kiln-game-value: not a game value: Kiln's own ABI bit KILN_RECEIVED_HAS_REWARDS (status reserved2, v5)
    public const uint StatusHasRewards = 0x4;
    // kiln-game-value: not a game value: Kiln's own ABI flag KILN_RECEIVED_REWARD_GROUND (kiln_items_received.h, v5)
    public const uint RewardGround = 0x1;
    // kiln-game-value: not a game value: Kiln's own ABI flags KILN_CONTENTS_* (kiln_items_received.h, v4)
    public const uint ContentsByKiln = 0x1, ContentsManyPlayers = 0x2, ContentsIncomplete = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    public struct Row
    {
        public uint Player, Item, Count, Kind;
        public ulong Slot;
        public uint Pide, Stamp, Source, Flags;
        public ushort Level;
        public byte Rarity, Reserved0;
        public uint Reserved1;
        public ulong Owner, Ticket, Step;
    }

    /// <summary>KilnItemsReceivedV2 (v2): the v1 row, then the item it replaced (Replaces 0: none).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RowV2
    {
        public Row Row;
        public uint Replaces, ReplacesStamp, ReplacesItem, Reserved;
        public ulong ReplacesSlot;
    }

    /// <summary>KilnItemsReceivedV3 (v3): the v2 row, then who made a World row's source (SourceOrigin: OriginUnknown,
    /// OriginGame reserved, OriginMod; the owner, stamp and mod id of the spawn when OriginMod).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RowV3
    {
        public RowV2 V2;
        public uint SourceOrigin, Reserved;
        public ulong SourceOwner, SourceStamp;
        public fixed byte SourceMod[64];
    }

    /// <summary>KilnItemsReceivedV5 (v5): the v3 row, then the fresh reward it is (Reward 0: none known).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RowV5
    {
        public RowV3 V3;
        public ulong Reward;
        public uint RewardSource, RewardFlags;
    }

    /// <summary>KilnItemsContents (v4): one item of one container whose contents changed in one step.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ContentsRow
    {
        public uint Container, Item, Came, Went, Player, Flags;
        public ulong Owner, Step, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte Available, Hooked;
        public ushort Reserved;
        public uint Listeners, Reserved2;
        public ulong Commits, Rows, Dropped, Truncated, Faults;
        public fixed byte Detail[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<Row*, uint, void*, void>, void*, ulong*, int> Listen;
        public delegate* unmanaged[Cdecl]<ulong, int> End;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    /// <summary>The v2 table: v1, then listen_v2 (owner, record size, fn, user, handle).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV2
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<RowV2*, uint, void*, void>, void*, ulong*, int> ListenV2;
    }

    /// <summary>The v3 table: v2, then listen_v3 (owner, record size, fn, user, handle).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV3
    {
        public TableV2 V2;
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<RowV3*, uint, void*, void>, void*, ulong*, int> ListenV3;
    }

    /// <summary>The v4 table: v3, then listen_contents (owner, record size, fn, user, handle).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV4
    {
        public TableV3 V3;
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<ContentsRow*, uint, void*, void>, void*, ulong*, int> ListenContents;
    }

    /// <summary>The v5 table: v4, then listen_v5 (owner, record size, fn, user, handle).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV5
    {
        public TableV4 V4;
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<RowV5*, uint, void*, void>, void*, ulong*, int> ListenV5;
    }

    /// <summary>The v5 table, or null when kiln-items.dll does not name fresh rewards.</summary>
    public static TableV5* V5
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(TableV5) && ((TableV5*)t)->ListenV5 != null ? (TableV5*)t : null;
        }
    }

    /// <summary>The v4 table, or null when kiln-items.dll is older than 1.0.0.</summary>
    public static TableV4* V4
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(TableV4) && ((TableV4*)t)->ListenContents != null ? (TableV4*)t : null;
        }
    }

    /// <summary>The v3 table, or null when kiln-items.dll serves v2 or v1 only (before 0.2.0-dev.32.12).</summary>
    public static TableV3* V3
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(TableV3) && ((TableV3*)t)->ListenV3 != null ? (TableV3*)t : null;
        }
    }

    /// <summary>True when kiln-items.dll serves the v3 rows (listen_v3).</summary>
    public static bool HasV3 => V3 != null;

    /// <summary>The v2 table, or null when kiln-items.dll serves v1 only (0.2.0-dev.32.11).</summary>
    public static TableV2* V2
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(TableV2) && ((TableV2*)t)->ListenV2 != null ? (TableV2*)t : null;
        }
    }

    private static Table* _table;
    private static Table* _forTests;
    private static bool _testSeam;
    private static readonly object Lock = new();

    /// <summary>The table, or null when kiln-items.dll does not serve it (an older one, the test kit). Looked up until found;
    /// a table smaller than v1's is no table.</summary>
    public static Table* T
    {
        get
        {
            if (_testSeam) return _forTests;
            if (_table != null) return _table;
            lock (Lock)
            {
                if (_table != null) return _table;
                var t = Services.Get<Table>(Service, Version);
                return _table = t != null && t->Header.Size >= (uint)sizeof(Table) && t->Listen != null && t->End != null &&
                                t->GetStatus != null ? t : null;
            }
        }
    }

    /// <summary>kiln.items.received's status (null: no table, or it refused). SourceOrigins: the status's
    /// KILN_RECEIVED_HAS_SOURCE_ORIGIN bit (v3; false from an older kiln-items.dll). Contents: KILN_RECEIVED_HAS_CONTENTS (v4).
    /// Rewards: KILN_RECEIVED_HAS_REWARDS (v5).</summary>
    public static (bool Available, string Detail, bool SourceOrigins, bool Contents, bool Rewards)? StatusOf()
    {
        var t = T;
        if (t == null) return null;
        Status s = default;
        s.Size = (uint)sizeof(Status);
        if (t->GetStatus(&s) != ItemsNative.Ok) return null;
        return (s.Available != 0, ItemsNative.Text(s.Detail, 160), (s.Reserved2 & StatusHasSourceOrigin) != 0,
            V4 != null && (s.Reserved2 & StatusHasContents) != 0, V5 != null && (s.Reserved2 & StatusHasRewards) != 0);
    }

    /// <summary>Tests: answer <paramref name="table"/> instead of the backend's (null: none).</summary>
    internal static void UseForTests(Table* table)
    {
        lock (Lock)
        {
            _forTests = table;
            _testSeam = true;
            _table = null;
        }
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _forTests = null;
            _testSeam = false;
            _table = null;
        }
    }
}
