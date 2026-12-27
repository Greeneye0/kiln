// SPDX-License-Identifier: MIT
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ScreenEndTests : FakeTableTest
{
    private static uint _stopped;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Stop(uint handle, int immediate)
    {
        _stopped = immediate == 1 ? handle : 0;
        return 0;
    }

    [Fact]
    public void The_hosts_endless_fade_stops_with_the_server()
    {
        var t = Alloc<ScreenNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(ScreenNative.Table), Version = ScreenNative.Version };
        t->Stop = &Stop;
        Backend.Tables[ScreenNative.Name] = (nint)t;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var table = typeof(ScreenNative).GetField("_table", flags)!;
        var previous = table.GetValue(null);
        var tokens = (IDictionary)typeof(ScreenRelay).GetField("Tokens", flags)!.GetValue(null)!;
        var type = tokens.GetType().GetGenericArguments()[1];
        var sent = Activator.CreateInstance(type, new object?[] { null, null, 1f })!;
        type.GetField("Host")!.SetValue(sent, new ScreenHandle(123));
        const uint token = ScreenRelay.RemoteBit | 123;
        try
        {
            _stopped = 0;
            table.SetValue(null, null);
            tokens.Add(token, sent);
            Assert.True(ScreenRelay.IsPlaying(token));
            ScreenRelay.OnServerStopping();
            Assert.Equal(123u, _stopped);
            Assert.False(ScreenRelay.IsPlaying(token));
        }
        finally
        {
            tokens.Remove(token);
            table.SetValue(null, previous);
        }
    }
}
