// SPDX-License-Identifier: MIT
// Kiln 1.0, contract section 5 ("every do has a get"): Replication.Remaps reads back the calling mod's RemapItems
// selectors still in force, in call order, on the test kit's kiln.repl.net. Another mod's, Kiln's own rule and the calls
// made outside a mod are not a mod's; a disposed handle and an unloaded mod leave it.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace ReplicationTests;

public sealed class RemapsReadTests
{
    private sealed class RemapMod : Mod;

    [Fact]
    public void Remaps_reads_back_the_calling_mods_selectors_in_force()
    {
        using var kiln = new KilnHarness();
        var a = kiln.Load<RemapMod>(new ModManifest("remaps-a"));
        var b = kiln.Load<RemapMod>(new ModManifest("remaps-b"));
        kiln.Step(2);
        Assert.Empty(kiln.As(a, Replication.Remaps));   // nothing set yet

        var first = kiln.As(a, () => Replication.RemapItems(Peers.Vanilla));
        using var second = kiln.As(a, () => Replication.RemapItems(Peers.LackingContent));
        using var third = kiln.As(a, () => Replication.RemapItems(Peers.Vanilla));
        using var others = kiln.As(b, () => Replication.RemapItems(Peers.All));
        using var kilns = kiln.Run(() => Replication.RemapItems(Peers.All));

        var read = kiln.As(a, Replication.Remaps);
        Assert.Equal(3, read.Count);   // in call order, the same selector twice
        Assert.Same(Peers.Vanilla, read[0]);
        Assert.Same(Peers.LackingContent, read[1]);
        Assert.Same(Peers.Vanilla, read[2]);
        Assert.Equal(["vanilla peers", "peers lacking the server's content", "vanilla peers"], read.Select(p => p.Description));
        Assert.Same(Peers.All, Assert.Single(kiln.As(b, Replication.Remaps)));   // each mod reads its own
        Assert.Same(Peers.All, Assert.Single(kiln.Run(Replication.Remaps)));     // code outside a mod: the calls made there

        first.Dispose();
        first.Dispose();
        read = kiln.As(a, Replication.Remaps);
        Assert.Equal(2, read.Count);
        Assert.Same(Peers.LackingContent, read[0]);
        Assert.Same(Peers.Vanilla, read[1]);
    }

    [Fact]
    public void An_unloaded_mods_remaps_go_and_the_read_wants_the_tick_thread()
    {
        using var kiln = new KilnHarness();
        var a = kiln.Load<RemapMod>(new ModManifest("remaps-unload"));
        kiln.Step(2);
        kiln.As(a, () => Replication.RemapItems(Peers.Vanilla));
        var context = kiln.As(a, () => ModContext.CurrentMod);
        Assert.Single(kiln.As(a, Replication.Remaps));
        Assert.Single(ItemRemap.SelectorsOf(context));

        kiln.Unload(a, checkCollected: false);
        Assert.Empty(ItemRemap.SelectorsOf(context));
        Assert.Empty(kiln.Run(Replication.Remaps));

        var e = Assert.Throws<InvalidOperationException>(() => Replication.Remaps());
        Assert.Contains("Replication.Remaps", e.Message);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_remaps_nothing()
    {
        using var kiln = new KilnHarness();
        var a = kiln.Load<RemapMod>(new ModManifest("remaps-late"));
        kiln.Step(2);
        var gone = kiln.As(a, () => ModContext.CurrentMod)!;
        kiln.Unload(a, checkCollected: false);

        // an await of the unloaded mod resumes on the tick thread: CurrentMod is still that mod. Its Retiring ran already,
        // so a selector it added would stay in force for good
        var (handle, read) = kiln.Run(() =>
        {
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = gone;
            try
            {
                return (Replication.RemapItems(Peers.All), Replication.Remaps());
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        });
        Assert.Empty(read);
        Assert.Empty(ItemRemap.SelectorsOf(gone));   // nothing in force
        handle.Dispose();                             // its handle stops nothing, and does not throw
        Assert.Empty(kiln.Run(Replication.Remaps));
    }
}
