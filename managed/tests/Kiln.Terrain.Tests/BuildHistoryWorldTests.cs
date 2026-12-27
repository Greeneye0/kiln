// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// The undo journal lasts one session: it was never cleared when the world ended, so a host who left world A and loaded
// world B in the same process could /build undo A's edit in B, writing A's cells and props into B's terrain.
[Collection(nameof(BuildGuardTests))]
public sealed class BuildHistoryWorldTests : IDisposable
{
    private const int B = FakeBuildTable.Block;

    public void Dispose() => FakeBuildTable.PatchRows(false);

    [Fact]
    public void An_edit_of_the_last_world_is_neither_listed_nor_undone_in_the_next()
    {
        const string owner = "player:96200";
        var box = new CellBox(8 * B, 13 * B, 8 * B, B, B, B);
        FakeBuildTable.Use();
        FakeBuildTable.PatchRows(false);
        using (var first = Started())
        {
            first.Run(() => Build.Write(box, Enumerable.Repeat(Voxel.Of(6), B * B * B).ToArray(), new BuildOptions { Actor = new EntityId(96200) }));
            Assert.Single(first.Run(() => Build.History(owner)));
            first.Stop();
        }
        // the next server of this process (a host that loaded another world): the same game process, Kiln's statics kept
        using var next = Started();
        Assert.Empty(next.Run(() => Build.History(owner)));
        Assert.Null(next.Run(() => Build.Undo(owner)).Result);
    }

    private static KilnHarness Started()
    {
        var kiln = new KilnHarness();
        kiln.Capabilities.Override("build.read", true);
        kiln.Capabilities.Override("build.write", true);
        kiln.Step(2);
        FakeBuildTable.Reset();
        return kiln;
    }
}
