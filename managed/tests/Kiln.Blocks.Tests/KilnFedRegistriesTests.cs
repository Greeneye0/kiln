// SPDX-License-Identifier: MIT
// kiln:toolFamilies (Kiln.Blocks: ToolFamilyRegistry over ToolFamilyRuntime.Publish), kiln:itemCosts and kiln:clearance
// (Kiln.Pets: PetDeclared over the registered definitions and PetClearance): what Kiln gives the declared host, read back the
// way a mod reads it (Registries.Declared). Only accepted definitions and calibrated profiles are entries; a definition that
// goes takes its entries with it; nothing is given again while nothing changed; no declared registries here (an older
// kiln.content, the test kit) is no error and the entries come once they are. The host's own rules (Kiln's owner only,
// read-only fields, no added entries, pushes) are native/services/content/tests/registry_declared_test.cpp's kiln_fed_registries.
using System.Text.Json.Nodes;
using Kiln.Registry;
using Xunit;
#pragma warning disable KILNX031

namespace Kiln.BlockTests;

[Collection("declared registries")]
public sealed class KilnFedRegistriesTests : IDisposable
{
    private sealed class Fake : DeclaredNative.IBackend
    {
        public readonly Dictionary<string, JsonObject> Given = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Text = new(StringComparer.Ordinal);
        public readonly Dictionary<string, ulong> Owners = new(StringComparer.Ordinal);
        public int Calls;
        public readonly Dictionary<string, int> CallsTo = new(StringComparer.Ordinal);  // Entries calls per registry
        public string? Refuse;
        public string? Broken;
        public (int Rc, string Text) Declare(ulong owner, string schema) => (0, "{\"ok\":true}");
        public (int Rc, string Text) Entries(ulong owner, string registry, string entries)
        {
            Calls++;
            CallsTo[registry] = CallsTo.GetValueOrDefault(registry) + 1;
            if (registry == Broken) return (1, "");
            if (Refuse is { } why) return (1, new JsonObject { ["ok"] = false, ["error"] = why }.ToJsonString());
            Owners[registry] = owner;
            Text[registry] = entries;
            Given[registry] = (JsonObject)JsonNode.Parse(entries)!;
            return (0, "{\"ok\":true}");
        }
        (int Rc, string Text) DeclaredNative.IBackend.Resolved(string registry) => Given.TryGetValue(registry, out var e)
            ? (0, new JsonObject { ["registry"] = registry, ["generation"] = 1, ["staged"] = true, ["entries"] = e.DeepClone() }.ToJsonString()) : (2, "");
        public (int Rc, ulong Handle, string Text) Change(ulong owner, string ir) => (3, 0, "{}");
        public int Revert(ulong owner, ulong handle) => 2;
        public bool SubscribeAll(Action<string, string> fn) => true;
        public (int Rc, string Text) List() => (0, "{\"declared\":[]}");
    }

    private sealed class NotReady : IPetCreatureSource
    {
        public bool Ready => false;
        public PetCreatureInfo? Resolve(string id, out string? reason) { reason = "not ready"; return null; }
    }

    private const string Families = "kiln:toolFamilies", Costs = "kiln:itemCosts", Clearance = "kiln:clearance";
    private const string ModA = "fed-tools-a", ModB = "fed-tools-b";
    private const int Build = 1287369;
    private static readonly PetClearanceBody Wolf = new(0, 2, 0.8, 1.4);

    private readonly Fake _fake = new();
    private readonly NpcFixtureScope _scope = new(pets: true);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-fed-registries-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<uint, string?> _names = new() { [77] = "Material_T1_Wood_Logs", [88] = "Twig", [66] = "" };
    private double _clock;
    private readonly bool _inline = OffTickPoller.InlineForTests;

    public KilnFedRegistriesTests()
    {
        DeclaredNative.TestBackend = _fake;
        ToolFamilyRegistry.ResetForTests();
        // a mod's unload gives kiln:lootTables its base when its text changed since the last give, which LootTableRegistry keeps
        // for the process: every test here starts as in a fresh process and leaves nothing for the next class (GivenSince)
        LootTableRegistry.ResetForTests();
        ToolFamilyRuntime.TestDefine = (_, _) => (0, 1);
        ToolFamilyRuntime.TestRemove = (_, _) => { };
        ToolFamilyRuntime.TestCapability = name => new Capability(name, CapabilityState.Available, CapabilityReason.None, "", "test");
        ToolFamilyRuntime.TestItemId = _ => 1234;
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        PetCreatures.Source = new NotReady();
        PetDeclared.Lookup = item => _names.GetValueOrDefault(item.Value) is { } n ? (n, Guid.Empty, true) : null;
        Directory.CreateDirectory(_dir);
        OffTickPoller.InlineForTests = true;
        PetClearance.ResetForTests();
        PetClearance.Clock = () => _clock;
    }

    public void Dispose()
    {
        ToolFamilyRuntime.Forget(ModA);
        ToolFamilyRuntime.Forget(ModB);
        ToolFamilyRuntime.TestDefine = null;
        ToolFamilyRuntime.TestRemove = null;
        ToolFamilyRuntime.TestCapability = null;
        ToolFamilyRuntime.TestItemId = null;
        ToolFamilyRegistry.ResetForTests();
        PetsRuntime.ResetForTests();
        PetClearance.ResetForTests();
        _scope.Dispose();
        LootTableRegistry.ResetForTests();
        OffTickPoller.InlineForTests = _inline;
        DeclaredNative.TestBackend = null;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    // ---- kiln:toolFamilies ----

    private static void Publish(string mod, string name, Guid? pool = null, int materials = 0, bool add = false, ulong owner = 42,
        ModBlocks? ledger = null)
    {
        var m = ledger ?? new ModBlocks(mod, owner) { ManifestClients = "mod" };
        var brush = new BlockHandle<TerrainBrushBlock>(mod, "small", BlockIds.Derive(mod, "item", "small"), $"{mod}.small", new TerrainBrushBlock { Name = "Small", Radius = 1.5 });
        var remove = new TerrainToolAction { Mode = TerrainToolMode.Remove, RemoveMaterials = [8], TerrainOnly = true };
        var primary = add ? new TerrainToolAction { Mode = TerrainToolMode.Add, TerrainOnly = true } : remove;
        var block = new BuildingToolBlock { Name = name, Description = "A tool.", Brushes = ["small"], Primary = primary, Secondary = remove };
        var actions = new ToolActionPlan(BlockIds.Derive(mod, "program", name + "-p"), BlockIds.Derive(mod, "program", name + "-s"),
            BlockIds.Derive(mod, "sequence", name + "-p"), BlockIds.Derive(mod, "sequence", name + "-s"), primary.Mode, remove.Mode);
        var entries = Enumerable.Range(0, materials).Select(i => new ToolMaterialPoolEntry(new ItemRef("Material_T1_Wood_Logs"), (byte)(8 + i), 10)).ToArray();
        var problems = new List<string>();
        ToolFamilyRuntime.Publish(m, name, Identity(mod, name), pool, block, [brush], entries, actions, problems.Add);
        Assert.Empty(problems);
    }

    private static Guid Identity(string mod, string name) => BlockIds.Derive(mod, "item", name);
    private static string ToolId(string mod, string name) => $"kiln:tool_{BlockIds.Fnv(Identity(mod, name)):x8}";

    // a tool name whose 32-bit id has its top bit set: it must come through whole, not as a negative number
    private static string HighTool(string mod)
    {
        for (var i = 0; ; i++)
            if (BlockIds.Fnv(Identity(mod, "tool-" + i)) >= 0x80000000u) return "tool-" + i;
    }

    [Fact]
    public void An_accepted_family_is_an_entry_with_its_tools_whole_ids()
    {
        var tool = HighTool(ModA);
        var pool = BlockIds.Derive(ModA, "toolpool", "stone");
        Publish(ModA, tool, pool, materials: 3, add: true);
        var values = Registries.Declared(Families)!;
        var id = ToolId(ModA, tool);
        Assert.Equal([id], values.Ids);
        Assert.Equal((long)BlockIds.Fnv(Identity(ModA, tool)), values.Get<long>(id, "tool"));
        Assert.True(values.Get<long>(id, "tool") >= 0x80000000L);
        Assert.Equal((long)BlockIds.Fnv(pool), values.Get<long>(id, "pool"));
        Assert.Equal(3, values.Get<int>(id, "materials"));
        Assert.Equal(("add", "remove"), (values.Get<string>(id, "primary"), values.Get<string>(id, "secondary")));
        Assert.NotEqual(42ul, _fake.Owners[Families]);  // Kiln's owner, not the defining mod's
    }

    [Fact]
    public void A_refused_family_is_no_entry_and_a_republished_one_replaces_its_own()
    {
        ToolFamilyRuntime.TestDefine = (_, _) => (3, 0);
        var m = new ModBlocks(ModA, 42) { ManifestClients = "mod" };
        var problems = new List<string>();
        var remove = new TerrainToolAction { Mode = TerrainToolMode.Remove, RemoveMaterials = [8], TerrainOnly = true };
        ToolFamilyRuntime.Publish(m, "refused", Identity(ModA, "refused"), null,
            new BuildingToolBlock { Name = "Refused", Brushes = [], Primary = remove, Secondary = remove },
            [], [], new ToolActionPlan(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), remove.Mode, remove.Mode), problems.Add);
        Assert.NotEmpty(problems);
        Assert.Null(Registries.Declared(Families));  // nothing accepted: nothing given
        Assert.Equal(0, _fake.Calls);
        ToolFamilyRuntime.TestDefine = (_, _) => (0, 1);
        Publish(ModA, "pick", materials: 1);
        Publish(ModA, "pick", materials: 2);  // the mod's blocks again (a reload): the same tool, its new pool
        var values = Registries.Declared(Families)!;
        Assert.Equal([ToolId(ModA, "pick")], values.Ids);
        Assert.Equal(2, values.Get<int>(ToolId(ModA, "pick"), "materials"));
        Assert.Equal(0, values.Get<long>(ToolId(ModA, "pick"), "pool"));  // no pool block
    }

    [Fact]
    public void A_mods_families_leave_with_its_blocks_and_nothing_is_given_twice()
    {
        Publish(ModA, "pick");
        Publish(ModB, "shovel");
        Assert.Equal(new[] { ToolId(ModA, "pick"), ToolId(ModB, "shovel") }.Order(StringComparer.Ordinal), Registries.Declared(Families)!.Ids);
        var calls = _fake.Calls;
        Publish(ModA, "pick");  // the same family again
        ToolFamilyRuntime.Forget("fed-tools-none");  // a mod with no families
        Assert.Equal(calls, _fake.Calls);
        ToolFamilyRuntime.Forget(ModA);
        Assert.Equal([ToolId(ModB, "shovel")], Registries.Declared(Families)!.Ids);
        ToolFamilyRuntime.Forget(ModB);
        Assert.Empty(Registries.Declared(Families)!.Ids);  // the stale rows go: an empty set replaces the last
    }

    [Fact]
    public void Families_wait_for_the_declared_registries_and_a_refusal_is_given_again()
    {
        DeclaredNative.TestBackend = null;  // an older kiln.content: no declared registries
        Publish(ModA, "pick");
        DeclaredNative.TestBackend = _fake;
        Assert.Null(Registries.Declared(Families));
        Publish(ModB, "shovel");  // the next change gives every family
        Assert.Equal(2, Registries.Declared(Families)!.Ids.Count);
        _fake.Refuse = "refused for the test";
        ToolFamilyRuntime.Forget(ModB);
        _fake.Refuse = null;
        Assert.Equal(2, Registries.Declared(Families)!.Ids.Count);  // the host kept the last set it took
        ToolFamilyRuntime.Forget("fed-tools-none");  // not taken last time: given again
        Assert.Equal([ToolId(ModA, "pick")], Registries.Declared(Families)!.Ids);
    }

    [Fact]
    public void A_late_service_and_a_failed_last_removal_recover_without_another_tool_operation()
    {
        var defines = 0;
        var removes = 0;
        ToolFamilyRuntime.TestDefine = (_, _) => (0, (ulong)++defines);
        ToolFamilyRuntime.TestRemove = (_, _) => ++removes;
        DeclaredNative.TestBackend = null;
        Publish(ModA, "pick");
        DeclaredNative.TestBackend = _fake;
        ToolFamilyRegistry.Retry();
        Assert.Equal([ToolId(ModA, "pick")], Registries.Declared(Families)?.Ids);
        _fake.Refuse = "try later";
        ToolFamilyRuntime.Forget(ModA);
        _fake.Refuse = null;
        ToolFamilyRegistry.Retry();
        Assert.Empty(Registries.Declared(Families)!.Ids);
        Assert.Equal((1, 1), (defines, removes));
    }

    [Fact]
    public void A_failed_snapshot_never_blocks_native_removal_or_removes_the_next_owners_tool()
    {
        var removed = new List<ulong>();
        ToolFamilyRuntime.TestRemove = (owner, _) => removed.Add(owner);
        Publish(ModA, "pick", owner: 41);
        Publish(ModA, "hatchet", owner: 42);
        _fake.Broken = Families;
        ToolFamilyRuntime.Forget(ModA, 41);
        Assert.Equal([41ul], removed);
        _fake.Broken = null;
        ToolFamilyRegistry.Retry();
        Assert.Equal([ToolId(ModA, "hatchet")], Registries.Declared(Families)!.Ids);
        ToolFamilyRuntime.Forget(ModA, 41);
        ToolFamilyRuntime.Forget(ModA, 42);
        Assert.Equal([41ul, 42ul], removed);
        Assert.Empty(Registries.Declared(Families)!.Ids);
    }

    // ---- kiln:itemCosts ----

    private static PetDefinition Pet(string id, uint item = 0, int count = 1, bool revive = true, string creature = "game:enemy_wildbeast_wolf", double scale = 1) => new()
    {
        Id = id, Creature = creature, Level = new PetLevelPolicy { Scale = scale },
        Revive = new PetRevivePolicy { Allowed = revive, Cost = item == 0 ? null : new PetCostDefinition(new ItemId(item), count) },
    };

    private void Define(PetDefinition d, string mod) => Assert.True(Pets.DefineAs(d, mod).Ok);

    private ulong _step;
    private void Tick()
    {
        PetsRuntime.DrainEventsForTests(out _);
        PetsRuntime.Tick(new TickInfo(++_step, 1, 0, 0, 0));
    }

    [Fact]
    public void Each_definitions_revive_cost_is_an_entry_named_as_the_registries_name_items()
    {
        Define(Pet("mod-a:wolf", 77, 3), "mod-a");
        Define(Pet("mod-a:hound", 88, 999), "mod-a");
        Define(Pet("mod-a:nameless", 66, 2), "mod-a");
        Define(Pet("mod-a:free", 77, 3, revive: false), "mod-a");  // no revive: no cost
        Define(Pet("mod-a:gift"), "mod-a");  // a free revive: nothing to charge
        Assert.Null(Registries.Declared(Costs));  // given at the pets' tick
        Tick();
        var values = Registries.Declared(Costs)!;
        Assert.Equal(["mod-a:hound.revive", "mod-a:nameless.revive", "mod-a:wolf.revive"], values.Ids);
        Assert.Equal(("game:material_t1_wood_logs", 3), (values.Get<string>("mod-a:wolf.revive", "item"), values.Get<int>("mod-a:wolf.revive", "count")));
        Assert.Equal(("game:twig", 999), (values.Get<string>("mod-a:hound.revive", "item"), values.Get<int>("mod-a:hound.revive", "count")));
        Assert.Equal("game:item_00000042", values.Get<string>("mod-a:nameless.revive", "item"));
        Publish(ModA, "pick");
        Assert.Equal(_fake.Owners[Families], _fake.Owners[Costs]);  // both under Kiln's one owner, not a mod's
    }

    [Fact]
    public void A_changed_or_gone_definition_changes_the_costs_at_the_next_tick()
    {
        Define(Pet("mod-a:wolf", 77, 3), "mod-a");
        Define(Pet("mod-b:cat", 88, 1), "mod-b");
        Tick();
        var calls = _fake.Calls;
        Tick();
        Assert.Equal(calls, _fake.Calls);  // nothing changed, nothing due: nothing given
        Define(Pet("mod-a:wolf", 77, 5), "mod-a");
        Tick();
        Assert.Equal(5, Registries.Declared(Costs)!.Get<int>("mod-a:wolf.revive", "count"));
        Assert.Throws<ArgumentException>(() => Pets.DefineAs(Pet("mod-a:bad", 77, 0), "mod-a"));  // count 0: refused, no entry
        PetsRuntime.ModUnloaded("mod-a");
        Tick();
        Assert.Equal(["mod-b:cat.revive"], Registries.Declared(Costs)!.Ids);
        PetsRuntime.ModUnloaded("mod-b");
        Tick();
        Assert.Empty(Registries.Declared(Costs)!.Ids);
    }

    [Fact]
    public void An_entry_that_cannot_be_named_yet_waits_and_the_others_are_given()
    {
        Define(Pet("mod-a:wolf", 77, 3), "mod-a");
        Define(Pet("mod-a:late", 99, 4), "mod-a");  // its item not readable here yet (a pet block's cost before content ready)
        Define(Pet("mod-a:wolf~2", 77, 1), "mod-a");  // a real definition id, including its tilde
        Tick();
        Assert.Equal(["mod-a:wolf.revive", "mod-a:wolf~2.revive"], Registries.Declared(Costs)!.Ids);
        _names[99] = "Food_Meat_Cooked";
        _clock += 1;
        Tick();
        Assert.False(Registries.Declared(Costs)!.Contains("mod-a:late.revive"));  // the next look is 10 s on
        _clock += 10;
        Tick();
        Assert.Equal(("game:food_meat_cooked", 4), (Registries.Declared(Costs)!.Get<string>("mod-a:late.revive", "item"), Registries.Declared(Costs)!.Get<int>("mod-a:late.revive", "count")));
    }

    [Fact]
    public void Costs_wait_for_the_declared_registries()
    {
        DeclaredNative.TestBackend = null;
        Define(Pet("mod-a:wolf", 77, 3), "mod-a");
        Tick();
        DeclaredNative.TestBackend = _fake;
        Tick();
        Assert.Null(Registries.Declared(Costs));
        _clock += 11;
        Tick();
        Assert.Equal(["mod-a:wolf.revive"], Registries.Declared(Costs)!.Ids);
    }

    [Fact]
    public void Dotted_and_unusual_game_names_are_readable_registry_refs()
    {
        _names[77] = "Raw.Twig (A)!";
        Define(Pet("mod-a:wolf", 77), "mod-a");
        Tick();
        Assert.Equal("game:raw.twig__a__", Registries.Declared(Costs)!.Get<RegistryId>("mod-a:wolf.revive", "item").Value);
    }

    [Fact]
    public void An_item_clash_uses_the_world_index_and_the_same_ref_resolves_back()
    {
        var guid = Guid.Parse("abcdef01-0000-4000-8000-000000000002");
        const string debug = "A.B é!";
        var first = new ItemInfo(new ItemId(71), debug, null, 100, ItemCategory.Materials, ItemRarity.Common, false, 1, 1, 0, 0, Guid.NewGuid());
        var second = first with { Id = new ItemId(77), Guid = guid };
        var before = ItemRegistryNames.ListOverride;
        try
        {
            ItemRegistryNames.ListOverride = () => [first, second];
            PetDeclared.Lookup = _ => (debug, guid, true);
            Define(Pet("mod-a:wolf", 77), "mod-a");
            Tick();
            var item = Registries.Declared(Costs)!.Get<RegistryId>("mod-a:wolf.revive", "item");
            Assert.Equal("game:a.b____~abcdef01", item.Value);
            Assert.Equal(77u, ItemRegistryNames.IdOf(item.Value));
        }
        finally { ItemRegistryNames.ListOverride = before; }
    }

    [Fact]
    public void A_game_item_renamed_after_its_id_was_pinned_uses_the_running_sides_id_table()
    {
        var before = KilnPaths.Root;
        var guid = Guid.Parse("2b929588-d795-45cf-ba2c-46181e0b3bd0");
        var sha = new string('a', 64);
        var path = Path.Combine(_dir, "data", "content", "registry", $"ids-server-{sha}.json");
        void Ledger(string side, string exe, string id) => Put(path, new JsonObject
        {
            ["format"] = 1, ["side"] = side, ["exeSha256"] = exe,
            ["registries"] = new JsonObject { ["items"] = new JsonObject { [guid.ToString()] = id } }
        }.ToJsonString());
        try
        {
            KilnPaths.Root = _dir;
            RunningGame.Configure(sha, null, "server");
            Ledger("server", sha, "game:pre_rename");
            PetDeclared.Lookup = _ => ("Current_Name", guid, true);
            Define(Pet("mod-a:wolf", 77), "mod-a");
            Tick();
            Assert.Equal("game:pre_rename", Registries.Declared(Costs)!.Get<RegistryId>("mod-a:wolf.revive", "item").Value);
            Ledger("client", sha, "game:wrong_side");
            _clock += 11;
            Tick();
            Assert.Empty(Registries.Declared(Costs)!.Ids);
            Ledger("server", new string('b', 64), "game:wrong_exe");
            _clock += 11;
            Tick();
            Assert.Empty(Registries.Declared(Costs)!.Ids);
            Ledger("server", sha, "game:pre_rename");
            _clock += 11;
            Tick();
            Assert.Equal("game:pre_rename", Registries.Declared(Costs)!.Get<RegistryId>("mod-a:wolf.revive", "item").Value);
        }
        finally
        {
            KilnPaths.Root = before;
            RunningGame.SetForTests(false, null);
        }
    }

    [Fact]
    public void Mod_items_follow_the_registered_identity_even_for_dotted_owners_and_registry_adds()
    {
        var older = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
        var added = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
        var bare = Guid.Parse("cccccccc-0000-4000-8000-000000000003");
        ContentNames.ResetForTests();
        try
        {
            ContentNames.Clock = () => 100;
            ContentNames.ListingOverride = () => $$"""
                [
                  {"kind":"item","state":"registered","guid":"{{older}}","mod":"a.mod","name":"a.mod.Twig (+1)"},
                  {"kind":"item","state":"registered","guid":"{{bare}}","mod":"a.mod","name":"plain.twig"},
                  {"kind":"item","state":"registered","guid":"{{added}}","mod":"a.mod","name":"Kiln_Registry_items_aaaaaaaa",
                   "definition":{"registryKind":"items","registryId":"a.mod:oak.twig"} }
                ]
                """;
            ContentNames.Read();
            PetDeclared.Lookup = i => ("", i.Value == NewContent.IdOf(added) ? added : i.Value == NewContent.IdOf(bare) ? bare : older, false);
            Define(Pet("mod-a:fox", NewContent.IdOf(older)), "mod-a");
            Define(Pet("mod-a:bear", NewContent.IdOf(added)), "mod-a");
            Define(Pet("mod-a:cat", NewContent.IdOf(bare)), "mod-a");
            Tick();
            var values = Registries.Declared(Costs)!;
            Assert.Equal("a.mod:twig___1_", values.Get<RegistryId>("mod-a:fox.revive", "item").Value);
            Assert.Equal("a.mod:oak.twig", values.Get<RegistryId>("mod-a:bear.revive", "item").Value);
            Assert.Equal("a.mod:plain.twig", values.Get<RegistryId>("mod-a:cat.revive", "item").Value);
            var listing = ContentNames.ListingOverride;
            ContentNames.ListingOverride = () => null;
            ContentNames.Read();
            _clock += 11;
            Tick();
            Assert.Empty(Registries.Declared(Costs)!.Ids);
            ContentNames.ListingOverride = listing;
            ContentNames.Read();
            _clock += 11;
            Tick();
            Assert.Equal(3, Registries.Declared(Costs)!.Ids.Count);
            ContentNames.ListingOverride = () => $$"""
                [{"kind":"item","state":"orphaned","guid":"{{older}}","mod":"a.mod","name":"a.mod.Twig (+1)"}]
                """;
            ContentNames.Read();
            _clock += 11;
            Tick();
            Assert.Empty(Registries.Declared(Costs)!.Ids);
        }
        finally { ContentNames.ResetForTests(); }
    }

    [Fact]
    public void Explicit_registry_ids_are_reserved_before_older_definitions_are_adopted()
    {
        var legacy = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
        var added = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
        var sync = Guid.Parse("cccccccc-0000-4000-8000-000000000003");
        var defs = ContentNames.Parse($$"""
            [
              {"kind":"item","state":"registered","guid":"{{legacy}}","mod":"a.mod","name":"a.mod.Oak.Twig"},
              {"kind":"item","state":"registered","guid":"{{added}}","mod":"a.mod","name":"Kiln_Registry_items_aaaaaaaa",
               "definition":{"registryKind":"items","registryId":"a.mod:oak.twig"} },
              {"kind":"item","state":"registered","guid":"{{sync}}","mod":"a.mod","name":"a.mod.Pine","owner":"server sync"}
            ]
            """);
        Assert.Equal("a.mod:oak.twig-bbbbbbbb", defs[NewContent.IdOf(legacy)].ItemRef);
        Assert.Equal("a.mod:oak.twig", defs[NewContent.IdOf(added)].ItemRef);
        Assert.Null(defs[NewContent.IdOf(sync)].ItemRef);
    }

    [Fact]
    public void A_pending_item_reserves_its_name_without_publishing_a_cost()
    {
        var pending = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
        var live = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
        var added = Guid.Parse("cccccccc-0000-4000-8000-000000000003");
        var other = Guid.Parse("dddddddd-0000-4000-8000-000000000004");
        var defs = ContentNames.Parse($$"""
            [
              {"kind":"item","state":"pending","guid":"{{pending}}","mod":"a.mod","name":"a.mod.Oak.Twig","base":"Base"},
              {"kind":"item","state":"registered","guid":"{{live}}","mod":"a.mod","name":"Oak.Twig","base":"Base"},
              {"kind":"item","state":"registered","guid":"{{other}}","mod":"a.mod","name":"Birch.Twig","base":"Base"},
              {"kind":"item","state":"pending","guid":"{{added}}","mod":"a.mod","name":"Kiln_Registry_items_cccccccc",
               "definition":{"registryKind":"items","registryId":"a.mod:birch.twig","registryFields":{} } }
            ]
            """);
        Assert.Null(defs[NewContent.IdOf(pending)].ItemRef);
        Assert.Null(defs[NewContent.IdOf(added)].ItemRef);
        Assert.Equal("a.mod:oak.twig-bbbbbbbb", defs[NewContent.IdOf(live)].ItemRef);
        Assert.Equal("a.mod:birch.twig-dddddddd", defs[NewContent.IdOf(other)].ItemRef);
    }

    [Fact]
    public void A_retiring_context_does_not_clear_the_replacements_rows_or_write_another_mods_cost()
    {
        var prior = HostAccess.Current;
        var first = HostAccess.CreateContext(new ModInfo("mod-a", "first", "1", _dir), 21, "");
        var next = HostAccess.CreateContext(new ModInfo("mod-a", "next", "1", _dir), 22, "");
        try
        {
            HostAccess.Current = first;
            Assert.Throws<ArgumentException>(() => Pets.Define(Pet("mod-b:fox", 77)));
            Assert.True(Pets.Define(Pet("mod-a:fox", 77)).Ok);
            HostAccess.Current = next;
            Assert.True(Pets.Define(Pet("mod-a:fox", 77)).Ok);
            HostAccess.Current = null;
            first.Retire();
            Tick();
            Assert.Equal(["mod-a:fox.revive"], Registries.Declared(Costs)!.Ids);
            next.Retire();
            Tick();
            Assert.Empty(Registries.Declared(Costs)!.Ids);
        }
        finally
        {
            first.Retire();
            next.Retire();
            HostAccess.Current = prior;
        }
    }

    [Fact]
    public async Task A_mods_load_worker_still_owns_only_its_own_pet_cost()
    {
        var prior = HostAccess.Current;
        var owner = HostAccess.CreateContext(new ModInfo("mod-a", "worker", "1", _dir), 33, "");
        try
        {
            HostAccess.Current = owner;
            var load = Task.Run(() =>
            {
                Assert.Throws<ArgumentException>(() => Pets.Define(Pet("mod-b:fox", 77)));
                Assert.True(Pets.Define(Pet("mod-a:fox", 77)).Ok);
            });
            HostAccess.Current = prior;
            await load;
            Tick();
            Assert.Equal(["mod-a:fox.revive"], Registries.Declared(Costs)!.Ids);
            owner.Retire();
            Tick();
            Assert.Empty(Registries.Declared(Costs)!.Ids);
        }
        finally
        {
            owner.Retire();
            HostAccess.Current = prior;
        }
    }

    [Fact]
    public void A_data_only_block_reset_removes_both_rows_and_keeps_other_definitions()
    {
        Calibrated();
        var find = PetCompiler.FindItem;
        try
        {
            PetCompiler.FindItem = _ => (new ItemId(77), false);
            var mod = new ModBlocks("mod-a", 101) { ManifestClients = "none" };
            Compiler.Lower(mod, "wolf", CostBlock()).Low.CommitAfter();
            Define(Pet("mod-a:other", 88, scale: 2), "mod-a");
            Tick();
            Assert.Single(Registries.Declared(Clearance)!.Ids);
            Assert.Equal(2, Registries.Declared(Costs)!.Ids.Count);
            BlockJson.Unloaded(mod);
            Tick();
            Assert.Null(Pets.Definition("mod-a:wolf"));
            Assert.Equal(["mod-a:other.revive"], Registries.Declared(Costs)!.Ids);
            Assert.Empty(Registries.Declared(Clearance)!.Ids);
        }
        finally { PetCompiler.FindItem = find; }
    }

    // The registries given since `before`, one name per Entries call, sorted; kiln:lootTables aside: a mod's unload resets its
    // blocks, and that gives kiln:lootTables its base (ModBlocks.Reset -> LootTableRegistry.Forget; DeclaredBlockRegistriesTests'
    // subject, not this file's)
    private List<string> GivenSince(Dictionary<string, int> before) => _fake.CallsTo
        .Where(c => c.Key != LootTableRegistry.Name)
        .SelectMany(c => Enumerable.Repeat(c.Key, c.Value - before.GetValueOrDefault(c.Key)))
        .Order(StringComparer.Ordinal)
        .ToList();

    private static PetBlock CostBlock() => new()
    {
        Creature = "game:enemy_wildbeast_wolf",
        Revive = new ReviveBlock { Cost = new ReviveCostBlock("Material_T1_Twigs", 3) },
    };

    [Fact]
    public void Data_blocks_and_later_code_on_one_ledger_leave_together_without_removing_a_new_load()
    {
        var prior = HostAccess.Current;
        var find = PetCompiler.FindItem;
        var id = $"mixed-{Guid.NewGuid():N}";
        var data = AffixBlockFace.TheBlocks.ModFor(id, () => 101);
        var caller = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), 102, "");
        var removed = new List<ulong>();
        ToolFamilyRuntime.TestRemove = (owner, _) => removed.Add(owner);
        try
        {
            HostAccess.Current = null;
            PetCompiler.FindItem = _ => (new ItemId(77), false);
            Put(Path.Combine(_dir, "blocks", "pets.json"), """
                {"pets":{"wolf":{"creature":"game:enemy_wildbeast_wolf","revive":{"cost":{"item":"Material_T1_Twigs","count":3}}}}}
                """);
            Assert.Equal(1, BlockJson.LoadMod(data, _dir));
            Publish(id, "pick", ledger: data);
            PetCompiler.FindItem = _ => null;
            Compiler.Define(data, "fawn", CostBlock());
            var late = Assert.Single(data.ReadyChecks);
            PetCompiler.FindItem = _ => (new ItemId(77), false);
            HostAccess.Current = caller;
            AffixBlockFace.TheBlocks.Define("fox", CostBlock());
            HostAccess.Current = null;
            Assert.Equal(102ul, data.Owner);
            Publish(id, "spade", ledger: data);
            Tick();
            Assert.Equal(2, Registries.Declared(Costs)!.Ids.Count);
            Assert.Equal(2, Registries.Declared(Families)!.Ids.Count);

            var next = new ModBlocks(id, 103);
            Compiler.Define(next, "fox", CostBlock());
            Publish(id, "axe", ledger: next);
            var before = new Dictionary<string, int>(_fake.CallsTo, StringComparer.Ordinal);
            caller.Retire();
            Assert.Equal([Families], GivenSince(before)); // one tool snapshot after both owners leave, and no other registry's
            BlockJson.Unloaded(data);
            Assert.Equal([Families], GivenSince(before)); // a later pass cannot repeat the removal
            Assert.Null(data.DataOwner);
            late(Assert.Fail);
            Assert.Null(Pets.Definition($"{id}:fawn"));
            Tick();
            Assert.Equal([$"{id}:fox.revive"], Registries.Declared(Costs)!.Ids);
            Assert.Equal([ToolId(id, "axe")], Registries.Declared(Families)!.Ids);
            Assert.Equal([101ul, 102ul], removed.Order());
            next.Reset();
            Tick();
            Assert.Empty(Registries.Declared(Costs)!.Ids);
            Assert.Empty(Registries.Declared(Families)!.Ids);
        }
        finally
        {
            caller.Retire();
            HostAccess.Current = prior;
            PetCompiler.FindItem = find;
            ToolFamilyRuntime.Forget(id);
        }
    }

    private const string WolfData = """
        {"pets":{"wolf":{"creature":"game:enemy_wildbeast_wolf","revive":{"cost":{"item":"Material_T1_Twigs","count":3}}}}}
        """;

    private sealed class ListedMod(ModInfo info) : IModsBackend
    {
        private readonly ModEntry _entry = new(info.Id, info.Id, info.Version, info.Directory,
            ModSide.Server, ModState.Loaded, null, [], 0, info);
        public IReadOnlyList<ModEntry> All => [_entry];
        public ModEntry? Get(string id) => id == _entry.Id ? _entry : null;
        public ModSide Side => ModSide.Server;
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_code_only_tool_leaves_when_the_next_load_defines_no_blocks(bool reloadEvent)
    {
        var prior = (HostAccess.Current, ModsBackend.Current);
        var id = $"code-{Guid.NewGuid():N}";
        var first = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), 401, "");
        var next = HostAccess.CreateContext(new ModInfo(id, id, "2", _dir), 402, "");
        var removed = new List<ulong>();
        ToolFamilyRuntime.TestRemove = (owner, _) => removed.Add(owner);
        try
        {
            ModsBackend.Current = new ListedMod(first.Info);
            HostAccess.Current = first;
            AffixBlockFace.TheBlocks.Define("wolf", CostBlock());
            HostAccess.Current = null;
            var ledger = AffixBlockFace.TheBlocks.ModFor(id, () => throw new InvalidOperationException("missing code ledger"));
            Publish(id, "pick", ledger: ledger);
            Assert.Equal([ToolId(id, "pick")], Registries.Declared(Families)!.Ids);

            first.Retire();
            ModsBackend.Current = new ListedMod(next.Info);
            if (reloadEvent) BlocksStartup.Reloaded(new ModReloadedEvent(id, "2", true, []));
            BlocksStartup.FollowMods();
            BlocksStartup.CompileLoaded();
            Assert.Empty(Registries.Declared(Families)!.Ids);
            Assert.Equal([401ul], removed);
            Assert.Null(AffixBlockFace.TheBlocks.Find("wolf", id));
        }
        finally
        {
            first.Retire();
            next.Retire();
            ToolFamilyRuntime.Forget(id);
            (HostAccess.Current, ModsBackend.Current) = prior;
        }
    }

    [Fact]
    public void A_retired_code_caller_cannot_reset_the_replacements_blocks()
    {
        var prior = HostAccess.Current;
        var id = $"late-{Guid.NewGuid():N}";
        var first = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), 405, "");
        var next = HostAccess.CreateContext(new ModInfo(id, id, "2", _dir), 406, "");
        try
        {
            first.Retire();
            HostAccess.Current = next;
            var fox = AffixBlockFace.TheBlocks.Define("fox", CostBlock());
            Publish(id, "pick", owner: 406);
            HostAccess.Current = first;
            Assert.Throws<InvalidOperationException>(() => AffixBlockFace.TheBlocks.Define("late", CostBlock()));
            Assert.Same(fox, AffixBlockFace.TheBlocks.Find("fox", id));
            Assert.Equal([ToolId(id, "pick")], Registries.Declared(Families)!.Ids);
        }
        finally
        {
            HostAccess.Current = prior;
            next.Retire();
            ToolFamilyRuntime.Forget(id);
        }
    }

    [Theory]
    [InlineData(0, 901, true, false)]
    [InlineData(0, 0, true, false)]
    [InlineData(900, 901, true, false)]
    [InlineData(900, 901, false, true)]
    public void Data_and_code_leave_together_even_without_a_core_or_an_initial_context(ulong service, ulong owner, bool adopt, bool late)
    {
        var prior = (HostAccess.Current, ModsBackend.Current, PetCompiler.FindItem);
        var id = $"adopt-{Guid.NewGuid():N}";
        var info = new ModInfo(id, id, "1", _dir);
        var ledger = AffixBlockFace.TheBlocks.ModFor(id, () => service);
        var host = late ? null : HostAccess.CreateContext(info, owner, "");
        try
        {
            Calibrated();
            ModsBackend.Current = new ListedMod(info);
            HostAccess.Current = null;
            PetCompiler.FindItem = _ => (new ItemId(77), false);
            Put(Path.Combine(_dir, "blocks", "pets.json"), WolfData);
            BlocksStartup.CompileLoaded();
            var wolf = Pets.Definition($"{id}:wolf");
            Assert.NotNull(wolf);
            host ??= HostAccess.CreateContext(info, owner, "");
            BlocksStartup.FollowMods();
            BlocksStartup.CompileLoaded();
            Assert.Same(wolf, Pets.Definition($"{id}:wolf"));
            Assert.Equal(service, ledger.Owner);
            if (adopt)
            {
                HostAccess.Current = host;
                AffixBlockFace.TheBlocks.Define("fox", CostBlock());
                HostAccess.Current = null;
            }
            Tick();
            Assert.Equal(adopt ? 2 : 1, Registries.Declared(Costs)!.Ids.Count);
            Assert.Single(Registries.Declared(Clearance)!.Ids);
            host.Retire();
            Tick();
            Assert.Empty(Registries.Declared(Costs)!.Ids);
            Assert.Empty(Registries.Declared(Clearance)!.Ids);
        }
        finally
        {
            host?.Retire();
            BlocksStartup.ResetStartForTests();
            BlockJson.Unloaded(ledger);
            (HostAccess.Current, ModsBackend.Current, PetCompiler.FindItem) = prior;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_service_only_load_is_replaced_even_with_the_same_metadata(bool reloadEvent, bool codeFirst)
    {
        var prior = (HostAccess.Current, ModsBackend.Current, PetCompiler.FindItem);
        var id = $"service-{Guid.NewGuid():N}";
        var ledger = AffixBlockFace.TheBlocks.ModFor(id, () => 905);
        ModContext? next = null;
        try
        {
            Calibrated();
            var file = Path.Combine(_dir, "blocks", "pets.json");
            ModsBackend.Current = new ListedMod(new ModInfo(id, id, "1", _dir));
            HostAccess.Current = null;
            PetCompiler.FindItem = _ => (new ItemId(77), false);
            Put(file, WolfData);
            BlocksStartup.CompileLoaded();
            Publish(id, "pick", ledger: ledger);
            Tick();
            Assert.Equal([$"{id}:wolf.revive"], Registries.Declared(Costs)!.Ids);
            var info = new ModInfo(id, id, "1", _dir);
            ModsBackend.Current = new ListedMod(info);
            Put(file, codeFirst ? """{"pets":{}}""" : WolfData.Replace("\"wolf\"", "\"fox\""));
            if (codeFirst)
            {
                next = HostAccess.CreateContext(info, 906, "");
                HostAccess.Current = next;
                AffixBlockFace.TheBlocks.Define("fox", CostBlock());
                HostAccess.Current = null;
            }
            if (reloadEvent) BlocksStartup.Reloaded(new ModReloadedEvent(id, "1", true, []));
            BlocksStartup.FollowMods();
            BlocksStartup.CompileLoaded();
            Tick();
            Assert.Equal([$"{id}:fox.revive"], Registries.Declared(Costs)!.Ids);
            Assert.Empty(Registries.Declared(Families)!.Ids);
        }
        finally
        {
            next?.Retire();
            BlocksStartup.LoadedAgain(id);
            BlocksStartup.ResetStartForTests();
            (HostAccess.Current, ModsBackend.Current, PetCompiler.FindItem) = prior;
        }
    }

    [Fact]
    public void A_new_code_load_cannot_adopt_the_previous_loads_data_pass()
    {
        var prior = (HostAccess.Current, ModsBackend.Current, PetCompiler.FindItem, BlockJson.RevokeServiceOwner);
        var id = $"data-{Guid.NewGuid():N}";
        var first = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), 411, "");
        var next = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), 412, "");
        var other = HostAccess.CreateContext(new ModInfo("other-" + id, id, "1", _dir), 414, "");
        var ledger = AffixBlockFace.TheBlocks.ModFor(id, () => 413);
        var revoked = new List<ulong>();
        BlockJson.RevokeServiceOwner = owner => { revoked.Add(owner); return true; };
        try
        {
            HostAccess.Current = other;
            PetCompiler.FindItem = _ => (new ItemId(77), false);
            ModsBackend.Current = new ListedMod(first.Info);
            var file = Path.Combine(_dir, "blocks", "pets.json");
            Put(file, WolfData);
            BlocksStartup.CompileLoaded();
            HostAccess.Current = null;
            other.Retire();
            Publish(id, "pick", ledger: ledger);
            Tick();
            Assert.Equal([$"{id}:wolf.revive"], Registries.Declared(Costs)!.Ids);

            // FinishUnload retires the context before replacing the loaded-mod snapshot.
            // A later callback can still ask for the data pass against that snapshot.
            first.Retiring += () => BlocksStartup.CompileLoaded();
            first.Retire();
            Assert.False(ledger.DataLoaded);
            Tick();
            Assert.Empty(Registries.Declared(Costs)!.Ids);
            Put(file, """{"pets":{}}""");
            ModsBackend.Current = new ListedMod(next.Info);
            HostAccess.Current = next;
            AffixBlockFace.TheBlocks.Define("fox", CostBlock());
            HostAccess.Current = null;
            BlocksStartup.Reloaded(new ModReloadedEvent(id, "1", true, []));
            BlocksStartup.FollowMods();
            BlocksStartup.CompileLoaded();
            Tick();
            Assert.True(ledger.DataLoaded);
            Assert.Equal([$"{id}:fox.revive"], Registries.Declared(Costs)!.Ids);
            Assert.Empty(Registries.Declared(Families)!.Ids);
            Assert.Equal([413ul], revoked);
            Assert.Equal(412ul, ledger.Owner);
        }
        finally
        {
            first.Retire();
            next.Retire();
            other.Retire();
            BlocksStartup.ResetStartForTests();
            BlockJson.Unloaded(ledger);
            (HostAccess.Current, ModsBackend.Current, PetCompiler.FindItem, BlockJson.RevokeServiceOwner) = prior;
        }
    }

    [Fact]
    public void An_adopted_service_owner_survives_a_backend_without_revocation_and_retries_on_the_next_load()
    {
        var prior = HostAccess.Current;
        var revoke = BlockJson.RevokeServiceOwner;
        var id = $"retain-{Guid.NewGuid():N}";
        var data = AffixBlockFace.TheBlocks.ModFor(id, () => 201);
        var first = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), 202, "");
        var next = HostAccess.CreateContext(new ModInfo(id, id, "2", _dir), 203, "");
        var attempts = new List<ulong>();
        BlockJson.RevokeServiceOwner = owner => { attempts.Add(owner); return attempts.Count == 2; };
        try
        {
            HostAccess.Current = first;
            AffixBlockFace.TheBlocks.Define("fox", CostBlock());
            BlockJson.Unloaded(data);
            Assert.Equal([201ul], attempts);
            Assert.False(data.OwnedByMod);
            Assert.Equal(201ul, data.Owner);
            HostAccess.Current = next;
            AffixBlockFace.TheBlocks.Define("fox", CostBlock());
            BlocksStartup.Retired(data, 202);
            Assert.Equal(203ul, data.Owner);
            Assert.NotNull(Pets.Definition($"{id}:fox"));
            BlockJson.Unloaded(data);
            BlockJson.Unloaded(data);
            Assert.Equal([201ul, 201ul], attempts);
            Assert.Equal(0ul, data.Owner);
            Assert.Null(Pets.Definition($"{id}:fox"));
        }
        finally
        {
            BlockJson.RevokeServiceOwner = revoke;
            first.Retire();
            next.Retire();
            HostAccess.Current = prior;
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void Reentrant_service_cleanup_cannot_remove_or_adopt_the_new_mod_owner(bool replacing, bool duringReset, bool canRevoke)
    {
        var prior = HostAccess.Current;
        var revoke = BlockJson.RevokeServiceOwner;
        var find = PetCompiler.FindItem;
        var id = $"reenter-{Guid.NewGuid():N}";
        var data = AffixBlockFace.TheBlocks.ModFor(id, () => 301);
        var first = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), 302, "");
        var interrupted = HostAccess.CreateContext(new ModInfo(id, id, "2", _dir), 303, "");
        var next = HostAccess.CreateContext(new ModInfo(id, id, "3", _dir), 304, "");
        var attempts = new List<ulong>();
        void Replace()
        {
            var outer = HostAccess.Current;
            try
            {
                HostAccess.Current = next;
                AffixBlockFace.TheBlocks.Define("bear", CostBlock());
                Publish(id, "axe", ledger: data);
            }
            finally { HostAccess.Current = outer; }
        }
        ToolFamilyRuntime.TestRemove = (owner, _) => { if (duringReset && owner == 301) Replace(); };
        BlockJson.RevokeServiceOwner = owner =>
        {
            attempts.Add(owner);
            if (!duringReset && attempts.Count == 1) Replace();
            return canRevoke || attempts.Count == 2;
        };
        try
        {
            HostAccess.Current = null;
            PetCompiler.FindItem = _ => (new ItemId(77), false);
            Compiler.Define(data, "wolf", CostBlock());
            Publish(id, "pick", ledger: data);
            HostAccess.Current = first;
            AffixBlockFace.TheBlocks.Define("fox", CostBlock());
            Tick();
            Assert.Equal(2, Registries.Declared(Costs)!.Ids.Count);
            HostAccess.Current = interrupted;
            if (replacing)
                Assert.Throws<InvalidOperationException>(() => AffixBlockFace.TheBlocks.Define("late", CostBlock()));
            else BlockJson.Unloaded(data);
            BlocksStartup.Retired(data, 302);
            first.Retire();
            interrupted.Retire();
            Tick();
            Assert.Equal([301ul], attempts);
            Assert.Equal(304ul, data.Owner);
            Assert.True(data.OwnedByMod);
            Assert.Equal(canRevoke ? null : (ulong?)301, data.DataOwner);
            Assert.Equal([$"{id}:bear.revive"], Registries.Declared(Costs)!.Ids);
            Assert.Equal([ToolId(id, "axe")], Registries.Declared(Families)!.Ids);
            BlockJson.Unloaded(data);
            Tick();
            Assert.Equal<ulong>(canRevoke ? [301ul] : [301ul, 301ul], attempts);
            Assert.Empty(Registries.Declared(Costs)!.Ids);
            Assert.Empty(Registries.Declared(Families)!.Ids);
        }
        finally
        {
            BlockJson.RevokeServiceOwner = revoke;
            PetCompiler.FindItem = find;
            first.Retire();
            interrupted.Retire();
            next.Retire();
            HostAccess.Current = prior;
            ToolFamilyRuntime.Forget(id);
        }
    }

    [Fact]
    public void Replacing_one_pending_item_with_another_before_ready_uses_the_last_accepted_cost()
    {
        var find = PetCompiler.FindItem;
        try
        {
            PetCompiler.FindItem = _ => null;
            var mod = new ModBlocks("mod-a", 103);
            Compiler.Define(mod, "wolf", CostBlock());
            Compiler.Define(mod, "fox", CostBlock());
            Compiler.Define(mod, "wolf", CostBlock() with
            {
                Revive = new ReviveBlock { Cost = new ReviveCostBlock("Material_T1_Wood_Logs", 3) },
            });
            Tick();
            Assert.Null(Registries.Declared(Costs)); // no resolved cost has been given yet
            PetCompiler.FindItem = name => (new ItemId(name == "Material_T1_Wood_Logs" ? 77u : 88u), false);
            foreach (var check in mod.ReadyChecks) check(Assert.Fail);
            Tick();
            Assert.Equal(77u, Pets.Definition("mod-a:wolf")!.Revive.Cost!.Item.Value);
            Assert.Equal("game:material_t1_wood_logs", Registries.Declared(Costs)!.Get<string>("mod-a:wolf.revive", "item"));
            Assert.Equal("game:twig", Registries.Declared(Costs)!.Get<string>("mod-a:fox.revive", "item"));
        }
        finally { PetCompiler.FindItem = find; }
    }

    [Fact]
    public void Pending_is_not_a_real_maximum_id_and_a_late_cost_cannot_change_a_replacement()
    {
        var find = PetCompiler.FindItem;
        try
        {
            PetCompiler.FindItem = _ => null;
            _names[uint.MaxValue] = "A_Real_Item";
            var mod = new ModBlocks("mod-a", 103) { ManifestClients = "none" };
            Compiler.Lower(mod, "wolf", CostBlock()).Low.CommitAfter();
            Define(Pet("mod-a:real", uint.MaxValue), "mod-a");
            Tick();
            Assert.Equal(["mod-a:real.revive"], Registries.Declared(Costs)!.Ids);
            Define(Pet("mod-a:wolf", 88, 2), "mod-a");
            PetCompiler.FindItem = _ => (new ItemId(77), false);
            foreach (var check in mod.ReadyChecks) check(Assert.Fail);
            Tick();
            Assert.Equal(88u, Pets.Definition("mod-a:wolf")!.Revive.Cost!.Item.Value);
            Assert.Equal("game:twig", Registries.Declared(Costs)!.Get<string>("mod-a:wolf.revive", "item"));
        }
        finally { PetCompiler.FindItem = find; }
    }

    [Fact]
    public void A_failed_item_read_removes_its_cost_without_blocking_the_other_rows()
    {
        Calibrated();
        Define(Pet("mod-a:wolf", 77), "mod-a");
        Define(Pet("mod-b:cat", 88), "mod-b");
        Tick();
        var lookup = PetDeclared.Lookup;
        PetDeclared.Lookup = i => i.Value == 77 ? throw new InvalidOperationException("unavailable") : lookup(i);
        PetClearance.BodyOf = _ => Wolf with { WalkerRadius = 0.5 };   // the clearance rows change in the same tick
        _clock += 11;
        Tick();
        Assert.Equal(["mod-b:cat.revive"], Registries.Declared(Costs)!.Ids);
        Assert.Empty(Registries.Declared(Clearance)!.Ids);
    }

    // ---- kiln:clearance ----

    private static string Profile(string creature = "game:enemy_wildbeast_wolf", double scale = 1, long game = Build, double h = 1, double v = 2) => new JsonObject
    {
        ["creature"] = creature, ["scale"] = scale, ["game"] = game, ["horizontalSpace"] = h, ["verticalSpace"] = v,
        ["body"] = BodyJson(Wolf), ["calibration"] = new JsonObject { ["lab"] = "test" },
    }.ToJsonString();

    private static string BodyProfile(double scale = 1, double h = 0.5, double v = 2) => new JsonObject
    {
        ["match"] = "body", ["scale"] = scale, ["game"] = Build, ["horizontalSpace"] = h, ["verticalSpace"] = v, ["body"] = BodyJson(Wolf),
        ["calibration"] = new JsonObject { ["lab"] = "test", ["templates"] = new JsonArray("game:a", "game:b", "game:c") },
    }.ToJsonString();

    private static JsonObject BodyJson(PetClearanceBody b) => new()
    {
        ["walkerRadius"] = b.WalkerRadius, ["walkerHeight"] = b.WalkerHeight, ["colliderWidth"] = b.ColliderWidth, ["colliderHeight"] = b.ColliderHeight, ["templateScale"] = 1.0,
    };

    private static string File1(params string[] profiles) => $"{{\"format\": 1, \"profiles\": [{string.Join(",", profiles)}]}}";

    private string ServerFile => Path.Combine(_dir, "server", "clearance.json");
    private string ModFile(string mod) => Path.Combine(_dir, "mods", mod, "pets", "clearance.json");
    private DateTime _written = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        _written = _written.AddSeconds(1);
        File.SetLastWriteTimeUtc(path, _written);
    }

    private void Calibrated()
    {
        PetClearance.SourcesOn = true;
        PetClearance.GameBuild = () => Build;
        PetClearance.BodyOf = _ => Wolf;
        PetClearance.ShippedJson = () => File1(Profile(h: 1, v: 2), Profile("game:enemy_scavenger_hound", 1.5, h: 2, v: 3), BodyProfile());
        PetClearance.ServerFile = () => ServerFile;
        PetClearance.ModFolder = id => Path.Combine(_dir, "mods", id.ToLowerInvariant());
        PetDeclared.ServerWorld = () => true;
    }

    [Fact]
    public void The_accepted_profiles_are_the_entries_by_creature_scale_or_body()
    {
        Calibrated();
        Define(Pet("mod-a:wolf"), "mod-a");
        Define(Pet("mod-a:hound", creature: "game:enemy_scavenger_hound", scale: 1.5), "mod-a");
        Define(Pet("mod-b:boar", creature: "game:enemy_wildbeast_boar"), "mod-b");  // no profile of its own: Kiln's body profile
        Define(Pet("mod-b:bat", creature: "game:enemy_bat", scale: 2), "mod-b");  // no calibration at its scale: none
        Tick();
        var values = Registries.Declared(Clearance)!;
        var body = Assert.Single(values.Ids, id => id.StartsWith("kiln:body_", StringComparison.Ordinal));
        Assert.Matches("^kiln:body_[0-9a-f]{16}$", body);
        Assert.Equal(new[] { "game:enemy_scavenger_hound.s150", "game:enemy_wildbeast_wolf", body }.Order(StringComparer.Ordinal), values.Ids);
        Assert.Equal(new JsonObject { ["scale"] = 1.0, ["build"] = Build, ["horizontalSpace"] = 1.0, ["verticalSpace"] = 2.0, ["byBody"] = false, ["source"] = "kiln" }.ToJsonString(),
            values.Entry("game:enemy_wildbeast_wolf")!.ToJsonString());
        Assert.Equal((1.5, 2.0, 3.0), (values.Get<double>("game:enemy_scavenger_hound.s150", "scale"), values.Get<double>("game:enemy_scavenger_hound.s150", "horizontalSpace"),
            values.Get<double>("game:enemy_scavenger_hound.s150", "verticalSpace")));
        Assert.True(values.Get<bool>(body, "byBody"));
        Assert.Equal(0.5, values.Get<double>(body, "horizontalSpace"));
        Assert.DoesNotContain(_dir, _fake.Text[Clearance], StringComparison.OrdinalIgnoreCase);  // no file paths, no owner data
        Assert.DoesNotContain("clearance.json", _fake.Text[Clearance], StringComparison.Ordinal);
    }

    [Fact]
    public void The_servers_file_then_the_defining_mods_own_answer_and_the_higher_source_is_the_entry()
    {
        Calibrated();
        Put(ModFile("mod-a"), File1(Profile(h: 0.5, v: 1)));  // mod-a's own wolf profile: its pets only
        Put(ModFile("mod-b"), File1(Profile("game:enemy_wildbeast_boar", h: 0.7, v: 1.7)));
        Define(Pet("mod-a:wolf"), "mod-a");
        Define(Pet("mod-b:wolf"), "mod-b");
        Define(Pet("mod-b:boar", creature: "game:enemy_wildbeast_boar"), "mod-b");
        Tick();
        var values = Registries.Declared(Clearance)!;
        Assert.Equal(["game:enemy_wildbeast_boar", "game:enemy_wildbeast_wolf"], values.Ids);  // the boar's own profile before the body profile
        Assert.Equal(("mod", 0.5), (values.Get<string>("game:enemy_wildbeast_wolf", "source"), values.Get<double>("game:enemy_wildbeast_wolf", "horizontalSpace")));
        Assert.Equal(("mod", 0.7), (values.Get<string>("game:enemy_wildbeast_boar", "source"), values.Get<double>("game:enemy_wildbeast_boar", "horizontalSpace")));
        Put(ServerFile, File1(Profile(h: 3, v: 4)));  // the operator's profile wins over the mod's
        _clock += 11;  // read again at the next look
        Tick();
        Assert.Equal(("server", 3.0), (Registries.Declared(Clearance)!.Get<string>("game:enemy_wildbeast_wolf", "source"), Registries.Declared(Clearance)!.Get<double>("game:enemy_wildbeast_wolf", "horizontalSpace")));
        PetsRuntime.ModUnloaded("mod-b");
        Tick();
        Assert.Equal(["game:enemy_wildbeast_wolf"], Registries.Declared(Clearance)!.Ids);
    }

    [Fact]
    public void A_changed_body_or_no_server_world_is_no_clearance_and_another_game_build_keeps_the_measured_one()
    {
        Calibrated();
        Define(Pet("mod-a:wolf"), "mod-a");
        Tick();
        Assert.Single(Registries.Declared(Clearance)!.Ids);
        PetClearance.GameBuild = () => Build + 1;  // a game update: the same body, so the same measurement, with its build
        _clock += 11;
        Tick();
        Assert.Equal((long)Build, Registries.Declared(Clearance)!.Get<long>("game:enemy_wildbeast_wolf", "build"));
        PetClearance.GameBuild = () => null;  // the build is not known
        _clock += 11;
        Tick();
        Assert.Equal((long)Build, Registries.Declared(Clearance)!.Get<long>("game:enemy_wildbeast_wolf", "build"));
        PetClearance.GameBuild = () => Build;
        PetClearance.BodyOf = _ => Wolf with { WalkerRadius = 0.5 };  // the body changed since it was measured
        _clock += 11;
        Tick();
        Assert.Empty(Registries.Declared(Clearance)!.Ids);
        PetClearance.BodyOf = _ => Wolf;
        _clock += 11;
        Tick();
        Assert.Single(Registries.Declared(Clearance)!.Ids);
        PetDeclared.ServerWorld = () => false;  // a game client: its pets walk no routes
        _clock += 11;
        Tick();
        Assert.Empty(Registries.Declared(Clearance)!.Ids);
    }

    [Fact]
    public void A_creature_clash_suffix_survives_scaling_and_server_loss_clears_it_at_once()
    {
        Calibrated();
        const string creature = "game:fox~ab012345";
        PetClearance.ShippedJson = () => File1(Profile(creature, 1.001));
        Define(Pet("mod-a:fox", creature: creature, scale: 1.001), "mod-a");
        Tick();
        Assert.Equal(["game:fox~ab012345.s100.1"], Registries.Declared(Clearance)?.Ids);
        PetDeclared.ServerWorld = () => false;
        Tick();
        Assert.Empty(Registries.Declared(Clearance)!.Ids);
    }

    [Fact]
    public void Build_numbers_are_unsigned_in_the_profile_the_record_and_the_snapshot()
    {
        Calibrated();
        var path = Path.Combine(_dir, "server", "sha.json");
        Put(path, """{"sha256":"sha","side":"server","svn":4294967295}""");
        PetClearance.GameBuild = () => RunningGame.RecordOf(_dir, "sha", "server").Svn;
        PetClearance.ShippedJson = () => File1(Profile(game: uint.MaxValue));
        Define(Pet("mod-a:fox"), "mod-a");
        Tick();
        Assert.Equal(4294967295L, Registries.Declared(Clearance)!.Get<long>("game:enemy_wildbeast_wolf", "build"));
        Put(path, """{"sha256":"sha","side":"server","svn":4294967296}""");
        Assert.Null(PetClearance.GameBuild());
        Assert.Empty(PetClearance.Parse(File1(Profile(game: 4294967296L)), "test", out _));
        _clock += 11;
        Tick();
        Assert.Equal(4294967295L, Registries.Declared(Clearance)!.Get<long>("game:enemy_wildbeast_wolf", "build"));  // an unknown build keeps it
    }

    [Fact]
    public void An_operator_body_beats_both_mod_profiles_and_removal_exposes_the_first_live_definition()
    {
        Calibrated();
        Put(ModFile("mod-a"), File1(Profile(h: 0.4)));
        Put(ModFile("mod-b"), File1(Profile(h: 0.8)));
        Put(ServerFile, File1(BodyProfile(h: 0.3)));
        Define(Pet("mod-b:fox", 88), "mod-b");
        Define(Pet("mod-a:fox", 77), "mod-a");
        _fake.Broken = Costs;
        Tick();
        var clearance = Registries.Declared(Clearance)!;
        var body = Assert.Single(clearance.Ids);
        Assert.True(clearance.Get<bool>(body, "byBody"));
        Assert.Equal("server", clearance.Get<string>(body, "source"));
        File.Delete(ServerFile);
        _fake.Broken = null;
        _clock += 11;
        Tick();
        Assert.Equal(0.4, Registries.Declared(Clearance)!.Get<double>("game:enemy_wildbeast_wolf", "horizontalSpace"));
        Assert.Equal(2, Registries.Declared(Costs)!.Ids.Count);
        PetsRuntime.ModUnloaded("mod-a");
        Tick();
        Assert.Equal(0.8, Registries.Declared(Clearance)!.Get<double>("game:enemy_wildbeast_wolf", "horizontalSpace"));
        PetDeclared.ServerStopped();
        Assert.Empty(Registries.Declared(Clearance)!.Ids);
    }

    [Fact]
    public void A_forced_test_profile_is_no_calibration()
    {
        Calibrated();
        PetClearance.ShippedJson = () => null;
        PetClearance.SetForTests("game:enemy_wildbeast_wolf", 1, new PetClearanceProfile(0.5, 3));
        var wolf = Pet("mod-a:wolf");
        Define(wolf, "mod-a");
        Assert.Equal(new PetClearanceProfile(0.5, 3), PetClearance.For(wolf, out _));  // the pets use it
        Tick();
        Assert.Null(Registries.Declared(Clearance));  // never given: no calibrated entry was ever there
        Assert.Null(PetClearance.Accepted(wolf, out _));
    }
}
