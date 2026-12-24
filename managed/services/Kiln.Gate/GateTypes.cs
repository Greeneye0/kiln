// SPDX-License-Identifier: MIT
// Kiln.Gate's types (docs/kiln/services/gate.md; native/core/abi/services/kiln_gate.h): the field and key forms, write and hold
// kinds, outcomes and results. The names are Kiln's only; the raw space (GateRaw) is the Advanced exception.
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kiln;

/// <summary>Where a field's values live (kiln_gate.h KILN_GATE_SPACE_*).</summary>
public enum GateSpace
{
    /// <summary>Definitions: today's registries (items, recipes, ...); a write is the mod's registry layer.</summary>
    Definitions = 1,
    /// <summary>Instance registries: one creature's, character's, item's, holder's or the world's live values.</summary>
    Instance = 2,
    /// <summary>Per-frame state (positions, velocities, poses): read through <see cref="GateFrame"/>.</summary>
    Frame = 3,
    /// <summary>Per-cast fields, written from inside an event's dispatch.</summary>
    Event = 4,
    /// <summary>The Native tier (Advanced): bytes by game path, symbol or address (<see cref="GateRaw"/>).</summary>
    Raw = 5,
    /// <summary>The asset registry: references to models, textures, sounds, VFX and more.</summary>
    Asset = 6,
    /// <summary>A registry a mod (or Kiln) declared: <c>"&lt;mod&gt;:&lt;name&gt;"</c>.</summary>
    Declared = 7,
}

/// <summary>A relative or absolute write (kiln_gate.h KILN_GATE_OP_*). Relative ops compute on the field's value at the
/// Gate's turn (the value beneath).</summary>
public enum GateOp
{
    /// <summary>The value as given.</summary>
    Set = 0,
    /// <summary>The value beneath plus the value given.</summary>
    Add = 1,
    /// <summary>The value beneath times the value given.</summary>
    Mul = 2,
}

/// <summary>What happens to a write or a hold when its mod goes (unloaded, disabled, removed).</summary>
public enum GateRemoval
{
    /// <summary>The default: <see cref="Revert"/> (for <see cref="GateHold.Release"/>: the hold's own choice).</summary>
    Default = 0,
    /// <summary>The value before the mod's write comes back, when the field still holds the mod's value (else it stays and
    /// the report says "drifted").</summary>
    Revert = 1,
    /// <summary>The value stays as plain game data.</summary>
    Keep = 2,
}

/// <summary>How often a hold is re-applied (kiln_gate.h KILN_GATE_CADENCE_*). A mod may ask for <see cref="Step"/> of any field;
/// <see cref="Change"/> and <see cref="Inline"/> only of a field whose default they are.</summary>
public enum GateCadence
{
    /// <summary>The field's own cadence.</summary>
    Default = 0,
    /// <summary>Checked every world step at the field's hold point.</summary>
    Step = 1,
    /// <summary>Re-applied when the field's binder sees it written.</summary>
    Change = 2,
    /// <summary>Enforced inside the game's own code path (invulnerability).</summary>
    Inline = 3,
}

/// <summary>A hold's kind (kiln_gate.h KILN_GATE_PIN ..).</summary>
public enum GateHoldKind
{
    /// <summary>The field stays at the value.</summary>
    Pin = 1,
    /// <summary>The field never stays below the value.</summary>
    Min = 2,
    /// <summary>The field never stays above the value.</summary>
    Max = 3,
    /// <summary>The field stays between the value and the maximum.</summary>
    Range = 4,
}

/// <summary>What became of a write (kiln_gate.h KILN_GATE_QUEUED ..).</summary>
public enum GateOutcome
{
    /// <summary>Waiting for the Gate's next turn.</summary>
    Queued = 0,
    /// <summary>Applied as asked.</summary>
    Applied = 1,
    /// <summary>Applied, then a hold changed it (<see cref="GateResult.Reason"/> names the hold's mod).</summary>
    Clamped = 2,
    /// <summary>Refused; <see cref="GateResult.Reason"/> starts with a stable <c>gate:</c> token.</summary>
    Refused = 3,
    /// <summary>Dropped: its key went away, its mod was unloaded or its transaction aborted.</summary>
    Dropped = 4,
    /// <summary>Its binder answers in a later turn.</summary>
    Pending = 5,
    /// <summary>The binder never answered: a <see cref="Pending"/> write still without an answer after the results' keep time (10
    /// minutes). Whether it happened is not known (<see cref="GateResult.Reason"/>: <c>gate:no_binder</c>); read the field to see.</summary>
    Uncertain = 6,
}

/// <summary>The kind of thing a key names (kiln_gate.h KILN_GATE_KEY_*).</summary>
public enum GateKeyKind
{
    /// <summary>No key.</summary>
    None = 0,
    /// <summary>A live entity: its id, and a kiln.world generation (<c>e:4711.3</c>) or an <see cref="EntityRef"/>'s serial
    /// (<c>e:4711.&lt;serial&gt;</c>), or neither (<c>e:4711</c>: the one alive now).</summary>
    Entity = 1,
    /// <summary>A character: account and character id (<c>c:0110000100abcdef.2</c>).</summary>
    Character = 2,
    /// <summary>An item instance: its record, or its entity and stamp (<c>i:5f1c09aa31d2e0b4</c>, <c>ie:9120.7</c>).</summary>
    Item = 3,
    /// <summary>An inventory's holder (<c>h:&lt;holder&gt;</c>).</summary>
    Holder = 4,
    /// <summary>The running world (<c>world</c>).</summary>
    World = 5,
    /// <summary>A pet record (<c>pet:&lt;id&gt;</c>).</summary>
    Pet = 6,
    /// <summary>A definitions entry by its Kiln id (<c>game:material_t1_wood_logs</c>).</summary>
    Id = 7,
    /// <summary>An event kind (no per-cast key).</summary>
    Event = 8,
    /// <summary>A raw place (Advanced).</summary>
    Raw = 9,
    /// <summary>An asset by its id.</summary>
    Asset = 10,
}

/// <summary>Which thing of a registry a value belongs to: one creature, one character, one item, the world, a definitions
/// entry. Its <see cref="ToString"/> is the text form a ref holds between the brackets
/// (<c>creatureState[e:4711.3].health</c>).</summary>
public readonly record struct GateKey
{
    private GateKey(GateKeyKind kind, ulong a, ulong b, string? text)
    {
        Kind = kind;
        A = a;
        B = b;
        Text = text;
    }

    /// <summary>What the key names.</summary>
    public GateKeyKind Kind { get; }

    /// <summary>The key's first number (its meaning is the kind's: an entity id, an account, a record id).</summary>
    public ulong A { get; }

    /// <summary>The key's second number (an entity's generation or its ref's serial, a character id).</summary>
    public ulong B { get; }

    /// <summary>The Kiln id of a definitions key (<see cref="GateKeyKind.Id"/>), or the text of a key Kiln resolves itself.</summary>
    public string? Text { get; }

    /// <summary>A live entity by its id (any generation: the one alive now).</summary>
    public static GateKey Of(EntityId entity) => new(GateKeyKind.Entity, entity.Value, 0, null);

    /// <summary>A live entity by its id and serial: the ref's whole <see cref="EntityRef.Serial"/> is the key's
    /// <see cref="B"/> (<c>e:16.1729383717199158107</c>). The key names the entity only while it carries that serial: a write
    /// or hold through it is DROPPED <c>gate:stale_key</c> once the id names another spawn, or (a player) once another session
    /// plays the slot. A ref without a serial is <see cref="Of(EntityId)"/>'s key.</summary>
    /// <remarks>A ref whose serial is kiln.world's incarnation of the id (since 1.0 <see cref="EntityRef.Of"/> gives one to
    /// an entity no other source stamps, a prop the save loaded for one) is <see cref="Of(EntityId)"/>'s key as well, as it was
    /// before 1.0 when such a ref had no serial: the Gate's binders check players' and spawn stamps, not that one.</remarks>
    public static GateKey Of(EntityRef entity) =>
        new(GateKeyKind.Entity, entity.Id.Value, IdentitySources.IsIncarnationStamp(entity.Serial) ? 0 : entity.Serial, null);

    /// <summary>One item in the world by its entity and serial.</summary>
    public static GateKey Of(ItemInstanceRef item) => new(GateKeyKind.Item, item.Entity.Id.Value, item.Entity.Serial, null);

    /// <summary>A character by the key's two words as kiln_gate.h has them: the halves of the character id (a GUID; see
    /// <see cref="Character(ulong, Guid)"/>), or the account and 0 for an account-only key.</summary>
    public static GateKey Character(ulong account, ulong character) => new(GateKeyKind.Character, account, character, null);

    /// <summary>A holder of inventories by its entity (<c>inventoryState[h:4711]</c>): a player, a chest, a villager.</summary>
    public static GateKey Holder(EntityId holder) => new(GateKeyKind.Holder, holder.Value, 0, null);

    /// <summary>A character by its account and its character id (a GUID), as Kiln.Saves' character key names it: the key's
    /// words are the id's first and last 8 bytes, its text <c>c:&lt;account, 16 hex&gt;.&lt;id, 32 hex&gt;</c> (the form
    /// the Gate's saves and <c>kiln:gate</c> requests use).</summary>
    public static GateKey Character(ulong account, Guid character)
    {
        var g = character.ToByteArray();
        return new(GateKeyKind.Character, BitConverter.ToUInt64(g, 0), BitConverter.ToUInt64(g, 8),
            "c:" + account.ToString("x16", CultureInfo.InvariantCulture) + "." + character.ToString("N"));
    }

    /// <summary>An item instance by its saved instance record id (Kiln.Saves' InstanceData record, the 16 hex digits of
    /// <c>ParkedInstance.RecordId</c> or <c>InstanceClaimResult.RecordId</c>; text <c>i:&lt;record id&gt;</c>): the item that carries
    /// the record now, looked up at every use on the server's tick thread (elsewhere refused <c>gate:wrong_thread</c>);
    /// <c>gate:stale_key</c> while its item is not here (its player is not in game), <c>gate:no_key</c> when no item carries it.</summary>
    public static GateKey ItemRecord(ulong record) => new(GateKeyKind.Item, record, 0, "i:" + record.ToString("x16", CultureInfo.InvariantCulture));

    /// <summary>A pet by its record id.</summary>
    public static GateKey Pet(ulong record) => new(GateKeyKind.Pet, record, 0, null);

    /// <summary>A definitions entry by its Kiln id (<c>game:material_t1_wood_logs</c>, <c>&lt;mod&gt;:&lt;name&gt;</c>).</summary>
    /// <exception cref="ArgumentException">An empty id.</exception>
    public static GateKey Id(string kilnId)
    {
        if (string.IsNullOrWhiteSpace(kilnId)) throw new ArgumentException("a Kiln id", nameof(kilnId));
        return new(GateKeyKind.Id, 0, 0, kilnId.Trim().ToLowerInvariant());
    }

    /// <summary>The running world.</summary>
    public static GateKey World { get; } = new(GateKeyKind.World, 0, 0, null);

    /// <summary>The text form a ref holds between its brackets: <c>e:4711.3</c>, <c>c:0110000100abcdef.2</c>, <c>world</c>,
    /// <c>game:wood</c>.</summary>
    public override string ToString() => Text ?? Kind switch
    {
        GateKeyKind.Entity => B == 0 ? $"e:{A}" : $"e:{A}.{B}",
        GateKeyKind.Character => B == 0 ? $"c:{A:x16}.account" : $"c:{A:x16}.{B}",
        GateKeyKind.Holder => $"h:{A}",
        GateKeyKind.Item => $"ie:{A}.{B}",
        GateKeyKind.World => "world",
        GateKeyKind.Pet => $"pet:{A}",
        _ => "",
    };
}

/// <summary>One named value of a registry, typed: <c>CreatureState.Health</c> (generated by tools/registrygen for every instance
/// registry), or one a mod makes for a registry it names. A field is the same for every key: the key says whose value.</summary>
/// <typeparam name="T">The value's type: <see cref="bool"/>, <see cref="int"/>, <see cref="long"/>, <see cref="uint"/>,
/// <see cref="float"/>, <see cref="double"/>, <see cref="EntityId"/> (an entity a field names, <see cref="EntityId.None"/>
/// for none; since 0.2.0-dev.32.2), or <see cref="string"/> (enum names, ids, and any value as JSON).</typeparam>
public sealed class GateField<T>
{
    /// <summary>A field of a registry: <c>new GateField&lt;int&gt;("creatureState", "health")</c>.</summary>
    /// <exception cref="ArgumentException">An empty registry or field name, or brackets in either.</exception>
    public GateField(string registry, string name, GateSpace space = GateSpace.Instance)
    {
        if (string.IsNullOrWhiteSpace(registry) || registry.IndexOfAny(['[', ']']) >= 0) throw new ArgumentException("a registry name", nameof(registry));
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['[', ']']) >= 0) throw new ArgumentException("a field name", nameof(name));
        if (!GateValues.Supported(typeof(T))) throw new ArgumentException($"a Gate field holds bool, int, long, uint, float, double, EntityId or string, not {typeof(T).Name}");
        Registry = registry;
        Name = name;
        Space = space;
    }

    /// <summary>The registry (<c>creatureState</c>).</summary>
    public string Registry { get; }

    /// <summary>The field's Kiln name (<c>attributes.stamina</c>).</summary>
    public string Name { get; }

    /// <summary>Where its values live.</summary>
    public GateSpace Space { get; }

    /// <summary>The ref of this field for one key: <c>creatureState[e:4711.3].health</c>.</summary>
    public string RefOf(GateKey key) => $"{Registry}[{key}].{Name}";

    /// <summary><c>creatureState.health</c>.</summary>
    public override string ToString() => Registry + "." + Name;

    // the field's handle once resolved (process-stable while its binder is loaded); 0: not yet
    internal uint Handle;
    internal GateFieldInfo? Info;
    internal int Generation;
}

/// <summary>A value as the Gate reports it (a write's value before and after its turn).</summary>
/// <param name="Type">The value's type: which of <paramref name="Integer"/> and <paramref name="Number"/> holds it.</param>
/// <param name="Integer">The value as a whole number, for <see cref="GateValueType.Bool"/> (0 or 1) and
/// <see cref="GateValueType.Int"/>.</param>
/// <param name="Number">The value as a number, for <see cref="GateValueType.Float"/> and <see cref="GateValueType.Time"/>.</param>
public readonly record struct GateValue(GateValueType Type, long Integer, double Number)
{
    /// <summary>The value as text: <c>true</c>, <c>250</c>, <c>1.5</c>, or empty for none.</summary>
    public override string ToString() => Type switch
    {
        GateValueType.Bool => Integer != 0 ? "true" : "false",
        GateValueType.Int => Integer.ToString(CultureInfo.InvariantCulture),
        GateValueType.Float or GateValueType.Time => Number.ToString("R", CultureInfo.InvariantCulture),
        _ => "",
    };
}

/// <summary>A <see cref="GateValue"/>'s type (kiln_content.h KILN_CV_*).</summary>
public enum GateValueType
{
    /// <summary>No value.</summary>
    None = 0,
    /// <summary>true or false.</summary>
    Bool = 1,
    /// <summary>A whole number (enums and flag sets too).</summary>
    Int = 2,
    /// <summary>A number.</summary>
    Float = 3,
    /// <summary>A time in seconds.</summary>
    Time = 4,
    /// <summary>A reference (read-only).</summary>
    Guid = 5,
}

/// <summary>What became of one write, hold or transaction.</summary>
/// <param name="Outcome">What happened to it.</param>
/// <param name="Ticket">The ticket it was queued under.</param>
/// <param name="Step">The world step it was applied in; 0 while queued or when it was refused at once.</param>
/// <param name="Before">The field's value before the turn.</param>
/// <param name="After">The field's value after the turn.</param>
/// <param name="Reason">Why, starting with a stable <c>gate:</c> token; empty when applied as asked.</param>
public sealed record GateResult(GateOutcome Outcome, ulong Ticket, ulong Step, GateValue Before, GateValue After, string Reason) : IKilnResult
{
    /// <summary>Applied (as asked, or clamped by a hold).</summary>
    public bool Ok => Outcome is GateOutcome.Applied or GateOutcome.Clamped;

    string? IKilnResult.Reason => Ok && Reason.Length == 0 ? null : Reason;

    /// <summary>Another mod wrote the same field in the same turn (both applied, in order; the report names both).</summary>
    public bool SameTurn { get; init; }
}

/// <summary>A write's receipt: refused at once (<see cref="Ok"/> false, <see cref="Reason"/>), or queued for the Gate's next turn,
/// whose outcome <see cref="Result"/> gives.</summary>
public readonly struct GateTicket : IKilnResult
{
    internal GateTicket(ulong ticket, string? reason)
    {
        Ticket = ticket;
        Reason = reason;
    }

    /// <summary>The ticket (never 0 when queued).</summary>
    public ulong Ticket { get; }

    /// <summary>True when the write was queued.</summary>
    public bool Ok => Ticket != 0 && Reason is null;

    /// <summary>Why the write was refused at once (a stable <c>gate:</c> token first); null when it was queued.</summary>
    public string? Reason { get; }

    /// <summary>The write's outcome, after the Gate's turn that applied it (in the world's Pre). A write refused at once gives a
    /// <see cref="GateOutcome.Refused"/> result at once.</summary>
    public Task<GateResult> Result => Ok
        ? GateNotices.Await(Ticket)
        : Task.FromResult(new GateResult(GateOutcome.Refused, Ticket, 0, default, default, Reason ?? "gate:refused"));

    /// <summary>The outcome so far, without waiting (<see cref="GateOutcome.Queued"/> until its turn).</summary>
    public GateResult Poll() => Ok ? Gate.PollResult(Ticket) : new GateResult(GateOutcome.Refused, Ticket, 0, default, default, Reason ?? "gate:refused");
}

/// <summary>A hold on one field of one key: the Gate re-applies it at the field's cadence until it is released (or its mod goes,
/// with its <see cref="GateRemoval"/> choice). Dispose releases it with that choice.</summary>
public sealed class GateHold : IDisposable, IKilnResult
{
    private const string Over =
        "gate:no_hold: the Gate holds this no longer (a newer hold of the field replaced it, its creature or item is gone, its mod unloaded, or the world stopped)";

    private readonly ulong _owner;
    private readonly string? _refused;
    private ulong _handle;        // 0: refused, released or over. Whoever takes it out ends the hold (any thread)
    private volatile bool _over;

    internal GateHold(ulong handle, ulong ticket, string? reason, ulong owner = 0)
    {
        _handle = handle;
        Ticket = new GateTicket(ticket, reason);
        _refused = reason;
        _owner = owner;
    }

    internal ulong Handle => Volatile.Read(ref _handle);

    // the Gate ended the hold itself: asked while the handle is ours, remembered once. A Release on another thread that took
    // the handle meanwhile is the mod's own end of it, no drop
    private bool Ended()
    {
        var handle = Handle;
        if (handle != 0 && Gate.HoldOver(_owner, handle) && Interlocked.CompareExchange(ref _handle, 0, handle) == handle) _over = true;
        return _over;
    }

    /// <summary>The field as <c>registry.name</c> (<c>creatureState.health</c>), as asked: readable from a refused and
    /// from an ended hold too, as <see cref="Key"/>, <see cref="Kind"/> and the values are. Since 1.0.</summary>
    public string Field { get; internal init; } = "";

    /// <summary>Whose value of the field. Since 1.0.</summary>
    public GateKey Key { get; internal init; }

    /// <summary>Pin, min, max or range. Since 1.0.</summary>
    public GateHoldKind Kind { get; internal init; }

    /// <summary>The value asked for: what a pin holds, the floor of a min, the ceiling of a max, the low end of a range.
    /// Since 1.0.</summary>
    public GateValue Value { get; internal init; }

    /// <summary>The upper end of a <see cref="GateHoldKind.Range"/>; no value for the other kinds. Since 1.0.</summary>
    public GateValue Max { get; internal init; }

    /// <summary>True while the Gate holds the field, as <see cref="Ok"/>: false for a refused hold, after
    /// <see cref="Release"/>, and once the Gate dropped it. Since 1.0.</summary>
    [AnyThread]
    public bool Active => Ok;

    /// <summary>The hold's first application (its result says whether the field took it).</summary>
    public GateTicket Ticket { get; }

    /// <summary>True while the Gate holds the field for this hold: false once it was released, and once the Gate dropped it
    /// (a newer hold of the same mod on the field replaced it, its creature or item is gone, its mod unloaded, the world
    /// stopped).</summary>
    /// <remarks>It asks the Gate each time (two lookups, nothing allocated), so a mod can ask it for each hold every step, on
    /// any thread. The Gate drops a hold in its turn, at the start of the world's step: read on another thread it can still
    /// be true for the rest of that step.</remarks>
    [AnyThread]
    public bool Ok => !Ended() && Handle != 0;

    /// <summary>Why the hold was refused, or that the Gate dropped it since; null while it holds and after your own
    /// <see cref="Release"/>.</summary>
    [AnyThread]
    public string? Reason => _refused ?? (Ended() ? Over : null);

    /// <summary>Ends the hold, from any mod's code: it stays the hold of the mod that made it. <paramref name="removal"/>: the
    /// hold's own choice (<see cref="GateRemoval.Default"/>), revert or keep. False: it was over already.</summary>
    [AnyThread]
    public bool Release(GateRemoval removal = GateRemoval.Default)
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        return handle != 0 && Gate.ReleaseHold(_owner, handle, removal);
    }

    /// <summary>Release with the hold's own removal choice.</summary>
    public void Dispose() => Release();
}

/// <summary>An action: a call into the game's own code (give, take, damage, spawn, teleport, ...) at the Gate's next turn,
/// recorded with the mod that asked. The arguments each action takes are in its registry's docs.</summary>
/// <param name="Ref">The action's field with its key: <c>inventoryState[h:...].give</c>.</param>
/// <param name="Arguments">Its arguments as one JSON object (<c>{"amount":25}</c>; <see cref="GateArgs"/> builds it).</param>
public sealed record GateAction(string Ref, string Arguments);

/// <summary>Several writes in one turn, all or nothing (a refusal of one refuses all). Dispose without
/// <see cref="Commit"/> aborts them.</summary>
public sealed class GateTransaction : IDisposable
{
    private readonly ulong _owner;

    internal GateTransaction(ulong txn, string? reason, ulong owner = 0)
    {
        Txn = txn;
        Reason = reason;
        _owner = owner;
    }

    internal ulong Txn { get; private set; }

    /// <summary>Why the transaction could not begin; null when it did.</summary>
    public string? Reason { get; }

    /// <summary>One write of the transaction (its own ticket; the whole transaction's is <see cref="Commit"/>'s).</summary>
    [AnyThread]
    public GateTicket Write<T>(GateField<T> field, GateKey key, T value, GateOp op = GateOp.Set, GateRemoval removal = GateRemoval.Default,
        string? source = null) =>
        Txn == 0 ? new GateTicket(0, Reason ?? "gate:txn: the transaction is over")
            : Gate.WriteIn(Gate.MakerOr(_owner), field, key, value, op, removal, source, Txn);

    /// <summary>Queues every write of the transaction for one turn; the ticket's result is the whole transaction's.</summary>
    [AnyThread]
    public GateTicket Commit()
    {
        if (Txn == 0) return new GateTicket(0, Reason ?? "gate:txn: the transaction is over");
        var t = Gate.CommitTxn(Gate.MakerOr(_owner), Txn, out var queueFull);
        if (!queueFull) Txn = 0;
        return t;
    }

    /// <summary>Aborts the writes not committed.</summary>
    public void Dispose()
    {
        if (Txn == 0) return;
        Gate.AbortTxn(Gate.MakerOr(_owner), Txn);
        Txn = 0;
    }
}

/// <summary>The Gate's report: owners, holds, journals, refusals and the turn's cost, as JSON (registry.json's Gate sections
/// are made from it).</summary>
/// <param name="Json">The report as JSON; <c>{}</c> when the Gate is not available.</param>
public sealed record GateReport(string Json);

/// <summary>A place of the raw tier (Advanced, the Native tier): <c>sym:&lt;name&gt;+0x18:4</c>, <c>addr:0x7ff6...:4</c>, or
/// <c>game:&lt;view&gt;/&lt;id&gt;/&lt;member path&gt;</c>.</summary>
/// <param name="Text">The place as text, without <c>raw[...]</c>: <c>sym:&lt;name&gt;+0x18:4</c>.</param>
public readonly record struct GateRawRef(string Text)
{
    /// <summary>The ref as <c>raw[...]</c>.</summary>
    public override string ToString() => "raw[" + Text + "]";
}

// what resolve() said of a field
internal sealed record GateFieldInfo(uint Handle, GateSpace Space, uint Type, uint Holds, uint Flags, GateKeyKind KeyKind, string Reason)
{
    public bool ReadOnly => (Flags & GateNative.FReadOnly) != 0;
}

// The value conversions of Gate.Read and Gate.Write: T <-> kiln_content.h's value.
internal static class GateValues
{
    public static bool Supported(Type t) =>
        t == typeof(bool) || t == typeof(int) || t == typeof(long) || t == typeof(uint) || t == typeof(float) || t == typeof(double) ||
        t == typeof(EntityId) || t == typeof(string);

    public static GateNative.Value To<T>(T value, bool unsignedInt32 = false)
    {
        var v = new GateNative.Value();
        switch (value)
        {
            case bool b: v.Type = GateNative.CvBool; v.I = b ? 1 : 0; v.F = v.I; break;
            case int i:
                v.Type = GateNative.CvInt;
                if (unsignedInt32 && i < 0) { var u = unchecked((uint)i); v.I = u; v.F = u; }
                else { v.I = i; v.F = i; }
                break;
            case long l: v.Type = GateNative.CvInt; v.I = l; v.F = l; break;
            case uint u: v.Type = GateNative.CvInt; v.I = u; v.F = u; break;
            // an entity a field names is its id as an integer (0: none), never a double
            case EntityId e: v.Type = GateNative.CvInt; v.I = e.Value; v.F = e.Value; break;
            case float f: v.Type = GateNative.CvFloat; v.F = f; break;
            case double d: v.Type = GateNative.CvFloat; v.F = d; break;
            default: throw new ArgumentException($"{typeof(T).Name} is not a scalar Gate value");
        }
        return v;
    }

    // one branch per type: a chain of ?: would take double as its type and box every number as one (a cast to int then throws)
    public static T From<T>(GateNative.Value v)
    {
        var real = v.Type is GateNative.CvFloat or GateNative.CvTime;
        object r;
        if (typeof(T) == typeof(bool)) r = real ? v.F != 0 : v.I != 0;
        else if (typeof(T) == typeof(int))
        {
            var n = real ? checked((long)Math.Round(v.F)) : v.I;
            r = n is > int.MaxValue and <= uint.MaxValue ? unchecked((int)(uint)n) : checked((int)n);
        }
        else if (typeof(T) == typeof(long)) r = real ? (long)Math.Round(v.F) : v.I;
        else if (typeof(T) == typeof(uint)) r = checked((uint)(real ? Math.Round(v.F) : v.I));
        else if (typeof(T) == typeof(float)) r = (float)(real ? v.F : v.I);
        else if (typeof(T) == typeof(double)) r = real ? v.F : v.I;
        else if (typeof(T) == typeof(EntityId)) r = new EntityId(checked((uint)(real ? Math.Round(v.F) : v.I)));
        else throw new ArgumentException($"{typeof(T).Name} is read as JSON (Gate.ReadJson)");
        return (T)r;
    }

    public static bool TryParseEnum(string[] values, string field, string? text, out int index, out string? error)
    {
        index = -1;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = $"gate:range: {field}: expected one of: {string.Join(", ", values)}";
            return false;
        }
        var trimmed = text.Trim();
        string token;
        if (trimmed[0] == '"' || trimmed[^1] == '"')
        {
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(trimmed));
                if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                {
                    error = $"gate:range: {field}: invalid value {QuoteJson(trimmed)} (one of: {string.Join(", ", values)})";
                    return false;
                }
                var decoded = reader.GetString();
                if (decoded == null || reader.Read())
                {
                    error = $"gate:range: {field}: invalid value {QuoteJson(trimmed)} (one of: {string.Join(", ", values)})";
                    return false;
                }
                token = decoded;
            }
            catch (JsonException)
            {
                error = $"gate:range: {field}: invalid value {QuoteJson(trimmed)} (one of: {string.Join(", ", values)})";
                return false;
            }
        }
        else
        {
            token = trimmed;
        }
        for (var i = 0; i < values.Length; i++)
        {
            if (string.Equals(token, values[i], StringComparison.Ordinal))
            {
                index = i;
                return true;
            }
        }
        error = $"gate:range: {field}: unknown value {QuoteJson(token)} (one of: {string.Join(", ", values)})";
        return false;
    }

    private static string QuoteJson(string value) =>
        "\"" + JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";

    public static GateValue Public(GateNative.Value v) => new((GateValueType)v.Type, v.I, v.F);
}
