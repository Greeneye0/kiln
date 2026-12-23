// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>The handler that starts the service of a pack section nothing registered yet (GameDataSectionStarter). Until
/// 0.2.0-dev.33.29 it asked for the whole of kiln.gamedata's status to read the "waiting" list: a walk of the store and
/// every clone's definition, 12 ms and 146 KB of a server step every 500 steps.</summary>
public sealed unsafe class GameDataSectionStarterTests : FakeTableTest
{
    private static int _statusCalls, _waitingCalls;
    private static string _waiting = "[]";

    public GameDataSectionStarterTests()
    {
        _statusCalls = _waitingCalls = 0;
        _waiting = "[]";
        var t = Alloc<GameDataNative.WaitingTable>();
        t->V1Creatures.V1Buffs.V1.Header = new ServiceHeader { Size = (uint)sizeof(GameDataNative.WaitingTable), Version = GameDataNative.Version };
        t->V1Creatures.V1Buffs.V1.Status = &FakeStatus;
        t->Waiting = &FakeWaiting;
        Serve(GameDataNative.Service, &t->V1Creatures.V1Buffs.V1, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);
        Tried.Clear();
    }

    public override void Dispose()
    {
        Tried.Clear();
        base.Dispose();
    }

    private static HashSet<string> Tried =>
        (HashSet<string>)typeof(GameDataSectionStarter).GetField("Tried", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(byte* buf, nuint cap, nuint* len)
    {
        _statusCalls++;
        return Copy($"{{\"ready\":true,\"waiting\":{_waiting}}}", buf, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWaiting(byte* buf, nuint cap, nuint* len)
    {
        _waitingCalls++;
        return Copy(_waiting, buf, cap, len);
    }

    // as the native copy_out, without allocating: the cost test counts this thread's bytes
    private static int Copy(string json, byte* buf, nuint cap, nuint* len)
    {
        var n = Encoding.UTF8.GetByteCount(json);
        *len = (nuint)n;
        if ((nuint)n >= cap) return ContentNative.BufferTooSmall;
        Encoding.UTF8.GetBytes(json, new Span<byte>(buf, n));
        buf[n] = 0;
        return 0;
    }

    // the steps the handler looks at (every 50th; none of them is one of its blocks/ polls)
    private static void Looks(int count)
    {
        for (var i = 0; i < count; i++) GameDataSectionStarter.Tick((ulong)(2000 + i * 50 + 13));
    }

    [Fact]
    public void A_look_with_nothing_waiting_reads_the_list_alone_and_allocates_nothing()
    {
        Assert.Equal(176, sizeof(GameDataNative.WaitingTable));
        Looks(5);  // the first call's own setup
        _waitingCalls = _statusCalls = 0;
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        Looks(200);
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        Assert.Equal(200, _waitingCalls);
        Assert.Equal(0, _statusCalls);
        Assert.InRange(bytes, 0, 200 * 8);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(80)]  // a list longer than the buffer on the stack
    public void A_waiting_section_starts_its_service_once(int names)
    {
        _waiting = "[" + string.Concat(Enumerable.Range(1, names - 1).Select(i => $"\"another-mods-section-{i}\",")) + "\"structures\"]";
        Looks(3);
        Assert.Contains("structures", Tried);
        Assert.Single(Backend.Lines, l => l.Contains("for the waiting pack section \"structures\"", StringComparison.Ordinal));
        Assert.Equal(0, _statusCalls);
    }
}
