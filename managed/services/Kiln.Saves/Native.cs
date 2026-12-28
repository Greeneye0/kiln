// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_saves.h (kiln.saves v1). Sizes are checked by static_asserts in saves.cpp.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class SavesNative
{
    public const string Service = "kiln.saves";
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, BufferTooSmall = 5;

    public const uint EvSaving = 1, EvWritten = 2, EvFailed = 3, EvLoaded = 4, EvSnapshot = 5, EvLoading = 6, EvStopped = 7;
    public const uint StopIncomplete = 1, StopHook = 2;
    public const uint FlagSync = 1, FlagHasGuid = 2, FlagNewWorld = 4, FlagTimeout = 8;
    public const uint CanRequest = 1, CanWrite = 2, CanLoad = 4, CanReason = 8;
    public const uint ClientHosted = 16;  // KILN_SAVES_CLIENT_HOSTED: a game client's own world (Steam cloud / local slot)
    public const uint CanSnapshotStage = 32;
    public const uint CanStageBarrier = 64;  // KILN_SAVES_CAN_STAGE_BARRIER (0.2.0-dev.29.3): stage_progress holds the world write
    public const int PathSaveDir = 0, PathWorldFile = 1, PathData = 2, PathBackups = 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct Event
    {
        public uint Size, Kind;
        public ulong Seq;
        public uint Reason, Flags;
        public ulong Step;
        public long UnixMs;
        public uint Revision, Result;
        public ushort Slot, Reserved16;
        public uint WorldUnix;
        public fixed byte Guid[16];
        public double DurationMs;
        public ulong SaveSeq;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, Features, State, LastReason;
        public fixed byte Guid[16];
        public uint HasGuid, Revision;
        public ushort Slot, PendingRequest;
        public uint WorldUnix;
        public long LastWrittenUnixMs, LastAcceptedUnixMs;
        public double LastDurationMs;
        public long AutosaveIntervalNs;
        public ulong Accepted, Refused, Written, Failed, LastSeq, Step;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<uint, int> Request;
        public delegate* unmanaged[Cdecl]<ulong, Event*, int> NextEvent;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<uint, void*, void>, void*, ulong*, int> SetPump;
        public delegate* unmanaged[Cdecl]<int, byte*, nuint, nuint*, int> Path;
        public delegate* unmanaged[Cdecl]<uint, int> SetPumpInterval;
    }

    /// <summary>The table with what 0.2.0-dev.29.3 appended (kiln_saves.h stage_progress); read only when
    /// <c>Header.Size</c> covers it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV2
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> StageProgress;
    }

    /// <summary>kiln.saves' stage barrier (stage_progress): the game's world write waits until Kiln.Saves' writer has the
    /// stagings it was handed on disk. Null without it: an older kiln.saves, or a build whose world write is not hooked
    /// (KILN_SAVES_CAN_STAGE_BARRIER off), where nothing would hold the world write; Kiln.Saves then waits for its own
    /// staging on the tick thread, as before 0.2.0-dev.29.3.</summary>
    public static delegate* unmanaged[Cdecl]<ulong, ulong, int> StageBarrier
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(TableV2)) return null;
            if (ReadStatus() is not { } s || (s.Features & CanStageBarrier) == 0) return null;
            return ((TableV2*)t)->StageProgress;
        }
    }

    /// <summary>The table with what 0.2.0-dev.32 appended (kiln_saves.h gate_table, the Gate G1b); read only when
    /// <c>Header.Size</c> covers it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV3
    {
        public TableV2 V2;
        public delegate* unmanaged[Cdecl]<NativeStr, uint, void*> GateTable;
    }

    /// <summary>The Gate's records table (kiln.internal.gate.records, gate_save_abi.h) for Kiln.Saves.</summary>
    public const string GateRecords = "kiln.internal.gate.records";

    /// <summary>The Gate's multiplayer table (kiln.internal.gate.net, gate_net_abi.h) for Kiln.Network.</summary>
    public const string GateNet = "kiln.internal.gate.net";

    /// <summary>One of the core's two Kiln-internal Gate tables that kiln.saves hands Kiln's managed services, its own
    /// kiln.internal.saves.io (<see cref="SavesIoNative"/>), kiln.internal.saves.loading (<see cref="SavesLoadingNative"/>)
    /// or kiln.internal.saves.furniture (<see cref="SavesFurnitureNative"/>),
    /// or kiln.world's kiln.internal.world.lifetime (<see cref="WorldRetirementsNative"/>; kiln_saves.h gate_table), or null:
    /// an older kiln.saves, or a core without it.</summary>
    public static void* GateTable(string name, uint minVersion) => GateTable(System.Text.Encoding.UTF8.GetBytes(name), minVersion);

    /// <summary>As <see cref="GateTable(string, uint)"/>, for a caller on the tick: a name it keeps as UTF-8.</summary>
    public static void* GateTable(ReadOnlySpan<byte> name, uint minVersion)
    {
        var t = T;
        if (t == null || t->Header.Size < (uint)sizeof(TableV3)) return null;
        var fn = ((TableV3*)t)->GateTable;
        if (fn == null) return null;
        fixed (byte* p = name) return fn(new NativeStr { Ptr = p, Len = (nuint)name.Length }, minVersion);
    }

    private static Table* _table;
    private static bool _looked;

    /// <summary>Forgets a remembered miss, so the next use looks for the table again (ServiceCaps.WhenFound: the refresh
    /// found it after all).</summary>
    internal static void LookAgain()
    {
        if (_table == null) _looked = false;
    }

    public static Table* T
    {
        get
        {
            if (_looked) return _table;
            _table = Services.Get<Table>(Service, 1);
            _looked = true;
            return _table;
        }
    }

    public static Guid ToGuid(byte* b) => new(new ReadOnlySpan<byte>(b, 16));

    public static Status? ReadStatus()
    {
        var t = T;
        if (t == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        return t->GetStatus(&s) == Ok ? s : null;
    }

    public static string? GetPath(int kind)
    {
        var t = T;
        if (t == null) return null;
        nuint len = 0;
        var rc = t->Path(kind, null, 0, &len);
        if (rc != BufferTooSmall && rc != Ok) return null;
        var buf = new byte[(int)len];
        fixed (byte* p = buf) rc = t->Path(kind, p, len, &len);
        return rc == Ok ? System.Text.Encoding.UTF8.GetString(buf, 0, (int)len) : null;
    }
}
