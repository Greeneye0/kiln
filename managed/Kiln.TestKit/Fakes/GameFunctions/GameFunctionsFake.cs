// SPDX-License-Identifier: MIT
// Offline TestKit fake of kiln.gate.functions v1 (Fakes/GameFunctions/): backs both Kiln.Hooks' GameFunctions
// (via GameFunctionsNative.UseForTests) and Kiln.Registry's Registries.GameFunctions (via GameFunctionsView.Override).
#pragma warning disable KILNX031
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Kiln.Registry;

namespace Kiln.TestKit;

internal sealed class GameFunctionsFake : IKitFake
{
    public string Service => "kiln.gate.functions";
    public void Register() { }
    public void Start(KilnHarness harness) { }
    public void BeforeStep(KilnHarness harness, ulong step) { }
    public void End(KilnHarness harness) => harness.GameFunctionsIfUsed?.End();

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new CoverageRow(
        "Game functions (KilnHarness.GameFunctions)",
        CoverageKind.RecordingFake,
        ["kiln.gate.functions"],
        "in-memory fake backing both Kiln.Hooks' GameFunctions and Registries.GameFunctions: seeds cataloged functions " +
        "and mid-function taps, enforces stability tiers and tap write masks, dispatches Before/Override/After/Observe " +
        "and tap chains (the latest override runs; a cancelled call runs only the After handlers it reached, as the " +
        "game does), answers IsResolved, reports override conflicts, refuses a function seeded unresolved or " +
        "unavailable as the game does, and revokes subscriptions on mod unload or harness disposal. Offline: the seeded " +
        "side, thread and capability (reported, not enforced), the physical hook and its checked install, native faults " +
        "(so no onDisabled callback)"));
}

internal sealed unsafe class KitGameFunctions : GameFunctionsView.IBackend
{
    internal sealed class TapRecord
    {
        public uint Index;
        public string Name = "";
        public string Symbol = "";
        public string Capability = "";
        public GameFunctionTapMode Mode;
        public bool Checked;
        public ulong ReadMask;
        public ulong WriteMask;
        public readonly List<TapSubRecord> Subs = [];
    }

    internal sealed class FuncRecord
    {
        public uint StableId;
        public string Id = "";
        public string Symbol = "";
        public string Capability = "";
        public string DisplayName = "";
        public GameFunctionSide Side;
        public GameFunctionThread Thread;
        public GameFunctionStability Stability;
        public GameFunctionModes Modes;
        public GameFunctionState State;
        public Func<long[], long>? CallHandler;
        public readonly List<EntrySubRecord> Subs = [];
        public readonly List<TapRecord> Taps = [];
    }

    internal sealed class EntrySubRecord
    {
        public ulong Handle;
        public ulong Owner;
        public string OwnerName = "";
        public uint Phase;
        public int Priority;
        public ulong Seq;
        public string Label = "";
        public delegate* unmanaged[Cdecl]<GameFunctionsNative.CallRaw*, void*, void> Fn;
        public void* User;
    }

    internal sealed class TapSubRecord
    {
        public ulong Handle;
        public ulong Owner;
        public string OwnerName = "";
        public uint Mode;
        public int Priority;
        public ulong Seq;
        public string Label = "";
        public delegate* unmanaged[Cdecl]<HooksNative.RegsRaw*, nuint, void*, void> Fn;
        public void* User;
    }

    private sealed class OrigScope
    {
        public GameFunctionsNative.CallRaw* Call;
        public HooksNative.CallFrame* Frame;
        public int ArgCount;
        public Func<long[], long>? Original;
        public bool Called;
    }

    private static readonly object TableGate = new();
    private static GameFunctionsNative.Table* _table;
    private static KitGameFunctions? _active;
    [ThreadStatic] private static OrigScope? _origScope;

    private readonly object _lock = new();
    private readonly List<FuncRecord> _funcs = [];
    private uint _nextStable = 0x001A0001u;
    private ulong _nextHandle = 1;
    private ulong _nextSeq = 1;

    internal KitGameFunctions()
    {
        EnsureTable();
        Volatile.Write(ref _active, this);
    }

    internal GameFunctionsNative.Table* TablePtr => _table;

    internal void End()
    {
        lock (_lock) _funcs.Clear();
        Interlocked.CompareExchange(ref _active, null, this);
    }

    internal void Add(
        string id,
        GameFunctionStability stability,
        GameFunctionModes modes,
        string? symbol,
        string? displayName,
        GameFunctionSide side,
        GameFunctionThread thread,
        string capability,
        GameFunctionState state,
        uint stableId)
    {
        lock (_lock)
        {
            if (_funcs.Any(f => f.Id == id))
                throw new ArgumentException($"game function '{id}' is already seeded", nameof(id));
            var sid = stableId != 0 ? stableId : _nextStable++;
            _funcs.Add(new FuncRecord
            {
                StableId = sid,
                Id = id,
                Symbol = string.IsNullOrEmpty(symbol) ? id.Replace('.', '/') : symbol,
                Capability = capability ?? "",
                DisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName.Trim() : DisplayNames.FromKilnName(id),
                Side = side,
                Thread = thread,
                Stability = stability,
                Modes = modes,
                State = state,
            });
        }
    }

    internal void AddTap(string functionId, string tapName, GameFunctionTapMode mode, ulong readMask, ulong writeMask,
        string? symbol, string capability, bool checkInstall)
    {
        lock (_lock)
        {
            var fn = _funcs.FirstOrDefault(f => f.Id == functionId)
                ?? throw new KeyNotFoundException($"game function '{functionId}' is not seeded");
            if (fn.Taps.Any(t => t.Name == tapName))
                throw new ArgumentException($"tap '{tapName}' is already seeded on '{functionId}'", nameof(tapName));
            fn.Taps.Add(new TapRecord
            {
                Index = (uint)fn.Taps.Count,
                Name = tapName,
                Symbol = string.IsNullOrEmpty(symbol) ? $"{fn.Symbol}#{tapName}" : symbol,
                Capability = string.IsNullOrEmpty(capability) ? fn.Capability : capability,
                Mode = mode,
                Checked = checkInstall,
                ReadMask = readMask,
                WriteMask = writeMask,
            });
        }
    }

    internal void SetCallHandler(string id, Func<long[], long>? handler)
    {
        lock (_lock)
        {
            var fn = _funcs.FirstOrDefault(f => f.Id == id)
                ?? throw new KeyNotFoundException($"game function '{id}' is not seeded");
            fn.CallHandler = handler;
        }
    }

    internal int SubscriberCount(string id)
    {
        lock (_lock) return _funcs.FirstOrDefault(f => f.Id == id)?.Subs.Count ?? 0;
    }

    internal int OverrideCount(string id)
    {
        lock (_lock) return _funcs.FirstOrDefault(f => f.Id == id)?.Subs.Count(s => s.Phase == (uint)GameFunctionPhase.Override) ?? 0;
    }

    internal long DispatchEntry(string id, Func<long[], long>? original, long[] args, nuint caller)
    {
        FuncRecord fn;
        EntrySubRecord[] before, overrides, after, observe;
        lock (_lock)
        {
            fn = _funcs.FirstOrDefault(f => f.Id == id)
                ?? throw new KeyNotFoundException($"game function '{id}' is not seeded");
            before = [.. fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.Before).OrderByDescending(s => s.Priority).ThenBy(s => s.Seq)];
            overrides = [.. fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.Override).OrderBy(s => s.Seq)];
            after = [.. fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.After).OrderBy(s => s.Priority).ThenByDescending(s => s.Seq)];
            observe = [.. fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.Observe).OrderByDescending(s => s.Priority).ThenBy(s => s.Seq)];
        }
        var argCount = Math.Min(args.Length, HooksNative.MaxPositions);
        var frame = default(HooksNative.CallFrame);
        var stackBuf = new ulong[16];
        for (var i = 0; i < argCount; i++)
        {
            if (i < 4) frame.Gpr[i] = unchecked((ulong)args[i]);
            else stackBuf[i - 4] = unchecked((ulong)args[i]);
        }

        fixed (ulong* sp = stackBuf)
        {
            frame.Stack = sp;
            var call = new GameFunctionsNative.CallRaw
            {
                Size = (uint)sizeof(GameFunctionsNative.CallRaw),
                Flags = 0,
                FuncId = fn.StableId,
                Frame = &frame,
                Caller = caller,
            };
            var cancelAllowed = fn.Modes.HasFlag(GameFunctionModes.Cancel);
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
                var orig = original ?? fn.CallHandler;
                if (overrides.Length > 0)
                {
                    var win = overrides[^1];
                    call.Flags |= GameFunctionsNative.CallOverridden;
                    call.Handle = win.Handle;
                    var scope = new OrigScope { Call = &call, Frame = &frame, ArgCount = argCount, Original = orig };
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
                else if (orig is not null)
                {
                    frame.Rax = unchecked((ulong)orig(ReadArgs(&frame, argCount)));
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
            return unchecked((long)frame.Rax);
        }
    }

    // As kiln.gate.functions: a cancelled call runs only the AFTERs it reached. An owner (not 0) with a BEFORE here was
    // reached when its first BEFORE in chain order ran (at or above the cancelling one), and then all its AFTERs run;
    // any other AFTER when it sits above the cancelling BEFORE (higher priority, or same priority and subscribed first).
    private static bool ReachedByCancel(EntrySubRecord a, EntrySubRecord[] before, int cancelIdx)
    {
        if (a.Owner != 0)
        {
            var first = Array.FindIndex(before, b => b.Owner == a.Owner);
            if (first >= 0) return first <= cancelIdx;
        }
        var c = before[cancelIdx];
        return a.Priority > c.Priority || (a.Priority == c.Priority && a.Seq < c.Seq);
    }

    internal Registers DispatchTap(string functionId, string tapName, Registers initial, nuint caller)
    {
        TapRecord tap;
        TapSubRecord[] subs;
        lock (_lock)
        {
            var fn = _funcs.FirstOrDefault(f => f.Id == functionId)
                ?? throw new KeyNotFoundException($"game function '{functionId}' is not seeded");
            tap = fn.Taps.FirstOrDefault(t => t.Name == tapName)
                ?? throw new KeyNotFoundException($"tap '{tapName}' is not seeded on '{functionId}'");
            subs = [.. tap.Subs.OrderByDescending(s => s.Priority).ThenBy(s => s.Seq)];
        }
        var raw = Unsafe.BitCast<Registers, HooksNative.RegsRaw>(initial);
        foreach (var s in subs)
        {
            var work = raw;
            s.Fn(&work, caller, s.User);
            if (s.Mode == (uint)GameFunctionTapMode.Modify)
                ApplyWriteMask(&raw, &work, tap.WriteMask);
        }
        return Unsafe.BitCast<HooksNative.RegsRaw, Registers>(raw);
    }

    private static long[] ReadArgs(HooksNative.CallFrame* frame, int count)
    {
        var arr = new long[count];
        for (var i = 0; i < count; i++)
            arr[i] = i < 4 ? unchecked((long)frame->Gpr[i]) : unchecked((long)frame->Stack[i - 4]);
        return arr;
    }

    private static void ApplyWriteMask(HooksNative.RegsRaw* dst, HooksNative.RegsRaw* src, ulong mask)
    {
        if (mask == 0) return;
        for (var i = 0; i < 16; i++)
        {
            if ((mask & (1UL << i)) != 0)
                Unsafe.CopyBlockUnaligned(dst->Xmm + i * 16, src->Xmm + i * 16, 16);
        }
        if ((mask & (1UL << 16)) != 0) dst->Rax = src->Rax;
        if ((mask & (1UL << 17)) != 0) dst->Rbx = src->Rbx;
        if ((mask & (1UL << 18)) != 0) dst->Rcx = src->Rcx;
        if ((mask & (1UL << 19)) != 0) dst->Rdx = src->Rdx;
        if ((mask & (1UL << 20)) != 0) dst->Rsi = src->Rsi;
        if ((mask & (1UL << 21)) != 0) dst->Rdi = src->Rdi;
        if ((mask & (1UL << 22)) != 0) dst->Rbp = src->Rbp;
        if ((mask & (1UL << 23)) != 0) dst->Rsp = src->Rsp;
        if ((mask & (1UL << 24)) != 0) dst->R8 = src->R8;
        if ((mask & (1UL << 25)) != 0) dst->R9 = src->R9;
        if ((mask & (1UL << 26)) != 0) dst->R10 = src->R10;
        if ((mask & (1UL << 27)) != 0) dst->R11 = src->R11;
        if ((mask & (1UL << 28)) != 0) dst->R12 = src->R12;
        if ((mask & (1UL << 29)) != 0) dst->R13 = src->R13;
        if ((mask & (1UL << 30)) != 0) dst->R14 = src->R14;
        if ((mask & (1UL << 31)) != 0) dst->R15 = src->R15;
        if ((mask & (1UL << 32)) != 0) dst->Rflags = src->Rflags;
        if ((mask & (1UL << 33)) != 0) dst->TrampolineRsp = src->TrampolineRsp;
        if ((mask & (1UL << 34)) != 0) dst->Rip = src->Rip;
    }

    // ---- GameFunctionsView.IBackend (Kiln.Registry) ----

    public int Count()
    {
        lock (_lock) return _funcs.Count;
    }

    public bool TryAt(uint index, out GameFunctionsView.EntryRaw entry)
    {
        lock (_lock)
        {
            if (index >= (uint)_funcs.Count) { entry = default; return false; }
            entry = ToRegistryEntry(_funcs[(int)index]);
            return true;
        }
    }

    public bool TryFind(string id, out GameFunctionsView.EntryRaw entry)
    {
        lock (_lock)
        {
            var fn = _funcs.FirstOrDefault(f => f.Id == id);
            if (fn is null) { entry = default; return false; }
            entry = ToRegistryEntry(fn);
            return true;
        }
    }

    public string? ReportJson()
    {
        lock (_lock)
        {
            var conflicts = new List<object>();
            var functions = new List<object>();
            int hooked = 0, subscribers = 0, overridesTotal = 0;
            foreach (var fn in _funcs)
            {
                var ovs = fn.Subs.Where(s => s.Phase == (uint)GameFunctionPhase.Override).OrderBy(s => s.Seq).ToList();
                subscribers += fn.Subs.Count + fn.Taps.Sum(t => t.Subs.Count);
                overridesTotal += ovs.Count;
                if (fn.Subs.Count > 0) hooked++;
                if (ovs.Count >= 2)
                {
                    var win = ovs[^1];
                    conflicts.Add(new
                    {
                        function = fn.Id,
                        displayName = fn.DisplayName,
                        symbol = fn.Symbol,
                        kind = "override",
                        winner = win.OwnerName,
                        winnerLabel = win.Label,
                        losers = ovs.Take(ovs.Count - 1).Select(l => new { owner = l.OwnerName, label = l.Label }).ToArray(),
                    });
                }
                if (fn.Subs.Count > 0 || fn.Taps.Any(t => t.Subs.Count > 0))
                {
                    functions.Add(new
                    {
                        id = fn.Id,
                        stableId = fn.StableId,
                        displayName = fn.DisplayName,
                        symbol = fn.Symbol,
                        capability = fn.Capability,
                        side = fn.Side.ToString().ToLowerInvariant(),
                        stability = fn.Stability.ToString().ToLowerInvariant(),
                        state = fn.Subs.Count > 0 ? "hooked" : fn.State.ToString().ToLowerInvariant(),
                        hooked = fn.Subs.Count > 0,
                        calls = 0,
                        faults = 0,
                        subscribers = fn.Subs.Select(s => new
                        {
                            owner = s.OwnerName,
                            phase = ((GameFunctionPhase)s.Phase).ToString().ToLowerInvariant(),
                            priority = s.Priority,
                            label = s.Label,
                        }).ToArray(),
                    });
                }
            }
            return JsonSerializer.Serialize(new
            {
                format = 1,
                counts = new
                {
                    registered = _funcs.Count,
                    resolved = _funcs.Count(f => f.State is GameFunctionState.Resolved or GameFunctionState.Hooked),
                    hooked,
                    subscribers,
                    overrides = overridesTotal,
                    conflicts = conflicts.Count,
                    calls = 0,
                    faults = 0,
                },
                functions,
                conflicts,
            });
        }
    }

    private static GameFunctionsView.EntryRaw ToRegistryEntry(FuncRecord fn)
    {
        var ov = fn.Subs.Count(s => s.Phase == (uint)GameFunctionPhase.Override);
        var state = fn.Subs.Count > 0 ? (uint)GameFunctionState.Hooked : (uint)fn.State;
        return new GameFunctionsView.EntryRaw(
            fn.Id,
            fn.DisplayName,
            (uint)fn.Stability,
            (uint)fn.Side,
            state,
            fn.Capability,
            fn.Subs.Count,
            ov,
            ov >= 2 ? 1 : 0);
    }

    // ---- Native kiln.gate.functions v1 table ----

    private static void EnsureTable()
    {
        if (_table != null) return;
        lock (TableGate)
        {
            if (_table != null) return;
            var t = (GameFunctionsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(GameFunctionsNative.Table));
            t->Header = new GameFunctionsNative.HeaderRaw
            {
                Size = (uint)sizeof(GameFunctionsNative.Table),
                Version = GameFunctionsNative.Version,
            };
            t->Find = &NativeFind;
            t->FindBySymbol = &NativeFindBySymbol;
            t->Info = &NativeInfo;
            t->Count = &NativeCount;
            t->At = &NativeAt;
            t->TapInfo = &NativeTapInfo;
            t->Subscribe = &NativeSubscribe;
            t->SubscribeTap = &NativeSubscribeTap;
            t->Unsubscribe = &NativeUnsubscribe;
            t->RevokeOwner = &NativeRevokeOwner;
            t->Call = &NativeCall;
            t->CallOriginal = &NativeCallOriginal;
            t->ReportJson = &NativeReportJson;
            t->State = &NativeState;
            t->TapState = &NativeTapState;
            _table = t;
        }
    }

    private static string Text(GameFunctionsNative.StrRaw s) =>
        s.Ptr == null || s.Len == 0 ? "" : Encoding.UTF8.GetString(s.Ptr, (int)s.Len);

    private static void CopyStr(byte* dst, int cap, string src)
    {
        var bytes = Encoding.UTF8.GetBytes(src);
        var n = Math.Min(bytes.Length, cap - 1);
        for (var i = 0; i < n; i++) dst[i] = bytes[i];
        dst[n] = 0;
    }

    private static void FillInfo(FuncRecord fn, GameFunctionsNative.InfoRaw* outInfo)
    {
        *outInfo = default;
        outInfo->Size = (uint)sizeof(GameFunctionsNative.InfoRaw);
        outInfo->StableId = fn.StableId;
        outInfo->Side = (uint)fn.Side;
        outInfo->Thread = (uint)fn.Thread;
        outInfo->Stability = (uint)fn.Stability;
        outInfo->Modes = (uint)fn.Modes;
        outInfo->TapCount = (uint)fn.Taps.Count;
        outInfo->State = fn.Subs.Count > 0 ? (uint)GameFunctionState.Hooked : (uint)fn.State;
        outInfo->SubscriberCount = (uint)fn.Subs.Count;
        var ov = fn.Subs.Count(s => s.Phase == (uint)GameFunctionPhase.Override);
        outInfo->OverrideCount = (uint)ov;
        outInfo->ConflictCount = ov >= 2 ? 1u : 0u;
        CopyStr(outInfo->Id, 96, fn.Id);
        CopyStr(outInfo->Symbol, 96, fn.Symbol);
        CopyStr(outInfo->Capability, 64, fn.Capability);
        CopyStr(outInfo->DisplayName, 96, fn.DisplayName);
    }

    private static void FillTap(FuncRecord fn, TapRecord tap, GameFunctionsNative.TapInfoRaw* outInfo)
    {
        *outInfo = default;
        outInfo->Size = (uint)sizeof(GameFunctionsNative.TapInfoRaw);
        outInfo->FuncId = fn.StableId;
        outInfo->TapIndex = tap.Index;
        outInfo->Mode = (uint)tap.Mode;
        outInfo->Checked = tap.Checked ? 1u : 0u;
        outInfo->State = tap.Subs.Count > 0 ? (uint)GameFunctionState.Hooked : (uint)GameFunctionState.Resolved;
        outInfo->SubscriberCount = (uint)tap.Subs.Count;
        outInfo->ReadMask = tap.ReadMask;
        outInfo->WriteMask = tap.WriteMask;
        CopyStr(outInfo->Name, 64, tap.Name);
        CopyStr(outInfo->Symbol, 96, tap.Symbol);
        CopyStr(outInfo->Capability, 64, tap.Capability);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeFind(GameFunctionsNative.StrRaw id, GameFunctionsNative.InfoRaw* outInfo)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.InfoRaw)) return GameFunctionsNative.InvalidArgument;
            var key = Text(id);
            lock (self._lock)
            {
                var fn = self._funcs.FirstOrDefault(f => f.Id == key);
                if (fn is null) return GameFunctionsNative.NotFound;
                FillInfo(fn, outInfo);
                return GameFunctionsNative.Ok;
            }
        }
        catch { return GameFunctionsNative.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeFindBySymbol(GameFunctionsNative.StrRaw sym, GameFunctionsNative.InfoRaw* outInfo)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.InfoRaw)) return GameFunctionsNative.InvalidArgument;
            var key = Text(sym);
            lock (self._lock)
            {
                var fn = self._funcs.FirstOrDefault(f => f.Symbol == key);
                if (fn is null) return GameFunctionsNative.NotFound;
                FillInfo(fn, outInfo);
                return GameFunctionsNative.Ok;
            }
        }
        catch { return GameFunctionsNative.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeInfo(uint stableId, GameFunctionsNative.InfoRaw* outInfo)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.InfoRaw)) return GameFunctionsNative.InvalidArgument;
            lock (self._lock)
            {
                var fn = self._funcs.FirstOrDefault(f => f.StableId == stableId);
                if (fn is null) return GameFunctionsNative.NotFound;
                FillInfo(fn, outInfo);
                return GameFunctionsNative.Ok;
            }
        }
        catch { return GameFunctionsNative.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NativeCount()
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return 0;
            lock (self._lock) return (uint)self._funcs.Count;
        }
        catch { return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeAt(uint index, GameFunctionsNative.InfoRaw* outInfo)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.InfoRaw)) return GameFunctionsNative.InvalidArgument;
            lock (self._lock)
            {
                if (index >= (uint)self._funcs.Count) return GameFunctionsNative.NotFound;
                FillInfo(self._funcs[(int)index], outInfo);
                return GameFunctionsNative.Ok;
            }
        }
        catch { return GameFunctionsNative.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeTapInfo(uint stableId, uint tapIndex, GameFunctionsNative.TapInfoRaw* outInfo)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            if (outInfo == null || outInfo->Size < (uint)sizeof(GameFunctionsNative.TapInfoRaw)) return GameFunctionsNative.InvalidArgument;
            lock (self._lock)
            {
                var fn = self._funcs.FirstOrDefault(f => f.StableId == stableId);
                if (fn is null || tapIndex >= (uint)fn.Taps.Count) return GameFunctionsNative.NotFound;
                FillTap(fn, fn.Taps[(int)tapIndex], outInfo);
                return GameFunctionsNative.Ok;
            }
        }
        catch { return GameFunctionsNative.Internal; }
    }

    /// <summary>As native: a function seeded unresolved (no address in this build) or unavailable (its capability off) is
    /// neither hooked by its first subscriber nor called (KILN_ERR_UNAVAILABLE).</summary>
    private static bool NotHookable(GameFunctionState state)
        => state is GameFunctionState.Unresolved or GameFunctionState.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeSubscribe(ulong owner, GameFunctionsNative.SubDescRaw* desc,
        delegate* unmanaged[Cdecl]<GameFunctionsNative.CallRaw*, void*, void> fn, void* user, ulong* outHandle)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            if (desc == null || desc->Size < GameFunctionsNative.DescV1Size || fn == null)
                return GameFunctionsNative.InvalidArgument;
            lock (self._lock)
            {
                var entry = self._funcs.FirstOrDefault(f => f.StableId == desc->FuncId);
                if (entry is null) return GameFunctionsNative.NotFound;
                if ((desc->Flags & GameFunctionsNative.SubAdvancedMod) != 0 && entry.Stability != GameFunctionStability.Advanced)
                    return GameFunctionsNative.ErrStabilityDenied;
                var req = desc->Phase switch
                {
                    (uint)GameFunctionPhase.Observe => GameFunctionModes.Observe,
                    (uint)GameFunctionPhase.Before => GameFunctionModes.Before,
                    (uint)GameFunctionPhase.After => GameFunctionModes.After,
                    (uint)GameFunctionPhase.Override => GameFunctionModes.Override,
                    _ => GameFunctionModes.None,
                };
                if (req == GameFunctionModes.None || !entry.Modes.HasFlag(req)) return GameFunctionsNative.ErrModeDenied;
                if (entry.Subs.Count == 0 && NotHookable(entry.State)) return GameFunctionsNative.Unavailable;
                var h = self._nextHandle++;
                var label = Text(desc->Label);
                entry.Subs.Add(new EntrySubRecord
                {
                    Handle = h,
                    Owner = owner,
                    OwnerName = KitBackend.Instance.OwnerName(owner),
                    Phase = desc->Phase,
                    Priority = desc->Priority,
                    Seq = self._nextSeq++,
                    Label = label.Length > 0 ? label : entry.Id,
                    Fn = fn,
                    User = user,
                });
                if (outHandle != null) *outHandle = h;
                return GameFunctionsNative.Ok;
            }
        }
        catch { return GameFunctionsNative.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeSubscribeTap(ulong owner, GameFunctionsNative.TapDescRaw* desc,
        delegate* unmanaged[Cdecl]<HooksNative.RegsRaw*, nuint, void*, void> fn, void* user, ulong* outHandle)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            if (desc == null || desc->Size < GameFunctionsNative.DescV1Size || fn == null)
                return GameFunctionsNative.InvalidArgument;
            if (desc->Mode != (uint)GameFunctionTapMode.Observe && desc->Mode != (uint)GameFunctionTapMode.Modify)
                return GameFunctionsNative.InvalidArgument;
            lock (self._lock)
            {
                var entry = self._funcs.FirstOrDefault(f => f.StableId == desc->FuncId);
                if (entry is null || desc->TapIndex >= (uint)entry.Taps.Count) return GameFunctionsNative.NotFound;
                if ((desc->Flags & GameFunctionsNative.SubAdvancedMod) != 0 && entry.Stability != GameFunctionStability.Advanced)
                    return GameFunctionsNative.ErrStabilityDenied;
                var tap = entry.Taps[(int)desc->TapIndex];
                if (desc->Mode == (uint)GameFunctionTapMode.Modify && tap.Mode != GameFunctionTapMode.Modify)
                    return GameFunctionsNative.ErrModeDenied;
                if (tap.Subs.Count == 0 && NotHookable(entry.State)) return GameFunctionsNative.Unavailable;
                var h = self._nextHandle++;
                var label = Text(desc->Label);
                tap.Subs.Add(new TapSubRecord
                {
                    Handle = h,
                    Owner = owner,
                    OwnerName = KitBackend.Instance.OwnerName(owner),
                    Mode = desc->Mode,
                    Priority = desc->Priority,
                    Seq = self._nextSeq++,
                    Label = label.Length > 0 ? label : $"{entry.Id}#{tap.Name}",
                    Fn = fn,
                    User = user,
                });
                if (outHandle != null) *outHandle = h;
                return GameFunctionsNative.Ok;
            }
        }
        catch { return GameFunctionsNative.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeUnsubscribe(ulong handle)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            lock (self._lock)
            {
                foreach (var f in self._funcs)
                {
                    if (f.Subs.RemoveAll(s => s.Handle == handle) > 0) return GameFunctionsNative.Ok;
                    foreach (var t in f.Taps)
                        if (t.Subs.RemoveAll(s => s.Handle == handle) > 0) return GameFunctionsNative.Ok;
                }
                return GameFunctionsNative.NotFound;
            }
        }
        catch { return GameFunctionsNative.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NativeRevokeOwner(ulong owner)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null || owner == 0) return 0;
            lock (self._lock)
            {
                uint removed = 0;
                foreach (var f in self._funcs)
                {
                    removed += (uint)f.Subs.RemoveAll(s => s.Owner == owner);
                    foreach (var t in f.Taps)
                        removed += (uint)t.Subs.RemoveAll(s => s.Owner == owner);
                }
                return removed;
            }
        }
        catch { return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeCall(ulong owner, uint stableId, HooksNative.CallFrame* frame)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            if (frame == null) return GameFunctionsNative.InvalidArgument;
            FuncRecord? fn;
            lock (self._lock) fn = self._funcs.FirstOrDefault(f => f.StableId == stableId);
            if (fn is null) return GameFunctionsNative.NotFound;
            if (!fn.Modes.HasFlag(GameFunctionModes.Call)) return GameFunctionsNative.ErrModeDenied;
            if (NotHookable(fn.State) || fn.CallHandler is null) return GameFunctionsNative.Unavailable;
            var args = ReadArgs(frame, frame->Stack != null ? HooksNative.MaxPositions : 4);
            frame->Rax = unchecked((ulong)fn.CallHandler(args));
            return GameFunctionsNative.Ok;
        }
        catch { return GameFunctionsNative.ErrFaulted; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeCallOriginal(GameFunctionsNative.CallRaw* call)
    {
        try
        {
            var sc = _origScope;
            if (sc is null || call == null || sc.Call != call || call->Reserved == null)
                return GameFunctionsNative.InvalidArgument;
            if (sc.Called) return GameFunctionsNative.Ok;
            sc.Called = true;
            call->Flags |= GameFunctionsNative.CallOrigCalled;
            if (sc.Original is not null)
                sc.Frame->Rax = unchecked((ulong)sc.Original(ReadArgs(sc.Frame, sc.ArgCount)));
            return GameFunctionsNative.Ok;
        }
        catch { return GameFunctionsNative.ErrFaulted; }
    }

    // state / tap_state: what info / tap_info report (0 for an unknown id or tap, as the core).
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NativeState(uint stableId)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return 0;
            GameFunctionsNative.InfoRaw info;
            lock (self._lock)
            {
                var fn = self._funcs.FirstOrDefault(f => f.StableId == stableId);
                if (fn is null) return 0;
                FillInfo(fn, &info);
            }
            return info.State;
        }
        catch { return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NativeTapState(uint stableId, uint tapIndex)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return 0;
            GameFunctionsNative.TapInfoRaw info;
            lock (self._lock)
            {
                var fn = self._funcs.FirstOrDefault(f => f.StableId == stableId);
                if (fn is null || tapIndex >= (uint)fn.Taps.Count) return 0;
                FillTap(fn, fn.Taps[(int)tapIndex], &info);
            }
            return info.State;
        }
        catch { return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeReportJson(byte* buf, nuint cap, nuint* outLen)
    {
        try
        {
            var self = Volatile.Read(ref _active);
            if (self is null) return GameFunctionsNative.Unavailable;
            if (buf == null && cap > 0) return GameFunctionsNative.InvalidArgument;
            var json = self.ReportJson() ?? "{}";
            var bytes = Encoding.UTF8.GetBytes(json);
            if (outLen != null) *outLen = (nuint)bytes.Length;
            if (cap > 0)
            {
                var n = (int)Math.Min((nuint)bytes.Length, cap - 1);
                bytes.AsSpan(0, n).CopyTo(new Span<byte>(buf, n));
                buf[n] = 0;
            }
            return (nuint)bytes.Length + 1 <= cap ? GameFunctionsNative.Ok : GameFunctionsNative.BufferTooSmall;
        }
        catch { return GameFunctionsNative.Internal; }
    }
}
