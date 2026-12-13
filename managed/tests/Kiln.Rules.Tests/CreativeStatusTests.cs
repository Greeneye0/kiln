// SPDX-License-Identifier: MIT
extern alias rulesapi;
using Xunit;

namespace Kiln.Rules.Tests;

using RulesStatus = rulesapi::Kiln.RulesStatus;

// /creative status in plain words (AlphaNovaLight: the creative menu "looks like I'm reading data"): every creative hook that
// works is named, free crafting, the craft buttons and kept consumables included, and so is every one that does not.
public sealed class CreativeStatusTests
{
    private static RulesStatus Status(bool on) => new(on, on, on, on, 0, 0, 0, 0, 0, 0, 0, "")
    {
        BuildingZone = on, ShroudTimer = on, Gliding = on, GlideSteer = on, CharacterFlight = on, NoClip = on,
        FreeCrafting = on, KeptConsumables = on, KeptFoodAndPotions = on, CraftButtons = on, MapReveal = on,
    };

    private static readonly string[] Everything =
    [
        "flying while building", "building outside bases", "placing blocks anywhere", "free building", "instant mining",
        "Shroud timer freeze", "unlimited gliding and glider boost", "glider steering", "character flight", "no clip",
        "free crafting", "craft buttons", "kept ammunition and thrown items", "kept food and potions", "map reveal",
    ];

    [Fact]
    public void FreeCraftingTheCraftButtonsAndKeptConsumablesAreListedWhenTheirHooksWork()
    {
        var line = CreativeStatusText.Line(["Alice"], Status(true));
        Assert.StartsWith("Creative mode: Alice.", line);
        foreach (var words in Everything) Assert.Contains(words, line);
        Assert.DoesNotContain("Not available", line);
    }

    [Fact]
    public void EveryHookWorkingAloneIsTheOnlyOneListedAsWorking()
    {
        var each = new (string Words, RulesStatus Only)[]
        {
            (Everything[0], Status(false) with { Flight = true }), (Everything[1], Status(false) with { BuildingZone = true }),
            (Everything[2], Status(false) with { Placement = true }), (Everything[3], Status(false) with { Costs = true }),
            (Everything[4], Status(false) with { Mining = true }), (Everything[5], Status(false) with { ShroudTimer = true }),
            (Everything[6], Status(false) with { Gliding = true }), (Everything[7], Status(false) with { GlideSteer = true }),
            (Everything[8], Status(false) with { CharacterFlight = true }), (Everything[9], Status(false) with { NoClip = true }),
            (Everything[10], Status(false) with { FreeCrafting = true }), (Everything[11], Status(false) with { CraftButtons = true }),
            (Everything[12], Status(false) with { KeptConsumables = true }), (Everything[13], Status(false) with { KeptFoodAndPotions = true }),
            (Everything[14], Status(false) with { MapReveal = true }),
        };
        Assert.Equal(15, each.Length);
        foreach (var (words, only) in each)
        {
            var line = CreativeStatusText.Line([], only);
            var working = line[(line.IndexOf("Working here: ", StringComparison.Ordinal) + "Working here: ".Length)..];
            working = working[..working.IndexOf('.', StringComparison.Ordinal)];
            Assert.Equal(words, working);
        }
    }

    [Fact]
    public void WhatDoesNotWorkIsListedToo_ButNotTheHooksOnlyAClientHas()
    {
        var line = CreativeStatusText.Line([], Status(false));
        Assert.StartsWith("Nobody is in creative mode.", line);
        Assert.Contains("Working here: nothing.", line);
        foreach (var words in Everything.Except(["craft buttons", "map reveal"])) Assert.Contains(words, line[line.IndexOf("Not available here: ", StringComparison.Ordinal)..]);
        // the craft buttons and the map are the game client's hooks: a dedicated server never has them, so it is no fault
        Assert.DoesNotContain("craft buttons", line);
        Assert.DoesNotContain("map reveal", line);
    }

    [Fact]
    public void ThePartThatIsOffIsNamedWhileTheRestWorks()
    {
        var line = CreativeStatusText.Line(["Alice", "Bob"], Status(true) with { NoClip = false, FreeCrafting = false });
        Assert.StartsWith("Creative mode: Alice, Bob.", line);
        Assert.Contains("Not available here: no clip and free crafting.", line);
        Assert.DoesNotContain("Working here: free crafting", line);
    }

    [Fact]
    public void WithoutTheRulesServiceItSaysSoInPlainWords()
    {
        var line = CreativeStatusText.Line(["Alice"], null);
        Assert.StartsWith("Creative mode: Alice.", line);
        Assert.Contains("not loaded", line);
        Assert.DoesNotContain("kiln.rules", line);
    }

    [Fact]
    public void NoDeveloperWordingLeftInTheLine()
    {
        var line = CreativeStatusText.Line(["Alice"], Status(true) with { Flight = false });
        foreach (var dev in new[] { "hooks:", " on,", " off,", " on.", " off.", "placement", "kiln." }) Assert.DoesNotContain(dev, line);
    }

    [Fact]
    public void TheCommandsLineKeepsTheWordsTheLabTestsLookFor()
    {
        // mods/tests/rules-test and creative-test read these two stems
        Assert.Contains("Creative mode:", CreativeStatusText.Line(["Alice"], Status(true)));
        Assert.DoesNotContain("Creative Mode", CreativeStatusText.Line(["Alice"], Status(true)));
    }
}

// What the menu is told about its own requests: short and plain; the long answer (every rule, in chat) stays with the command.
public sealed class CreativeReplyTests
{
    [Theory]
    [InlineData(true, "Creative mode is on.")]
    [InlineData(false, "Creative mode is off.")]
    public void TurningCreativeModeOnOrOffAnswersTheMenuInOneShortLine(bool on, string expected)
    {
        var long_ = new CreativeResult(true, on, "Creative mode on for Alice: fly anywhere (landing where the flight ends), build outside bases (kept), no-build zones ignored");
        var reply = CreativeServer.MenuResult(CreativeAsk.Creative, on, long_);
        Assert.True(reply.Ok);
        Assert.Equal(on, reply.On);
        Assert.Equal(expected, reply.Message);
    }

    [Theory]
    [InlineData(ItemsStatus.Done, "Received 5 x Twigs.")]
    [InlineData(ItemsStatus.Partial, "Received 5 x Twigs. The rest did not fit.")]
    public void GiveReplyDescribesWhatThePlayerReceived(ItemsStatus status, string expected)
    {
        var result = new ItemsResult(status, default, default, status == ItemsStatus.Done ? 5 : 7, 5, [], "", 0, 0, false);
        var reply = CreativeTools.GiveReply(result, "5 x Twigs");
        Assert.True(reply.Ok);
        Assert.Equal(expected, reply.Message);
        Assert.Equal(reply, CreativeServer.MenuResult(CreativeAsk.Give, true, reply));
    }

    [Fact]
    public void ARefusalKeepsItsReasonAndOtherRequestsKeepTheirAnswers()
    {
        var no = new CreativeResult(false, false, "Alice's Kiln is too old for creative mode (it has no kiln:rules channel): flight and building need it.");
        Assert.Equal(no, CreativeServer.MenuResult(CreativeAsk.Creative, true, no));
        var received = new CreativeResult(true, true, "Received 7 x Wood Logs.");
        Assert.Equal(received, CreativeServer.MenuResult(CreativeAsk.Give, true, received));
        Assert.Equal(received, CreativeServer.MenuResult(CreativeAsk.Effect, true, received));
    }
}
