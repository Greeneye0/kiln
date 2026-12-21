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
        // the retired instance on a worker (Kiln running its code as it unloads, off the tick) gets Define's and the changes'
        // 0.2.0-dev.33.23 tick-thread throw (R6, rule (b)); Describe, Read and Key stay late calls (review 3)
        void Answer(Func<string?> call)
        {
            try { reasons.Add(call()); }
            catch (InvalidOperationException e) when (e.Message.Contains("must be called on the tick thread", StringComparison.Ordinal)) { reasons.Add("tick"); }
        }
        kiln.Run(() => LateCalls.LateCall(dead, () =>
        {
            var options = new ModValueOptions(ModValueKind.Counter, "Gems");
            Answer(() => ModValues.Describe("gems", options) is { Ok: false, Key: null } d ? d.Reason : "described");
            Answer(() => ModValues.Define("gems", options) is { Ok: false, Key: null } f ? f.Reason : "defined");
            Answer(() => ModValues.Define("coins", new ModValueOptions(ModValueKind.Currency, "Coins", Initial: 5)) is { Ok: false } c ? c.Reason : "defined");
            Answer(() => ModValues.Read(a, coins) is { Ok: false, Value: null } r ? r.Reason : "read");
            Answer(() => ModValues.Add(a, coins, 1) is { Ok: false, Before: null, After: null } x ? x.Reason : "added");
            Answer(() => ModValues.Spend(a, coins, 1) is { Ok: false } s ? s.Reason : "spent");
            Answer(() => ModValues.Set(a, coins, 99) is { Ok: false } t ? t.Reason : "set");
            Answer(() => ModValues.Reset(a, coins) is { Ok: false } u ? u.Reason : "reset");
        }, State));
        Assert.Equal(3 * 8, reasons.Count);
        var retired = ModValueReasons.DefinitionRetired;
        Assert.Equal([
            retired, retired, retired, retired, retired, retired, retired, retired,  // on the tick
            retired, "tick", "tick", retired, "tick", "tick", "tick", "tick",        // on a worker
            retired, retired, retired, retired, retired, retired, retired, retired,  // no mod on the thread
        ], reasons);
        Assert.Contains("15", mv.Record(a, "late-values"));  // what the next load reads: the value the live mod left
    }

    // R6 (DECISIONS "Late calls R6", rule (b); For R6 B13): code Kiln runs for a mod as it unloads (the retired instance on
    // the tick) gets Define's and the changes' 0.2.0-dev.33.23 checks and their throws (options a definition cannot have, no
    // character), then defines and changes nothing, logged once, and hooks nothing on the instance: DefinitionRetired.
    // 33.23 activated the definition for the retired instance and kept it for the process; it changed nothing (its own
    // definitions had retired, and a mod writes only its own values).
    [Fact]
    public void The_retired_instances_Define_and_changes_get_33_23s_checks_and_then_define_and_change_nothing()
    {
        using var kiln = new KilnHarness();
        var handle = kiln.Load<FishTestMod>(new ModManifest("retired-values"));
        kiln.Step(2);
        var a = HarnessModValues.Character(1);
        kiln.ModValues.Join(a);
        var dead = kiln.As(handle, () => ModContext.CurrentMod)!;
        kiln.Unload(handle, checkCollected: false);
        var gems = ModValues.Key("retired-values:gems");
        var thrown = new List<string>();
        var reasons = new List<string?>();
        void Try(Func<string?> call)
        {
            try { reasons.Add(call()); }
            catch (ArgumentException e) { thrown.Add(e.ParamName ?? e.Message); }
        }
        kiln.Run(() => LateCalls.LateCall(dead, () =>
        {
            Try(() => ModValues.Define("gems", new ModValueOptions(ModValueKind.Counter, "Gems", Min: 10, Max: 5)).Reason);
            Try(() => ModValues.Add(default, gems, 1).Reason);
            Try(() => ModValues.Define("gems", new ModValueOptions(ModValueKind.Counter, "Gems")).Reason);
            Try(() => ModValues.Add(a, gems, 1).Reason);
        }, () => $"hooked {Hooked()} | gems {ModValuesService.Registry.Active(gems) is not null}", LateCallShapes.OnTick));
        Assert.Equal(2, thrown.Count);
        Assert.Contains("min 10 is above max 5", thrown[0]);
        Assert.Equal("c", thrown[1]);
        Assert.Equal([ModValueReasons.DefinitionRetired, ModValueReasons.DefinitionRetired], reasons);
        Assert.Null(ModValuesService.Registry.Active(gems));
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
