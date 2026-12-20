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
        public string? Refuse;
        public (int Rc, string Text) Declare(ulong owner, string schema) => (0, "{\"ok\":true}");
        public (int Rc, string Text) Entries(ulong owner, string registry, string entries)
        {
            Calls++;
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
    private readonly Dictionary<uint, string?> _names = new() { [77] = "Material_T1_Wood_Logs", [88] = "mod-a.twig", [66] = "" };
    private double _clock;

    public KilnFedRegistriesTests()
    {
        DeclaredNative.TestBackend = _fake;
        ToolFamilyRegistry.ResetForTests();
        ToolFamilyRuntime.TestDefine = (_, _) => (0, 1);
        ToolFamilyRuntime.TestRemove = (_, _) => { };
        ToolFamilyRuntime.TestCapability = name => new Capability(name, CapabilityState.Available, CapabilityReason.None, "", "test");
        ToolFamilyRuntime.TestItemId = _ => 1234;
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        PetCreatures.Source = new NotReady();
        PetDeclared.ItemName = item => _names.TryGetValue(item.Value, out var n) ? n : null;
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
        DeclaredNative.TestBackend = null;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    // ---- kiln:toolFamilies ----

    private static void Publish(string mod, string name, Guid? pool = null, int materials = 0, bool add = false)
    {
        var m = new ModBlocks(mod, 42) { ManifestClients = "mod" };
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
        Assert.Equal(("mod-a:twig", 999), (values.Get<string>("mod-a:hound.revive", "item"), values.Get<int>("mod-a:hound.revive", "count")));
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
        Define(Pet("mod-a:wolf~2", 77, 1), "mod-a");  // a definition id the declared host cannot hold
        Tick();
        Assert.Equal(["mod-a:wolf.revive"], Registries.Declared(Costs)!.Ids);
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

    // ---- kiln:clearance ----

    private static string Profile(string creature = "game:enemy_wildbeast_wolf", double scale = 1, int game = Build, double h = 1, double v = 2) => new JsonObject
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
    public void Another_game_build_a_changed_body_or_no_server_world_is_no_clearance()
    {
        Calibrated();
        Define(Pet("mod-a:wolf"), "mod-a");
        Tick();
        Assert.Single(Registries.Declared(Clearance)!.Ids);
        PetClearance.GameBuild = () => Build + 1;  // a game update: the calibration is for another build
        _clock += 11;
        Tick();
        Assert.Empty(Registries.Declared(Clearance)!.Ids);
        PetClearance.GameBuild = () => null;  // the build is not known
        _clock += 11;
        Tick();
        Assert.Empty(Registries.Declared(Clearance)!.Ids);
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
