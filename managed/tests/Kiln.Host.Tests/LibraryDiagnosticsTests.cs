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

    private static long ModsJsonGeneration(string file)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        return doc.RootElement.GetProperty("generation").GetInt64();
    }

    [Fact]
    public void IdleTicksNeverRewriteModsJsonOrModsTxt()
    {
        // 1. Ordinary host with CommunityLibraries enabled (default) and zero library mods.
        InstallHello();
        var host = new FakeHost();
        var json = Path.Combine(LogsDir, "mods.json");
        var txt = Path.Combine(LogsDir, "mods.txt");
        using (var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = json, StateFile = txt }))
        {
            manager.LoadAll();
            var genAfterLoad = ModsJsonGeneration(json);
            var txtBefore = File.ReadAllText(txt);
            File.SetLastWriteTimeUtc(json, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(txt, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            manager.LibraryWorldChanged(LibraryRole.Authority, 1, "idle-world");
            for (ulong step = 1; step <= 1024; step++) manager.Pre(Tick(step), []);
            Assert.Equal(genAfterLoad, ModsJsonGeneration(json));
            Assert.Equal(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(json));
            Assert.Equal(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(txt));
            Assert.Equal(txtBefore, File.ReadAllText(txt));
            manager.UnloadAll("done");
        }
    }

    [Fact]
    public void IdleLoadedFailedAndUnloadedLibraryModsDoNotRewriteStateFilesEvery256Ticks()
    {
        // Market alone has no caller invoking it during Pre, so after WorldChanged flushes Ready it is completely idle.
        Sample("Market", true);
        var host = new FakeHost();
        var json = Path.Combine(LogsDir, "mods.json");
        var txt = Path.Combine(LogsDir, "mods.txt");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = json, StateFile = txt });
        manager.LoadAll();
        Assert.Equal("Pending", Report(json, "market", "market:api.quote").GetProperty("status").GetString());
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "idle-lib-world");
        manager.Pre(Tick(1), []);
        Assert.Equal("Ready", Report(json, "market", "market:api.quote").GetProperty("status").GetString());
        var genAfterReady = ModsJsonGeneration(json);
        for (ulong step = 2; step <= 1024; step++) manager.Pre(Tick(step), []);
        Assert.Equal(genAfterReady, ModsJsonGeneration(json));

        // Unloading leaves _owners empty; a subsequent WorldChanged and 1000 idle ticks must not rewrite mods.json.
        Assert.True(manager.Execute(ModOperation.Unload, "market").Ok);
        var genAfterUnload = ModsJsonGeneration(json);
        manager.LibraryWorldChanged(LibraryRole.Authority, 2, "post-unload-world");
        for (ulong step = 1025; step <= 2048; step++) manager.Pre(Tick(step), []);
        Assert.Equal(genAfterUnload, ModsJsonGeneration(json));

        // WorldChanged with a failed library mod (_owners empty) must not rewrite mods.json either.
        manager.UnloadAll("done");
    }

    [Fact]
    public void FailedLibraryModWithWorldChangedNeverTriggersIdleRewrites()
    {
        Sample("Shop", true); // missing required provider 'market' -> Failed at LoadAll
        var host = new FakeHost();
        var json = Path.Combine(LogsDir, "mods.json");
        var txt = Path.Combine(LogsDir, "mods.txt");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = json, StateFile = txt });
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        var genAfterLoad = ModsJsonGeneration(json);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "failed-lib-world");
        for (ulong step = 1; step <= 1024; step++) manager.Pre(Tick(step), []);
        Assert.Equal(genAfterLoad, ModsJsonGeneration(json));
    }

    [Fact]
    public void RepeatedLibraryCallsRefreshCountersOn256TickCadence()
    {
        foreach (var project in new[] { "Market", "Shop" }) Sample(project, true);
        var host = new FakeHost();
        var json = Path.Combine(LogsDir, "mods.json");
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, ModsJsonFile = json });
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "counter-world");
        manager.Pre(Tick(1), []);
        Assert.Equal(1, Report(json, "market", "market:api.quote").GetProperty("calls").GetInt64());
        var genAfterFirst = ModsJsonGeneration(json);

        // Ticks 2..256 only increment Calls with unchanged status/caller -> no flush before 256 ticks elapse.
        for (ulong step = 2; step <= 256; step++) manager.Pre(Tick(step), []);
        Assert.Equal(genAfterFirst, ModsJsonGeneration(json));

        // At tick 257 (257 - 1 == 256), the batched counter update flushes.
        manager.Pre(Tick(257), []);
        Assert.Equal(genAfterFirst + 1, ModsJsonGeneration(json));
        Assert.Equal(257, Report(json, "market", "market:api.quote").GetProperty("calls").GetInt64());
        manager.UnloadAll("done");
    }
}

public sealed class LibraryDiagnosticsDirtyTrackingTests : LibraryHarness
{
    private void Flush(ulong? step) => Runtime.MarkReported(Runtime.CaptureReportCursor(), step);

    [Fact]
    public void NeedsReportHandlesIdleFirstCallStepWrapPureReportsAndConcurrentMutations()
    {
        // Fresh runtime with no owners or mutations is completely idle across any step including 0 and > 256.
        Assert.False(Runtime.NeedsReport(0));
        Assert.False(Runtime.NeedsReport(1));
        Assert.False(Runtime.NeedsReport(256));
        Assert.False(Runtime.NeedsReport(10_000));

        Plan(Package("provider", "echo"), Package("alpha", uses: "provider:echo"), Package("beta", uses: "provider:echo"));
        var key = Key("provider:api.echo");
        LibraryBinding<int, int> alphaCall = default, betaCall = default;
        Stage("provider", api => api.Provide(key, x => LibraryAnswer<int>.Accept(x + 1)));
        Stage("alpha", api => alphaCall = api.Bind(key));
        Stage("beta", api => betaCall = api.Bind(key));
        Publish();

        // Publish marked a change; calling LibraryRuntime.Reports directly must stay pure and NOT clear dirty state.
        var records = new List<ModRecord>();
        foreach (var id in new[] { "provider", "alpha", "beta" })
        {
            var mod = Owner(id).Mod;
            records.Add(new ModRecord { Key = id, Directory = id, Mod = mod, Manifest = mod.Manifest, State = ModState.Loaded });
        }
        var snapshot = LibraryRuntime.Reports(Runtime, records, LibraryManifest.FixtureApi, "test", ManifestSide.Server);
        Assert.Equal("Ready", Assert.Single(snapshot["provider"].Members).Status);
        Assert.True(Runtime.NeedsReport(0));

        // First flush at step 0 initializes _lastReport = 0.
        Flush(0);
        Assert.False(Runtime.NeedsReport(0));
        Assert.False(Runtime.NeedsReport(500));

        // First call marks Changed(); rate-limited until step 32 (32 - 0 == 32).
        Step("alpha", api => Assert.Equal(2, alphaCall.TryCall(api.World, 1).Value));
        Assert.False(Runtime.NeedsReport(1));
        Assert.False(Runtime.NeedsReport(31));
        Assert.True(Runtime.NeedsReport(32));
        Flush(32);

        // Second call with identical caller and status marks Counted() only -> 256-tick cadence (32 + 256 = 288).
        Step("alpha", api => Assert.Equal(3, alphaCall.TryCall(api.World, 2).Value));
        Assert.False(Runtime.NeedsReport(64));
        Assert.False(Runtime.NeedsReport(287));
        Assert.True(Runtime.NeedsReport(288));
        Flush(288);
        Assert.False(Runtime.NeedsReport(1000));

        // Different caller with identical status ("Success") must mark Changed(), not merely Counted().
        Step("beta", api => Assert.Equal(4, betaCall.TryCall(api.World, 3).Value));
        Assert.False(Runtime.NeedsReport(319));
        Assert.True(Runtime.NeedsReport(320));
        Flush(320);

        // Step wrap / world reset (step < _lastReport): clean stays false, dirty flushes immediately.
        Assert.False(Runtime.NeedsReport(1));
        Step("beta", api => Assert.Equal(5, betaCall.TryCall(api.World, 4).Value)); // Counted()
        Assert.True(Runtime.NeedsReport(1));
        Flush(1);
        Assert.False(Runtime.NeedsReport(1));
        Assert.False(Runtime.NeedsReport(300));

        // Concurrent mutation race: a change arriving after CaptureReportCursor must survive MarkReported(oldCursor).
        Step("alpha", api => Assert.Equal(6, alphaCall.TryCall(api.World, 5).Value)); // caller changed -> Changed()
        var cursorBefore = Runtime.CaptureReportCursor();
        Step("beta", api => Assert.Equal(7, betaCall.TryCall(api.World, 6).Value));  // concurrent Changed()
        Runtime.MarkReported(cursorBefore, 100);
        Assert.False(Runtime.NeedsReport(131));
        Assert.True(Runtime.NeedsReport(132));
        Flush(132);
        Assert.False(Runtime.NeedsReport(1000));
    }

    [Fact]
    public void RefusalCallerChangeAndRepeatedRefusalCountersMarkDirty()
    {
        Plan(Package("provider", "echo"), Package("alpha", uses: "provider:echo"), Package("beta", uses: "provider:echo"));
        var key = Key("provider:api.echo");
        LibraryBinding<int, int> alphaCall = default, betaCall = default;
        Stage("provider", api => api.Provide(key, x => LibraryAnswer<int>.Accept(x)));
        Stage("alpha", api => alphaCall = api.Bind(key));
        Stage("beta", api => betaCall = api.Bind(key));
        Publish();
        Flush(10);

        // First refusal (-1 violates min: 0) marks Changed().
        Step("alpha", api => Assert.Equal(LibraryStatus.InvalidRequest, alphaCall.TryCall(api.World, -1).Status));
        Assert.True(Runtime.NeedsReport(42));
        Flush(42);

        // Same caller + same refusal status marks Counted() -> 256 ticks.
        Step("alpha", api => Assert.Equal(LibraryStatus.InvalidRequest, alphaCall.TryCall(api.World, -2).Status));
        Assert.False(Runtime.NeedsReport(100));
        Assert.True(Runtime.NeedsReport(298));
        Flush(298);

        // Different caller + same refusal status marks Changed() -> 32 ticks.
        Step("beta", api => Assert.Equal(LibraryStatus.InvalidRequest, betaCall.TryCall(api.World, -3).Status));
        Assert.False(Runtime.NeedsReport(329));
        Assert.True(Runtime.NeedsReport(330));
        Flush(330);
        Assert.False(Runtime.NeedsReport(1000));
    }
}

public sealed unsafe class LibraryGameDispatchDirtyTrackingTests : LibraryGameDispatchHarness
{
    private void Flush(ulong? step) => Runtime.MarkReported(Runtime.CaptureReportCursor(), step);

    [Fact]
    public void InvokeFromNativeRefusalsCallersAndCountersMarkDirty()
    {
        Plan(GamePackage("orchard", provides: [new("api.harvest", InputShape: BoundedU32(1, 10), Output: "u32")]));
        var key = GameKey<uint, uint>("orchard:api.harvest");
        var reenter = false;
        LibraryRuntime.Member<uint, uint>? member = null;

        Stage("orchard", api => api.Define(key, x =>
        {
            if (reenter)
            {
                KilnNativeCallFrame nested = default;
                nested.Gpr[0] = 5;
                var rc = ((IDynamicGameFunctionTarget)member!).InvokeFromNative(10, 1, 1, &nested);
                Assert.Equal(NativeLibraryGameRegistry.InvalidArgument, rc);
            }
            return LibraryAnswer<uint>.Accept(x + 1);
        }));
        Publish();

        member = (LibraryRuntime.Member<uint, uint>)Owner("orchard").Members["orchard:api.harvest"];
        member.NativeStableId = 1;
        member.NativeGeneration = 1;
        Runtime.GameSession = (_, _) => true;
        Runtime.BeginTick(LibraryRole.Authority);
        Flush(10);

        // 1. InvalidInput refusal (99 > max 10) must mark Changed()!
        KilnNativeCallFrame bad = default;
        bad.Gpr[0] = 99;
        Assert.Equal(NativeLibraryGameRegistry.InvalidArgument,
            ((IDynamicGameFunctionTarget)member).InvokeFromNative(10, 1, 1, &bad));
        Assert.True(Runtime.NeedsReport(42));
        Flush(42);

        // 2. Repeated InvalidInput from same caller marks Counted() -> 256-tick cadence.
        Assert.Equal(NativeLibraryGameRegistry.InvalidArgument,
            ((IDynamicGameFunctionTarget)member).InvokeFromNative(10, 1, 1, &bad));
        Assert.False(Runtime.NeedsReport(100));
        Assert.True(Runtime.NeedsReport(298));
        Flush(298);

        // 3. InvalidInput from a different caller marks Changed() -> 32-tick cadence.
        Assert.Equal(NativeLibraryGameRegistry.InvalidArgument,
            ((IDynamicGameFunctionTarget)member).InvokeFromNative(20, 1, 1, &bad));
        Assert.False(Runtime.NeedsReport(329));
        Assert.True(Runtime.NeedsReport(330));
        Flush(330);

        // 4. First successful native call marks Changed().
        KilnNativeCallFrame ok = default;
        ok.Gpr[0] = 4;
        Assert.Equal(NativeLibraryGameRegistry.Ok,
            ((IDynamicGameFunctionTarget)member).InvokeFromNative(20, 1, 1, &ok));
        Assert.Equal(5UL, ok.Rax);
        Assert.True(Runtime.NeedsReport(362));
        Flush(362);

        // 5. Repeated successful native call from same caller marks Counted() -> 256-tick cadence.
        ok = default;
        ok.Gpr[0] = 5;
        Assert.Equal(NativeLibraryGameRegistry.Ok,
            ((IDynamicGameFunctionTarget)member).InvokeFromNative(20, 1, 1, &ok));
        Assert.False(Runtime.NeedsReport(400));
        Assert.True(Runtime.NeedsReport(618));
        Flush(618);

        // 6. Successful native call from a different caller marks Changed() -> 32-tick cadence.
        ok = default;
        ok.Gpr[0] = 6;
        Assert.Equal(NativeLibraryGameRegistry.Ok,
            ((IDynamicGameFunctionTarget)member).InvokeFromNative(30, 1, 1, &ok));
        Assert.False(Runtime.NeedsReport(649));
        Assert.True(Runtime.NeedsReport(650));
        Flush(650);

        // 7. Reentrant native call inside CheckCallPath marks Changed() and records LastCallRefusal.
        reenter = true;
        ok = default;
        ok.Gpr[0] = 7;
        Assert.Equal(NativeLibraryGameRegistry.Ok,
            ((IDynamicGameFunctionTarget)member).InvokeFromNative(30, 1, 1, &ok));
        Assert.NotNull(member.LastCallRefusal);
        Assert.Equal(nameof(LibraryStatus.Reentrant), member.LastCallRefusal!.Reason);
        Assert.True(Runtime.NeedsReport(682));
        Flush(682);
        Assert.False(Runtime.NeedsReport(2000));
    }

    [Fact]
    public void InvokeFromNativeCheckCallPathStaleGenerationRefusalMarksDirty()
    {
        Plan(
            GamePackage("orchard", provides:
            [
                new("api.harvest", Input: "u32", Output: "u32"),
                new("api.count", Input: "u32", Output: "u32"),
            ]),
            GamePackage("watcher", uses: [new("orchard", "api.harvest")]));
        var harvestKey = GameKey<uint, uint>("orchard:api.harvest");
        var countKey = GameKey<uint, uint>("orchard:api.count");
        LibraryGameSource<uint, uint> harvestCall = default;
        LibrarySubscription? ticket = null;
        LibraryRuntime.Member<uint, uint>? countMember = null;
        var staleRefusalsSeen = 0;

        Stage("orchard", api =>
        {
            harvestCall = api.Define(harvestKey, x => LibraryAnswer<uint>.Accept(x));
            api.Define(countKey, x => LibraryAnswer<uint>.Accept(x));
        });
        Stage("watcher", api => ticket = api.Before(harvestKey, x =>
        {
            ticket!.Dispose(); // marks t_frame.Admission.Removed = true while watcher stays Ready
            Flush(10);
            KilnNativeCallFrame nested = default;
            nested.Gpr[0] = 1;
            var rc = ((IDynamicGameFunctionTarget)countMember!).InvokeFromNative(42, 2, 1, &nested);
            Assert.Equal(NativeLibraryGameRegistry.Unavailable, rc);
            Assert.True(Runtime.NeedsReport(42));
            Flush(42);
            // Second StaleGeneration refusal from same caller marks Counted() -> 256 ticks.
            rc = ((IDynamicGameFunctionTarget)countMember).InvokeFromNative(42, 2, 1, &nested);
            Assert.Equal(NativeLibraryGameRegistry.Unavailable, rc);
            Assert.False(Runtime.NeedsReport(100));
            Assert.True(Runtime.NeedsReport(298));
            Flush(298);
            staleRefusalsSeen = 2;
            return LibraryGameChange<uint, uint>.Pass();
        }));
        Publish();

        countMember = (LibraryRuntime.Member<uint, uint>)Owner("orchard").Members["orchard:api.count"];
        countMember.NativeStableId = 2;
        countMember.NativeGeneration = 1;
        Runtime.GameSession = (_, _) => true;

        Step("orchard", api => Assert.Equal(5u, harvestCall.Dispatch(api.World, 5u).Value));
        Assert.Equal(2, staleRefusalsSeen);
        Assert.Equal(2, countMember.Refusals);
        Assert.Equal(LibraryStatus.StaleGeneration, countMember.LastStatus);
        Assert.Equal("native:42", countMember.LastCaller);
    }
}

