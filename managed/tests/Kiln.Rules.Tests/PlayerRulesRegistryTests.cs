// SPDX-License-Identifier: MIT
// kiln:playerRules (PlayerRulesRegistry.cs; lane G13): the named rule sets are the registry's entries (kiln:creative for Kiln's,
// server:<file>), and Rules.Preset gives a preset with the registry's values; values the rules refuse keep the preset's.
extern alias rulesapi;
using System.Text.Json.Nodes;
using Kiln.Registry;
using Kiln.TestKit;
using RulesApi = rulesapi::Kiln.Rules;
using Xunit;
#pragma warning disable KILNX031

namespace Kiln.Rules.Tests;

[Collection("declared registries")]
public sealed class PlayerRulesRegistryTests : IDisposable
{
    private sealed class Fake : DeclaredNative.IBackend
    {
        public string Given = "";
        public JsonObject Entries = [];
        public bool EchoEntries;
        public string? Refusal;
        public int Publications;
        public (int Rc, string Text) Declare(ulong owner, string schema) => (0, "{}");
        (int Rc, string Text) DeclaredNative.IBackend.Entries(ulong owner, string registry, string entries)
        {
            Publications++;
            Given = entries;
            if (Refusal is not null) return (1, new JsonObject { ["error"] = Refusal }.ToJsonString());
            if (EchoEntries) Entries = JsonNode.Parse(entries)!.AsObject();
            return (0, """{"ok":true}""");
        }
        public (int Rc, string Text) Resolved(string registry) =>
            (0, new JsonObject { ["registry"] = registry, ["generation"] = 2, ["staged"] = true, ["entries"] = Entries.DeepClone() }.ToJsonString());
        public (int Rc, ulong Handle, string Text) Change(ulong owner, string ir) => (3, 0, "{}");
        public int Revert(ulong owner, ulong handle) => 2;
        public bool SubscribeAll(Action<string, string> fn) => true;
        public (int Rc, string Text) List() => (0, "{\"declared\":[]}");
    }

    private readonly Fake _fake = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-rules-declared-" + Guid.NewGuid().ToString("N"));
    private readonly string? _outer = RulesPresets.FolderOverride;
    public PlayerRulesRegistryTests()
    {
        Directory.CreateDirectory(_dir);
        RulesPresets.FolderOverride = _dir;
        DeclaredNative.TestBackend = _fake;
    }
    public void Dispose()
    {
        DeclaredNative.TestBackend = null;
        RulesPresets.FolderOverride = _outer;
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void APresetIsAnEntryAndTheRegistrysValuesComeBack()
    {
        File.WriteAllText(Path.Combine(_dir, "builders.json"), "{\"buildCost\": 0.5, \"flyAnywhere\": true}");
        Assert.Equal(0.5, RulesPresets.Get("builders")!.BuildCost);  // nothing resolved: the file's values
        var given = JsonNode.Parse(_fake.Given)!;
        Assert.Equal(0.5, given["server:builders"]!["buildCost"]!.GetValue<double>());
        Assert.True(given["kiln:creative"] is JsonObject);
        // a pack sets the builders' cost to 0 and asks a min health of 3 (refused by the rules: the preset's stays)
        _fake.Entries = new JsonObject
        {
            ["server:builders"] = new JsonObject { ["buildCost"] = 0.0, ["flyAnywhere"] = true },
            ["kiln:creative"] = new JsonObject { ["minHealth"] = 3.0 },
        };
        _fake.Given = "";
        DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);  // the registry's push
        var r = RulesPresets.Get("builders")!;
        Assert.Equal("", _fake.Given);  // the same presets: not given again
        Assert.Equal(0.0, r.BuildCost);
        Assert.True(r.FlyAnywhere);
        Assert.Equal(PlayerRules.Creative.MinHealth, RulesPresets.Get("creative")!.MinHealth);
    }

    [Fact]
    public void ViewDistancesArePublishedAndResolvedPerPresetAndInvalidEditsKeepThePreset()
    {
        File.WriteAllText(Path.Combine(_dir, "view-ranges.json"),
            """{"playerCompassDistance":500,"playerNameplateDistance":120,"playerNearDistance":80}""");
        var original = RulesApi.Preset("view-ranges")!;
        var given = JsonNode.Parse(_fake.Given)!["server:view-ranges"]!;
        Assert.Equal(500f, given["playerCompassDistance"]!.GetValue<float>());
        Assert.Equal(120f, given["playerNameplateDistance"]!.GetValue<float>());
        Assert.Equal(80f, given["playerNearDistance"]!.GetValue<float>());
        _fake.Entries = new JsonObject
        {
            ["server:view-ranges"] = new JsonObject { ["playerCompassDistance"] = 300f, ["playerNameplateDistance"] = 90f, ["playerNearDistance"] = 30f },
        };
        DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);
        var changed = RulesApi.Preset("view-ranges")!;
        Assert.Equal((300f, 90f, 30f), (changed.PlayerCompassDistance, changed.PlayerNameplateDistance, changed.PlayerNearDistance));
        _fake.Entries["server:view-ranges"]!["playerCompassDistance"] = 0;
        DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);
        Assert.Equal(original, RulesApi.Preset("view-ranges"));
    }

    [Fact]
    public void ActiveAltarRulesRoundTripThroughThePresetRegistry()
    {
        File.WriteAllText(Path.Combine(_dir, "altar.json"),
            """{"activeAltarPlacement":"BuildInWater","ignoreActiveAltarRemovalInhibitors":false}""");
        var initial = RulesApi.Preset("altar")!;
        var entry = JsonNode.Parse(_fake.Given)!["server:altar"]!;
        Assert.Equal("buildInWater", Assert.Single(entry["activeAltarPlacement"]!.AsArray())!.GetValue<string>());
        Assert.False(entry["ignoreActiveAltarRemovalInhibitors"]!.GetValue<bool>());
        _fake.Entries = new JsonObject
        {
            ["server:altar"] = new JsonObject
            {
                ["activeAltarPlacement"] = new JsonArray("requireFullCoverage", "buildInWater"),
                ["ignoreActiveAltarRemovalInhibitors"] = true,
            },
        };
        DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);
        var resolved = RulesApi.Preset("altar")!;
        Assert.Equal(initial.ActiveAltarPlacement | ActiveAltarPlacementRules.RequireFullCoverage, resolved.ActiveAltarPlacement);
        Assert.True(resolved.IgnoreActiveAltarRemovalInhibitors);
        _fake.Entries["server:altar"]!["activeAltarPlacement"] = new JsonArray();
        DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);
        Assert.Equal(ActiveAltarPlacementRules.None, RulesApi.Preset("altar")!.ActiveAltarPlacement);
    }

    [Fact]
    public void FlightPoseAndVerticalSpeedsRoundTripThroughThePresetRegistry()
    {
        File.WriteAllText(Path.Combine(_dir, "fliers.json"),
            """{"characterFlight":"Unlimited","flightPose":"Levitate","flightVerticalSpeed":3,"flightVerticalSprintFactor":2}""");
        _fake.EchoEntries = true;
        var original = RulesApi.Preset("fliers")!;
        // the preset's values, the pose by the registry's enum name
        var entry = _fake.Entries["server:fliers"]!;
        Assert.Equal("levitate", entry["flightPose"]!.GetValue<string>());
        Assert.Equal(3, entry["flightVerticalSpeed"]!.GetValue<double>());
        Assert.Equal(2, entry["flightVerticalSprintFactor"]!.GetValue<double>());
        Assert.Null(entry["characterFlight"]);  // not a field of the registry (yet)
        // a preset that names none of them gives none
        Assert.True(RulesApi.Preset("creative") is not null);
        var creative = _fake.Entries["kiln:creative"]!.AsObject();
        Assert.False(creative.ContainsKey("flightPose") || creative.ContainsKey("flightVerticalSpeed") || creative.ContainsKey("flightVerticalSprintFactor"));

        // a pack's edits come back as the rules' own values
        entry["flightPose"] = "hover";
        entry["flightVerticalSpeed"] = 5;
        entry["flightVerticalSprintFactor"] = 1;
        DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);
        var resolved = RulesApi.Preset("fliers")!;
        Assert.Equal(original with { FlightPose = FlightPose.Hover, FlightVerticalSpeed = 5, FlightVerticalSprintFactor = 1 }, resolved);
        foreach (var pose in Enum.GetValues<FlightPose>())
        {
            entry["flightPose"] = JsonNamingPolicyName(pose);
            DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);
            Assert.Equal(pose, RulesApi.Preset("fliers")!.FlightPose);
        }
        // a name the rules do not know (or a number) keeps the preset's pose; the other edits still apply
        foreach (var bad in new JsonNode[] { JsonValue.Create("sideways")!, JsonValue.Create("3")!, JsonValue.Create(1)! })
        {
            entry["flightPose"] = bad;
            DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);
            Assert.Equal(original with { FlightVerticalSpeed = 5, FlightVerticalSprintFactor = 1 }, RulesApi.Preset("fliers"));
        }
        // a speed the rules refuse keeps the whole preset (as every refused value)
        entry["flightPose"] = "none";
        entry["flightVerticalSpeed"] = -1;
        DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);
        Assert.Equal(original, RulesApi.Preset("fliers"));
    }

    private static string JsonNamingPolicyName(FlightPose pose) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(pose.ToString());

    [Fact]
    public void ResolvedToolSettingsReachEffectiveRulesWithinServerLimits()
    {
        File.WriteAllText(Path.Combine(_dir, "diggers.json"),
            """{"digRadius":2,"rakeRadius":0.25,"overgrowthRadius":4,"decayRadius":1.5,"mineAnyMaterial":false}""");
        _fake.EchoEntries = true;
        var original = RulesApi.Preset("diggers")!;
        var entry = _fake.Entries["server:diggers"]!;
        Assert.Equal(2, entry["digRadius"]!.GetValue<double>());
        Assert.Equal(0.25, entry["rakeRadius"]!.GetValue<double>());
        Assert.Equal(4, entry["overgrowthRadius"]!.GetValue<double>());
        Assert.Equal(1.5, entry["decayRadius"]!.GetValue<double>());
        Assert.False(entry["mineAnyMaterial"]!.GetValue<bool>());

        entry["digRadius"] = 3;
        entry["rakeRadius"] = 1.5;
        entry["overgrowthRadius"] = 0.5;
        entry["decayRadius"] = 4;
        entry["mineAnyMaterial"] = true;
        DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);
        var resolved = RulesApi.Preset("diggers")!;
        Assert.Equal(original with { DigRadius = 3, RakeRadius = 1.5, OvergrowthRadius = 0.5, DecayRadius = 4, MineAnyMaterial = true }, resolved);
        var limits = new RulesPolicy { MaxToolRadius = 2, AllowMineAnyMaterial = false }.Limits;
        var effective = RulesMath.Combine(new EntityId(5), [(null, resolved)], limits);
        var native = RulesNative.Of(RulesCrafting.Supported(effective, RulesNative.HookToolRadius | RulesNative.HookMineAny).Native);
        Assert.Equal((2f, 1.5f, 0.5f, 2f), (native.DigRadius, native.RakeRadius, native.OvergrowthRadius, native.DecayRadius));
        Assert.Equal(0u, native.Flags & RulesNative.MineAny);
        Assert.Contains("toolRadius", effective.Denied);
        Assert.Contains("mineAnyMaterial", effective.Denied);
    }

    [Fact]
    public void ARefusedPresetWarnsOncePerFailureAndSkipsEditsForAllPresets() =>
        CreativePauseTests.InIsolation(typeof(RefusalScenario), "diggers");

    // KilnHarness installs its backend for the lifetime of the assembly, including its tick-thread policy.
    private static class RefusalScenario
    {
        public static void Run(string name)
        {
            using var kiln = new KilnHarness();
            using var presets = new PlayerRulesRegistryTests();
            presets.CheckRefusal(kiln, name);
        }
    }

    private void CheckRefusal(KilnHarness kiln, string name)
    {
        var file = Path.Combine(_dir, name + ".json");
        File.WriteAllText(file, """{"digRadius":2}""");
        File.WriteAllText(Path.Combine(_dir, "builders.json"), """{"buildCost":1}""");
        var reason = $"server:{name}: kiln:playerRules has no field \"digRadius\"";
        _fake.Refusal = reason;
        _fake.Entries["server:builders"] = new JsonObject { ["buildCost"] = 0.5 };
        Assert.Equal(2, RulesApi.Preset(name)!.DigRadius);
        Assert.Equal(1, RulesApi.Preset("builders")!.BuildCost);
        Assert.Equal(2, _fake.Publications);
        var warning = Assert.Single(kiln.FindLogs(reason));
        Assert.Equal(LogLevel.Warn, warning.Level);
        Assert.Contains("all presets", warning.Text);

        _fake.Refusal = null;
        Assert.Equal(0.5, RulesApi.Preset("builders")!.BuildCost);
        File.WriteAllText(file, """{"digRadius":3}""");
        _fake.Refusal = reason;
        Assert.Equal(1, RulesApi.Preset("builders")!.BuildCost);
        Assert.Equal(2, kiln.FindLogs(reason).Count);
    }

    [Fact]
    public void APresetReadsTheFreshFileAndRetriesARefusedPublication()
    {
        const string name = "builders-reload";
        var file = Path.Combine(_dir, name + ".json");
        _fake.EchoEntries = true;
        File.WriteAllText(file, """{"buildCost":1}""");
        Assert.Equal(1.0, RulesApi.Preset(name)!.BuildCost);

        File.WriteAllText(file, """{"buildCost":101}""");
        _fake.Refusal = "binder entries refused";
        Assert.Equal(101.0, RulesApi.Preset(name)!.BuildCost);
        Assert.Equal(101.0, RulesApi.Preset(name)!.BuildCost);
        Assert.Equal(3, _fake.Publications);

        _fake.Refusal = null;
        Assert.Equal(101.0, RulesApi.Preset(name)!.BuildCost);
        Assert.Equal(101.0, RulesApi.Preset(name)!.BuildCost);
        Assert.Equal(4, _fake.Publications);
        Assert.Equal(101.0, _fake.Entries["server:builders-reload"]!["buildCost"]!.GetValue<double>());
    }
}
