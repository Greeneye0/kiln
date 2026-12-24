// SPDX-License-Identifier: MIT
// NpcBlock.AI and NpcBlock.Behaviour on a villager (1.0): his fighting mind, the enemy brain his combat body gives him. What they
// lower to, what is refused by block and field (never dropped), that a data file says what the C# says, that named, inherited and
// another mod's parts are the same mind, and that an NPC without them lowers byte for byte as before. Compiled as a game client does
// (off the tick thread), with no game.
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class NpcVillagerMindTests : IDisposable
{
    private readonly NpcFixtureScope _npc = new();

    public NpcVillagerMindTests()
    {
        NpcServerSide.OnTickThread = () => false;
        NpcServerSide.IsClient = () => true;
        NpcServerSide.ServerRunning = () => false;
    }

    public void Dispose() => _npc.Dispose();

    private static readonly Guid Jab = Guid.Parse("6c1f4a2e-9b7d-4e21-8a55-0f3c2d1b9e77");
    private static readonly Guid Slash = Guid.Parse("0b9e5c6d-2f1a-4c3b-9d8e-7a6f5e4d3c2b");

    private static ModBlocks Mod(string id = "village") => new(id, 1) { ManifestClients = "mod" };

    private static NpcBlock Tobin(PartRef<AIBlock>? ai = null, PartRef<BehaviourBlock>? behaviour = null, NpcCombat? combat = null, bool fights = true) =>
        new() { Name = "Tobin", Body = Bodies.Fisher, Combat = fights ? combat ?? new NpcCombat() : null, AI = ai, Behaviour = behaviour };

    private static Lowered Lower(NpcBlock npc, ModBlocks? mod = null) => Compiler.Lower(mod ?? Mod(), "tobin", npc).Low;

    private static JsonNode Mind(Lowered low) => low.Json["villagerMind"] ?? throw new Xunit.Sdk.XunitException("no villagerMind in the lowered NPC");

    private static BlockError Refused(NpcBlock npc, ModBlocks? mod = null) => Assert.Throws<BlockError>(() => Compiler.Lower(mod ?? Mod(), "tobin", npc));

    // ---- what lowers ----

    [Fact]
    public void A_villager_with_a_combat_body_takes_an_ai_and_keeps_his_npc_file()
    {
        var plain = Lower(Tobin());
        var low = Lower(Tobin(AIs.Companion with
        {
            Sight = 25, SightAngle = 70, Aggro = 6, Threat = 2, Faction = Faction.PlayerAlly,
            Tune = new Dictionary<string, string> { ["combatSetup.preferedDistance"] = "3", ["homeZoneSetup.radius"] = "30" },
        }));
        // the boot build reads the npc file: the same bytes as the NPC without a mind
        Assert.Equal(plain.Json["npc"]!.ToJsonString(), low.Json["npc"]!.ToJsonString());
        Assert.Null(plain.Json["villagerMind"]);
        var mind = Mind(low);
        var v = mind["values"]!;
        Assert.Equal("25", (string?)v["combatCommitmentSetup.view.range"]);
        Assert.Equal("70", (string?)v["combatCommitmentSetup.view.coneHalfAngle"]);
        Assert.Equal("6", (string?)v["combatCommitmentSetup.gain.inRange.range"]);
        Assert.Equal("30", (string?)v["homeZoneSetup.radius"]);
        Assert.Equal("2", (string?)v["threatFactor"]);
        Assert.Equal("3", (string?)v["combatSetup.preferedDistance"]);
        Assert.Equal("PlayerAlly", (string?)mind["faction"]);
        Assert.Equal("Run", (string?)mind["enable"]);
        // the companion premade's own switches, CallsForHelp = false among them
        var off = Enum.Parse<EnemyFeatures>((string)mind["disable"]!);
        Assert.Equal(AIs.Companion.Disable!.Value | EnemyFeatures.CallForHelp, off);
        Assert.False((bool)mind["brain"]!);
    }

    [Fact]
    public void Sight_beyond_the_candidate_search_moves_it_and_moves_false_stands_him_still()
    {
        var mind = Mind(Lower(Tobin(new AIBlock { Sight = 90, Moves = false })));
        Assert.Equal("90", (string?)mind["values"]!["aggroSetup.viewRange"]);
        var off = Enum.Parse<EnemyFeatures>((string)mind["disable"]!);
        Assert.Equal(EnemyFeatures.Move | EnemyFeatures.Roaming | EnemyFeatures.Patrol | EnemyFeatures.Run, off);
    }

    [Fact]
    public void The_data_file_says_what_the_csharp_says()
    {
        NpcRuntime.Named(NpcRuntime.AttackPicks, "villager-mind-jab", _ => "jab");
        NpcRuntime.Named(NpcRuntime.Targets, "villager-mind-nearest", _ => default);
        var code = Lower(Tobin(
            AIs.Companion with { Sight = 25, Aggro = 6, PickTargetName = "villager-mind-nearest", PickEvery = 0.5 },
            new BehaviourBlock { Attacks = [new AttackBlock { Name = "jab", Sequence = Jab, Range = 3 }], PickAttackName = "villager-mind-jab" }));
        var data = Lower(BlockJson.Parse<NpcBlock>($$$"""
            {"name":"Tobin","body":"fisher","combat":{},
             "ai":{"like":"companion","sight":25,"aggro":6,"pickTarget":"villager-mind-nearest","pickEvery":0.5},
             "behaviour":{"attacks":[{"name":"jab","sequence":"{{{Jab}}}","range":3}],"pickAttack":"villager-mind-jab"}}
            """));
        Assert.Equal(Mind(code).ToJsonString(), Mind(data).ToJsonString());
        Assert.Equal(Jab.ToString(), (string?)Mind(data)["attacks"]!["jab"]);
        Assert.True((bool)Mind(data)["pickAttack"]!);
        Assert.True((bool)Mind(data)["pickTarget"]!);
        Assert.Equal(0.5, (double)Mind(data)["pickEvery"]!);
        Assert.Equal(code.Json["npc"]!.ToJsonString(), data.Json["npc"]!.ToJsonString());
    }

    [Fact]
    public void A_like_companion_with_its_own_disable_list_keeps_that_exact_list()
    {
        var data = Lower(BlockJson.Parse<NpcBlock>("""
            {"name":"Tobin","body":"fisher","combat":{},
             "ai":{"like":"companion","disable":"Investigate, Roaming"}}
            """));
        var off = Enum.Parse<EnemyFeatures>((string)Mind(data)["disable"]!);
        Assert.Equal(EnemyFeatures.Investigate | EnemyFeatures.Roaming | EnemyFeatures.CallForHelp, off);

        var cleared = Lower(BlockJson.Parse<NpcBlock>("""
            {"name":"Tobin","body":"fisher","combat":{},
             "ai":{"like":"companion","disable":"None","callsForHelp":true}}
            """));
        Assert.Equal("None", (string?)Mind(cleared)["disable"]);
    }

    [Fact]
    public void A_brain_drives_him_while_he_fights()
    {
        NpcRuntime.Named(NpcRuntime.Brains, "villager-mind-guard", () => new StillBrain());
        var mind = Mind(Lower(Tobin(behaviour: new BehaviourBlock
        {
            BrainName = "villager-mind-guard", Attacks = [new AttackBlock { Name = "jab", Sequence = Jab }],
            Perception = new NpcPerceptionPolicy { Occlusion = NpcOcclusionMode.Voxels },
        })));
        Assert.True((bool)mind["brain"]!);
        Assert.Equal(Jab.ToString(), (string?)mind["attacks"]!["jab"]);
        Assert.Null(mind["values"]!["combatCommitmentSetup.view.range"]);
    }

    [Fact]
    public void A_named_part_of_this_mod_or_of_another_and_a_like_are_the_same_mind()
    {
        var inline = Mind(Lower(Tobin(AIs.Companion with { Sight = 25, Aggro = 12 }))).ToJsonString();

        var mod = Mod();
        mod.Handles["guard"] = Compiler.Lower(mod, "guard", AIs.Companion with { Sight = 25, Aggro = 12 }).Handle;
        Assert.Equal(inline, Mind(Lower(Tobin("guard"), mod)).ToJsonString());

        var liked = Lower(BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","combat":{},"ai":{"like":"companion","sight":25,"aggro":12}}"""));
        Assert.Equal(inline, Mind(liked).ToJsonString());

        var lib = ModFor($"villager-mind-lib-{Guid.NewGuid():N}");
        try
        {
            lib.Handles["guard"] = Compiler.Lower(lib, "guard", AIs.Companion with { Sight = 25, Aggro = 12 }).Handle;
            Assert.Equal(inline, Mind(Lower(Tobin($"{lib.Id}:guard"))).ToJsonString());
            // a named behaviour of another mod: its attacks are that block's
            NpcRuntime.Named(NpcRuntime.AttackPicks, "villager-mind-slash", _ => "slash");
            lib.Handles["moves"] = Compiler.Lower(lib, "moves", new BehaviourBlock
            {
                Attacks = [new AttackBlock { Name = "slash", Sequence = Slash }], PickAttackName = "villager-mind-slash",
            }).Handle;
            Assert.Equal(Slash.ToString(), (string?)Mind(Lower(Tobin(behaviour: $"{lib.Id}:moves")))["attacks"]!["slash"]);
        }
        finally { lib.Reset(); }
    }

    [Fact]
    public void Nested_attack_and_filter_names_belong_to_the_referenced_part()
    {
        var lib = ModFor($"villager-mind-lib-{Guid.NewGuid():N}");
        var caller = Mod();
        var library = HostAccess.CreateContext(new ModInfo(lib.Id, "motions", "1", "."), 2098, ".");
        var outer = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = library;
            AiRuntime.RegisterFilter("see", (_, _) => true);
            NpcRuntime.Named(NpcRuntime.AttackPicks, "villager-library-pick", _ => "strike");
            lib.Handles["look"] = Compiler.Lower(lib, "look", new AIBlock { SenseFilterName = "see" }).Handle;
            lib.Handles["hit"] = Compiler.Lower(lib, "hit", new AttackBlock { Name = "strike", Sequence = Slash }).Handle;
            lib.Handles["moves"] = Compiler.Lower(lib, "moves", new BehaviourBlock
            {
                Attacks = ["hit"], PickAttackName = "villager-library-pick",
            }).Handle;
            ModContext.CurrentMod = outer;
            caller.Handles["hit"] = Compiler.Lower(caller, "hit", new AttackBlock { Name = "strike", Sequence = Jab }).Handle;
            var block = Tobin($"{lib.Id}:look", $"{lib.Id}:moves");
            var lowered = (NpcHandle)Compiler.Lower(caller, "tobin", block).Handle;
            Assert.Same(library, lowered.Mind!.FilterContext);
            Assert.Same(library, lowered.Mind.AttackContext);
            Assert.Equal(Slash, lowered.Mind.Attacks["strike"].Sequence);
            Assert.True(lib.Handles.TryRemove("hit", out _));
            Assert.Equal("behaviour.attacks[0]", Refused(block, caller).Field);
        }
        finally
        {
            ModContext.CurrentMod = outer;
            library.Retire();
            AiRuntime.Retire(lib.Id);
            lib.Reset();
        }
    }

    [Fact]
    public void Renaming_preserves_the_clone_and_owner_across_code_and_data()
    {
        var named = (NpcHandle)Compiler.Lower(Mod(), "tobin", Tobin(new AIBlock { Sight = 10 })).Handle;
        var changed = BlockJson.Parse<NpcBlock>("""{"name":"Renamed","body":"fisher","was":"tobin","combat":{},"ai":{"sight":18}}""");
        var renamed = (NpcHandle)Compiler.Lower(Mod(), "new-name", changed).Handle;
        Assert.Equal(named.Mind!.Clone, renamed.Mind!.Clone);
        Assert.Equal(named.Mind.Key, renamed.Mind.Key);
        Assert.Equal(named.Mind.Info.Owner, renamed.Mind.Info.Owner);
    }

    [Fact]
    public void Each_brain_premade_takes_the_ai_of_its_own_template()
    {
        Lower(Tobin(AIs.Vukah, combat: new NpcCombat { Brain = "vukah" }));
        Lower(Tobin(AIs.Heavy, combat: new NpcCombat { Brain = "heavy" }));
        Lower(Tobin(AIs.Scavenger, combat: new NpcCombat { Brain = "scavenger" }));
        Lower(Tobin(AIs.Companion with { Template = "player_companion_skeleton_melee_gemofnecromancy" }));
        Lower(Tobin(new AIBlock { Sight = 10 }, combat: new NpcCombat { Brain = "vukah" }));   // no template: his body's
    }

    [Fact]
    public void His_leash_is_how_far_he_goes_after_an_enemy_and_no_value_of_his_brain()
    {
        var heavy = new NpcCombat { Brain = "heavy" };
        double? Leash(NpcBlock n)
        {
            var mind = Mind(Lower(n));
            Assert.DoesNotContain(mind["values"]!.AsObject(), x => x.Key.Contains("homeZoneSetup", StringComparison.Ordinal) || x.Key.Contains("EnemySettings", StringComparison.Ordinal));
            return (double?)mind["leash"];
        }
        Assert.Equal(40, Leash(Tobin(AIs.Heavy with { Sight = 20 }, combat: heavy)));
        Assert.Equal(40, Leash(BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","combat":{"brain":"heavy"},"ai":{"like":"heavy","sight":20}}""")));
        Assert.Equal(12, Leash(BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","combat":{},"ai":{"leash":12}}""")));
        Assert.Null(Leash(Tobin(AIs.Heavy with { Leash = 0 }, combat: heavy)));   // 0: no limit of his own
        Assert.Null(Leash(Tobin(new AIBlock { Sight = 20 }, combat: heavy)));     // his body has none
        Assert.Equal("ai.leash", Refused(Tobin(new AIBlock { Leash = -1 })).Field);
        // tune names the field itself, and is taken
        var tuned = Mind(Lower(Tobin(new AIBlock { Tune = new Dictionary<string, string> { ["homeZoneSetup.radius"] = "3" } })));
        Assert.Equal("3", (string?)tuned["values"]!["homeZoneSetup.radius"]);
    }

    [Fact]
    public void An_npc_without_ai_or_behaviour_has_no_mind_and_lowers_as_before()
    {
        var (handle, low, _) = Compiler.Lower(Mod(), "tobin", Tobin());
        Assert.Null(((NpcHandle)handle).Mind);
        Assert.Null(low.Json["villagerMind"]);
        var (_, plain, _) = Compiler.Lower(Mod(), "tobin", new NpcBlock { Name = "Tobin", Body = Bodies.Fisher });
        Assert.Null(plain.Json["villagerMind"]);
        Assert.Null(plain.Json["npc"]!["combat"]);
    }

    // ---- what is refused, by field ----

    [Fact]
    public void An_ai_of_another_creature_than_his_brain_is_refused()
    {
        var e = Refused(Tobin(AIs.Vukah));
        Assert.Equal("ai.template", e.Field);
        Assert.Contains("companion", e.Problem, StringComparison.Ordinal);
        Assert.Equal("ai.template", Refused(Tobin(new AIBlock { Template = "Enemy_Wolf" }, combat: new NpcCombat { Brain = "vukah" })).Field);
        Assert.Equal("ai.template", Refused(BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","combat":{"brain":"companion"},"ai":{"like":"scavenger"}}""")).Field);
    }

    [Theory]
    [InlineData("fights", "ai.fights")]
    [InlineData("disableCombat", "ai.disable")]
    [InlineData("enableCombat", "ai.enable")]
    [InlineData("sight", "ai.sight")]
    [InlineData("bothOnAndOff", "ai.enable")]
    public void Ai_fields_a_villager_cannot_honor_are_refused_by_field(string which, string field)
    {
        var ai = which switch
        {
            "fights" => new AIBlock { Fights = false },
            "disableCombat" => new AIBlock { Disable = EnemyFeatures.Combat },
            "enableCombat" => new AIBlock { Enable = EnemyFeatures.Combat },
            "sight" => new AIBlock { Sight = double.NaN },
            "bothOnAndOff" => new AIBlock { Enable = EnemyFeatures.Prowl, Disable = EnemyFeatures.Prowl },
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };
        Assert.Equal(field, Refused(Tobin(ai)).Field);
    }

    [Fact]
    public void Behaviour_fields_a_villager_cannot_honor_are_refused_by_field()
    {
        NpcRuntime.Named(NpcRuntime.AttackPicks, "villager-mind-jab", _ => "jab");
        NpcRuntime.Named(NpcRuntime.Brains, "villager-mind-guard", () => new StillBrain());
        AttackBlock jab = new() { Name = "jab", Sequence = Jab };
        Assert.Equal("behaviour.template", Refused(Tobin(behaviour: Behaviours.VukahMelee)).Field);
        // a phase a rule names must be the behaviour's, as on a creature
        Assert.Equal("behaviour.rules[0].do[0]", Refused(BlockJson.Parse<NpcBlock>("""
            {"name":"Tobin","body":"fisher","combat":{},
             "behaviour":{"phases":["angry"],"rules":[{"when":[{"inCombat":true}],"do":[{"setPhase":"calm"}]}]}}
            """)).Field);
        // his attacks share one arsenal with his fight style's moves
        Assert.Equal("behaviour.attacks", Refused(Tobin(behaviour: new BehaviourBlock
        {
            Attacks = Enumerable.Range(0, 29).Select(i => (PartRef<AttackBlock>)(jab with { Name = $"jab{i}" })).ToArray(),
        })).Field);
        // an attack Kiln makes plays a state of his graph: the game's, never one of an animation of this mod's
        Assert.Equal("behaviour.attacks[0].plays", Refused(Tobin(behaviour: new BehaviourBlock
        {
            PickAttackName = "villager-mind-jab",
            Attacks = [new AttackBlock { Name = "jab", Plays = "Attack", OnHit = [new EffectBlock { Heal = 1 }] }],
        })).Field);
        // a picker with nothing to pick
        Assert.Equal("behaviour.pickAttack", Refused(Tobin(behaviour: new BehaviourBlock { PickAttackName = "villager-mind-jab" })).Field);
        Assert.Equal("behaviour.perception", Refused(Tobin(behaviour: new BehaviourBlock
        {
            PickAttackName = "villager-mind-jab", Attacks = [jab], Perception = new NpcPerceptionPolicy { Occlusion = NpcOcclusionMode.Voxels },
        })).Field);
        Assert.Equal("behaviour.brain", Refused(Tobin(behaviour: new BehaviourBlock { BrainName = "villager-mind-nobody" })).Field);
        Assert.Equal("behaviour.pickEvery", Refused(Tobin(behaviour: new BehaviourBlock { BrainName = "villager-mind-guard", PickEvery = 0 })).Field);
        Assert.Equal("behaviour.attacks[0].name", Refused(Tobin(behaviour: new BehaviourBlock
        {
            PickAttackName = "villager-mind-jab", Attacks = [jab with { Name = "two words" }],
        })).Field);
    }

    // docs/re/villager-combat.md, "His graph and the enemy brain's motions": the states read from the game's data.
    [Fact]
    public void The_enemy_brains_motions_his_graph_has_are_taken()
    {
        const EnemyFeatures has = EnemyFeatures.Sleep | EnemyFeatures.IdleTurn | EnemyFeatures.UseBlocking | EnemyFeatures.Interact;
        var mind = Mind(Lower(Tobin(new AIBlock { Enable = has }, new BehaviourBlock
        {
            Rules = [new RuleBlock { When = [Is.InCombat], Do = [Act.EnableFeature(EnemyFeatures.UseBlocking), Act.DisableFeature(EnemyFeatures.Sleep)] }],
        })));
        Assert.Equal(has.ToString(), (string?)mind["enable"]);
        Assert.Equal("None", (string?)mind["withoutMotion"]);
    }

    [Fact]
    public void A_motion_his_graph_lacks_is_taken_and_named_until_the_mod_gives_it_a_sequence()
    {
        Assert.Equal("UseTaunt", (string?)Mind(Lower(Tobin(new AIBlock { Enable = EnemyFeatures.UseTaunt })))["withoutMotion"]);
        Assert.Equal("CallForHelp", (string?)Mind(Lower(Tobin(new AIBlock { CallsForHelp = true })))["withoutMotion"]);
        Assert.Equal("UseTaunt", (string?)Mind(Lower(Tobin(behaviour: new BehaviourBlock
        {
            Rules = [new RuleBlock { When = [Is.InCombat], Do = [Act.EnableFeature(EnemyFeatures.UseTaunt)] }],
        })))["withoutMotion"]);
        // the companion's spawn show has a state of its own; the other brains' plays Idle
        var show = new AIBlock { Enable = EnemyFeatures.ShowSpawnSequence };
        Assert.Equal("ShowSpawnSequence", (string?)Mind(Lower(Tobin(show)))["withoutMotion"]);
        Assert.Equal("None", (string?)Mind(Lower(Tobin(show, combat: new NpcCombat { Brain = "vukah" })))["withoutMotion"]);
        foreach (var path in new[] { "tauntSetup.tauntSequence", "Enemy01BehaviorState.TauntSetup.tauntSequence" })
            Assert.Equal("None", (string?)Mind(Lower(Tobin(new AIBlock
            {
                Enable = EnemyFeatures.UseTaunt, Tune = new Dictionary<string, string> { [path] = Jab.ToString() },
            })))["withoutMotion"]);
    }

    [Fact]
    public void Running_away_plays_his_own_walk_unless_the_mod_names_a_motion()
    {
        const string motion = "fleeSetup.fleeAnimation";
        var walk = AnimState.Walk.Guid("village").ToString();
        var below = Mind(Lower(Tobin(new AIBlock { Flee = new FleeBlock { Below = 0.3, Cooldown = 9 } })));
        Assert.Equal(walk, (string?)below["values"]![motion]);
        Assert.Equal(["tobin.flee", "tobin.afterFlee"], below["rules"]!.AsArray().Select(r => (string?)r!["name"]));
        var rule = below["rules"]![0]!;
        Assert.Equal(("tobin.flee", 9d), ((string?)rule["name"], (double)rule["cooldown"]!));
        Assert.True((bool)below["ownArsenal"]!);
        var act = new BehaviourBlock { Rules = [new RuleBlock { When = [Is.InCombat], Do = [Act.Immune(), Act.Flee()] }] };
        Assert.Equal(walk, (string?)Mind(Lower(Tobin(behaviour: act)))["values"]![motion]);
        foreach (var path in new[] { motion, "Enemy01BehaviorState." + motion })
        {
            var values = Mind(Lower(Tobin(new AIBlock { Tune = new Dictionary<string, string> { [path] = Slash.ToString() } }, act)))["values"]!.AsObject();
            Assert.Equal(Slash.ToString(), (string?)Assert.Single(values).Value);
        }
        // nothing that flees: his brain's own value stays
        Assert.Null(Mind(Lower(Tobin(new AIBlock { Flee = new FleeBlock { Min = 4, Max = 9 } })))["values"]![motion]);
    }

    // The game's flee ends in WaitAfterFlee, and only a hit or a raised IsFinished ends that (docs/re/villager-combat.md 1.6).
    [Fact]
    public void After_running_away_he_stops_waiting_and_can_fight_again()
    {
        static List<JsonNode> Back(JsonNode mind) => mind["rules"]!.AsArray().Where(r => r!["do"]!.ToJsonString().Contains("IsFinished")).Select(r => r!).ToList();
        var below = new AIBlock { Flee = new FleeBlock { Below = 0.3 } };
        var act = new BehaviourBlock { Rules = [new RuleBlock { When = [Is.InCombat], Do = [Act.Flee()] }] };
        foreach (var mind in new[] { Mind(Lower(Tobin(below))), Mind(Lower(Tobin(behaviour: act))), Mind(Lower(Tobin(below, act))) })
        {
            var back = Assert.Single(Back(mind));
            Assert.Equal(("tobin.afterFlee", "OnEnterState", 0d, 0d), ((string?)back["name"], (string?)back["on"], (double)back["every"]!, (double)back["cooldown"]!));
            Assert.Contains("WaitAfterFlee", Assert.Single(back["when"]!.AsArray())!.ToJsonString());
        }
        // a mod that ends the wait itself decides when; so does one whose rule does something else while he waits (Kiln's would end the wait
        // first): any rule of his own that names WaitAfterFlee, not negated, as for a creature block
        RuleBlock Waits(RuleAction then) => new() { When = [Is.InState(EnemyState.WaitAfterFlee), Is.HealthBelow(0.9)], Do = [then] };
        var own = Waits(Act.Game("TriggerStateConditionAction", ("condition", "IsFinished")));
        Assert.Equal("tobin.rule0", (string?)Assert.Single(Back(Mind(Lower(Tobin(below, new BehaviourBlock { Rules = [own] })))))["name"]);
        Assert.Empty(Back(Mind(Lower(Tobin(below, new BehaviourBlock { Rules = [Waits(Act.Immune())] })))));
        var elsewhere = new RuleBlock
        {
            When = [Is.Game("StateConstrain", ("states", new[] { "WaitAfterFlee" }), ("negated", true))], Do = [Act.Game("TriggerStateConditionAction", ("condition", "IsFinished"))],
        };
        Assert.Equal(2, Back(Mind(Lower(Tobin(below, new BehaviourBlock { Rules = [elsewhere] })))).Count);
        // nothing that flees: no rule
        Assert.Empty(Back(Mind(Lower(Tobin(behaviour: new BehaviourBlock { Rules = [new RuleBlock { When = [Is.InCombat], Do = [Act.Immune()] }] })))));
    }

    // As for a creature block: a rule of his own called <block>.afterFlee keeps that name (and its id), and Kiln's takes a number; one of his own on
    // the wait keeps it to the mod, and Kiln adds none
    [Fact]
    public void A_rule_named_as_Kilns_way_back_keeps_its_name_and_Kilns_takes_a_number()
    {
        List<string?> Names(RuleCondition condition, RuleAction then) => Mind(Lower(Tobin(new AIBlock { Flee = new FleeBlock { Below = 0.3 } }, new BehaviourBlock
        {
            Rules = [new RuleBlock { Name = "tobin.afterFlee", When = [condition], Do = [then] }],
        })))["rules"]!.AsArray().Select(r => (string?)r!["name"]).ToList();
        Assert.Equal(["tobin.afterFlee", "tobin.flee", "tobin.afterFlee#2"], Names(Is.HealthBelow(0.5), Act.Immune()));
        Assert.Equal(["tobin.afterFlee", "tobin.flee"], Names(Is.InState(EnemyState.WaitAfterFlee), Act.Immune()));   // his own on the wait
        Assert.Equal(["tobin.afterFlee", "tobin.flee"], Names(Is.InState(EnemyState.WaitAfterFlee), Act.Game("TriggerStateConditionAction", ("condition", "IsFinished"))));   // his own ends the wait
    }

    [Fact]
    public void His_flee_rules_share_the_arsenals_32_rules()
    {
        BehaviourBlock Rules(int n) => new() { Rules = Enumerable.Range(0, n).Select(_ => (PartRef<RuleBlock>)new RuleBlock { When = [Is.InCombat], Do = [Act.Immune()] }).ToArray() };
        var flee = new AIBlock { Flee = new FleeBlock { Below = 0.3 } };
        Assert.Equal(32, Mind(Lower(Tobin(behaviour: Rules(32))))["rules"]!.AsArray().Count);
        Assert.Equal(32, Mind(Lower(Tobin(flee, Rules(30))))["rules"]!.AsArray().Count);
        Assert.Equal("ai.flee.below", Refused(Tobin(flee, Rules(31))).Field);
        // the way back is a rule too when only a rule of the mod's makes him run
        BehaviourBlock Runs(int n) => new() { Rules = [.. Rules(n - 1).Rules!, new RuleBlock { When = [Is.InCombat], Do = [Act.Flee()] }] };
        Assert.Equal(32, Mind(Lower(Tobin(behaviour: Runs(31))))["rules"]!.AsArray().Count);
        Assert.Equal("behaviour.rules", Refused(Tobin(behaviour: Runs(32))).Field);
    }

    [Fact]
    public void A_rule_may_rest_his_fight_and_take_it_up_again()
    {
        var mind = Mind(Lower(Tobin(behaviour: new BehaviourBlock
        {
            Rules =
            [
                new RuleBlock { When = [Is.HealthBelow(0.5)], Do = [Act.DisableFeature(EnemyFeatures.Combat)] },
                // off keeps him out of the next fight, so he is not in one when it comes back on
                new RuleBlock { When = [Is.InState(EnemyState.Idle)], Do = [Act.EnableFeature(EnemyFeatures.Combat)] },
            ],
        })));
        Assert.Equal(2, mind["rules"]!.AsArray().Count);
    }

    [Fact]
    public void Rules_of_one_name_each_keep_an_id_of_their_own()
    {
        RuleBlock Rule(string? name) => new() { Name = name, When = [Is.InCombat], Do = [Act.Immune()] };
        var mind = Mind(Lower(Tobin(new AIBlock { Flee = new FleeBlock { Below = 0.3 } }, new BehaviourBlock
        {
            Rules = [Rule("rage"), Rule("rage"), Rule("tobin.rule3"), Rule(null), Rule("tobin.flee"), Rule("rage")],
        })));
        var names = mind["rules"]!.AsArray().Select(r => (string)r!["name"]!).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Equal(["rage", "rage#2", "tobin.rule3", "tobin.rule3#2", "tobin.flee#2", "rage#3", "tobin.flee", "tobin.afterFlee"], names);
    }

    [Fact]
    public void An_attack_kiln_makes_plays_a_game_state_and_lands_its_effects()
    {
        var low = Lower(Tobin(behaviour: new BehaviourBlock
        {
            Attacks = [new AttackBlock { Name = "jab", Plays = Slash.ToString(), HitAt = 0.4, Length = 1.1, Range = 3, OnHit = [new EffectBlock { Heal = 1 }] }],
        }));
        var sequence = BlockIds.Derive("village", "sequence", "tobin.jab").ToString();
        Assert.Equal(sequence, (string?)Mind(low)["attacks"]!["jab"]);
        var clone = Assert.Single(low.Json["sequences"]!.AsArray())!;
        Assert.Equal(1.1, (double)clone["fields"]!["length"]!, 12);
        Assert.Equal(Slash.ToString(), (string?)clone["fields"]!["events[SetAnimationEvent#0].animationName"]);
    }

    [Fact]
    public void His_own_attacks_rules_and_phases_go_on_his_orders_arsenal()
    {
        var data = Lower(BlockJson.Parse<NpcBlock>($$$"""
            {"name":"Tobin","body":"fisher","combat":{},
             "behaviour":{"phases":["angry"],
               "attacks":[{"name":"jab","sequence":"{{{Jab}}}","range":3,"cooldown":4},{"name":"slash","sequence":"{{{Slash}}}","range":2}],
               "rules":[{"name":"rage","when":[{"inCombat":true}],"do":[{"setPhase":"angry"},{"attack":"slash"}]}]}}
            """));
        var mind = Mind(data);
        Assert.True((bool)mind["ownArsenal"]!);
        Assert.Equal(["angry"], mind["phases"]!.AsArray().Select(x => (string)x!));
        var rule = Assert.Single(mind["rules"]!.AsArray())!;
        Assert.Equal("rage", (string?)rule["name"]);
        Assert.Equal(2, rule["do"]!.AsArray().Count);
        // the C# form lowers the same; attacks nothing picks are his brain's to choose, in any style, beside his style's moves
        var m = ((NpcHandle)Compiler.Lower(Mod(), "tobin", Tobin(behaviour: new BehaviourBlock
        {
            Attacks = [new AttackBlock { Name = "jab", Sequence = Jab, Range = 3, Cooldown = 4, Style = [AttackStyle.Retaliate] }],
        })).Handle).Mind!;
        var own = m.Own!;
        Assert.Equal(m.Info.Owner, own.Owner);
        Assert.Equal("tobin", own.Key);
        var a = Assert.Single(own.Attacks);
        Assert.Equal((RuleIds.Derive("village", "attack", "jab"), (Guid?)Jab, 3.0), (a.Id!.Value, a.Sequence, a.MaxRange!.Value));
        Assert.Equal(["Retaliate"], a.Style!);
        Assert.Equal(2, a.Selection!.Count);   // within its range, after its cooldown (the game's CooldownConstrain)
        Assert.Empty(own.Rules);
        // nothing of his own: no arsenal of his own
        Assert.Null(((NpcHandle)Compiler.Lower(Mod(), "tobin", Tobin(AIs.Companion)).Handle).Mind!.Own);
        // the npc file the boot build reads is the same
        Assert.Equal(Lower(Tobin()).Json["npc"]!.ToJsonString(), data.Json["npc"]!.ToJsonString());
    }

    [Fact]
    public void A_malformed_or_unknown_part_is_refused_by_field()
    {
        Assert.Equal("ai", Refused(Tobin("villager-mind-missing")).Field);
        Assert.Equal("ai.like", Refused(BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","combat":{},"ai":{"like":"nobody"}}""")).Field);
        var mod = Mod();
        mod.Handles["moves"] = Compiler.Lower(mod, "moves", new BehaviourBlock()).Handle;
        Assert.Equal("ai", Refused(Tobin("moves"), mod).Field);   // a behaviour where an AI goes
    }

    private static ModBlocks ModFor(string id) =>
        (ModBlocks)typeof(NpcHandle).Assembly.GetType("Kiln.Blocks")!.GetMethod("ModFor", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [id, (Func<ulong>)(() => 0)])!;

    private sealed class StillBrain : NpcBrain
    {
        public override void Tick(NpcControl npc) { }
    }
}

/// <summary>A villager's fighting mind at run time (VillagerMinds) against a fake game: when his layers go on and off, his brain, faction and
/// target picker while he fights, a new incarnation, the mod's unload, a stopped world, and the attack picker.</summary>
public sealed partial class VillagerMindRuntimeTests : IDisposable
{
    private readonly NpcFixtureScope _npc = new();
    private readonly IVillagerMindGame _real = VillagerMinds.Game;
    private readonly FakeGame _game = new();
    private static readonly Guid Jab = Guid.Parse("6c1f4a2e-9b7d-4e21-8a55-0f3c2d1b9e77");
    private static readonly Guid Kick = Guid.Parse("1d2c3b4a-5f6e-4d7c-8b9a-0e1f2a3b4c5d");
    private static readonly EntityId Him = new(40), Again = new(41), Foe = new(77), Other = new(90);

    public VillagerMindRuntimeTests()
    {
        NpcServerSide.OnTickThread = () => false;
        NpcServerSide.IsClient = () => true;
        NpcServerSide.ServerRunning = () => false;
        VillagerMinds.ResetForTests();
        VillagerMinds.Game = _game;
    }

    public void Dispose()
    {
        VillagerMinds.ResetForTests();
        VillagerMinds.Game = _real;
        _npc.Dispose();
    }

    private static VillagerMind Mind(string key, PartRef<AIBlock>? ai = null, PartRef<BehaviourBlock>? behaviour = null)
    {
        var mod = new ModBlocks("village", 1) { ManifestClients = "mod" };
        var npc = new NpcBlock { Name = "Tobin", Body = Bodies.Fisher, Combat = new NpcCombat(), AI = ai, Behaviour = behaviour };
        return ((NpcHandle)Compiler.Lower(mod, key, npc).Handle).Mind!;
    }

    // The running game decides; only where it can't be read does the data Kiln was made with.
    [Fact]
    public void What_his_graph_cannot_show_is_named_once_he_is_there()
    {
        var ai = new AIBlock { Enable = EnemyFeatures.UseTaunt, CallsForHelp = true, Flee = new FleeBlock { Below = 0.2 } };
        var behaviour = new BehaviourBlock { Attacks = [new AttackBlock { Name = "jab", Sequence = Jab, Range = 3 }, new AttackBlock { Name = "hook", Sequence = Guid.NewGuid(), Range = 3 }] };
        List<string> Said(string key, params (string Name, bool Shows)[] game)
        {
            _game.Seen.Clear();
            _game.Logs.Clear();
            foreach (var (name, shows) in game) _game.Seen[name] = shows;
            var m = Here(Mind(key, ai, behaviour), Him);
            Assert.Empty(_game.Logs);
            Steps((int)VillagerMinds.FindEvery * 3);
            _game.Life++;  // a new body of the same definition: said once
            Steps((int)VillagerMinds.FindEvery * 3);
            VillagerMinds.Register(m.Mod, m.Key, null);
            Steps();
            return _game.Logs;
        }

        var unread = Said("unread");
        Assert.Equal(2, unread.Count);
        Assert.Contains(unread, x => x.Contains("UseTaunt: his tauntSetup.tauntSequence plays a state his graph does not have", StringComparison.Ordinal) && x.Contains("ai.tune[\"tauntSetup.tauntSequence\"] to a game sequence", StringComparison.Ordinal));
        Assert.Contains(unread, x => x.Contains("CallForHelp: his callForHelpSequence", StringComparison.Ordinal));

        Assert.Empty(Said("all", ("UseTaunt", true), ("CallForHelp", true), ("running away", true), ("jab", true), ("hook", true)));

        var some = Said("some", ("UseTaunt", true), ("CallForHelp", false), ("running away", false), ("jab", true), ("hook", false));
        Assert.Equal(3, some.Count);
        Assert.Contains(some, x => x.Contains("CallForHelp", StringComparison.Ordinal));
        Assert.Contains(some, x => x.Contains("running away: his fleeSetup.fleeAnimation", StringComparison.Ordinal) && x.Contains("to a game state his graph can play", StringComparison.Ordinal));
        Assert.Contains(some, x => x.Contains("attack \"hook\" plays a state his graph does not have, so he stands still while it hits", StringComparison.Ordinal));
    }

    private VillagerMind Here(VillagerMind m, EntityId e)
    {
        _game.Villagers[m.Clone] = e;
        _game.Bodies.Add(e);
        VillagerMinds.Register(m.Mod, m.Key, m);
        return m;
    }

    private void Fight(EntityId e, VillagerCombatMode mode, VillagerFightOrder? order = null, EntityId target = default) =>
        _game.Fights[e] = new VillagerCombatSnapshot(new Villager(e, 1), mode, order ?? new VillagerFightOrder.Hold(default), target, 10, 10, 1, VillagerFightStyle.SwordAndShield, null);

    private void Steps(int n = 1)
    {
        for (var i = 0; i < n; i++) VillagerMinds.OnTick(_step++);
    }

    // An ask as VillagerAttackChoices makes it: under his fight order's generation now (the fake's snapshot object)
    private VillagerAttackAsk Ask(EntityId e) => new(_game.Fights[e]) { Generation = _game.Fights[e] };

    // The chooser's answer; a sequence it names starts (or not), as VillagerAttackChoices reports it
    private VillagerAttackChoice? Pick(EntityId e, bool starts = true) => Pick(Ask(e), starts);

    private VillagerAttackChoice? Pick(VillagerAttackAsk ask, bool starts = true)
    {
        var c = _game.Chooser!(ask);
        if (c != null) _game.Result!(new VillagerAttackResult(ask.Fight.Villager.Entity, ask.Generation, c, starts));
        return c;
    }

    private ulong _step = 24;

    [Fact]
    public void His_values_go_on_at_once_and_those_his_order_holds_now_wait_until_it_drops_them()
    {
        var m = Here(Mind("tobin", AIs.Companion with
        {
            Sight = 25, Aggro = 6, Tune = new Dictionary<string, string> { ["Enemy01BehaviorState.guardSetup.targetDistance"] = "3" },
        }), Him);
        // a mod ordered him before his mind found him, and he fights a Hold: its post's aggro is the order's now; the guard
        // distance is an escort's, which this order never wrote, so his goes on at once with the rest
        Fight(Him, VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(new WorldPosition(0, 0, 0)));
        Steps(30);
        Assert.Equal(new[]
        {
            "track 40", $"apply 40 combatCommitmentSetup.view.range=25 +Run -{m.Disable}", "apply 40 Enemy01BehaviorState.guardSetup.targetDistance=3",
        }, _game.Calls);
        // a quiet Watch (a civilian whose post parts went with the calm) no longer holds the aggro: his goes on then, not at the order's end
        _game.Calls.Clear();
        Fight(Him, VillagerCombatMode.Civilian, new VillagerFightOrder.Watch(new WorldPosition(0, 0, 0)));
        Steps(6);
        Assert.Equal(new[] { "apply 40 combatCommitmentSetup.gain.inRange.range=6" }, _game.Calls);
        // once each: a later order's layers go on top of his, and its stand-down drops only its own
        Fight(Him, VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(new WorldPosition(0, 0, 0)));
        Steps(30);
        _game.Fights.Remove(Him);
        Steps(60);
        Assert.Single(_game.Calls, c => c.StartsWith("apply", StringComparison.Ordinal));
    }

    [Fact]
    public void One_who_runs_away_when_his_mod_unloads_keeps_his_rules_until_he_has_stopped()
    {
        VillagerMind Coward() => Mind("tobin", new AIBlock { Flee = new FleeBlock { Below = 0.3 } });
        var m = Here(Coward(), Him);
        Fight(Him, VillagerCombatMode.Fighting);  // another mod's order: it stands when his own unloads
        Steps(6);
        Assert.Contains(_game.Calls, c => c.StartsWith("own+ 40", StringComparison.Ordinal));
        _game.Flights.Add(Him);
        _game.Calls.Clear();
        _game.Dead.Add(m.Mod);
        Steps(50);
        Assert.Contains("clear 40", _game.Calls);
        Assert.DoesNotContain("own- 40", _game.Calls);
        _game.Flights.Clear();                    // the rule took him back to Idle
        _game.Calls.Clear();
        Steps(50);
        Assert.Equal(["own- 40"], _game.Calls);

        // the order ends, or he is gone, or the world: at once
        foreach (var (end, call) in new (Action, string)[]
                 {
                     (() => _game.Fights.Remove(Him), "own- 40"), (() => _game.Life++, "own- 40 gone"), (() => _game.Session++, "own- 40 gone"),
                 })
        {
            VillagerMinds.ResetForTests();
            _game.Dead.Clear();
            _game.Flights.Clear();
            m = Here(Coward(), Him);
            Fight(Him, VillagerCombatMode.Fighting);
            Steps(6);
            _game.Flights.Add(Him);
            _game.Dead.Add(m.Mod);
            Steps(3);
            _game.Calls.Clear();
            end();
            Steps(1);
            Assert.Equal([call], _game.Calls);
        }
    }

    [Fact]
    public void His_leash_goes_on_once_and_off_with_his_mind()
    {
        var m = Here(Mind("tobin", new AIBlock { Leash = 25 }), Him);
        Steps(60);
        Assert.Equal(["track 40", "leash 40 25"], _game.Calls);
        _game.Calls.Clear();
        _game.Gone.Add(Him);           // his id may be another's: only this mind's own leash goes
        _game.Villagers.Clear();
        Steps(1);
        Assert.Contains("leash 40 ", _game.Calls);
        _game.Gone.Clear();
        _game.Villagers[m.Clone] = Him;
        Steps(2);
        _game.Calls.Clear();
        VillagerMinds.Register(m.Mod, m.Key, null);
        Steps(1);
        Assert.Contains("leash 40 ", _game.Calls);
    }

    [Fact]
    public void An_order_holds_what_its_options_wrote_and_while_he_fights_its_own_parts()
    {
        const string arsenal = "EnemyArsenalReference.arsenal", health = "EnemyScaling.enemyLevelScaling.healthScaleFactor",
            leash = "EnemySettings.maxTargetDistanceToHomeZone";
        var hold = new VillagerFightOrder.Hold(default);
        var plain = new VillagerFightOptions();
        Assert.Equal([arsenal], GameVillagerCombat.Holds(hold, plain, fighting: false));
        Assert.Equal([arsenal, "homeZoneSetup.radius", "combatCommitmentSetup.gain.inRange.range", leash], GameVillagerCombat.Holds(hold, plain, fighting: true));
        // no leash written: an unlimited Hold, a Watch
        foreach (var order in new VillagerFightOrder[] { new VillagerFightOrder.Hold(default, Leash: double.PositiveInfinity), new VillagerFightOrder.Watch(default) })
            Assert.Equal([arsenal, "homeZoneSetup.radius", "combatCommitmentSetup.gain.inRange.range"], GameVillagerCombat.Holds(order, plain, fighting: true));
        Assert.Equal([arsenal, "guardSetup.targetDistance", "guardSetup.startDistance"],
            GameVillagerCombat.Holds(new VillagerFightOrder.Escort(new EntityId(5)), plain, fighting: true));
        Assert.Equal([arsenal], GameVillagerCombat.Holds(new VillagerFightOrder.Attack(Foe), plain, fighting: true));
        var tuned = new VillagerFightOptions { HealthFactor = 2, Range = VillagerFightRange.Ranger() };
        Assert.Equal([arsenal, health, .. VillagerRanged.Paths], GameVillagerCombat.Holds(hold, tuned, fighting: false));
        // each is one of the fields a mind waits for
        foreach (var path in GameVillagerCombat.Holds(new VillagerFightOrder.Escort(new EntityId(5)), tuned, true)
                     .Concat(GameVillagerCombat.Holds(hold, tuned, true)))
            Assert.True(VillagerMind.IsOrderPath(path), path);
    }

    [Fact]
    public void The_fields_an_order_writes_are_the_ones_villager_combat_writes()
    {
        var combat = typeof(VillagerCombat).Assembly.GetType("Kiln.GameVillagerCombat", throwOnError: true)!;
        var written = combat.GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name is "GuardTarget" or "GuardStart" or "HomeRadius" or "Aggro" or "HealthScale" or "LeashPath")
            .Select(f => (string)f.GetRawConstantValue()!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(6, written.Length);
        Assert.Equal(written.Concat(VillagerRanged.Paths).Append("EnemyArsenalReference.arsenal").Order(StringComparer.Ordinal),
            VillagerMind.OrderPaths.Order(StringComparer.Ordinal));
        Assert.True(VillagerMind.IsOrderPath("Enemy01BehaviorState.homeZoneSetup.radius"));
        Assert.False(VillagerMind.IsOrderPath("combatCommitmentSetup.view.range"));
    }

    [Fact]
    public void While_he_fights_his_faction_brain_and_target_picker_run_and_stop_with_the_fight()
    {
        NpcRuntime.Named(NpcRuntime.Brains, "villager-mind-runtime", () => new Idle());
        var picks = 0;
        var m = Here(Mind("tobin", AIs.Companion with { Faction = Faction.Wildlife, PickTarget = _ => { picks++; return Foe; }, PickEvery = 0.5 },
            new BehaviourBlock { BrainName = "villager-mind-runtime" }), Him);
        Steps(6);
        Assert.Contains(_game.Calls, c => c.StartsWith("apply 40", StringComparison.Ordinal));
        _game.Calls.Clear();
        Fight(Him, VillagerCombatMode.Fighting);
        Steps(1);
        Assert.Equal(new[] { "faction 40 Wildlife", "brain+ 40", "target 40 77 1.5" }, _game.Calls);
        _game.Calls.Clear();
        Steps(3);
        Assert.Empty(_game.Calls);   // PickEvery 0.5 s: not yet
        _game.NowMs += 500;
        Steps(1);
        Assert.Equal(new[] { "target 40 77 1.5" }, _game.Calls);
        Assert.Equal(2, picks);
        _game.Calls.Clear();
        Fight(Him, VillagerCombatMode.Downed);
        Steps(1);
        Assert.Equal(new[] { "brain- 40", "faction 40 -", "release 40" }, _game.Calls);
        _game.Calls.Clear();
        Fight(Him, VillagerCombatMode.Fighting);   // recovered: he fights on
        Steps(1);
        Assert.Equal(new[] { "faction 40 Wildlife", "brain+ 40", "target 40 77 1.5" }, _game.Calls);
        _game.Calls.Clear();
        _game.Fights.Remove(Him);                  // stood down
        Steps(6);
        Assert.Equal(new[] { "brain- 40", "faction 40 -", "release 40" }, _game.Calls);
        _ = m;
    }

    [Fact]
    public void A_new_incarnation_gets_his_mind_again_and_the_old_one_lets_go()
    {
        var m = Here(Mind("tobin", AIs.Companion with { Sight = 25 }), Him);
        Steps(6);
        _game.Villagers[m.Clone] = Again;   // unsummoned and summoned again
        _game.Bodies.Add(Again);
        _game.Calls.Clear();
        Steps(24);
        Assert.Equal("clear 40", _game.Calls[0]);
        Assert.Contains("track 41", _game.Calls);
        Assert.Contains(_game.Calls, c => c.StartsWith("apply 41", StringComparison.Ordinal));
        // gone with nothing in his place: nothing to clear on a body that is not there
        _game.Gone.Add(Again);
        _game.Villagers.Remove(m.Clone);
        _game.Calls.Clear();
        Steps(30);
        Assert.Empty(_game.Calls);
    }

    [Fact]
    public void The_mod_unloads_or_defines_him_again_and_his_mind_lets_go()
    {
        NpcRuntime.Named(NpcRuntime.Brains, "villager-mind-runtime", () => new Idle());
        var m = Here(Mind("tobin", AIs.Companion with { Sight = 25 }, new BehaviourBlock { BrainName = "villager-mind-runtime" }), Him);
        Fight(Him, VillagerCombatMode.Fighting);
        Steps(1);
        Assert.Contains("brain+ 40", _game.Calls);
        // defined again (a reload of its block): the old mind lets go, the new one puts its values on at once
        var again = Mind("tobin", AIs.Companion with { Sight = 30 });
        VillagerMinds.Register(again.Mod, again.Key, again);
        _game.Calls.Clear();
        Steps(1);
        Assert.Equal(new[] { "brain- 40", "clear 40", "track 40", $"apply 40 combatCommitmentSetup.view.range=30 +Run -{again.Disable}" }, _game.Calls);
        _game.Fights.Remove(Him);
        _game.Calls.Clear();
        Steps(6);
        Assert.Empty(_game.Calls);   // no brain, faction or picker of the new mind to end, and nothing of it waited for the order
        // defined again without one
        VillagerMinds.Register(again.Mod, again.Key, null);
        _game.Calls.Clear();
        Steps(1);
        Assert.Equal(new[] { "clear 40" }, _game.Calls);
        Assert.Equal(0, VillagerMinds.Count);
        // the mod unloads: its minds go at the next server tick
        Here(Mind("tobin", AIs.Companion with { Sight = 25 }), Him);
        Steps(6);
        _game.Dead.Add(m.Mod);
        _game.Calls.Clear();
        Steps(1);
        Assert.Equal(new[] { "clear 40" }, _game.Calls);
        Assert.Equal(0, VillagerMinds.Count);
    }

    [Fact]
    public void Only_the_server_world_runs_minds_and_a_stopped_world_leaves_nothing_to_undo()
    {
        var m = Here(Mind("tobin", AIs.Companion with { Sight = 25 }), Him);
        _game.ServerNow = false;   // a client joined to another server, or its menu
        Steps(30);
        Assert.Empty(_game.Calls);
        _game.ServerNow = true;
        Steps(6);
        Assert.Contains(_game.Calls, c => c.StartsWith("apply 40", StringComparison.Ordinal));
        _game.ServerNow = false;
        _game.WorldGone = true;    // the hosted world stopped
        Steps(1);
        VillagerMinds.Register(m.Mod, m.Key, null);
        _game.Calls.Clear();
        Steps(1);
        Assert.Empty(_game.Calls);
        // the next hosted world: a new mind finds him again
        _game.ServerNow = true;
        _game.WorldGone = false;
        Here(Mind("tobin", AIs.Companion with { Sight = 25 }), Him);
        Steps(6);
        Assert.Contains(_game.Calls, c => c.StartsWith("apply 40", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_a_combat_body_in_this_start_his_mind_waits_and_says_so()
    {
        var m = Mind("tobin", AIs.Companion with { Sight = 25 });
        _game.Villagers[m.Clone] = Him;
        VillagerMinds.Register(m.Mod, m.Key, m);
        Steps(30);
        Assert.DoesNotContain(_game.Calls, c => c.StartsWith("apply", StringComparison.Ordinal));
        Assert.Single(_game.Logs, l => l.Contains("no combat body", StringComparison.Ordinal));
    }

    [Fact]
    public void The_attack_picker_names_a_sequence_when_it_may_be_chosen()
    {
        var calls = 0;
        string? next = "jab";
        var m = Here(Mind("tobin", behaviour: new BehaviourBlock
        {
            PickAttack = _ => { calls++; return next; }, PickEvery = 1,
            Attacks =
            [
                new AttackBlock { Name = "jab", Sequence = Jab, Range = 3, MinRange = 1 },
                new AttackBlock { Name = "kick", Sequence = Kick, Range = 2, Cooldown = 4, Chance = 0.5 },
            ],
        }), Him);
        Assert.NotNull(_game.Chooser);
        Steps(6);
        Fight(Him, VillagerCombatMode.Fighting, target: Foe);
        _game.Dist = 2;
        Assert.Null(Pick(Him));                                // his mind has not taken this fight up yet: his brain's own
        Assert.Equal(0, calls);
        Steps();
        Assert.Equal(Jab, Pick(Him)!.SequenceId);
        Assert.Equal(1, calls);
        next = "kick";
        _game.NowMs += 400;
        Assert.Equal(Jab, Pick(Him)!.SequenceId);             // PickEvery 1 s: the same answer; this jab started
        Assert.Equal(1, calls);
        _game.NowMs += 700;
        Assert.Null(Pick(Him));                                // kick's cooldown: 0.7 s since his last attack started
        _game.NowMs += 4000;
        _game.RollValue = 0.6;
        Assert.Null(Pick(Him));                                // its chance
        _game.NowMs += 5000;
        _game.RollValue = 0.2;
        Assert.Equal(Kick, Pick(Him, starts: false)!.SequenceId);  // chosen, and it did not start (its cost refused)
        _game.NowMs += 100;
        Assert.Equal(Kick, Pick(Him)!.SequenceId);            // no attack started, so no cooldown: chosen again, and this one starts
        _game.NowMs += 100;
        Assert.Null(Pick(Him));                                // now its cooldown runs
        _game.Dist = 2.5;                                      // beyond kick's 2 m
        _game.NowMs += 5000;
        Assert.Null(Pick(Him));
        next = "jab";
        _game.Dist = 0.5;                                      // inside jab's 1 m
        _game.NowMs += 5000;
        Assert.Null(Pick(Him));
        next = "nothing";
        _game.NowMs += 5000;
        Assert.Null(Pick(Him));
        Assert.Single(_game.Logs, l => l.Contains("\"nothing\"", StringComparison.Ordinal));
        next = null;
        _game.NowMs += 5000;
        Assert.Null(Pick(Him));
        // an ask Kiln did not make (no order generation): never answered
        next = "jab";
        _game.Dist = 2;
        _game.NowMs += 5000;
        Assert.Null(_game.Chooser!(new VillagerAttackAsk(_game.Fights[Him])));
        // another fighting villager: his brain's own
        Fight(Other, VillagerCombatMode.Fighting, target: Foe);
        Assert.Null(Pick(Other));
        // the last mind with a picker goes: so does its chooser
        VillagerMinds.Register(m.Mod, m.Key, null);
        Assert.Null(_game.Chooser);
    }

    [Fact]
    public void A_picker_that_throws_lets_the_game_choose_and_is_said_once()
    {
        Here(Mind("tobin", AIs.Companion with { PickTarget = _ => throw new InvalidOperationException("boom") }), Him);
        Steps(6);
        Fight(Him, VillagerCombatMode.Fighting);
        _game.Calls.Clear();
        for (var i = 0; i < 4; i++)
        {
            _game.NowMs += 300;
            Steps(1);
        }
        Assert.DoesNotContain(_game.Calls, c => c.StartsWith("target", StringComparison.Ordinal));
        Assert.Single(_game.Logs, l => l.Contains("boom", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("stand")]
    [InlineData("reissue")]
    [InlineData("replace")]
    [InlineData("unload")]
    [InlineData("despawn")]
    [InlineData("session")]
    public void Stale_target_answers_never_reach_the_villager(string action)
    {
        var order = new VillagerFightOrder.Hold(default);
        Here(Mind("tobin", new AIBlock { PickTarget = _ =>
        {
            switch (action)
            {
                case "stand": _game.Fights.Remove(Him); break;
                case "reissue": Fight(Him, VillagerCombatMode.Fighting, order); break;
                case "replace": VillagerMinds.Register("village", "tobin", null); break;
                case "unload": _game.Dead.Add("village"); break;
                case "despawn": _game.Gone.Add(Him); break;
                case "session": _game.Session++; break;
            }
            return Foe;
        } }), Him);
        Fight(Him, VillagerCombatMode.Fighting, order);
        Steps();
        Assert.DoesNotContain(_game.Calls, c => c.StartsWith("target", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("stand")]
    [InlineData("reissue")]
    [InlineData("replace")]
    [InlineData("unload")]
    [InlineData("target")]
    [InlineData("client")]
    [InlineData("range")]
    [InlineData("lost")]
    public void Stale_or_unverified_attack_answers_fall_back(string action)
    {
        var order = new VillagerFightOrder.Hold(default);
        var calls = 0;
        Here(Mind("tobin", behaviour: new BehaviourBlock
        {
            Attacks = [new AttackBlock { Name = "jab", Sequence = Jab }],
            PickAttack = _ =>
            {
                calls++;
                switch (action)
                {
                    case "stand": _game.Fights.Remove(Him); break;
                    case "reissue": Fight(Him, VillagerCombatMode.Fighting, order, Foe); break;
                    case "replace": VillagerMinds.Register("village", "tobin", null); break;
                    case "unload": _game.Dead.Add("village"); break;
                    case "target": _game.Fights[Him] = _game.Fights[Him] with { Target = Other }; break;
                }
                return "jab";
            },
        }), Him);
        Fight(Him, VillagerCombatMode.Fighting, order, action == "lost" ? default : Foe);
        Steps();
        _game.ServerNow = action != "client";
        _game.Dist = action == "range" ? null : 1;
        Assert.Null(_game.Chooser!(Ask(Him)));
        if (action == "client") Assert.Equal(0, calls);
    }

    [Fact]
    public void A_new_order_does_not_reuse_the_last_picker_answer()
    {
        var calls = 0;
        Here(Mind("tobin", behaviour: new BehaviourBlock
        {
            Attacks = [new AttackBlock { Name = "jab", Sequence = Jab }],
            PickAttack = _ => ++calls == 1 ? "jab" : null,
        }), Him);
        var order = new VillagerFightOrder.Hold(default);
        Fight(Him, VillagerCombatMode.Fighting, order, Foe);
        Steps();
        _game.Dist = 1;
        var first = Ask(Him);
        Assert.NotNull(Pick(first));
        Fight(Him, VillagerCombatMode.Fighting, order, Foe);   // the same order object, sent again
        Assert.Null(Pick(first));                              // an ask made under the last one
        Assert.Null(Pick(Him));                                // his mind has not taken the new one up yet
        Assert.Equal(1, calls);
        Steps();
        Assert.Null(Pick(Him));                                // asked again under the new one: no cached answer
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Each_picker_mod_has_its_own_chooser_registered_as_that_mod()
    {
        var library = HostAccess.CreateContext(new ModInfo("library-picks", "library-picks", "1", "."), 2101, ".");
        var outer = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = library;
            NpcRuntime.Named(NpcRuntime.AttackPicks, "village-own-chooser", _ => "jab");
            ModContext.CurrentMod = outer;
            Here(Mind("tobin", behaviour: new BehaviourBlock
            {
                PickAttackName = "village-own-chooser", Attacks = [new AttackBlock { Name = "jab", Sequence = Jab }],
            }), Him);
            Here(Mind("fred", behaviour: new BehaviourBlock
            {
                PickAttack = _ => "jab", Attacks = [new AttackBlock { Name = "jab", Sequence = Jab }],
            }), Again);
            Assert.Equal(2, _game.Choosers.Count);
            var (mod, byLibrary, _) = Assert.Single(_game.Choosers, c => c.Mod != null);
            Assert.Same(library, mod);
            Fight(Him, VillagerCombatMode.Fighting, target: Foe);
            Fight(Again, VillagerCombatMode.Fighting, target: Foe);
            Steps();
            _game.Dist = 1;
            Assert.NotNull(byLibrary(Ask(Him)));
            Assert.Null(byLibrary(Ask(Again)));               // another mod's picker: its own chooser answers for him
            library.Retire();
            Assert.Single(_game.Choosers);
        }
        finally
        {
            ModContext.CurrentMod = outer;
            library.Retire();
        }
    }

    [Fact]
    public void Attack_orders_keep_their_held_target_and_a_default_answer_drops_the_minds_preference()
    {
        var next = Other;
        Here(Mind("tobin", new AIBlock { PickTarget = _ => next }), Him);
        Fight(Him, VillagerCombatMode.Fighting, new VillagerFightOrder.Attack(Foe));
        Steps();
        Assert.DoesNotContain(_game.Calls, c => c.StartsWith("target", StringComparison.Ordinal));
        Fight(Him, VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(default));
        _game.NowMs += 500;
        Steps();
        Assert.Contains("target 40 90 0.75", _game.Calls);
        next = default;
        _game.Calls.Clear();
        _game.NowMs += 500;
        Steps();
        Assert.Contains("release 40", _game.Calls);
    }

    [Fact]
    public void A_missing_body_never_receives_a_filter_or_row()
    {
        var m = Mind("tobin", new AIBlock { Relations = new Dictionary<Faction, Relation> { [Faction.Wildlife] = Relation.Neutral } });
        _game.Villagers[m.Clone] = Him;
        VillagerMinds.Register(m.Mod, m.Key, m);
        Steps();
        Assert.Empty(_game.Calls);
        _game.Bodies.Add(Him);
        Steps();
        Assert.Contains("track 40", _game.Calls);
    }

    [Fact]
    public void All_ranged_order_paths_and_the_style_arsenal_have_order_precedence()
    {
        foreach (var path in VillagerRanged.Paths)
            Assert.True(VillagerMind.IsOrderPath("Enemy01BehaviorState." + path), path);
        Assert.True(VillagerMind.IsOrderPath("EnemyArsenalReference.arsenal"));
        Assert.True(VillagerMind.IsOrderPath("enemy01behaviorstate.homeZoneSetup.radius"));
    }

    [Fact]
    public void His_own_attacks_go_on_once_his_values_are_on_and_come_off_before_they_go()
    {
        BehaviourBlock moves = new() { Attacks = [new AttackBlock { Name = "jab", Sequence = Jab }] };
        var m = Here(Mind("tobin", AIs.Companion with { Sight = 25 }, moves), Him);
        Steps(1);
        var apply = _game.Calls.FindIndex(c => c.StartsWith("apply 40", StringComparison.Ordinal));
        Assert.True(apply >= 0);
        Assert.Equal(apply + 1, _game.Calls.IndexOf("own+ 40"));
        Assert.True(_game.OwnCurrent!());
        // bound once: a fight order of his (now or later) gives him his own on its arsenal
        Fight(Him, VillagerCombatMode.Fighting);
        Steps(12);
        Assert.Single(_game.Calls, "own+ 40");
        // defined again: the old additions come off his order's arsenal before his values go, the new ones go on after the new values
        var again = Mind("tobin", AIs.Companion with { Sight = 30 }, moves);
        VillagerMinds.Register(again.Mod, again.Key, again);
        _game.Calls.Clear();
        Steps(1);
        var (off, clear, on) = (_game.Calls.IndexOf("own- 40"), _game.Calls.IndexOf("clear 40"), _game.Calls.IndexOf("own+ 40"));
        Assert.True(off >= 0 && off < clear && clear < on, string.Join(" | ", _game.Calls));
        // a body that took his id in between: nothing of his order to set again on it, and nothing cleared
        var bound = _game.OwnCurrent!;
        _game.Life++;
        Assert.False(bound());
        _game.Calls.Clear();
        Steps(1);
        Assert.Equal("own- 40 gone", _game.Calls[0]);
        Assert.DoesNotContain("clear 40", _game.Calls);
        // his own wait for an order of the new body's: the one he still has is the old body's
        Steps(6);
        Assert.DoesNotContain("own+ 40", _game.Calls);
        Fight(Him, VillagerCombatMode.Fighting);
        Steps(6);
        Assert.Single(_game.Calls, "own+ 40");
        // the hosted world stopped: let go without setting anything
        _game.Calls.Clear();
        _game.ServerNow = false;
        _game.WorldGone = true;
        Steps(1);
        Assert.Equal(["own- 40 gone"], _game.Calls);
        _ = m;
    }

    [Fact]
    public void Without_attacks_or_rules_of_his_own_his_order_keeps_its_arsenal()
    {
        Here(Mind("tobin", AIs.Companion with { Sight = 25 }, new BehaviourBlock { Brain = () => new Idle() }), Him);
        Fight(Him, VillagerCombatMode.Fighting);
        Steps(12);
        VillagerMinds.Register("village", "tobin", null);
        Steps(1);
        Assert.DoesNotContain(_game.Calls, c => c.StartsWith("own", StringComparison.Ordinal));
    }

    [Fact]
    public void A_brain_waits_for_the_worker_and_loses_authority_on_reissue_even_before_the_mind_ticks()
    {
        var order = new VillagerFightOrder.Hold(default);
        Here(Mind("tobin", new AIBlock { PickTarget = _ => Foe }, new BehaviourBlock { Brain = () => new Idle() }), Him);
        Fight(Him, VillagerCombatMode.Fighting, order);
        _game.Ready = false;
        Steps(6);
        Assert.Equal(["track 40"], _game.Calls);
        _game.Ready = true;
        _game.Starting = () => Fight(Him, VillagerCombatMode.Fighting, order);
        Steps();
        Assert.False(_game.BrainCurrent!());
        Assert.DoesNotContain(_game.Calls, c => c.StartsWith("target", StringComparison.Ordinal));
        _game.Starting = null;
        _game.Stopping = () => _game.Fights.Remove(Him);
        Steps();
        Assert.Equal(["track 40", "brain+ 40", "brain- 40"], _game.Calls);
    }

    [Fact]
    public void An_entity_id_reused_between_ticks_does_not_receive_cleanup_for_the_old_body()
    {
        Here(Mind("tobin", new AIBlock { Sight = 14 }, new BehaviourBlock { Brain = () => new Idle() }), Him);
        Fight(Him, VillagerCombatMode.Fighting);
        Steps();
        var previous = _game.BrainCurrent!;
        Assert.True(previous());
        _game.Life++;
        Assert.False(previous());
        _game.Fights.Remove(Him);
        _game.Calls.Clear();
        Steps();
        Assert.DoesNotContain("clear 40", _game.Calls);
        Assert.Contains("track 40", _game.Calls);
        Assert.Contains(_game.Calls, c => c.StartsWith("apply 40", StringComparison.Ordinal));
        Assert.False(previous());
    }

    [Fact]
    public void A_recycled_body_cannot_inherit_the_old_order_between_combat_pumps()
    {
        var order = new VillagerFightOrder.Hold(default);
        Here(Mind("tobin", new AIBlock { PickTarget = _ => Foe }, new BehaviourBlock
        {
            Brain = () => new Idle(), PickAttack = _ => "jab", Attacks = [new AttackBlock { Name = "jab", Sequence = Jab }],
        }), Him);
        Fight(Him, VillagerCombatMode.Fighting, order, Foe);
        _game.Dist = 1;
        Steps();
        var old = Ask(Him);
        Assert.NotNull(_game.Chooser!(old));
        _game.Calls.Clear();
        _game.Life++;
        Steps(6);
        Assert.Null(_game.Chooser!(old));
        Assert.DoesNotContain("brain+ 40", _game.Calls);
        Assert.DoesNotContain("own+ 40", _game.Calls);  // it would put the old order's arsenal on the new body
        Assert.DoesNotContain(_game.Calls, c => c.StartsWith("target", StringComparison.Ordinal));
        Fight(Him, VillagerCombatMode.Fighting, order, Foe);
        Steps(6);
        Assert.Contains("own+ 40", _game.Calls);
        Assert.Contains("brain+ 40", _game.Calls);
        Assert.NotNull(_game.Chooser!(Ask(Him)));
    }

    [Fact]
    public void A_chooser_redefining_a_neighbor_invalidates_the_remaining_tick_snapshot()
    {
        var neighbor = Mind("fred", new AIBlock { PickTarget = _ => Other });
        Here(Mind("tobin", new AIBlock { PickTarget = _ =>
        {
            VillagerMinds.Register(neighbor.Mod, neighbor.Key, null);
            return default;
        } }), Him);
        Here(neighbor, Again);
        Fight(Him, VillagerCombatMode.Fighting);
        Fight(Again, VillagerCombatMode.Fighting);
        Steps();
        Assert.DoesNotContain("track 41", _game.Calls);
        Assert.Equal(1, VillagerMinds.Count);
    }

    [Fact]
    public void Named_code_runs_as_its_registration_and_old_retirement_cannot_remove_the_new_load()
    {
        var owner = HostAccess.CreateContext(new ModInfo("village", "village", "1", "."), 2001, ".");
        var library = HostAccess.CreateContext(new ModInfo("library", "library", "1", "."), 2002, ".");
        var next = HostAccess.CreateContext(new ModInfo("library", "library", "2", "."), 2003, ".");
        var outer = ModContext.CurrentMod;
        const string target = "village-cross-mod-target";
        const string attack = "village-cross-mod-attack";
        const string brain = "village-cross-mod-brain";
        ModContext? ranTarget = null, ranAttack = null;
        try
        {
            ModContext.CurrentMod = library;
            NpcRuntime.Named(NpcRuntime.Targets, target, _ => { ranTarget = ModContext.CurrentMod; return Foe; });
            NpcRuntime.Named(NpcRuntime.AttackPicks, attack, _ => { ranAttack = ModContext.CurrentMod; return "jab"; });
            NpcRuntime.Named(NpcRuntime.Brains, brain, () => new Idle());
            ModContext.CurrentMod = owner;
            var mind = Here(Mind("tobin", new AIBlock { PickTargetName = target }, new BehaviourBlock
            {
                PickAttackName = attack, Attacks = [new AttackBlock { Sequence = Jab, Name = "jab" }],
            }), Him);
            var withBrain = Mind("brain", behaviour: new BehaviourBlock { BrainName = brain });
            Assert.Same(library, withBrain.Info.Context);
            Assert.Same(owner, mind.Definition);
            Assert.True(new GameVillagerMinds().Alive(mind)); // no published Mods entry during OnLoad
            Here(Mind("neighbor", new AIBlock { Sight = 5 }), Again);
            ModContext.CurrentMod = outer;
            Fight(Him, VillagerCombatMode.Fighting, target: Foe);
            Steps();
            _game.Dist = 1;
            Assert.Same(library, _game.Choosers.Single().Mod);   // the picker's mod, which VillagerAttackChoices orders and admits
            Assert.Equal(Jab, _game.Chooser!(Ask(Him))!.SequenceId);
            Assert.Same(library, ranTarget);
            Assert.Same(library, ranAttack);
            Assert.Same(outer, ModContext.CurrentMod);
            ModContext.CurrentMod = next;
            NpcRuntime.Named(NpcRuntime.Targets, target, _ => Other);
            ModContext.CurrentMod = outer;
            library.Retire();
            Assert.False(new GameVillagerMinds().Alive(mind));
            Assert.Null(_game.Chooser);
            Assert.Null(NpcRuntime.Lookup(NpcRuntime.AttackPicks, attack));
            Assert.Null(NpcRuntime.Lookup(NpcRuntime.Brains, brain));
            Assert.NotNull(NpcRuntime.Lookup(NpcRuntime.Targets, target));
            _game.Calls.Clear();
            Steps();
            Assert.Equal(["own- 40", "clear 40"], _game.Calls);   // his own attacks off his order's arsenal first
            Assert.Equal(1, VillagerMinds.Count);
            next.Retire();
            Assert.Null(NpcRuntime.Lookup(NpcRuntime.Targets, target));
            owner.Retire();
            Steps();
            Assert.Contains("clear 41", _game.Calls);
        }
        finally
        {
            ModContext.CurrentMod = outer;
            library.Retire();
            next.Retire();
            owner.Retire();
        }
    }

    [Fact]
    public void A_redefinition_on_another_thread_supersedes_the_callback_in_progress()
    {
        var next = Mind("tobin", new AIBlock { Sight = 18 });
        Here(Mind("tobin", new AIBlock { PickTarget = _ =>
        {
            var thread = new Thread(() => VillagerMinds.Register(next.Mod, next.Key, next));
            thread.Start();
            thread.Join();
            return Other;
        } }), Him);
        Fight(Him, VillagerCombatMode.Fighting);
        Steps(2);
        Assert.DoesNotContain(_game.Calls, c => c.StartsWith("target", StringComparison.Ordinal));
        Assert.Contains("clear 40", _game.Calls);
        Assert.Contains(_game.Calls, c => c.Contains("view.range=18", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Controller_teardown_checks_the_exact_definition_body_and_admitted_start(bool sameBody, bool started)
    {
        var driven = (Dictionary<uint, (NpcControl Control, NpcBrain Brain)>)typeof(NpcRuntime)
            .GetField("Driven", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var original = Mind("tobin", behaviour: new BehaviourBlock { Brain = () => new Idle() }).Info;
        var replacement = Mind("tobin", behaviour: new BehaviourBlock { Brain = () => new Idle() }).Info;
        var brain = new Idle();
        var ctl = new NpcControl(Him, replacement)
        {
            VillagerCurrent = () => true, VillagerBody = () => sameBody, Started = started,
        };
        driven.Add(Him.Value, (ctl, brain));
        try
        {
            Assert.False(ctl.CanAct); // no matching broker lease
            Assert.Throws<InvalidOperationException>(() => ctl.Creature);
            Assert.False(NpcRuntime.Stop(original, Him));
            Assert.Same(ctl, driven[Him.Value].Control);
            Assert.True(NpcRuntime.Stop(replacement, Him));
            Assert.False(NpcRuntime.Stop(replacement, Him));
            Assert.Equal(sameBody && started ? 1 : 0, brain.Stops);
        }
        finally { driven.Remove(Him.Value); }
    }

    private sealed class Idle : NpcBrain
    {
        public int Stops;
        public override void Tick(NpcControl npc) { }
        public override void Stop(NpcControl npc) => Stops++;
    }

    private sealed partial class FakeGame : IVillagerMindGame
    {
        public bool ServerNow { get; set; } = true;
        public bool WorldGone { get; set; }
        public long NowMs { get; set; } = 1000;
        public long Session { get; set; } = 1;
        public readonly HashSet<string> Dead = [];
        public readonly Dictionary<Guid, EntityId> Villagers = [];
        public readonly HashSet<EntityId> Bodies = [], Gone = [];
        public readonly Dictionary<EntityId, VillagerCombatSnapshot> Fights = [];
        public readonly List<string> Calls = [], Logs = [];
        public double RollValue;
        public double? Dist;
        public readonly List<(ModContext? Mod, VillagerAttackChooser Fn, Action<VillagerAttackResult> Result)> Choosers = [];
        public VillagerAttackChooser? Chooser => Choosers.Count == 0 ? null : Choosers[^1].Fn;
        public Action<VillagerAttackResult>? Result => Choosers.Count == 0 ? null : Choosers[^1].Result;
        public Func<EntityId, IReadOnlyList<string>?>? Holds;

        /// <summary>What the running game says of a motion (its name); none: it can't be read.</summary>
        public readonly Dictionary<string, bool> Seen = [];
        public bool? Shows(VillagerMind m, EntityId e, VillagerMotion x) => Seen.TryGetValue(x.Name, out var shows) ? shows : null;

        public bool Alive(VillagerMind m) => !Dead.Contains(m.Mod);
        public EntityId Find(Guid clone) => Villagers.TryGetValue(clone, out var e) ? e : default;
        public bool Exists(EntityId e) => !Gone.Contains(e);
        public bool HasBody(EntityId e) => Bodies.Contains(e);
        public ulong Life = 1;
        public bool Ready = true;
        public ulong Incarnation(EntityId e) => Exists(e) ? Life : 0;
        public VillagerWalks.Fight? Fight(EntityId e) => Fights.GetValueOrDefault(e) is { } f
            ? new VillagerWalks.Fight(f.Mode, f.Order!, f.Target, f, null, Ready) : null;
        public void Apply(VillagerMind m, EntityId e, IReadOnlyDictionary<string, string> values, bool features) =>
            Calls.Add($"apply {e.Value} {string.Join(",", values.Select(x => $"{x.Key}={x.Value}"))}" + (features ? $" +{m.Enable} -{m.Disable}" : ""));
        public readonly HashSet<EntityId> Flights = [];
        public bool Flees(EntityId e) => Flights.Contains(e);
        public void SetLeash(VillagerMind m, EntityId e, double? metres) => Calls.Add($"leash {e.Value} {metres}");
        public void SetFaction(VillagerMind m, EntityId e, Faction? faction) => Calls.Add($"faction {e.Value} {faction?.ToString() ?? "-"}");
        public void PreferTarget(VillagerMind m, EntityId e, EntityId target, double seconds) =>
            Calls.Add($"target {e.Value} {target.Value} {seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        public void ReleaseTarget(VillagerMind m, EntityId e) => Calls.Add($"release {e.Value}");
        public void Clear(VillagerMind m, EntityId e) => Calls.Add($"clear {e.Value}");
        public Action? Starting, Stopping;
        public Func<bool>? BrainCurrent;
        public void StartBrain(VillagerMind m, EntityId e, Func<bool> current, Func<bool> sameBody)
        {
            BrainCurrent = current;
            Calls.Add($"brain+ {e.Value}");
            Starting?.Invoke();
        }
        public void StopBrain(VillagerMind m, EntityId e)
        {
            Calls.Add($"brain- {e.Value}");
            Stopping?.Invoke();
        }
        public bool Track(VillagerMind m, EntityId e, Func<bool> current)
        {
            Calls.Add($"track {e.Value}");
            return true;
        }
        public void Untrack(VillagerMind m, EntityId e, bool sameWorld) { }
        public Func<bool>? OwnCurrent;
        public void AddOwn(VillagerMind m, EntityId e, Func<bool> current)
        {
            Assert.NotNull(m.Own);
            OwnCurrent = current;
            Calls.Add($"own+ {e.Value}");
        }
        public void DropOwn(VillagerMind m, EntityId e, bool sameWorld)
        {
            Assert.NotNull(m.Own);
            Calls.Add($"own- {e.Value}" + (sameWorld ? "" : " gone"));
        }
        public T As<T>(ModContext? owner, Func<T> code) => new GameVillagerMinds().As(owner, code);
        public double? Distance(EntityId a, EntityId b) => Dist;
        public double Roll() => RollValue;

        public IReadOnlyList<string>? OrderHolds(EntityId e) => Holds != null ? Holds(e) : Fights.GetValueOrDefault(e) is { } f
            ? GameVillagerCombat.Holds(f.Order!, new VillagerFightOptions(), f.Mode == VillagerCombatMode.Fighting) : null;

        public IDisposable Choose(ModContext? mod, VillagerAttackChooser chooser, Action<VillagerAttackResult> result)
        {
            var reg = (mod, chooser, result);
            Choosers.Add(reg);
            return new Off(() => Choosers.Remove(reg));
        }

        public void Log(LogLevel level, string text) => Logs.Add(text);

        private sealed class Off(Action off) : IDisposable
        {
            public void Dispose() => off();
        }
    }
}

/// <summary>Fake only the npcai table. Use the real tracking dictionary and scheduler for retirement and delivery.</summary>
public sealed unsafe class VillagerMindTrackingTests : IDisposable
{
    private const BindingFlags Fields = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly FieldInfo Table = typeof(AiNative).GetField("_t", Fields)!;
    private static readonly FieldInfo Looked = typeof(AiNative).GetField("_looked", Fields)!;
    private static readonly Dictionary<uint, AiRuntime.Tracked> Live =
        (Dictionary<uint, AiRuntime.Tracked>)typeof(AiRuntime).GetField("Live", Fields)!.GetValue(null)!;
    private readonly object? _table = Table.GetValue(null), _looked = Looked.GetValue(null);
    private readonly NpcFixtureScope _npc = new();
    private readonly ModContext _context = HostAccess.CreateContext(new ModInfo("mind-table", "table", "1", "."), 2009, ".");
    private readonly AiNative.Table* _fake;
    private readonly long _rows = AiRuntime.RowsWritten;
    private static readonly List<string> Writes = [];
    private static ulong _life;
    private static readonly EntityId One = new(99211), Two = new(99212);

    [UnmanagedCallersOnly]
    private static uint Owner(AiNative.Str name) =>
        Marshal.PtrToStringUTF8((nint)name.Ptr, (int)name.Len) switch { "mod:blocks:mind-table:npc:one" => 51u, "mod:mind-table" => 53u, _ => 52u };

    [UnmanagedCallersOnly]
    private static int Pair(uint owner, uint e, uint other, uint relation, float seconds)
    {
        Writes.Add($"{owner}/{e}/{other}={relation}");
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int Release(uint owner)
    {
        Writes.Add($"release {owner}");
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int Row(uint owner, uint e, byte* row)
    {
        Writes.Add($"{owner}/{e}/{(row == null ? "off" : "on")}");
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int Clear(uint owner, uint e)
    {
        Writes.Add($"{owner}/{e}/clear");
        return 0;
    }

    [UnmanagedCallersOnly]
    private static ulong Lifetime(uint e) => _life;

    public VillagerMindTrackingTests()
    {
        Writes.Clear();
        _life = 1;
        NpcServerSide.OnTickThread = () => true;
        NpcServerSide.IsClient = () => false;
        _fake = (AiNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AiNative.Table));
        _fake->HeaderSize = (uint)sizeof(AiNative.Table);
        _fake->HeaderVersion = AiNative.Version;
        _fake->OwnerOpen = &Owner;
        _fake->EntityRow = &Row;
        _fake->PairClear = &Clear;
        _fake->PairSet = &Pair;
        _fake->OwnerRelease = &Release;
        _fake->EntityLifetime = &Lifetime;
        Table.SetValue(null, Pointer.Box(_fake, typeof(AiNative.Table*)));
        Looked.SetValue(null, true);
    }

    public void Dispose()
    {
        _context.Retire();
        AiRuntime.Retire("mind-table");
        Live.Remove(One.Value);
        Live.Remove(Two.Value);
        AiNative.Forget("blocks:mind-table:npc:one");
        AiNative.Forget("blocks:mind-table:npc:two");
        AiRuntime.RowsWritten = _rows;
        Table.SetValue(null, _table);
        Looked.SetValue(null, _looked);
        NativeMemory.Free(_fake);
        _npc.Dispose();
    }

    private NpcCreature Track(string name, EntityId entity, Func<bool> active)
    {
        var info = new NpcCreature
        {
            Mod = "mind-table", Name = name, Variant = $"mind-table:{name}", Template = "clone",
            Owner = Creatures.OwnerKey.Named($"blocks:mind-table:npc:{name}"),
        };
        var ai = new AIBlock { Relations = new Dictionary<Faction, Relation> { [Faction.Wildlife] = Relation.Neutral } };
        Assert.True(AiRuntime.TrackVillager(info, ai, _context, entity, active));
        return info;
    }

    [Fact]
    public void Replacing_the_same_variant_drops_only_its_old_row_and_queued_look()
    {
        var calls = new List<string>();
        var old = Track("one", One, () => true);
        var neighbor = Track("two", Two, () => true);
        Live[One.Value].Schedule(_context, () => calls.Add("old"));
        Live[Two.Value].Schedule(_context, () => calls.Add("neighbor"));
        var replacement = Track("one", One, () => true);
        AiRuntime.DetachVillager(old, One, true);
        Assert.Same(replacement, Live[One.Value].Creature.Info);
        Live[One.Value].Schedule(_context, () => calls.Add("new"));
        while (_context.Pending.TryDequeue(out var run)) run();
        Assert.Equal(["neighbor", "new"], calls);
        Assert.Equal(["51/99211/on", "52/99212/on", "51/99211/off", "51/99211/clear", "51/99211/on"], Writes);
        AiRuntime.DetachVillager(replacement, One, true);
        Assert.False(Live.ContainsKey(One.Value));
        Assert.Same(neighbor, Live[Two.Value].Creature.Info);
        Writes.Clear();
        AiRuntime.DetachVillager(neighbor, Two, false);
        Assert.Empty(Writes);
    }

    [Theory]
    [InlineData("redefined")]
    [InlineData("despawned")]
    [InlineData("retired")]
    public void Queued_work_rechecks_definition_lifetime_and_context(string change)
    {
        var active = true;
        var old = Track("one", One, () => active);
        var calls = 0;
        Live[One.Value].Schedule(_context, () => calls++);
        var queued = _context.Pending.Dequeue();
        if (change == "redefined") active = false;
        if (change == "despawned") _life++;
        if (change == "retired") _context.Retire();
        queued();
        Assert.Equal(0, calls);
        AiRuntime.DetachVillager(old, One, true);
        // a body that went took its settings with it: a clear would reach the body that has its id now
        Assert.Equal(change == "despawned" ? ["51/99211/on"] : ["51/99211/on", "51/99211/off", "51/99211/clear"], Writes);
    }

    // ---- a creature block (its variant's definition) ----

    private static NpcCreature Creature(string name) => new()
    {
        Mod = "mind-table", Name = name, Variant = $"mind-table:{name}", Template = "clone", Owner = Creatures.OwnerKey.Named("mod:mind-table"),
    };
    private static AIBlock Senses(Relation wildlife = Relation.Neutral) => new()
    {
        Relations = new Dictionary<Faction, Relation> { [Faction.Wildlife] = wildlife }, SenseFilter = (_, _) => false,
    };
    private void Spawn(string name, EntityId e)
    {
        var info = Creature(name);
        AiRuntime.Attach(info, Senses());
        AiRuntime.Spawned(info, e);
        Assert.Same(info, Live[e.Value].Creature.Info);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("changed")]
    [InlineData("unloaded")]
    public void A_creature_defined_again_never_runs_its_old_filter_again(string now)
    {
        Spawn("imp", One);
        Spawn("bat", Two);
        var calls = new List<string>();
        Live[One.Value].Schedule(_context, () => calls.Add("imp"));
        Live[Two.Value].Schedule(_context, () => calls.Add("bat"));
        if (now == "unloaded") AiRuntime.Retire("mind-table");
        else AiRuntime.Attach(Creature("imp"), now == "none" ? new AIBlock() : Senses());
        while (_context.Pending.TryDequeue(out var run)) run();
        Assert.Equal(now == "unloaded" ? [] : ["bat"], calls);
    }

    [Fact]
    public void A_creature_defined_again_gives_back_only_what_its_old_definition_set()
    {
        Spawn("imp", One);
        Spawn("bat", Two);
        var bat = Live[Two.Value];
        Live[One.Value].Refused.Add(77);
        Writes.Clear();
        AiRuntime.Attach(Creature("imp"), new AIBlock());
        AiRuntime.Redefined();
        // its row and the pair its filter set; a clear of the entity would take the mod's own Factions.RelatePair pairs with them
        Assert.Equal([$"53/{One.Value}/off", $"53/{One.Value}/77={(uint)Relation.Game}"], Writes);
        Assert.False(Live.ContainsKey(One.Value));

        Spawn("imp", One);
        Writes.Clear();
        var again = Creature("imp");
        AiRuntime.Attach(again, Senses(Relation.Friendly));
        AiRuntime.Redefined();
        Assert.Equal([$"53/{One.Value}/off", $"53/{One.Value}/on"], Writes);
        Assert.Same(again, Live[One.Value].Creature.Info);

        // a body the entity id was given to since: what was set went with the old one
        AiRuntime.Attach(Creature("imp"), new AIBlock());
        Writes.Clear();
        _life = 2;
        AiRuntime.Redefined();
        Assert.Empty(Writes);
        Assert.Same(bat, Live[Two.Value]);
        AiRuntime.Redefined();
        Assert.Empty(Writes);
    }

    [Fact]
    public void A_filter_defined_again_keeps_what_it_ignores_until_it_has_looked()
    {
        Spawn("imp", One);
        Live[One.Value].Refused.Add(77);
        Writes.Clear();
        AiRuntime.Attach(Creature("imp"), Senses());
        AiRuntime.Redefined();
        // giving the pair back here would let it take 77 for an enemy until the next look
        Assert.DoesNotContain(Writes, w => w.Contains("/77="));
        Assert.Contains(77u, Live[One.Value].Refused);
        // and the new definition's own end still gives it back
        Writes.Clear();
        AiRuntime.Attach(Creature("imp"), new AIBlock());
        AiRuntime.Redefined();
        Assert.Contains($"53/{One.Value}/77={(uint)Relation.Game}", Writes);
    }

    [Fact]
    public void A_pair_the_mod_sets_is_its_own_and_no_longer_its_filters()
    {
        var outer = HostAccess.Current;
        var backend = Backend.Current;
        HostAccess.Current = _context;  // the mod defines its creature and sets the pair
        Backend.Current = new OnTheTickThread();  // RelatePair is the tick's: what ran before in this process (a test kit's harness) must not decide that
        try
        {
            Spawn("imp", One);
            Live[One.Value].Refused.UnionWith([77, 78]);
            Factions.RelatePair(One, new EntityId(77), Relation.Hostile);
            Writes.Clear();
            AiRuntime.Attach(Creature("imp"), new AIBlock());
            AiRuntime.Redefined();
        }
        finally
        {
            HostAccess.Current = outer;
            Backend.Current = backend;
        }
        Assert.Equal([$"53/{One.Value}/off", $"53/{One.Value}/78={(uint)Relation.Game}"], Writes);
    }

    private sealed class OnTheTickThread : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    [Fact]
    public void A_filter_that_throws_gives_back_its_own_answers_only()
    {
        Spawn("imp", One);
        Live[One.Value].Refused.Add(77);
        Writes.Clear();
        AiRuntime.Ask(Live[One.Value], (_, _) => throw new InvalidOperationException("broken"), new EntityId(78), 2);
        Assert.True(Live[One.Value].FilterFailed);
        Assert.Equal([$"53/{One.Value}/77={(uint)Relation.Game}"], Writes);
    }

    [Fact]
    public void A_body_that_takes_over_an_entity_id_keeps_what_was_set_for_it()
    {
        Spawn("imp", One);
        _life = 2;
        Writes.Clear();
        var bat = Creature("bat");
        AiRuntime.Attach(bat, Senses());
        AiRuntime.Spawned(bat, One);
        // the old body's row and pairs went with it; a clear now would take the new body's
        Assert.Equal([$"53/{One.Value}/on"], Writes);
    }
}
