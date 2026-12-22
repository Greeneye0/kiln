// SPDX-License-Identifier: MIT
// PadInput.Touchpad / PadInput.OnTouchpad (since 0.2.0-dev.33.3, kiln#271): a wired DualSense's touchpad through
// kiln.ui.input's touch_status and touch_read. What each controller slot says (a wired DualSense, XInput, Bluetooth, Steam,
// an unplugged one, refusals, bad values), the samples handed to subscribers in order once a frame on the UI tick (a press
// and a release between two frames are two calls, a finger put down, moved and lifted, Kiln's reset and a gap, two pads),
// what is never handed over (changes from before the subscription, a sample twice, impossible samples), disposed and
// unloaded subscribers, a handler that throws, an older kiln.ui.input without the touch slots, and the never-null names.
// The native half (report parsing, slots, the feed, the HID transport over fakes) is
// native/services/ui/tests/dualsense_test.cpp. No game: a fake table.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.PadTouchTests;

[Collection(UiSerial.Name)]
public sealed unsafe class PadTouchTests : IDisposable
{
    private static readonly List<UiNative.TouchSample> Samples = [];
    private static UiNative.TouchStatus _status;
    private static int _statusResult, _readResult, _reads, _statusCalls;
    private static ulong _seq;
    private static nint _uiTick;
    private static bool _refuseTick;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly UiNative.InputTable* _input;

    public PadTouchTests()
    {
        FakeUiTable.Install();
        _uiTick = 0;
        _refuseTick = false;
        FakeUiTable.Table->Base.Base.Base.SubscribeUiTick = &SubscribeTick;
        Backend.Current = new FakeUiTable.Backend();
        lock (Samples) Samples.Clear();
        _status = default;
        _statusResult = _readResult = _reads = _statusCalls = 0;
        _seq = 0;
        UiNative.ResetForTests();
        PadTouchPump.ResetForTests();
        _input = (UiNative.InputTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.InputTable));
        _input->Header = new ServiceHeader { Size = (uint)sizeof(UiNative.InputTable), Version = 1 };
        _input->PadStateFn = &PadStateOf;
        _input->RumblePlay = &Play;  // the rumble slots, so that PadRumble.State reads (InputHasRumble wants all six)
        _input->RumbleStop = &Stop;
        _input->RumbleStopOwner = &StopOwner;
        _input->RumbleStateFn = &RumbleStateOf;
        _input->SetGameRumble = &SetGame;
        _input->GameRumble = &Game;
        _input->TouchStatusFn = &StatusOf;
        _input->TouchRead = &Read;
        UiNative.SetInputForTests(_input);
    }

    public void Dispose()
    {
        PadTouchPump.ResetForTests();
        UiNative.SetInputForTests(null);
        NativeMemory.Free(_input);
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PadStateOf(uint controller, UiNative.PadState* out_) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Play(ulong owner, UiNative.Rumble* r, ulong* handle) => 3;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Stop(ulong handle) => 2;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint StopOwner(ulong owner) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetGame(uint on, float strength) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Game(float* strength) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RumbleStateOf(uint controller, UiNative.RumbleState* out_)
    {
        if (out_->Size < UiNative.RumbleStateV1Size) return 1;
        out_->Controller = controller;
        if (out_->Size >= sizeof(UiNative.RumbleState) && UiNative.Input->Header.Size >= UiNative.InputTouchSize)
        {
            out_->Backend = _status.Backend;
            out_->Slot = _status.Slot;
        }
        return _statusResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StatusOf(uint controller, UiNative.TouchStatus* out_)
    {
        Interlocked.Increment(ref _statusCalls);
        if (out_ == null || out_->Size < (uint)sizeof(UiNative.TouchStatus) || controller > 3) return 2;
        var size = out_->Size;
        *out_ = _status;
        out_->Size = size;
        out_->Controller = controller;
        return _statusResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong after, UiNative.TouchSample* out_, uint itemSize, uint cap, uint* written)
    {
        Interlocked.Increment(ref _reads);
        if (written == null) return 2;
        *written = 0;
        if (_readResult != 0) return _readResult;
        if (itemSize < (uint)sizeof(UiNative.TouchSample) || (out_ == null && cap > 0)) return 2;
        uint n = 0;
        lock (Samples)
            foreach (var s in Samples)
            {
                if (n >= cap) break;
                if (s.Seq <= after) continue;
                *(UiNative.TouchSample*)((byte*)out_ + (nuint)n * itemSize) = s;
                ++n;
            }
        *written = n;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeTick(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void> fn, void* user, ulong* handle)
    {
        if (_refuseTick) { *handle = 0; return -1; }
        _uiTick = (nint)fn;
        *handle = 912;
        return 0;
    }

    /// <summary>One game UI frame.</summary>
    private static void Frame()
    {
        if (_uiTick == 0) return;
        UiNative.Screen screen = default;
        ((delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void>)_uiTick)(&screen, null);
    }

    private static UiNative.TouchSample Push(uint controller = 0, bool clicked = false, bool down = false, bool up = false,
        bool active = false, float x = 0, uint flags = 0, byte contacts = 1)
    {
        var s = new UiNative.TouchSample
        {
            Size = (uint)sizeof(UiNative.TouchSample),
            Controller = controller,
            Seq = ++_seq,
            TimeMs = 5000 + _seq,
            Clicked = clicked ? (byte)1 : (byte)0,
            ClickDown = down ? (byte)1 : (byte)0,
            ClickUp = up ? (byte)1 : (byte)0,
            Contacts = contacts,
            Flags = flags,
            Contact0 = new UiNative.TouchContact { Id = 0, Active = active ? (byte)1 : (byte)0, X = x },
        };
        lock (Samples) Samples.Add(s);
        return s;
    }

    private static void Add(UiNative.TouchSample s)
    {
        lock (Samples) Samples.Add(s);
    }

    [Fact]
    public void The_mirrors_are_kiln_ui_input_h_s_layout()
    {
        Assert.Equal(32, sizeof(UiNative.TouchStatus));
        Assert.Equal(24, (int)Marshal.OffsetOf<UiNative.TouchStatus>(nameof(UiNative.TouchStatus.Samples)));
        Assert.Equal(12, sizeof(UiNative.TouchContact));
        Assert.Equal(4, (int)Marshal.OffsetOf<UiNative.TouchContact>(nameof(UiNative.TouchContact.X)));
        Assert.Equal(56, sizeof(UiNative.TouchSample));
        Assert.Equal(8, (int)Marshal.OffsetOf<UiNative.TouchSample>(nameof(UiNative.TouchSample.Seq)));
        Assert.Equal(24, (int)Marshal.OffsetOf<UiNative.TouchSample>(nameof(UiNative.TouchSample.Clicked)));
        Assert.Equal(28, (int)Marshal.OffsetOf<UiNative.TouchSample>(nameof(UiNative.TouchSample.Flags)));
        Assert.Equal(32, (int)Marshal.OffsetOf<UiNative.TouchSample>(nameof(UiNative.TouchSample.Contact0)));
        Assert.Equal(44, (int)Marshal.OffsetOf<UiNative.TouchSample>(nameof(UiNative.TouchSample.Reserved)));
        Assert.Equal(96, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.TouchStatusFn)));
        Assert.Equal(104, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.TouchRead)));
        Assert.Equal(112u, UiNative.InputTouchSize);
        Assert.Equal((0u, 1u, 2u), (UiNative.PadBackendNone, UiNative.PadBackendXInput, UiNative.PadBackendDualSenseUsb));
        Assert.Equal((1u, 2u), (UiNative.TouchReset, UiNative.TouchGap));
        Assert.Equal("ui.pad_touch", PadInput.TouchpadCapability);
        Assert.Equal("ui.pad_rumble.usb", PadRumble.UsbCapability);
    }

    [Fact]
    public void Touchpad_says_what_is_at_each_slot()
    {
        _status = new UiNative.TouchStatus { Backend = 2, Slot = 1, Contacts = 1, Samples = 5 };
        var t = PadInput.Touchpad(1);
        Assert.True(t.Available);
        Assert.Equal((1, PadBackend.DualSenseUsb, 1, 5UL), (t.Controller, t.Backend, t.Contacts, t.Samples));
        Assert.Contains("wired DualSense", t.Reason);
        Assert.Equal("controller 1 touchpad: ready", t.DisplayName);

        _status = new UiNative.TouchStatus { Backend = 1, Slot = 1 };  // an Xbox controller, or Steam Input's
        t = PadInput.Touchpad();
        Assert.False(t.Available);
        Assert.Equal((0, PadBackend.XInput, 0), (t.Controller, t.Backend, t.Contacts));
        Assert.Contains("XInput", t.Reason);
        Assert.Equal("controller 0 touchpad: not available", t.DisplayName);

        var why = new Dictionary<uint, string>
        {
            [UiNative.PadSlotOccupied] = "Steam",
            [UiNative.PadSlotUnsupported] = "does not read",
            [UiNative.PadSlotBluetooth] = "Bluetooth",
            [UiNative.PadSlotDisconnected] = "unplugged",
            [UiNative.PadSlotAbsent] = "no controller",
        };
        foreach (var (slot, words) in why)
        {
            _status = new UiNative.TouchStatus { Backend = 0, Slot = slot, Contacts = 1 };
            t = PadInput.Touchpad(3);
            Assert.False(t.Available);
            Assert.Equal(0, t.Contacts);  // never a contact count where no samples come
            Assert.Contains(words, t.Reason);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => PadInput.Touchpad(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PadInput.Touchpad(4));
    }

    [Fact]
    public void Touchpad_takes_refusals_and_bad_values()
    {
        _statusResult = 3;  // UNAVAILABLE: not a game client with its window, no hid.dll
        _status = new UiNative.TouchStatus { Backend = 2, Slot = 1, Contacts = 1 };
        var t = PadInput.Touchpad();
        Assert.False(t.Available);
        Assert.Equal(PadBackend.None, t.Backend);
        Assert.Equal(PadTouchPump.NoBackend, t.Reason);

        _statusResult = 9;
        t = PadInput.Touchpad();
        Assert.False(t.Available);
        Assert.Contains("refused", t.Reason);

        _statusResult = 0;
        _status = new UiNative.TouchStatus { Backend = 99, Slot = 1, Contacts = 1 };  // a backend this Kiln.Ui does not know
        t = PadInput.Touchpad();
        Assert.False(t.Available);
        Assert.Equal(PadBackend.None, t.Backend);

        _status = new UiNative.TouchStatus { Backend = 2, Slot = 1, Contacts = 9, Flags = 1 };
        t = PadInput.Touchpad();
        Assert.True(t.Available);
        Assert.Equal(1, t.Contacts);  // only the first contact is qualified
    }

    [Fact]
    public void Rumble_state_names_the_backend_and_the_reason()
    {
        _status = new UiNative.TouchStatus { Backend = 2, Slot = 1 };
        var r = PadRumble.State(2);
        Assert.Equal(PadBackend.DualSenseUsb, r.Backend);
        Assert.Contains("wired DualSense", r.Reason);
        _input->TouchRead = null;  // disjoint optional slots, the rumble ABI is still current
        Assert.False(UiNative.InputHasTouch);
        Assert.Equal(PadBackend.DualSenseUsb, PadRumble.State(2).Backend);
        _input->TouchRead = &Read;
        _status = new UiNative.TouchStatus { Backend = 1, Slot = 1 };
        Assert.Equal(PadBackend.XInput, PadRumble.State(0).Backend);
        _status = new UiNative.TouchStatus { Backend = 0, Slot = UiNative.PadSlotBluetooth };
        r = PadRumble.State(0);
        Assert.Equal(PadBackend.None, r.Backend);
        Assert.Contains("Bluetooth", r.Reason);
        _statusResult = UiNative.Unavailable;
        Assert.Contains("Bluetooth", PadRumble.State(0).Reason);  // the USB-only machine has no XInput library
        _statusResult = UiNative.Ok;
        _status = new UiNative.TouchStatus { Backend = 0, Slot = UiNative.PadSlotOccupied };
        Assert.Contains("Steam", PadRumble.State(0).Reason);
        _status = new UiNative.TouchStatus { Backend = 77, Slot = 1 };
        Assert.Equal(PadBackend.None, PadRumble.State(0).Backend);
        Assert.Equal(new PadRumbleState(3, 0, 0, 0, 0, 0), PadRumble.State(3) with { Backend = PadBackend.None, Reason = "" });
    }

    [Fact]
    public void An_older_kiln_ui_input_has_no_touchpad()
    {
        _input->Header.Size = UiNative.InputRumbleSize;  // 0.2.0-dev.32.37 .. 32.38: rumble, no touch slots
        Assert.False(UiNative.InputHasTouch);
        var t = PadInput.Touchpad(2);
        Assert.False(t.Available);
        Assert.Equal(PadTouchPump.NoTouchTable, t.Reason);
        Assert.Equal(0, _statusCalls);  // never past the table's end
        var e = Assert.Throws<KilnUnavailableException>(() => PadInput.OnTouchpad(_ => { }));
        Assert.Equal(PadInput.TouchpadCapability, e.Capability);
        Assert.Equal(PadBackend.XInput, PadRumble.State(0).Backend);  // its rumble is XInput's
        Assert.Equal(0, PadTouchPump.Pump());
        Assert.Equal(0, _reads);

        UiNative.SetInputForTests(null);  // no kiln.ui.input at all
        Assert.False(PadInput.Touchpad().Available);
        Assert.Throws<KilnUnavailableException>(() => PadInput.OnTouchpad(_ => { }));
        Assert.Throws<ArgumentNullException>(() => PadInput.OnTouchpad(null!));
    }

    [Fact]
    public void OnTouchpad_hands_each_change_in_order_once_a_frame()
    {
        Push(clicked: true, down: true);  // before the subscription: not this subscriber's
        var got = new List<PadTouch>();
        using var sub = PadInput.OnTouchpad(got.Add);
        Assert.NotEqual(0, _uiTick);
        Frame();
        Assert.Empty(got);

        Push(clicked: false, up: true);  // the press from before comes up ...
        Push(clicked: true, down: true);  // ... and a press and a release between two frames are two calls
        Push(clicked: false, up: true);
        Assert.Empty(got);  // nothing before the frame
        Frame();
        Assert.Equal(3, got.Count);
        Assert.True(got[0].ClickUp);
        Assert.False(got[0].Clicked);
        Assert.True(got[1].ClickDown);
        Assert.True(got[1].Clicked);
        Assert.True(got[2].ClickUp);
        Assert.Equal("controller 0 touchpad: pressed, finger 1 lifted", got[1].DisplayName);

        got.Clear();
        Push(active: true, x: 0.25f);  // a finger put down, moved, lifted
        Push(active: true, x: 0.5f);
        Push(active: false, x: 0.5f);
        Frame();
        Assert.Equal(3, got.Count);
        Assert.All(got, g => Assert.Single(g.Fingers));
        Assert.Equal((true, 0.25f), (got[0].Fingers[0].Active, got[0].Fingers[0].X));
        Assert.Equal((true, 0.5f), (got[1].Fingers[0].Active, got[1].Fingers[0].X));
        Assert.Equal((false, 0.5f), (got[2].Fingers[0].Active, got[2].Fingers[0].X));  // a lifted finger keeps its X
        Assert.Null(typeof(TouchContact).GetProperty("Y"));
        Assert.Null(typeof(TouchpadStatus).GetProperty("HasY"));
        Assert.Equal("finger 1 at 25% from the left", got[0].Fingers[0].DisplayName);
        Assert.True(got[0].Sequence < got[1].Sequence && got[1].Sequence < got[2].Sequence);
        Assert.Equal(5000 + got[0].Sequence, got[0].TimeMs);

        got.Clear();
        Frame();  // never twice
        Assert.Empty(got);
    }

    [Fact]
    public void A_busy_frame_hands_every_sample_and_the_flags()
    {
        var got = new List<PadTouch>();
        using var sub = PadInput.OnTouchpad(got.Add);
        for (var i = 0; i < 150; ++i) Push(active: true, x: i / 150f);  // more than one read's batch
        Push(flags: UiNative.TouchReset);  // the window lost the front: Kiln's release
        Push(active: true, x: 0.9f, flags: UiNative.TouchGap);
        Assert.Equal(152, PadTouchPump.Pump());
        Assert.Equal(152, got.Count);
        for (var i = 1; i < got.Count; ++i) Assert.True(got[i - 1].Sequence < got[i].Sequence);
        Assert.True(got[150].Reset);
        Assert.False(got[150].Clicked);
        Assert.Equal("controller 0 touchpad: released by Kiln, finger 1 lifted", got[150].DisplayName);
        Assert.True(got[151].Gap);
        Assert.False(got[151].Reset);
    }

    [Fact]
    public void Two_pads_come_through_with_their_slots()
    {
        var got = new List<(int, bool)>();
        using var sub = PadInput.OnTouchpad(t => got.Add((t.Controller, t.Clicked)));
        Push(controller: 0, clicked: true, down: true);
        Push(controller: 2, clicked: true, down: true);
        Push(controller: 0, up: true);
        Frame();
        Assert.Equal(new[] { (0, true), (2, true), (0, false) }, got);
    }

    [Fact]
    public void Impossible_samples_are_skipped_and_values_kept_in_range()
    {
        var got = new List<PadTouch>();
        using var sub = PadInput.OnTouchpad(got.Add);
        Push(controller: 7, clicked: true, down: true);  // no such controller
        var small = Push(active: true, x: 0.5f);
        lock (Samples) Samples[^1] = small with { Size = 8 };  // not kiln.ui.input's size
        var odd = Push(active: true, x: float.NaN, contacts: 9);
        odd.Reserved = new UiNative.TouchContact { Id = 1, Active = 1, X = 3f, Reserved0 = 1 };
        lock (Samples) Samples[^1] = odd;
        Push(active: true, x: -2f, contacts: 0);
        Frame();
        Assert.Equal(2, got.Count);
        Assert.Single(got[0].Fingers);  // never publish the unverified second contact
        Assert.Equal(0f, got[0].Fingers[0].X);  // not a number: 0
        Assert.Empty(got[1].Fingers);
        Assert.Equal("controller 0 touchpad: not pressed, no finger", got[1].DisplayName);
        got.Clear();
        Frame();
        Assert.Empty(got);  // the skipped ones are not read again
    }

    [Fact]
    public void Disposed_and_unloaded_subscribers_get_nothing()
    {
        var a = new List<PadTouch>();
        var b = new List<PadTouch>();
        var c = new List<PadTouch>();
        var subA = PadInput.OnTouchpad(a.Add);
        IDisposable? subB = null;
        subB = PadInput.OnTouchpad(t => { b.Add(t); subB!.Dispose(); });  // disposes itself in its first call
        var mod = HostAccess.CreateContext(new ModInfo("toucher", "Toucher", "1.0.0", "."), 73, ".");
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { PadInput.OnTouchpad(c.Add); }
        finally { HostAccess.Current = previous; }
        Assert.Equal(3, PadTouchPump.Subscribers);

        Push(clicked: true, down: true);
        Push(up: true);
        Frame();
        Assert.Equal(2, a.Count);
        Assert.Single(b);
        Assert.Equal(2, c.Count);
        Assert.Equal(2, PadTouchPump.Subscribers);

        mod.Retire();  // the mod unloads: its subscription ends
        subA.Dispose();
        subA.Dispose();  // twice is fine
        Assert.Equal(0, PadTouchPump.Subscribers);
        var reads = _reads;
        Push(clicked: true, down: true);
        Frame();
        Assert.Equal(2, a.Count);
        Assert.Equal(2, c.Count);
        Assert.Equal(reads, _reads);  // no subscriber: nothing read (and no DualSense look started)

        HostAccess.Current = mod;  // a mod that is unloading cannot subscribe
        try { Assert.Throws<InvalidOperationException>(() => PadInput.OnTouchpad(_ => { })); }
        finally { HostAccess.Current = previous; }
    }

    // A boot author whose OnBoot ends between OnTouchpad's late check and its subscription (the main thread ends the boot as
    // the mod's own thread subscribes): the late call's answer, logged, never a throw on its thread (before 1.0 it
    // subscribed); no subscriber is left. A retired mod keeps its refusal.
    [Fact]
    public void A_boot_author_whose_boot_ends_as_it_subscribes_gets_the_late_answer()
    {
        var backend = (FakeUiTable.Backend)Backend.Current;
        var mod = HostAccess.CreateContext(new ModInfo("booter", "Booter", "1.0.0", "."), 74, ".");
        mod.EndBoot();  // after OnTouchpad's late check let the call through
        var sub = PadTouchPump.Add(_ => { }, mod);
        Assert.Same(UiModCalls.Nothing(), sub);
        Assert.Equal(0, PadTouchPump.Subscribers);
        sub.Dispose();
        lock (backend.Logs)
            Assert.Contains(backend.Logs, l => l.Contains("booter", StringComparison.Ordinal) &&
                l.Contains("PadInput.OnTouchpad was called after", StringComparison.Ordinal));
        mod.Retire();
        Assert.Throws<InvalidOperationException>(() => PadTouchPump.Add(_ => { }, mod));
        Assert.Equal(0, PadTouchPump.Subscribers);
    }

    [Fact]
    public void A_background_subscriber_owns_its_framework_delegate()
    {
        var mod = HostAccess.CreateContext(new ModInfo("pad-reader", "Reader", "1.0", "."), 74, ".");
        var load = new System.Runtime.Loader.AssemblyLoadContext("pad-reader", isCollectible: true);
        try
        {
            var code = load.LoadFromAssemblyPath(typeof(TouchWorker).Assembly.Location);
            ModContext.Remember(code, mod);
            var subscribe = code.GetType(typeof(TouchWorker).FullName!)!.GetMethod(nameof(TouchWorker.Subscribe))!;
            Assert.Null(HostAccess.Current);
            using var sub = (IDisposable)subscribe.Invoke(null, null)!;
            Assert.Equal(1, PadTouchPump.Subscribers);
            mod.Retire();
            Assert.Equal(0, PadTouchPump.Subscribers);
        }
        finally { mod.Retire(); load.Unload(); }
    }

    // 0.2.0-dev.33.4: SubscribeTail is only a call of the API, so a tail call in a Release build (no frame of its own). The mod whose
    // entry started the worker names it then (ModAttribution); the fixture carries no attribute.
    [Fact]
    public void A_worker_started_in_a_mods_entry_owns_its_framework_delegate_whatever_the_jit_did_to_its_frame()
    {
        var mod = HostAccess.CreateContext(new ModInfo("pad-tail", "Reader", "1.0", "."), 76, ".");
        var load = new System.Runtime.Loader.AssemblyLoadContext("pad-tail", isCollectible: true);
        try
        {
            var code = load.LoadFromAssemblyPath(typeof(TouchWorker).Assembly.Location);
            ModContext.Remember(code, mod);
            var subscribe = code.GetType(typeof(TouchWorker).FullName!)!.GetMethod(nameof(TouchWorker.SubscribeTail))!;
            var previous = HostAccess.Current;
            Task<IDisposable> work;
            HostAccess.Current = mod;  // the host enters the mod's OnLoad, which starts its worker
            try { work = Task.Run(() => (IDisposable)subscribe.Invoke(null, null)!); }
            finally { HostAccess.Current = previous; }
#pragma warning disable xUnit1031  // this class is unsafe: no await here
            using var sub = work.GetAwaiter().GetResult();
#pragma warning restore xUnit1031
            Assert.Equal(1, PadTouchPump.Subscribers);
            mod.Retire();
            Assert.Equal(0, PadTouchPump.Subscribers);
        }
        finally { mod.Retire(); load.Unload(); }
    }

    // The calling code and the handler name the owner before the thread's flow does, as in 0.2.0-dev.33.23: a library mod's
    // subscription on a worker another mod started is the library's, so the other mod's unload leaves it.
    [Fact]
    public void A_library_mods_subscription_on_another_mods_worker_is_the_librarys()
    {
        ((FakeUiTable.Backend)Backend.Current).TickThreadId = Environment.CurrentManagedThreadId;  // the worker is off the tick, where the flow names a mod
        var app = HostAccess.CreateContext(new ModInfo("pad-app", "App", "1.0", "."), 77, ".");
        var library = HostAccess.CreateContext(new ModInfo("pad-library", "Library", "1.0", "."), 78, ".");
        var load = new System.Runtime.Loader.AssemblyLoadContext("pad-library", isCollectible: true);
        try
        {
            var code = load.LoadFromAssemblyPath(typeof(TouchWorker).Assembly.Location);
            ModContext.Remember(code, library);
            var subscribe = code.GetType(typeof(TouchWorker).FullName!)!.GetMethod(nameof(TouchWorker.Subscribe))!;
            var flow = ModAttribution.Enter(app);
            Task<IDisposable> work;
            // a thread of its own: waiting for a pool task could run it here, on the tick
            try { work = Task.Factory.StartNew(() => (IDisposable)subscribe.Invoke(null, null)!, TaskCreationOptions.LongRunning); }
            finally { ModAttribution.Restore(flow); }
#pragma warning disable xUnit1031  // this class is unsafe: no await here
            using var sub = work.GetAwaiter().GetResult();
#pragma warning restore xUnit1031
            Assert.Equal(1, PadTouchPump.Subscribers);
            app.Retire();
            Assert.Equal(1, PadTouchPump.Subscribers);
            library.Retire();
            Assert.Equal(0, PadTouchPump.Subscribers);
        }
        finally { app.Retire(); library.Retire(); load.Unload(); }
    }

    [Fact]
    public void Unload_waits_for_a_touch_callback_and_rejects_further_calls()
    {
        var mod = HostAccess.CreateContext(new ModInfo("pad-unload", "Reader", "1.0", "."), 75, ".");
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        string? waiting = null;
        int calls = 0;
        try
        {
            using var sub = PadInput.OnTouchpad(t => { ++calls; waiting = mod.BeginUnload(); });
            Push(clicked: true, down: true);
            Push(up: true);
            Frame();
            Assert.NotNull(waiting);
            Assert.Equal(1, calls);
            Assert.Null(mod.UnloadWaitsFor());
            Assert.Throws<InvalidOperationException>(() => PadInput.OnTouchpad(_ => { }));
        }
        finally { HostAccess.Current = previous; mod.Retire(); }
    }

    [Fact]
    public void A_nested_tick_cannot_overtake_the_current_sample()
    {
        var got = new List<ulong>();
        using var first = PadInput.OnTouchpad(s => { if (s.ClickDown) Frame(); });
        using var second = PadInput.OnTouchpad(s => got.Add(s.Sequence));
        Push(clicked: true, down: true);
        Push(up: true);
        Frame();
        Assert.Equal(new ulong[] { 1, 2 }, got);
    }

    [Fact]
    public void A_handler_that_throws_does_not_stop_the_others()
    {
        var got = new List<PadTouch>();
        using var bad = PadInput.OnTouchpad(_ => throw new InvalidOperationException("boom"));
        using var good = PadInput.OnTouchpad(got.Add);
        Push(clicked: true, down: true);
        Push(up: true);
        Frame();
        Assert.Equal(2, got.Count);
        Assert.Equal(2, PadTouchPump.Subscribers);  // it stays subscribed: the mod's handler, the mod's choice
    }

    [Fact]
    public void A_failed_initial_read_cannot_replay_input_from_before_subscription()
    {
        Push(clicked: true, down: true);
        _readResult = UiNative.Unavailable;
        var got = new List<PadTouch>();
        var why = Assert.Throws<KilnUnavailableException>(() => PadInput.OnTouchpad(got.Add));
        Assert.Equal(PadInput.TouchpadCapability, why.Capability);
        Assert.Equal(0, PadTouchPump.Subscribers);
        _readResult = 0;
        using var sub = PadInput.OnTouchpad(got.Add);
        Frame();
        Assert.Empty(got);
    }

    [Fact]
    public void A_failed_read_and_no_UI_tick_hand_over_nothing()
    {
        _refuseTick = true;
        var got = new List<PadTouch>();
        Assert.Throws<KilnUnavailableException>(() => PadInput.OnTouchpad(got.Add));
        Assert.Equal(0, _uiTick);
        Assert.Equal(0, PadTouchPump.Subscribers);
        _refuseTick = false;
        using var sub = PadInput.OnTouchpad(got.Add);
        _readResult = 3;  // UNAVAILABLE: no DualSense backend here
        Push(clicked: true, down: true);
        Assert.Equal(0, PadTouchPump.Pump());
        Assert.Empty(got);
        _readResult = 0;  // the backend came up: the sample after the subscription comes
        Assert.Equal(1, PadTouchPump.Pump());
        Assert.Single(got);
    }

    [Fact]
    public void Names_are_never_null()
    {
        var f = new TouchContact(0, true, 0.4f, null!);
        Assert.Equal("finger 1 at 40% from the left", f.DisplayName);
        Assert.Equal("finger 2 at 10% from the left", new TouchContact(1, true, 0.1f, "").DisplayName);
        Assert.Equal("finger 1 lifted", (f with { Active = false }).DisplayName);
        Assert.Equal("pinky", (f with { DisplayName = "pinky" }).DisplayName);

        var t = new PadTouch(3, true, false, null!, "");
        Assert.Empty(t.Fingers);
        Assert.Equal("controller 3 touchpad: held down, no finger", t.DisplayName);
        Assert.Equal("controller 3 touchpad: held down, finger 1 at 40% from the left", (t with { Fingers = [f] }).DisplayName);
        Assert.Empty((t with { Fingers = null! }).Fingers);
        Assert.NotEmpty((t with { DisplayName = null! }).DisplayName);

        var s = new TouchpadStatus(false, null!, null!);
        Assert.Equal("", s.Reason);
        Assert.Equal("controller 0 touchpad: not available", s.DisplayName);
        Assert.Equal("controller 2 touchpad: ready", (s with { Available = true, Controller = 2 }).DisplayName);

        Assert.Equal("none", PadBackend.None.DisplayName());
        Assert.Equal("XInput", PadBackend.XInput.DisplayName());
        Assert.Equal("wired DualSense", PadBackend.DualSenseUsb.DisplayName());
        Assert.Equal("unknown", ((PadBackend)9).DisplayName());
        Assert.NotEmpty(default(PadRumbleState).DisplayName);
        Assert.Contains("wired DualSense", new PadRumbleState { Backend = PadBackend.DualSenseUsb }.DisplayName);
        Assert.Equal("", new PadRumbleState(0, 0, 0, 0, 0, 0).Reason);
        Assert.Equal("", (new PadRumbleState(0, 0, 0, 0, 0, 0) { Reason = null! }).Reason);
    }
}

public static class TouchWorker
{
    // The stack path's test asserts this frame: with no context at all PadInput.OnTouchpad names its calling mod by the assembly of
    // the frame that called it, and in a Release build the JIT makes this method's only call a tail call, which removes the frame
    // (the caller is then the reflection invoker, in no mod, so Retire would not remove the subscription). Not optimized and not
    // inlined, the frame stays, as the TestKit fixtures do.
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public static IDisposable Subscribe() => PadInput.OnTouchpad(new List<PadTouch>().Add);

    // The same call as a mod writes it: nothing else in the method, so a tail call in a Release build.
    public static IDisposable SubscribeTail() => PadInput.OnTouchpad(new List<PadTouch>().Add);
}
