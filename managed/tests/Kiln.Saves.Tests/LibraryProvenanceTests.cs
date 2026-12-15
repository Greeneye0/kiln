// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class LibraryProvenanceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AProviderDoesNotHaveToBeInstalledToCarryUnresolvedEvidence(bool staged)
    {
        using var harness = new InstanceHarness(Guid.NewGuid().ToString());
        using var native = new FakeSavesTable();
        var save = Path.Combine(harness.Root, "savegame");
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = save;
        FakeSavesTable.Paths[SavesNative.PathWorldFile] = Path.Combine(save, "world0.ksd");
        FakeSavesTable.Paths[SavesNative.PathBackups] = Path.Combine(harness.Root, "backups");
        const string scope = "library/market/wallet";
        // An unknown schema and non-ASCII data must survive without a provider or a deserializer.
        const string opaque = """{"format":91, "future": ["é",0.40], "opaque":"AAH/"}""";
        var b = Store.GetBundleRaw(scope, "kiln:library");
        b.Keys["record"] = new WorldStore.Slot { Json = opaque };
        b.Keys["intent.sale-42"] = new WorldStore.Slot { Json = """{"payload":"opaque"}""" };
        harness.WriteCurrentWorld(41);
        harness.Save(41);
        if (staged) { harness.StageOnly(42); Written(); }
        harness.WriteCurrentWorld(42);
        var match = staged ? DataMatch.Staged : DataMatch.Older;
        Assert.Equal(match, harness.Restart(42, new FakeInstanceWorld(), tick: false));
        string? held = null;
        void Check()
        {
            var slots = Store.FindBundle(scope)!.Keys;
            Assert.True(slots.TryGetValue("quarantine", out var row), "recovery evidence was lost");
            Assert.Equal(opaque, slots["record"].Json);
            using var json = JsonDocument.Parse(row!.Json!);
            var info = json.RootElement;
            Assert.Equal(Store.WorldId, info.GetProperty("World").GetString());
            Assert.Equal(staged ? 42u : 41u, info.GetProperty("Revision").GetUInt32());
            Assert.Equal(42u, info.GetProperty("ExpectedRevision").GetUInt32());
            Assert.Equal(match.ToString(), info.GetProperty("Match").GetString());
            Assert.Equal("sale-42", Assert.Single(info.GetProperty("Operations").EnumerateArray()).GetString());
            Assert.Equal(64, info.GetProperty("Digest").GetString()!.Length);
            held ??= row.Json;
            Assert.Equal(held, row.Json);
        }
        Check();
        harness.WriteCurrentWorld(43);
        harness.Save(43);
        var copy = SavesBackups.Create("quarantine", 43, 1043, SaveReason.Request);
        var archive = Path.Combine(copy.Directory, "worlds", Store.WorldId!);
        var file = WorldStore.CommittedPath(archive, 43, 1043);
        using (var manifest = JsonDocument.Parse(File.ReadAllBytes(file)))
        {
            var entry = manifest.RootElement.GetProperty("bundles").GetProperty(scope);
            var sha = WorldStore.BlobHash(scope, System.Text.Json.Nodes.JsonNode.Parse(entry.GetRawText()));
            using var payload = JsonDocument.Parse(File.ReadAllBytes(WorldStore.BlobPath(archive, sha)));
            var keys = payload.RootElement.GetProperty("keys");
            Assert.Equal(opaque, keys.GetProperty("record").GetRawText());
            Assert.Equal(held, keys.GetProperty("quarantine").GetRawText());
        }
        Assert.Equal(DataMatch.Exact, harness.Restart(43, new FakeInstanceWorld(), tick: false));
        Check();
        for (uint gen = 44; gen <= 90; gen++)
        {
            harness.WriteCurrentWorld(gen);
            harness.Save(gen);
        }
        Assert.False(File.Exists(WorldStore.CommittedPath(harness.Root, 41, 1041)));
        Assert.Equal(DataMatch.Exact, harness.Restart(90, new FakeInstanceWorld(), tick: false));
        Check();
        Assert.Equal(43u, SavesBackups.StageRestore("quarantine").Revision);
        Assert.True(SavesBackups.CancelRestore());
    }
}
