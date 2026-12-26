// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Api.Tests;

/// <summary>1.0 (v1-entityref-alive): <see cref="EntityRef.Of"/> gives an entity the identity sources leave at stamp 0 (a
/// prop, station or NPC the save loaded) kiln.world's incarnation of the id with the world session
/// (<see cref="IdentitySources.Incarnations"/>: Kiln.World's <see cref="WorldIncarnationStamps"/> over kiln.world's entity
/// open), so <see cref="EntityRef.IsAlive"/> turns false once the id belongs to another entity. The game here is a fake
/// spawn source and a fake entity open (<see cref="Game"/>); everything else is the production code.</summary>
public sealed class EntityRefIncarnationTests : KilnTest
{
    private static readonly EntitySourceOrder[] Places = [EntitySourceOrder.Players, EntitySourceOrder.Items, EntitySourceOrder.Spawn];
    private readonly IEntitySerialSource? _prevEntities = IdentitySources.Entities;
    private readonly IEntityStampSource?[] _prev = Places.Select(IdentitySources.EntitySource).ToArray();
    private readonly IEntityIncarnationSource? _prevIncarnations = IdentitySources.Incarnations;
    private readonly Source _players = new(), _items = new(), _spawn = new();
    private readonly World _world = new();

    public EntityRefIncarnationTests()
    {
        IdentitySources.Entities = null;
        IdentitySources.SetEntitySource(EntitySourceOrder.Players, _players);
        IdentitySources.SetEntitySource(EntitySourceOrder.Items, _items);
        IdentitySources.SetEntitySource(EntitySourceOrder.Spawn, _spawn);
        IdentitySources.Incarnations = _world.Reader();
    }

    public override void Dispose()
    {
        IdentitySources.Entities = _prevEntities;
        for (var i = 0; i < Places.Length; i++) IdentitySources.SetEntitySource(Places[i], _prev[i]);
        IdentitySources.Incarnations = _prevIncarnations;
        base.Dispose();
    }

    /// <summary>An identity source answering from a table; ids not in it are NotMine.</summary>
    private sealed class Source : IEntityStampSource
    {
        public readonly Dictionary<uint, (EntitySerialAnswer Answer, ulong Stamp)> Table = [];

        public EntitySerialAnswer Query(EntityId entity, out ulong stamp)
        {
            if (Table.TryGetValue(entity.Value, out var a))
            {
                stamp = a.Stamp;
                return a.Answer;
            }
            stamp = 0;
            return EntitySerialAnswer.NotMine;
        }
    }

    /// <summary>kiln.world as WorldIncarnationStamps sees it: whether the ledger's rows are on, the server world's session
    /// and each id's open (status and incarnation; ids not listed are Absent), a queue of statuses that come first (a busy
    /// ledger: Unreadable), and every open it was asked for.</summary>
    private sealed class World
    {
        public bool Covered = true;
        public ulong Session = 7;
        public readonly Dictionary<uint, uint> Generation = [];
        public readonly Queue<ReadStatus> First = new();
        public Exception? Throw;
        public readonly List<(WorldKind World, uint Entity)> Opens = [];

        public WorldIncarnationStamps Reader() => new()
        {
            Covered = () => Covered,
            ServerSession = () => Session,
            Open = (world, e) =>
            {
                Opens.Add((world, e.Value));
                if (Throw is not null) throw Throw;
                if (First.TryDequeue(out var s)) return new(s, e, 0, 0);
                if (Session == 0) return new(ReadStatus.Unavailable, e, 0, 0);  // no server world
                return Generation.TryGetValue(e.Value, out var g)
                    ? new(ReadStatus.Ok, e, Session, g)
                    : new(ReadStatus.Absent, e, 0, 0);
            },
        };
    }

    private static readonly EntityId Table = new(5000);  // a crafting table the save loaded: kiln.spawn has no stamp for it

    private void Prop(EntityId e, uint incarnation)
    {
        _spawn.Table[e.Value] = (EntitySerialAnswer.Alive, 0);
        _world.Generation[e.Value] = incarnation;
    }

    private void Gone(EntityId e)
    {
        _spawn.Table[e.Value] = (EntitySerialAnswer.Absent, 0);
        _world.Generation.Remove(e.Value);
    }

    [Fact]
    public void A_loaded_chest_and_a_visible_page_have_independent_lives()
    {
        EntityId chest = new(5001), page = new(5002);
        Prop(chest, 41);
        Prop(page, 7);
        var owner = EntityRef.Of(chest);
        var inventory = EntityRef.Of(page);
        Assert.Equal(IdentitySources.IncarnationStamp(7, 41), owner.Serial);
        Assert.Equal(IdentitySources.IncarnationStamp(7, 7), inventory.Serial);
        Gone(page);
        Prop(page, 8);
        Assert.True(owner.IsAlive);
        Assert.False(inventory.IsAlive);
        Gone(chest);
        Prop(chest, 42);
        Assert.False(owner.IsAlive);
        Assert.NotEqual(owner, EntityRef.Of(chest));
    }

    [Fact]
    public void A_placed_prop_ref_goes_dead_once_its_id_is_reused()
    {
        Prop(Table, 41);
        var held = EntityRef.Of(Table);
        Assert.True(held.HasSerial);
        Assert.Equal(IdentitySources.IncarnationStamp(7, 41), held.Serial);
        Assert.True(IdentitySources.IsIncarnationStamp(held.Serial));
        Assert.Null(IdentitySources.PlaceOf(held.Serial));  // not one of the sources' places
        Assert.True(held.IsAlive);

        Gone(Table);  // dismantled
        Assert.False(held.IsAlive);

        Prop(Table, 57);  // the game gives the id to the next thing placed
        Assert.False(held.IsAlive);  // before 1.0 (serial 0) this said true: the lab fixture's Inspect(...).Template check
        Assert.True(new EntityRef(Table, 0).IsAlive);  // what a ref without a serial still says
        var now = EntityRef.Of(Table);
        Assert.True(now.IsAlive);
        Assert.NotEqual(held, now);
        Assert.Equal(IdentitySources.IncarnationStamp(7, 57), now.Serial);
        Assert.All(_world.Opens, o => Assert.Equal(WorldKind.Server, o.World));
    }

    // 1.0 review (v1-entityref-alive R2): IdentitySources.SameEntity, the rule by which Kiln's own checks compare a kept ref
    // with a later EntityRef.Of, takes IsAlive's world rule too: a kept incarnation of another world session than the one
    // running, against a capture without a serial (kiln.world had no answer), is another entity. Only then is the session
    // asked; no entity is opened.
    [Fact]
    public void SameEntity_takes_a_kept_incarnation_of_another_world_for_another_entity_while_kiln_world_has_no_answer()
    {
        var kept = new EntityRef(Table, IdentitySources.IncarnationStamp(7, 41));
        var none = new EntityRef(Table, 0);
        Assert.True(IdentitySources.SameEntity(kept, none));   // this world (session 7)
        Assert.True(IdentitySources.SameEntity(kept, kept));
        _world.Session = 8;                                    // a hosted game's next world
        Assert.False(IdentitySources.SameEntity(kept, none));
        Assert.True(IdentitySources.SameEntity(none, new EntityRef(Table, IdentitySources.IncarnationStamp(8, 3))));  // nothing kept tells
        _world.Session = 0;                                    // kiln.world cannot tell the session: the id, as IsAlive
        Assert.True(IdentitySources.SameEntity(kept, none));
        Assert.False(IdentitySources.SameEntity(kept, new EntityRef(Table, IdentitySources.IncarnationStamp(7, 42))));
        Assert.False(IdentitySources.SameEntity(kept, new EntityRef(new EntityId(5001), 0)));
        Assert.False(IdentitySources.SameEntity(kept, EntityRef.None));
        Assert.Empty(_world.Opens);
    }

    [Fact]
    public void The_game_making_the_entity_again_under_its_id_is_another_incarnation()
    {
        // an area that unloads and loads back, or an update in place (a rebirth): a new incarnation, never the same one
        Prop(Table, 41);
        var held = EntityRef.Of(Table);
        _world.Generation[Table.Value] = 42;
        Assert.False(held.IsAlive);
        _world.Generation[Table.Value] = 41;
        Assert.True(held.IsAlive);
    }

    [Fact]
    public void Refs_with_a_players_items_or_spawn_stamp_are_unchanged_and_the_ledger_is_not_asked()
    {
        var player = new EntityId(7);
        var item = new EntityId(3000);
        var spawned = new EntityId(4000);
        var tracked = new EntityId(4001);
        var stamps = new Dictionary<EntityId, ulong>
        {
            [player] = IdentitySources.Stamp(EntitySourceOrder.Players, (1UL << 59) | 3),
            [item] = IdentitySources.Stamp(EntitySourceOrder.Items, 12),
            [spawned] = SpawnStampSource.StampOf(123456, 0),  // a SpawnTime
            [tracked] = SpawnStampSource.StampOf(null, 88),  // a tracker serial
        };
        _players.Table[player.Value] = (EntitySerialAnswer.Alive, stamps[player]);
        _items.Table[item.Value] = (EntitySerialAnswer.Alive, stamps[item]);
        _spawn.Table[spawned.Value] = (EntitySerialAnswer.Alive, stamps[spawned]);
        _spawn.Table[tracked.Value] = (EntitySerialAnswer.Alive, stamps[tracked]);
        foreach (var e in stamps.Keys) _world.Generation[e.Value] = 900 + e.Value;  // the ledger knows them all

        var refs = stamps.Keys.ToDictionary(e => e, EntityRef.Of);
        foreach (var (e, r) in refs)
        {
            Assert.Equal(new EntityRef(e, stamps[e]), r);
            Assert.True(r.IsAlive);
        }
        foreach (var e in stamps.Keys) _world.Generation[e.Value] = 1;  // whatever the ledger says now
        Assert.All(refs.Values, r => Assert.True(r.IsAlive));
        Assert.Empty(_world.Opens);  // a stamped entity never asks kiln.world

        // and a source's own answer decides as before: another stamp, or gone
        _spawn.Table[spawned.Value] = (EntitySerialAnswer.Alive, IdentitySources.Stamp(EntitySourceOrder.Spawn, 999));
        Assert.False(refs[spawned].IsAlive);
        _items.Table[item.Value] = (EntitySerialAnswer.Absent, 0);
        Assert.False(refs[item].IsAlive);
        Assert.False(new ItemInstanceRef(refs[item], new ItemId(1)).IsAlive);
    }

    [Fact]
    public void A_ref_captured_in_one_world_is_never_alive_in_the_next()
    {
        Prop(Table, 41);
        var held = EntityRef.Of(Table);
        // the world stops; the next one (a restart of the world, a hosted game's next world) has its own session, and the id
        // names an entity of its save. Even the same incarnation number (a kiln.world reloaded in the process) is not it.
        _world.Session = 9;
        Assert.False(held.IsAlive);
        Assert.Equal(IdentitySources.IncarnationStamp(9, 41), EntityRef.Of(Table).Serial);
        _world.Generation[Table.Value] = 77;
        Assert.False(held.IsAlive);
        // and while kiln.world has no incarnation to give in the new world, the session alone says it is another world
        _world.Generation[Table.Value] = 0;
        Assert.False(held.IsAlive);
        _world.Covered = false;
        Assert.False(held.IsAlive);
        // the sessions' low 28 bits are the stamp's: two worlds 2^28 sessions apart are the one limit
        Assert.NotEqual(IdentitySources.IncarnationStamp(7, 41), IdentitySources.IncarnationStamp(8, 41));
        Assert.Equal(IdentitySources.IncarnationStamp(7, 41), IdentitySources.IncarnationStamp(7 + (1UL << 28), 41));
    }

    [Fact]
    public void A_hosted_second_world_carries_no_serial_over_and_only_the_server_world_is_read()
    {
        // a host: its first world (session 3), then it loads another one (session 5) in the same process
        _world.Session = 3;
        Prop(Table, 100);
        var first = EntityRef.Of(Table);
        Assert.True(first.IsAlive);
        _world.Session = 5;  // the second world; the ledger forgot the first world's storage, its new births are new incarnations
        Prop(Table, 230);
        Assert.False(first.IsAlive);
        var second = EntityRef.Of(Table);
        Assert.True(second.IsAlive);
        Assert.NotEqual(first.Serial, second.Serial);
        _world.Session = 3;  // never back: a session is not reused, but even so the first world's ref is not the second's
        Assert.False(second.IsAlive);
        Assert.NotEmpty(_world.Opens);
        Assert.All(_world.Opens, o => Assert.Equal(WorldKind.Server, o.World));  // never the host's client or prediction world
    }

    public static TheoryData<string> NoAnswer() =>
    [
        "capability off",        // an unqualified build, the ledger suspended, kiln.world's reads off
        "no server world",       // a client-only process; between two worlds
        "born before the hooks", // late enrollment: generation 0
        "forgotten",             // the ledger invalidated: generation 0
        "absent from the open",
        "the open throws",
        "no Kiln.World",         // IdentitySources.Incarnations null
    ];

    private void NoAnswerFrom(string why, EntityId e)
    {
        switch (why)
        {
            case "capability off": _world.Covered = false; break;
            case "no server world": _world.Session = 0; break;
            case "born before the hooks" or "forgotten": _world.Generation[e.Value] = 0; break;
            case "absent from the open": _world.Generation.Remove(e.Value); break;
            case "the open throws": _world.Throw = new InvalidOperationException("kiln.world refused the call"); break;
            case "no Kiln.World": IdentitySources.Incarnations = null; break;
            default: throw new ArgumentException(why);
        }
    }

    [Theory]
    [MemberData(nameof(NoAnswer))]
    public void Without_a_ledger_answer_a_ref_is_what_it_was_before_10(string why)
    {
        Prop(Table, 41);
        NoAnswerFrom(why, Table);
        var r = EntityRef.Of(Table);  // never throws for the ledger
        Assert.Equal(new EntityRef(Table, 0), r);
        Assert.False(r.HasSerial);
        Assert.True(r.IsAlive);  // "an entity with this id exists"
        Prop(Table, 57);
        NoAnswerFrom(why, Table);
        Assert.True(r.IsAlive);  // a reused id still counts, as before 1.0
        Gone(Table);
        Assert.False(r.IsAlive);
    }

    [Theory]
    [MemberData(nameof(NoAnswer))]
    public void A_ref_with_an_incarnation_falls_back_to_the_id_when_the_ledger_cannot_answer_now(string why)
    {
        Prop(Table, 41);
        var held = EntityRef.Of(Table);
        Assert.True(held.HasSerial);
        NoAnswerFrom(why, Table);
        if (why == "no server world")
        {
            Assert.True(held.IsAlive);  // the session unknown too: the id exists, nothing more
            return;
        }
        Assert.True(held.IsAlive);  // same world, no answer: "the id exists", never an exception
        _spawn.Table[Table.Value] = (EntitySerialAnswer.Absent, 0);
        Assert.False(held.IsAlive);
    }

    [Fact]
    public void A_busy_ledger_is_asked_again_a_bounded_number_of_times()
    {
        Prop(Table, 41);
        // busy (the ledger's own 1,024 tries) or the generation moved during the open: asked again, up to Tries opens
        for (var i = 1; i < WorldIncarnationStamps.Tries; i++) _world.First.Enqueue(i % 2 == 0 ? ReadStatus.Stale : ReadStatus.Unreadable);
        var r = EntityRef.Of(Table);
        Assert.Equal(IdentitySources.IncarnationStamp(7, 41), r.Serial);
        Assert.Equal(WorldIncarnationStamps.Tries, _world.Opens.Count);
    }

    [Fact]
    public void A_ledger_busy_through_every_try_gives_no_serial_and_never_throws()
    {
        Prop(Table, 41);
        for (var i = 0; i < WorldIncarnationStamps.Tries; i++) _world.First.Enqueue(ReadStatus.Unreadable);
        var r = EntityRef.Of(Table);
        Assert.Equal(new EntityRef(Table, 0), r);  // HasSerial false: Of's fallback, as before 1.0
        Assert.Equal(WorldIncarnationStamps.Tries, _world.Opens.Count);  // bounded, no wait
        Assert.True(r.IsAlive);

        // a ref that has its incarnation: busy now is no answer, never "another entity"
        var held = EntityRef.Of(Table);
        Assert.True(held.HasSerial);
        _world.Opens.Clear();
        for (var i = 0; i < WorldIncarnationStamps.Tries; i++) _world.First.Enqueue(ReadStatus.Unreadable);
        Prop(Table, 57);  // even if the id was reused meanwhile: the fallback is "the id exists", as for serial 0
        Assert.True(held.IsAlive);
        Assert.Equal(WorldIncarnationStamps.Tries, _world.Opens.Count);
        Assert.False(held.IsAlive);  // the next look has the answer
        // busy in another world: the session still tells
        _world.Session = 9;
        for (var i = 0; i < WorldIncarnationStamps.Tries; i++) _world.First.Enqueue(ReadStatus.Unreadable);
        Prop(Table, 41);
        Assert.False(held.IsAlive);
    }

    [Fact]
    public void The_explicit_single_source_answers_alone_and_no_ledger_is_asked()
    {
        Prop(Table, 41);
        var single = new Single();
        single.Live[Table.Value] = 0;
        IdentitySources.Entities = single;
        Assert.Equal(new EntityRef(Table, 0), EntityRef.Of(Table));
        Assert.False(new EntityRef(Table, IdentitySources.IncarnationStamp(7, 41)).IsAlive);  // compared with its 0
        Assert.Empty(_world.Opens);
    }

    private sealed class Single : IEntitySerialSource
    {
        public readonly Dictionary<uint, ulong> Live = [];
        public bool TryGetSerial(EntityId entity, out ulong serial) => Live.TryGetValue(entity.Value, out serial);
    }

    [Fact]
    public void The_thread_rule_holds_before_the_ledger_is_asked()
    {
        Prop(Table, 41);
        var held = EntityRef.Of(Table);
        _world.Opens.Clear();
        Backend.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => EntityRef.Of(Table));
        Assert.Throws<InvalidOperationException>(() => held.IsAlive);
        Assert.Empty(_world.Opens);
    }

    [Fact]
    public void Incarnation_stamps_have_a_place_of_their_own()
    {
        foreach (var (session, incarnation) in new[] { (1UL, 1u), (7UL, 41u), ((1UL << 28) - 1, uint.MaxValue), (ulong.MaxValue, 2u) })
        {
            var s = IdentitySources.IncarnationStamp(session, incarnation);
            Assert.Equal(4ul, s >> 60);
            Assert.Equal(incarnation, (uint)s);
            Assert.Equal(session & ((1UL << 28) - 1), (s >> 32) & ((1UL << 28) - 1));
            Assert.True(IdentitySources.IsIncarnationStamp(s));
            Assert.Null(IdentitySources.PlaceOf(s));
            foreach (var p in Places) Assert.NotEqual(IdentitySources.Stamp(p, s & IdentitySources.MaxStampValue), s);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => IdentitySources.IncarnationStamp(7, 0));
        Assert.False(IdentitySources.IsIncarnationStamp(0));
        Assert.False(IdentitySources.IsIncarnationStamp(4ul << 60));  // no incarnation
        Assert.False(IdentitySources.IsIncarnationStamp(41));  // a raw generation (kiln.world's, GameModelRef's)
        foreach (var p in Places) Assert.False(IdentitySources.IsIncarnationStamp(IdentitySources.Stamp(p, 41)));

        // a source never answers in that place: refused as before (outside its range)
        _spawn.Table[Table.Value] = (EntitySerialAnswer.Alive, IdentitySources.IncarnationStamp(7, 41));
        Assert.Equal("identity.entities", Assert.Throws<KilnUnavailableException>(() => EntityRef.Of(Table)).Capability);
    }

    [Fact]
    public void An_incarnation_source_answer_outside_its_place_is_no_answer()
    {
        Prop(Table, 41);
        var wrong = new Wrong(IdentitySources.Stamp(EntitySourceOrder.Spawn, 41));
        IdentitySources.Incarnations = wrong;
        Assert.Equal(new EntityRef(Table, 0), EntityRef.Of(Table));
        Assert.True(new EntityRef(Table, IdentitySources.IncarnationStamp(7, 41)).IsAlive);  // no answer, same session
    }

    private sealed class Wrong(ulong stamp) : IEntityIncarnationSource
    {
        public ulong StampOf(EntityId entity) => stamp;
        public ulong Session() => 7;
    }

    [Fact]
    public void The_reader_needs_both_rows_and_maps_each_open()
    {
        var reader = _world.Reader();
        _world.Generation[Table.Value] = 41;
        Assert.Equal(IdentitySources.IncarnationStamp(7, 41), reader.StampOf(Table));
        Assert.Equal(0ul, reader.StampOf(EntityId.None));
        Assert.Equal(7ul, reader.Session());
        _world.Covered = false;
        _world.Opens.Clear();
        Assert.Equal(0ul, reader.StampOf(Table));
        Assert.Empty(_world.Opens);  // rows off: never opened (the generation would be the engine's field, not an incarnation)
        _world.Covered = true;
        // an open of another id, or without a session, is no answer
        var other = new WorldIncarnationStamps
        {
            Covered = () => true,
            Open = (_, e) => new(ReadStatus.Ok, new EntityId(e.Value + 1), 7, 41),
            ServerSession = () => throw new KilnUnavailableException("world.ecs_read", "off"),
        };
        Assert.Equal(0ul, other.StampOf(Table));
        Assert.Equal(0ul, other.Session());
        other.Open = (_, e) => new(ReadStatus.Ok, e, 0, 41);
        Assert.Equal(0ul, other.StampOf(Table));
        other.Open = (_, e) => new(ReadStatus.Busy, e, 0, 0);  // any other status: no answer, no retry
        Assert.Equal(0ul, other.StampOf(Table));
    }
}
