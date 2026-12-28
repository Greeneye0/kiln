// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    private static JsonElement Report(string file, string owner, string member)
    {
        using var state = JsonDocument.Parse(File.ReadAllText(file));
        var package = state.RootElement.GetProperty("mods").EnumerateArray().Single(m => m.GetProperty("id").GetString() == owner);
        var report = package.GetProperty("library");
        Assert.Equal(1, report.GetProperty("format").GetInt32());
        Assert.Equal(LibraryManifest.FixtureApi, report.GetProperty("api").GetString());
        return report.GetProperty("members").EnumerateArray().Single(m => m.GetProperty("id").GetString() == member).Clone();
    }

    // The cross-reader fixture keeps the actual structured report. Strip the harness's paths
    // and variable process details before an optional export to the runner's result directory.
    internal static void ExportReport(string file, string name, string? destination = null)
    {
        if ((destination ?? Environment.GetEnvironmentVariable("KILN_LIBRARY_REPORT_SAMPLES")) is not { Length: > 0 } dir) return;
        using var state = JsonDocument.Parse(File.ReadAllText(file));
        var mods = state.RootElement.GetProperty("mods").EnumerateArray()
            .Where(m => m.TryGetProperty("library", out var report) && report.ValueKind == JsonValueKind.Object).Select(m => new
        {
            id = m.GetProperty("id"), version = m.GetProperty("version"), state = m.GetProperty("state"),
            side = m.GetProperty("side"), library = m.GetProperty("library"),
        }).ToArray();
        File.WriteAllText(Path.Combine(dir, name + ".json"), JsonSerializer.Serialize(new
        {
            format = 1, pid = 42, written = "2026-12-15T05:00:00Z", generation = 1,
            side = "server", api = LibraryManifest.FixtureApi, mods,
        }, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    [Fact]
    public void SnapshotShowsAnUnmatchedOrderRequestWithoutGrantingAMissingListener()
    {
        foreach (var project in new[] { "Market", "Guild", "Shop" }) Sample(project, true);
        var host = new FakeHost();
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 8, "order-test");
        manager.Pre(Tick(1), []);

        Assert.True(host.Has("Shop quote = 95 gold"), host.Dump());
        var discount = Report(file, "market", "market:api.discount");
        var row = Assert.Single(discount.GetProperty("order").EnumerateArray());
        Assert.Equal("guild", row.GetProperty("owner").GetString());
        Assert.Equal(1, row.GetProperty("position").GetInt32());
        Assert.Empty(row.GetProperty("after").EnumerateArray());
        Assert.Contains("no matching listener", discount.GetProperty("summary").GetString());
        Assert.Equal(1, row.GetProperty("unmatchedAfter").GetInt32());
        Assert.False(row.TryGetProperty("unmatchedBefore", out _));
        Assert.DoesNotContain("loyalty", discount.GetRawText());
        ExportReport(file, "unmatched");
    }

    [Fact]
    public void A_server_that_stops_says_nothing_about_the_libraries_it_unloads()
    {
        foreach (var project in new[] { "Market", "Guild", "Shop" }) Sample(project, true);
        var host = new FakeHost();
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 8, "stop-test");
        manager.Pre(Tick(1), []);
        Assert.Equal("Ready", Report(file, "market", "market:api.quote").GetProperty("status").GetString());

        manager.UnloadAll("server stopping");

        // the last report still tells the truth, only the log has no advice for something that is right
        Assert.Equal("Inactive", Report(file, "market", "market:api.quote").GetProperty("status").GetString());
        Assert.False(host.Has("Check the selected side"), host.Dump());
    }

    [Fact]
    public void SnapshotExplainsTheActualOrderAndSeparatesCallerFromExecutionOwner()
    {
        foreach (var project in new[] { "Market", "Guild", "Shop", "Loyalty" }) Sample(project, true);
        var host = new FakeHost();
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        Assert.Equal("Pending", Report(file, "market", "market:api.quote").GetProperty("status").GetString());
        manager.LibraryWorldChanged(LibraryRole.Authority, 8, "never-export-this-world");
        manager.Pre(Tick(1), []);
        var quote = Report(file, "market", "market:api.quote");
        Assert.Equal("Ready", quote.GetProperty("status").GetString());
        Assert.Equal("Success", quote.GetProperty("lastResult").GetString());
        Assert.Equal("shop", quote.GetProperty("caller").GetString());
        Assert.Equal("market", quote.GetProperty("executionOwner").GetString());
        Assert.Equal("authority", quote.GetProperty("role").GetString());
        Assert.Equal("world", quote.GetProperty("scope").GetString());
        Assert.Equal(1, quote.GetProperty("calls").GetInt32());
        Assert.True(quote.GetProperty("generation").GetInt64() > 0);
        Assert.DoesNotContain("market:gold", quote.GetRawText());
        Assert.DoesNotContain("never-export-this-world", File.ReadAllText(file));
        var order = Report(file, "market", "market:api.discount").GetProperty("order").EnumerateArray().ToArray();
        Assert.Equal(["loyalty", "guild"], order.Select(r => r.GetProperty("owner").GetString()));
        Assert.Equal([10, 0], order.Select(r => r.GetProperty("priority").GetInt32()));
        Assert.Equal([1, 2], order.Select(r => r.GetProperty("position").GetInt32()));
        Assert.Equal("loyalty", order[1].GetProperty("after")[0].GetString());
        Assert.All(order, row => Assert.Equal(1, row.GetProperty("calls").GetInt64()));
        Assert.Contains("market:api.discount", manager.Describe());
        Assert.Contains("loyalty > guild", manager.Describe());
        Assert.True(host.Has("loyalty > guild"), host.Dump());
        var imported = Report(file, "shop", "market:api.quote");
        Assert.Equal("market", imported.GetProperty("provider").GetString());
        Assert.Equal("2.3.1", imported.GetProperty("providerVersion").GetString());
        Assert.Equal("^2.3", imported.GetProperty("packageRange").GetString());
        Assert.Equal("uses", imported.GetProperty("direction").GetString());
        Assert.DoesNotContain(Root, imported.GetRawText());
        ExportReport(file, "ordered");
        manager.UnloadAll("done");
    }

    [Fact]
    public void AContractMismatchExplainsBothVersionsAndTheChangedFieldWithoutAProviderArgument()
    {
        Sample("Shop", true);
        Install("ChangedQuote", "market-changed");
        var host = new FakeHost();
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        Assert.Equal("market", Assert.Single(manager.Mods).Id);
        var fact = Report(file, "shop", "market:api.quote");
        Assert.Equal("ContractMismatch", fact.GetProperty("status").GetString());
        Assert.Equal("^1.0", fact.GetProperty("contractRange").GetString());
        Assert.Equal("1.1.0", fact.GetProperty("contractVersion").GetString());
        Assert.Equal("2.4.1", fact.GetProperty("providerVersion").GetString());
        Assert.Equal("units", fact.GetProperty("conflictField").GetString());
        Assert.Equal(["shop", "market"], fact.GetProperty("chain").EnumerateArray().Select(x => x.GetString()));
        var note = fact.GetProperty("summary").GetString()!;
        Assert.Contains("1.1.0", note);
        Assert.Contains("units", note);
        Assert.Contains("Update", note);
        Assert.True(host.Has(note), host.Dump());
        Assert.Contains(note, manager.Describe());
        Assert.DoesNotContain("silverMinor", fact.GetRawText());
        Assert.DoesNotContain(Root, fact.GetRawText());
        ExportReport(file, "mismatch");
        manager.UnloadAll("done");
    }

    [Fact]
    public void FailedProviderCarriesTheActualTransitiveDependencyPathIntoThePublicReport()
    {
        Sample("Shop", true);
        var source = Sample("Market", true);
        Change(source, m => m["dependencies"] = new System.Text.Json.Nodes.JsonObject { ["catalog"] = "*" });
        var catalog = Directory.CreateDirectory(Path.Combine(ModsDir, "private-catalog-folder"));
        File.WriteAllText(Path.Combine(catalog.FullName, Manifest.FileName),
            """{"id":"catalog","version":"1","apiVersion":"=0.2.63-libraries.1","gate":1,"dependencies":{"price-index":"^1"}}""");
        var host = new FakeHost();
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        Assert.True(host.Has("missing dependency price-index"), host.Dump());
        var fact = Report(file, "shop", "market:api.quote");
        Assert.Equal("Failed", fact.GetProperty("status").GetString());
        Assert.Equal(["shop", "market", "catalog", "price-index"],
            fact.GetProperty("chain").EnumerateArray().Select(n => n.GetString()));
        Assert.Equal("dependency", fact.GetProperty("conflictField").GetString());
        Assert.Contains("price-index", fact.GetProperty("remedy").GetString());
        var note = fact.GetProperty("summary").GetString()!;
        Assert.Contains("shop > market > catalog > price-index", note);
        Assert.True(host.Has(note), host.Dump());
        Assert.Contains(note, manager.Describe());
        Assert.DoesNotContain(Root, fact.GetRawText());
        Assert.DoesNotContain("private-catalog-folder", fact.GetRawText());
        ExportReport(file, "dependency");
        manager.UnloadAll("done");
    }

    [Fact]
    public void DiagnosticsNameTheDuplicateWithoutChangingTheResolverWinnerOrPublishingPaths()
    {
        Sample("Market", true, "first");
        Sample("Market", true, "second");
        Sample("Shop", true);
        var host = new FakeHost();
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        Assert.Equal(2, manager.Mods.Count);
        using var state = JsonDocument.Parse(File.ReadAllText(file));
        var reports = state.RootElement.GetProperty("mods").EnumerateArray().Where(m => m.GetProperty("id").GetString() == "market")
            .Select(m => m.GetProperty("library").GetProperty("members")[0]).ToArray();
        Assert.Equal(2, reports.Length);
        var failure = Assert.Single(reports, m => m.GetProperty("status").GetString() == "Ambiguous");
        Assert.Equal("package", failure.GetProperty("conflictField").GetString());
        Assert.Contains("duplicate", failure.GetProperty("remedy").GetString());
        Assert.DoesNotContain(Root, failure.GetRawText());
        Assert.Equal("Pending", Report(file, "shop", "market:api.quote").GetProperty("status").GetString());
        manager.UnloadAll("done");
    }

    [Fact]
    public void AnAbsentOptionalProviderProducesOneActionableNoteWithoutFailingThePackage()
    {
        Sample("Ledger", true);
        var host = new FakeHost();
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        Assert.Equal("ledger", Assert.Single(manager.Mods).Id);
        var result = Report(file, "ledger", "market:api.quoted");
        Assert.Equal("MissingDependency", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("optional").GetBoolean());
        var note = result.GetProperty("summary").GetString()!;
        Assert.Contains("ledger", note);
        Assert.Contains("market:api.quoted", note);
        Assert.Contains("Install", note);
        Assert.Contains(note, manager.Describe());
        Assert.True(host.Has(note), host.Dump());
        Assert.DoesNotContain(Root, result.GetRawText());
        ExportReport(file, "optional");
        manager.UnloadAll("done");
    }

    [Fact]
    public void OrdinaryHostWithNoLibraryModsDoesNotRewriteStateFileOnIdleTicks()
    {
        var host = new FakeHost();
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        long Generation()
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.GetProperty("generation").GetInt64();
        }
        var initial = Generation();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "idle-world");
        for (ulong step = 1; step <= 600; step++)
            manager.Pre(Tick(step), []);
        Assert.Equal(initial, Generation());
        manager.UnloadAll("done");
    }

    [Fact]
    public void IdleHostWithLoadedLibraryModsDoesNotRedundantlyRewriteOnFirstTickBeforeWorldLoad()
    {
        foreach (var project in new[] { "Market", "Guild" }) Sample(project, true);
        var host = new FakeHost();
        var file = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = file });
        manager.LoadAll();
        long Generation()
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.GetProperty("generation").GetInt64();
        }
        var initial = Generation();
        for (ulong step = 1; step <= 600; step++)
            manager.Pre(Tick(step), []);
        Assert.Equal(initial, Generation());
        manager.UnloadAll("done");
    }
}

public sealed class LibraryDiagnosticsCadenceTests : LibraryHarness
{
    [Fact]
    public void NeedsReportSkipsIdleTicksAndRefreshesCountersAt256Steps()
    {
        Plan(Package("provider", provides: "quote"), Package("caller", uses: "provider:quote"));
        var key = Key("provider:api.quote");
        LibraryBinding<int, int> call = default;
        Stage("provider", libs => libs.Provide(key, x => LibraryAnswer<int>.Accept(x + 1)));
        Stage("caller", libs => call = libs.Bind(key));
        Publish();

        // First call marks both status change and counter; flushes immediately on step 1.
        Step("caller", libs => Assert.Equal(LibraryStatus.Success, call.TryCall(libs.World, 1).Status));
        Assert.True(Runtime.NeedsReport(1));

        // No further calls or changes: never writes again even across 1000+ ticks.
        for (ulong step = 2; step <= 1200; step++)
            Assert.False(Runtime.NeedsReport(step));

        // Repeat successful call (same LastStatus, counter-only change): waits for the 256-step window.
        Step("caller", libs => Assert.Equal(LibraryStatus.Success, call.TryCall(libs.World, 2).Status));
        Assert.False(Runtime.NeedsReport(256));
        Assert.True(Runtime.NeedsReport(257));

        // Quiet again after flushing counters: stays idle.
        for (ulong step = 258; step <= 900; step++)
            Assert.False(Runtime.NeedsReport(step));

        // Status change (InvalidRequest from negative input): throttled <32 steps, flushes at >=32 steps.
        Step("caller", libs => Assert.Equal(LibraryStatus.InvalidRequest, call.TryCall(libs.World, -1).Status));
        Assert.False(Runtime.NeedsReport(288));
        Assert.True(Runtime.NeedsReport(289));
        Assert.False(Runtime.NeedsReport(600));
    }

    [Fact]
    public void ReportsClearPendingAtomicallyUnderGateWithoutSuppressingSubsequentCalls()
    {
        Plan(Package("provider", provides: "quote"), Package("caller", uses: "provider:quote"));
        var key = Key("provider:api.quote");
        LibraryBinding<int, int> call = default;
        var provider = Stage("provider", libs => libs.Provide(key, x => LibraryAnswer<int>.Accept(x + 1)));
        Stage("caller", libs => call = libs.Bind(key));
        Publish();

        List<ModRecord> records = [new() { Directory = Root, Key = "provider", Manifest = provider.Mod.Manifest, Mod = provider.Mod }];

        // First call marks changed + counted; default clearPending=false preserves pending state.
        Step("caller", libs => Assert.Equal(LibraryStatus.Success, call.TryCall(libs.World, 1).Status));
        var peek = LibraryRuntime.Reports(Runtime, records, LibraryManifest.FixtureApi, "1", ManifestSide.Server);
        Assert.Equal(1, Assert.Single(peek[Root].Members).Calls);
        Assert.True(Runtime.NeedsReport(1));

        // Another call marks counters moved; clearPending=true snapshots it and clears pending under _gate.
        Step("caller", libs => Assert.Equal(LibraryStatus.Success, call.TryCall(libs.World, 2).Status));
        var flushed = LibraryRuntime.Reports(Runtime, records, LibraryManifest.FixtureApi, "1", ManifestSide.Server, clearPending: true);
        Assert.Equal(2, Assert.Single(flushed[Root].Members).Calls);
        Assert.False(Runtime.NeedsReport(500));

        // A change arriving after clearPending=true is never suppressed.
        Step("caller", libs => Assert.Equal(LibraryStatus.InvalidRequest, call.TryCall(libs.World, -1).Status));
        Assert.True(Runtime.NeedsReport(533));
        Assert.False(Runtime.NeedsReport(900));
    }
}
