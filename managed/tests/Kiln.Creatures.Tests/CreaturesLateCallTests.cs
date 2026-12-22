// SPDX-License-Identifier: MIT
// Late calls into Kiln.Creatures (Kiln 1.0, the late-call plan's R2): its caller helper (Creatures.OwnerKey.Caller) and
// per-mod tracker (Creatures.Watch). A late call is code of a mod that already unloaded (its thread, a timer, an await) that
// still calls Kiln: it must change nothing, register nothing the next load of the same mod then cannot take, and subscribe
// nothing on the retired mod.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class CreaturesLateCallTests
{
    // a loaded mod has a native owner: with none, Kiln.Creatures takes its calls for no mod's ("call it from mod code")
    private static ulong _owner = 0x7300;
    private static ModContext TestMod(string id) =>
        new(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = Interlocked.Increment(ref _owner) };

    private static void As(ModContext mod, Action body)
    {
        var outer = ModContext.CurrentMod;
        var flow = ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try { body(); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(flow);
        }
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_binds_no_named_condition_or_action_the_next_load_then_cannot_take()
    {
        using var kiln = new KilnHarness();
        var old = TestMod("late-rules");
        // bound by name: a late binding of the dead instance (or of its own thread, as Kiln's) used to keep the name
        LateCalls.LateCall(old, () => Arsenals.Condition("late-rules:ready", _ => true));
        LateCalls.LateCall(old, () => Arsenals.Action("late-rules:shout", _ => { }));
        var next = TestMod("late-rules");
        As(next, () =>
        {
            Arsenals.Condition("late-rules:ready", _ => false);  // used to throw "already registered by late-rules"
            Arsenals.Action("late-rules:shout", _ => { });
        });
        next.Retire();
    }

    // Bound by name, a late condition or action kept its delegate, and with it the gone mod's code, for the process.
    [Fact]
    public void A_late_Condition_or_Action_keeps_nothing_of_the_mod()
    {
        using var kiln = new KilnHarness();
        Assert.True(LateCalls.Collected(LateCalls.FromModCode(() => TestMod("late-keeps"), typeof(RulesModCode), nameof(RulesModCode.Bind))));
    }

    /// <summary>Run as a gone mod's code, from a copy of this assembly in its load context.</summary>
    private static class RulesModCode
    {
        internal static void Bind()
        {
            Arsenals.Condition("late-keeps:ready", static _ => true);
            Arsenals.Action("late-keeps:shout", static _ => { });
        }
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_registers_no_variant()
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Enemy_Test_Base", TemplateKind.Creature, "Base");
        kiln.Step(2);
        var old = TestMod("late-variants");
        var variant = new CreatureVariant { Id = "late-variants:alpha", Base = "Enemy_Test_Base" };
        LateCalls.LateCall(old, () => _ = CreatureVariants.Register(variant), () => CreatureVariants.EntryOf("late-variants:alpha") is null);
        Assert.Null(CreatureVariants.EntryOf("late-variants:alpha"));
        // the next load of the same mod takes the id
        var next = TestMod("late-variants");
        IDisposable? held = null;
        As(next, () => held = CreatureVariants.Register(variant));
        Assert.NotNull(CreatureVariants.EntryOf("late-variants:alpha"));
        held!.Dispose();
        next.Retire();
    }

    // The retired instance's own call (Kiln running the mod's code as it unloads, the instance on the thread; review3 For R6
    // C3, C17): 0.2.0-dev.33.23 made these members' checks (a condition or action name another mod holds; a variant's id,
    // base and owner; a spawn rule's variant and chance) and then bound or added under the mod, whose owner is revoked after
    // its Retiring handlers. 1.0 makes the same checks, each throwing as there (none has a tick check: on a worker too), and
    // then binds and adds nothing (DECISIONS "Late calls R6", rule (b)).
    [Fact]
    public void The_retired_instances_names_variants_and_spawn_rules_get_33_23s_checks_and_throws_and_then_add_nothing()
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Enemy_Test_Base", TemplateKind.Creature, "Base");
        kiln.Step(2);
        var holder = TestMod("retired-holder");
        IDisposable? held = null;
        As(holder, () =>
        {
            Arsenals.Condition("retired-rules:held", _ => true);
            Arsenals.Action("retired-rules:held", _ => { });
            held = CreatureVariants.Register(new CreatureVariant { Id = "retired-rules:held", Base = "Enemy_Test_Base" });
        });
        var old = TestMod("retired-rules");
        Func<string>[] calls =
        [
            () => { Arsenals.Condition("retired-rules:held", _ => true); return "done"; },
            () => { Arsenals.Condition("retired-rules:free", _ => true); return "done"; },
            () => { Arsenals.Action("retired-rules:held", _ => { }); return "done"; },
            () => { Arsenals.Action("retired-rules:free", _ => { }); return "done"; },
            () => { _ = CreatureVariants.Register(new CreatureVariant { Id = "", Base = "Enemy_Test_Base" }); return "done"; },
            () => { _ = CreatureVariants.Register(new CreatureVariant { Id = "retired-rules:held", Base = "Enemy_Test_Base" }); return "done"; },
            () => { _ = CreatureVariants.Register(new CreatureVariant { Id = "retired-rules:alpha", Base = "Enemy_No_Such" }); return "done"; },
            () => { _ = CreatureVariants.Register(new CreatureVariant { Id = "retired-rules:alpha", Base = "Enemy_Test_Base" }); return "done"; },
            () => { _ = CreatureVariants.AddSpawnRule(new CreatureSpawnRule("Enemy_Test_Base", "retired-rules:none")); return "done"; },
            () => { _ = CreatureVariants.AddSpawnRule(new CreatureSpawnRule("Enemy_Test_Base", "retired-rules:held", Chance: 2)); return "done"; },
            () => { _ = CreatureVariants.AddSpawnRule(new CreatureSpawnRule("Enemy_Test_Base", "retired-rules:held")); return "done"; },
        ];
        var rules = (System.Collections.IList)typeof(CreatureVariants)
            .GetField("Rules", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var before = rules.Count;
        old.Retire();
        var onTick = kiln.Run(() => calls.Select(c => RetiredInstance.Try(() => RetiredInstance.Under(old, c))).ToList());
        var onWorker = calls.Select(c => RetiredInstance.Try(() => RetiredInstance.OnWorker(old, c))).ToList();
        string[] expected =
        [
            "InvalidOperationException: condition 'retired-rules:held' is already registered by retired-holder", "done",
            "InvalidOperationException: action 'retired-rules:held' is already registered by retired-holder", "done",
            "ArgumentException: a variant needs an id",
            "ArgumentException: variant id 'retired-rules:held' belongs to retired-holder",
            "ArgumentException: variant retired-rules:alpha: unknown base template 'Enemy_No_Such'", "done",
            "ArgumentException: spawn rule: unknown variant 'retired-rules:none'",
            "ArgumentException: spawn rule: chance must be 0..1", "done",
        ];
        Assert.Equal(expected, onTick);
        Assert.Equal(expected, onWorker);
        Assert.Null(CreatureVariants.EntryOf("retired-rules:alpha"));
        Assert.Equal(before, rules.Count);
        // the next load of the same mod takes the free names: the retired instance bound none of them
        var next = TestMod("retired-rules");
        As(next, () =>
        {
            Arsenals.Condition("retired-rules:free", _ => false);
            Arsenals.Action("retired-rules:free", _ => { });
        });
        next.Retire();
        held!.Dispose();
        holder.Retire();
    }

    // A late Creatures.ApplyJson (a late Content.Apply never gets here: Content refuses it before any section runs). Its late
    // key matched no caller, so the variants went under the named owner "mod:<id>", which nothing removes; a late revert took
    // that owner's layers. Each logs its own member once.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_applies_and_reverts_no_creature_pack()
    {
        using var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Enemy_Test_Base", TemplateKind.Creature, "Base");
        kiln.Step(2);
        // a pack of the same owner name that Kiln applied (no mod on the thread): a late revert must leave it
        kiln.Run(() => Assert.True(Creatures.ApplyJson("""{ "variants": [ { "id": "late-pack:kept", "base": "Enemy_Test_Base" } ] }""",
            "mod:late-pack", "kept.json").Ok));
        var old = TestMod("late-pack");
        (bool Added, bool Kept) State() => (CreatureVariants.EntryOf("late-pack:alpha") is not null, CreatureVariants.EntryOf("late-pack:kept") is not null);
        CreaturesPackReport? r = null;
        kiln.Run(() => LateCalls.LateCall(old,
            () => r = Creatures.ApplyJson("""{ "variants": [ { "id": "late-pack:alpha", "base": "Enemy_Test_Base" } ] }""", "mod:late-pack", "pack.json"),
            State, LateCallShapes.OnTick));
        Assert.NotNull(r);
        Assert.False(r.Ok);
        var removed = -1;
        kiln.Run(() => LateCalls.LateCall(old, () => removed = Creatures.RevertJson("mod:late-pack"), State, LateCallShapes.OnTick));
        Assert.Equal((0, (false, true)), (removed, State()));
        Assert.Equal(1, kiln.Run(() => Creatures.RevertJson("mod:late-pack")));
        Assert.Single(kiln.FindLogs("late-pack: Creatures.ApplyJson was called"));
        Assert.Single(kiln.FindLogs("late-pack: Creatures.RevertJson was called"));
        Assert.Empty(kiln.FindLogs("late-pack: Content.Apply was called"));
    }
}
