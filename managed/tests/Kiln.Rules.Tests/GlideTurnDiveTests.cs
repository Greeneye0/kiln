// SPDX-License-Identifier: MIT
extern alias rulesapi;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using RulesApi = rulesapi::Kiln.Rules;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>PlayerRules.GlideTurn (GlideTurnRule.Factor, .FactorWhileBack and .DiveOnHeldForward; since 1.0): off unless
/// a rule asks, works with or without GlideSteer, how rule sets and native layers combine, validation and warnings, the
/// native part both worlds get, kiln:rules message 0 and message 2 with older peers. What the two hooks do with the
/// numbers and the Back-held stick threshold is native (native/services/rules/glide_input_hook_test.cpp,
/// glide_steer_test.cpp).</summary>
public class GlideTurnDiveTests
{
    private static readonly EntityId P = new(7);

    private static EffectiveRules Combine(RulesLimits limits, params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), limits);

    private static EffectiveRules Combine(params PlayerRules[] sets) => Combine(RulesLimits.Default, sets);

    private static PlayerRules Turn(double? factor = null, double? back = null, bool dive = false) =>
        new() { GlideTurn = new() { Factor = factor, FactorWhileBack = back, DiveOnHeldForward = dive } };

    private static (float Turn, uint Options, float Back) Values(RulesNative.Player p) =>
        (p.GlideTurn, p.GlideOptions, p.GlideTurnBack);

    private static uint _hooks2;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Status(RulesNative.Status* s)
    {
        s->Hooks2 = _hooks2;
        return 0;
    }

    [Theory]
    [InlineData(0u, false, false)]
    [InlineData(RulesNative.Hook2GlideTurn, true, false)]
    [InlineData(RulesNative.Hook2GlideDive, false, true)]
    [InlineData(RulesNative.Hook2GlideTurn | RulesNative.Hook2GlideDive, true, true)]
    public unsafe void StatusNamesTurnAndDiveIndependently(uint hooks, bool turn, bool dive)
    {
        var field = typeof(RulesNative).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        var table = new RulesNative.Table { GetStatus = &Status };
        _hooks2 = hooks;
        field.SetValue(null, Pointer.Box(&table, field.FieldType));
        try
        {
            var status = RulesApi.Status()!;
            Assert.Equal((turn, dive), (status.GlideTurn, status.GlideDive));
            Assert.Contains(turn ? "glider turn available" : "glider turn unavailable", status.Detail);
            Assert.Contains(dive ? "held dive available" : "held dive unavailable", status.Detail);
        }
        finally { field.SetValue(null, previous); }
    }

    [Fact]
    public void GlideTurnIsItsOwnRuleBesideGlideSteer()
    {
        Assert.NotNull(typeof(PlayerRules).GetProperty(nameof(PlayerRules.GlideTurn)));
        Assert.NotNull(typeof(EffectiveRules).GetProperty(nameof(EffectiveRules.GlideTurn)));
        Assert.Null(typeof(GlideSteerRule).GetProperty("TurnFactor"));
        Assert.Null(typeof(GlideSteerRule).GetProperty("DiveOnHeldForward"));
        Assert.NotNull(typeof(GlideSteerRule).GetProperty(nameof(GlideSteerRule.PullUpFactor)));
        Assert.Contains("rules.glide_turn", RulesCaps.Features);
        Assert.Contains("rules.glide_dive", RulesCaps.Features);
    }

    [Fact]
    public void TheyAreOffUnlessARuleAsks()
    {
        Assert.Null(new GlideTurnRule().Factor);
        Assert.Null(new GlideTurnRule().FactorWhileBack);
        Assert.False(new GlideTurnRule().DiveOnHeldForward);
        // (a set 1 does go out, as a value: ANativeOwnersValuesJoinTheManagedOnes; natively it asks for no hook)
        foreach (var rules in new[] { PlayerRules.Creative, Turn(), new PlayerRules { GlideSteer = new() }, new PlayerRules { FallSpeed = 0.5 } })
        {
            var e = Combine(rules);
            Assert.Null(e.GlideTurn);
            var part = e.Native;
            Assert.False(part.HasGlideTurn);
            Assert.False(part.HasGlideTurnFactor);
            Assert.False(part.HasGlideTurnBack);
            Assert.False(part.HasGlideDive);
            Assert.Equal((0f, 0u, 0f), Values(RulesNative.Of(part)));
            Assert.DoesNotContain("glider turning", e.ToString());
        }
        Assert.True(Combine(Turn()).IsDefault);
        Assert.Equal(140, Marshal.SizeOf<RulesNative.Player>());
        Assert.Equal(128, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.GlideTurn)));
        Assert.Equal(132, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.GlideOptions)));
        Assert.Equal(136, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.GlideTurnBack)));
    }

    [Fact]
    public void JsonLeavesThemOutWhenUnsetAndReadsThemBack()
    {
        var plain = new PlayerRules { GlideSteer = new GlideSteerRule() }.ToJson();
        Assert.DoesNotContain("glideTurn", plain);
        var emptyTurn = Turn().ToJson();
        Assert.DoesNotContain("factor", emptyTurn);
        Assert.DoesNotContain("factorWhileBack", emptyTurn);
        Assert.DoesNotContain("diveOnHeldForward", emptyTurn);
        var set = Turn(1.5, 3, true);
        Assert.Equal(set, PlayerRules.FromJson(set.ToJson()));
        Assert.Equal(Turn(), PlayerRules.FromJson("""{ "glideTurn": { "factor": null, "factorWhileBack": null } }"""));
        Assert.Throws<JsonException>(() => PlayerRules.FromJson("""{ "glideSteer": { "turnFactor": 2 } }"""));
        Assert.Throws<JsonException>(() => PlayerRules.FromJson("""{ "glideSteer": { "diveOnHeldForward": true } }"""));
        Assert.Equal(3d, Turn(2).With(Turn(back: 3)).GlideTurn!.FactorWhileBack);
        Assert.Equal(2d, Turn(2).With(new PlayerRules()).GlideTurn!.Factor);
    }

    [Fact]
    public void FactorBackAndDiveWorkWithoutGlideSteerAndMergeSeparately()
    {
        // Factor alone without GlideSteer
        var plain = Combine(Turn(2));
        Assert.Null(plain.GlideSteer);
        Assert.Equal(0u, plain.Native.Flags & RulesNative.GlideSteer);
        Assert.Equal(2d, plain.GlideTurn!.Factor);
        Assert.Null(plain.GlideTurn.FactorWhileBack);
        Assert.False(plain.GlideTurn.DiveOnHeldForward);
        Assert.True(plain.Native.HasGlide);
        Assert.True(plain.Native.HasPredicted);
        Assert.Equal((2f, RulesNative.GlideTurnSet, 0f), Values(RulesNative.Of(plain.Native)));

        // FactorWhileBack alone without GlideSteer
        var backOnly = Combine(Turn(back: 3));
        Assert.Null(backOnly.GlideSteer);
        Assert.Equal(0u, backOnly.Native.Flags & RulesNative.GlideSteer);
        Assert.Null(backOnly.GlideTurn!.Factor);
        Assert.Equal(3d, backOnly.GlideTurn.FactorWhileBack);
        Assert.False(backOnly.GlideTurn.DiveOnHeldForward);
        Assert.True(backOnly.Native.HasGlide);
        Assert.True(backOnly.Native.HasPredicted);
        Assert.True(backOnly.Native.HasGlideTurn);
        Assert.False(backOnly.Native.HasGlideTurnFactor);
        Assert.True(backOnly.Native.HasGlideTurnBack);
        Assert.Equal((0f, RulesNative.GlideTurnBackSet, 3f), Values(RulesNative.Of(backOnly.Native)));
        Assert.Contains("turns x3 while back", backOnly.ToString());
        Assert.Contains("turn while back x3", backOnly.Native.ToString());

        // DiveOnHeldForward alone without GlideSteer
        var diveOnly = Combine(Turn(dive: true));
        Assert.Null(diveOnly.GlideSteer);
        Assert.Null(diveOnly.GlideTurn!.Factor);
        Assert.Null(diveOnly.GlideTurn.FactorWhileBack);
        Assert.True(diveOnly.GlideTurn.DiveOnHeldForward);
        Assert.True(diveOnly.Native.HasGlide);
        Assert.True(diveOnly.Native.HasPredicted);
        Assert.False(diveOnly.Native.HasGlideTurn);
        Assert.True(diveOnly.Native.HasGlideDive);
        Assert.Equal((0f, RulesNative.GlideDiveOnHeld, 0f), Values(RulesNative.Of(diveOnly.Native)));

        // Merge of multiple sets: largest Factor and largest FactorWhileBack separately; unset says nothing
        Assert.Equal(0.5, Combine(Turn(0.5), Turn()).GlideTurn!.Factor);
        Assert.Equal(0.5, Combine(Turn(back: 0.5), Turn()).GlideTurn!.FactorWhileBack);
        var e = Combine(Turn(0.5, 4), Turn(2, 1.5), Turn(dive: true));
        Assert.Null(e.GlideSteer);
        Assert.Equal((2d, 4d, true), (e.GlideTurn!.Factor!.Value, e.GlideTurn.FactorWhileBack!.Value, e.GlideTurn.DiveOnHeldForward));
        Assert.Equal((2f, RulesNative.GlideTurnSet | RulesNative.GlideTurnBackSet | RulesNative.GlideDiveOnHeld, 4f), Values(RulesNative.Of(e.Native)));
        Assert.Contains("turns x2", e.ToString());
        Assert.Contains("turns x4 while back", e.ToString());
        Assert.Contains("a held forward dives", e.ToString());
        Assert.Contains("turn x2", e.Native.ToString());
        Assert.Contains("turn while back x4", e.Native.ToString());
        // With GlideSteer as well: both stay independent and GlideSteer is unchanged
        var withSteer = Combine(new PlayerRules { GlideSteer = new() { MaxClimbAngle = 45, PullUpFactor = 2 } }, Turn(2, 3, true));
        Assert.Equal((45d, 2d), (withSteer.GlideSteer!.MaxClimbAngle, withSteer.GlideSteer.PullUpFactor!.Value));
        Assert.Equal((2d, 3d, true), (withSteer.GlideTurn!.Factor!.Value, withSteer.GlideTurn.FactorWhileBack!.Value, withSteer.GlideTurn.DiveOnHeldForward));
    }

    [Fact]
    public void OnlyWhatIsNoNumberIsRefusedAndZeroNegativeAndLargeGetOneWarning()
    {
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Contains(Turn(bad).Problems(), p => p.StartsWith("glideTurn.factor: "));
            Assert.Contains(Turn(back: bad).Problems(), p => p.StartsWith("glideTurn.factorWhileBack: "));
            Assert.Null(Combine(Turn(bad)).GlideTurn);
            Assert.Null(Combine(Turn(back: bad)).GlideTurn);
        }
        foreach (var odd in new[] { 0, -1, 100000, 1e300, -1e300 })
        {
            Assert.Empty(Turn(odd).Problems());
            Assert.StartsWith("glideTurn.factor: ", Assert.Single(Turn(odd).Warnings()));
            Assert.Equal(odd, Combine(Turn(odd)).GlideTurn!.Factor);
            var (turn, options, back) = Values(RulesNative.Of(Combine(Turn(odd)).Native));
            Assert.Equal((float)Math.Clamp(odd, -float.MaxValue, float.MaxValue), turn);
            Assert.Equal((RulesNative.GlideTurnSet, 0f), (options, back));  // a set 0 is told from none

            Assert.Empty(Turn(back: odd).Problems());
            Assert.StartsWith("glideTurn.factorWhileBack: ", Assert.Single(Turn(back: odd).Warnings()));
            Assert.Equal(odd, Combine(Turn(back: odd)).GlideTurn!.FactorWhileBack);
            var (t2, opt2, b2) = Values(RulesNative.Of(Combine(Turn(back: odd)).Native));
            Assert.Equal((0f, RulesNative.GlideTurnBackSet, (float)Math.Clamp(odd, -float.MaxValue, float.MaxValue)), (t2, opt2, b2));
        }
        foreach (var plain in new double?[] { null, 0.01, 1, 10 })
        {
            Assert.Empty(Turn(plain).Warnings());
            Assert.Empty(Turn(back: plain).Warnings());
        }
        Assert.Equal(0d, Combine(Turn(-1), Turn(0), Turn()).GlideTurn!.Factor);
        Assert.Equal(0d, Combine(Turn(back: -1), Turn(back: 0), Turn()).GlideTurn!.FactorWhileBack);
    }

    [Fact]
    public void AServerWithoutAHookTellsThePlayersGameNothingOfIt()
    {
        // the player's game has both hooks and does what message 0 says: a value this server cannot follow must not go out
        var on = Combine(new PlayerRules { GlideSteer = new() }, Turn(2, 3, true));
        var noTurn = RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2GlideDive);
        Assert.Equal(GlideSteerRule.Default, noTurn.GlideSteer);
        Assert.Equal(((double?)null, (double?)null, true),
            (noTurn.GlideTurn!.Factor, noTurn.GlideTurn.FactorWhileBack, noTurn.GlideTurn.DiveOnHeldForward));
        Assert.Equal(["glideTurnUnavailable"], noTurn.Denied);
        Assert.False(noTurn.Native.HasGlideTurn);
        Assert.True(noTurn.Native.HasGlideDive);

        // FactorWhileBack alone without Hook2GlideTurn is denied too, leaving GlideTurn null when nothing else is asked
        var backOnly = Combine(Turn(back: 3));
        var backDenied = RulesCrafting.Supported(backOnly, uint.MaxValue, hooks2: 0);
        Assert.Null(backDenied.GlideTurn);
        Assert.Equal(["glideTurnUnavailable"], backDenied.Denied);
        Assert.False(backDenied.Native.HasGlideTurn);

        var noDive = RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2GlideTurn);
        Assert.Equal(((double?)2, (double?)3, false),
            (noDive.GlideTurn!.Factor, noDive.GlideTurn.FactorWhileBack, noDive.GlideTurn.DiveOnHeldForward));
        Assert.Equal(["glideDiveUnavailable"], noDive.Denied);
        Assert.True(noDive.Native.HasGlideTurn);
        Assert.False(noDive.Native.HasGlideDive);

        var neither = RulesCrafting.Supported(on, uint.MaxValue, hooks2: 0);
        Assert.Equal(GlideSteerRule.Default, neither.GlideSteer);
        Assert.Null(neither.GlideTurn);
        Assert.Same(neither, RulesCrafting.Supported(neither, uint.MaxValue, hooks2: 0));
        Assert.Same(on, RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2GlideTurn | RulesNative.Hook2GlideDive));

        // Without GlideSteer's hook, GlideSteer alone is denied; GlideTurn stays intact!
        var noSteer = RulesCrafting.Supported(on, 0, hooks2: RulesNative.Hook2GlideTurn | RulesNative.Hook2GlideDive);
        Assert.Null(noSteer.GlideSteer);
        Assert.Equal(on.GlideTurn, noSteer.GlideTurn);
        Assert.Equal(["glideSteerUnavailable"], noSteer.Denied);
        Assert.True(noSteer.Native.HasGlideTurn);
        Assert.True(noSteer.Native.HasGlideDive);

        // The game's own rate (1) needs no turn hook
        foreach (var nothing in new[] { Combine(Turn()), Combine(Turn(1)), Combine(Turn(back: 1)), Combine(Turn(1, 1)) })
            Assert.Same(nothing, RulesCrafting.Supported(nothing, uint.MaxValue, hooks2: 0));
    }

    [Fact]
    public void TheServersSwitchForSteeringLeavesGlideTurnAlone()
    {
        var e = Combine(RulesLimits.Default with { AllowGlideSteer = false },
            new PlayerRules { GlideSteer = new() }, Turn(2, 3, true));
        Assert.Null(e.GlideSteer);
        Assert.Contains("glideSteer", e.Denied);
        Assert.Equal((2d, 3d, true), (e.GlideTurn!.Factor!.Value, e.GlideTurn.FactorWhileBack!.Value, e.GlideTurn.DiveOnHeldForward));
        Assert.True(e.Native.HasGlideTurn);
        Assert.True(e.Native.HasGlideDive);
        Assert.Equal((2f, RulesNative.GlideTurnSet | RulesNative.GlideTurnBackSet | RulesNative.GlideDiveOnHeld, 3f),
            Values(RulesNative.Of(e.Native)));
    }

    [Fact]
    public void BothSidesGetTheSameNumbers()
    {
        var cases = new[]
        {
            Turn(2), Turn(back: 3), Turn(2, 3), Turn(dive: true), Turn(0.25, 2.5, true),
            Turn(0), Turn(back: 0), Turn(-1, -2, true), Turn(1, 1),
            new PlayerRules { GlideSteer = new() { PullUpFactor = 2 }, GlideTurn = new() { Factor = 2, FactorWhileBack = 3, DiveOnHeldForward = true } },
        };
        foreach (var rules in cases)
        {
            var server = Combine(rules).Native;
            var bytes = Body(server);
            for (var padding = 0; padding < 4; padding++)
            {
                var reader = new NetReader(bytes.Concat(new byte[padding]).ToArray());
                var client = RulesNet.PartOf(RulesNet.ReadRules(ref reader));
                Assert.Equal(Values(RulesNative.Of(server)), Values(RulesNative.Of(client)));
                Assert.Equal(server.HasGlideShape, client.HasGlideShape);
                Assert.False(client.HasUpdrafts);
                Assert.False(client.HasAirJumps);
            }
        }
    }

    [Fact]
    public void MessageZeroAppendsTurnBackLastAndAnOlderMessageHasNone()
    {
        var boost = new GlideBoostRule { MinSpeed = 8 };
        var shaped = Body(Combine(new PlayerRules { GlideBoost = boost, GlideSteer = new() }).Native);
        var plainTurn = Body(Combine(new PlayerRules { GlideBoost = boost, GlideTurn = new() { Factor = 2, DiveOnHeldForward = true } }).Native);
        var withBack = Body(Combine(new PlayerRules { GlideBoost = boost, GlideTurn = new() { Factor = 2, FactorWhileBack = 3, DiveOnHeldForward = true } }).Native);
        Assert.Equal(shaped.Length + 8, plainTurn.Length);
        Assert.Equal(plainTurn.Length + 4, withBack.Length);  // GlideTurnBack is appended last (4 bytes after GlideOptions)
        Assert.Equal(plainTurn[..^4], withBack[..^8]);  // everything before GlideOptions matches byte for byte
        // An older message ending before GlideTurn / GlideOptions has neither turn nor dive
        for (var padding = 0; padding < 4; padding++)
        {
            var old = new NetReader(shaped.Concat(new byte[padding]).ToArray());
            var part = RulesNet.PartOf(RulesNet.ReadRules(ref old));
            Assert.False(part.HasGlideTurn);
            Assert.False(part.HasGlideDive);
            Assert.Equal(8f, part.GlideMinSpeed);
        }
        // A message claiming GlideTurnBackSet in GlideOptions but ending before the 4-byte GlideTurnBack clears the back bit
        var truncated = withBack[..^4];
        for (var padding = 0; padding < 4; padding++)
        {
            var r = new NetReader(truncated.Concat(new byte[padding]).ToArray());
            var part = RulesNet.PartOf(RulesNet.ReadRules(ref r));
            Assert.True(part.HasGlideTurnFactor);
            Assert.False(part.HasGlideTurnBack);
            Assert.True(part.HasGlideDive);
            Assert.Equal((2f, RulesNative.GlideTurnSet | RulesNative.GlideDiveOnHeld, 0f), Values(RulesNative.Of(part)));
        }
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 4)]
    [InlineData(false, 4)]
    public void TurnMessageAcceptsOnlyTransportPadding(bool back, int badLength)
    {
        var part = Combine(Turn(2, back ? 3 : null, true)).Native;
        var body = Body(part);
        for (var padding = 0; padding <= 3; padding++)
        {
            var r = new NetReader([.. body, .. new byte[padding]]);
            Assert.Equal(part, RulesNet.PartOf(RulesNet.ReadRules(ref r)));
        }
        byte[] bad = badLength == 1 ? [1] : new byte[4];
        Assert.Throws<NetFormatException>(() =>
        {
            var r = new NetReader([.. body, .. bad]);
            RulesNet.ReadRules(ref r);
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ClientHookConfirmationAcceptsOnlyTransportPadding(int badLength)
    {
        var hooks = new RulesNet.ClientHooks(0, RulesNet.FeatureGlideTurn | RulesNet.FeatureGlideDive);
        var w = new NetWriter();
        RulesNet.WriteClientHooks(hooks, w);
        var body = w.ToArray();
        for (var padding = 0; padding <= 3; padding++)
        {
            var r = new NetReader([.. body, .. new byte[padding]]);
            Assert.Equal(hooks, RulesNet.ReadClientHooks(ref r));
        }
        byte[] bad = badLength == 1 ? [1] : new byte[4];
        Assert.Throws<NetFormatException>(() =>
        {
            var r = new NetReader([.. body, .. bad]);
            RulesNet.ReadClientHooks(ref r);
        });
    }

    [Fact]
    public void AMessageWithATurnThatIsNoNumberCarriesNone()
    {
        var m = RulesNet.MessageOf(Combine(Turn(2, 3, true)).Native) with { GlideTurn = float.NaN };
        var part = RulesNet.PartOf(m);
        Assert.False(part.HasGlideTurnFactor);
        Assert.True(part.HasGlideTurnBack);
        Assert.True(part.HasGlideDive);
        Assert.Equal((0f, RulesNative.GlideDiveOnHeld | RulesNative.GlideTurnBackSet, 3f), Values(RulesNative.Of(part)));

        var m2 = RulesNet.MessageOf(Combine(Turn(2, 3, true)).Native) with { GlideTurnBack = float.PositiveInfinity };
        var part2 = RulesNet.PartOf(m2);
        Assert.True(part2.HasGlideTurnFactor);
        Assert.False(part2.HasGlideTurnBack);
        Assert.Equal((2f, RulesNative.GlideDiveOnHeld | RulesNative.GlideTurnSet, 0f), Values(RulesNative.Of(part2)));
    }

    [Fact]
    public void AGameWithoutKilnOrWithoutAHookKeepsTheGamesWay()
    {
        var part = Combine(new PlayerRules { GlideSteer = new() { PullUpFactor = 2 } }, Turn(2, 3, true)).Native;
        var noTurn = part.WithoutGlideTurn;
        Assert.False(noTurn.HasGlideTurn);
        Assert.True(noTurn.HasGlideDive);
        Assert.NotEqual(0u, noTurn.Flags & RulesNative.GlideSteer);
        Assert.True(noTurn.HasGlidePullUp);
        var noDive = part.WithoutGlideDive;
        Assert.True(noDive.HasGlideTurnFactor);
        Assert.True(noDive.HasGlideTurnBack);
        Assert.False(noDive.HasGlideDive);
        // WithoutSteer strips steering and pull-up, but keeps GlideTurn (plain, back and dive)
        var noSteer = part.WithoutSteer;
        Assert.Equal(0u, noSteer.Flags & RulesNative.GlideSteer);
        Assert.False(noSteer.HasGlidePullUp);
        Assert.True(noSteer.HasGlideTurnFactor);
        Assert.True(noSteer.HasGlideTurnBack);
        Assert.True(noSteer.HasGlideDive);
        Assert.Equal((2f, RulesNative.GlideTurnSet | RulesNative.GlideTurnBackSet | RulesNative.GlideDiveOnHeld, 3f),
            Values(RulesNative.Of(noSteer)));
        foreach (var vanilla in new[] { part.WithoutGlide, part.WithoutPredicted })
        {
            Assert.False(vanilla.HasGlideTurn);
            Assert.False(vanilla.HasGlideDive);
            Assert.Equal((0f, 0u, 0f), Values(RulesNative.Of(vanilla)));
        }
    }

    [Fact]
    public void MessageTwoSaysWhichHooksTheGameHas()
    {
        Assert.Equal(RulesNet.FeatureGlideTurn, RulesNet.ClientFeatures(0, RulesNative.Hook2GlideTurn));
        Assert.Equal(RulesNet.FeatureGlideDive, RulesNet.ClientFeatures(0, RulesNative.Hook2GlideDive));
        var peer = Peer(963);
        try
        {
            Assert.False(RulesNet.GlideTurnReady(peer));
            Assert.False(RulesNet.GlideDiveReady(null));
            RulesNet.ClientHooksOf(peer, RulesNative.HookGlideSteer);  // a 33.x game: steering, neither of these
            Assert.False(RulesNet.GlideTurnReady(peer));
            Assert.False(RulesNet.GlideDiveReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureGlideTurn);  // turn works without HookGlideSteer
            Assert.True(RulesNet.GlideTurnReady(peer));
            Assert.False(RulesNet.GlideDiveReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureGlideDive);
            Assert.False(RulesNet.GlideTurnReady(peer));
            Assert.True(RulesNet.GlideDiveReady(peer));
            RulesNet.ClientHooksOf(peer, 0);  // it left
            Assert.False(RulesNet.GlideDiveReady(peer));
        }
        finally
        {
            RulesNet.ClientHooksOf(peer, 0);
        }
    }

    [Fact]
    public void ANativeOwnersValuesJoinTheManagedOnesWithoutGlideSteer()
    {
        var rules = Combine(Turn(0.5, 1.5));
        var ext = new RulesInternalNative.External
        {
            NativeExtraMask = RulesInternalNative.ExtGlideTurn,
            Values = new RulesNative.Player
            {
                Size = 140, GlideTurn = 3f, GlideTurnBack = 4f,
                GlideOptions = RulesNative.GlideDiveOnHeld | RulesNative.GlideTurnSet | RulesNative.GlideTurnBackSet,
            },
        };
        var overlay = typeof(RulesRuntime).GetMethod("OverlayExternal", BindingFlags.NonPublic | BindingFlags.Static)!;
        var joined = (EffectiveRules)overlay.Invoke(null, [rules, new List<(RuleSet?, PlayerRules)>(), ext])!;
        Assert.Null(joined.GlideSteer);
        Assert.Equal((3d, 4d, true), (joined.GlideTurn!.Factor!.Value, joined.GlideTurn.FactorWhileBack!.Value, joined.GlideTurn.DiveOnHeldForward));
        // Native-only GlideTurn with no managed GlideTurn and no GlideSteer
        var nativeOnly = (EffectiveRules)overlay.Invoke(null, [Combine(), new List<(RuleSet?, PlayerRules)>(), ext])!;
        Assert.Null(nativeOnly.GlideSteer);
        Assert.Equal((3d, 4d, true), (nativeOnly.GlideTurn!.Factor!.Value, nativeOnly.GlideTurn.FactorWhileBack!.Value, nativeOnly.GlideTurn.DiveOnHeldForward));
        // An owner with no ExtGlideTurn leaves managed values alone
        var steerOnly = new RulesInternalNative.External { PresentFlags = RulesNative.GlideSteer, FlagValues = RulesNative.GlideSteer, Values = new RulesNative.Player { Size = 140 } };
        joined = (EffectiveRules)overlay.Invoke(null, [rules, new List<(RuleSet?, PlayerRules)>(), steerOnly])!;
        Assert.Equal((0.5, 1.5, false), (joined.GlideTurn!.Factor!.Value, joined.GlideTurn.FactorWhileBack!.Value, joined.GlideTurn.DiveOnHeldForward));
        // A set 1 is a value: it beats a native mod's 0.5, and the player's game is told, or it would turn at 0.5 there
        ext.Values = new RulesNative.Player { Size = 140, GlideTurn = 0.5f, GlideTurnBack = 0.5f, GlideOptions = RulesNative.GlideTurnSet | RulesNative.GlideTurnBackSet };
        joined = (EffectiveRules)overlay.Invoke(null, [Combine(Turn(1, 1)), new List<(RuleSet?, PlayerRules)>(), ext])!;
        Assert.Equal((1d, 1d), (joined.GlideTurn!.Factor!.Value, joined.GlideTurn.FactorWhileBack!.Value));
        Assert.Equal((1f, 1f), (RulesNative.Of(Combine(Turn(1, 1)).Native).GlideTurn, RulesNative.Of(Combine(Turn(1, 1)).Native).GlideTurnBack));
        // A native mod's 0 is one too, beside an empty managed set
        ext.Values = new RulesNative.Player { Size = 140, GlideOptions = RulesNative.GlideTurnSet | RulesNative.GlideTurnBackSet };
        joined = (EffectiveRules)overlay.Invoke(null, [Combine(), new List<(RuleSet?, PlayerRules)>(), ext])!;
        Assert.Equal((0d, 0d), (joined.GlideTurn!.Factor!.Value, joined.GlideTurn.FactorWhileBack!.Value));
    }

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
