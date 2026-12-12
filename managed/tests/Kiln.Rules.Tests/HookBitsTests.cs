// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Kiln.Rules.Tests;

// KilnRulesStatus.hooks (0.2.0-dev.32.17): every hook bit is one bit of its own, in kiln_rules.h and in RulesNative.
// Two lanes can pick the same "next free" bit (tp-183's LANDING and Shaper's TOOL_RADIUS both took 0x4000000), and
// RulesNet.PredictedHooks sends these bits from a game to the server, so a shared bit would read as the wrong hook.
public sealed partial class HookBitsTests
{
    [GeneratedRegex(@"\bKILN_RULES_HOOK_([A-Z0-9_]+)\s*=\s*(0x[0-9a-fA-F]+)u")]
    private static partial Regex HookLine();

    private static string Root([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    // The KILN_RULES_HOOK_* enum of kiln_rules.h, by name without the prefix
    private static Dictionary<string, uint> NativeHooks()
    {
        var text = File.ReadAllText(Path.Combine(Root(), "native", "core", "abi", "services", "kiln_rules.h"));
        var start = text.IndexOf("KilnRulesStatus.hooks bits", StringComparison.Ordinal);
        Assert.True(start >= 0, "kiln_rules.h still introduces the hook enum with \"KilnRulesStatus.hooks bits\"");
        var end = text.IndexOf("};", start, StringComparison.Ordinal);
        return HookLine().Matches(text[start..end])
            .ToDictionary(m => m.Groups[1].Value, m => Convert.ToUInt32(m.Groups[2].Value, 16), StringComparer.Ordinal);
    }

    // RulesNative's public const uint Hook* fields
    private static Dictionary<string, uint> ManagedHooks() =>
        typeof(RulesNative).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(uint) && f.Name.StartsWith("Hook", StringComparison.Ordinal))
            .ToDictionary(f => f.Name, f => (uint)f.GetRawConstantValue()!, StringComparer.Ordinal);

    private static void OneDistinctBitEach(Dictionary<string, uint> hooks)
    {
        Assert.All(hooks, h => Assert.True(BitOperations.IsPow2(h.Value), $"{h.Key} = 0x{h.Value:x} is one bit"));
        var shared = hooks.GroupBy(h => h.Value).Where(g => g.Count() > 1)
            .Select(g => $"0x{g.Key:x}: {string.Join(", ", g.Select(h => h.Key))}").ToList();
        Assert.Empty(shared);
    }

    [Fact]
    public void EveryNativeHookBitIsOneBitOfItsOwn()
    {
        var hooks = NativeHooks();
        Assert.True(hooks.Count >= 29, $"the hook enum parsed ({hooks.Count} entries)");
        OneDistinctBitEach(hooks);
        Assert.Equal(0x10000000u, hooks["LANDING"]);
        Assert.Equal((0x4000000u, 0x8000000u), (hooks["TOOL_RADIUS"], hooks["MINE_ANY"]));
    }

    [Fact]
    public void EveryManagedHookBitIsOneBitOfItsOwnAndMatchesKilnRulesH()
    {
        var managed = ManagedHooks();
        OneDistinctBitEach(managed);
        // HookNoClip is KILN_RULES_HOOK_NOCLIP, HookCraftUi is KILN_RULES_HOOK_CRAFT_UI: compare without case or '_'
        static string Key(string name) => name.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
        var native = NativeHooks().ToDictionary(h => Key(h.Key), h => h.Value, StringComparer.Ordinal);
        Assert.All(managed, h =>
        {
            Assert.True(native.TryGetValue(Key(h.Key["Hook".Length..]), out var bit), $"{h.Key} is in kiln_rules.h");
            Assert.Equal(bit, h.Value);
        });
        Assert.Equal(0x10000000u, RulesNative.HookLanding);
    }

    [Fact]
    public void ThePredictedHooksAreDistinctKnownBits()
    {
        var managed = ManagedHooks();
        uint known = 0;
        foreach (var bit in managed.Values) known |= bit;
        Assert.Equal(0u, RulesNet.PredictedHooks & ~known);
        Assert.Equal(6, BitOperations.PopCount(RulesNet.PredictedHooks));  // steer, no-clip, fall speed, landing, flight key, Levitate
        Assert.Equal(RulesNative.HookGlideSteer | RulesNative.HookNoClip | RulesNative.HookFallSpeed | RulesNative.HookLanding |
                     RulesNative.HookFlightKey | RulesNative.HookFlightPose,
            RulesNet.PredictedHooks);
    }
}
