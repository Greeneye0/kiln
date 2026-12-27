// SPDX-License-Identifier: MIT
// Managed tests for Ui.NativePanel (kiln.ui.native, Step 1): ABI layout checks, zero-cost idle, before/after and
// multi-owner ordering, all widgets, thrown C# exception survival, unclosed widget auto-cleanup, 17-hint guard,
// owner unload inside its own callback, wrong-thread and after-callback refusal, recorded list replay, and measured
// C# callback vs native recorded-list timing comparison.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

// outside the Kiln namespace so the assembly's Kiln.Ui namespace does not shadow the Kiln.Ui static class
namespace NativePanelTestSuite;

[Collection(Kiln.FakeUi.UiSerial.Name)]
public sealed unsafe class NativePanelTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    // In-process fake implementing the full kiln_ui_native.h v1 C ABI semantics, including LIFO unwind stack and
    // 16-entry key-hint count restoration, so managed interop + UiModCalls + attribution are exercised end-to-end.
    private sealed class FakeNativeState
    {
        public readonly object Gate = new();
        public readonly List<Entry> Entries = [];
        public readonly Stack<string> OpenScopes = new();
        public readonly List<string> Events = [];
        public bool RecordEvents = true;
        public ulong NextHandle = 1;
        public uint HookedMask;
        public int HookCalls, UnhookCalls;
        public byte HintCount;
        public ulong CallbackRuns, ListReplays, CallbackNs, ListNs, AutoClosed, HintsRestored;
        public ulong Faults = 0;
        public int DrawOps, TextReleases;
        public uint LastStyle;
        public int ActiveThreadId;
        public bool InPass;
        public string LastEditText = "";

        public sealed class Entry
        {
            public ulong Handle, Owner;
            public uint Part, Phase;
            public int Order;
            public bool IsList;
            public delegate* unmanaged[Cdecl]<NativeUiNative.PassInfo*, void*, void> Fn;
            public void* User;
            public delegate* unmanaged[Cdecl]<void*, void> Release;
            public List<(NativeUiNative.Cmd Cmd, string Text)> Cmds = [];
            public bool Active = true;
        }

        public void Emit(string s)
        {
            if (RecordEvents) Events.Add(s);
        }
    }

    private static FakeNativeState? _state;
    private static NativeUiNative.Table _table;
    private readonly NativeUiNative.Table* _prevTable;

    public NativePanelTests(ITestOutputHelper output)
    {
        _output = output;
        _state = new FakeNativeState();
        _table = new NativeUiNative.Table
        {
            Header = new ServiceHeader { Size = (uint)sizeof(NativeUiNative.Table), Version = 1 },
            Status = &F_Status,
            Subscribe = &F_Subscribe,
            Unsubscribe = &F_Unsubscribe,
            ListPasses = &F_ListPasses,
            ListSet = &F_ListSet,
            ListUpdate = &F_ListUpdate,
            ListRemove = &F_ListRemove,
            ListCount = &F_ListCount,
            BeginLayer = &F_BeginLayer,
            EndLayer = &F_EndLayer,
            BeginBox = &F_BeginBox,
            EndBox = &F_EndBox,
            DrawRect = &F_DrawRect,
            DrawFancyBox = &F_DrawFancyBox,
            DrawNineSlice = &F_DrawNineSlice,
            DrawText = &F_DrawText,
            MeasureText = &F_MeasureText,
            DrawImage = &F_DrawImage,
            DrawImageRef = &F_DrawImageRef,
            ResolveImage = &F_ResolveImage,
            DrawButton = &F_DrawButton,
            DrawSlider = &F_DrawSlider,
            DrawToggle = &F_DrawToggle,
            DrawTextField = &F_DrawTextField,
            SetTextFieldValue = &F_SetTextFieldValue,
            ReleaseTextInput = &F_ReleaseTextInput,
            BeginScroll = &F_BeginScroll,
            EndScroll = &F_EndScroll,
            PushDrawOrder = &F_PushDrawOrder,
            PopDrawOrder = &F_PopDrawOrder,
            DrawKeyHint = &F_DrawKeyHint,
        };
        fixed (NativeUiNative.Table* p = &_table)
            _prevTable = NativeUiNative.SetForTests(p);
    }

    public void Dispose()
    {
        NativeUiNative.SetForTests(_prevTable);
        NativeUiRuntime.ClearForTests();
        _state = null;
    }

    private static FakeNativeState S => _state!;

    private static string ReadStr(NativeStr s) =>
        s.Ptr == null || s.Len == 0 ? "" : Encoding.UTF8.GetString(s.Ptr, (int)s.Len);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_Status(NativeUiNative.StatusStruct* o)
    {
        if (o == null || o->Size < (uint)sizeof(NativeUiNative.StatusStruct)) return NativeUiNative.ErrInvalidArgument;
        var s = S;
        lock (s.Gate)
        {
            o->Flags = NativeUiNative.StatusAvailable | NativeUiNative.StatusHintGuard |
                       NativeUiNative.StatusDrawOrder | NativeUiNative.StatusTextField | NativeUiNative.StatusOption |
                       (s.HookedMask != 0 ? NativeUiNative.StatusHooked : 0u);
            o->ActivePasses = (uint)s.Entries.Count(e => e.Active && !e.IsList);
            o->ActiveLists = (uint)s.Entries.Count(e => e.Active && e.IsList);
            o->HookedParts = s.HookedMask;
            o->CallbackRuns = s.CallbackRuns;
            o->ListReplays = s.ListReplays;
            o->CallbackNsTotal = s.CallbackNs;
            o->ListNsTotal = s.ListNs;
            o->Faults = s.Faults;
            o->AutoClosed = s.AutoClosed;
            o->HintsRestored = s.HintsRestored;
        }
        return NativeUiNative.Ok;
    }

    private static void UpdateHookLocked(FakeNativeState s, uint part)
    {
        var any = s.Entries.Any(e => e.Active && e.Part == part);
        var bit = 1u << (int)part;
        if (any && (s.HookedMask & bit) == 0) { s.HookedMask |= bit; s.HookCalls++; }
        else if (!any && (s.HookedMask & bit) != 0) { s.HookedMask &= ~bit; s.UnhookCalls++; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_Subscribe(ulong owner, uint part, uint phase, int order,
        delegate* unmanaged[Cdecl]<NativeUiNative.PassInfo*, void*, void> fn, void* user,
        delegate* unmanaged[Cdecl]<void*, void> release, ulong* outHandle)
    {
        if (fn == null || outHandle == null || part < 1 || part > 9 || phase > 1) return NativeUiNative.ErrInvalidArgument;
        var s = S;
        lock (s.Gate)
        {
            var h = s.NextHandle++;
            s.Entries.Add(new FakeNativeState.Entry
            {
                Handle = h, Owner = owner, Part = part, Phase = phase, Order = order,
                IsList = false, Fn = fn, User = user, Release = release
            });
            UpdateHookLocked(s, part);
            *outHandle = h;
        }
        return NativeUiNative.Ok;
    }

    private static int RemoveEntry(ulong handle)
    {
        var s = S;
        FakeNativeState.Entry? removed = null;
        lock (s.Gate)
        {
            var idx = s.Entries.FindIndex(e => e.Handle == handle);
            if (idx < 0) return NativeUiNative.ErrNotFound;
            removed = s.Entries[idx];
            removed.Active = false;
            s.Entries.RemoveAt(idx);
            UpdateHookLocked(s, removed.Part);
        }
        if (removed.Release != null) removed.Release(removed.User);
        return NativeUiNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_Unsubscribe(ulong handle) => RemoveEntry(handle);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_ListPasses(ulong owner, NativeUiNative.PassRecord* buf, uint cap, uint* outCount)
    {
        var s = S;
        List<FakeNativeState.Entry> snap;
        lock (s.Gate)
            snap = s.Entries.Where(e => e.Active && (owner == 0 || e.Owner == owner))
                .OrderBy(e => e.Part).ThenBy(e => e.Phase).ThenBy(e => e.Order).ThenBy(e => e.Handle).ToList();
        *outCount = (uint)snap.Count;
        var n = Math.Min((int)cap, snap.Count);
        for (var i = 0; i < n; i++)
        {
            var e = snap[i];
            buf[i] = new NativeUiNative.PassRecord
            {
                Size = (uint)sizeof(NativeUiNative.PassRecord),
                Part = e.Part, Phase = e.Phase, Order = e.Order,
                Handle = e.Handle, Owner = e.Owner,
                IsList = e.IsList ? 1u : 0u,
                CmdCount = (uint)e.Cmds.Count,
            };
        }
        return snap.Count > cap ? NativeUiNative.ErrBufferTooSmall : NativeUiNative.Ok;
    }

    private static List<(NativeUiNative.Cmd, string)> CopyCmds(NativeUiNative.Cmd* cmds, uint count)
    {
        var list = new List<(NativeUiNative.Cmd, string)>((int)count);
        for (var i = 0; i < count; i++) list.Add((cmds[i], ReadStr(cmds[i].Text)));
        return list;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_ListSet(ulong owner, uint part, uint phase, int order, NativeUiNative.Cmd* cmds, uint count,
        ulong* outHandle)
    {
        if (outHandle == null || part < 1 || part > 9 || phase > 1) return NativeUiNative.ErrInvalidArgument;
        var s = S;
        lock (s.Gate)
        {
            var h = s.NextHandle++;
            s.Entries.Add(new FakeNativeState.Entry
            {
                Handle = h, Owner = owner, Part = part, Phase = phase, Order = order,
                IsList = true, Cmds = CopyCmds(cmds, count)
            });
            UpdateHookLocked(s, part);
            *outHandle = h;
        }
        return NativeUiNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_ListUpdate(ulong handle, NativeUiNative.Cmd* cmds, uint count)
    {
        var s = S;
        lock (s.Gate)
        {
            var e = s.Entries.Find(x => x.Handle == handle && x.IsList && x.Active);
            if (e == null) return NativeUiNative.ErrNotFound;
            e.Cmds = CopyCmds(cmds, count);
            return NativeUiNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_ListRemove(ulong handle) => RemoveEntry(handle);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_ListCount(ulong handle, uint* outCount)
    {
        var s = S;
        lock (s.Gate)
        {
            var e = s.Entries.Find(x => x.Handle == handle && x.IsList && x.Active);
            if (e == null) return NativeUiNative.ErrNotFound;
            *outCount = (uint)e.Cmds.Count;
            return NativeUiNative.Ok;
        }
    }

    private static int GuardPass()
    {
        var s = S;
        if (!s.InPass) return NativeUiNative.ErrOutsidePass;
        if (Environment.CurrentManagedThreadId != s.ActiveThreadId) return NativeUiNative.ErrWrongThread;
        return NativeUiNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_BeginLayer(NativeStr name, byte full, uint order)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.OpenScopes.Push("layer"); S.Emit($"begin_layer:{ReadStr(name)}"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_EndLayer()
    {
        var g = GuardPass(); if (g != 0) return g;
        if (S.OpenScopes.Count == 0 || S.OpenScopes.Peek() != "layer") return NativeUiNative.ErrNesting;
        S.OpenScopes.Pop(); S.Emit("end_layer"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_BeginBox(float x, float y, float w, float h, ulong key, float* rect)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.OpenScopes.Push("box");
        if (rect != null) { rect[0] = x; rect[1] = y; rect[2] = w; rect[3] = h; }
        S.Emit("begin_box"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_EndBox()
    {
        var g = GuardPass(); if (g != 0) return g;
        if (S.OpenScopes.Count == 0 || S.OpenScopes.Peek() != "box") return NativeUiNative.ErrNesting;
        S.OpenScopes.Pop(); S.Emit("end_box"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawRect(float x, float y, float w, float h, uint rgba, float b)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.DrawOps++; S.Emit("rect"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawFancyBox(float x, float y, float w, float h, uint st, float a)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.DrawOps++; S.Emit("fancy_box"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawNineSlice(float x, float y, float w, float h, NativeUiNative.ImageRef* r, float* bd, uint c, float b)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.DrawOps++; S.Emit("nine_slice"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_MeasureText(NativeStr text, float width, NativeUiNative.TextStyle* st, float* xy)
    {
        var g = GuardPass(); if (g != 0) return g;
        if (st->Size != sizeof(NativeUiNative.TextStyle) || st->Flags != 17 || st->Variant != 3 ||
            st->Alpha != 0.75f || text.Ptr[0] != 0xc3 || text.Ptr[1] != 0xa9)
            return NativeUiNative.ErrInvalidArgument;
        if (width == 1) return NativeUiNative.ErrUnavailable;
        xy[0] = width;
        xy[1] = (float)text.Len;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawText(float x, float y, float w, float h, NativeStr text, NativeUiNative.TextStyle* st)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.LastStyle = st->Flags;
        S.DrawOps++; S.Emit($"text:{ReadStr(text)}"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawImage(float x, float y, float w, float h, uint id, uint c, float b)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.DrawOps++; S.Emit($"image:{id}"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawImageRef(float x, float y, float w, float h, NativeUiNative.ImageRef* r, float* uv, uint c, float b)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.DrawOps++; S.Emit(uv != null ? "image_ref_uv" : "image_ref"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_ResolveImage(NativeUiNative.ImageRef* r, uint* outId)
    {
        var g = GuardPass(); if (g != 0) return g;
        *outId = (uint)r->B0 + 100u; return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawButton(float x, float y, float w, float h, NativeStr label, uint flags, byte* clicked)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.DrawOps++; *clicked = 1; S.Emit($"button:{ReadStr(label)}"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawSlider(float x, float y, float w, float h, NativeStr label, float min, float max, float* v, int* st, uint flags, byte* ch)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.DrawOps++; *v += 1.5f; *st = 7; *ch = 1; S.Emit($"slider:{ReadStr(label)}"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawToggle(float x, float y, float w, float h, NativeStr label, NativeStr off, NativeStr on, byte* v, uint flags, byte* ch)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.DrawOps++; *v = *v == 0 ? (byte)1 : (byte)0; *ch = 1; S.Emit($"toggle:{ReadStr(label)}"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawTextField(NativeUiNative.TextFieldDesc* tf, byte* buf, nuint cap, nuint* len, uint* ev)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.DrawOps++;
        var reply = "copper"u8;
        var n = Math.Min(reply.Length, (int)cap - 1);
        reply[..n].CopyTo(new Span<byte>(buf, n));
        buf[n] = 0;
        *len = (nuint)n;
        *ev = (uint)NativeUiTextEvent.Confirmed;
        S.TextReleases++;
        S.Emit("text_field");
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_SetTextFieldValue(NativeStr text)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.LastEditText = ReadStr(text); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_ReleaseTextInput()
    {
        var g = GuardPass(); if (g != 0) return g;
        S.TextReleases++; return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_BeginScroll(ulong key, float x, float y, float w, float h, float sp, float* off)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.OpenScopes.Push("scroll"); if (off != null) *off += 4f; S.Emit("begin_scroll"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_EndScroll()
    {
        var g = GuardPass(); if (g != 0) return g;
        if (S.OpenScopes.Count == 0 || S.OpenScopes.Peek() != "scroll") return NativeUiNative.ErrNesting;
        S.OpenScopes.Pop(); S.Emit("end_scroll"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_PushDrawOrder(NativeUiNative.DrawOrderDesc* ord)
    {
        var g = GuardPass(); if (g != 0) return g;
        S.OpenScopes.Push("order"); S.Emit($"push_order:{ord->Mode}"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_PopDrawOrder()
    {
        var g = GuardPass(); if (g != 0) return g;
        if (S.OpenScopes.Count == 0 || S.OpenScopes.Peek() != "order") return NativeUiNative.ErrNesting;
        S.OpenScopes.Pop(); S.Emit("pop_order"); return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int F_DrawKeyHint(uint vk, uint mods, NativeStr label, byte div)
    {
        var g = GuardPass(); if (g != 0) return g;
        if (S.HintCount >= 16) return NativeUiNative.ErrHintsFull;
        S.HintCount++;
        S.DrawOps++;
        S.Emit($"hint:{ReadStr(label)}");
        return 0;
    }

    private static void Dispatch(NativeUiPart part, NativeUiPhase phase, ulong frame = 1)
    {
        var s = S;
        List<FakeNativeState.Entry> snap;
        lock (s.Gate)
            snap = s.Entries.Where(e => e.Active && e.Part == (uint)part && e.Phase == (uint)phase)
                .OrderBy(e => e.Order).ThenBy(e => e.Handle).ToList();
        foreach (var e in snap)
        {
            if (!e.Active) continue;
            if (s.HintCount >= 8) s.HintCount = 0;
            var hintsBefore = s.HintCount;
            s.ActiveThreadId = Environment.CurrentManagedThreadId;
            s.InPass = true;
            var sw = Stopwatch.GetTimestamp();
            if (e.IsList)
            {
                foreach (var (cmd, text) in e.Cmds) ReplayOne(cmd, text);
                s.ListReplays++;
                s.ListNs += (ulong)((Stopwatch.GetTimestamp() - sw) * 1_000_000_000.0 / Stopwatch.Frequency);
            }
            else
            {
                var p = new NativeUiNative.PassInfo
                {
                    Size = (uint)sizeof(NativeUiNative.PassInfo),
                    Part = (uint)part, Phase = (uint)phase, Flags = NativeUiNative.PassDrawing,
                    Frame = frame, Handle = e.Handle, CanvasWidth = 1920, CanvasHeight = 1080, PixelsPerUnit = 1,
                };
                e.Fn(&p, e.User);
                s.CallbackRuns++;
                s.CallbackNs += (ulong)((Stopwatch.GetTimestamp() - sw) * 1_000_000_000.0 / Stopwatch.Frequency);
            }
            while (s.OpenScopes.Count > 0)
            {
                s.Emit("auto_close:" + s.OpenScopes.Pop());
                s.AutoClosed++;
            }
            if (s.HintCount != hintsBefore)
            {
                s.HintCount = hintsBefore;
                s.HintsRestored++;
            }
            s.InPass = false;
        }
    }

    private static void ReplayOne(NativeUiNative.Cmd c, string text)
    {
        switch (c.Kind)
        {
            case NativeUiNative.CmdBeginLayer: S.OpenScopes.Push("layer"); S.Emit($"begin_layer:{text}"); break;
            case NativeUiNative.CmdEndLayer: if (S.OpenScopes.Count > 0 && S.OpenScopes.Peek() == "layer") S.OpenScopes.Pop(); S.Emit("end_layer"); break;
            case NativeUiNative.CmdBeginBox: S.OpenScopes.Push("box"); S.Emit("begin_box"); break;
            case NativeUiNative.CmdEndBox: if (S.OpenScopes.Count > 0 && S.OpenScopes.Peek() == "box") S.OpenScopes.Pop(); S.Emit("end_box"); break;
            case NativeUiNative.CmdRect: S.DrawOps++; S.Emit("rect"); break;
            case NativeUiNative.CmdFancyBox: S.DrawOps++; S.Emit("fancy_box"); break;
            case NativeUiNative.CmdNineSlice: S.DrawOps++; S.Emit("nine_slice"); break;
            case NativeUiNative.CmdText: S.DrawOps++; S.Emit($"text:{text}"); break;
            case NativeUiNative.CmdImage: S.DrawOps++; S.Emit($"image:{c.ImageId}"); break;
            case NativeUiNative.CmdImageRef: S.DrawOps++; S.Emit("image_ref"); break;
            case NativeUiNative.CmdPushDrawOrder: S.OpenScopes.Push("order"); S.Emit($"push_order:{c.Style}"); break;
            case NativeUiNative.CmdPopDrawOrder: if (S.OpenScopes.Count > 0 && S.OpenScopes.Peek() == "order") S.OpenScopes.Pop(); S.Emit("pop_order"); break;
            case NativeUiNative.CmdKeyHint: if (S.HintCount < 16) { S.HintCount++; S.DrawOps++; S.Emit($"hint:{text}"); } break;
        }
    }

    private static ModContext MakeMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    [Fact]
    public void NativeLayoutsMatchTheCAbiHeader()
    {
        Assert.Equal(16, sizeof(NativeUiNative.ImageRef));
        Assert.Equal(48, sizeof(NativeUiNative.PassInfo));
        Assert.Equal(24, sizeof(NativeUiNative.TextStyle));
        Assert.Equal(80, sizeof(NativeUiNative.TextFieldDesc));
        Assert.Equal(32, sizeof(NativeUiNative.DrawOrderDesc));
        Assert.Equal(112, sizeof(NativeUiNative.Cmd));
        Assert.Equal(48, sizeof(NativeUiNative.PassRecord));
        Assert.Equal(240, sizeof(NativeUiNative.StatusStruct));
        Assert.Equal(304, sizeof(NativeUiNative.Table));
        Assert.Equal(296, (int)Marshal.OffsetOf<NativeUiNative.Table>(nameof(NativeUiNative.Table.MeasureText)));
        Assert.Equal(32, sizeof(NativeUiNative.BundleValue));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PictureCreate(ulong owner, uint w, uint h, byte* p, nuint len, ulong* handle)
    {
        *handle = 901;
        return owner == 303 && w == 2 && h == 1 && len == 8 && p[0] == 1 ? 0 : 1;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PictureUpdate(ulong owner, ulong handle, byte* p, nuint len) =>
        handle == 901 && owner == 303 && len == 8 && p[0] == 2 ? 0 : 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PictureRelease(ulong owner, ulong handle) { ++S.DrawOps; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PictureDraw(float x, float y, float w, float h, ulong picture, uint color, float brightness)
    {
        if (picture == 901) ++S.DrawOps;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BundleRead(uint kind, NativeStr path, NativeUiNative.BundleValue* value)
    {
        if (ReadStr(path) == "missing") return NativeUiNative.ErrUnavailable;
        value->Style = 17;
        value->Rgba = 0xffaabbccu;
        value->X = 19;
        value->Y = 31;
        value->Image.B0 = 7;
        return 0;
    }

    [Fact]
    public void LiveStyleColorSizeAndImageHaveScopedReadsAndReplay()
    {
        NativeUiDraw? saved = null;
        NativeUiTextStyle style = default;
        bool old = true, seen = false;
        _table.ReadBundle = &BundleRead;
        using var pass = Ui.NativePanel.AddPass(NativeUiPart.Play, ui =>
        {
            saved = ui;
            if (old)
            {
                seen = !ui.TryStyle("namedStyles.defaultStyle", out _);
                return;
            }
            seen = ui.TryStyle("namedStyles.defaultStyle", out style)
                && ui.TryColor("menu.tileBackgroundColor", out var c) && style.Color == c
                && NativeUiNative.PackColor(c) == 0xffaabbccu
                && ui.TryMetric("fontSizes.small", out var units) && units == 19
                && ui.TrySize("menu.playSelectTopRowTileSize", out var size) && size.X == 19 && size.Y == 31
                && ui.TryImage("menu.sample.image", out var image) && !image.IsEmpty
                && !ui.TryImage("missing", out _) && !ui.TryMetric("a..b", out _);
            ui.Text(0, 0, 100, 40, "sample", style);
        });
        _table.Header.Size = 288;
        Dispatch(NativeUiPart.Play, NativeUiPhase.After);
        Assert.True(seen);
        seen = old = false;
        _table.Header.Size = (uint)sizeof(NativeUiNative.Table);
        Dispatch(NativeUiPart.Play, NativeUiPhase.After);
        Assert.True(seen);
        Assert.Equal(17u, S.LastStyle);
        Assert.Throws<InvalidOperationException>(() => saved!.TryMetric("fontSizes.small", out _));
        using var list = Ui.NativePanel.AddList(NativeUiPart.Play, b => b.Text(0, 0, 100, 40, "sample", style));
        Assert.Equal(17u, S.Entries.Single(e => e.IsList).Cmds[0].Cmd.ImageId);
    }

    [Fact]
    public void PictureUpdatesReplayAndRetirement()
    {
        var prior = HostAccess.Current;
        try
        {
            HostAccess.Current = MakeMod("pictures", 303);
            _table.PictureCreate = &PictureCreate;
            _table.PictureUpdate = &PictureUpdate;
            _table.PictureRelease = &PictureRelease;
            _table.DrawPicture = &PictureDraw;
            Assert.Throws<ArgumentException>(() => Ui.NativePanel.CreatePicture(2, 1, new byte[7]));
            using var picture = Ui.NativePanel.CreatePicture(2, 1, [1, 0, 0, 255, 3, 4, 5, 255]);
            Assert.NotNull(picture);
            Assert.Equal(0, S.HookCalls);
            Assert.Throws<ArgumentException>(() => picture.Update(new byte[9]));
            Assert.True(picture.Update([2, 0, 0, 255, 3, 4, 5, 255]));
            using var pass = Ui.NativePanel.AddPass(NativeUiPart.Loading, ui => ui.Image(1, 1, 2, 1, picture));
            Dispatch(NativeUiPart.Loading, NativeUiPhase.After);
            Assert.Equal(1, S.DrawOps);
            using var list = Ui.NativePanel.AddList(NativeUiPart.Play, b => b.Image(1, 1, 2, 1, picture));
            NativeUiRuntime.RemoveOwnedBy(HostAccess.Current);
            Assert.False(picture.Active);
            picture.Dispose();
            Assert.Equal(2, S.DrawOps);
        }
        finally { HostAccess.Current = prior; }
    }

    [Fact]
    public void ZeroCostWhenUnused_HooksOnlyOnFirstPassAndUnhooksOnDispose()
    {
        Assert.True(Ui.NativePanel.Available);
        Assert.Equal("", Ui.NativePanel.UnavailableReason);
        Assert.False(Ui.NativePanel.Status.Hooked);
        Assert.Empty(Ui.NativePanel.Passes());
        Assert.Equal(0, S.HookCalls);
        Assert.Equal(0, S.DrawOps);

        using (var pass = Ui.NativePanel.AddPass(NativeUiPart.Play, static _ => { }))
        {
            Assert.True(pass.Active);
            Assert.Equal(1, S.HookCalls);
            Assert.True(Ui.NativePanel.Status.Hooked);
        }
        Assert.Equal(1, S.UnhookCalls);
        Assert.False(Ui.NativePanel.Status.Hooked);
    }

    [Fact]
    public void TwoOwnersInOnePart_OrderedAndReadBackPerOwner()
    {
        var m1 = MakeMod("mod-one", 101);
        var m2 = MakeMod("mod-two", 202);
        var log = new List<string>();
        var outer = HostAccess.Current;
        try
        {
            HostAccess.Current = m1;
            using var p1 = Ui.NativePanel.AddPass(NativeUiPart.Map, _ => log.Add("m1-late"), NativeUiPhase.After, order: 10);
            HostAccess.Current = m2;
            using var p2 = Ui.NativePanel.AddPass(NativeUiPart.Map, _ => log.Add("m2-early"), NativeUiPhase.After, order: -5);

            Dispatch(NativeUiPart.Map, NativeUiPhase.After);
            Assert.Equal(["m2-early", "m1-late"], log);

            var all = Ui.NativePanel.Passes(ownOnly: false);
            Assert.Equal(2, all.Count);
            Assert.Equal(202UL, all[0].Owner);
            Assert.Equal(101UL, all[1].Owner);
            Assert.False(string.IsNullOrEmpty(all[0].DisplayName));

            HostAccess.Current = m1;
            var mine = Ui.NativePanel.Passes(ownOnly: true);
            Assert.Single(mine);
            Assert.Equal(101UL, mine[0].Owner);
        }
        finally
        {
            HostAccess.Current = outer;
            m1.Retire();
            m2.Retire();
        }
    }

    [Fact]
    public void ThrownException_UnclosedBox_AndSeventeenHints_LeaveGameFrameAndOtherOwnerIntact()
    {
        var m1 = MakeMod("faulty", 301);
        var m2 = MakeMod("healthy", 302);
        var outer = HostAccess.Current;
        S.HintCount = 2;  // game already has 2 hints
        var healthyRan = 0;
        var acceptedHints = 0;
        var rejectedHints = 0;
        try
        {
            HostAccess.Current = m1;
            using var p1 = Ui.NativePanel.AddPass(NativeUiPart.Play, ui =>
            {
                ui.BeginLayer("broken");
                ui.BeginBox(0, 0, 200, 100);
                ui.PushUnderLayer("minimapHudLayer");
                for (var i = 0; i < 17; i++)
                {
                    if (ui.KeyHint(new KeyChord('A', KeyMods.None), $"Hint {i}")) acceptedHints++;
                    else rejectedHints++;
                }
                throw new InvalidOperationException("mod boom");
            }, NativeUiPhase.After, order: 0);

            HostAccess.Current = m2;
            using var p2 = Ui.NativePanel.AddPass(NativeUiPart.Play, ui =>
            {
                healthyRan++;
                ui.Rect(10, 10, 50, 50, Color.White);
            }, NativeUiPhase.After, order: 1);

            Dispatch(NativeUiPart.Play, NativeUiPhase.After);

            Assert.Equal(14, acceptedHints);  // 2 pre-existing + 14 = 16 cap
            Assert.Equal(3, rejectedHints);   // 17th never overflows game's 16-entry SmallDynamicArray
            Assert.Equal(2, S.HintCount);     // game's 2 original hints restored
            Assert.Equal(1, healthyRan);      // second owner still ran cleanly!
            Assert.Empty(S.OpenScopes);       // layer + box + draw order auto-closed!
            Assert.Equal(3UL, S.AutoClosed);
            Assert.Equal(1UL, S.HintsRestored);
        }
        finally
        {
            HostAccess.Current = outer;
            m1.Retire();
            m2.Retire();
        }
    }

    [Fact]
    public void SlotRuleStopsWhenOwnerRetiresBetweenItems()
    {
        var prior = HostAccess.Current;
        var owner = MakeMod("slot-owner", 405);
        var slot = new VisibleSlot(0, new EntityId(88), 0, new ItemId(1), 1, EntityId.None, EntityId.None,
            4, new UiRect(0, 0, 80, 80), null, [], UiValuesNative.OuterRect, null, null);
        var calls = 0;
        NativeUiPass? pass = null;
        try
        {
            HostAccess.Current = owner;
            pass = Ui.NativePanel.AddPass(NativeUiPart.Play, ui =>
                SlotSigns.DrawSlots(ui, pass!, _ =>
                {
                    ++calls;
                    if (calls == 2) owner.Retire();
                    return new SlotSign(NativeUiImageRef.FromGuid(Guid.NewGuid()));
                }, [slot, slot, slot], null));
            Dispatch(NativeUiPart.Play, NativeUiPhase.After);
            Assert.Equal(2, calls);
            Assert.False(pass.Active);
            Assert.Empty(S.OpenScopes);
        }
        finally { pass?.Dispose(); HostAccess.Current = prior; }
    }

    [Fact]
    public void OwnerThatEndsInsideItsOwnCallback_CleansUpAndSkipsSecondPass()
    {
        var m1 = MakeMod("self-unload", 401);
        var m2 = MakeMod("survivor", 402);
        var outer = HostAccess.Current;
        var p1Runs = 0;
        var p2Runs = 0;
        var survivorRuns = 0;
        try
        {
            HostAccess.Current = m1;
            var p1 = Ui.NativePanel.AddPass(NativeUiPart.Play, ui =>
            {
                p1Runs++;
                ui.BeginBox(0, 0, 100, 100);
                m1.Retire();  // owner unloads right inside its own callback!
            }, NativeUiPhase.After, order: 1);
            var p2 = Ui.NativePanel.AddPass(NativeUiPart.Play, _ => p2Runs++, NativeUiPhase.After, order: 2);

            HostAccess.Current = m2;
            using var p3 = Ui.NativePanel.AddPass(NativeUiPart.Play, _ => survivorRuns++, NativeUiPhase.After, order: 3);

            Dispatch(NativeUiPart.Play, NativeUiPhase.After);

            Assert.Equal(1, p1Runs);
            Assert.Equal(0, p2Runs);         // second pass of retiring owner never ran
            Assert.Equal(1, survivorRuns);   // other owner still ran
            Assert.Empty(S.OpenScopes);      // unclosed box cleaned up
            p1.Dispose();
            p2.Dispose();
        }
        finally
        {
            HostAccess.Current = outer;
            m1.Retire();
            m2.Retire();
        }
    }

    [Fact]
    public void MeasureText_ForwardsUtf8AndStyleWithoutDrawingOrAllocatingInALoop()
    {
        var style = new NativeUiTextStyle { BundleStyle = 17, Variant = 3, Alpha = 0.75f };
        var longRow = new string('é', 1500);
        long allocated = -1;
        System.Numerics.Vector2 size = default, longSize = default, unavailable = new(1), older = new(1);
        using var pass = Ui.NativePanel.AddPass(NativeUiPart.Play, ui =>
        {
            size = ui.MeasureText("é", 97, style);
            longSize = ui.MeasureText(longRow, 180, style);
            unavailable = ui.MeasureText("é", 1, style);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; ++i)
            {
                ui.MeasureText("é", 97, style);
                ui.MeasureText(longRow, 180, style);
            }
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            _table.Header.Size = 296;
            older = ui.MeasureText("é", 97, style);
        });
        Dispatch(NativeUiPart.Play, NativeUiPhase.After);
        Assert.Equal(new System.Numerics.Vector2(97, 2), size);
        Assert.Equal(new System.Numerics.Vector2(180, 3000), longSize);
        Assert.Equal(default, unavailable);
        Assert.Equal(default, older);
        Assert.Equal(0, S.DrawOps);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void WrongThreadAndAfterCallbackCalls_RefusedWithClearError()
    {
        NativeUiDraw? escaped = null;
        Exception? workerEx = null;
        Exception? measureEx = null;
        using var pass = Ui.NativePanel.AddPass(NativeUiPart.Play, ui =>
        {
            escaped = ui;
            var t = new Thread(() =>
            {
                try { ui.Rect(0, 0, 10, 10, Color.White); }
                catch (Exception e) { workerEx = e; }
                try { ui.MeasureText("row", 120); }
                catch (Exception e) { measureEx = e; }
            });
            t.Start();
            t.Join();
        });

        Dispatch(NativeUiPart.Play, NativeUiPhase.After);

        Assert.IsType<InvalidOperationException>(workerEx);
        Assert.IsType<InvalidOperationException>(measureEx);
        Assert.Contains("ClientMainThread", workerEx.Message, StringComparison.Ordinal);

        Assert.NotNull(escaped);
        Assert.Throws<InvalidOperationException>(() => escaped!.MeasureText("row", 120));
        var afterEx = Assert.Throws<InvalidOperationException>(() => escaped!.Rect(0, 0, 10, 10, Color.White));
        Assert.Contains("only valid inside", afterEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllWidgetsAndRecordedListWorkEndToEnd()
    {
        var imgRef = NativeUiImageRef.FromGuid(Guid.Parse("01020304-0506-0708-090a-0b0c0d0e0f10"));
        var clicked = false;
        var sliderVal = 2.0f;
        var sliderState = 0;
        var toggleVal = false;
        var textVal = "ir";
        var textEv = NativeUiTextEvent.None;
        var scrollOff = 1.0f;

        using (var pass = Ui.NativePanel.AddPass(NativeUiPart.Skills, ui =>
        {
            Assert.True(ui.BeginLayer("panel"));
            var rect = ui.BeginBox(5, 10, 400, 300);
            Assert.Equal(new UiRect(5, 10, 400, 300), rect);
            ui.FancyBox(0, 0, 400, 300);
            ui.NineSlice(0, 0, 200, 50, imgRef, 4, 4, 4, 4, Color.White);
            Assert.True(ui.TryResolveImage(imgRef, out var id));
            ui.Image(0, 0, 32, 32, id);
            ui.Image(0, 0, 32, 32, imgRef, 0f, 0f, 0.5f, 0.5f);
            ui.Text(10, 10, 200, 30, "Title", new NativeUiTextStyle { Align = NativeUiTextAlign.Center });
            clicked = ui.Button(10, 50, 120, 40, "OK");
            Assert.True(ui.Slider(10, 100, 300, 40, "Speed", 0f, 10f, ref sliderVal, ref sliderState));
            Assert.True(ui.Toggle(10, 150, 300, 40, "Active", ref toggleVal));
            textEv = ui.TextField(new NativeUiTextFieldOptions { Title = "Filter" }, ref textVal);
            Assert.True(ui.SetTextFieldValue("copper ore"));
            Assert.True(ui.BeginScroll(99, 0, 0, 200, 100, 30f, ref scrollOff));
            ui.EndScroll();
            Assert.True(ui.PushSubLayer(0x81));
            ui.PopDrawOrder();
            Assert.True(ui.PushDrawKey(0x0280));
            ui.PopDrawOrder();
            ui.EndBox();
            ui.EndLayer();
        }))
        {
            Dispatch(NativeUiPart.Skills, NativeUiPhase.After);
        }

        Assert.True(clicked);
        Assert.Equal(3.5f, sliderVal);
        Assert.Equal(7, sliderState);
        Assert.True(toggleVal);
        Assert.Equal(NativeUiTextEvent.Confirmed, textEv);
        Assert.Equal("copper", textVal);
        Assert.Equal("copper ore", S.LastEditText);
        Assert.Equal(5.0f, scrollOff);

        // Recorded list: zero C# callback per frame.
        using var list = Ui.NativePanel.AddList(NativeUiPart.SpatialHud, b => b
            .BeginLayer("static")
            .BeginBox(0, 0, 200, 50)
            .FancyBox(0, 0, 200, 50)
            .Text(8, 8, 180, 30, "Static HUD")
            .EndBox()
            .EndLayer());
        Assert.Equal(6, list.CommandCount);
        Dispatch(NativeUiPart.SpatialHud, NativeUiPhase.After);
        Assert.Equal(1UL, Ui.NativePanel.Status.ListReplays);
        Assert.True(list.Update(b => b.Rect(0, 0, 10, 10, Color.Green)));
        Assert.Equal(1, list.CommandCount);
    }

    [Fact]
    public void MeasureManagedCallbackVsRecordedList()
    {
        const int frames = 20_000;
        S.RecordEvents = false;
        var mod = MakeMod("bench-mod", 900);
        var outer = HostAccess.Current;
        try
        {
            HostAccess.Current = mod;
            // 1. Managed C# callback crossing native -> C# -> native 8 times per frame.
            using (var cbPass = Ui.NativePanel.AddPass(NativeUiPart.Play, static ui =>
            {
                ui.BeginLayer("bench");
                ui.BeginBox(10, 10, 300, 120, 1);
                ui.FancyBox(0, 0, 300, 120);
                ui.Rect(8, 8, 284, 28, Color.White);
                ui.Text(12, 12, 260, 24, "Static Label");
                ui.Image(12, 44, 32, 32, 42u);
                ui.EndBox();
                ui.EndLayer();
            }))
            {
                for (var i = 0; i < frames; i++) Dispatch(NativeUiPart.Play, NativeUiPhase.After, (ulong)i);
            }
            var cbNsPerFrame = (double)S.CallbackNs / frames;

            // 2. Recorded list: identical 8 commands replayed natively with zero C# transitions per frame.
            using (var list = Ui.NativePanel.AddList(NativeUiPart.Play, static b => b
                .BeginLayer("bench")
                .BeginBox(10, 10, 300, 120, 1)
                .FancyBox(0, 0, 300, 120)
                .Rect(8, 8, 284, 28, Color.White)
                .Text(12, 12, 260, 24, "Static Label")
                .Image(12, 44, 32, 32, 42u)
                .EndBox()
                .EndLayer()))
            {
                for (var i = 0; i < frames; i++) Dispatch(NativeUiPart.Play, NativeUiPhase.After, (ulong)i);
            }
            var listNsPerFrame = (double)S.ListNs / frames;

            var benchLine =
                $"BENCH managed ({frames} frames, 8 cmds): callback={cbNsPerFrame:F1} ns/frame, recorded_list={listNsPerFrame:F1} ns/frame, speedup={cbNsPerFrame / Math.Max(1.0, listNsPerFrame):F2}x";
            _output.WriteLine(benchLine);
            Console.WriteLine(benchLine);
            Assert.Equal((ulong)frames, S.CallbackRuns);
            Assert.Equal((ulong)frames, S.ListReplays);
            Assert.True(listNsPerFrame < cbNsPerFrame,
                $"Expected recorded list ({listNsPerFrame:F1} ns) to beat per-frame C# callback ({cbNsPerFrame:F1} ns)");
        }
        finally
        {
            HostAccess.Current = outer;
            mod.Retire();
        }
    }

    [Fact]
    public void FaultEndsPassAndReleasesField()
    {
        var runs = 0;
        using var pass = Ui.NativePanel.AddPass(NativeUiPart.Play, ui =>
        {
            runs++;
            ui.SetTextFieldValue("abc");
            throw new InvalidOperationException("fault after edit");
        });
        Dispatch(NativeUiPart.Play, NativeUiPhase.After);
        Dispatch(NativeUiPart.Play, NativeUiPhase.After);
        Assert.Equal(1, runs);
        Assert.Equal(1, S.TextReleases);
        Assert.False(pass.Active);
    }

    [Fact]
    public void Utf8FieldAcceptsLongInitialText()
    {
        var value = "éééééé";
        using var pass = Ui.NativePanel.AddPass(NativeUiPart.Play, ui =>
            ui.TextField(new NativeUiTextFieldOptions { MaxChars = 5 }, ref value));
        Dispatch(NativeUiPart.Play, NativeUiPhase.After);
        Assert.Equal("coppe", value);
    }

    [Fact]
    public void UnavailableService_ThrowsKilnUnavailableExceptionNamingCapability()
    {
        var saved = NativeUiNative.SetForTests(null);
        try
        {
            Assert.False(Ui.NativePanel.Available);
            Assert.NotEmpty(Ui.NativePanel.UnavailableReason);
            var e1 = Assert.Throws<KilnUnavailableException>(() =>
                Ui.NativePanel.AddPass(NativeUiPart.Play, static _ => { }));
            Assert.Equal(Ui.NativePanel.Capability, e1.Capability);
            var e2 = Assert.Throws<KilnUnavailableException>(() =>
                Ui.NativePanel.AddList(NativeUiPart.Play, static _ => { }));
            Assert.Equal(Ui.NativePanel.Capability, e2.Capability);
        }
        finally
        {
            NativeUiNative.SetForTests(saved);
        }
    }

    [Fact]
    public void LateCalls_DoNothingAndLeaveNoActivePassOrList()
    {
        var late = MakeMod("late-native-panel", 910);
        NativeUiPass? pass = null;
        NativeUiList? list = null;
        LateCalls.LateCall(late, () =>
        {
            pass = Ui.NativePanel.AddPass(NativeUiPart.Play, static _ => { });
            list = Ui.NativePanel.AddList(NativeUiPart.Play, static b => b.Rect(0, 0, 10, 10, Color.White));
        }, () => Ui.NativePanel.Passes().Count, LateCallShapes.NullUnderFlow, refused: static _ => false);

        Assert.NotNull(pass);
        Assert.False(pass!.Active);
        Assert.NotNull(list);
        Assert.False(list!.Active);
        Assert.Empty(Ui.NativePanel.Passes());
        Assert.Equal(0, S.HookCalls);
    }
}
