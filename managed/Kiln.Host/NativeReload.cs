// SPDX-License-Identifier: MIT
// Mirror of kiln.native.reload v1 (native/core/abi/services/kiln_native_reload.h): live reads and safe-point hot reload
// for opt-in native mods (`"reload": true` in native.json).
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.Host;

internal enum NativeReloadResult : int
{
    None = 0,
    Ok = 1,
    Declined = 2,
    Busy = 3,
    WorldLoading = 4,
    PlayerJoining = 5,
    LoadFailed = 6,
    InitFailed = 7,
    NotReloadable = 8,
    NotFound = 9,
}

internal static class NativeReloadStatus
{
    /// <summary>The reason code of <c>hotload.status</c>, the same words kiln-core writes (<c>reload_result_name</c> in
    /// native_mods.cpp).</summary>
    public static string Code(this NativeReloadResult result) => result switch
    {
        NativeReloadResult.None => "none",
        NativeReloadResult.Ok => "ok",
        NativeReloadResult.Declined => "declined",
        NativeReloadResult.Busy => "busy",
        NativeReloadResult.WorldLoading => "world-loading",
        NativeReloadResult.PlayerJoining => "player-joining",
        NativeReloadResult.LoadFailed => "load-failed",
        NativeReloadResult.InitFailed => "init-failed",
        NativeReloadResult.NotReloadable => "not-reloadable",
        NativeReloadResult.NotFound => "not-found",
        _ => "unknown",
    };

    // The three refusals only the host has: kiln-core is not asked.
    public const string NoWorld = "no-world";
    public const string DebuggerAttached = "debugger-attached";
    public const string Error = "error";

    /// <summary>The one line of <c>hotload.status</c>: <c>ok: answer</c> or <c>refused (code): answer</c>.</summary>
    public static string Line(string code, string answer) => (code == "ok" ? "ok: " : $"refused ({code}): ") + answer + "\n";
}

internal readonly record struct NativeReloadEntry(
    string Id,
    uint Generation,
    bool ReloadEnabled,
    uint ReloadCount,
    uint AttemptCount,
    uint RetainedModules,
    ulong RetainedImageBytes,
    NativeReloadResult LastResult,
    string LastAnswer);

internal readonly record struct NativeReloadReply(NativeReloadResult Result, string Answer);

internal interface INativeReload
{
    bool Available { get; }
    NativeReloadEntry? Find(string id);
    NativeReloadReply Reload(string id);
}

/// <summary>Calls kiln-core's <c>kiln.native.reload</c> v1 table. Without the service (an older core or a test host
/// without a fake) every native mod stays RestartRequired as before.</summary>
internal sealed unsafe class NativeModReloader(IHostServices host) : INativeReload
{
    private const string ServiceName = "kiln.native.reload";
    private const uint ServiceVersion = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ReloadInfo
    {
        public uint Size;
        public uint Generation;
        public uint ReloadEnabled;
        public uint ReloadCount;
        public uint AttemptCount;
        public uint RetainedModules;
        public ulong RetainedImageBytes;
        public int LastResult;
        public uint Reserved;
        public fixed byte Id[65];
        public fixed byte LastAnswer[256];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public uint Size;
        public uint Version;
        public delegate* unmanaged[Cdecl]<uint*, int> Count;
        public delegate* unmanaged[Cdecl]<uint, ReloadInfo*, int> Get;
        public delegate* unmanaged[Cdecl]<KilnStr, ReloadInfo*, int> Find;
        public delegate* unmanaged[Cdecl]<KilnStr, int*, byte*, nuint, nuint*, int> Reload;
        public delegate* unmanaged[Cdecl]<uint> PollTriggers;
        public delegate* unmanaged[Cdecl]<uint, KilnStr*, int> TriggerFolder;
    }

    private Table* _table;

    private Table* Service()
    {
        if (_table != null) return _table;
        var table = (Table*)host.Service(ServiceName, ServiceVersion);
        return table != null && table->Version >= ServiceVersion && table->Size >= (uint)sizeof(Table) ? _table = table : null;
    }

    public bool Available => Service() != null;

    internal (string Id, string Folder)[] TriggerFolders()
    {
        var table = Service();
        uint count;
        if (table == null || table->Count == null || table->Get == null || table->TriggerFolder == null ||
            table->Count(&count) != KilnAbi.Ok || count == 0) return [];
        var folders = new List<(string, string)>();
        for (uint i = 0; i < count; ++i)
        {
            var info = new ReloadInfo { Size = (uint)sizeof(ReloadInfo) };
            KilnStr folder = default;
            if (table->Get(i, &info) == KilnAbi.Ok && info.ReloadEnabled != 0 &&
                table->TriggerFolder(i, &folder) == KilnAbi.Ok && folder.Ptr != null && folder.Len != 0)
                folders.Add((Text(info.Id, 65), Encoding.UTF8.GetString(folder.Ptr, checked((int)folder.Len))));
        }
        return [.. folders];
    }

    public NativeReloadEntry? Find(string id)
    {
        var table = Service();
        if (table == null || table->Find == null || string.IsNullOrEmpty(id)) return null;
        var idBytes = Encoding.UTF8.GetBytes(id);
        var info = new ReloadInfo { Size = (uint)sizeof(ReloadInfo) };
        int rc;
        fixed (byte* p = idBytes)
            rc = table->Find(new KilnStr { Ptr = p, Len = (nuint)idBytes.Length }, &info);
        if (rc != KilnAbi.Ok) return null;
        return new NativeReloadEntry(
            Text(info.Id, 65),
            info.Generation,
            info.ReloadEnabled != 0,
            info.ReloadCount,
            info.AttemptCount,
            info.RetainedModules,
            info.RetainedImageBytes,
            (NativeReloadResult)info.LastResult,
            Text(info.LastAnswer, 256));
    }

    public NativeReloadReply Reload(string id)
    {
        var table = Service();
        if (table == null || table->Reload == null || string.IsNullOrEmpty(id))
            return new NativeReloadReply(NativeReloadResult.NotFound, $"mod {id} is not loaded");
        var idBytes = Encoding.UTF8.GetBytes(id);
        var buf = new byte[512];
        int result = (int)NativeReloadResult.NotFound;
        nuint outLen = 0;
        int rc;
        fixed (byte* pId = idBytes)
        fixed (byte* pBuf = buf)
            rc = table->Reload(new KilnStr { Ptr = pId, Len = (nuint)idBytes.Length }, &result, pBuf, (nuint)buf.Length, &outLen);
        if (rc != KilnAbi.Ok)
            return new NativeReloadReply(NativeReloadResult.NotFound, $"native reload failed (error {rc})");
        var answer = Text(buf);
        return new NativeReloadReply((NativeReloadResult)result, answer);
    }

    private static string Text(byte* text, int max)
    {
        var end = new ReadOnlySpan<byte>(text, max).IndexOf((byte)0);
        return Encoding.UTF8.GetString(text, end < 0 ? max : end);
    }

    private static string Text(byte[] buf)
    {
        var end = Array.IndexOf(buf, (byte)0);
        return Encoding.UTF8.GetString(buf, 0, end < 0 ? buf.Length : end);
    }
}
