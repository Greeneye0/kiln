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
public readonly record struct AttachmentOffset(Vector3 Position, Quaternion Orientation);

/// <summary>An attachment's requested endpoints, frame, and local offset.</summary>
public readonly record struct AttachmentRelation(
    AttachmentEntity Parent, AttachmentEntity Child, AttachmentTarget Target, AttachmentOffset Offset, bool InheritScale);

/// <summary>The current phase of the attachment.</summary>
public enum AttachmentStatus
{
    Refused = 0,
    Pending = 1,
    Active = 2,
    Ending = 3,
    Ended = 4,
}

/// <summary>Why an attachment change was refused or ended.</summary>
public enum AttachmentReason
{
    None = 0,
    Voluntary = 1,
    Replaced = 2,
    ParentGone = 3,
    ChildGone = 4,
    ParentDied = 5,
    ChildDied = 6,
    Disconnected = 7,
    OwnerUnloaded = 8,
    WorldEnded = 9,
    CapabilityLost = 10,
    EngineConflict = 11,
    Vetoed = 12,
    Busy = 13,
    Stale = 14,
    Cycle = 15,
    GuardUnavailable = 16,
    PointUnavailable = 17,
    Invalid = 18,
    NotOwner = 19,
    WorldMismatch = 20,
    Forced = 21,
}

/// <summary>The observed or proposed phase of a particular relation.</summary>
public readonly record struct AttachmentSnapshot(ulong Id, AttachmentStatus Status, AttachmentReason Reason, AttachmentRelation Relation);

/// <summary>A stage in the ordered stream of attachment notices.</summary>
public enum AttachmentPhase
{
    BeforeEnd = 1,
    BeforeAttach = 2,
    Attached = 3,
    Updated = 4,
    FinalEnd = 5,
}

/// <summary>An attachment proposal or confirmed result, identified by the relation ID.</summary>
public readonly record struct AttachmentNotice(AttachmentPhase Phase, AttachmentSnapshot Snapshot);

/// <summary>The result of proposing an attachment. An accepted proposal still needs confirmation.</summary>
public sealed record AttachmentStart(AttachmentHandle? Handle, AttachmentSnapshot Snapshot) : IKilnResult
{
    /// <summary>Whether the attachment proposal was accepted.</summary>
    public bool Ok => Handle is not null;

    /// <summary>Why Kiln refused this proposal.</summary>
    public string? Reason => Ok ? null : Snapshot.Reason.ToString();
}

/// <summary>A mod's authority over one relation. Reparenting issues a new handle.</summary>
public sealed class AttachmentHandle
{
    internal AttachmentHandle(ulong owner, ulong id) => (Owner, Id) = (owner, id);
    internal ulong Owner { get; }

    /// <summary>The unique, process-local ID of this relation.</summary>
    public ulong Id { get; }

    /// <summary>The latest verified state of this relation.</summary>
    [TickThreadOnly]
    public AttachmentSnapshot Current => Attachments.HandleOperation(this, null, end: false);

    /// <summary>Proposes a change to the local offset. Check Current or watch for confirmation.</summary>
    [TickThreadOnly]
    public AttachmentSnapshot Update(AttachmentOffset offset) => Attachments.HandleOperation(this, offset, end: false);

    /// <summary>Requests a voluntary end. A watch or rider recovery may defer or refuse the request.</summary>
    [TickThreadOnly]
    public AttachmentSnapshot End() => Attachments.HandleOperation(this, null, end: true);

    internal AttachmentSnapshot ForceEnd() => Attachments.ForceEnd(this);
}

/// <summary>Server-world attachments with generation checks and mod ownership.</summary>
public static unsafe class Attachments
{
    /// <summary>Whether the root attachment program is available in the current world.</summary>
    [AnyThread]
    public static bool RootAvailable => Capabilities.Is("attachments.root");

    /// <summary>Captures this entity's world and generation. Returns null when the entity cannot be captured.</summary>
    [TickThreadOnly]
    public static AttachmentEntity? Capture(EntityRef entity)
    {
        var owner = Caller(nameof(Capture));
        var table = AttachmentNative.T;
        if (table == null || entity.IsNone || (entity.HasSerial && !entity.IsAlive)) return null;
        AttachmentNative.Key key = default;
        return table->Open(owner.Owner, entity.Id.Value, &key) == 0 ? new AttachmentEntity(key) : null;
    }

    /// <summary>Proposes a relation or replaces this mod's current relation for the child. Root requires explicit
    /// acceptance of scale inheritance. A player child also requires Kiln's rider safety and recovery.</summary>
    [TickThreadOnly]
    public static AttachmentStart Attach(AttachmentRelation relation)
    {
        var owner = Caller(nameof(Attach));
        var table = AttachmentNative.T;
        if (table == null) return new(null, Refused(AttachmentReason.CapabilityLost));

        var request = AttachmentNative.Request.From(relation);
        var state = AttachmentNative.Empty();
        if (table->Attach(owner.Owner, &request, &state) != 0) return new(null, Refused(AttachmentReason.CapabilityLost));
        var snapshot = state.Public();
        return new(state.Handle == 0 ? null : new AttachmentHandle(owner.Owner, state.Handle), snapshot);
    }

    /// <summary>Watches attachment changes until disposed or this mod unloads. Return false to veto BeforeEnd or
    /// BeforeAttach. Later notices report completed changes and ignore the callback's return value.</summary>
    [TickThreadOnly]
    public static IDisposable Watch(Func<AttachmentNotice, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var owner = Caller(nameof(Watch));
        var table = AttachmentNative.T;
        if (table == null) throw new KilnUnavailableException(AttachmentNative.Service, "the native attachment service is absent");
        var token = Interlocked.Increment(ref _nextWatch);
        ulong handle = 0;
        if (table->Watch(owner.Owner, &Dispatch, token, &handle) != 0)
            throw new KilnUnavailableException(AttachmentNative.Service, "the native attachment service refused the watch");
        var watch = new WatchBinding(owner, callback, token, handle);
        Watches[token] = watch;
        return watch;
    }

    internal static AttachmentSnapshot HandleOperation(AttachmentHandle handle, AttachmentOffset? offset, bool end)
    {
        var owner = Caller(nameof(AttachmentHandle));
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
        return rc == 0 ? state.Public() : Refused(AttachmentReason.CapabilityLost);
    }

    // A core consumer can follow its existing exact receipt after its mod unloads. The native query decides what is retired.
    internal static AttachmentSnapshot ExactReceipt(AttachmentHandle handle)
    {
        Services.RequireTickThread(nameof(AttachmentHandle));
        var table = AttachmentNative.T;
        if (table == null || table->Query == null) return Refused(AttachmentReason.CapabilityLost);
        var state = AttachmentNative.Empty();
        return table->Query(handle.Owner, handle.Id, &state) == 0 ? state.Public() : Refused(AttachmentReason.CapabilityLost);
    }

    internal static AttachmentSnapshot ForceEnd(AttachmentHandle handle)
    {
        var owner = Caller(nameof(AttachmentHandle));
        if (owner.Owner != handle.Owner) return Refused(AttachmentReason.NotOwner);
        var table = Services.Get<AttachmentNative.ForceTable>(AttachmentNative.Service, 1);
        if (table == null || table->ForceEnd == null) return Refused(AttachmentReason.CapabilityLost);
        var state = AttachmentNative.Empty();
        return table->ForceEnd(owner.Owner, handle.Id, &state) == 0 ? state.Public() : Refused(AttachmentReason.CapabilityLost);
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

    private static ModContext Caller(string operation)
    {
        Services.RequireTickThread(operation);
        return ModContext.CurrentMod is { Alive: true, Owner: not 0 } owner ? owner :
            throw new InvalidOperationException($"{operation} requires a live Kiln mod context");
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
            Owner.Retiring += Remove;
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

    internal static State Empty() => new() { Size = (uint)sizeof(State) };
}
