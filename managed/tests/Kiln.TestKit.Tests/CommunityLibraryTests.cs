// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.IO.Compression;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class CommunityLibraryTests
{
    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void OneQuoteConsumerCanUnsubscribeFromAnOrdinarySharedEvent(HarnessSide side)
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, Side = side });
        foreach (var project in new[] { "FirstQuote", "Ledger", "Shop", "Market" })
            kiln.LoadFolder(TestMods.Folder(project));
        kiln.Step(5);
        Assert.Equal(["First quote = 100 gold"], kiln.Lines("firstquote", "First quote ="));
        Assert.Equal(["Ledger saw 100 gold"], kiln.Lines("ledger", "Ledger saw"));
        Assert.Equal(["Shop quote = 100 gold"], kiln.Lines("shop", "Shop quote ="));
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void AuthorExercisesTheProductionLoaderOnlyAfterTheFakeWorldIsProven(HarnessSide side)
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions
        {
            CommunityLibraries = true, Side = side, WaitForWorldRunning = true,
        });
        foreach (var name in new[] { "Shop", "Loyalty", "Market", "Guild", "Ledger" })
            kiln.LoadFolder(TestMods.Folder(name));
        kiln.Step(2);
        Assert.True(kiln.HasLog("Shop cannot quote"));
        Assert.False(kiln.HasLog("Shop quote ="));
        kiln.ReportWorldRunning();
        kiln.Step();
        Assert.False(kiln.World.Loaded);
        Assert.False(kiln.HasLog("Shop quote ="));
        kiln.Step();
        Assert.True(kiln.World.Loaded);
        Assert.Single(kiln.FindLogs("Shop quote = 85 gold"));
        Assert.Single(kiln.FindLogs("Guild saw 85 gold"));
        Assert.Single(kiln.FindLogs("Ledger saw 85 gold"));
    }

    [Fact]
    public void AJoinedClientCanExerciseOnlyItsClientSample()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions
        {
            CommunityLibraries = true, Side = HarnessSide.JoinedClient,
        });
        kiln.LoadFolder(TestMods.Folder("Compass"));
        kiln.Step(3);
        Assert.True(kiln.HasLog("Compass 2 Success Client"));
        Assert.True(kiln.HasLog("Compass continuation from 2 Client"));
        Assert.False(kiln.HasLog("Success Authority"));
    }

    [Fact]
    public void ExistingHarnessDoesNotAccidentallyOptIn()
    {
        using var kiln = new KilnHarness();
        kiln.LoadFolder(TestMods.Folder("Market"));
        Assert.Throws<ModLoadException>(() => kiln.Step());
        Assert.False(kiln.HasLog("Shop quote ="));
    }

    [Fact]
    public void ARefusedPreflightStillExplainsTheFailedHandle()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true });
        var shop = kiln.LoadFolder(TestMods.Folder("Shop"));
        var failure = Assert.Throws<ModLoadException>(() => kiln.Step());
        Assert.Equal(ModState.Failed, shop.State);
        Assert.Contains("market", shop.Error);
        Assert.Contains("preflight", shop.Error);
        Assert.Contains(shop.Error!, failure.Message);
        Assert.False(kiln.HasLog("Shop quote ="));
    }

    [Fact]
    public void TheSamePackageCopyCanReloadWithoutChangingTheSource()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true });
        string MakePackage(string project)
        {
            var path = Path.Combine(kiln.KilnDirectory, $"test-{project}.kiln");
            if (Environment.GetEnvironmentVariable("KILN_LIBRARY_PACKAGES") is { Length: > 0 } dir)
                File.Copy(Assert.Single(Directory.GetFiles(dir, project.ToLowerInvariant() + "-*.kiln")), path);
            else
            {
                using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
                foreach (var file in new[] { project + ".dll", "kiln.mod.json" })
                    archive.CreateEntryFromFile(Path.Combine(TestMods.Folder(project), file), file);
            }
            return path;
        }
        var source = MakePackage("Market");
        var before = File.ReadAllBytes(source);
        var market = kiln.LoadLibraryPackage(source);
        kiln.LoadLibraryPackage(MakePackage("Shop"));
        Assert.Throws<InvalidOperationException>(() => kiln.LoadLibraryPackage(source));
        kiln.Step(2);
        Assert.Single(kiln.FindLogs("Shop quote = 100 gold"));
        Assert.Same(market, kiln.Reload(market));
        kiln.Step();
        Assert.Equal(2, kiln.FindLogs("Shop quote = 100 gold").Count);
        Assert.Equal(before, File.ReadAllBytes(source));
    }
}
