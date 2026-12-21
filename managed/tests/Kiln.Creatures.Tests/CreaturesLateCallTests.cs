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
