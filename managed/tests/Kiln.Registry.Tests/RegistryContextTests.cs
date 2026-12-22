// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registries;
using Xunit;

namespace Kiln.RegistryTests;

// One collection with RegistryViewsTests: its AStartWithAViewReaderWarmsTheCatalogOffTheTick calls RegistryRuntime.PublishReady,
// and run beside ReadyFromANativeThreadIsDeliveredThroughTheOwnersScheduler that ready also reached its process-wide
// DataRegistry.Ready handler, which then found two queued calls instead of one (failed once in check.sh on hz1, 32.37).
// RegistryDeclaredTests is in it too: every class that swaps the process-wide Backend.Current runs in this one collection
[Collection("registry views")]
public sealed class RegistryContextTests
{
    private static ModContext Mod() => HostAccess.CreateContext(new ModInfo("test", "Test", "1.0.0", "."), 77, ".");
    private static RegistryContext Frame(ModContext mod, RegistryEntryPoint point = RegistryEntryPoint.GameStart,
        RegistryPhase phase = RegistryPhase.Alter, RegistryWorld? world = null) =>
        new(mod, point, phase, world, "test-code", (_, _, _) => "10", (_, _) => new[] { "game:wood" });

    [Fact]
    public void TypedCellsBufferStableIrAndExpireWithTheirContext()
    {
        var context = Frame(Mod());
        using var scope = context.Enter();
        var registry = DataRegistry.For(context);
        var item = registry.Items["game:wood"];
        Assert.Equal(10, item.MaxStack);
        item.MaxStack = 500;
        Assert.Equal(500, item.MaxStack);
        var ir = JsonNode.Parse(context.CaptureIr()!)!;
        Assert.Equal("test", ir["mod"]!.GetValue<string>());
        Assert.Equal("alter", ir["stage"]!.GetValue<string>());
        Assert.Equal("items", ir["edits"]![0]!["registry"]!.GetValue<string>());
        Assert.Equal("maxStack", ir["edits"]![0]!["field"]!.GetValue<string>());
        Assert.Equal(500, ir["edits"]![0]!["op"]!.GetValue<int>());
        context.Close();
        Assert.Equal(RegistryContextError.Closed, Assert.Throws<RegistryContextException>(() => DataRegistry.For(context)).Code);
        Assert.Equal(RegistryContextError.Closed, Assert.Throws<RegistryContextException>(() => item.MaxStack).Code);
        Assert.Equal(RegistryContextError.Closed, Assert.Throws<RegistryContextException>(() => item.MaxStack = 20).Code);
    }

    // dev.32: the skills and stations registries are typed entries like the others: a node's cost reads and edits, its kind and
    // unlocked ability read; a station is read-only (no setter), its item a Kiln id.
    [Fact]
    public void SkillsAndStationsAreTypedEntries()
    {
        var context = new RegistryContext(Mod(), RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "test-code",
            (registry, _, field) => (registry, field) switch
            {
                ("skills", "cost") => "3", ("skills", "kind") => "\"active\"", ("skills", "class") => "\"neutral\"",
                ("stations", "npc") => "true", ("stations", "item") => "\"game:npc_crafter_blacksmith01\"", _ => "null",
            }, (_, _) => new[] { "game:skill_4475e8dd" });
        using var scope = context.Enter();
        var registry = DataRegistry.For(context);
        var node = registry.Skills["game:skill_4475e8dd"];
        Assert.Equal(3, node.Cost);
        Assert.Equal(SkillNodeKind.Active, node.Kind);
        Assert.Equal(SkillNodeClass.Neutral, node.Class);
        Assert.Null(node.Unlocks);
        node.Cost = 0;
        Assert.Equal(0, node.Cost);
        var station = registry.Stations["game:npc_crafter_blacksmith01"];
        Assert.True(station.Npc);
        Assert.Equal(new RegistryId("game:npc_crafter_blacksmith01"), station.Item);
        Assert.Null(typeof(StationEntry).GetProperty(nameof(StationEntry.Npc))!.SetMethod);
        var ir = JsonNode.Parse(context.CaptureIr()!)!;
        var edit = Assert.Single(ir["edits"]!.AsArray())!;
        Assert.Equal("skills", edit["registry"]!.GetValue<string>());
        Assert.Equal("cost", edit["field"]!.GetValue<string>());
        Assert.Equal(0, edit["op"]!.GetValue<int>());
    }

    // dev.32 R2d: buffs.configs, the raw map: every config by id with its kind; an edit names one key and is typed by its kind on
    // the entry (a whole number, a number, a time, a bool, an enum's own name); a reference is read only; a key the buff does not
    // carry is refused; the untyped entry reads and sets keys by path; the callback reads its own key edit back
    [Fact]
    public void BuffConfigsAreARawMapByConfigId()
    {
        const string map = """
            {"0x33333333": {"kind": "sint32", "value": 7}, "0x765574f2": {"kind": "time", "value": 0.9},
             "0xc24ecbbb": {"kind": "float", "value": 0.5}, "0xe5254945": {"kind": "enum", "value": "Small", "values": ["None", "Small", "Big"]},
             "0x5adb2644": {"kind": "reference", "value": "11ba3313-8166-481a-933f-000000000001"}, "0x11111111": {"kind": "bool", "value": false}}
            """;
        var context = new RegistryContext(Mod(), RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "test-code",
            (registry, _, field) => (registry, field) switch { ("buffs", "configs") => map, _ => "null" }, (_, _) => new[] { "game:buff_748645cd" });
        using var scope = context.Enter();
        var registry = DataRegistry.For(context);
        var configs = registry.Buffs["game:buff_748645cd"].Configs;
        Assert.Equal(6, configs.Count);
        Assert.Equal(new uint[] { 0x11111111, 0x33333333, 0x5adb2644, 0x765574f2, 0xc24ecbbb, 0xe5254945 }, configs.Keys);
        Assert.Equal(RegistryRawKind.Sint32, configs[0x33333333]!.Value.Kind);
        Assert.Equal(7L, configs[0x33333333]!.Value.Value);
        Assert.Equal(TimeSpan.FromSeconds(0.9), configs[0x765574f2]!.Value.Value);
        Assert.Equal(new[] { "None", "Small", "Big" }, configs[0xe5254945]!.Value.Values);
        Assert.False(configs[0x5adb2644]!.Value.Writable);
        Assert.Null(configs[0x44444444]);
        configs.Set(0x33333333, 9);
        configs.Set(0x765574f2, TimeSpan.FromSeconds(0.5));
        configs.Set(0xc24ecbbb, 0.75);
        configs.Set(0xe5254945, "Big");
        configs.Set(0x11111111, true);
        Assert.Equal(9L, configs[0x33333333]!.Value.Value);  // the callback reads its own edit
        Assert.Throws<ArgumentException>(() => configs.Set(0x33333333, 9.5));           // a whole-number config: a fraction is no value
        Assert.Throws<ArgumentException>(() => configs.Set(0xe5254945, "Huge"));        // not one of the config's names
        Assert.Throws<ArgumentException>(() => configs.Set(0x5adb2644, "game:buff_x"));  // a reference: read only
        Assert.Throws<ArgumentException>(() => configs.Set(0x44444444, 1));             // a config the buff does not carry
        Assert.Throws<ArgumentException>(() => configs.Set(0x765574f2, 1.0));           // a time takes a TimeSpan
        var any = registry.Entries("buffs")["game:buff_748645cd"];
        Assert.Equal(TimeSpan.FromSeconds(0.5), any.Get("configs.0x765574f2"));
        Assert.IsType<RegistryRawMap>(any.Get("configs"));
        Assert.Null(any.Get("configs.0x44444444"));
        any.Set("configs.0x765574f2", 0.25);  // seconds for a time config, by its kind
        Assert.Throws<ArgumentException>(() => any.Set("configs", 1));
        Assert.Equal(RegistryFieldType.Map, any.Spec("configs.0x765574f2").Type);
        // review: "<named field>.0x<8 hex>" is no field: never read or set as that named field
        Assert.Throws<ArgumentException>(() => any.Set("duration.0x12345678", 5.0));
        Assert.Throws<ArgumentException>(() => any.Get("magnitude.0xfe2ff8bc"));
        Assert.Throws<ArgumentException>(() => any.Spec("tick.interval.0x765574f2"));
        var edits = JsonNode.Parse(context.CaptureIr()!)!["edits"]!.AsArray();
        Assert.Equal(new[] { "configs.0x33333333", "configs.0x765574f2", "configs.0xc24ecbbb", "configs.0xe5254945", "configs.0x11111111", "configs.0x765574f2" },
                     edits.Select(e => e!["field"]!.GetValue<string>()).ToArray());
        Assert.Equal(9, edits[0]!["op"]!.GetValue<double>());
        Assert.Equal(0.5, edits[1]!["op"]!.GetValue<double>());
        Assert.Equal("Big", edits[3]!["op"]!.GetValue<string>());
        Assert.True(edits[4]!["op"]!.GetValue<bool>());
        Assert.Equal(0.25, edits[5]!["op"]!.GetValue<double>());
    }

    // attr-gear R2: items.configs adds keys: a number for a key the item lacks is an edit (typed by the config's storage where it is
    // written, a fraction on a whole number refused there), read back in the callback; buffs.configs still adds none. The weapon
    // fields are one line each.
    [Fact]
    public void ItemConfigsAddAKeyTheItemLacks()
    {
        const string map = """{"0x9d74c0c0": {"kind": "sint32", "value": 40, "field": "bonus.health"}}""";
        const string id = "game:weapon_t1_2h_greatsword_01";
        var context = new RegistryContext(Mod(), RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "test-code",
            (registry, _, field) => (registry, field) switch { ("items", "configs") => map, _ => "null" }, (_, _) => new[] { id });
        using var scope = context.Enter();
        var registry = DataRegistry.For(context);
        var configs = registry.Items[id].Configs;
        Assert.True(configs.AddsKeys);
        Assert.True(RegistrySchema.Find("items.configs")!.AddsKeys);
        Assert.False(RegistrySchema.Find("buffs.configs")!.AddsKeys);
        Assert.Null(configs[0x7a1297c6]);
        configs.Set(0x7a1297c6, 0.08);  // melee critical chance, on an item without it
        Assert.Equal(0.08, configs[0x7a1297c6]!.Value.Value);  // the callback reads its own add
        Assert.Throws<ArgumentException>(() => configs.Set(0x7a1297c6, TimeSpan.FromSeconds(1)));  // an added key takes a number
        registry.Entries("items")[id].Set("configs.0x0f614860", 0.1);  // the untyped entry adds the same way
        var item = registry.Items[id];
        item.Overcharge = 0.4;
        item.DrawTime = 0.6;
        item.AttackSpeed = 1.25;
        var edits = JsonNode.Parse(context.CaptureIr()!)!["edits"]!.AsArray();
        Assert.Equal(new[] { "configs.0x7a1297c6", "configs.0x0f614860", "overcharge", "drawTime", "attackSpeed" },
                     edits.Select(e => e!["field"]!.GetValue<string>()).ToArray());
        Assert.Equal(0.08, edits[0]!["op"]!.GetValue<double>());
        Assert.Equal(1.25, edits[4]!["op"]!.GetValue<double>());
    }

    // review of lane modattr-equip: a mod attribute's bonus (EquipBonusRegistry) is written by the attribute's key, as a data pack names it
    // ("configs.mymod:echo": the native reader resolves it to the id, knows it is a mod attribute's before its definition and refuses one
    // whose id is a game config's too), read back by the id's place; another registry's map keeps the hex key
    [Fact]
    public void A_mod_attribute_bonus_is_written_by_its_key()
    {
        const string id = "game:weapon_t1_1h_sword_01";
        var context = new RegistryContext(Mod(), RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "test-code",
            (registry, _, field) => (registry, field) switch { ("items", "configs") => "{}", ("buffs", "configs") => "{}", _ => "null" }, (_, _) => new[] { id });
        using var scope = context.Enter();
        var registry = DataRegistry.For(context);
        var configs = registry.Items[id].Configs;
        configs.SetModKey(0xb7542956, "modattr-equip-edits:echo", 0.1, add: false);
        configs.SetModKey(0x3f6fba92, "modattr-equip-edits:focus:base", 2, add: true);
        Assert.Equal(0.1, configs[0xb7542956]!.Value.Value);   // the callback reads its own edits by the id
        Assert.Equal(2.0, configs[0x3f6fba92]!.Value.Value);
        Assert.Throws<ArgumentException>(() => configs.SetModKey(0xb7542956, "modattr-equip-edits:echo", double.NaN, add: false));
        var edits = JsonNode.Parse(context.CaptureIr()!)!["edits"]!.AsArray();
        Assert.Equal(new[] { "configs.modattr-equip-edits:echo", "configs.modattr-equip-edits:focus:base" }, edits.Select(e => e!["field"]!.GetValue<string>()).ToArray());
        Assert.Equal(0.1, edits[0]!["op"]!.GetValue<double>());
        Assert.Equal(2.0, edits[1]!["op"]!["add"]!.GetValue<double>());
    }

    // review of R2d: a raw map key that is a named field's place on the entry (the read marks its cell with "field") and that field
    // are one value: a write through either name reads back through both in the same callback; a key no named field names is its own
    [Fact]
    public void ARawKeyAndItsNamedFieldReadBackAsOneValue()
    {
        const string map = """
            {"0xfe2ff8bc": {"kind": "sint32", "value": 3, "field": "magnitude"}, "0x765574f2": {"kind": "time", "value": 0.9, "field": "tick.interval"},
             "0x33333333": {"kind": "sint32", "value": 7}}
            """;
        var context = new RegistryContext(Mod(), RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "test-code",
            (registry, _, field) => (registry, field) switch
            {
                ("buffs", "configs") => map, ("buffs", "magnitude") => "3", ("buffs", "tick.interval") => "0.9", _ => "null",
            }, (_, _) => new[] { "game:buff_748645cd" });
        using var scope = context.Enter();
        var burn = DataRegistry.For(context).Buffs["game:buff_748645cd"];
        burn.Magnitude = 5;
        Assert.Equal(5L, burn.Configs[0xfe2ff8bc]!.Value.Value);  // the named field's edit, read through its key
        burn.Configs.Set(0x765574f2, TimeSpan.FromSeconds(0.5));
        Assert.Equal(TimeSpan.FromSeconds(0.5), burn.Tick.Interval);  // the key's edit, read through its named field
        burn.Configs.Set(0xfe2ff8bc, 6);
        Assert.Equal(6.0, burn.Magnitude);
        burn.Configs.Set(0x33333333, 8);  // a key no named field names changes no named field
        Assert.Equal(6.0, burn.Magnitude);
        Assert.Equal(TimeSpan.FromSeconds(0.5), burn.Tick.Interval);
        Assert.Equal(8L, burn.Configs[0x33333333]!.Value.Value);
    }

    // dev.32 (registry-r3b): the world rules and limits singletons are typed entries; a list of boxes clears, a bound and a limit
    // are numbers, each a restart field
    [Fact]
    public void WorldDifficultyAndLimitsAreTypedSingletons()
    {
        var context = new RegistryContext(Mod(), RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "test-code",
            (_, _, field) => field switch { "noBuildZones" => "[]", "enemyDamageFactor.max" => "2.5", "maxAltars" => "16", _ => "50" },
            (_, _) => new[] { "game:world" });
        using var scope = context.Enter();
        var registry = DataRegistry.For(context);
        registry.Alter(view =>
        {
            view.World.NoBuildZones.Clear();
            view.Difficulty.EnemyDamageFactor.Max = 100;
            view.Limits.MaxAltars = 24;
            view.Limits.GiftingRange = 500;
        });
        var ir = JsonNode.Parse(context.CaptureIr()!)!;
        var edits = ir["edits"]!.AsArray();
        Assert.Contains(edits, e => e!["registry"]!.GetValue<string>() == "world" && e["field"]!.GetValue<string>() == "noBuildZones" &&
                                    e["select"]!.GetValue<string>() == "game:world" && e["list"] is not null);
        Assert.Contains(edits, e => e!["registry"]!.GetValue<string>() == "difficulty" && e["field"]!.GetValue<string>() == "enemyDamageFactor.max" &&
                                    e["op"]!.GetValue<double>() == 100);
        Assert.Contains(edits, e => e!["registry"]!.GetValue<string>() == "limits" && e["field"]!.GetValue<string>() == "maxAltars" &&
                                    e["op"]!.GetValue<int>() == 24);
        Assert.Equal(RegistryApplies.Restart, RegistrySchema.Find("limits.giftingRange")!.Applies);
        Assert.Equal("restart", RegistrySchema.Find("world.noBuildZones")!.JoinedClient);
        context.Close();
    }

    // owner 2026-11-27 (review of OWNER-CALLS): any value a mod sets survives a restart (Kiln widens the bound as the mod's layer),
    // so each difficulty bound field reaches what the game's own type holds: a factor's float32, a duration's 64-bit nanoseconds
    // (in whole seconds), flameLevelFogRemoval's byte
    [Fact]
    public void DifficultyBoundsReachTheirValueTypesOwnLimits()
    {
        var fields = RegistrySchema.Fields.Where(f => f.Registry == "difficulty").ToList();
        Assert.Equal(54, fields.Count);
        foreach (var f in fields)
        {
            var (lo, hi) = f.Type switch
            {
                RegistryFieldType.Float => (-(double)float.MaxValue, (double)float.MaxValue),
                RegistryFieldType.Time => (-9223372036.0, 9223372036.0),
                RegistryFieldType.Int => (0.0, 255.0),
                _ => throw new InvalidOperationException($"{f.Field}: {f.Type}"),
            };
            Assert.True(f.Min == lo && f.Max == hi, $"{f.Field}: {f.Min}..{f.Max}, the type holds {lo}..{hi}");
        }
        Assert.Equal("0.1.1", RegistrySchema.Versions["difficulty"]);
    }

    // 0.2.0-dev.32: the singleton loot rules and the keyed random loot tables record edits in Kiln names and shapes
    [Fact]
    public void LootRulesAndRandomLootRecordKilnShapedEdits()
    {
        var context = new RegistryContext(Mod(), RegistryEntryPoint.WorldLoad, RegistryPhase.Alter, null, "test-code",
            (registry, id, field) => field.EndsWith(".mode", StringComparison.Ordinal) ? "\"none\"" : "5.29",
            (registry, _) => registry == "randomLoot" ? new[] { "game:labels_80943338", "game:world_509feadb_0" } : new[] { "game:loot" });
        using var scope = context.Enter();
        var r = DataRegistry.For(context);
        Assert.Equal(5.29, r.LootRules.RarityWeights.Legendary);
        r.LootRules.RarityWeights.Legendary = 84.64;
        Assert.Equal(new[] { "game:labels_80943338", "game:world_509feadb_0" }, r.RandomLoot.Select("*").Select(t => t.Id.Value));
        var t = r.RandomLoot["game:world_509feadb_0"];
        Assert.Equal(RandomLootMode.None, t.Level.Mode);
        t.Level.Mode = RandomLootMode.Set;
        t.Level.Value = 25;
        t.Rarity.Epic.Weight = 320;
        var edits = JsonNode.Parse(context.CaptureIr()!)!["edits"]!.AsArray();
        Assert.Equal(("lootRules", "game:loot", "rarityWeights.legendary"), Edit(edits[0]!));
        Assert.Equal(84.64, edits[0]!["op"]!.GetValue<double>());
        Assert.Equal(("randomLoot", "game:world_509feadb_0", "level.mode"), Edit(edits[1]!));
        Assert.Equal("set", edits[1]!["op"]!.GetValue<string>());
        Assert.Equal(("randomLoot", "game:world_509feadb_0", "rarity.epic.weight"), Edit(edits[3]!));
        context.Close();
        static (string, string, string) Edit(JsonNode e) => (e["registry"]!.GetValue<string>(), e["select"]!.GetValue<string>(), e["field"]!.GetValue<string>());
    }

    // owner 2026-11-26 ("make it a registry"): one call's cap is per registry (RegistrySchema.EditsPerCall). A call over it is
    // never thrown in the mod's code (a caught exception used to cut the call at 4096, an uncaught one dropped the whole pass):
    // the stage keeps one edit past the cap so Kiln refuses the call whole at submit, and the mod's log names the count.
    private sealed class LogBackend : IKilnBackend
    {
        public readonly List<string> Lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { lock (Lines) Lines.Add($"{level}: {text}"); }
        public nint Service(string name, uint minVersion) => 0;
    }
    [Fact]
    public void EditCapsArePerRegistryAndAnOverCapCallIsNeverThrown()
    {
        Assert.Equal(16384, RegistrySchema.EditsPerCall["randomLoot"]);
        Assert.Equal(4096, RegistrySchema.EditsPerCall["lootRules"]);
        foreach (var shipped in new[] { "items", "recipes", "loot", "drops", "balance" }) Assert.Equal(4096, RegistrySchema.EditsPerCall[shipped]);
        var backend = Backend.Current; var log = new LogBackend(); Backend.Current = log;
        try
        {
            RegistryContext Context() => new(Mod(), RegistryEntryPoint.WorldLoad, RegistryPhase.Alter, null, "test-code",
                (registry, id, field) => field.EndsWith(".mode", StringComparison.Ordinal) ? "\"none\"" : "1", (_, _) => new[] { "game:world_509feadb_38db0fdc" });
            // under: a Loot Rarity Leveler sized call (more than 4096 edits in all, each registry within its own cap)
            var context = Context();
            using (context.Enter())
            {
                var r = DataRegistry.For(context);
                var table = r.RandomLoot["game:world_509feadb_38db0fdc"];
                for (int i = 0; i < 6000; ++i) table.Level.Value = i;
                for (int i = 0; i < 4096; ++i) r.LootRules.RarityWeights.Common = i;
                Assert.Equal(10096, JsonNode.Parse(context.CaptureIr()!)!["edits"]!.AsArray().Count);
            }
            context.Close();
            List<string> Mine() { lock (log.Lines) return log.Lines.Where(l => l.Contains("edits in one call", StringComparison.Ordinal)).ToList(); }
            Assert.Empty(Mine());
            // over: no exception in the mod's code; the call keeps one edit past randomLoot's cap (Kiln refuses it whole) and
            // the mod's log names the count and the cap
            context = Context();
            using (context.Enter())
            {
                var r = DataRegistry.For(context);
                var table = r.RandomLoot["game:world_509feadb_38db0fdc"];
                for (int i = 0; i < 20000; ++i) table.Level.Value = i;
                r.LootRules.RarityWeights.Common = 2;
                var edits = JsonNode.Parse(context.CaptureIr()!)!["edits"]!.AsArray();
                Assert.Equal(16385 + 1, edits.Count);
                Assert.Equal(16385, edits.Count(e => e!["registry"]!.GetValue<string>() == "randomLoot"));
            }
            context.Close();
            var line = Assert.Single(Mine());
            Assert.Contains("OnRegistry WorldLoad Alter: 20000 randomLoot edits in one call, over its cap of 16384 edits per call", line);
            Assert.Contains("Kiln refuses this call whole", line);
            Assert.StartsWith("Warn", line);
        }
        finally { Backend.Current = backend; }
    }

    // Registry.Reauthor inside a pass would queue that pass again from the pass itself: on every tick for ever when a mod
    // asks in each OnRegistry. It is asked for when settings or game state change, outside the callbacks: refused inside.
    [Fact]
    public void ReauthorInsideARegistryCallbackIsRefusedAndNeverQueued()
    {
        var backend = Backend.Current; var log = new LogBackend(); Backend.Current = log;
        var previous = RegistryRuntime.Reauthor; var queued = 0;
        RegistryRuntime.Reauthor = (_, _) => { ++queued; return null; };
        var mod = Mod();
        try
        {
            var context = new RegistryContext(mod, RegistryEntryPoint.WorldLoad, RegistryPhase.Alter, null, "test-code", (_, _, _) => "1", (_, _) => []);
            using (context.Enter())
            {
                var refused = Registries.Reauthor();
                Assert.False(refused.Ok);
                Assert.StartsWith("it is asked for outside OnRegistry", refused.Reason);  // the reason comes back (dev.32 api-shape), not only in kiln.log
            }
            context.Close();
            Assert.Equal(0, queued);
            lock (log.Lines) Assert.Contains(log.Lines, l => l.Contains("Reauthor (WorldLoad) was not queued: it is asked for outside OnRegistry", StringComparison.Ordinal));
            HostAccess.Current = mod;
            try { Assert.Equal(new RegistryReauthorResult(true, null), Registries.Reauthor()); } finally { HostAccess.Current = null; }
            Assert.Equal(1, queued);
        }
        finally { RegistryRuntime.Reauthor = previous; Backend.Current = backend; mod.Retire(); }
    }

    [Fact]
    public void UnloadedOwnerFailsBeforeAnyBackendAccess()
    {
        var mod = Mod(); var context = Frame(mod);
        using var scope = context.Enter();
        var item = DataRegistry.For(context).Items["game:wood"];
        mod.Retire();
        Assert.Equal(RegistryContextError.Unloaded, Assert.Throws<RegistryContextException>(() => item.MaxStack).Code);
        context.Close();
    }

    [Fact]
    public void CallbackContextCannotBeUsedFromAnotherThread()
    {
        var context = Frame(Mod());
        using var scope = context.Enter();
        Exception? failure = null;
        var thread = new Thread(() => failure = Record.Exception(() => DataRegistry.For(context)));
        thread.Start(); thread.Join();
        Assert.Equal(RegistryContextError.WrongThread, Assert.IsType<RegistryContextException>(failure).Code);
        context.Close();
    }

    [Theory]
    [InlineData(RegistryEntryPoint.GameStart)]
    [InlineData(RegistryEntryPoint.ModLoad)]
    public void EarlyPointsCannotReadWorldSettingsEvenIfAWorldExists(RegistryEntryPoint point)
    {
        var context = Frame(Mod(), point, world: new RegistryWorld(123, WorldKind.Server, "world-a"));
        using var scope = context.Enter();
        Assert.Equal(RegistryContextError.WorldSettingsUnavailable,
            Assert.Throws<RegistryContextException>(() => Config.RegisterWorld<Settings>()).Code);
        context.Close();
    }

    [Fact]
    public void PointWorldAndObservedSettingsContributeToIdentity()
    {
        var mod = Mod();
        var a = Frame(mod, RegistryEntryPoint.WorldLoad, world: new RegistryWorld(1, WorldKind.Server, "a"));
        var b = Frame(mod, RegistryEntryPoint.WorldLoad, world: new RegistryWorld(2, WorldKind.Server, "b"));
        var c = Frame(mod, RegistryEntryPoint.HotReload, world: new RegistryWorld(1, WorldKind.Server, "a"));
        Assert.NotEqual(a.Identity, b.Identity); Assert.NotEqual(a.Identity, c.Identity);
        var before = a.Identity;
        a.ObserveSettings("test", "{\"value\":1}");
        Assert.NotEqual(before, a.Identity);
        a.Close(); b.Close(); c.Close();
    }

    [Fact]
    public void GlobalSettingsAreReadOnlyInputsAndAutomaticallyAffectIdentity()
    {
        var context = Frame(Mod());
        using var scope = context.Enter();
        var before = context.Identity;
        var settings = Config.Register<Settings>(name: "registry-input");
        Assert.Equal(3, settings.Value.Value);
        Assert.NotEqual(before, context.Identity);
        Assert.DoesNotContain(Config.All, file => ReferenceEquals(file, settings));
        Assert.Equal(RegistryContextError.ReadOnly, Assert.Throws<RegistryContextException>(() => settings.Save()).Code);
        context.Close();
    }

    [Fact]
    public void RepeatedReadsOfOneSettingsInputDoNotChangeItsIdentity()
    {
        var context = Frame(Mod()); using var scope = context.Enter();
        var settings = Config.Register<Settings>(name: "repeated-input");
        _ = settings.Value; var identity = context.Identity;
        for (var i = 0; i < 10; ++i) _ = settings.Value;
        Assert.Equal(identity, context.Identity); context.Close();
    }
    [Fact]
    public void InputLoadingObservesOnlyTheCompleteValidatedSettingsOnce()
    {
        var root = Directory.CreateTempSubdirectory("registry-input-").FullName;
        var previous = KilnPaths.Root; Config.Reset();
        KilnPaths.Root = root; KilnPaths.Config = null!;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            File.WriteAllText(Path.Combine(root, "config", "test-complete-input.json"), "{\"value\":9}");
            var owner = Mod(); var context = Frame(owner); ModConfig<Settings> input; string identity;
            using (context.Enter())
            {
                input = Config.Register<Settings>(name: "complete-input");
                Assert.Equal(9, input.Value.Value);
                identity = context.Identity; context.Close();
            }
            var expected = Frame(owner);
            expected.ObserveSettings(input.Id, input.ValuesJson());
            Assert.Equal(expected.Identity, identity); expected.Close(); owner.Retire();
        }
        finally { Config.Reset(); KilnPaths.Root = previous; KilnPaths.Config = null!; Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(RegistryPhase.Add)]
    [InlineData(RegistryPhase.Final)]
    public void ReadOnlyFieldsAreRejectedBeforeAWriteIsIgnoredInAnotherPass(RegistryPhase phase)
    {
        var context = Frame(Mod(), phase: phase); using var scope = context.Enter();
        var registry = DataRegistry.For(context); var field = RegistrySchema.Find("items.hasArmor")!;
        Assert.Throws<ArgumentException>(() => registry.Cells("items", "game:wood").Set(field.Id, -1, true));
        Assert.Throws<ArgumentException>(() => registry.Cells("items", "game:wood").ListOp(field.Id, RegistryListOp.Clear, []));
        Assert.Null(context.CaptureIr()); context.Close();
    }
    [Fact]
    public void ManualFinalHelperWritesOneAlterTransaction()
    {
        var context = Frame(Mod(), RegistryEntryPoint.Manual, world: new RegistryWorld(1, WorldKind.Server, "a"));
        using var scope = context.Enter();
        DataRegistry.For(context).Final(view => view.Items["game:wood"].MaxStack = 20);
        var ir = JsonNode.Parse(context.CaptureIr()!)!;
        Assert.Equal("alter", ir["stage"]!.GetValue<string>()); Assert.Single(ir["edits"]!.AsArray());
        context.Close();
    }
    [Fact]
    public void ResolvedViewsCannotWriteEvenInTheAlterPass()
    {
        var owner = Mod();
        var context = new RegistryContext(owner, RegistryEntryPoint.Manual, RegistryPhase.Alter, null, "read",
            (_, _, _) => "10", (_, _) => new[] { "game:wood" }) { ReadOnly = true };
        using var scope = context.Enter();
        var item = DataRegistry.For(context).Items["game:wood"];
        Assert.Equal(RegistryContextError.ReadOnly, Assert.Throws<RegistryContextException>(() => item.MaxStack = 20).Code);
        context.Close();
    }

    // review4 recheck nit: a bulk author pays one world check per tick step, not one native status call per cell.
    [Fact]
    public void AWorldBoundContextChecksItsWorldOncePerStep()
    {
        var owner = Mod(); ulong token = 1, step = 7; var checks = 0;
        var context = new RegistryContext(owner, RegistryEntryPoint.WorldLoad, RegistryPhase.Alter,
            new RegistryWorld(1, WorldKind.Server, "a"), "world", (_, _, _) => "10", (_, _) => new[] { "game:wood" })
            { CurrentWorldToken = () => { ++checks; return token; }, CurrentStep = () => step };
        using var scope = context.Enter();
        var item = DataRegistry.For(context).Items["game:wood"];
        for (var i = 0; i < 100; ++i) Assert.Equal(10, item.MaxStack);
        Assert.Equal(1, checks);
        token = 2; step = 8;  // the next step: checked again, and the world changed
        Assert.Equal(RegistryContextError.WorldChanged, Assert.Throws<RegistryContextException>(() => item.MaxStack).Code);
        Assert.Equal(2, checks);
        context.Close();
    }

    // review4 nit: the code identity (Kiln.Host hashes the mod's DLLs for it) is composed only when Identity is read,
    // never by Close; the identity read after Close is the one the callback would have read.
    [Fact]
    public void TheCodeIdentityIsComputedOnlyWhenIdentityIsRead()
    {
        var owner = Mod(); var hashed = 0;
        var context = new RegistryContext(owner, RegistryEntryPoint.GameStart, RegistryPhase.Alter, null,
            () => { ++hashed; return "code"; }, (_, _, _) => "10", (_, _) => new[] { "game:wood" });
        var open = new RegistryContext(owner, RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "code", (_, _, _) => "10", (_, _) => new[] { "game:wood" });
        using (context.Enter()) { }
        context.Close();
        Assert.Equal(0, hashed);
        string expected;
        using (open.Enter()) expected = open.Identity;
        open.Close();
        Assert.Equal(expected, context.Identity);
        Assert.Equal(expected, context.Identity);
        Assert.Equal(1, hashed);
    }

    [Fact]
    public void AWorldBoundContextFailsBeforeReadingAfterTheWorldChanges()
    {
        var owner = Mod(); ulong token = 1; var reads = 0;
        var context = new RegistryContext(owner, RegistryEntryPoint.WorldLoad, RegistryPhase.Alter,
            new RegistryWorld(1, WorldKind.Server, "a"), "world", (_, _, _) => { ++reads; return "10"; }, (_, _) => new[] { "game:wood" })
            { CurrentWorldToken = () => token };
        using var scope = context.Enter();
        var item = DataRegistry.For(context).Items["game:wood"];
        token = 2;
        Assert.Equal(RegistryContextError.WorldChanged, Assert.Throws<RegistryContextException>(() => item.MaxStack).Code);
        Assert.Equal(0, reads);
        context.Close();
    }

    [Fact]
    public void CatchingAnInvalidIndexedWriteDoesNotLeaveABufferedEdit()
    {
        var owner = Mod();
        var context = new RegistryContext(owner, RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "list",
            (_, _, _) => "[1,2]", (_, _) => []);
        using var scope = context.Enter();
        var registry = DataRegistry.For(context);
        var field = RegistrySchema.Find("balance.xpPerLevel")!;
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.Cells("balance", "game:balance").Set(field.Id, 9, 3L));
        Assert.Null(context.CaptureIr()); context.Close();
    }

    [Fact]
    public void ReadyFromANativeThreadIsDeliveredThroughTheOwnersScheduler()
    {
        var owner = Mod(); var calls = 0; var callbackThread = 0;
        var context = Frame(owner, RegistryEntryPoint.ModLoad);
        using (context.Enter()) DataRegistry.Ready += _ => { ++calls; callbackThread = Environment.CurrentManagedThreadId; };
        context.Close(); owner.Pending.Clear();
        var native = new Thread(() => RegistryRuntime.PublishReady(RegistryReadyPhase.Start, 42, null));
        native.Start(); native.Join();
        Assert.Equal(0, calls);
        Assert.Single(owner.Pending);
        owner.Pending.Dequeue()();
        Assert.Equal(1, calls); Assert.Equal(Environment.CurrentManagedThreadId, callbackThread);
        owner.Retire();
    }

    private static int RetirementHandlers(ModContext owner) =>
        (typeof(ModContext).GetField("Retiring", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(owner) as Delegate)?.GetInvocationList().Length ?? 0;
    [Fact]
    public void ReadySubscriptionsShareOneOwnerHookAndRemoveItWithTheLastHandler()
    {
        var owner = Mod(); var context = Frame(owner, RegistryEntryPoint.ModLoad);
        var before = RetirementHandlers(owner);
        Action<RegistryReady> first = _ => { }, second = _ => { };
        using (context.Enter())
        {
            DataRegistry.Ready += first; DataRegistry.Ready += second;
            Assert.Equal(before + 1, RetirementHandlers(owner));
            DataRegistry.Ready -= first; Assert.Equal(before + 1, RetirementHandlers(owner));
            DataRegistry.Ready -= second; Assert.Equal(before, RetirementHandlers(owner));
            for (var i = 0; i < 10; ++i) { DataRegistry.Ready += first; DataRegistry.Ready -= first; }
            Assert.Equal(before, RetirementHandlers(owner));
        }
        context.Close(); owner.Retire();
    }
    [Fact]
    public void CatchingAFailedListReadDoesNotLeaveABufferedEdit()
    {
        var owner = Mod();
        var context = new RegistryContext(owner, RegistryEntryPoint.GameStart, RegistryPhase.Alter, null, "list",
            (_, _, _) => throw new KeyNotFoundException("unavailable list"), (_, _) => []);
        using var scope = context.Enter();
        var registry = DataRegistry.For(context);
        Assert.Throws<KeyNotFoundException>(() => registry.Items["game:wood"].Perks.Clear());
        Assert.Null(context.CaptureIr()); context.Close();
    }

    [Fact]
    public void DefaultEntryIdsAreRejectedBeforeTransportAccess()
    {
        var context = Frame(Mod()); using var scope = context.Enter();
        Assert.Throws<ArgumentException>(() => DataRegistry.For(context).Items[default(RegistryId)]);
        context.Close();
    }

    [Fact]
    public void ChangesHaveExplicitRevertLifetimeRatherThanDisposableScopeLifetime()
    {
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(RegistryChange)));
        Assert.Null(typeof(RegistryChange).GetMethod("Dispose"));
        Assert.NotNull(typeof(RegistryChange).GetMethod(nameof(RegistryChange.Revert))!.GetCustomAttributes(typeof(TickThreadOnlyAttribute), false).SingleOrDefault());
    }
    private sealed class ThreadBackend(int tick) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => Environment.CurrentManagedThreadId == tick;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }
    [Fact]
    public void ExplicitRevertRefusesOtherThreadsAndRunsOnlyOnceOnTheTick()
    {
        var owner = Mod(); var calls = 0;
        var backend = Backend.Current; var previous = RegistryRuntime.Revert;
        Backend.Current = new ThreadBackend(Environment.CurrentManagedThreadId);
        RegistryRuntime.Revert = (_, _) => { ++calls; return new(5, 0, 0, 0, 1, 2, 0, ""); };
        try
        {
            var change = new RegistryChange(owner, new(0, 1, 0, 0, 1, 1, 9, ""));
            Exception? failure = null;
            var worker = new Thread(() => failure = Record.Exception(() => { change.Revert(); }));
            worker.Start(); worker.Join();
            Assert.IsType<InvalidOperationException>(failure); Assert.Equal(0, calls);
            Assert.True(change.Revert().Ok); Assert.True(change.Revert().Ok); Assert.Equal(1, calls);
        }
        finally { Backend.Current = backend; RegistryRuntime.Revert = previous; owner.Retire(); }
    }
    [Fact]
    public void AuthoringPassesAndSnapshotReadinessUseSeparateEnums()
    {
        Assert.Equal(new[] { "Add", "Alter", "Final" }, Enum.GetNames<RegistryPhase>());
        var phase = typeof(RegistryReady).GetProperty(nameof(RegistryReady.Phase))!.PropertyType;
        Assert.Equal("Kiln.RegistryReadyPhase", phase.FullName);
        Assert.Equal(new[] { "Start", "WorldLoad" }, Enum.GetNames(phase));
        Assert.Equal(new[] { 4, 5 }, Enum.GetValues(phase).Cast<object>().Select(Convert.ToInt32));
    }
    [Fact]
    public void EveryNonOkCompletionHasAReason()
    {
        for (uint outcome = 0; outcome <= 8; ++outcome)
        {
            var result = RegistryChangeResult.From(new(outcome, 0, 0, 0, 0, 0, 0, ""));
            if (!result.Ok) Assert.False(string.IsNullOrWhiteSpace(result.Reason), $"outcome {outcome} has no reason");
        }
    }

    public sealed class Settings { public int Value { get; set; } = 3; }

    // 1.0: a late call with no mod on its thread (code of a mod that already unloaded: its own thread, a timer or an await
    // that resumed after it; W on a worker, Wt on the tick) queues, reverts, changes, reads and subscribes nothing, reaches no
    // back-end and throws nothing: Change answers a Refused change ("the mod has unloaded", nothing to revert) and Read does
    // not run the reader. The retired instance's own call (Kiln running the mod's code as it unloads: T on the tick, Tw on a
    // worker) keeps its 33.23 answer (DECISIONS 1.0, 12-21 1:53 PM): RegistryContextException, the mod retired; its Ready -=
    // takes its handler off, as in 33.23.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_queues_reverts_and_subscribes_nothing()
    {
        var (reauthor, revert, manual, read) = (RegistryRuntime.Reauthor, RegistryRuntime.Revert, RegistryRuntime.Manual, RegistryRuntime.Read);
        var calls = 0;
        RegistryRuntime.Reauthor = (_, _) => { Interlocked.Increment(ref calls); return null; };
        RegistryRuntime.Revert = (_, _) => { Interlocked.Increment(ref calls); return new(5, 0, 0, 0, 1, 2, 0, ""); };
        RegistryRuntime.Manual = (_, _) => { Interlocked.Increment(ref calls); return new(0, 1, 0, 0, 1, 1, 9, ""); };
        RegistryRuntime.Read = (_, _) => Interlocked.Increment(ref calls);
        var handlers = (System.Collections.ICollection)typeof(DataRegistry)
            .GetField("Handlers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var old = Mod();
        try
        {
            var change = new RegistryChange(old, new(0, 1, 0, 0, 1, 1, 9, ""));
            var state = () => (Volatile.Read(ref calls), handlers.Count);
            Action<RegistryReady> handler = _ => { };
            const string Retired = "RegistryContextException: the mod retired";
            const string Unloaded = "the mod has unloaded";
            // T, Tw, W, Wt
            Assert.Equal([Retired, Retired, $"reauthor False {Unloaded}", $"reauthor False {Unloaded}"],
                LateShapes.Retired(old, () => { var r = DataRegistry.Reauthor(); return $"reauthor {r.Ok} {r.Reason}"; }, state));
            Assert.Equal(["RegistryContextException: the registry change's mod retired", "RegistryContextException: the registry change's mod retired", "revert True", "revert True"],
                LateShapes.Retired(old, () => $"revert {ReferenceEquals(change.Revert(), change.Result)}", state));
            Assert.Equal([Retired, Retired, "added", "added"], LateShapes.Retired(old, () => { DataRegistry.Ready += handler; return "added"; }, state));
            Assert.Equal(["removed", "removed", "removed", "removed"], LateShapes.Retired(old, () => { DataRegistry.Ready -= handler; return "removed"; }, state));
            Assert.Equal([Retired, Retired, $"change Refused False {Unloaded} True", $"change Refused False {Unloaded} True"], LateShapes.Retired(old, () =>
            {
                var late = DataRegistry.Change(_ => Interlocked.Increment(ref calls));
                return $"change {late.Result.Outcome} {late.Result.Ok} {late.Result.Reason} {ReferenceEquals(late.Revert(), late.Result)}";
            }, state));
            Assert.Equal([Retired, Retired, "read", "read"], LateShapes.Retired(old, () => { DataRegistry.Read(_ => Interlocked.Increment(ref calls)); return "read"; }, state));
            Assert.Equal(0, calls);

            // the change a late Change answered is inert: its Revert answers its Result for every caller on every thread and
            // never throws (the retired instance, a live mod, Kiln's own, a worker); R3c threw "the registry change's mod
            // retired" at a live caller
            RegistryChange? inert = null;
            LateShapes.Under(old, null, () => { inert = DataRegistry.Change(_ => Interlocked.Increment(ref calls)); return ""; });
            var answers = new[]
            {
                LateShapes.Under(old, old, () => $"{ReferenceEquals(inert!.Revert(), inert.Result)}"),
                LateShapes.Under(null, Mod(), () => $"{ReferenceEquals(inert!.Revert(), inert.Result)}"),
                LateShapes.Under(null, null, () => $"{ReferenceEquals(inert!.Revert(), inert.Result)}"),
                LateShapes.OnWorker(null, () => $"{ReferenceEquals(inert!.Revert(), inert.Result)}"),
            };
            Assert.Equal(["True", "True", "True", "True"], answers);
            Assert.Equal((RegistryChangeOutcome.Refused, Unloaded), (inert!.Result.Outcome, inert.Result.Reason));
            Assert.Equal(0, calls);
            // Kiln's own call (no mod, no gone mod's flow) is refused as before
            Assert.Equal("InvalidOperationException: registry runtime access belongs inside a loaded mod callback",
                LateShapes.Under(null, null, () => DataRegistry.Change(_ => { }).ToString()!));
        }
        finally
        {
            (RegistryRuntime.Reauthor, RegistryRuntime.Revert, RegistryRuntime.Manual, RegistryRuntime.Read) = (reauthor, revert, manual, read);
        }
    }

    // A boot-time author's code after its OnBoot returned (an event handler it left, on the tick) is late as well. In 33.23 it
    // still changed, read and declared; a throw now would be new on a thread (DECISIONS 1.0, "Late calls never get a new
    // throw on a thread"), so it does nothing and answers the same "nothing" as any late call.
    [Fact]
    public void A_boot_authors_call_after_its_OnBoot_does_nothing_and_throws_nothing()
    {
        var (reauthor, manual, read) = (RegistryRuntime.Reauthor, RegistryRuntime.Manual, RegistryRuntime.Read);
        var calls = 0;
        RegistryRuntime.Reauthor = (_, _) => { calls++; return null; };
        RegistryRuntime.Manual = (_, _) => { calls++; return new(0, 1, 0, 0, 1, 1, 9, ""); };
        RegistryRuntime.Read = (_, _) => calls++;
        var handlers = (System.Collections.ICollection)typeof(DataRegistry)
            .GetField("Handlers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var boot = Mod();
        boot.EndBoot();
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = boot;
        try
        {
            var before = handlers.Count;
            var change = DataRegistry.Change(_ => calls++);
            Assert.Equal((RegistryChangeOutcome.Refused, "the mod has unloaded"), (change.Result.Outcome, change.Result.Reason));
            Assert.Same(change.Result, change.Revert());
            DataRegistry.Read(_ => calls++);
            Assert.Equal((false, "the mod has unloaded"), (DataRegistry.Reauthor().Ok, DataRegistry.Reauthor().Reason));
            Action<RegistryReady> handler = _ => calls++;
            DataRegistry.Ready += handler;
            Assert.Equal(before, handlers.Count);
            DataRegistry.Ready -= handler;
            Assert.Equal(0, calls);
            Assert.Equal(0, boot.RetiringHandlers);
            // the same on a worker (Bw): nothing, no throw
            Assert.Equal("Refused the mod has unloaded", LateShapes.OnWorker(boot, () => { var c = DataRegistry.Change(_ => calls++); return $"{c.Result.Outcome} {c.Result.Reason}"; }));
            Assert.Equal("read", LateShapes.OnWorker(boot, () => { DataRegistry.Read(_ => calls++); return "read"; }));
            Assert.Equal("False the mod has unloaded", LateShapes.OnWorker(boot, () => { var r = DataRegistry.Reauthor(); return $"{r.Ok} {r.Reason}"; }));
            Assert.Equal(0, calls);
            Assert.Equal(before, handlers.Count);
        }
        finally
        {
            ModContext.CurrentMod = outer;
            (RegistryRuntime.Reauthor, RegistryRuntime.Manual, RegistryRuntime.Read) = (reauthor, manual, read);
        }
    }
}
