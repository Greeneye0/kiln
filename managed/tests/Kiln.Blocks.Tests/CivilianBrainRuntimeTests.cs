// SPDX-License-Identifier: MIT
#if KILN_PRODUCT_FIXTURE
using Kiln.TestKit;
using Xunit;

namespace Kiln.BlockTests;

/// <summary>NpcRuntime with a villager's brain, on the test kit's kiln.creature_control.</summary>
public sealed class CivilianBrainRuntimeTests
{
    private sealed class Throws : NpcBrain
    {
        public int Starts, Ticks, Stops;
        public override void Start(NpcControl npc) => Starts++;
        public override void Tick(NpcControl npc)
        {
            if (++Ticks == 3) throw new InvalidOperationException("his brain is confused");
        }
        public override void Stop(NpcControl npc) => Stops++;
    }

    private static NpcCreature Mara(Func<NpcBrain> brain) =>
        new() { Mod = "village", Name = "mara", Variant = "village:mara", Template = "test", Owner = Creatures.OwnerKey.Named("blocks:village:npc:mara"), Brain = brain, NoRules = true };

    private static void With(Action<KilnHarness, EntityId> test)
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Base_NPC_Townfolk", TemplateKind.Creature, "Townfolk");
        kiln.Step();  // the first step loads the mods and starts the world: before it nothing can be spawned
        var made =kiln.Run(() => Spawn.Entity("Base_NPC_Townfolk", new WorldPosition(20, 0, 20)));
        kiln.Step();
        test(kiln, made.Result);
    }

    [Fact]
    public void One_that_throws_is_let_go_once_and_whoever_runs_him_is_told() => With((kiln, e) =>
    {
        var brain = new Throws();
        var mara = Mara(() => brain);
        var (mine, told) = (true, 0);
        kiln.Run(() => NpcRuntime.Spawned(mara, e, () => mine, () => true, () => told++));
        Assert.True(kiln.Run(() => NpcRuntime.Driving(mara, e)));
        Assert.False(kiln.Run(() => NpcRuntime.Driving(Mara(() => brain), e)));  // another definition's
        Assert.Equal(0, brain.Starts);                                         // the lease is not active yet
        for (var i = 0; i < 12; i++)
        {
            kiln.Step();
            kiln.Run(() => NpcRuntime.OnTick(1));
        }
        Assert.Equal((1, 3, 1), (brain.Starts, brain.Ticks, brain.Stops));
        Assert.Equal(1, told);
        Assert.False(kiln.Run(() => NpcRuntime.Driving(mara, e)));
        Assert.Single(kiln.FindLogs("his brain is confused"));
        kiln.Step(10);
        Assert.False(kiln.CreatureControl.IsControlled(e));  // the game's steering has him again
    });

    [Fact]
    public void One_that_cannot_be_made_is_told_too() => With((kiln, e) =>
    {
        var told = 0;
        kiln.Run(() => NpcRuntime.Spawned(Mara(() => throw new InvalidOperationException("no brain today")), e, () => true, () => true, () => told++));
        Assert.Equal(1, told);
        Assert.Empty(kiln.CreatureControl.Calls);
    });

    [Fact]
    public void A_lease_refused_again_and_again_is_logged_once() => With((kiln, e) =>
    {
        var mara = Mara(() => new Throws());
        kiln.Capabilities.Override("creature_control", false, "switched off by a test");
        kiln.Step();
        for (var i = 0; i < 5; i++)
        {
            kiln.Run(() => NpcRuntime.Spawned(mara, e, () => true, () => true));
            Assert.False(kiln.Run(() => NpcRuntime.Driving(mara, e)));
            kiln.Step();
        }
        // the row's own sentence, or the service's refusal when it answers first: either names it
        var said = Assert.Single(kiln.FindLogs("movement lease refused")).Text;
        Assert.Contains("creature_control", said, StringComparison.Ordinal);
        Assert.Contains("keeping the game in control", said, StringComparison.Ordinal);
    });

    private sealed class Counts : NpcBrain
    {
        public int Starts, Ticks, Stops;
        public override void Start(NpcControl npc) => Starts++;
        public override void Tick(NpcControl npc) => Ticks++;
        public override void Stop(NpcControl npc) => Stops++;
    }

    [Fact]
    public void A_mod_unloaded_lets_its_brains_go_and_its_next_load_drives_the_same_body_again() => With((kiln, e) =>
    {
        var old = new Counts();
        var mara = Mara(() => old);
        kiln.Run(() => NpcRuntime.Spawned(mara, e));
        Assert.True(kiln.Run(() => NpcRuntime.Driving(mara, e)));
        kiln.Run(() => NpcRuntime.Forget("village"));
        Assert.False(kiln.Run(() => NpcRuntime.Driving(mara, e)));  // the unloaded mod's brain is let go, no Stop into its code
        Assert.Equal(0, old.Stops);
        var next = new Counts();
        var reloaded = Mara(() => next);
        try
        {
            kiln.Run(() => NpcRuntime.Spawned(reloaded, e));
            Assert.True(kiln.Run(() => NpcRuntime.Driving(reloaded, e)));
            Assert.Equal(1, next.Starts);
            kiln.Step(6);
            Assert.True(kiln.CreatureControl.IsControlled(e));
        }
        finally
        {
            kiln.Run(() => NpcRuntime.Forget("village"));
            kiln.Step(10); // finish both releases in this world
        }
        Assert.False(kiln.CreatureControl.IsControlled(e));
        Assert.Equal(0, next.Stops);
    });

    // An ordinary brain without a movement lease: Kiln itself switches the game's AI off for the body.
    private static void WithoutALease(Action<KilnHarness, EntityId, List<(string Owner, bool On)>> test) => With((kiln, e) =>
    {
        var before = NpcInput.AiSwitch;
        var said = new List<(string, bool)>();
        NpcInput.AiSwitch = (body, owner, on) => { if (body == e) said.Add((owner.Name, on)); };
        try
        {
            kiln.Capabilities.Override("creature_control", false, "switched off by a test");
            kiln.Step();
            test(kiln, e, said);
        }
        finally
        {
            kiln.Run(() => NpcRuntime.Forget("village"));
            NpcInput.AiSwitch = before;
        }
    });

    [Fact]
    public void A_creature_without_a_lease_has_the_games_AI_again_once_its_mod_is_unloaded() => WithoutALease((kiln, e, said) =>
    {
        var mara = Mara(() => new Counts());
        kiln.Run(() => NpcRuntime.Spawned(mara, e));
        Assert.True(kiln.Run(() => NpcRuntime.Driving(mara, e)));
        Assert.Equal([("blocks:village:npc:mara", false)], said);
        kiln.Run(() => NpcRuntime.Forget("another"));
        Assert.Single(said);
        kiln.Run(() => NpcRuntime.Forget("village"));
        Assert.Equal([("blocks:village:npc:mara", false), ("blocks:village:npc:mara", true)], said);
        kiln.Run(() => NpcRuntime.Forget("village"));
        Assert.Equal(2, said.Count);  // once
        // its next load drives the body as before
        kiln.Run(() => NpcRuntime.Spawned(Mara(() => new Counts()), e));
        Assert.Equal(("blocks:village:npc:mara", false), said[^1]);
        Assert.Equal(3, said.Count);
    });

    [Fact]
    public void A_creature_without_a_lease_whose_brain_threw_has_the_games_AI_again() => WithoutALease((kiln, e, said) =>
    {
        var brain = new Throws();
        var mara = Mara(() => brain);
        kiln.Run(() => NpcRuntime.Spawned(mara, e));
        for (var i = 0; i < 5; i++) kiln.Run(() => NpcRuntime.OnTick(1));
        Assert.Equal((3, 1), (brain.Ticks, brain.Stops));
        Assert.False(kiln.Run(() => NpcRuntime.Driving(mara, e)));
        Assert.Equal([("blocks:village:npc:mara", false), ("blocks:village:npc:mara", true)], said);
    });

    [Fact]
    public void A_creature_with_a_lease_gets_its_AI_from_the_broker_alone() => With((kiln, e) =>
    {
        var before = NpcInput.AiSwitch;
        var said = 0;
        NpcInput.AiSwitch = (_, _, _) => said++;
        try
        {
            var mara = Mara(() => new Counts());
            kiln.Run(() => NpcRuntime.Spawned(mara, e));
            kiln.Step(6);
            Assert.True(kiln.CreatureControl.IsControlled(e));
            kiln.Run(() => NpcRuntime.Forget("village"));
            kiln.Step(10);
            Assert.False(kiln.CreatureControl.IsControlled(e));
            Assert.Equal(0, said);
        }
        finally { NpcInput.AiSwitch = before; }
    });

    [Fact]
    public void Leaving_a_hosted_world_forgets_the_movement_lease_of_an_ordinary_brain() => With((kiln, e) =>
    {
        var mara = Mara(() => new Counts());
        kiln.Run(() => NpcRuntime.Spawned(mara, e));
        Assert.True(NpcInput.Leases.ContainsKey(e.Value));
        var before = (NpcServerSide.IsClient, NpcServerSide.ServerRunning);
        try
        {
            NpcServerSide.IsClient = () => true;
            NpcServerSide.ServerRunning = () => false;
            kiln.Run(() => NpcRuntime.OnTick(1));
            Assert.False(NpcInput.Leases.ContainsKey(e.Value));
            Assert.False(NpcInput.Leased.ContainsKey(e.Value));
        }
        finally
        {
            (NpcServerSide.IsClient, NpcServerSide.ServerRunning) = before;
            // The fake broker still runs. Retire the body in this harness.
            kiln.Run(() => Spawn.Destroy(e));
            kiln.Step(10);
        }
    });

    [Fact]
    public void An_effect_of_his_says_he_has_no_rules()
    {
        var e = Assert.Throws<KeyNotFoundException>(() => NpcRuntime.RunEffect(Mara(() => new Throws()), "burst", new EntityId(40), default));
        Assert.Contains("Abilities.RunImpact", e.Message, StringComparison.Ordinal);
        Assert.Contains("add combat", e.Message, StringComparison.Ordinal);
    }
}
#endif
