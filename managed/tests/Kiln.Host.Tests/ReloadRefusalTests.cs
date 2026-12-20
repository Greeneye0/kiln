// SPDX-License-Identifier: MIT
// `reload <id>` whose new kiln.mod.json this process can never load: a feature that is off or depends on the session, an API or a
// Kiln version this runtime is not, a manifest that does not read. The resolver said so only after the running version had
// unloaded, so the mod was gone until it was fixed or the server restarted. The same rule is now asked before anything unloads,
// like new boot content (BootPhaseTests) and a changed side (ReloadSideTests). What depends on the other mods stays the load's.
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class ReloadRefusalTests : ModsFixture
{
    private const string Stays = ". The running version stays loaded";
    private const string Restart = ". A restart of the game (or the server) clears this";

    // The capability registry as the native core shows it: a row's source is the owner that reported it, a mod's is "mod:<id>".
    private readonly Dictionary<string, Capability> _rows = new()
    {
        ["items.fuel"] = new("items.fuel", CapabilityState.Unavailable, CapabilityReason.SymbolMissing,
            "symbol items/FuelTick: find[0]: 0 matches", "sigdb"),
        ["events.build.pieces"] = new("events.build.pieces", CapabilityState.Available, CapabilityReason.None, "", "sigdb"),
        ["items.moves"] = new("items.moves", CapabilityState.Pending, CapabilityReason.Session, "no world is loaded yet", "capabilities")
            { SessionDependent = true },
    };

    private Capability Row(string name) => _rows.TryGetValue(name, out var row)
        ? row
        : new Capability(name, CapabilityState.Unavailable, CapabilityReason.Unknown, "no capability of this name is registered", "");

    private string Mod(string id, string version, string features = "", string? dependsOn = null, string api = "0.2") => WriteManifest(id,
        $$"""{ "id": "{{id}}", "name": "{{id}}", "version": "{{version}}", "apiVersion": "{{api}}", "features": [{{features}}], "dependencies": { {{dependsOn}} } }""");

    private ModManager Manager(FakeHost host)
    {
        // KilnApi.feature(): the sigdb features alone, never a row some service reports
        host.Feature = name => name is "events.build.pieces" or "tick";
        return NewManager(host, new ModManagerOptions
        {
            KilnVersion = host.Version, HasFeature = host.HasFeature, Capability = Row,
            StateFile = Path.Combine(LogsDir, "mods.txt"), TestResultsDirectory = Path.Combine(LogsDir, "tests"),
        });
    }

    private static void StayedLoaded(ModManager mods, FakeHost host, params LoadedMod[] before)
    {
        Assert.Equal(before, mods.Mods);  // the same instances in the same order, none of them loaded again
        Assert.All(before, m => Assert.Equal(ModState.Loaded, Kiln.Mods.Get(m.Id)!.State));
        Assert.False(host.Has("unloaded"), host.Dump());
    }

    [Fact]
    public void A_new_version_that_needs_a_missing_feature_is_refused_before_the_running_version_unloads()
    {
        const string reason = "needs feature items.fuel, unavailable: symbol items/FuelTick: find[0]: 0 matches [symbol-missing]";
        var host = new FakeHost();
        Mod("fuel", "1.0.0");
        Mod("fuel-dep", "1.0.0", dependsOn: "\"fuel\": \">=1.0.0\"");
        using var mods = Manager(host);
        mods.LoadAll();
        var (fuel, dep) = (mods.Find("fuel")!, mods.Find("fuel-dep")!);

        Mod("fuel", "1.1.0", "\"tick\", \"items.fuel\"");
        _rows["tick"] = new("tick", CapabilityState.Available, CapabilityReason.None, "", "sigdb");
        var r = mods.ReloadCore("fuel");
        Assert.False(r.Ok);
        Assert.Equal("mod fuel 1.1.0 not loaded: " + reason + Stays, r.Message);  // no restart brings the symbol back
        StayedLoaded(mods, host, fuel, dep);
        Assert.True(host.Has(r.Message), host.Dump());

        // a dependent's new version: the reload of what it depends on is refused the same way, and names the dependent
        Mod("fuel", "1.2.0");
        Mod("fuel-dep", "1.1.0", "\"items.fuel\"", "\"fuel\": \">=1.0.0\"");
        r = mods.ReloadCore("fuel");
        Assert.False(r.Ok);
        Assert.Equal("mod fuel-dep 1.1.0 not loaded: " + reason + Stays, r.Message);
        StayedLoaded(mods, host, fuel, dep);

        // without the feature the reload goes ahead as before
        Mod("fuel-dep", "1.1.0", dependsOn: "\"fuel\": \">=1.0.0\"");
        r = mods.ReloadCore("fuel");
        Assert.True(r.Ok, r.Message);
        Assert.Equal("1.2.0", mods.Find("fuel")!.Manifest.Version);
        Assert.Equal("1.1.0", mods.Find("fuel-dep")!.Manifest.Version);
    }

    // The first PiecePlacingEvent listener added while a world runs makes its row pending, and the row keeps the session
    // flag until the process ends, also once its hook is in and after the listener is gone.
    [Theory]
    [InlineData(CapabilityState.Pending)]
    [InlineData(CapabilityState.Available)]
    public void A_row_that_a_listener_made_session_dependent_says_that_a_restart_clears_it(CapabilityState now)
    {
        var host = new FakeHost();
        Mod("builder", "1.0.0");
        using var mods = Manager(host);
        mods.LoadAll();
        Mod("builder", "1.1.0", "\"events.build.pieces\"");
        var r = mods.ReloadCore("builder");
        Assert.True(r.Ok, r.Message);  // the row is still fixed when the first version with the listener loads
        var running = mods.Find("builder")!;
        lock (host.Lines) host.Lines.Clear();

        _rows["events.build.pieces"] = new("events.build.pieces", now, now == CapabilityState.Pending ? CapabilityReason.Session : CapabilityReason.None,
            now == CapabilityState.Pending ? "hook installation waits for the server world's Pre" : "", "kiln.decisions") { SessionDependent = true };
        r = mods.ReloadCore("builder");
        Assert.False(r.Ok);
        Assert.StartsWith("mod builder 1.1.0 not loaded: requires events.build.pieces, which depends on the session (", r.Message);
        Assert.EndsWith("Check Capabilities.Is(\"events.build.pieces\") at run time instead" + Restart + Stays, r.Message);
        StayedLoaded(mods, host, running);
    }

    // A row only a service reports is not there when a start checks the manifests (or pending already): no restart helps.
    [Theory]
    [InlineData("\"items.moves\"")]
    [InlineData("\"events.build.pieces\", \"items.moves\"")]
    [InlineData("\"events.build.pieces\", \"items.fuel\"")]
    public void A_restart_is_not_promised_when_it_would_not_help(string features)
    {
        var host = new FakeHost();
        Mod("mover", "1.0.0");
        using var mods = Manager(host);
        mods.LoadAll();
        var running = mods.Find("mover")!;
        _rows["events.build.pieces"] = _rows["events.build.pieces"] with { SessionDependent = true };
        Mod("mover", "1.1.0", features);
        var r = mods.ReloadCore("mover");
        Assert.False(r.Ok);
        Assert.EndsWith(Stays, r.Message);
        Assert.DoesNotContain("restart", r.Message);
        StayedLoaded(mods, host, running);
    }

    // The worst report of a name is the row (kiln_caps.h): one that a reloading mod made hides the others, and goes with the mod.
    [Theory]
    [InlineData("mod:heater")]
    [InlineData("mod:heater-dep")]
    public void A_row_that_goes_with_the_unload_is_left_to_the_load(string source)
    {
        var host = new FakeHost();
        Mod("heater", "1.0.0");
        Mod("heater-dep", "1.0.0", dependsOn: "\"heater\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        _rows["heat.source"] = new("heat.source", CapabilityState.Unavailable, CapabilityReason.Faulted, "switched off", source);
        host.OnLine = line =>
        {
            if (line.StartsWith($"mod {source[4..]} unloaded", StringComparison.Ordinal))
                _rows["heat.source"] = new("heat.source", CapabilityState.Available, CapabilityReason.None, "", "sigdb");
        };
        Mod("heater", "1.1.0", "\"heat.source\"");
        var r = mods.ReloadCore("heater");
        Assert.True(r.Ok, r.Message);
        Assert.Equal("1.1.0", mods.Find("heater")!.Manifest.Version);
        Assert.NotNull(mods.Find("heater-dep"));
    }

    [Fact]
    public void A_row_that_a_mod_which_stays_holds_off_is_refused_before_the_unload()
    {
        var host = new FakeHost();
        Mod("heater", "1.0.0");
        Mod("other", "1.0.0");
        using var mods = Manager(host);
        mods.LoadAll();
        var before = mods.Mods.ToArray();
        _rows["heat.source"] = new("heat.source", CapabilityState.Unavailable, CapabilityReason.Faulted, "switched off", "mod:other");
        Mod("heater", "1.1.0", "\"heat.source\"");
        var r = mods.ReloadCore("heater");
        Assert.False(r.Ok);
        Assert.Equal("mod heater 1.1.0 not loaded: needs feature heat.source, unavailable: switched off [faulted]" + Stays, r.Message);
        StayedLoaded(mods, host, before);
    }

    [Theory]
    [InlineData("""{ "id": "app", "version": "1.1.0", "apiVersion": "9.0" }""", "mod app 1.1.0 not loaded: needs Kiln API 9.0; this Kiln provides API ")]
    [InlineData("""{ "id": "app", "version": "1.1.0", "apiVersion": "0.2", "dependencies": { "kiln": ">=9.0" } }""",
        "mod app 1.1.0 not loaded: needs Kiln >=9.0; this is Kiln 0.1.0-dev")]
    [InlineData("""{ "id": "app", "version": """, "mod folder app not loaded: ")]
    [InlineData(null, "mod folder app not loaded: ")]
    public void A_manifest_this_process_can_never_load_is_refused_before_the_running_version_unloads(string? json, string message)
    {
        var host = new FakeHost();
        var dir = Mod("app", "1.0.0");
        Mod("app-dep", "1.0.0", dependsOn: "\"app\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        var before = mods.Mods.ToArray();
        if (json is null) Directory.Delete(dir, recursive: true);  // as a deleted package: the loaded version stays in use
        else File.WriteAllText(Path.Combine(dir, Manifest.FileName), json);
        var r = mods.ReloadCore("app");
        Assert.False(r.Ok);
        Assert.StartsWith(message, r.Message);
        Assert.EndsWith(Stays, r.Message);
        Assert.DoesNotContain("..", r.Message);
        StayedLoaded(mods, host, before);
    }

    // Another mod can still cure these: the mod that could not load for want of one comes back by itself with it. They stay the
    // load's to check, after the unload, as before.
    [Fact]
    public void A_missing_dependency_stays_the_loads_to_refuse_and_its_arrival_brings_the_new_version_back()
    {
        var host = new FakeHost();
        Mod("app", "1.0.0");
        using var mods = Manager(host);
        mods.LoadAll();
        Mod("app", "1.1.0", dependsOn: "\"lib\": \">=1.0.0\"");
        var r = mods.ReloadCore("app");
        Assert.False(r.Ok);
        Assert.Equal("missing dependency lib >=1.0.0", r.Message);
        Assert.Null(mods.Find("app"));
        Assert.True(mods.TryLoad(Mod("lib", "1.0.0"), out var error), error);
        Assert.Equal("1.1.0", mods.Find("app")!.Manifest.Version);
    }

    // A mod that is not loaded has no running version to keep: its reload is a load, with the load's message.
    [Fact]
    public void A_reload_of_a_mod_that_is_not_loaded_keeps_the_resolvers_words()
    {
        var host = new FakeHost();
        Mod("fuel", "1.0.0", "\"items.fuel\"");
        using var mods = Manager(host);
        mods.LoadAll();
        var r = mods.ReloadCore("fuel");
        Assert.False(r.Ok);
        Assert.Equal("needs feature items.fuel, unavailable: symbol items/FuelTick: find[0]: 0 matches [symbol-missing]", r.Message);
        Assert.Equal(ModState.Failed, Kiln.Mods.Get("fuel")!.State);
    }
}
