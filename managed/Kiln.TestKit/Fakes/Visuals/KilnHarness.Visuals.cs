// SPDX-License-Identifier: MIT
// TestKit harness facade for the fake kiln.visuals v2 service (KilnHarness.Visuals).
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessVisuals? _visuals;

    /// <summary>The fake <c>kiln.visuals</c> service of this harness: recorded visual-override calls, effective
    /// state inspection, and offline local-player preview setup.</summary>
    public HarnessVisuals Visuals => _visuals ??= new HarnessVisuals(this);

    internal bool VisualsOwnerRevoked(ulong owner)
    {
        lock (_host.Revoked) return _host.Revoked.Contains(owner);
    }
}

/// <summary>Which native <c>kiln.visuals</c> call was recorded by <see cref="HarnessVisuals"/>.</summary>
public enum FakeVisualsCallKind
{
    /// <summary>Single-slot <c>set</c> (<see cref="Kiln.Visuals.Set(EntityId, VisualOverride)"/> or <see cref="Kiln.Visuals.SetLocalPreview(VisualOverride)"/>).</summary>
    Set = 0,

    /// <summary>Batch <c>set_batch</c> entry (<see cref="Kiln.Visuals.Set(EntityId, ReadOnlySpan{VisualOverride})"/> or <see cref="Kiln.Visuals.SetLocalPreview(ReadOnlySpan{VisualOverride})"/>).</summary>
    SetBatch = 1,

    /// <summary>Single-slot clear (<see cref="Kiln.Visuals.Clear"/> or <see cref="Kiln.Visuals.ClearLocalPreview"/>).</summary>
    ClearSlot = 2,

    /// <summary>Entity clear (<see cref="Kiln.Visuals.ClearAll"/> or <see cref="Kiln.Visuals.ClearAllLocalPreview"/>).</summary>
    ClearEntity = 3,

    /// <summary>Owner clear (mod unload or sync reset).</summary>
    ClearOwner = 4,
}

/// <summary>One call recorded by the fake <c>kiln.visuals</c> service.</summary>
/// <param name="Step">Harness step when the call was made.</param>
/// <param name="Kind">Which native operation was called.</param>
/// <param name="Owner">Native owner id of the caller.</param>
/// <param name="Entity">Target entity id, or <see cref="EntityId.None"/> for owner-wide clears.</param>
/// <param name="Slot">Target visual slot, or null for entity-wide or owner-wide clears.</param>
/// <param name="Override">Override payload for set operations, or null for clear operations.</param>
/// <param name="LocalPreview">True when the call targeted the client-only local preview layer.</param>
public readonly record struct FakeVisualsCall(
    ulong Step,
    FakeVisualsCallKind Kind,
    ulong Owner,
    EntityId Entity,
    VisualSlot? Slot,
    VisualOverride? Override,
    bool LocalPreview);

/// <summary>Offline inspection and scripting facade for <see cref="Kiln.Visuals"/> inside <see cref="KilnHarness"/>.</summary>
public sealed partial class HarnessVisuals
{
    private readonly KilnHarness _harness;

    internal HarnessVisuals(KilnHarness harness) => _harness = harness;

    private VisualsFakeState State => KitFakes.State<VisualsFakeState>(_harness);

    /// <summary>Every call that reached the fake <c>kiln.visuals</c> table, in order.</summary>
    public IReadOnlyList<FakeVisualsCall> Calls
    {
        get
        {
            lock (State.Gate) return [.. State.Calls];
        }
    }

    /// <summary>Number of distinct entities that currently have at least one active override in the fake table.</summary>
    public int ActiveEntityCount
    {
        get
        {
            lock (State.Gate)
            {
                VisualsFake.PruneRevokedLocked(_harness, State);
                var set = new HashSet<uint>();
                foreach (var k in State.Entries.Keys) set.Add(k.EntityId);
                return set.Count;
            }
        }
    }

    /// <summary>Number of raw override entries across all owners and layers in the fake table.</summary>
    public int ActiveEntryCount
    {
        get
        {
            lock (State.Gate)
            {
                VisualsFake.PruneRevokedLocked(_harness, State);
                return State.Entries.Count;
            }
        }
    }

    /// <summary>Returns the current winning override for <paramref name="slot"/> on <paramref name="entity"/>, or null when none is active.</summary>
    /// <param name="entity">Entity to inspect.</param>
    /// <param name="slot">Visual slot to inspect.</param>
    /// <returns>The winning <see cref="VisualOverride"/>, or null.</returns>
    public VisualOverride? Effective(EntityId entity, VisualSlot slot)
    {
        if (entity.IsNone || !Enum.IsDefined(slot)) return null;
        if (slot == VisualSlot.Cloak) return Kiln.Visuals.Effective(entity, slot);   // Kiln's own: native has no such slot
        lock (State.Gate)
        {
            VisualsFake.PruneRevokedLocked(_harness, State);
            return VisualsFake.TryFindEffectiveLocked(State, entity.Value, (uint)slot, out var winner, out var colors)
                ? VisualsNative.FromNative(in winner, in colors)
                : null;
        }
    }

    /// <summary>Returns all active winning overrides on <paramref name="entity"/>, keyed by <see cref="VisualSlot"/>.</summary>
    /// <param name="entity">Entity to inspect.</param>
    /// <returns>A dictionary mapping each overridden slot to its winning <see cref="VisualOverride"/>.</returns>
    public IReadOnlyDictionary<VisualSlot, VisualOverride> EffectiveOf(EntityId entity)
    {
        var result = new Dictionary<VisualSlot, VisualOverride>();
        if (entity.IsNone) return result;
        if (Effective(entity, VisualSlot.Cloak) is { } cloak) result[VisualSlot.Cloak] = cloak;
        lock (State.Gate)
        {
            VisualsFake.PruneRevokedLocked(_harness, State);
            for (var s = 0; s < VisualsNative.SlotCount; s++)
            {
                if (VisualsFake.TryFindEffectiveLocked(State, entity.Value, (uint)s, out var winner, out var colors) &&
                    VisualsNative.FromNative(in winner, in colors) is { } ov)
                {
                    result[(VisualSlot)s] = ov;
                }
            }
        }
        return result;
    }

    /// <summary>Sets the simulated local client player entity used by <see cref="Kiln.Visuals.SetLocalPreview(VisualOverride)"/> offline.</summary>
    /// <param name="player">Local player entity id, or <see cref="EntityId.None"/> to clear.</param>
    public void SetLocalPlayer(EntityId player) =>
        VisualsRuntime.LocalPlayerOverride = player.IsNone ? null : player;

    /// <summary>Clears the recorded <see cref="Calls"/> history without modifying active overrides.</summary>
    public void ClearCalls()
    {
        lock (State.Gate) State.Calls.Clear();
    }
}
