// SPDX-License-Identifier: MIT
// The fake kiln.ui.input (native/core/abi/services/kiln_ui_input.h, v1; since 0.2.0-dev.31.13, mod API 0.2.22) under the
// real KeyInput (KeyListenFlags.Own, Pointer) and PadInput of Kiln.Ui. A test plays the player's side (KilnHarness.Input:
// Down, Repeat, Up, FocusLost, WorldChange, Leak, SetPad, Unplug) and reads what reached the game and Kiln's other
// handlers. The ownership rules are native/services/ui/input_own.h's, one for one: the owners are offered a new press in
// the order they subscribed and the first that takes it owns it; its repeats and its release go to the owner alone and
// stay kept from the game unless the game saw it go down (Leak); a new press of a claimed code ends that claim (lost);
// focus loss ends every key and mouse claim (End Focus) and drops it, a controller's stay (XInput does not follow the
// focus); a world change ends the claims of the world before (End World) and keeps them as nobody's, as unsubscribe and
// disown do without a call. native/services/ui/tests/own_parity.json holds
// the cases both run (Kiln.TestKit.Tests UiInputFakeTests). Since 0.2.0-dev.33.3 (kiln#271) it has the touch slots too: a
// test plugs a wired DualSense into a controller slot (PlugDualSense) and plays its touchpad (Touch), and the samples follow
// native/services/ui/dualsense.h's Feed: one per change, edges never merged, a release flagged RESET at a focus loss, a
// world change and an unplug, with held clicks suppressed until release on the same port. Reconnecting starts fresh.
// Its rumble slots answer UNAVAILABLE (no motors), and so do the trigger effects a mod sets. The trigger effect
// that the game requests is modelled (1.0.0, issue 401; native/services/ui/game_triggers.h): changes are recorded only while
// there is a listener.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.TestKit;

internal sealed class UiInputFakeState
{
    public sealed class Claim
    {
        public ulong Sub;
        public uint Gen;
        public bool Orphan, Leaked;
    }

    public readonly object Lock = new();
    public readonly Dictionary<uint, Claim> Claims = [];
    public readonly List<string> Game = [], Others = [];
    public uint Generation = 1;
    public readonly UiNative.PadState[] Pads = new UiNative.PadState[4];

    // a wired DualSense's touchpad at each controller slot (dualsense.h Feed's P)
    public sealed class Touchpad
    {
        public bool DualSense, Unplugged, Seen, Click, Active, PhysClick, Hold;
        public float X;
        public ulong Published;
    }

    public readonly Touchpad[] Touch = [new(), new(), new(), new()];
    public readonly List<UiNative.TouchSample> Samples = [];  // the last 256, as kiln.ui.input keeps
    public ulong Seq, DroppedUpto;

    // the trigger effect that the game requests, and its recorded changes (the last 64, as kiln.ui.input keeps)
    public (uint Effect, uint Setting) GameTrigger = (0, 1);
    public readonly List<UiNative.GameTrigger> GameTriggerChanges = [];
    public ulong GameTriggerSeq;

    public static uint Id(uint vk, int controller) => (vk & 0xFFFF) | ((uint)controller << 16);

    // input shares (GameInput.Share), oldest first
    public sealed class Share
    {
        public ulong Handle, Owner;
        public UiNative.Share Values;  // Why is not kept here: the pointer is the call's
        public string Why = "";
        public nint End, User;
        public long Taken;
    }

    public readonly List<Share> Shares = [];
}

internal sealed unsafe class UiInputFake : IKitFake
{
    public const string Service = "kiln.ui.input";
    public const string OwnedRow = "ui.input.owned", PadRow = "ui.input.pad_state", TouchRow = "ui.pad_touch";
    public const int TouchKept = 256, GameTriggersKept = 64;
    public const uint Keys = 1, Mouse = 2, Pointer = 4, Pad = 8;

    private static UiNative.InputTable* _table;
    // process-wide, as in the service: subscriptions are a mod's, a handle is never used twice
    private static readonly object Shared = new();
    private static readonly List<(ulong Handle, uint Sources, nint Fn, nint User)> Subs = [];
    private static readonly HashSet<ulong> GameTriggerListeners = [];  // game_trigger_listen's handles
    private static ulong _nextHandle = 0x5100;
    // the press being offered on this thread, so that a disown inside its own call gives it up once taken (input_own.cpp)
    [ThreadStatic] private static (ulong Sub, uint Id, bool Disowned) _offering;

    string IKitFake.Service => Service;

    public void Register()
    {
        if (_table == null)
        {
            var t = (UiNative.InputTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.InputTable));  // process lifetime
            // the whole table (0.2.0-dev.33.3): the v1 functions, rumble slots that answer UNAVAILABLE (no motors here) and the
            // touchpad; since 1.0.0 the trigger slots
            t->Header = new ServiceHeader { Size = (uint)sizeof(UiNative.InputTable), Version = 1 };
            t->SubscribeOwned = &SubscribeOwned;
            t->Unsubscribe = &Unsubscribe;
            t->Disown = &Disown;
            t->Owns = &Owns;
            t->PadStateFn = &PadStateOf;
            t->RumblePlay = &RumblePlay;
            t->RumbleStop = &RumbleStop;
            t->RumbleStopOwner = &RumbleStopOwner;
            t->RumbleStateFn = &RumbleStateOf;
            t->SetGameRumble = &SetGameRumble;
            t->GameRumble = &GameRumble;
            t->TouchStatusFn = &TouchStatusOf;
            t->TouchRead = &TouchRead;
            t->ShareTake = &ShareTake;
            t->ShareSet = &ShareSet;
            t->ShareEnd = &ShareEndOf;
            t->ShareList = &ShareList;
            t->ShareMovement = &ShareMovement;
            t->TriggerPlay = &TriggerPlay;
            t->TriggerGet = &TriggerGet;
            t->TriggerStop = &TriggerStop;
            t->TriggerStopOwner = &TriggerStopOwner;
            t->TriggerStateFn = &TriggerStateOf;
            t->GameTriggerListen = &GameTriggerListen;
            t->GameTriggerUnlisten = &GameTriggerUnlisten;
            t->GameTriggerRead = &GameTriggerRead;
            _table = t;
        }
        KitBackend.Instance.RegisterTable(Service, (nint)_table);
        FakeTables.Features([OwnedRow, PadRow, PadTriggers.GameCapability]);
        FakeTables.Session(TouchRow, false, "no wired DualSense connected");
        FakeTables.Offline(PadRumble.UsbCapability, "the test kit has no motors");
        FakeTables.Offline(PadTriggers.UsbCapability, "the test kit has no triggers");
    }

    internal static void RefreshTouch(KilnHarness harness)
    {
        if (KitBackend.Instance.Harness != harness) return;
        var state = KitFakes.State<UiInputFakeState>(harness);
        bool connected;
        lock (state.Lock) connected = Array.Exists(state.Touch, pad => pad.DualSense);
        FakeTables.Session(TouchRow, connected, "no wired DualSense connected");
    }

    // a mod of an earlier harness has retired: its subscriptions went with it; a harness starts with no press held
    public void Start(KilnHarness harness)
    {
        GameTriggerPump.ResetForTests(manualTick: true);
        lock (Shared) { Subs.Clear(); GameTriggerListeners.Clear(); }
        PadTouchPump.ResetForTests(manualTick: true);  // its touch samples are numbered from 1 again
        RefreshTouch(harness);
    }

    // the client step that asks each share's Update for its values
    public void BeforeStep(KilnHarness harness, ulong step) => GameInputShare.RunUpdates();

    public void End(KilnHarness harness)
    {
        GameTriggerPump.ResetForTests();
        lock (Shared) { Subs.Clear(); GameTriggerListeners.Clear(); }
        PadTouchPump.ResetForTests();
        FakeTables.Session(TouchRow, false, "no wired DualSense connected");
    }

    public void AddCoverage(List<CoverageRow> rows) =>
        rows.Add(new CoverageRow("Owned key, mouse and controller presses; the controllers' view", CoverageKind.RecordingFake,
            [Service, OwnedRow, PadRow, TouchRow, PadTriggers.GameCapability],
            "KeyInput.Listen with KeyListenFlags.Own (and Pointer, Mouse, Pad) and PadInput on the kit's kiln.ui.input: a test " +
            "plays presses (KilnHarness.Input.Down, Repeat, Up), a focus loss, a world change and a press the game saw after all " +
            "(Leak), and reads what reached the game (Game) and Kiln's other key handlers (Others); the ownership rules are the " +
            "native ones (native/services/ui/tests/own_parity.json runs on both). SetPad and Unplug set what the game's last " +
            "poll of a controller read, and SetDualSense the same for a wired DualSense. PlugDualSense, Touch and " +
            "UnplugDualSense play a wired DualSense's touchpad for PadInput.Touchpad and PadInput.OnTouchpad (handed over at once on the caller's thread), with Kiln's release at a " +
            "focus loss, a world change and an unplug. GameInput.Share and GameInput.Shares (since 1.0; a client-side " +
            "harness, a server one takes nothing): who wins and the filters as listed, each kiln.Step() asks every share's " +
            "Update, and KilnHarness.Input.EndShares, FocusLost and WorldChange play the game's ends; what the game reads " +
            "under a share is not modelled. SetGameTrigger sets the trigger effect that the game requests, for " +
            "PadTriggers.OnGameEffect. Offline: the game window, raw input and XInput themselves, Kiln's menu " +
            "key and Escape ahead of the owners, the key subscribers' and bindings' own answers (Others take nothing), the " +
            "cursor, the DualSense's HID reports, its rumble, the trigger effects a mod sets, the merging of moves not read yet and the quiet while the game " +
            "window is in the back."));

    internal static UiInputFakeState? State =>
        FakeTables.Active(Service) is { } h ? KitFakes.State<UiInputFakeState>(h) : null;

    internal static uint SourceOf(uint vk) =>
        vk is 0x01 or 0x02 ? Pointer
        : vk is 0x04 or 0x05 or 0x06 ? Mouse
        : vk is 0 or 0x03 ? 0
        : vk < 0x100 ? Keys
        : vk is >= 0x200 and <= 0x211 ? Pad
        : 0;

    private static (ulong Handle, uint Sources, nint Fn, nint User)[] Snapshot()
    {
        lock (Shared) return [.. Subs];
    }

    private static uint Call(nint fn, nint user, in UiNative.OwnedInput o)
    {
        var copy = o;
        return ((delegate* unmanaged[Cdecl]<UiNative.OwnedInput*, void*, uint>)fn)(&copy, (void*)user);
    }

    private static UiNative.OwnedInput Record(uint kind, uint vk, int controller, KeyMods mods, Vector2? at, uint end = 0, bool leaked = false) => new()
    {
        Size = (uint)sizeof(UiNative.OwnedInput), Kind = kind, Source = SourceOf(vk), Vk = vk, Mods = (uint)mods,
        Controller = (uint)controller, End = end, Flags = leaked ? UiNative.OwnedLeaked : 0u, X = at?.X ?? 0, Y = at?.Y ?? 0,
    };

    // the notes of one rule (input_own.h Note): made after the state's lock is let go
    private static void Deliver(List<(ulong Sub, UiNative.OwnedInput Rec)> notes)
    {
        if (notes.Count == 0) return;
        var subs = Snapshot();
        foreach (var (sub, rec) in notes)
            foreach (var s in subs)
                if (s.Handle == sub) Call(s.Fn, s.User, rec);
    }

    private static string Code(uint vk, int controller) => controller != 0 ? $"{vk:x}@{controller}" : $"{vk:x}";

    // input_own.h Table.transition: true = ownership decided it, keep = kept from the game
    private static bool Transition(UiInputFakeState st, uint vk, int controller, bool down, bool repeat, KeyMods mods, Vector2? at,
        List<(ulong, UiNative.OwnedInput)> notes, out bool keep)
    {
        keep = false;
        var id = UiInputFakeState.Id(vk, controller);
        if (!st.Claims.TryGetValue(id, out var c)) return false;
        if (!c.Orphan && c.Gen != st.Generation)
        {
            notes.Add((c.Sub, Record(UiNative.OwnedEnd, vk, controller, 0, null, 2)));
            c.Orphan = true;
        }
        if (down && !repeat)
        {
            if (!c.Orphan) notes.Add((c.Sub, Record(UiNative.OwnedEnd, vk, controller, 0, null, 3)));
            st.Claims.Remove(id);
            return false;
        }
        keep = !c.Leaked;
        if (!c.Orphan) notes.Add((c.Sub, Record(down ? UiNative.OwnedRepeat : UiNative.OwnedRelease, vk, controller, mods, at, 0, c.Leaked)));
        if (!down) st.Claims.Remove(id);
        return true;
    }

    /// <summary>A new press (HarnessInput.Down): true = an owner took it (kept from the game and everyone else).</summary>
    internal static bool Press(KilnHarness harness, uint vk, int controller, KeyMods mods, Vector2? at)
    {
        var st = KitFakes.State<UiInputFakeState>(harness);
        var notes = new List<(ulong, UiNative.OwnedInput)>();
        uint gen;
        lock (st.Lock)
        {
            Transition(st, vk, controller, true, false, mods, at, notes, out _);  // a claim whose release never came: lost
            gen = st.Generation;
        }
        Deliver(notes);
        var source = SourceOf(vk);
        if (source != 0 && !FakeTables.Off(OwnedRow))
        {
            var rec = Record(UiNative.OwnedPress, vk, controller, mods, at);
            var id = UiInputFakeState.Id(vk, controller);
            var outer = _offering;
            try
            {
                foreach (var s in Snapshot())
                {
                    if ((s.Sources & source) == 0) continue;
                    _offering = (s.Handle, id, false);
                    if (Call(s.Fn, s.User, rec) != UiNative.OwnTake) continue;
                    lock (st.Lock)
                        st.Claims[id] = new UiInputFakeState.Claim { Sub = s.Handle, Gen = gen, Orphan = _offering.Disowned };
                    return true;
                }
            }
            finally
            {
                _offering = outer;
            }
        }
        lock (st.Lock)
        {
            st.Others.Add($"down {Code(vk, controller)}");
            st.Game.Add($"down {Code(vk, controller)}");
        }
        return false;
    }

    /// <summary>A repeat or a release (HarnessInput.Repeat, Up): true = kept from the game.</summary>
    internal static bool Later(KilnHarness harness, uint vk, int controller, bool down, KeyMods mods, Vector2? at)
    {
        var st = KitFakes.State<UiInputFakeState>(harness);
        var notes = new List<(ulong, UiNative.OwnedInput)>();
        bool handled, keep;
        var what = down ? "repeat" : "up";
        lock (st.Lock)
        {
            handled = Transition(st, vk, controller, down, true, mods, at, notes, out keep);
            if (!handled) st.Others.Add($"{what} {Code(vk, controller)}");
            if (!keep) st.Game.Add($"{what} {Code(vk, controller)}");
        }
        Deliver(notes);
        return keep;
    }

    // ---- input shares (1.0): who holds what and the ends; the game's side of a share is not modelled ----

    private const uint ShareSticksAndTriggers = 1 | 2 | 4 | 8, SharePad = 32, ShareMouse = 64, ShareMove = 128;
    private static ulong _nextShare = 0x7100;

    /// <summary>Ends the shares <paramref name="why"/> (kiln_ui_input.h KILN_UI_SHARE_END_*) ends and tells them.</summary>
    internal static void EndShares(KilnHarness harness, uint why)
    {
        var st = KitFakes.State<UiInputFakeState>(harness);
        List<UiInputFakeState.Share> ended;
        lock (st.Lock)
        {
            ended = why switch
            {
                3 => st.Shares.Where(s => (s.Values.What & (SharePad | ShareMouse)) != 0).ToList(),
                5 => st.Shares.Where(s => (s.Values.What & ShareMouse) != 0).TakeLast(1).ToList(),
                6 => st.Shares.Where(s => (s.Values.What & SharePad) != 0).TakeLast(1).ToList(),
                _ => [.. st.Shares],
            };
            st.Shares.RemoveAll(ended.Contains);
        }
        foreach (var s in ended)
            if (s.End != 0) ((delegate* unmanaged[Cdecl]<ulong, uint, void*, void>)s.End)(s.Handle, why, (void*)s.User);
    }

    private static bool Valid(UiNative.Share* s) => s != null && s->Size >= (uint)sizeof(UiNative.Share) && s->What != 0 &&
                                                    (s->What & ~255u) == 0 && s->Reserved == 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ShareTake(ulong owner, UiNative.Share* values, delegate* unmanaged[Cdecl]<ulong, uint, void*, void> end,
                                 void* user, ulong* out_)
    {
        if (out_ != null) *out_ = 0;
        if (!Valid(values) || out_ == null) return FakeTables.InvalidArgument;
        // as the native side: a server has no input to share
        if (KitBackend.Instance.Harness is { Options.Side: HarnessSide.DedicatedServer }) return FakeTables.Unavailable;
        if (State is not { } st) return FakeTables.Unavailable;
        var share = new UiInputFakeState.Share
        {
            Owner = owner,
            Values = *values,
            Why = values->Why.Len == 0 ? "" : System.Text.Encoding.UTF8.GetString(values->Why.Ptr, (int)Math.Min(values->Why.Len, 63)),
            End = (nint)end,
            User = (nint)user,
            Taken = Environment.TickCount64,
        };
        share.Values.Why = default;
        lock (st.Lock)
        {
            share.Handle = ++_nextShare;
            st.Shares.Add(share);
        }
        *out_ = share.Handle;
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ShareSet(ulong handle, UiNative.Share* values)
    {
        if (!Valid(values)) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.Unavailable;
        lock (st.Lock)
        {
            if (st.Shares.Find(s => s.Handle == handle) is not { } share) return FakeTables.NotFound;
            share.Values = *values;
            share.Values.Why = default;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ShareEndOf(ulong handle)
    {
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock) return st.Shares.RemoveAll(s => s.Handle == handle) > 0 ? FakeTables.Ok : FakeTables.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ShareList(UiNative.ShareInfo* items, uint itemSize, uint cap, uint* count)
    {
        if (count == null || (items == null && cap != 0) || (items != null && itemSize < (uint)sizeof(UiNative.ShareInfo)))
            return FakeTables.InvalidArgument;
        *count = 0;
        if (State is not { } st) return FakeTables.Ok;
        lock (st.Lock)
        {
            *count = (uint)st.Shares.Count;
            // per channel the newest decides; a whole pad is above every stick and trigger
            var deciding = new uint[st.Shares.Count];
            uint taken = st.Shares.Any(s => (s.Values.What & SharePad) != 0) ? ShareSticksAndTriggers : 0u;
            for (var i = st.Shares.Count - 1; i >= 0; i--)
            {
                deciding[i] = st.Shares[i].Values.What & ~taken;
                taken |= st.Shares[i].Values.What;
            }
            for (var i = 0; i < st.Shares.Count && i < cap; i++)
            {
                var s = st.Shares[i];
                var v = s.Values;
                var info = (UiNative.ShareInfo*)((byte*)items + i * itemSize);
                *info = new UiNative.ShareInfo
                {
                    Size = (uint)sizeof(UiNative.ShareInfo), What = v.What, Deciding = deciding[i], Handle = s.Handle, Owner = s.Owner,
                    LeftX = v.LeftX, LeftY = v.LeftY, RightX = v.RightX, RightY = v.RightY, LeftTrigger = v.LeftTrigger,
                    RightTrigger = v.RightTrigger, MouseLook = v.MouseLook, MoveX = v.MoveX, MoveY = v.MoveY,
                    AgeMs = (ulong)Math.Max(0, Environment.TickCount64 - s.Taken),
                };
                var bytes = System.Text.Encoding.UTF8.GetBytes(s.Why);
                for (var b = 0; b < bytes.Length && b < 63; b++) info->Why[b] = bytes[b];
            }
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ShareMovement(float* xy)
    {
        if (xy == null) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (st.Shares.LastOrDefault(s => (s.Values.What & ShareMove) != 0) is not { } share) return FakeTables.NotFound;
            xy[0] = share.Values.MoveX;
            xy[1] = share.Values.MoveY;
        }
        return FakeTables.Ok;
    }

    internal static void FocusLost(KilnHarness harness)
    {
        EndShares(harness, 1);
        var st = KitFakes.State<UiInputFakeState>(harness);
        var notes = new List<(ulong, UiNative.OwnedInput)>();
        lock (st.Lock)
        {
            // a controller's claims stay (XInput does not follow the window's focus): their releases are their owners'
            foreach (var (id, c) in st.Claims.Where(p => (p.Key & 0xFFFF) < 0x200).OrderBy(p => p.Key).ToList())
            {
                if (!c.Orphan) notes.Add((c.Sub, Record(UiNative.OwnedEnd, id & 0xFFFF, (int)(id >> 16), 0, null, 1)));
                st.Claims.Remove(id);
            }
        }
        Deliver(notes);
    }

    internal static void WorldChange(KilnHarness harness)
    {
        EndShares(harness, 2);
        var st = KitFakes.State<UiInputFakeState>(harness);
        var notes = new List<(ulong, UiNative.OwnedInput)>();
        bool listening;
        lock (Shared) listening = GameTriggerListeners.Count != 0;
        lock (st.Lock)
        {
            st.Generation++;
            if (st.GameTrigger.Effect != 0)
            {
                st.GameTrigger = (0, st.GameTrigger.Setting);
                if (listening) RecordGameTrigger(st, st.GameTrigger);
            }
            // As in GameRequests.world, retain the last state without inventing another release.
            if (!listening) st.GameTriggerChanges.Clear();
            else if (st.GameTriggerChanges.Count > 1) st.GameTriggerChanges.RemoveRange(0, st.GameTriggerChanges.Count - 1);
            foreach (var (id, c) in st.Claims.OrderBy(p => p.Key))
                if (!c.Orphan && c.Gen != st.Generation)
                {
                    notes.Add((c.Sub, Record(UiNative.OwnedEnd, id & 0xFFFF, (int)(id >> 16), 0, null, 2)));
                    c.Orphan = true;
                }
        }
        Deliver(notes);
        if (listening) GameTriggerPump.Pump();
    }

    internal static void Leak(KilnHarness harness, uint vk, int controller)
    {
        var st = KitFakes.State<UiInputFakeState>(harness);
        lock (st.Lock)
        {
            if (st.Claims.TryGetValue(UiInputFakeState.Id(vk, controller), out var c)) c.Leaked = true;
            st.Game.Add($"down {Code(vk, controller)}");
        }
    }

    internal static bool Hidden(KilnHarness harness, uint vk, int controller)
    {
        var st = KitFakes.State<UiInputFakeState>(harness);
        lock (st.Lock) return st.Claims.TryGetValue(UiInputFakeState.Id(vk, controller), out var c) && !c.Leaked;
    }

    private static void DisownLocked(UiInputFakeState st, ulong sub, uint id)
    {
        foreach (var (k, c) in st.Claims)
            if (!c.Orphan && c.Sub == sub && (id == 0 || k == id)) c.Orphan = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeOwned(ulong owner, uint sources, delegate* unmanaged[Cdecl]<UiNative.OwnedInput*, void*, uint> fn, void* user, ulong* out_)
    {
        if (fn == null || sources == 0 || (sources & ~15u) != 0) return FakeTables.InvalidArgument;
        if (FakeTables.Off(OwnedRow) || State is null) return FakeTables.Unavailable;
        lock (Shared)
        {
            var h = ++_nextHandle;
            Subs.Add((h, sources, (nint)fn, (nint)user));
            if (out_ != null) *out_ = h;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong h)
    {
        bool found;
        lock (Shared) found = Subs.RemoveAll(s => s.Handle == h) > 0;
        if (!found) return FakeTables.NotFound;
        if (State is { } st)
            lock (st.Lock) DisownLocked(st, h, 0);
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Disown(ulong h, uint vk, uint controller)
    {
        if (h == 0 || State is not { } st) return 0;
        lock (st.Lock)
        {
            var id = vk == 0 ? 0u : UiInputFakeState.Id(vk, (int)controller);
            var n = st.Claims.Count(p => !p.Value.Orphan && p.Value.Sub == h && (id == 0 || p.Key == id));
            DisownLocked(st, h, id);
            // inside the call that offers a press to h: that press too, once it is taken
            if (_offering.Sub == h && !_offering.Disowned && (id == 0 || id == _offering.Id))
            {
                _offering.Disowned = true;
                n++;
            }
            return (uint)n;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Owns(ulong h, uint vk, uint controller)
    {
        if (h == 0 || State is not { } st) return 0;
        lock (st.Lock)
            return st.Claims.TryGetValue(UiInputFakeState.Id(vk, (int)controller), out var c) && !c.Orphan && c.Sub == h ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PadStateOf(uint controller, UiNative.PadState* out_)
    {
        if (out_ == null || out_->Size < (uint)sizeof(UiNative.PadState) || controller > 3) return FakeTables.InvalidArgument;
        *out_ = default;
        out_->Size = (uint)sizeof(UiNative.PadState);
        out_->Controller = controller;
        if (FakeTables.Off(PadRow) || State is not { } st) return FakeTables.Unavailable;
        lock (st.Lock)
        {
            *out_ = st.Pads[controller];
            out_->Size = (uint)sizeof(UiNative.PadState);
            out_->Controller = controller;
            uint owned = 0;
            foreach (var (id, c) in st.Claims)
                if (!c.Orphan && (id >> 16) == controller && (id & 0xFFFF) is >= 0x200 and <= 0x211) owned |= 1u << (int)((id & 0xFFFF) - 0x200);
            out_->Owned = owned;
            out_->Hidden |= owned;
        }
        return FakeTables.Ok;
    }

    // ---- rumble: no motors here (0.2.0-dev.32.37 slots, UNAVAILABLE as on a client without XInput or a wired DualSense) ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RumblePlay(ulong owner, UiNative.Rumble* r, ulong* handle)
    {
        if (handle != null) *handle = 0;
        return r == null || handle == null ? FakeTables.InvalidArgument : FakeTables.Unavailable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RumbleStop(ulong handle) => FakeTables.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint RumbleStopOwner(ulong owner) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RumbleStateOf(uint controller, UiNative.RumbleState* out_)
    {
        if (out_ == null || out_->Size < UiNative.RumbleStateV1Size || controller > 3) return FakeTables.InvalidArgument;
        var size = out_->Size;
        var written = size >= (uint)sizeof(UiNative.RumbleState)
            ? (uint)sizeof(UiNative.RumbleState) : UiNative.RumbleStateV1Size;
        new Span<byte>(out_, (int)written).Clear();
        out_->Size = size;
        out_->Controller = controller;
        out_->LastResult = uint.MaxValue;
        return FakeTables.Unavailable;  // UNAVAILABLE still fills it
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetGameRumble(uint on, float strength) => FakeTables.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint GameRumble(float* strength)
    {
        if (strength != null) *strength = 0;
        return 0;
    }

    // ---- the touchpad (0.2.0-dev.33.3): a wired DualSense the test plugged in (native/services/ui/dualsense.h) ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TouchStatusOf(uint controller, UiNative.TouchStatus* out_)
    {
        if (out_ == null || out_->Size < (uint)sizeof(UiNative.TouchStatus) || controller > 3) return FakeTables.InvalidArgument;
        var size = out_->Size;
        *out_ = default;
        out_->Size = size;
        out_->Controller = controller;
        if (FakeTables.Off(TouchRow) || State is not { } st) return FakeTables.Unavailable;
        lock (st.Lock)
        {
            var t = st.Touch[controller];
            if (t.DualSense)
            {
                out_->Backend = UiNative.PadBackendDualSenseUsb;
                out_->Slot = UiNative.PadSlotReady;
                out_->Contacts = 1;
            }
            else if (st.Pads[controller].Connected != 0)
            {
                out_->Backend = UiNative.PadBackendXInput;
                out_->Slot = UiNative.PadSlotOccupied;
            }
            else if (t.Unplugged) out_->Slot = UiNative.PadSlotDisconnected;
            out_->Samples = t.Published;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TouchRead(ulong after, UiNative.TouchSample* out_, uint itemSize, uint cap, uint* written)
    {
        if (written == null) return FakeTables.InvalidArgument;
        *written = 0;
        if ((out_ == null && cap > 0) || itemSize < (uint)sizeof(UiNative.TouchSample)) return FakeTables.InvalidArgument;
        if (FakeTables.Off(TouchRow) || State is not { } st) return FakeTables.Unavailable;
        uint n = 0;
        lock (st.Lock)
            foreach (var s in st.Samples)
            {
                if (n >= cap) break;
                if (s.Seq <= after) continue;
                var copy = s;
                if (n == 0 && after < st.DroppedUpto) copy.Flags |= UiNative.TouchGap;
                *(UiNative.TouchSample*)((byte*)out_ + (nuint)n * itemSize) = copy;
                ++n;
            }
        *written = n;
        return FakeTables.Ok;
    }

    // ---- adaptive triggers (1.0.0): the kit has no triggers; a test sets the effect that the game requests ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TriggerPlay(ulong owner, UiNative.Trigger* t, ulong* handle)
    {
        if (handle != null) *handle = 0;
        return t == null || handle == null ? FakeTables.InvalidArgument : FakeTables.Unavailable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TriggerStop(ulong handle) => FakeTables.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TriggerGet(ulong handle, UiNative.Trigger* request) =>
        request == null || request->Size < (uint)sizeof(UiNative.Trigger) ? FakeTables.InvalidArgument : FakeTables.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint TriggerStopOwner(ulong owner) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TriggerStateOf(uint controller, UiNative.TriggerState* out_) =>
        out_ == null || out_->Size < (uint)sizeof(UiNative.TriggerState) || controller > 3
            ? FakeTables.InvalidArgument : FakeTables.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GameTriggerListen(ulong owner, ulong* handle)
    {
        if (handle == null) return FakeTables.InvalidArgument;
        *handle = 0;
        if (FakeTables.Off(PadTriggers.GameCapability) || State is not { } st) return FakeTables.Unavailable;
        bool first;
        lock (Shared)
        {
            first = GameTriggerListeners.Count == 0;
            GameTriggerListeners.Add(*handle = ++_nextHandle);
        }
        // As in the game: the first request after a listener comes is recorded, even without a change.
        if (first) lock (st.Lock) RecordGameTrigger(st, st.GameTrigger);
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GameTriggerUnlisten(ulong handle)
    {
        lock (Shared) return GameTriggerListeners.Remove(handle) ? FakeTables.Ok : FakeTables.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GameTriggerRead(ulong after, UiNative.GameTrigger* out_, uint itemSize, uint cap, uint* written)
    {
        if (written == null) return FakeTables.InvalidArgument;
        *written = 0;
        if ((out_ == null && cap > 0) || itemSize < (uint)sizeof(UiNative.GameTrigger)) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.Ok;
        uint n = 0;
        lock (st.Lock)
            foreach (var w in st.GameTriggerChanges)
            {
                if (n >= cap) break;
                if (w.Seq <= after) continue;
                var copy = w;
                if (n == 0 && w.Seq > after + 1) copy.Flags |= UiNative.GameTriggerGap;
                *(UiNative.GameTrigger*)((byte*)out_ + (nuint)n * itemSize) = copy;
                ++n;
            }
        *written = n;
        return FakeTables.Ok;
    }

    /// <summary>The game requests this effect from now on (HarnessInput.SetGameTrigger).</summary>
    internal static void SetGameTrigger(UiInputFakeState st, uint effect, uint setting)
    {
        bool listening;
        lock (Shared) listening = GameTriggerListeners.Count != 0;
        lock (st.Lock)
        {
            if (st.GameTrigger == (effect, setting)) return;
            st.GameTrigger = (effect, setting);
            if (listening) RecordGameTrigger(st, st.GameTrigger);
        }
    }

    // Call under st.Lock.
    private static void RecordGameTrigger(UiInputFakeState st, (uint Effect, uint Setting) trigger)
    {
        if (st.GameTriggerChanges.Count >= GameTriggersKept) st.GameTriggerChanges.RemoveAt(0);
        st.GameTriggerChanges.Add(new UiNative.GameTrigger
        {
            Size = (uint)sizeof(UiNative.GameTrigger), Effect = trigger.Effect, Setting = trigger.Setting, Seq = ++st.GameTriggerSeq,
            TimeMs = (ulong)Environment.TickCount64,
        });
    }

    // One report of the touchpad at controller (dualsense.h Feed.report with the game window in front); true when it was
    // a change. Under st.Lock.
    internal static bool TouchReport(UiInputFakeState st, int controller, bool clicked, float? x)
    {
        var p = st.Touch[controller];
        p.PhysClick = clicked;
        if (p.Hold && !clicked) p.Hold = false;  // the press held across a reset came up: the next one counts
        var click = clicked && !p.Hold;
        var active = x is not null;
        var at = x ?? p.X;
        if (p.Seen && click == p.Click && active == p.Active && at == p.X) return false;
        var s = Sample(st, controller, click, click && !p.Click, !click && p.Click, active, at, 0);
        p.Seen = true;
        p.Click = click;
        p.Active = active;
        p.X = at;
        Publish(st, p, s);
        return true;
    }

    // Kiln lets go of what controller holds (dualsense.h Feed.reset): a RESET sample when a click or a finger was held. Under
    // st.Lock.
    internal static bool TouchReset(UiInputFakeState st, int controller)
    {
        var p = st.Touch[controller];
        if (p.PhysClick) p.Hold = true;
        var held = p.Seen && (p.Click || p.Active);
        if (held) Publish(st, p, Sample(st, controller, false, false, p.Click, false, p.X, UiNative.TouchReset));
        p.Click = p.Active = false;
        return held;
    }

    private static UiNative.TouchSample Sample(UiInputFakeState st, int controller, bool clicked, bool down, bool up, bool active,
        float x, uint flags) => new()
    {
        Size = (uint)sizeof(UiNative.TouchSample),
        Controller = (uint)controller,
        TimeMs = (ulong)Environment.TickCount64,
        Clicked = clicked ? (byte)1 : (byte)0,
        ClickDown = down ? (byte)1 : (byte)0,
        ClickUp = up ? (byte)1 : (byte)0,
        Contacts = 1,
        Flags = flags,
        Contact0 = new UiNative.TouchContact { Id = 0, Active = active ? (byte)1 : (byte)0, X = x },
    };

    private static void Publish(UiInputFakeState st, UiInputFakeState.Touchpad p, UiNative.TouchSample s)
    {
        s.Seq = ++st.Seq;
        if (st.Samples.Count >= TouchKept)
        {
            st.DroppedUpto = st.Samples[0].Seq;
            st.Samples.RemoveAt(0);
        }
        st.Samples.Add(s);
        ++p.Published;
    }
}
