// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.PlayerBarsTests;

using Kiln;

[Collection(UiSerial.Name)]
public sealed unsafe class ShieldBarsTests : IDisposable
{
    private readonly Func<bool> _server = ShieldBarsRuntime.IsServer;
    private readonly Func<bool> _client = ShieldBarsRuntime.IsGameClient;
    private readonly Func<bool> _joined = ShieldBarsRuntime.IsJoined;
    private readonly Func<uint> _session = ShieldBarsRuntime.ClientSession;

    public ShieldBarsTests()
    {
        ShieldBarsRuntime.ResetForTests();
        ShieldBarsRuntime.IsServer = () => false;
        ShieldBarsRuntime.IsGameClient = () => true;
        ShieldBarsRuntime.IsJoined = () => true;
        ShieldBarsRuntime.ClientSession = () => 1;
    }

    public void Dispose()
    {
        ShieldBarsRuntime.IsServer = _server;
        ShieldBarsRuntime.IsGameClient = _client;
        ShieldBarsRuntime.IsJoined = _joined;
        ShieldBarsRuntime.ClientSession = _session;
        ShieldBarsRuntime.ResetForTests();
    }

    [Fact]
    public void First_snapshot_before_the_ui_tick_belongs_to_the_new_session()
    {
        ShieldBarsRuntime.OnShields(new(1, 1, [(42, 30, 1)]));
        ShieldBarsRuntime.Tick(1);
        Assert.True(ShieldBarsRuntime.TryShown(42, out var amount, out _));
        Assert.Equal(30, amount);
        ShieldBarsRuntime.ClientSession = () => 2;
        ShieldBarsRuntime.Tick(2);
        Assert.False(ShieldBarsRuntime.TryShown(42, out _, out _));
    }

    [Fact]
    public void A_local_shield_does_not_follow_an_entity_id_into_another_world()
    {
        var player = new EntityId(42);
        ShieldBarsRuntime.Tick(1);
        Ui.ShieldBars.Set(player, 30);
        Assert.Equal(30, Ui.ShieldBars.Get(player));

        ShieldBarsRuntime.ClientSession = () => 2;
        ShieldBarsRuntime.OnShields(new(1, 1, [(player.Value, 1, 0xf4eedcff)]));
        Assert.Equal(1, Ui.ShieldBars.Get(player));

        // The new world's first mod update may also arrive before the UI tick.
        ShieldBarsRuntime.ClientSession = () => 3;
        Ui.ShieldBars.Set(player, 10);
        ShieldBarsRuntime.Tick(2);
        Assert.Equal(10, Ui.ShieldBars.Get(player));

        ShieldBarsRuntime.IsServer = () => true;
        ShieldBarsRuntime.IsJoined = () => false;
        ShieldBarsRuntime.SetSource(ShieldBarsRuntime.StatusSource(99), null, player.Value, 30, 0xf4eedcff);
        ShieldBarsRuntime.ClientSession = () => 4;  // hosted client starts after the server's status
        ShieldBarsRuntime.Tick(3);
        Assert.Equal(30, Ui.ShieldBars.Get(player));
    }

    [Fact]
    public void An_unloading_mod_cannot_put_a_shield_back_after_cleanup()
    {
        var mod = HostAccess.CreateContext(new ModInfo("shield-test", "Shield", "1.0.0", Path.GetTempPath()), 42, Path.GetTempPath());
        mod.Retire(); // after Set's first alive check, before the write
        ModContext.CurrentMod = mod;
        try { Assert.Throws<InvalidOperationException>(() => ShieldBarsRuntime.SetSource(ShieldBarsRuntime.SourceOf(mod), mod, 42, 1, 0)); }
        finally { ModContext.CurrentMod = null; }
        Assert.False(ShieldBarsRuntime.TryShown(42, out _, out _));
    }

    [Fact]
    public void At_the_client_limit_a_new_shield_gets_the_slot_freed_in_the_same_update()
    {
        var before = Enumerable.Range(1, ShieldBarsRuntime.MaxEntities).ToDictionary(id => (uint)id, id => (id, 1u));
        var after = new Dictionary<uint, (int, uint)>(before);
        after.Remove(1);
        after.Add(5000, (30, 1));
        foreach (var part in ShieldBarsRuntime.MessagesFor(before.Select(x => (x.Key, x.Value.id, 1u)).ToArray(), 1, 1024))
            ShieldBarsRuntime.OnShields(part);
        Assert.True(ShieldBarsRuntime.TryShown(1, out _, out _));
        var updates = ShieldBarsRuntime.Changes(before, after, full: false);
        Assert.Equal(2, updates.Count);
        foreach (var part in ShieldBarsRuntime.MessagesFor(updates.ToArray(), 0, 16))
            ShieldBarsRuntime.OnShields(part);
        Assert.False(ShieldBarsRuntime.TryShown(1, out _, out _));
        Assert.True(ShieldBarsRuntime.TryShown(5000, out var amount, out _));
        Assert.Equal(30, amount);
    }

    private static readonly HashSet<uint> Drawn = [];
    private static bool _failNext;
    private static bool _failOwn;
    private static (int Amount, uint Rgba) _drawnOwn;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetShield(uint entity, int amount, uint rgba)
    {
        if (_failNext) { _failNext = false; return 1; }
        if (amount <= 0) Drawn.Remove(entity);
        else if (Drawn.Count < 512 || Drawn.Contains(entity)) Drawn.Add(entity);
        else return 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetOwnShield(int amount, uint rgba)
    {
        if (_failOwn) { _failOwn = false; return PlayerBarsNative.Unavailable; }
        _drawnOwn = (amount, rgba);
        return PlayerBarsNative.Ok;
    }

    // A mod that shields creatures and does not clear the shields of those that died fills its source's MaxEntities on a
    // long-running server; every later shield then showed nothing, without a word in the log to say why.
    [Fact]
    public void A_shield_past_the_limit_says_so_in_the_log_once()
    {
        var previous = Backend.Current;
        var backend = new FakeUiTable.Backend();
        Backend.Current = backend;
        try
        {
            const string source = "mod:shields-test:owner";
            for (uint id = 1; id <= ShieldBarsRuntime.MaxEntities + 2; id++) ShieldBarsRuntime.SetSource(source, null, id, 5, 1);
            Assert.False(ShieldBarsRuntime.TryShown(ShieldBarsRuntime.MaxEntities + 1, out _, out _));
            string[] notes;
            lock (backend.Logs) notes = backend.Logs.Where(l => l.Contains("shields-test", StringComparison.Ordinal)).ToArray();
            var note = Assert.Single(notes);
            Assert.Contains($"{ShieldBarsRuntime.MaxEntities}", note);
            Assert.Contains("Clear", note);
        }
        finally { Backend.Current = previous; }
    }

    [Fact]
    public void A_hosts_own_pool_retries_failed_updates_and_clears_before_the_periodic_refresh()
    {
        const uint player = 42, ivory = 0xf4eedcff;
        var source = ShieldBarsRuntime.StatusSource(99);
        ShieldBarsRuntime.IsServer = () => true;
        ShieldBarsRuntime.IsJoined = () => false;
        var table = new PlayerBarsNative.Table { SetShield = &SetShield, SetOwnShield = &SetOwnShield };
        Drawn.Clear();
        _drawnOwn = default;
        _failNext = false;
        _failOwn = true;
        ShieldBarsRuntime.SetSource(source, null, player, 30, ivory);
        ShieldBarsRuntime.OnShields(new(1, 1, [(player, 30, ivory)])); // host ignores its own network copy
        ShieldBarsRuntime.Push(1, player, &table);
        Assert.Equal(0, _drawnOwn.Amount);
        ShieldBarsRuntime.Push(2, player, &table);
        Assert.Equal((30, ivory), _drawnOwn);
        ShieldBarsRuntime.SetSource(source, null, player, 10, ivory);
        ShieldBarsRuntime.Push(3, player, &table);
        Assert.Equal((10, ivory), _drawnOwn);
        _failOwn = true;
        ShieldBarsRuntime.SetSource(source, null, player, 0, 0);
        ShieldBarsRuntime.Push(4, player, &table);
        Assert.Equal(10, _drawnOwn.Amount);
        ShieldBarsRuntime.Push(5, player, &table);
        Assert.Equal(0, _drawnOwn.Amount);
        Assert.Empty(Drawn);
        ShieldBarsRuntime.SetSource(source, null, player, 30, ivory);
        ShieldBarsRuntime.Push(6, player, &table);
        Assert.Equal((30, ivory), _drawnOwn);
        ShieldBarsRuntime.Push(7, 0, &table);
        Assert.Equal(0, _drawnOwn.Amount);
        ShieldBarsRuntime.Push(8, player, &table);
        Assert.Equal((30, ivory), _drawnOwn);
        ShieldBarsRuntime.RemoveSource(source);
        ShieldBarsRuntime.Push(9, player, &table);
        Assert.Equal(0, _drawnOwn.Amount);
    }

    [Fact]
    public void A_late_local_player_gets_the_current_remote_pool_and_retries_a_failed_refresh()
    {
        const uint player = 42, ivory = 0xf4eedcff;
        var table = new PlayerBarsNative.Table { SetShield = &SetShield, SetOwnShield = &SetOwnShield };
        Drawn.Clear();
        _drawnOwn = default;
        _failNext = false;
        _failOwn = true;
        ShieldBarsRuntime.OnShields(new(1, 1, [(player, 30, ivory)]));
        const ulong refresh = ShieldBarsRuntime.RepushSteps;
        ShieldBarsRuntime.Push(refresh, 0, &table, ownReady: false);
        Assert.Contains(player, Drawn);
        Assert.True(_failOwn);  // only overhead enabled, no attempted local write
        _failOwn = false;
        ShieldBarsRuntime.Push(refresh + 1, player, &table);
        Assert.Equal((30, ivory), _drawnOwn);
        _drawnOwn = default;  // native world reset
        _failOwn = true;
        ShieldBarsRuntime.Push(2 * refresh, player, &table);
        Assert.Equal(0, _drawnOwn.Amount);
        ShieldBarsRuntime.Push(2 * refresh + 1, player, &table);
        Assert.Equal((30, ivory), _drawnOwn);
    }

    [Fact]
    public void Overhead_retries_a_failed_refresh_and_clears_when_the_player_spends_the_pool()
    {
        const uint player = 42, ivory = 0xf4eedcff;
        const ulong refresh = ShieldBarsRuntime.RepushSteps;
        var table = new PlayerBarsNative.Table { SetShield = &SetShield, SetOwnShield = &SetOwnShield };
        Drawn.Clear();
        _failNext = false;
        ShieldBarsRuntime.OnShields(new(1, 1, [(player, 30, ivory)]));
        ShieldBarsRuntime.Push(1, 0, &table, ownReady: false);
        Assert.Contains(player, Drawn);
        Drawn.Clear();  // native table cleared before refresh
        _failNext = true;
        ShieldBarsRuntime.Push(refresh, 0, &table, ownReady: false);
        Assert.Empty(Drawn);
        ShieldBarsRuntime.Push(refresh + 1, 0, &table, ownReady: false);
        Assert.Contains(player, Drawn);

        _failNext = true;
        ShieldBarsRuntime.Push(2 * refresh, 0, &table, ownReady: false);
        ShieldBarsRuntime.OnShields(new(1, 0, [(player, 0, 0)]));
        ShieldBarsRuntime.Push(2 * refresh + 1, 0, &table, ownReady: false);
        Assert.Empty(Drawn);
    }

    [Fact]
    public void Native_rotation_frees_the_old_slot_first_and_retries_a_failed_write()
    {
        Drawn.Clear();
        _failNext = false;
        var table = new PlayerBarsNative.Table { SetShield = &SetShield, SetOwnShield = &SetOwnShield };
        for (uint id = 1; id <= 513; id++) ShieldBarsRuntime.SetSource("test", null, id, 20, 1);
        ShieldBarsRuntime.Push(1, 0, &table);
        Assert.Equal(512, Drawn.Count);
        Assert.DoesNotContain(513u, Drawn);
        ShieldBarsRuntime.SetSource("test", null, 1, 0, 0);
        ShieldBarsRuntime.Push(2, 0, &table);
        Assert.Contains(513u, Drawn);
        Assert.DoesNotContain(1u, Drawn);
        _failNext = true;
        ShieldBarsRuntime.SetSource("test", null, 2, 0, 0);
        ShieldBarsRuntime.Push(3, 0, &table);
        Assert.Contains(2u, Drawn);
        ShieldBarsRuntime.Push(4, 0, &table);
        Assert.DoesNotContain(2u, Drawn);
        _failNext = true;
        ShieldBarsRuntime.SetSource("test", null, 514, 10, 1);
        ShieldBarsRuntime.Push(5, 0, &table);
        Assert.DoesNotContain(514u, Drawn);
        ShieldBarsRuntime.Push(6, 0, &table);
        Assert.Contains(514u, Drawn);
    }
}
