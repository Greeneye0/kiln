// SPDX-License-Identifier: MIT
// CreatureModelSync over time (since 0.2.0-dev.33.28): many creatures out of view, a host that joins somebody else's
// game, an id given to another creature, and the draw link that goes when nothing needs it.
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class CreatureModelFollowTests : IDisposable
{
    private static readonly Guid Horse = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Deer = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid HorseModel = new("aaaaaaaa-0000-0000-0000-000000000000");
    private static readonly Guid DeerModel = new("dddddddd-0000-0000-0000-000000000000");
    private static readonly Guid Armour = new("bbbbbbbb-0000-0000-0000-000000000000");
    private const uint Replace = VisualsNative.CreatureModelsReplace, Drop = VisualsNative.CreatureModelsDrop;

    private sealed class Game : ICreatureModelHost
    {
        public bool Available => true;
        public bool IsServer { get; set; }
        public bool IsClient => true;
        public uint ClientWorldSession => 1;
        public uint ServerWorldSession { get; set; }
        public int MaxMessageBytes => CreatureModelWire.MaxMessageBytes;
        public long NowMs { get; set; }
        public readonly List<(CreatureModelRow[] Rows, uint Flags)> Native = [];
        public readonly Dictionary<uint, CreatureModelDrawn> States = [];
        public readonly Dictionary<uint, Guid> Templates = [];
        public readonly List<CreatureModelChangedEvent> Events = [];

        public void Broadcast(ushort message, byte[] body) { }
        public void Send(object peer, ushort message, byte[] body) { }
        public int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags)
        {
            Native.Add(([.. rows], flags));
            return VisualsNative.Ok;
        }
        public int NativeState(uint entity, out CreatureModelDrawn state) =>
            States.TryGetValue(entity, out state) ? VisualsNative.Ok : VisualsNative.ErrNotFound;
        public Guid? ModelOf(GameModelRef model) => null;
        public Guid? Template(EntityId entity) => Templates.TryGetValue(entity.Value, out var t) ? t : null;
        public bool InClientWorld(EntityId entity) => Templates.ContainsKey(entity.Value);
        public void Raise(CreatureModelChangedEvent ev) => Events.Add(ev);
        public void Log(LogLevel level, string text) { }
    }

    private readonly Game _game = new();

    public CreatureModelFollowTests() => CreatureModelSync.Reset(_game);

    public void Dispose() => CreatureModelSync.Reset();

    private static CreatureModelRow Row(uint entity) => new(entity, Horse, Armour, null);

    private static void Receive(IReadOnlyList<CreatureModelRow> rows) => Assert.True(CreatureModelSync.OnFrame(true,
        CreatureModelWire.MsgSet, CreatureModelWire.EncodeSet(rows, CreatureModelWire.MaxMessageBytes)[0]));

    private static void Clear(uint entity) => Assert.True(CreatureModelSync.OnFrame(true, CreatureModelWire.MsgClear,
        CreatureModelWire.EncodeClear([entity], CreatureModelWire.MaxMessageBytes)[0]));

    [Fact]
    public void Hundreds_of_changed_creatures_out_of_view_do_not_hide_one_that_is_drawn()
    {
        var all = Enumerable.Range(7000, 600).Select(i => (uint)i).ToArray();
        foreach (var e in all) _game.States[e] = new(CreatureModelState.Loading, 0, 0, HorseModel, HorseModel);
        Receive([.. all.Select(Row)]);
        CreatureModelSync.ClientTick();
        foreach (var e in all) _game.States[e] = new(CreatureModelState.Loading, 0, 0, HorseModel, HorseModel);
        foreach (var e in new[] { all[0], all[300], all[^1] })
            _game.States[e] = new(CreatureModelState.Chosen, 0, 2, HorseModel, Armour);
        for (var i = 0; i < 6; i++) CreatureModelSync.ClientTick();
        Assert.Equal([all[0], all[300], all[^1]], _game.Events.Select(e => e.Entity.Value).Order());
    }

    [Fact]
    public void A_host_that_joins_another_game_leaves_its_own_list_behind()
    {
        (_game.IsServer, _game.ServerWorldSession) = (true, 5);
        CreatureModelSync.ServerTick();
        Assert.Null(CreatureModelSync.Publish(new EntityId(7001), Horse, Armour, null));

        (_game.IsServer, _game.ServerWorldSession) = (false, 0);
        CreatureModelSync.ServerTick();
        Assert.Empty(CreatureModelSync.Held);
        Assert.Equal((0, Replace | Drop), (_game.Native[^1].Rows.Length, _game.Native[^1].Flags));
    }

    [Fact]
    public void The_next_servers_list_stays_when_it_comes_before_hosting_is_seen_to_end()
    {
        (_game.IsServer, _game.ServerWorldSession) = (true, 5);
        CreatureModelSync.ServerTick();
        Assert.Null(CreatureModelSync.Publish(new EntityId(7001), Horse, Armour, null));

        (_game.IsServer, _game.ServerWorldSession) = (false, 0);
        Receive([Row(7002)]);
        CreatureModelSync.ServerTick();
        CreatureModelSync.ClientTick();
        Assert.Empty(CreatureModelSync.Held);
        Assert.Equal(7002u, Assert.Single(_game.Native[^1].Rows).Entity);
        Assert.Equal(Replace, _game.Native[^1].Flags);
    }

    [Fact]
    public void An_id_given_to_another_creature_raises_no_change()
    {
        _game.Templates[7001] = Horse;
        _game.States[7001] = new(CreatureModelState.Chosen, 0, 1, HorseModel, Armour);
        Receive([Row(7001)]);
        CreatureModelSync.ClientTick();
        _game.Templates[7001] = Deer;
        _game.States[7001] = new(CreatureModelState.Own, 0, 0, DeerModel, DeerModel);
        Clear(7001);
        CreatureModelSync.ClientTick();
        Assert.Empty(_game.Events);
    }

    [Fact]
    public void After_the_last_one_native_is_asked_once_to_take_its_link_out()
    {
        _game.Templates[7001] = Horse;
        _game.States[7001] = new(CreatureModelState.Own, 0, 0, HorseModel, HorseModel);
        Receive([Row(7001)]);
        Clear(7001);
        CreatureModelSync.ClientTick();
        var before = _game.Native.Count;
        for (var i = 0; i < 4; i++)
        {
            _game.NowMs += 1500;
            CreatureModelSync.ClientTick();
        }
        Assert.Equal(before + 1, _game.Native.Count);
        Assert.Equal((0, 0u), (_game.Native[^1].Rows.Length, _game.Native[^1].Flags));
    }
}
