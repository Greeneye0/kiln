// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibrarySelectionTests : ModsFixture
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OnlyTheResolvedSourceCanAuthorGameStart(bool packed, bool reverse)
    {
        string Add(string folder, bool rejected)
        {
            var json = new JsonObject
            {
                ["id"] = "market", ["name"] = "Market", ["version"] = rejected ? "1" : "2",
                ["apiVersion"] = rejected ? "999" : "0.2", ["gate"] = rejected ? 1 : 0,
                ["entryAssembly"] = "Author.dll",
                ["entryType"] = (rejected ? typeof(RegistryFaultingAuthor) : typeof(RegistryStartupAuthor)).FullName,
            };
            var dir = WriteManifest(folder, json.ToJsonString());
            File.Copy(typeof(RegistryStartupAuthor).Assembly.Location, Path.Combine(dir, "Author.dll"));
            if (!packed) return dir;
            ZipFile.CreateFromDirectory(dir, dir + ".kiln");
            Directory.Delete(dir, true);
            return dir + ".kiln";
        }
        Add(reverse ? "b" : "a", true);
        var selected = Add(reverse ? "a" : "b", false);
        using var native = new FakeRegistry { Phase = 0 };
        using var manager = NewManager(native.Host);
        manager.PreparePackageFiles();
        for (var i = 0; i < 2; i++)
        {
            var candidate = Assert.Single(manager.RegistryCandidates());
            Assert.Equal("2", candidate.Manifest.Version);
            Assert.DoesNotContain("market", manager.GateMods());
            var inputs = manager.RegistryInputs(new HashSet<string> { "market" });
            Assert.Equal(manager.RegistryInputs(new HashSet<string> { "market" }, [candidate])["market"], inputs["market"]);
            var path = ModFilesIndex.PathFor(Path.Combine(Root, "state"), Environment.ProcessId);
            using var index = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(selected, Assert.Single(index.RootElement.GetProperty("mods").EnumerateArray()).GetProperty("source").GetString());
        }
        manager.PrepareRegistry(100);
        native.FireStage(RegistryPhase.Alter);
        Assert.Equal(1, native.Submits);
        Assert.False(native.Host.Has("registry startup fixture fault"), native.Host.Dump());
        native.Phase = 4;
        manager.LoadAll();
        Assert.Equal(selected, manager.Find("market")?.Directory);
    }

    [Fact]
    public void IdenticalBytesInAnotherFolderOrRoleCannotBorrowTheCachedPlan()
    {
        const string json = """{"id":"market","version":"1","apiVersion":"0.2","side":"both"}""";
        var folder = WriteManifest("a", json);
        var users = new HashSet<string> { "market" };
        using var manager = NewManager(new FakeHost());
        var original = manager.RegistryInputs(users)["market"];
        Assert.Equal(original, manager.RegistryInputs(users)["market"]);
        Directory.Move(folder, Path.Combine(ModsDir, "b"));
        var moved = manager.RegistryInputs(users)["market"];
        Assert.NotEqual(original, moved);
        using var client = NewManager(new FakeHost(), new ModManagerOptions { Side = ManifestSide.Client });
        Assert.NotEqual(moved, client.RegistryInputs(users)["market"]);
    }
}
