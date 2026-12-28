// SPDX-License-Identifier: MIT
// Model colours (0.2.0-dev.33.28): the server's layers, the wire, a creature that is gone, the client's drawing and the
// native ABI.
using System.Reflection;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed unsafe class ModelColorsTests : IDisposable
{
    private sealed class MockHost : IModelColorsHost
    {
        private ulong _nextOwner = 9000;
        public bool IsClient { get; set; }
        public bool IsHosting { get; set; }
        public bool InGame { get; set; } = true;
        public bool ServerAvailable { get; set; } = true;
        public bool DrawAvailable { get; set; } = true;
        public uint ClientWorldSession { get; set; } = 1;
        public uint ServerWorldSession { get; set; } = 1;
        public long NowMs { get; set; } = 100_000;
        public Dictionary<uint, uint> Alive { get; } = new() { [10] = 1, [20] = 1, [30] = 1 };
        public Dictionary<uint, ModelColorsNative.Entry> Drawn { get; } = new();
        public List<(uint Entity, uint FadeMs)> Cleared { get; } = [];
        public int DrawCleared { get; private set; }
        public int MaxWireMessageBytes { get; set; } = 64 * 1024;
        public bool HasReadyPeers { get; set; } = true;
        public List<(object Peer, ushort Id, byte[] Body)> ToPeer { get; } = [];
        public List<(ushort Id, byte[] Body)> Broadcasts { get; } = [];
        public List<string> Logs { get; } = [];

        public ModelColorsLook Look(EntityId entity, out uint generation) =>
            Alive.TryGetValue(entity.Value, out generation) ? ModelColorsLook.Alive : ModelColorsLook.Absent;

        public int NativeSet(ulong owner, in ModelColorsNative.Entry entry)
        {
            Drawn[entry.Entity] = entry;
            return 0;
        }

        public int NativeClear(ulong owner, uint entity, uint fadeMs)
        {
            Drawn.Remove(entity);
            Cleared.Add((entity, fadeMs));
            return 0;
        }

        public int NativeClearOwner(ulong owner)
        {
            Drawn.Clear();
            DrawCleared++;
            return 0;
        }

        public ulong CreateOwner() => _nextOwner++;
        public void SendToPeer(object peer, ushort messageId, byte[] body) => ToPeer.Add((peer, messageId, body));
        public void Broadcast(ushort messageId, byte[] body) => Broadcasts.Add((messageId, body));
        public void Log(LogLevel level, string message) => Logs.Add(message);

        /// <summary>What the other players were sent since the last look.</summary>
        public List<ModelColorsRecord> Take()
        {
            var all = new List<ModelColorsRecord>();
            foreach (var (_, body) in Broadcasts)
            {
                Assert.True(ModelColorsWire.TryDecode(body, out var reset, out var records));
                Assert.False(reset);
                all.AddRange(records);
            }
            Broadcasts.Clear();
            return all;
        }
    }

    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly MockHost _host = new();
    private ulong _mod = 101;

    public ModelColorsTests()
    {
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.ResetModelColors(_host);
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => _mod;
    }

    public void Dispose()
    {
        VisualsRuntime.Reset();
        VisualsRuntime.ResetModelColors();
    }

    private static readonly ModelColors Red = new() { Glow = new Color(255, 0, 0) };
    private static readonly ModelColors Blue = new() { Glow = new Color(0, 0, 255), Tint = new Color(100, 110, 120) };

    private void Set(uint entity, ModelColors colors) => VisualsRuntime.SetModelColors(new EntityId(entity), colors);
    private void Clear(uint entity, float fade = 0f) => VisualsRuntime.ClearModelColors(new EntityId(entity), fade);

    private void Steps(int count, int ms = 50)
    {
        for (var i = 0; i < count; i++)
        {
            _host.NowMs += ms;
            VisualsRuntime.PumpModelColors();
        }
    }

    private static ModelColorsRecord Record(uint entity, uint glow, ushort beat = 0, ushort age = 0) =>
        new(entity, glow, Rgb(255, 255, 255), 0, beat, age, 51, false);

    private static uint Rgb(uint r, uint g, uint b) => r | g << 8 | b << 16;

    [Fact]
    public void Abi_structs_match_kiln_render_header()
    {
        var repo = typeof(ModelColorsTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "KilnRepository").Value!;
        var header = File.ReadAllText(Path.Combine(repo, "native", "core", "abi", "services", "kiln_render.h"));
        Assert.Contains("offsetof(KilnRenderApi, model_colors_set) == 424", header);
        Assert.Contains("offsetof(KilnRenderApi, model_colors_status) == 448", header);
        Assert.Contains("offsetof(KilnRenderApi, texture_set_pixels) == 456", header);  // the model colours end there
        Assert.Contains("sizeof(KilnRenderModelColors) == 56", header);
        Assert.Contains("sizeof(KilnRenderModelColorsStatus) == 192", header);

        Assert.Equal(56, sizeof(ModelColorsNative.Entry));
        Assert.Equal(192, sizeof(ModelColorsNative.StatusData));
        Assert.Equal(424u, ModelColorsNative.TailOffset);
        Assert.Equal(456u, ModelColorsNative.TableSize);
        Assert.Equal(32, sizeof(ModelColorsNative.Tail));
        Assert.Equal(32, (int)Marshal.OffsetOf<ModelColorsNative.Entry>(nameof(ModelColorsNative.Entry.FadeMs)));
        Assert.Equal(44, (int)Marshal.OffsetOf<ModelColorsNative.Entry>(nameof(ModelColorsNative.Entry.PulseMs)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ModelColorsNative.StatusData>(nameof(ModelColorsNative.StatusData.Uploads)));
    }

    [Fact]
    public void Wire_round_trips_pieces_and_refuses_what_is_not_a_message()
    {
        var records = new List<ModelColorsRecord>
        {
            new(10, Rgb(1, 2, 3), Rgb(4, 5, 6), 250, 0, 0, 0, false),
            new(20, Rgb(255, 0, 9), Rgb(255, 255, 255), 0, 1000, 999, 80, false),
            ModelColorsRecord.Clear(30, 500),
        };
        var one = ModelColorsWire.Encode(records, reset: true, 64 * 1024);
        Assert.Single(one);
        Assert.True(ModelColorsWire.TryDecode(one[0], out var reset, out var back));
        Assert.True(reset);
        Assert.Equal(records, back);

        var pieces = ModelColorsWire.Encode(records, reset: true, 6 + 2 * 18 + 3);
        Assert.Equal(2, pieces.Count);
        Assert.True(ModelColorsWire.TryDecode(pieces[1], out reset, out back));
        Assert.False(reset);
        Assert.Single(back);

        var empty = ModelColorsWire.Encode([], reset: true, 64 * 1024);
        Assert.True(ModelColorsWire.TryDecode(empty[0], out reset, out back));
        Assert.True(reset);
        Assert.Empty(back);

        var good = one[0];
        Assert.True(ModelColorsWire.TryDecode([.. good, 0, 0], out _, out _));  // the transport's padding
        Assert.False(ModelColorsWire.TryDecode([.. good, 1], out _, out _));
        Assert.False(ModelColorsWire.TryDecode(good.AsSpan(0, good.Length - 1), out _, out _));
        var bad = (byte[])good.Clone();
        bad[0] = 2;
        Assert.False(ModelColorsWire.TryDecode(bad, out _, out _));
        bad = (byte[])good.Clone();
        bad[6 + 7] = 4;  // an unknown record flag
        Assert.False(ModelColorsWire.TryDecode(bad, out _, out _));
        bad = (byte[])good.Clone();
        bad[6] = bad[7] = bad[8] = bad[9] = 0;  // no entity
        Assert.False(ModelColorsWire.TryDecode(bad, out _, out _));
    }

    [Fact]
    public void Bad_values_are_refused()
    {
        Assert.Throws<ArgumentException>(() => Set(0, Red));
        Assert.Throws<ArgumentNullException>(() => Set(10, null!));
        Assert.Throws<ArgumentException>(() => Set(10, Red with { FadeSeconds = float.NaN }));
        Assert.Throws<ArgumentException>(() => Set(10, Red with { FadeSeconds = 61 }));
        Assert.Throws<ArgumentException>(() => Set(10, Red with { Duration = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => Set(10, Red with { Pulse = new ModelPulse(1.5f, 1f) }));
        Assert.Throws<ArgumentException>(() => Set(10, Red with { Pulse = new ModelPulse(0.5f, 0.01f) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Clear(10, -1));
        Assert.Empty(_host.Broadcasts);
    }

    [Fact]
    public void The_higher_priority_then_the_later_call_shows_and_the_get_says_whose()
    {
        Assert.Null(VisualsRuntime.ModelColorsOf(new EntityId(10)));
        Set(10, Red);
        var shown = VisualsRuntime.ModelColorsOf(new EntityId(10))!;
        Assert.True(shown.Mine);
        Assert.Equal(Red.Glow, shown.Colors.Glow);
        Assert.Null(shown.Colors.Duration);

        _mod = 202;
        Set(10, Blue with { Priority = -1 });
        shown = VisualsRuntime.ModelColorsOf(new EntityId(10))!;
        Assert.False(shown.Mine);
        Assert.Equal(Red.Glow, shown.Colors.Glow);

        Set(10, Blue);  // the same priority as the first mod's: the later call
        Assert.True(VisualsRuntime.ModelColorsOf(new EntityId(10))!.Mine);
        Clear(10);
        shown = VisualsRuntime.ModelColorsOf(new EntityId(10))!;
        Assert.False(shown.Mine);
        Assert.Equal(Red.Glow, shown.Colors.Glow);
        VisualsRuntime.OnOwnerUnloaded(101);
        Assert.Null(VisualsRuntime.ModelColorsOf(new EntityId(10)));
    }

    [Fact]
    public void An_end_time_shows_what_was_under_it_eased_over_its_own_fade()
    {
        Set(10, Red);
        _mod = 202;
        Set(10, Blue with { Duration = TimeSpan.FromSeconds(2), FadeSeconds = 0.5f });
        Assert.Equal(TimeSpan.FromSeconds(2), VisualsRuntime.ModelColorsOf(new EntityId(10))!.Colors.Duration);
        Steps(20);
        Assert.Equal(TimeSpan.FromSeconds(1), VisualsRuntime.ModelColorsOf(new EntityId(10))!.Colors.Duration);
        _host.Take();
        Steps(20);
        var told = Assert.Single(_host.Take());
        Assert.Equal((10u, Rgb(255, 0, 0), (ushort)500, false), (told.EntityId, told.Glow, told.FadeMs, told.IsClear));
        Assert.False(VisualsRuntime.ModelColorsOf(new EntityId(10))!.Mine);
    }

    [Fact]
    public void A_call_every_step_is_sent_at_most_four_times_a_second_and_only_when_it_changes()
    {
        for (var i = 0; i < 40; i++)  // two seconds, a new shade each step
        {
            Set(10, Red with { Glow = new Color((byte)(100 + i), 0, 0) });
            Steps(1);
        }
        Steps(10);
        var told = _host.Take();
        Assert.InRange(told.Count, 8, 10);
        Assert.Equal(Rgb(139, 0, 0), told[^1].Glow);  // the last one said arrives
        Assert.All(told.Skip(1), r => Assert.True(r.FadeMs >= 250));

        for (var i = 0; i < 40; i++)  // the same again each step: nothing to say
        {
            Set(10, Red with { Glow = new Color(139, 0, 0) });
            Steps(1);
        }
        Assert.Empty(_host.Take());

        Clear(10, 0.3f);
        Steps(10);
        var end = Assert.Single(_host.Take());
        Assert.True(end.IsClear);
        Assert.Equal(300, end.FadeMs);
    }

    [Fact]
    public void A_pulse_is_sent_once_with_the_servers_place_in_the_beat()
    {
        _host.NowMs = 100_300;
        Set(10, Red with { Pulse = new ModelPulse(0.2f, 1f) });
        Steps(1, 0);
        var told = Assert.Single(_host.Take());
        Assert.Equal((1000, 300, 51), (told.BeatMs, told.BeatAgeMs, told.BeatLow));
        for (var i = 0; i < 40; i++)
        {
            Set(10, Red with { Pulse = new ModelPulse(0.2f, 1f) });
            Steps(1);
        }
        Assert.Empty(_host.Take());
        Assert.Equal(new ModelPulse(0.2f, 1f), VisualsRuntime.ModelColorsOf(new EntityId(10))!.Colors.Pulse);
    }

    [Fact]
    public void A_creature_that_is_gone_loses_its_colours_and_a_new_one_with_its_id_gets_none()
    {
        Set(10, Red);
        Set(20, Red);
        Steps(1);
        _host.Take();
        _host.Alive.Remove(10);
        _host.Alive[20] = 2;  // another life of the same id
        Steps(10, 100);
        var told = _host.Take();
        Assert.Equal([10u, 20u], told.Select(r => r.EntityId).Order());
        Assert.All(told, r => Assert.True(r.IsClear));
        Assert.Null(VisualsRuntime.ModelColorsOf(new EntityId(10)));
        Assert.Null(VisualsRuntime.ModelColorsOf(new EntityId(20)));

        // a call that finds another life takes nothing over from the old one
        Set(30, Red with { Priority = 10 });
        _host.Alive[30] = 2;
        _mod = 202;
        Set(30, Blue);
        Assert.True(VisualsRuntime.ModelColorsOf(new EntityId(30))!.Mine);
    }

    [Fact]
    public void An_entity_not_there_yet_is_waited_for_and_one_that_never_comes_is_dropped()
    {
        Set(40, Red);
        Steps(20);
        Assert.NotNull(VisualsRuntime.ModelColorsOf(new EntityId(40)));
        _host.Alive[40] = 3;  // it is there now
        Steps(200);
        Assert.NotNull(VisualsRuntime.ModelColorsOf(new EntityId(40)));

        Set(50, Red);
        Steps(120);
        Assert.Null(VisualsRuntime.ModelColorsOf(new EntityId(50)));
    }

    [Fact]
    public void A_joining_player_gets_every_coloured_creature_in_pieces()
    {
        for (var i = 1u; i <= 300; i++)
        {
            _host.Alive[i] = 1;
            Set(i, Red);
        }
        _host.MaxWireMessageBytes = 1024;
        VisualsRuntime.SendModelColorsSnapshot("late");
        Assert.True(_host.ToPeer.Count > 1);
        var all = new List<uint>();
        for (var i = 0; i < _host.ToPeer.Count; i++)
        {
            var (_, id, body) = _host.ToPeer[i];
            Assert.Equal(ModelColorsWire.MsgSnapshot, id);
            Assert.True(body.Length <= 1024);
            Assert.True(ModelColorsWire.TryDecode(body, out var reset, out var records));
            Assert.Equal(i == 0, reset);
            all.AddRange(records.Select(r => r.EntityId));
        }
        Assert.Equal(300, all.Distinct().Count());
    }

    [Fact]
    public void A_joined_client_draws_what_it_is_sent_and_drops_it_with_the_world()
    {
        _host.IsClient = true;
        var snapshot = ModelColorsWire.Encode(
            [new(10, Rgb(255, 128, 0), Rgb(255, 255, 255), 0, 1000, 500, 51, false), new(20, Rgb(0, 0, 0), Rgb(1, 2, 3), 0, 0, 0, 0, false)],
            reset: true, 64 * 1024);
        Assert.True(VisualsRuntime.OnModelColorsMessage(false, ModelColorsWire.MsgSnapshot, snapshot[0]));
        Assert.Equal(2, _host.Drawn.Count);
        var entry = _host.Drawn[10];
        Assert.Equal(1f, entry.Glow[0]);
        Assert.Equal(128 / 255f, entry.Glow[1]);
        Assert.Equal((1000u, 500u), (entry.PulseMs, entry.PulsePhaseMs));
        var shown = VisualsRuntime.ModelColorsOf(new EntityId(10))!;
        Assert.False(shown.Mine);
        Assert.Equal(new Color(255, 128, 0), shown.Colors.Glow);

        var delta = ModelColorsWire.Encode([ModelColorsRecord.Clear(10, 400)], reset: false, 64 * 1024);
        Assert.True(VisualsRuntime.OnModelColorsMessage(false, ModelColorsWire.MsgDelta, delta[0]));
        Assert.Contains((10u, 400u), _host.Cleared);
        Assert.Null(VisualsRuntime.ModelColorsOf(new EntityId(10)));

        Assert.False(VisualsRuntime.OnModelColorsMessage(false, ModelColorsWire.MsgDelta, [9, 9]));
        Assert.False(VisualsRuntime.OnModelColorsMessage(true, ModelColorsWire.MsgDelta, delta[0]));

        _host.ClientWorldSession = 2;
        VisualsRuntime.PumpModelColorsClient();
        Assert.Empty(_host.Drawn);
        Assert.Null(VisualsRuntime.ModelColorsOf(new EntityId(20)));
    }

    [Fact]
    public void A_host_draws_at_once_and_a_new_server_world_drops_everything()
    {
        _host.IsClient = _host.IsHosting = true;
        VisualsRuntime.PumpModelColors();  // the first world
        Set(10, Red);
        Set(10, Blue);  // within the send pause: drawn here in this step all the same
        Steps(1);
        var drawn = _host.Drawn[10];
        Assert.Equal(1f, drawn.Glow[2]);
        _host.ServerWorldSession = 2;
        VisualsRuntime.PumpModelColors();
        Assert.Empty(_host.Drawn);
        Assert.Null(VisualsRuntime.ModelColorsOf(new EntityId(10)));
    }

    [Fact]
    public void Two_mods_that_both_call_every_step_do_not_make_it_flicker_for_the_others()
    {
        for (var i = 0; i < 40; i++)
        {
            _mod = 101;
            Set(10, Red);
            _mod = 202;
            Set(10, Blue);
            Steps(1);
        }
        var told = Assert.Single(_host.Take());  // the later call of the step shows, on every screen
        Assert.Equal(Rgb(0, 0, 255), told.Glow);
    }

    [Fact]
    public void A_herd_that_changes_in_one_step_is_one_message()
    {
        for (var i = 1u; i <= 20; i++)
        {
            _host.Alive[i] = 1;
            Set(i, Red);
        }
        Steps(1);
        Assert.Equal(6 + 20 * 18, Assert.Single(_host.Broadcasts).Body.Length);
    }

    [Fact]
    public void A_call_that_does_not_show_leaves_the_fade_of_the_one_that_does()
    {
        Set(10, Red);
        Steps(1);
        _host.Take();
        Set(10, Blue with { FadeSeconds = 2f });  // within the send pause: told in a moment
        _mod = 202;
        Set(10, Red with { Priority = -1 });
        Steps(10);
        var told = Assert.Single(_host.Take());
        Assert.Equal((Rgb(0, 0, 255), (ushort)2000), (told.Glow, told.FadeMs));
    }

    [Fact]
    public void Colours_set_before_the_first_step_of_a_new_server_world_stay()
    {
        Steps(1);
        Set(10, Red);
        VisualsRuntime.OnModelColorsServerStopping();
        Assert.Null(VisualsRuntime.ModelColorsOf(new EntityId(10)));
        _host.ServerWorldSession = 2;
        Set(20, Blue);
        Steps(1);
        Assert.NotNull(VisualsRuntime.ModelColorsOf(new EntityId(20)));
    }

    [Fact]
    public void What_a_joining_client_was_sent_before_its_world_began_is_drawn_in_that_world()
    {
        _host.IsClient = true;
        _host.InGame = false;
        var snapshot = ModelColorsWire.Encode([Record(10, Rgb(255, 0, 0)), Record(20, Rgb(0, 255, 0), beat: 1000, age: 900)],
            reset: true, 64 * 1024);
        Assert.True(VisualsRuntime.OnModelColorsMessage(false, ModelColorsWire.MsgSnapshot, snapshot[0]));
        _host.Drawn.Clear();  // kiln.render keeps nothing over a world's beginning
        _host.ClientWorldSession = 2;
        _host.NowMs += 300;
        VisualsRuntime.PumpModelColorsClient();
        Assert.Empty(_host.Drawn);  // still loading
        _host.InGame = true;
        VisualsRuntime.PumpModelColorsClient();
        var drawn = _host.Drawn[10];
        Assert.Equal(1f, drawn.Glow[0]);
        Assert.Equal((1000u, 200u), (_host.Drawn[20].PulseMs, _host.Drawn[20].PulsePhaseMs));  // the beat went on meanwhile
        _host.Drawn.Clear();
        VisualsRuntime.PumpModelColorsClient();
        Assert.Empty(_host.Drawn);  // once
    }

    [Fact]
    public void What_a_host_set_before_its_own_client_world_began_is_drawn_in_that_world()
    {
        _host.IsClient = _host.IsHosting = true;
        _host.InGame = false;
        Set(10, Red);
        Steps(1);
        _host.Drawn.Clear();
        _host.ClientWorldSession = 2;
        _host.InGame = true;
        VisualsRuntime.PumpModelColorsClient();
        var drawn = _host.Drawn[10];
        Assert.Equal(1f, drawn.Glow[0]);
    }

    [Fact]
    public void A_beat_too_short_to_draw_is_drawn_at_the_shortest_there_is()
    {
        _host.IsClient = true;
        var delta = ModelColorsWire.Encode([Record(10, Rgb(255, 0, 0), beat: 20, age: 19)], reset: false, 64 * 1024);
        Assert.True(VisualsRuntime.OnModelColorsMessage(false, ModelColorsWire.MsgDelta, delta[0]));
        Assert.Equal((50u, 19u), (_host.Drawn[10].PulseMs, _host.Drawn[10].PulsePhaseMs));
    }
}
