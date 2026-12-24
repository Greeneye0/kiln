// SPDX-License-Identifier: MIT
// INT3: the kit's kiln.gate (Fakes/Gate/) and kiln.registry.view (Fakes/RegistryViews/) in a KilnHarness: a mod's Gate writes
// land at the next step in order, a hold applies at every step and clamps a write, a refusal carries its reason; a mod's
// RegistryViews reads come from the entries the test adds.
#pragma warning disable KILNX031, KILNX032
using Kiln.Registry;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class GateViewsFakeTests
{
    private sealed class GateMod : Mod;

    private static readonly GateField<int> Health = new("creatureState", "health");
    private static readonly GateField<int> MaxStack = new("items", "maxStack", GateSpace.Definitions);

    [Fact]
    public void A_mods_gate_write_lands_at_the_next_step_and_a_hold_clamps_it()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<GateMod>(new ModManifest("gate-kit"));
        kiln.Step();
        var wolf = GateKey.Of(new EntityRef(new EntityId(4711), 3));
        kiln.Gate.Set(Health, wolf, 100);
        Assert.Equal(100, kiln.As(mod, () => Gate.Read(Health, wolf)));
        var t = kiln.As(mod, () => Gate.Write(Health, wolf, 25, GateOp.Add));
        Assert.Equal(GateOutcome.Queued, kiln.As(mod, () => t.Poll()).Outcome);
        kiln.Step();
        Assert.Equal(125, kiln.Gate.Get(Health, wolf));
        Assert.Equal(GateOutcome.Applied, kiln.As(mod, () => t.Poll()).Outcome);
        var w = Assert.Single(kiln.Gate.Writes);
        Assert.Equal(("creatureState.health", GateOp.Add, 25L), (w.Field, w.Op, w.Value.Integer));

        // a max hold of 110: the field stays there, and a later write above it is clamped
        var hold = kiln.As(mod, () => Gate.Hold(Health, wolf, GateHoldKind.Max, 110));
        kiln.Step();
        Assert.Equal(110, kiln.Gate.Get(Health, wolf));
        var t2 = kiln.As(mod, () => Gate.Write(Health, wolf, 500));
        kiln.Step();
        Assert.Equal(110, kiln.Gate.Get(Health, wolf));
        Assert.Equal(GateOutcome.Clamped, kiln.As(mod, () => t2.Poll()).Outcome);
        Assert.Single(kiln.Gate.Holds);
        kiln.As(mod, () => hold.Dispose());
        Assert.Empty(kiln.Gate.Holds);

        // a definitions id is its own key; a refused field says why
        var wood = GateKey.Id("game:wood");
        kiln.As(mod, () => Gate.Write(MaxStack, wood, 200));
        kiln.Step();
        Assert.Equal(200, kiln.Gate.Get(MaxStack, wood));
        Assert.Null(kiln.Gate.Get(MaxStack, GateKey.Id("game:stone")));
        kiln.Gate.Refuse(Health, "gate:unmapped: not on this build");
        var t3 = kiln.As(mod, () => Gate.Write(Health, GateKey.Of(new EntityRef(new EntityId(9), 1)), 1));
        Assert.Equal(GateOutcome.Refused, kiln.As(mod, () => t3.Poll()).Outcome);
        Assert.Contains(Coverage.All, r => r.Area.StartsWith("Kiln.Gate", StringComparison.Ordinal) && r.Kind == CoverageKind.RecordingFake);
    }

    // 1.0: holds are the mod's: a release or an unload gives the field back the value beneath them (Keep keeps the value),
    // another mod's holds stay; a range whose max is below its min is refused, as kiln.gate refuses it
    [Fact]
    public void Gate_holds_come_back_on_a_release_and_on_an_unload_each_for_its_own_mod()
    {
        using var kiln = new KilnHarness();
        var first = kiln.Load<GateMod>(new ModManifest("gate-kit"));
        var second = kiln.Load<TkCommands.TkCommandsMod>();
        kiln.Step();
        var wolf = GateKey.Of(new EntityId(4711));
        var bear = GateKey.Of(new EntityId(4712));
        kiln.Gate.Set(Health, wolf, 100);
        kiln.Gate.Set(Health, bear, 100);
        var low = kiln.As(first, () => Gate.Hold(Health, wolf, GateHoldKind.Min, 200));
        var high = kiln.As(second, () => Gate.Hold(Health, wolf, GateHoldKind.Min, 900));
        var kept = kiln.As(second, () => Gate.Hold(Health, bear, GateHoldKind.Pin, 5, removal: GateRemoval.Keep));
        kiln.Step();
        Assert.Equal(900, kiln.Gate.Get(Health, wolf));
        Assert.Equal(5, kiln.Gate.Get(Health, bear));
        kiln.Unload(second);
        kiln.Step();
        Assert.Equal(200, kiln.Gate.Get(Health, wolf));
        Assert.Equal(5, kiln.Gate.Get(Health, bear));  // Keep
        Assert.False(high.Ok);
        Assert.False(kept.Ok);
        Assert.Single(kiln.Gate.Holds);
        Assert.True(kiln.As(first, () => low.Release()));
        kiln.Step();
        Assert.Equal(100, kiln.Gate.Get(Health, wolf));

        // a relative write under a hold computes on the value beneath, which comes back with the release
        var floor = kiln.As(first, () => Gate.Hold(Health, wolf, GateHoldKind.Min, 500));
        kiln.Step();
        kiln.As(first, () => Gate.Write(Health, wolf, 10, GateOp.Add));
        kiln.Step();
        Assert.Equal(500, kiln.Gate.Get(Health, wolf));
        kiln.As(first, () => floor.Dispose());
        kiln.Step();
        Assert.Equal(110, kiln.Gate.Get(Health, wolf));

        var wrong = kiln.As(first, () => Gate.Hold(Health, wolf, GateHoldKind.Range, 50, 2));
        Assert.False(wrong.Ok);
        Assert.StartsWith("gate:range", wrong.Reason);
        Assert.Empty(kiln.Gate.Holds);
    }

    // a field the test never set reads as before the hold when it ends: unavailable, no value of the kit's own
    [Fact]
    public void A_hold_on_a_field_the_test_never_set_leaves_no_value_behind()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<GateMod>(new ModManifest("gate-kit-unset"));
        kiln.Step();
        var wolf = GateKey.Of(new EntityId(4713));
        Assert.Null(kiln.Gate.Get(Health, wolf));  // the kit has a Gate from here on
        var hold = kiln.As(mod, () => Gate.Hold(Health, wolf, GateHoldKind.Pin, 5));
        kiln.Step();
        Assert.Equal(5, kiln.Gate.Get(Health, wolf));
        kiln.As(mod, () => hold.Release());
        kiln.Step();
        Assert.Null(kiln.Gate.Get(Health, wolf));
        Assert.Throws<KilnUnavailableException>(() => kiln.As(mod, () => Gate.Read(Health, wolf)));
    }

    // review of INT3a: the kit's holds answer as kiln.gate's do: a hold's ticket is Applied at its first step (it stayed Queued
    // for good), and a mod's second hold of the same field and key replaces its first (one hold per mod per field and key: the
    // kit kept both, so the first one's max still capped the field)
    [Fact]
    public void A_holds_ticket_is_applied_and_a_mods_second_hold_replaces_its_first()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<GateMod>(new ModManifest("gate-kit-holds"));
        kiln.Step();
        var wolf = GateKey.Of(new EntityRef(new EntityId(4712), 3));
        kiln.Gate.Set(Health, wolf, 100);
        var first = kiln.As(mod, () => Gate.Hold(Health, wolf, GateHoldKind.Max, 80));
        Assert.Equal(GateOutcome.Queued, kiln.As(mod, () => first.Ticket.Poll()).Outcome);
        kiln.Step();
        Assert.Equal(80, kiln.Gate.Get(Health, wolf));
        var applied = kiln.As(mod, () => first.Ticket.Poll());
        Assert.Equal((GateOutcome.Applied, 100L, 80L), (applied.Outcome, applied.Before.Integer, applied.After.Integer));

        // the same mod holds the field again, a max of 150: its first hold goes, the game's 140 stays
        var second = kiln.As(mod, () => Gate.Hold(Health, wolf, GateHoldKind.Max, 150));
        kiln.Gate.Set(Health, wolf, 140);
        kiln.Step();
        Assert.Equal(140, kiln.Gate.Get(Health, wolf));
        var only = Assert.Single(kiln.Gate.Holds);
        Assert.Equal(150L, only.Max.Integer);
        Assert.Equal(GateOutcome.Applied, kiln.As(mod, () => second.Ticket.Poll()).Outcome);
        Assert.Equal(GateOutcome.Applied, kiln.As(mod, () => first.Ticket.Poll()).Outcome);  // its result stays what it was
        Assert.False(kiln.As(mod, () => first.Release()));  // the Gate holds it no longer
        Assert.True(kiln.As(mod, () => second.Release()));
        Assert.Empty(kiln.Gate.Holds);

        // two holds of one mod asked in one step: the later one is the mod's, the earlier one is dropped (replaced)
        var a = kiln.As(mod, () => Gate.Hold(Health, wolf, GateHoldKind.Pin, 10));
        var b = kiln.As(mod, () => Gate.Hold(Health, wolf, GateHoldKind.Pin, 20));
        kiln.Step();
        Assert.Equal(20, kiln.Gate.Get(Health, wolf));
        Assert.Equal(GateOutcome.Dropped, kiln.As(mod, () => a.Ticket.Poll()).Outcome);
        Assert.Equal(GateOutcome.Applied, kiln.As(mod, () => b.Ticket.Poll()).Outcome);
        Assert.Single(kiln.Gate.Holds);
    }

    [Fact]
    public void A_mods_registry_views_read_the_entries_the_test_added()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<GateMod>(new ModManifest("views-kit"));
        kiln.Step();
        kiln.Views
            .Add("quest", "game:quest_main", new { xpReward = 50, kind = "main", rewardItems = new[] { new { item = "game:wood", count = 2 } } })
            .Add("quest", "game:quest_side", new { xpReward = 40, kind = "side" });
        Assert.True(kiln.As(mod, () => RegistryViews.Available));
        var quest = kiln.As(mod, () => RegistryViews.Find("quest"))!;
        Assert.NotNull(quest);
        Assert.Equal(["game:quest_main", "game:quest_side"], kiln.As(mod, () => quest.Select("*").Select(i => i.Value).ToArray()));
        Assert.Equal(["game:quest_side"], kiln.As(mod, () => quest.Select("game:quest_s*").Select(i => i.Value).ToArray()));
        Assert.True(kiln.As(mod, () => quest.TryRead(new RegistryId("game:quest_main"), "xpReward", out var xp, out _) && xp!.GetValue<int>() == 50));
        Assert.True(kiln.As(mod, () => quest.TryRead(new RegistryId("game:quest_main"), "rewardItems[0].item", out var item, out _) &&
                                       item!.GetValue<string>() == "game:wood"));
        Assert.False(kiln.As(mod, () => quest.TryRead(new RegistryId("game:quest_side"), "rewardItems", out _, out var why) || why.Length == 0));
        Assert.True(kiln.Views.Calls > 0);
    }

    [Fact]
    public void Harness_gate_set_preserves_unsigned_32bit_ids_for_int_and_uint_reads()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<GateMod>(new ModManifest("gate-kit-u32"));
        kiln.Step();
        var item = GateKey.ItemRecord(77);
        const uint highDye = 0x890b92ccu;
        kiln.Gate.Set(ItemState.Dye, item, unchecked((int)highDye));

        var asInt = kiln.As(mod, () => Gate.Read(ItemState.Dye, item));
        Assert.Equal(highDye, (uint)asInt);

        var asUint = kiln.As(mod, () => Gate.Read(new GateField<uint>("itemState", "dye"), item));
        Assert.Equal(highDye, asUint);
    }
}
