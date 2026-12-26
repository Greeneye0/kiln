// SPDX-License-Identifier: MIT
// Native kiln.gate.functions v1 C ABI bindings (native/core/abi/services/kiln_gate_functions.h).
// Field order, padding, and sizes match the x64 C header static_asserts exactly.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class GameFunctionsNative
{
    public const string Name = "kiln.gate.functions";
    public const uint Version = 1;

    // KilnResult core codes (kiln_api.h)
    public const int Ok = 0;
    public const int InvalidArgument = 1;
    public const int NotFound = 2;
    public const int Unavailable = 3;
    public const int WrongThread = 4;
    public const int BufferTooSmall = 5;
    public const int Revoked = 6;
    public const int Internal = 7;

    // Function-specific KilnResult codes (kiln_gate_functions.h)
    public const int ErrFaulted = 200;
    public const int ErrModeDenied = 201;
    public const int ErrWrongSide = 202;
    public const int ErrStabilityDenied = 203;
    public const int ErrUseSlowCall = 204;
    public const int ErrIncompatibleSignature = 205;

    // KilnGameFuncInfo.flags
    public const uint InfoDynamic = 1u << 0;
    public const uint InfoIdOmitted = 1u << 1;
    public const uint InfoNativeCallable = 1u << 2;

    // KilnGameFuncCall.flags
    public const uint CallCancelled = 1u << 0;
    public const uint CallOverridden = 1u << 1;
    public const uint CallOrigCalled = 1u << 2;
    public const uint CallUnwinding = 1u << 3;

    // KilnGateFunctionsApi.call_ex flags
    public const uint CallExBypassAll = 1u << 0;
    public const uint CallExDownstream = 1u << 1;

    // KilnGameFuncSubDesc.flags and KilnGameFuncTapDesc.flags
    public const uint SubChecked = 1u << 0;
    public const uint SubAdvancedMod = 1u << 1;
    public const uint SubTypedIsolated = 1u << 2;

    /// <summary>UTF-8 string slice matching KilnStr (16 bytes on x64).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StrRaw
    {
        public byte* Ptr;
        public nuint Len;
    }

    /// <summary>Active entry hook call context; mirrors KilnGameFuncCall (48 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CallRaw
    {
        public uint Size;
        public uint Flags;
        public uint FuncId;
        public uint Pad;
        public HooksNative.CallFrame* Frame;
        public nuint Caller;
        public ulong Handle;
        public void* Reserved;
    }

    /// <summary>Runtime metadata and state of one cataloged game function; mirrors KilnGameFuncInfo (416 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct InfoRaw
    {
        public uint Size;
        public uint StableId;
        public uint Side;
        public uint Thread;
        public uint Stability;
        public uint Modes;
        public uint TapCount;
        public uint State;
        public uint SubscriberCount;
        public uint OverrideCount;
        public uint ConflictCount;
        public uint Flags;
        public nuint Address;
        public nuint Rva;
        public fixed byte Id[96];
        public fixed byte Symbol[96];
        public fixed byte Capability[64];
        public fixed byte DisplayName[96];
    }

    /// <summary>Runtime metadata and state of one mid-function tap; mirrors KilnGameFuncTapInfo (288 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TapInfoRaw
    {
        public uint Size;
        public uint FuncId;
        public uint TapIndex;
        public uint Mode;
        public uint Checked;
        public uint State;
        public uint SubscriberCount;
        public uint Pad;
        public ulong ReadMask;
        public ulong WriteMask;
        public nuint Address;
        public nuint Rva;
        public fixed byte Name[64];
        public fixed byte Symbol[96];
        public fixed byte Capability[64];
    }

    /// <summary>One named call of the game; mirrors KilnGameCallPointInfo (688 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CallPointInfoRaw
    {
        public uint Size;
        public uint FuncId;
        public uint CallIndex;
        public uint CalleeId;
        public uint Available;
        public uint Wrappers;
        public fixed byte Name[128];
        public fixed byte DisplayName[96];
        public fixed byte Callee[96];
        public fixed byte Reason[248];
        public fixed byte Symbol[96];  // since 1.0; empty from an older core
    }

    /// <summary>One wrapper on a named call; mirrors KilnGameCallPointLink (184 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CallPointLinkRaw
    {
        public uint Size;
        public int Priority;
        public uint NewestFirst;
        public uint Pad;
        public ulong Handle;
        public fixed byte Owner[64];
        public fixed byte Label[96];
    }

    /// <summary>The descriptors' size before <c>on_disabled</c>: the least a core accepts.</summary>
    public const uint DescV1Size = 48;

    /// <summary>Entry hook subscription descriptor; mirrors KilnGameFuncSubDesc (56 bytes; 48 before on_disabled).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SubDescRaw
    {
        public uint Size;
        public uint FuncId;
        public uint Phase;
        public int Priority;
        public uint Flags;
        public uint Pad;
        public StrRaw Label;
        public delegate* unmanaged[Cdecl]<void*, void> DestroyUser;
        public delegate* unmanaged[Cdecl]<ulong, void*, void> OnDisabled;
    }

    /// <summary>Mid-function tap subscription descriptor; mirrors KilnGameFuncTapDesc (56 bytes; 48 before on_disabled).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TapDescRaw
    {
        public uint Size;
        public uint FuncId;
        public uint TapIndex;
        public uint Mode;
        public int Priority;
        public uint Flags;
        public StrRaw Label;
        public delegate* unmanaged[Cdecl]<void*, void> DestroyUser;
        public delegate* unmanaged[Cdecl]<ulong, void*, void> OnDisabled;
    }

    /// <summary>Service table header matching KilnServiceHeader (8 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct HeaderRaw
    {
        public uint Size;
        public uint Version;
    }

    /// <summary>The table's size up to call_ex: the least this binding uses (state/tap_state are read only beyond it).</summary>
    public const uint TableV1Size = 160;
    /// <summary>The table's size up to tap_state (before address/prepare_call).</summary>
    public const uint TableV1StateSize = 176;
    /// <summary>The table's size with the named calls (wrap_call, find_call, call_at, call_link).</summary>
    public const uint TableCallsSize = 248;

    /// <summary>The kiln.gate.functions v1 service table; mirrors KilnGateFunctionsApi (248 bytes; 216 before the named
    /// calls, 176 before address, 160 before state).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public HeaderRaw Header;
        public delegate* unmanaged[Cdecl]<StrRaw, InfoRaw*, int> Find;
        public delegate* unmanaged[Cdecl]<StrRaw, InfoRaw*, int> FindBySymbol;
        public delegate* unmanaged[Cdecl]<uint, InfoRaw*, int> Info;
        public delegate* unmanaged[Cdecl]<uint> Count;
        public delegate* unmanaged[Cdecl]<uint, InfoRaw*, int> At;
        public delegate* unmanaged[Cdecl]<uint, uint, TapInfoRaw*, int> TapInfo;
        public delegate* unmanaged[Cdecl]<ulong, SubDescRaw*, delegate* unmanaged[Cdecl]<CallRaw*, void*, void>, void*, ulong*, int> Subscribe;
        public delegate* unmanaged[Cdecl]<ulong, TapDescRaw*, delegate* unmanaged[Cdecl]<HooksNative.RegsRaw*, nuint, void*, void>, void*, ulong*, int> SubscribeTap;
        public delegate* unmanaged[Cdecl]<ulong, int> Unsubscribe;
        public delegate* unmanaged[Cdecl]<ulong, uint> RevokeOwner;
        public delegate* unmanaged[Cdecl]<ulong, uint, HooksNative.CallFrame*, int> Call;
        public delegate* unmanaged[Cdecl]<CallRaw*, int> CallOriginal;
        public delegate* unmanaged[Cdecl]<uint, delegate* unmanaged[Cdecl]<HooksNative.CallFrame*, void*, int>, void*, ulong*, int> SetFake;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearFake;
        public delegate* unmanaged[Cdecl]<uint, HooksNative.CallFrame*, nuint, int> InvokeHookForTest;
        public delegate* unmanaged[Cdecl]<uint, uint, HooksNative.RegsRaw*, nuint, int> TriggerTapForTest;
        public delegate* unmanaged[Cdecl]<nuint, byte*, nuint, nuint*, int> ResolveAddress;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> ReportJson;
        public delegate* unmanaged[Cdecl]<ulong, uint, HooksNative.CallFrame*, int, uint, int> CallEx;
        public delegate* unmanaged[Cdecl]<uint, uint> State;
        public delegate* unmanaged[Cdecl]<uint, uint, uint> TapState;
        public delegate* unmanaged[Cdecl]<uint, nuint> Address;
        public delegate* unmanaged[Cdecl]<uint, uint, nuint> TapAddress;
        public delegate* unmanaged[Cdecl]<ulong, uint, int, uint, nuint*, int> PrepareCall;
        public delegate* unmanaged[Cdecl]<uint, nuint, uint, void> NoteCallFault;
        public delegate* unmanaged[Cdecl]<ulong, uint, void*, void*, void**, ulong*, int> Wrap;
        public delegate* unmanaged[Cdecl]<ulong, StrRaw, void*, void*, void**, ulong*, int> WrapCall;
        public delegate* unmanaged[Cdecl]<StrRaw, CallPointInfoRaw*, int> FindCall;
        public delegate* unmanaged[Cdecl]<uint, uint, CallPointInfoRaw*, int> CallAt;
        public delegate* unmanaged[Cdecl]<StrRaw, uint, CallPointLinkRaw*, int> CallLink;
    }

    private static nint _table;
    private static int _looked;

    public static Table* T
    {
        get
        {
            var cached = (Table*)Volatile.Read(ref _table);
            if (cached != null)
                return cached->Header.Size >= TableV1Size ? cached : null;
            if (Volatile.Read(ref _looked) != 0) return null;
            var found = Services.Get<Table>(Name, Version);
            if (found != null && found->Header.Size < TableV1Size) found = null;
            Volatile.Write(ref _table, (nint)found);
            Volatile.Write(ref _looked, 1);
            return found;
        }
    }

    public static bool Available => T != null;

    /// <summary>The table carries the lock-free <c>state</c> / <c>tap_state</c> (a core from before them does not).</summary>
    public static bool HasState(Table* t) => t != null && t->Header.Size >= TableV1StateSize && t->State != null;

    /// <summary>KILN_GF_STATE_* of a function: lock-free <c>state</c> when the core has it, else from <c>info</c>.
    /// 0 (unresolved) for an unknown id or no service.</summary>
    public static uint StateOf(uint stableId)
    {
        var t = T;
        if (HasState(t)) return t->State(stableId);
        return TryInfo(stableId, out var info) ? info.State : 0u;
    }

    /// <summary>KILN_GF_STATE_* of a tap: lock-free <c>tap_state</c> when the core has it, else from <c>tap_info</c>.</summary>
    public static uint TapStateOf(uint stableId, uint tapIndex)
    {
        var t = T;
        if (HasState(t) && t->TapState != null) return t->TapState(stableId, tapIndex);
        return TryTapInfo(stableId, tapIndex, out var info) ? info.State : 0u;
    }

    /// <summary>Replaces the native table for tests (null resets lookup to the core backend).</summary>
    internal static void UseForTests(Table* table)
    {
        Volatile.Write(ref _table, (nint)table);
        Volatile.Write(ref _looked, table != null ? 1 : 0);
    }

    public static TResult WithUtf8<TResult>(string s, Func<StrRaw, TResult> f)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        fixed (byte* p = bytes)
            return f(new StrRaw { Ptr = p, Len = (nuint)bytes.Length });
    }

    public static string ReadCString(byte* p, int maxLen)
    {
        if (p == null || maxLen <= 0) return "";
        var len = 0;
        while (len < maxLen && p[len] != 0) len++;
        return len == 0 ? "" : Encoding.UTF8.GetString(p, len);
    }

    public static bool TryFind(string id, out InfoRaw info)
    {
        info = default;
        var t = T;
        if (t == null || t->Find == null || string.IsNullOrEmpty(id)) return false;
        InfoRaw raw = default;
        raw.Size = (uint)sizeof(InfoRaw);
        var bytes = Encoding.UTF8.GetBytes(id);
        int rc;
        fixed (byte* p = bytes)
            rc = t->Find(new StrRaw { Ptr = p, Len = (nuint)bytes.Length }, &raw);
        if (rc != Ok) return false;
        info = raw;
        return true;
    }

    public static bool TryFindBySymbol(string symbol, out InfoRaw info)
    {
        info = default;
        var t = T;
        if (t == null || t->FindBySymbol == null || string.IsNullOrEmpty(symbol)) return false;
        InfoRaw raw = default;
        raw.Size = (uint)sizeof(InfoRaw);
        var bytes = Encoding.UTF8.GetBytes(symbol);
        int rc;
        fixed (byte* p = bytes)
            rc = t->FindBySymbol(new StrRaw { Ptr = p, Len = (nuint)bytes.Length }, &raw);
        if (rc != Ok) return false;
        info = raw;
        return true;
    }

    public static bool TryInfo(uint stableId, out InfoRaw info)
    {
        info = default;
        var t = T;
        if (t == null || t->Info == null || stableId == 0) return false;
        InfoRaw raw = default;
        raw.Size = (uint)sizeof(InfoRaw);
        if (t->Info(stableId, &raw) != Ok) return false;
        info = raw;
        return true;
    }

    public static bool TryAt(uint index, out InfoRaw info)
    {
        info = default;
        var t = T;
        if (t == null || t->At == null) return false;
        InfoRaw raw = default;
        raw.Size = (uint)sizeof(InfoRaw);
        if (t->At(index, &raw) != Ok) return false;
        info = raw;
        return true;
    }

    public static bool TryTapInfo(uint stableId, uint tapIndex, out TapInfoRaw info)
    {
        info = default;
        var t = T;
        if (t == null || t->TapInfo == null || stableId == 0) return false;
        TapInfoRaw raw = default;
        raw.Size = (uint)sizeof(TapInfoRaw);
        if (t->TapInfo(stableId, tapIndex, &raw) != Ok) return false;
        info = raw;
        return true;
    }

    /// <summary>The table with the named calls; null on a core from before them.</summary>
    private static Table* CallsTable()
    {
        var t = T;
        return t != null && t->Header.Size >= TableCallsSize ? t : null;
    }

    public static bool TryFindCall(string name, out CallPointInfoRaw info)
    {
        info = default;
        var t = CallsTable();
        if (t == null || t->FindCall == null) return false;
        CallPointInfoRaw raw = default;
        raw.Size = (uint)sizeof(CallPointInfoRaw);
        var bytes = Encoding.UTF8.GetBytes(name);
        int rc;
        fixed (byte* p = bytes)
            rc = t->FindCall(new StrRaw { Ptr = p, Len = (nuint)bytes.Length }, &raw);
        if (rc != Ok) return false;
        info = raw;
        return true;
    }

    public static bool TryCallAt(uint stableId, uint index, out CallPointInfoRaw info)
    {
        info = default;
        var t = CallsTable();
        if (t == null || t->CallAt == null || stableId == 0) return false;
        CallPointInfoRaw raw = default;
        raw.Size = (uint)sizeof(CallPointInfoRaw);
        if (t->CallAt(stableId, index, &raw) != Ok) return false;
        info = raw;
        return true;
    }

    public static bool TryCallLink(string name, uint index, out CallPointLinkRaw link)
    {
        link = default;
        var t = CallsTable();
        if (t == null || t->CallLink == null) return false;
        CallPointLinkRaw raw = default;
        raw.Size = (uint)sizeof(CallPointLinkRaw);
        var bytes = Encoding.UTF8.GetBytes(name);
        int rc;
        fixed (byte* p = bytes)
            rc = t->CallLink(new StrRaw { Ptr = p, Len = (nuint)bytes.Length }, index, &raw);
        if (rc != Ok) return false;
        link = raw;
        return true;
    }

    public static string? ReadReportJson()
    {
        var t = T;
        if (t == null || t->ReportJson == null) return null;
        var buf = new byte[4096];
        for (var attempt = 0; attempt < 4; attempt++)
        {
            nuint len = 0;
            int rc;
            fixed (byte* p = buf)
                rc = t->ReportJson(p, (nuint)buf.Length, &len);
            if (rc == Ok && len <= (nuint)buf.Length)
                return Encoding.UTF8.GetString(buf, 0, (int)len);
            if (rc == BufferTooSmall && len > 0 && len <= 16 * 1024 * 1024)
            {
                buf = new byte[(int)len + 256];
                continue;
            }
            return null;
        }
        return null;
    }

    public static uint RevokeOwner(ulong owner)
    {
        var t = T;
        if (t == null || t->RevokeOwner == null || owner == 0) return 0;
        return t->RevokeOwner(owner);
    }

    public static string Describe(int rc) => rc switch
    {
        Ok => "ok",
        InvalidArgument => "invalid argument",
        NotFound => "not found",
        Unavailable => "unavailable",
        WrongThread => "wrong thread",
        BufferTooSmall => "buffer too small",
        Revoked => "the mod has unloaded",
        Internal => "internal error",
        HooksNative.SigMismatch => "the function's code does not fit its signature descriptor",
        HooksNative.SigUnknown => "the function's code could not be followed far enough to verify its signature",
        HooksNative.Unchecked => "a thread could not be checked before installing the hook",
        ErrFaulted => "faulted during native invocation",
        ErrModeDenied => "mode denied by function declaration",
        ErrWrongSide => "function is not available on this process side",
        ErrStabilityDenied => "stability denied (only the community projection enforces stability)",
        ErrUseSlowCall => "use slow call path",
        ErrIncompatibleSignature => "function signature is not supported for native call or subscription",
        _ => $"error {rc}",
    };
}
