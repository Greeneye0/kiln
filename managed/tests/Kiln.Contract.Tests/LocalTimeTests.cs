// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class LocalTimeTests : FakeTableTest
{
    private static int _sets, _clears;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Set(ulong owner, double hour, ulong* lease)
    {
        ++_sets;
        *lease = 100;
        return owner == 77 && hour == 12.5 ? 0 : 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clear(ulong owner, ulong lease)
    {
        if (owner == 77 && lease == 100) ++_clears;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(byte* s)
    {
        if (*(uint*)s != 48) return 1;
        *(double*)(s + 8) = 12.5;
        *(double*)(s + 16) = 22.25;
        *(double*)(s + 24) = 12.5;
        *(ulong*)(s + 32) = 77;
        *(ulong*)(s + 40) = 100;
        return 0;
    }

    [Fact]
    public void Local_time_uses_the_client_slots_and_disposes_one_lease_once()
    {
        _sets = _clears = 0;
        var t = (byte*)NativeMemory.AllocZeroed(200);
        var f = typeof(Time).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Time), "_table", Pointer.Box(t, f.FieldType));
        *(ServiceHeader*)t = new ServiceHeader { Size = 176, Version = 6 };
        *(delegate* unmanaged[Cdecl]<ulong, double, ulong*, int>*)(t + 176) = &Set;
        *(delegate* unmanaged[Cdecl]<ulong, ulong, int>*)(t + 184) = &Clear;
        *(delegate* unmanaged[Cdecl]<byte*, int>*)(t + 192) = &Read;
        Assert.Null(Time.SetLocal(12.5));
        Assert.Null(Time.Local);
        *(ServiceHeader*)t = new ServiceHeader { Size = 200, Version = 7 };
        Assert.Null(Time.SetLocal(double.PositiveInfinity));
        Assert.Null(Time.SetLocal(24));
        var lease = Time.SetLocal(12.5);
        Assert.NotNull(lease);
        var clock = Time.Local;
        Assert.NotNull(clock);
        Assert.True(clock.IsMine);
        Assert.Equal(12.5, clock.ShownHours);
        Assert.Equal(12.5, clock.WantedHours);
        Assert.Equal(22.25, clock.TrueHours);
        lease.Dispose();
        lease.Dispose();
        Mod.Retire();
        Assert.Null(Time.SetLocal(12.5));
        Assert.Null(Time.Local);
        Assert.Equal((1, 1), (_sets, _clears));
    }
}
