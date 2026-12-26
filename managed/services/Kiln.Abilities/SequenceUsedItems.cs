// SPDX-License-Identifier: MIT
// A sequence played with a real used item and its ammunition (since 0.2.0-dev.33.3, ask S: alicerce's villager archer).
// The game's ranged hand use triggers the bow's shot with the bow as the used item and the arrows as usedAmmunition; the
// shot's SpawnEntityEvents with consume look the ammunition (else the used item) up in the item registry and read the
// result without a check, so PlaySequence, which has no item, refuses such a sequence (SequenceGuard). With
// SequenceOptions.UsedItem (and Ammunition) Kiln checks the items against the game's data (the used item's ammunition type,
// the ammunition's own), kiln.abilities' sequence_play_used checks them against the actor's own inventory at the call and
// writes them into the trigger context: the game's consume path then finds real items and takes one arrow from that slot
// (a slot emptied since is the game's own clean failure: no spawn). Evidence: docs/re/villager-ranged.md; usage:
// docs/kiln/services/abilities.md "Sequences with a used item".
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>An item of the actor's own inventory a sequence plays with (<see cref="SequenceOptions.UsedItem"/>,
/// <see cref="SequenceOptions.Ammunition"/>): its slot, and the item expected there. Since 0.2.0-dev.33.3.</summary>
/// <param name="Slot">A slot of the actor's own inventories (<see cref="InventorySlot.Slot"/> of <see cref="Items.Read"/>).</param>
/// <param name="Item">The item expected in that slot (the call is refused when the slot holds another).</param>
public sealed record SequenceItem(SlotId Slot, ItemId Item)
{
    /// <summary>The item's name players see; never null.</summary>
    public string DisplayName => Item.IsNone ? DisplayNames.NoItem : ItemNames.Of(Item).Name;

    /// <summary>The item in a slot as <see cref="Items.Read"/> gave it.</summary>
    /// <exception cref="ArgumentNullException">No slot.</exception>
    public static SequenceItem From(InventorySlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        return new SequenceItem(slot.Slot, slot.Item);
    }
}

/// <summary>What <see cref="Abilities.TryPlaySequence"/> did. Since 0.2.0-dev.33.3.</summary>
public enum SequencePlayResult
{
    /// <summary>The sequence is triggered; the actor starts it in its next step.</summary>
    Started = 0,
    /// <summary>The entity has no ActorInput (or no Actor), or the GUID is no ActorSequenceResource the game has.</summary>
    NotPlayed = 1,
    /// <summary>Kiln refused it before anything changed (kiln.log says why): a sequence that consumes an item with no
    /// <see cref="SequenceOptions.UsedItem"/>, ammunition the used item does not take, a used item that takes ammunition
    /// for a consuming sequence with none, or items the game's data cannot vouch for.</summary>
    Refused = 2,
    /// <summary>The used item's slot is not in the actor's own inventories (or it has none).</summary>
    NotOwnSlot = 3,
    /// <summary>The used item's slot holds nothing.</summary>
    EmptySlot = 4,
    /// <summary>The used item's slot holds another item.</summary>
    OtherItem = 5,
    /// <summary>The ammunition's slot is not in the actor's own inventories.</summary>
    AmmunitionNotOwnSlot = 6,
    /// <summary>The ammunition's slot holds nothing (out of arrows).</summary>
    AmmunitionEmptySlot = 7,
    /// <summary>The ammunition's slot holds another item.</summary>
    AmmunitionOtherItem = 8,
    /// <summary>The actor is dead.</summary>
    Dead = 9,
    /// <summary>A trigger already waits for this step on the actor (another sequence started this step).</summary>
    Busy = 10,
    /// <summary>This process has no server world (a joined client).</summary>
    ServerOnly = 11,
    /// <summary>A <see cref="SequenceCostEvent"/> handler refused the cost: nothing played, nothing changed (an attack is
    /// skipped).</summary>
    CostRefused = 12,
    /// <summary>No sub-sequence of the sequence matches the actor's current state (for example, a missing required state
    /// or a forbidden state); nothing was triggered. Since 1.0.</summary>
    RequirementsNotMet = 13,
}

public static unsafe partial class Abilities
{
    /// <summary>Starts an action sequence as <see cref="PlaySequence(EntityId, Guid, SequenceOptions)"/> does and says what
    /// happened. With <see cref="SequenceOptions.UsedItem"/> (and <see cref="SequenceOptions.Ammunition"/>) a sequence whose
    /// events consume an item plays on any actor with an inventory (a villager's bow shot), the items checked against the
    /// game's data and the actor's own inventory at the call; without one such a sequence is <see cref="SequencePlayResult.Refused"/>
    /// as before. On an actor that is not a player, <see cref="SequenceCostEvent"/>'s handlers pay its cost from a source they
    /// choose, change the items, or refuse it (<see cref="SequencePlayResult.CostRefused"/>) first.
    /// Server for used items; tick thread, between steps (not in a native handler or attachment). Since 0.2.0-dev.33.3.</summary>
    /// <exception cref="ArgumentNullException">No options.</exception>
    /// <exception cref="ArgumentException"><see cref="SequenceOptions.Ammunition"/> without a used item, or an item with no
    /// slot or no item.</exception>
    /// <exception cref="InvalidOperationException">A used item inside a native handler or attachment (the world's step).</exception>
    /// <exception cref="KilnUnavailableException">kiln.abilities cannot play sequences here, or is older than this API for
    /// used items, or this build's reflection lacks the trigger context's cost item or ammunition when asked for.</exception>
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Service)]
    [RequiresCapability(AbilitiesCaps.Sequences)]
    public static SequencePlayResult TryPlaySequence(EntityId actor, Guid sequence, SequenceOptions options) =>
        TryPlay(actor, sequence, options, costEvent: true, NativeSequences.Instance);

    /// <summary>A registered ability's cast sequence (AbilityDefs, after the cast was paid): <see cref="AbilityCastEvent"/>
    /// settled its cost, so no <see cref="SequenceCostEvent"/> comes for it.</summary>
    internal static SequencePlayResult PlayCastSequence(EntityId caster, Guid sequence, ISequenceStarter? starter = null) =>
        TryPlay(caster, sequence, SequenceOptions.Default, costEvent: false, starter ?? NativeSequences.Instance);

    /// <summary>TryPlaySequence's checks, <see cref="SequenceCostEvent"/> (<paramref name="costEvent"/>), the guard, then
    /// <paramref name="starter"/> (kiln.abilities; a fake in tests).</summary>
    internal static SequencePlayResult TryPlay(EntityId actor, Guid sequence, SequenceOptions options, bool costEvent,
        ISequenceStarter starter)
    {
        ArgumentNullException.ThrowIfNull(options);
        CheckItems(options);
        Game.AssertTickThread();
        starter.Ready();
        var consuming = SequenceGuard.ConsumingEvent(sequence);
        SequenceCostEvent? cost = null;
        if (costEvent)
        {
            if (AfterCost(actor, sequence, consuming is not null, options, SequenceCost.IsPlayer, SequenceCost.Pays, out cost) is not { } paid)
                return SequencePlayResult.CostRefused;  // a SequenceCostEvent handler refused: nothing played, nothing changed
            options = paid;
        }
        var result = SequencePlayResult.NotPlayed;
        try
        {
            result = Checked(actor, sequence, consuming, options, cost is not null, starter);
            return result;
        }
        finally
        {
            cost?.Settle(result);  // its WhenStarted payments only for a sequence that started (a throw: none)
        }
    }

    private static SequencePlayResult Checked(EntityId actor, Guid sequence, string? consuming, SequenceOptions options,
        bool fromHandlers, ISequenceStarter starter)
    {
        if (fromHandlers && ItemsMalformed(options) is { } bad)
        {
            ModLog.Error($"PlaySequence: sequence {sequence} not played: a SequenceCostEvent handler left options that {bad}");
            return SequencePlayResult.Refused;
        }
        if (Refusal(sequence, consuming, options, ItemFacts) is { } refused)
        {
            ModLog.Error(refused);
            return SequencePlayResult.Refused;
        }
        return starter.Start(actor, sequence, options);
    }

    /// <summary>Starts a checked sequence through kiln.abilities: sequence_play without a used item, else sequence_play_used.</summary>
    internal static SequencePlayResult StartNative(EntityId actor, Guid sequence, SequenceOptions options)
    {
        var t = AbilitiesNative.Require("Abilities.TryPlaySequence");
        if (options.UsedItem is null)
        {
            var trigger = (options.AbortCurrent ? AbilitiesNative.TriggerAbortOverride : AbilitiesNative.TriggerExternal)
                          | (options.HoldInputs ? AbilitiesNative.SequenceHold : 0);
            var tp = SequencePlayNative.TableOf(t);
            // Inside a native callback the game may still be stepping. Preserve the old
            // plain trigger there. State writes and the drop watcher belong to Pre/Post.
            if (!AbilitiesDispatch.InsideHandler && tp != null && tp->SequencePlayEx != null)
            {
                SequencePlayNative.PlayRequest req = default;
                req.Size = (uint)sizeof(SequencePlayNative.PlayRequest);
                req.Entity = actor.Value;
                req.Sequence = IdOf(sequence);
                req.Trigger = trigger;
                var rcEx = tp->SequencePlayEx(&req);
                if (rcEx == AbilitiesNative.Unavailable)
                {
                    AbilitiesCaps.Ensure();
                    throw ServiceCaps.Unavailable(AbilitiesCaps.Sequences, "PlaySequence is unavailable on this build");
                }
                var outcome = PlayExOutcome(rcEx, req.Status);
                if (outcome == SequencePlayResult.Started)
                    SequenceDropWatch.Arm();
                return outcome;
            }
            var plainTrigger = options.AbortCurrent ? AbilitiesNative.TriggerAbortOverride : AbilitiesNative.TriggerExternal;
            var rc = t->SequencePlay(actor.Value, IdOf(sequence), trigger);
            if (rc == AbilitiesNative.InvalidArgument && options.HoldInputs)  // an older kiln.abilities: no hold flag
                rc = t->SequencePlay(actor.Value, IdOf(sequence), plainTrigger);
            if (rc == AbilitiesNative.Unavailable)
            {
                AbilitiesCaps.Ensure();
                throw ServiceCaps.Unavailable(AbilitiesCaps.Sequences, "PlaySequence is unavailable on this build");
            }
            return rc == AbilitiesNative.Ok ? SequencePlayResult.Started : SequencePlayResult.NotPlayed;
        }
        if (AbilitiesDispatch.InsideHandler)
            throw new InvalidOperationException("Abilities.TryPlaySequence with a used item cannot run in a native handler or attachment (it runs inside the world's step); use Scheduler.Post.");
        var tu = SequenceUseNative.TableOf(t);
        if (tu == null)
            throw new KilnUnavailableException(AbilitiesCaps.Sequences, "PlaySequence with a used item needs kiln.abilities 0.2.0-dev.33.3 or newer");
        return PlayUsed(tu, actor, sequence, options);
    }

    /// <summary>Why the sequence is refused with these options (the log line), or null when it plays: a sequence with an
    /// event that consumes (<paramref name="consuming"/>, SequenceGuard's) and no used item is refused as before; with a used
    /// item, <see cref="ItemsWhyNot"/> decides from the game's data (<paramref name="facts"/>).</summary>
    internal static string? Refusal(Guid sequence, string? consuming, SequenceOptions o,
        Func<ItemId, (string? Category, string? AmmunitionType)?> facts)
    {
        if (o.UsedItem is null)
            return consuming is null ? null
                : $"PlaySequence: sequence {sequence} not played: its event ({consuming}) consumes the used item, and PlaySequence has none: the game would read an item that is not there and take the server down. Give it the actor's own item (SequenceOptions.UsedItem, and Ammunition for a ranged shot), or turn the event's consume off on a copy of the sequence";
        // ammunition given but unknown to the game's data is (null, null), refused as such, not taken for no ammunition
        var why = ItemsWhyNot(consuming is not null, facts(o.UsedItem.Item), o.Ammunition is { } a ? facts(a.Item) ?? (null, null) : null);
        return why is null ? null
            : $"PlaySequence: sequence {sequence} not played with {o.UsedItem.DisplayName}" +
              (o.Ammunition is { } am ? $" and {am.DisplayName}" : "") + $": {why}";
    }

    private static void CheckItems(SequenceOptions o)
    {
        if (ItemsMalformed(o) is { } bad) throw new ArgumentException($"SequenceOptions {bad}", "options");
    }

    /// <summary>What is wrong with the options' items as given (not against any data), or null.</summary>
    internal static string? ItemsMalformed(SequenceOptions o)
    {
        if (o.Ammunition is not null && o.UsedItem is null) return "give Ammunition without a UsedItem (the weapon it is shot with)";
        foreach (var item in new[] { o.UsedItem, o.Ammunition })
            if (item is not null && (item.Slot.IsNone || item.Item.IsNone))
                return "have a SequenceItem without a slot or an item";
        return null;
    }

    /// <summary>An item's category and ammunition type as the game's data has them now (null when kiln.gamedata cannot
    /// say: no service, data not loaded, no such item).</summary>
    internal static Func<ItemId, (string? Category, string? AmmunitionType)?> ItemFacts = static item =>
    {
        if (!Content.GameDataAvailable || Content.Status() is not { Ready: true }) return null;
        if (Content.ItemData.Get(item.Value) is not { } data) return null;
        var category = Leaf(data, "category") is System.Text.Json.Nodes.JsonValue c && c.TryGetValue<string>(out var cs) ? cs : null;
        var ammo = Leaf(data, "ammunitionType") is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var vs) ? vs : null;
        return (category, ammo);
    };

    /// <summary>Why the used item and the ammunition cannot be given to a sequence, or null when they can. Fail closed: an
    /// item the game's data cannot describe is refused. A used item that takes ammunition (a bow: Arrow, a staff: Spell)
    /// gets ammunition of that type or, for a sequence that consumes, none at all (its consume would take the weapon); a
    /// used item that takes none gets no ammunition.</summary>
    internal static string? ItemsWhyNot(bool consuming, (string? Category, string? AmmunitionType)? used,
        (string? Category, string? AmmunitionType)? ammo)
    {
        if (used is not { } u || u.AmmunitionType is null) return "the game's data does not describe the used item (kiln.gamedata not ready, or no such item)";
        var takesAmmo = u.AmmunitionType != "Invalid";
        if (ammo is null)
            return takesAmmo && consuming
                ? $"the used item shoots {u.AmmunitionType} ammunition and the sequence consumes: give it SequenceOptions.Ammunition (its consume would otherwise take the weapon itself)"
                : null;
        if (ammo is not { } a || a.Category is null || a.AmmunitionType is null) return "the game's data does not describe the ammunition";
        if (!takesAmmo) return "the used item takes no ammunition";
        if (a.Category != "Ammunition" || a.AmmunitionType != u.AmmunitionType)
            return $"the ammunition is not {u.AmmunitionType} ammunition (it is {a.Category}, {a.AmmunitionType})";
        return null;
    }

    /// <summary>sequence_play_used with the checked options.</summary>
    internal static SequencePlayResult PlayUsed(SequenceUseNative.Table* t, EntityId actor, Guid sequence, SequenceOptions o)
    {
        SequenceUseNative.Request u = default;
        u.Size = (uint)sizeof(SequenceUseNative.Request);
        u.Entity = actor.Value;
        u.UsedSlot = o.UsedItem!.Slot.Value;
        u.UsedItem = o.UsedItem.Item.Value;
        u.Sequence = IdOf(sequence);
        u.Trigger = (o.AbortCurrent ? AbilitiesNative.TriggerAbortOverride : AbilitiesNative.TriggerExternal)
                    | (o.HoldInputs ? AbilitiesNative.SequenceHold : 0);
        u.Flags = (o.UsedItemPaysCost ? SequenceUseNative.CostItem : 0) | (o.Ammunition is null ? 0 : SequenceUseNative.Ammunition);
        if (o.Ammunition is { } a)
        {
            u.AmmoSlot = a.Slot.Value;
            u.AmmoItem = a.Item.Value;
        }
        var rc = t->SequencePlayUsed(&u);
        if (rc == AbilitiesNative.Unavailable)
        {
            AbilitiesCaps.Ensure();
            throw ServiceCaps.Unavailable(AbilitiesCaps.Sequences,
                "PlaySequence with a used item is unavailable on this build (sequences, the trigger context's used item, cost item or ammunition, or kiln.items: kiln.log says which)");
        }
        var outcome = UsedOutcome(rc, u.Status)
               ?? throw new InvalidOperationException($"Abilities.TryPlaySequence: kiln.abilities answered {AbilitiesNative.Describe(rc)} (status {u.Status})");
        if (outcome == SequencePlayResult.Started && SequencePlayNative.TableOf((AbilitiesNative.Table*)t) != null)
            SequenceDropWatch.Arm();
        return outcome;
    }

    /// <summary>The result for sequence_play_used's answer, or null for an error the caller turns into an exception.</summary>
    internal static SequencePlayResult? UsedOutcome(int rc, uint status) => rc switch
    {
        AbilitiesNative.WrongThread => SequencePlayResult.ServerOnly,
        AbilitiesNative.NotFound => SequencePlayResult.NotPlayed,
        AbilitiesNative.Ok => status switch
        {
            AbilitiesNative.UseStarted => SequencePlayResult.Started,
            AbilitiesNative.UseNotOwnSlot => SequencePlayResult.NotOwnSlot,
            AbilitiesNative.UseEmptySlot => SequencePlayResult.EmptySlot,
            AbilitiesNative.UseOtherItem => SequencePlayResult.OtherItem,
            AbilitiesNative.UseNotAPlayer => SequencePlayResult.NotPlayed,
            AbilitiesNative.UseDead => SequencePlayResult.Dead,
            AbilitiesNative.UseBusy => SequencePlayResult.Busy,
            SequenceUseNative.AmmoNotOwnSlot => SequencePlayResult.AmmunitionNotOwnSlot,
            SequenceUseNative.AmmoEmptySlot => SequencePlayResult.AmmunitionEmptySlot,
            SequenceUseNative.AmmoOtherItem => SequencePlayResult.AmmunitionOtherItem,
            SequencePlayNative.UseRequirementsNotMet => SequencePlayResult.RequirementsNotMet,
            _ => null,
        },
        _ => null,
    };
}

/// <summary>What starts a sequence TryPlaySequence has checked (kiln.abilities; a fake in tests).</summary>
internal interface ISequenceStarter
{
    /// <summary>Throws when sequences cannot play here at all, before any <see cref="SequenceCostEvent"/> handler runs.</summary>
    void Ready();

    /// <summary>Starts the sequence with the checked options.</summary>
    SequencePlayResult Start(EntityId actor, Guid sequence, SequenceOptions options);
}

/// <summary>kiln.abilities' sequence_play and sequence_play_used.</summary>
internal sealed unsafe class NativeSequences : ISequenceStarter
{
    internal static readonly NativeSequences Instance = new();

    public void Ready()
    {
        var t = AbilitiesNative.Require("Abilities.TryPlaySequence");
        if (t->Header.Size < (uint)sizeof(AbilitiesNative.Table))
            throw new KilnUnavailableException(AbilitiesCaps.Service, "PlaySequence needs a newer kiln.abilities");
    }

    public SequencePlayResult Start(EntityId actor, Guid sequence, SequenceOptions options) =>
        Abilities.StartNative(actor, sequence, options);
}

/// <summary>kiln.abilities' sequence_play_used (since 0.2.0-dev.33.3, appended after impact_self).</summary>
internal static unsafe class SequenceUseNative
{
    /// <summary>The table up to sequence_play_used (read only when <see cref="TableOf"/> says the native table reaches it).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public AbilitiesNative.TableV3 V3;
        public delegate* unmanaged[Cdecl]<uint, uint*, int> ImpactSelf;
        public delegate* unmanaged[Cdecl]<Request*, int> SequencePlayUsed;
    }

    /// <summary>KilnSequenceUse (64 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Request
    {
        public uint Size;
        public uint Entity;
        public ulong UsedSlot;
        public uint UsedItem;
        public uint Sequence;
        public uint Trigger;
        public uint Flags;
        public ulong AmmoSlot;
        public uint AmmoItem;
        public uint Status;
        public uint Count;
        public uint AmmoCount;
        public long TriggerTime;
    }

    // KILN_SEQUENCE_USE_* (KilnSequenceUse.flags) and the ammunition's KILN_ITEM_USE_* statuses
    public const uint CostItem = 1u << 0, Ammunition = 1u << 1;
    public const uint AmmoNotOwnSlot = 8, AmmoEmptySlot = 9, AmmoOtherItem = 10;

    /// <summary>The table with sequence_play_used, or null when the native table does not reach it.</summary>
    public static Table* TableOf(AbilitiesNative.Table* t)
    {
        if (t == null) return null;
        var off = (int)Marshal.OffsetOf<Table>(nameof(Table.SequencePlayUsed));
        return t->Header.Size >= (uint)off + (uint)sizeof(nint) && ((nint*)((byte*)t + off))[0] != 0 ? (Table*)t : null;
    }
}
