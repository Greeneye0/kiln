// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Terrain.Apply in a new world (no id before its first save) waits for that save to write its witness. A wait of a world
// that ended before that save stayed subscribed until its mod unloaded: every later save ran it, and each held its
// backend and plan list, one more for every such world.
[Collection(nameof(BuildGuardTests))]
public sealed class TerrainSaveWaitTests
{
    [Fact]
    public void A_final_save_still_counts_and_ends_both_subscriptions()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        var mod = kit.Load<TerrainFixture>(new ModManifest("terrain-save-final"));
        kit.Step(2);
        int Waits() => Events.HandlersOf(typeof(WorldSavedEvent)).Length + Events.HandlersOf(typeof(ServerStartingEvent)).Length;
        var before = kit.Run(Waits);
        var ran = 0;
        kit.As(mod, () => { new BuildTerrainBackend(mod.Context).AfterNextSave((_, _) => ran++); return 0; });
        // A stopping dedicated server saves once more after this event. A hosted world that closes ("world-stopping") has
        // already saved, and Kiln reports no save of it afterwards.
        kit.Run(() => Events.Post(new ServerStoppingEvent(2, "SIGINT")));
        kit.World.Save();
        Assert.Equal(1, ran);
        Assert.Equal(before, kit.Run(Waits));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_save_wait_of_a_world_that_ended_before_its_first_save_is_not_kept(bool nextWorldSaves)
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        var mod = kit.Load<TerrainFixture>(new ModManifest("terrain-save-wait"));
        kit.Step(2);
        int Waits() => Events.HandlersOf(typeof(WorldSavedEvent)).Length;
        var before = kit.Run(Waits);
        var ran = 0;
        kit.As(mod, () => { new BuildTerrainBackend(mod.Context).AfterNextSave((_, _) => ran++); return 0; });
        Assert.Equal(before + 1, kit.Run(Waits));

        // the world ends before its first save and the next one runs (one server at a time in this process)
        kit.Run(() => { var phase = Lifecycle.Phase; Lifecycle.Phase = ServerPhase.Booting; Lifecycle.Phase = phase; return 0; });
        if (nextWorldSaves) kit.World.Save();
        else kit.Run(() => Events.Post(new ServerStartingEvent(1)));

        Assert.Equal(0, ran);
        Assert.Equal(before, kit.Run(Waits));
    }
}
