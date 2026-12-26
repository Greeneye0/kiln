// SPDX-License-Identifier: MIT
extern alias rulesapi;
using System.Runtime.InteropServices;
using Xunit;
using RulesApi = rulesapi::Kiln.Rules;

namespace Kiln.Rules.Tests;

// Tool tuning (0.2.0-dev.32.16): PlayerRules.DigRadius, RakeRadius, OvergrowthRadius, DecayRadius and MineAnyMaterial.
// How they combine, their checks, the server's limits, the native part and its ABI, what a build without the hooks
// denies, the wire (none of them is predicted), the registry fields and JSON.
public sealed class ToolTuningTests
{
    private static readonly EntityId P = new(5);

    private static EffectiveRules Combine(params PlayerRules[] sets) => Combine(RulesLimits.Default, sets);

    private static EffectiveRules Combine(RulesLimits limits, params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), limits);

    [Fact]
    public void RadiiMultiplyAndAreHeldToTheirRange()
    {
        var none = Combine();
        Assert.Equal((1.0, 1.0, 1.0, 1.0), (none.DigRadius, none.RakeRadius, none.OvergrowthRadius, none.DecayRadius));
        Assert.False(none.MineAnyMaterial);
        Assert.True(none.IsDefault);
        Assert.Equal(3, Combine(new PlayerRules { DigRadius = 1.5 }, new PlayerRules { DigRadius = 2 }).DigRadius);
        Assert.Equal(PlayerRules.ToolRadiusLimit, Combine(new PlayerRules { RakeRadius = 3 }, new PlayerRules { RakeRadius = 3 }).RakeRadius);
        Assert.Equal(PlayerRules.ToolRadiusMinimum,
            Combine(new PlayerRules { OvergrowthRadius = 0.5 }, new PlayerRules { OvergrowthRadius = 0.25 }).OvergrowthRadius);
        // not a factor (0, negative, not finite): no say
        Assert.Equal(1, Combine(new PlayerRules { DecayRadius = 0 }).DecayRadius);
        Assert.Equal(1, Combine(new PlayerRules { DecayRadius = -2 }).DecayRadius);
        Assert.Equal(2, Combine(new PlayerRules { DecayRadius = double.NaN }, new PlayerRules { DecayRadius = 2 }).DecayRadius);
        Assert.Equal(PlayerRules.ToolRadiusLimit, Combine(new PlayerRules { DigRadius = double.PositiveInfinity }).DigRadius);
        // each kind is its own
        var each = Combine(new PlayerRules { DigRadius = 2, RakeRadius = 3, OvergrowthRadius = 4, DecayRadius = 0.5 });
        Assert.Equal((2.0, 3.0, 4.0, 0.5), (each.DigRadius, each.RakeRadius, each.OvergrowthRadius, each.DecayRadius));
        Assert.False(each.IsDefault);
    }

    [Fact]
    public void MineAnyMaterialIsASwitch()
    {
        Assert.True(Combine(new PlayerRules { MineAnyMaterial = true }).MineAnyMaterial);
        Assert.False(Combine(new PlayerRules { MineAnyMaterial = true }, new PlayerRules { MineAnyMaterial = false }).MineAnyMaterial);
        Assert.False(Combine(new PlayerRules { MineAnyMaterial = true }).IsDefault);
        Assert.True(Combine(new PlayerRules { MineAnyMaterial = false, DigRadius = 1 }).IsDefault);
    }

    [Fact]
    public void TheServersLimitsHoldThem()
    {
        var limits = RulesLimits.Default with { MaxToolRadius = 2, AllowMineAnyMaterial = false };
        var held = Combine(limits, new PlayerRules { DigRadius = 4, RakeRadius = 3, OvergrowthRadius = 0.5, DecayRadius = 2, MineAnyMaterial = true });
        Assert.Equal((2.0, 2.0, 0.5, 2.0), (held.DigRadius, held.RakeRadius, held.OvergrowthRadius, held.DecayRadius));
        Assert.False(held.MineAnyMaterial);
        Assert.Contains("mineAnyMaterial", held.Denied);
        Assert.Contains("toolRadius", held.Denied);
        // a limit under 1 holds the larger factors at 1; one above the range holds them at the range's top
        var small = Combine(RulesLimits.Default with { MaxToolRadius = 0.1 }, new PlayerRules { DigRadius = 3, DecayRadius = 0.5 });
        Assert.Equal((1.0, 0.5), (small.DigRadius, small.DecayRadius));
        Assert.Equal(PlayerRules.ToolRadiusLimit,
            Combine(RulesLimits.Default with { MaxToolRadius = 100 }, new PlayerRules { DigRadius = 4 }).DigRadius);
        Assert.Equal(PlayerRules.ToolRadiusLimit, new RulesPolicy().MaxToolRadius);
        Assert.True(new RulesPolicy().AllowMineAnyMaterial);
        var policy = new RulesPolicy { MaxToolRadius = 1.5, AllowMineAnyMaterial = false }.Limits;
        Assert.Equal((1.5, false), (policy.MaxToolRadius, policy.AllowMineAnyMaterial));
        Assert.Empty(Combine(new PlayerRules { DigRadius = 4, MineAnyMaterial = true }).Denied);
    }

    [Fact]
    public void ProblemsNameTheRadii()
    {
        Assert.Empty(new PlayerRules { DigRadius = 0.25, RakeRadius = 4, OvergrowthRadius = 1, DecayRadius = 2.5, MineAnyMaterial = true }.Problems());
        foreach (var (rules, name) in new[]
                 {
                     (new PlayerRules { DigRadius = 5 }, "digRadius:"), (new PlayerRules { RakeRadius = 0.1 }, "rakeRadius:"),
                     (new PlayerRules { OvergrowthRadius = 0 }, "overgrowthRadius:"), (new PlayerRules { DecayRadius = double.NaN }, "decayRadius:"),
                     (new PlayerRules { DigRadius = -1 }, "digRadius:"),
                 })
            Assert.Contains(rules.Problems(), p => p.StartsWith(name));
    }

    [Fact]
    public void JsonWithAndTextCarryThem()
    {
        var rules = PlayerRules.FromJson("""{"digRadius":2,"rakeRadius":3,"overgrowthRadius":1.5,"decayRadius":4,"mineAnyMaterial":true}""");
        Assert.Equal((2.0, 3.0, 1.5, 4.0, true), (rules.DigRadius, rules.RakeRadius, rules.OvergrowthRadius, rules.DecayRadius, rules.MineAnyMaterial));
        Assert.Equal(rules, PlayerRules.FromJson(rules.ToJson()));
        var merged = new PlayerRules { DigRadius = 2, MineAnyMaterial = true }.With(new PlayerRules { RakeRadius = 3, MineAnyMaterial = false });
        Assert.Equal((2.0, 3.0, false), (merged.DigRadius, merged.RakeRadius, merged.MineAnyMaterial));
        var text = Combine(rules).ToString();
        Assert.Contains("dig radius x2", text);
        Assert.Contains("rake radius x3", text);
        Assert.Contains("overgrowth radius x1.5", text);
        Assert.Contains("decay radius x4", text);
        Assert.Contains("mine any material", text);
    }

    [Fact]
    public void TheNativePartAppendsTheRadiiAndTheFlag()
    {
        Assert.Equal(140, Marshal.SizeOf<RulesNative.Player>());  // 0.2.0-dev.33.23 appended the flight's vertical speeds, 1.0 the air jumps, updrafts and glide turn back
        Assert.Equal(76, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.DigRadius)));
        Assert.Equal(88, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.DecayRadius)));
        Assert.Equal(288, Marshal.SizeOf<RulesNative.Status>());
        Assert.Equal(256, (int)Marshal.OffsetOf<RulesNative.Status>(nameof(RulesNative.Status.ToolsScaled)));
        Assert.Equal(272, (int)Marshal.OffsetOf<RulesNative.Status>(nameof(RulesNative.Status.MineAny)));
        Assert.Equal(0x400000u, RulesNative.MineAny);
        Assert.Equal((0x4000000u, 0x8000000u), (RulesNative.HookToolRadius, RulesNative.HookMineAny));
        var part = Combine(new PlayerRules { DigRadius = 2, RakeRadius = 3, OvergrowthRadius = 0.5, DecayRadius = 4, MineAnyMaterial = true }).Native;
        Assert.Equal(RulesNative.MineAny, part.Flags);
        Assert.Equal((2f, 3f, 0.5f, 4f), (part.DigRadius, part.RakeRadius, part.OvergrowthRadius, part.DecayRadius));
        var n = RulesNative.Of(part);
        Assert.Equal((140u, 2f, 3f, 0.5f, 4f), (n.Size, n.DigRadius, n.RakeRadius, n.OvergrowthRadius, n.DecayRadius));
        var d = RulesNative.Of(RulesNativePart.Default);  // the default struct keeps the game's radii
        Assert.Equal((1f, 1f, 1f, 1f), (d.DigRadius, d.RakeRadius, d.OvergrowthRadius, d.DecayRadius));
        Assert.Contains("dig radius x2", part.ToString());
    }

    [Fact]
    public void NoneOfThemIsPredictedOrSent()
    {
        var part = Combine(new PlayerRules { DigRadius = 2, DecayRadius = 3, MineAnyMaterial = true }).Native;
        Assert.False(part.HasPredicted);
        Assert.Equal(part, part.WithoutPredicted);
        // the wire carries what a player's game predicts; the radii stay on the server (the flag passes as flags do)
        var w = new NetWriter();
        RulesNet.WriteRules(RulesNet.MessageOf(part), w);
        var body = w.ToArray();
        Assert.Equal(72, body.Length);
        var r = new NetReader(body);
        var got = RulesNet.PartOf(RulesNet.ReadRules(ref r));
        Assert.Equal((1f, 1f), (got.DigRadius, got.DecayRadius));
        Assert.Equal(RulesNative.MineAny, got.Flags);
    }

    [Fact]
    public void ABuildWithoutTheHooksDeniesThemWithAReason()
    {
        var rules = Combine(new PlayerRules { DigRadius = 2, OvergrowthRadius = 3, MineAnyMaterial = true });
        var none = RulesCrafting.Supported(rules, 0);
        Assert.Equal((1.0, 1.0, false), (none.DigRadius, none.OvergrowthRadius, none.MineAnyMaterial));
        Assert.Contains("toolRadiusUnavailable", none.Denied);
        Assert.Contains("mineAnyMaterialUnavailable", none.Denied);
        var radius = RulesCrafting.Supported(rules, RulesNative.HookToolRadius);
        Assert.Equal((2.0, 3.0, false), (radius.DigRadius, radius.OvergrowthRadius, radius.MineAnyMaterial));
        Assert.Equal(["mineAnyMaterialUnavailable"], radius.Denied);
        Assert.Same(rules, RulesCrafting.Supported(rules, RulesNative.HookToolRadius | RulesNative.HookMineAny));
        var game = Combine(new PlayerRules { DigRadius = 1 });
        Assert.Same(game, RulesCrafting.Supported(game, 0));  // nothing asked: nothing denied
    }

    [Fact]
    public void TheCapabilitiesAreKilnRulesFeatures()
    {
        Assert.Equal("rules.tool_radius", RulesApi.ToolRadiusCapability);
        Assert.Equal("rules.mine_any", RulesApi.MineAnyMaterialCapability);
        Assert.Contains(RulesApi.ToolRadiusCapability, RulesCaps.Features);
        Assert.Contains(RulesApi.MineAnyMaterialCapability, RulesCaps.Features);
        // the hooks' bits lower the rows when the hook did not go in
        Assert.Equal([RulesApi.ToolRadiusCapability, RulesApi.MineAnyMaterialCapability], RulesCaps.ToolTuningOff(0));
        Assert.Equal([RulesApi.MineAnyMaterialCapability], RulesCaps.ToolTuningOff(RulesNative.HookToolRadius));
        Assert.Empty(RulesCaps.ToolTuningOff(RulesNative.HookToolRadius | RulesNative.HookMineAny));
    }

    [Fact]
    public void TheRegistryEditsThem()
    {
        foreach (var f in new[] { "digRadius", "rakeRadius", "overgrowthRadius", "decayRadius", "mineAnyMaterial" })
            Assert.Contains(f, PlayerRulesRegistry.Fields);
    }
}
