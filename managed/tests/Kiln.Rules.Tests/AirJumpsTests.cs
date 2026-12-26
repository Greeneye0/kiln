// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>Jumps in the air (PlayerRules.AirJumps and AirJumpSpeed, since 1.0): the defaults, how rule sets combine,
/// validation, the native part both worlds get, kiln:rules message 0 and message 2 with older and newer peers, the read-back
/// where the server has no hook, and the summary text. What the hooks do with these numbers is native
/// (native/services/rules/air_hook_test.cpp).</summary>
public class AirJumpsTests
{
    private static readonly EntityId P = new(7);

    private static EffectiveRules Combine(params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), RulesLimits.Default);

    [Fact]
    public void UnsetLeavesTheGamesDoubleJumpAndSetsNothing()
    {
        var r = Combine(new PlayerRules { FallSpeed = 0.5 });
        Assert.Null(r.AirJumps);
        Assert.Null(r.AirJumpSpeed);
        Assert.False(r.Native.HasAirJumps);
        Assert.Equal(0u, r.Native.Flags & RulesNative.AirJumps);
        Assert.False(RulesNativePart.Default.HasAirJumps);
        Assert.True(Combine().Native.IsDefault);
        Assert.Null(PlayerRules.Creative.AirJumps);
        Assert.Null(PlayerRules.Creative.AirJumpSpeed);
        var native = RulesNative.Of(Combine().Native);
        Assert.Equal(140, Marshal.SizeOf<RulesNative.Player>());
        Assert.Equal(140u, native.Size);
        Assert.Equal(100, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.AirJumps)));
        Assert.Equal(104, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.AirJumpSpeed)));
        Assert.Equal(280, (int)Marshal.OffsetOf<RulesNative.Status>(nameof(RulesNative.Status.Hooks2)));
        Assert.Equal((0u, 0f), (native.AirJumps, native.AirJumpSpeed));
    }

    [Fact]
    public void TheLargestCountAndSpeedWin()
    {
        var r = Combine(new PlayerRules { AirJumps = 1, AirJumpSpeed = 8 }, new PlayerRules { AirJumps = 3 },
            new PlayerRules { AirJumps = 0, AirJumpSpeed = 4 }, new PlayerRules());
        Assert.Equal(3, r.AirJumps);
        Assert.Equal(8.0, r.AirJumpSpeed);
        Assert.False(r.IsDefault);
        // zero alone is a rule (no jump in the air at all), and a later owner's higher count beats it
        var none = Combine(new PlayerRules { AirJumps = 0 });
        Assert.Equal(0, none.AirJumps);
        Assert.True(none.Native.HasAirJumps);
        Assert.NotEqual(0u, none.Native.Flags & RulesNative.AirJumps);
        Assert.Equal(2, Combine(new PlayerRules { AirJumps = 0 }, new PlayerRules { AirJumps = 2 }).AirJumps);
        // a speed of 0 is the game's own, as no value
        var speedOnly = Combine(new PlayerRules { AirJumpSpeed = 0 });
        Assert.Null(speedOnly.AirJumpSpeed);
        Assert.False(speedOnly.Native.HasAirJumps);
        // the speed without a count changes the game's own double jump: no flag, so its skill still counts
        var lift = Combine(new PlayerRules { AirJumpSpeed = 6 });
        Assert.True(lift.Native.HasAirJumps);
        Assert.Equal(0u, lift.Native.Flags & RulesNative.AirJumps);
        Assert.Equal((0u, 6f), (RulesNative.Of(lift.Native).AirJumps, RulesNative.Of(lift.Native).AirJumpSpeed));
    }

    [Fact]
    public void WithKeepsWhatTheOtherDoesNotSet()
    {
        var both = new PlayerRules { AirJumps = 2, AirJumpSpeed = 5 }.With(new PlayerRules { AirJumps = 4 });
        Assert.Equal((4, 5.0), (both.AirJumps, both.AirJumpSpeed));
    }

    [Fact]
    public void NegativeAndNotANumberAreRefusedAndThereIsNoUpperLimit()
    {
        Assert.Contains(new PlayerRules { AirJumps = -1 }.Problems(), p => p.StartsWith("airJumps: "));
        foreach (var bad in new[] { -1, double.NaN, double.NegativeInfinity })
            Assert.Contains(new PlayerRules { AirJumpSpeed = bad }.Problems(), p => p.StartsWith("airJumpSpeed: "));
        foreach (var fine in new[] { 0, 0.5, 6, 1000, 1e300, double.PositiveInfinity })
            Assert.Empty(new PlayerRules { AirJumpSpeed = fine }.Problems());
        Assert.Empty(new PlayerRules { AirJumps = int.MaxValue }.Problems());
        // taken as asked, with one line for the log from 100 m/s up
        foreach (var quiet in new double?[] { null, 0, 8, 100 }) Assert.Empty(new PlayerRules { AirJumpSpeed = quiet }.Warnings());
        foreach (var loud in new[] { 101, 1e300, double.PositiveInfinity })
            Assert.StartsWith("airJumpSpeed: ", Assert.Single(new PlayerRules { AirJumpSpeed = loud }.Warnings()));
        var huge = Combine(new PlayerRules { AirJumps = int.MaxValue, AirJumpSpeed = 1e300 });
        Assert.Equal(int.MaxValue, huge.AirJumps);
        Assert.Equal(float.MaxValue, huge.Native.AirJumpSpeed);
        Assert.Equal((uint)int.MaxValue, RulesNative.Of(huge.Native).AirJumps);
    }

    [Fact]
    public void MessageZeroAppendsTheJumpsOnlyWhenARuleHasThem()
    {
        var without = Body(Combine(new PlayerRules { FallSpeed = 0.5 }).Native);
        var with = Body(Combine(new PlayerRules { FallSpeed = 0.5, AirJumps = 2, AirJumpSpeed = 6 }).Native);
        // altar flags, protected teleport id and the two flight speeds keep their places, then the count and the speed
        Assert.Equal(without.Length + 24, with.Length);
        var r = new NetReader(with);
        var back = RulesNet.PartOf(RulesNet.ReadRules(ref r));
        Assert.Equal((2, 6f), (back.AirJumps, back.AirJumpSpeed));
        Assert.NotEqual(0u, back.Flags & RulesNative.AirJumps);
        Assert.Equal(0.5f, back.FallSpeed);
        // an older server's message ends before the fields: none
        for (var padding = 0; padding < 4; padding++)
        {
            var older = new NetReader(without.Concat(new byte[padding]).ToArray());
            var part = RulesNet.PartOf(RulesNet.ReadRules(ref older));
            Assert.Equal((0, 0f), (part.AirJumps, part.AirJumpSpeed));
            Assert.False(part.HasAirJumps);
        }
        // a padded newer message reads the same
        for (var padding = 1; padding < 4; padding++)
        {
            var padded = new NetReader(with.Concat(new byte[padding]).ToArray());
            var part = RulesNet.PartOf(RulesNet.ReadRules(ref padded));
            Assert.Equal((2, 6f), (part.AirJumps, part.AirJumpSpeed));
        }
        // a count with no speed
        var zero = new NetReader(Body(Combine(new PlayerRules { AirJumps = 0 }).Native));
        var none = RulesNet.PartOf(RulesNet.ReadRules(ref zero));
        Assert.Equal((0, 0f), (none.AirJumps, none.AirJumpSpeed));
        Assert.True(none.HasAirJumps);
    }

    [Fact]
    public void BothSidesGiveTheHooksTheSameNumbers()
    {
        // the server pushes Native into its hooks; the player's game gets it through message 0 and pushes what it read
        foreach (var rules in new[]
                 {
                     new PlayerRules { AirJumps = 3 }, new PlayerRules { AirJumpSpeed = 7.5 },
                     new PlayerRules { AirJumps = 0 }, new PlayerRules { AirJumps = 249, AirJumpSpeed = 4 },
                 })
        {
            var server = Combine(rules).Native;
            var bytes = Body(server);
            var reader = new NetReader(bytes);
            var client = RulesNet.PartOf(RulesNet.ReadRules(ref reader));
            var a = RulesNative.Of(server);
            var b = RulesNative.Of(client);
            Assert.Equal((a.Flags & RulesNative.AirJumps, a.AirJumps, a.AirJumpSpeed), (b.Flags & RulesNative.AirJumps, b.AirJumps, b.AirJumpSpeed));
        }
    }

    [Fact]
    public void AGameWithoutKilnOrWithoutTheHooksGetsItsOwnDoubleJump()
    {
        var part = Combine(new PlayerRules { AirJumps = 2, AirJumpSpeed = 6, FallSpeed = 0.5 }).Native;
        Assert.True(part.HasPredicted);
        Assert.False(part.WithoutPredicted.HasAirJumps);
        var without = part.WithoutAirJumps;
        Assert.Equal((0, 0f, 0u), (without.AirJumps, without.AirJumpSpeed, without.Flags & RulesNative.AirJumps));
        Assert.Equal(0.5f, without.FallSpeed);
        Assert.False(Combine(new PlayerRules { AirJumps = 0 }).Native.WithoutPredicted.HasAirJumps);
    }

    [Fact]
    public void MessageTwoSaysTheGameHasTheHooks()
    {
        Assert.Equal(0u, RulesNet.ClientFeatures(0));
        Assert.Equal(RulesNet.FeatureAirJumps, RulesNet.ClientFeatures(0, RulesNative.Hook2AirJumps));
        Assert.Equal(RulesNet.FeatureAirJumps | RulesNet.FeatureFlightSpeeds,
            RulesNet.ClientFeatures(RulesNative.HookFlight, RulesNative.Hook2AirJumps));
        var peer = Peer(960);
        try
        {
            Assert.False(RulesNet.AirJumpsReady(peer));
            Assert.False(RulesNet.AirJumpsReady(null));
            RulesNet.ClientHooksOf(peer, RulesNative.HookFallSpeed);  // a 33.x game
            Assert.False(RulesNet.AirJumpsReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureAirJumps);
            Assert.True(RulesNet.AirJumpsReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureFlightSpeeds);  // its hooks went
            Assert.False(RulesNet.AirJumpsReady(peer));
        }
        finally
        {
            RulesNet.ClientHooksOf(peer, 0);
        }
    }

    [Fact]
    public void WithoutTheServersHookTheReadBackSaysSo()
    {
        var on = Combine(new PlayerRules { AirJumps = 2, AirJumpSpeed = 6 });
        var off = RulesCrafting.Supported(on, uint.MaxValue, hooks2: 0);
        Assert.Null(off.AirJumps);
        Assert.Null(off.AirJumpSpeed);
        Assert.Contains("airJumpsUnavailable", off.Denied);
        Assert.False(off.Native.HasAirJumps);
        Assert.Same(on, RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2AirJumps));
        var nothing = Combine(new PlayerRules { FallSpeed = 0.5 });
        Assert.Same(nothing, RulesCrafting.Supported(nothing, uint.MaxValue, hooks2: 0));  // nothing to deny
    }

    [Fact]
    public void TheSummaryNamesThem()
    {
        Assert.Equal("jumps in the air: 2, a jump from a fall at 6 m/s or more",
            Combine(new PlayerRules { AirJumps = 2, AirJumpSpeed = 6 }).ToString());
        Assert.Equal("jumps in the air: no limit", Combine(new PlayerRules { AirJumps = 250 }).ToString());
        Assert.Equal("jumps in the air: 0", Combine(new PlayerRules { AirJumps = 0 }).ToString());
        Assert.Contains("jumps in the air 2", Combine(new PlayerRules { AirJumps = 2 }).Native.ToString());
        Assert.DoesNotContain("jumps in the air", Combine(new PlayerRules { FallSpeed = 0.5 }).Native.ToString());
    }

    [Fact]
    public void TheCapabilityIsListed() => Assert.Contains("rules.air_jumps", RulesCaps.Features);

    private static byte[] Body(RulesNativePart part)
    {
        var w = new NetWriter();
        RulesNet.WriteRules(RulesNet.MessageOf(part), w);
        return w.ToArray();
    }

    private static NetPeer Peer(uint id)
    {
        var p = (NetPeer)Activator.CreateInstance(typeof(NetPeer), BindingFlags.Instance | BindingFlags.NonPublic, null, [id], null)!;
        typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(p, NetPeerState.Ready);
        return p;
    }
}
