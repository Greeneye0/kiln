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
    [Fact]
    public void ProcessWideContentCannotHaveDifferentMenuAndHostedOwners()
    {
        WriteManifest("a", """{"id":"x","version":"1","apiVersion":"0.2","side":"server"}""");
        WriteManifest("b", """{"id":"x","version":"2","apiVersion":"0.2","side":"client"}""");
        WriteManifest("shop", """{"id":"shop","version":"1","apiVersion":"0.2","side":"both","dependencies":{"x":"*"}}""");
        var safe = WriteManifest("safe", """{"id":"safe","version":"1","apiVersion":"0.2","side":"both"}""");
        var host = new FakeHost();
        using var manager = NewManager(host, new ModManagerOptions { Side = ManifestSide.Client, HostedServerMods = true });
        manager.PreparePackageFiles();
        var roles = manager.ResolveBootRoles(manager.BootCandidates(), out var reasons);
        Assert.Equal(safe, Assert.Single(roles).Key);
        Assert.Contains(reasons.Values, r => r.Contains("different sources"));
        Assert.Equal(safe, Assert.Single(manager.RegistryCandidates()).Directory);
        manager.LoadAll();
        for (var i = 0; i < 2; i++)
        {
            Assert.Empty(manager.StartHosting());
            Assert.Equal("safe", Assert.Single(manager.Mods).Id);
            manager.StopHosting("end");
        }
        Assert.True(host.Has("different sources"), host.Dump());
    }

    [Fact]
    public void ReloadDoesNotRejoinTheRejectedFolderById()
    {
        WriteManifest("a", """{"id":"x","version":"1","apiVersion":"999"}""");
        var good = WriteManifest("b", """{"id":"x","version":"2","apiVersion":"0.2"}""");
        using var manager = NewManager(new FakeHost());
        manager.LoadAll();
        Assert.Equal(good, manager.Find("x")?.Directory);
        Assert.True(manager.Reload("x", out var why), why);
        Assert.Equal(good, manager.Find("x")?.Directory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnavailableFolderCannotBeDiscoveredIndependentlyByNativeReaders(bool broken)
    {
        var folder = Install("Market", "market");
        if (broken) File.Delete(Path.Combine(folder, "Market.dll"));
        using var manager = NewManager(new FakeHost());
        manager.PreparePackageFiles();
        var path = ModFilesIndex.PathFor(Path.Combine(Root, "state"), Environment.ProcessId);
        using var index = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Empty(index.RootElement.GetProperty("mods").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangingTheSelectedImageAfterPreflightCannotRunTheNewAuthor(bool packed)
    {
        var folder = Install("Market", "market");
        void Pack()
        {
            if (!packed) return;
            File.Delete(folder + ".kiln");
            ZipFile.CreateFromDirectory(folder, folder + ".kiln");
            Directory.Delete(folder, true);
        }
        Pack();
        var host = new FakeHost();
        using var manager = NewManager(host, new ModManagerOptions { Libraries = LibraryTarget.Fixture });
        manager.PreparePackageFiles();
        if (packed) Install("Market", "market");
        var path = Path.Combine(folder, Manifest.FileName);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        manifest["version"] = "2.3.9";
        File.WriteAllText(path, manifest.ToJsonString());
        Pack();
        manager.LoadAll();
        Assert.DoesNotContain(manager.Mods, m => m.Manifest.Version == "2.3.9");
        if (manager.Mods.Count == 0) Assert.True(host.Has("changed since preflight"), host.Dump());
        var index = ModFilesIndex.PathFor(Path.Combine(Root, "state"), Environment.ProcessId);
        using var rows = JsonDocument.Parse(File.ReadAllText(index));
        Assert.Empty(rows.RootElement.GetProperty("mods").EnumerateArray());
    }

    [Fact]
    public void RemovedWinnerCannotPromoteAPreviouslyRejectedCopyAfterPreflight()
    {
        var original = Install("Market", "a");
        Install("Market", "b");
        using var manager = NewManager(new FakeHost(), new ModManagerOptions { Libraries = LibraryTarget.Fixture });
        manager.PreparePackageFiles();
        Directory.Delete(original, true);
        Assert.Empty(manager.RegistryCandidates());
        manager.LoadAll();
        Assert.Empty(manager.Mods);
    }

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
