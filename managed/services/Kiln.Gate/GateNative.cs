// SPDX-License-Identifier: MIT
// kiln.gate v1 (native/core/abi/services/kiln_gate.h, frozen by G1a at 2d41598d): the records and the table, field for field,
// and the backend Kiln.Gate calls (IGateBackend: the native table here, a fake in tests). The layouts are asserted in
// Kiln.Gate.Tests against the header's static asserts (KilnGateKey 24, Field 208, Write 144, Hold 160, Result 272, Frame 40,
// Status 88, the table 200 bytes).
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class GateNative
{
    public const string Name = "kiln.gate";
    public const uint Version = 1;
    // kiln_gate.h
    public const uint Once = 1, Action = 2, RawWrite = 3, RawPatch = 4;
    public const uint FReadOnly = 1u << 0, FList = 1u << 5, FAction = 1u << 6, FLayered = 1u << 7;
    public const uint CvNone = 0, CvBool = 1, CvInt = 2, CvFloat = 3, CvTime = 4;
    public const uint ResultSameTurn = 1u << 0;
    public const uint NoticeAllOwners = 1u << 31;
    // kiln_api.h KilnResult
    public const int Ok = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct Str
    {
        public byte* Ptr;
        public nuint Len;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Value  // KilnContentValue (40)
    {
        public uint Type, Reserved;
        public long I;
        public double F;
        public fixed byte Guid[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Key  // KilnGateKey (24)
    {
        public uint Size, Kind;
        public ulong A, B;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Field  // KilnGateField (208)
    {
        public uint Size, Id, Space, Type, Applies, Holds, Cadence, Flags, Side, Mapping, WorldKind, KeyKind;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Write  // KilnGateWrite (144)
    {
        public uint Size, Kind, Field, Op;
        public Str Ref;
        public Key Key;
        public Value Value;
        public Str Json;
        public uint Removal, Flags;
        public ulong Txn;
        public Str Source;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Hold  // KilnGateHold (160)
    {
        public uint Size, Kind, Field, Removal;
        public Str Ref;
        public Key Key;
        public Value Lo, Hi;
        public uint Cadence, Flags;
        public Str Source;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Result  // KilnGateResult (272)
    {
        public uint Size, Outcome;
        public ulong Ticket, Step;
        public uint Field, Flags;
        public Value Before, After;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Frame  // KilnGateFrame (40)
    {
        public uint Size, WorldKind;
        public ulong Step;
        public uint ReadsLeft, Flags;
        public ulong Reserved0, Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status  // KilnGateStatus (88)
    {
        public uint Size, WorldKind;
        public ulong World, Step, Queued, AppliedLastTurn;
        public uint Holds, JournalFields, TurnUsLast, TurnUsMax, HoldsUsLast, HoldLagMax, Side, Flags;
        public ulong JournalDropped, Refused;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Api  // KilnGateApi (208)
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<Status*, int> Status;
        public delegate* unmanaged[Cdecl]<Str, Field*, Key*, int> Resolve;
        public delegate* unmanaged[Cdecl]<ulong, uint, Key*, Value*, int> Read;
        public delegate* unmanaged[Cdecl]<ulong, Str, byte*, nuint, nuint*, int> ReadJson;
        public delegate* unmanaged[Cdecl]<ulong, Write*, ulong*, int> Write;
        public delegate* unmanaged[Cdecl]<ulong, Hold*, ulong*, ulong*, int> Hold;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, int> Release;
        public delegate* unmanaged[Cdecl]<ulong, uint, Key*, uint, int> SetRemoval;
        public delegate* unmanaged[Cdecl]<ulong, Result*, int> Result;
        public delegate* unmanaged[Cdecl]<ulong, ulong*, int> TxnBegin;
        public delegate* unmanaged[Cdecl]<ulong, ulong, ulong*, int> TxnCommit;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> TxnAbort;
        public delegate* unmanaged[Cdecl]<ulong, uint, Frame*, int> FrameOpen;
        public delegate* unmanaged[Cdecl]<Frame*, uint, uint, void**, uint*, int> FrameComponent;
        public delegate* unmanaged[Cdecl]<Frame*, void> FrameClose;
        public delegate* unmanaged[Cdecl]<ulong, Str, nuint, void*, nuint, int> RawRead;
        public delegate* unmanaged[Cdecl]<ulong, void*, uint, Value*, int> EventWrite;
        public delegate* unmanaged[Cdecl]<Str, byte*, nuint, nuint*, int> JournalJson;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> ReportJson;
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<Result*, Str, void*, void>, void*, ulong*, int> Subscribe;
        public delegate* unmanaged[Cdecl]<ulong, int> Unsubscribe;
        public delegate* unmanaged[Cdecl]<ulong, Write*, ulong*, int> Request;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> DeclareGeneration;
        public delegate* unmanaged[Cdecl]<ulong, Str, Str, ulong*, int> BindForeign;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> HoldStatus;
    }

    public static string Text(byte* p, int cap)
    {
        var n = 0;
        while (n < cap && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }
}

// What Kiln.Gate needs of kiln.gate, in managed terms (the native table; a fake in tests). Every member answers a KilnResult code
// (0 ok); text and records come back through out parameters.
internal interface IGateBackend
{
    int Resolve(string text, out GateFieldInfo? field, out GateNative.Key key, out string reason);
    int Read(ulong owner, uint field, in GateNative.Key key, out GateNative.Value value);
    int ReadJson(ulong owner, string text, out string json);
    int Write(ulong owner, in GateWriteArgs w, out ulong ticket);
    int Hold(ulong owner, in GateHoldArgs h, out ulong handle, out ulong ticket);
    int Release(ulong owner, ulong handle, uint removal);
    int HoldStatus(ulong owner, ulong handle);  // 0: held; 2 (KILN_ERR_NOT_FOUND) or 6 (KILN_ERR_REVOKED): over
    int Result(ulong ticket, out GateResult? result);
    int TxnBegin(ulong owner, out ulong txn);
    int TxnCommit(ulong owner, ulong txn, out ulong ticket);
    int TxnAbort(ulong owner, ulong txn);
    int ReportJson(out string json);
    int JournalJson(string text, out string json);
    int RawRead(ulong owner, string text, nuint address, Span<byte> into);
    int DeclareGeneration(ulong owner, uint generation);
    // notices of an owner's tickets (results, in Pre); false: not available (results are polled)
    bool Subscribe(ulong owner);
    unsafe int FrameOpen(ulong owner, uint worldKind, GateNative.Frame* frame);
    unsafe int FrameComponent(GateNative.Frame* frame, uint entity, uint componentHash, out void* data, out uint size);
    unsafe void FrameClose(GateNative.Frame* frame);
}

internal readonly record struct GateWriteArgs(uint Kind, uint Field, uint Op, string? Ref, GateNative.Key Key, GateNative.Value Value, string? Json,
    uint Removal, uint Flags, ulong Txn, string? Source);

internal readonly record struct GateHoldArgs(uint Kind, uint Field, uint Removal, string? Ref, GateNative.Key Key, GateNative.Value Lo, GateNative.Value Hi,
    uint Cadence, uint Flags, string? Source);

// The native table (kiln.gate v1). No lambdas over pinned memory: each member pins its strings itself.
internal sealed unsafe class NativeGateBackend(GateNative.Api* t) : IGateBackend
{
    private readonly GateNative.Api* _t = t;

    private static byte[] U8(string? s) => string.IsNullOrEmpty(s) ? [] : Encoding.UTF8.GetBytes(s);
    private static GateNative.Str S(byte* p, byte[] b) => b.Length == 0 ? default : new GateNative.Str { Ptr = p, Len = (nuint)b.Length };

    // a text out member: grows the buffer to the length the table names (KILN_ERR_BUFFER_TOO_SMALL)
    private delegate int TextCall(byte* buf, nuint cap, nuint* len);
    private static int TextOut(TextCall call, out string text)
    {
        nuint len = 0;
        var buf = new byte[4096];
        int rc;
        for (var tries = 0; ; tries++)
        {
            fixed (byte* p = buf) rc = call(p, (nuint)buf.Length, &len);
            if (rc != 5 /* KILN_ERR_BUFFER_TOO_SMALL */ || tries > 4) break;
            buf = new byte[checked((int)len + 1)];
        }
        text = rc == GateNative.Ok ? Encoding.UTF8.GetString(buf, 0, (int)Math.Min(len, (nuint)buf.Length)) : "";
        return rc;
    }

    public int Resolve(string text, out GateFieldInfo? field, out GateNative.Key key, out string reason)
    {
        GateNative.Field f = default;
        f.Size = (uint)sizeof(GateNative.Field);
        GateNative.Key k = default;
        k.Size = (uint)sizeof(GateNative.Key);
        var b = U8(text);
        int rc;
        fixed (byte* p = b) rc = _t->Resolve(S(p, b), &f, &k);
        reason = GateNative.Text(f.Reason, 160);
        field = rc == GateNative.Ok && f.Id != 0 ? new GateFieldInfo(f.Id, (GateSpace)f.Space, f.Type, f.Holds, f.Flags, (GateKeyKind)f.KeyKind, reason) : null;
        key = k;
        return rc;
    }

    public int Read(ulong owner, uint field, in GateNative.Key key, out GateNative.Value value)
    {
        GateNative.Value v = default;
        var k = key;
        var rc = _t->Read(owner, field, &k, &v);
        value = v;
        return rc;
    }

    public int ReadJson(ulong owner, string text, out string json)
    {
        var b = U8(text);
        fixed (byte* p = b)
        {
            var s = S(p, b);
            var t = _t;
            return TextOut((buf, cap, len) => t->ReadJson(owner, s, buf, cap, len), out json);
        }
    }

    public int Write(ulong owner, in GateWriteArgs w, out ulong ticket)
    {
        byte[] r = U8(w.Ref), j = U8(w.Json), src = U8(w.Source);
        ulong x = 0;
        int rc;
        fixed (byte* pr = r, pj = j, ps = src)
        {
            var n = new GateNative.Write
            {
                Size = (uint)sizeof(GateNative.Write), Kind = w.Kind, Field = w.Field, Op = w.Op, Ref = S(pr, r), Key = w.Key, Value = w.Value,
                Json = S(pj, j), Removal = w.Removal, Flags = w.Flags, Txn = w.Txn, Source = S(ps, src),
            };
            rc = _t->Write(owner, &n, &x);
        }
        ticket = x;
        return rc;
    }

    public int Hold(ulong owner, in GateHoldArgs h, out ulong handle, out ulong ticket)
    {
        byte[] r = U8(h.Ref), src = U8(h.Source);
        ulong x = 0, y = 0;
        int rc;
        fixed (byte* pr = r, ps = src)
        {
            var n = new GateNative.Hold
            {
                Size = (uint)sizeof(GateNative.Hold), Kind = h.Kind, Field = h.Field, Removal = h.Removal, Ref = S(pr, r), Key = h.Key, Lo = h.Lo, Hi = h.Hi,
                Cadence = h.Cadence, Flags = h.Flags, Source = S(ps, src),
            };
            rc = _t->Hold(owner, &n, &x, &y);
        }
        handle = x;
        ticket = y;
        return rc;
    }

    public int Release(ulong owner, ulong handle, uint removal) => _t->Release(owner, handle, removal);
    public int HoldStatus(ulong owner, ulong handle) => _t->HoldStatus(owner, handle);

    public int Result(ulong ticket, out GateResult? result)
    {
        GateNative.Result r = default;
        r.Size = (uint)sizeof(GateNative.Result);
        var rc = _t->Result(ticket, &r);
        result = rc == GateNative.Ok ? Gate.FromNative(&r) : null;
        return rc;
    }

    public int TxnBegin(ulong owner, out ulong txn)
    {
        ulong x = 0;
        var rc = _t->TxnBegin(owner, &x);
        txn = x;
        return rc;
    }

    public int TxnCommit(ulong owner, ulong txn, out ulong ticket)
    {
        ulong x = 0;
        var rc = _t->TxnCommit(owner, txn, &x);
        ticket = x;
        return rc;
    }

    public int TxnAbort(ulong owner, ulong txn) => _t->TxnAbort(owner, txn);

    public int ReportJson(out string json)
    {
        var t = _t;
        return TextOut((buf, cap, len) => t->ReportJson(buf, cap, len), out json);
    }

    public int JournalJson(string text, out string json)
    {
        var b = U8(text);
        fixed (byte* p = b)
        {
            var s = S(p, b);
            var t = _t;
            return TextOut((buf, cap, len) => t->JournalJson(s, buf, cap, len), out json);
        }
    }

    public int RawRead(ulong owner, string text, nuint address, Span<byte> into)
    {
        var b = U8(text);
        fixed (byte* p = b)
        fixed (byte* o = into)
            return _t->RawRead(owner, S(p, b), address, o, (nuint)into.Length);
    }

    public int DeclareGeneration(ulong owner, uint generation) => _t->DeclareGeneration(owner, generation);

    public bool Subscribe(ulong owner)
    {
        ulong h = 0;
        var mask = (1u << (int)GateOutcome.Applied) | (1u << (int)GateOutcome.Clamped) | (1u << (int)GateOutcome.Refused) |
                   (1u << (int)GateOutcome.Dropped) | (1u << (int)GateOutcome.Uncertain);
        return _t->Subscribe(owner, mask, &GateNotices.OnNotice, null, &h) == GateNative.Ok;
    }

    public int FrameOpen(ulong owner, uint worldKind, GateNative.Frame* frame) => _t->FrameOpen(owner, worldKind, frame);

    public int FrameComponent(GateNative.Frame* frame, uint entity, uint componentHash, out void* data, out uint size)
    {
        void* d = null;
        uint n = 0;
        var rc = _t->FrameComponent(frame, entity, componentHash, &d, &n);
        data = d;
        size = n;
        return rc;
    }

    public void FrameClose(GateNative.Frame* frame) => _t->FrameClose(frame);
}
