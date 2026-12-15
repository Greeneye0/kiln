// SPDX-License-Identifier: MIT
#if KILN_CURRENCY_FIXTURE
#pragma warning disable KILNX036
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Xunit;
using Prices = Kiln.Host.Tests.LibraryAppliedPrices.Prices;

namespace Kiln.Host.Tests;

public sealed class LibraryCurrencyTests : ModsFixture
{
    private const string Declaration = "registries/currencies.json";
    private static string Packages => Environment.GetEnvironmentVariable("KILN_MINT_PACKAGES")
        ?? throw new InvalidOperationException("Pack Mint and its dependencies first.");

    private (string File, byte[] Schema) InstallPackages(bool reverse)
    {
        var files = Directory.GetFiles(Packages, "*.kiln").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(7, files.Length);
        if (reverse) Array.Reverse(files);
        string? amber = null;
        foreach (var (file, index) in files.Select((path, n) => (path, n)))
        {
            var target = Path.Combine(ModsDir, $"{index}.kiln");
            File.Copy(file, target);
            if (Path.GetFileName(file).StartsWith("amber-", StringComparison.Ordinal)) amber = target;
        }
        var pack = ModCandidate.Read(amber!);
        Assert.Null(pack.Error);
        Assert.False(pack.Manifest!.HasCode);
        Assert.Equal(2, pack.Package!.Names.Count());
        return (amber!, pack.Package.ReadBytes(Declaration));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AColdJsonCurrencyGoesThroughMarketWithBothDiscounts(bool hosted)
    {
        var (_, bytes) = InstallPackages(hosted);
        var host = new FakeHost { ServerWorldThread = () => true };
        using var stage = new Prices(host, bytes, "amber", Declaration);
        using var manager = NewManager(host, new() { Side = hosted ? ManifestSide.Client : ManifestSide.Server,
            HostedServerMods = hosted, Libraries = LibraryAppliedPrices.Target, Numbers = stage.Reader });
        manager.PreparePackageFiles();
        manager.LoadAll();
        if (hosted)
        {
            Assert.Empty(manager.Mods);
            Assert.Equal(7, manager.StartHosting().Count);
        }
        Assert.True(manager.Mods.Count == 7, host.Dump());
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "first");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Mint Shop estimated 103 gold for 30 amber coins"), host.Dump());
        Assert.True(host.Has("Guild saw 103 gold"), host.Dump());
        Assert.True(host.Has("Shop quote = 85 gold"), host.Dump());
        Assert.False(host.Has("Mint quoted"));
        manager.Pre(Tick(2), []);
        Assert.Single(host.Lines, s => s.Contains("Mint quoted 103 gold at 4 per coin"));
        var refusal = manager.Execute(ModOperation.Reload, "amber");
        Assert.False(refusal.Ok);
        Assert.Contains("RestartRequired", refusal.Message);
        // Lose the stage before the second confirmation. Even if the next stage
        // has the same source and value it cannot revive the old watch.
        Prices.price_close();
        using var replacement = new Prices(host, bytes, "amber", Declaration);
        manager.Pre(Tick(40), []);
        manager.Pre(Tick(80), []);
        Assert.Single(host.Lines, s => s.Contains("Mint quoted"));
        Assert.True(host.Has("Mint Shop Unavailable"), host.Dump());
        Assert.All(manager.Mods, mod => Assert.Equal(0, mod.Faults));
        manager.UnloadAll("done");
    }

    [Fact]
    public void WithdrawingLoyaltyLeavesBothProvidersAndTheGuildRuleIntact()
    {
        var (_, bytes) = InstallPackages(false);
        var host = new FakeHost();
        using var stage = new Prices(host, bytes, "amber", Declaration);
        using var manager = NewManager(host, new() { Libraries = LibraryAppliedPrices.Target, Numbers = stage.Reader });
        manager.PreparePackageFiles();
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "first");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Mint Shop estimated 103 gold"), host.Dump());
        Assert.True(host.Has("Shop quote = 85 gold"), host.Dump());
        var active = manager.Mods.Where(m => m.Id != "loyalty").ToDictionary(m => m.Id, m => m.Owner);
        Assert.Equal(6, active.Count);
        var removal = manager.Execute(ModOperation.Unload, "loyalty");
        Assert.True(removal.Ok, removal.Message);
        Assert.Equal(6, manager.Mods.Count);
        Assert.All(manager.Mods, m => Assert.Equal(active[m.Id], m.Owner));
        manager.Pre(Tick(2), []);
        Assert.True(host.Has("Mint Shop estimated 115 gold"), host.Dump());
        Assert.True(host.Has("Guild saw 115 gold"), host.Dump());
        Assert.True(host.Has("Shop quote = 95 gold"), host.Dump());
        manager.UnloadAll("done");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void SelectedDataOnlySourceCannotTurnIntoCodeDuringBoot(bool samePath, bool afterMenu)
    {
        var (file, bytes) = InstallPackages(false);
        var host = new FakeHost();
        using var stage = new Prices(host, bytes, "amber", Declaration);
        using var manager = NewManager(host, new() { Libraries = LibraryAppliedPrices.Target, Numbers = stage.Reader,
            Side = afterMenu ? ManifestSide.Client : ManifestSide.Server, HostedServerMods = afterMenu });
        manager.PreparePackageFiles();
        if (afterMenu) manager.LoadAll();
        File.Delete(file);
        var folder = Install("Hello", "alternate");
        WriteManifest("alternate", """
            {"id":"amber","version":"1.0.0","apiVersion":"0.1","side":"server","entryAssembly":"Hello.dll"}
            """);
        if (samePath)
        {
            ZipFile.CreateFromDirectory(folder, file);
            Directory.Delete(folder, true);
        }
        if (afterMenu) manager.StartHosting();
        else manager.LoadAll();
        Assert.DoesNotContain(manager.Mods, mod => mod.Id == "amber");
        Assert.True(host.Has("amber changed from a JSON-only data pack"), host.Dump());
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "first");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Shop quote = 85 gold"), host.Dump());
        Assert.False(host.Has("Mint Shop estimated"));
        manager.UnloadAll("done");
    }

    [Theory]
    [InlineData("stage")]
    [InlineData("repacked")]
    [InlineData("moved")]
    [InlineData("extra")]
    [InlineData("loose")]
    public void AChangedSourceCannotSatisfyThePinEvenWhenThePriceIsTheSame(string change)
    {
        var (file, bytes) = InstallPackages(false);
        if (change == "stage") bytes = [.. bytes, 32];
        if (change == "extra")
        {
            using var zip = ZipFile.Open(file, ZipArchiveMode.Update);
            using var extra = zip.CreateEntry("payload.bin").Open();
            extra.WriteByte(1);
        }
        if (change == "loose")
        {
            ZipFile.ExtractToDirectory(file, Path.Combine(ModsDir, "amber"));
            File.Delete(file);
        }
        var host = new FakeHost();
        var state = Path.Combine(LogsDir, "mods.json");
        using var stage = new Prices(host, bytes, "amber", Declaration);
        using var manager = NewManager(host, new() { Libraries = LibraryAppliedPrices.Target, Numbers = stage.Reader, ModsJsonFile = state });
        manager.PreparePackageFiles();
        if (change == "repacked")
        {
            var manifest = ModCandidate.Read(file).Package!.ReadText(Manifest.FileName);
            using var zip = ZipFile.Open(file, ZipArchiveMode.Update);
            zip.GetEntry(Manifest.FileName)!.Delete();
            using var output = zip.CreateEntry(Manifest.FileName).Open();
            output.Write(Encoding.UTF8.GetBytes(manifest.Replace("1.0.0", "1.0.1")));
        }
        if (change == "moved") File.Move(file, Path.Combine(ModsDir, "moved.kiln"));
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "first");
        manager.Pre(Tick(1), []);
        manager.Pre(Tick(40), []);
        Assert.True(host.Has("Shop quote = 85 gold"), host.Dump());
        Assert.False(host.Has("Mint Shop estimated"));
        Assert.False(host.Has("Mint quoted"));
        using var doc = JsonDocument.Parse(File.ReadAllText(state));
        foreach (var package in new[] { "mint", "mint-shop" })
        {
            var fact = doc.RootElement.GetProperty("mods").EnumerateArray().Single(row => row.GetProperty("id").GetString() == package)
                .GetProperty("library").GetProperty("members").EnumerateArray().Single(row => row.GetProperty("id").GetString() == "mint:api.quote");
            Assert.Equal("Unavailable", fact.GetProperty("status").GetString());
            Assert.Equal("dataPack", fact.GetProperty("conflictField").GetString());
            Assert.Equal("amber", fact.GetProperty("chain").EnumerateArray().Last().GetString());
            Assert.Contains("amber", fact.GetProperty("remedy").GetString());
        }
        if (change == "repacked") LibraryIntegrationTests.ExportReport(state, "repacked", Packages);
        manager.UnloadAll("done");
    }
}
#endif
