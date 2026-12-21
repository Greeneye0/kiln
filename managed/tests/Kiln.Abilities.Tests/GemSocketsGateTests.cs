// SPDX-License-Identifier: MIT
// G11b: Gems.AllowSockets as the Gate's front-end of kiln:gemSockets. A mod built for the Gate (ModContext.GateGeneration 1, set
// by Kiln.Host from the start's composition) writes its layer of the registry; an older mod's call, and Kiln's own, keep their
// own allowance and rolls (their numbers stay what they were).
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class GemSocketsGateTests
{
    private static ModContext Mod(int generation)
    {
        var m = HostAccess.CreateContext(new ModInfo("gate-sockets", "gate-sockets", "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());
        m.GateGeneration = generation;
        return m;
    }

    [Fact]
    public void OnlyAModBuiltForTheGateGoesToTheRegistry()
    {
        Assert.True(Gems.UsesRegistry(Mod(1)));
        Assert.False(Gems.UsesRegistry(Mod(0)));  // an older mod: its own path, unchanged
        Assert.False(Gems.UsesRegistry(null));    // Kiln's own call (no mod on the thread)
    }

    [Fact]
    public void AnOlderModsCallKeepsItsOwnAllowance()
    {
        var mod = Mod(0);
        var was = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try
        {
            Gems.AllowSockets(GemSocketKinds.Rings);
            Assert.Equal(GemSocketKinds.Rings, Gems.SocketKinds & GemSocketKinds.Rings);
            Gems.AllowSockets(GemSocketKinds.None);
            Assert.Equal(GemSocketKinds.None, Gems.SocketKinds & GemSocketKinds.Rings);
        }
        finally { ModContext.CurrentMod = was; }
    }

    // A late call (Kiln 1.0): code of a mod that already unloaded (its thread, a timer, an await; or its retired instance)
    // allows nothing, not even as Kiln's own (an allowance and rolls no unload would ever take back), subscribes no cleanup on
    // the retired mod, and answers both sides off with "the mod has unloaded"
    [Fact]
    public void A_late_call_allows_nothing_and_says_the_mod_has_unloaded()
    {
        var answers = new List<GemSocketsSetup>();
        LateCalls.LateCall(Mod(0), () => { var r = Gems.AllowSockets(GemSocketKinds.Rings, 0.5); lock (answers) answers.Add(r); },
            () => Gems.SocketKinds, refused: static _ => false);
        Assert.Equal(3, answers.Count);
        Assert.All(answers, r => Assert.Equal(new GemSocketsSetup(GemSocketKinds.Rings, false, "the mod has unloaded", false, "the mod has unloaded"), r));
    }

    // The retired instance's own call (Kiln running its code as it unloads) of a mod built for the Gate goes where it went
    // before 1.0, not to the late answer: the server part to the registry path (where Registries answer a retired mod: their
    // RegistryContextException before 1.0) or to kiln.items' WhyOff, the client part to the forge lists (which refuse it:
    // "the mod is unloading"). Which of those this process has depends on the tests before it (the kit's kiln.items and
    // kiln.ui.values stay cached), so the test checks what holds in each: it allows nothing, and neither side answers the
    // late "the mod has unloaded". With no mod on its thread the same mod's call is late.
    [Fact]
    public void A_gate_mods_retired_instance_keeps_its_answer_from_before_1_0()
    {
        var mod = Mod(1);
        var answers = new List<GemSocketsSetup>();
        void Call() { var r = Gems.AllowSockets(GemSocketKinds.Rings, 0.5); lock (answers) answers.Add(r); }
#pragma warning disable KILNX031  // RegistryContextException (experimental): Registries' refusal of a retired mod before 1.0
        LateCalls.LateCall(mod, Call, () => Gems.SocketKinds, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker,
            refused: static e => e is RegistryContextException);
#pragma warning restore KILNX031
        Assert.All(answers, r =>
        {
            Assert.Equal((GemSocketKinds.Rings, false, false), (r.Kinds, r.Server, r.ForgeLists));
            Assert.NotEqual("the mod has unloaded", r.ServerReason);
            Assert.NotEqual("the mod has unloaded", r.ForgeReason);
        });
        answers.Clear();
        LateCalls.LateCall(mod, Call, () => Gems.SocketKinds, LateCallShapes.NullUnderFlow, refused: static _ => false);
        Assert.Equal(new GemSocketsSetup(GemSocketKinds.Rings, false, "the mod has unloaded", false, "the mod has unloaded"), Assert.Single(answers));
    }
}
