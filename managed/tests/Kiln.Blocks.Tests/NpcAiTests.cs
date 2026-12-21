// SPDX-License-Identifier: MIT
// AIBlock's newer fields and the rule kinds of Ai/RuleKinds.cs, with no game: what they lower to, what is refused by block and field, and that a data
// file's forms say what the C# says. Compiled as a game client does (off the tick thread): the creature's server part waits, its Lowered is written.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class NpcAiTests : IDisposable
{
    private readonly NpcFixtureScope _npc = new();
    private readonly IModsBackend? _mods = ModsBackend.Current;
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly ModList _list = new();

    public NpcAiTests()
    {
        NpcServerSide.OnTickThread = () => false;
        NpcServerSide.IsClient = () => true;
        NpcServerSide.ServerRunning = () => false;
        ModsBackend.Current = _list;
    }

    public void Dispose()
    {
        (ModsBackend.Current, Backend.Current) = (_mods, _backend);
        foreach (var c in _list.Contexts) c.Retire();
        _npc.Dispose();
    }

    // A mod with blocks, loaded with a context as Kiln.Host makes one: its ModContext.BuiltForApi is what ModApiBuiltFor.Of reads in its
    // kiln.mod.json (kilnBuild.api, else the floor of apiVersion). A block finds its mod's by the mod list, also as a data file's block (Kiln's own
    // work, no mod's code current). Made for mod API 1.0 unless a test says otherwise; null: neither reads.
    private ModBlocks Mod(string id, string? builtFor = "1.0.0")
    {
        var info = new ModInfo(id, id, "1", "");
        var context = HostAccess.CreateContext(info, (ulong)(9100 + _list.Contexts.Count), "");
        context.BuiltForApi = builtFor is null ? null : Version.Parse(builtFor);
        _list.Add(new ModEntry(id, id, "1", "", ModSide.Server, ModState.Loaded, null, [], 0, info), context);
        return new(id, 1);
    }

    private sealed class ModList : IModsBackend
    {
        private readonly List<ModEntry> _entries = [];
        public readonly List<ModContext> Contexts = [];

        public void Add(ModEntry entry, ModContext context)
        {
            _entries.RemoveAll(e => e.Id == entry.Id);
            _entries.Add(entry);
            Contexts.Add(context);
        }

        public IReadOnlyList<ModEntry> All => _entries;
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => _entries.Find(e => e.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    // What Kiln.Blocks says in kiln.log (BlocksBridge.Log), with everything else as the backend it stands in for.
    private sealed class Said(IKilnBackend inner) : IKilnBackend
    {
        public readonly List<(LogLevel Level, string Text)> Lines = [];
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public bool OnServerWorldThread => inner.OnServerWorldThread;
        public ulong OwnerCreate(string id) => inner.OwnerCreate(id);
        public bool CanRevokeOwners => inner.CanRevokeOwners;
        public void OwnerRevoke(ulong owner) => inner.OwnerRevoke(owner);
        public void Log(ulong owner, LogLevel level, string text)
        {
            Lines.Add((level, text));
            inner.Log(owner, level, text);
        }
    }

    private Said Listen()
    {
        var said = new Said(Backend.Current);
        Backend.Current = said;
        return said;
    }

    private static string? AfterFleeOf(ModBlocks mod, string block) => (string?)mod.Lowered[block]["arsenal"]?["afterFlee"];

    private static readonly AIBlock Tuned = AIs.Vukah with
    {
        NightSight = 0.4, Hears = false, Hearing = 1.5, Threat = 2, HelpRadius = 12, CallsForHelp = true, ReturnsHome = false,
        Roam = new RoamBlock { Min = 2, Max = 8, FromHome = 30 },
        Flee = new FleeBlock { Below = 0.3, Min = 10, Max = 20, Seconds = 6, Cooldown = 15 },
        Enable = EnemyFeatures.Prowl, Disable = EnemyFeatures.UseTaunt,
        Relations = new Dictionary<Faction, Relation> { [Faction.Player] = Relation.Neutral, [Faction.Scavenger] = Relation.Hostile },
    };

    [Fact]
    public void The_fields_become_the_AIs_values()
    {
        var v = new SortedDictionary<string, string>();
        AiLowering.Values(Tuned, v);
        Assert.Equal("0.4", v["combatCommitmentSetup.view.nightRangeFactor"]);
        Assert.Equal("false", v["noiseListenerSetup.isEnabled"]);
        Assert.Equal("1.5", v["noiseListenerSetup.listenRangeFactor"]);
        Assert.Equal("2", v["threatFactor"]);
        Assert.Equal("12", v["callForHelpSetup.radius"]);
        Assert.Equal("2", v["roamingSetup.minRadius"]);
        Assert.Equal("8", v["roamingSetup.maxRadius"]);
        Assert.Equal("30", v["roamingSetup.maxHomeZoneDistance"]);
        Assert.Equal("10", v["fleeSetup.minFleeRadius"]);
        Assert.Equal("20", v["fleeSetup.maxFleeRadius"]);
        Assert.Equal("6", v["fleeSetup.maxFleeDuration"]);
    }

    [Fact]
    public void The_feature_switches_follow_the_fields()
    {
        Assert.Equal(EnemyFeatures.Prowl | EnemyFeatures.Roaming | EnemyFeatures.CallForHelp, AiLowering.Enabled(Tuned));
        Assert.Equal(EnemyFeatures.UseTaunt | EnemyFeatures.ReturnHome | EnemyFeatures.FleeHome, AiLowering.Disabled(Tuned));
        Assert.Equal(EnemyFeatures.CallForHelp, AiLowering.Disabled(AIs.Vukah with { CallsForHelp = false }));
        Assert.Equal(EnemyFeatures.None, AiLowering.Enabled(AIs.Vukah));
    }

    [Fact]
    public void A_creature_lowers_its_AI_onto_each_creature_and_a_flee_rule_into_its_arsenal()
    {
        var mod = Mod("ai-lower");
        Compiler.Define(mod, "skulker", new CreatureBlock { Body = Bodies.Vukah, AI = Tuned });
        var c = mod.Lowered["skulker"]["creature"]!;
        var ai = c["variantValues"]!["Ai"]!.AsObject();
        Assert.Equal("0.4", ai["combatCommitmentSetup.view.nightRangeFactor"]!.GetValue<string>());
        Assert.Equal("6", ai["fleeSetup.maxFleeDuration"]!.GetValue<string>());
        Assert.Contains("ReturnHome", c["variantValues"]!["Disable"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotNull(c["arsenal"]);   // the flee rule gives it an arsenal of its own
        var rules = mod.Lowered["skulker"]["arsenal"]!["rules"]!.AsArray();
        var flee = rules.Single(r => r!["name"]!.GetValue<string>() == "skulker.flee")!;
        Assert.Equal(15, flee["cooldown"]!.GetValue<double>());
        var text = flee.ToJsonString();
        Assert.Contains("EnemyHealthPercentageConstrain", text, StringComparison.Ordinal);
        Assert.Contains("StateConstrain", text, StringComparison.Ordinal);
        Assert.Contains("TriggerStateConditionAction", text, StringComparison.Ordinal);
        Assert.Contains("WantsToFlee", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_creature_without_the_new_fields_lowers_as_before()
    {
        var mod = Mod("ai-plain");
        Compiler.Define(mod, "plain", new CreatureBlock { Body = Bodies.Vukah, AI = AIs.Vukah with { Sight = 20 } });
        var c = mod.Lowered["plain"]["creature"]!;
        Assert.Null(c["arsenal"]);
        Assert.Equal("None", c["variantValues"]!["Disable"]!.GetValue<string>());
    }

    // ai.leash is one thing for creatures and villagers: how far from home it chases. Where its walk home ends (homeZoneSetup.radius)
    // is another setting, which it used to write instead; tune still has that one.
    [Fact]
    public void A_leash_is_each_creatures_chase_limit_and_not_where_its_walk_home_ends()
    {
        var mod = Mod("ai-leash");
        Compiler.Define(mod, "guard", new CreatureBlock { Body = Bodies.Vukah, AI = AIs.Vukah with { Leash = 25 } });
        var v = mod.Lowered["guard"]["creature"]!["variantValues"]!;
        Assert.Equal(25, v["Leash"]!.GetValue<double>());
        Assert.Null(v["Ai"]!["homeZoneSetup.radius"]);

        Compiler.Define(mod, "heavy", new CreatureBlock { Body = Bodies.Vukah, AI = AIs.Heavy });
        Assert.Equal(40, mod.Lowered["heavy"]["creature"]!["variantValues"]!["Leash"]!.GetValue<double>());

        Compiler.Define(mod, "tuned", new CreatureBlock { Body = Bodies.Vukah, AI = AIs.Vukah with { Tune = new Dictionary<string, string> { ["homeZoneSetup.radius"] = "25" } } });
        v = mod.Lowered["tuned"]["creature"]!["variantValues"]!;
        Assert.Null(v["Leash"]);
        Assert.Equal("25", v["Ai"]!["homeZoneSetup.radius"]!.GetValue<string>());
    }

    // The game's flee ends in WaitAfterFlee, and only a hit or a raised IsFinished ends that (docs/re/villager-combat.md 1.6): a creature a block
    // makes run stood there until something hit it.
    [Fact]
    public void After_running_away_a_creature_stops_waiting_and_can_fight_again()
    {
        var made = 0;
        ModBlocks? last = null;
        List<JsonNode> Back(AIBlock ai, params RuleBlock[] rules)
        {
            var mod = last = Mod($"ai-after-flee-{made++}");
            Compiler.Define(mod, "runner", new CreatureBlock { Body = Bodies.Vukah, AI = ai, Behaviour = Behaviours.None with { Rules = [.. rules.Select(PartRef<RuleBlock> (r) => r)] } });
            return Rules(mod, "runner").AsArray().Where(r => r!["do"]!.ToJsonString().Contains("IsFinished", StringComparison.Ordinal)).Select(r => r!).ToList();
        }
        var below = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } };
        var runs = new RuleBlock { When = [Is.InCombat], Do = [Act.Flee()] };
        foreach (var rules in new[] { Back(below), Back(AIs.Vukah, runs), Back(below, runs) })
        {
            var back = Assert.Single(rules);
            Assert.Equal(("runner.afterFlee", "OnEnterState", 0d, 0d), ((string?)back["name"], (string?)back["on"], (double)back["every"]!, (double)back["cooldown"]!));
            Assert.Contains("WaitAfterFlee", Assert.Single(back["when"]!.AsArray())!.ToJsonString(), StringComparison.Ordinal);
        }
        // a mod that ends the wait itself decides when; so does one whose rule does something else while it waits (Kiln's would end the wait first)
        RuleBlock Waits(RuleAction then) => new() { When = [Is.InState(EnemyState.WaitAfterFlee), Is.HealthBelow(0.9)], Do = [then] };
        Assert.Equal("runner.rule0", (string?)Assert.Single(Back(below, Waits(Act.Game("TriggerStateConditionAction", ("condition", "IsFinished")))))["name"]);
        Assert.Empty(Back(below, Waits(Act.Immune())));
        // nothing that makes it run: no rule, and Lowered says nothing of one
        Assert.Empty(Back(AIs.Vukah, new RuleBlock { When = [Is.InCombat], Do = [Act.Immune()] }));
        Assert.Null(AfterFleeOf(last!, "runner"));
    }

    // The game keeps 32 rules for each creature. Running away is two of them (it starts, it stops waiting) and a target picker one. Kiln's second
    // takes no place a block had before 1.0: where the 32 are full the creature waits as the game has it, and the mod's report says so. More than
    // 32 is refused by field: before this check the creature lost its whole arsenal when kiln.creatures wrote it.
    [Theory]
    [InlineData(32, false, false, null, false)]
    [InlineData(30, true, false, null, true)]
    [InlineData(29, true, true, null, true)]
    [InlineData(31, true, false, null, false)]
    [InlineData(30, true, true, null, false)]
    [InlineData(32, true, false, "ai.flee.below", false)]
    [InlineData(31, true, true, "ai.pickTarget", false)]
    [InlineData(32, false, true, "ai.pickTarget", false)]
    public void The_rules_Kiln_adds_count_with_the_behaviours(int rules, bool flee, bool picker, string? refused, bool after)
    {
        var block = new CreatureBlock
        {
            Body = Bodies.Vukah,
            AI = AIs.Vukah with { Flee = flee ? new FleeBlock { Below = 0.3 } : null, PickTarget = picker ? _ => default : null },
            Behaviour = Behaviours.None with { Rules = [.. Enumerable.Range(0, rules).Select(PartRef<RuleBlock> (_) => new RuleBlock { When = [Is.HealthBelow(0.5)], Do = [Act.Immune()] })] },
        };
        var mod = Mod($"ai-rules-{rules}-{flee}-{picker}");
        if (refused == null)
        {
            Compiler.Define(mod, "full", block);
            var all = Rules(mod, "full").AsArray();
            Assert.Equal(rules + (flee ? 1 : 0) + (after ? 1 : 0), all.Count);
            Assert.Equal(after, all.Any(r => (string?)r!["name"] == "full.afterFlee"));
            Assert.Equal(flee && !after, mod.Warnings.Any(w => w.Contains("Kiln adds no rule that ends the game's WaitAfterFlee", StringComparison.Ordinal)));
            Assert.Equal(flee ? after ? "ifRoom" : "full" : null, AfterFleeOf(mod, "full"));   // what Lowered says of it (a game client's: ifRoom until its world writes)
            return;
        }
        var e = Assert.Throws<BlockError>(() => Compiler.Define(mod, "full", block));
        Assert.Equal(refused, e.Field);
        Assert.Contains("holds 32 rules", e.Problem, StringComparison.Ordinal);
        Assert.Contains($"this makes {rules + (flee ? 1 : 0) + (picker ? 1 : 0)}: the behaviour has {rules}", e.Problem, StringComparison.Ordinal);
    }

    // a rule that makes it run brings the rule that ends the wait, also without ai.flee, where the 32 have room for it: 32 rules of a block's own
    // loaded before 1.0, and still do
    [Theory]
    [InlineData(31, null, true)]
    [InlineData(32, null, false)]
    [InlineData(33, "behaviour.rules", false)]
    public void A_rule_that_makes_it_run_brings_the_rule_that_ends_the_wait_where_there_is_room(int rules, string? refused, bool after)
    {
        var mod = Mod($"ai-runs-{rules}");
        var block = new CreatureBlock
        {
            Body = Bodies.Vukah, AI = AIs.Vukah,
            Behaviour = Behaviours.None with { Rules = [.. Enumerable.Range(0, rules).Select(PartRef<RuleBlock> (i) => new RuleBlock { When = [Is.HealthBelow(0.5)], Do = [i == 0 ? Act.Flee() : Act.Immune()] })] },
        };
        if (refused != null)
        {
            Assert.Equal(refused, Assert.Throws<BlockError>(() => Compiler.Define(mod, "full", block)).Field);
            return;
        }
        Compiler.Define(mod, "full", block);
        Assert.Equal(after, Rules(mod, "full").AsArray().Any(r => (string?)r!["name"] == "full.afterFlee"));
        Assert.Equal(!after, mod.Warnings.Any(w => w.Contains("Kiln adds no rule that ends the game's WaitAfterFlee", StringComparison.Ordinal)));
    }

    // where the 32 have no room, Kiln takes no name either: a rule of the block's own called <block>.afterFlee keeps it
    [Fact]
    public void A_rule_named_as_Kilns_keeps_its_name_where_Kiln_adds_none()
    {
        var mod = Mod("ai-name-full");
        var block = new CreatureBlock
        {
            Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } },
            Behaviour = Behaviours.None with { Rules = [.. Enumerable.Range(0, 31).Select(PartRef<RuleBlock> (i) => new RuleBlock { Name = i == 0 ? "full.afterFlee" : null, When = [Is.HealthBelow(0.5)], Do = [Act.Immune()] })] },
        };
        Compiler.Define(mod, "full", block);
        var names = Rules(mod, "full").AsArray().Select(r => (string?)r!["name"]).ToList();
        Assert.Equal("full.afterFlee", names[0]);
        Assert.DoesNotContain(names, n => n!.StartsWith("full.afterFlee#", StringComparison.Ordinal));
    }

    // A rule of the block's own keeps the name (and so the GUID) it had before 1.0 also where Kiln adds its rule: Kiln's takes a number. Where a rule
    // of its own is on the wait (it ends it, or does something else then), Kiln adds none
    [Fact]
    public void A_rule_named_as_Kilns_keeps_its_name_and_Kilns_takes_a_number()
    {
        var made = 0;
        List<string?> Names(RuleCondition condition, RuleAction does)
        {
            var mod = Mod($"ai-name-own-{made++}");
            Compiler.Define(mod, "full", new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } },
                Behaviour = Behaviours.None with { Rules = [new RuleBlock { Name = "full.afterFlee", When = [condition], Do = [does] }] },
            });
            return Rules(mod, "full").AsArray().Select(r => (string?)r!["name"]).ToList();
        }
        Assert.Equal(["full.afterFlee", "full.flee", "full.afterFlee#2"], Names(Is.HealthBelow(0.5), Act.Immune()));
        Assert.Equal(["full.afterFlee", "full.flee"], Names(Is.InState(EnemyState.WaitAfterFlee), Act.Immune()));   // its own on the wait
        Assert.Equal(["full.afterFlee", "full.flee"], Names(Is.InState(EnemyState.WaitAfterFlee), Act.Game("TriggerStateConditionAction", ("condition", "IsFinished"))));   // its own ends the wait
    }

    // The contract since design A (review 8, finding 2): any rule of the block's own whose conditions name WaitAfterFlee, not negated, keeps the wait
    // to the mod, whatever it does there (ends it, heals, pauses, runs code): Kiln's rule, on entering the state, would end the wait before
    // the mod's rule had it. A rule that names it negated (any state but the wait) does not, nor does one on other states only.
    // Every spelling of the game's StateConstrain that kiln.creatures writes counts the same (review 1 of design A): the states as one text, joined by
    // |, in any case, or as the mask; the type as "$type", with keen::enemy01::, the fields in "value", by name in any case; "negated" as the text
    // of a bool (1, yes). A state named and then taken away ("-WaitAfterFlee") is not on the wait.
    [Theory]
    [InlineData("ends", false)]
    [InlineData("heals", false)]
    [InlineData("pauses", false)]
    [InlineData("among", false)]
    [InlineData("json", false)]
    [InlineData("negated", true)]
    [InlineData("other", true)]
    [InlineData("text", false)]
    [InlineData("joined", false)]
    [InlineData("mask", false)]
    [InlineData("jsonCase", false)]
    [InlineData("jsonValue", false)]
    [InlineData("negatedOne", true)]
    [InlineData("jsonNegatedYes", true)]
    [InlineData("jsonNot", true)]
    [InlineData("takenAway", true)]
    public void A_rule_of_the_blocks_own_on_WaitAfterFlee_keeps_the_wait_to_the_mod(string rule, bool kilns)
    {
        var wait = Is.InState(EnemyState.WaitAfterFlee);
        var mod = Mod($"ai-own-wait-{rule}");
        var said = Listen();
        var when = rule switch
        {
            "json" => """{ "state": ["WaitAfterFlee"] }""",
            "jsonCase" => """{ "type": "StateConstrain", "states": ["waitAfterFlee"] }""",
            "jsonValue" => """{ "$type": "keen::enemy01::StateConstrain", "value": { "States": "Flee, WaitAfterFlee" } }""",
            "jsonNegatedYes" => """{ "type": "StateConstrain", "states": ["WaitAfterFlee"], "negated": "yes" }""",
            "jsonNot" => """{ "not": { "state": ["WaitAfterFlee"] } }""",
            _ => null,
        };
        if (when != null)
        {
            using var doc = System.Text.Json.JsonDocument.Parse($$"""
                { "body": "vukah", "ai": { "like": "vukah", "flee": { "below": 0.3 } },
                  "behaviour": { "rules": [ { "when": [ {{when}} ], "do": [ { "heal": 0.1 } ] } ] } }
                """);
            BlockJson.Make<CreatureBlock>(mod, "own", doc.RootElement);
        }
        else
        {
            RuleCondition State(object states, params (string, object?)[] more) => Is.Game("StateConstrain", [("states", states), .. more]);
            RuleBlock own = rule switch
            {
                "ends" => new() { When = [wait], Do = [Act.Game("TriggerStateConditionAction", ("condition", "IsFinished"))] },
                "heals" => new() { When = [wait, Is.HealthBelow(0.5)], Do = [Act.Heal(0.1)] },
                "pauses" => new() { When = [wait], Do = [Act.Pause(1, 2)] },
                "among" => new() { When = [Is.InState(EnemyState.Flee, EnemyState.WaitAfterFlee)], Do = [Act.Immune()] },
                "negated" => new() { When = [State(new[] { "WaitAfterFlee" }, ("negated", true))], Do = [Act.Immune()] },
                "text" => new() { When = [State("WaitAfterFlee")], Do = [Act.Immune()] },
                "joined" => new() { When = [State("Flee|waitafterflee")], Do = [Act.Immune()] },
                "mask" => new() { When = [State(1 << (int)EnemyState.WaitAfterFlee)], Do = [Act.Immune()] },
                "negatedOne" => new() { When = [State(new[] { "WaitAfterFlee" }, ("negated", 1))], Do = [Act.Immune()] },
                "takenAway" => new() { When = [State("WaitAfterFlee -WaitAfterFlee")], Do = [Act.Immune()] },
                _ => new() { When = [Is.InState(EnemyState.Flee)], Do = [Act.Immune()] },
            };
            Compiler.Define(mod, "own", new CreatureBlock { Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.None with { Rules = [own] } });
        }
        Assert.Equal(kilns, Rules(mod, "own").AsArray().Any(r => ((string?)r!["name"])!.StartsWith("own.afterFlee", StringComparison.Ordinal)));
        Assert.Equal(kilns ? "ifRoom" : "ownRule", AfterFleeOf(mod, "own"));   // a game client's block (this class's default): ifRoom until its world writes
        Assert.DoesNotContain(mod.Warnings, w => w.Contains("WaitAfterFlee", StringComparison.Ordinal));
        Assert.DoesNotContain(said.Lines, l => l.Text.Contains("WaitAfterFlee", StringComparison.Ordinal));
    }

    private static PartRef<RuleBlock>[] Own(int n) => [.. Enumerable.Range(0, n).Select(PartRef<RuleBlock> (_) => new RuleBlock { When = [Is.HealthBelow(0.5)], Do = [Act.Immune()] })];

    // A game client defines its blocks in the menu, with no world: the game's arsenal a behaviour starts from (here the Vukah's) cannot be counted
    // there. A block whose rules with that arsenal's are 32 loaded before 1.0; with Kiln's rule the hosted world's writer would refuse its whole
    // arsenal. So the client puts it in by no count: its Lowered shows it as one the server world puts in where there is room.
    [Fact]
    public void A_game_client_puts_in_no_rule_by_a_count_without_the_arsenal_it_starts_from()
    {
        var mod = Mod("ai-client-start");
        Compiler.Define(mod, "full", new CreatureBlock
        {
            Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.VukahMelee with { Rules = Own(30) },
        });
        var after = Assert.Single(Rules(mod, "full").AsArray(), r => ((string)r!["name"]!).StartsWith("full.afterFlee", StringComparison.Ordinal))!;
        Assert.True((bool?)after["ifRoom"]);
        Assert.Equal("ifRoom", AfterFleeOf(mod, "full"));
        Assert.DoesNotContain(mod.Warnings, w => w.Contains("WaitAfterFlee", StringComparison.Ordinal));   // not decided yet
    }

    // Where the arsenal is written, the rules of the arsenal it starts from count: on a dedicated server's OnLoad (the server world's tick) at once,
    // and for a game client's block when the world it hosts runs. Kiln's rule goes in only where the 32 have room; else, or where that arsenal
    // cannot be counted, the block's arsenal is written as before 1.0 and the mod's report says why the creature waits.
    [Theory]
    [InlineData(true, 1, 29, false, true)]
    [InlineData(true, 1, 30, false, false)]
    [InlineData(true, 1, 28, true, true)]
    [InlineData(true, 1, 29, true, false)]
    [InlineData(true, null, 10, false, false)]
    [InlineData(false, 1, 29, false, true)]
    [InlineData(false, 1, 30, false, false)]
    [InlineData(false, 3, 27, true, false)]
    [InlineData(false, null, 10, false, false)]
    public void The_rules_of_the_arsenal_it_starts_from_count_where_it_is_written(bool client, int? start, int own, bool picker, bool after)
    {
        var (here, startOf, write) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal);
        var written = new List<ArsenalSpec>();
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" && start is { } n ? (n, true) : null;
            NpcCompiler.WriteArsenal = (_, spec, _, _, _) => written.Add(spec);
            NpcServerSide.OnTickThread = () => !client;
            NpcServerSide.IsClient = () => client;
            var mod = Mod($"ai-start-{client}-{start}-{own}-{picker}");
            Compiler.Define(mod, "full", new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 }, PickTarget = picker ? _ => default : null },
                Behaviour = Behaviours.VukahMelee with { Rules = Own(own) },
            });
            var shown = mod.Lowered["full"];
            var shownText = shown.ToJsonString();
            if (client)
            {
                Assert.Empty(written);
                (NpcServerSide.OnTickThread, NpcServerSide.ServerRunning) = (() => true, () => true);   // the world it hosts runs
                NpcServerSide.OnTick(1);
                // Lowered may be read on any thread: the decision comes as a new document, and the one shown before is left as it was
                Assert.NotSame(shown, mod.Lowered["full"]);
            }
            Assert.Equal(shownText, shown.ToJsonString());
            var spec = Assert.Single(written);
            Assert.True((start ?? 0) + spec.Rules.Count + (picker ? 1 : 0) <= 32);
            Assert.Equal(own + 1 + (after ? 1 : 0), spec.Rules.Count);
            Assert.Equal(after, spec.Rules.Any(r => r.Name == "full.afterFlee"));
            if (after) Assert.Equal("full.afterFlee", spec.Rules[^1].Name);   // after the block's and running away's, as where it is decided at once
            Assert.Equal(!after, mod.Warnings.Any(w => w.Contains("Kiln adds no rule that ends the game's WaitAfterFlee", StringComparison.Ordinal)));
            Assert.Equal(start == null, mod.Warnings.Any(w => w.Contains("could not be counted", StringComparison.Ordinal)));
            // Lowered shows what was written, on a client too once its world has written it: the rule as it went in, or none
            Assert.Equal(after, Rules(mod, "full").AsArray().Any(r => (string?)r!["name"] == "full.afterFlee" && r!["ifRoom"] == null));
            Assert.DoesNotContain(Rules(mod, "full").AsArray(), r => r!["ifRoom"] != null);
            Assert.Equal(after ? "in" : start == null ? "uncounted" : "full", AfterFleeOf(mod, "full"));
            if (client) Assert.Equal("ifRoom", (string?)shown["arsenal"]!["afterFlee"]);   // the document read before it was written is left as it was
        }
        finally { (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal) = (here, startOf, write); }
    }

    // A boot author whose OnBoot ended is gone, but its context is never retired, so Blocks.Define's live check lets its late call through (code
    // of it that outlived the boot: a timer, an await). Its owner key is a late call's (Native 0, "no owner"), and the block's arsenal was written
    // under it: the writer takes owners by Native, so it removed and replaced Kiln's own additions to that arsenal. Nothing is written for it now;
    // the same block of a live mod is written under its own owner.
    [Fact]
    public void A_late_creature_block_of_a_boot_author_whose_boot_ended_writes_no_arsenal()
    {
        var (here, startOf, write) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal);
        var previous = ModContext.CurrentMod;
        var written = new List<Creatures.OwnerKey>();
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = _ => (1, true);
            NpcCompiler.WriteArsenal = (_, _, owner, _, _) => written.Add(owner);
            NpcServerSide.OnTickThread = () => true;
            NpcServerSide.IsClient = () => false;
            var block = new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.VukahMelee with { Rules = Own(3) },
            };
            var mod = Mod("ai-late-boot");
            var boot = HostAccess.CreateContext(new ModInfo("ai-late-boot", "ai-late-boot", "1", ""), 0x9a01, "");
            boot.EndBoot();
            ModContext.CurrentMod = boot;
            Compiler.Define(mod, "full", block);
            Assert.Empty(written);

            var live = HostAccess.CreateContext(new ModInfo("ai-live-boot", "ai-live-boot", "1", ""), 0x9a02, "");
            ModContext.CurrentMod = live;
            Compiler.Define(Mod("ai-live-boot"), "full", block);
            Assert.Equal(0x9a02ul, Assert.Single(written).Native);
            live.Retire();
        }
        finally
        {
            ModContext.CurrentMod = previous;
            (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal) = (here, startOf, write);
        }
    }

    // Where another mod adds to the arsenal the behaviour starts from, the running game's count has its rules too, and the writer does not add
    // them to the block's: Kiln cannot tell the game's apart, so it adds no rule where they would fill the 32, and says that, not that the block's
    // rules are full.
    [Theory]
    [InlineData(false, 29, false)]
    [InlineData(false, 20, true)]
    [InlineData(true, 29, false)]
    [InlineData(true, 20, true)]
    public void Another_mods_additions_to_the_arsenal_it_starts_from_are_said_as_such(bool client, int own, bool after)
    {
        var (here, startOf, write) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal);
        var written = new List<ArsenalSpec>();
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" ? (2, false) : null;   // 1 of the game's and 1 another mod added
            NpcCompiler.WriteArsenal = (_, spec, _, _, _) => written.Add(spec);
            NpcServerSide.OnTickThread = () => !client;
            NpcServerSide.IsClient = () => client;
            var mod = Mod($"ai-extended-{client}-{own}");
            Compiler.Define(mod, "full", new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.VukahMelee with { Rules = Own(own) },
            });
            if (client)
            {
                (NpcServerSide.OnTickThread, NpcServerSide.ServerRunning) = (() => true, () => true);
                NpcServerSide.OnTick(1);
            }
            Assert.Equal(after, Assert.Single(written).Rules.Any(r => r.Name == "full.afterFlee"));
            var said = mod.Warnings.Where(w => w.Contains("WaitAfterFlee", StringComparison.Ordinal)).ToList();
            if (after) Assert.Empty(said);
            else Assert.Contains("another mod adds rules to the arsenal of Enemy_Vukah_Melee", Assert.Single(said), StringComparison.Ordinal);
            Assert.DoesNotContain(said, w => w.Contains("rules are full", StringComparison.Ordinal));
            Assert.Equal(after ? "in" : "extended", AfterFleeOf(mod, "full"));
        }
        finally { (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal) = (here, startOf, write); }
    }

    // kiln.creatures as it writes an arsenal: each owner's additions after the arsenal it starts from, in the order they were written (an owner who
    // writes again goes last), and one that would take it past 32 rules refused whole.
    private sealed class FakeWriter(int start)
    {
        public readonly List<(ulong Owner, string Source, int Rules, bool Kilns)> Layers = [];
        public Guid Id;

        public void Write(Guid id, ulong owner, string source, int rules, bool kilns)
        {
            Id = id;
            Layers.RemoveAll(l => l.Owner == owner);
            Layers.Add((owner, source, rules, kilns));
        }

        public List<(ulong Owner, string Source, int Rules, bool Kilns)> Applied()
        {
            var n = start;
            var applied = new List<(ulong Owner, string Source, int Rules, bool Kilns)>();
            foreach (var l in Layers.Where(l => n + l.Rules <= 32))
            {
                n += l.Rules;
                applied.Add(l);
            }
            return applied;
        }
    }

    // Another owner can add to a block's arsenal too (Arsenals.Extend of its Arsenal, a data pack's "extends"), and those rules count in its
    // 32. Kiln cannot count them, so its rule steps back wherever there are any: before the block's arsenal is
    // written (on a game client, or after the block's mod loads again), or after (then the block's is written again without it, before the other
    // goes in). A block with 29 rules of its own and Flee.Below on the Vukah's arsenal (1), and 1 rule of another mod's, made 32 before 1.0, and loads
    // so still, whichever goes first.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void Another_owners_additions_to_its_arsenal_load_as_they_did_before_Kilns_rule(bool client, bool otherFirst)
    {
        var (here, startOf, write, layers) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal, NpcCompiler.LayersOn);
        var game = new FakeWriter(1);
        var other = Creatures.OwnerKey.Named("another-mod");
        void Other()
        {
            Arsenals.Writing?.Invoke(game.Id, other, "");   // as Arsenals.Write tells it
            game.Write(game.Id, other.Native, "", 1, false);
        }
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" ? (1, true) : null;
            NpcCompiler.WriteArsenal = (id, spec, owner, _, source) =>
                game.Write(id, owner.Native, source, spec.Rules.Count + (spec.PickTarget != null ? 1 : 0), spec.Rules.Any(r => r.Name == "full.afterFlee"));
            NpcCompiler.LayersOn = _ => game.Layers.Select(l => (l.Owner, l.Source));
            NpcServerSide.OnTickThread = () => !client;
            NpcServerSide.IsClient = () => client;
            var mod = Mod($"ai-others-{client}-{otherFirst}");
            if (otherFirst) Other();
            Compiler.Define(mod, "full", new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.VukahMelee with { Rules = Own(29) },
            });
            if (client)
            {
                (NpcServerSide.OnTickThread, NpcServerSide.ServerRunning) = (() => true, () => true);
                NpcServerSide.OnTick(1);
            }
            if (!otherFirst)
            {
                Assert.True(Assert.Single(game.Layers).Kilns);   // room for it while the block's are alone
                var (shown, shownText) = (mod.Lowered["full"], mod.Lowered["full"].ToJsonString());
                Other();
                Assert.NotSame(shown, mod.Lowered["full"]);   // a new document: the one read before is left as it was
                Assert.Equal(shownText, shown.ToJsonString());
            }
            Assert.Equal(2, game.Layers.Count);
            Assert.Equal(game.Layers, game.Applied());   // nothing refused
            Assert.DoesNotContain(game.Layers, l => l.Kilns);
            Assert.Contains(mod.Warnings, w => w.Contains("full: ai.flee: another owner adds to its arsenal", StringComparison.Ordinal));
            Assert.DoesNotContain(Rules(mod, "full").AsArray(), r => ((string?)r!["name"])!.StartsWith("full.afterFlee", StringComparison.Ordinal));
            Assert.Equal("others", AfterFleeOf(mod, "full"));
        }
        finally { (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal, NpcCompiler.LayersOn) = (here, startOf, write, layers); }
    }

    // Only another owner's write takes Kiln's rule out, and only while the block's arsenal is there: a block whose mod has gone is not written again.
    [Fact]
    public void Kilns_rule_steps_back_only_for_another_owner_while_the_block_is_there()
    {
        var (here, startOf, write, layers) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal, NpcCompiler.LayersOn);
        var game = new FakeWriter(1);
        var writes = 0;
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" ? (1, true) : null;
            NpcCompiler.WriteArsenal = (id, spec, owner, _, source) =>
            {
                writes++;
                game.Write(id, owner.Native, source, spec.Rules.Count, spec.Rules.Any(r => r.Name == "back.afterFlee"));
            };
            NpcCompiler.LayersOn = _ => game.Layers.Select(l => (l.Owner, l.Source));
            NpcServerSide.OnTickThread = () => true;
            NpcServerSide.IsClient = () => false;
            var mod = Mod("ai-others-gone");
            Compiler.Define(mod, "back", new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.VukahMelee with { Rules = Own(3) },
            });
            var (id, mine) = (game.Id, Assert.Single(game.Layers));
            Assert.True(mine.Kilns);
            Arsenals.Writing?.Invoke(Guid.NewGuid(), Creatures.OwnerKey.Named("another-mod"), "");   // another arsenal's write: nothing
            Assert.Equal(1, writes);
            // its owner's other write there (its own Arsenals.Extend) takes the place of the block's additions, as it did before: nothing of Kiln's
            Arsenals.Writing?.Invoke(id, new Creatures.OwnerKey(mine.Owner, null, "blocks"), "its own extend");
            Assert.Equal(1, writes);
            Arsenals.Writing?.Invoke(id, new Creatures.OwnerKey(mine.Owner, null, "blocks"), mine.Source);   // the block's own: nothing
            Assert.Equal(1, writes);
            game.Layers.Clear();   // its mod unloads
            Arsenals.Writing?.Invoke(id, Creatures.OwnerKey.Named("another-mod"), "");
            Assert.Equal(1, writes);
            Assert.Empty(game.Layers);
            Assert.DoesNotContain(mod.Warnings, w => w.Contains("another owner adds", StringComparison.Ordinal));
        }
        finally { (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal, NpcCompiler.LayersOn) = (here, startOf, write, layers); }
    }

    // kiln.creatures' table as far as Arsenals.Write and RulePump use it, on the tick thread: every call succeeds and does nothing.
    private static unsafe class FakeArsenals
    {
        private sealed class OnTheTickThread : IKilnBackend
        {
            public string Version => "test";
            public bool IsTickThread => true;
            public bool HasFeature(string name) => false;
            public void Log(ulong owner, LogLevel level, string text) { }
            public nint Service(string name, uint minVersion) => 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Define(ulong owner, NativeStr json, byte* error, nuint cap, nuint* len) => CreaturesNative.Ok;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Remove(ulong owner, CreaturesNative.GuidBytes* g) => CreaturesNative.Ok;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Pick(ulong owner, CreaturesNative.GuidBytes* g, uint on) => CreaturesNative.Ok;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Override(ulong owner, uint e, CreaturesNative.AttackOverride* o) => CreaturesNative.Ok;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Clear(uint slot) => CreaturesNative.Ok;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Pump(uint flags) { }

        // Inside run only (a creature block's Register, outside it, finds no kiln.creatures and leaves it); a run inside a run keeps the outer table.
        public static void Run(Action run)
        {
            var table = new CreaturesNative.Table
            {
                ArsenalDefine = &Define, ArsenalRemove = &Remove, AttackPickArsenal = &Pick, SetAttackOverride = &Override, RulesConditionClear = &Clear,
                RulesPump = &Pump,
            };
            *(uint*)&table = (uint)sizeof(CreaturesNative.Table);
            var field = typeof(CreaturesNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
            var (previous, backend) = (field.GetValue(null), Backend.Current);
            try
            {
                field.SetValue(null, Pointer.Box(&table, typeof(CreaturesNative.Table*)));
                Backend.Current = new OnTheTickThread();
                run();
            }
            finally
            {
                Backend.Current = backend;
                field.SetValue(null, previous);
            }
        }
    }

    // What a rule of a block runs by code (a cast, an effect, its target picker) goes with the mod it was written for: a data file's block is
    // Kiln's own work, and no mod's unload stops it. Where another mod's Arsenals.Extend takes Kiln's rule out, the block's arsenal is written again
    // inside that mod's call; it is written as the block's own write was, so that mod's unload later stops nothing of the block's, as before 1.0.
    [Fact]
    public void A_block_written_again_for_another_owner_runs_its_rules_as_before_when_that_owner_unloads()
    {
        var (here, startOf, write) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal);
        var other = HostAccess.CreateContext(new ModInfo("ai-extends", "ai-extends", "1.0.0", "no-such-folder"), 7301, "no-such-folder");
        var writtenAs = new List<(ModContext? Mod, bool Kilns)>();
        var mod = Mod("ai-rewritten");
        Guid? id = null;
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" ? (1, true) : null;
            NpcCompiler.WriteArsenal = (arsenal, spec, owner, m, source) => FakeArsenals.Run(() =>
            {
                writtenAs.Add((ModContext.CurrentMod, spec.Rules.Any(r => r.Name == "full.afterFlee")));
                Arsenals.DefineFor(arsenal, spec, owner, m, source);
            });
            NpcServerSide.OnTickThread = () => true;
            NpcServerSide.IsClient = () => false;
            Assert.Null(ModContext.CurrentMod);   // as a data file's block is compiled: Kiln's own work
            Compiler.Define(mod, "full", new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 }, PickTarget = _ => default },
                Behaviour = Behaviours.VukahMelee with { Rules = Own(3) },
            });
            id = Guid.Parse((string)mod.Lowered["full"]["creature"]!["arsenal"]!);
            var first = Assert.Single(writtenAs);
            Assert.True(first.Kilns);
            ModContext.CurrentMod = other;   // the other mod's code
            try { FakeArsenals.Run(() => Arsenals.Extend(id.Value, new ArsenalSpec { Rules = [new ArsenalRule { Name = "theirs", If = [Is.HealthBelow(0.2)], Do = [Act.Immune()] }] })); }
            finally { ModContext.CurrentMod = null; }
            Assert.Equal(2, writtenAs.Count);
            Assert.False(writtenAs[1].Kilns);   // written again without Kiln's rule
            // the other mod unloads (Creatures.Retire: Arsenals.Retire, then RulePump.Retire): its code goes, the block's stays
            FakeArsenals.Run(() => Arsenals.RemoveOwned(new Creatures.OwnerKey(other.Owner, other, other.Info.Id), null));
            RulePump.Retire(other);
            var block = Assert.Single(Arsenals.HandlesOf(id.Value));
            var actions = (System.Collections.IDictionary)typeof(RulePump).GetField("ActionsById", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            Assert.NotEmpty(block.Actions);   // its target picker
            Assert.All(block.Actions, a => Assert.NotNull(actions[a]!.GetType().GetField("Fn")!.GetValue(actions[a])));
            Assert.All(writtenAs, w => Assert.Null(w.Mod));   // both writes as Kiln's own work, as the block was compiled
        }
        finally
        {
            if (id is { } arsenal) FakeArsenals.Run(() => { foreach (var h in Arsenals.HandlesOf(arsenal)) Arsenals.Remove(h); });
            RulePump.Retire(other);
            (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal) = (here, startOf, write);
        }
    }

    // At exactly 32 before 1.0 with more owners than one, or with one that adds and takes its additions away again: the Vukah's 1, 28 rules of the
    // block's own and Flee.Below, and 1 rule of each other owner's. What loaded before 1.0 loads so still, in any order; and where the others have
    // gone again before the block's arsenal is written, Kiln's rule has its room (32 with it).
    [Theory]
    [InlineData(2, 0, 0)]
    [InlineData(2, 1, 0)]
    [InlineData(2, 2, 0)]
    [InlineData(1, 1, 1)]
    [InlineData(1, 0, 1)]
    public void More_owners_and_one_that_goes_again_leave_what_loaded_before(int others, int before, int goneBefore)
    {
        var (here, startOf, write, layers) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal, NpcCompiler.LayersOn);
        var game = new FakeWriter(1);
        void Other(int n)
        {
            var o = Creatures.OwnerKey.Named($"another-mod-{n}");
            Arsenals.Writing?.Invoke(game.Id, o, "");
            game.Write(game.Id, o.Native, "", 1, false);
        }
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" ? (1, true) : null;
            NpcCompiler.WriteArsenal = (id, spec, owner, _, source) => game.Write(id, owner.Native, source, spec.Rules.Count, spec.Rules.Any(r => r.Name == "many.afterFlee"));
            NpcCompiler.LayersOn = _ => game.Layers.Select(l => (l.Owner, l.Source));
            NpcServerSide.OnTickThread = () => true;
            NpcServerSide.IsClient = () => false;
            var mod = Mod($"ai-many-{others}-{before}-{goneBefore}");
            for (var n = 0; n < goneBefore; n++)
            {
                Other(100 + n);
                game.Layers.RemoveAll(l => l.Owner == Creatures.OwnerKey.Named($"another-mod-{100 + n}").Native);   // its mod unloads
            }
            for (var n = 0; n < before; n++) Other(n);
            Compiler.Define(mod, "many", new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.VukahMelee with { Rules = Own(others == 2 ? 28 : 29) },
            });
            Assert.Equal(before == 0, game.Layers.Single(l => l.Source == "blocks:many").Kilns);   // room for it where the block's are alone
            for (var n = before; n < others; n++) Other(n);
            Assert.Equal(others + 1, game.Layers.Count);
            Assert.Equal(game.Layers, game.Applied());   // nothing refused
            Assert.DoesNotContain(game.Layers, l => l.Kilns);
            Assert.Equal(32, 1 + game.Layers.Sum(l => l.Rules));
            Assert.Single(mod.Warnings, w => w.Contains("many: ai.flee: another owner adds to its arsenal", StringComparison.Ordinal));
        }
        finally { (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal, NpcCompiler.LayersOn) = (here, startOf, write, layers); }
    }

    // Design A (coordinator, December 20): Kiln adds its rule only to creature blocks of mods made for mod API 1.0 or later, as ModContext.BuiltForApi
    // has it (ModApiBuiltFor.Of: kiln.mod.json's kilnBuild.api, else the floor of apiVersion), decided once where the block is defined. A data file's
    // block (Kiln's own work) follows the mod whose data it is, a block from code the mod whose code defines it. A block of a mod made before 1.0
    // gets no rule, no warning and one info line, and its Lowered says why.
    [Theory]
    [InlineData("kilnBuild.api 1.0.0 beside apiVersion 0.1 (a 1.0 build with a lower floor)", "1.0.0", true)]
    [InlineData("apiVersion 1.0", "1.0.0", true)]
    [InlineData("apiVersion 1.4", "1.4.0", true)]
    [InlineData("apiVersion 0.2.69 (what the 33.x SDK writes)", "0.2.69", false)]
    [InlineData("apiVersion 0.1", "0.1.0", false)]
    [InlineData("neither reads", null, false)]
    public void Kilns_rule_goes_only_into_blocks_of_mods_made_for_1_0(string manifest, string? builtFor, bool kilns)
    {
        var (here, startOf, write) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal);
        var written = new List<ArsenalSpec>();
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" ? (1, true) : null;
            NpcCompiler.WriteArsenal = (_, spec, _, _, _) => written.Add(spec);
            NpcServerSide.OnTickThread = () => true;
            NpcServerSide.IsClient = () => false;
            foreach (var fromCode in new[] { false, true })
            {
                var mod = Mod($"ai-made-{builtFor ?? "none"}-{manifest.Length}-{fromCode}", builtFor);
                var said = Listen();
                ModContext.CurrentMod = fromCode ? _list.Contexts[^1] : null;   // its OnLoad, or the data pass (Kiln's own work)
                try
                {
                    Compiler.Define(mod, "runner", new CreatureBlock
                    {
                        Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.VukahMelee with { Rules = Own(3) },
                    });
                }
                finally { ModContext.CurrentMod = null; }
                var what = $"{manifest}, {(fromCode ? "from code" : "a data file's")}";
                Assert.True(kilns == written[^1].Rules.Any(r => r.Name == "runner.afterFlee"), what);
                Assert.True(kilns == Rules(mod, "runner").AsArray().Any(r => (string?)r!["name"] == "runner.afterFlee"), what);
                Assert.Equal(kilns ? "in" : "notBuiltFor1.0", AfterFleeOf(mod, "runner"));
                Assert.DoesNotContain(mod.Warnings, w => w.Contains("WaitAfterFlee", StringComparison.Ordinal));
                var lines = said.Lines.Where(l => l.Text.Contains("WaitAfterFlee", StringComparison.Ordinal)).ToList();
                if (kilns) Assert.Empty(lines);
                else
                {
                    var line = Assert.Single(lines);
                    Assert.Equal(LogLevel.Info, line.Level);
                    Assert.Contains($"block creature runner: ai.flee: the mod is made for mod API {builtFor ?? "(not known)"}, before 1.0, so Kiln adds no rule", line.Text, StringComparison.Ordinal);
                }
                Backend.Current = _backend;
            }
        }
        finally { (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal) = (here, startOf, write); }
    }

    // The arsenals Kiln's rule went into (NpcCompiler.KilnRuleIn), which its Arsenals.Writing hook looks in.
    private static System.Collections.IDictionary KilnRuleIn() =>
        (System.Collections.IDictionary)typeof(NpcCompiler).GetField("KilnRuleIn", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    // Rounds 4 to 8's threshold cases, for a block of a mod made before 1.0 (design A): its arsenal is written once, as before 1.0 (its own rules,
    // running away's and the picker, no rule of Kiln's), nothing another owner adds to it is refused, no hook writes it again, no warning, one info
    // line, and its Lowered is the one document it shows from the start. The Vukah's arsenal the behaviour starts from has 1 rule.
    [Theory]
    [InlineData(false, 1, true, 29, false, 0, 0)]   // 31: at 1.0, room for Kiln's rule
    [InlineData(false, 1, true, 30, false, 0, 0)]   // 32: full
    [InlineData(true, 1, true, 29, false, 0, 0)]    // a game client's block: its world writes the arsenal
    [InlineData(true, -1, true, 10, false, 0, 0)]   // the arsenal it starts from can't be counted
    [InlineData(false, 2, false, 20, false, 0, 0)]  // another mod adds to the arsenal it starts from
    [InlineData(false, 1, true, 29, false, 1, 0)]   // another owner adds to the block's arsenal before the block's write
    [InlineData(true, 1, true, 29, false, 1, 0)]
    [InlineData(false, 1, true, 29, false, 0, 1)]   // after it: at 1.0 the hook writes it again
    [InlineData(true, 1, true, 29, false, 0, 1)]
    [InlineData(false, 1, true, 28, false, 1, 1)]   // two other owners, one on each side
    [InlineData(false, 1, true, 28, true, 0, 1)]    // with a target picker
    public void A_block_of_a_mod_made_before_1_0_loads_as_before_at_every_threshold(bool client, int start, bool exact, int own, bool picker, int before, int after)
    {
        var (here, startOf, write, layers) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal, NpcCompiler.LayersOn);
        var game = new FakeWriter(start < 0 ? 1 : start);
        var writes = 0;
        void Other(int n)
        {
            var o = Creatures.OwnerKey.Named($"another-mod-{n}");
            Arsenals.Writing?.Invoke(game.Id, o, "");   // as Arsenals.Write tells it
            game.Write(game.Id, o.Native, "", 1, false);
        }
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" && start >= 0 ? (start, exact) : null;
            NpcCompiler.WriteArsenal = (id, spec, owner, _, source) =>
            {
                writes++;
                game.Write(id, owner.Native, source, spec.Rules.Count + (spec.PickTarget != null ? 1 : 0), spec.Rules.Any(r => r.Name?.StartsWith("full.afterFlee", StringComparison.Ordinal) == true));
            };
            NpcCompiler.LayersOn = _ => game.Layers.Select(l => (l.Owner, l.Source));
            NpcServerSide.OnTickThread = () => !client;
            NpcServerSide.IsClient = () => client;
            var mod = Mod($"ai-before-{client}-{start}-{exact}-{own}-{picker}-{before}-{after}", "0.2.69");
            var said = Listen();
            for (var n = 0; n < before; n++) Other(n);
            Compiler.Define(mod, "full", new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 }, PickTarget = picker ? _ => default : null },
                Behaviour = Behaviours.VukahMelee with { Rules = Own(own) },
            });
            var (shown, shownText) = (mod.Lowered["full"], mod.Lowered["full"].ToJsonString());
            if (client)
            {
                (NpcServerSide.OnTickThread, NpcServerSide.ServerRunning) = (() => true, () => true);   // the world it hosts runs
                NpcServerSide.OnTick(1);
            }
            for (var n = before; n < before + after; n++) Other(n);
            Assert.Equal(1, writes);   // no hook wrote it again
            var mine = Assert.Single(game.Layers, l => l.Source == "blocks:full");
            Assert.False(mine.Kilns);
            Assert.Equal(own + 1 + (picker ? 1 : 0), mine.Rules);
            Assert.Equal(game.Layers, game.Applied());   // nothing refused
            Assert.True(1 + game.Layers.Sum(l => l.Rules) <= 32);
            Assert.Same(shown, mod.Lowered["full"]);
            Assert.Equal(shownText, shown.ToJsonString());
            Assert.DoesNotContain(Rules(mod, "full").AsArray(), r => ((string?)r!["name"])!.StartsWith("full.afterFlee", StringComparison.Ordinal));
            Assert.Equal("notBuiltFor1.0", AfterFleeOf(mod, "full"));
            Assert.DoesNotContain(mod.Warnings, w => w.Contains("WaitAfterFlee", StringComparison.Ordinal));
            Assert.Equal(LogLevel.Info, Assert.Single(said.Lines, l => l.Text.Contains("WaitAfterFlee", StringComparison.Ordinal)).Level);
            Assert.False(KilnRuleIn().Contains(Guid.Parse((string)mod.Lowered["full"]["creature"]!["arsenal"]!)));
        }
        finally { (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal, NpcCompiler.LayersOn) = (here, startOf, write, layers); }
    }

    // Review 8: another owner can build on a block's arsenal without writing to it: an arsenal of its own that starts from the block's
    // (ArsenalSpec.From with CreatureHandle.Arsenal, or a data pack's "from" with its GUID). kiln.creatures starts that arsenal from the block's
    // as written, Kiln's rule and all (arsenal.cpp rebuild: a "from" with no game record is read as installed), and refuses its additions whole
    // past 32 (apply_layer). The Vukah's 1, 29 rules of the block's own and Flee.Below made 31 before 1.0, and the other arsenal's 1 rule made 32.
    // A block of a mod made before 1.0 gets no rule of Kiln's (design A), so that arsenal has the room it had.
    [Fact]
    public void An_arsenal_another_owner_starts_from_the_blocks_has_the_room_it_had_before()
    {
        var (from, kilns, writes) = StartsFrom("0.2.69", 29);
        Assert.True(from + 1 <= 32,
            $"the other owner's arsenal starts from {from} rules and adds 1: {from + 1}, so kiln.creatures refuses its additions whole; before 1.0 it made {from + 1 - (kilns ? 1 : 0)}");
        Assert.False(kilns);   // a mod made before 1.0: no rule of Kiln's
        Assert.Equal(1, writes);
    }

    // Known limit among mods made for 1.0 (design A; no baseline before 1.0): an arsenal another owner starts from a 1.0 block's starts from Kiln's
    // rule too. Nothing writes to the block's arsenal, so Kiln's rule does not step back, and at exactly 32 with it the other arsenal's additions
    // are refused whole. One rule fewer makes room: one fewer of the block's own (Kiln's rule still goes in), or of the other arsenal's additions.
    [Theory]
    [InlineData(29, false)]   // 1 + 29 + Flee.Below + Kiln's rule = 32, and the other arsenal's 1 makes 33
    [InlineData(28, true)]    // one rule fewer of the block's own: 31 with Kiln's rule, and the other arsenal's 1 makes 32
    public void Known_limit_an_arsenal_another_owner_starts_from_a_1_0_blocks_counts_Kilns_rule(int own, bool fits)
    {
        var (from, kilns, writes) = StartsFrom("1.0.0", own);
        Assert.True(kilns);
        Assert.Equal(1, writes);   // the hook saw no write to the block's arsenal
        Assert.Equal(fits, from + 1 <= 32);
    }

    // A block with Flee.Below and own rules of its own on the Vukah's arsenal, written on a dedicated server through the real Arsenals.DefineFor; then
    // another mod defines an arsenal of its own From the block's with 1 rule. What kiln.creatures starts that arsenal from (the Vukah's 1 and the
    // block's arsenal as last written), whether Kiln's rule is in it, and how often the block's arsenal was written.
    private (int From, bool Kilns, int Writes) StartsFrom(string builtFor, int own)
    {
        var (here, startOf, write) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal);
        var other = HostAccess.CreateContext(new ModInfo("ai-starts-from", "ai-starts-from", "1.0.0", "no-such-folder"), 7302, "no-such-folder");
        var written = new List<ArsenalSpec>();
        var mod = Mod($"ai-from-{builtFor}-{own}", builtFor);
        Guid? id = null, theirs = null;
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" ? (1, true) : null;
            NpcCompiler.WriteArsenal = (arsenal, spec, owner, m, source) => FakeArsenals.Run(() =>
            {
                written.Add(spec);
                Arsenals.DefineFor(arsenal, spec, owner, m, source);
            });
            NpcServerSide.OnTickThread = () => true;
            NpcServerSide.IsClient = () => false;
            Compiler.Define(mod, "full", new CreatureBlock
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.VukahMelee with { Rules = Own(own) },
            });
            id = Guid.Parse((string)mod.Lowered["full"]["creature"]!["arsenal"]!);
            ModContext.CurrentMod = other;   // the other mod's code: an arsenal of its own that starts from the block's
            try
            {
                FakeArsenals.Run(() => theirs = Arsenals.Define("elite", new ArsenalSpec
                {
                    From = id, Rules = [new ArsenalRule { Name = "theirs", If = [Is.HealthBelow(0.2)], Do = [Act.Immune()] }],
                }).Id);
            }
            finally { ModContext.CurrentMod = null; }
            var block = written[^1];
            return (1 + block.Rules.Count + (block.PickTarget != null ? 1 : 0), block.Rules.Any(r => r.Name == "full.afterFlee"), written.Count);
        }
        finally
        {
            FakeArsenals.Run(() =>
            {
                foreach (var a in new[] { id, theirs })
                    if (a is { } g)
                        foreach (var h in Arsenals.HandlesOf(g)) Arsenals.Remove(h);
            });
            RulePump.Retire(other);
            (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal) = (here, startOf, write);
        }
    }

    // A game client's mod that loads again in the menu has its block's arsenal written twice when the world it hosts runs: the first load's write
    // waits too (NpcServerSide). That one changes no document of the first load, which a reader may still hold; Lowered shows the second's as written.
    [Fact]
    public void A_block_defined_again_before_its_world_runs_leaves_the_first_document_as_it_was()
    {
        var (here, startOf, write) = (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal);
        var written = new List<ArsenalSpec>();
        try
        {
            NpcCompiler.ArsenalsHere = () => true;
            NpcCompiler.StartRulesOf = t => t == "Enemy_Vukah_Melee" ? (1, true) : null;
            NpcCompiler.WriteArsenal = (_, spec, _, _, _) => written.Add(spec);
            NpcServerSide.OnTickThread = () => false;
            NpcServerSide.IsClient = () => true;
            var mod = Mod("ai-client-again");
            CreatureBlock Block() => new()
            {
                Body = Bodies.Vukah, AI = AIs.Vukah with { Flee = new FleeBlock { Below = 0.3 } }, Behaviour = Behaviours.VukahMelee with { Rules = Own(3) },
            };
            Compiler.Define(mod, "full", Block());
            var (first, firstText) = (mod.Lowered["full"], mod.Lowered["full"].ToJsonString());
            mod.Reset();   // it loads again
            Compiler.Define(mod, "full", Block());
            (NpcServerSide.OnTickThread, NpcServerSide.ServerRunning) = (() => true, () => true);   // the world it hosts runs
            NpcServerSide.OnTick(1);
            Assert.Equal(2, written.Count);
            Assert.All(written, spec => Assert.Contains(spec.Rules, r => r.Name == "full.afterFlee"));
            Assert.Equal(firstText, first.ToJsonString());
            Assert.Null(Assert.Single(Rules(mod, "full").AsArray(), r => (string?)r!["name"] == "full.afterFlee")!["ifRoom"]);
        }
        finally { (NpcCompiler.ArsenalsHere, NpcCompiler.StartRulesOf, NpcCompiler.WriteArsenal) = (here, startOf, write); }
    }

    [Theory]
    [InlineData("flee.below", 1.5)]
    [InlineData("nightSight", -1.0)]
    [InlineData("roam", 9.0)]
    public void Wrong_values_are_refused_by_block_and_field(string field, double value)
    {
        var ai = field switch
        {
            "flee.below" => AIs.Vukah with { Flee = new FleeBlock { Below = value } },
            "nightSight" => AIs.Vukah with { NightSight = value },
            _ => AIs.Vukah with { Roam = new RoamBlock { Min = value, Max = 3 } },
        };
        var e = Assert.Throws<BlockError>(() => Compiler.Define(Mod("ai-bad"), "bad", new CreatureBlock { Body = Bodies.Vukah, AI = ai }));
        Assert.Contains("bad", e.Message, StringComparison.Ordinal);
        Assert.Contains(field, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sense_filter_by_name_must_be_registered()
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Define(Mod("ai-filter"), "picky", new CreatureBlock { Body = Bodies.Vukah, AI = AIs.Vukah with { SenseFilterName = "nobody-registered-this" } }));
        Assert.Contains("senseFilter", e.Message, StringComparison.Ordinal);
        NpcRuntime.Named(AiRuntime.Filters, "registered-filter", (Func<NpcView, EntityId, bool>)((_, _) => true));
        Compiler.Define(Mod("ai-filter2"), "picky", new CreatureBlock { Body = Bodies.Vukah, AI = AIs.Vukah with { SenseFilterName = "registered-filter" } });
    }

    [Fact]
    public void Feature_actions_take_one_feature()
    {
        Assert.Contains("\"feature\":\"Prowl\"", Act.EnableFeature(EnemyFeatures.Prowl).ToJson(), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => Act.EnableFeature(EnemyFeatures.Prowl | EnemyFeatures.Patrol));
        Assert.Throws<ArgumentException>(() => Act.DisableFeature(EnemyFeatures.None));
    }

    [Fact]
    public void The_game_kinds_are_the_games_types()
    {
        Assert.Contains("IsPlayerTargetConstrain", Is.TargetIsPlayer().ToJson(), StringComparison.Ordinal);
        Assert.Contains("\"isPlayer\":false", Is.TargetIsPlayer(false).ToJson(), StringComparison.Ordinal);
        Assert.Contains("CurrentTargetHealthPercentageConstrain", Is.TargetHealthBelow(0.3).ToJson(), StringComparison.Ordinal);
        Assert.Contains("LastHitReceivedConstrain", Is.HitWithin(2).ToJson(), StringComparison.Ordinal);
        Assert.Contains("RandomChanceConstrain", Is.Chance(0.3).ToJson(), StringComparison.Ordinal);
        Assert.Contains("\"Combat\"", Is.InCombat.ToJson(), StringComparison.Ordinal);
        Assert.Contains("RunAwayAction", Act.BackOff(3, 6).ToJson(), StringComparison.Ordinal);
        Assert.Contains("SetImmuneAction", Act.Immune().ToJson(), StringComparison.Ordinal);
        Assert.Contains("PauseAction", Act.Pause(1, 2).ToJson(), StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => Is.Chance(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => Act.Heal(-0.1));
    }

    private static JsonNode Rules(ModBlocks mod, string block) => mod.Lowered[block]["arsenal"]!["rules"]!;

    [Fact]
    public void A_data_files_rule_says_what_the_CSharp_says()
    {
        var cs = Mod("ai-twins");
        Compiler.Define(cs, "wary", new CreatureBlock
        {
            Body = Bodies.Vukah,
            Behaviour = Behaviours.VukahMelee with
            {
                Rules =
                [
                    new RuleBlock
                    {
                        Name = "panic", Every = 10, Chance = 0.3, Cooldown = 5,
                        When = [Is.HealthBelow(0.5), Is.TargetIsPlayer(), Is.HitWithin(3), Is.InCombat, Is.TargetHealthBelow(0.9)],
                        Do = [Act.Flee(), Act.Immune(), Act.BackOff(3, 6), Act.Pause(1, 2), Act.EnableFeature(EnemyFeatures.Prowl), Act.Heal(0.25)],
                    },
                ],
            },
        });
        var js = Mod("ai-twins");
        var rule = """
            { "name": "panic", "every": 10, "chance": 0.3, "cooldown": 5,
              "when": [ { "healthBelow": 0.5 }, { "targetIsPlayer": true }, { "hitWithin": 3 }, { "inCombat": true }, { "targetHealthBelow": 0.9 } ],
              "do": [ { "flee": true }, { "immune": true }, { "backOff": [3, 6] }, { "pause": [1, 2] }, { "enableFeature": "Prowl" }, { "heal": 0.25 } ] }
            """;
        var json = $$"""{ "body": "vukah", "behaviour": { "like": "vukah-melee", "rules": [ {{rule}} ] } }""";
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        BlockJson.Make<CreatureBlock>(js, "wary", doc.RootElement);
        Assert.Equal(Rules(cs, "wary").ToJsonString(), Rules(js, "wary").ToJsonString());
        Assert.Contains("code", Rules(js, "wary").ToJsonString(), StringComparison.Ordinal);   // the heal: Kiln's, queued
    }

    [Fact]
    public void Data_file_forms_are_refused_by_field()
    {
        var mod = Mod("ai-badjson");
        using var doc = System.Text.Json.JsonDocument.Parse("""{ "body": "vukah", "behaviour": { "rules": [ { "when": [ { "chance": 3 } ], "do": [ { "flee": true } ] } ] } }""");
        var e = Assert.Throws<BlockError>(() => BlockJson.Make<CreatureBlock>(mod, "rash", doc.RootElement));
        Assert.Contains("when[0].chance", e.Message, StringComparison.Ordinal);
        using var doc2 = System.Text.Json.JsonDocument.Parse("""{ "body": "vukah", "behaviour": { "rules": [ { "do": [ { "summon": { "creature": "x", "count": 40 } } ] } ] } }""");
        var e2 = Assert.Throws<BlockError>(() => BlockJson.Make<CreatureBlock>(mod, "horde", doc2.RootElement));
        Assert.Contains("do[0].summon", e2.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_summon_and_its_count_condition_are_Kilns_queued_kinds()
    {
        var mod = Mod("ai-summon");
        Compiler.Define(mod, "caller", new CreatureBlock
        {
            Body = Bodies.Vukah,
            Behaviour = Behaviours.None with
            {
                Rules = [new RuleBlock { Name = "call", Every = 10, Chance = 0.3, When = [Is.HealthBelow(0.5), Is.SummonsBelow(2), Is.EnemiesNear(1, 20)], Do = [Act.Summon("Enemy_Vukah_Melee", 2, seconds: 30)] }],
            },
        });
        var text = Rules(mod, "caller").ToJsonString();
        Assert.Contains("EnemyHealthPercentageConstrain", text, StringComparison.Ordinal);
        Assert.Contains("\"kiln\":\"code\"", text, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => Act.Summon("x", 0));
    }
    [Theory]
    [InlineData("{\"summon\":null}", "summon")]
    [InlineData("{\"summon\":{\"creature\":\"x\",\"seconds\":-1}}", "summon")]
    [InlineData("{\"summon\":{\"creature\":\" \"}}", "summon")]
    [InlineData("{\"summon\":{\"creature\":\"x\",\"side\":\"99\"}}", "summon")]
    [InlineData("{\"summon\":{\"creature\":\"x\",\"count\":null}}", "summon")]
    [InlineData("{\"summon\":{\"creature\":\"x\",\"side\":\"0\"}}", "summon")]
    [InlineData("{\"enableFeature\":\"1\"}", "enableFeature")]
    [InlineData("{\"pause\":[3,1]}", "pause")]
    [InlineData("{\"backOff\":[null,1]}", "backOff")]
    [InlineData("{\"flee\":false}", "flee")]
    [InlineData("{\"heal\":0.1,\"summon\":\"x\"}", "heal")]
    [InlineData("{\"on\":\"self\",\"apply\":null}", "apply")]
    public void Malformed_actions_report_the_block_and_field(string action, string field)
    {
        var json = "{\"body\":\"vukah\",\"behaviour\":{\"rules\":[{\"do\":[" + action + "]}]}}";
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var error = Assert.Throws<BlockError>(() => BlockJson.Make<CreatureBlock>(Mod("ai-refuse"), "bad", doc.RootElement));
        Assert.Contains("bad", error.Message, StringComparison.Ordinal);
        Assert.Contains("do[0]." + field, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"summonsBelow\":1.5}", "summonsBelow")]
    [InlineData("{\"enemiesNear\":[-1,4]}", "enemiesNear")]
    [InlineData("{\"state\":\"999\"}", "state")]
    [InlineData("{\"state\":\"4\"}", "state")]
    [InlineData("{\"alliesNear\":{\"count\":null,\"within\":2}}", "alliesNear")]
    [InlineData("{\"chance\":0.5,\"hasTarget\":true}", "chance")]
    [InlineData("{\"hitWithin\":null}", "hitWithin")]
    [InlineData("{\"not\":null}", "not")]
    public void Malformed_conditions_report_the_field(string condition, string field)
    {
        var json = "{\"body\":\"vukah\",\"behaviour\":{\"rules\":[{\"when\":[" + condition + "],\"do\":[{\"flee\":true}]}]}}";
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var error = Assert.Throws<BlockError>(() => BlockJson.Make<CreatureBlock>(Mod("ai-condition-refuse"), "bad", doc.RootElement));
        Assert.Contains("when[0]." + field, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Pending_summons_count_toward_caps_and_failed_spawns_release_capacity()
    {
        var limits = new AiLimits();
        limits.Begin(1);
        var leases = Enumerable.Range(0, AiLimits.PerCreature).Select(_ => limits.Reserve("a", 1, 0)).ToList();
        Assert.All(leases, x => Assert.NotNull(x));
        limits.Begin(2);
        Assert.Null(limits.Reserve("a", 1, 0));
        leases[0]!.Dispose();
        Assert.NotNull(limits.Reserve("a", 1, 0));
        limits.Release("a");
        Assert.All(leases, x => Assert.False(x!.Active));
        Assert.NotNull(limits.Reserve("a", 1, 0));
    }

    [Fact]
    public void Population_is_bounded_across_creatures_mods_and_recursive_summons()
    {
        var limits = new AiLimits();
        for (uint i = 0; i < AiLimits.Total; i++)
        {
            limits.Begin(i);
            Assert.NotNull(limits.Reserve(i < AiLimits.PerMod ? "a" : "b", i, 0));
        }
        limits.Begin(999);
        Assert.Null(limits.Reserve("a", 1000, 0));
        Assert.Null(limits.Reserve("c", 1000, 0));
        limits.Release("a");
        Assert.NotNull(limits.Reserve("c", 1000, AiLimits.MaxDepth - 1));
        Assert.Null(limits.Reserve("c", 1000, AiLimits.MaxDepth));
    }

    [Fact]
    public void Queued_actions_and_summon_births_have_per_tick_budgets()
    {
        var limits = new AiLimits();
        limits.Begin(1);
        for (var i = 0; i < 4; i++) Assert.True(limits.Action(1));
        Assert.False(limits.Action(1));
        limits.Begin(1); // another handler on the same tick cannot reset the budget
        Assert.False(limits.Action(1));
        for (uint i = 2; i <= 16; i++)
            for (var j = 0; j < 4; j++) Assert.True(limits.Action(i));
        Assert.False(limits.Action(17));
        for (uint i = 0; i < 16; i++) Assert.NotNull(limits.Reserve("a", i, 0));
        Assert.Null(limits.Reserve("a", 16, 0));
        limits.Begin(2);
        Assert.True(limits.Action(1));
        Assert.NotNull(limits.Reserve("a", 16, 0));
    }

    [Fact]
    public void CSharp_rejects_invalid_values_before_registering_deferred_code()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Is.EnemiesNear(-1, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => Is.AlliesNear(1, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => Is.SummonsBelow(-1));
        Assert.Throws<ArgumentException>(() => Act.BackOff(8, 2));
        Assert.Throws<ArgumentException>(() => Act.Pause(8, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => Act.Summon("x", seconds: double.NaN));
        Assert.Throws<ArgumentException>(() => Act.Summon("x", side: (SummonSide)99));
        Assert.Throws<ArgumentException>(() => Act.EnableFeature((EnemyFeatures)0x80000000));
        Assert.Throws<ArgumentException>(() => Is.InState(new[] { (EnemyState)254 }));
    }

    // Loaded through a collectible context below; its delegate must not root that context after unload.
    public static bool CollectibleFilter(NpcView npc, EntityId other) => true;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference RegisterCollectibleFilter()
    {
        var context = new System.Runtime.Loader.AssemblyLoadContext("npcai-filter-cleanup", isCollectible: true);
        var assembly = context.LoadFromAssemblyPath(typeof(NpcAiTests).Assembly.Location);
        var method = assembly.GetType(typeof(NpcAiTests).FullName!)!.GetMethod(nameof(CollectibleFilter))!;
        var filter = method.CreateDelegate<Func<NpcView, EntityId, bool>>();
        AiRuntime.RegisterFilter("collectible-filter", filter);
        Assert.NotNull(AiRuntime.FindFilter("kiln", "collectible-filter"));
        context.Unload();
        Assert.Null(AiRuntime.FindFilter("kiln", "collectible-filter"));
        return new WeakReference(context);
    }

    [Fact]
    public void Unloading_removes_named_filters_and_releases_the_collectible_context()
    {
        var context = RegisterCollectibleFilter();
        for (var i = 0; i < 10 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(context.IsAlive);
    }

    private sealed class ListedMods(params ModEntry[] entries) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => entries;
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => Array.Find(entries, e => e.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private static ModEntry Loaded(ModContext instance) =>
        new(instance.Info.Id, instance.Info.Name, instance.Info.Version, ".", ModSide.Server, ModState.Loaded, null, [], 0, instance.Info);

    // Kiln.Host publishes its mod list after OnLoad returns: during a boot's OnLoad the list still has the entry from before the load (Pending, with
    // a ModInfo object of its own). What the mod registered there belongs to the instance that runs, so the first tick must not take the new entry
    // for a reload (npcai-test, dev.24: every creature block defined in OnLoad lost its relations and filter on the first tick).
    [Fact]
    public void What_a_mod_registers_in_OnLoad_stays_with_its_instance()
    {
        const string id = "ai-onload";
        var instance = HostAccess.CreateContext(new ModInfo(id, "AI OnLoad", "1", "."), 0, ".");
        var previousMods = ModsBackend.Current;
        var previousCaller = ModContext.CurrentMod;
        (NpcServerSide.OnTickThread, NpcServerSide.IsClient, NpcServerSide.ServerRunning) = (() => true, () => false, () => true);
        try
        {
            // OnLoad at boot: the entry from before the load, as Kiln.Host makes it (its own ModInfo)
            ModsBackend.Current = new ListedMods(new ModEntry(id, "AI OnLoad", "1", ".", ModSide.Server, ModState.Pending, null, [], -1, new ModInfo(id, "AI OnLoad", "1", ".")));
            ModContext.CurrentMod = instance;
            AiRuntime.RegisterFilter("onload-filter", (_, _) => true);
            ModContext.CurrentMod = previousCaller;
            ModsBackend.Current = new ListedMods(Loaded(instance));   // after OnLoad: the list names it
            AiRuntime.OnTick(1);
            Assert.NotNull(AiRuntime.FindFilter(id, "onload-filter"));

            // a reload is another instance under the same id: what the old one registered goes
            var reloaded = HostAccess.CreateContext(new ModInfo(id, "AI OnLoad", "1", "."), 0, ".");
            ModsBackend.Current = new ListedMods(Loaded(reloaded));
            AiRuntime.OnTick(2);
            Assert.Null(AiRuntime.FindFilter(id, "onload-filter"));
        }
        finally
        {
            AiRuntime.Retire(id);
            ModContext.CurrentMod = previousCaller;
            ModsBackend.Current = previousMods;
        }
    }

    // A late call is code of a mod that already unloaded (its thread, a timer, an await) that still calls Kiln. A reload's new
    // instance took the watch; the old one's late call used to take it back and retire everything the new one set.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_retires_nothing_the_next_load_set()
    {
        const string id = "ai-late";
        var old = HostAccess.CreateContext(new ModInfo(id, "AI Late", "1", "."), 0, ".");
        var next = HostAccess.CreateContext(new ModInfo(id, "AI Late", "1", "."), 0, ".");
        var previousMods = ModsBackend.Current;
        var previousCaller = ModContext.CurrentMod;
        (NpcServerSide.OnTickThread, NpcServerSide.IsClient, NpcServerSide.ServerRunning) = (() => true, () => false, () => true);
        try
        {
            old.Retire();
            ModsBackend.Current = new ListedMods(Loaded(next));
            ModContext.CurrentMod = next;
            AiRuntime.RegisterFilter("kept", (_, _) => true);
            ModContext.CurrentMod = previousCaller;
            int State() => (AiRuntime.FindFilter(id, "kept") is null ? 1 : 0) + (AiRuntime.FindFilter(id, "late") is null ? 0 : 2);
            Kiln.TestKit.LateCalls.LateCall(old, () => AiRuntime.RegisterFilter("late", (_, _) => true), State, refused: static _ => false);  // Blocks.SenseFilter
            AiRuntime.OnTick(1);
            Assert.Equal(0, State());
        }
        finally
        {
            AiRuntime.Retire(id);
            ModContext.CurrentMod = previousCaller;
            ModsBackend.Current = previousMods;
        }
    }

    [Fact]
    public void Json_action_modifier_order_does_not_change_the_action()
    {
        var mod = Mod("ai-order");
        using var doc = System.Text.Json.JsonDocument.Parse("""{ "body": "vukah", "behaviour": { "rules": [ { "do": [ { "wait": true, "play": "11111111-1111-1111-1111-111111111111" } ] } ] } }""");
        BlockJson.Make<CreatureBlock>(mod, "ordered", doc.RootElement);
        Assert.Contains("PlayActionSequenceAction", Rules(mod, "ordered").ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("waitUntilFinished", Rules(mod, "ordered").ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Raw_game_kinds_can_have_fields_that_are_also_shorthand_names()
    {
        var mod = Mod("ai-raw-kinds");
        using var doc = System.Text.Json.JsonDocument.Parse("""{ "body": "vukah", "behaviour": { "rules": [ { "when": [ { "type": "RandomChanceConstrain", "chance": 0.5 } ], "do": [ { "type": "SetImmuneAction", "immune": true } ] } ] } }""");
        BlockJson.Make<CreatureBlock>(mod, "raw", doc.RootElement);
        var text = Rules(mod, "raw").ToJsonString();
        Assert.Contains("RandomChanceConstrain", text, StringComparison.Ordinal);
        Assert.Contains("SetImmuneAction", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Json_not_recurses_into_AI_conditions()
    {
        var mod = Mod("ai-not");
        using var doc = System.Text.Json.JsonDocument.Parse("""{ "body": "vukah", "behaviour": { "rules": [ { "when": [ { "not": { "inCombat": true } } ], "do": [ { "flee": true } ] } ] } }""");
        BlockJson.Make<CreatureBlock>(mod, "negated", doc.RootElement);
        var text = Rules(mod, "negated").ToJsonString();
        Assert.Contains("StateConstrain", text, StringComparison.Ordinal);
        Assert.Contains("\"negated\":true", text, StringComparison.Ordinal);
    }

}
