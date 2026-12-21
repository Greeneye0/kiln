// SPDX-License-Identifier: MIT
// Kiln 1.0, contract section 5 ("every do has a get"): Abilities.HeldPrograms reads back what Abilities.HoldPrograms
// set: the union of every filter in force, each id once; empty = no filter.
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

[Collection("hold filters")]   // AbilitiesDispatch's filters are static
public sealed class HeldProgramsTests
{
    [Fact]
    public void HeldPrograms_reads_back_the_union_of_the_filters_in_force()
    {
        Assert.Empty(Abilities.HeldPrograms);   // no filter: every new instance is held while anyone subscribes

        var first = Abilities.HoldPrograms(0x10u, 0x20u);
        var second = Abilities.HoldPrograms(0x20u, 0x30u, 0x30u);
        try
        {
            Assert.Equal([0x10u, 0x20u, 0x30u], Abilities.HeldPrograms.Order());

            first.Dispose();
            Assert.Equal([0x20u, 0x30u], Abilities.HeldPrograms.Order());
            first.Dispose();   // twice: nothing more leaves
            Assert.Equal([0x20u, 0x30u], Abilities.HeldPrograms.Order());
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }
        Assert.Empty(Abilities.HeldPrograms);
    }

    [Fact]
    public void A_filter_without_ids_reads_as_no_filter_and_the_read_is_a_copy()
    {
        using (Abilities.HoldPrograms())
            Assert.Empty(Abilities.HeldPrograms);

        var ids = new[] { 0x7a120ee8u };
        using var hold = Abilities.HoldPrograms(ids);
        var read = Abilities.HeldPrograms;
        ids[0] = 1;   // the do copied its argument; the read does not change with it
        Assert.Equal([0x7a120ee8u], read);
        Assert.Equal([0x7a120ee8u], Abilities.HeldPrograms);
    }

    [Fact]
    public void A_mods_filters_leave_the_union_when_it_unloads()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<HoldProbeMod>(new ModManifest("held-programs-probe"));
        kiln.Boot();
        using var kilns = Abilities.HoldPrograms(0x55u);
        kiln.As(mod, () => Abilities.HoldPrograms(0x66u, 0x55u));
        Assert.Equal([0x55u, 0x66u], Abilities.HeldPrograms.Order());

        kiln.Unload(mod, checkCollected: false);
        Assert.Equal([0x55u], Abilities.HeldPrograms);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_holds_nothing()
    {
        var mod = new ModContext(new ModInfo("held-programs-late", "Late", "1.0.0", ""), new Logger(301), "") { Owner = 301 };
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try
        {
            using var live = Abilities.HoldPrograms(0x11u);
            Assert.Equal([0x11u], Abilities.HeldPrograms);
            mod.Retire();   // the unload: its filter leaves the union
            Assert.Empty(Abilities.HeldPrograms);

            // an await of the unloaded mod resumes after its unload: a filter added now would stay for good, narrowing
            // every mod's holds to its programs
            using var late = Abilities.HoldPrograms(0x22u);
            Assert.Empty(Abilities.HeldPrograms);
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
        Assert.Empty(Abilities.HeldPrograms);
    }
}

public sealed class HoldProbeMod : Mod
{
    public override void OnLoad() { }
}
