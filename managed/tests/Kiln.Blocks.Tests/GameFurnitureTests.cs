// SPDX-License-Identifier: MIT
// Furniture the game already has (GameFurnitureBlock): what a block may say (C# and blocks/*.json), and what the server does with the pieces of a world, with
// Kiln's real Offers over a stand-in world. The native half (the change queue, the entity reports) is native/services/gameplay/tests.
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class GameFurnitureTests : IDisposable
{
    private const uint Mirror = 100, Tub = 101, Chair = 102, Cabinet = 103, Plank = 104, Lamp = 105;
    private static readonly EntityId Ann = new(1), Ben = new(2);

    private readonly ServerPhaseScope _lifecycle = new();
    private readonly IKilnBackend _priorBackend = Backend.Current;
    private readonly Room _room = new();
    private ulong _step;

    public GameFurnitureTests()
    {
        Backend.Current = new TickThread();
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        Offers.Reset();
        Offers.World = _room;
        GameFurnitureRuntime.Reset();
        GameFurnitureRuntime.World = _room;
    }

    public void Dispose()
    {
        GameFurnitureRuntime.Reset();
        Offers.Reset();
        _lifecycle.Dispose();
        Backend.Current = _priorBackend;
    }

    // ---- the world -----------------------------------------------------------------------------------------------------

    private sealed class Room : IOfferWorld, IFurnitureWorld
    {
        public readonly Dictionary<uint, Dictionary<uint, byte[]>> Entities = [];
        public readonly Dictionary<uint, uint> PlacedBy = [];           // UsedItem
        public readonly Dictionary<uint, (uint Item, int Count)> Bags = [];
        public readonly Dictionary<uint, uint> Sitting = [];            // player -> piece
        private readonly List<(uint Entity, uint Hash, byte[]? Data)> _changes = [];
        public int Capacity = 256, Refused, Reads;
        public bool? Reports = true;
        public bool Day = true, NoLayout;
        public long Serial;

        public static Guid TemplateGuid(uint item) => new((int)item, 0, 0, new byte[8]);

        public uint Put(uint entity, uint item, params uint[] own)
        {
            Entities[entity] = own.ToDictionary(h => h, _ => new byte[56]);
            if (item != 0) PlacedBy[entity] = item;
            return entity;
        }

        public void Take(uint entity)
        {
            Entities.Remove(entity);
            PlacedBy.Remove(entity);
        }

        public void Apply()
        {
            foreach (var (entity, hash, data) in _changes)
                if (!Entities.TryGetValue(entity, out var parts)) continue;
                else if (data is null) parts.Remove(hash);
                else Assert.True(parts.TryAdd(hash, data), $"part {hash:x8} added twice to {entity}");
            _changes.Clear();
        }

        // IOfferWorld
        public bool Available => true;
        public bool Exists(uint entity) => Entities.ContainsKey(entity);
        public bool Has(uint entity, uint hash) => Entities.TryGetValue(entity, out var parts) && parts.ContainsKey(hash);
        public bool IsPlayer(uint entity) => entity < 1024;
        public WorldPosition? Position(uint entity) => default(WorldPosition);
        public EntityRef Reference(uint entity) => new(new EntityId(entity), 0);
        public (uint Sequence, uint Verb, uint Id)? ReadRuntime(uint entity) => Entities.TryGetValue(entity, out var parts) && parts.TryGetValue(Offers.InteractionOfferRuntime, out var b)
            ? (BitConverter.ToUInt32(b, 8), BitConverter.ToUInt32(b, 16), BitConverter.ToUInt32(b, 40)) : null;
        public int Change(ulong owner, uint entity, uint hash, byte[]? data, bool add)
        {
            if (_changes.Count >= Capacity)
            {
                Refused++;
                return 5;
            }
            _changes.Add((entity, hash, add ? data : null));
            return 0;
        }

        // IFurnitureWorld
        private static readonly (uint, string)[] Known =
        [
            (Mirror, "Prop_Decoration_T5_Mirror_A"), (Tub, "Prop_Decoration_T2_Tub"), (Chair, "Prop_Decoration_Comfort1_T1_Chair"),
            (Cabinet, "Prop_Decoration_T1_Cabinet_Carved_Wooden_Large"), (Plank, "Material_T1_Plank"), (Lamp, "other-mod.lamp"),
        ];
        public bool Running => Lifecycle.IsServerRunning;
        public bool Ready => true;
        public long Session => Lifecycle.ServerSession;
        public int ItemCount { get; set; } = Known.Length;
        public IReadOnlyList<(uint Id, string Name)> Catalog() => [.. Known.Take(ItemCount)];
        public uint? ItemOf(string name) => Catalog().Where(i => i.Name == name).Select(i => (uint?)i.Id).FirstOrDefault();
        public Guid? TemplateOf(uint item) => item == Plank ? null : TemplateGuid(item);
        public EntityCategories CategoryOf(Guid template) => EntityCategories.Prop;
        public bool? Hears(EntityCategories categories) => Reports;
        public IReadOnlyList<EntityId> Placed() => [.. PlacedBy.Keys.Select(e => new EntityId(e))];
        public uint? ItemOn(EntityId piece)
        {
            Reads++;
            return PlacedBy.TryGetValue(piece.Value, out var item) ? item : null;
        }
        public byte[]? Seat(SpotBlock spot, out string why)
        {
            why = NoLayout ? "no layout" : "";
            return NoLayout ? null : GameFurnitureParts.Seat(spot, 48, 0, 24);
        }
        public bool Taken(EntityId piece, EntityId except) => Sitting.Any(s => s.Value == piece.Value && s.Key != except.Value);
        public int Carries(EntityId player, uint item) => Bags.TryGetValue(player.Value, out var bag) && bag.Item == item ? bag.Count : 0;
        public bool? IsDay => Day;
    }

    private sealed class TickThread : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private void Run(int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            GameFurnitureRuntime.Step(++_step);
            _room.Apply();
            Offers.Step();
        }
    }

    private static readonly ModBlocks Mod = new("furn-test", 1) { ManifestClients = "none" };

    private static BlockHandle<GameFurnitureBlock> Define(string name, GameFurnitureBlock b, ModBlocks? mod = null) =>
        (BlockHandle<GameFurnitureBlock>)Compiler.Define(mod ?? Mod, name, b);

    private static JsonNode Lower(GameFurnitureBlock b) => Compiler.Lower(new ModBlocks("furn-test", 1) { ManifestClients = "none" }, "things", b).Low.Json["gameFurniture"]!;
    private static string Wrong(GameFurnitureBlock b) => Assert.Throws<BlockError>(() => Lower(b)).Field ?? "";

    private static GameFurnitureInfo Info(uint entity) => Assert.IsType<GameFurnitureInfo>(GameFurniture.Of(new EntityId(entity)));
    private static bool Pressed(EntityId player, uint entity)
    {
        var offer = Offers.CurrentOffer(entity);
        if (offer == null || Offers.RejectRequest(player.Value, offer)) return false;
        Offers.OnAccepted(player.Value, entity);
        return true;
    }

    private static readonly GameFurnitureBlock Look = new() { Pieces = ["*Mirror*"], OnInteract = new InteractBlock { Prompt = "Look closer" } };
    private static readonly GameFurnitureBlock Bath = new() { Pieces = ["Prop_Decoration_T2_Tub"], Sits = new SpotBlock { At = new Vector3(0, 0.4f, 0.1f), Facing = 90 } };

    // ---- what a block may say --------------------------------------------------------------------------------------------

    [Fact]
    public void A_block_lowers_to_what_it_says()
    {
        var j = Lower(Bath with { OnInteract = new InteractBlock { Verb = InteractVerb.Use, Requires = new RequiresBlock { Item = "Material_T1_Plank", Count = 2, Time = DayPart.Night } } });
        Assert.Equal("furn-test:things", (string)j["id"]!);
        Assert.Equal(["Prop_Decoration_T2_Tub"], j["pieces"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(90, (double)j["sits"]!["facing"]!);
        Assert.Equal("Material_T1_Plank", (string)j["onInteract"]!["requires"]!["item"]!);
        Assert.Equal("night", (string)j["onInteract"]!["requires"]!["time"]!);
        var h = Lower(new() { Pieces = ["a"], Holds = new FurnitureStorage { Slots = 48, WindowTitle = "Pantry", CraftingStock = true } })["holds"]!;
        Assert.Equal((48, "Pantry", true), ((int)h["slots"]!, (string)h["windowTitle"]!, (bool)h["craftingStock"]!));
        Assert.Equal(24, new FurnitureStorage().Slots);
    }

    [Fact]
    public void A_wrong_block_is_refused_by_field()
    {
        var prompt = new InteractBlock { Prompt = "Look" };
        Assert.Equal("pieces", Wrong(new() { Pieces = [], OnInteract = prompt }));
        Assert.Equal("pieces[1]", Wrong(new() { Pieces = ["a", " "], OnInteract = prompt }));
        Assert.Equal("", Wrong(new() { Pieces = ["a"] }));
        Assert.Equal("sits", Wrong(Bath with { Holds = new() }));
        Assert.Equal("onInteract", Wrong(Look with { Holds = new() }));
        Assert.Equal("holds.slots", Wrong(new() { Pieces = ["a"], Holds = new() { Slots = 0 } }));
        Assert.Equal("holds.slots", Wrong(new() { Pieces = ["a"], Holds = new() { Slots = 121 } }));
        Assert.Equal("holds.windowTitle", Wrong(new() { Pieces = ["a"], Holds = new() { WindowTitle = new string('x', 49) } }));
        Assert.Equal("sits.at", Wrong(new() { Pieces = ["a"], Sits = new() { At = new Vector3(0, 11, 0) } }));
        Assert.Equal("sits.facing", Wrong(new() { Pieces = ["a"], Sits = new() { Facing = double.NaN } }));
        Assert.Equal("onInteract.prompt", Wrong(new() { Pieces = ["a"], OnInteract = new InteractBlock { Prompt = new string('x', 64) } }));
        Assert.Equal("onInteract.toggle", Wrong(new() { Pieces = ["a"], OnInteract = new InteractBlock { Toggle = new ToggleBlock() } }));
        Assert.Equal("onInteract.requires.uses", Wrong(new() { Pieces = ["a"], OnInteract = prompt with { Requires = new() { Item = "b", Uses = true } } }));
        Assert.Equal("onInteract.onRefused", Wrong(new() { Pieces = ["a"], OnInteract = prompt with { OnRefused = [new EffectBlock { Heal = 1 }] } }));
    }

    [Fact]
    public void More_slots_than_the_games_largest_box_is_a_warning()
    {
        var mod = new ModBlocks("furn-warn", 1) { ManifestClients = "none" };
        Define("big", new() { Pieces = ["a"], Holds = new() { Slots = 73 } }, mod);
        Assert.Contains("holds.slots", Assert.Single(mod.Warnings));
        Define("small", new() { Pieces = ["a"], Holds = new() { Slots = 72 } }, mod);
        Assert.Single(mod.Warnings);
    }

    [Fact]
    public void The_json_form_is_the_record()
    {
        var b = BlockJson.Parse<GameFurnitureBlock>("""{ "pieces": ["Prop_*Tub*", "other-mod:lamp"], "sits": { "at": [0, 0.4, 0.1], "facing": 90 }, "onInteract": { "verb": "use", "requires": { "time": "night" } } }""");
        Assert.Equal(["Prop_*Tub*", "other-mod:lamp"], b.Pieces.Select(p => p.Value));
        Assert.Equal(new SpotBlock { At = new Vector3(0, 0.4f, 0.1f), Facing = 90 }, b.Sits);
        Assert.Equal(InteractVerb.Use, b.OnInteract!.Inline!.Verb);
        var h = BlockJson.Parse<GameFurnitureBlock>("""{ "pieces": ["a"], "holds": { "slots": 32, "windowTitle": "Pantry", "craftingStock": true } }""");
        Assert.Equal(new FurnitureStorage { Slots = 32, WindowTitle = "Pantry", CraftingStock = true }, h.Holds);
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => BlockJson.Parse<GameFurnitureBlock>("""{ "pieces": ["a"], "sit": {} }"""));
    }

    [Fact]
    public void The_place_to_sit_is_metres_in_the_pieces_axes_and_a_turn_about_its_vertical()
    {
        var b = GameFurnitureParts.Seat(new SpotBlock { At = new Vector3(1, 2, 3), Facing = 90 }, 48, 0, 24);
        Assert.Equal(48, b.Length);
        Assert.Equal((1f, 2f, 3f), (BitConverter.ToSingle(b, 0), BitConverter.ToSingle(b, 4), BitConverter.ToSingle(b, 8)));
        Assert.Equal(0f, BitConverter.ToSingle(b, 24));
        Assert.Equal(0.70710677f, BitConverter.ToSingle(b, 28), 5);
        Assert.Equal(0.70710677f, BitConverter.ToSingle(b, 36), 5);
        Assert.All(b[12..24], x => Assert.Equal(0, x));
        Assert.All(b[40..], x => Assert.Equal(0, x));
    }

    // ---- the pieces of a world --------------------------------------------------------------------------------------------

    [Fact]
    public void Pieces_that_stood_there_before_get_the_prompt_and_nothing_else_is_touched()
    {
        _room.Put(2000, Mirror);
        _room.Put(2001, Tub);
        _room.Put(2002, 0);        // the world's own mirror: nobody placed it
        var mirrors = Define("mirrors", Look);
        Run(20);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);
        Assert.Equal(3, _room.Entities[2000].Count);
        Assert.Empty(_room.Entities[2001]);
        Assert.Empty(_room.Entities[2002]);
        Assert.Null(GameFurniture.Of(new EntityId(2001)));
        Assert.Null(GameFurniture.Of(new EntityId(2002)));
        Assert.Equal(new EntityId(2000), Assert.Single(GameFurniture.Placed(mirrors)).Entity);
    }

    [Fact]
    public void What_a_piece_has_can_be_read_back()
    {
        _room.Put(2000, Mirror);
        Define("mirrors", Look);
        Run(1);
        Assert.Equal(GameFurnitureStatus.Waiting, Info(2000).Status);
        Run(20);
        var i = Info(2000);
        Assert.Equal(("furn-test:mirrors", new ItemId(Mirror), "Look closer"), (i.Block, i.Item, i.Interaction!.Prompt));
        Assert.Equal(Look, i.Settings);
        Assert.Null(i.Why);
        Assert.False(string.IsNullOrWhiteSpace(i.DisplayName));
    }

    [Fact]
    public void The_world_is_looked_over_twice_and_never_again_and_each_new_piece_is_told()
    {
        Define("mirrors", Look);
        Run(3000);
        Assert.Equal(2, GameFurnitureRuntime.Looks);
        var reads = _room.Reads;
        Run(3000);
        Assert.Equal((2, reads), (GameFurnitureRuntime.Looks, _room.Reads));

        _room.Put(2000, Mirror);
        EntitySeen.Tell(true, new EntityId(2000), Room.TemplateGuid(Mirror), EntityCategories.Prop);
        EntitySeen.Tell(true, new EntityId(2001), Room.TemplateGuid(Tub), EntityCategories.Prop);  // not ours: not even read
        Assert.Equal(reads + 1, _room.Reads);
        Run(20);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);

        _room.Take(2000);
        EntitySeen.Tell(false, new EntityId(2000), Room.TemplateGuid(Mirror), EntityCategories.Prop);
        Assert.Null(GameFurniture.Of(new EntityId(2000)));
    }

    [Fact]
    public void Without_reports_of_new_entities_the_look_is_repeated_now_and_then()
    {
        _room.Reports = false;
        Define("mirrors", Look);
        Run(100);
        Assert.Equal(1, GameFurnitureRuntime.Looks);
        _room.Put(2000, Mirror);
        Run(700);
        Assert.Equal(2, GameFurnitureRuntime.Looks);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);
    }

    [Fact]
    public void With_no_block_nothing_is_asked_for_and_nothing_is_read()
    {
        Assert.Equal(EntityCategories.None, EntitySeen.Wanted);
        _room.Put(2000, Mirror);
        Run(200);
        Assert.Equal((0, 0), (_room.Reads, GameFurnitureRuntime.Looks));
        Define("mirrors", Look);
        Run(5);
        Assert.Equal(EntityCategories.Prop, EntitySeen.Wanted);
        GameFurnitureRuntime.Forget("furn-test");
        Run(5);
        Assert.Equal(EntityCategories.None, EntitySeen.Wanted);
    }

    [Fact]
    public void A_piece_with_the_games_own_prompt_stays_as_it_is_and_says_so()
    {
        _room.Put(2000, Chair, Offers.InteractionOfferRuntime);
        var before = _room.Entities[2000][Offers.InteractionOfferRuntime];
        Define("chairs", Bath with { Pieces = ["*Chair*"] });
        Run(200);
        Assert.Equal((GameFurnitureStatus.Refused, GameFurnitureRuntime.OwnPrompt), (Info(2000).Status, Info(2000).Why));
        Assert.Same(before, Assert.Single(_room.Entities[2000]).Value);
    }

    [Fact]
    public void Storage_is_not_given_while_it_could_not_be_saved()
    {
        _room.Put(2000, Cabinet);
        Define("cabinets", new() { Pieces = ["Prop_Decoration_T1_Cabinet_*"], Holds = new() });
        Run(50);
        Assert.Equal((GameFurnitureStatus.Refused, GameFurnitureRuntime.StorageNotHere), (Info(2000).Status, Info(2000).Why));
        Assert.Empty(_room.Entities[2000]);
    }

    [Fact]
    public void A_seat_has_its_place_before_its_prompt()
    {
        _room.Put(2001, Tub);
        Define("baths", Bath);
        for (var i = 0; i < 20; i++)
        {
            Run(1);
            if (_room.Has(2001, Offers.InteractionOfferRuntime)) Assert.True(_room.Has(2001, GameFurnitureParts.Place));
        }
        Assert.Equal(GameFurnitureStatus.Ready, Info(2001).Status);
        Assert.Equal(4, _room.Entities[2001].Count);
        Assert.Equal((InteractPlay.Sit.Id, InteractVerb.Sit.Id), (_room.ReadRuntime(2001)!.Value.Sequence, _room.ReadRuntime(2001)!.Value.Verb));
    }

    [Fact]
    public void Without_a_known_layout_nobody_can_sit_and_the_piece_keeps_nothing()
    {
        _room.NoLayout = true;
        _room.Put(2001, Tub);
        Define("baths", Bath);
        Run(100);
        Assert.Equal((GameFurnitureStatus.Refused, "no layout"), (Info(2001).Status, Info(2001).Why));
        Assert.Empty(_room.Entities[2001]);
    }

    [Fact]
    public void A_mod_that_goes_leaves_every_piece_as_the_game_made_it()
    {
        _room.Put(2000, Mirror);
        _room.Put(2001, Tub);
        Define("mirrors", Look);
        Define("baths", Bath);
        Run(20);
        Assert.Equal((3, 4), (_room.Entities[2000].Count, _room.Entities[2001].Count));
        _room.Sitting[Ann.Value] = 2001;
        GameFurnitureRuntime.Forget("furn-test");
        Run(60);
        Assert.Empty(_room.Entities[2000]);
        Assert.Equal(GameFurnitureParts.Place, Assert.Single(_room.Entities[2001]).Key);  // Ann still sits there
        _room.Sitting.Clear();
        Run(60);
        Assert.Empty(_room.Entities[2001]);
        Assert.Null(GameFurniture.Of(new EntityId(2001)));
    }

    [Fact]
    public void A_block_defined_again_replaces_the_prompt()
    {
        _room.Put(2000, Mirror);
        Define("mirrors", Look);
        Run(20);
        Define("mirrors", Look with { OnInteract = new InteractBlock { Prompt = "Look away" } });
        Run(60);
        Assert.Equal((GameFurnitureStatus.Ready, "Look away"), (Info(2000).Status, Info(2000).Interaction!.Prompt));
        Assert.Equal(Offers.CustomVerbId("Look away"), _room.ReadRuntime(2000)!.Value.Verb);
        Assert.Equal(3, _room.Entities[2000].Count);
    }

    [Fact]
    public void Of_two_blocks_for_one_piece_the_later_counts()
    {
        _room.Put(2000, Mirror);
        Define("mirrors", Look);
        Define("shiny", new() { Pieces = ["Prop_Decoration_T5_Mirror_A"], OnInteract = new InteractBlock { Prompt = "Polish" } });
        Run(20);
        Assert.Equal("furn-test:shiny", Info(2000).Block);
        Assert.Equal(Offers.CustomVerbId("Polish"), _room.ReadRuntime(2000)!.Value.Verb);
    }

    [Fact]
    public void Items_that_come_later_are_found_when_they_are_there()
    {
        _room.ItemCount = 5;
        _room.Put(2005, Lamp);
        Define("lamps", new() { Pieces = ["other-mod:lamp"], OnInteract = new InteractBlock { Verb = InteractVerb.Inspect } });
        Run(100);
        Assert.Null(GameFurniture.Of(new EntityId(2005)));
        _room.ItemCount = 6;
        Run(100);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2005).Status);
    }

    [Fact]
    public void A_world_with_thousands_of_pieces_gets_them_all_through_a_small_queue()
    {
        for (var i = 0u; i < 3000; i++) _room.Put(2000 + i, i % 2 == 0 ? Mirror : Tub);
        _room.Capacity = 64;
        var mirrors = Define("mirrors", Look);
        var baths = Define("baths", Bath);
        Run(1500);
        Assert.True(_room.Refused > 0);
        Assert.All(GameFurniture.Placed(mirrors), p => Assert.Equal(GameFurnitureStatus.Ready, p.Status));
        Assert.All(GameFurniture.Placed(baths), p => Assert.Equal(GameFurnitureStatus.Ready, p.Status));
        Assert.Equal((1500, 1500), (GameFurniture.Placed(mirrors).Count, GameFurniture.Placed(baths).Count));
        // many offers are looked after a part at a time: one that lost its prompt is still noticed within the same steps
        _room.Entities[2000].Remove(Offers.CheckPlayerInRange);
        Run(Offers.UpkeepSteps + 1);
        Assert.Equal(GameFurnitureStatus.Refused, Info(2000).Status);
    }

    [Fact]
    public void Another_world_starts_from_nothing()
    {
        _room.Put(2000, Mirror);
        Define("mirrors", Look);
        Run(20);
        Lifecycle.Phase = ServerPhase.Stopping;
        Lifecycle.Phase = ServerPhase.Idle;
        Run(1);
        Assert.Null(GameFurniture.Of(new EntityId(2000)));
        _room.Take(2000);
        _room.Put(2010, Mirror);
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        Run(20);
        Assert.Null(GameFurniture.Of(new EntityId(2000)));
        Assert.Equal(GameFurnitureStatus.Ready, Info(2010).Status);
    }

    // ---- a use -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_use_is_told_once_said_for_the_kind()
    {
        _room.Put(2000, Mirror);
        _room.Put(2003, Mirror);
        var uses = new List<GameFurnitureUse>();
        var mirrors = Define("mirrors", Look);
        var ear = GameFurniture.OnUse(mirrors, uses.Add);
        Run(20);
        Assert.True(Pressed(Ann, 2000));
        Assert.True(Pressed(Ben, 2003));
        Assert.Equal([new(Ann, new(2000), "furn-test:mirrors", new(Mirror)), new(Ben, new(2003), "furn-test:mirrors", new(Mirror))], uses);
        ear.Dispose();
        Assert.True(Pressed(Ann, 2000));
        Assert.Equal(2, uses.Count);
    }

    [Fact]
    public void A_use_takes_what_the_block_says()
    {
        _room.Put(2000, Mirror);
        var allowed = true;
        Define("mirrors", Look with
        {
            OnInteract = new InteractBlock { Prompt = "Look", Requires = new RequiresBlock { Item = "Material_T1_Plank", Count = 2, Time = DayPart.Night, If = _ => allowed } },
        });
        Run(20);
        Assert.False(Pressed(Ann, 2000));
        _room.Bags[Ann.Value] = (Plank, 2);
        Assert.False(Pressed(Ann, 2000));  // by day
        _room.Day = false;
        Assert.True(Pressed(Ann, 2000));
        _room.Bags[Ann.Value] = (Plank, 1);
        Assert.False(Pressed(Ann, 2000));
        _room.Bags[Ann.Value] = (Plank, 3);
        allowed = false;
        Assert.False(Pressed(Ann, 2000));
    }

    [Fact]
    public void One_player_sits_at_a_time()
    {
        _room.Put(2001, Tub);
        Define("baths", Bath);
        Run(20);
        Assert.True(Pressed(Ann, 2001));
        _room.Sitting[Ann.Value] = 2001;
        Assert.False(Pressed(Ben, 2001));
        _room.Sitting.Clear();
        Assert.True(Pressed(Ben, 2001));
    }

    // ---- the ear on entities ----------------------------------------------------------------------------------------------

    [Fact]
    public void An_ear_hears_its_categories_and_a_broken_one_stops_nobody()
    {
        var heard = new List<uint>();
        using var broken = EntitySeen.Listen("broken", () => EntityCategories.Prop, (_, _) => throw new InvalidOperationException("x"), _ => throw new InvalidOperationException("x"));
        using (EntitySeen.Listen("props", () => EntityCategories.Prop, (e, _) => heard.Add(e.Value), e => heard.Add(e.Value + 1)))
        {
            Assert.Equal(EntityCategories.Prop, EntitySeen.Wanted);
            EntitySeen.Tell(true, new EntityId(5000), null, EntityCategories.Prop);
            EntitySeen.Tell(true, new EntityId(6000), null, EntityCategories.Creature);
            EntitySeen.Tell(false, new EntityId(5000), null, EntityCategories.Prop);
        }
        EntitySeen.Tell(true, new EntityId(7000), null, EntityCategories.Prop);
        Assert.Equal([5000u, 5001u], heard);
    }
}
