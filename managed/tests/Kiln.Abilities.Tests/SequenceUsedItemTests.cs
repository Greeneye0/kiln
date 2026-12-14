// SPDX-License-Identifier: MIT
// PlaySequence with a used item and its ammunition (since 0.2.0-dev.33.3, ask S: a villager's bow shot) offline: the native
// table's and the request's layout against kiln_abilities.h, the guard's refusal kept for a consuming sequence with no item
// (the game's own bow shot), the item rules from the game's data, and PlayUsed against a fake sequence_play_used. The native
// checks are native/services/abilities/tests/item_use_test.cpp (test_sequence_use); what the game does with them is the
// real-client list in out/api-ranged/REPORT.md.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed unsafe class SequenceUsedItemTests
{
    // Attack_Player_Ranged_Bow_Shoot (ca6fdde3-8890-42d5-bf3f-1e216a87ceec), its spawn and cost events as the game's data has
    // them on server 27235125 (kfc decode; times in seconds, other events and fields trimmed)
    private static readonly Guid BowShot = new("ca6fdde3-8890-42d5-bf3f-1e216a87ceec");
    private static readonly JsonNode BowEvents = JsonNode.Parse("""
        [{"$type": "keen::actor::LoopEvent"}, {"$type": "keen::actor::KeepAliveEvent"}, {"$type": "keen::actor::ShowAmmunition"},
         {"$type": "keen::actor::SpawnEntityEvent", "time": 0.4, "consume": true},
         {"$type": "keen::actor::SpawnEntityEvent", "time": 0.4, "consume": false},
         {"$type": "keen::actor::SpawnEntityEvent", "time": 0.433, "consume": true},
         {"$type": "keen::actor::SpawnEntityEvent", "time": 0.483, "consume": true},
         {"$type": "keen::actor::PayUsageCost", "time": 0.483, "consume": false},
         {"$type": "keen::actor::SpawnEntityEvent", "time": 0.55, "consume": false}]
        """)!;

    private static readonly ItemId Bow = new(0xb0b), Arrows = new(0xa770), Spell = new(0x5be1), Potion = new(0x9071);
    private static readonly SlotId BowSlot = SlotId.Of(new EntityId(200), 0), ArrowSlot = SlotId.Of(new EntityId(200), 1);

    private static (string?, string?)? Facts(ItemId item) =>
        item == Bow ? ("Weapons", "Arrow") : item == Arrows ? ("Ammunition", "Arrow") : item == Spell ? ("Ammunition", "Spell")
        : item == Potion ? ("Consumables", "Invalid") : null;

    private static SequenceOptions Shot(bool ammo = true) => SequenceOptions.Default with
    {
        UsedItem = new SequenceItem(BowSlot, Bow),
        Ammunition = ammo ? new SequenceItem(ArrowSlot, Arrows) : null,
    };

    [Fact]
    public void TheBowShotWithoutItsItemsIsStillRefused()
    {
        var consuming = SequenceGuard.ConsumingEventIn(BowEvents);
        Assert.Equal("keen::actor::SpawnEntityEvent", consuming);
        var why = Abilities.Refusal(BowShot, consuming, SequenceOptions.Default, Facts);
        Assert.NotNull(why);
        Assert.Contains("consumes the used item", why);
        Assert.Contains("SequenceOptions.UsedItem", why);  // the way out is named
        Assert.NotNull(Abilities.Refusal(BowShot, consuming, SequenceOptions.Queue, Facts));
        // a sequence that consumes nothing plays without items, as before (the staff cast)
        Assert.Null(Abilities.Refusal(BowShot, null, SequenceOptions.Default, Facts));
    }

    [Fact]
    public void TheBowShotWithTheVillagersBowAndArrowsPlays()
    {
        var consuming = SequenceGuard.ConsumingEventIn(BowEvents);
        Assert.Null(Abilities.Refusal(BowShot, consuming, Shot(), Facts));
        // the bow alone: its consume would take the bow itself
        Assert.Contains("SequenceOptions.Ammunition", Abilities.Refusal(BowShot, consuming, Shot(ammo: false), Facts));
        // another ammunition type, or no ammunition at all
        Assert.Contains("not Arrow ammunition", Abilities.Refusal(BowShot, consuming, Shot() with { Ammunition = new SequenceItem(ArrowSlot, Spell) }, Facts));
        Assert.Contains("not Arrow ammunition", Abilities.Refusal(BowShot, consuming, Shot() with { Ammunition = new SequenceItem(ArrowSlot, Potion) }, Facts));
        // items the game's data cannot vouch for: refused (kiln.gamedata not ready, no such item)
        Assert.Contains("does not describe the used item", Abilities.Refusal(BowShot, consuming, Shot(), _ => null));
        Assert.Contains("does not describe the ammunition",
            Abilities.Refusal(BowShot, consuming, Shot() with { Ammunition = new SequenceItem(ArrowSlot, new ItemId(1)) }, Facts));
    }

    [Fact]
    public void TheItemRules()
    {
        (string?, string?) bow = ("Weapons", "Arrow"), arrows = ("Ammunition", "Arrow"), staff = ("Weapons", "Spell"), potion = ("Consumables", "Invalid");
        Assert.Null(Abilities.ItemsWhyNot(true, bow, arrows));
        Assert.Null(Abilities.ItemsWhyNot(false, staff, null));   // a staff cast that consumes nothing: no ammunition needed
        Assert.Null(Abilities.ItemsWhyNot(true, potion, null));   // a consumable is its own item
        Assert.NotNull(Abilities.ItemsWhyNot(true, bow, null));
        Assert.NotNull(Abilities.ItemsWhyNot(false, potion, arrows));  // ammunition for an item that takes none
        Assert.NotNull(Abilities.ItemsWhyNot(true, staff, arrows));
        Assert.NotNull(Abilities.ItemsWhyNot(true, ("Weapons", null), arrows));
    }

    [Fact]
    public void AmmunitionNeedsAUsedItemAndItemsNeedASlotAndAnItem()
    {
        Assert.Throws<ArgumentNullException>(() => Abilities.TryPlaySequence(new EntityId(9), BowShot, null!));
        Assert.Throws<ArgumentException>(() =>
            Abilities.TryPlaySequence(new EntityId(9), BowShot, SequenceOptions.Default with { Ammunition = new SequenceItem(ArrowSlot, Arrows) }));
        Assert.Throws<ArgumentException>(() =>
            Abilities.TryPlaySequence(new EntityId(9), BowShot, Shot() with { UsedItem = new SequenceItem(default, Bow) }));
        Assert.Throws<ArgumentException>(() =>
            Abilities.TryPlaySequence(new EntityId(9), BowShot, Shot() with { Ammunition = new SequenceItem(ArrowSlot, ItemId.None) }));
    }

    [Fact]
    public void TheTableAndTheRequestHaveTheHeadersLayout()
    {
        // kiln_abilities.h: sequence_play_used at 392, the table 400; KilnSequenceUse 64 bytes (abilities.cpp's static_asserts)
        Assert.Equal(384, (int)Marshal.OffsetOf<SequenceUseNative.Table>(nameof(SequenceUseNative.Table.ImpactSelf)));
        Assert.Equal(392, (int)Marshal.OffsetOf<SequenceUseNative.Table>(nameof(SequenceUseNative.Table.SequencePlayUsed)));
        Assert.Equal(400, sizeof(SequenceUseNative.Table));
        Assert.Equal(64, sizeof(SequenceUseNative.Request));
        int Off(string f) => (int)Marshal.OffsetOf<SequenceUseNative.Request>(f);
        Assert.Equal((8, 16, 20, 24, 28), (Off("UsedSlot"), Off("UsedItem"), Off("Sequence"), Off("Trigger"), Off("Flags")));
        Assert.Equal((32, 40, 44, 48, 52, 56), (Off("AmmoSlot"), Off("AmmoItem"), Off("Status"), Off("Count"), Off("AmmoCount"), Off("TriggerTime")));
    }

    [Fact]
    public void AnOlderTableHasNoSequencePlayUsed()
    {
        var t = (AbilitiesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(SequenceUseNative.Table));
        try
        {
            t->Header = new ServiceHeader { Size = 392, Version = 1 };  // a dev.32.37 kiln-abilities.dll
            ((SequenceUseNative.Table*)t)->SequencePlayUsed = &FakeUse;
            Assert.True(SequenceUseNative.TableOf(t) == null);
            t->Header = new ServiceHeader { Size = 400, Version = 1 };
            Assert.True(SequenceUseNative.TableOf(t) != null);
            ((SequenceUseNative.Table*)t)->SequencePlayUsed = null;
            Assert.True(SequenceUseNative.TableOf(t) == null);
        }
        finally
        {
            NativeMemory.Free(t);
        }
    }

    // ---- PlayUsed against a fake sequence_play_used ----
    private static SequenceUseNative.Request _sent;
    private static int _rc;
    private static uint _status;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeUse(SequenceUseNative.Request* u)
    {
        _sent = *u;
        u->Status = _status;
        u->Count = 1;
        u->AmmoCount = 20;
        u->TriggerTime = 1234;
        return _rc;
    }

    private static SequencePlayResult Run(int rc, uint status, SequenceOptions o, out SequenceUseNative.Request sent)
    {
        var t = (SequenceUseNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(SequenceUseNative.Table));
        try
        {
            t->SequencePlayUsed = &FakeUse;
            _rc = rc;
            _status = status;
            var r = Abilities.PlayUsed(t, new EntityId(9), BowShot, o);
            sent = _sent;
            return r;
        }
        finally
        {
            NativeMemory.Free(t);
        }
    }

    [Fact]
    public void TheShotIsSentTheVillagerHisBowAndHisArrows()
    {
        Assert.Equal(SequencePlayResult.Started, Run(AbilitiesNative.Ok, AbilitiesNative.UseStarted, Shot(), out var sent));
        Assert.Equal((uint)sizeof(SequenceUseNative.Request), sent.Size);
        Assert.Equal(9u, sent.Entity);
        Assert.Equal((BowSlot.Value, Bow.Value, ArrowSlot.Value, Arrows.Value), (sent.UsedSlot, sent.UsedItem, sent.AmmoSlot, sent.AmmoItem));
        Assert.Equal(Abilities.IdOf(BowShot), sent.Sequence);
        Assert.Equal(AbilitiesNative.TriggerAbortOverride | AbilitiesNative.SequenceHold, sent.Trigger);
        Assert.Equal(SequenceUseNative.Ammunition, sent.Flags);
        // queued, no hold, the bow paying its own costs, no ammunition
        var o = Shot(ammo: false) with { AbortCurrent = false, HoldInputs = false, UsedItemPaysCost = true };
        Assert.Equal(SequencePlayResult.Started, Run(AbilitiesNative.Ok, AbilitiesNative.UseStarted, o, out sent));
        Assert.Equal(AbilitiesNative.TriggerExternal, sent.Trigger);
        Assert.Equal(SequenceUseNative.CostItem, sent.Flags);
        Assert.Equal((0ul, 0u), (sent.AmmoSlot, sent.AmmoItem));
    }

    [Theory]
    [InlineData(AbilitiesNative.UseNotOwnSlot, SequencePlayResult.NotOwnSlot)]
    [InlineData(AbilitiesNative.UseEmptySlot, SequencePlayResult.EmptySlot)]
    [InlineData(AbilitiesNative.UseOtherItem, SequencePlayResult.OtherItem)]
    [InlineData(AbilitiesNative.UseNotAPlayer, SequencePlayResult.NotPlayed)]  // no Actor or ActorInput
    [InlineData(AbilitiesNative.UseDead, SequencePlayResult.Dead)]
    [InlineData(AbilitiesNative.UseBusy, SequencePlayResult.Busy)]
    [InlineData(SequenceUseNative.AmmoNotOwnSlot, SequencePlayResult.AmmunitionNotOwnSlot)]
    [InlineData(SequenceUseNative.AmmoEmptySlot, SequencePlayResult.AmmunitionEmptySlot)]
    [InlineData(SequenceUseNative.AmmoOtherItem, SequencePlayResult.AmmunitionOtherItem)]
    public void EveryStatusHasItsResult(uint status, SequencePlayResult result) =>
        Assert.Equal(result, Run(AbilitiesNative.Ok, status, Shot(), out _));

    [Fact]
    public void ErrorsAreResultsOrThrow()
    {
        Assert.Equal(SequencePlayResult.ServerOnly, Run(AbilitiesNative.WrongThread, 0, Shot(), out _));
        Assert.Equal(SequencePlayResult.NotPlayed, Run(AbilitiesNative.NotFound, 0, Shot(), out _));
        Assert.Throws<InvalidOperationException>(() => Run(7 /* KILN_ERR_INTERNAL */, 0, Shot(), out _));
        Assert.Throws<InvalidOperationException>(() => Run(AbilitiesNative.Ok, 42, Shot(), out _));
        Assert.Null(Abilities.UsedOutcome(AbilitiesNative.InvalidArgument, 0));
    }

    [Fact]
    public void AnItemHasAName()
    {
        Assert.False(string.IsNullOrEmpty(new SequenceItem(BowSlot, Bow).DisplayName));
        Assert.False(string.IsNullOrEmpty(new SequenceItem(BowSlot, ItemId.None).DisplayName));
        var slot = new InventorySlot(BowSlot, Bow, 1, EntityId.None, 1, null, default, 0, true, false, false, 0);
        Assert.Equal(new SequenceItem(BowSlot, Bow), SequenceItem.From(slot));
    }
}
