// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>A world that was saved with placed things of a mod, started without that mod: the world is copied before the first
/// save (GameDataMissing.Placed.cs). Each test plays whole starts in the order the game has them: the registries are ready,
/// the game loads the world, the world runs, it is saved. On a dedicated server Kiln's record of the world is open before the
/// load; on a game client only once the game has loaded it. The record goes through Kiln.Saves' own files between two
/// starts.</summary>
public sealed unsafe class MissingPlacedTests : FakeTableTest
{
    private static readonly Guid WorldA = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid WorldB = Guid.Parse("22222222-2222-4333-8444-555555555555");
    private static readonly Guid Chest = Guid.Parse("aaaaaaaa-1111-4111-8111-111111111111");
    private static readonly Guid Bench = Guid.Parse("bbbbbbbb-1111-4111-8111-111111111111");
    private static readonly Guid Arrow = Guid.Parse("cccccccc-1111-4111-8111-111111111111");
    private static readonly Guid ChestItem = Guid.Parse("dddddddd-1111-4111-8111-111111111111");
    private static readonly Guid Gem = Guid.Parse("eeeeeeee-1111-4111-8111-111111111111");

    /// <param name="GameHas">Whether the game's own template map has it; null: as its State says (registered, orphaned).</param>
    /// <param name="Components">What the game holds of it ("InventorySetup:24": with that genericSlotCount); null: kiln.gamedata cannot read it.</param>
    private sealed record Template(Guid Guid, string Name, string Mod = "chestmod", string State = "registered", string Family = "Container",
        bool? NeverSaved = false, bool Expires = false, bool? GameHas = null, string? DisplayName = "", string Base = "Chest_Base",
        string[]? Components = null, int Version = 1);

    /// <param name="Refused">Why the world does not take it: its mod is here all the same.</param>
    /// <param name="Runs">The world has the version before the refused one (a reload).</param>
    private sealed record Item(Guid Guid, string Name, string Mod = "chestmod", string Definition = "{\"base\":\"Base_Item\"}",
        string? Refused = null, bool Runs = false);

    private sealed class LoadedMods(ModState state, string? error, params string[] ids) : IModsBackend
    {
        public LoadedMods(params string[] ids) : this(ModState.Loaded, null, ids) { }

        private readonly ModEntry[] _mods = [.. ids.Select(id => new ModEntry(id, id, "1", ".", ModSide.Server, state, error, [], 0, null))];
        public IReadOnlyList<ModEntry> All => _mods;
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => Array.Find(_mods, m => m.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    /// <param name="Refused">Why the world does not take it: its mod is here all the same.</param>
    /// <param name="Made">The game has made it and only has no room for it: it answers a stand-in with "defined".</param>
    private sealed record Clone(Guid Guid, string Section, string Name, string Definition = "{}", bool? WillSave = false,
        string? Refused = null, bool Made = false, byte? SavedSlot = null);

    private static readonly List<Clone> Clones = [];  // perks and buffs of the mod "perkmod"
    private static readonly List<(string Section, JsonObject Json)> CloneStandIns = [];  // in this process
    private static bool _contentReady;
    private static string? _cloneStandInRefusal;  // why the world takes no stand-in for them either

    private readonly IModsBackend? _mods = ModsBackend.Current;
    private readonly string _root;
    private static readonly List<Template> Templates = [];
    private static readonly List<Item> Items = [];
    private static string _saveDir = "", _dataDir = "", _backupDir = "";
    private static string? _worldFile;
    private static Guid _world;
    private static uint _revision, _unix, _features, _side, _session, _state;
    private static int _itemDefineRc;
    private static int _templatesRc;
    private static int _itemReads;  // full reads of the definitions list
    // what Kiln defined in this process (stand-ins, a server's definitions) and the world's state at that moment:
    // 0 no world (a client's menu), 1 the world comes up, 2 the game has loaded it
    private static readonly List<(Guid Guid, uint State, JsonObject Json)> Defined = [];
    private static readonly List<ulong> DefinedBy = [];  // the owner of each
    private static readonly HashSet<Guid> Orphans = [];  // their owner has let go of them
    private static string _standInState = "registered";  // "error": the world's registry did not take the stand-ins
    private static string? _bad;  // a stand-in whose definition has this in it is not taken
    private readonly bool _modsLoaded = Lifecycle.ModsLoaded;
    private static ulong _definitionsRevision;

    // the core's copy: the requests, added by the pool thread that runs the copy (read them through Copies)
    private static readonly List<JsonObject> Asked = [];
    private static List<JsonObject> Copies
    {
        get
        {
            lock (Asked) return [.. Asked];
        }
    }
    private static string _answer = "";
    private static int _copyRc;
    private static ManualResetEventSlim? _disk;  // not set: the copy waits, as on a slow disk

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint*, int> State;
        public nint SubscribeTick, Unsubscribe, Post, OnClientThread, ClientWorld;
    }

    public MissingPlacedTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "kiln-missing-placed-" + Guid.NewGuid().ToString("N"));
        _dataDir = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        _saveDir = Directory.CreateDirectory(Path.Combine(_root, "saves")).FullName;
        _backupDir = Directory.CreateDirectory(Path.Combine(_root, "backups")).FullName;
        Templates.Clear();
        Items.Clear();
        Clones.Clear();
        _contentReady = true;
        _cloneStandInRefusal = null;
        lock (Asked) Asked.Clear();
        _answer = """{"outcome":"made","folder":"C:\\game\\kiln\\backups\\new-build\\1-missing-mods","ms":3.5}""";
        _copyRc = _itemDefineRc = _templatesRc = ContentNative.Ok;
        (_standInState, _bad) = ("registered", null);
        (_itemReads, _definitionsRevision) = (0, 1);
        _disk = null;
        _worldFile = Path.Combine(_saveDir, "world");
        _world = WorldA;
        _revision = _unix = 0;
        _features = SavesNative.CanLoad | SavesNative.CanWrite;
        _side = _session = 0;
        _state = 2;

        var content = Alloc<ContentNative.Table>();
        content->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        content->GetStatus = &FakeContentStatus;
        content->SubscribeReady = &FakeSubscribeReady;
        content->LabelOwner = &FakeLabelOwner;
        content->ApplyJson = &FakeApplyJson;
        content->Define = &FakeItemDefine;
        content->Definitions = &FakeItems;
        content->UndefineOwner = &FakeUndefineOwner;
        Serve(ContentNative.Service, content, typeof(Content), "_table");

        var gd = Alloc<GameDataNative.Table>();
        gd->Header = new ServiceHeader { Size = (uint)sizeof(GameDataNative.Table), Version = GameDataNative.Version };
        gd->Count = &FakeSectionCount;
        gd->Definitions = &FakeTemplates;
        gd->GetJson = &FakeTemplateJson;
        Serve(GameDataNative.Service, gd, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);

        var saves = Alloc<SavesNative.Table>();
        saves->Header = new ServiceHeader { Size = (uint)sizeof(SavesNative.Table), Version = 1 };
        saves->GetStatus = &FakeSavesStatus;
        saves->NextEvent = &FakeSavesNextEvent;
        saves->SetPump = &FakeSavesSetPump;
        saves->Path = &FakeSavesPath;
        saves->SetPumpInterval = &FakeSavesSetPumpInterval;
        Swap(typeof(SavesNative), "_table", Box(saves));
        Swap(typeof(SavesNative), "_looked", true);
        Swap(typeof(SavesRuntime), "_state", 0);

        var client = Alloc<ClientTable>();
        client->Header = new ServiceHeader { Size = (uint)sizeof(ClientTable), Version = 1 };
        client->State = &FakeClientState;
        var clientTable = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_table", Pointer.Box(null, clientTable.FieldType));
        Backend.Tables["kiln.client"] = (nint)client;

        var boot = Alloc<GameDataMissing.CopyTable>();
        boot->Size = (uint)sizeof(GameDataMissing.CopyTable);
        boot->V = GameDataMissing.CopyTable.Version;
        boot->CopyWorld = &FakeCopyWorld;
        Backend.Tables[GameDataMissing.CopyTable.Service] = (nint)boot;

        // the game's own template map: what was registered into it
        Spawn.TemplateOverride = id => Templates.FirstOrDefault(t => t.Guid == id && (t.GameHas ?? t.State is "registered" or "orphaned")) is { } t
            ? new TemplateInfo(id, t.Name, t.Name, TemplateKind.Other, false, true, t.NeverSaved, t.Expires) { Family = t.Family }
            : null;
        Spawn.TemplateCountOverride = () => Templates.Count(t => t.GameHas ?? t.State is "registered" or "orphaned");
        EndProcess();
    }

    public override void Dispose()
    {
        _disk?.Set();
        ModsBackend.Current = _mods;
        Spawn.TemplateOverride = null;
        Spawn.TemplateCountOverride = null;
        Lifecycle.ModsLoaded = _modsLoaded;
        EndProcess();
        base.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ---- what one start of the game does ----

    private static void EndProcess()
    {
        GameDataMissing.ResetForTests();
        MissingContent.ResetForTests();
        StandInItems.Set([]);
        SavesRuntime.EndSession();
        Defined.Clear();  // definitions live as long as their process
        DefinedBy.Clear();
        Orphans.Clear();
        CloneStandIns.Clear();
    }

    /// <summary>A new process of the server up to the moment the game has read the world.</summary>
    private static void StartServer(Guid world, uint revision, bool loads = true)
    {
        EndProcess();
        lock (Asked) Asked.Clear();
        (_world, _revision, _unix) = (world, revision, revision == 0 ? 0 : 1000 + revision);
        Ready();
        if (loads) Loaded(world, revision);
    }

    /// <summary>A new process of the game client up to its main menu: the mods have loaded, no world is open.</summary>
    /// <param name="settled">The player stays in the menu until Kiln has read the local worlds.</param>
    private static void StartClient(bool settled = true)
    {
        EndProcess();
        lock (Asked) Asked.Clear();
        (_side, _session, _state) = (1, 0, 0);
        _features |= SavesNative.ClientHosted;
        (_world, _revision, _unix) = (Guid.Empty, 0, 0);
        Lifecycle.ModsLoaded = true;
        Ready();
        var until = Environment.TickCount64 + 30_000;
        while (settled && !MissingContent.MenuDone && Environment.TickCount64 < until)
        {
            Run(1);
            Thread.Sleep(1);
        }
        Assert.True(!settled || MissingContent.MenuDone);
    }

    /// <summary>The player opens a world in the client: the server world steps for a while, then the game has loaded it.</summary>
    private static void Host(Guid world, uint revision, bool loads = true)
    {
        (_session, _state) = (2, 1);
        Assert.True(Client.IsHosting);
        (_world, _revision, _unix) = (world, revision, revision == 0 ? 0 : 1000 + revision);
        Run(5);
        Ready();   // the server world's registries are up, before the game reads the world
        Run(115);  // Kiln's record of the world is not open in any of these steps
        if (!loads) return;
        _state = 2;
        Loaded(world, revision);
    }

    /// <summary>The player leaves the hosted world.</summary>
    private static void Leave()
    {
        SavesRuntime.LabCloseWorld();
        Swap0("_labHosted", false);
        (_session, _state) = (0, 0);
        (_world, _revision, _unix) = (Guid.Empty, 0, 0);
        Run(50);
    }

    private static void Swap0(string field, object value) =>
        typeof(SavesRuntime).GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, value);

    private static void Ready()
    {
        Tick(5);                                  // Kiln.Content subscribes
        MissingContent.OnReady(reload: false);    // the registries are ready: before mods' handlers, before the world is read
        GameDataMissing.OnReady(reload: false);
    }

    private static void Loaded(Guid world, uint revision) =>
        SavesRuntime.LabWorldLoaded(revision == 0 ? null : world.ToString("D"), revision, _unix, newWorld: revision == 0);

    private static ulong _step = 1000;

    private static void Tick(ulong step)
    {
        MissingContent.Tick(step);
        GameDataMissing.Tick(step);
    }

    private static void Run(int steps)
    {
        for (var i = 0; i < steps; i++) Tick(_step++);
    }

    /// <summary>The game saves the world: mods' handlers and Kiln's, Kiln's records, the world file.</summary>
    private static void Save()
    {
        var next = _revision + 1;
        Events.Post(new WorldSavingEvent(SaveReason.Autosave, next, SavesRuntime.WorldId ?? _world.ToString("D"), _worldFile, true, _step));
        SavesRuntime.Store.AdoptWorld(_world.ToString("D"));
        SavesRuntime.Store.Stage(next, SaveReason.Autosave, late: false);
        (_revision, _unix) = (next, 1000 + next);
        SavesRuntime.Store.Commit(next, _unix, SaveReason.Autosave);
        SavesRuntime.Store.Writer.Drain("a test's save");
    }

    private static JsonObject OneCopy(Task<GameDataMissing.CopyAnswer>? asked = null)
    {
        var copy = asked ?? GameDataMissing.CopyOfLoadedWorld;
        Assert.NotNull(copy);
        Assert.True(copy!.Wait(TimeSpan.FromSeconds(20)));
        return Assert.Single(Copies);
    }

    /// <summary>Steps until a copy is asked (at most <paramref name="steps"/>), and that copy. The copy of a world Kiln could not
    /// tell apart is forgotten in the first step after it ends (its end is told then): stepping on first, a test finds none
    /// whenever the copy's pool thread is the quicker.</summary>
    private static Task<GameDataMissing.CopyAnswer> StepUntilACopy(int steps)
    {
        for (var i = 0; i < steps && GameDataMissing.CopyOfLoadedWorld is null; i++) Tick(_step++);
        var copy = GameDataMissing.CopyOfLoadedWorld;
        Assert.NotNull(copy);
        return copy!;
    }

    private static void NoCopy()
    {
        Run(200);
        Assert.Null(GameDataMissing.CopyOfLoadedWorld);
        Assert.Empty(Copies);
    }

    private static string[] Missing(JsonObject copy) => [.. copy["missing"]!.AsArray().Select(n => (string)n!)];

    private string[] Lines(string level)
    {
        lock (Backend.Lines)  // written under this lock, from pool threads too: read under it
            return [.. Backend.Lines.Where(l => l.StartsWith(level, StringComparison.Ordinal) && l.Contains("missing gamedata: ", StringComparison.Ordinal))];
    }

    private string[] AllLines()
    {
        lock (Backend.Lines) return [.. Backend.Lines];
    }

    /// <summary>A world that a mod's chest was placed in, saved once with it.</summary>
    private static void WorldWithTheChest(Guid world, uint revision = 4)
    {
        Templates.Add(new Template(Chest, "big_chest"));
        StartServer(world, revision);
        Run(120);
        Save();
        Assert.Empty(Copies);
    }

    // ---- the record reads the definitions list only once it moved ----

    /// <summary>kiln.internal.registry v6, as kiln-content.dll publishes it: its export revision.</summary>
    private void ServeRevision()
    {
        var registry = Alloc<ContentSync.BalanceRevisionTable>();
        (registry->Size, registry->Version) = (ContentSync.BalanceRevisionTable.SizeV6, ContentSync.BalanceRevisionTable.Version6);
        registry->ExportRevision = &FakeDefinitionsRevision;
        Backend.Tables[ContentSync.BalanceRevisionTable.Name] = (nint)registry;
    }

    private bool Recorded(string line) => AllLines().Any(l => l.Contains(line, StringComparison.Ordinal));

    [Fact]
    public void The_record_reads_the_definitions_again_only_after_they_moved()
    {
        ServeRevision();
        Items.Add(new Item(ChestItem, "chest_item"));
        StartServer(WorldA, 4);
        Run(120);  // one look of the tick: the record's first since the world's start
        var reads = _itemReads;
        Run(1000);
        Assert.Equal(reads, _itemReads);

        Items.Add(new Item(Bench, "bench_item"));  // a mod loaded late
        _definitionsRevision++;
        Run(100);  // the next due step
        Assert.Equal(reads + 1, _itemReads);
        Assert.True(Recorded("1 new item(s) recorded (2 in all)"), string.Join('\n', AllLines()));
    }

    [Fact]
    public void Without_the_export_revision_the_record_reads_the_definitions_every_100_steps()
    {
        Items.Add(new Item(ChestItem, "chest_item"));
        StartServer(WorldA, 4);
        var reads = _itemReads;
        Run(1000);
        Assert.Equal(reads + 10, _itemReads);
    }

    // ---- the cases ----

    [Fact]
    public void Mod_is_gone_the_world_is_copied_before_its_first_save()
    {
        WorldWithTheChest(WorldA);

        Templates.Clear();
        StartServer(WorldA, 5);

        var copy = OneCopy();
        Assert.Equal(WorldA.ToString("D"), (string?)copy["world"]);
        Assert.Equal(5u, (uint)copy["revision"]!);
        Assert.Equal(_worldFile, (string?)copy["file"]);
        Assert.Equal(["chestmod:big_chest"], Missing(copy));
        Assert.NotEqual(true, (bool?)copy["unknown"]);  // something is known to be missing
        Run(2);
        var said = Lines("Warn");
        Assert.Equal(2, said.Length);
        Assert.Contains($"world {WorldA:D} was saved with things from mods that this start does not have. Placeable things: chestmod (not loaded): " +
                        "big_chest. Whatever of them was placed in it, the game left out", said[0], StringComparison.Ordinal);
        Assert.Contains("next save makes that final", said[0], StringComparison.Ordinal);
        Assert.Contains($"the copy of world {WorldA:D} from before that is kiln/backups/new-build/1-missing-mods in the game folder", said[1], StringComparison.Ordinal);
        Assert.Contains("install the mod again or repair its block, restore that copy", said[1], StringComparison.Ordinal);
        Assert.DoesNotContain(said, l => l.Contains(@"C:\game", StringComparison.Ordinal));  // the core's full path is Wine's, and the player's
        Assert.Empty(Lines("Error"));
    }

    [Fact]
    public void The_same_start_again_asks_again_and_a_save_without_the_mod_ends_it()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        StartServer(WorldA, 5);
        OneCopy();

        // the server stopped before it saved: the same file is loaded once more (the core finds the copy it has)
        StartServer(WorldA, 5);
        Assert.Equal(5u, (uint)OneCopy()["revision"]!);
        Run(50);
        Save();
        Save();
        Assert.Single(Copies);  // one load, one copy: not one for every save

        // what the world has now was saved without the mod: there is nothing left to lose, at this start or any later one
        StartServer(WorldA, 7);
        NoCopy();
        Save();
        StartServer(WorldA, 8);
        NoCopy();
    }

    [Fact]
    public void One_refused_block_counts_as_missing_the_others_do_not()
    {
        Templates.Add(new Template(Bench, "work_bench"));
        WorldWithTheChest(WorldA);

        Templates.Clear();
        Templates.Add(new Template(Bench, "work_bench"));
        Templates.Add(new Template(Chest, "big_chest", State: "error"));  // Kiln lists it, the game has not got it
        StartServer(WorldA, 5);

        Assert.Equal(["chestmod:big_chest"], Missing(OneCopy()));
    }

    /// <summary>A mod that is here and left out one block (Kiln.Blocks' LeftOut.cs), saved like that twice, then repaired: the
    /// stacks of its item keep their GUID all the while, and the mod's other item is its own.</summary>
    [Fact]
    public void An_item_its_loaded_mod_left_out_keeps_its_stacks_over_saves_and_is_the_mods_again_after()
    {
        var bow = new Item(ChestItem, "star_bow", Mod: "gemmod");
        ModsBackend.Current = new LoadedMods("gemmod");
        WorldWithItems(WorldA, 4, StarGem, bow);

        for (var revision = 5u; revision < 7; revision++)
        {
            Items.Add(bow);
            StartServer(WorldA, revision);
            var standIn = Assert.Single(Defined).Json;  // in the registry before the game reads the bags and chests
            Assert.Equal(Gem, Defined[0].Guid);
            Assert.Equal("[Missing: gemmod:star_gem]", (string?)standIn["displayName"]);
            Assert.Contains("\"gemmod\", which could not make it this time", (string?)standIn["description"]);
            NoCopy();
            Save();
            Items.Clear();
        }

        Items.AddRange([StarGem, bow]);
        StartServer(WorldA, 7);
        Assert.Empty(Defined);
        Assert.Contains(AllLines(), l => l.Contains("2 new item(s) recorded, all defined", StringComparison.Ordinal));
        NoCopy();
    }

    // ---- an item whose mod is here and which the world refuses (a wrong value in its pack) ----

    private const string Why = "debuff: Base_Item has no debuff to make it from";

    private static Item Refused(Item item, string? definition = null) => item with { Refused = Why, Definition = definition ?? item.Definition };

    private string[] RefusedLines() => [.. AllLines().Where(l => l.Contains("were refused at this start", StringComparison.Ordinal))];

    /// <summary>The definitions Kiln made since the start for one item, in order.</summary>
    private static JsonObject[] StandIns(Guid item) => [.. Defined.Where(d => d.Guid == item).Select(d => d.Json)];

    [Fact]
    public void A_refused_item_keeps_its_stacks_over_saves_and_is_the_mods_again_after()
    {
        var bow = new Item(ChestItem, "star_bow", Mod: "gemmod");
        var good = StarGem with { Definition = """{"base":"Base_Item","fields":{"weight":2}}""" };
        ModsBackend.Current = new LoadedMods("gemmod");
        WorldWithItems(WorldA, 4, good, bow);

        for (var revision = 5u; revision < 7; revision++)
        {
            Items.AddRange([Refused(good, """{"base":"Base_Item","fields":{"weight":"much"}}"""), bow]);
            StartServer(WorldA, revision, loads: false);
            var standIn = Assert.Single(StandIns(Gem));  // in the registry before the game reads the bags and chests
            Assert.Single(Defined);
            Assert.Equal("[Missing: gemmod:star_gem]", (string?)standIn["displayName"]);
            Assert.Contains("\"gemmod\", which could not make it this time", (string?)standIn["description"]);
            Assert.Equal(2, (int)standIn["fields"]!["weight"]!);  // as the world last had it, not the wrong value: at the second start too
            Loaded(WorldA, revision);
            NoCopy();
            Save();
            Items.Clear();
        }

        Items.AddRange([good, bow]);
        StartServer(WorldA, 7);
        Assert.Empty(Defined);
        Assert.Contains(AllLines(), l => l.Contains("2 new item(s) recorded, all defined", StringComparison.Ordinal));
        NoCopy();
    }

    [Theory]
    [InlineData(3, ". In this world's chests, stations and other things there are 3 stack(s) of them")]
    [InlineData(100, " at the first start that takes them")]  // never readable: said all the same, without the number
    public void Refused_items_stacks_are_counted_once_inventories_can_be_read(int notYet, string end)
    {
        var star = NewContent.IdOf(Gem);
        var asked = 0;
        MissingContent.InventoriesOverride = (
            () => asked++ < notYet ? throw new InvalidOperationException("no step of the world yet") : [new EntityId(1), new EntityId(2)],
            e => e.Value == 1 ? [star, 7, star] : [0, star]);
        try
        {
            WorldWithItems(WorldA, 4, StarGem);
            Items.Add(Refused(StarGem));
            StartServer(WorldA, 5);
            Run(5);
            Assert.Empty(RefusedLines());
            Assert.Equal(1, asked);  // not asked at every step
            Run(1000);
            Assert.EndsWith(end, Assert.Single(RefusedLines()), StringComparison.Ordinal);
            Assert.Equal(Math.Min(notYet + 1, 8), asked);
        }
        finally { MissingContent.InventoriesOverride = null; }
    }

    [Fact]
    public void Refused_items_are_said_once_with_their_reason()
    {
        var bow = new Item(ChestItem, "star_bow", Mod: "bowmod");
        WorldWithItems(WorldA, 4, StarGem, bow);
        Items.AddRange([Refused(StarGem), Refused(bow)]);
        StartServer(WorldA, 5, loads: false);
        Assert.Empty(RefusedLines());  // the world is not read yet: how many stacks it has is not known
        Loaded(WorldA, 5);
        Run(500);
        Save();
        Run(500);
        var said = Assert.Single(RefusedLines());
        Assert.StartsWith("Warn", said, StringComparison.Ordinal);
        Assert.Contains($"2 item(s) of mods that are here were refused at this start: gemmod:star_gem (0x{NewContent.IdOf(Gem):x8}): {Why}; bowmod:star_bow", said, StringComparison.Ordinal);
        Assert.Contains("Their stacks stay, as \"[Missing: ...]\"", said, StringComparison.Ordinal);
        Assert.DoesNotContain(AllLines(), l => l.Contains("that nothing defines in this start", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Old_Base", "New_Base", 2)]  // the game has no longer what the last good version was made from
    [InlineData("weight", "Old_Base", 3)]    // it takes neither version's fields: its base alone
    public void A_refused_item_whose_last_good_version_is_refused_too_gets_another_stand_in(string bad, string @base, int tries)
    {
        WorldWithItems(WorldA, 4, StarGem with { Definition = """{"base":"Old_Base","fields":{"weight":2}}""" });
        Items.Add(Refused(StarGem, """{"base":"New_Base","fields":{"weight":"much"}}"""));
        _bad = bad;
        StartServer(WorldA, 5);
        Assert.Equal(tries, StandIns(Gem).Length);
        Assert.Equal(@base, (string?)StandIns(Gem)[^1]["base"]);
        NoCopy();
        Assert.Contains("Their stacks stay", Assert.Single(RefusedLines()), StringComparison.Ordinal);
    }

    [Fact]
    public void A_refused_item_that_gets_no_stand_in_counts_as_lost_and_the_world_is_copied()
    {
        WorldWithItems(WorldA, 4, StarGem);
        Items.Add(Refused(StarGem));
        _bad = "Base_Item";
        StartServer(WorldA, 5);
        Assert.Equal(["gemmod:star_gem"], Missing(OneCopy()));
        Run(200);
        var said = Assert.Single(RefusedLines());
        Assert.DoesNotContain("Their stacks stay", said, StringComparison.Ordinal);
        Assert.Contains("No stand-in was there in time for gemmod:star_gem", said, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_queued_stand_in_must_reach_the_server_registry_before_the_load(bool registered)
    {
        WorldWithItems(WorldA, 4, StarGem);
        Items.Add(Refused(StarGem));
        _standInState = "pending";  // Define accepted the request, but registration waits for perk identities
        StartServer(WorldA, 5, loads: false);
        Assert.Single(StandIns(Gem));
        if (registered) _standInState = "registered";
        Loaded(WorldA, 5);
        Run(200);
        if (registered) NoCopy();
        else Assert.Equal(["gemmod:star_gem"], Missing(OneCopy()));
        Assert.Equal(!registered, Assert.Single(MissingContent.AtLastSave).Lost);
        if (registered) Assert.Single(MissingContent.Placed);
        else Assert.Empty(MissingContent.Placed);
        Assert.Equal(registered, Assert.Single(RefusedLines()).Contains("Their stacks stay", StringComparison.Ordinal));
    }

    [Fact]
    public void A_refused_item_this_world_never_had_is_kept_for_a_player_who_brings_it()
    {
        WorldWithItems(WorldA, 4, new Item(ChestItem, "chest_item"));
        Items.AddRange([new Item(ChestItem, "chest_item"), Refused(StarGem)]);
        StartServer(WorldA, 5);
        Assert.Single(StandIns(Gem));
        NoCopy();
        Save();
        Items.RemoveAt(1);  // then its mod goes, before the item was ever taken
        StartServer(WorldA, 6);
        Assert.Single(StandIns(Gem));
        NoCopy();
    }

    [Fact]
    public void The_first_save_with_a_refused_item_records_the_stand_in_that_worked()
    {
        WorldWithItems(WorldA, 4);
        Items.Add(Refused(StarGem, """{"base":"Base_Item","fields":{"weight":"much"}}"""));
        _bad = "weight";
        StartServer(WorldA, 5);
        Assert.Null(StandIns(Gem)[^1]["fields"]);  // only the base worked
        Save();
        Items.Clear();  // the mod goes away
        StartServer(WorldA, 6);
        Assert.Null(Assert.Single(StandIns(Gem))["fields"]);
        Assert.False(Assert.Single(MissingContent.AtLastSave, i => i.Guid == Gem).Lost);
        NoCopy();
    }

    [Fact]
    public void A_host_records_a_refused_item_even_when_the_stand_in_predates_the_world_record()
    {
        WorldWithItems(WorldA, 4);
        StartClient();
        Items.Add(Refused(StarGem));
        Host(WorldA, 5);
        Assert.Equal(1u, Assert.Single(Defined, d => d.Guid == Gem).State);
        Save();
        Leave();
        Items.Clear();
        StartClient();
        Assert.Single(StandIns(Gem));  // in time for the read, even from a clean start
        Host(WorldA, 6);
        Assert.False(Assert.Single(MissingContent.AtLastSave, i => i.Guid == Gem).Lost);
        NoCopy();
    }

    [Fact]
    public void A_refused_reload_cannot_rename_the_record_of_the_version_still_in_use()
    {
        WorldWithItems(WorldA, 4, StarGem);
        Items.Add(Refused(StarGem with { Name = "new_name", Mod = "newmod" }) with { Runs = true });
        StartServer(WorldA, 5);
        Save();
        Items.Clear();
        StartServer(WorldA, 6);
        Assert.Equal("[Missing: gemmod:star_gem]", (string?)Assert.Single(StandIns(Gem))["displayName"]);
    }

    [Fact]
    public void A_version_refused_while_the_one_before_runs_is_not_what_the_next_stand_in_is_made_from()
    {
        var good = StarGem with { Definition = """{"base":"Base_Item","fields":{"weight":2}}""" };
        WorldWithItems(WorldA, 4, good);
        var wrong = Refused(good, """{"base":"Base_Item","fields":{"weight":"much"}}""");
        Items.Add(wrong with { Runs = true });
        StartServer(WorldA, 5);
        Run(120);
        Save();
        Assert.Empty(Defined);
        Assert.Empty(RefusedLines());

        Items[0] = wrong;
        StartServer(WorldA, 6);
        Assert.Equal(2, (int)Assert.Single(StandIns(Gem))["fields"]!["weight"]!);
        NoCopy();
    }

    [Fact]
    public void Hosted_refused_items_have_their_stand_ins_before_the_world_is_read()
    {
        ModsBackend.Current = new LoadedMods("gemmod");
        var good = StarGem with { Definition = """{"base":"Base_Item","fields":{"weight":2}}""" };
        WorldWithItems(WorldA, 4, good);
        WorldWithItems(WorldB, 2, new Item(ChestItem, "chest_item"));
        StartClient();
        Items.Add(Refused(good, """{"base":"Base_Item","fields":{"weight":"much"}}"""));
        Host(WorldA, 5, loads: false);
        var made = Assert.Single(Defined, d => d.Guid == Gem);
        Assert.Equal((1u, 2), (made.State, (int)made.Json["fields"]!["weight"]!));  // from the world's own file
        _state = 2;
        Loaded(WorldA, 5);
        NoCopy();
        Assert.Single(RefusedLines());
        Assert.True(Sent(Gem));
        Save();
        Leave();

        // the next world of the same process: the stand-in is there already, and this world says it too
        Host(WorldB, 3);
        NoCopy();
        Assert.Single(Defined, d => d.Guid == Gem);
        Assert.Equal(2, RefusedLines().Length);
        Save();
        Leave();

        // the mod's item is taken again
        Items[0] = good;
        Host(WorldA, 6);
        NoCopy();
        Assert.Single(Defined, d => d.Guid == Gem);
        Assert.Equal(2, RefusedLines().Length);
    }

    // ---- perks and buffs whose mod is here and which the world refuses ----

    private static readonly Clone Sharp = new(Guid.Parse("88888888-1111-4111-8111-111111111111"), "perks", "sharp", """{"displayName":"Sharp"}""");
    private static readonly Clone Warm = new(Guid.Parse("77777777-1111-4111-8111-111111111111"), "buffs", "warm",
        """{"fields":{"issaved":true,"despawnOnDeath":false,"defaultLifeTime":9}}""", WillSave: true);

    private static JsonObject StandIn(Clone of) => Assert.Single(CloneStandIns, p => p.Section == of.Section && (string?)p.Json["guid"] == of.Guid.ToString("D")).Json;
    private string[] RefusedClones() => [.. AllLines().Where(l => l.Contains("perk / buff clone(s) of mods that are here were refused", StringComparison.Ordinal))];

    /// <summary>A world that has them, then a new start of the server up to before the game reads it, with what is left of them.</summary>
    private void WorldWithClones(Clone[] had, Clone[] now, uint revision = 4)
    {
        ModsBackend.Current ??= new LoadedMods("perkmod");
        Clones.AddRange(had);
        StartServer(WorldA, revision);
        Run(120);
        Save();
        Clones.Clear();
        Clones.AddRange(now);
        StartServer(WorldA, revision + 1, loads: false);
    }

    [Fact]
    public void A_refused_perk_and_buff_have_placeholders_until_the_mod_is_right_again()
    {
        ModsBackend.Current = new LoadedMods("perkmod");
        Clone[] refused = [Sharp with { Refused = "unknown base perk Perk_Typo" }, Warm with { Refused = "unknown base buff\nBuff_Typo" }];
        WorldWithClones([Sharp, Warm], refused);
        for (var revision = 5u; revision < 7; revision++)
        {
            if (revision > 5) StartServer(WorldA, revision, loads: false);
            Assert.Equal(2, CloneStandIns.Count);  // before the game reads the save, at the second start too
            Assert.Equal("[Missing: perkmod:sharp]", (string?)StandIn(Sharp)["displayName"]);
            Assert.Contains("\"perkmod\", which could not make it this time", (string?)StandIn(Sharp)["description"], StringComparison.Ordinal);
            Assert.Null(StandIn(Sharp)["placeholder"]!["kept"]);
            Assert.Equal("""{"isSaved":true,"despawnOnDeath":false}""", StandIn(Warm)["placeholder"]!["kept"]!.ToJsonString());
            Loaded(WorldA, revision);
            Run(300);
            Save();
            Assert.Equal((int)revision - 4, RefusedClones().Length);  // once a start
        }
        var line = RefusedClones()[0];
        Assert.Contains($"2 perk / buff clone(s) of mods that are here were refused at this start: perks perkmod:sharp (0x{NewContent.IdOf(Sharp.Guid):x8}): " +
                        $"unknown base perk Perk_Typo; buffs perkmod:warm (0x{NewContent.IdOf(Warm.Guid):x8}): unknown base buff Buff_Typo. They are kept as placeholders",
            line, StringComparison.Ordinal);
        Assert.DoesNotContain(AllLines(), l => l.Contains("of mods that are not loaded are kept", StringComparison.Ordinal));

        Clones.Clear();
        Clones.AddRange([Sharp, Warm]);
        StartServer(WorldA, 7);
        Assert.Empty(CloneStandIns);
        Assert.Equal(2, RefusedClones().Length);
        Assert.Contains(AllLines(), l => l.Contains("2 perk / buff clone(s) recorded, all defined", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{}", true, true)]                                 // an edit from elsewhere had it saved
    [InlineData("{}", false, false)]
    [InlineData("""{"fields":{"isSaved":true}}""", false, false)] // a later edit turned capture off
    [InlineData("""{"fields":{"isSaved":false}}""", false, false)]
    public void A_refused_buff_is_kept_in_the_save_if_it_was_in_it(string definition, bool saved, bool kept)
    {
        var buff = Warm with { Definition = definition, WillSave = saved };
        WorldWithClones([buff], [buff with { Refused = "unknown base buff" }]);
        Assert.Equal(kept, StandIn(buff)["placeholder"]!["kept"] is not null);
        Assert.Equal(kept, (bool?)StandIn(buff)["placeholder"]!["kept"]?["isSaved"] ?? false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_saved_Debuff_on_a_Buff_base_keeps_its_group_including_older_records(bool legacy)
    {
        var buff = Warm with { Definition = """{"fields":{"isSaved":{"set":true},"slot":"Debuff"}}""",
            WillSave = legacy ? null : true, SavedSlot = legacy ? null : (byte)2 };
        WorldWithClones([buff], [buff with { Refused = "unknown base buff" }]);
        var kept = StandIn(buff)["placeholder"]!["kept"]!;
        Assert.Equal(legacy ? "Debuff" : "2", kept["slot"]?.ToString());
    }

    [Theory]
    [InlineData(true)]   // the mod dropped this definition
    [InlineData(false)]  // the mod is gone: as before, its effects are taken off
    public void A_buff_nobody_defines_is_still_removed_on_join(bool here)
    {
        ModsBackend.Current = here ? new LoadedMods("perkmod") : new LoadedMods("other");
        WorldWithClones([Sharp, Warm], []);
        Assert.Null(StandIn(Warm)["placeholder"]!["kept"]);
        Assert.Contains(here ? "could not make it this time" : "is not installed", (string?)StandIn(Warm)["description"], StringComparison.Ordinal);
        Assert.Equal(!here, Recorded("of mods that are not loaded are kept as placeholders"));
        Assert.Contains(AllLines(), l => l.Contains("are kept as placeholders (1 perk(s), 1 buff(s))", StringComparison.Ordinal));
        Assert.Empty(RefusedClones());
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("waiting")]
    [InlineData("error")]
    public void A_buff_without_a_published_header_is_not_reported_as_kept(string state)
    {
        _standInState = state;
        WorldWithClones([Warm], [Warm with { Refused = "unknown base buff" }]);
        Assert.Empty(GameDataMissing.Placed);
        Assert.DoesNotContain("kept as placeholders", Assert.Single(RefusedClones()), StringComparison.Ordinal);
    }

    [Fact]
    public void Hosted_when_the_load_arrives_first_wait_for_the_registry_and_report_only_once()
    {
        WorldWithClones([Warm], [Warm with { Refused = "unknown base buff" }]);
        StartClient();
        var before = RefusedClones().Length;
        (_session, _state) = (2, 2);
        (_world, _revision, _unix) = (WorldA, 5, 1005);
        _contentReady = false;
        Loaded(WorldA, 5);
        Assert.Empty(CloneStandIns);
        _contentReady = true;
        Ready();
        Assert.NotNull(StandIn(Warm)["placeholder"]!["kept"]);
        GameDataMissing.OnReady(reload: true);
        Run(300);
        Assert.Single(CloneStandIns);
        Assert.Equal(before + 1, RefusedClones().Length);
    }

    [Fact]
    public void A_buff_the_game_made_and_has_no_room_for_is_not_said_to_have_a_placeholder()
    {
        WorldWithClones([Warm], [Warm with { Refused = "the buff registry is full", Made = true }]);
        Assert.Empty(GameDataMissing.Placed);
        Assert.DoesNotContain("kept as placeholders", Assert.Single(RefusedClones()), StringComparison.Ordinal);
    }

    [Fact]
    public void A_perk_the_game_made_and_has_no_room_for_is_not_said_to_have_a_placeholder()
    {
        WorldWithClones([Sharp, Warm], [Sharp with { Refused = "the perk registry is full", Made = true }, Warm with { Refused = "unknown base buff" }]);
        var line = Assert.Single(RefusedClones());
        Assert.Contains("the perk registry is full", line, StringComparison.Ordinal);
        Assert.Contains(". 1 of them are kept as placeholders", line, StringComparison.Ordinal);
        Assert.Single(GameDataMissing.Placed);
    }

    [Fact]
    public void A_refused_perk_that_gets_no_placeholder_is_said_with_both_reasons()
    {
        _cloneStandInRefusal = "unknown base perk Base_Clone";
        WorldWithClones([Sharp], [Sharp with { Refused = "unknown base perk Perk_Typo" }]);
        var line = Assert.Single(RefusedClones());
        Assert.Contains("unknown base perk Perk_Typo", line, StringComparison.Ordinal);
        Assert.Contains("no placeholder: unknown base perk Base_Clone", line, StringComparison.Ordinal);
        Assert.Single(AllLines(), l => l.Contains("no placeholder:", StringComparison.Ordinal));
    }

    [Fact]
    public void Hosted_a_refused_buff_has_its_placeholder_with_the_worlds_load()
    {
        WorldWithClones([Warm], [Warm with { Refused = "unknown base buff" }]);
        StartClient();
        Host(WorldA, 5);  // no step after the load: a character may be read in the next one
        Assert.NotNull(StandIn(Warm)["placeholder"]!["kept"]);
        Run(300);
        Assert.Single(CloneStandIns);
    }

    [Fact]
    public void The_things_have_their_players_names_and_a_loaded_mod_is_told_from_a_missing_one()
    {
        Items.Add(new Item(ChestItem, "chestmod.big_chest", Definition: $$$"""{"base":"Base_Item","refs":{"equipment.placedEntity":"{{{Chest:D}}}"},"displayName":"Big Chest"}"""));
        Templates.Add(new Template(Bench, "benchmod.work_bench.station", Mod: "benchmod", DisplayName: null));
        Templates.Add(new Template(Chest, "chestmod.big_chest.prop", DisplayName: null));
        StartServer(WorldA, 4);
        Run(120);
        Save();

        Templates.Clear();
        Items.Clear();
        ModsBackend.Current = new LoadedMods("chestmod");
        StartServer(WorldA, 5);
        var copy = OneCopy();
        Assert.Equal(["benchmod:benchmod.work_bench.station", "chestmod:chestmod.big_chest.prop"], Missing(copy));
        Assert.Equal("Made before this world was saved without: Big Chest (chestmod), work_bench (benchmod)", (string?)copy["note"]);
        Run(2);
        Assert.Contains("benchmod (not loaded): work_bench; chestmod (loaded, but without these: see its errors and warnings above): Big Chest. ", Lines("Warn")[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Two_missing_mods_are_both_named()
    {
        Templates.Add(new Template(Bench, "work_bench", Mod: "benchmod", Family: "None2"));
        WorldWithTheChest(WorldA);
        Templates.Clear();
        StartServer(WorldA, 5);
        Assert.Equal(["benchmod:work_bench", "chestmod:big_chest"], Missing(OneCopy()));
    }

    [Fact]
    public void An_update_that_changes_the_GUID_of_a_block_counts_as_missing()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        Templates.Add(new Template(Guid.Parse("ffffffff-1111-4111-8111-111111111111"), "big_chest"));
        StartServer(WorldA, 5);
        var copy = OneCopy();
        Assert.Equal(["chestmod:big_chest"], Missing(copy));
    }

    [Fact]
    public void Nothing_missing_makes_no_copy()
    {
        WorldWithTheChest(WorldA);
        StartServer(WorldA, 5);
        NoCopy();
        Save();
        StartServer(WorldA, 6);
        NoCopy();
        Assert.Empty(Lines("Warn"));
    }

    [Fact]
    public void The_mod_came_back_and_goes_again_there_is_a_new_copy()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        StartServer(WorldA, 5);
        OneCopy();
        // the player puts the copy back, with the mod, and places more
        Templates.Add(new Template(Chest, "big_chest"));
        StartServer(WorldA, 5);
        NoCopy();
        Save();
        Templates.Clear();
        StartServer(WorldA, 6);
        Assert.Equal(6u, (uint)OneCopy()["revision"]!);
    }

    [Fact]
    public void Things_the_game_never_saves_are_not_missed()
    {
        Templates.Add(new Template(Arrow, "fire_arrow", Family: "Projectile", NeverSaved: true));
        Templates.Add(new Template(Gem, "spark", Family: "Vfx", Expires: true));
        Templates.Add(new Template(Bench, "effect", Family: "None"));
        StartServer(WorldA, 4);
        Run(120);
        Save();
        Templates.Clear();
        StartServer(WorldA, 5);
        NoCopy();
    }

    [Fact]
    public void A_template_whose_kind_the_game_does_not_tell_is_kept_in_mind()
    {
        Templates.Add(new Template(Chest, "big_chest", Family: "", NeverSaved: null));
        StartServer(WorldA, 4);
        Run(120);
        Save();
        Templates.Clear();
        StartServer(WorldA, 5);
        Assert.Equal(["chestmod:big_chest"], Missing(OneCopy()));
    }

    [Fact]
    public void A_world_last_saved_by_an_older_Kiln_is_judged_by_the_items_that_place_its_things()
    {
        var places = $$$"""{"base":"Base_Item","refs":{"equipment.placedEntity":"{{{Chest:D}}}"}}""";
        var shoots = $$$"""{"base":"Base_Item","refs":{"equipment.placedEntity":"{{{Arrow:D}}}"},"fields":{"equipment.placedEntityLocalSpawnVelocity.z":20}}""";
        Items.Add(new Item(ChestItem, "big_chest_item", Definition: places));
        Items.Add(new Item(Gem, "bow", Definition: shoots));
        WorldWithTheChest(WorldA);
        ForgetTemplates();  // as 0.2.0-dev.33.22 wrote it: items, no templates
        Save();

        Templates.Clear();
        Items.Clear();
        StartServer(WorldA, 6);
        Assert.Equal(["chestmod:big_chest_item"], Missing(OneCopy()));

        // and one whose things are all there needs none
        Save();
        Items.Add(new Item(ChestItem, "big_chest_item", Definition: places));
        Templates.Add(new Template(Chest, "big_chest"));
        StartServer(WorldA, 7);
        NoCopy();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void The_first_start_after_an_update_from_an_older_Kiln_copies_the_world_once(bool hosted, bool modIsThere)
    {
        WorldWithTheChest(WorldA);  // no item places the chest (its mod did): nothing in an older record names it
        ForgetTemplates();
        Save();

        if (!modIsThere) Templates.Clear();  // the new version refuses the block, or the mod was removed in the same step
        if (hosted) StartClient();
        if (hosted) Host(WorldA, 6);
        else StartServer(WorldA, 6);
        var copy = OneCopy();
        Assert.Equal(WorldA.ToString("D"), (string?)copy["world"]);
        Assert.Equal(6u, (uint)copy["revision"]!);
        Assert.Empty(Missing(copy));
        Run(2);
        Assert.Contains(Lines("Info"), l => l.Contains("copied once", StringComparison.Ordinal));
        Assert.Contains(Lines("Info"), l => l.Contains("1-missing-mods", StringComparison.Ordinal));
        Assert.Empty(Lines("Warn"));  // nothing is known to be missing: no alarm
        Save();
        Save();
        Assert.Single(Copies);

        StartServer(WorldA, 8);
        NoCopy();
    }

    [Fact]
    public void Without_the_game_data_service_a_world_is_copied_once_not_at_every_start()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        var field = typeof(Content).GetField("_gd", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Content), "_gd", Pointer.Box(null, field.FieldType));
        Swap(typeof(Content), "_gdTried", true);
        Assert.True(Content.GD == null);
        StartServer(WorldA, 5);
        Assert.Equal(["chestmod:big_chest"], Missing(OneCopy()));
        Save();
        StartServer(WorldA, 6);
        NoCopy();
    }

    // ---- what a stand-in will need: written down now, read by no part of this Kiln ----

    private static readonly Guid Box = Guid.Parse("ffffffff-1111-4111-8111-111111111111");

    private static GameDataMissing.SeenPlaced Noted(Guid template) =>
        ((GameDataMissing.Record)typeof(GameDataMissing).GetField("_updated", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!)
            .Placed[template.ToString("D")];

    [Fact]
    public void The_record_notes_the_game_template_the_components_and_the_slots()
    {
        Templates.Add(new Template(Box, "chestmod.box.prop", Base: "item:Prop_Storage_24_T1_Box",
            Components: ["CurrentTransform", "InventorySetup:24", "InventorySetupOverwrite:24"]));
        Templates.Add(new Template(Chest, "chestmod.big_chest.prop", Base: "chestmod.box.prop",
            Components: ["CurrentTransform", "InventorySetup:24", "InventorySetupOverwrite:48", "CustomPlayerString"]));
        Templates.Add(new Template(Bench, "benchmod.bench.station", Mod: "benchmod", Family: "Prop", Base: "Workbench_T1", Components: ["CurrentTransform", "Crafting"]));
        Templates.Add(new Template(Gem, "gemmod.lamp.prop", Mod: "gemmod", Family: "Prop", Base: $"0x{NewContent.IdOf(Bench):x8}", Components: ["CurrentTransform"]));
        StartServer(WorldA, 4);
        Run(120);
        Save();

        var chest = Noted(Chest);
        Assert.Equal("item:Prop_Storage_24_T1_Box", chest.Root);  // through the mod's own box: the first template that is the game's
        Assert.Equal(["CurrentTransform", "InventorySetup", "InventorySetupOverwrite", "CustomPlayerString"], chest.Components);
        Assert.Equal(48, chest.Slots);                              // the overwrite is what a new chest gets
        Assert.Equal(24, Noted(Box).Slots);
        Assert.Equal("Workbench_T1", Noted(Bench).Root);
        Assert.Null(Noted(Bench).Slots);                            // no inventory
        Assert.Equal("Workbench_T1", Noted(Gem).Root);              // a base named by its 0x id
        Assert.Equal(["CurrentTransform"], Noted(Gem).Components);
    }

    [Fact]
    public void What_the_game_cannot_tell_keeps_what_was_noted_and_an_update_is_read_again()
    {
        Templates.Add(new Template(Chest, "chestmod.big_chest.prop", Components: ["CurrentTransform", "InventorySetup:24"]));
        StartServer(WorldA, 4);
        Run(120);
        Save();
        Assert.Equal(24, Noted(Chest).Slots);

        // kiln.gamedata cannot read the template at this start
        Templates[0] = Templates[0] with { Components = null };
        StartServer(WorldA, 5);
        Run(120);
        Save();
        Assert.Equal(["CurrentTransform", "InventorySetup"], Noted(Chest).Components);
        Assert.Equal(24, Noted(Chest).Slots);
        Assert.Equal("Chest_Base", Noted(Chest).Root);

        // the mod's update gives the chest more slots
        Templates[0] = Templates[0] with { Version = 2, Components = ["CurrentTransform", "InventorySetup:36"] };
        StartServer(WorldA, 6);
        Run(120);
        Save();
        Assert.Equal(36, Noted(Chest).Slots);
    }

    [Fact]
    public void An_update_while_the_game_runs_is_read_again_at_its_next_save()
    {
        Templates.Add(new Template(Chest, "chestmod.big_chest.prop", Components: ["CurrentTransform", "InventorySetup:24"]));
        StartServer(WorldA, 4);
        Run(120);
        Save();
        Assert.Equal(24, Noted(Chest).Slots);

        // a pack reload gives the chest more slots, and the same process saves again
        Templates[0] = Templates[0] with { Version = 2, Components = ["CurrentTransform", "InventorySetup:36"] };
        GameDataMissing.OnReady(reload: true);
        Run(120);
        Save();
        Assert.Equal(36, Noted(Chest).Slots);
    }

    [Fact]
    public void A_component_without_a_type_notes_no_list_at_all()
    {
        // a list without the component kiln.gamedata cannot name would be wrong for a stand-in: nothing is noted
        Templates.Add(new Template(Chest, "chestmod.big_chest.prop", Components: ["CurrentTransform", "", "InventorySetup:24"]));
        StartServer(WorldA, 4);
        Run(120);
        Save();
        Assert.Null(Noted(Chest).Components);
        Assert.Null(Noted(Chest).Slots);
        Assert.Equal("Chest_Base", Noted(Chest).Root);
    }

    [Fact]
    public void A_chain_that_goes_round_or_names_itself_has_no_root()
    {
        GameDataDefinition Def(Guid g, string name, string @base) =>
            new(GameDataSection.Templates, g, NewContent.IdOf(g), name, @base, "registered", "mod:m", "m", false, null, [], "{}");
        var a = Def(Chest, "m.a.prop", "m.b.prop");
        var b = Def(Bench, "m.b.prop", Chest.ToString("D"));
        var self = Def(Box, "m.self.prop", "M.SELF.PROP");
        var deep = Enumerable.Range(0, 10).Select(i => Def(Guid.NewGuid(), $"m.d{i}.prop", $"m.d{i + 1}.prop")).ToList();
        IReadOnlyList<GameDataDefinition> defs = [a, b, self, .. deep];
        Assert.Null(GameDataMissing.RootOf(a, defs));
        Assert.Null(GameDataMissing.RootOf(self, defs));
        Assert.Null(GameDataMissing.RootOf(deep[0], defs));        // more than kiln.gamedata follows
        Assert.Equal("m.d10.prop", GameDataMissing.RootOf(deep[3], defs));
    }

    // What 0.2.0-dev.33.22 (no Placed) and 0.2.0-dev.33.23 without these fields keep of the record: the Saves store's options.
    private sealed class OldRecord
    {
        public int Format { get; set; }
        public Dictionary<string, JsonElement> Clones { get; set; } = new();
    }

    private sealed class FirstRecord
    {
        public int Format { get; set; }
        public Dictionary<string, FirstPlaced> Placed { get; set; } = new();
        public uint PlacedAt { get; set; }
    }

    private sealed class FirstPlaced
    {
        public string Name { get; set; } = "";
        public string Base { get; set; } = "";
        public string? Mod { get; set; }
        public string Family { get; set; } = "";
    }

    [Fact]
    public void An_older_Kiln_reads_the_record_and_this_one_reads_theirs()
    {
        Templates.Add(new Template(Chest, "chestmod.big_chest.prop", Components: ["CurrentTransform", "InventorySetup:24"]));
        StartServer(WorldA, 4);
        Run(120);
        Save();
        var options = new JsonSerializerOptions { IncludeFields = true, WriteIndented = false };
        var rec = (GameDataMissing.Record)typeof(GameDataMissing).GetField("_updated", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var json = JsonSerializer.Serialize(rec, options);
        Assert.Contains("\"Components\":[\"CurrentTransform\",\"InventorySetup\"]", json, StringComparison.Ordinal);

        Assert.Equal(1, JsonSerializer.Deserialize<OldRecord>(json, options)!.Format);
        var first = JsonSerializer.Deserialize<FirstRecord>(json, options)!;
        Assert.Equal(5u, first.PlacedAt);
        Assert.Equal("chestmod.big_chest.prop", first.Placed[Chest.ToString("D")].Name);

        // what such a Kiln writes back reads here, with nothing noted yet
        var back = JsonSerializer.Deserialize<GameDataMissing.Record>(JsonSerializer.Serialize(first, options), options)!;
        var seen = back.Placed[Chest.ToString("D")];
        Assert.Null(seen.Root);
        Assert.Null(seen.Components);
        Assert.Null(seen.Slots);
    }

    [Fact]
    public void Noting_it_changes_nothing_of_what_is_copied_and_when()
    {
        Templates.Add(new Template(Chest, "big_chest", Components: ["CurrentTransform", "InventorySetup:24"]));
        StartServer(WorldA, 4);
        Run(120);
        Save();
        Assert.Empty(Copies);

        Templates.Clear();
        StartServer(WorldA, 5);
        Assert.Equal(["chestmod:big_chest"], Missing(OneCopy()));
        Save();
        StartServer(WorldA, 6);
        NoCopy();
    }

    // The record as a Kiln before 0.2.0-dev.33.23 keeps it: Kiln.Content's handler for the save is off from here.
    private static void ForgetTemplates()
    {
        const BindingFlags Any = BindingFlags.Static | BindingFlags.NonPublic;
        var rec = (GameDataMissing.Record)typeof(GameDataMissing).GetField("_updated", Any)!.GetValue(null)!;
        ((EventSubscription)typeof(GameDataMissing).GetField("_onSaving", Any)!.GetValue(null)!).Dispose();
        rec.Placed.Clear();
        rec.PlacedAt = 0;
    }

    [Fact]
    public void A_brand_new_world_is_not_judged_by_the_last_one()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        StartServer(WorldB, 0);
        NoCopy();
        Save();
        Save();
        Assert.Empty(Copies);
    }

    [Fact]
    public void A_load_that_never_ends_makes_no_copy_and_the_next_start_is_judged_by_itself()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        StartServer(WorldA, 5, loads: false);
        NoCopy();
        StartServer(WorldA, 5);
        Assert.Equal(["chestmod:big_chest"], Missing(OneCopy()));
    }

    // ---- a world hosted in the game client ----

    [Fact]
    public void Hosted_the_record_opens_only_with_the_load_and_the_copy_is_made_then()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        StartClient();
        Run(200);
        Host(WorldA, 5, loads: false);
        Assert.False(Saves.WorldDataReady);
        Assert.Empty(Copies);
        _state = 2;
        Loaded(WorldA, 5);
        var copy = OneCopy();
        Assert.Equal(WorldA.ToString("D"), (string?)copy["world"]);
        Assert.Equal(["chestmod:big_chest"], Missing(copy));
        Save();
        Assert.Single(Copies);
    }

    /// <summary>World <paramref name="world"/>, saved once with those items of mods in it.</summary>
    private static void WorldWithItems(Guid world, uint revision, params Item[] items)
    {
        Items.Clear();
        Items.AddRange(items);
        StartServer(world, revision);
        Run(120);
        Save();
        Items.Clear();
    }

    private static readonly Item StarGem = new(Gem, "star_gem", Mod: "gemmod");

    [Fact]
    public void Hosted_item_stand_ins_are_registered_before_the_world_is_read()
    {
        WorldWithItems(WorldA, 4, StarGem);

        // a dedicated server has the stand-in in place before the game reads the chests: nothing is lost
        StartServer(WorldA, 5);
        NoCopy();
        Save();
        // and it keeps them from save to save
        StartServer(WorldA, 6);
        NoCopy();

        // a hosted world's record opens only after the game has read it: the client has the stand-in from the world's file
        // already in its menu
        StartClient();
        Assert.Equal(0u, Assert.Single(Defined, d => d.Guid == Gem).State);
        Host(WorldA, 6);
        Assert.Single(Defined);  // not made a second time
        NoCopy();
        Save();
        Leave();
        Host(WorldA, 7);
        NoCopy();
    }

    [Fact]
    public void Hosted_world_that_arrived_after_the_menu_gets_its_stand_ins_as_it_comes_up()
    {
        WorldWithItems(WorldA, 4, StarGem);
        var folder = Path.Combine(_dataDir, WorldA.ToString("D"));
        Directory.Move(folder, folder + ".away");
        StartClient();
        Assert.Empty(Defined);
        Directory.Move(folder + ".away", folder);  // a cloud save, a copied world: its Kiln data is there by now
        Host(WorldA, 5);
        Assert.Equal(1u, Assert.Single(Defined).State);
        NoCopy();
    }

    [Theory]
    [InlineData(false)]  // loaded in the menu
    [InlineData(true)]   // a server-side mod: it loads when this client hosts
    public void Hosted_the_menu_leaves_the_items_of_mods_that_are_here_to_them(bool waiting)
    {
        WorldWithItems(WorldA, 4, StarGem, new Item(ChestItem, "chest_item"));
        ModsBackend.Current = waiting ? new LoadedMods(ModState.Skipped, HostedReasons.Waiting, "gemmod") : new LoadedMods("gemmod");
        StartClient();
        Assert.Equal(ChestItem, Assert.Single(Defined).Guid);  // chestmod is switched off; gemmod brings its own
        Host(WorldA, 5);
        // gemmod did not make its gem: it gets its stand-in as the world comes up
        Assert.Equal(1u, Assert.Single(Defined, d => d.Guid == Gem).State);
        NoCopy();
    }

    [Fact]
    public void Hosted_two_worlds_that_differ_give_the_later_definition_as_it_is()
    {
        WorldWithItems(WorldA, 4, StarGem with { Definition = """{"base":"Old_Base","fields":{"maxStackSize":500}}""" });
        WorldWithItems(WorldB, 2, StarGem with { Definition = """{"base":"New_Base","fields":{"maxStackSize":50}}""" });
        StartClient();
        var made = Assert.Single(Defined).Json;
        Assert.Equal("New_Base", (string?)made["base"]);
        // not the 500 of the other world: two stacks put together would be above the mod's limit, and cut when the mod is back
        // (WorldA's own stacks stay whole all the same: kiln.content's stack guard is on with a stand-in, lateref_test.cpp)
        Assert.Equal(50, (int)made["fields"]!["maxStackSize"]!);
    }

    [Fact]
    public void Hosted_record_that_cannot_be_read_is_a_warning_and_the_other_worlds_still_count()
    {
        WorldWithItems(WorldA, 4, StarGem);
        var broken = Directory.CreateDirectory(Path.Combine(_dataDir, WorldB.ToString("D"), "manifests")).FullName;
        File.WriteAllText(Path.Combine(broken, "0000000002-1002.json"), "{ not json");
        StartClient();
        Assert.Equal(Gem, Assert.Single(Defined).Guid);
        Assert.Single(AllLines(), l => l.StartsWith("Warn", StringComparison.Ordinal) && l.Contains($"world {WorldB:D}: its Kiln data cannot be read", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("registered")]
    [InlineData("pending")]
    public void A_refused_item_is_already_left_out_before_the_first_export(string state)
    {
        WorldWithItems(WorldA, 4, StarGem);
        Items.Add(Refused(StarGem));
        _standInState = state;
        StartServer(WorldA, 5, loads: false);
        Assert.Single(StandIns(Gem));
        Assert.True(StandInItems.Has(NewContent.IdOf(Gem)));
    }

    [Fact]
    public void A_stand_in_is_known_as_one_from_the_moment_it_is_made()
    {
        StandInItems.Set([]);
        WorldWithItems(WorldA, 4, StarGem);
        StartServer(WorldA, 5, loads: false);
        Assert.True(StandInItems.Has(NewContent.Definitions().Single(d => d.Guid == Gem).Id));
        StandInItems.Set([]);
    }

    [Fact]
    public void Hosted_stand_in_the_registry_did_not_take_counts_as_lost()
    {
        WorldWithItems(WorldA, 4, StarGem);
        StartClient();
        _standInState = "error";
        Host(WorldA, 5);
        Assert.Equal(["gemmod:star_gem"], Missing(OneCopy()));
    }

    [Fact]
    public void A_joined_server_s_item_takes_the_place_of_a_local_stand_in()
    {
        WorldWithItems(WorldA, 4, StarGem);
        Backend.Features.Add("content.new");
        StartClient();
        Assert.Single(Defined);
        var row = new JsonObject
        {
            ["kind"] = "item",
            ["definition"] = new JsonObject { ["guid"] = Gem.ToString("D"), ["name"] = "star_gem", ["base"] = "Base_Item" },
        };
        var result = ContentSync.DefineFromServer(new JsonObject { ["@definitions"] = new JsonArray(row) });
        Assert.Empty(result.Errors);
        Assert.Equal((1, 0), (result.Defined, result.Local));
        Assert.Equal(2, Defined.Count);
    }

    [Fact]
    public void Hosted_after_a_server_that_has_the_item_gets_its_stand_in_back()
    {
        WorldWithItems(WorldA, 4, StarGem);
        Backend.Features.Add("content.new");
        StartClient();
        ContentSync.DefineFromServer(new JsonObject
        {
            ["@definitions"] = new JsonArray(new JsonObject
            {
                ["kind"] = "item",
                ["definition"] = new JsonObject { ["guid"] = Gem.ToString("D"), ["name"] = "star_gem", ["base"] = "Base_Item" },
            }),
        });
        Assert.Null(Defined[^1].Json["placeholder"]);
        ContentSync.DefineFromServer([]);  // the player leaves: the server's definitions go
        Assert.Equal([Gem], Orphans);
        Host(WorldA, 5);
        Assert.NotNull(Defined[^1].Json["placeholder"]);
        Assert.Equal((3, 1u), (Defined.Count, Defined[^1].State));
        NoCopy();
    }

    [Fact]
    public void Hosted_at_once_every_item_has_one_stand_in_in_time()
    {
        // whether the menu had read the worlds, was in the middle of its stand-ins or had not begun
        WorldWithItems(WorldA, 4, [.. Enumerable.Range(0, 400).Select(i => new Item(Guid.Parse($"44444444-1111-4333-8444-{i:D12}"), $"item_{i}", "gonemod"))]);
        StartClient(settled: false);
        Host(WorldA, 5);
        Assert.True(MissingContent.MenuDone);
        Assert.Equal(400, Defined.Count);
        Assert.Equal(400, Defined.Select(d => d.Guid).Distinct().Count());
        Assert.All(Defined, d => Assert.True(d.State < 2));
        NoCopy();
    }

    [Fact]
    public void Hosted_joiners_are_not_sent_the_stand_ins_only_other_worlds_need()
    {
        WorldWithItems(WorldA, 4, StarGem);
        WorldWithItems(WorldB, 2, new Item(ChestItem, "chest_item"));
        StartClient();
        Host(WorldA, 5);
        var defs = NewContent.Definitions();
        Assert.True(MissingContent.ForThisWorld(defs.Single(d => d.Guid == Gem)));
        Assert.False(MissingContent.ForThisWorld(defs.Single(d => d.Guid == ChestItem)));
    }

    [Fact]
    public void Hosted_late_stand_ins_do_not_leak_into_another_hosted_world()
    {
        WorldWithItems(WorldA, 4, new Item(Arrow, "sword"));
        WorldWithItems(WorldB, 2, StarGem);
        var folder = Path.Combine(_dataDir, WorldA.ToString("D"));
        Directory.Move(folder, folder + ".away");
        StartClient();
        Host(WorldA, 5, loads: false);
        Directory.Move(folder + ".away", folder);  // its Kiln data is there only now: the stand-in comes with the load
        _state = 2;
        Loaded(WorldA, 5);
        Run(120);
        Assert.True(Sent(Arrow));
        Leave();

        Host(WorldB, 3);
        Assert.True(Sent(Gem));
        Assert.False(Sent(Arrow));
        Leave();

        Host(WorldA, 5);  // its own world again
        Assert.True(Sent(Arrow));
        Assert.False(Sent(Gem));
    }

    [Fact]
    public void Hosted_brand_new_world_does_not_take_earlier_worlds_stand_ins_as_its_own()
    {
        WorldWithItems(WorldA, 4, StarGem);
        StartClient();
        Host(WorldA, 5);
        Leave();

        Host(WorldB, 0);
        Assert.False(Sent(Gem));
        Run(120);
        Save();  // the first save gives the world its id and its record
        Run(120);
        Assert.False(Sent(Gem));
        Leave();

        Host(WorldA, 5);
        Assert.True(Sent(Gem));
    }

    /// <summary>A joined player is sent the item's definition.</summary>
    private static bool Sent(Guid item) => MissingContent.ForThisWorld(NewContent.Definitions().Single(d => d.Guid == item));

    [Fact]
    public void An_item_that_gets_no_stand_in_counts_on_a_dedicated_server_too()
    {
        Items.Add(new Item(Gem, "star_gem", Mod: "gemmod"));
        StartServer(WorldA, 4);
        Run(120);
        Save();
        Items.Clear();
        _itemDefineRc = ContentNative.InvalidArgument;
        StartServer(WorldA, 5);
        Assert.Equal(["gemmod:star_gem"], Missing(OneCopy()));
    }

    [Fact]
    public void Hosted_second_world_of_the_session_is_judged_by_its_own_record()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        StartServer(WorldB, 2);
        Run(120);
        Save();

        StartClient();
        Host(WorldA, 5);
        Assert.Equal(WorldA.ToString("D"), (string?)OneCopy()["world"]);
        Leave();
        Host(WorldB, 3);
        Run(120);
        Save();
        Assert.Single(Copies);  // world A's
        Leave();

        // a brand-new world after it
        Host(WorldB, 0);
        Run(120);
        Assert.Single(Copies);
        Leave();

        // and A again, which was not saved meanwhile
        Host(WorldA, 5);
        Assert.True(GameDataMissing.CopyOfLoadedWorld!.Wait(TimeSpan.FromSeconds(20)));
        Assert.Equal(2, Copies.Count);
        Assert.Equal(WorldA.ToString("D"), (string?)Copies[1]["world"]);
    }

    [Fact]
    public void Hosted_load_that_is_cancelled_leaves_nothing_behind_for_the_next_world()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        StartServer(WorldB, 2);
        Run(120);
        Save();

        StartClient();
        Host(WorldA, 5, loads: false);
        Leave();
        Assert.Empty(Copies);
        Host(WorldB, 3);
        NoCopy();
    }

    [Fact]
    public void Hosted_world_Kiln_cannot_tell_is_handed_over_by_its_file()
    {
        StartClient();
        _world = Guid.Empty;
        (_session, _state) = (2, 2);  // it runs, and no load with its name came
        Run(40);
        Assert.Empty(Copies);
        _answer = """{"outcome":"nothing"}""";
        var copy = OneCopy(StepUntilACopy(100));  // taken when asked: once its end is told, it is forgotten
        Assert.Equal("", (string?)copy["world"]);
        Assert.Equal(_worldFile, (string?)copy["file"]);
        Assert.True((bool?)copy["unknown"]);  // the same at every start of this world: the first such copy is kept like a loss
        Run(300);
        Assert.Single(Copies);
        Assert.Contains(Lines("Info"), l => l.Contains("Kiln has no record of things from mods in its last save, so no copy is made", StringComparison.Ordinal));
    }

    [Fact]
    public void Hosted_world_without_a_name_or_a_file_is_said_not_to_be_copied()
    {
        _worldFile = null;
        StartClient();
        (_session, _state) = (2, 2);
        Run(300);
        Assert.Empty(Copies);
        Assert.Single(Lines("Error"), l => l.Contains("NOT copied", StringComparison.Ordinal));
        Assert.DoesNotContain(Lines("Warn"), l => l.Contains("NOT copied", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void The_line_about_item_stand_ins_promises_nothing_about_placed_things(bool hosted, bool places)
    {
        var definition = places ? $$$"""{"base":"Base_Item","refs":{"equipment.placedEntity":"{{{Chest:D}}}"},"displayName":"Big Chest"}""" : """{"base":"Base_Item"}""";
        Items.Add(new Item(ChestItem, "big_chest_item", Definition: definition));
        WorldWithTheChest(WorldA);
        Templates.Clear();
        Items.Clear();
        if (hosted) StartClient();
        if (hosted) Host(WorldA, 5);
        else StartServer(WorldA, 5);
        var line = Assert.Single(AllLines(), l => l.Contains("missing content: 1 item(s)", StringComparison.Ordinal));
        Assert.Contains("stacks of them in bags and chests stay", line, StringComparison.Ordinal);
        Assert.DoesNotContain("are gone", line, StringComparison.Ordinal);  // read from the game's code, not seen in a hosted game
        Assert.Equal(places, line.Contains("What was placed in the world from Big Chest has no stand-in and does not stay", StringComparison.Ordinal));
        OneCopy();
    }

    // ---- the copy and the first save ----

    [Fact]
    public void The_first_save_waits_for_the_copy()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        _disk = new ManualResetEventSlim(false);
        StartServer(WorldA, 5);
        Run(10);
        Assert.False(GameDataMissing.CopyOfLoadedWorld!.IsCompleted);  // the load and the steps after it did not wait
        using var later = new Timer(_ => _disk.Set(), null, 200, Timeout.Infinite);
        Save();
        Assert.True(GameDataMissing.CopyOfLoadedWorld!.IsCompleted);
        Assert.Contains(Lines("Info"), l => l.Contains("waited", StringComparison.Ordinal));
        Assert.Contains(Lines("Warn"), l => l.Contains("1-missing-mods", StringComparison.Ordinal));
    }

    [Fact]
    public void A_disk_that_does_not_answer_holds_the_save_for_a_bounded_time()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        _disk = new ManualResetEventSlim(false);
        StartServer(WorldA, 5);
        GameDataMissing.SaveWaitLimit = TimeSpan.FromMilliseconds(100);
        Save();
        Assert.Contains(Lines("Error"), l => l.Contains("is not finished", StringComparison.Ordinal));
        // the core compares the file again at the end: what it then answers is told
        _answer = """{"outcome":"failed","reason":"the world was saved meanwhile"}""";
        _disk.Set();
        Assert.True(GameDataMissing.CopyOfLoadedWorld!.Wait(TimeSpan.FromSeconds(20)));
        Run(2);
        Assert.Contains(Lines("Error"), l => l.Contains("NOT copied (the world was saved meanwhile)", StringComparison.Ordinal));
        Assert.DoesNotContain(Lines("Warn"), l => l.Contains("the copy of world", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"outcome":"no-room","reason":"1.2 GiB free"}""", "1.2 GiB free")]
    [InlineData("""{"outcome":"off"}""", "new_build_backup.enabled is false")]
    public void A_copy_that_was_not_made_is_said_once(string answer, string why)
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        _answer = answer;
        StartServer(WorldA, 5);
        OneCopy();
        Run(100);
        Save();
        var line = Assert.Single(Lines("Error"));
        Assert.Contains("NOT copied", line, StringComparison.Ordinal);
        Assert.Contains(why, line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_core_that_cannot_copy_is_said()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        ((GameDataMissing.CopyTable*)Backend.Tables[GameDataMissing.CopyTable.Service])->Size = 16;  // the table before 0.2.0-dev.33.23
        StartServer(WorldA, 5);
        Assert.True(GameDataMissing.CopyOfLoadedWorld!.Wait(TimeSpan.FromSeconds(20)));
        Run(2);
        Assert.Empty(Copies);
        Assert.Contains("NOT copied", Assert.Single(Lines("Error")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_copy_that_does_not_end_holds_the_first_save_only()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        _disk = new ManualResetEventSlim(false);
        StartServer(WorldA, 5);
        GameDataMissing.SaveWaitLimit = TimeSpan.FromMilliseconds(200);
        Save();
        Run(30);
        Save();
        Save();
        Assert.Single(Lines("Error"), l => l.Contains("is not finished", StringComparison.Ordinal));
        _disk.Set();
        Assert.True(GameDataMissing.CopyOfLoadedWorld!.Wait(TimeSpan.FromSeconds(20)));
    }

    // ---- what the record keeps, and what Kiln cannot tell ----

    [Fact]
    public void A_block_refused_on_a_reload_while_the_game_keeps_it_stays_in_the_record()
    {
        WorldWithTheChest(WorldA);
        StartServer(WorldA, 5);
        NoCopy();
        // a pack reload refuses the chest's new definition; the game keeps the template it registered before, and the chests
        Templates[0] = Templates[0] with { State = "error", GameHas = true };
        GameDataMissing.OnReady(reload: true);
        Run(120);
        Save();
        // the next start has not got it at all
        Templates.Clear();
        StartServer(WorldA, 6);
        Assert.Equal(["chestmod:big_chest"], Missing(OneCopy()));
    }

    [Fact]
    public void An_error_while_comparing_copies_the_world_all_the_same()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        Spawn.TemplateOverride = _ => throw new ArgumentException("the template list cannot be read");
        StartServer(WorldA, 5);
        var copy = OneCopy();
        Assert.Equal(5u, (uint)copy["revision"]!);
        Assert.True((bool?)copy["unknown"]);  // the core keeps the first of these like a loss: it may repeat at every start
        Run(2);
        Assert.Contains(Lines("Error"), l => l.Contains("the template list cannot be read", StringComparison.Ordinal) &&
                                             l.Contains("is copied", StringComparison.Ordinal));
        Assert.Contains(Lines("Info"), l => l.Contains("1-missing-mods", StringComparison.Ordinal));
        Save();
        Assert.Single(Copies);
    }

    [Fact]
    public void A_world_Kiln_has_no_record_of_is_said_not_to_be_checked()
    {
        Templates.Add(new Template(Chest, "big_chest"));
        StartServer(WorldA, 5);  // saved before, never with this Kiln: no record of it at all
        NoCopy();
        Assert.Contains(Lines("Info"), l => l.Contains("no record", StringComparison.Ordinal) && l.Contains("makes no copy", StringComparison.Ordinal));
        Save();

        // saved without this Kiln since its last record (another game folder, or no Kiln): what that record names is all there
        StartServer(WorldA, 8);
        NoCopy();
        Assert.Contains(Lines("Info"), l => l.Contains("saved without this Kiln", StringComparison.Ordinal) &&
                                            l.Contains("makes no copy", StringComparison.Ordinal));
        Assert.DoesNotContain(AllLines(), l => l.Contains("NOT copied", StringComparison.Ordinal));  // said only of a copy that failed, as an error
    }

    [Fact]
    public void The_copy_once_after_an_update_that_fails_is_said_as_an_error()
    {
        WorldWithTheChest(WorldA);
        ForgetTemplates();
        Save();
        _answer = """{"outcome":"no-room","reason":"1.2 GiB free"}""";
        StartServer(WorldA, 6);
        Assert.NotEqual(true, (bool?)OneCopy()["unknown"]);  // nothing is known to be missing, and nothing failed to be read
        Run(2);
        Assert.Contains("NOT copied (1.2 GiB free)", Assert.Single(Lines("Error")), StringComparison.Ordinal);
        Assert.DoesNotContain(Lines("Warn"), l => l.Contains("NOT copied", StringComparison.Ordinal));
    }

    [Fact]
    public void A_save_before_Kiln_can_read_the_record_copies_the_world_and_says_nothing_is_known()
    {
        WorldWithTheChest(WorldA);
        Templates.Clear();
        StartClient();
        Host(WorldA, 5, loads: false);
        Assert.False(Saves.WorldDataReady);
        Save();
        var copy = OneCopy();
        Assert.Empty(Missing(copy));
        Assert.True((bool?)copy["unknown"]);
        Assert.Contains(Lines("Warn"), l => l.Contains("cannot be read", StringComparison.Ordinal));
    }

    [Fact]
    public void A_world_Kiln_cannot_judge_whose_save_had_nothing_from_mods_needs_no_copy()
    {
        StartClient();
        Host(WorldA, 5, loads: false);
        _answer = """{"outcome":"nothing"}""";  // the core: Kiln's record of that save holds nothing from mods (no mods, say)
        Save();
        Assert.True((bool?)OneCopy()["unknown"]);
        Assert.Contains(Lines("Warn"), l => l.Contains("cannot be read", StringComparison.Ordinal) &&
                                            l.Contains("if Kiln's record of its last save holds things from mods", StringComparison.Ordinal));
        Assert.Contains(Lines("Info"), l => l.Contains("Kiln has no record of things from mods in its last save, so no copy is made", StringComparison.Ordinal));
        // it says what Kiln knows: not that the save held nothing from mods (the core answers the same with no record of that save)
        Assert.DoesNotContain(AllLines(), l => l.Contains("saved with nothing from mods", StringComparison.Ordinal));
        Assert.Empty(Lines("Error"));
        Assert.DoesNotContain(AllLines(), l => l.Contains("NOT copied", StringComparison.Ordinal));
    }

    [Fact]
    public void A_name_written_on_two_lines_stays_on_the_one_line_the_Doctor_reads()
    {
        Assert.Equal("Big Chest", GameDataMissing.Friendly("Big\nChest", "chestmod", "chestmod.big_chest.prop"));
        Assert.Equal("Big Chest", GameDataMissing.Friendly(" Big\r\n\tChest\u0001 ", null, "big_chest"));
        Assert.Equal("big_chest", GameDataMissing.Friendly("\n\u0001", "chestmod", "chestmod.big_chest.prop"));
        Assert.Equal("Truhe 🧰", GameDataMissing.Friendly("Truhe 🧰", "chestmod", "x"));
    }

    [Fact]
    public void Hosted_the_first_save_waits_for_the_copy_of_a_world_whose_chests_lost_items()
    {
        WorldWithItems(WorldA, 4, StarGem);
        _itemDefineRc = ContentNative.InvalidArgument;  // no stand-in for it, in the menu or later
        StartClient();
        _disk = new ManualResetEventSlim(false);
        Host(WorldA, 5);
        Run(10);
        Assert.False(GameDataMissing.CopyOfLoadedWorld!.IsCompleted);
        using var later = new Timer(_ => _disk.Set(), null, 200, Timeout.Infinite);
        Save();
        Assert.True(GameDataMissing.CopyOfLoadedWorld!.IsCompleted);
        Assert.Equal(["gemmod:star_gem"], Missing(Assert.Single(Copies)));
        Assert.Equal(_worldFile, (string?)Copies[0]["file"]);
        Assert.Equal(5u, (uint)Copies[0]["revision"]!);
    }

    // ---- a runtime template kiln.spawn does not know yet ----

    private static bool HasNoted(Guid template) =>
        ((GameDataMissing.Record?)typeof(GameDataMissing).GetField("_updated", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null))
            ?.Placed.ContainsKey(template.ToString("D")) == true;

    private static void Save(SaveReason reason)
    {
        var next = _revision + 1;
        Events.Post(new WorldSavingEvent(reason, next, SavesRuntime.WorldId ?? _world.ToString("D"), _worldFile, true, _step));
        SavesRuntime.Store.AdoptWorld(_world.ToString("D"));
        SavesRuntime.Store.Stage(next, reason, late: false);
        (_revision, _unix) = (next, 1000 + next);
        SavesRuntime.Store.Commit(next, _unix, reason);
        SavesRuntime.Store.Writer.Drain("a test's save");
    }

    [Fact]
    public void A_never_saved_template_unknown_at_first_is_not_written_and_does_not_trigger_a_backup()
    {
        StartServer(WorldA, 4);
        // Runtime DoNotSave clone defined while kiln.spawn's template list has not refreshed yet (GameHas: false).
        Templates.Add(new Template(Arrow, "runtime_fx", Family: "Projectile", NeverSaved: true, GameHas: false));
        GameDataMissing.MarkDirty();
        Run(600);  // past 5 ticks while kiln.spawn still does not know it
        Assert.False(HasNoted(Arrow));

        // kiln.spawn's template list refreshes and now knows the template is DoNotSave.
        Templates[0] = Templates[0] with { GameHas = true };
        Run(100);
        Assert.False(HasNoted(Arrow));
        Save();

        // Next start before the mod defines the runtime clone again: no warning, no backup.
        Templates.Clear();
        StartServer(WorldA, 5);
        NoCopy();
        Assert.Empty(Lines("Warn"));
    }

    [Fact]
    public void A_template_saved_while_unsure_leaves_the_record_once_known_never_saved()
    {
        StartServer(WorldA, 4);
        Templates.Add(new Template(Arrow, "runtime_fx", Family: "Projectile", NeverSaved: true, GameHas: false));
        GameDataMissing.MarkDirty();
        Run(120);
        Assert.False(HasNoted(Arrow));

        // The world saves in the seconds before kiln.spawn knows the template: written conservatively.
        Save();
        Assert.True(HasNoted(Arrow));

        // Later in the same session, past the initial tries, kiln.spawn learns it is DoNotSave: it leaves the record.
        Run(600);
        Assert.True(HasNoted(Arrow));
        Templates[0] = Templates[0] with { GameHas = true };
        Run(100);
        Assert.False(HasNoted(Arrow));
        Save();

        Templates.Clear();
        StartServer(WorldA, 6);
        NoCopy();
        Assert.Empty(Lines("Warn"));
    }

    [Theory]
    [InlineData(SaveReason.Autosave, true)]
    [InlineData(SaveReason.Shutdown, true)]
    [InlineData(SaveReason.Shutdown, false)]
    public void A_saved_template_is_recorded_even_when_saved_or_shutdown_before_spawn_knows_it(SaveReason reason, bool ticked)
    {
        StartServer(WorldA, 4);
        Templates.Add(new Template(Chest, "runtime_chest", Family: "Container", NeverSaved: false, GameHas: false));
        GameDataMissing.MarkDirty();
        if (ticked)
        {
            Run(120);
            Assert.False(HasNoted(Chest));
        }

        Save(reason);
        Assert.True(HasNoted(Chest));

        Templates.Clear();
        StartServer(WorldA, 5);
        Assert.Equal(["chestmod:runtime_chest"], Missing(OneCopy()));
    }

    [Fact]
    public void RecordSaved_rechecks_an_unchanged_record_when_templates_were_unsure()
    {
        // Burn through more than 5 unsure ticks early in the session with another template.
        Templates.Add(new Template(Bench, "mystery_prop", Family: "", NeverSaved: null));
        StartServer(WorldA, 4);
        Run(700);

        // Now a mod defines a runtime DoNotSave template; kiln.spawn does not know it during the tick.
        Templates.Add(new Template(Arrow, "runtime_fx", Family: "Projectile", NeverSaved: true, GameHas: false));
        GameDataMissing.MarkDirty();
        Run(120);
        Assert.False(HasNoted(Arrow));

        // kiln.spawn learns it is DoNotSave right before a save, with no tick in between.
        Templates[1] = Templates[1] with { GameHas = true };
        Save();
        Assert.False(HasNoted(Arrow));
        Assert.True(HasNoted(Bench));

        Templates.RemoveAt(1);  // runtime_fx absent on next load; mystery_prop still there
        StartServer(WorldA, 5);
        NoCopy();
    }

    [Fact]
    public void An_unsure_template_is_rechecked_past_the_spawn_refresh_cooldown_even_without_a_count_change()
    {
        Spawn.TemplateCountOverride = () => 100;  // constant count: nothing else refreshed kiln.spawn
        StartServer(WorldA, 4);
        GameDataMissing.UnsureCooldownMs = 20;
        Templates.Add(new Template(Arrow, "runtime_fx", Family: "Projectile", NeverSaved: true, GameHas: false));
        GameDataMissing.MarkDirty();
        Run(120);
        Save();  // saved while unsure -> conservatively in the record
        Assert.True(HasNoted(Arrow));

        // Exhaust the 5 quick tries before the cooldown window has elapsed, then wait past the cooldown.
        Run(600);
        Assert.True(HasNoted(Arrow));
        Thread.Sleep(35);
        Templates[0] = Templates[0] with { GameHas = true };
        Run(100);
        Assert.False(HasNoted(Arrow));  // re-asked past the cooldown and removed from the record
    }

    [Fact]
    public void A_transient_definitions_failure_during_save_still_records_deferred_unsure_templates()
    {
        StartServer(WorldA, 4);
        Templates.Add(new Template(Chest, "runtime_chest", Family: "Container", NeverSaved: false, GameHas: false));
        GameDataMissing.MarkDirty();
        Run(120);
        Assert.False(HasNoted(Chest));

        _templatesRc = ContentNative.Unavailable;
        Save();
        _templatesRc = ContentNative.Ok;
        Assert.True(HasNoted(Chest));

        Templates.Clear();
        StartServer(WorldA, 5);
        Assert.Equal(["chestmod:runtime_chest"], Missing(OneCopy()));
    }

    // ---- the fakes ----

    private static int Text(string text, byte* buf, nuint cap, nuint* len)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        *len = (nuint)bytes.Length;
        if (cap <= *len) return ContentNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buf, (int)cap));
        buf[bytes.Length] = 0;
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeCopyWorld(NativeStr request, byte* buf, nuint cap, nuint* len)
    {
        var q = (JsonObject)JsonNode.Parse(request.ToString())!;
        _disk?.Wait(TimeSpan.FromSeconds(30));
        lock (Asked) Asked.Add(q);  // a pool thread
        return _copyRc != ContentNative.Ok ? _copyRc : Text(_answer, buf, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeContentStatus(ContentNative.Status* s)
    {
        s->Size = (uint)sizeof(ContentNative.Status);
        s->Ready = _contentReady ? (byte)1 : (byte)0;
        s->Generation = 1;
        s->Packs = 1;
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSubscribeReady(ulong owner, delegate* unmanaged[Cdecl]<ulong, uint, void*, void> fn, void* user, ulong* handle)
    {
        if (handle != null) *handle = 1;
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLabelOwner(ulong owner, NativeStr label) => ContentNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeApplyJson(ulong owner, NativeStr doc, NativeStr src, byte* report, nuint cap, nuint* len)
    {
        var errors = new JsonArray();
        foreach (var section in (string[])["perks", "buffs"])
            foreach (var standIn in JsonNode.Parse(doc.ToString())![section]?["add"]?.AsArray() ?? [])
                if (Clones.Any(c => c.Guid == Guid.Parse((string)standIn!["guid"]!) && (c.Refused is null || c.Made))) continue;
                else if (_cloneStandInRefusal is { } why) errors.Add($"{section}.add {(string)standIn!["name"]!}: {why}");
                else CloneStandIns.Add((section, (JsonObject)standIn!.DeepClone()));
        return Text(new JsonObject { ["applied"] = 1, ["errors"] = errors }.ToJsonString(), report, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeUndefineOwner(ulong owner)
    {
        var n = 0u;
        for (var i = 0; i < Defined.Count; i++)
            if (DefinedBy[i] == owner && Defined.FindLastIndex(d => d.Guid == Defined[i].Guid) == i && Orphans.Add(Defined[i].Guid)) n++;
        return n;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeItemDefine(ulong owner, uint kind, NativeStr json, byte* report, nuint cap, nuint* len)
    {
        if (_itemDefineRc == ContentNative.Ok && JsonNode.Parse(json.ToString()) is JsonObject made)
        {
            Defined.Add((Guid.Parse((string)made["guid"]!), _state, made));
            DefinedBy.Add(owner);
            Orphans.Remove(Defined[^1].Guid);
            if (Bad(made))
            {
                Text("{\"state\":\"placeholder\",\"id\":\"0x00000001\",\"warning\":\"refused as well\"}", report, cap, len);
                return ContentNative.Ok;
            }
        }
        var id = _itemDefineRc == ContentNative.Ok && Defined.Count > 0 ? NewContent.IdOf(Defined[^1].Guid) : 0;
        Text(_itemDefineRc == ContentNative.Ok ? $"{{\"state\":\"registered\",\"id\":\"0x{id:x8}\"}}" : "{\"error\":\"no such base\"}", report, cap, len);
        return _itemDefineRc;
    }

    private static bool Bad(JsonObject definition) => _bad is not null && definition.ToJsonString().Contains(_bad, StringComparison.Ordinal);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeItems(byte* buf, nuint cap, nuint* len)
    {
        // a refused item's entry is its stand-in's, once a world took that (newcontent.cpp's listed_def), with the item's own reason
        static object Entry(Item i, JsonObject? standIn)
        {
            if (_standInState == "pending") standIn = null;  // listed_def still shows the refused definition
            var there = i.Refused is null || i.Runs || standIn is not null;
            return new
            {
                kind = "item", guid = i.Guid.ToString("D"), id = $"0x{NewContent.IdOf(i.Guid):x8}", name = i.Name, state = there ? "registered" : "error",
                worlds = there ? new[] { "server" } : [], owner = standIn is null ? "mod:" + i.Mod : "missing content", mod = i.Mod,
                placeholder = standIn is not null, definition = (JsonNode?)standIn?.DeepClone() ?? JsonNode.Parse(i.Definition), error = i.Refused,
                refused = i.Refused is not null && !i.Runs,
            };
        }
        var list = Items.Select(i => Entry(i, i.Refused is null || i.Runs ? null : Defined.LastOrDefault(d => d.Guid == i.Guid && !Bad(d.Json)).Json)).ToList();
        foreach (var (guid, (_, _, json)) in Defined.GroupBy(d => d.Guid).ToDictionary(g => g.Key, g => g.Last()))  // the later one has the id
            if (!Items.Any(i => i.Guid == guid))
            {
                var gone = json["placeholder"] as JsonObject;
                var state = Orphans.Contains(guid) ? "orphaned" : _standInState;
                list.Add(new
                {
                    kind = "item", guid = guid.ToString("D"), id = $"0x{NewContent.IdOf(guid):x8}", name = (string)json["name"]!, state,
                    worlds = state == "registered" ? new[] { "server" } : [], owner = gone is null ? "server sync" : "missing content",
                    mod = (string?)gone?["mod"] ?? "", placeholder = gone is not null, definition = (JsonNode?)json.DeepClone(),
                });
            }
        var rc = Text(JsonSerializer.Serialize(list), buf, cap, len);
        if (rc == ContentNative.Ok) _itemReads++;
        return rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong FakeDefinitionsRevision() => _definitionsRevision;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeTemplates(byte* buf, nuint cap, nuint* len)
    {
        if (_templatesRc != ContentNative.Ok)
        {
            *len = 0;
            return _templatesRc;
        }
        return Text(JsonSerializer.Serialize(Templates.Select(t => new Dictionary<string, object>
        {
            ["section"] = "templates", ["guid"] = t.Guid.ToString("D"), ["id"] = $"0x{NewContent.IdOf(t.Guid):x8}", ["name"] = t.Name,
            ["base"] = t.Base, ["state"] = t.State, ["owner"] = "mod:" + t.Mod, ["mod"] = t.Mod, ["placeholder"] = false,
            ["definition"] = new { displayName = t.DisplayName is "" ? t.Name : t.DisplayName, version = t.Version },
        }).Concat(Clones.Where(c => !CloneStandIns.Any(p => Guid.Parse((string)p.Json["guid"]!) == c.Guid)).Select(c => new Dictionary<string, object>
        {
            ["section"] = c.Section, ["guid"] = c.Guid.ToString("D"), ["id"] = $"0x{NewContent.IdOf(c.Guid):x8}", ["name"] = c.Name, ["base"] = "Base_Clone",
            ["state"] = c.Refused is null ? "registered" : "error", ["error"] = c.Refused ?? "", ["owner"] = "mod:perkmod", ["mod"] = "perkmod",
            ["placeholder"] = false, ["willSave"] = c.WillSave!, ["savedSlot"] = c.SavedSlot!, ["definition"] = JsonNode.Parse(c.Definition)!,
        })).Concat(CloneStandIns.Select(p => new Dictionary<string, object>
        {
            ["section"] = p.Section, ["guid"] = (string)p.Json["guid"]!, ["id"] = "0x00000001", ["name"] = (string)p.Json["name"]!, ["base"] = "Base_Clone",
            ["state"] = _standInState, ["owner"] = "missing gamedata", ["mod"] = "perkmod", ["placeholder"] = true, ["definition"] = p.Json,
        }))), buf, cap, len);
    }

    // kiln.gamedata's GetJson of a whole template: its components, each with its type
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeTemplateJson(uint section, uint id, NativeStr path, byte* buf, nuint cap, nuint* len)
    {
        *len = 0;
        if (section != (uint)GameDataSection.Templates || Templates.FirstOrDefault(t => NewContent.IdOf(t.Guid) == id) is not { Components: { } comps })
            return ContentNative.NotFound;
        var list = new JsonArray([.. comps.Select(c => (JsonNode)(c.Split(':') is [var type, var slots]
            ? new JsonObject { ["$type"] = type, ["genericSlotCount"] = int.Parse(slots, CultureInfo.InvariantCulture), ["isInitialized"] = false }
            : new JsonObject { ["$type"] = c }))]);
        return Text(new JsonObject { ["path"] = "", ["type"] = "keen::ecs::TemplateResource", ["value"] = new JsonObject { ["name"] = "x", ["components"] = list } }.ToJsonString(), buf, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeSectionCount(uint section) =>
        section == (uint)GameDataSection.Templates ? (uint)Templates.Count(t => t.State == "registered") : 0u;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClientState(uint* state)
    {
        state[1] = _side;
        state[2] = _session;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesStatus(SavesNative.Status* s)
    {
        *s = new SavesNative.Status
        {
            Size = (uint)sizeof(SavesNative.Status),
            Features = _features,
            State = _state,
            HasGuid = _world == Guid.Empty || _revision == 0 ? 0u : 1u,
            Revision = _revision,
            WorldUnix = _unix,
        };
        _world.TryWriteBytes(new Span<byte>(s->Guid, 16));
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesNextEvent(ulong after, SavesNative.Event* ev) => SavesNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesSetPump(ulong owner, delegate* unmanaged[Cdecl]<uint, void*, void> fn, void* user, ulong* last)
    {
        if (last != null) *last = 0;
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesPath(int kind, byte* buf, nuint cap, nuint* len)
    {
        var path = kind switch
        {
            SavesNative.PathSaveDir => _saveDir,
            SavesNative.PathWorldFile => _worldFile,
            SavesNative.PathData => _dataDir,
            SavesNative.PathBackups => _backupDir,
            _ => null,
        };
        if (path is null) return SavesNative.NotFound;
        var bytes = Encoding.UTF8.GetBytes(path);
        *len = (nuint)bytes.Length;
        if (buf == null || cap < (nuint)bytes.Length) return SavesNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buf, bytes.Length));
        return SavesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSavesSetPumpInterval(uint steps) => SavesNative.Ok;
}
