// SPDX-License-Identifier: MIT
// Enemies near a player (PlayerStates.EnemiesNear, Player.EnemiesNearby, PlayerEnemiesNearbyEvent; since 1.0): what the
// native answers become, and that nothing looks at the world without a listener. Which creatures count is native
// (native/services/players/tests/near_enemies_test.cpp).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.PlayerTests;

[Collection("gear visibility")]
public sealed unsafe class PlayerEnemiesTests : IDisposable
{
    private sealed class TickBackend : IKilnBackend
    {
        public Dictionary<string, nint> Tables { get; } = new(StringComparer.Ordinal);
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Tables.TryGetValue(name, out var p) ? p : 0;
    }

    private static readonly List<(uint Player, double Reach, uint Capacity)> Calls = [];
    private static PlayerEnemiesRuntime.Row[] _rows = [];
    private static int _result;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EnemiesNear(uint player, double reach, PlayerEnemiesRuntime.Row* rows, uint capacity, uint* count)
    {
        Calls.Add((player, reach, capacity));
        *count = 0;
        if (_result != 0) return _result;
        *count = (uint)_rows.Length;
        for (var i = 0; i < _rows.Length && i < capacity; i++) rows[i] = _rows[i];
        return _rows.Length > capacity ? PlayerStates.Native.BufferTooSmall : 0;
    }

    private readonly IKilnBackend _saved = Backend.Current;
    private readonly Func<IReadOnlyList<Player>> _roster = EnemiesNearbyWatch.Roster;
    private readonly Func<EntityId, IReadOnlyList<NearbyEnemy>?> _look = EnemiesNearbyWatch.Look;
    private readonly TickBackend _tick = new();
    private readonly PlayerEnemiesRuntime.NativeTable* _table =
        (PlayerEnemiesRuntime.NativeTable*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerEnemiesRuntime.NativeTable));
    private static readonly Player Ann = new() { Entity = new EntityId(2) }, Ben = new() { Entity = new EntityId(3) };

    public PlayerEnemiesTests()
    {
        Backend.Current = _tick;
        Calls.Clear();
        (_rows, _result) = ([], 0);
        _table->EnemiesNear = &EnemiesNear;
        Size = (uint)sizeof(PlayerEnemiesRuntime.NativeTable);
        _tick.Tables["kiln.playerstate"] = (nint)_table;
    }

    public void Dispose()
    {
        (EnemiesNearbyWatch.Roster, EnemiesNearbyWatch.Look) = (_roster, _look);
        EnemiesNearbyWatch.Pump(0);  // nobody listens any more: it forgets
        Backend.Current = _saved;
        NativeMemory.Free(_table);
    }

    private uint Size { set => _table->Updraft.AutoCollect.Release.Gear.Base.Header.Size = value; }

    private static PlayerEnemiesRuntime.Row Row(uint e, double distance) => new() { Entity = e, Faction = 3, X = distance, Y = 1, Z = 2, Distance = distance };

    [Fact]
    public void The_enemies_come_nearest_first_with_place_and_distance()
    {
        _rows = [Row(900, 12), Row(901, 3), Row(902, 7)];
        var near = PlayerStates.EnemiesNear(Ann.Entity)!;
        Assert.Equal([901u, 902u, 900u], near.Select(e => e.Entity.Value));
        Assert.Equal(new NearbyEnemy(new EntityId(901), new WorldPosition(3, 1, 2), 3), near[0]);
        Assert.Equal(3, Ann.EnemiesNear(35)!.Count);
        Assert.True(Ann.EnemiesNearby);
        Assert.Equal([(2u, 20d), (2u, 35d), (2u, 20d)], Calls.Select(c => (c.Player, c.Reach)));
    }

    [Fact]
    public void A_crowd_that_does_not_fit_is_asked_for_again()
    {
        _rows = [.. Enumerable.Range(0, 100).Select(i => Row(1000u + (uint)i, 100 - i))];
        Assert.Equal(100, Ann.EnemiesNear()!.Count);
        Assert.Equal(2, Calls.Count);
    }

    [Fact]
    public void Nobody_near_is_an_answer_and_unknown_is_not()
    {
        Assert.Empty(Ann.EnemiesNear()!);
        Assert.False(Ann.EnemiesNearby);
        foreach (var rc in new[] { PlayerStates.Native.NotFound, PlayerStates.Native.Unavailable, PlayerStates.Native.WrongThread })
        {
            _result = rc;
            Assert.Null(Ann.EnemiesNear());
            Assert.Null(Ann.EnemiesNearby);
        }
        _result = 0;
        Assert.Null(PlayerStates.EnemiesNear(EntityId.None));
        Size = (uint)sizeof(PlayerUpdraftRuntime.NativeTable);  // an older kiln-players.dll
        Assert.Null(Ann.EnemiesNear());
        Assert.Null(Ann.EnemiesNearby);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void A_reach_that_is_no_distance_is_refused(double reach)
    {
        Assert.Throws<ArgumentException>(() => PlayerStates.EnemiesNear(Ann.Entity, reach));
        Assert.Empty(Calls);
    }

    [Fact]
    public void Without_a_listener_nothing_is_looked_at()
    {
        var asked = 0;
        EnemiesNearbyWatch.Roster = () => { asked++; return [Ann]; };
        EnemiesNearbyWatch.Look = _ => { asked++; return []; };
        for (var now = 1000L; now < 5000; now += 33) EnemiesNearbyWatch.Pump(now);
        Assert.Equal(0, asked);

        var sub = Events.On<PlayerEnemiesNearbyEvent>(_ => { });
        EnemiesNearbyWatch.Pump(6000);
        Assert.Equal(2, asked);
        sub.Dispose();
        for (var now = 7000L; now < 9000; now += 33) EnemiesNearbyWatch.Pump(now);
        Assert.Equal(2, asked);
    }

    [Fact]
    public void The_event_comes_when_the_first_one_is_near_and_when_the_last_one_is_gone()
    {
        NearbyEnemy a = new(new EntityId(900), default, 5), b = new(new EntityId(901), default, 9);
        IReadOnlyList<NearbyEnemy>? now = [];
        EnemiesNearbyWatch.Roster = () => [Ann];
        EnemiesNearbyWatch.Look = _ => now;
        var seen = new List<(uint Player, bool Nearby, int Count)>();
        using var sub = Events.On<PlayerEnemiesNearbyEvent>(e => seen.Add((e.Player.Entity.Value, e.Nearby, e.Enemies.Count)));
        var ms = 1000L;
        void Then(IReadOnlyList<NearbyEnemy>? list) { now = list; EnemiesNearbyWatch.Pump(ms += 500); }

        Then([]);         // the first look only learns
        Assert.Empty(seen);
        Then([a]);
        Then([a, b]);     // still near
        Then(null);       // not known: nothing said
        Then([b]);
        Then([]);
        Then([]);
        Assert.Equal([(2u, true, 1), (2u, false, 0)], seen);
    }

    [Fact]
    public void Each_player_is_looked_at_twice_a_second_one_a_step_and_who_left_is_forgotten()
    {
        IReadOnlyList<Player> here = [Ann, Ben];
        var looked = new List<(long Ms, uint Player)>();
        long ms = 0;
        EnemiesNearbyWatch.Roster = () => here;
        EnemiesNearbyWatch.Look = e => { looked.Add((ms, e.Value)); return []; };
        using var sub = Events.On<PlayerEnemiesNearbyEvent>(_ => { });
        for (ms = 10_000; ms < 12_000; ms += 20) EnemiesNearbyWatch.Pump(ms);
        Assert.Equal(looked.Count, looked.Select(l => l.Ms).Distinct().Count());
        Assert.Equal(4, looked.Count(l => l.Player == 2));
        Assert.Equal(4, looked.Count(l => l.Player == 3));
        here = [Ben];
        looked.Clear();
        for (ms = 13_000; ms < 14_000; ms += 20) EnemiesNearbyWatch.Pump(ms);
        Assert.DoesNotContain(looked, l => l.Player == 2);
    }
}
