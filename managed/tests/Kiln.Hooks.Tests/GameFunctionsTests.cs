// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Kiln.Hooks.Tests;

/// <summary>Fake native kiln.gate.functions v1 table mirroring native/core/src/services/game_functions_core.cpp
/// semantics (lookup, phase dispatch, call_original, tap dispatch with write_mask, stability/mode checks, conflicts
/// report_json, and owner revocation) for managed unit tests.</summary>
internal static unsafe class FakeGameFunctions
{
    public sealed class TapEntry
    {
        public uint Index;
        public string Name = "";
        public string Symbol = "";
        public string Capability = "";
        public uint Mode = (uint)GameFunctionTapMode.Observe;
        public uint Checked;
        public uint State = (uint)GameFunctionState.Resolved;
        public ulong ReadMask = ulong.MaxValue;
        public ulong WriteMask;
        public nuint Address = unchecked((nuint)0x140010000UL);
        public nuint Rva = 0x10000;
        public readonly List<TapSub> Subs = [];
    }

    public sealed class FuncEntry
    {
        public uint StableId;
        public string Id = "";
        public string Symbol = "";
        public string Capability = "";
        public string DisplayName = "";
        public uint Side = (uint)GameFunctionSide.Both;
        public uint Thread = (uint)GameFunctionThread.Any;
        public uint Stability = (uint)GameFunctionStability.Advanced;
        public uint Modes = (uint)(GameFunctionModes.Call | GameFunctionModes.Observe | GameFunctionModes.Before |
                                   GameFunctionModes.After | GameFunctionModes.Cancel | GameFunctionModes.Override);
        public uint State = (uint)GameFunctionState.Resolved;
        public uint Flags;
        public nuint Address = unchecked((nuint)0x140008000UL);
        public nuint Rva = 0x8000;
        public readonly List<EntrySub> Subs = [];
        public readonly List<TapEntry> Taps = [];
        public Func<nint, int>? CallTarget;
    }

    public sealed class EntrySub
    {
        public ulong Handle;
        public ulong Owner;
        public string OwnerName = "";
        public uint Phase;
        public int Priority;
        public uint Flags;
        public ulong Seq;
        public string Label = "";
        public delegate* unmanaged[Cdecl]<GameFunctionsNative.CallRaw*, void*, void> Fn;
        public void* User;
        public delegate* unmanaged[Cdecl]<ulong, void*, void> OnDisabled;
    }

    public sealed class TapSub
    {
        public ulong Handle;
        public ulong Owner;
        public string OwnerName = "";
        public uint Mode;
        public int Priority;
        public uint Flags;
        public ulong Seq;
        public string Label = "";
        public delegate* unmanaged[Cdecl]<HooksNative.RegsRaw*, nuint, void*, void> Fn;
        public void* User;
        public delegate* unmanaged[Cdecl]<ulong, void*, void> OnDisabled;
    }

    private sealed class OrigScope
    {
        public GameFunctionsNative.CallRaw* Call;
        public HooksNative.CallFrame* Frame;
        public FakeTyped.Function? Original;
        public bool Called;
    }

    public sealed class NamedCallEntry
    {
        public uint FuncId;
        public string Name = "";
        public string DisplayName = "";
        public string Callee = "";
        public string Symbol = "";
        public string Reason = "";
        public readonly List<(string Owner, string Label, int Priority, bool NewestFirst)> Wrappers = [];
    }

    private static readonly object Gate = new();
    private static readonly List<FuncEntry> Funcs = [];
    private static readonly List<NamedCallEntry> NamedCalls = [];
    private static readonly Dictionary<ulong, string> OwnerNames = new();
    private static GameFunctionsNative.Table* _table;
    private static ulong _nextHandle = 1;
    private static ulong _nextSeq = 1;
    public static int SubscribeCalls;
    public static int SubscribeTapCalls;
    public static int CallCalls;
    public static int RevokeOwnerCalls;
    public static uint LastSubscribeFlags;
    public static int ForceSubscribeResult;
    public static int ForceUncheckedFor;
    public static int StateCalls;
    public static int ForceCallResult;
    public static string? ForceReportJson;
    public static int OriginalCalls;

    [ThreadStatic] private static OrigScope? _origScope;

    public static void Install()
    {
        lock (Gate)
        {
            Funcs.Clear();
            NamedCalls.Clear();
            OwnerNames.Clear();
            _nextHandle = 1;
            _nextSeq = 1;
            SubscribeCalls = 0;
            SubscribeTapCalls = 0;
            CallCalls = 0;
            RevokeOwnerCalls = 0;
            LastSubscribeFlags = 0;
            ForceSubscribeResult = 0;
            ForceUncheckedFor = 0;
            StateCalls = 0;
            ForceCallResult = 0;
            ForceReportJson = null;
            OriginalCalls = 0;
        }
        if (_table == null)
        {
            _table = (GameFunctionsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(GameFunctionsNative.Table));
            _table->Header = new GameFunctionsNative.HeaderRaw
            {
                Size = (uint)sizeof(GameFunctionsNative.Table),
                Version = GameFunctionsNative.Version,
            };
            _table->Find = &Find;
            _table->FindBySymbol = &FindBySymbol;
            _table->Info = &Info;
            _table->Count = &Count;
            _table->At = &At;
            _table->TapInfo = &TapInfo;
            _table->Subscribe = &Subscribe;
            _table->SubscribeTap = &SubscribeTap;
            _table->Unsubscribe = &Unsubscribe;
            _table->RevokeOwner = &RevokeOwner;
            _table->Call = &Call;
            _table->CallOriginal = &CallOriginal;
            _table->ReportJson = &ReportJson;
            _table->State = &State;
            _table->TapState = &TapState;
            _table->FindCall = &FindCall;
            _table->CallAt = &CallAt;
            _table->CallLink = &CallLink;
        }
        GameFunctionsNative.UseForTests(_table);
    }

    public static void Uninstall()
    {
        GameFunctionsNative.UseForTests(null);
        lock (Gate)
        {
            Funcs.Clear();
            NamedCalls.Clear();
            OwnerNames.Clear();
        }
    }

    public static void SetOwnerName(ulong owner, string name)
    {
        lock (Gate) OwnerNames[owner] = name;
    }

    public static FuncEntry Add(FuncEntry fn)
    {
        lock (Gate) Funcs.Add(fn);
        return fn;
    }

    public static NamedCallEntry Add(NamedCallEntry call)
    {
        lock (Gate) NamedCalls.Add(call);
        return call;
    }

    public static int ActiveSubCount(string id)
    {
        lock (Gate) return Funcs.First(f => f.Id == id).Subs.Count;
    }

    public static int ActiveTapSubCount(string id, string tapName)
    {
        lock (Gate) return Funcs.First(f => f.Id == id).Taps.First(t => t.Name == tapName).Subs.Count;
    }

    public static HooksNative.CallFrame DispatchEntry(string id, FakeTyped.Function? original,
        FakeTyped.Function? setup = null, ulong[]? stack = null, ulong caller = 0x140099990UL, bool nullStack = false)
    {
        FuncEntry fn;
        EntrySub[] before, overrides, after, observe;
        lock (Gate)
        {
            fn = Funcs.First(f => f.Id == id);
            before = [.. fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.Before).OrderByDescending(s => s.Priority).ThenBy(s => s.Seq)];
            overrides = [.. fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.Override).OrderBy(s => s.Seq)];
            after = [.. fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.After).OrderBy(s => s.Priority).ThenByDescending(s => s.Seq)];
            observe = [.. fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.Observe).OrderByDescending(s => s.Priority).ThenBy(s => s.Seq)];
        }
        var frame = default(HooksNative.CallFrame);
        var stackBuf = stack ?? new ulong[16];
        fixed (ulong* sp = stackBuf)
        {
            frame.Stack = nullStack ? null : sp;
            setup?.Invoke(&frame);

            var call = new GameFunctionsNative.CallRaw
            {
                Size = (uint)sizeof(GameFunctionsNative.CallRaw),
                Flags = 0,
                FuncId = fn.StableId,
                Frame = &frame,
                Caller = (nuint)caller,
            };
            var cancelAllowed = (fn.Modes & (uint)GameFunctionModes.Cancel) != 0;
            var cancelIdx = -1;

            for (var bi = 0; bi < before.Length; bi++)
            {
                var s = before[bi];
                call.Handle = s.Handle;
                call.Reserved = null;
                s.Fn(&call, s.User);
                if (cancelAllowed)
                {
                    if ((call.Flags & GameFunctionsNative.CallCancelled) != 0) { cancelIdx = bi; break; }
                }
                else
                {
                    call.Flags &= ~GameFunctionsNative.CallCancelled;
                }
            }

            if ((call.Flags & GameFunctionsNative.CallCancelled) == 0)
            {
                if (overrides.Length > 0)
                {
                    var win = overrides[^1];
                    call.Flags |= GameFunctionsNative.CallOverridden;
                    call.Handle = win.Handle;
                    var scope = new OrigScope { Call = &call, Frame = &frame, Original = original };
                    var prev = _origScope;
                    _origScope = scope;
                    call.Reserved = (void*)1;
                    try { win.Fn(&call, win.User); }
                    finally
                    {
                        call.Reserved = null;
                        _origScope = prev;
                    }
                }
                else
                {
                    Interlocked.Increment(ref OriginalCalls);
                    original?.Invoke(&frame);
                }
            }

            foreach (var s in after)
            {
                if (cancelIdx >= 0 && !ReachedByCancel(s, before, cancelIdx)) continue;
                call.Handle = s.Handle;
                call.Reserved = null;
                s.Fn(&call, s.User);
            }

            foreach (var s in observe)
            {
                var snap = frame;
                var snapStack = new ulong[stackBuf.Length];
                Array.Copy(stackBuf, snapStack, stackBuf.Length);
                fixed (ulong* ssp = snapStack)
                {
                    snap.Stack = ssp;
                    var obsCall = call;
                    obsCall.Frame = &snap;
                    obsCall.Handle = s.Handle;
                    obsCall.Reserved = null;
                    s.Fn(&obsCall, s.User);
                }
            }

            frame.Stack = null;
            return frame;
        }
    }

    // The core's cancel rule (kiln_gate_functions.h "Cancel"): only the AFTERs the call reached.
    private static bool ReachedByCancel(EntrySub a, EntrySub[] before, int cancelIdx)
    {
        if (a.Owner != 0)
        {
            var first = Array.FindIndex(before, b => b.Owner == a.Owner);
            if (first >= 0) return first <= cancelIdx;
        }
        var c = before[cancelIdx];
        return a.Priority > c.Priority || (a.Priority == c.Priority && a.Seq < c.Seq);
    }

    // What the core's disable_faulted does after a native fault in `handle`: switches it off with every other
    // subscription its owner holds on the same function (entry and taps), then calls each one's on_disabled (outside the
    // lock). Returns how many were switched off.
    public static int DisableFaulted(ulong handle)
    {
        var notify = new List<(ulong H, nint Fn, nint User)>();
        var removed = 0;
        lock (Gate)
        {
            foreach (var f in Funcs)
            {
                ulong owner = 0;
                var hit = false;
                foreach (var sub in f.Subs) if (sub.Handle == handle) { owner = sub.Owner; hit = true; }
                foreach (var t in f.Taps) foreach (var sub in t.Subs) if (sub.Handle == handle) { owner = sub.Owner; hit = true; }
                if (!hit) continue;
                bool Grouped(ulong h, ulong o) => h == handle || (owner != 0 && o == owner);
                foreach (var sub in f.Subs.Where(x => Grouped(x.Handle, x.Owner)))
                    if (sub.OnDisabled != null) notify.Add((sub.Handle, (nint)sub.OnDisabled, (nint)sub.User));
                foreach (var t in f.Taps)
                    foreach (var sub in t.Subs.Where(x => Grouped(x.Handle, x.Owner)))
                        if (sub.OnDisabled != null) notify.Add((sub.Handle, (nint)sub.OnDisabled, (nint)sub.User));
                removed = f.Subs.RemoveAll(x => Grouped(x.Handle, x.Owner));
                foreach (var t in f.Taps) removed += t.Subs.RemoveAll(x => Grouped(x.Handle, x.Owner));
                break;
            }
        }
        foreach (var (h, fn, user) in notify)
            ((delegate* unmanaged[Cdecl]<ulong, void*, void>)fn)(h, (void*)user);
        return removed;
    }

    public static HooksNative.RegsRaw DispatchTap(string id, string tapName, HooksNative.RegsRaw initial, ulong caller = 0x1400AAAA0UL)
    {
        TapEntry tap;
        TapSub[] subs;
        lock (Gate)
        {
            tap = Funcs.First(f => f.Id == id).Taps.First(t => t.Name == tapName);
            subs = [.. tap.Subs.OrderByDescending(s => s.Priority).ThenBy(s => s.Seq)];
        }
        var regs = initial;
        foreach (var s in subs)
        {
            var copy = regs;
            s.Fn(&copy, (nuint)caller, s.User);
            if (s.Mode == (uint)GameFunctionTapMode.Modify)
            {
                // Enforce write_mask for Rax (bit 16) and Rcx (bit 18) and Rdx (bit 19) for tests.
                if ((tap.WriteMask & (1UL << 16)) != 0) regs.Rax = copy.Rax;
                if ((tap.WriteMask & (1UL << 18)) != 0) regs.Rcx = copy.Rcx;
                if ((tap.WriteMask & (1UL << 19)) != 0) regs.Rdx = copy.Rdx;
            }
        }
        return regs;
    }

    private static string Text(GameFunctionsNative.StrRaw s) => s.Ptr == null || s.Len == 0 ? "" : Encoding.UTF8.GetString(s.Ptr, (int)s.Len);

    private static void CopyStr(byte* dst, int cap, string src)
    {
        var bytes = Encoding.UTF8.GetBytes(src);
        var n = Math.Min(bytes.Length, cap - 1);
        for (var i = 0; i < n; i++) dst[i] = bytes[i];
        dst[n] = 0;
    }

    private static void FillInfo(FuncEntry fn, GameFunctionsNative.InfoRaw* outInfo)
    {
        *outInfo = default;
        outInfo->Size = (uint)sizeof(GameFunctionsNative.InfoRaw);
        outInfo->StableId = fn.StableId;
        outInfo->Side = fn.Side;
        outInfo->Thread = fn.Thread;
        outInfo->Stability = fn.Stability;
        outInfo->Modes = fn.Modes;
        outInfo->TapCount = (uint)fn.Taps.Count;
        outInfo->State = fn.Subs.Count > 0 ? (uint)GameFunctionState.Hooked : fn.State;
        outInfo->SubscriberCount = (uint)fn.Subs.Count;
        var ov = fn.Subs.Count(s => s.Phase == (uint)GameFunctionPhase.Override);
        outInfo->OverrideCount = (uint)ov;
        outInfo->ConflictCount = ov >= 2 ? 1u : 0u;
        outInfo->Flags = fn.Flags;
        outInfo->Address = fn.Address;
        outInfo->Rva = fn.Rva;
        CopyStr(outInfo->Id, 96, fn.Id);
        CopyStr(outInfo->Symbol, 96, fn.Symbol);
        CopyStr(outInfo->Capability, 64, fn.Capability);
        CopyStr(outInfo->DisplayName, 96, fn.DisplayName);
    }

    private static void FillTap(FuncEntry fn, TapEntry tap, GameFunctionsNative.TapInfoRaw* outInfo)
    {
        *outInfo = default;
        outInfo->Size = (uint)sizeof(GameFunctionsNative.TapInfoRaw);
        outInfo->FuncId = fn.StableId;
        outInfo->TapIndex = tap.Index;
        outInfo->Mode = tap.Mode;
        outInfo->Checked = tap.Checked;
        outInfo->State = tap.Subs.Count > 0 ? (uint)GameFunctionState.Hooked : tap.State;
        outInfo->SubscriberCount = (uint)tap.Subs.Count;
        outInfo->ReadMask = tap.ReadMask;
        outInfo->WriteMask = tap.WriteMask;
        outInfo->Address = tap.Address;
        outInfo->Rva = tap.Rva;
        CopyStr(outInfo->Name, 64, tap.Name);
        CopyStr(outInfo->Symbol, 96, tap.Symbol);
        CopyStr(outInfo->Capability, 64, tap.Capability);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Find(GameFunctionsNative.StrRaw id, GameFunctionsNative.InfoRaw* outInfo)
    {
        if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.InfoRaw)) return GameFunctionsNative.InvalidArgument;
        var key = Text(id);
        lock (Gate)
        {
            var fn = Funcs.FirstOrDefault(f => f.Id == key);
            if (fn is null) return GameFunctionsNative.NotFound;
            FillInfo(fn, outInfo);
            return GameFunctionsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FindBySymbol(GameFunctionsNative.StrRaw sym, GameFunctionsNative.InfoRaw* outInfo)
    {
        if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.InfoRaw)) return GameFunctionsNative.InvalidArgument;
        var key = Text(sym);
        lock (Gate)
        {
            var fn = Funcs.FirstOrDefault(f => f.Symbol == key);
            if (fn is null) return GameFunctionsNative.NotFound;
            FillInfo(fn, outInfo);
            return GameFunctionsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(uint stableId, GameFunctionsNative.InfoRaw* outInfo)
    {
        if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.InfoRaw)) return GameFunctionsNative.InvalidArgument;
        lock (Gate)
        {
            var fn = Funcs.FirstOrDefault(f => f.StableId == stableId);
            if (fn is null) return GameFunctionsNative.NotFound;
            FillInfo(fn, outInfo);
            return GameFunctionsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint State(uint stableId)
    {
        lock (Gate)
        {
            StateCalls++;
            var fn = Funcs.FirstOrDefault(f => f.StableId == stableId);
            if (fn is null) return 0;
            return fn.Subs.Count > 0 ? (uint)GameFunctionState.Hooked : fn.State;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint TapState(uint stableId, uint tapIndex)
    {
        lock (Gate)
        {
            StateCalls++;
            var fn = Funcs.FirstOrDefault(f => f.StableId == stableId);
            if (fn is null || tapIndex >= (uint)fn.Taps.Count) return 0;
            var tap = fn.Taps[(int)tapIndex];
            return tap.Subs.Count > 0 ? (uint)GameFunctionState.Hooked : tap.State;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Count()
    {
        lock (Gate) return (uint)Funcs.Count;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int At(uint index, GameFunctionsNative.InfoRaw* outInfo)
    {
        if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.InfoRaw)) return GameFunctionsNative.InvalidArgument;
        lock (Gate)
        {
            if (index >= (uint)Funcs.Count) return GameFunctionsNative.NotFound;
            FillInfo(Funcs[(int)index], outInfo);
            return GameFunctionsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TapInfo(uint stableId, uint tapIndex, GameFunctionsNative.TapInfoRaw* outInfo)
    {
        if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.TapInfoRaw)) return GameFunctionsNative.InvalidArgument;
        lock (Gate)
        {
            var fn = Funcs.FirstOrDefault(f => f.StableId == stableId);
            if (fn is null || tapIndex >= (uint)fn.Taps.Count) return GameFunctionsNative.NotFound;
            FillTap(fn, fn.Taps[(int)tapIndex], outInfo);
            return GameFunctionsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, GameFunctionsNative.SubDescRaw* desc,
        delegate* unmanaged[Cdecl]<GameFunctionsNative.CallRaw*, void*, void> fn, void* user, ulong* outHandle)
    {
        if (desc == null || desc->Size < GameFunctionsNative.DescV1Size || fn == null)
            return GameFunctionsNative.InvalidArgument;
        lock (Gate)
        {
            SubscribeCalls++;
            LastSubscribeFlags = desc->Flags;
            if (ForceSubscribeResult != 0) return ForceSubscribeResult;
            if (ForceUncheckedFor > 0) { ForceUncheckedFor--; return HooksNative.Unchecked; }
            var entry = Funcs.FirstOrDefault(f => f.StableId == desc->FuncId);
            if (entry is null) return GameFunctionsNative.NotFound;
            var reqMode = desc->Phase switch
            {
                (uint)GameFunctionPhase.Observe => (uint)GameFunctionModes.Observe,
                (uint)GameFunctionPhase.Before => (uint)GameFunctionModes.Before,
                (uint)GameFunctionPhase.After => (uint)GameFunctionModes.After,
                (uint)GameFunctionPhase.Override => (uint)GameFunctionModes.Override,
                _ => 0u,
            };
            if (reqMode == 0 || (entry.Modes & reqMode) == 0) return GameFunctionsNative.ErrModeDenied;
            var h = _nextHandle++;
            var label = Text(desc->Label);
            entry.Subs.Add(new EntrySub
            {
                Handle = h,
                Owner = owner,
                OwnerName = OwnerNames.TryGetValue(owner, out var n) ? n : $"owner:{owner}",
                Phase = desc->Phase,
                Priority = desc->Priority,
                Flags = desc->Flags,
                Seq = _nextSeq++,
                Label = label.Length > 0 ? label : entry.Id,
                Fn = fn,
                User = user,
                OnDisabled = desc->Size >= (uint)sizeof(GameFunctionsNative.SubDescRaw) ? desc->OnDisabled : null,
            });
            if (outHandle != null) *outHandle = h;
            return GameFunctionsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeTap(ulong owner, GameFunctionsNative.TapDescRaw* desc,
        delegate* unmanaged[Cdecl]<HooksNative.RegsRaw*, nuint, void*, void> fn, void* user, ulong* outHandle)
    {
        if (desc == null || desc->Size < GameFunctionsNative.DescV1Size || fn == null)
            return GameFunctionsNative.InvalidArgument;
        lock (Gate)
        {
            SubscribeTapCalls++;
            LastSubscribeFlags = desc->Flags;
            if (ForceSubscribeResult != 0) return ForceSubscribeResult;
            if (ForceUncheckedFor > 0) { ForceUncheckedFor--; return HooksNative.Unchecked; }
            var entry = Funcs.FirstOrDefault(f => f.StableId == desc->FuncId);
            if (entry is null || desc->TapIndex >= (uint)entry.Taps.Count) return GameFunctionsNative.NotFound;
            var tap = entry.Taps[(int)desc->TapIndex];
            if (desc->Mode == (uint)GameFunctionTapMode.Modify && tap.Mode != (uint)GameFunctionTapMode.Modify)
                return GameFunctionsNative.ErrModeDenied;
            var h = _nextHandle++;
            var label = Text(desc->Label);
            tap.Subs.Add(new TapSub
            {
                Handle = h,
                Owner = owner,
                OwnerName = OwnerNames.TryGetValue(owner, out var n) ? n : $"owner:{owner}",
                Mode = desc->Mode,
                Priority = desc->Priority,
                Flags = desc->Flags,
                Seq = _nextSeq++,
                Label = label.Length > 0 ? label : $"{entry.Id}#{tap.Name}",
                Fn = fn,
                User = user,
                OnDisabled = desc->Size >= (uint)sizeof(GameFunctionsNative.TapDescRaw) ? desc->OnDisabled : null,
            });
            if (outHandle != null) *outHandle = h;
            return GameFunctionsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong handle)
    {
        lock (Gate)
        {
            foreach (var f in Funcs)
            {
                if (f.Subs.RemoveAll(s => s.Handle == handle) > 0) return GameFunctionsNative.Ok;
                foreach (var t in f.Taps)
                    if (t.Subs.RemoveAll(s => s.Handle == handle) > 0) return GameFunctionsNative.Ok;
            }
            return GameFunctionsNative.NotFound;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint RevokeOwner(ulong owner)
    {
        lock (Gate)
        {
            RevokeOwnerCalls++;
            uint n = 0;
            foreach (var f in Funcs)
            {
                n += (uint)f.Subs.RemoveAll(s => s.Owner == owner);
                foreach (var t in f.Taps)
                    n += (uint)t.Subs.RemoveAll(s => s.Owner == owner);
            }
            return n;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Call(ulong owner, uint stableId, HooksNative.CallFrame* frame)
    {
        if (frame == null) return GameFunctionsNative.InvalidArgument;
        FuncEntry? entry;
        int forced;
        lock (Gate)
        {
            CallCalls++;
            forced = ForceCallResult;
            entry = Funcs.FirstOrDefault(f => f.StableId == stableId);
        }
        if (forced != 0) return forced;
        if (entry is null) return GameFunctionsNative.NotFound;
        if ((entry.Modes & (uint)GameFunctionModes.Call) == 0) return GameFunctionsNative.ErrModeDenied;
        if (entry.CallTarget is null) return GameFunctionsNative.Unavailable;
        return entry.CallTarget((nint)frame);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CallOriginal(GameFunctionsNative.CallRaw* call)
    {
        var sc = _origScope;
        if (sc is null || call == null || sc.Call != call || call->Reserved == null)
            return GameFunctionsNative.InvalidArgument;
        if (sc.Called) return GameFunctionsNative.Ok;
        sc.Called = true;
        call->Flags |= GameFunctionsNative.CallOrigCalled;
        Interlocked.Increment(ref OriginalCalls);
        sc.Original?.Invoke(sc.Frame);
        return GameFunctionsNative.Ok;
    }

    private static int FillCall(NamedCallEntry? call, GameFunctionsNative.CallPointInfoRaw* info)
    {
        if (call is null) return GameFunctionsNative.NotFound;
        info->FuncId = call.FuncId;
        info->CallIndex = (uint)NamedCalls.Where(c => c.FuncId == call.FuncId).ToList().IndexOf(call);
        info->Available = call.Reason.Length == 0 ? 1u : 0u;
        info->Wrappers = (uint)call.Wrappers.Count;
        CopyStr(info->Name, 128, call.Name);
        CopyStr(info->DisplayName, 96, call.DisplayName);
        CopyStr(info->Callee, 96, call.Callee);
        CopyStr(info->Reason, 248, call.Reason);
        CopyStr(info->Symbol, 96, call.Symbol);
        return GameFunctionsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FindCall(GameFunctionsNative.StrRaw name, GameFunctionsNative.CallPointInfoRaw* info)
    {
        if (info == null || info->Size < (uint)sizeof(GameFunctionsNative.CallPointInfoRaw)) return GameFunctionsNative.InvalidArgument;
        var key = Text(name);
        lock (Gate) return FillCall(NamedCalls.FirstOrDefault(c => c.Name == key), info);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CallAt(uint stableId, uint index, GameFunctionsNative.CallPointInfoRaw* info)
    {
        if (info == null || info->Size < (uint)sizeof(GameFunctionsNative.CallPointInfoRaw)) return GameFunctionsNative.InvalidArgument;
        lock (Gate) return FillCall(NamedCalls.Where(c => c.FuncId == stableId).ElementAtOrDefault((int)index), info);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CallLink(GameFunctionsNative.StrRaw name, uint index, GameFunctionsNative.CallPointLinkRaw* link)
    {
        if (link == null || link->Size < (uint)sizeof(GameFunctionsNative.CallPointLinkRaw)) return GameFunctionsNative.InvalidArgument;
        var key = Text(name);
        lock (Gate)
        {
            var call = NamedCalls.FirstOrDefault(c => c.Name == key);
            if (call is null || index >= (uint)call.Wrappers.Count) return GameFunctionsNative.NotFound;
            var w = call.Wrappers[(int)index];
            link->Priority = w.Priority;
            link->NewestFirst = w.NewestFirst ? 1u : 0u;
            CopyStr(link->Owner, 64, w.Owner);
            CopyStr(link->Label, 96, w.Label);
            return GameFunctionsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReportJson(byte* buf, nuint cap, nuint* outLen)
    {
        string json;
        lock (Gate)
        {
            if (ForceReportJson is not null)
            {
                json = ForceReportJson;
            }
            else
            {
                var conflicts = new List<object>();
                foreach (var fn in Funcs)
                {
                    var ovs = fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.Override).OrderBy(s => s.Seq).ToList();
                    if (ovs.Count < 2) continue;
                    var win = ovs[^1];
                    var losers = ovs.Take(ovs.Count - 1).Select(l => new { owner = l.OwnerName, label = l.Label }).ToArray();
                    conflicts.Add(new
                    {
                        function = fn.Id,
                        displayName = fn.DisplayName,
                        symbol = fn.Symbol,
                        kind = "override",
                        winner = win.OwnerName,
                        winnerLabel = win.Label,
                        losers,
                    });
                }
                json = JsonSerializer.Serialize(new
                {
                    format = 1,
                    counts = new { registered = Funcs.Count, conflicts = conflicts.Count },
                    functions = Array.Empty<object>(),
                    conflicts,
                });
            }
        }
        var bytes = Encoding.UTF8.GetBytes(json);
        if (outLen != null) *outLen = (nuint)bytes.Length;
        if (buf == null && cap > 0) return GameFunctionsNative.InvalidArgument;
        if (cap > 0)
        {
            var n = (int)Math.Min((nuint)bytes.Length, cap - 1);
            bytes.AsSpan(0, n).CopyTo(new Span<byte>(buf, n));
            buf[n] = 0;
        }
        return (nuint)bytes.Length + 1 <= cap ? GameFunctionsNative.Ok : GameFunctionsNative.BufferTooSmall;
    }
}

[Collection("kiln.hooks state")]
public sealed unsafe class GameFunctionsTests : IDisposable
{
    private static int _seq;
    private readonly Func<string, ulong> _createOwner = HookCookies.CreateOwner;
    private readonly Func<string, bool> _rowOn = TypedHooks.SigRowOn;
    private readonly Action<string> _tick = TypedHooks.RequireTick;

    public GameFunctionsTests()
    {
        FakeRegistry.Install(typed: true);
        FakeGameFunctions.Install();
        HookCookies.CreateOwner = _ => 0x8000;
    }

    public void Dispose()
    {
        HookCookies.CreateOwner = _createOwner;
        TypedHooks.SigRowOn = _rowOn;
        TypedHooks.RequireTick = _tick;
        FakeGameFunctions.Uninstall();
        FakeRegistry.Uninstall();
    }

    private static ModContext MakeMod(string prefix, bool advanced = true, ulong owner = 0)
    {
        var n = Interlocked.Increment(ref _seq);
        var o = owner != 0 ? owner : (ulong)(900 + n);
        var id = $"{prefix}-{n}";
        FakeGameFunctions.SetOwnerName(o, $"mod:{id}");
        return TestMods.Make(id, advanced, o);
    }

    [Fact]
    public void AbiStructSizesAndOffsetsMatchKilnGateFunctionsHeader()
    {
        Assert.Equal(48, sizeof(GameFunctionsNative.CallRaw));
        Assert.Equal(4, (int)Marshal.OffsetOf<GameFunctionsNative.CallRaw>(nameof(GameFunctionsNative.CallRaw.Flags)));
        Assert.Equal(8, (int)Marshal.OffsetOf<GameFunctionsNative.CallRaw>(nameof(GameFunctionsNative.CallRaw.FuncId)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GameFunctionsNative.CallRaw>(nameof(GameFunctionsNative.CallRaw.Frame)));
        Assert.Equal(24, (int)Marshal.OffsetOf<GameFunctionsNative.CallRaw>(nameof(GameFunctionsNative.CallRaw.Caller)));
        Assert.Equal(32, (int)Marshal.OffsetOf<GameFunctionsNative.CallRaw>(nameof(GameFunctionsNative.CallRaw.Handle)));
        Assert.Equal(40, (int)Marshal.OffsetOf<GameFunctionsNative.CallRaw>(nameof(GameFunctionsNative.CallRaw.Reserved)));

        Assert.Equal(416, sizeof(GameFunctionsNative.InfoRaw));
        Assert.Equal(4, (int)Marshal.OffsetOf<GameFunctionsNative.InfoRaw>(nameof(GameFunctionsNative.InfoRaw.StableId)));
        Assert.Equal(48, (int)Marshal.OffsetOf<GameFunctionsNative.InfoRaw>(nameof(GameFunctionsNative.InfoRaw.Address)));
        Assert.Equal(64, (int)Marshal.OffsetOf<GameFunctionsNative.InfoRaw>(nameof(GameFunctionsNative.InfoRaw.Id)));
        Assert.Equal(160, (int)Marshal.OffsetOf<GameFunctionsNative.InfoRaw>(nameof(GameFunctionsNative.InfoRaw.Symbol)));
        Assert.Equal(256, (int)Marshal.OffsetOf<GameFunctionsNative.InfoRaw>(nameof(GameFunctionsNative.InfoRaw.Capability)));
        Assert.Equal(320, (int)Marshal.OffsetOf<GameFunctionsNative.InfoRaw>(nameof(GameFunctionsNative.InfoRaw.DisplayName)));

        Assert.Equal(288, sizeof(GameFunctionsNative.TapInfoRaw));
        Assert.Equal(32, (int)Marshal.OffsetOf<GameFunctionsNative.TapInfoRaw>(nameof(GameFunctionsNative.TapInfoRaw.ReadMask)));
        Assert.Equal(40, (int)Marshal.OffsetOf<GameFunctionsNative.TapInfoRaw>(nameof(GameFunctionsNative.TapInfoRaw.WriteMask)));
        Assert.Equal(64, (int)Marshal.OffsetOf<GameFunctionsNative.TapInfoRaw>(nameof(GameFunctionsNative.TapInfoRaw.Name)));
        Assert.Equal(128, (int)Marshal.OffsetOf<GameFunctionsNative.TapInfoRaw>(nameof(GameFunctionsNative.TapInfoRaw.Symbol)));
        Assert.Equal(224, (int)Marshal.OffsetOf<GameFunctionsNative.TapInfoRaw>(nameof(GameFunctionsNative.TapInfoRaw.Capability)));

        Assert.Equal(56, sizeof(GameFunctionsNative.SubDescRaw));
        Assert.Equal(24, (int)Marshal.OffsetOf<GameFunctionsNative.SubDescRaw>(nameof(GameFunctionsNative.SubDescRaw.Label)));
        Assert.Equal(40, (int)Marshal.OffsetOf<GameFunctionsNative.SubDescRaw>(nameof(GameFunctionsNative.SubDescRaw.DestroyUser)));

        Assert.Equal(56, sizeof(GameFunctionsNative.TapDescRaw));
        Assert.Equal(24, (int)Marshal.OffsetOf<GameFunctionsNative.TapDescRaw>(nameof(GameFunctionsNative.TapDescRaw.Label)));
        Assert.Equal(40, (int)Marshal.OffsetOf<GameFunctionsNative.TapDescRaw>(nameof(GameFunctionsNative.TapDescRaw.DestroyUser)));

        Assert.Equal(688, sizeof(GameFunctionsNative.CallPointInfoRaw));
        Assert.Equal(4, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.FuncId)));
        Assert.Equal(8, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.CallIndex)));
        Assert.Equal(12, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.CalleeId)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.Available)));
        Assert.Equal(20, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.Wrappers)));
        Assert.Equal(24, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.Name)));
        Assert.Equal(152, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.DisplayName)));
        Assert.Equal(248, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.Callee)));
        Assert.Equal(344, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.Reason)));
        Assert.Equal(592, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointInfoRaw>(nameof(GameFunctionsNative.CallPointInfoRaw.Symbol)));

        Assert.Equal(184, sizeof(GameFunctionsNative.CallPointLinkRaw));
        Assert.Equal(4, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointLinkRaw>(nameof(GameFunctionsNative.CallPointLinkRaw.Priority)));
        Assert.Equal(8, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointLinkRaw>(nameof(GameFunctionsNative.CallPointLinkRaw.NewestFirst)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointLinkRaw>(nameof(GameFunctionsNative.CallPointLinkRaw.Handle)));
        Assert.Equal(24, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointLinkRaw>(nameof(GameFunctionsNative.CallPointLinkRaw.Owner)));
        Assert.Equal(88, (int)Marshal.OffsetOf<GameFunctionsNative.CallPointLinkRaw>(nameof(GameFunctionsNative.CallPointLinkRaw.Label)));

        Assert.Equal(248, sizeof(GameFunctionsNative.Table));
        Assert.Equal(8, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.Find)));
        Assert.Equal(56, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.Subscribe)));
        Assert.Equal(88, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.Call)));
        Assert.Equal(144, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.ReportJson)));
        Assert.Equal(152, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.CallEx)));
        Assert.Equal(176, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.Address)));
        Assert.Equal(184, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.TapAddress)));
        Assert.Equal(192, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.PrepareCall)));
        Assert.Equal(200, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.NoteCallFault)));
        Assert.Equal(208, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.Wrap)));
        Assert.Equal(216, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.WrapCall)));
        Assert.Equal(224, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.FindCall)));
        Assert.Equal(232, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.CallAt)));
        Assert.Equal(240, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.CallLink)));
        Assert.Equal(248u, GameFunctionsNative.TableCallsSize);
        Assert.Equal(204, GameFunctionsNative.ErrUseSlowCall);
        Assert.Equal(4u, GameFunctionsNative.SubTypedIsolated);
    }

    [Fact]
    public void AllFindFindBySymbolAndFindTapReturnCatalogMetadata()
    {
        var fn = FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0001,
            Id = "combat.applyDamage",
            Symbol = "combat/ApplyDamage",
            Capability = "combat.damage",
            DisplayName = "Apply Damage",
            Side = (uint)GameFunctionSide.Server,
            Thread = (uint)GameFunctionThread.ServerTick,
            Stability = (uint)GameFunctionStability.Advanced,
        });
        fn.Taps.Add(new FakeGameFunctions.TapEntry
        {
            Index = 0,
            Name = "damageFinal",
            Symbol = "combat/DamageFinal",
            Capability = "combat.damage",
            Mode = (uint)GameFunctionTapMode.Modify,
            Checked = 1,
            ReadMask = 1UL << 16,
            WriteMask = 1UL << 16,
        });

        Assert.True(GameFunctions.Available);
        var all = GameFunctions.All();
        var item = Assert.Single(all);
        Assert.Equal("combat.applyDamage", item.Id);
        Assert.Equal(0x001A0001u, item.StableId);
        Assert.Equal("combat/ApplyDamage", item.Symbol);
        Assert.Equal("Apply Damage", item.DisplayName);
        Assert.Equal(GameFunctionSide.Server, item.Side);
        Assert.Equal(GameFunctionThread.ServerTick, item.Thread);
        Assert.Equal(GameFunctionStability.Advanced, item.Stability);
        Assert.Equal(1, item.TapCount);
        Assert.True(item.Resolved);

        Assert.Equal(item, GameFunctions.Find("combat.applyDamage"));
        Assert.Equal(item, GameFunctions.FindBySymbol("combat/ApplyDamage"));
        Assert.Null(GameFunctions.Find("no.such.func"));

        var tap = GameFunctions.FindTap("combat.applyDamage", "damageFinal");
        Assert.NotNull(tap);
        Assert.Equal(0x001A0001u, tap.FunctionId);
        Assert.Equal(0, tap.TapIndex);
        Assert.Equal("damageFinal", tap.Name);
        Assert.Equal("Damage Final", tap.DisplayName);  // every API type names its game thing (never null or empty)
        Assert.Equal(GameFunctionTapMode.Modify, tap.Mode);
        Assert.True(tap.Checked);
        Assert.Equal(1UL << 16, tap.WriteMask);
        Assert.Null(GameFunctions.FindTap("combat.applyDamage", "missingTap"));
    }

    [Fact]
    public void EntryPhasesRunInOrderMutateArgsAndReturnAndSupportCancel()
    {
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0002,
            Id = "combat.calcHit",
            Symbol = "combat/CalcHit",
            DisplayName = "Calc Hit",
            Stability = (uint)GameFunctionStability.Advanced,
        });

        var mod = MakeMod("gf-phases");
        var order = new List<string>();
        double observedF64 = 0;
        long observedRet = 0;
        nuint seenCaller = 0;
        uint seenFuncId = 0;

        try
        {
            var rBefore = TestMods.As(mod, () => GameFunctions.Before("combat.calcHit", (ref GameFunctionCall c) =>
            {
                order.Add("before");
                seenCaller = c.Caller;
                seenFuncId = c.FunctionId;
                c.SetArgInt(0, c.ArgInt(0) + 10);
                c.SetArgF32(1, c.ArgF32(1) * 2f);
                c.SetArgF64(2, c.ArgF64(2) + 1.5);
            }));
            var rOverride = TestMods.As(mod, () => GameFunctions.Override("combat.calcHit", (ref GameFunctionCall c) =>
            {
                order.Add("override-pre");
                Assert.True(c.Overridden);
                Assert.False(c.OriginalCalled);
                c.CallOriginal();
                Assert.True(c.OriginalCalled);
                c.SetRetInt(c.RetInt() + 100);
                order.Add("override-post");
            }));
            var rAfter = TestMods.As(mod, () => GameFunctions.After("combat.calcHit", (ref GameFunctionCall c) =>
            {
                order.Add("after");
                c.SetRetInt(c.RetInt() + 5);
            }));
            var rObserve = TestMods.As(mod, () => GameFunctions.Observe("combat.calcHit", (ref GameFunctionCall c) =>
            {
                order.Add("observe");
                observedF64 = c.ArgF64(2);
                observedRet = c.RetInt();
                c.SetRetInt(999999); // snapshot only; must not affect caller
            }));

            Assert.True(rBefore.Ok, rBefore.Reason);
            Assert.True(rOverride.Ok, rOverride.Reason);
            Assert.True(rAfter.Ok, rAfter.Reason);
            Assert.True(rObserve.Ok, rObserve.Reason);
            Assert.NotEqual(0u, FakeGameFunctions.LastSubscribeFlags & GameFunctionsNative.SubAdvancedMod);

            var frame = FakeGameFunctions.DispatchEntry(
                "combat.calcHit",
                f =>
                {
                    order.Add("original");
                    f->Rax = f->Gpr[0] + (ulong)(long)(*(float*)&f->Xmm[16]);
                },
                f =>
                {
                    f->Gpr[0] = 5;
                    *(float*)&f->Xmm[16] = 3.0f;
                    *(double*)&f->Xmm[32] = 2.0;
                },
                caller: 0x1400BEEF0);

            Assert.Equal(["before", "override-pre", "original", "override-post", "after", "observe"], order);
            Assert.Equal(unchecked((nuint)0x1400BEEF0UL), seenCaller);
            Assert.Equal(0x001A0002u, seenFuncId);
            Assert.Equal(3.5, observedF64);
            // (5 + 10) + (3.0 * 2) = 21 -> +100 -> +5 = 126
            Assert.Equal(126L, observedRet);
            Assert.Equal(126UL, frame.Rax);

            // Cancel from a higher-priority Before skips original & override.
            order.Clear();
            var rCancel = TestMods.As(mod, () => GameFunctions.Before("combat.calcHit", (ref GameFunctionCall c) =>
            {
                order.Add("cancel");
                c.SetRetInt(777);
                c.Cancel();
            }, priority: 50));
            Assert.True(rCancel.Ok, rCancel.Reason);
            var cancelled = FakeGameFunctions.DispatchEntry("combat.calcHit", f => order.Add("original"));
            Assert.Equal(782UL, cancelled.Rax); // 777 + 5 from After
            Assert.DoesNotContain("original", order);
            Assert.DoesNotContain("override-pre", order);

            rCancel.Handle!.Remove();
            rBefore.Handle!.Remove();
            rOverride.Handle!.Remove();
            rAfter.Handle!.Remove();
            rObserve.Handle!.Remove();
            Assert.Equal(0, FakeGameFunctions.ActiveSubCount("combat.calcHit"));
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    [Fact]
    public void ModsCanHookInternalAndServiceFunctionsWhileModesStillEnforceRefusals()
    {
        var intFn = FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0010,
            Id = "engine.internalTick",
            Symbol = "engine/InternalTick",
            DisplayName = "Internal Tick",
            Stability = (uint)GameFunctionStability.Internal,
            Modes = (uint)(GameFunctionModes.Observe | GameFunctionModes.Before),
        });
        intFn.Taps.Add(new FakeGameFunctions.TapEntry
        {
            Index = 0,
            Name = "inner",
            Symbol = "engine/InternalTap",
            Mode = (uint)GameFunctionTapMode.Observe,
            ReadMask = 1UL << 16,
            WriteMask = 0UL,
        });
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0011,
            Id = "ui.serviceFrame",
            Symbol = "ui/ServiceFrame",
            DisplayName = "Service Frame",
            Stability = (uint)GameFunctionStability.Service,
            Modes = (uint)(GameFunctionModes.Observe | GameFunctionModes.Before),
        });

        var mod = MakeMod("gf-stability");
        var refusedEvents = new List<HookRefusedEvent>();
        using var sub = TestMods.As(mod, () => Events.On<HookRefusedEvent>(e => refusedEvents.Add(e)));
        try
        {
            var rInt = TestMods.As(mod, () => GameFunctions.Observe("engine.internalTick", (ref GameFunctionCall _) => { }));
            Assert.True(rInt.Ok, rInt.Reason);
            Assert.NotNull(rInt.Handle);
            Assert.NotEqual(0u, FakeGameFunctions.LastSubscribeFlags & GameFunctionsNative.SubAdvancedMod);

            var rSvc = TestMods.As(mod, () => GameFunctions.Before("ui.serviceFrame", (ref GameFunctionCall _) => { }));
            Assert.True(rSvc.Ok, rSvc.Reason);
            Assert.NotNull(rSvc.Handle);

            var rTap = TestMods.As(mod, () => GameFunctions.TapObserve("engine.internalTick", "inner", (ref Registers _, nuint _) => { }));
            Assert.True(rTap.Ok, rTap.Reason);

            // Disallowed mode on a SERVICE entry is still refused and posts HookRefusedEvent.
            var rMode = TestMods.As(mod, () => GameFunctions.Override("ui.serviceFrame", (ref GameFunctionCall _) => { }));
            Assert.False(rMode.Ok);
            Assert.Null(rMode.Handle);
            Assert.Contains("mode denied", rMode.Reason, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(1, FakeGameFunctions.ActiveSubCount("engine.internalTick"));
            Assert.Equal(1, FakeGameFunctions.ActiveSubCount("ui.serviceFrame"));
            Assert.True(refusedEvents.Count == 0 || refusedEvents.All(e => e.Reason.Contains("mode denied", StringComparison.OrdinalIgnoreCase)));

            rInt.Handle!.Remove();
            rSvc.Handle!.Remove();
            rTap.Handle!.Remove();
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    [Fact]
    public void OrdinaryModCanSubscribeWithNormalModRestrictions()
    {
        var fn = FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0012,
            Id = "combat.openFunc",
            Symbol = "combat/OpenFunc",
            DisplayName = "Open Func",
            Stability = (uint)GameFunctionStability.Advanced,
        });
        var ordinary = MakeMod("ordinary", advanced: false);
        fn.Taps.Add(new FakeGameFunctions.TapEntry
        {
            Index = 0, Name = "tap", Symbol = "combat/OpenTap",
            Mode = (uint)GameFunctionTapMode.Modify, ReadMask = 1UL << 16, WriteMask = 1UL << 16,
        });
        TestMods.As(ordinary, () =>
        {
            Assert.True(GameFunctions.Observe("combat.openFunc", (ref GameFunctionCall _) => { }).Ok);
            Assert.True(GameFunctions.Override("combat.openFunc", (ref GameFunctionCall _) => { }).Ok);
            Assert.True(GameFunctions.TapObserve("combat.openFunc", "tap", (ref Registers _, nuint _) => { }).Ok);
            Assert.NotEqual(0u, FakeGameFunctions.LastSubscribeFlags & GameFunctionsNative.SubAdvancedMod);
        });
    }

    [Fact]
    public void TapObserveAndTapModifyDispatchAndDescriptorOverloadsWork()
    {
        var fn = FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0020,
            Id = "combat.damageCalc",
            Symbol = "combat/DamageCalc",
            DisplayName = "Damage Calc",
            Stability = (uint)GameFunctionStability.Advanced,
        });
        fn.Taps.Add(new FakeGameFunctions.TapEntry
        {
            Index = 0,
            Name = "finalMul",
            Symbol = "combat/DamageFinalMul",
            Mode = (uint)GameFunctionTapMode.Modify,
            ReadMask = (1UL << 16) | (1UL << 18),
            WriteMask = 1UL << 16, // Rax writable, Rcx read-only
        });

        var desc = new GameFunctionDescriptor(
            "combat.damageCalc", 0x001A0020, "combat/DamageCalc",
            GameFunctionSide.Server, GameFunctionThread.ServerTick,
            GameFunctionStability.Advanced, GameFunctionModes.Observe | GameFunctionModes.Override,
            "combat.damage", "Damage Calc");

        var mod = MakeMod("gf-taps");
        nuint obsCaller = 0;
        nuint obsRax = 0;
        try
        {
            var rMod = TestMods.As(mod, () => GameFunctions.TapModify(desc, "finalMul", (ref Registers regs, nuint caller) =>
            {
                regs.Rax = 420;
                regs.Rcx = 999; // outside writeMask; must be restored
            }, priority: 10));
            var rObs = TestMods.As(mod, () => GameFunctions.TapObserve(desc, "finalMul", (ref Registers regs, nuint caller) =>
            {
                obsCaller = caller;
                obsRax = regs.Rax;
                regs.Rax = 1; // observe cannot mutate
            }, priority: 0));
            Assert.True(rMod.Ok, rMod.Reason);
            Assert.True(rObs.Ok, rObs.Reason);

            var init = new HooksNative.RegsRaw { Rax = 100, Rcx = 55 };
            var after = FakeGameFunctions.DispatchTap("combat.damageCalc", "finalMul", init, caller: 0x1400CAFE0);
            Assert.Equal((nuint)420, after.Rax);
            Assert.Equal((nuint)55, after.Rcx);
            Assert.Equal((nuint)420, obsRax);
            Assert.Equal(unchecked((nuint)0x1400CAFE0UL), obsCaller);

            rMod.Handle!.Dispose();
            rObs.Handle!.Dispose();
            Assert.Equal(0, FakeGameFunctions.ActiveTapSubCount("combat.damageCalc", "finalMul"));
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    [Fact]
    public void CompetingOverridesAppearInConflictsAndUnloadRevokesSubscriptions()
    {
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0030,
            Id = "combat.meleeHit",
            Symbol = "combat/MeleeHit",
            DisplayName = "Melee Hit",
            Stability = (uint)GameFunctionStability.Advanced,
        });
        var modA = MakeMod("mod-alpha");
        var modB = MakeMod("mod-beta");
        try
        {
            var rA = TestMods.As(modA, () => GameFunctions.Override("combat.meleeHit", (ref GameFunctionCall c) => c.SetRetInt(1)));
            var rB = TestMods.As(modB, () => GameFunctions.Override("combat.meleeHit", (ref GameFunctionCall c) => c.SetRetInt(2)));
            Assert.True(rA.Ok && rB.Ok);

            var conflicts = GameFunctions.Conflicts();
            var c = Assert.Single(conflicts);
            Assert.Equal("combat.meleeHit", c.FunctionId);
            Assert.Equal("Melee Hit", c.DisplayName);
            Assert.Equal("combat/MeleeHit", c.Symbol);
            Assert.Equal("override", c.Kind);
            Assert.Equal($"mod:{modB.Info.Id}", c.Winner);
            Assert.Equal([$"mod:{modA.Info.Id}"], c.Losers);

            // Unload + retire modB: modB's override is revoked, conflict clears, modA's stays active.
            Assert.Null(TestMods.BeginUnload(modB));
            TestMods.Retire(modB);
            Assert.Equal(1, FakeGameFunctions.ActiveSubCount("combat.meleeHit"));
            Assert.Empty(GameFunctions.Conflicts());
            Assert.True(FakeGameFunctions.RevokeOwnerCalls > 0);
        }
        finally
        {
            TestMods.Retire(modA);
            TestMods.Retire(modB);
        }
    }

    [Fact]
    public void TypedHooksDetourUsesKilnHooksForUnregisteredOrNonAdvancedSymbols()
    {
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0041,
            Id = "ui.serviceOnly",
            Symbol = "test/ServiceOnly",
            DisplayName = "Service Only",
            Stability = (uint)GameFunctionStability.Service,
            Modes = (uint)GameFunctionModes.Override,
        });

        var unregistered = new SigDescriptor("modfrag/CustomFn", SigKind.Void, 0, false, SigInvoke.None);
        var serviceOnly = new SigDescriptor("test/ServiceOnly", SigKind.Void, 0, false, SigInvoke.None);
        FakeTyped.SymbolTable[unregistered.Symbol] = unchecked((nuint)0x140003100UL);
        FakeTyped.SymbolTable[serviceOnly.Symbol] = unchecked((nuint)0x140003200UL);

        var mod = MakeMod("typed-fallback");
        try
        {
            var r1 = TestMods.As(mod, () => TypedHooks.Detour(unregistered, _ => { }));
            Assert.True(r1.Ok, r1.Reason);
            Assert.Equal(1, FakeTyped.CheckedCalls);
            Assert.Equal(0, FakeGameFunctions.SubscribeCalls);

            var r2 = TestMods.As(mod, () => TypedHooks.Detour(serviceOnly, _ => { }));
            Assert.True(r2.Ok, r2.Reason);
            Assert.Equal(2, FakeTyped.CheckedCalls);
            Assert.Equal(0, FakeGameFunctions.SubscribeCalls);

            r1.Handle!.Remove();
            r2.Handle!.Remove();
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    // Kiln.Sigs' typed hooks promise a priority chain: every mod's handler runs, higher priority first, and
    // CallOriginal runs the rest of the chain (docs/kiln/services/hooks.md, "Typed hooks and calls"). A gameFunctions
    // override is later-wins (one handler runs), so a typed Detour of a cataloged function (items.getItemVolume and
    // weather.sampleAt allow overrides) must stay a kiln.hooks typed link.
    [Fact]
    public void TypedDetoursOfACatalogedOverrideFunctionStayKilnHooksLinksAndAllRun()
    {
        // the shipped catalog entry and the shipped Kiln.Sigs descriptor of the same function
        var cataloged = GameFunctions.Items.GetItemVolume;
        Assert.True(cataloged.Modes.HasFlag(GameFunctionModes.Override));
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = cataloged.StableId,
            Id = cataloged.Id,
            Symbol = cataloged.Symbol,
            DisplayName = cataloged.DisplayName,
            Stability = (uint)cataloged.Stability,
            Modes = (uint)cataloged.Modes,
        });
        var sig = Kiln.Sigs.Items.GetItemVolume.Descriptor;
        Assert.Equal(cataloged.Symbol, sig.Symbol);
        FakeTyped.SymbolTable[sig.Symbol] = unchecked((nuint)0x140005000UL);
        var modA = MakeMod("typed-chain-a");
        var modB = MakeMod("typed-chain-b");
        try
        {
            var ran = new List<string>();
            var hi = TestMods.As(modA, () => TypedHooks.Detour(sig, c => { ran.Add("hi"); c.CallOriginal(); }, priority: 10));
            Assert.True(hi.Ok, hi.Reason);
            Assert.Equal(10, FakeTyped.LastSig!.Priority);
            var lo = TestMods.As(modB, () => TypedHooks.Detour(sig, c => ran.Add("lo"), priority: 0));
            Assert.True(lo.Ok, lo.Reason);
            Assert.Equal(0, FakeTyped.LastSig!.Priority);

            // both are kiln.hooks typed links (each with its priority), none a gameFunctions override
            Assert.Equal(2, FakeTyped.CheckedCalls);
            Assert.Equal(0, FakeGameFunctions.SubscribeCalls);
            Assert.Empty(GameFunctions.Conflicts());
            var links = FakeRegistry.Live.Where(l => l.Kind == HookCookies.Typed).ToList();
            Assert.Equal(2, links.Count);

            // each link runs its own handler: neither replaces the other
            foreach (var link in links) FakeTyped.CallTyped(link, f => f->Rax = 5);
            Assert.Equal(["hi", "lo"], ran);
            hi.Handle!.Remove();
            lo.Handle!.Remove();
        }
        finally
        {
            TestMods.Retire(modA);
            TestMods.Retire(modB);
        }
    }

    // Kiln.Sigs' Invoke never calls a function whose row sig/<symbol> is off and checks the compiled descriptor against
    // the resolver's: it stays kiln.hooks' checked call, also for a cataloged advanced function (the catalog's own thread,
    // side and capability rules would refuse calls the typed API allows, e.g. weather.sampleAt on a joined client).
    [Fact]
    public void TypedInvokeOfACatalogedCallFunctionStaysAKilnHooksCheckedCall()
    {
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0091,
            Id = "math.triple",
            Symbol = "test/Triple",
            DisplayName = "Triple",
            Thread = (uint)GameFunctionThread.ServerTick,
            Stability = (uint)GameFunctionStability.Advanced,
            Modes = (uint)GameFunctionModes.Call,
            CallTarget = ptr =>
            {
                ((HooksNative.CallFrame*)ptr)->Rax = 1000;
                return GameFunctionsNative.Ok;
            },
        });
        var sig = new SigDescriptor("test/Triple", SigKind.S64, 8, false, SigInvoke.Any, new SigArg("a", SigKind.S64, 8));
        var address = unchecked((nuint)0x140005100UL);
        FakeTyped.SymbolTable[sig.Symbol] = address;
        FakeTyped.Functions[address] = f => f->Rax = f->Gpr[0] * 3;
        var mod = MakeMod("typed-invoke-chain");
        try
        {
            TypedHooks.SigRowOn = _ => true;
            var frame = default(SigFrame);
            frame.SetInt(0, 9);
            TestMods.As(mod, () => TypedHooks.Invoke(sig, ref frame));
            Assert.Equal(27UL, frame.RetInt);
            Assert.Equal(0, FakeGameFunctions.CallCalls);
            Assert.True(FakeTyped.ValidationCalls > 0);  // the compiled descriptor was checked against the resolver's

            TypedHooks.SigRowOn = _ => false;
            var off = default(SigFrame);
            var e = Assert.Throws<KilnUnavailableException>(() => TestMods.As(mod, () => TypedHooks.Invoke(sig, ref off)));
            Assert.Equal("sig/test/Triple", e.Capability);
            Assert.Equal(0, FakeGameFunctions.CallCalls);
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    [Fact]
    public void RejectsShortNativeTableHeaderAndGrowsReportJsonBufferBeyond4KiB()
    {
        var shortTable = (GameFunctionsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(GameFunctionsNative.Table));
        try
        {
            // Shorter than the v1 table (call_ex is the last v1 field); a 160-byte v1 table without state/tap_state is accepted.
            shortTable->Header = new GameFunctionsNative.HeaderRaw { Size = GameFunctionsNative.TableV1Size - 8, Version = GameFunctionsNative.Version };
            GameFunctionsNative.UseForTests(shortTable);
            Assert.False(GameFunctions.Available);
            Assert.Empty(GameFunctions.All());
            Assert.Null(GameFunctions.Find("combat.applyDamage"));
            Assert.Empty(GameFunctions.Conflicts());
        }
        finally
        {
            NativeMemory.Free(shortTable);
            FakeGameFunctions.Install();
        }

        // > 4096-byte report_json exercises the BufferTooSmall retry growth loop.
        var bigLosers = Enumerable.Range(0, 120).Select(i => new { owner = $"mod:loser-{i:D4}", label = $"label-{i:D4}-padding-padding-padding" }).ToArray();
        FakeGameFunctions.ForceReportJson = JsonSerializer.Serialize(new
        {
            format = 1,
            counts = new { registered = 1, conflicts = 1 },
            functions = Array.Empty<object>(),
            conflicts = new[]
            {
                new
                {
                    function = "combat.largeReport",
                    displayName = "Large Report",
                    symbol = "combat/LargeReport",
                    kind = "override",
                    winner = "mod:winner",
                    winnerLabel = "win",
                    losers = bigLosers,
                },
            },
        });
        Assert.True(FakeGameFunctions.ForceReportJson.Length > 4096);
        var parsed = Assert.Single(GameFunctions.Conflicts());
        Assert.Equal("combat.largeReport", parsed.FunctionId);
        Assert.Equal(120, parsed.Losers.Count);
    }

    [Fact]
    public void GameFunctionCallValidatesBoundsNullStackAndDefaultStruct()
    {
        Assert.Throws<InvalidOperationException>(() => _ = default(GameFunctionCall).FunctionId);
        Assert.Throws<InvalidOperationException>(() => default(GameFunctionCall).Cancel());
        Assert.Throws<InvalidOperationException>(() => default(GameFunctionCall).CallOriginal());
        Assert.Throws<InvalidOperationException>(() => default(GameFunctionCall).ArgInt(0));

        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0060,
            Id = "combat.stackBounds",
            Symbol = "combat/StackBounds",
            DisplayName = "Stack Bounds",
            Stability = (uint)GameFunctionStability.Advanced,
        });
        var mod = MakeMod("gf-bounds");
        try
        {
            var outOfRangeNeg = false;
            var outOfRangeHigh = false;
            var nullStackThrew = false;
            long readStack4 = 0;
            float readStack5 = 0;
            double readStack6 = 0;
            var r = TestMods.As(mod, () => GameFunctions.Before("combat.stackBounds", (ref GameFunctionCall c) =>
            {
                try { _ = c.ArgInt(-1); } catch (ArgumentOutOfRangeException) { outOfRangeNeg = true; }
                try { _ = c.ArgF64(20); } catch (ArgumentOutOfRangeException) { outOfRangeHigh = true; }
                if (c.ArgInt(0) == 1)
                {
                    try { _ = c.ArgInt(4); } catch (InvalidOperationException) { nullStackThrew = true; }
                }
                else
                {
                    readStack4 = c.ArgInt(4);
                    readStack5 = c.ArgF32(5);
                    readStack6 = c.ArgF64(6);
                    c.SetArgInt(4, readStack4 + 1);
                    c.SetArgF32(5, readStack5 + 0.5f);
                    c.SetArgF64(6, readStack6 + 2.25);
                }
            }));
            Assert.True(r.Ok, r.Reason);

            FakeGameFunctions.DispatchEntry("combat.stackBounds", null, f => f->Gpr[0] = 1, nullStack: true);
            Assert.True(outOfRangeNeg);
            Assert.True(outOfRangeHigh);
            Assert.True(nullStackThrew);

            var stack = new ulong[16];
            stack[0] = 100;
            stack[1] = BitConverter.SingleToUInt32Bits(1.5f);
            stack[2] = BitConverter.DoubleToUInt64Bits(3.5);
            FakeGameFunctions.DispatchEntry("combat.stackBounds", null, f => f->Gpr[0] = 2, stack: stack);
            Assert.Equal(100, readStack4);
            Assert.Equal(1.5f, readStack5);
            Assert.Equal(3.5, readStack6);
            Assert.Equal(101UL, stack[0]);
            Assert.Equal(2.0f, BitConverter.UInt32BitsToSingle((uint)stack[1]));
            Assert.Equal(5.75, BitConverter.UInt64BitsToDouble(stack[2]));
            r.Handle!.Remove();
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    [Fact]
    public void ThrowingHandlersRollBackMutationsAndRestoreNestedModContext()
    {
        var fn = FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0061,
            Id = "combat.faultIsolation",
            Symbol = "combat/FaultIsolation",
            DisplayName = "Fault Isolation",
            Stability = (uint)GameFunctionStability.Advanced,
        });
        fn.Taps.Add(new FakeGameFunctions.TapEntry
        {
            Index = 0,
            Name = "faultTap",
            Symbol = "combat/FaultTap",
            Mode = (uint)GameFunctionTapMode.Modify,
            ReadMask = 1UL << 16,
            WriteMask = 1UL << 16,
        });
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0062,
            Id = "combat.innerNested",
            Symbol = "combat/InnerNested",
            DisplayName = "Inner Nested",
            Stability = (uint)GameFunctionStability.Advanced,
        });

        var modA = MakeMod("gf-fault-a");
        var modB = MakeMod("gf-fault-b");
        try
        {
            // 1. Throwing Before rolls back mutated arg and Cancel() so original still runs unmodified.
            var rBefore = TestMods.As(modA, () => GameFunctions.Before("combat.faultIsolation", (ref GameFunctionCall c) =>
            {
                c.SetArgInt(0, 999);
                c.Cancel();
                throw new InvalidOperationException("before threw");
            }));
            ulong origSeenArg = 0;
            var f1 = FakeGameFunctions.DispatchEntry("combat.faultIsolation", f => { origSeenArg = f->Gpr[0]; f->Rax = 77; }, f => f->Gpr[0] = 12);
            Assert.Equal(12UL, origSeenArg);
            Assert.Equal(77UL, f1.Rax);
            rBefore.Handle!.Remove();

            // 2. Throwing Override BEFORE CallOriginal (even after bogus Cancel()) fails open to original.
            var rOvPre = TestMods.As(modA, () => GameFunctions.Override("combat.faultIsolation", (ref GameFunctionCall c) =>
            {
                c.Cancel();
                throw new InvalidOperationException("ov pre threw");
            }));
            var f2 = FakeGameFunctions.DispatchEntry("combat.faultIsolation", f => f->Rax = 88);
            Assert.Equal(88UL, f2.Rax);
            rOvPre.Handle!.Remove();

            // 3. Throwing Override AFTER CallOriginal restores original Rax and Xmm0R.
            var rOvPost = TestMods.As(modA, () => GameFunctions.Override("combat.faultIsolation", (ref GameFunctionCall c) =>
            {
                c.CallOriginal();
                c.SetRetInt(55555);
                c.SetRetF64(999.0);
                throw new InvalidOperationException("ov post threw");
            }));
            var f3 = FakeGameFunctions.DispatchEntry("combat.faultIsolation", f =>
            {
                f->Rax = 321;
                *(double*)f->Xmm0R = 12.5;
            });
            Assert.Equal(321UL, f3.Rax);
            Assert.Equal(12.5, *(double*)f3.Xmm0R);
            rOvPost.Handle!.Remove();

            // 4. Throwing After restores Rax and Xmm0R.
            var rAfter = TestMods.As(modA, () => GameFunctions.After("combat.faultIsolation", (ref GameFunctionCall c) =>
            {
                c.SetRetInt(11111);
                c.SetRetF32(77.0f);
                throw new InvalidOperationException("after threw");
            }));
            var f4 = FakeGameFunctions.DispatchEntry("combat.faultIsolation", f =>
            {
                f->Rax = 654;
                *(float*)f->Xmm0R = 4.25f;
            });
            Assert.Equal(654UL, f4.Rax);
            Assert.Equal(4.25f, *(float*)f4.Xmm0R);
            rAfter.Handle!.Remove();

            // 5. Throwing TapModify rolls back register mutation so write_mask does not commit partial state.
            var rTap = TestMods.As(modA, () => GameFunctions.TapModify("combat.faultIsolation", "faultTap", (ref Registers regs, nuint _) =>
            {
                regs.Rax = 9999;
                throw new InvalidOperationException("tap threw");
            }));
            var tapAfter = FakeGameFunctions.DispatchTap("combat.faultIsolation", "faultTap", new HooksNative.RegsRaw { Rax = 42 });
            Assert.Equal((nuint)42, tapAfter.Rax);
            rTap.Handle!.Remove();

            // 6. Nested dispatch restores ModContext.CurrentMod cleanly (never clears to null inside outer handler).
            ModContext? innerSeen = null;
            ModContext? outerAfterInner = null;
            var rInner = TestMods.As(modB, () => GameFunctions.Before("combat.innerNested", (ref GameFunctionCall _) =>
            {
                innerSeen = TestMods.Current;
            }));
            var rOuter = TestMods.As(modA, () => GameFunctions.Override("combat.faultIsolation", (ref GameFunctionCall c) =>
            {
                c.CallOriginal();
                outerAfterInner = TestMods.Current;
            }));
            var outerPre = TestMods.Current;
            FakeGameFunctions.DispatchEntry("combat.faultIsolation", _ => FakeGameFunctions.DispatchEntry("combat.innerNested", null));
            Assert.Same(modB, innerSeen);
            Assert.Same(modA, outerAfterInner);
            Assert.Same(outerPre, TestMods.Current);
            rOuter.Handle!.Remove();
            rInner.Handle!.Remove();
        }
        finally
        {
            TestMods.Retire(modA);
            TestMods.Retire(modB);
        }
    }

    [Fact]
    public void DescriptorWithStaleStableIdFallsBackToCanonicalId()
    {
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0080,
            Id = "combat.firstFn",
            Symbol = "combat/FirstFn",
            DisplayName = "First Fn",
            Stability = (uint)GameFunctionStability.Advanced,
        });
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0081,
            Id = "combat.secondFn",
            Symbol = "combat/SecondFn",
            DisplayName = "Second Fn",
            Stability = (uint)GameFunctionStability.Advanced,
        });

        // Stale descriptor claims secondFn's id with firstFn's stableId -> must resolve canonical secondFn.
        var stale = new GameFunctionDescriptor(
            "combat.secondFn", 0x001A0080, "combat/SecondFn",
            GameFunctionSide.Both, GameFunctionThread.Any,
            GameFunctionStability.Advanced, GameFunctionModes.Observe);

        var mod = MakeMod("gf-stale-desc");
        try
        {
            var r = TestMods.As(mod, () => GameFunctions.Observe(stale, (ref GameFunctionCall _) => { }));
            Assert.True(r.Ok, r.Reason);
            Assert.Equal(0, FakeGameFunctions.ActiveSubCount("combat.firstFn"));
            Assert.Equal(1, FakeGameFunctions.ActiveSubCount("combat.secondFn"));
            r.Handle!.Remove();
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    [Fact]
    public void GeneratedAdvancedDescriptorsWorkEndToEndWithObserveAndOverride()
    {
        var eqDesc = GameFunctions.Items.EquipItem;
        var volDesc = GameFunctions.Items.GetItemVolume;
        var weatherDesc = GameFunctions.Weather.SampleAt;
        var compDesc = GameFunctions.World.GetComponent;

        Assert.Equal("items.equipItem", eqDesc.Id);
        Assert.Equal(0x00360005u, eqDesc.StableId);
        Assert.Equal("items/EquipItem", eqDesc.Symbol);
        Assert.Equal(GameFunctionStability.Advanced, eqDesc.Stability);
        Assert.Equal("", eqDesc.Capability);

        Assert.Equal("items.getItemVolume", volDesc.Id);
        Assert.Equal("items/GetItemVolume", volDesc.Symbol);
        Assert.Equal(GameFunctionStability.Advanced, volDesc.Stability);
        Assert.True((volDesc.Modes & (GameFunctionModes.Observe | GameFunctionModes.Override)) ==
                    (GameFunctionModes.Observe | GameFunctionModes.Override));

        Assert.Equal("weather.sampleAt", weatherDesc.Id);
        Assert.Equal(GameFunctionThread.ServerTick, weatherDesc.Thread);
        Assert.Equal("weather.sample", weatherDesc.Capability);

        Assert.Equal("world.getComponent", compDesc.Id);
        Assert.Equal("", compDesc.Capability);

        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = volDesc.StableId,
            Id = volDesc.Id,
            Symbol = volDesc.Symbol,
            DisplayName = volDesc.DisplayName,
            Capability = volDesc.Capability,
            Side = (uint)volDesc.Side,
            Thread = (uint)volDesc.Thread,
            Stability = (uint)volDesc.Stability,
            Modes = (uint)volDesc.Modes,
        });
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = eqDesc.StableId,
            Id = eqDesc.Id,
            Symbol = eqDesc.Symbol,
            DisplayName = eqDesc.DisplayName,
            Capability = eqDesc.Capability,
            Side = (uint)eqDesc.Side,
            Thread = (uint)eqDesc.Thread,
            Stability = (uint)eqDesc.Stability,
            Modes = (uint)eqDesc.Modes,
        });

        var mod = MakeMod("gf-gen-desc");
        try
        {
            long observedVol = 0;
            bool overrideRan = false;
            var rObs = TestMods.As(mod, () => GameFunctions.Observe(volDesc, (ref GameFunctionCall c) =>
            {
                observedVol = c.RetInt();
            }));
            Assert.True(rObs.Ok, rObs.Reason);

            var rOv = TestMods.As(mod, () => GameFunctions.Override(volDesc, (ref GameFunctionCall c) =>
            {
                overrideRan = true;
                c.CallOriginal();
                c.SetRetInt(c.RetInt() + 10);
            }));
            Assert.True(rOv.Ok, rOv.Reason);

            var frame = FakeGameFunctions.DispatchEntry(volDesc.Id, f => f->Rax = 42);
            Assert.True(overrideRan);
            Assert.Equal(52UL, frame.Rax);
            Assert.Equal(52L, observedVol);

            long eqObservedSlot = 0;
            var rEqObs = TestMods.As(mod, () => GameFunctions.Observe(eqDesc, (ref GameFunctionCall c) =>
            {
                eqObservedSlot = c.ArgInt(2);
            }));
            Assert.True(rEqObs.Ok, rEqObs.Reason);
            FakeGameFunctions.DispatchEntry(eqDesc.Id, null, setup: f => f->Gpr[2] = 77);
            Assert.Equal(77L, eqObservedSlot);

            rEqObs.Handle!.Remove();
            rOv.Handle!.Remove();
            rObs.Handle!.Remove();
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    // KILN_HOOKS_ERR_UNCHECKED (kiln.hooks could not check every thread; nothing written): like a typed hook, the
    // subscription is accepted as Pending and tried again at later safe ticks, then refused after the last attempt.
    [Fact]
    public void UncheckedSubscriptionsArePendingAndRetriedAtSafeTicks()
    {
        var fn = FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A00F0,
            Id = "combat.retryHit",
            Symbol = "combat/RetryHit",
        });
        fn.Taps.Add(new FakeGameFunctions.TapEntry { Index = 0, Name = "scale", Symbol = "combat/RetryScale" });
        var mod = MakeMod("gf-unchecked");
        try
        {
            var ran = 0;
            FakeGameFunctions.ForceUncheckedFor = 1;
            var before = TestMods.As(mod, () => GameFunctions.Before("combat.retryHit", (ref GameFunctionCall _) => ran++));
            Assert.True(before.Ok, before.Reason);
            Assert.Equal(HookRegistrationState.Pending, before.Handle!.State);
            Assert.Equal(0, FakeGameFunctions.ActiveSubCount("combat.retryHit"));
            TestMods.DrainPending(mod);
            Assert.Equal(HookRegistrationState.Installed, before.Handle.State);
            Assert.Equal(1, FakeGameFunctions.ActiveSubCount("combat.retryHit"));
            FakeGameFunctions.DispatchEntry("combat.retryHit", null);
            Assert.Equal(1, ran);

            // a tap that needs the third attempt
            FakeGameFunctions.ForceUncheckedFor = 2;
            var tap = TestMods.As(mod, () => GameFunctions.TapObserve("combat.retryHit", "scale", (ref Registers _, nuint _) => { }));
            Assert.True(tap.Ok, tap.Reason);
            TestMods.DrainPending(mod);
            Assert.Equal(HookRegistrationState.Pending, tap.Handle!.State);
            TestMods.DrainPending(mod);
            Assert.Equal(HookRegistrationState.Installed, tap.Handle.State);
            Assert.Equal(1, FakeGameFunctions.ActiveTapSubCount("combat.retryHit", "scale"));

            // refused once the attempts are used up; nothing subscribed
            FakeGameFunctions.ForceUncheckedFor = 1000;
            var after = TestMods.As(mod, () => GameFunctions.After("combat.retryHit", (ref GameFunctionCall _) => { }));
            Assert.True(after.Ok, after.Reason);
            for (var i = 1; i < TypedHooks.CheckedInstallAttempts; i++) TestMods.DrainPending(mod);
            Assert.Equal(HookRegistrationState.Refused, after.Handle!.State);
            Assert.Contains("could not check every thread", after.Handle.Reason);
            Assert.Equal(1, FakeGameFunctions.ActiveSubCount("combat.retryHit"));

            // a pending subscription removed before its retry never installs
            FakeGameFunctions.ForceUncheckedFor = 1;
            var gone = TestMods.As(mod, () => GameFunctions.Observe("combat.retryHit", (ref GameFunctionCall _) => { }));
            gone.Handle!.Remove();
            TestMods.DrainPending(mod);
            Assert.Equal(HookRegistrationState.Removed, gone.Handle.State);
            Assert.Equal(1, FakeGameFunctions.ActiveSubCount("combat.retryHit"));

            // removing a completed pending handle removes the subscription it installed
            before.Handle.Remove();
            Assert.Equal(0, FakeGameFunctions.ActiveSubCount("combat.retryHit"));
            tap.Handle.Remove();
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    // on_disabled: Kiln switched the subscription off after a native fault (its own or a grouped partner's).
    [Fact]
    public void OnDisabledRunsForAFaultSwitchOffAsTheModAndNeverForRemove()
    {
        var fn = FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A00F1,
            Id = "combat.disHit",
            Symbol = "combat/DisHit",
        });
        fn.Taps.Add(new FakeGameFunctions.TapEntry { Index = 0, Name = "scale", Symbol = "combat/DisScale" });
        var mod = MakeMod("gf-disabled");
        var calls = new List<string>();
        ModContext? seen = null;
        try
        {
            var rB = TestMods.As(mod, () => GameFunctions.Before("combat.disHit", (ref GameFunctionCall _) => { }, 0,
                () => { calls.Add("before"); seen = TestMods.Current; }));
            var rA = TestMods.As(mod, () => GameFunctions.After("combat.disHit", (ref GameFunctionCall _) => { }, 0,
                () => calls.Add("after")));
            var rT = TestMods.As(mod, () => GameFunctions.TapObserve("combat.disHit", "scale", (ref Registers _, nuint _) => { }, 0,
                () => throw new InvalidOperationException("on-disabled boom")));
            var rPlain = TestMods.As(mod, () => GameFunctions.Observe("combat.disHit", (ref GameFunctionCall _) => { }));
            var rGone = TestMods.As(mod, () => GameFunctions.Observe("combat.disHit", (ref GameFunctionCall _) => { }, 0,
                () => calls.Add("removed")));
            Assert.True(rB.Ok && rA.Ok && rT.Ok && rPlain.Ok && rGone.Ok);
            Assert.Throws<ArgumentNullException>(() => TestMods.As(mod, () =>
                GameFunctions.After("combat.disHit", (ref GameFunctionCall _) => { }, 0, null!)));

            rGone.Handle!.Remove();
            Assert.Empty(calls);  // a removal never calls it

            // A native fault in the Before switches off the mod's whole group on the function (Before, After, tap, the
            // plain Observe); each that gave a callback gets it once, as the mod; a throwing one is caught.
            // DisabledDispatch must also drop every disabled cookie from EntrySubs/TapSubs so delegates do not leak.
            var entryBefore = GameFunctions.EntrySubCount;
            var tapBefore = GameFunctions.TapSubCount;
            Assert.Equal(4, FakeGameFunctions.DisableFaulted(rB.Handle!.Native));
            Assert.Equal(["before", "after"], calls);
            Assert.Same(mod, seen);
            Assert.Equal(0, FakeGameFunctions.ActiveSubCount("combat.disHit"));
            Assert.Equal(entryBefore - 3, GameFunctions.EntrySubCount);
            Assert.Equal(tapBefore - 1, GameFunctions.TapSubCount);
            rB.Handle.Remove();
            rA.Handle!.Remove();
            rT.Handle!.Remove();
            rPlain.Handle!.Remove();
            Assert.Equal(["before", "after"], calls);
        }
        finally
        {
            TestMods.Retire(mod);
        }
    }

    [Fact]
    public void NamedCallsAreReadWithTheirReasonAndTheirWrappers()
    {
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry { StableId = 0x001A0101, Id = "players.gravity", Symbol = "players/Gravity" });
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry { StableId = 0x001A0102, Id = "players.motion", Symbol = "players/Motion" });
        var speed = FakeGameFunctions.Add(new FakeGameFunctions.NamedCallEntry
        {
            FuncId = 0x001A0101, Name = "players.gravity#terminalSpeed", DisplayName = "Gravity System: Terminal Fall Speed",
            Callee = "players.terminalFallSpeed", Symbol = "players/Gravity.TerminalSpeedCall",
        });
        speed.Wrappers.Add(("mod:first", "slow fall", 10, false));
        speed.Wrappers.Add(("mod:second", "", -5, true));
        FakeGameFunctions.Add(new FakeGameFunctions.NamedCallEntry
        {
            FuncId = 0x001A0101, Name = "players.gravity#nextRow", Callee = "world.iterNext", Reason = "not found in this game build",
        });

        var calls = GameFunctions.NamedCalls("players.gravity");
        Assert.Equal(["players.gravity#terminalSpeed", "players.gravity#nextRow"], calls.Select(c => c.Name));
        Assert.All(calls, c => Assert.Equal("players.gravity", c.FunctionId));
        Assert.True(calls[0].Available);
        Assert.Equal("", calls[0].Reason);
        Assert.Equal(2, calls[0].WrapperCount);
        Assert.Equal("Gravity System: Terminal Fall Speed", calls[0].DisplayName);
        Assert.Equal("players.terminalFallSpeed", calls[0].CalleeId);
        Assert.Equal("players/Gravity.TerminalSpeedCall", calls[0].Symbol);
        Assert.Equal("", calls[1].Symbol);  // an older core fills nothing there
        Assert.False(calls[1].Available);
        Assert.Equal("not found in this game build", calls[1].Reason);
        Assert.NotEmpty(calls[1].DisplayName);  // the core sent none
        Assert.Empty(GameFunctions.NamedCalls("players.motion"));
        Assert.Empty(GameFunctions.NamedCalls("players.unknown"));

        Assert.Equal("players.terminalFallSpeed", GameFunctions.FindNamedCall("players.gravity#terminalSpeed")!.CalleeId);
        Assert.Null(GameFunctions.FindNamedCall("players.gravity#noSuchCall"));
        Assert.Throws<ArgumentException>(() => GameFunctions.FindNamedCall(""));

        var wrappers = GameFunctions.NamedCallWrappers("players.gravity#terminalSpeed");
        Assert.Equal([("mod:first", "slow fall", 10, false), ("mod:second", "", -5, true)],
            wrappers.Select(w => (w.Owner, w.Label, w.Priority, w.NewestFirst)));
        Assert.Empty(GameFunctions.NamedCallWrappers("players.gravity#nextRow"));

        // a refused wrapper is in the report, and is no override conflict
        FakeGameFunctions.ForceReportJson = """
            {"format":1,"conflicts":[{"function":"players.gravity","kind":"call","call":"players.gravity#nextRow","winner":"",
             "losers":["mod:first"],"reason":"not found in this game build"}]}
            """;
        Assert.Empty(GameFunctions.Conflicts());

        // a core from before the named calls: no names, and nothing past its table is read
        var t = GameFunctionsNative.T;
        var old = *t;
        old.Header.Size = 216;
        try
        {
            GameFunctionsNative.UseForTests(&old);
            Assert.True(GameFunctions.Available);
            Assert.Empty(GameFunctions.NamedCalls("players.gravity"));
            Assert.Null(GameFunctions.FindNamedCall("players.gravity#terminalSpeed"));
            Assert.Empty(GameFunctions.NamedCallWrappers("players.gravity#terminalSpeed"));
        }
        finally
        {
            GameFunctionsNative.UseForTests(t);
        }
    }

    [Fact]
    public void IsResolvedReadsTheLockFreeStateAndFallsBackToInfoOnAnOlderTable()
    {
        const GameFunctionModes modes = GameFunctionModes.Before;
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry { StableId = 0x001A00F2, Id = "combat.resHit", Symbol = "combat/ResHit" });
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A00F3, Id = "combat.unresHit", Symbol = "combat/UnresHit", State = (uint)GameFunctionState.Unresolved,
        });
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A00F4, Id = "combat.offHit", Symbol = "combat/OffHit", State = (uint)GameFunctionState.Unavailable,
        });
        GameFunctionDescriptor D(string id, uint sid) =>
            new(id, sid, "", GameFunctionSide.Both, GameFunctionThread.Any, GameFunctionStability.Advanced, modes);
        var res = D("combat.resHit", 0x001A00F2);
        var unres = D("combat.unresHit", 0x001A00F3);
        var off = D("combat.offHit", 0x001A00F4);
        var unknown = D("combat.noSuchHit", 0x001A0FFF);

        Assert.True(GameFunctions.IsResolved(res));
        Assert.True(FakeGameFunctions.StateCalls > 0);  // the lock-free entry, not info()
        Assert.False(GameFunctions.IsResolved(unres));
        Assert.False(GameFunctions.IsResolved(off));
        Assert.False(GameFunctions.IsResolved(unknown));
        Assert.True(GameFunctions.IsResolved("combat.resHit"));
        Assert.False(GameFunctions.IsResolved("combat.offHit"));
        Assert.False(GameFunctions.IsResolved("combat.noSuchHit"));

        // A 176-byte table (pre-address tail) still reports HasState == true.
        var t = GameFunctionsNative.T;
        var mid = *t;
        mid.Header.Size = GameFunctionsNative.TableV1StateSize;
        try
        {
            GameFunctionsNative.UseForTests(&mid);
            Assert.True(GameFunctionsNative.HasState(GameFunctionsNative.T));
            FakeGameFunctions.StateCalls = 0;
            Assert.True(GameFunctions.IsResolved(res));
            Assert.True(FakeGameFunctions.StateCalls > 0);
        }
        finally
        {
            GameFunctionsNative.UseForTests(t);
        }

        // A core from before state(): a 160-byte table answers the same through info().
        var old = *t;
        old.Header.Size = GameFunctionsNative.TableV1Size;
        try
        {
            GameFunctionsNative.UseForTests(&old);
            Assert.False(GameFunctionsNative.HasState(GameFunctionsNative.T));
            FakeGameFunctions.StateCalls = 0;
            Assert.True(GameFunctions.IsResolved(res));
            Assert.False(GameFunctions.IsResolved(unres));
            Assert.False(GameFunctions.IsResolved(off));
            Assert.Equal(0, FakeGameFunctions.StateCalls);  // not read past the table's size
        }
        finally
        {
            GameFunctionsNative.UseForTests(t);
        }
    }

    [Fact]
    public void UnwindingAndTheNewAbiLayoutsMatchTheHeader()
    {
        var raw = new GameFunctionsNative.CallRaw
        {
            Size = (uint)sizeof(GameFunctionsNative.CallRaw),
            Flags = GameFunctionsNative.CallUnwinding,
        };
        Assert.True(new GameFunctionCall(&raw).Unwinding);
        raw.Flags = GameFunctionsNative.CallCancelled;
        Assert.False(new GameFunctionCall(&raw).Unwinding);
        Assert.Equal(8u, GameFunctionsNative.CallUnwinding);

        Assert.Equal(56, sizeof(GameFunctionsNative.SubDescRaw));
        Assert.Equal(56, sizeof(GameFunctionsNative.TapDescRaw));
        Assert.Equal(48, (int)Marshal.OffsetOf<GameFunctionsNative.SubDescRaw>(nameof(GameFunctionsNative.SubDescRaw.OnDisabled)));
        Assert.Equal(48, (int)Marshal.OffsetOf<GameFunctionsNative.TapDescRaw>(nameof(GameFunctionsNative.TapDescRaw.OnDisabled)));
        Assert.Equal(248, sizeof(GameFunctionsNative.Table));
        Assert.Equal(160, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.State)));
        Assert.Equal(168, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.TapState)));
        Assert.Equal(176, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.Address)));
        Assert.Equal(184, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.TapAddress)));
        Assert.Equal(192, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.PrepareCall)));
        Assert.Equal(200, (int)Marshal.OffsetOf<GameFunctionsNative.Table>(nameof(GameFunctionsNative.Table.NoteCallFault)));
    }
}
