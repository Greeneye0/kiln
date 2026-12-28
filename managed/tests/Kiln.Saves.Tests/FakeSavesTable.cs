// SPDX-License-Identifier: MIT
// A stand-in for kiln.saves' native table (kiln_saves.h), with the entry appended in 0.2.0-dev.29.3: stage_progress, the
// barrier that holds the game's world write until Kiln.Saves' writer has the generation's pending manifest on disk.
// It records what the writer reports; WaitLikeTheWorldWrite does what kiln.saves does on the game's Save2Thread before
// it writes the world file (saves.cpp hk_write, stage_barrier.h).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal sealed unsafe class FakeSavesTable : IDisposable
{
    public const uint StageBarrierFeature = 1u << 6;  // KILN_SAVES_CAN_STAGE_BARRIER

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<SavesNative.Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<uint, int> Request;
        public delegate* unmanaged[Cdecl]<ulong, SavesNative.Event*, int> NextEvent;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<uint, void*, void>, void*, ulong*, int> SetPump;
        public delegate* unmanaged[Cdecl]<int, byte*, nuint, nuint*, int> Path;
        public delegate* unmanaged[Cdecl]<uint, int> SetPumpInterval;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> StageProgress;  // appended (0.2.0-dev.29.3)
        public delegate* unmanaged[Cdecl]<NativeStr, uint, void*> GateTable;  // appended (0.2.0-dev.32)
    }

    /// <summary>kiln.internal.saves.io v1 (saves_io_internal.h), which kiln.saves hands over by name (saves-io).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct IoApi
    {
        public uint Size, Version, LayoutSize, Reserved;
        public delegate* unmanaged[Cdecl]<SavesIoNative.Sample*, int> Report;
    }

    /// <summary>What the writer reported through kiln.internal.saves.io (with <c>io: true</c>).</summary>
    public static readonly System.Collections.Concurrent.ConcurrentQueue<SavesIoNative.Sample> IoSamples = new();
    private IoApi* _io;

    /// <summary>kiln.internal.saves.loading v1 (saves_loading_internal.h), with <c>loading: true</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct LoadingApi
    {
        public uint Size, Version, LayoutSize, Reserved;
        public delegate* unmanaged[Cdecl]<ulong, int> Begin;
        public delegate* unmanaged[Cdecl]<ulong, void> Done;
    }

    private LoadingApi* _loading;
    /// <summary>The events the game's load took and finished; <see cref="WindowOpen"/> false: the load read on.</summary>
    public static readonly List<ulong> Taken = [], Finished = [];
    public static bool WindowOpen = true;

    private static readonly FieldInfo TableField = typeof(SavesNative).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo LookedField = typeof(SavesNative).GetField("_looked", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static long _issued, _done, _progressCalls;
    private static uint _features;
    private static bool _requests;

    /// <summary>What path(kind) answers (KILN_SAVES_PATH_*); a kind not here is NOT_FOUND.</summary>
    public static readonly Dictionary<int, string> Paths = [];

    private readonly Func<IEnumerable<DirectoryInfo>> _roots = HostedSaveFolders.OtherRoots;
    private readonly Table* _table;
    private readonly object? _oldTable;
    private readonly object? _oldLooked;

    /// <summary>The newest staging the pump handed its writer, and the newest the writer has on disk.</summary>
    public static ulong Issued => (ulong)Interlocked.Read(ref _issued);
    public static ulong Done => (ulong)Interlocked.Read(ref _done);
    // Finish logs on the same thread just after it reports this ticket, outside the Drain lock.
    [ThreadStatic] internal static ulong CompletedOnThread;
    public static long ProgressCalls => Interlocked.Read(ref _progressCalls);

    /// <param name="barrier">The build has the stage barrier (the world write hook is on): KILN_SAVES_CAN_STAGE_BARRIER.</param>
    /// <param name="appended">The table has the stage_progress entry (a kiln.saves of 0.2.0-dev.29.3 or later).</param>
    /// <param name="io">The table has gate_table and hands over kiln.internal.saves.io (saves-io), whose reports go to
    /// <see cref="IoSamples"/>.</param>
    /// <param name="hosted">The game owns a local or Steam save folder.</param>
    /// <param name="requests">Accept queued save requests for the runtime lifecycle tests.</param>
    /// <param name="load">Report the game's load events.</param>
    /// <param name="loading">The table has gate_table and hands over kiln.internal.saves.loading.</param>
    /// <param name="furniture">The table has gate_table and hands over kiln.internal.saves.furniture.</param>
    public FakeSavesTable(bool barrier = true, bool appended = true, bool io = false, bool hosted = false, bool requests = false, bool load = true,
        bool loading = false, bool furniture = false)
    {
        HostedSaveFolders.OtherRoots = static () => [];
        _oldTable = TableField.GetValue(null);
        _oldLooked = LookedField.GetValue(null);
        Interlocked.Exchange(ref _issued, 0);
        Interlocked.Exchange(ref _done, 0);
        Interlocked.Exchange(ref _progressCalls, 0);
        Paths.Clear();
        _requests = requests;
        _features = SavesNative.CanRequest | SavesNative.CanWrite | (load ? SavesNative.CanLoad : 0u) | SavesNative.CanSnapshotStage |
                    (barrier ? StageBarrierFeature : 0u) | (hosted ? SavesNative.ClientHosted : 0u);
        _table = (Table*)NativeMemory.AllocZeroed((nuint)sizeof(Table));
        _table->Size = (uint)(sizeof(Table) - sizeof(nint) * (io || loading || furniture ? 0 : appended ? 1 : 2));
        IoSamples.Clear();
        Taken.Clear();
        Finished.Clear();
        WindowOpen = true;
        if (loading)
        {
            _loading = (LoadingApi*)NativeMemory.AllocZeroed((nuint)sizeof(LoadingApi));
            _loading->Size = _loading->LayoutSize = (uint)sizeof(LoadingApi);
            _loading->Version = SavesLoadingNative.Version;
            _loading->Begin = &LoadingBegin;
            _loading->Done = &LoadingDone;
            _loadingTable = _loading;
            _table->GateTable = &GateTableOf;
        }
        if (furniture)
        {
            _furniture = (SavesFurnitureNative.Api*)NativeMemory.AllocZeroed((nuint)sizeof(SavesFurnitureNative.Api));
            _furniture->Header.Size = _furniture->LayoutSize = (uint)sizeof(SavesFurnitureNative.Api);
            _furniture->Header.Version = SavesFurnitureNative.Version;
            _furniture->Set = &FurnitureSet;
            _furniture->Track = &FurnitureTrack;
            _furniture->ReadStatus = &FurnitureStatus;
            _furniture->Why = &FurnitureReason;
            _furnitureTable = _furniture;
            Furniture.Clear();
            FurnitureTracked.Clear();
            FurnitureWhy = "";
            _table->GateTable = &GateTableOf;
        }
        if (io)
        {
            _io = (IoApi*)NativeMemory.AllocZeroed((nuint)sizeof(IoApi));
            _io->Size = _io->LayoutSize = (uint)sizeof(IoApi);
            _io->Version = SavesIoNative.Version;
            _io->Report = &Report;
            _ioTable = _io;
            _table->GateTable = &GateTableOf;
        }
        _table->Version = 1;
        _table->GetStatus = &GetStatus;
        _table->Request = &Request;
        _table->NextEvent = &NextEvent;
        _table->SetPump = &SetPump;
        _table->Path = &PathOf;
        _table->SetPumpInterval = &SetPumpInterval;
        _table->StageProgress = appended ? &StageProgress : null;
        TableField.SetValue(null, Pointer.Box(_table, TableField.FieldType));
        LookedField.SetValue(null, true);
    }

    public void Dispose()
    {
        Paths.Clear();
        HostedSaveFolders.OtherRoots = _roots;
        TableField.SetValue(null, _oldTable);
        LookedField.SetValue(null, _oldLooked);
        NativeMemory.Free(_table);
        if (_io != null)
        {
            _ioTable = null;
            NativeMemory.Free(_io);
        }
        if (_loading != null)
        {
            _loadingTable = null;
            NativeMemory.Free(_loading);
        }
        if (_furniture != null)
        {
            _furnitureTable = null;
            NativeMemory.Free(_furniture);
        }
    }

    private static IoApi* _ioTable;
    private static LoadingApi* _loadingTable;
    private static SavesFurnitureNative.Api* _furnitureTable;
    private SavesFurnitureNative.Api* _furniture;

    /// <summary>What kiln.internal.saves.furniture was told (with <c>furniture: true</c>): the pieces in words, the first one's template and the first box, the
    /// pieces it watches. <see cref="FurnitureWhy"/>: it refuses all, for that reason.</summary>
    public static readonly List<string> Furniture = [];
    public static (Guid Template, Guid Box, int Slots) FurnitureBox;
    public static readonly HashSet<uint> FurnitureTracked = [];
    public static string FurnitureWhy = "";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FurnitureSet(SavesFurnitureNative.Piece* pieces, uint count, SavesFurnitureNative.Box* boxes, uint boxCount)
    {
        if (FurnitureWhy.Length > 0) return SavesNative.Unavailable;
        Furniture.Clear();
        for (var i = 0; i < count; i++)
        {
            var p = pieces[i];
            var parts = Enumerable.Range(0, (int)p.PartCount).Select(k => $"{p.Parts[k].Kind}:{Convert.ToHexString(new ReadOnlySpan<byte>(p.Parts[k].Bytes, (int)p.Parts[k].Size))}");
            Furniture.Add($"{p.Item} {p.Slots} {p.Setup}.{p.SlotsAt} {p.State}.{p.EmptyAt} {(p.Title != 0 ? "name" : "-")} parts {string.Join(' ', parts)}");
        }
        if (count > 0 && boxCount > 0) FurnitureBox = (pieces[0].Template, boxes[0].Template, (int)boxes[0].Slots);
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FurnitureTrack(uint entity, uint on)
    {
        if (on != 0 && FurnitureWhy.Length != 0) return SavesNative.Unavailable;
        _ = on != 0 ? FurnitureTracked.Add(entity) : FurnitureTracked.Remove(entity);
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FurnitureStatus(SavesFurnitureNative.Status* s)
    {
        *s = new SavesFurnitureNative.Status { Size = s->Size, State = FurnitureWhy.Length > 0 ? 2u : 1u, Boxed = 2, Returned = 3, Stayed = 4, Refused = 5, Kept = 6 };
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint FurnitureReason(byte* to, nuint room)
    {
        var text = System.Text.Encoding.UTF8.GetBytes(FurnitureWhy);
        text.AsSpan(0, (int)Math.Min(room, (nuint)text.Length)).CopyTo(new Span<byte>(to, (int)room));
        return (nuint)text.Length;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* GateTableOf(NativeStr name, uint minVersion) =>
        System.Text.Encoding.UTF8.GetString(name.Ptr, (int)name.Len) switch
        {
            SavesIoNative.Name when minVersion <= SavesIoNative.Version => _ioTable,
            SavesLoadingNative.Name when minVersion <= SavesLoadingNative.Version => _loadingTable,
            SavesFurnitureNative.Name when minVersion <= SavesFurnitureNative.Version => _furnitureTable,
            _ => null,
        };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int LoadingBegin(ulong seq)
    {
        if (!WindowOpen) return 0;
        Taken.Add(seq);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void LoadingDone(ulong seq) => Finished.Add(seq);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Report(SavesIoNative.Sample* s)
    {
        if (s->Size < (uint)sizeof(SavesIoNative.Sample)) return SavesNative.InvalidArgument;
        IoSamples.Enqueue(*s);
        return SavesNative.Ok;
    }

    /// <summary>What kiln.saves does on the Save2Thread before the game writes the world file: wait until the writer has every
    /// staging handed to it so far on disk. Returns how long that took.</summary>
    public static TimeSpan WaitLikeTheWorldWrite(TimeSpan limit)
    {
        var want = Issued;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Done < want && sw.Elapsed < limit) Thread.Sleep(5);
        if (Done < want) throw new TimeoutException($"the writer has staging {Done} of {want} on disk after {sw.Elapsed.TotalMilliseconds:F0} ms");
        return sw.Elapsed;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetStatus(SavesNative.Status* s)
    {
        if (s->Size < (uint)sizeof(SavesNative.Status)) return SavesNative.InvalidArgument;
        *s = new SavesNative.Status { Size = (uint)sizeof(SavesNative.Status), Features = _features, State = 2 };
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Request(uint reason) => _requests ? SavesNative.Ok : SavesNative.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NextEvent(ulong after, SavesNative.Event* ev) => SavesNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPump(ulong owner, delegate* unmanaged[Cdecl]<uint, void*, void> fn, void* user, ulong* last)
    {
        if (last != null) *last = 0;
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PathOf(int kind, byte* buffer, nuint capacity, nuint* length)
    {
        if (!Paths.TryGetValue(kind, out var path)) return SavesNative.NotFound;
        var bytes = System.Text.Encoding.UTF8.GetBytes(path);
        *length = (nuint)bytes.Length;
        if (buffer == null || capacity < (nuint)bytes.Length) return SavesNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buffer, bytes.Length));
        return SavesNative.Ok;
    }

    /// <summary>A world file header as the game writes it ("SV2C", GUID at +0x0C, revision at +0x1C, UTC seconds at +0x20).</summary>
    public static void WriteWorldHeader(string file, Guid world, uint revision, uint unix)
    {
        var b = new byte[0x24];
        "SV2C"u8.CopyTo(b);
        world.TryWriteBytes(b.AsSpan(0x0C, 16));
        BitConverter.TryWriteBytes(b.AsSpan(0x1C), revision);
        BitConverter.TryWriteBytes(b.AsSpan(0x20), unix);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, b);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPumpInterval(uint steps) => SavesNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StageProgress(ulong issued, ulong done)
    {
        Interlocked.Increment(ref _progressCalls);
        if (issued != 0) Max(ref _issued, (long)issued);
        if (done != 0)
        {
            CompletedOnThread = done;
            Max(ref _done, (long)done);
        }
        return SavesNative.Ok;
    }

    private static void Max(ref long field, long value)
    {
        long seen;
        while ((seen = Interlocked.Read(ref field)) < value && Interlocked.CompareExchange(ref field, value, seen) != seen)
        {
        }
    }
}
