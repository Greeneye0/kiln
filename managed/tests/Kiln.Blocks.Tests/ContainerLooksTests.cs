// SPDX-License-Identifier: MIT
// Looks by contents (1.0), with no game: what a block lowers to, which look shows for which contents, how often a container that
// fills up changes, how placed ones are found, and what happens when a mod, a model or the world goes.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[CollectionDefinition("container looks", DisableParallelization = true)]
public sealed class ContainerLooksCollection;

[Collection("container looks")]
public sealed class ContainerLooksTests : IDisposable
{
    private static readonly Guid Shelf = Guid.Parse("22222222-0000-4000-8000-000000000001"), Cabinet = Guid.Parse("22222222-0000-4000-8000-000000000002");
    private static readonly EntityId A = new(4100), B = new(4101);
    private const uint Bread = 10, Iron = 11;
    private static readonly GameModelRef Empty = GameModelRef.Prop("Shelf_Empty"), Half = GameModelRef.Prop("Shelf_Half"), Full = GameModelRef.Prop("Shelf_Full");
    private static readonly LookRule[] Three = [new(Empty, null, null, 0, null), new(Full, null, 0.75, null, null), new(Half, null, null, null, null)];

    private sealed class Game : ILookWorld
    {
        public readonly Dictionary<uint, (Guid Template, uint[] Slots)> Here = [];
        public readonly Dictionary<uint, GameModelRef> Shown = [];
        public readonly List<(uint Entity, GameModelRef Model)> Changes = [];
        public readonly HashSet<GameModelRef> Missing = [];
        public readonly HashSet<uint> WithoutInventory = [];
        public readonly Dictionary<string, uint> Names = [];
        public readonly Dictionary<ItemSelector, uint[]> Items = new() { ["a:bread"] = [Bread], ["a:iron"] = [Iron] };
        public readonly List<string> Lines = [];
        public bool Listening;
        public int Searches, Reads;
        public bool Ready = true, Initialized = true;
        public object? List = new();

        public bool Running { get; set; } = true;
        public string? Off { get; set; }
        public bool Events { get; set; } = true;
        public IReadOnlyList<EntityId> Containers()
        {
            Searches++;
            return [.. Here.Keys.Where(e => !WithoutInventory.Contains(e)).Select(e => new EntityId(e))];
        }
        public Guid? Template(EntityId entity) => Here.TryGetValue(entity.Value, out var c) ? c.Template : null;
        public InventoryContents? Read(EntityId entity)
        {
            Reads++;
            if (!Here.TryGetValue(entity.Value, out var c)) return null;
            // the game's inventories are pages of 8: a shelf of 20 slots lists 24
            var slots = Enumerable.Range(0, (c.Slots.Length + 7) / 8 * 8).Select(i => new InventorySlot(default, new ItemId(i < c.Slots.Length ? c.Slots[i] : 0),
                i < c.Slots.Length && c.Slots[i] != 0 ? 1 : 0, default, 0, null, InventoryCategory.Generic, i / 8, false, false, false, 0)).ToList();
            return new InventoryContents(entity, Initialized, 0, c.Slots.Length, c.Slots.Length, [], slots);
        }
        public bool Show(EntityId entity, GameModelRef model)
        {
            if (Missing.Contains(model)) return false;
            if (Shown.GetValueOrDefault(entity.Value) == model) return true;
            Changes.Add((entity.Value, model));
            Shown[entity.Value] = model;
            return true;
        }
        public uint? ItemNamed(string name) => Names.TryGetValue(name, out var id) ? id : null;
        public object? ItemList => List;
        public Task<ItemSelectorItems> Resolve(ItemSelector selector) => Task.FromResult(
            Ready ? new ItemSelectorItems(Items[selector], [], true) : new ItemSelectorItems([], ["preparing"], false));
        public void Listen(bool on) => Listening = on;
        public void Log(LogLevel level, string text) => Lines.Add(text);

        public void Fill(EntityId shelf, int used, uint item = Iron)
        {
            var (_, slots) = Here[shelf.Value];
            for (var i = 0; i < slots.Length; i++) slots[i] = i < used ? item : 0;
            if (Listening) ContainerLooks.OnContents(shelf);
        }
        public GameModelRef Of(EntityId shelf) => Shown.GetValueOrDefault(shelf.Value);
    }

    private readonly Game _game = new();
    private ulong _step;

    public ContainerLooksTests()
    {
        ContainerLooks.ResetForTests(_game);
        _game.Here[A.Value] = (Shelf, new uint[20]);
    }

    public void Dispose()
    {
        ContainerLooks.ResetForTests();
        Folder.Delete(true);
    }

    private readonly DirectoryInfo Folder = Directory.CreateTempSubdirectory("kiln-looks");

    private void Run(int steps)
    {
        for (var i = 0; i < steps; i++) ContainerLooks.OnTick(++_step);
    }

    /// <summary>A mod with a model file in its folder.</summary>
    private ModBlocks Mod(string clients = "mod")
    {
        Directory.CreateDirectory(Path.Combine(Folder.FullName, "models"));
        File.WriteAllBytes(Path.Combine(Folder.FullName, "models", "shelf-empty.glb"), []);
        return new("m", 1) { ManifestClients = clients, OwnedByMod = true, BootDirectory = Folder.FullName };
    }

    // ---- the block ----

    [Fact]
    public void A_block_says_its_looks_in_json_and_in_code()
    {
        var fromJson = System.Text.Json.JsonSerializer.Deserialize<ContainerBlock>("""
            { "name": "Bookshelf", "slots": 16, "lid": { "moves": false }, "looks": [
              { "model": "models/shelf-empty.glb", "fullAtMost": 0 },
              { "model": "item:Prop_Decoration_T5_Shelf", "holds": "game:*_food_*", "fullAtLeast": 0.5 },
              { "model": "prop:Some_Template" } ] }
            """, BlockJson.SharedOptions)!;
        var inCode = new ContainerBlock
        {
            Name = "Bookshelf", Slots = 16, Lid = new LidBlock { Moves = false },
            Looks =
            [
                new ContainerLook { Model = "models/shelf-empty.glb", FullAtMost = 0 },
                new ContainerLook { Model = "item:Prop_Decoration_T5_Shelf", Holds = "game:*_food_*", FullAtLeast = 0.5 },
                new ContainerLook { Model = "prop:Some_Template" },
            ],
        };
        var a = Compiler.Lower(Mod(), "bookshelf", fromJson).Low.Json["furniture"]!["looks"]!;
        Assert.True(JsonNode.DeepEquals(a, Compiler.Lower(Mod(), "bookshelf", inCode).Low.Json["furniture"]!["looks"]), a.ToJsonString());
        Assert.Equal(3, a.AsArray().Count);
        Assert.Equal(Compiler.WornModelGuid("m", "models/shelf-empty.glb").ToString(), (string?)a[0]!["model"]);
        Assert.Equal("item:Prop_Decoration_T5_Shelf", (string?)a[1]!["model"]);
        Assert.False(Compiler.Lower(Mod(), "plain", new ContainerBlock { Name = "Plain" }).Low.Json["furniture"]!.AsObject().ContainsKey("looks"));
    }

    [Fact]
    public void The_example_of_the_docs_works_as_it_is()
    {
        var page = File.ReadAllText(Path.Combine(Root(), "docs", "kiln", "modding", "world-blocks.md"));
        var from = page.IndexOf("```jsonc", page.IndexOf("### Looks by contents", StringComparison.Ordinal), StringComparison.Ordinal) + 8;
        var json = JsonNode.Parse(page[from..page.IndexOf("```", from, StringComparison.Ordinal)])!["containers"]!["bookshelf"]!;
        var block = System.Text.Json.JsonSerializer.Deserialize<ContainerBlock>(json, BlockJson.SharedOptions)!;
        var mod = Mod("kiln");
        Compiler.Lower(mod, "bookshelf", block).Low.RunAfterCommitForTests();
        Assert.Empty(mod.Warnings);
        Assert.Equal(2, block.Looks!.Count);
        // three items the game has, and none with a skeleton
        foreach (var model in (string[])[.. block.Looks.Select(l => l.Model), (string)json["visual"]!["model"]!])
            Assert.True(FurnitureRigs.IsKnownRigid(model["item:".Length..]), model);

        static string Root()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "docs", "kiln", "modding"))) dir = dir.Parent;
            return dir!.FullName;
        }
    }

    [Theory]
    [InlineData("""{ "model": "shelf" }""", "looks[0].model")]
    [InlineData("""{ "model": "item:" }""", "looks[0].model")]
    [InlineData("""{ "model": "prop:" }""", "looks[0].model")]
    [InlineData("""{ "model": "prop:X", "fullAtLeast": 50 }""", "looks[0].fullAtLeast")]
    [InlineData("""{ "model": "prop:X", "fullAtMost": -0.1 }""", "looks[0].fullAtMost")]
    [InlineData("""{ "model": "prop:X", "fullAtLeast": 0.6, "fullAtMost": 0.5 }""", "looks[0].fullAtLeast")]
    public void A_look_that_can_t_be_meant_names_its_field(string look, string field)
    {
        var block = System.Text.Json.JsonSerializer.Deserialize<ContainerBlock>($$"""{ "name": "Shelf", "lid": { "moves": false }, "looks": [{{look}}] }""", BlockJson.SharedOptions)!;
        Assert.Equal(field, Assert.Throws<BlockError>(() => Compiler.Lower(Mod(), "shelf", block)).Field);
    }

    [Fact]
    public void Only_a_model_of_the_mod_s_own_asks_every_player_for_the_mod()
    {
        static ContainerBlock With(string model) => new() { Name = "Shelf", Lid = new LidBlock { Moves = false }, Looks = [new ContainerLook { Model = model, FullAtMost = 0 }] };
        Compiler.Lower(Mod("kiln"), "a", With("item:Prop_Decoration_T5_Shelf"));
        Compiler.Lower(Mod("kiln"), "b", With("prop:Some_Template"));
        var own = Assert.Throws<BlockError>(() => Compiler.Lower(Mod("kiln"), "c", With("models/shelf-empty.glb")));
        Assert.Equal("looks[0].model", own.Field);
        Assert.Contains("KilnClients", own.Problem);
        Compiler.Lower(Mod(), "c", With("models/shelf-empty.glb"));
        Assert.Equal("looks[0].model", Assert.Throws<BlockError>(() => Compiler.Lower(Mod("kiln"), "d", With("33333333-0000-4000-8000-000000000001"))).Field);
    }

    [Fact]
    public void A_look_that_could_never_show_is_a_warning_that_says_what_to_do()
    {
        IReadOnlyList<string> Notes(string name, ContainerBlock block)
        {
            var mod = Mod();
            Compiler.Lower(mod, name, block).Low.RunAfterCommitForTests();
            return mod.Warnings;
        }
        ContainerLook[] rigid = [new ContainerLook { Model = "models/shelf-empty.glb", FullAtMost = 0 }];
        Assert.Contains("lid.moves", Assert.Single(Notes("lid", new ContainerBlock { Name = "Box", Looks = rigid })));
        Assert.Empty(Notes("still", new ContainerBlock { Name = "Box", Lid = new LidBlock { Moves = false }, Looks = rigid }));
        Assert.Empty(Notes("shelf", new ContainerBlock { Name = "Shelf", Visual = new VisualBlock { Model = "item:Prop_Decoration_T5_Shelf" }, Looks = rigid }));
        Assert.Contains("put it last", Assert.Single(Notes("order", new ContainerBlock
        {
            Name = "Box", Lid = new LidBlock { Moves = false }, Looks = [new ContainerLook { Model = "prop:X" }, .. rigid],
        })));
        // what the block said is what runs
        Run(5);
        Assert.True(_game.Listening);
    }

    [Fact]
    public void A_handle_knows_the_template_of_what_it_places()
    {
        void Same<T>(string name, T block) where T : PropBlock
        {
            var made = Compiler.Lower(Mod(), name, block);
            var handle = Assert.IsAssignableFrom<BlockHandle<T>>(made.Handle);
            Assert.Equal((string?)made.Low.Json["templates"]![0]!["guid"], handle.PlacedTemplate.ToString());
            Assert.NotEqual(handle.Guid, handle.PlacedTemplate);
        }
        Same("shelf", new ContainerBlock { Name = "Shelf" });
        Same("renamed", new ContainerBlock { Name = "Shelf", Was = "shelf" });
        Same("vase", new PropBlock { Name = "Vase", Visual = new VisualBlock { Like = "Prop_Decoration_T2_Vase_Clay_01" } });
        Assert.Equal(Guid.Empty, new BlockHandle<EffectBlock>("m", "e", Guid.NewGuid(), "e", new EffectBlock()).PlacedTemplate);
    }

    // ---- which look ----

    [Theory]
    [InlineData(0, "Shelf_Empty")]
    [InlineData(1, "Shelf_Half")]
    [InlineData(14, "Shelf_Half")]
    [InlineData(15, "Shelf_Full")]  // of its 20 slots, not of the 24 its pages have
    [InlineData(20, "Shelf_Full")]
    public void The_share_of_its_slots_picks_the_look(int used, string look)
    {
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        _game.Fill(A, used);
        Run(3);
        Assert.Equal(GameModelRef.Prop(look), _game.Of(A));
    }

    [Theory]
    [InlineData(0.33, null, 1, 3, true)]
    [InlineData(null, 0.33, 1, 3, true)]
    [InlineData(0.34, null, 1, 3, false)]
    [InlineData(0.001, null, 0, 120, false)]  // anything above 0 asks for something in it
    [InlineData(0.001, null, 1, 120, true)]
    [InlineData(1.0, null, 119, 120, false)]  // full is full
    [InlineData(1.0, null, 120, 120, true)]
    [InlineData(null, 0.999, 120, 120, false)]
    [InlineData(null, 0.0, 1, 120, false)]
    [InlineData(0.0, 1.0, 0, 8, true)]
    public void A_share_means_the_slots_it_is_written_for(double? atLeast, double? atMost, int used, int slots, bool fits) =>
        Assert.Equal(fits, new LookRule(Full, null, atLeast, atMost, null).Fits(used / (double)slots));

    [Fact]
    public void The_first_look_that_fits_shows_and_items_can_be_the_condition()
    {
        ContainerLooks.SetKind("m", Shelf, "pantry", [new(Half, null, null, null, "a:bread"), new(Full, null, 0.5, null, null)]);
        Run(3);
        Assert.Equal(GameModelRef.None, _game.Of(A));  // no look fits: its own
        _game.Fill(A, 10);
        Run(200);
        Assert.Equal(Full, _game.Of(A));
        _game.Fill(A, 10, Bread);
        Run(200);
        Assert.Equal(Half, _game.Of(A));
        _game.Fill(A, 0);
        Run(200);
        Assert.Equal(GameModelRef.None, _game.Of(A));
    }

    [Fact]
    public void Until_the_items_are_known_nothing_changes_and_a_list_that_can_t_be_read_leaves_only_its_look_out()
    {
        _game.Ready = false;
        ContainerLooks.SetKind("m", Shelf, "pantry", [new(Half, null, null, null, "a:bread"), new(Full, null, null, null, null)]);
        _game.Fill(A, 10, Bread);
        Run(1);
        Assert.Empty(_game.Changes);
        Run(60);
        Assert.Equal(Full, _game.Of(A));
        Assert.Contains(_game.Lines, l => l.Contains("preparing"));
        _game.Ready = true;
        Run(ContainerLooks.Again + 200);
        Assert.Equal(Half, _game.Of(A));
        // another mod's item joins the list: the containers are looked at again
        _game.Items["a:bread"] = [];
        _game.List = new();
        Run(200);
        Assert.Equal(Full, _game.Of(A));
        Assert.Single(_game.Lines);
    }

    // ---- few changes ----

    [Fact]
    public void An_item_list_replacement_that_fails_once_retries_and_discards_the_old_selection()
    {
        ContainerLooks.SetKind("m", Shelf, "pantry", [new(Half, null, null, null, "a:bread"), new(Full, null, null, null, null)]);
        _game.Fill(A, 10, Bread);
        Run(80);
        Assert.Equal(Half, _game.Of(A));
        _game.List = new();
        _game.Ready = false;
        Run(200);
        Assert.Equal(Full, _game.Of(A));
        _game.Ready = true;
        Run(ContainerLooks.Again + 200);
        Assert.Equal(Half, _game.Of(A));
        Assert.Single(_game.Lines);
    }

    [Fact]
    public void A_missing_item_list_warns_and_leaves_the_other_rules_working()
    {
        _game.List = null;
        ContainerLooks.SetKind("m", Shelf, "pantry", [new(Half, null, null, null, "a:bread"), new(Full, null, null, null, null)]);
        _game.Fill(A, 10, Bread);
        Run(ContainerLooks.Again + 200);
        Assert.Equal(Full, _game.Of(A));
        Assert.Single(_game.Lines);
        _game.List = new();
        Run(200);
        Assert.Equal(Half, _game.Of(A));
    }

    [Fact]
    public void Continuous_changes_do_not_starve_any_of_three_hundred_shelves()
    {
        _game.Here.Clear();
        for (uint e = 5000; e < 5300; e++) _game.Here[e] = (Shelf, new uint[16]);
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(30);
        _game.Changes.Clear();
        for (var i = 0; i < ContainerLooks.MaxWait + 40; i++)
        {
            foreach (var e in _game.Here.Keys) _game.Fill(new EntityId(e), 15 + i % 2);
            var reads = _game.Reads;
            Run(1);
            Assert.InRange(_game.Reads - reads, 0, ContainerLooks.LooksAStep);
        }
        Assert.Equal(300, _game.Changes.Count);
        Assert.All(_game.Changes, c => Assert.Equal(Full, c.Model));
    }

    [Fact]
    public void Twenty_stacks_moved_in_are_one_change_or_two_not_twenty()
    {
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(100);
        Assert.Equal([(A.Value, Empty)], _game.Changes);
        for (var i = 1; i <= 20; i++) _game.Fill(A, i);  // Move All: one step
        Run(200);
        Assert.Equal([(A.Value, Empty), (A.Value, Full)], _game.Changes);
        // by hand, one every 20 steps, back and forth over a border
        _game.Changes.Clear();
        for (var i = 0; i < 20; i++)
        {
            _game.Fill(A, i % 2 == 0 ? 14 : 15);
            Run(20);
        }
        Run(200);
        Assert.InRange(_game.Changes.Count, 0, 4);
        Assert.Equal(Full, _game.Of(A));
    }

    [Fact]
    public void Three_hundred_shelves_are_spread_over_steps_and_all_get_there()
    {
        for (uint e = 5000; e < 5300; e++) _game.Here[e] = (Shelf, new uint[16]);
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(1);
        Assert.InRange(_game.Reads, 0, ContainerLooks.LooksAStep);
        Run(30);
        Assert.Equal(301, _game.Changes.Count);
        Assert.Equal(1, _game.Searches);  // one pass a second, whatever there is
    }

    // ---- found and lost ----

    [Fact]
    public void One_placed_later_is_found_by_the_search_or_by_its_first_change()
    {
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(5);
        _game.Here[B.Value] = (Shelf, new uint[8]);
        Run(ContainerLooks.SearchEvery + 5);
        Assert.Equal(Empty, _game.Of(B));
        var c = new EntityId(4102);
        _game.Here[c.Value] = (Shelf, new uint[8]);
        _game.Fill(c, 8);
        Run(2);
        Assert.Equal(Full, _game.Of(c));
    }

    [Fact]
    public void An_id_that_is_another_container_now_is_looked_at_afresh()
    {
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        _game.Fill(A, 20);
        Run(5);
        Assert.Equal(Full, _game.Of(A));
        _game.Shown.Clear();  // the game's own bookkeeping: the new piece starts with its own look
        _game.Here[A.Value] = (Shelf, new uint[20]);  // no change is told of
        Run(300);
        Assert.Equal(Empty, _game.Of(A));
        _game.Here[A.Value] = (Cabinet, new uint[20]);
        _game.Changes.Clear();
        Run(300);
        Assert.Empty(_game.Changes);  // not ours any more: not touched
    }

    [Fact]
    public void A_piece_left_standing_without_its_inventory_loses_the_contents_look()
    {
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(5);
        Assert.Equal(Empty, _game.Of(A));
        _game.WithoutInventory.Add(A.Value);
        Run(100);
        Assert.Equal(GameModelRef.None, _game.Of(A));
    }

    [Fact]
    public void A_failed_revert_is_retried_after_the_last_mod_unloads()
    {
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(5);
        _game.Missing.Add(GameModelRef.None);
        ContainerLooks.Forget("m");
        Run(150);
        Assert.Equal(Empty, _game.Of(A));
        _game.Missing.Clear();
        Run(150);
        Assert.Equal(GameModelRef.None, _game.Of(A));
        Assert.False(_game.Listening);
    }

    [Fact]
    public void Where_changes_can_t_be_read_the_search_looks_again()
    {
        _game.Events = false;
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(5);
        _game.Here[A.Value] = (Shelf, [.. Enumerable.Repeat(Iron, 20)]);
        Run(200);
        Assert.Equal(Full, _game.Of(A));
    }

    [Fact]
    public void Containers_without_looks_are_not_read()
    {
        _game.Here[B.Value] = (Cabinet, new uint[16]);
        ContainerLooks.SetKind("m", Cabinet, "none", null);
        Run(200);
        Assert.Equal((0, 0), (_game.Searches, _game.Reads));  // nobody asked for looks: not even a search
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(200);
        Assert.False(_game.Shown.ContainsKey(B.Value));
    }

    // ---- several mods, the game's own pieces ----

    [Fact]
    public void A_piece_of_the_game_s_takes_looks_the_same_way_and_the_newest_mod_counts()
    {
        _game.Here[B.Value] = (Cabinet, new uint[16]);
        ContainerLooks.SetKind("one", Cabinet, "cabinets", [new(Empty, null, null, null, null)]);
        ContainerLooks.SetKind("two", Cabinet, "cupboards", [new(Full, null, null, null, null)]);
        Run(10);
        Assert.Equal(Full, _game.Of(B));
        ContainerLooks.Forget("two");
        Run(200);
        Assert.Equal(Empty, _game.Of(B));
        ContainerLooks.SetKind("one", Cabinet, "cabinets", null);
        Run(200);
        Assert.Equal(GameModelRef.None, _game.Of(B));
        Assert.False(_game.Listening);  // nobody is left: nothing listens
        var searches = _game.Searches;
        Run(200);
        Assert.Equal(searches, _game.Searches);
    }

    [Fact]
    public void A_mod_that_reloads_does_not_make_its_containers_flicker()
    {
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(5);
        _game.Changes.Clear();
        ContainerLooks.Forget("m");
        Run(10);
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(300);
        Assert.Empty(_game.Changes);
    }

    // ---- what is not there ----

    [Fact]
    public void A_model_that_is_not_there_leaves_the_own_look_and_is_tried_again()
    {
        ContainerLooks.SetKind("m", Shelf, "bookshelf", [new(GameModelRef.None, "m.shelf-full", 0.5, null, null), Three[0]]);
        Run(5);
        _game.Fill(A, 20);
        Run(200);
        Assert.Equal(GameModelRef.None, _game.Of(A));
        Assert.Contains("looks[0]", Assert.Single(_game.Lines));
        _game.Names["m.shelf-full"] = 77;
        Run(ContainerLooks.Again + 100);
        Assert.Equal(GameModelRef.Item(new ItemId(77)), _game.Of(A));
        Assert.Single(_game.Lines);
    }

    [Fact]
    public void Where_models_can_t_be_set_it_says_so_once_and_reads_nothing()
    {
        _game.Off = "visuals.prop_model is off";
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(2000);
        Assert.Contains("visuals.prop_model is off", Assert.Single(_game.Lines));
        Assert.Equal((0, 0), (_game.Searches, _game.Reads));
        _game.Off = null;
        Run(100);
        Assert.Equal(Empty, _game.Of(A));
    }

    [Fact]
    public void An_inventory_the_game_is_still_making_is_waited_for()
    {
        _game.Initialized = false;
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(200);
        Assert.Empty(_game.Changes);
        _game.Initialized = true;
        Run(100);
        Assert.Equal(Empty, _game.Of(A));
    }

    [Fact]
    public void Another_world_starts_from_nothing()
    {
        ContainerLooks.SetKind("m", Shelf, "bookshelf", Three);
        Run(5);
        _game.Running = false;
        Run(5);
        _game.Shown.Clear();
        _game.Here.Clear();
        _game.Here[A.Value] = (Shelf, [.. Enumerable.Repeat(Iron, 8)]);
        _game.Running = true;
        Run(5);
        Assert.Equal(Full, _game.Of(A));
    }
}
