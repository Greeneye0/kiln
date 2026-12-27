// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.PlayerTests;

/// <summary>Verifies PlayerStates buff readers across stock (0..40) and expanded (41..150) slot counts.</summary>
public sealed unsafe class PlayerStateBuffsTests : IDisposable
{
    private const long Sec = 1_000_000_000;
    private const long FakeNow = 500 * Sec;

    private static PlayerStates.Native.Buff[] s_rows = [];
    private static int s_overrideRc = PlayerStates.Native.Ok;
    private static int s_getBuffsCalls;

    private sealed class FakeBackend : IKilnBackend
    {
        public Dictionary<string, nint> Tables { get; } = new(StringComparer.Ordinal);
        public string Version => "test";
        public bool IsTickThread => true;
        public bool OnServerWorldThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Tables.TryGetValue(name, out var p) ? p : 0;
    }

    private readonly IKilnBackend _savedBackend = Backend.Current;
    private readonly FakeBackend _backend = new();

    public PlayerStateBuffsTests()
    {
        s_rows = [];
        s_overrideRc = PlayerStates.Native.Ok;
        s_getBuffsCalls = 0;
        Backend.Current = _backend;
        PlayerStateTestTable.ResetCaches();
    }

    public void Dispose()
    {
        PlayerStateTestTable.ResetCaches();
        Backend.Current = _savedBackend;
        s_rows = [];
        s_overrideRc = PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeScan(uint* entities, uint count, uint want, PlayerStates.Native.Snapshot* outSnap)
    {
        if (entities == null || outSnap == null || count == 0) return 1;
        for (uint i = 0; i < count; i++)
        {
            outSnap[i].Entity = entities[i];
            outSnap[i].World = 0;  // server
            outSnap[i].ServerTime = FakeNow;
        }
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetBuffs(uint entity, PlayerStates.Native.Buff* outBuf, uint capacity, uint* count)
    {
        s_getBuffsCalls++;
        if (count == null) return 1;
        *count = 0;
        if (s_overrideRc != PlayerStates.Native.Ok) return s_overrideRc;
        var rows = s_rows;
        *count = (uint)rows.Length;
        if (outBuf != null)
        {
            var copy = Math.Min((int)capacity, rows.Length);
            for (var i = 0; i < copy; i++) outBuf[i] = rows[i];
            if ((uint)rows.Length > capacity) return PlayerStates.Native.BufferTooSmall;
        }
        return PlayerStates.Native.Ok;
    }

    private static PlayerStates.Native.Buff[] MakeRows(int count)
    {
        var arr = new PlayerStates.Native.Buff[count];
        for (var i = 0; i < count; i++)
        {
            uint slot = i < 4 ? 0u : i < 132 ? 1u : i < 148 ? 2u : i == 148 ? 3u : 4u;
            arr[i] = new PlayerStates.Native.Buff
            {
                Id = 0x1000u + (uint)i,
                Entity = 5000u + (uint)i,
                Slot = slot,
                Cleansed = 0,
                LifeNs = 100 * Sec,
                EndNs = FakeNow + (i + 1) * Sec,
                Level = (uint)(1 + (i % 5)),
                Reserved = (uint)i,
            };
        }
        return arr;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(40)]
    [InlineData(41)]
    [InlineData(128)]
    [InlineData(150)]
    public void BuffsOf_and_BuffEntityOf_read_past_40_rows(int rowCount)
    {
        var table = new PlayerStates.Native.Table
        {
            Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(PlayerStates.Native.Table) },
            GetStatus = &PlayerStateTestTable.GetStatus,
            Scan = &FakeScan,
            GetBuffs = &FakeGetBuffs,
        };
        _backend.Tables["kiln.playerstate"] = (nint)(&table);
        PlayerStateTestTable.ResetCaches();

        s_rows = MakeRows(rowCount);
        s_getBuffsCalls = 0;

        var list = PlayerStates.BuffsOf(new EntityId(7));
        Assert.Equal(rowCount, list.Count);
        Assert.Equal(rowCount > 40 ? 2 : 1, s_getBuffsCalls);

        if (rowCount > 0)
        {
            Assert.Equal(0x1000u, list[0].Id);
            Assert.Equal(TimeSpan.FromSeconds(1), list[0].Remaining);
            var last = list[^1];
            Assert.Equal(0x1000u + (uint)(rowCount - 1), last.Id);
            Assert.Equal(TimeSpan.FromSeconds(rowCount), last.Remaining);

            // Last row (including past slot 40) is found by BuffEntityOf without throwing.
            var lastEntity = PlayerStates.BuffEntityOf(new EntityId(7), last.Id);
            Assert.Equal(new EntityId(5000u + (uint)(rowCount - 1)), lastEntity);
            // Missing buff returns EntityId.None.
            Assert.Equal(EntityId.None, PlayerStates.BuffEntityOf(new EntityId(7), 0xdeadbeef));
        }

        // ReadBuffSlots into a 150-row span reads every row in one call.
        Span<PlayerStates.Native.Buff> raw = new PlayerStates.Native.Buff[150];
        var got = PlayerStates.ReadBuffSlots(new EntityId(7), raw);
        Assert.Equal(rowCount, got);
        if (rowCount > 0) Assert.Equal(0x1000u + (uint)(rowCount - 1), raw[rowCount - 1].Id);
    }

    [Fact]
    public void BuffEntityOf_and_BuffsOf_handle_not_found_and_unavailable()
    {
        var table = new PlayerStates.Native.Table
        {
            Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(PlayerStates.Native.Table) },
            GetStatus = &PlayerStateTestTable.GetStatus,
            Scan = &FakeScan,
            GetBuffs = &FakeGetBuffs,
        };
        _backend.Tables["kiln.playerstate"] = (nint)(&table);
        PlayerStateTestTable.ResetCaches();

        s_overrideRc = PlayerStates.Native.NotFound;
        Assert.Empty(PlayerStates.BuffsOf(new EntityId(7)));
        Assert.Equal(EntityId.None, PlayerStates.BuffEntityOf(new EntityId(7), 0x1000));

        s_overrideRc = PlayerStates.Native.Unavailable;
        Assert.Empty(PlayerStates.BuffsOf(new EntityId(7)));
        Assert.Throws<InvalidOperationException>(() => PlayerStates.BuffEntityOf(new EntityId(7), 0x1000));
    }
}
