// SPDX-License-Identifier: MIT
// ActorAnimations.TimeOf and ScreenTimeOf over a fake of kiln.creatures' two rows: what each native answer reads as, and
// what a mod gets where there is no table, an older one, or another thread. The walk itself is native
// (native/services/creatures/tests/anim_time_test.cpp).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;
using ClipTime = Kiln.GraphNumbersNative.ClipTime;
using TimeTable = Kiln.GraphNumbersNative.TimeTable;

namespace Kiln.PlayerAnimTests;

public sealed unsafe class ActorAnimationTimeTests : IDisposable
{
    private static ClipTime _answer;
    private static int _rc;
    private static readonly List<(bool Screen, uint Entity, uint Size)> Asked = [];
    // one table for the process, as the test kit's rule for fake tables says: whoever looked it up may keep the pointer
    private static readonly TimeTable* _table = (TimeTable*)NativeMemory.AllocZeroed((nuint)sizeof(TimeTable));

    private readonly KilnHarness _kiln = new();
    private readonly ModHandle _mod;
    private readonly Dictionary<string, nint> _tables;

    public ActorAnimationTimeTests()
    {
        _answer = default;
        _rc = 0;
        Asked.Clear();
        _mod = _kiln.Load<ProbeMod>(new ModManifest("clip-time-mod"));
        _kiln.Boot();
        Assert.Equal(632, sizeof(TimeTable));
        Assert.Equal(28, sizeof(ClipTime));
        _table->Header.Size = (uint)sizeof(TimeTable);
        _table->Header.Version = GraphNumbersNative.Version;
        _table->TimeGet = &NativeTime;
        _table->ScreenTimeGet = &NativeScreenTime;
        var backend = typeof(KilnHarness).Assembly.GetType("Kiln.TestKit.KitBackend")!;
        _tables = (Dictionary<string, nint>)backend.GetField("_tables", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(backend.GetProperty("Instance")!.GetValue(null))!;
        _tables[GraphNumbersNative.Service] = (nint)_table;
    }

    public void Dispose()
    {
        _kiln.Dispose();
        _tables.Remove(GraphNumbersNative.Service);
    }

    private static int Fill(bool screen, uint entity, ClipTime* time)
    {
        Asked.Add((screen, entity, time->Size));
        var size = time->Size;
        *time = _answer;
        time->Size = size;
        return _rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeTime(uint entity, ClipTime* time) => Fill(false, entity, time);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeScreenTime(uint entity, ClipTime* time) => Fill(true, entity, time);

    private ActorAnimationTime Time(uint actor = 2048) => _kiln.As(_mod, () => ActorAnimations.TimeOf(new EntityId(actor)));

    private ActorAnimationTime Screen(uint actor = 2048) => _kiln.As(_mod, () => ActorAnimations.ScreenTimeOf(new EntityId(actor)));

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void A_part_reports_seconds_in_the_original_four_second_clip(float second)
    {
        _answer = new ClipTime { Status = 1, Share = second / 4, Length = 4, Flags = 4 };
        Assert.Equal(second, Time().Seconds);
        Assert.Equal(second, Screen().Seconds);
    }

    [Fact]
    public void A_known_time_carries_everything_the_native_side_said()
    {
        _answer = new ClipTime { Status = 1, Share = 0.25f, Length = 2f, State = 0x1490BED7u, Node = 77, Flags = 1 | 4 };
        var t = Time();
        Assert.Equal(new ActorAnimationTime
        {
            Status = ActorAnimationTimeStatus.Known, Share = 0.25f, Length = 2f, Loops = true, State = 0x1490BED7u, Node = 77,
        }, t);
        Assert.True(t.Known);
        Assert.Equal(0.5f, t.Seconds);
        Assert.Equal((false, 2048u, 28u), Assert.Single(Asked));

        // a blend whose length cannot be told still says how far it is; a fade says so
        _answer = new ClipTime { Status = 1, Share = 0.5f, Length = 9f, Flags = 2 };
        t = Time();
        Assert.Equal((true, 0.5f, null, null, false, true), (t.Known, t.Share, t.Length, t.Seconds, t.Loops, t.Fading));
    }

    [Theory]
    [InlineData(2u, ActorAnimationTimeStatus.NoCreature)]
    [InlineData(3u, ActorAnimationTimeStatus.NoGraph)]
    [InlineData(4u, ActorAnimationTimeStatus.NotRunYet)]
    [InlineData(5u, ActorAnimationTimeStatus.NoClip)]
    [InlineData(6u, ActorAnimationTimeStatus.InsideStep)]
    [InlineData(7u, ActorAnimationTimeStatus.Unreadable)]
    [InlineData(8u, ActorAnimationTimeStatus.Unavailable)]
    [InlineData(99u, ActorAnimationTimeStatus.Unavailable)]  // a status this Kiln.Api does not know
    public void Every_reason_reaches_the_mod(uint status, ActorAnimationTimeStatus expected)
    {
        _answer = new ClipTime { Status = status, State = 5 };
        var t = Time();
        Assert.Equal(expected, t.Status);
        Assert.False(t.Known);
        Assert.Null(t.Seconds);
        Assert.Equal(expected, Screen().Status);
    }

    [Fact]
    public void The_screen_has_its_own_row()
    {
        _answer = new ClipTime { Status = 1, Share = 0.75f, Length = 1f, Flags = 4 };
        var t = Screen(12);
        Assert.Equal((0.75f, false, 0.75f), (t.Share, t.Loops, t.Seconds));
        Assert.Equal((true, 12u, 28u), Assert.Single(Asked));
    }

    [Fact]
    public void No_entity_is_no_creature_and_asks_nothing()
    {
        Assert.Equal(ActorAnimationTimeStatus.NoCreature, _kiln.As(_mod, () => ActorAnimations.TimeOf(EntityId.None)).Status);
        Assert.Equal(ActorAnimationTimeStatus.NoCreature, _kiln.As(_mod, () => ActorAnimations.ScreenTimeOf(EntityId.None)).Status);
        Assert.Empty(Asked);
    }

    [Fact]
    public void Another_thread_throws_and_a_refused_call_is_unavailable()
    {
        _rc = GraphNumbersNative.WrongThread;
        Assert.Contains("client's main thread", Assert.Throws<InvalidOperationException>(() => Screen()).Message);
        Assert.Contains("tick thread", Assert.Throws<InvalidOperationException>(() => Time()).Message);
        _rc = GraphNumbersNative.Unavailable;
        Assert.Equal(ActorAnimationTimeStatus.Unavailable, Time().Status);
        Assert.Equal(ActorAnimationTimeStatus.Unavailable, Screen().Status);
    }

    [Fact]
    public void An_older_or_absent_service_is_unavailable()
    {
        _table->Header.Size = 616;  // kiln.creatures before these rows
        Assert.Equal(ActorAnimationTimeStatus.Unavailable, Time().Status);
        Assert.Equal(ActorAnimationTimeStatus.Unavailable, Screen().Status);
        _tables.Remove(GraphNumbersNative.Service);
        Assert.Equal(ActorAnimationTimeStatus.Unavailable, Time().Status);
        Assert.Empty(Asked);
    }
}
