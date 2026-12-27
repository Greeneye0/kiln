// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A server-world entity incarnation captured for an attachment.</summary>
public readonly struct AttachmentEntity
{
    internal readonly AttachmentNative.Key Key;
    internal AttachmentEntity(AttachmentNative.Key key) => Key = key;

    /// <summary>The entity's ID.</summary>
    public EntityId Id => new(Key.Entity);

    /// <summary>The world session in which this entity was captured.</summary>
    public ulong World => Key.World;
}

/// <summary>The parent frame in which an attachment's offset is applied.</summary>
public readonly struct AttachmentTarget
{
    // KilnAttachmentRequest.target values from kiln_attachments.h.
    internal const uint RootKind = 1;
    internal const uint PointKind = 2;
    internal readonly uint Kind;
    internal readonly uint Slot;

    private AttachmentTarget(uint kind, uint slot) => (Kind, Slot) = (kind, slot);

    /// <summary>The body's root frame. The child inherits the parent's scale.</summary>
    public static AttachmentTarget Root => new(RootKind, 0);

    /// <summary>A numbered server animation slot. Requires an initialized slot and keeps the child at unit scale.</summary>
    public static AttachmentTarget Point(byte slot) => new(PointKind, slot);
}

/// <summary>A position in metres and a unit quaternion in the selected parent frame.</summary>
/// <param name="Position">Position relative to the selected frame, in metres.</param>
/// <param name="Orientation">Unit quaternion relative to the selected frame.</param>
public readonly record struct AttachmentOffset(Vector3 Position, Quaternion Orientation);

/// <summary>An attachment's requested endpoints, frame, and local offset.</summary>
/// <param name="Parent">The captured entity that carries the child.</param>
/// <param name="Child">The captured entity to carry.</param>
/// <param name="Target">The root or animated slot on the parent that supplies the frame.</param>
/// <param name="Offset">The child's position and orientation in that frame.</param>
/// <param name="InheritScale">Whether the child follows the parent's scale. A root requires true and an animated slot requires false.</param>
public readonly record struct AttachmentRelation(
    AttachmentEntity Parent, AttachmentEntity Child, AttachmentTarget Target, AttachmentOffset Offset, bool InheritScale)
{
    /// <summary>Optional start on each screen for a root attachment. Null sits at once. A server point always sits at once.
    /// Read back from the handle's current relation. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public AttachmentEase? EaseIn { get; init; }
}

/// <summary>The current phase of the attachment.</summary>
public enum AttachmentStatus
{
    /// <summary>The requested operation was refused.</summary>
    Refused = 0,

    /// <summary>The request is waiting for confirmation from the engine.</summary>
    Pending = 1,

    /// <summary>The engine confirmed this relation.</summary>
    Active = 2,

    /// <summary>Teardown has begun and its completion is pending.</summary>
    Ending = 3,

    /// <summary>This relation reached a terminal state.</summary>
    Ended = 4,
}

/// <summary>Why an attachment change was refused or ended.</summary>
public enum AttachmentReason
{
    /// <summary>No refusal or teardown reason has been recorded.</summary>
    None = 0,

    /// <summary>The owning mod requested a voluntary end.</summary>
    Voluntary = 1,

    /// <summary>The engine confirmed a new relation in place of this one.</summary>
    Replaced = 2,

    /// <summary>The captured parent entity is gone.</summary>
    ParentGone = 3,

    /// <summary>The captured child entity is gone.</summary>
    ChildGone = 4,

    /// <summary>The parent actor died.</summary>
    ParentDied = 5,

    /// <summary>The child actor died.</summary>
    ChildDied = 6,

    /// <summary>A player endpoint's captured connection ended or changed.</summary>
    Disconnected = 7,

    /// <summary>The relation's owning mod unloaded. Also the refusal of a late call: code of a mod that already unloaded (its
    /// own thread, a timer or an await) attaches, updates and ends nothing.</summary>
    OwnerUnloaded = 8,

    /// <summary>The server world that owned the relation ended.</summary>
    WorldEnded = 9,

    /// <summary>A required attachment capability or a verified read became unavailable.</summary>
    CapabilityLost = 10,

    /// <summary>The engine's current attachment state conflicts with the requested or tracked relation.</summary>
    EngineConflict = 11,

    /// <summary>An attachment watcher refused the proposal.</summary>
    Vetoed = 12,

    /// <summary>A relation is already changing.</summary>
    Busy = 13,

    /// <summary>The captured endpoint or relation handle no longer matches the current relation.</summary>
    Stale = 14,

    /// <summary>The proposed parent would make an attachment cycle.</summary>
    Cycle = 15,

    /// <summary>Required rider protection or recovery could not be established.</summary>
    GuardUnavailable = 16,

    /// <summary>The requested animated point is unavailable for these endpoints.</summary>
    PointUnavailable = 17,

    /// <summary>The endpoints, target frame or requested transform are invalid.</summary>
    Invalid = 18,

    /// <summary>The caller lacks authority over the relation or its owner has unloaded.</summary>
    NotOwner = 19,

    /// <summary>The endpoints do not belong to the same current server world.</summary>
    WorldMismatch = 20,

    /// <summary>Mandatory teardown was requested for this relation.</summary>
    Forced = 21,
}

/// <summary>The observed or proposed phase of a particular relation.</summary>
/// <param name="Id">The process-local relation identifier, or zero when no relation was issued.</param>
/// <param name="Status">The proposal's or relation's current phase.</param>
/// <param name="Reason">The reason for refusal, teardown or replacement, when known.</param>
/// <param name="Relation">The proposed or observed endpoints and transform, when known.</param>
public readonly record struct AttachmentSnapshot(ulong Id, AttachmentStatus Status, AttachmentReason Reason, AttachmentRelation Relation);

/// <summary>A stage in the ordered stream of attachment notices.</summary>
public enum AttachmentPhase
{
    /// <summary>A voluntary end or replacement is proposed. A watcher can veto it.</summary>
    BeforeEnd = 1,

    /// <summary>An attach or replacement is proposed. A watcher can veto it.</summary>
    BeforeAttach = 2,

    /// <summary>The engine confirmed a newly attached relation.</summary>
    Attached = 3,

    /// <summary>The engine confirmed an update to the existing relation.</summary>
    Updated = 4,

    /// <summary>The relation ended. This notification cannot be vetoed.</summary>
    FinalEnd = 5,
}

/// <summary>An attachment proposal or confirmed result, identified by the relation ID.</summary>
/// <param name="Phase">The stage of the attachment change being reported.</param>
/// <param name="Snapshot">The proposed or confirmed relation at that stage.</param>
public readonly record struct AttachmentNotice(AttachmentPhase Phase, AttachmentSnapshot Snapshot);

/// <summary>The result of proposing an attachment. An accepted proposal still needs confirmation.</summary>
/// <param name="Handle">The owned handle for an accepted proposal, or null when the proposal was refused.</param>
/// <param name="Snapshot">The pending proposal or the reason for refusal.</param>
public sealed record AttachmentStart(AttachmentHandle? Handle, AttachmentSnapshot Snapshot) : IKilnResult
{
    /// <summary>Whether the attachment proposal was accepted.</summary>
    public bool Ok => Handle is not null;

    /// <summary>Why Kiln refused this proposal.</summary>
    public string? Reason => Ok ? null : Snapshot.Reason.ToString();
}

/// <summary>A mod's authority over one relation. Reparenting issues a new handle.</summary>
[ServerOnly]
public sealed class AttachmentHandle
{
    internal AttachmentHandle(ulong owner, ulong id) => (Owner, Id) = (owner, id);
    internal ulong Owner { get; }
    internal AttachmentEase? EaseIn { get; init; }
    internal AttachmentArrival Report;
    internal AttachmentSnapshot WithEase(AttachmentSnapshot snapshot) => EaseIn is null || snapshot.Id != Id
        ? snapshot : snapshot with { Relation = snapshot.Relation with { EaseIn = EaseIn } };

    /// <summary>The child player's own screen, as last reported to the server. Unavailable for a child without a screen.
    /// None after the attachment ends or a late call. Like Current, requires the owning mod on the tick thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    [TickThreadOnly]
    public AttachmentArrival Arrival => Current.Status is AttachmentStatus.Pending or AttachmentStatus.Active ? Report : default;

    /// <summary>The unique, process-local ID of this relation.</summary>
    public ulong Id { get; }

    /// <summary>The latest verified state of this relation. Refused with <see cref="AttachmentReason.OwnerUnloaded"/> for a late
    /// call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it; a boot-time
    /// author's code after its OnBoot).</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from a live mod's code (Kiln's own call), as
    /// before 1.0; so also the retired instance's own call (the mod's code that Kiln runs as it unloads, after its OnUnload):
    /// "requires a live Kiln mod context".</exception>
    [TickThreadOnly]
    public AttachmentSnapshot Current => Attachments.HandleOperation(this, null, end: false);

    /// <summary>Proposes a change to the local offset. Check Current or watch for confirmation. A late call (code of a mod that
    /// already unloaded: its own thread, a timer or an await that resumed after it) changes nothing and is refused with
    /// <see cref="AttachmentReason.OwnerUnloaded"/>.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from a live mod's code (Kiln's own call), as
    /// before 1.0; so also the retired instance's own call (the mod's code that Kiln runs as it unloads, after its OnUnload):
    /// "requires a live Kiln mod context".</exception>
    [TickThreadOnly]
    public AttachmentSnapshot Update(AttachmentOffset offset) => Attachments.HandleOperation(this, offset, end: false);

    /// <summary>Requests a voluntary end. A watch can veto it. A player leaves in place without a ground check. A late call
    /// (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it) ends nothing (Kiln
    /// ended the mod's relations when it unloaded) and is refused with <see cref="AttachmentReason.OwnerUnloaded"/>.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from a live mod's code (Kiln's own call), as
    /// before 1.0; so also the retired instance's own call (the mod's code that Kiln runs as it unloads, after its OnUnload):
    /// "requires a live Kiln mod context".</exception>
    [TickThreadOnly]
    public AttachmentSnapshot End() => Attachments.HandleOperation(this, null, end: true);

    internal AttachmentSnapshot ForceEnd() => Attachments.ForceEnd(this);

    // The ride's exits (0.2.0-dev.33.28): 0 as End, 1 safe fall, 2 let go (KILN_ATTACH_EXIT_*).
    internal AttachmentSnapshot EndAs(uint exit) => Attachments.EndAs(this, exit);
}

/// <summary>Server-world attachments with generation checks and mod ownership.</summary>
[ServerOnly]
public static unsafe class Attachments
{
    // Kiln.Gameplay owns the existing riders channel. Only an explicitly eased relation uses it.
    internal static Action<AttachmentHandle, AttachmentRelation>? BeginArrival;
    internal static Func<EntityId, AttachmentArrival>? ReadArrival;

    /// <summary>How far this screen has drawn a child into its seat, including other players and plain root attachments.
    /// None for an unknown child or a late call. Unavailable without the client service. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    [ClientOnly, AnyThread]
    public static AttachmentArrival ScreenArrival(EntityId child) =>
        child.IsNone || !ModContext.TryCaller("Attachments.ScreenArrival", out _) ? default :
        ReadArrival?.Invoke(child) ?? AttachmentArrival.Unavailable;

    /// <summary>Whether the root attachment program is available in the current world.</summary>
    [AnyThread]
    public static bool RootAvailable => Capabilities.Is("attachments.root");

    /// <summary>Captures this entity's world and generation. Returns null when the entity cannot be captured. A late call
    /// (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it; a boot-time author's
    /// code after its OnBoot) captures nothing and returns null.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from a live mod's code (Kiln's own call), as
    /// before 1.0; so also the retired instance's own call (the mod's code that Kiln runs as it unloads, after its OnUnload):
    /// "requires a live Kiln mod context".</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static AttachmentEntity? Capture(EntityRef entity)
    {
        if (LiveCaller("Attachments.Capture", nameof(Capture)) is not { } owner) return null;
        var table = AttachmentNative.T;
        if (table == null || entity.IsNone || (entity.HasSerial && !entity.IsAlive)) return null;
        AttachmentNative.Key key = default;
        return table->Open(owner.Owner, entity.Id.Value, &key) == 0 ? new AttachmentEntity(key) : null;
    }

    /// <summary>Proposes a relation or replaces this mod's current relation for the child. Root requires explicit
    /// acceptance of scale inheritance. A player child also requires Kiln's rider safety and recovery. A late call (code of
    /// a mod that already unloaded: its own thread, a timer or an await that resumed after it; a boot-time author's code
    /// after its OnBoot) attaches nothing and is refused with <see cref="AttachmentReason.OwnerUnloaded"/>.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from a live mod's code (Kiln's own call), as
    /// before 1.0; so also the retired instance's own call (the mod's code that Kiln runs as it unloads, after its OnUnload):
    /// "requires a live Kiln mod context".</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static AttachmentStart Attach(AttachmentRelation relation)
    {
        if (LiveCaller("Attachments.Attach", nameof(Attach)) is not { } owner) return new(null, Refused(AttachmentReason.OwnerUnloaded));
        var table = AttachmentNative.T;
        if (table == null) return new(null, Refused(AttachmentReason.CapabilityLost));

        if (relation.EaseIn is { Valid: false }) return new(null, Refused(AttachmentReason.Invalid));
        var request = AttachmentNative.Request.From(relation);
        var state = AttachmentNative.Empty();
        if (table->Attach(owner.Owner, &request, &state) != 0) return new(null, Refused(AttachmentReason.CapabilityLost));
        var snapshot = state.Public();
        if (state.Handle == 0) return new(null, snapshot);
        var handle = new AttachmentHandle(owner.Owner, state.Handle) { EaseIn = relation.EaseIn };
        if (relation.EaseIn is not null)
        {
            handle.Report = AttachmentArrival.Unavailable;
            if (relation.Target.Kind == AttachmentTarget.RootKind) BeginArrival?.Invoke(handle, relation);
        }
        return new(handle, handle.WithEase(snapshot));
    }

    /// <summary>Watches attachment changes until disposed or this mod unloads. Return false to veto BeforeEnd or
    /// BeforeAttach. Later notices report completed changes and ignore the callback's return value. A late call (code of a
    /// mod that already unloaded: its own thread, a timer or an await that resumed after it; a boot-time author's code after
    /// its OnBoot) watches nothing: the watch it answers never calls, and disposing it does nothing (since 1.0).</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from a live mod's code (Kiln's own call), as
    /// before 1.0; so also the retired instance's own call (the mod's code that Kiln runs as it unloads, after its OnUnload):
    /// "requires a live Kiln mod context".</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static IDisposable Watch(Func<AttachmentNotice, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (LiveCaller("Attachments.Watch", nameof(Watch)) is not { } owner) return NoWatch.Instance;
        var table = AttachmentNative.T;
        if (table == null) throw new KilnUnavailableException(AttachmentNative.Service, "the native attachment service is absent");
        var token = Interlocked.Increment(ref _nextWatch);
        ulong handle = 0;
        if (table->Watch(owner.Owner, &Dispatch, token, &handle) != 0)
            throw new KilnUnavailableException(AttachmentNative.Service, "the native attachment service refused the watch");
        var watch = new WatchBinding(owner, callback, token, handle);
        Watches[token] = watch;
        return watch.Track() ? watch : NoWatch.Instance;  // went gone after the late check: taken back at once
    }

    internal static AttachmentSnapshot HandleOperation(AttachmentHandle handle, AttachmentOffset? offset, bool end)
    {
        var api = end ? "AttachmentHandle.End" : offset is null ? "AttachmentHandle.Current" : "AttachmentHandle.Update";
        if (LiveCaller(api, nameof(AttachmentHandle)) is not { } owner) return Refused(AttachmentReason.OwnerUnloaded);
        if (owner.Owner != handle.Owner) return Refused(AttachmentReason.NotOwner);
        if (offset == null && !end) return ExactReceipt(handle);
        var table = AttachmentNative.T;
        if (table == null) return Refused(AttachmentReason.CapabilityLost);

        var state = AttachmentNative.Empty();
        int rc;
        if (offset is { } value)
            rc = table->Update(owner.Owner, handle.Id, &value, &state);
        else
            rc = table->End(owner.Owner, handle.Id, &state);
        return rc == 0 ? handle.WithEase(state.Public()) : Refused(AttachmentReason.CapabilityLost);
    }

    // A core consumer can follow its existing exact receipt after its mod unloads. The native query decides what is retired.
    internal static AttachmentSnapshot ExactReceipt(AttachmentHandle handle)
    {
        Services.RequireTickThread(nameof(AttachmentHandle));
        var table = AttachmentNative.T;
        if (table == null || table->Query == null) return Refused(AttachmentReason.CapabilityLost);
        var state = AttachmentNative.Empty();
        return table->Query(handle.Owner, handle.Id, &state) == 0 ? handle.WithEase(state.Public()) : Refused(AttachmentReason.CapabilityLost);
    }

    internal static AttachmentSnapshot ForceEnd(AttachmentHandle handle)
    {
        if (LiveCaller("AttachmentHandle.ForceEnd", nameof(AttachmentHandle)) is not { } owner) return Refused(AttachmentReason.OwnerUnloaded);
        if (owner.Owner != handle.Owner) return Refused(AttachmentReason.NotOwner);
        var table = Services.Get<AttachmentNative.ForceTable>(AttachmentNative.Service, 1);
        if (table == null || table->ForceEnd == null) return Refused(AttachmentReason.CapabilityLost);
        var state = AttachmentNative.Empty();
        return table->ForceEnd(owner.Owner, handle.Id, &state) == 0 ? state.Public() : Refused(AttachmentReason.CapabilityLost);
    }

    // End in a chosen way (0.2.0-dev.33.28). Refused CapabilityLost where the table has no end_as; the relation then stays as it is.
    internal static AttachmentSnapshot EndAs(AttachmentHandle handle, uint exit)
    {
        if (LiveCaller("AttachmentHandle.End", nameof(AttachmentHandle)) is not { } owner) return Refused(AttachmentReason.OwnerUnloaded);
        if (owner.Owner != handle.Owner) return Refused(AttachmentReason.NotOwner);
        var table = Services.Get<AttachmentNative.EndAsTable>(AttachmentNative.Service, 1);
        if (table == null || table->EndAs == null) return Refused(AttachmentReason.CapabilityLost);
        var state = AttachmentNative.Empty();
        return table->EndAs(owner.Owner, handle.Id, exit, &state) == 0 ? state.Public() : Refused(AttachmentReason.CapabilityLost);
    }

    internal static bool CanForceEnd
    {
        get
        {
            var table = Services.Get<AttachmentNative.ForceTable>(AttachmentNative.Service, 1);
            return table != null && table->ForceEnd != null;
        }
    }

    private static AttachmentSnapshot Refused(AttachmentReason reason) => new(0, AttachmentStatus.Refused, reason, default);

    // null: a late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it; a
    // boot-time author's code after its OnBoot), logged once, before the tick check. The retired instance's own call (its code
    // that Kiln runs as it unloads) is not late here: it gets 33.23's tick check and "requires a live Kiln mod context" (1.0,
    // "the retired instance keeps its 33.23 throw everywhere").
    private static ModContext? LiveCaller(string api, string operation)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return null;
        Services.RequireTickThread(operation);
        return mod is { Alive: true, Owner: not 0 } owner ? owner :
            throw new InvalidOperationException($"{operation} requires a live Kiln mod context");
    }

    // A late Watch's answer: a watch of nothing.
    private sealed class NoWatch : IDisposable
    {
        internal static readonly NoWatch Instance = new();
        public void Dispose() { }
    }

    private static readonly ConcurrentDictionary<long, WatchBinding> Watches = new();
    private static long _nextWatch;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Dispatch(uint phase, AttachmentNative.State* state, long token)
    {
        if (!Watches.TryGetValue(token, out var watch)) return 1;
        var notice = new AttachmentNotice((AttachmentPhase)phase, state->Public());
        bool accepted = false;
        return ModInvoke.Run(watch.Owner, () => accepted = watch.Callback(notice), "attachment watch") && accepted ? (byte)1 : (byte)0;
    }

    private sealed class WatchBinding : IDisposable
    {
        internal WatchBinding(ModContext owner, Func<AttachmentNotice, bool> callback, long token, ulong handle)
        {
            (Owner, Callback, Token, Handle) = (owner, callback, token, handle);
        }

        // Ends with its mod's unload; false (removed at once) when the mod is already gone, whose Retiring never runs.
        internal bool Track()
        {
            if (Owner.TryOnRetiring(Remove)) return true;
            Remove();
            return false;
        }

        internal ModContext Owner { get; }
        internal Func<AttachmentNotice, bool> Callback { get; }
        private long Token { get; }
        private ulong Handle { get; }

        public void Dispose()
        {
            Services.RequireTickThread(nameof(Dispose));
            Remove();
        }

        private void Remove()
        {
            if (!Watches.TryRemove(Token, out _)) return;
            Owner.Retiring -= Remove;
            var table = AttachmentNative.T;
            if (table != null) table->Unwatch(Owner.Owner, Handle);
        }
    }
}

internal static unsafe class AttachmentNative
{
    internal const string Service = "kiln.attachments";
    internal static Table* T => Services.Get<Table>(Service, 1);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Key
    {
        public uint Entity, Generation;
        public ulong World, PlayerSession;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Request
    {
        public uint Size, Target, Flags, Point;
        public Key Parent, Child;
        public AttachmentOffset Offset;
        public uint Reserved;

        public static Request From(AttachmentRelation relation) => new()
        {
            Size = (uint)sizeof(Request),
            Target = relation.Target.Kind,
            Flags = relation.InheritScale ? 1u : 0u,
            Point = relation.Target.Slot,
            Parent = relation.Parent.Key,
            Child = relation.Child.Key,
            Offset = relation.Offset,
        };

        public AttachmentRelation Public() => new(new AttachmentEntity(Parent), new AttachmentEntity(Child),
            Target switch
            {
                AttachmentTarget.RootKind => AttachmentTarget.Root,
                AttachmentTarget.PointKind => AttachmentTarget.Point((byte)Point),
                _ => default,
            }, Offset, (Flags & 1) != 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct State
    {
        public uint Size, Status, Reason, Reserved;
        public ulong Handle, Owner;
        public Request Request;

        public AttachmentSnapshot Public() => new(Handle, (AttachmentStatus)Status, (AttachmentReason)Reason, Request.Public());
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, uint, Key*, int> Open;
        public delegate* unmanaged[Cdecl]<ulong, Request*, State*, int> Attach;
        public delegate* unmanaged[Cdecl]<ulong, ulong, AttachmentOffset*, State*, int> Update;
        public delegate* unmanaged[Cdecl]<ulong, ulong, State*, int> Query;
        public delegate* unmanaged[Cdecl]<ulong, ulong, State*, int> End;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<uint, State*, long, byte>, long, ulong*, int> Watch;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Unwatch;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ForceTable
    {
        public Table Prefix;
        public delegate* unmanaged[Cdecl]<ulong, ulong, State*, int> ForceEnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EndAsTable
    {
        public ForceTable Force;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, State*, int> EndAs;
    }

    internal static State Empty() => new() { Size = (uint)sizeof(State) };
}
