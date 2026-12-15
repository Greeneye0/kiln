// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    private static void Change(string package, Action<JsonObject> edit)
    {
        using var zip = ZipFile.Open(package, ZipArchiveMode.Update);
        var file = zip.GetEntry(Manifest.FileName)!;
        JsonObject manifest;
        using (var stream = file.Open()) manifest = JsonNode.Parse(stream)!.AsObject();
        edit(manifest);
        file.Delete();
        using var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open());
        writer.Write(manifest.ToJsonString());
    }

    [Theory]
    [InlineData("major")]
    [InlineData("pin")]
    [InlineData("extra")]
    [InlineData("generation")]
    [InlineData("floor")]
    public void StaticUpdateRefusalLeavesTheRunningClosureAndUserExtrasIntact(string kind)
    {
        var market = Sample("Market", true);
        Sample("Shop", true);
        Sample("Ledger", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.Equal(3, manager.Mods.Count);
        var original = manager.Mods.ToDictionary(m => m.Id, m => m.Owner);
        if (kind == "extra")
        {
            // Installed after activation. The preview must still check the user's additional edge.
            var extra = Sample("Shop", true, "extra");
            Change(extra, m => { m["id"] = "extra"; m["dependencies"]!["market"] = "=2.3.1"; });
        }
        Change(market, m =>
        {
            m["version"] = kind == "major" ? "3.0.0" : "2.3.2";
            if (kind == "pin") m["libraries"]!["provides"]![0]!["units"] = "silverMinor";
            if (kind == "generation") m["gate"] = 0;
            if (kind == "floor") m["apiVersion"] = "=0.2.63";
        });
        Assert.False(manager.Reload("market", out var why), host.Dump());
        Assert.False(string.IsNullOrWhiteSpace(why));
        Assert.Empty(host.Revoked);
        Assert.Equal(original, manager.Mods.ToDictionary(m => m.Id, m => m.Owner));
        Assert.Equal("2.3.1", manager.Find("market")!.Manifest.Version);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Shop quote = 100 gold"), host.Dump());
    }

    [Fact]
    public void AFailedLateSetupRestoresAllOldPackagesIncludingBoundOptionalsUnderFreshGenerations()
    {
        var market = Sample("Market", true);
        Sample("Shop", true);
        Sample("Ledger", true);
        var final = Sample("LateFailure", true);
        Sample("Travel", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.True(manager.Mods.Count == 5, host.Dump());
        var before = manager.Mods.ToDictionary(m => m.Id, m => (m.Owner, m.PackageHash));
        var staged = new List<bool>();
        host.OnLine = line =>
        {
            if (line.Contains("Final participant staging"))
                staged.Add(manager.Mods.Any(m => m.Id != "travel" && m.Library!.Ready));
        };
        Change(market, m => m["version"] = "2.3.2");
        Change(final, m => m["version"] = "1.0.1");
        Assert.False(manager.Reload("market", out var why));
        host.OnLine = null;
        Assert.Contains("restored", why);
        Assert.DoesNotContain("fixture-private-user-data", host.Dump());
        Assert.Equal(new[] { false, false }, staged);
        Assert.Equal(before.Count, manager.Mods.Count);
        foreach (var mod in manager.Mods)
        {
            Assert.Equal(before[mod.Id].PackageHash, mod.PackageHash);
            Assert.Equal(mod.Id == "travel", before[mod.Id].Owner == mod.Owner);
            Assert.True(mod.Library!.Ready);
        }
        manager.LibraryWorldChanged(LibraryRole.Authority, 2, "test-world");
        manager.Pre(Tick(2), []);
        Assert.Single(host.Lines, line => line.Contains("Final participant observed 100"));
        Assert.Single(host.Lines, line => line.Contains("Ledger saw 100 gold"));
    }

    [Fact]
    public void LiveUnloadPreservesRequiredConsumersAndLetsAnOptionalBaseContinue()
    {
        Sample("Market", true);
        Sample("Shop", true);
        Sample("Ledger", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var ledger = manager.Find("ledger")!;
        var refusal = manager.Execute(ModOperation.Unload, "market");
        Assert.False(refusal.Ok);
        Assert.Contains("shop", refusal.Message);
        Assert.Empty(host.Revoked);
        Assert.True(manager.Execute(ModOperation.Unload, "shop").Ok);
        Assert.True(manager.Execute(ModOperation.Unload, "market").Ok);
        Assert.Same(ledger, Assert.Single(manager.Mods));
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Ledger tick active"));
    }

    [Fact]
    public void FolderUpdateWithoutRetainedFilesRequiresRestartBeforeRevocation()
    {
        Sample("Market", false);
        Sample("Shop", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.False(manager.Reload("market", out var why));
        Assert.Contains("RestartRequired", why);
        Assert.Empty(host.Revoked);
        Assert.Equal(2, manager.Mods.Count);
    }

    [Fact]
    public void PatchUpdateKeepsTheOriginalConsumerAndDoesNotRetainCollectibleOwners()
    {
        var market = Sample("Market", true);
        var shop = Sample("Shop", true);
        var hash = SHA256.HashData(File.ReadAllBytes(shop));
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        var stale = RetainedContext(manager);
        Replace(manager, market);
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(shop)));
        Assert.Equal("2.3.4", manager.Find("market")!.Manifest.Version);
        Assert.Equal(3, host.Lines.Count(l => l.Contains("Shop quote = 100 gold")));
        Assert.True(manager.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
        GC.KeepAlive(stale); // consumers may retain retired context objects
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModContext RetainedContext(ModManager manager) => manager.Find("market")!.ModContext;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Replace(ModManager manager, string market)
    {
        for (var i = 2; i <= 4; ++i)
        {
            Change(market, m => m["version"] = $"2.3.{i}");
            Assert.True(manager.Reload("market", out var why), why);
            manager.Pre(Tick((ulong)i), []);
        }
    }
}
