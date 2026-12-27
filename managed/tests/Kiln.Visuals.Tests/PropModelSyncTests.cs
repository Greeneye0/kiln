// SPDX-License-Identifier: MIT
// Placed pieces' models over the wire (PropModelSync, since 1.0.0): a base changed at once goes out in one frame and one
// native call, a player who joins gets all of it, and how long that takes.
using System.Diagnostics;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class PropModelSyncTests : IDisposable
{
    private static readonly Guid Shelf = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ShelfModel = new("aaaaaaaa-0000-0000-0000-000000000000");
    private static readonly Guid Full = new("bbbbbbbb-0000-0000-0000-000000000000");
    private static readonly Guid Half = new("cccccccc-0000-0000-0000-000000000000");
    private const uint Replace = VisualsNative.CreatureModelsReplace;

    private sealed class Game : ICreatureModelHost
    {
        public bool Available => true;
        public bool IsServer { get; set; } = true;
        public bool IsClient { get; set; }
        public uint ClientWorldSession { get; set; } = 1;
        public uint ServerWorldSession { get; set; } = 1;
        public int MaxMessageBytes => CreatureModelWire.MaxMessageBytes;
        public long NowMs { get; set; }
        public readonly List<(ushort Message, byte[] Body)> Sent = [];
        public readonly List<(ushort Message, byte[] Body)> ToOne = [];
        public readonly List<(CreatureModelRow[] Rows, uint Flags)> Native = [];
        public readonly Dictionary<uint, CreatureModelDrawn> States = [];
        public readonly HashSet<uint> Gone = [];
        public readonly List<PropModelChangedEvent> Events = [];
        public readonly List<string> Lines = [];
        public int TemplateReads;
        public int StateReads;
        public ulong CurrentSerial;
        public Action? DuringNative, Changed;
        public bool Busy;
        public ulong Serial(EntityId entity) => CurrentSerial;
        public bool TrySend(object peer, ushort message, byte[] body)
        {
            if (Busy) return false;
            Send(peer, message, body);
            return true;
        }

        public void Broadcast(ushort message, byte[] body) => Sent.Add((message, body));
        public void Send(object peer, ushort message, byte[] body) => ToOne.Add((message, body));
        public int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags)
        {
            Native.Add(([.. rows], flags));
            DuringNative?.Invoke();
            return VisualsNative.Ok;
        }
        public int NativeState(uint entity, out CreatureModelDrawn state)
        {
            StateReads++;
            return States.TryGetValue(entity, out state) ? VisualsNative.Ok : VisualsNative.ErrNotFound;
        }
        public Guid? ModelOf(GameModelRef model) => null;
        public Guid? Template(EntityId entity)
        {
            TemplateReads++;
            return Gone.Contains(entity.Value) ? null : Shelf;
        }
        public bool InClientWorld(EntityId entity) => !Gone.Contains(entity.Value);
        public string? NativeWhy(uint entity) => null;
        public void Raise(CreatureModelChangedEvent ev) => throw new InvalidOperationException("a creature's event for a piece");
        public void Raise(PropModelChangedEvent ev)
        {
            Events.Add(ev);
            Changed?.Invoke();
        }
        public void Log(LogLevel level, string text) => Lines.Add($"{level} {text}");
    }

    private readonly Game _game = new();
    private readonly ITestOutputHelper _out;
    private static ModelSync Sync => PropModelSync.Sync;

    public PropModelSyncTests(ITestOutputHelper output)
    {
        _out = output;
        Sync.Reset(_game);
    }

    public void Dispose() => Sync.Reset();

    private static void Choose(uint piece, Guid model) => Assert.Null(Sync.Publish(new EntityId(piece), Shelf, model, null));

    private static CreatureModelRow[] Rows((ushort Message, byte[] Body) frame)
    {
        Assert.True(CreatureModelWire.TryDecodeRows(frame.Body, frame.Message == CreatureModelWire.MsgSnapshot, out _, out var rows));
        return rows;
    }

    [Fact]
    public void A_base_changed_in_one_step_goes_out_in_one_frame()
    {
        for (var e = 1u; e <= 300; e++) Choose(e, Full);
        Assert.Empty(_game.Sent);  // nothing before the step's end
        Sync.ServerTick();
        var frame = Assert.Single(_game.Sent);
        Assert.Equal(300, Rows(frame).Length);
        Assert.Equal(4 + 300 * 37, frame.Body.Length);  // 11 KB for 300 pieces
        Assert.Empty(_game.Native);  // a dedicated server draws nothing

        _game.Sent.Clear();
        for (var i = 0; i < 50; i++) Sync.ServerTick();
        Assert.Empty(_game.Sent);  // and then nothing

        Choose(7, Half);
        Choose(7, Full);
        Choose(8, Half);
        Choose(9, Guid.Empty);
        Sync.ServerTick();
        Assert.Equal([CreatureModelWire.MsgClear, CreatureModelWire.MsgSet], _game.Sent.Select(s => s.Message));
        Assert.Equal([7u, 8u], Rows(_game.Sent[1]).Select(r => r.Entity).Order());  // the last word on each, once
    }

    [Fact]
    public void A_player_who_joins_gets_every_changed_piece()
    {
        for (var e = 1u; e <= 2000; e++) Choose(e, Full);
        Sync.SendSnapshot(new object());
        Assert.Single(_game.ToOne);
        for (int i = 0; i < 20; i++) Sync.ServerTick();
        Assert.All(_game.ToOne, f => Assert.InRange(f.Body.Length, 1, 16384));
        var frames = _game.ToOne.ToArray();

        var client = new Game { IsServer = false, IsClient = true };
        Sync.Reset(client);
        foreach (var (message, body) in frames) Assert.True(Sync.OnFrame(true, message, body));
        Assert.Equal(2000, Sync.ClientRows.Count);
        Assert.Empty(client.Native);
        Sync.ClientTick();
        Assert.Single(client.Native);
        Assert.Equal(2000, client.Native[^1].Rows.Length);
        Assert.Equal(Replace, client.Native[^1].Flags);
        Assert.False(Sync.OnFrame(false, frames[0].Message, frames[0].Body));  // a player can't tell the server
    }

    [Fact]
    public void A_full_world_joins_in_steps_with_live_rows_and_no_second_reset()
    {
        for (var e = 1u; e <= PropModelSync.MaxRows; e++) Choose(e, Full);
        _game.Busy = true;
        Sync.SendSnapshot(new object());
        Assert.Empty(_game.ToOne);
        _game.Busy = false;
        Sync.ServerTick();
        Assert.Single(_game.ToOne);
        Choose(8100, Half);
        Choose(8101, Guid.Empty);
        for (var i = 0; i < 24; i++)
        {
            var count = _game.ToOne.Count;
            Sync.ServerTick();
            Assert.InRange(_game.ToOne.Count - count, 0, 1);
        }
        Assert.Equal(CreatureModelWire.MsgSnapshot, _game.ToOne[0].Message);
        Assert.All(_game.ToOne.Skip(1), f => Assert.Equal(CreatureModelWire.MsgSet, f.Message));
        Assert.All(_game.ToOne.Concat(_game.Sent), f => Assert.InRange(f.Body.Length, 1, 16384));
        var joined = _game.ToOne.SelectMany(Rows).ToDictionary(r => r.Entity);
        Assert.Equal(PropModelSync.MaxRows - 1, joined.Count);
        Assert.Equal(Half, joined[8100].Model);
        Assert.False(joined.ContainsKey(8101));
        Sync.SendSnapshot(new object());
        var sent = _game.ToOne.Count;
        Sync.ServerStopping();
        Sync.ServerTick();
        Assert.Equal(sent, _game.ToOne.Count);
    }

    [Fact]
    public void A_snapshot_that_beats_the_world_change_drops_the_previous_world_before_reusing_an_id()
    {
        _game.IsServer = false;
        _game.IsClient = true;
        void Snapshot(Guid model)
        {
            var frame = Assert.Single(CreatureModelWire.EncodeSnapshot([new CreatureModelRow(1, Shelf, model, null)], 4096));
            Assert.True(Sync.OnFrame(true, CreatureModelWire.MsgSnapshot, frame));
            Sync.ClientTick();
        }
        Snapshot(Full);
        _game.Native.Clear();
        _game.ClientWorldSession++;
        Snapshot(Half);
        Assert.Equal(2, _game.Native.Count);
        Assert.Equal(Replace | VisualsNative.CreatureModelsDrop, _game.Native[0].Flags);
        Assert.Equal(Half, Assert.Single(_game.Native[1].Rows).Model);
    }

    [Fact]
    public void A_client_leaving_host_mode_drops_the_host_table_before_drawing_the_joined_server()
    {
        _game.IsClient = true;
        Choose(1, Full);
        Sync.ClientTick();
        _game.Native.Clear();
        _game.IsServer = false;
        _game.ServerWorldSession = 0;
        var frame = Assert.Single(CreatureModelWire.EncodeSnapshot([new CreatureModelRow(1, Shelf, Half, null)], 4096));
        Assert.True(Sync.OnFrame(true, CreatureModelWire.MsgSnapshot, frame));
        Sync.ServerTick();
        Sync.ClientTick();
        Assert.Equal(2, _game.Native.Count);
        Assert.Equal(Replace | VisualsNative.CreatureModelsDrop, _game.Native[0].Flags);
        Assert.Equal(Half, Assert.Single(_game.Native[1].Rows).Model);
    }

    [Fact]
    public void Stopping_after_the_last_clear_drops_the_hosts_native_table()
    {
        _game.IsClient = true;
        Choose(1, Full);
        Sync.ClientTick();
        Choose(1, Guid.Empty);
        Sync.ServerStopping();
        Assert.Equal(Replace | VisualsNative.CreatureModelsDrop, _game.Native[^1].Flags);
        Assert.Empty(_game.Native[^1].Rows);
        Assert.Equal(CreatureModelWire.MsgClear, _game.Sent[^1].Message);
    }

    [Fact]
    public void A_choice_during_native_update_and_a_choice_from_the_changed_event_are_not_lost()
    {
        _game.IsClient = true;
        Choose(1, Full);
        _game.DuringNative = () => Choose(2, Half);
        Sync.ClientTick();
        _game.DuringNative = null;
        _game.States[1] = new(CreatureModelState.Chosen, 0, 2, ShelfModel, Full);
        _game.Changed = () => Choose(1, Half);
        Sync.ClientTick();
        Assert.Equal(2, _game.Native[^1].Rows.Length);
        _game.Changed = null;
        _game.States[1] = new(CreatureModelState.Chosen, 0, 3, ShelfModel, Half);
        Sync.ClientTick();
        Assert.Equal([GameModelRef.Model(Full), GameModelRef.Model(Half)], _game.Events.Select(e => e.Now));
    }

    [Fact]
    public void A_piece_without_a_template_model_has_no_look_to_read()
    {
        _game.IsClient = true;
        Choose(1, Full);
        _game.States[1] = new(CreatureModelState.Refused, 6, 0, Guid.Empty, Guid.Empty);
        Assert.False(Sync.TryGet(new EntityId(1), out _));
    }

    [Fact]
    public void A_refusal_before_the_first_body_does_not_poll_forever()
    {
        _game.IsClient = true;
        Choose(1, Full);
        _game.States[1] = new(CreatureModelState.Refused, 6, 0, ShelfModel, ShelfModel);
        for (int i = 0; i < 10; i++) Sync.ClientTick();
        Assert.Equal(1, _game.StateReads);
        Assert.Empty(_game.Events);
    }

    [Fact]
    public void The_server_does_not_report_the_last_pieces_model_for_a_reused_id()
    {
        var piece = new EntityId(1);
        Assert.Null(Sync.Publish(piece, Shelf, Full, null, 11));
        _game.CurrentSerial = 12;
        _game.States[1] = new(CreatureModelState.Own, 0, 0, ShelfModel, ShelfModel);
        Assert.False(Sync.TryGet(piece, out _));
        _game.NowMs = 1000;
        Sync.ServerTick();
        Assert.Empty(Sync.Held);
    }

    [Fact]
    public void A_host_hands_its_game_one_table_a_step()
    {
        _game.IsClient = true;
        for (var e = 1u; e <= 300; e++) Choose(e, Full);
        Assert.Empty(_game.Native);
        Sync.ClientTick();
        Assert.Equal(300, Assert.Single(_game.Native).Rows.Length);
        for (var i = 0; i < 20; i++) Sync.ClientTick();
        Assert.Single(_game.Native);

        _game.States[5] = new(CreatureModelState.Chosen, 0, 2, ShelfModel, Full);
        for (var i = 0; i < 4; i++) Sync.ClientTick();
        var changed = Assert.Single(_game.Events);
        Assert.Equal((5u, GameModelRef.Model(ShelfModel), GameModelRef.Model(Full)), (changed.Entity.Value, changed.Before, changed.Now));
        Assert.True(changed.Involves(new EntityId(5)));
    }

    [Fact]
    public void Many_pieces_that_can_t_change_say_so_a_few_times_only()
    {
        _game.IsClient = true;
        for (var e = 1u; e <= 300; e++)
        {
            Choose(e, Full);
            _game.States[e] = new(CreatureModelState.Refused, 2, 1, ShelfModel, ShelfModel);
        }
        for (var i = 0; i < 10; i++) Sync.ClientTick();
        Assert.Equal(20, _game.Lines.Count(l => l.Contains("another skeleton than the piece's own model")));
    }

    [Fact]
    public void A_piece_that_is_gone_goes_from_the_list_however_many_there_are()
    {
        for (var e = 1u; e <= 1000; e++) Choose(e, Full);
        Sync.ServerTick();
        _game.Gone.UnionWith([1, 500, 1000]);
        for (var second = 1; second <= 12; second++)
        {
            _game.TemplateReads = 0;
            _game.NowMs = second * 1000;
            Sync.ServerTick();
            Assert.InRange(_game.TemplateReads, 0, 256);
        }
        Assert.Equal(997, Sync.Held.Count);
    }

    [Fact]
    public void The_list_ends_at_8192_pieces()
    {
        for (var e = 1u; e <= PropModelSync.MaxRows; e++) Choose(e, Full);
        Assert.Contains("8192 placed pieces", Sync.Publish(new EntityId(9000), Shelf, Full, null));
        Choose(1, Guid.Empty);
        Choose(9000, Full);
    }

    [Fact]
    public void What_it_costs()
    {
        _game.IsClient = true;
        foreach (var n in new[] { 300, PropModelSync.MaxRows })
        {
            Sync.Reset(_game);
            for (var round = 0; round < 3; round++)  // the last round counts: the first compiles
            {
                _game.Sent.Clear();
                _game.Native.Clear();
                var model = round % 2 == 0 ? Full : Half;
                var t0 = Stopwatch.GetTimestamp();
                for (var e = 1u; e <= n; e++) Sync.Publish(new EntityId(e), Shelf, model, null);
                Sync.ServerTick();
                var server = Stopwatch.GetElapsedTime(t0);
                for (var i = 1; i < 19 && n > 300; i++) Sync.ServerTick();
                t0 = Stopwatch.GetTimestamp();
                Sync.ClientTick();
                var client = Stopwatch.GetElapsedTime(t0);
                t0 = Stopwatch.GetTimestamp();
                for (var i = 0; i < 100; i++) { Sync.ServerTick(); Sync.ClientTick(); }
                var idle = Stopwatch.GetElapsedTime(t0) / 100;
                if (round == 2)
                    _out.WriteLine($"PRINT {n} pieces: choices and first broadcast {server.TotalMicroseconds:F0} us on the server, " +
                                   $"{_game.Sent.Sum(s => s.Body.Length)} bytes; the game's step {client.TotalMicroseconds:F0} us; " +
                                   $"a step while they load {idle.TotalMicroseconds:F1} us");
            }
        }
    }
}
