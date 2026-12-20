// SPDX-License-Identifier: MIT
// localUi.provider on the Gate (v1-gate-local): kiln.ui.values asks Kiln.Ui to dispose a mod's own provider registration,
// through kiln.internal.ui.values.host v1 (native/core/src/ui_values_host.h; the managed host's view only, never a public
// table). Kiln.Ui binds its disposer once per process, at its first accepted provider. The core calls it at the client's
// Gate turn with none of its locks held, after it found the handle live and the requester's. The disposer looks the handle
// up in the bridges' own records (UiValueBridge, UiTooltipNative, UiTooltipBridge: Reg.Handle, Reg.Public, Reg.Mod), never in
// a second store, checks the registration's mod is the requester and disposes it as the mod's own Dispose does: the bridge
// drops its record, kiln.ui.values removes the provider, ProviderChanged says Removed once. Handles of anything else (an
// observer, a tint, a chest button, a native plugin's own registration) are not Kiln.Ui's to dispose: 0, nothing done.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class UiGateRemoval
{
    internal const string Service = "kiln.internal.ui.values.host";
    internal const uint Version = 1;

    // the answers ui_values_host.h names
    internal const int Disposed = 1, NoneHere = 0, AnotherMod = 2, Threw = -1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct HostTable
    {
        public uint Size;  // exact: sizeof(HostTable) (16)
        public uint Version;  // exact: 1
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<ulong, ulong, void*, int>, void*, int> BindGateDisposer;
    }

    private static int _bound;  // 1 once the core took (or for good refused) the disposer

    /// <summary>Binds the disposer through kiln.internal.ui.values.host, once per process (a provider's first acceptance;
    /// cheap afterwards). A table that is not there (a server, safe idle, an older core) is asked again at the next one.</summary>
    internal static void EnsureBound()
    {
        if (Volatile.Read(ref _bound) != 0) return;
        var t = (HostTable*)Backend.Current.Service(Service, Version);
        if (t == null || t->Size != (uint)sizeof(HostTable) || t->Version != Version || t->BindGateDisposer == null) return;
        if (Interlocked.CompareExchange(ref _bound, 1, 0) != 0) return;
        var rc = t->BindGateDisposer(&Dispose, null);
        if (rc != 0) Backend.Current.Log(0, LogLevel.Warn, $"ui.values: kiln.internal.ui.values.host refused Kiln.Ui's Gate disposer ({rc})");
    }

    // Callback ids are local to each bridge. The public registration carries the process-wide
    // native handle and is published only after acceptance. Enumerate without copying or locking all buckets.
    internal static UiValueBridge.Reg? Find(ConcurrentDictionary<long, UiValueBridge.Reg> regs, ulong handle)
    {
        if (handle == 0) return null;
        foreach (var (_, reg) in regs)
            if (reg.Public?.Handle == handle) return reg;
        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Dispose(ulong requester, ulong handle, void* user) => DisposeFor(requester, handle);

    /// <summary>The requester's registration of <paramref name="handle"/> disposed as its own Dispose does: 1; none of
    /// Kiln.Ui's: 0; another mod's: 2 (nothing done); its disposal threw: -1 (logged). Never throws.</summary>
    internal static int DisposeFor(ulong requester, ulong handle)
    {
        try
        {
            var reg = UiValueBridge.GateFind(handle) ?? UiTooltipNative.GateFind(handle) ?? UiTooltipBridge.GateFind(handle);
            if (reg?.Public is not { } registration) return NoneHere;
            if (UiValueBridge.OwnerOf(reg.Mod) != requester) return AnotherMod;
            registration.Dispose();
            return Disposed;
        }
        catch (Exception e)
        {
            try { Backend.Current.Log(0, LogLevel.Error, $"ui.values: a Gate removal of provider {handle} threw: {e}"); } catch { }
            return Threw;
        }
    }

    internal static void ResetForTests() => Volatile.Write(ref _bound, 0);
}
