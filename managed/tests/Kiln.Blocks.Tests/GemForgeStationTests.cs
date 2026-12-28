// SPDX-License-Identifier: MIT
// Recipes at the game's Gem Forges (Stations.GemForge, 1.0): what a recipe lowers to; that a game without one runs nothing; the
// server giving the forges the shared workshop and taking it back; the client's way in, only where the server offers it. The game's
// own part (the craft check, the payment) and the look are its own: docs/re/gems-forge.md and the lab steps.
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[CollectionDefinition("gem forge station", DisableParallelization = true)]
public sealed class GemForgeStationCollection;

[Collection("gem forge station")]
public sealed class GemForgeStationTests : IDisposable
{
    private sealed class Sink : Lowered.ILoweredSink
    {
        public readonly List<RecipeDefinition> Recipes = [];
        public void Program(ulong owner, Guid guid, byte[] blob) { }
        public void Clone(ulong owner, string section, JsonObject def) { }
        public void Item(ulong owner, ItemDefinition d) { }
        public void Recipe(ulong owner, RecipeDefinition d) => Recipes.Add(d);
    }

    private sealed class World : GemForgeStation.IForges
    {
        public readonly Dictionary<uint, uint> Workshops = [];  // forge -> its workshop
        public int Reads, Writes;
        public bool Up = true, Broken;
        public bool Running => Up;
        public List<EntityId> With(uint workshop)
        {
            Reads++;
            if (Broken) throw new KilnUnavailableException("world.find", "off here");
            return [.. Workshops.Where(w => w.Value == workshop).Select(w => new EntityId(w.Key))];
        }
        public bool Set(EntityId forge, uint workshop) { Writes++; Workshops[forge.Value] = workshop; return true; }
    }

    private readonly Lowered.ILoweredSink? _previous = Lowered._sinkOverride;
    private readonly Sink _sink = new();
    private readonly World _world = new();

    public GemForgeStationTests()
    {
        Lowered._sinkOverride = _sink;
        GemForgeRecipes.ResetForTests();
        GemForgeStation.ResetForTests();
        GemForgeStation.Forges = _world;
        GemForgeStation.ClientHook = () => false;
    }

    public void Dispose()
    {
        Lowered._sinkOverride = _previous;
        GemForgeStation.ResetForTests();
        GemForgeRecipes.ResetForTests();
    }

    private static uint Ours => GemForgeRecipes.WorkshopId;
    private static uint Bench => GemForgeStation.Bench;

    private static RecipeBlock Essence(string station = Stations.GemForge) => new()
    {
        Station = station, Output = "Material_T1_Wood_Logs", Needs = { ["Material_T1_Twigs"] = 3 },
    };

    private static string Row(int id, string station, string state = "registered", string kind = "recipe") =>
        $$$"""{"kind":"{{{kind}}}","guid":"{{{new Guid(id, 0, 0, new byte[8])}}}","state":"{{{state}}}","definition":{"station":"{{{station}}}"}}""";
    private static string List(params string[] rows) => "[" + string.Join(",", rows) + "]";

    // ---- nothing without a recipe ----

    [Fact]
    public void Without_a_recipe_at_the_forge_nothing_runs_and_no_forge_is_looked_at()
    {
        _world.Workshops[7] = Bench;
        GemForgeStation.Start();
        GemForgeRecipes.Read(List());
        GemForgeRecipes.Read(List(Row(1, "hand"), Row(2, "0x4da88f73"), Row(3, "workshop:00000000-0000-4000-8000-000000000001")));
        Assert.Equal((false, false), GemForgeStation.Active);
        Assert.Equal((0, 0, Bench), (_world.Reads, _world.Writes, _world.Workshops[7]));
    }

    // ---- the recipe ----

    [Fact]
    public void A_recipe_at_the_gem_forge_is_at_the_workshop_all_mods_share()
    {
        Assert.Equal("gem-forge", Stations.GemForge);
        Compiler.Define(new ModBlocks("gem-a", 1) { ManifestClients = "kiln" }, "swap", Essence());
        Compiler.Define(new ModBlocks("gem-b", 2) { ManifestClients = "kiln" }, "swap", Essence());
        Assert.Equal(2, _sink.Recipes.Count);
        foreach (var r in _sink.Recipes)
        {
            Assert.Equal((GemForgeRecipes.Workshop, GemForgeRecipes.Menu, GemForgeRecipes.Item), (r.Station, r.Menu, r.StationItem));
            Assert.False(r.NpcWorkshop);
            Assert.Null(r.Duration);
        }
        Assert.NotEqual(_sink.Recipes[0].Guid, _sink.Recipes[1].Guid);
        // the id every side works out from the GUID (kiln.content's fnv1a)
        Assert.Equal(0x4e3f0ba3u, Ours);
        Assert.Equal(0x4da88f73u, Bench);
    }

    [Fact]
    public void A_mods_own_block_of_that_name_stays_its_station()
    {
        var mod = new ModBlocks("gem-c", 1) { ManifestClients = "kiln" };
        Compiler.Define(mod, "gem-forge", OwnForge);
        var own = ((StationHandle)mod.Handles["gem-forge"]).Station;
        Compiler.Define(mod, "swap", Essence());
        Assert.Equal(own, _sink.Recipes[^1].Station);
        Assert.NotEqual(GemForgeRecipes.Workshop, own);
    }

    private static StationBlock OwnForge => new() { Name = "My forge", Kind = StationKind.Workbench, OwnWorkshop = true };

    [Fact]
    public void A_mods_own_block_of_that_name_later_in_its_data_file_is_its_station_too()
    {
        var mod = new ModBlocks("gem-e", 1) { ManifestClients = "kiln" };
        mod.Pending["gem-forge"] = () => Compiler.Define(mod, "gem-forge", OwnForge);
        Compiler.Define(mod, "swap", Essence());
        Assert.Equal(((StationHandle)mod.Handles["gem-forge"]).Station, _sink.Recipes[^1].Station);
    }

    [Fact]
    public void A_tab_of_the_workbench_is_taken_and_a_menu_key_is_refused_by_field()
    {
        var mod = new ModBlocks("gem-d", 1) { ManifestClients = "kiln" };
        Compiler.Lower(mod, "tabbed", Essence() with { MenuGroup = CraftingGroups.Workbench.Essentials });
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(mod, "keyed", Essence() with { MenuKey = "swap" }));
        Assert.Equal("menuKey", e.Field);
        Assert.Throws<BlockError>(() => Compiler.Lower(mod, "tab", Essence() with { MenuGroup = CraftingGroups.Carpenter.Essentials }));
    }

    [Fact]
    public void The_definition_form_sends_the_name_and_checks_a_tab_against_the_workbenchs_menu()
    {
        var def = new RecipeDefinition
        {
            Guid = Guid.Parse("1f8fad5b-d9cb-469f-a165-70867728950e"), Name = "swap", Station = "gem-forge", MenuGroup = CraftingGroups.Workbench.Essentials,
            Inputs = [("Material_T1_Twigs", 3)], Outputs = [("Material_T1_Wood_Logs", 1)],
        };
        Assert.Equal("gem-forge", (string)NewContent.ToJson(def)["station"]!);  // kiln.content writes the workshop (gem_forge_station.h)
        Assert.Throws<ArgumentException>(() => NewContent.ToJson(def with { MenuGroup = CraftingGroups.Carpenter.Essentials }));
    }

    [Fact]
    public void Kiln_content_has_the_same_workshop()
    {
        var h = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Here())!, "../../../native/services/content/gem_forge_station.h"));
        foreach (var c in new[] { GemForgeRecipes.Station, GemForgeRecipes.Workshop, GemForgeRecipes.Menu, GemForgeRecipes.Item })
            Assert.Contains($"= \"{c}\";", h, StringComparison.Ordinal);
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    // ---- the server's forges ----

    [Fact]
    public void Forges_standing_and_placed_later_get_the_workshop_and_the_last_recipe_gone_they_get_the_benchs_back()
    {
        _world.Workshops[7] = Bench;
        _world.Workshops[8] = 0x1234;  // a forge a mod gave a workshop of its own
        GemForgeStation.Start();
        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop)));
        Assert.True(GemForgeStation.Active.Tick);
        GemForgeStation.Pump(1000);
        Assert.Equal((Ours, 0x1234u), (_world.Workshops[7], _world.Workshops[8]));

        _world.Workshops[9] = Bench;   // a player places one
        var reads = _world.Reads;
        GemForgeStation.Pump(1001);    // not every step
        Assert.Equal(reads, _world.Reads);
        GemForgeStation.Pump(1000 + GemForgeStation.EverySteps);
        Assert.Equal(Ours, _world.Workshops[9]);
        var writes = _world.Writes;
        GemForgeStation.Pump(1000 + 2 * GemForgeStation.EverySteps);
        Assert.Equal(writes, _world.Writes);  // nothing to change: no write

        // a second mod's recipe, then the first one's mod goes: they stay
        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop), Row(2, GemForgeRecipes.Workshop)));
        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop, "orphaned"), Row(2, GemForgeRecipes.Workshop)));
        GemForgeStation.Pump(1200);
        Assert.Equal((1, Ours), (GemForgeRecipes.Count, _world.Workshops[7]));

        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop, "orphaned"), Row(2, GemForgeRecipes.Workshop, "orphaned")));
        GemForgeStation.Pump(1201);    // at the next step
        Assert.Equal((Bench, 0x1234u, Bench), (_world.Workshops[7], _world.Workshops[8], _world.Workshops[9]));
        Assert.False(GemForgeStation.Active.Tick);

        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop)));  // the mod is back (a reload)
        GemForgeStation.Pump(1202);
        Assert.Equal(Ours, _world.Workshops[7]);
    }

    [Fact]
    public void Without_a_running_server_world_nothing_is_read_and_a_world_that_cannot_be_read_throws_nothing()
    {
        _world.Workshops[7] = Bench;
        _world.Up = false;
        GemForgeStation.Start();
        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop)));
        GemForgeStation.Pump(10);
        Assert.Equal(0, _world.Reads);
        _world.Up = true;  // the world is up later
        GemForgeStation.Pump(10 + GemForgeStation.EverySteps);
        Assert.Equal(Ours, _world.Workshops[7]);
        _world.Broken = true;
        GemForgeStation.Pump(10 + 2 * GemForgeStation.EverySteps);
        GemForgeRecipes.Read(List());
        GemForgeStation.Pump(500);
        Assert.False(GemForgeStation.Active.Tick);
    }

    [Fact]
    public void Recipes_that_were_there_before_the_start_count_and_an_items_row_or_a_refused_recipe_does_not()
    {
        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop, "error"), Row(2, GemForgeRecipes.Workshop, kind: "item")));
        Assert.Equal(0, GemForgeRecipes.Count);
        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop, "pending")));
        GemForgeStation.Start();
        Assert.True(GemForgeStation.Active.Tick);
    }

    // ---- the client ----

    [Fact]
    public void The_way_in_shows_only_at_a_forge_whose_server_gave_it_the_workshop()
    {
        CraftingScreen At(uint workshop) => new(true, workshop, 0, false) { IsGemForge = true, Station = new EntityId(7) };
        Assert.False(GemForgeStation.Offered(At(Ours)));   // no recipe in this game (a save with the workshop, its mod gone)
        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop)));
        Assert.True(GemForgeStation.Offered(At(Ours)));
        Assert.False(GemForgeStation.Offered(At(Bench)));  // a server without Kiln or with 0.2.0-dev.33: the game's own workshop
        Assert.False(GemForgeStation.Offered(At(0)));
        Assert.False(GemForgeStation.Offered(new CraftingScreen(true, Ours, 0, false)));  // the crafting menu itself
    }

    [Fact]
    public void The_key_does_nothing_away_from_a_forge()
    {
        var asked = 0;
        GemForgeStation.OpenHook = e => { asked++; return Task.FromResult(new EntityScreenOpenResult(e, EntityScreenKind.StationCrafting, EntityScreenRefusal.None, "")); };
        GemForgeRecipes.Read(List(Row(1, GemForgeRecipes.Workshop)));
        GemForgeStation.Craft();
        Assert.Equal(0, asked);
    }
}

// The class's own reads and writes of the server world (WorldForges) over fake kiln.world and kiln.types tables; the offsets are invented.
[Collection("gem forge station")]
public sealed unsafe class GemForgeWorldTests : IDisposable
{
    private sealed class Tables : IKilnBackend
    {
        public readonly Dictionary<string, nint> Of = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Of.GetValueOrDefault(name);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint NameFn(NativeStr name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InfoFn(nint type, nint output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FieldFn(nint type, uint index, nint output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ComponentFn(uint entity, uint hash, nint size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FindFn(uint hash, nint into, uint capacity, nint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TemplateFn(uint entity, uint hash, nint into, uint capacity, nint size);

    private readonly IKilnBackend _outer = Backend.Current;
    private readonly Tables _backend = new();
    private readonly List<nint> _memory = [];
    private readonly List<Delegate> _callbacks = [];
    private readonly Dictionary<nint, (string Name, int Size, (string Name, nint Type, int Offset)[] Fields)> _types = [];
    private readonly Dictionary<(uint Entity, uint Hash), (nint Ptr, int Size)> _components = [];
    private readonly HashSet<uint> _forges = [];
    private const int CraftingAt = 12, InteractionAt = 20;

    public GemForgeWorldTests()
    {
        GemForgeStation.ResetForTests();
        Backend.Current = _backend;
        Capabilities.Reset(); WorldNative.Reset();
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(World).TypeHandle);
        WorldNative.Reset();
        var types = Alloc(sizeof(TypesNative.Table));
        Bind<TypesNative.Table>(types, "TypeByName", new NameFn(n => _types.FirstOrDefault(t => t.Value.Name == n.ToString()).Key));
        Bind<TypesNative.Table>(types, "TypeInfo", new InfoFn(Info));
        Bind<TypesNative.Table>(types, "TypeField", new FieldFn(Field));
        _backend.Of["kiln.types"] = types;
        var world = Alloc(sizeof(TemplateReadTable));
        Bind<WorldNative.Table>(world, "Component", new ComponentFn(Component));
        Bind<WorldNative.Table>(world, "Find", new FindFn(Find));
        Bind<TemplateReadTable>(world, "TemplateRead", new TemplateFn(Template));
        _backend.Of["kiln.world"] = world;
    }

    public void Dispose()
    {
        GemForgeStation.ResetForTests();
        WorldNative.Reset(); Capabilities.Reset(); Backend.Current = _outer;
        var cache = (Dictionary<nint, GameType>)typeof(GameTypes).GetField("Cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        foreach (var p in _types.Keys) cache.Remove(p);
        foreach (var p in _memory) Marshal.FreeHGlobal(p);
        GC.KeepAlive(_callbacks);
    }

    private nint Alloc(int size)
    {
        var p = Marshal.AllocHGlobal(Math.Max(8, size));
        _memory.Add(p);
        new Span<byte>((void*)p, Math.Max(8, size)).Clear();
        Marshal.WriteInt32(p, size);
        return p;
    }
    private void Bind<T>(nint table, string member, Delegate callback)
    {
        _callbacks.Add(callback);
        Marshal.WriteIntPtr(table, (int)Marshal.OffsetOf<T>(member), Marshal.GetFunctionPointerForDelegate(callback));
    }
    private NativeStr Text(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var p = Alloc(bytes.Length);
        Marshal.Copy(bytes, 0, p, bytes.Length);
        return new() { Ptr = (byte*)p, Len = (nuint)bytes.Length };
    }
    private nint Type(string name, int size, params (string, nint, int)[] fields)
    {
        var p = Alloc(8);
        ((Dictionary<nint, GameType>)typeof(GameTypes).GetField("Cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!).Remove(p);
        _types[p] = (name, size, fields);
        return p;
    }
    private int Info(nint type, nint output)
    {
        if (!_types.TryGetValue(type, out var m)) return WorldNative.NotFound;
        var p = (TypesNative.TypeInfo*)output;
        p->Name = p->QualifiedName = Text(m.Name);
        p->TypeSize = (uint)m.Size;
        p->Kind = (byte)(m.Fields.Length > 0 ? GameTypeKind.Struct : GameTypeKind.U32);
        p->FieldCount = (uint)m.Fields.Length;
        return 0;
    }
    private int Field(nint type, uint index, nint output)
    {
        if (!_types.TryGetValue(type, out var m) || index >= m.Fields.Length) return WorldNative.NotFound;
        var p = (TypesNative.TypeField*)output;
        p->Name = Text(m.Fields[index].Name); p->Type = (void*)m.Fields[index].Type; p->Offset = (ulong)m.Fields[index].Offset;
        return 0;
    }
    private nint Component(uint entity, uint hash, nint size)
    {
        var c = _components.GetValueOrDefault((entity, hash));
        *(uint*)size = (uint)c.Size;
        return c.Ptr;
    }
    private int Find(uint hash, nint into, uint capacity, nint count)
    {
        var all = _components.Keys.Where(k => k.Hash == hash).Select(k => k.Entity).Order().ToArray();
        *(uint*)count = (uint)all.Length;
        if (all.Length > capacity) return WorldNative.BufferTooSmall;
        for (var i = 0; i < all.Length; i++) ((uint*)into)[i] = all[i];
        return 0;
    }
    private int Template(uint entity, uint hash, nint into, uint capacity, nint size)
    {
        var found = hash == World.ComponentHash("ShroudForge") && _forges.Contains(entity);
        *(uint*)size = found ? 16u : 0;
        if (!found) return WorldNative.NotFound;
        new Span<byte>((void*)into, (int)Math.Min(capacity, 16)).Clear();
        return 0;
    }

    private void Types()
    {
        var id = Type("test::WorkshopId", 4);
        Type("keen::ecs::Crafting", 24, ("other", id, 0), ("workshopId", id, CraftingAt));
        Type("keen::ecs::CraftingInteraction", 28, ("workshopId", id, InteractionAt));
    }
    private void Bench(uint entity, uint workshop, bool forge)
    {
        foreach (var (name, size, at) in new[] { ("Crafting", 24, CraftingAt), ("CraftingInteraction", 28, InteractionAt) })
        {
            var p = Alloc(size);
            new Span<byte>((void*)p, size).Fill(0xEE);
            *(uint*)(p + at) = workshop;
            _components[(entity, World.ComponentHash(name))] = (p, size);
        }
        if (forge) _forges.Add(entity);
    }
    private uint[] Workshops(uint entity) =>
        [BitConverter.ToUInt32(World.ReadBytes(new EntityId(entity), "Crafting")!, CraftingAt), BitConverter.ToUInt32(World.ReadBytes(new EntityId(entity), "CraftingInteraction")!, InteractionAt)];

    [Fact]
    public void Only_forges_of_the_workshop_asked_for_are_found_and_only_their_two_ids_are_written()
    {
        Types();
        Bench(5, GemForgeStation.Bench, forge: false);  // the Workbench itself
        Bench(6, GemForgeStation.Bench, forge: true);
        Bench(7, 0x1234, forge: true);                  // a forge with a workshop of a mod's
        var forges = GemForgeStation.Forges;
        Assert.Equal([new EntityId(6)], forges.With(GemForgeStation.Bench));
        Assert.True(forges.Set(new EntityId(6), GemForgeRecipes.WorkshopId));
        Assert.Equal([GemForgeRecipes.WorkshopId, GemForgeRecipes.WorkshopId], Workshops(6));
        Assert.Equal(24, World.ReadBytes(new EntityId(6), "Crafting")!.Length);
        Assert.Equal((24 - 4) + (28 - 4), World.ReadBytes(new EntityId(6), "Crafting")!.Concat(World.ReadBytes(new EntityId(6), "CraftingInteraction")!).Count(b => b == 0xEE));
        Assert.Equal([GemForgeStation.Bench, GemForgeStation.Bench], Workshops(5));
        Assert.Empty(forges.With(GemForgeStation.Bench));
        Assert.Equal([new EntityId(6)], forges.With(GemForgeRecipes.WorkshopId));
        Assert.False(forges.Set(new EntityId(99), GemForgeRecipes.WorkshopId));  // gone meanwhile
    }

    [Fact]
    public void A_game_whose_types_have_no_such_field_is_left_alone()
    {
        Bench(6, GemForgeStation.Bench, forge: true);
        Assert.Empty(GemForgeStation.Forges.With(GemForgeStation.Bench));
        Assert.False(GemForgeStation.Forges.Set(new EntityId(6), 1));
        Assert.Equal([GemForgeStation.Bench, GemForgeStation.Bench], Workshops(6));
    }
}
