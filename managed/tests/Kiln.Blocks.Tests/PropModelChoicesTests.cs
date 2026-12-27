// SPDX-License-Identifier: MIT
// PropModels.Set (since 1.0.0) with no game: whose choice shows, what is kept beside the save, and how a piece gets it back:
// on Kiln.Saves' real entity table over its tests' stand-in for kiln.spawn (TestWorld).
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("loot chests")]  // the same shared state: ServiceEntityData.Store, TestWorld
public sealed class PropModelChoicesTests : IDisposable
{
    private static readonly Guid Shelf = new("11111111-aaaa-4444-8888-000000000001");
    private static readonly Guid Box = new("11111111-aaaa-4444-8888-000000000002");
    private static readonly GameModelRef Full = GameModelRef.Model(new Guid("bbbbbbbb-0000-0000-0000-000000000001"));
    private static readonly GameModelRef Dusty = GameModelRef.Model(new Guid("bbbbbbbb-0000-0000-0000-000000000002"));
    private static readonly GameModelRef Look = GameModelRef.Model(new Guid("bbbbbbbb-0000-0000-0000-000000000003"));

    private sealed class Game : ICreatureModelHost
    {
        public bool Available { get; set; } = true;
        public bool IsServer { get; set; } = true;
        public bool IsClient => false;
        public uint ClientWorldSession => 0;
        public uint ServerWorldSession => 1;
        public int MaxMessageBytes => CreatureModelWire.MaxMessageBytes;
        public long NowMs => 0;
        public readonly HashSet<GameModelRef> Unknown = [];
        public void Broadcast(ushort message, byte[] body) { }
        public void Send(object peer, ushort message, byte[] body) { }
        public int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags) => 0;
        public int NativeState(uint entity, out CreatureModelDrawn state)
        {
            state = new CreatureModelDrawn(CreatureModelState.Own, 0, 0, Shelf, Shelf);
            return 0;
        }
        public Guid? ModelOf(GameModelRef model) => Unknown.Contains(model) ? null : new Guid("cccccccc-0000-0000-0000-000000000000");
        public Guid? Template(EntityId entity) => TestWorld.World.TryGetValue(entity.Value, out var e) ? e.Template : null;
        public bool InClientWorld(EntityId entity) => false;
        public string? NativeWhy(uint entity) => null;
        public void Raise(CreatureModelChangedEvent ev) { }
        public void Log(LogLevel level, string text) { }
    }

    private sealed class Quiet : IKilnBackend
    {
        public readonly List<string> Lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) => Lines.Add(text);
        public nint Service(string name, uint version) => 0;
    }

    private readonly ServiceEntityData.IStore? _previous = ServiceEntityData.Store;
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly Quiet _log = new();
    private readonly Game _game = new();
    private readonly Dictionary<string, ModContext> _mods = new();
    private readonly Dictionary<uint, uint> _items = new();
    private EntityTable _table = new();

    public PropModelChoicesTests()
    {
        TestWorld.Reset();
        TestWorld.Templates[Shelf] = new(3, 9, "Prop_Shelf");
        TestWorld.Templates[Box] = new(3, 9, "Prop_Storage_Box");
        Backend.Current = _log;
        Start();
    }

    public void Dispose()
    {
        PropModelLayers.Reset();
        PropModelSync.Sync.Reset();
        ServiceEntityData.Store = _previous;
        Backend.Current = _backend;
        TestWorld.Reset();
        TestWorld.Available = false;
    }

    /// <summary>A server's start: nothing is known but what was saved.</summary>
    private void Start(JsonObject? saved = null)
    {
        _table = new EntityTable();
        ServiceEntityData.Store = new ServiceEntities(_table);
        PropModelSync.Sync.Reset(_game);
        PropModelLayers.Reset();
        PropModelLayers.LiveMod = id => _mods.GetValueOrDefault(id);
        PropModelLayers.ItemOf = e => _items.GetValueOrDefault(e.Value);
        PropModelLayers.Placed = () => TestWorld.World.Values.Where(e => _items.ContainsKey(e.Entity.Value))
            .Select(e => (e.Entity, e.Position)).ToList();
        if (saved is null) return;
        _table.Absorb(PropModelLayers.Scope, saved);
        _table.StartMatching();
    }

    private ModContext Mod(string id) =>
        _mods[id] = new ModContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = 77 };

    private void Unload(string id)
    {
        _mods.Remove(id, out var mod);
        mod!.Retire();
    }

    private EntityId Place(uint id, double x = 10, uint item = 5000, Guid? template = null)
    {
        var e = new EntityId(id);
        TestWorld.World[id] = new SpawnLink.Ent(e, template ?? Shelf, null, new WorldPosition(x, 31, 4), 0);
        _items[id] = item;
        return e;
    }

    private void Loaded()
    {
        _table.Tick();
        _table.HandOverServiceValues();
    }

    private JsonObject Saved() =>
        JsonNode.Parse(_table.Stage(new Dictionary<string, JsonSerializerOptions>()).Single(b => b.mod == PropModelLayers.Scope).data)!.AsObject();

    private static GameModelRef Shown(EntityId piece) =>
        PropModelSync.Sync.Held.TryGetValue(piece.Value, out var row) ? GameModelRef.Model(row.Model) : GameModelRef.None;

    [Fact]
    public void The_newest_choice_shows_and_taking_it_back_shows_the_one_below()
    {
        var piece = Place(3100);
        var (a, b) = (Mod("a"), Mod("b"));
        PropModelLayers.Set(a, piece, Full);
        PropModelLayers.Set(b, piece, Dusty);
        Assert.Equal(Dusty, Shown(piece));
        PropModelLayers.Set(a, piece, Full);  // again: newest now
        Assert.Equal(Full, Shown(piece));
        PropModelLayers.Set(a, piece, GameModelRef.None);
        Assert.Equal(Dusty, Shown(piece));
        PropModelLayers.Set(b, piece, GameModelRef.None);
        Assert.Equal(GameModelRef.None, Shown(piece));
        Assert.Equal(0, PropModelLayers.Counts.Pieces);
        Assert.DoesNotContain(_table.Stage(new Dictionary<string, JsonSerializerOptions>()), x => x.mod == PropModelLayers.Scope && System.Text.Encoding.UTF8.GetString(x.data).Contains("prop-model"));
    }

    [Fact]
    public void Its_contents_look_is_under_every_mods_choice_and_isn_t_kept()
    {
        var piece = Place(3100);
        var a = Mod("a");
        Assert.True(PropModelLayers.SetLook(piece, Look));
        Assert.Equal(Look, Shown(piece));
        PropModelLayers.Set(a, piece, Full);
        Assert.Equal(Full, Shown(piece));
        Assert.DoesNotContain(Look.Key, Saved().ToJsonString());
        PropModelLayers.Set(a, piece, GameModelRef.None);
        Assert.Equal(Look, Shown(piece));
        Assert.True(PropModelLayers.SetLook(piece, GameModelRef.None));
        Assert.Equal(GameModelRef.None, Shown(piece));
    }

    [Fact]
    public void A_mod_gone_between_lookup_and_publish_cannot_leave_a_choice_for_its_next_load()
    {
        var a = Mod("a");
        var piece = Place(3100);
        Unload("a");
        PropModelLayers.Set(a, piece, Full);
        Assert.Equal(0, PropModelLayers.Counts.Pieces);
        Assert.Null(ServiceEntityData.Store!.Get(piece, PropModelLayers.Scope, PropModelLayers.Key));
    }

    [Fact]
    public void Repeating_one_choice_on_reload_wakes_the_mods_other_pieces_too()
    {
        var a = Mod("a");
        var first = Place(3100);
        var second = Place(3101, x: 20);
        PropModelLayers.Set(a, first, Full);
        PropModelLayers.Set(a, second, Dusty);
        Unload("a");
        PropModelLayers.Set(Mod("a"), first, Full);
        Assert.Equal(Full, Shown(first));
        Assert.Equal(Dusty, Shown(second));
    }

    [Fact]
    public void Reload_does_not_wake_a_choice_on_an_id_reused_while_asleep()
    {
        var piece = Place(3100);
        PropModelLayers.Set(Mod("a"), piece, Full);
        Unload("a");
        Place(3100, template: Box);
        Mod("a");
        for (int i = 0; i < 25; i++) PropModelLayers.Tick();
        Assert.Equal(GameModelRef.None, Shown(piece));
    }

    [Fact]
    public void A_choice_comes_back_after_a_restart_and_only_with_its_mod()
    {
        var piece = Place(3100);
        PropModelLayers.Set(Mod("a"), piece, Full);
        PropModelLayers.Set(Mod("b"), piece, Dusty);
        var saved = Saved();

        // the restart without b: another id, the same place
        _mods.Remove("b");
        TestWorld.World.Clear();
        Start(saved);
        var again = Place(2207);
        PropModelLayers.Set(_mods["a"], Place(3300, x: 50), Full);  // a's first call registers; at a real start the scan does
        Loaded();
        Assert.Equal(Full, Shown(again));
        Assert.Equal(1, PropModelLayers.Counts.Asleep);

        Mod("b");  // installed again while the server runs
        for (var i = 0; i < 25; i++) PropModelLayers.Tick();
        Assert.Equal(Dusty, Shown(again));
        Unload("b");
        Assert.Equal(Full, Shown(again));
        Assert.Contains("\"b\"", Saved().ToJsonString().Replace("\\u0022", "\""));  // still recorded
    }

    [Fact]
    public void Stacked_shelves_keep_their_own_looks()
    {
        var a = Mod("a");
        for (var i = 0u; i < 10; i++) PropModelLayers.Set(a, Place(3100 + i, x: 10 + i * 0.3), i % 2 == 0 ? Full : Dusty);
        var saved = Saved();
        TestWorld.World.Clear();
        Start(saved);
        PropModelLayers.Set(a, Place(3900, x: 500), Full);
        for (var i = 10u; i-- > 0;) Place(3200 + i, x: 10 + i * 0.3);
        Loaded();
        for (var i = 0u; i < 10; i++) Assert.Equal(i % 2 == 0 ? Full : Dusty, Shown(new EntityId(3200 + i)));
    }

    [Fact]
    public void A_missing_piece_does_not_dress_its_neighbour_or_a_fresh_replacement()
    {
        var mod = Mod("a");
        PropModelLayers.Set(mod, Place(3100), Full);
        PropModelLayers.Set(mod, Place(3101, x: 20), Dusty);
        var saved = Saved();
        TestWorld.World.Clear();
        Start(saved);
        PropModelLayers.Set(mod, Place(3900, x: 500), Full);
        var neighbour = Place(3200, x: 10.3);
        var fresh = Place(3201, x: 20);
        TestWorld.World[fresh.Value] = TestWorld.World[fresh.Value] with { Generation = 42 };
        Loaded();
        PropModelLayers.Adopt();
        Assert.Equal(GameModelRef.None, Shown(neighbour));
        Assert.Equal(GameModelRef.None, Shown(fresh));
    }

    [Fact]
    public void Two_identical_boxes_and_a_new_box_cannot_take_a_waiting_choice()
    {
        var mod = Mod("a");
        PropModelLayers.Set(mod, Place(3100), Full);
        PropModelLayers.Set(mod, Place(3101, x: 20), Dusty);
        var saved = Saved();
        TestWorld.World.Clear();
        Start(saved);
        PropModelLayers.Set(mod, Place(3900, x: 500), Full);
        var one = Place(3200, template: Box);
        var two = Place(3201, template: Box);
        var fresh = Place(3202, x: 20, template: Box);
        TestWorld.World[fresh.Value] = TestWorld.World[fresh.Value] with { Generation = 42 };
        Loaded();
        PropModelLayers.Adopt();
        Assert.Equal(GameModelRef.None, Shown(one));
        Assert.Equal(GameModelRef.None, Shown(two));
        Assert.Equal(GameModelRef.None, Shown(fresh));
    }

    [Fact]
    public void A_choice_before_the_first_match_keeps_the_older_mods_choice_under_it()
    {
        PropModelLayers.Set(Mod("a"), Place(3100), Full);
        var saved = Saved();
        TestWorld.World.Clear();
        Start(saved);
        var piece = Place(3200);
        var mod = Mod("b");
        PropModelLayers.Set(mod, piece, Dusty);
        Loaded();
        PropModelLayers.Set(mod, piece, GameModelRef.None);
        Assert.Equal(Full, Shown(piece));
    }

    [Fact]
    public void Unreadable_or_newer_choices_are_left_intact_even_when_a_mod_sets_a_model()
    {
        var mod = Mod("a");
        var store = ServiceEntityData.Store!;
        var choice = JsonSerializer.Serialize(new PropModelLayers.Choice("a", Full.Key));
        var json = "{\"version\":2,\"item\":5000,\"models\":[" + choice + "]}";
        var piece = Place(3100);
        Assert.True(store.Set(piece, PropModelLayers.Scope, PropModelLayers.Key, json));
        PropModelLayers.Set(mod, Place(3101, x: 50), Full);
        Assert.Equal(GameModelRef.None, Shown(piece));
        PropModelLayers.Set(mod, piece, Dusty);
        Assert.Equal(Dusty, Shown(piece));
        PropModelLayers.Set(mod, piece, GameModelRef.None);
        Assert.Equal(json, store.Get(piece, PropModelLayers.Scope, PropModelLayers.Key));
        Assert.Null(PropModelLayers.Parse("{\"item\":5000,\"models\":[" + choice + "," + choice + "]}"));
        Assert.Null(PropModelLayers.Parse("{\"item\":5000,\"models\":[{\"mod\":\"a\",\"model\":\"??\"}]}"));
    }

    [Fact]
    public void A_saved_item_must_be_confirmed_before_its_choice_can_show()
    {
        var mod = Mod("a");
        PropModelLayers.Set(mod, Place(3100), Full);
        var saved = Saved();
        TestWorld.World.Clear();
        Start(saved);
        PropModelLayers.Set(mod, Place(3900, x: 500), Full);
        var piece = Place(3200, item: 0);
        Loaded();
        Assert.Equal(GameModelRef.None, Shown(piece));
        Assert.NotNull(ServiceEntityData.Store!.Get(piece, PropModelLayers.Scope, PropModelLayers.Key));
        _items[piece.Value] = 5000;
        for (var i = 0; i < 100; i++) PropModelLayers.Tick();
        Assert.Equal(Full, Shown(piece));
    }

    [Fact]
    public void Another_piece_on_the_place_doesn_t_take_the_look()
    {
        PropModelLayers.Set(Mod("a"), Place(3100, item: 5000), Full);
        var saved = Saved();
        TestWorld.World.Clear();
        Start(saved);
        PropModelLayers.Set(_mods["a"], Place(3900, x: 500), Full);
        var other = Place(3200, item: 5001);  // the same template, placed with another item
        Loaded();
        Assert.Equal(GameModelRef.None, Shown(other));
        Assert.Null(ServiceEntityData.Store!.Get(other, PropModelLayers.Scope, PropModelLayers.Key));
    }

    [Fact]
    public void A_piece_that_came_back_as_one_of_the_games_boxes_is_found_by_place_and_item()
    {
        PropModelLayers.Set(Mod("a"), Place(3100, item: 5000), Full);
        var saved = Saved();
        TestWorld.World.Clear();
        Start(saved);
        PropModelLayers.Set(_mods["a"], Place(3900, x: 500), Full);
        var far = Place(3201, x: 10.4, item: 5000, template: Box);
        var other = Place(3202, item: 5001, template: Box);
        var same = Place(3203, item: 5000, template: Box);
        Loaded();
        Assert.Equal(GameModelRef.None, Shown(same));  // not by its template
        for (var i = 0; i < 100; i++) PropModelLayers.Tick();
        Assert.Equal(Full, Shown(same));
        Assert.Equal(GameModelRef.None, Shown(other));
        Assert.Equal(GameModelRef.None, Shown(far));
        Assert.False(PropModelLayers.Adopt());  // nothing waits any more
        Assert.NotNull(ServiceEntityData.Store!.Get(same, PropModelLayers.Scope, PropModelLayers.Key));
    }

    [Fact]
    public void What_can_t_be_chosen_says_why()
    {
        var piece = Place(3100);
        var a = Mod("a");
        Assert.Throws<KeyNotFoundException>(() => PropModelLayers.Set(a, new EntityId(5), Full));
        var gone = GameModelRef.Prop("No_Such_Prop");
        _game.Unknown.Add(gone);
        Assert.Contains("names no model", Assert.Throws<ArgumentException>(() => PropModelLayers.Set(a, piece, gone)).Message);
        var wolf = new Guid("22222222-aaaa-4444-8888-000000000001");
        TestWorld.Templates[wolf] = new(1, 9, "Enemy_Wolf");
        Assert.Contains("CreatureRef.Model", Assert.Throws<ArgumentException>(() => PropModelLayers.Set(a, Place(3101, template: wolf), Full)).Message);
        _game.IsServer = false;
        Assert.Throws<InvalidOperationException>(() => PropModelLayers.Set(a, piece, Full));
        _game.IsServer = true;
        _game.Available = false;
        Assert.Throws<KilnUnavailableException>(() => PropModelLayers.Set(a, piece, Full));
    }

    [Fact]
    public void Kept_data_that_doesn_t_read_leaves_the_piece_as_it_is()
    {
        foreach (var bad in new[] { "null", "3", "{}", "{\"item\":1}", "{\"item\":1,\"models\":[{\"mod\":\"\",\"model\":\"x\"}]}", "{\"item\":-1,\"models\":[]}", "[" })
            Assert.Null(PropModelLayers.Parse(bad));
        Assert.NotNull(PropModelLayers.Parse("{\"item\":1,\"models\":[{\"mod\":\"a\",\"model\":\"" + Full.Key + "\"}]}"));
    }

    [Fact]
    public void A_mod_that_names_the_api_is_found_by_its_code()
    {
        Assert.True(PropModelLayers.Names(typeof(PropModelChoicesTests).Assembly, "GameModelRef"));
        Assert.False(PropModelLayers.Names(typeof(object).Assembly, nameof(PropModels)));
    }
}
