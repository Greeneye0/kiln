// SPDX-License-Identifier: MIT
// Containers that take only some items (1.0), the managed side with no game: what a block lowers to, which setting counts for a
// placed container, what kiln-items is told and when, the record through a restart, a mod's absence and a container that comes
// back under another template, and what a refused player reads.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[CollectionDefinition("container rules", DisableParallelization = true)]
public sealed class ContainerRulesCollection;

[Collection("container rules")]
public sealed partial class ContainerRulesTests : IDisposable
{
    private static readonly Guid Box = Guid.Parse("11111111-0000-4000-8000-000000000001"), Cabinet = Guid.Parse("11111111-0000-4000-8000-000000000002");
    private static readonly EntityId A = new(100), B = new(101), Table = new(102), Player = new(3);
    private const uint Iron = 10, Wood = 11;

    private sealed class Game : IContainerWorld
    {
        public readonly Dictionary<uint, (Guid Template, uint Item, WorldPosition At)> Chests = [];
        public readonly HashSet<string> Mods = ["m", "other"];
        public readonly Dictionary<ItemSelector, uint[]> Items = new() { ["a:iron"] = [Iron], ["a:wood"] = [Wood], [ItemSelector.All] = [Iron, Wood] };
        public readonly List<(EntityId Player, string Text)> Told = [];
        public readonly List<KilnEvent> Posted = [];
        public readonly List<string> Lines = [];
        public TaskCompletionSource? Slow;
        public int Resolved;
        public bool NotReady;
        public object List = new();
        public readonly HashSet<uint> InBases = [], InStocks = [];

        public bool Running { get; set; } = true;
        public bool ModLoaded(string mod) => Mods.Contains(mod);
        public string? NoContainer(EntityId entity) => Chests.ContainsKey(entity.Value) ? null : "it has no inventory";
        public bool Exists(EntityId entity) => Chests.ContainsKey(entity.Value);
        public readonly Dictionary<uint, uint> Lives = [];
        public uint Incarnation(EntityId entity) => Exists(entity) ? Lives.GetValueOrDefault(entity.Value, 1u) : 0;
        public WorldPosition? Position(EntityId entity) => Chests.TryGetValue(entity.Value, out var c) ? c.At : null;
        public Guid? Template(EntityId entity) => Chests.TryGetValue(entity.Value, out var c) ? c.Template : null;
        public bool? InBase(EntityId entity) => InBases.Contains(entity.Value);
        public bool InStock(EntityId entity) => InStocks.Contains(entity.Value);
        public uint PlacedBy(EntityId entity) => Chests.TryGetValue(entity.Value, out var c) ? c.Item : 0;
        public EntityId At(uint item, WorldPosition place) => new(Chests.FirstOrDefault(c => c.Value.Item == item && c.Value.At == place).Key);
        public object? ItemList => List;
        public async Task<ItemSelectorItems> Resolve(ItemSelector selector)
        {
            Resolved++;
            if (Slow is { } slow) await slow.Task;
            return NotReady ? new([], ["preparing"], false)
                : Items.TryGetValue(selector, out var items) ? new(items, [], true) : new([], [$"{selector}: no item here has that"], true);
        }
        public readonly List<(Guid Template, WorldPosition At)> Coming = [];
        public void WillStand(Guid template, WorldPosition at) => Coming.Add((template, at));
        public void Tell(EntityId player, Func<string?, string> text) => Told.Add((player, text("de-de")));
        public void Post(KilnEvent e) => Posted.Add(e);
        public void Log(LogLevel level, string text) => Lines.Add(text);
    }

    private sealed class Native(Game game) : IContainerFilters
    {
        public readonly Dictionary<Guid, uint[]> Kinds = [];
        public readonly Dictionary<uint, uint[]> Placed = [];
        public readonly List<ContainerRefusal> Waiting = [];
        public string? Why;
        public int SetKind(Guid template, uint[] items) { Kinds[template] = items; return 0; }
        public int DropKind(Guid template) => Kinds.Remove(template) ? 0 : 1;
        public int SetPlaced(uint entity, uint[] items) { Placed[entity] = items; return 0; }
        public int DropPlaced(uint entity) => Placed.Remove(entity) ? 0 : 1;
        public bool? Accepts(uint entity, uint item) =>
            !game.Chests.TryGetValue(entity, out var c) ? null
            : Placed.TryGetValue(entity, out var own) ? own.Contains(item) : !Kinds.TryGetValue(c.Template, out var kind) || kind.Contains(item);
        public ContainerRefusal[] TakeRefusals()
        {
            var rows = Waiting.ToArray();
            Waiting.Clear();
            return rows;
        }
        public string? Off() => Why;
    }

    private sealed class Shelf : IContainerStock
    {
        public readonly Dictionary<uint, (bool? Stock, bool? Deposit)> Set = [];
        public string? AddsWhy, RemovesWhy, DepositsWhy;
        public int Calls;
        int IContainerStock.Set(uint entity, bool? stock, bool? deposit)
        {
            Calls++;
            if (stock is { } on && (on ? AddsWhy : RemovesWhy) is not null) return 3;
            if (stock is null && deposit is null) Set.Remove(entity);
            else Set[entity] = (stock, deposit);
            return 0;
        }
        public string? Off(bool adds) => adds ? AddsWhy : RemovesWhy;
        public string? DepositsOff() => DepositsWhy;
        public int ListReads;
        public PlacedStockLists Lists() { ListReads++; return PlacedStockLists.None; }
        public int SetRemote(PlacedStockLists lists) => 0;
    }

    /// <summary>kiln.saves as the seam shows it: records by entity; those of a world being loaded wait.</summary>
    private sealed class Store : ServiceEntityData.IStore
    {
        public readonly Dictionary<uint, string> Records = [];
        public readonly List<ServiceEntityData.Replay> Wait = [];
        public bool Keeps = true;
        public bool Set(EntityId entity, string scope, string key, string? json)
        {
            Assert.Equal((ContainerRules.Scope, ContainerRules.Key), (scope, key));
            if (!Keeps) return false;
            if (json is null) Records.Remove(entity.Value);
            else Records[entity.Value] = json;
            return true;
        }
        public string? Get(EntityId entity, string scope, string key) => Records.GetValueOrDefault(entity.Value);
        public IReadOnlyList<EntityId> Entities(string scope) => scope == ContainerRules.Scope ? [.. Records.Keys.Select(k => new EntityId(k))] : [];
        public IReadOnlyDictionary<string, string> Values(EntityId entity, string scope) => new Dictionary<string, string> { [ContainerRules.Key] = Records[entity.Value] };
        public bool Holds(EntityId entity, string scope, string key) => Records.ContainsKey(entity.Value);
        public IReadOnlyList<ServiceEntityData.Replay> Replays(string scope, string key) => Wait.ToArray();
        public bool Adopt(EntityId entity, string scope, string key, ServiceEntityData.Replay waiting) =>
            Wait.Contains(waiting) && Set(entity, scope, key, waiting.Json) && Wait.Remove(waiting);
    }

    private readonly Game _game = new();
    private readonly Native _native;
    private readonly Shelf _stock = new();
    private readonly Store _store = new();
    private readonly Workshop _upgrades = new();
    private readonly ServiceEntityData.IStore? _before = ServiceEntityData.Store;
    private ulong _step;

    public ContainerRulesTests()
    {
        _native = new(_game);
        ServiceEntityData.Store = _store;
        ContainerRules.ResetForTests(_game, _native, _stock, _upgrades);
        Compiler.TemplateSays = _ => default;
        _game.Chests[A.Value] = (Box, 77, new(1, 2, 3));
        _game.Chests[B.Value] = (Box, 77, new(5, 2, 3));
    }

    public void Dispose()
    {
        ContainerRules.ResetForTests();
        Compiler.TemplateSays = Compiler.ReadTemplate;
        ServiceEntityData.Store = _before;
    }

    // two steps: a selector is asked for in the first and its answer taken in the next
    private void Run(int steps = 130)
    {
        for (var i = 0; i < steps; i++) ContainerRules.OnTick(++_step);
    }

    /// <summary>The server stops and starts: kiln.saves keeps the records and finds the containers again.</summary>
    private void Restart()
    {
        _native.Kinds.Clear();
        _native.Placed.Clear();
        _stock.Set.Clear();
        ContainerRules.ResetForTests(_game, _native, _stock, _upgrades);
        ContainerRules.Boot();
    }

    private static ContainerChange Set(EntityId chest, ItemSelector? accepts, string mod = "m") => ContainerRules.SetAccepts(chest, accepts, mod, keep: true);

    [Fact]
    public void No_native_placed_list_reads_until_stock_is_set()
    {
        try
        {
            BaseStockNet.ListsHook = () => (0, [], []);
            BaseStockNet.PeersHook = () => [];
            BaseStockNet.Pump(1);
            Set(A, "a:iron");
            Run();
            BaseStockNet.Pump(40);
            Assert.Equal(0, _stock.ListReads);
            ContainerRules.SetStock(A, true, "m", keep: true);
            Run();
            BaseStockNet.Pump(80);
            Assert.Equal(1, _stock.ListReads);
        }
        finally { BaseStockNet.ResetForTests(); }
    }

    [Fact]
    public void Even_an_identical_container_under_a_reused_id_starts_plain()
    {
        Set(A, "a:iron");
        ContainerRules.SetStock(A, true, "m", keep: true);
        ContainerRules.SetDeposit(A, false, "m", keep: false);
        Run();
        _game.Lives[A.Value] = 2;
        Assert.Null(ContainerRules.Of(A)!.Accepts);
        ContainerRules.SetDeposit(A, true, "m", keep: true);
        Run();
        Assert.False(_native.Placed.ContainsKey(A.Value));
        Assert.Equal(((bool?)null, (bool?)true), _stock.Set[A.Value]);
        Assert.DoesNotContain("stock", _store.Records[A.Value]);
    }

    // ---- the block ----

    [Fact]
    public void A_block_says_what_it_takes_in_json_and_in_code()
    {
        var fromJson = System.Text.Json.JsonSerializer.Deserialize<ContainerBlock>("""{ "name": "Pantry", "accepts": [{ "where": { "category": "food" } }, "my-mod:jam"] }""", BlockJson.SharedOptions)!;
        Assert.Equal(ItemSelector.Where("category", "food").Or("my-mod:jam"), fromJson.Accepts);
        var mod = new ModBlocks("m", 1);
        var lowered = Compiler.Lower(mod, "pantry", fromJson);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(fromJson.Accepts!.ToJson()), lowered.Low.Json["furniture"]!["accepts"]));
        Assert.False(Compiler.Lower(mod, "plain", new ContainerBlock { Name = "Plain" }).Low.Json["furniture"]!.AsObject().ContainsKey("accepts"));
    }

    // ---- which setting counts ----

    [Fact]
    public void A_retired_caller_neither_reads_nor_changes_the_next_loads_container()
    {
        var old = HostAccess.CreateContext(new ModInfo("m", "M", "1", Path.GetTempPath()), 9423, ".");
        Assert.True(Set(A, "a:iron").Kept);
        Run();
        Kiln.TestKit.LateCalls.LateCall(old, () =>
        {
            Assert.False(Containers.FiltersAvailable);
            Assert.Null(Containers.Of(A));
            Assert.False(Containers.Accepts(A, new(Iron)));
            Assert.False(Containers.SetAccepts(A, null).Done);
            Assert.False(Containers.SetCraftingStock(A, true).Done);
            Assert.False(Containers.SetAreaDeposit(A, true).Done);
        }, () => (_store.Records[A.Value], _stock.Calls), refused: static _ => false);
    }

    [Fact]
    public void A_reload_does_not_revive_a_removed_block_setting()
    {
        ContainerRules.SetStock(A, true, "m", keep: false);
        ContainerRules.SetAccepts(A, "a:iron", "m", keep: false);
        ContainerRules.SetDeposit(A, true, "m", keep: true);
        Run();
        ContainerRules.Forget("m");
        Run(1);  // the mod is back, but it did not define stock or a filter this time
        Assert.Null(ContainerRules.Of(A)!.CraftingStock);
        Assert.Null(ContainerRules.Of(A)!.Accepts);
        Assert.True(ContainerRules.Of(A)!.AreaDeposit);
        Assert.Empty(_native.Placed);
        Assert.Equal(((bool?)null, true), _stock.Set[A.Value]);
    }

    [Fact]
    public void A_block_s_filter_is_for_every_container_of_its_template_and_goes_with_its_mod()
    {
        ContainerRules.SetKind("m", Box, "crate", "a:iron");
        Run();
        Assert.Equal([Iron], _native.Kinds[Box]);
        Assert.Empty(_native.Placed);
        Assert.Equal(new ContainerSettings(A, "a:iron", false, null, null, null, null), ContainerRules.Of(A));
        Assert.True(ContainerRules.Accepts(A, new(Iron)));
        Assert.False(ContainerRules.Accepts(A, new(Wood)));
        ContainerRules.Forget("m");
        Run();
        Assert.Empty(_native.Kinds);
        Assert.True(ContainerRules.Accepts(A, new(Wood)));
        Assert.Null(ContainerRules.Of(A)!.Accepts);
    }

    [Fact]
    public void A_redefined_block_without_a_filter_takes_it_off()
    {
        ContainerRules.SetKind("m", Box, "crate", "a:iron");
        Run();
        ContainerRules.SetKind("m", Box, "crate", null);
        Run();
        Assert.Empty(_native.Kinds);
    }

    [Fact]
    public void One_placed_container_has_its_own_and_its_neighbour_does_not()
    {
        ContainerRules.SetKind("m", Box, "crate", "a:iron");
        var set = Set(A, "a:wood");
        Assert.True(set.Done && set.Kept, set.Message);
        Run();
        Assert.Equal([Wood], _native.Placed[A.Value]);
        Assert.False(_native.Placed.ContainsKey(B.Value));
        Assert.Equal(new ContainerSettings(A, "a:wood", true, null, null, null, null), ContainerRules.Of(A));
        Assert.Equal(new ContainerSettings(B, "a:iron", false, null, null, null, null), ContainerRules.Of(B));
        Assert.True(Set(A, ItemSelector.All).Done);  // everything, though its block takes less
        Run();
        Assert.True(ContainerRules.Accepts(A, new(Iron)) && ContainerRules.Accepts(A, new(Wood)));
        Assert.True(Set(A, null).Done);              // its block's again
        Run();
        Assert.Empty(_native.Placed);
        Assert.Empty(_store.Records);
        Assert.False(ContainerRules.Accepts(A, new(Wood)));
    }

    [Fact]
    public void The_newest_mod_s_setting_counts_and_the_other_s_is_there_when_that_mod_leaves()
    {
        Set(A, "a:iron");
        Set(A, "a:wood", "other");
        Run();
        Assert.Equal([Wood], _native.Placed[A.Value]);
        _game.Mods.Remove("other");
        Run();
        Assert.Equal([Iron], _native.Placed[A.Value]);
        _game.Mods.Clear();
        Run();
        Assert.Empty(_native.Placed);
        Assert.Null(ContainerRules.Of(A)!.Accepts);  // an ordinary container
        _game.Mods.Add("other");
        Run();
        Assert.Equal([Wood], _native.Placed[A.Value]);
    }

    [Fact]
    public void What_a_block_gives_one_entity_is_not_kept_and_a_mod_s_own_call_counts_before_it()
    {
        _game.Chests[Table.Value] = (Cabinet, 88, new(9, 9, 9));
        Assert.False(ContainerRules.SetAccepts(Table, "a:iron", "m", keep: false).Kept);
        Run();
        Assert.Equal([Iron], _native.Placed[Table.Value]);
        Assert.Equal(new ContainerSettings(Table, "a:iron", false, null, null, null, null), ContainerRules.Of(Table));
        Assert.Empty(_store.Records);
        Set(Table, "a:wood", "other");
        ContainerRules.SetAccepts(Table, "a:iron", "m", keep: false);  // said again at a start, later than the mod's call
        Run();
        Assert.Equal([Wood], _native.Placed[Table.Value]);
    }

    [Fact]
    public void What_is_no_container_or_cannot_filter_is_told_why()
    {
        var no = Set(new EntityId(999), "a:iron");
        Assert.False(no.Done);
        Assert.Contains("no inventory", no.Message);
        Assert.Null(ContainerRules.Of(new EntityId(999)));
        _native.Why = "not on this game build";
        no = Set(A, "a:iron");
        Assert.False(no.Done);
        Assert.Contains("not on this game build", no.Message);
        ContainerRules.SetKind("m", Box, "crate", "a:iron");
        Run();
        Assert.Single(_game.Lines);  // once, not every second
        _game.Running = false;
        Assert.False(Set(A, "a:iron").Done);
        Assert.True(ContainerRules.Accepts(A, new(Wood)));
    }

    // ---- the items ----

    [Fact]
    public void Until_the_items_are_known_it_takes_everything_and_a_new_item_list_is_looked_through_again()
    {
        _game.Slow = new();
        Set(A, "a:iron");
        Run();
        Assert.Empty(_native.Placed);
        Assert.True(ContainerRules.Accepts(A, new(Wood)));
        Assert.Equal(1, _game.Resolved);
        _game.Slow.SetResult();
        _game.Slow = null;
        Assert.True(SpinWait.SpinUntil(() => { Run(1); return _native.Placed.ContainsKey(A.Value); }, 5000));
        _game.Items["a:iron"] = [Iron, 12];
        _game.List = new();
        Run();
        Assert.Equal([Iron, 12], _native.Placed[A.Value]);
        Assert.Equal(2, _game.Resolved);
    }

    [Fact]
    public void A_registry_that_is_not_ready_is_asked_again_and_a_typo_is_said_once()
    {
        _game.NotReady = true;
        Set(A, "a:iron");
        Run(100);
        Assert.Empty(_native.Placed);
        Assert.Contains("preparing", Assert.Single(_game.Lines));
        _game.NotReady = false;
        Run(700);
        Assert.Equal([Iron], _native.Placed[A.Value]);
        Set(B, "a:irn");
        Run();
        Assert.Contains("a:irn", _game.Lines[^1]);
        Assert.Equal(2, _game.Lines.Count);
        Assert.Empty(_native.Placed[B.Value]);
    }

    // ---- the record ----

    [Fact]
    public void It_is_there_again_after_a_restart_and_rests_without_its_mod()
    {
        Set(A, ItemSelector.Of("a:iron"));
        Restart();
        Run();
        Assert.Equal([Iron], _native.Placed[A.Value]);
        Assert.True(ContainerRules.Of(A)!.OwnAccepts);
        _game.Mods.Remove("m");
        Restart();
        Run();
        Assert.Empty(_native.Placed);
        Assert.True(ContainerRules.Accepts(A, new(Wood)));
        Assert.NotEmpty(_store.Records);  // kept for the mod's return
        _game.Mods.Add("m");
        Restart();
        Run();
        Assert.Equal([Iron], _native.Placed[A.Value]);
        Set(A, "a:wood");  // newer than what was read
        Run();
        Assert.Equal([Wood], _native.Placed[A.Value]);
    }

    [Fact]
    public void A_piece_that_came_back_under_another_template_is_found_by_its_place_and_item()
    {
        _game.Chests[Table.Value] = (Cabinet, 88, new(9, 9, 9));
        Set(Table, "a:iron");
        var json = _store.Records[Table.Value];
        _store.Records.Clear();
        _store.Wait.Add(new(EntityId.None, Cabinet, new(9, 9, 9), json, "not found yet"));
        _store.Wait.Add(new(EntityId.None, Cabinet, new(1, 2, 3), json, "another item stands there"));
        _store.Wait.Add(new(EntityId.None, Cabinet, new(9, 9, 9), json, "two look alike", Refused: true));
        _game.Chests[Table.Value] = (Box, 88, new(9, 9, 9));
        Restart();
        Run();
        Assert.Equal([Iron], _native.Placed[Table.Value]);
        Assert.Equal([Table.Value], _store.Records.Keys);
        Assert.Equal(2, _store.Wait.Count);
        Set(Table, null);
        Run();
        Assert.Empty(_store.Records);
        Assert.Empty(_native.Placed);
    }

    [Fact]
    public void The_same_template_at_the_same_place_but_another_placing_item_does_not_inherit_the_rules()
    {
        Set(A, "a:iron");
        _game.Chests[A.Value] = (Box, 88, new(1, 2, 3));
        Restart();
        Run();
        Assert.Empty(_native.Placed);
        Assert.Null(ContainerRules.Of(A)!.Accepts);
    }

    [Fact]
    public void It_goes_with_the_container_and_with_the_world()
    {
        Set(A, "a:iron");
        Set(B, "a:iron");
        Run();
        _game.Chests.Remove(A.Value);
        Run();
        Assert.Equal([B.Value], _native.Placed.Keys);
        _game.Running = false;
        Run(1);
        _native.Placed.Clear();  // kiln-items drops them with the world
        _game.Running = true;
        Run();
        Assert.Empty(_native.Placed);
    }

    [Fact]
    public void A_world_that_keeps_no_data_and_a_record_that_does_not_read()
    {
        _store.Keeps = false;
        var set = Set(A, "a:iron");
        Assert.True(set.Done);
        Assert.False(set.Kept);
        Assert.Contains("until the world closes", set.Message);
        ContainerRules.Load(B, "{ \"m\": { \"accepts\": 5 } }");
        Assert.Contains("cannot be read", Assert.Single(_game.Lines));
        Run();
        Assert.False(_native.Placed.ContainsKey(B.Value));
    }

    // ---- crafting stock ----

    [Fact]
    public void One_container_is_crafting_stock_and_its_neighbour_is_not()
    {
        _game.InBases.Add(A.Value);
        var set = ContainerRules.SetStock(A, true, "m", keep: true);
        Assert.Equal((true, true, "set"), (set.Done, set.Kept, set.Message));
        Run();
        Assert.Equal((true, (bool?)null), _stock.Set[A.Value]);
        Assert.False(_stock.Set.ContainsKey(B.Value));
        Assert.Equal(new ContainerSettings(A, null, false, true, null, null, null), ContainerRules.Of(A));
        Assert.Equal(new ContainerSettings(B, null, false, null, null, null, null), ContainerRules.Of(B));
        var calls = _stock.Calls;
        Run();
        Assert.Equal(calls, _stock.Calls);  // told once, not every second
        Assert.True(ContainerRules.SetStock(A, null, "m", keep: true).Done);
        Run();
        Assert.Empty(_stock.Set);
        Assert.Empty(_store.Records);
    }

    [Fact]
    public void Crafting_stock_and_area_deposits_come_back_after_a_restart_and_rest_without_their_mod()
    {
        _game.InBases.Add(A.Value);
        ContainerRules.SetStock(A, true, "m", keep: true);
        ContainerRules.SetDeposit(A, true, "m", keep: true);
        Set(A, "a:iron");
        Restart();
        Run();
        Assert.Equal((true, true), _stock.Set[A.Value]);
        Assert.Equal([Iron], _native.Placed[A.Value]);
        Assert.True(ContainerRules.Deposit(A));
        _game.Mods.Remove("m");
        Restart();
        Run();
        Assert.Empty(_stock.Set);  // a plain container
        Assert.Null(ContainerRules.Deposit(A));
        Assert.Equal(new ContainerSettings(A, null, false, null, null, null, null), ContainerRules.Of(A));
        _game.Mods.Add("m");
        Run();
        Assert.Equal((true, true), _stock.Set[A.Value]);
        _game.Chests.Remove(A.Value);  // picked up
        Run();
        Assert.Empty(_stock.Set);
    }

    [Fact]
    public void Each_setting_has_its_own_newest_mod()
    {
        ContainerRules.SetStock(A, true, "m", keep: true);
        ContainerRules.SetStock(A, false, "other", keep: true);
        Set(A, "a:iron", "other");
        Set(A, "a:wood");  // newer than other's filter, older than nothing else
        Run();
        Assert.Equal((false, (bool?)null), _stock.Set[A.Value]);
        Assert.Equal([Wood], _native.Placed[A.Value]);
        Restart();
        Run();
        Assert.Equal((false, (bool?)null), _stock.Set[A.Value]);
        Assert.Equal([Wood], _native.Placed[A.Value]);
    }

    [Fact]
    public void The_answer_says_when_nothing_happens()
    {
        Assert.Contains("stands in no base", ContainerRules.SetStock(A, true, "m", keep: true).Message);
        _game.InBases.Add(B.Value);
        Assert.Contains("no crafting stock", ContainerRules.SetDeposit(B, true, "m", keep: true).Message);
        _game.InStocks.Add(B.Value);  // a Magic chest
        Assert.Equal("set", ContainerRules.SetDeposit(B, true, "m", keep: true).Message);
        Assert.False(ContainerRules.SetStock(new EntityId(999), true, "m", keep: true).Done);
        _stock.AddsWhy = "another module patched it";
        var no = ContainerRules.SetStock(B, true, "m", keep: true);
        Assert.False(no.Done);
        Assert.Contains("another module", no.Message);
        Assert.True(ContainerRules.SetStock(B, false, "m", keep: true).Done);  // taking out still works
        _stock.DepositsWhy = "not on this game build";
        Assert.False(ContainerRules.SetDeposit(B, true, "m", keep: true).Done);
        Run();
        Assert.Contains("another module patched it", Assert.Single(_game.Lines));  // A's own, said once
    }

    // ---- the player ----

    [Fact]
    public void A_refused_player_is_told_once_for_a_try_in_their_language()
    {
        ContainerRules.SetKind("m", Box, "crate", "a:iron");
        Run();
        _native.Waiting.Add(new() { Container = A.Value, Player = Player.Value, Item = 722268629, Kinds = 1, Step = 9 });
        _native.Waiting.Add(new() { Container = A.Value, Player = Player.Value, Item = 722268629, Kinds = 3, Step = 10 });
        _native.Waiting.Add(new() { Container = A.Value, Player = 0, Item = Wood, Kinds = 1, Step = 11 });
        Run(1);
        Assert.Equal(2, _game.Told.Count);  // a try without a player is only an event
        Assert.Equal(Player, _game.Told[0].Player);
        Assert.StartsWith("In diesen Behälter passt ", _game.Told[0].Text);
        Assert.Contains("und 2 weitere", _game.Told[1].Text);
        var last = _game.Posted.OfType<ContainerRefusedEvent>().ToArray();
        Assert.Equal(3, last.Length);
        Assert.Equal((A, Player, new ItemId(722268629), 3), (last[1].Container, last[1].Player, last[1].Item, last[1].Kinds));
        Assert.True(last[2].Player.IsNone && last[2].Involves(A) && !last[2].Involves(B));
    }

    [Fact]
    public void Every_language_has_the_words_and_their_places()
    {
        foreach (var language in ContainerTexts.One.Languages)
        {
            Assert.Contains("{0}", ContainerTexts.One.For(language));
            Assert.Contains("{0}", ContainerTexts.More.For(language));
            Assert.Contains("{1}", ContainerTexts.More.For(language));
        }
        Assert.Equal(ContainerTexts.One.Languages.Order(), ContainerTexts.More.Languages.Order());
        Assert.Equal(15, ContainerTexts.One.Languages.Count);
    }
}
