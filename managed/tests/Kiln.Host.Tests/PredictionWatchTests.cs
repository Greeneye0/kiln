// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>The local player out of the game's prediction (PredictionWatch.cs): when kiln.log says so, and when it keeps
/// quiet. The session rates are the owner's, per minute of tick-stats.jsonl on 2026-12-22 (rollbacks/s = the prediction
/// line's rate - clock_rate): one session whose player fell out about 14:58, and two smooth ones.</summary>
public sealed class PredictionWatchTests
{
    private static readonly DateTime Start = new(2026, 12, 22, 14, 57, 0);

    private readonly PredictionHistory _history = new();
    private readonly List<PredictionRule.Line> _lines = [];
    private readonly PredictionRule _rule;
    private DateTime _end = Start;

    public PredictionWatchTests() => _rule = new PredictionRule(_history);

    // `checks` checks of 5 s each with these rates
    private void Feed(int checks, double steps, double rollbacks, double server = 60, bool client = true, bool quiet = false,
        float gapMs = 0, float gapAgeMs = 0)
    {
        for (var i = 0; i < checks; i++)
        {
            _end = _end.AddSeconds(5);
            if (_rule.Step(new(_end, 5, steps, rollbacks, server, client, quiet, gapMs, gapAgeMs)) is { } line) _lines.Add(line);
        }
    }

    private void Lost(int checks) => Feed(checks, 60, 0.1);
    private void Healthy(int checks) => Feed(checks, 110, 48);

    [Fact]
    public void A_healthy_session_says_nothing()
    {
        Healthy(200);
        Assert.Empty(_lines);
    }

    [Fact]
    public void Ten_bad_seconds_say_nothing()
    {
        Lost(2);
        Healthy(3);
        Lost(2);
        Assert.Empty(_lines);
    }

    [Fact]
    public void Fifteen_bad_seconds_say_it_once_with_what_happened_before()
    {
        _history.Note(HistoryKind.Ride, "began", new DateTime(2026, 12, 22, 14, 57, 14));
        _history.Note(HistoryKind.Autosave, null, new DateTime(2026, 12, 22, 14, 58, 18));
        _end = new DateTime(2026, 12, 22, 14, 58, 20);
        Feed(1, 60, 0.1, server: 47.1, gapMs: 105, gapAgeMs: 18_000);
        // what happens after the first bad check is not "before it"
        _history.Note(HistoryKind.Autosave, null, new DateTime(2026, 12, 22, 14, 58, 48));
        Feed(2, 60, 0.1, server: 55);
        var line = Assert.Single(_lines);
        Assert.True(line.Warning);
        Assert.Equal(
            "prediction: the local player seems to be out of the game's prediction since 14:58:20 (60.0 steps/s, 0.1 rollbacks/s; " +
            "healthy is 40 or more). Movement may jitter; rejoining the world should clear it. Before it: longest server gap 105 ms " +
            "at 14:58:07, server 47.1 steps/s; last: ride began 14:57:14, autosave 14:58:18, teleport none seen, " +
            "mode change none seen, respawn none seen.", line.Text);
        Lost(120);  // ten more minutes: no second line
        Assert.Single(_lines);
    }

    [Fact]
    public void Two_good_checks_say_it_is_predicted_again_and_a_new_episode_is_said_again()
    {
        Lost(3);
        Healthy(1);
        Assert.Single(_lines);
        Lost(1);  // one good check alone is not a recovery, and the episode goes on
        Healthy(1);
        Assert.Single(_lines);
        Healthy(1);
        Assert.Equal(2, _lines.Count);
        Assert.False(_lines[1].Warning);
        // out since the start of the first bad check (14:57:00), back at the seventh check's end
        Assert.Equal("prediction: the local player is predicted again after 35 s (48.0 rollbacks/s)", _lines[1].Text);
        Healthy(5);
        Assert.Equal(2, _lines.Count);
        Lost(3);
        Assert.Equal(3, _lines.Count);
    }

    [Theory]
    [InlineData(39.9, true, false)]  // a server world that struggles, is paused or in the menu
    [InlineData(60, false, false)]   // a client world that stands still
    [InlineData(60, true, true)]     // the watch's own quiet cases
    public void A_quiet_check_says_nothing_and_starts_the_count_again(double server, bool client, bool quiet)
    {
        Feed(50, 60, 0.1, server, client, quiet);
        Assert.Empty(_lines);
        Lost(2);
        Feed(1, 60, 0.1, server, client, quiet);
        Lost(2);
        Assert.Empty(_lines);
        Lost(1);
        Assert.Single(_lines);
    }

    [Fact]
    public void Between_ten_and_twenty_rollbacks_changes_nothing()
    {
        Feed(30, 70, 15);
        Assert.Empty(_lines);
        Lost(2);
        Feed(5, 70, 15);
        Lost(1);
        Assert.Single(_lines);
        Healthy(1);
        Feed(5, 70, 15);
        Healthy(1);
        Assert.Equal(2, _lines.Count);
    }

    [Theory]
    [InlineData(40)]   // a slow computer
    [InlineData(90)]   // replays still on top
    public void Steps_outside_the_servers_rate_break_the_row(double steps)
    {
        Feed(30, steps, 0.1);
        Lost(2);
        Feed(1, steps, 0.1);
        Lost(2);
        Assert.Empty(_lines);
    }

    // One minute of play as twelve checks with that minute's mean rates.
    private void Minute(int hour, int minute, double steps, double rollbacks, double server)
    {
        _end = new DateTime(2026, 12, 22, hour, minute, 0);
        Feed(12, steps, rollbacks, server);
    }

    [Fact]
    public void The_bad_sessions_rates_give_one_line_in_its_first_bad_minute_and_no_recovery()
    {
        Minute(14, 57, 103.04, 34.81, 51.35);
        Minute(14, 58, 88.03, 18.77, 41.88);  // the mixed minute: in between
        Assert.Empty(_lines);
        (double Steps, double Rollbacks, double Server)[] after =
        [
            (59.99, 0, 54.81), (60.01, 0, 49.75), (59.98, 0, 50.58), (60.0, 0, 47.45), (60.0, 0, 44.08), (60.01, 0, 52.37),
            (60.03, 0.03, 58.26), (60.17, 0.12, 57.6), (60.03, 0.03, 52.01), (61.57, 0.84, 52), (61.69, 1.67, 52), (59.98, 0, 52),
            (60.01, 0, 52), (64.48, 4.45, 52), (64.85, 4.58, 52), (64.2, 4.09, 52),
        ];
        var minute = 59;
        var hour = 14;
        foreach (var (steps, rollbacks, server) in after)
        {
            Minute(hour, minute, steps, rollbacks, server);
            if (++minute == 60) (hour, minute) = (15, 0);
        }
        var line = Assert.Single(_lines);
        Assert.True(line.Warning);
        Assert.Contains("since 14:59:00 (60.0 steps/s, 0.0 rollbacks/s", line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_smooth_sessions_rates_say_nothing()
    {
        (double Steps, double Rollbacks, double Server)[] minutes =
        [
            // 15:17-15:24
            (115.26, 50.3, 39.05), (113.69, 52.86, 58.17), (108.6, 47.51, 59.74), (107.22, 43.81, 59.88),
            (104.09, 42.95, 57.34), (103.92, 43.28, 59.82), (103.27, 42.83, 59.68), (102.68, 39.89, 58.72),
            // 15:41-15:47
            (117.5, 50.1, 56.72), (117.18, 53.4, 59.25), (114.67, 53.5, 59.59), (116.76, 54.35, 57.17), (113.0, 49.12, 59.0),
            (113.54, 51.58, 59.7), (107.24, 45.94, 58.68),
        ];
        foreach (var (steps, rollbacks, server) in minutes) Feed(12, steps, rollbacks, server);
        Assert.Empty(_lines);
    }

    // ---- the watch: samples about once a second ----

    private sealed class World
    {
        public readonly PredictionHistory History = new();
        public readonly PredictionWatch Watch;
        public readonly List<PredictionRule.Line> Lines = [];
        public long Ms = 1_000_000;
        private ulong _server, _client, _prediction, _rollbacks;
        public PredictionWatch.Player Player = new(7, false, 0);
        public bool Out = true;  // the counters look like a player out of the prediction

        public World() => Watch = new PredictionWatch(History);

        public void Run(double seconds)
        {
            for (var i = 0; i < (int)seconds; i++)
            {
                Ms += 1000;
                _server += 60;
                _client += 60;
                _prediction += Out ? 60u : 108u;
                _rollbacks += Out ? 0u : 48u;
                var now = Start.AddMilliseconds(Ms - 1_000_000);
                if (Watch.Sample(Ms, now, new(_server, _client, _prediction, _rollbacks, 0, 0), Player) is { } line) Lines.Add(line);
            }
        }
    }

    [Fact]
    public void The_first_thirty_seconds_of_a_players_entity_are_quiet()
    {
        var w = new World();
        w.Run(30 + 14);  // the checks that start inside the grace are quiet
        Assert.Empty(w.Lines);
        w.Run(12);
        Assert.Single(w.Lines);
        w.Out = false;
        w.Run(11);
        Assert.Equal(2, w.Lines.Count);
        Assert.False(w.Lines[1].Warning);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("dead")]
    [InlineData("unknown")]
    public void No_living_local_player_says_nothing(string what)
    {
        var w = new World
        {
            Player = what switch { "none" => default, "dead" => new(7, true, 0), _ => new(7, null, 0) },
        };
        w.Run(300);
        Assert.Empty(w.Lines);
    }

    [Fact]
    public void A_respawn_is_quiet_for_thirty_seconds_and_noted()
    {
        var w = new World { Out = false };
        w.Run(60);
        (w.Out, w.Player) = (true, new(7, true, 0));
        w.Run(60);
        w.Player = new(7, false, 0);
        w.Run(30 + 14);
        Assert.Empty(w.Lines);
        w.Run(12);
        var line = Assert.Single(w.Lines);
        Assert.Contains("respawn 14:59:01", line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_teleport_is_quiet_for_thirty_seconds_and_noted()
    {
        var w = new World { Out = false };
        w.Run(60);
        (w.Out, w.Player) = (true, new(7, false, 1));
        w.Run(30 + 14);
        Assert.Empty(w.Lines);
        w.Run(12);
        var line = Assert.Single(w.Lines);
        Assert.Contains("teleport 14:58:01", line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_time_without_samples_is_not_a_check_of_play()
    {
        var w = new World { Out = false };
        w.Run(60);
        w.Out = true;
        w.Run(6);  // one bad check
        for (var i = 0; i < 3; i++)
        {
            w.Ms += 60_000;  // the world stood still
            w.Run(1);
        }
        Assert.Empty(w.Lines);
    }

    [Fact]
    public void A_new_world_forgets_the_last_one()
    {
        var w = new World();
        w.History.Note(HistoryKind.Ride, "began", Start);
        w.Run(20);
        w.Watch.Reset();
        Assert.StartsWith("ride none seen, ", w.History.Describe(), StringComparison.Ordinal);
        w.Run(30 + 14);  // the grace runs again
        Assert.Empty(w.Lines);
        w.Run(12);
        Assert.Single(w.Lines);
    }

    // ---- what the host reads, through fake native tables ----

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientState
    {
        public uint Size, Side, Session, Generation, LocalPlayer, Flags, ClientSession, ServerSession;
        public ulong ClientSteps, ServerSteps;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ClientTable
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<ClientState*, int> State;
    }

    private static unsafe void* s_client, s_combat, s_world, s_tickStats;
    private static byte s_teleports = 3;
    private static float s_gc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void* FakeService(KilnStr name, uint minVersion) => name.ToString() switch
    {
        "kiln.client" => s_client,
        "kiln.combat" => s_combat,
        "kiln.world" => s_world,
        "kiln.internal.tickstats.host" => s_tickStats,
        _ => null,
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeState(ClientState* s)
    {
        (s->Side, s->Session, s->LocalPlayer, s->Flags) = (1, 2, 7, 1);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeHealth(uint entity, CombatHealthNative* h)
    {
        if (entity != 7 || h->Size < (uint)sizeof(CombatHealthNative)) return 1;
        h->Dead = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void* FakeComponent(uint entity, uint hash, uint* size)
    {
        if (entity != 7 || hash != 0xbffe34ef) return null;
        *size = 16;
        fixed (byte* p = &s_teleports) return p;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakeNoteGc(float ms) => s_gc = ms;

    private static unsafe HostRuntime Runtime(KilnApi* api)
    {
        var host = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        typeof(HostRuntime).GetField("_api", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(host, Pointer.Box(api, typeof(KilnApi*)));
        return host;
    }

    [Fact]
    public unsafe void The_host_reads_the_local_players_death_and_teleports_and_tells_the_steps_gc_pause()
    {
        var client = new ClientTable { Size = (uint)sizeof(ClientTable), Version = 1, State = &FakeState };
        var combat = new CombatHealthTable { Size = (uint)sizeof(CombatHealthTable), Version = 2, Health = &FakeHealth };
        var world = new WorldPrefix { Header = new ServiceHeader { Size = (uint)sizeof(WorldPrefix), Version = 4 }, Component = &FakeComponent };
        var stats = new HostRuntime.TickStatsHostApi { Size = (uint)sizeof(HostRuntime.TickStatsHostApi), Version = 3, NoteGc = &FakeNoteGc };
        var api = new KilnApi { Service = &FakeService };
        var backend = Backend.Current;
        var pause = TimeSpan.FromSeconds(10);
        try
        {
            s_client = &client;
            s_combat = &combat;
            s_world = &world;
            s_tickStats = &stats;
            var host = Runtime(&api);
            Backend.Current = host;
            var player = host.ReadLocalPlayer();
            Assert.Equal(new PredictionWatch.Player(7, true, 3), player);

            PreTiming.ResetForTests();
            PreTiming.Pause = () => pause;
            PreTiming.BeginStep();
            s_gc = -1;
            host.NoteGcPause();
            Assert.Equal(-1, s_gc);  // no pause in this step: nothing told
            pause += TimeSpan.FromMilliseconds(42);
            host.NoteGcPause();
            Assert.Equal(42, s_gc, 3);

            stats.Version = 2;  // an older core has no note_gc
            s_gc = -1;
            var older = Runtime(&api);
            older.NoteGcPause();
            Assert.Equal(-1, s_gc);
        }
        finally
        {
            Backend.Current = backend;
            s_client = s_combat = s_world = s_tickStats = null;
            PreTiming.ResetForTests();
        }
    }
}
