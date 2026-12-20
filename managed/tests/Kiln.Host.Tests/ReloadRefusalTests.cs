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
        Assert.Equal("mod fuel-dep 1.1.0 not loaded: " + reason +
                     ". It depends on fuel, so fuel is not reloaded: the running versions stay loaded", r.Message);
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

    // Someone deletes a mod and updates the one it depends on while both run: the update goes in, and the deleted mod only unloads.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]  // only its kiln.mod.json: a folder half deleted
    public void A_dependent_that_is_gone_from_disk_stays_unloaded_and_does_not_hold_up_the_reload(bool folder)
    {
        var host = new FakeHost();
        Mod("fuel", "1.0.0");
        var gone = Mod("fuel-gone", "1.0.0", dependsOn: "\"fuel\": \"*\"");
        Mod("fuel-dep", "1.0.0", dependsOn: "\"fuel\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        Assert.Equal(3, mods.Mods.Count);
        var events = new List<ModReloadedEvent>();
        using var observer = Events.On<ModReloadedEvent>(events.Add);

        if (folder) Directory.Delete(gone, recursive: true);
        else File.Delete(Path.Combine(gone, Manifest.FileName));
        Mod("fuel", "1.1.0");
        var r = mods.ReloadCore("fuel");
        Assert.True(r.Ok, r.Message);
        Assert.Equal("reloaded fuel 1.1.0 with fuel-dep; fuel-gone stays unloaded: its files are gone from disk", r.Message);
        Assert.True(host.Has("Warn: reload fuel: " + r.Message), host.Dump());
        Assert.Equal(["fuel", "fuel-dep"], mods.Mods.Select(m => m.Id).Order());
        Assert.Contains("fuel-gone", r.Affected);
        Assert.Null(Kiln.Mods.Get("fuel-gone"));  // neither running nor on disk: no failed row
        mods.Pre(Tick(1), []);
        var told = Assert.Single(events);
        Assert.True(told.Ok);
        Assert.Equal(["fuel-dep"], told.Cascade);

        // said once, and the mod loads again when its files are back
        r = mods.ReloadCore("fuel");
        Assert.Equal("reloaded fuel 1.1.0 with fuel-dep", r.Message);
        Assert.True(mods.TryLoad(Mod("fuel-gone", "1.0.1", dependsOn: "\"fuel\": \"*\""), out var error), error);
        r = mods.ReloadCore("fuel");
        Assert.True(r.Ok, r.Message);
        Assert.Equal("1.0.1", mods.Find("fuel-gone")!.Manifest.Version);
    }

    // What needed the deleted mod fails for want of it, with the load's own message, and comes back with it.
    [Fact]
    public void What_depends_on_a_mod_gone_from_disk_is_told_apart_from_it()
    {
        var host = new FakeHost();
        Mod("fuel", "1.0.0");
        var one = Mod("gone-a", "1.0.0", dependsOn: "\"fuel\": \"*\"");
        var two = Mod("gone-b", "1.0.0", dependsOn: "\"fuel\": \"*\"");
        Mod("user", "1.0.0", dependsOn: "\"gone-a\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        Assert.Equal(4, mods.Mods.Count);
        Directory.Delete(one, recursive: true);
        Directory.Delete(two, recursive: true);
        Mod("fuel", "1.1.0");
        var r = mods.ReloadCore("fuel");
        Assert.False(r.Ok);  // a mod that is still installed did not come back
        Assert.StartsWith("reloaded fuel, but not all dependents came back: user; ", r.Message);
        Assert.Matches("; (gone-a, gone-b|gone-b, gone-a) stay unloaded: their files are gone from disk$", r.Message);
        Assert.Equal("1.1.0", Assert.Single(mods.Mods).Manifest.Version);
        Assert.Contains("missing dependency gone-a", Kiln.Mods.Get("user")!.Error);
        Assert.True(mods.TryLoad(Mod("gone-a", "1.0.0", dependsOn: "\"fuel\": \"*\""), out var error), error);
        Assert.NotNull(mods.Find("user"));
    }

    // Its files go while the reload waits for a call that is still inside the old version.
    [Fact]
    public void A_dependent_whose_files_go_while_the_unload_waits_does_not_fail_the_reload()
    {
        var host = new FakeHost();
        Mod("fuel", "1.0.0");
        var gone = Mod("fuel-gone", "1.0.0", dependsOn: "\"fuel\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        var held = true;
        mods.Find("fuel")!.ModContext.UnloadStarting += () => held ? "fixture call" : null;
        Mod("fuel", "1.1.0");
        var r = mods.ReloadCore("fuel");
        Assert.True(r.Ok, r.Message);
        Assert.Contains("its unload waits", r.Message);
        Directory.Delete(gone, recursive: true);
        held = false;
        mods.Pre(Tick(1), []);
        Assert.Equal("1.1.0", Assert.Single(mods.Mods).Manifest.Version);
        Assert.True(host.Has("Warn: reload fuel: reloaded fuel 1.1.0; fuel-gone stays unloaded: its files are gone from disk"), host.Dump());
    }

    // Switched off in the launcher while it runs (a .disabled file): what it would say about this process holds up nothing.
    [Fact]
    public void A_dependent_that_is_switched_off_does_not_hold_up_the_reload()
    {
        var host = new FakeHost();
        Mod("fuel", "1.0.0");
        var off = Mod("fuel-off", "1.0.0", dependsOn: "\"fuel\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        Mod("fuel-off", "1.1.0", "\"items.fuel\"", "\"fuel\": \"*\"");
        Mod("fuel", "1.1.0");
        Assert.False(mods.ReloadCore("fuel").Ok);  // on: refused
        Assert.Equal(2, mods.Mods.Count);
        File.WriteAllText(Path.Combine(off, ".disabled"), "");
        mods.ReloadCore("fuel");
        Assert.Equal("1.1.0", mods.Find("fuel")!.Manifest.Version);
        Assert.Null(mods.Find("fuel-off"));
    }

    // The symbols a mod ships, and the features its symbol file names, are rows from its OnLoad until it unloads: no load of it ever
    // finds them. Nor does it find those of a mod that depends on it, which loads after it.
    [Theory]
    [InlineData("sig/heater/Warm")]
    [InlineData("heater/Warm")]
    [InlineData("sig/heater-dep/Warm")]
    public void A_new_version_that_needs_a_symbol_only_the_unloading_mods_registered_is_refused_before_the_unload(string name)
    {
        var host = new FakeHost();
        Mod("heater", "1.0.0");
        Mod("heater-dep", "1.0.0", dependsOn: "\"heater\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        var before = mods.Mods.ToArray();
        _rows[name] = new(name, CapabilityState.Available, CapabilityReason.None, "", "sigdb");
        host.OnLine = line => { if (line.Contains(" unloaded", StringComparison.Ordinal)) _rows.Remove(name); };
        Mod("heater", "1.1.0", $"\"{name}\"");
        var r = mods.ReloadCore("heater");
        Assert.False(r.Ok);
        Assert.Equal($"mod heater 1.1.0 not loaded: needs feature {name}, unavailable: no capability of this name is registered [unknown]" +
                     Stays, r.Message);
        StayedLoaded(mods, host, before);
    }

    // A library and the mod that uses it are updated together, and the user's new version names something that only the library's new
    // version registers. The reload is not refused for it. The load checks features before it loads the first mod, so the user does
    // not come back with this reload (as before), the reply says so, and its own reload then brings it in.
    [Theory]
    [InlineData("sig/lib/New", null)]
    [InlineData("sig/lib/Fixed", "sigdb")]  // a symbol the running version ships, whose pattern only the new one has right
    [InlineData("lib/Ready", null)]
    [InlineData("lib.api", null)]           // a service
    [InlineData("heat.source", null)]       // any name nobody registered yet
    [InlineData("heat.source", "mod:lib")]
    public void A_dependent_that_needs_what_the_librarys_new_version_registers_does_not_hold_it_up(string name, string? off)
    {
        var host = new FakeHost();
        Mod("lib", "1.0.0");
        Mod("user", "1.0.0", dependsOn: "\"lib\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        if (off is not null) _rows[name] = new(name, CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "0 matches", off);
        host.OnLine = line =>
        {
            if (line.StartsWith("mod lib unloaded", StringComparison.Ordinal)) _rows.Remove(name);
            if (line.StartsWith("mod lib 1.1.0 loaded", StringComparison.Ordinal))
                _rows[name] = new(name, CapabilityState.Available, CapabilityReason.None, "", off ?? "mod:lib");
        };
        Mod("lib", "1.1.0");
        Mod("user", "1.1.0", $"\"{name}\"", "\"lib\": \"*\"");
        var r = mods.ReloadCore("lib");
        Assert.Equal("1.1.0", mods.Find("lib")!.Manifest.Version);
        Assert.False(r.Ok);
        Assert.Equal("reloaded lib, but not all dependents came back: user", r.Message);
        Assert.StartsWith($"needs feature {name}, unavailable: ", Kiln.Mods.Get("user")!.Error);

        r = mods.ReloadCore("user");
        Assert.True(r.Ok, r.Message);
        Assert.Equal("1.1.0", mods.Find("user")!.Manifest.Version);
    }

    // A row the library reported pending is refused for the rest of the process, but that is the library's doing, not its user's.
    [Fact]
    public void A_dependent_that_needs_a_session_row_of_the_library_does_not_hold_it_up()
    {
        var host = new FakeHost();
        Mod("lib", "1.0.0");
        Mod("user", "1.0.0", dependsOn: "\"lib\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        _rows["lib.ready"] = new("lib.ready", CapabilityState.Pending, CapabilityReason.Session, "no world", "mod:lib") { SessionDependent = true };
        Mod("lib", "1.1.0");
        Mod("user", "1.1.0", "\"lib.ready\"", "\"lib\": \"*\"");
        var r = mods.ReloadCore("lib");
        Assert.Equal("reloaded lib, but not all dependents came back: user", r.Message);
        Assert.Equal("1.1.0", mods.Find("lib")!.Manifest.Version);
    }

    // The library that has the row is itself a dependent of the mod that reloads.
    [Fact]
    public void A_dependents_need_of_another_dependent_is_left_to_the_load()
    {
        var host = new FakeHost();
        Mod("base", "1.0.0");
        Mod("mid", "1.0.0", dependsOn: "\"base\": \"*\"");
        Mod("top", "1.0.0", dependsOn: "\"mid\": \"*\"");
        using var mods = Manager(host);
        mods.LoadAll();
        Mod("base", "1.1.0");
        Mod("mid", "1.1.0", dependsOn: "\"base\": \"*\"");
        Mod("top", "1.1.0", "\"sig/mid/New\"", "\"mid\": \"*\"");
        var r = mods.ReloadCore("base");
        Assert.Equal("reloaded base, but not all dependents came back: top", r.Message);
        Assert.Equal(["base 1.1.0", "mid 1.1.0"], mods.Mods.Select(m => $"{m.Id} {m.Manifest.Version}"));
    }

    // What no other mod of the reload can bring still refuses it, and only that is named. The library's part would be missing at the
    // next start too, so no restart is promised.
    [Theory]
    [InlineData("\"sig/user/Own\"", "needs feature sig/user/Own, unavailable: ")]
    [InlineData("\"user/Own\"", "needs feature user/Own, unavailable: ")]
    [InlineData("\"user.ready\"", "needs feature user.ready, unavailable: ")]
    [InlineData("\"sig/lib/New\", \"items.fuel\"", "needs feature items.fuel, unavailable: symbol items/FuelTick: find[0]: 0 matches [symbol-missing]. It depends")]
    [InlineData("\"sig/lib/New\", \"events.build.pieces\"", "requires events.build.pieces, which depends on the session")]
    [InlineData("\"sig/lib/New\", \"heat.source\"", "needs feature heat.source, unavailable: switched off [faulted]. It depends")]
    public void A_dependent_that_can_never_load_for_its_own_reasons_still_refuses_the_reload(string features, string reason)
    {
        var host = new FakeHost();
        Mod("lib", "1.0.0");
        Mod("user", "1.0.0", dependsOn: "\"lib\": \"*\"");
        Mod("other", "1.0.0");
        using var mods = Manager(host);
        mods.LoadAll();
        var before = mods.Mods.ToArray();
        _rows["events.build.pieces"] = _rows["events.build.pieces"] with { SessionDependent = true };
        _rows["heat.source"] = new("heat.source", CapabilityState.Unavailable, CapabilityReason.Faulted, "switched off", "mod:other");
        Mod("lib", "1.1.0");
        Mod("user", "1.1.0", features, "\"lib\": \"*\"");
        var r = mods.ReloadCore("lib");
        Assert.False(r.Ok);
        Assert.StartsWith("mod user 1.1.0 not loaded: " + reason, r.Message);
        Assert.EndsWith(". It depends on lib, so lib is not reloaded: the running versions stay loaded", r.Message);
        Assert.DoesNotContain("restart", r.Message);
        Assert.DoesNotContain("sig/lib/New", r.Message);
        StayedLoaded(mods, host, before);
    }

    // A mod named like one of Kiln's own symbol areas, or like a native mod beside it: those rows stay when the mod unloads.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_symbol_of_the_same_area_that_is_not_the_mods_own_is_left_alone(bool native)
    {
        var host = new FakeHost();
        Mod("items", "1.0.0");
        if (native)
        {
            var drop = Directory.CreateDirectory(Path.Combine(Root, "native", "items")).FullName;
            File.WriteAllText(Path.Combine(drop, "native.json"), """{"format": 1, "id": "items", "version": "1.0.0", "dlls": ["a.dll"]}""");
        }
        using var mods = Manager(host);
        if (!native) host.Feature = name => name is "sig/items/Drop";
        mods.LoadAll();
        _rows["sig/items/Drop"] = new("sig/items/Drop", CapabilityState.Available, CapabilityReason.None, "", "sigdb");
        Mod("items", "1.1.0", "\"sig/items/Drop\"");
        var r = mods.ReloadCore("items");
        Assert.True(r.Ok, r.Message);
        Assert.Equal("1.1.0", mods.Find("items")!.Manifest.Version);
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
