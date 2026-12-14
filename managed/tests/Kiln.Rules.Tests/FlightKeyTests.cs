// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>Character flight's take-off modes and flight key (since 0.2.0-dev.32.37): the rule, the flags both worlds get,
/// the client's message and the keys' decisions.</summary>
public class FlightKeyTests
{
    private static readonly EntityId P = new(7);
    private static readonly RulesLimits Allowed = RulesLimits.Default with { AllowCharacterFlight = true };
    private static readonly PlayerRules Flight = new() { CharacterFlight = CharacterFlightMode.Unlimited };
    private const uint All = RulesNative.CharacterFlight | RulesNative.FlightKey | RulesNative.FlightOn;

    private static EffectiveRules Combine(CharacterFlightTakeoff pick, params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), Allowed, pick);

    [Fact]
    public void JumpIsTheDefaultAndPublishesTheFlagsAsBefore()
    {
        var r = RulesMath.Combine(P, [((RuleSet?)null, Flight)], Allowed);
        Assert.Equal(CharacterFlightTakeoff.Jump, r.CharacterFlightTakeoff);
        Assert.Equal(RulesNative.CharacterFlight, r.Native.Flags & All);
        Assert.Equal(CharacterFlightTakeoff.Jump, default(CharacterFlightTakeoff));
    }

    [Fact]
    public void ThePlayersPickAppliesWhenNoRuleHasAnOpinion()
    {
        var r = Combine(CharacterFlightTakeoff.FlightKey, Flight);
        Assert.Equal(CharacterFlightTakeoff.FlightKey, r.CharacterFlightTakeoff);
        Assert.Equal(RulesNative.CharacterFlight | RulesNative.FlightKey, r.Native.Flags & All);  // key off: no FlightOn
        Assert.Equal(All, (r with { FlightOn = true }).Native.Flags & All);
        Assert.Contains("flight key: off", r.ToString());
    }

    [Fact]
    public void ARulesTakeoffWinsOverThePickAndFlightKeyWinsOverJump()
    {
        Assert.Equal(CharacterFlightTakeoff.Jump,
            Combine(CharacterFlightTakeoff.FlightKey, Flight, new PlayerRules { CharacterFlightTakeoff = CharacterFlightTakeoff.Jump }).CharacterFlightTakeoff);
        Assert.Equal(CharacterFlightTakeoff.FlightKey,
            Combine(CharacterFlightTakeoff.Jump, Flight, new PlayerRules { CharacterFlightTakeoff = CharacterFlightTakeoff.FlightKey }).CharacterFlightTakeoff);
        Assert.Equal(CharacterFlightTakeoff.FlightKey, RulesMath.Takeoff([CharacterFlightTakeoff.Jump, null, CharacterFlightTakeoff.FlightKey]));
        Assert.Null(RulesMath.Takeoff([null, null]));
    }

    [Fact]
    public void WithoutFlightNoKeyBitsArePublished()
    {
        var r = Combine(CharacterFlightTakeoff.FlightKey, new PlayerRules()) with { FlightOn = true };
        Assert.Equal(0u, r.Native.Flags & All);
        var area = Combine(CharacterFlightTakeoff.FlightKey, new PlayerRules { CharacterFlight = CharacterFlightMode.BuildingArea }) with { FlightOn = true };
        Assert.Equal(0u, area.Native.Flags & All);  // outside a verified building area: no flight, no key bits
    }

    [Fact]
    public void AGameWithoutTheFlightKeyTakesOffByJumpingAndSaysWhy()
    {
        var r = Combine(CharacterFlightTakeoff.FlightKey, Flight);
        var old = RulesRuntime.WithFlightKey(r, new(CharacterFlightTakeoff.FlightKey, true), keyReady: false);
        Assert.Equal(CharacterFlightTakeoff.Jump, old.CharacterFlightTakeoff);
        Assert.Equal(RulesNative.CharacterFlight, old.Native.Flags & All);
        Assert.Contains("characterFlightTakeoffUnavailable", old.Denied);
        var ready = RulesRuntime.WithFlightKey(r, new(CharacterFlightTakeoff.FlightKey, true), keyReady: true);
        Assert.True(ready.FlightOn);
        Assert.Equal(All, ready.Native.Flags & All);
        Assert.False(RulesRuntime.WithFlightKey(r, new(CharacterFlightTakeoff.FlightKey, false), keyReady: true).FlightOn);
        var jump = Combine(CharacterFlightTakeoff.Jump, Flight);
        Assert.DoesNotContain("characterFlightTakeoffUnavailable", RulesRuntime.WithFlightKey(jump, default, keyReady: false).Denied);
    }

    [Fact]
    public void FlightKeyBitsAreFlightBitsAndArePredicted()
    {
        Assert.Equal(0x1000000u, RulesNative.FlightKey);
        Assert.Equal(0x2000000u, RulesNative.FlightOn);
        Assert.Equal(0x20000000u, RulesNative.HookFlightKey);
        Assert.True((RulesNet.PredictedHooks & RulesNative.HookFlightKey) != 0);
    }

    [Theory]
    [InlineData(CharacterFlightTakeoff.Jump, true)]
    [InlineData(CharacterFlightTakeoff.Jump, false)]
    [InlineData(CharacterFlightTakeoff.FlightKey, true)]
    [InlineData(CharacterFlightTakeoff.FlightKey, false)]
    public void TheFlightInputRoundTrips(CharacterFlightTakeoff takeoff, bool on)
    {
        var w = new NetWriter();
        RulesNet.WriteFlightInput(new(takeoff, on), w);
        var body = w.ToArray();
        Assert.Equal(2, body.Length);
        var r = new NetReader(body);
        var read = RulesNet.ReadFlightInput(ref r);
        Assert.Equal(takeoff, read.Takeoff);
        Assert.Equal(on, read.On);  // kept whatever the pick: a server's rule may ask for the key (WithFlightKey decides)
    }

    [Fact]
    public void AnUnknownTakeoffReadsAsJumpAndKeepsTheKey()
    {
        var r = new NetReader(new byte[] { 9, 1 });
        Assert.Equal(new RulesNet.FlightInput(CharacterFlightTakeoff.Jump, true), RulesNet.ReadFlightInput(ref r));
    }

    [Fact]
    public void TheFlightKeyTogglesWhereTheRulesCarryFlightByTheKey()
    {
        const uint flight = RulesNative.CharacterFlight | RulesNative.FlightKey;
        Assert.Equal<(bool, string?)>((true, "flight.toast.on"), FlightKeys.Toggle(false, CharacterFlightTakeoff.FlightKey, flight));
        Assert.Equal<(bool, string?)>((false, "flight.toast.off"), FlightKeys.Toggle(true, CharacterFlightTakeoff.FlightKey, flight | RulesNative.FlightOn));
        Assert.Equal<(bool, string?)>((false, "flight.toast.no_flight"), FlightKeys.Toggle(false, CharacterFlightTakeoff.FlightKey, 0));
        // an older server, or a rule set asking for jumping: flight, but no flight key bit
        Assert.Equal<(bool, string?)>((false, "flight.toast.jump_here"), FlightKeys.Toggle(false, CharacterFlightTakeoff.FlightKey, RulesNative.CharacterFlight));
        // Creative Mode runs here (its flight key is the same chord): a press that does nothing for Kiln says nothing
        Assert.Equal<(bool, string?)>((false, null), FlightKeys.Toggle(false, CharacterFlightTakeoff.FlightKey, 0, quiet: true));
        Assert.Equal<(bool, string?)>((true, "flight.toast.on"), FlightKeys.Toggle(false, CharacterFlightTakeoff.FlightKey, flight, quiet: true));
    }

    [Fact]
    public void ARuleSetsFlightKeyWorksForAPlayerWhoPickedJump()
    {
        // the server's rules carry the key (PlayerRules.CharacterFlightTakeoff = FlightKey): the pick does not matter here
        const uint flight = RulesNative.CharacterFlight | RulesNative.FlightKey;
        Assert.True(FlightKeys.Active(CharacterFlightTakeoff.Jump, flight));
        Assert.Equal<(bool, string?)>((true, "flight.toast.on"), FlightKeys.Toggle(false, CharacterFlightTakeoff.Jump, flight));
        Assert.True(FlightKeys.Keep(true, CharacterFlightTakeoff.Jump, flight | RulesNative.FlightOn));
        // and the server flies them by it although their message says Jump: On counts where the key is in effect
        var rules = Combine(CharacterFlightTakeoff.Jump, Flight, new PlayerRules { CharacterFlightTakeoff = CharacterFlightTakeoff.FlightKey });
        var on = RulesRuntime.WithFlightKey(rules, new(CharacterFlightTakeoff.Jump, true), keyReady: true);
        Assert.Equal(All, on.Native.Flags & All);
        // the player's own Jump pick with no rule's opinion: On means nothing
        var jump = RulesRuntime.WithFlightKey(Combine(CharacterFlightTakeoff.Jump, Flight), new(CharacterFlightTakeoff.Jump, true), keyReady: true);
        Assert.Equal(RulesNative.CharacterFlight, jump.Native.Flags & All);
    }

    [Fact]
    public void TheFlightKeysFireOnlyWithTheFlightKeyTakeoffAndKeepThePressOnlyWhenItActs()
    {
        // a controller player who never picked the flight key keeps RB + left stick (and Creative Mode's same chord)
        Assert.False(FlightKeys.Active(CharacterFlightTakeoff.Jump, 0));
        Assert.False(FlightKeys.Active(CharacterFlightTakeoff.Jump, RulesNative.CharacterFlight));
        Assert.True(FlightKeys.Active(CharacterFlightTakeoff.FlightKey, 0));
        // picked, but nothing for the key to do here (no flight, or flight by jumping): the press still reaches the game
        Assert.False(FlightKeys.Acts(0));
        Assert.False(FlightKeys.Acts(RulesNative.CharacterFlight));
        Assert.False(FlightKeys.Acts(RulesNative.FlightKey));
        Assert.True(FlightKeys.Acts(RulesNative.CharacterFlight | RulesNative.FlightKey));
    }

    [Fact]
    public void UpAndDownSteerOnlyWhileTheServerSaysTheKeyHasFlightOn()
    {
        Assert.True(FlightKeys.Steers(All));
        Assert.False(FlightKeys.Steers(RulesNative.CharacterFlight | RulesNative.FlightKey));
        Assert.False(FlightKeys.Steers(RulesNative.CharacterFlight));
        Assert.False(FlightKeys.Steers(RulesNative.FlightKey | RulesNative.FlightOn));
        Assert.Equal((true, false), FlightKeys.Presses(true, true, false));
        Assert.Equal((false, true), FlightKeys.Presses(true, false, true));
        Assert.Equal((false, false), FlightKeys.Presses(false, true, true));  // not steering: B and Y stay the game's
    }

    // 0.2.0-dev.33.4: with a build tool out (the 12-12 report) the game's own sneak and sprint do not reach flight, so Kiln's own
    // sink and fast keys press them; nothing is pressed without a build tool, on the ground, or when the rules do not fly.
    [Fact]
    public void WithABuildToolOutTheSinkAndFastKeysPressSneakAndSprint()
    {
        Assert.Equal((true, false), FlightKeys.BuildToolPresses(true, true, true, sink: true, fast: false));
        Assert.Equal((false, true), FlightKeys.BuildToolPresses(true, true, true, sink: false, fast: true));
        Assert.Equal((true, true), FlightKeys.BuildToolPresses(true, true, true, sink: true, fast: true));
        Assert.Equal((false, false), FlightKeys.BuildToolPresses(true, true, true, sink: false, fast: false));
        // no build tool: the game's own keys work, Kiln adds nothing (a key a mod or the player uses for something else stays theirs)
        Assert.Equal((false, false), FlightKeys.BuildToolPresses(true, false, true, sink: true, fast: true));
        // the rules do not fly this character: the keys are the game's
        Assert.Equal((false, false), FlightKeys.BuildToolPresses(false, true, true, sink: true, fast: true));
        // on the ground (the game says the locomotion state is not the flying one): build mode's own use of the keys stays
        Assert.Equal((false, false), FlightKeys.BuildToolPresses(true, true, false, sink: true, fast: true));
        // the game cannot say: the rules and the keys have asked for flight, so they count
        Assert.Equal((true, true), FlightKeys.BuildToolPresses(true, true, null, sink: true, fast: true));
    }

    [Fact]
    public void OnlyTheBuildToolEquipmentSlotIsABuildTool()
    {
        // keen::EquipmentSlotType as client 26430625's reflection has it (sigdb/types/client): BuildTool 3, read by name
        var slots = new (string, long)[] { ("Invalid", 0), ("MeleeWeapon", 1), ("Tool", 2), ("BuildTool", 3), ("MidRangeWeapon", 4), ("RangeWeapon", 5) };
        var build = FlightKeys.ResolveBuildToolSlot(slots);
        Assert.Equal((byte)3, build);
        Assert.True(FlightKeys.IsBuildTool(3, build));
        foreach (byte slot in new byte[] { 0, 1, 2, 4, 5, 6, 255 }) Assert.False(FlightKeys.IsBuildTool(slot, build), slot.ToString());
        Assert.False(FlightKeys.IsBuildTool(null, build));  // nothing held, or an item the catalog does not know
        // a game update that renumbers the enum moves the slot with the name: no number is compiled in
        var moved = FlightKeys.ResolveBuildToolSlot([("Invalid", 0), ("MeleeWeapon", 1), ("Tool", 2), ("NewSlot", 3), ("BuildTool", 4)]);
        Assert.Equal((byte)4, moved);
        Assert.True(FlightKeys.IsBuildTool(4, moved));
        Assert.False(FlightKeys.IsBuildTool(3, moved));
        // no reflection, no such name, or a number that is no slot: no build tool is recognised, so nothing is ever pressed
        Assert.Null(FlightKeys.ResolveBuildToolSlot(null));
        Assert.Null(FlightKeys.ResolveBuildToolSlot([("Tool", 2)]));
        Assert.Null(FlightKeys.ResolveBuildToolSlot([("BuildTool", 300)]));
        Assert.False(FlightKeys.IsBuildTool(3, null));
        Assert.False(FlightKeys.IsBuildTool(null, null));
    }

    [Fact]
    public void TheSinkAndFastKeysListenOnlyWhileTheRulesFlyTheCharacter()
    {
        Assert.True(FlightKeys.Flies(RulesNative.CharacterFlight));
        Assert.True(FlightKeys.Flies(RulesNative.NoClip));
        Assert.True(FlightKeys.Flies(All));
        Assert.False(FlightKeys.Flies(0));
        Assert.False(FlightKeys.Flies(RulesNative.FlightKey | RulesNative.FlightOn));  // the key bits alone are no flight
        Assert.False(FlightKeys.Flies(RulesNative.KeepConsumables | RulesNative.FreeCrafting));
    }

    [Fact]
    public void TheSinkAndFastDefaultsAreCreativeModesKeysAndNeverKeptFromTheGame()
    {
        Assert.Equal(("kiln.flight.sink", "kiln.flight.fast", "C", "LeftShift"),
            (FlightKeys.SinkId, FlightKeys.FastId, FlightKeys.SinkDefault, FlightKeys.FastDefault));
        Assert.True(KeyChord.TryParse(FlightKeys.SinkDefault, out var c) && !c.IsPad && c.Mods == KeyMods.None, "C");
        Assert.True(KeyChord.TryParse(FlightKeys.FastDefault, out var shift) && !shift.IsPad, "LeftShift");
        Assert.Equal(FlightKeys.FastDefault, shift.ToString());  // the name reads back as written (keybinds.json)
        // distinct from every id the other flight keys use
        Assert.Equal(6, new[] { FlightKeys.ToggleId, FlightKeys.KeyboardToggleId, FlightKeys.UpId, FlightKeys.DownId, FlightKeys.SinkId,
            FlightKeys.FastId }.Distinct().Count());
    }

    [Fact]
    public void FlightLeavingTheRulesTurnsTheKeyOff()
    {
        Assert.True(FlightKeys.Keep(true, CharacterFlightTakeoff.FlightKey, RulesNative.CharacterFlight));
        Assert.False(FlightKeys.Keep(true, CharacterFlightTakeoff.FlightKey, 0));
        Assert.False(FlightKeys.Keep(true, CharacterFlightTakeoff.Jump, RulesNative.CharacterFlight));
        Assert.False(FlightKeys.Keep(false, CharacterFlightTakeoff.FlightKey, RulesNative.CharacterFlight));
    }

    [Fact]
    public void TheDefaultBindingsParseControllerAndKeyboard()
    {
        Assert.Equal(("Pad:RB+LS", "F6", "Pad:Y", "Pad:B"),
            (FlightKeys.ToggleDefault, FlightKeys.KeyboardToggleDefault, FlightKeys.UpDefault, FlightKeys.DownDefault));
        foreach (var k in new[] { FlightKeys.ToggleDefault, FlightKeys.UpDefault, FlightKeys.DownDefault })
            Assert.True(KeyChord.TryParse(k, out var c) && c.IsPad, k);
        Assert.True(KeyChord.TryParse(FlightKeys.KeyboardToggleDefault, out var f6) && !f6.IsPad && f6.Mods == KeyMods.None, "F6");
        // not one of Kiln's own defaults: the creative menu (F7), the Kiln menu (Insert), the chat log (PageUp)
        Assert.DoesNotContain(FlightKeys.KeyboardToggleDefault, new[] { CreativeMenu.DefaultKey, "Insert", "PageUp", "F9" });
        Assert.Equal("character-flight", FlightKeys.ConfigName);  // Settings > Kiln shows it as "Character flight"
    }

    [Fact]
    public void TheTakeoffIsInTheCharacterFlightEffect()
    {
        Assert.Contains(CreativeEffects.Find("character-flight")!.Fields, f => f.Name == "CharacterFlightTakeoff");
        Assert.False(CreativeEffects.Find("character-flight")!.Requested(new PlayerRules { CharacterFlightTakeoff = CharacterFlightTakeoff.FlightKey }));
    }
}
