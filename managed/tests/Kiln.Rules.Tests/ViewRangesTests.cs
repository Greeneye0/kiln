// SPDX-License-Identifier: MIT
extern alias rulesapi;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using RulesApi = rulesapi::Kiln.Rules;
using Xunit;

namespace Kiln.Rules.Tests;

public class ViewRangesTests
{
    private static readonly EntityId P = new(3);
    private static EffectiveRules Combine(params PlayerRules[] rules) =>
        RulesMath.Combine(P, rules.Select(r => ((RuleSet?)null, r)).ToArray(), RulesLimits.Default);

    [Fact]
    public void PlayerViewDistancesRoundTripAsJson()
    {
        const string json = """{"playerCompassDistance":450,"playerNameplateDistance":125,"playerNearDistance":80}""";
        var rules = PlayerRules.FromJson(json);
        Assert.Equal((450f, 125f, 80f), (rules.PlayerCompassDistance, rules.PlayerNameplateDistance, rules.PlayerNearDistance));
        Assert.Equal(rules, PlayerRules.FromJson(rules.ToJson()));
        Assert.Contains("\"playerCompassDistance\": 450", rules.ToJson());
        Assert.Contains("\"playerNameplateDistance\": 125", rules.ToJson());
        Assert.Contains("\"playerNearDistance\": 80", rules.ToJson());
        Assert.DoesNotContain("playerCompassDistance", new PlayerRules().ToJson());
        Assert.Equal(rules, new PlayerRules().With(rules));
        Assert.Equal(rules, rules.With(new PlayerRules()));
    }

    [Fact]
    public void UnsetKeepsVanillaAndProjectsZeroOnlyAtTheNativeBoundary()
    {
        var e = Combine();
        Assert.Null(e.PlayerCompassDistance);
        Assert.Null(e.PlayerNameplateDistance);
        Assert.Null(e.PlayerNearDistance);
        Assert.True(e.IsDefault);
        Assert.Equal(RulesNativePart.Default, e.Native);
        var native = RulesNative.Of(e.Native);
        Assert.Equal((0f, 0f, 0f), (native.PlayerCompassDistance, native.PlayerNameplateDistance, native.PlayerNearDistance));
    }

    [Theory]
    [InlineData(0.25f)]
    [InlineData(25f)]
    [InlineData(1000f)]
    [InlineData(100000f)]
    public void DistancesCanIncreaseOrDecreaseIndependently(float value)
    {
        var builders = new Func<PlayerRules, float?, PlayerRules>[]
        {
            (r, v) => r.WithPlayerCompassDistance(v), (r, v) => r.WithPlayerNameplateDistance(v), (r, v) => r.WithPlayerNearDistance(v),
        };
        for (var i = 0; i < builders.Length; ++i)
        {
            var rules = builders[i](new PlayerRules(), value);
            var e = Combine(rules);
            Assert.Equal(new float?[] { i == 0 ? value : null, i == 1 ? value : null, i == 2 ? value : null },
                new[] { e.PlayerCompassDistance, e.PlayerNameplateDistance, e.PlayerNearDistance });
            Assert.False(e.IsDefault);
            Assert.False(e.Native.IsDefault);
            Assert.Equal(RulesNativePart.Default, Combine(builders[i](rules, null)).Native);
            Assert.Equal(e, Combine(PlayerRules.FromJson(rules.ToJson())));
        }
    }

    [Fact]
    public void SmallestExplicitDistanceWinsWithoutStartingAtVanillaOrClampingToOne()
    {
        var a = new PlayerRules { PlayerCompassDistance = 700, PlayerNameplateDistance = 150 };
        var b = new PlayerRules { PlayerCompassDistance = 500, PlayerNearDistance = 100 };
        var e = Combine(new PlayerRules(), a, b);
        Assert.Equal((500f, 150f, 100f), (e.PlayerCompassDistance, e.PlayerNameplateDistance, e.PlayerNearDistance));
        Assert.Equal(e, Combine(b, a, new PlayerRules()));
        Assert.Equal(20f, Combine(a, new PlayerRules { PlayerCompassDistance = 20 }).PlayerCompassDistance);
        Assert.Equal(700f, a.With(new PlayerRules { PlayerNameplateDistance = 40 }).PlayerCompassDistance);
        Assert.Equal(40f, a.With(new PlayerRules { PlayerNameplateDistance = 40 }).PlayerNameplateDistance);
    }

    [Fact]
    public void ScopesResolveTheViewingPlayersOwnDistances()
    {
        var position = new WorldPosition(100, 20, 100);
        RuleSet[] sets =
        [
            new(RuleScope.Everyone, new() { PlayerCompassDistance = 600 }, "a", null, null),
            new(RuleScope.ForPlayer(P), new() { PlayerNameplateDistance = 120 }, "b", null, null),
            new(RuleScope.Sphere(position, 10).Only(P), new() { PlayerCompassDistance = 300, PlayerNearDistance = 80 }, "c", null, null),
        ];
        EffectiveRules For(EntityId viewer) => RulesMath.Combine(viewer,
            sets.Where(s => s.Scope.Covers(viewer, position)).Select(s => ((RuleSet?)s, s.Rules)).ToArray(), RulesLimits.Default);
        var local = For(P);
        var other = For(new EntityId(4));
        Assert.Equal((300f, 120f, 80f), (local.PlayerCompassDistance, local.PlayerNameplateDistance, local.PlayerNearDistance));
        Assert.Equal(600f, other.PlayerCompassDistance);
        Assert.Null(other.PlayerNameplateDistance);
        Assert.Null(other.PlayerNearDistance);
        Assert.Equal(local.Native, RulesNet.PartOf(RulesNet.MessageOf(local.Native)));
        Assert.Equal(other.Native, RulesNet.PartOf(RulesNet.MessageOf(other.Native)));
        Assert.NotEqual(local.Native, other.Native);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(100001f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void InvalidDistancesAreRefusedByPropertiesBuildersAndJson(float value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlayerRules { PlayerCompassDistance = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlayerRules { PlayerNameplateDistance = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlayerRules { PlayerNearDistance = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlayerRules().WithPlayerCompassDistance(value));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlayerRules().WithPlayerNameplateDistance(value));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlayerRules().WithPlayerNearDistance(value));
        foreach (var name in new[] { "playerCompassDistance", "playerNameplateDistance", "playerNearDistance" })
        {
            var number = float.IsFinite(value) ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : JsonSerializer.Serialize(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Contains(name, Assert.Throws<JsonException>(() => PlayerRules.FromJson("{\"" + name + "\":" + number + "}")).Message);
        }
    }

    [Fact]
    public void NativeProjectionMatchesTheAppendedAbiAndOtherRulesStayUnchanged()
    {
        var e = Combine(new PlayerRules { PlayerCompassDistance = 500, PlayerNameplateDistance = 120, PlayerNearDistance = 80 });
        var n = RulesNative.Of(e.Native);
        Assert.Equal(140, Marshal.SizeOf<RulesNative.Player>());
        Assert.Equal(140u, n.Size);  // 0.2.0-dev.32.16 appended the tool radii, 0.2.0-dev.33.23 the flight's vertical speeds, 1.0 the jumps in the air, updrafts and glide turn back
        Assert.Equal(56, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.PlayerCompassDistance)));
        Assert.Equal(60, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.PlayerNameplateDistance)));
        Assert.Equal(64, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.PlayerNearDistance)));
        Assert.Equal((500f, 120f, 80f), (n.PlayerCompassDistance, n.PlayerNameplateDistance, n.PlayerNearDistance));
        Assert.Equal(0u, n.Flags);
        Assert.Equal((1f, 1f, 1f), (n.BuildCost, n.BuildRefund, n.DigDamage));
        Assert.Contains("compass 500 m", e.ToString());
        Assert.Contains("nameplate 120 m", e.ToString());
        Assert.Contains("near 80 m", e.ToString());
        Assert.Null(PlayerRules.Creative.PlayerCompassDistance);
        Assert.Null(PlayerRules.Creative.PlayerNameplateDistance);
        Assert.Null(PlayerRules.Creative.PlayerNearDistance);
    }
}

public sealed unsafe class ViewRangesCapabilityTests
{
    private static uint _hooks;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(RulesNative.Status* s) { s->Hooks = _hooks; return 0; }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(0x40000u, true)]
    [InlineData(0x80000u, true)]
    [InlineData(0x100000u, false)]
    [InlineData(0x200000u, false)]
    [InlineData(0x3c0000u, true)]
    public void CapabilityUsesCompassOrNameplateAndStatusNamesEveryHook(uint hooks, bool available)
    {
        Assert.Equal(available, RulesCaps.ViewRangesAvailable(hooks));
        var field = typeof(RulesNative).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        var table = (RulesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(RulesNative.Table));
        table->GetStatus = &Status;
        field.SetValue(null, Pointer.Box(table, field.FieldType));
        _hooks = hooks;
        try
        {
            var detail = RulesApi.Status()!.Detail;
            foreach (var (name, bit) in new[] { ("compass", 0x40000u), ("nameplate", 0x80000u), ("near primary", 0x100000u), ("near additional", 0x200000u) })
                Assert.Contains(name + ((hooks & bit) != 0 ? " on" : " OFF"), detail);
        }
        finally { field.SetValue(null, previous); NativeMemory.Free(table); }
    }

    // A dedicated server has none of the display hooks (view_ranges.cpp installs nothing there): the row is wrong-side,
    // not symbol-missing, whatever the hook bits say (0.2.0-dev.32.18; a lab on server 27094742 showed SymbolMissing).
    [Theory]
    [InlineData(0u, true, true, CapabilityState.Unavailable, CapabilityReason.WrongSide)]
    [InlineData(0u, false, true, CapabilityState.Unavailable, CapabilityReason.WrongSide)]
    [InlineData(0x3c0000u, true, true, CapabilityState.Unavailable, CapabilityReason.WrongSide)]
    [InlineData(0u, true, false, CapabilityState.Unavailable, CapabilityReason.SymbolMissing)]
    [InlineData(0x100000u, true, false, CapabilityState.Unavailable, CapabilityReason.SymbolMissing)]
    [InlineData(0u, false, false, CapabilityState.Unavailable, CapabilityReason.ServiceOlder)]
    [InlineData(0x40000u, true, false, CapabilityState.Available, CapabilityReason.None)]
    [InlineData(0x80000u, true, false, CapabilityState.Available, CapabilityReason.None)]
    public void RowIsWrongSideOnADedicatedServer(uint hooks, bool table, bool server, CapabilityState state, CapabilityReason reason)
    {
        var (s, r, detail) = RulesCaps.ViewRangesRow(hooks, table, server);
        Assert.Equal((state, reason), (s, r));
        if (server) Assert.Contains("dedicated server", detail);
        else Assert.Equal(RulesCaps.ViewRangesDetail(hooks), detail);
    }
}
