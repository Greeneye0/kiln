// SPDX-License-Identifier: MIT
// Creature models (since 0.2.0-dev.33.28): kiln:models frames (round trips and refusals) and CreatureModelSync on a
// server, a host and a joined client (fake network and native table).
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class CreatureModelTests : IDisposable
{
    private static readonly Guid Horse = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Deer = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid OwnModel = new("aaaaaaaa-0000-0000-0000-000000000000");
    private static readonly Guid Armour = new("bbbbbbbb-0000-0000-0000-000000000000");
    private static readonly Guid Cloth = new("cccccccc-0000-0000-0000-000000000000");
    private static readonly EntityId E = new(7001);

    private sealed class Fake : ICreatureModelHost
    {
        public bool Available { get; set; } = true;
        public bool IsServer { get; set; } = true;
        public bool IsClient { get; set; } = true;
        public uint ClientWorldSession { get; set; } = 1;
        public uint ServerWorldSession { get; set; } = 1;
        public int MaxMessageBytes { get; set; } = CreatureModelWire.MaxMessageBytes;
        public long NowMs { get; set; }
        public int NativeRc { get; set; } = VisualsNative.Ok;
        public readonly List<(ushort Message, byte[] Body)> Broadcasts = [];
        public readonly List<(object Peer, ushort Message, byte[] Body)> Sent = [];
        public readonly List<(CreatureModelRow[] Rows, uint Flags)> Native = [];
        public readonly Dictionary<uint, CreatureModelDrawn> States = [];
        public readonly Dictionary<uint, Guid> Templates = [];
        public readonly List<CreatureModelChangedEvent> Events = [];
        public readonly List<string> Logs = [];

        public void Broadcast(ushort message, byte[] body) => Broadcasts.Add((message, body));
        public void Send(object peer, ushort message, byte[] body) => Sent.Add((peer, message, body));

        public int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags)
        {
            Native.Add(([.. rows], flags));
            return NativeRc;
        }

        public int StateRc = VisualsNative.Ok;
        public int NativeState(uint entity, out CreatureModelDrawn state) =>
            !States.TryGetValue(entity, out state) ? VisualsNative.ErrNotFound : StateRc;

        public Guid? ModelOf(GameModelRef model) => model.Key == "prop:Barding" ? Armour : null;
        public Guid? Template(EntityId entity) => Templates.TryGetValue(entity.Value, out var t) ? t : null;
        public bool InClientWorld(EntityId entity) => Templates.ContainsKey(entity.Value);
        public string? Why;
        public string? NativeWhy(uint entity) => Why;
        public void Raise(CreatureModelChangedEvent ev) => Events.Add(ev);
        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");

        public void Draw(uint entity, CreatureModelState state, uint revision, Guid drawn, uint reason = 0) =>
            States[entity] = new CreatureModelDrawn(state, reason, revision, OwnModel, drawn);
    }

    private readonly Fake _host = new();

    public CreatureModelTests()
    {
        _host.Templates[E.Value] = Horse;
        CreatureModelSync.Reset(_host);
    }

    public void Dispose() => CreatureModelSync.Reset();

    private static CreatureModelRow Row(uint entity = 7001, Guid? model = null, string? variant = null) =>
        new(entity, Horse, model ?? Armour, variant);

    // ---- kiln:models ----

    [Fact]
    public void Rows_round_trip_in_a_reset_snapshot_and_in_sets()
    {
        CreatureModelRow[] rows = [Row(), Row(7002, Guid.Empty, "mod:striped"), Row(7003, Cloth, "ünï")];
        var snapshot = Assert.Single(CreatureModelWire.EncodeSnapshot(rows, CreatureModelWire.MaxMessageBytes));
        Assert.True(CreatureModelWire.TryDecodeRows(snapshot, true, out var reset, out var got));
        Assert.True(reset);
        Assert.Equal(rows, got);
        var set = Assert.Single(CreatureModelWire.EncodeSet(rows, CreatureModelWire.MaxMessageBytes));
        Assert.True(CreatureModelWire.TryDecodeRows(set, false, out reset, out got));
        Assert.False(reset);
        Assert.Equal(rows, got);
        var empty = Assert.Single(CreatureModelWire.EncodeSnapshot([], CreatureModelWire.MaxMessageBytes));
        Assert.True(CreatureModelWire.TryDecodeRows(empty, true, out reset, out got));
        Assert.True(reset);
        Assert.Empty(got);
    }

    [Fact]
    public void Small_frames_split_and_only_the_first_resets()
    {
        var rows = Enumerable.Range(1, 10).Select(i => Row((uint)i)).ToList();
        var frames = CreatureModelWire.EncodeSnapshot(rows, 100);
        Assert.True(frames.Count > 1);
        var seen = new List<CreatureModelRow>();
        for (var i = 0; i < frames.Count; i++)
        {
            Assert.True(frames[i].Length <= 100);
            Assert.True(CreatureModelWire.TryDecodeRows(frames[i], true, out var reset, out var got));
            Assert.Equal(i == 0, reset);
            seen.AddRange(got);
        }
        Assert.Equal(rows, seen);
        var clears = CreatureModelWire.EncodeClear(rows.Select(r => r.Entity).ToList(), 16);
        var cleared = new List<uint>();
        foreach (var f in clears)
        {
            Assert.True(CreatureModelWire.TryDecodeClear(f, out var entities));
            cleared.AddRange(entities);
        }
        Assert.Equal(rows.Select(r => r.Entity), cleared);
    }

    [Fact]
    public void A_variant_too_long_for_a_row_is_not_sent()
    {
        Assert.Null(CreatureModelWire.Sendable(new string('v', CreatureModelWire.MaxVariantBytes + 1)));
        Assert.Equal(new string('v', CreatureModelWire.MaxVariantBytes),
            CreatureModelWire.Sendable(new string('v', CreatureModelWire.MaxVariantBytes)));
        var frame = Assert.Single(CreatureModelWire.EncodeSet([Row(variant: new string('é', 33))], CreatureModelWire.MaxMessageBytes));
        Assert.True(CreatureModelWire.TryDecodeRows(frame, false, out _, out var got));
        Assert.Null(got[0].Variant);
    }

    [Fact]
    public void Broken_frames_are_refused_whole()
    {
        var good = CreatureModelWire.EncodeSet([Row(variant: "a"), Row(7002)], CreatureModelWire.MaxMessageBytes)[0];
        for (var cut = 0; cut < good.Length; cut++)
            Assert.False(CreatureModelWire.TryDecodeRows(good.AsSpan(0, cut), false, out _, out _), $"cut at {cut}");
        byte[] With(int at, byte value)
        {
            var copy = (byte[])good.Clone();
            copy[at] = value;
            return copy;
        }
        Assert.False(CreatureModelWire.TryDecodeRows(With(0, 2), false, out _, out _));   // another format
        Assert.False(CreatureModelWire.TryDecodeRows(With(1, 1), false, out _, out _));   // reset on a set
        Assert.False(CreatureModelWire.TryDecodeRows(With(1, 2), true, out _, out _));    // unknown flag
        Assert.False(CreatureModelWire.TryDecodeRows(With(2, 3), false, out _, out _));   // a row too many
        Assert.False(CreatureModelWire.TryDecodeRows(With(2, 1), false, out _, out _));   // a row too few
        Assert.False(CreatureModelWire.TryDecodeRows([.. good, 1], false, out _, out _)); // bytes left over
        var zero = CreatureModelWire.EncodeSet([Row(0)], CreatureModelWire.MaxMessageBytes)[0];
        Assert.False(CreatureModelWire.TryDecodeRows(zero, false, out _, out _));
        var bare = CreatureModelWire.EncodeSet([Row(model: Guid.Empty)], CreatureModelWire.MaxMessageBytes)[0];
        Assert.False(CreatureModelWire.TryDecodeRows(bare, false, out _, out _));       // says nothing
        var noTemplate = CreatureModelWire.EncodeSet([Row() with { Template = Guid.Empty }], CreatureModelWire.MaxMessageBytes)[0];
        Assert.False(CreatureModelWire.TryDecodeRows(noTemplate, false, out _, out _));

        var clear = CreatureModelWire.EncodeClear([1, 2], CreatureModelWire.MaxMessageBytes)[0];
        for (var cut = 0; cut < clear.Length; cut++)
            Assert.False(CreatureModelWire.TryDecodeClear(clear.AsSpan(0, cut), out _), $"cut at {cut}");
        var zeroClear = CreatureModelWire.EncodeClear([0], CreatureModelWire.MaxMessageBytes)[0];
        Assert.False(CreatureModelWire.TryDecodeClear(zeroClear, out _));
    }

    // ---- the server ----

    [Fact]
    public void A_host_draws_at_once_tells_the_others_and_a_late_joiner_gets_everything()
    {
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, "v"));
        var (rows, flags) = Assert.Single(_host.Native);
        Assert.Equal(new CreatureModelRow(E.Value, Horse, Armour, "v"), Assert.Single(rows));
        Assert.Equal(0u, flags);
        var (message, body) = Assert.Single(_host.Broadcasts);
        Assert.Equal(CreatureModelWire.MsgSet, message);
        Assert.True(CreatureModelWire.TryDecodeRows(body, false, out _, out var got));
        Assert.Equal(Armour, got[0].Model);

        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, "v"));  // the same again says nothing
        Assert.Single(_host.Broadcasts);

        var peer = new object();
        CreatureModelSync.SendSnapshot(peer);
        var sent = Assert.Single(_host.Sent);
        Assert.Same(peer, sent.Peer);
        Assert.Equal(CreatureModelWire.MsgSnapshot, sent.Message);
        Assert.True(CreatureModelWire.TryDecodeRows(sent.Body, true, out var reset, out got));
        Assert.True(reset);
        Assert.Equal(Armour, Assert.Single(got).Model);

        _host.Broadcasts.Clear();
        _host.Native.Clear();
        Assert.Null(CreatureModelSync.Publish(E, Horse, Guid.Empty, null));
        Assert.Equal(Guid.Empty, Assert.Single(Assert.Single(_host.Native).Rows).Model);
        var clear = Assert.Single(_host.Broadcasts);
        Assert.Equal(CreatureModelWire.MsgClear, clear.Message);
        Assert.Empty(CreatureModelSync.Held);
    }

    [Fact]
    public void A_dedicated_server_only_tells_and_reads_back_what_it_tells()
    {
        _host.IsClient = false;
        _host.Draw(E.Value, CreatureModelState.Own, 0, OwnModel);
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, null));
        Assert.Empty(_host.Native);
        Assert.Single(_host.Broadcasts);
        Assert.True(CreatureModelSync.TryGet(E, out var info));
        Assert.Equal(CreatureModelState.Chosen, info.State);
        Assert.Equal(GameModelRef.Model(Armour), info.Model);
        Assert.Equal(GameModelRef.Model(OwnModel), info.OwnModel);
        Assert.Equal(GameModelRef.Model(Armour), info.Chosen);
    }

    [Theory]
    [InlineData(1u, "no such model")]
    [InlineData(2u, "another skeleton")]
    [InlineData(6u, "own model")]
    public void A_model_this_game_cannot_draw_is_refused_and_nothing_changes(uint reason, string words)
    {
        _host.Draw(E.Value, CreatureModelState.Refused, 1, OwnModel, reason);
        var why = CreatureModelSync.Publish(E, Horse, Armour, null);
        Assert.Contains(words, why);
        Assert.Empty(CreatureModelSync.Held);
        Assert.Empty(_host.Broadcasts);
        Assert.Equal(Guid.Empty, _host.Native[^1].Rows[0].Model);  // the native row is taken back
    }

    [Fact]
    public void A_refused_change_keeps_the_model_it_had()
    {
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, null));
        _host.Draw(E.Value, CreatureModelState.Refused, 2, OwnModel, 2);
        Assert.NotNull(CreatureModelSync.Publish(E, Horse, Cloth, null));
        Assert.Equal(Armour, CreatureModelSync.Held[E.Value].Model);
        Assert.Equal(Armour, _host.Native[^1].Rows[0].Model);
    }

    [Fact]
    public void A_creature_that_is_gone_is_forgotten_after_two_looks_and_a_new_world_drops_all()
    {
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, null));
        var other = new EntityId(7002);
        _host.Templates[other.Value] = Horse;
        Assert.Null(CreatureModelSync.Publish(other, Horse, Cloth, null));
        CreatureModelSync.ServerTick();
        _host.Templates[E.Value] = Deer;  // the id names another creature now
        for (var i = 0; i < 2; i++)
        {
            _host.NowMs += 1500;
            CreatureModelSync.ServerTick();
        }
        Assert.Equal([other.Value], CreatureModelSync.Held.Keys);

        var dropped = 0;
        CreatureModelSync.ServerReset += Count;
        try
        {
            _host.Broadcasts.Clear();
            _host.ServerWorldSession = 2;
            CreatureModelSync.ServerTick();
        }
        finally { CreatureModelSync.ServerReset -= Count; }
        Assert.Equal(1, dropped);
        Assert.Empty(CreatureModelSync.Held);
        Assert.Equal(CreatureModelWire.MsgClear, Assert.Single(_host.Broadcasts).Message);
        Assert.Equal(VisualsNative.CreatureModelsReplace | VisualsNative.CreatureModelsDrop, _host.Native[^1].Flags);

        void Count() => dropped++;
    }

    [Fact]
    public void A_model_chosen_at_the_start_of_the_next_hosted_world_stays()
    {
        CreatureModelSync.ServerTick();
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, null));
        CreatureModelSync.ServerStopping();
        Assert.Empty(CreatureModelSync.Held);

        _host.ServerWorldSession = 2;
        Assert.Null(CreatureModelSync.Publish(E, Horse, Cloth, null));  // in ServerStarted, before the first tick
        CreatureModelSync.ServerTick();
        Assert.Equal(Cloth, CreatureModelSync.Held[E.Value].Model);
        Assert.Equal(Cloth, Assert.Single(_host.Native[^1].Rows).Model);
    }

    [Fact]
    public void Rows_go_to_the_native_table_again_when_creature_models_come_back_on()
    {
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, null));
        CreatureModelSync.ClientTick();
        var calls = _host.Native.Count;
        _host.Available = false;  // native forgot its rows
        CreatureModelSync.ClientTick();
        Assert.Equal(calls, _host.Native.Count);
        _host.Available = true;
        CreatureModelSync.ClientTick();
        Assert.Equal(calls + 1, _host.Native.Count);
        Assert.Equal(E.Value, Assert.Single(_host.Native[^1].Rows).Entity);
        CreatureModelSync.ClientTick();
        Assert.Equal(calls + 1, _host.Native.Count);
    }

    [Fact]
    public void Rows_of_a_world_that_ended_on_another_thread_go_at_the_next_step()
    {
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, null));
        CreatureModelSync.ClientTick();
        _host.NativeRc = VisualsNative.ErrWrongThread;
        CreatureModelSync.ServerStopping();
        _host.NativeRc = VisualsNative.Ok;
        var calls = _host.Native.Count;
        CreatureModelSync.ClientTick();
        CreatureModelSync.ClientTick();
        Assert.Equal(calls + 1, _host.Native.Count);
        Assert.Equal(VisualsNative.CreatureModelsReplace | VisualsNative.CreatureModelsDrop, _host.Native[^1].Flags);
        Assert.Empty(_host.Native[^1].Rows);
    }

    [Fact]
    public void Rows_of_an_ended_world_go_before_a_row_of_the_next_one_comes()
    {
        const uint drop = VisualsNative.CreatureModelsReplace | VisualsNative.CreatureModelsDrop;
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, null));
        CreatureModelSync.ClientTick();
        _host.NativeRc = VisualsNative.ErrWrongThread;
        CreatureModelSync.ServerStopping();
        var before = _host.Native.Count;

        _host.ServerWorldSession = 2;
        _host.NativeRc = VisualsNative.ErrUnavailable;  // the new world's game data isn't there yet: it takes no new row
        Assert.Null(CreatureModelSync.Publish(new EntityId(7002), Horse, Cloth, null));
        CreatureModelSync.ServerTick();
        CreatureModelSync.ClientTick();
        var calls = _host.Native.Skip(before).ToList();
        Assert.Equal(drop, calls[0].Flags);
        Assert.Empty(calls[0].Rows);
        Assert.All(calls.Skip(1), c => Assert.Equal(7002u, Assert.Single(c.Rows).Entity));
        Assert.Equal(Cloth, CreatureModelSync.Held[7002].Model);
    }

    [Fact]
    public void A_model_chosen_while_the_world_ends_goes_with_it()
    {
        CreatureModelSync.ServerTick();
        CreatureModelSync.ServerStopping();
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, null));  // a mod's own ServerStopping, after this one's
        _host.ServerWorldSession = 2;
        CreatureModelSync.ServerTick();
        Assert.Empty(CreatureModelSync.Held);
        Assert.Equal(VisualsNative.CreatureModelsReplace | VisualsNative.CreatureModelsDrop, _host.Native[^1].Flags);
    }

    // ---- a joined client ----

    private void Join()
    {
        _host.IsServer = false;
        _host.IsClient = true;
    }

    private void Receive(params CreatureModelRow[] rows) => Assert.True(CreatureModelSync.OnFrame(true, CreatureModelWire.MsgSet,
        CreatureModelWire.EncodeSet(rows, CreatureModelWire.MaxMessageBytes)[0]));

    [Fact]
    public void A_joined_client_draws_what_the_server_sends_and_drops_it_with_its_world()
    {
        Join();
        CreatureModelSync.ClientTick();
        Receive(Row(), Row(7002, Guid.Empty, "v"));
        var (rows, flags) = _host.Native[^1];
        Assert.Equal(VisualsNative.CreatureModelsReplace, flags);
        Assert.Equal(E.Value, Assert.Single(rows).Entity);  // a row with only a variant draws nothing
        Assert.Equal(2, CreatureModelSync.ClientRows.Count);

        Assert.True(CreatureModelSync.OnFrame(true, CreatureModelWire.MsgClear,
            CreatureModelWire.EncodeClear([E.Value], CreatureModelWire.MaxMessageBytes)[0]));
        Assert.Empty(_host.Native[^1].Rows);
        Assert.False(CreatureModelSync.OnFrame(true, CreatureModelWire.MsgSet, [1, 0, 1, 0]));
        Assert.False(CreatureModelSync.OnFrame(true, 9, [1, 0, 0, 0]));
        Assert.False(CreatureModelSync.OnFrame(false, CreatureModelWire.MsgClear,
            CreatureModelWire.EncodeClear([7002], CreatureModelWire.MaxMessageBytes)[0]));  // only from the server
        Assert.Single(CreatureModelSync.ClientRows);

        _host.ClientWorldSession = 2;
        CreatureModelSync.ClientTick();
        Assert.Empty(CreatureModelSync.ClientRows);
        Assert.Equal(VisualsNative.CreatureModelsReplace | VisualsNative.CreatureModelsDrop, _host.Native[^1].Flags);

        Receive(Row());
        CreatureModelSync.Disconnected();
        Assert.Empty(CreatureModelSync.ClientRows);
        Assert.Equal(VisualsNative.CreatureModelsReplace | VisualsNative.CreatureModelsDrop, _host.Native[^1].Flags);
    }

    [Fact]
    public void What_a_server_sent_goes_when_this_game_hosts_though_nobody_said_it_left()
    {
        Join();
        Receive(Row());
        CreatureModelSync.ClientTick();
        var before = _host.Native.Count;
        _host.IsServer = true;
        Assert.Null(CreatureModelSync.Publish(new EntityId(7002), Horse, Cloth, null));
        CreatureModelSync.ClientTick();
        Assert.Empty(CreatureModelSync.ClientRows);
        Assert.Contains(_host.Native.Skip(before), c =>
            c.Flags == (VisualsNative.CreatureModelsReplace | VisualsNative.CreatureModelsDrop));
        Assert.Equal(7002u, Assert.Single(_host.Native[^1].Rows).Entity);
    }

    [Fact]
    public void A_table_that_cannot_take_the_rows_yet_is_tried_again()
    {
        Join();
        _host.NativeRc = VisualsNative.ErrUnavailable;
        Receive(Row());
        var tries = _host.Native.Count;
        CreatureModelSync.ClientTick();
        Assert.True(_host.Native.Count > tries);
        _host.NativeRc = VisualsNative.Ok;
        CreatureModelSync.ClientTick();
        tries = _host.Native.Count;
        CreatureModelSync.ClientTick();
        Assert.Equal(tries, _host.Native.Count);
    }

    // ---- the event and what a mod reads ----

    [Fact]
    public void The_event_comes_once_per_change_and_only_when_the_new_model_is_drawn()
    {
        _host.Draw(E.Value, CreatureModelState.Loading, 1, OwnModel);
        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, null));
        CreatureModelSync.ClientTick();
        Assert.Empty(_host.Events);

        _host.Draw(E.Value, CreatureModelState.Chosen, 2, Armour);
        CreatureModelSync.ClientTick();
        CreatureModelSync.ClientTick();
        var ev = Assert.Single(_host.Events);
        Assert.Equal((E, GameModelRef.Model(OwnModel), GameModelRef.Model(Armour)), (ev.Entity, ev.Before, ev.Now));

        _host.Draw(E.Value, CreatureModelState.Loading, 2, Armour);
        Assert.Null(CreatureModelSync.Publish(E, Horse, Cloth, null));
        CreatureModelSync.ClientTick();
        Assert.Single(_host.Events);
        _host.Draw(E.Value, CreatureModelState.Chosen, 3, Cloth);
        CreatureModelSync.ClientTick();
        Assert.Equal(GameModelRef.Model(Armour), _host.Events[^1].Before);
        Assert.Equal(GameModelRef.Model(Cloth), _host.Events[^1].Now);

        _host.Draw(E.Value, CreatureModelState.Own, 4, OwnModel);
        Assert.Null(CreatureModelSync.Publish(E, Horse, Guid.Empty, null));
        CreatureModelSync.ClientTick();
        Assert.Equal(3, _host.Events.Count);
        Assert.Equal(GameModelRef.Model(OwnModel), _host.Events[^1].Now);
    }

    [Fact]
    public void A_creature_that_comes_into_view_is_loading_until_drawn_and_raises_nothing()
    {
        Join();
        _host.Draw(E.Value, CreatureModelState.Own, 0, OwnModel);  // the row hasn't reached the table's answer yet
        Receive(Row());
        Assert.True(CreatureModelSync.TryGet(E, out var info));
        Assert.Equal(CreatureModelState.Loading, info.State);
        _host.Draw(E.Value, CreatureModelState.Loading, 0, OwnModel);
        CreatureModelSync.ClientTick();
        Assert.True(CreatureModelSync.TryGet(E, out info));
        Assert.Equal(CreatureModelState.Loading, info.State);

        _host.Draw(E.Value, CreatureModelState.Chosen, 1, Armour);  // its first body wears it
        CreatureModelSync.ClientTick();
        Assert.True(CreatureModelSync.TryGet(E, out info));
        Assert.Equal(CreatureModelState.Chosen, info.State);
        Assert.Equal(GameModelRef.Model(Armour), info.Model);
        Assert.Empty(_host.Events);
    }

    [Fact]
    public void A_change_not_shown_after_five_seconds_in_view_is_logged_once_with_the_reason()
    {
        Join();
        const string why = "met by the drawing program 0 times, by Kiln's stage for creatures drawn once 4, still loading 3";
        _host.Why = why;
        _host.Draw(E.Value, CreatureModelState.Loading, 0, OwnModel);
        Receive(Row());
        for (var i = 0; i < 6; i++)
        {
            _host.NowMs += 2000;
            CreatureModelSync.ClientTick();
        }
        var line = Assert.Single(_host.Logs, l => l.Contains("its look hasn't changed"));
        Assert.EndsWith($"{E.Value} has been here for 5 s and its look hasn't changed: {why}", line);
    }

    [Fact]
    public void A_drawn_or_refused_change_says_which_model_and_what_met_the_creature()
    {
        Join();
        const string how = "met by the drawing program 0 times, by Kiln's stage for creatures drawn once 4";
        _host.Why = how;
        for (uint i = 0; i < 30; i++)
        {
            _host.Templates[8000 + i] = Horse;
            Receive(Row(8000 + i));
            _host.Draw(8000 + i, CreatureModelState.Chosen, 1, Armour);
        }
        _host.NowMs += 120;
        CreatureModelSync.ClientTick();
        CreatureModelSync.ClientTick();
        var drawn = _host.Logs.Where(l => l.Contains("ms after it was set")).ToList();
        Assert.Equal(30, drawn.Count);
        Assert.EndsWith($"8000 drawn 120 ms after it was set, with model {Armour} ({how})", drawn[0]);
        Assert.Equal(20, drawn.Count(l => l.EndsWith($"({how})")));  // a herd says it once, not three hundred times

        _host.Draw(E.Value, CreatureModelState.Refused, 1, OwnModel, 5);
        Receive(Row());
        CreatureModelSync.ClientTick();
        CreatureModelSync.ClientTick();
        Assert.Single(_host.Logs, l => l.EndsWith($"{E.Value} keeps its own look: the game kept the old body ({how})"));
    }

    [Theory]
    [InlineData(CreatureModelState.Own, 0, "this game's table has no row for it")]
    [InlineData(CreatureModelState.Loading, VisualsNative.ErrUnavailable, "Kiln can't read its look (code ")]
    public void A_change_that_reaches_no_table_is_logged_once(CreatureModelState state, int rc, string reason)
    {
        Join();
        _host.Draw(E.Value, state, 0, OwnModel);
        _host.StateRc = rc;
        Receive(Row());
        for (var i = 0; i < 6; i++)
        {
            _host.NowMs += 2000;
            CreatureModelSync.ClientTick();
        }
        Assert.Contains(reason, Assert.Single(_host.Logs, l => l.Contains("its look hasn't changed")));
    }

    [Fact]
    public void The_five_seconds_count_from_when_the_creature_is_in_view()
    {
        Join();
        _host.Draw(E.Value, CreatureModelState.Loading, 0, OwnModel);
        Receive(Row());
        var template = _host.Templates[E.Value];
        _host.Templates.Remove(E.Value);  // not streamed in yet
        for (var i = 0; i < 6; i++)
        {
            _host.NowMs += 2000;
            CreatureModelSync.ClientTick();
        }
        Assert.DoesNotContain(_host.Logs, l => l.Contains("its look hasn't changed"));
        _host.Templates[E.Value] = template;
        CreatureModelSync.ClientTick();  // in view now: the clock starts here
        _host.NowMs += 4000;
        CreatureModelSync.ClientTick();
        Assert.DoesNotContain(_host.Logs, l => l.Contains("its look hasn't changed"));
        _host.NowMs += 1000;
        CreatureModelSync.ClientTick();
        Assert.Single(_host.Logs, l => l.EndsWith("its look hasn't changed: Kiln can't say why in this game"));
    }

    [Fact]
    public void A_later_change_that_does_not_show_is_logged_too()
    {
        Join();
        _host.Draw(E.Value, CreatureModelState.Loading, 0, OwnModel);
        Receive(Row());
        CreatureModelSync.ClientTick();
        _host.Draw(E.Value, CreatureModelState.Chosen, 1, Armour);
        CreatureModelSync.ClientTick();
        const string why = "met by the drawing program 0 times, by Kiln's stage for creatures drawn once 0";
        _host.Why = why;
        _host.Draw(E.Value, CreatureModelState.Loading, 1, Armour);  // another model, never shown
        Receive(Row(model: Cloth));
        for (var i = 0; i < 4; i++)
        {
            _host.NowMs += 2000;
            CreatureModelSync.ClientTick();
        }
        Assert.Single(_host.Logs, l => l.EndsWith(why));
    }

    [Fact]
    public void TryGet_returns_false_when_native_cannot_name_a_creatures_own_model()
    {
        _host.Templates[E.Value] = Horse;
        _host.States[E.Value] = new(CreatureModelState.Refused, 6, 0, Guid.Empty, Guid.Empty);
        Assert.False(CreatureModelSync.TryGet(E, out _));
    }

    [Fact]
    public void TryGet_answers_for_a_creature_nobody_changed_and_not_for_a_stale_row()
    {
        _host.Draw(E.Value, CreatureModelState.Own, 0, OwnModel);
        Assert.True(CreatureModelSync.TryGet(E, out var info));
        Assert.Equal((CreatureModelState.Own, Horse, GameModelRef.Model(OwnModel)), (info.State, info.Template, info.Model));
        Assert.True(info.Chosen.IsNone);
        Assert.Null(info.Variant);

        Assert.Null(CreatureModelSync.Publish(E, Horse, Armour, "v"));
        _host.Templates[E.Value] = Deer;  // the id names another creature now
        Assert.True(CreatureModelSync.TryGet(E, out info));
        Assert.True(info.Chosen.IsNone);
        Assert.Null(info.Variant);

        Assert.False(CreatureModelSync.TryGet(new EntityId(9999), out _));
        Assert.False(CreatureModelSync.TryGet(EntityId.None, out _));
        _host.Available = false;
        Assert.False(CreatureModelSync.TryGet(E, out _));
    }

    [Fact]
    public void A_model_reference_is_taken_as_named_or_looked_up()
    {
        Assert.Equal(Cloth, CreatureModelSync.ModelOf(GameModelRef.Model(Cloth)));
        Assert.Equal(Armour, CreatureModelSync.ModelOf(GameModelRef.Prop("Barding")));
        Assert.Throws<ArgumentException>(() => CreatureModelSync.ModelOf(GameModelRef.Prop("Nothing")));
        Assert.Throws<ArgumentException>(() => CreatureModelSync.ModelOf(GameModelRef.None));
    }
}
