// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>Updrafts per flight (PlayerRules.UpdraftsPerFlight, since 1.0): the default, how rule sets combine, validation,
/// the native part both worlds get, kiln:rules message 0 and message 2 with older and newer peers, the read-back where the
/// server has no hook, and the summary text. What the hooks do with the number is native
/// (native/services/rules/updraft_hook_test.cpp).</summary>
public class UpdraftsTests
{
    private static readonly EntityId P = new(7);

    private static EffectiveRules Combine(params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), RulesLimits.Default);

    [Fact]
    public void UnsetLeavesTheGamesOneAndSetsNothing()
    {
        var r = Combine(new PlayerRules { FallSpeed = 0.5 });
        Assert.Null(r.UpdraftsPerFlight);
        Assert.False(r.Native.HasUpdrafts);
        Assert.Equal(0u, r.Native.Flags & RulesNative.Updrafts);
        Assert.False(RulesNativePart.Default.HasUpdrafts);
        Assert.Null(PlayerRules.Creative.UpdraftsPerFlight);
        var native = RulesNative.Of(Combine().Native);
        Assert.Equal(140, Marshal.SizeOf<RulesNative.Player>());
        Assert.Equal(108, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.Updrafts)));
        Assert.Equal(0u, native.Updrafts);
    }

    [Fact]
    public void TheLargestCountWins()
    {
        var r = Combine(new PlayerRules { UpdraftsPerFlight = 2 }, new PlayerRules { UpdraftsPerFlight = 5 },
            new PlayerRules { UpdraftsPerFlight = 0 }, new PlayerRules());
        Assert.Equal(5, r.UpdraftsPerFlight);
        Assert.False(r.IsDefault);
        // zero alone is a rule: no updraft at all
        var none = Combine(new PlayerRules { UpdraftsPerFlight = 0 });
        Assert.Equal(0, none.UpdraftsPerFlight);
        Assert.False(none.IsDefault);
        Assert.True(none.Native.HasUpdrafts);
        Assert.NotEqual(0u, none.Native.Flags & RulesNative.Updrafts);
        // one is the game's own number, asked for: it is a rule and reads back
        Assert.Equal(1, Combine(new PlayerRules { UpdraftsPerFlight = 1 }).UpdraftsPerFlight);
        Assert.Equal(3, new PlayerRules { UpdraftsPerFlight = 1 }.With(new PlayerRules { UpdraftsPerFlight = 3 }).UpdraftsPerFlight);
        Assert.Equal(2, new PlayerRules { UpdraftsPerFlight = 2 }.With(new PlayerRules { FallSpeed = 0.5 }).UpdraftsPerFlight);
    }

    [Fact]
    public void NegativeIsRefusedAndThereIsNoUpperLimit()
    {
        Assert.Contains(new PlayerRules { UpdraftsPerFlight = -1 }.Problems(), p => p.StartsWith("updraftsPerFlight: "));
        Assert.Empty(new PlayerRules { UpdraftsPerFlight = int.MaxValue }.Problems());
        var huge = Combine(new PlayerRules { UpdraftsPerFlight = int.MaxValue });
        Assert.Equal(int.MaxValue, huge.UpdraftsPerFlight);
        Assert.Equal((uint)int.MaxValue, RulesNative.Of(huge.Native).Updrafts);
    }

    [Fact]
    public void MessageZeroAppendsTheNumberOnlyWhenARuleHasIt()
    {
        var without = Body(Combine(new PlayerRules { FallSpeed = 0.5 }).Native);
        var with = Body(Combine(new PlayerRules { FallSpeed = 0.5, UpdraftsPerFlight = 3 }).Native);
        // altar flags, protected teleport id, the flight speeds and the two jump fields keep their places, then the number
        Assert.Equal(without.Length + 28, with.Length);
        var jumps = Body(Combine(new PlayerRules { FallSpeed = 0.5, AirJumps = 2, AirJumpSpeed = 6 }).Native);
        Assert.Equal(jumps.Length + 4, with.Length);
        var r = new NetReader(with);
        var back = RulesNet.PartOf(RulesNet.ReadRules(ref r));
        Assert.Equal(3, back.Updrafts);
        Assert.NotEqual(0u, back.Flags & RulesNative.Updrafts);
        Assert.False(back.HasAirJumps);
        Assert.Equal(0.5f, back.FallSpeed);
        // an older server's message ends before the field: none, with or without the jumps before it
        foreach (var older in new[] { without, jumps })
            for (var padding = 0; padding < 4; padding++)
            {
                var reader = new NetReader(older.Concat(new byte[padding]).ToArray());
                var part = RulesNet.PartOf(RulesNet.ReadRules(ref reader));
                Assert.Equal(0, part.Updrafts);
                Assert.False(part.HasUpdrafts);
            }
        // a padded newer message reads the same
        for (var padding = 1; padding < 4; padding++)
        {
            var padded = new NetReader(with.Concat(new byte[padding]).ToArray());
            var part = RulesNet.PartOf(RulesNet.ReadRules(ref padded));
            Assert.Equal(3, part.Updrafts);
            Assert.True(part.HasUpdrafts);
        }
        var zero = new NetReader(Body(Combine(new PlayerRules { UpdraftsPerFlight = 0 }).Native));
        var none = RulesNet.PartOf(RulesNet.ReadRules(ref zero));
        Assert.Equal(0, none.Updrafts);
        Assert.True(none.HasUpdrafts);
    }

    [Fact]
    public void BothSidesGiveTheHooksTheSameNumber()
    {
        foreach (var count in new[] { 0, 1, 3, 250, int.MaxValue })
        {
            var server = Combine(new PlayerRules { UpdraftsPerFlight = count }).Native;
            var reader = new NetReader(Body(server));
            var client = RulesNet.PartOf(RulesNet.ReadRules(ref reader));
            var a = RulesNative.Of(server);
            var b = RulesNative.Of(client);
            Assert.Equal((a.Flags & RulesNative.Updrafts, a.Updrafts), (b.Flags & RulesNative.Updrafts, b.Updrafts));
        }
    }

    [Fact]
    public void AGameWithoutKilnOrWithoutTheHooksGetsItsOneUpdraft()
    {
        var part = Combine(new PlayerRules { UpdraftsPerFlight = 3, FallSpeed = 0.5 }).Native;
        Assert.True(part.HasPredicted);
        Assert.False(part.WithoutPredicted.HasUpdrafts);
        var without = part.WithoutUpdrafts;
        Assert.Equal((0, 0u), (without.Updrafts, without.Flags & RulesNative.Updrafts));
        Assert.Equal(0.5f, without.FallSpeed);
        Assert.False(Combine(new PlayerRules { UpdraftsPerFlight = 0 }).Native.WithoutPredicted.HasUpdrafts);
    }

    [Fact]
    public void MessageTwoSaysTheGameHasTheHooks()
    {
        Assert.Equal(RulesNet.FeatureUpdrafts, RulesNet.ClientFeatures(0, RulesNative.Hook2Updrafts));
        Assert.Equal(RulesNet.FeatureAirJumps | RulesNet.FeatureUpdrafts,
            RulesNet.ClientFeatures(0, RulesNative.Hook2AirJumps | RulesNative.Hook2Updrafts));
        var peer = Peer(961);
        try
        {
            Assert.False(RulesNet.UpdraftsReady(peer));
            Assert.False(RulesNet.UpdraftsReady(null));
            RulesNet.ClientHooksOf(peer, RulesNative.HookFallSpeed);  // a 33.x game
            Assert.False(RulesNet.UpdraftsReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureUpdrafts);
            Assert.True(RulesNet.UpdraftsReady(peer));
            Assert.False(RulesNet.AirJumpsReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureAirJumps);  // its hooks went
            Assert.False(RulesNet.UpdraftsReady(peer));
        }
        finally
        {
            RulesNet.ClientHooksOf(peer, 0);
        }
    }

    [Fact]
    public void WithoutTheServersHookTheReadBackSaysSo()
    {
        var on = Combine(new PlayerRules { UpdraftsPerFlight = 3 });
        var off = RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2AirJumps);
        Assert.Null(off.UpdraftsPerFlight);
        Assert.Contains("updraftsUnavailable", off.Denied);
        Assert.False(off.Native.HasUpdrafts);
        Assert.Same(on, RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2Updrafts));
    }

    [Fact]
    public void TheSummaryNamesIt()
    {
        Assert.Equal("updrafts per flight: 3", Combine(new PlayerRules { UpdraftsPerFlight = 3 }).ToString());
        Assert.Equal("updrafts per flight: 0", Combine(new PlayerRules { UpdraftsPerFlight = 0 }).ToString());
        Assert.Contains("updrafts per flight 2", Combine(new PlayerRules { UpdraftsPerFlight = 2 }).Native.ToString());
        Assert.DoesNotContain("updrafts", Combine(new PlayerRules { FallSpeed = 0.5 }).Native.ToString());
    }

    [Fact]
    public void TheCapabilityIsListed() => Assert.Contains("rules.updrafts", RulesCaps.Features);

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
