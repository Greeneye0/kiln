// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryMigrationTests : ModsFixture
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADataPackMigrationFreezesTheRunningGenerationUntilExplicitRestart(bool packed)
    {
        void Change(string version, int? gate)
        {
            var json = new JsonObject
            {
                ["id"] = "first", ["version"] = version,
                ["apiVersion"] = gate is null ? "0.2" : "=" + LibraryManifest.FixtureApi,
            };
            if (gate is { } pinned) json["gate"] = pinned;
            var folder = WriteManifest("first", json.ToJsonString());
            if (!packed) return;
            File.Delete(folder + ".kiln");
            ZipFile.CreateFromDirectory(folder, folder + ".kiln");
            Directory.Delete(folder, true);
        }

        Change("1", null);
        WriteManifest("second", """{"id":"second","version":"1","apiVersion":"0.2"}""");
        var options = new ModManagerOptions { Libraries = LibraryTarget.Fixture };
        using (var manager = NewManager(new FakeHost(), options))
        {
            manager.LoadAll();
            Assert.Equal(0, manager.Find("first")!.ModContext.GateGeneration);
            Change("2", 0);
            Assert.True(manager.Reload("first", out var why), why);
            Assert.Equal(0, manager.Find("first")!.ModContext.GateGeneration);
            manager.UnloadAll("pinned restart");
        }
        using (var manager = NewManager(new FakeHost(), options))
        {
            manager.LoadAll();
            Assert.Equal(0, manager.Find("first")!.ModContext.GateGeneration);
            var original = manager.Find("first");
            Change("3", 1);
            Assert.False(manager.Reload("first", out var why));
            Assert.Contains("RestartRequired", why);
            Assert.Same(original, manager.Find("first"));
            Assert.Equal(0, original!.ModContext.GateGeneration);
            manager.UnloadAll("deliberate restart");
        }
        using var fresh = NewManager(new FakeHost(), options);
        fresh.LoadAll();
        Assert.Equal(1, fresh.Find("first")!.ModContext.GateGeneration);
        Assert.Equal(0, fresh.Find("second")!.ModContext.GateGeneration);
    }
}
