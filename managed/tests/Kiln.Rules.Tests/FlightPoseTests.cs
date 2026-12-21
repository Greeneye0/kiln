// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>Character flight's look (PlayerRules.FlightPose, since 0.2.0-dev.32.37): the default, how rule sets combine,
/// JSON, and the KILN_RULES_FLIGHT_POSE_* bits both worlds get (only ever with a flight).</summary>
public class FlightPoseTests
{
    private static readonly EntityId P = new(7);
    private static readonly RulesLimits Allowed = RulesLimits.Default with { AllowCharacterFlight = true, AllowNoClip = true };
    private static readonly PlayerRules Flight = new() { CharacterFlight = CharacterFlightMode.Unlimited };

    private static EffectiveRules Combine(params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), Allowed);

    [Fact]
    public void SupermanIsTheDefaultAndSendsNoPoseBits()
    {
        var r = Combine(Flight);
        Assert.Equal(FlightPose.Superman, r.FlightPose);
        Assert.Equal(FlightPose.Superman, default(FlightPose));
        Assert.Equal(0u, r.Native.Flags & RulesNative.FlightPoseMask);
        Assert.Equal(RulesNative.CharacterFlight, r.Native.Flags & RulesNative.CharacterFlight);
    }

    [Fact]
    public void EachPoseHasItsCAbiBits()
    {
        Assert.Equal(RulesNative.FlightPoseHover, Combine(Flight, new PlayerRules { FlightPose = FlightPose.Hover }).Native.Flags & RulesNative.FlightPoseMask);
        Assert.Equal(RulesNative.FlightPoseNone, Combine(Flight, new PlayerRules { FlightPose = FlightPose.None }).Native.Flags & RulesNative.FlightPoseMask);
        Assert.Equal(0u, Combine(Flight, new PlayerRules { FlightPose = FlightPose.Superman }).Native.Flags & RulesNative.FlightPoseMask);
        // kiln_rules.h KILN_RULES_FLIGHT_POSE_*: bits 26 and 27, clear of every other flag
        Assert.Equal(0xC000000u, RulesNative.FlightPoseMask);
        Assert.Equal(0u, RulesNative.FlightPoseMask & (RulesNative.FlightKey | RulesNative.FlightOn | RulesNative.CharacterFlight |
                                                      RulesNative.NoClip | RulesNative.GlideStrength | RulesNative.MineAny));
    }

    [Fact]
    public void ThePoseRidesOnlyWithAFlight()
    {
        var noFlight = Combine(new PlayerRules { FlightPose = FlightPose.Hover });
        Assert.Equal(FlightPose.Hover, noFlight.FlightPose);
        Assert.Equal(0u, noFlight.Native.Flags);
        Assert.True(noFlight.IsDefault, "a pose without a flight changes nothing");
        var noclip = Combine(new PlayerRules { NoClip = true, FlightPose = FlightPose.Hover });
        Assert.Equal(RulesNative.FlightPoseHover, noclip.Native.Flags & RulesNative.FlightPoseMask);
        var withheld = Combine(Flight, new PlayerRules { FlightPose = FlightPose.None }).Native.WithoutFlight;
        Assert.Equal(0u, withheld.Flags & RulesNative.FlightPoseMask);
        Assert.True(Combine(Flight, new PlayerRules { FlightPose = FlightPose.Hover }).Native.HasPredicted);
    }

    [Fact]
    public void LevitateRoundTripsInConfigAndBothPoseBitsOnTheWire()
    {
        var r = PlayerRules.FromJson("""{"characterFlight":"Unlimited","flightPose":"Levitate"}""");
        Assert.Equal(3, (int)FlightPose.Levitate);
        Assert.Equal(FlightPose.Levitate, r.FlightPose);
        Assert.Empty(r.Problems());
        Assert.Contains("\"flightPose\": \"Levitate\"", r.ToJson());
        Assert.Contains("pose: Levitate", Combine(r).ToString());
        Assert.Equal(FlightPose.Levitate, Combine(new PlayerRules { FlightPose = FlightPose.Hover }, r).FlightPose);
        Assert.Equal(FlightPose.None, r.With(new PlayerRules { FlightPose = FlightPose.None }).FlightPose);
        Assert.Equal(FlightPose.Levitate, RulesMath.Pose([r.FlightPose, (FlightPose)4]));
        Assert.Contains(new PlayerRules { FlightPose = (FlightPose)4 }.Problems(), p => p.StartsWith("flightPose"));
        var part = Combine(r).Native;
        Assert.Equal(3u << 26, part.Flags & RulesNative.FlightPoseMask);
        var writer = new NetWriter();
        RulesNet.WriteRules(RulesNet.MessageOf(part), writer);
        var reader = new NetReader(writer.ToArray());
        Assert.Equal(part, RulesNet.PartOf(RulesNet.ReadRules(ref reader)));
    }

    [Fact]
    public void LevitateOnlyTravelsWithAnAllowedFlight()
    {
        var pose = new PlayerRules { FlightPose = FlightPose.Levitate };
        Assert.Null(PlayerRules.Creative.FlightPose);
        Assert.False(CreativeEffects.All.Single(e => e.Name == "character-flight").Requested(pose));
        Assert.True(Combine(pose).IsDefault);
        Assert.Equal(0u, Combine(pose).Native.Flags);
        Assert.Equal(0u, Combine(Flight with { CharacterFlight = CharacterFlightMode.BuildingArea }, pose).Native.Flags);
        var clip = new PlayerRules { NoClip = true };
        Assert.Equal(0u, Combine(clip, new PlayerRules { FlightPose = FlightPose.Hover }).Native.WithoutNoClip.Flags);
        Assert.Equal(0u, Combine(clip, pose).Native.WithoutNoClip.Flags);
        Assert.Equal(Combine(Flight, pose).Native, Combine(Flight, clip, pose).Native.WithoutNoClip);
        Assert.Equal(0u, Combine(Flight, pose).Native.WithoutFlight.Flags);
    }

    [Fact]
    public void LevitateRequiresTheBuildFeatureAndBothFlightHooks()
    {
        var desired = Combine(Flight with { FlightPose = FlightPose.Levitate });
        const uint hooks = RulesNative.HookFlight | RulesNative.HookFlightPose | RulesNative.HookFlightKey;
        Assert.Same(desired, RulesCrafting.Supported(desired, hooks, levitate: true));
        Assert.Equal(Combine(Flight).Native, RulesCrafting.Supported(desired, hooks, levitate: false).Native);
        Assert.Equal(Combine(Flight).Native, RulesCrafting.Supported(desired, RulesNative.HookFlight, levitate: true).Native);
        Assert.Equal(0u, RulesCrafting.Supported(desired, RulesNative.HookFlightPose, levitate: true).Native.Flags);
        Assert.Equal(RulesNative.HookFlightKey | RulesNative.HookFlightPose, RulesNet.PredictionHooks(hooks, levitate: true));
        Assert.Equal(RulesNative.HookFlightKey, RulesNet.PredictionHooks(hooks, levitate: false));
        Assert.Equal(0u, RulesNet.PredictionHooks(RulesNative.HookFlightPose, levitate: true));
        var hover = Combine(Flight with { FlightPose = FlightPose.Hover });
        Assert.Same(hover, RulesCrafting.Supported(hover, hooks, levitate: false));
    }

    [Fact]
    public void TheReadBackSaysSupermanForAPlayerWhoseGameCannotShowLevitate()
    {
        var levitate = Combine(Flight with { FlightPose = FlightPose.Levitate });
        Assert.Same(levitate, RulesRuntime.WithFlightPose(levitate, ready: true));
        // a game that has not confirmed Levitate flies as Superman on both sides (Held): Rules.Of says so
        var held = RulesRuntime.WithFlightPose(levitate, ready: false);
        Assert.Equal(FlightPose.Superman, held.FlightPose);
        Assert.Equal(Combine(Flight).Native, held.Native);
        Assert.Equal(levitate.Native.Flags & ~RulesNative.FlightPoseMask, held.Native.Flags);  // what Held gives the hooks
        Assert.Empty(held.Denied);  // a fallback, as on a server without Levitate (RulesCrafting.Supported)
        Assert.DoesNotContain("pose:", held.ToString());
        // the other poses need no confirmation; NoClip's flight is held the same way
        foreach (var pose in new[] { FlightPose.Superman, FlightPose.Hover, FlightPose.None })
        {
            var r = Combine(Flight with { FlightPose = pose });
            Assert.Same(r, RulesRuntime.WithFlightPose(r, ready: false));
        }
        var clip = RulesRuntime.WithFlightPose(Combine(new PlayerRules { NoClip = true, FlightPose = FlightPose.Levitate }), ready: false);
        Assert.Equal(FlightPose.Superman, clip.FlightPose);
        Assert.Equal(0u, clip.Native.Flags & RulesNative.FlightPoseMask);
    }

    [Fact]
    public void TheRuleSetSetLastWins()
    {
        Assert.Equal(FlightPose.None, Combine(Flight, new PlayerRules { FlightPose = FlightPose.Hover }, new PlayerRules { FlightPose = FlightPose.None }).FlightPose);
        Assert.Equal(FlightPose.Hover, Combine(new PlayerRules { FlightPose = FlightPose.None }, Flight, new PlayerRules { FlightPose = FlightPose.Hover }).FlightPose);
        Assert.Equal(FlightPose.Hover, RulesMath.Pose([FlightPose.Hover, null]));
        Assert.Equal(FlightPose.Superman, RulesMath.Pose([null, null]));
        Assert.Equal(FlightPose.Hover, RulesMath.Pose([FlightPose.Hover, (FlightPose)9]));
    }

    [Fact]
    public void JsonMergeTextAndValidation()
    {
        var r = PlayerRules.FromJson("""{"characterFlight":"Unlimited","flightPose":"Hover"}""");
        Assert.Equal(FlightPose.Hover, r.FlightPose);
        Assert.Contains("\"flightPose\": \"Hover\"", r.ToJson());
        Assert.Equal(FlightPose.None, r.With(new PlayerRules { FlightPose = FlightPose.None }).FlightPose);
        Assert.Equal(FlightPose.Hover, r.With(new PlayerRules()).FlightPose);
        Assert.Empty(r.Problems());
        Assert.Contains(new PlayerRules { FlightPose = (FlightPose)7 }.Problems(), p => p.StartsWith("flightPose"));
        Assert.Contains("pose: Hover", Combine(r).ToString());
        Assert.DoesNotContain("pose:", Combine(Flight).ToString());
    }

    [Fact]
    public void ThePoseGrantsNothingInCreativeMode()
    {
        var flight = CreativeEffects.All.Single(e => e.Name == "character-flight");
        Assert.False(flight.Requested(new PlayerRules { FlightPose = FlightPose.Hover }));
        Assert.True(flight.Requested(new PlayerRules { CharacterFlight = CharacterFlightMode.Unlimited, FlightPose = FlightPose.Hover }));
    }
}
