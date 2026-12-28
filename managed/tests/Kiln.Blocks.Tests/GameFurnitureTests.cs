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
        public readonly Dictionary<uint, Guid> Templates = [];
        public Guid? Template(EntityId piece) => Templates.TryGetValue(piece.Value, out var t) ? t : TemplateOf(PlacedBy[piece.Value]);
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
            foreach (var parts in Entities.Values)
                if (SetsUp && parts.TryGetValue(GameFurnitureParts.Inventory, out var room) && parts.Remove(GameFurnitureParts.InventoryStart))
                {
                    Assert.True(parts.ContainsKey(GameFurnitureParts.InventoryState));
                    room[1] = 1;  // the game has set it up
                }
        }

        // ---- storage
        public readonly HashSet<uint> Full = [], Watched = [];
        public readonly Dictionary<Guid, string> No = [];
        public readonly List<IReadOnlyList<SavedFurniture>> Told = [];
        public readonly List<(uint Entity, string Block, string? Before)> Settings = [];
        public readonly Dictionary<Guid, string> Shown = [];
        public string? KeepsNothing;
        public string? Stopped { get; set; }
        public bool RefuseWatch { get; set; }
        public bool SetsUp = true;
        public bool Hosts { get; set; } = true;
        public bool Dedicated { get; set; } = true;
        public LoadingSave? Reading { get; set; }
        public bool NamesReady { get; set; } = true;
        public int NameCount => Known.Length;
        public IReadOnlyList<(uint Id, string Name)> Names() => Known;
        public string? Unfit(Guid template) => No.GetValueOrDefault(template);
        public GameFurnitureParts.Storage? Chest(int slots, out string why)
        {
            why = NoLayout ? "no layout" : "";
            return NoLayout ? null : new([(GameFurnitureParts.InventoryState, [1]), (GameFurnitureParts.InventoryStart, [0]), (GameFurnitureParts.Inventory, [(byte)slots, 0])], 0, 1, 0);
        }
        public string? Keep(IReadOnlyList<SavedFurniture> pieces)
        {
            if (KeepsNothing == null) Told.Add(pieces);
            return KeepsNothing;
        }
        public bool StorageReady(EntityId piece) => Entities[piece.Value][GameFurnitureParts.Inventory][1] == 1;
        public bool? Empty(EntityId piece) => !Full.Contains(piece.Value);
        public bool Watch(EntityId piece, bool on)
        {
            if (on && RefuseWatch) return false;
            Assert.True(on ? Watched.Add(piece.Value) : Watched.Remove(piece.Value));
            return true;
        }
        public void Set(EntityId piece, GameFurniturePlan plan, GameFurniturePlan? before) => Settings.Add((piece.Value, plan.Id, before?.Id));
        public void Look(string mod, Guid template, string block, IReadOnlyList<LookRule>? looks)
        {
            if (looks == null) Assert.True(Shown.Remove(template));
            else Shown[template] = block;
        }

        /// <summary>It came out of the save with something in it, as kiln.saves makes it.</summary>
        public void PutFilled(uint entity, uint item, int slots)
        {
            Put(entity, item);
            Entities[entity][GameFurnitureParts.InventoryState] = [0];
            Entities[entity][GameFurnitureParts.InventoryStart] = [0];
            Entities[entity][GameFurnitureParts.Inventory] = [(byte)slots, 0];
            Full.Add(entity);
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
        public readonly List<string> Lines = [];
        public void Log(ulong owner, LogLevel level, string text) => Lines.Add(text);
    }

    private static int Said(string text) => ((TickThread)Backend.Current).Lines.Count(l => l.Contains(text, StringComparison.Ordinal));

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
        Assert.Null(h["accepts"] ?? h["areaDeposit"] ?? h["looks"]);
        Assert.Equal(24, new FurnitureStorage().Slots);
        h = Lower(new() { Pieces = ["a"], Holds = new FurnitureStorage { AreaDeposit = true, Accepts = "game:*_food_*", Looks = [new() { Model = "item:Prop_Storage_24_T1_Box", FullAtLeast = 0.5 }] } })["holds"]!;
        Assert.True((bool)h["areaDeposit"]! && (bool)h["craftingStock"]!);  // the area deposit reaches crafting stock only
        Assert.Contains("_food_", h["accepts"]!.ToJsonString());
        Assert.Equal("item:Prop_Storage_24_T1_Box", (string)h["looks"]![0]!["model"]!);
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
        Assert.Equal("holds.looks[0].fullAtLeast", Wrong(new() { Pieces = ["a"], Holds = new() { Looks = [new() { Model = "item:b", FullAtLeast = 2 }] } }));
        Assert.Equal("holds.windowTitle", Wrong(new() { Pieces = ["a"], Holds = new() { WindowTitle = new string('x', 49) } }));
        Assert.Equal("sits.at", Wrong(new() { Pieces = ["a"], Sits = new() { At = new Vector3(0, 11, 0) } }));
        Assert.Equal("sits.facing", Wrong(new() { Pieces = ["a"], Sits = new() { Facing = double.NaN } }));
        Assert.Equal("onInteract.prompt", Wrong(new() { Pieces = ["a"], OnInteract = new InteractBlock { Prompt = new string('x', 64) } }));
        Assert.Equal("onInteract.toggle", Wrong(new() { Pieces = ["a"], OnInteract = new InteractBlock { Toggle = new ToggleBlock() } }));
        Assert.Equal("onInteract.requires.uses", Wrong(new() { Pieces = ["a"], OnInteract = prompt with { Requires = new() { Item = "b", Uses = true } } }));
        Assert.Equal("onInteract.onRefused", Wrong(new() { Pieces = ["a"], OnInteract = prompt with { OnRefused = [new EffectBlock { Heal = 1 }] } }));
    }

    [Theory]
    [InlineData(72, 72, 0)]
    [InlineData(80, 80, 1)]    // more than the game's largest box
    [InlineData(20, 24, 1)]    // no whole row
    [InlineData(0, 8, 1)]
    [InlineData(73, 80, 2)]
    [InlineData(500, 128, 2)]
    public void Slots_are_whole_rows_and_more_than_the_games_largest_box_is_a_warning(int asked, int gets, int warnings)
    {
        var mod = new ModBlocks("furn-warn", 1) { ManifestClients = "none" };
        var made = Compiler.Lower(mod, "things", new GameFurnitureBlock { Pieces = ["a"], Holds = new() { Slots = asked } });
        Assert.Equal(gets, (int)made.Low.Json["gameFurniture"]!["holds"]!["slots"]!);
        Define("things", new() { Pieces = ["a"], Holds = new() { Slots = asked } }, mod);
        Assert.Equal(warnings, mod.Warnings.Count(w => w.Contains("holds.slots")));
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
        h = BlockJson.Parse<GameFurnitureBlock>("""{ "pieces": ["a"], "holds": { "accepts": "game:*_food_*", "areaDeposit": true, "looks": [{ "model": "item:b", "fullAtMost": 0 }] } }""");
        Assert.True(h.Holds is { Accepts: not null, AreaDeposit: true, CraftingStock: false, Looks: [{ Model: "item:b", FullAtMost: 0 }] });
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
        Assert.False(GameFurnitureRuntime.Listening);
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
        Assert.False(GameFurnitureRuntime.Listening);
        Define("mirrors", Look);
        Run(10);
        Assert.True(GameFurnitureRuntime.Listening);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);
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

    // ---- storage ---------------------------------------------------------------------------------------------------------

    private sealed class UnreadableItems : IJournalItems
    {
        public bool? HoldsItems(Guid template) => false;  // a cabinet has no inventory in game data
        public bool? LiveInventory(EntityId entity) => entity.Value == 2000;
        public InventoryContents? Read(EntityId entity) => throw new NotSupportedException("inventory read failed");
        public JournalGear? Gear(InventorySlot slot) => throw new NotSupportedException();
        public int? Fuel(EntityId itemEntity) => throw new NotSupportedException();
        public Task<JournalGive> Give(EntityId container, JournalStack stack, SlotId slot) => throw new NotSupportedException();
        public Task<string?> SetFuel(EntityId itemEntity, int units) => throw new NotSupportedException();
        public Task NextTick() => throw new NotSupportedException();
    }

    [Fact]
    public void KeepFilledContainers_protects_an_unreadable_live_inventory_even_on_a_plain_template()
    {
        var prior = JournalItems.IO;
        try
        {
            JournalItems.IO = new UnreadableItems();
            var cabinet = new PlacedProp(new EntityId(2000), Room.TemplateGuid(Cabinet), "cabinet", default, Quaternion.Identity,
                Vector3.One, Cabinet, TemplateKind.Prop, default);
            var plain = cabinet with { Entity = new EntityId(2001) };
            Assert.Null(Build.KeptFilled(plain));
            Assert.Null(JournalItems.Snapshot(plain));
            Assert.Equal(PropRemoveRefusal.ItemsUnreadable, Build.KeptFilled(cabinet)?.Refusal);
            Assert.Equal("inventory read failed", JournalItems.Snapshot(cabinet)?.Unread);
        }
        finally { JournalItems.IO = prior; }
    }

    private static readonly GameFurnitureBlock Pantry = new() { Pieces = ["Prop_Decoration_T1_Cabinet_*"], Holds = new() { Slots = 48 } };

    [Fact]
    public void Late_game_furniture_calls_do_nothing_even_before_argument_checks()
    {
        _room.Put(2000, Mirror);
        var mirrors = Define("mirrors", Look);
        Run(15);
        var boot = HostAccess.CreateContext(new ModInfo("late-furniture", "late-furniture", "1", ""), 0x9b02, "");
        boot.EndBoot();
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = boot;
        try
        {
            Assert.Null(GameFurniture.Of(new EntityId(2000)));
            Assert.Empty(GameFurniture.Placed(mirrors));
            Assert.Same(GameFurnitureRuntime.NoUse, GameFurniture.OnUse(null!, null!));
            Assert.False(GameFurniture.Available);
        }
        finally { ModContext.CurrentMod = outer; }
    }

    [Fact]
    public void An_unprotected_piece_cannot_take_an_item()
    {
        _room.RefuseWatch = true;
        _room.Put(2000, Cabinet);
        Define("cabinets", Pantry);
        Run(30);
        Assert.Empty(_room.Entities[2000]);
        Assert.Equal(GameFurnitureStatus.Refused, Info(2000).Status);
    }

    [Fact]
    public void Game_furniture_is_regular_api()
    {
        foreach (var type in new[] { typeof(GameFurnitureBlock), typeof(FurnitureStorage), typeof(GameFurniture), typeof(GameFurnitureUse), typeof(GameFurnitureStatus), typeof(GameFurnitureInfo) })
            Assert.DoesNotContain(type.CustomAttributes, a => a.AttributeType.Name == "ExperimentalAttribute");
    }

    [Fact]
    public void A_placing_item_alone_does_not_make_a_different_template_safe_to_fill()
    {
        _room.Put(2000, Cabinet);
        _room.Templates[2000] = Room.TemplateGuid(Mirror);
        Define("cabinets", Pantry);
        Run(30);
        Assert.Empty(_room.Entities[2000]);
        Assert.Empty(_room.Watched);
    }

    [Fact]
    public void An_unfit_piece_with_an_existing_inventory_never_gets_a_window()
    {
        _room.No[Room.TemplateGuid(Cabinet)] = "own inventory";
        _room.PutFilled(2000, Cabinet, 24);
        Define("cabinets", Pantry);
        Run(30);
        Assert.Equal(GameFurnitureStatus.Refused, Info(2000).Status);
        Assert.False(_room.Has(2000, Offers.InteractionOfferRuntime));
        Assert.Empty(_room.Watched);
    }

    [Fact]
    public void A_failed_save_hook_during_a_partial_install_stops_the_setup()
    {
        _room.Put(2000, Cabinet);
        _room.Capacity = 1;
        Define("cabinets", Pantry);
        Run(1);
        Assert.Single(_room.Entities[2000]);
        _room.Stopped = "it failed";
        Run(200);
        Assert.False(_room.Has(2000, GameFurnitureParts.Inventory));
        Assert.Equal(GameFurnitureStatus.Refused, Info(2000).Status);
        Assert.Empty(_room.Watched);
    }

    [Fact]
    public void A_partial_queue_does_not_skip_a_failed_prerequisite_on_the_next_step()
    {
        _room.Capacity = 1;
        _room.Put(2000, Cabinet);
        Define("cabinets", Pantry);
        Run(1);
        Assert.True(_room.Entities[2000].Remove(GameFurnitureParts.InventoryState));  // refused at dispatch
        _room.Capacity = 256;
        Run(100);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);
        Assert.True(_room.Has(2000, GameFurnitureParts.InventoryState));
    }

    [Fact]
    public void The_last_storage_rule_can_go_while_item_names_are_unavailable()
    {
        Define("cabinets", Pantry);
        Run(5);
        Assert.NotEmpty(Assert.Single(_room.Told));
        _room.NamesReady = false;
        GameFurnitureRuntime.Forget("furn-test");
        Run(5);
        Assert.Empty(_room.Told[^1]);
        Assert.False(GameFurnitureRuntime.Listening);
    }

    [Fact]
    public void Replacing_storage_with_a_seat_updates_the_reader_as_well()
    {
        Define("cabinets", Pantry);
        Run(10);
        Define("seats", Bath with { Pieces = Pantry.Pieces });
        Run(10);
        Assert.Empty(_room.Told[^1]);
    }
    private static readonly uint[] StorageParts = [GameFurnitureParts.Inventory, GameFurnitureParts.InventoryState,
        Offers.InteractionOfferRuntime, Offers.CheckPlayerInRange, Offers.ClientInteractionOffer];

    [Fact]
    public void A_cabinet_gets_an_inventory_and_a_chests_prompt()
    {
        _room.Put(2000, Cabinet);
        Define("cabinets", Pantry);
        for (var i = 0; i < 20; i++)
        {
            Run(1);
            // nobody can open it before the game set it up, and none is there without the save knowing of it
            if (_room.Has(2000, Offers.InteractionOfferRuntime)) Assert.Contains(2000u, _room.Watched);
            if (_room.Has(2000, GameFurnitureParts.Inventory)) Assert.NotEmpty(_room.Told);
        }
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);
        Assert.Equal(StorageParts.Order(), _room.Entities[2000].Keys.Order());
        Assert.Equal(48, _room.Entities[2000][GameFurnitureParts.Inventory][0]);
        Assert.Equal((0x3e49c160u, 0x4e82e309u), (_room.ReadRuntime(2000)!.Value.Sequence, _room.ReadRuntime(2000)!.Value.Verb));  // what the game's own chests have
        Assert.Equal((2000u, "furn-test:cabinets", null), Assert.Single(_room.Settings));
        var told = Assert.Single(Assert.Single(_room.Told));
        Assert.Equal((Cabinet, Room.TemplateGuid(Cabinet), 48), (told.Item, told.Template, told.Slots));
    }

    [Fact]
    public void The_save_knows_the_pieces_before_a_world_runs_and_without_the_item_catalog()
    {
        Lifecycle.Phase = ServerPhase.Stopping;
        Lifecycle.Phase = ServerPhase.Idle;
        (_room.NamesReady, _room.ItemCount) = (false, 0);
        Define("cabinets", Pantry with { Holds = new() { Slots = 16, WindowTitle = "Pantry" } });
        Run(3);
        Assert.Empty(_room.Told);
        _room.NamesReady = true;
        Run(1);
        var told = Assert.Single(Assert.Single(_room.Told));
        Assert.Equal((Cabinet, 16, "Pantry"), (told.Item, told.Slots, told.Title));
        Assert.Equal(0, _room.Reads);  // and nothing of a world was asked for
        Run(500);
        Assert.Single(_room.Told);
    }

    [Theory]
    [InlineData(true, false, 0)]   // a dedicated server knows its save first, then come the registries, then it reads
    [InlineData(true, true, 1)]    // ... and one that read before they came
    [InlineData(false, false, 1)]  // a hosted game reads at once
    public void A_world_read_before_the_registries_are_there_is_said_and_only_then(bool dedicated, bool readFirst, int said)
    {
        (_room.NamesReady, _room.Dedicated) = (false, dedicated);
        Define("cabinets", Pantry);
        var save = new LoadingSave("w", 5, 0);
        _room.Reading = save;
        GameFurnitureRuntime.BeforeRead(save);
        Run(3);
        if (readFirst) _room.Reading = null;
        Run(2);
        _room.NamesReady = true;
        Run(3);
        _room.Reading = null;
        Run(100);
        Assert.Equal(said, Said("the registries were not ready as the game read world w"));
        Assert.Single(_room.Told);
    }

    [Fact]
    public void A_name_nothing_has_is_said_once_the_catalog_is_there()
    {
        _room.ItemCount = 0;
        Define("cabinets", new() { Pieces = ["Prop_Decoration_*_Cabinet_*"], Holds = new() { Slots = 16 } });
        Define("nothing", new() { Pieces = ["Prop_Nothing_*"], Holds = new() { Slots = 16 } });
        Run(60);
        Assert.Equal(0, Said("names no piece"));
        _room.ItemCount = 6;
        Run(120);
        Assert.Equal(1, Said("names no piece"));
        Assert.Equal(1, Said("furn-test:nothing: \"Prop_Nothing_*\" names no piece"));
    }

    [Fact]
    public void A_filled_piece_out_of_the_save_keeps_its_inventory_and_gets_its_prompt()
    {
        Define("cabinets", Pantry);
        Run(1);
        _room.PutFilled(2000, Cabinet, 128);
        EntitySeen.Tell(true, new EntityId(2000), Room.TemplateGuid(Cabinet), EntityCategories.Prop);  // as the world loads
        var room = _room.Entities[2000][GameFurnitureParts.Inventory];
        Run(20);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);
        Assert.Same(room, _room.Entities[2000][GameFurnitureParts.Inventory]);
        Assert.Equal(128, room[0]);
        Assert.Contains(2000u, _room.Watched);
        _room.Take(2000);
        EntitySeen.Tell(false, new EntityId(2000), Room.TemplateGuid(Cabinet), EntityCategories.Prop);
        Assert.Empty(_room.Watched);
    }

    [Fact]
    public void Storage_is_not_given_while_it_could_not_be_saved()
    {
        _room.KeepsNothing = "no such save here";
        _room.Put(2000, Cabinet);
        Define("cabinets", Pantry);
        Run(50);
        Assert.Equal((GameFurnitureStatus.Refused, "no such save here"), (Info(2000).Status, Info(2000).Why));
        Assert.Empty(_room.Entities[2000]);
    }

    [Fact]
    public void No_further_piece_gets_storage_once_the_save_failed()
    {
        _room.Put(2000, Cabinet);
        Define("cabinets", Pantry);
        Run(20);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);
        _room.Stopped = "it failed";
        _room.Put(2001, Cabinet);
        EntitySeen.Tell(true, new EntityId(2001), Room.TemplateGuid(Cabinet), EntityCategories.Prop);
        Run(20);
        Assert.Equal((GameFurnitureStatus.Refused, "it failed"), (Info(2001).Status, Info(2001).Why));
        Assert.Empty(_room.Entities[2001]);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);  // what is there stays open
    }

    [Fact]
    public void Without_a_known_layout_nothing_holds_items()
    {
        _room.NoLayout = true;
        _room.Put(2000, Cabinet);
        Define("cabinets", Pantry);
        Run(50);
        Assert.Equal((GameFurnitureStatus.Refused, "no layout"), (Info(2000).Status, Info(2000).Why));
        Assert.Empty(_room.Entities[2000]);
    }

    [Fact]
    public void A_piece_with_an_inventory_or_a_prompt_from_the_game_is_never_storage()
    {
        _room.No[Room.TemplateGuid(Chair)] = "it has an inventory of its own from the game";
        _room.Put(2000, Chair);
        _room.Put(2001, Cabinet);
        Define("all", new() { Pieces = ["*Chair*", "*Cabinet*"], Holds = new() });
        Run(50);
        Assert.Equal((GameFurnitureStatus.Refused, "it has an inventory of its own from the game"), (Info(2000).Status, Info(2000).Why));
        Assert.Empty(_room.Entities[2000]);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2001).Status);
        Assert.Equal(Cabinet, Assert.Single(Assert.Single(_room.Told)).Item);
    }

    [Fact]
    public void A_box_that_was_left_without_the_mod_stays_one_until_the_next_load_and_says_so()
    {
        // the game's own box, placed by the cabinet's item: an inventory and a prompt from the game
        _room.Put(2000, Cabinet, GameFurnitureParts.Inventory, Offers.InteractionOfferRuntime);
        var before = _room.Entities[2000].ToDictionary();
        Define("cabinets", Pantry);
        Run(100);
        Assert.Equal((GameFurnitureStatus.Refused, GameFurnitureRuntime.ABox), (Info(2000).Status, Info(2000).Why));
        Assert.Equal(before, _room.Entities[2000]);
    }

    [Fact]
    public void A_mod_that_goes_leaves_a_filled_piece_the_chest_it_is_and_takes_an_empty_ones_prompt()
    {
        _room.Put(2000, Cabinet);
        _room.Put(2001, Cabinet);
        Define("cabinets", Pantry);
        Run(20);
        _room.Full.Add(2000);
        GameFurnitureRuntime.Forget("furn-test");
        Run(700);
        Assert.Equal(StorageParts.Order(), _room.Entities[2000].Keys.Order());
        Assert.True(Pressed(Ann, 2000));  // what is in it can still be reached
        Assert.Contains(2000u, _room.Watched);
        Assert.Equal([GameFurnitureParts.InventoryState, GameFurnitureParts.Inventory], _room.Entities[2001].Keys.Order());  // the inventory itself never goes while the world runs
        Assert.False(_room.Has(2001, Offers.InteractionOfferRuntime));
        Assert.Empty(_room.Told[^1]);
        _room.Full.Clear();
        Run(700);
        Assert.False(_room.Has(2000, Offers.InteractionOfferRuntime));  // emptied: now its prompt goes too
        Assert.True(_room.Has(2000, GameFurnitureParts.Inventory));
    }

    [Fact]
    public void A_mod_that_reloads_keeps_what_is_in_its_pieces_and_their_prompt()
    {
        _room.Put(2000, Cabinet);
        Define("cabinets", Pantry);
        Run(20);
        _room.Full.Add(2000);
        var (room, prompt) = (_room.Entities[2000][GameFurnitureParts.Inventory], _room.Entities[2000][Offers.InteractionOfferRuntime]);
        GameFurnitureRuntime.Forget("furn-test");
        Run(5);
        Define("cabinets", Pantry with { Holds = new() { Slots = 8, CraftingStock = true } });
        Run(400);
        Assert.Equal(GameFurnitureStatus.Ready, Info(2000).Status);
        Assert.Same(room, _room.Entities[2000][GameFurnitureParts.Inventory]);  // its slots change at the next load
        Assert.Same(prompt, _room.Entities[2000][Offers.InteractionOfferRuntime]);
        Assert.True(Info(2000).Settings.Holds!.CraftingStock);
        Assert.Equal((2000u, "furn-test:cabinets", "furn-test:cabinets"), _room.Settings[^1]);
        Assert.Equal(8, Assert.Single(_room.Told[^1]).Slots);
    }

    [Fact]
    public void A_filled_piece_becomes_nothing_else_before_it_is_empty()
    {
        _room.Put(2000, Cabinet);
        Define("cabinets", Pantry);
        Run(20);
        _room.Full.Add(2000);
        Define("seats", Bath with { Pieces = Pantry.Pieces });
        Run(400);
        Assert.Equal((GameFurnitureStatus.Refused, GameFurnitureRuntime.StillFull), (Info(2000).Status, Info(2000).Why));
        Assert.False(_room.Has(2000, GameFurnitureParts.Place));
        Assert.True(Pressed(Ann, 2000));
        _room.Full.Clear();
        Run(700);
        Assert.Equal((GameFurnitureStatus.Ready, (string?)null), (Info(2000).Status, Info(2000).Why));
        Assert.True(_room.Has(2000, GameFurnitureParts.Place));
    }

    [Fact]
    public void Storage_the_game_does_not_set_up_shows_no_prompt()
    {
        _room.SetsUp = false;
        _room.Put(2000, Cabinet);
        Define("cabinets", Pantry);
        Run(200);
        Assert.Equal(GameFurnitureStatus.Refused, Info(2000).Status);
        Assert.False(_room.Has(2000, Offers.InteractionOfferRuntime));
    }

    [Fact]
    public void A_world_full_of_cabinets_gets_its_storage_through_a_small_queue()
    {
        for (var i = 0u; i < 1000; i++) _room.Put(2000 + i, Cabinet);
        _room.Capacity = 64;
        var cabinets = Define("cabinets", Pantry);
        Run(1500);
        Assert.True(_room.Refused > 0);
        Assert.Equal(1000, GameFurniture.Placed(cabinets).Count);
        Assert.All(GameFurniture.Placed(cabinets), p => Assert.Equal(GameFurnitureStatus.Ready, p.Status));
        Assert.Equal(1000, _room.Watched.Count);
    }

    [Fact]
    public void Looks_by_contents_go_on_the_kinds_a_block_names_and_off_again()
    {
        Define("cabinets", Pantry with { Holds = new() { Looks = [new() { Model = "item:Prop_Decoration_T2_Tub", FullAtLeast = 0.5 }] } });
        Run(5);
        Assert.Equal([(Room.TemplateGuid(Cabinet), "furn-test:cabinets")], _room.Shown.Select(s => (s.Key, s.Value)));
        Define("cabinets", Pantry);
        Run(5);
        Assert.Empty(_room.Shown);
    }

    [Fact]
    public void With_no_storage_block_the_save_is_told_nothing()
    {
        _room.Put(2000, Mirror);
        Define("mirrors", Look);
        Run(200);
        GameFurnitureRuntime.Forget("furn-test");
        Run(200);
        Assert.Empty(_room.Told);
        Assert.Empty(_room.Watched);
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
