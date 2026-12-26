// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The last client step's clock and the active local request, in hours from midnight. Since 1.0.</summary>
[ClientOnly]
public sealed class LocalTimeState
{
    internal LocalTimeState(double shown, double truth, double? wanted, bool own, bool catchingUp)
        => (ShownHours, TrueHours, WantedHours, IsMine, CatchingUp) = (shown, truth, wanted, own, catchingUp);

    /// <summary>The time the game shows here.</summary>
    public double ShownHours { get; }
    /// <summary>The time the client's clock would show from the server's latest sync without a hold.</summary>
    public double TrueHours { get; }
    /// <summary>The newest request, or null during catch-up and when no mod has a hold.</summary>
    public double? WantedHours { get; }
    /// <summary>Whether the calling mod holds the newest request.</summary>
    public bool IsMine { get; }
    /// <summary>The display is advancing to the true time after the last hold ended.</summary>
    public bool CatchingUp { get; }
}

/// <summary>A local clock hold. Ends on disposal, replacement by the same mod, unload or world exit. Since 1.0.</summary>
[ClientOnly]
public sealed class LocalTimeLease : IDisposable
{
    private readonly ulong _owner;
    private ulong _lease;
    internal LocalTimeLease(ulong owner, ulong lease) => (_owner, _lease) = (owner, lease);

    /// <summary>Release just this request. A newer request by the same mod stays in force.</summary>
    [AnyThread]
    public void Dispose()
    {
        var id = Interlocked.Exchange(ref _lease, 0);
        if (id != 0) Time.DropLocal(_owner, id);
    }
}

public static unsafe partial class Time
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LocalNative
    {
        public uint Size, CatchingUp;
        public double Shown, Truth, Wanted;
        public ulong Holder, Lease;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TableV7
    {
        public TableV5 V5;
        public nint ClientWeather;
        public delegate* unmanaged[Cdecl]<ulong, double, ulong*, int> SetLocal;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> ClearLocal;
        public delegate* unmanaged[Cdecl]<LocalNative*, int> GetLocal;
    }

    private static TableV7* T7 => T != null && T->Header.Size >= sizeof(TableV7) ? (TableV7*)T : null;

    /// <summary>Hold this client's displayed hour from 0 up to but excluding 24. The newest mod wins. A release
    /// reveals the previous mod's request, or advances smoothly to the game's clock. Null without a running client
    /// clock, on an older Kiln or on an invalid request. Does not set the server clock. Since 1.0.</summary>
    [ClientOnly, AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static LocalTimeLease? SetLocal(double hour)
    {
        if (!double.IsFinite(hour) || hour < 0 || hour >= 24 ||
            !ModContext.TryCaller("Time.SetLocal", Assembly.GetCallingAssembly(), out var mod) || mod is null) return null;
        var t = T7;
        ulong id = 0;
        if (t == null || t->SetLocal == null || t->ClearLocal == null ||
            t->SetLocal(mod.Owner, hour, &id) != Ok || id == 0) return null;
        return new LocalTimeLease(mod.Owner, id);
    }

    internal static void DropLocal(ulong owner, ulong lease)
    {
        var t = T7;
        if (t != null && t->ClearLocal != null) _ = t->ClearLocal(owner, lease);
    }

    /// <summary>The shown and true client clocks, or null without a sample of the current world. Since 1.0.</summary>
    [ClientOnly, AnyThread]
    public static LocalTimeState? Local
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        get
        {
            if (!ModContext.TryCaller("Time.Local", Assembly.GetCallingAssembly(), out var mod)) return null;
            var t = T7;
            LocalNative s = new() { Size = (uint)sizeof(LocalNative) };
            if (t == null || t->GetLocal == null || t->GetLocal(&s) != Ok) return null;
            return new(s.Shown, s.Truth, s.Holder == 0 ? null : s.Wanted, s.Holder != 0 && mod?.Owner == s.Holder, s.CatchingUp != 0);
        }
    }
}
