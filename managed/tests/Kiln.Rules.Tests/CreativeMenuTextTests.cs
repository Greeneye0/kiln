// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Kiln.Rules.Tests;

// The creative menu's words (AlphaNovaLight: it "looks like I'm reading data"): plain names, headings, one line of help,
// values with their units, and why a power cannot be switched on. The drawing is not tested; what it says, and what each
// control still asks the server for, is.
public sealed partial class CreativeMenuTextTests
{
    private static CreativeEffectState Effect(string name, bool requested = false, string effective = "", string restore = "",
        string? locked = null, bool others = false) =>
        new(name, CreativeEffects.Find(name)!.Label, requested, effective, restore, locked, others);

    // ---- groups, names and help ----

    [Fact]
    public void EveryEffectIsUnderExactlyOneHeading_AndEveryHeadingHasOne()
    {
        var groups = CreativeEffects.All.Select(e => CreativeText.GroupOf(e.Name)).ToArray();
        Assert.Equal(CreativeEffects.All.Select(e => e.Name).Order(), CreativeText.Grouped.Order());  // none left to the default heading
        Assert.Equal(CreativeText.GroupOrder.Order(), groups.Distinct().Order());
        Assert.Equal(Enum.GetValues<CreativeGroup>().Order(), CreativeText.GroupOrder.Order());
        Assert.Equal(["Building and mining", "Crafting and items", "Player", "Flying and gliding"], CreativeText.GroupOrder.Select(CreativeText.GroupName));
        // the effects a player looks for by name
        Assert.Equal(CreativeGroup.Crafting, CreativeText.GroupOf("free-crafting"));
        Assert.Equal(CreativeGroup.Crafting, CreativeText.GroupOf("no-consume"));
        Assert.Equal(CreativeGroup.Building, CreativeText.GroupOf("building-costs"));
        Assert.Equal(CreativeGroup.Building, CreativeText.GroupOf("mining"));
        Assert.Equal(CreativeGroup.Player, CreativeText.GroupOf("invulnerability"));
        Assert.Equal(CreativeGroup.Movement, CreativeText.GroupOf("glider-steering"));
    }

    [Fact]
    public void EveryEffectHasAPlainNameAndOneShortLineOfHelp()
    {
        foreach (var e in CreativeEffects.All)
        {
            var label = CreativeText.Label(e.Name);
            var help = CreativeText.Help(e.Name);
            Assert.False(label.Contains("creative.", StringComparison.Ordinal) || label.Length == 0, $"{e.Name}: label '{label}'");
            Assert.False(help.Contains("creative.", StringComparison.Ordinal) || help.Length == 0, $"{e.Name}: help '{help}'");
            Assert.Equal(e.Label, label);  // the server's English and the menu's English are one text
            Assert.True(help.Length <= 130, $"{e.Name}: help is {help.Length} characters");
            Assert.EndsWith(".", help);
            // no ids, no rule fields, no developer wording
            Assert.DoesNotMatch(@"[a-z][A-Z]", help);
            foreach (var dev in new[] { "hook", "rules.json", "kiln.", "=", "_" }) Assert.DoesNotContain(dev, help);
        }
        Assert.Equal("Free crafting", CreativeText.Label("free-crafting"));
        Assert.Equal("Crafting takes no ingredients.", CreativeText.Help("free-crafting"));
    }

    // ---- why one cannot be switched on ----

    [Theory]
    [InlineData("Excluded by the Creative preset (no granting value to restore).", "This server's creative setup leaves it out.")]
    [InlineData("Required execution support is unavailable for flyAnywhere.", "This version of the game can't do it yet.")]
    [InlineData("Server policy denies invulnerable.", "This server doesn't allow it.")]
    [InlineData("Server limits or another rule deny minStamina.", "A server limit or another rule blocks it.")]
    [InlineData("Server numeric limits remove this entire Creative effect.", "The server's limits cancel it out.")]
    [InlineData("something a newer server says", "It isn't available here.")]
    public void EveryReasonTheServerGivesIsSaidInPlainWords(string locked, string plain)
    {
        Assert.Equal(plain, CreativeText.Why(locked, true));
    }

    [Fact]
    public void NoReasonWhenCreativeModeIsOffOrNothingIsLocked()
    {
        Assert.Null(CreativeText.Why(null, true));
        Assert.Null(CreativeText.Why("Server policy denies invulnerable.", false));  // the page says "turn creative mode on" instead
    }

    [Fact]
    public void TheClientRecognisesTheReasonsTheServerActuallyWrites()
    {
        // CreativeEffect.Denial and NumericPolicyDenial build their text from CreativeWhy: the menu cannot drift from them
        var preset = CreativeEffects.Find("stamina")!.Denial(new PlayerRules(), EffectiveRules.None(new EntityId(1)));
        Assert.StartsWith(CreativeWhy.Preset, preset);
        Assert.Equal("This server's creative setup leaves it out.", CreativeText.Why(preset, true));
    }

    // ---- values with units ----

    [Theory]
    [InlineData("building-costs", "buildCost=0, buildRefund=0", "cost: free, refunds: none")]
    [InlineData("building-costs", "buildCost=0.5, buildRefund=1", "cost: 50%")]
    [InlineData("building-costs", "buildCost=1, buildRefund=0.25", "refunds: 25%")]
    [InlineData("building-costs", "buildCost=1, buildRefund=1", null)]
    [InlineData("mining", "digDamage=1000", "instant")]
    [InlineData("mining", "digDamage=3", "3x damage")]
    [InlineData("mining", "digDamage=1", null)]
    [InlineData("invulnerability", "invulnerable=on, minHealth=1", "health always full")]
    [InlineData("invulnerability", "invulnerable=on, minHealth=0.5", "health at least 50%")]
    [InlineData("invulnerability", "invulnerable=on, minHealth=0", null)]
    [InlineData("invulnerability", "invulnerable=off, minHealth=0", null)]
    [InlineData("stamina", "minStamina=1", "always full")]
    [InlineData("stamina", "minStamina=0.25", "at least 25%")]
    [InlineData("stamina", "minStamina=0", null)]
    [InlineData("mana", "minMana=1", "always full")]
    [InlineData("shroud-timer", "freezeShroudTimer=on, minShroudTime=1", "always full")]
    [InlineData("shroud-timer", "freezeShroudTimer=on, minShroudTime=0", null)]
    [InlineData("glider-sink", "glideSink=0", "holds its height")]
    [InlineData("glider-sink", "glideSink=0.5", "sinks at 50%")]
    [InlineData("glider-sink", "glideSink=1", null)]
    [InlineData("character-flight", "characterFlight=Unlimited", "anywhere")]
    [InlineData("character-flight", "characterFlight=BuildingArea", "building areas only")]
    [InlineData("character-flight", "characterFlight=BuildingArea; outside a verified building area: flight inactive", "building areas only")]
    [InlineData("character-flight", "characterFlight=Off", null)]
    [InlineData("free-crafting", "freeCrafting=on", null)]
    [InlineData("glider-boost", "glideBoost={\"thrust\":1.5,\"maxSpeed\":35}", null)]
    [InlineData("water", "water=game", null)]
    public void AValueIsSaidWithItsUnitAndOnlyWhenItDiffersFromTheGames(string effect, string display, string? expected)
    {
        Assert.Equal(expected, CreativeText.Value(effect, display));
    }

    // ---- the rows ----

    [Fact]
    public void ARowShowsWhetherItIsOnAndWhetherItCanBeSwitched()
    {
        CreativeEffectState[] state =
        [
            Effect("free-crafting", requested: true, effective: "freeCrafting=on", restore: "freeCrafting=on"),
            Effect("stamina", requested: false, effective: "minStamina=0", restore: "minStamina=0.5"),
            Effect("invulnerability", requested: false, locked: "Server policy denies invulnerable."),
            Effect("no-fall", requested: true, locked: "Server policy denies noFallDamage."),
            Effect("mana", requested: true, effective: "minMana=1", restore: "minMana=1", others: true),
        ];
        var rows = CreativeText.Powers(state, active: true).ToDictionary(r => r.Name);
        Assert.Equal(state.Select(s => s.Name), CreativeText.Powers(state, true).Select(r => r.Name));  // the server's order
        Assert.True(rows["free-crafting"] is { On: true, CanToggle: true, Why: null, Shared: false, Group: CreativeGroup.Crafting });
        Assert.True(rows["stamina"] is { On: false, CanToggle: true, Value: "turns on as: at least 50%" });
        Assert.True(rows["invulnerability"] is { On: false, CanToggle: false, Why: "This server doesn't allow it." });
        // on, so it can still be withdrawn, but blocked: a ticked box alone would say it works
        Assert.True(rows["no-fall"] is { On: true, CanToggle: true, Why: "This server doesn't allow it." });
        Assert.True(rows["mana"] is { On: true, Shared: true, Value: "always full" });
        Assert.Equal("Free crafting", rows["free-crafting"].Label);
        Assert.Equal("Crafting takes no ingredients.", rows["free-crafting"].Help);
    }

    [Fact]
    public void APowerThatIsOnButDoesNothingSaysWhy()
    {
        // a game update the hooks no longer match, a service this server lacks: Creative still asks for it, nothing grants it
        var rows = CreativeText.Powers(
        [
            Effect("building-costs", requested: true, effective: "buildCost=game, buildRefund=game", restore: "buildCost=0, buildRefund=0",
                locked: "Required execution support is unavailable for buildCost."),
            Effect("mining", requested: true, effective: "digDamage=game", restore: "digDamage=1000",
                locked: "Server numeric limits remove this entire Creative effect."),
            Effect("free-crafting", requested: true, effective: "freeCrafting=on", restore: "freeCrafting=on"),
        ], active: true).ToDictionary(r => r.Name);
        Assert.True(rows["building-costs"] is { On: true, CanToggle: true, Value: null, Why: "This version of the game can't do it yet." });
        Assert.True(rows["mining"] is { On: true, CanToggle: true, Why: "The server's limits cancel it out." });
        Assert.True(rows["free-crafting"] is { On: true, Why: null });
    }

    [Fact]
    public void CharacterFlightLeftOutOfThePresetIsNotCalledUnavailable_ItsModePickerSwitchesItOn()
    {
        // the built-in preset has no flight mode until one is picked (rules.md: "absent/locked until selected"), and the
        // picker under this row picks one: "This server's creative setup leaves it out" above it would be wrong
        const string Preset = "Excluded by the Creative preset (no granting value to restore).";
        var row = CreativeText.Powers([Effect("character-flight", effective: "characterFlight=Off", restore: "characterFlight=game", locked: Preset)], true).Single();
        Assert.True(row is { On: false, CanToggle: false, Why: null, Value: null });
        // a real reason still shows, and every other power left out of the preset still says so
        Assert.Equal("This server doesn't allow it.",
            CreativeText.Powers([Effect("character-flight", locked: "Server policy denies characterFlight.")], true).Single().Why);
        Assert.Equal("This server's creative setup leaves it out.", CreativeText.Powers([Effect("no-clip", locked: Preset)], true).Single().Why);
    }

    [Fact]
    public void WithCreativeModeOffNothingCanBeSwitchedAndNoReasonIsGiven()
    {
        var rows = CreativeText.Powers([Effect("free-crafting", requested: true, locked: "Creative mode is not active.")], active: false);
        var row = Assert.Single(rows);
        Assert.False(row.On);
        Assert.False(row.CanToggle);
        Assert.Null(row.Why);
        Assert.Null(row.Value);
    }

    [Fact]
    public void ASwitchJustClickedShowsWhatWasAskedForUntilTheServerAnswersOrAWhileHasPassed()
    {
        var off = new[] { Effect("free-crafting", requested: false, restore: "freeCrafting=on") };
        var asked = new Dictionary<string, (bool Want, long At)> { ["free-crafting"] = (true, 1000) };
        Assert.True(CreativeText.Powers(off, true, asked, now: 1200).Single().On);                        // just clicked
        Assert.False(CreativeText.Powers(off, true, asked, now: 1000 + CreativeText.PendingMs).Single().On);  // never stuck
        Assert.True(CreativeText.Powers([Effect("free-crafting", requested: true)], true, asked, now: 1200).Single().On);
        Assert.False(CreativeText.Powers(off, false, asked, now: 1200).Single().On);                       // creative mode is off
        Assert.True(CreativeText.Shown(false, (true, 10), 20));
        Assert.True(CreativeText.Shown(true, (false, 10), 10 + CreativeText.PendingMs));  // an answer that never agrees does not stick
        Assert.True(CreativeText.Shown(true, null, 20));
    }

    // ---- every control still asks for the same rule ----

    [Fact]
    public void EveryEffectIsStillSwitchedByItsOwnStableId()
    {
        string[] expected =
        [
            "building-flight:1:FlyAnywhere+FlightCarriesBody", "build-outside:2:BuildOutsideBases+KeepBuildsOutsideBases",
            "no-build-zones:3:IgnoreNoBuildZones", "near-enemies:4:IgnoreEnemiesNearby", "build-in-shroud:5:BuildInShroud",
            "base-permissions:6:IgnoreBasePermissions", "building-costs:7:BuildCost+BuildRefund", "free-crafting:8:FreeCrafting",
            "no-consume:9:KeepConsumables", "mining:10:DigDamage", "invulnerability:11:Invulnerable+MinHealth",
            "no-fall:12:NoFallDamage", "stamina:13:MinStamina", "mana:14:MinMana", "shroud-timer:15:FreezeShroudTimer+MinShroudTime",
            "unlimited-gliding:16:UnlimitedGliding", "glider-sink:17:GlideSink", "glider-boost:18:GlideBoost",
            "glider-steering:19:GlideSteer", "water:20:Water", "character-flight:21:CharacterFlight+CharacterFlightTakeoff+FlightPose+FlightVerticalSpeed+FlightVerticalSprintFactor", "no-clip:22:NoClip",
        ];
        Assert.Equal(expected, CreativeEffects.All.Select(e => $"{e.Name}:{e.Id}:{string.Join('+', e.Fields.Select(f => f.Name))}"));
        foreach (var e in CreativeEffects.All)
        {
            Assert.Equal(new CreativeRequest(CreativeAsk.Effect, Item: e.Id, Count: 1), CreativeMenu.EffectRequest(e.Name, true));
            Assert.Equal(new CreativeRequest(CreativeAsk.Effect, Item: e.Id, Count: 0), CreativeMenu.EffectRequest(e.Name, false));
            Assert.True(CreativeNet.ValidEffectRequest(CreativeMenu.EffectRequest(e.Name, true)));
        }
    }

    [Fact]
    public void TimeCycleFlightAndCreativeModeAskForWhatTheyAlwaysDid()
    {
        Assert.Equal(new CreativeRequest(CreativeAsk.Time, Value: 15), CreativeMenu.TimeRequest(15));
        Assert.Equal(new CreativeRequest(CreativeAsk.Cycle, Count: (int)TimeCycle.Stopped), CreativeMenu.CycleRequest(TimeCycle.Stopped));
        Assert.Equal(new CreativeRequest(CreativeAsk.Cycle, Count: (int)TimeCycle.Fast), CreativeMenu.CycleRequest(TimeCycle.Fast));
        Assert.Equal(new CreativeRequest(CreativeAsk.Cycle, Count: (int)TimeCycle.Normal), CreativeMenu.CycleRequest(TimeCycle.Normal));
        Assert.Equal(new CreativeRequest(CreativeAsk.Flight, Count: 2), CreativeMenu.FlightRequest(2));
        Assert.Equal(new CreativeRequest(CreativeAsk.Creative, Count: 1), CreativeMenu.CreativeModeRequest(true));
        Assert.Equal(new CreativeRequest(CreativeAsk.Creative, Count: 0), CreativeMenu.CreativeModeRequest(false));
    }

    [Fact]
    public void TheMapChoicesAreStillTheSameFourReveals()
    {
        Assert.Equal([("The game's", RulesNative.MapDefault, 0f), ("200 m", RulesNative.MapRadius, 200f), ("400 m", RulesNative.MapRadius, 400f),
            ("Whole map", RulesNative.MapWhole, 0f)], CreativeMap.Choices);
    }

    [Fact]
    public void ACategoryIsNamedForThePlayerNotByItsEnumName()
    {
        Assert.Equal("Building", CreativeMenu.CategoryName(ItemCategory.BuildTools));
        Assert.Equal("Instruments", CreativeMenu.CategoryName(ItemCategory.Instrument));
        Assert.Equal("Fishing", CreativeMenu.CategoryName(ItemCategory.FishingRod));
        Assert.All(Enum.GetValues<ItemCategory>(), c => Assert.DoesNotContain("creative.", CreativeMenu.CategoryName(c)));
    }

    // ---- every language ships every word ----

    private static string Root([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    private static Dictionary<string, string> Flatten(string file)
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        void Walk(string prefix, JsonElement e)
        {
            foreach (var p in e.EnumerateObject())
            {
                var key = prefix.Length == 0 ? p.Name : prefix + "." + p.Name;
                if (p.Value.ValueKind == JsonValueKind.Object) Walk(key, p.Value);
                else table[key] = p.Value.GetString()!;
            }
        }
        Walk("", doc.RootElement);
        return table;
    }

    [GeneratedRegex(@"\{([^{}:]+)(?::[^{}]*)?\}")]
    private static partial Regex Placeholder();

    [Fact]
    public void EveryLanguageKilnShipsHasEveryWordOfTheCreativeMenu()
    {
        var dir = Path.Combine(Root(), "runtime", "locales");
        var en = Flatten(Path.Combine(dir, "en.json")).Where(p => p.Key.StartsWith("creative.", StringComparison.Ordinal)).ToDictionary(p => p.Key, p => p.Value);
        // the words this code asks for, by name
        foreach (var e in CreativeEffects.All)
        {
            var key = "creative.power." + e.Name.Replace('-', '_');
            Assert.True(en.ContainsKey(key + ".label"), key + ".label");
            Assert.True(en.ContainsKey(key + ".help"), key + ".help");
        }
        foreach (var g in Enum.GetValues<CreativeGroup>()) Assert.True(en.ContainsKey("creative.group." + g.ToString().ToLowerInvariant()), g.ToString());
        var files = Directory.EnumerateFiles(dir, "*.json").Where(f => Path.GetFileName(f) != "en.json").ToArray();
        Assert.Equal(10, files.Length);  // de es fr it ja ko pl pt-BR ru zh-CN
        var problems = new List<string>();
        foreach (var file in files)
        {
            var table = Flatten(file);
            foreach (var (key, text) in en)
            {
                if (!table.TryGetValue(key, out var mine)) { problems.Add($"{Path.GetFileName(file)}: no '{key}'"); continue; }
                var a = Placeholder().Matches(text).Select(m => m.Groups[1].Value.Trim()).ToHashSet();
                var b = Placeholder().Matches(mine).Select(m => m.Groups[1].Value.Trim()).ToHashSet();
                if (!a.SetEquals(b)) problems.Add($"{Path.GetFileName(file)}: '{key}' has {{{string.Join("}, {", b.Order())}}}, English {{{string.Join("}, {", a.Order())}}}");
                if (mine.Trim().Length == 0) problems.Add($"{Path.GetFileName(file)}: '{key}' is empty");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems.Take(40)) + (problems.Count > 40 ? $"\n... and {problems.Count - 40} more" : ""));
    }
}
