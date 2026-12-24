// SPDX-License-Identifier: MIT
// The test kit's Kiln.Gate (INT3, the TestKit fake the round-3 lanes asked for): a mod's Gate.Write, Hold, Release, Read and
// Result answered by the kit's kiln.gate (GateFake.cs), over values the test sets. A write lands at the next step.
#pragma warning disable KILNX031, KILNX032
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessGate? _gate;

    /// <summary>The fake of kiln.gate (created and installed on first use, gone with the harness): Kiln.Gate's calls of the mod
    /// under test land here. A one-time write is applied at the next <see cref="Step"/> (the Gate's next turn); holds apply at
    /// every step. Until the test first reads this property the kit has no Gate: what the mod asks of it before is refused
    /// (<c>gate:no_binder</c>), so read it before the mod runs.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX032")]
    public HarnessGate Gate => _gate ??= new HarnessGate(this);

    internal HarnessGate? GateIfUsed => _gate;
}

/// <summary>kiln.gate offline: the values of the fields a test uses, what the mod wrote and held.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX032")]
public sealed class HarnessGate
{
    private readonly KitGate _fake = new();

    internal HarnessGate(KilnHarness kiln)
    {
        _ = kiln;
        global::Kiln.Gate.SetBackend(_fake);
    }

    internal void Turn(ulong step) => _fake.Turn(step);

    internal void Revoke(ulong owner) => _fake.Revoke(owner);

    internal void End()
    {
        _fake.End();
        global::Kiln.Gate.SetBackend(null);
    }

    /// <summary>The value the field holds for <paramref name="key"/> now, before any write (the game's): what the mod reads and
    /// what a relative write computes on.</summary>
    public void Set<T>(GateField<T> field, GateKey key, T value)
    {
        ArgumentNullException.ThrowIfNull(field);
        _fake.Set(field.ToString(), key, GateValues.To(value, GateFieldSchema.IsUnsignedInt32(field.Registry, field.Name)));
    }

    /// <summary>The field's value for <paramref name="key"/> (after the writes and holds of the steps so far); null when the test
    /// never set it and no write landed.</summary>
    public T? Get<T>(GateField<T> field, GateKey key) where T : struct
    {
        ArgumentNullException.ThrowIfNull(field);
        return _fake.Get(field.ToString(), key) is { } v ? GateValues.From<T>(v) : null;
    }

    /// <summary>Writes and holds of the field are refused with <paramref name="reason"/> (a <c>gate:</c> token, as kiln.gate
    /// gives: <c>"gate:unmapped: not on this build"</c>); null takes the refusal back.</summary>
    public void Refuse<T>(GateField<T> field, string? reason)
    {
        ArgumentNullException.ThrowIfNull(field);
        _fake.Refuse(field.ToString(), reason);
    }

    /// <summary>Every one-time write the mod asked, in order: the field (<c>registry.field</c>), the key, the op and the value.</summary>
    public IReadOnlyList<HarnessGateWrite> Writes
    {
        get => [.. _fake.WrittenNow.Select(w => new HarnessGateWrite(w.Field, _fake.KeyText(w.Key), w.Op, GateValues.Public(w.Value)))];
    }

    /// <summary>The holds in place now, in the order they were taken.</summary>
    public IReadOnlyList<HarnessGateHold> Holds =>
        [.. _fake.Holds.Select(h => new HarnessGateHold(h.Field, _fake.KeyText(h.Key), h.Kind, GateValues.Public(h.Lo), GateValues.Public(h.Hi)))];
}

/// <summary>One one-time write a mod asked of the kit's kiln.gate.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX032")]
public sealed class HarnessGateWrite
{
    internal HarnessGateWrite(string field, string key, GateOp op, GateValue value) => (Field, Key, Op, Value) = (field, key, op, value);

    /// <summary>The field, <c>registry.field</c>.</summary>
    public string Field { get; }

    /// <summary>The key as a ref names it (<c>Entity:4711.3</c>, a Kiln id).</summary>
    public string Key { get; }

    /// <summary>The op.</summary>
    public GateOp Op { get; }

    /// <summary>The value given.</summary>
    public GateValue Value { get; }
}

/// <summary>One hold in place in the kit's kiln.gate.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX032")]
public sealed class HarnessGateHold
{
    internal HarnessGateHold(string field, string key, GateHoldKind kind, GateValue value, GateValue max) => (Field, Key, Kind, Value, Max) = (field, key, kind, value, max);

    /// <summary>The field, <c>registry.field</c>.</summary>
    public string Field { get; }

    /// <summary>The key as a ref names it.</summary>
    public string Key { get; }

    /// <summary>The hold's kind.</summary>
    public GateHoldKind Kind { get; }

    /// <summary>Its value (a range's minimum).</summary>
    public GateValue Value { get; }

    /// <summary>A range's maximum.</summary>
    public GateValue Max { get; }
}
