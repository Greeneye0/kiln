// SPDX-License-Identifier: MIT
// Private managed-host binding for kiln.internal.game_functions.host v1
// (native/core/src/services/game_functions_dynamic_host.h).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.Host;

internal unsafe interface IDynamicGameFunctionTarget
{
    int InvokeFromNative(ulong callerOwner, uint stableId, ulong generation, KilnNativeCallFrame* frame);
    int OnNativeSubscribe(ulong generation, ulong subHandle, ulong subOwner, uint phase, int priority,
        uint boundary, ulong seq, string ownerName, string label);
    void OnNativeUnsubscribe(ulong generation, ulong subHandle);
    void OnNativeReleased();
}

internal readonly record struct DynamicPublishSpec(
    uint Side,
    uint Thread,
    uint Modes,
    uint InitialState,
    uint Flags,
    uint ArgCount,
    uint StackArgs,
    ulong ProviderOwner,
    string Id,
    string OwnerId,
    string DisplayName,
    string Version,
    IDynamicGameFunctionTarget Target);

internal readonly record struct DynamicSubRow(uint Phase, int Priority, string Owner, string Label);

internal readonly record struct DynamicSyncSpec(
    uint State,
    uint SubscriberCount,
    uint OverrideCount,
    DynamicSubRow[] Subscribers,
    DynamicSubRow[] Overrides);

internal readonly record struct DynamicInvokeResult(int ReturnCode, bool OriginalCalled, int OriginalReturnCode, bool Faulted);

internal unsafe interface ILibraryGameRegistry : ILibraryGameNameResolver, IDisposable
{
    bool TryPublish(in DynamicPublishSpec spec, out uint stableId, out ulong generation, out int errorCode);
    void Sync(uint stableId, ulong generation, in DynamicSyncSpec spec);
    void RecordCall(uint stableId, ulong generation, bool faulted);
    void Freeze(uint stableId, ulong generation, uint state);
    void Retire(uint stableId, ulong generation);
    DynamicInvokeResult InvokeSub(uint stableId, ulong generation, ulong subHandle, KilnNativeGameFuncCall* call,
        delegate* unmanaged[Cdecl]<void*, KilnNativeCallFrame*, int> origFn, void* origCtx);
    void DisableSub(uint stableId, ulong generation, ulong subHandle, uint phase);
}

internal sealed unsafe class NativeLibraryGameRegistry : ILibraryGameRegistry
{
    internal const string ServiceName = "kiln.internal.game_functions.host";
    internal const uint ServiceVersion = 1u;

    internal const uint SideServer = 1u;
    internal const uint SideClient = 2u;
    internal const uint SideBoth = 3u;

    internal const uint ThreadAny = 0u;
    internal const uint ThreadServerTick = 1u;
    internal const uint ThreadClientMain = 2u;

    internal const uint ModeCall = 1u << 0;
    internal const uint ModeObserve = 1u << 1;
    internal const uint ModeBefore = 1u << 2;
    internal const uint ModeAfter = 1u << 3;
    internal const uint ModeCancel = 1u << 4;
    internal const uint ModeOverride = 1u << 5;

    internal const uint PhaseObserve = 1u;
    internal const uint PhaseBefore = 2u;
    internal const uint PhaseAfter = 3u;
    internal const uint PhaseOverride = 4u;

    internal const uint StateUnresolved = 0u;
    internal const uint StateResolved = 1u;
    internal const uint StateHooked = 2u;
    internal const uint StateFaulted = 3u;
    internal const uint StateUnavailable = 4u;

    internal const uint FlagNativeCallable = 1u << 0;

    internal const uint CallCancelled = 1u << 0;
    internal const uint CallOverridden = 1u << 1;
    internal const uint CallOrigCalled = 1u << 2;

    internal const int Ok = 0;
    internal const int InvalidArgument = 1;
    internal const int NotFound = 2;
    internal const int Unavailable = 3;
    internal const int WrongThread = 4;
    internal const int BufferTooSmall = 5;
    internal const int Revoked = 6;
    internal const int Internal = 7;
    internal const int ErrFaulted = 200;
    internal const int ErrModeDenied = 201;
    internal const int ErrWrongSide = 202;
    internal const int ErrStabilityDenied = 203;
    internal const int ErrUseSlowCall = 204;
    internal const int ErrIncompatibleSignature = 205;

    [StructLayout(LayoutKind.Sequential)]
    internal struct DynamicGameFuncDescRaw
    {
        public uint Size;
        public uint Side;
        public uint Thread;
        public uint Modes;
        public uint State;
        public uint Flags;
        public uint ArgCount;
        public uint StackArgs;
        public ulong ProviderOwner;
        public KilnStr Id;
        public KilnStr OwnerId;
        public KilnStr DisplayName;
        public KilnStr Version;
        public void* HostCtx;
        public delegate* unmanaged[Cdecl]<void*, ulong, uint, ulong, KilnNativeCallFrame*, int> CallFn;
        public delegate* unmanaged[Cdecl]<void*, ulong, ulong, ulong, uint, int, uint, ulong, KilnStr, KilnStr, int> OnSub;
        public delegate* unmanaged[Cdecl]<void*, ulong, ulong, void> OnUnsub;
        public delegate* unmanaged[Cdecl]<void*, void> ReleaseFn;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DynamicPublishOutRaw
    {
        public uint Size;
        public uint StableId;
        public ulong Generation;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DynamicSubSummaryRaw
    {
        public uint Phase;
        public int Priority;
        public KilnStr Owner;
        public KilnStr Label;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DynamicSyncDescRaw
    {
        public uint Size;
        public uint State;
        public uint SubscriberCount;
        public uint OverrideCount;
        public uint SubSummaryCount;
        public uint OverrideSummaryCount;
        public DynamicSubSummaryRaw* SubSummaries;
        public DynamicSubSummaryRaw* OverrideSummaries;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DynamicInvokeOutRaw
    {
        public uint Size;
        public uint OrigCalled;
        public int OrigRc;
        public uint Faulted;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HostTable
    {
        public ServiceHeader Header;
        public void* Context;
        public delegate* unmanaged[Cdecl]<void*, DynamicGameFuncDescRaw*, DynamicPublishOutRaw*, int> PublishDynamic;
        public delegate* unmanaged[Cdecl]<void*, uint, ulong, DynamicSyncDescRaw*, int> SyncDynamic;
        public delegate* unmanaged[Cdecl]<void*, uint, ulong, uint, void> RecordDynamicCall;
        public delegate* unmanaged[Cdecl]<void*, uint, ulong, uint, int> FreezeDynamic;
        public delegate* unmanaged[Cdecl]<void*, uint, ulong, int> RetireDynamic;
        public delegate* unmanaged[Cdecl]<void*, uint, ulong, ulong, KilnNativeGameFuncCall*,
            delegate* unmanaged[Cdecl]<void*, KilnNativeCallFrame*, int>, void*, DynamicInvokeOutRaw*, int> InvokeDynamicSub;
        public delegate* unmanaged[Cdecl]<void*, uint, ulong, ulong, uint, int> DisableDynamicSub;
        public delegate* unmanaged[Cdecl]<void*, uint, uint, byte*, nuint, nuint*, int> ReadEntryText;
        public delegate* unmanaged[Cdecl]<void*, KilnStr, uint> DeriveStableId;
    }

    private readonly HostTable* _table;
    private int _disposed;

    private NativeLibraryGameRegistry(HostTable* table)
    {
        _table = table;
        LibraryGameCatalog.SetNameResolver(this);
    }

    internal static NativeLibraryGameRegistry? FromHost(KilnApi* api, in KilnBuildInfo build)
    {
        if (api == null || api->Service == null || build.HooksEnabled == 0)
            return null;
        var table = (HostTable*)NativeCalls.WithUtf8(ServiceName, s => (nint)api->Service(s, ServiceVersion));
        return FromTable(table);
    }

    internal static NativeLibraryGameRegistry? FromTable(HostTable* table)
    {
        if (table == null || table->Header.Size < (uint)sizeof(HostTable) || table->Header.Version < ServiceVersion ||
            table->Context == null || table->PublishDynamic == null || table->SyncDynamic == null ||
            table->RecordDynamicCall == null || table->FreezeDynamic == null || table->RetireDynamic == null ||
            table->InvokeDynamicSub == null || table->DisableDynamicSub == null || table->ReadEntryText == null ||
            table->DeriveStableId == null)
            return null;
        return new NativeLibraryGameRegistry(table);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        LibraryGameCatalog.ClearNameResolver(this);
    }

    public bool TryPublish(in DynamicPublishSpec spec, out uint stableId, out ulong generation, out int errorCode)
    {
        stableId = 0;
        generation = 0;
        if (Volatile.Read(ref _disposed) != 0)
        {
            errorCode = Unavailable;
            return false;
        }
        var handle = GCHandle.Alloc(spec.Target);
        var idBytes = Encoding.UTF8.GetBytes(spec.Id);
        var ownerBytes = Encoding.UTF8.GetBytes(spec.OwnerId);
        var dnBytes = Encoding.UTF8.GetBytes(spec.DisplayName);
        var verBytes = Encoding.UTF8.GetBytes(spec.Version);
        DynamicPublishOutRaw publishOut = default;
        publishOut.Size = (uint)sizeof(DynamicPublishOutRaw);
        int rc;
        fixed (byte* idPtr = idBytes)
        fixed (byte* ownerPtr = ownerBytes)
        fixed (byte* dnPtr = dnBytes)
        fixed (byte* verPtr = verBytes)
        {
            var desc = new DynamicGameFuncDescRaw
            {
                Size = (uint)sizeof(DynamicGameFuncDescRaw),
                Side = spec.Side,
                Thread = spec.Thread,
                Modes = spec.Modes,
                State = spec.InitialState,
                Flags = spec.Flags,
                ArgCount = spec.ArgCount,
                StackArgs = spec.StackArgs,
                ProviderOwner = spec.ProviderOwner,
                Id = new KilnStr { Ptr = idPtr, Len = (nuint)idBytes.Length },
                OwnerId = new KilnStr { Ptr = ownerPtr, Len = (nuint)ownerBytes.Length },
                DisplayName = new KilnStr { Ptr = dnPtr, Len = (nuint)dnBytes.Length },
                Version = new KilnStr { Ptr = verPtr, Len = (nuint)verBytes.Length },
                HostCtx = (void*)GCHandle.ToIntPtr(handle),
                CallFn = &TrampolineCall,
                OnSub = &TrampolineOnSub,
                OnUnsub = &TrampolineOnUnsub,
                ReleaseFn = &TrampolineRelease,
            };
            rc = _table->PublishDynamic(_table->Context, &desc, &publishOut);
        }
        errorCode = rc;
        if (rc != Ok)
        {
            handle.Free();
            return false;
        }
        stableId = publishOut.StableId;
        generation = publishOut.Generation;
        return true;
    }

    public void Sync(uint stableId, ulong generation, in DynamicSyncSpec spec)
    {
        if (Volatile.Read(ref _disposed) != 0 || generation == 0) return;

        var subCount = spec.Subscribers.Length;
        var ovCount = spec.Overrides.Length;
        var totalRows = subCount + ovCount;

        // Pack all UTF-8 strings into one contiguous buffer so one fixed pin covers every KilnStr.
        var totalBytes = 0;
        for (var i = 0; i < subCount; i++)
            totalBytes += Encoding.UTF8.GetByteCount(spec.Subscribers[i].Owner) + Encoding.UTF8.GetByteCount(spec.Subscribers[i].Label);
        for (var i = 0; i < ovCount; i++)
            totalBytes += Encoding.UTF8.GetByteCount(spec.Overrides[i].Owner) + Encoding.UTF8.GetByteCount(spec.Overrides[i].Label);

        var strBuf = totalBytes > 0 ? new byte[totalBytes] : [];
        var rawRows = totalRows > 0 ? new DynamicSubSummaryRaw[totalRows] : [];

        fixed (byte* basePtr = strBuf)
        fixed (DynamicSubSummaryRaw* rowsPtr = rawRows)
        {
            var offset = 0;
            for (var i = 0; i < subCount; i++)
            {
                var s = spec.Subscribers[i];
                var oLen = Encoding.UTF8.GetBytes(s.Owner, strBuf.AsSpan(offset));
                var oPtr = oLen > 0 ? basePtr + offset : null;
                offset += oLen;
                var lLen = Encoding.UTF8.GetBytes(s.Label, strBuf.AsSpan(offset));
                var lPtr = lLen > 0 ? basePtr + offset : null;
                offset += lLen;
                rowsPtr[i] = new DynamicSubSummaryRaw
                {
                    Phase = s.Phase,
                    Priority = s.Priority,
                    Owner = new KilnStr { Ptr = oPtr, Len = (nuint)oLen },
                    Label = new KilnStr { Ptr = lPtr, Len = (nuint)lLen },
                };
            }
            for (var i = 0; i < ovCount; i++)
            {
                var o = spec.Overrides[i];
                var oLen = Encoding.UTF8.GetBytes(o.Owner, strBuf.AsSpan(offset));
                var oPtr = oLen > 0 ? basePtr + offset : null;
                offset += oLen;
                var lLen = Encoding.UTF8.GetBytes(o.Label, strBuf.AsSpan(offset));
                var lPtr = lLen > 0 ? basePtr + offset : null;
                offset += lLen;
                rowsPtr[subCount + i] = new DynamicSubSummaryRaw
                {
                    Phase = o.Phase,
                    Priority = o.Priority,
                    Owner = new KilnStr { Ptr = oPtr, Len = (nuint)oLen },
                    Label = new KilnStr { Ptr = lPtr, Len = (nuint)lLen },
                };
            }

            var sync = new DynamicSyncDescRaw
            {
                Size = (uint)sizeof(DynamicSyncDescRaw),
                State = spec.State,
                SubscriberCount = spec.SubscriberCount,
                OverrideCount = spec.OverrideCount,
                SubSummaryCount = (uint)subCount,
                OverrideSummaryCount = (uint)ovCount,
                SubSummaries = subCount > 0 ? rowsPtr : null,
                OverrideSummaries = ovCount > 0 ? rowsPtr + subCount : null,
            };
            _table->SyncDynamic(_table->Context, stableId, generation, &sync);
        }
    }

    public void RecordCall(uint stableId, ulong generation, bool faulted)
    {
        if (Volatile.Read(ref _disposed) != 0 || generation == 0) return;
        _table->RecordDynamicCall(_table->Context, stableId, generation, faulted ? 1u : 0u);
    }

    public void Freeze(uint stableId, ulong generation, uint state)
    {
        if (Volatile.Read(ref _disposed) != 0 || generation == 0) return;
        _table->FreezeDynamic(_table->Context, stableId, generation, state);
    }

    public void Retire(uint stableId, ulong generation)
    {
        if (Volatile.Read(ref _disposed) != 0 || generation == 0) return;
        _table->RetireDynamic(_table->Context, stableId, generation);
    }

    public DynamicInvokeResult InvokeSub(uint stableId, ulong generation, ulong subHandle, KilnNativeGameFuncCall* call,
        delegate* unmanaged[Cdecl]<void*, KilnNativeCallFrame*, int> origFn, void* origCtx)
    {
        if (Volatile.Read(ref _disposed) != 0 || generation == 0)
            return new(Unavailable, false, Unavailable, false);
        DynamicInvokeOutRaw invokeOut = default;
        invokeOut.Size = (uint)sizeof(DynamicInvokeOutRaw);
        var rc = _table->InvokeDynamicSub(_table->Context, stableId, generation, subHandle, call, origFn, origCtx, &invokeOut);
        return new(rc, invokeOut.OrigCalled != 0, invokeOut.OrigRc, invokeOut.Faulted != 0);
    }

    public void DisableSub(uint stableId, ulong generation, ulong subHandle, uint phase)
    {
        if (Volatile.Read(ref _disposed) != 0 || generation == 0) return;
        _table->DisableDynamicSub(_table->Context, stableId, generation, subHandle, phase);
    }

    public bool TryReadText(uint stableId, LibraryGameTextField field, out string text)
    {
        text = "";
        if (Volatile.Read(ref _disposed) != 0 || stableId == 0) return false;
        Span<byte> stackBuf = stackalloc byte[320];
        nuint fullLen = 0;
        int rc;
        fixed (byte* p = stackBuf)
            rc = _table->ReadEntryText(_table->Context, stableId, (uint)field, p, (nuint)stackBuf.Length, &fullLen);
        if (rc == Ok)
        {
            text = fullLen == 0 ? "" : Encoding.UTF8.GetString(stackBuf[..(int)fullLen]);
            return true;
        }
        if (rc == BufferTooSmall && fullLen > 0 && fullLen <= 4096)
        {
            var heap = new byte[(int)fullLen + 1];
            fixed (byte* p = heap)
                rc = _table->ReadEntryText(_table->Context, stableId, (uint)field, p, (nuint)heap.Length, &fullLen);
            if (rc == Ok && fullLen <= (nuint)heap.Length)
            {
                text = Encoding.UTF8.GetString(heap, 0, (int)fullLen);
                return true;
            }
        }
        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TrampolineCall(void* hostCtx, ulong callerOwner, uint stableId, ulong generation, KilnNativeCallFrame* frame)
    {
        try
        {
            if (hostCtx == null || frame == null) return InvalidArgument;
            var target = (IDynamicGameFunctionTarget?)GCHandle.FromIntPtr((nint)hostCtx).Target;
            return target is null ? Unavailable : target.InvokeFromNative(callerOwner, stableId, generation, frame);
        }
        catch
        {
            return ErrFaulted;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TrampolineOnSub(void* hostCtx, ulong generation, ulong subHandle, ulong subOwner, uint phase,
        int priority, uint boundary, ulong seq, KilnStr ownerName, KilnStr label)
    {
        try
        {
            if (hostCtx == null) return InvalidArgument;
            var target = (IDynamicGameFunctionTarget?)GCHandle.FromIntPtr((nint)hostCtx).Target;
            if (target is null) return Unavailable;
            var ownerStr = ownerName.Ptr != null && ownerName.Len > 0
                ? Encoding.UTF8.GetString(ownerName.Ptr, checked((int)ownerName.Len)) : "";
            var labelStr = label.Ptr != null && label.Len > 0
                ? Encoding.UTF8.GetString(label.Ptr, checked((int)label.Len)) : "";
            return target.OnNativeSubscribe(generation, subHandle, subOwner, phase, priority, boundary, seq, ownerStr, labelStr);
        }
        catch
        {
            return Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TrampolineOnUnsub(void* hostCtx, ulong generation, ulong subHandle)
    {
        try
        {
            if (hostCtx == null) return;
            var target = (IDynamicGameFunctionTarget?)GCHandle.FromIntPtr((nint)hostCtx).Target;
            target?.OnNativeUnsubscribe(generation, subHandle);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TrampolineRelease(void* hostCtx)
    {
        try
        {
            if (hostCtx == null) return;
            var handle = GCHandle.FromIntPtr((nint)hostCtx);
            var target = (IDynamicGameFunctionTarget?)handle.Target;
            handle.Free();
            target?.OnNativeReleased();
        }
        catch
        {
        }
    }
}
