// SPDX-License-Identifier: MIT
// Kiln 1.0 late calls (lane R3a, ModValues): a call from code of a mod that already unloaded (its thread, a timer, an
// await that resumed after the unload) describes, defines, reads and changes nothing, hooks nothing on the gone instance,
// and is refused with DefinitionRetired. Before 1.0 the dead instance on the tick thread was hooked again (an unload
// handler on a mod that never unloads again, holding it) and defined, read and changed values as its id, which its next
// load owns; the other shapes threw "must be called from a mod's code".
using System.Reflection;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace ModValuesTests;

[Collection("ModValuesService")]
public sealed class ModValuesLateCallTests
{
    private static int Hooked() =>
        ((HashSet<ModContext>)typeof(ModValuesService).GetField("Hooked", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Count;

    [Fact]
    public void A_late_call_of_an_unloaded_mod_defines_reads_and_changes_no_value_and_is_refused_as_retired()
    {
        using var kiln = new KilnHarness();
        var handle = kiln.Load<FishTestMod>(new ModManifest("late-values"));
        kiln.Step(2);
        var a = HarnessModValues.Character(1);
        var mv = kiln.ModValues;
        Assert.True(kiln.As(handle, () => ModValues.Define("coins", new ModValueOptions(ModValueKind.Currency, "Coins", Initial: 5))).Ok);
        mv.Join(a);
        Assert.True(kiln.As(handle, () => ModValues.Add(a, ModValues.Key("coins"), 10)).Ok);
        var dead = kiln.As(handle, () => ModContext.CurrentMod)!;
        kiln.Unload(handle, checkCollected: false);
        var coins = ModValues.Key("late-values:coins");
        var gems = ModValues.Key("late-values:gems");

        string State() =>
            $"hooked {Hooked()} | coins {ModValuesService.Registry.Active(coins) is not null}/{ModValuesService.Registry.Described(coins) is not null}" +
            $" | gems {ModValuesService.Registry.Active(gems) is not null}/{ModValuesService.Registry.Described(gems) is not null} | {mv.Record(a, "late-values")}";

        var reasons = new List<string?>();
        kiln.Run(() => LateCalls.LateCall(dead, () =>
        {
            var options = new ModValueOptions(ModValueKind.Counter, "Gems");
            reasons.Add(ModValues.Describe("gems", options) is { Ok: false, Key: null } d ? d.Reason : "described");
            reasons.Add(ModValues.Define("gems", options) is { Ok: false, Key: null } f ? f.Reason : "defined");
            reasons.Add(ModValues.Define("coins", new ModValueOptions(ModValueKind.Currency, "Coins", Initial: 5)) is { Ok: false } c ? c.Reason : "defined");
            reasons.Add(ModValues.Read(a, coins) is { Ok: false, Value: null } r ? r.Reason : "read");
            reasons.Add(ModValues.Add(a, coins, 1) is { Ok: false, Before: null, After: null } x ? x.Reason : "added");
            reasons.Add(ModValues.Spend(a, coins, 1) is { Ok: false } s ? s.Reason : "spent");
            reasons.Add(ModValues.Set(a, coins, 99) is { Ok: false } t ? t.Reason : "set");
            reasons.Add(ModValues.Reset(a, coins) is { Ok: false } u ? u.Reason : "reset");
        }, State));
        Assert.Equal(3 * 8, reasons.Count);
        Assert.All(reasons, r => Assert.Equal(ModValueReasons.DefinitionRetired, r));
        Assert.Contains("15", mv.Record(a, "late-values"));  // what the next load reads: the value the live mod left
    }

    [Fact]
    public void A_late_Key_names_only_the_gone_mods_value_and_hooks_nothing()
    {
        using var kiln = new KilnHarness();
        var handle = kiln.Load<FishTestMod>(new ModManifest("late-keys"));
        kiln.Step(2);
        Assert.Equal("late-keys:coins", kiln.As(handle, () => ModValues.Key("coins")).ToString());
        var dead = kiln.As(handle, () => ModContext.CurrentMod)!;
        kiln.Unload(handle, checkCollected: false);
        var keys = new List<string>();
        // no mod on the thread (its timer or await): the documented "outside a mod's code" throw is kept (decision 1.0)
        kiln.Run(() => LateCalls.LateCall(dead, () => keys.Add(ModValues.Key("coins").ToString()), Hooked,
            refused: e => e is InvalidOperationException && e.Message.Contains("must be called from a mod's code", StringComparison.Ordinal)));
        Assert.Equal(["late-keys:coins", "late-keys:coins"], keys);
    }
}
