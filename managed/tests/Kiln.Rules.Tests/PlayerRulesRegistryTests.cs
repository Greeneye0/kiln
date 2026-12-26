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
    public void GlideTurnRoundTripsThroughThePresetRegistry()
    {
        File.WriteAllText(Path.Combine(_dir, "gliders.json"),
            """{"glideTurn":{"factor":1.5,"factorWhileBack":3,"diveOnHeldForward":true}}""");
        _fake.EchoEntries = true;
        var original = RulesApi.Preset("gliders")!;
        var entry = _fake.Entries["server:gliders"]!;
        Assert.Equal(1.5, entry["glideTurn.factor"]!.GetValue<double>());
        Assert.Equal(3.0, entry["glideTurn.factorWhileBack"]!.GetValue<double>());
        Assert.True(entry["glideTurn.diveOnHeldForward"]!.GetValue<bool>());
        // Kiln's creative preset names none of them
        Assert.NotNull(RulesApi.Preset("creative"));
        var creative = _fake.Entries["kiln:creative"]!.AsObject();
        Assert.False(creative.ContainsKey("glideTurn.factor") || creative.ContainsKey("glideTurn.factorWhileBack") || creative.ContainsKey("glideTurn.diveOnHeldForward"));

        // A data pack edits the struct's fields (including 0 and below) and adds glideTurn to a preset that had none
        entry["glideTurn.factor"] = 2.5;
        entry["glideTurn.factorWhileBack"] = -1.0;
        entry["glideTurn.diveOnHeldForward"] = false;
        Push();
        Assert.Equal(new GlideTurnRule { Factor = 2.5, FactorWhileBack = -1.0, DiveOnHeldForward = false }, RulesApi.Preset("gliders")!.GlideTurn);

        File.WriteAllText(Path.Combine(_dir, "plain-gliders.json"), """{"buildCost":0.5}""");
        Assert.Null(RulesApi.Preset("plain-gliders")!.GlideTurn);
        var plain = _fake.Entries["server:plain-gliders"]!;
        plain["glideTurn.factorWhileBack"] = 2.0;
        Push();
        Assert.Equal(new GlideTurnRule { FactorWhileBack = 2.0 }, RulesApi.Preset("plain-gliders")!.GlideTurn);

        // An unreadable value keeps the preset's own values
        entry = _fake.Entries["server:gliders"]!;
        entry["glideTurn.factor"] = "fast";
        Push();
        Assert.Equal(original, RulesApi.Preset("gliders"));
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
        Assert.Equal("unlimited", entry["characterFlight"]!.GetValue<string>());  // a field since 1.0 too (below)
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

    private void Push() => DeclaredWatchers.Dispatch("kiln:playerRules", ((DeclaredNative.IBackend)_fake).Resolved("kiln:playerRules").Text);

    // since 1.0 (schema 0.1.6): characterFlight and characterFlightTakeoff by the registry's lowerCamel names (the C# enums'
    // names), freeCrafting a switch; Registries.Declared reads back what the preset sets, and an edit comes back as the rules'
    // own value through Rules.Preset
    [Fact]
    public void CharacterFlightTakeoffAndFreeCraftingRoundTripThroughThePresetRegistry()
    {
        File.WriteAllText(Path.Combine(_dir, "flight-modes.json"),
            """{"characterFlight":"BuildingArea","characterFlightTakeoff":"Jump","freeCrafting":false,"buildCost":0.5}""");
        _fake.EchoEntries = true;
        var original = RulesApi.Preset("flight-modes")!;
        var entry = _fake.Entries["server:flight-modes"]!;
        Assert.Equal("buildingArea", entry["characterFlight"]!.GetValue<string>());
        Assert.Equal("jump", entry["characterFlightTakeoff"]!.GetValue<string>());
        Assert.False(entry["freeCrafting"]!.GetValue<bool>());
        // the get: the registry's own read gives the preset's values by the same names
        var declared = Registries.Declared("kiln:playerRules")!;
        Assert.Equal("buildingArea", declared.Value("server:flight-modes", "characterFlight")!.GetValue<string>());
        Assert.Equal("jump", declared.Value("server:flight-modes", "characterFlightTakeoff")!.GetValue<string>());
        Assert.False(declared.Value("server:flight-modes", "freeCrafting")!.GetValue<bool>());
        // Kiln's creative preset names none of them (/creative adds free crafting as an extra, not as the preset's)
        Assert.True(RulesApi.Preset("creative") is not null);
        var creative = _fake.Entries["kiln:creative"]!.AsObject();
        Assert.False(creative.ContainsKey("characterFlight") || creative.ContainsKey("characterFlightTakeoff") || creative.ContainsKey("freeCrafting"));

        // a pack's edits come back as the rules' own values
        entry["characterFlight"] = "unlimited";
        entry["characterFlightTakeoff"] = "flightKey";
        entry["freeCrafting"] = true;
        Push();
        Assert.Equal(original with { CharacterFlight = CharacterFlightMode.Unlimited, CharacterFlightTakeoff = CharacterFlightTakeoff.FlightKey, FreeCrafting = true },
            RulesApi.Preset("flight-modes"));
        // every value both ways: a preset's value gives its registry name, the name gives the value back
        foreach (var mode in Enum.GetValues<CharacterFlightMode>())
        {
            entry["characterFlight"] = Camel(mode.ToString());
            Push();
            Assert.Equal(mode, RulesApi.Preset("flight-modes")!.CharacterFlight);
        }
        foreach (var takeoff in Enum.GetValues<CharacterFlightTakeoff>())
        {
            entry["characterFlightTakeoff"] = Camel(takeoff.ToString());
            Push();
            Assert.Equal(takeoff, RulesApi.Preset("flight-modes")!.CharacterFlightTakeoff);
        }
        Assert.Equal(new[] { "off", "unlimited", "buildingArea" }, Enum.GetValues<CharacterFlightMode>().Select(m => Camel(m.ToString())));
        Assert.Equal(new[] { "jump", "flightKey" }, Enum.GetValues<CharacterFlightTakeoff>().Select(m => Camel(m.ToString())));
        foreach (var (mode, takeoff) in new[] { (CharacterFlightMode.Off, CharacterFlightTakeoff.FlightKey), (CharacterFlightMode.Unlimited, CharacterFlightTakeoff.Jump) })
        {
            var name = $"flight-{mode}-{takeoff}".ToLowerInvariant();
            File.WriteAllText(Path.Combine(_dir, name + ".json"), $$"""{"characterFlight":"{{mode}}","characterFlightTakeoff":"{{takeoff}}","freeCrafting":true}""");
            Assert.Equal(mode, RulesApi.Preset(name)!.CharacterFlight);
            var given = _fake.Entries["server:" + name]!;
            Assert.Equal((Camel(mode.ToString()), Camel(takeoff.ToString()), true),
                (given["characterFlight"]!.GetValue<string>(), given["characterFlightTakeoff"]!.GetValue<string>(), given["freeCrafting"]!.GetValue<bool>()));
        }
        entry = _fake.Entries["server:flight-modes"]!;

        // a name in any case is the enum's (kiln.content keeps the declared name; the binder reads either)
        entry["characterFlight"] = "BUILDINGAREA";
        entry["characterFlightTakeoff"] = "FlightKey";
        Push();
        Assert.Equal((CharacterFlightMode.BuildingArea, CharacterFlightTakeoff.FlightKey),
            (RulesApi.Preset("flight-modes")!.CharacterFlight, RulesApi.Preset("flight-modes")!.CharacterFlightTakeoff));
        // a name the rules do not know (a number, a comma list) keeps the preset's value; the other edits still apply
        entry["freeCrafting"] = true;
        foreach (var bad in new JsonNode[] { JsonValue.Create("sideways")!, JsonValue.Create("1")!, JsonValue.Create(1)!, JsonValue.Create("unlimited, buildingArea")!, JsonValue.Create("")! })
        {
            entry["characterFlight"] = bad.DeepClone();
            entry["characterFlightTakeoff"] = bad.DeepClone();
            Push();
            Assert.Equal(original with { FreeCrafting = true }, RulesApi.Preset("flight-modes"));
        }
        // a value the rules refuse elsewhere keeps the whole preset (as every refused value)
        entry["characterFlight"] = "unlimited";
        entry["buildCost"] = -1;
        Push();
        Assert.Equal(original, RulesApi.Preset("flight-modes"));
    }

    // A preset's value the enum does not define (a number in a server file: the JSON reader takes one) has no registry name: the
    // entry leaves it out, the preset keeps it, and the other presets' list is not refused for it.
    [Fact]
    public void AnUndefinedFlightModeIsLeftOutOfThePresetsEntry()
    {
        File.WriteAllText(Path.Combine(_dir, "odd-flight.json"), """{"characterFlight":7,"characterFlightTakeoff":9,"freeCrafting":true}""");
        _fake.EchoEntries = true;
        var preset = RulesApi.Preset("odd-flight")!;
        Assert.Equal((CharacterFlightMode)7, preset.CharacterFlight);
        var entry = _fake.Entries["server:odd-flight"]!.AsObject();
        Assert.False(entry.ContainsKey("characterFlight") || entry.ContainsKey("characterFlightTakeoff"));
        Assert.True(entry["freeCrafting"]!.GetValue<bool>());
        entry["freeCrafting"] = false;
        Push();
        Assert.Equal(preset with { FreeCrafting = false }, RulesApi.Preset("odd-flight"));
    }

    // An edit is the preset's value, so rules.json, the build's hooks and the player's game hold it exactly as they hold the
    // same value set in a preset: the same EffectiveRules and the same Denied reasons.
    [Fact]
    public void FlightAndFreeCraftingEditsAreHeldAsThePresetsOwnValues()
    {
        File.WriteAllText(Path.Combine(_dir, "edited.json"), """{"characterFlight":"Off","freeCrafting":false}""");
        _fake.EchoEntries = true;
        Assert.NotNull(RulesApi.Preset("edited"));
        var entry = _fake.Entries["server:edited"]!;
        entry["characterFlight"] = "unlimited";
        entry["characterFlightTakeoff"] = "flightKey";
        entry["freeCrafting"] = true;
        Push();
        var edited = RulesApi.Preset("edited")!;
        var preset = new PlayerRules { CharacterFlight = CharacterFlightMode.Unlimited, CharacterFlightTakeoff = CharacterFlightTakeoff.FlightKey, FreeCrafting = true };
        Assert.Equal(preset, edited);

        EffectiveRules Held(PlayerRules r, RulesLimits limits, uint hooks, bool keyReady) =>
            RulesRuntime.WithFlightKey(RulesCrafting.Supported(RulesMath.Combine(new EntityId(5), [(null, r)], limits), hooks), default, keyReady);
        void Same(RulesLimits limits, uint hooks, bool keyReady, CharacterFlightMode flight, CharacterFlightTakeoff takeoff, bool free, string[] denied)
        {
            var a = Held(edited, limits, hooks, keyReady);
            var b = Held(preset, limits, hooks, keyReady);
            Assert.True(a.SameAs(b) && a.Denied.SequenceEqual(b.Denied), $"{a} / {b}");
            Assert.Equal((flight, takeoff, free), (a.CharacterFlight, a.CharacterFlightTakeoff, a.FreeCrafting));
            Assert.Equal(denied, a.Denied);
        }
        const uint hooked = RulesNative.HookFlight | RulesNative.HookCraft;
        // rules.json's defaults: flight (allowed since 0.2.0-dev.33.27) and free crafting are the preset's to decide
        Same(RulesLimits.Default, hooked, true, CharacterFlightMode.Unlimited, CharacterFlightTakeoff.FlightKey, true, []);
        // the server turned flight off
        Same(new RulesPolicy { AllowCharacterFlight = false }.Limits, hooked, true, CharacterFlightMode.Off, CharacterFlightTakeoff.FlightKey, true, ["characterFlight"]);
        // the server allows flight and denies free crafting
        var limits = new RulesPolicy { AllowCharacterFlight = true, AllowFreeCrafting = false }.Limits;
        Same(limits, hooked, true, CharacterFlightMode.Unlimited, CharacterFlightTakeoff.FlightKey, false, ["freeCrafting"]);
        // a build without the hooks
        limits = new RulesPolicy { AllowCharacterFlight = true }.Limits;
        Same(limits, 0, true, CharacterFlightMode.Off, CharacterFlightTakeoff.FlightKey, false, ["freeCraftingUnavailable", "characterFlightUnavailable"]);
        // a player whose game has no flight key takes off by jumping
        Same(limits, hooked, false, CharacterFlightMode.Unlimited, CharacterFlightTakeoff.Jump, true, ["characterFlightTakeoffUnavailable"]);
        // all granted: the player's game gets free crafting with its other rules (kiln:rules message 0): joinedClient now
        var granted = Held(edited, limits, hooked, true);
        Assert.Equal(CharacterFlightMode.Unlimited, granted.CharacterFlight);
        Assert.Empty(granted.Denied);
        var sent = RulesNet.PartOf(RulesNet.MessageOf(granted.Native));
        Assert.NotEqual(0u, sent.Flags & RulesNative.FreeCrafting);
        Assert.NotEqual(0u, sent.Flags & RulesNative.CharacterFlight);
        Assert.NotEqual(0u, sent.Flags & RulesNative.FlightKey);
    }

    // A data pack that sets all six of 0.1.6's fields at once: each comes back as the preset's own value.
    [Fact]
    public void APackSettingEveryFieldOfSchema016ReachesThePreset()
    {
        File.WriteAllText(Path.Combine(_dir, "all-016.json"), """{"buildCost":1}""");
        _fake.EchoEntries = true;
        var original = RulesApi.Preset("all-016")!;
        var entry = _fake.Entries["server:all-016"]!;
        entry["flightPose"] = "levitate";
        entry["flightVerticalSpeed"] = 4;
        entry["flightVerticalSprintFactor"] = 1.5;
        entry["characterFlight"] = "buildingArea";
        entry["characterFlightTakeoff"] = "flightKey";
        entry["freeCrafting"] = true;
        Push();
        Assert.Equal(original with
        {
            FlightPose = FlightPose.Levitate, FlightVerticalSpeed = 4, FlightVerticalSprintFactor = 1.5,
            CharacterFlight = CharacterFlightMode.BuildingArea, CharacterFlightTakeoff = CharacterFlightTakeoff.FlightKey, FreeCrafting = true,
        }, RulesApi.Preset("all-016"));
    }

    private static string Camel(string name) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name);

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
