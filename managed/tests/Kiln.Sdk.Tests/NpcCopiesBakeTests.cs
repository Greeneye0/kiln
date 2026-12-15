// SPDX-License-Identifier: MIT
using Kiln.Sdk.Bake;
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
        var owner = harness.Load<Owner>(new ModManifest(mod) { Side = ModSide.Both }.Set("clients", "mod"));
        harness.Step();
        Assert.True(owner.IsLoaded, owner.Error);
        NpcCopies group = null!;
        harness.As(owner, () =>
        {
            group = Quests.DefineNpcCopies("dock", template, 3);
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
                var cloneName = (string)row["clone"]!["name"]!;
                Assert.NotEmpty(cloneName);
                Assert.True(cloneName.Length <= 128);
                Assert.Null(row["roster"]);
                Assert.Null(row["place"]);
            }
            Assert.Throws<ArgumentException>(() => Quests.DefineNpcCopies("dock", template, 4));
            Assert.Throws<ArgumentException>(() => Quests.DefineNpcCopies("with:colon", template, 1));
            Assert.Throws<ArgumentException>(() => Quests.DefineNpcCopies("bad-ws", " " + template, 1));
            Assert.Throws<ArgumentException>(() => Quests.DefineNpcCopies("self", NativeIds.Derive(mod, "npc", "self_copy_0").ToString(), 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => Quests.DefineNpcCopies("bad", template, 0));
            // A separate clone NPC sharing one of the target slot's derived GUIDs must be rejected before partial registration.
            Quests.DefineNpc(new QuestNpcDefinition
            {
                Id = "custom_clone",
                Template = template,
                Clone = true,
                CloneGuid = NativeIds.Derive(mod, "npc", "collide_copy_1"),
            });
            Assert.Throws<ArgumentException>(() => Quests.DefineNpcCopies("collide", template, 2));
            Assert.DoesNotContain(Quests.NpcDefinitions, n => n.Id == "collide_copy_0");
            Assert.Equal(4, NativeExport.Document(mod, out _)!["npcs"]!.AsObject().Count);

            Quests.BindNpc($"{mod}:dock_copy_0", new EntityId(42001));
            Assert.Equal(new EntityId(42001), Dialogues.BoundEntity($"{mod}:dock_copy_0"));
            var unbaked = group.Spawn(1, default, 2);
            Assert.False(unbaked.Ok);
            Assert.Contains("quests/generated/copies-test.json", unbaked.Reason);
        });
        Assert.Throws<InvalidOperationException>(() => group.Spawn(1, default, 2));
        harness.Unload(owner);
        harness.Run(() =>
        {
            Assert.Null(NativeExport.Document(mod, out _));
            Assert.Throws<InvalidOperationException>(() => group.List());
            Assert.Throws<InvalidOperationException>(() => group.Remove(0));
            Assert.False(group.Spawn(1, default, 2).Ok);
            Assert.Equal(EntityId.None, Dialogues.BoundEntity($"{mod}:dock_copy_0"));
        });
    }

    [Fact]
    public void ALocalQuestExportCannotSubstituteForMatchingSlotsInTheShippedPack()
    {
        const string mod = "copies-shipped", template = "NPC_Workshop_Fisher_Trader";
        using var harness = new KilnHarness(new KilnHarnessOptions { ThrowOnModFault = true });
        var owner = harness.Load<Owner>(new ModManifest(mod) { Side = ModSide.Both }.Set("clients", "mod"));
        harness.Step();
        Assert.True(owner.IsLoaded, owner.Error);
        harness.As(owner, () =>
        {
            Quests.DefineNpcCopies("dock", template, 2);
            var context = QuestsInternals.CurrentMod!;
            var definitions = NpcCopies.Definitions(mod, "dock", template, 2);
            var doc = Baker.QuestsDocument(mod)!;
            var path = Path.Combine(owner.Folder, Baker.QuestsFile(mod));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Assert.NotNull(NpcCopies.LiveWorld.PackIssue(context, definitions));
            File.WriteAllText(path, NativeExport.Serialize(doc));
            Assert.Null(NpcCopies.LiveWorld.PackIssue(context, definitions));
            Assert.NotNull(NpcCopies.LiveWorld.PackIssue(context, NpcCopies.Definitions(mod, "dock", template, 3)));

            var second = doc["npcs"]!["dock_copy_1"]!;
            second["template"] = "NPC_Other";
            File.WriteAllText(path, NativeExport.Serialize(doc));
            Assert.Contains("dock_copy_1", NpcCopies.LiveWorld.PackIssue(context, definitions));
            second["template"] = template;
            second["clone"]!["guid"] = definitions[0].CloneGuid.ToString();
            File.WriteAllText(path, NativeExport.Serialize(doc));
            Assert.NotNull(NpcCopies.LiveWorld.PackIssue(context, definitions));
            File.WriteAllText(path, "{broken");
            Assert.NotNull(NpcCopies.LiveWorld.PackIssue(context, definitions));
        });
    }

    [Fact]
    public void LiveLookupAndRemovalUseTheCloneGuidEvenWithAStaleBinding()
    {
        const string mod = "copies-entities", source = "NPC_Workshop_Fisher_Trader";
        using var harness = new KilnHarness(new KilnHarnessOptions { ThrowOnModFault = true });
        var owner = harness.Load<Owner>(new ModManifest(mod) { Side = ModSide.Both }.Set("clients", "mod"));
        harness.Step();
        Assert.True(owner.IsLoaded, owner.Error);
        var original = harness.Spawned.AddTemplate(source, TemplateKind.Npc);
        var defs = NpcCopies.Definitions(mod, "dock", source, 1);
        var def = defs[0];
        var id = harness.Spawned.AddTemplate(def.CloneName!, TemplateKind.Npc, id: def.CloneGuid!.Value);
        var slot = new NpcCopies.Slot(def.FullId, id, def.CloneName!);
        var home = new WorldPosition(35, 66, 11);
        harness.As(owner, () =>
        {
            Quests.DefineNpcCopies("dock", source, 1);
            var world = new NpcCopies.LiveWorld(QuestsInternals.CurrentMod!, defs);
            var fisher = Spawn.TryEntity(original, new WorldPosition(10, 20, 30)).Entity.Id;
            Assert.False(fisher.IsNone);
            Quests.BindNpc(def.FullId, fisher);
            Assert.Null(QuestPlaces.NpcPosition(def.Id, mod));
            Assert.False(world.Remove(slot, fisher));
            var copy = Spawn.TryEntity(id, home).Entity.Id;
            Assert.False(copy.IsNone);
            Assert.Equal(home, QuestPlaces.NpcPosition(def.Id, mod));
            Assert.Equal(copy, world.Find(id, false)!.Value.Item1);
            Quests.BindNpc(def.FullId, copy);
            var duplicate = Spawn.TryEntity(id, home).Entity.Id;
            Assert.False(duplicate.IsNone);
            Assert.Throws<InvalidOperationException>(() => world.Find(id, false));
            Assert.True(Spawn.Destroy(duplicate));
            Assert.True(world.Remove(slot, copy));
            Assert.True(Spawn.Exists(fisher));
            Assert.Null(world.Find(id, false));
            Assert.Equal(EntityId.None, Dialogues.BoundEntity(def.FullId));
        });
    }

    [Fact]
    public void LiveWorldRequiresBothSideAndExplicitModClients()
    {
        using var harness = new KilnHarness(new KilnHarnessOptions { ThrowOnModFault = true });
        var serverOnly = harness.Load<Owner>(new ModManifest("copies-server-only") { Side = ModSide.Server });
        var serverWithClients = harness.Load<Owner>(new ModManifest("copies-server-clients") { Side = ModSide.Server }.Set("clients", "mod"));
        var bothNoClients = harness.Load<Owner>(new ModManifest("copies-both-no-clients") { Side = ModSide.Both });
        var bothKilnClients = harness.Load<Owner>(new ModManifest("copies-both-kiln") { Side = ModSide.Both }.Set("clients", "kiln"));
        var bothModClients = harness.Load<Owner>(new ModManifest("copies-both-mod") { Side = ModSide.Both }.Set("clients", "mod"));
        harness.Step();

        foreach (var bad in new[] { serverOnly, serverWithClients, bothNoClients, bothKilnClients })
        {
            Assert.True(bad.IsLoaded, bad.Error);
            harness.As(bad, () =>
            {
                var issue = NpcCopies.LiveWorld.ClientSyncIssue(QuestsInternals.CurrentMod!);
                Assert.NotNull(issue);
                Assert.Contains("\"side\": \"both\"", issue);
                Assert.Contains("\"clients\": \"mod\"", issue);
            });
        }

        Assert.True(bothModClients.IsLoaded, bothModClients.Error);
        harness.As(bothModClients, () => Assert.Null(NpcCopies.LiveWorld.ClientSyncIssue(QuestsInternals.CurrentMod!)));
    }
}
