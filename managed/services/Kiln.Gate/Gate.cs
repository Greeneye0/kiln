// SPDX-License-Identifier: MIT
// Kiln.Gate (0.2.0-dev.32 round 3): the one read and write path to game data for mods (owner, 2026-11-27: "Registries should
// be the only gate that interacts with game data"). A write names a field and a key and goes to the Gate's next turn on the
// field's world, owned by the calling mod; a hold pins or caps a field until released; reads are the resolved values mods
// see. Native table: kiln.gate v1 (native/core/abi/services/kiln_gate.h). Docs: docs/kiln/services/gate.md.
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The Gate: every game value a mod reads or changes, by registry field and key.</summary>
/// <remarks>
/// <para>Writes are one-time by default (the game carries on from the value); <see cref="Hold{T}"/> pins or caps a field and
/// the Gate re-applies it at the field's cadence. Both belong to the calling mod: when the mod goes, its values come back
/// unless it chose <see cref="GateRemoval.Keep"/>. Two mods writing one field in one turn both apply, in load order, and the
/// report names both.</para>
/// <para>A mod built with the Gate's SDK is generation 1: its relative writes and registry edits stack on the value beneath
/// them. A mod built before it keeps the game's value as its base (its numbers stay what they were).</para>
/// </remarks>
public static unsafe class Gate
{
    private static IGateBackend? _backend;
    private static bool _looked;
    private static readonly ConcurrentDictionary<string, (uint Field, GateNative.Key Key)> Keys = new(StringComparer.Ordinal);

    // the backend: kiln.gate's table, or a test's fake (SetBackend)
    internal static IGateBackend? Backend
    {
        get
        {
            if (_backend != null || _looked) return _backend;
            _looked = true;
            var t = Services.Get<GateNative.Api>(GateNative.Name, GateNative.Version);
            if (t != null) _backend = new NativeGateBackend(t);
            return _backend;
        }
    }

    // handles are a backend's: a field resolved under another one resolves again
    internal static int Generation;

    internal static void SetBackend(IGateBackend? backend)
    {
        Generation++;
        _backend = backend;
        _looked = backend == null;
        Keys.Clear();
        GateNotices.Reset();
    }

    // the calling mod's owner (a test's own, when it sets one)
    internal static ulong? TestOwner;
    internal static ulong Owner => TestOwner ?? Services.CallerOwner;

    // the owner of an any-thread call, as its neighbours take it: the mod on this thread, else the mod of the calling code (its
    // own thread, Task or timer). 0: no mod's code, or a mod that is gone
    internal static ulong OwnerFor(string api, Assembly calling)
    {
        if (TestOwner is { } test) return test;
        return ModContext.TryCallerOrRetired(api, calling, out var mod) ? mod?.Owner ?? 0 : 0;
    }

    // a later call through a hold or a transaction: the mod that made it, whichever mod's code this thread is in (a library's
    // hold ends inside the mod that calls the library). The Gate knows both by their maker alone
    internal static ulong MakerOr(ulong maker) => maker != 0 ? maker : Owner;

    private static string Unavailable => "gate:no_binder: kiln.gate is not in this Kiln (a core without the Gate)";

    // the field's handle and the binary key of one key (cached per ref: a key whose binary form Kiln assigns, a definitions id)
    private static bool Bind<T>(GateField<T> field, GateKey key, out uint handle, out GateNative.Key binary, out string? why)
    {
        handle = 0;
        binary = default;
        why = null;
        var b = Backend;
        if (b == null) return (why = Unavailable) == null;
        if (field.Generation != Generation) field.Handle = 0;
        if (field.Handle != 0 && key.Text == null && key.Kind != GateKeyKind.None)
        {
            handle = field.Handle;
            binary = new GateNative.Key { Size = (uint)sizeof(GateNative.Key), Kind = (uint)key.Kind, A = key.A, B = key.B };
            return true;
        }
        var text = field.RefOf(key);
        if (Keys.TryGetValue(text, out var cached))
        {
            (handle, binary) = cached;
            return true;
        }
        var rc = b.Resolve(text, out var info, out var k, out var reason);
        if (rc != GateNative.Ok || info == null)
            return (why = reason.Length > 0 ? reason : $"gate:unmapped: {text} is not a field of this Kiln (rc {rc})") == null;
        field.Handle = info.Handle;
        field.Info = info;
        field.Generation = Generation;
        handle = info.Handle;
        binary = k.Size == 0 ? new GateNative.Key { Size = (uint)sizeof(GateNative.Key), Kind = (uint)key.Kind, A = key.A, B = key.B } : k;
        // an item by its saved record (GateKey.ItemRecord) is the item that carries it now: another entity once its player
        // left and came back, so it is looked up at every use (review of G8p)
        if (key.Text != null && key.Kind != GateKeyKind.Item) Keys.TryAdd(text, (handle, binary));
        return true;
    }

    /// <summary>A field's value for one key, as mods see it (every mod's writes and holds included). On the field's world thread:
    /// live; elsewhere: the last turn's published value.</summary>
    /// <exception cref="KilnUnavailableException">No such field or key here, or the value cannot be read now (the reason says).</exception>
    [AnyThread]
    public static T Read<T>(GateField<T> field, GateKey key)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (typeof(T) == typeof(string)) return (T)(object)ReadJson(field.RefOf(key));
        if (!Bind(field, key, out var handle, out var binary, out var why)) throw new KilnUnavailableException("kiln.gate", why);
        var rc = Backend!.Read(Owner, handle, binary, out var v);
        if (rc != GateNative.Ok) throw new KilnUnavailableException("kiln.gate", $"{field.RefOf(key)} cannot be read now (rc {rc})");
        return GateValues.From<T>(v);
    }

    /// <summary>Any field by its ref (<c>inventoryState[h:...].slots</c>), as JSON: lists, ids and enums by name.</summary>
    /// <exception cref="KilnUnavailableException">No such field or key here, or not readable now.</exception>
    [AnyThread]
    public static string ReadJson(string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        var b = Backend ?? throw new KilnUnavailableException("kiln.gate", Unavailable);
        var rc = b.ReadJson(Owner, reference, out var json);
        if (rc != GateNative.Ok) throw new KilnUnavailableException("kiln.gate", $"{reference} cannot be read now (rc {rc})");
        return json;
    }

    /// <summary>One write of one field, at the Gate's next turn of the field's world, owned by the calling mod. Relative ops
    /// (<see cref="GateOp.Add"/>, <see cref="GateOp.Mul"/>) compute on the value at that turn. A string value is JSON (an enum's
    /// name as <c>"\"rain\""</c>, a list op).</summary>
    /// <returns>Refused at once (a malformed write, no mod calling, a queue bound), or queued: its result comes after the turn.</returns>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GateTicket Write<T>(GateField<T> field, GateKey key, T value, GateOp op = GateOp.Set, GateRemoval removal = GateRemoval.Default,
        string? source = null) => WriteIn(OwnerFor("Gate.Write", Assembly.GetCallingAssembly()), field, key, value, op, removal, source, 0);

    internal static GateTicket WriteIn<T>(ulong owner, GateField<T> field, GateKey key, T value, GateOp op, GateRemoval removal, string? source, ulong txn)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (owner == 0) return new GateTicket(0, "gate:revoked: a write needs a mod (it is called outside mod code)");
        string? reference = null;
        if (!Bind(field, key, out var handle, out var binary, out var why))
        {
            if (txn == 0) return new GateTicket(0, why);
            reference = field.RefOf(key);  // native admission must see this member even when resolution fails
        }
        var json = value is string s ? s : null;
        var unsignedInt32 = op == GateOp.Set && GateFieldSchema.IsUnsignedInt32(field.Registry, field.Name);
        var v = json == null ? GateValues.To(value, unsignedInt32) : default;
        var args = new GateWriteArgs(GateNative.Once, handle, (uint)op, reference, binary, v, json, (uint)removal, 0, txn, source ?? field.ToString());
        return Queue(owner, args);
    }

    private static GateTicket Queue(ulong owner, in GateWriteArgs args)
    {
        var b = Backend;
        if (b == null) return new GateTicket(0, Unavailable);
        GateNotices.Watch(owner);
        var rc = b.Write(owner, args, out var ticket);
        if (rc == GateNative.Ok && ticket != 0) return new GateTicket(ticket, null);
        // a write into a transaction: KILN_ERR_BUFFER_TOO_SMALL is the transaction's bound, NOT_FOUND a transaction not open
        return new GateTicket(0, args.Txn != 0 ? TxnRefusal(rc) : Refusal("write", rc));
    }

    // kiln_gate.h: KILN_ERR_BUFFER_TOO_SMALL is "a queue, hold or transaction bound"; each call site says which one it hit
    private static string Refusal(string what, int rc) => rc switch
    {
        5 => $"gate:queue_full: the Gate's queue for this world is full; the {what} was not queued",
        6 => $"gate:revoked: the mod's owner is gone; the {what} was not queued",
        _ => $"gate:refused: the {what} was refused (rc {rc})",
    };

    // review of G2 (the review of G1a): a transaction holds at most one turn's bound of a mod's writes (4,096), and a mod has at
    // most 64 open; past either kiln.gate answers KILN_ERR_BUFFER_TOO_SMALL, which is the transaction's bound, not the queue's
    internal const int TxnsOpenMax = 64;

    private static string TxnRefusal(int rc) => rc switch
    {
        5 => "gate:txn: a transaction holds at most 4,096 writes (one turn's bound for a mod); the write was not added",
        2 => "gate:txn: the transaction is not open (committed, aborted, or not this mod's); the write was not added",
        6 => "gate:revoked: the mod's owner is gone; the write was not added",
        _ => $"gate:txn: the write was not added to the transaction (rc {rc})",
    };

    /// <summary>Holds one field of one key: <see cref="GateHoldKind.Pin"/> at <paramref name="value"/>, <see cref="GateHoldKind.Min"/>
    /// or <see cref="GateHoldKind.Max"/> at it, or <see cref="GateHoldKind.Range"/> between it and <paramref name="max"/>. The Gate
    /// re-applies it at the field's cadence until released. One hold per mod per field and key: a second replaces the first.
    /// A field the game acts on inside one step (health) is restored after the step: a min hold does not prevent death.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GateHold Hold<T>(GateField<T> field, GateKey key, GateHoldKind kind, T value, T? max = default,
        GateRemoval removal = GateRemoval.Default, GateCadence cadence = default) =>
        HoldAs(OwnerFor("Gate.Hold", Assembly.GetCallingAssembly()), field, key, kind, value, max, removal, cadence);

    /// <summary>Holds one number of one key between <paramref name="min"/> and <paramref name="max"/>, both included: a
    /// <see cref="GateHoldKind.Range"/> hold as <see cref="Hold"/> makes it, with both ends asked for (there a number's
    /// <c>max</c> left out is 0). A max below the min is refused (<c>gate:range</c>). Since 1.0.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GateHold HoldRange<T>(GateField<T> field, GateKey key, T min, T max, GateRemoval removal = GateRemoval.Default,
        GateCadence cadence = default) =>
        HoldAs(OwnerFor("Gate.HoldRange", Assembly.GetCallingAssembly()), field, key, GateHoldKind.Range, min, max, removal, cadence);

    private static GateHold HoldAs<T>(ulong owner, GateField<T> field, GateKey key, GateHoldKind kind, T value, T? max,
        GateRemoval removal, GateCadence cadence)
    {
        ArgumentNullException.ThrowIfNull(field);
        // what was asked stays readable from the hold, whatever becomes of it (a non-enum text field is not held: it has no value)
        var unsignedInt32 = GateFieldSchema.IsUnsignedInt32(field.Registry, field.Name);
        var enumValues = typeof(T) == typeof(string) ? GateFieldSchema.EnumValues(field.Registry, field.Name) : null;
        var number = typeof(T) != typeof(string);
        GateHold Made(ulong handle, ulong ticket, string? reason, ulong maker = 0, GateNative.Value loVal = default, GateNative.Value hiVal = default) => new(handle, ticket, reason, maker)
        {
            Field = field.ToString(), Key = key, Kind = kind,
            Value = number ? GateValues.Public(GateValues.To(value, unsignedInt32)) : loVal.Type != 0 ? GateValues.Public(loVal) : default,
            Max = number && kind == GateHoldKind.Range ? GateValues.Public(GateValues.To(max!, unsignedInt32)) : hiVal.Type != 0 ? GateValues.Public(hiVal) : default,
        };
        if (owner == 0) return Made(0, 0, "gate:revoked: a hold needs a mod (it is called outside mod code)");
        if (!Bind(field, key, out var handle, out var binary, out var why)) return Made(0, 0, why);
        if (field.Info is { } info && (info.Flags & GateNative.FLayered) != 0)
            return Made(0, 0, $"gate:use_a_layer: {field} is a definitions field; a registry edit already is a layer that stays");
        GateNative.Value lo, hi, askedVal = default, askedMax = default;
        if (typeof(T) == typeof(string))
        {
            if (enumValues == null)
                return Made(0, 0, $"gate:range: {field}: a hold takes a number or true/false (a field read as JSON is written, not held)");
            if (!GateValues.TryParseEnum(enumValues, value as string, out var loIdx))
                return Made(0, 0, $"gate:range: {field}: unknown value \"{value}\" (one of: {string.Join(", ", enumValues)})");
            askedVal = lo = GateValues.To(loIdx);
            if (kind == GateHoldKind.Range)
            {
                if (!GateValues.TryParseEnum(enumValues, max as string, out var hiIdx))
                    return Made(0, 0, $"gate:range: {field}: unknown value \"{max}\" (one of: {string.Join(", ", enumValues)})");
                askedMax = hi = GateValues.To(hiIdx);
            }
            else hi = lo;
            if (kind == GateHoldKind.Max) lo = default;
        }
        else
        {
            lo = GateValues.To(value, unsignedInt32);
            hi = kind == GateHoldKind.Range ? GateValues.To(max!, unsignedInt32) : lo;
            if (kind == GateHoldKind.Max) lo = default;
        }
        var b = Backend!;
        GateNotices.Watch(owner);
        var rc = b.Hold(owner, new GateHoldArgs((uint)kind, handle, (uint)removal, null, binary, lo, hi, (uint)cadence, 0, field.ToString()), out var h, out var t);
        if (rc == GateNative.Ok && h != 0) return Made(h, t, null, owner, askedVal, askedMax);
        // a hold the core refuses has a ticket that says why already (gate:unproven, gate:read_only, gate:hold_limit, ...);
        // without one (the world's queue is full, the owner is gone) the return code is all there is
        if (t != 0 && PollResult(t) is { Outcome: GateOutcome.Refused, Reason.Length: > 0 } refused) return Made(0, 0, refused.Reason, 0, askedVal, askedMax);
        return Made(0, 0, Refusal("hold", rc), 0, askedVal, askedMax);
    }

    internal static bool ReleaseHold(ulong maker, ulong handle, GateRemoval removal) =>
        Backend?.Release(MakerOr(maker), handle, (uint)removal) == GateNative.Ok;

    // KILN_ERR_NOT_FOUND: the Gate holds it no more; KILN_ERR_REVOKED: its mod is gone, and the hold goes with it
    internal static bool HoldOver(ulong maker, ulong handle) => Backend?.HoldStatus(maker, handle) is 2 or 6;

    /// <summary>An action at the Gate's next turn: a call into the game's own code (give, take, damage, spawn, teleport, ...).</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GateTicket Act(GateAction action) => ActAs(OwnerFor("Gate.Act", Assembly.GetCallingAssembly()), action);

    internal static GateTicket ActAs(ulong owner, GateAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (owner == 0) return new GateTicket(0, "gate:revoked: an action needs a mod (it is called outside mod code)");
        return Queue(owner, new GateWriteArgs(GateNative.Action, 0, 0, action.Ref, default, default, action.Arguments, 0, 0, 0, action.Ref));
    }

    /// <summary>Several writes in one turn, all or nothing.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GateTransaction Begin()
    {
        var owner = OwnerFor("Gate.Begin", Assembly.GetCallingAssembly());
        var b = Backend;
        if (b == null) return new GateTransaction(0, Unavailable);
        if (owner == 0) return new GateTransaction(0, "gate:revoked: a transaction needs a mod");
        var rc = b.TxnBegin(owner, out var txn);
        if (rc == GateNative.Ok && txn != 0) return new GateTransaction(txn, null, owner);
        return new GateTransaction(0, rc == 5
            ? $"gate:txn: the mod has {TxnsOpenMax} transactions open (the bound); commit or abort one first"
            : Refusal("transaction", rc));
    }

    internal static GateTicket CommitTxn(ulong owner, ulong txn, out bool queueFull)
    {
        queueFull = false;
        var b = Backend;
        if (b == null) return new GateTicket(0, Unavailable);
        var rc = b.TxnCommit(owner, txn, out var ticket);
        queueFull = rc == 5;
        return rc == GateNative.Ok && ticket != 0 ? new GateTicket(ticket, null) : new GateTicket(0, Refusal("transaction", rc));
    }

    internal static void AbortTxn(ulong owner, ulong txn) => Backend?.TxnAbort(owner, txn);

    /// <summary>A read lease on one world's live per-frame state (positions, velocities, poses), with no copies. On that world's
    /// thread only; dispose it before the callback ends.</summary>
    /// <exception cref="KilnUnavailableException">Not on the world's thread, or no such world now.</exception>
    [TickThreadOnly]
    public static GateFrame Frame(WorldKind world = WorldKind.Server)
    {
        var b = Backend ?? throw new KilnUnavailableException("kiln.gate", Unavailable);
        return new GateFrame(b, Owner, (uint)world);
    }

    /// <summary>The Gate's report (owners, holds, journals, refusals, the turn's cost) as JSON.</summary>
    [AnyThread]
    public static GateReport Report()
    {
        var b = Backend;
        if (b == null) return new GateReport("{}");
        return new GateReport(b.ReportJson(out var json) == GateNative.Ok ? json : "{}");
    }

    /// <summary>One field's journal for one key (its value before the first mod's write, Kiln's last value, the mods that wrote or
    /// hold it, the game's own changes since), as JSON. Only a field a mod wrote or holds has one.</summary>
    [AnyThread]
    public static string Journal<T>(GateField<T> field, GateKey key)
    {
        ArgumentNullException.ThrowIfNull(field);
        var b = Backend;
        if (b == null) return "{}";
        return b.JournalJson(field.RefOf(key), out var json) == GateNative.Ok ? json : "{}";
    }

    internal static GateResult PollResult(ulong ticket)
    {
        var b = Backend;
        if (b == null) return new GateResult(GateOutcome.Refused, ticket, 0, default, default, Unavailable);
        return b.Result(ticket, out var r) == GateNative.Ok && r != null ? Shown(r) : new GateResult(GateOutcome.Queued, ticket, 0, default, default, "");
    }

    internal static GateResult FromNative(GateNative.Result* r) =>
        Shown(new((GateOutcome)r->Outcome, r->Ticket, r->Step, GateValues.Public(r->Before), GateValues.Public(r->After), GateNative.Text(r->Reason, 160))
        {
            SameTurn = (r->Flags & GateNative.ResultSameTurn) != 0,
        });

    // review of G2 (the review of G1a): UNCERTAIN is a PENDING write whose binder never answered within the results' keep time
    // (10 minutes): whether it happened is not known. Its result says so, also from a core or fake that gave no text.
    internal const string NeverAnswered = "gate:no_binder: the binder never answered: whether the write happened is not known";

    internal static GateResult Shown(GateResult r) =>
        r.Outcome == GateOutcome.Uncertain && !r.Reason.StartsWith("gate:", StringComparison.Ordinal) ? r with { Reason = NeverAnswered } : r;
}

/// <summary>A read lease on a world's live state: component bytes straight from game memory, no copies, valid until disposed
/// (before the callback that opened it ends). Counted against the mod's frame-read budget.</summary>
public unsafe ref struct GateFrame
{
    private readonly IGateBackend _backend;
    private GateNative.Frame _frame;
    private bool _open;

    internal GateFrame(IGateBackend backend, ulong owner, uint worldKind)
    {
        _backend = backend;
        _frame = new GateNative.Frame { Size = (uint)sizeof(GateNative.Frame), WorldKind = worldKind };
        int rc;
        fixed (GateNative.Frame* f = &_frame) rc = backend.FrameOpen(owner, worldKind, f);
        if (rc != GateNative.Ok)
            throw new KilnUnavailableException("kiln.gate", rc == 4 /* KILN_ERR_WRONG_THREAD */
                ? "gate:wrong_thread: a frame lease is opened on the world's thread" : $"no frame lease now (rc {rc})");
        _open = true;
    }

    /// <summary>The step the lease reads.</summary>
    public readonly ulong Step => _frame.Step;

    /// <summary>The mod's frame-read budget left in this step.</summary>
    public readonly uint ReadsLeft => _frame.ReadsLeft;

    /// <summary>One component of one entity, as its bytes in game memory (empty: the entity has none, or the budget refused).</summary>
    /// <param name="entity">The entity.</param>
    /// <param name="componentHash">kiln.world's hash of the component's name (Kiln.Game's generated structs name it).</param>
    public ReadOnlySpan<byte> Component(EntityId entity, uint componentHash)
    {
        if (!_open) return default;
        int rc;
        void* data;
        uint size;
        fixed (GateNative.Frame* f = &_frame) rc = _backend.FrameComponent(f, entity.Value, componentHash, out data, out size);
        return rc == GateNative.Ok && data != null ? new ReadOnlySpan<byte>(data, checked((int)size)) : default;
    }

    /// <summary>One component as its struct (Kiln.Game's generated layout), by reference into game memory: no copy.</summary>
    /// <exception cref="KilnUnavailableException">The entity has no such component, or it is smaller than <typeparamref name="T"/>.</exception>
    public ref readonly T Read<T>(EntityId entity, uint componentHash) where T : unmanaged
    {
        var bytes = Component(entity, componentHash);
        if (bytes.Length < sizeof(T)) throw new KilnUnavailableException("kiln.gate", $"entity {entity} has no component {componentHash:x8} of {sizeof(T)} bytes");
        return ref MemoryMarshal.AsRef<T>(bytes);
    }

    /// <summary>Ends the lease.</summary>
    public void Dispose()
    {
        if (!_open) return;
        _open = false;
        fixed (GateNative.Frame* f = &_frame) _backend.FrameClose(f);
    }
}

/// <summary>The Advanced tier (the Native tier, docs/kiln/modding/tiers.md): game memory by game path, symbol or address,
/// owned, journaled and reverted like every Gate write. Prefer a registry field: a raw place that is a Kiln field's memory is
/// that field (refused <c>gate:raw_covered</c> when it cannot be written that way).</summary>
public static class GateRaw
{
    /// <summary>Reads <paramref name="into"/>.Length bytes at the place (SEH-guarded; never journaled).</summary>
    /// <returns>False: unreadable, or outside game memory (<c>gate:raw_unsafe</c>).</returns>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Read(GateRawRef place, Span<byte> into)
    {
        var owner = Gate.OwnerFor("GateRaw.Read", Assembly.GetCallingAssembly());
        var b = Gate.Backend;
        return b != null && b.RawRead(owner, place.Text, 0, into) == GateNative.Ok;
    }

    /// <summary>Writes the bytes at the place at the Gate's next turn (reverted when the mod goes, unless kept).</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GateTicket Write(GateRawRef place, ReadOnlySpan<byte> bytes, GateRemoval removal = GateRemoval.Default) =>
        Raw(Gate.OwnerFor("GateRaw.Write", Assembly.GetCallingAssembly()), GateNative.RawWrite, place, bytes, removal);

    /// <summary>Patches code at the place now (restored when the mod goes).</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GateTicket Patch(GateRawRef place, ReadOnlySpan<byte> bytes) =>
        Raw(Gate.OwnerFor("GateRaw.Patch", Assembly.GetCallingAssembly()), GateNative.RawPatch, place, bytes, GateRemoval.Revert);

    private static GateTicket Raw(ulong owner, uint kind, GateRawRef place, ReadOnlySpan<byte> bytes, GateRemoval removal)
    {
        var b = Gate.Backend;
        if (b == null) return new GateTicket(0, "gate:no_binder: kiln.gate is not in this Kiln");
        if (owner == 0) return new GateTicket(0, "gate:revoked: a raw write needs a mod");
        if (bytes.Length == 0) return new GateTicket(0, "gate:range: no bytes to write");
        var v = new GateNative.Value { Type = GateNative.CvInt };
        var first = new byte[8];
        bytes[..Math.Min(8, bytes.Length)].CopyTo(first);
        v.I = BitConverter.ToInt64(first);
        var hex = bytes.Length > 8 ? Convert.ToHexString(bytes) : null;
        GateNotices.Watch(owner);
        var rc = b.Write(owner, new GateWriteArgs(kind, 0, 0, "raw[" + place.Text + "]", default, v, hex, (uint)removal, 0, 0, place.ToString()), out var t);
        return rc == GateNative.Ok && t != 0 ? new GateTicket(t, null) : new GateTicket(0, $"gate:refused: the raw write was refused (rc {rc})");
    }
}

// Tickets' results as notices (kiln.gate subscribe, per owner, on the world's thread in Pre): GateTicket.Result's tasks.
internal static unsafe class GateNotices
{
    private static readonly ConcurrentDictionary<ulong, TaskCompletionSource<GateResult>> Waiting = new();
    private static readonly ConcurrentDictionary<ulong, bool> Owners = new();

    internal static void Reset()
    {
        Waiting.Clear();
        Owners.Clear();
    }

    // the owner's notices, asked for once (false: polled)
    internal static void Watch(ulong owner)
    {
        if (owner == 0 || Owners.ContainsKey(owner)) return;
        Owners[owner] = Gate.Backend?.Subscribe(owner) == true;
    }

    internal static Task<GateResult> Await(ulong ticket)
    {
        var tcs = Waiting.GetOrAdd(ticket, _ => new TaskCompletionSource<GateResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        // a result already there (polled, or no notices for this owner)
        var r = Gate.PollResult(ticket);
        if (r.Outcome is not (GateOutcome.Queued or GateOutcome.Pending)) Deliver(r);
        return tcs.Task;
    }

    internal static void Deliver(GateResult r)
    {
        if (r.Outcome is GateOutcome.Queued or GateOutcome.Pending) return;
        if (Waiting.TryRemove(r.Ticket, out var tcs)) tcs.TrySetResult(Gate.Shown(r));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnNotice(GateNative.Result* r, GateNative.Str reference, void* user)
    {
        try
        {
            if (r != null) Deliver(Gate.FromNative(r));
        }
        catch (Exception)
        {
            // never throw into the native turn
        }
    }
}
