// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>The local player out of the game's prediction (PredictionWatch.cs): when kiln.log says so, and when it keeps
/// quiet. The rates are recorded ones, per minute of tick-stats.jsonl (rollbacks/s = the prediction line's rate - clock_rate,
/// the step's cost = its step_ms.p50): the owner's session of 2026-12-22 whose player fell out about 14:58, two smooth ones,
/// and healthy minutes out of players' reports that have few rollbacks or cheap steps.</summary>
public sealed class PredictionWatchTests
{
    private static readonly DateTime Start = new(2026, 12, 22, 14, 57, 0);

    private readonly PredictionHistory _history = new();
    private readonly List<PredictionRule.Line> _lines = [];
    private readonly PredictionRule _rule;
    private DateTime _end = Start;

    public PredictionWatchTests() => _rule = new PredictionRule(_history);

    // `checks` checks of 5 s each with these rates
    private void Feed(int checks, double steps, double rollbacks, double ms, double server = 60, double client = 60, bool quiet = false,
        float gapMs = 0, float gapAgeMs = 0, DateTime? teleport = null)
    {
        for (var i = 0; i < checks; i++)
        {
            _end = _end.AddSeconds(5);
            if (_rule.Step(new(_end, 5, steps, rollbacks, ms, server, client, quiet, gapMs, gapAgeMs, teleport)) is { } line) _lines.Add(line);
        }
    }

    private void Lost(int checks) => Feed(checks, 60, 0.1, 0.07);
    private void Healthy(int checks) => Feed(checks, 110, 48, 0.31);

    [Fact]
    public void A_healthy_session_says_nothing()
    {
        Healthy(200);
        Assert.Empty(_lines);
    }

    [Fact]
    public void Less_than_two_bad_minutes_say_nothing()
    {
        Healthy(1);
        Lost(23);
        Healthy(1);
        Lost(23);
        Assert.Empty(_lines);
    }

    [Fact]
    public void Two_bad_minutes_say_it_once_with_what_happened_around_their_start()
    {
        _history.Note(HistoryKind.Ride, "began", new DateTime(2026, 12, 22, 14, 57, 14));
        _history.Note(HistoryKind.Autosave, null, new DateTime(2026, 12, 22, 14, 58, 18));
        _end = new DateTime(2026, 12, 22, 14, 58, 15);
        Healthy(1);
        Feed(1, 60, 0.1, 0.07, server: 47.1, gapMs: 105, gapAgeMs: 18_000);
        // what happens after the first bad check is not around their start
        _history.Note(HistoryKind.Autosave, null, new DateTime(2026, 12, 22, 14, 58, 48));
        Feed(23, 60, 0.1, 0.07, server: 55);
        var line = Assert.Single(_lines);
        Assert.True(line.Warning);
        Assert.Equal(
            "prediction: the local player seems to be out of the game's prediction since 14:58:20 (0.1 rollbacks/s, 48.0 before; " +
            "0.07 ms a step, 0.31 before). If movement jitters, leave the world and join it again, or restart the game. Around that " +
            "time: longest server gap 105 ms at 14:58:07, server 47.1 steps/s; last seen: autosave 14:58:18, ride began 14:57:14; " +
            "not seen: teleport, mode change, respawn.", line.Text);
        Lost(120);  // ten more minutes: no second line
        Assert.Single(_lines);
    }

    [Fact]
    public void Two_good_checks_say_it_is_predicted_again_and_a_new_episode_is_said_again()
    {
        Healthy(1);
        Lost(24);
        Healthy(1);
        Assert.Single(_lines);
        Lost(1);  // one good check alone is not a recovery, and the episode goes on
        Healthy(1);
        Assert.Single(_lines);
        Healthy(1);
        Assert.Equal(2, _lines.Count);
        Assert.False(_lines[1].Warning);
        // out since the start of the first bad check (14:57:05), back 28 checks later
        Assert.Equal("prediction: the local player is predicted again after 140 s (48.0 rollbacks/s, 0.31 ms a step)", _lines[1].Text);
        Healthy(5);
        Assert.Equal(2, _lines.Count);
        Lost(24);
        Assert.Equal(3, _lines.Count);
    }

    [Fact]
    public void A_player_never_seen_predicted_says_nothing()
    {
        Lost(200);
        Assert.Empty(_lines);
    }

    [Fact]
    public void A_quiet_check_says_nothing_and_starts_the_count_again()
    {
        Healthy(1);
        Feed(50, 60, 0.1, 0.07, quiet: true);
        Assert.Empty(_lines);
        Lost(23);
        Feed(1, 60, 0.1, 0.07, quiet: true);
        Lost(23);
        Assert.Empty(_lines);
        Lost(1);
        Assert.Single(_lines);
    }

    [Theory]
    [InlineData(39.9, 60)]  // a server world that struggles, is paused or in the menu
    [InlineData(60, 44.9)]  // too few frames a second to tell
    [InlineData(60, 0)]     // a client world that stands still
    public void A_slow_moment_is_neither_bad_nor_good(double server, double client)
    {
        Healthy(1);
        Feed(200, 60, 0.1, 0.07, server, client);
        Assert.Empty(_lines);
        // the owner's bad session dipped below 45 steps/s now and then: that does not start its two minutes again
        Lost(20);
        Feed(3, 60, 0.1, 0.07, server, client);
        Lost(3);
        Assert.Empty(_lines);
        Lost(1);
        Assert.Single(_lines);
    }

    [Fact]
    public void Between_ten_and_twenty_rollbacks_changes_nothing()
    {
        Healthy(1);
        Feed(60, 70, 15, 0.07);
        Assert.Empty(_lines);
        Lost(20);
        Feed(5, 70, 15, 0.07);
        Lost(4);
        Assert.Single(_lines);
        Healthy(1);
        Feed(5, 70, 15, 0.07);
        Healthy(1);
        Assert.Equal(2, _lines.Count);
    }

    [Theory]
    [InlineData(40, 0.07)]   // the prediction world itself is slow
    [InlineData(90, 0.07)]   // replays still on top
    [InlineData(60, 0.16)]   // the steps cost what a predicted player's do
    public void What_does_not_look_like_it_breaks_the_row(double steps, double ms)
    {
        Healthy(1);
        Feed(100, steps, 0.1, ms);
        Lost(23);
        Feed(1, steps, 0.1, ms);
        Lost(23);
        Assert.Empty(_lines);
    }

    // One minute of play as twelve checks with that minute's mean rates.
    private void Minute(int hour, int minute, double steps, double rollbacks, double ms, double server, double client)
    {
        _end = new DateTime(2026, 12, 22, hour, minute, 0);
        Feed(12, steps, rollbacks, ms, server, client);
    }

    [Fact]
    public void The_bad_sessions_rates_give_one_line_since_its_first_bad_minute_and_no_recovery()
    {
        Minute(14, 57, 103.04, 34.81, 0.306, 51.35, 54.18);
        Minute(14, 58, 88.03, 18.77, 0.223, 41.88, 50.19);  // the mixed minute: in between
        Assert.Empty(_lines);
        (double Steps, double Rollbacks, double Ms, double Server, double Client)[] after =
        [
            (59.99, 0, 0.07, 54.81, 56.01), (60.01, 0, 0.069, 49.75, 51.92), (59.98, 0, 0.07, 50.58, 56.94),
            (60.0, 0, 0.071, 47.45, 54.56), (60.0, 0, 0.072, 44.08, 54.57), (60.01, 0, 0.069, 52.37, 51.13),
            (60.03, 0.03, 0.067, 58.26, 56.48), (60.17, 0.12, 0.067, 57.6, 58.41), (60.03, 0.03, 0.077, 52.01, 53.61),
            (61.57, 0.84, 0.07, 52, 55), (61.69, 1.67, 0.071, 52, 55), (59.98, 0, 0.07, 52, 55), (60.01, 0, 0.07, 52, 55),
            (64.48, 4.45, 0.065, 52, 55), (64.85, 4.58, 0.069, 52, 55), (64.2, 4.09, 0.064, 52, 55),
        ];
        var minute = 59;
        var hour = 14;
        foreach (var (steps, rollbacks, ms, server, client) in after)
        {
            Minute(hour, minute, steps, rollbacks, ms, server, client);
            if (++minute == 60) (hour, minute) = (15, 0);
        }
        var line = Assert.Single(_lines);
        Assert.True(line.Warning);
        Assert.Contains("since 14:59:00 (0.0 rollbacks/s, 34.8 before; 0.07 ms a step, 0.31 before)", line.Text, StringComparison.Ordinal);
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
        foreach (var (steps, rollbacks, server) in minutes) Feed(12, steps, rollbacks, 0.27, server, 59);
        Assert.Empty(_lines);
    }

    // Players' reports, healthy games: by rollbacks and steps alone each of these looks like a player out of the prediction.
    [Theory]
    [InlineData(60.68, 0.68, 0.218, 59.98, 17.26)]  // 17-28 frames a second (one player's whole session of 12-05)
    [InlineData(61.43, 1.44, 0.226, 59.98, 22.46)]
    [InlineData(69.17, 9.14, 0.273, 60, 28.1)]
    [InlineData(60.37, 0.27, 0.214, 60, 19.02)]     // another player's, 12-06
    [InlineData(72, 8.63, 0.148, 58.68, 28.33)]     // and cheap steps too, 12-16
    public void Few_frames_a_second_are_no_fault(double steps, double rollbacks, double ms, double server, double client)
    {
        Feed(12, 85, 25, 0.45, 60, 50);  // the same game at more frames a second, before
        Feed(120, steps, rollbacks, ms, server, client);
        Assert.Empty(_lines);
    }

    [Fact]
    public void A_screen_in_step_with_the_server_is_no_fault()
    {
        // 12-15, client and server both at 60.0: minutes of 12-36 rollbacks/s, so some of their checks have next to none
        for (var i = 0; i < 60; i++)
        {
            Feed(4, 95, 35, 0.29);
            Feed(30, 60.5, 0.5, 0.30);
        }
        Assert.Empty(_lines);
    }

    [Fact]
    public void Cheap_steps_with_rollbacks_are_no_fault()
    {
        Feed(100, 106, 40, 0.425);
        Feed(200, 105.6, 41, 0.118, 59.2, 48.2);  // 12-21: some of what a player does costs the prediction a third
        Assert.Empty(_lines);
    }

    [Fact]
    public void Rollbacks_at_a_lost_players_cost_count_neither_way()
    {
        Healthy(1);
        Feed(50, 90, 25.7, 0.06);  // before the loss: neither healthy numbers nor the start of one
        Lost(10);
        Feed(3, 90, 25.7, 0.06);   // in it: the count goes on
        Lost(13);
        Assert.Empty(_lines);
        Lost(1);
        Assert.Contains("(0.1 rollbacks/s, 48.0 before; 0.07 ms a step, 0.31 before)", Assert.Single(_lines).Text,
            StringComparison.Ordinal);
        Feed(10, 90, 25.7, 0.06);  // and no recovery
        Assert.Single(_lines);
        Healthy(2);
        Assert.EndsWith("(48.0 rollbacks/s, 0.31 ms a step)", _lines[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void After_a_teleport_the_line_says_since_about_the_teleport()
    {
        Healthy(1);
        var teleport = _end.AddSeconds(2);
        Feed(7, 60, 0.1, 0.07, quiet: true, teleport: teleport);
        // none of these shows the player predicted, so the loss can still be the teleport's
        Feed(1, 70, 15, 0.07);
        Feed(1, 60, 0.1, 0.07, server: 30);
        Feed(1, 90, 25.7, 0.06);
        Feed(1, 90, 0.1, 0.07);
        Lost(24);
        Assert.Contains($"since about {teleport:HH:mm:ss} (", Assert.Single(_lines).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(110, 48, 0.31)]    // predicted after the teleport
    [InlineData(70, 15, 0.31)]     // and by the cost alone
    [InlineData(60, 0.1, 0.31)]
    public void A_teleport_the_player_came_through_is_not_where_a_later_loss_began(double steps, double rollbacks, double ms)
    {
        Healthy(1);
        Feed(7, 60, 0.1, 0.07, quiet: true, teleport: _end.AddSeconds(2));
        Feed(1, steps, rollbacks, ms);
        var start = _end;
        Lost(24);
        Assert.Contains($"since {start:HH:mm:ss} (", Assert.Single(_lines).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_quiet_time_something_else_started_takes_no_teleports_time()
    {
        Healthy(1);
        Feed(7, 60, 0.1, 0.07, quiet: true, teleport: _end.AddSeconds(2));
        Feed(1, 60, 0.1, 0.07, quiet: true);  // the player dies, say
        var start = _end;
        Lost(24);
        Assert.Contains($"since {start:HH:mm:ss} (", Assert.Single(_lines).Text, StringComparison.Ordinal);
    }

    // The owner's evening of 2026-12-22 (tick-stats.jsonl, per minute, and the three teleports in kiln.log's and the game's
    // clock): the first teleport lost the player, the second brought them back, the third lost them until the world closed.
    // At 20:06:51 something else was predicted (25.7 rollbacks/s at 0.06 ms) and the old rule said "predicted again".
    [Fact]
    public void The_evening_session_gives_one_warning_since_about_its_teleport_and_no_recovery()
    {
        static DateTime At(string time) => new DateTime(2026, 12, 22) + TimeSpan.Parse(time, System.Globalization.CultureInfo.InvariantCulture);
        void Until(string time, double steps, double rollbacks, double ms, double server, double client)
        {
            while (_end < At(time)) Feed(1, steps, rollbacks, ms, server, client);
        }
        void Teleport(string time)
        {
            while (_end < At(time).AddSeconds(30)) Feed(1, 60, 0, 0.06, quiet: true, teleport: At(time));
        }

        _end = At("19:51:08");
        Until("19:52:08", 128.23, 36.96, 0.261, 30.95, 51.68);
        Until("19:53:08", 107.64, 40.63, 0.269, 44.28, 57.24);
        Teleport("19:53:10");
        Until("19:54:08", 71.58, 11.25, 0.065, 57.40, 59.13);
        Until("19:54:56", 76.05, 15.76, 0.076, 59.52, 59.58);
        Teleport("19:54:56");
        Until("19:56:08", 93.41, 32.71, 0.250, 58.95, 58.68);
        Until("19:57:08", 99.54, 37.41, 0.251, 58.55, 58.65);
        Until("19:58:08", 104.04, 43.84, 0.250, 58.55, 59.77);
        Until("19:59:08", 107.23, 46.76, 0.255, 59.43, 59.52);
        Until("20:00:08", 105.90, 44.40, 0.257, 58.91, 58.63);
        Until("20:01:18", 106.18, 44.95, 0.249, 58.91, 59.61);
        Teleport("20:01:20");
        Until("20:03:08", 60.00, 0.00, 0.050, 59.54, 59.74);
        Until("20:04:08", 60.00, 0.00, 0.056, 59.54, 59.68);
        Until("20:05:08", 60.00, 0.00, 0.054, 59.62, 59.74);
        Until("20:06:08", 60.00, 0.00, 0.060, 58.15, 59.66);
        Until("20:06:41", 75.78, 14.83, 0.064, 58.15, 58.74);
        Until("20:06:51", 91.0, 25.7, 0.060, 58.15, 58.74);
        Until("20:07:08", 75.78, 14.83, 0.064, 58.15, 58.74);
        Until("20:08:08", 91.04, 30.08, 0.060, 59.13, 59.75);
        Until("20:09:08", 64.42, 4.33, 0.065, 59.62, 59.76);
        Until("20:10:08", 62.28, 2.28, 0.064, 57.70, 58.58);
        Until("20:11:08", 61.88, 1.85, 0.067, 57.70, 59.73);
        Until("20:12:08", 64.68, 4.68, 0.063, 59.65, 59.76);
        Until("20:13:08", 60.01, 0.00, 0.054, 59.02, 59.10);
        Until("20:14:08", 60.00, 0.00, 0.053, 59.02, 59.77);
        Until("20:15:08", 60.00, 0.00, 0.051, 59.62, 59.78);
        Until("20:16:08", 60.00, 0.00, 0.053, 58.32, 59.60);
        Until("20:17:08", 60.00, 0.00, 0.052, 58.32, 58.55);
        Until("20:18:08", 58.75, 0.00, 0.052, 57.88, 58.17);

        var line = Assert.Single(_lines);
        Assert.True(line.Warning);
        Assert.Contains("since about 20:01:20 (0.0 rollbacks/s, ", line.Text, StringComparison.Ordinal);
        Assert.Contains("0.25 before)", line.Text, StringComparison.Ordinal);
    }

    // ---- the watch: samples about once a second ----

    private sealed class World
    {
        public readonly PredictionHistory History = new();
        public readonly PredictionWatch Watch;
        public readonly List<PredictionRule.Line> Lines = [];
        public long Ms = 1_000_000;
        private ulong _server, _client, _prediction, _rollbacks, _ns;
        public PredictionWatch.Player Player = new(7, false, 0);
        public bool Out;  // the counters look like a player out of the prediction

        public World() => Watch = new PredictionWatch(History);

        public void Run(double seconds)
        {
            for (var i = 0; i < (int)seconds; i++)
            {
                Ms += 1000;
                _server += 60;
                _client += 60;
                var steps = Out ? 60u : 108u;
                _prediction += steps;
                _ns += steps * (Out ? 70_000u : 310_000u);
                _rollbacks += Out ? 0u : 48u;
                var now = Start.AddMilliseconds(Ms - 1_000_000);
                if (Watch.Sample(Ms, now, new(_server, _client, _prediction, _rollbacks, _ns, 0, 0), Player) is { } line) Lines.Add(line);
            }
        }
    }

    [Fact]
    public void A_player_who_falls_out_is_named_after_two_minutes_and_again_when_it_is_back()
    {
        var w = new World();
        w.Run(61);  // the end of a check
        w.Out = true;
        w.Run(119);
        Assert.Empty(w.Lines);
        w.Run(12);
        var line = Assert.Single(w.Lines);
        Assert.Contains("0.0 rollbacks/s, 48.0 before; 0.07 ms a step, 0.31 before", line.Text, StringComparison.Ordinal);
        w.Out = false;
        w.Run(16);
        Assert.Equal(2, w.Lines.Count);
        Assert.False(w.Lines[1].Warning);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("dead")]
    [InlineData("unknown")]
    public void No_living_local_player_says_nothing(string what)
    {
        var w = new World();
        w.Run(60);
        w.Out = true;
        w.Player = what switch { "none" => default, "dead" => new(7, true, 0), _ => new(7, null, 0) };
        w.Run(600);
        Assert.Empty(w.Lines);
    }

    // The first thirty seconds after an entity appears, a respawn or a teleport are quiet: the two minutes count from there.
    [Theory]
    [InlineData("entity", "last seen: nothing", "since 14:58:")]
    [InlineData("respawn", "last seen: respawn 14:58:03", "since 14:58:")]
    [InlineData("teleport", "last seen: teleport 14:58:03", "since about 14:58:03 (")]
    public void Where_the_game_loads_it_is_quiet_for_thirty_seconds(string what, string words, string since)
    {
        var w = new World();
        w.Run(60);
        w.Out = true;
        w.Player = new(7, what == "respawn", 0);
        w.Run(2);
        w.Player = what switch { "entity" => new(8, false, 0), "respawn" => new(7, false, 0), _ => new(7, false, 1) };
        w.Run(30 + 119);
        Assert.Empty(w.Lines);
        w.Run(16);
        var text = Assert.Single(w.Lines).Text;
        Assert.Contains(words, text, StringComparison.Ordinal);
        Assert.Contains(since, text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_quiet_time_long_after_a_teleport_does_not_take_its_time()
    {
        var w = new World();
        w.Run(60);
        w.Out = true;
        w.Player = new(7, false, 1);
        w.Run(60);
        w.Ms += 60_000;  // the world stood still: the quiet check after it is not the teleport's
        w.Run(150);
        Assert.DoesNotContain("since about", Assert.Single(w.Lines).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_time_without_samples_is_not_a_check_of_play()
    {
        var w = new World();
        w.Run(60);
        w.Out = true;
        for (var i = 0; i < 5; i++)
        {
            w.Run(100);
            w.Ms += 60_000;  // the world stood still
        }
        Assert.Empty(w.Lines);
    }

    [Fact]
    public void A_new_world_forgets_the_last_one()
    {
        var w = new World();
        w.History.Note(HistoryKind.Ride, "began", Start);
        w.Run(60);
        w.Watch.Reset();
        Assert.Equal("nothing; not seen: ride, autosave, teleport, mode change, respawn", w.History.Describe());
        w.Out = true;  // this world's player was never seen predicted
        w.Run(600);
        Assert.Empty(w.Lines);
    }

    [Fact]
    public void The_history_names_the_newest_first_and_a_kinds_latest_note()
    {
        var h = new PredictionHistory();
        h.Note(HistoryKind.Teleport, null, Start.AddSeconds(5));
        h.Note(HistoryKind.Mode, "(flight on)", Start.AddSeconds(30));
        h.Note(HistoryKind.Autosave, null, Start.AddSeconds(10));
        h.Note(HistoryKind.Autosave, null, Start.AddSeconds(40));
        Assert.Equal("autosave 14:57:40, mode change (flight on) 14:57:30, teleport 14:57:05; not seen: ride, respawn", h.Describe());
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

    // ---- rollback correction measurement (Point 3: at most one line a minute) ----

    [Fact]
    public void Zero_corrections_above_threshold_stays_silent()
    {
        var w = new World();
        var corrLines = new List<PredictionRule.Line>();
        for (var i = 0; i < 180; i++)
        {
            w.Ms += 1000;
            w.Watch.Sample(w.Ms, Start.AddSeconds(i), new((ulong)i * 60, (ulong)i * 60, (ulong)i * 108, (ulong)i * 48, (ulong)i * 33_000_000, 0, 0),
                w.Player, default, out var corrLine);
            if (corrLine is { } l) corrLines.Add(l);
        }
        Assert.Empty(corrLines);
        Assert.Null(w.Watch.FlushCorrections(w.Ms + 5000));
    }

    [Fact]
    public void Rollback_corrections_write_at_most_one_line_a_minute_with_largest_and_server_step()
    {
        var watch = new PredictionWatch(new PredictionHistory());
        var player = new PredictionWatch.Player(7, false, 0);
        long ms = 1_000_000;
        var lines = new List<PredictionRule.Line>();
        PredictionWatch.Counters c = new(60, 60, 108, 48, 30_000_000, 0, 0);

        // First sample establishes the entity (skipped).
        watch.Sample(ms, Start, in c, in player, new(2, 5.0f, 10, 10, 5, "spawn"), out var first);
        Assert.Null(first);

        // Minute 1: two bursts (3 x 0.45 m, then 11 x 1.12 m) -> one summary line at +60 s naming count 14 & largest 1.12 m.
        for (var s = 1; s <= 61; s++)
        {
            ms += 1000;
            var corr = s switch
            {
                15 => new PredictionWatch.Corrections(3, 0.45f, 48f, 50f, 44f, "mod small (Post)"),
                40 => new PredictionWatch.Corrections(11, 1.12f, 61f, 63f, 58f, "mod heavy (Post)"),
                _ => default,
            };
            watch.Sample(ms, Start.AddSeconds(s), in c, in player, in corr, out var cl);
            if (cl is { } l) lines.Add(l);
        }
        var line1 = Assert.Single(lines);
        Assert.False(line1.Warning);
        Assert.Equal(
            "prediction: 14 corrections over 0.25 m in 60 s (largest 1.12 m; longest server step in the 0.5 s before: 61 ms, 58 ms in mod heavy (Post))",
            line1.Text);

        // Minute 2: single correction with a between-step server gap (gap > step + 16).
        for (var s = 62; s <= 121; s++)
        {
            ms += 1000;
            var corr = s == 80
                ? new PredictionWatch.Corrections(1, 0.35f, 7f, 185f, 5f, "game step")
                : default;
            watch.Sample(ms, Start.AddSeconds(s), in c, in player, in corr, out var cl);
            if (cl is { } l) lines.Add(l);
        }
        Assert.Equal(2, lines.Count);
        Assert.Equal(
            "prediction: 1 correction over 0.25 m in 60 s (largest 0.35 m; longest server step in the 0.5 s before: 7 ms, 5 ms in game step; server gap 185 ms)",
            lines[1].Text);

        // Closing only 20 s after minute 2's line obeys the at-most-one-per-minute cap.
        ms += 20_000;
        Assert.Null(watch.FlushCorrections(ms, new(2, 0.90f, 40f, 42f, 35f, "mod heavy (Post)")));
    }

    [Fact]
    public void Short_session_flushes_pending_corrections_on_world_stop_and_handles_missing_server_step()
    {
        var watch = new PredictionWatch(new PredictionHistory());
        var player = new PredictionWatch.Player(7, false, 0);
        PredictionWatch.Counters c = new(60, 60, 108, 48, 30_000_000, 0, 0);
        long ms = 1_000_000;
        watch.Sample(ms, Start, in c, in player, default, out _);  // entity spawn
        ms += 1000;
        watch.Sample(ms, Start.AddSeconds(1), in c, in player, default, out _);  // window starts at 1_001_000
        ms += 37_000;
        var line = watch.FlushCorrections(ms, new(2, 0.80f, 0f, 0f, 0f, ""));
        Assert.NotNull(line);
        Assert.Equal("prediction: 2 corrections over 0.25 m in 37 s (largest 0.80 m; no server step ended in the 0.5 s before)",
            line!.Value.Text);
    }

    [Fact]
    public void Corrections_while_dead_or_on_teleport_or_respawn_sample_are_ignored()
    {
        var watch = new PredictionWatch(new PredictionHistory());
        PredictionWatch.Counters c = new(60, 60, 108, 48, 30_000_000, 0, 0);
        long ms = 1_000_000;
        watch.Sample(ms, Start, in c, new(7, false, 0), default, out _);  // spawn
        ms += 1000;
        watch.Sample(ms, Start.AddSeconds(1), in c, new(7, false, 0), default, out _);  // window start
        ms += 1000;
        watch.Sample(ms, Start.AddSeconds(2), in c, new(7, true, 0), new(5, 3.0f, 20f, 20f, 15f, "dead"), out _);
        ms += 1000;
        watch.Sample(ms, Start.AddSeconds(3), in c, new(7, false, 0), new(4, 9.0f, 20f, 20f, 15f, "respawn"), out _);
        ms += 1000;
        watch.Sample(ms, Start.AddSeconds(4), in c, new(7, false, 1), new(3, 50.0f, 20f, 20f, 15f, "teleport"), out _);
        ms += 60_000;
        watch.Sample(ms, Start.AddSeconds(64), in c, new(7, false, 1), default, out var cl);
        Assert.Null(cl);
    }

    private static string? s_stepTopName;
    private static float s_stepTopMs;
    private static int s_corrCalls;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void FakeNoteStepTop(byte* name, nuint len, float ms)
    {
        s_stepTopName = System.Text.Encoding.UTF8.GetString(name, (int)len);
        s_stepTopMs = ms;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakePredictionCorrections(PredictionCorrectionsNative* outCorr)
    {
        s_corrCalls++;
        if (outCorr->Size < (uint)sizeof(PredictionCorrectionsNative)) return 1;
        outCorr->Count = 4;
        outCorr->MaxM = 0.77f;
        outCorr->ServerStepMs = 54f;
        outCorr->ServerGapMs = 56f;
        outCorr->HandlerMs = 49f;
        var bytes = "mod heavy (Post)"u8;
        outCorr->HandlerLen = (uint)bytes.Length;
        for (var i = 0; i < bytes.Length; i++) outCorr->Handler[i] = bytes[i];
        outCorr->Handler[bytes.Length] = 0;
        return 0;
    }

    [Fact]
    public unsafe void The_host_hands_step_top_above_2ms_and_reads_v5_prediction_corrections()
    {
        var stats = new HostRuntime.TickStatsHostApi
        {
            Size = (uint)sizeof(HostRuntime.TickStatsHostApi),
            Version = 5,
            NoteStepTop = &FakeNoteStepTop,
            PredictionCorrections = &FakePredictionCorrections,
        };
        var api = new KilnApi { Service = &FakeService };
        try
        {
            s_tickStats = &stats;
            s_stepTopName = null;
            s_stepTopMs = 0;
            s_corrCalls = 0;

            var host = Runtime(&api);
            PreTiming.ResetForTests();
            PreTiming.BeginStep();
            var fast = new PreTiming.Label("mod fast (Post)", "Post", "mod fast");
            PreTiming.Account(fast, PreTiming.TicksOf(1.0));
            host.NoteStepTop();
            Assert.Null(s_stepTopName);  // below 2 ms: nothing handed to native

            var slow = new PreTiming.Label("mod heavy (Post)", "Post", "mod heavy");
            PreTiming.Account(slow, PreTiming.TicksOf(35.0));
            host.NoteStepTop();
            Assert.Equal("mod heavy (Post)", s_stepTopName);
            Assert.Equal(35.0f, s_stepTopMs, 2);

            var got = HostRuntime.ReadPredictionCorrections(&stats);
            Assert.Equal(1, s_corrCalls);
            Assert.Equal(4u, got.Count);
            Assert.Equal(0.77f, got.MaxM, 3);
            Assert.Equal(54f, got.ServerStepMs, 3);
            Assert.Equal(56f, got.ServerGapMs, 3);
            Assert.Equal(49f, got.HandlerMs, 3);
            Assert.Equal("mod heavy (Post)", got.Handler);

            stats.Version = 4;  // an older v4 core has neither NoteStepTop nor PredictionCorrections
            s_stepTopName = null;
            var older = Runtime(&api);
            older.NoteStepTop();
            Assert.Null(s_stepTopName);
            Assert.Equal(default, HostRuntime.ReadPredictionCorrections(&stats));
        }
        finally
        {
            s_tickStats = null;
            PreTiming.ResetForTests();
        }
    }
}
