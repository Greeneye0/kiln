// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.IO.Compression;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class CommunityLibraryTests
{
    [Theory]
    [InlineData(HarnessSide.DedicatedServer, "cold")]
    [InlineData(HarnessSide.HostingClient, "cold")]
    [InlineData(HarnessSide.DedicatedServer, "late")]
    [InlineData(HarnessSide.HostingClient, "late")]
    [InlineData(HarnessSide.DedicatedServer, "update")]
    [InlineData(HarnessSide.HostingClient, "update")]
    public void AFailedArchiveHandleFollowsTheSelectedRecovery(HarnessSide side, string scenario)
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, FixtureLibraries = true, Side = side });
        var shopPath = MakePackage(kiln, "Shop");
        var marketPath = MakePackage(kiln, "Market");
        var source = File.ReadAllBytes(marketPath);
        ModHandle? market = null;
        if (scenario == "update")
        {
            // Simulate the old package in a disposable copy. Shop already
            // requires ^2.3 and the original Market supplies 2.3.1.
            var old = Path.Combine(kiln.KilnDirectory, "old-market.kiln");
            File.Copy(marketPath, old);
            using (var package = ZipFile.Open(old, ZipArchiveMode.Update))
            {
                var file = package.GetEntry("kiln.mod.json")!;
                JsonObject manifest;
                using (var input = file.Open()) manifest = JsonNode.Parse(input)!.AsObject();
                manifest["version"] = "2.2.9";
                file.Delete();
                using var output = new StreamWriter(package.CreateEntry("kiln.mod.json").Open());
                output.Write(manifest.ToJsonString());
            }
            market = kiln.LoadLibraryPackage(old);
        }
        ModHandle shop;
        if (scenario == "cold")
        {
            shop = kiln.LoadLibraryPackage(shopPath);
            Assert.Throws<ModLoadException>(() => kiln.Step());
            Assert.Contains("preflight", shop.Error);
        }
        else
        {
            kiln.Step(3);
            Assert.Throws<ModLoadException>(() => kiln.LoadLibraryPackage(shopPath));
            shop = kiln.Mod("shop");
        }
        Assert.Equal(ModState.Failed, shop.State);
        Assert.Contains("market", shop.Error);
        Assert.Empty(kiln.FindLogs("Shop quote", "shop"));
        if (market is null)
            market = kiln.LoadLibraryPackage(marketPath);
        else
        {
            File.Copy(marketPath, market.Folder, overwrite: true);
            Assert.Same(market, kiln.Reload(market));
        }
        if (scenario == "cold")
        {
            // An initial preflight refusal never authorized an automatic retry.
            Assert.False(shop.IsLoaded);
            Assert.Same(shop, kiln.Reload(shop));
        }
        kiln.Step(3);
        Assert.Same(shop, kiln.Mod("shop"));
        Assert.True(shop.IsLoaded, shop.Error);
        Assert.Null(shop.Error);
        Assert.True(market.IsLoaded, market.Error);
        Assert.Single(kiln.FindLogs("Shop quote = 100 gold", "shop"));
        Assert.Equal(source, File.ReadAllBytes(marketPath));
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void OneQuoteConsumerCanUnsubscribeFromAnOrdinarySharedEvent(HarnessSide side)
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, FixtureLibraries = true, Side = side });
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
            CommunityLibraries = true, FixtureLibraries = true, Side = side, WaitForWorldRunning = true,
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
            CommunityLibraries = true, FixtureLibraries = true, Side = HarnessSide.JoinedClient,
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
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, FixtureLibraries = true });
        var shop = kiln.LoadFolder(TestMods.Folder("Shop"));
        var failure = Assert.Throws<ModLoadException>(() => kiln.Step());
        Assert.Equal(ModState.Failed, shop.State);
        Assert.Contains("market", shop.Error);
        Assert.Contains("preflight", shop.Error);
        Assert.Contains(shop.Error!, failure.Message);
        Assert.False(kiln.HasLog("Shop quote ="));
    }

    private static string MakePackage(KilnHarness kiln, string project)
    {
        var path = Path.Combine(kiln.KilnDirectory, $"test-{project}.kiln");
        // The two one-shot consumers are built alongside these tests,
        // outside the five independently supplied pricing archives.
        if (project is not ("FirstQuote" or "QuoteReminder") &&
            Environment.GetEnvironmentVariable("KILN_LIBRARY_PACKAGES") is { Length: > 0 } dir)
            File.Copy(Assert.Single(Directory.GetFiles(dir, project.ToLowerInvariant() + "-*.kiln")), path);
        else
        {
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var file in new[] { project + ".dll", "kiln.mod.json" })
                archive.CreateEntryFromFile(Path.Combine(TestMods.Folder(project), file), file);
        }
        return path;
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer, "keep")]
    [InlineData(HarnessSide.DedicatedServer, "shop")]
    [InlineData(HarnessSide.DedicatedServer, "market")]
    [InlineData(HarnessSide.DedicatedServer, "listener")]
    [InlineData(HarnessSide.DedicatedServer, "unload")]
    [InlineData(HarnessSide.HostingClient, "keep")]
    [InlineData(HarnessSide.HostingClient, "shop")]
    [InlineData(HarnessSide.HostingClient, "market")]
    [InlineData(HarnessSide.HostingClient, "listener")]
    [InlineData(HarnessSide.HostingClient, "unload")]
    public void AQueuedReminderNeedsTheOriginalShopMarketAndListener(HarnessSide side, string change)
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, FixtureLibraries = true, Side = side });
        var market = kiln.LoadLibraryPackage(MakePackage(kiln, "Market"));
        var shop = kiln.LoadLibraryPackage(MakePackage(kiln, "Shop"));
        kiln.LoadLibraryPackage(MakePackage(kiln, "Ledger"));
        kiln.Step(3);
        var reminder = kiln.LoadLibraryPackage(MakePackage(kiln, "QuoteReminder"));
        Assert.True(reminder.IsLoaded, reminder.Error);
        kiln.Step();
        Assert.Single(kiln.FindLogs("Queued quote of 100 gold", "quotereminder"));
        Assert.Empty(kiln.FindLogs("Reminder =", "quotereminder"));

        switch (change)
        {
            case "shop": kiln.Reload(shop); break;
            case "market": kiln.Reload(market); break;
            case "listener": kiln.Reload(reminder); break;
            case "unload": kiln.Unload(reminder); break;
        }
        // Guild changes the next price so a stale delivery is observable
        // even if the replacement used exactly the same archive.
        kiln.LoadLibraryPackage(MakePackage(kiln, "Guild"));
        kiln.Step();
        Assert.Single(kiln.FindLogs("Ledger saw 95 gold", "ledger"));
        Assert.Equal(change == "keep" ? 1 : 0, kiln.FindLogs("Reminder =", "quotereminder").Count);
        kiln.Step(4);
        var receipts = kiln.FindLogs("Reminder =", "quotereminder");
        if (change == "unload") Assert.Empty(receipts);
        else Assert.Equal(change == "keep" ? "Reminder = 100 gold" : "Reminder = 95 gold", Assert.Single(receipts).Text);
        Assert.False(kiln.HasLog("Could not queue the reminder"));
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void FirstQuoteListensOncePerInstanceWhileLedgerTracksEveryPriceChange(HarnessSide side)
        => FirstQuoteSequence(side, delayedGuildNotification: false);

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void ADelayedGuildArchiveNotificationCannotReplaceTheNinetyGoldQuoteWithNinetyFive(HarnessSide side)
        => FirstQuoteSequence(side, delayedGuildNotification: true);

    private static void FirstQuoteSequence(HarnessSide side, bool delayedGuildNotification)
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, FixtureLibraries = true, Side = side });
        IEnumerable<string> Messages(string id, string text) => kiln.FindLogs(text, id).Select(line => line.Text);
        var market = kiln.LoadLibraryPackage(MakePackage(kiln, "Market"));
        kiln.LoadLibraryPackage(MakePackage(kiln, "Shop"));
        kiln.LoadLibraryPackage(MakePackage(kiln, "Ledger"));
        var first = kiln.LoadLibraryPackage(MakePackage(kiln, "FirstQuote"));
        kiln.Step(3);

        // Guild joins first. Its declared order puts Loyalty first once
        // both are present, so Guild takes five gold off ninety.
        var guild = kiln.LoadLibraryPackage(MakePackage(kiln, "Guild"));
        kiln.Step(2);
        var loyalty = kiln.LoadLibraryPackage(MakePackage(kiln, "Loyalty"));
        kiln.Step(2);
        Assert.Equal(["First quote = 100 gold"], Messages("firstquote", "First quote ="));
        Assert.Equal(["Guild saw 95 gold", "Guild saw 85 gold"], Messages("guild", "Guild saw"));
        Assert.Equal(["Ledger saw 100 gold", "Ledger saw 95 gold", "Ledger saw 85 gold"], Messages("ledger", "Ledger saw"));

        Assert.Same(first, kiln.Reload(first));
        kiln.Step(2);
        kiln.Unload(guild);
        if (delayedGuildNotification)
        {
            // Deliver Guild's original archive creation past the debounce window,
            // without sleeping or depending on the machine's GC or watcher timing.
            // Everything after the queue is the normal harness and host tick.
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var manager = typeof(KilnHarness).GetProperty("Manager", flags)!.GetValue(kiln)!;
            var changes = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<string, long>>(
                manager.GetType().GetField("_packageChanges", flags)!.GetValue(manager));
            var path = Path.Combine(kiln.ModsDirectory, "guild.kiln");
            Assert.True(File.Exists(path));
            changes[path] = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency;
        }
        kiln.Step(2);
        kiln.Unload(loyalty);
        kiln.Step(2);
        Assert.Equal(["First quote = 100 gold", "First quote = 85 gold"], Messages("firstquote", "First quote ="));
        int[] prices = [100, 95, 85, 90, 100];
        Assert.Equal(prices.Select(p => $"Ledger saw {p} gold"), Messages("ledger", "Ledger saw"));
        Assert.Equal(prices.Select(p => $"Shop quote = {p} gold"), Messages("shop", "Shop quote ="));
        Assert.False(guild.IsLoaded);
        Assert.False(loyalty.IsLoaded);

        // The provider cascade gives both listeners fresh instances.
        kiln.Reload(market);
        kiln.Step(3);
        Assert.Equal(["First quote = 100 gold", "First quote = 85 gold", "First quote = 100 gold"],
            Messages("firstquote", "First quote ="));
        Assert.Equal(3, kiln.FindLogs("Ledger saw 100 gold", "ledger").Count);
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void AnOptionalListenerSelectsItsProviderOnExplicitReloadAndSurvivesWithdrawal(HarnessSide side)
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, FixtureLibraries = true, Side = side });
        var ledger = kiln.LoadLibraryPackage(MakePackage(kiln, "Ledger"));
        kiln.Step(3);
        Assert.True(ledger.IsLoaded, ledger.Error);
        Assert.Single(kiln.FindLogs("Ledger tick active", "ledger"));
        Assert.True(kiln.HasLog("Ledger works without prices. MissingDependency"));

        var market = kiln.LoadLibraryPackage(MakePackage(kiln, "Market"));
        var shop = kiln.LoadLibraryPackage(MakePackage(kiln, "Shop"));
        kiln.Step(2);
        Assert.Single(kiln.FindLogs("Shop quote = 100 gold", "shop"));
        Assert.Empty(kiln.FindLogs("Ledger saw", "ledger"));
        kiln.Reload(ledger);
        kiln.Step(2);
        Assert.Single(kiln.FindLogs("Ledger saw 100 gold", "ledger"));

        var refusal = Assert.Throws<InvalidOperationException>(() => kiln.Unload(market));
        Assert.Contains("shop", refusal.Message);
        Assert.True(market.IsLoaded && shop.IsLoaded && ledger.IsLoaded);
        kiln.Unload(shop);
        kiln.Unload(market);
        Assert.True(ledger.IsLoaded);
        Assert.Equal(ModState.Unloaded, market.State);
        Assert.Equal(ModState.Unloaded, shop.State);

        kiln.Reload(market);
        kiln.Reload(shop);
        kiln.Step(2);
        Assert.Equal(2, kiln.FindLogs("Shop quote = 100 gold", "shop").Count);
        Assert.Single(kiln.FindLogs("Ledger saw 100 gold", "ledger"));
        kiln.Reload(ledger);
        kiln.Step(2);
        Assert.Equal(2, kiln.FindLogs("Ledger saw 100 gold", "ledger").Count);
    }

    [Fact]
    public void TheSamePackageCopyCanReloadWithoutChangingTheSource()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, FixtureLibraries = true });
        var source = MakePackage(kiln, "Market");
        var before = File.ReadAllBytes(source);
        var market = kiln.LoadLibraryPackage(source);
        kiln.LoadLibraryPackage(MakePackage(kiln, "Shop"));
        Assert.Throws<InvalidOperationException>(() => kiln.LoadLibraryPackage(source));
        kiln.Step(2);
        Assert.Single(kiln.FindLogs("Shop quote = 100 gold"));
        Assert.Same(market, kiln.Reload(market));
        kiln.Step();
        Assert.Equal(2, kiln.FindLogs("Shop quote = 100 gold").Count);
        Assert.Equal(before, File.ReadAllBytes(source));
        Assert.Same(market, kiln.Mod("market"));
        Assert.Equal("market", kiln.As(market, () => Mods.Current?.Id));
        Assert.Equal(kiln.LogsOf("market"), kiln.LogsOf(market));
        Assert.Empty(kiln.RunTests(market));
        // A valid handle reaches test discovery. This sample has no tests.
        var missing = Assert.Throws<ArgumentException>(() => kiln.RunTest(market, "missing"));
        Assert.Equal("name", missing.ParamName);
    }

    [Theory]
    [InlineData("unload")]
    [InlineData("reload")]
    [InlineData("as")]
    [InlineData("logs")]
    [InlineData("run")]
    [InlineData("all")]
    public void AHandleFromADisposedHarnessCannotSelectItsNamesake(string operation)
    {
        ModHandle previous;
        using (var earlier = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, FixtureLibraries = true }))
        {
            previous = earlier.LoadLibraryPackage(MakePackage(earlier, "Market"));
            earlier.Step(2);
            Assert.True(previous.IsLoaded);
        }

        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true, FixtureLibraries = true });
        var market = kiln.LoadLibraryPackage(MakePackage(kiln, "Market"));
        var ledger = kiln.LoadLibraryPackage(MakePackage(kiln, "Ledger"));
        kiln.Step(2);
        var rejected = Assert.Throws<ArgumentException>(() =>
        {
            switch (operation)
            {
                case "unload": kiln.Unload(previous); break;
                case "reload": kiln.Reload(previous); break;
                case "as": kiln.As(previous, () => { }); break;
                case "logs": kiln.LogsOf(previous); break;
                case "run": kiln.RunTest(previous, "missing"); break;
                case "all": kiln.RunTests(previous); break;
            }
        });
        Assert.Equal("mod", rejected.ParamName);
        Assert.True(market.IsLoaded && ledger.IsLoaded);
        kiln.LoadLibraryPackage(MakePackage(kiln, "Shop"));
        kiln.Step(2);
        Assert.Single(kiln.Lines("ledger", "Ledger saw 100 gold"));
        Assert.Single(kiln.Lines("ledger", "Ledger tick active"));
    }
}
