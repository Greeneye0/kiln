// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Rules.Tests;

// PlayerRules.NoGlider and PlayerRules.FallSpeed (0.2.0-dev.32.12): how they combine, their checks, the native part and
// its ABI, what the server holds back from a game without the fall-speed hook, the wire with older and newer peers, the
// client's confirmation, availability, and JSON.
public sealed class NoGliderFallSpeedTests
{
    private static readonly EntityId P = new(3);

    private static EffectiveRules Combine(params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), RulesLimits.Default);

    private static byte[] Body(RulesNativePart part)
    {
        var w = new NetWriter();
        RulesNet.WriteRules(RulesNet.MessageOf(part), w);
        return w.ToArray();
    }

    [Fact]
    public void NoGliderIsASwitchAndFallSpeedAMultiplier()
    {
        Assert.False(Combine().NoGlider);
        Assert.Equal(1, Combine().FallSpeed);
        Assert.True(Combine(new PlayerRules { NoGlider = true }).NoGlider);
        Assert.False(Combine(new PlayerRules { NoGlider = true }, new PlayerRules { NoGlider = false }).NoGlider);  // a denial wins
        Assert.Equal(0.25, Combine(new PlayerRules { FallSpeed = 0.5 }, new PlayerRules { FallSpeed = 0.5 }).FallSpeed);
        Assert.Equal(PlayerRules.FallSpeedLimit, Combine(new PlayerRules { FallSpeed = 5 }, new PlayerRules { FallSpeed = 5 }).FallSpeed);
        Assert.Equal(0, Combine(new PlayerRules { FallSpeed = 0 }).FallSpeed);
        Assert.Equal(1, Combine(new PlayerRules { FallSpeed = double.NaN }).FallSpeed);  // not a multiplier: no say
        var both = Combine(new PlayerRules { NoGlider = true, FallSpeed = 0.5 });
        Assert.False(both.IsDefault);
        Assert.Contains("no glider", both.ToString());
        Assert.Contains("falls x0.5", both.ToString());
        Assert.Contains("no falling", Combine(new PlayerRules { FallSpeed = 0 }).ToString());
        Assert.True(Combine(new PlayerRules { NoGlider = false, FallSpeed = 1 }).IsDefault);
    }

    [Fact]
    public void AZeroFallSpeedWinsEvenAfterMultiplierOverflow()
    {
        var fast = Enumerable.Repeat(new PlayerRules { FallSpeed = PlayerRules.FallSpeedLimit }, 310).ToArray();
        Assert.Equal(PlayerRules.FallSpeedLimit, Combine(fast).FallSpeed);
        var stopped = new PlayerRules { FallSpeed = 0 };
        foreach (var sets in new[] { fast.Append(stopped).ToArray(), fast.Prepend(stopped).ToArray() })
        {
            var combined = Combine(sets);
            Assert.Equal(0, combined.FallSpeed);
            Assert.Equal(0f, combined.Native.FallSpeed);
        }
    }

    [Fact]
    public void ProblemsNameTheFallSpeed()
    {
        Assert.Empty(new PlayerRules { FallSpeed = 0 }.Problems());
        Assert.Empty(new PlayerRules { FallSpeed = PlayerRules.FallSpeedLimit }.Problems());
        Assert.Contains(new PlayerRules { FallSpeed = -1 }.Problems(), p => p.StartsWith("fallSpeed:"));
        Assert.Contains(new PlayerRules { FallSpeed = double.NaN }.Problems(), p => p.StartsWith("fallSpeed:"));
        Assert.Contains(new PlayerRules { FallSpeed = 11 }.Problems(), p => p.StartsWith("fallSpeed:"));
    }

    [Fact]
    public void JsonAndWithCarryBoth()
    {
        var rules = PlayerRules.FromJson("""{"noGlider":true,"fallSpeed":0.4}""");
        Assert.True(rules.NoGlider);
        Assert.Equal(0.4, rules.FallSpeed);
        Assert.Equal(rules, PlayerRules.FromJson(rules.ToJson()));
        var merged = new PlayerRules { NoGlider = false, FallSpeed = 2 }.With(new PlayerRules { FallSpeed = 0.5 });
        Assert.False(merged.NoGlider);
        Assert.Equal(0.5, merged.FallSpeed);
    }

    [Fact]
    public void TheNativePartAppendsTheFallSpeedAndTheFlag()
    {
        Assert.Equal(140, Marshal.SizeOf<RulesNative.Player>());  // 0.2.0-dev.33.23 appended the flight's vertical speeds, 1.0 the air jumps, updrafts and glide turn back
        Assert.Equal(68, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.FallSpeed)));
        Assert.Equal(0x100000u, RulesNative.NoGlider);
        Assert.Equal((0x400000u, 0x800000u), (RulesNative.HookNoGlider, RulesNative.HookFallSpeed));
        var part = Combine(new PlayerRules { NoGlider = true, FallSpeed = 0.5 }).Native;
        Assert.Equal(RulesNative.NoGlider, part.Flags);
        Assert.Equal(0.5f, part.FallSpeed);
        var n = RulesNative.Of(part);
        Assert.Equal((140u, 0.5f, RulesNative.NoGlider), (n.Size, n.FallSpeed, n.Flags));
        Assert.Equal(1f, RulesNative.Of(RulesNativePart.Default).FallSpeed);  // the default struct falls at the game's speed
        Assert.Contains("fall speed x0.5", part.ToString());
    }

    [Fact]
    public void OnlyTheFallSpeedIsPredicted()
    {
        // NoGlider: the server's answer holds for every game (one without the hook is corrected), so it is never held back
        var noGlider = Combine(new PlayerRules { NoGlider = true }).Native;
        Assert.False(noGlider.HasPredicted);
        Assert.Equal(noGlider, noGlider.WithoutFallSpeed);
        var fall = Combine(new PlayerRules { FallSpeed = 0.5 }).Native;
        Assert.True(fall.HasPredicted);
        Assert.True(fall.HasFallSpeed);
        Assert.Equal(RulesNativePart.Default, fall.WithoutPredicted);
        Assert.Equal(RulesNativePart.Default, fall.WithoutFallSpeed);
        var mixed = Combine(new PlayerRules { NoGlider = true, FallSpeed = 0.5, BuildCost = 0 }).Native;
        Assert.Equal(RulesNative.NoGlider, mixed.WithoutPredicted.Flags);
        Assert.Equal(1f, mixed.WithoutPredicted.FallSpeed);
        Assert.Equal(0f, mixed.WithoutPredicted.BuildCost);
    }

    [Fact]
    public void TheWireAppendsTheFallSpeedAfterTheViewDistances()
    {
        var sent = RulesNativePart.Default with { Flags = RulesNative.NoGlider, PlayerNearDistance = 80, FallSpeed = 0.25f };
        var body = Body(sent);
        Assert.Equal(72, body.Length);
        Assert.Equal(80f, BitConverter.ToSingle(body, 64));
        Assert.Equal(0.25f, BitConverter.ToSingle(body, 68));
        var r = new NetReader(body);
        Assert.Equal(sent, RulesNet.PartOf(RulesNet.ReadRules(ref r)));
        Assert.Equal("4", RulesNet.ChannelVersion);  // an addition never changes the version
        // an older server's message (dev.32.2: 68 bytes), padded or not: the game's fall
        foreach (var padding in new[] { 0, 1, 2, 3 })
        {
            var old = new NetReader(body[..68].Concat(new byte[padding]).ToArray());
            var msg = RulesNet.ReadRules(ref old);
            Assert.Equal(1f, msg.FallSpeed);
            Assert.Equal(80f, msg.PlayerNearDistance);
            Assert.Equal(RulesNative.NoGlider, RulesNet.PartOf(msg).Flags);
        }
        // an older client reads the fields it knows and leaves the rest
        var older = new NetReader(body);
        Assert.Equal(sent.Flags, older.UInt32());
    }

    [Theory]
    [InlineData(float.NaN, 1f)] [InlineData(float.PositiveInfinity, 1f)] [InlineData(-1f, 1f)] [InlineData(50f, 10f)] [InlineData(0f, 0f)]
    public void AWireFallSpeedIsCleaned(float wire, float kept)
    {
        var r = new NetReader(Body(RulesNativePart.Default with { FallSpeed = wire }));
        Assert.Equal(kept, RulesNet.PartOf(RulesNet.ReadRules(ref r)).FallSpeed);
    }

    private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;

    private static NetPeer Peer(uint id)
    {
        var p = (NetPeer)Activator.CreateInstance(typeof(NetPeer), InstancePrivate, null, [id], null)!;
        typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(p, NetPeerState.Ready);
        return p;
    }

    [Fact]
    public void TheFallSpeedNeedsTheClientsConfirmation()
    {
        Assert.NotEqual(0u, RulesNet.PredictedHooks & RulesNative.HookFallSpeed);  // a client sends its fall-speed hook's bit
        var a = Peer(310);
        Assert.False(RulesNet.FallReady(a));  // an older Kiln never sends it: the game's fall
        RulesNet.ClientHooksOf(a, RulesNative.HookFallSpeed);
        try
        {
            Assert.True(RulesNet.FallReady(a));
            Assert.False(RulesNet.SteerReady(a));  // each hook has its own confirmation
            RulesNet.ClientHooksOf(a, RulesNative.HookGlideSteer);
            Assert.False(RulesNet.FallReady(a));
            RulesNet.ClientHooksOf(a, RulesNative.HookFallSpeed);
            typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(a, NetPeerState.Closed);
            Assert.False(RulesNet.FallReady(a));
            Assert.False(RulesNet.FallReady(null));
        }
        finally { RulesNet.ClientHooksOf(a, 0); }
    }

    [Fact]
    public void ABuildWithoutTheHooksDeniesThemWithAReason()
    {
        var rules = Combine(new PlayerRules { NoGlider = true, FallSpeed = 0.5 });
        var none = RulesCrafting.Supported(rules, 0);
        Assert.False(none.NoGlider);
        Assert.Equal(1, none.FallSpeed);
        Assert.Contains("noGliderUnavailable", none.Denied);
        Assert.Contains("fallSpeedUnavailable", none.Denied);
        var both = RulesCrafting.Supported(rules, RulesNative.HookNoGlider | RulesNative.HookFallSpeed);
        Assert.True(both.NoGlider);
        Assert.Equal(0.5, both.FallSpeed);
        Assert.Empty(both.Denied);
        Assert.Same(rules, RulesCrafting.Supported(rules, RulesNative.HookNoGlider | RulesNative.HookFallSpeed));
        Assert.Contains("rules.no_glider", RulesCaps.Features);
        Assert.Contains("rules.fall_speed", RulesCaps.Features);
    }
}
