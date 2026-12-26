// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_playeranim.h (kiln.playeranim v1). Blittable only; the field order is the ABI.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class PlayerAnimNative
{
    public const string Service = "kiln.playeranim";
    public const uint Version = 1;

    // KilnResult
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, BufferTooSmall = 5;

    /// <summary>KilnPaGameState: 48 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GameState
    {
        public uint Size;      // set by the caller
        public uint Kind;      // KILN_PA_KIND_*
        public uint Id;        // the first of IdCount; 0 when IdCount is 0
        public uint IdCount;
        public NativeStr Machine, Name;
    }

    /// <summary>KilnPaState: 160 bytes. Older services write the prefix alone.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct State
    {
        public uint Size;      // set by the caller
        public uint Status;    // KILN_PA_LIVE ...
        public uint Kind;
        public uint Id;
        public fixed byte Guid[16];  // game byte order (= Guid.ToByteArray())
        public NativeStr Mod, Name, Like, Machine, Reason;
        public uint Sync, Reserved;  // since 0.2.0-dev.33.31; an older native side leaves them 0
        public uint Villagers, VillagerStatus;  // since 0.2.0-dev.33.33
        public NativeStr VillagerReason;
        public float ClipFrom, ClipTo, ClipSpeed;
        public uint PlaybackFlags;
    }

    /// <summary>KilnPaGraphInfo: 40 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GraphInfo
    {
        public uint Size;    // set by the caller
        public uint Source;  // KILN_PA_SOURCE_*
        public NativeStr Mod, Hash;
    }

    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct Target(uint Entity, uint Generation, ulong Session, ulong Layout, ulong PlayerSession);

    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct Ticket(uint Id, uint Call, long Time);

    [StructLayout(LayoutKind.Sequential)]
    public struct Frame
    {
        public Ticket Active, Pending;
        public uint Dead, Playing;
    }

    /// <summary>KILN_PA_POSE_NUMBERS: the most a pose reads.</summary>
    public const int MaximumPoseNumbers = 3;

    /// <summary>KILN_PA_NUMBER_START: the number that stands for when what the sequence plays began, in seconds of the clock <see cref="Ticket.Time"/> counts.</summary>
    public const uint StartNumber = 0;

    /// <summary>KilnPaPoseInfo: 20 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PoseInfo
    {
        public uint Size;   // set by the caller
        public uint Start;  // the id of its start time, 0 without one
        public uint Count;
        public fixed uint Numbers[MaximumPoseNumbers - 1];
    }

    /// <summary>KilnPaNumber: 16 bytes, four of them unused behind the id.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct Number(uint Id, double Value);

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<int> State;
        public delegate* unmanaged[Cdecl]<NativeStr> GraphHash;
        public delegate* unmanaged[Cdecl]<NativeStr, GameState*, uint*, int> GameState;
        public delegate* unmanaged[Cdecl]<NativeStr, uint*, nuint, nuint*, int> GameStateIds;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, State*, int> ModState;
        public delegate* unmanaged[Cdecl]<uint> StateCount;
        public delegate* unmanaged[Cdecl]<uint, State*, int> StateAt;
        public delegate* unmanaged[Cdecl]<NativeStr, byte*, nuint, nuint*, int> DefineJson;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, int> PrunePending;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> StatusJson;
        // appended after v1's first table: an older table's header.size stops before these (HasAt)
        public delegate* unmanaged[Cdecl]<NativeStr, uint, GameState*, int> GameStateAt;
        public delegate* unmanaged[Cdecl]<NativeStr, uint, uint*, nuint, nuint*, int> GameStateIdsAt;
        // appended in 0.2.0-dev.31.33, the villager graph's merge (villager combat): an older table stops before these (HasVillager)
        public delegate* unmanaged[Cdecl]<int> VillagerState;
        public delegate* unmanaged[Cdecl]<NativeStr> VillagerGraphHash;
        public delegate* unmanaged[Cdecl]<uint, int> VillagerEnters;
        public delegate* unmanaged[Cdecl]<uint, Target*, int> Capture;
        public delegate* unmanaged[Cdecl]<Target*, uint*, uint*, uint*, uint*, int> Locomotion;
        public delegate* unmanaged[Cdecl]<byte*, uint*, int> SequenceAsset;
        public delegate* unmanaged[Cdecl]<Target*, Frame*, int> SequenceFrame;
        public delegate* unmanaged[Cdecl]<Target*, uint, Ticket*, Ticket*, int> SequenceChange;
        // appended in 0.2.0-dev.33.28, a pose's own numbers: an older table stops before these (HasPoses)
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, PoseInfo*, int> PoseInfo;
        public delegate* unmanaged[Cdecl]<Target*, Ticket*, Number*, uint, int> PoseNumbers;
        public delegate* unmanaged[Cdecl]<long*, int> Clock;
        // appended in 0.2.0-dev.33.33, any animation graph: an older table stops before these (HasGraphs)
        public delegate* unmanaged[Cdecl]<byte*, GraphInfo*, int> GraphInfo;
        public delegate* unmanaged[Cdecl]<byte*, uint, uint*, int> GraphEnters;
    }

    /// <summary>The table up to status_json: what every v1 table has.</summary>
    public static readonly uint FirstSize = (uint)(sizeof(ServiceHeader) + 10 * sizeof(nint));

    /// <summary>The table, or null when the service is missing or its table is shorter than the first v1 table.</summary>
    public static Table* Get()
    {
        var h = Services.Get<ServiceHeader>(Service, Version);
        return h != null && h->Size >= FirstSize ? (Table*)h : null;
    }

    /// <summary>Whether the table has game_state_at and game_state_ids_at.</summary>
    public static bool HasAt(Table* t) => t->Header.Size >= FirstSize + 2 * (uint)sizeof(nint);

    /// <summary>Whether the table has villager_state, villager_graph_hash and villager_enters (0.2.0-dev.31.33).</summary>
    public static bool HasVillager(Table* t) => t->Header.Size >= FirstSize + 5 * (uint)sizeof(nint);

    public static bool HasRuntime(Table* t) => t != null && t->Header.Size >= FirstSize + 10 * (uint)sizeof(nint) &&
        t->Capture != null && t->Locomotion != null && t->SequenceAsset != null &&
        t->SequenceFrame != null && t->SequenceChange != null;

    /// <summary>Whether the table has pose_info, pose_numbers and clock (0.2.0-dev.33.28).</summary>
    public static bool HasPoses(Table* t) => t != null && t->Header.Size >= FirstSize + 13 * (uint)sizeof(nint) &&
        t->PoseInfo != null && t->PoseNumbers != null && t->Clock != null;

    /// <summary>Whether the table has graph_info and graph_enters (0.2.0-dev.33.33).</summary>
    public static bool HasGraphs(Table* t) => t != null && t->Header.Size >= FirstSize + 15 * (uint)sizeof(nint) &&
        t->GraphInfo != null && t->GraphEnters != null;
}
