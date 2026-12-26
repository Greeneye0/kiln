// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.Host;

/// <summary>
/// Work of Kiln.Host's own that waits until kiln-core has loaded the DLLs of <c>kiln/chain.ini</c> <c>[late]</c>
/// (kiln.internal.boot's after_late, native/core/src/boot_internal.h). They are other authors' loaders, which look through every
/// DLL of the process, .NET's too, and replace calls in them while they start: nothing of Kiln's starts beside that. Without such a
/// DLL the core refuses, and the work runs at once, where it always ran.
/// </summary>
internal static unsafe class LatePhase
{
    /// <summary>kiln.internal.boot's table up to after_late.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct BootInternalLateApi
    {
        public uint Size, Version;
        public void* BootId, CopyWorld;
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<void*, void>, void*, int> AfterLate;
    }

    private static Action? _work;
    private static Action<LogLevel, string>? _log;

    /// <summary>Runs <paramref name="work"/> after the late DLLs, or now when there are none (or the core is an older one).
    /// Returns whether it waits.</summary>
    public static bool Run(nint table, Action work, Action<LogLevel, string> log)
    {
        var t = (BootInternalLateApi*)table;
        if (t != null && t->Version >= 1 && t->Size >= (uint)sizeof(BootInternalLateApi) && t->AfterLate != null)
        {
            _work = work;
            _log = log;
            if (t->AfterLate(&Loaded, null) == KilnAbi.Ok) return true;
            _work = null;
        }
        work();
        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Loaded(void* user)
    {
        try
        {
            Interlocked.Exchange(ref _work, null)?.Invoke();
        }
        catch (Exception e)
        {
            _log?.Invoke(LogLevel.Warn, $"after the late DLLs: {e.GetType().Name}: {e.Message}");
        }
    }
}
