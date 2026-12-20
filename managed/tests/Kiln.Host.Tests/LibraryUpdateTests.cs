// SPDX-License-Identifier: MIT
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

    [Theory]
    [InlineData(null)]
    [InlineData("mod late-failure: OnLoad failed")]
    [InlineData("library activation failed for")]
    [InlineData("The previous packages were restored")]
    public void AFailedLateSetupRestoresAllOldPackagesIncludingBoundOptionalsUnderFreshGenerations(string? failAt)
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
        var events = new List<ModReloadedEvent>();
        using var observer = Events.On<ModReloadedEvent>(events.Add);
        int errors = 0;
        host.OnLine = line =>
        {
            if (line.Contains("Final participant staging"))
                staged.Add(manager.Mods.Any(m => m.Id != "travel" && m.Library!.Ready));
            if (failAt != null && errors == 0 && line.Contains(failAt))
            {
                errors++;
                throw new IOException("status sink unavailable");
            }
        };
        Change(market, m => m["version"] = "2.3.2");
        Change(final, m => m["version"] = "1.0.1");
        string why;
        try { Assert.False(manager.Reload("market", out why)); }
        finally { host.OnLine = null; }
        Assert.Equal(failAt == null ? 0 : 1, errors);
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
        var outcome = Assert.Single(events);
        Assert.Equal(("market", "2.3.1", false), (outcome.Id, outcome.Version, outcome.Ok));
        Assert.Contains("restored", Assert.Single(manager.Records, r => r.Key == "market").Error);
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

    private void SwapMarket(string market, string project, string version)
    {
        if (Environment.GetEnvironmentVariable("KILN_LIBRARY_PACKAGES") is { Length: > 0 } dir &&
            File.Exists(Path.Combine(dir, "updates", $"market-{version}.kiln")))
            File.Copy(Path.Combine(dir, "updates", $"market-{version}.kiln"), market, overwrite: true);
        else
        {
            var from = Install(project, "staged");
            File.Delete(market);
            ZipFile.CreateFromDirectory(from, market);
            Directory.Delete(from, true);
        }
        Assert.Equal(version, ModCandidate.Read(market).Manifest!.Version);
    }

    [Fact]
    public void OriginalShopAcceptsAnIndependentAdditionAndRejectsASelfConsistentUnitsBreak()
    {
        var market = Sample("Market", true);
        var shop = Sample("Shop", true);
        var hash = SHA256.HashData(File.ReadAllBytes(shop));
        Sample("Guild", true);
        Sample("Loyalty", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        SwapMarket(market, "MarketNext", "2.4.0");
        Assert.True(manager.Reload("market", out var why), why);
        var marketNext = manager.Find("market")!;
        Assert.True(marketNext.Manifest.Libraries!.Provides.ContainsKey("market:api.accepts"));
        SwapMarket(market, "ChangedQuote", "2.4.1");
        Assert.False(manager.Reload("market", out why));
        Assert.Contains("market:api.quote", why);
        Assert.Contains("units", why);
        Assert.Same(marketNext, manager.Find("market"));
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Shop quote = 85 gold"), host.Dump());
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(shop)));
    }

#if KILN_LIBRARY_ACCEPTANCE
    [Theory]
    [InlineData("OnLoad")]
    [InlineData("OnUnload")]
    public void RejectAsyncVoidLifecycleBeforeOwnerCreationAndKeepTheActiveProvider(string phase)
    {
        var source = Path.Combine(Environment.GetEnvironmentVariable("KILN_LIBRARY_PACKAGES")!, "rejected", phase);
        string bad = Path.Combine(ModsDir, "async.kiln");
        ZipFile.CreateFromDirectory(source, bad);
        Assert.Contains(phase + " must complete synchronously", ModCandidate.Read(source).Error);
        Assert.Contains(phase + " must complete synchronously", ModCandidate.Read(bad).Error);
        Sample("Market", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Equal("market", Assert.Single(manager.Mods).Id);
        Assert.True(host.Has(phase + " must complete synchronously"), host.Dump());
        Assert.DoesNotContain("mod:clr-optional", host.OwnerIds.Values);
        manager.UnloadAll("done");
    }

    [Fact]
    public void TheOptionalClrGetterInAMethodBodyIsRefusedEvenWithTheProviderInstalled()
    {
        var packages = Environment.GetEnvironmentVariable("KILN_LIBRARY_PACKAGES")!;
        var source = Path.Combine(packages, "rejected");
        var controls = Path.Combine(packages, "controls");
        var bad = Directory.CreateDirectory(Path.Combine(ModsDir, "clr-optional")).FullName;
        foreach (var name in new[] { Manifest.FileName, "ClrOptional.dll" })
            File.Copy(Path.Combine(source, name), Path.Combine(bad, name));
        var provider = Assert.Single(Directory.EnumerateFiles(controls, "sample-lib-*.kiln"));
        var folder = Path.Combine(ModsDir, "sample-lib");
        ZipFile.ExtractToDirectory(provider, folder);
        Assert.True(File.Exists(Path.Combine(folder, "SampleLib.Api.dll")));
        Assert.Equal("=" + LibraryManifest.FixtureApi, ModCandidate.Read(folder).Manifest!.ApiVersion);
        Sample("Market", true);
        var options = new ModManagerOptions { Libraries = LibraryTarget.Fixture, KilnVersion = "0.2.62" };
        foreach (var packed in new[] { false, true })
        {
            if (packed)
            {
                ZipFile.CreateFromDirectory(bad, bad + ".kiln");
                Directory.Delete(bad, true);
            }
            var candidate = ModCandidate.Read(packed ? bad + ".kiln" : bad);
            Assert.Contains("cannot reference CLR assembly SampleLib.Api", candidate.Error);
            var host = new FakeHost();
            using var manager = NewManager(host, options);
            manager.PreparePackageFiles();
            manager.LoadAll();
            Assert.True(manager.Find("sample-lib") is not null, host.Dump());
            Assert.True(manager.Find("market") is not null, host.Dump());
            Assert.Null(manager.Find("clr-optional"));
            Assert.DoesNotContain("mod:clr-optional", host.OwnerIds.Values);
            manager.UnloadAll("done");
        }
        // The same manifest, optional dependencies and provider exports must
        // succeed when only the method body with the CLR reference is absent.
        var clean = Assert.Single(Directory.EnumerateFiles(controls, "clr-optional-*.kiln"));
        File.Copy(clean, bad + ".kiln", overwrite: true);
        var accepted = new FakeHost();
        using var control = NewManager(accepted, options);
        control.PreparePackageFiles();
        control.LoadAll();
        foreach (var id in new[] { "sample-lib", "market", "clr-optional" })
            Assert.True(control.Find(id) is not null, accepted.Dump());
        control.UnloadAll("done");
    }
#endif

    [Fact]
    public void AConsumerPackageGoneFromDiskLeavesAndTheProviderUpdateGoesIn()
    {
        var market = Sample("Market", true);
        var shop = Sample("Shop", true);
        Sample("Ledger", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.Equal(3, manager.Mods.Count);
        File.Delete(shop);
        Change(market, m => m["version"] = "2.3.2");
        var r = manager.ReloadCore("market");
        Assert.True(r.Ok, r.Message + "\n" + host.Dump());
        Assert.EndsWith("; shop stays unloaded: its files are gone from disk", r.Message);
        Assert.Equal("2.3.2", manager.Find("market")!.Manifest.Version);
        Assert.Null(manager.Find("shop"));
        Assert.Null(Kiln.Mods.Get("shop"));
        Assert.NotNull(manager.Find("ledger"));
    }

    // The update fails in a participant's OnLoad: the others go back to what ran, and the removed one is not waited for.
    [Fact]
    public void AFailedActivationRestoresTheRestWithoutAConsumerGoneFromDisk()
    {
        var market = Sample("Market", true);
        var shop = Sample("Shop", true);
        Sample("Ledger", true);
        var final = Sample("LateFailure", true);
        Change(final, m => m["dependencies"]!.AsObject().Remove("shop"));
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.True(manager.Mods.Count == 4, host.Dump());
        var events = new List<ModReloadedEvent>();
        using var observer = Events.On<ModReloadedEvent>(events.Add);
        File.Delete(shop);
        Change(market, m => m["version"] = "2.3.2");
        Change(final, m => m["version"] = "1.0.1");
        var r = manager.ReloadCore("market");
        Assert.False(r.Ok, r.Message);
        Assert.Contains("The previous packages were restored", r.Message);
        Assert.EndsWith("; shop stays unloaded: its files are gone from disk", r.Message);
        Assert.Equal(["late-failure 1.0.0", "ledger 1.0.0", "market 2.3.1"],
            manager.Mods.Select(m => $"{m.Id} {m.Manifest.Version}").Order());
        Assert.All(manager.Mods, m => Assert.True(m.Library!.Ready));
        manager.Pre(Tick(1), []);
        var told = Assert.Single(events);
        Assert.False(told.Ok);
        Assert.DoesNotContain("shop", told.Cascade);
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
