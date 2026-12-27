// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>Character flight's vertical speed (PlayerRules.FlightVerticalSpeed and FlightVerticalSprintFactor, since
/// 0.2.0-dev.33.23): the defaults, how rule sets combine, validation, JSON, the read-back, the native part both worlds get
/// (only ever with a flight), kiln:rules message 0 and message 2's features word with older and newer peers, and the
/// summary text. The server's hold-back per connection is in GlideSteerTests (its dedicated-server stand-in).</summary>
public class FlightSpeedTests
{
    private static readonly EntityId P = new(7);
    private static readonly RulesLimits Allowed = RulesLimits.Default with { AllowCharacterFlight = true, AllowNoClip = true };
    private static readonly PlayerRules Flight = new() { CharacterFlight = CharacterFlightMode.Unlimited };
    private static readonly PlayerRules Slow = new() { FlightVerticalSpeed = 3, FlightVerticalSprintFactor = 2 };

    private static EffectiveRules Combine(params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), Allowed);

    [Fact]
    public void UnsetIsTheEarlierEightMetresAndTwoAndAHalfWithSprint()
    {
        Assert.Equal(8f, RulesNativePart.DefaultFlightVerticalSpeed);  // flight_math.h kClimb
        Assert.Equal(2.5f, RulesNativePart.DefaultFlightVerticalSprint);  // flight_math.h kFast
        Assert.Null(Flight.FlightVerticalSpeed);
        Assert.Null(Flight.FlightVerticalSprintFactor);
        Assert.Null(PlayerRules.Creative.FlightVerticalSpeed);
        Assert.Null(PlayerRules.Creative.FlightVerticalSprintFactor);
        foreach (var r in new[] { Combine(), Combine(Flight), Combine(new PlayerRules { NoClip = true }) })
        {
            Assert.Equal(8.0, r.FlightVerticalSpeed);
            Assert.Equal(2.5, r.FlightVerticalSprintFactor);
            Assert.Equal(8f, r.Native.FlightVerticalSpeed);
            Assert.Equal(2.5f, r.Native.FlightVerticalSprint);
            Assert.False(r.Native.HasFlightSpeeds);
        }
        Assert.Equal(8f, RulesNativePart.Default.FlightVerticalSpeed);
        Assert.Equal(2.5f, RulesNativePart.Default.FlightVerticalSprint);
        Assert.True(Combine().Native.IsDefault);
        // the native struct of an unset rule carries the defaults (kiln.rules' store() keeps them)
        var native = RulesNative.Of(Combine(Flight).Native);
        Assert.Equal(140u, native.Size);
        Assert.Equal(140, Marshal.SizeOf<RulesNative.Player>());  // kiln_rules.h: appended after the 92-byte layout; 1.0 appended 48 more
        Assert.Equal(92, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.FlightVerticalSpeed)));
        Assert.Equal(96, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.FlightVerticalSprint)));
        Assert.Equal(8f, native.FlightVerticalSpeed);
        Assert.Equal(2.5f, native.FlightVerticalSprint);
    }

    [Fact]
    public void TheRuleSetSetLastThatNamesOneWins()
    {
        var r = Combine(Flight, new PlayerRules { FlightVerticalSpeed = 5 }, new PlayerRules { FlightVerticalSpeed = 3 });
        Assert.Equal(3.0, r.FlightVerticalSpeed);
        Assert.Equal(5.0, Combine(new PlayerRules { FlightVerticalSpeed = 3 }, Flight, new PlayerRules { FlightVerticalSpeed = 5 }).FlightVerticalSpeed);
        // each value separately; a set without one has no say
        var mixed = Combine(Flight, new PlayerRules { FlightVerticalSpeed = 3 }, new PlayerRules { FlightVerticalSprintFactor = 1 }, new PlayerRules());
        Assert.Equal(3.0, mixed.FlightVerticalSpeed);
        Assert.Equal(1.0, mixed.FlightVerticalSprintFactor);
        // a slower speed set first does not beat a faster one set later (not "the most generous", not "the smallest")
        Assert.Equal(20.0, Combine(Flight, new PlayerRules { FlightVerticalSpeed = 0 }, new PlayerRules { FlightVerticalSpeed = 20 }).FlightVerticalSpeed);
        Assert.Equal(0.0, Combine(Flight, new PlayerRules { FlightVerticalSpeed = 20 }, new PlayerRules { FlightVerticalSpeed = 0 }).FlightVerticalSpeed);
        Assert.Equal(3.0, RulesMath.Last([3.0, null]));
        Assert.Equal(0.0, RulesMath.Last([3.0, 0.0]));
        Assert.Null(RulesMath.Last([null, null]));
        Assert.Null(RulesMath.Last([]));
        // a value that is not a speed has no say (Rules.Apply refuses it before it gets here)
        Assert.Equal(3.0, RulesMath.Last([3.0, -1.0]));
        Assert.Equal(3.0, RulesMath.Last([3.0, double.NaN]));
        Assert.Equal(3.0, RulesMath.Last([3.0, double.PositiveInfinity]));
        Assert.Equal(8.0, Combine(Flight, new PlayerRules { FlightVerticalSpeed = -2 }).FlightVerticalSpeed);
    }

    [Fact]
    public void NegativeAndNonFiniteValuesAreRefusedAndThereIsNoUpperLimit()
    {
        foreach (var bad in new[] { -1, -0.001, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Contains(new PlayerRules { FlightVerticalSpeed = bad }.Problems(), p => p.StartsWith("flightVerticalSpeed: "));
            Assert.Contains(new PlayerRules { FlightVerticalSprintFactor = bad }.Problems(), p => p.StartsWith("flightVerticalSprintFactor: "));
        }
        foreach (var fine in new[] { 0, 0.5, 3, 8, 1000, 1e300 })
        {
            Assert.Empty(new PlayerRules { FlightVerticalSpeed = fine, FlightVerticalSprintFactor = fine }.Problems());
        }
        // past the float range: kiln.rules gets the largest float (never Infinity), and the read-back says what is in effect
        var huge = Combine(Flight, new PlayerRules { FlightVerticalSpeed = 1e300, FlightVerticalSprintFactor = 1e40 });
        Assert.Equal((double)float.MaxValue, huge.FlightVerticalSpeed);
        Assert.Equal((double)float.MaxValue, huge.FlightVerticalSprintFactor);
        Assert.Equal(float.MaxValue, huge.Native.FlightVerticalSpeed);
        Assert.Equal(float.MaxValue, huge.Native.FlightVerticalSprint);
        Assert.Equal(float.MaxValue, EffectiveRules.Single(double.MaxValue));
        Assert.Equal(3f, EffectiveRules.Single(3));
        Assert.Equal(3.0, RulesMath.InFloat(3));
        Assert.Equal((double)float.MaxValue, RulesMath.InFloat(1e39));
        // -0 is 0 (allowed, as 0), and reads back and logs as 0
        var negativeZero = Combine(Flight, new PlayerRules { FlightVerticalSpeed = -0.0 });
        Assert.Empty(new PlayerRules { FlightVerticalSpeed = -0.0 }.Problems());
        Assert.False(double.IsNegative(negativeZero.FlightVerticalSpeed));
        Assert.Contains("up and down 0 m/s", negativeZero.ToString());
        Assert.False(float.IsNegative(negativeZero.Native.FlightVerticalSpeed));
    }

    [Fact]
    public void TheReadBackSaysTheEarlierSpeedsForAPlayerWhoseGameCannotReadThem()
    {
        var both = Combine(Flight, Slow);
        Assert.Same(both, RulesRuntime.WithFlightSpeeds(both, ready: true));
        var defaults = Combine(Flight);
        Assert.Same(defaults, RulesRuntime.WithFlightSpeeds(defaults, ready: false));  // nothing to hold back
        // a game that has not said it reads them flies at 8 m/s and x2.5 on both sides: Rules.Of says so
        var held = RulesRuntime.WithFlightSpeeds(both, ready: false);
        Assert.Equal(8.0, held.FlightVerticalSpeed);
        Assert.Equal(2.5, held.FlightVerticalSprintFactor);
        Assert.Equal(both.Native.WithoutFlightSpeeds, held.Native);
        Assert.Contains("flightVerticalSpeedUnavailable", held.Denied);
        Assert.Contains("flightVerticalSprintFactorUnavailable", held.Denied);
        Assert.DoesNotContain("up and down", held.ToString());
        // each value on its own
        var speedOnly = RulesRuntime.WithFlightSpeeds(Combine(Flight, new PlayerRules { FlightVerticalSpeed = 3 }), ready: false);
        Assert.Equal(new[] { "flightVerticalSpeedUnavailable" }, speedOnly.Denied);
        var sprintOnly = RulesRuntime.WithFlightSpeeds(Combine(Flight, new PlayerRules { FlightVerticalSprintFactor = 1 }), ready: false);
        Assert.Equal(new[] { "flightVerticalSprintFactorUnavailable" }, sprintOnly.Denied);
        // NoClip's flight too; without a flight the speeds change nothing, so nothing is denied
        Assert.Contains("flightVerticalSpeedUnavailable", RulesRuntime.WithFlightSpeeds(Combine(new PlayerRules { NoClip = true }, Slow), ready: false).Denied);
        var none = RulesRuntime.WithFlightSpeeds(Combine(Slow), ready: false);
        Assert.Equal(8.0, none.FlightVerticalSpeed);
        Assert.Empty(none.Denied);
    }

    [Fact]
    public void JsonMergeAndReadBack()
    {
        var r = PlayerRules.FromJson("""{"characterFlight":"Unlimited","flightVerticalSpeed":3,"flightVerticalSprintFactor":2}""");
        Assert.Equal(3.0, r.FlightVerticalSpeed);
        Assert.Equal(2.0, r.FlightVerticalSprintFactor);
        Assert.Empty(r.Problems());
        Assert.Contains("\"flightVerticalSpeed\": 3", r.ToJson());
        Assert.Contains("\"flightVerticalSprintFactor\": 2", r.ToJson());
        Assert.Equal(r, PlayerRules.FromJson(r.ToJson()));
        Assert.DoesNotContain("flightVertical", Flight.ToJson());
        Assert.Equal(5.0, r.With(new PlayerRules { FlightVerticalSpeed = 5 }).FlightVerticalSpeed);
        Assert.Equal(2.0, r.With(new PlayerRules { FlightVerticalSpeed = 5 }).FlightVerticalSprintFactor);
        Assert.Equal(3.0, r.With(new PlayerRules()).FlightVerticalSpeed);
        // the read-back (Rules.Of answers the same EffectiveRules)
        var eff = Combine(r);
        Assert.Equal(3.0, eff.FlightVerticalSpeed);
        Assert.Equal(2.0, eff.FlightVerticalSprintFactor);
        Assert.Equal(eff, Combine(r));
        Assert.NotEqual(Combine(Flight), eff);
    }

    [Fact]
    public void TheSpeedsRideOnlyWithAFlight()
    {
        // no flight: nothing to change, and the rule set is still the default one (as FlightPose)
        var none = Combine(Slow);
        Assert.Equal(3.0, none.FlightVerticalSpeed);
        Assert.True(none.IsDefault, "a vertical speed without a flight changes nothing");
        Assert.True(none.Native.IsDefault);
        Assert.False(none.Native.HasFlightSpeeds);
        // character flight, NoClip, both
        foreach (var flight in new[] { Flight, new PlayerRules { NoClip = true }, Flight with { NoClip = true } })
        {
            var part = Combine(flight, Slow).Native;
            Assert.True(part.HasFlightSpeeds);
            Assert.Equal(3f, part.FlightVerticalSpeed);
            Assert.Equal(2f, part.FlightVerticalSprint);
            Assert.True(part.HasPredicted);
        }
        // a building-area flight outside a verified area: no flight bit, no speeds
        var area = Combine(new PlayerRules { CharacterFlight = CharacterFlightMode.BuildingArea }, Slow).Native;
        Assert.Equal(0u, area.Flags & RulesNative.CharacterFlight);
        Assert.False(area.HasFlightSpeeds);
        // what a game without the flight, NoClip or prediction gets: the earlier speeds
        Assert.False(Combine(Flight, Slow).Native.WithoutFlight.HasFlightSpeeds);
        Assert.False(Combine(Flight, Slow).Native.WithoutPredicted.HasFlightSpeeds);
        Assert.False(Combine(new PlayerRules { NoClip = true }, Slow).Native.WithoutNoClip.HasFlightSpeeds);
        Assert.Equal(Combine(Flight, Slow).Native, Combine(Flight with { NoClip = true }, Slow).Native.WithoutNoClip);
        var held = Combine(Flight, Slow).Native.WithoutFlightSpeeds;
        Assert.Equal(Combine(Flight).Native, held);
        // a game without the flight hook loses the flight, and the speeds with it
        var unsupported = RulesCrafting.Supported(Combine(Flight, Slow), 0);
        Assert.False(unsupported.Native.HasFlightSpeeds);
        var full = Combine(Flight, Slow);
        Assert.Same(full, RulesCrafting.Supported(full, RulesNative.HookFlight));
    }

    [Fact]
    public void MessageZeroAppendsTheSpeedsAndAnOlderMessageFliesAtTheEarlierSpeeds()
    {
        var plain = Combine(Flight).Native;
        Assert.Equal(72, Body(plain).Length);  // unchanged while the speeds are the defaults
        var part = Combine(Flight, Slow).Native;
        var body = Body(part);
        Assert.Equal(88, body.Length);  // 72 + the altar flags and the protected teleport (kept in place) + the two speeds
        Assert.Equal(0u, BitConverter.ToUInt32(body, 72));
        Assert.Equal(0u, BitConverter.ToUInt32(body, 76));
        Assert.Equal(3f, BitConverter.ToSingle(body, 80));
        Assert.Equal(2f, BitConverter.ToSingle(body, 84));
        var fresh = new NetReader(body);
        Assert.Equal(part, RulesNet.PartOf(RulesNet.ReadRules(ref fresh)));
        // with the altar flags and a protected teleport too
        var all = part with { ActiveAltarPlacement = ActiveAltarPlacementRules.IgnoreNoBuildZones, Landing = 9 };
        var allBody = Body(all);
        Assert.Equal(88, allBody.Length);
        var allReader = new NetReader(allBody);
        Assert.Equal(all, RulesNet.PartOf(RulesNet.ReadRules(ref allReader)));
        // an older server's message ends before the speeds (kiln.net may pad a frame by up to 3 zero bytes)
        for (var padding = 0; padding < 4; padding++)
        {
            foreach (var end in new[] { 72, 76, 80 })
            {
                var older = new NetReader(body[..end].Concat(new byte[padding]).ToArray());
                var got = RulesNet.ReadRules(ref older);
                Assert.Equal(8f, got.FlightVerticalSpeed);
                Assert.Equal(2.5f, got.FlightVerticalSprint);
                Assert.Equal(part.WithoutFlightSpeeds, RulesNet.PartOf(got));
            }
        }
        // a message with the speed and not the factor (never written, but read safely)
        var half = new NetReader(body[..84]);
        var h = RulesNet.ReadRules(ref half);
        Assert.Equal(3f, h.FlightVerticalSpeed);
        Assert.Equal(2.5f, h.FlightVerticalSprint);
    }

    [Fact]
    public void TheClientCleansWhatTheServerSends()
    {
        var m = RulesNet.MessageOf(Combine(Flight).Native);
        foreach (var (sent, kept) in new[] { (float.NaN, 8f), (float.PositiveInfinity, 8f), (-1f, 8f), (0f, 0f), (3f, 3f), (float.MaxValue, float.MaxValue) })
        {
            var part = RulesNet.PartOf(m with { FlightVerticalSpeed = sent, FlightVerticalSprint = sent });
            Assert.Equal(kept, part.FlightVerticalSpeed);
            Assert.Equal(kept == 8f ? 2.5f : kept, part.FlightVerticalSprint);
        }
    }

    [Fact]
    public void MessageTwoCarriesTheFeaturesWordOnlyWhenThereAreFeatures()
    {
        var plain = Body(w => RulesNet.WriteClientHooks(new RulesNet.ClientHooks(RulesNative.HookGlideSteer), w));
        Assert.Equal(4, plain.Length);  // what every earlier game sent, and still sends without features
        var both = Body(w => RulesNet.WriteClientHooks(new RulesNet.ClientHooks(RulesNative.HookFlightKey, RulesNet.FeatureFlightSpeeds), w));
        Assert.Equal(8, both.Length);
        var r = new NetReader(both);
        Assert.Equal(new RulesNet.ClientHooks(RulesNative.HookFlightKey, RulesNet.FeatureFlightSpeeds), RulesNet.ReadClientHooks(ref r));
        // an older server reads the first word only (NetChannel leaves the rest unread)
        var old = new NetReader(both);
        Assert.Equal(RulesNative.HookFlightKey, old.UInt32());
        // an older game's 4 bytes, padded or not: no features
        for (var padding = 0; padding < 4; padding++)
        {
            var older = new NetReader(plain.Concat(new byte[padding]).ToArray());
            Assert.Equal(new RulesNet.ClientHooks(RulesNative.HookGlideSteer), RulesNet.ReadClientHooks(ref older));
        }
        // a game says it reads the speeds with its flight hook
        Assert.Equal(RulesNet.FeatureFlightSpeeds, RulesNet.ClientFeatures(RulesNative.HookFlight));
        Assert.Equal(RulesNet.FeatureFlightSpeeds, RulesNet.ClientFeatures(RulesNative.HookFlight | RulesNative.HookNoClip));
        Assert.Equal(0u, RulesNet.ClientFeatures(RulesNative.HookNoClip | RulesNative.HookGlideSteer));
    }

    [Fact]
    public void AConnectionIsReadyForTheSpeedsOnceItsGameSaysSo()
    {
        var peer = Peer(950);
        try
        {
            Assert.False(RulesNet.FlightSpeedsReady(peer));
            Assert.False(RulesNet.FlightSpeedsReady(null));
            RulesNet.ClientHooksOf(peer, RulesNative.HookFlightKey);  // a 33.22 game
            Assert.False(RulesNet.FlightSpeedsReady(peer));
            RulesNet.ClientHooksOf(peer, RulesNative.HookFlightKey, RulesNet.FeatureFlightSpeeds);
            Assert.True(RulesNet.FlightSpeedsReady(peer));
            RulesNet.ClientHooksOf(peer, RulesNative.HookFlightKey);  // the game says it no longer does
            Assert.False(RulesNet.FlightSpeedsReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureFlightSpeeds);
            Assert.True(RulesNet.FlightSpeedsReady(peer));
            typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(peer, NetPeerState.Closed);
            Assert.False(RulesNet.FlightSpeedsReady(peer));
        }
        finally
        {
            RulesNet.ClientHooksOf(peer, 0);
        }
    }

    [Fact]
    public void TheSummaryNamesASpeedThatIsNotTheDefault()
    {
        Assert.DoesNotContain("up and down", Combine(Flight).ToString());
        Assert.DoesNotContain("flight vertical", Combine(Flight).Native.ToString());
        Assert.Contains("character flight (anywhere, up and down 3 m/s, x2 with sprint)", Combine(Flight, Slow).ToString());
        Assert.Contains("character flight (anywhere, up and down 3 m/s)", Combine(Flight, new PlayerRules { FlightVerticalSpeed = 3 }).ToString());
        Assert.Contains("character flight (anywhere, up and down x1 with sprint)", Combine(Flight, new PlayerRules { FlightVerticalSprintFactor = 1 }).ToString());
        Assert.Contains("NoClip (up and down 3 m/s, x2 with sprint)", Combine(new PlayerRules { NoClip = true }, Slow).ToString());
        Assert.Contains("flight vertical 3 m/s x2 with sprint", Combine(Flight, Slow).Native.ToString());
    }

    [Fact]
    public void TheSpeedsGrantNothingInCreativeMode()
    {
        var flight = CreativeEffects.All.Single(e => e.Name == "character-flight");
        Assert.Contains("FlightVerticalSpeed", flight.Fields.Select(f => f.Name));
        Assert.Contains("FlightVerticalSprintFactor", flight.Fields.Select(f => f.Name));
        Assert.False(flight.Requested(Slow));
        Assert.False(flight.Requested(new PlayerRules { FlightVerticalSpeed = 0 }));
        Assert.True(flight.Requested(Flight with { FlightVerticalSpeed = 3 }));
    }

    private static byte[] Body(RulesNativePart part) => Body(w => RulesNet.WriteRules(RulesNet.MessageOf(part), w));

    private static byte[] Body(Action<NetWriter> write)
    {
        var w = new NetWriter();
        write(w);
        return w.ToArray();
    }

    private static NetPeer Peer(uint id)
    {
        var p = (NetPeer)Activator.CreateInstance(typeof(NetPeer), BindingFlags.Instance | BindingFlags.NonPublic, null, [id], null)!;
        typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(p, NetPeerState.Ready);
        return p;
    }
}
