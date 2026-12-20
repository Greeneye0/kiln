// SPDX-License-Identifier: MIT
// NpcBlock.AI and NpcBlock.Behaviour on a villager without a combat body (1.0): what his own brain, the villagers' worker, can take and
// what that lowers to; every other field refused by name, with the way to it. Compiled as a game client does, with no game.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class NpcCivilianMindTests : IDisposable
{
    private readonly NpcFixtureScope _npc = new();

    public NpcCivilianMindTests()
    {
        NpcServerSide.OnTickThread = () => false;
        NpcServerSide.IsClient = () => true;
        NpcServerSide.ServerRunning = () => false;
    }

    public void Dispose() => _npc.Dispose();

    private const string Roam = "ActiveNpcState.decisionSetup.roamWeight", Inspect = "ActiveNpcState.decisionSetup.inspectWeight",
        Sit = "ActiveNpcState.decisionSetup.sitWeight", Radius = "ActiveNpcState.roamingSetup.maxRadiusFromSpawn";

    private static ModBlocks Mod() => new("village", 1) { ManifestClients = "mod" };

    private static NpcBlock Tobin(PartRef<AIBlock>? ai = null, PartRef<BehaviourBlock>? behaviour = null) =>
        new() { Name = "Tobin", Body = Bodies.Fisher, AI = ai, Behaviour = behaviour };

    private static VillagerMind Mind(NpcBlock npc) => ((NpcHandle)Compiler.Lower(Mod(), "tobin", npc).Handle).Mind!;
    private static BlockError Refused(NpcBlock npc) => Assert.Throws<BlockError>(() => Compiler.Lower(Mod(), "tobin", npc));

    private static string Values(VillagerMind m) => string.Join(" ", m.Values.Select(x => $"{x.Key[(x.Key.LastIndexOf('.') + 1)..]}={x.Value}"));

    [Fact]
    public void What_his_own_brain_takes_lowers_to_its_fields_and_the_npc_file_stays()
    {
        var plain = Compiler.Lower(Mod(), "tobin", Tobin()).Low;
        var (handle, low, _) = Compiler.Lower(Mod(), "tobin", Tobin(new AIBlock
        {
            Faction = Faction.PlayerAlly, Roam = new RoamBlock { FromHome = 25 },
            Tune = new Dictionary<string, string> { ["ActiveNpcState.idleSetup.maxDuration"] = "20" },
        }));
        Assert.Equal(plain.Json["npc"]!.ToJsonString(), low.Json["npc"]!.ToJsonString());
        var m = ((NpcHandle)handle).Mind!;
        Assert.True(m.Civilian);
        Assert.Equal(Faction.PlayerAlly, m.Faction);
        Assert.Equal("25", m.Values[Radius]);
        Assert.Equal("20", m.Values["ActiveNpcState.idleSetup.maxDuration"]);
        Assert.Equal(25, m.Wanders);
        Assert.Null(m.Own);
        Assert.Equal(true, (bool?)low.Json["villagerMind"]!["civilian"]);
        Assert.Equal("25", (string?)low.Json["villagerMind"]!["values"]![Radius]);
    }

    [Fact]
    public void Standing_still_rests_all_his_own_walks_and_leaves_the_games_goto_its_range()
    {
        // the game drops every walk of a villager whose roaming range is 0, a GoTo's too: never 0
        foreach (var still in new[] { AIs.Still, new AIBlock { Moves = false }, new AIBlock { Disable = EnemyFeatures.Move } })
        {
            var m = Mind(Tobin(still));
            Assert.Equal("0", m.Values[Roam]);
            Assert.Equal("0", m.Values[Inspect]);
            Assert.Equal("0", m.Values[Sit]);
            Assert.InRange(double.Parse(m.Values[Radius], System.Globalization.CultureInfo.InvariantCulture), 0.001, 0.5);
            Assert.Null(m.Wanders);
        }
        Assert.Equal("inspectWeight=0", Values(Mind(Tobin(new AIBlock { Disable = EnemyFeatures.Interact }))));
        var home = Mind(Tobin(new AIBlock { Disable = EnemyFeatures.Roaming }));
        Assert.Equal("0", home.Values[Roam]);
        Assert.False(home.Values.ContainsKey(Inspect));
        Assert.Equal(Values(home), Values(Mind(Tobin(new AIBlock { Roam = new RoamBlock { FromHome = 0 } }))));
        // a mod's own number goes on top
        Assert.Equal("3", Mind(Tobin(AIs.Still with { Tune = new Dictionary<string, string> { [Sit] = "3" } })).Values[Sit]);
    }

    [Fact]
    public void Features_he_has_turn_on_with_the_games_own_weights()
    {
        var m = Mind(Tobin(new AIBlock { Enable = EnemyFeatures.Roaming | EnemyFeatures.Interact }));
        Assert.Equal("1", m.Values[Roam]);
        Assert.Equal("6", m.Values[Inspect]);
        Assert.Empty(Mind(Tobin(new AIBlock { Moves = true, Fights = false })).Values);
    }

    [Fact]
    public void A_brain_of_the_mods_drives_him_and_sees_as_the_block_says()
    {
        var m = Mind(Tobin(new AIBlock { Sight = 12 }, new BehaviourBlock { Brain = () => new StillBrain(), Perception = new NpcPerceptionPolicy { Occlusion = NpcOcclusionMode.Voxels } }));
        Assert.NotNull(m.Info.Brain);
        Assert.Equal(12, m.Info.Sight);
        Assert.Equal(NpcOcclusionMode.Voxels, m.Info.Perception.Occlusion);
        Assert.Null(m.PickAttack);
        NpcRuntime.Named(NpcRuntime.Brains, "walker", () => new StillBrain());
        Assert.NotNull(Mind(BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","behaviour":{"brain":"walker"}}""")).Info.Brain);
        Assert.Equal("behaviour.brain", Refused(BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","behaviour":{"brain":"nobody"}}""")).Field);
    }

    [Fact]
    public void Nothing_to_say_is_no_error_and_the_data_file_says_what_the_csharp_says()
    {
        Assert.Empty(Mind(Tobin(new AIBlock(), Behaviours.None)).Values);
        var json = BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","ai":{"like":"still","faction":"PlayerAlly"}}""");
        Assert.Equal(Compiler.Lower(Mod(), "tobin", Tobin(AIs.Still with { Faction = Faction.PlayerAlly })).Low.Json["villagerMind"]!.ToJsonString(),
            Compiler.Lower(Mod(), "tobin", json).Low.Json["villagerMind"]!.ToJsonString());
    }

    public static TheoryData<string, AIBlock> Combat() => new()
    {
        { "ai.template", AIs.Vukah }, { "ai.template", AIs.Companion }, { "ai.template", new AIBlock { Template = "Enemy_Wolf" } },
        { "ai.fights", new AIBlock { Fights = true } }, { "ai.sight", new AIBlock { Sight = 25 } }, { "ai.sightAngle", new AIBlock { SightAngle = 60 } },
        { "ai.aggro", new AIBlock { Aggro = 5 } }, { "ai.leash", new AIBlock { Leash = 30 } }, { "ai.nightSight", new AIBlock { NightSight = 1 } },
        { "ai.hears", new AIBlock { Hears = true } }, { "ai.hearing", new AIBlock { Hearing = 2 } }, { "ai.threat", new AIBlock { Threat = 2 } },
        { "ai.flee", new AIBlock { Flee = new FleeBlock { Below = 0.5 } } }, { "ai.returnsHome", new AIBlock { ReturnsHome = false } },
        { "ai.callsForHelp", new AIBlock { CallsForHelp = true } }, { "ai.helpRadius", new AIBlock { HelpRadius = 5 } },
        { "ai.relations", new AIBlock { Relations = new Dictionary<Faction, Relation> { [Faction.Player] = Relation.Neutral } } },
        { "ai.senseFilter", new AIBlock { SenseFilter = (_, _) => true } }, { "ai.senseFilter", new AIBlock { SenseFilterName = "x" } },
        { "ai.senseEvery", new AIBlock { SenseEvery = 1 } },
        { "ai.pickTarget", new AIBlock { PickTarget = _ => default } }, { "ai.pickTarget", new AIBlock { PickTargetName = "x" } },
        { "ai.pickEvery", new AIBlock { PickEvery = 1 } },
        { "ai.enable", new AIBlock { Enable = EnemyFeatures.Roaming | EnemyFeatures.Patrol } }, { "ai.enable", new AIBlock { Enable = EnemyFeatures.Combat } },
        { "ai.disable", new AIBlock { Disable = EnemyFeatures.IdleTurn } },
        { "ai.tune[combatSetup.preferedDistance]", new AIBlock { Tune = new Dictionary<string, string> { ["combatSetup.preferedDistance"] = "3" } } },
        { "ai.tune[EnemySettings.maxTargetDistanceToHomeZone]", new AIBlock { Tune = new Dictionary<string, string> { ["EnemySettings.maxTargetDistanceToHomeZone"] = "3" } } },
    };

    [Theory]
    [MemberData(nameof(Combat), DisableDiscoveryEnumeration = true)]
    public void What_needs_a_fighting_body_is_refused_by_field_and_says_to_add_combat(string field, AIBlock ai)
    {
        var e = Refused(Tobin(ai));
        Assert.Equal(field, e.Field);
        Assert.Contains("add combat", e.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void His_behaviour_without_a_brain_needs_combat_by_field()
    {
        var attack = new AttackBlock { Name = "jab", Sequence = Guid.NewGuid(), Range = 3 };
        foreach (var (field, bh) in new (string, BehaviourBlock)[]
                 {
                     ("behaviour.template", Behaviours.VukahMelee), ("behaviour.attacks", new BehaviourBlock { Attacks = [attack] }),
                     ("behaviour.rules", new BehaviourBlock { Rules = [new RuleBlock { When = [Is.HealthBelow(0.5)], Do = [Act.Flee()] }] }),
                     ("behaviour.phases", new BehaviourBlock { Phases = ["calm"] }), ("behaviour.pickAttack", new BehaviourBlock { PickAttack = _ => null }),
                     ("behaviour.pickAttack", new BehaviourBlock { PickAttackName = "x" }), ("behaviour.pickEvery", new BehaviourBlock { PickEvery = 1 }),
                 })
        {
            var e = Refused(Tobin(behaviour: bh));
            Assert.Equal(field, e.Field);
            Assert.Contains("add combat", e.Problem, StringComparison.Ordinal);
        }
        var sees = Refused(Tobin(behaviour: new BehaviourBlock { Perception = new NpcPerceptionPolicy { Occlusion = NpcOcclusionMode.Voxels } }));
        Assert.Equal("behaviour.perception", sees.Field);
        Assert.Contains("brain", sees.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void What_his_own_brain_does_otherwise_names_the_field_that_does_it()
    {
        foreach (var roam in new[] { new RoamBlock { Min = 2 }, new RoamBlock { Max = 5 } })
            Assert.Contains("roam.fromHome", Refused(Tobin(new AIBlock { Roam = roam })).Problem, StringComparison.Ordinal);
        Assert.Equal("ai.roam", Refused(Tobin(AIs.Still with { Roam = new RoamBlock { FromHome = 5 } })).Field);
        Assert.Equal("ai.enable", Refused(Tobin(AIs.Still with { Enable = EnemyFeatures.Interact })).Field);
        var sight = Refused(Tobin(new AIBlock { Sight = 25 }));
        Assert.Contains("behaviour.brain", sight.Problem, StringComparison.Ordinal);
        // his routine runs in the worker that rests while a brain drives him
        var both = Refused(Tobin(behaviour: new BehaviourBlock { Brain = () => new StillBrain() }) with { Routine = "day" });
        Assert.Equal("behaviour.brain", both.Field);
        Assert.Contains("routine", both.Problem, StringComparison.Ordinal);
        // the field's own check still names a wrong value
        Assert.Equal("ai.roam.fromHome", Refused(Tobin(new AIBlock { Roam = new RoamBlock { FromHome = -1 } })).Field);
    }

    private sealed class StillBrain : NpcBrain
    {
        public override void Tick(NpcControl npc) { }
    }
}
