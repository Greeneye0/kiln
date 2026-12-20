// SPDX-License-Identifier: MIT
// NpcBlock.AI and NpcBlock.Behaviour on a villager (1.0): his fighting mind, the enemy brain his combat body gives him. What they
// lower to, what is refused by block and field (never dropped), that a data file says what the C# says, that named, inherited and
// another mod's parts are the same mind, and that an NPC without them lowers byte for byte as before. Compiled as a game client does
// (off the tick thread), with no game.
using System.Reflection;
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
    public void Each_brain_premade_takes_the_ai_of_its_own_template()
    {
        Lower(Tobin(AIs.Vukah, combat: new NpcCombat { Brain = "vukah" }));
        Lower(Tobin(AIs.Heavy, combat: new NpcCombat { Brain = "heavy" }));
        Lower(Tobin(AIs.Scavenger, combat: new NpcCombat { Brain = "scavenger" }));
        Lower(Tobin(AIs.Companion with { Template = "player_companion_skeleton_melee_gemofnecromancy" }));
        Lower(Tobin(new AIBlock { Sight = 10 }, combat: new NpcCombat { Brain = "vukah" }));   // no template: his body's
    }

    [Fact]
    public void A_leash_holds_no_villager_so_only_his_brains_own_is_taken()
    {
        // the heavy brain's 40 m is in his body already (villagercombat.hpp): the premade says nothing false
        var heavy = new NpcCombat { Brain = "heavy" };
        Assert.Equal("40", (string?)Mind(Lower(Tobin(AIs.Heavy with { Sight = 20 }, combat: heavy)))["values"]!["homeZoneSetup.radius"]);
        Lower(BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","combat":{"brain":"heavy"},"ai":{"like":"heavy","sight":20}}"""));
        // any other only moves where his walk home ends: refused, with where that is set by name
        var e = Refused(Tobin(AIs.Heavy with { Leash = 12 }, combat: heavy));
        Assert.Equal("ai.leash", e.Field);
        Assert.Contains("homeZoneSetup.radius", e.Problem, StringComparison.Ordinal);
        Assert.Contains("(40)", e.Problem, StringComparison.Ordinal);
        Assert.Equal("ai.leash", Refused(BlockJson.Parse<NpcBlock>("""{"name":"Tobin","body":"fisher","combat":{},"ai":{"leash":12}}""")).Field);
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
    public void Without_a_combat_body_there_is_no_mind_to_tune()
    {
        var ai = Refused(Tobin(new AIBlock { Sight = 25 }, fights: false));
        Assert.Equal("ai", ai.Field);
        Assert.Contains("combat", ai.Problem, StringComparison.Ordinal);
        Assert.Contains("routine", ai.Problem, StringComparison.Ordinal);
        var bh = Refused(Tobin(behaviour: new BehaviourBlock { BrainName = "x" }, fights: false));
        Assert.Equal("behaviour", bh.Field);
        Assert.Contains("combat", bh.Problem, StringComparison.Ordinal);
    }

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
    [InlineData("taunt", "ai.enable")]
    [InlineData("block", "ai.enable")]
    [InlineData("sleep", "ai.enable")]
    [InlineData("interact", "ai.enable")]
    [InlineData("callsForHelp", "ai.callsForHelp")]
    [InlineData("flee", "ai.flee.below")]
    [InlineData("sight", "ai.sight")]
    [InlineData("bothOnAndOff", "ai.enable")]
    [InlineData("leash", "ai.leash")]
    public void Ai_fields_a_villager_cannot_honor_are_refused_by_field(string which, string field)
    {
        var ai = which switch
        {
            "fights" => new AIBlock { Fights = false },
            "disableCombat" => new AIBlock { Disable = EnemyFeatures.Combat },
            "enableCombat" => new AIBlock { Enable = EnemyFeatures.Combat },
            "taunt" => new AIBlock { Enable = EnemyFeatures.UseTaunt },
            "block" => new AIBlock { Enable = EnemyFeatures.UseBlocking },
            "sleep" => new AIBlock { Enable = EnemyFeatures.Sleep },
            "interact" => new AIBlock { Enable = EnemyFeatures.Interact },
            "callsForHelp" => new AIBlock { CallsForHelp = true },
            "flee" => new AIBlock { Flee = new FleeBlock { Below = 0.3 } },
            "sight" => new AIBlock { Sight = double.NaN },
            "bothOnAndOff" => new AIBlock { Enable = EnemyFeatures.Prowl, Disable = EnemyFeatures.Prowl },
            "leash" => new AIBlock { Leash = 30 },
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
        Assert.Equal("behaviour.rules", Refused(Tobin(behaviour: new BehaviourBlock
        {
            BrainName = "villager-mind-guard",
            Rules = [new RuleBlock { When = [Is.InCombat], Do = [Act.SetPhase("angry")] }],
        })).Field);
        Assert.Equal("behaviour.phases", Refused(Tobin(behaviour: new BehaviourBlock { BrainName = "villager-mind-guard", Phases = ["angry"] })).Field);
        // an attack of its own is a generated sequence of a creature's skeleton: a villager plays game sequences
        Assert.Equal("behaviour.attacks[0].sequence", Refused(Tobin(behaviour: new BehaviourBlock
        {
            PickAttackName = "villager-mind-jab",
            Attacks = [new AttackBlock { Name = "jab", Plays = "Attack", OnHit = [new EffectBlock { Heal = 1 }] }],
        })).Field);
        // attacks nothing chooses: his brain's own attacks are his fight style's
        Assert.Equal("behaviour.attacks", Refused(Tobin(behaviour: new BehaviourBlock { Attacks = [jab] })).Field);
        // a picker with nothing to pick
        Assert.Equal("behaviour.pickAttack", Refused(Tobin(behaviour: new BehaviourBlock { PickAttackName = "villager-mind-jab" })).Field);
        Assert.Equal("behaviour.attacks[0].style", Refused(Tobin(behaviour: new BehaviourBlock
        {
            PickAttackName = "villager-mind-jab", Attacks = [jab with { Style = [AttackStyle.Retaliate] }],
        })).Field);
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
public sealed class VillagerMindRuntimeTests : IDisposable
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

    private VillagerMind Here(VillagerMind m, EntityId e)
    {
        _game.Villagers[m.Clone] = e;
        _game.Bodies.Add(e);
        VillagerMinds.Register(m.Mod, m.Key, m);
        return m;
    }

    private void Fight(EntityId e, VillagerCombatMode mode, VillagerFightOrder? order = null, EntityId target = default) =>
        _game.Fights[e] = new VillagerCombatSnapshot(new Villager(e, 1), mode, order ?? new VillagerFightOrder.Attack(Foe), target, 10, 10, 1, VillagerFightStyle.SwordAndShield, null);

    private void Steps(int n = 1)
    {
        for (var i = 0; i < n; i++) VillagerMinds.OnTick(_step++);
    }

    private ulong _step = 24;

    [Fact]
    public void His_values_go_on_at_once_and_those_an_order_writes_wait_while_he_has_one()
    {
        var m = Here(Mind("tobin", AIs.Companion with
        {
            Sight = 25, Aggro = 6, Tune = new Dictionary<string, string> { ["Enemy01BehaviorState.guardSetup.targetDistance"] = "3" },
        }), Him);
        // a mod ordered him before his mind found him (a watch kept from world data): his sight goes on now, under the order's own
        Fight(Him, VillagerCombatMode.Civilian, new VillagerFightOrder.Watch(new WorldPosition(0, 0, 0)));
        Steps(30);
        Assert.Equal(new[] { "track 40", $"apply 40 combatCommitmentSetup.view.range=25 +Run -{m.Disable}" }, _game.Calls);
        // the order's fields (its aggro and guard distance) wait for its end, then his show
        _game.Fights.Remove(Him);
        _game.Calls.Clear();
        Steps(6);
        Assert.Equal(new[] { "apply 40 Enemy01BehaviorState.guardSetup.targetDistance=3,combatCommitmentSetup.gain.inRange.range=6" }, _game.Calls);
        // once each: a later order's layers go on top of his, and its stand-down drops only its own
        Fight(Him, VillagerCombatMode.Civilian, new VillagerFightOrder.Watch(new WorldPosition(0, 0, 0)));
        Steps(30);
        _game.Fights.Remove(Him);
        Steps(60);
        Assert.Single(_game.Calls, c => c.StartsWith("apply", StringComparison.Ordinal));
    }

    [Fact]
    public void The_fields_an_order_writes_are_the_ones_villager_combat_writes()
    {
        var combat = typeof(VillagerCombat).Assembly.GetType("Kiln.GameVillagerCombat", throwOnError: true)!;
        var written = combat.GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name is "GuardTarget" or "GuardStart" or "HomeRadius" or "Aggro" or "HealthScale")
            .Select(f => (string)f.GetRawConstantValue()!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(5, written.Length);
        Assert.Equal(written, VillagerMind.OrderPaths.Order(StringComparer.Ordinal).ToArray());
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
        var ask = new VillagerAttackAsk(_game.Fights[Him]);
        _game.Dist = 2;
        Assert.Equal(Jab, _game.Chooser!(ask)!.SequenceId);
        Assert.Equal(1, calls);
        next = "kick";
        _game.NowMs += 400;
        Assert.Equal(Jab, _game.Chooser!(ask)!.SequenceId);   // PickEvery 1 s: the same answer
        Assert.Equal(1, calls);
        _game.NowMs += 700;
        Assert.Null(_game.Chooser!(ask));                      // kick's cooldown: 0.7 s since his last attack
        _game.NowMs += 4000;
        _game.RollValue = 0.6;
        Assert.Null(_game.Chooser!(ask));                      // its chance
        _game.NowMs += 5000;
        _game.RollValue = 0.2;
        Assert.Equal(Kick, _game.Chooser!(ask)!.SequenceId);
        _game.Dist = 2.5;                                      // beyond kick's 2 m
        _game.NowMs += 5000;
        Assert.Null(_game.Chooser!(ask));
        next = "jab";
        _game.Dist = 0.5;                                      // inside jab's 1 m
        _game.NowMs += 5000;
        Assert.Null(_game.Chooser!(ask));
        next = "nothing";
        _game.NowMs += 5000;
        Assert.Null(_game.Chooser!(ask));
        Assert.Single(_game.Logs, l => l.Contains("\"nothing\"", StringComparison.Ordinal));
        next = null;
        _game.NowMs += 5000;
        Assert.Null(_game.Chooser!(ask));
        // another fighting villager: his brain's own
        Fight(Other, VillagerCombatMode.Fighting, target: Foe);
        Assert.Null(_game.Chooser!(new VillagerAttackAsk(_game.Fights[Other])));
        // the last mind with a picker goes: so does Kiln's chooser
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

    private sealed class Idle : NpcBrain
    {
        public override void Tick(NpcControl npc) { }
    }

    private sealed class FakeGame : IVillagerMindGame
    {
        public bool ServerNow { get; set; } = true;
        public bool WorldGone { get; set; }
        public long NowMs { get; set; } = 1000;
        public readonly HashSet<string> Dead = [];
        public readonly Dictionary<Guid, EntityId> Villagers = [];
        public readonly HashSet<EntityId> Bodies = [], Gone = [];
        public readonly Dictionary<EntityId, VillagerCombatSnapshot> Fights = [];
        public readonly List<string> Calls = [], Logs = [];
        public double RollValue;
        public double? Dist;
        public VillagerAttackChooser? Chooser;

        public bool Alive(VillagerMind m) => !Dead.Contains(m.Mod);
        public EntityId Find(Guid clone) => Villagers.TryGetValue(clone, out var e) ? e : default;
        public bool Exists(EntityId e) => !Gone.Contains(e);
        public bool HasBody(EntityId e) => Bodies.Contains(e);
        public VillagerCombatSnapshot? Fight(EntityId e) => Fights.GetValueOrDefault(e);
        public void Apply(VillagerMind m, EntityId e, IReadOnlyDictionary<string, string> values, bool features) =>
            Calls.Add($"apply {e.Value} {string.Join(",", values.Select(x => $"{x.Key}={x.Value}"))}" + (features ? $" +{m.Enable} -{m.Disable}" : ""));
        public void SetFaction(VillagerMind m, EntityId e, Faction? faction) => Calls.Add($"faction {e.Value} {faction?.ToString() ?? "-"}");
        public void PreferTarget(VillagerMind m, EntityId e, EntityId target, double seconds) =>
            Calls.Add($"target {e.Value} {target.Value} {seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        public void ReleaseTarget(VillagerMind m, EntityId e) => Calls.Add($"release {e.Value}");
        public void Clear(VillagerMind m, EntityId e) => Calls.Add($"clear {e.Value}");
        public void StartBrain(VillagerMind m, EntityId e) => Calls.Add($"brain+ {e.Value}");
        public void StopBrain(VillagerMind m, EntityId e) => Calls.Add($"brain- {e.Value}");
        public void Track(VillagerMind m, EntityId e) => Calls.Add($"track {e.Value}");
        public T As<T>(VillagerMind m, Func<T> code) => code();
        public double? Distance(EntityId a, EntityId b) => Dist;
        public double Roll() => RollValue;

        public IDisposable Choose(VillagerAttackChooser chooser)
        {
            Chooser = chooser;
            return new Off(() => Chooser = null);
        }

        public void Log(LogLevel level, string text) => Logs.Add(text);

        private sealed class Off(Action off) : IDisposable
        {
            public void Dispose() => off();
        }
    }
}
