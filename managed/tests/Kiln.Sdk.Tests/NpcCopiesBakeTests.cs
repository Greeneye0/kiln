// SPDX-License-Identifier: MIT
using Kiln.TestKit;
using Xunit;

namespace Kiln.SdkTests;

[Collection("bake")]
public sealed class NpcCopiesBakeTests
{
    public sealed class Owner : Mod { }

    [Fact]
    public void ModExportsARealQuestClonePerSlotAndNeverPlacesAnUnbakedSource()
    {
        const string mod = "copies-test", template = "NPC_Workshop_Fisher_Trader";
        using var harness = new KilnHarness(new KilnHarnessOptions { ThrowOnModFault = true });
        var owner = harness.Load<Owner>(new ModManifest(mod));
        harness.Step();
        Assert.True(owner.IsLoaded, owner.Error);
        harness.As(owner, () =>
        {
            var group = Quests.DefineNpcCopies("dock", template, 3);
            Assert.Equal("copies-test:dock", group.Id);
            var doc = NativeExport.Document(mod, out _)!;
            var npcs = doc["npcs"]!.AsObject();
            Assert.Equal(3, npcs.Count);
            for (int i = 0; i < 3; ++i)
            {
                var key = $"dock_copy_{i}";
                var row = npcs[key]!;
                Assert.Equal(template, (string?)row["template"]);
                Assert.Equal(NativeIds.Derive(mod, "npc", key), Guid.Parse((string)row["clone"]!["guid"]!));
                Assert.NotEmpty((string)row["clone"]!["name"]!);
                Assert.Null(row["roster"]);
                Assert.Null(row["place"]);
            }
            Assert.Throws<ArgumentException>(() => Quests.DefineNpcCopies("dock", template, 4));
            Assert.Throws<ArgumentException>(() => Quests.DefineNpcCopies("with:colon", template, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => Quests.DefineNpcCopies("bad", template, 0));
            Assert.Equal(doc.ToJsonString(), NativeExport.Document(mod, out _)!.ToJsonString());
            Assert.False(group.Spawn(1, default, 2).Ok);
        });
        harness.Unload(owner);
        harness.Run(() => Assert.Null(NativeExport.Document(mod, out _)));
    }
}
