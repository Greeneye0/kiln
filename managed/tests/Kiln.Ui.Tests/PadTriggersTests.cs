// SPDX-License-Identifier: MIT
// PadTriggers (1.0.0, issue 401) on a fake kiln.ui.input table: effects, their ranges and ends, State, the subscribers of
// the game's effect, and an older kiln.ui.input without triggers.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.PadTriggersTests;

[Collection(UiSerial.Name)]
public sealed unsafe class PadTriggersTests : IDisposable
{
    private static readonly List<string> Calls = [];
    private static readonly List<UiNative.GameTrigger> Changes = [];
    private static readonly HashSet<ulong> Listeners = [];
    private static int _playResult, _stateResult, _listenResult, _readResult;
    private static UiNative.TriggerState _state;
    private static UiNative.Trigger _last;
    private static ulong _handle;
    private static nint _uiTick;
    private static Action? _whileListening;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly UiNative.InputTable* _input;

    public PadTriggersTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        lock (Calls) Calls.Clear();
        Changes.Clear();
        Listeners.Clear();
        _playResult = _stateResult = _listenResult = _readResult = 0;
        _state = default;
        _handle = 900;
        _uiTick = 0;
        _whileListening = null;
        UiNative.ResetForTests();
        PadRumble.ResetForTests();
        GameTriggerPump.ResetForTests();
        UiNative.T->SubscribeUiTick = &SubscribeTick;
        UiNative.T->Unsubscribe = &UnsubscribeTick;
        _input = (UiNative.InputTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.InputTable));
        _input->Header = new ServiceHeader { Size = (uint)sizeof(UiNative.InputTable), Version = 1 };
        _input->TriggerPlay = &Play;
        _input->TriggerStop = &Stop;
        _input->TriggerStopOwner = &StopOwner;
        _input->TriggerStateFn = &StateOf;
        _input->GameTriggerListen = &Listen;
        _input->GameTriggerUnlisten = &Unlisten;
        _input->GameTriggerRead = &Read;
        _input->TriggerGet = &Get;
        UiNative.SetInputForTests(_input);
    }

    public void Dispose()
    {
        GameTriggerPump.ResetForTests();
        PadRumble.ResetForTests();
        UiNative.SetInputForTests(null);
        NativeMemory.Free(_input);
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeTick(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void> fn, void* user, ulong* handle)
    {
        _uiTick = (nint)fn;
        *handle = 912;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int UnsubscribeTick(ulong handle)
    {
        if (handle != 912 || _uiTick == 0) return 2;
        _uiTick = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Play(ulong owner, UiNative.Trigger* t, ulong* h)
    {
        lock (Calls)
            Calls.Add($"play owner {owner} size {t->Size} controller {t->Controller:x} trigger {t->Which} effect {t->Effect} " +
                      $"zones {t->Start}-{t->End} strength {t->Strength} hz {t->Hz} ms {t->DurationMs}");
        if (_playResult == 0)
        {
            _last = *t;
            if (_last.Controller == UiNative.PadActive) _last.Controller = 2;
            *h = ++_handle;
        }
        return _playResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Get(ulong handle, UiNative.Trigger* value)
    {
        if (value->Size != sizeof(UiNative.Trigger) || handle != _handle) return 2;
        *value = _last;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Stop(ulong h)
    {
        lock (Calls) Calls.Add($"stop {h}");
        return h == 901 ? 0 : 2;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint StopOwner(ulong owner)
    {
        lock (Calls) Calls.Add($"stop owner {owner}");
        return 3;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StateOf(uint controller, UiNative.TriggerState* out_)
    {
        var size = out_->Size;
        *out_ = _state;
        out_->Size = size;
        out_->Controller = controller;
        return _stateResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Listen(ulong owner, ulong* h)
    {
        if (_listenResult != 0) return _listenResult;
        Listeners.Add(*h = ++_handle);
        Interlocked.Exchange(ref _whileListening, null)?.Invoke();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unlisten(ulong h) => Listeners.Remove(h) ? 0 : 2;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong after, UiNative.GameTrigger* out_, uint itemSize, uint cap, uint* written)
    {
        uint n = 0;
        foreach (var c in Changes)
            if (c.Seq > after && n < cap) out_[n++] = c;
        *written = n;
        return itemSize == sizeof(UiNative.GameTrigger) ? _readResult : 4;
    }

    private static void Change(GameTriggerEffect effect, uint setting = 1, uint flags = 0) => Changes.Add(new UiNative.GameTrigger
    {
        Size = (uint)sizeof(UiNative.GameTrigger), Effect = (uint)effect, Setting = setting, Flags = flags,
        Seq = (ulong)Changes.Count + 1, TimeMs = 7000 + (ulong)Changes.Count,
    });

    /// <summary>One game UI frame.</summary>
    private static void Frame()
    {
        UiNative.Screen screen = default;
        if (_uiTick != 0) ((delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void>)_uiTick)(&screen, null);
    }

    private static ModContext Mod(string id, ulong owner) => HostAccess.CreateContext(new ModInfo(id, id, "1.0", "."), owner, ".");

    /// <summary>As the host runs a mod's own code.</summary>
    private static void AsMod(ModContext mod, Action run)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { run(); }
        finally { HostAccess.Current = previous; }
    }

    private static readonly PadTriggerEffect Any = PadTriggerEffect.Resistance(0, 1);

    [Fact]
    public void The_mirrors_are_kiln_ui_input_h_s_layout()
    {
        Assert.Equal(36, sizeof(UiNative.Trigger));
        Assert.Equal(24, sizeof(UiNative.TriggerState));
        Assert.Equal(32, sizeof(UiNative.GameTrigger));
        Assert.Equal(8, (int)Marshal.OffsetOf<UiNative.GameTrigger>(nameof(UiNative.GameTrigger.Seq)));
        Assert.Equal(24, (int)Marshal.OffsetOf<UiNative.GameTrigger>(nameof(UiNative.GameTrigger.Setting)));
        Assert.Equal(152, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.TriggerPlay)));
        Assert.Equal(184, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.GameTriggerListen)));
    }

    [Fact]
    public void Read_back_the_resolved_slot_and_each_effect_in_the_units_of_Set()
    {
        foreach (var expected in new[] { Any, PadTriggerEffect.Weapon(3, 6, 4), PadTriggerEffect.Vibration(7, 5, 255) })
        {
            var h = PadTriggers.Set(PadRumble.ActiveController, PadTrigger.R2, expected, TimeSpan.FromTicks(1));
            Assert.True(PadTriggers.TryGet(h, out var slot, out var which, out var effect, out var duration));
            Assert.Equal((2, PadTrigger.R2, expected, TimeSpan.FromMilliseconds(1)), (slot, which, effect, duration));
        }
        Assert.False(PadTriggers.TryGet(default, out _, out _, out _, out _));
        Assert.False(PadTriggers.TryGet(new TriggerHandle(17), out _, out _, out _, out _));
        _input->Header.Size = 208;
        Assert.False(PadTriggers.TryGet(new TriggerHandle(_handle), out _, out _, out _, out _));
    }

    [Fact]
    public void Set_hands_over_the_effect()
    {
        Assert.Equal(new TriggerHandle(901), PadTriggers.Set(2, PadTrigger.L2, PadTriggerEffect.Resistance(9, 8), TimeSpan.Zero));
        PadTriggers.Set(0, PadTrigger.R2, PadTriggerEffect.Weapon(2, 8, 1), TimeSpan.FromMilliseconds(0.2));
        PadTriggers.Set(PadRumble.ActiveController, PadTrigger.R2, PadTriggerEffect.Vibration(0, 3, 255), TimeSpan.FromSeconds(1));
        Assert.Equal([
            "play owner 0 size 36 controller 2 trigger 0 effect 1 zones 9-0 strength 8 hz 0 ms 0",
            "play owner 0 size 36 controller 0 trigger 1 effect 2 zones 2-8 strength 1 hz 0 ms 1",
            "play owner 0 size 36 controller ffffffff trigger 1 effect 3 zones 0-0 strength 3 hz 255 ms 1000",
        ], Calls);
        _playResult = UiNative.Unavailable;
        Assert.False(PadTriggers.Set(0, PadTrigger.L2, Any, TimeSpan.Zero).IsValid);
    }

    [Fact]
    public void Values_outside_their_range_are_refused()
    {
        Action[] wrong =
        [
            () => PadTriggerEffect.Resistance(-1, 1), () => PadTriggerEffect.Resistance(10, 1), () => PadTriggerEffect.Resistance(0, 0),
            () => PadTriggerEffect.Resistance(0, 9), () => PadTriggerEffect.Weapon(-1, 5, 1), () => PadTriggerEffect.Weapon(8, 10, 1),
            () => PadTriggerEffect.Weapon(3, 3, 1), () => PadTriggerEffect.Weapon(3, 2, 1), () => PadTriggerEffect.Weapon(3, 4, 9),
            () => PadTriggerEffect.Vibration(10, 1, 1), () => PadTriggerEffect.Vibration(0, 9, 1), () => PadTriggerEffect.Vibration(0, 1, 0),
            () => PadTriggerEffect.Vibration(0, 1, 256), () => PadTriggers.Set(-2, PadTrigger.L2, Any, TimeSpan.Zero),
            () => PadTriggers.Set(4, PadTrigger.L2, Any, TimeSpan.Zero), () => PadTriggers.Set(0, (PadTrigger)2, Any, TimeSpan.Zero),
            () => PadTriggers.Set(0, PadTrigger.L2, Any, TimeSpan.FromMilliseconds(-1)), () => PadTriggers.State(4),
        ];
        foreach (var w in wrong) Assert.Throws<ArgumentOutOfRangeException>(w);
        Assert.Throws<ArgumentException>(() => PadTriggers.Set(0, PadTrigger.L2, default, TimeSpan.Zero));
        Assert.Empty(Calls);
    }

    [Fact]
    public void Weapon_can_use_all_ten_encodable_zones()
    {
        Assert.Equal("weapon from zone 0 to 9, strength 5", PadTriggerEffect.Weapon(0, 9, 5).ToString());
        Assert.True(PadTriggers.Set(0, PadTrigger.L2, PadTriggerEffect.Weapon(8, 9, 1), TimeSpan.Zero).IsValid);
        Assert.Contains("zones 8-9", Assert.Single(Calls));
    }

    [Fact]
    public void Stop_and_a_mod_that_unloads_end_effects()
    {
        Assert.False(PadTriggers.Stop(default));
        Assert.True(PadTriggers.Stop(new TriggerHandle(901)));
        Assert.False(PadTriggers.Stop(new TriggerHandle(5)));
        Assert.Equal(3, PadTriggers.StopAll());
        Assert.Equal(["stop 901", "stop 5", "stop owner 0"], Calls);
        Calls.Clear();

        var mod = Mod("trigger.test", 71);
        AsMod(mod, () => Assert.True(PadTriggers.Set(0, PadTrigger.L2, Any, TimeSpan.Zero).IsValid));
        Assert.StartsWith($"play owner {mod.Owner} ", Calls[0]);
        mod.Retire();
        Assert.Equal($"stop owner {mod.Owner}", Calls[^1]);
        var n = Calls.Count;
        AsMod(mod, () => Assert.False(PadTriggers.Set(0, PadTrigger.L2, Any, TimeSpan.Zero).IsValid));
        Assert.Equal(n, Calls.Count);
    }

    [Fact]
    public void State_says_whether_and_why()
    {
        _state = new UiNative.TriggerState { Backend = 2, Slot = 1, Effects = 3, Playing = 2 };
        var s = PadTriggers.State(1);
        Assert.Equal((1, true, false, true, 3), (s.Controller, s.Available, s.L2, s.R2, s.Effects));
        Assert.Contains("wired DualSense", s.Reason);
        Assert.Equal("controller 1 triggers: ready", s.DisplayName);
        foreach (var (slot, words) in new[]
                 {
                     (UiNative.PadSlotOccupied, "XInput"), (UiNative.PadSlotBluetooth, "Bluetooth"),
                     (UiNative.PadSlotDisconnected, "unplugged"), (UiNative.PadSlotAbsent, "no controller"),
                 })
        {
            _state = new UiNative.TriggerState { Slot = slot };
            s = PadTriggers.State();
            Assert.False(s.Available);
            Assert.Contains(words, s.Reason);
        }
        _stateResult = UiNative.Unavailable;
        Assert.Contains("no wired DualSense backend", PadTriggers.State().Reason);
        _stateResult = 9;
        Assert.Contains("refused", PadTriggers.State().Reason);
        Assert.Equal("", default(PadTriggerState).Reason);
    }

    [Fact]
    public void A_subscriber_gets_the_current_effect_and_then_each_change_once()
    {
        Change(GameTriggerEffect.BowFire);
        Change(GameTriggerEffect.BowCharging);
        var got = new List<GameTriggerChange>();
        using var sub = PadTriggers.OnGameEffect(got.Add);
        Frame();
        Frame();
        var first = Assert.Single(got);  // the newest change, not the older ones
        Assert.Equal((GameTriggerEffect.BowCharging, true, 2UL, 7001UL), (first.Effect, first.Enabled, first.Sequence, first.TimeMs));
        Change(GameTriggerEffect.FishingReelIn, setting: 0);
        Change(GameTriggerEffect.None, flags: UiNative.GameTriggerGap);
        var late = new List<GameTriggerChange>();
        using var second = PadTriggers.OnGameEffect(late.Add);
        Frame();
        Assert.Equal([GameTriggerEffect.BowCharging, GameTriggerEffect.FishingReelIn, GameTriggerEffect.None], got.Select(c => c.Effect));
        Assert.Equal([(true, false), (false, false), (true, true)], got.Select(c => (c.Enabled, c.Gap)));
        Assert.Equal("game trigger effect: FishingReelIn (off in the settings)", got[1].DisplayName);
        Assert.Equal(GameTriggerEffect.None, Assert.Single(late).Effect);
    }

    [Fact]
    public void Kiln_listens_only_for_subscribers()
    {
        Assert.Empty(Listeners);
        var got = new List<GameTriggerChange>();
        var a = PadTriggers.OnGameEffect(got.Add);
        Assert.Single(Listeners);
        a.Dispose();
        a.Dispose();
        Assert.Empty(Listeners);
        Assert.Equal(0, _uiTick);

        var mod = Mod("trigger.listener", 72);
        AsMod(mod, () => PadTriggers.OnGameEffect(got.Add));
        Assert.Single(Listeners);
        mod.Retire();
        Assert.Empty(Listeners);
        Assert.Equal(0, _uiTick);
        Change(GameTriggerEffect.BowFire);
        Frame();
        Assert.Empty(got);
    }

    [Fact]
    public void A_handler_that_throws_or_ends_itself_stops_no_other()
    {
        IDisposable? own = null;
        var calls = 0;
        using var bad = PadTriggers.OnGameEffect(_ => throw new InvalidOperationException("mine"));
        own = PadTriggers.OnGameEffect(_ => { ++calls; own!.Dispose(); });
        var got = new List<GameTriggerChange>();
        using var good = PadTriggers.OnGameEffect(got.Add);
        Change(GameTriggerEffect.SpellCharging);
        Change(GameTriggerEffect.SpellFire);
        Frame();
        Assert.Equal((1, 2), (calls, got.Count));
        Assert.Equal(2, Listeners.Count);
    }

    [Fact]
    public void Calls_after_boot_cannot_set_clear_or_subscribe_as_Kiln()
    {
        var mod = Mod("trigger.boot", 76);
        mod.EndBoot();
        AsMod(mod, () =>
        {
            Assert.False(PadTriggers.Set(0, PadTrigger.R2, Any, TimeSpan.Zero).IsValid);
            Assert.Equal(0, PadTriggers.StopAll());
            Assert.Same(UiModCalls.Nothing(), PadTriggers.OnGameEffect(_ => { }));
        });
        Assert.Empty(Calls);
        Assert.Empty(Listeners);
        Assert.Equal(0, _uiTick);
    }

    [Fact]
    public void A_mod_that_goes_as_it_subscribes_leaves_nothing()
    {
        var mod = Mod("trigger.booter", 74);
        mod.EndBoot();  // OnBoot ends after OnGameEffect checked for a late call
        Assert.Same(UiModCalls.Nothing(), GameTriggerPump.Add(_ => { }, mod));
        Assert.Equal((0, 0), (Listeners.Count, GameTriggerPump.Subscribers));

        // the mod unloads during the native listen call, before the subscriber is in the list
        var going = Mod("trigger.going", 75);
        _whileListening = going.Retire;
        AsMod(going, () => Assert.Throws<InvalidOperationException>(() => PadTriggers.OnGameEffect(_ => { })));
        Assert.Equal((0, 0), (Listeners.Count, GameTriggerPump.Subscribers));
    }

    [Fact]
    public void An_unload_during_a_worker_subscription_returns_an_inert_handle()
    {
        // The mod's worker has its flow but no mod on the thread. An uncaught exception here can end the game.
        ((FakeUiTable.Backend)Backend.Current).TickThreadId = -1;
        var worker = Mod("trigger.worker", 77);
        var flow = ModAttribution.Enter(worker);
        try
        {
            _whileListening = worker.Retire;
            Assert.Same(UiModCalls.Nothing(), PadTriggers.OnGameEffect(_ => { }));
            Assert.False(worker.Alive);  // the native listen call ran and retired this mod
            Assert.Empty(Listeners);
            Assert.Equal(0, GameTriggerPump.Subscribers);
            Assert.Equal(0, _uiTick);
        }
        finally { ModAttribution.Restore(flow); }
    }

    [Fact]
    public void A_frame_inside_a_handler_hands_over_nothing()
    {
        var got = new List<GameTriggerChange>();
        using var outer = PadTriggers.OnGameEffect(c => { Frame(); got.Add(c); });  // if the nested frame delivered, its change would be recorded first
        var inner = new List<GameTriggerChange>();
        IDisposable? added = null;
        using var adds = PadTriggers.OnGameEffect(_ => added ??= PadTriggers.OnGameEffect(inner.Add));
        Change(GameTriggerEffect.FishingIdle);
        Change(GameTriggerEffect.FishingCasting);
        Frame();
        Assert.Equal([1UL, 2UL], got.Select(c => c.Sequence));
        Assert.Empty(inner);
        Frame();
        Assert.Equal(2UL, Assert.Single(inner).Sequence);  // a subscriber made in a handler starts with the next frame
        added!.Dispose();
    }

    [Fact]
    public void A_failed_history_read_or_tick_registration_leaves_no_listener()
    {
        _readResult = UiNative.Unavailable;
        Assert.Throws<KilnUnavailableException>(() => PadTriggers.OnGameEffect(_ => { }));
        Assert.Empty(Listeners);
        Assert.Equal(0, _uiTick);
        _readResult = 0;
        UiNative.T->SubscribeUiTick = null;
        Assert.Throws<KilnUnavailableException>(() => PadTriggers.OnGameEffect(_ => { }));
        Assert.Empty(Listeners);
        Assert.Equal(0, _uiTick);
    }

    [Fact]
    public void Where_it_is_not_available()
    {
        Assert.Throws<ArgumentNullException>(() => PadTriggers.OnGameEffect(null!));
        _listenResult = UiNative.Unavailable;  // Kiln can't read the effect in this game build
        Assert.Equal(PadTriggers.GameCapability, Assert.Throws<KilnUnavailableException>(() => PadTriggers.OnGameEffect(_ => { })).Capability);
        Assert.Equal(0, _uiTick);
        _input->Header.Size = UiNative.InputTouchSize;  // before 1.0.0
        Assert.Throws<KilnUnavailableException>(() => PadTriggers.OnGameEffect(_ => { }));
        Assert.False(PadTriggers.Set(0, PadTrigger.L2, Any, TimeSpan.Zero).IsValid);
        Assert.Equal(0, PadTriggers.StopAll());
        Assert.Equal(PadTriggers.NoTriggerTable, PadTriggers.State().Reason);
        Assert.Empty(Calls);
    }

    [Fact]
    public void An_effect_says_what_it_is()
    {
        Assert.Equal("resistance from zone 2, strength 5", PadTriggerEffect.Resistance(2, 5).ToString());
        Assert.Equal("weapon from zone 2 to 5, strength 8", PadTriggerEffect.Weapon(2, 5, 8).ToString());
        Assert.Equal("vibration from zone 0, strength 1, 25 Hz", PadTriggerEffect.Vibration(0, 1, 25).ToString());
        Assert.Equal("no effect", default(PadTriggerEffect).ToString());
    }
}
